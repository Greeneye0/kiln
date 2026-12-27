//! The background cook (kiln_manage::cook_ahead): a mod is cooked when it is installed, and the cook gives way to
//! whoever comes. With stand-in cook tools (a made-up checkout of this Kiln) that wait while a test holds them, say no
//! when told to, and write down each run. Needs python3, as the cook does.
#![cfg(all(feature = "zip", feature = "cooktools"))]

use kiln_manage::cook;
use kiln_manage::cook_ahead::{Ahead, Round, Stop};
use kiln_manage::cooktools::Locate;
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use kiln_manage::{give_way, state};
use serde_json::{Value, json};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, Instant};

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = kiln_manage::util::make_tree_writable(&self.0);
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn put(path: PathBuf, text: &str) {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    std::fs::write(path, text).unwrap();
}

/// What the stand-in's modelcook does: half a cooked file at once, then it waits while `<root>/ctl/<mod>.hold` is
/// there, then the cooked file and its receipt (or a refusal with `<mod>.fail`). Each run is a file in `ctl/runs`:
/// two that start at once would lose a line of a shared one on Windows.
const STAND_IN: &str = r#"import hashlib, json, os, pathlib, sys, time
args = sys.argv[1:]
if '--check' in args:
    sys.exit(1)
recipe = pathlib.Path(args[args.index('recipe') + 1])
mod = recipe.parent.parent
game = pathlib.Path(args[args.index('--game') + 1])
ctl = game.parent / 'ctl'
ctl.mkdir(exist_ok=True)
(ctl / 'runs').mkdir(exist_ok=True)
(ctl / 'runs' / f'{time.time_ns():020}-{os.getpid()}-{mod.name}').write_text('')
out = mod / 'assets' / 'cooked'
out.mkdir(parents=True, exist_ok=True)
(out / 'horse.blob').write_bytes(b'half')
if (ctl / (mod.name + '.helper')).exists():
    # a helper of the tool, with a file of the cook open until it ends
    import subprocess
    helper = subprocess.Popen([sys.executable, '-c', 'import sys, time; f = open(sys.argv[1], "wb"); f.write(b"x" * 100); f.flush(); print("open", flush=True); time.sleep(600)',
        str(out / 'helper.blob')], stdout=subprocess.PIPE)
    helper.stdout.readline()
(ctl / (mod.name + '.started')).write_text('x')
until = time.time() + 60
while (ctl / (mod.name + '.hold')).exists() and time.time() < until:
    time.sleep(0.05)
if (ctl / (mod.name + '.fail')).exists():
    print('error: the stand-in says no')
    sys.exit(1)
if (ctl / (mod.name + '.spoil')).exists():
    # its receipt names other bytes than are there: due again although it was cooked
    spoiled = b'x'
else:
    spoiled = b''
data = ('cooked ' + mod.name + ' ' + (mod / 'data.txt').read_text()).encode()
(out / 'horse.blob').write_bytes(data)
if os.environ.get('KILN_COOK_RECEIPT') == '1':
    receipts = game / 'kiln' / 'state' / 'cook-receipts'
    receipts.mkdir(parents=True, exist_ok=True)
    (receipts / (mod.name + '.json')).write_text(json.dumps({'format': 1, 'tool': 'modelcook', 'mod': str(mod),
        'recipe': 'assets/cook.json', 'files': {'cooked/horse.blob': hashlib.sha256(data + spoiled).hexdigest()}}))
print('ok: 1 file(s)')
"#;

/// One test's folders: the data folder, a game (and a second one beside it) and the stand-in tools.
struct World {
    root: Scratch,
    dirs: DataDirs,
    game: GameInstall,
    locate: Locate,
}

fn game_at(root: &Path, name: &str) -> GameInstall {
    let path = root.join(name);
    std::fs::create_dir_all(path.join("kiln/state")).unwrap();
    GameInstall { id: format!("g-{name}"), kind: GameKind::Client, path, exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID,
        library: None, platform: Platform::Proton, prefix: None, build_id: Some("100".into()), exe_sha256: None, steam_flavor: None,
        path_mode: PathMode::Copy, source: "manual".into() }
}

