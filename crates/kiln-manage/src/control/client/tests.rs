//! The launcher's client against the daemon (lane A's server, a stub host and a stub Kiln.Admin relay) over real
//! loopback TLS: the probe and the pin, the login, ops, a changed key refused in the handshake, the client's KDF floor
//! (against a fake port), KAP over the WebSocket with a reconnect on `bye{game_up}`, an upload's progress and a
//! download resumed with `Range`.

use super::*;
use crate::admin::client::{AdminClient, AdminEvent, Transport};
use crate::admin::protocol::ServerIdent;
use crate::control::server::stub::StubHost;
use crate::control::server::{BoxFut, Caller, Config, OpError, OpResult, Relay, Server, ServerHandle, Subscription, Upstream, init_state};
use serde_json::{Map, Value, json};
use std::path::PathBuf;

/// A pin of the right shape that no test server has.
const OTHER_PIN: &str = "sha256//q83vEjRWeJCrze8SNFZ4kKvN7xI0VniQq83vEjRWeJA=";

/// Kiln.Admin for these tests: a settable upstream; ops answer who called them (`slow` takes `{ms}` first, counted in
/// `slow_started`); a topic pushes once.
struct TestRelay {
    up: tokio::sync::watch::Sender<Option<Arc<Upstream>>>,
    slow_started: std::sync::atomic::AtomicUsize,
}

impl TestRelay {
    fn new() -> Arc<TestRelay> {
        Arc::new(TestRelay { up: tokio::sync::watch::channel(None).0, slow_started: Default::default() })
    }

    /// Waits (at most 10 s) until `n` slow ops have begun: they hold their places in flight from then on.
    fn wait_slow(&self, n: usize) {
        let deadline = Instant::now() + Duration::from_secs(10);
        while self.slow_started.load(std::sync::atomic::Ordering::SeqCst) < n {
            assert!(Instant::now() < deadline, "the slow op never began");
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    fn set_up(&self, epoch: Option<u64>) {
        self.up.send_replace(epoch.map(|e| {
            Arc::new(Upstream {
                epoch: e,
                kiln: Some("0.2.0-dev.33.2".into()),
                admin: Some("1".into()),
                server: ServerIdent { id: Some("srv-1".into()), name: Some("Test Isle".into()) },
                ops: ["ping", "players", "command"].iter().map(|s| s.to_string()).collect(),
                topics: ["state", "chat"].iter().map(|s| s.to_string()).collect(),
                restart: None,
            })
        }));
    }
}

impl Relay for TestRelay {
    fn upstream(&self) -> tokio::sync::watch::Receiver<Option<Arc<Upstream>>> {
        self.up.subscribe()
    }

    fn call(&self, caller: Caller, op: String, args: Map<String, Value>) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            if op == "slow" {
                self.slow_started.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                tokio::time::sleep(Duration::from_millis(args.get("ms").and_then(Value::as_u64).unwrap_or(1000))).await;
            }
            Ok(json!({"relayed": op, "user": caller.user}))
        })
    }

    fn subscribe(&self, _caller: Caller, topic: String, _every: Option<u64>) -> BoxFut<'_, std::result::Result<Subscription, OpError>> {
        Box::pin(async move {
            let (tx, rx) = tokio::sync::mpsc::channel(4);
            let _ = tx.try_send(json!({"from": topic}));
            Ok(Subscription { rx, guard: Some(Box::new(tx)) })
        })
    }
}

/// The daemon on a runtime of its own; the client under test is sync and runs on the test's thread.
struct Fx {
    srv: Option<ServerHandle>,
    /// The free space the disk guard sees.
    free: Arc<std::sync::atomic::AtomicU64>,
    host: Arc<StubHost>,
    relay: Arc<TestRelay>,
    owner_pw: String,
    dir: PathBuf,
    _rt: tokio::runtime::Runtime,
}

impl Drop for Fx {
    fn drop(&mut self) {
        drop(self.srv.take());
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

fn temp(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("km-ctl-client-{tag}-{}-{}", std::process::id(), proto::hex(&crate::control::scram::random::<4>().unwrap())));
    std::fs::create_dir_all(&d).unwrap();
    d
}

fn fixture(tag: &str) -> Fx {
    fixture_with(tag, |_| {})
}

/// [`fixture`] with the daemon's config changed first (its limits).
fn fixture_with(tag: &str, change: impl FnOnce(&mut Config)) -> Fx {
    let rt = tokio::runtime::Builder::new_multi_thread().worker_threads(2).enable_all().build().unwrap();
    let dir = temp(tag);
    let mut cfg = Config::new(&dir.join("state"), "127.0.0.1:0".parse().unwrap());
    change(&mut cfg);
    cfg.password_file = Some(dir.join("control-password.txt"));
    // the disk guard sees what the test says (plenty by default: the runner's temp folder may be small)
    let free = Arc::new(std::sync::atomic::AtomicU64::new(u64::MAX));
    let free2 = free.clone();
    cfg.stat = Some(Arc::new(move |_: &std::fs::File| Ok(free2.load(std::sync::atomic::Ordering::SeqCst))));
    let init = init_state(&cfg, None).unwrap();
    let owner_pw = init.generated_password.expect("a generated password at first start");
    let host = StubHost::new();
    let relay = TestRelay::new();
    let (h, r) = (host.clone(), relay.clone());
    let srv = rt.block_on(async move {
        let h: Arc<dyn crate::control::server::HostOps> = h;
        let r: Arc<dyn Relay> = r;
        Server::bind(cfg, h, Some(r)).await.unwrap().spawn()
    });
    assert_eq!(srv.pin, init.pin);
    Fx { srv: Some(srv), free, host, relay, owner_pw, dir, _rt: rt }
}

impl Fx {
    fn srv(&self) -> &ServerHandle {
        self.srv.as_ref().unwrap()
    }

    fn target(&self) -> Target {
        Target { host: "127.0.0.1".into(), port: self.srv().addr.port() }
    }

    fn pin(&self) -> String {
        self.srv().pin.clone()
    }

    fn owner(&self) -> Client {
        let c = Client::new(self.target(), &self.pin());
        c.login("owner", &self.owner_pw).unwrap();
        c
    }

