//! Tauri commands: Crucible, the modpack platform (kiln_manage::crucible; docs/kiln/launcher/crucible.md, "The launcher's
//! Crucible client"). Receiving and new unlisted shares need no sign-in; account-owned shares use the Community relay
//! session as the Bearer key, sent to Crucible's API only). kiln:// links (`kiln://crucible/<CODE>`) arrive with the
//! launcher's own start (held until the window is up) or, from a later start while this launcher runs (crate::instance),
//! through `<data>/crucible/inbox/`; the event `kiln://crucible-link` says they wait.
//!
//! Crucible is on only when a signing key is known: compiled in (`kiln_manage::crucible::KEYS`, empty until the owner
//! approves the service's key) or, in debug builds and builds with the `crucible-dev` feature, a local service named by
//! `KILN_CRUCIBLE_DEV` (`api=http://127.0.0.1:<port>/kiln/crucible/api/v1 cdn=http://127.0.0.1:<port>/<bucket> key=<base64>`).

use super::TaskId;
use super::app::{launcher_log, spawn_task, to_value};
use crate::instance::{INSTANCE, Queued};
use crate::state::{blocking, dirs, game};
use kiln_manage::crucible::{self, Crucible, CruciblePack, Endpoints, links};
use kiln_manage::net::Transport;
use kiln_manage::{Error, ErrorCode};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::sync::{LazyLock, Mutex, OnceLock};
use tauri::{AppHandle, Emitter};

/// `{count}` kiln:// links wait (`crucible_links`).
pub const LINK_EVENT: &str = "kiln://crucible-link";

static VERSION: OnceLock<String> = OnceLock::new();
static LINKS: LazyLock<Mutex<Vec<String>>> = LazyLock::new(|| Mutex::new(Vec::new()));
/// Packs as the last preview showed them (version id -> pack): the creator for "Always trust".
static SEEN: LazyLock<Mutex<BTreeMap<String, CruciblePack>>> = LazyLock::new(|| Mutex::new(BTreeMap::new()));
/// The last update check (game id -> when, what).
static UPDATES: LazyLock<Mutex<BTreeMap<String, (std::time::Instant, Vec<crucible::UpdateAvailable>)>>> = LazyLock::new(|| Mutex::new(BTreeMap::new()));

/// The launcher's version as Crucible's User-Agent names it (Pack Studio's publish too).
pub(crate) fn launcher_version() -> String {
    version()
}

fn version() -> String {
    VERSION.get().cloned().unwrap_or_else(|| env!("CARGO_PKG_VERSION").to_string())
}

/// Where Crucible is, and the transport that reaches it.
pub(crate) fn service() -> Result<(Endpoints, Box<dyn Transport>), Error> {
    #[cfg(any(debug_assertions, feature = "crucible-dev"))]
    if let Ok(spec) = std::env::var("KILN_CRUCIBLE_DEV")
        && !spec.trim().is_empty()
    {
        let (ep, t) = crucible::dev::from_spec(&spec)?;
        return Ok((ep, Box::new(t)));
    }
    Ok((Endpoints::production(), Box::new(kiln_manage::net::UreqTransport::new())))
}

fn enabled() -> Result<(Endpoints, Box<dyn Transport>), Error> {
    let (ep, t) = service()?;
    if !ep.enabled() {
        return Err(Error::new(ErrorCode::Unsupported, "Crucible is not available in this version of Kiln yet."));
    }
    Ok((ep, t))
}

/// What the UI needs to know before it shows any Crucible surface.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CrucibleStatus {
    pub enabled: bool,
    pub dev: bool,
    pub api: String,
    pub signed_in: bool,
    pub account: Option<StatusAccount>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StatusAccount {
    pub id: String,
    pub name: String,
}

#[tauri::command]
pub async fn crucible_status() -> Result<CrucibleStatus, Error> {
    blocking(|| {
        let (ep, _) = service()?;
        let account = super::community::session_account();
        Ok(CrucibleStatus {
            enabled: ep.enabled(),
            dev: ep.dev,
            api: ep.api.clone(),
            signed_in: super::community::session_key().is_some(),
            account: account.map(|a| StatusAccount { id: a.id, name: a.name }),
        })
    })
    .await
}

/// A code or link -> the pack preview. A pack still uploading rejects with `busy` and `{uploading, pack}` in detail.
#[tauri::command]
pub async fn crucible_open(game_id: Option<String>, target: String) -> Result<crucible::Preview, Error> {
    blocking(move || {
        let (ep, t) = enabled()?;
        let d = dirs()?;
        let g = game_id.as_deref().map(game).transpose().ok().flatten();
        let c = Crucible::new(&ep, t.as_ref(), &version());
        let (p, _) = crucible::preview(&d, &c, &target, g.as_ref())?;
        SEEN.lock().unwrap().insert(p.version.id.clone(), p.pack.clone());
        Ok(p)
    })
    .await
}

/// Install and play (a task; result `crucible::InstallResult`). The UI starts the game once it ends.
#[tauri::command]
pub async fn crucible_install(app: AppHandle, game_id: Option<String>, request: crucible::InstallRequest) -> Result<TaskId, Error> {
    if !request.consent {
        return Err(Error::new(ErrorCode::ConsentRequired, "This pack contains mods, including code, from other people: confirm first."));
    }
    let (g, d, count) = blocking(move || {
        let g = game_id.as_deref().map(game).transpose()?;
        let count = crate::state::read_settings().map(|s| s.crucible_stats).unwrap_or(false);
        Ok((g, dirs()?, count))
    })
    .await?;
    let owner = SEEN.lock().unwrap().get(&request.target).and_then(|p| p.owner.clone());
    let title = format!("Installing a Crucible pack ({})", request.target);
    Ok(spawn_task(&app, "crucible_install", title, move |p| {
        let (ep, t) = enabled()?;
        let c = Crucible::new(&ep, t.as_ref(), &version());
        let r = crucible::install(&d, &c, g.as_ref(), &request, owner.as_ref(), count, p)?;
        launcher_log("crucible", &format!("installed {} {} as profile {}", r.instance.name, r.instance.version, r.profile.id));
        UPDATES.lock().unwrap().clear();
        to_value(r)
    }))
}

