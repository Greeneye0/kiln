//! Tauri commands: runtime. Names and arguments: docs/kiln/launcher/contracts.md section 9.
//! Bundles on kiln_manage::bundle, install/uninstall/rollback on kiln_manage::install, run as tasks (spawn_task).

use super::TaskId;
use super::app::{spawn_task, to_value};
use crate::state::{blocking, dirs};
use kiln_manage::bundle::{self, RuntimeBundle};
use kiln_manage::game::{GameInstall, GameKind};
use kiln_manage::install::{self, InstallOptions, InstallReceipt, InstallState};
use kiln_manage::manifest::RunSide;
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::{self, ProxyClass};
use kiln_manage::runtime_cleanup::{Cleaned, OldRuntime, Pick};
use kiln_manage::task::Progress;
use kiln_manage::{Error, ErrorCode};
use tauri::path::BaseDirectory;
use tauri::{AppHandle, Manager};

/// The Kiln runtime this launcher ships (tools/launcher/shipped-runtime.sh), as a resource of the app.
pub(crate) const SHIPPED_RUNTIME: &str = "runtime/kiln-runtime.zip";
static SHIPPED_DONE: std::sync::Mutex<bool> = std::sync::Mutex::new(false);
/// The version of the runtime this launcher ships, once [`import_shipped`] read it (None: none shipped, not read yet).
static SHIPPED_VERSION: std::sync::Mutex<Option<String>> = std::sync::Mutex::new(None);

/// (dev.29) The runtime this launcher ships: the game's Kiln follows it after a switch back from a test build
/// (state::install_state, InstallState.switch_back). A launcher that downloads its runtime knows which one it is from
/// the start (crate::pair), so nothing waits for the download to be offered.
pub fn shipped_version() -> Option<String> {
    if let Some(v) = crate::pair::version() {
        return Some(v.to_string());
    }
    SHIPPED_VERSION.lock().unwrap_or_else(|e| e.into_inner()).clone()
}

/// Copies the shipped runtime into `<data>/runtime/`, once per run. A build without one has nothing to copy, and
/// Runtime still takes a dropped zip. Callers wait on the lock, so the list never shows before the copy is done.
pub fn import_shipped(app: &AppHandle) {
    let mut done = SHIPPED_DONE.lock().unwrap_or_else(|e| e.into_inner());
    if std::mem::replace(&mut *done, true) {
        return;
    }
    if crate::pair::version().is_some() {
        // it carries none: one that lies there is an earlier launcher's
        let app = app.clone();
        std::thread::spawn(move || crate::pair::start(&app));
        return;
    }
    let Ok(zip) = app.path().resolve(SHIPPED_RUNTIME, BaseDirectory::Resource) else { return };
    if !zip.is_file() {
        return;
    }
    if let Ok(m) = bundle::read(&zip) {
        *SHIPPED_VERSION.lock().unwrap_or_else(|e| e.into_inner()) = Some(m.version);
    }
    // it writes `runtime/` (also from setup's own thread): a writer a move waits for
    let _writing = crate::state::writing();
    match dirs().and_then(|d| bundle::import_shipped(&d, &zip)) {
        Ok(Some(b)) => eprintln!("shipped Kiln runtime {} added", b.version),
        Ok(None) => {}
        Err(e) => eprintln!("shipped Kiln runtime {}: {e}", zip.display()),
    }
    // a game status made before the shipped runtime was known or copied in said "nothing to update": after a launcher
    // update the "Updated to" notice and Play's note waited for the next poll, which an unfocused window never sends.
    // Fresh game statuses go out now for the games already looked at (the others are computed with it when asked), and the
    // update status with the shipped runtime's version (the only one the window installs by itself after an update).
    crate::state::forget_install_states();
    let app = app.clone();
    std::thread::spawn(move || {
        let games = dirs().and_then(|d| kiln_manage::game::known(&d)).unwrap_or_default();
        for g in crate::state::looked_at(games) {
            crate::watch::emit_status(&app, &g.id);
        }
        if let Some(update) = crate::program::get().self_update {
            update.emit_if_started(&app);
        }
    });
}

