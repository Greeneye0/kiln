//! Tauri commands: remote Kiln servers through their control port (docs/kiln/launcher/control-port.md section 10;
//! kiln_manage::control::client). Link one (the key's pin shown first, kept only after a sign-in that worked), sign in
//! with the kept password (the system keyring, service `kiln-control`, or this launcher's memory), call `host.*` and
//! Kiln.Admin's ops, follow tasks, upload and download files. A command that needs the password and finds none, or
//! whose password the server refused, answers `auth_failed` with `detail.needSecret` so the page asks for it; a key
//! that changed answers `consent_required` with `detail.{pin, was}` before any login message went out.
//!
//! Sessions live in this process only (one signed-in client per server, one sign-in at a time per server, and calls that
//! waited for a sign-in that failed get its answer rather than trying again); a session the server ended (idle, its age,
//! a daemon restart) is signed in again from the kept password once per call. A keyring
//! that refuses the password keeps it in this launcher's memory instead (the answer says `memory`). The servers list
//! reads each server's state from its port's `/v1/health` (no sign-in, the pinned key only).

use super::TaskId;
use super::app::{spawn_task, to_value};
use crate::state::{blocking, dirs};
use kiln_manage::control::client::{self as port, Client, Login, Probe, Target};
use kiln_manage::control::{proto, scram};
use kiln_manage::library::LibraryRef;
use kiln_manage::rented::Secret;
use kiln_manage::rented::secret::{self, Place};
use kiln_manage::server::control_record::{self as record, ControlKdf, ControlSpec};
use kiln_manage::server::instance::{self, ServerInstance, ServerRunner};
use kiln_manage::server::{ServerState, ServerStatus};
use kiln_manage::task::Progress;
use kiln_manage::{Error, ErrorCode};
use serde::Serialize;
use serde_json::{Value, json};
use std::collections::HashMap;
use std::sync::{Arc, LazyLock, Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};
use tauri::AppHandle;

fn control(id: &str) -> Result<(ServerInstance, ControlSpec), Error> {
    let s = instance::get(id)?;
    if s.runner != ServerRunner::Control {
        return Err(Error::new(ErrorCode::Unsupported, format!("{} is not a remote Kiln server", s.name)));
    }
    Ok((s, record::load(id)?))
}

fn store() -> &'static secret::Secrets {
    secret::control_store()
}

fn ask_secret(message: &str) -> Error {
    Error::new(ErrorCode::AuthFailed, message.to_string()).with_detail(json!({ "needSecret": true }))
}

/// Keeps the password as the player asked; a keyring that refuses it (none running, a locked one, a session without
/// one) keeps it in this launcher's memory instead, and the answer says so, rather than failing a sign-in that worked.
fn keep(id: &str, secret: &Secret, remember: bool) -> Place {
    match store().set(id, secret, remember) {
        Ok(p) => p,
        // memory first in set(): a keyring that also fails to forget it still leaves it there
        Err(_) => store().set(id, secret, false).unwrap_or(Place::Memory),
    }
}

/// The kept password, or the error that makes the page ask for it.
fn need_secret(id: &str) -> Result<Secret, Error> {
    store().get(id).ok_or_else(|| ask_secret("Enter the password for this server: it is not kept on this PC."))
}

/// A refused password asks for it again (the page's password prompt); the port's code stays in the detail.
fn asks_again(e: Error) -> Error {
    if e.code != ErrorCode::AuthFailed {
        return e;
    }
    let mut d = match e.detail.clone() {
        Some(Value::Object(m)) => m,
        _ => serde_json::Map::new(),
    };
    d.insert("needSecret".into(), Value::Bool(true));
    Error::new(ErrorCode::AuthFailed, "The server refused the password: enter it again.").with_detail(Value::Object(d))
}

fn target(spec: &ControlSpec) -> Target {
    Target { host: spec.host.clone(), port: spec.port }
}

fn kdf_of(k: &proto::Kdf) -> ControlKdf {
    ControlKdf { alg: k.alg.clone(), m: k.m, t: k.t, p: k.p }
}

/// One signed-in client per server.
static CLIENTS: LazyLock<Mutex<HashMap<String, Arc<Client>>>> = LazyLock::new(|| Mutex::new(HashMap::new()));