/// None where the stand-in cannot run (no python3 the cook tools accept): the test then says so and ends.
fn world(name: &str) -> Option<World> {
    let root = Scratch(std::env::temp_dir().join(format!("km-ahead-{name}-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&root.0);
    std::fs::create_dir_all(root.0.join("game")).unwrap();
    let repo = root.0.join("repo");
    put(repo.join("VERSION"), &format!("{}\n", kiln_manage::version()));
    put(repo.join("tools/modelcook/modelcook.py"), STAND_IN);
    for script in ["tools/impact/impact.py", "tools/soundcook/soundcook.py", "tools/animcook/animcook.py"] {
        put(repo.join(script), "");
    }
    put(repo.join("tools/kfc/kfc/__init__.py"), "");
    put(repo.join("tools/kfc/kfc/archive.py"), "def zstd_backend():\n    return 'stdlib'\n");
    let locate = Locate { repo: Some(repo), path: std::env::var_os("PATH"), ..Locate::default() };
    if let Err(e) = kiln_manage::cooktools::locate(&locate) {
        eprintln!("skipped: no Python for the cook tools here: {}", e.message);
        return None;
    }
    let dirs = DataDirs::at(root.0.join("data"));
    let game = game_at(&root.0, "game");
    Some(World { root, dirs, game, locate })
}

fn folder(game: &GameInstall, id: &str) -> PathBuf {
    game.path.join("kiln/profiles/p/kiln").join(id)
}

/// The mod folder of `id` with a recipe; `data` is what the mod is (another `data`: another version of it).
fn write_mod(game: &GameInstall, id: &str, data: &str) {
    let f = folder(game, id);
    put(f.join("kiln.mod.json"), &json!({ "id": id, "name": format!("{id} name"), "version": "1.0.0", "apiVersion": "0.2",
        "entryAssembly": "M.dll" }).to_string());
    put(f.join("assets/cook.json"), r#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#);
    put(f.join("data.txt"), data);
}

/// The game's profile names these mods (their folders are written when they are new).
fn profile(game: &GameInstall, ids: &[&str]) {
    let entries: Vec<Value> = ids.iter().map(|id| {
        if !folder(game, id).join("data.txt").is_file() {
            write_mod(game, id, "one");
        }
        json!({ "id": id, "path": format!("profiles/p/kiln/{id}"), "enabled": true })
    }).collect();
    put(game.path.join("kiln/profile.json"), &json!({ "format": 1, "id": "p", "generation": 1, "mods": { "kiln": entries } }).to_string());
}

fn blob(game: &GameInstall, id: &str) -> Option<String> {
    std::fs::read_to_string(folder(game, id).join("assets/cooked/horse.blob")).ok()
}

impl World {
    fn ctl(&self, file: &str) -> PathBuf {
        self.root.0.join("ctl").join(file)
    }

    fn hold(&self, id: &str) {
        put(self.ctl(&format!("{id}.hold")), "");
    }

    fn release(&self, id: &str) {
        let _ = std::fs::remove_file(self.ctl(&format!("{id}.hold")));
    }

    fn started(&self, id: &str) {
        wait_for(&format!("the tool to cook {id}"), || self.ctl(&format!("{id}.started")).is_file());
    }

    /// The mods the tool ran for, in order.
    fn runs(&self) -> Vec<String> {
        let mut names: Vec<String> = std::fs::read_dir(self.ctl("runs")).into_iter().flatten().flatten()
            .map(|e| e.file_name().into_string().unwrap()).collect();
        names.sort(); // their names begin with the time
        names.iter().map(|n| n.splitn(3, '-').nth(2).unwrap().to_owned()).collect()
    }

    fn pass(&self, ahead: &Ahead) -> Round {
        ahead.pass(&self.dirs, &self.game, &self.locate, &mut |_, _, _, _| {}, &|| false)
    }
}

fn wait_for(what: &str, mut ready: impl FnMut() -> bool) {
    let until = Instant::now() + Duration::from_secs(40);
    while !ready() {
        assert!(Instant::now() < until, "waited 40 s for {what}");
        std::thread::sleep(Duration::from_millis(20));
    }
}

/// (mod, ended well) of what a round cooked.
fn cooked(r: &Round) -> Vec<(String, bool)> {
    r.run.mods.iter().map(|m| (m.id.clone(), m.ok)).collect()
}

fn mods(of: &[(&str, bool)]) -> Vec<(String, bool)> {
    of.iter().map(|(id, ok)| (id.to_string(), *ok)).collect()
}

/// Every file under `root` with its bytes (the lock files apart).
fn tree(root: &Path) -> Vec<(PathBuf, Vec<u8>)> {
    fn walk(at: &Path, out: &mut Vec<(PathBuf, Vec<u8>)>) {
        for e in std::fs::read_dir(at).into_iter().flatten().flatten() {
            let p = e.path();
            if p.is_dir() {
                walk(&p, out);
            } else if p.file_name().is_some_and(|n| n != "cook.lock") {
                out.push((p.clone(), std::fs::read(&p).unwrap()));
            }
        }
    }
    let mut out = Vec::new();
    walk(root, &mut out);
    out.sort();
    out
}

#[test]
fn cooks_what_is_due_takes_in_a_mod_added_meanwhile_and_then_does_nothing() {
    let Some(w) = world("queue") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a", "b"]);
    w.hold("a");
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        assert!(ahead.running());
        // never two rounds of a game at once
        assert_eq!(w.pass(&ahead).stop, Stop::Asked);
        profile(&w.game, &["a", "b", "c"]);
        w.release("a");
        let r = round.join().unwrap();
        assert_eq!(r.stop, Stop::Done);
        assert!(!r.joined);
        assert_eq!(cooked(&r), mods(&[("a", true), ("b", true), ("c", true)]));
    });
    let mut runs = w.runs();
    assert_eq!(runs.len(), 3);
    assert_eq!(runs[2], "c");
    runs[..2].sort();
    assert_eq!(runs, ["a", "b", "c"]);
    assert_eq!(blob(&w.game, "c").as_deref(), Some("cooked c one"));
    assert!(cook::plan(&w.game).unwrap().iter().all(|j| j.reason.is_none()));

    // nothing due: nothing runs, nothing is written, and the second time the plan is not even read
    let mut events = 0;
    let r = ahead.pass(&w.dirs, &w.game, &w.locate, &mut |_, _, _, _| events += 1, &|| false);
    assert_eq!((r.stop, r.run.mods.len(), events), (Stop::Done, 0, 0));
    let before = tree(&w.root.0);
    std::fs::remove_file(w.game.path.join("kiln/state/cook.lock")).unwrap();
    assert_eq!(w.pass(&ahead).stop, Stop::Done);
    assert!(!w.game.path.join("kiln/state/cook.lock").exists(), "an unchanged game is not even locked");
    assert_eq!(tree(&w.root.0), before);

    // a new version of a mod is due again
    write_mod(&w.game, "b", "two");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("b", true)]));
    assert_eq!(blob(&w.game, "b").as_deref(), Some("cooked b two"));
}

