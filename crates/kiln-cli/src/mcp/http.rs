// SPDX-License-Identifier: MIT
//! `kiln mcp --http <addr>`: the hosted server (https://frostdev.io/kiln/mcp). rmcp's Streamable HTTP service, run
//! stateless (no sessions kept) with an SSE stream per POST, behind a small front: per-address rate limits, a cap on
//! requests at once, CORS, `<path>/health`, `<path>/data.zip` (the bundle it serves). Only the knowledge tools exist
//! here. It logs counts and errors once a minute, never a request's content or address.

use super::bundle::Bundle;
use super::handler::{Data, KilnMcp, Stats};
use anyhow::{Context, Result};
use bytes::Bytes;
use http_body_util::{BodyExt, Full, combinators::BoxBody};
use hyper::body::{Body, Frame, Incoming, SizeHint};
use hyper::{Method, Request, Response, StatusCode, header};
use hyper_util::rt::{TokioIo, TokioTimer};
use rmcp::transport::streamable_http_server::{StreamableHttpServerConfig, StreamableHttpService, session::local::LocalSessionManager};
use std::collections::HashMap;
use std::convert::Infallible;
use std::net::{IpAddr, SocketAddr};
use std::path::PathBuf;
use std::pin::Pin;
use std::sync::atomic::Ordering;
use std::sync::{Arc, Mutex};
use std::task::{Context as TaskContext, Poll};
use std::time::{Duration, Instant, SystemTime};
use tokio::sync::{OwnedSemaphorePermit, Semaphore};
use tokio_util::sync::CancellationToken;

pub type RespBody = BoxBody<Bytes, Infallible>;

#[derive(Debug, Clone)]
pub struct HttpOpts {
    pub addr: SocketAddr,
    /// Where MCP is served (`/mcp`; frostdev.io: `/kiln/mcp`).
    pub path: String,
    /// Host header values accepted (DNS rebinding); empty: the loopback names.
    pub allowed_hosts: Vec<String>,
    /// Count limits per `X-Real-IP` when the peer is loopback (nginx in front).
    pub trust_proxy: bool,
    /// Requests per minute per address.
    pub rate: u32,
    pub max_body: usize,
    /// Requests at once (all addresses).
    pub concurrent: usize,
    /// The bundle file to watch for a newer one (None: never reload).
    pub data_path: Option<PathBuf>,
}

impl Default for HttpOpts {
    fn default() -> Self {
        HttpOpts { addr: "127.0.0.1:8798".parse().unwrap(), path: "/mcp".into(), allowed_hosts: vec![], trust_proxy: false, rate: 120, max_body: 512 * 1024, concurrent: 32, data_path: None }
    }
}

/// A token bucket per address (IPv6 per /64): `rate` a minute, bursts up to half of it (at least 20).
pub struct Limiter {
    rate: f64,
    burst: f64,
    buckets: Mutex<HashMap<IpAddr, (f64, Instant)>>,
}

impl Limiter {
    pub fn new(per_minute: u32) -> Limiter {
        let rate = per_minute.max(1) as f64 / 60.0;
        Limiter { rate, burst: (per_minute as f64 / 2.0).max(20.0).min(per_minute.max(1) as f64), buckets: Mutex::new(HashMap::new()) }
    }

    fn key(ip: IpAddr) -> IpAddr {
        match ip {
            IpAddr::V6(v6) => {
                if let Some(v4) = v6.to_ipv4_mapped() {
                    return IpAddr::V4(v4);
                }
                let s = v6.segments();
                IpAddr::V6(std::net::Ipv6Addr::new(s[0], s[1], s[2], s[3], 0, 0, 0, 0))
            }
            v4 => v4,
        }
    }

    /// Takes `cost` tokens; Err(seconds to wait) when there are not enough.
    pub fn take(&self, ip: IpAddr, cost: f64) -> Result<(), u64> {
        let now = Instant::now();
        let mut m = self.buckets.lock().unwrap_or_else(|p| p.into_inner());
        if m.len() > 50_000 {
            let burst = self.burst;
            let rate = self.rate;
            m.retain(|_, (t, at)| *t + now.duration_since(*at).as_secs_f64() * rate < burst);
        }
        let e = m.entry(Self::key(ip)).or_insert((self.burst, now));
        e.0 = (e.0 + now.duration_since(e.1).as_secs_f64() * self.rate).min(self.burst);
        e.1 = now;
        if e.0 >= cost {
            e.0 -= cost;
            Ok(())
        } else {
            Err(((cost - e.0) / self.rate).ceil().max(1.0) as u64)
        }
    }
}

