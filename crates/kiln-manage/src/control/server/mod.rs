//! The daemon's port (`kilnctl control serve`, control-port.md sections 2 to 6): TLS 1.3 ([`tls`]), HTTP/1.1
//! ([`http`]), the SCRAM login, sessions and tokens ([`session`]), the limits ([`limits`]), the audit log ([`audit`]),
//! uploads and downloads in the file areas ([`files`]) and the WebSocket's KAP opening ([`ws`]).
//!
//! Two traits plug the rest in (lane B):
//! - [`HostOps`]: the `host.*` ops a backend serves (Docker's manager socket, or kilnctl), its state, its push topics
//!   and its file areas;
//! - [`Relay`]: Kiln.Admin's ops and topics while the game is up (one upstream KAP connection).
//!
//! The core serves the logins, tokens and audit ops itself (`HostOp::core`), checks every call against the role
//! tables ([`proto::may_call_with`]) before it reaches either trait, and audits every op that changes something.
//!
//! Lane B's half: [`relay`] (the [`Relay`] over one upstream KAP/1 connection), [`host`] (the [`HostOps`] of a Docker
//! image or a kilnctl host, with [`tasks`], [`logs`] and [`ops`]), and [`daemon`] (`kilnctl control serve`).

pub mod audit;
#[cfg(unix)]
pub mod daemon;
pub mod files;
#[cfg(unix)]
pub mod host;
pub mod http;
pub mod limits;
pub mod logs;
#[cfg(unix)]
pub mod ops;
pub mod proxy;
pub mod relay;
pub mod session;
#[doc(hidden)]
pub mod stub;
pub mod tasks;
pub mod tls;
pub mod ws;

#[cfg(test)]
mod tests;

use super::auth_store::{self, AuthStore, Origin};
use super::jail::{self, DiskGuard, Jail, StatFn};
use super::proto::{self, Area, HostState, Role, Verifier, code};
use crate::admin::protocol::ServerIdent;
use crate::{Error, ErrorCode, Result};
use serde_json::{Map, Value, json};
use std::future::Future;
use std::net::{IpAddr, SocketAddr};
use std::path::{Path, PathBuf};
use std::pin::Pin;
use std::sync::Arc;
use std::time::Instant;
use tokio::sync::{mpsc, watch};

pub type BoxFut<'a, T> = Pin<Box<dyn Future<Output = T> + Send + 'a>>;

/// The files in the state folder (`/data/state/control/` in Docker).
pub const TLS_CERT_FILE: &str = "tls-cert.pem";
pub const TLS_KEY_FILE: &str = "tls-key.pem";
pub const AUDIT_FILE: &str = "audit.jsonl";
pub const UPLOADS_DIR: &str = "uploads";
/// The longest op name the daemon looks at (KAP's are short); a longer one is `unknown_op`.
pub const MAX_OP_NAME: usize = 128;

// ---------------------------------------------------------------------------------------------------------------
// What lane B plugs in

/// Who calls an op. The core fills it from the session or token; clients cannot set any of it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Caller {
    /// The login's name, or `token:<name>` for a script token.
    pub user: String,
    pub role: Role,
    pub ip: IpAddr,
    pub cred: Cred,
}

impl Caller {
    /// `<user> (control port)`: the `by` the relay puts on Kiln.Admin's ops that take one (section 2.3).
    pub fn by(&self) -> String {
        format!("{} (control port)", self.user)
    }

    /// `control:<user>`: the `source` of console commands.
    pub fn source(&self) -> String {
        format!("control:{}", self.user)
    }

    /// Who owns what this caller leaves behind (an upload): the login's name, or `token#<id>` for a token (token
    /// names are shown to people; the id is what tells two tokens apart). Login names cannot hold `#`.
    pub fn principal(&self) -> String {
        match &self.cred {
            Cred::Token(id) => format!("token#{id}"),
            Cred::Session(_) => self.user.clone(),
        }
    }
}

/// How the caller signed in.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Cred {
    /// A session from a login: the SHA-256 of its bearer (the map key; never the bearer).
    Session([u8; 32]),
    /// A script token, by id.
    Token(String),
}