#[test]
fn a_mod_removed_while_another_cooks_is_not_cooked() {
    let Some(w) = world("removed") else { return };
    let ahead = Ahead::default();
    // Fill more than every possible concurrent place (even if a sibling test holds `PlayHold` at `threads - 1`)
    // with smaller held mods so `b` stays queued behind them.
    let slots = kiln_manage::cook_pool::host_threads().max(1);
    let held_owned: Vec<String> = (0..slots).map(|i| format!("a{i}")).collect();
    let held_refs: Vec<&str> = held_owned.iter().map(String::as_str).collect();
    let mut all_refs = held_refs.clone();
    all_refs.push("b");
    profile(&w.game, &all_refs);
    std::fs::write(folder(&w.game, "b").join("assets/pad.bin"), vec![b'x'; 16 * 1024]).unwrap();
    for id in &held_refs {
        w.hold(id);
    }
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a0");
        profile(&w.game, &held_refs);
        for id in &held_refs {
            w.release(id);
        }
        let r = round.join().unwrap();
        let expected: Vec<(String, bool)> = held_owned.iter().map(|id| (id.clone(), true)).collect();
        assert_eq!((cooked(&r), r.stop), (expected, Stop::Done));
    });
    let mut runs = w.runs();
    runs.sort();
    let mut expected_runs = held_owned;
    expected_runs.sort();
    assert_eq!(runs, expected_runs);
}

#[test]
fn a_game_without_kiln_is_left_alone() {
    let Some(w) = world("vanilla") else { return };
    let path = w.root.0.join("vanilla");
    std::fs::create_dir_all(&path).unwrap();
    let game = GameInstall { path: path.clone(), id: "g-vanilla".into(), ..w.game.clone() };
    let r = Ahead::default().pass(&w.dirs, &game, &w.locate, &mut |_, _, _, _| {}, &|| false);
    assert_eq!((r.stop, r.run.mods.len()), (Stop::Done, 0));
    assert_eq!(std::fs::read_dir(&path).unwrap().count(), 0, "nothing is made in a game without Kiln");
}

/// Everybody who wants the game's lock, a mod's folder or the data folder gets it at once, and what the cook had begun
/// is as before it: the cooked files, their receipt and the record, byte for byte.
#[test]
fn whoever_comes_gets_the_lock_at_once_and_the_mod_is_as_before() {
    let Some(w) = world("asked") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
    write_mod(&w.game, "a", "two"); // an update: due again, its old cooked files still in place
    let as_it_was = tree(&w.game.path);

    let askers: [(&str, Box<dyn Fn() -> Box<dyn std::any::Any> + '_>); 4] = [
        ("the game's lock (a start, an install, a repair)", Box::new(|| {
            Box::new(state::lock_game(&w.game.path, Duration::from_secs(10), &|| false).expect("never refused"))
        })),
        ("the mod's folder (a cook, a start)", Box::new(|| {
            Box::new(state::lock_cook_folder(&folder(&w.game, "a"), Duration::from_secs(10), &|| false, "busy").expect("never refused"))
        })),
        ("the data folder's quick lock (an add, a start)", Box::new(|| Box::new(kiln_manage::quick::hold(&w.dirs).expect("never refused")))),
        ("the data folder (a remove, a move)", Box::new(|| Box::new(give_way::ask(&w.dirs.root)))),
    ];
    for (who, ask) in &askers {
        let _ = std::fs::remove_file(w.ctl("a.started"));
        w.hold("a");
        std::thread::scope(|s| {
            let round = s.spawn(|| w.pass(&ahead));
            w.started("a");
            assert_eq!(blob(&w.game, "a").as_deref(), Some("half"), "{who}");
            let since = Instant::now();
            let held = ask();
            assert!(since.elapsed() < Duration::from_secs(5), "{who} waited {:?}", since.elapsed());
            // as it was the moment the asker got it, and nothing starts while it holds it
            assert_eq!(tree(&w.game.path), as_it_was, "{who}");
            assert_eq!(w.pass(&ahead).stop, Stop::Asked, "{who}");
            drop(held);
            let r = round.join().unwrap();
            assert_eq!((r.stop.clone(), cooked(&r)), (Stop::Asked, vec![]), "{who}");
        });
    }
    w.release("a");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
    assert_eq!(blob(&w.game, "a").as_deref(), Some("cooked a two"));
}

/// What the tool started, with a file of the cook still open, ends before anything is put back: Windows moves no folder
/// with an open file in it.
#[test]
fn a_helper_of_the_tool_with_a_file_open_is_gone_before_the_files_go_back() {
    let Some(w) = world("helper") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
    write_mod(&w.game, "a", "two");
    let as_it_was = tree(&w.game.path);
    put(w.ctl("a.helper"), "");
    w.hold("a");
    for n in 0..5 {
        let _ = std::fs::remove_file(w.ctl("a.started"));
        std::thread::scope(|s| {
            let round = s.spawn(|| w.pass(&ahead));
            w.started("a");
            assert!(folder(&w.game, "a").join("assets/cooked/helper.blob").is_file());
            let since = Instant::now();
            let _held = state::lock_game(&w.game.path, Duration::from_secs(10), &|| false).expect("never refused");
            assert!(since.elapsed() < Duration::from_secs(5), "{n}: waited {:?}", since.elapsed());
            assert_eq!(tree(&w.game.path), as_it_was, "{n}");
            assert_eq!(round.join().unwrap().stop, Stop::Asked, "{n}");
        });
    }
}

#[cfg(target_os = "linux")]
#[test]
fn a_game_that_starts_stops_the_cook_and_its_end_lets_it_go_on() {
    let Some(w) = world("game") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    w.hold("a");
    let exe = w.game.path.join("enshrouded.exe");
    std::fs::copy("/bin/sleep", &exe).unwrap();
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        let mut game = std::process::Command::new(&exe).arg("60").current_dir(&w.game.path).spawn().unwrap();
        let since = Instant::now();
        let r = round.join().unwrap();
        let took = since.elapsed();
        let while_running = w.pass(&ahead).stop;
        let _ = game.kill();
        let _ = game.wait();
        assert_eq!((r.stop, r.run.mods.len()), (Stop::Running, 0));
        assert!(took < Duration::from_secs(8), "stopped after {took:?}");
        assert_eq!(while_running, Stop::Running);
    });
    assert_eq!(blob(&w.game, "a"), None);
    assert!(!w.game.path.join("kiln/state/cooked.json").exists(), "a cook that gave way records nothing");
    w.release("a");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
}

