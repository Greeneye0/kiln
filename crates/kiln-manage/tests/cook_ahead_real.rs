//! The background cook (kiln_manage::cook_ahead) with the real cook tools, a real Python and real packages: stopped at
//! every moment of a cook, with a second mod, a removal, a game, a killed launcher and files another program has open.
//! Only where `KILN_TRIAL` names a folder that holds
//!
//!   in/game/     enshrouded.exe, .kfc, .kfc_resources of the game (read as data only, never started)
//!   in/mods/     the `.kiln` packages; the largest file is the one that is interrupted, the smallest that cooks joins it
//!   in/python/   the Python the launcher ships (Windows); elsewhere python3 of the system
//!
//! and one case at a time (`--test-threads 1`): they share the machine. Each prints what it measured. Build with
//! `KILN_COOK_HELPERS` for a package with sounds. `KILN_TRIAL_BASE`: another name of the folder the cases work in.
#![cfg(all(feature = "zip", feature = "cooktools"))]

use kiln_manage::cook::{self, CookRun};
use kiln_manage::cook_ahead::{Ahead, Round, Stop};
use kiln_manage::cooktools::Locate;
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use kiln_manage::task::NoProgress;
use kiln_manage::{library, quick, state};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

fn trial() -> Option<PathBuf> {
    let t = std::env::var_os("KILN_TRIAL").map(PathBuf::from).filter(|t| t.join("in/mods").is_dir());
    if t.is_none() {
        eprintln!("skipped: KILN_TRIAL names no folder with the trial's files");
    }
    t
}

struct World {
    input: PathBuf,
    root: PathBuf,
    dirs: DataDirs,
    game: GameInstall,
    locate: Locate,
    keep: bool,
}

impl Drop for World {
    fn drop(&mut self) {
        if !self.keep {
            let _ = kiln_manage::util::make_tree_writable(&self.root);
            for _ in 0..40 {
                if std::fs::remove_dir_all(&self.root).is_ok() || !self.root.exists() {
                    break;
                }
                std::thread::sleep(Duration::from_millis(250));
            }
        }
    }
}

fn world(name: &str) -> Option<World> {
    let t = trial()?;
    let base = std::env::var("KILN_TRIAL_BASE").unwrap_or_else(|_| "run".into());
    let w = at(&t, &t.join(base).join(name), false);
    let _ = std::fs::remove_dir_all(&w.root);
    std::fs::create_dir_all(w.game.path.join("kiln/state")).unwrap();
    for f in ["enshrouded.exe", "enshrouded.kfc", "enshrouded.kfc_resources"] {
        std::fs::hard_link(w.input.join("game").join(f), w.game.path.join(f)).unwrap();
    }
    Some(w)
}

fn at(trial: &Path, root: &Path, keep: bool) -> World {
    let input = trial.join("in");
    let dirs = DataDirs::at(root.join("data"));
    let python = Some(input.join("python/python.exe")).filter(|p| cfg!(windows) && p.is_file());
    let path = if python.is_some() { None } else { std::env::var_os("PATH") };
    let locate = Locate { cache: Some(dirs.root.join("cooktools")), python, path, ..Locate::default() };
    let game = GameInstall { id: "g-trial".into(), kind: GameKind::Client, path: root.join("Enshrouded"), exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: if cfg!(windows) { Platform::Windows } else { Platform::Proton }, prefix: None,
        build_id: Some("100".into()), exe_sha256: None, steam_flavor: None, path_mode: if cfg!(windows) { PathMode::Native } else { PathMode::Copy },
        source: "manual".into() };
    World { input, root: root.to_path_buf(), dirs, game, locate, keep }
}

impl World {
    /// The packages, the largest first.
    fn packages(&self) -> Vec<PathBuf> {
        let mut v: Vec<(u64, PathBuf)> = std::fs::read_dir(self.input.join("mods")).unwrap().flatten()
            .map(|e| (e.metadata().unwrap().len(), e.path())).collect();
        // `KILN_TRIAL_FIRST`: part of the name of the package that is interrupted
        let first = std::env::var("KILN_TRIAL_FIRST").unwrap_or_default();
        v.sort_by_key(|(len, p)| (first.is_empty() || !p.to_string_lossy().contains(&first), std::cmp::Reverse(*len)));
        v.into_iter().map(|x| x.1).collect()
    }

