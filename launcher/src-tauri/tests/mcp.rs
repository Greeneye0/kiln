//! The launcher's MCP server (crate::mcp, docs/kiln/launcher/mcp.md) end to end, in a process of its own: a scratch data
//! folder, home, Steam root and config folders (set before anything reads them), a server folder known as a game with
//! logs full of things a log must never hand out, a game client with saves, a library, a profile, local servers (one
//! without its exe, one Steam updates, one to remove), a rented one and a remote one. The server runs on 127.0.0.1 as the launcher
//! runs it; requests are plain HTTP/1.1 over a socket; `--mcp` runs as the real binary (on Windows as a GUI-subsystem
//! copy, as the release exe is). Nothing here starts a game or a server, downloads anything or runs an .exe path on
//! Linux; the scratch folder goes when the process ends.

#[path = "../src/this_program.rs"]
mod this_program;

use kiln_launcher_lib::mcp::{self, Host};
use kiln_manage::paths::DataDirs;
use serde_json::{Value, json};
use std::io::{BufRead, BufReader, Read, Write};
use std::net::TcpStream;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, MutexGuard, OnceLock};
use std::time::{Duration, Instant};

const USER: &str = "kilntester";
const STEAM_ID: &str = "76561198012345678";
const IP: &str = "203.0.113.7";
const MAIL: &str = "player.one@example.com";
const SECRET: &str = "hunter2secretvalue";
const GAME_ID_HINT: &str = "Enshrouded Dedicated";

struct Fx {
    root: PathBuf,
    data: DataDirs,
    home: PathBuf,
    game_id: String,
    /// A game client (enshrouded.exe, Kiln's folder, saves in the scratch Steam root).
    client_id: String,
    client: PathBuf,
    /// Its save file.
    save: PathBuf,
    /// The local server `lab`'s folder.
    lab: PathBuf,
}

fn put(p: &Path, text: &str) {
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, text).unwrap();
}

/// The log text every log of the fixture carries: the home folder, the user, a Steam id, an address, a mail address
/// and a secret value.
fn noisy_log(home: &Path) -> String {
    format!(
        "2026-12-09T10:00:00Z I kiln: Kiln 0.2.0-dev.32.35 started from {home}/Games/{GAME_ID_HINT}/kiln\n\
         2026-12-09T10:00:01Z I kiln: steam user {STEAM_ID} on {IP}:15636\n\
         2026-12-09T10:00:02Z W kiln: mail {MAIL} token={SECRET}\n\
         2026-12-09T10:00:03Z I kiln: user {USER} folder C:\\Users\\{USER}\\AppData\n\
         2026-12-09T10:00:04Z E kiln: mod lantern-glow failed: NullReferenceException\n",
        home = home.display()
    )
}

