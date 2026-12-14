//! `GET /v1/kap`: KAP/1 frames over a WebSocket, one JSON frame per text message (control-port.md section 2.3,
//! admin-protocol.md section 12). The socket is already signed in (session or token), so the daemon sends `hello`
//! (`proto`, `kiln`, `admin`, `server`, `host{kind, game}`) and then `ready` (`session`, `ops`, `topics`, `limits`,
//! `restart`, `role`, `user`), with `ops` and `topics` filtered by role: the host's, plus Kiln.Admin's while the game
//! is up. Then `req`/`res`, `sub`/`unsub`/`push`, `ping`/`pong`, `bye`.
//!
//! When the game comes up or goes down (the [`super::Relay`]'s upstream changes), the daemon sends
//! `bye{reason: "game_up"|"game_down"}` and closes: clients reconnect and get the new `ready`. A session that ends
//! (logout, idle, a removed login or token) closes the socket with 4401.

use super::http::{Body, ConnInfo, HttpError, full};
use super::{Caller, Core, Cred, OpError, Subscription, Upstream};
use crate::admin::protocol::{Limits, MAX_CLIENT_FRAME, MAX_INFLIGHT};
use crate::control::proto::{self, HelloHost, WsHello, WsReady, code};
use futures_util::{SinkExt, StreamExt};
use hyper::body::Incoming;
use hyper::header::HeaderValue;
use hyper::{Request, Response, StatusCode};
use serde_json::{Map, Value, json};
use std::collections::HashMap;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::time::{Duration, Instant};
use tokio::sync::{Semaphore, mpsc};
use tokio_tungstenite::WebSocketStream;
use tokio_tungstenite::tungstenite::protocol::{CloseFrame, Role as WsRole, WebSocketConfig};
use tokio_tungstenite::tungstenite::{Message, protocol::frame::coding::CloseCode};

/// A slow client loses pushes past this many bytes queued (as in KAP).
pub const PUSH_QUEUE_BYTES: usize = 4 * 1024 * 1024;
/// Answers (`res`, `pong`, errors) queued for a client that does not read: past this the socket closes (1008), so a
/// client that sends and never reads cannot grow the daemon's memory.
pub const REPLY_QUEUE_BYTES: usize = 16 * 1024 * 1024;
/// `host.state` is pushed on every change and at least this often.
pub const STATE_EVERY: Duration = Duration::from_secs(5);

/// Checks the upgrade request and answers 101; the socket runs in its own task.
pub(crate) fn upgrade(core: Arc<Core>, conn: Arc<ConnInfo>, caller: Caller, req: Request<Incoming>) -> Result<Response<Body>, HttpError> {
    let h = req.headers();
    let has = |name: hyper::header::HeaderName, token: &str| {
        h.get_all(name).iter().filter_map(|v| v.to_str().ok()).flat_map(|v| v.split(',')).any(|t| t.trim().eq_ignore_ascii_case(token))
    };
    if !has(hyper::header::UPGRADE, "websocket") || !has(hyper::header::CONNECTION, "upgrade") {
        return Err(HttpError::new(code::BAD_REQUEST, "this path is a WebSocket (Upgrade: websocket)").status(426));
    }
    if h.get(hyper::header::SEC_WEBSOCKET_VERSION).and_then(|v| v.to_str().ok()) != Some("13") {
        return Err(HttpError::new(code::BAD_REQUEST, "WebSocket version 13 only"));
    }
    let key = h.get(hyper::header::SEC_WEBSOCKET_KEY).ok_or_else(|| HttpError::new(code::BAD_REQUEST, "no Sec-WebSocket-Key"))?;
    let accept = tokio_tungstenite::tungstenite::handshake::derive_accept_key(key.as_bytes());
    tokio::spawn(async move {
        if let Ok(upgraded) = hyper::upgrade::on(req).await {
            let cfg = WebSocketConfig::default().max_message_size(Some(MAX_CLIENT_FRAME as usize)).max_frame_size(Some(MAX_CLIENT_FRAME as usize));
            let ws = WebSocketStream::from_raw_socket(hyper_util::rt::TokioIo::new(upgraded), WsRole::Server, Some(cfg)).await;
            run(core, conn, caller, ws).await;
        }
    });
    let mut r = Response::new(full(Vec::new()));
    *r.status_mut() = StatusCode::SWITCHING_PROTOCOLS;
    let hs = r.headers_mut();
    hs.insert(hyper::header::UPGRADE, HeaderValue::from_static("websocket"));
    hs.insert(hyper::header::CONNECTION, HeaderValue::from_static("Upgrade"));
    hs.insert(hyper::header::SEC_WEBSOCKET_ACCEPT, HeaderValue::from_str(&accept).expect("base64 is ascii"));
    Ok(r)
}

