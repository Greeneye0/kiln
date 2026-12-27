//! The daemon over real loopback TLS: logins (and a TLS-terminating relay that must fail), limits, roles over the
//! WebSocket and REST, tokens, files and the jail, health. Clients here are minimal (HTTP/1.1 by hand, rustls that
//! records the certificate); lane D's `control::client` is the real one.

use super::stub::StubHost;
use super::*;
use crate::control::proto::{LoginChallenge, LoginOk};
use crate::control::scram::ClientLogin;
use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::pki_types::{CertificateDer, ServerName, UnixTime};
use rustls::{DigitallySignedStruct, SignatureScheme};
use std::sync::Mutex;
use std::time::Duration;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio_rustls::client::TlsStream;

// lane B: the relay against a mock Kiln.Admin, and a real host backend behind the port
#[cfg(unix)]
mod hosts;
mod relay;

// ---------------------------------------------------------------------------------------------------------------
// Test clients

/// Accepts any certificate (the launcher's first link) and records it; the handshake's signature is still checked.
#[derive(Debug)]
struct AnyCert {
    seen: Arc<Mutex<Option<Vec<u8>>>>,
    provider: Arc<rustls::crypto::CryptoProvider>,
}

impl ServerCertVerifier for AnyCert {
    fn verify_server_cert(&self, end: &CertificateDer<'_>, _: &[CertificateDer<'_>], _: &ServerName<'_>, _: &[u8], _: UnixTime) -> std::result::Result<ServerCertVerified, rustls::Error> {
        *self.seen.lock().unwrap() = Some(end.as_ref().to_vec());
        Ok(ServerCertVerified::assertion())
    }
    fn verify_tls12_signature(&self, m: &[u8], c: &CertificateDer<'_>, d: &DigitallySignedStruct) -> std::result::Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls12_signature(m, c, d, &self.provider.signature_verification_algorithms)
    }
    fn verify_tls13_signature(&self, m: &[u8], c: &CertificateDer<'_>, d: &DigitallySignedStruct) -> std::result::Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls13_signature(m, c, d, &self.provider.signature_verification_algorithms)
    }
    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        self.provider.signature_verification_algorithms.supported_schemes()
    }
}

fn client_config(seen: Arc<Mutex<Option<Vec<u8>>>>, tls12_too: bool) -> Arc<rustls::ClientConfig> {
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let versions: &[&rustls::SupportedProtocolVersion] = if tls12_too { &[&rustls::version::TLS13, &rustls::version::TLS12] } else { &[&rustls::version::TLS13] };
    Arc::new(
        rustls::ClientConfig::builder_with_provider(provider.clone())
            .with_protocol_versions(versions)
            .unwrap()
            .dangerous()
            .with_custom_certificate_verifier(Arc::new(AnyCert { seen, provider }))
            .with_no_client_auth(),
    )
}

struct Client {
    tls: TlsStream<TcpStream>,
    seen: Arc<Mutex<Option<Vec<u8>>>>,
}

async fn connect(addr: SocketAddr) -> std::io::Result<Client> {
    let seen = Arc::new(Mutex::new(None));
    let tcp = TcpStream::connect(addr).await?;
    let tls = tokio_rustls::TlsConnector::from(client_config(seen.clone(), false)).connect(ServerName::try_from("localhost").unwrap(), tcp).await?;
    Ok(Client { tls, seen })
}

impl Client {
    fn cb(&self) -> [u8; 32] {
        let mut cb = [0u8; 32];
        self.tls.get_ref().1.export_keying_material(&mut cb, proto::EXPORTER_LABEL, Some(&[])).unwrap();
        cb
    }

    fn pin(&self) -> String {
        proto::pin_of_cert(self.seen.lock().unwrap().as_ref().unwrap()).unwrap()
    }

    async fn send(&mut self, method: &str, path: &str, headers: &[(&str, String)], body: &[u8]) -> Resp {
        http(&mut self.tls, method, path, headers, body).await
    }

    async fn json(&mut self, method: &str, path: &str, bearer: Option<&str>, body: &Value) -> Resp {
        let mut h = vec![("Content-Type", "application/json".to_string())];
        if let Some(b) = bearer {
            h.push(("Authorization", format!("Bearer {b}")));
        }
        let body = if body.is_null() { Vec::new() } else { serde_json::to_vec(body).unwrap() };
        self.send(method, path, &h, &body).await
    }

    async fn op(&mut self, bearer: &str, op: &str, args: Value) -> Resp {
        self.json("POST", &format!("/v1/op/{op}"), Some(bearer), &args).await
    }
}

#[derive(Debug)]
struct Resp {
    status: u16,
    headers: Vec<(String, String)>,
    body: Vec<u8>,
}

impl Resp {
    fn json(&self) -> Value {
        serde_json::from_slice(&self.body).unwrap_or(Value::Null)
    }
    fn header(&self, name: &str) -> Option<&str> {
        self.headers.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)).map(|(_, v)| v.as_str())
    }
}

/// One HTTP/1.1 exchange by hand (Content-Length bodies only, as the daemon sends).
async fn http<S: AsyncRead + AsyncWrite + Unpin>(s: &mut S, method: &str, path: &str, headers: &[(&str, String)], body: &[u8]) -> Resp {
    let mut req = format!("{method} {path} HTTP/1.1\r\nHost: localhost\r\nContent-Length: {}\r\n", body.len());
    for (k, v) in headers {
        req.push_str(&format!("{k}: {v}\r\n"));
    }
    req.push_str("\r\n");
    s.write_all(req.as_bytes()).await.unwrap();
    s.write_all(body).await.unwrap();
    s.flush().await.unwrap();
    let mut buf = Vec::new();
    let mut tmp = [0u8; 8192];
    let head_end = loop {
        if let Some(p) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
            break p;
        }
        let n = s.read(&mut tmp).await.unwrap();
        assert!(n > 0, "connection closed before a response");
        buf.extend_from_slice(&tmp[..n]);
    };
    let head = String::from_utf8_lossy(&buf[..head_end]).into_owned();
    let mut lines = head.split("\r\n");
    let status: u16 = lines.next().unwrap().split(' ').nth(1).unwrap().parse().unwrap();
    let headers: Vec<(String, String)> = lines.filter_map(|l| l.split_once(':')).map(|(k, v)| (k.trim().to_string(), v.trim().to_string())).collect();
    let len: usize = headers.iter().find(|(k, _)| k.eq_ignore_ascii_case("content-length")).map(|(_, v)| v.parse().unwrap()).unwrap_or(0);
    let mut body = buf[head_end + 4..].to_vec();
    while body.len() < len {
        let n = s.read(&mut tmp).await.unwrap();
        assert!(n > 0, "connection closed inside a body");
        body.extend_from_slice(&tmp[..n]);
    }
    body.truncate(len);
    Resp { status, headers, body }
}

/// A full login on one connection; `Err` with the refusal.
async fn login_on(c: &mut Client, user: &str, password: &str) -> std::result::Result<LoginOk, Resp> {
    let (login, start) = ClientLogin::new(user, password).unwrap();
    let r = c.json("POST", proto::path::LOGIN_START, None, &serde_json::to_value(&start).unwrap()).await;
    if r.status != 200 {
        return Err(r);
    }
    let ch: LoginChallenge = serde_json::from_slice(&r.body).unwrap();
    let cb = c.cb();
    let (fin, proof) = tokio::task::block_in_place(|| login.finish(&ch, &cb)).unwrap();
    let r = c.json("POST", proto::path::LOGIN_FINISH, None, &serde_json::to_value(&fin).unwrap()).await;
    if r.status != 200 {
        return Err(r);
    }
    let ok: LoginOk = serde_json::from_slice(&r.body).unwrap();
    proof.verify(&ok).expect("the server knows the verifier");
    Ok(ok)
}

async fn login(addr: SocketAddr, user: &str, password: &str) -> std::result::Result<LoginOk, Resp> {
    login_on(&mut connect(addr).await.unwrap(), user, password).await
}

// ---------------------------------------------------------------------------------------------------------------
// Fixture

struct Fixture {
    dir: PathBuf,
    host: Arc<StubHost>,
    srv: ServerHandle,
    owner_pw: String,
}

impl Drop for Fixture {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

fn temp(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("km-ctl-srv-{tag}-{}-{}", std::process::id(), proto::hex(&crate::control::scram::random::<4>().unwrap())));
    std::fs::create_dir_all(&d).unwrap();
    d
}

async fn fixture_with(tag: &str, relay: Option<Arc<dyn Relay>>, tweak: impl FnOnce(&mut Config)) -> Fixture {
    let dir = temp(tag);
    let mut cfg = Config::new(&dir.join("state"), "127.0.0.1:0".parse().unwrap());
    cfg.password_file = Some(dir.join("control-password.txt"));
    tweak(&mut cfg);
    let init = init_state(&cfg, None).unwrap();
    let owner_pw = init.generated_password.expect("a generated password at first start");
    let host = StubHost::new();
    let srv = Server::bind(cfg, host.clone(), relay).await.unwrap().spawn();
    assert_eq!(srv.pin, init.pin);
    Fixture { dir, host, srv, owner_pw }
}

async fn fixture(tag: &str) -> Fixture {
    fixture_with(tag, None, |_| {}).await
}

/// Adds a login through the owner's session; the verifier is made on the "client".
async fn add_login(f: &Fixture, owner: &str, name: &str, role: &str, pw: &str) {
    let v = crate::control::scram::new_verifier(pw).unwrap();
    let r = connect(f.srv.addr).await.unwrap().op(owner, "host.user_add", json!({"name": name, "role": role, "verifier": v})).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
}

// ---------------------------------------------------------------------------------------------------------------
// TLS and the channel binding

fn pump(c: &mut rustls::ClientConnection, s: &mut rustls::ServerConnection) {
    for _ in 0..20 {
        let mut buf = Vec::new();
        while c.wants_write() {
            c.write_tls(&mut buf).unwrap();
        }
        let mut rd = &buf[..];
        while !rd.is_empty() {
            s.read_tls(&mut rd).unwrap();
            s.process_new_packets().unwrap();
        }
        let mut buf = Vec::new();
        while s.wants_write() {
            s.write_tls(&mut buf).unwrap();
        }
        let mut rd = &buf[..];
        while !rd.is_empty() {
            c.read_tls(&mut rd).unwrap();
            c.process_new_packets().unwrap();
        }
        if !c.is_handshaking() && !s.is_handshaking() && !c.wants_write() && !s.wants_write() {
            return;
        }
    }
    panic!("the handshake did not finish");
}

macro_rules! exporter_of {
    ($c:expr) => {{
        let mut cb = [0u8; 32];
        $c.export_keying_material(&mut cb, proto::EXPORTER_LABEL, Some(&[])).unwrap();
        cb
    }};
}