/// The fixture, once per process (the environment is set before anything in the launcher reads it). Its scratch folder
/// goes when the process ends ([`remove_at_exit`]); one an earlier run left (it was killed) goes now.
fn fx() -> &'static Fx {
    static FX: OnceLock<Fx> = OnceLock::new();
    FX.get_or_init(|| {
        sweep_old_scratch();
        let root = std::env::temp_dir().join(format!("{SCRATCH}{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        remove_at_exit(&root);
        let home = root.join("home").join(USER);
        let data = DataDirs::at(home.join(".local/share/Kiln"));
        std::fs::create_dir_all(&data.root).unwrap();
        // a Steam root (it has steamapps/): the client's saves are in its userdata
        std::fs::create_dir_all(root.join("steam").join("steamapps")).unwrap();
        // SAFETY: the first thing this test process does, before the launcher or any thread reads these.
        unsafe {
            for (k, v) in [
                ("KILN_DATA_DIR", data.root.clone()),
                ("HOME", home.clone()),
                ("USERPROFILE", home.clone()),
                ("XDG_CONFIG_HOME", home.join(".config")),
                ("XDG_DATA_HOME", home.join(".local/share")),
                ("XDG_STATE_HOME", home.join(".local/state")),
                ("APPDATA", home.join("AppData/Roaming")),
                ("LOCALAPPDATA", home.join("AppData/Local")),
                ("KILN_STEAM_ROOTS", root.join("steam")),
            ] {
                std::env::set_var(k, v);
            }
            for k in ["USER", "USERNAME", "LOGNAME"] {
                std::env::set_var(k, USER);
            }
        }
        // what a launcher's main says first, then the start's gate, as a launcher start opens it
        kiln_launcher_lib::program::set(this_program::this_program());
        kiln_launcher_lib::snapshot::startup::start(&data.root, "0.2.0-dev", "dev", None).unwrap();
        // a dedicated server folder known as a game, with Kiln's logs and a crash report
        let game = home.join("Games").join(GAME_ID_HINT);
        put(&game.join("enshrouded_server.exe"), "MZ not a real exe");
        put(&game.join("kiln/logs/kiln.log"), &noisy_log(&home));
        put(&game.join("kiln/logs/proxy.log"), "proxy: loaded\n");
        put(&game.join("kiln/crash-reports/crash-2026-12-09_10-00-05.txt"), &noisy_log(&home));
        put(&game.join("logs/enshrouded_server.log"), &noisy_log(&home));
        let g = kiln_manage::game::add_with(&data, &game, &[]).unwrap();
        // two mods in the library, a profile
        let mut folders = vec![];
        for (name, manifest) in [
            ("glow", r#"{"id": "lantern-glow", "version": "1.9.0", "apiVersion": "0.2", "updates": {"provider": "github", "repository": "example-org/lantern-glow"}}"#),
            ("local", r#"{"id": "local-tweaks", "version": "0.4.0", "apiVersion": "0.2"}"#),
            ("trash", r#"{"id": "trash-mod", "version": "0.1.0", "apiVersion": "0.2"}"#),
        ] {
            put(&root.join("src").join(name).join("kiln.mod.json"), manifest);
            folders.push(root.join("src").join(name));
        }
        kiln_manage::library::import(&data, &folders, &mut kiln_manage::task::NoProgress).unwrap();
        kiln_manage::profile::create(&data, "Main", None).unwrap();
        // a mod folder the Library does not have yet (library_add)
        put(&root.join("src/extra/kiln.mod.json"), r#"{"id": "extra-lights", "version": "1.0.0", "apiVersion": "0.2"}"#);
        // a game client with Kiln's folder, and its saves in the scratch Steam root
        let client = home.join("Games").join("Enshrouded");
        put(&client.join("enshrouded.exe"), "MZ not a real exe");
        put(&client.join("kiln/logs/kiln.log"), "client\n");
        let save = root.join("steam/userdata/12345678/1203620/remote/character0.ksd");
        put(&save, "save-1");
        // the game's own rotating copy of it (saves_list counts it, include_backups lists it)
        put(&save.with_file_name("character0.ksd.backup-1"), "save-0");
        // two old-format files of one world, where the game puts them once it has converted them (saves_list: oldCopies)
        put(&save.with_file_name("migrated").join("3ad85aea-1"), "old-1");
        put(&save.with_file_name("migrated").join("3ad85aea-index"), "{}");
        let c = kiln_manage::game::add_with(&data, &client, &[]).unwrap();
        // local servers (the Windows runner's records): lab, bare (no enshrouded_server.exe: a start stops there), doomed
        // (server_remove deletes it); steamy (Steam updates it itself); and rented and remote servers
        let srv = home.join("Servers").join("lab");
        put(&srv.join("enshrouded_server.exe"), "MZ");
        put(&srv.join("logs/enshrouded_server.log"), &noisy_log(&home));
        put(&srv.join("kiln/logs/kiln.log"), &noisy_log(&home));
        put(&srv.join("savegame/3ad85aea"), "world-1");
        let bare = home.join("Servers").join("bare");
        put(&bare.join("kiln/logs/kiln.log"), "bare\n");
        let doomed = home.join("Servers").join("doomed");
        put(&doomed.join("enshrouded_server.exe"), "MZ");
        put(&doomed.join("savegame/world"), "doomed");
        let steamy = home.join("Servers").join("steamy");
        put(&steamy.join("enshrouded_server.exe"), "MZ");
        use kiln_manage::server::instance::{InstanceKind, ServerInstance, ServerRunner};
        for (id, runner, dir) in [("lab", ServerRunner::Windows, Some(srv.clone())), ("rented", ServerRunner::Rented, None),
            ("remote", ServerRunner::Remote, None), ("bare", ServerRunner::Windows, Some(bare)),
            ("doomed", ServerRunner::Windows, Some(doomed)), ("steamy", ServerRunner::Steam, Some(steamy))] {
            let kind = if runner == ServerRunner::Remote { InstanceKind::Remote } else { InstanceKind::Local };
            let i = ServerInstance {
                id: id.into(), name: format!("{id} server"), kind, dir, port: 15636, query_port: 15637, wine: None,
                policy: "ask".into(), source: "launcher".into(), remote: None, runner, prefix: None, backup_dir: None, kilnctl: None,
                stop_timeout_s: 90,
            };
            put(&data.root.join("servers").join(format!("{id}.json")), &serde_json::to_string(&i).unwrap());
        }
        Fx { root, data, home, game_id: g.id, client_id: c.id, client, save, lab: srv }
    })
}

/// The scratch folders' names: `<temp>/kiln-launcher-mcp-<pid>`.
const SCRATCH: &str = "kiln-launcher-mcp-";

/// Removes `dir` when the process ends: the C runtime's exit handlers run after the last test (libtest ends with
/// `exit`), on Linux, macOS and Windows alike.
fn remove_at_exit(dir: &Path) {
    static DIR: OnceLock<PathBuf> = OnceLock::new();
    if DIR.set(dir.to_path_buf()).is_err() {
        return;
    }
    unsafe extern "C" {
        fn atexit(f: extern "C" fn()) -> std::ffi::c_int;
    }
    extern "C" fn remove() {
        if let Some(d) = DIR.get() {
            let _ = std::fs::remove_dir_all(d);
        }
    }
    // SAFETY: atexit takes a plain function pointer; `remove` touches only the static above.
    unsafe {
        atexit(remove);
    }
}

/// Scratch folders of earlier runs whose process is gone (one that was killed before its exit handlers ran).
fn sweep_old_scratch() {
    for e in std::fs::read_dir(std::env::temp_dir()).into_iter().flatten().flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if let Some(pid) = name.strip_prefix(SCRATCH).and_then(|p| p.parse::<u32>().ok())
            && pid != std::process::id()
            && !kiln_manage::proc::alive(pid)
        {
            let _ = std::fs::remove_dir_all(e.path());
        }
    }
}

/// The tests share the process's one server: one at a time.
fn serial() -> MutexGuard<'static, ()> {
    static M: Mutex<()> = Mutex::new(());
    M.lock().unwrap_or_else(|e| e.into_inner())
}

#[derive(Default)]
struct TestHost {
    events: Mutex<Vec<(String, Value)>>,
}

impl Host for TestHost {
    fn version(&self) -> String {
        "0.2.0-dev.32.35".into()
    }
    fn emit(&self, event: &str, payload: Value) {
        self.events.lock().unwrap().push((event.to_string(), payload));
    }
}

impl TestHost {
    fn seen(&self, event: &str) -> Vec<Value> {
        self.events.lock().unwrap().iter().filter(|(e, _)| e == event).map(|(_, p)| p.clone()).collect()
    }
}

/// The server on, as the switch turns it on; (host, port, token).
fn on(f: &Fx) -> (Arc<TestHost>, u16, String) {
    mcp::stop(None, false);
    let host = Arc::new(TestHost::default());
    let st = mcp::apply(host.clone(), &f.data, true);
    assert!(st.listening, "{st:?}");
    (host, st.port.unwrap(), st.token.unwrap())
}

// ---------------------------------------------------------------- a plain HTTP/1.1 client

struct Resp {
    status: u16,
    headers: Vec<(String, String)>,
    body: String,
}

impl Resp {
    fn header(&self, name: &str) -> Option<&str> {
        self.headers.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)).map(|(_, v)| v.as_str())
    }
    fn rpc(&self) -> Value {
        if self.header("content-type").is_some_and(|c| c.starts_with("text/event-stream")) {
            for line in self.body.lines() {
                if let Some(d) = line.strip_prefix("data:")
                    && let Ok(v) = serde_json::from_str::<Value>(d.trim())
                    && (v.get("result").is_some() || v.get("error").is_some())
                {
                    return v;
                }
            }
            panic!("no JSON-RPC message in the stream: {}", self.body);
        }
        serde_json::from_str(&self.body).unwrap_or_else(|e| panic!("{e}: {}", self.body))
    }
}

fn http(port: u16, method: &str, path: &str, headers: &[(&str, &str)], body: &[u8]) -> Resp {
    let mut s = TcpStream::connect(("127.0.0.1", port)).unwrap();
    s.set_read_timeout(Some(Duration::from_secs(60))).unwrap();
    let mut req = format!("{method} {path} HTTP/1.1\r\nConnection: close\r\nContent-Length: {}\r\n", body.len());
    if !headers.iter().any(|(k, _)| k.eq_ignore_ascii_case("host")) {
        req.push_str(&format!("Host: 127.0.0.1:{port}\r\n"));
    }
    for (k, v) in headers {
        req.push_str(&format!("{k}: {v}\r\n"));
    }
    req.push_str("\r\n");
    s.write_all(req.as_bytes()).unwrap();
    s.write_all(body).unwrap();
    let mut raw = vec![];
    let _ = s.read_to_end(&mut raw);
    let split = raw.windows(4).position(|w| w == b"\r\n\r\n").unwrap_or_else(|| panic!("no response head: {:?}", String::from_utf8_lossy(&raw)));
    let head = String::from_utf8_lossy(&raw[..split]).into_owned();
    let mut body = raw[split + 4..].to_vec();
    let mut lines = head.lines();
    let status: u16 = lines.next().unwrap().split_whitespace().nth(1).unwrap().parse().unwrap();
    let headers: Vec<(String, String)> = lines.filter_map(|l| l.split_once(':').map(|(k, v)| (k.trim().to_string(), v.trim().to_string()))).collect();
    if headers.iter().any(|(k, v)| k.eq_ignore_ascii_case("transfer-encoding") && v.contains("chunked")) {
        let mut out = vec![];
        let mut rest = &body[..];
        while let Some(p) = rest.windows(2).position(|w| w == b"\r\n") {
            let n = usize::from_str_radix(String::from_utf8_lossy(&rest[..p]).trim(), 16).unwrap_or(0);
            if n == 0 {
                break;
            }
            out.extend_from_slice(&rest[p + 2..p + 2 + n]);
            rest = &rest[p + 2 + n + 2..];
        }
        body = out;
    }
    Resp { status, headers, body: String::from_utf8_lossy(&body).into_owned() }
}

fn post(port: u16, token: Option<&str>, extra: &[(&str, &str)], msg: &Value) -> Resp {
    let auth = token.map(|t| format!("Bearer {t}"));
    let mut h: Vec<(&str, &str)> = vec![("Content-Type", "application/json"), ("Accept", "application/json, text/event-stream")];
    if let Some(a) = &auth {
        h.push(("Authorization", a));
    }
    h.extend_from_slice(extra);
    http(port, "POST", "/mcp", &h, msg.to_string().as_bytes())
}

fn rpc(port: u16, token: &str, method: &str, params: Value) -> Value {
    let r = post(port, Some(token), &[], &json!({"jsonrpc": "2.0", "id": 1, "method": method, "params": params}));
    assert_eq!(r.status, 200, "{method}: {} {}", r.status, r.body);
    assert_eq!(r.header("access-control-allow-origin"), None, "no CORS, ever");
    r.rpc()
}

/// tools/call: (text, isError).
fn call(port: u16, token: &str, name: &str, args: Value) -> (String, bool) {
    let r = rpc(port, token, "tools/call", json!({"name": name, "arguments": args}));
    let text = r["result"]["content"][0]["text"].as_str().unwrap_or_else(|| panic!("{name}: {r}")).to_string();
    (text, r["result"]["isError"] == true)
}

/// The next question the launcher asks (a `kiln://mcp-confirm` ask newer than `seen` asks), answered Yes or No by the
/// player; None: nobody answers (it times out). Returns the question.
fn answer(host: &Arc<TestHost>, yes: Option<bool>) -> std::thread::JoinHandle<Value> {
    let h = host.clone();
    let before = asks(host);
    std::thread::spawn(move || {
        let until = Instant::now() + Duration::from_secs(30);
        loop {
            let seen: Vec<Value> = h.seen(mcp::confirm::EVENT).into_iter().filter(|a| a["state"] == "ask").collect();
            if seen.len() > before {
                let a = seen[before].clone();
                let id = a["id"].as_str().unwrap().to_string();
                if let Some(yes) = yes {
                    // the page's click, once the question is open
                    while !mcp::confirm::pending().iter().any(|p| p.id == id) {
                        assert!(Instant::now() < until, "the question was never open");
                        std::thread::sleep(Duration::from_millis(10));
                    }
                    mcp::confirm::answer(&id, yes).unwrap();
                }
                return a;
            }
            assert!(Instant::now() < until, "no question came");
            std::thread::sleep(Duration::from_millis(20));
        }
    })
}

/// How many questions the launcher asked so far.
fn asks(host: &TestHost) -> usize {
    host.seen(mcp::confirm::EVENT).iter().filter(|a| a["state"] == "ask").count()
}

/// The task a tool started (its answer's taskId), waited for until it ended: the task.
fn finished(port: u16, token: &str, answer: &str) -> Value {
    let v: Value = serde_json::from_str(answer).unwrap_or_else(|e| panic!("{e}: {answer}"));
    let id = v["taskId"].as_str().unwrap_or_else(|| panic!("no taskId: {answer}")).to_string();
    let until = Instant::now() + Duration::from_secs(120);
    loop {
        let (t, err) = call(port, token, "task_get", json!({"task_id": id, "wait_s": 30}));
        assert!(!err, "{t}");
        let t: Value = serde_json::from_str(&t).unwrap();
        if t["state"] != "running" && t["state"] != "queued" {
            return t;
        }
        assert!(Instant::now() < until, "task {id} still runs: {t}");
    }
}

/// A short question timeout while it lives (the player's 2 minutes again after).
struct ShortAnswers;
impl ShortAnswers {
    fn new(ms: u64) -> ShortAnswers {
        mcp::confirm::set_timeout_for_tests(Duration::from_millis(ms));
        ShortAnswers
    }
}
impl Drop for ShortAnswers {
    fn drop(&mut self) {
        mcp::confirm::set_timeout_for_tests(mcp::confirm::TIMEOUT);
    }
}

fn launcher_log(f: &Fx) -> String {
    std::fs::read_to_string(f.data.logs().join("launcher.log")).unwrap_or_default()
}

fn connects(port: u16) -> bool {
    TcpStream::connect_timeout(&([127, 0, 0, 1], port).into(), Duration::from_millis(500)).is_ok()
}

/// No answer holds the server's own token, and none is redacted (0.2.0-dev.32.36: the player's own assistant sees the
/// launcher's data as it is).
fn assert_plain(what: &str, text: &str, token: &str) {
    assert!(!text.contains(token), "{what} hands out the server's token:\n{text}");
    for mark in ["<redacted>", "<home>", "<user>", "<steamid>", "<ip>", "<email>", "<host>", "<player>"] {
        assert!(!text.contains(mark), "{what} is redacted ({mark}):\n{text}");
    }
}

/// The home folder as a JSON string holds it (Windows' backslashes escaped).
fn home_json(f: &Fx) -> String {
    serde_json::to_string(&f.home.display().to_string()).unwrap().trim_matches('"').to_string()
}

/// Nothing the support report holds (what Save report, Copy summary and Send to Kiln support save, upload or post)
/// names this PC's user, home, Steam id, address, mail or a secret value.
fn assert_report_redacted(what: &str, text: &str, f: &Fx) {
    let home = f.home.display().to_string();
    for bad in [home.clone(), home_json(f), USER.to_string(), STEAM_ID.into(), IP.into(), MAIL.into(), SECRET.into()] {
        assert!(!text.contains(&bad), "the support report's {what} holds {bad:?}:\n{text}");
    }
}

// ---------------------------------------------------------------- tests

#[test]
fn the_switch_is_off_by_default_and_turns_the_server_on_and_off() {
    let f = fx();
    let _s = serial();
    assert!(!kiln_launcher_lib::commands::app::LauncherSettings::default().mcp_enabled, "off by default");
    let st: kiln_launcher_lib::commands::app::LauncherSettings = serde_json::from_str("{}").unwrap();
    assert!(!st.mcp_enabled, "an older settings.json: off");
    mcp::stop(Some(&f.data), true);
    let file = mcp::endpoint::path(&f.data);
    assert!(!file.exists());
    let off = mcp::status(&f.data, false);
    assert!(!off.listening && off.port.is_none() && off.token.is_none(), "{off:?}");
    assert_eq!(off.args, vec!["--mcp".to_string()]);

    let (_host, port, token) = on(f);
    assert!(connects(port));
    // the endpoint file: the port, the token, the user's alone
    let ep: Value = serde_json::from_str(&std::fs::read_to_string(&file).unwrap()).unwrap();
    assert_eq!(ep["port"], port);
    assert_eq!(ep["token"], token.as_str());
    assert_eq!(ep["url"], format!("http://127.0.0.1:{port}/mcp"));
    assert!(token.len() >= 64, "{token}");
    assert_user_only(&file);
    // a second "on" keeps the same server
    assert_eq!(mcp::apply(Arc::new(TestHost::default()), &f.data, true).port, Some(port));

    // off: nothing listens, the token is forgotten
    let st = mcp::apply(Arc::new(TestHost::default()), &f.data, false);
    assert!(!st.listening);
    assert!(!connects(port), "still listening on {port} after the switch went off");
    assert!(!file.exists(), "the endpoint file (its token) stays after off");
    // on again: a new token
    let (_h, port2, token2) = on(f);
    assert_ne!(token2, token);
    assert!(connects(port2));
    // the launcher's exit: closed, the file stays for the next start, which keeps port and token
    mcp::stop(None, false);
    assert!(!connects(port2));
    assert!(file.exists());
    let (_h, port3, token3) = on(f);
    assert_eq!((port3, token3.as_str()), (port2, token2.as_str()), "the next start listens where the last one did");
    mcp::stop(None, false);
    let log = std::fs::read_to_string(f.data.logs().join("launcher.log")).unwrap_or_default();
    assert!(log.contains("mcp: AI assistants' server listening on http://127.0.0.1:"), "{log}");
    assert!(log.contains("switched off; the token is forgotten"), "{log}");
}

#[cfg(unix)]
fn assert_user_only(file: &Path) {
    use std::os::unix::fs::PermissionsExt;
    assert_eq!(std::fs::metadata(file).unwrap().permissions().mode() & 0o777, 0o600);
}

#[cfg(windows)]
fn assert_user_only(file: &Path) {
    // icacls: one entry, the user's, full control, nothing inherited (a protected DACL)
    let out = std::process::Command::new("icacls").arg(file).output().unwrap();
    let text = String::from_utf8_lossy(&out.stdout).to_string();
    let path = file.display().to_string();
    let aces: Vec<&str> = text.lines().take_while(|l| !l.trim().is_empty())
        .map(|l| l.strip_prefix(path.as_str()).unwrap_or(l).trim()).filter(|l| !l.is_empty()).collect();
    assert_eq!(aces.len(), 1, "{text}");
    assert!(aces[0].contains("(F)") && !aces[0].contains("(I)"), "{text}");
    for other in ["Everyone", "BUILTIN", "Authenticated Users", "SYSTEM"] {
        assert!(!aces[0].contains(other), "{text}");
    }
}

#[test]
fn every_request_needs_the_token_the_host_and_no_browser() {
    let f = fx();
    let _s = serial();
    let (_host, port, token) = on(f);
    let init = json!({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "t", "version": "1"}}});
    // no token, a wrong one, another scheme
    let r = post(port, None, &[], &init);
    assert_eq!(r.status, 401, "{}", r.body);
    assert!(r.header("www-authenticate").is_some_and(|h| h.starts_with("Bearer")));
    assert_eq!(post(port, Some("kiln-mcp-0000"), &[], &init).status, 401);
    assert_eq!(post(port, Some(&token[..token.len() - 1]), &[], &init).status, 401);
    let basic = format!("Basic {token}");
    assert_eq!(http(port, "POST", "/mcp", &[("Authorization", &basic), ("Content-Type", "application/json")], init.to_string().as_bytes()).status, 401);
    // a foreign Host (DNS rebinding), a Host without the port, a browser's Origin, a CORS preflight: refused with the token
    for host in ["evil.example", &format!("evil.example:{port}"), "127.0.0.1", "localhost", &format!("127.0.0.2:{port}")] {
        let r = post(port, Some(&token), &[("Host", host)], &init);
        assert_eq!(r.status, 403, "Host {host}: {}", r.body);
    }
    // (the launcher's own check refuses every Origin, even its own address; rmcp's origin validation behind it is a
    // second wall, so the body says which one answered)
    for origin in ["https://evil.example", "http://127.0.0.1", "null", &format!("http://127.0.0.1:{port}")] {
        let r = post(port, Some(&token), &[("Origin", origin)], &init);
        assert_eq!(r.status, 403, "Origin {origin}: {}", r.body);
        assert!(r.body.contains("browser pages cannot use"), "Origin {origin}: {}", r.body);
        assert_eq!(r.header("access-control-allow-origin"), None);
    }
    let auth = format!("Bearer {token}");
    let p = http(port, "OPTIONS", "/mcp", &[("Origin", "https://evil.example"), ("Access-Control-Request-Method", "POST"), ("Authorization", &auth)], b"");
    assert_eq!(p.status, 403);
    assert_eq!(p.header("access-control-allow-origin"), None);
    assert_eq!(http(port, "GET", "/other", &[("Authorization", &auth)], b"").status, 404);
    // the right request
    let r = post(port, Some(&token), &[("Host", &format!("localhost:{port}"))], &init);
    assert_eq!(r.status, 200, "{}", r.body);
    let v = r.rpc();
    assert_eq!(v["result"]["serverInfo"]["name"], "kiln-launcher", "{v}");
    assert!(v["result"]["instructions"].as_str().unwrap().contains("status"));
    // the tools: read-only, change and destructive ones; none touching the game's launch, accounts or raw admin calls
    let list = rpc(port, &token, "tools/list", json!({}));
    let tools = list["result"]["tools"].as_array().unwrap_or_else(|| panic!("{list}"));
    let names: Vec<&str> = tools.iter().map(|t| t["name"].as_str().unwrap()).collect();
    assert_eq!(names, READ.iter().chain(CHANGE).chain(DESTRUCTIVE).copied().collect::<Vec<_>>());
    for t in tools {
        let name = t["name"].as_str().unwrap();
        assert_eq!(t["annotations"]["readOnlyHint"], READ.contains(&name), "{t}");
        let removes = DESTRUCTIVE.contains(&name) || MAY_REMOVE.contains(&name);
        assert_eq!(t["annotations"]["destructiveHint"], removes, "{t}");
        assert_eq!(t["inputSchema"]["type"], "object", "{t}");
        // a tool that removes takes `confirm`
        assert_eq!(t["inputSchema"]["properties"]["confirm"].is_object(), removes, "{t}");
        for never in ["admin", "launch", "play", "nexus", "login", "password", "secret"] {
            assert!(!name.contains(never), "{name}");
        }
    }
    let open: Vec<&str> = tools.iter().filter(|t| t["annotations"]["openWorldHint"] == true).map(|t| t["name"].as_str().unwrap()).collect();
    assert_eq!(open, ["updates_check", "server_create", "server_update"], "what reaches the internet: mod sources, SteamCMD");
    let unknown = rpc(port, &token, "tools/call", json!({"name": "admin_call", "arguments": {}}));
    assert!(unknown["error"].is_object(), "{unknown}");
    // Rotate: the old token is refused at once, the new one (in the file) works
    let st = mcp::rotate(&f.data).unwrap();
    let new = st.token.unwrap();
    assert_ne!(new, token);
    assert_eq!(post(port, Some(&token), &[], &init).status, 401);
    assert_eq!(post(port, Some(&new), &[], &init).status, 200);
    assert_eq!(mcp::endpoint::read(&mcp::endpoint::path(&f.data)).unwrap().token, new);
    mcp::stop(None, false);
    assert!(mcp::rotate(&f.data).is_err(), "Rotate needs the server on");
}

