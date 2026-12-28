//! Cook the mods this server will load. The server profile on disk is authoritative. The player Library and its
//! active profile are never applied here. Both local start paths own the server operation lock before entering.
use crate::{Error, ErrorCode, Result};
use crate::manifest::{ModKind, Side};
use crate::paths::DataDirs;
use crate::task::Progress;
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::time::Duration;
#[cfg(feature = "cooktools")]
use std::time::Instant;
use std::sync::{RwLock, atomic::{AtomicBool, Ordering}};

static CLOSING: AtomicBool = AtomicBool::new(false);
static COOKS: RwLock<()> = RwLock::new(());

/// On launcher exit, stop all tool trees and wait for the pool to finish putting files back. A restart that
/// did not happen reopens admission. Running server processes are independent of this guard.
pub fn closing(value: bool) {
    CLOSING.store(value, Ordering::SeqCst);
    if value { drop(COOKS.write().unwrap_or_else(|e| e.into_inner())); }
}

pub(super) type Capture = (PathBuf, std::fs::File);

/// A snapshot for the Servers page and the kilnctl process waiting for its foreground runner. A warning stays
/// visible after the server starts. A killed runner must never leave a start waiting for a cook that is gone.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Status {
    pub pid: u32,
    pub total: usize,
    /// Includes waiting for Python or a free place in the cook pool.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub since_ms: Option<i64>,
    pub active: Vec<Active>,
    pub warnings: Vec<Warning>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Active {
    pub name: String,
    pub number: usize,
    pub since_ms: i64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Warning {
    pub name: String,
    pub reason: String,
}

impl Status {
    pub fn cooking(&self) -> bool { self.since_ms.is_some() || !self.active.is_empty() }
}

const STATUS: &str = "kiln/state/server-cook.json";

pub fn status(dir: &Path) -> Option<Status> {
    let path = dir.join(STATUS);
    crate::engine_mods::refuse_symlink_path(dir, &path).ok()?;
    let meta = std::fs::metadata(&path).ok()?;
    if !meta.is_file() || meta.len() > 1024 * 1024 { return None; }
    let s: Status = crate::util::read_json(&path).ok()??;
    if s.cooking() && (meta.modified().ok()?.elapsed().unwrap_or_default() > Duration::from_secs(90)
        || !crate::proc::alive(s.pid)) {
        return None;
    }
    Some(s)
}

fn clear(dir: &Path) {
    let path = dir.join(STATUS);
    if crate::engine_mods::refuse_symlink_path(dir, &path).is_ok() {
        let _ = std::fs::remove_file(path);
    }
}

struct Monitor<'a> {
    dir: &'a Path,
    progress: &'a mut dyn Progress,
    snapshot: Status,
    capture: Option<Capture>,
    console: Option<&'a super::instance::ServerInstance>,
    #[cfg(feature = "cooktools")]
    last: Instant,
}

impl Monitor<'_> {
    fn canceled(&self) -> bool {
        CLOSING.load(Ordering::SeqCst) || self.progress.canceled()
    }

    fn publish(&self) {
        let path = self.dir.join(STATUS);
        if crate::engine_mods::refuse_symlink_path(self.dir, &path).is_ok()
            && let Ok(bytes) = serde_json::to_vec(&self.snapshot)
        {
            let _ = crate::util::write_atomic_exclusive(&path, &bytes);
        }
    }

    fn say(&mut self, line: String) {
        self.progress.report(None, &line);
        // Open the same capture the runner will append to, so even a silent tool is visible in the live Console.
        if self.capture.is_none() && let Some(instance) = self.console {
            self.capture = super::console::open_capture(instance, &[]).ok();
        }
        if let Some((_, file)) = &mut self.capture {
            use std::io::Write;
            let _ = writeln!(file, "kiln-launcher: {line}");
        }
    }

    fn warn(&mut self, name: &str, reason: &str) {
        let name = crate::sfi_launch::console_safe(name);
        let reason = crate::sfi_launch::console_safe(&reason.lines().map(str::trim).collect::<Vec<_>>().join(" "));
        let reason: String = reason.chars().rev().take(2048).collect::<Vec<_>>().into_iter().rev().collect();
        self.say(format!("warning: could not cook {name} ({reason}). Starting with the files available. Fix the problem, then update the mod or run kiln cook <mod> --game <server> --force while stopped."));
        self.snapshot.warnings.push(Warning { name, reason });
    }

    #[cfg(feature = "cooktools")]
    fn heartbeat(&mut self) {
        if self.last.elapsed() < Duration::from_secs(30) || !self.snapshot.cooking() { return; }
        self.last = Instant::now();
        self.publish();
        let now = crate::start_progress::unix_ms(std::time::SystemTime::now());
        if self.snapshot.active.is_empty() && let Some(start) = self.snapshot.since_ms {
            self.say(format!("preparing to cook {} mods ({} s elapsed)", self.snapshot.total, now.saturating_sub(start).max(0) / 1000));
        }
        for active in self.snapshot.active.clone() {
            self.say(format!("cooking mod {} of {}: {} ({} s elapsed)", active.number, self.snapshot.total,
                active.name, (now - active.since_ms).max(0) / 1000));
        }
    }
}

