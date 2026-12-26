//! Self-update of the Kiln Launcher (Tauri's updater plugin, minisign signatures).
//!
//! - Sources, in order: frostdev.io, then GitHub Releases ([`feed::sources`]). Each is tried with its own updater,
//!   so a failure anywhere on frostdev.io (no manifest, a download error, a bad signature or sha256) falls back to
//!   GitHub. The plugin checks every download against the public key in tauri.conf.json, and the version the file
//!   was signed for against the version the manifest announces (`requireSignedVersion`); a file that fails is never
//!   installed, whichever source served it.
//! - Channels: stable, dev (the release line) and beta (test builds, 0.2.0-dev.29 on) ([`feed::Channel`]); the setting
//!   `updateChannel`, else the build's own channel (a test build's is baked in: [`feed::baked_channel`]). Builds are
//!   compared by their id ([`feed::Build`]: the version, then a test build's beta number), never downwards.
//! - Checks: 8 s after the start and every 6 hours while the launcher runs (setting `updateCheck`, default on), and
//!   on request (`update_check`). A check is one plain GET of a small JSON file: no ids, no version, nothing else.
//! - Switch ([`switch`], 0.2.0-dev.29): the player chose another channel and asked to switch now: the newest build of
//!   that channel is downloaded, verified and installed like an update, and on the way back from a test build to the
//!   release line also when it is older ([`feed::switch_accepts`]). Only this path ever goes down; a background check or
//!   an Update never does.
//! - Install: the AppImage is replaced in place (the new version runs after a restart); on Windows the verified NSIS
//!   installer runs on "Restart now" (it closes the launcher and starts the new one). Other installs (.deb, .rpm,
//!   development builds) get the download page ([`kind`]).
//! - `<data>/update.json` keeps the skipped version, the last check and the update just installed, so the next start
//!   can say what changed and offer the new Kiln runtime the launcher brought.
//! - Windows: the installer's temp folder (`%TEMP%\Kiln Launcher-<version>-updater-<random>\`) outlives the update;
//!   the next start removes such folders ([`cleanup`]).
//! Every state change is sent as `kiln://update` with the whole [`UpdateStatus`].
//!
//! A crate of its own (kiln-launcher-update) that only the direct program links; the launcher's library reaches it through
//! [`DirectUpdate`]. The Nexus Mods build has none of this, no updater plugin and no updater key (the library's
//! distribution.rs, commands/update.rs).

pub mod cleanup;
pub mod feed;
pub mod kind;
pub mod mod_updates;
#[cfg(test)]
mod tests;

/// The self-update as the launcher's library uses it: the direct program hands it over at its start (../this_program.rs).
pub struct DirectUpdate;

impl SelfUpdate for DirectUpdate {
    fn plugin(&self, app: tauri::Builder<tauri::Wry>) -> tauri::Builder<tauri::Wry> {
        app.plugin(tauri_plugin_updater::Builder::new().build())
    }

    fn start(&self, app: AppHandle) {
        start(app)
    }

    fn wait_started(&self, max: Duration) -> bool {
        wait_started(max)
    }

    fn status(&self) -> Result<program::UpdateStatus, Error> {
        program::UpdateStatus::of(&status())
    }

    fn offered(&self) -> Option<program::Offered> {
        status().available.map(|a| program::Offered { version: a.runtime.unwrap_or(a.version), api: a.api })
    }

    fn check<'a>(&'a self, app: &'a AppHandle, manual: bool) -> Pin<Box<dyn Future<Output = Result<program::UpdateStatus, Error>> + Send + 'a>> {
        Box::pin(async move { program::UpdateStatus::of(&check(app, manual).await) })
    }

    fn install(&self, app: &AppHandle) -> Result<String, Error> {
        install(app)
    }

    fn switch(&self, app: &AppHandle, channel: &str, restore: bool) -> Result<String, Error> {
        let target = Channel::parse(channel).ok_or_else(|| Error::invalid(format!("no update channel {channel:?} (stable, dev, beta)")))?;
        switch(app, target, restore)
    }

    fn restart(&self, app: &AppHandle) -> Result<(), Error> {
        restart(app)
    }

    fn skip(&self, app: &AppHandle, version: Option<String>) -> Result<program::UpdateStatus, Error> {
        program::UpdateStatus::of(&skip(app, version))
    }

    fn ack(&self, app: &AppHandle) -> Result<program::UpdateStatus, Error> {
        program::UpdateStatus::of(&ack(app))
    }

    fn emit_if_started(&self, app: &AppHandle) {
        emit_if_started(app)
    }

    fn this_build(&self, version: &str) -> String {
        feed::this_build(version)
    }

    fn accepts(&self, current: &str, remote: &str, channel: &str) -> bool {
        Channel::parse(channel).is_some_and(|channel| feed::accepts(current, remote, channel))
    }

    fn selftest(&self) -> Result<String, String> {
        let s = feed::release_sources();
        let names: Vec<&str> = s.iter().map(|s| s.name.as_str()).collect();
        if names != ["frostdev.io", "GitHub"] {
            return Err(format!("sources {names:?}"));
        }
        for src in &s {
            for ch in [Channel::Stable, Channel::Dev] {
                if !src.url(ch).starts_with("https://") {
                    return Err(format!("{}: not https", src.url(ch)));
                }
            }
        }
        Ok("sources frostdev.io, GitHub (https)".into())
    }
}

impl ModUpdates for DirectUpdate {
    fn register(&self) {
        kiln_mod_updates::register();
    }

    fn startup(&self, app: AppHandle, dirs: &kiln_manage::paths::DataDirs) {
        mod_updates::startup(app, dirs);
    }

    fn after_close(&self, app: AppHandle) {
        mod_updates::after_close(app);
    }

    fn stop_automatic(&self) {
        mod_updates::stop_automatic();
    }

