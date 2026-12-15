// SPDX-License-Identifier: MIT
//! `kiln mcp --http`: Streamable HTTP with an SSE stream per POST, the knowledge tools only (no project tool is listed
//! or runs), the health endpoint, CORS, the body cap, the rate limit, the Host check, the bundle download and the
//! reload of a changed bundle file. A plain HTTP/1.1 client over a TCP socket; the server runs as a child process.

mod mcp_common;

use mcp_common::{Scratch, fixture, kiln, zip_fixture};
use serde_json::{Value, json};
use std::io::{BufRead, BufReader, Read, Write};
use std::net::TcpStream;
use std::path::Path;
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

struct Server {
    child: Child,
    addr: String,
}

impl Drop for Server {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

#[allow(clippy::zombie_processes)] // Server::drop kills and waits
fn start(data: &Path, extra: &[&str], scratch: &Scratch) -> Server {
    let mut child = Command::new(kiln())
        .args(["mcp", "--http", "127.0.0.1:0", "--data"])
        .arg(data)
        .args(extra)
        .env("KILN_DATA_DIR", scratch.0.join("data"))
        .env("KILN_MCP_RELOAD_SECS", "1")
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .spawn()
        .expect("kiln mcp --http starts");
    let stderr = child.stderr.take().unwrap();
    let (tx, rx) = std::sync::mpsc::channel();
    std::thread::spawn(move || {
        for line in BufReader::new(stderr).lines().map_while(Result::ok) {
            let _ = tx.send(line);
        }
    });
    let deadline = Instant::now() + Duration::from_secs(60);
    loop {
        let line = rx.recv_timeout(deadline.saturating_duration_since(Instant::now())).expect("the server says where it listens");
        if let Some(rest) = line.split("serving http://").nth(1) {
            let addr = rest.split('/').next().unwrap().to_string();
            // keep draining stderr so the child never blocks on it
            std::thread::spawn(move || while rx.recv().is_ok() {});
            return Server { child, addr };
        }
    }
}

struct Resp {
    status: u16,
    headers: Vec<(String, String)>,
    body: String,
}

impl Resp {
    fn header(&self, name: &str) -> Option<&str> {
        self.headers.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)).map(|(_, v)| v.as_str())
    }
    /// The JSON-RPC message of an SSE body (`data: {...}`) or a JSON body.
    fn rpc(&self) -> Value {
        if self.header("content-type").is_some_and(|c| c.starts_with("text/event-stream")) {
            for line in self.body.lines() {
                if let Some(d) = line.strip_prefix("data:") {
                    let d = d.trim();
                    if let Ok(v) = serde_json::from_str::<Value>(d)
                        && (v.get("result").is_some() || v.get("error").is_some())
                    {
                        return v;
                    }
                }
            }
            panic!("no JSON-RPC message in the stream: {}", self.body);
        }
        serde_json::from_str(&self.body).unwrap_or_else(|e| panic!("{e}: {}", self.body))
    }
}