#[test]
fn every_read_tool_answers_with_the_real_data() {
    let f = fx();
    let _s = serial();
    let (host, port, token) = on(f);
    let g = f.game_id.as_str();
    let home = home_json(f);
    let ok = |name: &str, args: Value| -> String {
        let (text, err) = call(port, &token, name, args.clone());
        assert!(!err, "{name} {args}: {text}");
        assert_plain(name, &text, &token);
        text
    };
    let status = ok("status", json!({}));
    let sv: Value = serde_json::from_str(&status).unwrap();
    assert!(sv["games"].as_array().unwrap().iter().any(|x| x["id"] == g), "{status}");
    assert!(status.contains(&home) && status.contains(USER), "the paths are the real ones: {status}");
    assert_eq!(sv["launcher"]["version"], "0.2.0-dev.32.35");
    assert!(sv["servers"].as_array().unwrap().iter().any(|s| s["id"] == "lab" && s["thisPc"] == true), "{status}");
    assert!(sv["servers"].as_array().unwrap().iter().any(|s| s["id"] == "rented" && s["thisPc"] == false), "{status}");
    ok("status", json!({"game_id": g}));
    let profiles = ok("profiles_list", json!({}));
    let pv: Value = serde_json::from_str(&profiles).unwrap();
    let pid = pv[0]["id"].as_str().unwrap_or_else(|| panic!("{profiles}")).to_string();
    assert!(ok("profile_get", json!({"profile_id": pid})).contains("Main"));
    // the library in short (no manifests), and whole with full
    let mods = ok("mods_list", json!({}));
    assert!(mods.contains("lantern-glow") && mods.contains("local-tweaks"), "{mods}");
    let mv: Value = serde_json::from_str(&mods).unwrap();
    let glow = mv.as_array().unwrap().iter().find(|m| m["id"] == "lantern-glow").unwrap_or_else(|| panic!("{mods}"));
    assert_eq!((glow["kind"].as_str(), glow["version"].as_str()), (Some("kiln"), Some("1.9.0")), "{glow}");
    assert!(glow["folder"].as_str().is_some_and(|p| p.contains(USER)), "the Library folder as it is: {glow}");
    assert!(glow.get("manifest").is_none() && glow.get("versions").is_none() && glow["authors"].is_array() && glow.get("enabled").is_some(), "{glow}");
    assert!(!mods.contains("apiVersion"), "the short list carries no manifest: {mods}");
    let full = ok("mods_list", json!({"kind": "kiln", "full": true}));
    let fv: Value = serde_json::from_str(&full).unwrap();
    let whole = fv.as_array().unwrap().iter().find(|m| m["id"] == "lantern-glow").unwrap();
    assert_eq!(whole["versions"][0]["manifest"]["updates"]["repository"], "example-org/lantern-glow", "{whole}");
    assert!(!ok("mods_list", json!({"kind": "native"})).contains("lantern-glow"));
    let logs = ok("logs_list", json!({"game_id": g}));
    assert!(logs.contains("kiln/logs/kiln.log") && logs.contains("kiln/crash-reports/"), "{logs}");
    // a log: the tail as it is on disk (home, user, Steam id, address, mail)
    let log = ok("logs_read", json!({"game_id": g, "file": "kiln/logs/kiln.log"}));
    for real in [USER, STEAM_ID, IP, MAIL] {
        assert!(log.contains(real), "{real} missing: {log}");
    }
    assert!(log.contains(&home) && log.contains("NullReferenceException"), "{log}");
    let last = ok("logs_read", json!({"game_id": g, "file": "kiln/logs/kiln.log", "lines": 1}));
    let lv: Value = serde_json::from_str(&last).unwrap();
    assert_eq!(lv["text"].as_str().unwrap().lines().count(), 1, "{last}");
    let only = ok("logs_read", json!({"game_id": g, "file": "kiln/logs/kiln.log", "contains": "nullreference"}));
    assert!(serde_json::from_str::<Value>(&only).unwrap()["text"].as_str().unwrap().starts_with("2026-12-09T10:00:04Z E"), "{only}");
    // `contains` looks at the text as it is
    let steam = ok("logs_read", json!({"game_id": g, "file": "kiln/logs/kiln.log", "contains": STEAM_ID}));
    assert!(serde_json::from_str::<Value>(&steam).unwrap()["text"].as_str().unwrap().starts_with("2026-12-09T10:00:01Z I"), "{steam}");
    let small = ok("logs_read", json!({"game_id": g, "file": "logs/enshrouded_server.log", "max_bytes": 100}));
    assert!(serde_json::from_str::<Value>(&small).unwrap()["text"].as_str().unwrap().len() <= 120, "{small}");
    // the launcher's own log, which holds the server's lines
    assert!(ok("logs_read", json!({"file": "launcher.log"})).contains("mcp: AI assistants"));
    // a path out of the game folder is refused, in a sentence that reads as one
    let (e, err) = call(port, &token, "logs_read", json!({"game_id": g, "file": "../../../etc/passwd"}));
    assert!(err, "{e}");
    assert_eq!(e, "[invalid_argument] \"../../../etc/passwd\" is not a log file name: use a name from the list of logs.");
    let crashes = ok("crash_reports", json!({"game_id": g}));
    assert!(crashes.contains("crash-2026-12-09_10-00-05.txt"), "{crashes}");
    let crash = ok("logs_read", json!({"game_id": g, "file": "kiln/crash-reports/crash-2026-12-09_10-00-05.txt"}));
    assert!(crash.contains(STEAM_ID), "{crash}");
    // what the support report finds, with the real paths (this answer only)
    let d = ok("diagnose", json!({"game_id": g}));
    let dv: Value = serde_json::from_str(&d).unwrap();
    assert!(dv["summary"].as_str().is_some_and(|s| !s.is_empty()), "{d}");
    assert!(dv["findings"].is_array(), "{d}");
    let full = ok("diagnose", json!({"game_id": g, "full": true}));
    assert!(full.contains("summary.txt"), "{}", &full[..full.len().min(2000)]);
    assert!(full.contains(&home), "diagnose names the real folders: {}", &full[..full.len().min(4000)]);
    ok("diagnose", json!({}));
    // Kiln Doctor's check: findings and history, nothing written
    let doc: Value = serde_json::from_str(&ok("doctor_scan", json!({"game_id": g}))).unwrap();
    assert!(doc["findings"].is_array() && doc["history"].is_array() && doc["gameId"] == g, "{doc}");
    let servers = ok("servers_list", json!({}));
    assert!(servers.contains("\"lab\"") && servers.contains(&home), "{servers}");
    ok("server_status", json!({"server_id": "lab"}));
    // the capability rows only when asked (a stopped server has no report: null either way); a bad kind is refused
    for rows in [json!("failed"), json!(true), json!(false), json!("NOT-OK")] {
        let st: Value = serde_json::from_str(&ok("server_status", json!({"server_id": "lab", "capabilities": rows}))).unwrap();
        assert!(st["id"] == "lab" && st["capabilities"].is_null(), "{rows}: {st}");
    }
    for bad in [json!("broken"), json!("none"), json!(3), json!(["all"])] {
        let (t, err) = call(port, &token, "server_status", json!({"server_id": "lab", "capabilities": bad}));
        assert!(err && t.starts_with("[invalid_argument]") && t.contains("\"capabilities\""), "{bad}: {t}");
    }
    let (t, err) = call(port, &token, "server_status", json!({"server_id": "no-such-server", "capabilities": "all"}));
    assert!(err && t.starts_with("[not_found]"), "{t}");
    // the schema says what the argument takes
    let list = rpc(port, &token, "tools/list", json!({}));
    let def = list["result"]["tools"].as_array().unwrap().iter().find(|t| t["name"] == "server_status").unwrap().clone();
    let arg = &def["inputSchema"]["properties"]["capabilities"];
    assert_eq!((arg["anyOf"][0]["type"].as_str(), &arg["anyOf"][1]["enum"]), (Some("boolean"), &json!(["all", "not_ok", "missing", "failed", "pending"])), "{def}");
    assert_eq!(def["inputSchema"]["required"], json!(["server_id"]), "{def}");
    ok("server_mods", json!({"server_id": "lab"}));
    ok("server_backups", json!({"server_id": "lab"}));
    let slog = ok("logs_read", json!({"server_id": "lab", "file": "kiln/logs/kiln.log"}));
    assert!(slog.contains(STEAM_ID) && slog.contains(IP), "{slog}");
    // a rented server stays in the launcher's own pages
    for (tool, args) in [("server_status", json!({"server_id": "rented"})), ("logs_list", json!({"server_id": "rented"})), ("server_mods", json!({"server_id": "rented"}))] {
        let (text, err) = call(port, &token, tool, args);
        assert!(err && text.contains("remote or rented"), "{tool}: {text}");
    }
    // saves: a server folder has none of the client's slots, but the call answers through the command all the same
    let (saves, _) = call(port, &token, "saves_list", json!({"game_id": g}));
    assert_plain("saves_list", &saves, &token);
    // the client's slots by where they are, the game's rotating copies only counted unless asked for
    let slots: Value = serde_json::from_str(&ok("saves_list", json!({"game_id": f.client_id}))).unwrap();
    let steam = slots.as_array().unwrap().iter().find(|l| l["location"] == "steam-12345678").unwrap_or_else(|| panic!("{slots}"));
    assert_eq!(steam["steamId"], "12345678");
    let files: Vec<&str> = steam["slots"].as_array().unwrap().iter().map(|s| s["file"].as_str().unwrap()).collect();
    assert!(files.contains(&"character0.ksd") && !files.iter().any(|n| n.contains(".backup-")), "{steam}");
    assert_eq!((steam["rotatingBackups"].as_u64(), steam.get("rotatingBackupFiles")), (Some(1), None), "{steam}");
    assert!(steam["slots"][0]["path"].as_str().is_some_and(|p| p.contains("userdata")), "{steam}");
    // the old copies are no slots: where they are and how many, and nothing for a location without any
    assert!(!files.iter().any(|n| n.starts_with("3ad85aea")), "{steam}");
    assert_eq!(steam["oldCopies"].as_array().map(Vec::len), Some(1), "{steam}");
    assert_eq!(steam["oldCopies"][0]["count"], 1, "{steam}");
    assert!(steam["oldCopies"][0]["folder"].as_str().is_some_and(|p| p.replace('\\', "/").ends_with("/1203620/remote/migrated")), "{steam}");
    assert!(slots.as_array().unwrap().iter().all(|l| l["location"] == "steam-12345678" || l.get("oldCopies").is_none()), "{slots}");
    let all: Value = serde_json::from_str(&ok("saves_list", json!({"game_id": f.client_id, "include_backups": true}))).unwrap();
    let steam = all.as_array().unwrap().iter().find(|l| l["location"] == "steam-12345678").unwrap();
    assert_eq!(steam["rotatingBackupFiles"][0]["file"], "character0.ksd.backup-1", "{steam}");
    assert!(ok("saves_backups", json!({"game_id": f.client_id})).starts_with('['));
    // the mod update check, offline: what is remembered, and the launcher's pages hear it
    let u = ok("updates_check", json!({"offline": true}));
    assert!(u.contains("lantern-glow"), "{u}");
    assert_eq!(host.seen("kiln://mod-updates").len(), 1);
    // a task id nobody started; bad arguments
    let (t, err) = call(port, &token, "task_get", json!({"task_id": "nope-1"}));
    assert!(err && t.contains("not_found"), "{t}");
    let (t, err) = call(port, &token, "profile_get", json!({}));
    assert!(err && t.contains("profile_id"), "{t}");
    let (t, err) = call(port, &token, "logs_list", json!({"game_id": g, "server_id": "lab"}));
    assert!(err && t.contains("not both"), "{t}");
    mcp::stop(None, false);

    // a change call's line in launcher.log, as the MCP server writes it: the arguments as the agent sent them (credentials
    // blanked only)
    let sent = json!({"path": format!("{}/Downloads/pack.kilnpack", f.home.display()), "note": format!("{USER} {STEAM_ID} {IP} {MAIL}"),
        "url": "https://example.org/private/pack.zip", "host": "lab.example.net", "accountName": "frostacct", "password": SECRET});
    mcp::audit::change("package_install", &sent, &format!("refused or failed: [not_found] {}/Downloads/pack.kilnpack", f.home.display()));
    assert!(launcher_log(f).contains("https://example.org/private/pack.zip") && launcher_log(f).contains(USER), "{}", launcher_log(f));
    assert!(!launcher_log(f).contains(SECRET), "credentials are blanked in launcher.log too");
    // the support report itself (Save report, Copy summary, Send to Kiln support): still redacted, and still saved and sent
    let r = kiln_launcher_lib::commands::logs::support_report("0.2.0-dev.32.35", Some(kiln_launcher_lib::commands::logs::LogTarget::Game(g.into())))
        .unwrap();
    assert!(!r.unredacted && kiln_manage::report::shareable(&r).is_ok());
    // launcher.log in it: the MCP line redacted (folders, names, Steam ids, addresses, mail; URL, host and account fields)
    let llog = r.files.iter().find(|(n, _)| n == "launcher/launcher.log").map(|(_, b)| String::from_utf8_lossy(b).to_string())
        .expect("the report holds launcher.log");
    assert!(llog.contains("mcp: tool package_install {") && llog.contains("<home>"), "{llog}");
    for private in ["example.org/private", "lab.example.net", "frostacct"] {
        assert!(!llog.contains(private), "the support report's launcher.log holds {private:?}:\n{llog}");
    }
    assert_report_redacted("summary.txt", &r.summary, f);
    assert_report_redacted("short summary", &r.short, f);
    assert!(r.summary.contains("<home>"), "{}", r.summary);
    for fd in &r.findings {
        assert_report_redacted("findings", &fd.text, f);
    }
    for (name, bytes) in &r.files {
        assert_report_redacted(name, &String::from_utf8_lossy(bytes), f);
    }
    let kiln_log = r.files.iter().find(|(n, _)| n == "game/kiln/logs/kiln.log").map(|(_, b)| String::from_utf8_lossy(b).to_string()).unwrap();
    assert!(kiln_log.contains("<steamid>") && kiln_log.contains("<ip>") && kiln_log.contains("<home>"), "{kiln_log}");
    assert!(kiln_manage::report::zip_bytes(&r).is_ok() && !kiln_manage::report::public_json(&r).is_empty());
}

/// Answers carry links, addresses and paths as they are (updates_check's pageUrl of a public GitHub page, kiln#32.35
/// owner test); only the values of credential fields are left out, in answers and in error details alike.
#[test]
fn answers_carry_links_and_paths_and_leave_out_only_credentials() {
    use kiln_launcher_lib::mcp::tools::{Kind, ToolDef, obj};
    let f = fx();
    let _s = serial();
    mcp::stop(None, false);
    let report = |_: Arc<mcp::tools::Ctx>, _: Value| -> mcp::tools::Answer {
        Box::pin(async move { Ok(json!({"mods": [
            {"name": "kiln-storage-terminal", "pageUrl": "https://github.com/example-org/kiln-storage-terminal/releases/tag/v1.2.0"},
            {"name": "more-flame-altars", "pageUrl": "https://github.com/example-org/more-flame-altars/releases/tag/v0.4.1"},
        ], "dataFolder": "/home/kilntester/.local/share/kiln", "host": "lab-pc", "address": "203.0.113.7:15636",
           "steamId": STEAM_ID, "admin": {"token": "admin-token-value", "password": "hunter2"}})) })
    };
    let fails = |_: Arc<mcp::tools::Ctx>, _: Value| -> mcp::tools::Answer {
        Box::pin(async move { Err(kiln_manage::Error::invalid("/home/kilntester/x: passwd: not here").with_detail(json!({"url": "https://example.org/a", "apiKey": "k-1"}))) })
    };
    let tool = |name: &'static str, run: mcp::tools::Run| ToolDef {
        name, title: name, description: "A read tool for this test.", schema: obj(json!({}), &[]), kind: Kind::Read, open_world: false,
        gate: "updates_check", run, question: None,
    };
    let port = mcp::start_with(Arc::new(TestHost::default()), &f.data, vec![tool("test_report", report), tool("test_fails", fails)]).unwrap();
    let token = mcp::endpoint::read(&mcp::endpoint::path(&f.data)).unwrap().token;
    let (text, err) = call(port, &token, "test_report", json!({}));
    assert!(!err, "{text}");
    let v: Value = serde_json::from_str(&text).unwrap();
    assert_eq!(v["mods"][0]["pageUrl"], "https://github.com/example-org/kiln-storage-terminal/releases/tag/v1.2.0", "{text}");
    assert_eq!(v["mods"][1]["pageUrl"], "https://github.com/example-org/more-flame-altars/releases/tag/v0.4.1", "{text}");
    assert_eq!((v["dataFolder"].as_str(), v["host"].as_str(), v["address"].as_str(), v["steamId"].as_str()),
        (Some("/home/kilntester/.local/share/kiln"), Some("lab-pc"), Some("203.0.113.7:15636"), Some(STEAM_ID)), "{text}");
    assert_eq!((v["admin"]["token"].as_str(), v["admin"]["password"].as_str()), (Some("<secret>"), Some("<secret>")), "{text}");
    let (text, err) = call(port, &token, "test_fails", json!({}));
    assert!(err, "{text}");
    assert!(text.starts_with("[invalid_argument] /home/kilntester/x: passwd: not here\n"), "the message as it is: {text}");
    assert!(text.contains("https://example.org/a") && text.contains("<secret>") && !text.contains("k-1"), "{text}");
    mcp::stop(None, false);
}

