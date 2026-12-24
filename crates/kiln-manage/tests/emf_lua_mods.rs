//! EMF's Lua mods (inbox 61): a player dropped EMF's release zip into the launcher, and every Lua mod in it was left out
//! ("mod.json does not describe a recognised mod package"), while EMF's lua mod runs them from <game>/emf/mods. The
//! fixture is EMF's own release layout (EMF scripts/package.ps1: `EMF-<version>/game/emf/mods/<id>/` with the shipped
//! mods, the Lua examples and the Lua starter beside `game/`, the source copies in `mods/`, EML content in `content/`).
//! The import takes the Lua mods as EMF mods, activation copies them to emf/mods/<id>/ (EMF's lua mod finds a Lua mod
//! only by its folder there), and the profile names that copy.
#![cfg(unix)]

use kiln_manage::engine_mods;
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::library::{self, DetectKind, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::profile::{self, ProfileMod};
use kiln_manage::quick;
use kiln_manage::task::NoProgress;
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-emf-lua-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}
fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

/// EMF's `lua` mod (mods/lua/mod.json of EMF 0.6.8) with its DLL.
fn lua_host(dir: &Path) {
    put(dir, "mod.json", br#"{"id": "lua", "name": "Lua Scripts", "version": "1.33.0", "authors": ["EMF"], "emf": 20}"#);
    put(dir, "lua.dll", &build_test_dll(&["emf_mod_load"], b""));
}

/// An EMF Lua mod as EMF ships it (Beastmaster 1.17.1's mod.json keys, shortened): mod.json, main.lua, more Lua files.
fn lua_mod(dir: &Path, id: &str, name: &str, version: &str) {
    put(dir, "mod.json", format!(r#"{{
  "id": "{id}",
  "name": "{name}",
  "version": "{version}",
  "description": "An EMF Lua mod. Installed switched off.",
  "authors": ["EMF contributors"],
  "enabled": false,
  "emf": 14,
  "side": "server",
  "main": "main.lua",
  "depends": {{"lua": ">=1.25"}},
  "settings": [{{"key": "wheel_key", "type": "keybind", "default": "F3", "label": "Wheel", "live": true}}]
}}"#).as_bytes());
    put(dir, "main.lua", b"local tame = require('tame')\n");
    put(dir, "tame.lua", b"return {}\n");
    put(dir, "README.md", b"# A Lua mod\n");
}

/// EMF-0.6.8/ as EMF's scripts/package.ps1 lays it out, with the files that matter here.
fn emf_release(root: &Path) -> PathBuf {
    let r = root.join("EMF-0.6.8");
    put(&r, "game/dinput8.dll", &build_test_dll(&["DirectInput8Create", "emf_loader_identity"], b""));
    // EMF itself beside its loader: the core (it holds the loader's marker text, known_tools.cpp), the builder of EML
    // content, the frame-time recorder, their Vulkan layer files, fonts, EMF.exe and its page, the tools
    put(&r, "game/emf/emf_core.dll", &build_test_dll(&["emf_core_start", "emf_vk_negotiate", "emf_vk_shim_proc"], b"emf_core 0.6.8\0EMF-LOADER-7d3c9f"));
    put(&r, "game/emf/emf_content.dll", &build_test_dll(&["emf_content_abi", "emf_content_build", "emf_content_portraits"], b""));
    put(&r, "game/emf/emf_frametime.dll", &build_test_dll(&["emf_ft_negotiate"], b""));
    for f in ["vk/VkLayer_EMF_console.json", "vk/VkLayer_EMF_frametime.json", "fonts/Alegreya-Regular.ttf", "EMF.exe", "ui/index.html",
              "ui/app.js", "setup/install.ps1", "tools/emf_bridge.ps1", "tools/emf_bridge.py"] {
        put(&r.join("game/emf"), f, b"x");
    }
    put(&r, "game/emf/known_tools.txt", b"dinput8.dll\n");
    lua_host(&r.join("game/emf/mods/lua"));
    put(&r, "game/emf/mods/big_stacks/mod.json", br#"{"id":"big_stacks","name":"Big Stacks","version":"1.0.0","emf":14,"enabled":false}"#);
    put(&r, "game/emf/mods/big_stacks/big_stacks.dll", &build_test_dll(&["emf_mod_load"], b""));
    lua_mod(&r.join("game/emf/mods/beastmaster"), "beastmaster", "Beastmaster", "1.17.1");
    lua_mod(&r.join("game/emf/mods/kill_counter"), "kill_counter", "Kill Counter", "1.0.0");
    // the player install scripts and readmes
    for f in ["install.cmd", "install.ps1", "uninstall.cmd", "uninstall.ps1", "emf_common.ps1", "README.txt", "README_EMF.md"] {
        put(&r, f, b"rem\n");
    }
    // the sources of the shipped DLL mods (no DLL), the Lua examples and the Lua starter EMF does not install
    put(&r, "mods/companion/mod.json", br#"{"id":"companion","name":"Companion","version":"1.2.0","emf":20}"#);
    put(&r, "mods/companion/companion.cpp", b"// source\n");
    lua_mod(&r.join("examples/lua/chat_command"), "chat_command", "Chat Commands", "1.0.0");
    lua_mod(&r.join("template_lua"), "my_first_mod", "My First Mod", "1.0.0");
    // EML content (EMF's Emberbrand example): an EML mod, imported as before
    put(&r, "content/emberbrand/mod.json", br#"{"id":"emf_emberbrand","name":"Emberbrand (EMF content example)","version":"1.1.0","capabilities":["patch"]}"#);
    put(&r, "content/emberbrand/src/mod.lua", b"return {}\n");
    // the modder files: headers, the C++ starter and examples (sources, no DLL), the signature checker, docs
    put(&r, "sdk/include/emf/emf.h", b"#pragma once\n");
    put(&r, "template/mod.json", br#"{"id":"mymod","name":"My Mod","version":"1.0.0","emf":14}"#);
    put(&r, "template/src/mymod.cpp", b"// source\n");
    put(&r, "examples/hello/hello.cpp", b"// source\n");
    put(&r, "examples/cpp/waypoints/mod.json", br#"{"id":"waypoints","name":"Waypoints","version":"1.0.0","emf":14}"#);
    put(&r, "examples/cpp/waypoints/src/waypoints.cpp", b"// source\n");
    put(&r, "tools/emf_sigcheck.exe", b"MZ");
    put(&r, "docs/modding/README.md", b"# docs\n");
    r
}

/// A client game folder with Kiln in it, profile paths through Proton's Z: drive (as on the Deck).
fn game(t: &Path) -> GameInstall {
    let game = t.join("game");
    put(&game, "enshrouded.exe", b"MZ");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    let pfx = t.join("pfx");
    std::fs::create_dir_all(pfx.join("dosdevices")).unwrap();
    std::os::unix::fs::symlink("/", pfx.join("dosdevices/z:")).unwrap();
    GameInstall {
        id: "g-emf-lua".into(), kind: GameKind::Client, path: game, exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: Some(pfx), build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: PathMode::Z, source: "manual".into(),
    }
}

fn ids(refs: &[LibraryRef], kind: ModKind) -> Vec<String> {
    let mut v: Vec<String> = refs.iter().filter(|r| r.kind == kind).map(|r| r.id.clone()).collect();
    v.sort();
    v
}

fn skipped<'a>(r: &'a library::ImportReport, tail: &str) -> &'a str {
    &r.skipped.iter().find(|s| s.path.replace('\\', "/").ends_with(tail))
        .unwrap_or_else(|| panic!("{tail} not among the skipped: {:#?}", r.skipped)).reason
}

fn pm(r: &LibraryRef, enabled: bool) -> ProfileMod {
    ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled }
}

fn import_one(dirs: &DataDirs, src: &Path, id: &str) -> LibraryRef {
    let r = library::import(dirs, &[src.to_path_buf()], &mut NoProgress).unwrap();
    r.imported.iter().chain(&r.existing).find(|x| x.kind == ModKind::Emf && x.id == id).cloned()
        .unwrap_or_else(|| panic!("emf {id} not imported: {r:?}"))
}

/// What the drop of EMF's download brings, a zip or its unpacked folder: the shipped mods (the Lua ones too), nothing
/// of what EMF does not install; the Lua mods are placed in emf/mods and the profile names those copies.
fn drop_brings_the_lua_mods(src: impl Fn(&Path) -> PathBuf, tag: &str) {
    let t = tmp(tag);
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let dropped = src(&t.0);
    let rep = quick::add_with(&dirs, &g, &[dropped], false, &mut NoProgress).unwrap();
    let imp = &rep.import;
    assert_eq!(ids(&imp.imported, ModKind::Emf), ["beastmaster", "big_stacks", "kill_counter", "lua"], "{imp:#?}");
    assert_eq!(ids(&imp.imported, ModKind::Eml), ["emf_emberbrand"], "EML content stays EML: {imp:#?}");
    // EMF itself is no mod: its loader and its own files beside it are left out, each with a line that says so
    assert_eq!(imp.imported.len(), 5, "nothing else, EMF's own DLLs least of all: {imp:#?}");
    for (file, what) in [("emf_core.dll", "its core"), ("emf_content.dll", "its builder of EML content"), ("emf_frametime.dll", "its frame-time recorder")] {
        let line = format!("{file} is part of EMF itself ({what}): not needed, Kiln runs EMF mods");
        assert!(imp.notes.iter().any(|n| n.text == line), "{line}: {:#?}", imp.notes);
    }
    assert!(imp.notes.iter().any(|n| n.text == "EMF's own loader is in this package: not needed, Kiln runs EMF mods"), "{:#?}", imp.notes);
    assert!(!imp.skipped.iter().any(|s| s.reason.contains("does not describe a recognised mod package")), "{:#?}", imp.skipped);
    let beast = imp.imported.iter().find(|r| r.id == "beastmaster").unwrap();
    assert_eq!(beast.version, "1.17.1");
    assert_eq!(imp.names.get("emf/beastmaster").map(String::as_str), Some("Beastmaster"));
    // what EMF does not install is not added, and the reason says why
    for tail in ["examples/lua/chat_command", "template_lua"] {
        assert!(skipped(imp, tail).contains("example in EMF's download, which EMF does not install"), "{tail}: {:#?}", imp.skipped);
    }
    // the sources of EMF's DLL mods (no DLL): left out as one folder, as before
    assert!(!skipped(imp, "EMF-0.6.8/mods").is_empty());
    assert!(rep.applied, "{rep:#?}");
    // the Lua mods run where EMF's lua mod reads them: Kiln's copies in emf/mods/<id>/, with its marker
    for id in ["beastmaster", "kill_counter"] {
        let copy = g.path.join("emf/mods").join(id);
        assert!(copy.join("main.lua").is_file() && copy.join("tame.lua").is_file(), "{id}: {rep:#?}");
        let m = engine_mods::marker(&copy).unwrap_or_else(|| panic!("{id}: no marker"));
        assert_eq!((m.kind, m.id.as_str()), (ModKind::Emf, id));
    }
    // EMF's DLL mods run from the Library, as before
    assert!(!g.path.join("emf/mods/lua").exists() && !g.path.join("emf/mods/big_stacks").exists());
    let file = profile::read_game_profile(&g.path).unwrap().unwrap();
    let path = |id: &str| file.mods.emf.iter().find(|m| m.id == id).unwrap_or_else(|| panic!("{id} not in profile.json")).path.clone();
    assert!(path("beastmaster").ends_with(r"\game\emf\mods\beastmaster"), "{}", path("beastmaster"));
    assert!(path("kill_counter").ends_with(r"\game\emf\mods\kill_counter"), "{}", path("kill_counter"));
    assert!(path("lua").contains(r"\library\emf\lua\"), "{}", path("lua"));
    assert!(file.mods.emf.iter().all(|m| m.enabled), "{:?}", file.mods.emf);
}

#[test]
fn emf_release_folder_brings_its_lua_mods() {
    drop_brings_the_lua_mods(emf_release, "folder");
}

#[cfg(feature = "zip")]
#[test]
fn emf_release_zip_brings_its_lua_mods() {
    use std::io::Write;
    drop_brings_the_lua_mods(|t| {
        let dir = emf_release(&t.join("unpacked"));
        let zip = t.join("EMF-0.6.8.zip");
        // entries as EMF's Write-Zip names them: EMF-0.6.8/<path>, '/' separated
        let mut w = zip::ZipWriter::new(std::fs::File::create(&zip).unwrap());
        let mut stack = vec![dir.clone()];
        let mut files = Vec::new();
        while let Some(d) = stack.pop() {
            for e in std::fs::read_dir(&d).unwrap() {
                let p = e.unwrap().path();
                if p.is_dir() { stack.push(p) } else { files.push(p) }
            }
        }
        files.sort();
        for f in files {
            let name = format!("EMF-0.6.8/{}", f.strip_prefix(&dir).unwrap().to_string_lossy());
            w.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
            w.write_all(&std::fs::read(&f).unwrap()).unwrap();
        }
        w.finish().unwrap();
        std::fs::remove_dir_all(t.join("unpacked")).unwrap();
        zip
    }, "zip");
}

#[test]
fn a_lua_mod_folder_on_its_own_is_an_emf_mod() {
    let t = tmp("one");
    // the player's emf/mods/beastmaster, an example, and the starter: each dropped on its own is an EMF mod
    for (rel, id) in [("emf/mods/beastmaster", "beastmaster"), ("examples/lua/chat_command", "chat_command"), ("template_lua", "my_first_mod")] {
        let d = t.0.join(rel);
        lua_mod(&d, id, "N", "1.0.0");
        let found = library::detect(&d).unwrap();
        assert_eq!((found.kind, found.id.as_deref()), (DetectKind::Emf, Some(id)), "{found:?}");
        assert!(found.reason.contains("an EMF Lua mod (mod.json, main.lua, EMF API 14)"), "{}", found.reason);
    }
    // what EMF itself refuses or does not run stays out, with a reason that names EMF
    for (tag, manifest, why) in [
        ("source", r#"{"id":"companion","version":"1.2.0","emf":20}"#, "an EMF mod without its DLL (companion.dll)"),
        ("no-version", r#"{"id":"x","emf":14,"main":"main.lua"}"#, "no id or no version"),
        ("both", r#"{"id":"x","version":"1.0.0","emf":14,"main":"main.lua","dll":"x.dll"}"#, "both a DLL and a main file"),
        ("not-lua", r#"{"id":"x","version":"1.0.0","emf":14,"main":"main.js"}"#, "is not Lua"),
        ("no-main", r#"{"id":"x","version":"1.0.0","emf":14,"main":"gone.lua"}"#, "without its main file (gone.lua)"),
        ("api", r#"{"id":"x","version":"1.0.0","emf":"14","main":"main.lua"}"#, "\"emf\" as something other than a whole number"),
        ("id", r#"{"id":"Beast","version":"1.0.0","emf":14,"main":"main.lua"}"#, "whose id (Beast) EMF does not take"),
        ("version", r#"{"id":"x","version":"1.0.0-beta","emf":14,"main":"main.lua"}"#, "whose version (1.0.0-beta) EMF does not take"),
    ] {
        let d = t.0.join("odd").join(tag);
        put(&d, "mod.json", manifest.as_bytes());
        put(&d, "main.lua", b"");
        put(&d, "main.js", b"");
        let found = library::detect(&d).unwrap();
        assert_eq!(found.kind, DetectKind::Unknown, "{tag}: {found:?}");
        assert!(found.reason.contains(why), "{tag}: {}", found.reason);
    }
    // another engine's folder stays that engine's: SET's init.lua beside such a mod.json
    let d = t.0.join("set");
    lua_mod(&d, "x", "N", "1.0.0");
    put(&d, "init.lua", b"");
    assert_eq!(library::detect(&d).unwrap().kind, DetectKind::Set);
    // ... and a folder whose DLL is another engine's mod, or Shroudtopia's setup, as before this rule
    for (tag, export, kind) in [("greeneye", "GreeneyeModStart", DetectKind::Greeneye), ("shroudtopia", "CreateModInstance", DetectKind::Shroudtopia),
                                ("enshwick", "enshwick_mod_query", DetectKind::Enshwick), ("shroudlink", "shroudlink_mod_v2", DetectKind::Shroudlink)] {
        let d = t.0.join("engines").join(tag);
        lua_mod(&d, "x", "N", "1.0.0");
        put(&d, "plugin.dll", &build_test_dll(&[export], b""));
        assert_eq!(library::detect(&d).unwrap().kind, kind, "{tag}");
    }
    let d = t.0.join("engines/shroudtopia-setup");
    lua_mod(&d, "x", "N", "1.0.0");
    put(&d, "shroudtopia.json", b"{}");
    assert_eq!(library::detect(&d).unwrap().kind, DetectKind::Shroudtopia);
}

#[test]
fn the_lua_mods_copy_follows_the_profile() {
    let t = tmp("place");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let beast_src = t.0.join("src/beastmaster");
    lua_mod(&beast_src, "beastmaster", "Beastmaster", "1.17.1");
    let host_src = t.0.join("src/lua");
    lua_host(&host_src);
    let beast = import_one(&dirs, &beast_src, "beastmaster");
    let host = import_one(&dirs, &host_src, "lua");
    let mut p = profile::create(&dirs, "lua", None).unwrap();
    p.mods.emf = vec![pm(&beast, true), pm(&host, true)];
    let copy = g.path.join("emf/mods/beastmaster");

    // on: copied, without EMF's own loader; the DLL mod is not
    let rep = engine_mods::place(&dirs, &p, &g.path).unwrap();
    assert_eq!(rep.placed, ["emf:beastmaster"], "{rep:#?}");
    assert!(copy.join("main.lua").is_file() && !g.path.join("emf/mods/lua").exists());
    assert_eq!(engine_mods::game_path_of(&dirs, ModKind::Emf, &p.mods.emf[0], &g.path), Some(copy.clone()));
    assert_eq!(engine_mods::game_path_of(&dirs, ModKind::Emf, &p.mods.emf[1], &g.path), None, "a DLL mod runs from the Library");
    // again: kept as it is
    let rep = engine_mods::place(&dirs, &p, &g.path).unwrap();
    assert_eq!((rep.placed.len(), rep.kept.clone()), (0, vec!["emf:beastmaster".to_string()]), "{rep:#?}");
    // a file the mod wrote into its copy is the player's: kept when the copy goes
    put(&copy, "notes.txt", b"mine");

    // off: the copy goes, the profile names the Library entry again
    p.mods.emf[0].enabled = false;
    let rep = engine_mods::place(&dirs, &p, &g.path).unwrap();
    assert_eq!(rep.removed, ["emf:beastmaster"], "{rep:#?}");
    assert!(!copy.exists());
    assert_eq!(engine_mods::game_path_of(&dirs, ModKind::Emf, &p.mods.emf[0], &g.path), None);
    assert!(!rep.kept_files.is_empty(), "{rep:#?}");

    // the player's own folder of the mod: left as it is, nothing placed beside it, and the profile runs it from there
    p.mods.emf[0].enabled = true;
    lua_mod(&copy, "beastmaster", "Beastmaster", "1.16.0");
    let rep = engine_mods::place(&dirs, &p, &g.path).unwrap();
    assert_eq!((rep.placed.len(), rep.own.clone()), (0, vec!["emf:beastmaster".to_string()]), "{rep:#?}");
    assert!(engine_mods::marker(&copy).is_none());
    assert_eq!(engine_mods::game_path_of(&dirs, ModKind::Emf, &p.mods.emf[0], &g.path), Some(copy.clone()));
    // ... under another folder name too, also behind an EMF DLL mod of the same id
    std::fs::rename(&copy, g.path.join("emf/mods/Beastmaster-1.16")).unwrap();
    put(&g.path, "emf/mods/A-dll/mod.json", br#"{"id":"beastmaster","name":"B","version":"1.0.0","emf":14}"#);
    put(&g.path, "emf/mods/A-dll/beastmaster.dll", &build_test_dll(&["emf_mod_load"], b""));
    let rep = engine_mods::place(&dirs, &p, &g.path).unwrap();
    assert_eq!((rep.placed.len(), rep.own.clone()), (0, vec!["emf:beastmaster".to_string()]), "{rep:#?}");
    assert_eq!(engine_mods::game_path_of(&dirs, ModKind::Emf, &p.mods.emf[0], &g.path), Some(g.path.join("emf/mods/Beastmaster-1.16")));
    assert!(!copy.exists());
}

#[test]
fn copy_mode_names_the_copy_under_kiln_profiles() {
    // Flatpak/Snap Steam: profile.json paths stay in kiln/ (no core reads ../emf/mods), and EMF's lua mod reads the Lua
    // files from Kiln's copy in emf/mods, the folder of the same name
    let t = tmp("copy");
    let dirs = DataDirs::at(t.0.join("data"));
    let mut g = game(&t.0);
    g.path_mode = PathMode::Copy;
    g.prefix = None;
    let src = t.0.join("src/beastmaster");
    lua_mod(&src, "beastmaster", "Beastmaster", "1.17.1");
    let beast = import_one(&dirs, &src, "beastmaster");
    let mut p = profile::create(&dirs, "copy", None).unwrap();
    p.mods.emf = vec![pm(&beast, true)];
    let mut p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    let file = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(file.mods.emf[0].path, format!("profiles/{}/emf/beastmaster", p.id));
    assert!(g.path.join("kiln").join(&file.mods.emf[0].path).join("main.lua").is_file());
    assert!(g.path.join("emf/mods/beastmaster/main.lua").is_file());
    // the player's own folder of the mod under another name: the copy under kiln/profiles/ takes that folder's name, the
    // one kiln-emf gives EMF's lua mod, which then reads the Lua files from that folder
    p.mods.emf[0].enabled = false;
    let mut p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    assert!(!g.path.join("emf/mods/beastmaster").exists());
    lua_mod(&g.path.join("emf/mods/Beastmaster-1.16"), "beastmaster", "Beastmaster", "1.16.0");
    p.mods.emf[0].enabled = true;
    let p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    let file = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(file.mods.emf[0].path, format!("profiles/{}/emf/Beastmaster-1.16", p.id));
    assert!(g.path.join("kiln").join(&file.mods.emf[0].path).join("main.lua").is_file());
    assert!(!g.path.join("kiln/profiles").join(&p.id).join("emf/beastmaster").exists(), "the copy by the old name went");
    assert!(!g.path.join("emf/mods/beastmaster").exists());
}

#[test]
fn play_once_keeps_the_lua_mods_copies() {
    let t = tmp("once");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let a_src = t.0.join("src/beastmaster");
    lua_mod(&a_src, "beastmaster", "Beastmaster", "1.17.1");
    let b_src = t.0.join("src/kill_counter");
    lua_mod(&b_src, "kill_counter", "Kill Counter", "1.0.0");
    let a = import_one(&dirs, &a_src, "beastmaster");
    let b = import_one(&dirs, &b_src, "kill_counter");
    let mut p = profile::create(&dirs, "active", None).unwrap();
    p.mods.emf = vec![pm(&a, true)];
    profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    // another Lua selection for one start: refused, the copies in emf/mods are the active profile's
    let mut q = profile::create(&dirs, "once", None).unwrap();
    q.mods.emf = vec![pm(&b, true)];
    profile::save(&dirs, &q).unwrap();
    let e = profile::write_once(&dirs, &q.id, &g).unwrap_err();
    assert!(e.message.contains("EMF's Lua mods run from Kiln's copies in emf/mods"), "{}", e.message);
    // the same selection: fine
    let mut same = profile::create(&dirs, "same", None).unwrap();
    same.mods.emf = vec![pm(&a, true)];
    profile::save(&dirs, &same).unwrap();
    profile::write_once(&dirs, &same.id, &g).unwrap();
}

/// PepegaJedi's report (0.2.0-dev.30.1): Mage Skills 1.0.0, an EMF Lua mod that needs `lua >=1.36`, added without EMF's
/// lua mod; kiln-emf rejected it at the start ("needs lua, which is not installed"). The preview says so before Play,
/// from the mod.json, with what to get, and counts EMF's lua mod in the Library and in the game's emf/mods.
#[test]
fn the_preview_names_an_emf_mods_missing_dependency_before_play() {
    use kiln_manage::emf_deps::{DepState, EMF_PAGE};
    use kiln_manage::manifest::RunSide;
    let t = tmp("deps");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let src = t.0.join("src/mage_skills");
    put(&src, "mod.json", br#"{"id": "mage_skills", "name": "Mage Skills", "version": "1.0.0", "emf": 43, "side": "both",
        "main": "main.lua", "depends": {"lua": ">=1.36"}}"#);
    put(&src, "main.lua", b"-- spells\n");
    let mage = import_one(&dirs, &src, "mage_skills");
    let mut p = profile::create(&dirs, "deps", None).unwrap();
    p.mods.emf = vec![pm(&mage, true)];
    let problems = |p: &profile::Profile| profile::resolve_preview_in(&dirs, p, RunSide::Client, Some(&g.path)).unwrap().emf;

    let out = problems(&p);
    assert_eq!(out.len(), 1, "{out:#?}");
    assert_eq!((out[0].id.as_str(), out[0].dep.as_str(), out[0].range.as_str(), out[0].state), ("mage_skills", "lua", ">=1.36", DepState::Missing));
    assert_eq!((out[0].dep_name.as_deref(), out[0].with_emf, out[0].url.as_deref()), (Some("EMF's lua mod"), true, Some(EMF_PAGE)));
    assert_eq!(out[0].reason, "needs lua, which is not installed");
    // without a game the Library alone counts (the studio's and tests' preview)
    assert_eq!(profile::resolve_preview(&dirs, &p, RunSide::Client).unwrap().emf, out);
    // switched off: nothing to say
    p.mods.emf[0].enabled = false;
    assert_eq!(problems(&p), vec![]);
    p.mods.emf[0].enabled = true;

    // EMF 0.6.8's lua 1.33 from the Library: too old; switched off: off
    let host_src = t.0.join("src/lua");
    lua_host(&host_src);
    let host = import_one(&dirs, &host_src, "lua");
    p.mods.emf.push(pm(&host, true));
    let out = problems(&p);
    assert_eq!((out[0].state, out[0].found.as_deref(), out[0].dep_name.as_deref()), (DepState::TooOld, Some("1.33.0"), Some("Lua Scripts")));
    p.mods.emf[1].enabled = false;
    assert_eq!(problems(&p)[0].state, DepState::Off);

    // a newer lua in the game's emf/mods, with the profile's EMF drop-ins on: in range (the profile's switched-off entry
    // still comes first, as kiln-emf takes it first)
    p.mods.emf.truncate(1);
    put(&g.path, "emf/mods/lua/mod.json", br#"{"id": "lua", "name": "Lua Scripts", "version": "1.39.0", "emf": 20}"#);
    put(&g.path, "emf/mods/lua/lua.dll", &build_test_dll(&["emf_mod_load"], b""));
    p.dropins = vec![ModKind::Emf];
    p.dropins_engines = true;
    assert_eq!(problems(&p), vec![]);
    // drop-ins off: kiln-emf does not read emf/mods
    p.dropins = vec![];
    p.dropins_engines = true;
    assert_eq!(problems(&p)[0].state, DepState::Missing);

    // EMF's loader does not suppress Kiln's dependency check; Kiln always hosts the mods.
    put(&g.path, "dinput8.dll", &build_test_dll(&["DirectInput8Create", "emf_loader_identity"], b""));
    assert!(!kiln_manage::emf_deps::own_loader(&g.path));
    assert_eq!(problems(&p)[0].state, DepState::Missing);
    std::fs::remove_dir_all(g.path.join("emf/mods/lua")).unwrap();
    assert_eq!(problems(&p)[0].state, DepState::Missing);
    // the Library-only preview (no game) still says it
    assert_eq!(profile::resolve_preview(&dirs, &p, RunSide::Client).unwrap().emf[0].state, DepState::Missing);
    std::fs::remove_file(g.path.join("dinput8.dll")).unwrap();
    assert!(!kiln_manage::emf_deps::own_loader(&g.path));
    assert_eq!(problems(&p)[0].state, DepState::Missing);
}

fn bundled_lua(game: &Path, version: &str) {
    let dir = game.join("kiln/plugins/emf-lua");
    put(&dir, "mod.json", format!(r#"{{"id":"lua","name":"Lua Scripts","version":"{version}","emf":20}}"#).as_bytes());
    put(&dir, "lua.dll", &build_test_dll(&["emf_mod_load"], b""));
}

#[test]
fn bundled_lua_preview_reads_the_installed_manifest_and_requires_both_files() {
    use kiln_manage::emf_deps::DepState;
    use kiln_manage::manifest::RunSide;
    let t = tmp("bundle-preview");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let src = t.0.join("src/spells");
    lua_mod(&src, "spells", "Spells", "1.0.0");
    put(&src, "mod.json", br#"{"id":"spells","version":"1.0.0","emf":20,"main":"main.lua","depends":{"lua":">=1.43"}}"#);
    let script = import_one(&dirs, &src, "spells");
    let mut p = profile::create(&dirs, "bundle", None).unwrap();
    p.mods.emf = vec![pm(&script, true)];
    let problems = |p: &profile::Profile| profile::resolve_preview_in(&dirs, p, RunSide::Client, Some(&g.path)).unwrap().emf;
    assert_eq!(problems(&p)[0].state, DepState::Missing);
    bundled_lua(&g.path, "1.43.0");
    assert!(problems(&p).is_empty(), "the installed bundle supplies lua");
    assert_eq!(profile::resolve_preview(&dirs, &p, RunSide::Client).unwrap().emf[0].state, DepState::Missing,
        "without a game no bundle is assumed");
    bundled_lua(&g.path, "1.42.0");
    let out = problems(&p);
    assert_eq!((out[0].state, out[0].found.as_deref()), (DepState::TooOld, Some("1.42.0")), "read the actual installed version");
    bundled_lua(&g.path, "1.43.0");
    std::fs::remove_file(g.path.join("kiln/plugins/emf-lua/lua.dll")).unwrap();
    assert_eq!(problems(&p)[0].state, DepState::Missing);
    bundled_lua(&g.path, "1.43.0");
    for manifest in [
        "not json",
        r#"{"id":"not-lua","version":"1.43.0"}"#,
        r#"{"id":"lua","version":"latest"}"#,
        r#"{"id":"lua","version":"1.43.0","main":"main.lua"}"#,
        r#"{"id":"lua","version":"1.43.0","dll":"other.dll"}"#,
        r#"{"id":"lua","version":"1.43.0","settings":{}}"#,
        r#"{"id":"lua","version":"1.43.0","depends":{"x":"latest"}}"#,
    ] {
        put(&g.path, "kiln/plugins/emf-lua/mod.json", manifest.as_bytes());
        assert_eq!(problems(&p)[0].state, DepState::Missing, "{manifest}");
    }
    bundled_lua(&g.path, "1.43.0");
    std::fs::remove_file(g.path.join("kiln/plugins/emf-lua/mod.json")).unwrap();
    assert_eq!(problems(&p)[0].state, DepState::Missing);
}

#[test]
fn bundled_lua_beats_older_or_disabled_separate_copies_unless_forced_in_kiln_json() {
    use kiln_manage::emf_deps::DepState;
    use kiln_manage::manifest::RunSide;
    let t = tmp("bundle-precedence");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    bundled_lua(&g.path, "1.43.0");
    let src = t.0.join("src/spells");
    lua_mod(&src, "spells", "Spells", "1.0.0");
    put(&src, "mod.json", br#"{"id":"spells","version":"1.0.0","emf":20,"main":"main.lua","depends":{"lua":">=1.36"}}"#);
    let script = import_one(&dirs, &src, "spells");
    let host_src = t.0.join("src/lua");
    lua_host(&host_src); // 1.33.0
    let host = import_one(&dirs, &host_src, "lua");
    let mut p = profile::create(&dirs, "precedence", None).unwrap();
    p.mods.emf = vec![pm(&script, true), pm(&host, true)];
    let problems = |p: &profile::Profile| profile::resolve_preview_in(&dirs, p, RunSide::Client, Some(&g.path)).unwrap().emf;

    // Default (auto): bundled 1.43.0 beats older 1.33.0 and switched-off separate copies.
    assert!(problems(&p).is_empty(), "bundled 1.43 beats older imported 1.33");
    p.mods.emf[1].enabled = false;
    assert!(problems(&p).is_empty(), "switched-off separate lua does not block bundled 1.43");

    // Owner rule: kiln.json emf.luaHost="separate" keeps explicit separate precedence (older 1.33 or off).
    put(&g.path, "kiln/kiln.json", br#"{"emf":{"luaHost":"separate"}}"#);
    assert_eq!(problems(&p)[0].state, DepState::Off);
    p.mods.emf[1].enabled = true;
    assert_eq!(problems(&p)[0].state, DepState::TooOld, "forced separate 1.33 wins over bundled 1.43");
    p.mods.emf.truncate(1);
    lua_host(&g.path.join("emf/mods/a-user-host"));
    p.dropins_engines = true;
    p.dropins = vec![ModKind::Emf];
    assert_eq!(problems(&p)[0].state, DepState::TooOld, "forced separate user drop-in wins");
    put(&g.path, "emf/mods/a-user-host/mod.json", br#"{"id":"lua","version":"bad","emf":20}"#);
    assert_eq!(problems(&p)[0].state, DepState::NotLoading, "forced invalid explicit candidate still blocks fallback");
    std::fs::remove_dir_all(g.path.join("emf/mods/a-user-host")).unwrap();
    put(&g.path, "emf/mods/lua.dll", &build_test_dll(&["emf_mod_load"], b""));
    assert_eq!(problems(&p)[0].found.as_deref(), Some("0.0.0"), "forced loose DLL is the explicit host");
    // Back to auto: bundled 1.43 beats loose 0.0.0 DLL and broken drop-ins too.
    std::fs::remove_file(g.path.join("kiln/kiln.json")).unwrap();
    assert!(problems(&p).is_empty(), "auto mode uses bundled 1.43 over loose 0.0.0 DLL");
    p.dropins.clear();
    assert!(problems(&p).is_empty(), "disabled drop-ins do not override the bundle");

    // A genuinely newer separate 1.44.0 copy wins in auto mode (satisfies >=1.44).
    let newer_src = t.0.join("src/lua-144");
    put(&newer_src, "mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.44.0","emf":20}"#);
    put(&newer_src, "lua.dll", &build_test_dll(&["emf_mod_load"], b""));
    let newer = import_one(&dirs, &newer_src, "lua");
    let need144_src = t.0.join("src/spells144");
    put(&need144_src, "mod.json", br#"{"id":"spells144","version":"1.0.0","emf":20,"main":"main.lua","depends":{"lua":">=1.44"}}"#);
    put(&need144_src, "main.lua", b"return {}\n");
    let need144 = import_one(&dirs, &need144_src, "spells144");
    p.mods.emf = vec![pm(&need144, true)];
    assert_eq!(problems(&p)[0].state, DepState::TooOld, "bundled 1.43 alone is below >=1.44");
    p.mods.emf.push(pm(&newer, true));
    assert!(problems(&p).is_empty(), "newer separate 1.44 wins over bundled 1.43");
}

#[test]
fn bundled_lua_is_only_a_preview_candidate_for_enabled_selected_lua_scripts() {
    use kiln_manage::emf_deps::DepState;
    use kiln_manage::manifest::RunSide;
    let t = tmp("bundle-demand");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    bundled_lua(&g.path, "1.43.0");
    let src = t.0.join("src/native");
    put(&src, "mod.json", br#"{"id":"native","version":"1.0.0","emf":20,"depends":{"lua":">=1.36"}}"#);
    put(&src, "native.dll", &build_test_dll(&["emf_mod_load"], b""));
    let native = import_one(&dirs, &src, "native");
    let mut p = profile::create(&dirs, "demand", None).unwrap();
    p.mods.emf = vec![pm(&native, true)];
    let problems = |p: &profile::Profile| profile::resolve_preview_in(&dirs, p, RunSide::Client, Some(&g.path)).unwrap().emf;
    assert_eq!(problems(&p)[0].state, DepState::Missing, "a DLL dependency alone does not activate the bundle");
    let script_src = t.0.join("src/script");
    lua_mod(&script_src, "script", "Script", "1.0.0");
    let script = import_one(&dirs, &script_src, "script");
    p.mods.emf.push(pm(&script, false));
    assert_eq!(problems(&p)[0].state, DepState::Missing, "a disabled script is not demand");
    p.mods.emf[1].enabled = true;
    assert!(problems(&p).is_empty());
    p.mods.emf.truncate(1);
    lua_mod(&g.path.join("emf/mods/drop-script"), "script", "Script", "1.0.0");
    p.dropins_engines = true;
    p.dropins.clear();
    assert_eq!(problems(&p)[0].state, DepState::Missing);
    p.dropins.push(ModKind::Emf);
    p.mods.emf.push(pm(&script, false));
    assert_eq!(problems(&p)[0].state, DepState::Missing, "the first, disabled copy of script wins over the drop-in");
    p.mods.emf.truncate(1);
    assert!(problems(&p).is_empty(), "an enabled drop-in Lua script is demand too");
    profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    let activated = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert!(activated.mods.emf.iter().all(|m| m.id != "lua"), "the bundle is not a profile mod");
    assert!(!g.path.join("emf/mods/lua").exists(), "the bundle produces no placement");
    assert_eq!(p.mods.emf.len(), 1);
    assert_eq!(std::fs::read_dir(dirs.root.join("library/emf")).unwrap().count(), 2, "only explicitly imported mods exist in Library");
}

// ---- EMF's download keeps a DLL mod in two places: mods/<id>/mod.json (beside the sources) and game/emf/mods/<id>/ (the
// DLL). Mr. Knight (#general, 12-11) added Companion from EMF-0.6.24.zip and got "missing companion.dll".

const COMPANION: &str = r#"{"id":"companion","name":"Companion","version":"1.2.0","emf":20}"#;

/// The download's layout for the Companion DLL mod under `top`. `shouting`: the names in other cases (Windows does not
/// care). `game_manifest`: the DLL's folder has a mod.json of its own too (EMF 0.6.22's zip does; the version tells
/// which one an entry has).
fn split_download(top: &Path, shouting: bool, game_manifest: bool) {
    let (sources, built, dll) = if shouting {
        ("MODS/Companion", "Game/EMF/Mods/Companion", "COMPANION.DLL")
    } else {
        ("mods/companion", "game/emf/mods/companion", "companion.dll")
    };
    put(top, &format!("{sources}/mod.json"), COMPANION.as_bytes());
    put(top, &format!("{sources}/companion.cpp"), b"// source\n");
    put(top, &format!("{built}/{dll}"), &build_test_dll(&["emf_mod_load"], b"companion"));
    put(top, &format!("{built}/data/orders.txt"), b"follow\n");
    if game_manifest {
        put(top, &format!("{built}/mod.json"), COMPANION.replace("1.2.0", "1.2.3").as_bytes());
    }
    put(top, "install.cmd", b"rem\n");
}

#[cfg(feature = "zip")]
fn zip_of(dir: &Path, zip: &Path, top: &str) {
    use std::io::Write;
    let mut w = zip::ZipWriter::new(std::fs::File::create(zip).unwrap());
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
        w.start_file(format!("{top}/{}", f.strip_prefix(dir).unwrap().to_string_lossy()), zip::write::SimpleFileOptions::default()).unwrap();
        w.write_all(&std::fs::read(&f).unwrap()).unwrap();
    }
    w.finish().unwrap();
}

/// The drop of such a download (`src` makes it under the test folder, as a zip or as folders): one Companion entry whose
/// folder has the manifest and the DLL together, the sources left out, and the profile runs that folder.
fn drop_brings_one_split_mod(src: impl Fn(&Path) -> PathBuf, tag: &str, version: &str) {
    let t = tmp(tag);
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let rep = quick::add_with(&dirs, &g, &[src(&t.0)], false, &mut NoProgress).unwrap();
    let imp = &rep.import;
    assert_eq!(ids(&imp.imported, ModKind::Emf), ["companion"], "{imp:#?}");
    assert_eq!(imp.imported.len(), 1, "nothing else: {imp:#?}");
    let entry = &imp.imported[0];
    assert_eq!(entry.version, version);
    assert_eq!(imp.names.get("emf/companion").map(String::as_str), Some("Companion"));
    let folder = library::path_of(&dirs, entry).unwrap();
    let manifest: serde_json::Value = serde_json::from_slice(&std::fs::read(folder.join("mod.json")).unwrap()).unwrap();
    assert_eq!((manifest["id"].as_str(), manifest["version"].as_str()), (Some("companion"), Some(version)), "{manifest}");
    let names: Vec<String> = std::fs::read_dir(&folder).unwrap().flatten().map(|e| e.file_name().to_string_lossy().to_lowercase()).collect();
    assert!(names.contains(&"companion.dll".to_string()) && names.contains(&"data".to_string()), "{names:?}");
    assert!(!names.contains(&"companion.cpp".to_string()), "the sources are not the mod: {names:?}");
    assert_eq!(names.iter().filter(|n| *n == "mod.json").count(), 1, "{names:?}");
    // the sources folder is left out as one folder, and says where the mod is
    let left = imp.skipped.iter().find(|s| s.path.replace('\\', "/").to_lowercase().ends_with("/mods"))
        .unwrap_or_else(|| panic!("the sources folder is not among the skipped: {:#?}", imp.skipped));
    assert!(left.reason.contains(r"its DLL is in game\emf\mods\") && left.reason.contains("and that folder is added as this mod"), "{}", left.reason);
    // the profile runs the entry's folder: mod.json and DLL in one place, as EMF reads them
    assert!(rep.applied, "{rep:#?}");
    let file = profile::read_game_profile(&g.path).unwrap().unwrap();
    let m = file.mods.emf.iter().find(|m| m.id == "companion").unwrap_or_else(|| panic!("companion not in profile.json: {:?}", file.mods.emf));
    assert!(m.enabled && m.path.contains(r"\library\emf\companion\"), "{}", m.path);
}

#[test]
fn emf_download_pairs_the_manifest_with_the_dll_in_game() {
    // a folder (the unpacked zip) and a zip; the DLL's folder with and without a mod.json of its own (its own wins);
    // names in other cases; the download in a folder of a folder
    drop_brings_one_split_mod(|t| { let d = t.join("EMF-0.6.24"); split_download(&d, false, false); d }, "split-folder", "1.2.0");
    drop_brings_one_split_mod(|t| { let d = t.join("EMF-0.6.24"); split_download(&d, false, true); d }, "split-own-manifest", "1.2.3");
    drop_brings_one_split_mod(|t| { let d = t.join("Downloads/EMF-0.6.24"); split_download(&d, true, false); t.join("Downloads") }, "split-cases", "1.2.0");
}

#[cfg(feature = "zip")]
#[test]
fn emf_zip_pairs_the_manifest_with_the_dll_in_game() {
    drop_brings_one_split_mod(|t| {
        split_download(&t.join("unpacked"), false, false);
        let zip = t.join("EMF-0.6.24.zip");
        zip_of(&t.join("unpacked"), &zip, "EMF-0.6.24");
        std::fs::remove_dir_all(t.join("unpacked")).unwrap();
        zip
    }, "split-zip", "1.2.0");
}

#[test]
fn an_emf_manifest_without_its_dll_says_where_the_dll_is() {
    let t = tmp("split-alone");
    let release = t.0.join("EMF-0.6.24");
    split_download(&release, false, false);
    let hint = r"The DLL is usually in EMF's game\emf\mods\companion\ folder in the same download";
    // `mods` (the folder the player dropped) and `mods/companion` alone: there is no DLL in what was dropped
    for dropped in [release.join("mods"), release.join("mods/companion")] {
        let found = library::detect(&dropped).unwrap();
        assert_eq!(found.kind, DetectKind::Unknown, "{found:?}");
        assert!(found.reason.starts_with("an EMF mod without its DLL (companion.dll): "), "{}", found.reason);
        assert!(found.reason.contains(hint), "{}", found.reason);
        let dirs = DataDirs::at(t.0.join("data"));
        let r = library::import(&dirs, &[dropped.clone()], &mut NoProgress).unwrap();
        assert!(r.imported.is_empty() && r.existing.is_empty(), "{r:?}");
        assert!(r.skipped.iter().any(|s| s.reason.contains(hint)), "{:#?}", r.skipped);
    }
    // a source folder whose DLL is nowhere in the download beside one whose DLL is: the folder of mods says the one that
    // has none, and the paired one is added
    let mixed = t.0.join("mixed");
    split_download(&mixed, false, false);
    put(&mixed, "mods/aaa_ghost/mod.json", br#"{"id":"aaa_ghost","name":"Ghost","version":"1.0.0","emf":20}"#);
    let dirs = DataDirs::at(t.0.join("data-mixed"));
    let r = library::import(&dirs, &[mixed.clone()], &mut NoProgress).unwrap();
    assert_eq!(ids(&r.imported, ModKind::Emf), ["companion"], "{r:#?}");
    let left = skipped(&r, "mixed/mods");
    assert!(left.contains("an EMF mod without its DLL (aaa_ghost.dll)") && left.contains(r"EMF's game\emf\mods\aaa_ghost\ folder"), "{left}");
    // the DLL's folder on its own is added as it was: a DLL mod (its manifest is the generated one)
    let dirs = DataDirs::at(t.0.join("data2"));
    let r = library::import(&dirs, &[release.join("game/emf/mods/companion")], &mut NoProgress).unwrap();
    assert_eq!(ids(&r.imported, ModKind::Emf), ["companion"], "{r:#?}");
    assert_eq!(r.imported[0].version, "0.0.0");
    // a DLL under another name than the manifest's is not its DLL: no pairing
    let other = t.0.join("other");
    put(&other, "mods/companion/mod.json", br#"{"id":"companion","name":"Companion","version":"1.2.0","emf":20,"dll":"companion_x64.dll"}"#);
    put(&other, "game/emf/mods/companion/companion.dll", &build_test_dll(&["emf_mod_load"], b""));
    let found = library::detect(&other).unwrap();
    assert!(found.items.iter().any(|i| i.kind == DetectKind::Emf && i.version.as_deref() == Some("0.0.0")), "{found:#?}");
    assert!(found.items.iter().all(|i| i.version.as_deref() != Some("1.2.0")), "{found:#?}");
    let found = library::detect(&other.join("mods/companion")).unwrap();
    assert!(found.reason.contains("an EMF mod without its DLL (companion_x64.dll)") && found.reason.contains(hint), "{}", found.reason);
}

#[test]
fn report_profile_old_separate_lua_off_on_and_removed() {
    use kiln_manage::manifest::RunSide;
    let t = tmp("report-lua-profile");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    // Bundled Kiln Lua host 1.43.0 (exports kiln_emf_libraries_v1)
    let bundle_dir = g.path.join("kiln/plugins/emf-lua");
    put(&bundle_dir, "mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
    put(&bundle_dir, "lua.dll", &build_test_dll(&["emf_mod_load", "kiln_emf_libraries_v1"], b""));
    // Beastmaster 1.25.0 depending on lua >= 1.25
    let bm_src = t.0.join("src/beastmaster");
    put(&bm_src, "mod.json", br#"{"id":"beastmaster","name":"Beastmaster","version":"1.25.0","emf":14,"main":"main.lua","side":"server","depends":{"lua":">=1.25"}}"#);
    put(&bm_src, "main.lua", b"return {}\n");
    let bm = import_one(&dirs, &bm_src, "beastmaster");
    // Old separate EMF Lua host 1.43.0 (same version string, lacks kiln_emf_libraries_v1)
    let old_lua_src = t.0.join("src/old-lua");
    put(&old_lua_src, "mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
    put(&old_lua_src, "lua.dll", &build_test_dll(&["emf_mod_load"], b""));
    let old_lua = import_one(&dirs, &old_lua_src, "lua");

    // 1. Old "Lua Scripts" switched OFF: must NOT count as a dependency problem or Doctor/report finding
    let mut p = profile::create(&dirs, "Desjay", None).unwrap();
    p.mods.emf = vec![pm(&old_lua, false), pm(&bm, true)];
    p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    let probs_off = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&g.path)).unwrap().emf;
    assert!(probs_off.is_empty(), "switched-off old Lua Scripts must not cause a problem when Kiln's bundled host fits: {probs_off:#?}");
    let scan_off = kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &g, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    });
    assert!(!scan_off.findings.iter().any(|f| f.id == "emf-lua-host"), "{:#?}", scan_off.findings);
    let rep_input = |g: &GameInstall| kiln_manage::report::ReportInput {
        install: Some(g.clone()), dirs: Some(dirs.clone()), tool: "test".into(), roots: Some(vec![]),
        redactor: Some(kiln_manage::report::Redactor::new(None, None, None)), ..Default::default()
    };
    let rep_off = kiln_manage::report::build(&rep_input(&g));
    assert!(!rep_off.findings.iter().any(|f| f.id == "emf-lua-host"), "{:#?}", rep_off.findings);

    // 2. Old "Lua Scripts" switched ON:
    //    - Before first start (no emf.json yet): Doctor warns (`keptProfile`, Open Play button) and names "Lua Scripts".
    //    - After first start (matching emf.json luaHost): Doctor promotes to `skippedProfile` with live game detail.
    p.mods.emf[0].enabled = true;
    p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    let probs_on = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&g.path)).unwrap().emf;
    assert!(probs_on.is_empty(), "enabled old separate Lua host still lets Lua 1.43.0 satisfy Beastmaster: {probs_on:#?}");
    let scan = kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &g, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    });
    let doc_f = scan.findings.iter().find(|f| f.id == "emf-lua-host")
        .unwrap_or_else(|| panic!("Doctor must flag separate Lua Scripts when enabled: {:#?}", scan.findings));
    assert_eq!(doc_f.check, kiln_manage::doctor::Check::EmfLuaHost);
    assert_eq!(doc_f.level, kiln_manage::report::Level::Warning);
    assert_eq!(doc_f.args.get("reason").map(String::as_str), Some("keptProfile"));
    assert_eq!(doc_f.fix.as_ref().map(|x| x.kind), Some(kiln_manage::doctor::FixKind::Page));
    assert_eq!(doc_f.fix.as_ref().and_then(|x| x.page.as_deref()), Some("/"));
    assert!(doc_f.text.contains("Lua Scripts"), "{}", doc_f.text);
    assert!(!doc_f.text.contains('\u{2014}'), "no em dashes: {}", doc_f.text);
    let rep = kiln_manage::report::build(&rep_input(&g));
    assert!(rep.findings.iter().any(|f| f.id == "emf-lua-host"), "report must flag separate Lua Scripts: {:#?}", rep.findings);
    assert!(rep.summary.contains("Lua Scripts"), "{}", rep.summary);

    // 2a. After first start: matching emf.json luaHost promotes finding to skippedProfile with live PlayerState detail
    let old_dll_bytes = std::fs::read(kiln_manage::library::path_of(&dirs, &old_lua).unwrap().join("lua.dll")).unwrap();
    let bun_dll_bytes = std::fs::read(bundle_dir.join("lua.dll")).unwrap();
    let live_emf = serde_json::json!({
        "format": 1,
        "luaHost": {
            "policy": "auto",
            "decision": "bundled-skipped-separate",
            "used": "bundled",
            "separateHasIssue": true,
            "bundledFitsGame": true,
            "why": "built for different game types (43 mismatch(es), including PlayerState (96 vs game 104)); Kiln's bundled copy fits the running game",
            "separate": {
                "origin": "profile",
                "version": "1.43.0",
                "fileSize": old_dll_bytes.len(),
                "fnv64": kiln_manage::lua_host::fnv1a_64_hex(&old_dll_bytes)
            },
            "bundled": {
                "version": "1.43.0",
                "fileSize": bun_dll_bytes.len(),
                "fnv64": kiln_manage::lua_host::fnv1a_64_hex(&bun_dll_bytes)
            }
        }
    });
    put(&g.path, "kiln/state/emf.json", serde_json::to_vec(&live_emf).unwrap().as_slice());
    let scan_live = kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &g, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    });
    let doc_live = scan_live.findings.iter().find(|f| f.id == "emf-lua-host").unwrap();
    assert_eq!(doc_live.args.get("reason").map(String::as_str), Some("skippedProfile"));
    assert!(doc_live.text.contains("PlayerState (96 vs game 104)"), "{}", doc_live.text);
    assert!(!doc_live.text.contains('\u{2014}'), "no em dashes: {}", doc_live.text);
    std::fs::remove_file(g.path.join("kiln/state/emf.json")).unwrap();

    // 2b. Owner rule: forcing separate via kiln.json keeps the warning and names kiln.json
    put(&g.path, "kiln/kiln.json", br#"{"emf":{"luaHost":"separate"}}"#);
    let scan_forced = kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &g, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    });
    let doc_forced = scan_forced.findings.iter().find(|f| f.id == "emf-lua-host").unwrap();
    assert_eq!(doc_forced.args.get("reason").map(String::as_str), Some("usedForcedProfile"));
    assert!(doc_forced.text.contains("kiln.json"), "{}", doc_forced.text);
    std::fs::remove_file(g.path.join("kiln/kiln.json")).unwrap();

    // 3. Old "Lua Scripts" REMOVED: no dependency problem, no Doctor/report finding
    p.mods.emf.remove(0);
    p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    let probs_removed = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&g.path)).unwrap().emf;
    assert!(probs_removed.is_empty(), "{probs_removed:#?}");
    let scan_after = kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &g, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    });
    assert!(!scan_after.findings.iter().any(|f| f.id == "emf-lua-host"), "{:#?}", scan_after.findings);
    let rep_after = kiln_manage::report::build(&rep_input(&g));
    assert!(!rep_after.findings.iter().any(|f| f.id == "emf-lua-host"), "{:#?}", rep_after.findings);

    // 4. Newer separate 1.44.0 in profile: Info finding naming it; older 1.33.0 drop-in gives Advice steps (never deletes)
    let newer_src = t.0.join("src/newer-lua");
    put(&newer_src, "mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.44.0","emf":20}"#);
    put(&newer_src, "lua.dll", &build_test_dll(&["emf_mod_load"], b""));
    let newer = import_one(&dirs, &newer_src, "lua");
    p.mods.emf.insert(0, pm(&newer, true));
    p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    let scan_newer = kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &g, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    });
    let doc_newer = scan_newer.findings.iter().find(|f| f.id == "emf-lua-host").unwrap();
    assert_eq!(doc_newer.level, kiln_manage::report::Level::Info);
    assert_eq!(doc_newer.args.get("reason").map(String::as_str), Some("usedNewerProfile"));

    p.mods.emf.remove(0);
    p.dropins = vec![ModKind::Emf];
    p.dropins_engines = true;
    p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    put(&g.path, "emf/mods/lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.33.0","emf":20}"#);
    put(&g.path, "emf/mods/lua/lua.dll", &build_test_dll(&["emf_mod_load"], b""));
    let scan_drop = kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &g, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    });
    let doc_drop = scan_drop.findings.iter().find(|f| f.id == "emf-lua-host").unwrap();
    assert_eq!(doc_drop.args.get("reason").map(String::as_str), Some("skippedDropin"));
    assert_eq!(doc_drop.fix.as_ref().map(|x| x.kind), Some(kiln_manage::doctor::FixKind::Advice));
    assert!(g.path.join("emf/mods/lua/lua.dll").is_file(), "Kiln never deletes a player's folder");
}

#[test]
fn review_regressions_dropin_disabled_loose_dll_em_dash_and_stale_emf_json() {
    use kiln_manage::manifest::RunSide;
    let t = tmp("review-regressions");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let bundle_dir = g.path.join("kiln/plugins/emf-lua");
    let bun_bytes = build_test_dll(&["emf_mod_load", "kiln_emf_libraries_v1"], b"bundled");
    put(&bundle_dir, "mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
    put(&bundle_dir, "lua.dll", &bun_bytes);

    // 1. Drop-in 1.44.0 with "enabled": false must NOT satisfy a mod needing >=1.44 (kiln-emf falls back to bundled 1.43.0)
    let need144_src = t.0.join("src/need144");
    put(&need144_src, "mod.json", br#"{"id":"need144","name":"Need 1.44","version":"1.0.0","emf":14,"main":"main.lua","depends":{"lua":">=1.44"}}"#);
    put(&need144_src, "main.lua", b"return {}\n");
    let need144 = import_one(&dirs, &need144_src, "need144");
    let mut p = profile::create(&dirs, "Review", None).unwrap();
    p.mods.emf = vec![pm(&need144, true)];
    p.dropins = vec![ModKind::Emf];
    p.dropins_engines = true;
    p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).unwrap();
    let d144 = build_test_dll(&["emf_mod_load"], b"dropin144");
    put(&g.path, "emf/mods/lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.44.0","emf":20,"enabled":false}"#);
    put(&g.path, "emf/mods/lua/lua.dll", &d144);
    let probs = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&g.path)).unwrap().emf;
    assert_eq!(probs.len(), 1, "disabled 1.44.0 drop-in must fall back to bundled 1.43.0 and report tooOld: {probs:#?}");

    // 1b. Enabled 1.44.0 drop-in that failed live reflection in emf.json -> preview also sees bundled 1.43.0!
    put(&g.path, "emf/mods/lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.44.0","emf":20}"#);
    let probs_ok = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&g.path)).unwrap().emf;
    assert!(probs_ok.is_empty(), "enabled 1.44.0 without failure satisfies >=1.44: {probs_ok:#?}");
    let live_skip_144 = serde_json::json!({
        "format": 1,
        "luaHost": {
            "policy": "auto",
            "decision": "bundled-skipped-separate",
            "used": "bundled",
            "separateHasIssue": true,
            "bundledFitsGame": true,
            "why": "built for different game types (1 mismatch(es), including PlayerState (96 vs game 104))",
            "separate": { "origin": "legacy", "version": "1.44.0", "fileSize": d144.len(), "fnv64": kiln_manage::lua_host::fnv1a_64_hex(&d144) },
            "bundled": { "version": "1.43.0", "fileSize": bun_bytes.len(), "fnv64": kiln_manage::lua_host::fnv1a_64_hex(&bun_bytes) }
        }
    });
    put(&g.path, "kiln/state/emf.json", serde_json::to_vec(&live_skip_144).unwrap().as_slice());
    let probs_after_skip = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&g.path)).unwrap().emf;
    assert_eq!(probs_after_skip.len(), 1, "once emf.json reports 1.44.0 skipped, preview must see bundled 1.43.0: {probs_after_skip:#?}");
    std::fs::remove_file(g.path.join("kiln/state/emf.json")).unwrap();
    std::fs::remove_dir_all(g.path.join("emf/mods/lua")).unwrap();

    // 2. Loose emf/mods/lua.dll (no mod.json, no version) must stay in use (not skipped as 0.0.0 < 1.43.0)
    put(&g.path, "emf/mods/lua.dll", &build_test_dll(&["emf_mod_load"], b"dev-loose"));
    let scan_loose = kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &g, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    });
    let loose_f = scan_loose.findings.iter().find(|f| f.id == "emf-lua-host").unwrap();
    assert!(!loose_f.text.contains('\u{2014}'), "no em dashes in player text: {}", loose_f.text);
    assert!(!loose_f.text.contains("0.0.0"), "loose DLL has no version, must not display 0.0.0: {}", loose_f.text);
    assert_eq!(loose_f.args.get("reason").map(String::as_str), Some("keptDropin"), "unjudged loose DLL must stay in use: {loose_f:#?}");
    std::fs::remove_file(g.path.join("emf/mods/lua.dll")).unwrap();

    // 3. No em dashes in skipped finding text
    put(&g.path, "emf/mods/lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.33.0","emf":20}"#);
    put(&g.path, "emf/mods/lua/lua.dll", &build_test_dll(&["emf_mod_load"], b"old133"));
    let scan_old = kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &g, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    });
    let old_f = scan_old.findings.iter().find(|f| f.id == "emf-lua-host").unwrap();
    assert!(!old_f.text.contains('\u{2014}'), "no em dashes in player text: {}", old_f.text);
}
