//! Background watchers: the game process and its state files (`kiln://game`) and followed log
//! files (`kiln://log`), and files the system handed the launcher (`kiln://mod-files`). `kiln://last-server` comes from the
//! modpack watcher (commands/modpack.rs). One thread, polling every second (no file system events, so there is nothing to
//! fall back from); cheap checks only (one look at the process list for every game, proc::Table; file mtimes; while a
//! game runs only its own pid), the full status is computed when something changed.

use crate::events::{self, GameEvent, GameEventKind, LogEvent};
use kiln_manage::Error;
use kiln_manage::paths::game as gp;
use std::collections::{HashMap, VecDeque};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{LazyLock, Mutex};
use std::time::{Duration, Instant, SystemTime};
use tauri::{AppHandle, Emitter};

#[derive(Default, Clone, PartialEq)]
struct Seen {
    pid: Option<u32>,
    boot: Option<SystemTime>,
    mods: Option<SystemTime>,
    native: Option<SystemTime>,
    /// progress.json (what the start is doing): a change while the game runs is looked at, so a start that reached
    /// `ready` is kept in the start times even when no window asks (commands::launch::progress_round).
    progress: Option<SystemTime>,
    /// (0.2.0-dev.32.9) The game's exe: a game update replaces it, and the status (Kiln's check of the build) is sent,
    /// also to a window that is hidden or in the tray and polls nothing (its notification: crate::notify), once the exe
    /// has settled ([`EXE_SETTLE`]) and Steam no longer changes the game's files.
    exe: Option<SystemTime>,
    /// The game's profile file and Kiln's install record: a change, whoever wrote it, wakes the background cook
    /// (commands::cook_ahead: a mod is cooked when it is installed).
    profile: Option<SystemTime>,
    receipt: Option<SystemTime>,
}

impl Seen {
    fn of(g: &kiln_manage::game::GameInstall, pid: Option<u32>) -> Seen {
        Seen {
            pid,
            boot: mtime(&g.path.join(gp::BOOT_JSON)),
            mods: mtime(&g.path.join(gp::MODS_JSON)),
            native: mtime(&g.path.join(gp::NATIVE_JSON)),
            progress: mtime(&g.path.join(kiln_manage::start_progress::PROGRESS_JSON)),
            exe: mtime(&g.path.join(&g.exe)),
            profile: mtime(&g.path.join(gp::PROFILE)),
            receipt: mtime(&g.path.join(gp::RECEIPT)),
        }
    }
}

/// Whether what the watcher sees now wakes the game's background cook (commands::cook_ahead): the first look (the
/// launcher's start, or a game new to it), and a change of the game's profile file or of Kiln's install record. What the
/// cook itself writes (cooked files, receipts, its record) and what the running game writes is none of it: a cook never
/// wakes itself. The end of a game and a settled game update wake it where the loop sees them.
fn wakes_cook(before: Option<&Seen>, now: &Seen) -> bool {
    before.is_none_or(|b| b.profile != now.profile || b.receipt != now.receipt)
}

/// (review, 0.2.0-dev.32.9) How long the game's exe stays as it is before its build is looked at: a Steam update or a
/// copy writes it for a while, and a half-written exe is no build (its hash would be an "unverified version").
const EXE_SETTLE: Duration = Duration::from_secs(10);

/// Steam changes the game's files now (an update, a verify: its app manifest's StateFlags).
pub(crate) fn steam_updating(g: &kiln_manage::game::GameInstall) -> bool {
    g.library.as_deref().and_then(|l| kiln_manage::steam::app_manifest(l, g.app_id).ok().flatten()).is_some_and(|m| m.updating)
}

fn mtime(p: &Path) -> Option<SystemTime> {
    std::fs::metadata(p).and_then(|m| m.modified()).ok()
}

/// Emits `kiln://game {kind: status}` with a fresh status (after install, activation, launch).
pub fn emit_status(app: &AppHandle, game_id: &str) {
    emit_game(app, game_id, GameEventKind::Status, None);
}

