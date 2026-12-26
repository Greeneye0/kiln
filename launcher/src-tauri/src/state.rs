//! Launcher process state shared by the commands: the data dirs, settings, game lookup, and a
//! helper to run blocking crate calls off the async runtime.

use kiln_manage::game::GameInstall;
use kiln_manage::paths::DataDirs;
use kiln_manage::{Error, ErrorCode};
use std::sync::atomic::{AtomicUsize, Ordering};

/// The launcher's data folder for this process (`$KILN_DATA_DIR`, else the pointer's folder, else the platform
/// default; crate::folder): found once and kept until the process ends. Refused while the folder is held (a broken
/// pointer, a move here or in another launcher, a committed move waiting for the restart): the one choke point for
/// commands and background threads.
pub fn dirs() -> Result<DataDirs, Error> {
    if let Some(e) = crate::snapshot::startup::refusal() { return Err(e); }
    crate::folder::current().dirs()
}

/// Closures [`blocking`] runs right now (a move waits for them to end: crate::commands::data_folder).
static IN_FLIGHT: AtomicUsize = AtomicUsize::new(0);
static DRAIN: std::sync::Mutex<()> = std::sync::Mutex::new(());
static DRAINED: std::sync::Condvar = std::sync::Condvar::new();
pub fn wait_for_writers() {
    let mut guard = DRAIN.lock().unwrap_or_else(|e| e.into_inner());
    while in_flight() != 0 { guard = DRAINED.wait(guard).unwrap_or_else(|e| e.into_inner()); }
}

pub fn in_flight() -> usize {
    IN_FLIGHT.load(Ordering::SeqCst)
}

struct Flight;
impl Drop for Flight {
    fn drop(&mut self) {
        let _g = DRAIN.lock().unwrap_or_else(|e| e.into_inner());
        IN_FLIGHT.fetch_sub(1, Ordering::SeqCst);
        DRAINED.notify_all();
    }
}

/// A writer of the data folder outside [`blocking`] and outside a task (a background thread's round, `launcher_log`, the
/// self-update's `update.json`): counted with `blocking`'s work while it lives, so a move waits for it to end. Take it
/// before [`dirs`]: a writer that got the folder before a move's hold is waited for, one that asks after it is refused.
#[must_use]
pub fn writing() -> Writing {
    let _g = DRAIN.lock().unwrap_or_else(|e| e.into_inner());
    IN_FLIGHT.fetch_add(1, Ordering::SeqCst);
    Writing(Flight)
}

/// [`writing`]'s guard.
pub struct Writing(#[allow(dead_code)] Flight);

/// Runs a blocking closure on the blocking pool (file and process work never runs on the IPC thread).
pub async fn blocking<T: Send + 'static>(f: impl FnOnce() -> Result<T, Error> + Send + 'static) -> Result<T, Error> {
    IN_FLIGHT.fetch_add(1, Ordering::SeqCst);
    let flight = Flight;
    let r = tauri::async_runtime::spawn_blocking(move || {
        let _flight = flight;
        crate::process_check::interactive(f)
    });
    r.await.map_err(|e| Error::new(ErrorCode::Internal, format!("worker failed: {e}")))?
}

/// Held while settings.json is read, changed and written (app_settings_set, crate::dialog_folder::remember).
pub fn settings_write() -> std::sync::MutexGuard<'static, ()> {
    static WRITE: std::sync::Mutex<()> = std::sync::Mutex::new(());
    WRITE.lock().unwrap_or_else(|e| e.into_inner())
}

pub fn read_settings() -> Result<crate::commands::app::LauncherSettings, Error> {
    let d = dirs()?;
    Ok(with_choices(&d.root, kiln_manage::util::read_json(&d.settings())?.unwrap_or_default()))
}

/// `settings` as the data folder `root` has them: a switch kept beside the file, too, stays off when the file lost it
/// ([`crate::usage_counts::turned_off`]).
pub(crate) fn with_choices(root: &std::path::Path, mut settings: crate::commands::app::LauncherSettings) -> crate::commands::app::LauncherSettings {
    settings.usage_counts &= !crate::usage_counts::turned_off(root);
    settings
}

/// A known game install by id (`<data>/installs/`; ids are stable per folder).
pub fn game(id: &str) -> Result<GameInstall, Error> {
    let d = dirs()?;
    kiln_manage::game::known(&d)?
        .into_iter()
        .find(|g| g.id == id)
        .ok_or_else(|| Error::not_found(format!("No game '{id}'. Detect or add it on Play.")))
}

/// Where the launcher keeps kiln_manage::filecache's sha256s between runs.
pub fn file_hashes(d: &DataDirs) -> std::path::PathBuf {
    d.root.join("state").join("file-hashes.json")
}

/// Opens a folder, file or https URL with the desktop (xdg-open / explorer). Never waits for it.
pub fn open_external(target: &std::ffi::OsStr) -> Result<(), Error> {
    #[cfg(windows)]
    let mut cmd = std::process::Command::new("explorer");
    // with the session's environment, not the AppImage's: what it opens (a file manager, a browser) is a program of
    // the host (kiln#164: kiln_manage::hostenv::desktop_command)
    #[cfg(not(windows))]
    let mut cmd = kiln_manage::hostenv::desktop_command("xdg-open");
    cmd.arg(target).stdin(std::process::Stdio::null()).stdout(std::process::Stdio::null()).stderr(std::process::Stdio::null());
    cmd.spawn().map(|_| ()).map_err(|e| Error::new(ErrorCode::Unsupported, format!("could not open it: {e}")))
}

