//! GreenEye support as a runtime part of its own (`greeneye`, default on): kiln-greeneye.dll left `core`, so a player
//! whose antivirus flags it can leave it out. The part list, the move of an install whose `core` brought the DLL, the
//! opt-out kept across updates, a failed install that offers "Install without GreenEye support", and what a profile's
//! Greeneye mods say while the part is off.
#![cfg(feature = "zip")]

use kiln_manage::bundle::{self, CreateOptions};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::install::{self, GREENEYE_DLL, GREENEYE_OFF, GREENEYE_PART, InstallOptions};
use kiln_manage::manifest::{ModKind, RunSide};
use kiln_manage::pe::build_test_dll;
use kiln_manage::task::NoProgress;
use kiln_manage::{Error, ErrorCode, engine_mods, paths::DataDirs, profile};
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-greeneye-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p)
}

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn opts(epoch: i64, git: &str) -> CreateOptions {
    CreateOptions { source_date_epoch: epoch, git: git.into() }
}

/// A stage like tools/package/stage.sh writes. `split`: kiln-greeneye.dll in its own `greeneye` part (since this
/// change); else in `core`, as every bundle before it had it.
fn stage(root: &Path, tag: &str, split: bool) -> PathBuf {
    let s = root.join(format!("stage-{tag}"));
    let greeneye = if split {
        r#", "greeneye": { "sides": ["server", "client"], "default": true, "requires": ["core"], "description": "kiln-greeneye" }"#
    } else {
        ""
    };
    put(&s, "kiln-runtime.json", format!(r#"{{
  "format": 1, "kiln": "0.2.0-dev", "abi": 2, "api": "0.2.0", "dotnet": "10.0.14",
  "components": {{
    "core": {{ "sides": ["server", "client"], "default": true }},
    "sigdb-server": {{ "sides": ["server"], "default": true, "requires": ["core"] }},
    "sigdb-client": {{ "sides": ["client"], "default": true, "requires": ["core"] }},
    "emf": {{ "sides": ["server", "client"], "default": true, "requires": ["core"] }}{greeneye}
  }},
  "builds": {{}},
  "config": ["kiln/kiln.json"]
}}"#).as_bytes());
    let proxy = build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"], format!("KilnProxy/2 0.2.0-dev+{tag}\0").as_bytes());
    put(&s, "core/dinput8.dll", &proxy);
    put(&s, "core/kiln/kiln-core.dll", format!("core {tag}").as_bytes());
    put(&s, "core/kiln/kiln.json", b"{}\n");
    put(&s, "core/kiln/plugins/kiln-flame.dll", b"flame plugin");
    put(&s, &format!("{}/{GREENEYE_DLL}", if split { GREENEYE_PART } else { "core" }), b"greeneye plugin");
    put(&s, "sigdb-client/kiln/sigdb/client.json", b"{\"symbols\":{}}");
    put(&s, "sigdb-server/kiln/sigdb/server.json", b"{\"symbols\":{}}");
    put(&s, "emf/kiln/plugins/kiln-emf.dll", b"emf plugin");
    s
}

fn client(dir: &Path) -> GameInstall {
    GameInstall {
        id: "g-test".into(),
        kind: GameKind::Client,
        path: dir.to_path_buf(),
        exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID,
        library: None,
        platform: Platform::Proton,
        prefix: None,
        build_id: Some("26404966".into()),
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Copy,
        source: "manual".into(),
    }
}

fn game(root: &Path) -> (DataDirs, GameInstall) {
    let g = root.join("Enshrouded");
    put(&g, "enshrouded.exe", b"MZ fake game");
    (DataDirs::at(root.join("data")), client(&g))
}

fn comps(r: &install::InstallReceipt) -> Vec<&str> {
    r.runtime.components.iter().map(String::as_str).collect()
}

fn component_of<'a>(r: &'a install::InstallReceipt, path: &str) -> Option<&'a str> {
    r.files.iter().find(|f| f.path == path).and_then(|f| f.component.as_deref())
}

fn only(part: &[&str]) -> InstallOptions {
    InstallOptions { components: Some(part.iter().map(|s| s.to_string()).collect()), ..Default::default() }
}

/// Runtime's picker with greeneye unticked (and "Install without GreenEye support"): the list and the part left out.
fn picked_without_greeneye(part: &[&str]) -> InstallOptions {
    InstallOptions { without: vec![GREENEYE_PART.into()], ..only(part) }
}

#[test]
fn greeneye_is_a_default_part_of_its_own_on_both_sides() {
    let t = tmp("list");
    let b = bundle::create(&stage(&t.0, "a", true), &t.0.join("out"), &opts(1_793_793_600, "aaaaaaa")).unwrap();
    let m = bundle::verify(&b, &mut NoProgress).unwrap();
    assert!(m.components[GREENEYE_PART].default);
    for (side, sigdb) in [(RunSide::Client, "sigdb-client"), (RunSide::Server, "sigdb-server")] {
        assert_eq!(install::select_components(&m, side, None).unwrap(), ["core", "emf", GREENEYE_PART, sigdb]);
        let plan = install::plan(&m, side, None).unwrap();
        let dll = plan.iter().find(|f| f.path == GREENEYE_DLL).expect("the DLL is in the default plan");
        assert_eq!(dll.component, GREENEYE_PART);
        // listed with its size and hash like every other file
        assert_eq!(dll.size, b"greeneye plugin".len() as u64);
        assert_eq!(dll.sha256.len(), 64);
        // core no longer brings it: an install of core alone has no GreenEye support
        let core_only = install::plan(&m, side, Some(&["core".into()])).unwrap();
        assert!(!core_only.iter().any(|f| f.path == GREENEYE_DLL), "{core_only:?}");
        assert!(core_only.iter().any(|f| f.path == "kiln/plugins/kiln-flame.dll"));
    }
}

#[test]
fn an_install_whose_core_brought_the_dll_keeps_it_as_the_greeneye_part() {
    let t = tmp("migrate");
    let (dirs, inst) = game(&t.0);
    let old = bundle::create(&stage(&t.0, "a", false), &t.0.join("out"), &opts(1_793_793_600, "aaaaaaa")).unwrap();
    let r1 = install::install(&dirs, &inst, &old, &InstallOptions::default(), &mut NoProgress).unwrap();
    assert_eq!(component_of(&r1, GREENEYE_DLL), Some("core"));
    assert!(!install::greeneye_off(&inst.path), "core brought it");
    // the update (no choice, as Play's Update game and the update notice send it)
    let new = bundle::create(&stage(&t.0, "b", true), &t.0.join("out"), &opts(1_793_880_000, "bbbbbbb")).unwrap();
    let new = bundle::import(&dirs, &new).unwrap().file;
    let r2 = install::install(&dirs, &inst, &new, &InstallOptions::default(), &mut NoProgress).unwrap();
    assert_eq!(comps(&r2), ["core", "emf", GREENEYE_PART, "sigdb-client"]);
    assert_eq!(r2.runtime.deselected.as_deref(), Some(&[][..]));
    assert_eq!(component_of(&r2, GREENEYE_DLL), Some(GREENEYE_PART));
    assert_eq!(std::fs::read(inst.path.join(GREENEYE_DLL)).unwrap(), b"greeneye plugin");
    let st = install::status(&dirs, &inst).unwrap();
    assert!(st.modified.is_empty() && st.missing_parts.is_empty(), "{st:?}");
    assert!(!install::greeneye_off(&inst.path));
}

