//! A mod that needs a newer Kiln than the one that cooked it (0.2.0-dev.33.28): the launcher's cook from start to end
//! (kiln_manage::cook::cook_due) with stand-in cook tools of a named Kiln version (a made-up checkout: its VERSION says
//! which). A record from before the version was kept is one of an older Kiln. Needs python3, as the cook does.
#![cfg(all(feature = "zip", feature = "cooktools"))]

use kiln_manage::cook;
use kiln_manage::cooktools::Locate;
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use serde_json::{Value, json};
use sha2::Digest;
use std::io::Write;
use std::path::{Path, PathBuf};

const OLD: &str = "0.2.0-dev.33.27";
const NEW: &str = "0.2.0-dev.33.28";
const NEEDS_NEW: &str = ">=0.2.0-dev.33.28";

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = kiln_manage::util::make_tree_writable(&self.0);
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn scratch(name: &str) -> Scratch {
    let s = Scratch(std::env::temp_dir().join(format!("km-cook-newer-{name}-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&s.0);
    std::fs::create_dir_all(&s.0).unwrap();
    s
}

fn put(path: PathBuf, text: &str) {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    std::fs::write(path, text).unwrap();
}

/// What the stand-in's modelcook does: one cooked file that says which Kiln's tools made it, and its receipt.
const STAND_IN: &str = r#"import hashlib, json, os, pathlib, sys
args = sys.argv[1:]
if '--check' in args:
    sys.exit(1)
recipe = pathlib.Path(args[args.index('recipe') + 1])
mod = recipe.parent.parent
version = (pathlib.Path(__file__).resolve().parents[2] / 'VERSION').read_text().strip()
out = mod / 'assets' / 'cooked'
out.mkdir(parents=True, exist_ok=True)
data = ('cooked by ' + version).encode()
(out / 'horse.blob').write_bytes(data)
if '--game' in args and os.environ.get('KILN_COOK_RECEIPT') == '1':
    receipts = pathlib.Path(args[args.index('--game') + 1]) / 'kiln' / 'state' / 'cook-receipts'
    receipts.mkdir(parents=True, exist_ok=True)
    (receipts / (mod.name + '.json')).write_text(json.dumps({'format': 1, 'tool': 'modelcook', 'mod': str(mod),
        'recipe': 'assets/cook.json', 'files': {'cooked/horse.blob': hashlib.sha256(data).hexdigest()}}))
print('ok: 1 file(s)')
"#;

/// A checkout of Kiln `version` whose cook tools are the stand-in (the files cooktools::locate asks a checkout for).
fn tools(root: &Path, version: &str) -> Locate {
    let repo = root.join(format!("kiln-{version}"));
    put(repo.join("VERSION"), &format!("{version}\n"));
    put(repo.join("tools/modelcook/modelcook.py"), STAND_IN);
    for script in ["tools/impact/impact.py", "tools/soundcook/soundcook.py", "tools/animcook/animcook.py"] {
        put(repo.join(script), "");
    }
    put(repo.join("tools/kfc/kfc/__init__.py"), "");
    put(repo.join("tools/kfc/kfc/archive.py"), "def zstd_backend():\n    return 'stdlib'\n");
    Locate { repo: Some(repo), path: std::env::var_os("PATH"), ..Locate::default() }
}

/// Whether the stand-in can run here (a python3 the cook tools accept).
fn runs(locate: &Locate) -> bool {
    match kiln_manage::cooktools::locate(locate) {
        Ok(_) => true,
        Err(e) => {
            eprintln!("skipped: no Python for the cook tools here: {}", e.message);
            false
        }
    }
}

fn game(root: &Path) -> GameInstall {
    let path = root.join("game");
    std::fs::create_dir_all(path.join("kiln/state")).unwrap();
    GameInstall { id: "g-newer".into(), kind: GameKind::Client, path, exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID, library: None,
        platform: Platform::Proton, prefix: None, build_id: Some("100".into()), exe_sha256: None, steam_flavor: None,
        path_mode: PathMode::Copy, source: "manual".into() }
}

/// The install receipt: the Kiln the game has.
fn installed(game: &GameInstall, version: &str) {
    put(game.path.join("kiln/.install.json"), &json!({ "format": 1, "installId": "i", "installed": "2026-12-23T00:00:00Z",
        "runtime": { "version": version }, "side": "client", "files": [] }).to_string());
}

fn manifest(id: &str, floor: Option<&str>) -> String {
    let mut m = json!({ "id": id, "name": format!("{id} name"), "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" });
    if let Some(f) = floor {
        m["dependencies"] = json!({ "kiln": f });
    }
    m.to_string()
}

const RECIPE: &str = r#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#;

/// Folder mods of the game's profile, each with a recipe: `(id, the Kiln its manifest asks for)`.
fn mods(game: &GameInstall, mods: &[(&str, Option<&str>)]) {
    let mut entries = Vec::new();
    for (id, floor) in mods {
        let folder = game.path.join("kiln/profiles/p/kiln").join(id);
        put(folder.join("kiln.mod.json"), &manifest(id, *floor));
        put(folder.join("assets/cook.json"), RECIPE);
        entries.push(json!({ "id": id, "path": format!("profiles/p/kiln/{id}"), "enabled": true }));
    }
    put(game.path.join("kiln/profile.json"), &json!({ "format": 1, "id": "p", "generation": 1, "mods": { "kiln": entries } }).to_string());
}

fn folder(game: &GameInstall, id: &str) -> PathBuf {
    game.path.join("kiln/profiles/p/kiln").join(id)
}

fn blob(game: &GameInstall, id: &str) -> Option<String> {
    std::fs::read_to_string(folder(game, id).join("assets/cooked/horse.blob")).ok()
}

/// What a cook that ended well left: the files, their receipt, and the record. `by`: the Kiln the record names (None: what
/// a launcher from before 0.2.0-dev.33.28 wrote, which names none).
fn cooked_by(game: &GameInstall, id: &str, folder: &Path, identity: Option<String>, by: Option<&str>) {
    let bytes = format!("cooked by {}", by.unwrap_or(OLD)).into_bytes();
    std::fs::create_dir_all(folder.join("assets/cooked")).unwrap();
    std::fs::write(folder.join("assets/cooked/horse.blob"), &bytes).unwrap();
    put(cook::receipts_dir(&game.path).join(format!("{id}.json")), &json!({ "format": 1, "tool": "modelcook", "mod": folder, "recipe": "assets/cook.json",
        "files": { "cooked/horse.blob": kiln_manage::hash::hex(&sha2::Sha256::digest(&bytes)) } }).to_string());
    let file = game.path.join("kiln/state/cooked.json");
    let mut state: Value = std::fs::read(&file).ok().and_then(|b| serde_json::from_slice(&b).ok()).unwrap_or_else(|| json!({ "format": 1, "mods": {} }));
    let identity = identity.unwrap_or_else(|| kiln_manage::hash::mod_identity(folder).unwrap());
    state["mods"][id] = json!({ "identity": identity, "gameBuild": "steam:100", "at": "2026-12-22T10:00:00Z", "ok": true, "files": true });
    if let Some(by) = by {
        state["mods"][id]["kiln"] = json!(by);
    }
    put(file, &state.to_string());
}

fn record(game: &GameInstall, id: &str) -> Value {
    let state: Value = serde_json::from_slice(&std::fs::read(game.path.join("kiln/state/cooked.json")).unwrap()).unwrap();
    state["mods"][id].clone()
}

/// (mod, why it is cooked) of Play's plan; "" for one that is not.
fn due(game: &GameInstall) -> Vec<(String, String)> {
    cook::plan(game).unwrap().into_iter()
        .map(|j| (j.id, serde_json::to_value(j.reason).unwrap().as_str().unwrap_or("").to_owned())).collect()
}

fn pairs(of: &[(&str, &str)]) -> Vec<(String, String)> {
    of.iter().map(|(a, b)| (a.to_string(), b.to_string())).collect()
}

/// Play's cook. -> (mod, ended well, why not) of each mod it was about.
fn play(root: &Path, game: &GameInstall, locate: &Locate, only: Option<&str>) -> Vec<(String, bool, String)> {
    let dirs = DataDirs::at(root.join("data"));
    let run = cook::cook_due(&dirs, game, only, locate, &mut |_, _, _, _| {}, &|| false).unwrap();
    run.mods.into_iter().map(|m| (m.id, m.ok, m.error.unwrap_or_default())).collect()
}

fn ids(run: &[(String, bool, String)]) -> Vec<(&str, bool)> {
    run.iter().map(|(id, ok, _)| (id.as_str(), *ok)).collect()
}

/// The player's story: a horse that needs 33.28, cooked by the 33.27 launcher; then the update.
#[test]
fn a_mod_cooked_by_an_older_kiln_than_it_asks_for_is_cooked_again_once() {
    let s = scratch("story");
    let (old, new, newer) = (tools(&s.0, OLD), tools(&s.0, NEW), tools(&s.0, "0.2.0-dev.33.29"));
    if !runs(&new) {
        return;
    }
    let game = game(&s.0);
    installed(&game, OLD);
    // the horse, a mod that asks for no Kiln, and one that asks for an older one: all cooked by the 33.27 launcher
    mods(&game, &[("horse", Some(NEEDS_NEW)), ("nofloor", None), ("oldfloor", Some(">=0.2.0-dev.33.25"))]);
    for id in ["horse", "nofloor", "oldfloor"] {
        cooked_by(&game, id, &folder(&game, id), None, None);
    }

    // the player updates Kiln (the launcher too): the horse alone is cooked again, and the record names the tools
    installed(&game, NEW);
    assert_eq!(due(&game), pairs(&[("horse", "newerKiln"), ("nofloor", ""), ("oldfloor", "")]));
    let run = play(&s.0, &game, &new, None);
    assert_eq!(ids(&run), [("horse", true)], "{run:?}");
    assert_eq!(blob(&game, "horse").as_deref(), Some("cooked by 0.2.0-dev.33.28"));
    assert_eq!(record(&game, "horse")["kiln"], NEW);
    assert_eq!(blob(&game, "nofloor").as_deref(), Some("cooked by 0.2.0-dev.33.27"));
    assert_eq!(due(&game), pairs(&[("horse", ""), ("nofloor", ""), ("oldfloor", "")]));
    assert!(play(&s.0, &game, &new, None).is_empty());

    // the same floor and a newer Kiln: not cooked again
    installed(&game, "0.2.0-dev.33.29");
    assert_eq!(due(&game), pairs(&[("horse", ""), ("nofloor", ""), ("oldfloor", "")]));
    assert!(play(&s.0, &game, &newer, None).is_empty());
    assert_eq!(blob(&game, "horse").as_deref(), Some("cooked by 0.2.0-dev.33.28"));

    // an older launcher again (a roll back): nothing is due
    installed(&game, NEW);
    assert!(play(&s.0, &game, &old, None).is_empty());
}

/// From 0.2 to 1.0 and on: a mod that asks for a beta waits on 33.28 and is cooked with that beta, one that asks for the
/// next beta waits on this one. A 0.2 floor that 33.28 cooked for costs no cook, by a beta or by the release after it.
#[test]
fn a_beta_is_waited_for_and_a_floor_below_it_costs_no_cook() {
    let s = scratch("beta");
    let [new, beta1, beta2, release] = [NEW, "1.0.0-beta.1", "1.0.0-beta.2", "1.0.0"].map(|v| tools(&s.0, v));
    if !runs(&new) {
        return;
    }
    let game = game(&s.0);
    installed(&game, NEW);
    mods(&game, &[("horse", Some(NEEDS_NEW)), ("lift", Some(">=1.0.0-beta.1")), ("moon", Some(">=1.0.0-beta.2")), ("plain", Some(">=1.0"))]);
    let run = play(&s.0, &game, &new, None);
    assert_eq!(ids(&run), [("horse", true), ("lift", false), ("moon", false), ("plain", false)], "{run:?}");
    assert!(run[1].2.contains(">=1.0.0-beta.1") && run[1].2.contains(NEW) && run[1].2.contains("update Kiln first"), "{}", run[1].2);

    installed(&game, "1.0.0-beta.1");
    assert_eq!(due(&game).remove(0), ("horse".to_string(), String::new()));
    let run = play(&s.0, &game, &beta1, None);
    assert_eq!(ids(&run), [("lift", true), ("moon", false), ("plain", true)], "{run:?}");
    assert_eq!(blob(&game, "lift").as_deref(), Some("cooked by 1.0.0-beta.1"));

    installed(&game, "1.0.0-beta.2");
    assert_eq!(ids(&play(&s.0, &game, &beta2, None)), [("moon", true)]);
    installed(&game, "1.0.0");
    assert_eq!(due(&game), pairs(&[("horse", ""), ("lift", ""), ("moon", ""), ("plain", "")]));
    assert!(play(&s.0, &game, &release, None).is_empty());
    assert_eq!(blob(&game, "horse").as_deref(), Some("cooked by 0.2.0-dev.33.28"));
}

/// A mod above the installed Kiln waits for the update: not cooked, and the player is told why.
#[test]
fn a_mod_above_the_installed_kiln_waits_for_the_update() {
    let s = scratch("waits");
    let new = tools(&s.0, NEW);
    if !runs(&new) {
        return;
    }
    let game = game(&s.0);
    installed(&game, OLD);
    mods(&game, &[("horse", Some(NEEDS_NEW)), ("nofloor", None)]);
    let run = play(&s.0, &game, &new, None);
    assert_eq!(ids(&run), [("horse", false), ("nofloor", true)], "{run:?}");
    let why = &run[0].2;
    assert!(why.contains(NEEDS_NEW) && why.contains(OLD) && why.contains("update Kiln first"), "{why}");
    assert_eq!(blob(&game, "horse"), None);
    // Doctor names no failed cook ("Cook again" cannot help here): the mod waits, and the notice above says for what
    assert_eq!(doctor_cook(&s.0, &game), None);

    installed(&game, NEW);
    assert_eq!(ids(&play(&s.0, &game, &new, None)), [("horse", true)]);
    assert_eq!(due(&game), pairs(&[("horse", ""), ("nofloor", "")]));
}

/// The mods Doctor names as not cooked.
fn doctor_cook(root: &Path, game: &GameInstall) -> Option<String> {
    use kiln_manage::doctor;
    let dirs = DataDirs::at(root.join("data"));
    doctor::scan(&doctor::ScanInput { dirs: &dirs, install: game, roots: Some(&[]), install_state: None, steam_prefers_system32: None })
        .findings.into_iter().find(|f| f.id == "mod-cook").map(|f| f.args["mods"].clone())
}

/// A mod cooked before that waits now (the game was updated, its Kiln is old): its cooked files, their receipt and so
/// what the game loads stay as they are at every start, and the cook after the update makes them new.
#[test]
fn a_mod_that_waits_keeps_the_files_it_has() {
    let s = scratch("keeps");
    let new = tools(&s.0, NEW);
    if !runs(&new) {
        return;
    }
    let mut game = game(&s.0);
    installed(&game, OLD);
    mods(&game, &[("horse", Some(NEEDS_NEW)), ("oldfloor", Some(">=0.2.0-dev.33.9"))]);
    cooked_by(&game, "horse", &folder(&game, "horse"), None, None);
    cooked_by(&game, "oldfloor", &folder(&game, "oldfloor"), None, None);
    game.build_id = Some("101".into());
    // a floor of 33.9 is below 33.27 (numbers, not text)
    assert_eq!(ids(&play(&s.0, &game, &new, None)), [("horse", false), ("oldfloor", true)]);
    for _ in 0..2 {
        assert_eq!(ids(&play(&s.0, &game, &new, None)), [("horse", false)]);
        assert_eq!(blob(&game, "horse").as_deref(), Some("cooked by 0.2.0-dev.33.27"));
        assert_eq!(cook::check_receipts(&game.path, &folder(&game, "horse")), (1, true));
    }
    installed(&game, NEW);
    assert_eq!(ids(&play(&s.0, &game, &new, None)), [("horse", true)]);
    assert_eq!(blob(&game, "horse").as_deref(), Some("cooked by 0.2.0-dev.33.28"));
    assert!(play(&s.0, &game, &new, None).is_empty());
}

/// An older launcher reads the new record, cooks another mod and writes the file back without the versions: the mod is
/// cooked again once by the newer one, no other mod is.
#[test]
fn an_older_launcher_that_writes_the_record_back_costs_one_cook() {
    let s = scratch("back");
    let new = tools(&s.0, NEW);
    if !runs(&new) {
        return;
    }
    let game = game(&s.0);
    installed(&game, NEW);
    mods(&game, &[("horse", Some(NEEDS_NEW)), ("nofloor", None), ("oldfloor", Some(">=0.2.0-dev.33.27"))]);
    assert_eq!(play(&s.0, &game, &new, None).len(), 3);
    assert!(play(&s.0, &game, &new, None).is_empty());
    let file = game.path.join("kiln/state/cooked.json");
    let mut state: Value = serde_json::from_slice(&std::fs::read(&file).unwrap()).unwrap();
    for (_, m) in state["mods"].as_object_mut().unwrap() {
        assert_eq!(m.as_object_mut().unwrap().remove("kiln"), Some(json!(NEW)));
    }
    put(file, &state.to_string());
    assert_eq!(ids(&play(&s.0, &game, &new, None)), [("horse", true)]);
    assert!(play(&s.0, &game, &new, None).is_empty());
}

/// Local test builds (VERSION with build metadata, as the owner's test packages are stamped).
#[test]
fn a_local_test_build_counts_as_what_it_is_stamped() {
    let s = scratch("local");
    let after = "0.2.0-dev.33.28.local+20261223.abc1234";
    let test_after = tools(&s.0, after);
    if !runs(&test_after) {
        return;
    }
    let game = game(&s.0);
    installed(&game, after);
    mods(&game, &[("horse", Some(NEEDS_NEW))]);
    cooked_by(&game, "horse", &folder(&game, "horse"), None, Some("0.2.0-dev.33.27.local+20261223.ee07f6f"));
    assert_eq!(due(&game), pairs(&[("horse", "newerKiln")]));
    assert_eq!(ids(&play(&s.0, &game, &test_after, None)), [("horse", true)]);
    assert_eq!(record(&game, "horse")["kiln"], after);
    assert_eq!(due(&game), pairs(&[("horse", "")]));
}

/// A `.kiln` package says what it asks for in its own manifest: the same rule.
#[test]
fn a_package_follows_the_same_rule() {
    let s = scratch("package");
    let new = tools(&s.0, NEW);
    if !runs(&new) {
        return;
    }
    let game = game(&s.0);
    installed(&game, NEW);
    let package = game.path.join("kiln/profiles/p/kiln/horse.kiln");
    std::fs::create_dir_all(package.parent().unwrap()).unwrap();
    let mut z = zip::ZipWriter::new(std::fs::File::create(&package).unwrap());
    for (name, data) in [("kiln.mod.json", manifest("horse", Some(NEEDS_NEW))), ("M.dll", "x".into()), ("assets/cook.json", RECIPE.into())] {
        z.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(data.as_bytes()).unwrap();
    }
    z.finish().unwrap();
    put(game.path.join("kiln/profile.json"), &json!({ "format": 1, "id": "p", "generation": 1,
        "mods": { "kiln": [{ "id": "horse", "path": "profiles/p/kiln/horse.kiln", "enabled": true }] } }).to_string());

    // as the 33.27 launcher left it: cooked, without a version
    assert_eq!(due(&game), pairs(&[("horse", "notCooked")]));
    let cooked_in = cook::package_folder(&game, &package).unwrap();
    cooked_by(&game, "horse", &cooked_in, Some(kiln_manage::mod_package::logical_hash(&package).unwrap()), None);
    assert_eq!(due(&game), pairs(&[("horse", "newerKiln")]));
    assert_eq!(ids(&play(&s.0, &game, &new, None)), [("horse", true)]);
    assert_eq!(std::fs::read_to_string(cooked_in.join("assets/cooked/horse.blob")).unwrap(), format!("cooked by {NEW}"));
    assert_eq!(due(&game), pairs(&[("horse", "")]));
}
