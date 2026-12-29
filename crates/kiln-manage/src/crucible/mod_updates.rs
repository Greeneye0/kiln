//! Update checks from Crucible packs (docs/kiln/launcher/crucible.md, "Update checks from Crucible packs"): for a
//! Library mod with no update source of its own (no `updates` in its manifest, no manual mapping, no install receipt
//! that names a source), a newer version of the same mod (kind and id, a higher SemVer) that a Crucible pack carries.
//!
//! - **Where from.** First the packs this player installed (their instances: the newest version of each, `head`), then
//!   Crucible's public search (`GET /search?q=<the mod's name>`), a few packs per mod, a few dozen mods per check (the
//!   least recently asked first) and a time budget. No new service endpoint: Crucible keeps every mod of every pack as
//!   a content-addressed archive (`mods[].file`, `f/<sha256>.zip`), named by the pack's signed index. Indexes are opened
//!   with the keys compiled in, as for an install, and kept under `<data>/crucible/indexes/<version id>.json` (a version
//!   never changes; a kept one is opened and checked again before it is used; one no check used for 30 days goes).
//! - **How often.** (0.2.0-dev.32.37) A mod asked about is not asked again within [`MIN_ASK_SECS`] by a check the player
//!   starts, within [`MIN_REFRESH_SECS`] by `refresh`, within a day by the daily check: the answer remembered is shown.
//!   Crucible unreachable or asking Kiln to slow down (429) ends the asking for that check.
//! - **Trust.** A candidate is someone else's pack's copy of the mod: it is shown with the pack, its creator and the
//!   index's credit, never installed by itself. [`install`] (the player's "Install") downloads the archive with
//!   [`Crucible::download`] (size and sha256 checked) into the Crucible cache and imports it the way a pack's mods are
//!   imported (every kdh1 checked). Manifest authors are the mod's own words, which anyone can copy, so they never vouch
//!   for a copy alone: the player says yes a second time (`acceptAuthors`) unless the copy comes from a pack they
//!   installed AND it names the same, known authors as the installed version ([`TrustReason`]).
//! - **Off.** Crucible off in this build (no signing key), an offline check, or no network: no request. An offline
//!   check answers from what the last check found (`<data>/crucible/mod-updates.json`), marked stale after a day.

use super::{root, Crucible, CruciblePack, Endpoints};
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::modpack::pack::{self, PackIndex, PackMod, StoredFile};
use crate::net::{Method, Request};
use crate::paths::DataDirs;
use crate::semver::SemVersion;
use crate::task::Progress;
use crate::updates::coordinator::{CheckItem, CheckOptions, Target, UpdateProvider};
use crate::updates::status::{CandidateIdentity, Compatibility, Coverage, CrucibleSource, ModUpdateStatus, Provider, SourceInfo, SourceOrigin, UnknownReason, UpdateState};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

/// Public packs read per mod from one search.
pub const SEARCH_PACKS: usize = 3;
/// Mods looked up by search in one check (the others keep what an earlier check found).
pub const SEARCH_MODS: usize = 40;
/// How long one check may spend asking Crucible.
pub const BUDGET: Duration = Duration::from_secs(30);
/// (0.2.0-dev.32.37) A check the player starts does not ask Crucible again about a mod it asked within this time: the
/// answer it got then is shown. Before, every click on "Check for updates" was up to 40 searches and their indexes.
pub const MIN_ASK_SECS: i64 = 10 * 60;
/// (0.2.0-dev.32.37) `refresh` (`kiln updates check --refresh`) asks sooner than [`MIN_ASK_SECS`], never twice within
/// this time: a refresh loop cannot turn into a request loop.
pub const MIN_REFRESH_SECS: i64 = 60;
/// (0.2.0-dev.32.37) A kept index no check has used for this long is removed at the end of a check ...
pub const INDEX_KEEP_SECS: u64 = 30 * 24 * 60 * 60;
/// ... and never more than this many are kept (the most recently used stay).
pub const INDEX_KEEP_MAX: usize = 500;
/// Format of `<data>/crucible/mod-updates.json`.
const FORMAT: u32 = 1;
/// The page of a pack: only Crucible's own pages are links.
const PAGE_PREFIX: &str = "https://frostdev.io/kiln/crucible/";

fn err(code: ErrorCode, msg: impl Into<String>) -> Error {
    Error::new(code, msg)
}

fn short(s: &str, max: usize) -> String {
    s.chars().filter(|c| !c.is_control()).take(max).collect::<String>().trim().to_string()
}

fn version_id_ok(v: &str) -> bool {
    v.starts_with("pv_") && v.len() <= 40 && v[3..].bytes().all(|b| b.is_ascii_alphanumeric())
}

fn query_escape(s: &str) -> String {
    let mut out = String::new();
    for b in s.bytes() {
        if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.' | b'~') {
            out.push(b as char);
        } else {
            out.push_str(&format!("%{b:02X}"));
        }
    }
    out
}

/// Whether a failed request ends the asking for this check, and the reason the mods not asked yet show: Crucible could
/// not be reached (a 5xx is `Network` too), or it asked Kiln to slow down (429, which `super::refusal` turns into
/// `Busy`; no GET here is `Busy` for another reason). None: this pack or this search failed, the others are still asked.
fn stops(e: &Error) -> Option<UnknownReason> {
    match e.code {
        ErrorCode::Network | ErrorCode::Timeout => Some(UnknownReason::Network),
        // (0.2.0-dev.32.37) before, a 429 cost one mod its answer and the loop went on asking
        ErrorCode::Busy => Some(UnknownReason::RateLimited),
        _ => None,
    }
}