    fn commands(&self) -> &'static [&'static str] {
        mod_updates::COMMANDS
    }

    fn invoke(&self, invoke: tauri::ipc::Invoke<tauri::Wry>) -> bool {
        mod_updates::invoke(invoke)
    }
}

use feed::{Channel, Source};
use kiln_launcher_lib::program::{self, ModUpdates, SelfUpdate};
use kiln_launcher_lib::{commands, distribution, render, snapshot, state, supervise, watch};
use kind::InstallInfo;
use kiln_manage::{Error, ErrorCode};
use serde::{Deserialize, Serialize};
use std::future::Future;
use std::pin::Pin;
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::time::{Duration, Instant};
use tauri::{AppHandle, Emitter, Runtime};
use tauri_plugin_updater::{Update, UpdaterExt};

pub const EVENT: &str = "kiln://update";
const FIRST_CHECK: Duration = Duration::from_secs(8);
const INTERVAL: Duration = Duration::from_secs(6 * 3600);
const NOTES_MAX: usize = 600;
/// Windows: how long after the start the updater's old temp folders are removed.
const CLEANUP_DELAY: Duration = Duration::from_secs(20);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Phase {
    /// No check yet.
    Idle,
    Checking,
    UpToDate,
    Available,
    /// Available, but the user skipped this version.
    Skipped,
    /// No source answered.
    Failed,
    Downloading,
    /// Downloaded and verified: installed (AppImage) or waiting for "Restart now" (Windows).
    Ready,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Step {
    Manifest,
    Download,
    Signature,
    Hash,
}

/// What went wrong at one source.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Failure {
    pub source: String,
    pub step: Step,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Available {
    pub version: String,
    /// Short release notes.
    pub notes: Option<String>,
    pub date: Option<String>,
    /// The source whose manifest offered it.
    pub source: String,
    /// The download page for this release.
    pub page: String,
    /// The Kiln runtime the new launcher brings.
    pub runtime: Option<String>,
    /// The mod API version of that release, when its manifest says it: "Update Kiln, then the mod".
    #[serde(default)]
    pub api: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DownloadProgress {
    pub received: u64,
    pub total: Option<u64>,
    pub source: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Ready {
    pub version: String,
    pub source: String,
    /// True: already in place (AppImage), a restart runs it. False: "Restart now" runs the installer (Windows).
    pub installed: bool,
}

/// An update this launcher installed; kept until the user has seen it.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Updated {
    pub from: String,
    pub to: String,
    pub at: String,
    pub source: String,
    #[serde(default)]
    pub notes: Option<String>,
}

/// `update_status`, and the payload of `kiln://update`.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateStatus {
    /// This launcher's version (a test build: the version of the release it leads to; `beta` has its number).
    pub current: String,
    /// Always `direct` here (the Nexus build has no self-update: commands/update.rs).
    pub distribution: distribution::Distribution,
    /// The channel followed: the setting, else `build_channel`.
    pub channel: Channel,
    /// (dev.29) The channel this build belongs to: a test build's is beta (baked in), else its version's.
    pub build_channel: Channel,
    /// (dev.29) This test build's beta number.
    pub beta: Option<u32>,
    /// (dev.29) The channel a switch the player started goes to, while it downloads or waits for the restart.
    pub switching: Option<Channel>,
    pub restore_requested: bool,
    pub before_beta_warning: Vec<String>,
    /// (dev.29) A test build: the copy of settings and profiles from before the beta (the library's snapshot.rs), which a switch
    /// back can put back (`update_switch` with `restore`).
    pub before_beta: Option<snapshot::Info>,
    /// Automatic checks are on (setting `updateCheck`).
    pub auto: bool,
    pub install: InstallInfo,
    /// Where to download a build by hand.
    pub page: String,
    pub phase: Phase,
    /// When the last check ended.
    pub checked: Option<String>,
    pub available: Option<Available>,
    /// Sources that failed in the last check or download (also when another source then worked).
    pub failures: Vec<Failure>,
    pub progress: Option<DownloadProgress>,
    pub ready: Option<Ready>,
    pub skipped: Option<String>,
    /// This start follows an update this launcher installed (until `update_ack`).
    pub just_updated: Option<Updated>,
    /// (0.2.0-dev.30.5) The Kiln runtime this launcher ships, once read at the start: the only one that goes into the
    /// game by itself after an update (the window's "Updated to" notice); null before it is read, or in a build without one.
    pub shipped_runtime: Option<String>,
    pub task_id: Option<String>,
    /// Why the last download or install failed.
    pub error: Option<Error>,
}

/// `<data>/update.json`
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Store {
    #[serde(default)]
    format: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    skipped: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    checked: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    updated: Option<Updated>,
}

fn store_path() -> Option<std::path::PathBuf> {
    state::dirs().ok().map(|d| d.root.join("update.json"))
}

fn load_store() -> Store {
    store_path().and_then(|p| kiln_manage::util::read_json::<Store>(&p).ok().flatten()).unwrap_or_default()
}

fn save_store(f: impl FnOnce(&mut Store)) {
    // `update.json` is in the data folder: a writer a move waits for (the path is refused while it holds the folder)
    let _writing = state::writing();
    let Some(p) = store_path() else { return };
    let mut s = load_store();
    f(&mut s);
    s.format = 1;
    if let Err(e) = kiln_manage::util::write_json_atomic(&p, &s) {
        log(&format!("cannot write {}: {e}", p.display()));
    }
}

fn log(msg: &str) {
    commands::app::launcher_log("update", msg);
}

/// What the launcher program said it is. The tests of this crate have no program: they are a direct build without stamps.
fn launcher() -> &'static program::Program {
    #[cfg(test)]
    {
        static SAID: std::sync::Once = std::sync::Once::new();
        SAID.call_once(|| { program::set(program::Program {
            version: kiln_manage::version(), commit: "", channel: "", beta: "", base_release: "", distribution_marker: "", runtime_marker: "", runtime: None, self_update: Some(&DirectUpdate), mod_updates: Some(&DirectUpdate),
            context: program::no_context,
        }); });
    }
    program::get()
}