    fn add(&self, package: &Path) -> library::LibraryRef {
        let r = quick::add(&self.dirs, &self.game, &[package.to_path_buf()], &mut NoProgress).unwrap();
        r.import.imported.first().or(r.import.existing.first()).unwrap_or_else(|| panic!("{:?}", r.import)).clone()
    }

    fn pass(&self, ahead: &Ahead) -> Round {
        ahead.pass(&self.dirs, &self.game, &self.locate, &mut said(), &|| false)
    }

    /// The cook Play does itself.
    fn play_cook(&self) -> CookRun {
        cook::cook_due(&self.dirs, &self.game, None, &self.locate, &mut said(), &|| false).unwrap()
    }

    fn due(&self) -> Vec<String> {
        cook::plan(&self.game).unwrap().into_iter().filter(|j| j.reason.is_some()).map(|j| j.id).collect()
    }

    fn folder(&self, id: &str) -> PathBuf {
        cook::plan(&self.game).unwrap().into_iter().find(|j| j.id == id).unwrap_or_else(|| panic!("no job for {id}")).folder
    }

    /// All cooked files of all mods and the game's cook state, each with its hash.
    fn cooked(&self) -> BTreeMap<String, String> {
        let mut out = BTreeMap::new();
        for sub in ["Enshrouded/kiln/data", "Enshrouded/kiln/state"] {
            walk(&self.root.join(sub), &mut |f| {
                let name = f.strip_prefix(&self.root).unwrap().to_string_lossy().replace('\\', "/");
                if (name.contains("/assets/") || name.contains("/state/")) && !name.ends_with(".lock") {
                    let hash = kiln_manage::hash::sha256_file(f).map(|h| h.0).unwrap_or_else(|e| format!("unreadable: {}", e.message));
                    out.insert(name, hash);
                }
            });
        }
        out
    }

    /// The cook tools' processes that run (their Python is the trial's own).
    fn tools(&self) -> usize {
        match &self.locate.python {
            // (an error: one is just ending, and Windows no longer says which it is)
            Some(p) => kiln_manage::proc::find_exe_all(p.parent().unwrap(), "python.exe").map_or(1, |v| v.len())
                + kiln_manage::proc::find_named("kiln-soundcook.exe").unwrap().len(),
            None => 0,
        }
    }

    /// What a cook set aside in the mod's `assets`.
    fn aside(&self, assets: &Path) -> Option<PathBuf> {
        std::fs::read_dir(assets).into_iter().flatten().flatten().map(|e| e.path())
            .find(|p| p.file_name().unwrap().to_string_lossy().starts_with(".kiln-cooked-prev-") && p.join("cooked").is_dir())
    }

    /// The `assets` of the mod, how many files are where, and what its receipts say.
    fn state_of(&self, folder: &Path) -> String {
        let mut out = format!("receipts (files listed, all as made): {:?};", cook::check_receipts(&self.game.path, folder));
        for e in std::fs::read_dir(folder.join("assets")).into_iter().flatten().flatten() {
            let mut n = 0;
            walk(&e.path(), &mut |_| n += 1);
            out += &format!(" {} ({n} files)", e.file_name().to_string_lossy());
        }
        out
    }

    fn nothing_runs(&self, when: &str) {
        assert_eq!(self.tools(), 0, "{when}: a tool still runs");
    }

    /// Another build of the game: every mod is due again, its old cooked files still there.
    fn update_game(&mut self) {
        let n: u32 = self.game.build_id.as_ref().unwrap().parse().unwrap();
        self.game.build_id = Some((n + 1).to_string());
    }
}

