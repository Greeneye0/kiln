//! The transfer rules over a fake host: resumes, no retried login, plans in whole units, a push that leaves the
//! server as it was when any step fails, and a journal that finishes or puts back an interrupted push.

use super::fake::{Fail, Fake};
use super::mirror::{self, Layout};
use super::path::RPath;
use super::plan::{self, Change, Plan};
use super::push;
use super::transport::Session;
use crate::task::NoProgress;
use crate::ErrorCode;
use std::path::Path;

fn temp(tag: &str) -> crate::library::TempDir {
    crate::library::TempDir::new(&std::env::temp_dir(), tag).unwrap()
}

fn session(f: &Fake) -> Session {
    Session::new(Box::new(f.clone()), 0).without_pauses()
}

fn write(root: &Path, rel: &str, data: &[u8]) {
    let p = RPath::new(rel).unwrap().on(root);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn plan_of(base: &Path, work: &Path, f: &Fake) -> Plan {
    let changes = plan::diff(base, work).unwrap();
    let mut p = Plan { format: 1, id: "p1".into(), server: "s".into(), created: "now".into(), what: "add".into(), title: "t".into(),
        changes, upload_bytes: 0, upload_files: 0, notes: vec![], base: Default::default(), boot_old_kiln: None };
    p.base = mirror::fingerprint(&mut session(f), &p.places()).unwrap();
    p
}

/// A host with Night Owl 1.0 in kiln/mods, pulled into a layout; base = that mirror, work = a copy with 2.0.
fn host_with_v1() -> (Fake, crate::library::TempDir, Layout) {
    let f = Fake::new();
    f.file("kiln/mods/night-owl/kiln.mod.json", b"{\"id\":\"night-owl\",\"version\":\"1.0.0\"}");
    f.file("kiln/mods/night-owl/NightOwl.dll", b"v1 dll");
    f.file("kiln/mods/night-owl/.kiln-source.json", b"{}");
    f.file("kiln/mods/keep/kiln.mod.json", b"{\"id\":\"keep\"}");
    f.file("enshrouded_server.json", b"{}");
    let t = temp("rented-push");
    let layout = Layout::new(t.path().join("srv"));
    mirror::pull(&mut session(&f), &layout, &mut NoProgress).unwrap();
    (f, t, layout)
}

#[test]
fn an_upload_that_breaks_off_goes_on_where_the_host_stopped() {
    let f = Fake::new();
    f.dir("kiln/mods");
    let t = temp("rented-resume");
    let local = t.path().join("a.bin");
    std::fs::write(&local, b"0123456789").unwrap();
    f.fail(Fail { op: "put", path: "a.bin".into(), times: 1, code: ErrorCode::Network, after: Some(4), skip: 0 });
    let mut s = session(&f);
    s.upload(&local, &RPath::new("kiln/mods/a.bin").unwrap()).unwrap();
    assert_eq!(f.read("kiln/mods/a.bin").unwrap(), b"0123456789");
    let ops = f.ops();
    assert!(ops.contains(&"put kiln/mods/a.bin@0".to_string()) && ops.contains(&"reconnect".to_string()) && ops.contains(&"put kiln/mods/a.bin@4".to_string()), "{ops:?}");
    // a download too
    f.fail(Fail { op: "get", path: "a.bin".into(), times: 1, code: ErrorCode::Timeout, after: Some(6), skip: 0 });
    let back = t.path().join("b.bin");
    s.download(&RPath::new("kiln/mods/a.bin").unwrap(), &back, Some(10)).unwrap();
    assert_eq!(std::fs::read(&back).unwrap(), b"0123456789");
    assert!(f.ops().contains(&"get kiln/mods/a.bin@6".to_string()));
}

#[test]
fn a_refused_login_is_not_tried_again_and_tries_are_bounded() {
    let f = Fake::new();
    f.file("kiln/a", b"x");
    f.fail(Fail { op: "list", path: "kiln".into(), times: 1, code: ErrorCode::Network, after: None, skip: 0 });
    f.fail(Fail { op: "reconnect", path: "".into(), times: 1, code: ErrorCode::AuthFailed, after: None, skip: 0 });
    let e = session(&f).list(&RPath::new("kiln").unwrap()).unwrap_err();
    assert_eq!(e.code, ErrorCode::AuthFailed);
    assert_eq!(f.0.lock().unwrap().reconnects, 1);
    // a host that keeps failing: three tries, then the error
    let g = Fake::new();
    g.fail(Fail { op: "stat", path: "".into(), times: 10, code: ErrorCode::Network, after: None, skip: 0 });
    assert_eq!(session(&g).stat(&RPath::new("kiln").unwrap()).unwrap_err().code, ErrorCode::Network);
    assert_eq!(g.0.lock().unwrap().reconnects, super::transport::ATTEMPTS - 1);
    // a transfer (a listing too: a data connection on FTP) is patient, and still bounded
    let h = Fake::new();
    h.fail(Fail { op: "list", path: "".into(), times: 10, code: ErrorCode::Network, after: None, skip: 0 });
    assert_eq!(session(&h).list(&RPath::root()).unwrap_err().code, ErrorCode::Network);
    assert_eq!(h.0.lock().unwrap().reconnects, super::transport::PATIENT_ATTEMPTS - 1);
}

#[test]
fn writes_and_deletes_outside_the_mod_folders_never_reach_the_host() {
    let f = Fake::new();
    f.file("enshrouded_server.json", b"{}");
    f.file("kiln/mods/x/a", b"x");
    let t = temp("rented-scope");
    let local = t.path().join("f");
    std::fs::write(&local, b"evil").unwrap();
    let mut s = session(&f);
    for p in ["enshrouded_server.json", "dinput8.dll", "savegame/x"] {
        assert_eq!(s.upload(&local, &RPath::new(p).unwrap()).unwrap_err().code, ErrorCode::Refused, "{p}");
    }
    assert_eq!(s.remove_tree(&RPath::new("kiln/mods/x").unwrap()).unwrap_err().code, ErrorCode::Refused);
    assert_eq!(s.rename(&RPath::new("kiln/mods/x").unwrap(), &RPath::new("x").unwrap()).unwrap_err().code, ErrorCode::Refused);
    assert_eq!(f.read("enshrouded_server.json").unwrap(), b"{}");
    assert!(f.read("kiln/mods/x/a").is_some());
    // the loader only while Kiln is installed
    s.allow_proxy(true);
    s.upload(&local, &RPath::new("dinput8.dll").unwrap()).unwrap();
}

#[test]
fn a_pull_fetches_only_what_changed_and_follows_the_host() {
    let (f, _t, layout) = host_with_v1();
    let m = layout.mirror();
    assert_eq!(std::fs::read(m.join("kiln/mods/night-owl/NightOwl.dll")).unwrap(), b"v1 dll");
    assert!(!m.join("enshrouded_server.json").exists(), "only the tracked places are pulled");
    assert!(m.join("kiln/mods/night-owl/.kiln-source.json").is_file(), "a synced mod's marker is no temp name");
    f.clear_ops();
    let r = mirror::pull(&mut session(&f), &layout, &mut NoProgress).unwrap();
    assert_eq!(r.fetched, 0, "{:?}", f.ops());
    f.file("kiln/mods/night-owl/NightOwl.dll", b"v1.1 dll");
    f.0.lock().unwrap().files.remove("kiln/mods/keep/kiln.mod.json");
    let r = mirror::pull(&mut session(&f), &layout, &mut NoProgress).unwrap();
    assert_eq!((r.fetched, r.removed), (1, 1));
    assert_eq!(std::fs::read(m.join("kiln/mods/night-owl/NightOwl.dll")).unwrap(), b"v1.1 dll");
    assert!(!m.join("kiln/mods/keep/kiln.mod.json").exists());
    // a host that hides dot names: the marker and the switch are asked for by name
    f.file("kiln/mods/night-owl/.disabled", b"");
    f.0.lock().unwrap().hide_dotfiles = true;
    mirror::pull(&mut session(&f), &layout, &mut NoProgress).unwrap();
    assert!(m.join("kiln/mods/night-owl/.disabled").exists());
}

#[test]
fn a_plan_names_whole_folders_moves_and_switches() {
    let t = temp("rented-diff");
    let (b, w) = (t.path().join("b"), t.path().join("w"));
    for root in [&b, &w] {
        write(root, "kiln/mods/same/a.txt", b"same");
        write(root, "kiln/mods/changed/a.txt", b"one");
        write(root, "kiln/mods/switched/a.txt", b"s");
    }
    write(&b, "mods/Sprint/mod.json", b"{\"sf\":1}");
    write(&b, "kiln/mods/gone/a.txt", b"g");
    write(&w, "kiln/mods/changed/a.txt", b"two!");
    write(&w, "kiln/mods/changed/b.txt", b"new");
    write(&w, "kiln/mods/switched/.disabled", b"");
    write(&w, "kiln/disabled/shroudforge/Sprint/mod.json", b"{\"sf\":1}");
    write(&w, "kiln/mods/new/a.txt", b"n");
    write(&w, "kiln/state/server-library.json", b"{}");
    write(&w, "kiln/state/server-library.lock", b"");
    let mut c = plan::diff(&b, &w).unwrap();
    c.sort_by_key(|x| format!("{x:?}"));
    assert_eq!(c, vec![
        Change::Add { path: "kiln/mods/new".into(), files: 1, bytes: 1 },
        Change::Add { path: "kiln/state/server-library.json".into(), files: 1, bytes: 2 },
        Change::Move { from: "mods/Sprint".into(), to: "kiln/disabled/shroudforge/Sprint".into() },
        Change::Remove { path: "kiln/mods/gone".into(), files: 1 },
        Change::Replace { path: "kiln/mods/changed".into(), files: 2, bytes: 7 },
        Change::SwitchOff { path: "kiln/mods/switched".into() },
    ]);
    // the receipt goes last
    let ordered = plan::diff(&b, &w).unwrap();
    assert_eq!(ordered.last().unwrap().places(), vec!["kiln/state/server-library.json"]);
    // anything outside the mod folders is refused, whatever wrote it
    write(&w, "kiln/kiln.json", b"{\"policy\":\"any\"}");
    assert_eq!(plan::diff(&b, &w).unwrap_err().code, ErrorCode::Internal);
}

#[test]
fn a_push_swaps_whole_folders_in_and_leaves_nothing_staged() {
    let (f, t, layout) = host_with_v1();
    let work = t.path().join("work");
    plan::snapshot(&layout.mirror(), &work).unwrap();
    write(&work, "kiln/mods/night-owl/NightOwl.dll", b"v2 dll");
    write(&work, "kiln/mods/night-owl/extra.txt", b"x");
    write(&work, "kiln/mods/keep/.disabled", b"");
    let p = plan_of(&layout.mirror(), &work, &f);
    assert_eq!(p.changes.len(), 2, "{:?}", p.changes);
    f.clear_ops();
    let r = push::push(&mut session(&f), &layout, &p, &work, &mut NoProgress).unwrap();
    assert_eq!(r.uploaded, 4, "marker, manifest, the new dll, extra.txt");
    assert!(r.leftovers.is_empty());
    assert_eq!(f.read("kiln/mods/night-owl/NightOwl.dll").unwrap(), b"v2 dll");
    assert_eq!(f.read("kiln/mods/keep/.disabled").unwrap(), b"");
    assert!(f.tree().iter().all(|p| !super::transport::TEMP_PREFIXES.iter().any(|t| p.contains(t))), "{:?}", f.tree());
    assert!(!layout.journal().exists());
    // the new copy was complete before the old one moved: every upload comes before the first rename
    let ops = f.ops();
    let last_put = ops.iter().rposition(|o| o.starts_with("put ") && !o.contains(".disabled")).unwrap();
    let first_rename = ops.iter().position(|o| o.starts_with("rename ")).unwrap();
    assert!(last_put < first_rename, "{ops:?}");
}

#[test]
fn a_failed_swap_puts_every_step_back() {
    let (f, t, layout) = host_with_v1();
    let work = t.path().join("work");
    plan::snapshot(&layout.mirror(), &work).unwrap();
    write(&work, "kiln/mods/night-owl/NightOwl.dll", b"v2 dll");
    std::fs::remove_dir_all(work.join("kiln/mods/keep")).unwrap();
    let p = plan_of(&layout.mirror(), &work, &f);
    // the staged copy can't take the old one's place (a Windows host with the folder in use, say; a refusal, Permission,
    // falls back to an upload under the final name instead: see the 32.18 tests below)
    f.fail(Fail { op: "rename", path: "kiln/mods/.kiln-up-".into(), times: 1, code: ErrorCode::Io, after: None, skip: 0 });
    let before = f.tree();
    let e = push::push(&mut session(&f), &layout, &p, &work, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Io);
    assert!(e.message.contains("Nothing on the server changed"), "{}", e.message);
    assert_eq!(f.tree(), before, "the host is as it was");
    assert_eq!(f.read("kiln/mods/night-owl/NightOwl.dll").unwrap(), b"v1 dll");
    assert!(!layout.journal().exists());
}

#[test]
fn an_interrupted_push_is_put_back_at_the_next_connection() {
    let (f, t, layout) = host_with_v1();
    let work = t.path().join("work");
    plan::snapshot(&layout.mirror(), &work).unwrap();
    write(&work, "kiln/mods/night-owl/NightOwl.dll", b"v2 dll");
    let p = plan_of(&layout.mirror(), &work, &f);
    // the swap fails, and so does putting the old copy back (the connection is gone): the journal stays
    f.fail(Fail { op: "rename", path: "kiln/mods/.kiln-up-".into(), times: 1, code: ErrorCode::Io, after: None, skip: 0 });
    f.fail(Fail { op: "rename", path: "kiln/mods/.kiln-old-".into(), times: 3, code: ErrorCode::Network, after: None, skip: 0 });
    let e = push::push(&mut session(&f), &layout, &p, &work, &mut NoProgress).unwrap_err();
    assert!(e.message.contains("could not be put back yet"), "{}", e.message);
    // the error's "upload by hand" waits for the put-back: the next connection takes back what stands at the change's
    // places, a copy uploaded by hand meanwhile too (ftp-followups review)
    assert!(e.message.ends_with("Until then, don't start the server, and don't upload these files by hand (the launcher would take them back)."), "{}", e.message);
    assert!(layout.journal().exists());
    assert!(f.read("kiln/mods/night-owl/NightOwl.dll").is_none(), "the old copy is parked");
    // the host shows an empty game folder (its disk is not there yet): nothing is put back and nothing is forgotten
    let e = push::recover(&mut session(&Fake::new()), &layout, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{e:?}");
    assert!(layout.journal().exists());
    // next time: put back first
    push::recover(&mut session(&f), &layout, &mut NoProgress).unwrap();
    assert_eq!(f.read("kiln/mods/night-owl/NightOwl.dll").unwrap(), b"v1 dll");
    assert!(f.tree().iter().all(|p| !super::transport::TEMP_PREFIXES.iter().any(|t| p.contains(t))), "{:?}", f.tree());
    assert!(!layout.journal().exists());
}

#[test]
fn a_host_that_changed_since_the_plan_is_not_written() {
    let (f, t, layout) = host_with_v1();
    let work = t.path().join("work");
    plan::snapshot(&layout.mirror(), &work).unwrap();
    write(&work, "kiln/mods/night-owl/NightOwl.dll", b"v2 dll");
    let p = plan_of(&layout.mirror(), &work, &f);
    f.file("kiln/mods/night-owl/NightOwl.dll", b"someone else's upload");
    let e = push::push(&mut session(&f), &layout, &p, &work, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict);
    assert_eq!(f.read("kiln/mods/night-owl/NightOwl.dll").unwrap(), b"someone else's upload");
}

#[test]
fn files_the_host_keeps_in_use_are_deleted_at_the_next_change() {
    let (f, t, layout) = host_with_v1();
    let work = t.path().join("work");
    plan::snapshot(&layout.mirror(), &work).unwrap();
    std::fs::remove_dir_all(work.join("kiln/mods/night-owl")).unwrap();
    let p = plan_of(&layout.mirror(), &work, &f);
    f.fail(Fail { op: "remove_file", path: "NightOwl.dll".into(), times: 1, code: ErrorCode::Permission, after: None, skip: 0 });
    let r = push::push(&mut session(&f), &layout, &p, &work, &mut NoProgress).unwrap();
    assert_eq!(r.leftovers.len(), 1, "{r:?}");
    assert!(r.leftovers[0].starts_with("kiln/mods/.kiln-rm-"));
    assert!(f.read("kiln/mods/night-owl/kiln.mod.json").is_none(), "the mod is gone from where the server reads it");
    // the next change deletes it
    mirror::pull(&mut session(&f), &layout, &mut NoProgress).unwrap();
    let work2 = t.path().join("work2");
    plan::snapshot(&layout.mirror(), &work2).unwrap();
    write(&work2, "kiln/mods/keep/.disabled", b"");
    let p2 = plan_of(&layout.mirror(), &work2, &f);
    let r2 = push::push(&mut session(&f), &layout, &p2, &work2, &mut NoProgress).unwrap();
    assert!(r2.leftovers.is_empty());
    assert!(f.tree().iter().all(|p| !super::transport::TEMP_PREFIXES.iter().any(|t| p.contains(t))), "{:?}", f.tree());
}

#[test]
fn the_engine_receipt_on_the_host_names_no_path_of_this_pc() {
    let (f, t, layout) = host_with_v1();
    let work = layout.mirror();
    let base = t.path().join("base");
    plan::snapshot(&work, &base).unwrap();
    let key = RPath::new("mods/Sprint").unwrap().on(&work).to_string_lossy().into_owned();
    write(&work, "kiln/state/server-library.json", serde_json::to_string(&serde_json::json!({ key.clone(): { "payload": "x" } })).unwrap().as_bytes());
    let changes = plan::diff(&base, &work).unwrap();
    let mut p = Plan { format: 1, id: "p1".into(), server: "s".into(), created: "now".into(), what: "add".into(), title: "t".into(),
        changes, upload_bytes: 0, upload_files: 0, notes: vec![], base: Default::default(), boot_old_kiln: None };
    p.base = mirror::fingerprint(&mut session(&f), &p.places()).unwrap();
    push::push(&mut session(&f), &layout, &p, &work, &mut NoProgress).unwrap();
    let there = String::from_utf8(f.read("kiln/state/server-library.json").unwrap()).unwrap();
    assert!(there.contains("<rented-server>/mods/Sprint"), "{there}");
    assert!(!there.contains(&work.to_string_lossy().into_owned()), "{there}");
    // and back: the mod logic here reads the mirror's own path
    std::fs::remove_file(work.join("kiln/state/server-library.json")).unwrap();
    mirror::pull(&mut session(&f), &layout, &mut NoProgress).unwrap();
    let here: serde_json::Value = serde_json::from_slice(&std::fs::read(work.join("kiln/state/server-library.json")).unwrap()).unwrap();
    assert!(here.get(&key).is_some(), "{here}");
}

// ---------------------------------------------------------------- review findings (rented-link review, 11-29)

fn put_local(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

/// A runtime bundle with a Kiln proxy, the core, the host and a config file (as tests/rented.rs makes one).
fn bundle(dirs: &crate::paths::DataDirs, root: &Path, tag: &str, core: &[u8]) -> String {
    let s = root.join(format!("stage-{tag}"));
    put_local(&s, "kiln-runtime.json", br#"{
  "format": 1, "kiln": "0.2.0-dev", "abi": 2, "api": "0.2.28", "dotnet": "10.0.14",
  "components": { "core": { "sides": ["server", "client"], "default": true } },
  "config": ["kiln/kiln.json"]
}"#);
    put_local(&s, "core/dinput8.dll", &crate::pe::build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"], format!("KilnProxy/2 0.2.0-dev+{tag}\0").as_bytes()));
    put_local(&s, "core/kiln/kiln-core.dll", core);
    put_local(&s, "core/kiln/kiln.json", b"{}\n");
    put_local(&s, "core/kiln/host/Kiln.Host.dll", b"host");
    let zip = crate::bundle::create(&s, &root.join(format!("out-{tag}")), &crate::bundle::CreateOptions { source_date_epoch: 1_793_793_600, git: format!("f01d3a{tag}") }).unwrap();
    crate::bundle::import(dirs, &zip).unwrap().version
}

fn spec() -> super::RentedSpec {
    super::RentedSpec { host: "203.0.113.9".into(), port: 21, protocol: super::Protocol::FtpsExplicit, user: "u".into(), auth: super::Auth::Password,
        dir: "/".into(), pin: None, plain_ok: false, limit_kib: 0, panel_url: None }
}

/// A host with Kiln v1 installed through the link, and v2's bundle in the launcher.
fn kiln_host(coarse: bool) -> (Fake, crate::library::TempDir, Layout, crate::paths::DataDirs, String) {
    let f = Fake::new();
    f.0.lock().unwrap().coarse_list = coarse;
    f.file("enshrouded_server.json", b"{}");
    let t = temp("rented-kiln");
    let dirs = crate::paths::DataDirs::at(t.path().join("data"));
    let layout = Layout::new(t.path().join("srv"));
    let v1 = bundle(&dirs, t.path(), "a", b"core one");
    let p = super::kiln::plan_at(&dirs, "gtx", layout.clone(), &mut session(&f), &v1, &mut NoProgress).unwrap();
    super::kiln::apply_at(&dirs, "gtx", &spec(), layout.clone(), &mut session(&f), &p.id, &mut NoProgress).unwrap();
    assert_eq!(f.read("kiln/kiln-core.dll").unwrap(), b"core one");
    let v2 = bundle(&dirs, t.path(), "b", b"core two");
    (f, t, layout, dirs, v2)
}

fn no_temp_names(f: &Fake) {
    assert!(f.tree().iter().all(|p| !super::transport::TEMP_PREFIXES.iter().any(|t| p.contains(t))), "{:?}", f.tree());
}

#[test]
fn a_kiln_update_that_breaks_off_is_put_back_whole_at_the_next_connection_the_loader_too() {
    let (f, _t, layout, dirs, v2) = kiln_host(false);
    let before = (f.read("dinput8.dll").unwrap(), f.read("kiln/.install.json").unwrap());
    let p = super::kiln::plan_at(&dirs, "gtx", layout.clone(), &mut session(&f), &v2, &mut NoProgress).unwrap();
    // the receipt can't go into place; then the connection is gone while dinput8.dll is moved back
    // (renames whose source names the receipt: the old one to the backup, then the staged one into place)
    f.fail(Fail { op: "rename", path: "/kiln/.install.json".into(), times: 1, code: ErrorCode::Io, after: None, skip: 0 });
    f.fail(Fail { op: "rename", path: "=dinput8.dll".into(), times: 3, code: ErrorCode::Network, after: None, skip: 1 });
    let e = super::kiln::apply_at(&dirs, "gtx", &spec(), layout.clone(), &mut session(&f), &p.id, &mut NoProgress).unwrap_err();
    assert!(e.message.contains("could not be put back yet"), "{}", e.message);
    assert!(layout.journal().exists());
    // the next connection puts every step back, dinput8.dll included, and leaves no empty backup behind
    push::recover(&mut session(&f), &layout, &mut NoProgress).unwrap();
    assert_eq!((f.read("dinput8.dll").unwrap(), f.read("kiln/.install.json").unwrap()), before);
    assert_eq!(f.read("kiln/kiln-core.dll").unwrap(), b"core one");
    assert!(!layout.journal().exists());
    no_temp_names(&f);
    let backups: Vec<String> = f.tree().into_iter().filter(|p| p.starts_with("kiln/backups/rented-") && p.matches('/').count() == 3 && p.ends_with('/')).collect();
    assert!(backups.is_empty(), "the first install replaced nothing, the failed one keeps no empty backup: {backups:?}");
}

#[test]
fn a_rented_servers_plan_takes_only_the_runtime_its_caller_checked() {
    let (f, t, layout, dirs, v2) = kiln_host(false);
    let two = crate::bundle::find(&dirs, &v2).unwrap();
    let checked = crate::bundle::read(&two.file).unwrap();
    let plan = |file: &Path| super::kiln::plan_file("gtx", layout.clone(), &mut session(&f), file, Some(&checked), &mut NoProgress);
    assert_eq!(plan(&two.file).unwrap().title, plan(&two.file).unwrap().title);
    // the same version with other files took its place
    let twin = t.path().join("twin");
    std::fs::create_dir_all(&twin).unwrap();
    let other = crate::paths::DataDirs::at(twin.join("data"));
    assert_eq!(bundle(&other, &twin, "b", b"core three"), v2);
    let e = plan(&crate::bundle::find(&other, &v2).unwrap().file).unwrap_err();
    assert_eq!((e.code, e.detail.unwrap()[crate::bundle::SAID]["why"].as_str()), (ErrorCode::HashMismatch, Some("changed")));
    // the checked file itself overwritten by that other one (an import or a download meanwhile): same name, same version
    std::fs::copy(crate::bundle::find(&other, &v2).unwrap().file, &two.file).unwrap();
    assert_eq!(crate::bundle::find(&dirs, &v2).unwrap().file, two.file);
    let e = plan(&two.file).unwrap_err();
    assert_eq!((e.code, e.detail.unwrap()[crate::bundle::SAID]["why"].as_str()), (ErrorCode::HashMismatch, Some("changed")));
}

#[test]
fn a_finished_kiln_install_stays_in_when_its_cleanup_breaks_off() {
    let (f, _t, layout, dirs, v2) = kiln_host(false);
    let p = super::kiln::plan_at(&dirs, "gtx", layout.clone(), &mut session(&f), &v2, &mut NoProgress).unwrap();
    f.fail(Fail { op: "list", path: "=kiln/backups".into(), times: 10, code: ErrorCode::Network, after: None, skip: 0 });
    super::kiln::apply_at(&dirs, "gtx", &spec(), layout.clone(), &mut session(&f), &p.id, &mut NoProgress).unwrap();
    f.0.lock().unwrap().fails.clear();
    push::recover(&mut session(&f), &layout, &mut NoProgress).unwrap();
    assert_eq!(f.read("kiln/kiln-core.dll").unwrap(), b"core two", "the next connection keeps the install");
    assert!(f.tree().iter().any(|p| p.starts_with("kiln/backups/rented-")), "the old files kept under the backup's own name: {:?}", f.tree());
}

#[test]
fn a_kiln_update_on_a_host_whose_listings_show_minutes_is_written() {
    let (f, _t, layout, dirs, v2) = kiln_host(true);
    let p = super::kiln::plan_at(&dirs, "gtx", layout.clone(), &mut session(&f), &v2, &mut NoProgress).unwrap();
    super::kiln::apply_at(&dirs, "gtx", &spec(), layout.clone(), &mut session(&f), &p.id, &mut NoProgress).unwrap();
    assert_eq!(f.read("kiln/kiln-core.dll").unwrap(), b"core two");
}

/// The look for what a broken upload left is an extra of an update: a host that stops answering there doesn't stop it,
/// and the next plan looks again. A repair is asked for exactly that look, and says when it can't be made.
#[test]
fn a_kiln_update_goes_on_when_the_host_stops_answering_the_look_for_damage() {
    let (f, t, layout, dirs, _) = kiln_host(false);
    let core = vec![7; 40_000];
    let (c, d) = (bundle(&dirs, t.path(), "c", &core), bundle(&dirs, t.path(), "d", &core));
    let plan = |v: &str| super::kiln::plan_at(&dirs, "gtx", layout.clone(), &mut session(&f), v, &mut NoProgress);
    let p = plan(&c).unwrap();
    super::kiln::apply_at(&dirs, "gtx", &spec(), layout.clone(), &mut session(&f), &p.id, &mut NoProgress).unwrap();
    let mut q = super::quirks::Quirks::load(&layout);
    q.whole = false;
    q.save(&layout).unwrap();
    f.fail(Fail { op: "head", path: "kiln-core.dll".into(), times: 1000, code: ErrorCode::Network, after: None, skip: 0 });
    let p = plan(&d).unwrap();
    assert!(!format!("{:?}", p.changes).contains("kiln-core"), "{:?}", p.changes);
    assert!(!super::quirks::Quirks::load(&layout).whole);
    assert_eq!(plan(&c).unwrap_err().code, ErrorCode::Network);
    f.0.lock().unwrap().fails.clear();
    plan(&d).unwrap();
    assert!(super::quirks::Quirks::load(&layout).whole);
}

#[test]
fn steps_the_journal_names_but_that_never_ran_are_put_back_without_locking_the_server_out() {
    let (f, _t, layout) = host_with_v1();
    // the launcher stopped right after writing these steps to the journal, before the host saw them
    std::fs::write(layout.journal(), serde_json::json!({
        "format": 1, "plan": "p", "phase": "swap", "staged": [], "parked": [],
        "done": [
            { "step": "renamed", "from": "kiln/mods/keep", "to": "kiln/mods/.kiln-old-ab12-keep" },
            { "step": "touched", "path": "kiln/mods/night-owl/.disabled" },
        ],
    }).to_string()).unwrap();
    let before = f.tree();
    push::recover(&mut session(&f), &layout, &mut NoProgress).unwrap();
    assert!(!layout.journal().exists());
    assert_eq!(f.tree(), before);
}

#[test]
fn a_swap_put_back_leaves_no_staged_copy_on_the_host() {
    let (f, t, layout) = host_with_v1();
    let work = t.path().join("work");
    plan::snapshot(&layout.mirror(), &work).unwrap();
    write(&work, "kiln/mods/new-one/a.txt", b"n");
    write(&work, "kiln/mods/new-two/a.txt", b"m");
    let p = plan_of(&layout.mirror(), &work, &f);
    assert_eq!(p.changes.len(), 2, "{:?}", p.changes);
    // the first new folder goes into place, the second can't: the first moves back to its staged name
    f.fail(Fail { op: "rename", path: "kiln/mods/.kiln-up-".into(), times: 1, code: ErrorCode::Io, after: None, skip: 1 });
    push::push(&mut session(&f), &layout, &p, &work, &mut NoProgress).unwrap_err();
    assert!(f.read("kiln/mods/new-one/a.txt").is_none());
    no_temp_names(&f);
}

// ---------------------------------------------------------------- hosts that refuse names or limit connections (32.18)

/// A bundle like [`bundle`] plus Enshwick's version file (the file G-Portal refused) and a file sorted after it.
fn bundle_ew(dirs: &crate::paths::DataDirs, root: &Path, tag: &str) -> String {
    let s = root.join(format!("stage-ew-{tag}"));
    put_local(&s, "kiln-runtime.json", br#"{
  "format": 1, "kiln": "0.2.0-dev", "abi": 2, "api": "0.2.28", "dotnet": "10.0.14",
  "components": { "core": { "sides": ["server", "client"], "default": true } },
  "config": ["kiln/kiln.json"]
}"#);
    put_local(&s, "core/dinput8.dll", &crate::pe::build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"], format!("KilnProxy/2 0.2.0-dev+{tag}\0").as_bytes()));
    put_local(&s, "core/kiln/kiln-core.dll", format!("core {tag}").as_bytes());
    put_local(&s, "core/kiln/kiln.json", b"{}\n");
    put_local(&s, "core/kiln/host/Kiln.Host.dll", b"host");
    put_local(&s, "core/kiln/plugins/enshwick/LICENSE.txt", b"MIT");
    put_local(&s, "core/kiln/plugins/enshwick/enshwick-version.txt", format!("v1.0.0-alpha.14\n{tag}\n").as_bytes());
    put_local(&s, "core/kiln/sigdb/server.json", b"{}");
    let zip = crate::bundle::create(&s, &root.join(format!("out-ew-{tag}")), &crate::bundle::CreateOptions { source_date_epoch: 1_793_793_600, git: "f01d3a5".into() }).unwrap();
    crate::bundle::import(dirs, &zip).unwrap().version
}

const EW: &str = "kiln/plugins/enshwick/enshwick-version.txt";

fn ew_host() -> (Fake, crate::library::TempDir, Layout, crate::paths::DataDirs) {
    let f = Fake::new();
    f.file("enshrouded_server.json", b"{}");
    let t = temp("rented-ew");
    let dirs = crate::paths::DataDirs::at(t.path().join("data"));
    let layout = Layout::new(t.path().join("srv"));
    (f, t, layout, dirs)
}

fn install(f: &Fake, layout: &Layout, dirs: &crate::paths::DataDirs, v: &str) -> crate::Result<super::ops::RentedStatus> {
    let p = super::kiln::plan_at(dirs, "gp", layout.clone(), &mut session(f), v, &mut NoProgress).unwrap();
    super::kiln::apply_at(dirs, "gp", &spec(), layout.clone(), &mut session(f), &p.id, &mut NoProgress)
}

#[test]
fn a_kiln_install_on_a_host_that_refuses_one_temporary_name_puts_that_file_and_the_rest_up_under_their_own_names() {
    let (f, t, layout, dirs) = ew_host();
    let v1 = bundle_ew(&dirs, t.path(), "a");
    // G-Portal: STOR of kiln/.kiln-up-<r>/kiln/plugins/enshwick/enshwick-version.txt answered 550 permission denied
    f.fail(Fail { op: "put", path: format!("/{EW}"), times: 10, code: ErrorCode::Permission, after: None, skip: 0 });
    let st = install(&f, &layout, &dirs, &v1).unwrap();
    assert_eq!(st.kiln.map(|k| k.version), Some(v1.clone()));
    assert_eq!(f.read(EW).unwrap(), b"v1.0.0-alpha.14\na\n");
    assert_eq!(f.read("kiln/sigdb/server.json").unwrap(), b"{}");
    assert!(f.read("kiln/.install.json").is_some() && f.read("dinput8.dll").is_some());
    no_temp_names(&f);
    let ops = f.ops();
    // files before it went up staged; it and every file after it under their own names
    assert!(ops.iter().any(|o| o.starts_with("put kiln/.kiln-up-") && o.ends_with("/kiln/host/Kiln.Host.dll@0")), "{ops:?}");
    for direct in [EW, "kiln/sigdb/server.json", "kiln/.install.json"] {
        assert!(ops.contains(&format!("put {direct}@0")), "{direct}: {ops:?}");
    }
    // remembered (the file went up under its own name), by this launcher: the next install goes direct from the start,
    // and its plan says so
    let q = super::quirks::Quirks::load(&layout);
    assert!(q.direct_upload);
    assert_eq!(q.refused.as_deref(), Some(EW));
    assert_eq!(q.learned_by.as_deref(), Some(crate::version()));
    let v2 = bundle_ew(&dirs, t.path(), "b");
    let p = super::kiln::plan_at(&dirs, "gp", layout.clone(), &mut session(&f), &v2, &mut NoProgress).unwrap();
    assert!(p.notes.iter().any(|n| n.contains("refuses temporary file names")), "{:?}", p.notes);
    f.clear_ops();
    super::kiln::apply_at(&dirs, "gp", &spec(), layout.clone(), &mut session(&f), &p.id, &mut NoProgress).unwrap();
    let ops = f.ops();
    assert!(!ops.iter().any(|o| o.starts_with("put kiln/.kiln-up-")), "nothing staged: {ops:?}");
    assert!(ops.contains(&"put kiln/kiln-core.dll@0".to_string()), "{ops:?}");
    assert_eq!(f.read("kiln/kiln-core.dll").unwrap(), b"core b");
    assert_eq!(f.read(EW).unwrap(), b"v1.0.0-alpha.14\nb\n");
    // the old files are in the backup, as with staged uploads
    assert!(f.tree().iter().any(|p| p.starts_with("kiln/backups/rented-") && p.ends_with("/kiln/kiln-core.dll")), "{:?}", f.tree());
    no_temp_names(&f);
}

#[test]
fn a_file_the_host_refuses_under_its_own_name_too_is_named_and_nothing_stays_changed() {
    let (f, t, layout, dirs) = ew_host();
    let v1 = bundle_ew(&dirs, t.path(), "a");
    // a host-side filter on the name itself (staged and final)
    f.fail(Fail { op: "put", path: "enshwick-version.txt".into(), times: 100, code: ErrorCode::Permission, after: None, skip: 0 });
    let before = f.tree();
    let e = install(&f, &layout, &dirs, &v1).unwrap_err();
    assert_eq!(e.code, ErrorCode::Permission);
    assert!(e.message.starts_with(&format!("The server refused {EW} (")), "{}", e.message);
    assert!(e.message.contains("Upload the server pack by hand") && e.message.contains("ask your host"), "{}", e.message);
    assert!(e.message.contains("Nothing on the server changed"), "{}", e.message);
    let d = e.detail.unwrap();
    assert_eq!((d["file"].as_str(), d["putBack"].as_bool()), (Some(EW), Some(true)));
    // (folders the install made stay, as after a staged install that was put back)
    let files = |v: Vec<String>| v.into_iter().filter(|p| !p.ends_with('/')).collect::<Vec<_>>();
    assert_eq!(files(f.tree()), files(before), "every file that went up under its own name was taken back");
    assert!(!layout.journal().exists());
    // the upload under its own name did not help: nothing is learned, the next change offers temporary names again
    assert!(!super::quirks::Quirks::load(&layout).direct_upload, "{:?}", super::quirks::Quirks::load(&layout));
}

#[test]
fn a_refused_move_into_place_falls_back_to_an_upload_under_the_final_name() {
    let (f, t, layout, dirs) = ew_host();
    let v1 = bundle_ew(&dirs, t.path(), "a");
    // RNTO of the staged receipt refused (renames whose source is the staged copy)
    f.fail(Fail { op: "rename", path: "/kiln/.install.json".into(), times: 1, code: ErrorCode::Permission, after: None, skip: 0 });
    install(&f, &layout, &dirs, &v1).unwrap();
    assert!(f.ops().contains(&"put kiln/.install.json@0".to_string()));
    assert!(f.read("kiln/.install.json").is_some());
    no_temp_names(&f);
    assert!(super::quirks::Quirks::load(&layout).direct_upload);
}

#[test]
fn a_direct_install_that_fails_after_the_loader_went_up_takes_the_loader_back_too() {
    let (f, t, layout, dirs) = ew_host();
    let v1 = bundle_ew(&dirs, t.path(), "a");
    // a host that refused a temporary name once: every later file goes up under its own name, dinput8.dll too
    f.fail(Fail { op: "put", path: format!("/{EW}"), times: 1, code: ErrorCode::Permission, after: None, skip: 0 });
    install(&f, &layout, &dirs, &v1).unwrap();
    assert!(super::quirks::Quirks::load(&layout).direct_upload);
    let old_loader = f.read("dinput8.dll").unwrap();
    // the update's receipt, the last file, never gets through: dinput8.dll (in the game folder, beside no folder the
    // launcher may write) is already up and must be taken back, the old one put back
    let v2 = bundle_ew(&dirs, t.path(), "b");
    f.fail(Fail { op: "put", path: "=kiln/.install.json".into(), times: super::transport::PATIENT_ATTEMPTS, code: ErrorCode::Timeout, after: None, skip: 0 });
    let before = f.tree();
    let e = install(&f, &layout, &dirs, &v2).unwrap_err();
    assert!(e.message.ends_with("Nothing on the server changed: every step was put back."), "{}", e.message);
    assert_eq!(f.read("dinput8.dll").as_deref(), Some(&old_loader[..]), "{:?}", f.tree());
    assert_eq!(f.read("kiln/kiln-core.dll").unwrap(), b"core a");
    let files = |v: Vec<String>| v.into_iter().filter(|p| !p.ends_with('/')).collect::<Vec<_>>();
    assert_eq!(files(f.tree()), files(before));
    assert!(!layout.journal().exists(), "nothing left for the next connection to put back");
    // and the next install is not held by an earlier change that could not be put back
    install(&f, &layout, &dirs, &v2).unwrap();
    assert_eq!(f.read("kiln/kiln-core.dll").unwrap(), b"core b");
    assert_ne!(f.read("dinput8.dll").unwrap(), old_loader);
    no_temp_names(&f);
}

#[test]
fn data_connections_that_time_out_are_tried_again_patiently_and_a_last_failure_names_the_file() {
    let (f, t, layout, dirs) = ew_host();
    let v1 = bundle_ew(&dirs, t.path(), "a");
    // the host lets data connections time out for a while (G-Portal, passive port 58000), more often than the three
    // tries of before
    f.fail(Fail { op: "put", path: "Kiln.Host.dll".into(), times: 4, code: ErrorCode::Timeout, after: None, skip: 0 });
    install(&f, &layout, &dirs, &v1).unwrap();
    assert_eq!(f.read("kiln/host/Kiln.Host.dll").unwrap(), b"host");
    assert!(!super::quirks::Quirks::load(&layout).direct_upload, "a time-out is no refusal");
    // (the gap between data connections is the FTP client's: tests/rented_ftp.rs)
    // one that never comes back: the file and the step are named
    let (g, t2, layout2, dirs2) = ew_host();
    let v = bundle_ew(&dirs2, t2.path(), "a");
    g.fail(Fail { op: "put", path: "Kiln.Host.dll".into(), times: 100, code: ErrorCode::Timeout, after: None, skip: 0 });
    let e = install(&g, &layout2, &dirs2, &v).unwrap_err();
    assert_eq!(e.code, ErrorCode::Timeout);
    assert!(e.message.starts_with("The server stopped answering while kiln/host/Kiln.Host.dll went up (injected"), "{}", e.message);
    assert!(e.message.contains("upload the server pack by hand") && e.message.ends_with("Nothing on the server changed."), "{}", e.message);
    no_temp_names(&g);
}

#[test]
fn a_resumed_upload_the_host_refuses_starts_the_staged_copy_again() {
    let f = Fake::new();
    f.dir("kiln/mods");
    let t = temp("rented-resume-refused");
    let local = t.path().join("a.bin");
    std::fs::write(&local, b"0123456789").unwrap();
    // the connection breaks after 4 bytes; the host then refuses to go on with the file (no REST/APPE right)
    f.fail(Fail { op: "put", path: ".kiln-up-x".into(), times: 1, code: ErrorCode::Network, after: Some(4), skip: 0 });
    f.fail(Fail { op: "put", path: ".kiln-up-x".into(), times: 1, code: ErrorCode::Permission, after: Some(0), skip: 0 });
    session(&f).upload(&local, &RPath::new("kiln/mods/.kiln-up-x").unwrap()).unwrap();
    assert_eq!(f.read("kiln/mods/.kiln-up-x").unwrap(), b"0123456789");
    let ops = f.ops();
    assert!(ops.contains(&"put kiln/mods/.kiln-up-x@4".to_string()) && ops.contains(&"rm kiln/mods/.kiln-up-x".to_string()), "{ops:?}");
}

#[test]
fn a_mod_push_on_a_host_that_refuses_temporary_names_goes_up_under_its_own_name_and_is_put_back_whole() {
    let (f, t, layout) = host_with_v1();
    let work = t.path().join("work");
    plan::snapshot(&layout.mirror(), &work).unwrap();
    write(&work, "kiln/mods/night-owl/NightOwl.dll", b"v2 dll");
    write(&work, "kiln/mods/night-owl/night-owl-version.txt", b"2.0");
    write(&work, "kiln/mods/new-one/a.txt", b"n");
    let p = plan_of(&layout.mirror(), &work, &f);
    f.fail(Fail { op: "put", path: "/night-owl-version.txt".into(), times: 1, code: ErrorCode::Permission, after: None, skip: 0 });
    let done = push::push(&mut session(&f), &layout, &p, &work, &mut NoProgress).unwrap();
    assert!(done.uploaded >= 4, "{done:?}");
    assert_eq!(f.read("kiln/mods/night-owl/NightOwl.dll").unwrap(), b"v2 dll");
    assert_eq!(f.read("kiln/mods/night-owl/night-owl-version.txt").unwrap(), b"2.0");
    assert_eq!(f.read("kiln/mods/new-one/a.txt").unwrap(), b"n");
    no_temp_names(&f);
    assert!(super::quirks::Quirks::load(&layout).direct_upload);
    // remembered: a later change uploads under the final names, and a failure after it takes the upload back
    mirror::pull(&mut session(&f), &layout, &mut NoProgress).unwrap();
    let work2 = t.path().join("work2");
    plan::snapshot(&layout.mirror(), &work2).unwrap();
    write(&work2, "kiln/mods/third/a.txt", b"3");
    std::fs::remove_dir_all(work2.join("kiln/mods/keep")).unwrap();
    let p2 = plan_of(&layout.mirror(), &work2, &f);
    let before = f.tree();
    f.clear_ops();
    f.fail(Fail { op: "rename", path: "=kiln/mods/keep".into(), times: 1, code: ErrorCode::Io, after: None, skip: 0 });
    let e = push::push(&mut session(&f), &layout, &p2, &work2, &mut NoProgress).unwrap_err();
    assert!(e.message.contains("Nothing on the server changed"), "{}", e.message);
    let ops = f.ops();
    assert!(!ops.iter().any(|o| o.starts_with("put kiln/mods/.kiln-up-")), "nothing staged: {ops:?}");
    assert_eq!(f.tree(), before, "{ops:?}");
}

#[test]
fn staged_paths_in_errors_read_as_the_game_folder_path() {
    let e = crate::Error::new(ErrorCode::Permission, "STOR: the server answered 550 permission denied")
        .with_detail(serde_json::json!({ "remote": "kiln/mods/.kiln-up-ab12-night-owl/sub/a.dll" }));
    let n = push::named("kiln/mods/night-owl", e, "Upload it by hand");
    assert_eq!(n.message, "The server refused kiln/mods/night-owl/sub/a.dll (STOR: the server answered 550 permission denied). Upload it by hand, or ask your host why it refuses this file.");
    let e = crate::Error::new(ErrorCode::Io, "x").with_detail(serde_json::json!({ "remote": "kiln/.kiln-up-ab12/kiln/x.dll" }));
    assert_eq!(push::named("kiln/x.dll", e, "-").message, "kiln/x.dll: x");
    // what the page acts on stays in the detail: the password to ask (a reconnect's login refused), the key to trust
    let e = crate::Error::new(ErrorCode::AuthFailed, "Login incorrect.").with_detail(serde_json::json!({ "needSecret": true }));
    let e = push::with_remote(e, "kiln/.kiln-up-ab12/kiln/x.dll");
    let n = push::named("kiln/x.dll", e, "-");
    assert_eq!((n.code, n.detail.as_ref().and_then(|d| d["needSecret"].as_bool())), (ErrorCode::AuthFailed, Some(true)), "{n:?}");
    let e = crate::Error::new(ErrorCode::ConsentRequired, "trust?").with_detail(serde_json::json!({ "trust": { "fingerprint": "SHA256:x" } }));
    let n = push::named("kiln/x.dll", push::with_remote(e, "kiln/x.dll"), "-");
    assert_eq!(n.detail.as_ref().and_then(|d| d["trust"]["fingerprint"].as_str()), Some("SHA256:x"), "{n:?}");
}

// ---------------------------------------------------------------- ftp-gportal follow-ups (32.18)

fn learned_direct(layout: &Layout) {
    std::fs::create_dir_all(&layout.root).unwrap();
    std::fs::write(layout.root.join("host.json"), serde_json::json!({ "directUpload": true, "refused": EW, "learnedBy": crate::version() }).to_string()).unwrap();
}

/// The update's (or install's) last file, the receipt, never gets through, and the host refuses every `.kiln-rm-` name
/// the put-back moves the new copies to.
fn receipt_fails_and_parked_names_are_refused(f: &Fake, receipt: &str) {
    f.fail(Fail { op: "put", path: format!("={receipt}"), times: super::transport::PATIENT_ATTEMPTS, code: ErrorCode::Timeout, after: None, skip: 0 });
    f.fail(Fail { op: "rename_to", path: "/.kiln-rm-".into(), times: 1000, code: ErrorCode::Permission, after: None, skip: 0 });
}

fn files_of(v: Vec<String>) -> Vec<String> {
    v.into_iter().filter(|p| !p.ends_with('/')).collect()
}

#[test]
fn a_direct_update_on_a_host_that_refuses_the_parked_names_too_is_put_back_whole_the_loader_too() {
    let (f, t, layout, dirs) = ew_host();
    let v1 = bundle_ew(&dirs, t.path(), "a");
    // learned: the host refused a temporary name once, and that file went up under its own name
    f.fail(Fail { op: "put", path: format!("/{EW}"), times: 1, code: ErrorCode::Permission, after: None, skip: 0 });
    install(&f, &layout, &dirs, &v1).unwrap();
    assert!(super::quirks::Quirks::load(&layout).direct_upload);
    let (old_loader, old_receipt) = (f.read("dinput8.dll").unwrap(), f.read("kiln/.install.json").unwrap());
    let v2 = bundle_ew(&dirs, t.path(), "b");
    receipt_fails_and_parked_names_are_refused(&f, "kiln/.install.json");
    let before = f.tree();
    f.clear_ops();
    let e = install(&f, &layout, &dirs, &v2).unwrap_err();
    assert!(e.message.ends_with("Nothing on the server changed: every step was put back."), "{}", e.message);
    // inside kiln/ the new copies were deleted under their own names and the old ones moved back; the game folder's
    // loader was neither parked beside itself nor deleted by name: the old one's bytes went back over the new one
    assert_eq!(f.read("dinput8.dll").as_deref(), Some(&old_loader[..]));
    assert_eq!(f.read("kiln/.install.json").as_deref(), Some(&old_receipt[..]));
    assert_eq!(f.read("kiln/kiln-core.dll").unwrap(), b"core a");
    assert_eq!(f.read(EW).unwrap(), b"v1.0.0-alpha.14\na\n");
    assert_eq!(files_of(f.tree()), files_of(before));
    assert!(!layout.journal().exists(), "nothing left for the next connection to put back");
    let ops = f.ops();
    assert!(!ops.iter().any(|o| o == "rm dinput8.dll" || o.starts_with("rename dinput8.dll -> .kiln-")), "{ops:?}");
    assert!(ops.iter().any(|o| o.starts_with("get kiln/backups/.kiln-up-") && o.ends_with("/dinput8.dll@0")), "{ops:?}");
    assert_eq!(ops.iter().filter(|o| *o == "put dinput8.dll@0").count(), 2, "the update's copy, then the old one written back: {ops:?}");
    assert!(ops.contains(&"rm kiln/kiln-core.dll".to_string()), "{ops:?}");
    // and the next install is not held by an earlier change that could not be put back
    f.0.lock().unwrap().fails.clear();
    install(&f, &layout, &dirs, &v2).unwrap();
    assert_eq!(f.read("kiln/kiln-core.dll").unwrap(), b"core b");
    no_temp_names(&f);
}

#[test]
fn a_direct_mod_push_on_a_host_that_refuses_the_parked_names_too_is_put_back_whole() {
    let (f, t, layout) = host_with_v1();
    learned_direct(&layout);
    let work = t.path().join("work");
    plan::snapshot(&layout.mirror(), &work).unwrap();
    write(&work, "kiln/mods/night-owl/NightOwl.dll", b"v2 dll");
    write(&work, "kiln/mods/night-owl/extra.txt", b"x");
    write(&work, "kiln/state/server-library.json", b"{}");
    let p = plan_of(&layout.mirror(), &work, &f);
    assert_eq!(p.changes.len(), 2, "{:?}", p.changes);
    receipt_fails_and_parked_names_are_refused(&f, "kiln/state/server-library.json");
    let before = f.tree();
    let e = push::push(&mut session(&f), &layout, &p, &work, &mut NoProgress).unwrap_err();
    assert!(e.message.ends_with("Nothing on the server changed: every step was put back."), "{}", e.message);
    // the new folder, uploaded under its own name, was deleted under it (files first), and the old one moved back
    assert_eq!(f.read("kiln/mods/night-owl/NightOwl.dll").unwrap(), b"v1 dll");
    assert!(f.read("kiln/mods/night-owl/extra.txt").is_none());
    assert_eq!(files_of(f.tree()), files_of(before));
    assert!(!layout.journal().exists());
    no_temp_names(&f);
}

#[test]
fn a_first_direct_install_whose_loader_the_host_will_not_move_aside_says_it_stays() {
    let (f, t, layout, dirs) = ew_host();
    learned_direct(&layout);
    let v1 = bundle_ew(&dirs, t.path(), "a");
    receipt_fails_and_parked_names_are_refused(&f, "kiln/.install.json");
    let before = f.tree();
    let e = install(&f, &layout, &dirs, &v1).unwrap_err();
    // no old loader to write back, and the game folder's file is never deleted by name: it stays, and the message says so
    assert!(e.message.ends_with("Every step was put back except dinput8.dll: the host refused to move the new copy aside, so it stays on the server."), "{}", e.message);
    let d = e.detail.unwrap();
    assert_eq!((d["putBack"].as_bool(), d["kept"].clone()), (Some(true), serde_json::json!(["dinput8.dll"])));
    let mut want = files_of(before);
    want.push("dinput8.dll".into());
    want.sort();
    assert_eq!(files_of(f.tree()), want, "every file in kiln/ was taken back");
    assert!(!layout.journal().exists());
    // nothing holds the next install: the loader there is Kiln's own, replaced as on a server unzipped by hand
    f.0.lock().unwrap().fails.clear();
    install(&f, &layout, &dirs, &v1).unwrap();
    assert!(f.read("kiln/.install.json").is_some());
    no_temp_names(&f);
}

#[test]
fn a_file_that_appears_where_one_is_moved_into_place_teaches_nothing_and_is_left_alone() {
    let (f, t, layout, dirs) = ew_host();
    let v1 = bundle_ew(&dirs, t.path(), "a");
    // someone uploads a receipt by hand just as the launcher moves its staged one into place: RNTO "550 exists"
    f.0.lock().unwrap().race = Some(("kiln/.install.json".into(), b"by hand".to_vec()));
    let e = install(&f, &layout, &dirs, &v1).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{}", e.message);
    assert!(e.message.contains("appeared on the server meanwhile"), "{}", e.message);
    assert!(e.message.ends_with("Nothing on the server changed: every step was put back."), "{}", e.message);
    assert_eq!(f.read("kiln/.install.json").unwrap(), b"by hand", "the other upload is left as it is");
    assert!(!layout.journal().exists(), "nothing holds the next change");
    assert!(!super::quirks::Quirks::load(&layout).direct_upload, "a race is no refusal of temporary names");
    no_temp_names(&f);
}

/// (0.2.0-dev.32.37 review) A rented server's settings for its players' pack: its kiln/config files (bounded) and the
/// gameSettings of its enshrouded_server.json are read, nothing is written on the host, and only gameSettings of that
/// file is kept on this PC (its name, password, groups never). The players' pack reads that copy.
#[test]
fn a_rented_servers_settings_are_read_only_for_its_players_pack() {
    let f = Fake::new();
    f.file("kiln/config/alpha.json", b"{ \"range\": 5 }\n");
    f.file("kiln/config/emf/beta.ini", b"a = 1\n");
    f.file("kiln/config/huge.json", &vec![b' '; (super::ops::SETTINGS_FILE_MAX + 1) as usize]);
    f.file("enshrouded_server.json", br#"{"name": "Pawz place", "password": "hunter2", "userGroups": [{"name": "Admin", "password": "x"}],
        "gameSettings": {"playerHealthFactor": 2}}"#);
    let t = temp("rented-players-settings");
    let layout = Layout::new(t.path().join("srv"));
    std::fs::create_dir_all(layout.mirror()).unwrap();
    let r = super::ops::players_settings_at(&layout, &mut session(&f), &mut NoProgress).unwrap();
    assert_eq!((r.files, r.game_settings), (2, true));
    assert!(r.skipped.iter().any(|s| s.contains("huge.json")), "{:?}", r.skipped);
    let dir = super::ops::players_settings_dir(&layout);
    assert_eq!(std::fs::read(dir.join("kiln/config/alpha.json")).unwrap(), b"{ \"range\": 5 }\n");
    assert!(dir.join("kiln/config/emf/beta.ini").is_file() && !dir.join("kiln/config/huge.json").exists());
    let game = std::fs::read_to_string(dir.join("enshrouded_server.json")).unwrap();
    assert!(game.contains("playerHealthFactor") && !game.contains("hunter2") && !game.contains("Pawz") && !game.contains("userGroups"), "{game}");
    assert_eq!(super::ops::players_settings_last(&layout).map(|l| l.files), Some(2));
    let writes: Vec<String> = f.ops().into_iter().filter(|o| ["put", "mkdir", "rename", "rm", "rmdir"].iter().any(|w| o.starts_with(&format!("{w} ")))).collect();
    assert!(writes.is_empty(), "nothing written on the host: {writes:?}");

    // the players' pack reads that copy (no mods on this mirror: the file belongs to no mod of the pack)
    let dirs = crate::paths::DataDirs::at(t.path().join("data"));
    let inst = super::ops::mirror_instance("rent1", &layout);
    let src = crate::server::players_pack::source_at(&dirs, &inst, &dir).unwrap();
    assert!(src.plan.game_settings);
    assert!(src.plan.settings_left_out.iter().any(|s| s.path == "alpha.json" && s.why == "not-in-pack"), "{:?}", src.plan.settings_left_out);

    // read again: the copy is replaced whole (a file gone from the host is gone here too)
    let g = Fake::new();
    g.file("kiln/config/alpha.json", b"{ \"range\": 6 }\n");
    let r = super::ops::players_settings_at(&layout, &mut session(&g), &mut NoProgress).unwrap();
    assert_eq!((r.files, r.game_settings), (1, false));
    assert!(!dir.join("kiln/config/emf/beta.ini").exists() && !dir.join("enshrouded_server.json").exists());
}

/// Bug 8 (point 18): a rented server mirror pulls no `kiln/plugins/` DLLs and no server exe, only `kiln/.install.json`
/// and `shroudforge/state.json`. When Kiln hosts ShroudForge there, new EML mods go straight into `mods/<id>/` with
/// `extended.mod.json` (`enabled: true`), and previously-synced EML copies in `kiln/eml/mods/` move there on the next change.
#[test]
fn rented_server_with_shroudforge_places_and_moves_eml_mods_into_mods_folder() {
    let t = temp("rented-eml-sf");
    let dirs = crate::paths::DataDirs::at(t.path().join("data"));
    let eml_src = t.path().join("src/stacks");
    write(&eml_src, "mod.json", br#"{"id":"stacks","name":"Stacks","version":"1.0.0"}"#);
    write(&eml_src, "src/mod.lua", b"return {}");
    let sf_src = t.path().join("src/sf-core");
    write(&sf_src, "mod.json", br#"{"id":"sf-core","name":"SF Core","version":"1.0.0"}"#);
    write(&sf_src, "extended.mod.json", br#"{"schemaVersion":1,"launcher":"SF","enabled":false,"targets":["client","server"],"settings":{}}"#);
    write(&sf_src, "src/mod.lua", b"return {}");
    let eml = crate::library::import(&dirs, &[eml_src], &mut NoProgress).unwrap().imported.pop().unwrap();
    let sf = crate::library::import(&dirs, &[sf_src], &mut NoProgress).unwrap().imported.pop().unwrap();

    // Receipt on the host listing Kiln's ShroudForge adapter + runtime (mirror does not pull kiln/plugins/)
    let receipt = br#"{"format":1,"installId":"r1","installed":"2026-12-23T00:00:00Z","runtime":{"version":"0.2.0-dev.33.30","components":["core","shroudforge"]},"side":"server","files":[
        {"path":"kiln/plugins/kiln-shroudforge.dll","sha256":"00","size":1},
        {"path":"kiln/plugins/shroudforge/shroudforge-runtime.dll","sha256":"00","size":1}
    ]}"#;

    // 1. Host already has shroudforge/state.json applied -> adding an EML mod places it in mods/stacks with enabled: true
    let f1 = Fake::new();
    f1.file("kiln/.install.json", receipt);
    f1.file("shroudforge/state.json", br#"{"assets":{"status":"applied"}}"#);
    let layout1 = Layout::new(t.path().join("srv1"));
    let p1 = super::ops::plan_at(&dirs, "r1", layout1.clone(), &mut session(&f1), &super::ops::Request::Add { entries: vec![eml.clone()] }, &mut NoProgress).unwrap();
    super::ops::apply_at(&dirs, "r1", &spec(), layout1.clone(), &mut session(&f1), &p1.id, &mut NoProgress).unwrap();
    assert!(f1.read("mods/stacks/mod.json").is_some(), "EML mod must land in mods/ on rented host");
    assert!(f1.read("kiln/eml/mods/stacks/mod.json").is_none());
    let ext: serde_json::Value = serde_json::from_slice(&f1.read("mods/stacks/extended.mod.json").expect("extended.mod.json")).unwrap();
    assert_eq!((ext["launcher"].as_str(), ext["enabled"].as_bool()), (Some("EML"), Some(true)));

    // 2. Host starts without ShroudForge active -> EML lands in kiln/eml/mods/stacks -> next change adds SF mod ->
    //    the plan moves stacks into mods/stacks with enabled: true
    let f2 = Fake::new();
    f2.file("kiln/.install.json", receipt);
    let layout2 = Layout::new(t.path().join("srv2"));
    let p2a = super::ops::plan_at(&dirs, "r2", layout2.clone(), &mut session(&f2), &super::ops::Request::Add { entries: vec![eml.clone()] }, &mut NoProgress).unwrap();
    super::ops::apply_at(&dirs, "r2", &spec(), layout2.clone(), &mut session(&f2), &p2a.id, &mut NoProgress).unwrap();
    assert!(f2.read("kiln/eml/mods/stacks/mod.json").is_some() && f2.read("mods/stacks/mod.json").is_none());

    let p2b = super::ops::plan_at(&dirs, "r2", layout2.clone(), &mut session(&f2), &super::ops::Request::Add { entries: vec![sf] }, &mut NoProgress).unwrap();
    assert!(p2b.notes.iter().any(|n| n.contains("stacks") && n.contains("moved from")), "plan notes must explain EML move: {:?}", p2b.notes);
    let applied = super::ops::apply_at(&dirs, "r2", &spec(), layout2.clone(), &mut session(&f2), &p2b.id, &mut NoProgress).unwrap();
    assert!(f2.read("kiln/eml/mods/stacks/mod.json").is_none(), "old kiln/eml/mods copy removed on host");
    assert!(f2.read("mods/stacks/mod.json").is_some(), "moved to mods/ on host");
    let ext2: serde_json::Value = serde_json::from_slice(&f2.read("mods/stacks/extended.mod.json").expect("extended.mod.json")).unwrap();
    assert_eq!((ext2["launcher"].as_str(), ext2["enabled"].as_bool()), (Some("EML"), Some(true)));
    assert!(applied.status.mods.iter().any(|m| m.id == "stacks" && m.source.as_ref() == Some(&eml)), "{:?}", applied.status.mods);

    // Restoring that backup puts kiln/eml/mods/stacks back and removes mods/stacks without re-moving it.
    let backup = applied.backup.expect("backup made");
    let p_undo = super::ops::plan_at(&dirs, "r2", layout2.clone(), &mut session(&f2), &super::ops::Request::Restore { backup }, &mut NoProgress).unwrap();
    super::ops::apply_at(&dirs, "r2", &spec(), layout2.clone(), &mut session(&f2), &p_undo.id, &mut NoProgress).unwrap();
    assert!(f2.read("kiln/eml/mods/stacks/mod.json").is_some(), "backup restored kiln/eml/mods/stacks");
    assert!(f2.read("mods/stacks/mod.json").is_none(), "backup removed mods/stacks");

    // 3. Custom ShroudForge mods folder outside mods/ must not break rented server plans for other mods
    let kiln_src = t.path().join("src/kiln-ok");
    write(&kiln_src, "kiln.mod.json", br#"{"id":"kiln-ok","name":"Kiln Ok","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Ok.dll"}"#);
    write(&kiln_src, "Ok.dll", b"dll");
    let kiln_mod = crate::library::import(&dirs, &[kiln_src], &mut NoProgress).unwrap().imported.pop().unwrap();
    let f3 = Fake::new();
    f3.file("kiln/.install.json", receipt);
    f3.file("shroudforge/state.json", br#"{"assets":{"status":"applied"}}"#);
    f3.file("shroudforge/config/modloader-config.json", br#"{"paths":{"mods":"custom_sf_mods"}}"#);
    f3.file("kiln/eml/mods/stacks/mod.json", br#"{"id":"stacks","name":"Stacks","version":"1.0.0"}"#);
    let layout3 = Layout::new(t.path().join("srv3"));
    let p3 = super::ops::plan_at(&dirs, "r3", layout3, &mut session(&f3), &super::ops::Request::Add { entries: vec![kiln_mod] }, &mut NoProgress).unwrap();
    assert!(p3.notes.iter().any(|n| n.contains("custom_sf_mods") && n.contains("outside mods/")), "{:?}", p3.notes);
}

/// A mod on the server whose Library copy is gone (an update or the player took it away) can't be compared, and that is
/// all: every change of the server still goes through (0.2.0-dev.33.30 refused them all with "reading <the entry>").
#[test]
fn a_mod_whose_library_copy_is_gone_stops_no_change_of_the_server() {
    // the EML mod where Kiln's own EML has it, and where a hosted ShroudForge reads it
    without_library_copies(false, "kiln/eml/mods/stacks");
    without_library_copies(true, "mods/stacks");
}

fn without_library_copies(shroudforge: bool, stacks_at: &str) {
    let t = temp("rented-gone");
    let dirs = crate::paths::DataDirs::at(t.path().join("data"));
    let import = |src: &str, version: &str, eml: bool| {
        let d = t.path().join(format!("src/{version}/{src}"));
        if eml {
            write(&d, "mod.json", format!(r#"{{"id":"{src}","name":"{src}","version":"{version}"}}"#).as_bytes());
            write(&d, "src/mod.lua", format!("return {{}} -- {version}").as_bytes());
        } else {
            write(&d, "kiln.mod.json", format!(r#"{{"id":"{src}","version":"{version}","apiVersion":"0.2","entryAssembly":"M.dll"}}"#).as_bytes());
            write(&d, "M.dll", version.as_bytes());
        }
        (crate::library::import(&dirs, std::slice::from_ref(&d), &mut NoProgress).unwrap().imported.pop().unwrap(), d)
    };
    let f = Fake::new();
    f.file("kiln/.install.json", br#"{"format":1,"installId":"r1","installed":"2026-12-23T00:00:00Z","runtime":{"version":"0.2.0-dev.33.30","components":["core","shroudforge"]},"side":"server","files":[
        {"path":"kiln/plugins/kiln-shroudforge.dll","sha256":"00","size":1},
        {"path":"kiln/plugins/shroudforge/shroudforge-runtime.dll","sha256":"00","size":1}
    ]}"#);
    if shroudforge {
        f.file("shroudforge/state.json", br#"{"assets":{"status":"applied"}}"#);
    }
    let layout = Layout::new(t.path().join("srv"));
    let go = |req: super::ops::Request| {
        let p = super::ops::plan_at(&dirs, "r1", layout.clone(), &mut session(&f), &req, &mut NoProgress).unwrap_or_else(|e| panic!("{req:?}: {}", e.message));
        super::ops::apply_at(&dirs, "r1", &spec(), layout.clone(), &mut session(&f), &p.id, &mut NoProgress).unwrap().status
    };
    let (stacks, _) = import("stacks", "1.11.0", true);
    let (owl, _) = import("owl", "1.0.0", false);
    go(super::ops::Request::Add { entries: vec![stacks.clone(), owl.clone()] });
    assert!(f.read(&format!("{stacks_at}/mod.json")).is_some() && f.read("kiln/mods/owl/M.dll").is_some());
    for r in [&stacks, &owl] {
        crate::library::remove(&dirs, r, true).unwrap();
        assert!(!crate::library::path_of(&dirs, r).unwrap().exists());
    }
    // the newer version dropped on the page: named as an update
    let (newer, folder) = import("stacks", "1.12.0", true);
    let d = super::ops::plan_drop_at(&dirs, "r1", layout.clone(), &mut session(&f), &[folder], &mut NoProgress).unwrap();
    assert_eq!(d.items.iter().map(|i| i.action).collect::<Vec<_>>(), [crate::server::add::AddAction::Update]);
    // another mod goes in; the ones without a Library copy go off and on; the update goes in too
    let (other, _) = import("other", "1.0.0", false);
    go(super::ops::Request::Add { entries: vec![other] });
    for folder in ["owl", "stacks"] {
        for enabled in [false, true] {
            let s = go(super::ops::Request::Enable { folder: folder.into(), enabled, options: Default::default() });
            assert!(s.mods.iter().any(|m| m.folder == folder && m.enabled == enabled), "{folder} {enabled}: {:?}", s.mods);
        }
    }
    assert!(f.read(&format!("{stacks_at}/mod.json")).is_some());
    let s = go(super::ops::Request::Add { entries: vec![newer.clone()] });
    assert!(s.mods.iter().any(|m| m.id == "stacks" && m.source.as_ref() == Some(&newer)), "{:?}", s.mods);
    assert_eq!(f.read(&format!("{stacks_at}/src/mod.lua")).as_deref(), Some(&b"return {} -- 1.12.0"[..]));
    // and away, the update's Library copy gone as well
    crate::library::remove(&dirs, &newer, true).unwrap();
    for folder in ["owl", "stacks"] {
        go(super::ops::Request::Remove { folder: folder.into() });
    }
    assert!(f.read("kiln/mods/owl/M.dll").is_none() && f.read("kiln/mods/other/M.dll").is_some());
    assert!(!f.tree().iter().any(|p| p.contains("stacks/")), "{:?}", f.tree());
}

/// A boot-phase mod going to a server whose Kiln only reads a boot snapshot is warned about, once, and the plan stands.
#[test]
fn a_boot_mod_for_a_server_whose_kiln_needs_a_snapshot_is_warned_about() {
    let t = temp("rented-boot-old");
    let dirs = crate::paths::DataDirs::at(t.path().join("data"));
    let import = |id: &str, extra: &str| {
        let d = t.path().join("src").join(id);
        write(&d, "kiln.mod.json", format!(r#"{{"id":"{id}","name":"Name of {id}","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll"{extra}}}"#).as_bytes());
        write(&d, "M.dll", id.as_bytes());
        crate::library::import(&dirs, std::slice::from_ref(&d), &mut NoProgress).unwrap().imported.pop().unwrap()
    };
    let early = import("early", r#","boot":true"#);
    let plain = import("plain", "");
    let host = |kiln: &str| {
        let f = Fake::new();
        let receipt = format!(r#"{{"format":1,"installId":"r1","installed":"2026-12-23T00:00:00Z","runtime":{{"version":"{kiln}","components":["core"]}},"side":"server","files":[]}}"#);
        f.file("kiln/.install.json", receipt.as_bytes());
        f
    };
    let plan = |f: &Fake, n: &str, entries: Vec<crate::library::LibraryRef>| {
        super::ops::plan_at(&dirs, n, Layout::new(t.path().join(n)), &mut session(f), &super::ops::Request::Add { entries }, &mut NoProgress).unwrap()
    };
    let old = host("0.2.0-dev.33.33");
    let w = plan(&old, "a", vec![early.clone(), plain.clone()]).boot_old_kiln.expect("warned");
    assert_eq!((w.mods, w.kiln.as_str(), w.needs.as_str()),
        (vec!["Name of early".to_string()], "0.2.0-dev.33.33", super::plan::OWN_FILES_SINCE));
    // no boot mod in the change, a Kiln that reads the game's files, a snapshot on the server: nothing to warn about
    assert_eq!(plan(&old, "b", vec![plain]).boot_old_kiln, None);
    assert_eq!(plan(&host("0.2.0-dev.33.34"), "c", vec![early.clone()]).boot_old_kiln, None);
    let made = host("0.2.0-dev.33.33");
    made.file("kiln/data/boot-gamedata/0123456789abcdef0123456789abcdef/items.index.json", b"{}");
    assert_eq!(plan(&made, "d", vec![early]).boot_old_kiln, None);
}
