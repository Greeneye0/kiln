//! `audit.jsonl` (control-port.md section 3, "Audit"): every login (ok or failed, with the address) and every op that
//! changes something, one JSON object a line: `{at, user, role, ip, op, args, ok, code, ms}`. Args are kept without
//! secrets or file contents (names and sizes stay). It rotates at 10 MB and keeps 5 files (`audit.jsonl`,
//! `audit.1.jsonl` ... `audit.4.jsonl`). `host.audit` reads it, newest last.

use super::{Caller, OpError};
use serde_json::{Map, Value, json};
use std::io::Write;
use std::net::IpAddr;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::Duration;

pub const MAX_BYTES: u64 = 10 * 1024 * 1024;
pub const KEEP_FILES: usize = 5;

/// Argument names whose values never go into the log.
const SECRET_KEYS: &[&str] = &["verifier", "password", "token", "secret", "proof", "storedKey", "serverKey", "session", "adminToken"];
/// Argument names that carry file contents: their size stays.
const CONTENT_KEYS: &[&str] = &["text", "data", "content", "bytes", "body"];

pub struct Audit {
    path: PathBuf,
    max_bytes: u64,
    lock: Mutex<()>,
}

impl Audit {
    pub fn new(path: &Path) -> Audit {
        Audit { path: path.to_path_buf(), max_bytes: MAX_BYTES, lock: Mutex::new(()) }
    }

    #[cfg(test)]
    pub(crate) fn with_max(path: &Path, max_bytes: u64) -> Audit {
        Audit { path: path.to_path_buf(), max_bytes, lock: Mutex::new(()) }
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
        let _g = self.lock.lock().unwrap();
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
    pub fn login(&self, ip: IpAddr, user: &str, role: Option<super::Role>, ok: bool, code: Option<&str>) {
        let user: String = user.chars().take(64).collect();
        self.write(json!({"at": crate::util::now_rfc3339(), "user": user, "role": role, "ip": ip.to_string(), "op": "login", "args": {}, "ok": ok, "code": code, "ms": 0}));
    }

    /// An op that changes something (or was refused).
    pub fn op(&self, caller: &Caller, op: &str, args: &Map<String, Value>, result: Result<(), &OpError>, took: Duration) {
        self.write(json!({
            "at": crate::util::now_rfc3339(), "user": caller.user, "role": caller.role, "ip": caller.ip.to_string(), "op": op,
            "args": scrub(args), "ok": result.is_ok(), "code": result.err().map(|e| e.code.clone()), "ms": took.as_millis() as u64,
        }));
    }

    /// Entries at or after `since` (RFC 3339), the newest `limit`, oldest first.
    pub fn read(&self, since: Option<&str>, limit: usize) -> Vec<Value> {
        let _g = self.lock.lock().unwrap();
        let since = since.and_then(crate::util::parse_rfc3339);
        let mut out: Vec<Value> = Vec::new();
        for n in (0..KEEP_FILES).rev() {
            let Ok(text) = std::fs::read_to_string(self.rotated(n)) else { continue };
            for line in text.lines() {
                let Ok(v) = serde_json::from_str::<Value>(line) else { continue };
                if let Some(s) = since {
                    let at = v.get("at").and_then(Value::as_str).and_then(crate::util::parse_rfc3339).unwrap_or(0);
                    if at < s {
                        continue;
                    }
                }
                out.push(v);
            }
        }
        let skip = out.len().saturating_sub(limit);
        out.split_off(skip)
    }
}

/// The args without secrets or file contents: secrets become `"<secret>"`, contents `{bytes: n}`; nested objects are
/// scrubbed too.
pub fn scrub(args: &Map<String, Value>) -> Value {
    let mut out = Map::new();
    for (k, v) in args {
        let lower = k.to_ascii_lowercase();
        let nv = if SECRET_KEYS.iter().any(|s| s.eq_ignore_ascii_case(k)) || lower.contains("password") || lower.contains("secret") || lower.contains("token") {
            json!("<secret>")
        } else if CONTENT_KEYS.contains(&k.as_str()) {
            match v {
                Value::String(s) => json!({"bytes": s.len()}),
                Value::Null => Value::Null,
                other => json!({"bytes": other.to_string().len()}),
            }
        } else {
            match v {
                Value::Object(m) => scrub(m),
                other => other.clone(),
            }
        };
        out.insert(k.clone(), nv);
    }
    Value::Object(out)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::control::proto::Role;

    #[test]
    fn scrubs_secrets_and_contents() {
        let args = json!({"name": "ann", "role": "viewer", "verifier": {"salt": "00", "storedKey": "11"}, "text": "a config body",
                          "file": "kiln.json", "nested": {"password": "x", "keep": 1}, "adminToken": "t"});
        let s = scrub(args.as_object().unwrap());
        assert_eq!(s["name"], "ann");
        assert_eq!(s["verifier"], "<secret>");
        assert_eq!(s["text"], json!({"bytes": 13}));
        assert_eq!(s["file"], "kiln.json");
        assert_eq!(s["nested"]["password"], "<secret>");
        assert_eq!(s["nested"]["keep"], 1);
        assert_eq!(s["adminToken"], "<secret>");
        assert!(!s.to_string().contains("a config body"));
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
        let _ = std::fs::remove_dir_all(&d);
    }
}