/// The spike the plan left to this lane: rustls' exporter is the same on both ends of one connection, and differs
/// across a relay that terminates TLS (two connections).
#[test]
fn exporter_matches_and_a_relay_differs() {
    let d = temp("exporter");
    let server_id = tls::load_or_create(&d.join("srv"), None).unwrap();
    let relay_id = tls::load_or_create(&d.join("relay"), None).unwrap();
    let name = ServerName::try_from("localhost").unwrap();
    let seen = Arc::new(Mutex::new(None));
    // direct
    let mut c = rustls::ClientConnection::new(client_config(seen.clone(), false), name.clone()).unwrap();
    let mut s = rustls::ServerConnection::new(server_id.config.clone()).unwrap();
    pump(&mut c, &mut s);
    assert_eq!(c.protocol_version(), Some(rustls::ProtocolVersion::TLSv1_3));
    let (cc, sc) = (exporter_of!(c), exporter_of!(s));
    assert_eq!(cc, sc, "both ends agree");
    assert_eq!(proto::pin_of_cert(seen.lock().unwrap().as_ref().unwrap()).unwrap(), server_id.pin);
    // through a relay: client <-> relay, relay <-> server
    let mut c1 = rustls::ClientConnection::new(client_config(seen.clone(), false), name.clone()).unwrap();
    let mut r1 = rustls::ServerConnection::new(relay_id.config.clone()).unwrap();
    pump(&mut c1, &mut r1);
    let mut r2 = rustls::ClientConnection::new(client_config(seen.clone(), false), name.clone()).unwrap();
    let mut s2 = rustls::ServerConnection::new(server_id.config.clone()).unwrap();
    pump(&mut r2, &mut s2);
    assert_ne!(exporter_of!(c1), exporter_of!(s2), "the client's cb is not the server's");
    assert_ne!(exporter_of!(c1), cc, "every connection has its own");
    // the server refuses TLS 1.2
    let mut c12 = rustls::ClientConnection::new(
        Arc::new(
            rustls::ClientConfig::builder_with_provider(Arc::new(rustls::crypto::ring::default_provider()))
                .with_protocol_versions(&[&rustls::version::TLS12])
                .unwrap()
                .dangerous()
                .with_custom_certificate_verifier(Arc::new(AnyCert { seen: seen.clone(), provider: Arc::new(rustls::crypto::ring::default_provider()) }))
                .with_no_client_auth(),
        ),
        name,
    )
    .unwrap();
    let mut s12 = rustls::ServerConnection::new(server_id.config.clone()).unwrap();
    let mut buf = Vec::new();
    while c12.wants_write() {
        c12.write_tls(&mut buf).unwrap();
    }
    let mut rd = &buf[..];
    s12.read_tls(&mut rd).unwrap();
    assert!(s12.process_new_packets().is_err(), "TLS 1.2 is refused");
    let _ = std::fs::remove_dir_all(&d);
}

// ---------------------------------------------------------------------------------------------------------------
// Login

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn real_login_over_loopback_tls() {
    let f = fixture("login").await;
    let mut c = connect(f.srv.addr).await.unwrap();
    assert_eq!(c.pin(), f.srv.pin, "the pin is the certificate's key");
    let ok = login_on(&mut c, "owner", &f.owner_pw).await.unwrap();
    assert_eq!(ok.role, Role::Owner);
    assert_eq!(ok.user, "owner");
    assert!(ok.session.starts_with("kcs_") && ok.session.len() == 47);
    assert!(crate::util::parse_rfc3339(&ok.expires_at).unwrap() > crate::util::now_unix() + 11 * 3600);
    // the session works on another connection too
    let mut c2 = connect(f.srv.addr).await.unwrap();
    let r = c2.op(&ok.session, "host.status", json!({})).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
    let v = r.json();
    assert_eq!(v["ok"], true);
    assert_eq!(v["data"]["kind"], "stub");
    assert_eq!(v["data"]["control"]["user"], "owner");
    assert_eq!(v["data"]["control"]["role"], "owner");
    // the generated password was written once, 0600
    let file = std::fs::read_to_string(f.dir.join("control-password.txt")).unwrap();
    assert_eq!(file.trim(), f.owner_pw);
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        assert_eq!(std::fs::metadata(f.dir.join("control-password.txt")).unwrap().permissions().mode() & 0o777, 0o600);
        assert_eq!(std::fs::metadata(f.dir.join("state/auth.json")).unwrap().permissions().mode() & 0o777, 0o600);
    }
    // logout ends it
    let r = c2.json("POST", proto::path::LOGOUT, Some(&ok.session), &Value::Null).await;
    assert_eq!(r.status, 200);
    let r = c2.op(&ok.session, "host.status", json!({})).await;
    assert_eq!(r.status, 401);
    assert_eq!(r.json()["code"], "auth_required");
    // no bearer, a junk bearer: refused, and the connection stays open (the body was read first)
    let r = c2.json("POST", "/v1/op/host.status", None, &json!({"a": "b".repeat(4000)})).await;
    assert_eq!(r.status, 401);
    assert!(r.header("connection").is_none());
    let r = c2.op("kcs_AAAA", "host.status", json!({})).await;
    assert_eq!(r.status, 401);
    assert_eq!(c2.json("GET", proto::path::HEALTH, None, &Value::Null).await.status, 200);
    // the audit log has both logins' outcome and never a secret
    let audit = std::fs::read_to_string(f.dir.join("state/audit.jsonl")).unwrap();
    assert!(audit.contains("\"op\":\"login\""));
    assert!(!audit.contains(&f.owner_pw) && !audit.contains(&ok.session));
}

/// A TLS-terminating proxy in the middle (its own certificate, its own connection to the server): the login fails
/// with `auth_failed`, though everything else passes through.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn relay_in_the_middle_is_refused() {
    let f = fixture("relay").await;
    let relay_dir = f.dir.join("relay");
    let relay_id = tls::load_or_create(&relay_dir, None).unwrap();
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let relay_addr = listener.local_addr().unwrap();
    let upstream = f.srv.addr;
    let acceptor = tokio_rustls::TlsAcceptor::from(relay_id.config.clone());
    tokio::spawn(async move {
        loop {
            let Ok((tcp, _)) = listener.accept().await else { return };
            let acceptor = acceptor.clone();
            tokio::spawn(async move {
                let Ok(mut down) = acceptor.accept(tcp).await else { return };
                let Ok(mut up) = connect(upstream).await else { return };
                let _ = tokio::io::copy_bidirectional(&mut down, &mut up.tls).await;
            });
        }
    });
    let mut c = connect(relay_addr).await.unwrap();
    assert_ne!(c.pin(), f.srv.pin, "the client sees the relay's key (a pinned launcher would stop here)");
    let r = c.json("GET", proto::path::HEALTH, None, &Value::Null).await;
    assert_eq!(r.status, 200, "the relay passes plain requests");
    let e = login_on(&mut c, "owner", &f.owner_pw).await.unwrap_err();
    assert_eq!(e.status, 401);
    assert_eq!(e.json()["code"], "auth_failed");
    // the same password works directly
    login(f.srv.addr, "owner", &f.owner_pw).await.unwrap();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn unknown_user_looks_like_a_wrong_password() {
    let f = fixture("unknown").await;
    let mut c = connect(f.srv.addr).await.unwrap();
    let start = |user: &str| json!({"user": user, "cnonce": "ab".repeat(32), "cbind": "tls-exporter"});
    let a1 = c.json("POST", proto::path::LOGIN_START, None, &start("nobody")).await.json();
    let a2 = c.json("POST", proto::path::LOGIN_START, None, &start("nobody")).await.json();
    let k = c.json("POST", proto::path::LOGIN_START, None, &start("owner")).await.json();
    let keys = |v: &Value| v.as_object().unwrap().keys().cloned().collect::<Vec<_>>();
    assert_eq!(keys(&a1), keys(&k), "the same fields");
    assert_eq!(a1["salt"].as_str().unwrap().len(), k["salt"].as_str().unwrap().len());
    assert_eq!(a1["kdf"], k["kdf"]);
    assert_eq!(a1["salt"], a2["salt"], "an unknown user's salt is stable");
    assert_ne!(a1["sid"], a2["sid"]);
    assert_ne!(a1["snonce"], a2["snonce"]);
    let unknown = login_on(&mut c, "nobody", "whatever password").await.unwrap_err();
    let wrong = login_on(&mut c, "owner", "not the password!").await.unwrap_err();
    assert_eq!((unknown.status, unknown.json()), (wrong.status, wrong.json()), "the same refusal");
    assert_eq!(wrong.json()["code"], "auth_failed");
    // a finish without a start, or used twice, is the same refusal
    let r = c.json("POST", proto::path::LOGIN_FINISH, None, &json!({"sid": "00", "proof": "00"})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (401, json!("auth_failed")));
    // a start that does not bind the channel is refused at once
    let r = c.json("POST", proto::path::LOGIN_START, None, &json!({"user": "owner", "cnonce": "ab".repeat(32), "cbind": "none"})).await;
    assert_eq!(r.status, 400);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn backoff_429_with_retry_after_and_a_success_clears_it() {
    let f = fixture_with("backoff", None, |c| c.limits.backoff_first = Duration::from_millis(300)).await;
    let mut c = connect(f.srv.addr).await.unwrap();
    for i in 1..=3 {
        let e = login_on(&mut c, "owner", "wrong password!").await.unwrap_err();
        assert_eq!(e.status, 401, "failure {i}");
        assert!(e.header("retry-after").is_none(), "failure {i} is free");
    }
    let e = login_on(&mut c, "owner", "wrong password!").await.unwrap_err();
    assert_eq!(e.status, 401);
    assert_eq!(e.header("retry-after"), Some("1"), "the 4th starts the wait");
    let r = c.json("POST", proto::path::LOGIN_START, None, &json!({"user": "owner", "cnonce": "ab".repeat(32), "cbind": "tls-exporter"})).await;
    assert_eq!(r.status, 429);
    assert_eq!(r.header("retry-after"), Some("1"));
    assert_eq!(r.json()["code"], "rate_limited");
    // even the right password waits
    assert_eq!(login_on(&mut c, "owner", &f.owner_pw).await.unwrap_err().status, 429);
    tokio::time::sleep(Duration::from_millis(350)).await;
    login_on(&mut c, "owner", &f.owner_pw).await.expect("after the wait");
    let e = login_on(&mut c, "owner", "wrong password!").await.unwrap_err();
    assert!(e.header("retry-after").is_none(), "a success cleared the count");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn login_start_rate() {
    let f = fixture_with("rate", None, |c| c.limits.site_starts_burst = 3).await;
    let mut c = connect(f.srv.addr).await.unwrap();
    let start = json!({"user": "owner", "cnonce": "ab".repeat(32), "cbind": "tls-exporter"});
    let codes: Vec<u16> = {
        let mut v = Vec::new();
        for _ in 0..5 {
            v.push(c.json("POST", proto::path::LOGIN_START, None, &start).await.status);
        }
        v
    };
    assert_eq!(&codes[..3], &[200, 200, 200]);
    assert!(codes[3..].contains(&429), "{codes:?}");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn connection_limits_and_the_first_request_deadline() {
    let f = fixture_with("conns", None, |c| {
        c.limits.connections_per_ip_unauthed = 2;
        c.limits.first_request = Duration::from_millis(400);
    })
    .await;
    let a = connect(f.srv.addr).await.unwrap();
    let b = connect(f.srv.addr).await.unwrap();
    assert!(connect(f.srv.addr).await.is_err(), "the 3rd unsigned connection from one address is dropped");
    drop((a, b));
    tokio::time::sleep(Duration::from_millis(100)).await;
    let mut c = connect(f.srv.addr).await.expect("places came back");
    // silent past the deadline: closed
    tokio::time::sleep(Duration::from_millis(700)).await;
    let mut buf = [0u8; 16];
    let n = tokio::time::timeout(Duration::from_secs(2), c.tls.read(&mut buf)).await.unwrap().unwrap_or(0);
    assert_eq!(n, 0, "the server closed an idle connection");
    // a raw TCP connection that never starts TLS is closed too
    let mut raw = TcpStream::connect(f.srv.addr).await.unwrap();
    let n = tokio::time::timeout(Duration::from_secs(2), raw.read(&mut buf)).await.unwrap().unwrap_or(0);
    assert_eq!(n, 0);
}

// ---------------------------------------------------------------------------------------------------------------
// Roles, tokens, the WebSocket

/// Kiln.Admin for tests: a settable upstream, records calls.
struct StubRelay {
    up: tokio::sync::watch::Sender<Option<Arc<Upstream>>>,
    calls: Mutex<Vec<(String, String, Map<String, Value>)>>,
}

impl StubRelay {
    fn new() -> Arc<StubRelay> {
        Arc::new(StubRelay { up: tokio::sync::watch::channel(None).0, calls: Mutex::new(Vec::new()) })
    }
    fn set_up(&self, epoch: Option<u64>) {
        self.up.send_replace(epoch.map(|e| {
            Arc::new(Upstream {
                epoch: e,
                kiln: Some("0.2.0-dev.33.2".into()),
                admin: Some("1".into()),
                server: ServerIdent { id: Some("srv-1".into()), name: Some("Test Isle".into()) },
                ops: ["ping", "players", "server_restart", "admin_token_rotate", "command"].iter().map(|s| s.to_string()).collect(),
                topics: ["state", "chat"].iter().map(|s| s.to_string()).collect(),
                restart: Some(json!({"supported": "supported", "via": "kilnctl", "code": 75})),
            })
        }));
    }
}

impl Relay for StubRelay {
    fn upstream(&self) -> tokio::sync::watch::Receiver<Option<Arc<Upstream>>> {
        self.up.subscribe()
    }
    fn call(&self, caller: Caller, op: String, args: Map<String, Value>) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            self.calls.lock().unwrap().push((caller.user.clone(), op.clone(), args));
            Ok(json!({"relayed": op, "by": caller.by()}))
        })
    }
    fn subscribe(&self, _caller: Caller, topic: String, _every: Option<u64>) -> BoxFut<'_, std::result::Result<Subscription, OpError>> {
        Box::pin(async move {
            let (tx, rx) = mpsc::channel(4);
            let _ = tx.try_send(json!({"from": topic}));
            Ok(Subscription { rx, guard: Some(Box::new(tx)) })
        })
    }
}

