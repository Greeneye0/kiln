//! Library records of packaged mods (`.kiln`) that a launcher before 0.2.0-dev.32.23 wrote (KR-T6WX, KR-5CZZ): such a
//! launcher put a Crucible pack's packaged mod (kiln.mod.json, mod-icon.png, `<id>.kiln`) into its Library as a folder
//! mod, with a record that names no file. 0.2.0-dev.33.18 found those entries by their hash when the pack was updated
//! (nothing downloaded, nothing imported) and wrote the folders, not the packages, into the game's profile.json:
//! Kiln.Host then looked for MoreFlameAltars.dll / KilnShaper.dll beside the package and failed both mods.
#![cfg(feature = "zip")]

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::modpack::pack;
use kiln_manage::paths::DataDirs;
use kiln_manage::profile;
use kiln_manage::task::NoProgress;
use serde_json::Value;
use std::io::Write;
use std::path::{Path, PathBuf};

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = kiln_manage::util::make_tree_writable(&self.0);
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn scratch(tag: &str) -> Scratch {
    let p = std::env::temp_dir().join(format!("km-stale-kiln-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Scratch(p)
}

fn zip(path: &Path, entries: &[(&str, &[u8])]) {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    let mut z = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
    for (name, data) in entries {
        z.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(data).unwrap();
    }
    z.finish().unwrap();
}

const ICON: &[u8] = include_bytes!("../../../launcher/src/assets/mod-icons/default-other.png");

fn manifest(id: &str, version: &str, dll: &str) -> String {
    format!(r#"{{"id":"{id}","name":"{id} name","version":"{version}","apiVersion":"0.2","entryAssembly":"{dll}"}}"#)
}

const SHAPER_MANIFEST: &str = r#"{"id":"kiln-shaper","name":"Kiln Shaper","version":"1.5.1","apiVersion":"0.2","entryAssembly":"KilnShaper.dll","icon":"icons/shaper-wand.png"}"#;
const WAND: &[u8] = include_bytes!("../../../launcher/src/assets/mod-icons/default-kiln.png");

/// `<dir>/<id>.kiln` as Kiln.Sdk packs a mod: its manifest, its code and the conventional icon (which a Library mirrors).
fn package(dir: &Path, id: &str, version: &str, dll: &str) -> PathBuf {
    let path = dir.join("packages").join(format!("{id}.kiln"));
    zip(&path, &[("kiln.mod.json", manifest(id, version, dll).as_bytes()), (dll, b"MZ code"), ("mod-icon.png", ICON)]);
    path
}

/// `<dir>/packages/kiln-shaper.kiln` as Kiln Shaper 1.5.1 is packed (Crucible's pack 24US-Z4K8): its manifest names an
/// `icon` in a subfolder (icons/shaper-wand.png, which a Library mirrors beside the package, as mod-icon.png), and it
/// holds a second icon the manifest does not name (not mirrored), two assemblies, locales and blocks.
fn shaper_package(dir: &Path) -> PathBuf {
    let path = dir.join("packages").join("kiln-shaper.kiln");
    zip(&path, &[("KilnShaper.dll", b"MZ code"), ("KilnShaper.Core.dll", b"MZ core"), ("kiln.mod.json", SHAPER_MANIFEST.as_bytes()),
        ("mod-icon.png", ICON), ("locales/en.json", b"{}"), ("icons/shaper-brush.png", ICON), ("icons/shaper-wand.png", WAND),
        ("blocks/shaper-scaled.json", b"{}")]);
    path
}

/// The files of a Library folder (relative, `/`), sorted.
fn files_of(folder: &Path) -> Vec<String> {
    let mut out = Vec::new();
    let mut pending = vec![folder.to_path_buf()];
    while let Some(dir) = pending.pop() {
        for e in std::fs::read_dir(&dir).unwrap().flatten() {
            if e.file_type().unwrap().is_dir() { pending.push(e.path()); continue; }
            out.push(e.path().strip_prefix(folder).unwrap().to_string_lossy().replace('\\', "/"));
        }
    }
    out.sort();
    out
}

/// A game client. `Platform::Windows`: the profile names Library paths (native path mode, Colt's and AlphaNovaLight's
/// games); `Platform::Proton` without a prefix: it names Kiln's copies in the game (copy mode).
fn game(path: &Path, platform: Platform) -> GameInstall {
    std::fs::create_dir_all(path.join("kiln")).unwrap();
    std::fs::write(path.join("enshrouded.exe"), b"MZ").unwrap();
    let path_mode = if platform == Platform::Windows { PathMode::Native } else { PathMode::Copy };
    GameInstall { id: "colt".into(), kind: GameKind::Client, path: path.to_path_buf(), exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform, prefix: None, build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode, source: "manual".into() }
}

fn record_file(dirs: &DataDirs, r: &LibraryRef) -> PathBuf {
    kiln_manage::util::with_suffix(&library::path_of(dirs, r).unwrap(), ".json")
}

fn raw_record(dirs: &DataDirs, r: &LibraryRef) -> Value {
    serde_json::from_slice(&std::fs::read(record_file(dirs, r)).unwrap()).unwrap()
}

/// The record as a launcher that did not know `.kiln` wrote it for the same Library folder (0.2.0-dev.31.33): no `file`,
/// no `contentHash`; the folder (kiln.mod.json, mod-icon.png, `<id>.kiln`) and its hash are the same.
fn make_old_record(dirs: &DataDirs, r: &LibraryRef) {
    let mut rec = raw_record(dirs, r);
    let o = rec.as_object_mut().unwrap();
    assert!(o.remove("file").is_some() && o.remove("contentHash").is_some(), "{rec:?}");
    std::fs::write(record_file(dirs, r), serde_json::to_vec_pretty(&rec).unwrap()).unwrap();
    assert!(raw_record(dirs, r).get("file").is_none());
}

fn install_req(file: &Path) -> pack::InstallRequest {
    serde_json::from_value(serde_json::json!({ "source": { "type": "path", "path": file }, "consent": true, "activate": true })).unwrap()
}

fn update_req(pid: &str, file: &Path) -> pack::UpdateRequest {
    serde_json::from_value(serde_json::json!({ "profile": pid, "source": { "type": "path", "path": file }, "consent": true })).unwrap()
}

struct Packs {
    refs: Vec<LibraryRef>,
    v106: PathBuf,
    v108: PathBuf,
}

/// AlphaNovaLight's side: an up-to-date Library and pack ShroudScrappersModded built as 1.0.6 and 1.0.8, both with the
/// same two packaged mods (Crucible's index names each by its Library hash and its contentHash).
fn author_packs(root: &Path) -> Packs {
    let author = DataDirs::at(root.join("author"));
    let pkgs = [package(root, "more-flame-altars", "0.5.11", "MoreFlameAltars.dll"), shaper_package(root)];
    let refs = library::import(&author, &pkgs, &mut NoProgress).unwrap().imported;
    assert_eq!(refs.len(), 2);
    let mut p = profile::create(&author, "ShroudScrappersModded", None).unwrap();
    for r in &refs {
        p.mods.kiln.push(profile::ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true });
    }
    profile::save(&author, &p).unwrap();
    let build = |version: &str| {
        let req = pack::BuildRequest { profile: p.id.clone(), version: version.into(), ..Default::default() };
        let built = pack::build(&author, &req, &root.join(format!("pack-{version}")), &mut NoProgress).unwrap();
        let index = serde_json::to_value(&built.index).unwrap();
        for m in index["mods"].as_array().unwrap() {
            assert!(m.get("contentHash").is_some(), "the pack names each mod as a package: {m}");
        }
        built.file
    };
    Packs { refs, v106: build("1.0.6"), v108: build("1.0.8") }
}

/// Colt's Library and game before 33.18: the pack installed and loaded, its two Library entries with the records an
/// older launcher wrote.
fn colt_before(root: &Path, packs: &Packs, platform: Platform) -> (DataDirs, GameInstall, String) {
    let colt = DataDirs::at(root.join("colt"));
    let g = game(&root.join("game"), platform);
    kiln_manage::game::write_record(&colt, &g, None).unwrap();
    let installed = pack::install(&colt, Some(&g), &install_req(&packs.v106), &mut NoProgress).unwrap();
    // Shaper's Library folder as Colt's holds it (and as Crucible stores it): the manifest's icon in its subfolder
    let shaper = packs.refs.iter().find(|r| r.id == "kiln-shaper").unwrap();
    assert_eq!(files_of(&library::path_of(&colt, shaper).unwrap()),
        ["icons/shaper-wand.png", "kiln-shaper.kiln", "kiln.mod.json", "mod-icon.png"]);
    for r in &packs.refs {
        make_old_record(&colt, r);
    }
    (colt, g, installed.profile.id)
}

fn assert_profile_names_packages(colt: &DataDirs, g: &GameInstall, refs: &[LibraryRef]) {
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(f.mods.kiln.len(), refs.len());
    for r in refs {
        let entry = f.mods.kiln.iter().find(|m| m.id == r.id).unwrap();
        let folder = library::path_of(colt, r).unwrap();
        let package = format!("{}.kiln", r.id);
        if f.path_mode == Some(PathMode::Native) {
            assert_eq!(Path::new(&entry.path), folder.join(&package), "{}: profile.json must name the package, not its Library folder", r.id);
        } else {
            assert_eq!(entry.path, format!("profiles/{}/kiln/{package}", f.id), "{}: profile.json must name the package's copy", r.id);
            assert_eq!(std::fs::read(g.path.join("kiln").join(&entry.path)).unwrap(), std::fs::read(folder.join(&package)).unwrap());
            assert!(!g.path.join("kiln").join(format!("profiles/{}/kiln/{}", f.id, r.id)).exists(), "no copy of the package's folder");
        }
        // healed on disk, once: file and contentHash, as an import of the .kiln writes them
        let raw = raw_record(colt, r);
        assert_eq!(raw["file"], format!("{}.kiln", r.id), "{raw}");
        let rec = library::record(colt, r).unwrap();
        assert_eq!(rec.file.as_deref(), Some(format!("{}.kiln", r.id).as_str()));
        assert_eq!(raw["contentHash"].as_str(), rec.content_hash.as_deref());
        assert_eq!(entry.hash, rec.content_hash, "{}: the profile names the package's own identity", r.id);
        assert_ne!(rec.content_hash.as_deref(), Some(r.hash.as_str()));
    }
}

/// The reports' sequence: old records (0.2.0-dev.31.33), then 33.18 updates the pack 1.0.6 -> 1.0.8. Both mods are in
/// the Library by their hash (nothing downloaded, nothing imported), and the profile written into the game must name
/// `<id>.kiln` (33.18 wrote the Library folders).
#[test]
fn an_old_launchers_records_matched_by_a_pack_update_put_the_packages_into_the_profile() {
    for (tag, platform, mode) in [("update-native", Platform::Windows, PathMode::Native), ("update-copy", Platform::Proton, PathMode::Copy)] {
        let s = scratch(tag);
        let packs = author_packs(&s.0);
        let (colt, g, pid) = colt_before(&s.0, &packs, platform);
        let out = pack::update_now(&colt, &update_req(&pid, &packs.v108), &mut |_| Ok(false), &mut NoProgress).unwrap();
        let updated = out.updated.expect("the update stands");
        assert!(updated.imported.is_empty(), "the Library had both mods by their hash: {:?}", updated.imported);
        assert_eq!(out.activated.len(), 1, "written into Colt's game: {:?}", out.not_activated);
        assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().path_mode, Some(mode));
        assert_profile_names_packages(&colt, &g, &packs.refs);
    }
}

/// Colt's game as it is now: old records, and a profile.json that 33.18 wrote with the Library folders. The fixed
/// launcher repairs it on its own: its watcher at startup and Play both look at the active profile
/// (profile::refresh_active), which renders it again and writes it when it differs.
#[test]
fn a_profile_that_names_package_folders_is_repaired_without_the_player() {
    let s = scratch("repair");
    let packs = author_packs(&s.0);
    let (colt, g, pid) = colt_before(&s.0, &packs, Platform::Windows);
    // what 33.18 wrote (Colt's profile.json, generation 11): the folders, with their Library hashes
    let file = g.path.join("kiln/profile.json");
    let mut written: Value = serde_json::from_slice(&std::fs::read(&file).unwrap()).unwrap();
    for m in written["mods"]["kiln"].as_array_mut().unwrap() {
        let r = packs.refs.iter().find(|r| m["id"] == r.id.as_str()).unwrap();
        m["path"] = library::path_of(&colt, r).unwrap().display().to_string().into();
        m["hash"] = r.hash.clone().into();
    }
    std::fs::write(&file, serde_json::to_vec_pretty(&written).unwrap()).unwrap();
    assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().id, pid);
    let a = profile::refresh_active(&colt, &g).unwrap();
    assert!(a.is_some_and(|a| a.profile_id == pid), "the profile is written again");
    assert_profile_names_packages(&colt, &g, &packs.refs);
    // and it stays as it is now
    let generation = profile::read_game_profile(&g.path).unwrap().unwrap().generation;
    profile::refresh_active(&colt, &g).unwrap();
    assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().generation, generation);
}