    /// `audit.jsonl` (empty before the first entry).
    fn audit(&self) -> String {
        std::fs::read_to_string(self.dir.join("state").join(crate::control::server::AUDIT_FILE)).unwrap_or_default()
    }
}

fn port_code(e: &Error) -> Option<String> {
    e.detail.as_ref().and_then(|d| d.get("portCode")).and_then(Value::as_str).map(String::from)
}

#[test]
fn the_probe_the_pin_and_the_login() {
    let f = fixture("login");
    let t = f.target();

    // first contact: any key; the pin and the state, nothing else
    let p = probe(&t, None).unwrap();
    assert_eq!((p.pin.as_str(), p.changed.as_deref(), p.address.as_str()), (f.pin().as_str(), None, t.authority().as_str()));
    assert_eq!(probe(&t, Some(OTHER_PIN)).unwrap().changed.as_deref(), Some(OTHER_PIN), "the probe says the kept pin differs");
    assert_eq!(probe(&t, Some(&f.pin())).unwrap().changed, None);

    // a changed key stops in the handshake: the error names both pins and no login message reached the server
    let c = Client::new(t.clone(), OTHER_PIN);
    let e = c.login("owner", &f.owner_pw).unwrap_err();
    assert_eq!(e.code, ErrorCode::ConsentRequired, "{e:?}");
    let d = e.detail.clone().unwrap();
    assert_eq!((d["portCode"].as_str(), d["pin"].as_str(), d["was"].as_str()), (Some("pin_changed"), Some(f.pin().as_str()), Some(OTHER_PIN)));
    assert!(c.signed_in().is_none());
    assert!(!f.audit().contains("\"login\""), "no login was audited: {}", f.audit());
    assert!(f.host.ops_called().is_empty());

    // a wrong password: auth_failed, no session (and the server audits it, so the check above means something)
    let c = Client::new(t.clone(), &f.pin());
    let e = c.login("owner", "not the password at all").unwrap_err();
    assert_eq!(e.code, ErrorCode::AuthFailed, "{e:?}");
    assert!(c.signed_in().is_none());
    assert_eq!(c.op("host.status", json!({})).unwrap_err().code, ErrorCode::AuthFailed, "no session: nothing sent");
    assert!(f.audit().contains("\"login\""));

    // the owner
    let l = c.login("owner", &f.owner_pw).unwrap();
    assert_eq!((l.user.as_str(), l.role, l.pin.as_str()), ("owner", Role::Owner, f.pin().as_str()));
    assert_eq!(l.kdf, Kdf::default());
    assert_eq!(proto::unhex(&l.salt).map(|s| s.len()), Some(16));
    assert_eq!(c.signed_in(), Some(l));
    assert!(!format!("{c:?}").contains("kcs_"), "Debug never shows the session");

    // ops on the kept connection (several, so it is reused), refusals mapped
    assert_eq!(c.op("host.status", Value::Null).unwrap()["kind"], "stub");
    assert_eq!(c.op("host.logs", json!({"file": "game"})).unwrap()["lines"], json!(["one", "two"]));
    // the port needs the log's name (the launcher always sends it): none is 400 `invalid_argument`
    let e = c.op("host.logs", json!({})).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::InvalidArgument, Some("invalid_argument")), "{e:?}");
    assert_eq!(c.op("host.start", json!({})).unwrap()["task"], "stub-start");
    let e = c.op("host.nope", json!({})).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::NotFound, Some("unknown_op")), "{e:?}");
    assert_eq!(c.op("players", json!({})).unwrap_err().code, ErrorCode::AdminUnavailable, "a Kiln.Admin op while the game is down");
    assert_eq!(c.op("a/b", json!({})).unwrap_err().code, ErrorCode::InvalidArgument);
    assert_eq!(f.host.ops_called().iter().filter(|o| *o == "host.start").count(), 1);

    // the servers list's look: the state without a login, to the pinned key only (a changed key is refused in the
    // handshake, as a sign-in would be), and nothing audited
    // (host.start above changed the stub's state since the first probe: compare with a probe now)
    assert_eq!(health(&t, &f.pin()).unwrap(), probe(&t, Some(&f.pin())).unwrap().state);
    let e = health(&t, OTHER_PIN).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::ConsentRequired, Some("pin_changed")), "{e:?}");
    let off = Target { host: "127.0.0.1".into(), port: std::net::TcpListener::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port() };
    let e = health(&off, &f.pin()).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::Network, Some("network")), "nothing listens: {e:?}");

    // a name no login can have is refused here, before anything is sent
    let e = Client::new(t.clone(), &f.pin()).login("-not a name", &f.owner_pw).unwrap_err();
    assert_eq!(e.code, ErrorCode::InvalidArgument, "{e:?}");

    // logout ends the session on the server: the old bearer is refused there
    let old = c.session.lock().unwrap().clone().unwrap();
    c.logout();
    assert!(c.signed_in().is_none());
    *c.session.lock().unwrap() = Some(old);
    let e = c.op("host.status", json!({})).unwrap_err();
    assert!(session_gone(&e), "{e:?}");
}

/// A TLS port that answers every request with `answer` and records the paths it was sent: `per_conn[i]` requests on
/// its i-th connection, which it then drops (no close_notify, as a server that lets an idle connection go; `say_close`:
/// the last answer on each says `Connection: close` first).
fn fake_port(tag: &str, answer: Value, per_conn: Vec<usize>, say_close: bool) -> (Target, String, std::thread::JoinHandle<Vec<String>>, PathBuf) {
    fake_port_answering(tag, 200, answer, per_conn, say_close)
}

/// [`fake_port`] answering with `status` (a request body is read whole first, by its length). A `per_conn` of 0 drops
/// that connection as soon as it is accepted (before TLS), as a busy port lets an unsigned one go.
fn fake_port_answering(tag: &str, status: u16, answer: Value, per_conn: Vec<usize>, say_close: bool)
    -> (Target, String, std::thread::JoinHandle<Vec<String>>, PathBuf) {
    fake_port_with(tag, per_conn, say_close, move |_| (status, answer.clone()))
}

