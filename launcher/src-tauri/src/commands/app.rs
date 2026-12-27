//! Tauri commands: app. Names and arguments: docs/kiln/launcher/contracts.md section 9.
//! Also the launcher's task runner ([`spawn_task`]): every `TaskId` command (install, import, server start, modpack
//! install...) runs its work on a blocking thread and reports through `kiln://task`.

use crate::events;
use kiln_manage::task::Progress;
use kiln_manage::{Error, ErrorCode};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::ffi::OsString;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, LazyLock, Mutex};
use std::time::{Duration, Instant};
use tauri::{AppHandle, Emitter};

/// `app_info` (launcher-only type).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppInfo {
    pub nexus_enabled: bool,
    pub version: String,
    /// Kiln (the runtime this launcher was built with).
    pub kiln: String,
    pub platform: String,
    pub arch: String,
    pub data_dir: String,
    pub commit: Option<String>,
    /// Always false here; the browser mock says true.
    pub mock: bool,
    /// `KILN_LAUNCHER_NO_WEBGL=1` was set for this start, or the launcher draws without the GPU (crate::render): the
    /// page draws the plain Play button, never the WebGL fire (the fallback a machine without WebGL gets).
    #[serde(default)]
    pub no_webgl: bool,
    /// Steam Deck / SteamOS / gamescope detection and the `--deck` / `--desktop` flag: which UI to start in
    /// (crate::deck::detect; docs/kiln/launcher/deck.md).
    #[serde(default)]
    pub deck: crate::deck::DeckInfo,
    /// "direct" (frostdev.io, GitHub: updates itself) or "nexus" (Nexus Mods: no self-update, the UI links to the Kiln
    /// page instead): the build's `self-update` feature (crate::distribution).
    #[serde(default)]
    pub distribution: crate::distribution::Distribution,
    /// Linux only: how this start draws the window (the GPU or software mode, and why) and whether the marker asks the
    /// next start for software mode (crate::render). Absent elsewhere.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub render: Option<crate::render::RenderInfo>,
    /// Linux AppImage only: the app menu entry Kiln writes so taskbars show its icon (crate::desktop). Absent elsewhere.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub desktop: Option<crate::desktop::DesktopInfo>,
    /// (dev.29.18) Linux only: WebKit's sandbox in this start (the player's choice, what WebKit does, the probe of bwrap)
    /// and whether the marker turns it off at the next start (crate::sandbox). Absent elsewhere.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sandbox: Option<crate::sandbox::SandboxInfo>,
    /// (dev.29) The previews on for this start (settings.json `preview` and `KILN_LAUNCHER_PREVIEW`;
    /// commands/vendor.rs `previews`): none is used since 0.2.0-dev.29.18 (`"upscalers"` ended with phase B). Left out while none is on.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub preview: Vec<String>,
    /// (dev.29.18) A Windows install's own files that are gone from the launcher's folder at this start: its exe, its
    /// `uninstall.exe` (an antivirus took them; crate::own_files). Left out while none is.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub own_files_missing: Vec<String>,
}

/// `<data>/settings.json`
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LauncherSettings {
    #[serde(default)]
    pub steam_roots: Vec<String>,
    #[serde(default)]
    pub default_game_id: Option<String>,
    #[serde(default)]
    pub allow_http_modpacks: bool,
    #[serde(default = "ten")]
    pub saves_keep: u32,
    /// (0.2.0-dev.33.2) "Back up saves before Play when mods change" (Settings > Game & Kiln > Games): the copy of the
    /// saves a start of this launcher makes first when the mod set changed, or when the game starts without Kiln's mods
    /// (docs/kiln/launcher/contracts.md, launch step 3). On by default; off: every start of the launcher's Play asks for
    /// no copy (`skipBackup`, set by the page: shell/sfiWarnings.ts). Manual backups, restores and a modpack's own copy
    /// stay as they are.
    #[serde(default = "yes")]
    pub back_up_saves: bool,
    /// (1.0) "Warn before Play when memory is short" (Settings > Game & Kiln > Games): shows a note beside Play when
    /// free RAM, Windows commit limit, or free graphics memory is at least 1 GB short of the last session's peak plus
    /// the profile's mods. Off: stays quiet ("Don't show again"); the profile breakdown still shows.
    #[serde(default = "yes")]
    pub memory_notice: bool,
    /// Check for launcher updates at the start and every 6 hours (Settings, Updates). Replaces the unused
    /// `checkUpdates`, which old files may still carry (ignored).
    #[serde(default = "yes")]
    pub update_check: bool,
    /// The update channel, "stable", "dev" (the release line: "Release" in the UI) or "beta" (dev.29: test builds);
    /// absent: the channel of the running build (a dev build follows dev, a test build beta). A launcher before
    /// dev.29 reads "beta" as absent.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub update_channel: Option<String>,
    /// The first launcher with a stable release looked at the stored channel (channel_move.rs): a "dev" stored before 1.0
    /// was its "Release". Left out while not.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub release_channel_moved: bool,
    /// The fire on Play (WebGL). Off: the plain Play button (Settings, Appearance).
    #[serde(default = "yes")]
    pub animated_fire: bool,
    /// (0.2.0-dev.33.12) The look the player picked (Settings > General > Look; the Play page's one-time welcome card):
    /// `Some(true)` Hearth Dusk, `Some(false)` Classic Hearth (written, so the choice survives a release that changes
    /// the default), absent: never chose, the release's default (`NEW_LOOK_DEFAULT` in launcher/src/shell/newLook.ts).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub new_look: Option<bool>,
    /// (0.2.0-dev.33.12) "Animated hearth" (Settings > General > Look, Hearth Dusk only): the gentle CSS motion around the
    /// hearth, never WebGL (it stops while a game starts or runs). Absent: on.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hearth_motion: Option<bool>,
    /// (0.2.0-dev.33.12) The Play page's "Kiln has a new look." card was answered (Keep it / Use Classic). Left out while
    /// not.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub new_look_intro_seen: bool,
    /// The Hearth Dusk preview's WebGL fire switch (unreleased; testers' files may carry it): read only, so `true` turns
    /// into `hearthMotion` on (`migrate_look`), and never written again. Hearth Dusk draws no WebGL.
    #[serde(default, skip_serializing)]
    pub new_look_webgl: bool,
    /// A dropped mod goes into the game's active profile (import, add, apply: `library_add`); off: it is only imported
    /// into the library (Settings, Launcher).
    #[serde(default = "yes")]
    pub add_to_active_profile: bool,
    /// The UI to start in: "deck" (the controller UI), "desktop", or "auto"/absent (Deck UI on a Steam Deck, SteamOS
    /// or gamescope). `--deck` / `--desktop` win for one start (docs/kiln/launcher/deck.md).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub ui_mode: Option<String>,
    /// "Show notes about mod folders" (Settings, Launcher; the Deck's Settings): an activation's notices about folders
    /// Kiln left as they are, mod files it kept and notes on the mods, each sentence once per game (`notices_unseen`).
    /// Off: none is raised, except the first notice of a folder that may still run although its mod is off.
    #[serde(default = "yes")]
    pub mod_folder_notes: bool,
    /// "Check for mod updates once a day" (Settings, Launcher): the background check of the installed mods' sources
    /// (commands/updates.rs). Off by default: a check runs only when the player asks for one.
    #[serde(default)]
    pub mod_updates_daily: bool,
    /// (dev.29) "Earlier versions to keep" (Settings, Launcher): how many of a mod's earlier versions an update keeps
    /// for a roll back, with their settings (kiln_manage::kept); 0 keeps none, at most kiln_manage::kept::KEEP_MAX.
    #[serde(default = "one")]
    pub keep_versions: u32,
    /// (0.2.0-dev.32.17) "Remove replaced versions" (Settings > Mods & profiles > Library): when an update or an import
    /// replaces a mod's version in a profile, the version it left goes from the Library once nothing uses it, by Clean
    /// up's rule (kiln_manage::replaced; a version `keepVersions` keeps for a roll back stays). Off by default: the
    /// Library keeps every version until Clean up, as before.
    #[serde(default)]
    pub remove_replaced_versions: bool,
    /// The launcher's language (Settings, Language; launcher/src/i18n): absent or "system" = the system's languages,
    /// else a tag ("zh-CN"). Only the page reads it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub language: Option<String>,
    /// (dev.29) Previews of unfinished features, by name (none since 0.2.0-dev.29.18: `"upscalers"` ended with phase B;
    /// commands/vendor.rs). Not in the UI: set by hand while the launcher is closed; `KILN_LAUNCHER_PREVIEW`
    /// adds names for one start. Left out while empty.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub preview: Vec<String>,
    /// (dev.30) "Count my installs" (Settings): a Crucible pack installed sends Crucible an anonymous install count
    /// (`POST /versions/<id>/installed`, no account, once per network a day on the service's side). On by default.
    #[serde(default = "yes")]
    pub crucible_stats: bool,
    /// (1.0) "Send which Kiln features are in my mods' code" (Settings): after a game ends, one short message to
    /// frostdev.io with Kiln's own names in the loaded mods' code (crate::usage_counts). On by default; off: nothing is
    /// made or sent, and it stays off when this file loses the choice (crate::usage_counts::keep_choice).
    #[serde(default = "yes")]
    pub usage_counts: bool,
    /// (dev.30) The folder each kind of file dialog was last used in ("supportReport", "addMods"...; crate::dialog_folder).
    /// Written only by `app_dialog_remember`: a settings save keeps the file's. Left out while empty.
    #[serde(default, skip_serializing_if = "std::collections::BTreeMap::is_empty")]
    pub dialog_folders: std::collections::BTreeMap<String, String>,
    /// (0.2.0-dev.31.31) "SteamCMD" (Settings > Game & Kiln): the SteamCMD that installs and updates the dedicated
    /// servers (kiln_manage::server::steamcmd::check_program: the program or its folder); absent: `steamcmd` on PATH.
    /// Only set here: nothing a server or a web panel says changes which program the launcher runs.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub steamcmd_path: Option<String>,
    /// (0.2.0-dev.32.9) "Keep running in the tray when closed" (Settings > General > Tray and notifications): closing the
    /// window hides it while the system has a tray (crate::tray). Off by default: closing the window has always quit the
    /// launcher, and a launcher that stays after its window is closed would surprise a player who did not ask for it.
    #[serde(default)]
    pub tray_on_close: bool,
    /// (0.2.0-dev.32.9) "Desktop notifications" (Settings > General > Tray and notifications): a Kiln update, mod updates,
    /// mods that did not start and an unverified game build are said as desktop notifications while the launcher is out
    /// of sight, once each (crate::notify). On by default: they only come when the window cannot show them.
    #[serde(default = "yes")]
    pub desktop_notifications: bool,
    /// (0.2.0-dev.32.35) "Let AI assistants manage Kiln" (Settings > Advanced > AI assistants): the launcher's MCP server
    /// on 127.0.0.1 while the launcher runs (crate::mcp, docs/kiln/launcher/mcp.md). Off by default: the player turns it on.
    #[serde(default)]
    pub mcp_enabled: bool,
    /// (0.2.0-dev.33.1) "Tabs" (Settings > General): the header tabs the player showed (true) or hid (false), by id
    /// ("runtime", "community"; launcher/src/shell/navTabs.ts). Only the player's own choices are kept: a tab without
    /// one follows the launcher's default (Catalog, Runtime, Conflicts and Community hidden), so a later release can
    /// change a default without undoing a choice. Only the page reads it; a value that is not true or false is left out
    /// (a hand edit never stops the file from reading). Left out while empty.
    #[serde(default, deserialize_with = "tab_choices", skip_serializing_if = "std::collections::BTreeMap::is_empty")]
    pub nav_tabs: std::collections::BTreeMap<String, bool>,
}

/// `navTabs` as written by hand too: an object's true/false values; anything else reads as no choice.
fn tab_choices<'de, D: serde::Deserializer<'de>>(d: D) -> Result<std::collections::BTreeMap<String, bool>, D::Error> {
    Ok(match serde_json::Value::deserialize(d)? {
        serde_json::Value::Object(m) => m.into_iter().filter_map(|(k, v)| v.as_bool().map(|b| (k, b))).collect(),
        _ => Default::default(),
    })
}