/// A response body that holds a concurrency permit until it is done (an SSE stream included).
struct Guarded {
    inner: RespBody,
    _permit: OwnedSemaphorePermit,
}

impl Body for Guarded {
    type Data = Bytes;
    type Error = Infallible;
    fn poll_frame(mut self: Pin<&mut Self>, cx: &mut TaskContext<'_>) -> Poll<Option<Result<Frame<Bytes>, Infallible>>> {
        Pin::new(&mut self.inner).poll_frame(cx)
    }
    fn is_end_stream(&self) -> bool {
        self.inner.is_end_stream()
    }
    fn size_hint(&self) -> SizeHint {
        self.inner.size_hint()
    }
}

fn full(status: StatusCode, ctype: &str, body: impl Into<Bytes>) -> Response<RespBody> {
    Response::builder().status(status).header(header::CONTENT_TYPE, ctype).body(Full::new(body.into()).boxed()).expect("response")
}

fn cors(mut r: Response<RespBody>) -> Response<RespBody> {
    let h = r.headers_mut();
    h.insert("access-control-allow-origin", header::HeaderValue::from_static("*"));
    h.insert("access-control-expose-headers", header::HeaderValue::from_static("Mcp-Session-Id, MCP-Protocol-Version, Retry-After"));
    h.insert("vary", header::HeaderValue::from_static("Origin"));
    r
}

fn preflight() -> Response<RespBody> {
    let mut r = Response::builder().status(StatusCode::NO_CONTENT).body(Full::new(Bytes::new()).boxed()).expect("response");
    let h = r.headers_mut();
    h.insert("access-control-allow-methods", header::HeaderValue::from_static("GET, POST, DELETE, OPTIONS"));
    h.insert("access-control-allow-headers", header::HeaderValue::from_static("Content-Type, Accept, Authorization, Mcp-Session-Id, MCP-Protocol-Version, Last-Event-ID"));
    h.insert("access-control-max-age", header::HeaderValue::from_static("86400"));
    cors(r)
}

/// The address limits count for: the peer, or nginx's X-Real-IP when the peer is loopback and `trust_proxy` is on.
pub fn client_ip(peer: IpAddr, headers: &hyper::HeaderMap, trust_proxy: bool) -> IpAddr {
    if trust_proxy && peer.is_loopback()
        && let Some(ip) = headers.get("x-real-ip").and_then(|v| v.to_str().ok()).and_then(|v| v.trim().parse().ok())
    {
        return ip;
    }
    peer
}

pub struct Front {
    pub opts: HttpOpts,
    pub data: Arc<Data>,
    pub stats: Arc<Stats>,
    pub limiter: Limiter,
    pub busy: Arc<Semaphore>,
    pub mcp: StreamableHttpService<KilnMcp, LocalSessionManager>,
}

impl Front {
    pub fn new(data: Arc<Data>, opts: HttpOpts, ct: CancellationToken) -> Arc<Front> {
        let stats = Arc::new(Stats::default());
        let hosts = if opts.allowed_hosts.is_empty() { vec!["localhost".to_string(), "127.0.0.1".into(), "::1".into(), "[::1]".into()] } else { opts.allowed_hosts.clone() };
        let config = StreamableHttpServerConfig::default()
            .with_legacy_session_mode(false)
            .with_json_response(false)
            .with_sse_keep_alive(Some(Duration::from_secs(15)))
            .with_allowed_hosts(hosts)
            .disable_allowed_origins()
            .with_max_request_body_bytes(opts.max_body)
            .with_cancellation_token(ct);
        let (d, s) = (data.clone(), stats.clone());
        let mcp = StreamableHttpService::new(move || Ok(KilnMcp { data: d.clone(), local: false, stats: Some(s.clone()) }), Arc::new(LocalSessionManager::default()), config);
        Arc::new(Front { limiter: Limiter::new(opts.rate), busy: Arc::new(Semaphore::new(opts.concurrent.max(1))), opts, data, stats, mcp })
    }

