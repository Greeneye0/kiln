//! Tauri commands: logs. Names and arguments: docs/kiln/launcher/contracts.md section 9.
//! Log files on kiln_manage::logs (names relative to the game/server folder, checked there); follows run in
//! crate::watch and arrive as `kiln://log`.

use crate::state::blocking;
use kiln_manage::{Error, ErrorCode};
use kiln_manage::logs::{self, CrashReport, LogChunk, LogFile};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;

/// `{"game": id}` | `{"server": id}`
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum LogTarget {
    Game(String),
    Server(String),
}

/// The folder log names are relative to.
pub fn target_dir(target: &LogTarget) -> Result<PathBuf, Error> {
    match target {
        LogTarget::Game(id) => Ok(crate::state::game(id)?.path),
        LogTarget::Server(id) => kiln_manage::server::instance::get(id)?
            .dir
            .ok_or_else(|| Error::new(ErrorCode::Unsupported, "Remote server logs come through the admin pages.")),
    }
}

/// The launcher's own log, `<data>/logs/launcher.log`, by this name in logs_list, logs_read and logs_follow: the Logs
/// page shows it as its own tab (kiln#164: players were asked for it, and it was not there). No file of a game or
/// server folder has this name (kiln_manage::logs reads only names under `kiln/` and `logs/`, and the game's own
/// `enshrouded*.log`).
pub const LAUNCHER_LOG: &str = "launcher.log";

/// logs_list's entry for launcher.log in `logs` (the data folder's `logs/`), when it is there.
fn launcher_entry(logs: &std::path::Path) -> Option<LogFile> {
    let path = logs.join(LAUNCHER_LOG);
    let md = std::fs::metadata(&path).ok().filter(|m| m.is_file())?;
    Some(LogFile {
        name: LAUNCHER_LOG.into(),
        path: path.display().to_string(),
        size: md.len(),
        modified: kiln_manage::util::rfc3339(
            md.modified().ok().and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok()).map_or(0, |d| d.as_secs() as i64),
        ),
        kind: logs::LogKind::Launcher,
    })
}

/// launcher.log in `logs`, read as logs_read reads a game's log (the name it answers with is [`LAUNCHER_LOG`]).
fn read_launcher_log(logs: &std::path::Path, offset: Option<u64>, max_bytes: Option<u64>) -> Result<LogChunk, Error> {
    let mut chunk = logs::read_path(&logs.join(LAUNCHER_LOG), offset, max_bytes)?;
    chunk.file = LAUNCHER_LOG.into();
    Ok(chunk)
}

#[tauri::command]
pub async fn logs_list(target: LogTarget) -> Result<Vec<LogFile>, Error> {
    blocking(move || {
        let mut files = logs::list(&target_dir(&target)?)?;
        files.extend(crate::state::dirs().ok().and_then(|d| launcher_entry(&d.logs())));
        Ok(files)
    })
    .await
}

#[tauri::command]
pub async fn logs_read(target: LogTarget, file: String, offset: Option<u64>, max_bytes: Option<u64>) -> Result<LogChunk, Error> {
    blocking(move || {
        if file == LAUNCHER_LOG {
            return read_launcher_log(&crate::state::dirs()?.logs(), offset, max_bytes);
        }
        logs::read(&target_dir(&target)?, &file, offset, max_bytes)
    })
    .await
}

#[tauri::command]
pub async fn logs_follow(target: LogTarget, file: String) -> Result<String, Error> {
    blocking(move || {
        if file == LAUNCHER_LOG {
            let logs = crate::state::dirs()?.logs();
            read_launcher_log(&logs, None, Some(0))?;
            return crate::watch::follow(target, file, logs.join(LAUNCHER_LOG));
        }
        let dir = target_dir(&target)?;
        // the same name check as logs_read (a zero-byte read)
        logs::read(&dir, &file, None, Some(0))?;
        let path = dir.join(&file);
        crate::watch::follow(target, file, path)
    })
    .await
}

