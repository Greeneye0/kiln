//! Parallel mod cooking (kiln_manage::cook_pool): several mods cook side by side out of one budget of cores and
//! memory, smallest first, giving way per mod or per game/data folder, keeping `cooked.json` intact when two finish at
//! once or one is killed, and producing byte-for-byte identical outputs on 1, 2 and 16 threads.
#![cfg(all(feature = "zip", feature = "cooktools"))]

use kiln_manage::cook::{self, CookJob, CookOptions, CookReason};
use kiln_manage::cook_ahead::{Ahead, Round, Stop};
use kiln_manage::cook_pool::{self, Budget, Place, PlayHold, PoolMode, PoolStop};
use kiln_manage::cooktools::{self, Locate};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use kiln_manage::{give_way, state};
use serde_json::{Value, json};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::sync::atomic::{AtomicUsize, Ordering};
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

/// Stand-in modelcook that supports:
/// - `<mod>.hold`: waits while present
/// - `<mod>.clip`: spawns a long-running child process (mimicking `--cook-clips`) and records its PID in `<mod>.clip.pid`
/// - `<mod>.barrier`: waits until all mods named in `ctl/barrier.want` have reached the barrier, then finishes together
/// - `<mod>.started`: touched as soon as the tool is running and has written `half`
const STAND_IN: &str = r#"import hashlib, json, os, pathlib, subprocess, sys, time
args = sys.argv[1:]
if '--check' in args:
    sys.exit(1)
recipe = pathlib.Path(args[args.index('recipe') + 1])
mod = recipe.parent.parent
game = pathlib.Path(args[args.index('--game') + 1])
ctl = game.parent / 'ctl'
ctl.mkdir(exist_ok=True)
with open(ctl / 'runs', 'a') as f:
    f.write(mod.name + '\n')
out = mod / 'assets' / 'cooked'
out.mkdir(parents=True, exist_ok=True)
(out / 'item.blob').write_bytes(b'half')
if (ctl / (mod.name + '.clip')).exists():
    clip = subprocess.Popen(
        [sys.executable, '-c', 'import sys, time; f = open(sys.argv[1], "wb"); f.write(b"clip"); f.flush(); print("ready", flush=True); time.sleep(600)',
         str(out / 'clip.tmp')],
        stdout=subprocess.PIPE,
    )
    clip.stdout.readline()
    (ctl / (mod.name + '.clip.pid')).write_text(str(clip.pid))
(ctl / (mod.name + '.started')).write_text('x')
until = time.time() + 60
while (ctl / (mod.name + '.hold')).exists() and time.time() < until:
    time.sleep(0.03)
if (ctl / (mod.name + '.barrier')).exists():
    (ctl / (mod.name + '.at_barrier')).write_text('x')
    want = [x.strip() for x in (ctl / 'barrier.want').read_text().splitlines() if x.strip()]
    while not all((ctl / (w + '.at_barrier')).exists() for w in want) and time.time() < until:
        time.sleep(0.01)
data = ('cooked ' + mod.name + ' ' + (mod / 'data.txt').read_text()).encode()
(out / 'item.blob').write_bytes(data)
if os.environ.get('KILN_COOK_RECEIPT') == '1':
    receipts = game / 'kiln' / 'state' / 'cook-receipts'
    receipts.mkdir(parents=True, exist_ok=True)
    (receipts / (mod.name + '.json')).write_text(json.dumps({
        'format': 1, 'tool': 'modelcook', 'mod': str(mod), 'recipe': 'assets/cook.json',
        'files': {'cooked/item.blob': hashlib.sha256(data).hexdigest()},
    }))
print('ok: 1 file(s)')
"#;

struct World {
    root: Scratch,
    dirs: DataDirs,
    game: GameInstall,
    locate: Locate,
}