#[test]
fn cancel_stops_it_and_it_waits_for_a_change() {
    let Some(w) = world("cancel") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a", "b"]);
    w.hold("a");
    w.hold("b");
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        ahead.stop(Duration::from_secs(20));
        assert!(!ahead.running(), "stop waits for the round's end");
        let r = round.join().unwrap();
        assert_eq!((r.stop, r.run.mods.len()), (Stop::Canceled, 0));
    });
    w.release("a");
    w.release("b");
    assert!(!w.game.path.join("kiln/state/cooked.json").exists());
    let runs_before = w.runs().len();
    assert!((1..=2).contains(&runs_before));
    // another look at an unchanged game starts nothing again
    let r = w.pass(&ahead);
    assert_eq!((r.stop, r.run.mods.len(), w.runs().len()), (Stop::Done, 0, runs_before));
    // a change does
    write_mod(&w.game, "b", "two");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true), ("b", true)]));
}

#[test]
fn a_failed_cook_is_not_repeated_until_the_mod_changes() {
    let Some(w) = world("failed") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    put(w.ctl("a.fail"), "");
    let r = w.pass(&ahead);
    assert_eq!((cooked(&r), r.stop), (mods(&[("a", false)]), Stop::Done));
    assert!(r.run.mods[0].error.as_deref().unwrap_or("").contains("the stand-in says no"));
    // not by this launcher, and not by the next one: the record names the Kiln that failed
    assert!(cooked(&w.pass(&ahead)).is_empty());
    write_mod(&w.game, "zz", "one"); // something else changes, the failed mod does not
    profile(&w.game, &["a", "zz"]);
    assert_eq!(cooked(&w.pass(&Ahead::default())), mods(&[("zz", true)]));
    assert_eq!(w.runs(), ["a", "zz"]);
    // the mod changes: tried again
    std::fs::remove_file(w.ctl("a.fail")).unwrap();
    write_mod(&w.game, "a", "two");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
}

/// Play's cook after joining, as commands::cook does it.
fn play(w: &World, ahead: &Ahead, seen: &Mutex<Vec<String>>) -> Vec<(String, bool)> {
    let mut saw = |_: usize, _: usize, job: &cook::CookJob, line: Option<&str>| {
        if line.is_none() {
            seen.lock().unwrap().push(job.id.clone());
        }
    };
    let joined = ahead.join(&mut saw, &|| false);
    // while Play cooks, no round starts
    assert_eq!(w.pass(ahead).stop, Stop::Asked);
    let run = cook::cook_due_after(&w.dirs, &w.game, None, &joined.cooked, &w.locate, &mut saw, &|| false).unwrap();
    run.mods.into_iter().map(|m| (m.id, m.ok)).collect()
}

#[test]
fn play_waits_for_the_cook_that_runs_and_cooks_nothing_twice() {
    let Some(w) = world("join") else { return };
    let ahead = Ahead::default();
    let seen = Mutex::new(Vec::new());
    profile(&w.game, &["a", "b", "c"]);
    put(w.ctl("b.fail"), "");
    w.hold("a");
    w.hold("b");
    w.hold("c");
    std::thread::scope(|s| {
        // in the middle: the round cooks mods side by side while held
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        let releaser = s.spawn(|| {
            wait_for("Play to hear of the mod that cooks", || !seen.lock().unwrap().is_empty());
            w.release("a");
            w.release("b");
            w.release("c");
        });
        let said = play(&w, &ahead, &seen);
        releaser.join().unwrap();
        // the start says what failed, and the failed mod was not tried a second time for it
        assert_eq!(said, mods(&[("a", true), ("b", false), ("c", true)]));
        let r = round.join().unwrap();
        assert!(r.joined);
        assert_eq!(cooked(&r), said);
    });
    let mut runs = w.runs();
    runs.sort();
    assert_eq!(runs, ["a", "b", "c"]);
    let mut heard = seen.lock().unwrap().clone();
    heard.sort();
    assert_eq!(heard, ["a", "b", "c"]);

    // just after the last mod: nothing to wait for, and only the failed one is tried again (Play does)
    assert_eq!(play(&w, &ahead, &seen), mods(&[("b", false)]));
    let runs2 = w.runs();
    assert_eq!(runs2.len(), 4);
    assert_eq!(runs2.last().map(String::as_str), Some("b"));

    // before any round: Play cooks, and the background finds nothing left
    write_mod(&w.game, "c", "two");
    assert_eq!(play(&w, &ahead, &seen), mods(&[("b", false), ("c", true)]));
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[]));
}

