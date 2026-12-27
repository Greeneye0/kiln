//! The KAP relay (control-port.md section 2.3): **one** KAP/1 connection to Kiln.Admin on the container's (or host's)
//! loopback, shared by every client of the port.
//!
//! - **Finding Kiln.Admin.** Before every connection the relay asks its [`Locate`] for Kiln.Admin's folder (the data
//!   root the server booted with, `admin::datadir`; trap 5 of the SSH lane) and reads `endpoint.json` and
//!   `admin-token` from it. While there is none, or its listener refuses (a stale file), the game is down: it tries
//!   again with a backoff of 1 to 10 s.
//! - **The handshake** is KAP's (`hello` -> `auth` -> `ready`, both MACs checked); the client name is
//!   `kiln-control/<version>`. `ready` becomes an [`Upstream`] with a new epoch, which tells every socket of the port
//!   to say `bye{game_up}` and reconnect. When the connection ends the upstream goes back to `None` (`bye{game_down}`).
//! - **Requests.** Clients' ids are never sent: each relayed request gets an id of the relay's own, and its answer
//!   goes back to the caller that sent it, whatever the order the answers come in. At most [`RelayConfig::inflight`]
//!   requests are upstream at once (Kiln.Admin's 64 per connection) and [`RelayConfig::waiting`] wait for a place
//!   (fairly, in order); past that the request answers `busy` at once. A caller that goes away while it waits (a
//!   closed connection drops its request) gives its place back. A request already sent keeps its place upstream until
//!   Kiln.Admin answers it (or the connection ends), also when its caller went away: Kiln.Admin counts it in flight
//!   until then, and a 65th would be answered `busy`. The core caps one login at 64 ops in flight and the logins that
//!   are not owners at 192 together, so with 64 + 256 = 320 places an owner always finds room
//!   ([`RelayConfig::check_room`]: never fewer than [`MIN_QUEUE`]). A request still unanswered when the game stops
//!   answers `shutting_down`.
//! - **Budgets.** The relay waits for an answer as long as Kiln.Admin's own budget for the request (its op's, the waits
//!   the request names) plus [`RelayConfig::slack`], so Kiln.Admin answers `timeout` first; a `timeoutMs` past
//!   [`MAX_WAIT_MS`] is refused.
//! - **Subscriptions** are counted per topic: the first subscriber sends `sub` upstream, the last one's going sends
//!   `unsub` (also a subscriber that went away while its `sub` was on its way). Pushes fan out to every subscriber's
//!   queue (256 pushes; a full queue loses pushes, as a slow KAP client does); a new subscriber of a topic already
//!   subscribed gets its latest push at once. `everyMs` is not passed on: the subscription is shared, and KAP/1's
//!   `sub` has no rate.
//! - **Attribution.** Whatever the client sent, the relay sets `by` = `<user> (control port)` on the ops that take
//!   one ([`BY_OPS`]) and on any other op whose request names a `by`, and `source` = `control:<user>` with `level`
//!   capped by role on the console ops ([`SOURCE_OPS`]): an owner up to `console`, an operator up to `admin` (the
//!   default for both is `admin`).
//! - **Roles.** The core checks every call and subscription against the role tables before the relay sees it; the
//!   relay checks again ([`proto::may_call`], [`proto::may_subscribe`]), so a call that reached it another way cannot
//!   pass the operator's denylist or the viewer's allowlist either.
//! - **Keepalive.** As KAP: a ping after 15 s without sending, the connection is dead after 45 s of silence, and
//!   Kiln.Admin's pings are answered.

use super::{BoxFut, Caller, OpError, OpResult, Relay, Subscription, Upstream};
use crate::admin::protocol::{self, ServerIdent};
use crate::control::proto::{self, Role, code};
use serde_json::{Map, Value, json};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, Weak};
use std::time::{Duration, Instant};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio::sync::{OwnedSemaphorePermit, Semaphore, mpsc, oneshot, watch};

/// Kiln.Admin's ops that take `by` (who asked; `Ops.By` in Kiln.Admin): the relay sets it to `<user> (control port)`.
/// A `by` a client sends with any other op is replaced too, so an op that learns to read one later cannot be told a
/// name the caller chose.
pub const BY_OPS: &[&str] = &[
    "server_restart", "server_restart_cancel", "supervisor_set", "update_stage", "update_remove", "update_cancel", "update_rollback",
    "backup_delete", "combat_tally",
];
/// Kiln.Admin's console ops: the relay sets `source` = `control:<user>` and caps `level` by role.
pub const SOURCE_OPS: &[&str] = &["command_run", "command_complete", "commands_describe"];
/// Kiln.Admin's longest `by` and `source` (admin-protocol.md sections 8 and 11).
pub const MAX_BY: usize = 120;
pub const MAX_SOURCE: usize = 80;
/// The fewest places upstream (in flight and waiting) the relay keeps, whatever the limits: the owner's room beside
/// the 192 ops of the logins that are not owners (control-port.md section 2.1; PLAN, cp-core round 4).
pub const MIN_QUEUE: usize = 256;
/// Pushes queued per subscriber; past that a subscriber loses pushes (never answers).
pub const SUB_QUEUE: usize = 256;
/// Topics whose pushes are whole states: a new subscriber of one already subscribed gets the latest at once, as a new
/// KAP subscriber of `state` does. Others (`log`: new lines) start with the next push.
pub const REPLAY_TOPICS: &[&str] = &["state", "metrics"];
/// The longest wait a request may name (`timeoutMs`) through the port: 10 minutes. Kiln.Admin takes any, and counts the
/// request in flight that long; past this the relay refuses it, so its own budget always covers Kiln.Admin's.
pub const MAX_WAIT_MS: f64 = 600_000.0;
/// `bases_place_altar`'s wait when the request names none (Kiln.Admin's `AltarPlaceRequest.DefaultTimeoutMs`): its
/// budget holds three of them.
pub const ALTAR_DEFAULT_WAIT_MS: u64 = 10_000;

/// Where Kiln.Admin's folder is (`<data root>/kiln-admin`): asked again before every connection, because a server
/// booted with a profile's data folder moves it.
pub type Locate = Arc<dyn Fn() -> Option<PathBuf> + Send + Sync>;

/// The relay's numbers.
#[derive(Debug, Clone)]
pub struct RelayConfig {
    /// Requests upstream at once (Kiln.Admin answers `busy` past 64 per connection).
    pub inflight: usize,
    /// Requests waiting for a place; past that `busy` at once.
    pub waiting: usize,
    /// The longest wait between two connection attempts.
    pub retry_max: Duration,
    /// A ping after this long without sending.
    pub ping: Duration,
    /// The connection is dead after this long without hearing anything.
    pub idle: Duration,
    /// The handshake's deadline.
    pub handshake: Duration,
    /// Added to an op's own budget ([`protocol::op_budget`]) before the relay stops waiting (Kiln.Admin answers
    /// `timeout` itself at its budget).
    pub slack: Duration,
    /// `auth.client`.
    pub client: String,
}