// ---------------------------------------------------------------- Steam roots, install state cache

/// Steam roots: what kiln-manage finds (or `$KILN_STEAM_ROOTS`) plus the settings' extra folders.
pub fn steam_roots() -> Vec<kiln_manage::steam::SteamRoot> {
    with_extra_roots(kiln_manage::steam::roots().unwrap_or_default(), read_settings().map(|s| s.steam_roots).unwrap_or_default())
}

/// A save check cannot treat an unreadable settings file as an empty list of extra Steam folders.
pub(crate) fn save_roots() -> Result<Vec<kiln_manage::steam::SteamRoot>, Error> {
    Ok(with_extra_roots(kiln_manage::steam::roots()?, read_settings()?.steam_roots))
}

fn with_extra_roots(mut roots: Vec<kiln_manage::steam::SteamRoot>, extra: Vec<String>) -> Vec<kiln_manage::steam::SteamRoot> {
    for r in extra {
        let p = std::path::PathBuf::from(&r);
        if !roots.iter().any(|x| x.path == p) {
            roots.push(kiln_manage::steam::SteamRoot { flavor: kiln_manage::steam::flavor_of(&p), path: p });
        }
    }
    roots
}

use kiln_manage::install::InstallState;

/// `install::status`. (dev.29) With `switch_back` when the game's Kiln came with a test build of the launcher and this
/// launcher ships an older one (after a switch back to the release: the next Play installs it).
///
/// `fresh` false (game_status, polled by the window): the last answer for this game folder while nothing it is made of
/// looks changed ([`StatusKey`]: kiln/.install.json, the proxy DLL, the game and kiln folders, the runtime bundles)
/// and it is less than [`STATUS_MAX_AGE`] old. The full check looks at every installed file (615 for a client) and
/// reads the runtime bundles: polled every few seconds it kept a player's slow drive busy while the launcher only sat
/// there (a player's report 2026-11-20). `fresh` true (Runtime, after an install): always the full check.
pub fn install_state(install: &GameInstall, fresh: bool) -> Result<InstallState, Error> {
    let d = dirs()?;
    // before it is computed: an answer still being made counts as looked at
    ASKED.lock().unwrap_or_else(|e| e.into_inner()).insert(install.path.clone());
    let key = StatusKey::of(&d, install);
    let mut cache = INSTALL_STATUS.lock().unwrap_or_else(|e| e.into_inner());
    if !fresh
        && let Some(c) = cache.get(&install.path)
        && c.key == key
        && c.at.elapsed() < STATUS_MAX_AGE
    {
        status_checks(false);
        return Ok(c.state.clone());
    }
    drop(cache);
    let st = install_state_now(&d, install)?;
    status_checks(true);
    cache = INSTALL_STATUS.lock().unwrap_or_else(|e| e.into_inner());
    cache.insert(install.path.clone(), CachedStatus { key, at: std::time::Instant::now(), state: st.clone() });
    Ok(st)
}

/// The game folders whose status somebody asked for in this run.
static ASKED: std::sync::LazyLock<std::sync::Mutex<std::collections::HashSet<std::path::PathBuf>>> = std::sync::LazyLock::new(Default::default);

/// The games among `games` whose status somebody asked for: when something every status is made of arrives (the shipped
/// runtime), only those hold an answer that may be out of date. 33.30 computed one for every registered install at every
/// start, a full check each.
pub fn looked_at(games: Vec<GameInstall>) -> Vec<GameInstall> {
    let asked = ASKED.lock().unwrap_or_else(|e| e.into_inner());
    games.into_iter().filter(|g| asked.contains(&g.path)).collect()
}

/// How long [`install_state`] answers from its cache at most.
const STATUS_MAX_AGE: std::time::Duration = std::time::Duration::from_secs(60);

/// What a cached install status was made from: a change in any of these is a full check at once.
#[derive(Debug, Clone, PartialEq)]
struct StatusKey {
    receipt: Option<(std::time::SystemTime, u64)>,
    proxy: Option<(std::time::SystemTime, u64)>,
    game: Option<std::time::SystemTime>,
    kiln: Option<std::time::SystemTime>,
    plugins: Option<std::time::SystemTime>,
    greeneye: Option<(std::time::SystemTime, u64, bool)>,
    bundles: Option<std::time::SystemTime>,
}

