//! The limits (control-port.md section 3, "Limits"): failed logins back off per address (from the 4th, 2, 4, 8 ... s,
//! at most 15 minutes; a success clears that login name's failures; no account lockout); login starts per site (2 a
//! second, bursts of 8; all sites together refill 20 a second, shared evenly) and 8 waiting per address; 64
//! connections in all and 16 per address before signing in, closed when they have not signed in within a minute; 16
//! per login or token after, and 48 for all logins but owners together; 64 ops in flight per login or token, and 192
//! for all logins but owners together. Every check takes `now`, so tests drive the clock. IPv4-mapped IPv6 addresses
//! count as IPv4.
//!
//! Addresses count twice: per address (an IPv4 address, an IPv6 /64: one host usually has a whole /64) and per site
//! (an IPv4 /24, an IPv6 /48: one rented block, one home line or one tunnel, so rotating addresses inside it buys
//! nothing).
//!
//! **No first come, first served budget.** Every budget that clients share is split so that no set of sites can use up
//! another site's part, and none that logins share lets logins that are not owners use up the owners' part:
//! - login starts: each site has its own bucket ([`SiteRate`]); many sites spending theirs only slow each other's
//!   refill, never take another's starts;
//! - logins waiting (200) and connections not signed in yet (64): when they are all taken, a newcomer takes the place
//!   of the busiest address in the busiest site, if that holds more than the newcomer's own (max-min fairness:
//!   [`ConnTable::victim`], `PendingLogins::insert`); a site's own 16 logins waiting give way the same way inside it;
//! - signed-in connections and ops in flight: per login or token, and the logins and tokens that are not owners
//!   together leave owners their share ([`LimitsConfig::owner_reserved`], [`OpSlots`]).
//!
//! So the owner's site gets its first login start at once whatever others do, and keeps a connection place and a
//! login place while fewer sites than there are places (63 and 199) hold more than it. Past that (a botnet: dozens of
//! networks) shares get small, and the firewall has to help (control-port.md section 3, "What the port cannot do
//! alone"). Every table keyed by an address is bounded.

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
    /// Failures a whole site (an IPv4 /24, an IPv6 /48) may have before it waits (its addresses each still have
    /// `free_failures`).
    pub site_free_failures: u32,
    /// The first wait (doubling from there).
    pub backoff_first: Duration,
    pub backoff_max: Duration,
    /// Login starts all sites' buckets refill a second together, shared evenly between the sites spending theirs
    /// ([`SiteRate`]): no site can spend another's.
    pub login_starts_per_s: u32,
    /// Login starts one site (an IPv4 /24, an IPv6 /48) may make a second at most, and in a burst.
    pub site_starts_per_s: u32,
    pub site_starts_burst: u32,
    pub pending_max: usize,
    /// Logins in flight from one address (one /64): an address that starts logins and never finishes them cannot
    /// fill the 200 places or take the global start rate.
    pub pending_per_ip: usize,
    /// Logins in flight from one site (an IPv4 /24, an IPv6 /48).
    pub pending_per_site: usize,
    pub pending_ttl: Duration,
    pub connections_max: usize,
    /// Unsigned connections one address may hold (a launcher opens a few at once for parallel calls).
    pub connections_per_ip_unauthed: usize,
    /// Signed-in connections one login (or token) may hold: one login cannot take all 64.
    pub connections_per_login: usize,
    /// Places only owners' signed-in connections (and unsigned ones, which give way) may take: logins and tokens
    /// that are not owners hold `connections_max - owner_reserved` at most, together, so they cannot keep the owner out.
    pub owner_reserved: usize,
    /// Ops (host and Kiln.Admin ones) one login or token may have in flight, over all its connections.
    pub ops_per_login: usize,
    /// Ops logins and tokens that are not owners may have in flight together: the relay's queue (64 in flight and 256
    /// waiting) always has room for the owners' ops.
    pub ops_others: usize,
    /// TLS and the first request.
    pub first_request: Duration,
    /// A JSON request body must arrive within this (a body sent a byte at a time holds no place for long); an upload
    /// must bring at least [`UPLOAD_MIN_BYTES_PER_WINDOW`] in each such window.
    pub body_read: Duration,
    /// A connection that has not signed in within this is closed (health probes and logins take seconds).
    pub unauthed_lifetime: Duration,
    /// A write (an answer, a download, a WebSocket frame) that makes no progress this long ends the connection: a
    /// client that stops reading cannot hold its place for good.
    pub write_stall: Duration,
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
            connections_per_ip_unauthed: 16,
            connections_per_login: 16,
            owner_reserved: 16,
            ops_per_login: 64,
            ops_others: 192,
            first_request: Duration::from_secs(10),
            body_read: Duration::from_secs(60),
            unauthed_lifetime: Duration::from_secs(60),
            write_stall: Duration::from_secs(60),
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
    /// The /24 prefix (a site).
    V4Site([u8; 3]),
    /// The /64 prefix.
    V6([u8; 8]),
    /// The /48 prefix (a site).
    V6Site([u8; 6]),
}