type Ws = tokio_tungstenite::WebSocketStream<TlsStream<TcpStream>>;

async fn ws_open(addr: SocketAddr, bearer: &str) -> std::result::Result<Ws, tokio_tungstenite::tungstenite::Error> {
    use tokio_tungstenite::tungstenite::client::IntoClientRequest;
    let c = connect(addr).await.unwrap();
    let mut req = "wss://localhost/v1/kap".into_client_request().unwrap();
    req.headers_mut().insert("authorization", format!("Bearer {bearer}").parse().unwrap());
    tokio_tungstenite::client_async(req, c.tls).await.map(|(ws, _)| ws)
}

async fn ws_next(ws: &mut Ws) -> Option<Value> {
    use futures_util::StreamExt;
    loop {
        match tokio::time::timeout(Duration::from_secs(5), ws.next()).await.expect("a frame within 5 s") {
            Some(Ok(tokio_tungstenite::tungstenite::Message::Text(t))) => {
                let v: Value = serde_json::from_str(t.as_str()).unwrap();
                if v["t"] == "ping" {
                    continue;
                }
                return Some(v);
            }
            Some(Ok(tokio_tungstenite::tungstenite::Message::Close(_))) | None | Some(Err(_)) => return None,
            Some(Ok(_)) => continue,
        }
    }
}

async fn ws_send(ws: &mut Ws, v: Value) {
    use futures_util::SinkExt;
    ws.send(tokio_tungstenite::tungstenite::Message::text(v.to_string())).await.unwrap();
}

/// The opening frames.
async fn ws_ready(ws: &mut Ws) -> (Value, Value) {
    let hello = ws_next(ws).await.unwrap();
    assert_eq!(hello["t"], "hello");
    assert_eq!(hello["proto"], "kap/1");
    assert!(hello.get("nonce").is_none() && hello.get("auth").is_none());
    let ready = ws_next(ws).await.unwrap();
    assert_eq!(ready["t"], "ready");
    assert!(ready.get("mac").is_none());
    (hello, ready)
}

