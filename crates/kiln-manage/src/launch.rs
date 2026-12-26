//! Starting the game through Steam (`steam://rungameid/<app>`; never Steam's config) or directly (`crate::direct`: a
//! folder no Steam library knows), with the launch flow of contracts.md: refuse while running, play-once for vanilla /
//! no-mods / once, save backup when the mod-set fingerprint changed or Kiln's mods will be off ([`without_mods`]), open
//! the URI or start the exe, then watch for the process and state/boot.json.

use crate::game::GameInstall;
use crate::paths::DataDirs;
use crate::saves::SaveBackup;
use crate::proc::ProcessInfo;
use crate::state::BootJson;
use crate::{Error, ErrorCode, Result};
use std::time::{Duration, Instant};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum LaunchMode {
    /// The activated profile (kiln/profile.json), as Steam's Play button would.
    Profile,
    /// play-once mode=vanilla: no Kiln, no chained DLLs.
    Vanilla,
    /// play-once mode=no-mods: Kiln without any mod.
    NoMods,
    /// play-once mode=profile: another profile, this start only (kiln/profile.once.json + kiln/chain/once.ini).
    Once,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LaunchRequest {
    pub mode: LaunchMode,
    /// Mode once: the profile to use. Mode profile: the profile the player expects to be active, when known.
    #[serde(default)]
    pub profile_id: Option<String>,
    /// Skip the automatic save backup.
    #[serde(default)]
    pub skip_backup: bool,
    /// (0.2.0-dev.32.7) The game exe's sha256 the player pressed Continue for on the launcher's unverified-build question
    /// (modes profile and once): this start writes it to `kiln/unverified-start.json`, so the game does not ask again
    /// ([`write_unverified_answer`]). None: the game asks itself when its policy says so.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub unverified_build: Option<String>,
}

/// `kiln/unverified-start.json` for this start: `{"build": <sha256>, "created": <unix seconds>, "nonce": <random hex>}`
/// when the player pressed
/// Continue on the launcher's unverified-build question for it (`request.unverified_build`, modes profile and once),
/// which the core reads and deletes at the start instead of asking again (native/core/src/config.h
/// `launcher_allowed_unverified`: this exe only, at most 10 minutes old). Any other start removes one an earlier start
/// left. The returned nonce must also be in this launch's command line (`--kiln-unverified-start=<nonce>`): a failed
/// Steam handoff or a core that failed before reading the file cannot answer a later Steam Play start.
pub fn write_unverified_answer(game_dir: &std::path::Path, request: &LaunchRequest, now: i64) -> Result<Option<String>> {
    match request.unverified_build.as_deref() {
        Some(sha) if matches!(request.mode, LaunchMode::Profile | LaunchMode::Once) => {
            check_unverified_build(sha)?;
            let nonce = crate::playonce::new_nonce()?;
            let text = serde_json::json!({ "build": sha.to_ascii_lowercase(), "created": now, "nonce": nonce }).to_string();
            crate::util::write_atomic(&game_dir.join(crate::paths::game::UNVERIFIED_START), text.as_bytes())?;
            Ok(Some(nonce))
        }
        _ => clear_unverified_answer(game_dir).map(|()| None),
    }
}

/// Removes `kiln/unverified-start.json` (a start that did not go out, or one without the player's Continue).
pub fn clear_unverified_answer(game_dir: &std::path::Path) -> Result<()> {
    let path = game_dir.join(crate::paths::game::UNVERIFIED_START);
    match std::fs::remove_file(&path) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(crate::util::io_at(&path, "removing")(e)),
    }
}

