//! Server-side EMF mods (kiln#494, 33.40):
//! 1. EMF mods go to `<server>/emf/mods/<id>` like other engine kinds across add, update, same version,
//!    hand-placed / server-changed protection, switch off/on (`kiln/disabled/emf/<id>`), removal, undo,
//!    world backup/restore, `kilnctl` / Docker control port hosts, modpacks, and rented servers.
//! 2. Client-only EMF mods (`"side": "client"`) stay out of servers with `client_only: true`, both on fresh
//!    import and for already-imported Library records with `side: None`.
//! 3. EMF mods with `"enabled": false` in `mod.json` get `enabled=1` in `<server>/kiln/config/emf/<id>.ini`,
//!    preserving any owner-written `enabled=0` and keeping all other lines byte-for-byte.
//! 5. Multi-part downloads with an EMF Lua mod (portraits + default-off) and EML packs place each part in its
//!    own root without changing where EML packs go.

use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::{ModKind, Side};
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::server::add::{self, AddAction, AddOptions, LiveApply};
use kiln_manage::server::{control, instance::ServerInstance, manage};
use kiln_manage::task::NoProgress;
use kiln_manage::ErrorCode;
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-server-emf-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn instance(path: &Path) -> ServerInstance {
    std::fs::create_dir_all(path.join("kiln")).unwrap();
    serde_json::from_value(serde_json::json!({
        "id": "t", "name": "t", "kind": "local", "dir": path, "port": 27140, "queryPort": 27140,
        "wine": null, "policy": "any", "source": "launcher", "remote": null
    }))
    .unwrap()
}

