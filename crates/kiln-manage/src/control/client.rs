//! The launcher's client of a control port (docs/kiln/launcher/control-port.md sections 2 to 4 and 10): TLS 1.3 with
//! the key pin, the SCRAM-Argon2id login bound to the connection, `host.*` and relayed ops over HTTP/1.1, uploads
//! streamed from disk with progress, downloads resumed with `Range`, and the KAP WebSocket (sync `tungstenite`; the
//! admin hub's link is in `admin::client`).
//!
//! **The pin.** Every connection does a full handshake (no resumption) and checks the server key's pin before a byte
//! of HTTP goes out: a different key stops the connection in the handshake, and the error (`consent_required`) carries
//! `{pin, was}` for the launcher to ask the user. [`probe`] alone accepts any key, to show its pin at first contact.
//!
//! **No secret leaves memory.** The password is used for one Argon2id and dropped by the caller; the session
//! (`kcs_...`) lives in this client and is never written or logged; `Debug` shows neither.

use super::proto::{self, ErrorBody, Health, Kdf, LoginChallenge, LoginOk, Role, UploadOk, WsHello, WsReady, path};
use super::scram::ClientLogin;
use crate::{Error, ErrorCode, Result};
use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::pki_types::{CertificateDer, ServerName, UnixTime};
use rustls::{DigitallySignedStruct, SignatureScheme};
use serde::Serialize;
use serde::de::DeserializeOwned;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{SocketAddr, TcpStream, ToSocketAddrs};
use std::path::Path;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

/// A TLS connection to the port.
pub type Tls = rustls::StreamOwned<rustls::ClientConnection, TcpStream>;
/// The KAP WebSocket.
pub type KapWs = tungstenite::WebSocket<Tls>;

const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
const IO_TIMEOUT: Duration = Duration::from_secs(30);
/// An op's answer may be large (a log tail of 5000 lines, an audit page): at most this much.
const MAX_ANSWER: u64 = 64 * 1024 * 1024;
/// A KAP frame the daemon relays: Kiln.Admin's own cap (admin-protocol.md section 5) plus room.
const MAX_WS_MESSAGE: usize = 16 * 1024 * 1024;
const UPLOAD_CHUNK: usize = 256 * 1024;
/// How long an upload waits for `100 Continue` before it sends the file anyway (RFC 9110 section 10.1.1).
const CONTINUE_WAIT: Duration = Duration::from_secs(3);
/// A kept connection idle this long is not used again: the daemon closes one idle for 10 s between requests
/// (control-port.md section 3, "Connections"), so the next op opens a fresh one instead of finding it closed.
const KEEP_IDLE: Duration = Duration::from_secs(8);
/// The servers list's look at a port (`/v1/health`): a short wait, so a server that is off does not hold the list.
const HEALTH_TIMEOUT: Duration = Duration::from_secs(4);
/// The connections this launcher has open to one server at once (the kept one, calls that overlap it, uploads,
/// downloads, the WebSocket, the list's look and first contact), shared by every client of that server. The port lets
/// one login hold 16 and refuses the 17th (503 `full`, control-port.md section 3); half of that leaves room for the
/// same login on another PC and for the port's lag in counting a closed one. A call past it waits for a place, at most
/// [`IO_TIMEOUT`].
const MAX_CONNS: usize = 8;
/// Of those, the ones not signed in yet (from the TCP connect to the first answer that signed them in; the list's look
/// and first contact never sign in). The port takes 16 such connections from one address and drops the rest before TLS
/// (control-port.md section 3): a page that opens 8 calls at once, the list's look and the hub's reconnect stay at 4,
/// so two or three launchers behind one NAT still fit. A connection past it waits for one to sign in.
const MAX_FRESH: usize = 4;
/// A connection the server closed before it answered (under load it lets connections go that have not signed in yet,
/// control-port.md section 3) is tried again on a new one after each of these waits.
const DROP_RETRY: [Duration; 2] = [Duration::from_millis(500), Duration::from_millis(1500)];
/// A request the port refused because it had no place to sign the connection in (503 `full` with `Connection: close`:
/// the server is full, its logins that are not owners hold their 48 places, or this login holds its 16 from elsewhere)
/// did nothing: it is tried again on a new connection after each of these waits, then the error stands ([`full`]; the
/// page says it in plain words, and a page's own reads keep trying with a longer wait).
const FULL_RETRY: [Duration; 2] = [Duration::from_secs(1), Duration::from_secs(3)];
/// An op the port answered 503 `busy` without closing the connection (this login's 64 ops in flight, the 192 of the
/// logins that are not owners, a host's task under way; on the WebSocket also the socket's 64) did nothing: it is sent
/// again on the same connection after each of these waits, then the error stands ([`busy`]).
pub(crate) const BUSY_RETRY: [Duration; 2] = [Duration::from_millis(500), Duration::from_millis(1500)];

// ------------------------------------------------------------------------------------------------- the pin

/// Accepts the server's certificate only by its key: the pin (`sha256//<base64 SPKI>`), when one is expected, must
/// match; the handshake's signature is still checked against that key, so a peer without the private key fails.
#[derive(Debug)]
struct PinVerifier {
    want: Option<String>,
    /// The pin the last handshake saw (for the error that names it).
    seen: Arc<Mutex<Option<String>>>,
    algs: rustls::crypto::WebPkiSupportedAlgorithms,
}

impl ServerCertVerifier for PinVerifier {
    fn verify_server_cert(&self, end_entity: &CertificateDer<'_>, _intermediates: &[CertificateDer<'_>], _name: &ServerName<'_>,
                          _ocsp: &[u8], _now: UnixTime) -> std::result::Result<ServerCertVerified, rustls::Error> {
        let pin = proto::pin_of_cert(end_entity).ok_or(rustls::Error::InvalidCertificate(rustls::CertificateError::BadEncoding))?;
        *self.seen.lock().unwrap() = Some(pin.clone());
        match &self.want {
            Some(want) if want != &pin => Err(rustls::Error::InvalidCertificate(rustls::CertificateError::ApplicationVerificationFailure)),
            _ => Ok(ServerCertVerified::assertion()),
        }
    }

    fn verify_tls12_signature(&self, _message: &[u8], _cert: &CertificateDer<'_>, _dss: &DigitallySignedStruct)
        -> std::result::Result<HandshakeSignatureValid, rustls::Error> {
        // the config offers TLS 1.3 only
        Err(rustls::Error::General("the control port speaks TLS 1.3 only".into()))
    }

    fn verify_tls13_signature(&self, message: &[u8], cert: &CertificateDer<'_>, dss: &DigitallySignedStruct)
        -> std::result::Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls13_signature(message, cert, dss, &self.algs)
    }

    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        self.algs.supported_schemes()
    }
}

fn tls_config(want: Option<String>, seen: Arc<Mutex<Option<String>>>) -> Result<Arc<rustls::ClientConfig>> {
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let algs = provider.signature_verification_algorithms;
    let mut cfg = rustls::ClientConfig::builder_with_provider(provider)
        .with_protocol_versions(&[&rustls::version::TLS13])
        .map_err(|e| Error::new(ErrorCode::Internal, format!("TLS: {e}")))?
        .dangerous()
        .with_custom_certificate_verifier(Arc::new(PinVerifier { want, seen, algs }))
        .with_no_client_auth();
    // every connection shows its certificate: a resumed session would skip the pin check
    cfg.resumption = rustls::client::Resumption::disabled();
    Ok(Arc::new(cfg))
}

/// Where a port is: host (name or address) and port.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Target {
    pub host: String,
    pub port: u16,
}

impl Target {
    /// `host:port` as the `Host` header and URLs write it (`[v6]:port`).
    pub fn authority(&self) -> String {
        if self.host.contains(':') { format!("[{}]:{}", self.host, self.port) } else { format!("{}:{}", self.host, self.port) }
    }

    /// Every address the name has (a name with an IPv6 and an IPv4 address is tried at both).
    fn resolve(&self) -> Result<Vec<SocketAddr>> {
        let net = |m: String| Error::new(ErrorCode::Network, m).with_detail(serde_json::json!({"portCode": "network"}));
        let all: Vec<SocketAddr> = (self.host.as_str(), self.port).to_socket_addrs().map_err(|e| net(format!("{}: {e}", self.authority())))?.collect();
        if all.is_empty() {
            return Err(net(format!("{}: no address", self.authority())));
        }
        Ok(all)
    }
}