fn check_unverified_build(sha: &str) -> Result<()> {
    if sha.len() == 64 && sha.bytes().all(|b| b.is_ascii_hexdigit()) {
        Ok(())
    } else {
        Err(Error::invalid("unverifiedBuild must be the game exe's sha256 (64 hex digits)"))
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LaunchResult {
    pub game_id: String,
    pub mode: LaunchMode,
    /// The play-once nonce (echoed in state/boot.json), None for mode profile.
    pub nonce: Option<String>,
    pub backup: Option<SaveBackup>,
    pub uri: String,
    pub started: String,
    /// Mode profile: the activation when the active profile had changed and was written again before the start
    /// (profile::refresh_active), with what it kept in the game folder (`retained`, `keptFiles`, `warnings`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub activation: Option<crate::profile::Activation>,
    /// Notes for the profile selected for this start only. The active profile and its notes stay in place.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub once_warnings: Vec<String>,
    /// (dev.29.17) How the game was started: `steam` (`uri` was opened) or `direct` (the launcher started the exe;
    /// `uri` is empty).
    #[serde(default = "steam_start")]
    pub via: crate::direct::StartMode,
}

fn steam_start() -> crate::direct::StartMode {
    crate::direct::StartMode::Steam
}

/// What asks for the game once the start's files are written: Steam (the URI goes to the opener: the desktop, a test's
/// recorder) or the launcher itself (the command goes to the starter: `direct::spawn`, a test's recorder).
pub enum Starter<'a> {
    Steam(&'a dyn Fn(&str) -> Result<()>),
    Direct(&'a crate::direct::DirectCommand, &'a dyn Fn(&crate::direct::DirectCommand) -> Result<()>),
}

/// `steam://rungameid/<app_id>`
pub fn steam_uri(app_id: u32) -> String {
    format!("steam://rungameid/{app_id}")
}

/// Only non-empty `steam://` URIs without whitespace, quotes, shell/explorer metacharacters or control characters are handed to the desktop.
fn check_uri(uri: &str) -> Result<()> {
    let ok = uri.strip_prefix("steam://").is_some_and(|rest| !rest.is_empty())
        && uri.len() < 512
        && !uri.chars().any(|c| {
            c.is_whitespace()
                || c.is_control()
                || matches!(c, '"' | '\'' | '`' | '<' | '>' | '|' | '^' | '&' | ';' | '$' | '%' | '(' | ')' | '\\' | ',')
        });
    if ok { Ok(()) } else { Err(Error::invalid(format!("not a steam:// URI: {uri:?}"))) }
}

/// What `desktop_open` logs when this launcher has Windows' "prefer system images" rule and hands `steam://` to
/// `explorer.exe` under the desktop's clean shell so Steam does not inherit it.
pub const STEAM_HANDOFF_EXPLORER: &str = "this launcher has Windows' \"prefer system images\" rule from what started it \
    (often an installer): handing steam:// launch to explorer.exe from the desktop instead of ShellExecuteW so Steam \
    does not inherit it";
/// Prefix logged when `explorer.exe` reparenting could not be used and `desktop_open` fell back to `ShellExecuteW`.
pub const STEAM_HANDOFF_FALLBACK: &str = "this launcher has Windows' \"prefer system images\" rule from what started it \
    (often an installer), and could not hand off steam:// via explorer.exe (falling back to ShellExecuteW)";

/// Validates `uri` and hands it to `opener` (tests pass a recorder; `open_uri` passes the desktop).
pub fn open_uri_with(uri: &str, opener: &dyn Fn(&str) -> Result<()>) -> Result<()> {
    check_uri(uri)?;
    opener(uri)
}

/// Validates `uri` and routes a `steam://` handoff: when `prefers_system32` is true, spawns `explorer.exe` under
/// `clean_parent` (the desktop shell without `PreferSystem32Images`) so Steam never inherits the flag; falls back to
/// `shell_open` with a diagnostic note in `notes` if no clean desktop parent exists or starting `explorer.exe` fails.
pub fn desktop_open_with<H>(
    uri: &str,
    prefers_system32: bool,
    clean_parent: &dyn Fn() -> Option<H>,
    spawn_explorer: &dyn Fn(&str, &H) -> Result<()>,
    shell_open: &dyn Fn(&str) -> Result<()>,
    notes: &mut Vec<String>,
) -> Result<()> {
    check_uri(uri)?;
    if prefers_system32 {
        let failed = match clean_parent() {
            Some(parent) => match spawn_explorer(uri, &parent) {
                Ok(()) => {
                    notes.push(STEAM_HANDOFF_EXPLORER.into());
                    return Ok(());
                }
                Err(e) => format!("starting explorer.exe from the desktop failed ({e})"),
            },
            None => "no desktop shell without that rule was there to start it from".to_string(),
        };
        notes.push(format!("{STEAM_HANDOFF_FALLBACK}; {failed}"));
    }
    shell_open(uri)
}

#[cfg(windows)]
fn shell_execute_open(uri: &str) -> Result<()> {
    use windows_sys::Win32::UI::Shell::ShellExecuteW;
    use windows_sys::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;
    let wide = |s: &str| s.encode_utf16().chain(std::iter::once(0)).collect::<Vec<u16>>();
    let (verb, file) = (wide("open"), wide(uri));
    // SAFETY: NUL-terminated UTF-16 strings that outlive the call.
    let h = unsafe {
        ShellExecuteW(std::ptr::null_mut(), verb.as_ptr(), file.as_ptr(), std::ptr::null(), std::ptr::null(), SW_SHOWNORMAL)
    };
    if h as isize <= 32 {
        return Err(Error::new(ErrorCode::Unsupported, format!("ShellExecuteW({uri}) failed ({})", h as isize)));
    }
    Ok(())
}

#[cfg(windows)]
fn explorer_exe() -> std::path::PathBuf {
    let root = std::env::var_os("SystemRoot")
        .or_else(|| std::env::var_os("WINDIR"))
        .filter(|r| !r.is_empty() && std::path::Path::new(r).is_absolute())
        .unwrap_or_else(|| std::ffi::OsString::from(r"C:\Windows"));
    std::path::PathBuf::from(root).join("explorer.exe")
}

#[cfg(windows)]
fn spawn_explorer_uri(uri: &str, parent: &std::os::windows::io::OwnedHandle) -> Result<()> {
    check_uri(uri)?;
    let exe = explorer_exe();
    let dir = exe.parent().unwrap_or_else(|| std::path::Path::new(r"C:\Windows"));
    let out = std::fs::OpenOptions::new()
        .write(true)
        .open("NUL")
        .map_err(|e| Error::new(ErrorCode::Unsupported, format!("opening NUL for explorer.exe: {e}")))?;
    let args = [uri.to_string()];
    // Explorer exits quickly (often with status 1) after handing the URI to the running shell, so drop the handle.
    let _child = crate::server::run::spawn_windows::spawn(&exe, dir, &args, &[], &out, 0, Some(parent))
        .map_err(|e| Error::new(ErrorCode::Unsupported, format!("starting {}: {e}", exe.display())))?;
    Ok(())
}

/// The desktop's opener: `xdg-open` on Linux (spawned detached, reaped on a thread), `ShellExecuteW` on Windows
/// (or `explorer.exe` under `shell_process` when the launcher itself has `PreferSystem32Images`).
/// On Linux it runs without the launcher AppImage's environment ([`crate::hostenv`]): with Steam closed, the URI starts
/// Steam, and a Steam that inherits the AppImage's `PYTHONHOME` cannot run Proton's launch script, so no game starts.
pub fn desktop_open(uri: &str) -> Result<()> {
    #[cfg(windows)]
    {
        let mut notes = Vec::new();
        let res = desktop_open_with(
            uri,
            crate::server::run::spawn_windows::prefers_system32() == Some(true),
            &crate::server::run::spawn_windows::shell_process,
            &spawn_explorer_uri,
            &shell_execute_open,
            &mut notes,
        );
        for note in &notes {
            crate::logs::launcher_note("start", note);
        }
        res
    }
    #[cfg(not(windows))]
    {
        check_uri(uri)?;
        let mut child = crate::hostenv::command("xdg-open")
            .arg(uri)
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .map_err(|e| Error::new(ErrorCode::Unsupported, format!("starting xdg-open: {e}")))?;
        std::thread::spawn(move || {
            let _ = child.wait();
        });
        Ok(())
    }
}

/// Windows: running client started with `PreferSystem32Images`, so Windows skipped `<game>\dinput8.dll` and loaded
/// `System32\dinput8.dll` instead (kiln#241).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PreferSystem32 {
    pub pid: u32,
    pub steam_prefers_system32: Option<bool>,
    pub launcher_prefers_system32: Option<bool>,
}

/// Pure check for whether a running client is blocked by `PreferSystem32Images`: Kiln is in the game folder, neither
/// `boot.json`/`progress.json` nor `proxy.log` is current for this run, and `game_prefers_system32 == Some(true)`.
pub fn detect_prefer_system32(
    pid: u32,
    kiln_installed: bool,
    kiln_booted: bool,
    proxy_log_current: bool,
    game_prefers_system32: Option<bool>,
    steam_prefers_system32: Option<bool>,
    launcher_prefers_system32: Option<bool>,
) -> Option<PreferSystem32> {
    if !kiln_installed || kiln_booted || proxy_log_current || game_prefers_system32 != Some(true) {
        return None;
    }
    Some(PreferSystem32 {
        pid,
        steam_prefers_system32,
        launcher_prefers_system32,
    })
}

/// Whether `pid` has Windows' `PreferSystem32Images` rule (`None` outside Windows or when unreadable).
pub fn pid_prefers_system32(pid: u32) -> Option<bool> {
    #[cfg(windows)]
    {
        crate::server::run::spawn_windows::pid_prefers_system32(pid)
    }
    #[cfg(not(windows))]
    {
        let _ = pid;
        None
    }
}

/// Whether `parent` started at or before `child` (guarding against Windows PID reuse).
#[cfg(any(windows, test))]
fn parent_not_newer(parent: Option<std::time::SystemTime>, child: Option<std::time::SystemTime>) -> bool {
    match (parent, child) {
        (Some(p), Some(c)) => p <= c + Duration::from_secs(2),
        _ => true,
    }
}

/// Whether running `steam.exe` (preferring `game_pid`'s parent when it is `steam.exe`) has `PreferSystem32Images`.
pub fn steam_prefers_system32(game_pid: Option<u32>) -> Option<bool> {
    #[cfg(windows)]
    {
        let steams = crate::proc::find_named("steam.exe").ok()?;
        if let Some(gp) = game_pid
            && let Some(ppid) = crate::proc::parent_pid(gp)
            && steams.iter().any(|p| p.pid == ppid)
            && parent_not_newer(crate::proc::start_time(ppid), crate::proc::start_time(gp))
            && let Some(on) = pid_prefers_system32(ppid)
        {
            return Some(on);
        }
        let mut any_false = false;
        for p in &steams {
            match pid_prefers_system32(p.pid) {
                Some(true) => return Some(true),
                Some(false) => any_false = true,
                None => {}
            }
        }
        any_false.then_some(false)
    }
    #[cfg(not(windows))]
    {
        let _ = game_pid;
        None
    }
}

#[cfg(windows)]
fn kiln_in_game(game_dir: &std::path::Path) -> bool {
    game_dir.join(crate::paths::game::RECEIPT).is_file()
        || matches!(crate::pe::classify_proxy(&game_dir.join(crate::install::PROXY)), Ok(p) if p.kind == crate::pe::ProxyKind::Kiln)
}

/// Active `kiln/play-once.ini` asking for Vanilla (not expired): Windows' loader skips `dinput8.dll` when
/// `PreferSystem32Images` is set, so `play-once.ini` remains unconsumed on disk; a Vanilla launch must never warn.
#[cfg(any(windows, test))]
fn pending_vanilla(game_dir: &std::path::Path, now: i64) -> bool {
    let Ok(bytes) = std::fs::read(game_dir.join(crate::paths::game::PLAY_ONCE)) else { return false };
    crate::playonce::decide_detail(&bytes, now, false, true).status == crate::playonce::PlayOnceStatus::Vanilla
}

/// Selects the running client PID affected by `PreferSystem32Images` across all matching `enshrouded.exe` processes
/// `(pid, parent_pid, prefers_system32, proxy_log_current)`. Returns `None` if any matching process already loaded
/// Kiln's proxy (`proxy_log_current`), or if none carries `PreferSystem32Images`. When both a parent stub and child
/// process exist, prefers the child process.
#[cfg(any(windows, test))]
fn select_prefer_system32_pid(candidates: &[(u32, Option<u32>, Option<bool>, bool)]) -> Option<u32> {
    if candidates.iter().any(|(_, _, _, current)| *current) {
        return None;
    }
    let flagged: Vec<(u32, Option<u32>)> = candidates
        .iter()
        .filter(|(_, _, ps, _)| *ps == Some(true))
        .map(|(pid, ppid, _, _)| (*pid, *ppid))
        .collect();
    if flagged.is_empty() {
        return None;
    }
    flagged
        .iter()
        .rev()
        .find(|(_, ppid)| ppid.is_some_and(|parent| candidates.iter().any(|(pid, _, _, _)| *pid == parent)))
        .or_else(|| flagged.last())
        .map(|(pid, _)| *pid)
}

#[cfg(windows)]
fn any_matching_boot_or_progress_current(install: &GameInstall, procs: &[ProcessInfo]) -> bool {
    let boot_path = install.path.join(crate::paths::game::BOOT_JSON);
    if let Ok(Some(boot)) = crate::state::read_boot(&install.path)
        && procs.iter().any(|p| p.pid == boot.pid)
    {
        let written = std::fs::metadata(&boot_path).and_then(|m| m.modified()).ok();
        if procs.iter().any(|p| p.pid == boot.pid && written_after_start(written, crate::proc::start_time(p.pid))) {
            return true;
        }
    }
    let prog_path = install.path.join(crate::start_progress::PROGRESS_JSON);
    if let Ok(text) = std::fs::read_to_string(&prog_path)
        && let Some(prog) = crate::start_progress::parse_progress(&text)
        && procs.iter().any(|p| p.pid == prog.pid)
    {
        let written = std::fs::metadata(&prog_path).and_then(|m| m.modified()).ok();
        if procs.iter().any(|p| p.pid == prog.pid && written_after_start(written, crate::proc::start_time(p.pid))) {
            return true;
        }
    }
    false
}

/// Inspects the running client for `install`: when Kiln is installed, has not booted (`boot_current || progress_current`
/// false, `proxy.log` not written in this run, not a pending Vanilla start), and Windows started `enshrouded.exe` with
/// `PreferSystem32Images`, returns `Some(PreferSystem32)` with Steam's and the launcher's status. Returns `None` outside
/// Windows.
pub fn client_prefer_system32(install: &GameInstall, boot_current: bool, progress_current: bool) -> Option<PreferSystem32> {
    #[cfg(not(windows))]
    {
        let _ = (install, boot_current, progress_current);
        None
    }
    #[cfg(windows)]
    {
        if install.kind != crate::game::GameKind::Client
            || boot_current
            || progress_current
            || pending_vanilla(&install.path, crate::util::now_unix())
            || !kiln_in_game(&install.path)
        {
            return None;
        }
        let procs = crate::proc::find_game_all(install).ok()?;
        if procs.is_empty() || any_matching_boot_or_progress_current(install, &procs) {
            return None;
        }
        let proxy_log_written = std::fs::metadata(install.path.join(crate::paths::game::PROXY_LOG))
            .and_then(|m| m.modified())
            .ok();
        let candidates: Vec<(u32, Option<u32>, Option<bool>, bool)> = procs
            .iter()
            .map(|p| {
                let started = crate::proc::start_time(p.pid);
                (
                    p.pid,
                    crate::proc::parent_pid(p.pid),
                    pid_prefers_system32(p.pid),
                    written_after_start(proxy_log_written, started),
                )
            })
            .collect();
        let target_pid = select_prefer_system32_pid(&candidates)?;
        detect_prefer_system32(
            target_pid,
            true,
            false,
            false,
            Some(true),
            steam_prefers_system32(Some(target_pid)),
            crate::server::run::launcher_prefers_system32(),
        )
    }
}

/// Hands a steam:// URI to the desktop (xdg-open / ShellExecute).
pub fn open_uri(uri: &str) -> Result<()> {
    open_uri_with(uri, &desktop_open)
}

/// Polls the process list until this install's game runs (Some) or `timeout` passes (None).
pub fn wait_started(install: &GameInstall, timeout: Duration, poll: Duration) -> Result<Option<ProcessInfo>> {
    let t0 = Instant::now();
    loop {
        if let Some(p) = crate::proc::find_game(install)? {
            return Ok(Some(p));
        }
        if t0.elapsed() >= timeout {
            return Ok(None);
        }
        std::thread::sleep(poll.min(timeout.saturating_sub(t0.elapsed())).max(Duration::from_millis(10)));
    }
}

/// Whether `kiln/state/boot.json` belongs to the game process that runs now: the file was written after that process
/// started (`proc::start_time`, 2 s of slack for file-time precision). On Windows its `pid` must also be the pid of this
/// install's running exe (Windows reuses pids quickly: a pid that is merely alive may be another program now). Under
/// Wine/Proton the pid in the file is the game's Windows pid, which the host cannot see, so the times decide alone.
pub fn boot_is_current(install: &GameInstall, boot: &BootJson) -> bool {
    state_file_is_current(install, crate::paths::game::BOOT_JSON, boot.pid)
}

/// The rule of [`boot_is_current`] for any state file the game's process writes with its `pid` (`rel`: relative to the
/// game folder; `kiln/state/progress.json` is judged by it too): this install's game runs, the file was written after
/// that process started, and on Windows the pid is the running exe's.
pub fn state_file_is_current(install: &GameInstall, rel: &str, pid: u32) -> bool {
    let Ok(Some(p)) = crate::proc::find_game(install) else { return false };
    if cfg!(windows) && p.pid != pid {
        return false;
    }
    let written = std::fs::metadata(install.path.join(rel)).and_then(|m| m.modified()).ok();
    written_after_start(written, crate::proc::start_time(p.pid))
}

/// boot.json's write time against the process start; an unknown start counts as current (the process runs and the file
/// is there), an unknown write time as not.
pub(crate) fn written_after_start(written: Option<std::time::SystemTime>, started: Option<std::time::SystemTime>) -> bool {
    match (written, started) {
        (Some(w), Some(s)) => w + Duration::from_secs(2) >= s,
        (Some(_), None) => true,
        (None, _) => false,
    }
}

/// `kiln/state/boot.json` of the running game: current (see `boot_is_current`) and, when `nonce` is given, with that
/// play-once nonce. None otherwise.
pub fn read_boot_for(install: &GameInstall, nonce: Option<&str>) -> Result<Option<BootJson>> {
    let Some(boot) = crate::state::read_boot(&install.path)? else { return Ok(None) };
    if let Some(n) = nonce
        && boot.play_once.as_ref().and_then(|p| p.nonce.as_deref()) != Some(n)
    {
        return Ok(None);
    }
    Ok(boot_is_current(install, &boot).then_some(boot))
}

/// `<data>/installs/<installId>.launch.json`: what the last launch loaded (its kms1), for the save-backup rule.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LastLaunch {
    pub fingerprint: String,
    pub mode: LaunchMode,
    #[serde(default)]
    pub profile_id: Option<String>,
    pub launched: String,
}