/// [`emit_status`] to a [`crate::commands::app::Sink`] (a command an MCP tool runs too).
pub fn emit_status_to(sink: &crate::commands::app::Sink, game_id: &str) {
    match sink.app() {
        Some(app) => emit_status(app, game_id),
        None => sink.emit(events::GAME, game_event(game_id, GameEventKind::Status, None)),
    }
}

fn game_event(game_id: &str, kind: GameEventKind, pid: Option<u32>) -> GameEvent {
    let status = crate::state::game(game_id).and_then(|g| crate::state::game_status(&g)).ok();
    let pid = pid.or_else(|| status.as_ref().and_then(|s| s.pid));
    GameEvent { game_id: game_id.to_string(), kind, pid, status }
}

fn emit_game(app: &AppHandle, game_id: &str, kind: GameEventKind, pid: Option<u32>) {
    let _ = app.emit(events::GAME, game_event(game_id, kind, pid));
}

/// Copy mode: the game wrote mod configs into `<game>/kiln/profiles/<pid>/config/`; bring them back to the launcher's
/// profile after it exits (the profile that ran: boot.json's, and the active profile.json's). No-op otherwise.
/// File by file (kiln_manage::profile::copy_back): what the game changed comes back, a launcher edit the game did not
/// touch stays; a file both changed keeps the newer, the other is saved beside it, and the launcher's log says so.
fn copy_back(g: &kiln_manage::game::GameInstall) {
    let Ok(d) = crate::state::dirs() else { return };
    let mut ids: Vec<String> = Vec::new();
    if let Ok(Some(b)) = kiln_manage::state::read_boot(&g.path)
        && let Some(id) = b.profile.id
    {
        ids.push(id);
    }
    if let Ok(Some(p)) = kiln_manage::profile::read_game_profile(&g.path) {
        ids.push(p.id);
    }
    ids.sort();
    ids.dedup();
    for id in ids {
        match kiln_manage::profile::copy_back(&d, &id, g) {
            Ok(synced) => {
                for line in synced.conflicts {
                    let line = format!("after the game at {} closed: {line}", g.path.display());
                    crate::commands::app::launcher_log("profile", &line);
                }
            }
            Err(e) => eprintln!("copy_back {id}: {e}"),
        }
    }
}

/// Set when this launcher is on its way out (closing, or restarting into an update). The watcher stops: a process
/// that hangs in its exit handlers must not go on rewriting profile.json next to the launcher that replaced it.
static LEAVING: AtomicBool = AtomicBool::new(false);

pub fn leaving() {
    LEAVING.store(true, Ordering::SeqCst);
}

/// How often `follow_profile` may answer a change of the game's profile.json itself (not of the profile) with a write
/// of its own: REWRITES times in REWRITE_WINDOW. Two Kiln programs that render a profile differently (an older
/// launcher that is still open, a kilnctl of another version) would otherwise answer each other's write for ever,
/// about twice a second, copying the profile's mods every time.
const REWRITES: usize = 3;
const REWRITE_WINDOW: Duration = Duration::from_secs(60);

#[derive(Default)]
struct Rewrites {
    at: VecDeque<Instant>,
    /// the pause was logged (once per pause)
    said: bool,
}

impl Rewrites {
    /// May the watcher write now? Forgets the writes older than the window.
    fn room(&mut self, now: Instant) -> bool {
        while self.at.front().is_some_and(|t| now.duration_since(*t) >= REWRITE_WINDOW) {
            self.at.pop_front();
        }
        self.at.len() < REWRITES
    }

    fn wrote(&mut self, now: Instant) {
        self.at.push_back(now);
        self.said = false;
    }
}

#[derive(Default)]
struct Followed {
    seen: Option<ProfileSeen>,
    rewrites: Rewrites,
}

/// The active profile as the watcher last saw it: profile.json's mtime, the profile it names and its meta.json's mtime.
#[derive(Clone, PartialEq)]
struct ProfileSeen {
    file: Option<SystemTime>,
    id: Option<String>,
    meta: Option<SystemTime>,
}