/// With `KILN_TRIAL_LINES`: what the tools say, each line with its time.
fn said() -> impl FnMut(usize, usize, &cook::CookJob, Option<&str>) {
    let (since, show) = (Instant::now(), std::env::var_os("KILN_TRIAL_LINES").is_some());
    move |_, _, job, line| {
        if show {
            println!("  {:>7.1} s {} {}", since.elapsed().as_secs_f64(), job.id, line.unwrap_or("begins"));
        }
    }
}

fn walk(at: &Path, each: &mut dyn FnMut(&Path)) {
    for e in std::fs::read_dir(at).into_iter().flatten().flatten() {
        if e.path().is_dir() { walk(&e.path(), each) } else { each(&e.path()) }
    }
}

fn differs(have: &BTreeMap<String, String>, want: &BTreeMap<String, String>) -> Vec<String> {
    have.iter().filter(|(k, v)| want.get(*k) != Some(v)).map(|(k, _)| format!("not as before: {k}"))
        .chain(want.keys().filter(|k| !have.contains_key(*k)).map(|k| format!("gone: {k}"))).take(12).collect()
}

fn same(have: &BTreeMap<String, String>, want: &BTreeMap<String, String>, when: &str) {
    assert!(differs(have, want).is_empty(), "{when}: {:#?}", differs(have, want));
}

/// Only the cooked files (a receipt and a record have a time in them).
fn files_only(of: &BTreeMap<String, String>) -> BTreeMap<String, String> {
    of.iter().filter(|(k, _)| k.contains("/assets/")).map(|(k, v)| (k.clone(), v.clone())).collect()
}

fn ms(since: Instant) -> u128 {
    since.elapsed().as_millis()
}

fn wait_for(what: &str, limit: Duration, mut ready: impl FnMut() -> bool) {
    let until = Instant::now() + limit;
    while !ready() {
        assert!(Instant::now() < until, "waited {limit:?} for {what}");
        std::thread::sleep(Duration::from_millis(10));
    }
}

/// A cook that was stopped left everything as `before`; one that had just ended made the same files anew, and the mod is
/// due again for the next moment. -> whether it was stopped
fn as_before(w: &mut World, before: &mut BTreeMap<String, String>, when: &str) -> bool {
    if !w.due().is_empty() {
        same(&w.cooked(), before, when);
        return true;
    }
    same(&files_only(&w.cooked()), &files_only(before), when);
    w.update_game();
    *before = w.cooked();
    false
}

/// The mods cooked once, as at Play; -> (how long that took, what it made).
fn cooked_once(w: &World, packages: &[PathBuf]) -> (Duration, BTreeMap<String, String>) {
    for p in packages {
        w.add(p);
    }
    let since = Instant::now();
    let run = w.play_cook();
    assert!(run.mods.iter().all(|m| m.ok), "{run:#?}");
    let took = since.elapsed();
    assert!(w.due().is_empty(), "{:?}", w.due());
    (took, w.cooked())
}

#[test]
fn a_the_same_files_as_a_cook_at_play() {
    let (Some(play), Some(ahead)) = (world("play"), world("ahead")) else { return };
    for p in play.packages() {
        let since = Instant::now();
        play.add(&p);
        let added = ms(since);
        let since = Instant::now();
        let run = play.play_cook();
        println!("PLAY  {}: add {added} ms, cook {} ms, {:?}", p.file_name().unwrap().to_string_lossy(), ms(since),
            run.mods.iter().map(|m| (m.id.as_str(), m.ok, m.error.as_deref())).collect::<Vec<_>>());
        assert!(run.mods.iter().all(|m| m.ok));
    }
    let a = Ahead::default();
    for p in ahead.packages() {
        ahead.add(&p);
        let since = Instant::now();
        let r = ahead.pass(&a);
        println!("AHEAD {}: {} ms, {:?} {:?}", p.file_name().unwrap().to_string_lossy(), ms(since), r.stop,
            r.run.mods.iter().map(|m| (m.id.as_str(), m.ok, m.error.as_deref())).collect::<Vec<_>>());
        assert!(r.stop == Stop::Done && r.run.mods.iter().all(|m| m.ok));
    }
    ahead.nothing_runs("after the cook");
    let (one, two) = (files_only(&play.cooked()), files_only(&ahead.cooked()));
    println!("{} files each", one.len());
    assert!(!one.is_empty());
    same(&two, &one, "a background cook against Play's");
    assert!(play.due().is_empty() && ahead.due().is_empty());
}

