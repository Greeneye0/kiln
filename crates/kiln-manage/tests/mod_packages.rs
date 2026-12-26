#![cfg(feature = "zip")]
use kiln_manage::{library, paths::DataDirs, task::NoProgress};
use std::io::Write;
use std::path::{Path, PathBuf};

struct Scratch(PathBuf);
impl Drop for Scratch { fn drop(&mut self) { let _ = std::fs::remove_dir_all(&self.0); } }
fn scratch(tag: &str) -> Scratch {
    let p = std::env::temp_dir().join(format!("km-package-{tag}-{}", std::process::id()));
    std::fs::create_dir_all(&p).unwrap();
    Scratch(p)
}
fn zip(path: &Path, entries: &[(&str, &[u8])]) {
    let mut z = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
    for (name, data) in entries {
        z.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(data).unwrap();
    }
    z.finish().unwrap();
}
const MANIFEST: &[u8] = br#"{"id":"pack-test","name":"Pack Test","version":"1.2.3","apiVersion":"0.2","entryAssembly":"Mod.dll","icon":"icons/mod.png"}"#;

#[test]
fn package_and_release_zip_keep_code_and_bakes_inside_the_package() {
    let s = scratch("import");
    let package = s.0.join("mod.KILN");
    zip(&package, &[("kiln.mod.json", MANIFEST), ("Mod.dll", b"code"), ("blocks/generated/a.json", b"baked")]);
    let detected = library::detect(&package).unwrap();
    assert_eq!(detected.kind, library::DetectKind::Kiln);
    assert_eq!(detected.name.as_deref(), Some("Pack Test"));
    let dirs = DataDirs::at(s.0.join("data"));
    let r = library::import(&dirs, &[package.clone()], &mut NoProgress).unwrap();
    let imported = r.imported.first().expect("a package is a managed mod");
    let folder = library::path_of(&dirs, imported).unwrap();
    assert_eq!(std::fs::read(folder.join("pack-test.kiln")).unwrap(), std::fs::read(&package).unwrap());
    assert!(!folder.join("Mod.dll").exists());
    assert!(!folder.join("blocks").exists());
    assert_eq!(library::list(&dirs, None).unwrap()[0].name, "Pack Test");
    let release = s.0.join("release.zip");
    zip(&release, &[("pack-test-1.2.3.kiln", &std::fs::read(&package).unwrap())]);
    let again = library::import(&dirs, &[release], &mut NoProgress).unwrap();
    assert_eq!(again.existing, r.imported);
    // A modpack is not a mod, even if its name resembles one.
    let pack = s.0.join("mod.kilnpack");
    zip(&pack, &[("kiln-modpack.json", b"{}")]);
    assert_ne!(library::detect(&pack).unwrap().kind, library::DetectKind::Kiln);
}

#[test]
fn unsafe_package_entries_are_refused_without_importing_anything() {
    let s = scratch("unsafe");
    let dirs = DataDirs::at(s.0.join("data"));
    for bad in ["../escape", "/absolute", "C:/drive", "a/../../escape", "a\\..\\escape", "MOD.dll"] {
        let p = s.0.join("bad.kiln");
        zip(&p, &[("kiln.mod.json", MANIFEST), ("Mod.dll", b"code"), (bad, b"bad")]);
        assert!(library::import(&dirs, &[p], &mut NoProgress).is_err(), "accepted {bad}");
    }
    assert!(library::list(&dirs, None).unwrap().is_empty());
}