impl StatusKey {
    fn of(d: &DataDirs, install: &GameInstall) -> StatusKey {
        let file = |p: std::path::PathBuf| std::fs::metadata(p).ok().and_then(|m| Some((m.modified().ok()?, m.len())));
        let dir = |p: std::path::PathBuf| std::fs::metadata(p).ok().and_then(|m| m.modified().ok());
        let greeneye = std::fs::symlink_metadata(install.path.join(kiln_manage::install::GREENEYE_DLL))
            .ok()
            .and_then(|m| Some((m.modified().ok()?, m.len(), m.is_file())));
        StatusKey {
            receipt: file(install.path.join(kiln_manage::paths::game::RECEIPT)),
            proxy: file(install.path.join(kiln_manage::install::PROXY)),
            game: dir(install.path.clone()),
            kiln: dir(install.path.join("kiln")),
            plugins: dir(install.path.join("kiln/plugins")),
            greeneye,
            bundles: dir(d.runtime()),
        }
    }
}

struct CachedStatus {
    key: StatusKey,
    at: std::time::Instant,
    state: InstallState,
}

static INSTALL_STATUS: std::sync::LazyLock<std::sync::Mutex<std::collections::HashMap<std::path::PathBuf, CachedStatus>>> =
    std::sync::LazyLock::new(|| std::sync::Mutex::new(std::collections::HashMap::new()));

/// Counts full and cached install checks; one launcher.log line per 10 minutes with any, so a support report shows how
/// often the game folder was looked at.
fn status_checks(full: bool) {
    static COUNTS: std::sync::Mutex<(u32, u32, Option<std::time::Instant>)> = std::sync::Mutex::new((0, 0, None));
    let mut c = COUNTS.lock().unwrap_or_else(|e| e.into_inner());
    if full { c.0 += 1 } else { c.1 += 1 }
    let since = *c.2.get_or_insert_with(std::time::Instant::now);
    if since.elapsed() >= std::time::Duration::from_secs(600) {
        let (full, cached) = (c.0, c.1);
        *c = (0, 0, Some(std::time::Instant::now()));
        drop(c);
        crate::commands::app::launcher_log("status", &format!(
            "game folder checks in the last {} min: {full} full (every installed file), {cached} answered from the last one", since.elapsed().as_secs() / 60));
    }
}

pub(crate) fn install_state_now(d: &DataDirs, install: &GameInstall) -> Result<InstallState, Error> {
    let d = d.clone();
    let mut st = kiln_manage::install::status(&d, install)?;
    let shipped = crate::commands::runtime::shipped_version();
    let beta = crate::distribution::beta().is_some();
    let side = match install.kind {
        kiln_manage::game::GameKind::Server => kiln_manage::manifest::RunSide::Server,
        kiln_manage::game::GameKind::Client => kiln_manage::manifest::RunSide::Client,
    };
    let bundles = if shipped.is_some() { crate::pair::bundles(&d).unwrap_or_default() } else { vec![] };
    runtime_policy(&mut st, side, shipped.as_deref(), beta, &bundles);
    Ok(st)
}

pub(crate) fn runtime_policy(st: &mut InstallState, side: kiln_manage::manifest::RunSide, shipped: Option<&str>, beta: bool,
                  bundles: &[kiln_manage::bundle::RuntimeBundle]) {
    // Only the shipped runtime is an automatic release update. Other cached
    // bundles remain explicitly selectable on Runtime, including in unbundled builds.
    if !beta {
        st.upgrade_available = st.receipt.as_ref().and_then(|r| {
            let shipped = shipped?;
            let to = bundles.iter().find(|b| b.version == shipped && b.sides.contains(&side))?;
            if to.version == r.runtime.version { return None; }
            let newer = match bundles.iter().find(|b| b.version == r.runtime.version) {
                Some(installed) => kiln_manage::bundle::compare(to, installed).is_gt(),
                None => kiln_manage::bundle::compare_versions(&to.version, &r.runtime.version).is_gt(),
            };
            newer.then(|| to.version.clone())
        });
    } else if shipped.is_some() {
        // a test build offers the newest bundle there is, the one it belongs to also before it is downloaded
        st.upgrade_available = st.receipt.as_ref().and_then(|r| kiln_manage::install::newer_bundle(r, side, bundles));
    }
    st.switch_back = kiln_manage::install::switch_back(st.receipt.as_ref(), side, shipped, beta, bundles);
}

/// After an install, an update or an uninstall: the next status is a full check. (The id's install is looked up for
/// its folder; an id no longer known clears every cached status.)
pub fn forget_install_state(id: &str) {
    let path = game(id).ok().map(|g| g.path);
    let mut cache = INSTALL_STATUS.lock().unwrap_or_else(|e| e.into_inner());
    match path {
        Some(p) => { cache.remove(&p); }
        None => cache.clear(),
    }
}

/// Every cached install status goes (the shipped runtime arrived: an update may be on offer now).
pub fn forget_install_states() {
    INSTALL_STATUS.lock().unwrap_or_else(|e| e.into_inner()).clear();
}

