//! The simple flow (kiln_manage::quick): a dropped mod is imported, added to the game's active profile and written
//! into the game's profile.json in one call; a first-time player gets "My mods"; players with profiles keep theirs;
//! modpacks are left to the consent flow; Undo puts the profile back.

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::paths::DataDirs;
use kiln_manage::profile::{self, Dropins, ProfileMod};
use kiln_manage::quick::{self, DEFAULT_PROFILE};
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
    let p = std::env::temp_dir().join(format!("km-quick-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}
fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn kiln_mod(root: &Path, id: &str, version: &str, extra: &str) -> PathBuf {
    let d = root.join(format!("src/{id}-{version}"));
    put(&d, "kiln.mod.json", format!(r#"{{ "id": "{id}", "name": "{id} mod", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both"{extra} }}"#).as_bytes());
    put(&d, "M.dll", format!("{id} {version}").as_bytes());
    d
}

/// A game folder with Kiln in it (kiln/), not running, copy mode (no prefix).
fn game(root: &Path) -> GameInstall {
    let g = root.join("game");
    put(&g, "enshrouded.exe", b"MZ");
    std::fs::create_dir_all(g.join("kiln")).unwrap();
    GameInstall {
        id: "g-quick".into(), kind: GameKind::Client, path: g, exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID,
        library: None, platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None,
        path_mode: PathMode::Copy, source: "manual".into(),
    }
}

fn game_mods(g: &GameInstall) -> Vec<(String, String)> {
    let f = profile::read_game_profile(&g.path).unwrap().expect("profile.json");
    f.mods.kiln.iter().filter(|m| m.enabled).map(|m| (m.id.clone(), m.version.clone().unwrap_or_default())).collect()
}

/// The host keeps menu mods running, resolves server mods against them, then retries failed dependents.
#[test]
fn an_imported_profiles_hosting_preview_keeps_the_hosts_load_phases() {
    use kiln_manage::manifest::RunSide;
    for (tag, mods, menu, world) in [
        ("order", vec![
            ("menu", "both", r#", "loadBefore": ["world"]"#),
            ("world", "server", r#", "loadBefore": ["menu"]"#),
        ], vec!["menu"], vec!["world"]),
        ("dependencies", vec![
            ("a", "server", r#", "dependencies": {"b": "*"}"#),
            ("b", "both", r#", "dependencies": {"c": "*"}"#),
            ("c", "server", ""),
        ], vec![], vec!["c", "b"]),
    ] {
        let t = tmp(&format!("host-phases-{tag}"));
        let dirs = DataDirs::at(t.0.join("data"));
        let g = game(&t.0);
        let paths: Vec<_> = mods.into_iter().map(|(id, side, extra)| {
            let d = kiln_mod(&t.0, id, "1.0.0", "");
            put(&d, "kiln.mod.json", format!(r#"{{"id":"{id}","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll","side":"{side}"{extra}}}"#).as_bytes());
            d
        }).collect();
        quick::add_with(&dirs, &g, &paths, false, &mut NoProgress).unwrap();
        let p = profile::get(&dirs, "my-mods").unwrap();
        let preview = profile::resolve_preview_for(&dirs, &p, RunSide::Client, true).unwrap();
        assert_eq!(preview.kiln.order, menu, "{tag}");
        assert_eq!(preview.with_world, world, "{tag}: preview must follow ModManager.StartHosting, not re-resolve already running mods: {:?}", preview.kiln.rejected);
    }
}

#[test]
fn a_first_time_player_gets_my_mods_with_the_mod_in_the_game() {
    let t = tmp("first");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let m = kiln_mod(&t.0, "night-owl", "1.2.0", "");
    let r = quick::add_with(&dirs, &g, &[m.clone()], false, &mut NoProgress).unwrap();
    assert!(r.created && r.applied, "{r:?}");
    assert_eq!(r.profile_name.as_deref(), Some(DEFAULT_PROFILE));
    assert_eq!(r.profile_id.as_deref(), Some("my-mods"));
    assert_eq!(r.added.len(), 1);
    assert_eq!((r.added[0].id.as_str(), r.added[0].name.as_str()), ("night-owl", "night-owl mod"));
    assert!(r.missing.is_empty() && r.modpacks.is_empty());
    // the game boots it at the next start: profile.json names My mods with the mod, and keeps every drop-in folder
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(f.id, "my-mods");
    assert_eq!(f.dropins, Dropins::All(true), "what loaded before (the drop-in folders) still loads");
    assert_eq!(game_mods(&g), [("night-owl".to_string(), "1.2.0".to_string())]);
    assert_eq!(profile::active(&dirs, &g).unwrap().unwrap().profile_id, "my-mods");
    // the same drop again: already there, nothing written
    let written = f.generation;
    let again = quick::add_with(&dirs, &g, &[m], false, &mut NoProgress).unwrap();
    assert!(again.added.is_empty() && again.changes.is_empty() && !again.created && !again.applied, "{again:?}");
    assert_eq!(again.already.len(), 1);
    assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().generation, written);
    assert_eq!(profile::list(&dirs).unwrap().len(), 1, "one My mods");
}

#[test]
fn a_new_version_replaces_the_old_one_and_undo_puts_it_back() {
    let t = tmp("undo");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let r1 = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "frost", "0.1.0", "")], false, &mut NoProgress).unwrap();
    let r2 = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "frost", "0.2.0", "")], false, &mut NoProgress).unwrap();
    assert_eq!(r2.changes.len(), 1);
    assert_eq!(r2.changes[0].before.as_ref().map(|b| b.version.as_str()), Some("0.1.0"));
    assert_eq!(game_mods(&g), [("frost".to_string(), "0.2.0".to_string())]);
    // Undo the second drop: 0.1.0 is back (the library keeps 0.2.0)
    let p = quick::revert(&dirs, "my-mods", &r2.changes).unwrap();
    assert_eq!(p.mods.kiln.iter().map(|m| m.version.as_str()).collect::<Vec<_>>(), ["0.1.0"]);
    assert_eq!(library::list(&dirs, Some(ModKind::Kiln)).unwrap()[0].versions.len(), 2);
    profile::refresh_active(&dirs, &g).unwrap();
    assert_eq!(game_mods(&g), [("frost".to_string(), "0.1.0".to_string())]);
    // Undo the first: out of the profile
    let p = quick::revert(&dirs, "my-mods", &r1.changes).unwrap();
    assert!(p.mods.kiln.is_empty());
    // an undo after the entry changed again leaves it alone
    let r3 = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "frost", "0.1.0", "")], false, &mut NoProgress).unwrap();
    assert_eq!(r3.added.len(), 1);
    let stale = quick::revert(&dirs, "my-mods", &r2.changes).unwrap();
    assert_eq!(stale.mods.kiln.iter().map(|m| m.version.as_str()).collect::<Vec<_>>(), ["0.1.0"]);
}