/// [`fake_port_answering`] with the `i`-th request (counted over all connections) answered `answer(i)`.
fn fake_port_with(tag: &str, per_conn: Vec<usize>, say_close: bool, answer: impl Fn(usize) -> (u16, Value) + Send + 'static)
    -> (Target, String, std::thread::JoinHandle<Vec<String>>, PathBuf) {
    let dir = temp(tag);
    let id = crate::control::server::tls::load_or_create(&dir, None).unwrap();
    let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    let cfg = id.config.clone();
    let seen = std::thread::spawn(move || {
        let mut paths = Vec::new();
        for max in per_conn {
            let (tcp, _) = listener.accept().unwrap();
            tcp.set_read_timeout(Some(Duration::from_secs(10))).unwrap();
            let mut r = BufReader::new(rustls::StreamOwned::new(rustls::ServerConnection::new(cfg.clone()).unwrap(), tcp));
            for n in 0..max {
                let mut line = String::new();
                if !matches!(r.read_line(&mut line), Ok(n) if n > 0) {
                    break;
                }
                let mut len = 0usize;
                loop {
                    let mut h = String::new();
                    if !matches!(r.read_line(&mut h), Ok(n) if n > 0) || h == "\r\n" {
                        break;
                    }
                    if let Some(v) = h.to_ascii_lowercase().strip_prefix("content-length:") {
                        len = v.trim().parse().unwrap();
                    }
                }
                let mut body = vec![0u8; len];
                if r.read_exact(&mut body).is_err() {
                    break;
                }
                let (status, answer) = answer(paths.len());
                paths.push(line.split(' ').nth(1).unwrap_or_default().to_string());
                let b = serde_json::to_vec(&answer).unwrap();
                let w = r.get_mut();
                let close = if say_close && n + 1 == max { "Connection: close\r\n" } else { "" };
                let _ = write!(w, "HTTP/1.1 {status} {}\r\nContent-Type: application/json\r\n{close}Content-Length: {}\r\n\r\n",
                    if status == 200 { "OK" } else { "Refused" }, b.len());
                let _ = w.write_all(&b);
                let _ = w.flush();
            }
        }
        paths
    });
    (Target { host: "127.0.0.1".into(), port }, id.pin, seen, dir)
}

#[test]
fn the_client_refuses_a_weak_kdf_or_no_channel_binding_before_any_argon2id() {
    let base = json!({"sid": "s1", "snonce": "ab".repeat(32), "salt": "11".repeat(16), "kdf": Kdf::default(), "cbind": proto::CBIND});
    let mut weak = base.clone();
    weak["kdf"] = json!({"alg": "argon2id", "m": 1024, "t": 1, "p": 1});
    let mut short_salt = base.clone();
    short_salt["salt"] = json!("11".repeat(8));
    let mut unbound = base.clone();
    unbound["cbind"] = Value::Null;
    for (tag, ch, why) in [("weak", weak, "kdf_floor"), ("salt", short_salt, "kdf_floor"), ("unbound", unbound, "no_channel_binding")] {
        let (t, pin, seen, dir) = fake_port(tag, ch, vec![usize::MAX], false);
        let c = Client::new(t, &pin);
        let e = c.login("owner", "a long enough password").unwrap_err();
        assert_eq!(e.code, ErrorCode::Refused, "{tag}: {e:?}");
        assert_eq!(e.detail.as_ref().and_then(|d| d.get("reason")).and_then(Value::as_str), Some(why), "{tag}");
        drop(c);
        // login/start only: no proof (no login/finish) went to a server below the floor
        assert_eq!(seen.join().unwrap(), vec![proto::path::LOGIN_START.to_string()], "{tag}");
        let _ = std::fs::remove_dir_all(dir);
    }
}

#[test]
fn a_kept_connection_the_server_let_go_is_opened_again_once() {
    // the port drops the first connection after one answer, silently or after `Connection: close`: the second op
    // finds it gone before any answer (or never uses it) and goes out once, on a new connection
    for say_close in [false, true] {
        let (t, pin, seen, dir) = fake_port("keepalive", json!({"ok": true, "op": "x", "ms": 0, "data": 7}), vec![1, 1], say_close);
        let c = Client::new(t, &pin);
        *c.session.lock().unwrap() = Some("kcs_test".into());
        assert_eq!(c.op("host.one", json!({})).unwrap(), json!(7));
        assert_eq!(c.op("host.two", json!({})).unwrap(), json!(7), "say_close {say_close}");
        drop(c);
        assert_eq!(seen.join().unwrap(), vec!["/v1/op/host.one".to_string(), "/v1/op/host.two".to_string()]);
        let _ = std::fs::remove_dir_all(dir);
    }
}

#[test]
fn a_refusal_that_came_as_200_is_still_a_refusal() {
    // a port that says {ok:false} with status 200: an error with its code, never empty data
    let (t, pin, seen, dir) = fake_port("ok-false", json!({"ok": false, "op": "host.x", "ms": 0, "code": "conflict", "error": "busy with another change"}), vec![1], false);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let e = c.op("host.x", json!({})).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref(), e.message.as_str()), (ErrorCode::Conflict, Some("conflict"), "busy with another change"), "{e:?}");
    drop(c);
    assert_eq!(seen.join().unwrap(), vec!["/v1/op/host.x".to_string()]);
    let _ = std::fs::remove_dir_all(dir);
}

#[test]
fn a_kept_connection_idle_past_the_daemons_wait_is_not_used_again() {
    // the port answers once per connection and then waits: an op after KEEP_IDLE opens a new connection instead of
    // writing into one the daemon is about to close
    let (t, pin, seen, dir) = fake_port("idle", json!({"ok": true, "op": "x", "ms": 0, "data": 1}), vec![1, 1], false);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    assert_eq!(c.op("host.one", json!({})).unwrap(), json!(1));
    c.conn.lock().unwrap().as_mut().expect("kept").last = Instant::now() - KEEP_IDLE - Duration::from_secs(1);
    assert_eq!(c.op("host.two", json!({})).unwrap(), json!(1));
    drop(c);
    assert_eq!(seen.join().unwrap(), vec!["/v1/op/host.one".to_string(), "/v1/op/host.two".to_string()]);
    let _ = std::fs::remove_dir_all(dir);
}

fn wait_event(a: &AdminClient, what: &str, mut pick: impl FnMut(&AdminEvent) -> bool) -> AdminEvent {
    let deadline = Instant::now() + Duration::from_secs(20);
    while Instant::now() < deadline {
        if let Some(ev) = a.next_event(Duration::from_millis(200)).unwrap()
            && pick(&ev)
        {
            return ev;
        }
    }
    panic!("no {what} within 20 s");
}

#[test]
fn kap_over_the_websocket_and_a_reconnect_when_the_game_comes_up() {
    let f = fixture("kap");
    let c = f.owner();

    // the game is down: the host's ops only
    let a = AdminClient::connect_control(&c, "remote-1").unwrap();
    let s = a.session();
    assert_eq!((s.transport, s.server_id.as_str()), (Transport::Ws, "remote-1"));
    assert!(s.ops.iter().any(|o| o == "host.status") && !s.ops.iter().any(|o| o == "players"), "{:?}", s.ops);
    assert_eq!(a.call("host.status", Map::new()).unwrap()["kind"], "stub");
    assert!(a.call("players", Map::new()).is_err(), "game_down");
    assert!(a.is_open());

    // the game comes up: bye{game_up} closes the socket with retry (the hub reconnects)
    f.relay.set_up(Some(1));
    match wait_event(&a, "a close", |e| matches!(e, AdminEvent::Closed { .. })) {
        AdminEvent::Closed { reason, retry } => {
            assert!(retry);
            assert!(reason.contains("game_up"), "{reason}");
        }
        _ => unreachable!(),
    }
    assert!(!a.is_open());
    assert_eq!(a.call("host.status", Map::new()).unwrap_err().code, ErrorCode::AdminUnavailable);
    a.shutdown();

    // the reconnect: Kiln.Admin's ops and its server name; a relayed op and a push
    let a = AdminClient::connect_control(&c, "remote-1").unwrap();
    assert_eq!(a.session().server.name.as_deref(), Some("Test Isle"));
    assert_eq!(a.session().kiln.as_deref(), Some("0.2.0-dev.33.2"));
    assert!(a.session().ops.iter().any(|o| o == "players"));
    assert_eq!(a.call("players", Map::new()).unwrap(), json!({"relayed": "players", "user": "owner"}));
    a.subscribe("chat").unwrap();
    match wait_event(&a, "a push", |e| matches!(e, AdminEvent::Push { .. })) {
        AdminEvent::Push { topic, data, .. } => assert_eq!((topic.as_str(), data), ("chat", json!({"from": "chat"}))),
        _ => unreachable!(),
    }

    // the session ends (logout): the socket's next frame finds it gone and the server closes with 4401
    c.logout();
    assert!(a.call("host.status", Map::new()).is_err());
    match wait_event(&a, "a close", |e| matches!(e, AdminEvent::Closed { .. })) {
        AdminEvent::Closed { reason, .. } => assert!(reason.contains("signed out"), "{reason}"),
        _ => unreachable!(),
    }
    a.shutdown();
    // and a new socket needs a new sign-in
    let e = AdminClient::connect_control(&c, "remote-1").err().unwrap();
    assert!(session_gone(&e), "{e:?}");
}