/// A cheap candidate read. The planner verifies package content, identities and the host's unpacked folder.
fn manifest(path: &Path) -> Result<crate::manifest::KilnManifest> {
    if path.is_dir() { return crate::manifest::read_kiln(path); }
    let bytes = crate::mod_package::peek(path, 4 << 20).and_then(|(_, m)| m)
        .ok_or_else(|| Error::invalid("missing package manifest"))?;
    crate::manifest::parse_kiln(&crate::manifest::decode_text(&bytes))
}

/// Same precedence as Kiln.Host/Mods.cs LoadAll, including disabled ids and runtime-owned drop-ins.
fn sources(install: &crate::game::GameInstall, file: Option<&crate::profile::ProfileFile>) -> Vec<(String, PathBuf)> {
    let all = file.is_none_or(|f| f.dropins.names(ModKind::Kiln));
    let dropins = crate::profile::managed_dropins_with(&install.path, all, manifest);
    let mut folder_ids = dropins.folder_ids;
    let mut listed = std::collections::BTreeSet::new();
    let mut mods = Vec::new();
    if let Some(f) = file {
        let entries: Vec<_> = f.mods.kiln.iter().map(|m| {
            let path = crate::launch::game_path(install, &m.path);
            let found = path.as_deref().and_then(|p| manifest(p).ok());
            if path.as_ref().is_some_and(|p| p.is_dir()) && let Some(actual) = &found {
                folder_ids.insert(actual.id.clone());
            }
            (m, path, found)
        }).collect();
        for (m, path, found) in entries {
            if path.as_ref().is_some_and(|p| p.is_file()) && found.as_ref().is_some_and(|a| a.id == m.id)
                && folder_ids.contains(&m.id) { continue; }
            listed.insert(m.id.clone());
            if m.enabled && let (Some(p), Some(actual)) = (path, found)
                && actual.id == m.id && actual.side != Side::Client {
                mods.push((m.id.clone(), p));
            }
        }
    }
    for candidate in dropins.sources {
        let Some(m) = candidate.manifest else { continue };
        let p = PathBuf::from(candidate.dir);
        if m.side != Side::Client && !listed.contains(&m.id) && !(p.is_file() && folder_ids.contains(&m.id)) {
            mods.push((m.id, p));
        }
    }
    mods
}

#[cfg(feature = "cooktools")]
pub(crate) fn retry_key(install: &crate::game::GameInstall) -> String {
    // needs_cook has already checked the mod identity and game build. A tool/runtime update or a new Python setting
    // also deserves another attempt. No environment value or user path is written to the record.
    let key = (crate::version(), super::run::installed_kiln(&install.path), std::env::var_os("KILN_PYTHON"));
    crate::hash::sha256_hex(format!("{key:?}").as_bytes())
}

#[cfg(feature = "cooktools")]
static PYTHON: std::sync::OnceLock<PathBuf> = std::sync::OnceLock::new();

#[cfg(feature = "cooktools")]
pub fn set_bundled_python(path: PathBuf) {
    let _ = PYTHON.set(path);
}