#[tauri::command]
pub async fn runtime_list(app: AppHandle) -> Result<Vec<crate::pair::Listed>, Error> {
    blocking(move || {
        import_shipped(&app);
        crate::pair::listed(&dirs()?)
    })
    .await
}

#[tauri::command]
pub async fn runtime_import(path: String) -> Result<RuntimeBundle, Error> {
    blocking(move || crate::pair::import(&dirs()?, std::path::Path::new(&path))).await
}

/// What "Remove old runtimes" lists (kiln_manage::runtime_cleanup).
#[tauri::command]
pub async fn runtime_old(app: AppHandle) -> Result<Vec<OldRuntime>, Error> {
    blocking(move || {
        import_shipped(&app);
        Ok(crate::pair::old_runtimes(&dirs()?, shipped_version()))
    })
    .await
}

/// Removes the runtimes the player ticked, each one looked at again first. What stays is in the answer, not an error.
#[tauri::command]
pub async fn runtime_remove_old(app: AppHandle, files: Vec<Pick>) -> Result<Cleaned, Error> {
    blocking(move || {
        import_shipped(&app);
        let out = crate::pair::remove_old(&dirs()?, shipped_version(), &files)?;
        let names = |v: Vec<&str>| if v.is_empty() { "none".to_string() } else { v.join(", ") };
        super::app::launcher_log("runtime", &format!("the player removed old runtimes: {} ({} bytes); stayed: {}",
            names(out.removed.iter().map(|f| f.file.as_str()).collect()), out.freed, names(out.stayed.iter().map(|f| f.file.as_str()).collect())));
        crate::state::forget_install_states();
        Ok(out)
    })
    .await
}

/// Always fresh (hashes the installed files to list changed ones).
#[tauri::command]
pub async fn runtime_status(game_id: String) -> Result<InstallState, Error> {
    blocking(move || crate::state::install_state(&crate::state::game(&game_id)?, true)).await
}

/// The receipt's `installer`: `kiln-launcher <version>`, and (dev.29) ` beta <n>` from a test build, so a release
/// launcher knows the game's Kiln came with one (kiln_manage::install::installed_by_test_build).
/// A manually selected different runtime gets the ordinary installer name.
fn installer(version: &str) -> Option<String> {
    Some(installer_for_runtime(env!("CARGO_PKG_VERSION"), crate::distribution::beta(), shipped_version().as_deref(), version))
}

fn installer_for_runtime(version: &str, beta: Option<u32>, shipped: Option<&str>, runtime: &str) -> String {
    installer_name(version, beta.filter(|_| shipped == Some(runtime)))
}

fn installer_name(version: &str, beta: Option<u32>) -> String {
    match beta {
        Some(n) => format!("kiln-launcher {version} beta {n}"),
        None => format!("kiln-launcher {version}"),
    }
}

/// The fresh status goes out from its own thread: computing it (hashes, the bundle list, the process list) must not
/// hold the task's end back.
fn after_change(app: &AppHandle, game_id: &str) {
    crate::state::forget_install_state(game_id);
    let (app, id) = (app.clone(), game_id.to_string());
    std::thread::spawn(move || crate::watch::emit_status(&app, &id));
}

fn side_of(g: &GameInstall) -> RunSide {
    match g.kind {
        GameKind::Server => RunSide::Server,
        GameKind::Client => RunSide::Client,
    }
}

/// The task result of an install: the receipt, with `changedBackedUp` (the Kiln files changed by hand that the install
/// replaced; their copies are in the backup) and `backup` (the launcher's copy of the backup folder, or null) added.
pub(crate) fn install_result(receipt: &InstallReceipt, report: &install::InstallReport) -> Result<serde_json::Value, Error> {
    let mut v = to_value(receipt)?;
    if let Some(o) = v.as_object_mut() {
        o.insert("changedBackedUp".into(), serde_json::json!(report.changed_backed_up));
        o.insert("backup".into(), serde_json::json!(report.backup));
        o.insert("restoredShroudforge".into(), serde_json::json!(report.restored_shroudforge));
        o.insert("warnings".into(), serde_json::json!(report.warnings));
    }
    Ok(v)
}

