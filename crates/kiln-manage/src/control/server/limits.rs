//! The limits (control-port.md section 3, "Limits"): failed logins back off per address (from the 4th, 2, 4, 8 ... s,
//! at most 15 minutes; a success clears that login name's failures; no account lockout); 20 login starts a second
//! across all addresses, 8 waiting per address; 64 connections in all and 8 per address before signing in, closed
//! when they have not signed in within a minute. Every check takes `now`, so tests drive the clock. IPv6 addresses
//! count per /64 (one host gets a whole /64), IPv4-mapped ones as IPv4. Every table keyed by an address is bounded.

use std::collections::HashMap;
use std::hash::BuildHasher;
use std::net::IpAddr;
use std::sync::{Mutex, MutexGuard, PoisonError};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::{Duration, Instant};

#[derive(Debug, Clone)]
pub struct LimitsConfig {
    /// Failures an address may have before it waits.
    pub free_failures: u32,
    /// The first wait (doubling from there).
    pub backoff_first: Duration,
    pub backoff_max: Duration,
    pub login_starts_per_s: u32,
    pub pending_max: usize,
    /// Logins in flight from one address (one /64): an address that starts logins and never finishes them cannot
    /// fill the 200 places or take the global start rate.
    pub pending_per_ip: usize,
    pub pending_ttl: Duration,
    pub connections_max: usize,
    pub connections_per_ip_unauthed: usize,
    /// TLS and the first request.
    pub first_request: Duration,
    /// A JSON request body must arrive within this (a body sent a byte at a time holds no place for long).
    pub body_read: Duration,
    /// A connection that has not signed in within this is closed (health probes and logins take seconds).
    pub unauthed_lifetime: Duration,
    pub session_idle: Duration,
    pub session_max_age: Duration,
    pub sessions_per_user: usize,
}