fn http(addr: &str, method: &str, path: &str, headers: &[(&str, &str)], body: &[u8]) -> Resp {
    let mut s = TcpStream::connect(addr).unwrap();
    s.set_read_timeout(Some(Duration::from_secs(30))).unwrap();
    let mut req = format!("{method} {path} HTTP/1.1\r\nConnection: close\r\nContent-Length: {}\r\n", body.len());
    if !headers.iter().any(|(k, _)| k.eq_ignore_ascii_case("host")) {
        req.push_str(&format!("Host: {addr}\r\n"));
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

fn post(addr: &str, path: &str, msg: &Value) -> Resp {
    http(addr, "POST", path, &[("Content-Type", "application/json"), ("Accept", "application/json, text/event-stream")], msg.to_string().as_bytes())
}

fn rpc(addr: &str, id: u64, method: &str, params: Value) -> Value {
    let r = post(addr, "/mcp", &json!({"jsonrpc": "2.0", "id": id, "method": method, "params": params}));
    assert_eq!(r.status, 200, "{method}: {} {}", r.status, r.body);
    r.rpc()
}

#[test]
fn http_serves_the_knowledge_tools_only() {
    let scratch = Scratch::new("http");
    let s = start(&fixture(), &[], &scratch);
    let a = s.addr.as_str();

    let h = http(a, "GET", "/mcp/health", &[], b"");
    assert_eq!(h.status, 200);
    let hv: Value = serde_json::from_str(&h.body).unwrap();
    assert_eq!(hv["bundle"], "0.2.0-dev.31.30");
    assert_eq!(hv["modApi"], "0.2.28");

    // initialize: an SSE stream that carries the answer
    let r = post(a, "/mcp", &json!({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "t", "version": "1"}}}));
    assert_eq!(r.status, 200, "{}", r.body);
    assert!(r.header("content-type").unwrap().starts_with("text/event-stream"), "{:?}", r.headers);
    assert_eq!(r.header("access-control-allow-origin"), Some("*"));
    let init = r.rpc();
    assert_eq!(init["result"]["protocolVersion"], "2025-06-18", "{init}");
    assert!(init["result"]["serverInfo"]["title"].as_str().unwrap().contains("0.2.0-dev.31.30"));
    assert!(!init["result"]["instructions"].as_str().unwrap().contains("kiln_build"));

    let list = rpc(a, 2, "tools/list", json!({}));
    let names: Vec<&str> = list["result"]["tools"].as_array().unwrap_or_else(|| panic!("{list}")).iter().map(|t| t["name"].as_str().unwrap()).collect();
    assert_eq!(names.len(), 12, "{names:?}");
    for local in ["kiln_new", "kiln_build", "kiln_lint", "kiln_test", "kiln_deploy", "kiln_reload", "kiln_refresh_metadata", "kiln_logs", "kiln_blocks", "kiln_catalog_query", "kiln_status"] {
        assert!(!names.contains(&local), "{local} must not be listed over HTTP");
        let r = rpc(a, 3, "tools/call", json!({"name": local, "arguments": {}}));
        assert!(r["error"].is_object() || r["result"]["isError"] == true, "{local} must not run over HTTP: {r}");
        assert!(r.to_string().contains("unknown tool") || r.to_string().contains("not found"), "{local}: {r}");
    }

    let r = rpc(a, 4, "tools/call", json!({"name": "kiln_api", "arguments": {"name": "ActionSpeed.SetDefault"}}));
    let text = r["result"]["content"][0]["text"].as_str().unwrap_or_else(|| panic!("{r}"));
    assert!(text.contains("static SetDefault(ActionKind kind, double multiplier) -> void"), "{text}");
    let r = rpc(a, 5, "tools/call", json!({"name": "kiln_versions", "arguments": {}}));
    assert!(r["result"]["content"][0]["text"].as_str().unwrap().contains("Releases"), "{r}");
    let r = rpc(a, 6, "resources/read", json!({"uri": "kiln://skill/SKILL.md"}));
    assert!(r["result"]["contents"][0]["text"].as_str().unwrap().contains("kiln-modding"), "{r}");

    // CORS preflight
    let p = http(a, "OPTIONS", "/mcp", &[("Origin", "https://example.org"), ("Access-Control-Request-Method", "POST")], b"");
    assert_eq!(p.status, 204);
    assert_eq!(p.header("access-control-allow-origin"), Some("*"));
    assert!(p.header("access-control-allow-headers").unwrap().contains("MCP-Protocol-Version"));
    // a browser POST with an Origin is served (public, read-only)
    let r = http(a, "POST", "/mcp", &[("Content-Type", "application/json"), ("Accept", "application/json, text/event-stream"), ("Origin", "https://example.org")],
        json!({"jsonrpc": "2.0", "id": 7, "method": "ping"}).to_string().as_bytes());
    assert_eq!(r.status, 200, "{}", r.body);

    // no standalone stream, nothing else on the path, a foreign Host refused (DNS rebinding)
    assert_eq!(http(a, "GET", "/mcp", &[("Accept", "text/event-stream")], b"").status, 405);
    assert_eq!(http(a, "GET", "/other", &[], b"").status, 404);
    let r = http(a, "POST", "/mcp", &[("Host", "evil.example"), ("Content-Type", "application/json"), ("Accept", "application/json, text/event-stream")], b"{}");
    assert_eq!(r.status, 403, "{}", r.body);
    // a bundle read from a folder has no zip to hand out
    assert_eq!(http(a, "GET", "/mcp/data.zip", &[], b"").status, 404);
}