impl Default for RelayConfig {
    fn default() -> RelayConfig {
        RelayConfig {
            inflight: protocol::MAX_INFLIGHT as usize,
            waiting: 256,
            retry_max: Duration::from_secs(10),
            ping: Duration::from_secs(protocol::PING_INTERVAL_S),
            idle: Duration::from_secs(protocol::IDLE_TIMEOUT_S),
            handshake: Duration::from_secs(protocol::HANDSHAKE_TIMEOUT_S),
            slack: Duration::from_secs(15),
            client: format!("kiln-control/{}", crate::version()),
        }
    }
}

impl RelayConfig {
    /// The relay's queue must hold every op the core lets through while an owner still finds a place: the logins that
    /// are not owners (`ops_others`) and one owner login (`ops_per_login`), and never fewer than [`MIN_QUEUE`] places.
    /// Grows `waiting` when it is short.
    pub fn check_room(mut self, limits: &super::limits::LimitsConfig) -> RelayConfig {
        let need = limits.ops_others.saturating_add(limits.ops_per_login).max(MIN_QUEUE);
        if self.inflight.saturating_add(self.waiting) < need {
            self.waiting = need.saturating_sub(self.inflight);
        }
        self
    }
}

fn log(msg: &str) {
    eprintln!("kiln-control: relay: {msg}");
}

/// A request's place among the waiting ones: given back when the wait ends, also when the caller's future is dropped
/// mid-wait (a REST caller that closed its connection), so the count never keeps places nobody holds.
struct WaitPlace<'a>(&'a AtomicUsize);

impl Drop for WaitPlace<'_> {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::SeqCst);
    }
}

/// The relay: [`Relay`] for the core. Dropping it stops its connection task and closes the upstream connection.
pub struct KapRelay {
    inner: Arc<Inner>,
    task: tokio::task::JoinHandle<()>,
}

struct Inner {
    cfg: RelayConfig,
    up: watch::Sender<Option<Arc<Upstream>>>,
    session: Mutex<Option<Arc<Session>>>,
    slots: Arc<Semaphore>,
    waiting: AtomicUsize,
    epoch: AtomicU64,
    /// Connections made (tests: N clients, one upstream connection).
    connections: AtomicU64,
}

impl KapRelay {
    /// Starts the connection task on the current runtime.
    pub fn spawn(cfg: RelayConfig, locate: Locate) -> Arc<KapRelay> {
        let inner = Arc::new(Inner {
            slots: Arc::new(Semaphore::new(cfg.inflight.max(1))),
            cfg,
            up: watch::channel(None).0,
            session: Mutex::new(None),
            waiting: AtomicUsize::new(0),
            epoch: AtomicU64::new(0),
            connections: AtomicU64::new(0),
        });
        let task = tokio::spawn(connect_loop(Arc::downgrade(&inner), locate));
        Arc::new(KapRelay { inner, task })
    }

    /// Upstream connections made so far.
    pub fn connections(&self) -> u64 {
        self.inner.connections.load(Ordering::SeqCst)
    }

    /// Requests waiting for a place now.
    pub fn waiting(&self) -> usize {
        self.inner.waiting.load(Ordering::SeqCst)
    }

    /// Requests upstream now: places taken among [`RelayConfig::inflight`], also by requests whose caller went away.
    pub fn in_flight(&self) -> usize {
        self.inner.cfg.inflight.max(1).saturating_sub(self.inner.slots.available_permits())
    }

    /// The topics held on the current connection: `(topic, subscribers, subscribed upstream)`, sorted.
    pub fn topics(&self) -> Vec<(String, usize, bool)> {
        let Some(s) = self.inner.current() else { return Vec::new() };
        let mut v: Vec<_> = s.topics.lock().unwrap_or_else(|e| e.into_inner()).iter().map(|(k, t)| (k.clone(), t.subs.len(), t.upstream)).collect();
        v.sort();
        v
    }

    pub fn config(&self) -> &RelayConfig {
        &self.inner.cfg
    }

    /// Says `bye` upstream and closes the connection (the daemon's shutdown).
    pub fn close(&self) {
        if let Some(s) = self.inner.current() {
            s.send(json!({"t": "bye", "reason": "client"}));
            s.end(EndReason::Closed);
        }
    }
}

impl Drop for KapRelay {
    fn drop(&mut self) {
        self.task.abort();
        if let Some(s) = self.inner.current() {
            s.end(EndReason::Closed);
        }
        self.inner.up.send_replace(None);
    }
}

impl Inner {
    fn current(&self) -> Option<Arc<Session>> {
        self.session.lock().unwrap_or_else(|e| e.into_inner()).clone().filter(|s| !s.is_closed())
    }
}

// ---------------------------------------------------------------------------------------------------------------
// The connection

/// Why a session ended: what requests still in flight answer.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum EndReason {
    /// Kiln.Admin said `bye` (restart, shutdown, unload) or the connection broke: the game is stopping.
    Stopping,
    /// The relay closed it (shutdown).
    Closed,
}

struct Topic {
    subs: Vec<(u64, mpsc::Sender<Value>)>,
    /// `sub` was answered upstream.
    upstream: bool,
    /// The latest push, for a new subscriber of a topic already subscribed.
    last: Option<Value>,
}

/// A request upstream: where its answer goes, and its place among the [`RelayConfig::inflight`] (a `req`'s; `sub` and
/// `unsub` take none, Kiln.Admin does not count them). The place is given back when the entry goes: Kiln.Admin
/// answered, the relay stopped waiting at its budget, or the connection ended. Not when the caller goes away: the
/// request is still in flight upstream.
struct Waiter {
    tx: oneshot::Sender<Value>,
    _place: Option<OwnedSemaphorePermit>,
}

struct Session {
    epoch: u64,
    upstream: Arc<Upstream>,
    /// Encoded frames for the writer task.
    out: mpsc::UnboundedSender<Vec<u8>>,
    max_client_frame: usize,
    next_id: AtomicU64,
    waiters: Mutex<HashMap<u64, Waiter>>,
    topics: Mutex<HashMap<String, Topic>>,
    /// Serializes `sub`/`unsub` upstream, so a topic's count and its upstream subscription agree. Held across the
    /// upstream `sub` by a task of its own, so a subscriber that goes away meanwhile cannot leave it half done.
    sub_lock: Arc<tokio::sync::Mutex<()>>,
    next_sub: AtomicU64,
    closed: AtomicBool,
    ended: watch::Sender<bool>,
}

