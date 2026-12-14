//! Host backends (control-port.md sections 2.2, 8 and 9): the `host.*` ops of a real server.
//!
//! [`Host`] is the [`HostOps`] the daemon serves. It holds what every backend shares: the tasks ([`super::tasks`]),
//! the log followers ([`super::logs`]), the state watch (polled from the backend every second), the countdowns and the
//! restart through Kiln.Admin ([`super::relay`]), and the ops on `enshrouded_server.json` and `kiln/config`
//! ([`super::ops`]). A [`Backend`] does the rest its own way:
//! - [`docker::Docker`]: the image's manager over `/data/state/manager.sock` (one JSON line each way) and
//!   `manager-state.json`;
//! - [`kilnctl::Kilnctl`]: `systemctl --user` or `kilnctl`, and kiln-manage's local server code for mods and backups.

pub mod docker;
pub mod kilnctl;
pub mod local;

pub use local::Consent;

use super::logs::{Followers, LogFile};
use super::tasks::{TaskEnd, TaskHandle, Tasks};
use super::{BoxFut, Caller, HostOps, HostSnapshot, OpCtx, OpError, OpResult, Relay, Subscription, files::UploadFile};
use crate::control::proto::{Area, HostState, code};
use serde_json::{Map, Value, json};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio::sync::watch;

/// A countdown or a restart's notice may say at most this much besides the time (Kiln.Admin's `message`).
pub const MAX_MESSAGE: usize = 200;
/// The longest countdown (Kiln.Admin's `server_restart` takes 0 to 3600 s).
pub const MAX_SECONDS: u64 = 3600;
/// A restore while the game runs counts down this long unless the caller says otherwise.
pub const RESTORE_SECONDS: u64 = 60;
/// How long a restart waits for the game to come back.
pub const RESTART_BACK_WITHIN: Duration = Duration::from_secs(15 * 60);

/// The state a backend reads (`manager-state.json`, systemd, kilnctl).
#[derive(Debug, Clone, PartialEq)]
pub struct HostInfo {
    pub snapshot: HostSnapshot,
    /// What the host is doing now (the manager's own task: an update, a backup), with its stage and a line.
    pub task: Option<String>,
    pub stage: Option<String>,
    pub message: Option<String>,
    /// How the game ended last (`{code, at, ...}`), as the host knows it.
    pub last_exit: Value,
}

impl HostInfo {
    pub fn new(state: HostState) -> HostInfo {
        HostInfo { snapshot: HostSnapshot::new(state), task: None, stage: None, message: None, last_exit: Value::Null }
    }
}

/// Who owns a file in `kiln/config` (section 8): `origin` (`folder`: `/data/config` has the source, `server`), whether
/// it may change, and where its source is (written first).
#[derive(Debug, Clone, PartialEq)]
pub struct ConfigOwner {
    pub origin: String,
    pub changeable: bool,
    pub why: Option<String>,
    /// The source's area root and its path in it (Docker: `/data/config` and the file).
    pub src: Option<(PathBuf, String)>,
}

impl ConfigOwner {
    pub fn server() -> ConfigOwner {
        ConfigOwner { origin: "server".into(), changeable: true, why: None, src: None }
    }
}