impl Default for LauncherSettings {
    fn default() -> Self {
        LauncherSettings {
            steam_roots: vec![],
            default_game_id: None,
            allow_http_modpacks: false,
            saves_keep: 10,
            back_up_saves: true,
            memory_notice: true,
            update_check: true,
            update_channel: None,
            release_channel_moved: false,
            animated_fire: true,
            new_look: None,
            hearth_motion: None,
            new_look_intro_seen: false,
            new_look_webgl: false,
            add_to_active_profile: true,
            ui_mode: None,
            mod_folder_notes: true,
            mod_updates_daily: false,
            keep_versions: kiln_manage::kept::KEEP_DEFAULT,
            remove_replaced_versions: false,
            language: None,
            preview: Vec::new(),
            crucible_stats: true,
            usage_counts: true,
            dialog_folders: Default::default(),
            steamcmd_path: None,
            tray_on_close: false,
            desktop_notifications: true,
            mcp_enabled: false,
            nav_tabs: Default::default(),
        }
    }
}

impl LauncherSettings {
    /// The Hearth Dusk preview's `newLookWebgl: true` reads as "Animated hearth" on when the player has not chosen that
    /// yet. The old switch is then dropped (it is never written: Hearth Dusk draws no WebGL; Classic's fire is
    /// `animatedFire`).
    pub fn migrate_look(mut self) -> Self {
        if self.new_look_webgl && self.hearth_motion.is_none() {
            self.hearth_motion = Some(true);
        }
        self.new_look_webgl = false;
        self
    }
}

fn ten() -> u32 {
    10
}

fn one() -> u32 {
    kiln_manage::kept::KEEP_DEFAULT
}

fn yes() -> bool {
    true
}

/// `KILN_LAUNCHER_NO_WEBGL` set to anything but empty or `0`.
pub fn no_webgl() -> bool {
    std::env::var("KILN_LAUNCHER_NO_WEBGL").is_ok_and(|v| !v.is_empty() && v != "0")
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum TaskState {
    Queued,
    Running,
    Done,
    Failed,
    Canceled,
}

/// A long operation; every change is emitted as `kiln://task` with the whole task.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Task {
    pub id: String,
    /// The command that started it (e.g. "runtime_install").
    pub kind: String,
    pub title: String,
    pub state: TaskState,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub stage: Option<String>,
    pub progress: Option<f32>,
    pub message: Option<String>,
    pub started: String,
    pub finished: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub result: Option<serde_json::Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<Error>,
}

// ---------------------------------------------------------------- the task runner

struct Entry {
    task: Task,
    cancel: Arc<AtomicBool>,
}

static TASKS: LazyLock<Mutex<HashMap<String, Entry>>> = LazyLock::new(|| Mutex::new(HashMap::new()));
static SEQ: AtomicU64 = AtomicU64::new(0);
/// Finished tasks kept for `task_list` / `task_get`.
const KEEP_FINISHED: usize = 50;

fn finished(s: TaskState) -> bool {
    matches!(s, TaskState::Done | TaskState::Failed | TaskState::Canceled)
}

fn store(task: &Task) {
    let mut map = TASKS.lock().unwrap();
    if let Some(e) = map.get_mut(&task.id) {
        e.task = task.clone();
    }
    // forget the oldest finished tasks
    let mut done: Vec<(String, String)> =
        map.values().filter(|e| finished(e.task.state)).map(|e| (e.task.finished.clone().unwrap_or_default(), e.task.id.clone())).collect();
    if done.len() > KEEP_FINISHED {
        done.sort();
        for (_, id) in done.iter().take(done.len() - KEEP_FINISHED) {
            map.remove(id);
        }
    }
}

fn emit(sink: &Sink, task: &Task) {
    store(task);
    sink.emit(events::TASK, task);
}

/// Where a command's events go (`kiln://task`, `kiln://server`, `kiln://game` ...): the launcher's window, or a function
/// (the AI assistants' server, crate::mcp, whose tests run without a window). A command a button and an MCP tool both
/// run takes one, so both run the same code ([`spawn_task_to`]).
#[derive(Clone)]
pub enum Sink {
    App(AppHandle),
    Fn(EventFn),
}

/// What a [`Sink::Fn`] calls with each event and its payload.
pub type EventFn = Arc<dyn Fn(&str, serde_json::Value) + Send + Sync>;

impl Sink {
    pub fn emit<S: Serialize + Clone>(&self, event: &str, payload: S) {
        match self {
            Sink::App(app) => {
                let _ = app.emit(event, payload);
            }
            Sink::Fn(f) => f(event, serde_json::to_value(payload).unwrap_or_default()),
        }
    }

    /// The window's app, when the events go there.
    pub fn app(&self) -> Option<&AppHandle> {
        match self {
            Sink::App(app) => Some(app),
            Sink::Fn(_) => None,
        }
    }
}

impl From<&AppHandle> for Sink {
    fn from(app: &AppHandle) -> Sink {
        Sink::App(app.clone())
    }
}

/// The `Progress` a task's work receives: reports become `kiln://task` events (at most ~12 per second, plus every
/// message or stage change), `canceled()` turns true after `task_cancel`.
pub(crate) struct TaskProgress {
    sink: Sink,
    task: Task,
    cancel: Arc<AtomicBool>,
    last: Instant,
}

impl TaskProgress {
    /// What `task_cancel` sets.
    pub(crate) fn cancel_flag(&self) -> Arc<AtomicBool> {
        self.cancel.clone()
    }
}

impl Progress for TaskProgress {
    fn report(&mut self, fraction: Option<f32>, message: &str) {
        let fraction = fraction.map(|f| f.clamp(0.0, 1.0));
        let msg_changed = self.task.message.as_deref() != Some(message);
        if !msg_changed && self.last.elapsed() < Duration::from_millis(80) {
            self.task.progress = fraction;
            return;
        }
        self.task.progress = fraction;
        self.task.message = Some(message.to_string());
        self.last = Instant::now();
        emit(&self.sink, &self.task);
    }

    fn stage(&mut self, id: &str) {
        if self.task.stage.as_deref() != Some(id) {
            self.task.stage = Some(id.to_owned());
            emit(&self.sink, &self.task);
        }
    }

    fn canceled(&self) -> bool {
        self.cancel.load(Ordering::Relaxed)
    }
}

/// Starts `work` on a blocking thread and returns its id at once. The task is emitted as `kiln://task` when it starts,
/// on each progress report and when it ends (`done` with `result`, `failed` with `error`, or `canceled` when the work
/// returns `ErrorCode::Canceled`). `task_cancel` makes `progress.canceled()` true.
pub fn spawn_task(
    app: &AppHandle,
    kind: &str,
    title: String,
    work: impl FnOnce(&mut dyn Progress) -> Result<serde_json::Value, Error> + Send + 'static,
) -> super::TaskId {
    spawn_task_to(&Sink::from(app), kind, title, work)
}

/// [`spawn_task`] whose events go to `sink`.
pub fn spawn_task_to(
    sink: &Sink,
    kind: &str,
    title: String,
    work: impl FnOnce(&mut dyn Progress) -> Result<serde_json::Value, Error> + Send + 'static,
) -> super::TaskId {
    let mut p = match new_task(sink, kind, title) {
        Ok(p) => p,
        // the data folder is held: announced as failed, with its id
        Err((task, cancel)) => {
            let id = task.id.clone();
            TASKS.lock().unwrap().insert(id.clone(), Entry { task: task.clone(), cancel });
            emit(sink, &task);
            return id;
        }
    };
    let id = p.task.id.clone();
    tauri::async_runtime::spawn_blocking(move || {
        let alone = ALONE_KINDS.contains(&p.task.kind.as_str());
        let _writing = (!alone).then(crate::state::writing);
        let out = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            if !alone && let Some(e) = crate::snapshot::startup::refusal() { return Err(e); }
            if p.task.kind == "mod_updates_auto" { work(&mut p) }
            else { crate::process_check::interactive(|| work(&mut p)) }
        }))
            .unwrap_or_else(|_| Err(Error::new(ErrorCode::Internal, "the task panicked (a bug; see launcher.log)")));
        drop(_writing);
        end_task(p, out);
    });
    id
}

/// A new task, announced, for whoever runs its work: [`spawn_task_to`], and the background cook, which drives its own
/// ([`open_task`]). Err: the data folder is held; the failed task, which nobody was told of yet.
fn new_task(sink: &Sink, kind: &str, title: String) -> Result<TaskProgress, (Task, Arc<AtomicBool>)> {
    let n = SEQ.fetch_add(1, Ordering::Relaxed) + 1;
    let id = format!("{kind}-{n}-{:x}", kiln_manage::util::now_unix());
    let cancel = Arc::new(AtomicBool::new(false));
    let task = Task {
        id: id.clone(),
        kind: kind.to_string(),
        title,
        state: TaskState::Running,
        stage: None,
        progress: None,
        message: None,
        started: kiln_manage::util::now_rfc3339(),
        finished: None,
        result: None,
        error: None,
    };
    {
        // under the task table's lock, as the move's check of running tasks (begin_alone): a task never starts once a
        // move holds the data folder, and a move never starts while a task runs
        let mut map = TASKS.lock().unwrap();
        if !ALONE_KINDS.contains(&kind)
            && let Some(e) = crate::folder::current().held_error()
        {
            let t = Task { state: TaskState::Failed, finished: Some(kiln_manage::util::now_rfc3339()), message: Some(e.message.clone()), error: Some(e), ..task };
            return Err((t, cancel));
        }
        map.insert(id.clone(), Entry { task: task.clone(), cancel: cancel.clone() });
    }
    emit(sink, &task);
    // every task's start and outcome go to launcher.log: the task list lives in memory and ends with the process
    launcher_log("task", &format!("{id} started: {}", task.title));
    Ok(TaskProgress { sink: sink.clone(), task, cancel, last: Instant::now() - Duration::from_secs(1) })
}

/// The task's end: done with its result, failed, or canceled (`ErrorCode::Canceled`).
fn end_task(p: TaskProgress, out: Result<serde_json::Value, Error>) {
    let (sink, mut t) = (p.sink, p.task);
    t.finished = Some(kiln_manage::util::now_rfc3339());
    match out {
        Ok(v) => {
            t.state = TaskState::Done;
            t.progress = Some(1.0);
            t.result = Some(v);
            launcher_log("task", &format!("{} done: {}", t.id, t.message.as_deref().unwrap_or("-")));
        }
        Err(e) => {
            t.state = if e.code == ErrorCode::Canceled { TaskState::Canceled } else { TaskState::Failed };
            launcher_log("task", &format!(
                "{} {}: [{}] {}{} (last step: {})",
                t.id,
                if t.state == TaskState::Canceled { "canceled" } else { "failed" },
                e.code.as_str(),
                e.message,
                e.detail.as_ref().map(|d| format!(" {d}")).unwrap_or_default(),
                t.message.as_deref().unwrap_or("-")
            ));
            t.message = Some(e.message.clone());
            t.error = Some(e);
        }
    }
    emit(&sink, &t);
}

/// A task its caller drives on its own thread: None, and nothing said, while the data folder is held. `progress.cancel_flag()` turns true
/// after `task_cancel`; [`close_task`] ends it.
pub(crate) fn open_task(sink: &Sink, kind: &str, title: &str) -> Option<TaskProgress> {
    new_task(sink, kind, title.to_string()).ok()
}

pub(crate) fn close_task(p: TaskProgress, out: Result<serde_json::Value, Error>) {
    end_task(p, out)
}

/// Task kinds that run while the data folder is held: the move itself, the removal of an old copy (it works on the old
/// folder, not the one in use), and the removal of an unfinished move's partial copy (the reason for its hold).
pub const ALONE_KINDS: &[&str] = &["data_folder_move", "data_folder_cleanup", "data_folder_undo"];

/// Runs `start` under the task table's lock with the titles of the tasks that run now: the data folder move's check
/// ("Kiln is still working on: ...") and its hold are one step, so no task starts between them (spawn_task). The
/// background cook is left out: nothing waits for it, it stops for whoever comes (commands/cook_ahead.rs).
pub fn begin_alone<T>(start: impl FnOnce(&[String]) -> T) -> T {
    let map = TASKS.lock().unwrap();
    let running: Vec<String> = map.values().filter(|e| !finished(e.task.state) && e.task.kind != kiln_manage::cook_ahead::TASK_KIND)
        .map(|e| e.task.title.clone()).collect();
    let r = start(&running);
    drop(map);
    r
}