/// "Download missing mods" of a pack profile.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RepairArgs {
    pub profile: String,
    /// A pack installed from a file: the file of its installed version (the dropped .kilnpack).
    #[serde(default)]
    pub path: Option<std::path::PathBuf>,
}

/// Downloads what a pack profile loads from its installed version and the Library lacks back into the Library (a task;
/// result `pack::RepairResult`): from Crucible for a Crucible instance (crucible::repair), from the given file for one
/// installed from a file (pack::repair). Writes only the Library: no profile, version or setting changes, no activation,
/// allowed while the game runs.
#[tauri::command]
pub async fn crucible_repair(app: AppHandle, game_id: Option<String>, request: RepairArgs) -> Result<TaskId, Error> {
    let _ = game_id;
    let d = blocking(dirs).await?;
    let title = format!("Downloading the missing mods of {}", request.profile);
    Ok(spawn_task(&app, "crucible_repair", title, move |p| {
        let from_crucible = kiln_manage::modpack::pack::instance(&d, &request.profile)?
            .is_some_and(|i| i.crucible.as_ref().is_some_and(|c| c.version.is_some()));
        let r = if from_crucible && request.path.is_none() {
            let (ep, t) = enabled()?;
            let c = Crucible::new(&ep, t.as_ref(), &version());
            crucible::repair(&d, &c, &request.profile, p)?
        } else {
            let source = request.path.clone().map(|path| kiln_manage::modpack::ModpackSource::Path { path, sha256: None });
            kiln_manage::modpack::pack::repair(&d, &kiln_manage::modpack::pack::RepairRequest { profile: request.profile.clone(), source, allow_http: false }, p)?
        };
        launcher_log("crucible", &format!("repaired profile {}: {} back in the Library, {} still missing", r.profile, r.imported.len(), r.left.len()));
        to_value(r)
    }))
}

/// "Update your profile from the pack" for a pack the player made here (the preview's `own`).
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OwnUpdateArgs {
    /// The Studio pack's id (`own.studio`).
    pub studio: String,
    /// The Crucible version shown (pv_...).
    #[serde(default)]
    pub target: Option<String>,
    /// A dropped .kilnpack of the pack instead.
    #[serde(default)]
    pub path: Option<std::path::PathBuf>,
}

/// The pack's own profile takes the mods of the version shown (a task; result `pack::OwnUpdate`): from Crucible
/// (crucible::own_update: the files checked as an install does) or from the dropped file (studio::update_own_from). A
/// save backup of each game the profile is loaded on and a copy of the profile come first; nothing is activated or
/// started, the settings stay the profile's.
#[tauri::command]
pub async fn crucible_own_update(app: AppHandle, game_id: Option<String>, request: OwnUpdateArgs) -> Result<TaskId, Error> {
    let _ = game_id;
    let d = blocking(dirs).await?;
    let title = format!("Updating your profile from the pack {}", request.studio);
    Ok(spawn_task(&app, "crucible_own_update", title, move |p| {
        let r = match (&request.target, &request.path) {
            (_, Some(path)) => kiln_manage::modpack::studio::update_own_from(&d, &request.studio, path, None, p)?,
            (Some(target), None) => {
                let (ep, t) = enabled()?;
                let c = Crucible::new(&ep, t.as_ref(), &version());
                crucible::own_update(&d, &c, &request.studio, target, p)?
            }
            (None, None) => return Err(Error::new(ErrorCode::InvalidArgument, "name the version (target) or the pack file (path)")),
        };
        launcher_log("crucible", &format!("profile {} updated from its pack {}: {} added, {} updated, {} removed, backup {}", r.profile.id, request.studio, r.added.len(), r.updated.len(), r.removed.len(), r.backup.display()));
        to_value(r)
    }))
}

/// Instances with a newer version on Crucible (cached 5 minutes; `force` asks again).
#[tauri::command]
pub async fn crucible_updates(game_id: Option<String>, force: Option<bool>) -> Result<Vec<crucible::UpdateAvailable>, Error> {
    blocking(move || {
        let key = game_id.unwrap_or_default();
        if force != Some(true)
            && let Some((at, v)) = UPDATES.lock().unwrap().get(&key)
            && at.elapsed() < std::time::Duration::from_secs(300)
        {
            return Ok(v.clone());
        }
        let (ep, t) = service()?;
        if !ep.enabled() {
            return Ok(Vec::new());
        }
        let c = Crucible::new(&ep, t.as_ref(), &version());
        let v = crucible::updates(&dirs()?, &c)?;
        UPDATES.lock().unwrap().insert(key, (std::time::Instant::now(), v.clone()));
        Ok(v)
    })
    .await
}

/// The newest version of an instance's pack, downloaded and planned (nothing written yet).
#[tauri::command]
pub async fn crucible_update_plan(profile_id: String) -> Result<crucible::CrucibleUpdatePlan, Error> {
    blocking(move || {
        let (ep, t) = enabled()?;
        let c = Crucible::new(&ep, t.as_ref(), &version());
        crucible::update_plan(&dirs()?, &c, &profile_id, &mut kiln_manage::task::NoProgress)
    })
    .await
}

