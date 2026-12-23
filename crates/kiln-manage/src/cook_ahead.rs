//! The background cook: a mod is cooked when it is installed, not when the game starts
//! (docs/kiln/launcher/app.md "Cooking mods"). One [`Ahead`] for each game. It cooks what [`crate::cook::plan`] says is
//! due with the one cook, one mod after the other, and reads the plan again after each: a mod added meanwhile joins,
//! one removed, switched off or replaced drops out.
//!
//! It gives way. It holds the game's lock only for the mod it cooks, and whoever wants that lock, a mod's folder or the
//! data folder asks it off first ([`crate::give_way`]): the tool stops, the mod keeps the files and the record it had,
//! and the round ends ([`Stop::Asked`]) to be run again. A game that starts stops it the same way.
//!
//! - [`Ahead::pass`]: one round, until nothing is due or it gives way.
//! - [`Ahead::join`]: Play waits for the rest of the round that runs, and no round starts while Play cooks.

use crate::cook::{self, CookJob, CookOptions, CookReason, CookRun, Limits, ModCook};
use crate::cooktools::{CookTools, Locate};
use crate::game::GameInstall;
use crate::paths::DataDirs;
use crate::{Error, ErrorCode};
use std::cell::Cell;
use std::collections::HashSet;
use std::hash::{Hash, Hasher};
use std::path::Path;
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Condvar, Mutex, MutexGuard};
use std::time::{Duration, Instant};

/// The kind of the background cook's task in the launcher. What asks "is Kiln busy" leaves it out: nothing waits for
/// it, it stops for whoever comes.
pub const TASK_KIND: &str = "cook_ahead";

/// Why a round ended.
#[derive(Debug, Clone, PartialEq)]
pub enum Stop {
    /// Nothing is due any more (or never was).
    Done,
    /// Somebody needs the game, a mod's folder or the data folder, or Play cooks: again shortly.
    Asked,
    /// The game runs: again after it ended.
    Running,
    /// The game was just started through Kiln and is not there yet: again later.
    Starting,
    /// The task's Cancel, or the launcher closes: not again before something changes.
    Canceled,
    /// No tool can run here (no Python, no zstd): the sentence that says what to install; the round's `run` names the
    /// mods that wait.
    NoTools(String),
    /// The game's profile or the cook record cannot be read or written.
    Failed(Error),
}

/// What one round did.
#[derive(Debug, Clone)]
pub struct Round {
    /// The mods it cooked (or could not), in order.
    pub run: CookRun,
    pub stop: Stop,
    /// Play waited for this round: Play says what failed.
    pub joined: bool,
}

/// The round's progress as [`cook::cook_mods`] tells it: (index, total, job, a tool's line; None: the mod's start).
pub type OnEvent<'a> = dyn FnMut(usize, usize, &CookJob, Option<&str>) + 'a;

enum Msg {
    Event(usize, usize, Box<CookJob>, Option<String>),
    End(Vec<(ModCook, String)>),
}

#[derive(Default)]
struct State {
    running: bool,
    /// Play's cooks under way: no round starts.
    foreground: u32,
    cancel: bool,
    joined: bool,
    /// What the running round cooked, each with the identity it was due with.
    results: Vec<(ModCook, String)>,
    /// The mod the running round cooks, and the newest line of its tools.
    now: Option<(usize, usize, Box<CookJob>, Option<String>)>,
    listeners: Vec<Sender<Msg>>,
    /// What failed in this process: (mod, identity, game build). Not tried again in the background.
    failed: HashSet<(String, String, String)>,
    /// The game's [`fingerprint`] when a round last found nothing left to do, or was canceled.
    settled: Option<u64>,
}

/// The background cook of one game.
#[derive(Default)]
pub struct Ahead {
    state: Mutex<State>,
    idle: Condvar,
}

/// Ends a round also when it panics: a game's background cook must not stay "running".
struct Ending<'a>(&'a Ahead);

impl Drop for Ending<'_> {
    fn drop(&mut self) {
        let mut s = self.0.lock();
        s.running = false;
        s.now = None;
        let results = s.results.clone();
        for l in s.listeners.drain(..) {
            let _ = l.send(Msg::End(results.clone()));
        }
        self.0.idle.notify_all();
    }
}