#[test]
fn canceling_play_cancels_the_cook_it_waits_for() {
    let Some(w) = world("join-cancel") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    w.hold("a");
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        let joined = ahead.join(&mut |_, _, _, _| {}, &|| true);
        assert!(joined.cooked.is_empty());
        assert_eq!(round.join().unwrap().stop, Stop::Canceled);
    });
    w.release("a");
}

#[test]
fn two_games_cook_side_by_side() {
    let Some(w) = world("two") else { return };
    let other = game_at(&w.root.0, "other");
    let (one, two) = (Ahead::default(), Ahead::default());
    profile(&w.game, &["a"]);
    profile(&other, &["x"]);
    w.hold("a");
    w.hold("x");
    std::thread::scope(|s| {
        let first = s.spawn(|| w.pass(&one));
        w.started("a");
        let second = s.spawn(|| two.pass(&w.dirs, &other, &w.locate, &mut |_, _, _, _| {}, &|| false));
        w.started("x"); // while the first still cooks
        w.release("a");
        w.release("x");
        assert_eq!(cooked(&first.join().unwrap()), mods(&[("a", true)]));
        assert_eq!(cooked(&second.join().unwrap()), mods(&[("x", true)]));
    });
}

/// The player adds a second mod while the first cooks: the add is as quick as ever, and both are cooked after it.
#[test]
fn adding_a_mod_while_another_cooks_does_not_wait_for_the_cook() {
    use kiln_manage::{library, profile, task::NoProgress};
    let Some(w) = world("add") else { return };
    let source = |id: &str| {
        let src = w.root.0.join("src").join(id);
        put(src.join("kiln.mod.json"), &json!({ "id": id, "name": id, "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }).to_string());
        put(src.join("assets/cook.json"), r#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#);
        put(src.join("data.txt"), "one");
        put(src.join("M.dll"), "not really");
        src
    };
    let mut p = profile::create(&w.dirs, "Play", None).unwrap();
    let mut add = |id: &str| {
        let imported = library::import(&w.dirs, &[source(id)], &mut NoProgress).unwrap();
        let r = imported.imported.first().unwrap_or_else(|| panic!("{id} not imported: {imported:?}"));
        p.mods.kiln.push(profile::ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true });
        p = profile::save(&w.dirs, &p).unwrap();
        profile::activate(&w.dirs, &p.id, &w.game).unwrap();
    };
    let ahead = Ahead::default();
    add("first");
    w.hold("first");
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("first");
        let since = Instant::now();
        add("second");
        assert!(since.elapsed() < Duration::from_secs(5), "the add waited {:?}", since.elapsed());
        let r = round.join().unwrap();
        assert_eq!((r.stop, r.run.mods.len()), (Stop::Asked, 0));
    });
    w.release("first");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("first", true), ("second", true)]));
}

/// A mod that is due again right after its cook (something changes its cooked files, here a receipt that never fits)
/// is not cooked at every wake: once by the background, then by Play as before.
#[test]
fn a_mod_a_cook_does_not_settle_is_not_cooked_at_every_wake() {
    let Some(w) = world("unsettled") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    put(w.ctl("a.spoil"), "");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
    assert!(cook::plan(&w.game).unwrap()[0].reason.is_some(), "still due");
    for (n, id) in ["b", "c", "d"].into_iter().enumerate() {
        // each wake finds something changed: only that is cooked
        let ids: Vec<&str> = ["a", "b", "c", "d"][..n + 2].to_vec();
        profile(&w.game, &ids);
        assert_eq!(cooked(&w.pass(&ahead)), mods(&[(id, true)]));
    }
    assert_eq!(w.runs(), ["a", "b", "c", "d"]);
    // a new version of it is another matter
    write_mod(&w.game, "a", "two");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
}

/// The cook's record cannot be written (a read-only or full game folder): said, and not cooked again at every wake.
#[test]
fn a_record_that_cannot_be_written_does_not_repeat_the_cook() {
    let Some(w) = world("no-record") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    put(w.game.path.join("kiln/state/cooked.json/in-the-way"), ""); // a folder where the record goes
    assert!(matches!(w.pass(&ahead).stop, Stop::Failed(_)));
    for n in 0..3 {
        write_mod(&w.game, "zz", &format!("{n}")); // something changed: the plan is read again
        profile(&w.game, &["a"]);
        assert_eq!(w.pass(&ahead).stop, Stop::Done);
    }
    assert_eq!(w.runs(), ["a"]);
}