/// An op's refusal or failure: `res{ok: false, code, error}`, and `{ok: false, code, error}` with the code's HTTP
/// status over REST.
#[derive(Debug, Clone, PartialEq)]
pub struct OpError {
    pub code: String,
    pub message: String,
    pub detail: Option<Value>,
}

impl OpError {
    pub fn new(code: &str, message: impl Into<String>) -> OpError {
        OpError { code: code.into(), message: message.into(), detail: None }
    }

    pub fn with_detail(mut self, detail: Value) -> OpError {
        self.detail = Some(detail);
        self
    }
}

impl From<Error> for OpError {
    fn from(e: Error) -> OpError {
        if let Some((need, free)) = jail::as_disk_full(&e) {
            return OpError::new(code::DISK_FULL, e.message).with_detail(json!({"need": need, "free": free}));
        }
        let c = match e.code {
            ErrorCode::InvalidArgument | ErrorCode::Parse | ErrorCode::Schema => code::INVALID_ARGUMENT,
            ErrorCode::NotFound => code::NOT_FOUND,
            ErrorCode::Permission => code::FORBIDDEN,
            ErrorCode::AlreadyExists | ErrorCode::Conflict => code::CONFLICT,
            ErrorCode::Refused | ErrorCode::ConsentRequired | ErrorCode::GameRunning => code::REFUSED,
            ErrorCode::Busy => code::BUSY,
            ErrorCode::Timeout => code::TIMEOUT,
            ErrorCode::AuthFailed => code::AUTH_FAILED,
            ErrorCode::Internal => code::INTERNAL,
            _ => code::OP_FAILED,
        };
        OpError { code: c.into(), message: e.message, detail: None }
    }
}

pub type OpResult = std::result::Result<Value, OpError>;

/// The host's state as the core shows it (`/v1/health`, `host.state`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HostSnapshot {
    pub state: HostState,
    /// RFC 3339 UTC.
    pub since: Option<String>,
    pub held: bool,
    pub held_by: Option<String>,
}

impl HostSnapshot {
    pub fn new(state: HostState) -> HostSnapshot {
        HostSnapshot { state, since: Some(crate::util::now_rfc3339()), held: state == HostState::Held, held_by: None }
    }

    /// `host.state`'s push.
    pub fn to_json(&self) -> Value {
        json!({"state": self.state, "since": self.since, "held": self.held, "heldBy": self.held_by})
    }
}

/// A subscription's pushes for one subscriber. Dropping it unsubscribes (the provider counts its receivers).
pub struct Subscription {
    pub rx: mpsc::Receiver<Value>,
    /// Kept alive with the subscription (e.g. a reference count's guard).
    pub guard: Option<Box<dyn Send + Sync>>,
}

/// A host backend (lane B: Docker's manager socket, or kilnctl).
pub trait HostOps: Send + Sync + 'static {
    /// `docker`, `kilnctl` (or `stub`).
    fn kind(&self) -> &str;

    /// The state now, and a watch that changes when it does.
    fn state(&self) -> watch::Receiver<HostSnapshot>;

    /// A `host.*` op the core does not serve itself, already allowed for the caller's role (and audited by the core
    /// when it writes). Tasks answer `{task}` at once. Uploads named in `args` come from [`OpCtx::take_upload`].
    fn call(&self, ctx: OpCtx, caller: Caller, op: String, args: Map<String, Value>) -> BoxFut<'_, OpResult>;

    /// An area's folder (`sub`: the log folder, for [`Area::Logs`]). `None`: this host has no such area.
    fn area_root(&self, area: Area, sub: Option<&str>) -> Option<PathBuf>;

    /// The world's save folder: its size is kept free on top of 2 GiB by the disk guard.
    fn save_dir(&self) -> Option<PathBuf> {
        None
    }

    /// A host topic's pushes (`host.tasks`, `host.log.*`); `host.state` is the core's. `None`: no such topic.
    fn subscribe(&self, topic: &str) -> Option<Subscription> {
        let _ = topic;
        None
    }
}

/// Kiln.Admin as the relay sees it while the game is up (from its own `hello` and `ready`).
#[derive(Debug, Clone, PartialEq)]
pub struct Upstream {
    /// Changes with every new upstream connection (a game restart): sockets then get `bye` and reconnect.
    pub epoch: u64,
    pub kiln: Option<String>,
    pub admin: Option<String>,
    pub server: ServerIdent,
    pub ops: Vec<String>,
    pub topics: Vec<String>,
    pub restart: Option<Value>,
}

