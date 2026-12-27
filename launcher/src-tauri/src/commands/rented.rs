//! Tauri commands: rented servers (AlphaNovaLight, 0.2.0-dev.31.33). A server at a game host linked through its SFTP,
//! FTPS or FTP access (kiln_manage::rented): test and link it, read its Kiln and mods, plan a change, write a plan the
//! player confirmed, drop it, list and restore backups. The password (or key passphrase) goes to the system keyring
//! (kiln_manage::rented::secret), never into the record or a log; a command that needs it and finds none answers
//! `auth_failed` with `detail.needSecret` so the page asks for it. Every connection is one task (`kiln://task`).

use super::app::{spawn_task, to_value};
use super::TaskId;
use crate::state::{blocking, dirs};
use kiln_manage::rented::ops::{self, Request};
use kiln_manage::rented::secret::{self, Place};
use kiln_manage::rented::{RentedSpec, Secret};
use kiln_manage::server::instance::{self, ServerInstance, ServerRunner};
use kiln_manage::server::rented as record;
use kiln_manage::{Error, ErrorCode};
use serde::Serialize;
use tauri::AppHandle;

fn rented(id: &str) -> Result<(ServerInstance, RentedSpec), Error> {
    let s = instance::get(id)?;
    if s.runner != ServerRunner::Rented {
        return Err(Error::new(ErrorCode::Unsupported, format!("{} is not a rented server", s.name)));
    }
    Ok((s, record::load(id)?))
}

/// The secret a connection of `spec` uses: the kept one; for a key file none (a key without a passphrase; one that has
/// a passphrase fails to load and asks for it).
fn need_secret(id: &str, spec: &RentedSpec) -> Result<Secret, Error> {
    if let Some(s) = secret::store().get(id) {
        return Ok(s);
    }
    if matches!(spec.auth, kiln_manage::rented::Auth::Key { .. }) {
        return Ok(Secret::default());
    }
    Err(Error::new(ErrorCode::AuthFailed, "Enter the server's password: it is not kept on this PC.").with_detail(serde_json::json!({ "needSecret": true })))
}

/// The kept secret goes only to the host, port, protocol and login it was kept for.
fn same_login(a: &RentedSpec, b: &RentedSpec) -> bool {
    a.host.eq_ignore_ascii_case(&b.host) && a.port == b.port && a.protocol == b.protocol && a.user == b.user && a.auth == b.auth
}

/// What a test of the connection found.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RentedTest {
    /// The game folder has enshrouded_server.exe (or its enshrouded_server.json).
    pub game_folder: bool,
    /// Kiln's receipt or Kiln's loader is there.
    pub kiln: bool,
    /// `sftp://user@host:port/dir`
    pub connection: String,
}

fn test_spec(spec: &RentedSpec, secret: &Secret) -> Result<RentedTest, Error> {
    use kiln_manage::rented::path::RPath;
    let mut s = ops::open(spec, secret)?;
    let game_folder = ["enshrouded_server.exe", "enshrouded_server.json"].iter().any(|f| s.stat(&RPath::new(f).unwrap()).ok().flatten().is_some());
    let kiln = ["kiln/.install.json", "dinput8.dll"].iter().any(|f| s.stat(&RPath::new(f).unwrap()).ok().flatten().is_some());
    Ok(RentedTest { game_folder, kiln, connection: s.describe() })
}

