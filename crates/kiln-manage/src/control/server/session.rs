//! Sessions and logins in flight (control-port.md section 3). A session is 32 random bytes (`kcs_<base64url>`), kept
//! in memory only, by the SHA-256 of its bearer: a daemon restart signs everyone out. It ends after 30 minutes idle or
//! 12 hours, and at logout; a user has at most 32 (the oldest goes first). A login in flight (between `start` and
//! `finish`) lives 30 s and is used once; at most 200 wait at a time.

use super::limits::LimitsConfig;
use crate::control::auth_store::b64url;
use crate::control::proto::{self, Kdf, Role};
use crate::control::scram::{self, Key};
use crate::Result;
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::net::IpAddr;
use std::sync::Mutex;
use std::time::{Duration, Instant};

#[derive(Debug, Clone)]
pub struct Session {
    pub user: String,
    pub role: Role,
    pub created: Instant,
    pub last: Instant,
    /// When it ends at the latest (unix seconds).
    pub expires_unix: i64,
}

pub struct Sessions {
    cfg: LimitsConfig,
    map: Mutex<HashMap<[u8; 32], Session>>,
}

/// The map key of a bearer.
pub fn key_of(bearer: &str) -> [u8; 32] {
    let mut k = [0u8; 32];
    k.copy_from_slice(&Sha256::digest(bearer.as_bytes()));
    k
}

impl Sessions {
    pub fn new(cfg: LimitsConfig) -> Sessions {
        Sessions { cfg, map: Mutex::new(HashMap::new()) }
    }

    /// A new session; answers its bearer (`kcs_...`) and key. The user's oldest goes when they have too many.
    pub fn create(&self, user: &str, role: Role, now: Instant) -> Result<(String, [u8; 32], Session)> {
        let bearer = format!("{}{}", proto::SESSION_PREFIX, b64url(&scram::random::<32>()?));
        let key = key_of(&bearer);
        let s = Session {
            user: user.into(),
            role,
            created: now,
            last: now,
            expires_unix: crate::util::now_unix() + self.cfg.session_max_age.as_secs() as i64,
        };
        let mut map = self.map.lock().unwrap();
        let mut mine: Vec<([u8; 32], Instant)> = map.iter().filter(|(_, v)| v.user == user).map(|(k, v)| (*k, v.created)).collect();
        if mine.len() >= self.cfg.sessions_per_user {
            mine.sort_by_key(|(_, c)| *c);
            for (k, _) in mine.iter().take(mine.len() + 1 - self.cfg.sessions_per_user) {
                map.remove(k);
            }
        }
        map.insert(key, s.clone());
        Ok((bearer, key, s))
    }

    fn live(&self, s: &Session, now: Instant) -> bool {
        now.saturating_duration_since(s.last) < self.cfg.session_idle && now.saturating_duration_since(s.created) < self.cfg.session_max_age
    }

    /// The session of a bearer, touched (its idle time starts again). An ended one is removed and `None`.
    pub fn check(&self, bearer: &str, now: Instant) -> Option<([u8; 32], Session)> {
        let key = key_of(bearer);
        let mut map = self.map.lock().unwrap();
        let s = map.get_mut(&key)?;
        if !self.live(s, now) {
            map.remove(&key);
            return None;
        }
        s.last = now;
        Some((key, s.clone()))
    }

    /// Touches a session by key (a WebSocket's traffic); `false` when it ended.
    pub fn touch(&self, key: &[u8; 32], now: Instant) -> bool {
        let mut map = self.map.lock().unwrap();
        match map.get_mut(key) {
            Some(s) if self.live(s, now) => {
                s.last = now;
                true
            }
            Some(_) => {
                map.remove(key);
                false
            }
            None => false,
        }
    }

    /// Is a session still there and live (without touching it)?
    pub fn alive(&self, key: &[u8; 32], now: Instant) -> bool {
        self.map.lock().unwrap().get(key).is_some_and(|s| self.live(s, now))
    }

    pub fn remove(&self, key: &[u8; 32]) -> bool {
        self.map.lock().unwrap().remove(key).is_some()
    }

    /// Ends a user's sessions, but `keep` (the caller's own, after changing their password).
    pub fn remove_user(&self, user: &str, keep: Option<&[u8; 32]>) {
        self.map.lock().unwrap().retain(|k, s| s.user != user || Some(k) == keep);
    }

    pub fn count(&self, user: &str) -> usize {
        self.map.lock().unwrap().values().filter(|s| s.user == user).count()
    }

    pub fn sweep(&self, now: Instant) {
        let mut map = self.map.lock().unwrap();
        let (idle, max) = (self.cfg.session_idle, self.cfg.session_max_age);
        map.retain(|_, s| now.saturating_duration_since(s.last) < idle && now.saturating_duration_since(s.created) < max);
    }
}

/// A login between `start` and `finish`. For an unknown user the keys are random: the check runs and fails the same.
pub struct Pending {
    pub user: String,
    pub cnonce: String,
    pub snonce: String,
    pub salt: Vec<u8>,
    pub kdf: Kdf,
    pub stored_key: Key,
    pub server_key: Key,
    pub role: Role,
    pub known: bool,
    pub ip: IpAddr,
    pub created: Instant,
}

pub struct PendingLogins {
    cfg: LimitsConfig,
    map: Mutex<HashMap<String, Pending>>,
}

