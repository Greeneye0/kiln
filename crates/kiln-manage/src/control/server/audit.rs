//! `audit.jsonl` (control-port.md section 3, "Audit"): every login (ok or failed, with the address) and every op that
//! changes something, one JSON object a line: `{at, user, role, ip, op, args, ok, code, ms}`. Args are kept without
//! secrets or file contents (names and sizes stay). It rotates at 10 MB and keeps 5 files (`audit.jsonl`,
//! `audit.1.jsonl` ... `audit.4.jsonl`). `host.audit` reads it, newest last.
//!
//! Failed logins are written at most one a second (bursts of 60); the next login line written carries
//! `suppressed: n` for those left out. A flood of failures from many addresses cannot rotate the owner's history out
//! of the 50 MB (about four days of failures at that rate); ops and successful logins are always written.

use super::limits::lock;
use super::{Caller, OpError};
use serde_json::{Map, Value, json};
use std::io::{BufRead, Write};
use std::net::IpAddr;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::Duration;

pub const MAX_BYTES: u64 = 10 * 1024 * 1024;
pub const KEEP_FILES: usize = 5;
/// Failed-login lines a second, and in a burst.
pub const FAILED_LOGINS_PER_S: f64 = 1.0;
pub const FAILED_LOGINS_BURST: f64 = 60.0;

/// Argument names whose values never go into the log.
const SECRET_KEYS: &[&str] = &["verifier", "password", "token", "secret", "proof", "storedKey", "serverKey", "session", "adminToken"];
/// Parts of argument names (lower case) that mark a secret wherever they appear (`newPassword`, `apiKey`, ...).
const SECRET_PARTS: &[&str] = &["password", "passphrase", "secret", "token", "credential", "apikey", "api_key", "privatekey", "private_key", "cookie", "bearer"];
/// Argument names that carry file contents: their size stays.
const CONTENT_KEYS: &[&str] = &["text", "data", "content", "bytes", "body"];

pub struct Audit {
    path: PathBuf,
    max_bytes: u64,
    lock: Mutex<()>,
    /// Failed-login lines: (tokens, last refill, left out since the last login line).
    failed: Mutex<(f64, Option<std::time::Instant>, u64)>,
}

impl Audit {
    pub fn new(path: &Path) -> Audit {
        Audit::with_max(path, MAX_BYTES)
    }

    pub(crate) fn with_max(path: &Path, max_bytes: u64) -> Audit {
        Audit { path: path.to_path_buf(), max_bytes, lock: Mutex::new(()), failed: Mutex::new((FAILED_LOGINS_BURST, None, 0)) }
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
    /// Failed ones past their rate are counted, not written; the next login line says how many.
    pub fn login(&self, ip: IpAddr, user: &str, role: Option<super::Role>, ok: bool, code: Option<&str>) {
        let suppressed = {
            let mut f = lock(&self.failed);
            let now = std::time::Instant::now();
            if let Some(last) = f.1 {
                f.0 = (f.0 + now.saturating_duration_since(last).as_secs_f64() * FAILED_LOGINS_PER_S).min(FAILED_LOGINS_BURST);
            }
            f.1 = Some(now);
            if !ok {
                if f.0 < 1.0 {
                    f.2 += 1;
                    return;
                }
                f.0 -= 1.0;
            }
            std::mem::take(&mut f.2)
        };
        let user: String = user.chars().take(64).collect();
        let mut e = json!({"at": crate::util::now_rfc3339(), "user": user, "role": role, "ip": ip.to_string(), "op": "login", "args": {}, "ok": ok, "code": code, "ms": 0});
        if suppressed > 0 {
            e["suppressed"] = json!(suppressed);
        }
        self.write(e);
    }

    /// An op that changes something (or was refused).
    pub fn op(&self, caller: &Caller, op: &str, args: &Map<String, Value>, result: Result<(), &OpError>, took: Duration) {
        self.write(json!({
            "at": crate::util::now_rfc3339(), "user": caller.user, "role": caller.role, "ip": caller.ip.to_string(), "op": op,
            "args": scrub(args), "ok": result.is_ok(), "code": result.err().map(|e| e.code.clone()), "ms": took.as_millis() as u64,
        }));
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
}
