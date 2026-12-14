//! `audit.jsonl` (control-port.md section 3, "Audit"): every login (ok or failed, with the address) and every op that
//! changes something, one JSON object a line: `{at, user, role, ip, op, args, ok, code, ms}`. Args are kept without
//! secrets or file contents (names and sizes stay). It rotates at 10 MB and keeps 5 files (`audit.jsonl`,
//! `audit.1.jsonl` ... `audit.4.jsonl`). `host.audit` reads it, newest last.
//!
//! Failed logins are written at most one a second (bursts of 60); the next login line written carries
//! `suppressed: n` for those left out. A flood of failures from many addresses cannot rotate the owner's history out
//! of the 50 MB (about four days of failures at that rate).
//!
//! One caller's (a login's or a token's) refused calls and calls that did nothing (`forbidden`, `unknown_op`,
//! `game_down`, `invalid_argument`, `busy` ...) and its sign-ins are written at most one a second (bursts of 60); the next line
//! of that caller carries `unlisted: n` for those left out. Changes are always written. An args value is kept to 256
//! characters, 32 items and 8 levels, and args over 4 KiB in all are written as `{"bytes": n}`: no login, not even a
//! viewer's, can push the history out with a flood of refusals or a few huge ones. Counts not yet written go out once
//! a minute (the sweep) and at shutdown, on the last line left out.

use super::limits::lock;
use super::{Caller, OpError};
use crate::control::proto::code;
use serde_json::{Map, Value, json};
use std::collections::HashMap;
use std::io::{BufRead, Write};
use std::net::IpAddr;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, Instant};

pub const MAX_BYTES: u64 = 10 * 1024 * 1024;
pub const KEEP_FILES: usize = 5;
/// Failed-login lines a second, and in a burst.
pub const FAILED_LOGINS_PER_S: f64 = 1.0;
pub const FAILED_LOGINS_BURST: f64 = 60.0;
/// One caller's lines of refusals and of sign-ins a second, and in a burst.
pub const CALLER_LINES_PER_S: f64 = 1.0;
pub const CALLER_LINES_BURST: f64 = 60.0;
/// An args string longer than this keeps its first characters and `…`.
pub const MAX_ARG_CHARS: usize = 256;
/// Items kept of an args array, and keys of an args object.
pub const MAX_ARG_ITEMS: usize = 32;
/// Levels kept of nested args.
pub const MAX_ARG_DEPTH: usize = 8;
/// A line's args at most (as JSON, after the cuts above); larger: `{"bytes": n}`.
pub const MAX_ARGS_BYTES: usize = 4096;
/// Callers whose line rates are kept (logins and tokens are 256 each).
const CALLERS_MAX: usize = 1024;
/// Refusals of calls that changed nothing: their lines count against the caller's rate.
const NOTHING_DONE: &[&str] = &[code::FORBIDDEN, code::UNKNOWN_OP, code::GAME_DOWN, code::INVALID_ARGUMENT, code::BAD_REQUEST, code::NOT_FOUND, code::UNKNOWN_TOPIC, code::AUTH_REQUIRED, code::BUSY];

/// Argument names whose values never go into the log.
const SECRET_KEYS: &[&str] = &["verifier", "password", "token", "secret", "proof", "storedKey", "serverKey", "session", "adminToken"];
/// Parts of argument names (lower case) that mark a secret wherever they appear (`newPassword`, `apiKey`, ...).
const SECRET_PARTS: &[&str] = &["password", "passphrase", "secret", "token", "credential", "apikey", "api_key", "privatekey", "private_key", "cookie", "bearer"];
/// Argument names that carry file contents: their size stays.
const CONTENT_KEYS: &[&str] = &["text", "data", "content", "bytes", "body"];

/// A rate for audit lines: what it leaves out is counted, and the last one kept (written with the count when it is
/// flushed).
struct Lines {
    per_s: f64,
    burst: f64,
    tokens: f64,
    last: Option<Instant>,
    left_out: u64,
    last_left_out: Option<Value>,
}

impl Lines {
    fn new(per_s: f64, burst: f64) -> Lines {
        Lines { per_s, burst, tokens: burst, last: None, left_out: 0, last_left_out: None }
    }