/// Somebody takes the game's lock (Play, an install) at many moments of a cook, the first ones while the tools are
/// unpacked: at once, with every file as before the cook and no tool left.
#[test]
fn b_whoever_comes_gets_the_game_as_it_was() {
    let Some(mut w) = world("ask") else { return };
    let (whole, _) = cooked_once(&w, &w.packages()[..1]);
    w.update_game();
    let mut before = w.cooked();
    let folder = w.folder(&w.due()[0]);
    let ahead = Ahead::default();
    let mut waits = Vec::new();
    // `KILN_TRIAL_PARTS`: other moments (a mod that cooks for minutes)
    let parts = std::env::var("KILN_TRIAL_PARTS").ok().filter(|p| !p.is_empty())
        .map(|p| p.split(',').map(|x| x.parse().unwrap()).collect())
        .unwrap_or(vec![0.0, 0.02, 0.05, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.85, 0.9]);
    println!("ASK the whole cook takes {} ms", whole.as_millis());
    for (n, part) in parts.into_iter().enumerate() {
        if n < 2 {
            let _ = std::fs::remove_dir_all(w.dirs.root.join("cooktools")); // unpacked again
        }
        let (waited, ran, finished, stop) = std::thread::scope(|s| {
            let round = s.spawn(|| w.pass(&ahead));
            std::thread::sleep(whole.mul_f64(part) + Duration::from_millis(30));
            let ran = w.tools();
            let since = Instant::now();
            let held = state::lock_game(&w.game.path, Duration::from_secs(10), &|| false).unwrap_or_else(|e| panic!("refused at {part}: {}", e.message));
            let waited = ms(since);
            assert!(w.aside(&folder.join("assets")).is_none(), "asked at {part}: a set-aside stayed while the lock is held");
            // cooktools::locate probes Python outside the game lock, and a tool that just exited can still be closing
            wait_for("a probe to end", Duration::from_secs(2), || w.tools() == 0);
            let finished = w.due().is_empty();
            if finished {
                same(&files_only(&w.cooked()), &files_only(&before), &format!("asked at {part} of the cook"));
                assert!(cook::check_receipts(&w.game.path, &folder).1, "asked at {part}: receipts do not fit");
            } else {
                same(&w.cooked(), &before, &format!("asked at {part} of the cook"));
            }
            drop(held);
            (waited, ran, finished, round.join().unwrap().stop)
        });
        println!("ASK at {:>5.1} s: {ran} tool(s) ran, lock after {waited} ms, {stop:?}", whole.mul_f64(part).as_secs_f64());
        waits.push(waited);
        assert!(waited < 10_000, "{waited} ms");
        if finished || stop == Stop::Done {
            w.update_game(); // the cook had ended just before the ask, or ran to its end afterwards
            before = w.cooked();
        }
    }
    println!("ASK longest {} ms", waits.iter().max().unwrap());
    let r = w.pass(&ahead);
    assert!(r.stop == Stop::Done && r.run.mods.iter().all(|m| m.ok), "{r:?}");
    same(&files_only(&w.cooked()), &files_only(&before), "cooked at last");
}

/// Play comes in the middle of the cook: it waits for that mod instead of cooking it again; canceled, it goes on at once.
#[test]
fn b_play_joins_the_cook() {
    let Some(mut w) = world("join") else { return };
    let (whole, _) = cooked_once(&w, &w.packages()[..1]);
    for cancel in [false, true] {
        w.update_game();
        let before = w.cooked();
        let ahead = Ahead::default();
        std::thread::scope(|s| {
            let round = s.spawn(|| w.pass(&ahead));
            wait_for("the tools", Duration::from_secs(60), || w.tools() > 0);
            std::thread::sleep(whole.mul_f64(0.3));
            let since = Instant::now();
            let joined = ahead.join(&mut |_, _, _, _| {}, &|| cancel && since.elapsed() > Duration::from_secs(1));
            let waited = ms(since);
            w.nothing_runs("joined");
            if cancel {
                same(&w.cooked(), &before, "canceled");
            } else {
                assert!(w.due().is_empty(), "{:?}", w.due());
            }
            drop(joined);
            println!("JOIN{} after {waited} ms: {:?}", if cancel { ", canceled after a second," } else { "" }, round.join().unwrap().stop);
        });
    }
}

