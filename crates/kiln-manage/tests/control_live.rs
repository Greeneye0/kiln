//! The control port end to end (lane E): lane D's client (`kiln_manage::control::client`, `AdminClient::connect_control`)
//! against a real `kilnctl control serve`:
//! - `docker_end_to_end`: the Kiln Docker image built from this tree, with a stand-in game playing Kiln.Admin
//!   (tools/control-live/run.sh starts the container and removes it);
//! - `lab_end_to_end`: the kilnctl host beside a real Kiln server on a lab (tools/control-live/lab.sh).
//!
//! Skipped unless `KILN_CONTROL_LIVE` names the run's JSON file (written by those scripts, with a throwaway password).
//! Every case prints `CASE <name>: PASS|FAIL`; a failed case does not stop the next, and the test fails at the end.
#![cfg(all(unix, feature = "control-client"))]

use kiln_manage::admin::client::AdminClient;
use kiln_manage::control::client::{self, Client, KapSocket, Target};
use kiln_manage::{Error, ErrorCode};
use serde_json::{Map, Value, json};
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::{Duration, Instant};

// ------------------------------------------------------------------------------------------------- the run

struct Live {
    v: Value,
    pin: String,
    password: String,
}

impl Live {
    fn load(mode: &str) -> Option<Live> {
        let p = std::env::var("KILN_CONTROL_LIVE").ok()?;
        let v: Value = serde_json::from_slice(&std::fs::read(&p).expect("KILN_CONTROL_LIVE")).expect("the run's JSON");
        if v["mode"] != mode {
            return None;
        }
        let pin = v["pin"].as_str().unwrap_or("").to_string();
        let password = v["passwordFile"].as_str().map(|f| std::fs::read_to_string(f).expect("the password file").trim().to_string()).unwrap_or_default();
        Some(Live { v, pin, password })
    }
    fn s(&self, k: &str) -> String {
        self.v[k].as_str().unwrap_or_else(|| panic!("the run's JSON has no {k}")).to_string()
    }
    fn n(&self, k: &str) -> u64 {
        self.v[k].as_u64().unwrap_or_else(|| panic!("the run's JSON has no {k}"))
    }
    fn path(&self, k: &str) -> PathBuf {
        PathBuf::from(self.s(k))
    }
    /// `host` or `host:port` (the run publishes the port a second time so a third target reaches the same daemon).
    fn target(&self, host: &str) -> Target {
        match host.rsplit_once(':').and_then(|(h, p)| Some((h, p.parse::<u16>().ok()?))) {
            Some((h, port)) => Target { host: h.into(), port },
            None => Target { host: host.into(), port: self.n("port") as u16 },
        }
    }
    /// A client of `host` (another name or port of the same daemon gets its own connection places), signed in as the
    /// owner.
    fn owner_at(&self, host: &str) -> Client {
        let c = Client::new(self.target(host), &self.pin);
        c.login_kept("owner", &self.password).unwrap_or_else(|e| panic!("owner login at {host}: {e:?}"));
        c
    }
    fn owner(&self) -> Client {
        self.owner_at("127.0.0.1")
    }
}

#[derive(Default)]
struct Cases {
    failed: Vec<String>,
    passed: Vec<String>,
}

impl Cases {
    fn case(&mut self, name: &str, f: impl FnOnce() -> String) {
        let t = Instant::now();
        println!("---- CASE {name}: start");
        match std::panic::catch_unwind(std::panic::AssertUnwindSafe(f)) {
            Ok(note) => {
                println!("CASE {name}: PASS ({:.1} s) {note}", t.elapsed().as_secs_f64());
                self.passed.push(name.into());
            }
            Err(e) => {
                let msg = e.downcast_ref::<String>().cloned().or_else(|| e.downcast_ref::<&str>().map(|s| s.to_string())).unwrap_or_default();
                println!("CASE {name}: FAIL ({:.1} s) {msg}", t.elapsed().as_secs_f64());
                self.failed.push(name.into());
            }
        }
    }
    fn finish(self) {
        println!("CASES passed {}: {:?}", self.passed.len(), self.passed);
        println!("CASES failed {}: {:?}", self.failed.len(), self.failed);
        assert!(self.failed.is_empty(), "failed cases: {:?}", self.failed);
    }
}

// ------------------------------------------------------------------------------------------------- helpers

fn port_code(e: &Error) -> Option<String> {
    e.detail.as_ref().and_then(|d| d.get("portCode")).and_then(|c| c.as_str()).map(str::to_string)
}

fn wait_for<T>(what: &str, within: Duration, mut f: impl FnMut() -> Option<T>) -> T {
    let end = Instant::now() + within;
    loop {
        if let Some(v) = f() {
            return v;
        }
        assert!(Instant::now() < end, "waited {} s for {what}", within.as_secs());
        std::thread::sleep(Duration::from_millis(500));
    }
}