/// Whether a task runs, other than one of `kind`. The background cook is left out, as in [`begin_alone`].
pub fn busy_besides(kind: &str) -> bool {
    let beside = |k: &str| k == kind || k == kiln_manage::cook_ahead::TASK_KIND;
    TASKS.lock().unwrap().values().any(|e| !finished(e.task.state) && !beside(&e.task.kind))
}

/// Asks every running task of `kind` to stop (Play does not wait for the pass that updates mods by itself).
pub fn cancel_tasks(kind: &str) {
    for e in TASKS.lock().unwrap().values().filter(|e| !finished(e.task.state) && e.task.kind == kind) {
        e.cancel.store(true, Ordering::Relaxed);
    }
}

/// Serializes a task result (for `spawn_task` closures).
pub fn to_value<T: Serialize>(v: T) -> Result<serde_json::Value, Error> {
    serde_json::to_value(v).map_err(|e| Error::new(ErrorCode::Internal, e.to_string()))
}

// ---------------------------------------------------------------- commands

#[tauri::command]
pub async fn app_info(app: AppHandle) -> Result<AppInfo, Error> {
    // answers in every state (a broken pointer: no data folder; a move: the folder found at start)
    let data_dir = crate::folder::current().located().map(|l| l.dirs.root.display().to_string()).unwrap_or_default();
    Ok(AppInfo {
        nexus_enabled: kiln_manage::nexus::enabled(),
        // the release version (tools/release sets it at build time; a plain build is VERSION)
        version: app.package_info().version.to_string(),
        kiln: kiln_manage::version().into(),
        platform: std::env::consts::OS.into(),
        arch: std::env::consts::ARCH.into(),
        data_dir,
        commit: Some(crate::program::get().commit).filter(|c| !c.is_empty()).map(String::from),
        mock: false,
        no_webgl: no_webgl() || crate::render::choice().is_some_and(|c| c.mode == crate::render::Mode::Software),
        deck: crate::deck::detect::current(),
        distribution: crate::distribution::current(),
        render: crate::render::info(),
        desktop: crate::desktop::info(),
        sandbox: crate::sandbox::info(),
        preview: super::vendor::previews(),
        own_files_missing: crate::own_files::missing().to_vec(),
    })
}

/// The page's first screen is up (launcher/src/shell/started.ts calls it once per start, in every UI): the render
/// watchdog stops waiting (crate::render). Only Linux has the watchdog; elsewhere it does nothing.
#[tauri::command]
pub async fn app_started() -> Result<(), Error> {
    crate::render::page_started();
    // a page after a web process ended: closes go through it again (webproc.rs)
    crate::webproc::page_started();
    Ok(())
}

/// The page took the window's close request (launcher/src/shell/closeGuard.ts): `asking` the player about unsaved work,
/// or closing the window. Without this answer the window closes by itself shortly after (crate::webproc). Open behind
/// every gate of the data folder (lib.rs `gated`).
#[tauri::command]
pub async fn app_close_seen(asking: bool) -> Result<(), Error> {
    crate::webproc::page_answered(asking);
    Ok(())
}

/// The page says whether closing the window now would lose work (launcher/src/shell/closeGuard.ts, at its start and at
/// every change): a slow page with unsaved work gets longer to answer a close (crate::webproc). Open behind every gate of
/// the data folder (lib.rs `gated`).
#[tauri::command]
pub async fn app_close_unsaved(unsaved: bool) -> Result<(), Error> {
    crate::webproc::page_unsaved(unsaved);
    Ok(())
}

/// Visibility and two visible animation frames, distinct from navigation/hidden-page readiness. A first automatic
/// recovery attempt returns its explanation once, only when it has become visible.
#[tauri::command]
pub async fn app_render_frame(window: tauri::WebviewWindow, painted: bool, visible: bool) -> Result<Option<String>, Error> {
    // WebKit's document visibility alone need not track a hidden/minimized native window.
    let visible = visible && window.label() == "main" && window.is_visible().unwrap_or(false)
        && !window.is_minimized().unwrap_or(true);
    Ok(crate::render::frame_painted(painted, visible))
}

/// What the page measured about its drawing (launcher/src/shell/renderReport.ts): whether WebKit composites, WebGL, the
/// window, a frame sample on Play. One line in launcher.log each, at most two a start (crate::render::page_report).
#[tauri::command]
pub async fn app_render_report(report: crate::render::PageRender) -> Result<(), Error> {
    crate::render::page_report(&report);
    Ok(())
}

/// Settings, "Draw the launcher without the GPU": sets (`software`) or clears the marker; applies at the next start.
/// Linux only (else `unsupported`).
#[tauri::command]
pub async fn app_render_set(software: bool) -> Result<crate::render::RenderInfo, Error> {
    crate::state::blocking(move || crate::render::set_next(software)).await
}

/// Settings, "Switch to X11 when drawing is slow on Wayland": on lets the launcher switch by itself (and try X11 again),
/// off keeps the next start on Wayland. Linux only (else `unsupported`).
#[tauri::command]
pub async fn app_render_x11_set(on: bool) -> Result<crate::render::RenderInfo, Error> {
    crate::state::blocking(move || crate::render::set_x11_auto(on)).await
}

/// Settings, "Force GPU drawing on NVIDIA": on sets WEBKIT_FORCE_DMABUF_RENDERER=1 from the next start (past Ubuntu
/// WebKit's NVIDIA block), off leaves the block alone. Linux only (else `unsupported`).
#[tauri::command]
pub async fn app_render_force_set(on: bool) -> Result<crate::render::RenderInfo, Error> {
    crate::state::blocking(move || crate::render::set_force(on)).await
}

/// Settings, "WebKit's sandbox": on removes the marker, off writes it; applies at the next start. Linux only (else
/// `unsupported`).
#[tauri::command]
pub async fn app_sandbox_set(on: bool) -> Result<crate::sandbox::SandboxInfo, Error> {
    crate::state::blocking(move || crate::sandbox::set_next(on)).await
}

/// The folder a file dialog of `kind` opens in, or `<folder>/<fileName>` for a Save dialog's suggestion
/// (crate::dialog_folder): `preferred` when it exists, else the folder that kind was last used in, else Downloads, else
/// home; never the working directory or an AppImage's mount. None: no folder fits (the dialog's own choice).
#[tauri::command]
pub async fn app_dialog_default(app: AppHandle, kind: String, file_name: Option<String>, preferred: Option<String>) -> Result<Option<String>, Error> {
    crate::state::blocking(move || {
        Ok(crate::dialog_folder::default_for(&app, &kind, file_name.as_deref(), preferred.as_deref()).map(|p| p.display().to_string()))
    })
    .await
}

/// Keeps the folder a file dialog of `kind` ended in: `path` itself when `folder` (a folder dialog), else its parent.
#[tauri::command]
pub async fn app_dialog_remember(kind: String, path: String, folder: bool) -> Result<(), Error> {
    crate::state::blocking(move || crate::dialog_folder::remember(&kind, &path, folder)).await
}

/// Settings, "Kiln Launcher in the app menu" (Linux AppImage): on writes the entry and icons (replacing a
/// `kiln-launcher.desktop` Kiln did not write), off removes Kiln's; kept for the next starts. Elsewhere `unsupported`.
#[tauri::command]
pub async fn app_desktop_set(on: bool) -> Result<crate::desktop::DesktopInfo, Error> {
    crate::state::blocking(move || crate::desktop::set(on)).await
}

#[tauri::command]
pub async fn app_settings_get() -> Result<LauncherSettings, Error> {
    crate::state::blocking(|| crate::state::read_settings().map(LauncherSettings::migrate_look)).await
}

/// The SteamCMD location of a settings save: checked (never run) and kept as the program's own path (a folder becomes
/// the SteamCMD in it); empty = `steamcmd` on PATH.
pub fn check_steamcmd_setting(settings: &mut LauncherSettings) -> Result<(), Error> {
    settings.steamcmd_path = match settings.steamcmd_path.as_deref().map(str::trim).filter(|p| !p.is_empty()) {
        None => None,
        Some(p) => Some(kiln_manage::server::steamcmd::check_program(p)?.display().to_string()),
    };
    Ok(())
}

#[tauri::command]
pub async fn app_settings_set(app: AppHandle, settings: LauncherSettings) -> Result<LauncherSettings, Error> {
    let saved = save_settings(settings).await?;
    // "Let AI assistants manage Kiln": the MCP server starts or stops at once (crate::mcp; off forgets its token)
    let (on, host) = (saved.mcp_enabled, std::sync::Arc::new(crate::mcp::AppHost(app.clone())));
    crate::state::blocking(move || {
        crate::mcp::apply(host, &crate::state::dirs()?, on);
        Ok(())
    })
    .await?;
    // "Keep running in the tray when closed": the tray icon goes up or away at once (crate::tray; it waits for the main
    // thread, so not on the async runtime)
    let keep = saved.tray_on_close;
    let _ = tauri::async_runtime::spawn_blocking(move || crate::tray::apply(&app, keep)).await;
    Ok(saved)
}

/// `app_settings_set`'s checks and the write (the tray apart).
pub async fn save_settings(settings: LauncherSettings) -> Result<LauncherSettings, Error> {
    let mut settings = settings.migrate_look();
    if settings.saves_keep == 0 || settings.saves_keep > 100 {
        return Err(Error::invalid("Keep between 1 and 100 save backups."));
    }
    if settings.keep_versions > kiln_manage::kept::KEEP_MAX {
        return Err(Error::invalid(format!("Keep between 0 and {} earlier versions of a mod.", kiln_manage::kept::KEEP_MAX)));
    }
    check_steamcmd_setting(&mut settings)?;
    crate::state::blocking(move || {
        let dirs = crate::state::dirs()?;
        let write = crate::state::settings_write();
        // the dialogs' folders are app_dialog_remember's: a page's settings may be older than the file's
        let file = crate::state::read_settings().ok();
        crate::usage_counts::keep_choice(&dirs.root, &mut settings, file.is_some())?;
        crate::channel_move::keep_moved(&mut settings, file.as_ref(), crate::channel_move::STABLE_RELEASED);
        settings.dialog_folders = file.map(|s| s.dialog_folders).unwrap_or_default();
        kiln_manage::util::write_json_atomic(&dirs.settings(), &settings)?;
        drop(write);
        crate::supervise::apply_steamcmd(settings.steamcmd_path.as_deref());
        // a lower count: every mod keeps at most that many from now on
        if let Err(e) = kiln_manage::kept::apply_count(&dirs) {
            crate::commands::app::launcher_log("library", &format!("the kept versions could not follow the new count: {}", e.message));
        }
        Ok(settings)
    })
    .await
}