fn profile_seen(d: &kiln_manage::paths::DataDirs, g: &kiln_manage::game::GameInstall, before: Option<&ProfileSeen>) -> ProfileSeen {
    let file = mtime(&g.path.join(gp::PROFILE));
    // profile.json is read again only when it changed
    let id = match before {
        Some(b) if b.file == file => b.id.clone(),
        _ => kiln_manage::profile::read_game_profile(&g.path).ok().flatten().map(|f| f.id),
    };
    let meta = id.as_deref().and_then(|id| mtime(&d.profile(id).join("meta.json")));
    ProfileSeen { file, id, meta }
}

/// The active profile changed outside this launcher's profile pages (kilnctl, another window) while the game is not
/// running: write the game's profile.json again, so Steam's own Play button starts it as it is now. Once per change
/// (and once at startup). When something else keeps writing profile.json differently, the watcher stops answering
/// after REWRITES writes and looks again when the minute is over.
fn follow_profile(app: &AppHandle, g: &kiln_manage::game::GameInstall, followed: &mut HashMap<String, Followed>) {
    let Ok(d) = crate::state::dirs() else { return };
    let f = followed.entry(g.id.clone()).or_default();
    if let Some(a) = follow_profile_in(&d, g, f) {
        crate::commands::profile::queue_notices(app, &a);
        emit_game(app, &g.id, GameEventKind::Status, None);
    }
}

/// The file/rewrite decision without window events, also exercised against isolated game folders in tests.
fn follow_profile_in(d: &kiln_manage::paths::DataDirs, g: &kiln_manage::game::GameInstall, f: &mut Followed) -> Option<kiln_manage::profile::Activation> {
    let now = profile_seen(d, g, f.seen.as_ref());
    if f.seen.as_ref() == Some(&now) {
        return None;
    }
    // profile.json is not as this watcher left it: somebody else wrote it
    let foreign = f.seen.as_ref().is_some_and(|s| s.file != now.file);
    if foreign && !f.rewrites.room(Instant::now()) {
        if !f.rewrites.said {
            f.rewrites.said = true;
            crate::commands::app::launcher_log("profile", &format!(
                "{}: this launcher wrote it {REWRITES} times within a minute and found it changed again each time. Another Kiln program writes it too (an older launcher that is still open?). Left as it is for now; looked at again within a minute.",
                g.path.join(gp::PROFILE).display()));
        }
        return None;
    }
    let applied = match now.id {
        Some(_) => match crate::commands::profile::reapply_if_free(d, g) {
            Some(r) => r,
            // an add (or a roll back) holds the data folder and writes profile.json itself: seen stays as it was, so
            // the next round looks again once it is done
            None => return None,
        },
        None => None,
    };
    if foreign && applied.as_ref().is_some_and(|(_, written)| *written) {
        f.rewrites.wrote(Instant::now());
    }
    // A completed command's profile.json is already current and its caller has its report. A notes-only save also
    // reconciles and queues its report without changing profile.json. Only startup reports a current file here;
    // subsequent checks must actually rewrite it to announce another activation.
    let applied = applied.filter(|(_, written)| *written || f.seen.is_none()).map(|(a, _)| a);
    // what it looks like after the write, so the write itself is not a change
    f.seen = Some(profile_seen(d, g, None));
    applied
}

// ---------------------------------------------------------------- log follows

struct Follow {
    target: crate::commands::logs::LogTarget,
    file: String,
    follower: kiln_manage::logs::Follower,
}

static FOLLOWS: LazyLock<Mutex<HashMap<String, Follow>>> = LazyLock::new(|| Mutex::new(HashMap::new()));
static FOLLOW_SEQ: AtomicU64 = AtomicU64::new(0);

/// Starts following `path` from its end; lines arrive as `kiln://log` with the returned subscription id.
pub fn follow(target: crate::commands::logs::LogTarget, file: String, path: PathBuf) -> Result<String, Error> {
    let follower = kiln_manage::logs::Follower::open(&path)?;
    let id = format!("log-{}", FOLLOW_SEQ.fetch_add(1, Ordering::Relaxed) + 1);
    FOLLOWS.lock().unwrap().insert(id.clone(), Follow { target, file, follower });
    Ok(id)
}