#[test]
fn an_upload_shows_its_progress_and_an_op_takes_it() {
    let f = fixture("upload");
    let mods = f.dir.join("area-mods");
    std::fs::create_dir_all(&mods).unwrap();
    f.host.set_area(proto::Area::Mods, None, mods.clone());
    let c = f.owner();

    // an upload in chunks: progress from 0 to the size, never backwards; then the op that takes it
    let data: Vec<u8> = (0..UPLOAD_CHUNK * 3 + 1234).map(|i| (i % 251) as u8).collect();
    let total = data.len() as u64;
    let src = f.dir.join("big.kiln");
    std::fs::write(&src, &data).unwrap();

    // no room: the refusal comes before the file (Expect: 100-continue), with what it needs
    f.free.store(crate::control::jail::RESERVE_BYTES + 5, std::sync::atomic::Ordering::SeqCst);
    let mut seen = Vec::new();
    let e = c.upload(&src, &mut |d, t| seen.push((d, t))).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::Refused, Some("disk_full")), "{e:?}");
    assert_eq!(e.detail.as_ref().unwrap()["need"], json!(crate::control::jail::RESERVE_BYTES + total));
    assert_eq!(seen, vec![(0, total)], "not a byte of the file went out");
    f.free.store(u64::MAX, std::sync::atomic::Ordering::SeqCst);

    let mut seen = Vec::new();
    let up = c.upload(&src, &mut |d, t| seen.push((d, t))).unwrap();
    assert_eq!(up.bytes, total);
    assert_eq!(up.sha256, crate::hash::sha256_hex(&data));
    assert_eq!((seen.first(), seen.last()), (Some(&(0, total)), Some(&(total, total))));
    assert!(seen.len() >= 5 && seen.windows(2).all(|w| w[0].0 <= w[1].0 && w[1].1 == total), "{seen:?}");
    // the jail writes on Unix only (the daemon is Linux-only; lane A's tests do the same)
    #[cfg(unix)]
    {
        let r = c.op("host.mods_add", json!({"upload": up.upload, "name": "big.kiln"})).unwrap();
        assert_eq!(r["bytes"], json!(total));
        assert_eq!(std::fs::read(mods.join("big.kiln")).unwrap(), data);
    }
    // a viewer may not upload: refused before the file too
    let v = crate::control::scram::new_verifier("viewer password 1").unwrap();
    c.op("host.user_add", json!({"name": "watcher", "role": "viewer", "verifier": v})).unwrap();
    let w = Client::new(f.target(), &f.pin());
    w.login("watcher", "viewer password 1").unwrap();
    let mut seen = Vec::new();
    assert_eq!(w.upload(&src, &mut |d, t| seen.push((d, t))).unwrap_err().code, ErrorCode::Permission);
    assert_eq!(seen, vec![(0, total)]);
}

#[test]
fn a_download_resumes_with_range() {
    let f = fixture("download");
    let backups = f.dir.join("area-backups");
    std::fs::create_dir_all(&backups).unwrap();
    f.host.set_area(proto::Area::Backups, None, backups.clone());
    let c = f.owner();

    // a download resumed from its .part with Range
    let world: Vec<u8> = (0..300_000u32).map(|i| (i.wrapping_mul(7) % 256) as u8).collect();
    std::fs::write(backups.join("world 1.zip"), &world).unwrap();
    let dest = f.dir.join("got").join("world 1.zip");
    let part = crate::util::with_suffix(&dest, ".part");
    std::fs::create_dir_all(dest.parent().unwrap()).unwrap();
    std::fs::write(&part, &world[..100_000]).unwrap();
    let mut seen = Vec::new();
    assert_eq!(c.download(proto::Area::Backups, "world 1.zip", &dest, &mut |d, t| seen.push((d, t))).unwrap(), 300_000);
    assert_eq!(seen.first(), Some(&(100_000, 300_000)), "resumed at the part's end");
    assert_eq!(seen.last(), Some(&(300_000, 300_000)));
    assert_eq!(std::fs::read(&dest).unwrap(), world);
    assert!(!part.exists());

    // a part the server can't continue (longer than the file): 416, started over
    std::fs::remove_file(&dest).unwrap();
    std::fs::write(&part, vec![0u8; 400_000]).unwrap();
    assert_eq!(c.download(proto::Area::Backups, "world 1.zip", &dest, &mut |_, _| {}).unwrap(), 300_000);
    assert_eq!(std::fs::read(&dest).unwrap(), world);

    // a fresh download, a missing file, a path outside the area
    std::fs::remove_file(&dest).unwrap();
    assert_eq!(c.download(proto::Area::Backups, "world 1.zip", &dest, &mut |_, _| {}).unwrap(), 300_000);
    assert_eq!(c.download(proto::Area::Backups, "nope.zip", &f.dir.join("nope.zip"), &mut |_, _| {}).unwrap_err().code, ErrorCode::NotFound);
    assert_eq!(c.download(proto::Area::Backups, "../state/auth.json", &f.dir.join("x"), &mut |_, _| {}).unwrap_err().code, ErrorCode::InvalidArgument);
}

/// A TCP stand-in in front of `to` that drops the first `drops` connections as soon as they come (as a busy port lets
/// unsigned ones go) and passes the rest through.
fn dropping_proxy(to: &Target, drops: usize) -> Target {
    let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    let up = format!("{}:{}", to.host, to.port);
    std::thread::spawn(move || {
        for (i, tcp) in listener.incoming().enumerate() {
            let Ok(tcp) = tcp else { return };
            if i < drops {
                drop(tcp);
                continue;
            }
            let Ok(server) = std::net::TcpStream::connect(&up) else { return };
            for (mut from, mut to) in [(tcp.try_clone().unwrap(), server.try_clone().unwrap()), (server, tcp)] {
                std::thread::spawn(move || {
                    let _ = std::io::copy(&mut from, &mut to);
                    let _ = to.shutdown(std::net::Shutdown::Write);
                });
            }
        }
    });
    Target { host: "127.0.0.1".into(), port }
}

