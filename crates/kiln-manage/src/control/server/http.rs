//! HTTP/1.1 inside TLS 1.3 (control-port.md section 2.1). One connection: a named proxy's PROXY header and the TLS
//! handshake within 10 s of the connection (one deadline for both), the connection limits in between, the first
//! request within 10 s more (hyper's header timeout also closes a connection idle that long between requests), a JSON
//! body within 60 s, sign-in within 60 s or the connection closes (sooner when a newcomer takes its place,
//! [`super::limits::Conns::admit`]; a connection whose login, token or session ended counts as not signed in again),
//! writes that make no progress for 60 s end it (a client that stops reading), the channel binding (`tls-exporter`,
//! computed once per connection), then the routes. Errors are `{ok: false, code, error}` with the code's HTTP status;
//! 429 carries `Retry-After`.

use super::limits::{ConnGuard, SignInRefused};
use super::session::{Pending, PendingFull};
use super::{Caller, Core, Cred, OpError, files, ws};
use super::limits::lock;
use crate::control::auth_store;
use crate::control::proto::{self, ErrorBody, Health, Kdf, LoginChallenge, LoginFinish, LoginOk, LoginStart, code, path};
use crate::control::scram;
use hyper::body::Bytes;
use http_body_util::{BodyExt, Full, Limited};
use hyper::body::Incoming;
use hyper::header::{HeaderMap, HeaderValue};
use hyper::{Method, Request, Response, StatusCode};
use serde_json::{Map, Value, json};
use std::convert::Infallible;
use std::future::Future;
use std::net::{IpAddr, SocketAddr};
use std::pin::Pin;
use std::sync::Arc;
use std::task::{Context, Poll};
use std::time::{Duration, Instant};
use tokio::io::{AsyncRead, AsyncWrite, ReadBuf};

pub type Body = http_body_util::combinators::BoxBody<Bytes, std::io::Error>;

/// One TLS connection's facts.
pub struct ConnInfo {
    pub peer: SocketAddr,
    /// `TLS-Exporter("EXPORTER-Channel-Binding", "", 32)` of this connection.
    pub cb: [u8; 32],
    pub guard: ConnGuard,
    /// The credential that signed the connection in (while it is signed in).
    signer: std::sync::Mutex<Option<Cred>>,
}

impl ConnInfo {
    pub fn new(peer: SocketAddr, cb: [u8; 32], guard: ConnGuard) -> ConnInfo {
        ConnInfo { peer, cb, guard, signer: std::sync::Mutex::new(None) }
    }

    /// Signs the connection in for `principal` with `cred` (its first signed request, or a login's finish); a
    /// connection signed in already stays as it is.
    fn sign_in(&self, principal: &str, owner: bool, cred: &Cred) -> std::result::Result<(), SignInRefused> {
        let mut signer = lock(&self.signer);
        let was = self.guard.is_signed_in();
        self.guard.signed_in(principal, owner)?;
        if !was {
            *signer = Some(cred.clone());
        }
        Ok(())
    }

    /// A connection whose credential ended since it signed in (a logout, a removed login or token, a session's end)
    /// counts as not signed in again ([`ConnGuard::signed_out`]): requests that fail cannot keep a removed token's
    /// places. `false`: no unsigned place is left for it (it closes).
    fn recheck(&self, core: &Core) -> bool {
        let mut signer = lock(&self.signer);
        match signer.as_ref() {
            Some(cred) if !core.cred_alive(cred) => {
                *signer = None;
                self.guard.signed_out()
            }
            _ => true,
        }
    }
}

/// A refusal over HTTP.
#[derive(Debug)]
pub struct HttpError {
    pub status: u16,
    pub body: ErrorBody,
    pub retry_after: Option<u64>,
    /// The request's body was not read (an upload refused early): `Connection: close`, so the client does not send its
    /// next request on a connection the server is about to close.
    pub close: bool,
}