fn status(c: &Client) -> Value {
    c.op("host.status", json!({})).unwrap_or_else(|e| panic!("host.status: {e:?}"))
}

fn state(c: &Client) -> String {
    status(c)["state"].as_str().unwrap_or("").to_string()
}

/// A task op's id, then its end (`done`, `failed` or `held`).
fn task(c: &Client, op: &str, args: Value, within: Duration) -> Value {
    let started = c.op(op, args).unwrap_or_else(|e| panic!("{op}: {e:?}"));
    let id = started["task"].as_str().unwrap_or_else(|| panic!("{op} answered no task: {started}")).to_string();
    wait_for(&format!("{op}'s task {id}"), within, || {
        let t = c.op("host.task_get", json!({"id": id})).ok()?;
        (t["state"] != "running").then_some(t)
    })
}

fn task_done(c: &Client, op: &str, args: Value, within: Duration) -> Value {
    let t = task(c, op, args, within);
    assert_eq!(t["state"], "done", "{op}: {t}");
    t
}

fn wait_state(c: &Client, want: &str, within: Duration) {
    wait_for(&format!("state {want}"), within, || (state(c) == want).then_some(()));
}

fn mods(c: &Client) -> Vec<Value> {
    let v = c.op("host.mods", json!({})).unwrap_or_else(|e| panic!("host.mods: {e:?}"));
    let list = if v.is_array() { v } else { v["mods"].clone() };
    list.as_array().cloned().unwrap_or_default()
}

fn unit_of(list: &[Value], part: &str) -> Option<Value> {
    list.iter().find(|m| m["unit"].as_str().is_some_and(|u| u.contains(part))).cloned()
}

fn yes() -> Map<String, Value> {
    let mut m = Map::new();
    for k in ["byHand", "skillCosts", "changesCharacters"] {
        m.insert(k.into(), json!(true));
    }
    m
}

fn with_yes(args: Value) -> Value {
    let mut m = args.as_object().cloned().unwrap_or_default();
    m.extend(yes());
    Value::Object(m)
}

fn kap_send(k: &mut KapSocket, v: Value) {
    k.ws.send(tungstenite::Message::text(v.to_string())).expect("KAP send");
}

/// The next KAP frame that `want` accepts (others are skipped), within `within`.
fn kap_until(k: &mut KapSocket, within: Duration, mut want: impl FnMut(&Value) -> bool) -> Value {
    let end = Instant::now() + within;
    k.tcp().set_read_timeout(Some(Duration::from_millis(500))).unwrap();
    loop {
        assert!(Instant::now() < end, "no matching KAP frame within {} s", within.as_secs());
        match k.ws.read() {
            Ok(tungstenite::Message::Text(t)) => {
                let v: Value = serde_json::from_str(t.as_str()).expect("KAP JSON");
                if want(&v) {
                    return v;
                }
            }
            Ok(tungstenite::Message::Close(f)) => panic!("the socket closed: {f:?}"),
            Ok(_) => {}
            Err(tungstenite::Error::Io(e)) if matches!(e.kind(), std::io::ErrorKind::WouldBlock | std::io::ErrorKind::TimedOut) => {}
            Err(e) => panic!("KAP read: {e}"),
        }
    }
}

// ------------------------------------------------------------------------------------------------- Docker

fn docker(args: &[&str]) -> (bool, String) {
    let out = Command::new("docker").args(args).output().expect("docker");
    let mut s = String::from_utf8_lossy(&out.stdout).to_string();
    s.push_str(&String::from_utf8_lossy(&out.stderr));
    (out.status.success(), s)
}

fn docker_ok(args: &[&str]) -> String {
    let (ok, s) = docker(args);
    assert!(ok, "docker {args:?}: {s}");
    s
}

fn health(c: &str) -> String {
    docker_ok(&["inspect", "-f", "{{if .State.Health}}{{.State.Health.Status}}{{end}}", c]).trim().to_string()
}

/// The port answers `/v1/health` (after a start or a `docker restart`): its state.
fn port_up(l: &Live, within: Duration) -> String {
    wait_for("the port", within, || client::probe(&l.target("127.0.0.1"), None).ok().map(|p| format!("{:?}", p.state)))
}

fn stub_lines(l: &Live, file: &str) -> Vec<Value> {
    std::fs::read_to_string(l.path("data").join("state/stub-game").join(file))
        .unwrap_or_default()
        .lines()
        .filter_map(|x| serde_json::from_str(x).ok())
        .collect()
}

fn banner(logs: &str) -> (Option<String>, Option<String>) {
    let mut pin = None;
    let mut pw = None;
    for line in logs.lines() {
        if let Some(i) = line.find("Certificate pin: ") {
            pin = Some(line[i + "Certificate pin: ".len()..].trim().to_string());
        }
        if let Some(i) = line.find("Login 'owner', password: ") {
            pw = Some(line[i + "Login 'owner', password: ".len()..].trim().to_string());
        }
    }
    (pin, pw)
}