#[test]
fn turned_off_greeneye_stays_off_across_updates_and_core_never_brings_it_back() {
    let t = tmp("off");
    let (dirs, inst) = game(&t.0);
    // an install from before the split: the DLL came with core
    let old = bundle::create(&stage(&t.0, "a", false), &t.0.join("out"), &opts(1_793_793_600, "aaaaaaa")).unwrap();
    let old = bundle::import(&dirs, &old).unwrap().file;
    install::install(&dirs, &inst, &old, &InstallOptions::default(), &mut NoProgress).unwrap();
    // Runtime's picker: everything but greeneye
    let b = bundle::create(&stage(&t.0, "b", true), &t.0.join("out"), &opts(1_793_880_000, "bbbbbbb")).unwrap();
    let b = bundle::import(&dirs, &b).unwrap().file;
    let r = install::install(&dirs, &inst, &b, &picked_without_greeneye(&["core", "emf", "sigdb-client"]), &mut NoProgress).unwrap();
    assert_eq!(r.runtime.deselected.as_deref(), Some(&[GREENEYE_PART.to_string()][..]));
    assert!(!inst.path.join(GREENEYE_DLL).exists(), "turning it off removes the file");
    assert!(inst.path.join("kiln/plugins/kiln-flame.dll").is_file(), "the rest of core stays");
    assert!(install::greeneye_off(&inst.path));
    let st = install::status(&dirs, &inst).unwrap();
    assert!(st.modified.is_empty() && st.missing_files.is_empty() && st.missing_parts.is_empty(), "turned off is not missing: {st:?}");
    // the next update (no choice) keeps it off, and its core does not bring the DLL back
    let c = bundle::create(&stage(&t.0, "c", true), &t.0.join("out"), &opts(1_793_966_400, "ccccccc")).unwrap();
    let r2 = install::install(&dirs, &inst, &c, &InstallOptions::default(), &mut NoProgress).unwrap();
    assert_eq!(comps(&r2), ["core", "emf", "sigdb-client"]);
    assert_eq!(r2.runtime.deselected, r.runtime.deselected);
    assert!(!inst.path.join(GREENEYE_DLL).exists());
    assert_eq!(std::fs::read(inst.path.join("kiln/kiln-core.dll")).unwrap(), b"core c", "core itself was updated");
    // a rollback to a bundle from before the split (the DLL in its core) brings it back with core; forward again it goes
    let rb = install::rollback(&dirs, &inst, "0.2.0-dev+20261104.aaaaaaa", &mut NoProgress).unwrap();
    assert_eq!(rb.runtime.deselected.as_deref(), Some(&[GREENEYE_PART.to_string()][..]), "the opt-out survives a rollback");
    let up = install::install(&dirs, &inst, &c, &InstallOptions::default(), &mut NoProgress).unwrap();
    assert!(!comps(&up).contains(&GREENEYE_PART));
    assert!(!inst.path.join(GREENEYE_DLL).exists());
    // turning it on again is an explicit choice: the file is back, nothing is off
    let on = install::install(&dirs, &inst, &c, &only(&["core", "emf", GREENEYE_PART, "sigdb-client"]), &mut NoProgress).unwrap();
    assert_eq!(on.runtime.deselected.as_deref(), Some(&[][..]));
    assert!(inst.path.join(GREENEYE_DLL).is_file());
    assert!(!install::greeneye_off(&inst.path));
}

/// A RuntimeFile list of a split bundle, as an install plans it.
fn split_files(root: &Path) -> Vec<kiln_manage::bundle::RuntimeFile> {
    let b = bundle::create(&stage(root, "f", true), &root.join("out-f"), &opts(1_793_793_600, "fffffff")).unwrap();
    install::plan(&bundle::verify(&b, &mut NoProgress).unwrap(), RunSide::Client, None).unwrap()
}

#[test]
fn a_blocked_greeneye_dll_offers_an_install_without_it_and_that_install_works() {
    let t = tmp("blocked");
    let files = split_files(&t.0);
    let raw = Error::new(ErrorCode::Permission, format!(r"installing D:\G\{GREENEYE_DLL}: Access is denied. (os error 5)"));
    // Windows refused the file (kiln_manage::blocked): the error gains withoutPart, its blocked detail stays
    let e = install::offer_without(kiln_manage::blocked::mark_with(raw.clone(), Some(5), GREENEYE_DLL, true), &files);
    assert_eq!(e.detail.as_ref().unwrap()["withoutPart"], GREENEYE_PART);
    assert_eq!(kiln_manage::blocked::of(&e).unwrap().path, GREENEYE_DLL);
    // the staged copy's path counts as its place in the game
    let staged = format!("kiln/.staging-3c989a8dd3a9/new/{GREENEYE_DLL}");
    let e = install::offer_without(kiln_manage::blocked::mark_with(raw.clone(), Some(226), &staged, true), &files);
    assert_eq!(e.detail.as_ref().unwrap()["withoutPart"], GREENEYE_PART);
    // an antivirus that deleted it right after the write: the read-back names only that file
    let gone = Error::new(ErrorCode::HashMismatch, "the install was undone").with_detail(serde_json::json!({ "files": [GREENEYE_DLL] }));
    assert_eq!(install::offer_without(gone, &files).detail.unwrap()["withoutPart"], GREENEYE_PART);
    // anything else gets no offer: another blocked file, the read-back naming more than GreenEye, no detail at all
    let flame = install::offer_without(kiln_manage::blocked::mark_with(raw.clone(), Some(5), "kiln/plugins/kiln-flame.dll", true), &files);
    assert!(flame.detail.unwrap().get("withoutPart").is_none());
    let both = Error::new(ErrorCode::HashMismatch, "undone").with_detail(serde_json::json!({ "files": [GREENEYE_DLL, "dinput8.dll"] }));
    assert!(install::offer_without(both, &files).detail.unwrap().get("withoutPart").is_none());
    assert_eq!(install::offer_without(raw.clone(), &files), raw);
    assert_eq!(install::without_part(&[GREENEYE_DLL.to_string()], &files), Some(GREENEYE_PART));
    assert_eq!(install::without_part(&[], &files), None);

    // the offer's action (the launcher's partsWithout): the parts the update would install, less greeneye, as a choice
    let (dirs, inst) = game(&t.0);
    let b = bundle::create(&stage(&t.0, "g", true), &t.0.join("out-g"), &opts(1_793_880_000, "abcdef1")).unwrap();
    let m = bundle::verify(&b, &mut NoProgress).unwrap();
    let want: Vec<String> = install::resolve_components(&m, RunSide::Client, None, None).unwrap().components
        .into_iter().filter(|c| c != GREENEYE_PART).collect();
    let r = install::install(&dirs, &inst, &b, &InstallOptions { components: Some(want), without: vec![GREENEYE_PART.into()], ..Default::default() }, &mut NoProgress).unwrap();
    assert_eq!(comps(&r), ["core", "emf", "sigdb-client"]);
    assert_eq!(r.runtime.deselected.as_deref(), Some(&[GREENEYE_PART.to_string()][..]));
    assert!(!inst.path.join(GREENEYE_DLL).exists() && inst.path.join("dinput8.dll").is_file());
}