impl HttpError {
    pub fn new(code: &str, message: impl Into<String>) -> HttpError {
        HttpError { status: proto::http_status(code), body: ErrorBody { ok: false, code: code.into(), error: message.into(), detail: None }, retry_after: None, close: false }
    }

    pub fn status(mut self, status: u16) -> HttpError {
        self.status = status;
        self
    }

    pub fn closing(mut self) -> HttpError {
        self.close = true;
        self
    }

    pub fn retry_after(mut self, wait: Duration) -> HttpError {
        let s = wait.as_secs() + u64::from(wait.subsec_nanos() > 0);
        let s = s.max(1);
        self.retry_after = Some(s);
        self.body.detail = Some(json!({"retryAfter": s}));
        self
    }

    pub fn into_response(self) -> Response<Body> {
        let mut r = json_response(self.status, &serde_json::to_value(&self.body).unwrap_or_default());
        if let Some(s) = self.retry_after {
            r.headers_mut().insert(hyper::header::RETRY_AFTER, HeaderValue::from(s));
        }
        if self.close {
            r.headers_mut().insert(hyper::header::CONNECTION, HeaderValue::from_static("close"));
        }
        r
    }
}

impl From<OpError> for HttpError {
    fn from(e: OpError) -> HttpError {
        let mut h = HttpError::new(&e.code, e.message);
        h.body.detail = e.detail;
        h
    }
}

pub fn full(bytes: impl Into<Bytes>) -> Body {
    Full::new(bytes.into()).map_err(|never| match never {}).boxed()
}

pub fn json_response(status: u16, v: &Value) -> Response<Body> {
    let mut r = Response::new(full(serde_json::to_vec(v).unwrap_or_default()));
    *r.status_mut() = StatusCode::from_u16(status).unwrap_or(StatusCode::INTERNAL_SERVER_ERROR);
    let h = r.headers_mut();
    h.insert(hyper::header::CONTENT_TYPE, HeaderValue::from_static("application/json"));
    h.insert(hyper::header::CACHE_CONTROL, HeaderValue::from_static("no-store"));
    r
}

/// An IPv4-mapped IPv6 address as IPv4 (a dual-stack listener's IPv4 clients, a PROXY header's `TCP6` form of one):
/// the limits count them so already; the audit log then shows them the same way.
fn canonical(peer: SocketAddr) -> SocketAddr {
    match peer.ip() {
        IpAddr::V6(v6) => v6.to_ipv4_mapped().map_or(peer, |v4| SocketAddr::new(IpAddr::V4(v4), peer.port())),
        IpAddr::V4(_) => peer,
    }
}

/// A stream whose writes fail when they make no progress for `limit`: a client that stops reading (an answer, a
/// download, a WebSocket) cannot hold its connection, and its place, for good. Reads are untouched (their deadlines
/// are hyper's header timeout, the body deadline and the WebSocket's idle check).
pub(crate) struct WriteDeadline<T> {
    inner: T,
    limit: Duration,
    stalled: Option<Pin<Box<tokio::time::Sleep>>>,
}

impl<T> WriteDeadline<T> {
    pub(crate) fn new(inner: T, limit: Duration) -> WriteDeadline<T> {
        WriteDeadline { inner, limit, stalled: None }
    }

    fn check<R>(&mut self, cx: &mut Context<'_>, r: Poll<std::io::Result<R>>) -> Poll<std::io::Result<R>> {
        if r.is_ready() {
            self.stalled = None;
            return r;
        }
        let limit = self.limit;
        let sleep = self.stalled.get_or_insert_with(|| Box::pin(tokio::time::sleep(limit)));
        if sleep.as_mut().poll(cx).is_ready() {
            return Poll::Ready(Err(std::io::Error::new(std::io::ErrorKind::TimedOut, "the client stopped reading")));
        }
        Poll::Pending
    }
}

impl<T: AsyncRead + Unpin> AsyncRead for WriteDeadline<T> {
    fn poll_read(self: Pin<&mut Self>, cx: &mut Context<'_>, buf: &mut ReadBuf<'_>) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.get_mut().inner).poll_read(cx, buf)
    }
}