/// Another profile while a mod cooks: its copy of the same mod is another folder, and is cooked too.
#[test]
fn the_same_mod_in_another_profiles_folder_is_cooked_there_too() {
    let Some(w) = world("other-profile") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    let theirs = w.game.path.join("kiln/profiles/q/kiln/a");
    kiln_manage::util::copy_tree(&folder(&w.game, "a"), &theirs).unwrap();
    let switch = || put(w.game.path.join("kiln/profile.json"), &json!({ "format": 1, "id": "q", "generation": 1,
        "mods": { "kiln": [{ "id": "a", "path": "profiles/q/kiln/a", "enabled": true }] } }).to_string());
    w.hold("a");
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        switch();
        w.release("a");
        assert_eq!(cooked(&round.join().unwrap()), mods(&[("a", true), ("a", true)]));
    });
    assert_eq!(std::fs::read_to_string(theirs.join("assets/cooked/horse.blob")).unwrap(), "cooked a one");
}

/// The player deletes the mod's folder by hand while it cooks: no failed cook is said or recorded, no empty folder is
/// left, and the same mod installed again is cooked.
#[test]
fn a_mod_deleted_by_hand_while_it_cooks_is_no_failed_cook() {
    let Some(w) = world("deleted") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    w.hold("a");
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        std::fs::remove_dir_all(folder(&w.game, "a")).unwrap();
        w.release("a");
        let r = round.join().unwrap();
        assert_eq!((r.stop, r.run.mods.len()), (Stop::Asked, 0));
    });
    assert!(!folder(&w.game, "a").exists());
    assert!(!w.game.path.join("kiln/state/cooked.json").exists());
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[]));
    write_mod(&w.game, "a", "one");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
}

/// A cook that was killed left the old cooked files set aside. A mod the background does not cook now gets them back.
#[test]
fn what_a_killed_cook_left_aside_is_put_back_though_the_mod_is_not_cooked() {
    let Some(w) = world("killed") else { return };
    profile(&w.game, &["a"]);
    assert_eq!(cooked(&w.pass(&Ahead::default())), mods(&[("a", true)]));
    write_mod(&w.game, "a", "two");
    put(w.ctl("a.fail"), "");
    assert_eq!(cooked(&w.pass(&Ahead::default())), mods(&[("a", false)]));
    let assets = folder(&w.game, "a").join("assets");
    let aside = assets.join(".kiln-cooked-prev-0123456789ab");
    std::fs::create_dir(&aside).unwrap();
    std::fs::rename(assets.join("cooked"), aside.join("cooked")).unwrap();
    assert!(cooked(&w.pass(&Ahead::default())).is_empty(), "a failed cook is not repeated");
    assert_eq!(blob(&w.game, "a").as_deref(), Some("cooked a one"));
}

/// Finding a Python can take seconds (the first time the tools are unpacked too): nobody waits for that.
#[cfg(unix)]
#[test]
fn nobody_waits_while_the_tools_are_looked_for() {
    use std::os::unix::fs::PermissionsExt;
    let Some(mut w) = world("locate") else { return };
    let real = kiln_manage::cooktools::locate(&w.locate).unwrap().python.program;
    let slow = w.root.0.join("bin/python3");
    let (looking, go) = (w.ctl("looking"), w.ctl("go"));
    put(w.ctl("x"), "");
    put(slow.clone(), &format!("#!/bin/sh\n: > '{}'\nn=0\nwhile [ ! -e '{}' ] && [ $n -lt 80 ]; do sleep 0.1; n=$((n+1)); done\nexec '{}' \"$@\"\n",
        looking.display(), go.display(), real.display()));
    std::fs::set_permissions(&slow, std::fs::Permissions::from_mode(0o755)).unwrap();
    w.locate.python = Some(slow);
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        wait_for("the Python to be asked", || looking.is_file());
        let since = Instant::now();
        drop(state::lock_game(&w.game.path, Duration::ZERO, &|| false).expect("never refused"));
        drop(kiln_manage::quick::hold(&w.dirs).unwrap());
        assert!(since.elapsed() < Duration::from_secs(2), "waited {:?}", since.elapsed());
        put(go.clone(), "");
        assert_eq!(cooked(&round.join().unwrap()), mods(&[("a", true)]));
    });
}

/// The player is in another install of the game: no cook beside it, and one that runs stops.
#[cfg(target_os = "linux")]
#[test]
fn another_games_client_stops_the_cook_too() {
    let Some(w) = world("other-client") else { return };
    let other = game_at(&w.root.0, "other");
    kiln_manage::game::write_record(&w.dirs, &w.game, None).unwrap();
    kiln_manage::game::write_record(&w.dirs, &other, None).unwrap();
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    w.hold("a");
    let exe = other.path.join("enshrouded.exe");
    std::fs::copy("/bin/sleep", &exe).unwrap();
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        let mut game = std::process::Command::new(&exe).arg("60").current_dir(&other.path).spawn().unwrap();
        let r = round.join().unwrap();
        let _ = game.kill();
        let _ = game.wait();
        assert_eq!((r.stop, r.run.mods.len()), (Stop::Running, 0));
    });
    w.release("a");
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
}