/// The launcher is closed: it waits 3 s at most for the cook to stop (its `LEAVE_WAIT`).
#[test]
fn b_the_launcher_is_closed() {
    let Some(mut w) = world("closed") else { return };
    let (whole, _) = cooked_once(&w, &w.packages()[..1]);
    w.update_game();
    let mut before = w.cooked();
    let folder = w.folder(&w.due()[0]);
    let mut stopped = 0;
    for part in [0.02, 0.1, 0.2, 0.4, 0.5, 0.6, 0.75] {
        let ahead = Ahead::default();
        std::thread::scope(|s| {
            let round = s.spawn(|| w.pass(&ahead));
            wait_for("the cook", Duration::from_secs(60), || w.aside(&folder.join("assets")).is_some());
            std::thread::sleep(whole.mul_f64(part));
            let ran = w.tools();
            let since = Instant::now();
            ahead.stop(Duration::from_secs(3));
            let waited = ms(since);
            w.nothing_runs("closed");
            let then = w.cooked();
            let stop = round.join().unwrap().stop;
            println!("CLOSE at {part}: {ran} tool(s) ran, over after {waited} ms, {stop:?}");
            assert!(waited < 3000, "the launcher would have left before the cook had stopped");
            same(&w.cooked(), &then, "after the launcher would have left");
        });
        stopped += as_before(&mut w, &mut before, &format!("closed at {part}")) as usize;
    }
    assert!(stopped >= 3, "only {stopped} times in the middle of a cook");
}

#[test]
fn c_a_second_mod_a_removal_and_the_same_mod_again() {
    let mut removed_amid = 0;
    for after in [600, 1500, 3000, 4500] {
        let Some(w) = world("second") else { return }; // (a mod installed again still has its cooked files)
        let p = w.packages();
        let (large, small) = (p.first().unwrap(), p.last().unwrap());
        let ahead = Ahead::default();
        let entry = w.add(large);
        let amid = std::thread::scope(|s| {
            // the mod that cooks is removed
            let round = s.spawn(|| w.pass(&ahead));
            std::thread::sleep(Duration::from_millis(after));
            let since = Instant::now();
            let gone = library::remove_many(&w.dirs, &[entry], true).unwrap();
            println!("REMOVE after {after} ms: {} ms, {} removed, {:?}", ms(since), gone.removed.len(), gone.failed);
            assert!(gone.failed.is_empty() && gone.removed.len() == 1);
            let r = round.join().unwrap();
            println!("  that round: {:?} {:?}", r.stop, r.run.mods);
            assert!(r.run.mods.iter().all(|m| m.ok), "{r:?}");
            w.nothing_runs("after the removal");
            // installed again, and a second mod while it cooks
            w.add(large);
            let round = s.spawn(|| w.pass(&ahead));
            std::thread::sleep(Duration::from_millis(after));
            let since = Instant::now();
            w.add(small);
            println!("SECOND after {after} ms: added in {} ms", ms(since));
            println!("  that round: {:?}", round.join().unwrap().stop);
            r.stop != Stop::Done
        });
        removed_amid += amid as usize;
        let since = Instant::now();
        let r = w.pass(&ahead);
        println!("AGAIN: {} ms, {:?} {:?}", ms(since), r.stop, r.run.mods.iter().map(|m| (m.id.as_str(), m.ok)).collect::<Vec<_>>());
        assert!(r.stop == Stop::Done && r.run.mods.iter().all(|m| m.ok), "{r:?}");
        assert!(w.due().is_empty(), "{:?}", w.due());
        // (a mod with effects only has nothing to list)
        let made: Vec<_> = cook::plan(&w.game).unwrap().into_iter().map(|j| cook::check_receipts(&w.game.path, &j.folder)).collect();
        assert!(made.iter().all(|m| m.1) && made.iter().any(|m| m.0 > 0), "{made:?}");
    }
    assert!(removed_amid >= 2, "only {removed_amid} times in the middle of a cook");
}