/// A tool's answer as `huge_answers_are_valid_json_within_the_cap_as_sent` sends it: 3000 rows whose quotes and Windows
/// paths take about four times their bytes in the MCP message, each with a credential, and a credential at the top.
fn huge_answer() -> Value {
    json!({"id": "lab", "admin": {"token": "admin-token-value"}, "rows": (0..3000).map(|i| json!({
        "name": format!("feature.f{i}"), "reasonText": format!("symbol \"f{i}\" missing in C:\\Games\\Enshrouded\\enshrouded_server.exe"),
        "password": format!("pw-{i}-hunter2")})).collect::<Vec<_>>()})
}

/// An answer, or an error's detail, longer than the cap comes back as JSON that parses, the whole JSON-RPC message
/// within 200 KiB (the text escaped in it counts), credentials blanked in what is kept; a log read longer than the cap
/// keeps its newest whole lines and pages on from the file's own offsets.
#[test]
fn huge_answers_are_valid_json_within_the_cap_as_sent() {
    use kiln_launcher_lib::mcp::tools::{Kind, ToolDef, obj};
    let f = fx();
    let _s = serial();
    mcp::stop(None, false);
    let big = |_: Arc<mcp::tools::Ctx>, _: Value| -> mcp::tools::Answer { Box::pin(async move { Ok(huge_answer()) }) };
    let fails = |_: Arc<mcp::tools::Ctx>, _: Value| -> mcp::tools::Answer {
        Box::pin(async move { Err(kiln_manage::Error::invalid(format!("bad {}", "\"x\\".repeat(200_000))).with_detail(huge_answer())) })
    };
    let tool = |name: &'static str, run: mcp::tools::Run| ToolDef {
        name, title: name, description: "A read tool for this test.", schema: obj(json!({}), &[]), kind: Kind::Read, open_world: false,
        gate: "updates_check", run, question: None,
    };
    let port = mcp::start_with(Arc::new(TestHost::default()), &f.data, vec![tool("test_big", big), tool("test_big_fails", fails)]).unwrap();
    let token = mcp::endpoint::read(&mcp::endpoint::path(&f.data)).unwrap().token;
    let sent = |name: &str, args: Value| -> (String, bool) {
        let msg = rpc(port, &token, "tools/call", json!({"name": name, "arguments": args}));
        let n = serde_json::to_string(&msg).unwrap().len();
        assert!(n <= mcp::fit::MAX_BYTES, "{name}: the message is {n} bytes");
        (msg["result"]["content"][0]["text"].as_str().unwrap_or_else(|| panic!("{name}: {msg}")).to_string(), msg["result"]["isError"] == true)
    };
    for (name, error) in [("test_big", false), ("test_big_fails", true)] {
        let (text, err) = sent(name, json!({}));
        assert_eq!(err, error, "{name}");
        assert!(!text.contains("hunter2") && !text.contains("admin-token-value"), "{name}: a credential is in the answer");
        let json = if error {
            let (message, detail) = text.split_once('\n').unwrap();
            assert!(message.starts_with("[invalid_argument] bad \"x\\") && message.ends_with(" ..."), "{name}: {}", &message[..60]);
            detail
        } else {
            &text[..]
        };
        let v: Value = serde_json::from_str(json).unwrap_or_else(|e| panic!("{name}: {e}"));
        assert_eq!(v["truncated"], true, "{name}");
        assert!(v["truncation"]["cut"].as_array().unwrap().iter().any(|c| c["at"] == "/rows" && c["items"] == 3000), "{name}: {}", v["truncation"]);
        let rows = v["rows"].as_array().unwrap();
        assert!(!rows.is_empty() && rows.len() < 3000 && rows[0]["name"] == "feature.f0", "{name}: {} rows", rows.len());
        assert!(rows.iter().all(|r| r["password"] == "<secret>") && v["admin"]["token"] == "<secret>", "{name}");
    }
    mcp::stop(None, false);

    // a log longer than the answer may be (max_bytes goes to 256 KiB; a CRLF log of Windows paths and quotes)
    let line = |i: usize| format!("{i:06} [info] loaded \"C:\\Games\\Enshrouded\\kiln\\mods\\night-owl\\night_owl.dll\"");
    let log: String = (0..6000).map(|i| format!("{}\r\n", line(i))).collect();
    put(&f.lab.join("kiln/logs/big.log"), &log);
    let (_host, port, token) = on(f);
    let read = |args: Value| -> Value {
        let msg = rpc(port, &token, "tools/call", json!({"name": "logs_read", "arguments": args}));
        assert!(serde_json::to_string(&msg).unwrap().len() <= mcp::fit::MAX_BYTES, "{args}");
        assert!(msg["result"]["isError"] != true, "{msg}");
        serde_json::from_str(msg["result"]["content"][0]["text"].as_str().unwrap()).unwrap()
    };
    let first_line = |v: &Value| v["text"].as_str().unwrap()[..6].parse::<usize>().unwrap();
    let last_line = |v: &Value| v["text"].as_str().unwrap().lines().last().unwrap()[..6].parse::<usize>().unwrap();
    // the tail: the newest whole lines, from the file's own offset, without a truncation note (the log itself was shortened)
    let tail = read(json!({"server_id": "lab", "file": "kiln/logs/big.log", "max_bytes": 262_144}));
    assert!(tail.get("truncation").is_none() && tail["truncated"] == true, "{}", tail["truncation"]);
    assert_eq!(last_line(&tail), 5999);
    let n = first_line(&tail);
    assert!(n > 2000 && tail["text"].as_str().unwrap().starts_with(&line(n)));
    assert_eq!(tail["offset"].as_u64(), Some((n * (line(0).len() + 2)) as u64), "the file's offset of the first line");
    // a read from an offset: the first whole lines; the next read goes on at the next line
    let head = read(json!({"server_id": "lab", "file": "kiln/logs/big.log", "offset": 0, "max_bytes": 262_144}));
    assert_eq!((first_line(&head), head["truncated"].as_bool()), (0, Some(true)));
    let more = read(json!({"server_id": "lab", "file": "kiln/logs/big.log", "offset": head["next"], "max_bytes": 1000}));
    assert_eq!(first_line(&more), last_line(&head) + 1, "{}", head["next"]);
    // lines a filter kept: the newest that fit
    let only = read(json!({"server_id": "lab", "file": "kiln/logs/big.log", "max_bytes": 262_144, "contains": "night-owl"}));
    assert!(only["truncated"] == true && last_line(&only) == 5999, "{}", only["truncated"]);
    mcp::stop(None, false);
    let _ = std::fs::remove_file(f.lab.join("kiln/logs/big.log"));
}

#[test]
fn a_destructive_tool_needs_confirm_and_the_players_yes() {
    use kiln_launcher_lib::mcp::tools::{Kind, ToolDef, obj};
    static RAN: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    let f = fx();
    let _s = serial();
    mcp::stop(None, false);
    let fake = ToolDef {
        name: "test_remove", title: "Remove a test thing", description: "A destructive tool for this test.",
        schema: obj(json!({"what": {"type": "string"}, "confirm": mcp::tools::confirm_prop()}), &["what"]), kind: Kind::Destructive,
        open_world: false, gate: "server_remove",
        run: |_, a| Box::pin(async move {
            RAN.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
            Ok(json!({"removed": a["what"]}))
        }),
        question: Some(|a| Box::pin(async move {
            Ok(mcp::confirm::Question::new("server_remove", &[("server", a["what"].as_str().unwrap_or("?"))])
                .line("folder", &[("path", &format!("{}/x", std::env::var("HOME").unwrap()))]))
        })),
    };
    let host = Arc::new(TestHost::default());
    let port = mcp::start_with(host.clone(), &f.data, vec![fake]).unwrap();
    let token = mcp::endpoint::read(&mcp::endpoint::path(&f.data)).unwrap().token;
    let list = rpc(port, &token, "tools/list", json!({}));
    assert_eq!(list["result"]["tools"][0]["annotations"]["destructiveHint"], true, "{list}");
    // no confirm: refused, nothing asked, nothing run
    let (t, err) = call(port, &token, "test_remove", json!({"what": "lab"}));
    assert!(err && t.contains("consent_required") && t.contains("\"confirm\": true"), "{t}");
    assert!(host.seen(mcp::confirm::EVENT).is_empty());
    // confirm: the launcher asks; the player says no, then yes
    let no = answer(&host, Some(false));
    let (t, err) = call(port, &token, "test_remove", json!({"what": "lab", "confirm": true}));
    let asked = no.join().unwrap();
    assert!(err && t.contains("said no"), "{t}");
    assert_eq!(asked["title"], "Remove the server lab from the launcher?");
    assert_eq!(asked["tool"], "test_remove");
    // the page's own words: the key and values, the lines, when it stops waiting
    assert_eq!(asked["key"], "server_remove");
    assert_eq!(asked["args"]["server"], "lab");
    assert_eq!(asked["lines"][0]["key"], "folder");
    assert_eq!(asked["details"][0], format!("Folder: {}/x", std::env::var("HOME").unwrap()));
    let left = asked["expiresAt"].as_u64().unwrap() as i64 - std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_millis() as i64;
    assert!(left > 100_000 && left <= 120_000, "{left}");
    assert_eq!(RAN.load(std::sync::atomic::Ordering::SeqCst), 0);
    assert!(host.seen(mcp::confirm::EVENT).iter().any(|e| e["state"] == "gone"));
    let yes = answer(&host, Some(true));
    let (t, err) = call(port, &token, "test_remove", json!({"what": "lab", "confirm": true}));
    yes.join().unwrap();
    assert!(!err && t.contains("\"removed\": \"lab\""), "{t}");
    assert_eq!(RAN.load(std::sync::atomic::Ordering::SeqCst), 1);
    assert!(mcp::confirm::answer("ask-gone", true).is_err(), "an answer to no open question");
    // launcher.log: every state-changing call with its outcome, every answer
    let log = std::fs::read_to_string(f.data.logs().join("launcher.log")).unwrap();
    assert!(log.contains("tool test_remove {\"confirm\":true,\"what\":\"lab\"}: done"), "{log}");
    assert!(log.contains("tool test_remove {\"what\":\"lab\"}: refused or failed: [consent_required]"), "{log}");
    assert!(log.contains("test_remove: the player was asked \"Remove the server lab from the launcher?\": no"), "{log}");
    assert!(log.contains("test_remove: the player was asked \"Remove the server lab from the launcher?\": yes"), "{log}");
    mcp::stop(None, false);
    // nobody answers: no
    let h = TestHost::default();
    let q = mcp::confirm::Question::new("server_remove", &[("server", "lab")]);
    let a = tauri::async_runtime::block_on(mcp::confirm::ask(&h, "test_remove", &q, Duration::from_millis(200)));
    assert_eq!(a, mcp::confirm::Answer::TimedOut);
    assert!(mcp::confirm::pending().is_empty());
}

/// `kiln-launcher --mcp` as an MCP client starts it: stdin and stdout pipes, one JSON-RPC message per line. On Windows a
/// copy of the binary marked as a GUI program (the release exe's subsystem), to prove such an exe keeps the pipes.
#[test]
fn the_stdio_bridge_relays_and_says_when_the_launcher_is_off() {
    let f = fx();
    let _s = serial();
    let (_host, _port, _token) = on(f);
    let exe = bridge_exe(f);
    let mut child = std::process::Command::new(&exe)
        .arg("--mcp")
        .stdin(std::process::Stdio::piped())
        .stdout(std::process::Stdio::piped())
        .stderr(std::process::Stdio::null())
        .spawn()
        .unwrap();
    let mut stdin = child.stdin.take().unwrap();
    let (tx, rx) = std::sync::mpsc::channel::<String>();
    let stdout = child.stdout.take().unwrap();
    std::thread::spawn(move || {
        for l in BufReader::new(stdout).lines().map_while(Result::ok) {
            let _ = tx.send(l);
        }
    });
    let ask = |stdin: &mut std::process::ChildStdin, msg: Value| -> Value {
        writeln!(stdin, "{msg}").unwrap();
        stdin.flush().unwrap();
        let line = rx.recv_timeout(Duration::from_secs(60)).expect("an answer line on stdout");
        serde_json::from_str(&line).unwrap_or_else(|e| panic!("{e}: {line}"))
    };
    let init = ask(&mut stdin, json!({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "t", "version": "1"}}}));
    assert_eq!(init["id"], 1);
    assert_eq!(init["result"]["serverInfo"]["name"], "kiln-launcher", "{init}");
    writeln!(stdin, "{}", json!({"jsonrpc": "2.0", "method": "notifications/initialized"})).unwrap();
    let list = ask(&mut stdin, json!({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}));
    assert_eq!(list["id"], 2);
    assert_eq!(list["result"]["tools"].as_array().map(Vec::len), Some(READ.len() + CHANGE.len() + DESTRUCTIVE.len()), "{list}");
    let st = ask(&mut stdin, json!({"jsonrpc": "2.0", "id": "three", "method": "tools/call", "params": {"name": "status", "arguments": {}}}));
    assert_eq!(st["id"], "three");
    assert!(st["result"]["content"][0]["text"].as_str().unwrap().contains(&f.game_id), "{st}");
    // a Rotate needs nothing from the client: the bridge reads the file again
    mcp::rotate(&f.data).unwrap();
    let again = ask(&mut stdin, json!({"jsonrpc": "2.0", "id": 4, "method": "tools/list"}));
    assert!(again["result"]["tools"].is_array(), "{again}");
    // the switch off: every request gets an error that says what to do
    mcp::apply(Arc::new(TestHost::default()), &f.data, false);
    let off = ask(&mut stdin, json!({"jsonrpc": "2.0", "id": 5, "method": "tools/list"}));
    assert_eq!(off["id"], 5);
    assert!(off["error"]["message"].as_str().unwrap().contains("Let AI assistants manage Kiln"), "{off}");
    // stdin ends: the bridge ends
    drop(stdin);
    let deadline = Instant::now() + Duration::from_secs(20);
    loop {
        if let Some(s) = child.try_wait().unwrap() {
            assert!(s.success(), "{s}");
            break;
        }
        assert!(Instant::now() < deadline, "the bridge did not end with its stdin");
        std::thread::sleep(Duration::from_millis(50));
    }
}