#[test]
fn greeneye_mods_say_the_part_is_off_and_nothing_else_does() {
    let t = tmp("status");
    let (dirs, inst) = game(&t.0);
    let b = bundle::create(&stage(&t.0, "s", true), &t.0.join("out"), &opts(1_793_880_000, "5555555")).unwrap();
    let row = |g: &Path| engine_mods::status(g).into_iter().find(|s| s.kind == ModKind::Greeneye).expect("a greeneye row");
    // no Kiln in the folder: nothing to say
    assert!(!install::greeneye_off(&inst.path));
    install::install(&dirs, &inst, &b, &InstallOptions::default(), &mut NoProgress).unwrap();
    assert_eq!(row(&inst.path).prerequisite, None, "installed: no prerequisite note");
    // a profile with one Greeneye mod on, one off
    let mut p = profile::create(&dirs, "GE", None).unwrap();
    let m = |id: &str, enabled| profile::ProfileMod { id: id.into(), version: "1.0.0".into(), hash: "0".repeat(64), enabled };
    p.mods.greeneye = vec![m("zoom-out", true), m("old-hud", false)];
    let preview = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&inst.path)).unwrap();
    assert!(!preview.warnings.iter().any(|w| w.contains(GREENEYE_OFF)), "{:?}", preview.warnings);

    // turned off in Runtime
    install::install(&dirs, &inst, &b, &picked_without_greeneye(&["core", "emf", "sigdb-client"]), &mut NoProgress).unwrap();
    assert!(install::greeneye_off(&inst.path));
    let r = row(&inst.path);
    let pre = r.prerequisite.expect("the greeneye row says the part is off");
    assert!(!pre.available);
    assert!(pre.text.starts_with(GREENEYE_OFF), "{}", pre.text);
    // the other engines' rows say nothing about it
    for s in engine_mods::status(&inst.path).into_iter().filter(|s| s.kind != ModKind::Greeneye && s.kind != ModKind::Xhl) {
        assert_eq!(s.prerequisite, None, "{:?}", s.kind);
    }
    let preview = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&inst.path)).unwrap();
    let w: Vec<&String> = preview.warnings.iter().filter(|w| w.contains(GREENEYE_OFF)).collect();
    assert_eq!(w, [&profile::greeneye_off_warning(1)]);
    assert!(w[0].contains("1 Greeneye mod in this profile will not run"), "{}", w[0]);
    // without Greeneye mods switched on, the preview says nothing
    p.mods.greeneye[0].enabled = false;
    let preview = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&inst.path)).unwrap();
    assert!(!preview.warnings.iter().any(|w| w.contains(GREENEYE_OFF)));

    // a DLL an antivirus took while the part is on is a missing file (Repair), not "turned off"
    install::install(&dirs, &inst, &b, &InstallOptions { components: Some(vec!["core".into(), "emf".into(), GREENEYE_PART.into(), "sigdb-client".into()]), ..Default::default() }, &mut NoProgress).unwrap();
    std::fs::remove_file(inst.path.join(GREENEYE_DLL)).unwrap();
    assert!(!install::greeneye_off(&inst.path));
    let missing = row(&inst.path).prerequisite.expect("selected but missing must be visible on the mod");
    assert!(!missing.available && missing.text.contains("Repair") && !missing.text.contains(GREENEYE_OFF));
    p.mods.greeneye[0].enabled = true;
    let preview = profile::resolve_preview_in(&dirs, &p, RunSide::Client, Some(&inst.path)).unwrap();
    assert!(preview.warnings.iter().any(|w| w.contains("zoom-out") && w.contains("Repair") && !w.contains("old-hud")));
    assert_eq!(install::status(&dirs, &inst).unwrap().missing_files, [GREENEYE_DLL]);
}

/// A component list from before GreenEye support was a part of its own (a kilnctl script, tools/package/parity.sh):
/// `core` brought the DLL then, so the list never chose to drop it. Only `without` (the launcher's picker, its offer,
/// `kilnctl --without`) or an earlier opt-out turns it off.
#[test]
fn an_old_component_list_that_names_core_keeps_greeneye() {
    let t = tmp("oldlist");
    let (dirs, inst) = game(&t.0);
    let old = bundle::create(&stage(&t.0, "a", false), &t.0.join("out"), &opts(1_793_793_600, "aaaaaaa")).unwrap();
    // the script's list, as written for the old bundle
    let script = only(&["core", "emf", "sigdb-client"]);
    let r1 = install::install(&dirs, &inst, &old, &script, &mut NoProgress).unwrap();
    assert_eq!(component_of(&r1, GREENEYE_DLL), Some("core"));
    // the same list on the split bundle: GreenEye support stays, now as its own part, and nothing counts as off
    let new = bundle::create(&stage(&t.0, "b", true), &t.0.join("out"), &opts(1_793_880_000, "bbbbbbb")).unwrap();
    let r2 = install::install(&dirs, &inst, &new, &script, &mut NoProgress).unwrap();
    assert_eq!(comps(&r2), ["core", "emf", GREENEYE_PART, "sigdb-client"]);
    assert_eq!(r2.runtime.deselected.as_deref(), Some(&[][..]));
    assert_eq!(component_of(&r2, GREENEYE_DLL), Some(GREENEYE_PART));
    assert!(inst.path.join(GREENEYE_DLL).is_file());
    // a fresh folder with that list: the same
    let t2 = tmp("oldlist-fresh");
    let (dirs2, inst2) = game(&t2.0);
    let fresh = install::install(&dirs2, &inst2, &new, &script, &mut NoProgress).unwrap();
    assert!(comps(&fresh).contains(&GREENEYE_PART) && inst2.path.join(GREENEYE_DLL).is_file());
    // a list without core says nothing about it either way (select_components adds core; GreenEye support with it)
    let m = bundle::verify(&new, &mut NoProgress).unwrap();
    let c = install::resolve_components(&m, RunSide::Client, None, Some(&["emf".into()])).unwrap();
    assert_eq!(c.components, ["core", "emf", GREENEYE_PART]);

    // turned off on purpose (the launcher's picker): off, and the old list run again later keeps it off
    let off = install::install(&dirs, &inst, &new, &picked_without_greeneye(&["core", "emf", "sigdb-client"]), &mut NoProgress).unwrap();
    assert_eq!(off.runtime.deselected.as_deref(), Some(&[GREENEYE_PART.to_string()][..]));
    let again = install::install(&dirs, &inst, &new, &script, &mut NoProgress).unwrap();
    assert!(!comps(&again).contains(&GREENEYE_PART), "an earlier opt-out stands");
    assert_eq!(again.runtime.deselected, off.runtime.deselected);
    assert!(!inst.path.join(GREENEYE_DLL).exists());
    // a list that names it turns it on again
    let on = install::install(&dirs, &inst, &new, &only(&["core", "emf", GREENEYE_PART, "sigdb-client"]), &mut NoProgress).unwrap();
    assert!(comps(&on).contains(&GREENEYE_PART) && on.runtime.deselected.as_deref() == Some(&[][..]));
}