/// An outgoing message and the bytes it holds in its queue (pushes: [`PUSH_QUEUE_BYTES`]; the rest:
/// [`REPLY_QUEUE_BYTES`]).
struct Out {
    msg: Message,
    bytes: usize,
    push: bool,
}

#[derive(Clone)]
struct Tx {
    tx: mpsc::UnboundedSender<Out>,
    queued: Arc<AtomicUsize>,
    replies: Arc<AtomicUsize>,
    /// The client stopped reading its answers: the socket closes.
    overflow: Arc<AtomicBool>,
}

impl Tx {
    fn new(tx: mpsc::UnboundedSender<Out>) -> Tx {
        Tx { tx, queued: Arc::new(AtomicUsize::new(0)), replies: Arc::new(AtomicUsize::new(0)), overflow: Arc::new(AtomicBool::new(false)) }
    }

    /// An answer; refused (and the socket marked for closing) past [`REPLY_QUEUE_BYTES`] unread.
    fn frame(&self, v: Value) -> bool {
        let text = v.to_string();
        let n = text.len();
        if self.replies.fetch_add(n, Ordering::Relaxed) + n > REPLY_QUEUE_BYTES {
            self.replies.fetch_sub(n, Ordering::Relaxed);
            self.overflow.store(true, Ordering::Relaxed);
            return false;
        }
        if self.tx.send(Out { msg: Message::text(text), bytes: n, push: false }).is_err() {
            self.replies.fetch_sub(n, Ordering::Relaxed);
            return false;
        }
        true
    }

    /// A push; dropped when the client is too slow.
    fn push(&self, v: Value) {
        let text = v.to_string();
        let n = text.len();
        if self.queued.load(Ordering::Relaxed) + n > PUSH_QUEUE_BYTES {
            return;
        }
        self.queued.fetch_add(n, Ordering::Relaxed);
        if self.tx.send(Out { msg: Message::text(text), bytes: n, push: true }).is_err() {
            self.queued.fetch_sub(n, Ordering::Relaxed);
        }
    }

    fn overflowed(&self) -> bool {
        self.overflow.load(Ordering::Relaxed)
    }

    fn close(&self, code: u16, reason: &str) {
        let _ = self.tx.send(Out { msg: Message::Close(Some(CloseFrame { code: CloseCode::from(code), reason: reason.to_string().into() })), bytes: 0, push: false });
    }
}

fn res_ok(id: u64, op: &str, ms: u64, data: Value) -> Value {
    json!({"t": "res", "id": id, "ok": true, "op": op, "ms": ms, "data": data})
}

fn res_err(id: u64, op: &str, ms: u64, e: &OpError) -> Value {
    let mut v = json!({"t": "res", "id": id, "ok": false, "op": op, "ms": ms, "error": e.message, "code": e.code});
    if let Some(d) = &e.detail {
        v["detail"] = d.clone();
    }
    v
}

/// The socket's opening frames for this caller and this upstream.
pub fn opening(core: &Core, caller: &Caller, up: Option<&Upstream>, socket_id: &str) -> (WsHello, WsReady) {
    let hello = WsHello {
        t: "hello".into(),
        proto: proto::KAP_PROTO.into(),
        kiln: up.and_then(|u| u.kiln.clone()),
        admin: up.and_then(|u| u.admin.clone()),
        server: up.map(|u| u.server.clone()).unwrap_or_default(),
        host: HelloHost { kind: core.host.kind().to_string(), game: if up.is_some() { "up" } else { "down" }.into() },
    };
    let empty = Vec::new();
    let ready = WsReady {
        t: "ready".into(),
        session: socket_id.into(),
        ops: proto::ready_ops(caller.role, up.map(|u| &u.ops).unwrap_or(&empty)),
        topics: proto::ready_topics(caller.role, up.map(|u| &u.topics).unwrap_or(&empty)),
        limits: Limits::default(),
        restart: up.and_then(|u| u.restart.clone()),
        role: caller.role,
        user: caller.user.clone(),
    };
    (hello, ready)
}