impl IpKey {
    /// The address: an IPv4 address, an IPv6 /64. An IPv6 address that carries an IPv4 one counts as that IPv4
    /// address ([`embedded_v4`]): one IPv4 address would otherwise be a /48 site of its own (6to4), so one rented
    /// IPv4 block would be hundreds of sites.
    pub fn of(ip: IpAddr) -> IpKey {
        match ip {
            IpAddr::V4(v4) => IpKey::V4(v4.octets()),
            IpAddr::V6(v6) => match embedded_v4(v6) {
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

    /// The site: an IPv4 /24, an IPv6 /48.
    pub fn site(ip: IpAddr) -> IpKey {
        match IpKey::of(ip) {
            IpKey::V4(o) => IpKey::V4Site([o[0], o[1], o[2]]),
            IpKey::V6(p) => {
                let mut s = [0u8; 6];
                s.copy_from_slice(&p[..6]);
                IpKey::V6Site(s)
            }
            k => k,
        }
    }

    /// The address, and its site (always wider).
    pub fn levels(ip: IpAddr) -> (IpKey, Option<IpKey>) {
        let a = IpKey::of(ip);
        let s = IpKey::site(ip);
        (a, (s != a).then_some(s))
    }
}

/// The IPv4 address an IPv6 one stands for: IPv4-mapped (`::ffff:a.b.c.d`), 6to4 (`2002:aabb:ccdd::/48`, one per
/// IPv4 address) and Teredo (`2001:0::/32`, the client's address in the last 32 bits, inverted).
pub fn embedded_v4(v6: std::net::Ipv6Addr) -> Option<std::net::Ipv4Addr> {
    if let Some(v4) = v6.to_ipv4_mapped() {
        return Some(v4);
    }
    let o = v6.octets();
    match (o[0], o[1], o[2], o[3]) {
        (0x20, 0x02, _, _) => Some(std::net::Ipv4Addr::new(o[2], o[3], o[4], o[5])),
        (0x20, 0x01, 0x00, 0x00) => Some(std::net::Ipv4Addr::new(!o[12], !o[13], !o[14], !o[15])),
        _ => None,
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

/// Failed logins per address, and per site.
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

/// The most sites [`SiteRate`] keeps; past it the full buckets go (forgetting one only grants a burst).
pub const SITE_RATE_MAX: usize = 100_000;

/// Login starts per site (an IPv4 /24, an IPv6 /48), shared fairly: each site has its own bucket of `burst` starts,
/// refilled at `per_s` a second, or slower when many sites are spending theirs: all buckets together refill `total` a
/// second, split evenly between the sites whose buckets are not full. There is no bucket that sites share, so no site
/// can spend another's: a site that has not used its starts lately (the owner's) gets one at once, whatever the
/// others do, and one that has used them all gets its next within (sites spending) / `total` seconds (at most
/// 1 / `per_s` while fewer than `total` / `per_s` sites spend).
pub struct SiteRate {
    per_s: f64,
    total: f64,
    burst: f64,
    state: Mutex<SiteBuckets>,
}

#[derive(Default)]
struct SiteBuckets {
    /// Per site: (starts left, when counted).
    map: HashMap<IpKey, (f64, Instant)>,
    /// The full buckets were last forgotten (they no longer count as spending).
    pruned: Option<Instant>,
}

impl SiteRate {
    pub fn new(per_s: u32, total: u32, burst: u32) -> SiteRate {
        SiteRate {
            per_s: f64::from(per_s.max(1)),
            total: f64::from(total.max(1)),
            burst: f64::from(burst.max(1)),
            state: Mutex::new(SiteBuckets::default()),
        }
    }

    /// Each spending site's refill a second, with `spending` sites spending.
    fn share(&self, spending: usize) -> f64 {
        self.per_s.min(self.total / spending.max(1) as f64)
    }

    fn level(&self, e: &(f64, Instant), now: Instant, share: f64) -> f64 {
        (e.0 + now.saturating_duration_since(e.1).as_secs_f64() * share).min(self.burst)
    }

    /// Takes one for `ip`'s site; `Err(wait)` when its bucket is empty.
    pub fn take(&self, ip: IpAddr, now: Instant) -> std::result::Result<(), Duration> {
        let key = IpKey::site(ip);
        let mut st = lock(&self.state);
        // full buckets stop counting as spending (at most once a second: until then shares only come out smaller)
        let full = st.map.len() >= SITE_RATE_MAX && !st.map.contains_key(&key);
        if full || st.pruned.map_or(true, |p| now.saturating_duration_since(p) >= Duration::from_secs(1)) {
            self.prune(&mut st, now);
            if st.map.len() >= SITE_RATE_MAX && !st.map.contains_key(&key) {
                st.map.clear();
            }
        }
        let spending = st.map.len() + usize::from(!st.map.contains_key(&key));
        let share = self.share(spending);
        let level = st.map.get(&key).map_or(self.burst, |e| self.level(e, now, share));
        if level >= 1.0 {
            st.map.insert(key, (level - 1.0, now));
            Ok(())
        } else {
            st.map.insert(key, (level, now));
            Err(Duration::from_secs_f64((1.0 - level) / share))
        }
    }

    /// Forgets the buckets that are full again (they behave as absent ones).
    fn prune(&self, st: &mut SiteBuckets, now: Instant) {
        let share = self.share(st.map.len());
        st.map.retain(|_, e| self.level(e, now, share) < self.burst);
        st.pruned = Some(now);
    }

    pub fn sweep(&self, now: Instant) {
        let mut st = lock(&self.state);
        self.prune(&mut st, now);
    }

    /// Sites spending their starts now (their buckets are not full).
    pub fn len(&self) -> usize {
        lock(&self.state).map.len()
    }
}

/// Why a request could not sign its connection in.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SignInRefused {
    /// The login (or token) holds [`LimitsConfig::connections_per_login`] signed-in connections already.
    LoginFull,
    /// Logins and tokens that are not owners hold their share of the places already (the rest is kept for owners,
    /// [`LimitsConfig::owner_reserved`]).
    OthersFull,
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
    /// Signed-in connections of logins and tokens that are not owners, together.
    others: usize,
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
    /// Not signed in since then (admitted, or signed out: [`ConnGuard::signed_out`]).
    Unsigned(Instant),
    /// Signed in as this principal (`true`: an owner).
    Signed(String, bool),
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

    /// `None`: refused (16 unsigned from this address; or all 64 taken and nobody holds more unsigned connections than
    /// this one's site, or inside it this one's address: [`ConnTable::victim`]). When all are taken, the chosen
    /// unsigned connection is ended to make room.
    pub fn admit(self: &Arc<Self>, ip: IpAddr) -> Option<ConnGuard> {
        let addr = IpKey::of(ip);
        let site = IpKey::site(ip);
        let mut t = lock(&self.table);
        if t.per_addr.get(&addr).copied().unwrap_or(0) >= self.cfg.connections_per_ip_unauthed {
            return None;
        }
        if self.total.load(Ordering::SeqCst) >= self.cfg.connections_max {
            let (victim_site, at) = t.victim(site, addr)?;
            let (_, victim) = t.per_site.get_mut(&victim_site).and_then(|q| q.remove(at))?;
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
        Some(ConnGuard { conns: self.clone(), id, site, slot, state: Mutex::new(GuardState::Unsigned(Instant::now())) })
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
    /// Whose place a newcomer from `site` (`addr`) takes when all are taken: in the site holding the most unsigned
    /// connections (among equals, the one whose oldest is oldest), if it holds more than the newcomer's own, the oldest
    /// of the address holding the most there. When the newcomer's own site holds the most (people behind one network
    /// with the one keeping the port full), the address in it holding the most gives way, if that is more than the
    /// newcomer's address holds. Answers the site and the place in its queue; `None`: nobody holds more (refused).
    fn victim(&self, site: IpKey, addr: IpKey) -> Option<(IpKey, usize)> {
        let mine = self.per_site.get(&site).map_or(0, VecDeque::len);
        let (top, q) = self.per_site.iter().filter(|(_, q)| !q.is_empty()).max_by_key(|(_, q)| (q.len(), std::cmp::Reverse(q.front().map_or(u64::MAX, |e| e.0))))?;
        let (victim_site, floor) = if *top != site && q.len() > mine { (*top, 0) } else { (site, self.per_addr.get(&addr).copied().unwrap_or(0)) };
        let q = self.per_site.get(&victim_site)?;
        // per address in that site: (its unsigned connections, the place of its oldest)
        let mut by_addr: HashMap<IpKey, (usize, usize)> = HashMap::new();
        for (i, (_, slot)) in q.iter().enumerate() {
            by_addr.entry(slot.addr).or_insert((0, i)).0 += 1;
        }
        let (n, at) = by_addr.into_values().max_by_key(|(n, at)| (*n, std::cmp::Reverse(*at)))?;
        (n > floor).then_some((victim_site, at))
    }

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
    /// A request on this connection signed in as `principal` (`owner`: an owner's login or token): it no longer
    /// counts against its address's unsigned places, and counts against the login's (and, not an owner, against the
    /// places of all logins but owners). A connection signed in already stays as it is (whoever its later requests are).
    pub fn signed_in(&self, principal: &str, owner: bool) -> std::result::Result<(), SignInRefused> {
        let mut st = lock(&self.state);
        match &*st {
            GuardState::Signed(..) => return Ok(()),
            GuardState::Gone => return Err(SignInRefused::Evicted),
            GuardState::Unsigned(_) => {}
        }
        let mut t = lock(&self.conns.table);
        if !t.per_site.get(&self.site).is_some_and(|q| q.iter().any(|(n, _)| *n == self.id)) {
            // chosen for eviction a moment ago: its places are given back already, and it is closing
            *st = GuardState::Gone;
            return Err(SignInRefused::Evicted);
        }
        let cfg = &self.conns.cfg;
        if t.per_login.get(principal).copied().unwrap_or(0) >= cfg.connections_per_login {
            return Err(SignInRefused::LoginFull);
        }
        if !owner && t.others >= cfg.connections_max.saturating_sub(cfg.owner_reserved) {
            return Err(SignInRefused::OthersFull);
        }
        t.drop_unsigned(&self.site, self.id, &self.slot.addr);
        *t.per_login.entry(principal.to_string()).or_insert(0) += 1;
        if !owner {
            t.others += 1;
        }
        *st = GuardState::Signed(principal.to_string(), owner);
        Ok(())
    }

    /// Has a request on this connection signed in?
    pub fn is_signed_in(&self) -> bool {
        matches!(*lock(&self.state), GuardState::Signed(..))
    }

    /// Since when the connection has not been signed in (`None`: signed in, or ended).
    pub fn unsigned_since(&self) -> Option<Instant> {
        match *lock(&self.state) {
            GuardState::Unsigned(since) => Some(since),
            _ => None,
        }
    }

    /// The credential that signed this connection in has ended (a logout, a removed login or token, a session's
    /// end): it counts as not signed in again, as the newest unsigned connection of its address, with
    /// [`LimitsConfig::unauthed_lifetime`] to sign in anew, and it can be evicted. So a removed token's connections
    /// cannot keep their places with requests that fail. `false`: its address holds its unsigned connections already;
    /// its places are given back now and the connection is to close.
    pub fn signed_out(&self) -> bool {
        let mut st = lock(&self.state);
        let (principal, owner) = match &*st {
            GuardState::Signed(p, owner) => (p.clone(), *owner),
            GuardState::Unsigned(_) => return true,
            GuardState::Gone => return false,
        };
        let mut t = lock(&self.conns.table);
        dec(&mut t.per_login, &principal);
        if !owner {
            t.others = t.others.saturating_sub(1);
        }
        if t.per_addr.get(&self.slot.addr).copied().unwrap_or(0) >= self.conns.cfg.connections_per_ip_unauthed {
            self.conns.total.fetch_sub(1, Ordering::SeqCst);
            *st = GuardState::Gone;
            return false;
        }
        *t.per_addr.entry(self.slot.addr).or_insert(0) += 1;
        t.per_site.entry(self.site).or_default().push_back((self.id, self.slot.clone()));
        *st = GuardState::Unsigned(Instant::now());
        true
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
            GuardState::Unsigned(_) => {
                // gone from the table already when it was evicted while still unsigned
                if t.drop_unsigned(&self.site, self.id, &self.slot.addr) {
                    self.conns.total.fetch_sub(1, Ordering::SeqCst);
                }
            }
            GuardState::Signed(p, owner) => {
                dec(&mut t.per_login, &p);
                if !owner {
                    t.others = t.others.saturating_sub(1);
                }
                self.conns.total.fetch_sub(1, Ordering::SeqCst);
            }
            GuardState::Gone => {}
        }
    }
}

/// Why an op could not start.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OpsFull {
    /// The login (or token) has [`LimitsConfig::ops_per_login`] ops in flight already.
    Login,
    /// Logins and tokens that are not owners have [`LimitsConfig::ops_others`] in flight together.
    Others,
}

/// Host and Kiln.Admin ops in flight, per login or token over all its connections, and for all logins and tokens
/// that are not owners together. The relay to Kiln.Admin is one queue (64 in flight, 256 waiting): without this, one
/// viewer's sockets (16, with 64 requests each) could fill it and every owner's op would answer `busy`.
pub struct OpSlots {
    cfg: LimitsConfig,
    table: Mutex<(HashMap<String, usize>, usize)>,
}

/// One op's place; dropping it gives it back.
pub struct OpSlot<'a> {
    slots: &'a OpSlots,
    principal: String,
    owner: bool,
}

impl OpSlots {
    pub fn new(cfg: LimitsConfig) -> OpSlots {
        OpSlots { cfg, table: Mutex::new((HashMap::new(), 0)) }
    }

    /// A place for one op of `principal` (`owner`: an owner's login or token).
    pub fn take(&self, principal: &str, owner: bool) -> std::result::Result<OpSlot<'_>, OpsFull> {
        let mut t = lock(&self.table);
        if t.0.get(principal).copied().unwrap_or(0) >= self.cfg.ops_per_login {
            return Err(OpsFull::Login);
        }
        if !owner && t.1 >= self.cfg.ops_others {
            return Err(OpsFull::Others);
        }
        *t.0.entry(principal.to_string()).or_insert(0) += 1;
        if !owner {
            t.1 += 1;
        }
        Ok(OpSlot { slots: self, principal: principal.to_string(), owner })
    }

    /// Ops in flight now (tests).
    pub fn in_flight(&self) -> usize {
        lock(&self.table).0.values().sum()
    }
}

impl Drop for OpSlot<'_> {
    fn drop(&mut self) {
        let mut t = lock(&self.slots.table);
        dec(&mut t.0, &self.principal);
        if !self.owner {
            t.1 = t.1.saturating_sub(1);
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
        // another network is not affected; its own /24 (15 failures, past the site's 12) is; IPv6 counts per /64
        assert!(b.check("198.51.100.8".parse().unwrap(), t0).is_ok());
        assert!(b.check("203.0.113.8".parse().unwrap(), t0).is_err(), "the site waits too");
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
    fn connections_in_all_and_per_address_before_sign_in() {
        let cfg = LimitsConfig { connections_max: 10, connections_per_ip_unauthed: 3, owner_reserved: 2, ..Default::default() };
        let c = Conns::new(cfg);
        let a: IpAddr = "198.51.100.1".parse().unwrap();
        let g: Vec<_> = (0..3).map(|_| c.admit(a).unwrap()).collect();
        assert!(c.admit(a).is_none(), "the 4th unsigned from one address");
        g[0].signed_in("owner", true).unwrap();
        let g4 = c.admit(a).expect("a place freed by signing in");
        drop(g4);
        let others: Vec<_> = (0..6).map(|i| c.admit(format!("198.51.100.{}", 10 + i).parse().unwrap()).unwrap()).collect();
        assert_eq!(c.total(), 9);
        let last = c.admit("198.51.100.99".parse().unwrap()).unwrap();
        // full: a newcomer (inside the busiest site, this /24) takes the oldest unsigned place of the address there
        // holding the most (`a`, 2)
        let n1 = c.admit("198.51.100.98".parse().unwrap()).expect("the busiest address gives way");
        assert_eq!(g[1].signed_in("x", false), Err(SignInRefused::Evicted), "a's oldest unsigned one went");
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
    /// place: a newcomer from elsewhere takes the oldest unsigned place of the busiest site. (Round 3: of the busiest
    /// address in it; and a newcomer inside the busiest site takes the place of a busier address there.)
    #[tokio::test]
    async fn a_few_addresses_cannot_hold_every_connection() {
        let cfg = LimitsConfig { connections_max: 16, connections_per_ip_unauthed: 8, owner_reserved: 4, ..Default::default() };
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
        // the owner, elsewhere, gets in: the oldest place of the line's busiest /64 goes
        let owner = c.admit("203.0.113.50".parse().unwrap()).expect("a newcomer from another site");
        assert_eq!(c.total(), 16);
        let oldest = &held[0];
        tokio::time::timeout(Duration::from_secs(1), oldest.evicted()).await.expect("the oldest of the busiest site is told");
        assert!(oldest.signed_in("x", false).is_err(), "an evicted connection cannot sign in");
        // the line's next tries only take the line's own places (a /64 holding more than the newcomer's), never the
        // owner's: the owner's site holds less than the line's
        for i in 0..40 {
            let g = c.admit(format!("2001:db8:7:{:x}::2", 9 + i % 3).parse().unwrap());
            if let Some(g) = g {
                held.push(g);
            }
            assert_eq!(c.total(), 16);
        }
        assert_eq!(tokio::time::timeout(Duration::from_millis(50), owner.evicted()).await.ok(), None, "the owner's place stays");
        owner.signed_in("owner", true).unwrap();
        drop(held);
        assert_eq!(c.total(), 1, "the owner's; the evicted ones gave their places back once");
        drop(owner);
        assert_eq!((c.total(), c.unsigned()), (0, 0));
    }

    /// Security review round 3: an IPv4 /24 (one rented block) is one site. Spread one connection per address over
    /// its 256 addresses, it still gives way first, and it never takes the place of a connection from another network.
    #[tokio::test]
    async fn a_rented_block_cannot_evict_anyone_elsewhere() {
        let cfg = LimitsConfig { connections_max: 16, owner_reserved: 4, ..Default::default() };
        let c = Conns::new(cfg);
        let mut held = Vec::new();
        for i in 1..=15u32 {
            held.push(c.admit(format!("192.0.2.{i}").parse().unwrap()).unwrap());
        }
        let owner = c.admit("203.0.113.50".parse().unwrap()).unwrap();
        assert_eq!(c.total(), 16);
        // every fresh address of the block: before round 3 each was its own site holding none, and took the oldest
        // place anywhere (the owner's too, in turn)
        for i in 16..=255u32 {
            let ip: IpAddr = format!("192.0.2.{i}").parse().unwrap();
            if let Some(g) = c.admit(ip) {
                held.push(g);
            }
        }
        assert_eq!(tokio::time::timeout(Duration::from_millis(50), owner.evicted()).await.ok(), None, "the owner's place stays");
        // a newcomer from a third network takes the block's oldest, not the owner's
        let other = c.admit("198.51.100.9".parse().unwrap()).expect("the block gives way");
        assert!(owner.signed_in("owner", true).is_ok());
        drop((held, other, owner));
        assert_eq!(c.total(), 0);
    }

    /// Security review round 3: logins that are not owners hold 48 places (here 3 of 4) together, so they cannot keep an
    /// owner out, however many of them sign in at once.
    #[test]
    fn others_leave_owners_their_places() {
        let cfg = LimitsConfig { connections_max: 4, owner_reserved: 1, connections_per_login: 16, ..Default::default() };
        let c = Conns::new(cfg);
        let ip: IpAddr = "198.51.100.31".parse().unwrap();
        let g: Vec<_> = (0..4).map(|_| c.admit(ip).unwrap()).collect();
        g[0].signed_in("viewer-a", false).unwrap();
        g[1].signed_in("token#1", false).unwrap();
        g[2].signed_in("viewer-b", false).unwrap();
        assert_eq!(g[3].signed_in("viewer-c", false), Err(SignInRefused::OthersFull));
        g[3].signed_in("owner", true).expect("the owner's place");
        let mut g = g;
        drop(g.remove(0));
        let g5 = c.admit(ip).unwrap();
        g5.signed_in("viewer-c", false).expect("a place given back");
        drop((g, g5));
        let t = lock(&c.table);
        assert_eq!((t.others, t.per_login.len()), (0, 0));
    }

    #[test]
    fn one_login_holds_at_most_its_connections() {
        let cfg = LimitsConfig { connections_per_login: 2, ..Default::default() };
        let c = Conns::new(cfg);
        let ip: IpAddr = "198.51.100.30".parse().unwrap();
        let g: Vec<_> = (0..4).map(|_| c.admit(ip).unwrap()).collect();
        g[0].signed_in("watcher", false).unwrap();
        g[1].signed_in("watcher", false).unwrap();
        assert_eq!(g[2].signed_in("watcher", false), Err(SignInRefused::LoginFull));
        g[3].signed_in("owner", true).expect("another login is not held to the watcher's");
        g[0].signed_in("someone else", false).expect("a signed-in connection stays signed in");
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
        // IPv4 (round 3): its /24 is its site
        let v4: IpAddr = "198.51.100.40".parse().unwrap();
        assert_eq!(IpKey::levels(v4), (IpKey::V4([198, 51, 100, 40]), Some(IpKey::V4Site([198, 51, 100]))));
        assert_eq!(IpKey::site("::ffff:198.51.100.99".parse().unwrap()), IpKey::V4Site([198, 51, 100]));
        let b = Backoff::new(LimitsConfig::default());
        for i in 0..12 {
            assert_eq!(b.fail(format!("198.51.100.{i}").parse().unwrap(), "owner", t0), Duration::ZERO, "{i}");
        }
        assert!(b.fail("198.51.100.200".parse().unwrap(), "owner", t0) > Duration::ZERO, "the 13th of the /24 waits");
        assert!(b.check("198.51.101.1".parse().unwrap(), t0).is_ok(), "another /24 does not");
    }

    #[test]
    fn site_rate_per_site() {
        let r = SiteRate::new(2, 20, 3);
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

    /// Security review round 4: the 20 starts a second were one bucket for everyone, first come, first served. About
    /// 13 sites churning the 200 waiting logins (each start takes the place of another site's) asked for 26 a second,
    /// so the owner's start was refused most of the time. Now each site has its own bucket: others spending theirs only
    /// slow each other's refill, and a site that has not spent lately gets its starts at once, whatever they do.
    #[test]
    fn other_sites_cannot_spend_a_sites_starts() {
        let r = SiteRate::new(2, 20, 8);
        let t0 = Instant::now();
        let site = |i: u32| -> IpAddr { IpAddr::V4(std::net::Ipv4Addr::from(0xc633_0000 + (i << 8) + 1)) };
        // 1000 sites spend their bursts and keep asking, for 10 s
        for step in 0..100u64 {
            let t = t0 + Duration::from_millis(step * 100);
            for i in 0..1000 {
                let _ = r.take(site(i), t);
            }
        }
        let t = t0 + Duration::from_secs(10);
        let owner: IpAddr = "203.0.113.50".parse().unwrap();
        for n in 0..8 {
            assert!(r.take(owner, t).is_ok(), "the owner's start {n}: its own bucket");
        }
        // its next comes after the even share: 20 a second over 1001 sites
        let wait = r.take(owner, t).unwrap_err();
        assert!(wait > Duration::from_secs(40) && wait < Duration::from_secs(60), "{wait:?}");
        // with a few sites spending, each refills at its own 2 a second
        let r = SiteRate::new(2, 20, 2);
        for i in 0..5 {
            assert!(r.take(site(i), t0).is_ok() && r.take(site(i), t0).is_ok());
        }
        assert_eq!(r.take(site(0), t0).unwrap_err(), Duration::from_millis(500));
        // the sustained total stays at 20 a second: 40 sites refill half a start a second each
        let r = SiteRate::new(2, 20, 1);
        for i in 0..40 {
            assert!(r.take(site(i), t0).is_ok());
        }
        assert_eq!(r.take(site(0), t0).unwrap_err(), Duration::from_secs(2));
    }

    /// Security review round 4: a connection signed in by a credential that ended (a removed token) kept its place
    /// for as long as its requests (failing ones too) came within 10 s. Signed out, it counts as unsigned again: it can
    /// be evicted, and its address's unsigned places hold it.
    #[test]
    fn a_signed_out_connection_counts_as_unsigned_again() {
        let cfg = LimitsConfig { connections_max: 4, connections_per_ip_unauthed: 2, owner_reserved: 2, ..Default::default() };
        let c = Conns::new(cfg.clone());
        let ip: IpAddr = "198.51.100.60".parse().unwrap();
        let g: Vec<_> = (0..2).map(|_| c.admit(ip).unwrap()).collect();
        g[0].signed_in("token#x", false).unwrap();
        g[1].signed_in("token#x", false).unwrap();
        assert!(g[0].unsigned_since().is_none());
        assert!(g[0].signed_out(), "back to its address's unsigned places");
        assert!(g[0].unsigned_since().is_some() && !g[0].is_signed_in());
        {
            let t = lock(&c.table);
            assert_eq!((t.per_login.get("token#x").copied(), t.others, t.per_addr.values().sum::<usize>()), (Some(1), 1, 1));
        }
        // the port is full (4): a newcomer from another site takes the signed-out one's place (the busiest site's oldest)
        let third = c.admit(ip).unwrap();
        let filler = c.admit("203.0.113.7".parse().unwrap()).unwrap();
        let elsewhere = c.admit("192.0.2.9".parse().unwrap()).expect("the signed-out connection gives way");
        assert_eq!(g[0].signed_in("owner", true), Err(SignInRefused::Evicted));
        drop((g, third, filler, elsewhere));
        assert_eq!(c.total(), 0);
        {
            let t = lock(&c.table);
            assert_eq!((t.others, t.per_login.len(), t.per_addr.len(), t.per_site.len()), (0, 0, 0, 0));
        }
        // no unsigned place left for it at its address: its places go at once (it closes)
        let c = Conns::new(cfg);
        let signed = c.admit(ip).unwrap();
        signed.signed_in("token#x", false).unwrap();
        let u: Vec<_> = (0..2).map(|_| c.admit(ip).unwrap()).collect();
        assert!(!signed.signed_out(), "its address holds its 2 unsigned already");
        assert_eq!(c.total(), 2);
        drop((signed, u));
        assert_eq!(c.total(), 0);
        let t = lock(&c.table);
        assert_eq!((t.others, t.per_login.len(), t.per_addr.len(), t.per_site.len()), (0, 0, 0, 0));
    }

    /// Security review round 4: one viewer's 16 sockets with 64 requests each could fill the relay's one queue (64 in
    /// flight, 256 waiting), so every owner's op answered `busy`. Now a login holds 64 ops in flight, and the logins
    /// that are not owners 192 together.
    #[test]
    fn ops_in_flight_leave_owners_their_share() {
        let cfg = LimitsConfig { ops_per_login: 2, ops_others: 3, ..Default::default() };
        let s = OpSlots::new(cfg);
        let a1 = s.take("viewer-a", false).unwrap();
        let _a2 = s.take("viewer-a", false).unwrap();
        assert_eq!(s.take("viewer-a", false).err(), Some(OpsFull::Login));
        let _b1 = s.take("token#b", false).unwrap();
        assert_eq!(s.take("token#c", false).err(), Some(OpsFull::Others));
        let _o1 = s.take("owner", true).expect("owners have their share");
        let _o2 = s.take("owner", true).unwrap();
        assert_eq!(s.take("owner", true).err(), Some(OpsFull::Login), "an owner login holds 64 too");
        drop(a1);
        let _c1 = s.take("token#c", false).expect("a place given back");
        assert_eq!(s.in_flight(), 5);
    }

    /// Security review round 4: an IPv6 address that carries an IPv4 one (6to4, Teredo, IPv4-mapped) counts as that
    /// IPv4 address and its /24: one IPv4 block is not hundreds of /48 sites.
    #[test]
    fn ipv6_with_an_ipv4_inside_counts_as_it() {
        let v4 = IpKey::V4([192, 0, 2, 1]);
        assert_eq!(IpKey::of("2002:c000:0201::1".parse().unwrap()), v4);
        assert_eq!(IpKey::site("2002:c000:0201:ffff::9".parse().unwrap()), IpKey::V4Site([192, 0, 2]));
        assert_eq!(IpKey::site("2002:c000:02fe::1".parse().unwrap()), IpKey::V4Site([192, 0, 2]), "one /24, one site");
        // Teredo: the client's address inverted in the last 32 bits
        assert_eq!(IpKey::of("2001:0:4136:e378:8000:63bf:3fff:fdfe".parse().unwrap()), v4);
        assert_eq!(IpKey::of("::ffff:192.0.2.1".parse().unwrap()), v4);
        assert_eq!(IpKey::of("2001:db8::1".parse().unwrap()), IpKey::V6([0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0]), "others are IPv6");
    }
}
