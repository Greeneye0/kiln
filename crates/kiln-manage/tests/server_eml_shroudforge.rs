//! Bug 8 (audit round 2, point 18): EML mods on a dedicated server where Kiln runs ShroudForge go into ShroudForge's
//! mods folder with `extended.mod.json` (`"enabled": true`) instead of `kiln/eml/mods/` where they never load, and
//! launcher-owned copies already in `kiln/eml/mods/` move there automatically without ever touching hand-placed,
//! player-changed, or colliding folders.

use kiln_manage::engine_mods;
use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::modpack;
use kiln_manage::paths::DataDirs;
use kiln_manage::server::add;
use kiln_manage::server::instance::ServerInstance;
use kiln_manage::server::{control, manage, run};
use kiln_manage::shroudforge;
use kiln_manage::task::{NoProgress, Progress};
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-server-eml-sf-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}
fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}
fn instance(path: &Path, backups: &Path) -> ServerInstance {
    std::fs::create_dir_all(path.join("kiln")).unwrap();
    serde_json::from_value(serde_json::json!({
        "id": "t", "name": "t", "kind": "local", "dir": path, "backupDir": backups,
        "port": 27140, "queryPort": 27140, "wine": null, "policy": "any", "source": "launcher", "remote": null
    })).unwrap()
}
/// Installs the plugin DLL markers that tell Kiln it can host ShroudForge on this server.
fn with_hosted_sf_plugins(server: &Path) {
    put(server, "kiln/plugins/kiln-shroudforge.dll", b"sf plugin");
    put(server, "kiln/plugins/shroudforge/shroudforge-runtime.dll", b"sf runtime");
}
fn make_eml(root: &Path, id: &str, ver: &str) -> PathBuf {
    let d = root.join(format!("src/eml-{id}-{ver}"));
    put(&d, "mod.json", format!(r#"{{"id":"{id}","name":"{id}","version":"{ver}"}}"#).as_bytes());
    put(&d, "src/mod.lua", format!("-- {id} {ver}\nreturn {{}}").as_bytes());
    d
}
fn make_sf(root: &Path, id: &str, ver: &str) -> PathBuf {
    let d = root.join(format!("src/sf-{id}-{ver}"));
    put(&d, "mod.json", format!(r#"{{"id":"{id}","name":"{id}","version":"{ver}"}}"#).as_bytes());
    put(&d, "extended.mod.json", br#"{"schemaVersion":1,"launcher":"SF","enabled":false,"targets":["client","server"],"settings":{}}"#);
    put(&d, "src/mod.lua", b"return {}");
    d
}
fn import_one(dirs: &DataDirs, path: &Path) -> LibraryRef {
    let rep = library::import(dirs, &[path.to_path_buf()], &mut NoProgress).unwrap();
    rep.imported.into_iter().chain(rep.existing).next().expect("imported ref")
}

struct Notes(Vec<String>);
impl Progress for Notes {
    fn report(&mut self, _fraction: Option<f32>, message: &str) {
        self.0.push(message.to_string());
    }
    fn canceled(&self) -> bool { false }
}

#[test]
fn empty_path_server_root_guard_returns_default_eml_root() {
    assert_eq!(engine_mods::server_sf_eml_folder(Path::new("")), None);
    assert_eq!(engine_mods::server_root(ModKind::Eml, Path::new("")), Some(PathBuf::from("kiln/eml/mods")));
}

#[test]
fn eml_mod_lands_in_shroudforge_folder_with_switch_on_and_stays_owned_switchable_removable_and_advertised() {
    let t = tmp("direct");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server, &t.0.join("backups"));
    with_hosted_sf_plugins(&server);

    // Install an enabled ShroudForge mod so Kiln hosts ShroudForge on this server
    let sf = import_one(&dirs, &make_sf(&t.0, "sf-core", "1.0.0"));
    add::add(&dirs, &inst, &[sf], &mut NoProgress).unwrap();
    assert_eq!(engine_mods::server_root(ModKind::Eml, &server), Some(server.join("mods")));

    // Add an EML mod: goes straight into mods/stacks with extended.mod.json enabled: true
    let eml = import_one(&dirs, &make_eml(&t.0, "stacks", "1.0.0"));
    let added = add::add(&dirs, &inst, &[eml.clone()], &mut NoProgress).unwrap();
    assert!(server.join("mods/stacks/mod.json").is_file(), "EML mod must land in mods/");
    assert!(!server.join("kiln/eml/mods/stacks").exists(), "must not land in kiln/eml/mods");
    let sf_mod = shroudforge::read_mod(&server.join("mods/stacks")).unwrap();
    assert!(sf_mod.extended && sf_mod.enabled && sf_mod.launcher.as_deref() == Some("EML"), "{sf_mod:?}");

    // Listed as enabled & launcher-owned, and advertised in client_mods
    let listed = added.mods.iter().find(|m| m.id == "stacks").expect("stacks listed");
    assert_eq!((listed.kind, listed.enabled, listed.source.as_ref()), (Some(ModKind::Eml), true, Some(&eml)));
    assert!(modpack::client_mods(&server).unwrap().iter().any(|m| m.kind == ModKind::Eml && m.id == "stacks"));

    // Switch off -> kiln/disabled/eml/stacks; switch back on -> mods/stacks with enabled: true and still owned
    control::set_enabled(&inst, "stacks", false).unwrap();
    assert!(!server.join("mods/stacks").exists() && server.join("kiln/disabled/eml/stacks/mod.json").is_file());
    control::set_enabled(&inst, "stacks", true).unwrap();
    assert!(server.join("mods/stacks/mod.json").is_file());
    assert!(shroudforge::read_mod(&server.join("mods/stacks")).unwrap().enabled);
    let listed = control::mods(&inst).unwrap();
    let stacks = listed.iter().find(|m| m.id == "stacks").unwrap();
    assert_eq!((stacks.enabled, stacks.source.as_ref()), (true, Some(&eml)));

    // Remove via manage::remove (uses locate + control::roots)
    let rem = manage::remove(&dirs, &inst, &[manage::ModTarget { kind: Some(ModKind::Eml), folder: "stacks".into() }],
        manage::RemoveOptions::default(), &mut NoProgress).unwrap();
    assert!(rem.mods.iter().all(|m| m.id != "stacks"), "{:?}", rem.mods);
    assert!(!server.join("mods/stacks").exists());
}

#[test]
fn already_synced_eml_mod_moves_to_shroudforge_folder_on_sf_add_switch_on_and_server_start() {
    // 1. EML synced into kiln/eml/mods first, then SF mod added -> moves with player config preserved
    let t = tmp("move-add");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server, &t.0.join("backups"));
    with_hosted_sf_plugins(&server);

    let eml = import_one(&dirs, &make_eml(&t.0, "stacks", "1.0.0"));
    add::add(&dirs, &inst, &[eml.clone()], &mut NoProgress).unwrap();
    assert!(server.join("kiln/eml/mods/stacks/mod.json").is_file());
    put(&server, "kiln/eml/mods/stacks/config.txt", b"multiplier=10\n");

    let sf = import_one(&dirs, &make_sf(&t.0, "sf-core", "1.0.0"));
    add::add(&dirs, &inst, &[sf], &mut NoProgress).unwrap();
    assert!(!server.join("kiln/eml/mods/stacks").exists(), "moved out of kiln/eml/mods");
    assert!(server.join("mods/stacks/mod.json").is_file(), "moved into mods/");
    assert_eq!(std::fs::read(server.join("mods/stacks/config.txt")).unwrap(), b"multiplier=10\n", "mod settings kept");
    assert!(shroudforge::read_mod(&server.join("mods/stacks")).unwrap().enabled);
    let listed = control::mods(&inst).unwrap();
    assert_eq!(listed.iter().find(|m| m.id == "stacks").unwrap().source.as_ref(), Some(&eml), "still owned after move");

    // 2. EML in kiln/eml/mods, SF switched off -> switching SF on moves EML to mods/
    let t2 = tmp("move-switch");
    let dirs2 = DataDirs::at(t2.0.join("data"));
    let server2 = t2.0.join("server");
    let inst2 = instance(&server2, &t2.0.join("backups"));
    with_hosted_sf_plugins(&server2);
    let sf2 = import_one(&dirs2, &make_sf(&t2.0, "sf-core", "1.0.0"));
    add::add(&dirs2, &inst2, &[sf2], &mut NoProgress).unwrap();
    control::set_enabled(&inst2, "sf-core", false).unwrap();
    let eml2 = import_one(&dirs2, &make_eml(&t2.0, "stacks", "1.0.0"));
    add::add(&dirs2, &inst2, &[eml2.clone()], &mut NoProgress).unwrap();
    assert!(server2.join("kiln/eml/mods/stacks/mod.json").is_file(), "SF is off so EML starts in kiln/eml/mods");
    control::set_enabled(&inst2, "sf-core", true).unwrap();
    assert!(!server2.join("kiln/eml/mods/stacks").exists() && server2.join("mods/stacks/mod.json").is_file());
    assert!(shroudforge::read_mod(&server2.join("mods/stacks")).unwrap().enabled);

    // 3. EML in kiln/eml/mods + shroudforge/state.json applied -> server::run::start_via moves it before spawn
    let t3 = tmp("move-start");
    let dirs3 = DataDirs::at(t3.0.join("data"));
    let server3 = t3.0.join("server");
    let inst3 = instance(&server3, &t3.0.join("backups"));
    with_hosted_sf_plugins(&server3);
    put(&server3, "enshrouded_server.exe", b"exe");
    let eml3 = import_one(&dirs3, &make_eml(&t3.0, "stacks", "1.0.0"));
    add::add(&dirs3, &inst3, &[eml3.clone()], &mut NoProgress).unwrap();
    assert!(server3.join("kiln/eml/mods/stacks/mod.json").is_file());
    put(&server3, "shroudforge/state.json", br#"{"assets":{"status":"applied"}}"#);
    let mut notes = Notes(Vec::new());
    let mut saw_moved = false;
    let mut spawn = |_: &ServerInstance, _: run::StartLogs, _: &[String], _: &mut dyn Progress| {
        saw_moved = !server3.join("kiln/eml/mods/stacks").exists()
            && server3.join("mods/stacks/mod.json").is_file()
            && shroudforge::read_mod(&server3.join("mods/stacks")).unwrap().enabled;
        Err(kiln_manage::Error::new(kiln_manage::ErrorCode::Canceled, "test stop before launch"))
    };
    let _ = run::start_via(Some(&dirs3), &inst3, &mut notes, &mut spawn);
    assert!(saw_moved, "start_via must move owned EML copy before spawning server; notes={:?}", notes.0);
    assert!(notes.0.iter().any(|n| n.contains("stacks") && n.contains("moved from")), "{:?}", notes.0);
}

#[test]
fn hand_placed_player_changed_and_colliding_eml_folders_are_never_moved_or_overwritten() {
    let t = tmp("safety");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server, &t.0.join("backups"));
    with_hosted_sf_plugins(&server);

    // Sync two EML mods into kiln/eml/mods first (SF not active yet)
    let edited = import_one(&dirs, &make_eml(&t.0, "edited", "1.0.0"));
    let collide = import_one(&dirs, &make_eml(&t.0, "collide", "1.0.0"));
    add::add(&dirs, &inst, &[edited, collide], &mut NoProgress).unwrap();
    // Player edits a synced file in `edited`, places `byhand` by hand, and places `mods/collide` by hand
    put(&server, "kiln/eml/mods/edited/src/mod.lua", b"-- player edited\nreturn {}");
    put(&server, "kiln/eml/mods/byhand/mod.json", br#"{"id":"byhand","name":"By Hand","version":"1.0.0"}"#);
    put(&server, "kiln/eml/mods/byhand/src/mod.lua", b"-- hand placed\nreturn {}");
    put(&server, "mods/collide/mod.json", br#"{"id":"collide","name":"Keep Me","version":"9.9.9"}"#);
    put(&server, "mods/collide/src/mod.lua", b"-- existing target\nreturn {}");

    // Now add a ShroudForge mod, triggering reconciliation
    let sf = import_one(&dirs, &make_sf(&t.0, "sf-core", "1.0.0"));
    let mut notes = Notes(Vec::new());
    add::add(&dirs, &inst, &[sf], &mut notes).unwrap();

    // None of the three unsafe folders were moved or overwritten
    assert_eq!(std::fs::read(server.join("kiln/eml/mods/edited/src/mod.lua")).unwrap(), b"-- player edited\nreturn {}");
    assert!(!server.join("mods/edited").exists());
    assert_eq!(std::fs::read(server.join("kiln/eml/mods/byhand/src/mod.lua")).unwrap(), b"-- hand placed\nreturn {}");
    assert!(!server.join("mods/byhand").exists());
    assert_eq!(std::fs::read(server.join("mods/collide/src/mod.lua")).unwrap(), b"-- existing target\nreturn {}", "existing target must never be overwritten");
    assert!(server.join("kiln/eml/mods/collide/mod.json").is_file(), "colliding source stays untouched");
    assert!(notes.0.iter().any(|n| n.contains("byhand") && n.contains("mods/byhand")), "{:?}", notes.0);
    assert!(notes.0.iter().any(|n| n.contains("edited") && n.contains("mods/edited")), "{:?}", notes.0);
    assert!(notes.0.iter().any(|n| n.contains("collide") && n.contains("already exists")), "{:?}", notes.0);
}