/// `game::status` with the launcher's Steam roots (same fields as kiln_manage::game::status_with).
pub fn game_status(install: &GameInstall) -> Result<kiln_manage::game::GameStatus, Error> {
    let roots = steam_roots();
    let proc = kiln_manage::proc::find_game(install).ok().flatten();
    let manifest = install.library.as_deref().and_then(|l| kiln_manage::steam::app_manifest(l, install.app_id).ok().flatten());
    let steam_updating = manifest.as_ref().is_some_and(|m| m.updating);
    let steam_update_queued = manifest.as_ref().is_some_and(|m| m.update_queued);
    let steam_build = steam_build_from_manifest(install, manifest);
    let runtime = install_state(install, false)?;
    // this data folder's profile, or another data folder's (a launcher before dev.26 after a move, KILN_DATA_DIR,
    // another launcher): that one is said, never shown as loaded
    let d = dirs()?;
    use kiln_manage::profile::GameProfileOwner as Owner;
    let (active_profile, other_folder_profile) = match kiln_manage::profile::game_profile_owner(&d, install) {
        Ok(Owner::Here { id }) => (Some(id), None),
        Ok(Owner::Elsewhere { id, root }) => (None, Some(kiln_manage::game::OtherFolderProfile { id, root })),
        Ok(Owner::None) | Err(_) => (None, None),
    };
    let boot = kiln_manage::state::read_boot(&install.path).ok().flatten();
    let newer_mods = kiln_manage::game::newer_mods(&d, &runtime, active_profile.as_deref());
    // (dev.29.17) how it starts, and whether Kiln knows the exe's build (the game's records, else the runtime Play installs)
    let client = install.kind == kiln_manage::game::GameKind::Client;
    let start = client.then(|| kiln_manage::direct::mode_of(&d, install));
    let build = kiln_manage::direct::build_check_by(install, |side, sha| crate::pair::knows(side, sha)
        .or_else(|| kiln_manage::direct::bundle_known(&runtime_to_install(&d, install)?, side, sha)));
    Ok(kiln_manage::game::GameStatus {
        id: install.id.clone(),
        running: proc.is_some(),
        pid: proc.as_ref().map(|p| p.pid),
        started: proc.as_ref().and_then(|p| kiln_manage::proc::start_rfc3339(p.pid)),
        steam_updating,
        steam_update_queued,
        runtime,
        active_profile,
        other_folder_profile,
        play_once_pending: install.path.join(kiln_manage::paths::game::PLAY_ONCE).is_file(),
        boot,
        // a direct start sets WINEDLLOVERRIDES itself: Steam's launch options are not this start's
        launch_options: if start == Some(kiln_manage::direct::StartMode::Direct) { None } else { launch_options(install, &roots) },
        newer_mods,
        start,
        build,
        // (0.2.0-dev.32.7) the app manifest's build id now: the install record's is the one seen when it was added
        steam_build,
        // (dev.29.18) OptiScaler next to the game: what Kiln's overlay does with it
        graphics_tools: if client { kiln_manage::game::graphics_tools(&install.path) } else { Vec::new() },
        // (dev.29.18) tools next to which Kiln's frame cap and DLSS settings step aside
        graphics_step_aside: if client { kiln_manage::game::graphics_step_aside(&install.path) } else { Vec::new() },
        // (dev.29.18) state/graphics.json: what Kiln's graphics tools did in the last run ("Now" while it runs)
        graphics_state: kiln_manage::game::graphics_now(install, proc.as_ref().map(|p| p.pid)),
    })
}

/// Reuses the already-read `appmanifest` when `install.library.is_some()` (matching `kiln_manage::game::steam_build_now`),
/// only falling back to `steam_build_now` when `install.library.is_none()`.
fn steam_build_from_manifest(install: &GameInstall, manifest: Option<kiln_manage::steam::AppManifest>) -> Option<String> {
    if install.library.is_some() {
        let m = manifest?;
        if !kiln_manage::steam::same_path(&kiln_manage::steam::canon(&m.install_dir), &kiln_manage::steam::canon(&install.path)) {
            return None;
        }
        m.build_id
    } else {
        kiln_manage::game::steam_build_now(install)
    }
}

/// The runtime zip Play would install into this game: the launcher's shipped one when it has it, else the newest for
/// the side (`direct::build_check` reads its build index while Kiln is not in the game yet).
fn runtime_to_install(d: &DataDirs, install: &GameInstall) -> Option<std::path::PathBuf> {
    let side = match install.kind {
        kiln_manage::game::GameKind::Server => kiln_manage::manifest::RunSide::Server,
        kiln_manage::game::GameKind::Client => kiln_manage::manifest::RunSide::Client,
    };
    // the shipped one by its file name (no zip is opened: the status runs every few seconds; build_check reads the
    // manifest once per file change)
    if let Some(v) = crate::commands::runtime::shipped_version() {
        let p = d.runtime().join(kiln_manage::bundle::file_name(&v));
        if p.is_file() {
            return Some(p);
        }
    }
    kiln_manage::direct::newest_bundle(d, side)
}