/// Kiln.Admin's side (lane B): one upstream KAP/1 connection, shared by every client.
pub trait Relay: Send + Sync + 'static {
    /// `Some` while the game is up and the upstream connection is ready.
    fn upstream(&self) -> watch::Receiver<Option<Arc<Upstream>>>;

    /// One Kiln.Admin op, already allowed for the caller's role; the relay fills in `by`, `source` and `level`
    /// (section 2.3). Answers `res`'s `data`, or its `code` and `error` (`game_down`, `shutting_down`, `busy` ...).
    fn call(&self, caller: Caller, op: String, args: Map<String, Value>) -> BoxFut<'_, OpResult>;

    /// A Kiln.Admin topic's pushes for one subscriber. The receiver ends when the game stops.
    fn subscribe(&self, caller: Caller, topic: String, every_ms: Option<u64>) -> BoxFut<'_, std::result::Result<Subscription, OpError>>;
}

/// What a host op may use from the core: uploads, the jail, the disk guard, the audit log.
#[derive(Clone)]
pub struct OpCtx {
    core: Arc<Core>,
}

impl OpCtx {
    /// Takes an upload this caller made (`PUT /v1/upload`); it is no longer listed. The file is deleted when the
    /// answer is dropped, unless the host moved it away first ([`files::UploadFile::path`]).
    pub fn take_upload(&self, caller: &Caller, id: &str) -> std::result::Result<files::UploadFile, OpError> {
        self.core.uploads.take(&caller.principal(), id)
    }

    /// The disk guard for a write: 2 GiB plus the world's save folder must stay free.
    pub fn disk_guard(&self) -> DiskGuard {
        self.core.disk_guard()
    }

    /// An area's jail (`sub`: the log folder).
    pub fn jail(&self, area: Area, sub: Option<&str>) -> std::result::Result<Jail, OpError> {
        self.core.jail(area, sub)
    }

    pub fn audit(&self) -> &audit::Audit {
        &self.core.audit
    }
}

// ---------------------------------------------------------------------------------------------------------------
// Configuration and start

#[derive(Clone)]
pub struct Config {
    /// `auth.json`, the TLS key and certificate, `audit.jsonl`, `uploads/` (made 0700 when missing).
    pub state_dir: PathBuf,
    /// `KILN_CONTROL_BIND` and `KILN_CONTROL_PORT` (port 0: any, for tests).
    pub bind: SocketAddr,
    /// `KILN_CONTROL_TLS_CERT` and `_KEY` (PEM): the host's own certificate instead of the one made at first start.
    pub tls_files: Option<(PathBuf, PathBuf)>,
    /// `KILN_CONTROL_PROXY_FROM` ([`proxy::parse_list`]): TCP proxies in front of the port. A connection from one of
    /// them must start with a PROXY protocol header (v1 or v2), and its client's address counts for the limits and the
    /// audit log. Empty: no proxy (a header is never read).
    pub proxy_from: Vec<proxy::Cidr>,
    /// Where a generated password is shown (`/data/state/control-password.txt`); deleted when the owner changes it.
    pub password_file: Option<PathBuf>,
    /// The daemon's version, for `host.status.control`.
    pub version: String,
    pub limits: limits::LimitsConfig,
    /// Tests: an injected `statvfs` for the disk guard.
    pub stat: Option<Arc<StatFn>>,
}

impl Config {
    pub fn new(state_dir: &Path, bind: SocketAddr) -> Config {
        Config {
            state_dir: state_dir.to_path_buf(),
            bind,
            tls_files: None,
            proxy_from: Vec::new(),
            password_file: None,
            version: env!("CARGO_PKG_VERSION").into(),
            limits: limits::LimitsConfig::default(),
            stat: None,
        }
    }
}

/// What [`init_state`] did, for the start banner.
#[derive(Clone)]
pub struct Init {
    /// The key pin, `sha256//...`.
    pub pin: String,
    /// A password made now for the `owner` login: show it once (it is also in `password_file`).
    pub generated_password: Option<String>,
    /// The certificate was made now.
    pub new_certificate: bool,
}