#[tauri::command]
pub async fn logs_unfollow(subscription: String) -> Result<(), Error> {
    if crate::watch::unfollow(&subscription) { Ok(()) } else { Err(Error::not_found(format!("no follow {subscription}"))) }
}

#[tauri::command]
pub async fn logs_crash_reports(target: LogTarget) -> Result<Vec<CrashReport>, Error> {
    blocking(move || logs::crash_reports(&target_dir(&target)?)).await
}

// ---------------------------------------------------------------- support report (kiln_manage::report)

/// `report_save`'s answer (launcher type).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReportSaved {
    /// The zip written.
    pub path: String,
    pub size: u64,
    pub findings: Vec<kiln_manage::report::Finding>,
    /// Sections that could not be read (the rest is in the zip).
    pub errors: Vec<String>,
}

pub(crate) struct ReportAppSnap {
    version: String,
    facts: Vec<(String, String)>,
    findings: Vec<kiln_manage::report::Finding>,
    app: Option<tauri::AppHandle>,
}

/// Fast, in-memory launcher state for a support report (`blocking` collects the disk/process/network parts).
pub(crate) fn report_app_snap(app: &tauri::AppHandle) -> ReportAppSnap {
    let mut snap = report_app_snap_of(app.package_info().version.to_string());
    snap.app = Some(app.clone());
    snap
}

/// [`report_app_snap`] for the launcher of this release version (the MCP server's `diagnose`: crate::mcp::read).
pub(crate) fn report_app_snap_of(version: String) -> ReportAppSnap {
    let mut facts = Vec::new();
    let mut findings = Vec::new();
    // Linux: how the launcher draws its window (crate::render), one line in summary.txt
    if let Some(c) = crate::render::choice() {
        facts.push(("Launcher".into(), crate::render::says(c)));
    }
    // Linux: whether WebKit composites (its hardware acceleration as applied; what the page measured: inbox 94)
    facts.extend(crate::render::compositing_report());
    // Linux: WebKit's sandbox in this start and the probe of bwrap; a finding when bwrap cannot start (crate::sandbox)
    if let Some(s) = crate::sandbox::state() {
        facts.push(("WebKit sandbox".into(), s.says()));
        findings.extend(crate::sandbox::finding(s));
    }
    ReportAppSnap { version, facts, findings, app: None }
}

/// WebView runtime version from Tauri (`WebView2` on Windows, `WebKitGTK` on Linux, `WKWebView` on macOS).
/// Safe to call inside `blocking` (Windows queries the WebView2 registry/loader; Linux reads WebKit version getters).
fn current_webview_version() -> Option<String> {
    let raw = tauri::webview_version().ok()?;
    let ver = raw.trim();
    if ver.is_empty() {
        return None;
    }
    #[cfg(target_os = "windows")]
    let engine = "WebView2";
    #[cfg(target_os = "linux")]
    let engine = "WebKitGTK";
    #[cfg(target_os = "macos")]
    let engine = "WKWebView";
    #[cfg(not(any(target_os = "windows", target_os = "linux", target_os = "macos")))]
    let engine = "WebView";
    Some(format!("{engine} {ver}"))
}

/// Active keyboard layout for support reports (Windows: queries the GUI main thread when an `AppHandle` is available
/// so per-window input layout switches are captured accurately, with a bounded timeout and current-thread fallback;
/// non-Windows: delegates to `kiln_manage::report::build`'s non-PII XKB env probe).
#[cfg(target_os = "windows")]
fn current_keyboard_layout(app: Option<&tauri::AppHandle>) -> Option<String> {
    if let Some(app) = app {
        let (tx, rx) = std::sync::mpsc::sync_channel(1);
        if app.run_on_main_thread(move || {
            let _ = tx.send(kiln_manage::report::current_keyboard_layout());
        }).is_ok()
            && let Ok(layout) = rx.recv_timeout(std::time::Duration::from_millis(150))
            && layout.is_some()
        {
            return layout;
        }
    }
    kiln_manage::report::current_keyboard_layout()
}

#[cfg(not(target_os = "windows"))]
fn current_keyboard_layout(_app: Option<&tauri::AppHandle>) -> Option<String> {
    None
}

