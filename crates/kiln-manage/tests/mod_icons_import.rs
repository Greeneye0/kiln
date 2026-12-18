//! Mod icons through the Library (docs/kiln/modding/mod-icons.md): the import keeps a mod's `mod-icon.png` (and the icon
//! its manifest names) for every framework, and `library::icon_of` gives it back; a mod without one has none (the
//! launcher shows its engine's emblem).

use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::mod_icons;
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::task::NoProgress;
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-mod-icons-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}
fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

/// A 256 x 256 RGBA PNG header (what the readers check; the pixels are the decoder's business).
fn png(tag: u8) -> Vec<u8> {
    let mut v = b"\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR\0\0\x01\0\0\0\x01\0\x08\x06\0\0\0\0\0\0\0".to_vec();
    v.extend_from_slice(b"\0\0\0\0IDAT\0\0\0\0");
    v.push(tag); // tells the mods' icons apart
    v
}

fn find(r: &library::ImportReport, kind: ModKind, id: &str) -> LibraryRef {
    r.imported.iter().chain(&r.existing).find(|x| x.kind == kind && x.id == id).cloned()
        .unwrap_or_else(|| panic!("{kind:?} {id} not imported: {r:?}"))
}

#[test]
fn every_framework_keeps_its_mod_icon_through_the_library() {
    let t = tmp("frameworks");
    let src = t.0.join("src");
    // a Kiln mod with the icon its manifest names, and one with mod-icon.png only
    let named = src.join("named");
    put(&named, "kiln.mod.json", br#"{ "id": "named", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "icon": "icons/named.png" }"#);
    put(&named, "M.dll", b"named");
    put(&named, "icons/named.png", &png(1));
    put(&named, "launcher-icon.png", &png(10));
    assert_eq!(mod_icons::read("kiln", &named), Some(png(1)));
    let conv = src.join("conv");
    put(&conv, "launcher-icon.png", b"invalid");
    put(&conv, "kiln.mod.json", br#"{ "id": "conv", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#);
    put(&conv, "M.dll", b"conv");
    put(&conv, "mod-icon.png", &png(2));
    let bare = src.join("bare");
    put(&bare, "kiln.mod.json", br#"{ "id": "bare", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#);
    put(&bare, "M.dll", b"bare");
    // an EMF mod, an EML mod, a ShroudForge package, a Greeneye mod, a SET mod, a ShroudLink mod folder
    let emf = src.join("beast");
    put(&emf, "mod.json", br#"{ "id": "beast", "name": "Beastmaster", "version": "0.3.3", "emf": 21 }"#);
    put(&emf, "beast.dll", &build_test_dll(&["emf_mod_load"], b""));
    put(&emf, "mod-icon.png", &png(3));
    let eml = src.join("stacks");
    put(&eml, "mod.json", br#"{"id":"stacks","name":"Bigger Stacks","version":"1.2.0","capabilities":["patch"]}"#);
    put(&eml, "src/mod.lua", b"return {}");
    put(&eml, "mod-icon.png", &png(4));
    let sf = src.join("sfpack");
    put(&sf, "mod.json", br#"{"id":"sfpack","name":"SF Pack","version":"1.0.0","icon":"assets/icon.png"}"#);
    put(&sf, "extended.mod.json", br#"{"schemaVersion":1,"launcher":"SF","enabled":false}"#);
    put(&sf, "src/mod.lua", b"return {}");
    put(&sf, "assets/icon.png", &png(5));
    let ge = src.join("worstmap");
    put(&ge, "mod.json", br#"{"id":"worstmap","name":"The Worst Map Mod","version":"1.0.0","dll":"map.dll","side":"client"}"#);
    put(&ge, "map.dll", &build_test_dll(&["GreeneyeModStart"], b""));
    put(&ge, "mod-icon.png", &png(6));
    let set = src.join("flymode");
    put(&set, "init.lua", b"print('fly')");
    put(&set, "mod-icon.png", &png(7));
    let sl = src.join("meter");
    put(&sl, "meter.dll", &build_test_dll(&["shroudlink_mod_v2"], b""));
    put(&sl, "mod-icon.png", &png(8));

    let dirs = DataDirs::at(t.0.join("data"));
    let r = library::import(&dirs, &[named, conv, bare, emf, eml, sf, ge, set, sl], &mut NoProgress).unwrap();
    for (kind, id, tag) in [
        (ModKind::Kiln, "named", Some(10)),
        (ModKind::Kiln, "conv", Some(2)),
        (ModKind::Kiln, "bare", None),
        (ModKind::Emf, "beast", Some(3)),
        (ModKind::Eml, "stacks", Some(4)),
        (ModKind::ShroudForge, "sfpack", Some(5)),
        (ModKind::Greeneye, "worstmap", Some(6)),
        (ModKind::Set, "flymode", Some(7)),
        (ModKind::Shroudlink, "meter", Some(8)),
    ] {
        let e = find(&r, kind, id);
        let icon = library::icon_of(&dirs, &e).unwrap();
        assert_eq!(icon.map(|b| *b.last().unwrap()), tag, "{kind:?} {id}");
    }
}

/// A lone DLL mod shipped in a folder (or zip) beside its mod-icon.png: the folder is the mod, so the icon stays with it.
#[test]
fn a_dll_mod_with_its_icon_keeps_the_icon() {
    let t = tmp("dll");
    let src = t.0.join("src/worldmap");
    put(&src, "WorldMap.dll", &build_test_dll(&["DllMain_Unused"], b"map"));
    put(&src, "mod-icon.png", &png(9));
    put(&src, "README.txt", b"read me");
    let dirs = DataDirs::at(t.0.join("data"));
    let r = library::import(&dirs, &[src], &mut NoProgress).unwrap();
    let e = r.imported.first().cloned().unwrap_or_else(|| panic!("nothing imported: {r:?}"));
    assert_eq!(e.kind, ModKind::Native, "{r:?}");
    assert_eq!(library::icon_of(&dirs, &e).unwrap().map(|b| *b.last().unwrap()), Some(9));
    assert_eq!(mod_icons::Emblem::of_kind(e.kind.as_str()), mod_icons::Emblem::Kiln);
}