/// A TCP connection to the first of `t`'s addresses that answers within `timeout` (shared among them, at least 2 s
/// each).
fn tcp_connect(t: &Target, timeout: Duration) -> Result<TcpStream> {
    let addrs = t.resolve()?;
    let each = (timeout / addrs.len() as u32).max(Duration::from_secs(2));
    let mut last = None;
    for a in &addrs {
        match TcpStream::connect_timeout(a, each) {
            Ok(s) => return Ok(s),
            Err(e) => last = Some(e),
        }
    }
    let e = last.map(|e| e.to_string()).unwrap_or_default();
    Err(Error::new(ErrorCode::Network, format!("{}: {e}", t.authority())).with_detail(serde_json::json!({"portCode": "network"})))
}

/// Connection places (up to a `max` each taker names).
#[derive(Debug, Default)]
struct Places {
    open: Mutex<usize>,
    freed: std::sync::Condvar,
}

impl Places {
    /// A place for one more connection, waiting up to `wait` for one to free up.
    fn take(self: &Arc<Self>, max: usize, wait: Duration) -> Result<ConnPlace> {
        let deadline = Instant::now() + wait;
        let mut open = self.open.lock().unwrap_or_else(|e| e.into_inner());
        while *open >= max {
            let left = deadline.saturating_duration_since(Instant::now());
            if left.is_zero() {
                return Err(Error::new(ErrorCode::Busy, format!("{max} calls to this server are under way already; try again when one ends"))
                    .with_detail(serde_json::json!({"portCode": "busy"})));
            }
            open = self.freed.wait_timeout(open, left).unwrap_or_else(|e| e.into_inner()).0;
        }
        *open += 1;
        Ok(ConnPlace(self.clone()))
    }

    /// The connections open now (tests).
    #[cfg(test)]
    fn open(&self) -> usize {
        *self.open.lock().unwrap_or_else(|e| e.into_inner())
    }
}

/// One server's places in this process ([`MAX_CONNS`] in all, [`MAX_FRESH`] of them not signed in yet), shared by every
/// [`Client`] of it (a sign-in again makes a new client while the old one's WebSocket or download may still run) and by
/// [`probe`] and [`health`].
#[derive(Debug, Default)]
struct ServerPlaces {
    all: Arc<Places>,
    fresh: Arc<Places>,
}

/// The places of every server this process talks to, by `host:port`.
static SERVERS: std::sync::LazyLock<Mutex<std::collections::HashMap<String, Arc<ServerPlaces>>>> = std::sync::LazyLock::new(Mutex::default);

impl ServerPlaces {
    fn of(t: &Target) -> Arc<ServerPlaces> {
        let mut all = SERVERS.lock().unwrap_or_else(|e| e.into_inner());
        // one nobody holds (no client, no connection open) goes: first contacts with mistyped addresses do not pile up
        all.retain(|_, p| Arc::strong_count(p) > 1 || Arc::strong_count(&p.all) > 1 || Arc::strong_count(&p.fresh) > 1);
        all.entry(format!("{}:{}", t.host.to_ascii_lowercase(), t.port)).or_default().clone()
    }

    /// A place for a new connection, and one among those not signed in yet; waiting up to `wait` in all. (The second is
    /// taken while holding the first: those holding a fresh place hold one of the others too and wait on nothing but the
    /// server, so they always give it back.)
    fn take(&self, wait: Duration) -> Result<(ConnPlace, ConnPlace)> {
        let deadline = Instant::now() + wait;
        let all = self.all.take(MAX_CONNS, wait)?;
        let fresh = self.fresh.take(MAX_FRESH, deadline.saturating_duration_since(Instant::now()))?;
        Ok((all, fresh))
    }
}

/// One open connection's place among its server's [`MAX_CONNS`] (or [`MAX_FRESH`]); given back when the connection (or
/// the WebSocket that took it over) ends, or, for a fresh place, once the connection is signed in.
#[derive(Debug)]
pub struct ConnPlace(Arc<Places>);

impl Drop for ConnPlace {
    fn drop(&mut self) {
        let mut open = self.0.open.lock().unwrap_or_else(|e| e.into_inner());
        *open = open.saturating_sub(1);
        self.0.freed.notify_one();
    }
}

/// `f` again, on a new connection, when the server closed the last one before it answered ([`stale`]: after each of
/// [`DROP_RETRY`]'s waits) or had no place to sign it in ([`full`]: after each of [`FULL_RETRY`]'s); then the error
/// stands. Neither did anything with the request.
fn again_if_dropped<T>(mut f: impl FnMut() -> Result<T>) -> Result<T> {
    let (mut drops, mut fulls) = (DROP_RETRY.iter(), FULL_RETRY.iter());
    loop {
        match f() {
            Err(e) if stale(&e) => match drops.next() {
                Some(w) => std::thread::sleep(*w),
                None => return Err(e),
            },
            Err(e) if full(&e) => match fulls.next() {
                Some(w) => std::thread::sleep(*w),
                None => return Err(e),
            },
            r => return r,
        }
    }
}

/// One TLS 1.3 connection whose key matched (or was only seen, for a probe).
struct Conn {
    io: BufReader<Tls>,
    /// Its place among the server's connections.
    place: Option<ConnPlace>,
    /// Its place among those not signed in yet, until an answer shows the server signed it in ([`Conn::signed`]).
    fresh: Option<ConnPlace>,
    pin: String,
    /// The connection was used before (a keep-alive connection the server may have closed meanwhile).
    used: bool,
    /// The last answer said `Connection: close`: the connection is not kept for another request.
    closing: bool,
    /// When its last exchange ended (a kept connection idle past [`KEEP_IDLE`] is not used again).
    last: Instant,
}

/// Takes one of the server's places (and a fresh one, waiting up to [`IO_TIMEOUT`]), connects, does the handshake,
/// checks the pin (`want`), and refuses anything but TLS 1.3.
fn connect(t: &Target, places: &ServerPlaces, want: Option<&str>) -> Result<Conn> {
    connect_within(t, places, want, CONNECT_TIMEOUT, IO_TIMEOUT)
}

/// [`connect`] with other timeouts (`io_timeout` is also the longest wait for a place).
fn connect_within(t: &Target, places: &ServerPlaces, want: Option<&str>, connect_timeout: Duration, io_timeout: Duration) -> Result<Conn> {
    let (place, fresh) = places.take(io_timeout)?;
    let tcp = tcp_connect(t, connect_timeout)?;
    let _ = tcp.set_nodelay(true);
    tcp.set_read_timeout(Some(io_timeout))?;
    tcp.set_write_timeout(Some(io_timeout))?;
    let seen = Arc::new(Mutex::new(None));
    let cfg = tls_config(want.map(String::from), seen.clone())?;
    let name = match t.host.parse::<std::net::IpAddr>() {
        Ok(ip) => ServerName::IpAddress(ip.into()),
        Err(_) => ServerName::try_from(t.host.clone()).map_err(|_| Error::invalid(format!("{:?} is not a host name", t.host)))?,
    };
    let conn = rustls::ClientConnection::new(cfg, name).map_err(|e| Error::new(ErrorCode::Internal, format!("TLS: {e}")))?;
    let mut tls = rustls::StreamOwned::new(conn, tcp);
    while tls.conn.is_handshaking() {
        if let Err(e) = tls.conn.complete_io(&mut tls.sock) {
            use std::io::ErrorKind as K;
            let saw = seen.lock().unwrap().clone();
            return Err(match (want, saw) {
                (Some(was), Some(now)) if was != now => pin_changed(t, &now, was),
                // the port closed it during the handshake (under load it lets unsigned connections go): tried again
                _ if matches!(e.kind(), K::UnexpectedEof | K::ConnectionReset | K::ConnectionAborted | K::BrokenPipe) => {
                    Error::new(ErrorCode::Network, format!("{}: the server closed the connection during the TLS handshake", t.authority()))
                        .with_detail(serde_json::json!({"portCode": "closed"}))
                }
                _ => Error::new(ErrorCode::Network, format!("{}: the TLS handshake failed ({e}); is this a Kiln control port?", t.authority()))
                    .with_detail(serde_json::json!({"portCode": "tls"})),
            });
        }
    }
    if tls.conn.protocol_version() != Some(rustls::ProtocolVersion::TLSv1_3) {
        return Err(Error::new(ErrorCode::Refused, "the server did not use TLS 1.3"));
    }
    let pin = seen.lock().unwrap().clone().ok_or_else(|| Error::new(ErrorCode::Internal, "TLS: no certificate seen"))?;
    Ok(Conn { io: BufReader::new(tls), place: Some(place), fresh: Some(fresh), pin, used: false, closing: false, last: Instant::now() })
}

/// The server's key is not the pinned one: stop before any login message and ask the user (section 4).
fn pin_changed(t: &Target, now: &str, was: &str) -> Error {
    Error::new(ErrorCode::ConsentRequired, format!(
        "The key of {} changed (was {was}, now {now}). Check with whoever runs the server before you trust it.", t.authority()))
    .with_detail(serde_json::json!({"pin": now, "was": was, "portCode": "pin_changed"}))
}

