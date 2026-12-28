//! The background cook (kiln_manage::cook_ahead; docs/kiln/launcher/app.md "Cooking mods"): a mod is cooked when it is
//! installed, not when the game starts. One worker thread for each game, woken by [`cook_ahead`]: by the watcher when
//! the game's profile, its Kiln or its exe changed, when the game ended and at the launcher's start, and by the window
//! coming to the front. It shows a task (kind `cook_ahead`) only while it has something to cook; the task's stage is
//! `<game>/<mod>` (`<game>/` while it waits for somebody else), its result `{gameId, mods, joined}`.
//!
//! No endless work: whoever interrupts it again and again is met with longer and longer waits ([`asked_wait`]), and a
//! round whose cook was done but could not be recorded (a full disk, a folder that cannot be written) is not repeated
//! at every wake ([`failed_rest`]). Play cooks in both cases, as always.

use super::app::{Sink, TaskProgress, close_task, open_task, to_value};
use kiln_manage::cook::ModCook;
use kiln_manage::cook_ahead::{Ahead, Round, Stop, TASK_KIND};
use kiln_manage::cooktools::Locate;
use kiln_manage::game::{GameInstall, GameKind};
use kiln_manage::paths::DataDirs;
use kiln_manage::task::Progress;
use kiln_manage::{Error, ErrorCode};
use std::cell::Cell;
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Arc, LazyLock, Mutex, OnceLock};
use std::time::{Duration, Instant};

/// Wakes that follow each other are answered by one round (an add writes several files).
const GATHER: Duration = Duration::from_secs(2);
const GATHER_MAX: Duration = Duration::from_secs(10);
/// Somebody else needed the game, a mod's folder or the data folder: looked at again this soon, [`ASKED_QUICK`] times
/// in a row, then after twice as long each time ([`asked_wait`]).
const AGAIN_ASKED: Duration = Duration::from_secs(2);
const ASKED_QUICK: u32 = 5;
const ASKED_MAX: Duration = Duration::from_secs(300);
/// A cook that ran and then ended in an error is not tried again for this long, whatever wakes the worker, and twice as
/// long each time it happens again ([`failed_rest`]).
const FAILED_REST: Duration = Duration::from_secs(1800);
const FAILED_REST_MAX: Duration = Duration::from_secs(8 * 3600);
/// The game was just started through Kiln (kiln_manage::cook::AFTER_START).
const AGAIN_STARTING: Duration = Duration::from_secs(30);
/// The game runs, or Steam changes its files. The end of either wakes the worker; this is for an end the watcher missed.
const AGAIN_RUNNING: Duration = Duration::from_secs(120);
/// How often the window coming to the front may wake: mods copied in from outside and game updates have no other sign.
const FOCUS_EVERY: Duration = Duration::from_secs(180);
/// How often a cook that runs looks whether Steam began to change the game's files.
const STEAM_EVERY: Duration = Duration::from_secs(2);
/// How soon a Cancel of a task that only waits is seen.
const CANCEL_EVERY: Duration = Duration::from_millis(500);
/// What the launcher's end waits for a running tool to be stopped and its mod put back.
const LEAVE_WAIT: Duration = Duration::from_secs(3);

struct Worker {
    ahead: Arc<Ahead>,
    wake: Sender<Sink>,
}

static WORKERS: LazyLock<Mutex<HashMap<String, Worker>>> = LazyLock::new(Default::default);
static PYTHON: OnceLock<Option<PathBuf>> = OnceLock::new();
static CLOSING: AtomicBool = AtomicBool::new(false);
/// "No Python" (or no zstd) is said once.
static SAID_NO_TOOLS: AtomicBool = AtomicBool::new(false);
static FOCUSED: Mutex<Option<Instant>> = Mutex::new(None);

/// The Python the launcher carries, told once at its start (commands::cook::bundled_python).
pub fn set_python(python: Option<PathBuf>) {
    if let Some(path) = python.clone() { kiln_manage::server::autocook::set_bundled_python(path); }
    let _ = PYTHON.set(python);
}

/// Cooks in the background what the mods of `game_id`'s profile need cooked, if anything: answers at once. Call it after
/// anything that can make a mod due; a call with nothing to do shows nothing and costs little. Events go to `sink`.
pub fn cook_ahead(sink: &Sink, game_id: &str) {
    if !CLOSING.load(Ordering::SeqCst) {
        with_worker(game_id, |w| {
            let _ = w.wake.send(sink.clone());
        });
    }
}

/// The game's worker, started when there is none yet.
fn with_worker<T>(game_id: &str, f: impl FnOnce(&Worker) -> T) -> T {
    let mut workers = WORKERS.lock().unwrap_or_else(|e| e.into_inner());
    f(workers.entry(game_id.to_string()).or_insert_with(|| {
        let (wake, woken) = channel();
        let ahead = Arc::new(Ahead::default());
        let state = Game::new(game_id, ahead.clone());
        // a failed spawn leaves a closed channel: no background cook, Play cooks as always
        let _ = std::thread::Builder::new().name("kiln-cook-ahead".into()).spawn(move || state.work(woken));
        Worker { ahead, wake }
    }))
}

/// [`cook_ahead`] for every game this launcher knows.
pub fn wake_all(sink: &Sink) {
    let _writing = crate::state::writing();
    let Ok(games) = crate::state::dirs().and_then(|d| kiln_manage::game::known(&d)) else { return };
    for g in games.iter().filter(|g| g.kind == GameKind::Client) {
        cook_ahead(sink, &g.id);
    }
}

/// The window came to the front: at most every few minutes, off the window's thread.
pub fn focused(sink: Sink) {
    if focus_due(&mut FOCUSED.lock().unwrap_or_else(|e| e.into_inner()), Instant::now()) {
        // a thread that cannot be made wakes nobody: Play cooks as always
        let _ = std::thread::Builder::new().name("kiln-cook-wake".into()).spawn(move || wake_all(&sink));
    }
}

/// Whether the window coming to the front at `now` wakes the background cooks (`last`: the time it last did).
fn focus_due(last: &mut Option<Instant>, now: Instant) -> bool {
    if last.is_some_and(|t| now.saturating_duration_since(t) < FOCUS_EVERY) {
        return false;
    }
    *last = Some(now);
    true
}

/// `first`, twice as long each further time, at most `max`.
fn doubled(first: Duration, times: u32, max: Duration) -> Duration {
    first.saturating_mul(1 << times.min(16)).min(max)
}

/// How long until the next look after the `n`th round in a row (from 1) that gave way without a mod done.
fn asked_wait(n: u32) -> Duration {
    doubled(AGAIN_ASKED, n.saturating_sub(ASKED_QUICK), ASKED_MAX)
}

/// How long no round runs after the `n`th cook in a row (from 1) that ended in an error.
fn failed_rest(n: u32) -> Duration {
    doubled(FAILED_REST, n.saturating_sub(1), FAILED_REST_MAX)
}

/// A game ended: what another game's running had left waiting (a shared mod folder) is looked at again.
pub fn forget_all() {
    for w in WORKERS.lock().unwrap_or_else(|e| e.into_inner()).values() {
        w.ahead.forget();
    }
}

/// The game's background cook, for Play to join (commands::cook::cook_run): made when there is none yet, so that no
/// round starts while Play cooks. Nothing is woken.
pub fn ahead_of(game_id: &str) -> Arc<Ahead> {
    with_worker(game_id, |w| w.ahead.clone())
}

/// The launcher ends: the running tools are stopped, their mods put back; nothing half done counts.
pub fn shutdown() {
    CLOSING.store(true, Ordering::SeqCst);
    kiln_manage::server::autocook::closing(true);
    let all: Vec<Arc<Ahead>> = WORKERS.lock().unwrap_or_else(|e| e.into_inner()).values().map(|w| w.ahead.clone()).collect();
    for ahead in &all {
        ahead.cancel();
    }
    let until = Instant::now() + LEAVE_WAIT;
    for ahead in &all {
        ahead.stop(until.saturating_duration_since(Instant::now()));
    }
}