    fn refill(&mut self, now: Instant) {
        if let Some(l) = self.last {
            self.tokens = (self.tokens + now.saturating_duration_since(l).as_secs_f64() * self.per_s).min(self.burst);
        }
        self.last = Some(now);
    }

    /// `Some(line)`: write it; `None`: left out (counted, kept as the last one left out).
    fn take(&mut self, now: Instant, line: Value) -> Option<Value> {
        self.refill(now);
        if self.tokens >= 1.0 {
            self.tokens -= 1.0;
            Some(line)
        } else {
            self.left_out = self.left_out.saturating_add(1);
            self.last_left_out = Some(line);
            None
        }
    }

    /// How many were left out since the last line written (the next line written says so).
    fn taken_count(&mut self) -> u64 {
        self.last_left_out = None;
        std::mem::take(&mut self.left_out)
    }

    /// The last line left out, saying how many others were (`field`); `None` when none was.
    fn flush(&mut self, field: &str) -> Option<Value> {
        let n = std::mem::take(&mut self.left_out);
        let mut line = self.last_left_out.take()?;
        if n > 1 {
            line[field] = json!(n - 1);
        }
        Some(line)
    }

    /// Full again and nothing left out: it behaves as a new one.
    fn idle(&mut self, now: Instant) -> bool {
        self.refill(now);
        self.left_out == 0 && self.tokens >= self.burst
    }
}

pub struct Audit {
    path: PathBuf,
    max_bytes: u64,
    lock: Mutex<()>,
    /// Failed-login lines (any address, any name).
    failed: Mutex<Lines>,
    /// Each caller's ([`Caller::principal`]) lines of refusals and of sign-ins.
    callers: Mutex<HashMap<String, Lines>>,
}

impl Audit {
    pub fn new(path: &Path) -> Audit {
        Audit::with_max(path, MAX_BYTES)
    }

    pub(crate) fn with_max(path: &Path, max_bytes: u64) -> Audit {
        Audit {
            path: path.to_path_buf(),
            max_bytes,
            lock: Mutex::new(()),
            failed: Mutex::new(Lines::new(FAILED_LOGINS_PER_S, FAILED_LOGINS_BURST)),
            callers: Mutex::new(HashMap::new()),
        }
    }