/// Colt's own path (alpha-pack-shaper): he switched to another profile, removed the pack (the Library keeps its mods,
/// with the old records) and installed it again. The reinstall finds both entries by their hash (nothing imported) and
/// the profile it writes names the packages.
#[test]
fn a_pack_removed_and_installed_again_over_old_records_names_the_packages() {
    let s = scratch("reinstall");
    let packs = author_packs(&s.0);
    let (colt, g, pid) = colt_before(&s.0, &packs, Platform::Windows);
    let mine = profile::create(&colt, "My mods", None).unwrap();
    profile::activate(&colt, &mine.id, &g).unwrap();
    pack::uninstall(&colt, &pid).unwrap();
    // the Library kept both entries; this launcher healed their records as it read them, 33.18 left them old
    for r in &packs.refs {
        assert!(library::path_of(&colt, r).unwrap().is_dir(), "the Library kept {}", r.id);
        make_old_record(&colt, r);
    }
    let again = pack::install(&colt, Some(&g), &install_req(&packs.v108), &mut NoProgress).unwrap();
    assert!(again.imported.is_empty(), "both found by their hash: {:?}", again.imported);
    assert!(again.activation.is_some());
    assert_profile_names_packages(&colt, &g, &packs.refs);
}

fn folder_import(dirs: &DataDirs, src: &Path) -> LibraryRef {
    library::import(dirs, &[src.to_path_buf()], &mut NoProgress).unwrap().imported.remove(0)
}