/// After an install: the profile the launcher remembers for the game becomes the active one again
/// ([`kiln_manage::quick::resume_active`]), so a reinstall after an uninstall loads the player's mods without a step.
/// Fails soft: the install stands whatever happens here. The active profile is written again for the runtime the game
/// has now (any install kind). Returns `resumedProfile` (a remembered profile made active), the activation (resumed or
/// written again: what it kept in the game folder) and a note when that could not be done, for the task's result.
pub(crate) fn resume_profile(d: &kiln_manage::paths::DataDirs, g: &GameInstall, p: &mut dyn Progress)
                             -> (Option<String>, Option<kiln_manage::profile::Activation>, Option<String>) {
    let active_before = kiln_manage::profile::read_game_profile(&g.path).ok().flatten().is_some();
    match kiln_manage::quick::resume_active(d, g) {
        Ok(Some(a)) if !active_before => {
            p.report(Some(0.98), &format!("profile {} is active again", a.profile_id));
            (Some(a.profile_id.clone()), Some(a), None)
        }
        Ok(a) => (None, a, None),
        // the game started during the install: the next Play writes the profile again
        Err(e) if e.code == ErrorCode::GameRunning => (None, None, Some(format!("The game is running: the profile is written again for this Kiln at the next Play ({}).", e.message))),
        Err(e) => {
            let note = format!("The active or remembered profile was not written again for this Kiln: {}", e.message);
            p.report(None, &note);
            (None, None, Some(note))
        }
    }
}

/// Puts what [`resume_profile`] found into an install task's result: `resumedProfile`, `activation`, and its note
/// among `warnings`.
pub(crate) fn add_resumed(v: &mut serde_json::Value, (resumed, activation, note): (Option<String>, Option<kiln_manage::profile::Activation>, Option<String>)) {
    if let Some(o) = v.as_object_mut() {
        o.insert("resumedProfile".into(), serde_json::json!(resumed));
        o.insert("activation".into(), serde_json::json!(activation));
        if let Some(note) = note {
            match o.get_mut("warnings").and_then(|w| w.as_array_mut()) {
                Some(w) => w.push(note.into()),
                None => { o.insert("warnings".into(), serde_json::json!([note])); }
            }
        }
    }
}

/// An install only counts when the game folder says so afterwards: the receipt names the bundle's version and parts,
/// and every file it lists has its bytes. Anything else fails the task with what is wrong, as a half-installed Kiln
/// (kiln_manage::install::half_installed).
pub(crate) fn check_applied(g: &GameInstall, version: &str, receipt: &InstallReceipt, p: &mut dyn Progress) -> Result<(), Error> {
    applied(g, version, receipt, p).map_err(install::half_installed)
}

fn applied(g: &GameInstall, version: &str, receipt: &InstallReceipt, p: &mut dyn Progress) -> Result<(), Error> {
    p.report(Some(0.95), "checking the game folder");
    let on_disk = install::read_receipt(&g.path)?
        .ok_or_else(|| Error::new(ErrorCode::Internal, format!("the install ended, but {} has no kiln/.install.json", g.path.display())))?;
    if on_disk.runtime.version != version || on_disk.runtime.components != receipt.runtime.components {
        return Err(Error::new(ErrorCode::Internal, format!(
            "the install ended, but kiln/.install.json says Kiln {} ({}), not {version} ({})",
            on_disk.runtime.version,
            on_disk.runtime.components.join(", "),
            receipt.runtime.components.join(", ")
        )));
    }
    let wrong = install::modified_files(&g.path, &on_disk);
    if !wrong.is_empty() {
        return Err(Error::new(ErrorCode::HashMismatch, format!(
            "Kiln {version} is not fully in the game folder: {} file(s) differ from the install, e.g. {}",
            wrong.len(),
            wrong.iter().take(3).cloned().collect::<Vec<_>>().join(", ")
        ))
        .with_detail(serde_json::json!({ "files": wrong })));
    }
    p.report(Some(1.0), &format!("Kiln {version} is in the game folder ({} files, {})", on_disk.files.len(), on_disk.runtime.components.join(", ")));
    Ok(())
}