fn names(v: &Value) -> Vec<String> {
    v.as_array().unwrap().iter().map(|s| s.as_str().unwrap().to_string()).collect()
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn roles_filter_ready_and_refuse_calls() {
    let relay = StubRelay::new();
    let f = fixture_with("roles", Some(relay.clone() as Arc<dyn Relay>), |_| {}).await;
    let owner = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap().session;
    add_login(&f, &owner, "watcher", "viewer", "viewer password 1").await;
    add_login(&f, &owner, "customer", "operator", "operator password 1").await;
    let viewer = login(f.srv.addr, "watcher", "viewer password 1").await.unwrap();
    assert_eq!(viewer.role, Role::Viewer);
    let operator = login(f.srv.addr, "customer", "operator password 1").await.unwrap().session;

    // game down: host ops only
    let mut ws = ws_open(f.srv.addr, &viewer.session).await.unwrap();
    let (hello, ready) = ws_ready(&mut ws).await;
    assert_eq!(hello["host"], json!({"kind": "stub", "game": "down"}));
    assert_eq!(ready["role"], "viewer");
    assert_eq!(ready["user"], "watcher");
    let ops = names(&ready["ops"]);
    assert!(ops.contains(&"host.status".into()) && ops.contains(&"host.logs".into()));
    assert!(!ops.contains(&"host.stop".into()) && !ops.contains(&"host.users".into()) && !ops.contains(&"players".into()));
    assert!(!names(&ready["topics"]).contains(&"host.log.manager".into()));
    // a viewer is refused a write, over the socket and over REST, and the host never sees it
    ws_send(&mut ws, json!({"t": "req", "id": 1, "op": "host.stop", "args": {}})).await;
    let r = ws_next(&mut ws).await.unwrap();
    assert_eq!((r["t"].clone(), r["id"].clone(), r["ok"].clone(), r["code"].clone()), (json!("res"), json!(1), json!(false), json!("forbidden")));
    ws_send(&mut ws, json!({"t": "req", "id": 2, "op": "host.logs", "args": {"file": "manager"}})).await;
    assert_eq!(ws_next(&mut ws).await.unwrap()["code"], "forbidden");
    ws_send(&mut ws, json!({"t": "req", "id": 3, "op": "host.status"})).await;
    let r = ws_next(&mut ws).await.unwrap();
    assert_eq!(r["ok"], true);
    assert_eq!(r["data"]["control"]["role"], "viewer");
    ws_send(&mut ws, json!({"t": "req", "id": 4, "op": "players"})).await;
    assert_eq!(ws_next(&mut ws).await.unwrap()["code"], "game_down");
    ws_send(&mut ws, json!({"t": "req", "id": 5, "op": "host.nope"})).await;
    assert_eq!(ws_next(&mut ws).await.unwrap()["code"], "unknown_op");
    ws_send(&mut ws, json!({"t": "ping", "id": 9, "ts": 1})).await;
    assert_eq!(ws_next(&mut ws).await.unwrap(), json!({"t": "pong", "id": 9, "ts": 1}));
    let mut c = connect(f.srv.addr).await.unwrap();
    let r = c.op(&viewer.session, "host.stop", json!({})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (403, json!("forbidden")));
    let r = c.op(&viewer.session, "host.mods_add", json!({"upload": "x"})).await;
    assert_eq!(r.status, 403);
    // an operator: writes yes, the owner's ops no
    let r = c.op(&operator, "host.stop", json!({})).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
    let r = c.op(&operator, "host.users", json!({})).await;
    assert_eq!(r.status, 403);
    assert!(!f.host.ops_called().iter().any(|o| o == "host.users"));
    assert_eq!(f.host.ops_called().iter().filter(|o| *o == "host.stop").count(), 1, "only the operator's stop reached the host");

    // the game comes up: the open socket gets bye{game_up} and closes
    relay.set_up(Some(1));
    let bye = ws_next(&mut ws).await.unwrap();
    assert_eq!(bye, json!({"t": "bye", "reason": "game_up"}));
    assert!(ws_next(&mut ws).await.is_none(), "closed after bye");
    // reconnect: Kiln.Admin's ops, filtered by role
    let mut ws = ws_open(f.srv.addr, &viewer.session).await.unwrap();
    let (hello, ready) = ws_ready(&mut ws).await;
    assert_eq!(hello["host"]["game"], "up");
    assert_eq!(hello["kiln"], "0.2.0-dev.33.2");
    assert_eq!(hello["server"]["name"], "Test Isle");
    let ops = names(&ready["ops"]);
    assert!(ops.contains(&"players".into()) && ops.contains(&"ping".into()));
    assert!(!ops.contains(&"server_restart".into()) && !ops.contains(&"admin_token_rotate".into()));
    assert_eq!(names(&ready["topics"]).iter().filter(|t| !t.starts_with("host.")).cloned().collect::<Vec<_>>(), vec!["state".to_string()]);
    assert_eq!(ready["restart"]["code"], 75);
    ws_send(&mut ws, json!({"t": "req", "id": 1, "op": "server_restart"})).await;
    assert_eq!(ws_next(&mut ws).await.unwrap()["code"], "forbidden");
    ws_send(&mut ws, json!({"t": "req", "id": 2, "op": "players"})).await;
    let r = ws_next(&mut ws).await.unwrap();
    assert_eq!(r["data"], json!({"relayed": "players", "by": "watcher (control port)"}));
    ws_send(&mut ws, json!({"t": "sub", "id": 3, "topic": "chat"})).await;
    assert_eq!(ws_next(&mut ws).await.unwrap()["code"], "forbidden");
    ws_send(&mut ws, json!({"t": "sub", "id": 4, "topic": "state"})).await;
    let mut got = vec![ws_next(&mut ws).await.unwrap(), ws_next(&mut ws).await.unwrap()];
    got.sort_by_key(|v| v["t"].as_str().unwrap().to_string());
    assert_eq!(got[0]["t"], "push");
    assert_eq!(got[0]["topic"], "state");
    assert_eq!(got[1]["t"], "res");
    let mut wo = ws_open(f.srv.addr, &operator).await.unwrap();
    let (_, ready) = ws_ready(&mut wo).await;
    let ops = names(&ready["ops"]);
    assert!(ops.contains(&"server_restart".into()) && ops.contains(&"host.stop".into()));
    assert!(!ops.contains(&"admin_token_rotate".into()) && !ops.contains(&"command".into()) && !ops.contains(&"host.users".into()));
    ws_send(&mut wo, json!({"t": "req", "id": 1, "op": "admin_token_rotate"})).await;
    assert_eq!(ws_next(&mut wo).await.unwrap()["code"], "forbidden");
    let mut ww = ws_open(f.srv.addr, &owner).await.unwrap();
    let (_, ready) = ws_ready(&mut ww).await;
    assert!(names(&ready["ops"]).contains(&"admin_token_rotate".into()));
    assert_eq!(relay.calls.lock().unwrap().len(), 1, "refused calls never reached Kiln.Admin");
    // the game goes down: every socket gets bye{game_down}
    relay.set_up(None);
    for s in [&mut ws, &mut wo, &mut ww] {
        let mut last = None;
        while let Some(v) = ws_next(s).await {
            last = Some(v);
        }
        assert_eq!(last, Some(json!({"t": "bye", "reason": "game_down"})));
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn ws_without_a_session_and_closed_when_it_ends() {
    let f = fixture("wsauth").await;
    assert!(ws_open(f.srv.addr, "kcs_nothing").await.is_err(), "401 before the upgrade");
    let owner = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap().session;
    let mut ws = ws_open(f.srv.addr, &owner).await.unwrap();
    ws_ready(&mut ws).await;
    // host.state pushes now and on change
    ws_send(&mut ws, json!({"t": "sub", "id": 1, "topic": "host.state"})).await;
    let mut first = vec![ws_next(&mut ws).await.unwrap(), ws_next(&mut ws).await.unwrap()];
    first.sort_by_key(|v| v["t"].as_str().unwrap().to_string());
    assert_eq!(first[0]["data"]["state"], "stopped");
    f.host.set_state(HostState::Running);
    assert_eq!(ws_next(&mut ws).await.unwrap()["data"]["state"], "running");
    ws_send(&mut ws, json!({"t": "sub", "id": 2, "topic": "host.tasks"})).await;
    assert_eq!(ws_next(&mut ws).await.unwrap()["id"], 2);
    f.host.push_task(json!({"id": "t1", "state": "running"}));
    let p = ws_next(&mut ws).await.unwrap();
    assert_eq!((p["topic"].clone(), p["data"]["id"].clone(), p["seq"].clone()), (json!("host.tasks"), json!("t1"), json!(1)));
    // logout elsewhere ends the socket with 4401 at the next frame
    let mut c = connect(f.srv.addr).await.unwrap();
    c.json("POST", proto::path::LOGOUT, Some(&owner), &Value::Null).await;
    ws_send(&mut ws, json!({"t": "req", "id": 3, "op": "host.status"})).await;
    use futures_util::StreamExt;
    let mut closed = None;
    while let Ok(Some(m)) = tokio::time::timeout(Duration::from_secs(5), ws.next()).await {
        if let Ok(tokio_tungstenite::tungstenite::Message::Close(Some(cf))) = m {
            closed = Some(u16::from(cf.code));
            break;
        }
    }
    assert_eq!(closed, Some(proto::CLOSE_NOT_SIGNED_IN));
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn tokens_password_changes_and_logins_admin() {
    let f = fixture("tokens").await;
    let ok = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap();
    let other = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap();
    let mut c = connect(f.srv.addr).await.unwrap();
    // a token for a script, scoped to operator
    let r = c.op(&ok.session, "host.token_add", json!({"name": "nightly backup", "role": "operator"})).await;
    assert_eq!(r.status, 200);
    let tok = r.json()["data"]["token"].as_str().unwrap().to_string();
    let id = r.json()["data"]["id"].as_str().unwrap().to_string();
    assert!(tok.starts_with("kct_"));
    let r = c.op(&tok, "host.status", json!({})).await;
    assert_eq!(r.json()["data"]["control"]["user"], "token:nightly backup");
    assert_eq!(c.op(&tok, "host.stop", json!({})).await.status, 200);
    assert_eq!(c.op(&tok, "host.users", json!({})).await.status, 403);
    let listed = c.op(&ok.session, "host.tokens", json!({})).await.json();
    assert_eq!(listed["data"]["tokens"][0]["name"], "nightly backup");
    assert!(listed["data"]["tokens"][0]["lastUsed"].is_string());
    assert!(!listed.to_string().contains(&tok) && !listed.to_string().contains("sha256"));
    assert_eq!(c.op(&ok.session, "host.token_remove", json!({"id": id})).await.status, 200);
    assert_eq!(c.op(&tok, "host.status", json!({})).await.status, 401);
    // weak verifiers are refused
    let mut weak = crate::control::scram::new_verifier("some password 1").unwrap();
    weak.kdf.m = 1024;
    let r = c.op(&ok.session, "host.user_add", json!({"name": "w", "role": "viewer", "verifier": weak})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (400, json!("invalid_argument")));
    // the owner changes their password: the generated password's file goes, other sessions end, this one stays
    let v = crate::control::scram::new_verifier("the owner's own password").unwrap();
    let r = c.op(&ok.session, "host.user_set_verifier", json!({"name": "owner", "verifier": v})).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
    assert!(!f.dir.join("control-password.txt").exists());
    assert_eq!(c.op(&other.session, "host.status", json!({})).await.status, 401);
    assert_eq!(c.op(&ok.session, "host.status", json!({})).await.status, 200);
    assert_eq!(login(f.srv.addr, "owner", &f.owner_pw).await.unwrap_err().status, 401);
    login(f.srv.addr, "owner", "the owner's own password").await.unwrap();
    // a viewer may change their own password, not another's; the last owner stays
    add_login(&f, &ok.session, "watcher", "viewer", "viewer password 1").await;
    let viewer = login(f.srv.addr, "watcher", "viewer password 1").await.unwrap().session;
    let v2 = crate::control::scram::new_verifier("viewer password 2").unwrap();
    assert_eq!(c.op(&viewer, "host.user_set_verifier", json!({"name": "owner", "verifier": v2})).await.status, 403);
    assert_eq!(c.op(&viewer, "host.user_set_verifier", json!({"name": "watcher", "verifier": v2})).await.status, 200);
    login(f.srv.addr, "watcher", "viewer password 2").await.unwrap();
    let r = c.op(&ok.session, "host.user_remove", json!({"name": "owner"})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (409, json!("refused")));
    assert_eq!(c.op(&ok.session, "host.user_remove", json!({"name": "watcher"})).await.status, 200);
    assert_eq!(c.op(&viewer, "host.status", json!({})).await.status, 401, "a removed login's sessions end");
    // the audit log names who did what, never a verifier or token
    let r = c.op(&ok.session, "host.audit", json!({"limit": 100})).await.json();
    let entries = r["data"]["entries"].as_array().unwrap();
    assert!(entries.iter().any(|e| e["op"] == "host.token_add" && e["user"] == "owner"));
    assert!(entries.iter().any(|e| e["op"] == "host.stop" && e["user"] == "token:nightly backup"));
    assert!(entries.iter().any(|e| e["op"] == "host.user_set_verifier" && e["args"]["verifier"] == "<secret>"));
    let raw = std::fs::read_to_string(f.dir.join("state/audit.jsonl")).unwrap();
    assert!(!raw.contains(&tok) && !raw.contains(&v.stored_key) && !raw.contains(&v.server_key));
}

// ---------------------------------------------------------------------------------------------------------------
// Files

// Unix only: the jail's writes (an upload handed to `host.mods_add`) are Unix-only in 0.2.0-dev.33.2.
#[cfg(unix)]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn uploads_downloads_and_the_disk_guard() {
    let free = Arc::new(std::sync::atomic::AtomicU64::new(u64::MAX));
    let free2 = free.clone();
    let f = fixture_with("files", None, move |c| {
        c.stat = Some(Arc::new(move |_: &std::fs::File| Ok(free2.load(std::sync::atomic::Ordering::SeqCst))));
    })
    .await;
    let mods = f.dir.join("mods");
    let logs_game = f.dir.join("logs-game");
    let logs_mgr = f.dir.join("logs-manager");
    let backups = f.dir.join("backups");
    for d in [&mods, &logs_game, &logs_mgr, &backups] {
        std::fs::create_dir_all(d).unwrap();
    }
    f.host.set_area(Area::Mods, None, mods.clone());
    f.host.set_area(Area::Logs, Some("game"), logs_game.clone());
    f.host.set_area(Area::Logs, Some("manager"), logs_mgr.clone());
    f.host.set_area(Area::Backups, None, backups.clone());
    std::fs::write(logs_game.join("enshrouded_server.log"), b"0123456789").unwrap();
    std::fs::write(logs_mgr.join("manager.log"), b"mgr").unwrap();
    std::fs::write(backups.join("b1.zip"), b"zip").unwrap();
    std::fs::write(f.dir.join("secret.txt"), b"outside").unwrap();
    #[cfg(unix)]
    std::os::unix::fs::symlink(f.dir.join("secret.txt"), logs_game.join("link.log")).unwrap();

    let owner = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap().session;
    add_login(&f, &owner, "watcher", "viewer", "viewer password 1").await;
    add_login(&f, &owner, "customer", "operator", "operator password 1").await;
    let viewer = login(f.srv.addr, "watcher", "viewer password 1").await.unwrap().session;
    let operator = login(f.srv.addr, "customer", "operator password 1").await.unwrap().session;
    let mut c = connect(f.srv.addr).await.unwrap();
    let auth = |b: &str| ("Authorization", format!("Bearer {b}"));
    let data = b"a mod's bytes".to_vec();
    let sha = crate::hash::sha256_hex(&data);

    // uploads: viewer refused; the hash checked; disk guard. A refused upload's body may be left unread, so the answer
    // says `Connection: close` and the client opens a new connection.
    let refused_upload = async |headers: &[(&str, String)]| {
        let mut c1 = connect(f.srv.addr).await.unwrap();
        let r = c1.send("PUT", proto::path::UPLOAD, headers, &data).await;
        assert_eq!(r.header("connection"), Some("close"), "{:?}", r.json());
        r
    };
    let r = refused_upload(&[auth(&viewer)]).await;
    assert_eq!(r.status, 403);
    let r = refused_upload(&[auth(&operator), ("Kiln-Sha256", "00".repeat(32))]).await;
    assert_eq!((r.status, r.json()["code"].clone()), (400, json!("hash_mismatch")));
    free.store(jail::RESERVE_BYTES + 5, std::sync::atomic::Ordering::SeqCst);
    let r = refused_upload(&[auth(&operator)]).await;
    assert_eq!(r.status, 507);
    assert_eq!(r.json()["code"], "disk_full");
    assert_eq!(r.json()["detail"]["need"], json!(jail::RESERVE_BYTES + data.len() as u64));
    free.store(u64::MAX, std::sync::atomic::Ordering::SeqCst);
    let r = c.send("PUT", proto::path::UPLOAD, &[auth(&operator), ("Kiln-Sha256", sha.clone())], &data).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
    let up = r.json();
    assert_eq!(up["bytes"], data.len());
    assert_eq!(up["sha256"], sha);
    let id = up["upload"].as_str().unwrap().to_string();
    // another login cannot take it; the uploader's op can, once
    let r = c.op(&owner, "host.mods_add", json!({"upload": id, "name": "cool.kiln"})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (404, json!("not_found")));
    let r = c.op(&operator, "host.mods_add", json!({"upload": id, "name": "cool.kiln"})).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
    assert_eq!(std::fs::read(mods.join("cool.kiln")).unwrap(), data);
    assert_eq!(c.op(&operator, "host.mods_add", json!({"upload": id})).await.status, 404);
    assert!(std::fs::read_dir(f.dir.join("state/uploads")).unwrap().next().is_none(), "the upload's file is gone");

    // downloads: role per area; Range; the jail
    let r = c.send("GET", "/v1/download/logs/game/enshrouded_server.log", &[auth(&viewer)], b"").await;
    assert_eq!((r.status, r.body.as_slice()), (200, &b"0123456789"[..]));
    assert_eq!(r.header("accept-ranges"), Some("bytes"));
    let r = c.send("GET", "/v1/download/logs/game/enshrouded_server.log", &[auth(&viewer), ("Range", "bytes=4-".into())], b"").await;
    assert_eq!((r.status, r.body.as_slice()), (206, &b"456789"[..]));
    assert_eq!(r.header("content-range"), Some("bytes 4-9/10"));
    let r = c.send("GET", "/v1/download/logs/game/enshrouded_server.log", &[auth(&viewer), ("Range", "bytes=20-".into())], b"").await;
    assert_eq!(r.status, 416);
    assert_eq!(r.header("content-range"), Some("bytes */10"));
    assert_eq!(c.send("GET", "/v1/download/logs/manager/manager.log", &[auth(&viewer)], b"").await.status, 403);
    assert_eq!(c.send("GET", "/v1/download/logs/manager/manager.log", &[auth(&operator)], b"").await.status, 403);
    assert_eq!(c.send("GET", "/v1/download/logs/manager/manager.log", &[auth(&owner)], b"").await.status, 200);
    assert_eq!(c.send("GET", "/v1/download/backups/b1.zip", &[auth(&viewer)], b"").await.status, 403);
    assert_eq!(c.send("GET", "/v1/download/backups/b1.zip", &[auth(&operator)], b"").await.status, 200);
    assert_eq!(c.send("GET", "/v1/download/mods/cool.kiln", &[auth(&operator)], b"").await.status, 403);
    assert_eq!(c.send("GET", "/v1/download/mods/cool.kiln", &[auth(&owner)], b"").await.body, data);
    for bad in ["/v1/download/backups/%2e%2e/secret.txt", "/v1/download/backups/..%2Fsecret.txt", "/v1/download/backups/a%5Cb",
                "/v1/download/backups/NUL.txt", "/v1/download/backups/BACKUP~1", "/v1/download/backups/%00x"] {
        let r = c.send("GET", bad, &[auth(&owner)], b"").await;
        assert_eq!(r.status, 400, "{bad}: {:?}", r.json());
    }
    #[cfg(unix)]
    {
        let r = c.send("GET", "/v1/download/logs/game/link.log", &[auth(&owner)], b"").await;
        assert_eq!(r.status, 403, "a link is not followed");
        assert_ne!(r.body, b"outside");
    }
    assert_eq!(c.send("GET", "/v1/download/saves/x", &[auth(&owner)], b"").await.status, 404, "no saves area on this host");
    assert_eq!(c.send("GET", "/v1/download/nowhere/x", &[auth(&owner)], b"").await.status, 404);
    assert_eq!(c.send("GET", "/v1/download/logs/game/none.log", &[auth(&viewer)], b"").await.status, 404);
}

// ---------------------------------------------------------------------------------------------------------------
// Health

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn health_says_nothing_else() {
    let f = fixture("health").await;
    let mut c = connect(f.srv.addr).await.unwrap();
    let r = c.json("GET", proto::path::HEALTH, None, &Value::Null).await;
    assert_eq!(r.status, 200);
    assert_eq!(r.json(), json!({"ok": true, "proto": "kiln-control/1", "state": "stopped"}));
    let h: proto::Health = serde_json::from_slice(&r.body).expect("exactly the three keys");
    assert_eq!(h.state, HostState::Stopped);
    assert!(r.header("server").is_none(), "no server header");
    f.host.set_state(HostState::Held);
    assert_eq!(c.json("GET", proto::path::HEALTH, None, &Value::Null).await.json()["state"], "held");
    // other paths and methods
    assert_eq!(c.json("POST", proto::path::HEALTH, None, &Value::Null).await.status, 405);
    assert_eq!(c.json("GET", "/v2/anything", None, &Value::Null).await.status, 404);
    // headers past 16 KiB are refused
    let big = "x".repeat(17 * 1024);
    let r = c.send("GET", proto::path::HEALTH, &[("X-Big", big)], b"").await;
    assert_eq!(r.status, 431);
}

// ---------------------------------------------------------------------------------------------------------------
// Security review (dev33/cp-core): the login's denial-of-service limits, the connection binding, timing, sockets and
// uploads

/// A connection from another loopback address (Linux routes all of 127/8 to lo).
#[cfg(target_os = "linux")]
async fn connect_from(addr: SocketAddr, from: &str) -> std::io::Result<Client> {
    let seen = Arc::new(Mutex::new(None));
    let sock = tokio::net::TcpSocket::new_v4()?;
    sock.bind(format!("{from}:0").parse().unwrap())?;
    let tcp = sock.connect(addr).await?;
    let tls = tokio_rustls::TlsConnector::from(client_config(seen.clone(), false)).connect(ServerName::try_from("localhost").unwrap(), tcp).await?;
    Ok(Client { tls, seen })
}

fn start_body(user: &str) -> Value {
    json!({"user": user, "cnonce": "ab".repeat(32), "cbind": "tls-exporter"})
}

/// One address that starts logins and never finishes them used to fill the 200 places and spend the global rate, so
/// nobody could sign in while it went on. Now it holds 8 (here 2), its refusals spend nothing, and others sign in
/// (here another address of its own /24: its site's starts were not spent by the refusals).
#[cfg(target_os = "linux")]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn one_address_cannot_lock_everyone_out_of_logins() {
    let f = fixture_with("pendingip", None, |c| {
        c.limits.pending_per_ip = 2;
        c.limits.login_starts_per_s = 3;
    })
    .await;
    let mut a = connect_from(f.srv.addr, "127.0.0.1").await.unwrap();
    for _ in 0..2 {
        assert_eq!(a.json("POST", proto::path::LOGIN_START, None, &start_body("owner")).await.status, 200);
    }
    for _ in 0..5 {
        let r = a.json("POST", proto::path::LOGIN_START, None, &start_body("owner")).await;
        assert_eq!((r.status, r.json()["code"].clone()), (429, json!("rate_limited")));
        let wait: u64 = r.header("retry-after").unwrap().parse().unwrap();
        assert!((1..=30).contains(&wait), "until its oldest login expires: {wait}");
    }
    // the refusals above spent none of the 3 a second: another address signs in at once
    let mut b = connect_from(f.srv.addr, "127.0.0.2").await.unwrap();
    login_on(&mut b, "owner", &f.owner_pw).await.expect("another address is not locked out");
}

/// `start` and `finish` must share the TLS connection: a finish elsewhere fails, even with the right password and a
/// proof made for the connection it arrives on.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_login_finishes_only_on_the_connection_that_started_it() {
    let f = fixture("sameconn").await;
    let mut a = connect(f.srv.addr).await.unwrap();
    let mut b = connect(f.srv.addr).await.unwrap();
    let (login, start) = ClientLogin::new("owner", &f.owner_pw).unwrap();
    let r = a.json("POST", proto::path::LOGIN_START, None, &serde_json::to_value(&start).unwrap()).await;
    let ch: LoginChallenge = serde_json::from_slice(&r.body).unwrap();
    let cb = b.cb();
    let (fin, _) = tokio::task::block_in_place(|| login.finish(&ch, &cb)).unwrap();
    let r = b.json("POST", proto::path::LOGIN_FINISH, None, &serde_json::to_value(&fin).unwrap()).await;
    assert_eq!((r.status, r.json()["code"].clone()), (401, json!("auth_failed")));
    // the sid was used up: the right connection cannot finish it afterwards either
    let r = a.json("POST", proto::path::LOGIN_FINISH, None, &serde_json::to_value(&fin).unwrap()).await;
    assert_eq!(r.status, 401);
    // a name no login can have is refused at start, before anything is kept
    let long = "a".repeat(65);
    for bad in ["", ".hidden", "-x", "a b", "a\nb", "token:x", long.as_str()] {
        let r = a.json("POST", proto::path::LOGIN_START, None, &start_body(bad)).await;
        assert_eq!(r.status, 400, "{bad:?}");
    }
    assert_eq!(f.srv.core.pending.len(), 0);
}

/// A login of one's own does not clear the address's failures on another name (it did: a viewer could guess the
/// owner's password with three tries per own login). The audit names known logins only.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn an_own_login_does_not_reset_the_wait_for_another() {
    let f = fixture_with("ownlogin", None, |c| c.limits.backoff_first = Duration::from_millis(300)).await;
    let owner = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap().session;
    add_login(&f, &owner, "watcher", "viewer", "viewer password 1").await;
    let mut c = connect(f.srv.addr).await.unwrap();
    for _ in 0..3 {
        assert!(login_on(&mut c, "owner", "a guess at it!").await.unwrap_err().header("retry-after").is_none());
    }
    login_on(&mut c, "watcher", "viewer password 1").await.expect("the viewer's own login");
    let e = login_on(&mut c, "owner", "a guess at it!").await.unwrap_err();
    assert_eq!(e.header("retry-after"), Some("1"), "the 4th guess at the owner waits, own login or not");
    tokio::time::sleep(Duration::from_millis(350)).await;
    // something that looks like a generated password typed into the name field: never in the audit log
    let typed = "abcd-efgh-jkmn-pqrs-tuvw-xyz2";
    let e = login_on(&mut c, typed, "x password long").await.unwrap_err();
    assert_eq!(e.status, 401);
    let audit = std::fs::read_to_string(f.dir.join("state/audit.jsonl")).unwrap();
    assert!(!audit.contains(typed), "an unknown login's name is not logged");
    assert!(audit.contains("\"user\":\"(unknown)\""));
    assert!(audit.lines().any(|l| l.contains("\"user\":\"owner\"") && l.contains("\"ok\":false")), "a known login's failure is");
}

