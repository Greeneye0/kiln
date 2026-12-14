//! Sessions and logins in flight (control-port.md section 3). A session is 32 random bytes (`kcs_<base64url>`), kept
//! in memory only, by the SHA-256 of its bearer: a daemon restart signs everyone out. It ends after 30 minutes idle or
//! 12 hours, and at logout; a user has at most 32 (the oldest goes first). A login in flight (between `start` and
//! `finish`) lives 30 s, is used once and only on the TLS connection that started it; at most 200 wait at a time, 8
//! from one address and 16 from one site, an IPv4 /24 or an IPv6 /48. When 200 wait, a newcomer takes the place of
//! the oldest login of the busiest address in the site that holds the most, if that is more than its own site holds
//! (inside its own site, of an address holding more than its own); when its own site has its 16, of the busiest
//! address in it holding more than its own. So no other site, and no busier neighbour in its own, can keep an
//! address's first login out.

use super::limits::{IpKey, LimitsConfig, lock};
use crate::control::auth_store::b64url;
use crate::control::proto::{self, Kdf, Role};
use crate::control::scram::{self, Key};
use crate::Result;
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::net::IpAddr;
use std::sync::Mutex;
use std::time::{Duration, Instant};

/// Why a login could not wait for its `finish`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PendingFull {
    /// 200 wait in all.
    All,
    /// This address has 8 waiting, or its site 16 and no address in it holds more than this one; the oldest of them
    /// ends in this long.
    Address(Duration),
}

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
        let mut map = lock(&self.map);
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
        let mut map = lock(&self.map);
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
        let mut map = lock(&self.map);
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
        lock(&self.map).get(key).is_some_and(|s| self.live(s, now))
    }

    pub fn remove(&self, key: &[u8; 32]) -> bool {
        lock(&self.map).remove(key).is_some()
    }

    /// Ends a user's sessions, but `keep` (the caller's own, after changing their password).
    pub fn remove_user(&self, user: &str, keep: Option<&[u8; 32]>) {
        lock(&self.map).retain(|k, s| s.user != user || Some(k) == keep);
    }

    pub fn count(&self, user: &str) -> usize {
        lock(&self.map).values().filter(|s| s.user == user).count()
    }

    pub fn sweep(&self, now: Instant) {
        let mut map = lock(&self.map);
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
    /// The `tls-exporter` of the connection that started it: `finish` must come over the same one.
    pub cb: [u8; 32],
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

    /// `Err` when a login from `ip` would be refused ([`PendingLogins::insert`]); checked before the site's start is
    /// spent, so a refused start costs nothing.
    pub fn room(&self, ip: IpAddr, now: Instant) -> std::result::Result<(), PendingFull> {
        let map = lock(&self.map);
        self.place(&map, ip, now).map(|_| ())
    }

    /// Where a login from `ip` goes: `Ok(None)` a free place, `Ok(Some(sid))` the place of that login (it gives way),
    /// `Err` none. Expired logins are not counted.
    fn place(&self, map: &HashMap<String, Pending>, ip: IpAddr, now: Instant) -> std::result::Result<Option<String>, PendingFull> {
        let ttl = self.cfg.pending_ttl;
        let (addr, site) = (IpKey::of(ip), IpKey::site(ip));
        let live: Vec<(&String, &Pending)> = map.iter().filter(|(_, p)| now.saturating_duration_since(p.created) < ttl).collect();
        let wait = |oldest: Option<Instant>| ttl.saturating_sub(now.saturating_duration_since(oldest.unwrap_or(now)));
        let mine: Vec<Instant> = live.iter().filter(|(_, p)| IpKey::of(p.ip) == addr).map(|(_, p)| p.created).collect();
        if mine.len() >= self.cfg.pending_per_ip {
            return Err(PendingFull::Address(wait(mine.into_iter().min())));
        }
        if site != addr {
            let in_site: Vec<(&String, &Pending)> = live.iter().copied().filter(|(_, p)| IpKey::site(p.ip) == site).collect();
            if in_site.len() >= self.cfg.pending_per_site {
                // inside the site, the address holding the most gives way to one holding less
                return match busiest(&in_site, mine.len()) {
                    Some(sid) => Ok(Some(sid)),
                    None => Err(PendingFull::Address(wait(in_site.iter().map(|(_, p)| p.created).min()))),
                };
            }
        }
        if live.len() < self.cfg.pending_max {
            return Ok(None);
        }
        // per site: (logins waiting, the oldest's start)
        let mut per_site: HashMap<IpKey, (usize, Instant)> = HashMap::new();
        for (_, q) in &live {
            let e = per_site.entry(IpKey::site(q.ip)).or_insert((0, q.created));
            e.0 += 1;
            e.1 = e.1.min(q.created);
        }
        let mine_site = per_site.get(&site).map_or(0, |e| e.0);
        let top = per_site.iter().max_by_key(|(_, e)| (e.0, std::cmp::Reverse(e.1))).map(|(k, e)| (*k, e.0));
        // another site holding more gives way; else, inside this one's own site, an address holding more than its
        let (victim_site, floor) = match top {
            Some((k, n)) if k != site && n > mine_site => (k, 0),
            _ => (site, mine.len()),
        };
        let in_victim: Vec<(&String, &Pending)> = live.iter().copied().filter(|(_, q)| IpKey::site(q.ip) == victim_site).collect();
        busiest(&in_victim, floor).map(Some).ok_or(PendingFull::All)
    }

    /// Keeps a login; `Err` when its address has its 8 waiting, or its site its 16 and no address in it holds more
    /// than this one, or 200 wait and nobody holds more of them than this one's site (or, inside it, this one's
    /// address). Otherwise the login that gives way ([`PendingLogins::place`]) is dropped: its `finish` fails as an
    /// expired one would.
    pub fn insert(&self, p: Pending, now: Instant) -> Result<std::result::Result<String, PendingFull>> {
        let mut map = lock(&self.map);
        let ttl = self.cfg.pending_ttl;
        if map.len() >= self.cfg.pending_max {
            map.retain(|_, p| now.saturating_duration_since(p.created) < ttl);
        }
        match self.place(&map, p.ip, now) {
            Ok(Some(sid)) => {
                map.remove(&sid);
            }
            Ok(None) => {}
            Err(full) => return Ok(Err(full)),
        }
        let sid = proto::hex(&scram::random::<16>()?);
        map.insert(sid.clone(), p);
        Ok(Ok(sid))
    }

    /// Takes a login (once); `None` when unknown or older than 30 s.
    pub fn take(&self, sid: &str, now: Instant) -> Option<Pending> {
        let p = lock(&self.map).remove(sid)?;
        (now.saturating_duration_since(p.created) < self.cfg.pending_ttl).then_some(p)
    }

    pub fn len(&self) -> usize {
        lock(&self.map).len()
    }

    pub fn sweep(&self, now: Instant) {
        let ttl = self.cfg.pending_ttl;
        lock(&self.map).retain(|_, p| now.saturating_duration_since(p.created) < ttl);
    }
}