impl Session {
    fn is_closed(&self) -> bool {
        self.closed.load(Ordering::SeqCst)
    }

    /// Queues a frame; false once the connection is closing.
    fn send(&self, frame: Value) -> bool {
        if self.is_closed() {
            return false;
        }
        match encode(&frame) {
            Some(b) => self.out.send(b).is_ok(),
            None => false,
        }
    }

    /// Ends the session: requests in flight answer (their senders drop), subscribers' queues end.
    fn end(&self, _why: EndReason) {
        if self.closed.swap(true, Ordering::SeqCst) {
            return;
        }
        self.waiters.lock().unwrap_or_else(|e| e.into_inner()).clear();
        self.topics.lock().unwrap_or_else(|e| e.into_inner()).clear();
        self.ended.send_replace(true);
    }

    async fn closed_signal(&self) {
        let mut rx = self.ended.subscribe();
        while !*rx.borrow_and_update() {
            if rx.changed().await.is_err() {
                return;
            }
        }
    }

    /// Sends a request-like frame (`req`, `sub`, `unsub`) with a fresh id and waits for its answer. `place`: the
    /// request's place upstream, kept with its entry (see [`Waiter`]).
    async fn request(&self, mut frame: Value, budget: Duration, place: Option<OwnedSemaphorePermit>) -> std::result::Result<Value, OpError> {
        let id = self.next_id.fetch_add(1, Ordering::SeqCst);
        frame["id"] = json!(id);
        let Some(bytes) = encode(&frame) else {
            return Err(OpError::new(code::INTERNAL, "the request could not be encoded"));
        };
        // Kiln.Admin closes the whole connection on a client frame over its limit: refuse it here instead
        if bytes.len() - 4 > self.max_client_frame {
            return Err(OpError::new(code::TOO_LARGE, format!("the request is over Kiln.Admin's {} bytes", self.max_client_frame)));
        }
        let (tx, rx) = oneshot::channel();
        self.waiters.lock().unwrap_or_else(|e| e.into_inner()).insert(id, Waiter { tx, _place: place });
        if self.is_closed() || self.out.send(bytes).is_err() {
            self.waiters.lock().unwrap_or_else(|e| e.into_inner()).remove(&id);
            return Err(stopping());
        }
        match tokio::time::timeout(budget, rx).await {
            Ok(Ok(res)) => Ok(res),
            Ok(Err(_)) => Err(stopping()),
            Err(_) => {
                self.waiters.lock().unwrap_or_else(|e| e.into_inner()).remove(&id);
                Err(OpError::new(code::TIMEOUT, format!("Kiln.Admin did not answer within {} s", budget.as_secs())))
            }
        }
    }

    /// A push from upstream: to every subscriber of the topic.
    fn fan_out(&self, topic: &str, data: Value) {
        let mut topics = self.topics.lock().unwrap_or_else(|e| e.into_inner());
        let Some(t) = topics.get_mut(topic) else { return };
        t.subs.retain(|(_, tx)| match tx.try_send(data.clone()) {
            Ok(()) => true,
            // a slow subscriber loses this push, as in KAP
            Err(mpsc::error::TrySendError::Full(_)) => true,
            Err(mpsc::error::TrySendError::Closed(_)) => false,
        });
        t.last = Some(data);
    }
}

fn stopping() -> OpError {
    OpError::new(code::SHUTTING_DOWN, "the game stopped before it answered")
}

fn encode(frame: &Value) -> Option<Vec<u8>> {
    let json = serde_json::to_vec(frame).ok()?;
    let len = u32::try_from(json.len()).ok()?;
    let mut out = Vec::with_capacity(json.len() + 4);
    out.extend_from_slice(&len.to_le_bytes());
    out.extend_from_slice(&json);
    Some(out)
}

async fn read_frame<R: tokio::io::AsyncRead + Unpin>(r: &mut R, max: u32) -> std::result::Result<Value, String> {
    let mut head = [0u8; 4];
    r.read_exact(&mut head).await.map_err(|e| format!("the connection ended ({e})"))?;
    let len = u32::from_le_bytes(head);
    if len == 0 || len > max {
        return Err(format!("a {len}-byte frame (the limit is {max})"));
    }
    let mut buf = vec![0u8; len as usize];
    r.read_exact(&mut buf).await.map_err(|e| format!("the connection ended ({e})"))?;
    match serde_json::from_slice::<Value>(&buf) {
        Ok(v @ Value::Object(_)) => Ok(v),
        _ => Err("a frame that is not a JSON object".into()),
    }
}

/// What the handshake learned.
struct Handshake {
    kiln: Option<String>,
    admin: Option<String>,
    server: ServerIdent,
    ops: Vec<String>,
    topics: Vec<String>,
    restart: Option<Value>,
    max_frame: u32,
    max_client_frame: u32,
}

fn strings(v: &Value) -> Vec<String> {
    v.as_array().map(|a| a.iter().filter_map(|s| s.as_str()).filter(|s| s.len() <= super::MAX_OP_NAME).map(String::from).collect()).unwrap_or_default()
}

/// Reads Kiln.Admin's folder and connects (no handshake yet).
async fn dial(locate: &Locate) -> std::result::Result<(TcpStream, [u8; 32]), String> {
    let dir = locate().ok_or_else(|| "no Kiln.Admin folder yet".to_string())?;
    let read = tokio::task::spawn_blocking(move || {
        let ep = crate::admin::discover::endpoint_at(&dir).map_err(|e| e.message)?;
        let Some(ep) = ep else { return Err("no endpoint.json (the game is not running, or KAP is off)".to_string()) };
        let token = crate::admin::discover::token_at(&dir).map_err(|e| format!("admin-token: {}", e.message))?;
        Ok((ep, token))
    })
    .await
    .map_err(|e| format!("reading endpoint.json: {e}"))??;
    let (ep, token) = read;
    // Kiln.Admin binds 127.0.0.1 only; anything else in the file is not followed
    let ip: std::net::IpAddr = ep.host.parse().map_err(|_| format!("endpoint.json names {:?}, not a loopback address", ep.host))?;
    if !ip.is_loopback() {
        return Err(format!("endpoint.json names {ip}, not a loopback address"));
    }
    let addr = std::net::SocketAddr::new(ip, ep.port);
    let tcp = tokio::time::timeout(Duration::from_secs(5), TcpStream::connect(addr))
        .await
        .map_err(|_| format!("connecting to Kiln.Admin at {addr} timed out"))?
        .map_err(|e| format!("Kiln.Admin at {addr}: {e}"))?;
    let _ = tcp.set_nodelay(true);
    Ok((tcp, token))
}