impl Crucible<'_> {
    /// A version's signed envelope as served (CDN first, the API's copy when the CDN has none yet), not opened.
    fn index_body(&self, version_id: &str) -> Result<Vec<u8>> {
        if !version_id_ok(version_id) {
            return Err(Error::invalid("not a Crucible version id"));
        }
        let req = Request::get(format!("{}/m/{version_id}.json", self.ep.cdn)).max_response(super::sign::MAX_ENVELOPE);
        let resp = self.cdn_client()?.send(req).map_err(|e| if e.code == ErrorCode::Network { super::offline() } else { e })?;
        if resp.status == 200 {
            return Ok(resp.body);
        }
        let req = Request::get(format!("{}/versions/{version_id}/index", self.ep.api)).max_response(super::sign::MAX_ENVELOPE);
        let r = self.api_client()?.send(req).map_err(|e| if e.code == ErrorCode::Network { super::offline() } else { e })?;
        if r.status != 200 {
            return Err(super::refusal(r.status, &r.body));
        }
        Ok(r.body)
    }
}

/// An envelope opened with the keys compiled in, and checked to be this version's.
fn open(ep: &Endpoints, body: &[u8], version_id: &str) -> Result<(PackIndex, Value)> {
    let (ix, raw) = super::sign::open(body, &ep.keys)?;
    if ix.crucible.as_ref().and_then(|c| c.version.as_deref()) != Some(version_id) {
        return Err(err(ErrorCode::HashMismatch, "This pack's index names another version."));
    }
    Ok((ix, raw))
}

fn index_path(dirs: &DataDirs, version_id: &str) -> PathBuf {
    root(dirs).join("indexes").join(format!("{version_id}.json"))
}

// Apply the same bound as the response reader before allocating for a cached index.
fn cached_envelope(file: impl std::io::Read) -> Option<Vec<u8>> {
    use std::io::Read;
    let mut body = Vec::new();
    file.take(super::sign::MAX_ENVELOPE + 1).read_to_end(&mut body).ok()?;
    (body.len() as u64 <= super::sign::MAX_ENVELOPE).then_some(body)
}

#[test]
fn oversized_cached_index_stops_after_one_extra_byte() {
    use std::io::Read;
    let mut file = std::io::repeat(b' ').take(super::sign::MAX_ENVELOPE * 2);
    assert!(cached_envelope(&mut file).is_none());
    assert_eq!(file.limit(), super::sign::MAX_ENVELOPE - 1);
}

/// A version's signed index: the kept copy when it opens and checks, else downloaded (and kept).
pub fn index_cached(dirs: &DataDirs, c: &Crucible, version_id: &str) -> Result<(PackIndex, Value)> {
    if !version_id_ok(version_id) {
        return Err(Error::invalid("not a Crucible version id"));
    }
    let path = index_path(dirs, version_id);
    if let Ok(file) = std::fs::File::open(&path)
        && let Some(body) = cached_envelope(file)
        && let Ok(got) = open(c.ep, &body, version_id)
    {
        // used now: the prune at the end of a check ([`prune_indexes`]) goes by when an index was last used
        let _ = std::fs::File::options().write(true).open(&path).and_then(|f| f.set_modified(SystemTime::now()));
        return Ok(got);
    }
    let body = c.index_body(version_id)?;
    let got = open(c.ep, &body, version_id)?;
    // a copy that cannot be kept costs the next check one download, not this one
    if let Some(d) = path.parent()
        && std::fs::create_dir_all(d).is_ok()
    {
        let _ = crate::util::write_atomic_exclusive(&path, &body);
    }
    Ok(got)
}

/// (0.2.0-dev.32.37) `<data>/crucible/indexes/` without end: the files no check used for [`INDEX_KEEP_SECS`] (by
/// mtime, which [`index_cached`] renews on every use) and all but the `keep` most recently used go. An index removed
/// is downloaded again when a pack names it. Count of files removed; an error is the caller's to ignore (a check never
/// fails over its prune).
fn prune_indexes(dirs: &DataDirs, keep: usize, now: SystemTime) -> std::io::Result<usize> {
    let dir = root(dirs).join("indexes");
    let mut files: Vec<(SystemTime, PathBuf)> = Vec::new();
    for e in std::fs::read_dir(&dir)?.flatten() {
        // only plain files: this folder holds nothing else of Kiln's (a leftover `.tmp` of a write goes too)
        if !e.file_type().is_ok_and(|t| t.is_file()) {
            continue;
        }
        let at = e.metadata().and_then(|m| m.modified()).unwrap_or(SystemTime::UNIX_EPOCH);
        files.push((at, e.path()));
    }
    // most recently used first
    files.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| a.1.cmp(&b.1)));
    let mut removed = 0;
    for (n, (at, path)) in files.iter().enumerate() {
        let old = now.duration_since(*at).is_ok_and(|age| age > Duration::from_secs(INDEX_KEEP_SECS));
        if (n >= keep || old) && std::fs::remove_file(path).is_ok() {
            removed += 1;
        }
    }
    Ok(removed)
}

// ================================================================================================= remembered answers

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Remembered {
    format: u32,
    /// `<kind>/<id>` -> the last answer for the installed copy it names.
    #[serde(default)]
    mods: BTreeMap<String, Entry>,
    /// (0.2.0-dev.32.37) When Crucible last answered 429 (unix seconds): no check asks again within [`MIN_ASK_SECS`],
    /// `refresh` included (it never gets around a request limit).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    limited_at: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Entry {
    /// When Crucible was asked (unix seconds).
    at: i64,
    /// The installed copy asked about.
    library_ref: LibraryRef,
    /// What was found; None: nothing newer.
    status: Option<ModUpdateStatus>,
}