    pub async fn handle(self: Arc<Self>, req: Request<Incoming>, peer: IpAddr) -> Response<RespBody> {
        let path = req.uri().path().trim_end_matches('/').to_string();
        let base = self.opts.path.trim_end_matches('/').to_string();
        self.stats.requests.fetch_add(1, Ordering::Relaxed);
        let r = self.clone().route(req, peer, &path, &base).await;
        if r.status().is_client_error() || r.status().is_server_error() {
            self.stats.errors.fetch_add(1, Ordering::Relaxed);
        }
        r
    }

    async fn route(self: Arc<Self>, req: Request<Incoming>, peer: IpAddr, path: &str, base: &str) -> Response<RespBody> {
        let ip = client_ip(peer, req.headers(), self.opts.trust_proxy);
        if req.method() == Method::OPTIONS && (path == base || path.starts_with(&format!("{base}/"))) {
            return preflight();
        }
        if path == format!("{base}/health") || path == "/healthz" {
            let b = self.data.current();
            let v = serde_json::json!({"ok": true, "kiln": kiln_manage::version(), "bundle": b.meta.kiln, "modApi": b.meta.mod_api, "commit": b.meta.commit, "built": b.meta.built});
            return cors(full(StatusCode::OK, "application/json", v.to_string()));
        }
        if path == format!("{base}/data.zip") && req.method() == Method::GET {
            if let Err(wait) = self.limiter.take(ip, 10.0) {
                self.stats.limited.fetch_add(1, Ordering::Relaxed);
                return limited(wait);
            }
            let b = self.data.current();
            return match &b.zip {
                Some(z) => {
                    let mut r = full(StatusCode::OK, "application/zip", Bytes::from((**z).clone()));
                    let name = format!("attachment; filename=\"kiln-mcp-data-{}.zip\"", b.meta.kiln);
                    if let Ok(v) = header::HeaderValue::from_str(&name) {
                        r.headers_mut().insert(header::CONTENT_DISPOSITION, v);
                    }
                    cors(r)
                }
                None => cors(full(StatusCode::NOT_FOUND, "text/plain", "this server reads its data from a folder, not a zip")),
            };
        }
        if path != base {
            return full(StatusCode::NOT_FOUND, "text/plain", "not found: the MCP endpoint is at its own path");
        }
        if let Err(wait) = self.limiter.take(ip, 1.0) {
            self.stats.limited.fetch_add(1, Ordering::Relaxed);
            return limited(wait);
        }
        let Ok(permit) = self.busy.clone().try_acquire_owned() else {
            let mut r = full(StatusCode::SERVICE_UNAVAILABLE, "text/plain", "busy: try again in a few seconds");
            r.headers_mut().insert(header::RETRY_AFTER, header::HeaderValue::from_static("5"));
            return cors(r);
        };
        let resp = self.mcp.handle(req).await;
        let (parts, body) = resp.into_parts();
        cors(Response::from_parts(parts, Guarded { inner: body, _permit: permit }.boxed()))
    }
}

fn limited(wait: u64) -> Response<RespBody> {
    let mut r = full(StatusCode::TOO_MANY_REQUESTS, "text/plain", format!("too many requests from this address: wait {wait} s"));
    if let Ok(v) = header::HeaderValue::from_str(&wait.to_string()) {
        r.headers_mut().insert(header::RETRY_AFTER, v);
    }
    cors(r)
}

fn stamp(p: &PathBuf) -> Option<(SystemTime, u64)> {
    let m = std::fs::metadata(p).ok()?;
    Some((m.modified().ok()?, m.len()))
}