/// Never prints the generated password (a `{:?}` in a log line must not leak it).
impl std::fmt::Debug for Init {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Init")
            .field("pin", &self.pin)
            .field("generated_password", &self.generated_password.as_ref().map(|_| "<secret>"))
            .field("new_certificate", &self.new_certificate)
            .finish()
    }
}

/// Prepares the state folder before [`Server::bind`]: the TLS identity (made at first start), and the owner login
/// (`env_password` = `KILN_CONTROL_PASSWORD(_FILE)` wins at every start; without it and without an owner, a generated
/// password, written to `password_file`). Never logs a secret.
pub fn init_state(cfg: &Config, env_password: Option<&str>) -> Result<Init> {
    make_private_dir(&cfg.state_dir)?;
    let id = tls::load_or_create(&cfg.state_dir, cfg.tls_files.as_ref())?;
    let mut store = AuthStore::open(&cfg.state_dir.join(auth_store::AUTH_FILE))?;
    let mut generated = None;
    let changed = if let Some(pw) = env_password {
        // the environment's password wins: a generated one shown earlier no longer works, so its file goes
        if let Some(file) = &cfg.password_file {
            let _ = std::fs::remove_file(file);
        }
        store.apply_env_password(pw)?
    } else if let Some(pw) = store.ensure_owner()? {
        if let Some(file) = &cfg.password_file {
            auth_store::write_private(file, format!("{pw}\n").as_bytes())?;
        }
        generated = Some(pw);
        true
    } else {
        false
    };
    if changed || !store.path().exists() {
        store.save()?;
    }
    Ok(Init { pin: id.pin, generated_password: generated, new_certificate: id.generated })
}

/// Makes a folder only its owner can enter (0700 on Unix), and its parents.
pub fn make_private_dir(dir: &Path) -> Result<()> {
    std::fs::create_dir_all(dir).map_err(|e| Error::new(ErrorCode::Io, format!("{}: {e}", dir.display())))?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(dir, std::fs::Permissions::from_mode(0o700)).map_err(|e| Error::new(ErrorCode::Io, format!("{}: {e}", dir.display())))?;
    }
    Ok(())
}

/// The shared state behind every connection.
pub struct Core {
    pub(crate) cfg: Config,
    pub(crate) auth: std::sync::Mutex<AuthStore>,
    pub(crate) secret: crate::control::scram::Key,
    pub(crate) sessions: session::Sessions,
    pub(crate) pending: session::PendingLogins,
    pub(crate) backoff: limits::Backoff,
    pub(crate) site_starts: limits::SiteRate,
    pub(crate) op_slots: limits::OpSlots,
    pub(crate) conns: Arc<limits::Conns>,
    pub(crate) audit: audit::Audit,
    pub(crate) uploads: files::Uploads,
    pub(crate) host: Arc<dyn HostOps>,
    pub(crate) relay: Option<Arc<dyn Relay>>,
    pub(crate) tls: tls::Identity,
}

impl Core {
    pub(crate) fn ctx(self: &Arc<Self>) -> OpCtx {
        OpCtx { core: self.clone() }
    }

    pub(crate) fn disk_guard(&self) -> DiskGuard {
        let save = self.host.save_dir().map(|d| jail::folder_bytes(&d)).unwrap_or(0);
        let reserve = jail::RESERVE_BYTES.saturating_add(save);
        match &self.cfg.stat {
            Some(stat) => DiskGuard::with_stat(reserve, stat.clone()),
            None => DiskGuard::new(save),
        }
    }

    pub(crate) fn jail(&self, area: Area, sub: Option<&str>) -> std::result::Result<Jail, OpError> {
        let name = match sub {
            Some(s) => format!("{}/{s}", area.as_str()),
            None => area.as_str().to_string(),
        };
        let root = self.host.area_root(area, sub).ok_or_else(|| OpError::new(code::NOT_FOUND, format!("this server has no {name} area")))?;
        // the host's own path stays on the host
        Jail::open(&root).map(|j| j.named(&name)).map_err(|e| {
            let mut oe = OpError::from(e);
            oe.message = format!("the {name} area cannot be opened");
            oe.detail = None;
            oe
        })
    }