pub fn unfollow(id: &str) -> bool {
    FOLLOWS.lock().unwrap().remove(id).is_some()
}

/// The page's web process ended (crate::webproc): its follows go, a crashed page never unfollows. How many there were.
pub fn unfollow_all() -> usize {
    let mut map = FOLLOWS.lock().unwrap_or_else(|e| e.into_inner());
    let n = map.len();
    map.clear();
    n
}

fn poll_follows(app: &AppHandle) {
    let mut map = FOLLOWS.lock().unwrap();
    for (id, f) in map.iter_mut() {
        if let Ok(lines) = f.follower.poll()
            && !lines.is_empty()
        {
            let _ = app.emit(
                events::LOG,
                LogEvent { subscription: id.clone(), target: f.target.clone(), file: f.file.clone(), lines, next: f.follower.offset() },
            );
        }
    }
}

// ---------------------------------------------------------------- the loop

/// The game's pid for the watcher. While it runs (`last`), only that pid is checked; else the round's one look at the
/// process table (`look`), which every game shares.
pub(crate) fn game_pid(look: &mut kiln_manage::proc::Table, g: &kiln_manage::game::GameInstall, last: Option<u32>) -> Option<u32> {
    last.and_then(|p| kiln_manage::proc::still_running(p, &g.path, &g.exe))
        .or_else(|| look.find(&g.path, &g.exe))
        .map(|p| p.pid)
}

