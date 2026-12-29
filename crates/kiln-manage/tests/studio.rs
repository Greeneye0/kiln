//! Pack Studio (DESIGN.md section 3): pack sources made from a profile, settings captured (never hand-written), the
//! pack layer's files and lint, credits, the build, the test instance, the load order. On temp folders; nothing
//! reaches a game or a server process.
#![cfg(feature = "zip")]

use kiln_manage::library::{self, LibraryRef};
use kiln_manage::modpack::pack::{self, Credit, Dep, Env, Need, PartSide};
use kiln_manage::modpack::studio::{self, CaptureChoice, NewPack, Visibility};
use kiln_manage::modpack::ModpackSource;
use kiln_manage::paths::DataDirs;
use kiln_manage::profile::{self, ProfileMod};
use kiln_manage::task::NoProgress;
use kiln_manage::ErrorCode;
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-studio-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap())
}
fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}
fn kiln_mod(root: &Path, id: &str, version: &str) -> PathBuf {
    let d = root.join(format!("src/{id}-{version}"));
    put(&d, "kiln.mod.json", format!(r#"{{ "id": "{id}", "name": "Mod {id}", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both" }}"#).as_bytes());
    put(&d, "M.dll", format!("{id} {version}").as_bytes());
    d
}
fn import(dirs: &DataDirs, paths: &[PathBuf]) -> Vec<LibraryRef> {
    let r = library::import(dirs, paths, &mut NoProgress).unwrap();
    assert!(r.skipped.is_empty(), "{:?}", r.skipped);
    r.imported.iter().chain(&r.existing).cloned().collect()
}
fn pm(refs: &[LibraryRef], id: &str, enabled: bool) -> ProfileMod {
    let r = refs.iter().find(|r| r.id == id).unwrap();
    ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled }
}

/// The creator's profile: alpha (on), beta (off), alpha's settings with a .schema snapshot of its defaults.
fn creator(dirs: &DataDirs, src: &Path) -> String {
    let refs = import(dirs, &[kiln_mod(src, "alpha", "1.0.0"), kiln_mod(src, "beta", "1.0.0")]);
    let mut p = profile::create(dirs, "Ember run", None).unwrap();
    p.mods.kiln = vec![pm(&refs, "alpha", true), pm(&refs, "beta", false)];
    profile::save(dirs, &p).unwrap();
    let cfg = dirs.profile(&p.id).join("config");
    put(&cfg, "alpha.json", br#"{ "range": 20, "smash": false, "hotkey": "F9", "loot": { "chance": 5 }, "discord": { "token": "abc" } }"#);
    put(&cfg, ".schema/alpha.json", br#"{ "format": 1, "source": "kiln", "file": "alpha.json", "id": "alpha", "mod": "alpha",
        "entries": [ { "path": "range", "type": "int", "default": 12 }, { "path": "smash", "type": "bool", "default": true },
                     { "path": "hotkey", "type": "string", "default": "F1" }, { "path": "loot.chance", "type": "int", "default": 5 },
                     { "path": "discord.token", "type": "string", "default": "" } ] }"#);
    put(&cfg, "beta/settings.ini", b"[Loot]\nchance = 7\n");
    put(&cfg, "notes.txt", b"hello\n");
    p.id
}

fn studio_of(dirs: &DataDirs, src: &Path) -> studio::Studio {
    let pid = creator(dirs, src);
    studio::create(dirs, &NewPack { name: "Ember run".into(), from: Some(pid), id: None }).unwrap()
}

#[test]
fn studio_reads_enforce_the_same_limit_as_layer_edits() {
    let t = tmp("studio-read");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    put(&st.dir, "layer/content/items.json", b"{}");
    let path = st.dir.join("layer/content/items.json");
    std::fs::File::options().write(true).open(path).unwrap().set_len((4 << 20) + 1).unwrap();
    assert!(studio::layer_read(&st.dir, "content/items.json").unwrap_err().to_string().contains("4 MiB"));
}

#[test]
fn studio_saves_leave_existing_temp_files_alone() {
    let t = tmp("studio-siblings");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    put(&st.dir, "kiln-pack.json.tmp", b"keep");
    put(&st.dir, "layer/content/items.json.tmp", b"keep");
    studio::write_source(&st.dir, &st.source).unwrap();
    studio::layer_write(&st.dir, "content/items.json", "{}").unwrap();
    assert_eq!(std::fs::read(st.dir.join("kiln-pack.json.tmp")).unwrap(), b"keep");
    assert_eq!(std::fs::read(st.dir.join("layer/content/items.json.tmp")).unwrap(), b"keep");
}

#[test]
fn a_pack_starts_from_a_profile_or_empty_and_ids_stay_unique() {
    let t = tmp("create");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    assert_eq!(st.source.id, "ember-run");
    assert_eq!(st.source.version, "1.0.0");
    assert_eq!(st.profile_name.as_deref(), Some("Ember run"));
    let ids: Vec<(&str, Dep, Option<bool>)> = st.mods.iter().map(|m| (m.id.as_str(), m.dep, m.default)).collect();
    // beta is switched off in the profile: optional, off
    assert_eq!(ids, [("alpha", Dep::Required, None), ("beta", Dep::Optional, Some(false))]);
    assert_eq!(st.mods[0].name, "Mod alpha");
    assert!(st.dir.join("layer/kiln.mod.json").exists(), "the layer's manifest is there for lint");
    // the same name again: another id; an empty pack makes its own profile
    let again = studio::create(&dirs, &NewPack { name: "Ember run".into(), from: None, id: None }).unwrap();
    assert_eq!(again.source.id, "ember-run-2");
    assert_ne!(again.source.profile, st.source.profile);
    assert!(again.mods.is_empty());
    let list = studio::list(&dirs).unwrap();
    assert_eq!(list.len(), 2);
    assert!(list.iter().any(|s| s.id == "ember-run" && s.mods == 2));
    // init refuses a folder that holds a pack
    let e = studio::init(&dirs, &st.dir, &NewPack { name: "X".into(), ..Default::default() }).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict);
    // delete moves it to backups and keeps the profile
    studio::delete(&dirs, &again.dir, None).unwrap();
    assert!(!again.dir.exists());
    assert!(profile::get(&dirs, &again.source.profile).is_ok());
}

#[test]
fn capture_refuses_a_non_regular_schema_snapshot() {
    let t = tmp("schema-file");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let cfg = studio::config_dir(&dirs, &st.source.profile);
    let path = kiln_manage::config::snapshot_path(&cfg, "alpha.json");
    std::fs::remove_file(&path).unwrap();
    std::fs::create_dir(&path).unwrap();
    assert_eq!(studio::capture_report(&dirs, &st.dir, None).unwrap_err().code, kiln_manage::ErrorCode::Refused);
}

#[test]
fn settings_are_captured_from_the_profile_against_the_mods_defaults() {
    let t = tmp("capture");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let files = studio::capture(&dirs, &st.dir).unwrap();
    let alpha = files.iter().find(|f| f.path == "alpha.json").unwrap();
    assert!(alpha.defaults);
    let keys: Vec<&str> = alpha.keys.iter().map(|k| k.key.as_str()).collect();
    // loot.chance equals its default: not offered
    assert_eq!(keys, ["discord.token", "hotkey", "range", "smash"]);
    let k = |n: &str| alpha.keys.iter().find(|k| k.key == n).unwrap();
    assert_eq!(k("range").default, Some(serde_json::json!(12)));
    assert!(k("hotkey").personal && !k("range").personal);
    assert!(k("discord.token").secret.is_some(), "a token never travels");
    // no snapshot: every key is offered (INI), a .txt travels whole
    let beta = files.iter().find(|f| f.path == "beta/settings.ini").unwrap();
    assert!(!beta.defaults);
    assert_eq!(beta.keys.iter().map(|k| k.key.as_str()).collect::<Vec<_>>(), ["Loot.chance"]);
    let notes = files.iter().find(|f| f.path == "notes.txt").unwrap();
    assert!(notes.keys.is_empty());
    assert!(!files.iter().any(|f| f.path.starts_with(".schema")), "snapshots are not settings");

    // chosen keys become overrides; a secret, a key that is not offered and the whole file with a secret are refused
    let ch = |path: &str, keys: &[&str], whole: bool| CaptureChoice { path: path.into(), side: PartSide::Both, keys: keys.iter().map(|s| s.to_string()).collect(), whole };
    assert_eq!(studio::set_capture(&dirs, &st.dir, &[ch("alpha.json", &["discord.token"], false)]).unwrap_err().code, ErrorCode::Refused);
    assert_eq!(studio::set_capture(&dirs, &st.dir, &[ch("alpha.json", &["loot.chance"], false)]).unwrap_err().code, ErrorCode::NotFound);
    assert_eq!(studio::set_capture(&dirs, &st.dir, &[ch("alpha.json", &[], true)]).unwrap_err().code, ErrorCode::Refused);
    assert_eq!(studio::set_capture(&dirs, &st.dir, &[ch("../x.json", &[], true)]).unwrap_err().code, ErrorCode::NotFound);
    let st2 = studio::set_capture(&dirs, &st.dir, &[ch("alpha.json", &["range", "smash"], false), ch("notes.txt", &[], false), ch("beta/settings.ini", &["Loot.chance"], false)]).unwrap();
    let ov: Vec<(&str, Vec<String>)> = st2.source.overrides.iter().map(|o| (o.path.as_str(), o.keys.clone())).collect();
    assert_eq!(ov, [("alpha.json", vec!["range".to_string(), "smash".to_string()]), ("notes.txt", vec![]), ("beta/settings.ini", vec!["Loot.chance".to_string()])]);
    let again = studio::capture(&dirs, &st.dir).unwrap();
    let a = again.iter().find(|f| f.path == "alpha.json").unwrap();
    assert!(a.keys.iter().find(|k| k.key == "range").unwrap().chosen);
    assert!(!a.keys.iter().find(|k| k.key == "hotkey").unwrap().chosen);
    assert!(again.iter().find(|f| f.path == "notes.txt").unwrap().whole);

    // the build carries exactly those keys
    let built = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    let rp = pack::read(&built.file, None, None).unwrap();
    let text = String::from_utf8(rp.overrides[&(PartSide::Both, "alpha.json".to_string())].clone()).unwrap();
    assert!(text.contains("range") && text.contains("smash") && !text.contains("hotkey") && !text.contains("token"), "{text}");
}

#[test]
fn the_source_builds_with_its_choices_layer_and_credits() {
    let t = tmp("build");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let mut s = st.source.clone();
    s.mods.insert("beta".into(), studio::ModChoice { dep: Dep::Optional, default: Some(true), env: Some(Env { client: Need::Optional, server: Need::Unsupported }) });
    s.mods.insert("gone".into(), studio::ModChoice::default());
    s.version = "1.2.0".into();
    s.summary = Some("A loot run".into());
    s.changes = Some("Rebalanced loot".into());
    s.server_settings = Some(serde_json::json!({ "gameSettings": { "playerHealthFactor": 1.5 } }));
    let st = studio::save(&dirs, &st.dir, s.clone()).unwrap();
    assert!(!st.source.mods.contains_key("gone"), "choices of mods the profile does not have are dropped");
    // what save keeps fixed, and what it refuses
    let mut bad = st.source.clone();
    bad.id = "other".into();
    bad.profile = "nope".into();
    let kept = studio::save(&dirs, &st.dir, bad).unwrap();
    assert_eq!((kept.source.id.as_str(), kept.source.profile.as_str()), ("ember-run", st.source.profile.as_str()));
    let mut bad = st.source.clone();
    bad.version = "one".into();
    assert_eq!(studio::save(&dirs, &st.dir, bad).unwrap_err().code, ErrorCode::InvalidArgument);
    let mut bad = st.source.clone();
    bad.server_settings = Some(serde_json::json!({ "name": "Mine", "gameSettings": {} }));
    assert_eq!(studio::save(&dirs, &st.dir, bad).unwrap_err().code, ErrorCode::InvalidArgument);

    // the layer: files below content/ only, no secrets; Set in the pack keeps the file's comments
    for bad in ["../x.json", "content/a/b.json", "content/.x.json", "content/aux.json", "layer.json", "content/x.txt"] {
        assert!(studio::layer_write(&st.dir, bad, "{}").is_err(), "{bad}");
    }
    assert_eq!(studio::layer_write(&st.dir, "content/bot.json", r#"{ "token": "abc" }"#).unwrap_err().code, ErrorCode::Refused);
    studio::layer_write(&st.dir, "content/items.json", "{ \"format\": 1, \"items\": { \"Material_T1_Wood_Logs\": { \"maxStackSize\": 500 } } }").unwrap();
    studio::layer_set(&st.dir, "items", "Material_T1_Wood_Logs", "maxStackSize", &serde_json::json!(1000)).unwrap();
    let pj = studio::layer_read(&st.dir, studio::STUDIO_CONTENT).unwrap();
    assert!(pj.contains("// Set by Pack Studio") && pj.contains("1000"), "{pj}");
    let files: Vec<String> = studio::layer_files(&st.dir).unwrap().into_iter().map(|f| f.path).collect();
    assert_eq!(files, ["content/items.json", "content/pack.json"]);

    // credits: an http source is refused; only complete rows go into the index
    let mut c = BTreeMap::new();
    c.insert("alpha".to_string(), Credit { author: "frostdev".into(), source: "http://x".into(), match_kind: None });
    assert_eq!(studio::set_credits(&dirs, &st.dir, &c).unwrap_err().code, ErrorCode::InvalidArgument);
    c.insert("alpha".to_string(), Credit { author: "frostdev".into(), source: "https://github.com/frostdev-ops/alpha".into(), match_kind: Some("kiln".into()) });
    c.insert("beta".to_string(), Credit { author: "someone".into(), source: "".into(), match_kind: None });
    let st = studio::set_credits(&dirs, &st.dir, &c).unwrap();
    assert_eq!(studio::public_needs(&st), ["credits for Mod beta"]);

    let a = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    let b = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    assert_eq!(a.sha256, b.sha256, "same source, same bytes");
    let ix = &a.index;
    assert_eq!((ix.id.as_str(), ix.version.as_str(), ix.changes.as_deref()), ("ember-run", "1.2.0", Some("Rebalanced loot")));
    let beta = ix.mods.iter().find(|m| m.id == "beta").unwrap();
    assert_eq!((beta.dep, beta.default, beta.env), (Dep::Optional, Some(true), Some(Env { client: Need::Optional, server: Need::Unsupported })));
    assert_eq!(ix.mods.iter().find(|m| m.id == "alpha").unwrap().credit.as_ref().unwrap().author, "frostdev");
    assert!(beta.credit.is_none(), "an incomplete credit is left out");
    assert_eq!(ix.layer.as_ref().unwrap().id, "pack.ember-run");
    assert_eq!(ix.server.as_ref().unwrap().settings.as_ref().unwrap()["gameSettings"]["playerHealthFactor"], serde_json::json!(1.5));
    let unpacked = t.0.join("unpacked");
    pack::read(&a.file, None, Some(&unpacked)).unwrap();
    assert!(std::fs::read_to_string(unpacked.join("layer/content/pack.json")).unwrap().contains("1000"));
    let lm = kiln_manage::manifest::read_kiln(&unpacked.join("layer")).unwrap();
    assert_eq!(lm.version, "1.2.0");
    assert_eq!(lm.load_after, ["alpha", "beta"]);

    // a kept version and the publish record move the next version on
    let name = studio::keep_version(&st.dir, &a).unwrap();
    assert_eq!(name, "ember-run-1.2.0.kilnpack");
    let s = studio::record_published(&st.dir, studio::Published { pack: "pck_1".into(), visibility: Visibility::Link, versions: vec![studio::PublishedVersion { version: "1.2.0".into(), id: "pv_1".into(), published: "now".into(), visibility: Visibility::Link, file: Some(name), pending: false }], ..Default::default() }).unwrap();
    assert_eq!(s.version, "1.2.1");
    assert!(s.changes.is_none());
    assert_eq!(studio::version_file(&st.dir, "1.2.0").unwrap(), st.dir.join("versions/ember-run-1.2.0.kilnpack"));
    assert_eq!(studio::version_file(&st.dir, "9.9.9").unwrap_err().code, ErrorCode::NotFound);
}

#[test]
fn the_order_puts_the_layer_last_and_picks_include_what_mods_add() {
    let t = tmp("order");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let o = studio::order(&dirs, &st.dir).unwrap();
    let loads: Vec<&str> = o.kiln.iter().filter(|r| r.loads).map(|r| r.id.as_str()).collect();
    assert_eq!(loads, ["alpha", "pack.ember-run"], "beta is off: not in the order");
    assert!(o.kiln.iter().find(|r| r.id == "pack.ember-run").unwrap().layer);
    studio::layer_write(&st.dir, "content/new.json", r#"{ "format": 1, "items": { "add": [ { "name": "Cinderbrand_Sword", "displayName": "Cinderbrand", "base": "Weapon_T1_1H_Sword_Craft" } ] } }"#).unwrap();
    let picks = studio::pick(&dirs, &st.dir, "items", "cinder", 10, false).unwrap();
    // the pack's own first; the rest (if this PC has a game-data catalog) are the game's
    assert_eq!((picks[0].name.as_str(), picks[0].from.as_deref()), ("Cinderbrand_Sword", Some("pack.ember-run")));
    assert!(picks[1..].iter().all(|p| p.from.is_none()));
    assert!(studio::pick(&dirs, &st.dir, "recipes", "cinder", 10, false).unwrap().iter().all(|p| p.from.is_none()));
    // lint runs over the layer with the profile as the other mods
    let r = studio::layer_lint(&dirs, &st.dir, None).unwrap();
    let _ = r.summary;
}

#[test]
fn the_picker_finds_what_a_packaged_mod_adds() {
    use std::io::Write;
    let t = tmp("picker-package");
    let dirs = DataDirs::at(t.0.join("data"));
    let at = t.0.join("gamma.kiln");
    let mut z = zip::ZipWriter::new(std::fs::File::create(&at).unwrap());
    for (name, text) in [("kiln.mod.json", r#"{ "id": "gamma", "name": "Gamma", "version": "1.0.0", "apiVersion": "0.2" }"#),
        ("content/items.json", r#"{ "items": { "add": [ { "name": "Gamma_Cinder", "displayName": "Cinder of Gamma" } ] } }"#)] {
        z.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(text.as_bytes()).unwrap();
    }
    z.finish().unwrap();
    let refs = import(&dirs, &[at]);
    let mut p = profile::create(&dirs, "Ember run", None).unwrap();
    p.mods.kiln = vec![pm(&refs, "gamma", true)];
    profile::save(&dirs, &p).unwrap();
    let st = studio::create(&dirs, &NewPack { name: "Ember run".into(), from: Some(p.id), id: None }).unwrap();
    let picks = studio::pick(&dirs, &st.dir, "items", "cinder of", 10, false).unwrap();
    assert_eq!((picks[0].name.as_str(), picks[0].from.as_deref()), ("Gamma_Cinder", Some("gamma")));
}

#[test]
fn a_test_instance_is_the_built_pack_installed_and_replaced_by_the_next() {
    let t = tmp("test");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let first = studio::test(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    assert_eq!(first.profile.name, "Ember run (test)");
    assert!(pack::instance(&dirs, &first.profile.id).unwrap().is_some());
    let s = studio::read_source(&st.dir).unwrap();
    assert_eq!(s.test_profile.as_deref(), Some(first.profile.id.as_str()));
    assert!(s.test_started.is_some());
    let second = studio::test(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    let tests: Vec<String> = profile::list(&dirs).unwrap().into_iter().filter(|p| p.name.ends_with("(test)")).map(|p| p.id).collect();
    assert_eq!(tests, [second.profile.id.clone()], "the last test instance goes");
    assert!(profile::get(&dirs, &st.source.profile).is_ok(), "the creator's profile stays");

    // the game's log after the test: conflicts and problems
    let game = t.0.join("game");
    put(&game, "kiln/logs/kiln.log", b"[I 11:00:00.000] [kiln] Kiln 0.2.0 starting\n[E 11:00:01.000] [kiln] an older boot\n[I 12:00:00.000] [kiln] Kiln 0.2.0 starting\n[I 12:00:00.100] [kiln] content: 3 packs\n[W 12:00:00.200] [kiln] conflict: items Material_T1_Twigs.maxStackSize: alpha sets 600, pack.ember-run sets 1000 (the later one wins: pack.ember-run)\n[E 12:00:00.300] [mod:alpha] something broke\n");
    let r = studio::test_report(&st.dir, Some(&game)).unwrap();
    assert!(r.ran, "{r:?}");
    assert_eq!(r.conflicts.len(), 1);
    assert_eq!(r.problems.len(), 1);
    assert!(r.problems[0].contains("something broke"));

    studio::test_end(&dirs, &st.dir, None).unwrap();
    assert_eq!(profile::get(&dirs, &second.profile.id).unwrap_err().code, ErrorCode::NotFound);
    assert!(studio::read_source(&st.dir).unwrap().test_profile.is_none());
}

#[test]
fn the_analysis_prefills_credits_and_finds_conflicts_with_the_layer() {
    let t = tmp("analyze");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    studio::layer_write(&st.dir, "content/items.json", r#"{ "format": 1, "items": { "Material_T1_Wood_Logs": { "maxStackSize": 500 } } }"#).unwrap();
    let r = studio::analyze(&dirs, &st.dir, &mut NoProgress).unwrap();
    let v = serde_json::to_value(&r).unwrap();
    let credits = v["credits"].as_array().unwrap();
    let ids: Vec<&str> = credits.iter().map(|c| c["id"].as_str().unwrap()).collect();
    assert_eq!(ids, ["alpha", "beta"], "{v}");
    assert!(credits.iter().all(|c| c.get("match").is_some() && c.get("confidence").is_some()));
    assert!(v["pack"]["id"] == "ember-run");
    assert!(!st.dir.join("out/analyze/ember-run-1.0.0.kilnpack").exists(), "the analysed build is not kept");
}

#[test]
fn a_credit_of_a_mod_that_left_and_a_kept_version_do_not_break_the_build() {
    let t = tmp("leftcredit");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let mut c = BTreeMap::new();
    c.insert("beta".to_string(), Credit { author: "someone".into(), source: "https://example.org/beta".into(), match_kind: None });
    c.insert("nope".to_string(), Credit { author: "x".into(), source: "https://example.org/x".into(), match_kind: None });
    let st = studio::set_credits(&dirs, &st.dir, &c).unwrap();
    assert!(!st.credits.contains_key("nope"), "a credit of a mod the profile does not have is dropped");
    // beta leaves the profile; its saved credit stays in credits.json but the build leaves it out
    let mut p = profile::get(&dirs, &st.source.profile).unwrap();
    p.mods.kiln.retain(|m| m.id != "beta");
    profile::save(&dirs, &p).unwrap();
    let built = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    assert!(built.index.mods.iter().all(|m| m.id != "beta"));
    // a build with another version keeps the source's own
    let b = studio::build_as(&dirs, &st.dir, Some("2.0.0"), None, &mut NoProgress).unwrap();
    assert_eq!(b.index.version, "2.0.0");
    assert_eq!(studio::read_source(&st.dir).unwrap().version, "1.0.0");
    // the revision follows the layer and the credits
    let r1 = studio::open(&dirs, &st.dir).unwrap().revision;
    studio::layer_write(&st.dir, "content/x.json", "{ \"format\": 1 }").unwrap();
    let r2 = studio::open(&dirs, &st.dir).unwrap().revision;
    assert_ne!(r1, r2);
    // a bad id makes no profile behind
    let before = profile::list(&dirs).unwrap().len();
    assert!(studio::create(&dirs, &NewPack { name: "x".into(), from: None, id: Some("Bad Id!".into()) }).is_err());
    assert_eq!(profile::list(&dirs).unwrap().len(), before);
}

/// A test instance the game has loaded: the next test and the end of the test put the pack's own profile back first
/// (an active instance cannot be removed; pack::uninstall refuses one a registered game has active).
#[cfg(unix)]
#[test]
fn a_loaded_test_instance_goes_back_to_the_packs_profile_before_it_is_replaced() {
    use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
    let t = tmp("testgame");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let game = t.0.join("game");
    put(&game, "enshrouded.exe", b"MZ");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    let pfx = t.0.join("pfx");
    std::fs::create_dir_all(pfx.join("dosdevices")).unwrap();
    std::os::unix::fs::symlink("/", pfx.join("dosdevices/z:")).unwrap();
    let inst = GameInstall {
        id: "g-test".into(), kind: GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID, library: None,
        platform: Platform::Proton, prefix: Some(pfx), build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
    };
    let first = studio::test(&dirs, &st.dir, Some(&inst), &mut NoProgress).unwrap();
    assert_eq!(profile::active(&dirs, &inst).unwrap().map(|a| a.profile_id), Some(first.profile.id.clone()));
    // again, with the game: the pack's profile is loaded for a moment, the old instance goes, the new one is loaded
    let second = studio::test(&dirs, &st.dir, Some(&inst), &mut NoProgress).unwrap();
    assert_eq!(profile::active(&dirs, &inst).unwrap().map(|a| a.profile_id), Some(second.profile.id.clone()));
    assert_eq!(profile::list(&dirs).unwrap().iter().filter(|p| p.name.ends_with("(test)")).count(), 1);
    studio::test_end(&dirs, &st.dir, Some(&inst)).unwrap();
    assert_eq!(profile::active(&dirs, &inst).unwrap().map(|a| a.profile_id), Some(st.source.profile.clone()), "the pack's own profile is loaded again");
    assert!(profile::list(&dirs).unwrap().iter().all(|p| !p.name.ends_with("(test)")));
}

/// AlphaNovaLight 11-29: he made a pack from his profile, installed it from Crucible ("<pack> (AlphaNovaLight's
/// pack)", a profile of its own) and played that copy, so his settings changes landed in the copy. Capture read only
/// the pack's own profile and found nothing ("This profile has no settings files yet"). The report names the profile it
/// reads and lists the installed copies of the pack with their settings files; the creator can take a copy's settings
/// into the pack's profile (files that differ there are kept in backups), and Capture then offers them.
#[test]
fn capture_names_its_profile_and_takes_settings_from_an_installed_copy_of_the_pack() {
    let t = tmp("copy");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let own = st.source.profile.clone();
    let built = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    let req = pack::InstallRequest {
        source: kiln_manage::modpack::ModpackSource::Path { path: built.file.clone(), sha256: Some(built.sha256.clone()) },
        consent: true,
        allow_http: false,
        name: Some("Ember run (Alpha's pack)".into()),
        optional: BTreeMap::new(),
        activate: Some(false),
    };
    let copy = pack::install(&dirs, None, &req, &mut NoProgress).unwrap().profile.id;
    // the pack's own profile has no settings; the copy he plays has them
    std::fs::remove_dir_all(dirs.profile(&own).join("config")).unwrap();
    let cfg = dirs.profile(&copy).join("config");
    put(&cfg, "alpha.json", br#"{ "range": 30, "smash": true }"#);
    put(&cfg, ".schema/alpha.json", br#"{ "format": 1, "source": "kiln", "file": "alpha.json", "id": "alpha", "mod": "alpha",
        "entries": [ { "path": "range", "type": "int", "default": 12 }, { "path": "smash", "type": "bool", "default": true } ] }"#);

    let r = studio::capture_report(&dirs, &st.dir, Some(&copy)).unwrap();
    assert_eq!(r.profile, own);
    assert_eq!(r.profile_name.as_deref(), Some("Ember run"));
    assert!(r.files.is_empty());
    assert_eq!(r.copies, [studio::PackCopy { profile: copy.clone(), name: "Ember run (Alpha's pack)".into(), settings: 1, test: false, active: true }]);
    // the copy is not the loaded profile: still listed, not active
    assert!(!studio::capture_report(&dirs, &st.dir, Some(&own)).unwrap().copies[0].active);

    // only an installed copy of this pack is taken from
    assert_eq!(studio::take_settings(&dirs, &st.dir, &own).unwrap_err().code, ErrorCode::NotFound);
    let taken = studio::take_settings(&dirs, &st.dir, &copy).unwrap();
    assert_eq!(taken.files, ["alpha.json"]);
    assert!(taken.kept.is_none(), "nothing of the pack's profile was replaced");
    let r = studio::capture_report(&dirs, &st.dir, None).unwrap();
    let alpha = r.files.iter().find(|f| f.path == "alpha.json").unwrap();
    assert!(alpha.defaults, "the copy's .schema snapshot came along");
    assert_eq!(alpha.keys.iter().map(|k| (k.key.as_str(), k.value.clone())).collect::<Vec<_>>(), [("range", serde_json::json!(30))]);

    // a file of the pack's profile that differs is kept aside, not lost
    put(&dirs.profile(&own).join("config"), "alpha.json", br#"{ "range": 99 }"#);
    let again = studio::take_settings(&dirs, &st.dir, &copy).unwrap();
    let kept = again.kept.expect("the replaced file is kept");
    assert_eq!(std::fs::read_to_string(kept.join("alpha.json")).unwrap(), r#"{ "range": 99 }"#);
    assert!(std::fs::read_to_string(dirs.profile(&own).join("config/alpha.json")).unwrap().contains("30"));

    // a copy without settings files: nothing to take
    std::fs::remove_dir_all(&cfg).unwrap();
    assert_eq!(studio::take_settings(&dirs, &st.dir, &copy).unwrap_err().code, ErrorCode::NotFound);
}

/// The pack built and installed as a copy ("Ember run (Alpha's pack)"), not loaded; the pack's own profile without
/// settings, the copy with alpha.json and its .schema snapshot. -> (pack's profile, copy).
fn with_a_copy(dirs: &DataDirs, st: &studio::Studio) -> (String, String) {
    let built = studio::build(dirs, &st.dir, None, &mut NoProgress).unwrap();
    let req = pack::InstallRequest {
        source: kiln_manage::modpack::ModpackSource::Path { path: built.file.clone(), sha256: Some(built.sha256.clone()) },
        consent: true,
        allow_http: false,
        name: Some("Ember run (Alpha's pack)".into()),
        optional: BTreeMap::new(),
        activate: Some(false),
    };
    let copy = pack::install(dirs, None, &req, &mut NoProgress).unwrap().profile.id;
    let own = st.source.profile.clone();
    std::fs::remove_dir_all(dirs.profile(&own).join("config")).unwrap();
    let cfg = dirs.profile(&copy).join("config");
    put(&cfg, "alpha.json", br#"{ "range": 30, "smash": true }"#);
    put(&cfg, ".schema/alpha.json", br#"{ "format": 1, "source": "kiln", "file": "alpha.json", "id": "alpha", "mod": "alpha",
        "entries": [ { "path": "range", "type": "int", "default": 12 }, { "path": "smash", "type": "bool", "default": true } ] }"#);
    (own, copy)
}

/// Review of the profile-config lane: a settings file of the pack's profile that cannot be read cannot be kept first, so
/// it is never replaced. Taking the settings is refused before anything is written (it went on as if the file were not
/// there and wrote over it, with no copy kept).
#[cfg(unix)]
#[test]
fn take_settings_never_replaces_a_file_it_could_not_keep() {
    use std::os::unix::fs::PermissionsExt;
    let t = tmp("take-unreadable");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let (own, copy) = with_a_copy(&dirs, &st);
    put(&dirs.profile(&copy).join("config"), "beta/settings.ini", b"[Loot]\nchance = 9\n");
    let cfg = dirs.profile(&own).join("config");
    put(&cfg, "beta/settings.ini", b"[Loot]\nchance = 7\n");
    let locked = cfg.join("beta/settings.ini");
    std::fs::set_permissions(&locked, std::fs::Permissions::from_mode(0o000)).unwrap();
    if std::fs::read(&locked).is_ok() {
        // root reads it anyway: nothing to check here
        std::fs::set_permissions(&locked, std::fs::Permissions::from_mode(0o644)).unwrap();
        return;
    }
    let refused = studio::take_settings(&dirs, &st.dir, &copy);
    std::fs::set_permissions(&locked, std::fs::Permissions::from_mode(0o644)).unwrap();
    assert!(refused.is_err(), "refused: {refused:?}");
    assert_eq!(std::fs::read_to_string(&locked).unwrap(), "[Loot]\nchance = 7\n", "the file it could not read stays");
    assert!(!cfg.join("alpha.json").exists(), "nothing was written before the refusal");
    let takes = std::fs::read_dir(dirs.backups()).into_iter().flatten().flatten()
        .filter(|e| e.file_name().to_string_lossy().starts_with("studio-settings-")).count();
    assert_eq!(takes, 0, "no backup folder of a take that did not happen");
}

/// Review of the profile-config lane: the pack's own profile is gone (deleted after the pack was made). Taking a copy's
/// settings is refused and makes no config folder for a profile that does not exist (it wrote profiles/<id>/config/).
#[test]
fn take_settings_refuses_when_the_packs_profile_is_gone() {
    let t = tmp("take-gone");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let (own, copy) = with_a_copy(&dirs, &st);
    std::fs::remove_dir_all(dirs.profile(&own)).unwrap();
    assert_eq!(studio::take_settings(&dirs, &st.dir, &copy).unwrap_err().code, ErrorCode::NotFound);
    assert!(!dirs.profile(&own).exists(), "no folder for the profile that is gone");
}

/// Review of the profile-config lane: a file the pack's profile already has the same still gets the copy's .schema
/// snapshot when it has none, so Capture knows the mod's defaults (it offered every key as differing).
#[test]
fn take_settings_brings_the_snapshot_of_a_file_that_was_already_the_same() {
    let t = tmp("take-same");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let (own, copy) = with_a_copy(&dirs, &st);
    put(&dirs.profile(&own).join("config"), "alpha.json", br#"{ "range": 30, "smash": true }"#);
    let taken = studio::take_settings(&dirs, &st.dir, &copy).unwrap();
    assert!(taken.kept.is_none(), "nothing differed");
    let r = studio::capture_report(&dirs, &st.dir, None).unwrap();
    let alpha = r.files.iter().find(|f| f.path == "alpha.json").unwrap();
    assert!(alpha.defaults, "the copy's .schema snapshot came along");
    assert_eq!(alpha.keys.iter().map(|k| k.key.as_str()).collect::<Vec<_>>(), ["range"], "smash is at its default: not offered");
}

#[cfg(unix)]
#[test]
fn take_settings_checks_settings_and_schema_directories_before_writing() {
    let t = tmp("take-linked");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let (own, copy) = with_a_copy(&dirs, &st);
    let cfg = dirs.profile(&own).join("config");
    let other = t.0.join("other");
    std::fs::create_dir(&other).unwrap();
    std::fs::create_dir(&cfg).unwrap();
    std::os::unix::fs::symlink(&other, cfg.join(".schema")).unwrap();
    assert_eq!(studio::take_settings(&dirs, &st.dir, &copy).unwrap_err().code, ErrorCode::Refused);
    assert!(!cfg.join("alpha.json").exists());
    assert!(std::fs::read_dir(&other).unwrap().next().is_none());
}

#[test]
fn capture_checks_the_profile_id_before_reading_settings() {
    let t = tmp("capture-invalid-profile");
    let dirs = DataDirs::at(t.0.join("data"));
    let mut st = studio_of(&dirs, &t.0);
    st.source.profile = "../other".to_owned();
    studio::write_source(&st.dir, &st.source).unwrap();
    assert!(studio::capture_report(&dirs, &st.dir, None).is_err());
}

/// Isolate peak RSS from other tests. The old take held both 24 MiB files in memory at once.
#[cfg(target_os = "linux")]
#[test]
fn take_settings_streams_large_private_files() {
    use std::os::unix::fs::PermissionsExt;
    const CHILD: &str = "KILN_STUDIO_STREAM_TEST_DATA";
    const SIZE: u64 = 24 * 1024 * 1024;
    if let Some(data) = std::env::var_os(CHILD) {
        let dirs = DataDirs::at(data);
        let source = PathBuf::from(std::env::var_os("KILN_STUDIO_STREAM_TEST_SOURCE").unwrap());
        let copy = std::env::var("KILN_STUDIO_STREAM_TEST_COPY").unwrap();
        let peak_kib = || {
            std::fs::read_to_string("/proc/self/status").unwrap().lines()
                .find_map(|s| s.strip_prefix("VmHWM:")).unwrap().split_whitespace().next().unwrap().parse::<u64>().unwrap()
        };
        let before = peak_kib();
        let result = studio::take_settings(&dirs, &source, &copy).unwrap();
        assert!(peak_kib() < before + 16 * 1024, "whole settings files stayed in memory");
        let kept = result.kept.unwrap().join("large.ini").metadata().unwrap();
        assert_eq!(kept.len(), SIZE);
        assert_eq!(kept.permissions().mode() & 0o777, 0o600);
        return;
    }
    let t = tmp("stream-settings");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let (own, copy) = with_a_copy(&dirs, &st);
    for (id, size) in [(&own, SIZE), (&copy, SIZE + 1)] {
        let cfg = dirs.profile(id).join("config");
        put(&cfg, "large.ini", b"");
        let file = std::fs::File::options().write(true).open(cfg.join("large.ini")).unwrap();
        file.set_permissions(std::fs::Permissions::from_mode(0o600)).unwrap();
        file.set_len(size).unwrap();
    }
    let child = std::process::Command::new(std::env::current_exe().unwrap())
        .args(["--exact", "take_settings_streams_large_private_files", "--nocapture"])
        .env(CHILD, &dirs.root).env("KILN_STUDIO_STREAM_TEST_SOURCE", &st.dir).env("KILN_STUDIO_STREAM_TEST_COPY", copy)
        .output().unwrap();
    assert!(child.status.success(), "{}", String::from_utf8_lossy(&child.stderr));
    let taken = dirs.profile(&own).join("config/large.ini").metadata().unwrap();
    assert_eq!(taken.len(), SIZE + 1);
    assert_eq!(taken.permissions().mode() & 0o777, 0o600);
}

/// A .kilnpack the creator built from their own Studio source, dropped on the launcher: the preview names the pack's own
/// profile and how it differs; "Update your profile from the pack" takes the file's mods after a copy of the profile;
/// an installed copy and another pack's file are refused.
#[test]
fn a_pack_file_of_your_own_pack_offers_your_own_profile() {
    let t = tmp("own-file");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let own = st.source.profile.clone();
    let built = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    let p = pack::inspect(&dirs, &built.file, Some(&built.sha256)).unwrap();
    let o = p.own.expect("the creator's own pack");
    assert_eq!((o.studio.as_str(), o.profile.as_str(), o.profile_name.as_str()), ("ember-run", own.as_str(), "Ember run"));
    assert!(o.differs.is_empty(), "{:?}", o.differs);

    // the profile drops beta after the build: the file's preview says so
    let mut prof = profile::get(&dirs, &own).unwrap();
    prof.mods.kiln.retain(|m| m.id != "beta");
    std::fs::write(dirs.profile(&own).join("config/alpha.json"), br#"{ "range": 44 }"#).unwrap();
    profile::save(&dirs, &prof).unwrap();
    let o = pack::inspect(&dirs, &built.file, None).unwrap().own.unwrap();
    assert_eq!(o.differs.iter().map(|d| (d.id.as_str(), d.profile.as_deref(), d.pack.as_deref(), d.name.as_str())).collect::<Vec<_>>(), [("beta", None, Some("1.0.0"), "Mod beta")]);

    let up = studio::update_own_from(&dirs, "ember-run", &built.file, Some(&built.sha256), &mut NoProgress).unwrap();
    assert_eq!(up.added, ["beta"]);
    assert!(up.updated.is_empty() && up.removed.is_empty() && up.left.is_empty());
    // beta was off in the profile the pack was built from: optional, off by default, so off again
    let kiln: Vec<(&str, bool)> = up.profile.mods.kiln.iter().map(|m| (m.id.as_str(), m.enabled)).collect();
    assert_eq!(kiln, [("alpha", true), ("beta", false)]);
    assert!(up.backup.join(profile::META).is_file() && up.backup.join("config/alpha.json").is_file());
    assert!(std::fs::read_to_string(dirs.profile(&own).join("config/alpha.json")).unwrap().contains("44"), "the settings stay the profile's");
    assert!(pack::inspect(&dirs, &built.file, None).unwrap().own.unwrap().differs.is_empty());

    // an installed copy is not the pack's own profile; another pack's file is not this pack's
    let copy = pack::install(&dirs, None, &pack::InstallRequest {
        source: kiln_manage::modpack::ModpackSource::Path { path: built.file.clone(), sha256: Some(built.sha256.clone()) },
        consent: true, allow_http: false, name: None, optional: BTreeMap::new(), activate: Some(false),
    }, &mut NoProgress).unwrap().profile.id;
    assert_eq!(pack::update_own(&dirs, &copy, &built.file, None, &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
    let other = studio::create(&dirs, &NewPack { name: "Other run".into(), from: None, id: None }).unwrap();
    assert!(pack::inspect(&dirs, &built.file, None).unwrap().own.is_some_and(|o| o.studio == "ember-run"));
    assert_eq!(studio::update_own_from(&dirs, &other.source.id, &built.file, None, &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
}

#[test]
fn a_local_pack_cannot_borrow_another_packs_crucible_reference() {
    let t = tmp("own-borrowed-reference");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let pack_id = "pck_studio";
    studio::record_pending(&st.dir, studio::Published { pack: pack_id.into(), ..Default::default() }).unwrap();
    let built = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    let mut index = pack::inspect(&dirs, &built.file, None).unwrap().index;
    index.crucible = Some(pack::CrucibleRef { pack: Some(pack_id.into()), version: None, slug: None, code: None });
    assert!(studio::own_of(&dirs, None, &index).unwrap().is_some());

    index.id = "some-other-pack".into();
    assert!(studio::own_of(&dirs, None, &index).unwrap().is_none());
}

/// A pack file names any pack it likes (its id, a Crucible reference): another creator's "Ember run" built on their PC,
/// with a mod this Library has never seen, is not the player's own pack, and Update your profile from the pack refuses
/// it. Its mods would come in without the install's "runs code from other people" question.
#[test]
fn a_pack_file_with_your_packs_id_and_mods_you_lack_is_not_yours() {
    let t = tmp("own-other");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let own = st.source.profile.clone();
    let before = profile::get(&dirs, &own).unwrap();
    // the friend's pack: the same name, so the same id, and a mod of their own
    let friend = DataDirs::at(t.0.join("friend"));
    let refs = import(&friend, &[kiln_mod(&t.0.join("f"), "alpha", "1.0.0"), kiln_mod(&t.0.join("f"), "delta", "1.0.0")]);
    let mut fp = profile::create(&friend, "Ember run", None).unwrap();
    fp.mods.kiln = vec![pm(&refs, "alpha", true), pm(&refs, "delta", true)];
    profile::save(&friend, &fp).unwrap();
    let fst = studio::create(&friend, &NewPack { name: "Ember run".into(), from: Some(fp.id.clone()), id: None }).unwrap();
    assert_eq!(fst.source.id, st.source.id);
    let theirs = studio::build(&friend, &fst.dir, None, &mut NoProgress).unwrap();

    let p = pack::inspect(&dirs, &theirs.file, Some(&theirs.sha256)).unwrap();
    assert!(p.own.is_none(), "{:?}", p.own);
    assert!(p.missing.iter().any(|m| m.id == "delta"));
    assert_eq!(studio::update_own_from(&dirs, "ember-run", &theirs.file, Some(&theirs.sha256), &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
    let after = profile::get(&dirs, &own).unwrap();
    assert_eq!((after.generation, after.mods), (before.generation, before.mods), "the profile is as it was");
    assert!(!library::list(&dirs, None).unwrap().iter().any(|e| e.id == "delta"), "nothing of the file came in");
}

/// A mod and its Kiln settings part ("settingsFor") in a pack: both go in, and the installed copy still pairs them, so
/// the other player's lists show one mod too.
#[test]
fn a_mod_and_its_settings_part_stay_a_pair_in_a_pack_made_and_installed_again() {
    let t = tmp("pair");
    let dirs = DataDirs::at(t.0.join("data"));
    let settings = t.0.join("src/alpha-controls");
    put(&settings, "kiln.mod.json", br#"{ "id": "alpha-controls", "name": "Mod alpha", "version": "1.0.0", "apiVersion": "0.2",
        "side": "client", "settingsFor": { "engine": "kiln", "id": "alpha" } }"#);
    let refs = import(&dirs, &[kiln_mod(&t.0, "alpha", "1.0.0"), settings]);
    let mut p = profile::create(&dirs, "Pair run", None).unwrap();
    p.mods.kiln = vec![pm(&refs, "alpha", true), pm(&refs, "alpha-controls", true)];
    profile::save(&dirs, &p).unwrap();
    let st = studio::create(&dirs, &NewPack { name: "Pair run".into(), from: Some(p.id.clone()), id: None }).unwrap();
    let built = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    let mut packed: Vec<&str> = built.index.mods.iter().map(|m| m.id.as_str()).collect();
    packed.sort_unstable();
    assert_eq!(packed, ["alpha", "alpha-controls"]);

    // "You made this pack": both parts gone are one line, the mod's; any other difference of the settings part has its
    // own, which names the mod it belongs to
    let own = |mods: Vec<ProfileMod>| {
        let mut now = profile::get(&dirs, &p.id).unwrap();
        now.mods.kiln = mods;
        profile::save(&dirs, &now).unwrap();
        let differs = studio::own_of(&dirs, None, &built.index).unwrap().expect("the creator's own pack").differs;
        differs.into_iter().map(|d| format!("{} {} {} {}", d.id, d.profile.as_deref().unwrap_or("-"), d.pack.as_deref().unwrap_or("-"),
            d.settings_for.map_or(String::new(), |s| format!("for {}", s.id)))).collect::<Vec<_>>()
    };
    let newer = t.0.join("src/alpha-controls-2");
    put(&newer, "kiln.mod.json", br#"{ "id": "alpha-controls", "name": "Mod alpha", "version": "1.1.0", "apiVersion": "0.2",
        "side": "client", "settingsFor": { "engine": "kiln", "id": "alpha" } }"#);
    let next = import(&dirs, &[kiln_mod(&t.0, "alpha", "2.0.0"), newer]);
    assert_eq!(own(vec![]), ["alpha - 1.0.0 "]);
    assert_eq!(own(vec![pm(&refs, "alpha", true)]), ["alpha-controls - 1.0.0 for alpha"]);
    assert_eq!(own(vec![pm(&next, "alpha", true), pm(&next, "alpha-controls", true)]), ["alpha 2.0.0 1.0.0 ", "alpha-controls 1.1.0 1.0.0 for alpha"]);
    assert_eq!(own(vec![pm(&next, "alpha", true)]), ["alpha 2.0.0 1.0.0 ", "alpha-controls - 1.0.0 for alpha"]);
    assert!(own(vec![pm(&refs, "alpha", true), pm(&refs, "alpha-controls", true)]).is_empty());

    let friend = DataDirs::at(t.0.join("friend"));
    let req = pack::InstallRequest { source: ModpackSource::Path { path: built.file.clone(), sha256: Some(built.sha256.clone()) },
        consent: true, allow_http: false, name: None, optional: Default::default(), activate: None };
    let parts = |p: &profile::Profile| {
        let mut v: Vec<(String, bool)> = p.mods.kiln.iter().filter(|m| m.id.starts_with("alpha")).map(|m| (m.id.clone(), m.enabled)).collect();
        v.sort();
        v
    };
    let paired = || {
        let all = library::list(&friend, None).unwrap(); // the launcher's own call: pairs are linked across every kind
        let of = |id: &str| {
            let entry: Vec<_> = all.iter().filter(|e| e.id == id).collect();
            assert_eq!(entry.len(), 1, "{id}");
            entry[0].versions[0].companion.as_ref().map(|c| c.id.clone())
        };
        (of("alpha"), of("alpha-controls"))
    };
    let both = vec![("alpha".to_string(), true), ("alpha-controls".to_string(), true)];
    let done = pack::install(&friend, None, &req, &mut NoProgress).unwrap_or_else(|e| panic!("{e:?}"));
    assert_eq!(parts(&done.profile), both);
    assert_eq!(paired(), (Some("alpha-controls".to_string()), Some("alpha".to_string())));
    // installed again: another instance with both parts, and the Library still holds each once, still paired
    let again = pack::install(&friend, None, &req, &mut NoProgress).unwrap_or_else(|e| panic!("{e:?}"));
    assert_ne!(again.profile.id, done.profile.id);
    assert_eq!(parts(&again.profile), both);
    assert_eq!(paired(), (Some("alpha-controls".to_string()), Some("alpha".to_string())));
}

/// The creator takes only the settings part out of the pack: it stays out when the pack is saved, opened again, changed,
/// made and installed, and comes back only when the creator adds it.
#[test]
fn a_settings_part_taken_out_of_a_pack_stays_out() {
    let t = tmp("halfpair");
    let dirs = DataDirs::at(t.0.join("data"));
    let settings = t.0.join("src/alpha-controls");
    put(&settings, "kiln.mod.json", br#"{ "id": "alpha-controls", "name": "Mod alpha", "version": "1.0.0", "apiVersion": "0.2",
        "side": "client", "settingsFor": { "engine": "kiln", "id": "alpha" } }"#);
    let refs = import(&dirs, &[kiln_mod(&t.0, "alpha", "1.0.0"), settings]);
    let mut p = profile::create(&dirs, "Half", None).unwrap();
    p.mods.kiln = vec![pm(&refs, "alpha", true), pm(&refs, "alpha-controls", true)];
    profile::save(&dirs, &p).unwrap();
    let st = studio::create(&dirs, &NewPack { name: "Half".into(), from: Some(p.id.clone()), id: None }).unwrap();
    let optional = studio::ModChoice { dep: Dep::Optional, default: Some(true), env: None };
    let mut src = st.source.clone();
    src.mods = [("alpha".to_string(), optional.clone()), ("alpha-controls".to_string(), optional.clone())].into();
    studio::save(&dirs, &st.dir, src).unwrap();

    // Remove settings only: the profile's entry and the pack's choice go
    let mut now = profile::get(&dirs, &p.id).unwrap();
    now.mods.kiln.retain(|m| m.id != "alpha-controls");
    profile::save(&dirs, &now).unwrap();
    let opened = studio::open(&dirs, &st.dir).unwrap();
    let mut src = opened.source.clone();
    src.description = Some("Without the settings.".into());
    let saved = studio::save(&dirs, &st.dir, src).unwrap();
    let ids = |mods: &[studio::StudioMod]| mods.iter().map(|m| (m.id.clone(), m.dep)).collect::<Vec<_>>();
    assert_eq!(ids(&saved.mods), [("alpha".to_string(), Dep::Optional)]);
    assert_eq!(saved.source.mods.keys().collect::<Vec<_>>(), ["alpha"]);
    assert_eq!(ids(&studio::open(&dirs, &st.dir).unwrap().mods), ids(&saved.mods));

    let built = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    assert_eq!(built.index.mods.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["alpha"]);
    let install = |dirs: &DataDirs, built: &pack::BuiltPack| {
        let req = pack::InstallRequest { source: ModpackSource::Path { path: built.file.clone(), sha256: Some(built.sha256.clone()) },
            consent: true, allow_http: false, name: None, optional: Default::default(), activate: None };
        let mut v: Vec<String> = pack::install(dirs, None, &req, &mut NoProgress).unwrap_or_else(|e| panic!("{e:?}")).profile.mods.kiln.iter()
            .filter(|m| m.id.starts_with("alpha")).map(|m| m.id.clone()).collect();
        v.sort();
        v
    };
    assert_eq!(install(&DataDirs::at(t.0.join("friend")), &built), ["alpha"]);
    // also for a player who has the settings part in the Library: the pack's word counts, not the pair
    assert_eq!(install(&dirs, &built), ["alpha"]);

    // Include again
    let mut now = profile::get(&dirs, &p.id).unwrap();
    now.mods.kiln.push(pm(&refs, "alpha-controls", true));
    profile::save(&dirs, &now).unwrap();
    let mut built = studio::build(&dirs, &st.dir, None, &mut NoProgress).unwrap();
    built.index.mods.sort_by(|a, b| a.id.cmp(&b.id));
    assert_eq!(built.index.mods.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["alpha", "alpha-controls"]);
}

/// Two writers of one kiln-pack.json at once (a publish recording where it stands while the test instance is recorded, or
/// the creator saves): each keeps what the other wrote, and neither fails on the other's temporary file.
#[test]
fn two_writers_of_one_pack_source_keep_each_others_fields() {
    let t = tmp("two-writers");
    let dirs = DataDirs::at(t.0.join("data"));
    let st = studio_of(&dirs, &t.0);
    let dir = st.dir.clone();
    let rounds = 150;
    std::thread::scope(|scope| {
        let tests = scope.spawn(|| {
            (0..rounds).map(|i| studio::record_test(&dir, Some(format!("test-{i}"))).err()).find_map(|e| e)
        });
        let pending = scope.spawn(|| {
            (0..rounds).map(|i| studio::record_pending(&dir, studio::Published { pack: format!("pck_{i}"), ..Default::default() }).err()).find_map(|e| e)
        });
        assert_eq!(tests.join().unwrap().map(|e| e.message), None, "recording the test instance failed");
        assert_eq!(pending.join().unwrap().map(|e| e.message), None, "recording the publish failed");
    });
    let s = studio::read_source(&dir).unwrap();
    assert_eq!(s.test_profile.as_deref(), Some(format!("test-{}", rounds - 1).as_str()), "the test instance's last record was lost");
    assert_eq!(s.published.map(|p| p.pack), Some(format!("pck_{}", rounds - 1)), "the publish's last record was lost");
}

#[cfg(unix)]
#[test]
fn review_pack_init_preserves_an_existing_source_link() {
    let t = tmp("init-link");
    let dirs = DataDirs::at(t.0.join("data"));
    let dir = t.0.join("pack");
    std::fs::create_dir_all(&dir).unwrap();
    let path = dir.join(studio::SOURCE_FILE);
    std::os::unix::fs::symlink(dir.join("missing"), &path).unwrap();
    let result = studio::init(&dirs, &dir, &NewPack { name: "Existing".into(), from: None, id: None });
    assert!(result.is_err());
    assert!(path.is_symlink());
}

/// A new pack source that fails part way (here its layer folder cannot be made) leaves no kiln-pack.json behind: the
/// folder can hold a pack again, and no pack is listed that names the empty profile made for it and then deleted.
#[test]
fn a_pack_that_fails_to_start_leaves_no_source_behind() {
    let t = tmp("init-fails");
    let dirs = DataDirs::at(t.0.join("data"));
    let dir = t.0.join("my-pack");
    put(&dir, "layer", b"a file where the layer folder goes");
    let before: Vec<String> = profile::list(&dirs).unwrap().into_iter().map(|p| p.id).collect();
    assert!(studio::init(&dirs, &dir, &NewPack { name: "Half made".into(), from: None, id: None }).is_err());
    assert!(!dir.join(studio::SOURCE_FILE).exists(), "kiln-pack.json stayed, naming a profile that was deleted");
    assert_eq!(profile::list(&dirs).unwrap().into_iter().map(|p| p.id).collect::<Vec<_>>(), before, "the empty profile made for it stayed");
    assert_eq!(std::fs::read(dir.join("layer")).unwrap(), b"a file where the layer folder goes", "the folder's own file stays");
}
