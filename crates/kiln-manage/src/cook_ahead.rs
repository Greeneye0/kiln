//! The background cook: a mod is cooked when it is installed, not when the game starts
//! (docs/kiln/launcher/app.md "Cooking mods"). One [`Ahead`] for each game. It cooks what [`crate::cook::plan`] says is
//! due side by side through [`crate::cook_pool`] (smallest first, out of one budget of cores and memory), and reads the
//! plan again after each batch: a mod added meanwhile joins, one removed, switched off or replaced drops out.
//!
//! It gives way. It holds the game's lock for the round while its mods cook, and whoever wants that lock or the data
//! folder asks every running cook off first ([`crate::give_way`]); whoever asks for one mod's folder stops only that
//! mod's cook. The tools stop, the mod keeps the files and the record it had, and the round ends ([`Stop::Asked`]) to
//! be run again. A game that starts stops it the same way.
//!
//! - [`Ahead::pass`]: one round, until nothing is due or it gives way.
//! - [`Ahead::join`]: Play waits for the rest of the round that runs (at full speed), and no round starts while Play cooks.

use crate::cook::{self, CookJob, CookOptions, CookReason, CookRun, Limits, ModCook};
use crate::cook_pool::{self, Budget, PlayHold, PoolEvent, PoolMode, PoolStop};
use crate::cooktools::{CookTools, Locate};
use crate::game::{GameInstall, GameKind};
use crate::paths::DataDirs;
use crate::{Error, ErrorCode};
use std::collections::{HashMap, HashSet};
use std::hash::{Hash, Hasher};
use std::path::{Path, PathBuf};
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Condvar, Mutex, MutexGuard};
use std::time::{Duration, Instant};

/// The kind of the background cook's task in the launcher. What asks "is Kiln busy" leaves it out: nothing waits for
/// it, it stops for whoever comes.
pub const TASK_KIND: &str = "cook_ahead";

/// What a canceled Play still waits for the background cook to end ([`Ahead::join`]).
const CANCEL_WAIT: Duration = Duration::from_secs(10);

/// Why a round ended.
#[derive(Debug, Clone, PartialEq)]
pub enum Stop {
    /// Nothing is due any more (or never was).
    Done,
    /// Somebody needs the game, a mod's folder or the data folder, or Play cooks: again shortly.
    Asked,
    /// The game runs, or another game client this launcher knows: again after it ended.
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
    Prepass(crate::prepass::ProgressEvent),
    End(Vec<(ModCook, String)>),
}

#[derive(Default)]
struct State {
    running: bool,
    /// Play's cooks under way: no round starts.
    foreground: u32,
    cancel: bool,
    joined: bool,
    /// What completed batches in the running round cooked, each with the identity it was due with (in plan order).
    results: Vec<(ModCook, String)>,
    /// What finished so far in the current batch, kept sorted by plan index so results always stay in plan order.
    batch_results: Vec<(usize, ModCook, String)>,
    batch_total: usize,
    /// The mods the running round cooks right now (in plan order), each with the newest line of its tools.
    now: Vec<(usize, usize, Box<CookJob>, Option<String>)>,
    /// When each mod of the running round began (id, identity), and what each took that has ended.
    began: Vec<(String, String, Instant)>,
    took: Vec<(String, String, Duration)>,
    /// Current pre-start ShroudForge pass progress, while running after the last cook.
    prepass_now: Option<crate::prepass::ProgressEvent>,
    listeners: Vec<Sender<Msg>>,
    /// What failed in this process: (mod, identity, game build). Not tried again in the background.
    failed: HashSet<(String, String, String)>,
    /// Pre-start passes that failed in this process: (sf_fingerprint, game build). Not retried in the background.
    prepass_failed: HashSet<(u64, String)>,
    /// Last settled ShroudForge pass input fingerprint for this game build (avoids respawning helper after unrelated Kiln cooks).
    prepass_settled: Option<(u64, String)>,
    /// Each mod's last cook here. One that is due again although nothing of it changed is one a cook does not settle
    /// (something else changes its cooked files): left to Play, else every wake would cook it again.
    tried: HashMap<String, Tried>,
    /// The game's [`fingerprint`] when a round last found nothing left to do, or was canceled.
    settled: Option<u64>,
    /// Optional fixed resource budget (None: [`Budget::detect`] live).
    budget: Option<Budget>,
}