// ---------------------------------------------------------------- state

struct Inner {
    status: UpdateStatus,
    /// Windows: the verified installer, run by "Restart now".
    pending: Option<(Update, Vec<u8>)>,
    /// A check or a download runs.
    busy: bool,
    /// The switch that is ready asked to put the "before beta" copy back at the restart (update_switch `restore`).
    restore: bool,
}

static STATE: OnceLock<Mutex<Inner>> = OnceLock::new();

/// [`start`] has set up this start's state (update.json read, `just_updated` known). The start-up steps run once the data
/// folder is free, after the window is up, so the window's first `update_status` can come before them: it waits for this
/// ([`wait_started`]) instead of answering with the placeholder, which has no `just_updated` (the "Updated to" notice then
/// never opened when automatic checks were off, and waited for the first check when they were on).
/// When the start-up steps never run (the beta copy blocked, a broken data-folder pointer, another launcher's move), the
/// first wait gives up and every later one answers at once.
struct StartGate {
    /// (start ran, a wait gave up)
    state: Mutex<(bool, bool)>,
    cv: Condvar,
}

impl StartGate {
    const fn new() -> StartGate {
        StartGate { state: Mutex::new((false, false)), cv: Condvar::new() }
    }

    fn open(&self) {
        self.state.lock().unwrap_or_else(|e| e.into_inner()).0 = true;
        self.cv.notify_all();
    }

    fn is_open(&self) -> bool {
        self.state.lock().unwrap_or_else(|e| e.into_inner()).0
    }

    /// Waits up to `max` for [`open`](Self::open) (not at all once a wait gave up); true once it is open.
    fn wait(&self, max: Duration) -> bool {
        let g = self.state.lock().unwrap_or_else(|e| e.into_inner());
        let (mut g, timeout) = self.cv.wait_timeout_while(g, max, |(started, gave_up)| !*started && !*gave_up).unwrap_or_else(|e| e.into_inner());
        if timeout.timed_out() && !g.0 {
            g.1 = true;
        }
        g.0
    }
}

static STARTED: StartGate = StartGate::new();

fn mark_started() {
    STARTED.open();
}

/// Waits up to `max` for [`start`]; true once it ran. After one wait timed out, no later one waits.
pub fn wait_started(max: Duration) -> bool {
    STARTED.wait(max)
}

fn state() -> std::sync::MutexGuard<'static, Inner> {
    STATE.get_or_init(|| Mutex::new(Inner { status: initial_status("0.0.0", kind::classify("", None, None)), pending: None, busy: false, restore: false }))
        .lock()
        .unwrap_or_else(|e| e.into_inner())
}

fn initial_status(current: &str, install: InstallInfo) -> UpdateStatus {
    UpdateStatus {
        current: current.into(),
        distribution: distribution::Distribution::Direct,
        channel: Channel::of_build(current),
        build_channel: Channel::of_build(current),
        beta: feed::baked_beta(),
        switching: None,
        restore_requested: false,
        before_beta_warning: vec![],
        before_beta: None,
        auto: true,
        install,
        page: feed::DOWNLOAD_PAGE.into(),
        phase: Phase::Idle,
        checked: None,
        available: None,
        failures: vec![],
        progress: None,
        ready: None,
        skipped: None,
        just_updated: None,
        shipped_runtime: None,
        task_id: None,
        error: None,
    }
}

/// The settings that steer updates: (automatic checks, effective channel).
fn settings(current: &str) -> (bool, Channel) {
    let s = state::read_settings().unwrap_or_default();
    (s.update_check, Channel::effective(s.update_channel.as_deref(), current))
}

/// The status with the settings as they are now.
pub fn status() -> UpdateStatus {
    // only a test build offers to put the copy back (a small file, read when asked)
    let before = feed::baked_beta().and_then(|_| state::dirs().ok()).and_then(|d| snapshot::info(&d.root));
    let warning = state::dirs().ok().map(|d| snapshot::without_restore(&d.root)).unwrap_or_default();
    let mut g = state();
    g.status.restore_requested = g.restore;
    g.status.before_beta_warning = warning;
    let (auto, channel) = settings(&g.status.current);
    g.status.auto = auto;
    g.status.channel = channel;
    g.status.before_beta = before;
    g.status.shipped_runtime = commands::runtime::shipped_version();
    g.status.clone()
}

/// Before the restart into a switch's build: a switch back to the release line records it (the next test build takes a
/// new copy), and when the player asked, the copy from before the beta goes back (the library's snapshot.rs). What fails here is
/// returned; the restart waits until the requested restore succeeds.
fn before_switch_restart(ready: &Ready) -> Result<Option<snapshot::startup::Freeze>, Error> {
    let (switching, restore) = {
        let g = state();
        (g.status.switching, g.restore)
    };
    let Some(target) = switching.filter(|c| *c != Channel::Beta) else { return Ok(None) };
    let d = state::dirs()?;
    let freeze = snapshot::startup::freeze()?;
    if let Err(e) = prepare_switch_restart(&d.root, &ready.version, target, restore) {
        if d.root.join("snapshots/restore-beta/journal.json").exists() { freeze.keep_blocked(&e); }
        return Err(e);
    }
    Ok(Some(freeze))
}

fn prepare_switch_restart(root: &std::path::Path, version: &str, target: Channel, restore: bool) -> Result<(), Error> {
    if restore {
        let files = snapshot::restore(root, Some(target.as_str()))?;
        log(&format!("put back the copy from before the beta: {}", files.join(", ")));
    }
    let to = feed::Build::parse(version).map(|b| { let mut v = b.version; v.build.clear(); v.to_string() }).unwrap_or_else(|| version.into());
    snapshot::plan_leave_beta(root, &to, target.as_str())
}