/// The oldest login of the address holding the most of `logins` (among equals, the one whose oldest is oldest), if
/// that is more than `floor`.
fn busiest(logins: &[(&String, &Pending)], floor: usize) -> Option<String> {
    // per address: (logins, the oldest's start, its sid)
    let mut per_addr: HashMap<IpKey, (usize, Instant, &str)> = HashMap::new();
    for (sid, q) in logins {
        let e = per_addr.entry(IpKey::of(q.ip)).or_insert((0, q.created, sid.as_str()));
        e.0 += 1;
        if q.created < e.1 {
            (e.1, e.2) = (q.created, sid.as_str());
        }
    }
    per_addr.values().max_by_key(|e| (e.0, std::cmp::Reverse(e.1))).filter(|e| e.0 > floor).map(|e| e.2.to_string())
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
        let mk = |ip: &str, created: Instant| Pending {
            user: "u".into(), cnonce: String::new(), snonce: String::new(), salt: vec![], kdf: Kdf::default(),
            stored_key: [0; 32], server_key: [0; 32], role: Role::Viewer, known: false, ip: ip.parse().unwrap(), cb: [0; 32], created,
        };
        let a = p.insert(mk("127.0.0.1", t0), t0).unwrap().unwrap();
        let t1 = t0 + Duration::from_millis(1);
        let b = p.insert(mk("127.0.0.2", t1), t1).unwrap().unwrap();
        // 200 (here 2) wait: a newcomer from a site holding none takes the oldest place
        p.insert(mk("127.0.0.3", t1), t1).unwrap().unwrap();
        assert!(p.take(&a, t1).is_none(), "the oldest went");
        // now no site holds more than the newcomer's: refused
        assert_eq!(p.insert(mk("127.0.0.3", t1), t1).unwrap(), Err(PendingFull::All), "200 (here 2) wait at most");
        assert!(p.take(&b, t1).is_some());
        assert!(p.take(&b, t1).is_none(), "used once");
        assert!(p.insert(mk("127.0.0.1", t1), t1).unwrap().is_ok());
        // older than 30 s: gone, and expired ones make room
        let t31 = t0 + Duration::from_secs(31);
        assert!(p.insert(mk("127.0.0.1", t31), t31).unwrap().is_ok());
        assert!(p.insert(mk("127.0.0.2", t31), t31).unwrap().is_ok());
        let stale = PendingLogins::new(LimitsConfig::default());
        let s = stale.insert(mk("127.0.0.1", t0), t0).unwrap().unwrap();
        assert!(stale.take(&s, t0 + Duration::from_secs(30)).is_none());
    }

    /// One address that starts logins and never finishes them holds at most 8 places (here 3), and only until they
    /// expire; other addresses still get theirs.
    #[test]
    fn one_address_cannot_fill_the_pending_logins() {
        let cfg = LimitsConfig { pending_per_ip: 3, ..Default::default() };
        let p = PendingLogins::new(cfg);
        let t0 = Instant::now();
        let mk = |ip: &str, created: Instant| Pending {
            user: "u".into(), cnonce: String::new(), snonce: String::new(), salt: vec![], kdf: Kdf::default(),
            stored_key: [0; 32], server_key: [0; 32], role: Role::Viewer, known: false, ip: ip.parse().unwrap(), cb: [0; 32], created,
        };
        for i in 0..3 {
            let t = t0 + Duration::from_secs(i);
            assert!(p.insert(mk("2001:db8::1", t), t).unwrap().is_ok());
        }
        let t3 = t0 + Duration::from_secs(3);
        // the same /64 is the same address
        assert_eq!(p.insert(mk("2001:db8::ffff", t3), t3).unwrap(), Err(PendingFull::Address(Duration::from_secs(27))));
        assert_eq!(p.room("2001:db8::2".parse().unwrap(), t3), Err(PendingFull::Address(Duration::from_secs(27))));
        assert_eq!(p.room("2001:db8:0:1::2".parse().unwrap(), t3), Ok(()));
        assert!(p.insert(mk("198.51.100.4", t3), t3).unwrap().is_ok());
        // the oldest expires: a place comes back
        let t30 = t0 + Duration::from_secs(30);
        assert_eq!(p.room("2001:db8::1".parse().unwrap(), t30), Ok(()));
    }

    fn mk(ip: &str, created: Instant) -> Pending {
        Pending {
            user: "u".into(), cnonce: String::new(), snonce: String::new(), salt: vec![], kdf: Kdf::default(),
            stored_key: [0; 32], server_key: [0; 32], role: Role::Viewer, known: false, ip: ip.parse().unwrap(), cb: [0; 32], created,
        }
    }

    /// Security review round 2: one IPv6 line rotating /64s holds 16 places in all (its /48), and when every place is
    /// taken a newcomer takes the oldest place of the site that holds the most. (Round 4: inside a full site, a fresh
    /// /64 takes its own site's oldest place, never another site's.)
    #[test]
    fn one_line_cannot_fill_the_pending_logins_and_the_busiest_site_gives_way() {
        let p = PendingLogins::new(LimitsConfig::default());
        let t0 = Instant::now();
        let ms = |n: u64| Duration::from_millis(n);
        let elsewhere = p.insert(mk("2001:db8:4::1", t0), t0).unwrap().unwrap();
        let line: Vec<String> = (0..16u64).map(|i| p.insert(mk(&format!("2001:db8:3:{i:x}::1"), t0 + ms(i + 1)), t0 + ms(i + 1)).unwrap().unwrap()).collect();
        let t = t0 + ms(20);
        p.insert(mk("2001:db8:3:ff::1", t), t).unwrap().expect("inside its own site, a busier address gives way");
        assert!(p.take(&line[0], t).is_none(), "the site's oldest went");
        for i in 0x100..0x200u64 {
            let _ = p.insert(mk(&format!("2001:db8:3:{i:x}::1"), t + ms(i)), t + ms(i)).unwrap();
        }
        assert_eq!(p.len(), 17, "the line holds 16 in all, never more");
        assert!(p.take(&elsewhere, t + ms(600)).is_some(), "another /48's login stays");

        let cfg = LimitsConfig { pending_max: 4, ..Default::default() };
        let p = PendingLogins::new(cfg);
        let busy: Vec<String> = (0..3u64).map(|i| p.insert(mk("198.51.100.1", t0 + Duration::from_millis(i)), t0).unwrap().unwrap()).collect();
        let other = p.insert(mk("198.51.100.2", t0), t0).unwrap().unwrap();
        let newcomer = p.insert(mk("203.0.113.9", t), t).unwrap().expect("the busiest site gives way");
        assert!(p.take(&busy[0], t).is_none(), "its oldest went");
        assert!(p.take(&other, t).is_some() && p.take(&newcomer, t).is_some() && p.take(&busy[2], t).is_some());
    }

    /// Security review round 4: two busy neighbours in one /24 (8 logins waiting each, the site's 16) used to keep a
    /// third address of that /24 out (429 for as long as they kept at it). Now the busiest of them gives way, and they
    /// push out each other's logins, never the newcomer's. An address holding the most of a full site still waits.
    #[test]
    fn busy_neighbours_cannot_keep_an_address_of_their_site_out() {
        let p = PendingLogins::new(LimitsConfig::default());
        let t0 = Instant::now();
        let at = |n: u64| t0 + Duration::from_millis(n);
        let a: Vec<String> = (0..8u64).map(|i| p.insert(mk("198.51.100.1", at(i)), at(i)).unwrap().unwrap()).collect();
        for i in 0..8u64 {
            p.insert(mk("198.51.100.2", at(10 + i)), at(10 + i)).unwrap().unwrap();
        }
        assert_eq!(p.room("198.51.100.1".parse().unwrap(), at(30)), Err(PendingFull::Address(Duration::from_millis(29_970))), "its own 8");
        assert_eq!(p.room("198.51.100.3".parse().unwrap(), at(30)), Ok(()));
        let me = p.insert(mk("198.51.100.3", at(30)), at(30)).unwrap().expect("a busier neighbour gives way");
        assert!(p.take(&a[0], at(31)).is_none(), "the oldest of the busiest address went");
        for i in 0..64u64 {
            let ip = if i % 2 == 0 { "198.51.100.1" } else { "198.51.100.2" };
            let _ = p.insert(mk(ip, at(40 + i)), at(40 + i)).unwrap();
        }
        assert_eq!(p.len(), 16);
        assert!(p.take(&me, at(200)).is_some(), "the newcomer's login stays");
        // a site whose addresses hold one each: the one holding as many as the busiest waits for the site's oldest
        let p = PendingLogins::new(LimitsConfig { pending_per_site: 2, ..Default::default() });
        p.insert(mk("198.51.100.1", at(0)), at(0)).unwrap().unwrap();
        p.insert(mk("198.51.100.2", at(1)), at(1)).unwrap().unwrap();
        assert_eq!(p.room("198.51.100.2".parse().unwrap(), at(2)), Err(PendingFull::Address(Duration::from_millis(29_998))));
        assert_eq!(p.room("198.51.100.3".parse().unwrap(), at(2)), Ok(()), "one holding fewer takes a place");
    }

    /// Security review round 3: an IPv4 /24 is one site. Spread one login per address over a rented block, it gives
    /// way first and never takes the place of a login from another network; inside one network, an address holding
    /// more gives way to one holding less.
    #[test]
    fn a_rented_block_cannot_evict_logins_elsewhere() {
        let cfg = LimitsConfig { pending_max: 8, ..Default::default() };
        let p = PendingLogins::new(cfg);
        let t0 = Instant::now();
        let at = |ms: u64| t0 + Duration::from_millis(ms);
        let owner = p.insert(mk("203.0.113.50", at(0)), at(0)).unwrap().unwrap();
        for i in 1..=7u64 {
            p.insert(mk(&format!("192.0.2.{i}"), at(i)), at(i)).unwrap().unwrap();
        }
        // the block's fresh addresses: each took the oldest login anywhere before (the owner's first)
        for i in 8..=200u64 {
            let _ = p.insert(mk(&format!("192.0.2.{i}"), at(i)), at(i)).unwrap();
        }
        assert!(p.take(&owner, at(300)).is_some(), "the owner's login stays");
        // inside one network: the address holding the most gives way to one holding less
        let p = PendingLogins::new(LimitsConfig { pending_max: 3, ..Default::default() });
        let busy: Vec<String> = (0..2u64).map(|i| p.insert(mk("198.51.100.1", at(i)), at(i)).unwrap().unwrap()).collect();
        let me = p.insert(mk("198.51.100.2", at(5)), at(5)).unwrap().unwrap();
        let me2 = p.insert(mk("198.51.100.2", at(6)), at(6)).unwrap().expect("198.51.100.1 holds more");
        assert!(p.take(&busy[0], at(7)).is_none() && p.take(&busy[1], at(7)).is_some());
        assert!(p.take(&me, at(7)).is_some() && p.take(&me2, at(7)).is_some());
    }
}