/// A connection that never signs in is closed after its lifetime, however busy it keeps itself; one that signed in
/// stays. A JSON body that does not arrive in time is cut off.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn unsigned_connections_and_slow_bodies_end() {
    const LIFETIME: Duration = Duration::from_secs(3); // the sign-in below must fit into it on a busy machine too
    let f = fixture_with("lifetime", None, |c| {
        c.limits.unauthed_lifetime = LIFETIME;
        c.limits.body_read = Duration::from_millis(300);
    })
    .await;
    let mut signed = connect(f.srv.addr).await.unwrap();
    let ok = login_on(&mut signed, "owner", &f.owner_pw).await.unwrap();
    let t0 = std::time::Instant::now();
    let mut probe = connect(f.srv.addr).await.unwrap();
    let mut closed = false;
    while t0.elapsed() < LIFETIME * 4 {
        // health every 100 ms: fine for a while, then the server closes the connection
        let req = b"GET /v1/health HTTP/1.1\r\nHost: localhost\r\n\r\n";
        if probe.tls.write_all(req).await.is_err() {
            closed = true;
            break;
        }
        let mut buf = vec![0u8; 4096];
        match tokio::time::timeout(Duration::from_secs(1), probe.tls.read(&mut buf)).await {
            Ok(Ok(0)) | Ok(Err(_)) => {
                closed = true;
                break;
            }
            _ => {}
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    assert!(closed, "an unsigned connection does not live past its lifetime");
    assert!(t0.elapsed() >= LIFETIME, "not before it: {:?}", t0.elapsed());
    assert_eq!(signed.op(&ok.session, "host.status", json!({})).await.status, 200, "a signed-in connection stays");
    // a body sent too slowly: 400 and the connection closes
    let mut c = connect(f.srv.addr).await.unwrap();
    c.tls.write_all(b"POST /v1/login/start HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100\r\n\r\n{\"user\"").await.unwrap();
    c.tls.flush().await.unwrap();
    let mut buf = Vec::new();
    let _ = tokio::time::timeout(Duration::from_secs(3), c.tls.read_to_end(&mut buf)).await.expect("an answer and a close in time");
    let text = String::from_utf8_lossy(&buf);
    assert!(text.starts_with("HTTP/1.1 400"), "{text}");
    assert!(text.to_ascii_lowercase().contains("connection: close"), "{text}");
}

/// A token removed while its WebSocket is open ends the socket at its next frame (4401), not at the next minute's
/// check. Op names past 128 bytes are not looked at; `pong` echoes only a numeric `ts`.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn ws_token_removed_and_odd_frames() {
    let f = fixture("wstoken").await;
    let owner = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap().session;
    let mut c = connect(f.srv.addr).await.unwrap();
    let r = c.op(&owner, "host.token_add", json!({"name": "panel", "role": "viewer"})).await.json();
    let (tok, id) = (r["data"]["token"].as_str().unwrap().to_string(), r["data"]["id"].as_str().unwrap().to_string());
    let mut ws = ws_open(f.srv.addr, &tok).await.unwrap();
    ws_ready(&mut ws).await;
    ws_send(&mut ws, json!({"t": "ping", "id": 9, "ts": "x".repeat(10_000)})).await;
    assert_eq!(ws_next(&mut ws).await.unwrap(), json!({"t": "pong", "id": 9, "ts": null}));
    ws_send(&mut ws, json!({"t": "ping", "id": 10, "ts": 1234})).await;
    assert_eq!(ws_next(&mut ws).await.unwrap()["ts"], 1234);
    ws_send(&mut ws, json!({"t": "req", "id": 11, "op": "x".repeat(200)})).await;
    let e = ws_next(&mut ws).await.unwrap();
    assert_eq!((e["t"].clone(), e["code"].clone()), (json!("error"), json!("bad_frame")));
    assert!(e.to_string().len() < 200, "the long name is not echoed");
    assert_eq!(c.op(&owner, "host.token_remove", json!({"id": id})).await.status, 200);
    ws_send(&mut ws, json!({"t": "req", "id": 12, "op": "host.status"})).await;
    use futures_util::StreamExt;
    let mut closed = None;
    while let Ok(Some(m)) = tokio::time::timeout(Duration::from_secs(5), ws.next()).await {
        match m {
            Ok(tokio_tungstenite::tungstenite::Message::Close(Some(cf))) => {
                closed = Some(u16::from(cf.code));
                break;
            }
            Ok(tokio_tungstenite::tungstenite::Message::Text(t)) => assert!(!t.as_str().contains("\"res\""), "no answer after removal: {t}"),
            _ => {}
        }
    }
    assert_eq!(closed, Some(proto::CLOSE_NOT_SIGNED_IN));
    // REST: the same long-name rule
    let r = c.op(&owner, &"y".repeat(200), json!({})).await;
    assert_eq!(r.status, 404);
    // host.logs: the run log is the operators' (as its download); another spelling is invalid
    add_login(&f, &owner, "watcher", "viewer", "viewer password 1").await;
    let viewer = login(f.srv.addr, "watcher", "viewer password 1").await.unwrap().session;
    assert_eq!(c.op(&viewer, "host.logs", json!({"file": "game"})).await.status, 200);
    assert_eq!(c.op(&viewer, "host.logs", json!({"file": "run"})).await.status, 403);
    assert_eq!(c.op(&owner, "host.logs", json!({"file": "run"})).await.status, 200);
    for odd in [json!("Manager"), json!("../manager"), json!(["manager"])] {
        let r = c.op(&owner, "host.logs", json!({"file": odd})).await;
        assert_eq!((r.status, r.json()["code"].clone()), (400, json!("invalid_argument")), "{odd}");
    }
    // round 4: `file` is required, so a host never picks a log of its own for a viewer
    let r = c.op(&viewer, "host.logs", json!({})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (400, json!("invalid_argument")));
}