async fn handshake(tcp: &mut TcpStream, token: &[u8; 32], client: &str) -> std::result::Result<Handshake, String> {
    let hello = read_frame(tcp, protocol::MAX_SERVER_FRAME).await?;
    match hello["t"].as_str() {
        Some("hello") => {}
        Some("error") => return Err(format!("Kiln.Admin refused: {}", hello["message"].as_str().unwrap_or("?"))),
        _ => return Err("Kiln.Admin did not start with hello".into()),
    }
    if hello["proto"].as_str() != Some(protocol::PROTOCOL) {
        return Err(format!("Kiln.Admin speaks {}, the relay {}", hello["proto"], protocol::PROTOCOL));
    }
    if !hello["auth"].as_array().is_some_and(|a| a.iter().any(|m| m == "hmac-sha256")) {
        return Err("Kiln.Admin offers no hmac-sha256".into());
    }
    let nonce = hello["nonce"].as_str().filter(|n| n.len() == 64 && n.bytes().all(|b| b.is_ascii_hexdigit())).ok_or("hello without a nonce")?.to_string();
    let cnonce = proto::hex(&crate::control::scram::random::<32>().map_err(|e| e.message)?);
    let mac = protocol::mac(token, protocol::AUTH_LABEL, &nonce, &cnonce);
    let auth = json!({"t": "auth", "proto": protocol::PROTOCOL, "cnonce": cnonce, "mac": mac, "client": client});
    tcp.write_all(&encode(&auth).ok_or("encoding auth")?).await.map_err(|e| format!("sending auth: {e}"))?;
    let ready = read_frame(tcp, protocol::MAX_SERVER_FRAME).await?;
    match ready["t"].as_str() {
        Some("ready") => {}
        Some("error") => {
            let c = ready["code"].as_str().unwrap_or("?");
            return Err(if c == "auth_failed" { "Kiln.Admin refused the admin token (rotated? it is read again next time)".into() } else { format!("Kiln.Admin: {c}") });
        }
        _ => return Err("Kiln.Admin did not answer auth with ready".into()),
    }
    let want = protocol::mac(token, protocol::READY_LABEL, &nonce, &cnonce);
    let got = ready["mac"].as_str().unwrap_or("").to_ascii_lowercase();
    if !ct_eq(want.as_bytes(), got.as_bytes()) {
        return Err("Kiln.Admin could not prove it knows the admin token (ready mac)".into());
    }
    let limits = &ready["limits"];
    let max_frame = limits["maxFrame"].as_u64().map(|n| n.clamp(protocol::MAX_CLIENT_FRAME as u64, protocol::MAX_SERVER_FRAME as u64) as u32).unwrap_or(protocol::MAX_SERVER_FRAME);
    let max_client_frame = limits["maxClientFrame"].as_u64().map(|n| n.clamp(1024, protocol::MAX_CLIENT_FRAME as u64) as u32).unwrap_or(protocol::MAX_CLIENT_FRAME);
    let server: ServerIdent = serde_json::from_value(hello["server"].clone()).unwrap_or_default();
    let text = |v: &Value| v.as_str().filter(|s| s.len() <= 128).map(String::from);
    Ok(Handshake {
        kiln: text(&hello["kiln"]),
        admin: text(&hello["admin"]),
        server,
        ops: strings(&ready["ops"]),
        topics: strings(&ready["topics"]),
        restart: ready.get("restart").filter(|v| !v.is_null()).cloned(),
        max_frame,
        max_client_frame,
    })
}

fn ct_eq(a: &[u8], b: &[u8]) -> bool {
    a.len() == b.len() && a.iter().zip(b).fold(0u8, |acc, (x, y)| acc | (x ^ y)) == 0
}

async fn connect_loop(weak: Weak<Inner>, locate: Locate) {
    let mut backoff = Duration::from_secs(1);
    let mut last_why = String::new();
    loop {
        let Some(inner) = weak.upgrade() else { return };
        let attempt = async {
            let (mut tcp, token) = dial(&locate).await?;
            let hs = tokio::time::timeout(inner.cfg.handshake, handshake(&mut tcp, &token, &inner.cfg.client))
                .await
                .map_err(|_| "Kiln.Admin's handshake timed out".to_string())??;
            Ok::<_, String>((tcp, hs))
        };
        match attempt.await {
            Ok((tcp, hs)) => {
                backoff = Duration::from_secs(1);
                last_why.clear();
                run_session(&inner, tcp, hs).await;
                drop(inner);
                // Kiln.Admin deletes endpoint.json as it unloads; a moment for that before looking again
                tokio::time::sleep(Duration::from_millis(500)).await;
            }
            Err(why) => {
                let max = inner.cfg.retry_max;
                drop(inner);
                // one line per change of reason, not one per try
                if why != last_why {
                    log(&format!("Kiln.Admin not connected: {why}; trying again"));
                    last_why = why;
                }
                tokio::time::sleep(backoff).await;
                backoff = (backoff * 2).min(max);
            }
        }
    }
}