/// What differs between Docker and a kilnctl host. Long calls are async; nothing here holds a lock across an await.
pub trait Backend: Send + Sync + 'static {
    /// `docker` or `kilnctl`.
    fn kind(&self) -> &'static str;
    /// The game's folder (`enshrouded_server.exe`, `enshrouded_server.json`, `kiln/`).
    fn server_dir(&self) -> &Path;
    /// The Wine prefix (drive letters in the game's paths).
    fn prefix(&self) -> Option<&Path>;
    /// Kiln.Admin's folder for the server as it booted (the relay's [`super::relay::Locate`]).
    fn admin_dir(&self) -> PathBuf {
        crate::admin::discover::live_admin_dir_in(self.server_dir(), self.prefix())
    }
    /// A log folder's file (`game`, `kiln`, `manager`, `run`).
    fn log_file(&self, folder: &str) -> Option<LogFile>;
    /// An area's folder (section 6); `None`: no such area here.
    fn area_root(&self, area: Area, sub: Option<&str>) -> Option<PathBuf>;
    /// The state now; polled every second.
    fn poll(&self) -> BoxFut<'_, HostInfo>;
    /// Starts the game (clears a hold).
    fn start(&self, by: String) -> BoxFut<'_, OpResult>;
    /// Stops the game with its save and holds it stopped.
    fn stop(&self, by: String) -> BoxFut<'_, OpResult>;
    /// A restart while the game is down (or Kiln.Admin cannot be reached): stop if needed, then start.
    fn restart_down(&self, by: String) -> BoxFut<'_, OpResult>;
    /// Kiln and the game (`dryRun`: only say what it would do).
    fn update(&self, dry_run: bool, by: String) -> BoxFut<'_, TaskEnd>;
    /// `host.backups`: newest first, `{name, at, reason, gameBuild, kiln, bytes, sha256}`.
    fn backups(&self) -> std::result::Result<Vec<Value>, OpError>;
    fn backup_create(&self, reason: String, by: String) -> BoxFut<'_, OpResult>;
    /// Safety backup, stop, restore, start (the countdown is the [`Host`]'s, before this).
    fn backup_restore(&self, name: String, by: String) -> BoxFut<'_, OpResult>;
    /// An uploaded archive, checked, then listed.
    fn backup_import(&self, ctx: OpCtx, upload: UploadFile, name: Option<String>) -> BoxFut<'_, OpResult>;
    fn backup_delete(&self, name: String) -> BoxFut<'_, OpResult>;
    /// `host.mods`: `{mods: [{unit, id, name, version, kind, enabled, origin, changeable, why?, sha256, bytes}]}`.
    fn mods(&self) -> BoxFut<'_, OpResult>;
    fn mods_add(&self, ctx: OpCtx, upload: UploadFile, name: String, consent: Consent, by: String) -> BoxFut<'_, OpResult>;
    fn mods_remove(&self, unit: String, consent: Consent, by: String) -> BoxFut<'_, OpResult>;
    fn mods_set_enabled(&self, unit: String, on: bool, consent: Consent, by: String) -> BoxFut<'_, OpResult>;
    fn mods_removed(&self) -> BoxFut<'_, OpResult>;
    fn mods_put_back(&self, name: String, by: String) -> BoxFut<'_, OpResult>;
    /// `SERVER_CONFIG_MODE` (`merge`, `env`, `file`; kilnctl: `file`) and the settings the host's environment sets.
    fn settings_locks(&self) -> BoxFut<'_, std::result::Result<(String, Vec<String>), OpError>>;
    /// Folders besides the server's whose `enshrouded_server.json` a settings change writes first, for a mode (Docker's
    /// `file` mode: `/data/config`, which wins at every start). Empty: only the server's own file.
    fn settings_sources(&self, mode: &str) -> Vec<PathBuf> {
        let _ = mode;
        Vec::new()
    }
    /// Who owns `kiln/config/<file>`.
    fn config_owner(&self, file: String) -> BoxFut<'_, std::result::Result<ConfigOwner, OpError>>;
    /// `host.status.image` (Docker: the image's tag and Kiln).
    fn image(&self) -> Value {
        Value::Null
    }
}

/// The daemon's [`HostOps`] over a [`Backend`].
pub struct Host<B: Backend> {
    pub(crate) b: Arc<B>,
    pub(crate) tasks: Arc<Tasks>,
    logs: Arc<Followers>,
    relay: Option<Arc<dyn Relay>>,
    state: watch::Sender<HostSnapshot>,
    info: Arc<Mutex<HostInfo>>,
    poller: tokio::task::JoinHandle<()>,
}

impl<B: Backend> Drop for Host<B> {
    fn drop(&mut self) {
        self.poller.abort();
    }
}

impl<B: Backend> Host<B> {
    /// A host on the current runtime; its state is polled every `every` (1 s in the daemon).
    pub fn new(b: Arc<B>, relay: Option<Arc<dyn Relay>>, every: Duration) -> Arc<Host<B>> {
        let find = {
            let b = b.clone();
            Arc::new(move |folder: &str| b.log_file(folder)) as super::logs::FindLog
        };
        let state = watch::channel(HostSnapshot::new(HostState::Stopped)).0;
        let info = Arc::new(Mutex::new(HostInfo::new(HostState::Stopped)));
        let poller = tokio::spawn(poll_loop(b.clone(), state.clone(), info.clone(), every));
        Arc::new(Host { b, tasks: Tasks::new(), logs: Followers::new(find), relay, state, info, poller })
    }