impl Conn {
    fn tls(&mut self) -> &mut Tls {
        self.io.get_mut()
    }

    /// The server signed this connection in (an answer to a request with the session that is not 401, a login that
    /// finished, a download's 200, the WebSocket's 101): its fresh place is given back.
    fn signed(&mut self) {
        self.fresh = None;
    }

    /// `TLS-Exporter("EXPORTER-Channel-Binding", "", 32)` of this connection (RFC 9266).
    fn exporter(&mut self) -> Result<[u8; proto::CB_LEN]> {
        self.tls()
            .conn
            .export_keying_material([0u8; proto::CB_LEN], proto::EXPORTER_LABEL, Some(&[]))
            .map_err(|e| Error::new(ErrorCode::Refused, format!("no TLS channel binding on this connection: {e}")))
    }

    /// One request and its answer's head. `body`: the bytes after the head (written by `send_body`).
    fn exchange(&mut self, head: &str, send_body: &mut dyn FnMut(&mut Tls) -> Result<()>) -> Result<Head> {
        self.used = true;
        let w = self.tls();
        // the server let the connection go before it read this (a kept one idle, or a new one not signed in yet under
        // load): it did nothing, so the request may go again on another
        let closed = |e: std::io::Error| {
            Error::new(ErrorCode::Network, format!("sending to the server: {e}")).with_detail(serde_json::json!({"portCode": "closed"}))
        };
        let sent = w.write_all(head.as_bytes()).map_err(closed).and_then(|()| send_body(w)).and_then(|()| w.flush().map_err(closed));
        self.last = Instant::now();
        match sent {
            Ok(()) => read_head(&mut self.io),
            // the server may have answered (a refusal: too large, no room, not allowed) and closed before the body was
            // all sent: its answer says why better than the broken pipe does
            Err(e) if e.code == ErrorCode::Network => read_head(&mut self.io).map_err(|_| e),
            Err(e) => Err(e),
        }
    }
}

/// A response's status line and headers.
#[derive(Debug)]
struct Head {
    status: u16,
    headers: Vec<(String, String)>,
}

impl Head {
    fn get(&self, name: &str) -> Option<&str> {
        self.headers.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)).map(|(_, v)| v.as_str())
    }
    fn length(&self) -> Option<u64> {
        self.get("content-length").and_then(|v| v.trim().parse().ok())
    }
    fn chunked(&self) -> bool {
        self.get("transfer-encoding").is_some_and(|v| v.to_ascii_lowercase().contains("chunked"))
    }
    fn closes(&self) -> bool {
        self.get("connection").is_some_and(|v| v.eq_ignore_ascii_case("close"))
    }
    fn retry_after(&self) -> Option<u64> {
        self.get("retry-after").and_then(|v| v.trim().parse().ok())
    }

    /// This answer as the port's refusal ([`port_error`] with its `Retry-After`).
    fn refusal(&self, body: &[u8]) -> Error {
        port_error(self.status, self.retry_after(), body)
    }
}

/// The port's own code of an error (`detail.portCode`).
fn port_code_of(e: &Error) -> Option<&str> {
    e.detail.as_ref().and_then(|d| d.get("portCode")).and_then(|c| c.as_str())
}

/// The port had no place to sign the connection in (503 `full`, closing; control-port.md section 3): the request did
/// nothing and is tried again on a new connection after a wait ([`FULL_RETRY`]). Only the code says it: a `busy` that
/// closes is not `full` (an upload's 64 waiting closes, as every refusal of an upload does).
fn full(e: &Error) -> bool {
    port_code_of(e) == Some(proto::code::FULL)
}

/// The port's 503 `busy` (ops in flight, a host's task under way, uploads waiting): the request did nothing. An op is
/// sent again on the same connection after a wait ([`BUSY_RETRY`]) when the connection stays open; this launcher's own
/// limit on its connections (no status) is not the port's.
fn busy(e: &Error) -> bool {
    port_code_of(e) == Some(proto::code::BUSY) && e.detail.as_ref().and_then(|d| d.get("status")).and_then(|s| s.as_u64()) == Some(503)
}

/// One header line. A connection that ends before its first byte is `closed` (a kept-alive connection the server let go
/// shows as a clean end, a reset or an end without TLS close_notify); a read that times out is `timeout`.
fn read_line(r: &mut impl BufRead, budget: &mut usize) -> Result<String> {
    use std::io::ErrorKind as K;
    let mut line = Vec::new();
    let n = match r.by_ref().take(*budget as u64 + 1).read_until(b'\n', &mut line) {
        Ok(n) => n,
        Err(e) if line.is_empty() && matches!(e.kind(), K::UnexpectedEof | K::ConnectionReset | K::ConnectionAborted | K::BrokenPipe) => 0,
        Err(e) if matches!(e.kind(), K::WouldBlock | K::TimedOut) => {
            return Err(Error::new(ErrorCode::Timeout, format!("the server did not answer within {} s", IO_TIMEOUT.as_secs())));
        }
        Err(e) => {
            return Err(Error::new(ErrorCode::Network, format!("reading the server's answer: {e}")).with_detail(serde_json::json!({"portCode": "network"})));
        }
    };
    if n == 0 {
        return Err(Error::new(ErrorCode::Network, "the server closed the connection").with_detail(serde_json::json!({"portCode": "closed"})));
    }
    if n > *budget || !line.ends_with(b"\n") {
        return Err(Error::new(ErrorCode::Parse, "the server's answer has an over-long header line"));
    }
    *budget -= n;
    while line.last().is_some_and(|c| *c == b'\n' || *c == b'\r') {
        line.pop();
    }
    String::from_utf8(line).map_err(|_| Error::new(ErrorCode::Parse, "the server's answer header is not UTF-8"))
}

fn read_head(r: &mut impl BufRead) -> Result<Head> {
    let mut budget = proto::MAX_HEADER_BYTES;
    let status_line = read_line(r, &mut budget)?;
    let mut parts = status_line.splitn(3, ' ');
    let (v, code) = (parts.next().unwrap_or(""), parts.next().unwrap_or(""));
    if !v.starts_with("HTTP/1.") {
        return Err(Error::new(ErrorCode::Parse, "the server did not answer HTTP/1.1 (is this a Kiln control port?)"));
    }
    let status = code.parse().map_err(|_| Error::new(ErrorCode::Parse, "the server's status line has no status"))?;
    let mut headers = Vec::new();
    loop {
        // after the status line an end is an answer that broke off, never a connection to try again
        let l = read_line(r, &mut budget).map_err(|e| {
            if stale(&e) { Error::new(ErrorCode::Network, "the server's answer broke off").with_detail(serde_json::json!({"portCode": "network"})) } else { e }
        })?;
        if l.is_empty() {
            break;
        }
        if let Some((k, v)) = l.split_once(':') {
            headers.push((k.trim().to_string(), v.trim().to_string()));
        }
    }
    Ok(Head { status, headers })
}

/// The final answer's head: a late `100 Continue` (it has no body) is passed over.
fn read_final_head(r: &mut impl BufRead) -> Result<Head> {
    loop {
        let h = read_head(r)?;
        if h.status != 100 {
            return Ok(h);
        }
    }
}

/// Reads a whole body (at most `max` bytes) by its length, its chunks, or to the end when the server closes.
fn read_body(r: &mut impl BufRead, head: &Head, max: u64) -> Result<Vec<u8>> {
    let mut out = Vec::new();
    stream_body(r, head, max, &mut |b| {
        out.extend_from_slice(b);
        Ok(())
    })?;
    Ok(out)
}

/// Copies exactly `left` bytes from `r` to `sink`.
fn copy_exact(r: &mut impl Read, mut left: u64, buf: &mut [u8], sink: &mut dyn FnMut(&[u8]) -> Result<()>) -> Result<u64> {
    let mut done = 0;
    while left > 0 {
        let want = left.min(buf.len() as u64) as usize;
        let n = r.read(&mut buf[..want])?;
        if n == 0 {
            return Err(Error::new(ErrorCode::Network, "the server closed the connection in the middle of an answer"));
        }
        sink(&buf[..n])?;
        left -= n as u64;
        done += n as u64;
    }
    Ok(done)
}

