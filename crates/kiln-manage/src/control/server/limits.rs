//! The limits (control-port.md section 3, "Limits"): failed logins back off per address (from the 4th, 2, 4, 8 ... s,
//! at most 15 minutes; a success clears that login name's failures; no account lockout); 20 login starts a second
//! across all addresses, 2 a second (bursts of 8) and 8 waiting per address; 64 connections in all and 8 per address
//! before signing in, closed when they have not signed in within a minute; 16 per login or token after. Every check
//! takes `now`, so tests drive the clock. IPv4-mapped IPv6 addresses count as IPv4.
//!
//! IPv6 counts twice: per /64 (one host usually has a whole /64) and per /48 (a "site": one home line or one tunnel
//! has a /56 or a /48, so rotating /64s inside it buys nothing). An IPv4 address is its own site. When all 64
//! connections are taken, a newcomer takes the place of the oldest unsigned connection of the site that holds the
//! most, if that is more than the newcomer's site holds: a handful of addresses cannot keep everyone out, only
//! dozens of sites (a botnet) can. Every table keyed by an address is bounded.

use std::collections::{HashMap, VecDeque};
use std::hash::BuildHasher;
use std::net::IpAddr;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};

#[derive(Debug, Clone)]
pub struct LimitsConfig {
    /// Failures an address may have before it waits.
    pub free_failures: u32,
    /// Failures a whole IPv6 /48 may have before it waits (its /64s each still have `free_failures`).
    pub site_free_failures: u32,
    /// The first wait (doubling from there).
    pub backoff_first: Duration,
    pub backoff_max: Duration,
    pub login_starts_per_s: u32,
    /// Login starts one site (an IPv4 address, an IPv6 /48) may make a second, and in a burst: one login of one's own
    /// in a loop cannot spend the 20 a second everyone shares.
    pub site_starts_per_s: u32,
    pub site_starts_burst: u32,
    pub pending_max: usize,
    /// Logins in flight from one address (one /64): an address that starts logins and never finishes them cannot
    /// fill the 200 places or take the global start rate.
    pub pending_per_ip: usize,
    /// Logins in flight from one site (one IPv6 /48; an IPv4 address is held to `pending_per_ip`).
    pub pending_per_site: usize,
    pub pending_ttl: Duration,
    pub connections_max: usize,
    pub connections_per_ip_unauthed: usize,
    /// Signed-in connections one login (or token) may hold: one login cannot take all 64.
    pub connections_per_login: usize,
    /// TLS and the first request.
    pub first_request: Duration,
    /// A JSON request body must arrive within this (a body sent a byte at a time holds no place for long); an upload
    /// must bring at least [`UPLOAD_MIN_BYTES_PER_WINDOW`] in each such window.
    pub body_read: Duration,
    /// A connection that has not signed in within this is closed (health probes and logins take seconds).
    pub unauthed_lifetime: Duration,
    pub session_idle: Duration,
    pub session_max_age: Duration,
    pub sessions_per_user: usize,
}

/// An upload slower than this per [`LimitsConfig::body_read`] window (16 KiB a minute, about 270 bytes a second)
/// is ended: it would hold its connection and its share of the disk guard for good.
pub const UPLOAD_MIN_BYTES_PER_WINDOW: u64 = 16 * 1024;

impl Default for LimitsConfig {
    fn default() -> Self {
        LimitsConfig {
            free_failures: 3,
            site_free_failures: 12,
            backoff_first: Duration::from_secs(2),
            backoff_max: Duration::from_secs(15 * 60),
            login_starts_per_s: 20,
            site_starts_per_s: 2,
            site_starts_burst: 8,
            pending_max: 200,
            pending_per_ip: 8,
            pending_per_site: 16,
            pending_ttl: Duration::from_secs(30),
            connections_max: 64,
            connections_per_ip_unauthed: 8,
            connections_per_login: 16,
            first_request: Duration::from_secs(10),
            body_read: Duration::from_secs(60),
            unauthed_lifetime: Duration::from_secs(60),
            session_idle: Duration::from_secs(30 * 60),
            session_max_age: Duration::from_secs(12 * 3600),
            sessions_per_user: 32,
        }
    }
}