/// tools/control-live/container.sh <what>: the run's own container commands (up again with other mounts).
fn container_sh(l: &Live, what: &str) {
    let out = Command::new("bash").arg(l.s("containerSh")).arg(what).output().expect("container.sh");
    assert!(out.status.success(), "container.sh {what}: {}{}", String::from_utf8_lossy(&out.stdout), String::from_utf8_lossy(&out.stderr));
}

#[test]
fn docker_end_to_end() {
    let Some(mut l) = Live::load("docker") else {
        eprintln!("KILN_CONTROL_LIVE (mode docker) not set: skipped (tools/control-live/run.sh runs it)");
        return;
    };
    let c = l.s("container");
    let data = l.path("data");
    let mut cases = Cases::default();

    // the banner: the pin and a generated password, once, on the container's output only
    let mut found = (None, None);
    cases.case("banner", || {
        found = wait_for("the banner", Duration::from_secs(120), || {
            let (pin, pw) = banner(&docker_ok(&["logs", &c]));
            (pin.is_some() && pw.is_some()).then_some((pin, pw))
        });
        let pw = found.1.clone().unwrap();
        let logs = docker_ok(&["logs", &c]);
        assert_eq!(logs.matches(pw.as_str()).count(), 1, "the password is in docker logs once");
        let mlog = std::fs::read_to_string(data.join("state/logs/manager.log")).expect("manager.log");
        assert!(!mlog.contains(pw.as_str()), "manager.log holds the password");
        let pwf = data.join("state/control-password.txt");
        use std::os::unix::fs::PermissionsExt;
        assert_eq!(std::fs::metadata(&pwf).unwrap().permissions().mode() & 0o777, 0o600, "control-password.txt mode");
        assert_eq!(std::fs::read_to_string(&pwf).unwrap().trim(), pw);
        format!("pin {}; password once in docker logs, not in manager.log; control-password.txt 0600", found.0.clone().unwrap())
    });
    let (Some(pin), Some(pw)) = found else {
        cases.finish();
        return;
    };
    l.pin = pin;
    l.password = pw;

    cases.case("link-and-pin", || {
        let p = client::probe(&l.target("127.0.0.1"), None).expect("probe");
        assert_eq!(p.pin, l.pin, "the probe's pin is the banner's");
        let owner = l.owner();
        wait_state(&owner, "running", Duration::from_secs(60));
        let s = status(&owner);
        assert_eq!(s["kind"], "docker", "{s}");
        assert_eq!(s["control"]["role"], "owner", "{s}");
        // a wrong pin stops the connection in the handshake
        let bad = Client::new(l.target("127.0.0.1"), "sha256//AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");
        let e = bad.login("owner", &l.password).expect_err("a wrong pin signs in");
        assert_eq!(e.code, ErrorCode::ConsentRequired, "{e:?}");
        format!("probe pin = banner pin; signed in as owner; host.status {}", s["state"])
    });

    cases.case("game-env-and-kap-port", || {
        let env: Value = serde_json::from_slice(&std::fs::read(data.join("state/stub-game/env.json")).unwrap()).unwrap();
        assert_eq!(env["KILN_CONTROL_PORT"], json!(l.n("controlPort").to_string()), "{env}");
        assert_eq!(env["controlSecretSeen"], false, "the game saw a control secret: {env}");
        // false, not null: the stand-in read the password file (the game's account can) and found its value in no variable
        assert_eq!(env["controlPasswordInEnv"], false, "the game's environment holds the control password: {env}");
        let ep: Value = serde_json::from_slice(&std::fs::read(data.join("server/kiln/data/kiln-admin/endpoint.json")).unwrap()).unwrap();
        assert_eq!(ep["port"].as_u64(), Some(l.n("queryPort") + 1000), "{ep}");
        format!("the game got KILN_CONTROL_PORT={} and no secret; KAP on {}", env["KILN_CONTROL_PORT"], ep["port"])
    });

    cases.case("relay", || {
        let owner = l.owner();
        let mut k = owner.open_kap().expect("open_kap");
        assert!(k.ready.ops.iter().any(|o| o == "ping") && k.ready.ops.iter().any(|o| o == "host.status"), "{:?}", k.ready.ops);
        kap_send(&mut k, json!({"t": "req", "id": 7, "op": "ping", "args": {}}));
        let r = kap_until(&mut k, Duration::from_secs(10), |v| v["t"] == "res" && v["id"] == 7);
        assert_eq!(r["data"]["pong"], true, "{r}");
        let cr = owner.op("command_run", json!({"command": "help", "source": "someone-else", "level": "console"})).expect("command_run");
        assert_eq!(cr["args"]["source"], "control:owner", "attribution: {cr}");
        let info = owner.op("server_info", json!({})).expect("server_info");
        format!("ping over the socket, command_run attributed control:owner, server_info pid {}", info["pid"])
    });

    cases.case("full-retried-then-said", || {
        // 16 signed-in connections of the owner login from two aliases of the address (8 places each in one client
        // process), then a third alias: its sign-in has no place (503 full), tried again, then said
        let mut held = Vec::new();
        let mut clients = Vec::new();
        // three targets of the one daemon (lane D's client keeps 8 places per target in a process): the run's JSON
        // names them, e.g. 127.0.0.1, localhost and 127.0.0.1:<the second published port>
        let aliases: Vec<String> = l.v["aliases"].as_array().map(|a| a.iter().filter_map(|x| x.as_str().map(str::to_string)).collect()).unwrap_or_default();
        assert!(aliases.len() >= 3, "the run's JSON names fewer than three targets: {aliases:?}");
        for host in &aliases[..2] {
            let cl = l.owner_at(host);
            for _ in 0..7 {
                held.push(cl.open_kap().unwrap_or_else(|e| panic!("socket {} at {host}: {e:?}", held.len())));
            }
            clients.push(cl);
        }
        // each alias: its login's kept connection (signed in by the login) and 7 sockets. A request on each kept
        // connection now, so the port's 10 s idle close does not free one while the third tries.
        for cl in &clients {
            cl.op("host.status", json!({})).expect("the kept connection");
        }
        let third = Client::new(l.target(&aliases[2]), &l.pin);
        // a login at the cap still gets its session; the connection stays unsigned and its next request is the 17th
        third.login("owner", &l.password).expect("a login at the connection cap gets its session");
        let t = Instant::now();
        let e = third.op("host.status", json!({})).expect_err("a 17th connection of one login signed in");
        let took = t.elapsed();
        assert_eq!(port_code(&e).as_deref(), Some("full"), "{e:?}");
        assert!(took >= Duration::from_millis(3500), "full was said after {took:?}, before its retries");
        held.pop();
        std::thread::sleep(Duration::from_millis(300));
        third.op("host.status", json!({})).expect("an op once a place came free");
        format!("16 held; the 17th's login got its session, its op said full after {:.1} s of retries; through once one closed", took.as_secs_f64())
    });

    cases.case("busy-retried-then-said", || {
        let owner = l.owner();
        let mut k = owner.open_kap().expect("open_kap");
        for id in 1..=64u64 {
            kap_send(&mut k, json!({"t": "req", "id": id, "op": "slow", "args": {"ms": 9000}}));
        }
        kap_send(&mut k, json!({"t": "req", "id": 65, "op": "ping", "args": {}}));
        let r = kap_until(&mut k, Duration::from_secs(5), |v| v["t"] == "res" && v["id"] == 65);
        assert_eq!(r["code"], "busy", "the 65th op: {r}");
        // over HTTP: busy keeps the connection and is sent again on it, then stands
        let other = l.owner_at("localhost");
        let t = Instant::now();
        let e = other.op("ping", json!({})).expect_err("an op past 64 in flight went through");
        assert_eq!(port_code(&e).as_deref(), Some("busy"), "{e:?}");
        let http_took = t.elapsed();
        assert!(http_took >= Duration::from_millis(1800), "busy said after {http_took:?}, before its retries");
        // the hub's WebSocket (AdminClient): the same, on its socket
        let hub = AdminClient::connect_control(&other, "cp-live").expect("connect_control");
        let t = Instant::now();
        let e = hub.call("ping", Map::new()).expect_err("a hub op past 64 in flight went through");
        assert_eq!(e.code, ErrorCode::Busy, "{e:?}");
        let ws_took = t.elapsed();
        let mut done = 0;
        while done < 64 {
            let v = kap_until(&mut k, Duration::from_secs(30), |v| v["t"] == "res");
            assert_eq!(v["ok"], true, "{v}");
            done += 1;
        }
        hub.call("ping", Map::new()).expect("the hub's op once the 64 ended");
        other.op("ping", json!({})).expect("an op once the 64 ended");
        format!("the socket's 65th: busy; HTTP said busy after {:.1} s, the hub after {:.1} s; through after", http_took.as_secs_f64(), ws_took.as_secs_f64())
    });

    cases.case("removed-login-asked-again", || {
        let owner = l.owner();
        let pw = "cp-live helper password 7";
        let v = kiln_manage::control::scram::new_verifier(pw).unwrap();
        let _ = owner.op("host.user_remove", json!({"name": "helper"}));
        owner.op("host.user_add", json!({"name": "helper", "role": "operator", "verifier": v})).expect("user_add");
        let helper = Client::new(l.target("127.0.0.1"), &l.pin);
        helper.login("helper", pw).expect("helper login");
        helper.op("host.status", json!({})).expect("helper op");
        owner.op("host.user_remove", json!({"name": "helper"})).expect("user_remove");
        let e = helper.op("host.status", json!({})).expect_err("a removed login's op");
        assert!(client::session_gone(&e), "not session_gone (the launcher asks for the password on that): {e:?}");
        let again = helper.login("helper", pw).expect_err("a removed login signs in");
        assert_eq!(again.code, ErrorCode::AuthFailed, "{again:?}");
        format!("signed out ({}), then its sign-in refused", e.message)
    });

    cases.case("restart-through-the-relay", || {
        let owner = l.owner();
        let before = stub_lines(&l, "starts.jsonl").len();
        task_done(&owner, "host.restart", json!({"seconds": 1}), Duration::from_secs(120));
        wait_state(&owner, "running", Duration::from_secs(60));
        let starts = stub_lines(&l, "starts.jsonl");
        assert_eq!(starts.len(), before + 1, "the game started again once");
        let ops = stub_lines(&l, "ops.jsonl");
        let sr = ops.iter().rev().find(|o| o["op"] == "server_restart").expect("server_restart reached the game");
        assert_eq!(sr["args"]["by"], "owner (control port)", "{sr}");
        let stops = stub_lines(&l, "stops.jsonl");
        assert_eq!(stops.last().map(|s| s["code"].clone()), Some(json!(75)), "{stops:?}");
        "server_restart relayed (by owner (control port)), the game exited 75 and the manager started it again".to_string()
    });

    cases.case("mods-change-sticks", || {
        let owner = l.owner();
        let list = mods(&owner);
        let alpha = unit_of(&list, "alpha").unwrap_or_else(|| panic!("alpha in {list:?}"));
        let beta = unit_of(&list, "beta").unwrap_or_else(|| panic!("beta in {list:?}"));
        assert_eq!(alpha["origin"], "folder", "{alpha}");
        assert_eq!(alpha["changeable"], true, "{alpha}");
        owner.op("host.mods_remove", with_yes(json!({"unit": alpha["unit"]}))).expect("mods_remove");
        owner.op("host.mods_set_enabled", with_yes(json!({"unit": beta["unit"], "on": false}))).expect("mods_set_enabled off");
        let removed = walk(&data.join("mods/.kiln-removed"));
        assert!(removed.iter().any(|p| p.ends_with("alpha.kiln")), "{removed:?}");
        let disabled = walk(&data.join("mods/.kiln-disabled"));
        assert!(disabled.iter().any(|p| p.ends_with("beta.kiln")), "{disabled:?}");
        assert!(!data.join("mods/alpha.kiln").exists() && !data.join("mods/beta.kiln").exists());
        docker_ok(&["restart", "-t", "60", &c]);
        port_up(&l, Duration::from_secs(120));
        let owner = l.owner();
        wait_state(&owner, "running", Duration::from_secs(90));
        let after = mods(&owner);
        assert!(unit_of(&after, "alpha").is_none(), "alpha came back after a restart: {after:?}");
        let b = unit_of(&after, "beta").unwrap_or_else(|| panic!("beta listed (off) in {after:?}"));
        assert_eq!(b["enabled"], false, "{b}");
        assert!(!walk(&data.join("server/kiln/mods")).iter().any(|p| p.ends_with("alpha.kiln") || p.ends_with("beta.kiln")), "a copy came back");
        // back: put back and on, and a new one uploaded
        let rem = owner.op("host.mods_removed", json!({})).expect("mods_removed");
        let name = rem["removed"].as_array().and_then(|a| a.iter().find(|r| r["name"].as_str().is_some_and(|n| n.contains("alpha")))).map(|r| r["name"].clone()).unwrap_or_else(|| panic!("{rem}"));
        owner.op("host.mods_put_back", json!({"name": name})).expect("put back");
        owner.op("host.mods_set_enabled", with_yes(json!({"unit": b["unit"], "on": true}))).expect("on");
        let up = owner.upload(&l.path("gamma"), &mut |_, _| {}).expect("upload");
        task_done(&owner, "host.mods_add", with_yes(json!({"upload": up.upload, "name": "gamma.kiln"})), Duration::from_secs(60));
        for n in ["alpha.kiln", "beta.kiln", "gamma.kiln"] {
            assert!(data.join("mods").join(n).is_file(), "/data/mods/{n}");
        }
        let fin = mods(&owner);
        format!("removed into .kiln-removed, off into .kiln-disabled, both still so after docker restart; put back, on, gamma added: {} units", fin.len())
    });

    cases.case("modpack-unit-refused", || {
        let owner = l.owner();
        let list = mods(&owner);
        let p = unit_of(&list, "packmod").unwrap_or_else(|| panic!("the modpack's unit in {list:?}"));
        assert_eq!(p["origin"], "modpack", "{p}");
        assert_eq!(p["changeable"], false, "{p}");
        let e = owner.op("host.mods_remove", with_yes(json!({"unit": p["unit"]}))).expect_err("a modpack unit removed");
        assert_eq!(e.detail.as_ref().and_then(|d| d.get("why")).and_then(|w| w.as_str()), Some("modpack"), "{e:?}");
        format!("listed as modpack, not changeable; remove refused ({})", e.message)
    });

    cases.case("backup-create-and-restore", || {
        let owner = l.owner();
        let marker = data.join("server/savegame/cp-live-marker.txt");
        std::fs::create_dir_all(marker.parent().unwrap()).unwrap();
        std::fs::write(&marker, "before").unwrap();
        let t = task_done(&owner, "host.backup_create", json!({"reason": "cp-live"}), Duration::from_secs(120));
        let name = t["result"]["backup"]["name"].as_str().map(str::to_string).unwrap_or_else(|| {
            let b = owner.op("host.backups", json!({})).unwrap();
            b["backups"][0]["name"].as_str().unwrap().to_string()
        });
        let listed = owner.op("host.backups", json!({})).unwrap();
        assert!(listed["backups"].as_array().unwrap().iter().any(|b| b["name"] == name.as_str()), "{listed}");
        std::fs::write(&marker, "after").unwrap();
        task_done(&owner, "host.backup_restore", json!({"name": name, "seconds": 0}), Duration::from_secs(240));
        wait_state(&owner, "running", Duration::from_secs(90));
        assert_eq!(std::fs::read_to_string(&marker).unwrap(), "before", "the restore brought the save back");
        let n = owner.op("host.backups", json!({})).unwrap()["backups"].as_array().unwrap().len();
        format!("{name} made and restored (safety backup, stop, restore, start); {n} backups listed")
    });

    cases.case("pin-survives-docker-restart", || {
        let before = docker_ok(&["logs", &c]).matches("Certificate pin:").count();
        docker_ok(&["restart", "-t", "60", &c]);
        port_up(&l, Duration::from_secs(120));
        let p = client::probe(&l.target("127.0.0.1"), Some(&l.pin)).expect("probe");
        assert_eq!(p.pin, l.pin);
        assert!(p.changed.is_none());
        // the logs once the new banner is in them (the manager prints it a moment after the port answers)
        let logs = wait_for("the banner again", Duration::from_secs(60), || {
            let logs = docker_ok(&["logs", &c]);
            (logs.matches("Certificate pin:").count() > before).then_some(logs)
        });
        assert_eq!(logs.matches(l.password.as_str()).count(), 1, "the password was shown again");
        l.owner();
        "same pin after docker restart; the password not shown again; the owner signs in with it".to_string()
    });

    cases.case("stop-holds-across-docker-restart", || {
        let owner = l.owner();
        wait_state(&owner, "running", Duration::from_secs(90));
        task_done(&owner, "host.stop", json!({"seconds": 0}), Duration::from_secs(120));
        wait_state(&owner, "held", Duration::from_secs(30));
        let starts = stub_lines(&l, "starts.jsonl").len();
        docker_ok(&["restart", "-t", "60", &c]);
        port_up(&l, Duration::from_secs(120));
        let owner = l.owner();
        let s = status(&owner);
        assert_eq!(s["state"], "held", "{s}");
        assert_eq!(s["heldBy"], "owner (control port)", "{s}");
        let h = wait_for("healthy while held", Duration::from_secs(60), || (health(&c) == "healthy").then_some(()));
        let _ = h;
        std::thread::sleep(Duration::from_secs(3));
        assert_eq!(stub_lines(&l, "starts.jsonl").len(), starts, "the game started while held");
        // kiln-cmd stop holds too (the manager, not a bare kilnctl stop that RESTART_ON_EXIT undoes)
        task_done(&owner, "host.start", json!({}), Duration::from_secs(120));
        wait_state(&owner, "running", Duration::from_secs(60));
        let uid = l.n("uid").to_string();
        docker_ok(&["exec", "-u", &uid, &c, "kiln-cmd", "stop"]);
        wait_state(&owner, "held", Duration::from_secs(60));
        let n = stub_lines(&l, "starts.jsonl").len();
        std::thread::sleep(Duration::from_secs(8));
        assert_eq!(stub_lines(&l, "starts.jsonl").len(), n, "kiln-cmd stop was undone");
        docker_ok(&["exec", "-u", &uid, &c, "kiln-cmd", "start"]);
        wait_state(&owner, "running", Duration::from_secs(60));
        format!("held by owner across docker restart, health {}, no start while held; kiln-cmd stop holds, kiln-cmd start clears", "healthy")
    });

    cases.case("update-restarts-the-daemon", || {
        let banners = || docker_ok(&["logs", &c]).matches("Certificate pin:").count();
        let before = banners();
        let owner = l.owner();
        // from a running game, whatever the case before left (an update keeps a hold, and the game stays stopped)
        if status(&owner)["state"] != "running" {
            task_done(&owner, "host.start", json!({}), Duration::from_secs(120));
            wait_state(&owner, "running", Duration::from_secs(60));
        }
        let started = owner.op("host.update", json!({})).expect("host.update");
        let task_id = started["task"].as_str().unwrap_or_else(|| panic!("{started}")).to_string();
        // the manager restarts the daemon after the update's answer (kilnctl was replaced): the task ends on the daemon
        // that ran it first (the launcher follows it to its end), then the sessions go with that daemon and the poll
        // signs in again. A failed update also starts the game again and restarts the daemon: only the task tells.
        let mut task_end: Option<Value> = None;
        let mut seen: Vec<String> = Vec::new();
        let mut note = |s: String| {
            if seen.last() != Some(&s) {
                seen.push(s);
            }
        };
        let mut cl = Some(owner);
        let mut signed_out = false;
        let deadline = Instant::now() + Duration::from_secs(600);
        loop {
            assert!(Instant::now() < deadline, "the update did not end with a restarted daemon and a running game: {seen:?}");
            match cl.as_ref().and_then(|c| c.op("host.status", json!({})).ok()) {
                Some(s) => {
                    let stage = s["stage"].as_str().or(s["task"]["stage"].as_str()).unwrap_or("").to_string();
                    note(format!("{}{}", s["state"].as_str().unwrap_or("?"), if stage.is_empty() { String::new() } else { format!("/{stage}") }));
                    if task_end.is_none() && !signed_out {
                        let t = cl.as_ref().and_then(|c| c.op("host.task_get", json!({"id": task_id})).ok());
                        if let Some(t) = t.filter(|t| t["state"] != "running") {
                            note(format!("task {}", t["state"].as_str().unwrap_or("?")));
                            task_end = Some(t);
                        }
                    }
                    // the manager prints the new daemon's banner a moment after the daemon answers: look again
                    if signed_out && s["state"] == "running" && banners() > before {
                        break;
                    }
                }
                None => {
                    note("(signed out: the daemon restarted)".into());
                    signed_out = true;
                    cl = try_owner(&l);
                }
            }
            std::thread::sleep(Duration::from_millis(250));
        }
        // the update phase wraps its stop (stopping/stop) and its steps (updating/backup, updating/kiln, ...)
        assert!(seen.iter().any(|s| s.starts_with("updating") || s == "stopping/stop"), "never saw the update under way: {seen:?}");
        let end = task_end.unwrap_or_else(|| panic!("the update's task did not end before its daemon restarted: {seen:?}"));
        assert_eq!(end["state"], "done", "the update's task: {end}");
        let mlog = std::fs::read_to_string(data.join("state/logs/manager.log")).unwrap_or_default();
        format!("states seen {seen:?}; the daemon restarted (banner {before} -> {}); manager.log {} lines", banners(), mlog.lines().count())
    });

    cases.case("read-only-mods-refused", || {
        container_sh(&l, "ro-mods");
        port_up(&l, Duration::from_secs(120));
        let owner = l.owner();
        let list = mods(&owner);
        let a = unit_of(&list, "alpha").unwrap_or_else(|| panic!("alpha in {list:?}"));
        assert_eq!(a["changeable"], false, "{a}");
        assert_eq!(a["why"], "host-folder-read-only", "{a}");
        let e = owner.op("host.mods_remove", with_yes(json!({"unit": a["unit"]}))).expect_err("a remove in a read-only /data/mods");
        assert_eq!(e.detail.as_ref().and_then(|d| d.get("why")).and_then(|w| w.as_str()), Some("host-folder-read-only"), "{e:?}");
        let up = owner.upload(&l.path("delta"), &mut |_, _| {}).expect("upload");
        let t = task(&owner, "host.mods_add", with_yes(json!({"upload": up.upload, "name": "delta.kiln"})), Duration::from_secs(60));
        assert_eq!(t["state"], "failed", "{t}");
        assert!(t.to_string().contains("host-folder-read-only"), "{t}");
        format!("folder units not changeable (host-folder-read-only); remove and add refused")
    });

    cases.finish();
}