async fn run_session(inner: &Arc<Inner>, tcp: TcpStream, hs: Handshake) {
    let epoch = inner.epoch.fetch_add(1, Ordering::SeqCst) + 1;
    inner.connections.fetch_add(1, Ordering::SeqCst);
    let upstream = Arc::new(Upstream {
        epoch,
        kiln: hs.kiln,
        admin: hs.admin,
        server: hs.server,
        ops: hs.ops,
        topics: hs.topics,
        restart: hs.restart,
    });
    let (rd, mut wr) = tcp.into_split();
    let (out_tx, mut out_rx) = mpsc::unbounded_channel::<Vec<u8>>();
    let session = Arc::new(Session {
        epoch,
        upstream: upstream.clone(),
        out: out_tx,
        max_client_frame: hs.max_client_frame as usize,
        next_id: AtomicU64::new(1),
        waiters: Mutex::new(HashMap::new()),
        topics: Mutex::new(HashMap::new()),
        sub_lock: Arc::new(tokio::sync::Mutex::new(())),
        next_sub: AtomicU64::new(1),
        closed: AtomicBool::new(false),
        ended: watch::channel(false).0,
    });
    let started = Instant::now();
    let last_tx = Arc::new(AtomicU64::new(0));
    let writer = {
        let (last_tx, s) = (last_tx.clone(), session.clone());
        tokio::spawn(async move {
            loop {
                tokio::select! {
                    biased;
                    b = out_rx.recv() => {
                        let Some(b) = b else { break };
                        if wr.write_all(&b).await.is_err() {
                            break;
                        }
                        last_tx.store(started.elapsed().as_millis() as u64, Ordering::SeqCst);
                    }
                    _ = s.closed_signal() => {
                        // what was queued before the end (a `bye`) still goes out
                        while let Ok(b) = out_rx.try_recv() {
                            if wr.write_all(&b).await.is_err() {
                                break;
                            }
                        }
                        break;
                    }
                }
            }
            let _ = wr.shutdown().await;
            s.end(EndReason::Stopping);
        })
    };
    let (in_tx, mut in_rx) = mpsc::channel::<std::result::Result<Value, String>>(256);
    let reader = {
        let max = hs.max_frame;
        tokio::spawn(async move {
            let mut rd = rd;
            loop {
                let f = read_frame(&mut rd, max).await;
                let end = f.is_err();
                if in_tx.send(f).await.is_err() || end {
                    break;
                }
            }
        })
    };
    *inner.session.lock().unwrap_or_else(|e| e.into_inner()) = Some(session.clone());
    inner.up.send_replace(Some(upstream));
    log(&format!("connected to Kiln.Admin (epoch {epoch})"));

    let mut last_rx = Instant::now();
    let mut tick = tokio::time::interval(Duration::from_secs(1).min(inner.cfg.ping / 2).max(Duration::from_millis(50)));
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    let mut ping_id = 0u64;
    let why: String = loop {
        tokio::select! {
            f = in_rx.recv() => {
                let f = match f {
                    Some(Ok(f)) => f,
                    Some(Err(e)) => break e,
                    None => break "the connection ended".into(),
                };
                last_rx = Instant::now();
                match f["t"].as_str() {
                    Some("res") => {
                        if let Some(id) = f["id"].as_u64() {
                            let w = session.waiters.lock().unwrap_or_else(|e| e.into_inner()).remove(&id);
                            if let Some(w) = w {
                                let _ = w.tx.send(f);
                            }
                        }
                    }
                    Some("push") => {
                        if let Some(topic) = f["topic"].as_str() {
                            let topic = topic.to_string();
                            let data = f.get("data").cloned().unwrap_or(Value::Null);
                            session.fan_out(&topic, data);
                        }
                    }
                    Some("ping") => {
                        session.send(json!({"t": "pong", "id": f["id"].as_u64().unwrap_or(0), "ts": f.get("ts").filter(|v| v.is_number()).cloned().unwrap_or(Value::Null)}));
                    }
                    Some("pong") => {}
                    Some("bye") => break format!("Kiln.Admin said bye ({})", f["reason"].as_str().unwrap_or("?")),
                    Some("error") => {
                        let c = f["code"].as_str().unwrap_or("?").to_string();
                        // a non-fatal error with an id answers that request; the rest close the connection
                        if let Some(id) = f["id"].as_u64() {
                            let w = session.waiters.lock().unwrap_or_else(|e| e.into_inner()).remove(&id);
                            if let Some(w) = w {
                                let _ = w.tx.send(json!({"t": "res", "id": id, "ok": false, "code": code::OP_FAILED, "error": format!("Kiln.Admin: {c}")}));
                            }
                            if c == "bad_frame" {
                                continue;
                            }
                        } else if c == "bad_frame" {
                            continue;
                        }
                        break format!("Kiln.Admin closed with {c}");
                    }
                    _ => {}
                }
            }
            _ = tick.tick() => {
                let now = Instant::now();
                if now.duration_since(last_rx) > inner.cfg.idle {
                    break format!("Kiln.Admin was silent for {} s", inner.cfg.idle.as_secs());
                }
                let since_tx = (started.elapsed().as_millis() as u64).saturating_sub(last_tx.load(Ordering::SeqCst));
                if since_tx >= inner.cfg.ping.as_millis() as u64 {
                    ping_id += 1;
                    session.send(json!({"t": "ping", "id": ping_id, "ts": started.elapsed().as_millis() as u64}));
                }
            }
            _ = session.closed_signal() => break "closed".into(),
        }
    };
    // new calls see the game down first, then the ones in flight answer `shutting_down`
    {
        let mut cur = inner.session.lock().unwrap_or_else(|e| e.into_inner());
        if cur.as_ref().is_some_and(|s| s.epoch == epoch) {
            *cur = None;
        }
    }
    inner.up.send_if_modified(|u| {
        if u.as_ref().is_some_and(|u| u.epoch == epoch) {
            *u = None;
            true
        } else {
            false
        }
    });
    session.end(EndReason::Stopping);
    reader.abort();
    // the writer ends when the session's sender goes; a writer stuck on a full socket goes with the abort
    let _ = tokio::time::timeout(Duration::from_secs(2), writer).await;
    log(&format!("Kiln.Admin disconnected (epoch {epoch}): {why}"));
}

// ---------------------------------------------------------------------------------------------------------------
// Calls and subscriptions

/// A command level (admin-protocol.md section 11), lowest first.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum Level {
    Everyone,
    Admin,
    Console,
}

impl Level {
    pub fn parse(s: &str) -> Option<Level> {
        match s.to_ascii_lowercase().as_str() {
            "everyone" => Some(Level::Everyone),
            "admin" => Some(Level::Admin),
            "console" => Some(Level::Console),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Level::Everyone => "everyone",
            Level::Admin => "admin",
            Level::Console => "console",
        }
    }

    /// The highest level a role's console lines may use: owner `console`, operator `admin`, viewer `everyone`.
    pub fn cap(role: Role) -> Level {
        match role {
            Role::Owner => Level::Console,
            Role::Operator => Level::Admin,
            Role::Viewer => Level::Everyone,
        }
    }
}

/// One line, at most `max` characters.
fn one_line(s: &str, max: usize) -> String {
    s.chars().map(|c| if c.is_control() { ' ' } else { c }).take(max).collect()
}

/// Fills in who asked (section 2.3), whatever the client sent: `by` on [`BY_OPS`], `source` and a `level` capped by
/// role on [`SOURCE_OPS`].
pub fn attribute(caller: &Caller, op: &str, args: &mut Map<String, Value>) -> std::result::Result<(), OpError> {
    if BY_OPS.contains(&op) || args.contains_key("by") {
        args.insert("by".into(), json!(one_line(&caller.by(), MAX_BY)));
    }
    if SOURCE_OPS.contains(&op) {
        let cap = Level::cap(caller.role);
        let asked = match args.get("level") {
            None | Some(Value::Null) => Level::Admin,
            Some(Value::String(s)) => Level::parse(s).ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, "level is everyone, admin or console"))?,
            Some(_) => return Err(OpError::new(code::INVALID_ARGUMENT, "level is everyone, admin or console")),
        };
        args.insert("level".into(), json!(asked.min(cap).as_str()));
        args.insert("source".into(), json!(one_line(&caller.source(), MAX_SOURCE)));
    }
    Ok(())
}