#[test]
fn a_connection_dropped_before_any_answer_is_tried_again_with_a_wait() {
    // the login: two connections dropped before TLS, the third signs in (the login starts over each time)
    let f = fixture("dropped");
    let t = dropping_proxy(&f.target(), 2);
    let c = Client::new(t.clone(), &f.pin());
    let started = Instant::now();
    c.login("owner", &f.owner_pw).unwrap();
    assert!(started.elapsed() >= DROP_RETRY[0] + DROP_RETRY[1], "it waited between tries: {:?}", started.elapsed());
    assert_eq!(c.op("host.status", json!({})).unwrap()["kind"], "stub");
    // the probe and the list's look too
    let t = dropping_proxy(&f.target(), 1);
    assert_eq!(probe(&t, None).unwrap().pin, f.pin());
    let t = dropping_proxy(&f.target(), 1);
    assert!(health(&t, &f.pin()).is_ok());
    // three drops in a row: the error stands (no answer: unreachable in the page's words)
    let t = dropping_proxy(&f.target(), 3);
    let e = Client::new(t, &f.pin()).login("owner", &f.owner_pw).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::Network, Some("closed")), "{e:?}");

    // an op on a new connection the port dropped is sent again once it answers (and only once)
    let (t, pin, seen, dir) = fake_port("dropped-op", json!({"ok": true, "op": "x", "ms": 0, "data": 5}), vec![0, 1], false);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    assert_eq!(c.op("host.one", json!({})).unwrap(), json!(5));
    drop(c);
    assert_eq!(seen.join().unwrap(), vec!["/v1/op/host.one".to_string()]);
    let _ = std::fs::remove_dir_all(dir);
}

#[test]
fn a_kept_password_is_tried_once_more_a_typed_one_is_not() {
    // a busy port drops a waiting login and answers its finish auth_failed, as it does a wrong password: the launcher's
    // kept password (it worked before) gets a second try; a typed one does not (a typo would count twice)
    let f = fixture("kept");
    let failed = |f: &Fx| f.audit().lines().filter(|l| l.contains("\"login\"") && l.contains("auth_failed")).count();
    let c = Client::new(f.target(), &f.pin());
    // a good one signs in at once (first: three failures make the port's next start wait)
    c.login_kept("owner", &f.owner_pw).unwrap();
    assert_eq!(c.login("owner", "not the password at all").unwrap_err().code, ErrorCode::AuthFailed);
    assert_eq!(failed(&f), 1);
    let e = c.login_kept("owner", "not the password either").unwrap_err();
    assert_eq!(e.code, ErrorCode::AuthFailed, "{e:?}");
    assert_eq!(failed(&f), 3, "the kept password was tried twice");
}

/// The most each of `count`'s values reached while `work` ran (sampled every millisecond on a thread of its own).
fn peaks<const N: usize>(count: impl Fn() -> [usize; N] + Sync, work: impl FnOnce()) -> [usize; N] {
    use std::sync::atomic::{AtomicBool, Ordering};
    let done = AtomicBool::new(false);
    std::thread::scope(|s| {
        let sampler = s.spawn(|| {
            let mut most = [0usize; N];
            while !done.load(Ordering::SeqCst) {
                for (m, v) in most.iter_mut().zip(count()) {
                    *m = (*m).max(v);
                }
                std::thread::sleep(Duration::from_millis(1));
            }
            most
        });
        work();
        done.store(true, Ordering::SeqCst);
        sampler.join().unwrap()
    })
}

#[test]
fn one_client_never_holds_more_connections_than_its_places() {
    // 24 calls at once through one signed-in client and another client of the same server: at most MAX_CONNS
    // connections between them (the port allows a login 16 and refuses the 17th with 503 full), MAX_FRESH of them not
    // signed in yet; every call answered
    let f = fixture("places");
    let (c, c2) = (f.owner(), f.owner());
    let [all, fresh] = peaks(|| [c.open_conns(), c.fresh_conns()], || {
        std::thread::scope(|s| {
            for i in 0..24 {
                let c = if i % 2 == 0 { &c } else { &c2 };
                s.spawn(move || {
                    for _ in 0..6 {
                        c.op("host.status", json!({})).unwrap_or_else(|e| panic!("{e:?}"));
                    }
                });
            }
        });
    });
    assert!((2..=MAX_CONNS).contains(&all), "{all} open at most (the two clients share the server's places)");
    assert!(fresh <= MAX_FRESH, "{fresh} not signed in at most");
    assert_eq!(c.open_conns(), c2.open_conns(), "one server, one count");
    assert!(c.open_conns() <= 2, "only the kept connections stay open");
    assert_eq!(c.fresh_conns(), 0, "a kept connection is signed in: it holds no fresh place");
    // the WebSocket holds a place while it is open (but no fresh one: its 101 signed it in) and gives it back when it ends
    let before = c.open_conns();
    let a = AdminClient::connect_control(&c, "remote-1").unwrap();
    assert_eq!(c.open_conns(), before + 1);
    assert_eq!(c.fresh_conns(), 0);
    a.shutdown();
    let deadline = Instant::now() + Duration::from_secs(5);
    while c.open_conns() > before && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(20));
    }
    assert_eq!(c.open_conns(), before);
}

#[test]
fn a_call_past_the_places_waits_for_one_then_says_busy() {
    let places = Arc::new(Places::default());
    let held: Vec<_> = (0..3).map(|_| places.take(3, Duration::ZERO).unwrap()).collect();
    let e = places.take(3, Duration::from_millis(50)).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::Busy, Some("busy")), "{e:?}");
    // one freed while a call waits: it gets that place
    let p2 = places.clone();
    let waiting = std::thread::spawn(move || p2.take(3, Duration::from_secs(5)).map(|_| ()));
    std::thread::sleep(Duration::from_millis(50));
    drop(held);
    waiting.join().unwrap().unwrap();
    assert_eq!(places.open(), 0);
}

#[test]
fn an_upload_refused_while_it_was_going_out_says_so() {
    // the port's 400 after the file began (too slow: under 16 KiB a minute, or broken off): `upload: broke` for the
    // page's plain words; a 400 before the file is not that
    let (t, pin, seen, dir) = fake_port_answering("upload-slow", 400,
        json!({"ok": false, "code": "bad_request", "error": "the upload is too slow (under 16 KiB a minute)"}), vec![1], true);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let src = dir.join("mod.kiln");
    std::fs::write(&src, vec![3u8; 70_000]).unwrap();
    let e = c.upload(&src, &mut |_, _| {}).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::InvalidArgument, Some("bad_request")), "{e:?}");
    assert_eq!(e.detail.as_ref().and_then(|d| d.get("upload")).and_then(Value::as_str), Some("broke"), "{e:?}");
    drop(c);
    assert_eq!(seen.join().unwrap(), vec![proto::path::UPLOAD.to_string()]);
    let _ = std::fs::remove_dir_all(dir);
}