#[test]
fn a_drop_with_multiple_versions_is_idempotent_even_with_mixed_imported_and_existing() {
    let t = tmp("multi-version");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let old = kiln_mod(&t.0, "same", "1.0.0", "");
    let new = kiln_mod(&t.0, "same", "2.0.0", "");
    library::import(&dirs, &[old.clone()], &mut NoProgress).unwrap();
    let first = quick::add_with(&dirs, &g, &[old.clone(), new.clone()], false, &mut NoProgress).unwrap();
    assert_eq!(first.added.len(), 1);
    assert_eq!(game_mods(&g), [("same".into(), "2.0.0".into())]);
    let generation = profile::read_game_profile(&g.path).unwrap().unwrap().generation;
    let again = quick::add_with(&dirs, &g, &[new, old], false, &mut NoProgress).unwrap();
    assert!(again.changes.is_empty() && !again.applied);
    assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().generation, generation);
}

#[test]
fn a_switched_off_mod_is_switched_on() {
    let t = tmp("enable");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let m = kiln_mod(&t.0, "lamp", "1.0.0", "");
    let r = quick::add_with(&dirs, &g, &[m.clone()], false, &mut NoProgress).unwrap();
    let mut p = profile::get(&dirs, "my-mods").unwrap();
    p.mods.kiln[0].enabled = false;
    profile::save(&dirs, &p).unwrap();
    let again = quick::add_with(&dirs, &g, &[m], false, &mut NoProgress).unwrap();
    assert_eq!(again.changes.len(), 1);
    assert_eq!(again.changes[0].before.as_ref().map(|b| b.enabled), Some(false));
    assert!(profile::get(&dirs, "my-mods").unwrap().mods.kiln[0].enabled);
    let back = quick::revert(&dirs, "my-mods", &again.changes).unwrap();
    assert!(!back.mods.kiln[0].enabled, "undo switches it off again");
    assert_eq!(r.added[0].id, "lamp");
}

#[test]
fn players_with_profiles_keep_theirs() {
    let t = tmp("existing");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    // a profile, active in the game: the mod goes into it
    let mut ember = profile::create(&dirs, "Ember run", None).unwrap();
    let r0 = library::import(&dirs, &[kiln_mod(&t.0, "base", "1.0.0", "")], &mut NoProgress).unwrap();
    let base: &LibraryRef = &r0.imported[0];
    ember.mods.kiln.push(ProfileMod { id: base.id.clone(), version: base.version.clone(), hash: base.hash.clone(), enabled: true });
    let ember = profile::save(&dirs, &ember).unwrap();
    profile::activate(&dirs, &ember.id, &g).unwrap();
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "extra", "1.0.0", "")], false, &mut NoProgress).unwrap();
    assert!(!r.created && r.applied);
    assert_eq!(r.profile_id.as_deref(), Some("ember-run"));
    assert_eq!(game_mods(&g).iter().map(|m| m.0.as_str()).collect::<Vec<_>>(), ["base", "extra"]);
    assert_eq!(profile::list(&dirs).unwrap().len(), 1, "no My mods for them");
    // no profile active in the game: only the library takes it
    profile::deactivate(&dirs, &g).unwrap();
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "third", "1.0.0", "")], false, &mut NoProgress).unwrap();
    assert_eq!((r.profile_id.as_deref(), r.added.len(), r.import.imported.len()), (None, 0, 1));
    assert!(r.library_only.as_deref().is_some_and(|w| w.contains("only in your Library")), "{r:?}");
    assert!(profile::read_game_profile(&g.path).unwrap().is_none());
    assert!(quick::ensure_default_with(&dirs, &g, false).unwrap().is_none());
    // a profile.json of another data folder is left alone too
    profile::activate(&dirs, &ember.id, &g).unwrap();
    let other = DataDirs::at(t.0.join("other-data"));
    let r = quick::add_with(&other, &g, &[kiln_mod(&t.0, "fourth", "1.0.0", "")], false, &mut NoProgress).unwrap();
    assert!(r.profile_id.is_none() && !r.created);
    assert!(r.library_only.as_deref().is_some_and(|w| w.contains("another Kiln data folder")), "{r:?}");
    assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().id, "ember-run");
}

#[test]
fn while_the_game_runs_the_profile_saves_and_applies_at_the_next_start() {
    let t = tmp("running");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    // a first-time player cannot get My mods activated while the game runs: refused before anything is imported
    let e = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "a", "1.0.0", "")], true, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::GameRunning);
    assert!(library::list(&dirs, None).unwrap().is_empty() && profile::list(&dirs).unwrap().is_empty());
    assert_eq!(quick::ensure_default_with(&dirs, &g, true).unwrap_err().code, ErrorCode::GameRunning);
    // with My mods active: saved now, written by the next Play (refresh_active)
    quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "a", "1.0.0", "")], false, &mut NoProgress).unwrap();
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "b", "1.0.0", "")], true, &mut NoProgress).unwrap();
    assert!(r.running && !r.applied && r.added.len() == 1, "{r:?}");
    assert_eq!(game_mods(&g).len(), 1, "the game folder is not touched while it runs");
    assert!(profile::refresh_active(&dirs, &g).unwrap().is_some());
    assert_eq!(game_mods(&g).len(), 2);
}

#[test]
fn without_kiln_in_the_game_nothing_changes() {
    let t = tmp("nokiln");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    std::fs::remove_dir_all(g.path.join("kiln")).unwrap();
    let e = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "a", "1.0.0", "")], false, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Unsupported);
    assert!(library::list(&dirs, None).unwrap().is_empty());
    assert_eq!(quick::ensure_default_with(&dirs, &g, false).unwrap_err().code, ErrorCode::Unsupported);
    assert!(profile::list(&dirs).unwrap().is_empty());
}

#[test]
fn missing_requirements_are_named() {
    let t = tmp("missing");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let app = kiln_mod(&t.0, "more-hotbars", "2.1.0", r#", "dependencies": { "ui-lib": "^1.0", "kiln": ">=0.2.0", "extra": { "version": "*", "optional": true } }"#);
    let r = quick::add_with(&dirs, &g, &[app], false, &mut NoProgress).unwrap();
    assert_eq!(r.missing.len(), 1, "{:?}", r.missing);
    assert_eq!((r.missing[0].id.as_str(), r.missing[0].range.as_str(), r.missing[0].by.as_str()), ("ui-lib", "^1.0", "more-hotbars"));
    // dropping the requirement too: nothing missing
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "ui-lib", "1.3.0", "")], false, &mut NoProgress).unwrap();
    assert!(r.missing.is_empty());
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "needs-v2", "1.0.0", r#", "dependencies": { "ui-lib": "^2.0" }"#)], false, &mut NoProgress).unwrap();
    assert_eq!(r.missing.iter().map(|m| (m.id.as_str(), m.range.as_str())).collect::<Vec<_>>(), [("ui-lib", "^2.0")]);
}

#[test]
fn failed_initial_activation_cleans_up_its_profile() {
    let t = tmp("activation-error");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    std::fs::create_dir_all(g.path.join("kiln/chain.ini")).unwrap();
    assert!(quick::ensure_default_with(&dirs, &g, false).is_err());
    assert!(profile::list(&dirs).unwrap().is_empty());
    assert!(profile::read_game_profile(&g.path).unwrap().is_none());
}