/// `kilnctl --without greeneye` with no list: the update's own choice less GreenEye support, recorded as off.
#[test]
fn without_and_no_list_leaves_greeneye_out_of_the_automatic_choice() {
    let t = tmp("without");
    let (dirs, inst) = game(&t.0);
    let old = bundle::create(&stage(&t.0, "a", false), &t.0.join("out"), &opts(1_793_793_600, "aaaaaaa")).unwrap();
    install::install(&dirs, &inst, &old, &InstallOptions::default(), &mut NoProgress).unwrap();
    let new = bundle::create(&stage(&t.0, "b", true), &t.0.join("out"), &opts(1_793_880_000, "bbbbbbb")).unwrap();
    let w = InstallOptions { without: vec![GREENEYE_PART.into()], ..Default::default() };
    let r = install::install(&dirs, &inst, &new, &w, &mut NoProgress).unwrap();
    assert_eq!(comps(&r), ["core", "emf", "sigdb-client"]);
    assert_eq!(r.runtime.deselected.as_deref(), Some(&[GREENEYE_PART.to_string()][..]));
    assert!(!inst.path.join(GREENEYE_DLL).exists() && install::greeneye_off(&inst.path));
    // a part the bundle lacks, or one for the other side, is refused (nothing installed)
    let m = bundle::verify(&new, &mut NoProgress).unwrap();
    for bad in ["nope", "sigdb-server"] {
        let e = install::resolve_choice(&m, RunSide::Client, None, None, &[bad.into()]).unwrap_err();
        assert_eq!(e.code, ErrorCode::InvalidArgument, "{bad}");
    }
    // `without` on a bundle from before the split (core brings it): refused, not silently ignored
    let mo = bundle::verify(&old, &mut NoProgress).unwrap();
    assert!(install::resolve_choice(&mo, RunSide::Client, None, None, &[GREENEYE_PART.into()]).is_err());
}

/// A player who deletes kiln-greeneye.dll by hand after every update (or whose antivirus did): the update to the split
/// bundle puts it back as the greeneye part (it was never turned off) and Runtime can then leave it out for good; or,
/// with the part left out, the update leaves the folder without it and fails nowhere on the file that is gone.
#[test]
fn a_dll_deleted_by_hand_before_the_update() {
    for leave_out in [false, true] {
        let t = tmp(if leave_out { "deleted-off" } else { "deleted" });
        let (dirs, inst) = game(&t.0);
        let old = bundle::create(&stage(&t.0, "a", false), &t.0.join("out"), &opts(1_793_793_600, "aaaaaaa")).unwrap();
        install::install(&dirs, &inst, &old, &InstallOptions::default(), &mut NoProgress).unwrap();
        std::fs::remove_file(inst.path.join(GREENEYE_DLL)).unwrap();
        assert_eq!(install::status(&dirs, &inst).unwrap().missing_files, [GREENEYE_DLL]);
        assert!(!install::greeneye_off(&inst.path), "core still lists it: a missing file, not turned off");
        let new = bundle::create(&stage(&t.0, "b", true), &t.0.join("out"), &opts(1_793_880_000, "bbbbbbb")).unwrap();
        let o = if leave_out { InstallOptions { without: vec![GREENEYE_PART.into()], ..Default::default() } } else { InstallOptions::default() };
        let r = install::install(&dirs, &inst, &new, &o, &mut NoProgress).unwrap();
        assert_eq!(comps(&r).contains(&GREENEYE_PART), !leave_out);
        assert_eq!(inst.path.join(GREENEYE_DLL).is_file(), !leave_out);
        assert_eq!(install::greeneye_off(&inst.path), leave_out);
        let st = install::status(&dirs, &inst).unwrap();
        assert!(st.modified.is_empty() && st.missing_files.is_empty() && st.missing_parts.is_empty(), "{st:?}");
        assert_eq!(r.files.iter().filter(|f| f.path == GREENEYE_DLL).count(), usize::from(!leave_out), "listed once, by one part");
    }
}

fn pair_files(root: &Path, version: &str) -> [PathBuf; 2] {
    let settings = root.join(format!("controls-{version}"));
    let gameplay = root.join(format!("gameplay-{version}"));
    put(&settings, "kiln.mod.json", format!(r#"{{
        "id":"worst-map-controls","name":"Map","version":"{version}","apiVersion":"0.2","side":"client",
        "settingsFor":{{"engine":"greeneye","id":"unlock-map-markers"}}
    }}"#).as_bytes());
    put(&gameplay, "mod.json", format!(r#"{{
        "id":"unlock-map-markers","name":"Map","version":"{version}","dll":"map.dll","api":2,"side":"client"
    }}"#).as_bytes());
    put(&gameplay, "map.dll", &build_test_dll(&["GreeneyeModStart"], version.as_bytes()));
    [settings, gameplay]
}