/// The same, handing the bytes on as they come.
fn stream_body(r: &mut impl BufRead, head: &Head, max: u64, sink: &mut dyn FnMut(&[u8]) -> Result<()>) -> Result<u64> {
    let too_big = || Error::new(ErrorCode::Refused, format!("the server's answer is over {} MiB", max / (1024 * 1024)));
    let mut buf = vec![0u8; 64 * 1024];
    let mut total = 0u64;
    if head.chunked() {
        let mut budget = proto::MAX_HEADER_BYTES * 64;
        loop {
            let line = read_line(r, &mut budget)?;
            let size = u64::from_str_radix(line.split(';').next().unwrap_or("").trim(), 16)
                .map_err(|_| Error::new(ErrorCode::Parse, "a chunk of the server's answer has no size"))?;
            if size == 0 {
                // trailers, then the empty line
                while !read_line(r, &mut budget)?.is_empty() {}
                return Ok(total);
            }
            if total.saturating_add(size) > max {
                return Err(too_big());
            }
            total += copy_exact(r, size, &mut buf, sink)?;
            read_line(r, &mut budget)?;
        }
    }
    match head.length() {
        Some(n) if n > max => Err(too_big()),
        Some(n) => copy_exact(r, n, &mut buf, sink),
        None if head.status == 204 || head.status == 304 || head.status == 101 => Ok(0),
        None => {
            // read to the end: the server closes after the answer
            let mut limited = r.take(max.saturating_add(1));
            loop {
                let n = limited.read(&mut buf)?;
                if n == 0 {
                    return Ok(total);
                }
                total += n as u64;
                if total > max {
                    return Err(too_big());
                }
                sink(&buf[..n])?;
            }
        }
    }
}

/// The port's refusal as an [`Error`]: the port's own code in `detail.portCode` (and `retryAfter` for 429).
fn port_error(status: u16, retry_after: Option<u64>, body: &[u8]) -> Error {
    let parsed: Option<ErrorBody> = serde_json::from_slice(body).ok();
    let (code, message, detail) = match parsed {
        Some(b) => (b.code, b.error, b.detail),
        None => (String::new(), format!("the server answered HTTP {status}"), None),
    };
    let ec = match code.as_str() {
        proto::code::AUTH_REQUIRED | proto::code::AUTH_FAILED => ErrorCode::AuthFailed,
        proto::code::FORBIDDEN => ErrorCode::Permission,
        proto::code::NOT_FOUND | proto::code::UNKNOWN_OP => ErrorCode::NotFound,
        proto::code::CONFLICT => ErrorCode::Conflict,
        proto::code::REFUSED | proto::code::DISK_FULL => ErrorCode::Refused,
        proto::code::OP_FAILED => ErrorCode::OpFailed,
        proto::code::BAD_REQUEST | proto::code::INVALID_ARGUMENT | proto::code::LENGTH_REQUIRED | proto::code::TOO_LARGE | proto::code::RANGE => {
            ErrorCode::InvalidArgument
        }
        proto::code::HASH_MISMATCH => ErrorCode::HashMismatch,
        proto::code::RATE_LIMITED | proto::code::BUSY | proto::code::FULL => ErrorCode::Busy,
        proto::code::GAME_DOWN | proto::code::SHUTTING_DOWN => ErrorCode::AdminUnavailable,
        proto::code::TIMEOUT => ErrorCode::Timeout,
        proto::code::METHOD => ErrorCode::Unsupported,
        _ => match status {
            401 => ErrorCode::AuthFailed,
            403 => ErrorCode::Permission,
            404 => ErrorCode::NotFound,
            409 => ErrorCode::Conflict,
            429 => ErrorCode::Busy,
            503 => ErrorCode::AdminUnavailable,
            507 => ErrorCode::Refused,
            _ => ErrorCode::Internal,
        },
    };
    let mut d = match detail {
        Some(serde_json::Value::Object(m)) => m,
        Some(other) => serde_json::Map::from_iter([("detail".to_string(), other)]),
        None => serde_json::Map::new(),
    };
    d.insert("portCode".into(), serde_json::Value::String(if code.is_empty() { format!("http_{status}") } else { code }));
    d.insert("status".into(), status.into());
    if let Some(s) = retry_after {
        d.entry("retryAfter").or_insert(s.into());
    }
    Error::new(ec, message).with_detail(serde_json::Value::Object(d))
}

/// Was this the session ending (idle, its age, a daemon restart): sign in again and retry. Not a transfer the port
/// stopped on the way because its login or session went (`detail.upload`, `detail.download`): the file is not sent
/// again on its own, the page says what happened.
pub fn session_gone(e: &Error) -> bool {
    e.code == ErrorCode::AuthFailed
        && port_code_of(e) == Some(proto::code::AUTH_REQUIRED)
        && !e.detail.as_ref().is_some_and(|d| d.get("upload").is_some() || d.get("download").is_some())
}

/// A path part for a URL: unreserved characters stay, the rest is %XX.
fn pct(segment: &str) -> String {
    let mut s = String::with_capacity(segment.len());
    for b in segment.bytes() {
        if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.' | b'_' | b'~') {
            s.push(b as char);
        } else {
            s.push_str(&format!("%{b:02X}"));
        }
    }
    s
}

// ------------------------------------------------------------------------------------------------- probe

/// What the first contact shows the user: the key's pin and the port's state (`/v1/health`: nothing else is public).
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Probe {
    pub address: String,
    pub pin: String,
    pub state: proto::HostState,
    /// The pin given as `known` (the record's), when the server's differs from it: its key changed.
    pub changed: Option<String>,
}

/// Connects without a pin (any key), reads `/v1/health`, and says the pin. `known`: the pin kept for this server, to
/// say whether it changed. Sends nothing secret.
pub fn probe(t: &Target, known: Option<&str>) -> Result<Probe> {
    let places = ServerPlaces::of(t);
    again_if_dropped(|| {
        let mut c = connect(t, &places, None)?;
        let health = read_health(t, &mut c)?;
        Ok(Probe { address: t.authority(), changed: known.filter(|k| *k != c.pin).map(String::from), pin: c.pin, state: health.state })
    })
}

/// The port's state for the servers list, without signing in: `/v1/health` over a connection to the pinned key only
/// (a changed key fails in the handshake with `consent_required`, as a sign-in would), with short timeouts. Sends
/// nothing secret.
pub fn health(t: &Target, pin: &str) -> Result<proto::HostState> {
    let places = ServerPlaces::of(t);
    again_if_dropped(|| {
        let mut c = connect_within(t, &places, Some(pin), HEALTH_TIMEOUT, HEALTH_TIMEOUT)?;
        Ok(read_health(t, &mut c)?.state)
    })
}

fn read_health(t: &Target, c: &mut Conn) -> Result<Health> {
    let head = format!("GET {} HTTP/1.1\r\nHost: {}\r\nConnection: close\r\n\r\n", path::HEALTH, t.authority());
    let h = c.exchange(&head, &mut |_| Ok(()))?;
    let body = read_body(&mut c.io, &h, 64 * 1024)?;
    if h.status != 200 {
        return Err(port_error(h.status, None, &body));
    }
    let health: Health = serde_json::from_slice(&body)
        .map_err(|_| Error::new(ErrorCode::Unsupported, format!("{} answered, but not as a Kiln control port", t.authority()))
            .with_detail(serde_json::json!({"portCode": "unsupported"})))?;
    if health.proto != proto::PROTO {
        return Err(Error::new(ErrorCode::Unsupported, format!("the server speaks {}, this launcher {}", health.proto, proto::PROTO))
            .with_detail(serde_json::json!({"portCode": "unsupported"})));
    }
    Ok(health)
}

// ------------------------------------------------------------------------------------------------- the client

/// A good sign-in.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Login {
    pub pin: String,
    pub user: String,
    pub role: Role,
    /// The salt and KDF the server used (kept in the record).
    pub salt: String,
    pub kdf: Kdf,
    pub expires_at: String,
}

/// Progress of a transfer: bytes done, bytes in all.
pub type OnProgress<'a> = &'a mut dyn FnMut(u64, u64);

/// A signed-in client of one control port. Methods take `&self`; one keep-alive connection is reused for ops (a call
/// that finds it busy opens its own), uploads, downloads and the WebSocket get their own; at most [`MAX_CONNS`] to the
/// server are open at once, and [`MAX_FRESH`] not signed in yet, with every other client of the same server.
pub struct Client {
    target: Target,
    pin: String,
    session: Mutex<Option<String>>,
    login: Mutex<Option<Login>>,
    conn: Mutex<Option<Conn>>,
    places: Arc<ServerPlaces>,
}

impl std::fmt::Debug for Client {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Client").field("target", &self.target).field("pin", &self.pin).finish_non_exhaustive()
    }
}

impl Client {
    /// A client for the server whose key has `pin` (the record's, or the one the user saw at first contact).
    pub fn new(target: Target, pin: &str) -> Client {
        let places = ServerPlaces::of(&target);
        Client { target, pin: pin.to_string(), session: Mutex::new(None), login: Mutex::new(None), conn: Mutex::new(None), places }
    }

    pub fn target(&self) -> &Target {
        &self.target
    }

    pub fn pin(&self) -> &str {
        &self.pin
    }