    /// The game's upstream now (`None`: down, or no relay).
    pub(crate) fn upstream(&self) -> Option<Arc<Upstream>> {
        self.relay.as_ref().and_then(|r| r.upstream().borrow().clone())
    }

    /// Is a credential still good (a WebSocket checks it while open)?
    pub(crate) fn cred_alive(&self, cred: &Cred) -> bool {
        match cred {
            Cred::Session(key) => self.sessions.alive(key, Instant::now()),
            Cred::Token(id) => limits::lock(&self.auth).file().tokens.iter().any(|t| &t.id == id),
        }
    }

    /// [`Core::cred_alive`] for a transfer in progress: its traffic keeps a session from going idle (a long upload is
    /// activity); a session ended by logout, a password change or a removed login, or a removed token, stops it.
    pub(crate) fn cred_in_use(&self, cred: &Cred) -> bool {
        match cred {
            Cred::Session(key) => self.sessions.touch(key, Instant::now()),
            Cred::Token(_) => self.cred_alive(cred),
        }
    }
}

/// The daemon's listener.
pub struct Server {
    core: Arc<Core>,
    listener: tokio::net::TcpListener,
}

impl Server {
    /// Reads the state folder ([`init_state`] first), binds the port. Host ops come from `host`; Kiln.Admin's from
    /// `relay` (none: they answer `game_down`).
    pub async fn bind(cfg: Config, host: Arc<dyn HostOps>, relay: Option<Arc<dyn Relay>>) -> Result<Server> {
        make_private_dir(&cfg.state_dir)?;
        let tls = tls::load_or_create(&cfg.state_dir, cfg.tls_files.as_ref())?;
        let store = AuthStore::open(&cfg.state_dir.join(auth_store::AUTH_FILE))?;
        let secret = store.secret();
        let uploads = files::Uploads::open(&cfg.state_dir.join(UPLOADS_DIR))?;
        let listener = tokio::net::TcpListener::bind(cfg.bind).await.map_err(|e| Error::new(ErrorCode::Io, format!("binding {}: {e}", cfg.bind)))?;
        let core = Core {
            sessions: session::Sessions::new(cfg.limits.clone()),
            pending: session::PendingLogins::new(cfg.limits.clone()),
            backoff: limits::Backoff::new(cfg.limits.clone()),
            site_starts: limits::SiteRate::new(cfg.limits.site_starts_per_s, cfg.limits.login_starts_per_s, cfg.limits.site_starts_burst),
            op_slots: limits::OpSlots::new(cfg.limits.clone()),
            conns: limits::Conns::new(cfg.limits.clone()),
            audit: audit::Audit::new(&cfg.state_dir.join(AUDIT_FILE)),
            auth: std::sync::Mutex::new(store),
            secret,
            uploads,
            host,
            relay,
            tls,
            cfg,
        };
        Ok(Server { core: Arc::new(core), listener })
    }

    pub fn local_addr(&self) -> SocketAddr {
        self.listener.local_addr().expect("a bound listener has an address")
    }

    /// The key pin, `sha256//...`.
    pub fn pin(&self) -> String {
        self.core.tls.pin.clone()
    }

    /// Accepts connections until `shutdown` resolves. Expired uploads, logins and sessions are swept every minute.
    pub async fn serve(self, shutdown: impl Future<Output = ()> + Send) -> Result<()> {
        let core = self.core.clone();
        let sweeper = tokio::spawn({
            let core = core.clone();
            async move {
                let mut tick = tokio::time::interval(std::time::Duration::from_secs(60));
                loop {
                    tick.tick().await;
                    let now = Instant::now();
                    core.sessions.sweep(now);
                    core.pending.sweep(now);
                    core.backoff.sweep(now);
                    core.site_starts.sweep(now);
                    core.uploads.sweep();
                    // counts of audit lines left out, so a restart does not lose them
                    core.audit.flush();
                }
            }
        });
        tokio::pin!(shutdown);
        loop {
            tokio::select! {
                _ = &mut shutdown => break,
                accepted = self.listener.accept() => {
                    let Ok((tcp, peer)) = accepted else {
                        // out of file handles: give connections time to close instead of spinning
                        tokio::time::sleep(std::time::Duration::from_millis(100)).await;
                        continue;
                    };
                    let _ = tcp.set_nodelay(true);
                    tokio::spawn(http::serve_conn(core.clone(), tcp, peer));
                }
            }
        }
        sweeper.abort();
        core.audit.flush();
        Ok(())
    }