fn last_launch_path(dirs: &DataDirs, install: &GameInstall) -> std::path::PathBuf {
    dirs.installs().join(format!("{}.launch.json", install.id))
}

/// The Kiln mods of a game's profile file that are on, each with the folder the game loads it from (a Library entry the
/// game reads through Z:, an absolute path, or Kiln's copy under `<game>/kiln`; a `.kiln` package's file). A path that
/// cannot be mapped to this machine is left out.
pub fn kiln_folders<'a>(install: &GameInstall, file: &'a crate::profile::ProfileFile) -> Vec<(&'a crate::profile::FolderMod, std::path::PathBuf)> {
    file.mods.kiln.iter().filter(|m| m.enabled).filter_map(|m| Some((m, game_path(install, &m.path)?))).collect()
}

/// A path of a game's profile file on this machine, as the game resolves it (native/core/src/profile.cpp `resolve`):
/// an absolute game path mapped to this machine (None when it cannot be), a relative one below `<game>/kiln`.
pub fn game_path(install: &GameInstall, path: &str) -> Option<std::path::PathBuf> {
    if crate::winpath::is_absolute_game_path(path) || path.starts_with('/') {
        crate::winpath::to_host(path, install).ok()
    } else {
        Some(install.path.join(crate::paths::game::KILN).join(path.replace('\\', "/")))
    }
}