fn emf_lua_mod(root: &Path, dir_name: &str, id: &str, version: &str, extra_json: &str) -> PathBuf {
    let d = root.join("src").join(dir_name);
    let comma = if extra_json.is_empty() { "" } else { "," };
    put(
        &d,
        "mod.json",
        format!(r#"{{"id":"{id}","name":"{id}","version":"{version}","emf":14,"main":"main.lua"{comma}{extra_json}}}"#).as_bytes(),
    );
    put(&d, "main.lua", format!("-- {id} {version}\nreturn {{}}\n").as_bytes());
    d
}

fn emf_dll_mod(root: &Path, dir_name: &str, id: &str, version: &str, extra_json: &str) -> PathBuf {
    let d = root.join("src").join(dir_name);
    let comma = if extra_json.is_empty() { "" } else { "," };
    put(
        &d,
        "mod.json",
        format!(r#"{{"id":"{id}","name":"{id}","version":"{version}","emf":21,"dll":"{id}.dll"{comma}{extra_json}}}"#).as_bytes(),
    );
    put(&d, &format!("{id}.dll"), &build_test_dll(&["emf_mod_load"], version.as_bytes()));
    d
}

fn import_one(dirs: &DataDirs, path: &Path, kind: ModKind, id: &str) -> LibraryRef {
    let r = library::import(dirs, &[path.to_path_buf()], &mut NoProgress).unwrap();
    r.imported
        .iter()
        .chain(r.existing.iter())
        .find(|x| x.kind == kind && x.id == id)
        .cloned()
        .unwrap_or_else(|| panic!("{kind:?} {id} not imported: {r:#?}"))
}

// ----------------------------------------------------------------------------- Point 1

#[test]
fn emf_lua_and_dll_mods_add_update_same_switch_remove_undo_on_server() {
    let t = tmp("lifecycle");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);

    let lua_v1 = emf_lua_mod(&t.0, "tamer-1", "tamer", "1.0.0", r#""side":"both""#);
    let dll_v1 = emf_dll_mod(&t.0, "ward-1", "ward_emf", "1.0.0", r#""side":"server""#);

    // Plan does not touch the server folder
    let plan = add::plan_paths(&dirs, &inst, &[lua_v1.clone(), dll_v1.clone()], &mut NoProgress).unwrap();
    assert!(plan.skipped.is_empty(), "{plan:#?}");
    assert_eq!(plan.items.len(), 2, "{plan:#?}");
    let tamer = plan.items.iter().find(|i| i.entry.kind == ModKind::Emf && i.entry.id == "tamer").unwrap();
    let ward = plan.items.iter().find(|i| i.entry.kind == ModKind::Emf && i.entry.id == "ward_emf").unwrap();
    assert_eq!((tamer.action, tamer.to.as_deref()), (AddAction::New, Some("emf/mods/tamer")));
    assert_eq!((ward.action, ward.to.as_deref()), (AddAction::New, Some("emf/mods/ward_emf")));
    assert!(!server.join("emf/mods/tamer").exists());

    // Running server refuses live add (LiveApply::Stop)
    let running_plan = add::plan_paths_with(&dirs, &server, &[lua_v1.clone()], true, &mut NoProgress).unwrap();
    assert_eq!(running_plan.items[0].live, Some(LiveApply::Stop));
    assert_eq!(add::checked(&dirs, &server, &[tamer.entry.clone()], true).unwrap_err().code, ErrorCode::GameRunning);

    // Add both when stopped
    let refs: Vec<LibraryRef> = plan.items.iter().map(|i| i.entry.clone()).collect();
    let added = add::add(&dirs, &inst, &refs, &mut NoProgress).unwrap();
    assert!(server.join("emf/mods/tamer/main.lua").is_file());
    assert!(server.join("emf/mods/tamer/.kiln-source.json").is_file());
    assert!(server.join("emf/mods/ward_emf/ward_emf.dll").is_file());
    assert!(added.mods.iter().any(|m| m.kind == Some(ModKind::Emf) && m.id == "tamer" && m.enabled && m.source.is_some()));
    assert!(added.mods.iter().any(|m| m.kind == Some(ModKind::Emf) && m.id == "ward_emf" && m.enabled && m.source.is_some()));

    // Same version again -> AddAction::Same
    let same = add::plan_paths(&dirs, &inst, &[lua_v1.clone()], &mut NoProgress).unwrap();
    assert_eq!(same.items[0].action, AddAction::Same);

    // Mod-written settings file inside emf/mods/tamer survives update
    put(&server, "emf/mods/tamer/state.json", br#"{"level":5}"#);
    let lua_v2 = emf_lua_mod(&t.0, "tamer-2", "tamer", "2.0.0", r#""side":"both""#);
    let up = add::plan_paths(&dirs, &inst, &[lua_v2.clone()], &mut NoProgress).unwrap();
    assert_eq!((up.items[0].action, up.items[0].replaces.as_deref()), (AddAction::Update, Some("1.0.0")));
    add::add(&dirs, &inst, &[up.items[0].entry.clone()], &mut NoProgress).unwrap();
    assert_eq!(std::fs::read_to_string(server.join("emf/mods/tamer/main.lua")).unwrap(), "-- tamer 2.0.0\nreturn {}\n");
    assert_eq!(std::fs::read_to_string(server.join("emf/mods/tamer/state.json")).unwrap(), r#"{"level":5}"#);

    // Switch off moves emf/mods/tamer -> kiln/disabled/emf/tamer
    control::set_enabled(&inst, "tamer", false).unwrap();
    assert!(!server.join("emf/mods/tamer").exists());
    assert!(server.join("kiln/disabled/emf/tamer/main.lua").is_file());
    let listed = control::mods(&inst).unwrap();
    let off_row = listed.iter().find(|m| m.kind == Some(ModKind::Emf) && m.id == "tamer").unwrap();
    assert!(!off_row.enabled);
    assert_eq!(off_row.path.as_deref(), Some("kiln/disabled/emf/tamer"));

    // Updating a switched-off EMF mod keeps it off in kiln/disabled/emf/tamer
    let lua_v3 = emf_lua_mod(&t.0, "tamer-3", "tamer", "3.0.0", r#""side":"both""#);
    let up_off = add::plan_paths(&dirs, &inst, &[lua_v3], &mut NoProgress).unwrap();
    assert_eq!((up_off.items[0].action, up_off.items[0].stays_off, up_off.items[0].to.as_deref()),
        (AddAction::Update, true, Some("kiln/disabled/emf/tamer")));
    add::add(&dirs, &inst, &[up_off.items[0].entry.clone()], &mut NoProgress).unwrap();
    assert!(!server.join("emf/mods/tamer").exists());
    assert_eq!(std::fs::read_to_string(server.join("kiln/disabled/emf/tamer/main.lua")).unwrap(), "-- tamer 3.0.0\nreturn {}\n");

    // Switch back on moves kiln/disabled/emf/tamer -> emf/mods/tamer
    control::set_enabled(&inst, "tamer", true).unwrap();
    assert!(server.join("emf/mods/tamer/main.lua").is_file());
    assert!(!server.join("kiln/disabled/emf/tamer").exists());

    // Remove puts EMF mod into server-mods backup and keeps player files; Undo puts it back with receipt
    let rem = manage::remove(
        &dirs,
        &inst,
        &[manage::ModTarget { kind: Some(ModKind::Emf), folder: "tamer".into() }],
        manage::RemoveOptions::default(),
        &mut NoProgress,
    )
    .unwrap();
    assert!(!server.join("emf/mods/tamer").exists());
    assert_eq!(std::fs::read_to_string(server.join("kiln/kept-mod-files/emf/tamer/state.json")).unwrap(), r#"{"level":5}"#);
    let backup = rem.backup.as_deref().expect("backup created");
    let undone = manage::undo(&dirs, &inst, backup, &mut NoProgress).unwrap();
    assert_eq!(undone.restored.len(), 1);
    assert!(server.join("emf/mods/tamer/main.lua").is_file());
    assert!(control::mods(&inst).unwrap().iter().any(|m| m.kind == Some(ModKind::Emf) && m.id == "tamer" && m.source.is_some()));
}

#[test]
fn hand_placed_and_server_changed_emf_folders_are_never_overwritten_moved_or_removed() {
    let t = tmp("hand");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);

    // 1. Hand-placed EMF folder with no launcher marker
    let hand_dir = server.join("emf/mods/owner_emf");
    put(&hand_dir, "mod.json", br#"{"id":"owner_emf","name":"Owner EMF","version":"0.9.0","emf":14,"main":"main.lua"}"#);
    put(&hand_dir, "main.lua", b"-- hand placed\n");

    let lib_src = emf_lua_mod(&t.0, "owner-emf-lib", "owner_emf", "1.0.0", "");
    let lib_ref = import_one(&dirs, &lib_src, ModKind::Emf, "owner_emf");

    let plan = add::plan_paths(&dirs, &inst, &[lib_src.clone()], &mut NoProgress).unwrap();
    assert_eq!(plan.items[0].action, AddAction::Refused, "{plan:#?}");
    assert!(!plan.items[0].by_hand, "hand-placed EMF must never be flagged as replaceable");
    assert!(plan.items[0].reason.as_deref().unwrap_or("").contains("by hand"), "{plan:#?}");

    // Even add_with(replace_by_hand: true) refuses and leaves the folder untouched
    assert_eq!(
        add::add_with(&dirs, &inst, &[lib_ref.clone()], AddOptions { replace_by_hand: true, changes_characters: false }, &mut NoProgress)
            .unwrap_err()
            .code,
        ErrorCode::Refused
    );
    // Exact sync with empty list never deletes hand-placed EMF
    control::sync(&dirs, &inst, &[], &mut NoProgress).unwrap();
    // Exact sync with lib_ref conflicts and never overwrites hand-placed EMF
    assert_eq!(control::sync(&dirs, &inst, &[lib_ref.clone()], &mut NoProgress).unwrap_err().code, ErrorCode::Conflict);
    // manage::exact never deletes hand-placed EMF
    manage::exact(&dirs, &inst, &[], &manage::ExactOptions::default(), &mut NoProgress).unwrap();
    assert_eq!(std::fs::read_to_string(hand_dir.join("main.lua")).unwrap(), "-- hand placed\n");

    // 2. Forged .kiln-source.json without matching server-library.json receipt still never authorizes overwrite/removal
    put(
        &hand_dir,
        ".kiln-source.json",
        &serde_json::to_vec(&serde_json::json!({"format":1,"library":lib_ref,"synced":"now","by":"forged"})).unwrap(),
    );
    control::sync(&dirs, &inst, &[], &mut NoProgress).unwrap();
    assert_eq!(control::sync(&dirs, &inst, &[lib_ref.clone()], &mut NoProgress).unwrap_err().code, ErrorCode::Conflict);
    assert_eq!(std::fs::read_to_string(hand_dir.join("main.lua")).unwrap(), "-- hand placed\n");

    // 3. Explicit removal of hand-placed EMF is never available
    let rem_err = manage::remove(
        &dirs,
        &inst,
        &[manage::ModTarget { kind: Some(ModKind::Emf), folder: "owner_emf".into() }],
        manage::RemoveOptions::default(),
        &mut NoProgress,
    )
    .unwrap_err();
    assert_eq!(rem_err.code, ErrorCode::Refused);
    assert!(hand_dir.join("main.lua").is_file());

    // 4. Launcher-synced EMF folder whose main.lua was edited on the server is left alone with reason
    let synced_v1 = emf_lua_mod(&t.0, "custom-1", "custom_emf", "1.0.0", "");
    let synced_v2 = emf_lua_mod(&t.0, "custom-2", "custom_emf", "2.0.0", "");
    let r1 = import_one(&dirs, &synced_v1, ModKind::Emf, "custom_emf");
    let r2 = import_one(&dirs, &synced_v2, ModKind::Emf, "custom_emf");
    add::add(&dirs, &inst, &[r1], &mut NoProgress).unwrap();
    put(&server, "emf/mods/custom_emf/main.lua", b"-- server owner edit\n");

    let edit_plan = add::plan_refs(&dirs, &server, &[r2.clone()], false).unwrap();
    assert_eq!(edit_plan[0].action, AddAction::Refused, "{edit_plan:#?}");
    assert!(edit_plan[0].reason.as_deref().unwrap_or("").contains("changes made on the server"), "{edit_plan:#?}");
    control::sync(&dirs, &inst, &[], &mut NoProgress).unwrap();
    assert_eq!(std::fs::read_to_string(server.join("emf/mods/custom_emf/main.lua")).unwrap(), "-- server owner edit\n");

    // 5. Modified disabled copy in kiln/disabled/emf/<id> refuses update and never creates a second enabled copy
    let dis_src = emf_lua_mod(&t.0, "dis-1", "dis_emf", "1.0.0", "");
    let dis_v2 = emf_lua_mod(&t.0, "dis-2", "dis_emf", "2.0.0", "");
    let d1 = import_one(&dirs, &dis_src, ModKind::Emf, "dis_emf");
    let d2 = import_one(&dirs, &dis_v2, ModKind::Emf, "dis_emf");
    add::add(&dirs, &inst, &[d1], &mut NoProgress).unwrap();
    control::set_enabled(&inst, "dis_emf", false).unwrap();
    put(&server, "kiln/disabled/emf/dis_emf/main.lua", b"-- edited while off\n");
    let dis_plan = add::plan_refs(&dirs, &server, &[d2.clone()], false).unwrap();
    assert_eq!(dis_plan[0].action, AddAction::Refused);
    assert_eq!(control::sync(&dirs, &inst, &[d2], &mut NoProgress).unwrap_err().code, ErrorCode::Conflict);
    assert!(!server.join("emf/mods/dis_emf").exists());
    assert_eq!(std::fs::read_to_string(server.join("kiln/disabled/emf/dis_emf/main.lua")).unwrap(), "-- edited while off\n");
}

#[cfg(feature = "rented")]
#[test]
fn emf_works_on_rented_servers_including_switch_on_ini_and_hand_placed_guard() {
    use kiln_manage::rented::localfs::LocalFs;
    use kiln_manage::rented::mirror::Layout;
    use kiln_manage::rented::ops::{self, Request};
    use kiln_manage::rented::path::RPath;
    use kiln_manage::rented::transport::{self, Session};
    use kiln_manage::rented::{Auth, Protocol, RentedSpec};

    // Transport guard: emf/mods/... allowed, emf/emf_core.ini and bare emf/ refused
    assert!(!transport::may_write(&RPath::new("emf/mods").unwrap(), false));
    assert!(transport::may_write(&RPath::new("emf/mods/tamer/main.lua").unwrap(), false));
    assert!(!transport::may_write(&RPath::new("emf").unwrap(), false));
    assert!(!transport::may_write(&RPath::new("emf/emf_core.ini").unwrap(), false));
    assert!(!transport::may_write(&RPath::new("emf/config/tamer.ini").unwrap(), false));
    assert!(transport::may_delete(&RPath::new("emf/mods/.kiln-rm-0123abcd-tamer").unwrap()));
    assert!(!transport::may_delete(&RPath::new("emf/mods/.kiln-rm-1-tamer").unwrap()));
    assert!(!transport::may_delete(&RPath::new("emf/.kiln-rm-1-x").unwrap()));
    assert!(!transport::may_delete(&RPath::new("emf/mods/tamer").unwrap()));
    assert!(transport::may_delete_stored(&RPath::new("emf/mods/tamer").unwrap()));
    assert!(!transport::may_delete_stored(&RPath::new("emf/mods").unwrap()));
    assert!(!transport::may_delete_stored(&RPath::new("emf/emf_core.ini").unwrap()));

    let t = tmp("rented");
    let dirs = DataDirs::at(t.0.join("data"));
    let host = t.0.join("host");
    put(&host, "enshrouded_server.json", b"{\"name\":\"rented\"}");
    put(&host, "enshrouded_server.exe", b"");
    // A hand-placed EMF mod already on the host
    put(&host, "emf/mods/hand_emf/mod.json", br#"{"id":"hand_emf","name":"Hand","version":"0.1.0","emf":14,"main":"main.lua"}"#);
    put(&host, "emf/mods/hand_emf/main.lua", b"-- host hand\n");

    let spec = RentedSpec {
        host: "203.0.113.9".into(),
        port: 21,
        protocol: Protocol::FtpsExplicit,
        user: "u".into(),
        auth: Auth::Password,
        dir: "/".into(),
        pin: None,
        plain_ok: false,
        limit_kib: 0,
        panel_url: None,
    };
    let layout = Layout::new(t.0.join("rented-state"));
    let mut s = Session::new(Box::new(LocalFs::new(host.clone())), 0);

    // Drop plan with a default-off EMF mod + a hand-placed collision
    let tamer_src = emf_lua_mod(&t.0, "tamer-rented", "tamer", "1.0.0", r#""enabled":false"#);
    let hand_src = emf_lua_mod(&t.0, "hand-rented", "hand_emf", "1.0.0", "");
    let drop_plan = ops::plan_drop_at(&dirs, "r1", layout.clone(), &mut s, &[tamer_src, hand_src], &mut NoProgress).unwrap();
    let tamer_item = drop_plan.items.iter().find(|i| i.entry.id == "tamer").unwrap();
    let hand_item = drop_plan.items.iter().find(|i| i.entry.id == "hand_emf").unwrap();
    assert_eq!((tamer_item.action, tamer_item.to.as_deref()), (AddAction::New, Some("emf/mods/tamer")));
    assert_eq!(hand_item.action, AddAction::Refused);

    // Plan + Apply uploads both emf/mods/tamer AND kiln/config/emf/tamer.ini (enabled=1)
    let plan = ops::plan_at(&dirs, "r1", layout.clone(), &mut s, &Request::Add { entries: vec![tamer_item.entry.clone()] }, &mut NoProgress).unwrap();
    assert!(plan.changes.iter().any(|c| c.places().contains(&"emf/mods/tamer")), "{plan:#?}");
    assert!(plan.changes.iter().any(|c| c.places().contains(&"kiln/config/emf/tamer.ini")), "{plan:#?}");
    assert!(plan.notes.iter().any(|n| n.contains("stop it in your host's panel")), "{plan:#?}");
    let applied = ops::apply_at(&dirs, "r1", &spec, layout.clone(), &mut s, &plan.id, &mut NoProgress).unwrap();
    assert!(host.join("emf/mods/tamer/main.lua").is_file());
    assert_eq!(std::fs::read_to_string(host.join("kiln/config/emf/tamer.ini")).unwrap(), "[tamer]\nenabled=1\n");
    assert_eq!(std::fs::read_to_string(host.join("emf/mods/hand_emf/main.lua")).unwrap(), "-- host hand\n");
    assert!(applied.status.mods.iter().any(|m| m.kind == Some(ModKind::Emf) && m.id == "tamer" && m.enabled));

    // Switch off -> moves to kiln/disabled/emf/tamer on the host; switch on -> moves back
    let off_plan = ops::plan_at(
        &dirs,
        "r1",
        layout.clone(),
        &mut s,
        &Request::Enable { folder: "tamer".into(), enabled: false, options: Default::default() },
        &mut NoProgress,
    )
    .unwrap();
    ops::apply_at(&dirs, "r1", &spec, layout.clone(), &mut s, &off_plan.id, &mut NoProgress).unwrap();
    assert!(!host.join("emf/mods/tamer").exists());
    assert!(host.join("kiln/disabled/emf/tamer/main.lua").is_file());

    let on_plan = ops::plan_at(
        &dirs,
        "r1",
        layout.clone(),
        &mut s,
        &Request::Enable { folder: "tamer".into(), enabled: true, options: Default::default() },
        &mut NoProgress,
    )
    .unwrap();
    ops::apply_at(&dirs, "r1", &spec, layout.clone(), &mut s, &on_plan.id, &mut NoProgress).unwrap();
    assert!(host.join("emf/mods/tamer/main.lua").is_file());

    // Remove and restore from rented backup
    let rem_plan = ops::plan_at(&dirs, "r1", layout.clone(), &mut s, &Request::Remove { folder: "tamer".into() }, &mut NoProgress).unwrap();
    let rem_applied = ops::apply_at(&dirs, "r1", &spec, layout.clone(), &mut s, &rem_plan.id, &mut NoProgress).unwrap();
    assert!(!host.join("emf/mods/tamer").exists());
    let backup_name = rem_applied.backup.expect("rented backup");
    let res_plan = ops::plan_at(&dirs, "r1", layout.clone(), &mut s, &Request::Restore { backup: backup_name }, &mut NoProgress).unwrap();
    ops::apply_at(&dirs, "r1", &spec, layout.clone(), &mut s, &res_plan.id, &mut NoProgress).unwrap();
    assert!(host.join("emf/mods/tamer/main.lua").is_file());

    // Owner wrote enabled=0 on the host -> stays untouched on update
    put(&host, "kiln/config/emf/tamer.ini", b"[tamer]\nenabled=0\nkey=val\n");
    let tamer_v2 = emf_lua_mod(&t.0, "tamer-rented-2", "tamer", "2.0.0", r#""enabled":false"#);
    let r2 = import_one(&dirs, &tamer_v2, ModKind::Emf, "tamer");
    let up_plan = ops::plan_at(&dirs, "r1", layout.clone(), &mut s, &Request::Add { entries: vec![r2] }, &mut NoProgress).unwrap();
    assert!(!up_plan.changes.iter().any(|c| c.places().contains(&"kiln/config/emf/tamer.ini")), "{up_plan:#?}");
    ops::apply_at(&dirs, "r1", &spec, layout.clone(), &mut s, &up_plan.id, &mut NoProgress).unwrap();
    assert_eq!(std::fs::read_to_string(host.join("kiln/config/emf/tamer.ini")).unwrap(), "[tamer]\nenabled=0\nkey=val\n");
}

#[cfg(all(unix, feature = "control-server", feature = "zip"))]
#[test]
fn emf_works_through_control_port_local_kilnctl_and_docker_hosts() {
    use kiln_manage::control::server::host::{Backend, Consent, local};
    use kiln_manage::control::server::host::kilnctl::{Kilnctl, KilnctlConfig};
    use kiln_manage::control::server::host::docker::{Docker, DockerPaths};
    use std::io::Write;

    let t = tmp("control-host");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);

    // Create a zip containing a default-off EMF Lua mod
    let zip_path = t.0.join("tamer.zip");
    {
        let mut w = zip::ZipWriter::new(std::fs::File::create(&zip_path).unwrap());
        let o = zip::write::SimpleFileOptions::default();
        w.start_file("tamer/mod.json", o).unwrap();
        w.write_all(br#"{"id":"tamer","name":"Tamer","version":"1.0.0","emf":14,"main":"main.lua","enabled":false}"#).unwrap();
        w.start_file("tamer/main.lua", o).unwrap();
        w.write_all(b"return {}\n").unwrap();
        w.start_file("invalid/mod.json", o).unwrap();
        w.write_all(br#"{"id":"INVALID","name":"Bad id","version":"1.0.0","emf":14,"main":"main.lua"}"#).unwrap();
        w.start_file("invalid/main.lua", o).unwrap();
        w.write_all(b"return {}\n").unwrap();
        w.finish().unwrap();
    }

    // local host helpers (used by both Kilnctl and Docker server-origin ops)
    let res = local::add_path(&dirs, &inst, &zip_path, Consent::default()).unwrap();
    assert_eq!(res["added"][0]["to"], "emf/mods/tamer");
    assert_eq!(res["refused"].as_array().unwrap().len(), 1, "{res}");
    assert_eq!(std::fs::read_to_string(server.join("kiln/config/emf/tamer.ini")).unwrap(), "[tamer]\nenabled=1\n");

    let listed = local::list(&inst).unwrap();
    assert!(listed.iter().any(|m| m.kind == Some(ModKind::Emf) && m.id == "tamer" && m.enabled));

    local::set_enabled(&inst, "emf/mods/tamer", false, Consent::default()).unwrap();
    assert!(server.join("kiln/disabled/emf/tamer/main.lua").is_file());
    local::set_enabled(&inst, "kiln/disabled/emf/tamer", true, Consent::default()).unwrap();
    assert!(server.join("emf/mods/tamer/main.lua").is_file());

    let rem = local::remove(&dirs, &inst, "emf/mods/tamer", Consent::default()).unwrap();
    let backup = rem["backup"].as_str().unwrap().to_string();
    assert!(!server.join("emf/mods/tamer").exists());
    local::put_back(&dirs, &inst, &backup).unwrap();
    assert!(server.join("emf/mods/tamer/main.lua").is_file());

    // Kilnctl host lists emf/mods/tamer with kind "emf" and origin "server"
    let rt = tokio::runtime::Builder::new_current_thread().enable_all().build().unwrap();
    rt.block_on(async {
        let kcfg = KilnctlConfig::new("srv", &t.0.join("kstate"));
        std::fs::create_dir_all(&kcfg.state).unwrap();
        let k = Kilnctl::new(kcfg, inst.clone());
        let kmods = k.mods().await.unwrap();
        let krow = kmods["mods"].as_array().unwrap().iter().find(|m| m["unit"] == "emf/mods/tamer").unwrap();
        assert_eq!((krow["kind"].as_str(), krow["origin"].as_str()), (Some("emf"), Some("server")));

        // Docker host lists emf/mods/tamer via local::list and reports unit/kind accurately
        let droot = t.0.join("docker");
        let dp = DockerPaths::under(&droot);
        std::fs::create_dir_all(&dp.server).unwrap();
        std::fs::create_dir_all(&dp.mods).unwrap();
        std::fs::create_dir_all(&dp.state).unwrap();
        put(&dp.server, "emf/mods/tamer/mod.json", br#"{"id":"tamer","name":"Tamer","version":"1.0.0","emf":14,"main":"main.lua"}"#);
        put(&dp.server, "emf/mods/tamer/main.lua", b"return {}\n");
        let d = Docker::new(dp);
        let dmods = d.mods().await.unwrap();
        let drow = dmods["mods"].as_array().unwrap().iter().find(|m| m["unit"] == "emf/mods/tamer").unwrap();
        assert_eq!(drow["kind"].as_str(), Some("emf"));
    });
}

#[cfg(feature = "zip")]
#[test]
fn kilnpack_and_format1_modpack_include_emf_mods() {
    use kiln_manage::modpack::{self, pack};
    use kiln_manage::profile::{self, ProfileMod};

    let t = tmp("modpacks");
    let dirs = DataDirs::at(t.0.join("creator"));
    let src = emf_lua_mod(&t.0, "tamer-mp", "tamer", "1.0.0", r#""side":"both","clients":"mod","enabled":false"#);
    let r = import_one(&dirs, &src, ModKind::Emf, "tamer");

    let mut p = profile::create(&dirs, "Pack", None).unwrap();
    p.mods.emf.push(ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true });
    for (id, extra, enabled) in [("clienthud", r#""side":"client""#, true), ("optional", "", false)] {
        let item = import_one(&dirs, &emf_lua_mod(&t.0, id, id, "1.0.0", extra), ModKind::Emf, id);
        p.mods.emf.push(ProfileMod { id: item.id, version: item.version, hash: item.hash, enabled });
    }
    profile::save(&dirs, &p).unwrap();

    let built = pack::build(&dirs, &pack::BuildRequest { profile: p.id.clone(), version: "1.0.0".into(), ..Default::default() }, &t.0.join("out"), &mut NoProgress).unwrap();

    let owner = DataDirs::at(t.0.join("owner"));
    let server = t.0.join("server");
    let inst = instance(&server);
    let req = pack::ServerInstallRequest {
        source: modpack::ModpackSource::Path { path: built.file.clone(), sha256: None },
        consent: true,
        allow_http: false,
        optional: Default::default(),
        settings: true,
        modpack_out: None,
        answers: Default::default(),
    };
    let plan = pack::plan_server(&owner, &inst, &req, &mut NoProgress).unwrap();
    assert!(plan.left_out.is_empty(), "{plan:#?}");
    assert!(plan.plan.add.iter().any(|i| i.entry.kind == ModKind::Emf && i.entry.id == "tamer"), "{plan:#?}");
    assert!(plan.plan.not_needed.is_empty());
    let preview = serde_json::to_value(&plan).unwrap();
    let skipped = preview["packSkipped"].as_array().unwrap();
    assert_eq!(skipped.len(), 2);
    assert!(skipped.iter().any(|i| i["entry"]["id"] == "clienthud" && i["why"] == "client"), "{preview}");
    assert!(skipped.iter().any(|i| i["entry"]["id"] == "optional" && i["why"] == "off"), "{preview}");

    let done = pack::install_server(&owner, &inst, &req, &mut NoProgress).unwrap();
    assert!(done.left_out.contains(&"clienthud".to_string()) && done.left_out.contains(&"optional".to_string()));
    assert!(server.join("emf/mods/tamer/main.lua").is_file());
    assert_eq!(std::fs::read_to_string(server.join("kiln/config/emf/tamer.ini")).unwrap(), "[tamer]\nenabled=1\n");

    // Format-1 server modpack includes EMF mod with clients: "mod"
    let required = modpack::required(&server).unwrap();
    assert!(required.iter().any(|m| m.kind == Some(ModKind::Emf) && m.id == "tamer"), "{required:#?}");
}

// ----------------------------------------------------------------------------- Point 2

#[test]
fn client_only_emf_mods_stay_out_of_servers_fresh_and_legacy() {
    let t = tmp("client-only");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);

    let hud = emf_lua_mod(&t.0, "hud-emf", "hud_emf", "1.0.0", r#""side":"client""#);
    let hud_upper = emf_lua_mod(&t.0, "hud-upper", "hud_upper", "1.0.0", r#""side":"CLIENT""#);
    let srv_only = emf_lua_mod(&t.0, "srv-emf", "srv_emf", "1.0.0", r#""side":"server""#);
    let both = emf_lua_mod(&t.0, "both-emf", "both_emf", "1.0.0", r#""side":"both""#);
    let omitted = emf_lua_mod(&t.0, "plain-emf", "plain_emf", "1.0.0", "");

    let plan = add::plan_paths(&dirs, &inst, &[hud, hud_upper, srv_only, both, omitted], &mut NoProgress).unwrap();

    for id in ["hud_emf", "hud_upper"] {
        let item = plan.items.iter().find(|i| i.entry.kind == ModKind::Emf && i.entry.id == id).unwrap();
        assert_eq!((item.action, item.client_only, item.side), (AddAction::Refused, true, Some(Side::Client)), "{item:#?}");
        assert!(item.reason.as_deref().unwrap_or("").contains("game client only"), "{item:#?}");
        assert_eq!(item.profile_entry.as_ref(), Some(&item.entry), "client-only EMF offered to profile");
        // Verify Library record itself stored side: Client
        let rec = library::record(&dirs, &item.entry).unwrap();
        assert_eq!(rec.side, Some(Side::Client), "{id}");
    }
    for id in ["srv_emf", "both_emf", "plain_emf"] {
        let item = plan.items.iter().find(|i| i.entry.kind == ModKind::Emf && i.entry.id == id).unwrap();
        assert_eq!((item.action, item.client_only), (AddAction::New, false), "{item:#?}");
    }

    // Legacy Library record (imported before 33.40 with side: None) whose mod.json has "side": "client" is STILL refused
    let hud_ref = plan.items.iter().find(|i| i.entry.id == "hud_emf").unwrap().entry.clone();
    let lib_dir = library::path_of(&dirs, &hud_ref).unwrap();
    let mut rec_path = lib_dir.into_os_string();
    rec_path.push(".json");
    let rec_path = PathBuf::from(rec_path);
    let mut rec_json: serde_json::Value = serde_json::from_slice(&std::fs::read(&rec_path).unwrap()).unwrap();
    rec_json.as_object_mut().unwrap().remove("side");
    std::fs::write(&rec_path, serde_json::to_vec_pretty(&rec_json).unwrap()).unwrap();
    assert_eq!(library::record(&dirs, &hud_ref).unwrap().side, None);

    let legacy_plan = add::plan_refs(&dirs, &server, &[hud_ref], false).unwrap();
    assert_eq!((legacy_plan[0].action, legacy_plan[0].client_only, legacy_plan[0].side), (AddAction::Refused, true, Some(Side::Client)), "{legacy_plan:#?}");
    assert!(legacy_plan[0].reason.as_deref().unwrap_or("").contains("game client only"));
}

// ----------------------------------------------------------------------------- Point 3

#[test]
fn emf_mod_with_default_off_gets_enabled_one_without_touching_owners_value_or_other_bytes() {
    let t = tmp("switch-on");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);

    // 1. Default-off EMF mod with no ini yet -> creates kiln/config/emf/tamer.ini with enabled=1
    let off_mod = emf_lua_mod(&t.0, "tamer-off", "tamer", "1.0.0", r#""enabled":false"#);
    let r_off = import_one(&dirs, &off_mod, ModKind::Emf, "tamer");
    add::add(&dirs, &inst, &[r_off], &mut NoProgress).unwrap();
    assert_eq!(std::fs::read_to_string(server.join("kiln/config/emf/tamer.ini")).unwrap(), "[tamer]\nenabled=1\n");

    // 2. Default-on (or omitted enabled) EMF mod -> does NOT create any ini
    let on_mod = emf_lua_mod(&t.0, "ward-on", "ward_on", "1.0.0", "");
    let r_on = import_one(&dirs, &on_mod, ModKind::Emf, "ward_on");
    add::add(&dirs, &inst, &[r_on], &mut NoProgress).unwrap();
    assert!(!server.join("kiln/config/emf/ward_on.ini").exists());

    // 3. Existing ini with owner's enabled=0 (and comments / ANSI bytes / CRLF) -> stays byte-for-byte identical
    let owner_off_bytes = b"\xef\xbb\xbf; owner switched off\r\n[OwnerOff]\r\nEnabled = 0\r\nnote=caf\xe9\r\n[other]\r\nx=1\r\n";
    put(&server, "kiln/config/emf/owneroff.ini", owner_off_bytes);
    let owner_off_mod = emf_lua_mod(&t.0, "owneroff-1", "owneroff", "1.0.0", r#""enabled":false"#);
    let r_owner_off = import_one(&dirs, &owner_off_mod, ModKind::Emf, "owneroff");
    add::add(&dirs, &inst, &[r_owner_off], &mut NoProgress).unwrap();
    assert_eq!(std::fs::read(server.join("kiln/config/emf/owneroff.ini")).unwrap(), owner_off_bytes);
    // Switching off and back on also preserves owner's enabled=0 byte-for-byte
    control::set_enabled(&inst, "owneroff", false).unwrap();
    control::set_enabled(&inst, "owneroff", true).unwrap();
    assert_eq!(std::fs::read(server.join("kiln/config/emf/owneroff.ini")).unwrap(), owner_off_bytes);

    // 4. Existing ini with other settings & ANSI bytes & CRLF but NO enabled key -> inserts enabled=1, keeps other bytes
    let partial_bytes = b"; kept comment\r\n[partial_emf]\r\nwheel_key=F3\r\nlabel=caf\xe9\r\n[extra]\r\nenabled=0\r\n";
    put(&server, "kiln/config/emf/partial_emf.ini", partial_bytes);
    let partial_mod = emf_lua_mod(&t.0, "partial-1", "partial_emf", "1.0.0", r#""enabled":false"#);
    let r_partial = import_one(&dirs, &partial_mod, ModKind::Emf, "partial_emf");
    add::add(&dirs, &inst, &[r_partial], &mut NoProgress).unwrap();
    let expected_partial = b"; kept comment\r\n[partial_emf]\r\nenabled=1\r\nwheel_key=F3\r\nlabel=caf\xe9\r\n[extra]\r\nenabled=0\r\n";
    assert_eq!(std::fs::read(server.join("kiln/config/emf/partial_emf.ini")).unwrap(), expected_partial);

    // 5. Existing ini without the mod's section at all -> appends [nosec]\nenabled=1\n, keeps existing bytes verbatim
    let other_sec = b"[other]\nfoo=bar\n";
    put(&server, "kiln/config/emf/nosec.ini", other_sec);
    let nosec_mod = emf_lua_mod(&t.0, "nosec-1", "nosec", "1.0.0", r#""enabled":false"#);
    let r_nosec = import_one(&dirs, &nosec_mod, ModKind::Emf, "nosec");
    add::add(&dirs, &inst, &[r_nosec], &mut NoProgress).unwrap();
    assert_eq!(std::fs::read(server.join("kiln/config/emf/nosec.ini")).unwrap(), b"[other]\nfoo=bar\n[nosec]\nenabled=1\n");
}

// ----------------------------------------------------------------------------- Point 5

#[test]
fn multi_part_download_places_emf_lua_mod_with_portraits_and_three_eml_packs_in_their_roots() {
    let t = tmp("multipart");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);

    // One download folder holding 1 EMF Lua mod (with portraits + default-off + config file) and 3 EML packs
    let dl = t.0.join("download");
    let emf = dl.join("tamer");
    put(
        &emf,
        "mod.json",
        br#"{"id":"tamer","name":"Tamer","version":"1.2.0","emf":14,"main":"main.lua","enabled":false,"portraits":[{"key":"wolf","prefab":"Wolf"}]}"#,
    );
    put(&emf, "main.lua", b"return {}\n");
    put(&emf, "portraits/wolf.png", b"\x89PNG");
    put(&emf, "config/defaults.json", br#"{"rate":1}"#);
    for pack_id in ["pack_alpha", "pack_beta", "pack_gamma"] {
        let p = dl.join(pack_id);
        put(&p, "mod.json", format!(r#"{{"id":"{pack_id}","name":"{pack_id}","version":"1.0.0"}}"#).as_bytes());
        put(&p, "src/mod.lua", b"return {}\n");
    }

    let plan = add::plan_paths(&dirs, &inst, &[dl], &mut NoProgress).unwrap();
    assert!(plan.skipped.is_empty(), "{plan:#?}");
    assert_eq!(plan.items.len(), 4, "{plan:#?}");
    assert_eq!(
        plan.items.iter().find(|i| i.entry.kind == ModKind::Emf && i.entry.id == "tamer").unwrap().to.as_deref(),
        Some("emf/mods/tamer")
    );
    for pack_id in ["pack_alpha", "pack_beta", "pack_gamma"] {
        assert_eq!(
            plan.items.iter().find(|i| i.entry.kind == ModKind::Eml && i.entry.id == pack_id).unwrap().to.as_deref(),
            Some(format!("kiln/eml/mods/{pack_id}").as_str())
        );
    }

    let refs: Vec<LibraryRef> = plan.items.iter().map(|i| i.entry.clone()).collect();
    add::add(&dirs, &inst, &refs, &mut NoProgress).unwrap();
    assert!(server.join("emf/mods/tamer/main.lua").is_file());
    assert!(server.join("emf/mods/tamer/portraits/wolf.png").is_file());
    assert!(server.join("emf/mods/tamer/config/defaults.json").is_file());
    assert_eq!(std::fs::read_to_string(server.join("kiln/config/emf/tamer.ini")).unwrap(), "[tamer]\nenabled=1\n");
    for pack_id in ["pack_alpha", "pack_beta", "pack_gamma"] {
        assert!(server.join(format!("kiln/eml/mods/{pack_id}/src/mod.lua")).is_file());
    }
}

#[test]
fn review_hand_folders_are_read_only_even_with_consent() {
    let t = tmp("hand-actions");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);
    for id in ["switch", "direct", "consent"] {
        put(&server, &format!("emf/mods/{id}/mod.json"), format!(r#"{{"id":"{id}","main":"main.lua"}}"#).as_bytes());
    }
    let switch = control::set_enabled(&inst, "switch", false);
    let direct = control::remove_folder(&dirs, &inst, "direct", &mut NoProgress);
    let consent = manage::remove(&dirs, &inst, &[manage::ModTarget { kind: Some(ModKind::Emf), folder: "consent".into() }],
        manage::RemoveOptions { by_hand: true, skill_costs: true }, &mut NoProgress);
    assert_eq!((switch.is_err(), direct.is_err(), consent.is_err()), (true, true, true));
    for id in ["switch", "direct", "consent"] {
        assert!(server.join("emf/mods").join(id).join("mod.json").is_file());
    }
}

#[test]
fn review_other_folder_with_same_id_blocks_add_sync_switch_and_undo() {
    let t = tmp("other-folder");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);
    let src = emf_lua_mod(&t.0, "first", "one", "1.0.0", "");
    let r = import_one(&dirs, &src, ModKind::Emf, "one");
    add::add(&dirs, &inst, &[r.clone()], &mut NoProgress).unwrap();
    let rem = manage::remove(&dirs, &inst, &[manage::ModTarget { kind: Some(ModKind::Emf), folder: "one".into() }],
        Default::default(), &mut NoProgress).unwrap();
    let owner = server.join("emf/mods/Owners Copy");
    std::fs::rename(&src, &owner).unwrap();
    let undone = manage::undo(&dirs, &inst, rem.backup.as_deref().unwrap(), &mut NoProgress).unwrap();
    assert!(undone.restored.is_empty() && !undone.notes.is_empty());
    assert_eq!(add::plan_refs(&dirs, &server, &[r.clone()], false).unwrap()[0].action, AddAction::Refused);
    assert!(control::sync_add(&dirs, &inst, &[r.clone()], &mut NoProgress).is_err());
    assert!(!server.join("emf/mods/one").exists());
    std::fs::rename(&owner, &src).unwrap();
    manage::undo(&dirs, &inst, rem.backup.as_deref().unwrap(), &mut NoProgress).unwrap();
    control::set_enabled(&inst, "one", false).unwrap();
    std::fs::rename(&src, &owner).unwrap();
    assert!(control::set_enabled(&inst, "one", true).is_err());
    assert!(server.join("kiln/disabled/emf/one/main.lua").exists());
    assert!(owner.join("main.lua").is_file());
}

#[test]
fn review_direct_sync_rechecks_side_before_removals_and_tolerates_unknown_side() {
    let t = tmp("side-direct");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);
    let mut refs = Vec::new();
    for (id, side) in [("strange", r#""side":"clent""#), ("other", r#""side":3"#), ("plain", "")] {
        refs.push(import_one(&dirs, &emf_lua_mod(&t.0, id, id, "1.0.0", side), ModKind::Emf, id));
    }
    control::sync(&dirs, &inst, &refs, &mut NoProgress).unwrap();
    let client = import_one(&dirs, &emf_lua_mod(&t.0, "hud", "hud", "1.0.0", r#""side":"CLIENT""#), ModKind::Emf, "hud");
    assert_eq!(control::sync(&dirs, &inst, &[client], &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
    assert!(!server.join("emf/mods/hud").exists());
    for r in refs { assert!(server.join("emf/mods").join(r.id).is_dir()); }
}

#[cfg(feature = "zip")]
#[test]
fn review_player_pack_matches_advertise_engines_exact_policy() {
    use kiln_manage::modpack;
    let t = tmp("pack-policy");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);
    for (id, extra) in [("needed", r#""clients":"mod""#), ("optional", ""), ("wrong", r#""clients":"MOD""#),
                        ("only", r#""side":"server","clients":"mod""#), ("gate", r#""clients":"kiln""#)] {
        let r = import_one(&dirs, &emf_lua_mod(&t.0, id, id, "1.0.0", extra), ModKind::Emf, id);
        add::add(&dirs, &inst, &[r], &mut NoProgress).unwrap();
    }
    let required = modpack::required(&server).unwrap();
    assert_eq!(required.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["needed"]);
    let pack = modpack::build(&server, &t.0.join("out"), "Pack", "1.0.0", &mut NoProgress).unwrap();
    let manifest = modpack::verify(&pack.file, Some(&pack.sha256)).unwrap();
    modpack::check_against(&manifest, &required).unwrap();
    assert_eq!(manifest.mods.len(), 1);
    assert_eq!(manifest.mods[0].id, "needed");
    let source = kiln_manage::server::players_pack::source(&dirs, &inst).unwrap();
    assert_eq!(source.plan.mods.iter().filter(|m| m.needs == "both").map(|m| m.id.as_str()).collect::<Vec<_>>(), ["needed"]);
}

#[cfg(feature = "zip")]
#[test]
fn switched_off_emf_mod_is_left_out_of_required_and_modpack() {
    use kiln_manage::modpack;
    let t = tmp("emf-off-pack");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);
    for id in ["alpha", "beta"] {
        let r = import_one(&dirs, &emf_lua_mod(&t.0, id, id, "1.0.0", r#""clients":"mod""#), ModKind::Emf, id);
        add::add(&dirs, &inst, &[r], &mut NoProgress).unwrap();
    }
    put(&server, "kiln/config/emf/alpha.ini", b"[alpha]\nenabled=0\n");
    let required = modpack::required(&server).unwrap();
    assert_eq!(required.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["beta"]);
    let pack = modpack::build(&server, &t.0.join("out"), "Pack", "1.0.0", &mut NoProgress).unwrap();
    let manifest = modpack::verify(&pack.file, Some(&pack.sha256)).unwrap();
    modpack::check_against(&manifest, &required).unwrap();
    assert_eq!(manifest.mods.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["beta"]);
}

#[test]
fn review_standalone_owner_switch_and_settings_win_on_first_add() {
    let t = tmp("standalone");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);
    for (id, raw) in [("first", "[first]\nenabled=0\nkey=x"), ("second", "[second]\nkey=y")] {
        put(&server, &format!("emf/config/{id}.ini"), raw.as_bytes());
        let r = import_one(&dirs, &emf_lua_mod(&t.0, id, id, "1.0.0", r#""enabled":false"#), ModKind::Emf, id);
        add::add(&dirs, &inst, &[r], &mut NoProgress).unwrap();
        assert_eq!(std::fs::read_to_string(server.join(format!("emf/config/{id}.ini"))).unwrap(), raw);
    }
    assert!(!server.join("kiln/config/emf/first.ini").exists(), "leave the one-time import to kiln-emf");
    assert_eq!(std::fs::read_to_string(server.join("kiln/config/emf/second.ini")).unwrap(), "[second]\nenabled=1\nkey=y");
}

#[test]
fn duplicate_sections_follow_the_first_like_the_loader() {
    use kiln_manage::emf_content::ensure_server_enabled_bytes;
    let first = b"[first]\nenabled=0\n[first]\nenabled=1";
    assert_eq!(ensure_server_enabled_bytes(Some(first), "first"), None);
    let later = b"[first]\r\nx=y\r\n[FIRST]\r\nenabled=0";
    assert_eq!(ensure_server_enabled_bytes(Some(later), "first").unwrap(), b"[first]\r\nenabled=1\r\nx=y\r\n[FIRST]\r\nenabled=0");
}

#[cfg(unix)]
#[test]
fn review_linked_settings_do_not_publish_or_enable_a_partial_install() {
    let t = tmp("linked-switch");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);
    let r = import_one(&dirs, &emf_lua_mod(&t.0, "one", "one", "1.0.0", r#""enabled":false"#), ModKind::Emf, "one");
    let path = server.join("kiln/config/emf/one.ini");
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    put(&t.0, "owner.ini", b"; keep");
    std::os::unix::fs::symlink(t.0.join("owner.ini"), &path).unwrap();
    assert!(add::add(&dirs, &inst, &[r.clone()], &mut NoProgress).is_err());
    assert!(!server.join("emf/mods/one").exists());
    std::fs::remove_file(&path).unwrap();
    add::add(&dirs, &inst, &[r], &mut NoProgress).unwrap();
    control::set_enabled(&inst, "one", false).unwrap();
    std::fs::remove_file(&path).unwrap();
    std::os::unix::fs::symlink(t.0.join("owner.ini"), &path).unwrap();
    assert!(control::set_enabled(&inst, "one", true).is_err());
    assert!(server.join("kiln/disabled/emf/one").is_dir());
    assert!(!server.join("emf/mods/one").exists());
    assert_eq!(std::fs::read(t.0.join("owner.ini")).unwrap(), b"; keep");
}

#[cfg(unix)]
#[test]
fn review_wine_aliases_do_not_create_a_second_mod_or_settings_file() {
    let t = tmp("wine-alias");
    let dirs = DataDirs::at(t.0.join("data"));
    let server = t.0.join("server");
    let inst = instance(&server);
    let src = emf_lua_mod(&t.0, "one", "one", "1.0.0", r#""enabled":false"#);
    let r = import_one(&dirs, &src, ModKind::Emf, "one");
    put(&server, "EMF/Mods/Owner/mod.json", br#"{"id":"one","version":"1","main":"main.lua"}"#);
    assert!(add::add(&dirs, &inst, &[r.clone()], &mut NoProgress).is_err());
    std::fs::rename(server.join("EMF"), t.0.join("owner")).unwrap();
    put(&server, "kiln/config/emf/ONE.ini", b"[one]\nenabled=0");
    let _ = add::add(&dirs, &inst, &[r], &mut NoProgress);
    assert!(!server.join("kiln/config/emf/one.ini").exists());
    assert_eq!(std::fs::read(server.join("kiln/config/emf/ONE.ini")).unwrap(), b"[one]\nenabled=0");
}

#[cfg(feature = "rented")]
#[test]
fn review_rented_emf_switch_is_one_ini_only() {
    use kiln_manage::rented::{path::RPath, plan, transport};
    for invalid in ["emf/mods/..", "emf/mods/.", "emf/mods//x", "emf/mods/x.", "emf/mods/x ", "emf/mods/a\\b"] {
        assert!(RPath::new(invalid).is_err());
    }
    for invalid in ["kiln/config/emf/world_settings/x.ini", "kiln/config/emf/emf_core.ini", "kiln/config/emf/test.json",
                    "kiln/config/emf/.ini", "kiln/config/emf/bad..ini", "KILN/config/EMF/X.ini/more"] {
        let p = RPath::new(invalid).unwrap();
        assert!(!transport::may_write(&p, false) && !transport::may_delete_stored(&p), "{p}");
        assert!(plan::unit_of(invalid).is_none(), "{p}");
    }
}

#[cfg(all(unix, feature = "rented"))]
#[test]
fn review_rented_skips_no_links_in_a_folder_it_replaces() {
    use kiln_manage::rented::{localfs::LocalFs, mirror::Layout, ops::{self, Request}, transport::Session, Auth, Protocol, RentedSpec};
    let t = tmp("linked-file");
    let dirs = DataDirs::at(t.0.join("data"));
    let host = t.0.join("host");
    put(&host, "enshrouded_server.json", b"{}");
    let spec = RentedSpec { host: "203.0.113.9".into(), port: 21, protocol: Protocol::FtpsExplicit, user: "u".into(),
        auth: Auth::Password, dir: "/".into(), pin: None, plain_ok: false, limit_kib: 0, panel_url: None };
    let layout = Layout::new(t.0.join("mirror"));
    let mut s = Session::new(Box::new(LocalFs::new(host.clone())), 0);
    let r = import_one(&dirs, &emf_lua_mod(&t.0, "one", "one", "1.0.0", ""), ModKind::Emf, "one");
    put(&host, "EMF/Mods/Owner/mod.json", br#"{"id":"one","main":"main.lua"}"#);
    let alias = ops::plan_at(&dirs, "r", layout.clone(), &mut s, &Request::Add { entries: vec![r.clone()] }, &mut NoProgress);
    if let Ok(p) = alias {
        assert!(ops::apply_at(&dirs, "r", &spec, layout.clone(), &mut s, &p.id, &mut NoProgress).is_err());
    }
    assert!(!host.join("emf/mods/one").exists());
    std::fs::rename(host.join("EMF"), host.join("owner")).unwrap();
    let plan = ops::plan_at(&dirs, "r", layout.clone(), &mut s, &Request::Add { entries: vec![r] }, &mut NoProgress).unwrap();
    ops::apply_at(&dirs, "r", &spec, layout.clone(), &mut s, &plan.id, &mut NoProgress).unwrap();
    std::os::unix::fs::symlink(&dirs.root, host.join("emf/mods/one/extra")).unwrap();
    let remove = Request::Remove { folder: "one".into() };
    assert!(ops::plan_at(&dirs, "r", layout, &mut s, &remove, &mut NoProgress).is_err());
}

#[cfg(feature = "rented")]
#[test]
fn review_rented_restore_leaves_later_hand_copy_and_changed_ini_alone() {
    use kiln_manage::rented::{localfs::LocalFs, mirror::Layout, ops::{self, Request}, transport::Session, Auth, Protocol, RentedSpec};
    let t = tmp("undo-remote");
    let dirs = DataDirs::at(t.0.join("data"));
    let host = t.0.join("host");
    put(&host, "enshrouded_server.json", b"{}");
    let spec = RentedSpec { host: "203.0.113.9".into(), port: 21, protocol: Protocol::FtpsExplicit, user: "u".into(),
        auth: Auth::Password, dir: "/".into(), pin: None, plain_ok: false, limit_kib: 0, panel_url: None };
    let layout = Layout::new(t.0.join("mirror"));
    let mut s = Session::new(Box::new(LocalFs::new(host.clone())), 0);
    let r = import_one(&dirs, &emf_lua_mod(&t.0, "one", "one", "1.0.0", r#""enabled":false"#), ModKind::Emf, "one");
    let plan = ops::plan_at(&dirs, "r", layout.clone(), &mut s, &Request::Add { entries: vec![r] }, &mut NoProgress).unwrap();
    let applied = ops::apply_at(&dirs, "r", &spec, layout.clone(), &mut s, &plan.id, &mut NoProgress).unwrap();
    put(&host, "kiln/config/emf/one.ini", b"[one]\nenabled=0\n");
    let undo = Request::Restore { backup: applied.backup.unwrap() };
    let plan = ops::plan_at(&dirs, "r", layout.clone(), &mut s, &undo, &mut NoProgress).unwrap();
    assert!(!plan.changes.iter().any(|c| c.places().contains(&"kiln/config/emf/one.ini")));
    put(&host, "emf/mods/one/main.lua", b"-- changed");
    assert!(ops::plan_at(&dirs, "r", layout.clone(), &mut s, &undo, &mut NoProgress).is_err());
}

#[cfg(feature = "rented")]
#[test]
fn review_rented_preserves_same_size_same_time_owner_edit_before_confirmation() {
    use kiln_manage::rented::{localfs::LocalFs, mirror::Layout, ops::{self, Request}, transport::Session, Auth, Protocol, RentedSpec};
    let t = tmp("remote-edit");
    let dirs = DataDirs::at(t.0.join("data"));
    let host = t.0.join("host");
    put(&host, "enshrouded_server.json", b"{}");
    put(&host, "emf/config/one.ini", b"[one]\nenabled=0");
    let spec = RentedSpec { host: "203.0.113.9".into(), port: 21, protocol: Protocol::FtpsExplicit, user: "u".into(),
        auth: Auth::Password, dir: "/".into(), pin: None, plain_ok: false, limit_kib: 0, panel_url: None };
    let layout = Layout::new(t.0.join("mirror"));
    let mut s = Session::new(Box::new(LocalFs::new(host.clone())), 0);
    let r = import_one(&dirs, &emf_lua_mod(&t.0, "one", "one", "1.0.0", r#""enabled":false"#), ModKind::Emf, "one");
    let plan = ops::plan_at(&dirs, "r", layout.clone(), &mut s, &Request::Add { entries: vec![r] }, &mut NoProgress).unwrap();
    ops::apply_at(&dirs, "r", &spec, layout.clone(), &mut s, &plan.id, &mut NoProgress).unwrap();
    assert!(!host.join("kiln/config/emf/one.ini").exists());
    let plan = ops::plan_at(&dirs, "r", layout.clone(), &mut s, &Request::Remove { folder: "one".into() }, &mut NoProgress).unwrap();
    let file = host.join("emf/mods/one/main.lua");
    let old = std::fs::metadata(&file).unwrap();
    let edit = vec![b'x'; old.len() as usize];
    std::fs::write(&file, &edit).unwrap();
    std::fs::File::options().write(true).open(&file).unwrap().set_modified(old.modified().unwrap()).unwrap();
    assert!(ops::apply_at(&dirs, "r", &spec, layout, &mut s, &plan.id, &mut NoProgress).is_err());
    assert_eq!(std::fs::read(file).unwrap(), edit);
}