/// Tries a connection before it is linked (or after an edit). A host key or certificate nobody vouches for answers
/// `consent_required` with `detail.trust` (kind, fingerprint, reason, was): the page shows it, and on the player's yes
/// sends the spec again with `pin` set.
#[tauri::command]
pub async fn rented_test(spec: RentedSpec, secret: Option<String>, server_id: Option<String>) -> Result<RentedTest, Error> {
    blocking(move || {
        let secret = match (secret.filter(|s| !s.is_empty()), &server_id) {
            (Some(s), _) => Secret::new(s),
            // the kept password only for the login it was kept for (an edited host gets none of it)
            (None, Some(id)) if record::load(id).is_ok_and(|saved| same_login(&saved, &spec)) => secret::store().get(id).unwrap_or_default(),
            (None, _) => Secret::default(),
        };
        test_spec(&spec, &secret)
    })
    .await
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RentedLinked {
    pub server: ServerInstance,
    /// Where the password went: `keyring` (kept) or `memory` (asked again after the launcher restarts).
    pub secret: Place,
}

/// Links a rented server: its record and connection (no secret), the secret into the keyring when `remember`.
#[tauri::command]
pub async fn rented_add(name: String, spec: RentedSpec, secret: String, remember: bool) -> Result<RentedLinked, Error> {
    blocking(move || {
        let server = record::add(&name, &spec)?;
        match secret::store().set(&server.id, &Secret::new(secret), remember) {
            Ok(place) => Ok(RentedLinked { server, secret: place }),
            Err(e) => {
                // no server half linked: the record goes again
                let _ = instance::remove(&server.id, false);
                Err(e)
            }
        }
    })
    .await
}

/// Changes a linked server's connection; `secret` None keeps the one kept.
#[tauri::command]
pub async fn rented_update(server_id: String, name: Option<String>, spec: RentedSpec, secret: Option<String>, remember: bool) -> Result<RentedLinked, Error> {
    blocking(move || {
        let (_, old) = rented(&server_id)?;
        let server = record::update(&server_id, name.as_deref(), &spec)?;
        let place = match secret {
            Some(s) => secret::store().set(&server_id, &Secret::new(s), remember)?,
            // another login: the kept password was not for it
            None if !same_login(&old, &spec) => {
                secret::store().clear(&server_id)?;
                Place::Memory
            }
            None => match secret::store().get(&server_id) {
                // the same password, kept as the player says now (off: out of the keyring, in memory until the
                // launcher closes)
                Some(cur) => secret::store().set(&server_id, &cur, remember)?,
                None => Place::Memory,
            },
        };
        Ok(RentedLinked { server, secret: place })
    })
    .await
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RentedInfo {
    pub spec: RentedSpec,
    /// A secret is known (keyring or this launcher's memory).
    pub has_secret: bool,
    /// This system has a keyring the launcher can use.
    pub keyring: bool,
    /// A plan waiting for the player.
    pub pending: Option<kiln_manage::rented::plan::Plan>,
}

#[tauri::command]
pub async fn rented_get(server_id: String) -> Result<RentedInfo, Error> {
    blocking(move || {
        let (_, spec) = rented(&server_id)?;
        Ok(RentedInfo { spec, has_secret: secret::store().get(&server_id).is_some(), keyring: secret::store().has_keyring(), pending: ops::pending(&server_id)? })
    })
    .await
}

/// "Open the host panel" (the rented server page, the world reset dialog): the panel link saved with the server, http or
/// https (many LAN panels are http; `app_open_url` opens https only). Read from the record, never taken from the window.
/// `not_found` when the server has no panel link.
#[tauri::command]
pub async fn rented_open_panel(server_id: String) -> Result<(), Error> {
    let url = blocking(move || {
        let (_, spec) = rented(&server_id)?;
        Ok(spec.panel_link()?.to_string())
    })
    .await?;
    crate::state::open_external(std::ffi::OsStr::new(&url))
}

/// The password, when the launcher has none (memory-only after a restart, or a changed password).
#[tauri::command]
pub async fn rented_secret(server_id: String, secret: String, remember: bool) -> Result<Place, Error> {
    blocking(move || {
        rented(&server_id)?;
        secret::store().set(&server_id, &Secret::new(secret), remember)
    })
    .await
}

/// Trusts the host key or certificate a connection showed (the fingerprint the player saw).
#[tauri::command]
pub async fn rented_trust(server_id: String, trust: kiln_manage::rented::TrustRequest) -> Result<RentedSpec, Error> {
    blocking(move || {
        let (_, mut spec) = rented(&server_id)?;
        spec.pin = Some(trust.pin());
        record::save(&server_id, &spec)?;
        Ok(spec)
    })
    .await
}

/// Reads the server's Kiln and mods (a task: it connects and pulls).
#[tauri::command]
pub async fn rented_status(app: AppHandle, server_id: String) -> Result<TaskId, Error> {
    let (s, spec) = rented(&server_id)?;
    let secret = need_secret(&server_id, &spec)?;
    Ok(spawn_task(&app, "rented_status", format!("Reading {}", s.name), move |p| to_value(ops::status(&dirs()?, &server_id, &spec, &secret, p)?)))
}

/// Plans a change (nothing on the server changes); the plan waits for rented_apply or rented_discard.
#[tauri::command]
pub async fn rented_plan(app: AppHandle, server_id: String, request: Request) -> Result<TaskId, Error> {
    let (s, spec) = rented(&server_id)?;
    let secret = need_secret(&server_id, &spec)?;
    Ok(spawn_task(&app, "rented_plan", format!("Planning a change on {}", s.name), move |p| to_value(ops::plan(&dirs()?, &server_id, &spec, &secret, &request, p)?)))
}

/// Plans Kiln `version` (a runtime bundle the launcher has) for the server.
#[tauri::command]
pub async fn rented_kiln_plan(app: AppHandle, server_id: String, version: String) -> Result<TaskId, Error> {
    let (s, spec) = rented(&server_id)?;
    let secret = need_secret(&server_id, &spec)?;
    Ok(spawn_task(&app, "rented_kiln_plan", format!("Planning Kiln {version} on {}", s.name), move |p| {
        // the launcher's own runtime may have to be downloaded first
        let chosen = crate::pair::ready(&dirs()?, &version, p)?;
        to_value(kiln_manage::rented::kiln::plan(&server_id, &spec, &secret, &chosen.bundle.file, chosen.checked.as_ref(), &mut chosen.rest(p))?)
    }))
}

/// A drop on the rented server's Mods page, step 1: imports and says where each mod would go (server_mods_plan's
/// answer); step 2 is rented_plan with the confirmed entries.
#[tauri::command]
pub async fn rented_drop_plan(app: AppHandle, server_id: String, paths: Vec<String>) -> Result<TaskId, Error> {
    if paths.is_empty() {
        return Err(Error::invalid("Nothing to add."));
    }
    let (s, spec) = rented(&server_id)?;
    let secret = need_secret(&server_id, &spec)?;
    let paths: Vec<std::path::PathBuf> = paths.into_iter().map(std::path::PathBuf::from).collect();
    Ok(spawn_task(&app, "rented_drop_plan", format!("Reading the drop for {}", s.name), move |p| {
        to_value(ops::plan_drop(&dirs()?, &server_id, &spec, &secret, &paths, p)?)
    }))
}

/// Writes the waiting plan `plan_id` (a backup first). Answers ops::Applied for a mods plan, the status for Kiln.
#[tauri::command]
pub async fn rented_apply(app: AppHandle, server_id: String, plan_id: String) -> Result<TaskId, Error> {
    let (s, spec) = rented(&server_id)?;
    let secret = need_secret(&server_id, &spec)?;
    let kiln = ops::pending(&server_id)?.is_some_and(|p| p.what == "kiln");
    Ok(spawn_task(&app, "rented_apply", format!("Writing to {}", s.name), move |p| {
        let d = dirs()?;
        if kiln {
            to_value(kiln_manage::rented::kiln::apply(&d, &server_id, &spec, &secret, &plan_id, p)?)
        } else {
            to_value(ops::apply(&d, &server_id, &spec, &secret, &plan_id, p)?)
        }
    }))
}

#[tauri::command]
pub async fn rented_discard(server_id: String) -> Result<(), Error> {
    blocking(move || {
        rented(&server_id)?;
        ops::discard(&dirs()?, &server_id)
    })
    .await
}

#[tauri::command]
pub async fn rented_backups(server_id: String) -> Result<Vec<ops::RentedBackup>, Error> {
    blocking(move || {
        rented(&server_id)?;
        ops::backups(&dirs()?, &server_id)
    })
    .await
}

/// (0.2.0-dev.32.37) Reads a rented server's settings for its players' pack over its connection, never writing there
/// (a task; result `ops::SettingsRead`): its kiln/config files and the gameSettings of its enshrouded_server.json (only
/// those are kept on this PC). The Modpack card's plan (server_players_pack) reads that copy.
#[tauri::command]
pub async fn rented_players_settings(app: AppHandle, server_id: String) -> Result<TaskId, Error> {
    let (s, spec) = rented(&server_id)?;
    let secret = need_secret(&server_id, &spec)?;
    Ok(spawn_task(&app, "rented_players_settings", format!("Reading the settings of {}", s.name), move |p| {
        to_value(ops::players_settings(&server_id, &spec, &secret, p)?)
    }))
}

/// When the settings of a rented server were last read for its players' pack (None: never on this PC).
#[tauri::command]
pub async fn rented_players_settings_last(server_id: String) -> Result<Option<ops::SettingsRead>, Error> {
    blocking(move || {
        rented(&server_id)?;
        Ok(ops::players_settings_last(&kiln_manage::rented::mirror::Layout::of(&server_id)?))
    })
    .await
}

/// The read of a rented server's settings inside another task (the share of its players' pack reads them first, so the
/// pack has the settings the server has now). Err when its password is not kept (`detail.needSecret`).
pub(crate) fn read_players_settings(server_id: &str, progress: &mut dyn kiln_manage::task::Progress) -> Result<ops::SettingsRead, Error> {
    let (_, spec) = rented(server_id)?;
    let secret = need_secret(server_id, &spec)?;
    ops::players_settings(server_id, &spec, &secret, progress)
}

/// Forgets the kept password (server_remove does it too).
pub fn forget_secret(server_id: &str) {
    let _ = secret::store().clear(server_id);
}