/// `game::launch_options_info`, read again only when one of its inputs changed: the Steam roots it reads, the prefix's
/// user.reg (MBs), each Steam user's localconfig.vdf, Steam's config.vdf (the compat tool mapping), the chain and loader
/// files, the prefix's config_info and the build's version file, and what the last start under Proton did (#280:
/// `game::last_proton_start`'s verdict, from the prefix's version, Kiln's dinput8.dll, proxy.log and boot.json, and the
/// time since that start: it turns from pending to "did not load" with no file changed) (game_status runs every few
/// seconds).
fn launch_options(install: &GameInstall, roots: &[kiln_manage::steam::SteamRoot]) -> Option<kiln_manage::game::LaunchOptionsInfo> {
    use kiln_manage::filecache::FileKey;
    use std::sync::{LazyLock, Mutex};
    type Inputs = (String, Option<kiln_manage::game::LastStart>, Vec<(std::path::PathBuf, Option<FileKey>)>);
    static LAST: LazyLock<Mutex<std::collections::HashMap<String, (Inputs, Option<kiln_manage::game::LaunchOptionsInfo>)>>> =
        LazyLock::new(Default::default);
    if install.platform != kiln_manage::game::Platform::Proton {
        return None;
    }
    // the roots it reads launch options from, as launch_options_info picks them (libraryfolders.vdf is small)
    let candidates: Vec<kiln_manage::steam::SteamRoot> = match install.library.as_deref().and_then(|l| kiln_manage::steam::root_of_library(roots, l)) {
        Some(r) => vec![r],
        None => roots.to_vec(),
    };
    let mut files = Vec::new();
    files.push(install.path.join(kiln_manage::paths::game::CHAIN));
    let mut loaders: Vec<std::path::PathBuf> = std::fs::read_dir(&install.path).into_iter().flatten().flatten()
        .filter(|e| e.file_name().to_string_lossy().eq_ignore_ascii_case(kiln_manage::install::ASI_LOADER_NAME))
        .map(|e| e.path()).collect();
    loaders.sort();
    files.extend(loaders);
    if let Some(p) = &install.prefix {
        files.push(p.join("user.reg"));
        if let Some(compatdata) = p.parent() {
            files.push(compatdata.join("config_info"));
            if let Some(tool) = kiln_manage::server::proton::config_info_tool(compatdata) {
                files.push(tool.join("version"));
            }
        }
    }
    // Cache the verdict for version, dinput8.dll, proxy.log and boot.json. If the proxy never
    // writes, the verdict changes when the startup grace expires even though no file changed.
    let last_start = kiln_manage::game::last_proton_start(install).0;
    for r in &candidates {
        files.push(r.path.join("config/config.vdf"));
        let users = r.path.join("userdata");
        files.push(users.clone());
        let mut u: Vec<std::path::PathBuf> = std::fs::read_dir(&users).into_iter().flatten().flatten().map(|e| e.path().join("config/localconfig.vdf")).collect();
        u.sort();
        files.extend(u);
    }
    let what = format!("{:?}|{:?}|{:?}|{:?}|{:?}", install.platform, install.prefix, install.library, install.app_id, candidates.iter().map(|r| &r.path).collect::<Vec<_>>());
    let inputs: Inputs = (what, last_start, files.into_iter().map(|f| { let k = FileKey::of(&f); (f, k) }).collect());
    if let Some((have, info)) = LAST.lock().ok().and_then(|m| m.get(&install.id).cloned())
        && have == inputs
    {
        return info;
    }
    let info = kiln_manage::game::launch_options_info(install, roots);
    if let Ok(mut m) = LAST.lock() {
        m.insert(install.id.clone(), (inputs, info.clone()));
    }
    info
}

/// What [`refuse_running`] says when the process list could not be read (KR-4CX3).
pub const SCAN_FAILED: &str = "Kiln couldn't check whether the game is still running. Close it, then try again.";

/// Refuses while the game runs (activation, install, restore). Fails closed, as the cook does
/// (`kiln_manage::cook::cook_due`): a process list that cannot be read refuses too (KR-4CX3: a runtime went in beside a
/// game that had just hung, which nothing had checked).
pub fn refuse_running(install: &GameInstall) -> Result<(), Error> {
    refuse_scan(kiln_manage::proc::find_game(install).map(|p| p.is_some()))
}