/// Whether this game was started through Kiln less than `within` ago (the time its [`LastLaunch`] was written): Steam may
/// still be starting it, and the game reads the mods' files as it does ([`crate::cook`] refuses a cook then).
pub fn started_within(dirs: &DataDirs, install: &GameInstall, within: std::time::Duration) -> bool {
    std::fs::metadata(last_launch_path(dirs, install)).and_then(|m| m.modified()).ok()
        .and_then(|t| std::time::SystemTime::now().duration_since(t).ok())
        .is_some_and(|age| age < within)
}

pub fn last_launch(dirs: &DataDirs, install: &GameInstall) -> Result<Option<LastLaunch>> {
    crate::util::read_json(&last_launch_path(dirs, install))
}

/// kms1 of the legacy layout: the drop-in folders `kiln/mods/<folder>` (without `.disabled`) as kiln entries.
fn dropin_fingerprint(install: &GameInstall) -> String {
    let mut entries = Vec::new();
    for e in std::fs::read_dir(install.path.join(crate::paths::game::DROPIN_KILN)).into_iter().flatten().flatten() {
        let p = e.path();
        if !p.is_dir() || p.join(crate::paths::game::DISABLED_MARKER).exists() {
            continue;
        }
        let version = crate::manifest::read_kiln(&p).map(|m| m.version).unwrap_or_default();
        let id = crate::manifest::read_kiln(&p).map(|m| m.id).unwrap_or_else(|_| e.file_name().to_string_lossy().into_owned());
        entries.push(crate::hash::FingerprintEntry {
            kind: "kiln".into(),
            id,
            version,
            // a drop-in Kiln mod's identity: cooking it does not make another mod set (no save backup for a cook)
            hash: crate::hash::mod_identity(&p).unwrap_or_default(),
        });
    }
    crate::hash::fingerprint(entries)
}

/// The kms1 of what a launch in this mode loads (vanilla and no-mods: the empty set).
pub fn launch_fingerprint(dirs: &DataDirs, install: &GameInstall, request: &LaunchRequest) -> Result<String> {
    Ok(match request.mode {
        LaunchMode::Vanilla | LaunchMode::NoMods => crate::hash::fingerprint([]),
        LaunchMode::Once => {
            let pid = request.profile_id.as_deref().ok_or_else(|| Error::invalid("launch mode once needs a profileId"))?;
            crate::profile::fingerprint(&crate::profile::get(dirs, pid)?)
        }
        LaunchMode::Profile => match crate::profile::read_game_profile(&install.path)? {
            Some(f) => f.fingerprint.unwrap_or_else(|| crate::hash::fingerprint([])),
            None => dropin_fingerprint(install),
        },
    })
}