/// The endpoint file stays when the launcher quits (the owner's call: the next start keeps port and token). Whatever
/// listens on that port meanwhile (another user's program on a shared PC) never gets the token: the bridge sends it only
/// while the launcher that wrote the file runs. A file another user could have written, or a token that is no plain word,
/// is never read.
#[test]
fn the_bridge_sends_the_token_only_to_a_running_launcher() {
    let f = fx();
    let _s = serial();
    let squat = std::net::TcpListener::bind(("127.0.0.1", 0)).unwrap();
    let port = squat.local_addr().unwrap().port();
    squat.set_nonblocking(true).unwrap();
    let file = mcp::endpoint::path(&DataDirs::at(f.root.join("bridge-squat")));
    let token = format!("kiln-mcp-{}", "ab".repeat(32));
    // a launcher that has ended: a process of its own, waited for
    let ended = {
        let mut c = std::process::Command::new(std::env::current_exe().unwrap()).args(["--exact", "fake_game_process"])
            .stdout(std::process::Stdio::null()).stderr(std::process::Stdio::null()).spawn().unwrap();
        let pid = c.id();
        c.wait().unwrap();
        pid
    };
    let mut ep = mcp::endpoint::Endpoint::new(port, token.clone(), "0.2.0-dev.32.35");
    ep.pid = ended;
    mcp::endpoint::write(&file, &ep).unwrap();
    let line = json!({"jsonrpc": "2.0", "id": 7, "method": "tools/list"}).to_string();
    let out = mcp::bridge::relay(&file, &line, &Mutex::new(None));
    assert!(out.len() == 1 && out[0].contains("is not running"), "{out:?}");
    std::thread::sleep(Duration::from_millis(200));
    assert!(squat.accept().is_err_and(|e| e.kind() == std::io::ErrorKind::WouldBlock), "the bridge reached the port of a launcher that ended");
    // the same file from a launcher that runs: the bridge connects and sends the token (the check above bites)
    ep.pid = std::process::id();
    mcp::endpoint::write(&file, &ep).unwrap();
    let relay = { let (file, line) = (file.clone(), line.clone()); std::thread::spawn(move || mcp::bridge::relay(&file, &line, &Mutex::new(None))) };
    let until = Instant::now() + Duration::from_secs(20);
    let (mut conn, _) = loop {
        match squat.accept() {
            Ok(c) => break c,
            Err(_) => {
                assert!(Instant::now() < until, "the bridge never came");
                std::thread::sleep(Duration::from_millis(20));
            }
        }
    };
    conn.set_nonblocking(false).unwrap();
    conn.set_read_timeout(Some(Duration::from_secs(10))).unwrap();
    let mut head = Vec::new();
    let mut b = [0u8; 1];
    while !head.ends_with(b"\r\n\r\n") && conn.read(&mut b).unwrap_or(0) == 1 {
        head.push(b[0]);
    }
    assert!(String::from_utf8_lossy(&head).contains(&format!("Authorization: Bearer {token}")), "{}", String::from_utf8_lossy(&head));
    // the body read too: a socket closed with bytes unread is reset on Windows, and the bridge may see the reset before
    // the reply (it then says the launcher is not running)
    let length = String::from_utf8_lossy(&head).lines()
        .find_map(|l| l.split_once(':').filter(|(k, _)| k.trim().eq_ignore_ascii_case("content-length")).and_then(|(_, v)| v.trim().parse::<usize>().ok()))
        .unwrap_or(0);
    conn.read_exact(&mut vec![0u8; length]).unwrap();
    let reply = json!({"jsonrpc": "2.0", "id": 7, "result": {"tools": []}}).to_string();
    write!(conn, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\n\r\n{reply}", reply.len()).unwrap();
    drop(conn);
    let out = relay.join().unwrap();
    assert!(out.len() == 1 && out[0].contains("\"tools\""), "{out:?}");
    // never read: a token that is no plain word (it would go into an HTTP header), a file others may read or write
    let mut bad = ep.clone();
    bad.token = format!("{token}\r\nX-Injected: 1");
    mcp::endpoint::write(&file, &bad).unwrap();
    assert!(mcp::endpoint::read(&file).is_none());
    mcp::endpoint::write(&file, &ep).unwrap();
    assert!(mcp::endpoint::read(&file).is_some());
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&file, std::fs::Permissions::from_mode(0o644)).unwrap();
        assert!(mcp::endpoint::read(&file).is_none(), "a file others may read is trusted");
        assert!(mcp::bridge::relay(&file, &line, &Mutex::new(None))[0].contains("is not running"));
    }
    let _ = std::fs::remove_file(&file);
}

/// A destructive test tool that waits for the player (its question names `what`).
fn waiting_tool() -> mcp::tools::ToolDef {
    use kiln_launcher_lib::mcp::tools::{Kind, ToolDef, obj};
    ToolDef {
        name: "test_wait", title: "A test question", description: "A destructive tool for this test.",
        schema: obj(json!({"what": {"type": "string"}, "confirm": mcp::tools::confirm_prop()}), &["what"]), kind: Kind::Destructive,
        open_world: false, gate: "server_remove",
        run: |_, a| Box::pin(async move { Ok(json!({"ran": a["what"]})) }),
        question: Some(|a| Box::pin(async move { Ok(mcp::confirm::Question::new("server_remove", &[("server", a["what"].as_str().unwrap_or("?"))])) })),
    }
}

/// At most a few questions wait at once (one more is refused unasked: no pile of questions until a Yes slips through),
/// and a question goes with the call that asked it (the server stopped while it waited: it leaves the open list and the
/// page, never a question whose Yes does nothing).
#[test]
fn questions_are_few_at_once_and_go_with_their_call() {
    let f = fx();
    let _s = serial();
    mcp::stop(None, false);
    let host = Arc::new(TestHost::default());
    let port = mcp::start_with(host.clone(), &f.data, vec![waiting_tool()]).unwrap();
    let token = mcp::endpoint::read(&mcp::endpoint::path(&f.data)).unwrap().token;
    // A question is on the open list before the page is told of it, leaves the list before the page hears it is gone, and
    // gets its log line last (an answer always finds its question, and none lands on one that was taken back): wait for
    // the thing that is read next, never for the list alone, or a busy machine reads it too early.
    let wait_until = |what: &str, done: &dyn Fn() -> bool| {
        let until = Instant::now() + Duration::from_secs(20);
        while !done() {
            assert!(Instant::now() < until, "{what}: {} open, {} asked", mcp::confirm::pending().len(), asks(&host));
            std::thread::sleep(Duration::from_millis(20));
        }
    };
    let callers: Vec<_> = (0..mcp::confirm::MAX_OPEN).map(|i| {
        let token = token.clone();
        std::thread::spawn(move || call(port, &token, "test_wait", json!({"what": format!("q{i}"), "confirm": true})))
    }).collect();
    wait_until("not every question is open and shown", &|| {
        mcp::confirm::pending().len() == mcp::confirm::MAX_OPEN && asks(&host) == mcp::confirm::MAX_OPEN
    });
    let (t, err) = call(port, &token, "test_wait", json!({"what": "one more", "confirm": true}));
    assert!(err && t.contains("[busy]"), "{t}");
    assert_eq!((asks(&host), mcp::confirm::pending().len()), (mcp::confirm::MAX_OPEN, mcp::confirm::MAX_OPEN), "one more question was shown");
    for p in mcp::confirm::pending() {
        mcp::confirm::answer(&p.id, false).unwrap();
    }
    for c in callers {
        let (t, err) = c.join().unwrap();
        assert!(err && t.contains("said no"), "{t}");
    }
    // a call that ends before the answer (the switch goes off while it waits): its question goes too
    let caller = { let token = token.clone(); std::thread::spawn(move || {
        let _ = std::panic::catch_unwind(|| call(port, &token, "test_wait", json!({"what": "left", "confirm": true})));
    }) };
    wait_until("the question of the call that ends is not open", &|| mcp::confirm::pending().len() == 1);
    let id = mcp::confirm::pending()[0].id.clone();
    mcp::stop(None, false);
    wait_until("the question did not leave the open list", &|| mcp::confirm::pending().is_empty());
    wait_until("the page was not told", &|| host.seen(mcp::confirm::EVENT).iter().any(|e| e["state"] == "gone" && e["id"] == id.as_str()));
    let _ = caller.join();
    let line = "test_wait: the player was asked \"Remove the server left from the launcher?\": the call ended before the player answered (refused)";
    wait_until("the log does not say how the call ended", &|| launcher_log(f).contains(line));
}

/// The launcher binary `--mcp` runs as: on Windows a copy whose PE header says GUI subsystem (2), as the release build's
/// `windows_subsystem = "windows"` makes it.
fn bridge_exe(f: &Fx) -> PathBuf {
    let exe = PathBuf::from(env!("CARGO_BIN_EXE_kiln-launcher"));
    if !cfg!(windows) {
        return exe;
    }
    let mut b = std::fs::read(&exe).unwrap();
    let pe = u32::from_le_bytes(b[0x3c..0x40].try_into().unwrap()) as usize;
    assert_eq!(&b[pe..pe + 4], b"PE\0\0");
    let subsystem = pe + 24 + 68;
    assert_eq!(u16::from_le_bytes([b[subsystem], b[subsystem + 1]]), 3, "the test binary is a console program");
    b[subsystem..subsystem + 2].copy_from_slice(&2u16.to_le_bytes());
    let gui = f.root.join("kiln-launcher-gui.exe");
    std::fs::write(&gui, b).unwrap();
    gui
}

// ---------------------------------------------------------------- M2: the change and destructive tools

/// The tools, as tools/list gives them.
const READ: &[&str] = &["status", "profiles_list", "profile_get", "mods_list", "logs_list", "logs_read", "crash_reports", "diagnose",
    "doctor_scan", "servers_list", "server_status", "server_mods", "server_backups", "saves_list", "saves_backups", "package_inspect", "updates_check", "task_get"];
const CHANGE: &[&str] = &["library_add", "profile_set_mods", "profile_activate", "package_install", "server_create",
    "server_start", "server_stop", "server_restart", "server_update", "server_deploy", "server_mods_add", "server_mods_sync", "server_backup_create"];
/// Change tools that ask as a destructive one when they would remove something (destructiveHint, `confirm`).
const MAY_REMOVE: &[&str] = &["server_mods_sync"];
const DESTRUCTIVE: &[&str] = &["server_remove", "server_backup_restore", "saves_restore", "saves_delete", "profile_delete", "library_remove",
    "pack_uninstall", "server_mods_remove", "doctor_repair", "doctor_undo"];

fn library_has(f: &Fx, id: &str) -> bool {
    kiln_manage::library::list(&f.data, None).unwrap().iter().any(|e| e.id == id)
}

fn server_mods(id: &str) -> Vec<kiln_manage::server::ServerMod> {
    kiln_manage::server::control::mods(&kiln_manage::server::instance::get(id).unwrap()).unwrap()
}

fn profile_id(f: &Fx, name: &str) -> String {
    kiln_manage::profile::list(&f.data).unwrap().into_iter().find(|p| p.name == name).unwrap_or_else(|| panic!("no profile {name}")).id
}

/// A profile named `name` with lantern-glow in it (packs are built from it), made once.
fn packed_profile(f: &Fx, name: &str) -> String {
    if let Some(p) = kiln_manage::profile::list(&f.data).unwrap().into_iter().find(|p| p.name == name) {
        return p.id;
    }
    let mut p = kiln_manage::profile::create(&f.data, name, None).unwrap();
    let e = kiln_manage::library::list(&f.data, None).unwrap().into_iter().find(|e| e.id == "lantern-glow").unwrap();
    p.mods.kiln.push(kiln_manage::profile::ProfileMod { id: e.id, version: e.versions[0].version.clone(), hash: e.versions[0].hash.clone(), enabled: true });
    kiln_manage::profile::save(&f.data, &p).unwrap().id
}