/// `app_locales`: translation files a player put in `<data>/locales/` (docs/kiln/translating.md), for the page to use
/// beside the ones built in.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct LocaleFiles {
    /// The folder (it need not exist).
    pub dir: String,
    /// `<tag>.json` files as text, by name; the page parses them.
    pub files: Vec<LocaleFile>,
    /// Files left out, and why.
    pub errors: Vec<LocaleFileError>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct LocaleFile {
    pub tag: String,
    pub text: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct LocaleFileError {
    pub file: String,
    pub message: String,
}

/// A locale file larger than this is not read: texts, not data (as Kiln's mod locales).
const LOCALE_MAX_BYTES: u64 = 1 << 20;
/// At most this many files are read.
const LOCALE_MAX_FILES: usize = 64;

/// A language tag as a file name: "en", "zh-CN", "pt-BR", "es-419".
fn locale_tag(name: &str) -> Option<&str> {
    let tag = name.strip_suffix(".json")?;
    let mut parts = tag.split('-');
    let first = parts.next()?;
    let ok = (2..=3).contains(&first.len()) && first.chars().all(|c| c.is_ascii_alphabetic())
        && parts.all(|p| (2..=8).contains(&p.len()) && p.chars().all(|c| c.is_ascii_alphanumeric()));
    ok.then_some(tag)
}

/// Reads `dir/<tag>.json` (sorted by name; other files are not looked at). A missing folder is no files.
pub fn read_locales(dir: &std::path::Path) -> LocaleFiles {
    let mut out = LocaleFiles { dir: dir.display().to_string(), ..Default::default() };
    let Ok(rd) = std::fs::read_dir(dir) else { return out };
    let mut names: Vec<String> = rd.filter_map(|e| e.ok()).filter_map(|e| e.file_name().into_string().ok()).filter(|n| n.ends_with(".json")).collect();
    names.sort();
    for name in names {
        let Some(tag) = locale_tag(&name) else {
            out.errors.push(LocaleFileError { file: name, message: "not named <language>.json (en.json, zh-CN.json)".into() });
            continue;
        };
        if out.files.len() >= LOCALE_MAX_FILES {
            out.errors.push(LocaleFileError { file: name, message: format!("more than {LOCALE_MAX_FILES} files") });
            continue;
        }
        let path = dir.join(&name);
        let meta = match std::fs::symlink_metadata(&path) {
            Ok(m) if m.is_file() => m,
            Ok(_) => continue,
            Err(e) => {
                out.errors.push(LocaleFileError { file: name, message: e.to_string() });
                continue;
            }
        };
        if meta.len() > LOCALE_MAX_BYTES {
            out.errors.push(LocaleFileError { file: name, message: format!("larger than {} KB", LOCALE_MAX_BYTES / 1024) });
            continue;
        }
        match std::fs::read_to_string(&path) {
            Ok(text) => out.files.push(LocaleFile { tag: tag.to_string(), text }),
            Err(e) => out.errors.push(LocaleFileError { file: name, message: e.to_string() }),
        }
    }
    out
}

#[tauri::command]
pub async fn app_locales() -> Result<LocaleFiles, Error> {
    crate::state::blocking(|| Ok(read_locales(&crate::state::dirs()?.root.join("locales")))).await
}

/// `app_usage_last` (1.0): the last usage counts this launcher sent, exactly as sent; None when it sent none, or while
/// the switch is off (crate::usage_counts).
#[tauri::command]
pub async fn app_usage_last() -> Result<Option<String>, Error> {
    crate::state::blocking(|| {
        let on = crate::state::read_settings().is_ok_and(|s| s.usage_counts);
        Ok(crate::usage_counts::last(&crate::state::dirs()?.root).filter(|_| on))
    })
    .await
}

/// "Open folder", "Show in folder": opens a folder, or shows a file selected in its folder. `path` relative (a found
/// mod's game-relative path) is under `base` (the game folder); a path that is gone opens its nearest existing parent
/// folder (reveal.rs). On Linux it answers when the desktop's opener has ended (a few seconds at most), with its error
/// when none showed it (kiln#164).
#[tauri::command]
pub async fn app_open_path(path: String, base: Option<String>) -> Result<(), Error> {
    tauri::async_runtime::spawn_blocking(move || crate::reveal::open(base.as_deref(), &path, crate::reveal::Ask::Show).map(|_| ()))
        .await
        .map_err(|e| Error::new(ErrorCode::Internal, format!("worker failed: {e}")))?
}

/// What "Open <file>" did (`app_open_file`).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct OpenedFile {
    /// No app opened the file (none is set for its type, or each opener failed): it is shown selected in its folder
    /// instead, and the front end says so.
    pub shown_in_folder: bool,
}

/// "Open <file>" (the Settings window's Open shroudtopia.json / extended.mod.json; kiln#164 follow-up, 0.2.0-dev.32.1):
/// the file in the desktop's default app for its type (Linux xdg-open, kde-open/kde-open5 on KDE, gio open; Windows
/// ShellExecuteEx "open"; macOS open), and when none took it, shown selected in its folder as `app_open_path` shows it.
/// A folder, or a file that is gone (its nearest folder), opens as with `app_open_path`. Errors as `app_open_path`, and
/// `refused` for a file that is not a settings or text file (reveal::opens_in_app: the path comes from the window, and
/// the desktop's "open" would run a program, script or shortcut).
#[tauri::command]
pub async fn app_open_file(path: String, base: Option<String>) -> Result<OpenedFile, Error> {
    tauri::async_runtime::spawn_blocking(move || crate::reveal::open(base.as_deref(), &path, crate::reveal::Ask::Open))
        .await
        .map_err(|e| Error::new(ErrorCode::Internal, format!("worker failed: {e}")))?
        .map(|s| OpenedFile { shown_in_folder: s == crate::reveal::Shown::InFolder })
}

#[tauri::command]
pub async fn app_open_url(url: String) -> Result<(), Error> {
    if !url.starts_with("https://") {
        return Err(Error::new(ErrorCode::Refused, "Only https links open.").with_detail(url));
    }
    // a Discord link (the invite, a post, an event) goes the way "Open in Discord" goes, whichever button asked
    if kiln_manage::community::open::is_discord_link(&url) {
        return crate::state::blocking(move || open_discord_link(&url, None).map(|_| ())).await;
    }
    crate::state::open_external(std::ffi::OsStr::new(&url))
}

/// The right-click menu's Paste (launcher/src/ui/ContextMenus.tsx), only when the player picks it: the OS clipboard's
/// text, read here through arboard (as `crucible_clipboard`) and not by the webview, so WebView2 never asks the player
/// for clipboard access and WebKitGTK shows no paste prompt of its own. None when the clipboard holds no text; an error
/// when it cannot be read (the menu then falls back to the webview's own read). Never logged, never kept.
#[tauri::command]
pub async fn app_clipboard_text() -> Result<Option<String>, Error> {
    crate::state::blocking(|| {
        let unreadable = |e: arboard::Error| Error::new(ErrorCode::Unsupported, format!("The clipboard could not be read: {e}"));
        match arboard::Clipboard::new().map_err(unreadable)?.get_text() {
            Ok(text) => Ok(Some(text)),
            Err(arboard::Error::ContentNotAvailable) => Ok(None),
            Err(e) => Err(unreadable(e)),
        }
    })
    .await
}

/// "Open in Discord" (a support post, the build's post in #testing, the server): in the Discord app when this PC has it,
/// else in the browser (kiln_manage::community::open). `url` is the discord.com link; `fallback` the web link to open
/// instead of it, when another one fits better (the invite, for the server). The web link alone in Game Mode, where an
/// app opening over the game is no help. Answers "app" or "web".
#[tauri::command]
pub async fn app_open_discord(url: String, fallback: Option<String>) -> Result<String, Error> {
    if !url.starts_with("https://") || fallback.as_deref().is_some_and(|f| !f.starts_with("https://")) {
        return Err(Error::new(ErrorCode::Refused, "Only https links open.").with_detail(url));
    }
    crate::state::blocking(move || open_discord_link(&url, fallback.as_deref()).map(|r| r.as_str().to_string())).await
}

/// May this Discord link open in the Discord app: it has an app link, this is no Game Mode session, and the
/// `discord:` scheme is registered (asked each time: the app may have been installed or removed since).
pub fn discord_app_usable(url: &str) -> bool {
    discord_route(url) == kiln_manage::community::open::Route::App
}

fn discord_route(url: &str) -> kiln_manage::community::open::Route {
    kiln_manage::community::open::route(url, crate::deck::detect::current().gamescope, discord_scheme_registered)
}

/// [`app_open_discord`] without the command (also a reply notification's Open, community/posts.rs, and every Discord
/// link `app_open_url` is given). Blocks a few seconds at most; one launcher.log line says where it opened and why.
pub fn open_discord_link(url: &str, fallback: Option<&str>) -> Result<kiln_manage::community::open::Opened, Error> {
    use kiln_manage::community::open;
    let route = discord_route(url);
    let r = open::open_with(url, fallback, route == open::Route::App, |t| open_checked(std::ffi::OsStr::new(t)))?;
    launcher_log("community", &open::log_line(url, route, r));
    Ok(r)
}

/// Is the `discord:` scheme registered to a program that is there? Windows: `HKCR\discord` with `URL Protocol` and
/// an open command whose program exists (reg.exe prints in the OEM code page, so a path with other letters can't be
/// checked and is trusted). Linux: `xdg-mime` names a handler. Elsewhere: no.
fn discord_scheme_registered() -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        let query = |args: &[&str]| {
            std::process::Command::new("reg").args(args).creation_flags(CREATE_NO_WINDOW).stdin(std::process::Stdio::null())
                .output().ok().filter(|o| o.status.success()).map(|o| String::from_utf8_lossy(&o.stdout).into_owned())
        };
        if query(&["query", r"HKCR\discord", "/v", "URL Protocol"]).is_none() {
            return false;
        }
        let Some(cmd) = query(&["query", r"HKCR\discord\shell\open\command", "/ve"]) else { return false };
        match kiln_manage::community::open::reg_command_exe(&cmd, &|k| std::env::var(k).ok()) {
            Some(exe) if exe.is_ascii() => std::path::Path::new(&exe).is_file(),
            Some(_) => true,
            None => false,
        }
    }
    #[cfg(target_os = "linux")]
    {
        // at most 3 seconds (a desktop's mime tools can stall; every Join waits on this): no answer by then is "no"
        let (tx, rx) = std::sync::mpsc::channel();
        std::thread::spawn(move || {
            let _ = tx.send(kiln_manage::hostenv::command("xdg-mime").args(["query", "default", "x-scheme-handler/discord"])
                .stdin(std::process::Stdio::null()).stderr(std::process::Stdio::null()).output());
        });
        rx.recv_timeout(std::time::Duration::from_secs(3)).ok().and_then(Result::ok)
            .filter(|o| o.status.success())
            .is_some_and(|o| kiln_manage::community::open::xdg_handler(&String::from_utf8_lossy(&o.stdout)).is_some())
    }
    #[cfg(not(any(windows, target_os = "linux")))]
    {
        false
    }
}

/// Opens a link and, where the opener says so, whether it worked: on Linux xdg-open's exit within 3 seconds (a handler
/// that fails or is missing exits non-zero; one that keeps running is taken as opened and reaped in the background).
/// Windows' explorer exits the same way for every link, so there only its start counts (the scheme was checked before).
fn open_checked(target: &std::ffi::OsStr) -> Result<(), Error> {
    #[cfg(not(windows))]
    {
        let mut child = kiln_manage::hostenv::desktop_command("xdg-open").arg(target)
            .stdin(std::process::Stdio::null()).stdout(std::process::Stdio::null()).stderr(std::process::Stdio::null())
            .spawn().map_err(|e| Error::new(ErrorCode::Unsupported, format!("could not open it: {e}")))?;
        let until = std::time::Instant::now() + std::time::Duration::from_secs(3);
        while std::time::Instant::now() < until {
            match child.try_wait() {
                Ok(Some(s)) if s.success() => return Ok(()),
                Ok(Some(s)) => return Err(Error::new(ErrorCode::Unsupported, format!("could not open it: xdg-open {s}"))),
                Ok(None) => std::thread::sleep(std::time::Duration::from_millis(50)),
                Err(e) => return Err(Error::new(ErrorCode::Unsupported, format!("could not open it: {e}"))),
            }
        }
        std::thread::spawn(move || { let _ = child.wait(); });
        Ok(())
    }
    #[cfg(windows)]
    {
        crate::state::open_external(target)
    }
}

#[tauri::command]
pub async fn task_list() -> Result<Vec<Task>, Error> {
    let map = TASKS.lock().unwrap();
    let mut v: Vec<Task> = map.values().map(|e| e.task.clone()).collect();
    v.sort_by(|a, b| b.started.cmp(&a.started));
    Ok(v)
}

#[tauri::command]
pub async fn task_get(task_id: String) -> Result<Task, Error> {
    TASKS.lock().unwrap().get(&task_id).map(|e| e.task.clone()).ok_or_else(|| Error::not_found(format!("no task {task_id}")))
}

#[tauri::command]
pub async fn task_cancel(task_id: String) -> Result<(), Error> {
    let map = TASKS.lock().unwrap();
    let e = map.get(&task_id).ok_or_else(|| Error::not_found(format!("no task {task_id}")))?;
    e.cancel.store(true, Ordering::Relaxed);
    Ok(())
}

// ---------------------------------------------------------------- local game assets (game
// extraction: docs/kiln/launcher/gameart.md)

/// What `<data>/editor-assets/`, `<data>/admin-assets/` and `<data>/character-assets/` hold (the `kiln-asset`
/// protocol's release roots).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AssetsStatus {
    /// The launcher data dir.
    pub root: String,
    pub editor: EditorAssets,
    pub admin: AdminAssets,
    /// The 3D character preview's art (docs/kiln/launcher/character-art.md).
    #[serde(default)]
    pub character: CharacterAssets,
}