/// Starts the watcher thread (once, from setup).
pub fn start(app: AppHandle) {
    std::thread::Builder::new()
        .name("kiln-watch".into())
        .spawn(move || {
            let mut seen: HashMap<String, Seen> = HashMap::new();
            let mut profiles: HashMap<String, Followed> = HashMap::new();
            let mut games: Vec<kiln_manage::game::GameInstall> = Vec::new();
            let mut games_at = Instant::now() - Duration::from_secs(60);
            let mut processes = kiln_manage::proc::Table::default();
            // a changed exe per game, since when (its status goes out once it settled: EXE_SETTLE)
            let mut exe_changed: HashMap<String, Instant> = HashMap::new();
            loop {
                if LEAVING.load(Ordering::SeqCst) {
                    return;
                }
                // a round reads and writes the data folder (copy back, re-applied profiles, activation records): counted
                // as a writer, and skipped while a move holds the folder
                let writing = crate::state::writing();
                if crate::folder::current().held_error().is_some() {
                    drop(writing);
                    std::thread::sleep(Duration::from_millis(1000));
                    continue;
                }
                poll_follows(&app);
                if crate::commands::mod_files::pending() {
                    let _ = app.emit(events::MOD_FILES, serde_json::json!({}));
                }
                if games_at.elapsed() > Duration::from_secs(10) {
                    games = crate::state::dirs()
                        .and_then(|d| kiln_manage::game::known(&d))
                        .unwrap_or_default()
                        .into_iter()
                        .filter(|g| g.kind == kiln_manage::game::GameKind::Client)
                        .collect();
                    games_at = Instant::now();
                }
                // An unreadable snapshot cannot establish a stop. In particular, don't
                // copy back saves or reapply a profile until a later look succeeds.
                if !games.is_empty() && processes.look(crate::commands::launch::start_asked()).is_err() {
                    drop(writing);
                    std::thread::sleep(Duration::from_millis(1000));
                    continue;
                }
                for g in &games {
                    let now = Seen::of(g, game_pid(&mut processes, g, seen.get(&g.id).and_then(|s| s.pid)));
                    crate::commands::launch::observe_stop(g, now.pid);
                    // Rich Presence follows the game from here (its own thread does the rest: never in this loop)
                    crate::community::presence::seen(&g.id, now.pid, now.boot);
                    if now.pid.is_none() {
                        follow_profile(&app, g, &mut profiles);
                    }
                    // a start this launcher tracks keeps to its deadlines whatever a window does
                    crate::commands::launch::prune(&g.id, now.pid.is_some());
                    let cook = |g: &str| crate::commands::cook_ahead::cook_ahead(&crate::commands::app::Sink::from(&app), g);
                    let before = seen.insert(g.id.clone(), now.clone());
                    if wakes_cook(before.as_ref(), &now) {
                        cook(&g.id);
                    }
                    let Some(before) = before else { continue };
                    // the exe changed: its build is looked at once it has settled and Steam is done (a verify that
                    // rewrites the same exe gives the same hash: the same build, nothing new to say)
                    if before.exe != now.exe && now.exe.is_some() {
                        exe_changed.insert(g.id.clone(), Instant::now());
                    }
                    if exe_changed.get(&g.id).is_some_and(|t| t.elapsed() >= EXE_SETTLE) && !steam_updating(g) {
                        exe_changed.remove(&g.id);
                        emit_game(&app, &g.id, GameEventKind::Status, now.pid);
                        cook(&g.id); // a game update makes its mods' cooked files old
                    }
                    if before == now {
                        continue;
                    }
                    match (before.pid, now.pid) {
                        (None, Some(p)) => {
                            crate::usage_counts::seen(&g.id, p);
                            if !crate::commands::launch::is_vanilla_start(&g.id) {
                                let boot_current = kiln_manage::state::read_boot(&g.path).ok().flatten()
                                    .is_some_and(|b| kiln_manage::launch::boot_is_current(g, &b));
                                let progress_current = kiln_manage::start_progress::read_progress(g).is_some();
                                if let Some(ps) = kiln_manage::launch::client_prefer_system32(g, boot_current, progress_current) {
                                    crate::commands::app::launcher_log("windows", &format!(
                                        "{} (pid {}) started with Windows PreferSystem32Images (steam.exe={:?}, launcher={:?}); Windows will skip Kiln's dinput8.dll",
                                        g.exe, ps.pid, ps.steam_prefers_system32, ps.launcher_prefers_system32));
                                }
                            }
                            emit_game(&app, &g.id, GameEventKind::Started, Some(p));
                        }
                        (Some(last), None) => {
                            copy_back(g);
                            // the game is over: what its mods name of Kiln's, in its own thread
                            crate::usage_counts::ended(g, last);
                            emit_game(&app, &g.id, GameEventKind::Stopped, None);
                            // mod updates that waited for the game to close
                            if let Some(u) = crate::program::get().mod_updates {
                                u.after_close(app.clone());
                            }
                            // what waited for this game to end: its own mods, and a mod folder another game shares
                            crate::commands::cook_ahead::forget_all();
                            for other in &games {
                                cook(&other.id);
                            }
                        }
                        // ended and started again between two looks
                        (Some(last), Some(p)) if last != p => crate::usage_counts::replaced(&g.id),
                        _ => {}
                    }
                    if before.boot != now.boot && now.boot.is_some() {
                        emit_game(&app, &g.id, GameEventKind::Boot, now.pid);
                    }
                    if before.mods != now.mods && now.mods.is_some() {
                        emit_game(&app, &g.id, GameEventKind::Mods, now.pid);
                    }
                    if before.native != now.native && now.native.is_some() {
                        emit_game(&app, &g.id, GameEventKind::Native, now.pid);
                    }
                    let progressed = (before.progress != now.progress && now.pid.is_some()) || (before.pid.is_some() && now.pid.is_none());
                    if progressed && let Ok(d) = crate::state::dirs() {
                        let _ = crate::commands::launch::progress_round(&d, g);
                    }
                    // fresh runtime progress always reaches the window (it may have stopped following: No Kiln)
                    // (no status with it: at most one a second, and the window only looks at the start again)
                    if before.progress != now.progress && now.pid.is_some() {
                        let _ = app.emit(events::GAME, GameEvent { game_id: g.id.clone(), kind: GameEventKind::Progress, pid: now.pid, status: None });
                    }
                }
                drop(writing);
                std::thread::sleep(Duration::from_millis(1000));
            }
        })
        .expect("watcher thread");
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The background cook is woken by a profile or a Kiln that was written, whoever did it, and never by what it writes
    /// itself or by the running game: else it would run for ever.
    #[test]
    fn a_cook_never_wakes_itself() {
        use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
        let tmp = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "watch-cook").unwrap();
        let g = GameInstall { id: "watch-cook".into(), kind: GameKind::Client, path: tmp.path().to_path_buf(), exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None,
            steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
        let put = |rel: &str, n: u64| {
            let p = g.path.join(rel);
            std::fs::create_dir_all(p.parent().unwrap()).unwrap();
            std::fs::write(&p, b"{}").unwrap();
            // a time of its own for each write, whatever the file system's clock resolves
            std::fs::File::options().write(true).open(&p).unwrap().set_modified(SystemTime::UNIX_EPOCH + Duration::from_secs(n)).unwrap();
        };
        put(gp::PROFILE, 1);
        put(gp::RECEIPT, 1);
        let start = Seen::of(&g, None);
        assert!(wakes_cook(None, &start), "the launcher's start");
        assert!(!wakes_cook(Some(&start), &Seen::of(&g, None)));
        for (n, rel) in ["kiln/state/cooked.json", "kiln/state/cook-receipts/horse.json", "kiln/state/cook.lock", "kiln/profiles/p/kiln/horse/assets/cooked/horse.blob",
            gp::BOOT_JSON, gp::MODS_JSON, gp::NATIVE_JSON, kiln_manage::start_progress::PROGRESS_JSON].iter().enumerate() {
            put(rel, 100 + n as u64);
            assert!(!wakes_cook(Some(&start), &Seen::of(&g, Some(7))), "{rel}");
        }
        put(gp::PROFILE, 2);
        let added = Seen::of(&g, None);
        assert!(wakes_cook(Some(&start), &added), "a mod was added");
        put(gp::RECEIPT, 2);
        assert!(wakes_cook(Some(&added), &Seen::of(&g, None)), "Kiln was installed or updated");
    }

    /// A real placed SET copy whose code the player changed. Reconciliation reports it without rewriting profile.json.
    #[cfg(unix)]
    fn retained_game() -> (kiln_manage::library::TempDir, kiln_manage::paths::DataDirs, kiln_manage::game::GameInstall, String) {
        use kiln_manage::{game::{GameInstall, GameKind, PathMode, Platform}, library, paths::DataDirs, profile, task::NoProgress};
        let tmp = library::TempDir::new(&std::env::temp_dir(), "watch-retained").unwrap();
        let root = tmp.path();
        let d = DataDirs::at(root.join("data"));
        let src = root.join("test-tweaks");
        std::fs::create_dir_all(&src).unwrap();
        std::fs::write(src.join("init.lua"), b"print('fixture')").unwrap();
        let imported = library::import(&d, &[src], &mut NoProgress).unwrap();
        let r = &imported.imported[0];
        let mut p = profile::create(&d, "Watcher test", None).unwrap();
        p.mods.set.push(profile::ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true });
        let p = profile::save(&d, &p).unwrap();
        let path = root.join("game");
        std::fs::create_dir_all(path.join("kiln")).unwrap();
        std::fs::write(path.join("enshrouded.exe"), b"fixture").unwrap();
        let prefix = root.join("pfx");
        std::fs::create_dir_all(prefix.join("dosdevices")).unwrap();
        std::os::unix::fs::symlink("/", prefix.join("dosdevices/z:")).unwrap();
        let g = GameInstall { id: "watch-test".into(), kind: GameKind::Client, path, exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: Some(prefix),
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Z, source: "manual".into() };
        profile::activate(&d, &p.id, &g).unwrap();
        std::fs::write(g.path.join("shrouded_engine_tweaks/mods").join(&r.id).join("init.lua"), b"print('player edit')").unwrap();
        (tmp, d, g, p.id)
    }

    #[test]
    #[cfg(unix)]
    fn reconciliation_reports_do_not_spend_the_watchers_rewrite_budget() {
        use kiln_manage::profile;
        let (_tmp, d, g, id) = retained_game();
        let mut f = Followed::default();
        let start = follow_profile_in(&d, &g, &mut f).unwrap();
        assert_eq!(start.retained.len(), 1, "startup still reports changed copies");
        for _ in 0..4 {
            // A completed launcher command writes and returns its own notice to its caller.
            let a = profile::activate(&d, &id, &g).unwrap();
            assert_eq!(a.retained.len(), 1);
            // Model the previous poll's older mtime without depending on filesystem clock resolution.
            f.seen.as_mut().unwrap().file = Some(SystemTime::UNIX_EPOCH);
            let _ = follow_profile_in(&d, &g, &mut f);
            assert!(f.rewrites.at.is_empty(), "a retained-copy report did not rewrite profile.json");
            assert_eq!(profile::read_game_profile(&g.path).unwrap().unwrap().generation, a.generation);
        }
        // A genuinely out-of-date game profile does require a rewrite and uses one slot.
        let file = g.path.join(gp::PROFILE);
        let mut json: serde_json::Value = serde_json::from_slice(&std::fs::read(&file).unwrap()).unwrap();
        json["dropins"] = serde_json::json!(true);
        std::fs::write(&file, serde_json::to_vec(&json).unwrap()).unwrap();
        f.seen.as_mut().unwrap().file = Some(SystemTime::UNIX_EPOCH);
        assert!(follow_profile_in(&d, &g, &mut f).is_some());
        assert_eq!(f.rewrites.at.len(), 1);
    }

    #[test]
    #[cfg(unix)]
    fn the_watcher_does_not_repeat_a_completed_commands_retained_copy_notice() {
        let (_tmp, d, g, id) = retained_game();
        let mut f = Followed::default();
        assert!(follow_profile_in(&d, &g, &mut f).is_some(), "startup reports once");
        assert!(follow_profile_in(&d, &g, &mut f).is_none(), "an unchanged poll says nothing");
        let direct = kiln_manage::profile::activate(&d, &id, &g).unwrap();
        assert_eq!(direct.retained.len(), 1, "the command already returns the notice");
        f.seen.as_mut().unwrap().file = Some(SystemTime::UNIX_EPOCH);
        assert!(follow_profile_in(&d, &g, &mut f).is_none(), "checking a current profile must not duplicate the command result");
    }

    #[test]
    #[cfg(unix)]
    fn metadata_only_saves_do_not_repeat_the_commands_reconciliation_report() {
        use kiln_manage::{manifest::ModKind, profile};
        let (_tmp, d, g, id) = retained_game();
        let mut f = Followed::default();
        assert!(follow_profile_in(&d, &g, &mut f).is_some());
        let mut p = profile::get(&d, &id).unwrap();
        p.notes = "only the notes changed".into();
        let mut p = profile::save(&d, &p).unwrap();
        let (report, written) = crate::commands::profile::reapply_checked(&d, &g).unwrap();
        assert!(!written);
        assert_eq!(report.retained.len(), 1, "profile_save queues this report already");
        f.seen.as_mut().unwrap().meta = Some(SystemTime::UNIX_EPOCH);
        assert!(follow_profile_in(&d, &g, &mut f).is_none(), "a notes-only save must not double its notice");
        // A metadata edit outside the launcher that really changes the rendered file still applies and reports.
        p.dropins.push(ModKind::Emf);
        profile::save(&d, &p).unwrap();
        f.seen.as_mut().unwrap().meta = Some(SystemTime::UNIX_EPOCH);
        assert!(follow_profile_in(&d, &g, &mut f).is_some());
    }

    /// What the window polls about a game folder that did not change writes nothing, in the game folder or the data
    /// folder: a write wakes the antivirus, which a player's slow drive felt while the launcher only sat there
    /// (2026-11-20). The watcher's unchanged round, the install status, the engine, found-mod and ShroudLink checks.
    #[test]
    #[cfg(unix)]
    fn idle_polls_write_nothing() {
        use kiln_manage::{compat, engine_mods, found, game, install, profile};
        fn tree(root: &Path, out: &mut Vec<(PathBuf, Option<SystemTime>, u64)>) {
            for e in std::fs::read_dir(root).into_iter().flatten().flatten() {
                let Ok(m) = e.metadata() else { continue };
                if m.is_dir() {
                    tree(&e.path(), out);
                }
                out.push((e.path(), m.modified().ok(), if m.is_dir() { 0 } else { m.len() }));
            }
        }
        let (tmp, d, g, id) = retained_game();
        let mut f = Followed::default();
        let _ = follow_profile_in(&d, &g, &mut f);
        let p = profile::get(&d, &id).unwrap();
        let poll = || {
            let st = install::status(&d, &g).unwrap();
            let _ = game::newer_mods(&d, &st, Some(&id));
            let _ = profile::game_profile_owner(&d, &g);
            let _ = engine_mods::status(&g.path);
            let _ = found::scan_ids(&d, &g, &id);
            let _ = compat::shroudlink_notice(&d, &p, &g);
            let _ = game::graphics_now(&g, None);
        };
        poll(); // a first look may fill caches
        let mut before = Vec::new();
        tree(tmp.path(), &mut before);
        std::thread::sleep(Duration::from_millis(20));
        for _ in 0..3 {
            poll();
            assert!(follow_profile_in(&d, &g, &mut f).is_none());
        }
        let mut after = Vec::new();
        tree(tmp.path(), &mut after);
        before.sort();
        after.sort();
        let changed: Vec<_> = after.iter().filter(|a| !before.contains(a)).map(|a| a.0.display().to_string()).collect();
        assert!(changed.is_empty() && before.len() == after.len(), "idle polls wrote: {changed:?}");
    }

    /// While an add holds the data folder (quick.lock), the watcher writes nothing: the add writes native.json and
    /// profile.json itself, and two writers side by side undid the add (a player's report 2026-11-20). The change is
    /// applied at the next round once the add is done.
    #[test]
    #[cfg(unix)]
    fn the_watcher_waits_while_an_add_holds_the_data_folder() {
        use kiln_manage::{manifest::ModKind, profile};
        let (_tmp, d, g, id) = retained_game();
        let mut f = Followed::default();
        assert!(follow_profile_in(&d, &g, &mut f).is_some(), "startup");
        let mut p = profile::get(&d, &id).unwrap();
        p.dropins.push(ModKind::Emf);
        profile::save(&d, &p).unwrap();
        let file = g.path.join(gp::PROFILE);
        let before = std::fs::read(&file).unwrap();
        let held = kiln_manage::quick::hold(&d).unwrap();
        f.seen.as_mut().unwrap().meta = Some(SystemTime::UNIX_EPOCH);
        assert!(follow_profile_in(&d, &g, &mut f).is_none(), "nothing applied while the add runs");
        assert_eq!(std::fs::read(&file).unwrap(), before, "profile.json is not written beside the add");
        drop(held);
        assert!(follow_profile_in(&d, &g, &mut f).is_some(), "applied at the next round");
        assert_ne!(std::fs::read(&file).unwrap(), before);
    }

    #[test]
    fn the_watcher_writes_a_profile_three_times_a_minute_at_most() {
        let t0 = Instant::now();
        let mut r = Rewrites::default();
        for i in 0..REWRITES as u64 {
            assert!(r.room(t0 + Duration::from_secs(i)));
            r.wrote(t0 + Duration::from_secs(i));
        }
        // a fourth change inside the minute waits
        assert!(!r.room(t0 + Duration::from_secs(5)));
        r.said = true;
        assert!(!r.room(t0 + Duration::from_secs(59)));
        // the oldest write leaves the window: one more
        assert!(r.room(t0 + Duration::from_secs(60)));
        r.wrote(t0 + Duration::from_secs(60));
        assert!(!r.said, "the next pause is logged again");
        assert!(!r.room(t0 + Duration::from_secs(60)));
        assert!(r.room(t0 + Duration::from_secs(61)));
        // quiet for a while: all of it again
        assert!(r.room(t0 + Duration::from_secs(600)));
        assert!(r.at.is_empty());
    }
}