/// [`refuse_running`]'s answer to one look at the process list: a missing reader needs a separate confirmation.
pub(crate) fn refuse_scan(running: kiln_manage::Result<bool>) -> Result<(), Error> {
    match kiln_manage::proc::for_change(running) {
        Ok(false) => Ok(()),
        Ok(true) => Err(Error::new(ErrorCode::GameRunning, "Close the game first.")),
        Err(e) if e.code == ErrorCode::Canceled || kiln_manage::proc::table_unavailable(&e) => Err(e),
        Err(e) => Err(Error::new(ErrorCode::GameRunning, SCAN_FAILED).with_detail(serde_json::json!({ "scan": e.message }))),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn process_table_unknown_needs_a_positive_answer_each_time() {
        let unknown = || Err(Error::new(ErrorCode::ConsentRequired, "Cannot check")
            .with_detail(serde_json::json!({ "kind": "processTableUnavailable" })));
        assert!(refuse_scan(unknown()).is_err());
        kiln_manage::proc::with_closed_check(|| Err(Error::new(ErrorCode::Canceled, "Canceled.")), || {
            assert_eq!(refuse_scan(unknown()).unwrap_err().code, ErrorCode::Canceled);
        });
        kiln_manage::proc::with_closed_check(|| Ok(()), || {
            assert!(refuse_scan(unknown()).is_ok());
            assert!(refuse_scan(Ok(true)).is_err());
            assert!(refuse_scan(Err(Error::new(ErrorCode::Io, "scan failed"))).is_err());
        });
        assert!(refuse_scan(unknown()).is_err());
    }

    #[test]
    fn refuse_running_fails_closed_when_the_process_list_cannot_be_read() {
        assert!(refuse_scan(Ok(false)).is_ok());
        let e = refuse_scan(Ok(true)).unwrap_err();
        assert_eq!((e.code, e.message.as_str()), (ErrorCode::GameRunning, "Close the game first."));
        // KR-4CX3: a scan error is a refusal in plain words, never "not running"
        let e = refuse_scan(Err(Error::new(ErrorCode::Io, "CreateToolhelp32Snapshot: access denied"))).unwrap_err();
        assert_eq!((e.code, e.message.as_str()), (ErrorCode::GameRunning, SCAN_FAILED));
        assert_eq!(e.detail, Some(serde_json::json!({ "scan": "CreateToolhelp32Snapshot: access denied" })), "the cause kept for the log");
    }
    use kiln_manage::game::{GameKind, PathMode, Platform};
    use kiln_manage::steam::{SteamFlavor, SteamRoot};
    use std::path::Path;

    fn put(p: &Path, text: &str) {
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        // through a rename, then the old mtime back: what the cache must not be fooled by
        let t = std::fs::metadata(p).and_then(|m| m.modified()).ok();
        let tmp = p.with_extension("swap");
        std::fs::write(&tmp, text).unwrap();
        std::fs::rename(&tmp, p).unwrap();
        if let Some(t) = t {
            std::fs::File::options().write(true).open(p).unwrap().set_modified(t).unwrap();
        }
    }

    fn localconfig(opts: &str) -> String {
        format!("\"UserLocalConfigStore\"\n{{\n\"Software\"\n{{\n\"Valve\"\n{{\n\"Steam\"\n{{\n\"apps\"\n{{\n\"{}\"\n{{\n\"LaunchOptions\" \"{opts}\"\n}}\n}}\n}}\n}}\n}}\n}}\n", kiln_manage::CLIENT_APP_ID)
    }

    #[test]
    fn release_runtime_offers_do_not_reinstall_a_cached_test_runtime() {
        use kiln_manage::{bundle, install, manifest::RunSide, paths::DataDirs, task::NoProgress};
        struct Tmp(std::path::PathBuf);
        impl Drop for Tmp { fn drop(&mut self) { let _ = std::fs::remove_dir_all(&self.0); } }
        let t = Tmp(std::env::temp_dir().join(format!("kiln-runtime-offers-{}", std::process::id())));
        let _ = std::fs::remove_dir_all(&t.0);
        std::fs::create_dir_all(&t.0).unwrap();
        let dirs = DataDirs::at(t.0.join("data"));
        let make = |tag: &str, epoch| {
            let stage = t.0.join(tag);
            put(&stage.join("kiln-runtime.json"), r#"{"format":1,"kiln":"0.2.0-dev","abi":2,"api":"0.2.0","dotnet":"10.0.14",
                "components":{"core":{"sides":["client","server"],"default":true,"requires":[]}}}"#);
            put(&stage.join("core/kiln/kiln-core.dll"), tag);
            std::fs::create_dir_all(stage.join("core")).unwrap();
            std::fs::write(stage.join("core/dinput8.dll"), kiln_manage::pe::build_test_dll(
                &["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"], b"KilnProxy/2 test\0")).unwrap();
            let zip = bundle::create(&stage, &t.0.join("out"), &bundle::CreateOptions { source_date_epoch: epoch, git: tag.into() }).unwrap();
            bundle::import(&dirs, &zip).unwrap()
        };
        let old = make("aaaaaaa", 1_793_620_800);
        let release = make("bbbbbbb", 1_793_707_200);
        let beta = make("ccccccc", 1_793_793_600);
        let g = GameInstall { id: "runtime-test".into(), kind: GameKind::Client, path: t.0.join("game"), exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None, build_id: None,
            exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
        put(&g.path.join("enshrouded.exe"), "MZ");
        let by = |beta: bool| install::InstallOptions { installer: Some(if beta { "kiln-launcher 0.2.0-dev beta 1" } else { "kiln-launcher 0.2.0-dev" }.into()), ..Default::default() };
        install::install(&dirs, &g, &beta.file, &by(true), &mut NoProgress).unwrap();
        let bundles = bundle::list(&dirs).unwrap();
        let policy = |st: &mut InstallState, shipped, is_beta| runtime_policy(st, RunSide::Client, shipped, is_beta, &bundles);
        let mut st = install::status(&dirs, &g).unwrap();
        policy(&mut st, Some(release.version.as_str()), false);
        assert_eq!(st.switch_back.as_ref().unwrap().to, release.version);
        install::install(&dirs, &g, &release.file, &by(false), &mut NoProgress).unwrap();
        let mut st = install::status(&dirs, &g).unwrap();
        assert_eq!(st.upgrade_available.as_deref(), Some(beta.version.as_str()), "reproduces the raw cache offer");
        assert!(!install::installed_by_test_build(st.receipt.as_ref().unwrap()));
        policy(&mut st, Some(release.version.as_str()), false);
        assert_eq!(st.upgrade_available, None, "release Play and Update game must not take the cached beta");
        assert_eq!(st.switch_back, None);
        install::install(&dirs, &g, &old.file, &by(false), &mut NoProgress).unwrap();
        let mut st = install::status(&dirs, &g).unwrap();
        policy(&mut st, Some(release.version.as_str()), false);
        assert_eq!(st.upgrade_available.as_deref(), Some(release.version.as_str()), "still offers the shipped update when beta is newer");
        let mut st = install::status(&dirs, &g).unwrap();
        policy(&mut st, None, false);
        assert_eq!(st.upgrade_available, None, "an unbundled release cannot identify an automatic update");
        let mut st = install::status(&dirs, &g).unwrap();
        policy(&mut st, Some(beta.version.as_str()), true);
        assert_eq!(st.upgrade_available.as_deref(), Some(beta.version.as_str()));
        assert!(bundles.iter().any(|b| b.version == beta.version && b.file.is_file()), "explicit Runtime selection remains available");
    }

    #[test]
    fn launch_options_are_read_again_when_an_input_changes() {
        let t = std::env::temp_dir().join(format!("kl-launchopts-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        let pfx = t.join("pfx");
        let root = t.join("Steam");
        std::fs::create_dir_all(root.join("steamapps")).unwrap();
        put(&pfx.join("user.reg"), "WINE REGISTRY Version 2\n");
        put(&root.join("userdata/111/config/localconfig.vdf"), &localconfig("%command%"));
        let g = GameInstall {
            id: "g-launchopts".into(), kind: GameKind::Client, path: t.join("game"), exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: Some(pfx.clone()), build_id: None,
            exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
        };
        let roots = vec![SteamRoot { flavor: SteamFlavor::Native, path: root.clone() }];
        let fresh = || kiln_manage::game::launch_options_info(&g, &roots);
        let check = |why: &str| assert_eq!(launch_options(&g, &roots), fresh(), "{why}");
        check("first");
        assert!(!fresh().unwrap().has_dll_override);
        check("unchanged");
        // the prefix gets the override
        put(&pfx.join("user.reg"), "WINE REGISTRY Version 2\n\n[Software\\\\Wine\\\\DllOverrides] 1\n\"dinput8\"=\"native,builtin\"\n");
        assert!(fresh().unwrap().has_dll_override);
        check("user.reg rewritten");
        // launch options edited in Steam
        put(&root.join("userdata/111/config/localconfig.vdf"), &localconfig("WINEDLLOVERRIDES=dinput8=n,b %command%"));
        check("localconfig.vdf rewritten");
        // another Steam user
        put(&root.join("userdata/222/config/localconfig.vdf"), &localconfig("-high %command%"));
        std::fs::remove_dir_all(root.join("userdata/111")).unwrap();
        check("users changed");
        assert_eq!(fresh().unwrap().value.as_deref(), Some("-high %command%"));
        // Activation changes the profile chain without touching Steam's settings.
        std::fs::create_dir_all(g.path.join("kiln")).unwrap();
        std::fs::write(g.path.join("xinput9_1_0.dll"), kiln_manage::pe::build_test_dll(&["IsUltimateASILoader"], b"UAL")).unwrap();
        put(&g.path.join("kiln/chain.ini"), "[profile]\n..\\xinput9_1_0.dll\n");
        assert!(fresh().unwrap().chained_override_missing);
        check("profile placed and chained UAL");
        std::fs::write(g.path.join("xinput9_1_0.dll"), b"another DLL").unwrap();
        check("UAL replaced outside Kiln");
        std::fs::write(g.path.join("xinput9_1_0.dll"), kiln_manage::pe::build_test_dll(&["IsUltimateASILoader"], b"UAL")).unwrap();
        check("UAL restored");
        put(&g.path.join("kiln/chain.ini"), "[profile]\n");
        check("profile disabled UAL");
        let _ = std::fs::remove_dir_all(&t);
    }

    /// #280: a start under Proton with no record of its own yet is pending for `game::PROTON_START_PENDING`, and no file
    /// changes when that window ends: the cached answer must not stay "pending" after it.
    #[test]
    fn launch_options_are_read_again_when_a_pending_start_settles() {
        use std::time::{Duration, SystemTime};
        let t = std::env::temp_dir().join(format!("kl-launchopts-pending-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        let pfx = t.join("pfx");
        let root = t.join("Steam");
        std::fs::create_dir_all(root.join("steamapps")).unwrap();
        let g = GameInstall {
            id: "g-launchopts-pending".into(), kind: GameKind::Client, path: t.join("game"), exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: Some(pfx), build_id: None,
            exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
        };
        let roots = vec![SteamRoot { flavor: SteamFlavor::Native, path: root }];
        let at = |p: &Path, when: SystemTime| std::fs::File::options().write(true).open(p).unwrap().set_modified(when).unwrap();
        let now = SystemTime::now();
        // Kiln's dinput8.dll, the previous start's proxy.log, and a start (the prefix's version) 3 s short of the window
        put(&g.path.join("dinput8.dll"), "MZ");
        at(&g.path.join("dinput8.dll"), now - Duration::from_secs(600));
        put(&g.path.join(kiln_manage::paths::game::PROXY_LOG), "previous start\n");
        at(&g.path.join(kiln_manage::paths::game::PROXY_LOG), now - Duration::from_secs(500));
        put(&t.join("version"), "11.0-100\n");
        at(&t.join("version"), now - (kiln_manage::game::PROTON_START_PENDING - Duration::from_secs(3)));
        assert_eq!(launch_options(&g, &roots).unwrap().last_start, None, "pending");
        std::thread::sleep(Duration::from_secs(4));
        let fresh = kiln_manage::game::launch_options_info(&g, &roots);
        assert_eq!(fresh.as_ref().unwrap().last_start, Some(kiln_manage::game::LastStart::NotLoaded));
        assert_eq!(launch_options(&g, &roots), fresh, "the window passed with no file changed");
        let _ = std::fs::remove_dir_all(&t);
    }

    /// A player with many installs registered (the owner's PC: 25): at a start nothing has been looked at when the shipped
    /// runtime arrives, so nothing is computed for it. 33.30 computed 25 full checks there.
    #[test]
    fn the_shipped_runtimes_arrival_asks_again_only_for_games_looked_at() {
        let games: Vec<GameInstall> = (0..25).map(|i| GameInstall {
            id: format!("g{i}"), kind: GameKind::Client, path: std::env::temp_dir().join(format!("kl-looked-{}-{i}", std::process::id())),
            exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Windows,
            prefix: None, build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
        }).collect();
        assert!(looked_at(games.clone()).is_empty());
        ASKED.lock().unwrap().insert(games[3].path.clone());
        assert_eq!(looked_at(games).iter().map(|g| g.id.as_str()).collect::<Vec<_>>(), ["g3"]);
    }

    #[test]
    fn status_key_changes_when_greeneye_dll_disappears_or_changes() {
        let t = std::env::temp_dir().join(format!("kl-statuskey-ge-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        let dirs = DataDirs::at(t.join("data"));
        std::fs::create_dir_all(dirs.runtime()).unwrap();
        let g = GameInstall {
            id: "g-statuskey-ge".into(), kind: GameKind::Client, path: t.join("game"), exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Windows, prefix: None, build_id: None,
            exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
        };
        let dll = g.path.join(kiln_manage::install::GREENEYE_DLL);
        put(&g.path.join(kiln_manage::paths::game::RECEIPT), "{}");
        put(&dll, "greeneye plugin");
        let k1 = StatusKey::of(&dirs, &g);
        std::fs::remove_file(&dll).unwrap();
        let k2 = StatusKey::of(&dirs, &g);
        assert_ne!(k1, k2, "deleting kiln-greeneye.dll must invalidate cached install status");
        put(&dll, "tampered greeneye plugin");
        let k3 = StatusKey::of(&dirs, &g);
        assert_ne!(k2, k3, "restoring or replacing kiln-greeneye.dll must invalidate cached install status");
        assert_ne!(k1, k3, "different size kiln-greeneye.dll must invalidate cached install status");
        let _ = std::fs::remove_dir_all(&t);
    }

    #[test]
    fn steam_build_reuses_manifest_for_library_installs() {
        let t = std::env::temp_dir().join(format!("kl-steambuild-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        let lib = t.join("SteamLibrary");
        let game_dir = lib.join("steamapps/common/Enshrouded");
        std::fs::create_dir_all(&game_dir).unwrap();
        let g = GameInstall {
            id: "g-steambuild".into(), kind: GameKind::Client, path: game_dir.clone(), exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID, library: Some(lib.clone()), platform: Platform::Windows, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Native, source: "steam".into(),
        };
        let manifest = kiln_manage::steam::AppManifest {
            app_id: g.app_id, name: "Enshrouded".into(), install_dir: game_dir.clone(),
            build_id: Some("123456".into()), state_flags: 4, updating: false, update_queued: false,
        };
        // No appmanifest file exists on disk: returning Some proves we reused `manifest`.
        assert_eq!(steam_build_from_manifest(&g, Some(manifest.clone())).as_deref(), Some("123456"));
        assert_eq!(steam_build_from_manifest(&g, None), None);
        // Mismatched install_dir must return None, matching steam_build_now.
        let other = kiln_manage::steam::AppManifest { install_dir: t.join("other"), ..manifest };
        assert_eq!(steam_build_from_manifest(&g, Some(other)), None);

        // When install.library is None, fall back to steam_build_now (discovers library from path).
        put(
            &lib.join(format!("steamapps/appmanifest_{}.acf", g.app_id)),
            "\"AppState\"\n{\n\"appid\" \"1203620\"\n\"name\" \"Enshrouded\"\n\"installdir\" \"Enshrouded\"\n\"buildid\" \"999999\"\n\"StateFlags\" \"4\"\n}\n",
        );
        let manual = GameInstall { library: None, ..g };
        assert_eq!(steam_build_from_manifest(&manual, None).as_deref(), Some("999999"));
        let _ = std::fs::remove_dir_all(&t);
    }
}