    pub fn backend(&self) -> &Arc<B> {
        &self.b
    }

    pub fn tasks(&self) -> &Arc<Tasks> {
        &self.tasks
    }

    fn game_up(&self) -> bool {
        self.relay.as_ref().is_some_and(|r| r.upstream().borrow().is_some())
    }

    fn info(&self) -> HostInfo {
        self.info.lock().unwrap_or_else(|e| e.into_inner()).clone()
    }

    fn status(&self) -> Value {
        let i = self.info();
        let up = self.relay.as_ref().and_then(|r| r.upstream().borrow().clone());
        let build = read_build(self.b.server_dir());
        json!({
            "kind": self.b.kind(),
            "state": i.snapshot.state, "since": i.snapshot.since, "held": i.snapshot.held, "heldBy": i.snapshot.held_by,
            "game": {"up": up.is_some(), "build": build, "kiln": up.as_ref().and_then(|u| u.kiln.clone()), "players": Value::Null},
            "image": self.b.image(),
            "task": i.task, "stage": i.stage, "message": i.message,
            "lastExit": i.last_exit,
        })
    }

    fn running(&self) -> bool {
        matches!(self.info().snapshot.state, HostState::Running | HostState::Starting | HostState::Stopping | HostState::Updating) || self.game_up()
    }
}

/// The Steam build of the game in the server folder (`steamapps/appmanifest_2278520.acf`), if known.
pub fn read_build(server: &Path) -> Option<String> {
    let text = std::fs::read_to_string(server.join("steamapps").join("appmanifest_2278520.acf")).ok()?;
    let line = text.lines().find(|l| l.trim_start().starts_with("\"buildid\""))?;
    let v = line.split('"').nth(3)?;
    (v.len() <= 20 && v.bytes().all(|b| b.is_ascii_digit())).then(|| v.to_string())
}

async fn poll_loop<B: Backend>(b: Arc<B>, state: watch::Sender<HostSnapshot>, info: Arc<Mutex<HostInfo>>, every: Duration) {
    let mut tick = tokio::time::interval(every);
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    loop {
        tick.tick().await;
        let now = b.poll().await;
        state.send_if_modified(|s| {
            let changed = s.state != now.snapshot.state || s.held != now.snapshot.held || s.held_by != now.snapshot.held_by;
            if changed {
                *s = now.snapshot.clone();
            }
            changed
        });
        *info.lock().unwrap_or_else(|e| e.into_inner()) = now;
    }
}

// ---------------------------------------------------------------------------------------------------------------
// Arguments

/// A file or folder name a client gives (an upload's name, a backup's, a mod backup's): one path part, without `/`,
/// by the jail's rules. `jail::check_component` alone takes a part already split on `/`.
pub fn check_name(name: &str) -> std::result::Result<(), OpError> {
    if name.contains('/') {
        return Err(OpError::new(code::INVALID_ARGUMENT, format!("{name:?}: a name, without folders")));
    }
    crate::control::jail::check_component(name).map_err(OpError::from)
}

pub(crate) fn arg_str<'a>(args: &'a Map<String, Value>, k: &str) -> std::result::Result<&'a str, OpError> {
    args.get(k).and_then(Value::as_str).filter(|s| !s.is_empty()).ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, format!("{k} is required (a string)")))
}

pub(crate) fn opt_str(args: &Map<String, Value>, k: &str) -> std::result::Result<Option<String>, OpError> {
    match args.get(k) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(s)) => Ok(Some(s.clone())),
        Some(_) => Err(OpError::new(code::INVALID_ARGUMENT, format!("{k} is a string"))),
    }
}

fn arg_seconds(args: &Map<String, Value>) -> std::result::Result<Option<u64>, OpError> {
    match args.get("seconds") {
        None | Some(Value::Null) => Ok(None),
        Some(v) => v.as_u64().filter(|s| *s <= MAX_SECONDS).map(Some).ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, "seconds is a whole number from 0 to 3600")),
    }
}

fn arg_message(args: &Map<String, Value>) -> std::result::Result<Option<String>, OpError> {
    match opt_str(args, "message")? {
        Some(m) if m.contains(['\n', '\r']) || m.chars().count() > MAX_MESSAGE => Err(OpError::new(code::INVALID_ARGUMENT, "message is one line of at most 200 characters")),
        m => Ok(m.filter(|m| !m.trim().is_empty())),
    }
}