#[test]
fn nothing_importable_leaves_profiles_alone() {
    let t = tmp("nothing");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    put(&t.0, "readme.txt", b"hi");
    let r = quick::add_with(&dirs, &g, &[t.0.join("readme.txt")], false, &mut NoProgress).unwrap();
    assert_eq!(r.import.skipped.len(), 1);
    assert!(r.profile_id.is_none() && !r.created);
    assert!(profile::list(&dirs).unwrap().is_empty(), "no My mods for nothing");
    assert!(profile::read_game_profile(&g.path).unwrap().is_none());
    // a modpack folder is not imported either: its zip goes through the consent flow
    put(&t.0, "pack/kiln-modpack.json", b"{}");
    let r = quick::add_with(&dirs, &g, &[t.0.join("pack")], false, &mut NoProgress).unwrap();
    assert!(r.import.skipped[0].reason.contains("modpack"), "{r:?}");
    assert!(r.modpacks.is_empty());
}

#[cfg(feature = "zip")]
#[test]
fn modpack_zips_are_left_to_the_consent_flow() {
    use std::io::Write;
    let t = tmp("modpack");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let z = t.0.join("ember-isles-3.zip");
    let mut w = zip::ZipWriter::new(std::fs::File::create(&z).unwrap());
    let o = zip::write::SimpleFileOptions::default();
    for (name, data) in [
        ("kiln-modpack.json", br#"{"format":1,"name":"Ember Isles","version":"3","server":{"id":"srv-1"},"mods":[]}"#.to_vec()),
        ("kiln/a/kiln.mod.json", br#"{"id":"a","version":"1.0.0","apiVersion":"0.2","entryAssembly":"A.dll"}"#.to_vec()),
        ("kiln/a/A.dll", b"a".to_vec()),
    ] {
        w.start_file(name, o).unwrap();
        w.write_all(&data).unwrap();
    }
    w.finish().unwrap();
    assert!(quick::is_modpack(&z));
    let m = kiln_mod(&t.0, "lamp", "1.0.0", "");
    let r = quick::add_with(&dirs, &g, &[z.clone(), m], false, &mut NoProgress).unwrap();
    assert_eq!(r.modpacks, [z.display().to_string()]);
    assert_eq!(r.added.iter().map(|a| a.id.as_str()).collect::<Vec<_>>(), ["lamp"], "the plain mod is added, the pack is not");
    assert!(library::list(&dirs, None).unwrap().iter().all(|e| e.id != "a"));
}

#[test]
fn ensure_default_makes_my_mods_once() {
    let t = tmp("default");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let first = quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap();
    assert!(first.created && first.activation.is_some());
    assert_eq!(first.profile.name, DEFAULT_PROFILE);
    assert!(first.profile.mods.kiln.is_empty());
    assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().id, first.profile.id);
    // a game without kiln/config: the profile starts with only what Kiln writes itself
    assert_eq!(files(&dirs.profile(&first.profile.id).join("config")).keys().collect::<Vec<_>>(), ["native.json"]);
    let second = quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap();
    assert!(!second.created && second.activation.is_none());
    assert_eq!(second.profile.id, first.profile.id);
    assert_eq!(profile::list(&dirs).unwrap().len(), 1);
}

/// Every file below `dir`, by its '/'-separated path.
fn files(dir: &Path) -> std::collections::BTreeMap<String, Vec<u8>> {
    let mut out = std::collections::BTreeMap::new();
    let mut pending = vec![dir.to_path_buf()];
    while let Some(d) = pending.pop() {
        for e in std::fs::read_dir(&d).unwrap() {
            let p = e.unwrap().path();
            if p.is_dir() {
                pending.push(p);
            } else {
                out.insert(p.strip_prefix(dir).unwrap().to_string_lossy().replace('\\', "/"), std::fs::read(&p).unwrap());
            }
        }
    }
    out
}

/// What a player who used Kiln without the launcher has in `kiln/config`; `native.json` is written by hand (a comment,
/// no "format": kiln-core reads it so).
fn players_settings(g: &GameInstall) -> PathBuf {
    let config = g.path.join("kiln/config");
    put(&config, "keybinds.json", br#"{"format":1,"bindings":{"night-owl.lamp":"F7"}}"#);
    put(&config, "night-owl.json", b"{ \"brightness\": 9 }\n");
    put(&config, ".schema/night-owl.json", b"{}");
    put(&config, "emf/beast.ini", b"[beast]\nenabled=0\n");
    put(&config, "native.json", b"// no flying here\n{ \"mods\": { \"flight\": { \"enabled\": false } } }\n");
    config
}

/// Without a profile the game reads `kiln/config`; "My mods" reads its own folder, which holds the same settings, so
/// opening the launcher once changes none of them.
#[test]
fn my_mods_takes_the_settings_the_game_read_without_a_profile() {
    let t = tmp("settings");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let config = players_settings(&g);
    // set read only by hand or by an archive tool
    let mut perms = std::fs::metadata(config.join("night-owl.json")).unwrap().permissions();
    perms.set_readonly(true);
    std::fs::set_permissions(config.join("night-owl.json"), perms).unwrap();
    let before = files(&config);

    let first = quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap();
    assert!(first.created);
    let kept = dirs.profile("my-mods").join("config");
    assert_eq!(files(&kept), before);
    assert!(!std::fs::metadata(kept.join("night-owl.json")).unwrap().permissions().readonly(), "the copy takes a new value");
    // the folder the game's profile.json names from now on
    let read = profile::read_game_profile(&g.path).unwrap().unwrap().config_dir.unwrap();
    assert_eq!(read, "profiles/my-mods/config");
    assert_eq!(files(&g.path.join("kiln").join(&read)), before);
    assert_eq!(files(&config), before, "the originals stay");

    // only the making copies: a later start leaves the profile's settings alone
    put(&config, "keybinds.json", b"{}");
    put(&config, "later.json", b"{}");
    quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap();
    assert_eq!(files(&kept), before);
}

/// Audit round 2, point 22b: transient lock files (such as `.ini.lock`) in `kiln/config` are left out when
/// `take_settings_along` copies settings into a new "My mods" profile; the originals stay in place.
#[test]
fn my_mods_leaves_lock_files_out_of_copied_settings() {
    let t = tmp("settings-locks");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let config = players_settings(&g);
    let expected = files(&config);
    put(&config, "settings.ini.lock", b"");
    put(&config, "emf/beast.ini.lock", b"pid=123");
    put(&config, "mod.LOCK", b"");

    let first = quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap();
    assert!(first.created);
    let kept = dirs.profile("my-mods").join("config");
    let active = g.path.join("kiln/profiles/my-mods/config");
    assert_eq!(files(&kept), expected, "profile config must exclude .lock files");
    assert_eq!(files(&active), expected, "game profile config must exclude .lock files");
    assert!(config.join("settings.ini.lock").is_file() && config.join("emf/beast.ini.lock").is_file(), "originals stay");
}

/// A drop makes "My mods" the same way. A native mod dropped with it has its switch written into `native.json`; the one
/// the player turned off stays off, whatever else kiln-core passes over in the file (a name that is no mod id, a switch
/// that is not true or false, another format).
#[test]
fn a_first_drop_keeps_the_settings_and_the_native_mod_that_is_off() {
    let t = tmp("settings-drop");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let config = players_settings(&g);
    put(&config, "native.json", br#"{ "format": "1", "mods": { "flight": { "enabled": false }, // no flying here
        "Fly Mode": { "enabled": false }, "lamp": false, "glider": { "enabled": "no" } } }"#);
    let before = files(&config);
    let native = t.0.join("src/speed");
    put(&native, "native.json", br#"{ "format": 1, "id": "speed", "version": "1.0.0", "dlls": ["speed.dll"] }"#);
    put(&native, "speed.dll", b"MZ speed");

    let r = quick::add_with(&dirs, &g, &[native], false, &mut NoProgress).unwrap();
    assert!(r.created && r.applied, "{r:?}");
    for dir in [dirs.profile("my-mods").join("config"), g.path.join("kiln/profiles/my-mods/config")] {
        let st = kiln_manage::config::read_native_state(&dir).unwrap();
        assert_eq!((st.mods["flight"].enabled, st.mods["speed"].enabled), (Some(false), Some(true)));
        assert_eq!(std::fs::read(dir.join("keybinds.json")).unwrap(), before["keybinds.json"]);
    }
    assert_eq!(files(&config), before);
}

/// Profiles the player has keep their own settings: nothing from `kiln/config` goes into one.
#[test]
fn a_profile_that_exists_takes_no_settings() {
    let t = tmp("settings-own");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    players_settings(&g);
    profile::create(&dirs, "Ember run", None).unwrap();
    let kept = dirs.profile("ember-run").join("config");
    assert!(quick::ensure_default_with(&dirs, &g, false).unwrap().is_none());
    assert!(files(&kept).is_empty());
    // activated by hand, then resumed after a reinstall of Kiln: still only what Kiln writes itself
    profile::activate(&dirs, "ember-run", &g).unwrap();
    kiln_uninstalled(&g);
    assert!(quick::ensure_default_with(&dirs, &g, false).unwrap().is_some());
    assert_eq!(files(&kept).keys().collect::<Vec<_>>(), ["native.json"]);
    assert_eq!(profile::list(&dirs).unwrap().len(), 1);
}

/// Links in `kiln/config`: the profile gets what the game reads through them, as plain files. A link to nothing is left
/// out, and a link back up (to the settings, or to the folder the copy goes into) ends there.
#[cfg(unix)]
#[test]
fn linked_settings_come_along_as_plain_files() {
    use std::os::unix::fs::symlink;
    let t = tmp("settings-link");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let config = players_settings(&g);
    let mut want = files(&config);
    let elsewhere = t.0.join("elsewhere");
    put(&elsewhere, "hud.json", b"{ \"scale\": 2 }");
    put(&elsewhere, "shared/deep/more.json", b"{}");
    put(&dirs.root, "settings.json", b"{}");
    symlink(elsewhere.join("hud.json"), config.join("hud.json")).unwrap();
    symlink("../../../elsewhere/shared", config.join("shared")).unwrap();
    // the same folder twice is no loop
    symlink(elsewhere.join("shared"), config.join("emf/again")).unwrap();
    symlink(t.0.join("gone"), config.join("gone.json")).unwrap();
    symlink("itself.json", config.join("itself.json")).unwrap();
    symlink(&config, elsewhere.join("shared/back")).unwrap();
    symlink(&dirs.root, config.join("everything")).unwrap();
    let pipe = std::process::Command::new("mkfifo").arg(config.join("pipe")).status().unwrap();
    assert!(pipe.success());

    assert!(quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap().created);
    let kept = dirs.profile("my-mods").join("config");
    let mut got = files(&kept);
    let everything: Vec<String> = got.keys().filter(|k| k.starts_with("everything/")).cloned().collect();
    assert!(everything.contains(&"everything/settings.json".to_string()), "{everything:?}");
    assert!(!everything.iter().any(|k| k.contains("my-mods/config/")), "{everything:?}");
    got.retain(|k, _| !k.starts_with("everything/"));
    want.insert("hud.json".into(), b"{ \"scale\": 2 }".to_vec());
    want.insert("shared/deep/more.json".into(), b"{}".to_vec());
    want.insert("emf/again/deep/more.json".into(), b"{}".to_vec());
    assert_eq!(got, want);
    let mut pending = vec![kept.clone()];
    while let Some(p) = pending.pop() {
        let m = std::fs::symlink_metadata(&p).unwrap();
        assert!(!m.file_type().is_symlink(), "{}", p.display());
        if m.is_dir() { pending.extend(std::fs::read_dir(&p).unwrap().map(|e| e.unwrap().path())); }
    }
    // a change in the profile stays there, and the player's links are as they were
    std::fs::write(kept.join("hud.json"), b"{}").unwrap();
    assert_eq!(std::fs::read(elsewhere.join("hud.json")).unwrap(), b"{ \"scale\": 2 }");
    assert_eq!(std::fs::read_link(config.join("shared")).unwrap(), Path::new("../../../elsewhere/shared"));
}

/// Settings that cannot be copied: no profile, the game keeps reading `kiln/config`, and the next start tries again.
#[cfg(target_os = "linux")]
#[test]
fn settings_that_cannot_be_copied_leave_no_profile() {
    let t = tmp("settings-unreadable");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let config = players_settings(&g);
    // a file whose read fails for root too (nothing is mapped at address 0)
    std::os::unix::fs::symlink("/proc/self/mem", config.join("broken.json")).unwrap();

    let e = quick::ensure_default_with(&dirs, &g, false).unwrap_err();
    assert!(e.message.starts_with("Kiln could not copy your settings into a new profile (copying ") && e.message.contains("broken.json")
        && !e.message.contains("rollback failed"), "{}", e.message);
    assert!(profile::list(&dirs).unwrap().is_empty());
    assert!(!dirs.profile("my-mods").exists());
    assert!(!g.path.join("kiln/profile.json").exists());

    std::fs::remove_file(config.join("broken.json")).unwrap();
    assert!(quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap().created);
    assert_eq!(files(&dirs.profile("my-mods").join("config")), files(&config));
}

/// An activation that fails after the copy takes every copy with it (read-only and linked files too) and nothing else,
/// so the next try starts from what the player has then.
#[cfg(unix)]
#[test]
fn a_failed_activation_removes_the_copied_settings_only() {
    let t = tmp("settings-undo");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let config = players_settings(&g);
    put(&t.0, "elsewhere/shared.json", b"{}");
    std::os::unix::fs::symlink(t.0.join("elsewhere"), config.join("shared")).unwrap();
    let mut perms = std::fs::metadata(config.join("night-owl.json")).unwrap().permissions();
    perms.set_readonly(true);
    std::fs::set_permissions(config.join("night-owl.json"), perms).unwrap();
    let before = files(&config);
    // refused after the settings are in the profile and in the game's copy of it
    let stage = g.path.join("kiln/profile.json.tmp");
    std::fs::create_dir_all(&stage).unwrap();

    let e = quick::ensure_default_with(&dirs, &g, false).unwrap_err();
    assert!(e.message.contains("staging path") && !e.message.contains("rollback failed"), "{}", e.message);
    assert!(!dirs.profile("my-mods").exists());
    assert!(!g.path.join("kiln/profiles/my-mods").exists());
    assert_eq!(files(&config), before);
    assert!(t.0.join("elsewhere/shared.json").is_file());

    // the player removed a mod's settings meanwhile: they do not come back
    std::fs::remove_dir(&stage).unwrap();
    std::fs::remove_file(config.join("emf/beast.ini")).unwrap();
    assert!(quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap().created);
    assert_eq!(files(&dirs.profile("my-mods").join("config")), files(&config));
}

#[test]
fn undo_preserves_a_later_enabled_change() {
    let t = tmp("undo-toggle");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "lamp", "1.0.0", "")], false, &mut NoProgress).unwrap();
    let mut p = profile::get(&dirs, "my-mods").unwrap();
    p.mods.kiln[0].enabled = false;
    let p = profile::save(&dirs, &p).unwrap();
    let after = quick::revert(&dirs, "my-mods", &r.changes).unwrap();
    assert_eq!(after, p, "Undo must not erase a subsequent edit");
}