async fn run<S>(core: Arc<Core>, conn: Arc<ConnInfo>, caller: Caller, ws: WebSocketStream<S>)
where
    S: tokio::io::AsyncRead + tokio::io::AsyncWrite + Unpin + Send + 'static,
{
    let _conn = conn; // the connection's limit place is held while the socket is open
    let (mut sink, mut stream) = ws.split();
    let (txc, mut rxc) = mpsc::unbounded_channel::<Out>();
    let tx = Tx::new(txc);
    let (queued, replies) = (tx.queued.clone(), tx.replies.clone());
    let mut writer = tokio::spawn(async move {
        while let Some(out) = rxc.recv().await {
            if out.push {
                queued.fetch_sub(out.bytes, Ordering::Relaxed);
            } else {
                replies.fetch_sub(out.bytes, Ordering::Relaxed);
            }
            let closing = matches!(out.msg, Message::Close(_));
            if sink.send(out.msg).await.is_err() || closing {
                break;
            }
        }
        let _ = sink.close().await;
    });

    let mut up_rx = core.relay.as_ref().map(|r| r.upstream());
    let up = up_rx.as_ref().and_then(|r| r.borrow().clone());
    let up_epoch = up.as_ref().map(|u| u.epoch);
    let socket_id = format!("ws_{}", proto::hex(&crate::control::scram::random::<8>().unwrap_or_default()));
    let (hello, ready) = opening(&core, &caller, up.as_deref(), &socket_id);
    tx.frame(serde_json::to_value(hello).unwrap_or_default());
    tx.frame(serde_json::to_value(ready).unwrap_or_default());

    let limits = Limits::default();
    let inflight = Arc::new(Semaphore::new(MAX_INFLIGHT as usize));
    let mut subs: HashMap<String, tokio::task::JoinHandle<()>> = HashMap::new();
    let mut last_rx = Instant::now();
    let started = Instant::now();
    let mut ping_id = 0u64;
    let mut tick = tokio::time::interval(Duration::from_secs(1));
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    let mut next_check = Instant::now() + Duration::from_secs(limits.ping_s);

    loop {
        tokio::select! {
            msg = stream.next() => {
                let text = match msg {
                    Some(Ok(Message::Text(t))) => t.as_str().to_string(),
                    Some(Ok(Message::Binary(b))) => match String::from_utf8(b.to_vec()) {
                        Ok(t) => t,
                        Err(_) => {
                            tx.frame(json!({"t": "error", "code": "bad_frame", "message": "a binary message holds UTF-8 JSON"}));
                            tx.close(1007, "bad_frame");
                            break;
                        }
                    },
                    Some(Ok(Message::Ping(_) | Message::Pong(_) | Message::Frame(_))) => {
                        last_rx = Instant::now();
                        continue;
                    }
                    Some(Ok(Message::Close(_))) | None | Some(Err(_)) => break,
                };
                last_rx = Instant::now();
                let alive = match &caller.cred {
                    Cred::Session(k) => core.sessions.touch(k, last_rx),
                    // a removed token stops at its next frame, not at the next check
                    Cred::Token(_) => core.cred_alive(&caller.cred),
                };
                if !alive {
                    tx.close(proto::CLOSE_NOT_SIGNED_IN, "signed out");
                    break;
                }
                if tx.overflowed() {
                    tx.close(1008, "answers are not being read");
                    break;
                }
                // as in KAP: a payload that is not a JSON object is fatal, an unknown `t` is not
                let Ok(Value::Object(f)) = serde_json::from_str::<Value>(&text) else {
                    tx.frame(json!({"t": "error", "code": "bad_frame", "message": "not a JSON object"}));
                    tx.close(1007, "bad_frame");
                    break;
                };
                let id = f.get("id").and_then(Value::as_u64);
                match f.get("t").and_then(Value::as_str) {
                    Some("req") => {
                        let (Some(id), Some(op)) = (id, f.get("op").and_then(Value::as_str)) else {
                            tx.frame(json!({"t": "error", "code": "bad_frame", "message": "req needs id and op", "id": id}));
                            continue;
                        };
                        if op.is_empty() || op.len() > super::MAX_OP_NAME {
                            tx.frame(json!({"t": "error", "code": "bad_frame", "message": "no such op", "id": id}));
                            continue;
                        }
                        let op = op.to_string();
                        let args = match f.get("args") {
                            Some(Value::Object(m)) => m.clone(),
                            None | Some(Value::Null) => Map::new(),
                            Some(_) => {
                                tx.frame(res_err(id, &op, 0, &OpError::new(code::INVALID_ARGUMENT, "args is an object")));
                                continue;
                            }
                        };
                        let Ok(permit) = inflight.clone().try_acquire_owned() else {
                            tx.frame(res_err(id, &op, 0, &OpError::new(code::BUSY, format!("{MAX_INFLIGHT} requests in flight on this socket"))));
                            continue;
                        };
                        let (core2, caller2, tx2) = (core.clone(), caller.clone(), tx.clone());
                        tokio::spawn(async move {
                            let t0 = Instant::now();
                            let r = super::dispatch(&core2, &caller2, &op, args).await;
                            let ms = t0.elapsed().as_millis() as u64;
                            tx2.frame(match r {
                                Ok(data) => res_ok(id, &op, ms, data),
                                Err(e) => res_err(id, &op, ms, &e),
                            });
                            drop(permit);
                        });
                    }
                    Some("sub") => {
                        let (Some(id), Some(topic)) = (id, f.get("topic").and_then(Value::as_str)) else {
                            tx.frame(json!({"t": "error", "code": "bad_frame", "message": "sub needs id and topic", "id": id}));
                            continue;
                        };
                        let every = f.get("everyMs").or_else(|| f.get("every_ms")).and_then(Value::as_u64);
                        if topic.len() > super::MAX_OP_NAME {
                            tx.frame(json!({"t": "error", "code": "bad_frame", "message": "no such topic", "id": id}));
                            continue;
                        }
                        let topic = topic.to_string();
                        if subs.get(&topic).is_some_and(|h| !h.is_finished()) {
                            tx.frame(res_ok(id, "sub", 0, json!({"topic": topic})));
                            continue;
                        }
                        match subscribe(&core, &caller, &topic, every).await {
                            Ok(source) => {
                                // the res first: a new subscription's first push comes right after it
                                tx.frame(res_ok(id, "sub", 0, json!({"topic": topic})));
                                subs.insert(topic.clone(), forward(topic.clone(), source, tx.clone()));
                            }
                            Err(e) => {
                                tx.frame(res_err(id, "sub", 0, &e));
                            }
                        }
                    }
                    Some("unsub") => {
                        let topic = f.get("topic").and_then(Value::as_str).unwrap_or("").to_string();
                        if let Some(h) = subs.remove(&topic) {
                            h.abort();
                        }
                        if let Some(id) = id {
                            tx.frame(res_ok(id, "unsub", 0, json!({"topic": if topic.len() > super::MAX_OP_NAME { "" } else { topic.as_str() }})));
                        }
                    }
                    Some("ping") => {
                        // `ts` is a number in KAP; nothing else is echoed
                        let ts = f.get("ts").filter(|v| v.is_number()).cloned().unwrap_or(Value::Null);
                        tx.frame(json!({"t": "pong", "id": id.unwrap_or(0), "ts": ts}));
                    }
                    Some("bye") => break,
                    Some("pong") => {}
                    _ => {
                        tx.frame(json!({"t": "error", "code": "bad_frame", "message": "unknown frame type", "id": id}));
                    }
                }
            }
            changed = async {
                match up_rx.as_mut() {
                    Some(r) => r.changed().await.is_ok(),
                    None => std::future::pending::<bool>().await,
                }
            } => {
                if !changed {
                    up_rx = None;
                    if up_epoch.is_some() {
                        tx.frame(json!({"t": "bye", "reason": proto::BYE_GAME_DOWN}));
                        tx.close(1000, proto::BYE_GAME_DOWN);
                        break;
                    }
                    continue;
                }
                let now = up_rx.as_ref().and_then(|r| r.borrow().clone()).map(|u| u.epoch);
                if now != up_epoch {
                    let reason = if now.is_some() { proto::BYE_GAME_UP } else { proto::BYE_GAME_DOWN };
                    tx.frame(json!({"t": "bye", "reason": reason}));
                    tx.close(1000, reason);
                    break;
                }
            }
            _ = tick.tick() => {
                let now = Instant::now();
                if now < next_check {
                    continue;
                }
                next_check = now + Duration::from_secs(limits.ping_s);
                if tx.overflowed() {
                    tx.close(1008, "answers are not being read");
                    break;
                }
                if !core.cred_alive(&caller.cred) {
                    tx.close(proto::CLOSE_NOT_SIGNED_IN, "signed out");
                    break;
                }
                if now.saturating_duration_since(last_rx) > Duration::from_secs(limits.idle_s) {
                    tx.frame(json!({"t": "bye", "reason": "idle"}));
                    tx.close(1000, "idle");
                    break;
                }
                ping_id += 1;
                let ts = started.elapsed().as_millis() as u64;
                tx.frame(json!({"t": "ping", "id": ping_id, "ts": ts}));
            }
        }
    }
    for (_, h) in subs {
        h.abort();
    }
    drop(tx);
    // a client that does not read would hold the writer (and the connection) for good: 5 s, then it goes
    if tokio::time::timeout(Duration::from_secs(5), &mut writer).await.is_err() {
        writer.abort();
    }
}

