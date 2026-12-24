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

    // Dead EML copies left in kiln/eml/mods while ShroudForge runs are NOT advertised to joining clients;
    // only active mods/ copies are advertised.
    let advertised: Vec<String> = modpack::client_mods(&server).unwrap().into_iter().map(|m| m.id).collect();
    assert!(!advertised.iter().any(|id| id == "byhand" || id == "edited"), "dead kiln/eml/mods must not advertise: {advertised:?}");

    // Duplicate on both sides reports a duplicate-folder conflict (not "both on and off" or "more than one engine").
    let err_sw = control::set_enabled(&inst, "collide", false).unwrap_err().message;
    assert!(err_sw.contains("more than one folder"), "got: {err_sw}");
    let err_rm = manage::remove(&dirs, &inst, &[manage::ModTarget { kind: Some(ModKind::Eml), folder: "collide".into() }],
        manage::RemoveOptions { by_hand: true, skill_costs: true }, &mut NoProgress).unwrap_err().message;
    assert!(err_rm.contains("more than one folder"), "got: {err_rm}");

    // Installing a mod whose hand-placed copy sits in kiln/eml/mods refuses rather than creating a second copy in mods/.
    let byhand_ref = import_one(&dirs, &make_eml(&t.0, "byhand", "1.0.0"));
    let plan = add::plan_refs(&dirs, &server, &[byhand_ref], false).unwrap();
    assert_eq!(plan[0].action, add::AddAction::Refused, "{plan:?}");
    assert!(plan[0].reason.as_deref().unwrap_or("").contains("placed by hand"), "{plan:?}");
}

#[test]
fn sf_off_then_eml_update_then_sf_back_on_re_enables_extended_mod_json() {
    let t = tmp("sf-toggle-cycle");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server, &t.0.join("backups"));
    with_hosted_sf_plugins(&server);

    let sf = import_one(&dirs, &make_sf(&t.0, "sf-core", "1.0.0"));
    let eml1 = import_one(&dirs, &make_eml(&t.0, "stacks", "1.0.0"));
    add::add(&dirs, &inst, &[sf, eml1], &mut NoProgress).unwrap();
    assert!(shroudforge::read_mod(&server.join("mods/stacks")).unwrap().enabled);

    // Switch SF off -> update EML in place in mods/ (no extended.mod.json needed while kiln-eml runs it)
    control::set_enabled(&inst, "sf-core", false).unwrap();
    let eml2 = import_one(&dirs, &make_eml(&t.0, "stacks", "2.0.0"));
    add::add(&dirs, &inst, &[eml2], &mut NoProgress).unwrap();
    assert!(server.join("mods/stacks/mod.json").is_file());
    assert!(!server.join("mods/stacks/extended.mod.json").exists(), "updated while SF is off");

    // Switch SF back on -> reconcile switches mods/stacks back on for ShroudForge
    control::set_enabled(&inst, "sf-core", true).unwrap();
    let m = shroudforge::read_mod(&server.join("mods/stacks")).unwrap();
    assert!(m.extended && m.enabled, "EML copy in mods/ must be switched on again: {m:?}");
}

#[cfg(unix)]
#[test]
fn readonly_mods_dir_does_not_abort_server_start_and_rolls_back_cleanly() {
    use std::os::unix::fs::PermissionsExt;
    let t = tmp("readonly-mods");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server, &t.0.join("backups"));
    with_hosted_sf_plugins(&server);
    put(&server, "enshrouded_server.exe", b"exe");
    let eml = import_one(&dirs, &make_eml(&t.0, "stacks", "1.0.0"));
    add::add(&dirs, &inst, &[eml], &mut NoProgress).unwrap();
    put(&server, "shroudforge/state.json", br#"{"assets":{"status":"applied"}}"#);
    std::fs::create_dir_all(server.join("mods")).unwrap();
    std::fs::set_permissions(server.join("mods"), std::fs::Permissions::from_mode(0o555)).unwrap();

    let mut notes = Notes(Vec::new());
    let mut reached_spawn = false;
    let mut spawn = |_: &ServerInstance, _: run::StartLogs, _: &[String], _: &mut dyn Progress| {
        reached_spawn = true;
        Err(kiln_manage::Error::new(kiln_manage::ErrorCode::Canceled, "test stop"))
    };
    let _ = run::start_via(Some(&dirs), &inst, &mut notes, &mut spawn);
    std::fs::set_permissions(server.join("mods"), std::fs::Permissions::from_mode(0o755)).unwrap();
    assert!(reached_spawn, "read-only mods/ must not prevent server start; notes={:?}", notes.0);
    assert!(server.join("kiln/eml/mods/stacks/mod.json").is_file(), "source stays intact");
    assert!(notes.0.iter().any(|n| n.contains("stacks") && n.contains("could not move")), "{:?}", notes.0);
}