/// Each change tool runs the function its button runs (the effect shows in the fixture, or the refusal comes from inside
/// that function), long ones as a launcher task (`kiln://task`), and each call is a line in launcher.log.
#[test]
fn every_change_tool_runs_the_buttons_code_and_is_logged() {
    let f = fx();
    let _s = serial();
    let (host, port, token) = on(f);
    let ok = |name: &str, args: Value| -> String {
        let (text, err) = call(port, &token, name, args.clone());
        assert!(!err, "{name} {args}: {text}");
        assert_plain(name, &text, &token);
        text
    };
    let done = |name: &str, args: Value| -> Value {
        let t = finished(port, &token, &ok(name, args.clone()));
        assert_eq!(t["state"], "done", "{name} {args}: {t}");
        t
    };
    let failed = |name: &str, args: Value, why: &str| {
        let t = finished(port, &token, &ok(name, args.clone()));
        assert_eq!(t["state"], "failed", "{name} {args}: {t}");
        assert!(t["error"]["message"].as_str().unwrap_or_default().contains(why), "{name}: {t}");
    };
    let tasks_before = host.seen("kiln://task").len();

    // library_add: a folder from this PC is not a build Kiln knows: the player says yes in the launcher, then the
    // simple flow's task imports it
    let extra = f.root.join("src/extra").display().to_string();
    let yes = answer(&host, Some(true));
    let t = ok("library_add", json!({"game_id": f.client_id, "paths": [extra]}));
    let asked = yes.join().unwrap();
    assert_eq!(asked["key"], "library_add", "{asked}");
    assert!(asked["lines"].as_array().unwrap().iter().any(|l| l["key"] == "notBuiltHere"), "{asked}");
    assert!(asked["lines"].as_array().unwrap().iter().any(|l| l["key"] == "from" && l["args"]["path"] == extra.as_str()), "{asked}");
    assert_eq!(finished(port, &token, &t)["state"], "done");
    assert!(library_has(f, "extra-lights"));
    // a .kilnpack is Crucible's, never a Library import
    let (t, err) = call(port, &token, "library_add", json!({"game_id": f.client_id, "paths": [f.root.join("x.kilnpack").display().to_string()]}));
    assert!(err && t.contains("package_install"), "{t}");

    // profile_set_mods: what the profile page's save does (profile_save)
    let main = profile_id(f, "Main");
    let p = ok("profile_set_mods", json!({"profile_id": main, "mods": [{"id": "lantern-glow", "enabled": false}, {"id": "local-tweaks"}]}));
    let saved = kiln_manage::profile::get(&f.data, &main).unwrap();
    assert!(saved.mods.kiln.iter().any(|m| m.id == "lantern-glow" && !m.enabled), "{p}");
    assert!(saved.mods.kiln.iter().any(|m| m.id == "local-tweaks" && m.enabled), "{p}");
    ok("profile_set_mods", json!({"profile_id": main, "mods": [{"id": "lantern-glow", "enabled": true}, {"id": "local-tweaks", "remove": true}]}));
    let saved = kiln_manage::profile::get(&f.data, &main).unwrap();
    assert!(saved.mods.kiln.iter().any(|m| m.id == "lantern-glow" && m.enabled));
    assert!(!saved.mods.kiln.iter().any(|m| m.id == "local-tweaks"));
    let (t, err) = call(port, &token, "profile_set_mods", json!({"profile_id": main, "mods": [{"id": "no-such-mod"}]}));
    assert!(err && t.contains("no-such-mod"), "{t}");

    // profile_activate: the game's profile.json is written
    let a = ok("profile_activate", json!({"profile_id": main, "game_id": f.client_id}));
    assert!(a.contains("\"generation\""), "{a}");
    assert_eq!(kiln_manage::profile::read_game_profile(&f.client).unwrap().unwrap().id, main);

    // the server tools: through the server page's commands, each a task; none of these starts a program or downloads
    failed("server_create", json!({"name": "Made by a test", "dir": f.root.join("made").display().to_string(), "port": 80}), "below 1024");
    failed("server_start", json!({"server_id": "bare"}), "has no enshrouded_server.exe");
    done("server_stop", json!({"server_id": "lab"}));
    failed("server_restart", json!({"server_id": "bare"}), "has no enshrouded_server.exe");
    failed("server_update", json!({"server_id": "steamy"}), "Steam updates this server itself");
    for (tool, args) in [("server_start", json!({"server_id": "rented"})), ("server_update", json!({"server_id": "rented"})),
        ("server_deploy", json!({"server_id": "rented"})), ("server_deploy", json!({"server_id": "remote"})),
        ("server_mods_add", json!({"server_id": "rented", "mods": [{"id": "local-tweaks"}]}))] {
        let (text, err) = call(port, &token, tool, args);
        assert!(err && text.contains("remote or rented"), "{tool}: {text}");
    }
    done("server_mods_add", json!({"server_id": "lab", "mods": [{"id": "local-tweaks"}]}));
    assert!(server_mods("lab").iter().any(|m| m.id == "local-tweaks"));
    // sync to lantern-glow only: it takes local-tweaks off (into the launcher's backups), so it asks as a removal does:
    // confirm from the agent, then the player's Yes (the owner's call, 12-10)
    let sync = json!({"server_id": "lab", "mods": [{"id": "lantern-glow"}]});
    let n = asks(&host);
    let (t, err) = call(port, &token, "server_mods_sync", sync.clone());
    assert!(err && t.contains("consent_required") && t.contains("local-tweaks") && t.contains("\"confirm\": true"), "{t}");
    assert_eq!(asks(&host), n, "server_mods_sync asked without confirm");
    let mut with = sync.clone();
    with["confirm"] = true.into();
    let no = answer(&host, Some(false));
    let (t, err) = call(port, &token, "server_mods_sync", with.clone());
    let asked = no.join().unwrap();
    assert!(err && t.contains("said no"), "{t}");
    assert_eq!(asked["key"], "server_mods_consent", "{asked}");
    assert!(asked["lines"].as_array().unwrap().iter().any(|l| l["key"] == "serverMods" && l["args"]["names"].as_str().unwrap_or("").contains("local-tweaks")),
        "the question names what comes off: {asked}");
    assert!(server_mods("lab").iter().any(|m| m.id == "local-tweaks"), "server_mods_sync removed after No");
    let yes = answer(&host, Some(true));
    let t = ok("server_mods_sync", with);
    yes.join().unwrap();
    assert_eq!(finished(port, &token, &t)["state"], "done", "{t}");
    let mods = server_mods("lab");
    assert!(mods.iter().any(|m| m.id == "lantern-glow") && !mods.iter().any(|m| m.id == "local-tweaks"), "{mods:?}");
    // a sync that only adds is a change: nothing asked
    let n = asks(&host);
    done("server_mods_sync", json!({"server_id": "lab", "mods": [{"id": "lantern-glow"}, {"id": "local-tweaks"}]}));
    assert_eq!(asks(&host), n, "an add-only server_mods_sync asked");
    assert!(server_mods("lab").iter().any(|m| m.id == "local-tweaks"));
    // server_create: the wizard's free port (the fixture's servers use 15636 and 15637) and id; an agent's folder is a new
    // or empty one (the lab server's folder is refused: nothing of it changes); "lab" is taken, so the create stops there
    let (t, err) = call(port, &token, "server_create", json!({"name": "Lab", "dir": f.lab.display().to_string()}));
    assert!(err && t.contains("new or empty"), "{t}");
    let made = ok("server_create", json!({"name": "Lab", "dir": f.root.join("made-2").display().to_string()}));
    let mv: Value = serde_json::from_str(&made).unwrap();
    assert_eq!((mv["port"].as_u64(), mv["serverId"].as_str()), (Some(15639), Some("lab")), "{made}");
    failed("server_create", json!({"name": "Lab", "dir": f.root.join("made-2").display().to_string()}), "exists");
    let before = kiln_manage::server::backup::list(&kiln_manage::server::instance::get("lab").unwrap()).unwrap().len();
    done("server_backup_create", json!({"server_id": "lab"}));
    assert_eq!(kiln_manage::server::backup::list(&kiln_manage::server::instance::get("lab").unwrap()).unwrap().len(), before + 1);
    // An empty version also starts a task. No bundle is available in this fixture.
    failed("server_deploy", json!({"server_id": "lab", "version": ""}), "No runtime bundle with a server side");

    // the window hears what its buttons would make it hear: the tasks
    assert!(host.seen("kiln://task").len() >= tasks_before + 10, "{:?}", host.seen("kiln://task").len());
    // launcher.log: one line per call, a task's id with it
    let log = launcher_log(f);
    for tool in ["library_add", "profile_set_mods", "profile_activate", "server_create", "server_start", "server_stop", "server_restart",
        "server_update", "server_deploy", "server_mods_add", "server_mods_sync", "server_backup_create"] {
        assert!(log.lines().any(|l| l.contains(&format!("mcp: tool {tool} {{")) && (l.contains(": started task ") || l.ends_with(": done"))),
            "no line for {tool}:\n{log}");
    }
    assert!(log.contains("library_add: the player was asked"), "{log}");
    mcp::stop(None, false);
}

#[test]
fn server_deploy_refuses_a_running_server_inside_the_task() {
    let f = fx();
    let _s = serial();
    let (host, port, token) = on(f);
    let _server = FakeGame::start(&f.lab, "enshrouded_server.exe");
    let (answer, err) = call(port, &token, "server_deploy", json!({"server_id": "lab"}));
    assert!(!err, "{answer}");
    let t = finished(port, &token, &answer);
    assert_eq!(t["kind"], "server_deploy");
    assert_eq!(t["state"], "failed", "{t}");
    assert_eq!(t["error"]["code"], "conflict", "{t}");
    assert_eq!(t["error"]["message"], "Stop the server before installing Kiln.");
    assert!(host.seen("kiln://task").iter().any(|e| e["id"] == t["id"] && e["state"] == "running"));
    assert_eq!(asks(&host), 0);
    mcp::stop(None, false);
}

/// Small local runtime zips with an inert proxy and a marker for the installed version.
#[test]
fn server_deploy_uses_the_newest_server_bundle_unless_pinned() {
    use kiln_manage::bundle::{self, CreateOptions};
    let f = fx();
    let _s = serial();
    let (host, port, token) = on(f);
    let server = kiln_manage::server::instance::get("steamy").unwrap();
    let dir = server.local_dir().unwrap();
    let stage = f.root.join("deploy-stage");
    let bundle = |kiln: &str, sides: &[&str]| {
        put(&stage.join("kiln-runtime.json"), &json!({
            "format": 1, "kiln": kiln, "abi": 2, "components": {"core": {"sides": sides}}
        }).to_string());
        put(&stage.join("core/kiln/kiln-core.dll"), kiln);
        let proxy = kiln_manage::pe::build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"], b"KilnProxy/2 0.2.0\0");
        std::fs::write(stage.join("core/dinput8.dll"), proxy).unwrap();
        let opts = CreateOptions { source_date_epoch: 1_793_880_000, git: "aaaaaaa".into() };
        let zip = bundle::create(&stage, &f.root, &opts).unwrap();
        bundle::import(&f.data, &zip).unwrap()
    };
    let old = bundle("0.2.0-dev.30.2", &["server"]);
    let latest = bundle("0.2.0-dev.30.10", &["server", "client"]);
    let client = bundle("0.2.0-dev.30.11", &["client"]);
    let (answer, err) = call(port, &token, "server_deploy", json!({"server_id": "steamy", "version": 42}));
    assert!(err && answer.contains("version"), "{answer}");
    let deploy = |args: Value| {
        let (answer, err) = call(port, &token, "server_deploy", args);
        assert!(!err, "{answer}");
        finished(port, &token, &answer)
    };
    for (args, expected) in [
        (json!({"server_id": "steamy"}), &latest),
        (json!({"server_id": "steamy", "version": old.version}), &old),
        (json!({"server_id": "steamy", "version": ""}), &latest),
    ] {
        let t = deploy(args);
        assert_eq!(t["state"], "done", "{t}");
        assert_eq!(t["result"]["side"], "server", "{t}");
        assert_eq!(t["result"]["runtime"]["version"], expected.version);
        assert_eq!(kiln_manage::install::read_receipt(dir).unwrap().unwrap().runtime.version, expected.version);
        assert_eq!(std::fs::read_to_string(dir.join("kiln/kiln-core.dll")).unwrap(), expected.kiln);
    }
    for v in ["missing", &client.version] {
        let t = deploy(json!({"server_id": "steamy", "version": v}));
        assert_eq!(t["state"], "failed", "{t}");
        assert_eq!(t["error"]["code"], "not_found", "{t}");
        let message = t["error"]["message"].as_str().unwrap();
        assert!(message.contains(v) && message.contains("Runtime page"), "{t}");
    }
    // A stale server record can now point to a client folder. A dual-side bundle would install there too.
    let stale = kiln_manage::server::instance::get("bare").unwrap();
    let target = stale.local_dir().unwrap();
    put(&target.join("enshrouded.exe"), "MZ client");
    let t = deploy(json!({"server_id": "bare"}));
    std::fs::remove_file(target.join("enshrouded.exe")).unwrap();
    assert_eq!(t["state"], "failed", "{t}");
    assert_eq!(t["error"]["code"], "invalid_argument", "{t}");
    assert!(t["error"]["message"].as_str().unwrap().contains("enshrouded_server.exe"), "{t}");
    assert!(kiln_manage::install::read_receipt(target).unwrap().is_none());
    assert!(!target.join("dinput8.dll").exists());
    assert!(!target.join("kiln/kiln-core.dll").exists());
    assert_eq!(asks(&host), 0);
    for b in [old, latest, client] {
        std::fs::remove_file(b.file).unwrap();
    }
    mcp::stop(None, false);
}

/// Every destructive tool: refused without `confirm: true` (nothing asked), refused when the player says No or does not
/// answer in time (nothing changed), and done through its button's function on Yes.
#[test]
fn every_destructive_tool_needs_confirm_and_the_players_yes_and_runs_on_yes() {
    use kiln_manage::server::instance;
    let f = fx();
    let _s = serial();
    let (host, port, token) = on(f);
    let d = &f.data;
    let client = kiln_manage::game::known(d).unwrap().into_iter().find(|g| g.id == f.client_id).unwrap();
    let lab = instance::get("lab").unwrap();
    fn read(p: &Path) -> String {
        std::fs::read_to_string(p).unwrap_or_default()
    }

    // what each one acts on
    let world = f.lab.join("savegame/3ad85aea");
    std::fs::write(&world, "world-1").unwrap();
    let srv_backup = kiln_manage::server::backup::create(&lab, &mut kiln_manage::task::NoProgress).unwrap().name;
    std::fs::write(&world, "world-2").unwrap();
    std::fs::write(&f.save, "save-1").unwrap();
    let restore_id = kiln_manage::saves::backup(d, &client, kiln_manage::saves::BackupReason::Manual, Some("before the test")).unwrap().id;
    std::fs::write(&f.save, "save-2").unwrap();
    let delete_id = kiln_manage::saves::backup(d, &client, kiln_manage::saves::BackupReason::Manual, Some("to delete")).unwrap().id;
    let spare = kiln_manage::profile::create(d, "Spare", None).unwrap().id;
    let packed = packed_profile(f, "Packed");
    let built = kiln_manage::modpack::pack::build(d, &serde_json::from_value(json!({"profile": packed, "id": "to-uninstall", "name": "To uninstall", "version": "1.0.0"})).unwrap(),
        &f.root.join("packs"), &mut kiln_manage::task::NoProgress).unwrap();
    let request: kiln_manage::modpack::pack::InstallRequest = serde_json::from_value(json!({"source": {"path": built.file}, "consent": true})).unwrap();
    let pack_pid = kiln_manage::modpack::pack::install(d, None, &request, &mut kiln_manage::task::NoProgress).unwrap().profile.id;
    let tweaks = kiln_manage::library::list(d, None).unwrap().into_iter().find(|e| e.id == "local-tweaks").unwrap();
    let r = kiln_manage::library::LibraryRef { kind: tweaks.kind, id: tweaks.id.clone(), version: tweaks.versions[0].version.clone(), hash: tweaks.versions[0].hash.clone() };
    kiln_manage::server::add::add_with(d, &lab, &[r], Default::default(), &mut kiln_manage::task::NoProgress).unwrap();
    let folder = server_mods("lab").into_iter().find(|m| m.id == "local-tweaks").unwrap().folder;
    let doomed = instance::get("doomed").unwrap().dir.unwrap();
    // Undo the exact repair created by the preceding consent case.
    let chain = f.client.join("kiln/chain.ini");
    const CHAIN_ON: &str = "[chain]\nchain\\gone-loader.dll\n";
    const CHAIN_OFF: &str = "[chain]\n; chain\\gone-loader.dll\n";
    std::fs::write(&chain, CHAIN_ON).unwrap();
    let doctor_history = f.client.join("kiln/doctor/history.json");
    type Check = Box<dyn Fn() -> bool>;
    let cases: Vec<(&str, Value, &str, Check, Check)> = vec![
        ("server_remove", json!({"server_id": "doomed", "delete_files": true}), "server_remove_files",
            Box::new({ let p = doomed.clone(); move || instance::get("doomed").is_ok() && p.is_dir() }),
            Box::new({ let p = doomed.clone(); move || instance::get("doomed").is_err() && !p.exists() })),
        ("server_backup_restore", json!({"server_id": "lab", "name": srv_backup}), "server_backup_restore",
            Box::new({ let w = world.clone(); move || read(&w) == "world-2" }), Box::new({ let w = world.clone(); move || read(&w) == "world-1" })),
        ("saves_restore", json!({"game_id": f.client_id, "backup_id": restore_id}), "saves_restore",
            Box::new(|| read(&f.save) == "save-2"), Box::new(|| read(&f.save) == "save-1")),
        ("saves_delete", json!({"game_id": f.client_id, "backup_id": delete_id}), "saves_delete",
            Box::new({ let (c, id) = (client.clone(), delete_id.clone()); move || kiln_manage::saves::backups(d, &c).unwrap().iter().any(|b| b.id == id) }),
            Box::new({ let (c, id) = (client.clone(), delete_id.clone()); move || !kiln_manage::saves::backups(d, &c).unwrap().iter().any(|b| b.id == id) })),
        ("profile_delete", json!({"profile_id": spare}), "profile_delete",
            Box::new({ let p = spare.clone(); move || kiln_manage::profile::get(d, &p).is_ok() }),
            Box::new({ let p = spare.clone(); move || kiln_manage::profile::get(d, &p).is_err() })),
        ("library_remove", json!({"id": "trash-mod"}), "library_remove", Box::new(|| library_has(f, "trash-mod")), Box::new(|| !library_has(f, "trash-mod"))),
        ("pack_uninstall", json!({"profile_id": pack_pid}), "pack_uninstall",
            Box::new({ let p = pack_pid.clone(); move || kiln_manage::profile::get(d, &p).is_ok() }),
            Box::new({ let p = pack_pid.clone(); move || kiln_manage::profile::get(d, &p).is_err() })),
        ("server_mods_remove", json!({"server_id": "lab", "mods": [{"folder": folder}]}), "server_mods_remove",
            Box::new(|| server_mods("lab").iter().any(|m| m.id == "local-tweaks")), Box::new(|| !server_mods("lab").iter().any(|m| m.id == "local-tweaks"))),
        ("doctor_repair", json!({"game_id": f.client_id, "finding_id": "chain-missing"}), "doctor_chain_off",
            Box::new({ let p = chain.clone(); move || read(&p) == CHAIN_ON }), Box::new({ let p = chain.clone(); move || read(&p) == CHAIN_OFF })),
        ("doctor_undo", json!({"game_id": f.client_id}), "doctor_undo",
            Box::new({ let p = chain.clone(); move || read(&p) == CHAIN_OFF }), Box::new({ let p = chain.clone(); move || read(&p) == CHAIN_ON })),
    ];
    assert_eq!(cases.iter().map(|c| c.0).collect::<Vec<_>>(), DESTRUCTIVE, "every destructive tool has its case");
    for (tool, args, key, untouched, changed) in &cases {
        let mut args = args.clone();
        if *tool == "doctor_undo" {
            let h = kiln_manage::doctor::history(&f.client);
            assert_eq!(h.len(), 1);
            args["record_id"] = json!(h[0].id);
        }
        assert!(untouched(), "{tool}: the fixture is not as the case needs");
        // no confirm: refused, nothing asked
        let n = asks(&host);
        let (t, err) = call(port, &token, tool, args.clone());
        assert!(err && t.contains("consent_required") && t.contains("\"confirm\": true"), "{tool}: {t}");
        assert_eq!(asks(&host), n, "{tool} asked without confirm");
        let mut with = args.clone();
        with["confirm"] = true.into();
        // No
        let no = answer(&host, Some(false));
        let (t, err) = call(port, &token, tool, with.clone());
        let asked = no.join().unwrap();
        assert!(err && t.contains("said no"), "{tool}: {t}");
        assert_eq!(asked["key"], *key, "{tool}: {asked}");
        assert_eq!(asked["tool"], *tool);
        assert!(!asked["title"].as_str().unwrap().starts_with("title."), "{tool}: an English title: {asked}");
        assert!(untouched(), "{tool} ran after No");
        // no answer in time
        {
            let _short = ShortAnswers::new(300);
            let none = answer(&host, None);
            let (t, err) = call(port, &token, tool, with.clone());
            none.join().unwrap();
            assert!(err && t.contains("did not answer"), "{tool}: {t}");
        }
        assert!(untouched(), "{tool} ran without an answer");
        if *tool == "doctor_repair" || *tool == "doctor_undo" {
            if *tool == "doctor_repair" {
                let before = read(&chain);
                let long = format!("{}gone.dll\n", "sub/".repeat(80));
                std::fs::write(&chain, &long).unwrap();
                let count = asks(&host);
                let _short = ShortAnswers::new(300);
                let (t, err) = call(port, &token, tool, with.clone());
                assert!(err && t.contains("Doctor page"), "{t}");
                assert_eq!(asks(&host), count, "cannot approve a truncated name");
                assert_eq!(read(&chain), long);
                std::fs::write(&chain, before).unwrap();
            }
            // A new line arriving while the popup is open must invalidate either direction.
            let before = read(&chain);
            let edited = format!("{before}chain/another.dll\n");
            let watcher = answer(&host, None);
            let p = chain.clone();
            let new = edited.clone();
            let yes = std::thread::spawn(move || {
                let ask = watcher.join().unwrap();
                std::fs::write(p, new).unwrap();
                mcp::confirm::answer(ask["id"].as_str().unwrap(), true).unwrap();
            });
            let (t, err) = call(port, &token, tool, with.clone());
            yes.join().unwrap();
            assert!(err && t.contains("conflict"), "{tool}: {t}");
            assert_eq!(read(&chain), edited);
            std::fs::write(&chain, before).unwrap();
            with["__shown"] = json!({"token":"caller-supplied"});
        }
        // Yes
        let yes = answer(&host, Some(true));
        let (t, err) = call(port, &token, tool, with.clone());
        yes.join().unwrap();
        assert!(!err, "{tool}: {t}");
        if t.contains("\"taskId\"") {
            let task = finished(port, &token, &t);
            assert_eq!(task["state"], "done", "{tool}: {task}");
        }
        assert!(changed(), "{tool} did not run on Yes: {t}");
        assert!(launcher_log(f).contains(&format!("{tool}: the player was asked")), "{tool}");
    }
    let h = kiln_manage::doctor::history(&f.client);
    assert!(h.iter().any(|r| r.by == "mcp" && r.action == "chain-off" && r.state == kiln_manage::doctor::RecordState::Undone), "{h:?}");
    std::fs::remove_file(&chain).unwrap();
    std::fs::remove_dir_all(doctor_history.parent().unwrap()).unwrap();
    mcp::stop(None, false);
}