#[test]
fn mod_list_keeps_folder_and_package_and_explains_folder_wins() {
    use kiln_manage::{found, game::{GameInstall, GameKind, PathMode, Platform}, profile};
    let s = scratch("list");
    let d = DataDirs::at(s.0.join("data"));
    let g = s.0.join("game");
    std::fs::create_dir_all(g.join("kiln/mods/dev")).unwrap();
    std::fs::write(g.join("kiln/mods/dev/kiln.mod.json"), MANIFEST).unwrap();
    zip(&g.join("kiln/mods/pack.kiln"), &[("kiln.mod.json", MANIFEST)]);
    let p = found::with_dropin(&profile::create(&d, "Packages", None).unwrap(), kiln_manage::manifest::ModKind::Kiln);
    let install = GameInstall { id: "test".into(), kind: GameKind::Client, path: g, exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Windows, prefix: None, build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
    let r = found::scan(&d, &install, &p);
    assert_eq!(r.mods.len(), 2);
    let package = r.mods.iter().find(|m| m.path.ends_with(".kiln")).unwrap();
    assert_eq!(package.state, found::FoundState::Off);
    assert_eq!(package.reason, "package-folder-conflict");
}

#[test]
fn package_updates_replace_the_profile_copy_and_preserve_settings_and_data() {
    use kiln_manage::{game::{GameInstall, GameKind, PathMode, Platform}, profile, quick};
    let s = scratch("update");
    let d = DataDirs::at(s.0.join("data"));
    let g = s.0.join("game");
    std::fs::create_dir_all(g.join("kiln/config")).unwrap();
    std::fs::create_dir_all(g.join("kiln/data/pack-test")).unwrap();
    std::fs::write(g.join("enshrouded.exe"), "MZ").unwrap();
    let install = GameInstall { id: "test".into(), kind: GameKind::Client, path: g.clone(), exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None, build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
    let package = s.0.join("pack-test.kiln");
    let icon = include_bytes!("../../../launcher/src/assets/mod-icons/default-other.png");
    // 1.2.4 adds launcher-only art (kiln#345)
    let custom = include_bytes!("../../../launcher/src/assets/mod-icons/default-kiln.png");
    for version in ["1.2.3", "1.2.4"] {
        let manifest = String::from_utf8(MANIFEST.to_vec()).unwrap().replace("1.2.3", version);
        let mut files = vec![("kiln.mod.json", manifest.as_bytes()), ("Mod.dll", version.as_bytes()), ("icons/mod.png", icon.as_slice())];
        if version == "1.2.4" { files.push(("launcher-icon.png", custom)); }
        zip(&package, &files);
        let r = quick::add_with(&d, &install, &[package.clone()], false, &mut NoProgress).unwrap();
        assert!(r.applied);
        let f = profile::read_game_profile(&g).unwrap().unwrap();
        let m = &f.mods.kiln[0];
        assert_eq!(m.version.as_deref(), Some(version));
        assert_eq!(m.path, format!("profiles/{}/kiln/pack-test.kiln", f.id));
        assert_eq!(std::fs::read(g.join("kiln").join(&m.path)).unwrap(), std::fs::read(&package).unwrap());
        let p = profile::get(&d, &f.id).unwrap();
        let m = &p.mods.kiln[0];
        let reference = library::LibraryRef { kind: kiln_manage::manifest::ModKind::Kiln, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
        assert_eq!(library::icon_of(&d, &reference).unwrap().unwrap(), if version == "1.2.4" { custom.as_slice() } else { icon.as_slice() });
        // launcher-icon.png is read from the package, never mirrored into the wrapper: with or without it, the wrapper holds
        // what a launcher that does not know the file stages (the manifest, its declared icon, the package), so the
        // Library hash of this very .kiln is the same for every launcher version (mod_package::wrapper_content_hash)
        let wrapper = library::path_of(&d, &reference).unwrap();
        assert!(!wrapper.join("launcher-icon.png").exists());
        let older = s.0.join(format!("older-launcher-{version}"));
        std::fs::create_dir_all(older.join("icons")).unwrap();
        std::fs::write(older.join("kiln.mod.json"), manifest.as_bytes()).unwrap();
        std::fs::write(older.join("icons/mod.png"), icon).unwrap();
        std::fs::copy(&package, older.join("pack-test.kiln")).unwrap();
        assert_eq!(kiln_manage::hash::mod_identity(&older).unwrap(), reference.hash, "{version}");
        assert_eq!(m.hash, reference.hash); // profile selections remain storage refs
        assert_eq!(f.mods.kiln[0].hash, library::record(&d, &reference).unwrap().content_hash);
        let direct = profile::render(&d, &p, &install, PathMode::Native).unwrap();
        assert_eq!(Path::new(&direct.mods.kiln[0].path), library::path_of(&d, &reference).unwrap().join("pack-test.kiln"));
        if version == "1.2.3" {
            std::fs::write(g.join("kiln/config/pack-test.json"), "settings").unwrap();
            std::fs::write(g.join("kiln/data/pack-test/cache"), "state").unwrap();
        }
    }
    let f = profile::read_game_profile(&g).unwrap().unwrap();
    let mut p = profile::get(&d, &f.id).unwrap();
    // A profile-selected package cannot claim precedence over a same-id development folder.
    std::fs::create_dir_all(g.join("kiln/mods/dev")).unwrap();
    std::fs::write(g.join("kiln/mods/dev/kiln.mod.json"), MANIFEST).unwrap();
    let scan = kiln_manage::found::scan(&d, &install, &p);
    assert_eq!(scan.mods.iter().find(|m| m.path.ends_with("/dev")).unwrap().reason, "package-folder-conflict");
    let selected = &p.mods.kiln[0];
    let active_ref = library::LibraryRef { kind:kiln_manage::manifest::ModKind::Kiln, id:selected.id.clone(), version:selected.version.clone(), hash:selected.hash.clone() };
    kiln_manage::game::write_record(&d, &install, None).unwrap();
    p.mods.kiln.clear();
    profile::save(&d, &p).unwrap();
    assert!(library::users(&d, &active_ref).iter().any(|u| u.contains("active in")), "the Copy profile still protects its package even after its stored selection changes");
    profile::activate(&d, &p.id, &install).unwrap();
    assert!(!g.join("kiln").join(&f.mods.kiln[0].path).exists());
    assert_eq!(std::fs::read_to_string(g.join("kiln/config/pack-test.json")).unwrap(), "settings");
    assert_eq!(std::fs::read_to_string(g.join("kiln/data/pack-test/cache")).unwrap(), "state");
}

#[test]
fn server_package_sync_places_updates_and_removes_only_its_file() {
    use kiln_manage::server::control;
    let s = scratch("server");
    let d = DataDirs::at(s.0.join("library"));
    let game = s.0.join("server");
    let server = serde_json::from_value(serde_json::json!({
        "id":"test", "name":"test", "kind":"local", "dir":game, "port":27140,
        "queryPort":27140, "policy":"any", "source":"launcher"
    })).unwrap();
    let root = game.join("kiln/mods");
    std::fs::create_dir_all(&root).unwrap();
    for path in ["config/settings", "data/pack-test/state"] {
        let path = game.join("kiln").join(path);
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(path, "keep").unwrap();
    }
    let target = root.join("pack-test.kiln");
    for v in ["1.2.3", "1.2.4"] {
        let p = s.0.join(format!("pack-test-{v}.kiln"));
        let manifest = String::from_utf8(MANIFEST.to_vec()).unwrap().replace("1.2.3", v);
        zip(&p, &[("kiln.mod.json", manifest.as_bytes())]);
        let imported = library::import(&d, &[p.clone()], &mut NoProgress).unwrap().imported;
        let list = control::sync(&d, &server, &imported, &mut NoProgress).unwrap();
        assert_eq!(list[0].folder, "pack-test.kiln");
        assert_eq!(list[0].version.as_deref(), Some(v));
        assert_eq!(list[0].source.as_ref(), imported.first());
        assert_eq!(std::fs::read(&target).unwrap(), std::fs::read(p).unwrap());
        assert!(!root.join("pack-test").exists());
        control::set_enabled(&server, "pack-test.kiln", false).unwrap();
        assert!(!target.exists());
        let disabled = control::sync(&d, &server, &imported, &mut NoProgress).unwrap();
        assert!(!disabled[0].enabled);
        control::set_enabled(&server, "pack-test.kiln", true).unwrap();
    }
    std::fs::create_dir_all(root.join("development")).unwrap();
    std::fs::write(root.join("development/kiln.mod.json"), MANIFEST).unwrap();
    let rows = control::mods(&server).unwrap();
    let package = rows.iter().find(|m| m.folder == "pack-test.kiln").unwrap();
    assert_eq!(serde_json::to_value(package).unwrap()["folderConflict"], true);
    control::sync(&d, &server, &[], &mut NoProgress).unwrap();
    assert!(!target.exists());
    for path in ["config/settings", "data/pack-test/state"] {
        assert_eq!(std::fs::read(game.join("kiln").join(path)).unwrap(), b"keep");
    }
}

#[cfg(unix)]
#[test]
fn package_links_in_mirrored_icons_are_refused() {
    let s = scratch("linked-icon");
    let dirs = DataDirs::at(s.0.join("data"));
    let package = s.0.join("packed.kiln");
    let icon = include_bytes!("../../../launcher/src/assets/mod-icons/default-other.png");
    zip(&package, &[("kiln.mod.json", MANIFEST), ("icons/mod.png", icon)]);
    let mods = library::import(&dirs, &[package], &mut NoProgress).unwrap().imported;
    let folder = library::path_of(&dirs, &mods[0]).unwrap();
    let path = folder.join("icons/mod.png");
    std::fs::rename(&path, folder.join("image")).unwrap();
    std::os::unix::fs::symlink(folder.join("image"), path).unwrap();
    assert!(library::icon_of(&dirs, &mods[0]).unwrap().is_none());
}

#[test]
fn package_links_in_windows_archive_attributes_are_refused() {
    let s = scratch("reparse");
    let p = s.0.join("test.kiln");
    zip(&p, &[("kiln.mod.json", MANIFEST)]);
    let mut bytes = std::fs::read(&p).unwrap();
    let header = bytes.windows(4).position(|s| s == b"PK\x01\x02").unwrap();
    bytes[header + 39] |= 4; // FILE_ATTRIBUTE_REPARSE_POINT, in the external attributes
    std::fs::write(&p, bytes).unwrap();
    assert!(kiln_manage::mod_package::validate(&p).is_err());
}

#[test]
fn package_namespace_cannot_be_both_a_file_and_a_directory() {
    let s = scratch("namespace");
    let p = s.0.join("test.kiln");
    for pair in [["assets", "Assets/image.png"], ["Assets/image.png", "assets"]] {
        zip(&p, &[("kiln.mod.json", MANIFEST), (pair[0], b"one"), (pair[1], b"two")]);
        assert!(kiln_manage::mod_package::validate(&p).is_err());
    }
}

#[test]
fn release_wrapper_rejects_colliding_names_before_import() {
    let s = scratch("wrapper");
    let path = s.0.join("release.zip");
    zip(&path, &[("mod.kiln", b"one"), ("MOD.kiln", b"two")]);
    assert!(library::unpack_to_temp(&path, &s.0).is_err());
}

#[test]
fn the_directory_and_local_headers_must_name_the_same_entry() {
    let s = scratch("header");
    let path = s.0.join("header.kiln");
    zip(&path, &[("one.txt", b"one"), ("kiln.mod.json", MANIFEST)]);
    let mut bytes = std::fs::read(&path).unwrap();
    let local = bytes.windows(7).position(|name| name == b"one.txt").unwrap();
    bytes[local..local + 7].copy_from_slice(b"two.txt");
    std::fs::write(&path, bytes).unwrap();
    assert!(kiln_manage::mod_package::validate(&path).is_err());
}

#[test]
fn folder_mod_payload_is_not_interpreted_as_another_install() {
    let s = scratch("opaque");
    std::fs::write(s.0.join("kiln.mod.json"), MANIFEST).unwrap();
    std::fs::write(s.0.join("sample.kiln"), "example data").unwrap();
    assert_eq!(library::detect(&s.0).unwrap().kind, library::DetectKind::Kiln);
}


#[test]
fn package_logical_identity_matches_the_shared_runtime_vector() {
    use kiln_manage::{modpack, state};
    let s = scratch("logical");
    let vector: serde_json::Value = serde_json::from_str(include_str!("../../../schema/fixtures/mod-package/logical-hash.json")).unwrap();
    let expected = vector["hash"].as_str().unwrap();
    let entries: Vec<_> = vector["files"].as_object().unwrap().iter().map(|(p, b)| (p.as_str(), b.as_str().unwrap().as_bytes())).collect();
    let package = s.0.join("test.kiln");
    zip(&package, &entries);
    let dirs = DataDirs::at(s.0.join("data"));
    let r = library::import(&dirs, &[package.clone()], &mut NoProgress).unwrap().imported.remove(0);
    let last: state::LastServer = serde_json::from_value(serde_json::json!({
        "format":1, "written":"test", "outcome":"rejected", "server":{},
        "required":[{"kind":"kiln", "id":"pack-test", "version":"1.2.3", "hash":expected}]
    })).unwrap();
    let preview = modpack::inspect(&dirs, &modpack::ModpackSource::Url { url:"https://example.invalid/pack.zip".into(), sha256:"0".repeat(64) }, Some(&last)).unwrap();
    assert!(preview.missing.is_empty(), "installed package was reported missing: {:?}", preview.missing);
    let rec = library::record(&dirs, &r).unwrap();
    assert_eq!(serde_json::to_value(&rec).unwrap()["contentHash"], expected);
    assert_eq!(serde_json::to_value(&library::list(&dirs, None).unwrap()[0].versions[0]).unwrap()["contentHash"], expected);
    assert_ne!(r.hash, expected, "the immutable storage hash stays separate");
    assert_eq!(kiln_manage::hash::mod_identity(&library::path_of(&dirs, &r).unwrap()).unwrap(), r.hash);
    // A different zip order/compression is different storage, but the same runtime identity.
    let mut reversed = entries.clone(); reversed.reverse();
    zip(&package, &reversed);
    let other = library::import(&dirs, &[package], &mut NoProgress).unwrap().imported.remove(0);
    assert_ne!(r.hash, other.hash);
    assert_eq!(serde_json::to_value(library::record(&dirs, &other).unwrap()).unwrap()["contentHash"], expected);

    // A direct game-side path still selects one immutable ZIP, not every repack of the same logical files.
    use kiln_manage::game::{self, GameInstall, GameKind, PathMode, Platform};
    let install = GameInstall { id:"test".into(), kind:GameKind::Client, path:s.0.join("game"), exe:game::CLIENT_EXE.into(),
        app_id:kiln_manage::CLIENT_APP_ID, library:None, platform:Platform::Proton, prefix:None, build_id:None,
        exe_sha256:None, steam_flavor:None, path_mode:PathMode::Z, source:"manual".into() };
    std::fs::create_dir_all(install.path.join("kiln")).unwrap();
    game::write_record(&dirs, &install, None).unwrap();
    let selected = library::path_of(&dirs, &r).unwrap().join("pack-test.kiln");
    let path = if cfg!(windows) { selected.to_string_lossy().into_owned() } else { kiln_manage::winpath::unix_to_z(&selected).unwrap() };
    std::fs::write(install.path.join("kiln/profile.json"), serde_json::json!({"format":1, "id":"active", "generation":1,
        "mods":{"kiln":[{"id":r.id,"version":r.version,"hash":expected,"path":path}]}}).to_string()).unwrap();
    assert!(!library::users(&dirs, &r).is_empty());
    assert!(library::users(&dirs, &other).is_empty(), "an unselected repack is not in use");
}


#[test]
fn synced_package_and_both_modpack_formats_keep_runtime_identity() {
    use kiln_manage::{manifest::ModKind, modpack::{self, pack}, profile, server::control};
    let s = scratch("roundtrip");
    let dirs = DataDirs::at(s.0.join("data"));
    let game = s.0.join("server");
    std::fs::create_dir_all(game.join("kiln/mods")).unwrap();
    let package = s.0.join("pack-test.kiln");
    let manifest = String::from_utf8(MANIFEST.to_vec()).unwrap().replace("\"icon\":\"icons/mod.png\"", "\"clients\":\"mod\"");
    zip(&package, &[("kiln.mod.json", manifest.as_bytes()), ("Mod.dll", b"code")]);
    let logical = kiln_manage::hash::mod_identity_records([
        kiln_manage::hash::Record { path:"kiln.mod.json".into(), size:manifest.len() as u64, sha256:kiln_manage::hash::sha256_hex(manifest.as_bytes()) },
        kiln_manage::hash::Record { path:"Mod.dll".into(), size:4, sha256:kiln_manage::hash::sha256_hex(b"code") }
    ]).unwrap();
    let r = library::import(&dirs, &[package], &mut NoProgress).unwrap().imported.remove(0);
    let server = serde_json::from_value(serde_json::json!({"id":"test", "name":"test", "kind":"local", "dir":game,
        "port":27140, "queryPort":27140, "policy":"any", "source":"launcher"})).unwrap();
    control::sync(&dirs, &server, &[r.clone()], &mut NoProgress).unwrap();
    let required = modpack::required(&game).unwrap();
    assert_eq!(required.len(), 1, "server sync package must be advertised");
    assert_eq!(required[0].hash, logical);
    let built = modpack::build(&game, &s.0.join("out"), "Packages", "1", &mut NoProgress).unwrap();
    modpack::check_against(&built.manifest, &required).unwrap();
    let mut wrong = required.clone();
    wrong[0].hash = r.hash.clone();
    assert!(modpack::check_against(&built.manifest, &wrong).is_err(), "wrapper hash must not satisfy a runtime requirement");
    let again = modpack::build(&game, &s.0.join("out"), "Packages", "1", &mut NoProgress).unwrap();
    assert_eq!(built.sha256, again.sha256, "package modpacks remain deterministic");
    let preview = modpack::inspect(&dirs, &modpack::ModpackSource::Path { path:built.file.clone(), sha256:None }, None).unwrap();
    assert!(preview.missing.is_empty());
    let target = DataDirs::at(s.0.join("client"));
    let paths = modpack::extract(&built.file, &built.manifest, &s.0.join("unpack")).unwrap();
    let imported = library::import(&target, &paths, &mut NoProgress).unwrap().imported.remove(0);
    assert_eq!(imported.hash, r.hash);
    assert_eq!(library::record(&target, &imported).unwrap().content_hash.as_deref(), Some(logical.as_str()));
    assert!(library::path_of(&target, &imported).unwrap().join("pack-test.kiln").is_file());
    // Crucible's split storage retains its storage ref; importing must still yield a package, not metadata as a mod.
    let mut p = profile::create(&dirs, "Packages", None).unwrap();
    p.mods.kiln.push(profile::ProfileMod { id:r.id.clone(), version:r.version.clone(), hash:r.hash.clone(), enabled:true });
    profile::save(&dirs, &p).unwrap();
    let built = pack::build(&dirs, &pack::BuildRequest { profile:p.id, version:"1.0.0".into(), ..Default::default() }, &s.0.join("crucible"), &mut NoProgress).unwrap();
    let req = serde_json::from_value(serde_json::json!({"source":{"type":"path", "path":built.file}, "consent":true, "activate":false})).unwrap();
    let installed = pack::install(&target, None, &req, &mut NoProgress).unwrap();
    let pm = &installed.profile.mods.kiln[0];
    assert_eq!(pm.hash, r.hash);
    let ref_ = library::LibraryRef { kind:ModKind::Kiln, id:pm.id.clone(), version:pm.version.clone(), hash:pm.hash.clone() };
    assert_eq!(library::record(&target, &ref_).unwrap().content_hash.as_deref(), Some(logical.as_str()));
    // A same-id folder takes over the advertised identity, without changing folder hashing.
    let folder = game.join("kiln/mods/dev");
    std::fs::create_dir_all(&folder).unwrap();
    std::fs::write(folder.join("kiln.mod.json"), manifest).unwrap();
    assert_eq!(modpack::required(&game).unwrap()[0].hash, kiln_manage::hash::mod_identity(&folder).unwrap());
}


#[test]
fn a_folder_mods_same_named_kiln_payload_is_not_a_packaged_mod() {
    use kiln_manage::{modpack::pack, profile};
    let s = scratch("opaque-pack");
    let dirs = DataDirs::at(s.0.join("data"));
    let src = s.0.join("src");
    std::fs::create_dir_all(&src).unwrap();
    std::fs::write(src.join("kiln.mod.json"), MANIFEST).unwrap();
    std::fs::write(src.join("pack-test.kiln"), "opaque example data").unwrap();
    let r = library::import(&dirs, &[src], &mut NoProgress).unwrap().imported.remove(0);
    let mut p = profile::create(&dirs, "Folder", None).unwrap();
    p.mods.kiln.push(profile::ProfileMod { id:r.id.clone(), version:r.version.clone(), hash:r.hash.clone(), enabled:true });
    profile::save(&dirs, &p).unwrap();
    let built = pack::build(&dirs, &pack::BuildRequest { profile:p.id, version:"1.0.0".into(), ..Default::default() }, &s.0.join("out"), &mut NoProgress).unwrap();
    let target = DataDirs::at(s.0.join("receiver"));
    let req = serde_json::from_value(serde_json::json!({"source":{"type":"path", "path":built.file}, "consent":true, "activate":false})).unwrap();
    pack::install(&target, None, &req, &mut NoProgress).unwrap();
    assert!(serde_json::to_value(&built.index).unwrap()["mods"][0].get("contentHash").is_none(), "old hash-only folder format");
    assert!(pack::lacking(&target, &built.index).unwrap().is_empty(), "the installed hash-only pack must match");
    assert_eq!(library::record(&target, &r).unwrap().content_hash, None);
    assert_eq!(std::fs::read_to_string(library::path_of(&target, &r).unwrap().join("pack-test.kiln")).unwrap(), "opaque example data");
}

#[test]
fn logical_hash_edge_vectors() {
    let s = scratch("logical-vectors");
    let vector: serde_json::Value = serde_json::from_str(include_str!("../../../schema/fixtures/mod-package/logical-hash.json")).unwrap();
    let package = s.0.join("vector.kiln");
    for case in vector["cases"].as_array().unwrap() {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&package).unwrap());
        let options = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
        for (name, data) in case["files"].as_object().unwrap() {
            z.start_file(name.as_str(), options).unwrap();
            z.write_all(data.as_str().unwrap().as_bytes()).unwrap();
        }
        for (name, length) in case["zeroBytes"].as_object().into_iter().flatten() {
            use std::io::Read;
            z.start_file(name.as_str(), options).unwrap();
            std::io::copy(&mut std::io::repeat(0).take(length.as_u64().unwrap()), &mut z).unwrap();
        }
        drop(z.finish().unwrap());
        if let Some(hex) = case["zipHex"].as_str() { // legacy CP437: both readers get the exact same ZIP
            std::fs::write(&package, (0..hex.len()).step_by(2).map(|i| u8::from_str_radix(&hex[i..i+2], 16).unwrap()).collect::<Vec<_>>()).unwrap();
        }
        assert_eq!(kiln_manage::mod_package::logical_hash(&package).unwrap(), case["hash"], "{}", case["name"]);
        if case["name"] == "empty" {
            // The empty file set has a defined hash but cannot be installed as a mod.
            assert!(library::import(&DataDirs::at(s.0.join("data")), &[package.clone()], &mut NoProgress).is_err());
        }
    }
}

#[test]
fn library_detects_in_place_package_updates_without_adopting_stale_metadata() {
    let s = scratch("changed-package");
    let dirs = DataDirs::at(s.0.join("data"));
    let package = s.0.join("pack-test.kiln");
    zip(&package, &[("kiln.mod.json", MANIFEST), ("Mod.dll", b"first")]);
    let r = library::import(&dirs, &[package], &mut NoProgress).unwrap().imported.remove(0);
    let folder = library::path_of(&dirs, &r).unwrap();
    let file = folder.join("pack-test.kiln");
    let updated = std::str::from_utf8(MANIFEST).unwrap().replace("1.2.3", "1.2.4");
    zip(&file, &[("kiln.mod.json", updated.as_bytes()), ("Mod.dll", b"second")]);
    // An in-place write changes the payload timestamp, not the parent directory or mirrored manifest.
    std::fs::File::options().write(true).open(&file).unwrap().set_modified(std::time::SystemTime::now() + std::time::Duration::from_secs(5)).unwrap();
    let noticed = library::list(&dirs, None).unwrap()[0].versions[0].changed;
    let adopted = library::take_over_with(&dirs, &r, &mut |_, _| Ok(None)).is_ok();
    assert_eq!((noticed, adopted), (true, false), "notice the edit but do not adopt the new ZIP as its old mirrored version");
    // A code-only edit still has canonical metadata; both hashes must name the new content after take-over.
    zip(&file, &[("kiln.mod.json", MANIFEST), ("Mod.dll", b"second")]);
    let logical = kiln_manage::mod_package::logical_hash(&file).unwrap();
    let new = library::take_over_with(&dirs, &r, &mut |_, _| Ok(None)).unwrap().to;
    assert_ne!(new.hash, r.hash);
    assert_eq!(library::record(&dirs, &new).unwrap().content_hash, Some(logical));
}

#[test]
fn portable_library_inventory_uses_the_actual_folder_or_package() {
    use kiln_manage::manifest::read_kiln;
    let s = scratch("contract-inventory");
    let json = include_bytes!("../../../schema/fixtures/libraries/market.json");
    let source = s.0.join("market");
    std::fs::create_dir_all(&source).unwrap();
    std::fs::write(source.join("kiln.mod.json"), json).unwrap();
    assert!(read_kiln(&source).unwrap_err().to_string().contains("Market.dll"));
    std::fs::write(source.join("Market.dll"), b"metadata-only").unwrap();
    assert!(read_kiln(&source).is_ok());
    std::fs::write(source.join("Extra.dll"), b"copy").unwrap();
    assert!(read_kiln(&source).unwrap_err().to_string().contains("AmbiguousExport"));
    let package = s.0.join("market.kiln");
    zip(&package, &[("kiln.mod.json", json)]);
    assert!(kiln_manage::mod_package::stage(&package, &s.0).is_err());
    zip(&package, &[("kiln.mod.json", json), ("Market.dll", b"metadata-only")]);
    let staged = kiln_manage::mod_package::stage(&package, &s.0).unwrap();
    assert_eq!(read_kiln(staged.path()).unwrap().id, "market");
    // The stage is a manifest mirror. Its side file cannot replace or overrule the archive.
    std::fs::write(staged.path().join("kiln.mod.json"), String::from_utf8_lossy(json).replace("2.3.1", "2.4.0")).unwrap();
    assert!(read_kiln(staged.path()).is_err());
}

#[test]
fn library_migration_uses_the_frozen_generation_and_never_edits_the_input() {
    use kiln_manage::library_tools::{inspect, migrate};
    let s = scratch("library-migrate");
    let original = r#"{// keep my note
    "id":"first", "version":"1", "apiVersion":"0.2",
    }"#;
    let m = s.0.join("kiln.mod.json");
    std::fs::write(&m, original).unwrap();
    let package = s.0.join("first.kiln");
    zip(&package, &[("kiln.mod.json", original.as_bytes()), ("mod-values/item.json", b"{}")]);
    let saved = std::fs::read(&package).unwrap();
    for path in [&s.0, &package, &m] {
        let artifact = inspect(path).unwrap();
        assert_eq!(artifact.gate, Some(0));
        let pin = migrate(path, None, None).unwrap();
        assert_eq!((pin.frozen, pin.proposed, pin.restart_required), (0, 0, false));
        assert!(pin.manifest.contains("keep my note"));
        assert_eq!(kiln_manage::manifest::gate_generation(&pin.manifest).unwrap(), 0);
        let change = migrate(path, Some(0), Some(1)).unwrap();
        assert_eq!((change.frozen, change.proposed, change.restart_required), (0, 1, true));
        assert_eq!(kiln_manage::manifest::gate_generation(&change.manifest).unwrap(), 1);
        assert!(migrate(path, Some(2), None).is_err());
        let with_live = migrate(path, Some(1), None).unwrap();
        assert_eq!(with_live.proposed, 1); // use the actual running generation when supplied
    }
    assert_eq!(std::fs::read_to_string(&m).unwrap(), original);
    assert_eq!(std::fs::read(package).unwrap(), saved);
    for invalid in [
        original.replace("0.2", "0.9"),
        original.replace("0.2", ">=0.3.0"),
        original.replace(r#""id":"first""#, r#""id":"other", "id":"first""#),
        original.replace(r#""id":"first""#, r#""id":"first", "Gate":1"#),
        original.replace(r#""id":"first""#, r#""id":"first", "gate":1, "gate":0"#),
    ] {
        std::fs::write(&m, &invalid).unwrap();
        assert!(migrate(&m, None, None).is_err(), "{invalid}");
    }
}

#[test]
fn community_observation_needs_a_private_matching_fragment_in_every_source() {
    let dir = scratch("function-inventory");
    let m = include_str!("../../../schema/fixtures/libraries/voyager.json");
    let registry = include_str!("../../../schema/fixtures/libraries/observation/gameFunctions.json");
    let fragment = include_str!("../../../schema/fixtures/libraries/observation/sigdb/server.json");
    let root = dir.0.join("voyager");
    std::fs::create_dir_all(root.join("sigdb")).unwrap();
    std::fs::write(root.join("kiln.mod.json"), m).unwrap();
    std::fs::write(root.join("Voyager.dll"), b"metadata-only").unwrap();
    let path = dir.0.join("voyager.kiln");
    let check = |reg: &str, sig: &str, valid: bool| {
        std::fs::write(root.join("gameFunctions.json"), reg).unwrap();
        std::fs::write(root.join("sigdb/server.json"), sig).unwrap();
        zip(&path, &[("kiln.mod.json", m.as_bytes()), ("Voyager.dll", b"metadata-only"),
            ("gameFunctions.json", reg.as_bytes()), ("sigdb/server.json", sig.as_bytes())]);
        for source in [&root, &path] {
            let result = kiln_manage::library_tools::inspect(source);
            assert_eq!(result.is_ok(), valid, "{source:?} {result:?}");
            if let Ok(artifact) = result {
                assert!(!serde_json::to_string(&artifact).unwrap().contains("voyager/depart"));
            }
        }
        assert_eq!(kiln_manage::mod_package::stage(&path, &dir.0).is_ok(), valid);
    };
    check(registry, fragment, true);
    for bad in [
        registry.replace("observe", "cancel"), registry.replace("u32", "opaquePtr"),
        registry.replace("advanced", "service"), registry.replace("sig/voyager/", "sig/other/"),
        registry.replace("\"id\"", "\"order\":{},\"id\""), registry.replace("\"id\"", "\"trusted\":true,\"id\""),
        registry.replace("\"id\"", "\"stableId\":1,\"id\""), registry.replace("rcx", "rdx"),
        registry.replace("\"entries\"", "\"entries\":[], \"entries\""),
    ] { check(&bad, fragment, false); }
    for bad in [
        fragment.replace("voyager/depart", "other/depart"), fragment.replace("u32", "u64"),
        fragment.replace("rcx", "rdx"), fragment.replace("none", "any"), fragment.replace("server", "client"),
        fragment.replace("\"format\"", "\"format\":1, \"format\""), fragment.replace("\"sigs\"", "\"address\":4, \"sigs\""),
        format!("{fragment}{}", " ".repeat(256 * 1024)),
    ] { check(registry, &bad, false); }
}

#[test]
fn a_declared_number_needs_the_pinned_field_in_the_selected_package() {
    let dir = scratch("number-inventory");
    let manifest = include_str!("../../../schema/fixtures/libraries/data/market.json");
    let original = include_str!("../../../mods/samples/Community/MarketPrices/registries/prices.json");
    let cases: Vec<serde_json::Value> = serde_json::from_str(include_str!(
        "../../../schema/fixtures/libraries/data/files.json")).unwrap();
    let root = dir.0.join("market");
    std::fs::create_dir_all(root.join("registries")).unwrap();
    std::fs::write(root.join("kiln.mod.json"), manifest).unwrap();
    std::fs::write(root.join("MarketPrices.dll"), b"metadata-only").unwrap();
    let path = dir.0.join("market.kiln");
    assert!(kiln_manage::library_tools::inspect(&root).is_err(), "missing prices.json");
    let check = |schema: &str, valid: bool| {
        std::fs::write(root.join("registries/prices.json"), schema).unwrap();
        zip(&path, &[("kiln.mod.json", manifest.as_bytes()), ("MarketPrices.dll", b"metadata-only"),
            ("registries/prices.json", schema.as_bytes())]);
        for source in [&root, &path] {
            let result = kiln_manage::library_tools::inspect(source);
            assert_eq!(result.is_ok(), valid, "{source:?} {result:?} {schema}");
        }
        assert_eq!(kiln_manage::mod_package::stage(&path, &dir.0).is_ok(), valid);
    };
    check(original, true);
    for c in cases {
        let changed = original.replace(c["replace"].as_str().unwrap(), c["with"].as_str().unwrap());
        assert_ne!(changed, original);
        check(&changed, c["accept"].as_bool().unwrap());
    }
    check(&format!("{original}{}", " ".repeat(256 * 1024)), false);
}

#[test]
fn large_mod_preview_checks_manifest_but_import_checks_every_entry() {
    let s = scratch("preview");
    let package = s.0.join("mod.kiln");
    let mut w = zip::ZipWriter::new(std::fs::File::create(&package).unwrap());
    let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    w.start_file("kiln.mod.json", opts).unwrap();
    w.write_all(MANIFEST).unwrap();
    w.start_file("Mod.dll", opts).unwrap();
    w.write_all(b"asset-bytes").unwrap();
    w.finish().unwrap();
    let raw = std::fs::read(&package).unwrap();
    let damage = |text: &[u8]| {
        let mut b = raw.clone();
        let at = b.windows(text.len()).position(|w| w == text).unwrap();
        b[at] ^= 1;
        std::fs::write(&package, b).unwrap();
    };
    damage(b"Pack Test"); // still JSON, wrong CRC
    assert!(library::detect(&package).is_err());
    damage(b"asset-bytes");
    assert_eq!(library::detect(&package).unwrap().name.as_deref(), Some("Pack Test"));
    assert!(kiln_manage::quick::validate_import_path(&package).is_err());
    let dirs = DataDirs::at(s.0.join("data"));
    let result = library::import(&dirs, &[package], &mut NoProgress);
    assert!(result.is_err() || result.unwrap().imported.is_empty());
    assert!(library::list(&dirs, None).unwrap().is_empty());
}

#[test]
fn large_mod_preview_needs_one_tree_and_add_checks_both_destinations_first() {
    use kiln_manage::{fetch::with_free_space_for_tests, game::{GameInstall, GameKind, PathMode, Platform}, quick};
    let s = scratch("add-space");
    let d = DataDirs::at(s.0.join("data"));
    let g = s.0.join("game");
    std::fs::create_dir_all(g.join("kiln/config")).unwrap();
    std::fs::write(g.join("enshrouded.exe"), "MZ").unwrap();
    let install = GameInstall { id: "test".into(), kind: GameKind::Client, path: g, exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None, build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
    let p = s.0.join("mod.kiln");
    let mut w = zip::ZipWriter::new(std::fs::File::create(&p).unwrap());
    let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    w.start_file("kiln.mod.json", opts).unwrap();
    w.write_all(MANIFEST).unwrap();
    w.start_file("Mod.dll", opts).unwrap();
    w.write_all(&vec![0; 1 << 20]).unwrap();
    w.finish().unwrap();
    let archive = s.0.join("mod.zip");
    std::fs::copy(&p, &archive).unwrap();
    // Enough for either side alone. Nothing should appear in the Library.
    with_free_space_for_tests(Some(517 << 19), || {
        let err = quick::add_with(&d, &install, &[p], false, &mut NoProgress).unwrap_err();
        assert!(err.detail.unwrap()["neededBytes"].as_u64().unwrap() > 259 << 20);
        assert!(library::list(&d, None).unwrap().is_empty());
    });
    with_free_space_for_tests(Some(515 << 19), || {
        assert_eq!(library::detect(&archive).unwrap().kind, library::DetectKind::Kiln);
        assert!(library::import(&d, &[archive], &mut NoProgress).is_err());
    });
}

#[test]
fn large_mod_publisher_uses_the_release_asset_limit() {
    use kiln_manage::publish::policy;
    assert_eq!(policy::MAX_ZIP_BYTES, (2u64 << 30) - 1);
    assert!(policy::MAX_MEMBER_BYTES >= 3 << 30 && policy::MAX_EXPANDED_BYTES >= 10 << 30);
}

#[test]
fn large_mod_limits_keep_sizes_past_four_gib() {
    use kiln_manage::{modpack, nexus, quick};
    // The generated reader in mod_size::tests exercises the stream itself without a multi-GiB allocation.
    let size = (10u64 << 30) + 17;
    for limit in [quick::MAX_IMPORT_FILE, quick::MAX_IMPORT_BYTES, modpack::pack::MAX_FILE,
        modpack::pack::MAX_EXPANDED, modpack::check::MAX_PACK, modpack::MAX_DOWNLOAD,
        nexus::MAX_DOWNLOAD, nexus::install::MAX_UNPACKED] {
        assert!(limit > size, "{limit} cuts off {size}");
    }
    #[cfg(feature = "http")]
    assert!(kiln_manage::install_link::MAX_PACKAGE_BYTES > size);
}

#[test]
fn large_mod_zip64_directory_is_accepted_but_an_excessive_count_is_not() {
    let s = scratch("zip64");
    let path = s.0.join("mod.zip");
    zip(&path, &[("M.dll", b"abc")]);
    let mut b = std::fs::read(&path).unwrap();
    let mut end = b.split_off(b.len() - 22);
    let offset = b.len() as u64;
    b.extend_from_slice(b"PK\x06\x06");
    b.extend_from_slice(&44u64.to_le_bytes());
    b.extend_from_slice(&[45, 0, 45, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
    b.extend_from_slice(&1u64.to_le_bytes());
    b.extend_from_slice(&1u64.to_le_bytes());
    for field in [&end[12..16], &end[16..20]] {
        b.extend_from_slice(&u64::from(u32::from_le_bytes(field.try_into().unwrap())).to_le_bytes());
    }
    b.extend_from_slice(b"PK\x06\x07\0\0\0\0");
    b.extend_from_slice(&offset.to_le_bytes());
    b.extend_from_slice(&1u32.to_le_bytes());
    end[8..20].fill(255);
    b.extend_from_slice(&end);
    std::fs::write(&path, &b).unwrap();
    kiln_manage::quick::validate_import_path(&path).unwrap();
    b[offset as usize + 32..offset as usize + 40].copy_from_slice(&10001u64.to_le_bytes());
    std::fs::write(&path, b).unwrap();
    assert!(kiln_manage::quick::validate_import_path(&path).is_err());
}

#[test]
fn large_mod_checks_space_before_staging_and_unpacking() {
    use kiln_manage::{fetch::with_free_space_for_tests, mod_package};
    let s = scratch("space");
    let p = s.0.join("test.kiln");
    zip(&p, &[("kiln.mod.json", MANIFEST), ("Mod.dll", b"code")]);
    let c = mod_package::content(&p).unwrap();
    let target = s.0.join("content");
    let parent = s.0.join("library");
    with_free_space_for_tests(Some(1), || {
        let error = mod_package::stage(&p, &parent).err().expect("no room for another copy");
        assert!(error.message.contains("free") && error.message.contains("1 B"), "{error}");
        assert!(c.unpack(&p, &target).is_err());
    });
    assert!(!target.exists() && !parent.exists());
    assert!(p.exists());
}

#[test]
fn large_mod_cancel_during_import_leaves_no_entry() {
    struct Cancel(bool);
    impl kiln_manage::task::Progress for Cancel {
        fn report(&mut self, _: Option<f32>, text: &str) {
            if text.contains("MiB") { self.0 = true; }
        }
        fn canceled(&self) -> bool { self.0 }
    }
    let s = scratch("stop");
    let p = s.0.join("test.kiln");
    let mut w = zip::ZipWriter::new(std::fs::File::create(&p).unwrap());
    let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    w.start_file("kiln.mod.json", opts).unwrap();
    w.write_all(MANIFEST).unwrap();
    w.start_file("Mod.dll", opts).unwrap();
    std::io::copy(&mut std::io::Read::take(std::io::repeat(1), 9 << 20), &mut w).unwrap();
    w.finish().unwrap();
    let d = DataDirs::at(s.0.join("data"));
    assert_eq!(library::import(&d, &[p], &mut Cancel(false)).unwrap_err().code, kiln_manage::ErrorCode::Canceled);
    assert!(library::list(&d, None).unwrap().is_empty());
}

#[test]
fn large_mod_cancel_game_copy_keeps_the_previous_version() {
    use kiln_manage::{game::{GameInstall, GameKind, PathMode, Platform}, profile, quick};
    struct Stop(bool);
    impl kiln_manage::task::Progress for Stop {
        fn report(&mut self, _: Option<f32>, text: &str) {
            if text.starts_with("Copying to the game (") { self.0 = true; }
        }
        fn canceled(&self) -> bool { self.0 }
    }
    let s = scratch("stop-game");
    let d = DataDirs::at(s.0.join("data"));
    let g = s.0.join("game");
    std::fs::create_dir_all(g.join("kiln/config")).unwrap();
    std::fs::write(g.join("enshrouded.exe"), "MZ").unwrap();
    let install = GameInstall { id: "test".into(), kind: GameKind::Client, path: g.clone(), exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None, build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
    let p = s.0.join("update.kiln");
    zip(&p, &[("kiln.mod.json", MANIFEST), ("Mod.dll", b"first")]);
    quick::add_with(&d, &install, std::slice::from_ref(&p), false, &mut NoProgress).unwrap();
    let original = std::fs::read(&p).unwrap();
    let manifest = std::str::from_utf8(MANIFEST).unwrap().replace("1.2.3", "1.2.4");
    let mut w = zip::ZipWriter::new(std::fs::File::create(&p).unwrap());
    let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    w.start_file("kiln.mod.json", opts).unwrap();
    w.write_all(manifest.as_bytes()).unwrap();
    w.start_file("Mod.dll", opts).unwrap();
    w.write_all(&vec![1; 5 << 20]).unwrap();
    w.finish().unwrap();
    let e = quick::add_with(&d, &install, &[p], false, &mut Stop(false)).unwrap_err();
    assert_eq!(e.code, kiln_manage::ErrorCode::Canceled);
    let f = profile::read_game_profile(&g).unwrap().unwrap();
    assert_eq!(f.mods.kiln[0].version.as_deref(), Some("1.2.3"));
    assert_eq!(std::fs::read(g.join("kiln").join(&f.mods.kiln[0].path)).unwrap(), original);
    assert_eq!(profile::get(&d, &f.id).unwrap().mods.kiln[0].version, "1.2.3");
}