/// A stand-in with the game's file name in the game's folder (the real file is set aside; it is never started).
#[test]
fn d_the_cook_waits_while_the_game_runs() {
    let Some(mut w) = world("game") else { return };
    if !cfg!(windows) {
        return;
    }
    let (whole, _) = cooked_once(&w, &w.packages()[..1]);
    w.update_game();
    let mut before = w.cooked();
    let mut stopped = 0;
    let ahead = Ahead::default();
    let assets = w.folder(&w.due()[0]).join("assets");
    let (exe, real) = (w.game.path.join("enshrouded.exe"), w.game.path.join("the-real-file.dat"));
    for part in [0.05, 0.2, 0.4, 0.7] {
        std::thread::scope(|s| {
            let round = s.spawn(|| w.pass(&ahead));
            wait_for("the cook", Duration::from_secs(60), || w.aside(&assets).is_some());
            std::thread::sleep(whole.mul_f64(part));
            std::fs::rename(&exe, &real).unwrap();
            std::fs::copy(std::env::var_os("SystemRoot").map(PathBuf::from).unwrap().join("System32/PING.EXE"), &exe).unwrap();
            let mut game = Command::new(&exe).args(["-n", "120", "127.0.0.1"]).stdout(Stdio::null()).stdin(Stdio::null()).spawn().unwrap();
            let since = Instant::now();
            let r = round.join().unwrap();
            let took = ms(since);
            w.nothing_runs("the game runs");
            let again = w.pass(&ahead).stop;
            game.kill().unwrap();
            game.wait().unwrap();
            wait_for("the stand-in's file", Duration::from_secs(10), || std::fs::remove_file(&exe).is_ok());
            std::fs::rename(&real, &exe).unwrap();
            println!("GAME at {part}: {:?} within {took} ms, while it runs {again:?}", r.stop);
            assert_eq!(again, Stop::Running);
            assert!(matches!(r.stop, Stop::Running | Stop::Done), "{:?}", r.stop);
        });
        stopped += as_before(&mut w, &mut before, &format!("the game ran at {part}")) as usize;
    }
    assert!(stopped >= 2, "only {stopped} times in the middle of a cook");
    let r = w.pass(&ahead);
    println!("GAME ended: {:?} {:?}", r.stop, r.run.mods.iter().map(|m| m.ok).collect::<Vec<_>>());
    assert!(r.stop == Stop::Done && r.run.mods.len() == 1 && r.run.mods[0].ok);
}

/// The launcher's part in a process of its own ([`e_a_killed_launcher_leaves_nothing_running`]).
#[test]
#[ignore = "a part of another test"]
fn child_pass() {
    let (Some(t), Some(root)) = (trial(), std::env::var_os("KILN_TRIAL_CHILD")) else { return };
    let mut w = at(&t, Path::new(&root), true);
    w.game.build_id = std::env::var("KILN_TRIAL_BUILD").ok();
    println!("child: {:?}", w.pass(&Ahead::default()).stop);
}