impl State {
    fn all_results(&self) -> Vec<(ModCook, String)> {
        let mut out = self.results.clone();
        out.extend(self.batch_results.iter().map(|(_, m, id)| (m.clone(), id.clone())));
        out
    }
}

struct Tried {
    /// What was due: the folder (another profile's copy of the same mod is another folder), its identity, the build.
    folder: PathBuf,
    identity: String,
    build: String,
    /// The identity the mod's record names since.
    recorded: String,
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
        s.now.clear();
        s.prepass_now = None;
        s.batch_total = 0;
        let results = s.all_results();
        s.batch_results.clear();
        for l in s.listeners.drain(..) {
            let _ = l.send(Msg::End(results.clone()));
        }
        self.0.idle.notify_all();
    }
}

/// Play's hold ([`Ahead::join`]): no background round starts while it lives, and the shared `play` place lock stays
/// held so running and follow-up cooks use Play's full thread budget and normal priority.
pub struct Joined<'a> {
    ahead: &'a Ahead,
    _play: PlayHold,
    /// What the round Play waited for cooked, each with the identity it was due with ([`cook::cook_due_after`]).
    pub cooked: Vec<(ModCook, String)>,
    /// What each mod of that round took from its own start (id, identity), which may lie before Play.
    pub took: Vec<(String, String, Duration)>,
}

impl Drop for Joined<'_> {
    fn drop(&mut self) {
        let mut s = self.ahead.lock();
        s.foreground = s.foreground.saturating_sub(1);
    }
}

impl Ahead {
    /// Creates a background cook using a fixed [`Budget`] (for deterministic tests; production uses [`Ahead::default`]).
    pub fn with_budget(budget: Budget) -> Ahead {
        let a = Ahead::default();
        a.set_budget(Some(budget));
        a
    }