    /// `who`'s rate (made when missing; the table stays bounded).
    fn caller<'a>(map: &'a mut HashMap<String, Lines>, who: &str, now: Instant) -> &'a mut Lines {
        if map.len() >= CALLERS_MAX && !map.contains_key(who) {
            map.retain(|_, l| !l.idle(now));
            if map.len() >= CALLERS_MAX {
                // still full of recent floods (more callers than logins and tokens can be): their counts start again
                map.clear();
            }
        }
        map.entry(who.to_string()).or_insert_with(|| Lines::new(CALLER_LINES_PER_S, CALLER_LINES_BURST))
    }

    /// Writes the counts not written yet (the sweep, once a minute, and at shutdown): for each rate that left lines
    /// out, the last of them, with `suppressed` (failed logins) or `unlisted` (a caller's) saying how many others.
    pub fn flush(&self) {
        let now = Instant::now();
        let mut out = Vec::new();
        out.extend(lock(&self.failed).flush("suppressed"));
        {
            let mut callers = lock(&self.callers);
            out.extend(callers.values_mut().filter_map(|l| l.flush("unlisted")));
            callers.retain(|_, l| !l.idle(now));
        }
        for line in out {
            self.write(line);
        }
    }

    fn rotated(&self, n: usize) -> PathBuf {
        if n == 0 {
            return self.path.clone();
        }
        let stem = self.path.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_else(|| "audit".into());
        self.path.with_file_name(format!("{stem}.{n}.jsonl"))
    }

    /// Appends one entry (best effort: an audit write that fails never fails the op).
    pub fn write(&self, entry: Value) {
        let _g = lock(&self.lock);
        let mut line = entry.to_string();
        line.push('\n');
        if std::fs::metadata(&self.path).map(|m| m.len() + line.len() as u64 > self.max_bytes).unwrap_or(false) {
            for n in (1..KEEP_FILES).rev() {
                let _ = std::fs::rename(self.rotated(n - 1), self.rotated(n));
            }
        }
        let mut open = std::fs::OpenOptions::new();
        open.create(true).append(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            open.mode(0o600);
        }
        if let Ok(mut f) = open.open(&self.path) {
            let _ = f.write_all(line.as_bytes());
        }
    }

    /// A login, ok or failed. The name is cut to 64 characters (a password typed into the name field stays short).
    /// Failed ones past their rate are counted, not written; the next login line says how many (`suppressed`). A
    /// login's own sign-ins past its rate are counted too (`unlisted` on its next line).
    pub fn login(&self, ip: IpAddr, user: &str, role: Option<super::Role>, ok: bool, code: Option<&str>) {
        let now = Instant::now();
        let user: String = user.chars().take(64).collect();
        let mut e = json!({"at": crate::util::now_rfc3339(), "user": user, "role": role, "ip": ip.to_string(), "op": "login", "args": {}, "ok": ok, "code": code, "ms": 0});
        if ok {
            let mut callers = lock(&self.callers);
            let l = Self::caller(&mut callers, &user, now);
            let Some(line) = l.take(now, e) else { return };
            e = line;
            let n = l.taken_count();
            if n > 0 {
                e["unlisted"] = json!(n);
            }
        }
        {
            let mut f = lock(&self.failed);
            if ok {
                f.refill(now);
            } else {
                let Some(line) = f.take(now, e) else { return };
                e = line;
            }
            let n = f.taken_count();
            if n > 0 {
                e["suppressed"] = json!(n);
            }
        }
        self.write(e);
    }

    /// An op that changes something (or was refused). A refusal of a call that did nothing counts against the
    /// caller's rate; a change is always written. Args are scrubbed and cut ([`args_for_log`]).
    pub fn op(&self, caller: &Caller, op: &str, args: &Map<String, Value>, result: Result<(), &OpError>, took: Duration) {
        let now = Instant::now();
        let code: Option<String> = result.err().map(|e| e.code.chars().take(64).collect());
        let mut e = json!({
            "at": crate::util::now_rfc3339(), "user": caller.user, "role": caller.role, "ip": caller.ip.to_string(), "op": op,
            "args": args_for_log(args), "ok": result.is_ok(), "code": code, "ms": took.as_millis() as u64,
        });
        let nothing_done = result.err().is_some_and(|err| NOTHING_DONE.contains(&err.code.as_str()));
        {
            let mut callers = lock(&self.callers);
            let l = Self::caller(&mut callers, &caller.principal(), now);
            if nothing_done {
                let Some(line) = l.take(now, e) else { return };
                e = line;
            }
            let n = l.taken_count();
            if n > 0 {
                e["unlisted"] = json!(n);
            }
        }
        self.write(e);
    }

    /// Entries at or after `since` (RFC 3339), the newest `limit`, oldest first. Reads line by line and keeps only
    /// `limit` entries, so the 50 MB of a full log never sit in memory at once.
    pub fn read(&self, since: Option<&str>, limit: usize) -> Vec<Value> {
        let _g = lock(&self.lock);
        let since = since.and_then(crate::util::parse_rfc3339);
        let mut out: std::collections::VecDeque<Value> = std::collections::VecDeque::with_capacity(limit.min(5000));
        for n in (0..KEEP_FILES).rev() {
            let Ok(f) = std::fs::File::open(self.rotated(n)) else { continue };
            for line in std::io::BufReader::new(f).lines() {
                let Ok(line) = line else { break };
                let Ok(v) = serde_json::from_str::<Value>(&line) else { continue };
                if let Some(s) = since {
                    let at = v.get("at").and_then(Value::as_str).and_then(crate::util::parse_rfc3339).unwrap_or(0);
                    if at < s {
                        continue;
                    }
                }
                if limit == 0 {
                    continue;
                }
                if out.len() == limit {
                    out.pop_front();
                }
                out.push_back(v);
            }
        }
        out.into()
    }
}