/// After the shipped runtime's import (its version is known now): the status goes out again, unless [`start`] has not
/// run yet (it sends the status itself, with the version).
pub(crate) fn emit_if_started<R: Runtime>(app: &AppHandle<R>) {
    if STARTED.is_open() {
        emit(app);
    }
}

fn emit<R: Runtime>(app: &AppHandle<R>) {
    let s = status();
    let _ = app.emit(EVENT, s);
}

/// Sets up the state for this process and starts the automatic checks. Call once, from the app's setup.
pub fn start<R: Runtime>(app: AppHandle<R>) {
    let current = app.package_info().version.to_string();
    let install = kind::detect(&app);
    let store = load_store();
    // update.json names builds by their id (a test build's has its beta number: feed::this_build)
    let build = feed::this_build(&current);
    let just = store.updated.clone().filter(|u| u.to == build);
    if store.updated.is_some() && just.is_none() {
        // an update that is not this version (never restarted into it, or replaced by hand since)
        save_store(|s| s.updated = None);
    }
    let (auto, channel) = settings(&current);
    {
        let mut g = state();
        g.status = initial_status(&current, install.clone());
        g.status.skipped = store.skipped.clone();
        g.status.checked = store.checked.clone();
        g.status.just_updated = just.clone();
        g.status.auto = auto;
        g.status.channel = channel;
    }
    mark_started();
    // a window that is already up hears it at once (the "Updated to" notice and the runtime it brought)
    emit(&app);
    log(&format!(
        "Kiln Launcher {current} (pid {}, {:?}, {}), channel {}{}, automatic checks {}",
        std::process::id(),
        install.kind,
        if install.in_place { "updates in place" } else { "updates by download" },
        channel.as_str(),
        feed::baked_beta().map(|n| format!(" (test build {n}, {build})")).unwrap_or_default(),
        if auto { "on" } else { "off" }
    ));
    if let Some(u) = &just {
        log(&format!("updated from {} to {} ({})", u.from, u.to, u.source));
    }
    if cfg!(windows) {
        // the installer that started this launcher may still be finishing: give it a moment
        let name = app.package_info().name.clone();
        let _ = std::thread::Builder::new().name("kiln-update-cleanup".into()).spawn(move || {
            std::thread::sleep(CLEANUP_DELAY);
            // an update of this run on its way into the temp folder is left alone (the next start removes it)
            if matches!(state().status.phase, Phase::Downloading | Phase::Ready) {
                return;
            }
            let gone = cleanup::clean(&std::env::temp_dir(), &name);
            if !gone.is_empty() {
                log(&format!("removed the updater's temp folders: {}", gone.join(", ")));
            }
        });
    }
    let _ = std::thread::Builder::new().name("kiln-update".into()).spawn(move || {
        std::thread::sleep(FIRST_CHECK);
        // due now; while automatic checks are off nothing is due, so turning them on checks within 30 s
        let mut next = Instant::now();
        loop {
            let cur = state().status.current.clone();
            if Instant::now() >= next && settings(&cur).0 {
                next = Instant::now() + INTERVAL;
                tauri::async_runtime::block_on(check(&app, false));
            }
            std::thread::sleep(Duration::from_secs(30));
        }
    });
}

// ---------------------------------------------------------------- sources

/// Tries `attempt` on each source in order until one succeeds; the failures of those before it are returned too.
pub async fn try_sources<T, F, Fut>(sources: &[Source], mut attempt: F) -> (Option<(String, T)>, Vec<Failure>)
where
    F: FnMut(Source) -> Fut,
    Fut: std::future::Future<Output = Result<T, Failure>>,
{
    let mut failures = Vec::new();
    for src in sources {
        match attempt(src.clone()).await {
            Ok(v) => return (Some((src.name.clone(), v)), failures),
            Err(f) => failures.push(f),
        }
    }
    (None, failures)
}

/// Which builds count: an update (only newer, [`feed::accepts`]) or a switch the player started ([`feed::switch_accepts`]:
/// to the beta only newer, back to the release line also older).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Rule {
    Update,
    Switch,
}

/// What a check or a download looks for: the channel, the rule, and the current build's id ([`feed::this_build`]).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Want {
    pub channel: Channel,
    pub rule: Rule,
    pub current: String,
    pub base_release: Option<String>,
}

impl Want {
    pub fn update(channel: Channel, current: String) -> Want {
        Want { channel, rule: Rule::Update, current, base_release: None }
    }

    pub fn switch(channel: Channel, current: String) -> Want {
        Want { channel, rule: Rule::Switch, current, base_release: feed::baked_base_release().map(String::from) }
    }

    /// Does the manifest's build count?
    pub fn takes(&self, remote: &str) -> bool {
        match self.rule {
            Rule::Update => feed::accepts(&self.current, remote, self.channel),
            Rule::Switch => feed::switch_accepts_with_floor(&self.current, remote, self.channel, self.base_release.as_deref()),
        }
    }

    pub fn switch_with_base(channel: Channel, current: String, base: &str) -> Want {
        Want { base_release: Some(base.into()), ..Self::switch(channel, current) }
    }

    fn release_switch(&self) -> bool {
        self.rule == Rule::Switch && self.channel != Channel::Beta && feed::Build::parse(&self.current).is_some_and(|b| b.beta.is_some())
    }

    fn nothing(&self) -> &'static str {
        match self.rule {
            Rule::Update => "it offers no newer version",
            Rule::Switch if self.release_switch() => "The feed offers an older release than this test build came from, or this local test build has no base release. Use the download page: https://frostdev.io/kiln",
            Rule::Switch => "it offers no other build to switch to",
        }
    }
}

/// An update for the app's own build on `channel`.
fn want_update<R: Runtime>(app: &AppHandle<R>, channel: Channel) -> Want {
    Want::update(channel, feed::this_build(&app.package_info().version.to_string()))
}

