//! The background cook (kiln_manage::cook_ahead; docs/kiln/launcher/app.md "Cooking mods"): a mod is cooked when it is
//! installed, not when the game starts. One worker thread for each game, woken by [`cook_ahead`]: by the watcher when
//! the game's profile, its Kiln or its exe changed, when the game ended and at the launcher's start, and by the window
//! coming to the front. It shows a task (kind `cook_ahead`) only while it has something to cook; the task's stage is
//! `<game>/<mod>`, its result `{gameId, mods, joined}`.

use super::app::{Sink, TaskProgress, close_task, open_task, to_value};
use kiln_manage::cook::ModCook;
use kiln_manage::cook_ahead::{Ahead, Stop, TASK_KIND};
use kiln_manage::cooktools::Locate;
use kiln_manage::game::{GameInstall, GameKind};
use kiln_manage::paths::DataDirs;
use kiln_manage::task::Progress;
use kiln_manage::{Error, ErrorCode};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Arc, LazyLock, Mutex, OnceLock};
use std::time::{Duration, Instant};

/// Wakes that follow each other are answered by one round (an add writes several files).
const GATHER: Duration = Duration::from_secs(2);
const GATHER_MAX: Duration = Duration::from_secs(10);
/// Somebody else needed the game, a mod's folder or the data folder.
const AGAIN_ASKED: Duration = Duration::from_secs(2);
/// The game was just started through Kiln (kiln_manage::cook::AFTER_START).
const AGAIN_STARTING: Duration = Duration::from_secs(30);
/// The game runs. Its end wakes the worker; this is for an end the watcher missed.
const AGAIN_RUNNING: Duration = Duration::from_secs(120);
/// How often the window coming to the front may wake: mods copied in from outside and game updates have no other sign.
const FOCUS_EVERY: Duration = Duration::from_secs(180);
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
        let state = Game { id: game_id.to_string(), ahead: ahead.clone(), open: None };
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
    {
        let mut last = FOCUSED.lock().unwrap_or_else(|e| e.into_inner());
        if last.is_some_and(|t| t.elapsed() < FOCUS_EVERY) {
            return;
        }
        *last = Some(Instant::now());
    }
    std::thread::spawn(move || wake_all(&sink));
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
    let all: Vec<Arc<Ahead>> = WORKERS.lock().unwrap_or_else(|e| e.into_inner()).values().map(|w| w.ahead.clone()).collect();
    for ahead in &all {
        ahead.cancel();
    }
    let until = Instant::now() + LEAVE_WAIT;
    for ahead in &all {
        ahead.stop(until.saturating_duration_since(Instant::now()));
    }
}

/// The task of the round under way, kept while it waits for somebody else.
struct Open {
    task: TaskProgress,
    cancel: Arc<AtomicBool>,
    cooked: Vec<ModCook>,
    joined: bool,
}

struct Game {
    id: String,
    ahead: Arc<Ahead>,
    open: Option<Open>,
}