/// The args without secrets or file contents: secrets become `"<secret>"`, contents `{bytes: n}`; objects nested in
/// objects and arrays are scrubbed too.
pub fn scrub(args: &Map<String, Value>) -> Value {
    let mut out = Map::new();
    for (k, v) in args {
        let lower = k.to_ascii_lowercase();
        let nv = if SECRET_KEYS.iter().any(|s| s.eq_ignore_ascii_case(k)) || SECRET_PARTS.iter().any(|p| lower.contains(p)) {
            json!("<secret>")
        } else if CONTENT_KEYS.contains(&k.as_str()) {
            match v {
                Value::String(s) => json!({"bytes": s.len()}),
                Value::Null => Value::Null,
                other => json!({"bytes": other.to_string().len()}),
            }
        } else {
            scrub_value(v)
        };
        out.insert(k.clone(), nv);
    }
    Value::Object(out)
}

fn scrub_value(v: &Value) -> Value {
    match v {
        Value::Object(m) => scrub(m),
        Value::Array(a) => Value::Array(a.iter().map(scrub_value).collect()),
        other => other.clone(),
    }
}

/// The args as an audit line keeps them: [`scrub`]bed, then cut (strings to [`MAX_ARG_CHARS`], arrays and objects to
/// [`MAX_ARG_ITEMS`], [`MAX_ARG_DEPTH`] levels); still over [`MAX_ARGS_BYTES`]: `{"bytes": n}` (the scrubbed size).
pub fn args_for_log(args: &Map<String, Value>) -> Value {
    let scrubbed = scrub(args);
    let cut = cut_value(&scrubbed, 0);
    if cut.to_string().len() <= MAX_ARGS_BYTES {
        return cut;
    }
    json!({"bytes": scrubbed.to_string().len()})
}

fn cut_str(s: &str) -> String {
    if s.len() <= MAX_ARG_CHARS || s.chars().count() <= MAX_ARG_CHARS {
        return s.to_string();
    }
    let mut t: String = s.chars().take(MAX_ARG_CHARS).collect();
    t.push('…');
    t
}