/// A user-facing account of an updater error at `step` (`step` is the default for transport errors).
fn describe(e: &tauri_plugin_updater::Error, step: Step) -> (Step, String) {
    use tauri_plugin_updater::Error as U;
    match e {
        U::Minisign(_) | U::Base64(_) | U::SignatureUtf8(_) => (Step::Signature, "the signature does not match the file".into()),
        U::SignedVersionMismatch { signed, announced } => (Step::Signature, format!("the file is signed for {signed}, the update file says {announced}")),
        U::MissingSignedVersion => (Step::Signature, "the signature does not name the version it is for".into()),
        U::ReleaseNotFound => (Step::Manifest, "no update file there".into()),
        U::Serialization(_) => (Step::Manifest, "the update file is not valid".into()),
        U::TargetNotFound(_) | U::TargetsNotFound(_) => (Step::Manifest, "no build for this system in the update file".into()),
        U::InsecureTransportProtocol => (Step::Manifest, "the address is not https".into()),
        U::Reqwest(r) => {
            // the innermost cause says it best ("Connection refused (os error 111)", "dns error: ...")
            let mut m = r.to_string();
            let mut src = std::error::Error::source(r);
            while let Some(s) = src {
                m = s.to_string();
                src = s.source();
            }
            let m = if r.is_timeout() { "timed out".to_string() } else { m };
            (step, format!("not reachable ({m})"))
        }
        U::Network(m) => (step, m.trim_matches('`').to_string()),
        other => (step, other.to_string()),
    }
}

fn failure(src: &Source, (step, message): (Step, String)) -> Failure {
    Failure { source: src.name.clone(), step, message }
}

/// The updater for one source and what is wanted. Requests: a connect timeout and a read timeout, no total limit (a
/// slow line still finishes the download).
fn updater_for<R: Runtime>(app: &AppHandle<R>, src: &Source, want: &Want) -> Result<tauri_plugin_updater::Updater, Failure> {
    let url = tauri::Url::parse(src.url(want.channel)).map_err(|e| failure(src, (Step::Manifest, format!("bad address: {e}"))))?;
    let w = want.clone();
    app.updater_builder()
        .endpoints(vec![url])
        .and_then(|b| {
            b.configure_client(|c| c.connect_timeout(Duration::from_secs(15)).read_timeout(Duration::from_secs(60)))
                // the current build is the want's id (its version and the baked-in beta number: feed::Build), not the
                // plain version the plugin passes
                .version_comparator(move |_, rel| w.takes(&rel.version.to_string()))
                .build()
        })
        .map_err(|e| failure(src, describe(&e, Step::Manifest)))
}

/// One source's answer: an update, or None when it has nothing newer (for this launcher's own build).
pub async fn check_source<R: Runtime>(app: &AppHandle<R>, src: &Source, channel: Channel) -> Result<Option<Update>, Failure> {
    check_source_for(app, src, &want_update(app, channel)).await
}

/// One source's answer for `want`.
pub async fn check_source_for<R: Runtime>(app: &AppHandle<R>, src: &Source, want: &Want) -> Result<Option<Update>, Failure> {
    let updater = updater_for(app, src, want)?;
    updater.check().await.map_err(|e| failure(src, describe(&e, Step::Manifest)))
}

/// The first source that answers.
pub async fn check_sources<R: Runtime>(app: &AppHandle<R>, sources: &[Source], channel: Channel) -> (Option<(String, Option<Update>)>, Vec<Failure>) {
    check_sources_for(app, sources, &want_update(app, channel)).await
}

/// The first source that answers, for `want`.
pub async fn check_sources_for<R: Runtime>(app: &AppHandle<R>, sources: &[Source], want: &Want) -> (Option<(String, Option<Update>)>, Vec<Failure>) {
    try_sources(sources, |src| {
        let app = app.clone();
        let want = want.clone();
        async move { check_source_for(&app, &src, &want).await }
    })
    .await
}

/// A downloaded, verified update.
pub struct Acquired {
    pub update: Update,
    pub bytes: Vec<u8>,
}

/// Downloads `update` from where its manifest points and checks it: the signature and signed version (the
/// plugin), then the sha256 the manifest lists, if any.
pub async fn fetch(update: &Update, src: &Source, progress: &Arc<Mutex<Option<DownloadProgress>>>) -> Result<Vec<u8>, Failure> {
    let name = src.name.clone();
    *progress.lock().unwrap() = Some(DownloadProgress { received: 0, total: None, source: name.clone() });
    let mut received = 0u64;
    let bytes = update
        .download(
            |n, total| {
                received += n as u64;
                *progress.lock().unwrap() = Some(DownloadProgress { received, total, source: name.clone() });
            },
            || {},
        )
        .await
        .map_err(|e| failure(src, describe(&e, Step::Download)))?;
    if let Some(want) = feed::sha256_for(&update.raw_json, update.download_url.as_str()) {
        let got = kiln_manage::hash::sha256_hex(&bytes);
        if got != want {
            return Err(failure(src, (Step::Hash, format!("the file's sha256 is {}, the update file says {}", &got[..12], &want[..want.len().min(12)]))));
        }
    }
    Ok(bytes)
}

/// The update from the first source whose manifest offers one and whose file downloads and verifies.
pub async fn acquire<R: Runtime>(
    app: &AppHandle<R>,
    sources: &[Source],
    channel: Channel,
    progress: Arc<Mutex<Option<DownloadProgress>>>,
) -> (Option<(String, Acquired)>, Vec<Failure>) {
    acquire_for(app, sources, &want_update(app, channel), progress).await
}

