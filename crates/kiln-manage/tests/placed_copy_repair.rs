//! A copy of Kiln's in the game that lost files, or whose files the player changed (KR-8NA2, 12-20: a
//! THIRD-PARTY-NOTICES.txt missing from Travel Portals' folder held every later profile change, "managed copy changed;
//! refusing to replace or remove player files"). A missing file goes back; a changed one is kept aside before Kiln
//! updates or removes the folder; neither holds the profile back.
#![cfg(all(unix, feature = "zip"))]

use kiln_manage::engine_mods::{self, PlaceReport};
use kiln_manage::library::{self, LibraryRef};
use kiln_manage::paths::DataDirs;
use kiln_manage::profile::{self, Profile, ProfileMod};
use kiln_manage::shroudforge;
use kiln_manage::task::NoProgress;
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-placed-repair-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}
fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

/// A ShroudForge package shaped like Travel Portals: code, assets and a notices file beside its manifests.
fn portals(dir: &Path, version: &str) {
    put(dir, "mod.json", format!(r#"{{"id":"portals","name":"Portals","version":"{version}"}}"#).as_bytes());
    put(dir, "extended.mod.json", br#"{"schemaVersion":1,"launcher":"SF","enabled":true,"targets":["client"]}"#);
    put(dir, "src/mod.lua", format!("-- {version}\nreturn {{}}").as_bytes());
    put(dir, "assets/marker.rgba", b"pixels");
    put(dir, "THIRD-PARTY-NOTICES.txt", b"notices");
}

struct Set {
    t: Tmp,
    dirs: DataDirs,
    p: Profile,
    game: PathBuf,
}

impl Set {
    fn new(tag: &str) -> Self {
        let t = tmp(tag);
        let dirs = DataDirs::at(t.0.join("data"));
        let game = t.0.join("game");
        std::fs::create_dir_all(&game).unwrap();
        let p = profile::create(&dirs, tag, None).unwrap();
        Set { t, dirs, p, game }
    }
    fn import(&self, name: &str, fill: impl FnOnce(&Path)) -> LibraryRef {
        let dir = self.t.0.join("src").join(name);
        let _ = std::fs::remove_dir_all(&dir);
        fill(&dir);
        let r = library::import(&self.dirs, &[dir], &mut NoProgress).unwrap();
        r.imported.first().or(r.existing.first()).cloned().unwrap_or_else(|| panic!("{r:?}"))
    }
    fn place(&self) -> PlaceReport {
        engine_mods::place(&self.dirs, &self.p, &self.game).unwrap()
    }
    fn sf(&mut self, r: &LibraryRef, on: bool) {
        self.p.mods.shroudforge = vec![ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: on }];
    }
    fn set(&mut self, r: &LibraryRef) {
        self.p.mods.set = vec![ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true }];
    }
    fn kept(&self, rel: &str) -> PathBuf {
        self.game.join("kiln/kept-mod-files").join(rel)
    }
}

fn on(copy: &Path) -> bool {
    kiln_manage::shroudforge::read_mod(copy).unwrap().enabled
}

fn said(rep: &PlaceReport) -> String {
    rep.kept_files.iter().chain(&rep.warnings).cloned().collect::<Vec<_>>().join(" | ")
}

#[test]
fn a_missing_file_comes_back_and_the_mod_follows_the_profile_again() {
    let mut s = Set::new("missing");
    let v1 = s.import("portals", |d| portals(d, "1.0.0"));
    s.sf(&v1, true);
    s.place();
    let copy = s.game.join("mods/portals");
    // as in KR-8NA2: the notices file is gone, and the whole assets folder with it
    std::fs::remove_file(copy.join("THIRD-PARTY-NOTICES.txt")).unwrap();
    std::fs::remove_dir_all(copy.join("assets")).unwrap();
    s.sf(&v1, false);
    let rep = s.place();
    assert!(rep.retained.is_empty(), "{rep:?}");
    assert_eq!(rep.switched, ["shroudforge:portals"], "{rep:?}");
    assert!(!on(&copy));
    assert_eq!(std::fs::read(copy.join("THIRD-PARTY-NOTICES.txt")).unwrap(), b"notices");
    assert_eq!(std::fs::read(copy.join("assets/marker.rgba")).unwrap(), b"pixels");
    assert!(said(&rep).contains("THIRD-PARTY-NOTICES.txt"), "{rep:?}");
    // and the next version goes in
    let v2 = s.import("portals", |d| portals(d, "2.0.0"));
    s.sf(&v2, true);
    let rep = s.place();
    assert_eq!(rep.placed, ["shroudforge:portals"], "{rep:?}");
    assert!(rep.retained.is_empty(), "{rep:?}");
    assert_eq!(std::fs::read(copy.join("src/mod.lua")).unwrap(), b"-- 2.0.0\nreturn {}");
}

#[test]
fn a_missing_switch_file_comes_back_and_the_switch_follows_the_profile() {
    let mut s = Set::new("missing-switch");
    let v1 = s.import("portals", |d| portals(d, "1.0.0"));
    s.sf(&v1, true);
    s.place();
    let copy = s.game.join("mods/portals");
    std::fs::remove_file(copy.join("extended.mod.json")).unwrap();
    s.sf(&v1, false);
    let rep = s.place();
    assert!(rep.retained.is_empty(), "{rep:?}");
    assert!(!on(&copy));
}

#[test]
fn a_missing_file_the_library_no_longer_has_never_holds_the_folder() {
    let mut s = Set::new("gone");
    let v1 = s.import("flymode", |d| {
        put(d, "init.lua", b"print('fly')");
        put(d, "NOTICE.txt", b"notice");
    });
    s.set(&v1);
    s.place();
    let copy = s.game.join("shrouded_engine_tweaks/mods/flymode");
    std::fs::remove_file(copy.join("NOTICE.txt")).unwrap();
    std::fs::remove_dir_all(library::path_of(&s.dirs, &v1).unwrap()).unwrap();
    s.p.mods.set.clear();
    let rep = s.place();
    assert_eq!(rep.removed, ["set:flymode"], "{rep:?}");
    assert!(rep.retained.is_empty(), "{rep:?}");
    assert!(rep.warnings.is_empty(), "removing a mod must not warn about putting back its missing file: {rep:?}");
    assert!(!copy.exists());
}

#[test]
fn unplace_with_missing_file_and_missing_library_removes_without_false_restore_note() {
    let mut s = Set::new("unplace-missing");
    let v1 = s.import("flymode", |d| {
        put(d, "init.lua", b"print('fly')");
        put(d, "NOTICE.txt", b"notice");
    });
    s.set(&v1);
    s.place();
    let copy = s.game.join("shrouded_engine_tweaks/mods/flymode");
    std::fs::remove_file(copy.join("NOTICE.txt")).unwrap();
    std::fs::remove_dir_all(library::path_of(&s.dirs, &v1).unwrap()).unwrap();
    let clean = engine_mods::unplace(&s.dirs, &s.game).unwrap();
    assert_eq!(clean.removed, vec![copy.clone()], "{clean:?}");
    assert!(clean.retained.is_empty(), "{clean:?}");
    assert!(clean.kept_files.is_empty(), "unplace must not emit restore warnings for deleted folders: {clean:?}");
    assert!(!copy.exists());
}

#[test]
fn a_marker_alone_gone_is_written_again() {
    let mut s = Set::new("marker");
    let v1 = s.import("portals", |d| portals(d, "1.0.0"));
    s.sf(&v1, true);
    s.place();
    let copy = s.game.join("mods/portals");
    std::fs::remove_file(copy.join(engine_mods::MARKER)).unwrap();
    s.sf(&v1, false);
    let rep = s.place();
    assert!(rep.retained.is_empty(), "{rep:?}");
    assert!(engine_mods::marker(&copy).is_some());
    assert!(!on(&copy));
}

#[test]
fn a_changed_file_is_kept_aside_and_the_update_goes_in() {
    let mut s = Set::new("changed-update");
    let v1 = s.import("portals", |d| portals(d, "1.0.0"));
    s.sf(&v1, true);
    s.place();
    let copy = s.game.join("mods/portals");
    put(&copy, "src/mod.lua", b"-- mine");
    let v2 = s.import("portals", |d| portals(d, "2.0.0"));
    s.sf(&v2, true);
    let rep = s.place();
    assert_eq!(rep.placed, ["shroudforge:portals"], "{rep:?}");
    assert!(rep.retained.is_empty(), "{rep:?}");
    assert_eq!(std::fs::read(copy.join("src/mod.lua")).unwrap(), b"-- 2.0.0\nreturn {}");
    assert_eq!(std::fs::read(s.kept("shroudforge/portals/src/mod.lua.kept-1")).unwrap(), b"-- mine");
    assert!(said(&rep).contains("src/mod.lua"), "the file is named: {rep:?}");
    // a later activation neither keeps it again nor brings it back
    let rep = s.place();
    assert_eq!(rep.kept, ["shroudforge:portals"], "{rep:?}");
    assert!(!s.kept("shroudforge/portals/src/mod.lua.kept-2").exists());
    assert_eq!(std::fs::read(copy.join("src/mod.lua")).unwrap(), b"-- 2.0.0\nreturn {}");
}

#[test]
fn a_changed_file_of_a_mod_that_is_removed_is_kept_aside() {
    let mut s = Set::new("changed-remove");
    let v1 = s.import("flymode", |d| put(d, "init.lua", b"print('fly')"));
    s.set(&v1);
    s.place();
    let copy = s.game.join("shrouded_engine_tweaks/mods/flymode");
    put(&copy, "init.lua", b"print('mine')");
    s.p.mods.set.clear();
    let rep = s.place();
    assert_eq!(rep.removed, ["set:flymode"], "{rep:?}");
    assert!(rep.retained.is_empty(), "{rep:?}");
    assert!(!copy.exists());
    assert_eq!(std::fs::read(s.kept("set/flymode/init.lua.kept-1")).unwrap(), b"print('mine')");
    assert!(said(&rep).contains("init.lua"), "{rep:?}");
    // added again: the mod's own file, not the player's edit
    s.set(&v1);
    s.place();
    assert_eq!(std::fs::read(copy.join("init.lua")).unwrap(), b"print('fly')");
}

#[test]
fn a_changed_copy_of_the_same_version_keeps_the_change() {
    let mut s = Set::new("changed-same");
    let v1 = s.import("flymode", |d| put(d, "init.lua", b"print('fly')"));
    s.set(&v1);
    s.place();
    let copy = s.game.join("shrouded_engine_tweaks/mods/flymode");
    put(&copy, "init.lua", b"print('mine')");
    let rep = s.place();
    assert_eq!(std::fs::read(copy.join("init.lua")).unwrap(), b"print('mine')");
    assert!(rep.retained.iter().any(|r| r.path == copy && r.reason.contains("init.lua")), "the file is named: {rep:?}");
    assert!(!s.kept("set/flymode").exists());
}

#[test]
fn a_changed_greeneye_file_is_kept_aside_and_the_update_goes_in() {
    let mut s = Set::new("changed-greeneye");
    let map = |d: &Path, version: &str| {
        put(d, "mod.json", format!(r#"{{"id":"worstmap","name":"Map","version":"{version}","dll":"map.dll","side":"client"}}"#).as_bytes());
        put(d, "map.dll", &kiln_manage::pe::build_test_dll(&["GreeneyeModStart"], version.as_bytes()));
        put(d, "NOTICE.md", b"notice");
    };
    let v1 = s.import("worstmap", |d| map(d, "1.0.0"));
    s.p.mods.greeneye = vec![ProfileMod { id: v1.id.clone(), version: v1.version.clone(), hash: v1.hash.clone(), enabled: true }];
    s.place();
    let copy = s.game.join("greeneye/worstmap");
    put(&copy, "map.dll", b"a build of the player's");
    std::fs::remove_file(copy.join("NOTICE.md")).unwrap();
    let v2 = s.import("worstmap", |d| map(d, "2.0.0"));
    s.p.mods.greeneye = vec![ProfileMod { id: v2.id.clone(), version: v2.version.clone(), hash: v2.hash.clone(), enabled: true }];
    let rep = s.place();
    assert_eq!(rep.placed, ["greeneye:worstmap"], "{rep:?}");
    assert!(rep.retained.is_empty(), "{rep:?}");
    assert_eq!(std::fs::read(s.kept("greeneye/worstmap/map.dll.kept-1")).unwrap(), b"a build of the player's");
    assert!(said(&rep).contains("map.dll"), "{rep:?}");
    assert_eq!(std::fs::read(copy.join("NOTICE.md")).unwrap(), b"notice");
    // switched off with a changed file: removed, the file kept beside the first one
    put(&copy, "map.dll", b"another build");
    s.p.mods.greeneye[0].enabled = false;
    let rep = s.place();
    assert_eq!(rep.removed, ["greeneye:worstmap"], "{rep:?}");
    assert!(!copy.exists());
    assert_eq!(std::fs::read(s.kept("greeneye/worstmap/map.dll.kept-2")).unwrap(), b"another build");
}

#[test]
fn a_copy_the_player_replaced_by_hand_follows_the_profiles_switch() {
    let mut s = Set::new("replaced");
    let v1 = s.import("p1", |d| portals(d, "1.0.0"));
    s.sf(&v1, true);
    s.place();
    let copy = s.game.join("mods/portals");
    std::fs::remove_dir_all(&copy).unwrap();
    // a newer copy by hand: no Kiln marker and no ShroudForge switch file, so ShroudForge keeps it off
    put(&copy, "mod.json", br#"{"id":"portals","name":"Portals","version":"1.5.0"}"#);
    put(&copy, "src/mod.lua", b"-- by hand\nreturn {}");
    let rep = s.place();
    assert!(shroudforge::read_mod(&copy).unwrap().enabled, "{rep:?}");
    assert_eq!(rep.switched, ["shroudforge:portals"], "{rep:?}");
    assert!(rep.retained.iter().any(|r| r.path == copy && !r.off && r.reason.contains("Kiln switched it on")), "{rep:?}");
    assert_eq!(std::fs::read(copy.join("src/mod.lua")).unwrap(), b"-- by hand\nreturn {}");
    assert!(!copy.join(".kiln-library.json").exists() && !copy.join("THIRD-PARTY-NOTICES.txt").exists(), "nothing of Kiln's goes into it");
    let rep = s.place();
    assert!(rep.switched.is_empty() && rep.retained.iter().any(|r| r.reason.contains("switch there is on")), "{rep:?}");
    // off in the profile: off there too
    s.sf(&v1, false);
    let rep = s.place();
    assert!(!shroudforge::read_mod(&copy).unwrap().enabled, "{rep:?}");
    assert!(rep.retained.iter().any(|r| r.off && r.reason.contains("Kiln switched it off")), "{rep:?}");
}

#[test]
fn a_replaced_copy_kiln_cannot_switch_says_why() {
    let mut s = Set::new("replaced-other");
    let v1 = s.import("p1", |d| portals(d, "1.0.0"));
    s.sf(&v1, true);
    s.place();
    let copy = s.game.join("mods/portals");
    std::fs::remove_dir_all(&copy).unwrap();
    put(&copy, "mod.json", br#"{"id":"elsewhere","name":"Elsewhere","version":"1.0.0"}"#);
    let rep = s.place();
    assert!(!copy.join("extended.mod.json").exists() && rep.switched.is_empty(), "{rep:?}");
    assert!(rep.retained.iter().any(|r| r.reason.contains("another mod (elsewhere)")), "{rep:?}");
    put(&copy, "mod.json", br#"{"id":"portals","version":"two"}"#);
    let rep = s.place();
    assert!(!copy.join("extended.mod.json").exists(), "{rep:?}");
    assert!(rep.retained.iter().any(|r| r.reason.contains("cannot read what is there")), "{rep:?}");
}

#[test]
fn hand_replaced_copy_without_switch_file_stays_untouched_when_off_in_profile() {
    let mut s = Set::new("replaced-off-no-ext");
    let v1 = s.import("p1", |d| portals(d, "1.0.0"));
    s.sf(&v1, false);
    s.place();
    let copy = s.game.join("mods/portals");
    std::fs::remove_dir_all(&copy).unwrap();
    put(&copy, "mod.json", br#"{"id":"portals","name":"Portals","version":"1.5.0"}"#);
    put(&copy, "src/mod.lua", b"-- by hand\nreturn {}");
    let rep = s.place();
    assert!(!copy.join("extended.mod.json").exists(), "must not create extended.mod.json when mod is already off: {rep:?}");
    assert!(rep.switched.is_empty(), "{rep:?}");
    assert!(rep.retained.iter().any(|r| r.off && r.reason.contains("keeps it off")), "{rep:?}");
}