#[test]
fn a_page_load_and_the_lists_look_stay_well_under_the_ports_unsigned_connections() {
    // what one launcher does when a server's page opens: one sign-in (the calls wait for it), then the page's calls all
    // at once, again and again (a reload), with the servers list looking at the port (`health`), a first contact
    // (`probe`) and the hub's WebSocket. The port takes 16 connections not signed in yet from one address; this
    // launcher keeps to MAX_FRESH of them, so two or three launchers behind one NAT still fit
    let f = fixture("pageload");
    let t = f.target();
    let c = Client::new(t.clone(), &f.pin());
    let conns = f.srv().core.conns.clone();
    let [fresh, all, unsigned] = peaks(|| [c.fresh_conns(), c.open_conns(), conns.unsigned()], || {
        c.login("owner", &f.owner_pw).unwrap();
        std::thread::scope(|s| {
            for _ in 0..8 {
                s.spawn(|| {
                    for _ in 0..4 {
                        c.op("host.status", json!({})).unwrap_or_else(|e| panic!("{e:?}"));
                    }
                });
            }
            s.spawn(|| {
                for _ in 0..12 {
                    health(&t, &f.pin()).unwrap();
                }
            });
            s.spawn(|| {
                for _ in 0..3 {
                    assert_eq!(probe(&t, None).unwrap().pin, f.pin());
                }
            });
            s.spawn(|| {
                for _ in 0..3 {
                    AdminClient::connect_control(&c, "remote-1").unwrap().shutdown();
                }
            });
        });
    });
    assert!(fresh <= MAX_FRESH, "{fresh} fresh at most");
    assert!(all <= MAX_CONNS, "{all} open at most");
    // the port counts a connection it closed a moment after this launcher let go of it: room for that lag, and still
    // half of the port's 16
    assert!(unsigned <= 8, "the port saw {unsigned} unsigned connections from this launcher at most");
    assert_eq!(c.fresh_conns(), 0);
}

/// A TLS port answering one request on each connection with `answers[i]` (status, body) and `Connection: close`; a
/// request that asks `Expect: 100-continue` is answered before its body, as the port refuses an upload.
fn fake_port_each(tag: &str, answers: Vec<(u16, Value)>) -> (Target, String, std::thread::JoinHandle<Vec<String>>, PathBuf) {
    let dir = temp(tag);
    let id = crate::control::server::tls::load_or_create(&dir, None).unwrap();
    let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    let cfg = id.config.clone();
    let seen = std::thread::spawn(move || {
        let mut paths = Vec::new();
        for (status, answer) in answers {
            let (tcp, _) = listener.accept().unwrap();
            tcp.set_read_timeout(Some(Duration::from_secs(10))).unwrap();
            let mut r = BufReader::new(rustls::StreamOwned::new(rustls::ServerConnection::new(cfg.clone()).unwrap(), tcp));
            let mut line = String::new();
            if !matches!(r.read_line(&mut line), Ok(n) if n > 0) {
                continue;
            }
            let (mut len, mut expect) = (0usize, false);
            loop {
                let mut h = String::new();
                if !matches!(r.read_line(&mut h), Ok(n) if n > 0) || h == "\r\n" {
                    break;
                }
                let h = h.to_ascii_lowercase();
                if let Some(v) = h.strip_prefix("content-length:") {
                    len = v.trim().parse().unwrap();
                }
                expect |= h.starts_with("expect:") && h.contains("100-continue");
            }
            if !expect {
                let mut body = vec![0u8; len];
                let _ = r.read_exact(&mut body);
            }
            paths.push(line.split(' ').nth(1).unwrap_or_default().to_string());
            let b = serde_json::to_vec(&answer).unwrap();
            let w = r.get_mut();
            let _ = write!(w, "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: {}\r\n\r\n", b.len());
            let _ = w.write_all(&b);
            let _ = w.flush();
            w.conn.send_close_notify();
            let _ = w.flush();
        }
        paths
    });
    (Target { host: "127.0.0.1".into(), port }, id.pin, seen, dir)
}