/// (0.2.0-dev.32.8) Whether this start runs without Kiln's mods, or may: Vanilla and without mods; a start with mods
/// (modes profile and once) on a game build the installed Kiln has no verified record for, when the policy of the
/// client's side is `verified-only` (Kiln stays idle) or `ask` without the player's Continue for this exe in the request
/// (the game asks, and its No starts without mods). A world loaded then loses the Kiln blocks and items in it at its next
/// save, so such a start always backs up first ([`start`]). None: Kiln's mods load (a verified build, policy `any`, the
/// player's Continue), or Kiln's build records are not in the game (no Kiln that could idle).
pub fn without_mods(install: &GameInstall, request: &LaunchRequest) -> Option<crate::saves::WithoutMods> {
    use crate::config::BuildPolicy;
    use crate::saves::WithoutMods;
    match request.mode {
        LaunchMode::Vanilla => return Some(WithoutMods::Vanilla),
        LaunchMode::NoMods => return Some(WithoutMods::NoMods),
        LaunchMode::Profile | LaunchMode::Once => {}
    }
    // the records of the Kiln in the game (what the core decides by), never the runtime the launcher would install
    let build = crate::direct::build_check(install, || None).filter(|b| !b.known)?;
    match build.policy {
        BuildPolicy::VerifiedOnly => Some(WithoutMods::Unverified),
        BuildPolicy::Ask if request.unverified_build.as_deref().is_none_or(|s| !s.eq_ignore_ascii_case(&build.sha256)) => {
            Some(WithoutMods::Ask)
        }
        BuildPolicy::Ask | BuildPolicy::Any => None,
    }
}

/// The launch flow (contracts.md 7) through Steam with explicit save folders (None: the install's) and URI opener.
pub fn play_with(dirs: &DataDirs, install: &GameInstall, request: &LaunchRequest, saves: Option<&[crate::saves::SaveDir]>,
                 opener: &dyn Fn(&str) -> Result<()>) -> Result<LaunchResult> {
    play_via(dirs, install, request, saves, Starter::Steam(opener))
}

/// The launch flow (contracts.md 7) with explicit save folders (None: the install's) and what starts the game.
pub fn play_via(dirs: &DataDirs, install: &GameInstall, request: &LaunchRequest, saves: Option<&[crate::saves::SaveDir]>,
                starter: Starter<'_>) -> Result<LaunchResult> {
    // main's start is the gated one with no check
    play_gated(dirs, install, request, saves, starter, &mut Ungated)
}

/// What a start asks right before its play-once flag, its save backup and Steam or the exe
/// ([`crate::sfi_launch`]): under the game's lock and the lock of each mod folder the start loads, once the profile file of
/// the start is as it should be (the active one written again, or the play-once one written).
pub trait Gate {
    /// Mode once: the play-once profile file this start boots ([`crate::profile::write_once`], or the one this start's
    /// prepare wrote while nothing it was made from changed since).
    fn once_file(&mut self, dirs: &DataDirs, profile_id: &str, install: &GameInstall) -> Result<crate::profile::ProfileFile> {
        crate::profile::write_once(dirs, profile_id, install)
    }
    /// An error refuses the start: nothing is opened or started, no save backup is made, no play-once flag is left.
    fn check(&mut self, at: &GatePoint<'_>) -> Result<()>;
}

/// Where [`Gate::check`] is asked.
pub struct GatePoint<'a> {
    pub dirs: &'a DataDirs,
    pub install: &'a GameInstall,
    pub request: &'a LaunchRequest,
    /// Mode profile: the activation when the active profile was written again for this start.
    pub activation: Option<&'a crate::profile::Activation>,
}

/// No check: main's start.
pub struct Ungated;
impl Gate for Ungated {
    fn check(&mut self, _: &GatePoint<'_>) -> Result<()> {
        Ok(())
    }
}

/// [`play_via`] with `gate` asked right before the start's flag, backup and opener.
pub fn play_gated(dirs: &DataDirs, install: &GameInstall, request: &LaunchRequest, saves: Option<&[crate::saves::SaveDir]>,
                  starter: Starter<'_>, gate: &mut dyn Gate) -> Result<LaunchResult> {
    with_play_lock(dirs, install, |waited| play_locked(dirs, install, request, saves, starter, gate, waited))
}

fn with_play_lock<T>(dirs: &DataDirs, install: &GameInstall, run: impl FnOnce(bool) -> Result<T>) -> Result<T> {
    let available = crate::quick::try_hold(dirs)?;
    let waited = available.is_none();
    let _quick = match available { Some(lock) => lock, None => crate::quick::hold(dirs)? };
    // Clearing an earlier attempt is a write too. Do not clear the approval of a handoff still in flight.
    clear_unverified_answer(&install.path)?;
    run(waited)
}