    /// The last good sign-in (None before one).
    pub fn signed_in(&self) -> Option<Login> {
        self.login.lock().unwrap().clone()
    }

    /// The connections to this server open now, all and not signed in yet (tests).
    #[cfg(test)]
    fn open_conns(&self) -> usize {
        self.places.all.open()
    }
    #[cfg(test)]
    fn fresh_conns(&self) -> usize {
        self.places.fresh.open()
    }

    /// A new connection to the pinned key, in one of the server's [`MAX_CONNS`] places and [`MAX_FRESH`] fresh ones
    /// (waiting for them).
    fn open(&self) -> Result<Conn> {
        connect(&self.target, &self.places, Some(&self.pin))
    }

    /// Signs in (section 3) on a fresh connection: the pin first (a changed key stops here, before any login
    /// message), then start; the client's floor (channel binding, KDF, salt) before any Argon2id; the proof bound
    /// to this connection; the server's signature checked before the session is used. A connection the server closed
    /// before it answered (under load it lets ones go that have not signed in) starts the login over on a new one.
    pub fn login(&self, user: &str, password: &str) -> Result<Login> {
        // the port answers 400 to a name no login can have: say it here, before a connection
        if !proto::valid_user_name(user) {
            return Err(Error::invalid(format!("{user:?} is not a login name (1 to 64 of A-Z, a-z, 0-9, '.', '_' and '-', not starting with '.' or '-')")));
        }
        again_if_dropped(|| self.login_once(user, password))
    }

    /// [`Client::login`] with a kept password, one that worked before: a refusal is tried once more before it counts as
    /// a wrong password, since a port under load drops its oldest waiting login and answers that one's finish
    /// `auth_failed`, as it does a wrong password (control-port.md section 3). A password just typed is not tried twice
    /// (a typo would count two failures toward the port's wait), nor is a refusal that already says to wait.
    pub fn login_kept(&self, user: &str, password: &str) -> Result<Login> {
        match self.login(user, password) {
            Err(e) if e.code == ErrorCode::AuthFailed && !e.detail.as_ref().is_some_and(|d| d.get("retryAfter").is_some()) => self.login(user, password),
            r => r,
        }
    }

    fn login_once(&self, user: &str, password: &str) -> Result<Login> {
        let mut c = self.open()?;
        let cb = c.exporter()?;
        let (cl, start) = ClientLogin::new(user, password)?;
        let ch: LoginChallenge = self.post_on(&mut c, path::LOGIN_START, &start, None)?;
        let (finish, proof) = cl.finish(&ch, &cb)?;
        let ok: LoginOk = self.post_on(&mut c, path::LOGIN_FINISH, &finish, None)?;
        proof.verify(&ok)?;
        if ok.user != user || !ok.session.starts_with(proto::SESSION_PREFIX) {
            return Err(Error::new(ErrorCode::AuthFailed, "the server's sign-in answer is not for this login"));
        }
        // the port signs in the connection a login finished on
        c.signed();
        let login = Login { pin: c.pin.clone(), user: ok.user, role: ok.role, salt: proof.salt.clone(), kdf: proof.kdf.clone(), expires_at: ok.expires_at };
        *self.session.lock().unwrap() = Some(ok.session);
        *self.login.lock().unwrap() = Some(login.clone());
        *self.conn.lock().unwrap() = (!c.closing).then_some(c);
        Ok(login)
    }

    /// Ends the session on the server (best effort) and forgets it here.
    pub fn logout(&self) {
        if self.session.lock().unwrap().is_some() {
            let _ = self.post::<serde_json::Value>(path::LOGOUT, &serde_json::json!({}));
        }
        *self.session.lock().unwrap() = None;
        *self.login.lock().unwrap() = None;
        *self.conn.lock().unwrap() = None;
    }

    fn bearer(&self) -> Result<String> {
        self.session
            .lock()
            .unwrap()
            .clone()
            .ok_or_else(|| Error::new(ErrorCode::AuthFailed, "not signed in").with_detail(serde_json::json!({"portCode": proto::code::AUTH_REQUIRED})))
    }

    /// POST a JSON body on `c` and read a JSON answer (`bearer`: the session, or none for the login).
    fn post_on<B: Serialize, T: DeserializeOwned>(&self, c: &mut Conn, p: &str, body: &B, bearer: Option<&str>) -> Result<T> {
        let json = serde_json::to_vec(body)?;
        let auth = bearer.map(|b| format!("Authorization: Bearer {b}\r\n")).unwrap_or_default();
        let head = format!(
            "POST {p} HTTP/1.1\r\nHost: {}\r\n{auth}Content-Type: application/json\r\nContent-Length: {}\r\n\r\n",
            self.target.authority(),
            json.len()
        );
        let h = c.exchange(&head, &mut |w| {
            w.write_all(&json)
                .map_err(|e| Error::new(ErrorCode::Network, format!("sending to the server: {e}")).with_detail(serde_json::json!({"portCode": "closed"})))
        })?;
        let answer = read_body(&mut c.io, &h, MAX_ANSWER)?;
        c.last = Instant::now();
        if h.closes() {
            c.closing = true;
        }
        // a request with the session that the port did not turn away (signed out, or no place for it, which closes the
        // connection) signed the connection in; one that closes goes with its place anyway
        if bearer.is_some() && h.status != 401 && !c.closing {
            c.signed();
        }
        if !(200..300).contains(&h.status) {
            return Err(h.refusal(&answer));
        }
        serde_json::from_slice(&answer).map_err(|e| Error::new(ErrorCode::Parse, format!("the server's answer to {p}: {e}")))
    }

    /// POST on the kept connection, opening a new one when there is none or the kept one was closed by the server
    /// while idle (only then, and only before any answer came: a request is never sent twice after an answer began).
    /// A new connection the server closed before it answered (under load it lets ones go that have not signed in yet)
    /// is tried again after a short wait ([`DROP_RETRY`]), as is one it had no place to sign in ([`FULL_RETRY`]); a
    /// `busy` that keeps the connection goes again on it ([`BUSY_RETRY`]).
    fn post<T: DeserializeOwned>(&self, p: &str, body: &serde_json::Value) -> Result<T> {
        let bearer = self.bearer()?;
        again_if_dropped(|| self.post_once(p, body, &bearer))
    }

    /// [`Client::post_on`], sent again on the same connection after each of [`BUSY_RETRY`]'s waits while the port
    /// answers `busy` and keeps the connection open: it did nothing with the request (control-port.md section 2.1).
    fn post_on_busy<T: DeserializeOwned>(&self, c: &mut Conn, p: &str, body: &serde_json::Value, bearer: &str) -> Result<T> {
        let mut waits = BUSY_RETRY.iter();
        loop {
            match self.post_on(c, p, body, Some(bearer)) {
                Err(e) if busy(&e) && !c.closing => match waits.next() {
                    Some(w) => std::thread::sleep(*w),
                    None => return Err(e),
                },
                r => return r,
            }
        }
    }

    fn post_once<T: DeserializeOwned>(&self, p: &str, body: &serde_json::Value, bearer: &str) -> Result<T> {
        // the kept connection is busy with another call: this one gets its own
        let Ok(mut slot) = self.conn.try_lock() else {
            let mut c = self.open()?;
            return self.post_on_busy(&mut c, p, body, bearer);
        };
        for attempt in 0..2 {
            // one idle past the daemon's own wait is about to be closed by it: a fresh one instead
            let mut c = match slot.take().filter(|c| c.last.elapsed() < KEEP_IDLE) {
                Some(c) => c,
                None => self.open()?,
            };
            let reused = c.used;
            match self.post_on_busy(&mut c, p, body, bearer) {
                Ok(v) => {
                    if !c.closing {
                        *slot = Some(c);
                    }
                    return Ok(v);
                }
                Err(e) if attempt == 0 && reused && stale(&e) => continue,
                Err(e) => {
                    // a refusal (its answer read whole) keeps the connection, unless the server closes it; a broken
                    // one is dropped
                    if !c.closing && e.detail.as_ref().is_some_and(|d| d.get("status").is_some()) {
                        *slot = Some(c);
                    }
                    return Err(e);
                }
            }
        }
        unreachable!("the second attempt returns")
    }

    /// An op (`host.*` or a relayed Kiln.Admin op): its `data`.
    pub fn op(&self, name: &str, args: serde_json::Value) -> Result<serde_json::Value> {
        if name.is_empty() || name.contains('/') || name.len() > 128 {
            return Err(Error::invalid(format!("{name:?} is not an op name")));
        }
        let args = if args.is_null() { serde_json::json!({}) } else { args };
        let answer: serde_json::Value = self.post(&format!("{}{}", path::OP_PREFIX, pct(name)), &args)?;
        // a refusal always comes with its status; one that came as 200 is still a refusal, never empty data
        if answer.get("ok").and_then(|v| v.as_bool()) == Some(false) {
            return Err(port_error(500, None, &serde_json::to_vec(&answer).unwrap_or_default()));
        }
        Ok(answer.get("data").cloned().unwrap_or(serde_json::Value::Null))
    }