/// Uploads belong to one login or one token (token names are not ids), one uploader has at most 64 waiting, and
/// token names are unique. Errors name areas, never the host's folders.
#[cfg(unix)]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn uploads_belong_to_one_token_and_errors_name_no_host_path() {
    let f = fixture("uptoken").await;
    let logs = f.dir.join("logs-game");
    std::fs::create_dir_all(&logs).unwrap();
    f.host.set_area(Area::Logs, Some("game"), logs.clone());
    let owner = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap().session;
    let mut c = connect(f.srv.addr).await.unwrap();
    let r = c.op(&owner, "host.token_add", json!({"name": "ci", "role": "operator"})).await.json();
    let tok_a = r["data"]["token"].as_str().unwrap().to_string();
    let r = c.op(&owner, "host.token_add", json!({"name": "ci", "role": "operator"})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (409, json!("conflict")), "a second token named ci");
    let r = c.op(&owner, "host.token_add", json!({"name": "ci 2", "role": "operator"})).await.json();
    let tok_b = r["data"]["token"].as_str().unwrap().to_string();
    let auth = |b: &str| ("Authorization", format!("Bearer {b}"));
    let r = c.send("PUT", proto::path::UPLOAD, &[auth(&tok_a)], b"bytes").await;
    assert_eq!(r.status, 200);
    let id = r.json()["upload"].as_str().unwrap().to_string();
    let r = c.op(&tok_b, "host.mods_add", json!({"upload": id})).await;
    assert_eq!(r.status, 404, "another token cannot take it");
    // at most 64 waiting per uploader
    for i in 1..crate::control::server::files::UPLOADS_PER_UPLOADER {
        assert_eq!(c.send("PUT", proto::path::UPLOAD, &[auth(&tok_a)], b"x").await.status, 200, "upload {i}");
    }
    let r = connect(f.srv.addr).await.unwrap().send("PUT", proto::path::UPLOAD, &[auth(&tok_a)], b"x").await;
    assert_eq!((r.status, r.json()["code"].clone()), (503, json!("busy")));
    let r = connect(f.srv.addr).await.unwrap().send("PUT", proto::path::UPLOAD, &[auth(&tok_b)], b"x").await;
    assert_eq!(r.status, 200, "the other token has its own");
    // a missing file: the area's name, not the folder
    let mut c3 = connect(f.srv.addr).await.unwrap();
    let r = c3.send("GET", "/v1/download/logs/game/none.log", &[auth(&owner)], b"").await;
    assert_eq!(r.status, 404);
    let msg = r.json()["error"].as_str().unwrap().to_string();
    assert_eq!(msg, "logs/game/none.log: not found");
    assert!(!msg.contains(&f.dir.display().to_string()));
}

fn median(mut v: Vec<Duration>) -> Duration {
    v.sort();
    v[v.len() / 2]
}

/// An unknown user takes the same time as a known one with a wrong password: both paths of `start` do the same work
/// (the stand-in salt and keys are made either way) and `finish` runs the same check and the same failure. Timing on
/// a shared runner cannot prove equality to the microsecond, so this guards against the gross kind (an Argon2id, a
/// file read or a sleep on one path only): medians of interleaved calls in process, within 1 ms of each other.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn unknown_user_takes_the_same_time_as_a_wrong_password() {
    use http_body_util::BodyExt;
    let f = fixture_with("timing", None, |c| {
        c.limits.login_starts_per_s = 1_000_000;
        c.limits.pending_max = 100_000;
        c.limits.pending_per_ip = 100_000;
        c.limits.pending_per_site = 100_000;
        c.limits.site_starts_per_s = 1_000_000;
        c.limits.site_starts_burst = 1_000_000;
        c.limits.free_failures = u32::MAX;
        c.limits.site_free_failures = u32::MAX;
    })
    .await;
    let core = f.srv.core.clone();
    let ip: std::net::IpAddr = "127.0.0.1".parse().unwrap();
    let conn = Arc::new(http::ConnInfo::new(SocketAddr::new(ip, 1), [7; 32], core.conns.admit(ip).unwrap()));
    let n = 300;
    let (mut start_k, mut start_u) = (Vec::new(), Vec::new());
    let (mut sids_k, mut sids_u) = (Vec::new(), Vec::new());
    for i in 0..n {
        let order: [(&str, bool); 2] = if i % 2 == 0 { [("owner", true), ("nobody", false)] } else { [("nobody", false), ("owner", true)] };
        for (user, known) in order {
            let t = std::time::Instant::now();
            let r = http::login_start(&core, &conn, start_body(user)).unwrap();
            let took = t.elapsed();
            let body: Value = serde_json::from_slice(&r.into_body().collect().await.unwrap().to_bytes()).unwrap();
            let sid = body["sid"].as_str().unwrap().to_string();
            if known {
                start_k.push(took);
                sids_k.push(sid);
            } else {
                start_u.push(took);
                sids_u.push(sid);
            }
        }
    }
    let (mut fin_k, mut fin_u) = (Vec::new(), Vec::new());
    for i in 0..n {
        let order = if i % 2 == 0 { [(&sids_k[i], true), (&sids_u[i], false)] } else { [(&sids_u[i], false), (&sids_k[i], true)] };
        for (sid, known) in order {
            let fin = json!({"sid": sid, "proof": proto::hex(&crate::control::scram::random::<32>().unwrap())});
            let t = std::time::Instant::now();
            let e = match http::login_finish(&core, &conn, fin) {
                Err(e) => e,
                Ok(_) => panic!("a random proof signed in"),
            };
            let took = t.elapsed();
            assert_eq!(e.body.code, "auth_failed");
            if known { fin_k.push(took) } else { fin_u.push(took) }
        }
    }
    let (sk, su, fk, fu) = (median(start_k), median(start_u), median(fin_k), median(fin_u));
    let close = |a: Duration, b: Duration| a.abs_diff(b) < Duration::from_millis(1);
    assert!(close(sk, su), "start: known {sk:?}, unknown {su:?}");
    assert!(close(fk, fu), "finish: wrong password {fk:?}, unknown user {fu:?}");
}

// ---------------------------------------------------------------------------------------------------------------
// Security review round 2 (dev33/cp-core): a few addresses, a proxy in front, one login's connections, one address's
// login starts, slow uploads

/// Has the server closed this connection (within `wait`)?
async fn closed_within(c: &mut Client, wait: Duration) -> bool {
    let mut buf = [0u8; 64];
    matches!(tokio::time::timeout(wait, c.tls.read(&mut buf)).await, Ok(Ok(0) | Err(_)))
}

/// Two addresses holding every place used to keep everyone out for as long as they reconnected. Now a newcomer from
/// another network gets in: the oldest unsigned connection of the busiest one goes, and the newcomer signs in. (An
/// IPv4 /24 is one site since round 3: the addresses here are in three.)
#[cfg(target_os = "linux")]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_few_addresses_cannot_keep_the_owner_out() {
    let f = fixture_with("evict", None, |c| {
        c.limits.connections_max = 4;
        c.limits.connections_per_ip_unauthed = 2;
    })
    .await;
    let mut held = Vec::new();
    for from in ["127.1.0.2", "127.1.0.2", "127.2.0.3", "127.2.0.3"] {
        held.push(connect_from(f.srv.addr, from).await.unwrap());
    }
    assert_eq!(f.srv.core.conns.total(), 4);
    // the same addresses get nothing more
    assert!(connect_from(f.srv.addr, "127.2.0.3").await.is_err());
    let mut owner = connect_from(f.srv.addr, "127.3.0.4").await.expect("a newcomer from elsewhere gets a place");
    login_on(&mut owner, "owner", &f.owner_pw).await.expect("and signs in");
    assert!(closed_within(&mut held[0], Duration::from_secs(2)).await, "the oldest of the busiest address was closed");
    for (i, c) in held.iter_mut().enumerate().skip(1) {
        assert!(!closed_within(c, Duration::from_millis(100)).await, "only one went ({i})");
    }
    assert_eq!(f.srv.core.conns.total(), 4);
}

/// Opens a TLS connection after sending `header` first (a proxy's PROXY protocol line or block).
async fn connect_proxied(addr: SocketAddr, header: &[u8]) -> std::io::Result<Client> {
    let seen = Arc::new(Mutex::new(None));
    let mut tcp = TcpStream::connect(addr).await?;
    tcp.write_all(header).await?;
    let tls = tokio_rustls::TlsConnector::from(client_config(seen.clone(), false)).connect(ServerName::try_from("localhost").unwrap(), tcp).await?;
    Ok(Client { tls, seen })
}

/// One wrong-proof finish (no Argon2id needed): a failure under `user`.
async fn fail_once(c: &mut Client, user: &str) -> Resp {
    let r = c.json("POST", proto::path::LOGIN_START, None, &start_body(user)).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
    let sid = r.json()["sid"].as_str().unwrap().to_string();
    c.json("POST", proto::path::LOGIN_FINISH, None, &json!({"sid": sid, "proof": "00".repeat(32)})).await
}