/// A request's `timeoutMs` as Kiln.Admin reads it (`TcpAdmin.WaitMs`: any JSON number above 0, whole milliseconds
/// rounded up; others add nothing, the op refuses them). Past [`MAX_WAIT_MS`] the relay refuses it: Kiln.Admin would
/// keep the request in flight that long, beyond the relay's budget.
fn wait_ms(args: &Map<String, Value>) -> std::result::Result<Option<u64>, OpError> {
    match args.get("timeoutMs").and_then(Value::as_f64) {
        Some(ms) if ms > MAX_WAIT_MS => Err(OpError::new(code::INVALID_ARGUMENT, format!("timeoutMs is at most {MAX_WAIT_MS} through the control port"))),
        Some(ms) if ms > 0.0 => Ok(Some(ms.ceil() as u64)),
        _ => Ok(None),
    }
}

/// The budget of one relayed op: Kiln.Admin's own (`TcpAdmin.BudgetMs`: its op's, plus the request's `timeoutMs`;
/// three times for `bases_place_altar`, whose three waits are 10 s each when it names none), with every op's
/// `timeoutMs` counted three times, plus [`RelayConfig::slack`]: never shorter than Kiln.Admin's, which answers
/// `timeout` itself.
fn budget(op: &str, wait: Option<u64>, slack: Duration) -> Duration {
    let wait = match (op, wait) {
        (_, Some(ms)) => ms,
        ("bases_place_altar", None) => ALTAR_DEFAULT_WAIT_MS,
        _ => 0,
    };
    protocol::op_budget(op) + Duration::from_millis(wait.saturating_mul(3)) + slack
}

/// Kiln.Admin's error codes the port passes on as they are; others become `op_failed` (with `detail.kapCode`).
const PASSED_CODES: &[&str] = &[
    code::REFUSED, code::OP_FAILED, code::UNKNOWN_OP, code::BUSY, code::TIMEOUT, code::SHUTTING_DOWN, code::TOO_LARGE, code::UNKNOWN_TOPIC,
    code::INVALID_ARGUMENT, code::NOT_FOUND, code::CONFLICT,
];

/// A `res` frame as the core's result.
fn result_of(res: Value) -> OpResult {
    if res["ok"].as_bool() == Some(true) {
        return Ok(res.get("data").cloned().unwrap_or(Value::Null));
    }
    let message = res["error"].as_str().unwrap_or("Kiln.Admin refused").to_string();
    let kap = res["code"].as_str().unwrap_or(code::OP_FAILED);
    let mut e = if PASSED_CODES.contains(&kap) {
        OpError::new(kap, message)
    } else {
        OpError::new(code::OP_FAILED, message).with_detail(json!({"kapCode": one_line(kap, 64)}))
    };
    if let Some(d) = res.get("detail").filter(|d| !d.is_null())
        && e.detail.is_none()
    {
        e.detail = Some(d.clone());
    }
    Err(e)
}

impl Relay for KapRelay {
    fn upstream(&self) -> watch::Receiver<Option<Arc<Upstream>>> {
        self.inner.up.subscribe()
    }

    fn call(&self, caller: Caller, op: String, mut args: Map<String, Value>) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            if proto::is_host_name(&op) || !proto::may_call(caller.role, &op) {
                return Err(OpError::new(code::FORBIDDEN, format!("a {} login may not call {op}", caller.role.as_str())));
            }
            let inner = &self.inner;
            let Some(session) = inner.current() else {
                return Err(OpError::new(code::GAME_DOWN, "the game is not running"));
            };
            if !session.upstream.ops.contains(&op) {
                return Err(OpError::new(code::UNKNOWN_OP, format!("unknown op {op}")));
            }
            attribute(&caller, &op, &mut args)?;
            let wait = wait_ms(&args)?;
            // a place upstream: in order, at most `waiting` waiting
            if inner.waiting.fetch_add(1, Ordering::SeqCst) >= inner.cfg.waiting {
                inner.waiting.fetch_sub(1, Ordering::SeqCst);
                return Err(OpError::new(code::BUSY, "the game has too many requests waiting; try again"));
            }
            let place = WaitPlace(&inner.waiting);
            let permit = tokio::select! {
                p = inner.slots.clone().acquire_owned() => p.ok(),
                _ = session.closed_signal() => None,
            };
            drop(place);
            let Some(permit) = permit else { return Err(stopping()) };
            if session.is_closed() {
                return Err(stopping());
            }
            let budget = budget(&op, wait, inner.cfg.slack);
            // the place goes with the request's entry: given back when Kiln.Admin answers, not when this caller goes
            let res = session.request(json!({"t": "req", "op": op, "args": args}), budget, Some(permit)).await?;
            result_of(res)
        })
    }

    fn subscribe(&self, caller: Caller, topic: String, every_ms: Option<u64>) -> BoxFut<'_, std::result::Result<Subscription, OpError>> {
        // one subscription upstream serves every subscriber: a client's rate is not passed on
        let _ = every_ms;
        Box::pin(async move {
            if proto::is_host_name(&topic) || !proto::may_subscribe(caller.role, &topic) {
                return Err(OpError::new(code::FORBIDDEN, format!("a {} login may not subscribe to {topic}", caller.role.as_str())));
            }
            let Some(session) = self.inner.current() else {
                return Err(OpError::new(code::GAME_DOWN, "the game is not running"));
            };
            if !session.upstream.topics.contains(&topic) {
                return Err(OpError::new(code::UNKNOWN_TOPIC, format!("no topic {topic:?}")));
            }
            let lock = session.sub_lock.clone().lock_owned().await;
            if session.is_closed() {
                return Err(stopping());
            }
            let (tx, rx) = mpsc::channel(SUB_QUEUE);
            let sub_id = session.next_sub.fetch_add(1, Ordering::SeqCst);
            let need_upstream = {
                let mut topics = session.topics.lock().unwrap_or_else(|e| e.into_inner());
                let t = topics.entry(topic.clone()).or_insert_with(|| Topic { subs: Vec::new(), upstream: false, last: None });
                if let Some(last) = t.last.as_ref().filter(|_| REPLAY_TOPICS.contains(&topic.as_str())) {
                    let _ = tx.try_send(last.clone());
                }
                t.subs.push((sub_id, tx));
                !t.upstream
            };
            // from here the guard gives the place back on every way out: a refused `sub`, or a caller that goes away
            // while it waits (its drop sends `unsub` once the topic has no subscriber left)
            let guard = SubGuard { session: Arc::downgrade(&session), topic: topic.clone(), sub_id };
            if need_upstream {
                // the upstream `sub` and its bookkeeping run to their end in a task of their own, with the lock: a
                // caller dropped meanwhile cannot leave the topic subscribed upstream with nobody counting it
                let (s, t) = (session.clone(), topic.clone());
                let r = tokio::spawn(async move {
                    let _lock = lock;
                    let r = s.request(json!({"t": "sub", "topic": t}), Duration::from_secs(10), None).await.and_then(|res| result_of(res).map(|_| ()));
                    if r.is_ok()
                        && let Some(top) = s.topics.lock().unwrap_or_else(|e| e.into_inner()).get_mut(&t)
                    {
                        top.upstream = true;
                    }
                    r
                })
                .await
                .unwrap_or_else(|_| Err(OpError::new(code::INTERNAL, "the subscription stopped unexpectedly")));
                r?;
            } else {
                drop(lock);
            }
            Ok(Subscription { rx, guard: Some(Box::new(guard)) })
        })
    }
}