impl<T: AsyncWrite + Unpin> AsyncWrite for WriteDeadline<T> {
    fn poll_write(self: Pin<&mut Self>, cx: &mut Context<'_>, buf: &[u8]) -> Poll<std::io::Result<usize>> {
        let this = self.get_mut();
        let r = Pin::new(&mut this.inner).poll_write(cx, buf);
        this.check(cx, r)
    }

    fn poll_write_vectored(self: Pin<&mut Self>, cx: &mut Context<'_>, bufs: &[std::io::IoSlice<'_>]) -> Poll<std::io::Result<usize>> {
        let this = self.get_mut();
        let r = Pin::new(&mut this.inner).poll_write_vectored(cx, bufs);
        this.check(cx, r)
    }

    fn is_write_vectored(&self) -> bool {
        self.inner.is_write_vectored()
    }

    fn poll_flush(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<std::io::Result<()>> {
        let this = self.get_mut();
        let r = Pin::new(&mut this.inner).poll_flush(cx);
        this.check(cx, r)
    }

    fn poll_shutdown(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<std::io::Result<()>> {
        let this = self.get_mut();
        let r = Pin::new(&mut this.inner).poll_shutdown(cx);
        this.check(cx, r)
    }
}

/// Accepts one TCP connection: a named proxy's PROXY header, limits, TLS, the exporter, then HTTP/1.1 with upgrades
/// (the WebSocket). A connection that has not signed in within [`super::limits::LimitsConfig::unauthed_lifetime`] is
/// closed, so health requests every few seconds cannot keep a place before sign-in forever; an unsigned one also
/// closes when a newcomer from a less busy site takes its place.
pub(crate) async fn serve_conn(core: Arc<Core>, mut tcp: tokio::net::TcpStream, peer: SocketAddr) {
    let first = core.cfg.limits.first_request;
    let lifetime = core.cfg.limits.unauthed_lifetime;
    let write_stall = core.cfg.limits.write_stall;
    // the PROXY header and the TLS handshake share one deadline: a slow header leaves the handshake less time
    let deadline = tokio::time::Instant::now() + first;
    // behind a named proxy the client's address is in the PROXY header; nobody else may send one
    let peer = if core.cfg.proxy_from.iter().any(|c| c.contains(peer.ip())) {
        match tokio::time::timeout_at(deadline, super::proxy::read_header(&mut tcp)).await {
            Ok(Ok(Some(client))) => client,
            Ok(Ok(None)) => peer,
            _ => return,
        }
    } else {
        peer
    };
    let peer = canonical(peer);
    let Some(guard) = core.conns.admit(peer.ip()) else { return };
    let acceptor = tokio_rustls::TlsAcceptor::from(core.tls.config.clone());
    let tls = tokio::select! {
        _ = guard.evicted() => return,
        r = tokio::time::timeout_at(deadline, acceptor.accept(tcp)) => match r {
            Ok(Ok(s)) => s,
            _ => return,
        },
    };
    let mut cb = [0u8; 32];
    if tls.get_ref().1.export_keying_material(&mut cb, proto::EXPORTER_LABEL, Some(&[])).is_err() {
        return;
    }
    let conn = Arc::new(ConnInfo::new(peer, cb, guard));
    let conn_svc = conn.clone();
    let svc = hyper::service::service_fn(move |req| {
        let core = core.clone();
        let conn = conn_svc.clone();
        async move { Ok::<_, Infallible>(handle(core, conn, req).await) }
    });
    let mut b = hyper::server::conn::http1::Builder::new();
    b.timer(hyper_util::rt::TokioTimer::new()).header_read_timeout(first).max_buf_size(64 * 1024).keep_alive(true);
    let io = WriteDeadline::new(tls, write_stall);
    let serving = b.serve_connection(hyper_util::rt::TokioIo::new(io), svc).with_upgrades();
    tokio::pin!(serving);
    // unsigned (from the start, or again after its credential ended): closed `lifetime` after, or when evicted; signed
    // in: looked at again every `lifetime`
    loop {
        let wake = match conn.guard.unsigned_since() {
            Some(since) => tokio::time::Instant::from_std(since + lifetime),
            None => tokio::time::Instant::now() + lifetime,
        };
        tokio::select! {
            _ = &mut serving => return,
            _ = conn.guard.evicted() => return,
            _ = tokio::time::sleep_until(wake) => {
                if conn.guard.unsigned_since().is_some_and(|since| since.elapsed() >= lifetime) {
                    return;
                }
            }
        }
    }
}

async fn handle(core: Arc<Core>, conn: Arc<ConnInfo>, req: Request<Incoming>) -> Response<Body> {
    match route(&core, &conn, req).await {
        Ok(r) => r,
        Err(e) => e.into_response(),
    }
}

fn header_bytes(h: &HeaderMap) -> usize {
    h.iter().map(|(k, v)| k.as_str().len() + v.len() + 4).sum()
}

async fn route(core: &Arc<Core>, conn: &Arc<ConnInfo>, req: Request<Incoming>) -> Result<Response<Body>, HttpError> {
    if header_bytes(req.headers()) > proto::MAX_HEADER_BYTES {
        return Err(HttpError::new(code::TOO_LARGE, "request headers over 16 KiB").status(431).closing());
    }
    if !conn.recheck(core) {
        return Err(HttpError::new(code::AUTH_REQUIRED, "signed out").closing());
    }
    // The JSON routes read their body (at most 1 MiB) before any check: hyper closes a keep-alive connection whose
    // request body was left unread, and a login's start and finish must share the connection.
    let p = req.uri().path().to_string();
    let m = req.method().clone();
    match (m, p.as_str()) {
        (Method::GET, path::HEALTH) => Ok(health(core)),
        (Method::POST, path::LOGIN_START) => {
            let body = read_json(core, req).await?;
            login_start(core, conn, body)
        }
        (Method::POST, path::LOGIN_FINISH) => {
            let body = read_json(core, req).await?;
            login_finish(core, conn, body)
        }
        (Method::POST, path::LOGOUT) => {
            let (parts, body) = req.into_parts();
            read_json_body(core, body).await?;
            let caller = authenticate(core, conn, &parts.headers)?;
            if let Cred::Session(k) = caller.cred {
                core.sessions.remove(&k);
            }
            Ok(json_response(200, &json!({"ok": true})))
        }
        (Method::GET, path::KAP) => {
            let caller = authenticate(core, conn, req.headers())?;
            ws::upgrade(core.clone(), conn.clone(), caller, req)
        }
        (Method::POST, p) if p.starts_with(path::OP_PREFIX) => {
            let (parts, body) = req.into_parts();
            let args = read_json_body(core, body).await?;
            let caller = authenticate(core, conn, &parts.headers)?;
            let op = p[path::OP_PREFIX.len()..].to_string();
            if op.is_empty() || op.contains('/') || op.len() > super::MAX_OP_NAME {
                return Err(HttpError::new(code::UNKNOWN_OP, "no such op"));
            }
            let args = match args {
                Value::Object(m) => m,
                Value::Null => Map::new(),
                _ => return Err(HttpError::new(code::BAD_REQUEST, "the body is a JSON object of the op's args")),
            };
            let started = Instant::now();
            let r = super::dispatch(core, &caller, &op, args).await;
            let ms = started.elapsed().as_millis() as u64;
            Ok(match r {
                Ok(data) => json_response(200, &json!({"ok": true, "op": op, "ms": ms, "data": data})),
                Err(e) => {
                    let mut body = json!({"ok": false, "op": op, "ms": ms, "code": e.code, "error": e.message});
                    if let Some(d) = e.detail {
                        body["detail"] = d;
                    }
                    json_response(proto::http_status(&e.code), &body)
                }
            })
        }
        (Method::PUT, path::UPLOAD) => {
            // a refused upload's body is not read (it may be gigabytes): the connection closes
            let caller = authenticate(core, conn, req.headers()).map_err(HttpError::closing)?;
            files::upload(core, &caller, req).await.map_err(HttpError::closing)
        }
        (Method::GET, p) if p.starts_with(path::DOWNLOAD_PREFIX) => {
            let caller = authenticate(core, conn, req.headers())?;
            let rest = p[path::DOWNLOAD_PREFIX.len()..].to_string();
            files::download(core, &caller, &rest, req.headers()).await
        }
        (_, path::HEALTH | path::LOGIN_START | path::LOGIN_FINISH | path::LOGOUT | path::KAP | path::UPLOAD) => {
            Err(HttpError::new(code::METHOD, "method not allowed"))
        }
        _ => Err(HttpError::new(code::NOT_FOUND, "no such path")),
    }
}

/// `GET /v1/health`: `{ok, proto, state}`, nothing else.
fn health(core: &Core) -> Response<Body> {
    let state = core.host.state().borrow().state;
    let h = Health { ok: true, proto: proto::PROTO.into(), state };
    json_response(200, &serde_json::to_value(h).unwrap_or_default())
}

/// A JSON body of at most 1 MiB (empty: `null`).
pub(crate) async fn read_json(core: &Core, req: Request<Incoming>) -> Result<Value, HttpError> {
    read_json_body(core, req.into_body()).await
}

pub(crate) async fn read_json_body(core: &Core, body: Incoming) -> Result<Value, HttpError> {
    let collect = Limited::new(body, proto::MAX_JSON_BODY).collect();
    let body = match tokio::time::timeout(core.cfg.limits.body_read, collect).await {
        Ok(Ok(b)) => b.to_bytes(),
        Ok(Err(_)) => return Err(HttpError::new(code::TOO_LARGE, "a JSON body has at most 1 MiB").closing()),
        Err(_) => return Err(HttpError::new(code::BAD_REQUEST, "the body did not arrive in time").closing()),
    };
    if body.iter().all(u8::is_ascii_whitespace) {
        return Ok(Value::Null);
    }
    serde_json::from_slice(&body).map_err(|e| HttpError::new(code::BAD_REQUEST, format!("the body is not JSON: {e}")))
}

/// The caller from `Authorization: Bearer kcs_...` (a session) or `kct_...` (a token). Signs the connection in.
pub(crate) fn authenticate(core: &Core, conn: &ConnInfo, headers: &HeaderMap) -> Result<Caller, HttpError> {
    let bearer = headers
        .get(hyper::header::AUTHORIZATION)
        .and_then(|v| v.to_str().ok())
        .and_then(|v| v.strip_prefix("Bearer ").or_else(|| v.strip_prefix("bearer ")))
        .map(str::trim)
        .ok_or_else(|| HttpError::new(code::AUTH_REQUIRED, "sign in first (Authorization: Bearer)"))?;
    let ip = conn.peer.ip();
    let caller = if bearer.starts_with(proto::SESSION_PREFIX) {
        let (key, s) = core.sessions.check(bearer, Instant::now()).ok_or_else(|| HttpError::new(code::AUTH_REQUIRED, "the session ended; sign in again"))?;
        Caller { user: s.user, role: s.role, ip, cred: Cred::Session(key) }
    } else if bearer.starts_with(proto::TOKEN_PREFIX) {
        let mut store = super::limits::lock(&core.auth);
        let (id, name, role) = match store.check_token(bearer) {
            Some(t) => (t.id.clone(), t.name.clone(), t.role),
            None => return Err(HttpError::new(code::AUTH_REQUIRED, "unknown token")),
        };
        if store.touch_token(&id) {
            let _ = store.save();
        }
        Caller { user: format!("token:{name}"), role, ip, cred: Cred::Token(id) }
    } else {
        return Err(HttpError::new(code::AUTH_REQUIRED, "sign in first (Authorization: Bearer)"));
    };
    sign_in(core, conn, &caller)?;
    Ok(caller)
}

/// Signs the connection in for the caller (its first signed request does): one login or token holds at most
/// [`super::limits::LimitsConfig::connections_per_login`] connections, and those that are not owners leave owners
/// [`super::limits::LimitsConfig::owner_reserved`]. A refusal is 503 `full` with `Connection: close`: the request did
/// nothing, and may be sent again on a new connection a little later.
fn sign_in(core: &Core, conn: &ConnInfo, caller: &Caller) -> Result<(), HttpError> {
    match conn.sign_in(&caller.principal(), caller.role == proto::Role::Owner, &caller.cred) {
        Ok(()) => Ok(()),
        Err(SignInRefused::LoginFull) => {
            let n = core.cfg.limits.connections_per_login;
            Err(HttpError::new(code::FULL, format!("this login has {n} connections open already; close one")).closing())
        }
        Err(SignInRefused::OthersFull | SignInRefused::Evicted) => Err(HttpError::new(code::FULL, "the server is full; try again").closing()),
    }
}

/// A login that cannot wait for its `finish` (429 with `Retry-After`).
fn pending_refusal(full: PendingFull) -> HttpError {
    match full {
        PendingFull::All => HttpError::new(code::RATE_LIMITED, "too many logins waiting; try again").retry_after(Duration::from_secs(1)),
        PendingFull::Address(wait) => HttpError::new(code::RATE_LIMITED, "too many logins waiting from this address; finish them or wait").retry_after(wait),
    }
}

/// The login's first refusal: the address's (or its site's) wait after failed logins.
fn login_gate(core: &Core, conn: &ConnInfo, now: Instant) -> Result<(), HttpError> {
    if let Err(wait) = core.backoff.check(conn.peer.ip(), now) {
        return Err(HttpError::new(code::RATE_LIMITED, "too many failed logins from this address; wait").retry_after(wait));
    }
    Ok(())
}

/// What the audit log names a failed login: a login of this server by its name; anything else not at all (a password
/// typed into the name field must not land in the log).
const UNKNOWN_LOGIN: &str = "(unknown)";

pub(crate) fn login_start(core: &Arc<Core>, conn: &Arc<ConnInfo>, body: Value) -> Result<Response<Body>, HttpError> {
    let now = Instant::now();
    login_gate(core, conn, now)?;
    let start: LoginStart = serde_json::from_value(body).map_err(|e| HttpError::new(code::BAD_REQUEST, format!("login start: {e}")))?;
    if start.cbind != proto::CBIND {
        return Err(HttpError::new(code::BAD_REQUEST, "this server binds logins to the TLS connection: cbind is tls-exporter"));
    }
    if start.cnonce.len() != 64 || proto::unhex(&start.cnonce).is_none() {
        return Err(HttpError::new(code::BAD_REQUEST, "cnonce is 32 bytes of hex"));
    }
    // no login can have another name: refusing it says nothing about which logins exist
    if !proto::valid_user_name(&start.user) {
        return Err(HttpError::new(code::BAD_REQUEST, "a login name is 1 to 64 of A-Z a-z 0-9 . _ - (not starting with . or -)"));
    }
    // a login that could not wait for its finish is refused before its site's start is spent; the start comes from
    // its site's own bucket, which no other site can spend
    core.pending.room(conn.peer.ip(), now).map_err(pending_refusal)?;
    if let Err(wait) = core.site_starts.take(conn.peer.ip(), now) {
        return Err(HttpError::new(code::RATE_LIMITED, "too many logins from this network; wait").retry_after(wait));
    }
    // A known user's verifier; an unknown one gets a salt from the server secret and random keys: same shape. Both
    // paths do the same work (the stand-in is made either way), and the server runs no Argon2id at all.
    let internal = |e: crate::Error| HttpError::new(code::INTERNAL, e.message);
    let stand_in = (auth_store::fake_salt(&core.secret, &start.user).to_vec(), scram::random::<32>().map_err(internal)?, scram::random::<32>().map_err(internal)?);
    let known = super::limits::lock(&core.auth).user(&start.user).and_then(|u| {
        Some((proto::unhex(&u.verifier.salt)?, u.verifier.kdf.clone(), scram::key_from_hex(&u.verifier.stored_key)?, scram::key_from_hex(&u.verifier.server_key)?, u.role))
    });
    let (salt, kdf, stored_key, server_key, role, is_known) = match known {
        Some((salt, kdf, sk, svk, role)) => (salt, kdf, sk, svk, role, true),
        None => (stand_in.0, Kdf::default(), stand_in.1, stand_in.2, proto::Role::Viewer, false),
    };
    let snonce = proto::hex(&scram::random::<32>().map_err(internal)?);
    let pending = Pending {
        user: start.user,
        cnonce: start.cnonce,
        snonce: snonce.clone(),
        salt: salt.clone(),
        kdf: kdf.clone(),
        stored_key,
        server_key,
        role,
        known: is_known,
        ip: conn.peer.ip(),
        cb: conn.cb,
        created: now,
    };
    let sid = core.pending.insert(pending, now).map_err(internal)?.map_err(pending_refusal)?;
    let ch = LoginChallenge { sid, snonce, salt: proto::hex(&salt), kdf, cbind: Some(proto::CBIND.into()) };
    Ok(json_response(200, &serde_json::to_value(ch).unwrap_or_default()))
}

pub(crate) fn login_finish(core: &Arc<Core>, conn: &Arc<ConnInfo>, body: Value) -> Result<Response<Body>, HttpError> {
    let now = Instant::now();
    login_gate(core, conn, now)?;
    let fin: LoginFinish = serde_json::from_value(body).map_err(|e| HttpError::new(code::BAD_REQUEST, format!("login finish: {e}")))?;
    let ip = conn.peer.ip();
    // `user`: the name the failure counts under; `known`: a login of this server (only then does the audit name it)
    let fail = |user: &str, known: bool| {
        let wait = core.backoff.fail(ip, user, now);
        core.audit.login(ip, if known { user } else { UNKNOWN_LOGIN }, None, false, Some(code::AUTH_FAILED));
        let e = HttpError::new(code::AUTH_FAILED, "wrong login name or password");
        if wait > Duration::ZERO { e.retry_after(wait) } else { e }
    };
    let Some(p) = core.pending.take(&fin.sid, now) else {
        return Err(fail("", false));
    };
    let proof = proto::unhex(&fin.proof).unwrap_or_default();
    // the proof over this connection's channel binding: a relay that terminated TLS has another cb, and fails here; and
    // a login finishes only on the connection that started it
    let am = scram::auth_message(&p.user, &p.cnonce, &p.snonce, &p.salt, &p.kdf, &conn.cb);
    let good = scram::server_check(&p.stored_key, &proof, &am) & proto::ct_eq(&p.cb, &conn.cb);
    if !(good & p.known) {
        return Err(fail(&p.user, p.known));
    }
    // the login may have been removed or changed since `start`
    let role = match super::limits::lock(&core.auth).user(&p.user) {
        Some(u) if scram::key_from_hex(&u.verifier.stored_key) == Some(p.stored_key) => u.role,
        _ => return Err(fail(&p.user, true)),
    };
    core.backoff.success(ip, &p.user);
    let (bearer, key, s) = core.sessions.create(&p.user, role, now).map_err(|e| HttpError::new(code::INTERNAL, e.message))?;
    // the session is good either way; a login at its connection cap leaves this connection unsigned (its next request
    // with the session gets 503 `full`)
    let _ = conn.sign_in(&p.user, role == proto::Role::Owner, &Cred::Session(key));
    core.audit.login(ip, &p.user, Some(role), true, None);
    let sig = scram::server_signature(&p.server_key, &am);
    let ok = LoginOk { session: bearer, server_signature: proto::hex(&sig), role, user: p.user, expires_at: crate::util::rfc3339(s.expires_unix) };
    Ok(json_response(200, &serde_json::to_value(ok).unwrap_or_default()))
}