/// Serves until `ct` is cancelled. `ready` gets the bound address (tests bind port 0).
pub async fn serve(data: Arc<Data>, opts: HttpOpts, ct: CancellationToken, ready: Option<tokio::sync::oneshot::Sender<SocketAddr>>) -> Result<()> {
    let listener = tokio::net::TcpListener::bind(opts.addr).await.with_context(|| format!("binding {}", opts.addr))?;
    let addr = listener.local_addr()?;
    let front = Front::new(data.clone(), opts.clone(), ct.child_token());
    {
        let b = data.current();
        eprintln!("kiln mcp: serving http://{addr}{} (data: Kiln {}, mod API {}; knowledge tools only)", opts.path, b.meta.kiln, b.meta.mod_api);
    }
    if let Some(tx) = ready {
        let _ = tx.send(addr);
    }
    // counts once a minute; a newer bundle file
    {
        let (front, ct, path) = (front.clone(), ct.clone(), opts.data_path.clone());
        tokio::spawn(async move {
            let mut last = path.as_ref().and_then(stamp);
            // KILN_MCP_RELOAD_SECS: tests look sooner than once a minute
            let every = std::env::var("KILN_MCP_RELOAD_SECS").ok().and_then(|v| v.parse::<u64>().ok()).filter(|v| *v > 0).unwrap_or(60);
            let mut tick = tokio::time::interval(Duration::from_secs(every));
            tick.tick().await;
            loop {
                tokio::select! {
                    _ = ct.cancelled() => break,
                    _ = tick.tick() => {}
                }
                if let Some(line) = front.stats.take_line() {
                    eprintln!("{line}");
                }
                if let Some(p) = &path {
                    let now = stamp(p);
                    if now.is_some() && now != last {
                        let p2 = p.clone();
                        match tokio::task::spawn_blocking(move || Bundle::load(&p2)).await {
                            Ok(Ok(b)) => {
                                eprintln!("kiln mcp: data bundle Kiln {} (mod API {}) loaded", b.meta.kiln, b.meta.mod_api);
                                front.data.replace(b);
                                last = now;
                            }
                            Ok(Err(e)) => eprintln!("kiln mcp: the changed data bundle was not loaded (the old one stays): {e:#}"),
                            Err(e) => eprintln!("kiln mcp: loading the data bundle failed: {e}"),
                        }
                    }
                }
            }
        });
    }
    let conns = Arc::new(Semaphore::new(512));
    loop {
        let (stream, peer) = tokio::select! {
            _ = ct.cancelled() => break,
            r = listener.accept() => match r {
                Ok(x) => x,
                Err(e) => {
                    eprintln!("kiln mcp: accept: {e}");
                    tokio::time::sleep(Duration::from_millis(100)).await;
                    continue;
                }
            },
        };
        let Ok(permit) = conns.clone().try_acquire_owned() else {
            drop(stream);
            continue;
        };
        let front = front.clone();
        let ct = ct.clone();
        tokio::spawn(async move {
            let _permit = permit;
            let svc = hyper::service::service_fn(move |req| {
                let front = front.clone();
                async move { Ok::<_, Infallible>(front.handle(req, peer.ip()).await) }
            });
            let conn = hyper::server::conn::http1::Builder::new()
                .timer(TokioTimer::new())
                .header_read_timeout(Duration::from_secs(15))
                .keep_alive(true)
                .serve_connection(TokioIo::new(stream), svc);
            tokio::pin!(conn);
            tokio::select! {
                _ = conn.as_mut() => {}
                _ = ct.cancelled() => conn.as_mut().graceful_shutdown(),
            }
        });
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn limiter_refuses_over_the_burst_and_keys_v6_by_prefix() {
        let l = Limiter::new(60);
        let ip: IpAddr = "203.0.113.7".parse().unwrap();
        let mut ok = 0;
        for _ in 0..100 {
            if l.take(ip, 1.0).is_ok() {
                ok += 1;
            }
        }
        assert_eq!(ok, 30, "burst = half the rate");
        assert!(l.take(ip, 1.0).unwrap_err() >= 1);
        assert!(l.take("203.0.113.8".parse().unwrap(), 1.0).is_ok(), "another address has its own bucket");
        let a: IpAddr = "2001:db8:1:2::1".parse().unwrap();
        let b: IpAddr = "2001:db8:1:2::ffff".parse().unwrap();
        for _ in 0..30 {
            l.take(a, 1.0).unwrap();
        }
        assert!(l.take(b, 1.0).is_err(), "one /64 shares a bucket");
    }

    #[test]
    fn x_real_ip_counts_only_from_loopback_with_trust() {
        let mut h = hyper::HeaderMap::new();
        h.insert("x-real-ip", "198.51.100.4".parse().unwrap());
        let lo: IpAddr = "127.0.0.1".parse().unwrap();
        let far: IpAddr = "192.0.2.1".parse().unwrap();
        assert_eq!(client_ip(lo, &h, true), "198.51.100.4".parse::<IpAddr>().unwrap());
        assert_eq!(client_ip(lo, &h, false), lo);
        assert_eq!(client_ip(far, &h, true), far);
    }
}