fn world(name: &str) -> Option<World> {
    let root = Scratch(std::env::temp_dir().join(format!("km-pool-{name}-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&root.0);
    std::fs::create_dir_all(root.0.join("game/kiln/state")).unwrap();
    let repo = root.0.join("repo");
    put(repo.join("VERSION"), &format!("{}\n", kiln_manage::version()));
    put(repo.join("tools/modelcook/modelcook.py"), STAND_IN);
    for script in ["tools/impact/impact.py", "tools/soundcook/soundcook.py", "tools/animcook/animcook.py"] {
        put(repo.join(script), "");
    }
    put(repo.join("tools/kfc/kfc/__init__.py"), "");
    put(repo.join("tools/kfc/kfc/archive.py"), "def zstd_backend():\n    return 'stdlib'\n");
    let locate = Locate { repo: Some(repo), path: std::env::var_os("PATH"), ..Locate::default() };
    if let Err(e) = cooktools::locate(&locate) {
        eprintln!("skipped: no Python for the cook tools here: {}", e.message);
        return None;
    }
    let dirs = DataDirs::at(root.0.join("data"));
    let game = GameInstall {
        id: format!("g-{name}"), kind: GameKind::Client, path: root.0.join("game"), exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None,
        build_id: Some("100".into()), exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
    };
    Some(World { root, dirs, game, locate })
}

fn folder(game: &GameInstall, id: &str) -> PathBuf {
    game.path.join("kiln/profiles/p/kiln").join(id)
}

fn write_mod(game: &GameInstall, id: &str, data: &str, extra_bytes: usize) {
    let f = folder(game, id);
    put(f.join("kiln.mod.json"), &json!({ "id": id, "name": format!("{id} name"), "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }).to_string());
    put(f.join("assets/cook.json"), r#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#);
    put(f.join("data.txt"), data);
    if extra_bytes > 0 {
        std::fs::write(f.join("assets/payload.bin"), vec![b'x'; extra_bytes]).unwrap();
    }
}

fn profile(game: &GameInstall, ids: &[&str]) {
    let entries: Vec<Value> = ids.iter().map(|id| {
        if !folder(game, id).join("data.txt").is_file() {
            write_mod(game, id, "one", 0);
        }
        json!({ "id": id, "path": format!("profiles/p/kiln/{id}"), "enabled": true })
    }).collect();
    put(game.path.join("kiln/profile.json"), &json!({ "format": 1, "id": "p", "generation": 1, "mods": { "kiln": entries } }).to_string());
}

fn blob(game: &GameInstall, id: &str) -> Option<String> {
    std::fs::read_to_string(folder(game, id).join("assets/cooked/item.blob")).ok()
}

fn wait_for(what: &str, mut ready: impl FnMut() -> bool) {
    let until = Instant::now() + Duration::from_secs(40);
    while !ready() {
        assert!(Instant::now() < until, "waited 40 s for {what}");
        std::thread::sleep(Duration::from_millis(20));
    }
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
        wait_for(&format!("{id} to start"), || self.ctl(&format!("{id}.started")).is_file());
    }
    fn ahead(&self) -> Ahead {
        Ahead::with_budget(Budget {
            threads: 16,
            free_memory: Some(24 << 30),
            total_memory: Some(32 << 30),
            steam_deck: false,
            other_game_busy: Some(false),
            places_dir: Some(self.root.0.join("places")),
        })
    }
    fn pass(&self, ahead: &Ahead) -> Round {
        ahead.pass(&self.dirs, &self.game, &self.locate, &mut |_, _, _, _| {}, &|| false)
    }
}

/// Two mods cook at the same time (smallest does not wait behind big) and results keep the plan's order.
#[test]
fn two_mods_cook_at_once_and_results_keep_plan_order() {
    let Some(w) = world("two-at-once") else { return };
    write_mod(&w.game, "big", "one", 500_000);
    write_mod(&w.game, "small", "one", 0);
    profile(&w.game, &["big", "small"]);
    w.hold("big");
    let ahead = w.ahead();
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        // `big` is held; `small` starts alongside it and finishes while `big` is still held.
        w.started("big");
        wait_for("small to finish while big is held", || blob(&w.game, "small").as_deref() == Some("cooked small one"));
        assert_eq!(blob(&w.game, "big").as_deref(), Some("half"), "big is still cooking");
        w.release("big");
        let r = round.join().unwrap();
        assert_eq!(r.stop, Stop::Done);
        // Results are sorted back into plan order: big first, then small.
        let ids: Vec<(&str, bool)> = r.run.mods.iter().map(|m| (m.id.as_str(), m.ok)).collect();
        assert_eq!(ids, [("big", true), ("small", true)]);
    });
    let st = cook::read_state(&w.game.path);
    assert!(st.mods["big"].ok && st.mods["small"].ok);
}

/// Asking for one mod's folder stops ONLY that mod's cook; the other running mod keeps going uninterrupted and records.
#[test]
fn asking_for_one_mods_folder_stops_only_that_mod() {
    let Some(w) = world("one-asked-off") else { return };
    write_mod(&w.game, "a", "one", 0);
    write_mod(&w.game, "b", "one", 0);
    profile(&w.game, &["a", "b"]);
    let ahead = w.ahead();
    // Initial good cook of `a` and `b`.
    assert_eq!(w.pass(&ahead).stop, Stop::Done);
    // Update both so both are due again.
    write_mod(&w.game, "a", "two", 0);
    write_mod(&w.game, "b", "two", 0);
    w.hold("a");
    w.hold("b");
    let _ = std::fs::remove_file(w.ctl("a.started"));
    let _ = std::fs::remove_file(w.ctl("b.started"));
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        w.started("b");
        assert_eq!(blob(&w.game, "a").as_deref(), Some("half"));
        assert_eq!(blob(&w.game, "b").as_deref(), Some("half"));

        // Ask for `a`'s folder only.
        let since = Instant::now();
        let held_a = state::lock_cook_folder(&folder(&w.game, "a"), Duration::from_secs(10), &|| false, "busy").unwrap();
        assert!(since.elapsed() < give_way::WAIT && since.elapsed() < Duration::from_secs(8), "waited {:?}", since.elapsed());
        // `a` restored its old cooked file cleanly; `b` is STILL running and untouched!
        assert_eq!(blob(&w.game, "a").as_deref(), Some("cooked a one"), "a kept its previous good file");
        assert_eq!(blob(&w.game, "b").as_deref(), Some("half"), "b was not disturbed");

        // Release `b` while `held_a` is STILL held: `b` finishes and writes its record to cooked.json!
        w.release("b");
        wait_for("b to finish while a's folder is still locked", || blob(&w.game, "b").as_deref() == Some("cooked b two"));
        let r = round.join().unwrap();
        assert_eq!(r.stop, Stop::Asked, "a still needs a retry once released");
        assert_eq!(r.run.mods.iter().map(|m| (m.id.as_str(), m.ok)).collect::<Vec<_>>(), [("b", true)]);
        drop(held_a);
    });
    let st = cook::read_state(&w.game.path);
    assert_eq!(st.mods["b"].ok, true);
    assert_eq!(st.mods["a"].ok, true, "a's prior record is preserved");
    assert_eq!(blob(&w.game, "a").as_deref(), Some("cooked a one"));
    // Once released, the next pass cooks only `a`.
    w.release("a");
    let r2 = w.pass(&ahead);
    assert_eq!(r2.stop, Stop::Done);
    assert_eq!(r2.run.mods.iter().map(|m| (m.id.as_str(), m.ok)).collect::<Vec<_>>(), [("a", true)]);
    assert_eq!(blob(&w.game, "a").as_deref(), Some("cooked a two"));
}

/// Asking for the data folder or the game stops EVERY running cook within give_way::WAIT and ends child processes
/// (such as the clip helper) immediately, leaving no half-written file and no lost record.
#[test]
fn asking_for_data_folder_or_game_stops_every_running_cook_and_clip_helper() {
    let Some(w) = world("stop-all") else { return };
    write_mod(&w.game, "a", "one", 0);
    write_mod(&w.game, "b", "one", 0);
    profile(&w.game, &["a", "b"]);
    let ahead = w.ahead();
    assert_eq!(w.pass(&ahead).stop, Stop::Done);
    write_mod(&w.game, "a", "two", 0);
    write_mod(&w.game, "b", "two", 0);
    put(w.ctl("a.clip"), "");

    let askers: [(&str, Box<dyn Fn() -> Box<dyn std::any::Any> + '_>); 2] = [
        ("data folder", Box::new(|| Box::new(give_way::ask(&w.dirs.root)))),
        ("game lock", Box::new(|| Box::new(state::lock_game(&w.game.path, Duration::from_secs(10), &|| false).unwrap()))),
    ];
    for (who, ask) in &askers {
        let _ = std::fs::remove_file(w.ctl("a.started"));
        let _ = std::fs::remove_file(w.ctl("b.started"));
        let _ = std::fs::remove_file(w.ctl("a.clip.pid"));
        w.hold("a");
        w.hold("b");
        std::thread::scope(|s| {
            let round = s.spawn(|| w.pass(&ahead));
            w.started("a");
            w.started("b");
            let clip_pid: i32 = std::fs::read_to_string(w.ctl("a.clip.pid")).unwrap().trim().parse().unwrap();
            let since = Instant::now();
            let guard = ask();
            let took = since.elapsed();
            assert!(took < give_way::WAIT && took < Duration::from_secs(8), "{who} waited {took:?}");
            // Both restored cleanly; no half-written file, no clip.tmp left.
            assert_eq!(blob(&w.game, "a").as_deref(), Some("cooked a one"), "{who}");
            assert_eq!(blob(&w.game, "b").as_deref(), Some("cooked b one"), "{who}");
            assert!(!folder(&w.game, "a").join("assets/cooked/clip.tmp").exists(), "{who}");
            #[cfg(unix)]
            {
                std::thread::sleep(Duration::from_millis(100));
                // SAFETY: kill(pid, 0) only probes whether the child process still exists.
                assert_ne!(unsafe { libc::kill(clip_pid, 0) }, 0, "{who}: clip program must be ended, not waited for");
            }
            let _ = clip_pid;
            drop(guard);
            let r = round.join().unwrap();
            assert_eq!((r.stop, r.run.mods.len()), (Stop::Asked, 0), "{who}");
        });
    }
    // Prior records in cooked.json are intact.
    let st = cook::read_state(&w.game.path);
    assert!(st.mods["a"].ok && st.mods["b"].ok);
}

/// Stopping/canceling a parallel round stops every running mod cleanly without recording failures.
#[test]
fn cancel_stops_every_running_cook_cleanly() {
    let Some(w) = world("cancel-all") else { return };
    profile(&w.game, &["a", "b"]);
    w.hold("a");
    w.hold("b");
    let ahead = w.ahead();
    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("a");
        w.started("b");
        ahead.stop(Duration::from_secs(15));
        let r = round.join().unwrap();
        assert_eq!((r.stop, r.run.mods.len()), (Stop::Canceled, 0));
    });
    assert_eq!(blob(&w.game, "a"), None);
    assert_eq!(blob(&w.game, "b"), None);
    assert!(!w.game.path.join("kiln/state/cooked.json").exists());
}

/// `cooked.json` never loses a record when several mods finish at the exact same instant, also when another is stopped.
#[test]
fn cooked_json_keeps_every_record_when_mods_finish_together_and_one_is_stopped() {
    let Some(w) = world("cooked-json-race") else { return };
    let finish_ids = ["m1", "m2", "m3", "m4"];
    let mut all_ids: Vec<&str> = finish_ids.to_vec();
    all_ids.push("stopped");
    profile(&w.game, &all_ids);
    let ahead = w.ahead();
    // Initial cook so `stopped` has a prior record to preserve.
    assert_eq!(w.pass(&ahead).stop, Stop::Done);
    for id in &all_ids {
        write_mod(&w.game, id, "two", 0);
        let _ = std::fs::remove_file(w.ctl(&format!("{id}.started")));
    }
    put(w.ctl("barrier.want"), &finish_ids.join("\n"));
    for id in &finish_ids {
        put(w.ctl(&format!("{id}.barrier")), "");
    }
    w.hold("stopped");

    std::thread::scope(|s| {
        let round = s.spawn(|| w.pass(&ahead));
        w.started("stopped");
        // Ask `stopped` off mid-cook while m1..m4 race through the barrier and finish simultaneously.
        let _held = state::lock_cook_folder(&folder(&w.game, "stopped"), Duration::from_secs(10), &|| false, "busy").unwrap();
        let r = round.join().unwrap();
        assert_eq!(r.stop, Stop::Asked);
        assert_eq!(r.run.mods.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), finish_ids);
    });

    // Verify cooked.json parses cleanly and holds ALL 4 newly finished records + `stopped`'s prior record.
    let raw = std::fs::read_to_string(w.game.path.join("kiln/state/cooked.json")).unwrap();
    let parsed: cook::CookedState = serde_json::from_str(&raw).unwrap();
    for id in &all_ids {
        assert!(parsed.mods.get(*id).is_some_and(|m| m.ok), "missing record for {id}: {raw}");
    }
    for id in &finish_ids {
        assert_eq!(blob(&w.game, id).as_deref(), Some(format!("cooked {id} two").as_str()));
    }
    assert_eq!(blob(&w.game, "stopped").as_deref(), Some("cooked stopped one"));
}