/// A package not built on this PC always asks the player (also with the agent's consent); one built here (a version Pack
/// Studio kept) installs on the agent's consent alone. A .kiln has no such record: it always asks.
#[test]
fn a_package_from_another_pc_always_asks_and_an_own_build_does_not() {
    let f = fx();
    let _s = serial();
    let (host, port, token) = on(f);
    let d = &f.data;
    let main = packed_profile(f, "Packed");
    // an own build: Pack Studio's source from a profile, built and kept in its versions/ folder
    let st = kiln_manage::modpack::studio::create(d, &kiln_manage::modpack::studio::NewPack { name: "Own Pack".into(), from: Some(main.clone()), id: None }).unwrap();
    let built = kiln_manage::modpack::studio::build(d, &st.dir, Some(&f.root.join("studio-out")), &mut kiln_manage::task::NoProgress).unwrap();
    let kept = kiln_manage::modpack::studio::keep_version(&st.dir, &built).unwrap();
    let own = st.dir.join("versions").join(kept).display().to_string();
    // a pack this PC has no record of building ("Save as file" keeps none either)
    let foreign = kiln_manage::modpack::pack::build(d, &serde_json::from_value(json!({"profile": main, "id": "someone-elses", "name": "Someone else's", "version": "3.0.0"})).unwrap(),
        &f.root.join("downloads"), &mut kiln_manage::task::NoProgress).unwrap().file.display().to_string();
    // a .kiln package
    let kiln_file = f.root.join("downloads/packaged-mod-1.0.0.kiln");
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&kiln_file).unwrap());
        z.start_file("kiln.mod.json", zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored)).unwrap();
        z.write_all(br#"{"id": "packaged-mod", "version": "1.0.0", "apiVersion": "0.2"}"#).unwrap();
        z.finish().unwrap();
    }
    let kiln_file = kiln_file.display().to_string();

    // inspect: what it holds and whether it was built here; nothing asked
    let n = asks(&host);
    let (i, err) = call(port, &token, "package_inspect", json!({"path": own}));
    assert!(!err, "{i}");
    let iv: Value = serde_json::from_str(&i).unwrap();
    assert_eq!(iv["builtHere"], true, "{i}");
    assert_eq!(iv["installAsks"], false, "{i}");
    let (i, err) = call(port, &token, "package_inspect", json!({"path": foreign}));
    assert!(!err, "{i}");
    assert_eq!(serde_json::from_str::<Value>(&i).unwrap()["builtHere"], false, "{i}");
    let (i, err) = call(port, &token, "package_inspect", json!({"path": kiln_file}));
    assert!(!err && i.contains("packaged-mod"), "{i}");
    assert_eq!(serde_json::from_str::<Value>(&i).unwrap()["installAsks"], true, "{i}");
    assert_eq!(asks(&host), n);

    // an own build: the agent's consent is needed, and enough
    let (t, err) = call(port, &token, "package_install", json!({"path": own}));
    assert!(err && t.contains("consent_required"), "{t}");
    let t = call(port, &token, "package_install", json!({"path": own, "consent": true}));
    assert!(!t.1, "{}", t.0);
    assert_eq!(finished(port, &token, &t.0)["state"], "done", "{}", t.0);
    assert_eq!(asks(&host), n, "an own build asked the player");

    // another PC's: the player is asked even with the agent's consent; No installs nothing
    let installs = || kiln_manage::modpack::pack::instances(d).unwrap().iter().filter(|(_, i)| i.pack == "someone-elses").count();
    let no = answer(&host, Some(false));
    let (t, err) = call(port, &token, "package_install", json!({"path": foreign, "consent": true}));
    let asked = no.join().unwrap();
    assert!(err && t.contains("said no"), "{t}");
    assert_eq!(asked["key"], "package_install_pack", "{asked}");
    assert!(asked["lines"].as_array().unwrap().iter().any(|l| l["key"] == "notBuiltHere"), "{asked}");
    assert_eq!(installs(), 0);
    // Yes (no consent from the agent needed: the player's click is the consent)
    let yes = answer(&host, Some(true));
    let (t, err) = call(port, &token, "package_install", json!({"path": foreign}));
    yes.join().unwrap();
    assert!(!err, "{t}");
    assert_eq!(finished(port, &token, &t)["state"], "done", "{t}");
    assert_eq!(installs(), 1);

    // a .kiln: always asked (nothing records the .kiln builds of this PC)
    let no = answer(&host, Some(false));
    let (t, err) = call(port, &token, "package_install", json!({"path": kiln_file, "game_id": f.client_id, "consent": true}));
    assert_eq!(no.join().unwrap()["key"], "package_install_mod");
    assert!(err && t.contains("said no"), "{t}");
    assert!(!library_has(f, "packaged-mod"));
    let yes = answer(&host, Some(true));
    let (t, err) = call(port, &token, "package_install", json!({"path": kiln_file, "game_id": f.client_id}));
    yes.join().unwrap();
    assert!(!err, "{t}");
    assert_eq!(finished(port, &token, &t)["state"], "done", "{t}");
    assert!(library_has(f, "packaged-mod"));
    // paths: no . or .. steps (the question shows the path used); on Windows no network share, device or \\?\ path,
    // refused before anything looks at it (a look at a share signs in to that server as the player)
    let dotted = format!("{}/../downloads/packaged-mod-1.0.0.kiln", f.root.join("src").display());
    for tool in ["package_inspect", "package_install"] {
        let (t, err) = call(port, &token, tool, json!({"path": dotted, "game_id": f.client_id}));
        assert!(err && t.contains("without . or .."), "{tool}: {t}");
    }
    #[cfg(windows)]
    for bad in [r"\\127.0.0.1\c$\kiln-mcp-test\x.kiln", r"\\?\C:\kiln-mcp-test\x.kiln", r"\\.\pipe\kiln-mcp-test.kiln"] {
        let (t, err) = call(port, &token, "package_inspect", json!({"path": bad}));
        assert!(err && t.contains("network shares"), "{bad}: {t}");
    }
    // a link to a package is not taken (the question would name the link, not the file)
    #[cfg(unix)]
    {
        let link = f.root.join("downloads/link.kiln");
        let _ = std::fs::remove_file(&link);
        std::os::unix::fs::symlink(&kiln_file, &link).unwrap();
        let (t, err) = call(port, &token, "package_inspect", json!({"path": link.display().to_string()}));
        assert!(err && t.contains("a link is not taken"), "{t}");
        // the file it points to is taken (the refusal above is the link's)
        let (t, err) = call(port, &token, "package_inspect", json!({"path": kiln_file}));
        assert!(!err, "{t}");
    }
    // what is no package, a file that is not there
    for path in [f.root.join("src/glow/kiln.mod.json"), f.root.join("missing.kilnpack")] {
        let (t, err) = call(port, &token, "package_install", json!({"path": path.display().to_string(), "consent": true}));
        assert!(err, "{t}");
    }
    let log = launcher_log(f);
    assert!(log.contains("package_install: the player was asked \"Install the pack Someone else's 3.0.0?\": yes"), "{log}");
    mcp::stop(None, false);
}

/// `profile_activate` keeps the launcher's refusal while the game runs (a process of the game's exe from its folder).
#[test]
fn profile_activate_is_refused_while_the_game_runs() {
    let f = fx();
    let _s = serial();
    let (_host, port, token) = on(f);
    let main = profile_id(f, "Main");
    let mut game = FakeGame::start(&f.client, "enshrouded.exe");
    let (t, err) = call(port, &token, "profile_activate", json!({"profile_id": main, "game_id": f.client_id}));
    assert!(err && t.contains("game_running"), "{t}");
    game.end();
    let (t, err) = call(port, &token, "profile_activate", json!({"profile_id": main, "game_id": f.client_id}));
    assert!(!err, "{t}");
    mcp::stop(None, false);
}

/// The test binary as the client or server process. On Linux only argv[0] names the exe, as under Wine.
/// On Windows the fixture's exe is temporarily a copy of the test binary.
struct FakeGame {
    child: Option<std::process::Child>,
    restore: Option<(PathBuf, Vec<u8>)>,
}

const FAKE_GAME: &str = "KILN_MCP_TEST_FAKE_GAME";

impl FakeGame {
    fn start(dir: &Path, name: &str) -> FakeGame {
        let me = std::env::current_exe().unwrap();
        let exe = dir.join(name);
        let mut restore = None;
        let mut cmd = if cfg!(windows) {
            restore = Some((exe.clone(), std::fs::read(&exe).unwrap()));
            std::fs::copy(&me, &exe).unwrap();
            std::process::Command::new(&exe)
        } else {
            let mut c = std::process::Command::new(&me);
            #[cfg(unix)]
            std::os::unix::process::CommandExt::arg0(&mut c, name);
            c
        };
        let child = cmd.args(["--exact", "fake_game_process", "--nocapture", "--test-threads=1"]).env(FAKE_GAME, "1").current_dir(dir)
            .stdin(std::process::Stdio::piped()).stdout(std::process::Stdio::null()).stderr(std::process::Stdio::null()).spawn().unwrap();
        let pid = child.id();
        let game = FakeGame { child: Some(child), restore };
        let until = Instant::now() + Duration::from_secs(20);
        while kiln_manage::proc::find_exe(dir, name).ok().flatten().is_none_or(|p| p.pid != pid) {
            assert!(Instant::now() < until, "the fake game is not seen as the game");
            std::thread::sleep(Duration::from_millis(50));
        }
        game
    }

    fn end(&mut self) {
        if let Some(mut c) = self.child.take() {
            let _ = c.kill();
            let _ = c.wait();
        }
        if let Some((p, bytes)) = self.restore.take() {
            let _ = std::fs::write(p, bytes);
        }
    }
}

impl Drop for FakeGame {
    fn drop(&mut self) {
        self.end();
    }
}

/// Not a test: the fake game's process ([`FakeGame`]) waits here until its stdin closes or it is ended.
#[test]
fn fake_game_process() {
    if std::env::var_os(FAKE_GAME).is_some() {
        let _ = std::io::stdin().read_to_end(&mut Vec::new());
    }
}

