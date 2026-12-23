//! The Editor's art of a packaged mod (`.kiln`) is what the same mod gives as a folder: items, icons, retextures, and
//! the looks of its hair, body parts, colours and presets with their models (gameart::modded, gameart::modded_looks).
#![cfg(all(feature = "zip", feature = "gameart"))]

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::gameart::{modded, modded_looks};
use kiln_manage::paths::DataDirs;
use kiln_manage::task::NoProgress;
use kiln_manage::{library, profile, quick};
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::io::Write;
use std::path::{Path, PathBuf};

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn scratch(tag: &str) -> Scratch {
    let p = std::env::temp_dir().join(format!("km-editor-pkg-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Scratch(p)
}

const ID: &str = "race-pack";
const RETEXTURED: &str = "010932d7-557d-4dd5-9960-e538ff6e1c9e";

fn put(p: &Path, b: &[u8]) {
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, b).unwrap();
}

fn png(rgba: [u8; 4]) -> Vec<u8> {
    let mut out = Vec::new();
    let mut e = png::Encoder::new(&mut out, 8, 8);
    e.set_color(png::ColorType::Rgba);
    e.set_depth(png::BitDepth::Eight);
    e.write_header().unwrap().write_image_data(&rgba.repeat(64)).unwrap();
    out
}

fn glb(json: &Value) -> Vec<u8> {
    let mut j = serde_json::to_vec(json).unwrap();
    while j.len() % 4 != 0 {
        j.push(b' ');
    }
    let mut b = b"glTF".to_vec();
    b.extend_from_slice(&2u32.to_le_bytes());
    b.extend_from_slice(&((20 + j.len()) as u32).to_le_bytes());
    b.extend_from_slice(&(j.len() as u32).to_le_bytes());
    b.extend_from_slice(b"JSON");
    b.extend_from_slice(&j);
    b
}

/// A small race pack: a data pack item with its own icon, an assets.json icon and retexture, hair (a .glb), ears (a
/// .gltf with a buffer and a picture), a rigid hat whose joint only its blocks file says, a colour and a preset.
fn mod_files(version: &str) -> BTreeMap<String, Vec<u8>> {
    let j = |v: Value| serde_json::to_vec(&v).unwrap();
    let mut f = BTreeMap::new();
    let mut add = |name: &str, b: Vec<u8>| {
        f.insert(name.to_string(), b);
    };
    add("kiln.mod.json", j(json!({ "id": ID, "name": "Race Pack", "version": version, "apiVersion": "0.2", "entryAssembly": "Mod.dll" })));
    add("Mod.dll", b"MZ\0\0<Module>\0BodyPartBlock\0Kiln.Blocks\0".to_vec());
    add("content/items.json", br#"{ // comments are fine
        "items": { "add": [
            { "guid": "7b7c5f14-2a9c-4b7e-9a3f-10e2bb6e12c9", "name": "Race_Token", "displayName": "Race Token", "icon": "icons/token.png" },
            { "guid": "11111111-2222-3333-4444-555555555555", "name": "Race_Charm", "displayName": "Race Charm" },
        ] } }"#.to_vec());
    add("icons/token.png", png([10, 20, 30, 255]));
    add("assets/charm.png", png([200, 10, 10, 255]));
    add("assets/retex.png", png([1, 2, 3, 255]));
    add("assets/assets.json", j(json!({ "entries": [
        { "kind": "icon", "guid": "11111111-2222-3333-4444-555555555555", "file": "charm.png" },
        { "kind": "texture", "guid": RETEXTURED, "type": "keen::UiTextureResource", "file": "retex.png" } ] })));
    add("blocks/races.json", j(json!({ "format": 1,
        "characterColors": { "ember": { "name": "Ember", "kind": "skin", "color": "#b8452c" } },
        "hair": { "brow": { "name": "Elven Brow" } },
        "bodyParts": { "ears": { "name": "Elf Ears" },
            "hat": { "name": "Hat", "look": { "model": "models/hat.glb", "attach": "Head" } } },
        "characterPresets": { "elf": { "name": "Elf", "group": "Race", "base": "Preset 06" } } })));
    add("models/brow.glb", glb(&json!({ "asset": { "version": "2.0" }, "meshes": [{ "extras": { "targetNames": ["Female"] } }] })));
    add("models/hat.glb", glb(&json!({ "asset": { "version": "2.0" } })));
    add("models/ears.gltf", j(json!({ "asset": { "version": "2.0" }, "buffers": [{ "uri": "ears.bin" }],
        "images": [{ "uri": "../textures/ears.png" }] })));
    add("models/ears.bin", b"ear bytes".to_vec());
    add("textures/ears.png", png([9, 9, 9, 255]));
    add("pics/elf.png", png([40, 50, 60, 255]));
    f
}

/// The block report Kiln.Blocks writes when the game has loaded the mod.
fn report(game: &Path) {
    let model = |p: &str| modded_looks::derive_guid(ID, "model", p);
    let item = |guid: &str, name: &str| json!([{ "guid": guid, "name": name }]);
    put(&modded_looks::report_path(game, ID), &serde_json::to_vec(&json!({ "format": 1, "mod": ID, "blocks": {
        "brow": { "items": item("41111111-2222-3333-4444-555555555555", "Race_Brow"), "bodyLook": "hair",
            "worn": { "model": model("models/brow") } },
        "ears": { "items": item("51111111-2222-3333-4444-555555555555", "Race_Ears"), "bodyPart": "Ears",
            "worn": { "model": model("models/ears") } },
        "hat": { "items": item("61111111-2222-3333-4444-555555555555", "Race_Hat"), "bodyPart": "Head",
            "worn": { "model": model("models/hat") } },
        "ember": { "characterColor": { "id": "0x7f00c001", "kind": "Skin", "color": "#b8452c", "tips": "#b8452c" } },
        "elf": { "characterPreset": { "id": "0x7f00d001", "group": "Race", "base": "0x8dda1c5c", "parts": {}, "preview": "pics/elf.png" } } } }))
    .unwrap());
}

#[derive(Clone, Copy, PartialEq, Debug)]
enum As {
    Folder,
    Package,
}

fn pack(files: &BTreeMap<String, Vec<u8>>, to: &Path) {
    std::fs::create_dir_all(to.parent().unwrap()).unwrap();
    let mut z = zip::ZipWriter::new(std::fs::File::create(to).unwrap());
    for (name, data) in files {
        z.start_file(name.as_str(), zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(data).unwrap();
    }
    z.finish().unwrap();
}

/// The mod as a folder `<parent>/race-pack` or a package `<parent>/race-pack.kiln`.
fn lay(files: &BTreeMap<String, Vec<u8>>, parent: &Path, how: As) -> PathBuf {
    match how {
        As::Folder => {
            let dir = parent.join(ID);
            for (name, data) in files {
                put(&dir.join(name), data);
            }
            dir
        }
        As::Package => {
            let p = parent.join(format!("{ID}.kiln"));
            pack(files, &p);
            p
        }
    }
}

struct Setup {
    _s: Scratch,
    root: PathBuf,
    dirs: DataDirs,
    game: GameInstall,
    art: PathBuf,
}

fn setup(tag: &str, mode: PathMode) -> Setup {
    let s = scratch(tag);
    let root = s.0.clone();
    let g = root.join("game");
    std::fs::create_dir_all(g.join("kiln/config")).unwrap();
    std::fs::write(g.join("enshrouded.exe"), "MZ").unwrap();
    let platform = if mode == PathMode::Native { Platform::Windows } else { Platform::Proton };
    let game = GameInstall { id: "client".into(), kind: GameKind::Client, path: g, exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform, prefix: None, build_id: None, exe_sha256: None,
        steam_flavor: None, path_mode: mode, source: "manual".into() };
    let art = root.join("editor-assets");
    put(&art.join("icons/Consumable_Grenade_icon.webp"), b"x");
    put(&art.join(modded::ICON_INDEX), json!({ RETEXTURED: "Consumable_Grenade" }).to_string().as_bytes());
    Setup { dirs: DataDirs::at(root.join("data")), _s: s, root, game, art }
}

/// What the Editor reads of the built overlay: items, icon overrides, looks and every copied icon, model and picture.
#[derive(Debug, PartialEq)]
struct Seen {
    items: Value,
    icons: Value,
    looks: Value,
    files: BTreeMap<String, Vec<u8>>,
}

fn walk(dir: &Path, rel: &str, out: &mut BTreeMap<String, Vec<u8>>) {
    for e in std::fs::read_dir(dir).unwrap().flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        let r = if rel.is_empty() { name } else { format!("{rel}/{name}") };
        if e.path().is_dir() {
            walk(&e.path(), &r, out);
        } else if !["items.json", "source.json", "looks.json"].contains(&r.as_str()) {
            out.insert(r, std::fs::read(e.path()).unwrap());
        }
    }
}

fn read_json(p: &Path) -> Value {
    serde_json::from_slice(&std::fs::read(p).unwrap()).unwrap()
}

fn build(s: &Setup, game: Option<&GameInstall>) -> (modded::ModdedInputs, modded::ModdedInfo, Seen) {
    let inp = modded::collect_inputs(&s.dirs, game);
    let info = modded::build(&inp, &s.art, &mut NoProgress).unwrap();
    assert!(modded::current(&inp, &s.art), "an unchanged set is current");
    let out = s.art.join("modded");
    let items = read_json(&out.join("items.json"));
    let mut files = BTreeMap::new();
    walk(&out, "", &mut files);
    let seen = Seen { items: items["items"].clone(), icons: items["icons"].clone(), looks: read_json(&out.join("looks.json")), files };
    (inp, info, seen)
}

/// Everything a whole race pack must give, whichever way it is installed.
fn assert_whole(info: &modded::ModdedInfo, seen: &Seen, how: &str) {
    assert_eq!(info.problems, Vec::<String>::new(), "{how}");
    assert_eq!(info.items, 2, "{how}");
    assert_eq!(info.icons, 3, "{how}: the pack's icon, the assets.json icon and the retexture");
    assert_eq!(seen.icons.as_array().unwrap().len(), 1, "{how}");
    let looks = &seen.looks;
    assert_eq!(looks["problems"], json!([]), "{how}");
    assert_eq!(looks["mods"].as_array().unwrap().len(), 1, "{how}: {looks}");
    assert_eq!(looks["mods"][0]["name"], "Race Pack", "{how}");
    assert_eq!(looks["items"].as_array().unwrap().len(), 3, "{how}: {looks}");
    let item = |k: &str| looks["items"].as_array().unwrap().iter().find(|i| i["key"] == format!("{ID}:{k}")).unwrap().clone();
    assert_eq!(item("brow")["model"], json!({ "gltf": "modded/looks/race-pack/models/brow.glb", "morphs": ["Female"], "attach": null }), "{how}");
    assert_eq!(item("brow")["displayName"], "Elven Brow", "{how}");
    assert_eq!(item("ears")["model"]["gltf"], "modded/looks/race-pack/models/ears.gltf", "{how}");
    assert_eq!(item("hat")["model"]["attach"], "Head", "{how}: the joint the mod's blocks file names");
    assert_eq!(looks["colors"][0]["name"], "Ember", "{how}");
    assert_eq!(looks["presets"][0]["preview"], "modded/looks/race-pack/pics/elf.png", "{how}");
    assert_eq!(seen.files["looks/race-pack/models/ears.bin"], b"ear bytes", "{how}");
    assert!(seen.files.contains_key("looks/race-pack/textures/ears.png"), "{how}");
}

/// The mod dropped into `<game>/kiln/mods/`.
fn dropped(how: As) -> Seen {
    let s = setup(&format!("dropin-{how:?}"), PathMode::Copy);
    lay(&mod_files("1.0.0"), &s.game.path.join("kiln/mods"), how);
    report(&s.game.path);
    let (inp, info, seen) = build(&s, Some(&s.game));
    assert_eq!(inp.mods.iter().map(|m| (m.id.as_str(), m.origin.as_str())).collect::<Vec<_>>(), [(ID, "game")], "{how:?}");
    assert_whole(&info, &seen, &format!("drop-in {how:?}"));
    seen
}

#[test]
fn a_dropped_in_package_gives_what_the_folder_gives() {
    assert_eq!(dropped(As::Package), dropped(As::Folder));
}

/// The mod added as the launcher adds it (Library, profile, game). `again` also leaves the same mod in `kiln/mods`.
fn added(how: As, mode: PathMode, again: bool) -> Seen {
    let tag = format!("profile-{how:?}-{mode:?}-{again}");
    let s = setup(&tag, mode);
    let source = lay(&mod_files("1.0.0"), &s.root.join("download"), how);
    let r = quick::add_with(&s.dirs, &s.game, &[source], false, &mut NoProgress).unwrap();
    assert!(r.applied, "{tag}");
    if again {
        lay(&mod_files("1.0.0"), &s.game.path.join("kiln/mods"), how);
    }
    report(&s.game.path);
    let (inp, info, seen) = build(&s, Some(&s.game));
    // one mod once: the profile's copy, not also the Library's (and for a package, not also the drop-in)
    let listed: Vec<(&str, &str)> = inp.mods.iter().map(|m| (m.id.as_str(), m.origin.as_str())).collect();
    if again && how == As::Folder {
        assert_eq!(listed[0], (ID, "profile"), "{tag}");
    } else {
        assert_eq!(listed, [(ID, "profile")], "{tag}: {:?}", inp.mods);
    }
    assert_eq!(info.mods, ["race-pack (profile)"], "{tag}");
    assert_whole(&info, &seen, &tag);
    seen
}

#[test]
fn a_package_in_the_profile_gives_what_the_folder_gives() {
    for mode in [PathMode::Copy, PathMode::Native] {
        assert_eq!(added(As::Package, mode, false), added(As::Folder, mode, false), "{mode:?}");
    }
}

#[test]
fn a_package_in_the_profile_the_library_and_the_drop_in_folder_counts_once() {
    assert_eq!(added(As::Package, PathMode::Copy, true), added(As::Folder, PathMode::Copy, true));
}

/// The mod only in the Library (no profile, no game copy): the newest version's content.
fn stored(how: As) -> Seen {
    let s = setup(&format!("library-{how:?}"), PathMode::Copy);
    for version in ["1.0.0", "1.1.0"] {
        let source = lay(&mod_files(version), &s.root.join(version), how);
        library::import(&s.dirs, &[source], &mut NoProgress).unwrap();
    }
    report(&s.game.path);
    let (inp, info, seen) = build(&s, Some(&s.game));
    assert_eq!(inp.mods.len(), 1, "{how:?}: {:?}", inp.mods);
    assert!(inp.mods[0].dir.to_string_lossy().contains("1.1.0+"), "{how:?}: {:?}", inp.mods);
    assert_eq!(info.mods, ["race-pack (library)"], "{how:?}");
    assert_whole(&info, &seen, &format!("library {how:?}"));
    seen
}

#[test]
fn a_package_in_the_library_gives_what_the_folder_gives() {
    assert_eq!(stored(As::Package), stored(As::Folder));
}

/// Switched off in the profile, the mod gives the same either way.
fn switched_off(how: As) -> Seen {
    let s = setup(&format!("off-{how:?}"), PathMode::Copy);
    let source = lay(&mod_files("1.0.0"), &s.root.join("download"), how);
    quick::add_with(&s.dirs, &s.game, &[source], false, &mut NoProgress).unwrap();
    let id = profile::read_game_profile(&s.game.path).unwrap().unwrap().id;
    let mut p = profile::get(&s.dirs, &id).unwrap();
    p.mods.kiln[0].enabled = false;
    profile::save(&s.dirs, &p).unwrap();
    profile::activate(&s.dirs, &id, &s.game).unwrap();
    report(&s.game.path);
    build(&s, Some(&s.game)).2
}

#[test]
fn a_switched_off_package_is_treated_as_the_folder_is() {
    assert_eq!(switched_off(As::Package), switched_off(As::Folder));
}

/// A mod of code alone (no content/, no assets.json), enabled and not loaded by the game yet.
fn code_only(how: As) -> Value {
    let s = setup(&format!("code-{how:?}"), PathMode::Copy);
    let mut files = mod_files("1.0.0");
    files.retain(|n, _| n == "kiln.mod.json" || n == "Mod.dll");
    lay(&files, &s.game.path.join("kiln/mods"), how);
    let (inp, _, seen) = build(&s, Some(&s.game));
    assert_eq!((inp.mods.len(), inp.looks.len()), (0, 1), "{how:?}: {inp:?}");
    assert_eq!(seen.looks["mods"][0]["pending"], true, "{how:?}: {}", seen.looks);
    seen.looks
}

#[test]
fn a_package_of_code_alone_is_listed_as_the_folder_is() {
    assert_eq!(code_only(As::Package), code_only(As::Folder));
}

#[test]
fn a_changed_package_is_no_longer_current() {
    let s = setup("changed", PathMode::Copy);
    let at = lay(&mod_files("1.0.0"), &s.game.path.join("kiln/mods"), As::Package);
    report(&s.game.path);
    let (inp, _, _) = build(&s, Some(&s.game));
    let mut files = mod_files("1.0.0");
    files.insert("content/more.json".into(), br#"{ "items": { "add": [
        { "guid": "22222222-2222-3333-4444-555555555555", "name": "Race_More" } ] } }"#.to_vec());
    pack(&files, &at);
    assert!(!modded::current(&inp, &s.art), "the package changed");
    let (inp, info, _) = build(&s, Some(&s.game));
    assert_eq!(info.items, 3);
    std::fs::remove_file(&at).unwrap();
    assert!(!modded::current(&modded::collect_inputs(&s.dirs, Some(&s.game)), &s.art), "the package is gone");
    assert!(!modded::current(&inp, &s.art));
}