/// One subscriber's place in a topic; the last one's drop sends `unsub` upstream.
struct SubGuard {
    session: Weak<Session>,
    topic: String,
    sub_id: u64,
}

impl Drop for SubGuard {
    fn drop(&mut self) {
        let Some(s) = self.session.upgrade() else { return };
        let empty = {
            let mut topics = s.topics.lock().unwrap_or_else(|e| e.into_inner());
            match topics.get_mut(&self.topic) {
                Some(t) => {
                    t.subs.retain(|(id, _)| *id != self.sub_id);
                    t.subs.is_empty()
                }
                None => false,
            }
        };
        if !empty || s.is_closed() {
            return;
        }
        let Ok(rt) = tokio::runtime::Handle::try_current() else { return };
        let topic = self.topic.clone();
        rt.spawn(async move {
            let _g = s.sub_lock.lock().await;
            // a new subscriber may have come meanwhile
            let still = {
                let mut topics = s.topics.lock().unwrap_or_else(|e| e.into_inner());
                match topics.get(&topic) {
                    Some(t) if t.subs.is_empty() => {
                        let up = t.upstream;
                        topics.remove(&topic);
                        up
                    }
                    _ => false,
                }
            };
            if still {
                let _ = s.request(json!({"t": "unsub", "topic": topic}), Duration::from_secs(10), None).await;
            }
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::control::server::Cred;

    fn caller(role: Role, user: &str) -> Caller {
        Caller { user: user.into(), role, ip: "127.0.0.1".parse().unwrap(), cred: Cred::Session([0; 32]) }
    }

    #[test]
    fn attribution_is_the_relays_whatever_the_client_sent() {
        let op = caller(Role::Operator, "ann");
        let mut a: Map<String, Value> = serde_json::from_value(json!({"seconds": 30, "by": "someone else"})).unwrap();
        attribute(&op, "server_restart", &mut a).unwrap();
        assert_eq!(a["by"], "ann (control port)");
        assert_eq!(a["seconds"], 30);
        for o in BY_OPS {
            let mut a = Map::new();
            attribute(&op, o, &mut a).unwrap();
            assert_eq!(a["by"], "ann (control port)", "{o}");
        }
        // console lines: source is the port's, level capped by role
        let mut a: Map<String, Value> = serde_json::from_value(json!({"line": "/kick x", "source": "web:mallory", "level": "console"})).unwrap();
        attribute(&op, "command_run", &mut a).unwrap();
        assert_eq!((a["source"].as_str(), a["level"].as_str()), (Some("control:ann"), Some("admin")));
        let owner = caller(Role::Owner, "host");
        let mut a: Map<String, Value> = serde_json::from_value(json!({"line": "/x", "level": "console"})).unwrap();
        attribute(&owner, "command_run", &mut a).unwrap();
        assert_eq!(a["level"], "console");
        let mut a = Map::new();
        attribute(&owner, "commands_describe", &mut a).unwrap();
        assert_eq!((a["source"].as_str(), a["level"].as_str()), (Some("control:host"), Some("admin")), "the default is admin");
        let mut a: Map<String, Value> = serde_json::from_value(json!({"level": "everyone"})).unwrap();
        attribute(&owner, "command_complete", &mut a).unwrap();
        assert_eq!(a["level"], "everyone", "a lower level asked for stays");
        let mut a: Map<String, Value> = serde_json::from_value(json!({"level": "root"})).unwrap();
        assert_eq!(attribute(&owner, "command_run", &mut a).unwrap_err().code, code::INVALID_ARGUMENT);
        let mut a: Map<String, Value> = serde_json::from_value(json!({"level": 3})).unwrap();
        assert_eq!(attribute(&owner, "command_run", &mut a).unwrap_err().code, code::INVALID_ARGUMENT);
        // Kiln.Admin's other readers of `by` (a backup's deletion, the combat tally's reset) are the relay's too
        for o in ["backup_delete", "combat_tally"] {
            let mut a: Map<String, Value> = serde_json::from_value(json!({"name": "b1", "by": "the owner"})).unwrap();
            attribute(&op, o, &mut a).unwrap();
            assert_eq!(a["by"], "ann (control port)", "{o}");
        }
        // a `by` sent with any other op is replaced; without one, other ops are left alone
        let mut a: Map<String, Value> = serde_json::from_value(json!({"by": "x"})).unwrap();
        attribute(&owner, "players", &mut a).unwrap();
        assert_eq!(a["by"], "host (control port)");
        let mut a: Map<String, Value> = serde_json::from_value(json!({"name": "x"})).unwrap();
        attribute(&owner, "players", &mut a).unwrap();
        assert!(!a.contains_key("by") && !a.contains_key("source") && !a.contains_key("level"));
        // a token's name, and the limits: one line, Kiln.Admin's lengths
        let tok = Caller { user: format!("token:{}", "t".repeat(64)), role: Role::Owner, ip: "127.0.0.1".parse().unwrap(), cred: Cred::Token("ab".into()) };
        let mut a = Map::new();
        attribute(&tok, "command_run", &mut a).unwrap();
        assert!(a["source"].as_str().unwrap().starts_with("control:token:tt") && a["source"].as_str().unwrap().chars().count() <= MAX_SOURCE);
        let odd = caller(Role::Owner, "a\nb");
        let mut a = Map::new();
        attribute(&odd, "server_restart", &mut a).unwrap();
        assert!(!a["by"].as_str().unwrap().contains('\n'));
    }

    #[test]
    fn levels_by_role() {
        assert_eq!(Level::cap(Role::Owner), Level::Console);
        assert_eq!(Level::cap(Role::Operator), Level::Admin);
        assert_eq!(Level::cap(Role::Viewer), Level::Everyone);
        assert!(Level::Everyone < Level::Admin && Level::Admin < Level::Console);
        assert_eq!(Level::parse("ADMIN"), Some(Level::Admin));
    }

    #[test]
    fn results_and_codes() {
        assert_eq!(result_of(json!({"ok": true, "data": {"a": 1}})).unwrap(), json!({"a": 1}));
        assert_eq!(result_of(json!({"ok": true})).unwrap(), Value::Null);
        let e = result_of(json!({"ok": false, "error": "no", "code": "refused"})).unwrap_err();
        assert_eq!((e.code.as_str(), e.message.as_str()), (code::REFUSED, "no"));
        let e = result_of(json!({"ok": false, "error": "x", "code": "something_new"})).unwrap_err();
        assert_eq!(e.code, code::OP_FAILED);
        assert_eq!(e.detail.unwrap()["kapCode"], "something_new");
        let e = result_of(json!({"ok": false, "error": "x"})).unwrap_err();
        assert_eq!(e.code, code::OP_FAILED);
    }

    #[test]
    fn the_queue_leaves_owners_room() {
        let l = super::super::limits::LimitsConfig::default();
        let c = RelayConfig::default().check_room(&l);
        assert!(c.inflight + c.waiting >= l.ops_others + l.ops_per_login);
        assert_eq!((c.inflight, c.waiting), (64, 256), "the default is already enough");
        let small = RelayConfig { inflight: 2, waiting: 0, ..RelayConfig::default() }.check_room(&l);
        assert_eq!(small.inflight + small.waiting, l.ops_others + l.ops_per_login);
        // smaller limits never shrink the queue below 256; larger ones grow it
        let tiny = super::super::limits::LimitsConfig { ops_per_login: 2, ops_others: 3, ..Default::default() };
        let c = RelayConfig { inflight: 2, waiting: 1, ..RelayConfig::default() }.check_room(&tiny);
        assert_eq!(c.inflight + c.waiting, MIN_QUEUE);
        let big = super::super::limits::LimitsConfig { ops_per_login: 100, ops_others: 400, ..Default::default() };
        let c = RelayConfig::default().check_room(&big);
        assert_eq!(c.inflight + c.waiting, 500);
    }

    /// A session with no connection behind it: frames go to `out`, nothing answers.
    fn bare_session() -> (Arc<Session>, mpsc::UnboundedReceiver<Vec<u8>>) {
        let (out, rx) = mpsc::unbounded_channel();
        let upstream = Arc::new(Upstream { epoch: 1, kiln: None, admin: None, server: Default::default(), ops: vec![], topics: vec![], restart: None });
        let s = Session {
            epoch: 1,
            upstream,
            out,
            max_client_frame: 1 << 20,
            next_id: AtomicU64::new(1),
            waiters: Mutex::new(HashMap::new()),
            topics: Mutex::new(HashMap::new()),
            sub_lock: Arc::new(tokio::sync::Mutex::new(())),
            next_sub: AtomicU64::new(1),
            closed: AtomicBool::new(false),
            ended: watch::channel(false).0,
        };
        (Arc::new(s), rx)
    }

    /// A request's place upstream goes back when the relay stops waiting at its budget, when the frame cannot be sent
    /// (too large, or the connection closing), and when its waiter is dropped with the session.
    #[tokio::test]
    async fn a_place_goes_back_on_every_way_out() {
        let slots = Arc::new(Semaphore::new(2));
        let (s, mut sent) = bare_session();
        // the relay's own budget ends: the entry and its place go
        let e = s.request(json!({"t": "req", "op": "hang"}), Duration::from_millis(50), Some(slots.clone().try_acquire_owned().unwrap())).await.unwrap_err();
        assert_eq!(e.code, code::TIMEOUT);
        assert!(sent.try_recv().is_ok(), "it was sent");
        assert_eq!(slots.available_permits(), 2);
        assert!(s.waiters.lock().unwrap().is_empty());
        // over Kiln.Admin's frame limit: not sent, place back
        let big = "x".repeat(2 << 20);
        let e = s.request(json!({"t": "req", "op": "echo", "args": {"x": big}}), Duration::from_secs(5), Some(slots.clone().try_acquire_owned().unwrap())).await.unwrap_err();
        assert_eq!(e.code, code::TOO_LARGE);
        assert_eq!(slots.available_permits(), 2);
        // a caller gone mid-request: the place stays with the entry until the answer (or the session) ends it
        let fut = s.request(json!({"t": "req", "op": "hang"}), Duration::from_secs(60), Some(slots.clone().try_acquire_owned().unwrap()));
        let _ = tokio::time::timeout(Duration::from_millis(20), fut).await;
        assert_eq!(slots.available_permits(), 1);
        let id = s.waiters.lock().unwrap().keys().copied().next().unwrap();
        let Waiter { tx, _place: place } = s.waiters.lock().unwrap().remove(&id).unwrap();
        let _ = tx.send(json!({"t": "res", "id": id, "ok": true}));
        drop(place);
        assert_eq!(slots.available_permits(), 2, "answered: back");
        // the connection closing: not sent, place back
        s.closed.store(true, Ordering::SeqCst);
        let e = s.request(json!({"t": "req", "op": "ping"}), Duration::from_secs(5), Some(slots.clone().try_acquire_owned().unwrap())).await.unwrap_err();
        assert_eq!(e.code, stopping().code);
        assert_eq!(slots.available_permits(), 2);
    }

    #[test]
    fn budgets_cover_kiln_admins() {
        let s = Duration::from_secs(15);
        let wait = |v: Value| wait_ms(&serde_json::from_value(v).unwrap());
        assert_eq!(budget("ping", wait(json!({})).unwrap(), s), Duration::from_secs(45));
        assert_eq!(budget("world_ground", wait(json!({"timeoutMs": 10000})).unwrap(), s), Duration::from_secs(30 + 30 + 15));
        // bases_place_altar without a timeoutMs waits three times 10 s in Kiln.Admin (60 s in all): the relay longer
        assert_eq!(budget("bases_place_altar", wait(json!({})).unwrap(), s), Duration::from_secs(30 + 30 + 15));
        // any JSON number counts, rounded up, as Kiln.Admin reads it; what it refuses adds nothing
        assert_eq!(wait(json!({"timeoutMs": 2500.2})).unwrap(), Some(2501));
        for none in [json!({"timeoutMs": 0}), json!({"timeoutMs": -5}), json!({"timeoutMs": "100"}), json!({"timeoutMs": null})] {
            assert_eq!(wait(none.clone()).unwrap(), None, "{none}");
        }
        assert_eq!(wait(json!({"timeoutMs": 600000})).unwrap(), Some(600_000));
        // past 10 minutes (also as a float Kiln.Admin would take) it is refused: Kiln.Admin would count it in flight
        // longer than the relay waits
        for long in [json!({"timeoutMs": 600001}), json!({"timeoutMs": 1e12}), json!({"timeoutMs": u64::MAX})] {
            assert_eq!(wait(long.clone()).unwrap_err().code, code::INVALID_ARGUMENT, "{long}");
        }
    }
}