/// [`acquire`] for `want`: an update, or the build a switch installs. The signature, the signed version (the build id,
/// beta number included), the sha256 and the sources in order are the same for both.
pub async fn acquire_for<R: Runtime>(
    app: &AppHandle<R>,
    sources: &[Source],
    want: &Want,
    progress: Arc<Mutex<Option<DownloadProgress>>>,
) -> (Option<(String, Acquired)>, Vec<Failure>) {
    if want.release_switch() {
        // Inspect both manifests before fetching. Never fall back to an older artifact
        // after the newest advertised release fails signature/hash/download checks.
        let mut offers = Vec::new();
        let mut failures = Vec::new();
        for src in sources {
            match check_source_for(app, src, want).await {
                Ok(Some(update)) => offers.push((src.clone(), update)),
                Ok(None) => failures.push(failure(src, (Step::Manifest, want.nothing().into()))),
                Err(e) => failures.push(e),
            }
        }
        let (got, download_failures) = acquire_release_offers(offers, |u: &Update| u.version.as_str(), |src, update| {
            let progress = progress.clone();
            async move {
                let bytes = fetch(&update, &src, &progress).await?;
                Ok(Acquired { update, bytes })
            }
        }).await;
        failures.extend(download_failures);
        return (got, failures);
    }
    try_sources(sources, |src| {
        let app = app.clone();
        let progress = progress.clone();
        let want = want.clone();
        async move {
            let update = check_source_for(&app, &src, &want)
                .await?
                .ok_or_else(|| failure(&src, (Step::Manifest, want.nothing().into())))?;
            let bytes = fetch(&update, &src, &progress).await?;
            Ok(Acquired { update, bytes })
        }
    })
    .await
}

async fn acquire_release_offers<T, U, V, F, Fut>(offers: Vec<(Source, T)>, version: V, mut fetch: F) -> (Option<(String, U)>, Vec<Failure>)
where V: Fn(&T) -> &str, F: FnMut(Source, T) -> Fut, Fut: std::future::Future<Output = Result<U, Failure>> {
    let newest = feed::newest_release(offers.iter().map(|(_, value)| version(value)));
    let mut failures = Vec::new();
    for (source, update) in offers {
        if Some(version(&update)) != newest.as_deref() { continue; }
        let name = source.name.clone();
        match fetch(source, update).await { Ok(value) => return (Some((name, value)), failures), Err(e) => failures.push(e) }
    }
    (None, failures)
}

fn summary(failures: &[Failure]) -> String {
    failures.iter().map(|f| format!("{}: {}", f.source, f.message)).collect::<Vec<_>>().join("; ")
}

// ---------------------------------------------------------------- check

/// Checks the sources now (unless a download runs or an update is ready) and returns the status.
pub async fn check<R: Runtime>(app: &AppHandle<R>, manual: bool) -> UpdateStatus {
    let current = {
        let mut g = state();
        if g.busy || matches!(g.status.phase, Phase::Downloading | Phase::Ready) {
            return g.status.clone();
        }
        g.busy = true;
        g.status.phase = Phase::Checking;
        g.status.current.clone()
    };
    emit(app);
    let (_, channel) = settings(&current);
    let sources = feed::sources();
    let (answer, failures) = check_sources_for(app, &sources, &Want::update(channel, feed::this_build(&current))).await;
    let now = kiln_manage::util::now_rfc3339();
    let how = if manual { "check" } else { "automatic check" };
    {
        let mut g = state();
        g.busy = false;
        g.status.checked = Some(now.clone());
        g.status.failures = failures.clone();
        g.status.error = None;
        match answer {
            Some((source, Some(u))) => {
                let k = feed::kiln_fields(&u.raw_json);
                let skipped = g.status.skipped.as_deref() == Some(u.version.as_str());
                g.status.phase = if skipped { Phase::Skipped } else { Phase::Available };
                g.status.available = Some(Available {
                    version: u.version.clone(),
                    notes: u.body.as_deref().map(|n| feed::short_notes(n, NOTES_MAX)).filter(|n| !n.is_empty()),
                    date: u.raw_json.get("pub_date").and_then(|d| d.as_str()).map(String::from),
                    source: source.clone(),
                    page: k.page.unwrap_or_else(|| feed::DOWNLOAD_PAGE.into()),
                    runtime: k.runtime,
                    api: k.api,
                });
                log(&format!("{how} ({}): {} offers {}{}", channel.as_str(), source, u.version, if skipped { " (skipped)" } else { "" }));
            }
            Some((source, None)) => {
                g.status.phase = Phase::UpToDate;
                g.status.available = None;
                log(&format!("{how} ({}): up to date ({source})", channel.as_str()));
            }
            None => {
                g.status.phase = Phase::Failed;
                log(&format!("{how} ({}) failed: {}", channel.as_str(), summary(&failures)));
            }
        }
        if !failures.is_empty() && g.status.phase != Phase::Failed {
            log(&format!("{how}: tried before: {}", summary(&failures)));
        }
    }
    save_store(|s| s.checked = Some(now));
    emit(app);
    status()
}

// ---------------------------------------------------------------- install, restart, skip

/// Starts the download and install as a task (`kiln://task`, "Update the launcher"); its result is the status.
pub fn install(app: &AppHandle) -> Result<String, Error> {
    begin(None, false)?;
    emit(app);
    log("install requested");
    let a = app.clone();
    let id = commands::app::spawn_task(app, "update_install", "Updating the launcher".into(), move |p| {
        let out = run_install(&a, p, None);
        state().busy = false;
        emit(&a);
        out.and_then(|_| commands::app::to_value(status()))
    });
    state().status.task_id = Some(id.clone());
    emit(app);
    Ok(id)
}