impl Default for LimitsConfig {
    fn default() -> Self {
        LimitsConfig {
            free_failures: 3,
            backoff_first: Duration::from_secs(2),
            backoff_max: Duration::from_secs(15 * 60),
            login_starts_per_s: 20,
            pending_max: 200,
            pending_per_ip: 8,
            pending_ttl: Duration::from_secs(30),
            connections_max: 64,
            connections_per_ip_unauthed: 8,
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
}

impl IpKey {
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

/// Failed logins per address.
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

    /// `Err(wait)`: the address must wait this long (429 with `Retry-After`).
    pub fn check(&self, ip: IpAddr, now: Instant) -> std::result::Result<(), Duration> {
        match lock(&self.map).get(&IpKey::of(ip)).and_then(|f| f.until) {
            Some(until) if until > now => Err(until - now),
            _ => Ok(()),
        }
    }

    /// One more failure for `user` (`""`: no login named); answers the wait it starts (zero while the address is
    /// under its free failures).
    pub fn fail(&self, ip: IpAddr, user: &str, now: Instant) -> Duration {
        let h = self.name_hash(user);
        let mut map = lock(&self.map);
        let key = IpKey::of(ip);
        // bound the table: an attacker with many addresses must not grow it without end
        if map.len() >= BACKOFF_MAX_ADDRESSES && !map.contains_key(&key) {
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
        let f = map.entry(key).or_insert(Fails { count: 0, until: None, last: now, by_name: Vec::new() });
        f.count = f.count.saturating_add(1);
        f.last = now;
        if let Some(e) = f.by_name.iter_mut().find(|(n, _)| *n == h) {
            e.1 = e.1.saturating_add(1);
        } else if f.by_name.len() < BACKOFF_NAMES {
            f.by_name.push((h, 1));
        }
        if f.count <= self.cfg.free_failures {
            return Duration::ZERO;
        }
        let doublings = (f.count - self.cfg.free_failures - 1).min(20);
        let wait = self.cfg.backoff_first.saturating_mul(1 << doublings).min(self.cfg.backoff_max);
        f.until = Some(now + wait);
        wait
    }

    /// `user` signed in from `ip`: that name's failures from the address are forgiven. Failures on other names stay
    /// (a login of one's own must not reset the wait for guessing someone else's password).
    pub fn success(&self, ip: IpAddr, user: &str) {
        let h = self.name_hash(user);
        let mut map = lock(&self.map);
        let key = IpKey::of(ip);
        let Some(f) = map.get_mut(&key) else { return };
        if let Some(i) = f.by_name.iter().position(|(n, _)| *n == h) {
            let (_, n) = f.by_name.remove(i);
            f.count = f.count.saturating_sub(n);
        }
        if f.count == 0 {
            map.remove(&key);
        } else if f.count <= self.cfg.free_failures {
            f.until = None;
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

/// Open connections: in all, and per address until a request on the connection signs in.
pub struct Conns {
    cfg: LimitsConfig,
    total: AtomicUsize,
    unauthed: Mutex<HashMap<IpKey, usize>>,
}

/// One admitted connection; dropping it gives its places back.
pub struct ConnGuard {
    conns: std::sync::Arc<Conns>,
    ip: IpKey,
    authed: std::sync::atomic::AtomicBool,
}

impl Conns {
    pub fn new(cfg: LimitsConfig) -> std::sync::Arc<Conns> {
        std::sync::Arc::new(Conns { cfg, total: AtomicUsize::new(0), unauthed: Mutex::new(HashMap::new()) })
    }

    /// `None`: refused (64 in all, or 8 from this address before signing in).
    pub fn admit(self: &std::sync::Arc<Self>, ip: IpAddr) -> Option<ConnGuard> {
        let key = IpKey::of(ip);
        let mut unauthed = lock(&self.unauthed);
        if self.total.load(Ordering::SeqCst) >= self.cfg.connections_max {
            return None;
        }
        let n = unauthed.entry(key).or_insert(0);
        if *n >= self.cfg.connections_per_ip_unauthed {
            return None;
        }
        *n += 1;
        self.total.fetch_add(1, Ordering::SeqCst);
        Some(ConnGuard { conns: self.clone(), ip: key, authed: std::sync::atomic::AtomicBool::new(false) })
    }

    pub fn total(&self) -> usize {
        self.total.load(Ordering::SeqCst)
    }

    fn release_unauthed(&self, ip: IpKey) {
        let mut unauthed = lock(&self.unauthed);
        if let Some(n) = unauthed.get_mut(&ip) {
            *n = n.saturating_sub(1);
            if *n == 0 {
                unauthed.remove(&ip);
            }
        }
    }
}

impl ConnGuard {
    /// A request on this connection signed in: it no longer counts against its address's unsigned places.
    pub fn signed_in(&self) {
        if !self.authed.swap(true, Ordering::SeqCst) {
            self.conns.release_unauthed(self.ip);
        }
    }

    /// Has a request on this connection signed in?
    pub fn is_signed_in(&self) -> bool {
        self.authed.load(Ordering::SeqCst)
    }
}

impl Drop for ConnGuard {
    fn drop(&mut self) {
        if !self.authed.load(Ordering::SeqCst) {
            self.conns.release_unauthed(self.ip);
        }
        self.conns.total.fetch_sub(1, Ordering::SeqCst);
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
        g[0].signed_in();
        let g4 = c.admit(a).expect("a place freed by signing in");
        drop(g4);
        let others: Vec<_> = (0..6).map(|i| c.admit(format!("198.51.100.{}", 10 + i).parse().unwrap()).unwrap()).collect();
        assert_eq!(c.total(), 9);
        let last = c.admit("198.51.100.99".parse().unwrap()).unwrap();
        assert!(c.admit("198.51.100.98".parse().unwrap()).is_none(), "64 (here 10) in all");
        drop(last);
        drop(others);
        drop(g);
        assert_eq!(c.total(), 0);
        assert!(lock(&c.unauthed).is_empty());
    }
}