/// The background cook does not answer (a disk that hangs): Cancel lets the player go on after a while.
#[test]
fn a_canceled_play_does_not_wait_for_ever() {
    let Some(w) = world("stuck") else { return };
    let ahead = Ahead::default();
    profile(&w.game, &["a"]);
    let (stuck, free) = (std::sync::atomic::AtomicBool::new(false), std::sync::atomic::AtomicBool::new(false));
    use std::sync::atomic::Ordering::SeqCst;
    std::thread::scope(|s| {
        let round = s.spawn(|| ahead.pass(&w.dirs, &w.game, &w.locate, &mut |_, _, _, _| {
            stuck.store(true, SeqCst);
            let until = Instant::now() + Duration::from_secs(40);
            while !free.load(SeqCst) && Instant::now() < until {
                std::thread::sleep(Duration::from_millis(20));
            }
        }, &|| false));
        wait_for("the round to hang", || stuck.load(SeqCst));
        let since = Instant::now();
        let joined = ahead.join(&mut |_, _, _, _| {}, &|| true);
        let took = since.elapsed();
        free.store(true, SeqCst);
        assert!(joined.cooked.is_empty());
        assert!(took < Duration::from_secs(20), "waited {took:?}");
        assert_eq!(round.join().unwrap().stop, Stop::Canceled);
    });
}