#[test]
fn library_pairs_first_add_only_and_keeps_pins_and_switches() {
    use kiln_manage::{library, quick};
    let t = tmp("pair");
    let (dirs, inst) = game(&t.0);
    let p = profile::create(&dirs, "Map", None).unwrap();
    let other = profile::create(&dirs, "Other", None).unwrap();
    let hd = t.0.join("hd");
    put(&hd, "kiln.mod.json", br#"{"id":"worst-map-hd","name":"Map","version":"1.0.0","apiVersion":"0.2","side":"client"}"#);
    let [settings, gameplay] = pair_files(&t.0, "1.0.0");
    let r = library::import(&dirs, &[settings, gameplay, hd], &mut NoProgress).unwrap();
    assert_eq!(r.imported.len(), 3, "{r:?}");
    let add = |id: &str, refs: &[library::LibraryRef]| quick::add_to_profile_with(&dirs, &inst, id, refs, true, &mut NoProgress).unwrap();
    let select = |id: &str| std::slice::from_ref(r.imported.iter().find(|m| m.id == id).unwrap());
    let paired = add(&p.id, select("worst-map-controls"));
    assert_eq!(paired.added.len(), 2, "{paired:?}");
    assert!(profile::get(&dirs, &other.id).unwrap().mods.kiln.is_empty());
    let mut p = profile::get(&dirs, &p.id).unwrap();
    assert_eq!(p.mods.greeneye[0].id, "unlock-map-markers");
    assert_eq!(p.mods.kiln.len(), 1);
    p.mods.kiln[0].enabled = false;
    let p = profile::save(&dirs, &p).unwrap();
    let next = library::import(&dirs, &pair_files(&t.0, "2.0.0"), &mut NoProgress).unwrap();
    add(&p.id, &next.imported);
    let p = profile::get(&dirs, &p.id).unwrap();
    assert!(!p.mods.kiln[0].enabled);
    assert_eq!(p.mods.kiln[0].version, "2.0.0");
    assert_eq!(p.mods.greeneye[0].version, "2.0.0");
    let reverse = add(&other.id, select("unlock-map-markers"));
    assert_eq!(reverse.added.len(), 2);
    let other = profile::get(&dirs, &other.id).unwrap();
    assert_eq!(other.mods.greeneye[0].version, "1.0.0");
    assert_eq!(other.mods.kiln[0].version, "2.0.0");
    let undone = quick::revert(&dirs, &other.id, &reverse.changes).unwrap();
    assert!(undone.mods.kiln.is_empty() && undone.mods.greeneye.is_empty());
}

#[test]
fn greeneye_offer_is_explicit_retriable_and_bound_to_the_installed_bundle() {
    use install::GreeneyeIssue::*;
    let t = tmp("offer");
    let (dirs, inst) = game(&t.0);
    let b = bundle::create(&stage(&t.0, "first", true), &t.0.join("out"), &opts(1_793_880_000, "1234567")).unwrap();
    let b = bundle::import(&dirs, &b).unwrap().file;
    let check = || {
        let st = install::status(&dirs, &inst).unwrap();
        (st.greeneye, st.greeneye_can_apply)
    };
    assert_eq!(check(), (None, false));
    let opt_out = picked_without_greeneye(&["core", "sigdb-client"]);
    let original = install::install(&dirs, &inst, &b, &opt_out, &mut NoProgress).unwrap();
    put(&inst.path, "kiln/kiln.json", b"{\"mySettings\":true}");
    assert_eq!(check(), (Some(Off), true));
    // Dismissal and a second check change nothing.
    assert_eq!(check(), (Some(Off), true));
    assert_eq!(install::read_receipt(&inst.path).unwrap().unwrap(), original);
    let accept = |file: &Path, issue| install::install(&dirs, &inst, file, &InstallOptions { greeneye: Some(issue), ..Default::default() }, &mut NoProgress);
    let other = bundle::create(&stage(&t.0, "second", true), &t.0.join("other"), &opts(1_793_880_000, "1234567")).unwrap();
    assert!(accept(&other, Off).is_err(), "same version but different SHA");
    assert_eq!(check(), (Some(Off), true));
    // An unowned DLL on disk while opted out is genuinely unverified.
    put(&inst.path, GREENEYE_DLL, b"unowned dll");
    assert_eq!(check(), (Some(Unverified), false));
    assert!(accept(&b, Off).is_err());
    std::fs::remove_file(inst.path.join(GREENEYE_DLL)).unwrap();
    let flame = "kiln/plugins/kiln-flame.dll";
    put(&inst.path, flame, b"personal change");
    assert_eq!(check(), (Some(Off), false));
    assert!(accept(&b, Off).is_err());
    assert_eq!(std::fs::read(inst.path.join(flame)).unwrap(), b"personal change");
    put(&inst.path, flame, b"flame plugin");
    let installed = accept(&b, Off).unwrap();
    assert_eq!(comps(&installed), ["core", GREENEYE_PART, "sigdb-client"]);
    assert_eq!(installed.runtime.deselected, Some(vec!["emf".into()]));
    assert_eq!(check(), (None, false));
    assert!(accept(&b, Off).is_err(), "the prompt is stale");
    for _ in 0..2 {
        std::fs::remove_file(inst.path.join(GREENEYE_DLL)).unwrap();
        assert_eq!(check(), (Some(Missing), true));
        assert!(accept(&other, Missing).is_err());
        assert_eq!(check(), (Some(Missing), true));
        assert_eq!(accept(&b, Missing).unwrap().runtime, installed.runtime);
        assert_eq!(std::fs::read(inst.path.join(GREENEYE_DLL)).unwrap(), b"greeneye plugin");
        assert_eq!(check(), (None, false));
    }
    put(&inst.path, GREENEYE_DLL, b"changed  plugin");
    assert_eq!(check(), (Some(Modified), true));
    assert_eq!(accept(&b, Modified).unwrap().runtime, installed.runtime);
    assert_eq!(check(), (None, false));
    assert_eq!(std::fs::read(inst.path.join("kiln/kiln.json")).unwrap(), b"{\"mySettings\":true}");
    let mut stale = installed;
    stale.runtime.sha256 = Some("0".repeat(64));
    put(&inst.path, "kiln/.install.json", &serde_json::to_vec(&stale).unwrap());
    std::fs::remove_file(inst.path.join(GREENEYE_DLL)).unwrap();
    assert_eq!(check(), (Some(Missing), false));
    assert!(accept(&b, Missing).is_err());
    assert!(!inst.path.join(GREENEYE_DLL).exists());
}

#[test]
fn greeneye_direct_add_and_activation_show_missing_gameplay_and_keep_rebinds() {
    use kiln_manage::quick;
    let t = tmp("activation");
    let (dirs, inst) = game(&t.0);
    let b = bundle::create(&stage(&t.0, "active", true), &t.0.join("out"), &opts(1_793_880_000, "7654321")).unwrap();
    let b = bundle::import(&dirs, &b).unwrap().file;
    install::install(&dirs, &inst, &b, &picked_without_greeneye(&["core","sigdb-client"]), &mut NoProgress).unwrap();
    let [controls, gameplay] = pair_files(&t.0, "1.0.0");
    let first = quick::add_with(&dirs, &inst, &[controls], false, &mut NoProgress).unwrap();
    assert!(first.notices.iter().any(|n| n.contains("greeneye:unlock-map-markers")), "{first:?}");
    let id = first.profile_id.unwrap();
    let p = profile::get(&dirs, &id).unwrap();
    assert!(p.mods.greeneye.is_empty());
    let other = profile::create(&dirs, "Independent", None).unwrap();
    profile::activate(&dirs, &other.id, &inst).unwrap();
    let add = quick::add_with(&dirs, &inst, &[gameplay], false, &mut NoProgress).unwrap();
    assert_eq!(add.added.len(), 2, "{add:?}");
    assert!(add.applied);
    assert_eq!(add.activation.unwrap().warnings.iter().filter(|w| w.contains(GREENEYE_OFF)).count(), 1);
    assert!(install::greeneye_off(&inst.path));
    let doctor = || kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &inst, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    }).findings.into_iter().find(|f| f.check == kiln_manage::doctor::Check::KilnFiles);
    let off = doctor().unwrap();
    assert_eq!(off.id, "greeneye-support");
    assert!(off.fix.is_none() && off.text.contains("unlock-map-markers"));
    let repair = |issue| install::install(&dirs, &inst, &b, &InstallOptions { greeneye: Some(issue), ..Default::default() }, &mut NoProgress).unwrap();
    repair(install::GreeneyeIssue::Off);
    assert!(doctor().is_none());
    std::fs::remove_file(inst.path.join(GREENEYE_DLL)).unwrap();
    let missing = doctor().unwrap();
    assert_eq!(missing.id, "kiln-files");
    assert_eq!(missing.args["greeneye"], "unlock-map-markers");
    assert!(missing.text.contains("quarantined"));
    repair(install::GreeneyeIssue::Missing);
    assert!(doctor().is_none());
    let key = "config/worst-map-controls.json";
    let rebind = br#"{"keys":{"map":"F8"},"zoom":1.5}"#;
    put(&dirs.profile(&other.id), key, rebind);
    profile::activate(&dirs, &id, &inst).unwrap();
    profile::activate(&dirs, &other.id, &inst).unwrap();
    let updated = quick::add_with(&dirs, &inst, &pair_files(&t.0, "2.0.0"), false, &mut NoProgress).unwrap();
    assert_eq!(updated.added.len(), 2);
    assert_eq!(std::fs::read(dirs.profile(&other.id).join(key)).unwrap(), rebind);
    let active = profile::read_game_profile(&inst.path).unwrap().unwrap();
    assert_eq!(active.mods.greeneye[0].id, "unlock-map-markers");
    assert_eq!(active.mods.kiln[0].id, "worst-map-controls");
    assert!(profile::get(&dirs, &id).unwrap().mods.greeneye.is_empty());
}