/// The key an address counts under.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum IpKey {
    V4([u8; 4]),
    /// The /64 prefix.
    V6([u8; 8]),
    /// The /48 prefix (a site).
    V6Site([u8; 6]),
}

impl IpKey {
    /// The address: an IPv4 address, an IPv6 /64.
    pub fn of(ip: IpAddr) -> IpKey {
        match ip {
            IpAddr::V4(v4) => IpKey::V4(v4.octets()),
            IpAddr::V6(v6) => match v6.to_ipv4_mapped() {
                Some(v4) => IpKey::V4(v4.octets()),
                None => {
                    let o = v6.octets();
                    let mut p = [0u8; 8];
                    p.copy_from_slice(&o[..8]);
                    IpKey::V6(p)
                }
            },
        }
    }

    /// The site: an IPv4 address, an IPv6 /48.
    pub fn site(ip: IpAddr) -> IpKey {
        match IpKey::of(ip) {
            IpKey::V6(p) => {
                let mut s = [0u8; 6];
                s.copy_from_slice(&p[..6]);
                IpKey::V6Site(s)
            }
            k => k,
        }
    }

    /// The address, and the site when that is wider (IPv6).
    pub fn levels(ip: IpAddr) -> (IpKey, Option<IpKey>) {
        let a = IpKey::of(ip);
        let s = IpKey::site(ip);
        (a, (s != a).then_some(s))
    }
}

/// A lock that a panic elsewhere did not poison for good (the tables stay usable; nothing here leaves them half
/// changed).
pub(crate) fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(PoisonError::into_inner)
}

/// The most addresses the backoff table keeps; past it the oldest go first.
pub const BACKOFF_MAX_ADDRESSES: usize = 100_000;
/// Login names an address's failures are kept apart for (a success clears its own name's); more names share one
/// count that no success clears.
const BACKOFF_NAMES: usize = 16;

#[derive(Debug, Clone)]
struct Fails {
    count: u32,
    until: Option<Instant>,
    last: Instant,
    /// (a hash of the login name, its failures): a success clears its own name's failures only, so a valid login of
    /// one's own does not reset the wait while guessing another's password.
    by_name: Vec<(u64, u32)>,
}

/// Failed logins per address, and per IPv6 site.
pub struct Backoff {
    cfg: LimitsConfig,
    map: Mutex<HashMap<IpKey, Fails>>,
    names: std::collections::hash_map::RandomState,
}

impl Backoff {
    pub fn new(cfg: LimitsConfig) -> Backoff {
        Backoff { cfg, map: Mutex::new(HashMap::new()), names: Default::default() }
    }

    fn name_hash(&self, user: &str) -> u64 {
        self.names.hash_one(user)
    }

    /// The keys a failure counts under, with the failures each may have before it waits.
    fn keys(&self, ip: IpAddr) -> impl Iterator<Item = (IpKey, u32)> {
        let (a, s) = IpKey::levels(ip);
        std::iter::once((a, self.cfg.free_failures)).chain(s.map(|s| (s, self.cfg.site_free_failures)))
    }

    /// `Err(wait)`: the address (or its site) must wait this long (429 with `Retry-After`).
    pub fn check(&self, ip: IpAddr, now: Instant) -> std::result::Result<(), Duration> {
        let map = lock(&self.map);
        let wait = self
            .keys(ip)
            .filter_map(|(k, _)| map.get(&k).and_then(|f| f.until))
            .filter(|until| *until > now)
            .map(|until| until - now)
            .max();
        match wait {
            Some(w) => Err(w),
            None => Ok(()),
        }
    }