/// Every reader of a Library Kiln mod folder (server sync, pack build/archive/assemble/lacking, remote upload,
/// play-once profile copy) asks the background cook off before hashing or copying it, so the cook stops and puts
/// `assets/cooked` back instead of racing with the reader.
#[test]
fn library_readers_ask_the_background_cook_off_before_reading() {
    use kiln_manage::library::{self, LibraryRef};
    use kiln_manage::modpack::pack;
    use kiln_manage::profile::{self, ProfileMod};
    use kiln_manage::server::control as server_control;
    use kiln_manage::server::instance::ServerInstance;
    use kiln_manage::task::NoProgress;
    use std::collections::BTreeMap;
    use std::sync::atomic::{AtomicBool, Ordering};

    let Some(w) = world("lib-readers") else { return };
    let src = w.root.0.join("src/a");
    put(src.join("kiln.mod.json"), &json!({
        "id": "a", "name": "Mod A", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll"
    }).to_string());
    put(src.join("M.dll"), "fake managed assembly");
    put(src.join("assets/cook.json"), r#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#);
    put(src.join("data.txt"), "one");

    let rep = library::import(&w.dirs, &[src], &mut NoProgress).unwrap();
    let lib_ref: LibraryRef = rep.imported.into_iter().chain(rep.existing).next().expect("imported ref");
    let lib_dir = library::path_of(&w.dirs, &lib_ref).unwrap();
    let mod_tag = lib_dir.file_name().unwrap().to_str().unwrap().to_string();

    // Point the client game's active profile directly at the Library entry (as PathMode::Absolute does).
    put(w.game.path.join("kiln/profile.json"), &json!({
        "format": 1, "id": "p", "generation": 1,
        "mods": { "kiln": [{ "id": "a", "path": lib_dir.display().to_string(), "enabled": true }] }
    }).to_string());

    let ahead = Ahead::default();
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
    let cooked_before = std::fs::read_to_string(lib_dir.join("assets/cooked/horse.blob")).unwrap();
    assert_eq!(cooked_before, format!("cooked {mod_tag} one"));

    // Create a saved profile containing `a` for pack::build_from and profile::write_once.
    let mut prof = profile::create(&w.dirs, "pack-src", None).unwrap();
    prof.mods.kiln.push(ProfileMod {
        id: lib_ref.id.clone(),
        version: lib_ref.version.clone(),
        hash: lib_ref.hash.clone(),
        enabled: true,
    });
    profile::save(&w.dirs, &prof).unwrap();

    let server_dir = w.root.0.join("srv");
    std::fs::create_dir_all(server_dir.join("kiln")).unwrap();
    let server: ServerInstance = serde_json::from_value(json!({
        "id": "s", "name": "s", "kind": "local", "dir": server_dir,
        "backupDir": w.root.0.join("srv-bak"),
        "port": 27140, "queryPort": 27140, "wine": null, "policy": "any", "source": "launcher", "remote": null
    })).unwrap();

    let cfg_dir = w.root.0.join("cfg");
    std::fs::create_dir_all(&cfg_dir).unwrap();
    let pack_out = w.root.0.join("pack-out");
    let once_game = game_at(&w.root.0, "once");

    // Pre-build a PackIndex once (while idle) so lacking_for and assemble_for have a real index to check against.
    let seed_req = pack::BuildRequest { profile: prof.id.clone(), name: Some("Seed".into()), version: "1.0.0".into(), ..Default::default() };
    let seed = pack::build_from(&w.dirs, &prof, &cfg_dir, &seed_req, &w.root.0.join("seed-out"), &mut NoProgress).unwrap();

    let run_case = |label: &str, op: &mut dyn FnMut()| {
        // Clear cook state so `a` is due again without altering its Library identity hash.
        let _ = std::fs::remove_file(w.game.path.join("kiln/state/cooked.json"));
        let _ = std::fs::remove_dir_all(w.game.path.join("kiln/state/cook-receipts"));
        ahead.forget();
        let _ = std::fs::remove_file(w.ctl(&format!("{mod_tag}.started")));
        w.hold(&mod_tag);
        let done = AtomicBool::new(false);
        std::thread::scope(|s| {
            let round = s.spawn(|| {
                let r = w.pass(&ahead);
                done.store(true, Ordering::SeqCst);
                r
            });
            w.started(&mod_tag);
            assert_eq!(std::fs::read_to_string(lib_dir.join("assets/cooked/horse.blob")).unwrap(), "half", "{label}");
            op();
            // The reader must have stopped the background cook WHILE hold is still in place.
            let wait_until = Instant::now() + Duration::from_secs(3);
            while !done.load(Ordering::SeqCst) && Instant::now() < wait_until {
                std::thread::sleep(Duration::from_millis(20));
            }
            let stopped_by_reader = done.load(Ordering::SeqCst);
            w.release(&mod_tag);
            let r = round.join().unwrap();
            assert!(stopped_by_reader, "{label}: did not ask the background cook off before reading");
            assert_eq!((r.stop.clone(), cooked(&r)), (Stop::Asked, vec![]), "{label}");
            assert_eq!(std::fs::read_to_string(lib_dir.join("assets/cooked/horse.blob")).unwrap(), cooked_before, "{label}");
        });
    };

    run_case("server::control::sync", &mut || {
        let res = server_control::sync(&w.dirs, &server, std::slice::from_ref(&lib_ref), &mut NoProgress).unwrap();
        assert_eq!(res.len(), 1, "{res:?}");
        assert_eq!(std::fs::read_to_string(server_dir.join("kiln/mods/a/data.txt")).unwrap(), "one");
        assert!(!server_dir.join("kiln/mods/a/assets/cooked").exists(), "server copy omits client cook outputs");
    });

    run_case("modpack::pack::build_from", &mut || {
        let req = pack::BuildRequest { profile: prof.id.clone(), name: Some("Test Pack".into()), version: "1.0.0".into(), ..Default::default() };
        let built = pack::build_from(&w.dirs, &prof, &cfg_dir, &req, &pack_out, &mut NoProgress).unwrap();
        assert_eq!(built.index.mods.len(), 1);
    });

    run_case("modpack::pack::mod_archive", &mut || {
        let arc = w.root.0.join("mod-archive.zip");
        let stored = pack::mod_archive(&w.dirs, &lib_ref, &arc).unwrap();
        assert!(stored.size > 0 && arc.is_file());
    });

    run_case("modpack::pack::lacking_for", &mut || {
        let missing = pack::lacking_for(&w.dirs, &seed.index, &|_| false).unwrap();
        assert!(missing.is_empty(), "Library mod should not appear lacking: {missing:?}");
    });

    run_case("modpack::pack::assemble_for", &mut || {
        let out = w.root.0.join("assembled.kilnpack");
        let asm = pack::assemble_for(&w.dirs, &seed.index, &|_| false, &BTreeMap::new(), &BTreeMap::new(), &out).unwrap();
        assert_eq!(asm.from_library, ["a"]);
    });

    #[cfg(feature = "control-client")]
    run_case("control::client::library_upload", &mut || {
        let tmp = w.root.0.join("upload-tmp");
        std::fs::create_dir_all(&tmp).unwrap();
        let zip_path = kiln_manage::control::client::library_upload(&w.dirs, &lib_ref, &tmp).unwrap();
        assert!(zip_path.is_file());
    });

    run_case("profile::write_once", &mut || {
        let pf = profile::write_once(&w.dirs, &prof.id, &once_game).unwrap();
        assert_eq!(pf.mods.kiln.len(), 1);
    });

    // Once all readers are done, the background cook finishes cleanly on the next round.
    let _ = std::fs::remove_file(w.game.path.join("kiln/state/cooked.json"));
    let _ = std::fs::remove_dir_all(w.game.path.join("kiln/state/cook-receipts"));
    ahead.forget();
    w.release(&mod_tag);
    assert_eq!(cooked(&w.pass(&ahead)), mods(&[("a", true)]));
}

/// Measures what a wake costs when nothing is due: ten cookable mods of 100 files of 100 KiB each (100 MiB).
/// `cargo test --release ... --test cook_ahead -- --ignored --nocapture cost`
#[test]
#[ignore = "a measurement, not a check"]
fn cost_of_a_wake_with_nothing_due() {
    let Some(w) = world("cost") else { return };
    let ids: Vec<String> = (0..10).map(|i| format!("m{i}")).collect();
    let names: Vec<&str> = ids.iter().map(String::as_str).collect();
    for id in &names {
        write_mod(&w.game, id, "one");
        for n in 0..100 {
            put(folder(&w.game, id).join(format!("assets/textures/{n}.bin")), &"x".repeat(100 * 1024));
        }
    }
    profile(&w.game, &names);
    let ahead = Ahead::default();
    assert_eq!(w.pass(&ahead).run.mods.len(), 10);
    let time = |what: &str, mut f: Box<dyn FnMut() + '_>| {
        let mut best = Duration::MAX;
        for _ in 0..5 {
            let since = Instant::now();
            f();
            best = best.min(since.elapsed());
        }
        eprintln!("cost: {what}: {best:?}");
    };
    time("a wake, nothing changed", Box::new(|| assert_eq!(w.pass(&ahead).stop, Stop::Done)));
    time("its fingerprint alone", Box::new(|| {
        kiln_manage::cook_ahead::fingerprint(&w.dirs, &w.game);
    }));
    time("the plan alone (what an unchanged game no longer reads)", Box::new(|| {
        cook::plan(&w.game).unwrap();
    }));
}