/// One sign-in at a time per server, and how the last one under it failed. Several calls at once (a page's reads, the
/// hub) would otherwise each run an Argon2id (64 MiB) and make a session (a login keeps at most 32, the oldest going
/// first: maybe the hub's); and with a wrong kept password or a server that is off, each would fail in turn after the
/// other, every failed one counting toward the port's wait.
#[derive(Default)]
struct Gate {
    /// When the last background sign-in under this gate ended in failure, and its error.
    failed: Option<(Instant, Error)>,
}

static SIGNING: LazyLock<Mutex<HashMap<String, Arc<Mutex<Gate>>>>> = LazyLock::new(|| Mutex::new(HashMap::new()));

/// A lock that outlives a panic in another call: these maps and gates stay usable for the rest of the run.
fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(PoisonError::into_inner)
}

fn gate(id: &str) -> Arc<Mutex<Gate>> {
    lock(&SIGNING).entry(id.to_string()).or_default().clone()
}

/// `sign` under `gate`, unless, once this call has the gate, `ready` has what a sign-in makes (another call signed in
/// while this one waited) or a sign-in that ended while this one waited failed: then its error, not a second try. A
/// sign-in that panicked leaves the gate usable (the next call tries again).
fn single_flight<T>(gate: &Mutex<Gate>, ready: impl Fn() -> Option<T>, sign: impl FnOnce() -> Result<T, Error>) -> Result<T, Error> {
    let asked = Instant::now();
    let mut g = lock(gate);
    if let Some(c) = ready() {
        return Ok(c);
    }
    if let Some((at, e)) = &g.failed
        && *at >= asked
    {
        return Err(e.clone());
    }
    let r = sign();
    g.failed = r.as_ref().err().map(|e| (Instant::now(), e.clone()));
    r
}

/// A sign-in the player asked for (a password typed, a key trusted, a changed connection): under the server's gate, so
/// the page's own calls wait for it and then use its client. It always runs: another sign-in's failure is not its answer,
/// and its own failure (a typo) is not theirs.
fn as_asked<T>(id: &str, f: impl FnOnce() -> Result<T, Error>) -> Result<T, Error> {
    let gate = gate(id);
    let mut g = lock(&gate);
    let r = f();
    if r.is_ok() {
        g.failed = None;
    }
    r
}

fn cached(id: &str) -> Option<Arc<Client>> {
    let c = lock(&CLIENTS).get(id).cloned()?;
    c.signed_in().is_some().then_some(c)
}

fn forget_client(id: &str) {
    if let Some(c) = lock(&CLIENTS).remove(id) {
        std::thread::spawn(move || c.logout());
    }
}

/// Drops `c` as the server's client, unless another call has already put a newer one there.
fn drop_client(id: &str, c: &Arc<Client>) {
    let mut all = lock(&CLIENTS);
    if all.get(id).is_some_and(|x| Arc::ptr_eq(x, c)) {
        all.remove(id);
    }
}

/// Signs in to `pin` with `password` and keeps what a good sign-in teaches (the pin, salt, KDF) in the record. `kept`: the
/// password is the kept one, which worked before (a refusal is tried once more: a busy port drops waiting logins).
fn sign_in(id: &str, spec: &ControlSpec, pin: &str, password: &str, kept: bool) -> Result<(Arc<Client>, Login), Error> {
    let c = Arc::new(Client::new(target(spec), pin));
    let login = if kept { c.login_kept(&spec.user, password) } else { c.login(&spec.user, password) }.map_err(asks_again)?;
    record::remember_login(id, &login.pin, &login.salt, kdf_of(&login.kdf), None)?;
    lock(&CLIENTS).insert(id.to_string(), c.clone());
    Ok((c, login))
}

/// The server's signed-in client: the cached one, else a sign-in with the kept password (one at a time: a call that
/// waited for another's sign-in uses its client, or its error when it failed).
fn client(id: &str) -> Result<Arc<Client>, Error> {
    if let Some(c) = cached(id) {
        return Ok(c);
    }
    single_flight(&gate(id), || cached(id), || {
        let (_, spec) = control(id)?;
        let pin = spec.pin.clone().ok_or_else(|| Error::new(ErrorCode::ConsentRequired, "This server's key is not trusted yet: link it again."))?;
        let secret = need_secret(id)?;
        Ok(sign_in(id, &spec, &pin, secret.expose(), true)?.0)
    })
}