/// How long Install, Roll back and Uninstall wait for the game's lock (a start with mods or a cook holds it): as a cook
/// waits for it (`kiln_manage::cook::cook_due`).
const LOCK_WAIT: std::time::Duration = std::time::Duration::from_secs(10);
/// The refusal while the game was started through Kiln within `cook::AFTER_START` (KR-4CX3).
pub(crate) const JUST_STARTED: &str =
    "The game was just started and may still be loading Kiln's files. Close it if it is running, wait two minutes, then try again.";

/// KR-4CX3: Install, Roll back and Uninstall refuse the game as the cook does (`kiln_manage::cook::cook_due`): while it
/// runs, when the process list cannot be read (`state::refuse_running` fails closed), and within `cook::AFTER_START`
/// of a start through Kiln (Steam may still be starting it). Looked at again under the game's lock
/// (`kiln_manage::state::lock_game`): a start with mods holds it until Steam was asked and writes its last start
/// meanwhile, so a start that was underway is seen. The lock is let go before the work: `install::install_report` takes
/// it itself without waiting (and would find it held by this very task), and `install::uninstall_report` removes Kiln's
/// files around its lock file; both look at the process list again themselves (`install::refuse_busy`).
fn refuse_game_busy(d: &DataDirs, g: &GameInstall, stop: &dyn Fn() -> bool) -> Result<(), Error> {
    refuse_game_busy_with(&g.path, stop, &|| crate::state::refuse_running(g),
        &|| kiln_manage::launch::started_within(d, g, kiln_manage::cook::AFTER_START))
}

/// [`refuse_game_busy`] with its two looks given (tests: a process scan that fails, a start just now).
fn refuse_game_busy_with(game_dir: &std::path::Path, stop: &dyn Fn() -> bool, running: &dyn Fn() -> Result<(), Error>,
                         just_started: &dyn Fn() -> bool) -> Result<(), Error> {
    running()?;
    // None: no Kiln in this game yet (a first install), so no start with mods or cook to wait for
    let held = kiln_manage::state::lock_game(game_dir, LOCK_WAIT, stop)?;
    running()?;
    if just_started() {
        return Err(Error::new(ErrorCode::GameRunning, JUST_STARTED));
    }
    drop(held);
    Ok(())
}

/// The bundle of `version` for an install into `g`, with the game closed: the launcher's own runtime is downloaded first
/// when it is not there ([`crate::pair::ready`]), and the game is looked at again after that (it may have been started
/// meanwhile; the download is kept, so the next try goes straight on).
fn ready_for(d: &DataDirs, g: &GameInstall, version: &str, p: &mut dyn Progress) -> Result<crate::pair::Chosen, Error> {
    ready_for_with(d, g, p, |p| crate::pair::ready(d, version, p))
}

/// [`ready_for`] with the getting of the bundle given (tests: a download the game is started during).
fn ready_for_with(d: &DataDirs, g: &GameInstall, p: &mut dyn Progress, get: impl FnOnce(&mut dyn Progress) -> Result<crate::pair::Chosen, Error>)
                  -> Result<crate::pair::Chosen, Error> {
    refuse_game_busy(d, g, &|| p.canceled())?;
    let b = get(p)?;
    if b.fetched {
        refuse_game_busy(d, g, &|| p.canceled())?;
    }
    Ok(b)
}