    /// `PUT /v1/upload` of a file, streamed from disk with its SHA-256 (read once first): the upload's id for an op.
    /// It asks `Expect: 100-continue`, so a refusal (no room, too large, not allowed, signed out) comes before any byte
    /// of the file goes out; a server that says nothing within a moment gets the file anyway.
    pub fn upload(&self, file: &Path, progress: OnProgress<'_>) -> Result<UploadOk> {
        let bearer = self.bearer()?;
        let total = std::fs::metadata(file).map_err(crate::util::io_at(file, "reading"))?.len();
        let (sha, _) = crate::hash::sha256_file(file)?;
        let mut f = std::fs::File::open(file).map_err(crate::util::io_at(file, "reading"))?;
        let head = format!(
            "PUT {} HTTP/1.1\r\nHost: {}\r\nAuthorization: Bearer {bearer}\r\nContent-Type: application/octet-stream\r\nContent-Length: {total}\r\n{}: {sha}\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n",
            path::UPLOAD,
            self.target.authority(),
            proto::SHA256_HEADER
        );
        progress(0, total);
        let net = |e: std::io::Error| Error::new(ErrorCode::Network, format!("sending {}: {e}", file.display())).with_detail(serde_json::json!({"portCode": "network"}));
        // the head, then the go-ahead (100) or the answer instead of it; a connection the server let go before that
        // (under load, one not signed in yet) is opened again
        let (mut c, first) = again_if_dropped(|| {
            let mut c = self.open()?;
            c.used = true;
            c.tls().write_all(head.as_bytes()).and_then(|()| c.tls().flush()).map_err(|e| {
                Error::new(ErrorCode::Network, format!("sending {}: {e}", file.display())).with_detail(serde_json::json!({"portCode": "closed"}))
            })?;
            c.tls().sock.set_read_timeout(Some(CONTINUE_WAIT))?;
            let first = read_head(&mut c.io);
            c.tls().sock.set_read_timeout(Some(IO_TIMEOUT))?;
            match first {
                Err(e) if stale(&e) => Err(e),
                // a refusal before the file: nothing of it went out. `full` (no place to sign it in) goes again on a
                // new connection after a wait; `busy` (this uploader's 64 uploads waiting for an op, which only an op
                // or their expiry ends) stands. Every refusal of an upload closes (the port does not read its body)
                Ok(h) if h.status == 503 => {
                    let body = read_body(&mut c.io, &h, 64 * 1024)?;
                    Err(h.refusal(&body))
                }
                first => Ok((c, first)),
            }
        })?;
        let mut began = false;
        let h = match first {
            Ok(h) if h.status != 100 => h,
            Err(e) if e.code != ErrorCode::Timeout => return Err(e),
            go => {
                // the go-ahead comes once the port read the session: the connection is signed in (with no answer in
                // time the file goes anyway, and the connection keeps its fresh place until the answer)
                if go.is_ok() {
                    c.signed();
                }
                began = true;
                let mut buf = vec![0u8; UPLOAD_CHUNK];
                let mut sent = 0u64;
                let mut body = || -> Result<()> {
                    while sent < total {
                        let n = f.read(&mut buf)?;
                        if n == 0 {
                            return Err(Error::new(ErrorCode::Io, format!("{} got shorter while it was sent", file.display())));
                        }
                        c.tls().write_all(&buf[..n]).map_err(net)?;
                        sent += n as u64;
                        progress(sent.min(total), total);
                    }
                    c.tls().flush().map_err(net)
                };
                match body() {
                    // the server may have answered (a refusal) and closed before the file was all sent; with no answer
                    // to read, the upload broke off on the way
                    Err(e) if e.code == ErrorCode::Network => read_final_head(&mut c.io).map_err(|_| detail_with(e, "upload", "broke"))?,
                    Err(e) => return Err(e),
                    Ok(()) => read_final_head(&mut c.io)?,
                }
            }
        };
        let answer = read_body(&mut c.io, &h, MAX_ANSWER)?;
        if !(200..300).contains(&h.status) {
            let e = h.refusal(&answer);
            // refused while the file was going out, said in plain words on the page: too slow (under 16 KiB a minute) or
            // broken off (`upload: broke`); its login or token removed, or its session ended (401 "signed out", the
            // port kept nothing: `upload: signedOut`, not sent again on its own, [`session_gone`])
            return Err(match (began, h.status) {
                (true, 400) => detail_with(e, "upload", "broke"),
                (true, 401) => detail_with(e, "upload", "signedOut"),
                _ => e,
            });
        }
        let ok: UploadOk = serde_json::from_slice(&answer).map_err(|e| Error::new(ErrorCode::Parse, format!("the upload's answer: {e}")))?;
        if !ok.sha256.eq_ignore_ascii_case(&sha) || ok.bytes != total {
            return Err(Error::new(ErrorCode::HashMismatch, "the server kept other bytes than were sent"));
        }
        Ok(ok)
    }

    /// `GET /v1/download/<area>/<path>` into `dest`: written to `<dest>.part` first and resumed from it with `Range`
    /// (a `.part` the server can't continue starts over), renamed when complete. The bytes written.
    pub fn download(&self, area: proto::Area, rel: &str, dest: &Path, progress: OnProgress<'_>) -> Result<u64> {
        let bearer = self.bearer()?;
        if rel.is_empty() || rel.split('/').any(|s| s.is_empty() || s == "." || s == "..") || rel.contains('\\') {
            return Err(Error::invalid(format!("{rel:?} is not a file in the {} area", area.as_str())));
        }
        let url = format!("{}{}/{}", path::DOWNLOAD_PREFIX, area.as_str(), rel.split('/').map(pct).collect::<Vec<_>>().join("/"));
        let part = crate::util::with_suffix(dest, ".part");
        if let Some(d) = dest.parent() {
            std::fs::create_dir_all(d).map_err(crate::util::io_at(d, "creating"))?;
        }
        for _ in 0..2 {
            let have = std::fs::metadata(&part).map(|m| m.len()).unwrap_or(0);
            let range = if have > 0 { format!("Range: bytes={have}-\r\n") } else { String::new() };
            let head = format!("GET {url} HTTP/1.1\r\nHost: {}\r\nAuthorization: Bearer {bearer}\r\n{range}Connection: close\r\n\r\n", self.target.authority());
            // a connection the server let go before it answered (under load), or had no place to sign in (`full`), is
            // opened again
            let (mut c, h) = again_if_dropped(|| {
                let mut c = self.open()?;
                let h = c.exchange(&head, &mut |_| Ok(()))?;
                if h.status == 503 {
                    let body = read_body(&mut c.io, &h, 64 * 1024)?;
                    return Err(h.refusal(&body));
                }
                Ok((c, h))
            })?;
            if h.status == 416 && have > 0 {
                // the file changed (or the part is complete but was never renamed): start over
                let _ = read_body(&mut c.io, &h, 64 * 1024);
                std::fs::remove_file(&part).map_err(crate::util::io_at(&part, "deleting"))?;
                continue;
            }
            if h.status != 200 && h.status != 206 {
                let body = read_body(&mut c.io, &h, 1024 * 1024)?;
                return Err(h.refusal(&body));
            }
            c.signed();
            let (start, total) = if h.status == 206 {
                let (start, total) = content_range(h.get("content-range"))?;
                if start != have {
                    // resumed at another byte than asked: the kept part is not trusted, the file starts over
                    std::fs::remove_file(&part).map_err(crate::util::io_at(&part, "deleting"))?;
                    continue;
                }
                (start, total)
            } else {
                (0, h.length().unwrap_or(0))
            };
            let mut out = std::fs::OpenOptions::new()
                .create(true)
                .write(true)
                .append(start > 0)
                .truncate(start == 0)
                .open(&part)
                .map_err(crate::util::io_at(&part, "writing"))?;
            let mut done = start;
            progress(done, total);
            // a write to this PC's disk that fails is said as itself; anything else that stops the body is the download
            // cut on the way (the port cuts a download within a second of its login or token going, control-port.md
            // section 3): what came stays in the part file, and the page says to try again to resume it
            let mut here = None;
            let got = stream_body(&mut c.io, &h, u64::MAX, &mut |b| {
                out.write_all(b).map_err(|e| {
                    here = Some(crate::util::io_at(&part, "writing")(e));
                    Error::new(ErrorCode::Io, "writing")
                })?;
                done += b.len() as u64;
                progress(done, total.max(done));
                Ok(())
            });
            let got = match (got, here) {
                (_, Some(e)) => return Err(e),
                (Err(e), None) => return Err(cut(done, total, &e.message)),
                (Ok(n), None) => n,
            };
            out.sync_all().map_err(crate::util::io_at(&part, "writing"))?;
            drop(out);
            let size = start + got;
            if total > 0 && size != total {
                return Err(cut(size, total, "the answer ended early"));
            }
            std::fs::rename(&part, dest).map_err(crate::util::io_at(dest, "writing"))?;
            return Ok(size);
        }
        Err(Error::new(ErrorCode::Network, "the server would not resume the download"))
    }