/// The data folder moved (or the launcher switched to another one) while the server runs: its endpoint file follows,
/// readable by the user alone, with the same port and token; Rotate and the switch going off act on the new one.
#[test]
fn moving_the_data_folder_moves_the_endpoint_file() {
    let f = fx();
    let _s = serial();
    let (_host, port, token) = on(f);
    let old = mcp::endpoint::path(&f.data);
    let new_root = f.root.join("moved-data");
    // the move copied the folder, settings.json with it (the switch on there too)
    std::fs::create_dir_all(new_root.join("state")).unwrap();
    std::fs::write(DataDirs::at(new_root.clone()).settings(), r#"{"mcpEnabled": true}"#).unwrap();
    std::fs::copy(&old, new_root.join("state").join(mcp::endpoint::FILE)).unwrap();
    mcp::moved(&new_root);
    let new_file = mcp::endpoint::path(&DataDirs::at(new_root.clone()));
    let e = mcp::endpoint::read(&new_file).expect("the endpoint file in the new folder");
    assert_eq!((e.port, e.token.as_str()), (port, token.as_str()));
    assert_user_only(&new_file);
    assert!(!old.exists(), "the old folder's endpoint file stays");
    // Rotate writes the new folder's file
    let st = mcp::rotate(&f.data).unwrap();
    assert_eq!(mcp::endpoint::read(&new_file).unwrap().token, st.token.unwrap());
    assert!(!old.exists());
    // then to a folder whose switch is off: the server stops and no folder keeps an endpoint file (the restart follows
    // that folder's switch)
    let other = f.root.join("other-data");
    std::fs::create_dir_all(other.join("state")).unwrap();
    std::fs::write(other.join("state").join(mcp::endpoint::FILE), "{}").unwrap();
    mcp::moved(&other);
    assert_eq!(mcp::port(), None);
    assert!(!connects(port));
    assert!(!other.join("state").join(mcp::endpoint::FILE).exists());
    assert!(!new_file.exists() && !old.exists());
}

/// Every question the tools ask is in the launcher's English locale with the same words, so the page can say it in the
/// player's language.
#[test]
fn every_question_is_in_the_locales() {
    let en: Value = serde_json::from_str(&std::fs::read_to_string(Path::new(env!("CARGO_MANIFEST_DIR")).join("../src/i18n/en.json")).unwrap()).unwrap();
    let table = &en["mcpConfirm"];
    assert!(table.is_object(), "en.json has no mcpConfirm");
    for (key, text) in mcp::confirm::EN {
        let (group, name) = key.split_once('.').unwrap();
        let v = &table[group][name];
        let s = v.as_str().or_else(|| v["other"].as_str()).unwrap_or_else(|| panic!("en.json lacks mcpConfirm.{key}"));
        assert_eq!(s, *text, "mcpConfirm.{key}");
    }
}

fn build_depot_manifest(files: &[(&str, u64, [u8; 20])]) -> Vec<u8> {
    fn var(mut v: u64, out: &mut Vec<u8>) {
        loop {
            let b = (v & 0x7f) as u8;
            v >>= 7;
            if v == 0 { out.push(b); return; }
            out.push(b | 0x80);
        }
    }
    fn bytes_field(field: u64, data: &[u8], out: &mut Vec<u8>) {
        var((field << 3) | 2, out);
        var(data.len() as u64, out);
        out.extend_from_slice(data);
    }
    let mut payload = Vec::new();
    for (name, size, sha1) in files {
        let mut m = Vec::new();
        bytes_field(1, name.as_bytes(), &mut m);
        var(2 << 3, &mut m);
        var(*size, &mut m);
        bytes_field(5, sha1, &mut m);
        bytes_field(1, &m, &mut payload);
    }
    let mut meta = Vec::new();
    var(1 << 3, &mut meta); var(1_203_621, &mut meta);
    var(2 << 3, &mut meta); var(5_550_001_112_223_334_445, &mut meta);
    var(4 << 3, &mut meta); var(0, &mut meta);
    let mut out = Vec::new();
    for (magic, body) in [(0x71F6_17D0u32, &payload), (0x1F48_12BEu32, &meta)] {
        out.extend_from_slice(&magic.to_le_bytes());
        out.extend_from_slice(&(body.len() as u32).to_le_bytes());
        out.extend_from_slice(body);
    }
    out.extend_from_slice(&0x1B81_B817u32.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&0x32C4_15ABu32.to_le_bytes());
    out
}

/// End-to-end Tauri + MCP check of #306: pre-Play quick check, verified EML single-file repair with OnBoot
/// invalidation, Undo refusal, and hosted ShroudForge fallback to Steam Verify naming all affected mods.
#[test]
fn doctor_repair_eml_and_shroudforge_mixed_pair_through_mcp() {
    let f = fx();
    let _s = serial();
    let (host, port, token) = on(f);

    let steam = f.root.join("steam");
    let game = steam.join("steamapps/common/Enshrouded");
    let acf = steam.join("steamapps/appmanifest_1203620.acf");
    let depot = steam.join("depotcache/1203621_5550001112223334445.manifest");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    std::fs::create_dir_all(depot.parent().unwrap()).unwrap();
    let exe_bytes = b"MZ synthetic client exe";
    std::fs::write(game.join("enshrouded.exe"), exe_bytes).unwrap();
    std::fs::write(&acf, "\"AppState\"\n{\n\t\"appid\"\t\t\"1203620\"\n\t\"installdir\"\t\t\"Enshrouded\"\n\t\"StateFlags\"\t\t\"4\"\n\t\"buildid\"\t\t\"27410447\"\n\t\"InstalledDepots\"\n\t{\n\t\t\"1203621\"\n\t\t{\n\t\t\t\"manifest\"\t\t\"5550001112223334445\"\n\t\t\t\"size\"\t\t\"100\"\n\t\t}\n\t}\n}\n").unwrap();

    let mut new_kfc = [0u8; 32];
    new_kfc[..4].copy_from_slice(b"KFC4");
    new_kfc[16..20].copy_from_slice(&8u32.to_le_bytes());
    new_kfc[20..24].copy_from_slice(&8u32.to_le_bytes());
    new_kfc[24..].copy_from_slice(b"1326332|");
    let mut old_kfc = new_kfc;
    old_kfc[24..].copy_from_slice(b"1321983|");
    const NEW_KFC_SHA1: [u8; 20] = [14, 172, 128, 179, 159, 3, 153, 202, 25, 142, 43, 18, 46, 47, 85, 200, 81, 11, 239, 252];
    let clean_res = b"clean-resources-v1";
    const CLEAN_RES_SHA1: [u8; 20] = [47, 97, 129, 201, 98, 231, 26, 75, 83, 242, 105, 13, 26, 83, 177, 156, 36, 205, 103, 158];
    let patched_res = b"clean-resources-v1+modded-tail";
    std::fs::write(&depot, build_depot_manifest(&[
        ("enshrouded.kfc", new_kfc.len() as u64, NEW_KFC_SHA1),
        ("enshrouded.kfc_resources", clean_res.len() as u64, CLEAN_RES_SHA1),
    ])).unwrap();

    let roots = kiln_launcher_lib::state::steam_roots();
    let install = kiln_manage::game::add_with(&f.data, &game, &roots).unwrap();
    struct Cleanup { data: DataDirs, id: String, game: PathBuf, acf: PathBuf, depot: PathBuf }
    impl Drop for Cleanup {
        fn drop(&mut self) {
            let _ = kiln_manage::game::remove(&self.data, &self.id);
            let _ = std::fs::remove_dir_all(&self.game);
            let _ = std::fs::remove_file(&self.acf);
            let _ = std::fs::remove_file(&self.depot);
        }
    }
    let _cleanup = Cleanup { data: f.data.clone(), id: install.id.clone(), game: game.clone(), acf, depot };

    // Part 1: Verified EML mixed pair + OnBoot snapshot via Tauri doctor_quick + MCP doctor_scan/repair/undo.
    std::fs::write(game.join("enshrouded.kfc"), new_kfc).unwrap();
    std::fs::write(game.join("enshrouded.kfc_resources"), patched_res).unwrap();
    std::fs::write(game.join("enshrouded.kfc.bak"), old_kfc).unwrap();
    std::fs::write(game.join("enshrouded.kfc_resources.bak"), clean_res).unwrap();
    put(&game.join("kiln/profile.json"), r#"{"format":1,"id":"p","generation":1,"dropins":false,"mods":{"eml":[{"id":"more-gliders","path":"lib/more-gliders","enabled":true}]}}"#);
    put(&game.join("kiln/eml/ownership/enshrouded.json"), &serde_json::to_string(&json!({
        "format": 1, "stem": "enshrouded",
        "files": {
            "enshrouded.kfc": {"size": 32, "sha256": kiln_manage::hash::sha256_hex(b"old-modded-kfc")},
            "enshrouded.kfc_resources": {"size": patched_res.len(), "sha256": kiln_manage::hash::sha256_hex(patched_res)}
        },
        "backups": {
            "enshrouded.kfc.bak": {"size": 32, "sha256": kiln_manage::hash::sha256_hex(&old_kfc)},
            "enshrouded.kfc_resources.bak": {"size": clean_res.len(), "sha256": kiln_manage::hash::sha256_hex(clean_res)}
        }
    })).unwrap());
    let exe_sha = kiln_manage::hash::sha256_hex(exe_bytes);
    let key = &kiln_manage::hash::sha256_hex(format!("{exe_sha}\n1326332|").as_bytes())[..32];
    let cook_dir = format!("kiln/data/boot-gamedata/{key}");
    put(&game.join(&cook_dir).join("index.json"), &serde_json::to_string(&json!({"format":1,"exeSha256":exe_sha,"key":key})).unwrap());
    put(&game.join(&cook_dir).join("items.data"), "stale-cook");
    put(&game.join("kiln/data/boot-gamedata/other-build/items.data"), "unrelated-cook");

    let q = kiln_launcher_lib::commands::doctor_quick::quick_game(&install.id).unwrap();
    assert!(!q.timed_out);
    assert!(q.findings.iter().any(|x| x.id == "game-data-not-steam" && x.args.get("mods").map(String::as_str) == Some("more-gliders")));

    let (scan_text, scan_err) = call(port, &token, "doctor_scan", json!({"game_id": install.id}));
    assert!(!scan_err, "{scan_text}");
    let scan_val: Value = serde_json::from_str(&scan_text).unwrap();
    let finding = scan_val["findings"].as_array().unwrap().iter().find(|x| x["id"] == "game-data-not-steam").unwrap();
    assert_eq!(finding["fix"]["action"], "repair-eml");
    assert_eq!(finding["args"]["snapshot"], cook_dir);

    let no = answer(&host, Some(false));
    let (res, err) = call(port, &token, "doctor_repair", json!({"game_id": install.id, "finding_id": "game-data-not-steam", "confirm": true}));
    let asked = no.join().unwrap();
    assert!(err && res.contains("said no"), "{res}");
    assert_eq!(asked["key"], "doctor_repair_eml");
    let lines = asked["lines"].as_array().unwrap();
    assert!(lines.iter().any(|l| l["key"] == "doctorRestoreEml"), "{asked}");
    assert!(lines.iter().any(|l| l["key"] == "doctorMove" && l["args"]["file"] == cook_dir), "{asked}");
    assert!(!lines.iter().any(|l| l["key"] == "doctorUndo"), "{asked}");
    assert_eq!(std::fs::read(game.join("enshrouded.kfc_resources")).unwrap(), patched_res);

    let yes = answer(&host, Some(true));
    let (res, err) = call(port, &token, "doctor_repair", json!({"game_id": install.id, "finding_id": "game-data-not-steam", "confirm": true}));
    yes.join().unwrap();
    assert!(!err, "{res}");
    let rec: Value = serde_json::from_str(&res).unwrap();
    assert_eq!(rec["action"], "repair-eml");
    assert_eq!(rec["state"], "done");
    assert_eq!(rec["by"], "mcp");
    assert_eq!(std::fs::read(game.join("enshrouded.kfc_resources")).unwrap(), clean_res);
    assert_eq!(std::fs::read(game.join(rec["files"][0]["backup"].as_str().unwrap())).unwrap(), patched_res);
    assert!(!game.join(&cook_dir).exists());
    assert_eq!(std::fs::read_to_string(game.join("kiln/data/boot-gamedata/other-build/items.data")).unwrap(), "unrelated-cook");

    // doctor_undo refuses repair-eml without prompting.
    let (undo_res, undo_err) = call(port, &token, "doctor_undo", json!({"game_id": install.id, "record_id": rec["id"], "confirm": true}));
    assert!(undo_err && undo_res.contains("nothing to undo"), "{undo_res}");

    // Part 2: Hosted ShroudForge mixed pair (4 EML packs + 2 ShroudForge mods) stays on steam-verify and names all 6 mods.
    std::fs::write(game.join("enshrouded.kfc_resources"), patched_res).unwrap();
    std::fs::remove_file(game.join("kiln/eml/ownership/enshrouded.json")).unwrap();
    put(&game.join("enshrouded.kfc.prepared.json"), r#"{"scheme":"kiln-sf-prepared 3","target":"enshrouded","build":"27234833"}"#);
    put(&game.join("kiln/plugins/kiln-shroudforge.dll"), "plugin");
    put(&game.join("kiln/plugins/shroudforge/shroudforge-runtime.dll"), "runtime");
    put(&game.join("kiln/profile.json"), r#"{"format":1,"id":"p","generation":2,"dropins":true,"emlRuntime":["eml-routed-4"],"mods":{"eml":[{"id":"eml-1","path":"lib/1","enabled":true},{"id":"eml-2","path":"lib/2","enabled":true},{"id":"eml-3","path":"lib/3","enabled":true},{"id":"eml-routed-4","path":"mods/eml4","enabled":false}],"shroudforge":[{"id":"sf-1","path":"mods/sf1","enabled":true},{"id":"sf-2","path":"mods/sf2","enabled":true},{"id":"eml-routed-4","path":"mods/eml4","enabled":true}]}}"#);

    let q_sf = kiln_launcher_lib::commands::doctor_quick::quick_game(&install.id).unwrap();
    let q_sf_finding = q_sf.findings.iter().find(|x| x.id == "game-data-not-steam").expect("quick check must flag ShroudForge mixed pair");
    for m in ["eml-1", "eml-2", "eml-3", "sf-1", "sf-2", "eml-routed-4"] {
        assert!(q_sf_finding.args["mods"].contains(m), "missing {m}: {:?}", q_sf_finding.args);
    }
    let (sf_scan, sf_err) = call(port, &token, "doctor_scan", json!({"game_id": install.id}));
    assert!(!sf_err, "{sf_scan}");
    let sf_val: Value = serde_json::from_str(&sf_scan).unwrap();
    let sf_finding = sf_val["findings"].as_array().unwrap().iter().find(|x| x["id"] == "game-data-not-steam").unwrap();
    assert_eq!(sf_finding["fix"]["action"], "steam-verify");
    let no_sf = answer(&host, Some(false));
    let (sf_rep, sf_rep_err) = call(port, &token, "doctor_repair", json!({"game_id": install.id, "finding_id": "game-data-not-steam", "confirm": true}));
    let asked_sf = no_sf.join().unwrap();
    assert!(sf_rep_err && sf_rep.contains("said no"), "{sf_rep}");
    assert_eq!(asked_sf["key"], "doctor_steam_verify");
    assert_eq!(std::fs::read(game.join("enshrouded.kfc_resources")).unwrap(), patched_res);

    mcp::stop(None, false);
}