fn try_owner(l: &Live) -> Option<Client> {
    let c = Client::new(l.target("127.0.0.1"), &l.pin);
    c.login_kept("owner", &l.password).ok().map(|_| c)
}

fn walk(dir: &Path) -> Vec<String> {
    let mut out = Vec::new();
    let Ok(rd) = std::fs::read_dir(dir) else { return out };
    for e in rd.flatten() {
        let p = e.path();
        if p.is_dir() {
            out.extend(walk(&p));
        } else {
            out.push(p.to_string_lossy().to_string());
        }
    }
    out
}

// ------------------------------------------------------------------------------------------------- the lab

#[test]
fn lab_end_to_end() {
    let Some(l) = Live::load("lab") else {
        eprintln!("KILN_CONTROL_LIVE (mode lab) not set: skipped (tools/control-live/lab.sh runs it)");
        return;
    };
    let dir = l.path("labDir");
    let prefix = l.path("prefix");
    let q = l.n("queryPort");
    let mut cases = Cases::default();

    cases.case("link-kilnctl-host", || {
        let p = client::probe(&l.target("127.0.0.1"), None).expect("probe");
        assert_eq!(p.pin, l.pin, "the probe's pin is the one kilnctl control enable printed");
        let owner = l.owner();
        let s = status(&owner);
        assert_eq!(s["kind"], "kilnctl", "{s}");
        format!("pin as printed; host.status kind kilnctl, state {}", s["state"])
    });

    cases.case("start-real-server", || {
        let owner = l.owner();
        let t = Instant::now();
        task_done(&owner, "host.start", json!({}), Duration::from_secs(400));
        wait_state(&owner, "running", Duration::from_secs(400));
        // running is the process; up is the world loaded and Kiln.Admin answering (Wine and a world take minutes)
        let s = wait_for("the game up", Duration::from_secs(600), || {
            let s = status(&owner);
            (s["game"]["up"] == true).then_some(s)
        });
        format!("host.start through kilnctl's unit; running, game up after {:.0} s (build {}, kiln {})", t.elapsed().as_secs_f64(), s["game"]["build"], s["game"]["kiln"])
    });

    cases.case("kap-port-off-the-control-port", || {
        let adm = kiln_manage::admin::discover::live_admin_dir_in(&dir, Some(&prefix));
        let ep = kiln_manage::admin::discover::endpoint_at(&adm).expect("endpoint.json").expect("an endpoint");
        assert_eq!(ep.port as u64, q + 1000, "Kiln.Admin's KAP port");
        let klog = std::fs::read_to_string(dir.join("kiln/logs/kiln.log")).unwrap_or_default();
        let line = format!("KAP/1 leaves port {q} to the control port");
        assert!(klog.contains(&line), "kiln.log has no '{line}'");
        format!("KAP/1 on {} (query {q} + 1000); kiln.log: '{line}'", ep.port)
    });

    cases.case("admin-ops-relayed", || {
        let owner = l.owner();
        let mut k = owner.open_kap().expect("open_kap");
        for op in ["players", "admin_info", "server_restart", "host.status"] {
            assert!(k.ready.ops.iter().any(|o| o == op), "{op} not in ready.ops ({} ops)", k.ready.ops.len());
        }
        let info = owner.op("admin_info", json!({})).expect("admin_info");
        let players = owner.op("players", json!({})).expect("players");
        kap_send(&mut k, json!({"t": "sub", "id": 1, "topic": "state"}));
        let sub = kap_until(&mut k, Duration::from_secs(15), |v| v["t"] == "res" && v["id"] == 1);
        assert_eq!(sub["ok"], true, "{sub}");
        let push = kap_until(&mut k, Duration::from_secs(30), |v| v["t"] == "push" && v["topic"] == "state");
        owner.op("broadcast", json!({"text": "cp-live: hello through the control port"})).expect("broadcast");
        format!("{} relayed ops; admin_info {}; players {}; state push {}", k.ready.ops.len(), short(&info), short(&players), short(&push["data"]))
    });

    cases.case("server-restart-through-the-port", || {
        let owner = l.owner();
        let adm = kiln_manage::admin::discover::live_admin_dir_in(&dir, Some(&prefix));
        // the endpoint's start time, not its pid: a Windows pid under Wine is small and comes back the same
        let started0 = kiln_manage::admin::discover::endpoint_at(&adm).ok().flatten().map(|e| e.started);
        let mut k = owner.open_kap().expect("open_kap");
        let t = task_done(&owner, "host.restart", json!({"seconds": 10, "message": "cp-live restart"}), Duration::from_secs(600));
        // the game went down under the socket: the daemon says so and closes (the launcher reconnects)
        let bye = kap_until(&mut k, Duration::from_secs(5), |v| v["t"] == "bye").clone();
        assert_eq!(bye["reason"], "game_down", "{bye}");
        wait_state(&owner, "running", Duration::from_secs(400));
        let started1 = wait_for("a new endpoint", Duration::from_secs(600), || {
            let adm = kiln_manage::admin::discover::live_admin_dir_in(&dir, Some(&prefix));
            kiln_manage::admin::discover::endpoint_at(&adm).ok().flatten().map(|e| e.started).filter(|s| Some(s) != started0.as_ref())
        });
        let rlog = std::fs::read_to_string(l.path("unitLog")).unwrap_or_default();
        assert!(rlog.contains("exited 75"), "kilnctl run did not exit 75: {rlog}");
        format!("server_restart relayed, kilnctl run exited 75 and the unit started it again (Kiln.Admin started {} -> {started1}); task {}", started0.as_deref().unwrap_or("?"), short(&t["result"]))
    });

    cases.case("stop-holds", || {
        let owner = l.owner();
        task_done(&owner, "host.stop", json!({"seconds": 0}), Duration::from_secs(300));
        wait_state(&owner, "held", Duration::from_secs(60));
        let s = status(&owner);
        assert_eq!(s["heldBy"], "owner (control port)", "{s}");
        "host.stop through the unit; held by owner".to_string()
    });

    cases.finish();
}

fn short(v: &Value) -> String {
    let s = v.to_string();
    if s.chars().count() > 160 { format!("{}...", s.chars().take(160).collect::<String>()) } else { s }
}