#[test]
fn corrupt_active_profile_is_an_error_and_is_not_replaced() {
    let t = tmp("corrupt");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    quick::ensure_default_with(&dirs, &g, false).unwrap();
    put(&dirs.profile("my-mods"), "meta.json", b"{broken");
    let before = std::fs::read(g.path.join("kiln/profile.json")).unwrap();
    assert!(quick::ensure_default_with(&dirs, &g, false).is_err());
    assert!(quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "a", "1.0.0", "")], false, &mut NoProgress).is_err());
    assert!(library::list(&dirs, None).unwrap().is_empty());
    assert_eq!(std::fs::read(g.path.join("kiln/profile.json")).unwrap(), before);
}

#[test]
fn concurrent_first_runs_make_one_default() {
    let t = tmp("concurrent");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    std::thread::scope(|s| {
        let a = s.spawn(|| quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap());
        let b = s.spawn(|| quick::ensure_default_with(&dirs, &g, false).unwrap().unwrap());
        assert_eq!(a.join().unwrap().profile.id, b.join().unwrap().profile.id);
    });
    assert_eq!(profile::list(&dirs).unwrap().len(), 1);
}

#[test]
fn special_oversized_deep_and_non_utf8_sources_are_refused_before_import() {
    let t = tmp("unsafe");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let huge = t.0.join("huge.dll");
    std::fs::File::create(&huge).unwrap().set_len(quick::MAX_IMPORT_FILE + 1).unwrap();
    assert_eq!(quick::add_with(&dirs, &g, &[huge], false, &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
    let deep = t.0.join("deep");
    let mut leaf = deep.clone();
    for _ in 0..=quick::MAX_IMPORT_DEPTH { leaf.push("d"); }
    std::fs::create_dir_all(&leaf).unwrap();
    assert!(quick::validate_import_path(&deep).is_err());
    #[cfg(unix)]
    {
        use std::os::unix::{ffi::OsStringExt, fs::symlink};
        let m = kiln_mod(&t.0, "cycle", "1.0.0", "");
        symlink(&m, m.join("loop")).unwrap();
        assert_eq!(quick::add_with(&dirs, &g, &[m], false, &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
        let bad = t.0.join(std::ffi::OsString::from_vec(b"bad-\xff.dll".to_vec()));
        std::fs::write(&bad, b"MZ").unwrap();
        assert_eq!(quick::validate_import_path(&bad).unwrap_err().code, ErrorCode::InvalidArgument);
    }
    assert!(library::list(&dirs, None).unwrap().is_empty());
    assert!(profile::list(&dirs).unwrap().is_empty());
}

#[test]
fn wrapped_modpack_folder_never_bypasses_consent() {
    let t = tmp("wrapped");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let wrapper = t.0.join("wrapper");
    put(&wrapper, "pack/kiln-modpack.json", b"{}");
    kiln_mod(&wrapper.join("pack"), "consent", "1.0.0", "");
    let paths = [wrapper];
    assert_eq!(quick::add_with(&dirs, &g, &paths, false, &mut NoProgress).unwrap_err().code, ErrorCode::ConsentRequired);
    let server = t.0.join("server");
    std::fs::create_dir_all(server.join("kiln/mods")).unwrap();
    let result = kiln_manage::server::add::plan_paths_with(&dirs, &server, &paths, false, &mut NoProgress);
    assert_eq!(result.unwrap_err().code, ErrorCode::ConsentRequired);
    assert!(library::list(&dirs, None).unwrap().is_empty());
}

#[cfg(feature = "zip")]
#[test]
fn unsafe_zip_paths_links_and_wrapped_modpacks_are_refused() {
    use std::io::Write;
    let t = tmp("zip-paths");
    for (i, name) in ["../escaped.dll", "a/../../escaped.dll", "pack/kiln-modpack.json", "pack/KILN-MODPACK.JSON"].iter().enumerate() {
        let path = t.0.join(format!("bad{i}.zip"));
        let mut z = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
        z.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(b"{}").unwrap();
        z.finish().unwrap();
        assert!(quick::validate_import_path(&path).is_err(), "{name}");
    }
    let path = t.0.join("link.zip");
    let mut z = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
    z.add_symlink("link", "outside", zip::write::SimpleFileOptions::default()).unwrap();
    z.finish().unwrap();
    assert!(quick::validate_import_path(&path).is_err());
    assert!(!t.0.join("escaped.dll").exists());
    let path = t.0.join("uppercase-pack.zip");
    let mut z = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
    z.start_file("KILN-MODPACK.JSON", zip::write::SimpleFileOptions::default()).unwrap();
    z.write_all(b"{}").unwrap();
    z.finish().unwrap();
    assert!(quick::is_modpack(&path), "case-insensitive Windows paths must still require consent");
    let path = t.0.join("many.zip");
    let mut z = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
    for i in 0..=quick::MAX_IMPORT_ENTRIES {
        z.start_file(i.to_string(), zip::write::SimpleFileOptions::default()).unwrap();
    }
    z.finish().unwrap();
    assert_eq!(quick::validate_import_path(&path).unwrap_err().code, ErrorCode::Refused);
}

/// The shapes the launcher's TypeScript reads and sends back (launcher/src/api/commands.ts `AddReport`,
/// `ProfileChange`): camelCase keys, a change round-trips as the UI posts it to profile_revert.
#[test]
fn report_and_change_shapes_match_the_frontend() {
    let v = serde_json::to_value(quick::AddReport::default()).unwrap();
    let mut keys: Vec<&str> = v.as_object().unwrap().keys().map(String::as_str).collect();
    keys.sort();
    assert_eq!(keys, ["activation", "added", "already", "applied", "changes", "created", "import", "libraryOnly", "missing", "modpacks", "notRemoved", "notices",
        "profileId", "profileName", "removedFromLibrary", "resumed", "running"]);
    let from_ui = r#"[{"kind":"kiln","before":null,"after":{"id":"night-owl","version":"1.2.0","hash":"kdh1:00","enabled":true}},
        {"kind":"native","before":{"id":"fps","version":"1.0.0","hash":"kdh1:01","enabled":false},"after":{"id":"fps","version":"1.0.0","hash":"kdh1:01","enabled":true}}]"#;
    let changes: Vec<quick::ProfileChange> = serde_json::from_str(from_ui).unwrap();
    assert_eq!((changes[0].kind, changes[1].kind), (ModKind::Kiln, ModKind::Native));
    assert!(changes[0].before.is_none() && !changes[1].before.as_ref().unwrap().enabled);
    let missing = serde_json::to_value(quick::MissingMod { id: "ui-lib".into(), range: "^1.0".into(), by: "more-hotbars".into() }).unwrap();
    assert_eq!(missing, serde_json::json!({ "id": "ui-lib", "range": "^1.0", "by": "more-hotbars" }));
}

/// The frontend's side of the same shape: launcher/src/api/commands.ts `AddReport` declares every key the backend sends
/// (a key it lacks is one the launcher never shows, as `notices` was).
#[test]
fn the_launchers_add_report_type_declares_every_key() {
    let ts = std::fs::read_to_string(concat!(env!("CARGO_MANIFEST_DIR"), "/../../launcher/src/api/commands.ts")).unwrap();
    let start = ts.find("export interface AddReport {").expect("AddReport in commands.ts");
    let body = &ts[start..start + ts[start..].find("\n}").expect("end of AddReport")];
    let v = serde_json::to_value(quick::AddReport::default()).unwrap();
    for key in v.as_object().unwrap().keys() {
        assert!(body.contains(&format!("\n  {key}:")) || body.contains(&format!("\n  {key}?:")), "AddReport.{key} is not in commands.ts");
    }
}

/// What an uninstall of Kiln leaves behind for the next drop: the game's `kiln/profile.json` goes with Kiln's files in the
/// game folder, the launcher's profiles and its record of the profile it activated stay.
fn kiln_uninstalled(g: &GameInstall) {
    std::fs::remove_file(g.path.join("kiln/profile.json")).unwrap();
    assert!(profile::read_game_profile(&g.path).unwrap().is_none());
}

#[test]
fn after_a_reinstall_a_drop_goes_into_the_profile_the_player_had() {
    let t = tmp("reinstall");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let first = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "night-owl", "1.0.0", "")], false, &mut NoProgress).unwrap();
    assert!(first.created && first.library_only.is_none() && !first.resumed);
    kiln_uninstalled(&g);
    // the profile is in the launcher, none is active in the game: the drop does not stop at the Library
    assert_eq!(profile::list(&dirs).unwrap().len(), 1);
    // while the game runs nothing is imported: turning the profile on again needs the game closed
    let e = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "dawn-lamp", "1.0.0", "")], true, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::GameRunning);
    assert!(e.message.contains("My mods"), "{}", e.message);
    assert_eq!(library::list(&dirs, None).unwrap().len(), 1, "nothing was imported");
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "dawn-lamp", "1.0.0", "")], false, &mut NoProgress).unwrap();
    assert!(r.resumed && r.applied && !r.created && r.library_only.is_none(), "{r:?}");
    assert_eq!(r.profile_id.as_deref(), Some("my-mods"));
    assert_eq!(r.added.len(), 1);
    // the game boots both mods again, from the profile it had
    assert_eq!(profile::active(&dirs, &g).unwrap().unwrap().profile_id, "my-mods");
    let mods: Vec<String> = game_mods(&g).into_iter().map(|m| m.0).collect();
    assert_eq!(mods, ["night-owl", "dawn-lamp"]);
    assert_eq!(profile::list(&dirs).unwrap().len(), 1, "no second profile");
    // Undo still takes the new mod out of that profile
    quick::revert(&dirs, "my-mods", &r.changes).unwrap();
    assert_eq!(profile::get(&dirs, "my-mods").unwrap().mods.kiln.len(), 1);
}