    /// Opens the KAP WebSocket (section 2.3) on its own connection and reads `hello` and `ready`. A connection the
    /// server let go before it answered, or had no place to sign in, is opened again after a wait.
    pub fn open_kap(&self) -> Result<KapSocket> {
        let bearer = self.bearer()?;
        again_if_dropped(|| self.open_kap_once(&bearer))
    }

    fn open_kap_once(&self, bearer: &str) -> Result<KapSocket> {
        use tungstenite::client::IntoClientRequest;
        let mut c = self.open()?;
        let (place, fresh) = (c.place.take(), c.fresh.take());
        let tls = c.io.into_inner();
        let mut req = format!("wss://{}{}", self.target.authority(), path::KAP)
            .into_client_request()
            .map_err(|e| Error::new(ErrorCode::Internal, format!("WebSocket request: {e}")))?;
        req.headers_mut().insert(
            "authorization",
            format!("Bearer {bearer}").parse().map_err(|_| Error::new(ErrorCode::Internal, "the session is not a header value"))?,
        );
        let cfg = tungstenite::protocol::WebSocketConfig::default().max_message_size(Some(MAX_WS_MESSAGE)).max_frame_size(Some(MAX_WS_MESSAGE));
        let deadline = Instant::now() + IO_TIMEOUT;
        let mut attempt = tungstenite::client::client_with_config(req, tls, Some(cfg));
        let mut ws = loop {
            match attempt {
                Ok((ws, _)) => break ws,
                Err(tungstenite::HandshakeError::Interrupted(mid)) if Instant::now() < deadline => attempt = mid.handshake(),
                Err(tungstenite::HandshakeError::Interrupted(_)) => return Err(Error::new(ErrorCode::Timeout, "the WebSocket did not open")),
                Err(tungstenite::HandshakeError::Failure(tungstenite::Error::Http(resp))) => {
                    // `full` (no place to sign it in) is opened again after a wait by the caller ([`again_if_dropped`])
                    let retry = resp.headers().get("retry-after").and_then(|v| v.to_str().ok()).and_then(|v| v.trim().parse().ok());
                    return Err(port_error(resp.status().as_u16(), retry, resp.body().as_deref().unwrap_or(&[])));
                }
                Err(tungstenite::HandshakeError::Failure(e)) => return Err(Error::new(ErrorCode::Network, format!("WebSocket: {e}"))),
            }
        };
        // 101: the port read the session and signed the connection in
        drop(fresh);
        let hello: WsHello = read_json_message(&mut ws, "hello")?;
        if hello.proto != proto::KAP_PROTO {
            return Err(Error::new(ErrorCode::Unsupported, format!("the server speaks {}, this launcher {}", hello.proto, proto::KAP_PROTO)));
        }
        let ready: WsReady = read_json_message(&mut ws, "ready")?;
        Ok(KapSocket { ws, hello, ready, place })
    }
}

/// `e` with one more field in its detail.
fn detail_with(mut e: Error, key: &str, value: impl Into<serde_json::Value>) -> Error {
    let mut d = match e.detail.take() {
        Some(serde_json::Value::Object(m)) => m,
        Some(other) => serde_json::Map::from_iter([("detail".to_string(), other)]),
        None => serde_json::Map::new(),
    };
    d.insert(key.into(), value.into());
    e.detail = Some(serde_json::Value::Object(d));
    e
}

/// A download that stopped on the way at `at` of `total` bytes (`why`: what the connection said): `download: cut` lets
/// the page say it in plain words. Nothing tries it again on its own; the next try resumes from the part file.
fn cut(at: u64, total: u64, why: &str) -> Error {
    let of = if total > 0 { format!(" of {total}") } else { String::new() };
    Error::new(ErrorCode::Network, format!("the download stopped at {at}{of} bytes ({why}); what came is kept: try again to resume it"))
        .with_detail(serde_json::json!({"download": "cut", "at": at, "total": total}))
}

/// A connection the server closed before any answer: a kept-alive one it let go while idle, or a new one it let go
/// before it signed in (under load, control-port.md section 3). It did nothing with the request.
fn stale(e: &Error) -> bool {
    e.code == ErrorCode::Network && e.detail.as_ref().and_then(|d| d.get("portCode")).and_then(|c| c.as_str()) == Some("closed")
}

/// `bytes <start>-<end>/<total>`.
fn content_range(v: Option<&str>) -> Result<(u64, u64)> {
    let bad = || Error::new(ErrorCode::Parse, "the server's Content-Range is not bytes start-end/total");
    let v = v.ok_or_else(bad)?.trim();
    let rest = v.strip_prefix("bytes ").ok_or_else(bad)?;
    let (range, total) = rest.split_once('/').ok_or_else(bad)?;
    let (start, _) = range.split_once('-').ok_or_else(bad)?;
    Ok((start.trim().parse().map_err(|_| bad())?, total.trim().parse().map_err(|_| bad())?))
}

fn read_json_message<T: DeserializeOwned>(ws: &mut KapWs, what: &str) -> Result<T> {
    loop {
        match ws.read() {
            Ok(tungstenite::Message::Text(t)) => {
                // a refusal instead of the frame: `error{code, message}`
                let v: serde_json::Value = serde_json::from_str(t.as_str()).map_err(|e| Error::new(ErrorCode::Parse, format!("KAP {what}: {e}")))?;
                if v.get("t").and_then(|t| t.as_str()) == Some("error") {
                    let msg = v.get("message").and_then(|m| m.as_str()).unwrap_or("refused").to_string();
                    return Err(Error::new(ErrorCode::Refused, format!("KAP: {msg}")).with_detail(serde_json::json!({"kapCode": v.get("code")})));
                }
                return serde_json::from_value(v).map_err(|e| Error::new(ErrorCode::Parse, format!("KAP: expected {what}: {e}")));
            }
            Ok(tungstenite::Message::Close(f)) => {
                let why = f.map(|f| format!("{} {}", u16::from(f.code), f.reason.as_str())).unwrap_or_default();
                return Err(Error::new(ErrorCode::AdminUnavailable, format!("the server closed the WebSocket before {what} ({why})")));
            }
            Ok(_) => continue,
            Err(e) => return Err(Error::new(ErrorCode::Network, format!("KAP {what}: {e}"))),
        }
    }
}

/// An open KAP WebSocket after its opening frames.
pub struct KapSocket {
    pub ws: KapWs,
    pub hello: WsHello,
    pub ready: WsReady,
    /// The socket's place among its client's connections: whoever owns the socket keeps it until the socket ends.
    pub place: Option<ConnPlace>,
}

impl KapSocket {
    /// The TCP socket under it (read timeouts for the I/O thread).
    pub fn tcp(&self) -> &TcpStream {
        &self.ws.get_ref().sock
    }
}

/// The file `host.mods_add` takes for a Library entry: a plugin's DLL, a packaged mod's `.kiln`, else the entry's
/// folder zipped into `tmp` with the mod id as its one top folder (links are not followed).
#[cfg(feature = "zip")]
pub fn library_upload(dirs: &crate::paths::DataDirs, r: &crate::library::LibraryRef, tmp: &Path) -> Result<std::path::PathBuf> {
    let path = crate::library::path_of(dirs, r)?;
    if r.kind == crate::manifest::ModKind::Plugin {
        return Ok(path);
    }
    let rec = crate::library::record(dirs, r)?;
    if let Some(name) = crate::mod_package::payload(&rec) {
        return Ok(path.join(name));
    }
    crate::server::instance::validate_name(&r.id).map_err(|_| Error::invalid(format!("{:?} is not a mod id a server folder can take", r.id)))?;
    let _asked = crate::give_way::ask(&dirs.root);
    let out = tmp.join(format!("{}.zip", r.id));
    let zerr = |e: zip::result::ZipError| Error::new(ErrorCode::Io, format!("packing {}: {e}", r.id));
    let f = std::fs::File::create(&out).map_err(crate::util::io_at(&out, "writing"))?;
    let mut w = zip::ZipWriter::new(std::io::BufWriter::new(f));
    let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated).large_file(true);
    let mut stack = vec![(path.clone(), r.id.clone())];
    while let Some((dir, prefix)) = stack.pop() {
        let mut items: Vec<_> = std::fs::read_dir(&dir).map_err(crate::util::io_at(&dir, "reading"))?.collect::<std::io::Result<_>>()?;
        items.sort_by_key(|e| e.file_name());
        for e in items {
            let ty = e.file_type()?;
            let name = e.file_name().to_string_lossy().into_owned();
            let zname = format!("{prefix}/{name}");
            if ty.is_dir() {
                w.add_directory(zname.as_str(), opts).map_err(zerr)?;
                stack.push((e.path(), zname));
            } else if ty.is_file() {
                w.start_file(zname.as_str(), opts).map_err(zerr)?;
                let mut src = std::fs::File::open(e.path()).map_err(crate::util::io_at(&e.path(), "reading"))?;
                std::io::copy(&mut src, &mut w)?;
            }
        }
    }
    w.finish().map_err(zerr)?.flush()?;
    Ok(out)
}