/// Update (a task; result `pack::UpdateOutcome`; error `conflict` with the plan in detail). Never starts the game:
/// with the game closed the profile is updated and written into each game it is loaded on, so Play just starts; while a
/// game runs with it, the new mods go into the Library and the update waits for the next Play (`waiting`).
#[tauri::command]
pub async fn crucible_update(app: AppHandle, game_id: Option<String>, request: crucible::UpdateRequest) -> Result<TaskId, Error> {
    if !request.consent {
        return Err(Error::new(ErrorCode::ConsentRequired, "This pack contains mods, including code, from other people: confirm first."));
    }
    let _ = game_id;
    let d = blocking(dirs).await?;
    let title = format!("Updating a Crucible pack ({})", request.version_id);
    Ok(spawn_task(&app, "crucible_update", title, move |p| {
        let (ep, t) = enabled()?;
        let c = Crucible::new(&ep, t.as_ref(), &version());
        let r = crucible::update_now(&d, &c, &request, &mut super::pack::game_runs, p)?;
        super::pack::log_outcome(&request.profile, &r);
        UPDATES.lock().unwrap().clear();
        to_value(r)
    }))
}

/// Share to Crucible (a task; result `crucible::ShareResult`). New signed-out shares use native owner capabilities;
/// existing account-owned shares still use the Community session. Owner keys never cross IPC.
#[tauri::command]
pub async fn crucible_share(app: AppHandle, game_id: Option<String>, request: crucible::ShareRequest) -> Result<TaskId, Error> {
    let (d, g, key) = blocking(move || {
        enabled()?;
        let key = super::community::session_key();
        let g = game_id.as_deref().map(game).transpose().ok().flatten();
        Ok((dirs()?, g, key))
    })
    .await?;
    let title = "Sharing to Crucible".to_string();
    Ok(spawn_task(&app, "crucible_share", title, move |p| {
        let (ep, t) = enabled()?;
        let c = Crucible::new(&ep, t.as_ref(), &version()).with_session(key);
        let r = crucible::share(&d, &c, &request, g.as_ref(), p)?;
        launcher_log("crucible", &format!("shared profile {} as {} version {}", request.profile, r.pack.id, r.version.number));
        to_value(r)
    }))
}

/// What a profile was shared as, and whether it changed since (the "Pack changed" pill).
#[tauri::command]
pub async fn crucible_shared(profile_id: String) -> Result<Option<crucible::SharedState>, Error> {
    blocking(move || crucible::shared(&dirs()?, &profile_id)).await
}

// ------------------------------------------------------------------------------------------------- servers (0.2.0-dev.32.37)

/// (Pawz) What a server's pack for its players holds now (kiln_manage::server::players_pack::plan): its mods from the
/// Library, the client-only mods picked for players, the settings files and game settings it carries, what it leaves out.
#[tauri::command]
pub async fn server_players_pack(server_id: String) -> Result<kiln_manage::server::players_pack::Plan, Error> {
    blocking(move || kiln_manage::server::players_pack::plan(&dirs()?, &kiln_manage::server::instance::get(&server_id)?)).await
}

/// Sets the mods only players need in a server's pack (by kind and id; each from the Library) and the pack's name
/// (None or empty: "Server pack"; the pack is never named after the server by itself).
#[tauri::command]
pub async fn server_players_pack_set(server_id: String, client_mods: Vec<kiln_manage::server::players_pack::ModPick>, title: Option<String>)
    -> Result<kiln_manage::server::players_pack::Setup, Error> {
    blocking(move || {
        let inst = kiln_manage::server::instance::get(&server_id)?;
        kiln_manage::server::players_pack::set_setup(&dirs()?, &inst.id, client_mods, title)
    })
    .await
}

/// Shares a server's pack for its players to Crucible (a task; result `crucible::ShareResult`): the code players install
/// before they join. The next share is the pack's next version under the same code.
#[tauri::command]
pub async fn crucible_share_server(app: AppHandle, server_id: String, title: Option<String>) -> Result<TaskId, Error> {
    let (d, key) = blocking(move || {
        enabled()?;
        Ok((dirs()?, super::community::session_key()))
    })
    .await?;
    Ok(spawn_task(&app, "crucible_share_server", "Sharing the server's pack to Crucible".to_string(), move |p| {
        let (ep, t) = enabled()?;
        let c = Crucible::new(&ep, t.as_ref(), &version()).with_session(key);
        let inst = kiln_manage::server::instance::get(&server_id)?;
        if inst.runner == kiln_manage::server::instance::ServerRunner::Rented {
            // the settings as the server has them now (read only), then the pack
            super::rented::read_players_settings(&inst.id, &mut kiln_manage::server::instance::Scaled { inner: p, from: 0.0, to: 0.1 })?;
        }
        let r = crucible::share_server(&d, &c, &inst, title.as_deref(), None, p)?;
        launcher_log("crucible", &format!("shared server {} as {} version {}", inst.id, r.pack.id, r.version.number));
        to_value(r)
    }))
}

/// What a server's pack was shared as, and whether its mods or settings changed since.
#[tauri::command]
pub async fn crucible_server_shared(server_id: String) -> Result<Option<crucible::SharedState>, Error> {
    blocking(move || crucible::shared_server(&dirs()?, &kiln_manage::server::instance::get(&server_id)?)).await
}

/// (Pawz) A Crucible code (or link) for a server: the pack's preview and what putting it on the server changes there (a
/// task; result `crucible::ServerPreview`). Downloads what the Library lacks of the pack's server part; the server does
/// not change.
#[tauri::command]
pub async fn crucible_server_preview(app: AppHandle, server_id: String, target: String) -> Result<TaskId, Error> {
    let d = blocking(move || {
        enabled()?;
        dirs()
    })
    .await?;
    Ok(spawn_task(&app, "crucible_server_preview", format!("Reading the Crucible pack {target}"), move |p| {
        let (ep, t) = enabled()?;
        let c = Crucible::new(&ep, t.as_ref(), &version());
        let inst = kiln_manage::server::instance::get(&server_id)?;
        let r = crucible::server_preview(&d, &c, &inst, &target, p)?;
        SEEN.lock().unwrap().insert(r.preview.version.id.clone(), r.preview.pack.clone());
        to_value(r)
    }))
}