/// Exercises budgets directly: full memory, 8 GB machine, Steam Deck, another game running, Play, smallest-first,
/// and the rule that one mod never cooks twice at once.
#[test]
fn budgets_memory_limits_smallest_first_and_no_duplicate_mod() {
    let root = Scratch(std::env::temp_dir().join(format!("km-pool-budgets-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&root.0);
    let game_dir = root.0.join("game");
    std::fs::create_dir_all(game_dir.join("kiln/state")).unwrap();
    let game = GameInstall {
        id: "g-budget".into(), kind: GameKind::Client, path: game_dir, exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None,
        build_id: Some("1".into()), exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
    };
    let mk_job = |id: &str, bytes: usize| -> CookJob {
        let dir = folder(&game, id);
        std::fs::create_dir_all(dir.join("assets")).unwrap();
        std::fs::write(dir.join("kiln.mod.json"), format!(r#"{{"id":"{id}"}}"#)).unwrap();
        std::fs::write(dir.join("assets/src.bin"), vec![1u8; bytes]).unwrap();
        CookJob { id: id.into(), name: id.into(), folder: dir, package: None, identity: id.into(), kiln: None, reason: Some(CookReason::NotCooked), last: None }
    };

    let run_case = |label: &str, jobs: &[CookJob], mode: PoolMode<'_>, budget: &Budget, delay_ms: u64| -> (usize, Vec<String>, Vec<String>, Vec<bool>) {
        let active = AtomicUsize::new(0);
        let peak = AtomicUsize::new(0);
        let started = Mutex::new(Vec::<String>::new());
        let lows = Mutex::new(Vec::<bool>::new());
        let in_flight: Mutex<BTreeMap<String, usize>> = Mutex::new(BTreeMap::new());
        let out = cook_pool::run_with_budget(
            &game,
            jobs,
            mode,
            budget,
            Some(kiln_manage::version()),
            &|_| None,
            &|job, low, _, _| {
                {
                    let mut m = in_flight.lock().unwrap();
                    let c = m.entry(job.id.clone()).or_insert(0);
                    *c += 1;
                    assert_eq!(*c, 1, "{label}: mod {} cooked twice at once!", job.id);
                }
                let now = active.fetch_add(1, Ordering::SeqCst) + 1;
                peak.fetch_max(now, Ordering::SeqCst);
                started.lock().unwrap().push(job.id.clone());
                lows.lock().unwrap().push(low);
                std::thread::sleep(Duration::from_millis(delay_ms));
                active.fetch_sub(1, Ordering::SeqCst);
                *in_flight.lock().unwrap().get_mut(&job.id).unwrap() -= 1;
                (true, String::new())
            },
            &|| Ok(false),
            &|| false,
            &|_| true,
            &mut |_| {},
            &|| false,
        );
        assert_eq!(out.stop, PoolStop::Done, "{label}");
        let res_ids = out.mods.into_iter().map(|(m, _)| m.id).collect();
        (peak.load(Ordering::SeqCst), started.into_inner().unwrap(), res_ids, lows.into_inner().unwrap())
    };

    let five: Vec<CookJob> = ["m0", "m1", "m2", "m3", "m4"].iter().enumerate().map(|(i, id)| mk_job(id, (5 - i) * 1000)).collect();
    let pdir = root.0.join("places");

    // 1. Full memory (below RESERVE + PER_MOD_MIN_BYTES): strictly 1 mod at a time, smallest first, plan order returned!
    let tight = Budget { threads: 16, free_memory: Some(1 << 30), total_memory: Some(32 << 30), steam_deck: false, other_game_busy: Some(false), places_dir: Some(pdir.clone()) };
    let bg = give_way::background(&[&root.0]).unwrap().unwrap();
    let (peak, order, res, lows) = run_case("full-mem", &five, PoolMode::Background { data_root: &root.0, round_bg: &bg }, &tight, 40);
    assert_eq!(peak, 1, "full memory runs 1 mod at a time");
    assert_eq!(order, ["m4", "m3", "m2", "m1", "m0"], "smallest first");
    assert_eq!(res, ["m0", "m1", "m2", "m3", "m4"], "results keep plan order");
    assert!(lows.iter().all(|&l| l), "background uses low priority");

    // 2. 8 GB machine in background: at most 2 mods at a time.
    let ram8 = Budget { threads: 8, free_memory: Some(4 << 30), total_memory: Some(8 << 30), steam_deck: false, other_game_busy: Some(false), places_dir: Some(pdir.clone()) };
    let (peak, _, _, _) = run_case("8gb", &five, PoolMode::Background { data_root: &root.0, round_bg: &bg }, &ram8, 80);
    assert!((1..=2).contains(&peak), "8 GB cooks 1-2 mods at a time, got {peak}");

    // 3. Steam Deck in background: at most 2 mods at a time.
    let deck = Budget { threads: 8, free_memory: Some(8 << 30), total_memory: Some(15 << 30), steam_deck: true, other_game_busy: Some(false), places_dir: Some(pdir.clone()) };
    let (peak, _, _, _) = run_case("deck", &five, PoolMode::Background { data_root: &root.0, round_bg: &bg }, &deck, 80);
    assert!((1..=2).contains(&peak), "Steam Deck cooks 1-2 mods at a time, got {peak}");

    // 4. Another game running in background: at most 2 places.
    let other_game = Budget { threads: 16, free_memory: Some(24 << 30), total_memory: Some(32 << 30), steam_deck: false, other_game_busy: Some(true), places_dir: Some(pdir.clone()) };
    let (peak, _, _, _) = run_case("other-game", &five, PoolMode::Background { data_root: &root.0, round_bg: &bg }, &other_game, 80);
    assert_eq!(peak, 2, "another game caps background to 2 places");

    // 5. Play on 16 threads: all 5 run at once, normal priority!
    let play_b = Budget { threads: 16, free_memory: Some(24 << 30), total_memory: Some(32 << 30), steam_deck: false, other_game_busy: Some(true), places_dir: Some(pdir.clone()) };
    let (peak, _, res, lows) = run_case("play-16", &five, PoolMode::Play, &play_b, 120);
    assert_eq!(peak, 5, "Play uses full budget (all - 1)");
    assert_eq!(res, ["m0", "m1", "m2", "m3", "m4"], "Play results keep plan order");
    assert!(lows.iter().all(|&l| !l), "Play uses normal priority");

    // 6. Duplicate mod in the same batch NEVER cooks twice at once.
    let dup = vec![mk_job("same", 100), mk_job("same", 100), mk_job("same", 100)];
    let (peak, _, res, _) = run_case("dup", &dup, PoolMode::Play, &play_b, 60);
    assert_eq!(peak, 1, "one mod never cooks twice at once");
    assert_eq!(res, ["same", "same", "same"]);
    drop(bg);
}

/// A killed process gives all of its places and the Play lock back immediately (kernel closes fds on exit).
#[cfg(unix)]
#[test]
fn a_process_that_dies_gives_its_places_back() {
    let root = Scratch(std::env::temp_dir().join(format!("km-pool-dead-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&root.0);
    let pdir = root.0.join("places");
    std::fs::create_dir_all(&pdir).unwrap();
    let repo = Path::new(env!("CARGO_MANIFEST_DIR")).join("../..");
    let script = format!(
        "import sys, time\nsys.path.insert(0, {:?})\nfrom cook import places\n_play = places.PlayHold({:?})\npl = places.Places(folder={:?}, threads_fn=lambda: 8, free_memory_fn=lambda: 64<<30, busy_fn=lambda: False)\nfds = pl.take_more(2, force_play=True)\nprint(len(fds), flush=True)\ntime.sleep(600)\n",
        repo.join("tools/modelcook").to_str().unwrap(),
        pdir.to_str().unwrap(),
        pdir.to_str().unwrap(),
    );
    let Ok(mut child) = std::process::Command::new("python3").args(["-I", "-c", &script])
        .stdout(std::process::Stdio::piped()).stderr(std::process::Stdio::null()).spawn() else {
        eprintln!("skipped: no python3");
        return;
    };
    use std::io::BufRead;
    let mut line = String::new();
    std::io::BufReader::new(child.stdout.take().unwrap()).read_line(&mut line).unwrap();
    assert_eq!(line.trim(), "2");
    assert!(cook_pool::is_play_in(&pdir));
    assert!(Place::try_take_in(&pdir, 2).is_none(), "both places held by live child");
    let _ = child.kill();
    let _ = child.wait();
    assert!(!cook_pool::is_play_in(&pdir), "play lock released on death");
    let p0 = Place::try_take_in(&pdir, 2).expect("slot0 freed on death");
    let p1 = Place::try_take_in(&pdir, 2).expect("slot1 freed on death");
    assert_eq!((p0.index(), p1.index()), (0, 1));
}

/// Real cook tools on real modelcook mods: byte-for-byte identical outputs across serial, 1, 2, and 16 threads.
#[cfg(unix)]
#[test]
fn real_cook_is_byte_identical_across_serial_1_2_and_16_threads() {
    let repo = Path::new(env!("CARGO_MANIFEST_DIR")).join("../..").canonicalize().unwrap();
    let root = Scratch(std::env::temp_dir().join(format!("km-pool-parity-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&root.0);
    std::fs::create_dir_all(&root.0).unwrap();
    let base_game = root.0.join("base-game");
    let base_mod = root.0.join("base-mod");
    let kiln_out = root.0.join("out");
    let out = std::process::Command::new("python3")
        .arg(repo.join("tools/modelcook/tests/fakegame.py"))
        .arg(&base_game)
        .args(["--side", "client", "--mod"])
        .arg(&base_mod)
        .arg("--kiln-out")
        .arg(&kiln_out)
        .output();
    match out {
        Ok(o) if o.status.success() => {}
        Ok(o) => {
            eprintln!("skipped: fakegame.py failed (needs zstd): {}", String::from_utf8_lossy(&o.stderr));
            return;
        }
        Err(e) => {
            eprintln!("skipped: no python3: {e}");
            return;
        }
    }
    let locate = Locate::from_process(Some(repo.clone()), None, None);
    let Ok(tools) = cooktools::locate(&locate) else {
        eprintln!("skipped: no usable Python for cooktools");
        return;
    };
    let _ = std::fs::remove_file(base_mod.join("CMakeLists.txt"));

    // Snapshot every cooked file (path relative to mod -> raw bytes) across all 3 mods.
    let snapshot_mod = |mod_dir: &Path| -> BTreeMap<String, Vec<u8>> {
        let mut out = BTreeMap::new();
        fn walk(root: &Path, dir: &Path, out: &mut BTreeMap<String, Vec<u8>>) {
            for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
                let p = e.path();
                if p.is_dir() {
                    walk(root, &p, out);
                } else if p.is_file() {
                    let rel = p.strip_prefix(root).unwrap().to_string_lossy().replace('\\', "/");
                    // cook-report.json includes elapsed timing only if present; check exact bytes of all outputs!
                    out.insert(rel, std::fs::read(&p).unwrap());
                }
            }
        }
        let cooked = mod_dir.join("assets/cooked");
        if cooked.is_dir() {
            walk(&cooked, &cooked, &mut out);
        }
        if let Ok(b) = std::fs::read(mod_dir.join("assets/assets.json")) {
            out.insert("assets.json".into(), b);
        }
        out
    };

    let mut runs: BTreeMap<&str, (Vec<(String, bool)>, BTreeMap<String, BTreeMap<String, Vec<u8>>>)> = BTreeMap::new();
    // SAFETY: none of the stand-in tests in this file read KILN_OUT; only modelcook reads it for the fake exe's reflection.
    unsafe { std::env::set_var("KILN_OUT", &kiln_out) };

    for &(label, threads_opt) in &[("serial", None), ("1t", Some(1usize)), ("2t", Some(2usize)), ("16t", Some(16usize))] {
        // SAFETY: only this test in this binary runs real modelcook.py; stand-in tests ignore KILN_COOK_JOBS.
        unsafe { std::env::set_var("KILN_COOK_JOBS", threads_opt.unwrap_or(1).to_string()) };
        let run_dir = root.0.join(format!("run-{label}"));
        let game_dir = run_dir.join("game");
        kiln_manage::util::copy_tree(&base_game, &game_dir).unwrap();
        std::fs::create_dir_all(game_dir.join("kiln/state")).unwrap();
        let game = GameInstall {
            id: format!("g-{label}"), kind: GameKind::Client, path: game_dir.clone(), exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None,
            build_id: Some("100".into()), exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
        };
        let dirs = DataDirs::at(run_dir.join("data"));
        let mod_specs = [("big-mod", 40_000usize), ("mid-mod", 4_000usize), ("small-mod", 0usize)];
        let mut jobs = Vec::new();
        for (id, pad) in mod_specs {
            let mdir = folder(&game, id);
            kiln_manage::util::copy_tree(&base_mod, &mdir).unwrap();
            std::fs::write(mdir.join("kiln.mod.json"), format!(r#"{{"id":"{id}","name":"{id}","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll","side":"both"}}"#)).unwrap();
            std::fs::write(mdir.join("M.dll"), id).unwrap();
            if pad > 0 {
                std::fs::write(mdir.join("assets/pad.bin"), vec![b'p'; pad]).unwrap();
            }
            let identity = kiln_manage::hash::mod_identity(&mdir).unwrap();
            jobs.push(CookJob { id: id.into(), name: id.into(), folder: mdir, package: None, identity, kiln: None, reason: Some(CookReason::NotCooked), last: None });
        }
        let opts = CookOptions { game: Some(game_dir.clone()), force: true, clean: true, limits: cook::Limits::LAUNCHER, ..CookOptions::default() };
        let order_ok: Vec<(String, bool)> = match threads_opt {
            None => {
                let r = cook::cook_mods(&game, &jobs, Ok(()), &mut |j, line| {
                    let rep = cook::cook_folder_watched(&tools, &j.folder, &opts, &mut |_, l| line(l), &|| false).unwrap();
                    (rep.ok, rep.text)
                }, &mut |_, _, _, _| {}, &|| false).unwrap();
                r.mods.into_iter().map(|m| (m.id, m.ok)).collect()
            }
            Some(t) => {
                let pdir = run_dir.join("places");
                let _play = PlayHold::acquire_in(&pdir);
                let budget = Budget { threads: t, free_memory: Some(24 << 30), total_memory: Some(32 << 30), steam_deck: false, other_game_busy: Some(false), places_dir: Some(pdir) };
                let out = cook_pool::run_with_budget(
                    &game, &jobs, PoolMode::Play, &budget, tools.version().as_deref(),
                    &|_| None,
                    &|j, low, line, halt| {
                        let mut o = opts.clone();
                        o.low_priority = low;
                        cook::cook_job(&dirs, &game, &tools, &o, j, line, halt)
                    },
                    &|| Ok(false),
                    &|| true,
                    &|_| true,
                    &mut |_| {},
                    &|| false,
                );
                assert_eq!(out.stop, PoolStop::Done, "{label}");
                out.mods.into_iter().map(|(m, _)| (m.id, m.ok)).collect()
            }
        };
        assert_eq!(order_ok, [("big-mod".into(), true), ("mid-mod".into(), true), ("small-mod".into(), true)], "{label}");
        let mut snap = BTreeMap::new();
        for (id, _) in mod_specs {
            let s = snapshot_mod(&folder(&game, id));
            assert!(s.contains_key("a.bin") && s.contains_key("cook-report.json"), "{label} {id}: {:?}", s.keys().collect::<Vec<_>>());
            snap.insert(id.to_string(), s);
        }
        runs.insert(label, (order_ok, snap));
    }
    // SAFETY: restore env after this test.
    unsafe { std::env::remove_var("KILN_COOK_JOBS") };

    let baseline = &runs["serial"];
    for label in ["1t", "2t", "16t"] {
        assert_eq!(&runs[label], baseline, "{label} differed from serial!");
    }
}

/// Review hardening: worker panic reports Failed (not Canceled), is_play_in does not create a lock file in an empty
/// folder, 8 GB / Deck Play caps stay safe against swapping, and large-GLB folder estimates scale realistically.
#[test]
fn review_hardening_panic_is_failed_readonly_play_and_memory_estimates() {
    let root = Scratch(std::env::temp_dir().join(format!("km-pool-hardening-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&root.0);
    let empty_places = root.0.join("empty-places");
    std::fs::create_dir_all(&empty_places).unwrap();
    // 1. Checking is_play_in must not create a `play` file in an empty/read-only folder.
    assert!(!cook_pool::is_play_in(&empty_places));
    assert!(!empty_places.join("play").exists(), "is_play_in must not create play lock file when probing");

    // 2. 8 GB and Steam Deck Play caps stay conservative so Play does not thrash swap before starting the game.
    let ram8 = Budget { threads: 8, free_memory: Some(4 << 30), total_memory: Some(8 << 30), steam_deck: false, other_game_busy: Some(false), places_dir: None };
    assert!(ram8.max_mods(true, false) <= 3, "8 GB Play should cap concurrent mods <= 3, got {}", ram8.max_mods(true, false));
    let deck = Budget { threads: 8, free_memory: Some(8 << 30), total_memory: Some(15 << 30), steam_deck: true, other_game_busy: Some(false), places_dir: None };
    assert!(deck.max_mods(true, false) <= 4, "Steam Deck Play should cap concurrent mods <= 4, got {}", deck.max_mods(true, false));

    // 3. Large .glb folder mod (50 MB GLB) must estimate > 1 GiB (not the 700 MiB floor).
    let big_dir = root.0.join("big-glb");
    std::fs::create_dir_all(big_dir.join("assets")).unwrap();
    let f = std::fs::File::create(big_dir.join("assets/creature.glb")).unwrap();
    f.set_len(50 * 1024 * 1024).unwrap();
    drop(f);
    let big_job = CookJob { id: "big".into(), name: "Big".into(), folder: big_dir, package: None, identity: "id".into(), kiln: None, reason: Some(CookReason::NotCooked), last: None };
    let (_, peak) = cook_pool::mod_size_and_memory(&big_job);
    assert!(peak >= 1024 * 1024 * 1024, "50 MB GLB should estimate >= 1 GiB peak, got {} MiB", peak / (1024 * 1024));

    // 4. A panicking worker reports PoolStop::Failed (not PoolStop::Canceled, which would settle/suppress retries).
    let game_dir = root.0.join("game");
    std::fs::create_dir_all(game_dir.join("kiln/state")).unwrap();
    let game = GameInstall {
        id: "g-panic".into(), kind: GameKind::Client, path: game_dir, exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None,
        build_id: Some("1".into()), exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
    };
    let mdir = folder(&game, "boom");
    std::fs::create_dir_all(mdir.join("assets")).unwrap();
    std::fs::write(mdir.join("kiln.mod.json"), r#"{"id":"boom"}"#).unwrap();
    let job = CookJob { id: "boom".into(), name: "Boom".into(), folder: mdir, package: None, identity: "id".into(), kiln: None, reason: Some(CookReason::NotCooked), last: None };
    let budget = Budget { threads: 4, free_memory: Some(16 << 30), total_memory: Some(32 << 30), steam_deck: false, other_game_busy: Some(false), places_dir: Some(root.0.join("p")) };
    let out = cook_pool::run_with_budget(
        &game, &[job], PoolMode::Play, &budget, Some(kiln_manage::version()),
        &|_| None,
        &|_, _, _, _| panic!("simulated worker bug"),
        &|| Ok(false), &|| true, &|_| true, &mut |_| {}, &|| false,
    );
    assert!(matches!(out.stop, PoolStop::Failed(_)), "panicking worker must produce PoolStop::Failed, got {:?}", out.stop);

    // 5. Unwritable places directory falls back immediately without stalling or deadlocking.
    let blocked = root.0.join("not-a-dir");
    std::fs::write(&blocked, b"file").unwrap();
    let job2 = CookJob { id: "okmod".into(), name: "OkMod".into(), folder: folder(&game, "okmod"), package: None, identity: "id2".into(), kiln: None, reason: Some(CookReason::NotCooked), last: None };
    std::fs::create_dir_all(job2.folder.join("assets")).unwrap();
    std::fs::write(job2.folder.join("kiln.mod.json"), r#"{"id":"okmod"}"#).unwrap();
    let bad_budget = Budget { threads: 4, free_memory: Some(16 << 30), total_memory: Some(32 << 30), steam_deck: false, other_game_busy: Some(false), places_dir: Some(blocked.join("sub")) };
    let t0 = Instant::now();
    let out2 = cook_pool::run_with_budget(
        &game, &[job2], PoolMode::Play, &bad_budget, Some(kiln_manage::version()),
        &|_| None,
        &|_, _, _, _| (true, "ok".into()),
        &|| Ok(false), &|| true, &|_| true, &mut |_| {}, &|| false,
    );
    assert_eq!(out2.stop, PoolStop::Done);
    assert_eq!(out2.mods.len(), 1);
    assert!(t0.elapsed() < Duration::from_secs(2), "unwritable places dir must not stall: {:?}", t0.elapsed());

    // 6. Parallel start_progress keeps done monotonic and records each mod's real wall time.
    let mut ls = kiln_manage::start_progress::LauncherStart::new(
        1000,
        Some(vec!["a@1".into(), "b@2".into()]),
        None,
        None,
    );
    ls.cook_parallel_event(1000, 1, 0, 2, 0, "a@1", "Mod A", None, false);
    ls.cook_parallel_event(1050, 2, 0, 2, 0, "b@2", "Mod B", None, false);
    assert_eq!(ls.steps[0].label, "Cooking 2 mods (0 of 2 done)");
    assert_eq!(ls.steps[0].detail, None);
    ls.cook_parallel_event(1550, 1, 1, 2, 0, "b@2", "Mod B", None, true);
    ls.cook_parallel_event(2000, 0, 2, 2, 0, "a@1", "Mod A", None, true);
    assert_eq!(ls.steps[0].done, Some(2));
    assert_eq!(ls.steps[0].parts.iter().find(|p| p.key == "a@1").unwrap().ms, 1000);
    assert_eq!(ls.steps[0].parts.iter().find(|p| p.key == "b@2").unwrap().ms, 500);

    // 7. A cook that ran in the background before Play is kept with its whole time, not the part after Play.
    let mut ls = kiln_manage::start_progress::LauncherStart::new(1000, Some(vec!["a@1".into()]), None, None);
    ls.cook_parallel_event(1000, 1, 0, 1, 0, "a@1", "Mod A", None, false);
    ls.cook_took("a@1", 90_000);
    ls.cook_done(6000);
    assert_eq!(ls.steps[0].parts[0].ms, 90_000);
    assert_eq!(ls.steps[0].took_ms, Some(5000));
}

/// Measures one big mod and ten small mods (DESIGN.md section 4) across serial, background, background-idle, and Play
/// modes, printing wall time, per-mod completion times, CPU seconds, peak RSS, load averages, and combined SHA-256.
/// Only runs when `KILN_BENCH_GAME`, `KILN_BENCH_EXE`, `KILN_BENCH_BIG`, `KILN_BENCH_SMALL` are set.
#[cfg(target_os = "linux")]
#[test]
#[ignore = "a measurement, not a check"]
fn bench_one_big_and_ten_small() {
    use sha2::{Digest, Sha256};
    let (Some(game_src), Some(exe_src), Some(big_pkg), Some(small_pkg)) = (
        std::env::var_os("KILN_BENCH_GAME").map(PathBuf::from),
        std::env::var_os("KILN_BENCH_EXE").map(PathBuf::from),
        std::env::var_os("KILN_BENCH_BIG").map(PathBuf::from),
        std::env::var_os("KILN_BENCH_SMALL").map(PathBuf::from),
    ) else {
        eprintln!("skipped: set KILN_BENCH_GAME, KILN_BENCH_EXE, KILN_BENCH_BIG, KILN_BENCH_SMALL");
        return;
    };
    let mode = std::env::var("KILN_BENCH_MODE").unwrap_or_else(|_| "play".into());
    if let Some(clip) = std::env::var_os("KILN_BENCH_CLIP").map(PathBuf::from).filter(|p| p.is_file()) {
        kiln_manage::cookclips::set_helper(clip);
    }

    let root = Scratch(std::env::temp_dir().join(format!("km-bench-{mode}-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&root.0);
    let game_dir = root.0.join("game");
    std::fs::create_dir_all(game_dir.join("kiln/state")).unwrap();
    for f in ["enshrouded.kfc", "enshrouded.kfc_resources"] {
        let src = game_src.join(f);
        let dst = game_dir.join(f);
        if std::fs::hard_link(&src, &dst).is_err() {
            std::fs::copy(&src, &dst).unwrap();
        }
    }
    std::os::unix::fs::symlink(&exe_src, game_dir.join("enshrouded.exe")).unwrap();

    let unpack_zip = |pkg: &Path, dst: &Path, new_id: Option<&str>| -> String {
        let f = std::fs::File::open(pkg).unwrap();
        let mut z = zip::ZipArchive::new(f).unwrap();
        for i in 0..z.len() {
            let mut entry = z.by_index(i).unwrap();
            let Some(rel) = entry.enclosed_name() else { continue };
            let out = dst.join(rel);
            if entry.is_dir() {
                std::fs::create_dir_all(&out).unwrap();
            } else {
                if let Some(p) = out.parent() {
                    std::fs::create_dir_all(p).unwrap();
                }
                let mut w = std::fs::File::create(&out).unwrap();
                std::io::copy(&mut entry, &mut w).unwrap();
            }
        }
        let mf = dst.join("kiln.mod.json");
        let mut v: Value = serde_json::from_slice(&std::fs::read(&mf).unwrap()).unwrap();
        if let Some(id) = new_id {
            v["id"] = Value::String(id.to_string());
            v["name"] = Value::String(id.to_string());
            std::fs::write(&mf, serde_json::to_vec_pretty(&v).unwrap()).unwrap();
            id.to_string()
        } else {
            v["id"].as_str().unwrap().to_string()
        }
    };

    let game = GameInstall {
        id: format!("g-bench-{mode}"), kind: GameKind::Client, path: game_dir.clone(), exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None,
        build_id: Some("100".into()), exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
    };
    // Big mod listed FIRST in profile (worst-case plan order), followed by ten small mods.
    let big_id = unpack_zip(&big_pkg, &folder(&game, "big-mod"), None);
    let mut entries = vec![json!({ "id": &big_id, "path": "profiles/p/kiln/big-mod", "enabled": true })];
    let mut mod_ids = vec![big_id.clone()];
    let mut mod_dirs = vec![folder(&game, "big-mod")];
    for i in 0..10 {
        let id = format!("small{i}");
        unpack_zip(&small_pkg, &folder(&game, &id), Some(&id));
        entries.push(json!({ "id": &id, "path": format!("profiles/p/kiln/{id}"), "enabled": true }));
        mod_ids.push(id.clone());
        mod_dirs.push(folder(&game, &id));
    }
    put(game_dir.join("kiln/profile.json"), &json!({ "format": 1, "id": "p", "generation": 1, "mods": { "kiln": entries } }).to_string());

    let dirs = DataDirs::at(root.0.join("data"));
    let repo = Path::new(env!("CARGO_MANIFEST_DIR")).join("../..").canonicalize().unwrap();
    let locate = Locate::from_process(Some(repo), None, None);
    let tools = cooktools::locate(&locate).unwrap();

    // Sample descendant CPU ticks & RSS every 200 ms.
    let sampling = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(true));
    let s_flag = sampling.clone();
    let my_pid = std::process::id();
    let sampler = std::thread::spawn(move || {
        let mut max_cpu: BTreeMap<u32, u64> = BTreeMap::new();
        let mut peak_rss_bytes: u64 = 0;
        let mut peak_procs: usize = 0;
        while s_flag.load(Ordering::Relaxed) {
            let mut kids: BTreeMap<u32, Vec<u32>> = BTreeMap::new();
            let mut info: BTreeMap<u32, (u64, u64)> = BTreeMap::new();
            if let Ok(rd) = std::fs::read_dir("/proc") {
                for e in rd.flatten() {
                    let Some(pid) = e.file_name().to_str().and_then(|s| s.parse::<u32>().ok()) else { continue };
                    let Ok(stat) = std::fs::read_to_string(format!("/proc/{pid}/stat")) else { continue };
                    let Some(rp) = stat.rfind(')') else { continue };
                    let f: Vec<&str> = stat[rp + 2..].split_whitespace().collect();
                    if f.len() <= 21 {
                        continue;
                    }
                    let ppid: u32 = f[1].parse().unwrap_or(0);
                    let utime: u64 = f[11].parse().unwrap_or(0);
                    let stime: u64 = f[12].parse().unwrap_or(0);
                    let rss_pages: u64 = f[21].parse().unwrap_or(0);
                    kids.entry(ppid).or_default().push(pid);
                    info.insert(pid, (utime + stime, rss_pages * 4096));
                }
            }
            let mut stack = vec![my_pid];
            let mut rss_now = 0u64;
            let mut proc_now = 0usize;
            while let Some(p) = stack.pop() {
                if let Some(cs) = kids.get(&p) {
                    for &c in cs {
                        stack.push(c);
                        proc_now += 1;
                        if let Some(&(cpu, rss)) = info.get(&c) {
                            rss_now += rss;
                            let e = max_cpu.entry(c).or_insert(0);
                            *e = (*e).max(cpu);
                        }
                    }
                }
            }
            peak_rss_bytes = peak_rss_bytes.max(rss_now);
            peak_procs = peak_procs.max(proc_now);
            std::thread::sleep(Duration::from_millis(200));
        }
        let hz = unsafe { libc::sysconf(libc::_SC_CLK_TCK) }.max(1) as f64;
        let cpu_s = max_cpu.values().sum::<u64>() as f64 / hz;
        (cpu_s, max_cpu.len(), peak_procs, peak_rss_bytes / (1024 * 1024))
    });

    let load = || std::fs::read_to_string("/proc/loadavg").unwrap_or_default().trim().to_string();
    let load_before = load();
    let t0 = Instant::now();
    let mut done_times: Vec<(String, f64)> = Vec::new();
    let pdir = root.0.join("places");
    // SAFETY: isolated places dir for this benchmark process and its child tools.
    unsafe { std::env::set_var(cook_pool::ENV_PLACES, &pdir) };

    let result_ids: Vec<(String, bool)> = match mode.as_str() {
        "serial" => {
            let jobs = cook::plan(&game).unwrap();
            let opts = CookOptions { game: Some(game_dir.clone()), force: true, clean: true, limits: cook::Limits::BACKGROUND, low_priority: true, ..CookOptions::default() };
            let r = cook::cook_mods(&game, &jobs, Ok(()), &mut |j, line| {
                let res = cook::cook_job(&dirs, &game, &tools, &opts, j, line, &|| false);
                done_times.push((j.id.clone(), t0.elapsed().as_secs_f64()));
                res
            }, &mut |_, _, _, _| {}, &|| false).unwrap();
            r.mods.into_iter().map(|m| (m.id, m.ok)).collect()
        }
        "background" => {
            let ahead = Ahead::default();
            let times = Mutex::new(Vec::<(String, f64)>::new());
            // Track finish times by polling cooked.json cleanly from a tiny watcher.
            let done_watch = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(true));
            let dw = done_watch.clone();
            let gd = game_dir.clone();
            let r = std::thread::scope(|s| {
                let w = s.spawn(|| {
                    let mut seen = std::collections::HashSet::new();
                    while dw.load(Ordering::Relaxed) {
                        for id in cook::read_state(&gd).mods.keys() {
                            if seen.insert(id.clone()) {
                                times.lock().unwrap().push((id.clone(), t0.elapsed().as_secs_f64()));
                            }
                        }
                        std::thread::sleep(Duration::from_millis(50));
                    }
                });
                let r = ahead.pass(&dirs, &game, &locate, &mut |_, _, _, _| {}, &|| false);
                dw.store(false, Ordering::Relaxed);
                w.join().unwrap();
                r
            });
            done_times = times.into_inner().unwrap();
            assert_eq!(r.stop, Stop::Done);
            r.run.mods.into_iter().map(|m| (m.id, m.ok)).collect()
        }
        "background_free" => {
            let jobs = cook::plan(&game).unwrap();
            let bg = give_way::background(&[&dirs.root, &game_dir]).unwrap().unwrap();
            let budget = Budget { other_game_busy: Some(false), places_dir: Some(pdir.clone()), ..Budget::detect() };
            let out = cook_pool::run_with_budget(
                &game, &jobs, PoolMode::Background { data_root: &dirs.root, round_bg: &bg }, &budget,
                tools.version().as_deref(), &|_| None,
                &|j, low, line, halt| {
                    let opts = CookOptions { game: Some(game_dir.clone()), force: true, clean: true, limits: cook::Limits::BACKGROUND, low_priority: low, ..CookOptions::default() };
                    cook::cook_job(&dirs, &game, &tools, &opts, j, line, halt)
                },
                &|| Ok(false), &|| false, &|_| true,
                &mut |ev| {
                    if let cook_pool::PoolEvent::End { job, cooked: Some(_), .. } = ev {
                        done_times.push((job.id.clone(), t0.elapsed().as_secs_f64()));
                    }
                },
                &|| false,
            );
            assert_eq!(out.stop, PoolStop::Done);
            out.mods.into_iter().map(|(m, _)| (m.id, m.ok)).collect()
        }
        "play" => {
            let times = Mutex::new(Vec::<(String, f64)>::new());
            let done_watch = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(true));
            let dw = done_watch.clone();
            let gd = game_dir.clone();
            let r = std::thread::scope(|s| {
                let w = s.spawn(|| {
                    let mut seen = std::collections::HashSet::new();
                    while dw.load(Ordering::Relaxed) {
                        for id in cook::read_state(&gd).mods.keys() {
                            if seen.insert(id.clone()) {
                                times.lock().unwrap().push((id.clone(), t0.elapsed().as_secs_f64()));
                            }
                        }
                        std::thread::sleep(Duration::from_millis(50));
                    }
                });
                let r = cook::cook_due(&dirs, &game, None, &locate, &mut |_, _, _, _| {}, &|| false).unwrap();
                dw.store(false, Ordering::Relaxed);
                w.join().unwrap();
                r
            });
            done_times = times.into_inner().unwrap();
            r.mods.into_iter().map(|m| (m.id, m.ok)).collect()
        }
        other => panic!("unknown KILN_BENCH_MODE {other}"),
    };

    let wall = t0.elapsed().as_secs_f64();
    let load_after = load();
    sampling.store(false, Ordering::Relaxed);
    let (cpu_s, total_procs, peak_procs, peak_rss_mb) = sampler.join().unwrap();
    // SAFETY: clean up env override.
    unsafe { std::env::remove_var(cook_pool::ENV_PLACES) };

    // Verify all 11 succeeded and keep plan order (masking big_id in any assertion output).
    let label = |id: &str| if id == big_id { "big-mod".to_string() } else { id.to_string() };
    let got_labeled: Vec<(String, bool)> = result_ids.iter().map(|(id, ok)| (label(id), *ok)).collect();
    let expected_order: Vec<(String, bool)> = mod_ids.iter().map(|id| (label(id), true)).collect();
    assert_eq!(got_labeled, expected_order, "plan order and ok status");

    // Hash every cooked file across all 11 mods.
    let mut files: Vec<(String, Vec<u8>)> = Vec::new();
    fn walk_cooked(root: &Path, dir: &Path, out: &mut Vec<(String, Vec<u8>)>) {
        for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
            let p = e.path();
            if p.is_dir() {
                walk_cooked(root, &p, out);
            } else if p.is_file() {
                let rel = p.strip_prefix(root).unwrap().to_string_lossy().replace('\\', "/");
                out.push((rel, std::fs::read(&p).unwrap()));
            }
        }
    }
    for dir in &mod_dirs {
        let c = dir.join("assets/cooked");
        if c.is_dir() {
            walk_cooked(&game_dir, &c, &mut files);
        }
    }
    files.sort_by(|a, b| a.0.cmp(&b.0));
    let total_bytes: usize = files.iter().map(|(_, b)| b.len()).sum();
    let mut h = Sha256::new();
    for (rel, bytes) in &files {
        h.update(rel.as_bytes());
        h.update(Sha256::digest(bytes));
    }
    let combined = kiln_manage::hash::hex(&h.finalize()[..8]);

    let small_times: Vec<f64> = done_times.iter().filter(|(id, _)| id.starts_with("small")).map(|(_, t)| *t).collect();
    let small_min = small_times.iter().copied().fold(f64::INFINITY, f64::min);
    let small_max = small_times.iter().copied().fold(0.0f64, f64::max);
    let big_t = done_times.iter().find(|(id, _)| *id == big_id).map(|(_, t)| *t).unwrap_or(wall);

    println!("BENCH[{mode}]: load_before=({load_before}) load_after=({load_after})");
    for (id, t) in &done_times {
        println!("BENCH[{mode}]: ready {} at {t:.2} s", label(id));
    }
    println!(
        "BENCH[{mode}]: wall={wall:.2} s, small_ready={small_min:.2}..{small_max:.2} s, big_ready={big_t:.2} s, cpu={cpu_s:.1} s, procs_seen={total_procs}, peak_procs={peak_procs}, peak_rss={peak_rss_mb} MB, files={}, bytes={total_bytes}, hash={combined}",
        files.len()
    );
}