    /// Serves on the current runtime until the handle is dropped (tests, and in-process use).
    pub fn spawn(self) -> ServerHandle {
        let (tx, rx) = tokio::sync::oneshot::channel::<()>();
        let addr = self.local_addr();
        let pin = self.pin();
        let core = self.core.clone();
        let task = tokio::spawn(self.serve(async move {
            let _ = rx.await;
        }));
        ServerHandle { addr, pin, core, _stop: tx, task }
    }
}

/// A running server; dropping it stops the listener.
pub struct ServerHandle {
    pub addr: SocketAddr,
    pub pin: String,
    #[allow(dead_code)]
    pub(crate) core: Arc<Core>,
    _stop: tokio::sync::oneshot::Sender<()>,
    #[allow(dead_code)]
    task: tokio::task::JoinHandle<Result<()>>,
}

// ---------------------------------------------------------------------------------------------------------------
// Dispatch: one op, from the WebSocket or `POST /v1/op/<name>`

/// Runs one op for `caller`: the role check, then the core's own ops, the host's, or the relay's. Audits what writes.
pub(crate) async fn dispatch(core: &Arc<Core>, caller: &Caller, op: &str, args: Map<String, Value>) -> OpResult {
    let started = Instant::now();
    if op.is_empty() || op.len() > MAX_OP_NAME {
        return Err(OpError::new(code::UNKNOWN_OP, "no such op"));
    }
    let host_op = proto::host_op(op);
    if proto::is_host_name(op) && host_op.is_none() {
        return Err(OpError::new(code::UNKNOWN_OP, format!("no op {op:?}")));
    }
    // the role rule of `host.logs` looks at `file`: only the four log names are accepted (and one is required), so a
    // host never sees a spelling the rule did not, nor picks a log of its own
    if op == "host.logs" && !args.get("file").and_then(Value::as_str).is_some_and(|f| proto::LOG_FOLDERS.contains(&f)) {
        return Err(OpError::new(code::INVALID_ARGUMENT, "file is game, kiln, manager or run"));
    }
    if !proto::may_call_with(caller.role, &caller.user, op, &args) {
        let e = OpError::new(code::FORBIDDEN, format!("a {} login may not call {op}", caller.role.as_str()));
        core.audit.op(caller, op, &args, Err(&e), started.elapsed());
        return Err(e);
    }
    let audited = host_op.map(|h| h.writes).unwrap_or_else(|| !proto::VIEWER_ADMIN_OPS.contains(&op));
    let audit_args = if audited { Some(args.clone()) } else { None };
    // a host or Kiln.Admin op takes a place in flight: one login's, and the share of all logins but owners, so neither
    // fills the relay's queue for the owners
    let slot = match host_op {
        Some(h) if h.core => None,
        _ => match core.op_slots.take(&caller.principal(), caller.role == Role::Owner) {
            Ok(slot) => Some(slot),
            Err(full) => {
                let e = match full {
                    limits::OpsFull::Login => OpError::new(code::BUSY, format!("this login has {} requests in flight; wait for some to end", core.cfg.limits.ops_per_login)),
                    limits::OpsFull::Others => OpError::new(code::BUSY, "the server is busy with other logins' requests; try again"),
                };
                if let Some(a) = &audit_args {
                    core.audit.op(caller, op, a, Err(&e), started.elapsed());
                }
                return Err(e);
            }
        },
    };
    let result = match host_op {
        Some(h) if h.core => core_op(core, caller, op, args),
        Some(_) => {
            let r = core.host.call(core.ctx(), caller.clone(), op.to_string(), args).await;
            if op == "host.status" {
                r.map(|mut v| {
                    if let Some(o) = v.as_object_mut() {
                        o.insert("control".into(), json!({"version": core.cfg.version, "user": caller.user, "role": caller.role}));
                    }
                    v
                })
            } else {
                r
            }
        }
        None => match (&core.relay, core.upstream()) {
            (Some(relay), Some(_)) => relay.call(caller.clone(), op.to_string(), args).await,
            _ => Err(OpError::new(code::GAME_DOWN, "the game is not running")),
        },
    };
    drop(slot);
    if let Some(a) = audit_args {
        core.audit.op(caller, op, &a, result.as_ref().map(|_| ()), started.elapsed());
    }
    result
}