/// What a report covers: a game, a local server, or (None) the system and the launcher only. Reads every time, keeps
/// nothing between calls. Runs inside `blocking` so disk, registry, process and UDP queries never stall IPC threads.
pub(crate) fn report_input_from_snap(snap: ReportAppSnap, target: Option<LogTarget>) -> Result<kiln_manage::report::ReportInput, Error> {
    let mut facts = snap.facts;
    // Linux: WebKit's DMA-BUF renderer in this start, why, and the sticky marker's sentence (reads marker file on disk)
    if let Some(d) = crate::render::dmabuf_report() {
        facts.push(("Launcher DMA-BUF".into(), d));
    }
    let save_roots = crate::state::save_roots();
    let roots_incomplete = save_roots.is_err();
    let roots = save_roots.unwrap_or_else(|_| crate::state::steam_roots());
    let webview_version = current_webview_version();
    let keyboard_layout = current_keyboard_layout(snap.app.as_ref());
    let mut input = kiln_manage::report::ReportInput {
        // a test build says so in the tool's name and in the channel line (dev.29)
        tool: match crate::distribution::beta() {
            Some(n) => format!("kiln-launcher {} beta {n}", snap.version),
            None => format!("kiln-launcher {}", snap.version),
        },
        channel: Some(report_channel(&snap.version)),
        dirs: crate::state::dirs().ok(),
        deck: Some(crate::deck::detect::current().detected),
        roots: Some(roots),
        roots_incomplete,
        facts,
        findings: snap.findings,
        webview_version,
        keyboard_layout,
        ..Default::default()
    };
    // Windows: the launcher's own exe or uninstaller gone from its folder (an antivirus; crate::own_files)
    input.findings.extend(crate::own_files::finding());
    // (0.2.0-dev.32.17) a local server that runs without the Kiln in its folder (`server-kiln-silent`)
    input.findings.extend(silent_servers());
    match target {
        Some(LogTarget::Game(id)) => {
            // (0.2.0-dev.33) what Kiln Doctor would fix now (`doctor-offers`), and its data-file check, which the report
            // has no check of its own for (`game-data-not-steam`); the repairs that ran are the report's own finding
            if let Ok(scan) = super::doctor::scan_game(&id) {
                input.findings.extend(kiln_manage::doctor::report_game_data(&scan));
                input.findings.extend(kiln_manage::doctor::report_finding(&scan));
            }
            input.install = Some(crate::state::game(&id)?);
        }
        Some(t @ LogTarget::Server(_)) => input.game_dir = Some(target_dir(&t)?),
        None => {}
    }
    Ok(input)
}

/// (0.2.0-dev.32.17) The report's finding for each local server that runs without the Kiln in its folder
/// (ServerStatus.kilnSilent, kiln_manage::server::run::kiln_silent_finding).
fn silent_servers() -> Vec<kiln_manage::report::Finding> {
    use kiln_manage::server::instance::ServerRunner;
    let Ok(list) = kiln_manage::server::instance::list() else { return Vec::new() };
    list.iter()
        .filter(|i| !matches!(i.runner, ServerRunner::Remote | ServerRunner::Rented | ServerRunner::Control))
        .filter_map(|i| {
            let st = kiln_manage::server::run::status(i).ok()?;
            st.kiln_silent.as_ref().map(|s| kiln_manage::server::run::kiln_silent_finding(&i.name, s))
        })
        .collect()
}

/// The launcher's channel for the report: its build's (baked in for a test build) and the one it follows.
fn report_channel(version: &str) -> kiln_manage::report::ReportChannel {
    let baked = env!("KILN_LAUNCHER_BUILD_CHANNEL");
    let build = if !baked.is_empty() { baked } else if version.contains('-') { "dev" } else { "stable" };
    // the Nexus build follows nothing (no self-update): its own channel
    let setting = if crate::distribution::CURRENT.self_updates() { crate::state::read_settings().ok().and_then(|s| s.update_channel) } else { None };
    let follows = setting.filter(|s| matches!(s.as_str(), "stable" | "dev" | "beta")).unwrap_or_else(|| build.to_string());
    kiln_manage::report::ReportChannel { build: build.into(), beta: crate::distribution::beta(), follows }
}