    /// Room for one more key: an attacker with many addresses must not grow the table without end.
    fn make_room(&self, map: &mut HashMap<IpKey, Fails>, key: &IpKey, now: Instant) {
        if map.len() < BACKOFF_MAX_ADDRESSES || map.contains_key(key) {
            return;
        }
        let max = self.cfg.backoff_max;
        map.retain(|_, f| now.saturating_duration_since(f.last) < max);
        if map.len() >= BACKOFF_MAX_ADDRESSES {
            // still full of recent failures: forget the oldest tenth
            let mut lasts: Vec<Instant> = map.values().map(|f| f.last).collect();
            let cut = lasts.len() / 10;
            let (_, nth, _) = lasts.select_nth_unstable(cut);
            let nth = *nth;
            map.retain(|_, f| f.last > nth);
        }
    }

    /// One more failure for `user` (`""`: no login named); answers the wait it starts (zero while the address and its
    /// site are under their free failures).
    pub fn fail(&self, ip: IpAddr, user: &str, now: Instant) -> Duration {
        let h = self.name_hash(user);
        let mut map = lock(&self.map);
        let mut wait = Duration::ZERO;
        for (key, free) in self.keys(ip) {
            self.make_room(&mut map, &key, now);
            let f = map.entry(key).or_insert(Fails { count: 0, until: None, last: now, by_name: Vec::new() });
            f.count = f.count.saturating_add(1);
            f.last = now;
            if let Some(e) = f.by_name.iter_mut().find(|(n, _)| *n == h) {
                e.1 = e.1.saturating_add(1);
            } else if f.by_name.len() < BACKOFF_NAMES {
                f.by_name.push((h, 1));
            }
            if f.count <= free {
                continue;
            }
            let doublings = (f.count - free - 1).min(20);
            let w = self.cfg.backoff_first.saturating_mul(1 << doublings).min(self.cfg.backoff_max);
            f.until = Some(now + w);
            wait = wait.max(w);
        }
        wait
    }

    /// `user` signed in from `ip`: that name's failures from the address (and its site) are forgiven. Failures on
    /// other names stay (a login of one's own must not reset the wait for guessing someone else's password).
    pub fn success(&self, ip: IpAddr, user: &str) {
        let h = self.name_hash(user);
        let mut map = lock(&self.map);
        for (key, free) in self.keys(ip) {
            let Some(f) = map.get_mut(&key) else { continue };
            if let Some(i) = f.by_name.iter().position(|(n, _)| *n == h) {
                let (_, n) = f.by_name.remove(i);
                f.count = f.count.saturating_sub(n);
            }
            if f.count == 0 {
                map.remove(&key);
            } else if f.count <= free {
                f.until = None;
            }
        }
    }

    /// Forgets addresses whose last failure is older than the longest wait.
    pub fn sweep(&self, now: Instant) {
        let max = self.cfg.backoff_max;
        lock(&self.map).retain(|_, f| now.saturating_duration_since(f.last) < max || f.until.is_some_and(|u| u > now));
    }

    pub fn len(&self) -> usize {
        lock(&self.map).len()
    }
}

/// A token bucket: `per_s` a second, bursts of `per_s`.
pub struct Rate {
    per_s: u32,
    state: Mutex<(f64, Option<Instant>)>,
}

impl Rate {
    pub fn new(per_s: u32) -> Rate {
        Rate { per_s, state: Mutex::new((per_s as f64, None)) }
    }

    /// Takes one; `false` when the bucket is empty.
    pub fn take(&self, now: Instant) -> bool {
        let mut s = lock(&self.state);
        if let Some(last) = s.1 {
            s.0 = (s.0 + now.saturating_duration_since(last).as_secs_f64() * self.per_s as f64).min(self.per_s as f64);
        }
        s.1 = Some(now);
        if s.0 >= 1.0 {
            s.0 -= 1.0;
            true
        } else {
            false
        }
    }
}

/// The most sites [`SiteRate`] keeps; past it the full buckets go (forgetting one only grants a burst).
pub const SITE_RATE_MAX: usize = 100_000;

/// A token bucket per site (an IPv4 address, an IPv6 /48).
pub struct SiteRate {
    per_s: f64,
    burst: f64,
    map: Mutex<HashMap<IpKey, (f64, Instant)>>,
}