/// Holds `KILN_TRIAL_HOLD` open (`KILN_TRIAL_SHARE`: what others may do meanwhile) until it is killed. The name may be
/// a folder: then the first file that appears in it.
#[test]
#[ignore = "a part of another test"]
fn child_hold() {
    let Some(at) = std::env::var_os("KILN_TRIAL_HOLD").map(PathBuf::from) else { return };
    let until = Instant::now() + Duration::from_secs(300);
    let mut open = std::fs::OpenOptions::new();
    open.read(true);
    #[cfg(windows)]
    std::os::windows::fs::OpenOptionsExt::share_mode(&mut open, std::env::var("KILN_TRIAL_SHARE").unwrap().parse().unwrap());
    while Instant::now() < until {
        let mut found = Vec::new();
        if at.is_dir() { walk(&at, &mut |f| if !f.to_string_lossy().ends_with(".cook-tmp") { found.push(f.to_path_buf()) }) } else { found.push(at.clone()) }
        if let Some((f, _file)) = found.iter().find_map(|f| open.open(f).ok().map(|x| (f, x))) {
            std::fs::write(std::env::var_os("KILN_TRIAL_SAY").unwrap(), f.to_string_lossy().as_bytes()).unwrap();
            std::thread::sleep(until - Instant::now());
        }
        std::thread::sleep(Duration::from_millis(1));
    }
}

fn child(test: &str, env: &[(&str, &std::ffi::OsStr)]) -> Child {
    let mut c = Command::new(std::env::current_exe().unwrap());
    c.args(["--exact", test, "--ignored", "--nocapture"]).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null());
    for (k, v) in env {
        c.env(k, v);
    }
    c.spawn().unwrap()
}