#[test]
fn a_mod_that_cannot_be_read_is_named_in_problems() {
    let s = setup("broken", PathMode::Copy);
    let mods = s.game.path.join("kiln/mods");
    lay(&mod_files("1.0.0"), &mods, As::Package);
    report(&s.game.path);
    put(&mods.join("torn.kiln"), b"PK\x03\x04 half a download");
    // an entry that names a place outside the package: the install's checks refuse the whole file
    let mut bad = zip::ZipWriter::new(std::fs::File::create(mods.join("escape.kiln")).unwrap());
    for (name, data) in [("kiln.mod.json", br#"{"id":"escape","name":"Escape","version":"1.0.0"}"#.as_slice()), ("content/a.json", b"{}"), ("../x", b"x")] {
        bad.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
        bad.write_all(data).unwrap();
    }
    bad.finish().unwrap();
    // files a folder mod cannot be read by are named too
    put(&mods.join("typo/kiln.mod.json"), br#"{"id":"typo","name":"Typo","version":"1.0.0"}"#);
    put(&mods.join("typo/content/items.json"), b"{}");
    put(&mods.join("typo/assets/assets.json"), b"{ not json");
    let (_, info, seen) = build(&s, Some(&s.game));
    assert_eq!(info.items, 2, "the good package still gives its items: {:?}", info.problems);
    assert_eq!(seen.looks["items"].as_array().unwrap().len(), 3);
    for name in ["torn.kiln", "escape.kiln", "assets.json"] {
        assert!(info.problems.iter().any(|p| p.contains(name)), "{name}: {:?}", info.problems);
    }
    // the file a mod author looks into names the packages too, each once in the build's list
    for name in ["torn.kiln", "escape.kiln"] {
        assert!(seen.looks["problems"].as_array().unwrap().iter().any(|p| p.as_str().unwrap().contains(name)), "{name}: {}", seen.looks);
        assert_eq!(info.problems.iter().filter(|p| p.contains(name)).count(), 1, "{name}: {:?}", info.problems);
    }
}

#[test]
fn a_profile_entry_whose_files_are_gone_is_named_in_problems() {
    let s = setup("gone", PathMode::Copy);
    let game = &s.game.path;
    put(&game.join("kiln/profile.json"), json!({ "mods": { "kiln": [
        { "id": "vanished", "version": "1.0.0", "path": "profiles/x/kiln/vanished.kiln", "hash": "kdh1:00", "enabled": true },
        { "id": "off", "version": "1.0.0", "path": "profiles/x/kiln/off.kiln", "hash": "kdh1:00", "enabled": false } ] } })
        .to_string().as_bytes());
    let (_, info, _) = build(&s, Some(&s.game));
    assert_eq!(info.problems.len(), 1, "{:?}", info.problems);
    assert!(info.problems[0].contains("vanished"), "{:?}", info.problems);
}