impl PendingLogins {
    pub fn new(cfg: LimitsConfig) -> PendingLogins {
        PendingLogins { cfg, map: Mutex::new(HashMap::new()) }
    }

    /// Keeps a login; `None` when 200 already wait (after dropping the expired ones).
    pub fn insert(&self, p: Pending, now: Instant) -> Result<Option<String>> {
        let mut map = self.map.lock().unwrap();
        if map.len() >= self.cfg.pending_max {
            let ttl = self.cfg.pending_ttl;
            map.retain(|_, p| now.saturating_duration_since(p.created) < ttl);
            if map.len() >= self.cfg.pending_max {
                return Ok(None);
            }
        }
        let sid = proto::hex(&scram::random::<16>()?);
        map.insert(sid.clone(), p);
        Ok(Some(sid))
    }

    /// Takes a login (once); `None` when unknown or older than 30 s.
    pub fn take(&self, sid: &str, now: Instant) -> Option<Pending> {
        let p = self.map.lock().unwrap().remove(sid)?;
        (now.saturating_duration_since(p.created) < self.cfg.pending_ttl).then_some(p)
    }

    pub fn len(&self) -> usize {
        self.map.lock().unwrap().len()
    }

    pub fn sweep(&self, now: Instant) {
        let ttl = self.cfg.pending_ttl;
        self.map.lock().unwrap().retain(|_, p| now.saturating_duration_since(p.created) < ttl);
    }
}

/// How long until a session's idle end (for messages).
pub fn idle_left(cfg: &LimitsConfig, s: &Session, now: Instant) -> Duration {
    cfg.session_idle.saturating_sub(now.saturating_duration_since(s.last))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn idle_end_max_age_and_per_user_cap() {
        let cfg = LimitsConfig::default();
        let s = Sessions::new(cfg.clone());
        let t0 = Instant::now();
        let (bearer, key, _) = s.create("ann", Role::Operator, t0).unwrap();
        assert!(bearer.starts_with("kcs_") && bearer.len() == 4 + 43);
        // used every 20 minutes it stays, up to its maximum age
        let mut t = t0;
        for _ in 0..35 {
            t += Duration::from_secs(20 * 60);
            assert!(s.check(&bearer, t).is_some(), "{:?}", t - t0);
        }
        t += Duration::from_secs(20 * 60);
        assert!(s.check(&bearer, t).is_none(), "12 hours is the end");
        // idle 30 minutes ends it
        let (b2, k2, _) = s.create("ann", Role::Operator, t0).unwrap();
        assert!(s.touch(&k2, t0 + Duration::from_secs(29 * 60)));
        assert!(!s.alive(&k2, t0 + Duration::from_secs(60 * 60)));
        assert!(s.check(&b2, t0 + Duration::from_secs(60 * 60)).is_none());
        assert!(!s.alive(&key, t0 + Duration::from_secs(13 * 3600)));
        // at most 32 per user: the oldest goes
        let first = s.create("bob", Role::Viewer, t0).unwrap();
        for i in 1..32 {
            s.create("bob", Role::Viewer, t0 + Duration::from_millis(i)).unwrap();
        }
        assert_eq!(s.count("bob"), 32);
        assert!(s.alive(&first.1, t0 + Duration::from_secs(1)));
        s.create("bob", Role::Viewer, t0 + Duration::from_millis(40)).unwrap();
        assert_eq!(s.count("bob"), 32);
        assert!(!s.alive(&first.1, t0 + Duration::from_secs(1)), "the oldest went");
        // logout of a user but the caller's own
        let keep = s.create("bob", Role::Viewer, t0 + Duration::from_millis(50)).unwrap();
        s.remove_user("bob", Some(&keep.1));
        assert_eq!(s.count("bob"), 1);
        assert!(s.remove(&keep.1));
        assert!(s.check("kcs_unknown", t0).is_none());
    }

    #[test]
    fn pending_logins_once_and_capped() {
        let cfg = LimitsConfig { pending_max: 2, ..Default::default() };
        let p = PendingLogins::new(cfg);
        let t0 = Instant::now();
        let mk = || Pending {
            user: "u".into(), cnonce: String::new(), snonce: String::new(), salt: vec![], kdf: Kdf::default(),
            stored_key: [0; 32], server_key: [0; 32], role: Role::Viewer, known: false, ip: "127.0.0.1".parse().unwrap(), created: t0,
        };
        let a = p.insert(mk(), t0).unwrap().unwrap();
        let _b = p.insert(mk(), t0).unwrap().unwrap();
        assert!(p.insert(mk(), t0).unwrap().is_none(), "200 (here 2) wait at most");
        assert!(p.take(&a, t0).is_some());
        assert!(p.take(&a, t0).is_none(), "used once");
        assert!(p.insert(mk(), t0).unwrap().is_some());
        // older than 30 s: gone, and expired ones make room
        assert!(p.insert(mk(), t0 + Duration::from_secs(31)).unwrap().is_some());
        let c = p.insert(mk(), t0 + Duration::from_secs(31)).unwrap();
        let _ = c;
        let stale = PendingLogins::new(LimitsConfig::default());
        let s = stale.insert(mk(), t0).unwrap().unwrap();
        assert!(stale.take(&s, t0 + Duration::from_secs(30)).is_none());
    }
}