fn arg_bool(args: &Map<String, Value>, k: &str) -> std::result::Result<bool, OpError> {
    match args.get(k) {
        None | Some(Value::Null) => Ok(false),
        Some(Value::Bool(b)) => Ok(*b),
        Some(_) => Err(OpError::new(code::INVALID_ARGUMENT, format!("{k} is true or false"))),
    }
}

// ---------------------------------------------------------------------------------------------------------------
// Countdowns and the restart through Kiln.Admin

/// `10 minutes`, `1 minute`, `30 seconds`.
pub fn spoken(seconds: u64) -> String {
    match seconds {
        s if s >= 60 && s % 60 == 0 => {
            let m = s / 60;
            if m == 1 { "1 minute".into() } else { format!("{m} minutes") }
        }
        1 => "1 second".into(),
        s => format!("{s} seconds"),
    }
}

/// The notices of a countdown, as Kiln.Admin's restart sends them: at the request, then at 10, 5 and 2 minutes, 1
/// minute, 30 and 10 seconds and every second from 5 (only the marks below the delay).
pub fn marks(seconds: u64) -> Vec<u64> {
    [600, 300, 120, 60, 30, 10, 5, 4, 3, 2, 1].into_iter().filter(|m| *m < seconds).collect()
}

/// Counts down in the game's chat (KAP `broadcast`) and waits. Notices that fail (an older Kiln without `broadcast`)
/// are skipped; the wait is the same.
pub async fn countdown(relay: &Arc<dyn Relay>, caller: &Caller, task: &TaskHandle, seconds: u64, message: Option<&str>, what: &str) {
    if seconds == 0 {
        return;
    }
    let say = |left: u64, first: bool| {
        let mut text = format!("The server {what} in {}.", spoken(left));
        if let Some(m) = message.filter(|_| first || left >= 60) {
            text.push(' ');
            text.push_str(m);
        }
        let mut args = Map::new();
        args.insert("text".into(), json!(text));
        relay.call(caller.clone(), "broadcast".into(), args)
    };
    let start = tokio::time::Instant::now();
    task.stage("countdown", Some(0.0), Some(&format!("{} left", spoken(seconds))));
    let _ = say(seconds, true).await;
    for m in marks(seconds) {
        tokio::time::sleep_until(start + Duration::from_secs(seconds - m)).await;
        task.stage("countdown", Some((seconds - m) as f64 / seconds as f64), Some(&format!("{} left", spoken(m))));
        let _ = say(m, false).await;
    }
    tokio::time::sleep_until(start + Duration::from_secs(seconds)).await;
}

/// Waits until the relay's upstream is something else than `epoch` (`None`: down) for at most `within`.
async fn wait_upstream(relay: &Arc<dyn Relay>, within: Duration, done: impl Fn(Option<u64>) -> bool) -> bool {
    let mut rx = relay.upstream();
    let end = tokio::time::Instant::now() + within;
    loop {
        let now = rx.borrow_and_update().as_ref().map(|u| u.epoch);
        if done(now) {
            return true;
        }
        match tokio::time::timeout_at(end, rx.changed()).await {
            Ok(Ok(())) => {}
            _ => return false,
        }
    }
}

// ---------------------------------------------------------------------------------------------------------------
// HostOps

impl<B: Backend> HostOps for Host<B> {
    fn kind(&self) -> &str {
        self.b.kind()
    }

    fn state(&self) -> watch::Receiver<HostSnapshot> {
        self.state.subscribe()
    }

    fn call(&self, ctx: OpCtx, caller: Caller, op: String, args: Map<String, Value>) -> BoxFut<'_, OpResult> {
        Box::pin(async move { self.dispatch(ctx, caller, op, args).await })
    }

    fn area_root(&self, area: Area, sub: Option<&str>) -> Option<PathBuf> {
        self.b.area_root(area, sub)
    }

    fn save_dir(&self) -> Option<PathBuf> {
        let cfg = crate::server::game::read_config(&self.b.server_dir().join(crate::server::game::CONFIG)).ok()?;
        let prefix = self.b.prefix().map(Path::to_path_buf).unwrap_or_default();
        Some(crate::server::game::host_path(self.b.server_dir(), &prefix, &cfg.save_dir))
    }

    fn subscribe(&self, topic: &str) -> Option<Subscription> {
        match topic {
            "host.tasks" => Some(self.tasks.subscribe()),
            t => {
                let folder = t.strip_prefix("host.log.")?;
                self.b.log_file(folder)?;
                Some(self.logs.subscribe(folder))
            }
        }
    }
}