#[cfg(feature = "cooktools")]
fn cook(dirs: &DataDirs, install: &crate::game::GameInstall, file: Option<&crate::profile::ProfileFile>,
        folders: Vec<(String, PathBuf)>, monitor: &mut Monitor<'_>) -> Result<()> {
    use crate::cook::{self, CookOptions, CookProgress, CookReason, Limits};
    let state = cook::read_state(&install.path);
    let build = cook::game_build(install);
    let stop = || monitor.canceled();
    let jobs = cook::jobs_for(install, file, folders, &state, &build, false, crate::mod_package::fast_read::play_workers(), &stop)
        .ok_or_else(canceled)?;
    let mut due = Vec::new();
    for job in jobs {
        if job.reason.is_none() {
            if !state.mods.contains_key(&job.id) && let Some(last) = job.last {
                cook::record_mod(&install.path, job.id, last)?;
            }
            continue;
        }
        if monitor.canceled() { return Err(canceled()); }
        cook::mend(&install.path, &job, &|| cook::used_elsewhere(dirs, install, &job.folder).is_some());
        if job.reason == Some(CookReason::LastFailed)
            && let Some(last) = &job.last && !last.ok && last.retry_key.as_deref() == Some(&retry_key(install)) {
            monitor.warn(&job.name, last.error.as_deref().unwrap_or("the previous cook failed"));
        } else {
            due.push(job);
        }
    }
    if due.is_empty() { return Ok(()); }
    monitor.progress.stage("cooking");
    monitor.snapshot.total = due.len();
    monitor.snapshot.since_ms = Some(crate::start_progress::unix_ms(std::time::SystemTime::now()));
    monitor.publish();
    // kilnctl run only needs a data-folder lock while its tools use the shared cache.
    std::fs::create_dir_all(&dirs.root)?;
    let Some(_data) = crate::data_folder::DataLock::shared(&dirs.root)? else {
        monitor.warn("server mods", "the Kiln data folder is being moved");
        return Ok(());
    };
    let locate = crate::cooktools::Locate::from_process(None, Some(dirs.root.join("cooktools")), PYTHON.get().cloned());
    let report = std::cell::RefCell::new(monitor);
    // Tool discovery and the pool both poll this even while a process is silent.
    let poll = || {
        let mut m = report.borrow_mut();
        m.heartbeat();
        m.canceled()
    };
    let tools = match crate::cooktools::locate_until(&locate, &poll) {
        Ok(t) => t,
        Err(_) if poll() => return Err(canceled()),
        Err(e) => {
            let names = due.iter().map(|j| j.name.as_str()).collect::<Vec<_>>().join(", ");
            report.borrow_mut().warn(&names, &e.message);
            return Ok(());
        }
    };
    // As before Play: one broken animation or body block is left out, the rest of the mod is cooked.
    let opts = CookOptions { game: Some(install.path.clone()), force: true, clean: true, limits: Limits::LAUNCHER,
        leave_out: true, ..CookOptions::default() };
    let run = crate::cook_pool::cook_play_events(dirs, install, &due, &tools, &opts, &mut |event| {
        let mut m = report.borrow_mut();
        match event {
            CookProgress::Start { index, total, job, .. } => {
                let number = index + 1;
                let name = crate::sfi_launch::console_safe(&job.name);
                let since_ms = crate::start_progress::unix_ms(std::time::SystemTime::now());
                m.snapshot.active.push(Active { name: name.clone(), number, since_ms });
                m.publish();
                m.say(format!("cooking mod {number} of {total}: {name}"));
            }
            CookProgress::End { index, .. } => {
                m.snapshot.active.retain(|a| a.number != index + 1);
                m.publish();
            }
            CookProgress::Line { .. } => {}
        }
    }, &poll)?;
    for failure in run.failed() {
        report.borrow_mut().warn(&failure.name, failure.error.as_deref().unwrap_or("the cook failed"));
    }
    Ok(())
}

fn canceled() -> Error {
    Error::new(ErrorCode::Canceled, "server start canceled while preparing mods")
}