/// Behind a named TCP proxy every client used to be the proxy's address: one stranger's failed logins made everyone
/// wait. With `proxy_from`, the PROXY header's address counts (limits and audit), and the proxy must send one.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_named_proxy_passes_the_clients_address() {
    let f = fixture_with("proxy", None, |c| c.proxy_from = proxy::parse_list("127.0.0.1/32").unwrap()).await;
    let mut stranger = connect_proxied(f.srv.addr, b"PROXY TCP4 203.0.113.5 192.0.2.1 40000 443\r\n").await.unwrap();
    for i in 1..=3 {
        let r = fail_once(&mut stranger, "owner").await;
        assert_eq!((r.status, r.header("retry-after")), (401, None), "failure {i}");
    }
    assert!(fail_once(&mut stranger, "owner").await.header("retry-after").is_some(), "the stranger waits");
    // the owner, through the same proxy (v2 this time), is another address
    let mut v2 = proxy::V2_SIGNATURE.to_vec();
    v2.extend_from_slice(&[0x21, 0x11, 0, 12, 198, 51, 100, 77, 192, 0, 2, 1, 0x9c, 0x41, 0x01, 0xbb]);
    let mut owner = connect_proxied(f.srv.addr, &v2).await.unwrap();
    login_on(&mut owner, "owner", &f.owner_pw).await.expect("the stranger's wait is not the owner's");
    // from the proxy's address, no header: dropped before TLS
    assert!(connect(f.srv.addr).await.is_err(), "a named proxy must send the header");
    let audit = std::fs::read_to_string(f.dir.join("state/audit.jsonl")).unwrap();
    assert!(audit.contains("\"ip\":\"203.0.113.5\"") && audit.contains("\"ip\":\"198.51.100.77\""), "{audit}");
    assert!(!audit.contains("127.0.0.1"), "{audit}");
}

/// One login holds at most 16 (here 2) signed-in connections: a viewer cannot take all 64.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn one_login_cannot_hold_every_connection() {
    let f = fixture_with("perlogin", None, |c| c.limits.connections_per_login = 2).await;
    let mut a = connect(f.srv.addr).await.unwrap();
    let owner = login_on(&mut a, "owner", &f.owner_pw).await.unwrap().session;
    let mut b = connect(f.srv.addr).await.unwrap();
    assert_eq!(b.op(&owner, "host.status", json!({})).await.status, 200);
    let mut c = connect(f.srv.addr).await.unwrap();
    let r = c.op(&owner, "host.status", json!({})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (503, json!("full")));
    assert_eq!(r.header("connection"), Some("close"));
    assert_eq!(a.op(&owner, "host.status", json!({})).await.status, 200, "its own connections still work");
    drop(a);
    let mut ok = false;
    for _ in 0..20 {
        tokio::time::sleep(Duration::from_millis(50)).await;
        if connect(f.srv.addr).await.unwrap().op(&owner, "host.status", json!({})).await.status == 200 {
            ok = true;
            break;
        }
    }
    assert!(ok, "a closed connection gives its place back");
}

/// One address's own logins in a loop cannot spend the 20 starts a second everyone shares: 2 a second (bursts of 8;
/// here 1 and 2).
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn one_address_cannot_spend_the_shared_start_rate() {
    let f = fixture_with("siterate", None, |c| {
        c.limits.site_starts_per_s = 1;
        c.limits.site_starts_burst = 2;
    })
    .await;
    let mut c = connect(f.srv.addr).await.unwrap();
    for _ in 0..2 {
        assert_eq!(c.json("POST", proto::path::LOGIN_START, None, &start_body("owner")).await.status, 200);
    }
    let r = c.json("POST", proto::path::LOGIN_START, None, &start_body("owner")).await;
    assert_eq!((r.status, r.json()["code"].clone(), r.header("retry-after")), (429, json!("rate_limited"), Some("1")));
    tokio::time::sleep(Duration::from_millis(1100)).await;
    assert_eq!(c.json("POST", proto::path::LOGIN_START, None, &start_body("owner")).await.status, 200);
}

/// An upload that brings less than 16 KiB a window (here 300 ms) is ended: it held its connection and its share of
/// the disk guard for good.
#[cfg(unix)]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn slow_uploads_end() {
    let f = fixture_with("slowup", None, |c| {
        c.limits.body_read = Duration::from_millis(300);
        c.stat = Some(Arc::new(|_: &std::fs::File| Ok(u64::MAX)));
    })
    .await;
    let mut c = connect(f.srv.addr).await.unwrap();
    let owner = login_on(&mut c, "owner", &f.owner_pw).await.unwrap().session;
    let head = format!("PUT {} HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {owner}\r\nContent-Length: 1000000\r\n\r\n", proto::path::UPLOAD);
    c.tls.write_all(head.as_bytes()).await.unwrap();
    c.tls.write_all(&[0u8; 100]).await.unwrap();
    c.tls.flush().await.unwrap();
    let t0 = std::time::Instant::now();
    let mut buf = Vec::new();
    let _ = tokio::time::timeout(Duration::from_secs(5), c.tls.read_to_end(&mut buf)).await.expect("an answer and a close in time");
    let text = String::from_utf8_lossy(&buf);
    assert!(text.starts_with("HTTP/1.1 400"), "{text}");
    assert!(text.contains("too slow"), "{text}");
    assert!(t0.elapsed() >= Duration::from_millis(200), "not before its window: {:?}", t0.elapsed());
    assert_eq!(f.srv.core.uploads.len(), 0);
    let left: Vec<_> = std::fs::read_dir(f.dir.join("state/uploads")).unwrap().collect();
    assert!(left.is_empty(), "the part file went");
}

// ---------------------------------------------------------------------------------------------------------------
// Security review round 3 (dev33/cp-core): logins of one's own give their starts back, owners keep their places, a
// client that stops reading, a removed token's upload, the PROXY header's deadline

/// Waits until the server holds `n` connections (a closed one gives its place back once the server sees the close).
async fn total_becomes(f: &Fixture, n: usize, within: Duration) -> bool {
    let end = std::time::Instant::now() + within;
    while std::time::Instant::now() < end {
        if f.srv.core.conns.total() == n {
            return true;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    false
}

/// Logins and tokens that are not owners hold 48 places (here 3 of 4) together: however many of them sign in, an
/// owner still gets a place.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn others_cannot_take_the_owners_places() {
    let f = fixture_with("reserve", None, |c| {
        c.limits.connections_max = 4;
        c.limits.owner_reserved = 1;
    })
    .await;
    let mut a = connect(f.srv.addr).await.unwrap();
    let owner = login_on(&mut a, "owner", &f.owner_pw).await.unwrap().session;
    let tok = a.op(&owner, "host.token_add", json!({"name": "panel", "role": "viewer"})).await.json()["data"]["token"].as_str().unwrap().to_string();
    drop(a);
    assert!(total_becomes(&f, 0, Duration::from_secs(2)).await);
    let mut viewers = Vec::new();
    for _ in 0..3 {
        let mut v = connect(f.srv.addr).await.unwrap();
        assert_eq!(v.op(&tok, "host.status", json!({})).await.status, 200);
        viewers.push(v);
    }
    let mut fourth = connect(f.srv.addr).await.unwrap();
    let r = fourth.op(&tok, "host.status", json!({})).await;
    assert_eq!((r.status, r.json()["code"].clone(), r.header("connection")), (503, json!("full"), Some("close")));
    drop(fourth);
    assert!(total_becomes(&f, 3, Duration::from_secs(2)).await);
    let mut o = connect(f.srv.addr).await.unwrap();
    assert_eq!(o.op(&owner, "host.status", json!({})).await.status, 200, "the owner's place");
}

/// A client that stopped reading (here a download it never takes) held its connection, and its place, for good,
/// even after its login was removed. Writes that make no progress for 60 s (here 300 ms) now end the connection.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_client_that_stops_reading_is_closed() {
    let f = fixture_with("stall", None, |c| c.limits.write_stall = Duration::from_millis(300)).await;
    let backups = f.dir.join("backups");
    std::fs::create_dir_all(&backups).unwrap();
    std::fs::write(backups.join("big.zip"), vec![7u8; 48 * 1024 * 1024]).unwrap();
    f.host.set_area(Area::Backups, None, backups);
    let owner = login(f.srv.addr, "owner", &f.owner_pw).await.unwrap().session;
    assert!(total_becomes(&f, 0, Duration::from_secs(2)).await);
    let mut c = connect(f.srv.addr).await.unwrap();
    let head = format!("GET {}backups/big.zip HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {owner}\r\n\r\n", proto::path::DOWNLOAD_PREFIX);
    c.tls.write_all(head.as_bytes()).await.unwrap();
    c.tls.flush().await.unwrap();
    assert!(total_becomes(&f, 1, Duration::from_secs(2)).await);
    // never read: the server's writes stall, and it lets go
    assert!(total_becomes(&f, 0, Duration::from_secs(5)).await, "the stalled connection was closed");
}

/// A removed token's upload went on (and held its share of the disk guard) for as long as it trickled 16 KiB a
/// minute. Now it stops at the next window.
#[cfg(unix)]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_removed_tokens_upload_stops() {
    let f = fixture_with("uprevoke", None, |c| {
        c.limits.body_read = Duration::from_millis(300);
        c.stat = Some(Arc::new(|_: &std::fs::File| Ok(u64::MAX)));
    })
    .await;
    let mut c = connect(f.srv.addr).await.unwrap();
    let owner = login_on(&mut c, "owner", &f.owner_pw).await.unwrap().session;
    let r = c.op(&owner, "host.token_add", json!({"name": "deployer", "role": "operator"})).await.json();
    let (tok, id) = (r["data"]["token"].as_str().unwrap().to_string(), r["data"]["id"].as_str().unwrap().to_string());
    let mut u = connect(f.srv.addr).await.unwrap();
    let head = format!("PUT {} HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {tok}\r\nContent-Length: 10000000\r\n\r\n", proto::path::UPLOAD);
    u.tls.write_all(head.as_bytes()).await.unwrap();
    u.tls.write_all(&[0u8; 20 * 1024]).await.unwrap();
    u.tls.flush().await.unwrap();
    // under way first: a token removed before the server read the head is only an unknown one
    let parts = || std::fs::read_dir(f.dir.join("state/uploads")).unwrap().count();
    let end = std::time::Instant::now() + Duration::from_secs(5);
    while parts() == 0 && std::time::Instant::now() < end {
        tokio::time::sleep(Duration::from_millis(5)).await;
    }
    assert_eq!(parts(), 1, "the upload began");
    assert_eq!(c.op(&owner, "host.token_remove", json!({"id": id})).await.status, 200);
    let mut buf = Vec::new();
    let _ = tokio::time::timeout(Duration::from_secs(5), u.tls.read_to_end(&mut buf)).await.expect("an answer and a close in time");
    let text = String::from_utf8_lossy(&buf);
    assert!(text.starts_with("HTTP/1.1 401") && text.contains("signed out"), "{text}");
    let left: Vec<_> = std::fs::read_dir(f.dir.join("state/uploads")).unwrap().collect();
    assert!(left.is_empty(), "the part file went");
}

/// The PROXY header and the TLS handshake share one deadline (they had 10 s each), and an IPv4-mapped client address
/// counts, and is logged, as IPv4.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn the_proxy_header_and_tls_share_one_deadline() {
    let f = fixture_with("proxydl", None, |c| {
        c.proxy_from = proxy::parse_list("127.0.0.1").unwrap();
        c.limits.first_request = Duration::from_millis(800);
    })
    .await;
    let t0 = std::time::Instant::now();
    let mut tcp = TcpStream::connect(f.srv.addr).await.unwrap();
    tokio::time::sleep(Duration::from_millis(500)).await;
    tcp.write_all(b"PROXY TCP4 203.0.113.9 192.0.2.1 40000 443\r\n").await.unwrap();
    let mut buf = [0u8; 16];
    let n = tokio::time::timeout(Duration::from_secs(3), tcp.read(&mut buf)).await.expect("closed in time");
    assert!(matches!(n, Ok(0) | Err(_)));
    let took = t0.elapsed();
    assert!(took < Duration::from_millis(1300), "the handshake got what the header left: {took:?}");
    // a TCP6 header with an IPv4-mapped address: the client is 203.0.113.9
    let mut c = connect_proxied(f.srv.addr, b"PROXY TCP6 ::ffff:203.0.113.9 ::ffff:192.0.2.1 40000 443\r\n").await.unwrap();
    assert_eq!(fail_once(&mut c, "owner").await.status, 401);
    let audit = std::fs::read_to_string(f.dir.join("state/audit.jsonl")).unwrap();
    assert!(audit.contains("\"ip\":\"203.0.113.9\"") && !audit.contains("::ffff:"), "{audit}");
}