/// (dev.29) The switch the player started: the newest build of `target` is downloaded, verified and put in place like an
/// update (an older one too on the way back from a test build: [`feed::switch_accepts`]), as a task (`update_switch`);
/// its result is the status, `ready` when it is in place. "Restart now" ([`restart`]) runs it; `restore` puts the
/// "before beta" copy back first (snapshot.rs). The caller saved `updateChannel` = `target` before.
pub fn switch(app: &AppHandle, target: Channel, restore: bool) -> Result<String, Error> {
    begin(Some(target), restore)?;
    emit(app);
    log(&format!("switch to {} requested{}", target.as_str(), if restore { " (the before-beta copy goes back at the restart)" } else { "" }));
    let a = app.clone();
    let title = if target == Channel::Beta { "Switching to the beta" } else { "Switching back to the release" };
    let id = commands::app::spawn_task(app, "update_switch", title.into(), move |p| {
        let out = run_install(&a, p, Some(target));
        state().busy = false;
        emit(&a);
        out.and_then(|_| commands::app::to_value(status()))
    });
    state().status.task_id = Some(id.clone());
    emit(app);
    Ok(id)
}

/// The checks an install or a switch starts with, then the state for its download.
fn begin(switching: Option<Channel>, restore: bool) -> Result<(), Error> {
    let mut g = state();
    if !g.status.install.in_place {
        return Err(Error::new(ErrorCode::Unsupported, g.status.install.reason.clone().unwrap_or_else(|| "This install cannot update itself.".into()))
            .with_detail(g.status.page.clone()));
    }
    if g.status.phase == Phase::Ready {
        return Err(Error::new(ErrorCode::Conflict, "The update is ready: restart the launcher to use it."));
    }
    if g.busy {
        return Err(Error::new(ErrorCode::Busy, "An update check or download is already running."));
    }
    g.busy = true;
    g.status.phase = Phase::Downloading;
    g.status.progress = None;
    g.status.error = None;
    g.status.failures.clear();
    g.status.switching = switching;
    g.restore = restore && switching.is_some();
    g.status.restore_requested = g.restore;
    Ok(())
}

fn run_install(app: &AppHandle, p: &mut dyn kiln_manage::task::Progress, switching: Option<Channel>) -> Result<(), Error> {
    let current = state().status.current.clone();
    let (_, channel) = settings(&current);
    let build = feed::this_build(&current);
    let want = match switching {
        Some(target) => Want::switch(target, build),
        None => Want::update(channel, build),
    };
    let sources = feed::sources();
    let progress: Arc<Mutex<Option<DownloadProgress>>> = Arc::new(Mutex::new(None));
    let (tx, rx) = std::sync::mpsc::channel();
    let (app2, progress2, want2) = (app.clone(), progress.clone(), want.clone());
    let job = tauri::async_runtime::spawn(async move {
        let r = acquire_for(&app2, &sources, &want2, progress2).await;
        let _ = tx.send(r);
    });
    p.report(None, if switching.is_some() { "Looking for the build" } else { "Looking for the update" });
    let mut last_emit = Instant::now();
    let (got, failures) = loop {
        match rx.recv_timeout(Duration::from_millis(150)) {
            Ok(r) => break r,
            Err(std::sync::mpsc::RecvTimeoutError::Timeout) => {
                if p.canceled() {
                    job.abort();
                    let mut g = state();
                    g.status.phase = if g.status.available.is_some() { Phase::Available } else { Phase::Idle };
                    g.status.progress = None;
                    g.status.switching = None;
                    g.restore = false;
                    log("install canceled");
                    return Err(Error::new(ErrorCode::Canceled, "Canceled."));
                }
                let now = progress.lock().unwrap().clone();
                if let Some(d) = now {
                    let frac = d.total.filter(|t| *t > 0).map(|t| d.received as f32 / t as f32);
                    let mb = |b: u64| format!("{:.1}", b as f64 / 1_048_576.0);
                    let msg = match d.total {
                        Some(t) => format!("Downloading from {}: {} of {} MB", d.source, mb(d.received), mb(t)),
                        None => format!("Downloading from {}: {} MB", d.source, mb(d.received)),
                    };
                    p.report(frac, &msg);
                    state().status.progress = Some(d);
                    if last_emit.elapsed() > Duration::from_millis(250) {
                        last_emit = Instant::now();
                        emit(app);
                    }
                }
            }
            Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => {
                return Err(Error::new(ErrorCode::Internal, "the download stopped unexpectedly"));
            }
        }
    };
    let fail = |e: Error, failures: Vec<Failure>| {
        let mut g = state();
        g.status.phase = if g.status.available.is_some() { Phase::Available } else { Phase::Failed };
        g.status.progress = None;
        g.status.failures = failures;
        g.status.error = Some(e.clone());
        g.status.switching = None;
        g.restore = false;
        e
    };
    let Some((source, acq)) = got else {
        let code = if failures.iter().any(|f| f.step == Step::Signature) {
            ErrorCode::Refused
        } else if failures.iter().any(|f| f.step == Step::Hash) {
            ErrorCode::HashMismatch
        } else if switching.is_some() && !failures.is_empty() && failures.iter().all(|f| f.step == Step::Manifest && f.message == want.nothing()) {
            // every source answered: the channel has nothing to switch to (the newest test build is older than this one)
            ErrorCode::NotFound
        } else {
            ErrorCode::Network
        };
        let what = if switching.is_some() { "switch" } else { "install" };
        log(&format!("{what} failed: {}", summary(&failures)));
        let e = if code == ErrorCode::NotFound {
            Error::new(code, if want.release_switch() { want.nothing() } else { "That channel has no other build for this launcher: you have its newest one, or a newer one." }).with_detail(summary(&failures))
        } else {
            Error::new(code, "The update could not be downloaded and verified from any source.").with_detail(summary(&failures))
        };
        return Err(fail(e, failures));
    };
    let version = acq.update.version.clone();
    if !failures.is_empty() {
        log(&format!("{version}: fell back to {source} after: {}", summary(&failures)));
    }
    p.report(Some(1.0), &format!("Verified {version} from {source}"));
    let updated = Updated {
        from: feed::this_build(&current),
        to: version.clone(),
        at: kiln_manage::util::now_rfc3339(),
        source: source.clone(),
        notes: acq.update.body.as_deref().map(|n| feed::short_notes(n, NOTES_MAX)),
    };
    if cfg!(windows) {
        // the installer replaces the running program, so it runs on "Restart now" (and closes the launcher)
        let mut g = state();
        g.pending = Some((acq.update, acq.bytes));
        g.status.phase = Phase::Ready;
        g.status.progress = None;
        g.status.failures = failures;
        g.status.ready = Some(Ready { version: version.clone(), source: source.clone(), installed: false });
        drop(g);
        log(&format!("{version} downloaded and verified from {source}; the installer runs on restart"));
        return Ok(());
    }
    p.report(None, "Installing");
    if let Err(e) = acq.update.install(&acq.bytes) {
        let (_, m) = describe(&e, Step::Download);
        log(&format!("install of {version} failed: {m}"));
        return Err(fail(Error::new(ErrorCode::Io, format!("The update could not be put in place: {m}")), failures));
    }
    save_store(|s| s.updated = Some(updated));
    let mut g = state();
    g.status.phase = Phase::Ready;
    g.status.progress = None;
    g.status.failures = failures;
    g.status.ready = Some(Ready { version: version.clone(), source: source.clone(), installed: true });
    drop(g);
    log(&format!("{version} from {source} is in place{}; it runs after a restart", switching.map(|c| format!(" (switch to {})", c.as_str())).unwrap_or_default()));
    Ok(())
}