/// Puts a Crucible pack version (from [`crucible_server_preview`]) on a server (a task; result
/// `pack::ServerInstallResult`): the server's mods become the pack's server part (the launcher's others into its
/// backups, Undo), its settings files into `kiln/config`, its game settings into enshrouded_server.json. Refused while
/// the server runs; `consent` must be true (the pack holds code from other people); `answers` as `studio_server_pack`.
#[tauri::command]
pub async fn crucible_server_put(app: AppHandle, server_id: String, version_id: String, consent: bool,
                                 answers: Option<kiln_manage::server::manage::ExactOptions>) -> Result<TaskId, Error> {
    if !consent {
        return Err(Error::new(ErrorCode::ConsentRequired, "This pack contains mods, including code, from other people: confirm first."));
    }
    let d = blocking(move || {
        enabled()?;
        dirs()
    })
    .await?;
    Ok(spawn_task(&app, "crucible_server_put", "Putting a Crucible pack on the server".to_string(), move |p| {
        let (ep, t) = enabled()?;
        let c = Crucible::new(&ep, t.as_ref(), &version());
        let inst = kiln_manage::server::instance::get(&server_id)?;
        let r = crucible::put_on_server(&d, &c, &inst, &version_id, answers.clone().unwrap_or_default(), p)?;
        launcher_log("crucible", &format!("put Crucible version {version_id} on server {}", inst.id));
        to_value(r)
    }))
}

#[tauri::command]
pub async fn crucible_trust() -> Result<Vec<crucible::Trust>, Error> {
    blocking(|| Ok(crucible::trusted(&dirs()?))).await
}

#[tauri::command]
pub async fn crucible_trust_set(id: String, name: String, trusted: bool) -> Result<(), Error> {
    blocking(move || crucible::set_trust(&dirs()?, &id, &name, trusted)).await
}

/// kiln:// links that arrived since the last call (drained).
#[tauri::command]
pub async fn crucible_links() -> Result<Vec<String>, Error> {
    Ok(std::mem::take(&mut *LINKS.lock().unwrap()))
}

/// "Come back after installing Kiln" (DESIGN 1.3): the first start with this data folder, and a pack code the download
/// carried (the Windows installer's note beside the launcher, or the AppImage's name). Asked once by the UI at start.
#[tauri::command]
pub async fn crucible_resume() -> Result<links::Resume, Error> {
    blocking(|| Ok(links::resume(&dirs()?, launcher_exe().ok().as_deref()))).await
}

/// "Got a code?" and its Paste button, and the start's pack link when `crucible_resume` says a pack waits: the
/// clipboard's text, read here (the OS clipboard through arboard) and not by the webview, so WebView2 never asks the
/// player for clipboard access. Only text that may be a Crucible code or link crosses into the UI (the field's own
/// check, `crucibleTarget`, decides); anything else is None. Never logged, never kept.
#[tauri::command]
pub async fn crucible_clipboard() -> Result<Option<String>, Error> {
    blocking(|| Ok(clipboard_target(read_clipboard_text()))).await
}

fn read_clipboard_text() -> Option<String> {
    arboard::Clipboard::new().ok()?.get_text().ok()
}

/// The clipboard's text when it may be a Crucible code or link (a superset of the UI's `crucibleTarget`: a code with
/// any separators, a share, pack or kiln:// link, with or without https://, a version id), trimmed; None otherwise.
fn clipboard_target(text: Option<String>) -> Option<String> {
    let t = text?.trim().to_string();
    if t.is_empty() || t.chars().count() > 200 {
        return None;
    }
    let code: String = t.chars().filter(|c| !c.is_whitespace() && !matches!(c, '-' | '_' | '.')).collect();
    let ok = crucible::parse_code(&code).is_some()
        || crucible::parse_target(&t).is_some()
        || (!t.contains("://") && crucible::parse_target(&format!("https://{t}")).is_some());
    ok.then_some(t)
}

// ---------------------------------------------------------------- links arriving

/// The link this process was started with (`link_entry`): held in memory until this launcher's window can take it
/// (`start`), then given to it once, or handed to the launcher that runs (`pass_on`).
static HELD: Mutex<Option<String>> = Mutex::new(None);

/// `main` calls this for `--link <url>` (or a bare kiln:// argument), before Tauri and before the data folder's gates
/// open: `state::dirs()` refuses until the beta copy is safe (crate::snapshot::startup; up to 0.2.0-dev.31.3 the link
/// was lost here). Which launcher takes the link is crate::instance's to find out. A link this version does not know
/// goes the same way and the window says so; up to 0.2.0-dev.33.25 it opened one more launcher, without a word.
pub fn link_entry(url: &str) {
    *HELD.lock().unwrap() = Some(url.to_string());
}

/// The link this process was started with, into the inbox of the launcher that runs.
pub(crate) fn pass_on(d: &kiln_manage::paths::DataDirs) -> Result<Option<Queued>, Error> {
    let Some(url) = HELD.lock().unwrap().clone() else { return Ok(None) };
    // too long for the inbox, or with characters no link has: no version opens it
    let file = links::queue(d, &url).or_else(|_| links::queue(d, links::UNKNOWN))?;
    Ok(Some((file, || *HELD.lock().unwrap() = None)))
}

/// What the gate's opening (`start`) found.
struct GateOpen {
    /// The link this process was started with (at most once in a process), as this version knows it (links::known).
    held: Option<String>,
    /// The data folder is usable (else nothing more runs, as before).
    folder: bool,
}

/// The gate is open (lib.rs `after_snapshot`): the start's own link, and the instance lock unless another launcher has it.
fn gate_open() -> GateOpen {
    let held = HELD.lock().unwrap().take().map(|url| links::known(&url).to_string());
    let Ok(d) = dirs() else { return GateOpen { held, folder: false } };
    let mut inst = INSTANCE.lock().unwrap();
    if inst.is_none() {
        *inst = links::acquire_instance(&d).ok().flatten();
    }
    GateOpen { held, folder: true }
}

/// One round of the links thread: the inbox, read only by the launcher with the instance lock ([`reader`]).
fn links_round() -> Vec<String> {
    if !reader() { return Vec::new(); }
    inbox_round()
}