fn play_locked(dirs: &DataDirs, install: &GameInstall, request: &LaunchRequest, saves: Option<&[crate::saves::SaveDir]>,
               starter: Starter<'_>, gate: &mut dyn Gate, waited: bool) -> Result<LaunchResult> {
    if let Some(p) = crate::proc::check_game(install)? {
        return Err(Error::new(ErrorCode::GameRunning, format!("{} is already running (pid {})", install.exe, p.pid))
            .with_detail(serde_json::json!({ "pid": p.pid })));
    }
    if install.kind != crate::game::GameKind::Client {
        return Err(Error::invalid("launch_play starts the game client; servers start through server_start"));
    }
    if let Some(sha) = request.unverified_build.as_deref() {
        check_unverified_build(sha)?;
    }
    // An install stopped and could not put every file back, or the launcher closed while one changed the folder: a start
    // with Kiln would load half of one Kiln and half of another. Vanilla stays open (Kiln's proxy, old or new, loads
    // nothing then), so the player can still play while Repair is pending.
    if request.mode != LaunchMode::Vanilla && let Some(e) = crate::install::half_refusal(&install.path) {
        return Err(e);
    }
    // Another mod manager deployed EMF or Ultimate ASI Loader over Kiln's proxy again since the last install: said
    // plainly instead of a start without Kiln (every mode but vanilla needs Kiln's proxy, which reads play-once.ini)
    if request.mode != LaunchMode::Vanilla && let Some(e) = crate::install::ual_refusal(&install.path) {
        return Err(e);
    }
    if matches!(request.mode, LaunchMode::Vanilla | LaunchMode::NoMods) {
        let loaders = crate::game_files::loaders_in_game(&install.path)?;
        if !loaders.is_empty() {
            let files = loaders.iter().map(|(id, file)| format!("{file} ({id})")).collect::<Vec<_>>().join(", ");
            return Err(Error::new(ErrorCode::Unsupported, format!(
                "The game still loads {files} from its folder. Switch those mods off and activate the profile first, \
                 then start without mods.")));
        }
    }
    let _ = match saves {
        Some(s) => crate::saves::profile_saves::recover_pending_in(
            dirs,
            install,
            s,
            &|| Ok(crate::proc::check_game(install)?.is_some()),
        )?,
        None => crate::saves::profile_saves::recover_pending(dirs, install)?,
    };
    // A start with mods holds the game's lock until Steam was asked (state::lock_game): no cook writes a mod's files
    // meanwhile (one that runs now is waited for a moment, then the start is refused with a sentence that says so),
    // and a cook asked for right after is refused while the game starts (cook::AFTER_START).
    let _cooks = if matches!(request.mode, LaunchMode::Profile | LaunchMode::Once) {
        crate::state::lock_game(&install.path, std::time::Duration::from_secs(5), &|| false)?
    } else { None };
    // the active profile as it is now: a profile changed since its activation (kilnctl, the profile pages) is
    // written again, or the game would load the mods of the old profile.json
    let activation = if request.mode == LaunchMode::Profile {
        let refresh = || {
            if waited || request.profile_id.is_some() {
                let file = crate::profile::read_game_profile(&install.path)?;
                if file.is_none_or(|f| request.profile_id.as_ref().is_some_and(|id| &f.id != id)) {
                    return Err(Error::new(ErrorCode::Refused, "No matching profile is active. Load your profile in Settings, then press Play again."));
                }
            }
            crate::profile::refresh_active(dirs, install)
        };
        refresh().map_err(|mut e| {
            // a mod changed in its Library folder says what it is and what to do by itself (library::changed_error):
            // "the active profile changed" in front of it would name the wrong thing
            if e.detail.as_ref().is_some_and(|d| d.get("libraryChanged").is_some()) {
                return e;
            }
            let mut detail = match e.detail.take() {
                Some(serde_json::Value::Object(o)) => serde_json::Value::Object(o),
                other => serde_json::json!({ "cause": other }),
            };
            detail["profileNotReady"] = true.into();
            e.detail = Some(detail);
            let msg = format!("the active profile cannot be applied: {}", e.message);
            Error { message: msg, ..e }
        })?
    } else { None };
    // and the lock of each mod folder it loads, until Steam was asked: a Library entry another game loads too may be in
    // that game's cook right now (its own game lock is another). A cook of such a folder refuses while a game that
    // loads it runs or was just started (cook::cook_due).
    // (a start with another profile for once takes them in `start`, once that profile's file is written)
    let _folders = if request.mode == LaunchMode::Profile {
        match crate::profile::read_game_profile(&install.path)? {
            Some(file) => hold_folders(install, &file)?,
            None => Vec::new(),
        }
    } else { Vec::new() };
    // what the re-apply kept in the game folder is the player's to see, also when the start then fails
    // (the gate)
    let mut r = start(dirs, install, request, saves, starter, activation.as_ref(), gate).map_err(|e| match &activation {
        Some(a) => with_activation(e, a),
        None => e,
    })?;
    r.activation = activation;
    Ok(r)
}

/// The cook lock of each Kiln mod folder `file` makes the game load ([`crate::state::lock_cook_folder`]), waited for a
/// moment: Busy while a cook of one of them runs.
fn hold_folders(install: &GameInstall, file: &crate::profile::ProfileFile) -> Result<Vec<crate::state::HeldLock>> {
    let mut held = Vec::new();
    for (m, folder) in kiln_folders(install, file) {
        if !folder.join("assets").is_dir() {
            continue;
        }
        held.push(crate::state::lock_cook_folder(&folder, std::time::Duration::from_secs(5), &|| false,
            &format!("Kiln is cooking {} (for another game that loads the same folder): wait until that is done, then start again.", m.id))?);
    }
    Ok(held)
}

/// An error of a start after the active profile was written again: the activation travels in `detail.activation`.
fn with_activation(mut e: Error, a: &crate::profile::Activation) -> Error {
    let mut d = match e.detail.take() {
        Some(serde_json::Value::Object(o)) => o,
        Some(other) => serde_json::Map::from_iter([("detail".to_string(), other)]),
        None => serde_json::Map::new(),
    };
    d.insert("activation".into(), serde_json::to_value(a).unwrap_or_default());
    e.detail = Some(serde_json::Value::Object(d));
    e
}