/// "Restart now": the new version starts (AppImage: a restart; Windows: the installer, which closes the launcher
/// and starts the new one). Returns only on failure.
pub fn restart(app: &AppHandle) -> Result<(), Error> {
    let (phase, ready) = {
        let g = state();
        (g.status.phase, g.status.ready.clone())
    };
    let Some(ready) = ready.filter(|_| phase == Phase::Ready) else {
        return Err(Error::new(ErrorCode::Conflict, "No update is ready."));
    };
    // never under a game that is starting: the next launcher would not know the start and could put its Kiln into the
    // game while it loads (a running game is fine: the next launcher's own install waits for it to close)
    if let Some(e) = restart_refusal(commands::launch::start_tracked()) {
        log(&format!("restart refused: {}", e.message));
        return Err(e);
    }
    if !ready.installed {
        let current = state().status.current.clone();
        let notes = state().pending.as_ref().and_then(|(u, _)| u.body.as_deref().map(|n| feed::short_notes(n, NOTES_MAX)));
        save_store(|s| s.updated = Some(Updated { from: feed::this_build(&current), to: ready.version.clone(), at: kiln_manage::util::now_rfc3339(), source: ready.source.clone(), notes }));
    }
    let freeze = before_switch_restart(&ready)?;
    // the servers this launcher started keep running: the next launcher takes them back by their run records
    // (0.2.0-dev.32.14; the Windows installer ends this process without an exit event)
    supervise::leaving();
    // a background cook's tool ends first, its mod put back: on Windows it runs on the Python the installer replaces
    let _cooks = commands::cook_ahead::leaving();
    if ready.installed {
        log(&format!("restarting into {}", ready.version));
        // from here on this process writes nothing more into a game folder: the new launcher takes over
        watch::leaving();
        #[cfg(target_os = "linux")]
        if let Some(target) = clean_restart_target(std::env::var_os("APPIMAGE")) {
            let e = render::restart_clean(app, &target);
            log(&format!("clean AppImage restart failed: {e}; falling back to Tauri's restart"));
        }
        app.restart();
    }
    let pending = state().pending.take();
    let Some((update, bytes)) = pending else {
        return Err(Error::new(ErrorCode::Conflict, "The downloaded update is gone; check again."));
    };
    log(&format!("running the installer of {}", update.version));
    // returns only when the installer could not be started
    let r = update.install(&bytes);
    drop(freeze);
    save_store(|s| s.updated = None);
    let e = r.err().map(|e| describe(&e, Step::Download).1).unwrap_or_else(|| "the installer did not start".into());
    log(&format!("installer of {} failed: {e}", update.version));
    state().pending = Some((update, bytes));
    Err(Error::new(ErrorCode::Io, format!("The installer could not start: {e}")))
}

/// Only a Linux AppImage update needs the clean exec path; other installs keep Tauri's restart.
#[cfg(any(target_os = "linux", test))]
fn clean_restart_target(appimage: Option<std::ffi::OsString>) -> Option<std::path::PathBuf> {
    if cfg!(target_os = "linux") {
        appimage.filter(|p| !p.is_empty()).map(std::path::PathBuf::from)
    } else {
        None
    }
}

/// Why the restart into an update waits: a start of this launcher is under way and the game's process is not there yet
/// (Play pressed, the cook, the warning before Play, Steam asked: commands::launch). A game that runs does not hold it.
fn restart_refusal(starting: bool) -> Option<Error> {
    starting.then(|| Error::new(ErrorCode::Busy, "The game is starting: restart into the update once it runs, or once the start is over."))
}

/// Skips `version` (None: un-skips).
pub fn skip<R: Runtime>(app: &AppHandle<R>, version: Option<String>) -> UpdateStatus {
    save_store(|s| s.skipped = version.clone());
    {
        let mut g = state();
        g.status.skipped = version.clone();
        let offered = g.status.available.as_ref().map(|a| a.version.clone());
        if matches!(g.status.phase, Phase::Available | Phase::Skipped) {
            g.status.phase = if offered.is_some() && offered == version { Phase::Skipped } else { Phase::Available };
        }
    }
    log(&format!("skipped version: {}", version.as_deref().unwrap_or("none")));
    emit(app);
    status()
}

/// The user has seen the "updated" notice.
pub fn ack<R: Runtime>(app: &AppHandle<R>) -> UpdateStatus {
    save_store(|s| s.updated = None);
    state().status.just_updated = None;
    emit(app);
    status()
}