#[test]
fn http_limits_body_and_rate() {
    let scratch = Scratch::new("http-limits");
    let s = start(&fixture(), &["--max-body", "4096", "--rate", "20"], &scratch);
    let a = s.addr.as_str();
    let big = json!({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": "kiln_validate", "arguments": {"text": "x".repeat(8000)}}});
    let r = post(a, "/mcp", &big);
    assert_eq!(r.status, 413, "{}", r.body);
    let mut limited = 0;
    let mut retry = None;
    for i in 0..40 {
        let r = post(a, "/mcp", &json!({"jsonrpc": "2.0", "id": i, "method": "ping"}));
        if r.status == 429 {
            limited += 1;
            retry = r.header("retry-after").map(str::to_string);
        }
    }
    assert!(limited >= 15, "{limited} of 40 refused");
    assert!(retry.is_some_and(|v| v.parse::<u64>().unwrap() >= 1));
    // health is never limited
    assert_eq!(http(a, "GET", "/mcp/health", &[], b"").status, 200);
}

#[test]
fn http_serves_and_reloads_a_zip_bundle() {
    let scratch = Scratch::new("http-zip");
    let zip = scratch.0.join("kiln-mcp-data.zip");
    zip_fixture(&zip, "0.2.0-dev.31.30");
    let s = start(&zip, &["--path", "/kiln/mcp"], &scratch);
    let a = s.addr.as_str();
    let d = http(a, "GET", "/kiln/mcp/data.zip", &[], b"");
    assert_eq!(d.status, 200);
    assert_eq!(d.header("content-type"), Some("application/zip"));
    let h: Value = serde_json::from_str(&http(a, "GET", "/kiln/mcp/health", &[], b"").body).unwrap();
    assert_eq!(h["bundle"], "0.2.0-dev.31.30");
    // a newer bundle in the same place is picked up without a restart
    let next = scratch.0.join("next.zip");
    zip_fixture(&next, "0.2.0-dev.31.31");
    std::thread::sleep(Duration::from_millis(1100));
    std::fs::rename(&next, &zip).unwrap();
    let deadline = Instant::now() + Duration::from_secs(20);
    loop {
        let h: Value = serde_json::from_str(&http(a, "GET", "/kiln/mcp/health", &[], b"").body).unwrap();
        if h["bundle"] == "0.2.0-dev.31.31" {
            break;
        }
        assert!(Instant::now() < deadline, "the new bundle was not loaded: {h}");
        std::thread::sleep(Duration::from_millis(300));
    }
    // a broken file keeps the old bundle
    std::fs::write(&zip, b"not a zip").unwrap();
    std::thread::sleep(Duration::from_millis(2500));
    let h: Value = serde_json::from_str(&http(a, "GET", "/kiln/mcp/health", &[], b"").body).unwrap();
    assert_eq!(h["bundle"], "0.2.0-dev.31.31");
    assert_eq!(post(a, "/mcp", &json!({"jsonrpc": "2.0", "id": 1, "method": "ping"})).status, 404, "only the configured path serves MCP");
}

#[test]
fn http_needs_a_bundle_and_never_downloads() {
    let scratch = Scratch::new("http-nodata");
    let out = Command::new(kiln()).args(["mcp", "--http", "127.0.0.1:0"]).env("KILN_DATA_DIR", scratch.0.join("data")).env_remove("KILN_MCP_DATA").stdin(Stdio::null()).output().unwrap();
    assert_eq!(out.status.code(), Some(2));
    let err = String::from_utf8_lossy(&out.stderr);
    assert!(err.contains("--http needs --data"), "{err}");
    assert!(!err.contains("downloading"), "{err}");
}