const PREVIEW_TIMEOUT: std::time::Duration = std::time::Duration::from_secs(20);
const MAX_PREVIEW_WORKERS: usize = 4;
static ACTIVE_PREVIEW_WORKERS: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);

struct PreviewWorkerGuard(&'static std::sync::atomic::AtomicUsize);
impl Drop for PreviewWorkerGuard {
    fn drop(&mut self) {
        self.0.fetch_sub(1, std::sync::atomic::Ordering::AcqRel);
    }
}

async fn run_preview_with_limit<F>(
    active: &'static std::sync::atomic::AtomicUsize,
    limit: usize,
    timeout: std::time::Duration,
    f: F,
) -> Result<kiln_manage::report::Contents, Error>
where
    F: FnOnce() -> Result<kiln_manage::report::Contents, Error> + Send + 'static,
{
    use std::sync::atomic::Ordering;
    let mut cur = active.load(Ordering::Acquire);
    loop {
        if cur >= limit {
            return Err(Error::new(
                ErrorCode::Busy,
                "A report preview check is still finishing. Wait a moment and retry, or click Save anyway.",
            ));
        }
        match active.compare_exchange_weak(cur, cur + 1, Ordering::AcqRel, Ordering::Acquire) {
            Ok(_) => break,
            Err(next) => cur = next,
        }
    }
    let guard = PreviewWorkerGuard(active);
    let (tx, rx) = std::sync::mpsc::sync_channel(1);
    let spawned = std::thread::Builder::new().name("kiln-report-preview".into()).spawn(move || {
        let _guard = guard;
        let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(f))
            .unwrap_or_else(|_| Err(Error::new(ErrorCode::Internal, "The report preview worker panicked.")));
        let _ = tx.send(res);
    });
    if let Err(e) = spawned {
        return Err(Error::new(ErrorCode::Internal, format!("Could not start report preview worker: {e}")));
    }
    blocking(move || match rx.recv_timeout(timeout) {
        Ok(res) => res,
        Err(std::sync::mpsc::RecvTimeoutError::Timeout) => Err(Error::new(
            ErrorCode::Timeout,
            "Building the report preview timed out while reading game or launcher files. You can retry or click Save anyway.",
        )),
        Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => {
            Err(Error::new(ErrorCode::Internal, "The report preview worker stopped before answering."))
        }
    })
    .await
}

pub(crate) async fn run_preview_with_timeout<F>(timeout: std::time::Duration, f: F) -> Result<kiln_manage::report::Contents, Error>
where
    F: FnOnce() -> Result<kiln_manage::report::Contents, Error> + Send + 'static,
{
    run_preview_with_limit(&ACTIVE_PREVIEW_WORKERS, MAX_PREVIEW_WORKERS, timeout, f).await
}

/// "What's in this report" before Save or Send: the report built as `report_save` would write it (nothing is written),
/// each file with its group, size and how often each replacement stands in it, the files `exclude` leaves out, and what
/// a report never holds (kiln_manage::report::contents).
#[tauri::command]
pub async fn report_preview(app: tauri::AppHandle, target: Option<LogTarget>, exclude: Option<Vec<String>>) -> Result<kiln_manage::report::Contents, Error> {
    let log = |line: String| crate::commands::app::launcher_log("report", &line);
    log("building the support report for \"What's in this report\"".into());
    let snap = report_app_snap(&app);
    let started = std::time::Instant::now();
    let r = run_preview_with_timeout(PREVIEW_TIMEOUT, move || {
        let mut input = report_input_from_snap(snap, target)?;
        input.exclude = exclude.unwrap_or_default();
        Ok(kiln_manage::report::contents(&kiln_manage::report::build(&input)))
    })
    .await;
    match &r {
        Ok(c) => log(format!("support report preview built in {} ms ({} files)", started.elapsed().as_millis(), c.files.len())),
        Err(e) => log(format!("the support report preview failed: {}", e.message)),
    }
    r
}