/// Play's hold ([`Ahead::join`]): no background round starts while it lives.
pub struct Joined<'a> {
    ahead: &'a Ahead,
    /// What the round Play waited for cooked, each with the identity it was due with ([`cook::cook_due_after`]).
    pub cooked: Vec<(ModCook, String)>,
}

impl Drop for Joined<'_> {
    fn drop(&mut self) {
        let mut s = self.ahead.lock();
        s.foreground = s.foreground.saturating_sub(1);
    }
}

impl Ahead {
    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// Whether a round runs.
    pub fn running(&self) -> bool {
        self.lock().running
    }

    /// Stops the running round: its tool ends, its mod keeps what it had ([`Stop::Canceled`]).
    pub fn cancel(&self) {
        let mut s = self.lock();
        if s.running {
            s.cancel = true;
        }
    }

    /// [`Ahead::cancel`], then waits (at most `wait`) until the round ended and its folders are as they were.
    pub fn stop(&self, wait: Duration) {
        self.cancel();
        let until = Instant::now() + wait;
        let mut s = self.lock();
        while s.running {
            let Some(left) = until.checked_duration_since(Instant::now()) else { break };
            s = self.idle.wait_timeout(s, left).unwrap_or_else(|e| e.into_inner()).0;
        }
    }

    /// Forgets that the game had nothing to do: the next round reads the plan again (another game that shares a mod's
    /// folder ended).
    pub fn forget(&self) {
        self.lock().settled = None;
    }