/// The start itself (play-once flag, save backup, Steam or the exe), after the profile is as it should be.
// (the gate, asked before the flag)
fn start(dirs: &DataDirs, install: &GameInstall, request: &LaunchRequest, saves: Option<&[crate::saves::SaveDir]>,
         starter: Starter<'_>, activation: Option<&crate::profile::Activation>, gate: &mut dyn Gate) -> Result<LaunchResult> {
    let fingerprint = launch_fingerprint(dirs, install, request)?;
    // 1. the files the proxy reads at this start
    let now = crate::util::now_unix();
    // a start with another profile for once: the lock of each mod folder that profile loads, until Steam was asked (as
    // play_with holds them for the active profile)
    let mut _once_folders = Vec::new();
    let mut once_warnings = Vec::new();
    // (the flag's mode first, then the gate, then the flag)
    let once_mode = match request.mode {
        LaunchMode::Profile => {
            crate::playonce::clear(&install.path)?; // a stale flag must not change Steam's Play-button start
            None
        }
        LaunchMode::Vanilla | LaunchMode::NoMods | LaunchMode::Once => {
            Some(match request.mode {
                LaunchMode::Vanilla => crate::playonce::PlayOnceMode::Vanilla,
                LaunchMode::NoMods => crate::playonce::PlayOnceMode::NoMods,
                _ => {
                    let pid = request.profile_id.as_deref().ok_or_else(|| Error::invalid("launch mode once needs a profileId"))?;
                    let file = gate.once_file(dirs, pid, install)?;
                    once_warnings = crate::profile::native_path_warnings(dirs, install, &file);
                    // before the flag below: without it no start reads that file. A flag an earlier request left would
                    // now name the file just written: it goes with this refusal
                    _once_folders = hold_folders(install, &file).inspect_err(|_| {
                        let _ = crate::playonce::clear(&install.path);
                    })?;
                    crate::playonce::PlayOnceMode::Profile
                }
            })
        }
    };
    // still under the locks, before anything of the start itself is written: a refusal leaves no flag (one an earlier
    // request left would name the files just written) and makes no backup
    if let Err(e) = gate.check(&GatePoint { dirs, install, request, activation }) {
        let _ = crate::playonce::clear(&install.path);
        return Err(e);
    }
    // the player's Continue on the launcher's unverified-build question, for the core of this start (or no answer)
    let unverified_nonce = write_unverified_answer(&install.path, request, now).inspect_err(|_| {
        let _ = crate::playonce::clear(&install.path);
    })?;
    let nonce = match once_mode {
        None => None,
        Some(mode) => {
            let written = crate::playonce::new_nonce().and_then(|nonce| {
                let flag = crate::playonce::PlayOnce { mode, created: now, nonce, profile: None };
                crate::playonce::write(&install.path, &flag).map(|()| flag.nonce)
            });
            Some(written.inspect_err(|_| {
                let _ = clear_unverified_answer(&install.path);
            })?)
        }
    };
    // 2. a save backup when the mod set changes, and (0.2.0-dev.32.8) before every start without Kiln's mods, whatever the
    // last one was: a world loaded then loses its Kiln blocks and items at its next save (a Steam Play start with mods
    // between two Vanilla starts is not in last-launch.json). With Kiln's own records of the worlds, so a restore brings
    // their Kiln content back too.
    let last = last_launch(dirs, install).ok().flatten();
    let without = without_mods(install, request);
    let mut backup = None;
    if !request.skip_backup && (without.is_some() || last.as_ref().is_none_or(|l| l.fingerprint != fingerprint)) {
        let dirs_list = match saves {
            Some(s) => crate::saves::with_kiln_world_dirs(install, s),
            None => crate::saves::backup_dirs(install).unwrap_or_default(),
        };
        if !dirs_list.is_empty() {
            // the backup's `fingerprint` names the Kiln mod set the start loads (kms1): none when it loads no Kiln mod
            // (Vanilla, without mods, Kiln idle on an unverified build), whose kms1 would be the empty set's
            // (`kms1:e3b0c442...`, sha256 of nothing) and read as a hash of no files; `withoutMods` says why
            let loaded = without.is_none_or(|w| !w.loads_no_mods()).then_some(fingerprint.as_str());
            match crate::saves::backup_before_start(dirs, install, &dirs_list, loaded, without) {
                Ok(b) => backup = Some(b),
                Err(e) => {
                    let _ = crate::playonce::clear(&install.path);
                    let _ = clear_unverified_answer(&install.path);
                    return Err(Error::new(e.code, format!("the save backup before the launch failed: {}", e.message)));
                }
            }
        }
    }
    // 3. Steam starts the game (never its config), or the launcher starts the exe itself
    let (uri, via, asked) = match starter {
        Starter::Steam(opener) => {
            let file = if request.mode == LaunchMode::Once { crate::paths::game::PROFILE_ONCE } else { crate::paths::game::PROFILE };
            crate::logs::launcher_event(dirs, "start", &format!("Steam handoff; {}, mode={:?}",
                crate::logs::profile_context(install, file), request.mode));
            // Steam run supports per-launch arguments; rungameid is unchanged for every ordinary start.
            let uri = match &unverified_nonce {
                Some(nonce) => format!("steam://run/{}//--kiln-unverified-start={nonce}/", install.app_id),
                None => steam_uri(install.app_id),
            };
            let r = open_uri_with(&uri, opener);
            (uri, crate::direct::StartMode::Steam, r)
        }
        Starter::Direct(cmd, go) => {
            let mut cmd = cmd.clone();
            if let Some(nonce) = &unverified_nonce {
                cmd.args.push(format!("--kiln-unverified-start={nonce}"));
            }
            (String::new(), crate::direct::StartMode::Direct, go(&cmd))
        }
    };
    if let Err(e) = asked {
        let _ = crate::playonce::clear(&install.path);
        let _ = clear_unverified_answer(&install.path);
        return Err(e);
    }
    let started = crate::util::rfc3339(now);
    let rec = LastLaunch { fingerprint, mode: request.mode, profile_id: request.profile_id.clone(), launched: started.clone() };
    let _ = crate::util::write_json_atomic(&last_launch_path(dirs, install), &rec);
    Ok(LaunchResult { game_id: install.id.clone(), mode: request.mode, nonce, backup, uri, started, activation: None, once_warnings, via })
}

/// Where a direct start's umu-run, Proton or Wine output goes: `<data>/logs/game-start-<installId>.log` (written again at every
/// direct start; the support report reads it).
pub fn direct_log(dirs: &DataDirs, install: &GameInstall) -> std::path::PathBuf {
    dirs.logs().join(format!("game-start-{}.log", install.id))
}

/// The launch flow as the install starts (its record: through Steam, or directly with its Proton/Wine and prefix).
pub fn play(dirs: &DataDirs, install: &GameInstall, request: &LaunchRequest) -> Result<LaunchResult> {
    with_play_lock(dirs, install, |waited| {
        match crate::direct::mode_of(dirs, install) {
            crate::direct::StartMode::Steam => play_locked(dirs, install, request, None, Starter::Steam(&desktop_open), &mut Ungated, waited),
            crate::direct::StartMode::Direct => {
                let roots = crate::steam::roots().unwrap_or_default();
                let cmd = crate::direct::plan(install, &crate::direct::settings(dirs, install), &roots)?;
                let log = direct_log(dirs, install);
                let go = |c: &crate::direct::DirectCommand| crate::direct::spawn(c, Some(&log)).map(|_| ());
                play_locked(dirs, install, request, None, Starter::Direct(&cmd, &go), &mut Ungated, waited)
            }
        }
    })
}

#[cfg(test)]
mod start_tests {
    use super::{
        desktop_open_with, detect_prefer_system32, written_after_start, PreferSystem32, STEAM_HANDOFF_EXPLORER,
        STEAM_HANDOFF_FALLBACK,
    };
    use crate::{Error, ErrorCode};
    use std::cell::RefCell;
    use std::time::{Duration, UNIX_EPOCH};

    #[test]
    fn boot_json_counts_only_when_written_after_the_process_started() {
        let start = UNIX_EPOCH + Duration::from_secs(1_793_970_000);
        assert!(written_after_start(Some(start + Duration::from_secs(5)), Some(start)), "written during the boot");
        assert!(written_after_start(Some(start - Duration::from_secs(1)), Some(start)), "file-time slack");
        assert!(!written_after_start(Some(start - Duration::from_secs(600)), Some(start)), "an earlier run's file");
        assert!(written_after_start(Some(start), None), "start unknown: the running game's file");
        assert!(!written_after_start(None, Some(start)), "no file time");
    }

    #[test]
    fn steam_handoff_routes_via_explorer_when_launcher_prefers_system32() {
        let explorer_uris = RefCell::new(Vec::<String>::new());
        let shell_uris = RefCell::new(Vec::<String>::new());
        let mut notes = Vec::new();
        desktop_open_with(
            "steam://rungameid/1203620",
            true,
            &|| Some(42u32),
            &|u, &h| {
                assert_eq!(h, 42);
                explorer_uris.borrow_mut().push(u.to_string());
                Ok(())
            },
            &|u| {
                shell_uris.borrow_mut().push(u.to_string());
                Ok(())
            },
            &mut notes,
        )
        .unwrap();
        assert_eq!(explorer_uris.borrow().as_slice(), ["steam://rungameid/1203620"]);
        assert!(shell_uris.borrow().is_empty());
        assert_eq!(notes, [STEAM_HANDOFF_EXPLORER]);
    }