/// What the window says about a support report that never reaches `report_save` (the Save dialog closed without a
/// path, the dialog failing, an error shown to the player), so launcher.log tells a missing report's story.
#[derive(Debug, Clone, Copy, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum ReportNote {
    /// "Save report..." opened the contents dialog.
    Opened,
    /// The Save dialog answered without a path (the player cancelled it).
    DialogCancelled,
    /// The Save dialog answered with a path; report_save follows.
    DialogChosen,
    /// The native Save dialog failed; an automatic save follows.
    DialogFailed,
    /// The player chose the dialog-free Downloads action.
    SaveToDownloads,
    /// The save itself failed; `detail` is the error the window showed.
    Failed,
}

#[tauri::command]
pub async fn report_note(note: ReportNote, detail: Option<String>) -> Result<(), Error> {
    // the window's own words only, one line, bounded
    let detail: String = detail.unwrap_or_default().chars().filter(|c| !c.is_control()).take(400).collect();
    let line = match note {
        ReportNote::Opened => "support report: \"What's in this report\" opened".to_string(),
        ReportNote::DialogCancelled => "support report: the Save dialog was closed without a file name; nothing written".to_string(),
        ReportNote::DialogChosen => format!("support report: the Save dialog chose {detail}"),
        ReportNote::DialogFailed => format!("support report: the Save dialog failed: {detail}; trying Kiln's state folder, then Downloads, then home"),
        ReportNote::SaveToDownloads => "support report: Save to Downloads chosen; no Save dialog".to_string(),
        ReportNote::Failed => format!("support report: the window showed an error: {detail}"),
    };
    crate::commands::app::launcher_log("report", &line);
    Ok(())
}

/// Writes the support report zip to `path` (".zip" added when missing). `exclude`: other mods' files the player left
/// out ("What's in this report"; Kiln's own files cannot be left out). `destination` absent: the chosen path;
/// automatic: dialog failure (Kiln's state folder first); downloads: no dialog (Downloads, then home).
#[tauri::command]
pub async fn report_save(app: tauri::AppHandle, target: Option<LogTarget>, path: String, exclude: Option<Vec<String>>, destination: Option<kiln_manage::report::SaveDestination>) -> Result<ReportSaved, Error> {
    if path.trim().is_empty() {
        return Err(Error::invalid("Choose where to save the report."));
    }
    let log = |line: String| crate::commands::app::launcher_log("report", &line);
    let mut out = PathBuf::from(&path);
    if !out.extension().is_some_and(|e| e.eq_ignore_ascii_case("zip")) {
        out.as_mut_os_string().push(".zip");
    }
    log(format!("building the support report for {}", out.display()));
    let snap = report_app_snap(&app);
    let places = crate::dialog_folder::Places::of_this_system(&app);
    let folders = kiln_manage::report::SaveFolders { owned: kiln_manage::util::state_dir(), downloads: places.downloads, home: places.home };
    let destination = destination.unwrap_or_default();
    log(format!("support report destination: {destination:?}"));
    // the blocking pool runs the write to its end even when the window stops waiting; every end is logged
    blocking(move || {
        let log = |line: String| crate::commands::app::launcher_log("report", &line);
        let mut input = report_input_from_snap(snap, target).inspect_err(|e| log(format!("the support report for {} could not be prepared: {}", out.display(), e.message)))?;
        input.exclude = exclude.unwrap_or_default();
        let started = std::time::Instant::now();
        let r = kiln_manage::report::build(&input);
        log(format!("support report built in {} ms ({} files); writing {}", started.elapsed().as_millis(), r.files.len(), out.display()));
        let (out, size) = kiln_manage::report::save_zip(&r, &out, destination, &folders, log)?;
        log(format!("support report written to {} ({size} bytes, {} findings, {} files left out)", out.display(), r.findings.len(), r.left_out.len()));
        Ok(ReportSaved { path: out.display().to_string(), size, findings: r.findings, errors: r.errors })
    })
    .await
}