/// This process holds the instance lock, or takes it now: the launcher that had it when this window's gate opened has
/// ended since. Without that a second window stayed without a reader for good: a link handed to the launcher that
/// ended, in its last moments before its next round, waited in the inbox for the next start, and the next start for a
/// link opened another window. Read-only while the lock file is there; never while the folder is held or the beta
/// copy's gate is closed, or once this launcher is on its way out.
fn reader() -> bool {
    if crate::instance::leaving() {
        return false;
    }
    let mut inst = INSTANCE.lock().unwrap();
    if inst.is_some() {
        return true;
    }
    let taken = {
        let _writing = crate::state::writing();
        let Ok(d) = dirs() else { return false };
        match links::find_instance(&d) {
            Ok(links::Found::Free(Some(i))) => Some(i),
            Ok(links::Found::Free(None)) => links::acquire_instance(&d).ok().flatten(),
            Ok(links::Found::Running) | Err(_) => None,
        }
    };
    let got = taken.is_some();
    *inst = taken;
    drop(inst);
    if got {
        launcher_log("crucible", "this window takes kiln:// links from now on: the launcher that had them ended");
    }
    got
}

/// One look into the inbox (the reader's round). Its files are removed once read: a writer of the data folder that a
/// move or a restore of the beta copy waits for, refused while the folder is held.
fn inbox_round() -> Vec<String> {
    let _writing = crate::state::writing();
    dirs().map(|d| links::take(&d)).unwrap_or_default()
}

/// Links for `crucible_links` (the newest 20 wait); how many wait now.
fn keep(got: Vec<String>) -> usize {
    let mut l = LINKS.lock().unwrap();
    l.extend(got);
    if l.len() > 20 {
        let n = l.len() - 20;
        l.drain(..n);
    }
    l.len()
}

/// Route each kind to its own review UI and bring the window to the front.
fn to_window(app: &AppHandle, got: Vec<String>) {
    let (datapacks, rest): (Vec<_>, Vec<_>) = got.into_iter().partition(|url| kiln_manage::datapack::accepted(url));
    // the window that asks about a mod link also says when Kiln cannot open one (shell/ModLinkHost.tsx)
    let (mods, crucible): (Vec<_>, Vec<_>) = rest.into_iter().partition(|url| kiln_manage::install_link::accepted(url) || url == links::UNKNOWN);
    if mods.iter().any(|url| url == links::UNKNOWN) {
        launcher_log("links", "a kiln:// link this version does not know was not opened; the window says so");
    }
    if !mods.is_empty() {
        super::mod_link::hold(app, mods);
    }
    if !crucible.is_empty() {
        let count = keep(crucible);
        let _ = app.emit(LINK_EVENT, serde_json::json!({ "count": count }));
    }
    if !datapacks.is_empty() {
        super::datapack::hold(app, datapacks);
    }
    // also out of the tray (0.2.0-dev.32.9: the tray's state and the page's countdown follow)
    crate::tray::show_window(app);
}

/// Starts (once, when the gate opens): the link this process was started with goes to the window, the instance lock,
/// the kiln:// registration, and the links thread: the inbox is read only by the launcher that
/// holds the lock (a second window never takes a link the other one was given), and a second window takes the lock
/// over once that launcher ended ([`reader`]).
pub fn start(app: &AppHandle) {
    let _ = VERSION.set(app.package_info().version.to_string());
    let open = gate_open();
    if let Some(url) = open.held {
        launcher_log("links", "the link this launcher was started with goes to the window");
        to_window(app, vec![url]);
    }
    if !open.folder {
        return;
    }
    // a build nobody packaged, or a launcher with a data folder of its own, takes the links from no other launcher
    let guest = tauri::utils::platform::bundle_type().is_none()
        || crate::folder::current().located().is_ok_and(|l| l.source == kiln_manage::paths::RootSource::Env);
    if service().is_ok_and(|(ep, _)| !ep.dev)
        && let Ok(exe) = launcher_exe()
        && links::takes_links(&exe, guest, links::registered().as_deref())
    {
        match links::register(&exe) {
            Ok(true) => launcher_log("links", "registered for kiln:// links"),
            Ok(false) => {}
            Err(e) => launcher_log("links", &format!("kiln:// links not registered: {}", e.message)),
        }
    }
    let app = app.clone();
    let _ = std::thread::Builder::new().name("kiln links".into()).spawn(move || loop {
        let got = links_round();
        if !got.is_empty() {
            launcher_log("links", &format!("{} Kiln link(s) arrived from another start", got.len()));
            to_window(&app, got);
        }
        std::thread::sleep(std::time::Duration::from_millis(500));
    });
}

/// Tests: what the window of this launcher is given now (crate::instance).
#[cfg(test)]
pub(crate) fn test_links() -> Vec<String> {
    gate_open().held.into_iter().chain(links_round()).collect()
}