fn remembered_path(dirs: &DataDirs) -> PathBuf {
    root(dirs).join("mod-updates.json")
}

fn key(r: &LibraryRef) -> String {
    format!("{}/{}", r.kind.as_str(), r.id)
}

fn load(dirs: &DataDirs) -> Remembered {
    crate::util::read_json::<Remembered>(&remembered_path(dirs)).ok().flatten().filter(|r| r.format == FORMAT).unwrap_or_default()
}

/// The remembered answer for this installed copy, marked stale when old (or `why` says the refresh failed).
fn recall(r: &Remembered, t: &Target, now: i64, why: Option<UnknownReason>) -> Option<ModUpdateStatus> {
    let e = r.mods.get(&key(&t.library_ref)).filter(|e| e.library_ref == t.library_ref)?;
    let s = e.status.clone()?;
    match why {
        Some(w) => Some(s.into_stale(w)),
        // an answer from "the future" (the clock was set back) is of unknown age: stale too
        None if now - e.at > crate::updates::STALE_AFTER_SECS || e.at > now => Some(s.into_stale(UnknownReason::Network)),
        None => Some(s),
    }
}

/// When Crucible was last asked about this installed copy (None: never, or about another version of the mod).
fn asked_at(r: &Remembered, t: &Target) -> Option<i64> {
    r.mods.get(&key(&t.library_ref)).filter(|e| e.library_ref == t.library_ref).map(|e| e.at)
}

// ================================================================================================= the provider

/// One pack version a check read.
struct Found {
    pack_id: String,
    pack_name: String,
    version_id: String,
    creator: Option<String>,
    installed: bool,
    url: Option<String>,
    index: PackIndex,
}

fn page(url: Option<&str>) -> Option<String> {
    url.filter(|u| u.starts_with(PAGE_PREFIX) && u.len() <= 300 && !u.chars().any(|c| c.is_whitespace() || matches!(c, '<' | '>' | '"' | '\'' | '\\')))
        .map(str::to_string)
}

/// Whether a mod can have a Crucible candidate at all: a pack's own layer never.
fn eligible(t: &Target) -> bool {
    !t.library_ref.id.starts_with(pack::LAYER_PREFIX) && !t.library_ref.id.starts_with(pack::PLAYER_LAYER_PREFIX)
        && SemVersion::try_parse(&t.library_ref.version).is_some()
}

/// The newest version of this mod among the packs read: (the pack, its mod), higher than the installed one. A pack the
/// player installed wins a tie.
fn best<'f>(t: &Target, found: &'f [Found]) -> Option<(&'f Found, &'f PackMod)> {
    let have = SemVersion::try_parse(&t.library_ref.version)?;
    let mut out: Option<(&Found, &PackMod, SemVersion)> = None;
    for f in found {
        for m in f.index.mods.iter().filter(|m| m.kind == t.library_ref.kind && m.id == t.library_ref.id && m.file.is_some() && m.hash != t.library_ref.hash) {
            let Some(v) = SemVersion::try_parse(&m.version) else { continue };
            if v.compare(&have) != std::cmp::Ordering::Greater {
                continue;
            }
            let better = match &out {
                None => true,
                Some((g, _, w)) => match v.compare(w) {
                    std::cmp::Ordering::Greater => true,
                    std::cmp::Ordering::Equal => f.installed && !g.installed,
                    std::cmp::Ordering::Less => false,
                },
            };
            if better {
                out = Some((f, m, v));
            }
        }
    }
    out.map(|(f, m, _)| (f, m))
}

fn status_of(t: &Target, f: &Found, m: &PackMod, now: i64) -> ModUpdateStatus {
    let file = m.file.clone().unwrap_or(StoredFile { sha256: String::new(), size: 0, url: None });
    let source = SourceInfo {
        provider: Provider::Crucible,
        destination: f.pack_name.clone(),
        origin: SourceOrigin::Crucible,
        authenticated: false,
        spec: None,
        crucible: Some(CrucibleSource {
            pack_id: f.pack_id.clone(),
            pack_name: f.pack_name.clone(),
            version_id: f.version_id.clone(),
            pack_version: short(&f.index.version, 64),
            creator: f.creator.clone(),
            credit: m.credit.clone().map(|c| pack::Credit { author: short(&c.author, 128), source: short(&c.source, 300), match_kind: c.match_kind }),
            installed: f.installed,
            size: file.size,
        }),
    };
    let mut s = ModUpdateStatus::new(t.library_ref.clone(), &t.name, Some(source)).with_state(UpdateState::Available);
    s.candidate_version = Some(m.version.clone());
    s.candidate_identity = Some(CandidateIdentity {
        release_id: Some(f.version_id.clone()),
        tag: None,
        asset_id: None,
        asset_name: m.name.as_deref().map(|n| short(n, 128)),
        artifact_sha256: Some(file.sha256),
        file_version_id: None,
    });
    s.compatibility = Compatibility::Unknown;
    // a search reads a few packs, never all of Crucible
    s.coverage = Coverage::Incomplete;
    s.checked_at = Some(crate::util::rfc3339(now));
    s.page_url = f.url.clone();
    s
}

/// Crucible as an update provider for the mods with no source of their own ([`UpdateProvider::check_unsourced`]).
pub struct CrucibleProvider<'a> {
    dirs: &'a DataDirs,
    client: Crucible<'a>,
    /// Public packs read per mod.
    pub search_packs: usize,
    /// Mods looked up by search in one check.
    pub search_mods: usize,
    pub budget: Duration,
    /// Kept indexes at most ([`INDEX_KEEP_MAX`]).
    pub keep_indexes: usize,
}