impl Game {
    fn work(mut self, woken: Receiver<Sink>) {
        // the sink to report to, and how long until the next round without a wake
        let mut again: Option<(Sink, Duration)> = None;
        loop {
            let mut sink = match again.take() {
                Some((sink, wait)) => match woken.recv_timeout(wait) {
                    Ok(s) => s,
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
            again = self.round(&sink).map(|wait| (sink, wait));
        }
    }

    /// One round (kiln_manage::cook_ahead::Ahead::pass). -> how long until the next one without a wake.
    fn round(&mut self, sink: &Sink) -> Option<Duration> {
        if CLOSING.load(Ordering::SeqCst) {
            return None;
        }
        // a move of the data folder waits for this round to end; it asks the cook off first (commands/data_folder.rs)
        let _writing = crate::state::writing();
        if crate::folder::current().held_error().is_some() || crate::snapshot::startup::refusal().is_some() {
            return Some(AGAIN_STARTING);
        }
        let Some((dirs, install)) = look(&self.id) else {
            self.close(Ok(()));
            return None;
        };
        let locate = Locate::from_process(None, Some(dirs.root.join("cooktools")), PYTHON.get().cloned().flatten());
        let cancel = self.open.as_ref().map(|o| o.cancel.clone()).unwrap_or_default();
        let cancel = Mutex::new(cancel);
        let (open, game) = (&mut self.open, &self.id);
        let round = self.ahead.pass(&dirs, &install, &locate, &mut |i, n, job, line| {
            if open.is_none() {
                let Some(task) = open_task(sink, TASK_KIND, "Cook mods in the background") else { return };
                let flag = task.cancel_flag();
                *cancel.lock().unwrap_or_else(|e| e.into_inner()) = flag.clone();
                *open = Some(Open { task, cancel: flag, cooked: Vec::new(), joined: false });
            }
            let Some(o) = open.as_mut() else { return };
            o.task.stage(&format!("{game}/{}", job.id));
            let done = o.cooked.len() + i;
            let n = o.cooked.len() + n;
            let said = match line {
                None => format!("Cooking {} ({} of {n})", job.name, done + 1),
                Some(l) => format!("{}: {l}", job.name),
            };
            o.task.report(Some(done as f32 / n.max(1) as f32), &said);
        }, &|| CLOSING.load(Ordering::SeqCst) || cancel.lock().unwrap_or_else(|e| e.into_inner()).load(Ordering::Relaxed));

        if let Some(o) = self.open.as_mut() {
            o.cooked.extend(round.run.mods.iter().cloned());
            o.joined |= round.joined;
        }
        match round.stop {
            Stop::Done => {
                self.close(Ok(()));
                None
            }
            Stop::Asked => {
                if let Some(o) = self.open.as_mut() {
                    o.task.report(None, "Waiting for the launcher's other work");
                }
                Some(AGAIN_ASKED)
            }
            Stop::Running => {
                self.pause("Paused while the game runs");
                Some(AGAIN_RUNNING)
            }
            Stop::Starting => {
                self.pause("Paused while the game starts");
                Some(AGAIN_STARTING)
            }
            Stop::Canceled => {
                self.close(Err(Error::new(ErrorCode::Canceled, "Canceled")));
                None
            }
            Stop::NoTools(why) => {
                if !SAID_NO_TOOLS.swap(true, Ordering::SeqCst)
                    && let Some(mut task) = open_task(sink, TASK_KIND, "Cook mods in the background")
                {
                    task.report(Some(1.0), &why);
                    close_task(task, to_value(Said { game_id: &self.id, mods: &round.run.mods, joined: round.joined }));
                }
                self.close(Ok(()));
                None
            }
            Stop::Failed(e) => {
                super::app::launcher_log("cook", &format!("the background cook of {}: {}", install.path.display(), e.message));
                self.close(Err(e));
                None
            }
        }
    }

    fn pause(&mut self, why: &str) {
        if let Some(o) = self.open.as_mut() {
            o.task.report(None, why);
        }
        self.close(Ok(()));
    }

    /// Ends the open task, if any: done with what was cooked, or with `out`'s error.
    fn close(&mut self, out: Result<(), Error>) {
        let Some(mut o) = self.open.take() else { return };
        let failed: Vec<&str> = o.cooked.iter().filter(|m| !m.ok).take(5).map(|m| m.id.as_str()).collect();
        if out.is_ok() {
            let bad = o.cooked.iter().filter(|m| !m.ok).count();
            let said = if bad > 0 {
                format!("{} cooked, {bad} failed ({})", o.cooked.len() - bad, failed.join(", "))
            } else if o.cooked.is_empty() {
                // paused before the first mod was done, or it went away meanwhile: the reason said last stays
                return close_task(o.task, to_value(Said { game_id: &self.id, mods: &o.cooked, joined: o.joined }));
            } else {
                format!("{} cooked", o.cooked.len())
            };
            o.task.report(Some(1.0), &said);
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
}