/// The program the system should start for a link: the AppImage itself when run as one.
fn launcher_exe() -> Result<std::path::PathBuf, Error> {
    if let Some(a) = std::env::var_os("APPIMAGE").filter(|a| !a.is_empty()) {
        return Ok(a.into());
    }
    std::env::current_exe().map_err(|e| Error::new(ErrorCode::Io, format!("where is the launcher? {e}")))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_clipboard_reaches_the_ui_only_when_it_may_be_a_pack() {
        let some = |s: &str| clipboard_target(Some(s.to_string()));
        // codes, as players copy them
        assert_eq!(some(" H7QK-3MZP\n").as_deref(), Some("H7QK-3MZP"));
        assert_eq!(some("h7qk3mzp").as_deref(), Some("h7qk3mzp"));
        assert_eq!(some("h7qk 3mzp").as_deref(), Some("h7qk 3mzp"));
        assert_eq!(some("H7QK.3MZP").as_deref(), Some("H7QK.3MZP"));
        // links: share, public pack, kiln://, without the scheme; a version id
        for t in [
            "https://frostdev.io/kiln/crucible/p/H7QK-3MZP",
            "frostdev.io/kiln/crucible/p/H7QK-3MZP",
            "https://frostdev.io/kiln/crucible/ember-run",
            "kiln://crucible/H7QK-3MZP",
            "kiln://crucible/pack/ember-run",
            "pv_abc123",
        ] {
            assert_eq!(some(t).as_deref(), Some(t), "{t}");
        }
        // anything else stays out of the webview
        for t in ["", "   ", "a shopping list", "hunter2", "https://example.com/p/H7QK-3MZP", "H7QK-3MZ0", "https://frostdev.io/kiln"] {
            assert_eq!(some(t), None, "{t:?}");
        }
        assert_eq!(some(&format!("H7QK-3MZP{}", " ".repeat(200))).as_deref(), Some("H7QK-3MZP"), "trimmed first");
        assert_eq!(some(&"x".repeat(201)), None);
        assert_eq!(clipboard_target(None), None, "an empty or unreadable clipboard");
    }

    const LINK: &str = "kiln://crucible/H7QK-3MZP";

    /// A start for a link as `main` runs it in every production build: the process's data folder is opened (its lock
    /// taken shared), the beta copy's gate is still "preparing" (a test run's would be "ready": that hid the bug), no
    /// window yet. The link state of the process goes with it.
    struct LinkStart {
        root: std::path::PathBuf,
        dirs: kiln_manage::paths::DataDirs,
        gate: crate::snapshot::startup::TestGate,
        _serial: crate::folder::TestGuard,
    }

    impl Drop for LinkStart {
        fn drop(&mut self) {
            HELD.lock().unwrap().take();
            INSTANCE.lock().unwrap().take();
            LINKS.lock().unwrap().clear();
            let _ = std::fs::remove_dir_all(&self.root);
        }
    }

    fn link_start(tag: &str, before: impl FnOnce(&std::path::Path)) -> LinkStart {
        let serial = crate::folder::test_serial();
        let root = std::env::temp_dir().join(format!("kl-crucible-link-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        before(&root);
        let folder = std::sync::Arc::new(crate::folder::Folder::open(kiln_manage::paths::DataEnv {
            kiln_data_dir: Some(root.clone().into()), ..Default::default()
        }));
        crate::folder::replace(folder);
        let gate = crate::snapshot::startup::TestGate::preparing();
        LinkStart { dirs: kiln_manage::paths::DataDirs::at(root.clone()), root, gate, _serial: serial }
    }

    fn waiting() -> Vec<String> {
        tauri::async_runtime::block_on(crucible_links()).unwrap()
    }

    /// 0.2.0-dev.31.3 (a player's report, Somamint): a pack link that started the launcher showed no preview. `main`
    /// called `link_entry` before the gate opened, `state::dirs()` refused, and the link was dropped.
    #[test]
    fn a_link_that_starts_the_launcher_reaches_its_window_once_the_gate_opens() {
        let s = link_start("cold", |_| {});
        assert!(crate::state::dirs().is_err(), "the production start: the gate is not open yet");
        let before = crate::commands::data_folder::tests::tree(&s.root);
        link_entry(LINK);
        assert_eq!(crate::commands::data_folder::tests::tree(&s.root), before, "nothing is written before the gate opens");
        assert!(waiting().is_empty(), "nothing for the window before the gate opens");
        // lib.rs after_snapshot: the gate is open, `start` gives the window what waits
        s.gate.open();
        let open = gate_open();
        assert!(open.folder && INSTANCE.lock().unwrap().is_some(), "this launcher holds the instance lock: later links come to it");
        keep(open.held.into_iter().collect());
        assert_eq!(waiting(), [LINK], "the preview opens with the start's link");
        // once: neither a second look nor the inbox has it again
        let again = gate_open();
        assert!(again.held.is_none());
        assert!(inbox_round().is_empty());
        assert!(waiting().is_empty());
        // a second start for a link finds this launcher running
        assert!(matches!(links::find_instance(&s.dirs).unwrap(), links::Found::Running));
    }

    #[test]
    fn a_link_for_the_running_launcher_goes_to_its_inbox_once() {
        let s = link_start("warm", |_| {});
        assert!(pass_on(&s.dirs).unwrap().is_none(), "a start without a link hands nothing over");
        link_entry(LINK);
        let (file, forget) = pass_on(&s.dirs).unwrap().unwrap();
        assert!(file.exists() && HELD.lock().unwrap().is_some(), "this start has it until the other one does");
        forget();
        assert!(HELD.lock().unwrap().is_none());
        assert_eq!(links::take(&s.dirs), [LINK], "the running launcher's reader takes it, once");
        assert!(links::take(&s.dirs).is_empty());
    }

    /// Up to 0.2.0-dev.33.25 each of these opened one more launcher, which showed nothing.
    #[test]
    fn a_link_this_version_does_not_know_reaches_the_window_as_unknown() {
        let s = link_start("unknown", |_| {});
        let long = format!("kiln://{}", "a".repeat(100_000));
        for link in ["kiln://crucible/one/two/three", "kiln://later", "kiln:later", "kiln://a b", long.as_str()] {
            link_entry(link);
            let (_, forget) = pass_on(&s.dirs).unwrap().unwrap();
            assert_eq!(links::take(&s.dirs), [links::UNKNOWN], "the running launcher's window");
            let gate = crate::snapshot::startup::TestGate::preparing();
            gate.open();
            assert_eq!(gate_open().held.as_deref(), Some(links::UNKNOWN), "or this one's");
            forget();
        }
    }

    /// The start of a link as `main` goes on with it (crate::instance).
    fn opens_its_window() -> bool {
        link_entry(LINK);
        crate::instance::hand_over("0.2.0-dev", &[], true)
    }

    /// The handoff writes only while nothing else may change the folder. Another launcher holds the data-folder lock
    /// exclusively (a move, the beta copy's capture or restore), a restore stopped half way, or this start will remove an
    /// unfinished move's partial copy: nothing is written, the start shows why, as any start would.
    #[test]
    fn a_link_start_writes_nothing_while_the_folder_is_held() {
        // another launcher moves the folder or protects the beta copy (the data-folder lock, exclusive)
        let mut exclusive = None;
        let s = link_start("elsewhere", |root| {
            exclusive = kiln_manage::data_folder::DataLock::exclusive(root).unwrap();
        });
        assert!(exclusive.is_some());
        assert_eq!(crate::folder::current().hold(), crate::folder::Hold::Elsewhere);
        let running = links::acquire_instance(&s.dirs).unwrap().unwrap();
        let before = crate::commands::data_folder::tests::tree(&s.root);
        assert!(opens_its_window(), "the window shows that the folder is held");
        assert_eq!(crate::commands::data_folder::tests::tree(&s.root), before);
        drop((running, exclusive, s));

        // a restore of the beta copy stopped half way
        let s = link_start("restore", |root| {
            std::fs::create_dir_all(root.join("snapshots/restore-beta")).unwrap();
            std::fs::write(root.join("snapshots/restore-beta/journal.json"), r#"{"format":1,"files":{}}"#).unwrap();
        });
        let running = links::acquire_instance(&s.dirs).unwrap().unwrap();
        let before = crate::commands::data_folder::tests::tree(&s.root);
        assert!(opens_its_window());
        assert_eq!(crate::commands::data_folder::tests::tree(&s.root), before);
        drop((running, s));

        // this start holds the folder to remove an unfinished move's partial copy
        let serial = crate::folder::test_serial();
        let (t, f) = crate::commands::data_folder::tests::after_an_unfinished_move("crucible-link");
        let dirs = f.located().unwrap().dirs.clone();
        let running = links::acquire_instance(&dirs).unwrap().unwrap();
        let gate = crate::snapshot::startup::TestGate::preparing();
        let before = crate::commands::data_folder::tests::tree(&dirs.root);
        assert!(opens_its_window());
        assert_eq!(crate::commands::data_folder::tests::tree(&dirs.root), before, "the removal's proof stays as it is");
        drop((running, gate));
        HELD.lock().unwrap().take();
        crate::commands::data_folder::forget_start();
        drop(serial);
        let _ = std::fs::remove_dir_all(t);
    }

    /// A second window (its gate opened while another launcher held the instance lock) takes the lock over once that
    /// launcher ended: a link handed to the one that ended, in its last moments before its next round, reaches this
    /// window (it waited in the inbox for the next start before, and Crucible drops links older than an hour), and the
    /// next start for a link finds this window running instead of opening another.
    #[test]
    fn a_second_window_takes_the_links_over_once_the_launcher_that_had_them_ended() {
        let s = link_start("take-over", |_| {});
        s.gate.open();
        let first = links::acquire_instance(&s.dirs).unwrap().unwrap();
        let open = gate_open();
        assert!(open.folder && INSTANCE.lock().unwrap().is_none(), "the first launcher has the lock");
        links::queue(&s.dirs, LINK).unwrap();
        assert!(links_round().is_empty(), "while the first launcher runs its links stay for it");
        assert!(INSTANCE.lock().unwrap().is_none());
        // the first launcher ended before its next round
        drop(first);
        assert_eq!(links_round(), [LINK], "this window took the lock over and reads the inbox");
        assert!(links_round().is_empty(), "once");
        assert!(matches!(links::find_instance(&s.dirs).unwrap(), links::Found::Running), "a later link start hands over to this window");
        // with the folder held (here: the beta copy's gate closed again) no lock is taken over
        INSTANCE.lock().unwrap().take();
        let gate = crate::snapshot::startup::TestGate::preparing();
        assert!(links_round().is_empty());
        assert!(INSTANCE.lock().unwrap().is_none());
        drop(gate);
    }

    #[test]
    fn only_the_launcher_with_the_instance_lock_reads_the_inbox() {
        let s = link_start("second-window", |_| {});
        s.gate.open();
        let running = links::acquire_instance(&s.dirs).unwrap().unwrap();
        links::queue(&s.dirs, LINK).unwrap();
        // a second window (started without a link) finds the lock taken: no reader, the link stays for the first
        let open = gate_open();
        assert!(open.folder && INSTANCE.lock().unwrap().is_none());
        assert!(links_round().is_empty());
        assert_eq!(links::take(&s.dirs), [LINK]);
        drop(running);
    }

    /// End to end against a Crucible running on this machine (MinIO for R2 and the CDN, the fake relay for the
    /// sign-in), the way the launcher's commands drive it: share a profile, open its code without a sign-in, install
    /// it in a second data folder, share the next version and update. launcher/scripts/crucible-e2e.mjs starts the
    /// service and runs this with KILN_CRUCIBLE_DEV and KILN_CRUCIBLE_E2E_SESSION; plain `cargo test` skips it.
    #[test]
    #[ignore = "needs a local Crucible: launcher/scripts/crucible-e2e.mjs"]
    fn end_to_end_against_a_local_crucible() {
        use kiln_manage::paths::DataDirs;
        use kiln_manage::task::NoProgress;
        let session = std::env::var("KILN_CRUCIBLE_E2E_SESSION").expect("KILN_CRUCIBLE_E2E_SESSION");
        let (ep, t) = service().expect("KILN_CRUCIBLE_DEV");
        assert!(ep.dev && ep.enabled(), "KILN_CRUCIBLE_DEV must name the local service and its key");
        let root = std::env::temp_dir().join(format!("kiln-crucible-e2e-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let step = |s: &str| eprintln!("ok   {s}");
        // the creator: two Kiln mods in a profile
        let a = DataDirs::at(root.join("creator"));
        let src = root.join("src");
        let mk = |id: &str, v: &str| {
            let dir = src.join(format!("{id}-{v}"));
            std::fs::create_dir_all(dir.join("content")).unwrap();
            std::fs::write(dir.join("kiln.mod.json"), format!(r#"{{ "id": "{id}", "version": "{v}", "apiVersion": "0.2", "side": "both" }}"#)).unwrap();
            std::fs::write(dir.join("content/data.json"), format!(r#"{{ "format": 1, "note": "{id} {v} {}" }}"#, "x".repeat(40_000))).unwrap();
            dir
        };
        let add = |d: &DataDirs, pid: &str, dirs: Vec<std::path::PathBuf>| {
            let r = kiln_manage::library::import(d, &dirs, &mut NoProgress).unwrap();
            let mut p = kiln_manage::profile::get(d, pid).unwrap();
            for lr in r.imported.iter().chain(&r.existing) {
                p.mods.kiln.push(kiln_manage::profile::ProfileMod { id: lr.id.clone(), version: lr.version.clone(), hash: lr.hash.clone(), enabled: true });
            }
            kiln_manage::profile::save(d, &p).unwrap();
        };
        let p = kiln_manage::profile::create(&a, "Ember run", None).unwrap();
        // one mod with 6 MB that does not compress: over the script's multipart threshold, two 5 MiB parts
        let big = mk("kiln-auto-loot", "0.1.8");
        let mut x: u64 = 0x9e37_79b9_7f4a_7c15;
        let noise: Vec<u8> = (0..6_000_000).map(|_| { x ^= x << 13; x ^= x >> 7; x ^= x << 17; x as u8 }).collect();
        std::fs::create_dir_all(big.join("assets")).unwrap();
        std::fs::write(big.join("assets/noise.bin"), noise).unwrap();
        add(&a, &p.id, vec![big, mk("busy-hands", "0.2.8")]);
        let ca = Crucible::new(&ep, t.as_ref(), "0.2.0-dev").with_session(Some(session));
        let r1 = crucible::share(&a, &ca, &crucible::ShareRequest { profile: p.id.clone(), ..Default::default() }, None, &mut NoProgress).expect("share");
        assert_eq!(r1.version.status, "ready", "{r1:?}");
        step(&format!("shared: {} code {} ({} files, {} bytes up)", r1.pack.url, r1.pack.code, r1.files, r1.uploaded));
        // the friend: no sign-in
        let b = DataDirs::at(root.join("friend"));
        let cb = Crucible::new(&ep, t.as_ref(), "0.2.0-dev");
        let (pv, _) = crucible::preview(&b, &cb, &r1.pack.code.to_lowercase(), None).expect("preview");
        assert_eq!(pv.missing.len(), 2);
        step(&format!("preview by code: signed index verified, {} to download", pv.download));
        let ir = crucible::install(&b, &cb, None, &crucible::InstallRequest { target: pv.version.id.clone(), consent: true, ..Default::default() }, pv.pack.owner.as_ref(), true, &mut NoProgress).expect("install");
        assert_eq!(ir.profile.mods.kiln.len(), 2);
        step(&format!("installed as profile {} ({} bytes downloaded)", ir.profile.id, ir.downloaded));
        // the friend's own change: a data edit in the player layer (local.<pid>), which must outlive the update
        let mine = r#"{ "format": 1, "items": { "Material_T1_Wood_Logs": { "maxStackSize": 999 } } }"#;
        kiln_manage::modpack::layers::write(&b, &ir.profile.id, "content/mine.json", Some(mine)).expect("player layer");
        let lp = kiln_manage::modpack::layers::save(&b, &ir.profile.id).expect("save player layer");
        let local_id = kiln_manage::modpack::layers::local_id(&ir.profile.id);
        assert_eq!(lp.mods.kiln.last().map(|m| m.id.as_str()), Some(local_id.as_str()));
        step("the player's data change saved as the player layer");
        // the creator adds a mod and updates the link: only the new archive goes up
        add(&a, &p.id, vec![mk("kiln-equipment", "0.3.0")]);
        let r2 = crucible::share(&a, &ca, &crucible::ShareRequest { profile: p.id.clone(), ..Default::default() }, None, &mut NoProgress).expect("share 2");
        assert_eq!((r2.pack.id.as_str(), r2.version.number), (r1.pack.id.as_str(), 2));
        assert!(r2.skipped > 0 && r2.uploaded < r1.uploaded + r2.skipped, "{r2:?}");
        step(&format!("version 2 shared on the same link ({} bytes up, {} kept)", r2.uploaded, r2.skipped));
        let ups = crucible::updates(&b, &cb).expect("updates");
        assert_eq!(ups.len(), 1);
        let plan = crucible::update_plan(&b, &cb, &ir.profile.id, &mut NoProgress).expect("plan");
        assert_eq!(plan.plan.mods.added.len(), 1);
        assert!(plan.plan.mods.yours.is_empty(), "the player layer is no mod of yours: {:?}", plan.plan.mods.yours);
        assert_eq!(plan.plan.local.as_ref().map(|l| l.fields), Some(1), "the plan shows the player's data edit");
        let done = crucible::update(&b, &cb, &crucible::UpdateRequest { profile: ir.profile.id.clone(), version_id: plan.version_id, consent: true, ..Default::default() }, &mut NoProgress).expect("update");
        assert_eq!(done.profile.mods.kiln.len(), 4);
        assert_eq!(done.profile.mods.kiln.last().map(|m| m.id.as_str()), Some(local_id.as_str()), "the player layer still loads last");
        let kept = kiln_manage::modpack::layers::files(&b, &ir.profile.id).unwrap();
        assert_eq!(kept.iter().map(|f| f.text.as_str()).collect::<Vec<_>>(), [mine], "the player's change survived the update");
        step("update found, planned and applied; the player's change kept, still last");
        let back = kiln_manage::modpack::pack::undo(&b, &ir.profile.id).expect("undo");
        assert_eq!(back.mods.kiln.len(), 3);
        assert_eq!(back.mods.kiln.last().map(|m| m.id.as_str()), Some(local_id.as_str()));
        step("undo (the player layer stays)");
        let _ = std::fs::remove_dir_all(&root);
    }
}