#[test]
fn settings_for_ambiguity_chains_cycles_and_engine_namespaces_do_not_guess() {
    use kiln_manage::library;
    let t = tmp("links");
    let (dirs, _) = game(&t.0);
    let mut packages = Vec::new();
    for (id, to) in [
        ("alpha", "beta"), ("beta", "alpha"),
        ("chain-first", "chain-second"), ("chain-second", "gameplay"), ("gameplay", ""),
        ("left", "shared"), ("right", "shared"), ("shared", ""),
        ("namespaced", "unlock-map-markers"), ("unlock-map-markers", ""),
    ] {
        let dir = t.0.join(id);
        let link = if to.is_empty() { String::new() } else { format!(r#","settingsFor":{{"engine":"kiln","id":"{to}"}}"#) };
        put(&dir, "kiln.mod.json", format!(r#"{{"id":"{id}","version":"1.0.0","apiVersion":"0.2","side":"client"{link}}}"#).as_bytes());
        packages.push(dir);
    }
    packages.extend(pair_files(&t.0, "1.0.0"));
    let r = library::import(&dirs, &packages, &mut NoProgress).unwrap();
    assert_eq!(r.imported.len(), packages.len(), "{r:?}");
    let all = library::list(&dirs, None).unwrap();
    let other = |id: &str| all.iter().find(|e| e.kind == ModKind::Kiln && e.id == id).unwrap().versions[0].companion.as_ref();
    for id in ["alpha", "beta", "chain-first", "chain-second", "gameplay", "shared"] {
        assert!(other(id).is_none(), "{id}");
    }
    assert_eq!(other("left").unwrap().id, "shared");
    assert_eq!(other("namespaced").unwrap().kind, ModKind::Kiln);
    assert_eq!(other("worst-map-controls").unwrap().kind, ModKind::Greeneye);
}

#[test]
fn greeneye_zip_with_two_same_named_packages_adds_each_once_and_preserves_opt_out() {
    use kiln_manage::quick;
    use std::io::Write;
    let t = tmp("drop");
    let (dirs, inst) = game(&t.0);
    let zip = |version: &str| {
        let [controls, gameplay] = pair_files(&t.0, version);
        let path = t.0.join(format!("Map-{version}.zip"));
        let mut w = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
        for (dir, file) in [(&controls, "kiln.mod.json"), (&gameplay, "mod.json"), (&gameplay, "map.dll")] {
            w.start_file(format!("{}/{file}", dir.file_name().unwrap().to_string_lossy()), zip::write::SimpleFileOptions::default()).unwrap();
            w.write_all(&std::fs::read(dir.join(file)).unwrap()).unwrap();
        }
        w.finish().unwrap();
        path
    };
    let b = bundle::create(&stage(&t.0, "zip", true), &t.0.join("out"), &opts(1_793_880_000, "6543210")).unwrap();
    install::install(&dirs, &inst, &b, &InstallOptions::default(), &mut NoProgress).unwrap();
    let r = quick::add_with(&dirs, &inst, &[zip("1.0.0")], false, &mut NoProgress).unwrap();
    assert_eq!(r.added.len(), 2, "{r:?}");
    assert_eq!(r.added.iter().filter(|a| a.kind == ModKind::Greeneye).count(), 1);
    let id = r.profile_id.unwrap();
    let mut p = profile::get(&dirs, &id).unwrap();
    p.mods.greeneye[0].enabled = false;
    profile::save(&dirs, &p).unwrap();
    let updated = quick::add_with(&dirs, &inst, &[zip("2.0.0")], false, &mut NoProgress).unwrap();
    assert!(updated.added.iter().all(|a| a.kind != ModKind::Greeneye));
    let p = profile::get(&dirs, &id).unwrap();
    assert_eq!(p.mods.greeneye[0].version, "2.0.0");
    assert!(!p.mods.greeneye[0].enabled);
    assert!(updated.notices.iter().any(|n| n.contains("turn on greeneye:unlock-map-markers")));
}

#[test]
fn greeneye_narrow_action_keeps_configs_chain_and_emf_ini_untouched() {
    use install::GreeneyeIssue::*;
    let t = tmp("narrow-cfg");
    let (dirs, inst) = game(&t.0);
    let b = bundle::create(&stage(&t.0, "narrow", true), &t.0.join("out"), &opts(1_793_880_000, "2345678")).unwrap();
    let b = bundle::import(&dirs, &b).unwrap().file;
    let mut opt_out = picked_without_greeneye(&["core", "sigdb-client"]);
    opt_out.installer = Some("kiln-launcher 0.2.0-dev beta 3".into());
    install::install(&dirs, &inst, &b, &opt_out, &mut NoProgress).unwrap();

    // User-deleted config, custom chain.ini with an EMF loader entry, and EMF content mod.ini must not change.
    std::fs::remove_file(inst.path.join("kiln/kiln.json")).unwrap();
    let emf = build_test_dll(&["DirectInput8Create", "emf_loader_identity"], b"EMF");
    put(&inst.path, "emf-loader.dll", &emf);
    let chain_bytes = b"[chain]\n..\\emf-loader.dll\n";
    put(&inst.path, "kiln/chain.ini", chain_bytes);
    let shared_chain = b"[emf]\nemf-loader.dll\n";
    put(&inst.path, "dinput8-chain.ini", shared_chain);
    let emf_ini = b"[mod]\nenabled=1\n";
    put(&inst.path, "emf/mods/content/mod.ini", emf_ini);

    let accept = |issue| install::install(&dirs, &inst, &b, &InstallOptions {
        greeneye: Some(issue),
        installer: Some("kiln-launcher 0.2.0-dev".into()),
        ..Default::default()
    }, &mut NoProgress).unwrap();

    let installed = accept(Off);
    assert_eq!(installed.installer.as_deref(), Some("kiln-launcher 0.2.0-dev beta 3"));
    assert!(!inst.path.join("kiln/kiln.json").exists(), "deleted config must not be recreated");
    assert_eq!(std::fs::read(inst.path.join("kiln/chain.ini")).unwrap(), chain_bytes);
    assert_eq!(std::fs::read(inst.path.join("dinput8-chain.ini")).unwrap(), shared_chain);
    assert_eq!(std::fs::read(inst.path.join("emf/mods/content/mod.ini")).unwrap(), emf_ini);

    // Missing and modified repairs keep the exact same boundary and preserve None deselected.
    std::fs::remove_file(inst.path.join(GREENEYE_DLL)).unwrap();
    let repaired = accept(Missing);
    assert_eq!(repaired.runtime, installed.runtime);
    assert_eq!(repaired.installer.as_deref(), Some("kiln-launcher 0.2.0-dev beta 3"));
    assert!(!inst.path.join("kiln/kiln.json").exists());
    assert_eq!(std::fs::read(inst.path.join("kiln/chain.ini")).unwrap(), chain_bytes);
    assert_eq!(std::fs::read(inst.path.join("emf/mods/content/mod.ini")).unwrap(), emf_ini);

    put(&inst.path, GREENEYE_DLL, b"changed  plugin");
    let (_, report) = install::install_report(&dirs, &inst, &b, &InstallOptions {
        greeneye: Some(Modified),
        ..Default::default()
    }, &mut NoProgress).unwrap();
    assert_eq!(report.changed_backed_up, [GREENEYE_DLL]);
    assert_eq!(std::fs::read(inst.path.join(GREENEYE_DLL)).unwrap(), b"greeneye plugin");
    assert!(!inst.path.join("kiln/kiln.json").exists());
    assert_eq!(std::fs::read(inst.path.join("kiln/chain.ini")).unwrap(), chain_bytes);
    assert_eq!(std::fs::read(inst.path.join("emf/mods/content/mod.ini")).unwrap(), emf_ini);
}

#[test]
fn greeneye_diagnosis_stays_accurate_without_bundle_or_with_other_missing_files() {
    use install::GreeneyeIssue::*;
    let t = tmp("diag");
    let (dirs, inst) = game(&t.0);
    // Bundle stays outside <data>/runtime/, as after a direct kilnctl install.
    let b = bundle::create(&stage(&t.0, "nobundle", true), &t.0.join("out"), &opts(1_793_880_000, "3456789")).unwrap();
    install::install(&dirs, &inst, &b, &picked_without_greeneye(&["core", "sigdb-client"]), &mut NoProgress).unwrap();
    let [_, gameplay] = pair_files(&t.0, "1.0.0");
    let imp = kiln_manage::library::import(&dirs, &[gameplay], &mut NoProgress).unwrap();
    let mut p = profile::create(&dirs, "Diag", None).unwrap();
    p.mods.greeneye.push(profile::ProfileMod {
        id: imp.imported[0].id.clone(), version: imp.imported[0].version.clone(), hash: imp.imported[0].hash.clone(), enabled: true,
    });
    let p = profile::save(&dirs, &p).unwrap();
    profile::activate(&dirs, &p.id, &inst).unwrap();

    let st = install::status(&dirs, &inst).unwrap();
    assert_eq!(st.greeneye, Some(Off));
    assert!(!st.greeneye_can_apply);
    let doctor = || kiln_manage::doctor::scan(&kiln_manage::doctor::ScanInput {
        dirs: &dirs, install: &inst, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
    }).findings.into_iter().find(|f| f.check == kiln_manage::doctor::Check::KilnFiles).unwrap();
    let off = doctor();
    assert_eq!(off.id, "greeneye-support");
    assert_eq!(off.args.get("support").map(String::as_str), Some("off"));
    assert!(off.fix.is_none());

    // Selected, then antivirus deletes both kiln-greeneye.dll and kiln-flame.dll.
    let imported = bundle::import(&dirs, &b).unwrap().file;
    install::install(&dirs, &inst, &imported, &InstallOptions { greeneye: Some(Off), ..Default::default() }, &mut NoProgress).unwrap();
    std::fs::remove_file(inst.path.join(GREENEYE_DLL)).unwrap();
    std::fs::remove_file(inst.path.join("kiln/plugins/kiln-flame.dll")).unwrap();
    let st = install::status(&dirs, &inst).unwrap();
    assert_eq!(st.greeneye, Some(Missing));
    assert!(!st.greeneye_can_apply);
    let missing = doctor();
    assert_eq!(missing.id, "kiln-files");
    assert_eq!(missing.args.get("greeneye").map(String::as_str), Some("unlock-map-markers"));
    assert_eq!(missing.args.get("greeneyeMissing").map(String::as_str), Some("true"));
    assert!(missing.text.contains("quarantined"), "{}", missing.text);
}

#[test]
fn single_mod_drop_re_enables_disabled_pair_member_and_kept_only_gameplay_pairs_explicitly() {
    use kiln_manage::{kept, library, quick};
    let t = tmp("single-and-kept");
    let (dirs, inst) = game(&t.0);
    let p = profile::create(&dirs, "Single", None).unwrap();
    let [settings, gameplay] = pair_files(&t.0, "1.0.0");
    let imp = library::import(&dirs, &[settings, gameplay], &mut NoProgress).unwrap();
    let by = |id: &str| imp.imported.iter().find(|r| r.id == id).unwrap().clone();
    let (s1, g1) = (by("worst-map-controls"), by("unlock-map-markers"));
    quick::add_to_profile_with(&dirs, &inst, &p.id, std::slice::from_ref(&s1), true, &mut NoProgress).unwrap();
    let mut prof = profile::get(&dirs, &p.id).unwrap();
    prof.mods.greeneye[0].enabled = false;
    profile::save(&dirs, &prof).unwrap();

    // Explicitly adding only the disabled gameplay mod must switch it back on (not treat it as a paired update).
    let single = quick::add_to_profile_with(&dirs, &inst, &p.id, std::slice::from_ref(&g1), true, &mut NoProgress).unwrap();
    assert_eq!(single.added.len(), 1, "{single:?}");
    assert!(profile::get(&dirs, &p.id).unwrap().mods.greeneye[0].enabled);

    // Server preview must not warn about a client-only settings companion.
    let mut srv = profile::create(&dirs, "Srv", None).unwrap();
    srv.mods.kiln.push(profile::ProfileMod { id: s1.id.clone(), version: s1.version.clone(), hash: s1.hash.clone(), enabled: true });
    let srv = profile::save(&dirs, &srv).unwrap();
    let preview = profile::resolve_preview_in(&dirs, &srv, RunSide::Server, None).unwrap();
    assert!(preview.warnings.iter().all(|w| !w.contains("provides settings only")), "{:?}", preview.warnings);

    // A gameplay mod that has only a kept version is never auto-added, but explicitly picking it still pairs.
    let p2 = profile::create(&dirs, "KeptOnly", None).unwrap();
    let p3 = profile::create(&dirs, "KeptExplicit", None).unwrap();
    let [_, g2_dir] = pair_files(&t.0, "2.0.0");
    let imp2 = library::import(&dirs, &[g2_dir], &mut NoProgress).unwrap();
    let g2 = imp2.imported[0].clone();
    // Replace g1 -> g2 in p so g1 becomes kept, then delete g2 from Library so only kept g1 remains.
    quick::add_to_profile_with(&dirs, &inst, &p.id, std::slice::from_ref(&g2), true, &mut NoProgress).unwrap();
    let mut prof = profile::get(&dirs, &p.id).unwrap();
    prof.mods.greeneye.clear();
    profile::save(&dirs, &prof).unwrap();
    library::remove(&dirs, &g2, false).unwrap();
    assert!(!kept::kept_versions(&dirs, ModKind::Greeneye, &g1.id).is_empty());

    // Auto-add from settings must NOT pick kept g1.
    let from_settings = quick::add_to_profile_with(&dirs, &inst, &p2.id, std::slice::from_ref(&s1), true, &mut NoProgress).unwrap();
    assert_eq!(from_settings.added.len(), 1, "{from_settings:?}");
    assert!(profile::get(&dirs, &p2.id).unwrap().mods.greeneye.is_empty());

    // Explicit add of kept g1 MUST still bring non-kept s1.
    let from_kept = quick::add_to_profile_with(&dirs, &inst, &p3.id, std::slice::from_ref(&g1), true, &mut NoProgress).unwrap();
    assert_eq!(from_kept.added.len(), 2, "{from_kept:?}");
    assert_eq!(profile::get(&dirs, &p3.id).unwrap().mods.kiln[0].id, "worst-map-controls");
}

#[test]
fn companion_opt_outs_block_auto_add_survive_paired_updates_and_clear_on_explicit_enable() {
    use kiln_manage::{companions, library, quick};
    let t = tmp("opt-outs");
    let (dirs, inst) = game(&t.0);
    let imp1 = library::import(&dirs, &pair_files(&t.0, "1.0.0"), &mut NoProgress).unwrap();
    let by = |imp: &library::ImportReport, id: &str| imp.imported.iter().find(|r| r.id == id).unwrap().clone();
    let (s1, g1) = (by(&imp1, "worst-map-controls"), by(&imp1, "unlock-map-markers"));

    // Opted-out companion is never auto-added when adding gameplay alone.
    let mut p = profile::create(&dirs, "OptOut", None).unwrap();
    p.companion_opt_outs.push(companions::key(ModKind::Kiln, "worst-map-controls"));
    let p = profile::save(&dirs, &p).unwrap();
    let added = quick::add_to_profile_with(&dirs, &inst, &p.id, std::slice::from_ref(&g1), true, &mut NoProgress).unwrap();
    assert_eq!(added.added.len(), 1, "{added:?}");
    let p = profile::get(&dirs, &p.id).unwrap();
    assert!(p.mods.kiln.is_empty(), "opted-out companion must not be auto-added");
    assert_eq!(p.mods.greeneye[0].id, "unlock-map-markers");

    // Paired batch update to 2.0.0 respects opt-out and keeps companion off while updating version and preserving config.
    let cfg_rel = "config/worst-map-controls.json";
    let cfg_bytes = br#"{"keys":{"map":"F9"}}"#;
    put(&dirs.profile(&p.id), cfg_rel, cfg_bytes);
    let imp2 = library::import(&dirs, &pair_files(&t.0, "2.0.0"), &mut NoProgress).unwrap();
    let (s2, g2) = (by(&imp2, "worst-map-controls"), by(&imp2, "unlock-map-markers"));
    quick::add_to_profile_with(&dirs, &inst, &p.id, &[g2.clone(), s2.clone()], true, &mut NoProgress).unwrap();
    let p = profile::get(&dirs, &p.id).unwrap();
    assert_eq!(p.mods.greeneye[0].version, "2.0.0");
    assert!(p.mods.greeneye[0].enabled);
    assert_eq!(p.mods.kiln[0].version, "2.0.0");
    assert!(!p.mods.kiln[0].enabled, "opted-out companion stays disabled across paired batch update");
    assert!(companions::is_opted_out(&p.companion_opt_outs, ModKind::Kiln, "worst-map-controls"));
    assert_eq!(std::fs::read(dirs.profile(&p.id).join(cfg_rel)).unwrap(), cfg_bytes);

    // Explicitly adding the companion alone re-enables it and clears the opt-out record.
    quick::add_to_profile_with(&dirs, &inst, &p.id, std::slice::from_ref(&s2), true, &mut NoProgress).unwrap();
    let p = profile::get(&dirs, &p.id).unwrap();
    assert!(p.mods.kiln[0].enabled);
    assert!(p.companion_opt_outs.is_empty(), "explicit companion enable clears opt-out");

    // Also verify standalone companion without gameplay still emits warning.
    let orphan = profile::create(&dirs, "Orphan", None).unwrap();
    let mut orphan = profile::get(&dirs, &orphan.id).unwrap();
    orphan.mods.kiln.push(profile::ProfileMod { id: s1.id.clone(), version: s1.version.clone(), hash: s1.hash.clone(), enabled: true });
    let orphan = profile::save(&dirs, &orphan).unwrap();
    let warns = companions::warnings(&dirs, &orphan.mods);
    assert_eq!(warns.len(), 1, "{warns:?}");
    assert!(warns[0].contains("greeneye:unlock-map-markers"), "{warns:?}");

    // Multiple companions targeting one gameplay mod: paired batch update keeps only the opted-out companion off
    // while enabling the non-opted-out companion, and mixed-case opt-outs normalize cleanly.
    let alt_dir = t.0.join("alt-controls");
    put(&alt_dir, "kiln.mod.json", br#"{"id":"worst-map-alt","name":"Map Alt","version":"2.0.0","side":"client","apiVersion":"0.2","settingsFor":{"engine":"greeneye","id":"unlock-map-markers"}}"#);
    let imp_alt = library::import(&dirs, &[alt_dir], &mut NoProgress).unwrap();
    let alt2 = by(&imp_alt, "worst-map-alt");
    let mut multi = profile::create(&dirs, "Multi", None).unwrap();
    multi.companion_opt_outs.push(" Kiln/Worst-Map-Controls ".into());
    let multi = profile::save(&dirs, &multi).unwrap();
    assert_eq!(multi.companion_opt_outs, ["kiln/worst-map-controls"]);
    quick::add_to_profile_with(&dirs, &inst, &multi.id, &[g2.clone(), s2.clone(), alt2.clone()], true, &mut NoProgress).unwrap();
    let multi = profile::get(&dirs, &multi.id).unwrap();
    assert!(multi.mods.greeneye[0].enabled);
    assert!(!multi.mods.kiln.iter().find(|m| m.id == "worst-map-controls").unwrap().enabled);
    assert!(multi.mods.kiln.iter().find(|m| m.id == "worst-map-alt").unwrap().enabled);
    assert_eq!(multi.companion_opt_outs, ["kiln/worst-map-controls"]);
}

#[test]
fn found_add_inactive_profile_respects_and_clears_companion_opt_outs() {
    use kiln_manage::{companions, found, library};
    let t = tmp("found-opt-outs");
    let (dirs, inst) = game(&t.0);
    // Import the paired settings companion into the Library so first-add pairing would pick it up unless opted out.
    let [settings, _gameplay] = pair_files(&t.0, "1.0.0");
    library::import(&dirs, &[settings], &mut NoProgress).unwrap();

    // Place both gameplay and companion as unmanaged game-folder mods so found::add can add them to an inactive profile.
    put(&inst.path, "greeneye/unlock-map-markers/mod.json",
        br#"{"id":"unlock-map-markers","name":"Map","version":"1.0.0","dll":"map.dll","api":2,"side":"client"}"#);
    put(&inst.path, "greeneye/unlock-map-markers/map.dll", &build_test_dll(&["GreeneyeModStart"], b"1.0.0"));
    put(&inst.path, "kiln/mods/worst-map-controls/kiln.mod.json",
        br#"{"id":"worst-map-controls","name":"Map","version":"1.0.0","apiVersion":"0.2","side":"client","settingsFor":{"engine":"greeneye","id":"unlock-map-markers"}}"#);

    // Non-active profile with companion opted out: adding the found gameplay mod must NOT auto-add the companion.
    let mut inactive = profile::create(&dirs, "InactiveOptOut", None).unwrap();
    inactive.companion_opt_outs.push(companions::key(ModKind::Kiln, "worst-map-controls"));
    let inactive = profile::save(&dirs, &inactive).unwrap();

    let scan = found::scan(&dirs, &inst, &inactive);
    let game_rel = scan.mods.iter().find(|m| m.id.as_deref() == Some("unlock-map-markers")).expect("found gameplay").path.clone();
    found::add(&dirs, &inst, &inactive.id, &game_rel, &mut NoProgress).unwrap();
    let after_game = profile::get(&dirs, &inactive.id).unwrap();
    assert_eq!(after_game.mods.greeneye.len(), 1);
    assert!(after_game.mods.kiln.is_empty(), "found::add on inactive profile must respect companion_opt_outs");
    assert_eq!(after_game.companion_opt_outs, ["kiln/worst-map-controls"]);

    // Explicitly adding the found settings companion to that inactive profile enables it AND clears companion_opt_outs.
    let comp_rel = scan.mods.iter().find(|m| m.id.as_deref() == Some("worst-map-controls")).expect("found companion").path.clone();
    found::add(&dirs, &inst, &inactive.id, &comp_rel, &mut NoProgress).unwrap();
    let after_comp = profile::get(&dirs, &inactive.id).unwrap();
    assert_eq!(after_comp.mods.kiln.len(), 1);
    assert!(after_comp.mods.kiln[0].enabled);
    assert!(after_comp.companion_opt_outs.is_empty(), "explicit found::add of companion must clear companion_opt_outs");
}