impl SiteRate {
    pub fn new(per_s: u32, burst: u32) -> SiteRate {
        SiteRate { per_s: f64::from(per_s.max(1)), burst: f64::from(burst.max(1)), map: Mutex::new(HashMap::new()) }
    }

    fn level(&self, e: &(f64, Instant), now: Instant) -> f64 {
        (e.0 + now.saturating_duration_since(e.1).as_secs_f64() * self.per_s).min(self.burst)
    }

    /// Takes one for `ip`'s site; `Err(wait)` when its bucket is empty.
    pub fn take(&self, ip: IpAddr, now: Instant) -> std::result::Result<(), Duration> {
        let key = IpKey::site(ip);
        let mut map = lock(&self.map);
        if map.len() >= SITE_RATE_MAX && !map.contains_key(&key) {
            self.prune(&mut map, now);
            if map.len() >= SITE_RATE_MAX {
                map.clear();
            }
        }
        let level = map.get(&key).map(|e| self.level(e, now)).unwrap_or(self.burst);
        if level >= 1.0 {
            map.insert(key, (level - 1.0, now));
            Ok(())
        } else {
            map.insert(key, (level, now));
            Err(Duration::from_secs_f64((1.0 - level) / self.per_s))
        }
    }

    /// Drops the buckets that are full again (they behave as absent ones).
    fn prune(&self, map: &mut HashMap<IpKey, (f64, Instant)>, now: Instant) {
        map.retain(|_, e| self.level(e, now) < self.burst);
    }

    pub fn sweep(&self, now: Instant) {
        let mut map = lock(&self.map);
        self.prune(&mut map, now);
    }

    pub fn len(&self) -> usize {
        lock(&self.map).len()
    }
}

/// Why a request could not sign its connection in.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SignInRefused {
    /// The login (or token) holds [`LimitsConfig::connections_per_login`] signed-in connections already.
    LoginFull,
    /// The connection was ended to make room for another (it is closing).
    Evicted,
}

/// Open connections: in all, per address until a request on the connection signs in, and per login after.
pub struct Conns {
    cfg: LimitsConfig,
    total: AtomicUsize,
    table: Mutex<ConnTable>,
}

#[derive(Default)]
struct ConnTable {
    next_id: u64,
    /// Unsigned connections per address (the per-address cap).
    per_addr: HashMap<IpKey, usize>,
    /// Unsigned connections per site, oldest first (the eviction order).
    per_site: HashMap<IpKey, VecDeque<(u64, Arc<Slot>)>>,
    /// Signed-in connections per login or token ([`super::Caller::principal`]).
    per_login: HashMap<String, usize>,
}

/// What an evicted connection hears: the flag, then a wake-up (the flag first, so a connection that starts waiting
/// later still sees it).
struct Slot {
    addr: IpKey,
    flag: std::sync::atomic::AtomicBool,
    wake: tokio::sync::Notify,
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum GuardState {
    Unsigned,
    Signed(String),
    /// Evicted: its places were given back when it was chosen.
    Gone,
}

/// One admitted connection; dropping it gives its places back.
pub struct ConnGuard {
    conns: Arc<Conns>,
    id: u64,
    site: IpKey,
    slot: Arc<Slot>,
    state: Mutex<GuardState>,
}

impl Conns {
    pub fn new(cfg: LimitsConfig) -> Arc<Conns> {
        Arc::new(Conns { cfg, total: AtomicUsize::new(0), table: Mutex::new(ConnTable::default()) })
    }