fn cut_value(v: &Value, depth: usize) -> Value {
    match v {
        Value::String(s) => Value::String(cut_str(s)),
        Value::Array(_) | Value::Object(_) if depth >= MAX_ARG_DEPTH => json!("…"),
        Value::Array(a) => {
            let mut out: Vec<Value> = a.iter().take(MAX_ARG_ITEMS).map(|x| cut_value(x, depth + 1)).collect();
            if a.len() > MAX_ARG_ITEMS {
                out.push(json!(format!("… {} more", a.len() - MAX_ARG_ITEMS)));
            }
            Value::Array(out)
        }
        Value::Object(m) => {
            let mut out = Map::new();
            for (k, x) in m.iter().take(MAX_ARG_ITEMS) {
                out.insert(cut_str(k), cut_value(x, depth + 1));
            }
            if m.len() > MAX_ARG_ITEMS {
                out.insert("…".into(), json!(m.len() - MAX_ARG_ITEMS));
            }
            Value::Object(out)
        }
        other => other.clone(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::control::proto::Role;

    #[test]
    fn scrubs_secrets_and_contents() {
        let args = json!({"name": "ann", "role": "viewer", "verifier": {"salt": "00", "storedKey": "11"}, "text": "a config body",
                          "file": "kiln.json", "nested": {"password": "x", "keep": 1}, "adminToken": "t",
                          "items": [{"newPassword": "hunter22hunter22"}, {"apiKey": "k-123"}, 7], "deep": [[{"secret": "s"}]]});
        let s = scrub(args.as_object().unwrap());
        assert_eq!(s["name"], "ann");
        assert_eq!(s["verifier"], "<secret>");
        assert_eq!(s["text"], json!({"bytes": 13}));
        assert_eq!(s["file"], "kiln.json");
        assert_eq!(s["nested"]["password"], "<secret>");
        assert_eq!(s["nested"]["keep"], 1);
        assert_eq!(s["adminToken"], "<secret>");
        assert!(!s.to_string().contains("a config body"));
        // inside arrays too
        assert_eq!(s["items"][0]["newPassword"], "<secret>");
        assert_eq!(s["items"][1]["apiKey"], "<secret>");
        assert_eq!(s["items"][2], 7);
        assert_eq!(s["deep"][0][0]["secret"], "<secret>");
        for leak in ["hunter22hunter22", "k-123"] {
            assert!(!s.to_string().contains(leak), "{leak}");
        }
    }

    #[test]
    fn rotates_and_reads_back() {
        let d = std::env::temp_dir().join(format!("km-ctl-audit-{}-{}", std::process::id(), crate::control::proto::hex(&crate::control::scram::random::<4>().unwrap())));
        std::fs::create_dir_all(&d).unwrap();
        let a = Audit::with_max(&d.join("audit.jsonl"), 600);
        let caller = Caller { user: "ann".into(), role: Role::Operator, ip: "127.0.0.1".parse().unwrap(), cred: super::super::Cred::Token("x".into()) };
        for i in 0..40 {
            let mut m = Map::new();
            m.insert("i".into(), json!(i));
            a.op(&caller, "host.stop", &m, Ok(()), Duration::from_millis(3));
        }
        a.login("127.0.0.1".parse().unwrap(), "ann", Some(Role::Operator), false, Some("auth_failed"));
        let names: Vec<String> = std::fs::read_dir(&d).unwrap().map(|e| e.unwrap().file_name().to_string_lossy().into_owned()).collect();
        assert_eq!(names.len(), KEEP_FILES, "{names:?}");
        let last = a.read(None, 3);
        assert_eq!(last.len(), 3);
        assert_eq!(last[2]["op"], "login");
        assert_eq!(last[2]["ok"], false);
        assert_eq!(last[1]["args"]["i"], 39);
        assert!(a.read(Some("2999-01-01T00:00:00Z"), 10).is_empty());
        assert!(a.read(None, 0).is_empty());
        let all = a.read(None, 5000);
        assert_eq!(all.last().unwrap()["op"], "login", "oldest first, the newest last");
        let _ = std::fs::remove_dir_all(&d);
    }

    /// Security review round 2: a flood of failed logins is written at its rate; the rest is counted on the next
    /// login line, and ops are never left out.
    #[test]
    fn failed_logins_are_written_at_a_rate() {
        let d = std::env::temp_dir().join(format!("km-ctl-audit-rate-{}-{}", std::process::id(), crate::control::proto::hex(&crate::control::scram::random::<4>().unwrap())));
        std::fs::create_dir_all(&d).unwrap();
        let a = Audit::new(&d.join("audit.jsonl"));
        let ip: IpAddr = "203.0.113.9".parse().unwrap();
        for _ in 0..1000 {
            a.login(ip, "(unknown)", None, false, Some("auth_failed"));
        }
        let caller = Caller { user: "owner".into(), role: Role::Owner, ip, cred: super::super::Cred::Token("x".into()) };
        a.op(&caller, "host.stop", &Map::new(), Ok(()), Duration::from_millis(1));
        a.login(ip, "owner", Some(Role::Owner), true, None);
        let all = a.read(None, 5000);
        assert!(all.len() < 100, "{} lines", all.len());
        assert_eq!(all.iter().filter(|e| e["op"] == "host.stop").count(), 1);
        let last = all.last().unwrap();
        assert_eq!(last["ok"], true);
        assert!(last["suppressed"].as_u64().unwrap() > 0, "the success says how many were left out");
        let written_failures = all.iter().filter(|e| e["ok"] == false).count() as u64;
        let counted: u64 = all.iter().filter_map(|e| e["suppressed"].as_u64()).sum();
        assert_eq!(counted + written_failures, 1000, "every failure is written or counted");
        let _ = std::fs::remove_dir_all(&d);
    }

    /// Security review round 3: a viewer's refusals (here 1,000 calls with 100 KiB of args each) used to be written
    /// whole, one line each: 50 of them pushed the owner's history out. Now each line is cut, and one caller's
    /// refusals are written at a rate, the rest counted (`unlisted`) on its next line or at the next flush.
    #[test]
    fn refusals_are_written_at_a_rate_per_caller_and_lines_are_cut() {
        let d = std::env::temp_dir().join(format!("km-ctl-audit-caller-{}-{}", std::process::id(), crate::control::proto::hex(&crate::control::scram::random::<4>().unwrap())));
        std::fs::create_dir_all(&d).unwrap();
        let a = Audit::new(&d.join("audit.jsonl"));
        let ip: IpAddr = "203.0.113.10".parse().unwrap();
        let viewer = Caller { user: "watcher".into(), role: Role::Viewer, ip, cred: super::super::Cred::Session([1; 32]) };
        let other = Caller { user: "token:bot".into(), role: Role::Viewer, ip, cred: super::super::Cred::Token("t1".into()) };
        let owner = Caller { user: "owner".into(), role: Role::Owner, ip, cred: super::super::Cred::Session([2; 32]) };
        let mut big = Map::new();
        big.insert("line".into(), json!("x".repeat(100 * 1024)));
        big.insert("list".into(), json!((0..1000).collect::<Vec<_>>()));
        let refused = OpError::new(code::FORBIDDEN, "no");
        for _ in 0..1000 {
            a.op(&viewer, "host.stop", &big, Err(&refused), Duration::ZERO);
        }
        a.op(&other, "host.stop", &big, Err(&refused), Duration::ZERO);
        a.op(&owner, "host.stop", &Map::new(), Ok(()), Duration::ZERO);
        for _ in 0..100 {
            a.login(ip, "watcher", Some(Role::Viewer), true, None);
        }
        let size = std::fs::metadata(d.join("audit.jsonl")).unwrap().len();
        assert!(size < 200 * 1024, "{size} bytes");
        a.flush();
        let all = a.read(None, 5000);
        assert!(all.iter().all(|e| e.to_string().len() < 6 * 1024), "every line is cut");
        let of = |u: &str| all.iter().filter(|e| e["user"] == u).cloned().collect::<Vec<_>>();
        let (w, o) = (of("watcher"), of("owner"));
        assert!(w.len() < 100, "{} lines of the viewer", w.len());
        let unlisted: u64 = w.iter().filter_map(|e| e["unlisted"].as_u64()).sum();
        assert_eq!(w.len() as u64 + unlisted, 1100, "every refusal and sign-in is written or counted");
        assert_eq!(of("token:bot").len(), 1, "another caller's rate is its own");
        assert_eq!(o.len(), 1, "a change is always written");
        let line = &w[0]["args"];
        assert!(line["line"].as_str().unwrap().chars().count() <= MAX_ARG_CHARS + 1 && line["line"].as_str().unwrap().ends_with('…'));
        assert_eq!(line["list"].as_array().unwrap().len(), MAX_ARG_ITEMS + 1);
        // nothing left to flush: a second flush writes nothing
        let n = a.read(None, 5000).len();
        a.flush();
        assert_eq!(a.read(None, 5000).len(), n);
        let _ = std::fs::remove_dir_all(&d);
    }

    /// Failed logins left out with no login after them are written at the flush (the sweep, shutdown), not lost.
    #[test]
    fn counts_left_over_are_flushed() {
        let d = std::env::temp_dir().join(format!("km-ctl-audit-flush-{}-{}", std::process::id(), crate::control::proto::hex(&crate::control::scram::random::<4>().unwrap())));
        std::fs::create_dir_all(&d).unwrap();
        let a = Audit::new(&d.join("audit.jsonl"));
        let ip: IpAddr = "203.0.113.11".parse().unwrap();
        for _ in 0..100 {
            a.login(ip, "(unknown)", None, false, Some("auth_failed"));
        }
        let before = a.read(None, 5000).len();
        assert!((60..100).contains(&before), "{before}");
        a.flush();
        let all = a.read(None, 5000);
        assert_eq!(all.len(), before + 1, "the last one left out");
        let counted: u64 = all.iter().filter_map(|e| e["suppressed"].as_u64()).sum();
        assert_eq!(all.len() as u64 + counted, 100, "with the others before it");
        // args deeper than 8 levels, and over 4 KiB after the cuts
        let mut deep = json!("x");
        for _ in 0..20 {
            deep = json!({"d": deep});
        }
        let mut m = Map::new();
        m.insert("deep".into(), deep);
        assert!(args_for_log(&m).to_string().contains('…'));
        let mut wide = Map::new();
        for i in 0..32 {
            wide.insert(format!("k{i}"), json!("y".repeat(300)));
        }
        assert!(args_for_log(&wide)["bytes"].as_u64().unwrap() > 9000);
        let _ = std::fs::remove_dir_all(&d);
    }
}
