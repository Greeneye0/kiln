//! The relay ([`crate::control::server::relay`]) against an in-process mock Kiln.Admin speaking KAP/1 over TCP: one
//! upstream for many clients, remapped ids answered out of order, a stop in the middle of requests, the game going down
//! and up, attribution, the role tables, and the core's op slots in front of the relay's queue.

use super::*;
use crate::admin::protocol as kap;
use crate::control::server::relay::{KapRelay, Locate, RelayConfig};
use std::sync::atomic::{AtomicUsize, Ordering};

/// What the test tells the mock's current connection.
#[derive(Debug, Clone)]
enum Ctl {
    Push(String, Value),
    Bye(String),
    /// Answers every held `hang` request.
    Release,
}

struct MockAdmin {
    dir: PathBuf,
    /// Frames the mock got after each handshake (auth included).
    frames: Arc<Mutex<Vec<Value>>>,
    handshakes: Arc<AtomicUsize>,
    ctl: tokio::sync::broadcast::Sender<Ctl>,
    task: tokio::task::JoinHandle<()>,
}

impl Drop for MockAdmin {
    fn drop(&mut self) {
        self.task.abort();
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

const OPS: &[&str] = &["ping", "echo", "slow", "hang", "players", "server_restart", "command_run", "broadcast", "admin_token_rotate", "supervisor_set", "kap_strange"];

async fn read_frame<R: AsyncRead + Unpin>(r: &mut R) -> Option<Value> {
    let mut len = [0u8; 4];
    r.read_exact(&mut len).await.ok()?;
    let n = u32::from_le_bytes(len) as usize;
    if n > 16 * 1024 * 1024 {
        return None;
    }
    let mut buf = vec![0u8; n];
    r.read_exact(&mut buf).await.ok()?;
    serde_json::from_slice(&buf).ok()
}

fn frame(v: &Value) -> Vec<u8> {
    let body = serde_json::to_vec(v).unwrap();
    let mut out = (body.len() as u32).to_le_bytes().to_vec();
    out.extend(body);
    out
}

impl MockAdmin {
    async fn start(tag: &str) -> MockAdmin {
        let dir = temp(&format!("mock-{tag}"));
        let token: [u8; 32] = crate::control::scram::random::<32>().unwrap();
        std::fs::write(dir.join(kap::TOKEN_FILE), proto::hex(&token)).unwrap();
        let l = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = l.local_addr().unwrap().port();
        let ep = json!({"format": 1, "protocol": "kap/1", "host": "127.0.0.1", "port": port, "pid": 1, "started": "2026-12-14T00:00:00Z", "kiln": "0.2.0-dev.33.3", "admin": "1"});
        std::fs::write(dir.join(kap::ENDPOINT_FILE), ep.to_string()).unwrap();
        let frames = Arc::new(Mutex::new(Vec::new()));
        let handshakes = Arc::new(AtomicUsize::new(0));
        let ctl = tokio::sync::broadcast::channel(64).0;
        let (f2, h2, c2) = (frames.clone(), handshakes.clone(), ctl.clone());
        let task = tokio::spawn(async move {
            while let Ok((tcp, _)) = l.accept().await {
                tokio::spawn(Self::conn(tcp, token, f2.clone(), h2.clone(), c2.subscribe()));
            }
        });
        MockAdmin { dir, frames, handshakes, ctl, task }
    }

    fn locate(&self) -> Locate {
        let d = self.dir.clone();
        Arc::new(move || Some(d.clone()))
    }

    /// The game stops: the endpoint goes, so the relay does not come back until [`MockAdmin::up`].
    fn down(&self, reason: &str) {
        let _ = std::fs::rename(self.dir.join(kap::ENDPOINT_FILE), self.dir.join("endpoint.off"));
        let _ = self.ctl.send(Ctl::Bye(reason.into()));
    }

    fn up(&self) {
        let _ = std::fs::rename(self.dir.join("endpoint.off"), self.dir.join(kap::ENDPOINT_FILE));
    }

    fn reqs(&self) -> Vec<Value> {
        self.frames.lock().unwrap().iter().filter(|f| f["t"] == "req").cloned().collect()
    }

    async fn conn(tcp: TcpStream, token: [u8; 32], frames: Arc<Mutex<Vec<Value>>>, handshakes: Arc<AtomicUsize>, mut ctl: tokio::sync::broadcast::Receiver<Ctl>) {
        let (mut r, w) = tcp.into_split();
        let w = Arc::new(tokio::sync::Mutex::new(w));
        let send = move |v: Value| {
            let w = w.clone();
            async move {
                let _ = w.lock().await.write_all(&frame(&v)).await;
            }
        };
        let nonce = proto::hex(&crate::control::scram::random::<32>().unwrap());
        send(json!({"t": "hello", "proto": "kap/1", "auth": ["hmac-sha256"], "nonce": nonce, "kiln": "0.2.0-dev.33.3", "admin": "1", "server": {"id": "srv-1", "name": "Test Isle"}})).await;
        let Some(auth) = read_frame(&mut r).await else { return };
        let cnonce = auth["cnonce"].as_str().unwrap_or("").to_string();
        if auth["mac"].as_str() != Some(kap::mac(&token, kap::AUTH_LABEL, &nonce, &cnonce).as_str()) {
            send(json!({"t": "error", "code": "auth_failed"})).await;
            return;
        }
        frames.lock().unwrap().push(auth);
        handshakes.fetch_add(1, Ordering::SeqCst);
        send(json!({"t": "ready", "mac": kap::mac(&token, kap::READY_LABEL, &nonce, &cnonce), "ops": OPS, "topics": ["state", "log", "chat", "slowsub", "nosub"], "limits": {}, "restart": {"supported": "supported", "via": "kilnctl", "code": 75}})).await;
        let mut held: Vec<u64> = Vec::new();
        loop {
            tokio::select! {
                f = read_frame(&mut r) => {
                    let Some(f) = f else { return };
                    frames.lock().unwrap().push(f.clone());
                    let id = f["id"].as_u64().unwrap_or(0);
                    match (f["t"].as_str(), f["op"].as_str()) {
                        (Some("req"), Some("slow")) => {
                            let ms = f["args"]["ms"].as_u64().unwrap_or(0);
                            let (send2, args) = (send.clone(), f["args"].clone());
                            tokio::spawn(async move {
                                tokio::time::sleep(Duration::from_millis(ms)).await;
                                send2(json!({"t": "res", "id": id, "ok": true, "data": {"args": args}})).await;
                            });
                        }
                        (Some("req"), Some("hang")) => held.push(id),
                        (Some("req"), Some("kap_strange")) => send(json!({"t": "res", "id": id, "ok": false, "code": "weird_new_code", "error": "odd"})).await,
                        (Some("req"), Some("players")) => send(json!({"t": "res", "id": id, "ok": false, "code": "not_found", "error": "no such player"})).await,
                        (Some("req"), _) => send(json!({"t": "res", "id": id, "ok": true, "data": {"args": f["args"].clone(), "op": f["op"].clone()}})).await,
                        // `slowsub`'s sub is answered after 300 ms; `nosub`'s is refused
                        (Some("sub"), _) if f["topic"] == "slowsub" => {
                            let send2 = send.clone();
                            tokio::spawn(async move {
                                tokio::time::sleep(Duration::from_millis(300)).await;
                                send2(json!({"t": "res", "id": id, "ok": true, "data": {}})).await;
                            });
                        }
                        (Some("sub"), _) if f["topic"] == "nosub" => send(json!({"t": "res", "id": id, "ok": false, "code": "refused", "error": "not now"})).await,
                        (Some("sub") | Some("unsub"), _) => send(json!({"t": "res", "id": id, "ok": true, "data": {}})).await,
                        _ => {}
                    }
                }
                c = ctl.recv() => match c {
                    Ok(Ctl::Push(topic, data)) => send(json!({"t": "push", "topic": topic, "data": data})).await,
                    Ok(Ctl::Bye(reason)) => {
                        send(json!({"t": "bye", "reason": reason})).await;
                        return;
                    }
                    Ok(Ctl::Release) => {
                        for id in held.drain(..) {
                            send(json!({"t": "res", "id": id, "ok": true, "data": {"released": true}})).await;
                        }
                    }
                    Err(_) => return,
                },
            }
        }
    }
}

fn caller(user: &str, role: Role) -> Caller {
    Caller { user: user.into(), role, ip: "127.0.0.1".parse().unwrap(), cred: Cred::Token(format!("id-{user}")) }
}

fn quick() -> RelayConfig {
    RelayConfig { retry_max: Duration::from_millis(200), ..RelayConfig::default() }
}

async fn wait_up(relay: &Arc<KapRelay>, not: Option<u64>) -> u64 {
    let mut rx = relay.upstream();
    tokio::time::timeout(Duration::from_secs(10), async {
        loop {
            if let Some(e) = rx.borrow_and_update().as_ref().map(|u| u.epoch).filter(|e| Some(*e) != not) {
                return e;
            }
            rx.changed().await.unwrap();
        }
    })
    .await
    .expect("the relay connects within 10 s")
}

async fn wait_down(relay: &Arc<KapRelay>) {
    let mut rx = relay.upstream();
    tokio::time::timeout(Duration::from_secs(10), async {
        while rx.borrow_and_update().is_some() {
            rx.changed().await.unwrap();
        }
    })
    .await
    .expect("the relay sees the game go down");
}

fn args(v: Value) -> Map<String, Value> {
    v.as_object().unwrap().clone()
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn many_clients_one_upstream_ids_remapped_out_of_order() {
    let m = MockAdmin::start("many").await;
    let relay = KapRelay::spawn(quick(), m.locate());
    wait_up(&relay, None).await;
    let up = relay.upstream().borrow().clone().unwrap();
    assert_eq!(up.server.name.as_deref(), Some("Test Isle"));
    assert!(up.ops.iter().any(|o| o == "slow"));
    // eight callers at once, answered in the reverse order of their requests
    let mut joins = Vec::new();
    for i in 0..8u64 {
        let r = relay.clone();
        joins.push(tokio::spawn(async move {
            let c = caller(&format!("user{i}"), Role::Owner);
            (i, r.call(c, "slow".into(), args(json!({"ms": 400 - i * 40, "n": i}))).await)
        }));
    }
    for j in joins {
        let (i, r) = j.await.unwrap();
        assert_eq!(r.unwrap()["args"]["n"], i, "each caller gets its own answer");
    }
    assert_eq!(m.handshakes.load(Ordering::SeqCst), 1, "one upstream connection for every client");
    let auth = m.frames.lock().unwrap()[0].clone();
    assert!(auth["client"].as_str().unwrap().starts_with("kiln-control/"));
    let ids: std::collections::HashSet<u64> = m.reqs().iter().map(|f| f["id"].as_u64().unwrap()).collect();
    assert_eq!(ids.len(), 8, "the relay numbers the requests itself");
    // a code the core knows passes; another is op_failed with the KAP code in the detail
    let e = relay.call(caller("a", Role::Owner), "players".into(), Map::new()).await.unwrap_err();
    assert_eq!(e.code, code::NOT_FOUND);
    let e = relay.call(caller("a", Role::Owner), "kap_strange".into(), Map::new()).await.unwrap_err();
    assert_eq!((e.code.as_str(), e.detail.unwrap()["kapCode"].as_str()), (code::OP_FAILED, Some("weird_new_code")));
    let e = relay.call(caller("a", Role::Owner), "not_in_ready".into(), Map::new()).await.unwrap_err();
    assert_eq!(e.code, code::UNKNOWN_OP);
    relay.close();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn a_stop_mid_request_and_down_up_down() {
    let m = MockAdmin::start("stop").await;
    let relay = KapRelay::spawn(quick(), m.locate());
    let first = wait_up(&relay, None).await;
    // requests in flight when the game says bye answer shutting_down
    let pending: Vec<_> = (0..3).map(|_| {
        let r = relay.clone();
        tokio::spawn(async move { r.call(caller("a", Role::Owner), "hang".into(), Map::new()).await })
    }).collect();
    tokio::time::timeout(Duration::from_secs(5), async {
        while m.reqs().iter().filter(|f| f["op"] == "hang").count() < 3 {
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .unwrap();
    m.down("shutdown");
    for p in pending {
        assert_eq!(p.await.unwrap().unwrap_err().code, code::SHUTTING_DOWN);
    }
    wait_down(&relay).await;
    let e = relay.call(caller("a", Role::Owner), "echo".into(), Map::new()).await.unwrap_err();
    assert_eq!(e.code, code::GAME_DOWN);
    let e = relay.subscribe(caller("a", Role::Owner), "state".into(), None).await.err().unwrap();
    assert_eq!(e.code, code::GAME_DOWN);
    // up again: a new epoch
    m.up();
    let second = wait_up(&relay, Some(first)).await;
    assert_ne!(first, second);
    assert_eq!(relay.call(caller("a", Role::Owner), "echo".into(), args(json!({"x": 1}))).await.unwrap()["args"]["x"], 1);
    // and down once more: a subscriber's stream ends with the game
    let mut sub = relay.subscribe(caller("a", Role::Owner), "chat".into(), None).await.unwrap();
    let _ = m.ctl.send(Ctl::Push("chat".into(), json!({"line": "hi"})));
    assert_eq!(tokio::time::timeout(Duration::from_secs(5), sub.rx.recv()).await.unwrap().unwrap()["line"], "hi");
    m.down("restart");
    wait_down(&relay).await;
    assert!(tokio::time::timeout(Duration::from_secs(5), sub.rx.recv()).await.unwrap().is_none(), "the push stream ends when the game stops");
    assert_eq!(m.handshakes.load(Ordering::SeqCst), 2);
    let _ = m.ctl.send(Ctl::Release);
    relay.close();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn attribution_is_the_relays_and_roles_are_checked_again() {
    let m = MockAdmin::start("attr").await;
    let relay = KapRelay::spawn(quick(), m.locate());
    wait_up(&relay, None).await;
    // a client's own by, source and level are replaced
    let r = relay.call(caller("ann", Role::Operator), "server_restart".into(), args(json!({"seconds": 30, "by": "someone else"}))).await.unwrap();
    assert_eq!(r["args"]["by"], "ann (control port)");
    assert_eq!(r["args"]["seconds"], 30);
    // a level above the role's is capped (section 2.3), a level that is none is refused
    let r = relay.call(caller("ann", Role::Operator), "command_run".into(), args(json!({"line": "/kick x", "source": "console", "level": "console"}))).await.unwrap();
    assert_eq!(r["args"]["level"], "admin", "an operator's console level is capped to admin");
    let r = relay.call(caller("ann", Role::Operator), "command_run".into(), args(json!({"line": "/kick x", "level": "root"}))).await;
    assert_eq!(r.unwrap_err().code, code::INVALID_ARGUMENT);
    let r = relay.call(caller("ann", Role::Operator), "command_run".into(), args(json!({"line": "/kick x", "source": "console"}))).await.unwrap();
    assert_eq!((r["args"]["source"].as_str(), r["args"]["level"].as_str()), (Some("control:ann"), Some("admin")));
    let r = relay.call(caller("own", Role::Owner), "command_run".into(), args(json!({"line": "/save", "level": "console"}))).await.unwrap();
    assert_eq!(r["args"]["level"], "console");
    // the denylist (operator) and the allowlist (viewer), whatever the core did before
    let e = relay.call(caller("ann", Role::Operator), "admin_token_rotate".into(), Map::new()).await.unwrap_err();
    assert_eq!(e.code, code::FORBIDDEN);
    let e = relay.call(caller("vic", Role::Viewer), "echo".into(), Map::new()).await.unwrap_err();
    assert_eq!(e.code, code::FORBIDDEN);
    assert!(relay.call(caller("vic", Role::Viewer), "ping".into(), Map::new()).await.is_ok());
    assert!(relay.subscribe(caller("vic", Role::Viewer), "chat".into(), None).await.is_err(), "chat is not a viewer's topic");
    assert!(relay.subscribe(caller("vic", Role::Viewer), "log".into(), None).await.is_ok());
    // nothing a viewer or operator was refused reached Kiln.Admin
    let ops: Vec<String> = m.reqs().iter().map(|f| f["op"].as_str().unwrap().to_string()).collect();
    assert!(!ops.contains(&"admin_token_rotate".to_string()) && ops.iter().filter(|o| *o == "echo").count() == 0, "{ops:?}");
    assert_eq!(ops.iter().filter(|o| *o == "command_run").count(), 3);
    relay.close();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn shared_subscriptions_count_their_subscribers() {
    let m = MockAdmin::start("subs").await;
    let relay = KapRelay::spawn(quick(), m.locate());
    wait_up(&relay, None).await;
    let mut a = relay.subscribe(caller("a", Role::Owner), "state".into(), None).await.unwrap();
    let mut b = relay.subscribe(caller("b", Role::Viewer), "state".into(), Some(5000)).await.unwrap();
    let _ = m.ctl.send(Ctl::Push("state".into(), json!({"n": 1})));
    for s in [&mut a, &mut b] {
        assert_eq!(tokio::time::timeout(Duration::from_secs(5), s.rx.recv()).await.unwrap().unwrap()["n"], 1);
    }
    // a late subscriber gets the last state at once
    let mut c = relay.subscribe(caller("c", Role::Owner), "state".into(), None).await.unwrap();
    assert_eq!(tokio::time::timeout(Duration::from_secs(5), c.rx.recv()).await.unwrap().unwrap()["n"], 1);
    let subs = |m: &MockAdmin, t: &str| m.frames.lock().unwrap().iter().filter(|f| f["t"] == t).count();
    assert_eq!(subs(&m, "sub"), 1, "one upstream subscription for three subscribers");
    drop(a);
    drop(b);
    tokio::time::sleep(Duration::from_millis(200)).await;
    assert_eq!(subs(&m, "unsub"), 0, "a subscriber is left");
    drop(c);
    tokio::time::timeout(Duration::from_secs(5), async {
        while subs(&m, "unsub") == 0 {
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .expect("the last one unsubscribes upstream");
    relay.close();
}

/// The core's op slots against the real relay: a login's own share, the share of all non-owners, and the owner's
/// room in the relay's queue past both.
#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn ops_in_flight_against_the_real_relay() {
    let m = MockAdmin::start("slots").await;
    let tweak = |c: &mut Config| {
        c.limits.ops_per_login = 2;
        c.limits.ops_others = 3;
    };
    let mut probe = Config::new(Path::new("/nonexistent"), "127.0.0.1:0".parse().unwrap());
    tweak(&mut probe);
    let rc = RelayConfig { inflight: 2, waiting: 1, ..quick() }.check_room(&probe.limits);
    assert!(rc.inflight + rc.waiting >= probe.limits.ops_others + probe.limits.ops_per_login, "the queue leaves the owner room");
    let relay = KapRelay::spawn(rc, m.locate());
    wait_up(&relay, None).await;
    let f = fixture_with("slots", Some(relay.clone() as Arc<dyn Relay>), tweak).await;
    let owner = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap().session;
    add_login(&f, &owner, "op1", "operator", "throwaway-pass-1").await;
    add_login(&f, &owner, "op2", "operator", "throwaway-pass-2").await;
    let op1 = login(f.srv.addr, "op1", "throwaway-pass-1").await.unwrap().session;
    let op2 = login(f.srv.addr, "op2", "throwaway-pass-2").await.unwrap().session;
    let addr = f.srv.addr;
    let hang = |who: String| tokio::spawn(async move { connect(addr).await.unwrap().op(&who, "hang", json!({})).await });
    // op1 holds its two places
    let held: Vec<_> = vec![hang(op1.clone()), hang(op1.clone())];
    let wait_reqs = |n: usize| {
        let m = &m;
        async move {
            tokio::time::timeout(Duration::from_secs(5), async {
                while m.reqs().iter().filter(|f| f["op"] == "hang").count() < n {
                    tokio::time::sleep(Duration::from_millis(20)).await;
                }
            })
            .await
            .expect("the requests reach Kiln.Admin");
        }
    };
    wait_reqs(2).await;
    let r = connect(addr).await.unwrap().op(&op1, "echo", json!({})).await;
    assert_eq!((r.status, r.json()["code"].as_str()), (503, Some("busy")), "a login's own share");
    // op2 takes the third non-owner place; its second is past the share of all non-owners
    let held2 = hang(op2.clone());
    tokio::time::sleep(Duration::from_millis(300)).await;
    let r = connect(addr).await.unwrap().op(&op2, "echo", json!({})).await;
    assert_eq!((r.status, r.json()["code"].as_str()), (503, Some("busy")), "the non-owners' share");
    // the owner still gets through (queued behind the relay's two in flight, then answered)
    let mut c = connect(addr).await.unwrap();
    let owner_call = tokio::spawn(async move { c.op(&owner, "echo", json!({"x": 1})).await });
    tokio::time::sleep(Duration::from_millis(300)).await;
    assert!(!owner_call.is_finished(), "the owner waits for a place upstream, not refused");
    let _ = m.ctl.send(Ctl::Release);
    let r = owner_call.await.unwrap();
    assert_eq!(r.status, 200, "{:?}", r.json());
    // the waiting hang was released after the first ones: release again for it
    tokio::time::sleep(Duration::from_millis(200)).await;
    let _ = m.ctl.send(Ctl::Release);
    for h in held.into_iter().chain([held2]) {
        assert_eq!(h.await.unwrap().status, 200);
    }
    relay.close();
}

/// The relay's own queue with the daemon's numbers (64 upstream, 256 waiting: the owner's room beside the 192 ops of
/// the logins that are not owners), and a caller that goes away while it waits (a REST client that closed its
/// connection) giving its place back: a lost place would make the relay answer `busy` for good.
#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn the_queue_holds_its_places_and_a_dropped_wait_gives_its_place_back() {
    let m = MockAdmin::start("queue").await;
    let rc = quick().check_room(&super::super::limits::LimitsConfig::default());
    assert_eq!((rc.inflight, rc.waiting), (64, 256));
    let relay = KapRelay::spawn(rc, m.locate());
    wait_up(&relay, None).await;
    let call = |i: usize| {
        let r = relay.clone();
        tokio::spawn(async move { r.call(caller(&format!("u{i}"), Role::Operator), "hang".into(), Map::new()).await })
    };
    let mut calls: Vec<_> = (0..320).map(call).collect();
    tokio::time::timeout(Duration::from_secs(10), async {
        while relay.waiting() < 256 || m.reqs().iter().filter(|f| f["op"] == "hang").count() < 64 {
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .expect("64 upstream and 256 waiting");
    assert_eq!(m.reqs().iter().filter(|f| f["op"] == "hang").count(), 64, "never more than 64 upstream");
    let e = relay.call(caller("late", Role::Operator), "hang".into(), Map::new()).await.unwrap_err();
    assert_eq!(e.code, code::BUSY, "past 320 the relay answers busy at once");
    // ten waiting callers go away: their places come back
    for c in calls.drain(310..) {
        c.abort();
        let _ = c.await;
    }
    tokio::time::timeout(Duration::from_secs(5), async {
        while relay.waiting() != 246 {
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .unwrap_or_else(|_| panic!("the dropped waits gave their places back ({} waiting)", relay.waiting()));
    calls.extend((320..330).map(call));
    tokio::time::timeout(Duration::from_secs(5), async {
        while relay.waiting() != 256 {
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .expect("the freed places are taken again");
    // everything is answered as Kiln.Admin answers
    tokio::time::timeout(Duration::from_secs(20), async {
        while calls.iter().any(|c| !c.is_finished()) {
            let _ = m.ctl.send(Ctl::Release);
            tokio::time::sleep(Duration::from_millis(50)).await;
        }
    })
    .await
    .expect("every call ends");
    for c in calls {
        assert_eq!(c.await.unwrap().unwrap()["released"], true);
    }
    assert_eq!(relay.waiting(), 0);
    relay.close();
}

async fn until(what: &str, mut cond: impl FnMut() -> bool) {
    tokio::time::timeout(Duration::from_secs(10), async {
        while !cond() {
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .unwrap_or_else(|_| panic!("timed out waiting: {what}"));
}

/// A request already sent keeps its place upstream when its caller goes away (a REST client that closed its
/// connection): Kiln.Admin still counts it in flight, so the relay must not send a 65th. The place comes back when
/// Kiln.Admin answers, or when the game goes down.
#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn a_request_whose_caller_went_away_keeps_its_place_until_answered() {
    let m = MockAdmin::start("gone").await;
    let relay = KapRelay::spawn(RelayConfig { inflight: 2, waiting: 256, ..quick() }, m.locate());
    wait_up(&relay, None).await;
    let hang = |i: usize| {
        let r = relay.clone();
        tokio::spawn(async move { r.call(caller(&format!("u{i}"), Role::Operator), "hang".into(), Map::new()).await })
    };
    let hangs = |m: &MockAdmin| m.reqs().iter().filter(|f| f["op"] == "hang").count();
    let (a, b) = (hang(0), hang(1));
    until("two requests upstream", || hangs(&m) == 2).await;
    assert_eq!(relay.in_flight(), 2);
    for c in [a, b] {
        c.abort();
        let _ = c.await;
    }
    tokio::time::sleep(Duration::from_millis(200)).await;
    assert_eq!(relay.in_flight(), 2, "both are still in flight upstream");
    // a new request waits for a place instead of going upstream as the third
    let r = relay.clone();
    let echo = tokio::spawn(async move { r.call(caller("own", Role::Owner), "echo".into(), args(json!({"x": 7}))).await });
    tokio::time::sleep(Duration::from_millis(300)).await;
    assert!(!echo.is_finished(), "it waits");
    assert_eq!(relay.waiting(), 1);
    assert_eq!(m.reqs().iter().filter(|f| f["op"] == "echo").count(), 0, "never more upstream than Kiln.Admin takes");
    // Kiln.Admin answers the two nobody waits for: their places come back, the waiting one goes
    let _ = m.ctl.send(Ctl::Release);
    assert_eq!(tokio::time::timeout(Duration::from_secs(5), echo).await.unwrap().unwrap().unwrap()["args"]["x"], 7);
    until("every place back", || relay.in_flight() == 0 && relay.waiting() == 0).await;
    // a request nobody waits for gives its place back when the game goes down too
    let c = hang(2);
    until("one more upstream", || hangs(&m) == 3).await;
    c.abort();
    let _ = c.await;
    assert_eq!(relay.in_flight(), 1);
    m.down("shutdown");
    wait_down(&relay).await;
    until("the place back with the connection's end", || relay.in_flight() == 0).await;
    // the relay refuses a wait Kiln.Admin would keep in flight past the relay's budget, before it goes anywhere
    m.up();
    wait_up(&relay, None).await;
    let e = relay.call(caller("own", Role::Owner), "echo".into(), args(json!({"timeoutMs": 1e12}))).await.unwrap_err();
    assert_eq!(e.code, code::INVALID_ARGUMENT);
    assert_eq!(m.reqs().iter().filter(|f| f["args"]["timeoutMs"].is_number()).count(), 0);
    relay.close();
}

/// A subscriber that goes away while its `sub` is on its way upstream, and a `sub` Kiln.Admin refuses, leave nothing
/// behind: no topic entry, and no upstream subscription nobody counts (the relay says `unsub`).
#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn a_subscriber_gone_mid_sub_leaves_nothing_behind() {
    let m = MockAdmin::start("subgone").await;
    let relay = KapRelay::spawn(quick(), m.locate());
    wait_up(&relay, None).await;
    let count = |m: &MockAdmin, t: &str, topic: &str| m.frames.lock().unwrap().iter().filter(|f| f["t"] == t && f["topic"] == topic).count();
    let r = relay.clone();
    let s = tokio::spawn(async move { r.subscribe(caller("a", Role::Owner), "slowsub".into(), None).await.map(|_| ()) });
    until("the sub upstream", || count(&m, "sub", "slowsub") == 1).await;
    s.abort();
    let _ = s.await;
    // Kiln.Admin answers the sub after the caller left: the relay unsubscribes, nobody is subscribed
    until("the unsub upstream", || count(&m, "unsub", "slowsub") == 1).await;
    until("no topic left", || relay.topics().is_empty()).await;
    // a new subscriber subscribes again and gets the pushes
    let mut sub = relay.subscribe(caller("b", Role::Owner), "slowsub".into(), None).await.unwrap();
    assert_eq!(relay.topics(), vec![("slowsub".to_string(), 1, true)]);
    let _ = m.ctl.send(Ctl::Push("slowsub".into(), json!({"n": 1})));
    assert_eq!(tokio::time::timeout(Duration::from_secs(5), sub.rx.recv()).await.unwrap().unwrap()["n"], 1);
    drop(sub);
    until("the last one unsubscribes", || count(&m, "unsub", "slowsub") == 2).await;
    // a refused sub answers the error and keeps no entry
    let e = relay.subscribe(caller("c", Role::Owner), "nosub".into(), None).await.err().unwrap();
    assert_eq!(e.code, code::REFUSED);
    until("no topic left after a refusal", || relay.topics().is_empty()).await;
    assert_eq!(count(&m, "unsub", "nosub"), 0, "nothing to unsubscribe");
    relay.close();
}