/// Installs a runtime of the launcher's data folder. `for_start`: a start needs it before its cook (shell/play.ts: a
/// part a mod needs, the launcher's own Kiln after a test build), so it waits for a cook of the game that runs
/// (`commands::cook::turn_of`) instead of being refused after [`LOCK_WAIT`], and no "Cook again" gets between it and
/// the start. An install the player asks for by itself does not wait.
#[tauri::command]
pub async fn runtime_install(app: AppHandle, game_id: String, version: String, options: InstallOptions, for_start: Option<bool>) -> Result<TaskId, Error> {
    let g = blocking({ let id = game_id.clone(); move || crate::state::game(&id) }).await?;
    let (b, manifest) = blocking({ let v = version.clone(); move || crate::pair::find(&dirs()?, &v) }).await?;
    // parts this side cannot take fail now, before the download and the bundle's verify (a minute's work on a slow
    // disk). None: the installer keeps the player's parts and adds new or newly default ones not turned off
    // (resolve_components).
    if let Some(parts) = options.components.as_deref() {
        install::select_components(&manifest, side_of(&g), Some(parts))?;
    }
    let title = format!("Installing Kiln {}", b.kiln);
    let a = app.clone();
    Ok(spawn_task(&app, "runtime_install", title, move |p| {
        let d = dirs()?;
        // held until the install is done, the download of a runtime that is not here yet included
        let _turn = if for_start == Some(true) { Some(super::cook::turn_of(&g, p)?) } else { None };
        let b = ready_for(&d, &g, &version, p)?;
        let p = &mut b.rest(p);
        let mut options = b.options(options);
        options.installer = options.installer.or_else(|| installer(&version));
        let r = install::install_report(&d, &g, &b.bundle.file, &options, p);
        after_change(&a, &game_id);
        let (r, report) = r?;
        check_applied(&g, &version, &r, p)?;
        // A Greeneye-only offer must never activate a remembered, currently inactive profile.
        let resumed = if options.greeneye.is_none() { resume_profile(&d, &g, p) } else { (None, None, None) };
        let mut v = install_result(&r, &report)?;
        add_resumed(&mut v, resumed);
        Ok(v)
    }))
}

#[tauri::command]
pub async fn runtime_uninstall(app: AppHandle, game_id: String) -> Result<TaskId, Error> {
    let g = blocking({ let id = game_id.clone(); move || crate::state::game(&id) }).await?;
    let a = app.clone();
    Ok(spawn_task(&app, "runtime_uninstall", "Uninstalling Kiln".into(), move |p| {
        let d = dirs()?;
        refuse_game_busy(&d, &g, &|| p.canceled())?;
        let r = install::uninstall_report(&d, &g, p);
        after_change(&a, &game_id);
        let r = r?;
        // Keep structured retained paths/reasons in the task result, not only a transient progress line.
        let mut msg = format!("removed {} files", r.removed);
        if !r.restored.is_empty() {
            msg.push_str(&format!("; restored {}", r.restored.join(", ")));
        }
        if !r.kept.is_empty() {
            msg.push_str(&format!("; kept {} changed files", r.kept.len()));
        }
        if let Some(warning) = r.placements.warning() { msg.push_str(&format!("; {warning}")); }
        for kept in &r.placements.kept_files { msg.push_str(&format!("; {kept}")); }
        for warning in &r.warnings { msg.push_str(&format!("; {warning}")); }
        p.report(Some(1.0), &msg);
        to_value(&r)
    }))
}

#[tauri::command]
pub async fn runtime_rollback(app: AppHandle, game_id: String, version: String) -> Result<TaskId, Error> {
    let g = blocking({ let id = game_id.clone(); move || crate::state::game(&id) }).await?;
    let a = app.clone();
    Ok(spawn_task(&app, "runtime_rollback", format!("Rolling back to {version}"), move |p| {
        let d = dirs()?;
        // install::rollback, with the launcher as the receipt's installer
        let b = ready_for(&d, &g, &version, p)?;
        let p = &mut b.rest(p);
        // the player's parts carry over by install::resolve_components (an older bundle without some of them leaves
        // them out instead of failing; their opt-outs stay recorded)
        let options = b.options(InstallOptions { installer: installer(&version), ..Default::default() });
        let r = install::install_report(&d, &g, &b.bundle.file, &options, p);
        after_change(&a, &game_id);
        let (r, report) = r?;
        check_applied(&g, &version, &r, p)?;
        let resumed = resume_profile(&d, &g, p);
        let mut v = install_result(&r, &report)?;
        add_resumed(&mut v, resumed);
        Ok(v)
    }))
}