    /// Overrides (or restores to live detection when `None`) the resource [`Budget`] used for subsequent rounds.
    pub fn set_budget(&self, budget: Option<Budget>) {
        self.lock().budget = budget;
    }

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
        let mut s = self.lock();
        s.settled = None;
        s.prepass_settled = None;
    }

    /// The mods the running round cooks right now (ids, in plan order), how many mods in this round are done, and the
    /// round's current total: `(running_ids, done, total)`.
    pub fn progress(&self) -> (Vec<String>, usize, usize) {
        let (running, done, total, _) = self.progress_detail();
        (running, done, total)
    }

    /// Like [`Ahead::progress`], plus how many mods in this round have failed so far:
    /// `(running_ids, done, total, failed)`.
    pub fn progress_detail(&self) -> (Vec<String>, usize, usize, usize) {
        let s = self.lock();
        let running = s.now.iter().map(|(_, _, j, _)| j.id.clone()).collect();
        let done = s.results.len() + s.batch_results.len();
        let failed = s.results.iter().filter(|(m, _)| !m.ok).count()
            + s.batch_results.iter().filter(|(_, m, _)| !m.ok).count();
        let total = (s.results.len() + s.batch_total).max(done);
        (running, done, total, failed)
    }

    /// Play's cook: the rest of the round that runs is waited for, its progress told to `on_event` as if it were Play's
    /// own; `canceled` cancels it, and then it is waited for [`CANCEL_WAIT`] at most (a disk that does not answer must
    /// not hold the player). Locks `play` beside the places so running cooks ramp up immediately. No round starts until
    /// the answer is dropped.
    pub fn join(&self, on_event: &mut OnEvent<'_>, canceled: &dyn Fn() -> bool) -> Joined<'_> {
        self.join_with_prepass(on_event, &mut |_| {}, canceled)
    }

    /// [`Ahead::join`], also receiving progress from a running pre-start ShroudForge pass.
    pub fn join_with_prepass(
        &self,
        on_event: &mut OnEvent<'_>,
        on_prepass: &mut dyn FnMut(&crate::prepass::ProgressEvent),
        canceled: &dyn Fn() -> bool,
    ) -> Joined<'_> {
        let play = PlayHold::acquire();
        let rx: Option<Receiver<Msg>> = {
            let mut s = self.lock();
            s.foreground += 1;
            s.settled = None; // the player asks: what was canceled is due again
            s.running.then(|| {
                s.joined = true;
                let (tx, rx) = channel();
                for (i, n, job, line) in &s.now {
                    let _ = tx.send(Msg::Event(*i, *n, job.clone(), None));
                    if let Some(line) = line {
                        let _ = tx.send(Msg::Event(*i, *n, job.clone(), Some(line.clone())));
                    }
                }
                if let Some(ev) = &s.prepass_now {
                    let _ = tx.send(Msg::Prepass(ev.clone()));
                }
                s.listeners.push(tx);
                rx
            })
        };
        let mut held = Joined { ahead: self, _play: play, cooked: Vec::new(), took: Vec::new() };
        let Some(rx) = rx else { return held };
        let mut since: Option<Instant> = None;
        loop {
            match rx.recv_timeout(Duration::from_millis(100)) {
                Ok(Msg::Event(i, n, job, line)) => on_event(i, n, &job, line.as_deref()),
                Ok(Msg::Prepass(ev)) => on_prepass(&ev),
                Ok(Msg::End(cooked)) => {
                    held.cooked = cooked;
                    break;
                }
                Err(RecvTimeoutError::Timeout) => {}
                Err(RecvTimeoutError::Disconnected) => break,
            }
            if since.is_some() || canceled() {
                self.cancel();
                if since.get_or_insert_with(Instant::now).elapsed() >= CANCEL_WAIT {
                    held.cooked = self.lock().all_results();
                    break;
                }
            }
        }
        held.took = self.lock().took.clone();
        held
    }

    fn tell_prepass(&self, ev: &crate::prepass::ProgressEvent) {
        let mut s = self.lock();
        for l in &s.listeners {
            let _ = l.send(Msg::Prepass(ev.clone()));
        }
        s.prepass_now = Some(ev.clone());
    }

    fn tell_start(&self, i: usize, n: usize, job: &CookJob) {
        let mut s = self.lock();
        let job = Box::new(job.clone());
        for l in &s.listeners {
            let _ = l.send(Msg::Event(i, n, job.clone(), None));
        }
        s.now.retain(|(idx, ..)| *idx != i);
        let pos = s.now.partition_point(|(idx, ..)| *idx < i);
        s.began.retain(|(id, ..)| *id != job.id);
        s.began.push((job.id.clone(), job.identity.clone(), Instant::now()));
        s.now.insert(pos, (i, n, job, None));
    }

    fn tell_line(&self, i: usize, n: usize, job: &CookJob, line: &str) {
        let mut s = self.lock();
        let job = Box::new(job.clone());
        for l in &s.listeners {
            let _ = l.send(Msg::Event(i, n, job.clone(), Some(line.to_owned())));
        }
        if let Some(entry) = s.now.iter_mut().find(|(idx, ..)| *idx == i) {
            entry.3 = Some(line.to_owned());
        } else {
            let pos = s.now.partition_point(|(idx, ..)| *idx < i);
            s.now.insert(pos, (i, n, job, Some(line.to_owned())));
        }
    }

    /// One round: cooks what is due side by side (smallest first) until nothing is or somebody else comes. Nothing is
    /// located, started or written when nothing is due, and the plan is not even read when nothing changed since the
    /// last round found nothing to do. Never two rounds of one [`Ahead`] at once ([`Stop::Asked`]).
    pub fn pass(&self, dirs: &DataDirs, install: &GameInstall, locate: &Locate, on_event: &mut OnEvent<'_>,
                canceled: &dyn Fn() -> bool) -> Round {
        self.pass_with_prepass(dirs, install, locate, on_event, &mut |_| {}, canceled)
    }

    /// [`Ahead::pass`], also forwarding progress from the pre-start ShroudForge pass after the last cook.
    pub fn pass_with_prepass(
        &self,
        dirs: &DataDirs,
        install: &GameInstall,
        locate: &Locate,
        on_event: &mut OnEvent<'_>,
        on_prepass: &mut dyn FnMut(&crate::prepass::ProgressEvent),
        canceled: &dyn Fn() -> bool,
    ) -> Round {
        {
            let mut s = self.lock();
            if s.running || s.foreground > 0 {
                return Round { run: CookRun::default(), stop: Stop::Asked, joined: false };
            }
            s.running = true;
            s.cancel = false;
            s.joined = false;
            s.results.clear();
            s.batch_results.clear();
            s.batch_total = 0;
            s.now.clear();
            s.began.clear();
            s.took.clear();
        }
        let ending = Ending(self);
        let mut waiting = Vec::new();
        let stop = self.cook_all(dirs, install, locate, on_event, on_prepass, canceled, &mut waiting);
        let (mut mods, joined): (Vec<ModCook>, bool) = {
            let s = self.lock();
            (s.all_results().into_iter().map(|x| x.0).collect(), s.joined)
        };
        drop(ending);
        mods.append(&mut waiting);
        Round { run: CookRun { mods, activation: None }, stop, joined }
    }

    /// Whether the background cooks `job` now.
    fn is_due(&self, dirs: &DataDirs, install: &GameInstall, job: &CookJob, build: &str, done: &HashSet<(PathBuf, String)>) -> bool {
        let Some(reason) = job.reason else { return false };
        // a failed cook is not repeated while the mod, the game's build and Kiln are the same (Play does, as before);
        // neither is one by these very tools for a mod that asks for newer ones
        if done.contains(&(job.folder.clone(), job.identity.clone())) || (matches!(reason, CookReason::LastFailed | CookReason::NewerKiln)
            && job.last.as_ref().is_some_and(|l| l.kiln.as_deref() == Some(crate::version())))
        {
            return false;
        }
        {
            let s = self.lock();
            if s.failed.contains(&(job.id.clone(), job.identity.clone(), build.to_owned()))
                || s.tried.get(&job.id).is_some_and(|t| t.folder == job.folder && t.identity == job.identity && t.build == build
                    && job.last.as_ref().is_some_and(|l| l.identity == t.recorded))
            {
                return false;
            }
        }
        // neither is a failure to record: an update of Kiln, or the end of the other game, makes it due
        cook::waits_for_kiln(job.kiln.as_deref(), cook::installed_kiln(install).as_ref()).is_none()
            && cook::used_elsewhere(dirs, install, &job.folder).is_none()
    }

    /// Nothing left to do for the game as `seen` ([`fingerprint`]) has it: the next round that finds it so reads nothing.
    fn settle(&self, seen: u64) {
        self.lock().settled = Some(seen);
    }

    fn cook_all(&self, dirs: &DataDirs, install: &GameInstall, locate: &Locate, on_event: &mut OnEvent<'_>,
                on_prepass: &mut dyn FnMut(&crate::prepass::ProgressEvent),
                canceled: &dyn Fn() -> bool, waiting: &mut Vec<ModCook>) -> Stop {
        let asked_to_end = || canceled() || self.lock().cancel;
        // the player may be in another install of the game: no cook beside that either (a dedicated server may run all
        // day, and does not count; one that loads the same mod folder does: cook::used_elsewhere)
        let others: Vec<GameInstall> = crate::game::known(dirs).unwrap_or_default().into_iter()
            .filter(|g| g.kind == GameKind::Client && g.id != install.id && g.path != install.path).collect();
        let game_runs = || -> crate::Result<bool> {
            let mut look = crate::proc::Finder::default();
            Ok(look.find(&install.path, &install.exe)?.is_some()
                || others.iter().any(|g| look.find(&g.path, &g.exe).map_or_else(|e| crate::proc::table_unavailable(&e), |p| p.is_some())))
        };
        let build = cook::game_build(install);
        let mut done: HashSet<(PathBuf, String)> = HashSet::new();
        let mut tools: Option<CookTools> = None;
        loop {
            if asked_to_end() {
                self.settle(fingerprint(dirs, install));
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
            // taken before the plan reads the files: what changes after this is a change for the next round
            let seen = fingerprint(dirs, install);
            if self.lock().settled == Some(seen) {
                return Stop::Done;
            }
            let here = match crate::give_way::background(&[&dirs.root, &install.path]) {
                Ok(Some(here)) => here,
                Ok(None) => return Stop::Asked,
                Err(e) => return Stop::Failed(e.into()),
            };
            // never waited for: who holds it goes first; held for the round while its mods cook in the pool
            let game = match crate::state::lock_game(&install.path, Duration::ZERO, &|| false) {
                Ok(lock) => lock,
                Err(e) if e.code == ErrorCode::Busy => return Stop::Asked,
                Err(e) => return Stop::Failed(e),
            };
            let jobs = match cook::plan_until(install, &|| asked_to_end() || here.wanted()) {
                Ok(Some(jobs)) => jobs,
                Ok(None) if asked_to_end() => continue, // ends above
                Ok(None) => return Stop::Asked,
                Err(e) => return Stop::Failed(e),
            };
            for j in jobs.iter().filter(|j| j.reason.is_some()) {
                cook::mend(&install.path, j, &|| cook::used_elsewhere(dirs, install, &j.folder).is_some());
            }
            let due: Vec<CookJob> = jobs.into_iter().filter(|j| self.is_due(dirs, install, j, &build, &done)).collect();
            if due.is_empty() {
                // After the last cook: nothing left due for this game.
                if let Some(stop) = self.prepass_after_cooks(dirs, install, &here, &asked_to_end, &game_runs, &build, on_prepass) {
                    return stop;
                }
                self.settle(fingerprint(dirs, install));
                return Stop::Done;
            }
            let Some(t) = tools.as_ref() else {
                // unpacking the tools and asking each Python take seconds: nobody is made to wait for that
                drop(game);
                drop(here);
                match crate::cooktools::locate(locate) {
                    Ok(found) => tools = Some(found),
                    Err(e) => {
                        waiting.extend(due.iter().filter_map(|j| Some(ModCook {
                            id: j.id.clone(), name: j.name.clone(), reason: j.reason?, ok: false, error: Some(e.message.clone()),
                        })));
                        self.settle(seen);
                        return Stop::NoTools(e.message);
                    }
                }
                continue;
            };

            let base = {
                let mut s = self.lock();
                s.batch_results.clear();
                s.batch_total = due.len();
                s.now.clear();
                s.results.len()
            };
            let profile_path = install.path.join(crate::paths::game::PROFILE);
            let profile_stamp = || {
                std::fs::metadata(&profile_path).ok().map(|m| (m.len(), m.modified().ok()))
            };
            let start_stamp = profile_stamp();
            let still_due = |job: &CookJob| -> bool {
                if !job.there() {
                    return false;
                }
                if profile_stamp() == start_stamp {
                    return true;
                }
                let Ok(Some(file)) = crate::profile::read_game_profile(&install.path) else { return false };
                let expected = job.package.as_deref().unwrap_or(&job.folder);
                crate::launch::kiln_folders(install, &file)
                    .iter()
                    .any(|(m, folder)| m.id == job.id && (folder == expected || std::fs::canonicalize(folder).ok() == std::fs::canonicalize(expected).ok()))
            };

            let budget = self.lock().budget.clone().unwrap_or_else(Budget::detect);
            let version = t.version();
            let outcome = cook_pool::run_with_budget(
                install,
                &due,
                PoolMode::Background { data_root: &dirs.root, round_bg: &here },
                &budget,
                version.as_deref(),
                &|j| cook::used_elsewhere(dirs, install, &j.folder),
                &|j, low, line, halt| {
                    let opts = CookOptions { game: Some(install.path.clone()), force: true, clean: true,
                        limits: Limits::BACKGROUND, low_priority: low, leave_out: true, ..CookOptions::default() };
                    cook::cook_job(dirs, install, t, &opts, j, line, halt)
                },
                &game_runs,
                &|| self.lock().joined,
                &still_due,
                &mut |ev| match ev {
                    PoolEvent::Start { index: plan_idx, total, job: j } => {
                        let (i, n) = (base + plan_idx, base + total);
                        self.tell_start(i, n, j);
                        on_event(i, n, j, None);
                    }
                    PoolEvent::Line { index: plan_idx, total, job: j, line } => {
                        let (i, n) = (base + plan_idx, base + total);
                        self.tell_line(i, n, j, line);
                        on_event(i, n, j, Some(line));
                    }
                    PoolEvent::End { index: plan_idx, job: j, cooked: cooked_opt } => {
                        let i = base + plan_idx;
                        let refresh = {
                            let mut s = self.lock();
                            s.now.retain(|(idx, ..)| *idx != i);
                            if let Some(m) = cooked_opt {
                                let recorded = cook::read_state(&install.path).mods.get(&j.id).map(|x| x.identity.clone()).unwrap_or_default();
                                s.tried.insert(j.id.clone(), Tried { folder: j.folder.clone(), identity: j.identity.clone(), build: build.clone(), recorded });
                                if !m.ok {
                                    s.failed.insert((j.id.clone(), j.identity.clone(), build.clone()));
                                }
                                let pos = s.batch_results.partition_point(|(idx, ..)| *idx < plan_idx);
                                s.batch_results.insert(pos, (plan_idx, m.clone(), j.identity.clone()));
                                if let Some(at) = s.began.iter().position(|(id, ..)| *id == j.id) {
                                    let (id, identity, began) = s.began.swap_remove(at);
                                    s.took.push((id, identity, began.elapsed()));
                                }
                            }
                            s.now.first().map(|(ri, rn, rj, rl)| (*ri, *rn, rj.clone(), rl.clone()))
                        };
                        if cooked_opt.is_some() {
                            done.insert((j.folder.clone(), j.identity.clone()));
                        }
                        if let Some((ri, rn, rj, l)) = refresh {
                            on_event(ri, rn, &rj, l.as_deref());
                        }
                    }
                },
                &asked_to_end,
            );

            {
                let mut s = self.lock();
                s.now.clear();
                s.batch_results.clear();
                s.batch_total = 0;
                for idx in &outcome.record_failed {
                    let j = &due[*idx];
                    s.failed.insert((j.id.clone(), j.identity.clone(), build.clone()));
                }
                s.results.extend(outcome.mods);
            }

            match outcome.stop {
                PoolStop::Done if outcome.any_mod_asked => return Stop::Asked,
                PoolStop::Done => {}
                PoolStop::Canceled => {
                    self.settle(fingerprint(dirs, install));
                    return Stop::Canceled;
                }
                PoolStop::Running => return Stop::Running,
                PoolStop::AskedAll => return Stop::Asked,
                PoolStop::Failed(e) => return Stop::Failed(e),
            }
        }
    }
    fn prepass_after_cooks(
        &self,
        dirs: &DataDirs,
        install: &GameInstall,
        here: &crate::give_way::Background,
        asked_to_end: &dyn Fn() -> bool,
        game_runs: &dyn Fn() -> crate::Result<bool>,
        build: &str,
        on_prepass: &mut dyn FnMut(&crate::prepass::ProgressEvent),
    ) -> Option<Stop> {
        let (low, settled_fp) = {
            let s = self.lock();
            let fp = s.prepass_settled.as_ref().and_then(|(fp, b)| (b == build).then_some(*fp));
            (!s.joined, fp)
        };
        let res = crate::prepass::run_after_cooks(
            dirs,
            install,
            here,
            low,
            settled_fp,
            &|fp| self.lock().prepass_failed.contains(&(fp, build.to_owned())),
            asked_to_end,
            game_runs,
            &mut |ev| {
                self.tell_prepass(ev);
                on_prepass(ev);
            },
        );
        self.lock().prepass_now = None;
        match res {
            crate::prepass::AfterCooks::NotDue => None,
            crate::prepass::AfterCooks::Settled(fp) => {
                self.lock().prepass_settled = Some((fp, build.to_owned()));
                None
            }
            crate::prepass::AfterCooks::Failed(fp) => {
                self.lock().prepass_failed.insert((fp, build.to_owned()));
                None
            }
            crate::prepass::AfterCooks::Running => Some(Stop::Running),
            crate::prepass::AfterCooks::Asked => Some(Stop::Asked),
            crate::prepass::AfterCooks::Canceled => {
                self.settle(fingerprint(dirs, install));
                Some(Stop::Canceled)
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
    crate::prepass::fingerprint_into(install, &mut h);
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