impl<B: Backend> Host<B> {
    async fn dispatch(&self, ctx: OpCtx, caller: Caller, op: String, args: Map<String, Value>) -> OpResult {
        let by = caller.by();
        let who = by.clone();
        let b = self.b.clone();
        match op.as_str() {
            "host.status" => Ok(self.status()),
            "host.tasks" => Ok(self.tasks.list()),
            "host.task_get" => {
                let id = arg_str(&args, "id")?;
                self.tasks.get(id).ok_or_else(|| OpError::new(code::NOT_FOUND, format!("no task {id:?}")))
            }
            "host.logs" => {
                let folder = arg_str(&args, "file")?.to_string();
                let lines = match args.get("lines") {
                    None | Some(Value::Null) => None,
                    Some(v) => Some(v.as_u64().filter(|n| *n >= 1).ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, "lines is a whole number from 1"))?),
                };
                let find = self.logs.find().clone();
                tokio::task::spawn_blocking(move || super::logs::tail(&find, &folder, lines))
                    .await
                    .map_err(|_| OpError::new(code::INTERNAL, "reading the log failed"))?
            }
            "host.start" => {
                if self.running() {
                    return Err(OpError::new(code::REFUSED, "the server is running already"));
                }
                let id = self.tasks.start("host.start", &who, true, move |t| async move {
                    t.stage("starting", Some(0.1), Some("starting the server"));
                    b.start(by).await.into()
                })?;
                Ok(json!({"task": id}))
            }
            "host.stop" => {
                let st = self.info().snapshot.state;
                if matches!(st, HostState::Stopped | HostState::Held) && !self.game_up() {
                    return Err(OpError::new(code::REFUSED, "the server is not running"));
                }
                let seconds = arg_seconds(&args)?.unwrap_or(0);
                let message = arg_message(&args)?;
                let relay = self.relay.clone().filter(|_| self.game_up());
                let id = self.tasks.start("host.stop", &who, true, move |t| async move {
                    if let Some(r) = &relay {
                        countdown(r, &caller, &t, seconds, message.as_deref(), "stops").await;
                    }
                    t.stage("stopping", Some(0.8), Some("saving the world and stopping"));
                    b.stop(by).await.into()
                })?;
                Ok(json!({"task": id}))
            }
            "host.restart" => {
                let seconds = arg_seconds(&args)?;
                let message = arg_message(&args)?;
                let up = self.game_up();
                let me = HostRef { b: self.b.clone(), relay: self.relay.clone(), info: self.info.clone() };
                let id = self.tasks.start("host.restart", &who, true, move |t| async move {
                    if up {
                        me.restart_up(caller, t, seconds, message).await
                    } else {
                        t.stage("restarting", Some(0.3), Some("stopping and starting the server"));
                        me.b.restart_down(by).await.into()
                    }
                })?;
                Ok(json!({"task": id}))
            }
            "host.update" => {
                let dry = arg_bool(&args, "dryRun")?;
                let id = self.tasks.start("host.update", &who, true, move |t| async move {
                    t.stage("update", Some(0.1), Some(if dry { "checking for updates" } else { "updating Kiln and the game" }));
                    b.update(dry, by).await
                })?;
                Ok(json!({"task": id}))
            }
            "host.backups" => {
                let b2 = b.clone();
                let list = tokio::task::spawn_blocking(move || b2.backups()).await.map_err(|_| OpError::new(code::INTERNAL, "listing backups failed"))??;
                Ok(json!({"backups": list}))
            }
            "host.backup_create" => {
                let reason = opt_str(&args, "reason")?.unwrap_or_else(|| "manual".into());
                if reason.chars().count() > 64 || reason.contains(['\n', '\r']) {
                    return Err(OpError::new(code::INVALID_ARGUMENT, "reason is one line of at most 64 characters"));
                }
                let id = self.tasks.start("host.backup_create", &who, true, move |t| async move {
                    t.stage("backup", Some(0.1), Some("making a backup"));
                    b.backup_create(reason, by).await.into()
                })?;
                Ok(json!({"task": id}))
            }
            "host.backup_restore" => {
                let name = arg_str(&args, "name")?.to_string();
                let b2 = b.clone();
                let known = tokio::task::spawn_blocking(move || b2.backups()).await.map_err(|_| OpError::new(code::INTERNAL, "listing backups failed"))??;
                if !known.iter().any(|k| k["name"].as_str() == Some(name.as_str())) {
                    return Err(OpError::new(code::NOT_FOUND, format!("no backup {name:?}")));
                }
                let up = self.game_up();
                let seconds = arg_seconds(&args)?.unwrap_or(if up { RESTORE_SECONDS } else { 0 });
                let message = arg_message(&args)?;
                let relay = self.relay.clone().filter(|_| up);
                let id = self.tasks.start("host.backup_restore", &who, true, move |t| async move {
                    if let Some(r) = &relay {
                        countdown(r, &caller, &t, seconds, message.as_deref().or(Some("A backup is being restored.")), "stops").await;
                    }
                    t.stage("restore", Some(0.5), Some("safety backup, stop, restore, start"));
                    b.backup_restore(name, by).await.into()
                })?;
                Ok(json!({"task": id}))
            }
            "host.backup_import" => {
                let up = ctx.take_upload(&caller, arg_str(&args, "upload")?)?;
                let name = opt_str(&args, "name")?;
                b.backup_import(ctx, up, name).await
            }
            "host.backup_delete" => b.backup_delete(arg_str(&args, "name")?.to_string()).await,
            "host.mods" => b.mods().await,
            "host.mods_add" => {
                let up = ctx.take_upload(&caller, arg_str(&args, "upload")?)?;
                let name = match opt_str(&args, "name")? {
                    Some(n) => n,
                    None => return Err(OpError::new(code::INVALID_ARGUMENT, "name is required (the file's name, with its extension)")),
                };
                check_name(&name)?;
                let consent = Consent::from_args(&args)?;
                let id = self.tasks.start("host.mods_add", &who, false, move |t| async move {
                    t.stage("add", Some(0.2), Some(&format!("adding {name}")));
                    b.mods_add(ctx, up, name, consent, by).await.into()
                })?;
                Ok(json!({"task": id}))
            }
            "host.mods_remove" => b.mods_remove(arg_str(&args, "unit")?.to_string(), Consent::from_args(&args)?, by).await,
            "host.mods_set_enabled" => {
                let on = match args.get("on") {
                    Some(Value::Bool(v)) => *v,
                    _ => return Err(OpError::new(code::INVALID_ARGUMENT, "on is true or false")),
                };
                b.mods_set_enabled(arg_str(&args, "unit")?.to_string(), on, Consent::from_args(&args)?, by).await
            }
            "host.mods_removed" => b.mods_removed().await,
            "host.mods_put_back" => b.mods_put_back(arg_str(&args, "name")?.to_string(), by).await,
            "host.settings_get" => super::ops::settings_get(&*b, caller.role).await,
            "host.settings_set" => super::ops::settings_set(&*b, &ctx, caller.role, &args, self.running()).await,
            "host.config_files" => super::ops::config_files(&*b, &ctx).await,
            "host.config_get" => super::ops::config_get(&ctx, arg_str(&args, "file")?).await,
            "host.config_put" => super::ops::config_put(&*b, &ctx, &caller, &args).await,
            _ => Err(OpError::new(code::UNKNOWN_OP, format!("no op {op:?}"))),
        }
    }
}