#[tauri::command]
pub async fn runtime_classify(path: String) -> Result<ProxyClass, Error> {
    blocking(move || pe::classify_proxy(std::path::Path::new(&path))).await
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn manually_selected_runtime_is_not_marked_as_the_betas_runtime() {
        let tag = |shipped, runtime| installer_for_runtime("0.2.0-dev.29", Some(1), shipped, runtime);
        assert_eq!(tag(Some("beta-runtime"), "beta-runtime"), "kiln-launcher 0.2.0-dev.29 beta 1");
        assert_eq!(tag(Some("beta-runtime"), "newer-release"), "kiln-launcher 0.2.0-dev.29");
        assert_eq!(tag(None, "manual-runtime"), "kiln-launcher 0.2.0-dev.29");
    }

    #[test]
    fn a_test_build_names_itself_in_the_receipt() {
        let r = |installer: String| InstallReceipt {
            format: 1, install_id: "x".into(), installed: "2026-11-15T00:00:00Z".into(), updated: None, installer: Some(installer),
            runtime: kiln_manage::install::ReceiptRuntime { version: "0.2.0-dev+1".into(), sha256: None, components: vec![], deselected: None },
            side: RunSide::Client, platform: None, game: None, files: vec![], replaced: vec![], emf_content: None,
        };
        assert_eq!(installer_name("0.2.0-dev", Some(3)), "kiln-launcher 0.2.0-dev beta 3");
        assert_eq!(installer_name("0.2.0-dev", None), "kiln-launcher 0.2.0-dev");
        assert!(install::installed_by_test_build(&r(installer_name("0.2.0-dev", Some(3)))));
        assert!(!install::installed_by_test_build(&r(installer_name("0.2.0-dev", None))));
        // this test binary is no test build
        assert_eq!(installer("any-runtime").as_deref(), Some(concat!("kiln-launcher ", env!("CARGO_PKG_VERSION"))));
    }

    // ---- KR-4CX3: the running-game guard of Install, Roll back and Uninstall, as the cook's ----

    struct Tmp(std::path::PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
    /// A client folder with Kiln in it (`kiln/`: the game's lock is taken there), and the launcher's data folder.
    fn kiln_game(tag: &str) -> (Tmp, DataDirs, GameInstall) {
        let t = Tmp(std::env::temp_dir().join(format!("kl-runtime-guard-{tag}-{}", std::process::id())));
        let _ = std::fs::remove_dir_all(&t.0);
        let game = t.0.join("game");
        std::fs::create_dir_all(game.join("kiln")).unwrap();
        std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();
        let g = GameInstall {
            id: format!("guard-{tag}"), kind: GameKind::Client, path: game, exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID,
            library: None, platform: kiln_manage::game::Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None,
            path_mode: kiln_manage::game::PathMode::Copy, source: "manual".into(),
        };
        let d = DataDirs::at(t.0.join("data"));
        (t, d, g)
    }
    /// The game's last start through Kiln (`kiln_manage::launch`'s `<data>/installs/<id>.launch.json`), `ago` back.
    fn started(d: &DataDirs, g: &GameInstall, ago: std::time::Duration) {
        let f = d.installs().join(format!("{}.launch.json", g.id));
        std::fs::create_dir_all(f.parent().unwrap()).unwrap();
        std::fs::write(&f, b"{}").unwrap();
        std::fs::File::options().write(true).open(&f).unwrap().set_modified(std::time::SystemTime::now() - ago).unwrap();
    }
    /// The game's lock is free again (what the installer then takes itself, without waiting).
    fn lock_free(g: &GameInstall) -> bool {
        kiln_manage::state::lock_game(&g.path, std::time::Duration::ZERO, &|| false).is_ok()
    }

    #[test]
    fn a_failing_process_scan_refuses_install_rollback_and_uninstall() {
        let (_t, _d, g) = kiln_game("scan");
        let scan_fails = || crate::state::refuse_scan(Err(Error::new(ErrorCode::Io, "CreateToolhelp32Snapshot failed")));
        let e = refuse_game_busy_with(&g.path, &|| false, &scan_fails, &|| false).unwrap_err();
        assert_eq!(e.code, ErrorCode::GameRunning, "{e:?}");
        assert_eq!(e.message, crate::state::SCAN_FAILED);
        assert!(lock_free(&g), "refused before the lock: nothing held");
        // the scan fails only once the lock is held (a start was underway): refused too, and the lock let go
        let looks = std::cell::Cell::new(0);
        let second_fails = || { looks.set(looks.get() + 1); if looks.get() == 1 { Ok(()) } else { scan_fails() } };
        let e = refuse_game_busy_with(&g.path, &|| false, &second_fails, &|| false).unwrap_err();
        assert_eq!((e.code, looks.get()), (ErrorCode::GameRunning, 2), "looked again under the lock: {e:?}");
        assert!(lock_free(&g));
        // the game found running under the lock
        let looks = std::cell::Cell::new(0);
        let runs_then = || { looks.set(looks.get() + 1); crate::state::refuse_scan(Ok(looks.get() > 1)) };
        let e = refuse_game_busy_with(&g.path, &|| false, &runs_then, &|| false).unwrap_err();
        assert_eq!((e.code, e.message.as_str()), (ErrorCode::GameRunning, "Close the game first."));
    }

    #[test]
    fn a_start_within_after_start_refuses_and_the_lock_is_let_go_for_the_installer() {
        let (_t, d, g) = kiln_game("started");
        // no start on record (and the game not running: this folder's exe never ran): allowed, the lock free again so
        // install_report / uninstall_report can take it without waiting
        refuse_game_busy(&d, &g, &|| false).unwrap();
        assert!(lock_free(&g));
        started(&d, &g, std::time::Duration::from_secs(5));
        let e = refuse_game_busy(&d, &g, &|| false).unwrap_err();
        assert_eq!((e.code, e.message.as_str()), (ErrorCode::GameRunning, JUST_STARTED));
        assert!(lock_free(&g), "a refusal lets the lock go too");
        started(&d, &g, kiln_manage::cook::AFTER_START + std::time::Duration::from_secs(30));
        refuse_game_busy(&d, &g, &|| false).unwrap();
        // a first install: no Kiln in the folder yet, so no lock to take; the checks still run
        std::fs::remove_dir_all(g.path.join("kiln")).unwrap();
        started(&d, &g, std::time::Duration::ZERO);
        assert_eq!(refuse_game_busy(&d, &g, &|| false).unwrap_err().message, JUST_STARTED);
    }

    #[test]
    fn a_game_started_during_the_runtimes_download_is_refused_after_it() {
        let (_t, d, g) = kiln_game("download");
        let chosen = |fetched| {
            let bundle = RuntimeBundle { version: "0.2.0-dev+x".into(), kiln: "0.2.0-dev".into(), file: "x.zip".into(), sha256: String::new(),
                created: None, sides: vec![], components: vec![], parts: vec![] };
            crate::pair::Chosen::new(bundle, None, fetched)
        };
        let p = &mut kiln_manage::task::NoProgress;
        // the game is closed the whole time
        assert!(ready_for_with(&d, &g, p, |_| Ok(chosen(true))).unwrap().fetched);
        // a start while it downloads: nothing is installed under the running game
        let e = ready_for_with(&d, &g, p, |_| { started(&d, &g, std::time::Duration::ZERO); Ok(chosen(true)) }).err().unwrap();
        assert_eq!((e.code, e.message.as_str()), (ErrorCode::GameRunning, JUST_STARTED));
        // and one that was started before is refused before anything is downloaded
        assert_eq!(ready_for_with(&d, &g, p, |_| unreachable!("it downloaded")).err().unwrap().code, ErrorCode::GameRunning);
    }

    #[test]
    fn a_held_game_lock_is_waited_for_and_a_cancel_ends_the_wait() {
        let (_t, d, g) = kiln_game("held");
        let held = kiln_manage::state::lock_game(&g.path, std::time::Duration::ZERO, &|| false).unwrap().expect("a game with Kiln");
        // a start or a cook holds the lock: the task's Cancel ends the wait at once (no hang, no deadlock)
        let e = refuse_game_busy(&d, &g, &|| true).unwrap_err();
        assert_eq!(e.code, ErrorCode::Canceled, "{e:?}");
        drop(held);
        refuse_game_busy(&d, &g, &|| false).unwrap();
    }
}