/// Runs `f` signed in; a session the server ended is signed in again once.
fn with_client<T>(id: &str, mut f: impl FnMut(&Client) -> Result<T, Error>) -> Result<T, Error> {
    let c = client(id)?;
    match f(&c) {
        Err(e) if port::session_gone(&e) => {
            drop_client(id, &c);
            let c = client(id)?;
            f(&c)
        }
        r => r,
    }
}

/// What remove does besides the record: the kept password, the session and the list's last look.
pub fn forget(server_id: &str) {
    forget_client(server_id);
    forget_health(server_id);
    lock(&SIGNING).remove(server_id);
    let _ = store().clear(server_id);
}

// ------------------------------------------------------------------------------------------------- the servers list

/// The port's state per server and when it was read (None: no answer, no pin, or a changed key).
static HEALTH: LazyLock<Mutex<HashMap<String, (Instant, Option<proto::HostState>)>>> = LazyLock::new(|| Mutex::new(HashMap::new()));

fn forget_health(id: &str) {
    lock(&HEALTH).remove(id);
}

/// The servers list's state of a remote Kiln server (`server_status`): its port's `/v1/health`, with no sign-in and to
/// the pinned key only (a changed key or no answer is Unknown: its page says why). An answer is kept 4 s and no answer
/// 20 s, so the list's polling neither opens a connection each second nor waits on a server that is off. A hold is
/// Stopped; an update is Unknown (its page shows it).
pub fn list_status(id: &str, mut st: ServerStatus) -> ServerStatus {
    let kept = lock(&HEALTH).get(id).copied();
    let state = match kept {
        Some((at, s)) if at.elapsed() < if s.is_some() { Duration::from_secs(4) } else { Duration::from_secs(20) } => s,
        _ => {
            let s = record::load(id).ok().and_then(|spec| port::health(&target(&spec), spec.pin.as_deref()?).ok());
            lock(&HEALTH).insert(id.to_string(), (Instant::now(), s));
            s
        }
    };
    st.state = match state {
        Some(proto::HostState::Running) => ServerState::Running,
        Some(proto::HostState::Starting) => ServerState::Starting,
        Some(proto::HostState::Stopping) => ServerState::Stopping,
        Some(proto::HostState::Stopped | proto::HostState::Held) => ServerState::Stopped,
        Some(proto::HostState::Updating) | None => ServerState::Unknown,
    };
    st
}

/// The hub's connector for a remote Kiln server: KAP over the port's WebSocket, signed in (again) as needed.
pub fn admin_client(server_id: &str) -> Result<kiln_manage::admin::client::AdminClient, Error> {
    with_client(server_id, |c| kiln_manage::admin::client::AdminClient::connect_control(c, server_id))
}

// ------------------------------------------------------------------------------------------------- linking