#[test]
fn a_server_with_no_place_for_the_login_is_tried_again_after_a_wait_then_said() {
    // 503 `full` (it closes the connection): the port had no place to sign it in (full, or the login's 16 held from
    // elsewhere) and did nothing. Tried again after each of FULL_RETRY's waits; a place then: answered
    let full = json!({"ok": false, "code": "full", "error": "the server is full; try again"});
    let ok = json!({"ok": true, "op": "x", "ms": 0, "data": 9});
    let (t, pin, seen, dir) = fake_port_each("full-then-room", vec![(503, full.clone()), (200, ok)]);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let started = Instant::now();
    assert_eq!(c.op("host.mods", json!({})).unwrap(), json!(9));
    assert!(started.elapsed() >= FULL_RETRY[0], "it waited: {:?}", started.elapsed());
    drop(c);
    assert_eq!(seen.join().unwrap(), vec!["/v1/op/host.mods".to_string(); 2]);
    let _ = std::fs::remove_dir_all(dir);

    // still full after every wait: the error stands (`full`, for the page's plain words), tried 1 + FULL_RETRY times
    let (t, pin, seen, dir) = fake_port_each("full", vec![(503, full.clone()); 1 + FULL_RETRY.len()]);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let started = Instant::now();
    let e = c.op("host.mods", json!({})).unwrap_err();
    assert!(started.elapsed() >= FULL_RETRY.iter().sum::<Duration>(), "{:?}", started.elapsed());
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::Busy, Some("full")), "{e:?}");
    assert!(full_of(&e), "{e:?}");
    drop(c);
    assert_eq!(seen.join().unwrap().len(), 1 + FULL_RETRY.len());
    let _ = std::fs::remove_dir_all(dir);

    // `busy` (ops in flight, a host's task under way) keeps the connection and did nothing: sent again on that same
    // connection after each of BUSY_RETRY's waits, then the error stands; never `full`, never a new connection
    let busy_answer = json!({"ok": false, "code": "busy", "error": "a task is under way"});
    let (t, pin, seen, dir) = fake_port_answering("op-busy", 503, busy_answer.clone(), vec![1 + BUSY_RETRY.len()], false);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let started = Instant::now();
    let e = c.op("host.start", json!({})).unwrap_err();
    assert!(started.elapsed() >= BUSY_RETRY.iter().sum::<Duration>(), "{:?}", started.elapsed());
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::Busy, Some("busy")), "{e:?}");
    assert!(!full_of(&e), "{e:?}");
    drop(c);
    assert_eq!(seen.join().unwrap(), vec!["/v1/op/host.start".to_string(); 1 + BUSY_RETRY.len()], "all on the one connection");
    let _ = std::fs::remove_dir_all(dir);
    // and answered when the port has room on the next try, still on that connection
    let ok = json!({"ok": true, "op": "host.start", "ms": 0, "data": {"task": "t1"}});
    let (t, pin, seen, dir) = fake_port_with("busy-then-room", vec![2], false, move |i| if i == 0 { (503, busy_answer.clone()) } else { (200, ok.clone()) });
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let started = Instant::now();
    assert_eq!(c.op("host.start", json!({})).unwrap()["task"], "t1");
    assert!(started.elapsed() >= BUSY_RETRY[0], "{:?}", started.elapsed());
    drop(c);
    assert_eq!(seen.join().unwrap().len(), 2);
    let _ = std::fs::remove_dir_all(dir);

    // a download and an upload (before any byte of the file) are tried again the same way
    let (t, pin, seen, dir) = fake_port_each("full-transfers", vec![(503, full.clone()), (404, json!({"ok": false, "code": "not_found", "error": "no such file"})),
        (503, full), (413, json!({"ok": false, "code": "too_large", "error": "too large"}))]);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let e = c.download(proto::Area::Backups, "b.tar.zst", &dir.join("b.tar.zst"), &mut |_, _| {}).unwrap_err();
    assert_eq!(port_code(&e).as_deref(), Some("not_found"), "the second try's answer: {e:?}");
    let src = dir.join("up.kiln");
    std::fs::write(&src, vec![1u8; 1000]).unwrap();
    let e = c.upload(&src, &mut |_, _| {}).unwrap_err();
    assert_eq!(port_code(&e).as_deref(), Some("too_large"), "the second try's answer: {e:?}");
    drop(c);
    assert_eq!(seen.join().unwrap().len(), 4);
    let _ = std::fs::remove_dir_all(dir);

    // every refusal of an upload closes (its body is not read): the port's 64 uploads waiting for an op is `busy` that
    // closes. Only `full` is a lack of places: this is not tried again (an older port's `busy` that closed for "full"
    // is not either: no released port ever sent it)
    let (t, pin, seen, dir) = fake_port_each("uploads-waiting",
        vec![(503, json!({"ok": false, "code": "busy", "error": "64 uploads are waiting for an op already; use or let them expire first"}))]);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let src = dir.join("up.kiln");
    std::fs::write(&src, vec![1u8; 1000]).unwrap();
    let e = c.upload(&src, &mut |_, _| {}).unwrap_err();
    assert_eq!(port_code(&e).as_deref(), Some("busy"), "{e:?}");
    assert!(!full_of(&e), "{e:?}");
    drop(c);
    assert_eq!(seen.join().unwrap().len(), 1);
    let _ = std::fs::remove_dir_all(dir);
}

fn full_of(e: &Error) -> bool {
    super::full(e)
}