impl<'a> CrucibleProvider<'a> {
    pub fn new(dirs: &'a DataDirs, client: Crucible<'a>) -> CrucibleProvider<'a> {
        CrucibleProvider { dirs, client, search_packs: SEARCH_PACKS, search_mods: SEARCH_MODS, budget: BUDGET, keep_indexes: INDEX_KEEP_MAX }
    }

    /// Crucible is on in this build (a signing key is known).
    pub fn enabled(&self) -> bool {
        self.client.endpoints().enabled()
    }

    /// The newest version of every Crucible pack this player installed. Err: a failure that ends the asking ([`stops`]).
    fn installed_packs(&self, deadline: Instant, found: &mut Vec<Found>) -> Result<()> {
        let c = &self.client;
        for (_, inst) in pack::instances(self.dirs)? {
            let Some(cr) = &inst.crucible else { continue };
            let Some(pack_id) = cr.pack.as_deref() else { continue };
            if Instant::now() > deadline {
                break;
            }
            if found.iter().any(|f| f.pack_id == pack_id) {
                continue;
            }
            let head = match c.head(pack_id) {
                Ok(h) => h,
                Err(e) if stops(&e).is_some() => return Err(e),
                Err(_) => continue,
            };
            let Some(v) = head.version else { continue };
            // the pack's page view (title, owner, page): nice to have, but a 429 here ends the asking as anywhere else
            let view: Option<CruciblePack> = match c.call(Method::Get, &format!("/packs/{pack_id}"), None, false) {
                Ok(p) => p.get("pack").and_then(|p| serde_json::from_value(p.clone()).ok()),
                Err(e) if stops(&e).is_some() => return Err(e),
                Err(_) => None,
            };
            let (index, _) = match index_cached(self.dirs, c, &v.id) {
                Ok(x) => x,
                Err(e) if stops(&e).is_some() => return Err(e),
                Err(_) => continue,
            };
            let title = view.as_ref().map(|p| p.title.clone()).filter(|t| !t.trim().is_empty()).unwrap_or_else(|| if head.title.trim().is_empty() { inst.name.clone() } else { head.title.clone() });
            let url = page(view.as_ref().map(|p| p.url.as_str()))
                .or_else(|| cr.code.as_deref().and_then(|code| page(Some(&format!("{PAGE_PREFIX}p/{}", code.replace('-', ""))))));
            found.push(Found {
                pack_id: pack_id.to_string(),
                pack_name: short(&title, 128),
                version_id: v.id,
                creator: view.and_then(|p| p.owner).map(|o| short(&o.name, 64)).filter(|n| !n.is_empty()),
                installed: true,
                url,
                index,
            });
        }
        Ok(())
    }

    /// Public packs that name this mod (Crucible's search over pack titles, descriptions and mod names): the first
    /// few not read yet. Ok(true): searched; Ok(false): no answer (the search was refused, or the time budget ran out
    /// before its packs were read), so what an earlier check found stays. Err: a failure that ends the asking ([`stops`]).
    fn search(&self, t: &Target, deadline: Instant, found: &mut Vec<Found>) -> Result<bool> {
        let c = &self.client;
        let q = if t.name.trim().is_empty() { t.library_ref.id.clone() } else { short(&t.name, 100) };
        let v = match c.call(Method::Get, &format!("/search?q={}", query_escape(&q)), None, false) {
            Ok(v) => v,
            Err(e) if stops(&e).is_some() => return Err(e),
            Err(_) => return Ok(false),
        };
        let packs: Vec<CruciblePack> = v.get("packs").and_then(|p| serde_json::from_value(p.clone()).ok()).unwrap_or_default();
        let mut read = 0;
        for p in packs {
            if read >= self.search_packs {
                break;
            }
            // (0.2.0-dev.32.37) out of time with packs left to read: no answer. Before, the mod was remembered as having
            // nothing newer, which dropped a candidate an earlier check had found.
            if Instant::now() > deadline {
                return Ok(false);
            }
            let Some(vid) = p.latest.clone() else { continue };
            if found.iter().any(|f| f.pack_id == p.id || f.version_id == vid) {
                continue;
            }
            read += 1;
            let (index, _) = match index_cached(self.dirs, c, &vid) {
                Ok(x) => x,
                Err(e) if stops(&e).is_some() => return Err(e),
                Err(_) => continue,
            };
            let name = if p.title.trim().is_empty() { index.name.clone() } else { p.title.clone() };
            found.push(Found {
                pack_id: p.id.clone(),
                pack_name: short(&name, 128),
                version_id: vid,
                creator: p.owner.as_ref().map(|o| short(&o.name, 64)).filter(|n| !n.is_empty()),
                installed: false,
                url: page(Some(&p.url)),
                index,
            });
        }
        Ok(true)
    }
}