/// What a restart task needs of the host, owned (tasks outlive the call).
struct HostRef<B: Backend> {
    b: Arc<B>,
    relay: Option<Arc<dyn Relay>>,
    info: Arc<Mutex<HostInfo>>,
}

impl<B: Backend> HostRef<B> {
    fn state(&self) -> HostState {
        self.info.lock().unwrap_or_else(|e| e.into_inner()).snapshot.state
    }

    async fn restart_up(self, caller: Caller, task: TaskHandle, seconds: Option<u64>, message: Option<String>) -> TaskEnd {
        let Some(relay) = self.relay.clone().filter(|r| r.upstream().borrow().is_some()) else {
            return self.b.restart_down(caller.by()).await.into();
        };
        let epoch = relay.upstream().borrow().as_ref().map(|u| u.epoch);
        let mut args = Map::new();
        if let Some(s) = seconds {
            args.insert("seconds".into(), json!(s));
        }
        if let Some(m) = &message {
            args.insert("message".into(), json!(m));
        }
        let req = match relay.call(caller.clone(), "server_restart".into(), args).await {
            Ok(v) => v,
            // an older Kiln without the op, or the game went down meanwhile: stop and start
            Err(e) if e.code == code::UNKNOWN_OP || e.code == code::GAME_DOWN => return self.b.restart_down(caller.by()).await.into(),
            Err(e) => return TaskEnd::Failed(e),
        };
        let secs = seconds.unwrap_or(60);
        task.stage("counting", Some(0.1), Some(&format!("the server restarts in {}", spoken(secs))));
        if !wait_upstream(&relay, Duration::from_secs(secs + 120), |now| now != epoch).await {
            return TaskEnd::Failed(OpError::new(code::OP_FAILED, "the game did not stop for the restart (canceled in the game, or its save failed); see Kiln's log"));
        }
        task.stage("starting", Some(0.6), Some("the server is starting again"));
        // a host that brings nothing back by itself (restart.supported unknown) is started here once it is down
        let give = tokio::time::Instant::now() + Duration::from_secs(20);
        loop {
            if relay.upstream().borrow().as_ref().is_some_and(|u| Some(u.epoch) != epoch) {
                return TaskEnd::Done(json!({"restarted": true, "request": req}));
            }
            match self.state() {
                HostState::Held => return TaskEnd::Failed(OpError::new(code::REFUSED, "the server is held stopped; start it to bring it back")),
                HostState::Stopped if tokio::time::Instant::now() >= give => {
                    if let Err(e) = self.b.start(caller.by()).await {
                        return TaskEnd::Failed(e);
                    }
                    break;
                }
                HostState::Starting | HostState::Running | HostState::Updating => break,
                _ => {}
            }
            tokio::time::sleep(Duration::from_millis(250)).await;
        }
        if wait_upstream(&relay, RESTART_BACK_WITHIN, |now| now.is_some() && now != epoch).await {
            TaskEnd::Done(json!({"restarted": true, "request": req}))
        } else {
            TaskEnd::Failed(OpError::new(code::OP_FAILED, "the server stopped but has not come back yet; see its logs"))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn countdown_marks_and_words() {
        assert_eq!(marks(300), vec![120, 60, 30, 10, 5, 4, 3, 2, 1]);
        assert_eq!(marks(7), vec![5, 4, 3, 2, 1]);
        assert!(marks(1).is_empty());
        assert_eq!(spoken(600), "10 minutes");
        assert_eq!(spoken(60), "1 minute");
        assert_eq!(spoken(90), "90 seconds");
        assert_eq!(spoken(1), "1 second");
    }

    #[test]
    fn arguments() {
        let a: Map<String, Value> = serde_json::from_value(json!({"seconds": 4000, "message": "a\nb"})).unwrap();
        assert_eq!(arg_seconds(&a).unwrap_err().code, code::INVALID_ARGUMENT);
        assert_eq!(arg_message(&a).unwrap_err().code, code::INVALID_ARGUMENT);
        let a: Map<String, Value> = serde_json::from_value(json!({"seconds": 30, "message": "  "})).unwrap();
        assert_eq!(arg_seconds(&a).unwrap(), Some(30));
        assert_eq!(arg_message(&a).unwrap(), None);
        assert!(!arg_bool(&Map::new(), "dryRun").unwrap());
    }

    #[test]
    fn steam_build() {
        let d = std::env::temp_dir().join(format!("km-ctl-build-{}", std::process::id()));
        std::fs::create_dir_all(d.join("steamapps")).unwrap();
        std::fs::write(d.join("steamapps/appmanifest_2278520.acf"), "\"AppState\"\n{\n\t\"appid\"\t\t\"2278520\"\n\t\"buildid\"\t\t\"20811230\"\n}\n").unwrap();
        assert_eq!(read_build(&d).as_deref(), Some("20811230"));
        let _ = std::fs::remove_dir_all(&d);
    }
}