    /// Play's cook: the rest of the round that runs is waited for, its progress told to `on_event` as if it were Play's
    /// own; `canceled` cancels it. No round starts until the answer is dropped.
    pub fn join(&self, on_event: &mut OnEvent<'_>, canceled: &dyn Fn() -> bool) -> Joined<'_> {
        let rx: Option<Receiver<Msg>> = {
            let mut s = self.lock();
            s.foreground += 1;
            s.settled = None; // the player asks: what was canceled is due again
            s.running.then(|| {
                s.joined = true;
                let (tx, rx) = channel();
                if let Some((i, n, job, line)) = &s.now {
                    let _ = tx.send(Msg::Event(*i, *n, job.clone(), None));
                    if let Some(line) = line {
                        let _ = tx.send(Msg::Event(*i, *n, job.clone(), Some(line.clone())));
                    }
                }
                s.listeners.push(tx);
                rx
            })
        };
        let mut held = Joined { ahead: self, cooked: Vec::new() };
        let Some(rx) = rx else { return held };
        loop {
            match rx.recv_timeout(Duration::from_millis(100)) {
                Ok(Msg::Event(i, n, job, line)) => on_event(i, n, &job, line.as_deref()),
                Ok(Msg::End(cooked)) => {
                    held.cooked = cooked;
                    break;
                }
                Err(RecvTimeoutError::Timeout) => {}
                Err(RecvTimeoutError::Disconnected) => break,
            }
            if canceled() {
                self.cancel();
            }
        }
        held
    }

    fn tell(&self, i: usize, n: usize, job: &CookJob, line: Option<&str>) {
        let mut s = self.lock();
        let job = Box::new(job.clone());
        for l in &s.listeners {
            let _ = l.send(Msg::Event(i, n, job.clone(), line.map(str::to_owned)));
        }
        s.now = Some((i, n, job, line.map(str::to_owned)));
    }

    /// One round: cooks what is due, one mod after the other, until nothing is or somebody else comes. Nothing is
    /// located, started or written when nothing is due, and the plan is not even read when nothing changed since the
    /// last round found nothing to do. Never two rounds of one [`Ahead`] at once ([`Stop::Asked`]).
    pub fn pass(&self, dirs: &DataDirs, install: &GameInstall, locate: &Locate, on_event: &mut OnEvent<'_>,
                canceled: &dyn Fn() -> bool) -> Round {
        {
            let mut s = self.lock();
            if s.running || s.foreground > 0 {
                return Round { run: CookRun::default(), stop: Stop::Asked, joined: false };
            }
            s.running = true;
            s.cancel = false;
            s.joined = false;
            s.results.clear();
        }
        let ending = Ending(self);
        let mut waiting = Vec::new();
        let stop = self.cook_all(dirs, install, locate, on_event, canceled, &mut waiting);
        let (mut mods, joined): (Vec<ModCook>, bool) = {
            let s = self.lock();
            (s.results.iter().map(|x| x.0.clone()).collect(), s.joined)
        };
        drop(ending);
        mods.append(&mut waiting);
        Round { run: CookRun { mods, activation: None }, stop, joined }
    }

    /// Whether the background cooks `job` now.
    fn is_due(&self, dirs: &DataDirs, install: &GameInstall, job: &CookJob, build: &str, done: &HashSet<(String, String)>) -> bool {
        let Some(reason) = job.reason else { return false };
        let key = (job.id.clone(), job.identity.clone());
        // a failed cook is not repeated while the mod, the game's build and Kiln are the same (Play does, as before)
        if done.contains(&key) || (reason == CookReason::LastFailed && job.last.as_ref().is_some_and(|l| l.kiln.as_deref() == Some(crate::VERSION)))
            || self.lock().failed.contains(&(key.0, key.1, build.to_owned()))
        {
            return false;
        }
        // neither is a failure to record: an update of Kiln, or the end of the other game, makes it due
        cook::waits_for_kiln(job.kiln.as_deref(), cook::installed_kiln(install).as_ref()).is_none()
            && cook::used_elsewhere(dirs, install, &job.folder).is_none()
    }

    /// Nothing left to do as the game is now: the next round with the same answer reads nothing.
    fn settle(&self, dirs: &DataDirs, install: &GameInstall) {
        let now = fingerprint(dirs, install);
        self.lock().settled = Some(now);
    }

    fn cook_all(&self, dirs: &DataDirs, install: &GameInstall, locate: &Locate, on_event: &mut OnEvent<'_>,
                canceled: &dyn Fn() -> bool, waiting: &mut Vec<ModCook>) -> Stop {
        let asked_to_end = || canceled() || self.lock().cancel;
        let game_runs = || crate::proc::find_game(install).map(|p| p.is_some());
        let build = cook::game_build(install);
        let mut done: HashSet<(String, String)> = HashSet::new();
        let mut tools: Option<CookTools> = None;
        let mut first = true;
        loop {
            if asked_to_end() {
                self.settle(dirs, install);
                return Stop::Canceled;
            }
            match game_runs() {
                Ok(true) => return Stop::Running,
                Ok(false) => {}
                Err(e) => return Stop::Failed(e),
            }
            if crate::launch::started_within(dirs, install, cook::AFTER_START) {
                return Stop::Starting;
            }
            if std::mem::take(&mut first) {
                let settled = self.lock().settled;
                if settled.is_some_and(|was| was == fingerprint(dirs, install)) {
                    return Stop::Done;
                }
            }
            let Some(mut here) = crate::give_way::background(&[&dirs.root, &install.path]) else { return Stop::Asked };
            // never waited for: who holds it goes first
            let _game = match crate::state::lock_game(&install.path, Duration::ZERO, &|| false) {
                Ok(lock) => lock,
                Err(e) if e.code == ErrorCode::Busy => return Stop::Asked,
                Err(e) => return Stop::Failed(e),
            };
            let jobs = match cook::plan(install) {
                Ok(jobs) => jobs,
                Err(e) => return Stop::Failed(e),
            };
            let due: Vec<CookJob> = jobs.into_iter().filter(|j| self.is_due(dirs, install, j, &build, &done)).collect();
            let Some(job) = due.first() else {
                self.settle(dirs, install);
                return Stop::Done;
            };
            if tools.is_none() {
                match crate::cooktools::locate(locate) {
                    Ok(found) => tools = Some(found),
                    Err(e) => {
                        waiting.extend(due.iter().filter_map(|j| Some(ModCook {
                            id: j.id.clone(), name: j.name.clone(), reason: j.reason?, ok: false, error: Some(e.message.clone()),
                        })));
                        self.settle(dirs, install);
                        return Stop::NoTools(e.message);
                    }
                }
            }
            let Some(t) = tools.as_ref() else { return Stop::Asked };
            if !here.add(&job.folder) {
                return Stop::Asked;
            }
            let (i, low) = {
                let s = self.lock();
                (s.results.len(), !s.joined)
            };
            let n = i + due.len();
            // the game started meanwhile is looked for every two seconds, as Play's cook does
            let seen = Cell::new(Instant::now());
            let started = Cell::new(false);
            let halt = || {
                if asked_to_end() || here.wanted() {
                    return true;
                }
                if !started.get() && seen.get().elapsed() >= Duration::from_secs(2) {
                    seen.set(Instant::now());
                    started.set(game_runs().unwrap_or(false));
                }
                started.get()
            };
            let opts = CookOptions { game: Some(install.path.clone()), force: true, clean: true, limits: Limits::LAUNCHER,
                low_priority: low, ..CookOptions::default() };
            let run = cook::cook_mods_unless(install, std::slice::from_ref(job), Ok(t.version()),
                &|j| cook::used_elsewhere(dirs, install, &j.folder),
                &mut |j, line| cook::cook_job(dirs, install, t, &opts, j, line, &halt),
                &mut |_, _, j, line| {
                    self.tell(i, n, j, line);
                    on_event(i, n, j, line);
                },
                &halt, true);
            match run {
                Ok(run) => {
                    done.insert((job.id.clone(), job.identity.clone()));
                    let mut s = self.lock();
                    for m in run.mods {
                        if !m.ok {
                            s.failed.insert((job.id.clone(), job.identity.clone(), build.clone()));
                        }
                        s.results.push((m, job.identity.clone()));
                    }
                }
                Err(e) if e.code == ErrorCode::Canceled => {
                    if asked_to_end() {
                        self.settle(dirs, install);
                        return Stop::Canceled;
                    }
                    return if started.get() { Stop::Running } else { Stop::Asked };
                }
                Err(e) => return Stop::Failed(e),
            }
        }
    }
}

/// What a mod's need for a cook can change with, from names, sizes and write times alone (no file is read): the game's
/// build, the game's profile file, the cook record, the receipts, the installed Kiln, and every file of every folder the
/// profile loads. The plan hashes those files, so it is read only when this is not what it was.
pub fn fingerprint(dirs: &DataDirs, install: &GameInstall) -> u64 {
    let mut h = std::collections::hash_map::DefaultHasher::new();
    let mut file = |p: &Path| {
        let m = std::fs::metadata(p).ok();
        (m.as_ref().map(std::fs::Metadata::len), m.and_then(|m| m.modified().ok())).hash(&mut h);
    };
    for rel in [crate::paths::game::PROFILE, "kiln/state/cooked.json", crate::paths::game::RECEIPT] {
        file(&install.path.join(rel));
    }
    file(&cook::receipts_dir(&install.path));
    cook::game_build(install).hash(&mut h);
    dirs.root.hash(&mut h);
    if let Ok(Some(profile)) = crate::profile::read_game_profile(&install.path) {
        let data = cook::data_dir(install, Some(&profile));
        for (m, folder) in crate::launch::kiln_folders(install, &profile) {
            m.id.hash(&mut h);
            stat_tree(&folder, 0, &mut h);
            // a .kiln package is a file, cooked in the folder its host unpacks it into
            if folder.is_file()
                && let Some(data) = &data
            {
                stat_tree(&data.join(&m.id).join(crate::mod_package::CONTENT), 0, &mut h);
            }
        }
    }
    h.finish()
}

fn stat_tree(at: &Path, depth: u32, h: &mut impl Hasher) {
    let Ok(m) = std::fs::metadata(at) else { return };
    at.hash(h);
    if !m.is_dir() {
        (m.len(), m.modified().ok()).hash(h);
        return;
    }
    if depth >= 32 {
        return;
    }
    let mut entries: Vec<_> = std::fs::read_dir(at).into_iter().flatten().flatten().map(|e| e.path()).collect();
    entries.sort();
    for e in entries {
        stat_tree(&e, depth + 1, h);
    }
}