#[tauri::command]
pub async fn control_probe(host: String, port: u16, server_id: Option<String>) -> Result<Probe, Error> {
    blocking(move || {
        let known = match &server_id {
            Some(id) => control(id)?.1.pin,
            None => None,
        };
        let spec = ControlSpec { host: host.trim().to_string(), port, user: "owner".into(), pin: None, salt: None, kdf: None, name: None };
        spec.validate()?;
        port::probe(&target(&spec), known.as_deref())
    })
    .await
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ControlLinked {
    pub server: ServerInstance,
    pub secret: Place,
    pub status: Value,
}

/// The server's own name (`hello.server.name` on its WebSocket), when it says one.
fn server_name(c: &Client) -> Option<String> {
    let sock = c.open_kap().ok()?;
    let name = sock.hello.server.name.clone();
    drop(sock);
    name.filter(|n| !n.trim().is_empty())
}

/// Signs in (to the pin the user saw: `spec.pin`), then links: the record with the pin, salt and KDF, the password kept.
#[tauri::command]
pub async fn control_add(name: Option<String>, spec: ControlSpec, secret: String, remember: bool) -> Result<ControlLinked, Error> {
    blocking(move || {
        spec.validate()?;
        let pin = spec.pin.clone().ok_or_else(|| Error::invalid("connect first: the server's key is not known yet"))?;
        let c = Client::new(target(&spec), &pin);
        let login = c.login(&spec.user, &secret)?;
        let status = c.op("host.status", json!({}))?;
        // the server's own name and the address are the host's words: made fit for a launcher name (no control
        // characters, at most 64 characters), so they never fail a link that signed in
        let own = server_name(&c);
        let name = name
            .map(|n| n.trim().to_string())
            .filter(|n| !n.is_empty())
            .or_else(|| own.as_deref().and_then(|n| record::clean_name(n, 64)))
            .or_else(|| record::clean_name(&spec.host, 64))
            .unwrap_or_else(|| "Kiln server".into());
        let own = own.and_then(|n| record::clean_name(&n, 256));
        let kept = ControlSpec { pin: Some(login.pin.clone()), salt: Some(login.salt.clone()), kdf: Some(kdf_of(&login.kdf)), name: own, ..spec };
        let server = record::add(&name, &kept)?;
        let place = keep(&server.id, &Secret::new(secret), remember);
        lock(&CLIENTS).insert(server.id.clone(), Arc::new(c));
        Ok(ControlLinked { server, secret: place, status })
    })
    .await
}

/// Changes the connection: signs in to the new one first (`secret` None: the kept one, if it was for the same
/// login), then keeps it.
#[tauri::command]
pub async fn control_update(server_id: String, name: Option<String>, spec: ControlSpec, secret: Option<String>, remember: bool) -> Result<ControlLinked, Error> {
    blocking(move || {
        let (_, old) = control(&server_id)?;
        spec.validate()?;
        let password = match &secret {
            Some(s) => Secret::new(s.clone()),
            None if old.same_login(&spec) => need_secret(&server_id)?,
            None => return Err(ask_secret("Enter the password for the new login.")),
        };
        let pin = spec.pin.clone().or_else(|| old.same_login(&spec).then(|| old.pin.clone()).flatten())
            .ok_or_else(|| Error::invalid("connect first: the server's key is not known yet"))?;
        as_asked(&server_id, || {
            let c = Client::new(target(&spec), &pin);
            let login = if secret.is_none() { c.login_kept(&spec.user, password.expose()) } else { c.login(&spec.user, password.expose()) }
                .map_err(asks_again)?;
            let status = c.op("host.status", json!({}))?;
            let kept = ControlSpec { pin: Some(login.pin.clone()), salt: Some(login.salt.clone()), kdf: Some(kdf_of(&login.kdf)), name: old.name.clone(), ..spec.clone() };
            let server = record::update(&server_id, name.as_deref(), &kept)?;
            let place = keep(&server_id, &password, remember);
            forget_client(&server_id);
            forget_health(&server_id);
            lock(&CLIENTS).insert(server_id.clone(), Arc::new(c));
            Ok(ControlLinked { server, secret: place, status })
        })
    })
    .await
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ControlInfo {
    pub spec: ControlSpec,
    /// A password is known (keyring or this launcher's memory).
    pub has_secret: bool,
    /// This system has a keyring the launcher can use.
    pub keyring: bool,
}

#[tauri::command]
pub async fn control_get(server_id: String) -> Result<ControlInfo, Error> {
    blocking(move || {
        let (_, spec) = control(&server_id)?;
        Ok(ControlInfo { spec, has_secret: store().get(&server_id).is_some(), keyring: store().has_keyring() })
    })
    .await
}

/// Signs in with this password, and only then keeps it.
#[tauri::command]
pub async fn control_secret(server_id: String, secret: String, remember: bool) -> Result<Place, Error> {
    blocking(move || {
        let (_, spec) = control(&server_id)?;
        let pin = spec.pin.clone().ok_or_else(|| Error::new(ErrorCode::ConsentRequired, "This server's key is not trusted yet: link it again."))?;
        as_asked(&server_id, || {
            forget_client(&server_id);
            sign_in(&server_id, &spec, &pin, &secret, false)?;
            Ok(keep(&server_id, &Secret::new(secret.clone()), remember))
        })
    })
    .await
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ControlTrusted {
    pub spec: ControlSpec,
    /// Where the typed password went (none typed: `None`); `memory` after a keyring was asked means it refused.
    pub secret: Option<Place>,
}

/// The user's yes to a changed key: a sign-in to `pin` (the one they saw) with the password they just typed (`secret`:
/// the password prompt met the changed key), else the kept one; only a sign-in that worked keeps the new pin, and then
/// the typed password (`remember`: in the keyring).
#[tauri::command]
pub async fn control_trust(server_id: String, pin: String, secret: Option<String>, remember: Option<bool>) -> Result<ControlTrusted, Error> {
    blocking(move || {
        let (_, spec) = control(&server_id)?;
        if !record::valid_pin(&pin) {
            return Err(Error::invalid("that is not a key pin"));
        }
        let typed = secret.filter(|s| !s.is_empty()).map(Secret::new);
        let password = match &typed {
            Some(s) => s.clone(),
            None => need_secret(&server_id)?,
        };
        as_asked(&server_id, || {
            forget_client(&server_id);
            forget_health(&server_id);
            sign_in(&server_id, &spec, &pin, password.expose(), typed.is_none())?;
            let secret = typed.as_ref().map(|s| keep(&server_id, s, remember.unwrap_or(false)));
            Ok(ControlTrusted { spec: record::load(&server_id)?, secret })
        })
    })
    .await
}

// ------------------------------------------------------------------------------------------------- ops

#[tauri::command]
pub async fn control_call(server_id: String, op: String, args: Value) -> Result<Value, Error> {
    blocking(move || with_client(&server_id, |c| c.op(&op, args.clone()))).await
}

/// The task id an op answered (`{task: "<id>"}` or `{task: {id}}`), when it answered one.
fn task_of(data: &Value) -> Option<String> {
    match data.get("task")? {
        Value::String(s) => Some(s.clone()),
        v => v.get("id").and_then(|i| i.as_str()).map(String::from),
    }
}

/// Follows a host task to its end (`host.task_get` once a second), with its progress; `failed` is an error, `done` and
/// `held` its record.
fn follow(id: &str, task: &str, p: &mut dyn Progress) -> Result<Value, Error> {
    let started = Instant::now();
    loop {
        let t = with_client(id, |c| c.op("host.task_get", json!({ "id": task })))?;
        // a record without a state is not followed for hours: the host answered something else
        let state = t
            .get("state")
            .and_then(|s| s.as_str())
            .ok_or_else(|| Error::new(ErrorCode::Parse, format!("the server's record of task {task} has no state")).with_detail(json!({ "task": t })))?
            .to_string();
        let message = t.get("message").and_then(|m| m.as_str()).unwrap_or("").to_string();
        if let Some(stage) = t.get("stage").and_then(|s| s.as_str()) {
            p.stage(stage);
        }
        p.report(t.get("progress").and_then(|v| v.as_f64()).map(|f| f.clamp(0.0, 1.0) as f32), &message);
        match state.as_str() {
            "done" | "held" => return Ok(t),
            "failed" => {
                return Err(Error::new(ErrorCode::OpFailed, if message.is_empty() { "the server's task failed".into() } else { message })
                    .with_detail(json!({ "task": t })));
            }
            _ => {}
        }
        if p.canceled() {
            // the task goes on on the server; the launcher only stops following it
            return Err(Error::new(ErrorCode::Canceled, "stopped following the task (it goes on on the server)"));
        }
        if started.elapsed() > Duration::from_secs(6 * 3600) {
            return Err(Error::new(ErrorCode::Timeout, "the server's task has run for 6 hours"));
        }
        std::thread::sleep(Duration::from_secs(1));
    }
}

/// One op as a task; one that answers `{task}` is followed to its end.
fn run_op(id: &str, op: &str, args: Value, p: &mut dyn Progress) -> Result<Value, Error> {
    let data = with_client(id, |c| c.op(op, args.clone()))?;
    let out = match task_of(&data) {
        Some(task) => follow(id, &task, p),
        None => {
            p.report(Some(1.0), "");
            Ok(data)
        }
    };
    // a start, stop, restart, update or restore changed the state: the list looks again
    forget_health(id);
    out
}

#[tauri::command]
pub async fn control_task(app: AppHandle, server_id: String, op: String, args: Value, title: String) -> Result<TaskId, Error> {
    control(&server_id)?;
    Ok(spawn_task(&app, "control_task", title, move |p| run_op(&server_id, &op, args, p)))
}

/// Uploads `file` (progress in the first half), then `op` with `{...args, upload}`.
fn upload_then(id: &str, file: &std::path::Path, op: &str, args: Value, p: &mut dyn Progress) -> Result<Value, Error> {
    let name = file.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
    p.stage("upload");
    let up = with_client(id, |c| {
        c.upload(file, &mut |done, total| p.report(Some(if total == 0 { 0.5 } else { done as f32 / total as f32 * 0.5 }), &name))
    })?;
    p.stage("apply");
    let mut args = match args {
        Value::Object(m) => m,
        _ => serde_json::Map::new(),
    };
    args.insert("upload".into(), Value::String(up.upload));
    args.entry("name").or_insert_with(|| Value::String(name));
    run_op(id, op, Value::Object(args), p)
}

#[tauri::command]
pub async fn control_upload_op(app: AppHandle, server_id: String, path: String, op: String, args: Value, title: String) -> Result<TaskId, Error> {
    control(&server_id)?;
    Ok(spawn_task(&app, "control_upload_op", title, move |p| upload_then(&server_id, std::path::Path::new(&path), &op, args, p)))
}

/// Library entries onto the server: each packed (a plugin's DLL, a `.kiln`, else a zip of its folder), uploaded and
/// added with `host.mods_add`. The result: each one's answer, in order.
#[tauri::command]
pub async fn control_mods_add_library(app: AppHandle, server_id: String, entries: Vec<LibraryRef>) -> Result<TaskId, Error> {
    let (s, _) = control(&server_id)?;
    Ok(spawn_task(&app, "control_mods_add_library", format!("Adding mods to {}", s.name), move |p| {
        let d = dirs()?;
        let tmp = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "kiln-control-upload")?;
        let n = entries.len().max(1);
        let mut out = Vec::new();
        for (i, r) in entries.iter().enumerate() {
            let file = port::library_upload(&d, r, tmp.path())?;
            let mut part = kiln_manage::server::instance::Scaled { inner: &mut *p, from: i as f32 / n as f32, to: (i + 1) as f32 / n as f32 };
            out.push(upload_then(&server_id, &file, "host.mods_add", json!({}), &mut part)?);
        }
        to_value(out)
    }))
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Downloaded {
    pub path: String,
    pub bytes: u64,
}

#[tauri::command]
pub async fn control_download(app: AppHandle, server_id: String, area: String, path: String, dest: String) -> Result<TaskId, Error> {
    let (s, _) = control(&server_id)?;
    let area = proto::Area::parse(&area).ok_or_else(|| Error::invalid(format!("{area:?} is not a file area")))?;
    let title = format!("Downloading {path} from {}", s.name);
    Ok(spawn_task(&app, "control_download", title, move |p| {
        let to = std::path::PathBuf::from(&dest);
        let bytes = with_client(&server_id, |c| {
            c.download(area, &path, &to, &mut |done, total| p.report((total > 0).then(|| done as f32 / total as f32), &path))
        })?;
        to_value(Downloaded { path: dest.clone(), bytes })
    }))
}

// ------------------------------------------------------------------------------------------------- logins

/// A verifier for `password` (made here: the password never goes to the server), after the password rules.
fn verifier(password: &str) -> Result<Value, Error> {
    proto::check_password_rules(password).map_err(Error::invalid)?;
    to_value(scram::new_verifier(password)?)
}

/// A login's new password. One's own: the kept password changes with it (where it was kept), and the session signs in
/// again with it. Answers `memory` only when the keyring kept the old one and refused the new one (said on the page).
#[tauri::command]
pub async fn control_set_password(server_id: String, user: String, password: String) -> Result<Option<Place>, Error> {
    blocking(move || {
        let (_, spec) = control(&server_id)?;
        let v = verifier(&password)?;
        with_client(&server_id, |c| c.op("host.user_set_verifier", json!({ "name": user, "verifier": v })))?;
        if user == spec.user {
            // kept where it was kept (the keyring stays the keyring, memory stays memory), before the old session goes:
            // a sign-in that starts meanwhile (the hub's, a page's) waits at the gate and then uses the new password
            let remember = store().place(&server_id) == Some(Place::Keyring);
            let now = as_asked(&server_id, || {
                let now = keep(&server_id, &Secret::new(password.clone()), remember);
                forget_client(&server_id);
                Ok(now)
            })?;
            return Ok((remember && now == Place::Memory).then_some(Place::Memory));
        }
        Ok(None)
    })
    .await
}

#[tauri::command]
pub async fn control_user_add(server_id: String, name: String, role: proto::Role, password: String) -> Result<(), Error> {
    blocking(move || {
        if !proto::valid_user_name(&name) {
            return Err(Error::invalid("a login is 1 to 64 of A-Z, a-z, 0-9, '.', '_' and '-'"));
        }
        let v = verifier(&password)?;
        with_client(&server_id, |c| c.op("host.user_add", json!({ "name": name, "role": role, "verifier": v })))?;
        Ok(())
    })
    .await
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    /// Eight calls at once with no client: one sign-in runs; when it fails, the seven that waited get its error rather
    /// than each failing in turn (a wrong kept password, a server that is off); a call that comes after tries again.
    #[test]
    fn calls_that_waited_for_a_failed_sign_in_get_its_error_not_a_second_try() {
        let gate = Mutex::new(Gate::default());
        let tries = AtomicUsize::new(0);
        let start = std::sync::Barrier::new(8);
        let got: Vec<Result<u32, Error>> = std::thread::scope(|s| {
            let calls: Vec<_> = (0..8)
                .map(|_| {
                    s.spawn(|| {
                        start.wait();
                        single_flight(&gate, || None, || {
                            tries.fetch_add(1, Ordering::SeqCst);
                            std::thread::sleep(Duration::from_millis(300));
                            Err(Error::new(ErrorCode::AuthFailed, "The server refused the password: enter it again."))
                        })
                    })
                })
                .collect();
            calls.into_iter().map(|c| c.join().unwrap()).collect()
        });
        assert_eq!(tries.load(Ordering::SeqCst), 1, "one sign-in for eight calls");
        assert!(got.iter().all(|r| r.as_ref().is_err_and(|e| e.code == ErrorCode::AuthFailed)), "{got:?}");
        // later: the failure is not an answer for a call that did not wait for it
        assert_eq!(single_flight(&gate, || None, || Ok(7)).unwrap(), 7);
        assert!(gate.lock().unwrap().failed.is_none(), "a good sign-in clears the failure");
    }

    /// One sign-in for calls that came together; the others use what it made.
    #[test]
    fn calls_that_waited_for_a_good_sign_in_use_its_client() {
        let gate = Mutex::new(Gate::default());
        let made: Mutex<Option<u32>> = Mutex::new(None);
        let tries = AtomicUsize::new(0);
        let start = std::sync::Barrier::new(8);
        std::thread::scope(|s| {
            for _ in 0..8 {
                s.spawn(|| {
                    start.wait();
                    let r = single_flight(&gate, || *made.lock().unwrap(), || {
                        tries.fetch_add(1, Ordering::SeqCst);
                        std::thread::sleep(Duration::from_millis(100));
                        *made.lock().unwrap() = Some(42);
                        Ok(42)
                    });
                    assert_eq!(r.unwrap(), 42);
                });
            }
        });
        assert_eq!(tries.load(Ordering::SeqCst), 1);
    }

    /// A sign-in that panicked (a bug, a cancelled call) leaves no call stuck: the gate opens and the next call tries.
    #[test]
    fn a_sign_in_that_panicked_does_not_hold_the_gate() {
        let gate = Mutex::new(Gate::default());
        let first = std::thread::scope(|s| s.spawn(|| single_flight::<u32>(&gate, || None, || panic!("sign-in bug"))).join());
        assert!(first.is_err(), "the panic reached its own call only");
        assert_eq!(single_flight(&gate, || None, || Ok(3)).unwrap(), 3);
    }

    /// A sign-in the player asked for always runs, even right after a background one failed, and a good one clears that
    /// failure so a call that waited behind it signs in with the new client.
    #[test]
    fn a_sign_in_the_player_asked_for_always_runs() {
        let id = format!("gate-test-{}", std::process::id());
        let g = gate(&id);
        let _ = single_flight::<u32>(&g, || None, || Err(Error::new(ErrorCode::Network, "off")));
        assert!(g.lock().unwrap().failed.is_some());
        let ran = AtomicUsize::new(0);
        assert!(as_asked::<()>(&id, || { ran.fetch_add(1, Ordering::SeqCst); Err(Error::new(ErrorCode::AuthFailed, "typo")) }).is_err());
        assert!(g.lock().unwrap().failed.as_ref().is_some_and(|(_, e)| e.code == ErrorCode::Network), "a typo is not the page's answer");
        as_asked(&id, || { ran.fetch_add(1, Ordering::SeqCst); Ok(()) }).unwrap();
        assert_eq!(ran.load(Ordering::SeqCst), 2);
        assert!(g.lock().unwrap().failed.is_none());
        lock(&SIGNING).remove(&id);
    }
}