    /// `None`: refused (8 unsigned from this address; or all 64 taken and no site holds more unsigned connections
    /// than this one's). When all are taken, the oldest unsigned connection of the site holding the most is ended to
    /// make room.
    pub fn admit(self: &Arc<Self>, ip: IpAddr) -> Option<ConnGuard> {
        let addr = IpKey::of(ip);
        let site = IpKey::site(ip);
        let mut t = lock(&self.table);
        if t.per_addr.get(&addr).copied().unwrap_or(0) >= self.cfg.connections_per_ip_unauthed {
            return None;
        }
        if self.total.load(Ordering::SeqCst) >= self.cfg.connections_max {
            let mine = t.per_site.get(&site).map_or(0, VecDeque::len);
            // the busiest site; among equals, the one whose oldest is oldest
            let victim_site = t
                .per_site
                .iter()
                .filter(|(_, q)| !q.is_empty())
                .max_by_key(|(_, q)| (q.len(), std::cmp::Reverse(q.front().map_or(u64::MAX, |e| e.0))))
                .filter(|(_, q)| q.len() > mine)
                .map(|(k, _)| *k)?;
            let (_, victim) = t.per_site.get_mut(&victim_site).and_then(VecDeque::pop_front)?;
            if t.per_site.get(&victim_site).is_some_and(VecDeque::is_empty) {
                t.per_site.remove(&victim_site);
            }
            dec(&mut t.per_addr, &victim.addr);
            self.total.fetch_sub(1, Ordering::SeqCst);
            victim.flag.store(true, Ordering::SeqCst);
            victim.wake.notify_waiters();
        }
        t.next_id += 1;
        let id = t.next_id;
        let slot = Arc::new(Slot { addr, flag: std::sync::atomic::AtomicBool::new(false), wake: tokio::sync::Notify::new() });
        *t.per_addr.entry(addr).or_insert(0) += 1;
        t.per_site.entry(site).or_default().push_back((id, slot.clone()));
        self.total.fetch_add(1, Ordering::SeqCst);
        Some(ConnGuard { conns: self.clone(), id, site, slot, state: Mutex::new(GuardState::Unsigned) })
    }

    pub fn total(&self) -> usize {
        self.total.load(Ordering::SeqCst)
    }

    /// Unsigned connections now (tests).
    pub fn unsigned(&self) -> usize {
        lock(&self.table).per_addr.values().sum()
    }
}

fn dec<K: std::hash::Hash + Eq + Clone>(m: &mut HashMap<K, usize>, k: &K) {
    if let Some(n) = m.get_mut(k) {
        *n = n.saturating_sub(1);
        if *n == 0 {
            m.remove(k);
        }
    }
}

impl ConnTable {
    /// Takes an unsigned connection out of the per-address and per-site counts; `false` if it was not there.
    fn drop_unsigned(&mut self, site: &IpKey, id: u64, addr: &IpKey) -> bool {
        let Some(q) = self.per_site.get_mut(site) else { return false };
        let Some(i) = q.iter().position(|(n, _)| *n == id) else { return false };
        q.remove(i);
        if q.is_empty() {
            self.per_site.remove(site);
        }
        dec(&mut self.per_addr, addr);
        true
    }
}

impl ConnGuard {
    /// A request on this connection signed in as `principal`: it no longer counts against its address's unsigned
    /// places, and counts against the login's. A connection signed in already stays as it is (whoever its later
    /// requests are).
    pub fn signed_in(&self, principal: &str) -> std::result::Result<(), SignInRefused> {
        let mut st = lock(&self.state);
        match &*st {
            GuardState::Signed(_) => return Ok(()),
            GuardState::Gone => return Err(SignInRefused::Evicted),
            GuardState::Unsigned => {}
        }
        let mut t = lock(&self.conns.table);
        if t.per_login.get(principal).copied().unwrap_or(0) >= self.conns.cfg.connections_per_login {
            return Err(SignInRefused::LoginFull);
        }
        if !t.drop_unsigned(&self.site, self.id, &self.slot.addr) {
            // chosen for eviction a moment ago: its places are given back already, and it is closing
            *st = GuardState::Gone;
            return Err(SignInRefused::Evicted);
        }
        *t.per_login.entry(principal.to_string()).or_insert(0) += 1;
        *st = GuardState::Signed(principal.to_string());
        Ok(())
    }

    /// Has a request on this connection signed in?
    pub fn is_signed_in(&self) -> bool {
        matches!(*lock(&self.state), GuardState::Signed(_))
    }