#[cfg(all(test, feature = "control-server"))]
mod tests;

#[cfg(all(test, feature = "zip"))]
mod pack_tests {
    use super::*;
    use crate::manifest::ModKind;

    fn temp(tag: &str) -> std::path::PathBuf {
        let d = std::env::temp_dir().join(format!("km-ctl-pack-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    /// A folder mod in the Library goes up as one zip whose one top folder is the mod id, with every file and empty
    /// folder, and nothing a link points at.
    #[test]
    fn a_library_folder_goes_up_as_a_zip_under_its_mod_id() {
        let root = temp("folder");
        let dirs = crate::paths::DataDirs::at(root.join("data"));
        let src = root.join("src/BigStacks");
        std::fs::create_dir_all(src.join("data/deep")).unwrap();
        std::fs::create_dir_all(src.join("empty")).unwrap();
        std::fs::write(src.join("mod.json"), r#"{"$schema":"https://bonsaibauer.github.io/shroudforge/schemas/mod.schema.json","schemaVersion":1,"id":"BigStacks","name":"BigStacks","version":"1.0.0","capabilities":["patch"]}"#).unwrap();
        std::fs::write(src.join("data/patch.json"), "{ \"v\": 1 }").unwrap();
        std::fs::write(src.join("data/deep/big.bin"), vec![7u8; 300_000]).unwrap();
        let r = crate::library::import(&dirs, &[src], &mut crate::task::NoProgress).unwrap();
        let r = r.imported.iter().chain(&r.existing).find(|x| x.kind == ModKind::ShroudForge).cloned().expect("imported");
        let entry = crate::library::path_of(&dirs, &r).unwrap();
        assert!(entry.join("data/deep/big.bin").is_file(), "the Library keeps the folder: {}", entry.display());
        #[cfg(unix)]
        {
            // a link in the entry (to a file outside it, and to a folder) is not followed into the zip
            std::fs::write(root.join("secret.txt"), "not for the server").unwrap();
            std::os::unix::fs::symlink(root.join("secret.txt"), entry.join("data/leak.txt")).unwrap();
            std::os::unix::fs::symlink(&root, entry.join("up")).unwrap();
        }
        let tmp = temp("folder-out");
        let zip_path = library_upload(&dirs, &r, &tmp).unwrap();
        assert_eq!(zip_path, tmp.join(format!("{}.zip", r.id)));
        let mut z = zip::ZipArchive::new(std::fs::File::open(&zip_path).unwrap()).unwrap();
        let names: Vec<String> = (0..z.len()).map(|i| z.by_index(i).unwrap().name().unwrap().to_string()).collect();
        let top = format!("{}/", r.id);
        assert!(names.iter().all(|n| n.starts_with(&top)), "one top folder, the mod id: {names:?}");
        for want in ["mod.json", "data/", "data/patch.json", "data/deep/", "data/deep/big.bin", "empty/"] {
            assert!(names.contains(&format!("{top}{want}")), "{want} in {names:?}");
        }
        assert!(!names.iter().any(|n| n.contains("leak") || n.contains("/up")), "links are not followed: {names:?}");
        let mut big = Vec::new();
        z.by_name(&format!("{top}data/deep/big.bin")).unwrap().read_to_end(&mut big).unwrap();
        assert_eq!(big, vec![7u8; 300_000]);
        let _ = std::fs::remove_dir_all(&root);
        let _ = std::fs::remove_dir_all(&tmp);
    }

    /// Greeneye's "Universal" zip (a copy of the game folder: its loader `dbgcore.dll`, the mod in `greeneye/<id>/`, a
    /// client-only Kiln settings mod) is taken apart by the Library, and its Greeneye entry goes up as `<id>.zip` with
    /// the mod in the one top folder `<id>/` and no loader: what the Docker image's sync places in `greeneye/<id>/`
    /// (docker/server/tests/test_mods_greeneye.py builds the same upload).
    #[test]
    fn a_greeneye_entry_from_a_universal_zip_goes_up_without_its_loader() {
        use std::io::Write;
        let root = temp("greeneye");
        let dirs = crate::paths::DataDirs::at(root.join("data"));
        let z = root.join("Deshrouded-1.0.7.zip");
        let mut w = zip::ZipWriter::new(std::fs::File::create(&z).unwrap());
        let files: [(&str, Vec<u8>); 6] = [
            ("dbgcore.dll", crate::pe::build_test_dll(&["MiniDumpWriteDump"], b"Greeneye Loader: mods in greeneye/")),
            ("README.txt", b"Copy dbgcore.dll and greeneye beside enshrouded_server.exe".to_vec()),
            ("greeneye/deshrouded/mod.json", br#"{"id":"deshrouded","name":"Deshrouded","version":"1.0.7","dll":"deshrouded.dll","side":"both","api":2}"#.to_vec()),
            ("greeneye/deshrouded/deshrouded.dll", crate::pe::build_test_dll(&["GreeneyeModStart"], b"")),
            ("greeneye/deshrouded/voice/song.wav", b"RIFF".to_vec()),
            ("kiln/mods/deshrouded-controls/kiln.mod.json", br#"{"id":"deshrouded-controls","name":"Deshrouded Controls","version":"1.0.7","side":"client"}"#.to_vec()),
        ];
        for (name, data) in &files {
            w.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
            w.write_all(data).unwrap();
        }
        w.finish().unwrap();
        let rep = crate::library::import(&dirs, &[z], &mut crate::task::NoProgress).unwrap();
        let r = rep.imported.iter().chain(&rep.existing).find(|x| x.kind == ModKind::Greeneye).cloned().unwrap_or_else(|| panic!("{rep:?}"));
        assert_eq!(r.id, "deshrouded");
        let tmp = temp("greeneye-out");
        let up = library_upload(&dirs, &r, &tmp).unwrap();
        assert_eq!(up, tmp.join("deshrouded.zip"));
        let mut z = zip::ZipArchive::new(std::fs::File::open(&up).unwrap()).unwrap();
        let names: Vec<String> = (0..z.len()).map(|i| z.by_index(i).unwrap().name().unwrap().to_string()).collect();
        for want in ["deshrouded/mod.json", "deshrouded/deshrouded.dll", "deshrouded/voice/song.wav"] {
            assert!(names.iter().any(|n| n == want), "{want} in {names:?}");
        }
        assert!(names.iter().all(|n| n.starts_with("deshrouded/") && !n.contains("dbgcore") && !n.contains("README")), "{names:?}");
        let _ = std::fs::remove_dir_all(&root);
        let _ = std::fs::remove_dir_all(&tmp);
    }

    /// A plugin goes up as its DLL as the Library keeps it (nothing packed).
    #[test]
    fn a_library_plugin_goes_up_as_its_dll() {
        let root = temp("plugin");
        let dirs = crate::paths::DataDirs::at(root.join("data"));
        let incoming = root.join("in");
        std::fs::create_dir_all(&incoming).unwrap();
        std::fs::write(incoming.join("my-plugin.dll"), crate::pe::build_test_dll(&["kiln_plugin_main"], b"")).unwrap();
        let rep = crate::library::import(&dirs, &[incoming.join("my-plugin.dll")], &mut crate::task::NoProgress).unwrap();
        let r = rep.imported.iter().chain(&rep.existing).find(|x| x.kind == ModKind::Plugin).cloned().unwrap_or_else(|| panic!("{rep:?}"));
        let tmp = temp("plugin-out");
        let up = library_upload(&dirs, &r, &tmp).unwrap();
        assert_eq!(up, crate::library::path_of(&dirs, &r).unwrap(), "the Library's own file, not a copy");
        assert!(std::fs::read_dir(&tmp).unwrap().next().is_none(), "nothing packed");
        let _ = std::fs::remove_dir_all(&root);
        let _ = std::fs::remove_dir_all(&tmp);
    }
}