    #[test]
    fn steam_handoff_uses_direct_shell_open_when_launcher_does_not_prefer_system32() {
        let explorer_uris = RefCell::new(Vec::<String>::new());
        let shell_uris = RefCell::new(Vec::<String>::new());
        let mut notes = Vec::new();
        desktop_open_with::<u32>(
            "steam://rungameid/1203620",
            false,
            &|| panic!("clean_parent should not be queried when prefers_system32 is false"),
            &|u, _| {
                explorer_uris.borrow_mut().push(u.to_string());
                Ok(())
            },
            &|u| {
                shell_uris.borrow_mut().push(u.to_string());
                Ok(())
            },
            &mut notes,
        )
        .unwrap();
        assert!(explorer_uris.borrow().is_empty());
        assert_eq!(shell_uris.borrow().as_slice(), ["steam://rungameid/1203620"]);
        assert!(notes.is_empty());
    }

    #[test]
    fn steam_handoff_falls_back_with_note_when_no_clean_shell_exists_or_explorer_fails() {
        let shell_uris = RefCell::new(Vec::<String>::new());
        let mut notes = Vec::new();
        desktop_open_with::<u32>(
            "steam://rungameid/1203620",
            true,
            &|| None,
            &|_, _| unreachable!(),
            &|u| {
                shell_uris.borrow_mut().push(u.to_string());
                Ok(())
            },
            &mut notes,
        )
        .unwrap();
        assert_eq!(shell_uris.borrow().len(), 1);
        assert!(notes[0].starts_with(STEAM_HANDOFF_FALLBACK) && notes[0].contains("no desktop shell"), "{notes:?}");

        let mut notes2 = Vec::new();
        desktop_open_with(
            "steam://rungameid/1203620",
            true,
            &|| Some(1u32),
            &|_, _| Err(Error::new(ErrorCode::Unsupported, "denied")),
            &|u| {
                shell_uris.borrow_mut().push(u.to_string());
                Ok(())
            },
            &mut notes2,
        )
        .unwrap();
        assert_eq!(shell_uris.borrow().len(), 2);
        assert!(notes2[0].starts_with(STEAM_HANDOFF_FALLBACK) && notes2[0].contains("denied"), "{notes2:?}");
    }

    #[test]
    fn detect_prefer_system32_reports_only_unbooted_installed_clients_with_flag() {
        // Normal wait: flag is false or unknown -> None
        assert_eq!(detect_prefer_system32(101, true, false, false, Some(false), Some(false), Some(false)), None);
        assert_eq!(detect_prefer_system32(101, true, false, false, None, Some(false), Some(false)), None);
        // Already booted or proxy.log written for this run -> None
        assert_eq!(detect_prefer_system32(101, true, true, false, Some(true), Some(true), Some(false)), None);
        assert_eq!(detect_prefer_system32(101, true, false, true, Some(true), Some(false), Some(false)), None);
        // Kiln not installed -> None
        assert_eq!(detect_prefer_system32(101, false, false, false, Some(true), Some(true), Some(false)), None);
        // Blocked by PreferSystem32 (with steam true and steam false)
        assert_eq!(
            detect_prefer_system32(101, true, false, false, Some(true), Some(true), Some(true)),
            Some(PreferSystem32 { pid: 101, steam_prefers_system32: Some(true), launcher_prefers_system32: Some(true) })
        );
        assert_eq!(
            detect_prefer_system32(102, true, false, false, Some(true), Some(false), Some(false)),
            Some(PreferSystem32 { pid: 102, steam_prefers_system32: Some(false), launcher_prefers_system32: Some(false) })
        );
    }

    #[test]
    fn check_uri_rejects_metacharacters_and_empty_steam_uris() {
        use super::check_uri;
        for ok in [
            "steam://rungameid/1203620",
            "steam://run/1203620//--kiln-unverified-start=0123456789abcdef/",
            "steam://open/keyboard",
        ] {
            assert!(check_uri(ok).is_ok(), "{ok}");
        }
        for bad in [
            "",
            "steam://",
            "https://example.com",
            "steam://run 1",
            "steam://rungameid/1\t2",
            "steam://rungameid/1\n2",
            "steam://x\"&calc",
            "steam://x&calc",
            "steam://x;calc",
            "steam://x|calc",
            "steam://x$calc",
            "steam://%COMSPEC%",
            "steam://a,b",
            "steam://a\\b",
            "steam://a(b)",
        ] {
            assert_eq!(check_uri(bad).unwrap_err().code, ErrorCode::InvalidArgument, "{bad:?}");
        }
    }

    #[test]
    fn select_prefer_system32_handles_multiple_pids_and_pending_vanilla() {
        use super::{parent_not_newer, pending_vanilla, select_prefer_system32_pid};
        // Stub (pid 100) + real child (pid 200) where child loaded Kiln: must NOT trigger
        assert_eq!(select_prefer_system32_pid(&[(100, Some(50), Some(true), false), (200, Some(100), Some(false), true)]), None);
        // Stub (pid 100) + real child (pid 200), neither loaded Kiln: prefers child (pid 200)
        assert_eq!(select_prefer_system32_pid(&[(100, Some(50), Some(true), false), (200, Some(100), Some(true), false)]), Some(200));
        // Unflagged processes (normal start before proxy.log/boot.json exists): None
        assert_eq!(select_prefer_system32_pid(&[(100, Some(50), Some(false), false)]), None);

        // Parent PID timestamp guard against PID reuse
        let t0 = UNIX_EPOCH + Duration::from_secs(1_793_970_000);
        assert!(parent_not_newer(Some(t0 - Duration::from_secs(10)), Some(t0)));
        assert!(!parent_not_newer(Some(t0 + Duration::from_secs(10)), Some(t0)));

        // Pending Vanilla play-once flag suppresses PreferSystem32 while active
        let dir = std::env::temp_dir().join(format!("km-ps32-vanilla-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let now = 1_793_970_000;
        crate::playonce::write(&dir, &crate::playonce::PlayOnce {
            mode: crate::playonce::PlayOnceMode::Vanilla,
            created: now,
            nonce: "0123456789abcdef0123456789abcdef".into(),
            profile: None,
        }).unwrap();
        assert!(pending_vanilla(&dir, now + 5));
        assert!(!pending_vanilla(&dir, now + crate::playonce::MAX_AGE_S + 10));
        crate::playonce::clear(&dir).unwrap();
        assert!(!pending_vanilla(&dir, now + 5));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