    /// Resolves when the connection was ended to make room for another. Only unsigned connections are chosen, and a
    /// chosen one can no longer sign in (both happen under the table's lock), so a signed-in one never resolves. An
    /// evicted guard gave its places back when it was chosen; its drop gives nothing back twice.
    pub async fn evicted(&self) {
        loop {
            let wake = self.slot.wake.notified();
            tokio::pin!(wake);
            wake.as_mut().enable();
            if self.slot.flag.load(Ordering::SeqCst) {
                return;
            }
            wake.await;
        }
    }
}

impl Drop for ConnGuard {
    fn drop(&mut self) {
        let st = std::mem::replace(&mut *lock(&self.state), GuardState::Gone);
        let mut t = lock(&self.conns.table);
        match st {
            GuardState::Unsigned => {
                // gone from the table already when it was evicted while still unsigned
                if t.drop_unsigned(&self.site, self.id, &self.slot.addr) {
                    self.conns.total.fetch_sub(1, Ordering::SeqCst);
                }
            }
            GuardState::Signed(p) => {
                dec(&mut t.per_login, &p);
                self.conns.total.fetch_sub(1, Ordering::SeqCst);
            }
            GuardState::Gone => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn backoff_doubles_from_the_fourth_and_clears() {
        let b = Backoff::new(LimitsConfig::default());
        let ip: IpAddr = "203.0.113.7".parse().unwrap();
        let t0 = Instant::now();
        for _ in 0..3 {
            assert_eq!(b.fail(ip, "owner", t0), Duration::ZERO);
            assert!(b.check(ip, t0).is_ok());
        }
        let waits: Vec<u64> = (0..12).map(|_| b.fail(ip, "owner", t0).as_secs()).collect();
        assert_eq!(waits, vec![2, 4, 8, 16, 32, 64, 128, 256, 512, 900, 900, 900]);
        assert_eq!(b.check(ip, t0).unwrap_err(), Duration::from_secs(900));
        assert!(b.check(ip, t0 + Duration::from_secs(901)).is_ok());
        // another address is not affected; IPv6 counts per /64
        assert!(b.check("203.0.113.8".parse().unwrap(), t0).is_ok());
        let a: IpAddr = "2001:db8:1:2::1".parse().unwrap();
        let same64: IpAddr = "2001:db8:1:2:ffff::9".parse().unwrap();
        for _ in 0..4 {
            b.fail(a, "owner", t0);
        }
        assert!(b.check(same64, t0).is_err());
        assert!(b.check("2001:db8:1:3::1".parse().unwrap(), t0).is_ok());
        assert_eq!(IpKey::of("::ffff:203.0.113.7".parse().unwrap()), IpKey::of(ip));
        b.success(ip, "owner");
        assert!(b.check(ip, t0).is_ok());
        assert_eq!(b.fail(ip, "owner", t0), Duration::ZERO, "a success starts the count again");
    }

    /// A login of one's own does not reset the wait for guessing someone else's password.
    #[test]
    fn a_success_clears_only_its_own_names_failures() {
        let b = Backoff::new(LimitsConfig::default());
        let ip: IpAddr = "198.51.100.20".parse().unwrap();
        let t0 = Instant::now();
        for _ in 0..3 {
            b.fail(ip, "owner", t0);
        }
        b.fail(ip, "me", t0);
        b.success(ip, "me");
        // the owner's 3 failures stay: the next one waits
        assert_eq!(b.fail(ip, "owner", t0), Duration::from_secs(2));
        // a spray of more names than the table keeps apart: the rest share a count no success clears
        let ip2: IpAddr = "198.51.100.21".parse().unwrap();
        for i in 0..40 {
            b.fail(ip2, &format!("n{i}"), t0);
        }
        b.success(ip2, "n39");
        assert!(b.check(ip2, t0).is_err(), "names past the table's 16 are not forgiven by a success");
        b.success(ip2, "n0");
        assert!(b.fail(ip2, "x", t0) > Duration::ZERO);
    }

    #[test]
    fn the_backoff_table_is_bounded() {
        let b = Backoff::new(LimitsConfig::default());
        let t0 = Instant::now();
        for i in 0..(BACKOFF_MAX_ADDRESSES as u32 + 500) {
            let ip = IpAddr::V4(std::net::Ipv4Addr::from(0x0a00_0000 + i));
            b.fail(ip, "", t0 + Duration::from_micros(i as u64));
        }
        assert!(b.len() <= BACKOFF_MAX_ADDRESSES, "{}", b.len());
        // the newest stay
        let newest = IpAddr::V4(std::net::Ipv4Addr::from(0x0a00_0000 + BACKOFF_MAX_ADDRESSES as u32 + 499));
        assert!(lock(&b.map).contains_key(&IpKey::of(newest)));
    }

    #[test]
    fn rate_refills() {
        let r = Rate::new(20);
        let t0 = Instant::now();
        assert!((0..20).all(|_| r.take(t0)));
        assert!(!r.take(t0));
        assert!(r.take(t0 + Duration::from_millis(60)));
        assert!(!r.take(t0 + Duration::from_millis(60)));
    }

    #[test]
    fn connections_in_all_and_per_address_before_sign_in() {
        let cfg = LimitsConfig { connections_max: 10, connections_per_ip_unauthed: 3, ..Default::default() };
        let c = Conns::new(cfg);
        let a: IpAddr = "198.51.100.1".parse().unwrap();
        let g: Vec<_> = (0..3).map(|_| c.admit(a).unwrap()).collect();
        assert!(c.admit(a).is_none(), "the 4th unsigned from one address");
        g[0].signed_in("owner").unwrap();
        let g4 = c.admit(a).expect("a place freed by signing in");
        drop(g4);
        let others: Vec<_> = (0..6).map(|i| c.admit(format!("198.51.100.{}", 10 + i).parse().unwrap()).unwrap()).collect();
        assert_eq!(c.total(), 9);
        let last = c.admit("198.51.100.99".parse().unwrap()).unwrap();
        // full: a newcomer takes the oldest unsigned place of the address holding the most (`a`, 2)
        let n1 = c.admit("198.51.100.98".parse().unwrap()).expect("the busiest address gives way");
        assert_eq!(g[1].signed_in("x"), Err(SignInRefused::Evicted), "a's oldest unsigned one went");
        assert_eq!(c.total(), 10);
        // now no address holds more than one: an address that holds one already gets nothing
        assert!(c.admit("198.51.100.10".parse().unwrap()).is_none(), "64 (here 10) in all");
        drop((last, n1));
        drop(others);
        drop(g);
        assert_eq!(c.total(), 0);
        let t = lock(&c.table);
        assert!(t.per_addr.is_empty() && t.per_site.is_empty() && t.per_login.is_empty());
    }

    /// Security review round 2: a few addresses (8 IPv4 addresses, or the /64s of one IPv6 line) cannot hold every
    /// place: a newcomer from elsewhere takes the oldest unsigned place of the busiest site.
    #[tokio::test]
    async fn a_few_addresses_cannot_hold_every_connection() {
        let cfg = LimitsConfig { connections_max: 16, connections_per_ip_unauthed: 8, ..Default::default() };
        let c = Conns::new(cfg);
        // one IPv6 /48 rotating /64s: 16 places, 8 per /64
        let line: Vec<IpAddr> = (0..4).map(|i| format!("2001:db8:7:{i}::1").parse().unwrap()).collect();
        let mut held: Vec<ConnGuard> = Vec::new();
        for ip in &line {
            while let Some(g) = c.admit(*ip) {
                held.push(g);
                if c.total() == 16 {
                    break;
                }
            }
        }
        assert_eq!(c.total(), 16);
        // the same /48 gets no more (it holds the most already)
        assert!(c.admit("2001:db8:7:9::1".parse().unwrap()).is_none());
        // the owner, elsewhere, gets in: the attacker's oldest place goes
        let owner = c.admit("203.0.113.50".parse().unwrap()).expect("a newcomer from another site");
        assert_eq!(c.total(), 16);
        let oldest = &held[0];
        tokio::time::timeout(Duration::from_secs(1), oldest.evicted()).await.expect("the oldest of the busiest site is told");
        assert!(oldest.signed_in("x").is_err(), "an evicted connection cannot sign in");
        // the attacker's next try is refused (its site still holds the most), and the owner's place stays
        assert!(c.admit("2001:db8:7:9::2".parse().unwrap()).is_none());
        assert_eq!(tokio::time::timeout(Duration::from_millis(50), owner.evicted()).await.ok(), None);
        owner.signed_in("owner").unwrap();
        drop(held);
        assert_eq!(c.total(), 1, "the owner's; the evicted one gave its place back once");
        drop(owner);
        assert_eq!((c.total(), c.unsigned()), (0, 0));
    }

    #[test]
    fn one_login_holds_at_most_its_connections() {
        let cfg = LimitsConfig { connections_per_login: 2, ..Default::default() };
        let c = Conns::new(cfg);
        let ip: IpAddr = "198.51.100.30".parse().unwrap();
        let g: Vec<_> = (0..4).map(|_| c.admit(ip).unwrap()).collect();
        g[0].signed_in("watcher").unwrap();
        g[1].signed_in("watcher").unwrap();
        assert_eq!(g[2].signed_in("watcher"), Err(SignInRefused::LoginFull));
        g[3].signed_in("owner").expect("another login is not held to the watcher's");
        g[0].signed_in("someone else").expect("a signed-in connection stays signed in");
        drop(g);
        assert_eq!(c.total(), 0);
        assert!(lock(&c.table).per_login.is_empty());
    }

    /// Security review round 2: an IPv6 line that rotates /64s inside its /48 gets 12 free failures in all, not 3 per
    /// /64; a success clears its name at both levels.
    #[test]
    fn ipv6_failures_count_per_site_too() {
        let b = Backoff::new(LimitsConfig::default());
        let t0 = Instant::now();
        let ip = |i: u32| -> IpAddr { format!("2001:db8:5:{i:x}::1").parse().unwrap() };
        for i in 0..12 {
            assert_eq!(b.fail(ip(i), "owner", t0), Duration::ZERO, "failure {i}: each /64 has 1, the /48 has {i}");
        }
        assert_eq!(b.fail(ip(12), "owner", t0), Duration::from_secs(2), "the 13th of the /48 waits");
        assert!(b.check(ip(200), t0).is_err(), "a fresh /64 of the same /48 waits too");
        assert!(b.check("2001:db8:6::1".parse().unwrap(), t0).is_ok(), "another /48 does not");
        b.success(ip(3), "owner");
        assert!(b.check(ip(200), t0).is_ok(), "the name's failures were forgiven at the site too");
        // IPv4: one level
        let v4: IpAddr = "198.51.100.40".parse().unwrap();
        assert_eq!(IpKey::levels(v4), (IpKey::of(v4), None));
    }

    #[test]
    fn site_rate_per_site() {
        let r = SiteRate::new(2, 3);
        let t0 = Instant::now();
        let a: IpAddr = "2001:db8:9:1::1".parse().unwrap();
        let a2: IpAddr = "2001:db8:9:2::1".parse().unwrap();
        assert!(r.take(a, t0).is_ok() && r.take(a2, t0).is_ok() && r.take(a, t0).is_ok());
        let wait = r.take(a2, t0).unwrap_err();
        assert_eq!(wait, Duration::from_millis(500), "one /48, one bucket");
        assert!(r.take("2001:db8:a::1".parse().unwrap(), t0).is_ok(), "another site has its own");
        assert!(r.take(a, t0 + Duration::from_millis(500)).is_ok());
        r.sweep(t0 + Duration::from_secs(10));
        assert_eq!(r.len(), 0, "full buckets are forgotten");
    }
}