#[test]
fn a_reinstall_with_the_players_own_profile_resumes_that_one() {
    let t = tmp("reinstall-own");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let base = library::import(&dirs, &[kiln_mod(&t.0, "base", "1.0.0", "")], &mut NoProgress).unwrap().imported[0].clone();
    let mut a = profile::create(&dirs, "Ember run", None).unwrap();
    a.mods.kiln.push(ProfileMod { id: base.id.clone(), version: base.version.clone(), hash: base.hash.clone(), enabled: true });
    let a = profile::save(&dirs, &a).unwrap();
    profile::create(&dirs, "Other", None).unwrap();
    profile::activate(&dirs, &a.id, &g).unwrap();
    kiln_uninstalled(&g);
    // the install flow: the remembered profile is active again without a drop
    let act = quick::resume_active(&dirs, &g).unwrap().expect("resumed");
    assert_eq!(act.profile_id, "ember-run");
    assert!(quick::resume_active(&dirs, &g).unwrap().is_none(), "an active profile is left as it is");
    kiln_uninstalled(&g);
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "extra", "1.0.0", "")], false, &mut NoProgress).unwrap();
    assert!(r.resumed && r.profile_id.as_deref() == Some("ember-run"), "{r:?}");
    assert_eq!(game_mods(&g).iter().map(|m| m.0.as_str()).collect::<Vec<_>>(), ["base", "extra"]);
}