/// `<data>/character-assets/`: every creator look's meshes, textures, colours and the still pose, extracted from the
/// client (`kiln_manage::gameart::extract_character`). Same status fields as the editor's.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CharacterAssets {
    /// index.json found (in any root, debug roots included).
    pub present: bool,
    /// Bytes in `<data>/character-assets/`.
    pub bytes: u64,
    #[serde(default)]
    pub source: Option<String>,
    #[serde(default)]
    pub build: Option<String>,
    #[serde(default)]
    pub game_build: Option<String>,
    #[serde(default)]
    pub current: Option<bool>,
    #[serde(default)]
    pub can_extract: bool,
    /// Files and bytes per group of the last extraction (presets, models, ktx2, webp, geoBytes, ...).
    #[serde(default)]
    pub counts: std::collections::BTreeMap<String, u64>,
    #[serde(default)]
    pub extracted: Option<String>,
    /// What the last extraction could not read (the first 50; the full list is in index.json `problems`).
    #[serde(default)]
    pub problems: Vec<String>,
    /// The extraction task while one runs.
    #[serde(default)]
    pub task: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EditorAssets {
    /// fonts/, icons/ and ui/ found (in any root, debug roots included).
    pub present: bool,
    /// Bytes in `<data>/editor-assets/`.
    pub bytes: u64,
    /// Where `<data>/editor-assets/` came from: "game" (extracted) | "copy" (a folder) | null (nothing there, or
    /// no `.source.json`).
    #[serde(default)]
    pub source: Option<String>,
    /// The game data build the art was extracted from (`1287369`).
    #[serde(default)]
    pub build: Option<String>,
    /// The client "Extract from game" reads (the default game, else the first client known or found on Steam).
    #[serde(default)]
    pub game_id: Option<String>,
    /// That client's data build.
    #[serde(default)]
    pub game_build: Option<String>,
    /// true: extracted from the installed build; false: the game was updated since (offer to re-extract); null:
    /// unknown (a copy, or no client).
    #[serde(default)]
    pub current: Option<bool>,
    /// A client is there to extract from.
    #[serde(default)]
    pub can_extract: bool,
    /// The extraction task while one runs.
    #[serde(default)]
    pub task: Option<String>,
    /// Files per group of the last extraction (icons, ui, tinted, fonts) and when it ran.
    #[serde(default)]
    pub counts: std::collections::BTreeMap<String, u64>,
    #[serde(default)]
    pub extracted: Option<String>,
    /// Items added by Kiln mods (`<data>/editor-assets/modded/`): what the overlay holds and whether it matches the
    /// current mods (active profile, library, `kiln/mods`, the game's `kiln/state/content-definitions.json`).
    #[serde(default)]
    pub modded: Option<ModdedAssets>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModdedAssets {
    pub items: usize,
    pub icons: usize,
    /// false: the mods changed since; the overlay is rebuilt automatically.
    pub current: bool,
    /// Changes whenever the overlay is rebuilt (the editor uses it to refetch `modded/items.json`).
    pub version: Option<String>,
    pub generated: Option<String>,
    pub mods: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AdminAssets {
    /// map/tiles and map/gpu found.
    pub map: bool,
    /// data/items.json and data/creature-templates.json found.
    pub catalog: bool,
    /// Bytes in `<data>/admin-assets/`.
    pub bytes: u64,
    /// gameart: where `<data>/admin-assets/` came from ("game": relief, tiles, markers, marker icons, fonts extracted;
    /// markers, finder data and catalogs from `$KILN_ADMIN_EXTRAS` also copied when set | "copy" | null), its data build, and whether it
    /// matches the installed client (same fields as the editor's).
    #[serde(default)]
    pub source: Option<String>,
    #[serde(default)]
    pub build: Option<String>,
    #[serde(default)]
    pub game_build: Option<String>,
    #[serde(default)]
    pub current: Option<bool>,
    #[serde(default)]
    pub can_extract: bool,
    /// map/game/markers.json (from the game) or map/data/markers.json (a local copy) found.
    #[serde(default)]
    pub markers: bool,
    #[serde(default)]
    pub counts: std::collections::BTreeMap<String, u64>,
    #[serde(default)]
    pub extracted: Option<String>,
    /// The import task while one runs.
    #[serde(default)]
    pub task: Option<String>,
}

fn dir_bytes(p: &std::path::Path) -> u64 {
    let Ok(rd) = std::fs::read_dir(p) else { return 0 };
    rd.flatten()
        .map(|e| match e.file_type() {
            Ok(t) if t.is_dir() => dir_bytes(&e.path()),
            Ok(t) if t.is_file() => e.metadata().map(|m| m.len()).unwrap_or(0),
            _ => 0,
        })
        .sum()
}

/// The client to extract art from: the default game if it is a client, else the first known client, else the
/// first client found in the Steam libraries (not recorded).
pub fn art_game() -> Option<kiln_manage::game::GameInstall> {
    use kiln_manage::game::{self, GameKind};
    let d = crate::state::dirs().ok()?;
    let ok = |g: &game::GameInstall| g.kind == GameKind::Client && g.path.join("enshrouded.kfc").is_file();
    let known = game::known(&d).unwrap_or_default();
    let default = crate::state::read_settings().ok().and_then(|s| s.default_game_id);
    if let Some(g) = default.and_then(|id| known.iter().find(|g| g.id == id && ok(g))) {
        return Some(g.clone());
    }
    if let Some(g) = known.iter().find(|g| ok(g)) {
        return Some(g.clone());
    }
    game::detect_in(&crate::state::steam_roots(), &d.root).ok()?.into_iter().find(ok)
}

/// Running asset tasks by kind ("editor" | "admin" | "character"): a second start returns the running task.
static ASSET_TASKS: LazyLock<Mutex<HashMap<String, String>>> = LazyLock::new(|| Mutex::new(HashMap::new()));
/// Held from the check for a running task to its record in [`ASSET_TASKS`]: the start awaits in between, and two quick
/// calls must not both start one (two extractions would swap files into the same folder).
static ASSET_START: LazyLock<tokio::sync::Mutex<()>> = LazyLock::new(|| tokio::sync::Mutex::new(()));

fn running_asset_task(kind: &str) -> Option<String> {
    let id = ASSET_TASKS.lock().unwrap().get(kind).cloned()?;
    let live = TASKS.lock().unwrap().get(&id).is_some_and(|e| !finished(e.task.state));
    live.then_some(id)
}

pub fn assets_status() -> Result<AssetsStatus, Error> {
    let d = crate::state::dirs()?;
    let any = |prefix: &str, rels: &[&str]| crate::assets::roots(prefix).iter().any(|r| rels.iter().all(|x| r.join(x).exists()));
    let editor_dir = d.root.join("editor-assets");
    let admin_dir = d.root.join("admin-assets");
    let char_dir = d.root.join("character-assets");
    let game = art_game();
    // the client's build, read once for the three kinds
    let gb = game.as_ref().and_then(|g| kiln_manage::gameart::game_build(&g.path).ok());
    let st = kiln_manage::gameart::status_with(&editor_dir, gb.as_ref());
    let sa = kiln_manage::gameart::status_with(&admin_dir, gb.as_ref());
    let es = kiln_manage::gameart::read_source(&editor_dir);
    let asrc = kiln_manage::gameart::read_source(&admin_dir);
    let sc = kiln_manage::gameart::status_with(&char_dir, gb.as_ref());
    let csrc = kiln_manage::gameart::read_source(&char_dir);
    // extracted art records its size; walk only copies
    let bytes_of = |src: &Option<kiln_manage::gameart::SourceInfo>, dir: &std::path::Path| match src {
        Some(s) if s.source == "game" && s.bytes > 0 => s.bytes,
        _ => dir_bytes(dir),
    };
    let modded = editor_dir.join("icons").is_dir().then(|| {
        let inp = kiln_manage::gameart::modded::collect_inputs(&d, game.as_ref());
        let info = kiln_manage::gameart::modded::read_info(&editor_dir);
        ModdedAssets {
            items: info.as_ref().map_or(0, |i| i.items),
            icons: info.as_ref().map_or(0, |i| i.icons),
            current: kiln_manage::gameart::modded::current_with(&inp, info.as_ref(), es.as_ref()),
            version: info.as_ref().map(|i| i.fingerprint.chars().skip(5).take(12).collect::<String>() + &i.generated),
            generated: info.as_ref().map(|i| i.generated.clone()),
            mods: kiln_manage::gameart::modded::unique_mod_ids(&inp.mods),
        }
    });
    Ok(AssetsStatus {
        root: d.root.display().to_string(),
        editor: EditorAssets {
            present: any("editor", &["fonts", "icons", "ui"]),
            bytes: bytes_of(&es, &editor_dir),
            source: st.source,
            build: st.build,
            game_id: game.as_ref().map(|g| g.id.clone()),
            game_build: st.game_build,
            current: st.current,
            can_extract: game.is_some(),
            task: running_asset_task("editor"),
            counts: es.as_ref().map(|s| s.counts.clone()).unwrap_or_default(),
            extracted: st.extracted.clone(),
            modded,
        },
        admin: AdminAssets {
            map: any("admin", &["map/tiles", "map/gpu"]),
            catalog: any("admin", &["data/items.json", "data/creature-templates.json"]),
            bytes: bytes_of(&asrc, &admin_dir),
            source: sa.source,
            build: sa.build,
            game_build: sa.game_build,
            current: sa.current,
            can_extract: game.is_some(),
            markers: any("admin", &["map/game/markers.json"]) || any("admin", &["map/data/markers.json"]),
            counts: asrc.as_ref().map(|s| s.counts.clone()).unwrap_or_default(),
            extracted: sa.extracted.clone(),
            task: running_asset_task("admin"),
        },
        character: CharacterAssets {
            present: any("character", &[kiln_manage::gameart::character::INDEX]),
            bytes: bytes_of(&csrc, &char_dir),
            source: sc.source,
            build: sc.build,
            game_build: sc.game_build,
            current: sc.current,
            can_extract: game.is_some(),
            counts: csrc.as_ref().map(|s| s.counts.clone()).unwrap_or_default(),
            extracted: sc.extracted,
            problems: csrc.map(|s| s.problems).unwrap_or_default(),
            task: running_asset_task("character"),
        },
    })
}

#[tauri::command]
pub async fn app_assets_status() -> Result<AssetsStatus, Error> {
    crate::state::blocking(assets_status).await
}

/// Fills `<data>/<kind>-assets/` (never downloads). Task result: AssetsStatus.
/// - `editor`, `from` null: **extracts the save editor's art from the installed client** (read-only;
///   `kiln_manage::gameart::extract_editor`; [`art_game`] picks the client; refused while Steam updates it).
/// - `editor`, `from` a folder (dev fallback): copies `<from>/build-assets/game/{fonts,icons,ui}` (a Save Editor
///   checkout) or `<from>/{fonts,icons,ui}`.
/// - `admin`, `from` null: **extracts the map's relief, tiles, marker icons and fonts from the installed client**
///   (`kiln_manage::gameart::extract_map`); what the game does not give yet (marker positions `map/data/`, item-named
///   icons `map/i/{i,j,p}-*`, the catalogs `data/*.json`) is copied from the folder `$KILN_ADMIN_EXTRAS` names, when set.
///   Without a client: the whole copy from that folder.
/// - `admin`, `from` a folder: copies `<from>/web/ext/map/{tiles,gpu,data,i,fonts}` -> `map/`,
///   `<from>/data/{creature-templates,items}.json` -> `data/`.
/// - `character`, `from` null: **extracts every creator look's meshes, textures (capped at 1024), colours and the
///   creator's still pose from the installed client** (`kiln_manage::gameart::extract_character`; read-only). No copy
///   source: `from` is refused.
/// A second call while the same kind runs returns the running task.
#[tauri::command]
pub async fn app_assets_import(app: AppHandle, kind: String, from: Option<String>) -> Result<super::TaskId, Error> {
    if kind != "editor" && kind != "admin" && kind != "character" {
        return Err(Error::invalid("kind is editor, admin or character"));
    }
    let _start = ASSET_START.lock().await;
    if let Some(id) = running_asset_task(&kind) {
        return Ok(id);
    }
    let home = kiln_manage::util::home();
    let from = from.filter(|f| !f.trim().is_empty()).map(|f| kiln_manage::util::expand(f.trim(), &home));
    let app2 = app.clone();
    let id = match (kind.as_str(), from) {
        ("editor", None) => crate::state::blocking(move || extract_editor_task(&app2)).await?,
        ("character", None) => {
            // the client lookup and the Steam check read files: off the async thread, as the editor's
            crate::state::blocking(move || match art_game() {
                Some(game) => extract_character_task(&app2, game),
                None => Err(Error::not_found("No Enshrouded client found. Add it in Settings → Games.")),
            })
            .await?
        }
        ("character", Some(_)) => return Err(Error::invalid("character art comes only from the game client")),
        ("admin", None) => {
            let extras = std::env::var_os("KILN_ADMIN_EXTRAS").map(std::path::PathBuf::from);
            match crate::state::blocking(|| Ok(art_game())).await? {
                Some(game) => extract_map_task(&app, game, extras.filter(|p| p.is_dir()))?,
                None => match extras {
                    Some(from) => copy_assets_task(&app, "admin", from)?,
                    None => return Err(Error::not_found("no game client to extract the map from")),
                },
            }
        }
        (_, Some(from)) => copy_assets_task(&app, &kind, from)?,
        _ => unreachable!(),
    };
    ASSET_TASKS.lock().unwrap().insert(kind, id.clone());
    Ok(id)
}

/// Lines `launcher_log` holds back while a move copies the data folder (written after a failed or canceled move:
/// `flush_held_log`; a move that committed restarts, and they end with the process). At most HELD_MAX.
static HELD_LOG: Mutex<Vec<String>> = Mutex::new(Vec::new());
const HELD_MAX: usize = 500;
/// Lines of the start that came before the beta copy's gate opened (crate::snapshot::startup: `state::dirs()` refuses
/// until then, and the start's render and sandbox lines come before it): on stderr at once, and into launcher.log when
/// the gate opens (`flush_early_log`, lib.rs `after_snapshot`). At most HELD_MAX.
static EARLY_LOG: Mutex<Vec<String>> = Mutex::new(Vec::new());

/// Appends one line to `<data>/logs/launcher.log`: `<time> <area>: <msg>`. Best effort. While the data folder is held
/// nothing is written there (the move copies and verifies `logs/`): during a move of this process the line waits in
/// memory, otherwise (a broken pointer, a move elsewhere, after the commit) it goes to stderr only.
pub fn launcher_log(area: &str, msg: &str) {
    let line = format!("{} {area}: {msg}", kiln_manage::util::now_rfc3339());
    let _writing = crate::state::writing();
    let f = crate::folder::current();
    match f.hold() {
        crate::folder::Hold::Moving | crate::folder::Hold::Undoing if f.problem().is_none() => {
            let mut h = HELD_LOG.lock().unwrap_or_else(|e| e.into_inner());
            if h.len() < HELD_MAX {
                h.push(line);
            }
            return;
        }
        _ => {}
    }
    match f.dirs() {
        Ok(d) => append_log(&d, &[line]),
        Err(_) if let Some(d) = beside_another_launcher() => {
            flush_early_log_to(&d);
            append_log(&d, std::slice::from_ref(&line));
            eprintln!("{line}");
        }
        Err(_) => {
            // the folder is fine and only the beta copy's gate is not open yet: the line goes into the log later
            if f.held_error().is_none() && crate::snapshot::startup::refusal().is_some() {
                let mut h = EARLY_LOG.lock().unwrap_or_else(|e| e.into_inner());
                if h.len() < HELD_MAX {
                    h.push(line.clone());
                }
            }
            eprintln!("{line}");
        }
    }
}

/// Writes the start's lines from before the beta copy's gate opened (they were on stderr already).
pub fn flush_early_log() {
    let _writing = crate::state::writing();
    let lines = std::mem::take(&mut *EARLY_LOG.lock().unwrap_or_else(|e| e.into_inner()));
    if let (false, Ok(d)) = (lines.is_empty(), crate::state::dirs()) {
        append_log(&d, &lines);
    }
}

/// The data folder while this start waits for another launcher (crate::snapshot::startup, phase "elsewhere") and nothing
/// else holds it: both launchers hold its lock shared, nothing moves or copies it, and the other launcher appends to the
/// same launcher.log, so this start's lines go there at once. Up to 0.2.0-dev.32.6 they waited for a gate that never
/// opened: a start that ended at that screen left no line at all.
fn beside_another_launcher() -> Option<kiln_manage::paths::DataDirs> {
    let f = crate::folder::current();
    if crate::snapshot::startup::status().phase != "elsewhere" || f.held_error().is_some() {
        return None;
    }
    if !f.lock().as_ref().is_some_and(|l| !l.is_exclusive()) {
        return None;
    }
    f.located().ok().map(|l| l.dirs.clone())
}

/// The start's lines so far into launcher.log of the folder at `root`, while this start waits for another launcher
/// ([`beside_another_launcher`]; nothing otherwise: they wait for the gate as before).
pub fn flush_early_log_beside_another_launcher(root: &std::path::Path) {
    let _writing = crate::state::writing();
    if let Some(d) = beside_another_launcher().filter(|d| d.root == root) {
        flush_early_log_to(&d);
    }
}

fn flush_early_log_to(d: &kiln_manage::paths::DataDirs) {
    let lines = std::mem::take(&mut *EARLY_LOG.lock().unwrap_or_else(|e| e.into_inner()));
    if !lines.is_empty() {
        append_log(d, &lines);
    }
}

fn append_log(d: &kiln_manage::paths::DataDirs, lines: &[String]) {
    let p = d.logs().join("launcher.log");
    let _ = std::fs::create_dir_all(d.logs());
    // one write of whole lines: another launcher on the same folder appends to the same file (identical starts share
    // it, and a start waiting for another launcher writes beside it), and an append in one write is not split by theirs
    let mut text = String::with_capacity(lines.iter().map(|l| l.len() + 1).sum());
    for l in lines {
        text.push_str(l);
        text.push('\n');
    }
    if let Ok(mut f) = std::fs::OpenOptions::new().create(true).append(true).open(p) {
        use std::io::Write;
        let _ = f.write_all(text.as_bytes());
    }
}

/// Writes the lines held back during a move that did not commit (the data folder is free again).
pub fn flush_held_log() {
    let _writing = crate::state::writing();
    let lines = std::mem::take(&mut *HELD_LOG.lock().unwrap_or_else(|e| e.into_inner()));
    if lines.is_empty() {
        return;
    }
    match crate::state::dirs() {
        Ok(d) => append_log(&d, &lines),
        Err(_) => lines.iter().for_each(|l| eprintln!("{l}")),
    }
}

/// Forgets the lines held back (a move that committed: the old folder's log stays as the move copied it).
pub fn drop_held_log() {
    for l in std::mem::take(&mut *HELD_LOG.lock().unwrap_or_else(|e| e.into_inner())) {
        eprintln!("{l}");
    }
}

/// Game-art problems (the UI only toasts them).
fn art_log(msg: &str) {
    launcher_log("gameart", msg);
}

/// The editor's art, as one task ("Prepare game art"): extracts it from the client when it is missing or the game
/// changed since, then rebuilds the mod overlay when the mods changed. Nothing to do: the task ends at once.
fn extract_editor_task(app: &AppHandle) -> Result<super::TaskId, Error> {
    let d = crate::state::dirs()?;
    let dest = d.root.join("editor-assets");
    let game = art_game();
    let have_art = dest.join("icons").is_dir();
    let need_art = match &game {
        Some(g) => !have_art || kiln_manage::gameart::status(&dest, Some(&g.path)).current == Some(false),
        None if have_art => false,
        None => return Err(Error::not_found("No Enshrouded client found. Add it in Settings → Games.")),
    };
    if need_art {
        refuse_steam_updating(game.as_ref().unwrap())?;
    }
    Ok(spawn_task(app, "app_assets_import", "Preparing game art".into(), move |p| {
        let r = (|| {
            if need_art {
                let g = game.as_ref().unwrap();
                kiln_manage::gameart::extract_editor(&g.path, &dest, &Default::default(), g.build_id.clone(), p)?;
            }
            let inp = kiln_manage::gameart::modded::collect_inputs(&d, game.as_ref());
            if !kiln_manage::gameart::modded::current(&inp, &dest) {
                let info = kiln_manage::gameart::modded::build(&inp, &dest, p)?;
                for pr in info.problems.iter().take(10) {
                    art_log(&format!("mod items: {pr}"));
                }
            }
            to_value(assets_status()?)
        })();
        if let Err(e) = &r
            && e.code != ErrorCode::Canceled
        {
            art_log(&format!("editor art failed: {} {}", e.message, e.detail.as_ref().map(|d| d.to_string()).unwrap_or_default()));
        }
        r
    }))
}

/// The 3D character preview's art from the client ("Prepare character art"; FORMAT: docs/kiln/launcher/character-art.md).
/// Refused while Steam updates the game, while the game runs or a start of it is under way (Play pressed, Steam asked,
/// its process not there yet). It reads the whole archive, so nothing of that while playing: a game that starts after
/// this check stops it too ([`UntilGameStarts`]), whoever starts it (this launcher, Steam, the Deck's UI with the editor
/// closed). Stopped, it keeps the old art and ends as canceled; the launcher's GameArtAuto starts it again after the game.
fn extract_character_task(app: &AppHandle, game: kiln_manage::game::GameInstall) -> Result<super::TaskId, Error> {
    refuse_steam_updating(&game)?;
    crate::state::refuse_running(&game)?;
    if super::launch::refuse_pending(&game.id, super::launch::now_ms()).is_err() {
        return Err(Error::new(ErrorCode::GameRunning, "The game is starting. Character art is made after the game."));
    }
    let dest = crate::state::dirs()?.root.join("character-assets");
    Ok(spawn_task(app, "app_assets_import", "Preparing character art".into(), move |p| {
        let pending = || super::launch::refuse_pending(&game.id, super::launch::now_ms()).is_err();
        // a scan error here is no news (the check above read the process list), not a start
        let running = || matches!(kiln_manage::proc::find_game(&game), Ok(Some(_)));
        let mut watch = UntilGameStarts::new(p, &pending, &running);
        let r = kiln_manage::gameart::extract_character(&game.path, &dest, &Default::default(), game.build_id.clone(), &mut watch);
        let stopped = watch.game_started();
        let info = r
            .map_err(|e| if stopped && e.code == ErrorCode::Canceled { Error::new(ErrorCode::Canceled, GAME_STARTED) } else { e })
            .inspect_err(|e| {
                if stopped {
                    art_log("character art stopped: the game started (made again after the game)");
                } else if e.code != ErrorCode::Canceled {
                    art_log(&format!("character art failed: {} {}", e.message, e.detail.as_ref().map(|d| d.to_string()).unwrap_or_default()))
                }
            })?;
        for pr in info.problems.iter().take(10) {
            art_log(&format!("character art: {pr}"));
        }
        to_value(assets_status()?)
    }))
}

/// What a character extraction the game's start stopped ends with (canceled: the old art stays, it is made again later).
const GAME_STARTED: &str = "Stopped because the game started. Character art is made after the game.";
/// How often [`UntilGameStarts`] looks at the process list (a start this launcher makes is seen at once).
const GAME_SCAN_EVERY: Duration = Duration::from_secs(2);

/// A task's progress that also reads as canceled once the game starts: a start of it under way in this launcher
/// (`pending`, asked at every poll: a map look-up) or its process seen (`running`, a process-list scan, at most every
/// [`GAME_SCAN_EVERY`]). It stays so (a start never un-happens for the task). The extraction polls `canceled` between
/// its steps and every 100 ms in its parallel parts, so it stops within about that once a start is seen.
struct UntilGameStarts<'a> {
    inner: &'a mut dyn Progress,
    pending: &'a dyn Fn() -> bool,
    running: &'a dyn Fn() -> bool,
    next_scan: std::cell::Cell<Instant>,
    started: std::cell::Cell<bool>,
}

impl<'a> UntilGameStarts<'a> {
    fn new(inner: &'a mut dyn Progress, pending: &'a dyn Fn() -> bool, running: &'a dyn Fn() -> bool) -> Self {
        UntilGameStarts { inner, pending, running, next_scan: std::cell::Cell::new(Instant::now()), started: std::cell::Cell::new(false) }
    }

    /// Whether the game's start was seen (and so the work was told to stop).
    fn game_started(&self) -> bool {
        self.started.get()
    }
}

impl Progress for UntilGameStarts<'_> {
    fn report(&mut self, fraction: Option<f32>, message: &str) {
        self.inner.report(fraction, message)
    }

    fn stage(&mut self, id: &str) {
        self.inner.stage(id)
    }

    fn canceled(&self) -> bool {
        if self.inner.canceled() {
            return true;
        }
        if !self.started.get() {
            let now = Instant::now();
            let scan = now >= self.next_scan.get();
            if scan {
                self.next_scan.set(now + GAME_SCAN_EVERY);
            }
            if (self.pending)() || (scan && (self.running)()) {
                self.started.set(true);
            }
        }
        self.started.get()
    }
}