/// Never take a second game lock under the interpreter's. The caller releases both before prefix creation.
pub(super) fn prepare(dirs: Option<&DataDirs>, instance: &super::instance::ServerInstance, disabled: bool, locked: bool,
                      progress: &mut dyn Progress, capture: bool) -> Result<Option<Capture>> {
    let _guard = COOKS.read().unwrap_or_else(|e| e.into_inner());
    if CLOSING.load(Ordering::SeqCst) || progress.canceled() { return Err(canceled()); }
    let dir = instance.local_dir()?;
    if !dir.join("kiln").is_dir() { return Ok(None); }
    clear(dir);
    if disabled || !dir.join(crate::install::PROXY).is_file() || !dir.join("kiln/kiln-core.dll").is_file() {
        return Ok(None);
    }
    let mut m = Monitor { dir, progress, capture: None, console: capture.then_some(instance),
        #[cfg(feature = "cooktools")]
        last: Instant::now(),
        snapshot: Status { pid: std::process::id(), total: 0, since_ms: None, active: Vec::new(), warnings: Vec::new() } };
    let result = (|| {
        let _held = if locked { None } else { crate::state::lock_game(dir, Duration::from_secs(10), &|| m.canceled())? };
        if super::run::scan(instance).is_some() {
            return Err(Error::new(ErrorCode::GameRunning, "this server is already running"));
        }
        let located;
        let dirs = match dirs { Some(d) => d, None => { located = DataDirs::locate()?; &located } };
        let mut install = crate::game::inspect_with(dir, &[], &dirs.root)?;
        if instance.prefix.is_some() { install.prefix = instance.prefix.clone(); }
        let file = crate::profile::read_game_profile(dir)?;
        let folders = sources(&install, file.as_ref());
        #[cfg(feature = "cooktools")]
        cook(dirs, &install, file.as_ref(), folders, &mut m)?;
        #[cfg(not(feature = "cooktools"))]
        if folders.iter().any(|(_, path)| if path.is_file() { crate::mod_package::may_cook(path) } else {
            path.join("blocks").is_dir() || std::fs::read_dir(path).into_iter().flatten().flatten().any(|e| e.path().join("cook.json").is_file())
        }) {
            m.warn("server mods", "this build has no cook tools. Install the full launcher or kilnctl");
        }
        Ok(())
    })();
    m.snapshot.since_ms = None;
    m.snapshot.active.clear();
    if m.canceled() { clear(dir); return Err(canceled()); }
    if let Err(e) = result {
        if matches!(e.code, ErrorCode::Canceled | ErrorCode::GameRunning | ErrorCode::Busy) {
            clear(dir);
            return Err(e);
        }
        m.warn("server mods", &e.message);
    }
    if !m.snapshot.warnings.is_empty() { m.publish(); } else if m.snapshot.total != 0 { clear(dir); }
    Ok(m.capture)
}

#[cfg(all(test, feature = "cooktools"))]
#[test]
fn silent_tools_report_elapsed_time_without_spamming_the_console() {
    #[derive(Default)]
    struct Lines(Vec<String>);
    impl Progress for Lines {
        fn report(&mut self, _: Option<f32>, line: &str) { self.0.push(line.into()); }
    }
    let dir = crate::library::TempDir::new(&std::env::temp_dir(), "silent-tools").unwrap();
    let mut lines = Lines::default();
    let now = crate::start_progress::unix_ms(std::time::SystemTime::now());
    let since = now - 240_000;
    let mut monitor = Monitor {
        dir: dir.path(), progress: &mut lines, capture: None, console: None,
        last: Instant::now() - Duration::from_secs(31),
        snapshot: Status { pid: std::process::id(), total: 3, since_ms: Some(since), warnings: vec![],
            active: vec![Active { name: "Clips".into(), number: 2, since_ms: since }] },
    };
    monitor.heartbeat();
    monitor.heartbeat();
    assert_eq!(status(dir.path()).unwrap(), monitor.snapshot);
    assert_eq!(lines.0.len(), 1);
    assert!(lines.0[0].starts_with("cooking mod 2 of 3: Clips (24") && lines.0[0].ends_with(" s elapsed)"));
}