#[test]
fn with_no_profile_to_know_the_result_says_it_is_in_the_library_and_a_profile_can_take_it() {
    let t = tmp("library-only");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    // two profiles the player made, neither ever active in this game
    let a = profile::create(&dirs, "Alpha", None).unwrap();
    let b = profile::create(&dirs, "Beta", None).unwrap();
    assert!(quick::resume_active(&dirs, &g).unwrap().is_none());
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "night-owl", "1.0.0", "")], false, &mut NoProgress).unwrap();
    assert_eq!((r.profile_id.as_deref(), r.added.len(), r.import.imported.len(), r.resumed), (None, 0, 1, false));
    assert!(r.library_only.as_deref().is_some_and(|w| w.contains("only in your Library")), "{r:?}");
    assert!(profile::read_game_profile(&g.path).unwrap().is_none(), "nothing is activated for a player who did not choose one");
    // the player picks Beta: it takes the library entry; it is not active, so the game's file is not written
    let got = quick::add_to_profile_with(&dirs, &g, &b.id, &r.import.imported, false, &mut NoProgress).unwrap();
    assert_eq!((got.profile_id.as_deref(), got.added.len(), got.applied), (Some("beta"), 1, false));
    assert_eq!(profile::get(&dirs, &b.id).unwrap().mods.kiln.len(), 1);
    assert!(profile::get(&dirs, &a.id).unwrap().mods.kiln.is_empty());
    assert!(profile::read_game_profile(&g.path).unwrap().is_none());
    // Undo of that add works with the report's changes
    quick::revert(&dirs, &b.id, &got.changes).unwrap();
    assert!(profile::get(&dirs, &b.id).unwrap().mods.kiln.is_empty());
    // a library entry that is not there is refused
    let ghost = LibraryRef { kind: ModKind::Kiln, id: "ghost".into(), version: "1.0.0".into(), hash: "kdh1:00".into() };
    assert!(quick::add_to_profile_with(&dirs, &g, &b.id, &[ghost], false, &mut NoProgress).is_err());
}