pub(crate) fn refuse_steam_updating(game: &kiln_manage::game::GameInstall) -> Result<(), Error> {
    let updating = game
        .library
        .as_deref()
        .and_then(|l| kiln_manage::steam::app_manifest(l, game.app_id).ok().flatten())
        .is_some_and(|m| m.updating);
    if updating {
        return Err(Error::new(ErrorCode::SteamUpdating, "Steam is updating the game. Try again when it is done."));
    }
    Ok(())
}

/// The admin map from the game, plus what the game does not give yet (markers, item-named icons, catalogs) from `extras`.
fn extract_map_task(app: &AppHandle, game: kiln_manage::game::GameInstall, extras: Option<std::path::PathBuf>) -> Result<super::TaskId, Error> {
    refuse_steam_updating(&game)?;
    let dest = crate::state::dirs()?.root.join("admin-assets");
    Ok(spawn_task(app, "app_assets_import", "Extracting map art".into(), move |p| {
        if let Some(ew) = &extras {
            p.report(Some(0.0), "Copying marker data");
            let map = ew.join("web/ext/map");
            if map.join("data").is_dir() {
                let to = dest.join("map/data");
                let tmp = to.with_extension("tmp-import");
                let _ = std::fs::remove_dir_all(&tmp);
                kiln_manage::util::copy_tree(&map.join("data"), &tmp)?;
                swap_in_dir(&tmp, &to)?;
            }
            // item-named marker icons (i-*, j-*, p-*); the game's g-* icons come from the extraction
            if let Ok(rd) = std::fs::read_dir(map.join("i")) {
                std::fs::create_dir_all(dest.join("map/i"))?;
                for e in rd.flatten() {
                    let n = e.file_name();
                    if !n.to_string_lossy().starts_with("g-") && e.path().is_file() {
                        std::fs::copy(e.path(), dest.join("map/i").join(&n))?;
                    }
                }
            }
            for f in ["creature-templates.json", "items.json"] {
                if ew.join("data").join(f).is_file() {
                    std::fs::create_dir_all(dest.join("data"))?;
                    std::fs::copy(ew.join("data").join(f), dest.join("data").join(f))?;
                }
            }
        }
        let mut info = kiln_manage::gameart::extract_map(&game.path, &dest, &Default::default(), game.build_id.clone(), p)
            .inspect_err(|e| art_log(&format!("map art failed: {} {}", e.message, e.detail.as_ref().map(|d| d.to_string()).unwrap_or_default())))?;
        if let Some(ew) = &extras {
            info.from = Some(format!("{} (markers, item icons, catalogs)", ew.display()));
            kiln_manage::gameart::write_source(&dest, &info)?;
        }
        to_value(assets_status()?)
    }))
}