/// [`shutdown`] for an end without the exit event: the AppImage's restart (exec: crate::render) and the update's Windows
/// installer, which ends this process and replaces the Python a tool may be running on (kiln-launcher-update's restart).
/// Dropped when the launcher stayed after all: cooks may run again.
#[must_use]
pub fn leaving() -> Leaving {
    shutdown();
    Leaving(())
}

/// [`leaving`]'s guard.
pub struct Leaving(#[allow(dead_code)] ());

impl Drop for Leaving {
    fn drop(&mut self) {
        kiln_manage::server::autocook::closing(false);
        CLOSING.store(false, Ordering::SeqCst);
        forget_all(); // what was stopped is due again
    }
}

/// The task of the round under way, kept while it waits for somebody else.
struct Open {
    task: TaskProgress,
    cancel: Arc<AtomicBool>,
    cooked: Vec<ModCook>,
    prepass_ran: bool,
    joined: bool,
    max_progress: f32,
    last_stage: String,
    last_report: Option<(Option<u32>, String)>,
}

struct Game {
    id: String,
    ahead: Arc<Ahead>,
    open: Option<Open>,
    /// Rounds in a row that gave way with no mod done ([`asked_wait`]). A wake starts them over.
    asked: u32,
    /// Cooks in a row that ended in an error, and until when no round runs for it ([`failed_rest`]).
    failed: u32,
    rest: Option<Instant>,
    /// The last look for the cook tools' Python found none.
    no_tools: bool,
}

impl Game {
    fn new(id: &str, ahead: Arc<Ahead>) -> Game {
        Game { id: id.to_string(), ahead, open: None, asked: 0, failed: 0, rest: None, no_tools: false }
    }

    fn work(mut self, woken: Receiver<Sink>) {
        // the sink to report to, and how long until the next round without a wake
        let mut again: Option<(Sink, Duration)> = None;
        loop {
            let mut sink = match again.take() {
                Some((sink, wait)) => match self.wait(&woken, wait) {
                    Ok(s) => {
                        self.asked = 0;
                        s
                    }
                    Err(RecvTimeoutError::Timeout) => sink,
                    Err(RecvTimeoutError::Disconnected) => return,
                },
                None => match woken.recv() {
                    Ok(s) => s,
                    Err(_) => return,
                },
            };
            let since = Instant::now();
            while since.elapsed() < GATHER_MAX {
                match woken.recv_timeout(GATHER) {
                    Ok(s) => sink = s,
                    Err(_) => break,
                }
            }
            // a panic (a bug) ends the round, not the worker: a task left open would say "running" for ever
            let wait = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| self.round(&sink))).unwrap_or_else(|_| {
                self.fail(Error::new(ErrorCode::Internal, "the background cook panicked (a bug; see launcher.log)"));
                None
            });
            again = wait.map(|wait| (sink, wait));
        }
    }

    /// The next wake, waited for at most `wait` (Timeout: the next round's time came). A Cancel of the task that waits
    /// ends the wait: the round then closes it.
    fn wait(&self, woken: &Receiver<Sink>, wait: Duration) -> Result<Sink, RecvTimeoutError> {
        let until = Instant::now() + wait;
        loop {
            let left = until.saturating_duration_since(Instant::now());
            let out = woken.recv_timeout(if self.open.is_some() { left.min(CANCEL_EVERY) } else { left });
            if !matches!(out, Err(RecvTimeoutError::Timeout)) || left <= CANCEL_EVERY || self.canceled() {
                return out;
            }
        }
    }

    /// The open task's Cancel was pressed.
    fn canceled(&self) -> bool {
        self.open.as_ref().is_some_and(|o| o.cancel.load(Ordering::Relaxed))
    }

    /// One round (kiln_manage::cook_ahead::Ahead::pass). -> how long until the next one without a wake.
    fn round(&mut self, sink: &Sink) -> Option<Duration> {
        if CLOSING.load(Ordering::SeqCst) || self.rest.is_some_and(|until| Instant::now() < until) {
            return None;
        }
        // a move of the data folder waits for this round to end; it asks the cook off first (commands/data_folder.rs)
        let _writing = crate::state::writing();
        if crate::folder::current().held_error().is_some() || crate::snapshot::startup::refusal().is_some() {
            return Some(AGAIN_STARTING);
        }
        let Some((dirs, install)) = look(&self.id) else {
            self.close(Ok(()), false);
            return None;
        };
        // Steam changes the game's files: nothing is made from half an update, and Steam finds no file of the game open
        if crate::watch::steam_updating(&install) {
            self.pause("Paused while Steam updates the game");
            return Some(AGAIN_RUNNING);
        }
        let (steam, looked) = (Cell::new(false), Cell::new(Instant::now()));
        let steam_came = || {
            if !steam.get() && looked.get().elapsed() >= STEAM_EVERY {
                looked.set(Instant::now());
                steam.set(crate::watch::steam_updating(&install));
            }
            steam.get()
        };
        let locate = Locate::from_process(checkout(), Some(dirs.root.join("cooktools")), PYTHON.get().cloned().flatten());
        // the player was told to install Python: no file of the game changes with that, so it is asked for here
        if self.no_tools && kiln_manage::cooktools::locate(&locate).is_ok() {
            self.no_tools = false;
            self.ahead.forget();
        }
        let cancel = self.open.as_ref().map(|o| o.cancel.clone()).unwrap_or_default();
        let cancel = Mutex::new(cancel);
        let ahead = self.ahead.clone();
        // borrowed, not taken: after a panic in the round the task is still here to be closed
        let open = std::cell::RefCell::new(&mut self.open);
        let game = &self.id;
        let round = self.ahead.pass_with_prepass(&dirs, &install, &locate, &mut |i, n, job, line| {
            let mut open = open.borrow_mut();
            let open: &mut Option<Open> = &mut open;
            if open.is_none() {
                let Some(task) = open_task(sink, TASK_KIND, "Cook mods in the background") else { return };
                let flag = task.cancel_flag();
                *cancel.lock().unwrap_or_else(|e| e.into_inner()) = flag.clone();
                *open = Some(Open {
                    task,
                    cancel: flag,
                    cooked: Vec::new(),
                    prepass_ran: false,
                    joined: false,
                    max_progress: 0.0,
                    last_stage: String::new(),
                    last_report: None,
                });
            }
            let Some(o) = open.as_mut() else { return };
            let (running, batch_done, batch_total, batch_failed) = ahead.progress_detail();
            let stage_mods = if running.is_empty() { job.id.clone() } else { running.join(",") };
            let stage = format!("{game}/{stage_mods}");
            let done = o.cooked.len() + batch_done;
            let failed = o.cooked.iter().filter(|m| !m.ok).count() + batch_failed;
            let total = (o.cooked.len() + batch_total.max(n)).max(done).max(i + 1);
            let raw_pct = (done as f32 / total.max(1) as f32).clamp(0.0, 0.999);
            let pct = raw_pct.max(o.max_progress);
            o.max_progress = pct;
            let said = if running.len() > 1 {
                if failed > 0 {
                    format!("Cooking {} mods ({done} of {total} done, {failed} failed)", running.len())
                } else {
                    format!("Cooking {} mods ({done} of {total} done)", running.len())
                }
            } else {
                match line {
                    None => format!("Cooking {} ({} of {total})", job.name, (done + 1).min(total)),
                    Some(l) => format!("{}: {l}", job.name),
                }
            };
            // one mod: no number (commands/cook.rs)
            let pct = (total > 1).then_some(pct);
            let pct_key = pct.map(|p| (p * 10_000.0).round() as u32);
            if o.last_stage != stage || o.last_report.as_ref().is_none_or(|(p, m)| *p != pct_key || m != &said) {
                o.last_stage = stage.clone();
                o.last_report = Some((pct_key, said.clone()));
                o.task.stage(&stage);
                o.task.report(pct, &said);
            }
        }, &mut |ev| {
            let mut open = open.borrow_mut();
            let open: &mut Option<Open> = &mut open;
            if open.is_none() {
                let Some(task) = open_task(sink, TASK_KIND, "Cook mods in the background") else { return };
                let flag = task.cancel_flag();
                *cancel.lock().unwrap_or_else(|e| e.into_inner()) = flag.clone();
                *open = Some(Open {
                    task,
                    cancel: flag,
                    cooked: Vec::new(),
                    prepass_ran: false,
                    joined: false,
                    max_progress: 0.0,
                    last_stage: String::new(),
                    last_report: None,
                });
            }
            let Some(o) = open.as_mut() else { return };
            o.prepass_ran = true;
            let stage = format!("{game}/prepass");
            let cooked = (o.cooked.len() + ahead.progress_detail().1) as u32;
            let (frac, said) = if ev.stage == "mod" && ev.total > 0 {
                let done = cooked.saturating_add(ev.current.min(ev.total));
                let total = cooked.saturating_add(ev.total);
                let pct = (done as f32 / total.max(1) as f32).clamp(0.0, 0.999).max(o.max_progress);
                o.max_progress = pct;
                (
                    Some(pct),
                    kiln_manage::start_progress::format_detail(&kiln_manage::start_progress::DetailKind::PrepNextStart { done, total }),
                )
            } else {
                (
                    (o.max_progress > 0.0).then_some(o.max_progress),
                    kiln_manage::start_progress::PREP_NEXT_START_PREFIX.to_string(),
                )
            };
            let pct_key = frac.map(|f| (f * 10_000.0).round() as u32);
            if o.last_stage != stage || o.last_report.as_ref().is_none_or(|(p, m)| *p != pct_key || m != &said) {
                o.last_stage = stage.clone();
                o.last_report = Some((pct_key, said.clone()));
                o.task.stage(&stage);
                o.task.report(frac, &said);
            }
        }, &|| CLOSING.load(Ordering::SeqCst) || cancel.lock().unwrap_or_else(|e| e.into_inner()).load(Ordering::Relaxed) || steam_came());
        if round.stop == Stop::Canceled && steam.get() {
            // not the player's Cancel: what is due stays due
            self.ahead.forget();
        }
        self.after(sink, round, steam.get())
    }

    /// What a round's end means for its task and for the next round. `steam`: Steam began to change the game's files.
    fn after(&mut self, sink: &Sink, round: Round, steam: bool) -> Option<Duration> {
        if !round.run.mods.is_empty() {
            self.asked = 0;
        }
        if let Some(o) = self.open.as_mut() {
            // Play can only speak for this round. Keep any earlier unjoined work visible too.
            o.joined = round.joined && o.cooked.is_empty();
            o.cooked.extend(round.run.mods.iter().cloned());
        }
        match round.stop {
            Stop::Done => {
                self.failed = 0;
                self.close(Ok(()), true);
                None
            }
            // Play cooks (no round runs meanwhile), and the player wants this task gone
            Stop::Asked if self.canceled() => {
                self.close(Err(Error::new(ErrorCode::Canceled, "Canceled")), false);
                None
            }
            Stop::Asked => {
                // A later wake may cook more mods after Play has gone. Give those their own task.
                if round.joined { self.close(Ok(()), false); }
                if let Some(o) = self.open.as_mut() {
                    // no mod is being cooked now: its row says so
                    let stage = format!("{}/", self.id);
                    o.last_stage = stage.clone();
                    o.last_report = None;
                    o.task.stage(&stage);
                    o.task.report(None, "Waiting for the launcher's other work");
                }
                self.asked += 1;
                Some(asked_wait(self.asked))
            }
            Stop::Running => {
                self.pause("Paused while the game runs");
                Some(AGAIN_RUNNING)
            }
            Stop::Starting => {
                self.pause("Paused while the game starts");
                Some(AGAIN_STARTING)
            }
            Stop::Canceled if steam => {
                self.pause("Paused while Steam updates the game");
                Some(AGAIN_RUNNING)
            }
            Stop::Canceled => {
                self.close(Err(Error::new(ErrorCode::Canceled, "Canceled")), false);
                None
            }
            Stop::NoTools(why) => {
                self.no_tools = true;
                if !SAID_NO_TOOLS.swap(true, Ordering::SeqCst)
                    && let Some(mut task) = open_task(sink, TASK_KIND, "Cook mods in the background")
                {
                    task.report(Some(1.0), &why);
                    close_task(task, to_value(Said { game_id: &self.id, mods: &round.run.mods, joined: round.joined }));
                }
                self.close(Ok(()), false);
                None
            }
            Stop::Failed(e) => {
                self.fail(e);
                None
            }
        }
    }

    /// A round that ended in an error. Where a tool had run already (a task is open), the next wake would cook the same
    /// mod again, to the same end: no round for a while ([`failed_rest`]). Play cooks all the same.
    fn fail(&mut self, e: Error) {
        super::app::launcher_log("cook", &format!("the background cook of {}: {}", self.id, e.message));
        if self.open.is_some() {
            self.failed += 1;
            self.rest = Some(Instant::now() + failed_rest(self.failed));
        }
        self.close(Err(e), false);
    }

    fn pause(&mut self, why: &str) {
        if let Some(o) = self.open.as_mut() {
            o.task.report(None, why);
        }
        self.close(Ok(()), false);
    }

    /// Ends the open task, if any: done with what was cooked, or with `out`'s error.
    /// `finished_clean`: true only when the round finished (`Stop::Done`), never when paused or missing tools.
    fn close(&mut self, out: Result<(), Error>, finished_clean: bool) {
        let Some(mut o) = self.open.take() else { return };
        let failed: Vec<&str> = o.cooked.iter().filter(|m| !m.ok).take(5).map(|m| m.id.as_str()).collect();
        if out.is_ok() {
            let bad = o.cooked.iter().filter(|m| !m.ok).count();
            let said = if bad > 0 {
                format!("{} cooked, {bad} failed ({})", o.cooked.len() - bad, failed.join(", "))
            } else if o.cooked.is_empty() {
                if finished_clean && o.prepass_ran {
                    o.task.report(Some(1.0), "Mods prepared for the next start");
                }
                // paused before the first mod was done, or it went away meanwhile: the reason said last stays
                return close_task(o.task, to_value(Said { game_id: &self.id, mods: &o.cooked, joined: o.joined }));
            } else {
                format!("{} cooked", o.cooked.len())
            };
            // end_task sets 100% on Done. A single mod still has no percentage while Running.
            o.task.report((o.cooked.len() > 1).then_some(1.0), &said);
        }
        let value = to_value(Said { game_id: &self.id, mods: &o.cooked, joined: o.joined });
        close_task(o.task, out.and(value));
    }
}