#[test]
fn an_upload_signed_out_on_the_way_says_so_and_is_not_sent_again() {
    // the port's 401 "signed out" after the file began (its login or token removed, its session ended: control-port.md
    // section 3): `upload: signedOut` for the page's plain words, and not a session to sign in again for on its own
    let (t, pin, seen, dir) = fake_port_answering("upload-out", 401, json!({"ok": false, "code": "auth_required", "error": "signed out"}), vec![1], true);
    let c = Client::new(t, &pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let src = dir.join("mod.kiln");
    std::fs::write(&src, vec![3u8; 70_000]).unwrap();
    let e = c.upload(&src, &mut |_, _| {}).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::AuthFailed, Some("auth_required")), "{e:?}");
    assert_eq!(e.detail.as_ref().and_then(|d| d.get("upload")).and_then(Value::as_str), Some("signedOut"), "{e:?}");
    assert!(!session_gone(&e), "the file is not sent again on its own");
    drop(c);
    assert_eq!(seen.join().unwrap(), vec![proto::path::UPLOAD.to_string()]);
    let _ = std::fs::remove_dir_all(dir);
    // a 401 before the file (a session that ended meanwhile) is the usual "sign in again and retry"
    assert!(session_gone(&port_error(401, None, br#"{"ok": false, "code": "auth_required", "error": "the session ended; sign in again"}"#)));
    assert!(session_gone(&port_error(401, None, br#"{"ok": false, "code": "auth_required", "error": "signed out"}"#)));
}

#[test]
fn a_download_cut_on_the_way_says_so_and_keeps_what_came() {
    // the port cuts a download within a second of its login or token going (control-port.md section 3): the body ends
    // early. `download: cut` for the page; what came stays in the part file for the next try to resume
    let dir = temp("cut");
    let id = crate::control::server::tls::load_or_create(&dir, None).unwrap();
    let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    let cfg = id.config.clone();
    let port_side = std::thread::spawn(move || {
        let (tcp, _) = listener.accept().unwrap();
        tcp.set_read_timeout(Some(Duration::from_secs(10))).unwrap();
        let mut r = BufReader::new(rustls::StreamOwned::new(rustls::ServerConnection::new(cfg).unwrap(), tcp));
        loop {
            let mut h = String::new();
            if !matches!(r.read_line(&mut h), Ok(n) if n > 0) || h == "\r\n" {
                break;
            }
        }
        let w = r.get_mut();
        let _ = write!(w, "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 1000000\r\nConnection: close\r\n\r\n");
        let _ = w.write_all(&[7u8; 100_000]);
        let _ = w.flush();
        // dropped without close_notify, as a cut connection
    });
    let c = Client::new(Target { host: "127.0.0.1".into(), port }, &id.pin);
    *c.session.lock().unwrap() = Some("kcs_test".into());
    let dest = dir.join("out").join("save.tar.zst");
    let mut last = (0, 0);
    let e = c.download(proto::Area::Backups, "save.tar.zst", &dest, &mut |d, t| last = (d, t)).unwrap_err();
    port_side.join().unwrap();
    assert_eq!(e.code, ErrorCode::Network, "{e:?}");
    let d = e.detail.clone().unwrap_or_default();
    assert_eq!((d["download"].as_str(), d["at"].as_u64(), d["total"].as_u64()), (Some("cut"), Some(100_000), Some(1_000_000)), "{e:?}");
    assert!(!session_gone(&e));
    assert_eq!(last, (100_000, 1_000_000));
    assert!(!dest.exists());
    assert_eq!(std::fs::metadata(crate::util::with_suffix(&dest, ".part")).unwrap().len(), 100_000, "what came is kept");
    assert_eq!(c.fresh_conns(), 0);
    let _ = std::fs::remove_dir_all(dir);
}

#[test]
fn the_real_port_with_no_place_for_a_login_is_tried_again_then_said_full() {
    // lane A's port with one signed-in connection per login: the owner holds it, so another client of the same login
    // signs in (the session is good) but its requests find no place: 503 `full`, closing. Tried again on new
    // connections after each of FULL_RETRY's waits, then `full` stands; once the place is free, the call goes through
    let f = fixture_with("full-real", |cfg| cfg.limits.connections_per_login = 1);
    let c = f.owner();
    assert_eq!(c.op("host.status", json!({})).unwrap()["kind"], "stub");
    let c2 = Client::new(f.target(), &f.pin());
    c2.login("owner", &f.owner_pw).unwrap();
    let started = Instant::now();
    let e = c2.op("host.status", json!({})).unwrap_err();
    assert!(started.elapsed() >= FULL_RETRY.iter().sum::<Duration>(), "{:?}", started.elapsed());
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::Busy, Some("full")), "{e:?}");
    assert!(full_of(&e) && !busy(&e), "{e:?}");
    assert!(e.message.contains("1 connections open already"), "{e:?}");
    // the owner's connection ends: the next try finds its place
    drop(c);
    assert_eq!(c2.op("host.status", json!({})).unwrap()["kind"], "stub");
    assert_eq!(c2.fresh_conns(), 0);
}

#[test]
fn an_op_the_real_port_answers_busy_goes_again_on_its_connection_after_a_wait() {
    // ops in flight (control-port.md section 2.1), here one per login: a slow relayed op holds it; the next op gets
    // 503 `busy` (the connection stays), waits and goes again; it goes through once the slow one ended, and the
    // refusal stands when it never does. The same over the hub's WebSocket (`res{code: busy}`)
    let f = fixture_with("busy-real", |cfg| cfg.limits.ops_per_login = 1);
    f.relay.set_up(Some(1));
    let c = f.owner();
    std::thread::scope(|s| {
        let slow = s.spawn(|| c.op("slow", json!({"ms": 1200})));
        f.relay.wait_slow(1);
        let started = Instant::now();
        assert_eq!(c.op("players", json!({})).unwrap_or_else(|e| panic!("{e:?}"))["relayed"], "players");
        assert!(started.elapsed() >= BUSY_RETRY[0], "it waited for the slow op: {:?}", started.elapsed());
        assert_eq!(slow.join().unwrap().unwrap()["relayed"], "slow");
    });
    std::thread::scope(|s| {
        let slow = s.spawn(|| c.op("slow", json!({"ms": 4000})));
        f.relay.wait_slow(2);
        let started = Instant::now();
        let e = c.op("players", json!({})).unwrap_err();
        assert!(started.elapsed() >= BUSY_RETRY.iter().sum::<Duration>(), "{:?}", started.elapsed());
        assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::Busy, Some("busy")), "{e:?}");
        assert!(!full_of(&e), "{e:?}");
        assert!(e.message.contains("requests in flight"), "{e:?}");
        slow.join().unwrap().unwrap();
    });
    let a = AdminClient::connect_control(&c, "remote-1").unwrap();
    std::thread::scope(|s| {
        let slow = s.spawn(|| c.op("slow", json!({"ms": 1200})));
        f.relay.wait_slow(3);
        let started = Instant::now();
        assert_eq!(a.call("players", Map::new()).unwrap_or_else(|e| panic!("{e:?}"))["relayed"], "players");
        assert!(started.elapsed() >= BUSY_RETRY[0], "{:?}", started.elapsed());
        slow.join().unwrap().unwrap();
    });
    a.shutdown();
}

#[test]
fn a_login_removed_while_signed_in_is_signed_out_and_cannot_sign_in_again() {
    // the owner removes a login while its launcher is signed in: that launcher's next request finds its connection
    // signed out. With no unsigned place left for its address the port answers 401 "signed out" and closes; either way
    // it is `auth_required`, so the launcher signs in again once (commands/control.rs `with_client`), which the port
    // refuses, and the page asks for the password
    let f = fixture_with("signed-out", |cfg| cfg.limits.connections_per_ip_unauthed = 2);
    let owner = f.owner();
    let pw = "friend's long password";
    let v = crate::control::scram::new_verifier(pw).unwrap();
    owner.op("host.user_add", json!({"name": "friend", "role": "operator", "verifier": v})).unwrap();
    let friend = Client::new(f.target(), &f.pin());
    friend.login("friend", pw).unwrap();
    assert_eq!(friend.op("host.status", json!({})).unwrap()["kind"], "stub");
    // the owner's kept connection is fresh (the next op goes on it, signed in), then two connections that never sign in
    // hold this address's unsigned places
    owner.op("host.status", json!({})).unwrap();
    let held: Vec<_> = (0..2).map(|_| TcpStream::connect(f.srv().addr).unwrap()).collect();
    let deadline = Instant::now() + Duration::from_secs(5);
    while f.srv().core.conns.unsigned() < 2 {
        assert!(Instant::now() < deadline, "the port counts {} unsigned connections", f.srv().core.conns.unsigned());
        std::thread::sleep(Duration::from_millis(10));
    }
    owner.op("host.user_remove", json!({"name": "friend"})).unwrap();
    let e = friend.op("host.status", json!({})).unwrap_err();
    assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::AuthFailed, Some("auth_required")), "{e:?}");
    assert_eq!(e.message, "signed out");
    assert!(session_gone(&e), "the launcher signs in again once: {e:?}");
    drop(held);
    let e = friend.login("friend", pw).unwrap_err();
    assert_eq!(e.code, ErrorCode::AuthFailed, "{e:?}");
}

#[test]
fn too_many_logins_from_one_network_say_how_long_to_wait() {
    // the port's login starts come from each site's own bucket (one here, refilled once a second): past it, 429 "too
    // many logins from this network; wait" with the site's own wait in `Retry-After`, which the error carries for the
    // page (`detail.retryAfter`); a kept password is not tried again over it
    let f = fixture_with("starts", |cfg| {
        cfg.limits.site_starts_burst = 1;
        cfg.limits.site_starts_per_s = 1;
        cfg.limits.login_starts_per_s = 1;
    });
    let c = Client::new(f.target(), &f.pin());
    let mut conn = c.open().unwrap();
    let (_, start) = ClientLogin::new("owner", "x").unwrap();
    let _: LoginChallenge = c.post_on(&mut conn, path::LOGIN_START, &start, None).unwrap();
    for e in [
        c.post_on::<_, LoginChallenge>(&mut conn, path::LOGIN_START, &ClientLogin::new("owner", "x").unwrap().1, None).unwrap_err(),
        c.login_kept("owner", &f.owner_pw).unwrap_err(),
    ] {
        assert_eq!((e.code, port_code(&e).as_deref()), (ErrorCode::Busy, Some("rate_limited")), "{e:?}");
        assert!(e.message.contains("from this network"), "{e:?}");
        assert!(e.detail.as_ref().and_then(|d| d.get("retryAfter")).and_then(Value::as_u64).is_some_and(|s| s >= 1), "{e:?}");
    }
}