impl UpdateProvider for CrucibleProvider<'_> {
    fn provider(&self) -> Provider {
        Provider::Crucible
    }

    /// No mod has Crucible as its own source: nothing is ever handed here.
    fn check(&self, items: &[CheckItem], _: &CheckOptions, _: &mut dyn Progress) -> Result<Vec<ModUpdateStatus>> {
        Ok(items.iter().map(|i| i.status(false).with_state(UpdateState::Disabled)).collect())
    }

    fn check_unsourced(&self, targets: &[Target], opts: &CheckOptions, progress: &mut dyn Progress) -> Result<Vec<Option<ModUpdateStatus>>> {
        if !self.enabled() || targets.is_empty() {
            return Ok(vec![None; targets.len()]);
        }
        let mut memory = load(self.dirs);
        // (0.2.0-dev.32.37) how long an answer stands before Crucible is asked again: a day for the daily check, a
        // minute for `refresh`, ten minutes for a check the player starts (it used to ask every time)
        let window = if opts.automatic { crate::updates::STALE_AFTER_SECS } else if opts.refresh { MIN_REFRESH_SECS } else { MIN_ASK_SECS };
        let fresh = |t: &Target| asked_at(&memory, t).is_some_and(|at| at <= opts.now && opts.now - at < window);
        // offline: what was found before, nothing asked
        let ask: Vec<bool> = targets.iter().map(|t| !opts.offline && eligible(t) && !fresh(t)).collect();
        if !ask.iter().any(|a| *a) {
            return Ok(targets.iter().map(|t| if eligible(t) { recall(&memory, t, opts.now, None) } else { None }).collect());
        }
        // Crucible said "slow down" a moment ago: nothing asked, the mods that were due show their answers stale
        if memory.limited_at.is_some_and(|at| at <= opts.now && opts.now - at < MIN_ASK_SECS) {
            let why = |i: usize| if ask[i] { Some(UnknownReason::RateLimited) } else { None };
            return Ok(targets.iter().enumerate().map(|(i, t)| if eligible(t) { recall(&memory, t, opts.now, why(i)) } else { None }).collect());
        }
        progress.report(None, "looking for mod updates in Crucible packs");
        let deadline = Instant::now() + self.budget;
        let mut found = Vec::new();
        // only a failure that ends the asking stops the check; anything else costs the installed packs, not the search
        let mut stop: Option<UnknownReason> = self.installed_packs(deadline, &mut found).err().and_then(|e| stops(&e));
        // (0.2.0-dev.32.37) the least recently asked first (never asked first, then Library order): with more mods
        // than one check searches, each gets its turn instead of always the first SEARCH_MODS of the Library
        let mut order: Vec<usize> = (0..targets.len()).filter(|&i| ask[i]).collect();
        order.sort_by_key(|&i| asked_at(&memory, &targets[i]).unwrap_or(i64::MIN));
        let mut asked = vec![false; targets.len()];
        let mut searched = 0;
        for i in order {
            if stop.is_some() {
                break;
            }
            if progress.canceled() {
                return Err(err(ErrorCode::Canceled, "canceled"));
            }
            let t = &targets[i];
            if best(t, &found).is_none() {
                if searched >= self.search_mods || Instant::now() > deadline {
                    continue;
                }
                searched += 1;
                match self.search(t, deadline, &mut found) {
                    Ok(true) => {}
                    Ok(false) => continue,
                    Err(e) => {
                        stop = Some(stops(&e).unwrap_or(UnknownReason::Network));
                        continue;
                    }
                }
            }
            asked[i] = true;
        }
        let mut out = Vec::with_capacity(targets.len());
        let mut changed = false;
        for (i, t) in targets.iter().enumerate() {
            if !eligible(t) {
                out.push(None);
                continue;
            }
            if !asked[i] {
                // not asked now: what an earlier check found, stale when the asking ended over Crucible
                out.push(recall(&memory, t, opts.now, if ask[i] { stop } else { None }));
                continue;
            }
            let s = best(t, &found).map(|(f, m)| status_of(t, f, m, opts.now));
            memory.mods.insert(key(&t.library_ref), Entry { at: opts.now, library_ref: t.library_ref.clone(), status: s.clone() });
            changed = true;
            out.push(s);
        }
        // a check never fails over its prune
        let _ = prune_indexes(self.dirs, self.keep_indexes, SystemTime::now());
        if stop == Some(UnknownReason::RateLimited) {
            memory.limited_at = Some(opts.now);
            changed = true;
        } else if stop.is_none() && memory.limited_at.take().is_some() {
            changed = true;
        }
        if changed {
            memory.format = FORMAT;
            // what Crucible was asked about: mods no longer in the Library are forgotten
            memory.mods.retain(|k, _| targets.iter().any(|t| &key(&t.library_ref) == k));
            let path = remembered_path(self.dirs);
            std::fs::create_dir_all(root(self.dirs)).map_err(crate::util::io_at(&root(self.dirs), "creating"))?;
            crate::util::write_json_atomic(&path, &memory)?;
        }
        Ok(out)
    }
}

// ================================================================================================= install

/// The player's "Install" of a Crucible candidate.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstallRequest {
    pub kind: ModKind,
    pub id: String,
    /// The pack version the notice named (pv_...).
    pub version_id: String,
    /// The archive the notice named (its sha256): an index that names another one is refused.
    pub sha256: String,
    /// The player's second yes ([`TrustReason`]): to a copy from a pack they did not install, or one whose authors
    /// differ from the installed version's or are not known.
    #[serde(default)]
    pub accept_authors: bool,
}

/// (0.2.0-dev.32.37) Why an install needs the player's second yes (`conflict`, `detail.reason`). Manifest authors are
/// the mod's own words, which a stranger's pack can copy, so equal lists alone never vouch for a copy: only a pack the
/// player installed (its creator trusted once) whose copy names the same, known authors as the installed version needs
/// none. When several apply, the first here is the one named.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum TrustReason {
    /// Both versions name authors, and not the same ones.
    Authors,
    /// The installed version or the new one names nobody (or its manifest cannot be read).
    Unknown,
    /// The pack was found by Crucible's public search: the player never installed it.
    NotInstalled,
}

impl TrustReason {
    pub fn as_str(self) -> &'static str {
        match self {
            TrustReason::Authors => "authors",
            TrustReason::Unknown => "unknown",
            TrustReason::NotInstalled => "not-installed",
        }
    }
}