/// Ends the child when the test ends, however it does.
struct Ends(Child);
impl Drop for Ends {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

#[test]
fn e_a_killed_launcher_leaves_nothing_running() {
    let Some(mut w) = world("killed") else { return };
    let (whole, _) = cooked_once(&w, &w.packages()[..1]);
    w.update_game();
    let before = w.cooked();
    let folder = cook::plan(&w.game).unwrap()[0].folder.clone();
    println!("  before: {}", w.state_of(&folder));
    for part in [0.02, 0.2, 0.4, 0.6, 0.75] {
        let mut launcher = Ends(child("child_pass", &[("KILN_TRIAL_CHILD", w.root.as_os_str()), ("KILN_TRIAL_BUILD", w.game.build_id.as_ref().unwrap().as_ref())]));
        wait_for("the child's cook", Duration::from_secs(60), || w.aside(&folder.join("assets")).is_some());
        std::thread::sleep(whole.mul_f64(part));
        let ran = w.tools();
        launcher.0.kill().unwrap();
        launcher.0.wait().unwrap();
        let since = Instant::now();
        wait_for("its tools to end", Duration::from_secs(10), || w.tools() == 0);
        let gone = ms(since);
        // the next launcher, before it cooks: Play asks right away
        let ahead = Ahead::default();
        println!("  killed at {part} with {ran} tool(s), gone after {gone} ms: {}", w.state_of(&folder));
        let waited = std::thread::scope(|s| {
            let round = s.spawn(|| w.pass(&ahead));
            std::thread::sleep(Duration::from_millis(3000));
            let since = Instant::now();
            let held = state::lock_game(&w.game.path, Duration::from_secs(10), &|| false).expect("never refused");
            let waited = ms(since);
            w.nothing_runs("asked after a kill");
            println!("  asked after the restart: {}", w.state_of(&folder));
            // (killed between its receipt and its record, a cook's new files stay, with the new receipt)
            same(&files_only(&w.cooked()), &files_only(&before), &format!("killed at {part}, then asked"));
            assert!(cook::check_receipts(&w.game.path, &folder).1, "killed at {part}: the receipts do not fit the files");
            drop(held);
            round.join().unwrap();
            waited
        });
        println!("KILL at {part}: put right, lock after {waited} ms");
    }
    let r = w.pass(&Ahead::default());
    assert!(r.stop == Stop::Done && r.run.mods.iter().all(|m| m.ok), "{r:?}");
    same(&files_only(&w.cooked()), &files_only(&before), "cooked after the kills");
}

/// Another program has a file of the mod open while the cook is stopped: Play gets its lock, every file that is free is
/// as before, and once the file is free all of them are. Play's own cook meanwhile fails at most, and the start goes on.
#[test]
fn f_a_file_somebody_else_has_open() {
    let Some(mut w) = world("open") else { return };
    if !cfg!(windows) {
        return;
    }
    let (whole, _) = cooked_once(&w, &w.packages()[..1]);
    w.update_game();
    let id = cook::plan(&w.game).unwrap()[0].id.clone();
    let assets = w.folder(&id).join("assets");
    let say = w.root.join("held.txt");
    // (what is held, how: 1 read, 7 read+write+delete, how long after the ask; None: until the end of the case)
    for (new, share, long) in [(true, "7", None), (true, "1", Some(1000)), (true, "1", None), (false, "1", None), (false, "7", None)] {
        let _ = std::fs::remove_file(&say);
        let before = w.cooked();
        let ahead = Ahead::default();
        // an old file: the largest cooked one, held from before the cook began to its end
        let old = {
            let mut all = Vec::new();
            walk(&assets.join("cooked"), &mut |f| all.push((f.metadata().unwrap().len(), f.to_path_buf())));
            all.into_iter().max().unwrap().1
        };
        let name = format!("{} file, share {share}, held {long:?} ms", if new { "new" } else { "old" });
        std::thread::scope(|s| {
            let round = s.spawn(|| w.pass(&ahead));
            wait_for("the cook", Duration::from_secs(60), || w.aside(&assets).is_some());
            let at = if new { assets.join("cooked") } else {
                // the old file where the cook set it aside
                w.aside(&assets).unwrap().join("cooked").join(old.strip_prefix(assets.join("cooked")).unwrap())
            };
            let holder = Ends(child("child_hold", &[("KILN_TRIAL_HOLD", at.as_os_str()), ("KILN_TRIAL_SHARE", share.as_ref()), ("KILN_TRIAL_SAY", say.as_os_str())]));
            wait_for("a file to hold", whole + Duration::from_secs(30), || std::fs::read(&say).is_ok_and(|b| !b.is_empty()));
            let held_file = std::fs::read_to_string(&say).unwrap();
            let mut holder = Some(holder);
            if let Some(long) = long {
                let held = holder.take();
                s.spawn(move || {
                    std::thread::sleep(Duration::from_millis(long));
                    drop(held);
                });
            }
            let since = Instant::now();
            let lock = state::lock_game(&w.game.path, Duration::from_secs(10), &|| false).expect("never refused");
            let waited = ms(since);
            w.nothing_runs("asked");
            let wrong = differs(&w.cooked(), &before);
            println!("  {}", w.state_of(assets.parent().unwrap()));
            drop(lock);
            let stop = round.join().unwrap().stop;
            println!("OPEN {name}: {}\n  lock after {waited} ms, {stop:?}, {} not as before {:?}", Path::new(&held_file).file_name().unwrap().to_string_lossy(), wrong.len(), wrong);
            assert!(waited < 20_000);
            // what is not as before is only the file that is held, and what is kept of the old one
            let base = Path::new(&held_file).file_name().unwrap().to_string_lossy().into_owned();
            assert!(wrong.iter().all(|l| l.ends_with(&base)), "{wrong:#?}");
            if long.is_none() {
                let since = Instant::now();
                let run = w.play_cook();
                println!("  Play's cook with it still open: {} ms, {:?}", ms(since), run.mods.iter().map(|m| (m.ok, m.error.as_deref())).collect::<Vec<_>>());
                let wrong = differs(&files_only(&w.cooked()), &files_only(&before));
                println!("  after it: {} not as before {wrong:?}", wrong.len());
                assert!(wrong.iter().all(|l| l.ends_with(&base)), "{wrong:#?}");
            }
            drop(holder);
        });
        // free again: the next round puts the rest right
        w.update_game();
        let r = w.pass(&Ahead::default());
        assert!(r.stop == Stop::Done && r.run.mods.iter().all(|m| m.ok), "{name}: {r:?}");
        same(&files_only(&w.cooked()), &files_only(&before), &name);
        let aside = std::fs::read_dir(&assets).unwrap().flatten().filter(|e| e.file_name().to_string_lossy().starts_with(".kiln-cooked-prev-")).count();
        assert_eq!(aside, 0, "{name}: nothing stays set aside");
        w.update_game();
    }
}