/// Runs a proxy container (`--network host`) and removes it when dropped.
#[cfg(target_os = "linux")]
struct Container(String);

#[cfg(target_os = "linux")]
impl Drop for Container {
    fn drop(&mut self) {
        let _ = std::process::Command::new("docker").args(["rm", "-f", &self.0]).output();
    }
}

#[cfg(target_os = "linux")]
fn free_port() -> u16 {
    std::net::TcpListener::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port()
}

#[cfg(target_os = "linux")]
async fn proxy_container(image: &str, conf: &Path, mount: &str, port: u16) -> Container {
    let name = format!("kcp-proxy-{}", proto::hex(&crate::control::scram::random::<4>().unwrap()));
    let out = std::process::Command::new("docker")
        .args(["run", "-d", "--rm", "--name", &name, "--network", "host", "-v", &format!("{}:{mount}:ro", conf.display()), image])
        .output()
        .expect("docker");
    assert!(out.status.success(), "{}", String::from_utf8_lossy(&out.stderr));
    let c = Container(name);
    for _ in 0..100 {
        if TcpStream::connect(("127.0.0.1", port)).await.is_ok() {
            return c;
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    panic!("{image} did not listen on {port}");
}

/// The PROXY protocol against real proxies (security review round 3): nginx `stream` with `proxy_protocol on` (v1)
/// and HAProxy with `send-proxy-v2` and a TLV (`crc32c`), each in front of the port. Manual: needs Docker and the
/// images `nginx:alpine` and `haproxy:3.0-alpine`; run with `--ignored proxy_for_real`.
#[cfg(target_os = "linux")]
#[ignore]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn proxy_for_real() {
    let f = fixture_with("realproxy", None, |c| c.proxy_from = proxy::parse_list("127.0.0.1").unwrap()).await;
    let srv = f.srv.addr.port();
    let (p1, p2) = (free_port(), free_port());
    let nginx = f.dir.join("nginx.conf");
    std::fs::write(&nginx, format!("worker_processes 1;\nerror_log /dev/stderr;\nevents {{}}\nstream {{\n  server {{\n    listen 127.0.0.1:{p1};\n    proxy_pass 127.0.0.1:{srv};\n    proxy_protocol on;\n  }}\n}}\n")).unwrap();
    let haproxy = f.dir.join("haproxy.cfg");
    std::fs::write(&haproxy, format!("defaults\n  mode tcp\n  timeout connect 5s\n  timeout client 30s\n  timeout server 30s\nfrontend f\n  bind 127.0.0.1:{p2}\n  default_backend b\nbackend b\n  server s1 127.0.0.1:{srv} send-proxy-v2 proxy-v2-options crc32c check inter 1s\n")).unwrap();
    let _n = proxy_container("nginx:alpine", &nginx, "/etc/nginx/nginx.conf", p1).await;
    let _h = proxy_container("haproxy:3.0-alpine", &haproxy, "/usr/local/etc/haproxy/haproxy.cfg", p2).await;
    // a client at 127.0.1.2 through nginx (v1), one at 127.0.2.3 through HAProxy (v2 with a TLV)
    let via = |p: u16| SocketAddr::from(([127, 0, 0, 1], p));
    let mut a = connect_from(via(p1), "127.0.1.2").await.expect("TLS through nginx");
    login_on(&mut a, "owner", &f.owner_pw).await.expect("a login through nginx");
    let mut b = connect_from(via(p2), "127.0.2.3").await.expect("TLS through HAProxy");
    login_on(&mut b, "owner", &f.owner_pw).await.expect("a login through HAProxy");
    // HAProxy's health checks (connect and close, from the proxy's address) come and go meanwhile
    tokio::time::sleep(Duration::from_millis(2500)).await;
    let session = login_on(&mut b, "owner", &f.owner_pw).await.expect("again, after the checks").session;
    assert_eq!(b.op(&session, "host.status", json!({})).await.status, 200);
    // the proxy's own address without a header: dropped
    assert!(connect(f.srv.addr).await.is_err());
    let audit = std::fs::read_to_string(f.dir.join("state/audit.jsonl")).unwrap();
    assert!(audit.contains("\"ip\":\"127.0.1.2\"") && audit.contains("\"ip\":\"127.0.2.3\""), "{audit}");
    assert!(!audit.contains("\"ip\":\"127.0.0.1\""), "{audit}");
}

// ---------------------------------------------------------------------------------------------------------------
// Security review round 4 (dev33/cp-core): fair shares (login starts, ops in flight), signed-out connections

/// The 20 login starts a second were one bucket that every site drew from, first come, first served: sites starting
/// logins they never finished (and churning the 200 waiting ones) left the owner's start refused most of the time.
/// Now each site has its own bucket, and others spending theirs never spend the owner's. (Here all sites together
/// refill 2 a second, bursts of 2: under the old bucket, the first site's two starts left none for anyone.)
#[cfg(target_os = "linux")]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn other_sites_cannot_spend_the_owners_starts() {
    let f = fixture_with("fairstarts", None, |c| {
        c.limits.login_starts_per_s = 2;
        c.limits.site_starts_burst = 2;
    })
    .await;
    for from in ["127.0.1.2", "127.0.2.3"] {
        let mut a = connect_from(f.srv.addr, from).await.unwrap();
        for _ in 0..2 {
            assert_eq!(a.json("POST", proto::path::LOGIN_START, None, &start_body("owner")).await.status, 200, "{from}");
        }
        let r = a.json("POST", proto::path::LOGIN_START, None, &start_body("owner")).await;
        assert_eq!((r.status, r.json()["code"].clone()), (429, json!("rate_limited")), "{from}: its own bucket is empty");
    }
    let mut o = connect_from(f.srv.addr, "127.0.0.1").await.unwrap();
    login_on(&mut o, "owner", &f.owner_pw).await.expect("the owner's site has its own starts");
}

/// A connection signed in by a token kept its place after the token was removed, for as long as requests (failing
/// ones too) came within 10 s, so removed tokens could hold the places of the logins that are not owners. Now it
/// counts as not signed in again at its next request, and closes when it has not signed in anew within the minute
/// (here 3 s: the sign-ins of this test must fit into it on a busy machine too), whatever it sends.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_removed_tokens_connections_lose_their_places() {
    const LIFETIME: Duration = Duration::from_secs(3);
    let f = fixture_with("signedout", None, |c| c.limits.unauthed_lifetime = LIFETIME).await;
    let mut a = connect(f.srv.addr).await.unwrap();
    let owner = login_on(&mut a, "owner", &f.owner_pw).await.unwrap().session;
    let r = a.op(&owner, "host.token_add", json!({"name": "panel", "role": "viewer"})).await.json();
    let (tok, id) = (r["data"]["token"].as_str().unwrap().to_string(), r["data"]["id"].as_str().unwrap().to_string());
    let mut v = connect(f.srv.addr).await.unwrap();
    assert_eq!(v.op(&tok, "host.status", json!({})).await.status, 200);
    tokio::time::sleep(LIFETIME + Duration::from_millis(300)).await;
    assert_eq!(v.op(&tok, "host.status", json!({})).await.status, 200, "signed in, it outlives the unsigned minute");
    assert_eq!(a.op(&owner, "host.token_remove", json!({"id": id})).await.status, 200);
    let before = f.srv.core.conns.unsigned();
    let t0 = std::time::Instant::now(); // before the request that ends its sign-in, so its minute starts later than this
    let r = v.op(&tok, "host.status", json!({})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (401, json!("auth_required")));
    assert_eq!(f.srv.core.conns.unsigned(), before + 1, "it counts as not signed in again");
    let mut closed = false;
    while t0.elapsed() < LIFETIME * 4 {
        let req = b"GET /v1/health HTTP/1.1\r\nHost: localhost\r\n\r\n";
        if v.tls.write_all(req).await.is_err() {
            closed = true;
            break;
        }
        let mut buf = vec![0u8; 4096];
        match tokio::time::timeout(Duration::from_secs(1), v.tls.read(&mut buf)).await {
            Ok(Ok(0)) | Ok(Err(_)) => {
                closed = true;
                break;
            }
            _ => {}
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    assert!(closed, "health requests do not keep a signed-out connection");
    assert!(t0.elapsed() >= LIFETIME, "not before its minute: {:?}", t0.elapsed());
    assert_eq!(a.op(&owner, "host.status", json!({})).await.status, 200, "the owner's connection stays");
}

/// A relay whose calls take 1.5 s.
struct SlowRelay {
    inner: Arc<StubRelay>,
}

impl Relay for SlowRelay {
    fn upstream(&self) -> tokio::sync::watch::Receiver<Option<Arc<Upstream>>> {
        self.inner.upstream()
    }
    fn call(&self, caller: Caller, op: String, args: Map<String, Value>) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            tokio::time::sleep(Duration::from_millis(1500)).await;
            self.inner.call(caller, op, args).await
        })
    }
    fn subscribe(&self, caller: Caller, topic: String, every: Option<u64>) -> BoxFut<'_, std::result::Result<Subscription, OpError>> {
        self.inner.subscribe(caller, topic, every)
    }
}

/// The relay to Kiln.Admin is one queue (64 in flight, 256 waiting): one viewer's 16 sockets with 64 requests each
/// could fill it, and every owner's op answered `busy`. Now a login or token holds 64 ops in flight (here 2), the
/// logins and tokens that are not owners 192 together (here 3), and the owners' ops still go through.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn one_viewer_cannot_fill_the_relay_for_the_owner() {
    let inner = StubRelay::new();
    inner.set_up(Some(1));
    let relay: Arc<dyn Relay> = Arc::new(SlowRelay { inner });
    let f = fixture_with("opslots", Some(relay), |c| {
        c.limits.ops_per_login = 2;
        c.limits.ops_others = 3;
    })
    .await;
    let mut a = connect(f.srv.addr).await.unwrap();
    let owner = login_on(&mut a, "owner", &f.owner_pw).await.unwrap().session;
    let mut toks = Vec::new();
    for name in ["panel", "panel 2"] {
        let r = a.op(&owner, "host.token_add", json!({"name": name, "role": "viewer"})).await.json();
        toks.push(r["data"]["token"].as_str().unwrap().to_string());
    }
    let mut held = Vec::new();
    for tok in [&toks[0], &toks[0], &toks[1]] {
        let (addr, tok) = (f.srv.addr, tok.clone());
        held.push(tokio::spawn(async move { connect(addr).await.unwrap().op(&tok, "ping", json!({})).await.status }));
    }
    tokio::time::sleep(Duration::from_millis(500)).await;
    let mut c = connect(f.srv.addr).await.unwrap();
    let r = c.op(&toks[0], "ping", json!({})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (503, json!("busy")), "the login's own 2");
    let r = c.op(&toks[1], "ping", json!({})).await;
    assert_eq!((r.status, r.json()["code"].clone()), (503, json!("busy")), "the others' 3");
    let r = a.op(&owner, "ping", json!({})).await;
    assert_eq!(r.status, 200, "the owners' share: {:?}", r.json());
    for h in held {
        assert_eq!(h.await.unwrap(), 200);
    }
    assert_eq!(f.srv.core.op_slots.in_flight(), 0);
    assert_eq!(connect(f.srv.addr).await.unwrap().op(&toks[1], "ping", json!({})).await.status, 200, "places given back");
}