/// Puts the folder `tmp` (a new copy beside it) in the place of the folder `to`. The old folder is moved aside first and
/// removed once the new one is in place: one that cannot be moved (a file of it in use) stays whole and the import fails,
/// where removing it first lost the files the removal reached before it stopped, and the rename then failed too.
fn swap_in_dir(tmp: &std::path::Path, to: &std::path::Path) -> std::io::Result<()> {
    let old = to.with_extension("tmp-old");
    let _ = std::fs::remove_dir_all(&old);
    let had = match std::fs::rename(to, &old) {
        Ok(()) => true,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => false,
        Err(e) => return Err(e),
    };
    if let Err(e) = std::fs::rename(tmp, to) {
        if had {
            let _ = std::fs::rename(&old, to);
        }
        return Err(e);
    }
    let _ = std::fs::remove_dir_all(&old);
    Ok(())
}

fn copy_assets_task(app: &AppHandle, kind: &str, from: std::path::PathBuf) -> Result<super::TaskId, Error> {
    if !from.is_dir() {
        return Err(Error::not_found(format!("{} is not a folder", from.display())));
    }
    let kind = kind.to_string();
    let title = if kind == "editor" { "Importing editor art" } else { "Importing map assets" };
    Ok(spawn_task(app, "app_assets_import", title.into(), move |p| {
        let d = crate::state::dirs()?;
        let (dest, parts): (std::path::PathBuf, Vec<(std::path::PathBuf, std::path::PathBuf)>) = if kind == "editor" {
            let dest = d.root.join("editor-assets");
            let src = if from.join("build-assets/game").is_dir() { from.join("build-assets/game") } else { from.clone() };
            (dest.clone(), kiln_manage::gameart::EDITOR_DIRS.iter().map(|x| (src.join(x), dest.join(x))).collect())
        } else {
            let dest = d.root.join("admin-assets");
            let map = from.join("web/ext/map");
            let mut v: Vec<_> = ["tiles", "gpu", "data", "i", "fonts"].iter().map(|x| (map.join(x), dest.join("map").join(x))).collect();
            v.extend(["creature-templates.json", "items.json"].iter().map(|x| (from.join("data").join(x), dest.join("data").join(x))));
            (dest, v)
        };
        let missing: Vec<String> = parts.iter().filter(|(s, _)| !s.exists()).map(|(s, _)| s.display().to_string()).collect();
        if missing.len() == parts.len() {
            return Err(Error::not_found(format!("nothing to import in {}", from.display())).with_detail(missing));
        }
        std::fs::create_dir_all(&dest)?;
        let n = parts.len() as f32;
        for (i, (src, to)) in parts.iter().enumerate() {
            if p.canceled() {
                return Err(Error::new(ErrorCode::Canceled, "Canceled."));
            }
            p.report(Some(i as f32 / n), &format!("copying {}", src.file_name().unwrap_or_default().to_string_lossy()));
            if src.is_dir() {
                let tmp = to.with_extension("tmp-import");
                let _ = std::fs::remove_dir_all(&tmp);
                kiln_manage::util::copy_tree(src, &tmp)?;
                swap_in_dir(&tmp, to)?;
            } else if src.is_file() {
                std::fs::create_dir_all(to.parent().unwrap())?;
                std::fs::copy(src, to)?;
            }
        }
        {
            // mark it as a copy (status: source "copy", current unknown)
            let info = kiln_manage::gameart::SourceInfo {
                format: 1,
                kind: kind.clone(),
                source: "copy".into(),
                recipe: None,
                game: None,
                from: Some(from.display().to_string()),
                counts: Default::default(),
                skipped: Default::default(),
                bytes: dir_bytes(&dest),
                extracted: kiln_manage::util::now_rfc3339(),
                seconds: None,
                tool: Some(format!("kiln-launcher {}", env!("CARGO_PKG_VERSION"))),
                problems: vec![],
            };
            kiln_manage::gameart::write_source(&dest, &info)?;
        }
        to_value(assets_status()?)
    }))
}

/// The flags that say how this launcher runs. Everything else a start is given is for that start only: a link, a file
/// to open, a check.
const RESTART_ARGS: [&str; 8] = ["--deck", "--desktop", crate::render::ARG_SOFTWARE, crate::render::ARG_GPU,
    crate::render::ARG_DMABUF, crate::render::ARG_NO_DMABUF, crate::sandbox::ARG_OFF, crate::sandbox::ARG_ON];

/// The program and the flags a restart keeps. Passing on all of them would open the first start's link again.
fn restart_args(args: Vec<OsString>) -> Vec<OsString> {
    args.into_iter().enumerate()
        .filter(|(i, a)| *i == 0 || a.to_str().is_some_and(|a| RESTART_ARGS.contains(&a)))
        .map(|(_, a)| a)
        .collect()
}

/// Tauri's record of how the launcher was started, with a restart's arguments only: its own restart and the Windows
/// installer of a self-update pass them on. Managed by the builder, so it stands instead of the one Tauri would make.
pub fn restart_env() -> tauri::Env {
    let mut env = tauri::Env::default();
    env.args_os = restart_args(std::mem::take(&mut env.args_os));
    env
}