#[test]
fn a_remembered_profile_that_is_gone_or_a_deliberate_no_profile_stays_library_only() {
    let t = tmp("remembered-gone");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "night-owl", "1.0.0", "")], false, &mut NoProgress).unwrap();
    profile::create(&dirs, "Spare", None).unwrap();
    // "No profile" on purpose: the record goes with it, a later drop keeps the choice
    profile::deactivate(&dirs, &g).unwrap();
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "a", "1.0.0", "")], false, &mut NoProgress).unwrap();
    assert!(r.profile_id.is_none() && r.library_only.is_some() && !r.resumed, "{r:?}");
    // an uninstall, then the remembered profile is deleted
    profile::activate(&dirs, "my-mods", &g).unwrap();
    kiln_uninstalled(&g);
    profile::delete(&dirs, "my-mods").unwrap();
    let r = quick::add_with(&dirs, &g, &[kiln_mod(&t.0, "b", "1.0.0", "")], false, &mut NoProgress).unwrap();
    assert!(r.profile_id.is_none() && r.library_only.is_some() && !r.resumed, "{r:?}");
}

/// A real Hoarder's Helper package (EML's loader DLLs next to mods/HoardersHelper/): the mod lands in the profile and in
/// the game's profile.json under its Kiln id; the manifest keeps its own id; the loader is one line of information.
#[test]
fn an_eml_mod_whose_manifest_id_is_no_kiln_id_goes_into_the_profile() {
    use kiln_manage::pe::build_test_dll;
    let t = tmp("eml-id");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let pkg = t.0.join("HoardersHelper EML included");
    put(&pkg, "dbghelp.dll", &build_test_dll(&["MiniDumpWriteDump"], b"EML_LOG_FILE_PATH"));
    put(&pkg, "dinput8.dll", &build_test_dll(&["DirectInput8Create"], b"EML_LOG_FILE_PATH"));
    put(&pkg, "mods/HoardersHelper/mod.json", br#"{"id":"HoardersHelper","name":"Hoarder's Helper","version":"1.0.0","capabilities":["runtime"]}"#);
    put(&pkg, "mods/HoardersHelper/src/mod.lua", b"return {}");
    let r = quick::add_with(&dirs, &g, &[pkg], false, &mut NoProgress).unwrap();
    assert!(r.import.skipped.is_empty(), "{:?}", r.import.skipped);
    assert_eq!(r.import.notes.len(), 1);
    assert_eq!((r.added[0].kind, r.added[0].id.as_str(), r.added[0].name.as_str()), (ModKind::Eml, "hoardershelper", "Hoarder's Helper"));
    let f = profile::read_game_profile(&g.path).unwrap().unwrap();
    assert_eq!(f.mods.eml.len(), 1);
    assert_eq!(f.mods.eml[0].id, "hoardershelper");
    // the plugin reads the library folder the profile names, and its manifest is as the author wrote it
    let folder = library::path_of(&dirs, &r.import.imported[0]).unwrap();
    assert!(f.mods.eml[0].path.contains("hoardershelper"), "{}", f.mods.eml[0].path);
    assert!(std::fs::read_to_string(folder.join("mod.json")).unwrap().contains("\"id\":\"HoardersHelper\""));
    // the same drop again: already there
    let again = quick::add_with(&dirs, &g, &[t.0.join("HoardersHelper EML included")], false, &mut NoProgress).unwrap();
    assert!(again.added.is_empty() && again.already.len() == 1, "{again:?}");
}

// ---- inbox 91: one download that holds a client copy and a server copy of one mod (Town Portals 2.0.3) ----

/// Town Portals' mod.json as both copies of 2.0.3 carry it: the same id, version and side; only the DLLs differ.
#[cfg(feature = "zip")]
const TOWN_PORTALS_JSON: &[u8] = br#"{"id":"town-portal","name":"Town Portals","version":"2.0.3","dll":"town-portal.dll","side":"both","api":2}"#;

/// A zip with one Greeneye mod folder per (folder, DLL marker): `<folder>/town-portal/{mod.json,town-portal.dll}`.
#[cfg(feature = "zip")]
fn town_portals_zip(path: &Path, copies: &[(&str, String)]) {
    use std::io::Write;
    let mut w = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
    let o = zip::write::SimpleFileOptions::default();
    for (folder, marker) in copies {
        w.start_file(format!("{folder}/town-portal/mod.json"), o).unwrap();
        w.write_all(TOWN_PORTALS_JSON).unwrap();
        w.start_file(format!("{folder}/town-portal/town-portal.dll"), o).unwrap();
        w.write_all(&kiln_manage::pe::build_test_dll(&["GreeneyeModStart"], marker.as_bytes())).unwrap();
    }
    w.finish().unwrap();
}

/// The Library hash of the town-portal copy whose DLL carries `marker`.
fn town_portal_hash(dirs: &DataDirs, marker: &str) -> String {
    let e = library::list(dirs, Some(ModKind::Greeneye)).unwrap().into_iter().find(|e| e.id == "town-portal").expect("town-portal in the Library");
    let want = kiln_manage::pe::build_test_dll(&["GreeneyeModStart"], marker.as_bytes());
    e.versions.iter().find(|v| std::fs::read(v.folder.join("town-portal.dll")).unwrap() == want).map(|v| v.hash.clone())
        .unwrap_or_else(|| panic!("no copy with {marker}"))
}

fn profile_town_portal(dirs: &DataDirs) -> String {
    let p = profile::get(dirs, "my-mods").unwrap();
    let m = p.mods.greeneye.iter().find(|m| m.id == "town-portal").expect("town-portal in My mods");
    assert!(m.enabled);
    m.hash.clone()
}

/// Inbox 91: Town Portals 2.0.3's zip holds client/ and server/, two different packages with one id and one version.
/// A game client's profile gets the client copy whatever their hashes are, and the notice says what happened instead of
/// "Kiln selected X over X".
#[cfg(feature = "zip")]
#[test]
fn a_drop_with_a_client_and_a_server_copy_puts_the_client_copy_in_the_game() {
    let mut orders = std::collections::BTreeSet::new();
    for seed in 0..8 {
        let t = tmp(&format!("tp-variants-{seed}"));
        let dirs = DataDirs::at(t.0.join("data"));
        let g = game(&t.0);
        let z = t.0.join("Town Portals-255-2-0-3-1763500000.zip");
        let (client, server) = (format!("client build {seed}"), format!("server build {seed}"));
        town_portals_zip(&z, &[("client", client.clone()), ("server", server.clone())]);
        let r = quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
        let (c, s) = (town_portal_hash(&dirs, &client), town_portal_hash(&dirs, &server));
        orders.insert(c < s);
        assert_eq!(profile_town_portal(&dirs), c, "seed {seed}: the client copy goes into a client profile: {r:?}");
        assert!(r.notices.iter().all(|n| !n.contains(" over ")), "seed {seed}: not \"Kiln selected X over X\": {:?}", r.notices);
        let n = r.notices.iter().find(|n| n.contains("Town Portals")).unwrap_or_else(|| panic!("seed {seed}: a notice: {:?}", r.notices));
        assert!(n.contains("dedicated server") && n.contains("Library"), "{n}");
    }
    assert_eq!(orders.len(), 2, "the seeds give both hash orders, so the pick cannot be the hash's");
}

/// The Library keeps which side the download packed each copy for, so a dedicated server can be given its copy:
/// `library::side_fit` ranks the server copy first for a server and the client copy first for a game.
#[cfg(feature = "zip")]
#[test]
fn the_library_records_which_copy_the_download_packed_for_a_server() {
    use kiln_manage::manifest::RunSide;
    let t = tmp("tp-library");
    let dirs = DataDirs::at(t.0.join("data"));
    let z = t.0.join("town-portals.zip");
    town_portals_zip(&z, &[("client", "client build".into()), ("server", "server build".into())]);
    library::import(&dirs, &[z], &mut NoProgress).unwrap();
    let (c, s) = (town_portal_hash(&dirs, "client build"), town_portal_hash(&dirs, "server build"));
    let rec = |hash: &str| library::record(&dirs, &LibraryRef { kind: ModKind::Greeneye, id: "town-portal".into(), version: "2.0.3".into(), hash: hash.into() }).unwrap();
    let (rc, rs) = (rec(&c), rec(&s));
    assert_eq!(rc.source.as_ref().unwrap().packaged_for, Some(RunSide::Client));
    assert_eq!(rs.source.as_ref().unwrap().packaged_for, Some(RunSide::Server));
    let v = serde_json::to_value(rs.source.as_ref().unwrap()).unwrap();
    assert_eq!(v["packagedFor"], "server", "the launcher reads it as source.packagedFor: {v}");
    assert!(library::side_fit(RunSide::Server, &rs) > library::side_fit(RunSide::Server, &rc));
    assert!(library::side_fit(RunSide::Client, &rc) > library::side_fit(RunSide::Client, &rs));
}

/// The folders that say which side a drop packed a mod for, and the ones that do not.
#[test]
fn a_client_or_server_folder_around_a_mod_names_its_side() {
    use kiln_manage::manifest::RunSide;
    for (rel, want) in [
        ("client/town-portal", Some(RunSide::Client)),
        ("Server/town-portal", Some(RunSide::Server)),
        ("Town Portals/Dedicated Server/town-portal", Some(RunSide::Server)),
        ("server", Some(RunSide::Server)),
        ("town-portal", None),
        ("server-tweaks/mod", None),
        ("client/server/mod", None),
    ] {
        assert_eq!(library::packaged_for(Path::new(rel)), want, "{rel}");
    }
}

/// The same drop again after an older Kiln imported both copies (no record of which folder each came from) and put the
/// server copy into the profile (its arbitrary pick, inbox 91): the profile gets the client copy now.
#[cfg(feature = "zip")]
#[test]
fn dropping_it_again_replaces_a_server_copy_an_older_pick_put_in_the_profile() {
    let t = tmp("tp-again");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    // the copies as an older Kiln took them: each mod folder on its own, nothing around it naming a side
    let folder = |dir: &str, marker: &str| {
        let d = t.0.join("unpacked").join(dir).join("town-portal");
        put(&d, "mod.json", TOWN_PORTALS_JSON);
        put(&d, "town-portal.dll", &kiln_manage::pe::build_test_dll(&["GreeneyeModStart"], marker.as_bytes()));
        d
    };
    let (old_client, old_server) = (folder("one", "client build"), folder("two", "server build"));
    quick::add_with(&dirs, &g, &[old_server], false, &mut NoProgress).unwrap();
    library::import(&dirs, &[old_client], &mut NoProgress).unwrap();
    let (c, s) = (town_portal_hash(&dirs, "client build"), town_portal_hash(&dirs, "server build"));
    assert_eq!(profile_town_portal(&dirs), s, "what an older Kiln left: the server copy in My mods");
    let z = t.0.join("town-portals.zip");
    town_portals_zip(&z, &[("client", "client build".into()), ("server", "server build".into())]);
    let r = quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
    assert!(r.import.imported.is_empty() && r.import.existing.len() == 2, "both copies were in the Library: {r:?}");
    assert_eq!(profile_town_portal(&dirs), c, "{r:?}");
}

/// Two different copies of one id and version and nothing saying which is for the game (no client/ or server/ folder,
/// the same side): the first in the drop goes in, whatever the hashes; a copy the profile already has stays; the notice
/// says so in words a player follows.
#[cfg(feature = "zip")]
#[test]
fn copies_without_a_side_hint_are_picked_by_their_place_in_the_drop_not_by_hash() {
    let mut orders = std::collections::BTreeSet::new();
    for seed in 0..8 {
        let t = tmp(&format!("tp-nohint-{seed}"));
        let dirs = DataDirs::at(t.0.join("data"));
        let g = game(&t.0);
        let z = t.0.join("town-portals.zip");
        let (a, b) = (format!("first {seed}"), format!("second {seed}"));
        town_portals_zip(&z, &[("a", a.clone()), ("b", b.clone())]);
        let r = quick::add_with(&dirs, &g, &[z.clone()], false, &mut NoProgress).unwrap();
        let (ha, hb) = (town_portal_hash(&dirs, &a), town_portal_hash(&dirs, &b));
        orders.insert(ha < hb);
        assert_eq!(profile_town_portal(&dirs), ha, "seed {seed}: the first copy in the drop: {r:?}");
        let n = r.notices.iter().find(|n| n.contains("Town Portals")).unwrap_or_else(|| panic!("a notice: {:?}", r.notices));
        assert!(!n.contains(" over ") && n.contains("two different copies") && n.contains("first one in this drop") && n.contains("Library"), "{n}");
        // the player chose the other copy: a drop of the same zip keeps it
        let mut p = profile::get(&dirs, "my-mods").unwrap();
        p.mods.greeneye.iter_mut().find(|m| m.id == "town-portal").unwrap().hash = hb.clone();
        profile::save(&dirs, &p).unwrap();
        let again = quick::add_with(&dirs, &g, &[z], false, &mut NoProgress).unwrap();
        assert_eq!(profile_town_portal(&dirs), hb, "seed {seed}: the profile's copy stays: {again:?}");
        assert!(again.changes.is_empty(), "{again:?}");
    }
    assert_eq!(orders.len(), 2, "the seeds give both hash orders");
}