/// The task's result.
#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct Said<'a> {
    game_id: &'a str,
    mods: &'a [ModCook],
    /// Play waited for this cook: Play says what failed.
    joined: bool,
}

/// A Kiln checkout to take the cook tools from: only the tests have one (stand-in tools).
#[cfg(not(test))]
fn checkout() -> Option<PathBuf> {
    None
}
#[cfg(test)]
use tests::checkout;

/// The data folder and the game as it is now (a game update changes its build), None when the game is gone or is a
/// dedicated server.
fn look(game_id: &str) -> Option<(DataDirs, GameInstall)> {
    let dirs = crate::state::dirs().ok()?;
    let mut install = crate::state::game(game_id).ok()?;
    if install.kind != GameKind::Client {
        return None;
    }
    if let Ok(fresh) = kiln_manage::game::refresh_build(&dirs, &install) {
        install = fresh;
    }
    Some((dirs, install))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::commands::app::{Task, TaskState};
    use kiln_manage::game::{PathMode, Platform};

    /// The launcher's own part, with the cook tools this build carries and whatever they say of a made-up mod: a wake
    /// for a game with a mod to cook opens one task, stages it on the mod and ends it with the result; the same wake
    /// again, with the mod cooked or failed, shows nothing; and nothing waits for that task.
    #[test]
    fn a_wake_cooks_in_a_task_of_its_own_and_a_second_one_shows_nothing() {
        let _serial = crate::folder::test_serial();
        let dirs = crate::state::dirs().unwrap();
        let locate = Locate::from_process(None, Some(dirs.root.join("cooktools")), None);
        if let Err(e) = kiln_manage::cooktools::locate(&locate) {
            eprintln!("skipped: no Python for the cook tools here: {}", e.message);
            return;
        }
        let root = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "cook-ahead").unwrap();
        let path = root.path().join("game");
        let folder = path.join("kiln/profiles/p/kiln/horse");
        std::fs::create_dir_all(folder.join("assets")).unwrap();
        std::fs::write(folder.join("kiln.mod.json"),
            br#"{"id":"horse","name":"Horse","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll"}"#).unwrap();
        std::fs::write(folder.join("assets/cook.json"), br#"{"format":1,"tool":"modelcook","out":"cooked","steps":[]}"#).unwrap();
        std::fs::write(path.join("kiln/profile.json"),
            br#"{"format":1,"id":"p","generation":1,"mods":{"kiln":[{"id":"horse","path":"profiles/p/kiln/horse","enabled":true}]}}"#).unwrap();
        let install = GameInstall { id: "cook-ahead-test".into(), kind: GameKind::Client, path, exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None, build_id: Some("100".into()),
            exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
        kiln_manage::game::write_record(&dirs, &install, None).unwrap();

        let tasks: Arc<Mutex<Vec<Task>>> = Default::default();
        let heard = tasks.clone();
        let sink = Sink::Fn(Arc::new(move |event: &str, value: serde_json::Value| {
            if event == crate::events::TASK {
                heard.lock().unwrap().push(serde_json::from_value(value).unwrap());
            }
        }));
        cook_ahead(&sink, &install.id);
        let until = Instant::now() + Duration::from_secs(90);
        let ended = loop {
            if let Some(t) = tasks.lock().unwrap().iter().find(|t| t.state != TaskState::Running) {
                break t.clone();
            }
            assert!(Instant::now() < until, "no cook task ended: {:?}", tasks.lock().unwrap());
            std::thread::sleep(Duration::from_millis(100));
        };
        assert_eq!((ended.kind.as_str(), ended.state), (TASK_KIND, TaskState::Done), "{ended:?}");
        assert_eq!(ended.stage.as_deref(), Some("cook-ahead-test/horse"));
        let result = ended.result.unwrap();
        assert_eq!((&result["gameId"], &result["joined"], &result["mods"][0]["id"]),
            (&"cook-ahead-test".into(), &false.into(), &"horse".into()), "{result}");
        assert!(crate::commands::app::begin_alone(|running| !running.iter().any(|t| t.starts_with("Cook mods"))));

        let heard_before = tasks.lock().unwrap().len();
        cook_ahead(&sink, &install.id);
        std::thread::sleep(GATHER * 3);
        assert_eq!(tasks.lock().unwrap().len(), heard_before, "{:?}", tasks.lock().unwrap());
    }

    // ---- with stand-in cook tools (a made-up checkout), which wait while a test holds them

    static TOOLS: Mutex<Option<PathBuf>> = Mutex::new(None);

    pub(super) fn checkout() -> Option<PathBuf> {
        TOOLS.lock().unwrap_or_else(|e| e.into_inner()).clone()
    }

    /// The stand-in's modelcook: a line in `ctl/runs`, half a cooked file, a wait while `ctl/<mod>.hold` is there, then
    /// the cooked file.
    const STAND_IN: &str = r#"import hashlib, json, os, pathlib, sys, time
args = sys.argv[1:]
if '--check' in args:
    sys.exit(1)
recipe = pathlib.Path(args[args.index('recipe') + 1])
mod = recipe.parent.parent
game = pathlib.Path(args[args.index('--game') + 1])
ctl = pathlib.Path(__file__).parents[3] / 'ctl'
with open(ctl / 'runs', 'a') as f:
    f.write(mod.name + '\n')
out = mod / 'assets' / 'cooked'
out.mkdir(parents=True, exist_ok=True)
(out / 'horse.blob').write_bytes(b'half')
until = time.time() + 60
while (ctl / (mod.name + '.hold')).exists() and time.time() < until:
    time.sleep(0.05)
(out / 'horse.blob').write_bytes(b'cooked')
if os.environ.get('KILN_COOK_RECEIPT') == '1':
    receipts = game / 'kiln' / 'state' / 'cook-receipts'
    receipts.mkdir(parents=True, exist_ok=True)
    (receipts / (mod.name + '.json')).write_text(json.dumps({'format': 1, 'tool': 'modelcook', 'mod': str(mod),
        'recipe': 'assets/cook.json', 'files': {'cooked/horse.blob': hashlib.sha256(b'cooked').hexdigest()}}))
print('ok: 1 file(s)')
"#;

    fn put(path: PathBuf, text: &str) {
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(path, text).unwrap();
    }

    /// A game of its own with the stand-in tools; its Steam library says the game is whole (`steam`).
    struct World {
        root: kiln_manage::library::TempDir,
        dirs: DataDirs,
        game: GameInstall,
        tasks: Arc<Mutex<Vec<Task>>>,
        sink: Sink,
        _serial: crate::folder::TestGuard,
    }

    impl Drop for World {
        fn drop(&mut self) {
            *TOOLS.lock().unwrap_or_else(|e| e.into_inner()) = None;
            kiln_manage::server::autocook::closing(false);
            CLOSING.store(false, Ordering::SeqCst);
        }
    }

    /// Collects the tasks it is told of.
    fn listener() -> (Sink, Arc<Mutex<Vec<Task>>>) {
        let tasks: Arc<Mutex<Vec<Task>>> = Default::default();
        let heard = tasks.clone();
        let sink = Sink::Fn(Arc::new(move |event: &str, value: serde_json::Value| {
            if event == crate::events::TASK {
                heard.lock().unwrap().push(serde_json::from_value(value).unwrap());
            }
        }));
        (sink, tasks)
    }

    fn eventually(what: &str, mut is: impl FnMut() -> bool) {
        let until = Instant::now() + Duration::from_secs(40);
        while !is() {
            assert!(Instant::now() < until, "not within 40 seconds: {what}");
            std::thread::sleep(Duration::from_millis(50));
        }
    }

    /// None where the stand-in cannot run (no python3 the cook tools accept): the test then says so and ends.
    fn world(name: &str, mods: &[&str]) -> Option<World> {
        let serial = crate::folder::test_serial();
        let root = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "cook-world").unwrap();
        let repo = root.path().join("repo");
        put(repo.join("VERSION"), &format!("{}\n", kiln_manage::version()));
        put(repo.join("tools/modelcook/modelcook.py"), STAND_IN);
        for script in ["tools/impact/impact.py", "tools/soundcook/soundcook.py", "tools/animcook/animcook.py", "tools/kfc/kfc/__init__.py"] {
            put(repo.join(script), "");
        }
        put(repo.join("tools/kfc/kfc/archive.py"), "def zstd_backend():\n    return 'stdlib'\n");
        std::fs::create_dir_all(root.path().join("ctl")).unwrap();
        if let Err(e) = kiln_manage::cooktools::locate(&Locate::from_process(Some(repo.clone()), None, None)) {
            eprintln!("skipped: no Python for the cook tools here: {}", e.message);
            return None;
        }
        *TOOLS.lock().unwrap() = Some(repo);
        let library = root.path().join("steam");
        let game = GameInstall { id: format!("cook-{name}"), kind: GameKind::Client, path: library.join("steamapps/common/Enshrouded"),
            exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID, library: Some(library), platform: Platform::Proton,
            prefix: None, build_id: Some("100".into()), exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
        let dirs = crate::state::dirs().unwrap();
        let (sink, tasks) = listener();
        let w = World { root, dirs, game, tasks, sink, _serial: serial };
        w.steam(4);
        w.profile(mods);
        kiln_manage::game::write_record(&w.dirs, &w.game, None).unwrap();
        Some(w)
    }

    impl World {
        /// What Steam says it does with the game (its manifest's StateFlags: 4 whole, 1026 updating).
        fn steam(&self, flags: u32) {
            put(self.game.library.as_ref().unwrap().join(format!("steamapps/appmanifest_{}.acf", self.game.app_id)), &format!(
                "\"AppState\"\n{{\n\t\"appid\"\t\"{}\"\n\t\"name\"\t\"Enshrouded\"\n\t\"installdir\"\t\"Enshrouded\"\n\t\"StateFlags\"\t\"{flags}\"\n\t\"buildid\"\t\"100\"\n}}\n",
                self.game.app_id));
        }

        fn folder(&self, id: &str) -> PathBuf {
            self.game.path.join("kiln/profiles/p/kiln").join(id)
        }

        /// The game's profile names these mods; a new one has what an earlier cook made of it (`old`).
        fn profile(&self, ids: &[&str]) {
            for id in ids {
                let f = self.folder(id);
                if !f.exists() {
                    put(f.join("kiln.mod.json"), &format!(r#"{{"id":"{id}","name":"{id} name","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll"}}"#));
                    put(f.join("assets/cook.json"), r#"{"format":1,"tool":"modelcook","out":"cooked","steps":[]}"#);
                    put(f.join("assets/cooked/horse.blob"), "old");
                }
            }
            let mods: Vec<serde_json::Value> = ids.iter()
                .map(|id| serde_json::json!({ "id": id, "path": format!("profiles/p/kiln/{id}"), "enabled": true })).collect();
            put(self.game.path.join("kiln/profile.json"),
                &serde_json::json!({ "format": 1, "id": "p", "generation": ids.len(), "mods": { "kiln": mods } }).to_string());
        }

        fn hold(&self, id: &str) {
            put(self.root.path().join(format!("ctl/{id}.hold")), "");
        }

        fn release(&self, id: &str) {
            std::fs::remove_file(self.root.path().join(format!("ctl/{id}.hold"))).unwrap();
        }

        /// The tool's runs so far, by mod.
        fn runs(&self) -> Vec<String> {
            std::fs::read_to_string(self.root.path().join("ctl/runs")).unwrap_or_default().lines().map(str::to_string).collect()
        }

        fn blob(&self, id: &str) -> String {
            std::fs::read_to_string(self.folder(id).join("assets/cooked/horse.blob")).unwrap_or_default()
        }

        fn wake(&self) {
            cook_ahead(&self.sink, &self.game.id);
        }

        /// A wake, then until the tool has written half of `id`'s cooked file.
        fn wake_and_cook(&self, id: &str) {
            self.wake();
            eventually("the cook runs", || self.blob(id) == "half");
        }

        /// The newest word on the task that was opened last.
        fn task(&self) -> Option<Task> {
            self.tasks.lock().unwrap().last().cloned()
        }

        fn ended(&self, state: TaskState) -> Task {
            eventually("the task ended", || self.task().is_some_and(|t| t.state != TaskState::Running));
            let t = self.task().unwrap();
            assert_eq!(t.state, state, "{t:?}");
            t
        }

        /// How many tasks there were.
        fn opened(&self) -> usize {
            self.tasks.lock().unwrap().iter().map(|t| t.id.clone()).collect::<std::collections::HashSet<_>>().len()
        }
    }

    #[test]
    fn cancel_stops_the_cook_and_the_same_wakes_do_not_start_it_again() {
        let Some(w) = world("cancel", &["horse"]) else { return };
        w.hold("horse");
        w.wake_and_cook("horse");
        tauri::async_runtime::block_on(crate::commands::app::task_cancel(w.task().unwrap().id)).unwrap();
        w.ended(TaskState::Canceled);
        assert_eq!(w.blob("horse"), "old", "the mod keeps the files it had");
        for _ in 0..3 {
            w.wake(); // the window comes to the front, the watcher looks: nothing changed
            std::thread::sleep(GATHER + Duration::from_millis(800));
        }
        assert_eq!((w.runs().len(), w.opened()), (1, 1));
        // a change makes it due again
        w.release("horse");
        w.profile(&["horse", "cow"]);
        w.wake();
        eventually("both are cooked", || w.blob("horse") == "cooked" && w.blob("cow") == "cooked");
    }

    #[test]
    fn an_add_does_not_wait_for_the_cook_and_the_cook_goes_on_after_it_in_the_same_task() {
        let Some(w) = world("asked", &["horse"]) else { return };
        w.hold("horse");
        w.wake_and_cook("horse");
        assert_eq!(w.task().unwrap().stage.as_deref(), Some("cook-asked/horse"));
        let asked = Instant::now();
        let adding = kiln_manage::quick::hold(&w.dirs).unwrap(); // what an add, a save and a switch hold
        assert!(asked.elapsed() < Duration::from_secs(5), "{:?}", asked.elapsed());
        assert_eq!(w.blob("horse"), "old");
        // it says that it waits, and names no mod: no row shows "Cooking" meanwhile
        eventually("the task waits", || w.task().is_some_and(|t| t.stage.as_deref() == Some("cook-asked/")
            && t.message.as_deref() == Some("Waiting for the launcher's other work") && t.state == TaskState::Running));
        w.release("horse");
        drop(adding);
        let t = w.ended(TaskState::Done);
        assert_eq!((w.blob("horse").as_str(), w.runs().len(), w.opened()), ("cooked", 2, 1));
        assert_eq!(t.result.unwrap()["mods"][0]["ok"], true);
    }

    /// The notice says what to install; nothing of the game changes when the player does.
    #[test]
    fn a_python_installed_later_is_found_by_the_next_wake() {
        let Some(w) = world("python", &["horse"]) else { return };
        let zstd = |says: &str| put(w.root.path().join("repo/tools/kfc/kfc/archive.py"), &format!("def zstd_backend():\n    return {says}\n"));
        zstd("None");
        SAID_NO_TOOLS.store(false, Ordering::SeqCst);
        w.wake();
        let said = w.ended(TaskState::Done);
        assert!(said.result.unwrap().to_string().contains("zstd"));
        w.wake(); // still none: not said again
        std::thread::sleep(GATHER * 3);
        assert_eq!((w.runs().len(), w.opened()), (0, 1));
        zstd("'stdlib'");
        w.wake();
        eventually("the mod is cooked", || w.blob("horse") == "cooked");
    }

    /// Also when it waits for long already: Cancel is seen at once, not at the next look.
    #[test]
    fn a_task_that_waits_can_be_canceled() {
        let Some(w) = world("wait", &["horse"]) else { return };
        w.hold("horse");
        w.wake_and_cook("horse");
        let adding = kiln_manage::quick::hold(&w.dirs).unwrap();
        // six looks in a row (2 seconds and the gathering each), then the pauses grow
        std::thread::sleep((AGAIN_ASKED + GATHER) * 6);
        let t = w.task().unwrap();
        assert_eq!(t.state, TaskState::Running);
        let asked = Instant::now();
        tauri::async_runtime::block_on(crate::commands::app::task_cancel(t.id)).unwrap();
        w.ended(TaskState::Canceled);
        assert!(asked.elapsed() < GATHER + Duration::from_secs(2), "{:?}", asked.elapsed());
        drop(adding);
        std::thread::sleep(GATHER + Duration::from_secs(2));
        assert_eq!((w.runs().len(), w.blob("horse").as_str()), (1, "old"));
    }

    #[test]
    fn play_joins_the_cook_and_none_starts_while_play_cooks() {
        let Some(w) = world("join", &["horse"]) else { return };
        w.hold("horse");
        w.wake_and_cook("horse");
        let ahead = ahead_of(&w.game.id);
        let mut heard = Vec::new();
        let joined = std::thread::scope(|s| {
            s.spawn(|| {
                std::thread::sleep(Duration::from_millis(400));
                w.release("horse");
            });
            ahead.join(&mut |_, _, job, _| heard.push(job.id.clone()), &|| false)
        });
        assert!(heard.contains(&"horse".to_string()), "Play shows the cook it waits for");
        assert_eq!(joined.cooked.iter().map(|(m, _)| (m.id.as_str(), m.ok)).collect::<Vec<_>>(), [("horse", true)]);
        assert_eq!(w.ended(TaskState::Done).result.unwrap()["joined"], true, "Play says what failed, not the background");
        assert!(matches!(&joined.took[..], [(id, _, took)] if id == "horse" && *took >= Duration::from_millis(400)), "{:?}", joined.took);
        assert!(w.tasks.lock().unwrap().iter().filter(|t| t.stage.as_deref() == Some("cook-join/horse") && t.state == TaskState::Running && t.message.is_some())
            .all(|t| t.progress.is_none()), "one mod: no percentage");
        // a mod added while Play is at it waits for Play
        w.profile(&["horse", "cow"]);
        w.wake();
        std::thread::sleep(GATHER + AGAIN_ASKED + Duration::from_secs(1));
        assert_eq!(w.runs(), ["horse"]);
        drop(joined);
        eventually("the other mod is cooked", || w.blob("cow") == "cooked");
        assert_eq!(w.runs(), ["horse", "cow"], "nothing twice");
    }

    #[test]
    fn several_mods_cooking_at_once_list_all_in_stage_and_report_done_count() {
        let Some(w) = world("multi", &["horse", "cow"]) else { return };
        ahead_of(&w.game.id).set_budget(Some(kiln_manage::cook_pool::Budget {
            threads: 8,
            free_memory: Some(16 << 30),
            total_memory: Some(32 << 30),
            steam_deck: false,
            other_game_busy: Some(false),
            places_dir: Some(w.root.path().join("places")),
        }));
        w.hold("horse");
        w.hold("cow");
        w.wake();
        eventually("both mods start cooking side by side", || {
            w.tasks.lock().unwrap().iter().any(|t| {
                t.kind == TASK_KIND
                    && t.state == TaskState::Running
                    && t.stage.as_deref() == Some("cook-multi/horse,cow")
                    && t.message.as_deref() == Some("Cooking 2 mods (0 of 2 done)")
            })
        });
        w.release("cow");
        eventually("stage drops finished mod while first keeps cooking", || {
            w.blob("cow") == "cooked"
                && w.tasks.lock().unwrap().last().is_some_and(|t| {
                    t.state == TaskState::Running && t.stage.as_deref() == Some("cook-multi/horse")
                })
        });
        w.release("horse");
        let ended = w.ended(TaskState::Done);
        assert_eq!(ended.kind, TASK_KIND);
        let result = ended.result.unwrap();
        assert_eq!(result["mods"][0]["id"], "horse");
        assert_eq!(result["mods"][1]["id"], "cow");
        assert_eq!((w.blob("horse").as_str(), w.blob("cow").as_str()), ("cooked", "cooked"));
    }

    #[test]
    fn parallel_progress_never_goes_back_and_stays_steady_without_flicker() {
        let Some(w) = world("steady", &["alpha", "beta", "gamma"]) else { return };
        ahead_of(&w.game.id).set_budget(Some(kiln_manage::cook_pool::Budget {
            threads: 8,
            free_memory: Some(16 << 30),
            total_memory: Some(32 << 30),
            steam_deck: false,
            other_game_busy: Some(false),
            places_dir: Some(w.root.path().join("places")),
        }));
        w.hold("alpha");
        w.hold("beta");
        w.hold("gamma");
        w.wake();
        eventually("all three cook side by side", || {
            w.tasks.lock().unwrap().iter().any(|t| {
                t.kind == TASK_KIND
                    && t.state == TaskState::Running
                    && t.stage.as_deref() == Some("cook-steady/alpha,beta,gamma")
            })
        });
        // While multiple mods cook at once, message must use the steady summary ("Cooking 3 mods (0 of 3 done)"),
        // NOT flicker with per-mod tool lines.
        let multi_msgs: Vec<String> = w.tasks.lock().unwrap().iter()
            .filter(|t| t.state == TaskState::Running && t.stage.as_deref() == Some("cook-steady/alpha,beta,gamma"))
            .filter_map(|t| t.message.clone())
            .collect();
        assert!(multi_msgs.iter().any(|m| m.starts_with("Cooking 3 mods (0 of 3 done)")), "expected steady multi-mod summary, got: {multi_msgs:?}");
        assert!(multi_msgs.iter().all(|m| !m.contains(" · ")), "multi-mod message must not flicker per-mod tool lines: {multi_msgs:?}");

        // Finish alpha so progress moves to 33%, then add 3 new mods mid-round and verify progress NEVER goes backwards!
        w.release("alpha");
        eventually("alpha done", || w.blob("alpha") == "cooked");
        w.profile(&["alpha", "beta", "gamma", "delta", "epsilon", "zeta"]);
        w.release("beta");
        w.release("gamma");
        w.ended(TaskState::Done);
        let pcts: Vec<f32> = w.tasks.lock().unwrap().iter()
            .filter(|t| t.kind == TASK_KIND)
            .filter_map(|t| t.progress)
            .collect();
        assert!(pcts.len() >= 2, "expected progress updates: {pcts:?}");
        for pair in pcts.windows(2) {
            assert!(pair[1] + 1e-6 >= pair[0], "progress went backwards: {pcts:?}");
        }
    }

    #[test]
    fn the_launchers_end_stops_the_tool_and_puts_the_mod_back_at_once() {
        let Some(w) = world("end", &["horse"]) else { return };
        w.hold("horse");
        w.wake_and_cook("horse");
        let end = Instant::now();
        shutdown();
        assert!(end.elapsed() < LEAVE_WAIT, "{:?}", end.elapsed());
        assert_eq!(w.blob("horse"), "old");
        w.release("horse");
        w.wake();
        std::thread::sleep(GATHER + Duration::from_secs(1));
        assert_eq!((w.blob("horse").as_str(), w.runs().len()), ("old", 1), "the tool is gone, and nothing starts after");
    }

    /// The AppImage's restart and the Windows installer end the launcher without its exit event.
    #[test]
    fn a_restart_stops_the_tool_first_and_one_that_did_not_happen_lets_the_cook_go_on() {
        let Some(w) = world("restart", &["horse"]) else { return };
        w.hold("horse");
        w.wake_and_cook("horse");
        let leaving = leaving();
        assert_eq!(w.blob("horse"), "old");
        w.release("horse");
        w.wake();
        std::thread::sleep(GATHER + Duration::from_secs(1));
        assert_eq!(w.runs().len(), 1);
        drop(leaving);
        w.wake();
        eventually("cooked after all", || w.blob("horse") == "cooked");
    }

    #[test]
    fn nothing_is_cooked_while_steam_updates_the_game() {
        let Some(w) = world("steam", &["horse"]) else { return };
        w.steam(1026);
        w.wake();
        std::thread::sleep(GATHER + Duration::from_secs(1));
        assert_eq!((w.runs().len(), w.opened()), (0, 0));
        // Steam begins while a mod is cooked: the tool lets go of the game's files, the mod is cooked after the update
        w.steam(4);
        w.hold("horse");
        w.wake_and_cook("horse");
        w.steam(1026);
        let t = w.ended(TaskState::Done);
        assert_eq!((t.message.as_deref(), w.blob("horse").as_str()), (Some("Paused while Steam updates the game"), "old"));
        w.steam(4);
        w.release("horse");
        w.wake();
        eventually("cooked after the update", || w.blob("horse") == "cooked");
    }

    #[test]
    fn a_panic_ends_the_task_and_not_the_worker() {
        let Some(w) = world("panic", &["horse"]) else { return };
        let (heard, tasks) = listener();
        let n = std::sync::atomic::AtomicUsize::new(0);
        let sink = Sink::Fn(Arc::new(move |event: &str, value: serde_json::Value| {
            heard.emit(event, value);
            if n.fetch_add(1, Ordering::SeqCst) == 1 {
                panic!("a test's panic in the middle of a round");
            }
        }));
        cook_ahead(&sink, &w.game.id);
        eventually("the task ended", || tasks.lock().unwrap().last().is_some_and(|t| t.state == TaskState::Failed));
        assert!(with_worker(&w.game.id, |k| k.wake.send(w.sink.clone())).is_ok(), "the worker lives");
        assert!(!ahead_of(&w.game.id).running());
    }

    // ---- cook_run itself (commands::cook::run), beside other cooks

    /// A task's progress a test can read, and its Cancel.
    #[derive(Clone, Default)]
    struct Shown {
        said: Arc<Mutex<Vec<String>>>,
        percentages: Arc<Mutex<Vec<f32>>>,
        stage: Arc<Mutex<String>>,
        cancel: Arc<AtomicBool>,
    }

    impl Progress for Shown {
        fn report(&mut self, progress: Option<f32>, message: &str) {
            if let Some(pct) = progress {
                self.percentages.lock().unwrap().push(pct);
            }
            self.said.lock().unwrap().push(message.to_owned());
        }
        fn stage(&mut self, id: &str) {
            *self.stage.lock().unwrap() = id.to_owned();
        }
        fn canceled(&self) -> bool {
            self.cancel.load(Ordering::SeqCst)
        }
    }

    /// Work asked for, in a thread of its own.
    struct Asked<T> {
        shown: Shown,
        thread: std::thread::JoinHandle<Result<T, Error>>,
    }

    const WAITS: &str = "Waiting for the launcher's other work";

    impl<T> Asked<T> {
        fn says(&self, what: &str) {
            eventually(what, || self.shown.said.lock().unwrap().iter().any(|l| l.contains(what)));
        }

        fn cancel(&self) {
            self.shown.cancel.store(true, Ordering::SeqCst);
        }

        fn answer(self) -> Result<T, Error> {
            self.thread.join().unwrap()
        }

        /// It was canceled: whether while it waited for somebody else's cook.
        fn canceled_waiting(self) -> bool {
            let e = self.answer().err().expect("canceled");
            assert_eq!(e.code, ErrorCode::Canceled, "{e:?}");
            e.detail.is_some_and(|d| d["kind"] == kiln_manage::cook_turn::WAITING_KIND)
        }
    }

    impl World {
        /// Play's cook, or with `id` "Cook again" of that mod.
        fn cook(&self, id: Option<&'static str>) -> Asked<serde_json::Value> {
            let (dirs, game, shown) = (self.dirs.clone(), self.game.clone(), Shown::default());
            let mut p = shown.clone();
            let thread = std::thread::spawn(move || {
                let locate = Locate::from_process(checkout(), None, None);
                super::super::cook::run(&dirs, &game, id, &locate, &mut p)
            });
            Asked { shown, thread }
        }

        /// The step of a start that comes before its cook.
        fn step_of_a_start(&self) -> Asked<()> {
            let (game, shown) = (self.game.clone(), Shown::default());
            let mut p = shown.clone();
            Asked { shown, thread: std::thread::spawn(move || super::super::cook::turn_of(&game, &mut p).map(drop)) }
        }

        /// Another program's hold of the game (kilnctl, a second launcher).
        fn held_by_another_program(&self) -> kiln_manage::state::HeldLock {
            kiln_manage::state::lock_game(&self.game.path, Duration::from_secs(5), &|| false).unwrap().expect("a game with Kiln")
        }
    }

    /// (mod, whether it is cooked), in the order of their names.
    fn mods_of(answer: &serde_json::Value) -> Vec<(String, bool)> {
        let mut m: Vec<_> = answer["mods"].as_array().unwrap().iter()
            .map(|m| (m["id"].as_str().unwrap().to_owned(), m["ok"].as_bool().unwrap())).collect();
        m.sort();
        m
    }

    #[test]
    fn play_waits_for_a_cook_again_shows_it_and_cooks_only_what_is_left() {
        let Some(w) = world("turns", &["horse", "cow"]) else { return };
        w.hold("horse");
        let again = w.cook(Some("horse"));
        eventually("the cook runs", || w.blob("horse") == "half");
        let play = w.cook(None);
        play.says(WAITS);
        play.says("horse name");
        assert_eq!((play.shown.stage.lock().unwrap().as_str(), again.shown.stage.lock().unwrap().as_str()), ("cook-turns/", ""), "Play's names its game");
        assert!(!play.thread.is_finished() && w.runs() == ["horse"]);
        w.release("horse");
        let shown = again.shown.clone();
        assert_eq!(mods_of(&again.answer().unwrap()), [("horse".to_string(), true)]);
        assert!(shown.percentages.lock().unwrap().is_empty(), "Cooking one mod has no percentage before the task ends");
        assert_eq!(mods_of(&play.answer().unwrap()), [("cow".to_string(), true), ("horse".to_string(), true)]);
        assert_eq!(w.runs(), ["horse", "cow"]);
    }

    /// Play says what its own cook did: "Cook again" of another mod, which waited for it, does not say it once more.
    #[test]
    fn a_cook_again_that_waited_answers_with_its_own_mod_only() {
        let Some(w) = world("own", &["cow"]) else { return };
        assert_eq!(mods_of(&w.cook(None).answer().unwrap()), [("cow".to_string(), true)]);
        w.profile(&["cow", "horse"]);
        w.hold("horse");
        let play = w.cook(None);
        eventually("Play cooks", || w.blob("horse") == "half");
        let again = w.cook(Some("cow"));
        again.says("horse name");
        w.release("horse");
        assert_eq!(mods_of(&play.answer().unwrap()), [("horse".to_string(), true)]);
        again.says("cow name");
        assert_eq!(mods_of(&again.answer().unwrap()), [("cow".to_string(), true)]);
        assert_eq!(w.runs(), ["cow", "horse", "cow"]);
    }

    /// The game was updated while Play waited: what the other cook made of the old build is not started with.
    #[test]
    fn a_game_updated_during_the_wait_is_cooked_for_its_new_build() {
        let Some(w) = world("updated", &["horse"]) else { return };
        w.hold("horse");
        let again = w.cook(Some("horse"));
        eventually("the cook runs", || w.blob("horse") == "half");
        let play = w.cook(None);
        play.says(WAITS);
        let manifest = w.game.library.as_ref().unwrap().join(format!("steamapps/appmanifest_{}.acf", w.game.app_id));
        put(manifest.clone(), &std::fs::read_to_string(&manifest).unwrap().replace("\"100\"", "\"200\""));
        w.release("horse");
        again.answer().unwrap();
        assert_eq!(mods_of(&play.answer().unwrap()), [("horse".to_string(), true)]);
        assert_eq!(w.runs(), ["horse", "horse"]);
    }

    /// Said at once, not after the lock's own ten seconds; a Cancel then ends the start, it does not go on without the
    /// cook into a game that another program holds.
    #[test]
    fn another_programs_hold_is_said_at_once_and_a_cancel_of_it_is_one_of_the_wait() {
        let Some(w) = world("another", &["horse"]) else { return };
        let held = w.held_by_another_program();
        let asked = Instant::now();
        let (play, step) = (w.cook(None), w.step_of_a_start());
        play.says(WAITS);
        // one of the two has the turn and finds the lock; the other waits for that turn
        step.says(WAITS);
        assert!(asked.elapsed() < Duration::from_secs(5), "{:?}", asked.elapsed());
        assert!(!play.thread.is_finished() && !step.thread.is_finished());
        play.cancel();
        step.cancel();
        assert!(play.canceled_waiting() && step.canceled_waiting());
        // a step alone, with nobody's turn to wait for: the lock is waited for all the same
        let step = w.step_of_a_start();
        step.says(WAITS);
        assert!(!step.thread.is_finished());
        drop(held);
        step.answer().unwrap();
        assert!(w.runs().is_empty());
    }

    /// The player cancels Play's own cook, which had waited before: the start goes on without it, as it always did.
    #[test]
    fn a_cancel_of_plays_own_cook_after_a_wait_is_no_canceled_wait() {
        let Some(w) = world("ownstop", &["horse"]) else { return };
        let held = w.held_by_another_program();
        w.hold("horse");
        let play = w.cook(None);
        std::thread::sleep(Duration::from_millis(500));
        drop(held);
        eventually("Play cooks", || w.blob("horse") == "half");
        play.cancel();
        assert!(!play.canceled_waiting());
        assert_eq!(w.blob("horse"), "old");
    }

    /// A Kiln part that a start has to add first: the install comes after the cook, and no other cook gets between.
    #[test]
    fn a_start_with_a_step_before_its_cook_waits_for_the_cook_that_runs() {
        let Some(w) = world("step", &["horse"]) else { return };
        w.hold("horse");
        let again = w.cook(Some("horse"));
        eventually("the cook runs", || w.blob("horse") == "half");
        let (step, stopped) = (w.step_of_a_start(), w.step_of_a_start());
        step.says("horse name");
        stopped.says(WAITS);
        stopped.cancel();
        assert!(stopped.canceled_waiting());
        assert!(!step.thread.is_finished());
        w.release("horse");
        again.answer().unwrap();
        step.answer().unwrap();
    }

    // ---- the worker's decisions, without a cook

    fn round(stop: Stop, cooked: usize) -> Round {
        let m = ModCook { id: "horse".into(), name: "Horse".into(), reason: kiln_manage::cook::CookReason::NotCooked, ok: true, error: None };
        Round { run: kiln_manage::cook::CookRun { mods: vec![m; cooked], activation: None }, stop, joined: false }
    }

    fn with_open_task(sink: &Sink) -> Game {
        let mut g = Game::new("cook-decide", Arc::default());
        let task = open_task(sink, TASK_KIND, "Cook mods in the background").unwrap();
        g.open = Some(Open {
            cancel: task.cancel_flag(),
            task,
            cooked: Vec::new(),
            prepass_ran: false,
            joined: false,
            max_progress: 0.0,
            last_stage: String::new(),
            last_report: None,
        });
        g
    }

    #[test]
    fn a_joined_round_does_not_hide_a_later_background_cook() {
        let _serial = crate::folder::test_serial();
        let (sink, tasks) = listener();
        let mut g = with_open_task(&sink);
        let mut joined = round(Stop::Asked, 1);
        joined.joined = true;
        assert!(g.after(&sink, joined, false).is_some());
        assert!(g.open.is_none());
        assert_eq!(tasks.lock().unwrap().last().unwrap().result.as_ref().unwrap()["joined"], true);
        g = with_open_task(&sink);
        let mut next = round(Stop::Done, 1);
        next.run.mods[0].id = "second".into();
        g.after(&sink, next, false);
        let tasks = tasks.lock().unwrap();
        let result = tasks.last().unwrap().result.as_ref().unwrap();
        assert_eq!(result["joined"], false, "{result}");
        assert_eq!(result["mods"].as_array().unwrap().last().unwrap()["id"], "second");
    }

    /// Somebody who comes back again and again (a program that writes the profile, an update that takes long) does not
    /// make the worker start a cook every two seconds for ever.
    #[test]
    fn a_cook_that_is_interrupted_again_and_again_is_started_less_and_less() {
        let _serial = crate::folder::test_serial();
        let (sink, _) = listener();
        let mut g = Game::new("cook-decide", Arc::default());
        let (mut spent, mut rounds) = (Duration::ZERO, 0);
        while spent < Duration::from_secs(3600) {
            spent += g.after(&sink, round(Stop::Asked, 0), false).unwrap();
            rounds += 1;
        }
        assert!((12..=25).contains(&rounds), "{rounds} rounds in an hour");
        // a mod that was done starts it over: an add in between costs two seconds, as ever
        assert_eq!(g.after(&sink, round(Stop::Asked, 1), false), Some(AGAIN_ASKED));
    }

    /// A cook that ran and could not be recorded (a full disk, a folder that cannot be written) would run again at every
    /// wake, minutes of work each time.
    #[test]
    fn a_cook_that_ended_in_an_error_rests_and_an_error_before_any_cook_does_not() {
        let _serial = crate::folder::test_serial();
        let (sink, tasks) = listener();
        let disk_full = || round(Stop::Failed(Error::new(ErrorCode::Io, "No space left on device")), 0);
        let mut g = Game::new("cook-decide", Arc::default());
        assert_eq!((g.after(&sink, disk_full(), false), g.rest), (None, None));
        let mut g = with_open_task(&sink);
        assert_eq!(g.after(&sink, disk_full(), false), None);
        assert_eq!(tasks.lock().unwrap().last().unwrap().state, TaskState::Failed);
        let rest = g.rest.unwrap().saturating_duration_since(Instant::now());
        assert!(rest > FAILED_REST - Duration::from_secs(60), "{rest:?}");
        assert_eq!(g.round(&sink), None, "a wake meanwhile does nothing");
        assert_eq!((failed_rest(1), failed_rest(2), failed_rest(99)), (FAILED_REST, FAILED_REST * 2, FAILED_REST_MAX));
    }

    #[test]
    fn a_pause_closes_the_task_and_comes_back_and_a_cancel_does_not() {
        let _serial = crate::folder::test_serial();
        let (sink, tasks) = listener();
        let last = || tasks.lock().unwrap().last().map(|t| (t.state, t.message.clone().unwrap_or_default())).unwrap();
        let end = |stop, steam| with_open_task(&sink).after(&sink, round(stop, 0), steam);
        assert_eq!(end(Stop::Running, false), Some(AGAIN_RUNNING));
        assert_eq!(last(), (TaskState::Done, "Paused while the game runs".into()));
        assert_eq!(end(Stop::Starting, false), Some(AGAIN_STARTING));
        assert_eq!(last(), (TaskState::Done, "Paused while the game starts".into()));
        assert_eq!(end(Stop::Canceled, true), Some(AGAIN_RUNNING));
        assert_eq!(last(), (TaskState::Done, "Paused while Steam updates the game".into()));
        assert_eq!(end(Stop::Canceled, false), None);
        assert_eq!(last().0, TaskState::Canceled);
        assert_eq!(end(Stop::Done, false), None);
        assert_eq!(last().0, TaskState::Done);
    }

    #[test]
    fn a_paused_prepass_keeps_its_pause_message_and_does_not_claim_prepared() {
        let _serial = crate::folder::test_serial();
        let (sink, tasks) = listener();
        let last = || tasks.lock().unwrap().last().map(|t| (t.state, t.message.clone().unwrap_or_default())).unwrap();
        let end_prepass = |stop, steam| {
            let mut g = with_open_task(&sink);
            g.open.as_mut().unwrap().prepass_ran = true;
            g.after(&sink, round(stop, 0), steam)
        };
        assert_eq!(end_prepass(Stop::Running, false), Some(AGAIN_RUNNING));
        assert_eq!(last(), (TaskState::Done, "Paused while the game runs".into()));
        assert_eq!(end_prepass(Stop::Starting, false), Some(AGAIN_STARTING));
        assert_eq!(last(), (TaskState::Done, "Paused while the game starts".into()));
        assert_eq!(end_prepass(Stop::Canceled, true), Some(AGAIN_RUNNING));
        assert_eq!(last(), (TaskState::Done, "Paused while Steam updates the game".into()));
        assert_eq!(end_prepass(Stop::Done, false), None);
        assert_eq!(last(), (TaskState::Done, "Mods prepared for the next start".into()));
    }

    #[test]
    fn the_window_coming_to_the_front_wakes_at_most_every_three_minutes() {
        let start = Instant::now();
        let mut last = None;
        // somebody who switches windows every five seconds for an hour
        let wakes = (0..720).filter(|i| focus_due(&mut last, start + Duration::from_secs(5 * i))).count();
        assert_eq!(wakes, 20);
    }

    /// The data folder is held for a move: the background says nothing (each line of a tool would be a failed task).
    #[test]
    fn a_held_data_folder_opens_no_task_and_says_nothing() {
        let _serial = crate::folder::test_serial();
        let (sink, tasks) = listener();
        let folder = crate::folder::current();
        folder.set_hold(crate::folder::Hold::Moving);
        let opened = open_task(&sink, TASK_KIND, "Cook mods in the background").is_some();
        folder.set_hold(crate::folder::Hold::Free);
        assert!(!opened);
        assert!(tasks.lock().unwrap().is_empty());
    }
}