fn profile_with(dirs: &DataDirs, r: &LibraryRef) -> profile::Profile {
    let mut p = profile::create(dirs, &format!("p {}", r.id), None).unwrap();
    p.mods.kiln.push(profile::ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true });
    profile::save(dirs, &p).unwrap()
}

/// Every other shape of a record that names no file is left as it is (record and profile entry as before), never
/// guessed: a folder with a package and a DLL, a folder mod's opaque `<id>.kiln`, another kind's entry with a `.kiln`,
/// a missing folder. A packaged mod's folder whose files changed is not healed either, and is never written into a
/// profile as a folder: activation stops with what to do.
#[test]
fn other_records_without_a_file_are_left_as_they_are() {
    let s = scratch("shapes");
    let dirs = DataDirs::at(s.0.join("data"));
    let g = game(&s.0.join("game"), Platform::Windows);
    let pkg = package(&s.0, "more-flame-altars", "0.5.11", "MoreFlameAltars.dll");
    let check_left = |r: &LibraryRef, before: &Value| {
        assert_eq!(&raw_record(&dirs, r), before, "{}: the record is not written", r.id);
        assert_eq!(library::record(&dirs, r).unwrap().file, None);
    };

    // a folder mod with its DLL and a package of its id beside it: a folder mod as far as Kiln can tell
    let both = s.0.join("both");
    std::fs::create_dir_all(&both).unwrap();
    std::fs::write(both.join("kiln.mod.json"), manifest("more-flame-altars", "0.5.11", "MoreFlameAltars.dll")).unwrap();
    std::fs::write(both.join("MoreFlameAltars.dll"), b"MZ code").unwrap();
    std::fs::copy(&pkg, both.join("more-flame-altars.kiln")).unwrap();
    let r = folder_import(&dirs, &both);
    let before = raw_record(&dirs, &r);
    assert!(before.get("file").is_none(), "{before}");
    let p = profile_with(&dirs, &r);
    let f = profile::render(&dirs, &p, &g, PathMode::Native).unwrap();
    assert_eq!(Path::new(&f.mods.kiln[0].path), library::path_of(&dirs, &r).unwrap(), "a folder mod stays a folder");
    check_left(&r, &before);

    // a folder mod that carries an opaque file named like a package (and no DLL)
    let opaque = s.0.join("opaque");
    std::fs::create_dir_all(&opaque).unwrap();
    std::fs::write(opaque.join("kiln.mod.json"), r#"{"id":"opaque-data","name":"Opaque data","version":"1.0.0","apiVersion":"0.2"}"#).unwrap();
    std::fs::write(opaque.join("opaque-data.kiln"), b"opaque example data").unwrap();
    let r = folder_import(&dirs, &opaque);
    let before = raw_record(&dirs, &r);
    let p = profile_with(&dirs, &r);
    let f = profile::render(&dirs, &p, &g, PathMode::Native).unwrap();
    assert_eq!(Path::new(&f.mods.kiln[0].path), library::path_of(&dirs, &r).unwrap());
    check_left(&r, &before);

    // another kind's entry with a .kiln in its folder
    let native = s.0.join("native");
    std::fs::create_dir_all(&native).unwrap();
    std::fs::write(native.join("native.json"), r#"{"format":1,"id":"some-native","name":"Some native","version":"1.0.0","side":"both","dlls":["some.dll"],"phase":"early"}"#).unwrap();
    std::fs::write(native.join("some.dll"), b"MZ").unwrap();
    std::fs::copy(&pkg, native.join("some-native.kiln")).unwrap();
    let r = folder_import(&dirs, &native);
    assert_eq!(r.kind, ModKind::Native);
    let before = raw_record(&dirs, &r);
    check_left(&r, &before);

    // a packaged mod's Library entry with an old record whose files changed since (its manifest edited)
    let r = library::import(&dirs, &[pkg.clone()], &mut NoProgress).unwrap().imported.remove(0);
    make_old_record(&dirs, &r);
    let folder = library::path_of(&dirs, &r).unwrap();
    std::fs::write(folder.join("kiln.mod.json"), format!("{}\n", manifest("more-flame-altars", "0.5.11", "MoreFlameAltars.dll"))).unwrap();
    let before = raw_record(&dirs, &r);
    check_left(&r, &before);
    let p = profile_with(&dirs, &r);
    let e = profile::render(&dirs, &p, &g, PathMode::Native).unwrap_err();
    assert!(e.message.contains("was not put into the game's profile") && e.message.contains("more-flame-altars.kiln")
        && e.message.contains("Remove") && e.message.contains("changed since it was imported"), "{}", e.message);
    assert!(profile::activate(&dirs, &p.id, &g).is_err(), "no profile.json naming the folder");
    assert!(profile::read_game_profile(&g.path).unwrap().is_none());
    check_left(&r, &before);

    // the same entry with its folder gone: the record is left as it is
    std::fs::rename(&folder, s.0.join("moved-away")).unwrap();
    check_left(&r, &before);
}

/// A packaged mod's Library folder imported as a folder (Crucible's stored files unzipped and added by hand, as an older
/// launcher's import did) is that package from the start.
#[test]
fn a_packaged_mods_library_folder_imported_as_a_folder_is_the_package() {
    let s = scratch("wrapper");
    let dirs = DataDirs::at(s.0.join("data"));
    let pkg = shaper_package(&s.0);
    let r = library::import(&DataDirs::at(s.0.join("other")), &[pkg.clone()], &mut NoProgress).unwrap().imported.remove(0);
    let wrapper = s.0.join("wrapper");
    std::fs::create_dir_all(wrapper.join("icons")).unwrap();
    std::fs::write(wrapper.join("kiln.mod.json"), SHAPER_MANIFEST).unwrap();
    std::fs::write(wrapper.join("mod-icon.png"), ICON).unwrap();
    std::fs::write(wrapper.join("icons/shaper-wand.png"), WAND).unwrap();
    std::fs::copy(&pkg, wrapper.join("kiln-shaper.kiln")).unwrap();
    let imported = folder_import(&dirs, &wrapper);
    assert_eq!(imported, r, "the same Library entry as the .kiln's import");
    let raw = raw_record(&dirs, &imported);
    assert_eq!(raw["file"], "kiln-shaper.kiln", "{raw}");
    assert_eq!(library::record(&dirs, &imported).unwrap().content_hash, library::record(&DataDirs::at(s.0.join("other")), &r).unwrap().content_hash);
}

/// The guard stops only an entry that cannot run as it would be written. Never: a switched-off entry (it is not loaded:
/// written as before, and the profile with it), or a data mod's folder that carries a package of its id beside its own
/// files. A data mod's package folder that cannot be proven to be the package is stopped, as a code mod's is.
#[test]
fn switched_off_entries_and_data_folders_are_never_stopped() {
    let s = scratch("never-stopped");
    let dirs = DataDirs::at(s.0.join("data"));
    let g = game(&s.0.join("game"), Platform::Windows);
    kiln_manage::game::write_record(&dirs, &g, None).unwrap();

    // a packaged mod's old entry that cannot be healed (its files changed), switched off, beside a working folder mod
    let pkg = package(&s.0, "more-flame-altars", "0.5.11", "MoreFlameAltars.dll");
    let broken = library::import(&dirs, &[pkg], &mut NoProgress).unwrap().imported.remove(0);
    make_old_record(&dirs, &broken);
    let broken_folder = library::path_of(&dirs, &broken).unwrap();
    std::fs::write(broken_folder.join("kiln.mod.json"), format!("{}\n", manifest("more-flame-altars", "0.5.11", "MoreFlameAltars.dll"))).unwrap();
    let plain = s.0.join("plain");
    std::fs::create_dir_all(&plain).unwrap();
    std::fs::write(plain.join("kiln.mod.json"), manifest("plain-mod", "1.0.0", "Plain.dll")).unwrap();
    std::fs::write(plain.join("Plain.dll"), b"MZ plain").unwrap();
    let plain = folder_import(&dirs, &plain);
    let mut p = profile::create(&dirs, "Mixed", None).unwrap();
    p.mods.kiln.push(profile::ProfileMod { id: broken.id.clone(), version: broken.version.clone(), hash: broken.hash.clone(), enabled: false });
    p.mods.kiln.push(profile::ProfileMod { id: plain.id.clone(), version: plain.version.clone(), hash: plain.hash.clone(), enabled: true });
    let p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &g).expect("a switched-off entry never stops the profile");
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    let off = f.mods.kiln.iter().find(|m| m.id == broken.id).unwrap();
    assert!(!off.enabled);
    assert_eq!(Path::new(&off.path), broken_folder, "written as before: it is not loaded");
    // switched on, it stops with what to do
    let mut p = profile::get(&dirs, &p.id).unwrap();
    p.mods.kiln[0].enabled = true;
    let p = profile::save(&dirs, &p).unwrap();
    let e = profile::activate(&dirs, &p.id, &g).unwrap_err();
    assert!(e.message.contains("was not put into the game's profile"), "{}", e.message);

    // a data mod's folder with its own files and a package of its id (its build output): a folder mod, as before
    let data_pkg = s.0.join("data-pkg").join("data-mod.kiln");
    let data_manifest = r#"{"id":"data-mod","name":"Data mod","version":"1.0.0","apiVersion":"0.2"}"#;
    zip(&data_pkg, &[("kiln.mod.json", data_manifest.as_bytes()), ("notes.txt", b"data")]);
    let data = s.0.join("data-mod");
    std::fs::create_dir_all(&data).unwrap();
    std::fs::write(data.join("kiln.mod.json"), data_manifest).unwrap();
    std::fs::write(data.join("notes.txt"), b"data").unwrap();
    std::fs::copy(&data_pkg, data.join("data-mod.kiln")).unwrap();
    let data = folder_import(&dirs, &data);
    assert!(raw_record(&dirs, &data).get("file").is_none());
    let p = profile_with(&dirs, &data);
    let f = profile::render(&dirs, &p, &g, PathMode::Native).unwrap();
    assert_eq!(Path::new(&f.mods.kiln[0].path), library::path_of(&dirs, &data).unwrap(), "a folder mod stays a folder");

    // a data mod's package folder (Crucible's: kiln.mod.json, mod-icon.png, the package) whose icon changed: stopped
    let wrapped = library::import(&dirs, &[data_pkg], &mut NoProgress).unwrap().imported.remove(0);
    make_old_record(&dirs, &wrapped);
    let folder = library::path_of(&dirs, &wrapped).unwrap();
    std::fs::write(folder.join("mod-icon.png"), ICON).unwrap();
    let p = profile_with(&dirs, &wrapped);
    let e = profile::render(&dirs, &p, &g, PathMode::Native).unwrap_err();
    assert!(e.message.contains("was not put into the game's profile") && e.message.contains("data-mod.kiln"), "{}", e.message);
}