/// Where a topic's pushes come from.
enum Source {
    /// `host.state`: the core's, from the host's state watch.
    State(tokio::sync::watch::Receiver<super::HostSnapshot>),
    Sub(Subscription),
}

async fn subscribe(core: &Arc<Core>, caller: &Caller, topic: &str, every: Option<u64>) -> Result<Source, OpError> {
    if !proto::may_subscribe(caller.role, topic) {
        if proto::is_host_name(topic) && !proto::HOST_TOPICS.iter().any(|(t, _)| *t == topic) {
            return Err(OpError::new(code::UNKNOWN_TOPIC, format!("no topic {topic:?}")));
        }
        return Err(OpError::new(code::FORBIDDEN, format!("a {} login may not subscribe to {topic}", caller.role.as_str())));
    }
    if topic == "host.state" {
        return Ok(Source::State(core.host.state()));
    }
    if proto::is_host_name(topic) {
        return core.host.subscribe(topic).map(Source::Sub).ok_or_else(|| OpError::new(code::UNKNOWN_TOPIC, format!("this host has no topic {topic:?}")));
    }
    match (&core.relay, core.upstream()) {
        (Some(relay), Some(up)) => {
            if !up.topics.iter().any(|t| t == topic) {
                return Err(OpError::new(code::UNKNOWN_TOPIC, format!("no topic {topic:?}")));
            }
            relay.subscribe(caller.clone(), topic.to_string(), every).await.map(Source::Sub)
        }
        _ => Err(OpError::new(code::GAME_DOWN, "the game is not running")),
    }
}