/// The second yes an install needs, if any ([`TrustReason`]).
fn second_yes(from_installed_pack: bool, installed: &Option<Vec<String>>, candidate: &Option<Vec<String>>) -> Option<TrustReason> {
    match (installed, candidate) {
        (Some(a), Some(b)) if a != b => Some(TrustReason::Authors),
        (None, _) | (_, None) => Some(TrustReason::Unknown),
        _ if !from_installed_pack => Some(TrustReason::NotInstalled),
        _ => None,
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstallResult {
    /// The installed version before.
    pub from: LibraryRef,
    /// The new version, now in the Library (profiles are not changed: the player picks "Use <version>").
    pub library_ref: LibraryRef,
    /// The Library did not have it before.
    pub imported: bool,
    /// Bytes downloaded now.
    pub downloaded: u64,
    /// The new manifest names other authors than the installed one, or either names nobody (the player accepted that).
    pub authors_changed: bool,
}

/// Authors as a manifest names them (`authors`, a list or one name, or `author`), compared without case. None: the
/// manifest names nobody (or there is none).
#[doc(hidden)]
pub fn authors_of(v: &Value) -> Option<Vec<String>> {
    let mut out: Vec<String> = Vec::new();
    for k in ["authors", "author"] {
        match v.get(k) {
            Some(Value::String(s)) => out.push(s.clone()),
            Some(Value::Array(a)) => out.extend(a.iter().filter_map(Value::as_str).map(str::to_string)),
            _ => {}
        }
    }
    let mut out: Vec<String> = out.iter().map(|s| s.trim().to_lowercase()).filter(|s| !s.is_empty()).collect();
    out.sort();
    out.dedup();
    (!out.is_empty()).then_some(out)
}

/// The manifest file a mod of this kind is known by (what `library::detect` reads): another file name never stands in.
fn manifest_name(kind: ModKind) -> &'static str {
    match kind {
        ModKind::Kiln => crate::manifest::KILN_MANIFEST,
        ModKind::Native => crate::manifest::NATIVE_MANIFEST,
        _ => "mod.json",
    }
}

/// The authors the manifest at the root of a mod's archive names (its kind's manifest file). (0.2.0-dev.32.37) A Kiln
/// mod packaged as `.kiln` may be stored with the package alone at the root (`<id>.kiln`, no kiln.mod.json): then the
/// package is copied out (nothing else; at most `cap` bytes) into a temp folder under `<data>/crucible/` and its
/// manifest read as the host reads it (`mod_package::manifest`, which checks the whole zip first). A package that names
/// another mod says nothing about this one. None: no manifest, or it names nobody.
#[cfg(feature = "zip")]
fn archive_authors(dirs: &DataDirs, path: &Path, kind: ModKind, id: &str, cap: u64) -> Option<Vec<String>> {
    use std::io::Read;
    let mut z = pack::open_pack_zip(path).ok()?;
    if let Ok(e) = z.by_name(manifest_name(kind)) {
        let size = e.size();
        if size > 1 << 20 { return None; }
        let mut bytes = Vec::new();
        crate::quick::copy_zip_entry(e, &mut bytes, size, &mut crate::task::NoProgress, "Reading authors").ok()?;
        let v: Value = crate::jsonc::parse(std::str::from_utf8(&bytes).ok()?).ok()?;
        return authors_of(&v);
    }
    if kind != ModKind::Kiln {
        return None;
    }
    let name = crate::mod_package::filename(id);
    let mut e = z.by_name(&name).ok()?;
    let size = e.size();
    if e.is_dir() || size > cap {
        return None;
    }
    let parent = root(dirs);
    let tmp = crate::library::TempDir::scratch_checked(&parent, "mod-update-package",
        || crate::mod_size::room(&parent, size, 0, false, 1)).ok()?;
    let package = tmp.path().join(&name);
    let mut out = std::fs::File::create_new(&package).ok()?;
    // one byte past the declared size: a dishonest size is caught without reading on
    if std::io::copy(&mut e.by_ref().take(size.saturating_add(1)), &mut out).ok()? != size {
        return None;
    }
    drop(out);
    let m = crate::mod_package::manifest(&package).ok()?;
    if m.id != id {
        return None;
    }
    authors_of(&serde_json::json!({ "authors": m.authors }))
}

/// Installs a Crucible candidate into the Library: the pack's signed index read again, the archive it names
/// downloaded (size and sha256 checked) into `<data>/crucible/cache/f/`, the second yes asked for when needed
/// ([`TrustReason`]), then imported as a pack's mods are (every kdh1 checked). Refused for a mod that has a source of
/// its own, for a version that is not newer, for an index that names another archive, and, without `accept_authors`,
/// with `conflict` (detail `{installed, candidate, reason}`: both author lists, None for nobody, and the reason).
#[cfg(feature = "zip")]
pub fn install(dirs: &DataDirs, c: &Crucible, req: &InstallRequest, progress: &mut dyn Progress) -> Result<InstallResult> {
    if !c.endpoints().enabled() {
        return Err(err(ErrorCode::Unsupported, "Crucible is not available in this version of Kiln yet."));
    }
    let target = crate::updates::coordinator::targets(dirs)?.into_iter().find(|t| t.library_ref.kind == req.kind && t.library_ref.id == req.id)
        .ok_or_else(|| Error::not_found(format!("{} is not in the library.", req.id)))?;
    // a mod with a source of its own is checked there, never against someone else's pack
    let receipts = crate::updates::receipt::load(dirs)?;
    let own = target.authored.is_some() || receipts.manual(req.kind, &req.id).is_some()
        || receipts.receipt(&target.library_ref).and_then(crate::updates::SourceReceipt::source).is_some()
        || receipts.source(req.kind, &req.id).is_some();
    if own {
        return Err(err(ErrorCode::Refused, format!("{} has an update source of its own: it is updated from there, not from a Crucible pack.", target.name)));
    }
    progress.report(Some(0.0), "reading the pack");
    let (ix, raw) = index_cached(dirs, c, &req.version_id)?;
    let m = ix.mods.iter().find(|m| m.kind == req.kind && m.id == req.id && m.file.as_ref().is_some_and(|f| f.sha256 == req.sha256))
        .ok_or_else(|| err(ErrorCode::NotFound, "This pack no longer carries that version of the mod. Check for updates again."))?.clone();
    let file = m.file.clone().unwrap_or(StoredFile { sha256: String::new(), size: 0, url: None });
    let newer = SemVersion::try_parse(&m.version).zip(SemVersion::try_parse(&target.library_ref.version))
        .is_some_and(|(n, o)| n.compare(&o) == std::cmp::Ordering::Greater);
    if !newer {
        return Err(err(ErrorCode::Refused, format!("{} {} is not newer than the installed {}.", target.name, m.version, target.library_ref.version)));
    }
    let mut got = 0u64;
    let (archives, downloaded) = super::download_parts(dirs, c, &ix, &raw, &[(m.id.clone(), file.clone())], file.size, &mut got, progress)?;
    let archive = archives.get(&file.sha256).cloned().ok_or_else(|| err(ErrorCode::Internal, "the archive was not downloaded"))?;
    // the authors of the installed version and of the new one
    let installed = crate::library::list(dirs, Some(req.kind))?.into_iter().find(|e| e.id == req.id)
        .and_then(|e| e.versions.into_iter().find(|v| v.version == target.library_ref.version && v.hash == target.library_ref.hash))
        .and_then(|v| v.manifest).as_ref().and_then(authors_of);
    let candidate = archive_authors(dirs, &archive, req.kind, &req.id, crate::mod_size::FILE);
    // (0.2.0-dev.32.37) whether the player installed this pack: from their instances and the pack the signed index
    // names, never from the request (or the notice)
    let pack_id = ix.crucible.as_ref().and_then(|c| c.pack.clone());
    let from_installed_pack = pack_id.is_some_and(|id| pack::instances(dirs).unwrap_or_default().iter()
        .any(|(_, i)| i.crucible.as_ref().and_then(|c| c.pack.as_deref()) == Some(id.as_str())));
    let authors_changed = installed.is_none() || installed != candidate;
    if let Some(why) = second_yes(from_installed_pack, &installed, &candidate)
        && !req.accept_authors
    {
        let msg = match why {
            TrustReason::Authors => format!("{} {} from this pack names other authors than the version you have. Install it only if you trust the pack.", target.name, m.version),
            TrustReason::Unknown => format!("{} {} from this pack, or the version you have, names no authors: Kiln can't tell whether they are the same people. Install it only if you trust the pack.", target.name, m.version),
            TrustReason::NotInstalled => format!("{} {} comes from a public pack you haven't installed, and anyone can write any author's name into a mod. Install it only if you trust the pack.", target.name, m.version),
        };
        return Err(err(ErrorCode::Conflict, msg).with_detail(serde_json::json!({ "installed": installed, "candidate": candidate, "reason": why })));
    }
    progress.report(Some(0.82), "checking the mod");
    // a pack of this one mod: the Library's import of a pack's mods checks its kdh1 as for any pack
    let mut one = ix.clone();
    one.mods = vec![m.clone()];
    one.layer = None;
    one.overrides = Vec::new();
    one.server = None;
    one.dropins = Vec::new();
    one.order.kiln.retain(|id| m.kind == ModKind::Kiln && *id == m.id);
    one.order.late.retain(|id| m.kind == ModKind::Native && *id == m.id);
    let out = root(dirs).join("packs").join(format!("{}.{}-{}.mod.{}", req.version_id, m.kind.as_str(), crate::hash::hex(&crate::util::random_bytes::<4>()?), pack::EXTENSION));
    let done = pack::assemble_for(dirs, &one, &|_| false, &archives, &BTreeMap::new(), &out);
    let imported = done.and_then(|a| {
        let want = |x: &PackMod| x.kind == m.kind && x.id == m.id;
        pack::import_pack_mods(dirs, &a.file, Some(&a.sha256), &want, progress)
    });
    let _ = std::fs::remove_file(&out);
    let (_, new_refs) = imported?;
    let library_ref = m.library_ref();
    // the archive this entry came from: a receipt with no source (a hand import's), so it stays a mod without one
    let _ = crate::updates::receipt::capture_archive(dirs, std::slice::from_ref(&library_ref), &file.sha256);
    progress.report(Some(1.0), "in the Library");
    Ok(InstallResult { from: target.library_ref, imported: new_refs.iter().any(|r| r == &library_ref), library_ref, downloaded, authors_changed })
}

#[cfg(not(feature = "zip"))]
pub fn install(dirs: &DataDirs, c: &Crucible, req: &InstallRequest, progress: &mut dyn Progress) -> Result<InstallResult> {
    let _ = (dirs, c, req, progress);
    Err(err(ErrorCode::Unsupported, "kiln-manage was built without the zip feature"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn authors_compare_without_case_order_or_blanks() {
        let a = authors_of(&serde_json::json!({ "authors": ["Ember", " fox "] }));
        let b = authors_of(&serde_json::json!({ "authors": ["FOX", "ember", ""] }));
        assert_eq!(a, b);
        assert_eq!(authors_of(&serde_json::json!({ "author": "Ember" })), Some(vec!["ember".to_string()]));
        assert_eq!(authors_of(&serde_json::json!({ "authors": "Ember" })), Some(vec!["ember".to_string()]));
        assert_eq!(authors_of(&serde_json::json!({ "id": "x" })), None);
        assert_ne!(a, authors_of(&serde_json::json!({ "authors": ["Mallory"] })));
    }

    /// (0.2.0-dev.32.37) Equal author lists are no proof on their own (anyone can copy them): no second yes only for a
    /// pack the player installed whose copy names the same, known authors.
    #[test]
    fn the_second_yes_is_skipped_only_for_an_installed_pack_with_the_same_known_authors() {
        let (e, m) = (Some(vec!["ember".to_string()]), Some(vec!["mallory".to_string()]));
        assert_eq!(second_yes(true, &e, &e), None);
        assert_eq!(second_yes(false, &e, &e), Some(TrustReason::NotInstalled));
        assert_eq!(second_yes(true, &e, &m), Some(TrustReason::Authors));
        assert_eq!(second_yes(false, &e, &m), Some(TrustReason::Authors));
        assert_eq!(second_yes(true, &None, &None), Some(TrustReason::Unknown));
        assert_eq!(second_yes(true, &e, &None), Some(TrustReason::Unknown));
        assert_eq!(second_yes(false, &None, &e), Some(TrustReason::Unknown));
        assert_eq!(serde_json::to_value(TrustReason::NotInstalled).unwrap(), serde_json::json!(TrustReason::NotInstalled.as_str()));
        assert_eq!(serde_json::to_value(TrustReason::NotInstalled).unwrap(), "not-installed");
    }

    /// (0.2.0-dev.32.37) A packaged mod's archive with `<id>.kiln` at its root and no kiln.mod.json: the package's own
    /// manifest names the authors (before: "nobody", so always the second yes). Bounded, nothing left behind, and a
    /// package of another mod, a damaged one or another kind's archive says nothing.
    #[test]
    fn a_packaged_mod_stored_without_a_root_manifest_is_read_from_its_package() {
        use std::io::Write;
        let t = std::env::temp_dir().join(format!("km-mu-package-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        std::fs::create_dir_all(&t).unwrap();
        let dirs = DataDirs::at(t.join("data"));
        let zip = |name: &str, entries: &[(&str, &[u8])]| {
            let path = t.join(name);
            let mut z = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
            for (n, b) in entries {
                z.start_file(*n, zip::write::SimpleFileOptions::default()).unwrap();
                z.write_all(b).unwrap();
            }
            z.finish().unwrap();
            path
        };
        let manifest = |id: &str, authors: &str| format!(r#"{{ "id": "{id}", "name": "Alpha", "version": "1.1.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both", "authors": {authors} }}"#);
        let package = std::fs::read(zip("alpha.kiln", &[("kiln.mod.json", manifest("alpha", r#"["Ember", "Fox"]"#).as_bytes()), ("M.dll", b"code")])).unwrap();
        let archive = zip("a.zip", &[("alpha.kiln", &package)]);
        assert_eq!(archive_authors(&dirs, &archive, ModKind::Kiln, "alpha", u64::MAX), Some(vec!["ember".to_string(), "fox".to_string()]));
        assert!(std::fs::read_dir(dirs.root.join("crucible")).unwrap().next().is_none(), "the copy is gone");
        // larger than allowed: not copied
        assert_eq!(archive_authors(&dirs, &archive, ModKind::Kiln, "alpha", package.len() as u64 - 1), None);
        // another mod's id, another kind: nothing
        assert_eq!(archive_authors(&dirs, &archive, ModKind::Kiln, "beta", u64::MAX), None);
        assert_eq!(archive_authors(&dirs, &archive, ModKind::Native, "alpha", u64::MAX), None);
        // a package that says it is another mod, one that is no zip
        let beta = std::fs::read(zip("beta.kiln", &[("kiln.mod.json", manifest("beta", r#"["Ember"]"#).as_bytes())])).unwrap();
        assert_eq!(archive_authors(&dirs, &zip("b.zip", &[("alpha.kiln", &beta)]), ModKind::Kiln, "alpha", u64::MAX), None);
        assert_eq!(archive_authors(&dirs, &zip("c.zip", &[("alpha.kiln", b"no zip")]), ModKind::Kiln, "alpha", u64::MAX), None);
        // a root manifest is the one read when there is one; a manifest of another kind's name never stands in
        let both = zip("d.zip", &[("kiln.mod.json", manifest("alpha", r#"["Wren"]"#).as_bytes()), ("alpha.kiln", &package)]);
        assert_eq!(archive_authors(&dirs, &both, ModKind::Kiln, "alpha", u64::MAX), Some(vec!["wren".to_string()]));
        // A prefix that parses must not stand in for an unreadable author's manifest.
        let mut prefix = manifest("alpha", r#"["Wren"]"#).into_bytes();
        prefix.resize(1 << 20, b' ');
        prefix.push(b'!');
        let oversized = zip("long.zip", &[("kiln.mod.json", &prefix)]);
        assert_eq!(archive_authors(&dirs, &oversized, ModKind::Kiln, "alpha", u64::MAX), None);
        let emf = zip("e.zip", &[("mod.json", br#"{ "authors": ["Wren"] }"#)]);
        assert_eq!(archive_authors(&dirs, &emf, ModKind::Kiln, "alpha", u64::MAX), None);
        let _ = std::fs::remove_dir_all(&t);
    }

    #[test]
    fn queries_and_pages_are_plain() {
        assert_eq!(query_escape("Lantern Glow&x=1"), "Lantern%20Glow%26x%3D1");
        assert_eq!(page(Some("https://frostdev.io/kiln/crucible/p/H7QK3MZP")).as_deref(), Some("https://frostdev.io/kiln/crucible/p/H7QK3MZP"));
        assert_eq!(page(Some("https://evil.example/kiln/crucible/p/x")), None);
        assert_eq!(page(Some("https://frostdev.io/kiln/crucible/p/x\"onload")), None);
    }
}