#[cfg(all(test, windows))]
mod swap_tests {
    /// An import over a folder that cannot be moved (here a file of it is open without delete sharing, as a reader may
    /// hold a map tile) fails and leaves the folder whole: it lost the files a removal reached before it stopped.
    #[test]
    fn an_import_over_a_folder_in_use_leaves_it_whole() {
        use std::os::windows::fs::OpenOptionsExt;
        let d = std::env::temp_dir().join(format!("kiln-launcher-swap-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        let (to, tmp) = (d.join("data"), d.join("data.tmp-import"));
        std::fs::create_dir_all(&to).unwrap();
        std::fs::create_dir_all(&tmp).unwrap();
        let names: Vec<String> = (0..20).map(|i| format!("tile-{i:02}.json")).collect();
        for n in &names {
            std::fs::write(to.join(n), b"old").unwrap();
            std::fs::write(tmp.join(n), b"new").unwrap();
        }
        let held = std::fs::OpenOptions::new().read(true).share_mode(1).open(to.join("tile-10.json")).unwrap(); // FILE_SHARE_READ
        assert!(super::swap_in_dir(&tmp, &to).is_err());
        drop(held);
        let left: Vec<&String> = names.iter().filter(|n| std::fs::read(to.join(n)).ok().as_deref() != Some(b"old".as_slice())).collect();
        assert!(left.is_empty(), "files of the old folder lost or changed: {left:?}");
        // and once nothing holds it, the new copy goes in and nothing of the old one stays beside it
        assert!(super::swap_in_dir(&tmp, &to).is_ok());
        assert_eq!(std::fs::read(to.join("tile-10.json")).unwrap(), b"new");
        let beside: Vec<_> = std::fs::read_dir(&d).unwrap().flatten().map(|e| e.file_name()).collect();
        assert_eq!(beside, [std::ffi::OsString::from("data")]);
        let _ = std::fs::remove_dir_all(&d);
    }
}

#[cfg(test)]
mod restart_tests {
    use super::*;
    use tauri::Manager;

    fn args(list: &[&str]) -> Vec<OsString> {
        list.iter().map(OsString::from).collect()
    }

    #[test]
    fn a_restart_keeps_how_the_launcher_runs_and_nothing_it_was_asked_to_do_once() {
        for once in [&["--link", "kiln://crucible/H7QK-3MZP"][..], &["kiln://crucible/H7QK-3MZP"],
            &["--nxm", "nxm://enshrouded/mods/1/files/2"], &["nxm://enshrouded/mods/1/files/2"],
            &["--open-mod", "/home/p/glow.kiln"], &["/home/p/glow.kiln"], &["--selftest", "--out", "/tmp/x"], &["--mcp"]] {
            let start: Vec<&str> = ["kiln-launcher", "--deck"].into_iter().chain(once.iter().copied()).collect();
            assert_eq!(restart_args(args(&start)), args(&["kiln-launcher", "--deck"]), "{once:?}");
        }
        let flags = ["kiln-launcher", "--desktop", "--software-render", "--gpu-render", "--dmabuf", "--no-dmabuf",
            "--no-webkit-sandbox", "--webkit-sandbox"];
        assert_eq!(restart_args(args(&flags)), args(&flags));
        // the program stays whatever it is called
        assert_eq!(restart_args(args(&["/opt/Kiln Launcher/kiln-launcher"])), args(&["/opt/Kiln Launcher/kiln-launcher"]));
        assert_eq!(restart_args(Vec::new()), Vec::<OsString>::new());
    }

    #[test]
    fn tauri_restarts_with_the_record_the_builder_managed() {
        let mut env = restart_env();
        env.args_os = args(&["kiln-launcher", "--kept-by-the-builder"]);
        let app = tauri::test::mock_builder().manage(env).build(tauri::test::mock_context(tauri::test::noop_assets())).unwrap();
        assert_eq!(app.env().args_os, args(&["kiln-launcher", "--kept-by-the-builder"]));
    }
}

#[cfg(test)]
mod task_tests {
    use super::Task;
    use serde_json::json;

    #[test]
    fn task_stage_is_optional_and_serialized_when_set() {
        let old = json!({
            "id": "start-1", "kind": "server_start", "title": "Starting lab", "state": "running",
            "progress": null, "message": null, "started": "2026-11-22T00:00:00Z", "finished": null
        });
        let mut task: Task = serde_json::from_value(old.clone()).unwrap();
        assert_eq!(task.stage, None);
        assert_eq!(serde_json::to_value(&task).unwrap(), old);

        task.stage = Some("world".into());
        let event = serde_json::to_value(&task).unwrap();
        assert_eq!(event["stage"], "world");
        assert_eq!(serde_json::from_value::<Task>(event).unwrap().stage.as_deref(), Some("world"));
    }
}

#[cfg(test)]
mod locale_tests {
    use super::*;

    #[test]
    fn locale_files_are_read_by_tag_and_bad_ones_named() {
        let dir = std::env::temp_dir().join(format!("kiln-locales-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(read_locales(&dir).files, vec![], "a missing folder is no files");
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("zh-CN.json"), r#"{"settings": {"title": "设置"}}"#).unwrap();
        std::fs::write(dir.join("de.json"), "{}").unwrap();
        std::fs::write(dir.join("notes.txt"), "x").unwrap();
        std::fs::write(dir.join("Chinese.json"), "{}").unwrap();
        std::fs::write(dir.join("ja.json"), vec![b' '; (LOCALE_MAX_BYTES + 1) as usize]).unwrap();
        let got = read_locales(&dir);
        assert_eq!(got.files.iter().map(|f| f.tag.as_str()).collect::<Vec<_>>(), ["de", "zh-CN"]);
        assert!(got.files[1].text.contains("设置"));
        let bad: Vec<&str> = got.errors.iter().map(|e| e.file.as_str()).collect();
        assert_eq!(bad, ["Chinese.json", "ja.json"]);
        assert_eq!(locale_tag("es-419.json"), Some("es-419"));
        assert_eq!(locale_tag("pt-BR.json"), Some("pt-BR"));
        assert_eq!(locale_tag("../x.json"), None);
        assert_eq!(locale_tag("zh_CN.json"), None);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn the_language_setting_is_optional() {
        let s: LauncherSettings = serde_json::from_str(r#"{"savesKeep": 3}"#).unwrap();
        assert_eq!(s.language, None);
        assert!(!serde_json::to_string(&s).unwrap().contains("language"));
        let s: LauncherSettings = serde_json::from_str(r#"{"language": "zh-CN"}"#).unwrap();
        assert_eq!(s.language.as_deref(), Some("zh-CN"));
    }

    /// (0.2.0-dev.32.9) A settings file from before the tray: closing still quits, notifications are on.
    #[test]
    fn the_tray_is_off_and_notifications_on_unless_the_player_says_otherwise() {
        let s: LauncherSettings = serde_json::from_str(r#"{"savesKeep": 3}"#).unwrap();
        assert!(!s.tray_on_close);
        assert!(s.desktop_notifications);
        let d = LauncherSettings::default();
        assert!(!d.tray_on_close && d.desktop_notifications);
        let s: LauncherSettings = serde_json::from_str(r#"{"trayOnClose": true, "desktopNotifications": false}"#).unwrap();
        assert!(s.tray_on_close && !s.desktop_notifications);
        let back = serde_json::to_value(&s).unwrap();
        assert_eq!((back["trayOnClose"].as_bool(), back["desktopNotifications"].as_bool()), (Some(true), Some(false)));
    }

    /// (0.2.0-dev.33.2) "Back up saves before Play when mods change": on in a file from before it and by default (the
    /// copies Play has always made); a save writes the player's choice under `backUpSaves` and the next read keeps it.
    #[test]
    fn the_play_backup_is_on_unless_the_player_turns_it_off() {
        let s: LauncherSettings = serde_json::from_str(r#"{"savesKeep": 3}"#).unwrap();
        assert!(s.back_up_saves && LauncherSettings::default().back_up_saves);
        let off: LauncherSettings = serde_json::from_str(r#"{"savesKeep": 3, "backUpSaves": false}"#).unwrap();
        assert!(!off.back_up_saves);
        let back = serde_json::to_value(&off).unwrap();
        assert_eq!(back["backUpSaves"].as_bool(), Some(false));
        let again: LauncherSettings = serde_json::from_value(back).unwrap();
        assert!(!again.back_up_saves);
        // the number of copies kept is its own setting
        assert_eq!(again.saves_keep, 3);
    }

    /// (0.2.0-dev.32.17) "Remove replaced versions": off in a file from before it and by default; a save writes it under
    /// the key kiln-manage reads at an update (kiln_manage::replaced::SETTING), and the next read keeps it.
    #[test]
    fn remove_replaced_versions_is_off_until_turned_on_and_a_save_keeps_it_for_the_updates() {
        let s: LauncherSettings = serde_json::from_str(r#"{"savesKeep": 3, "keepVersions": 0}"#).unwrap();
        assert!(!s.remove_replaced_versions && !LauncherSettings::default().remove_replaced_versions);
        let dir = std::env::temp_dir().join(format!("kiln-remove-replaced-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let dirs = kiln_manage::paths::DataDirs::at(dir.clone());
        kiln_manage::util::write_json_atomic(&dirs.settings(), &s).unwrap();
        assert!(!kiln_manage::replaced::enabled(&dirs));
        let on = LauncherSettings { remove_replaced_versions: true, ..s };
        kiln_manage::util::write_json_atomic(&dirs.settings(), &on).unwrap();
        assert!(kiln_manage::replaced::enabled(&dirs));
        let back: LauncherSettings = serde_json::from_slice(&std::fs::read(dirs.settings()).unwrap()).unwrap();
        assert!(back.remove_replaced_versions && back.keep_versions == 0);
        assert_eq!(serde_json::to_value(&back).unwrap()[kiln_manage::replaced::SETTING], serde_json::json!(true));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// (0.2.0-dev.33.1) "Tabs": a file from before has no choices (the page's defaults apply), a save keeps the player's
    /// choices as written, none leaves the key out, and a hand-edited value that is not true or false is dropped
    /// without the rest of the file failing to read.
    #[test]
    fn tab_choices_are_kept_as_the_player_made_them_and_a_bad_one_never_breaks_the_file() {
        let old: LauncherSettings = serde_json::from_str(r#"{"savesKeep": 3}"#).unwrap();
        assert!(old.nav_tabs.is_empty() && LauncherSettings::default().nav_tabs.is_empty());
        assert!(serde_json::to_value(&old).unwrap().get("navTabs").is_none());
        let s: LauncherSettings = serde_json::from_str(r#"{"navTabs": {"runtime": true, "logs": false}}"#).unwrap();
        assert_eq!(s.nav_tabs.get("runtime"), Some(&true));
        assert_eq!(s.nav_tabs.get("logs"), Some(&false));
        assert_eq!(serde_json::to_value(&s).unwrap()["navTabs"], serde_json::json!({"logs": false, "runtime": true}));
        let odd: LauncherSettings = serde_json::from_str(r#"{"savesKeep": 4, "navTabs": {"runtime": "yes", "saves": false, "x": 1}}"#).unwrap();
        assert_eq!(odd.saves_keep, 4);
        assert_eq!(odd.nav_tabs.into_iter().collect::<Vec<_>>(), vec![("saves".to_string(), false)]);
        let none: LauncherSettings = serde_json::from_str(r#"{"navTabs": ["runtime"]}"#).unwrap();
        assert!(none.nav_tabs.is_empty());
        let null: LauncherSettings = serde_json::from_str(r#"{"navTabs": null}"#).unwrap();
        assert!(null.nav_tabs.is_empty());
    }

    #[test]
    fn new_look_is_omitted_while_unset_and_an_explicit_false_is_kept() {
        // never chose: nothing is written, so the release's default (Hearth Dusk) applies
        let def = LauncherSettings::default();
        assert!(def.animated_fire);
        assert_eq!((def.new_look, def.hearth_motion, def.new_look_intro_seen), (None, None, false));
        let raw = serde_json::to_value(&def).unwrap();
        for key in ["newLook", "hearthMotion", "newLookIntroSeen", "newLookWebgl"] {
            assert!(raw.get(key).is_none(), "{key} is left out while unset");
        }
        let old: LauncherSettings = serde_json::from_str(r#"{"savesKeep": 3}"#).unwrap();
        assert!(old.animated_fire && old.new_look.is_none() && old.hearth_motion.is_none() && !old.new_look_intro_seen);
        let null: LauncherSettings = serde_json::from_str(r#"{"newLook": null, "hearthMotion": null}"#).unwrap();
        assert_eq!((null.new_look, null.hearth_motion), (None, None));

        // an explicit Classic is written and read back as Classic (a bool left out while false could not say it)
        let classic: LauncherSettings = serde_json::from_str(r#"{"newLook": false}"#).unwrap();
        assert_eq!(classic.new_look, Some(false));
        let back = serde_json::to_value(&classic).unwrap();
        assert_eq!(back["newLook"], serde_json::json!(false));
        let again: LauncherSettings = serde_json::from_value(back).unwrap();
        assert_eq!(again.new_look, Some(false));

        // an explicit Hearth Dusk, motion off and the welcome card answered
        let hd: LauncherSettings = serde_json::from_str(r#"{"newLook": true, "hearthMotion": false, "newLookIntroSeen": true}"#).unwrap();
        let v = serde_json::to_value(&hd).unwrap();
        assert_eq!((&v["newLook"], &v["hearthMotion"], &v["newLookIntroSeen"]), (&serde_json::json!(true), &serde_json::json!(false), &serde_json::json!(true)));
    }

    #[test]
    fn the_preview_webgl_switch_becomes_animated_hearth_and_is_never_written() {
        // a tester's file from the Hearth Dusk preview: WebGL on reads as Animated hearth on
        let preview: LauncherSettings = serde_json::from_str(r#"{"newLook": true, "newLookWebgl": true}"#).unwrap();
        assert!(preview.new_look_webgl);
        assert!(serde_json::to_value(&preview).unwrap().get("newLookWebgl").is_none(), "read only, never written");
        let m = preview.migrate_look();
        assert_eq!((m.new_look, m.hearth_motion, m.new_look_webgl), (Some(true), Some(true), false));
        let v = serde_json::to_value(&m).unwrap();
        assert_eq!(v["hearthMotion"], serde_json::json!(true));
        assert!(v.get("newLookWebgl").is_none());
        // a choice the player made since wins over the old switch
        let chose: LauncherSettings = serde_json::from_str(r#"{"newLookWebgl": true, "hearthMotion": false}"#).unwrap();
        assert_eq!(chose.migrate_look().hearth_motion, Some(false));
        // WebGL off (or absent) leaves Animated hearth to its default
        let off: LauncherSettings = serde_json::from_str(r#"{"newLookWebgl": false}"#).unwrap();
        assert_eq!(off.migrate_look().hearth_motion, None);
    }
}

#[cfg(test)]
mod character_task_tests {
    use super::{Progress, UntilGameStarts};
    use std::cell::Cell;
    use std::time::Instant;

    struct Inner(bool);
    impl Progress for Inner {
        fn report(&mut self, _fraction: Option<f32>, _message: &str) {}
        fn canceled(&self) -> bool {
            self.0
        }
    }

    /// The character extraction stops when the game starts after its own check: a start under way in this launcher at
    /// once, the game's process at the next scan (at most every 2 s); either stays seen. The player's Cancel still works
    /// and is not taken for a start.
    #[test]
    fn the_character_extraction_stops_when_the_game_starts() {
        let (pending, running, scans) = (Cell::new(false), Cell::new(false), Cell::new(0));
        let is_pending = || pending.get();
        let is_running = || { scans.set(scans.get() + 1); running.get() };
        let mut inner = Inner(false);
        let w = UntilGameStarts::new(&mut inner, &is_pending, &is_running);
        assert!(!w.canceled());
        assert!(!w.canceled());
        assert_eq!(scans.get(), 1, "one process scan per interval, however often the work polls");
        // the game's process: seen at the next scan, not before
        running.set(true);
        assert!(!w.canceled());
        w.next_scan.set(Instant::now());
        assert!(w.canceled() && w.game_started());
        running.set(false);
        assert!(w.canceled(), "a start seen stays seen");

        // a start under way in this launcher (Play pressed, the process not there yet): at once, no scan needed
        let mut inner = Inner(false);
        let w = UntilGameStarts::new(&mut inner, &is_pending, &is_running);
        assert!(!w.canceled());
        pending.set(true);
        assert!(w.canceled() && w.game_started());
        pending.set(false);
        assert!(w.canceled());

        // the player's Cancel: canceled, but no game start
        let mut inner = Inner(true);
        let w = UntilGameStarts::new(&mut inner, &is_pending, &is_running);
        assert!(w.canceled() && !w.game_started());
    }
}