/// Forwards a topic's data as `push{topic, seq, data}` until the source ends or the task is aborted.
fn forward(topic: String, source: Source, tx: Tx) -> tokio::task::JoinHandle<()> {
    tokio::spawn(async move {
        let mut seq = 0u64;
        let mut send = |data: Value| {
            seq += 1;
            tx.push(json!({"t": "push", "topic": topic, "seq": seq, "data": data}));
        };
        match source {
            Source::State(mut rx) => {
                send(rx.borrow().to_json());
                loop {
                    tokio::select! {
                        r = rx.changed() => {
                            if r.is_err() {
                                break;
                            }
                        }
                        _ = tokio::time::sleep(STATE_EVERY) => {}
                    }
                    let v = rx.borrow().to_json();
                    send(v);
                }
            }
            Source::Sub(mut sub) => {
                while let Some(v) = sub.rx.recv().await {
                    send(v);
                }
            }
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A client that sends and never reads: its answers stop at 16 MiB queued and the socket is marked for closing;
    /// pushes stop at 4 MiB on their own.
    #[test]
    fn answers_and_pushes_are_bounded() {
        let (txc, _rx) = mpsc::unbounded_channel::<Out>();
        let tx = Tx::new(txc);
        let big = json!({"t": "res", "data": "x".repeat(1024 * 1024)});
        let mut sent = 0;
        while tx.frame(big.clone()) {
            sent += 1;
            assert!(sent <= 16, "more than 16 MiB queued");
        }
        assert_eq!(sent, 15);
        assert!(tx.overflowed());
        for _ in 0..10 {
            tx.push(big.clone());
        }
        assert!(tx.queued.load(Ordering::Relaxed) <= PUSH_QUEUE_BYTES);
        assert!(tx.replies.load(Ordering::Relaxed) <= REPLY_QUEUE_BYTES);
    }
}