fn arg_str<'a>(args: &'a Map<String, Value>, k: &str) -> std::result::Result<&'a str, OpError> {
    args.get(k).and_then(Value::as_str).ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, format!("{k} is required (a string)")))
}

fn arg_role(args: &Map<String, Value>) -> std::result::Result<Role, OpError> {
    let r = arg_str(args, "role")?;
    Role::parse(r).ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, "role is viewer, operator or owner"))
}

fn arg_verifier(args: &Map<String, Value>) -> std::result::Result<Verifier, OpError> {
    let v = args.get("verifier").ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, "verifier is required ({salt, kdf, storedKey, serverKey})"))?;
    let v: Verifier = serde_json::from_value(v.clone()).map_err(|e| OpError::new(code::INVALID_ARGUMENT, format!("verifier: {e}")))?;
    v.check().map_err(|why| OpError::new(code::INVALID_ARGUMENT, format!("verifier: {why}")))?;
    Ok(v)
}

/// The core's own ops: logins, tokens, audit (owner; a user's own verifier: anyone).
fn core_op(core: &Arc<Core>, caller: &Caller, op: &str, args: Map<String, Value>) -> OpResult {
    let save = |store: &AuthStore| store.save().map_err(OpError::from);
    match op {
        "host.users" => Ok(json!({"users": limits::lock(&core.auth).users()})),
        "host.user_add" => {
            let name = arg_str(&args, "name")?;
            let role = arg_role(&args)?;
            let v = arg_verifier(&args)?;
            let mut store = limits::lock(&core.auth);
            store.add_user(name, role, v)?;
            save(&store)?;
            Ok(json!({"user": {"name": name, "role": role}}))
        }
        "host.user_set_verifier" => {
            let name = arg_str(&args, "name")?;
            let v = arg_verifier(&args)?;
            let was = {
                let mut store = limits::lock(&core.auth);
                let was = store.set_verifier(name, v, Origin::Set)?;
                save(&store)?;
                was
            };
            // a changed password signs that login out everywhere but here
            let keep = match &caller.cred {
                Cred::Session(k) if caller.user == name => Some(*k),
                _ => None,
            };
            core.sessions.remove_user(name, keep.as_ref());
            if was == Origin::Generated && name == auth_store::OWNER {
                if let Some(f) = &core.cfg.password_file {
                    let _ = std::fs::remove_file(f);
                }
            }
            Ok(json!({"changed": name}))
        }
        "host.user_remove" => {
            let name = arg_str(&args, "name")?;
            {
                let mut store = limits::lock(&core.auth);
                store.remove_user(name)?;
                save(&store)?;
            }
            core.sessions.remove_user(name, None);
            Ok(json!({"removed": name}))
        }
        "host.tokens" => Ok(json!({"tokens": limits::lock(&core.auth).tokens()})),
        "host.token_add" => {
            let name = arg_str(&args, "name")?;
            let role = arg_role(&args)?;
            let mut store = limits::lock(&core.auth);
            let (info, bearer) = store.add_token(name, role)?;
            save(&store)?;
            // shown once; never stored or logged
            Ok(json!({"token": bearer, "id": info.id, "name": info.name, "role": info.role, "created": info.created}))
        }
        "host.token_remove" => {
            let id = arg_str(&args, "id")?;
            let mut store = limits::lock(&core.auth);
            store.remove_token(id)?;
            save(&store)?;
            Ok(json!({"removed": id}))
        }
        "host.audit" => {
            let since = args.get("since").and_then(Value::as_str);
            let limit = args.get("limit").and_then(Value::as_u64).unwrap_or(200).clamp(1, 5000) as usize;
            Ok(json!({"entries": core.audit.read(since, limit)}))
        }
        _ => Err(OpError::new(code::UNKNOWN_OP, format!("no op {op:?}"))),
    }
}