/// The short summary for a forum post ("Copy summary"), redacted like the zip.
#[tauri::command]
pub async fn report_summary(app: tauri::AppHandle, target: Option<LogTarget>) -> Result<String, Error> {
    let snap = report_app_snap(&app);
    blocking(move || {
        let r = build_report(snap, target)?;
        // what reaches the clipboard is only ever a redacted report's (never the MCP server's unredacted copy)
        kiln_manage::report::shareable(&r)?;
        Ok(r.short)
    })
    .await
}

/// The support report as `report_save` builds it, redacted, nothing written: `report_summary`'s. Run it on the blocking
/// pool.
pub(crate) fn build_report(snap: ReportAppSnap, target: Option<LogTarget>) -> Result<kiln_manage::report::Report, Error> {
    let input = report_input_from_snap(snap, target)?;
    Ok(kiln_manage::report::build(&input))
}

/// The support report as Save report, Copy summary and Send to Kiln support build it (redacted), for the launcher of
/// this version, nothing written (tests/mcp.rs holds it against the MCP server's `diagnose`). Run it on the blocking pool.
pub fn support_report(version: &str, target: Option<LogTarget>) -> Result<kiln_manage::report::Report, Error> {
    build_report(report_app_snap_of(version.to_string()), target)
}

/// (0.2.0-dev.32.36) What the support report finds, built WITHOUT redaction (kiln_manage::report::Redactor::off) for the
/// MCP server's `diagnose`, whose answer goes to the player's own assistant on this PC (crate::mcp::read). Such a report
/// is never saved, uploaded or posted: kiln_manage::report refuses to zip it (`Report::unredacted`), and nothing here
/// hands it to `report_save` or the Community page. Run it on the blocking pool.
pub(crate) fn build_report_unredacted(snap: ReportAppSnap, target: Option<LogTarget>) -> Result<kiln_manage::report::Report, Error> {
    let mut input = report_input_from_snap(snap, target)?;
    input.redactor = Some(kiln_manage::report::Redactor::off());
    Ok(kiln_manage::report::build(&input))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// kiln#164: launcher.log is listed and read by its name from the data folder's logs/, and the name can never
    /// reach a game folder's file (kiln_manage::logs refuses it there).
    #[test]
    fn launcher_log_by_its_name() {
        let root = std::env::temp_dir().join(format!("kiln-logs-launcher-{}", std::process::id()));
        let logs = root.join("logs");
        std::fs::create_dir_all(&logs).unwrap();
        assert_eq!(launcher_entry(&logs), None, "not there yet: not listed");
        std::fs::write(logs.join(LAUNCHER_LOG), "2026-11-29T08:52:55Z update: Kiln Launcher\n2026-11-29T08:53:20Z open: the folder /x: xdg-open: opened\n").unwrap();
        let e = launcher_entry(&logs).unwrap();
        assert_eq!((e.name.as_str(), e.kind, e.size), (LAUNCHER_LOG, logs::LogKind::Launcher, 102));
        assert_eq!(e.path, logs.join(LAUNCHER_LOG).display().to_string());
        let c = read_launcher_log(&logs, None, None).unwrap();
        assert_eq!(c.file, LAUNCHER_LOG);
        assert!(c.text.ends_with("open: the folder /x: xdg-open: opened\n"), "{}", c.text);
        assert_eq!(read_launcher_log(&logs, None, Some(0)).unwrap().text, "");
        assert_eq!(serde_json::to_value(&e).unwrap()["kind"], "launcher");
        // a game folder with its own launcher.log: never read under that name
        std::fs::write(root.join(LAUNCHER_LOG), "a game's file").unwrap();
        assert!(logs::read(&root, LAUNCHER_LOG, None, None).is_err());
        assert!(logs::list(&root).unwrap().iter().all(|f| f.name != LAUNCHER_LOG));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn report_preview_times_out_when_builder_stalls() {
        let err = tauri::async_runtime::block_on(run_preview_with_timeout(
            std::time::Duration::from_millis(30),
            || {
                std::thread::sleep(std::time::Duration::from_millis(250));
                Ok(kiln_manage::report::contents(&kiln_manage::report::build(&kiln_manage::report::ReportInput::default())))
            },
        ))
        .expect_err("stalled preview should return timeout error instead of hanging");
        assert_eq!(err.code, ErrorCode::Timeout);
        assert!(err.message.to_lowercase().contains("timed out"), "{}", err.message);
    }

    #[test]
    fn report_preview_bounds_stalled_workers_and_recovers() {
        use std::sync::atomic::AtomicUsize;
        use std::sync::{Arc, Condvar, Mutex};

        static TEST_ACTIVE: AtomicUsize = AtomicUsize::new(0);
        let gate = Arc::new((Mutex::new(false), Condvar::new()));
        let mut handles = Vec::new();
        for _ in 0..MAX_PREVIEW_WORKERS {
            let g = gate.clone();
            handles.push(std::thread::spawn(move || {
                tauri::async_runtime::block_on(run_preview_with_limit(
                    &TEST_ACTIVE,
                    MAX_PREVIEW_WORKERS,
                    std::time::Duration::from_millis(40),
                    move || {
                        let (lock, cv) = &*g;
                        let mut open = lock.lock().unwrap();
                        while !*open {
                            open = cv.wait(open).unwrap();
                        }
                        Ok(kiln_manage::report::contents(&kiln_manage::report::build(&kiln_manage::report::ReportInput::default())))
                    },
                ))
            }));
        }
        // Wait until all MAX_PREVIEW_WORKERS stalled workers have entered and timed out.
        for h in handles {
            let err = h.join().unwrap().expect_err("stalled worker should time out");
            assert_eq!(err.code, ErrorCode::Timeout);
        }
        // Another request while all slots are still stalled must NOT spawn another OS thread.
        let busy = tauri::async_runtime::block_on(run_preview_with_limit(
            &TEST_ACTIVE,
            MAX_PREVIEW_WORKERS,
            std::time::Duration::from_millis(40),
            || Ok(kiln_manage::report::contents(&kiln_manage::report::build(&kiln_manage::report::ReportInput::default()))),
        ))
        .expect_err("rapid retry while max stalled workers are held should reject with Busy");
        assert_eq!(busy.code, ErrorCode::Busy, "got {:?}: {}", busy.code, busy.message);

        // Unblock stalled workers; dropping receiver after timeout must not panic, and slots free up.
        {
            let (lock, cv) = &*gate;
            *lock.lock().unwrap() = true;
            cv.notify_all();
        }
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(2);
        loop {
            match tauri::async_runtime::block_on(run_preview_with_limit(
                &TEST_ACTIVE,
                MAX_PREVIEW_WORKERS,
                std::time::Duration::from_millis(500),
                || Ok(kiln_manage::report::contents(&kiln_manage::report::build(&kiln_manage::report::ReportInput::default()))),
            )) {
                Ok(_) => break,
                Err(e) if e.code == ErrorCode::Busy && std::time::Instant::now() < deadline => {
                    std::thread::sleep(std::time::Duration::from_millis(10));
                }
                Err(e) => panic!("expected recovery after stalled workers finished, got {e:?}"),
            }
        }
    }

    #[test]
    fn launcher_support_report_collects_webview_version() {
        let input = report_input_from_snap(report_app_snap_of("0.2.0-dev.33.10".into()), None).unwrap();
        if let Ok(raw) = tauri::webview_version()
            && !raw.trim().is_empty()
        {
            let wv = input.webview_version.as_deref().expect("webview_version populated");
            assert!(wv.contains(raw.trim()), "unexpected webview_version: {wv}");
            let rep = kiln_manage::report::build(&input);
            assert!(rep.summary.contains("WebView:"), "{}", rep.summary);
            let raw_json = rep.files.iter().find(|(n, _)| n == "report.json").map(|(_, b)| b.as_slice()).unwrap();
            let doc: serde_json::Value = serde_json::from_slice(raw_json).unwrap();
            assert!(doc["webviewVersion"].as_str().is_some_and(|s| s.contains(raw.trim())), "{doc}");
        }
    }
}
