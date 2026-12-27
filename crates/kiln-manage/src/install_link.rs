//! "Install with Kiln" links for one `.kiln` mod at an https address (docs/kiln/launcher/install-links.md).
//!
//! - **The link**: `kiln://mod?url=<the https address, percent-encoded>[&sha256=<64 hex>]` ([`parse`]). Strict: at most
//!   [`MAX_LINK_BYTES`], printable ASCII without the characters that could leave a quoted command line, no fragment,
//!   exactly the keys `url` (once) and `sha256` (at most once), the address decoded once and then held to
//!   [`crate::net::policy::parse_url`] (https on 443, a public DNS name, no user info). Nothing in it names the mod:
//!   the name, version and authors shown come from the package's own manifest after the download.
//! - **The bridge**: the shareable https form, a static page at [`BRIDGE`] (`?mod=<address>[&sha256=]` or
//!   `?pack=<code or slug>`) that opens the `kiln:` link ([`from_bridge`] reads it back into that link).
//! - **Sites**: which hosts a link may download from ([`Sites`], `<data>/mod-links.json`): any public https host (the
//!   default) or only the sites Kiln knows ([`KNOWN_SITES`]) and the ones the player added. The owner's choice; both
//!   positions work.
//! - **The download** ([`fetch`]): only after the player asked for it, each hop through [`crate::net::Client`] with a
//!   one-host policy and no credential, every redirect checked by the same rules (at most [`MAX_REDIRECTS`]), the body
//!   hashed as it arrives into `<data>/state/mod-links/<id>/`, the link's `sha256` compared, then
//!   [`crate::mod_package::validate`] and the manifest. The install is the ordinary `.kiln` add (`quick::add` through
//!   the launcher's `library_add`), never a second path; [`ready`] gives the reviewed file's path once its hash still
//!   matches.

use crate::manifest::Side;
use crate::net::{self, Client, Policy, Request, Transport, Url};
use crate::paths::DataDirs;
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use sha2::Digest;
use std::io::Write;
use std::path::{Path, PathBuf};

/// The start of every mod link (compared without case).
pub const PREFIX: &str = "kiln://mod?";
/// The longest mod link accepted (bytes).
pub const MAX_LINK_BYTES: usize = 2048;
/// The largest file a link downloads: a bound for the disk, matching the 4 GiB import limit.
pub const MAX_PACKAGE_BYTES: u64 = crate::quick::MAX_IMPORT_BYTES;
/// Redirects followed for one link (GitHub's `releases/latest/download/<file>` takes two).
pub const MAX_REDIRECTS: usize = 3;
/// The bridge page: the https address any page, README or chat can carry. With the slash: the site answers
/// `/install` with a redirect to `/install/`, one hop the printed link need not take.
pub const BRIDGE: &str = "https://kiln.nexus/install/";
const BRIDGE_HOSTS: [&str; 2] = ["kiln.nexus", "www.kiln.nexus"];
const BRIDGE_PATHS: [&str; 3] = ["/install", "/install/", "/install/index.html"];
/// The player's site rules, beside settings.json.
pub const SITES_FILE: &str = "mod-links.json";
/// Where downloads wait for the player's answer, under `<data>/state/`.
const STAGING: &str = "mod-links";
/// A staged download's file name (the Library takes a `.kiln` by its extension; the package's id names it there).
const STAGED_NAME: &str = "mod.kiln";

/// Sites Kiln knows, each with the hosts it hands its files to by a redirect (reached only from that site).
pub const KNOWN_SITES: &[(&str, &[&str])] = &[
    ("github.com", &["objects.githubusercontent.com", "release-assets.githubusercontent.com"]),
    ("codeberg.org", &[]),
    ("gitlab.com", &[]),
    ("frostdev.io", &[]),
    ("cdn.frostdev.io", &[]),
    ("kiln.nexus", &[]),
];

// ================================================================================================= the link

/// A mod link that passed [`parse`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ModLink {
    /// The file's address.
    pub url: Url,
    /// The file's SHA-256 the link pins (lower case), if it does.
    pub sha256: Option<String>,
}

impl ModLink {
    pub fn host(&self) -> &str {
        &self.url.host
    }

    /// The link in its canonical form (`kiln://mod?url=<encoded>[&sha256=]`).
    pub fn to_link(&self) -> String {
        format!("{PREFIX}url={}{}", encode(&self.url.wire()), self.pin_part())
    }

    /// The bridge page's address for this link.
    pub fn to_bridge(&self) -> String {
        format!("{BRIDGE}?mod={}{}", encode(&self.url.wire()), self.pin_part())
    }

    fn pin_part(&self) -> String {
        self.sha256.as_ref().map(|s| format!("&sha256={s}")).unwrap_or_default()
    }
}

fn invalid(why: impl std::fmt::Display) -> Error {
    Error::invalid(format!("This Kiln mod link is not valid: {why}. Ask for a new link."))
}

/// Characters a link never has: anything but printable ASCII, and the ones that could end a quoted command-line
/// argument or that no browser sends unescaped.
fn forbidden(b: u8) -> bool {
    !(0x21..=0x7e).contains(&b) || b"\"<>\\^`{|}#".contains(&b)
}

/// Reads a `kiln://mod?...` link, strictly (see the module).
pub fn parse(link: &str) -> Result<ModLink> {
    if link.len() > MAX_LINK_BYTES {
        return Err(invalid("it is too long"));
    }
    if link.bytes().any(forbidden) {
        return Err(invalid("it has a space or a character a link may not have"));
    }
    if !link.get(..PREFIX.len()).is_some_and(|p| p.eq_ignore_ascii_case(PREFIX)) {
        return Err(invalid("it is not a kiln://mod link"));
    }
    params(&link[PREFIX.len()..], "url")
}

/// A supported mod link (what the link inbox takes).
pub fn accepted(link: &str) -> bool {
    parse(link).is_ok()
}

/// `<url_key>=<encoded address>&sha256=<hex>` in either order: each known key once, nothing else.
fn params(query: &str, url_key: &str) -> Result<ModLink> {
    let mut url = None;
    let mut sha256 = None;
    for part in query.split('&') {
        let (key, value) = part.split_once('=').ok_or_else(|| invalid("a part of it has no value"))?;
        if value.is_empty() {
            return Err(invalid(format!("its {key} is empty")));
        }
        if key == url_key {
            if url.replace(decode(value).ok_or_else(|| invalid("its address is not encoded correctly"))?).is_some() {
                return Err(invalid("it names two addresses"));
            }
        } else if key == "sha256" {
            if value.len() != 64 || !value.bytes().all(|b| b.is_ascii_hexdigit()) {
                return Err(invalid("its sha256 is not 64 hex digits"));
            }
            if sha256.replace(value.to_ascii_lowercase()).is_some() {
                return Err(invalid("it has two checksums"));
            }
        } else {
            return Err(invalid("it has a part this version of Kiln does not know (update Kiln)"));
        }
    }
    let url = url.ok_or_else(|| invalid("it names no address"))?;
    let url = net::policy::parse_url(&url).map_err(|e| invalid(e.message.trim_end_matches('.').to_lowercase()))?;
    Ok(ModLink { url, sha256 })
}

/// Percent-decoding, once: `%` and two hex digits; the result must be printable ASCII. `+` stays `+`.
fn decode(value: &str) -> Option<String> {
    let b = value.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        if b[i] == b'%' {
            let hex = b.get(i + 1..i + 3)?;
            if !hex.iter().all(u8::is_ascii_hexdigit) {
                return None;
            }
            out.push(u8::from_str_radix(std::str::from_utf8(hex).ok()?, 16).ok()?);
            i += 3;
        } else {
            out.push(b[i]);
            i += 1;
        }
    }
    let s = String::from_utf8(out).ok()?;
    s.bytes().all(|c| (0x21..=0x7e).contains(&c)).then_some(s)
}

/// `encodeURIComponent`: letters, digits and `-_.!~*'()` stay, every other byte is `%XX`.
pub fn encode(text: &str) -> String {
    let mut out = String::with_capacity(text.len() * 3);
    for b in text.bytes() {
        if b.is_ascii_alphanumeric() || b"-_.!~*'()".contains(&b) {
            out.push(b as char);
        } else {
            out.push_str(&format!("%{b:02X}"));
        }
    }
    out
}

/// The `kiln:` link a bridge address carries (`https://kiln.nexus/install/?mod=...` -> `kiln://mod?url=...`,
/// `?pack=H7QK-3MZP` -> `kiln://crucible/H7QK3MZP`, `?pack=<slug>` -> `kiln://crucible/pack/<slug>`), or None for
/// anything else. A pack code is in capitals ([`link_code`]); `?pack=ember-run` is the pack named ember-run. The same
/// rules as [`parse`]; for a paste field, never for a link the OS hands over.
pub fn from_bridge(text: &str) -> Option<String> {
    // ASCII white space only (the bridge page does the same): any other is a character a link may not have
    let t = text.trim_matches(|c: char| c.is_ascii_whitespace());
    if t.len() > MAX_LINK_BYTES || t.bytes().any(forbidden) {
        return None;
    }
    let rest = t.get(..8).filter(|p| p.eq_ignore_ascii_case("https://")).map(|_| &t[8..])?;
    let (place, query) = rest.split_once('?')?;
    let (host, path) = place.split_at(place.find('/').unwrap_or(place.len()));
    if !BRIDGE_HOSTS.iter().any(|h| h.eq_ignore_ascii_case(host)) || !BRIDGE_PATHS.contains(&path) {
        return None;
    }
    if let Some(pack) = query.strip_prefix("pack=") {
        if let Some(code) = link_code(pack) {
            return Some(format!("kiln://crucible/{code}"));
        }
        return match crate::crucible::parse_target(&format!("kiln://crucible/pack/{pack}")) {
            Some(crate::crucible::Target::Pack(slug)) if slug == pack => Some(format!("kiln://crucible/pack/{slug}")),
            _ => None,
        };
    }
    // the link it carries re-encodes the address: one written plainly in the bridge address can come out longer than a
    // link may be, and the launcher would refuse it
    params(query, "mod").ok().map(|l| l.to_link()).filter(|l| l.len() <= MAX_LINK_BYTES)
}

/// A Crucible code in a link, as the site writes it: capitals, `H7QK-3MZP` or `H7QK3MZP`. Anything with a small letter
/// is a pack name (`ember-run` is never the code EMBE-RRUN). The lenient reading ([`crate::crucible::parse_code`]: any
/// case, spaces, no dash) is for the code box a person types in, never for a link. The bridge page's `linkCode`.
fn link_code(value: &str) -> Option<String> {
    let s = match value.as_bytes() {
        [_, _, _, _, b'-', _, _, _, _] => [&value[..4], &value[5..]].concat(),
        _ => value.to_string(),
    };
    (s.len() == 8 && s.chars().all(|c| crate::crucible::CODE_ALPHABET.contains(c))).then_some(s)
}

// ================================================================================================= sites

/// Which hosts mod links may download from.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum SiteMode {
    /// Any public https host.
    #[default]
    Any,
    /// Only [`KNOWN_SITES`] and [`Sites::allow`].
    Listed,
}

/// `<data>/mod-links.json`: `{"hosts": "any"}` or `{"hosts": "listed", "allow": ["example.org"]}`. No file: `any`. A
/// file says its mode (`{}` or an `allow` without `"hosts": "listed"` is an error, never a quiet `any`).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Sites {
    pub hosts: SiteMode,
    /// Hosts the player allows besides the known ones (`listed` only), as DNS names.
    #[serde(default)]
    pub allow: Vec<String>,
}

/// A host Kiln knows: one of [`KNOWN_SITES`], or a host one of them hands files to when the download came from it.
pub fn site_known(host: &str, via: &[String]) -> bool {
    KNOWN_SITES.iter().any(|(site, files)| *site == host || (files.contains(&host) && via.iter().any(|v| v == site)))
}

impl Sites {
    /// The rules in `<data>/mod-links.json`; the default without the file. A file that cannot be read is an error, never
    /// a silent `any`: a player who chose `listed` keeps it.
    pub fn read(dirs: &DataDirs) -> Result<Sites> {
        let p = dirs.root.join(SITES_FILE);
        match std::fs::read(&p) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(Sites::default()),
            Err(e) => Err(crate::util::io_at(&p, "reading")(e)),
            Ok(bytes) => {
                let broken = |why: String| {
                    Error::invalid(format!("{} cannot be read ({why}). Fix it or remove it, then open the link again.", p.display()))
                };
                // An object only: serde would also take a JSON array as the fields in order.
                let value: serde_json::Value = serde_json::from_slice(&bytes).map_err(|e| broken(e.to_string()))?;
                if !value.is_object() {
                    return Err(broken("it is not a JSON object".into()));
                }
                let sites: Sites = serde_json::from_value(value).map_err(|e| broken(e.to_string()))?;
                // an allow list read as "any" would let every site through where the player meant to list them
                if sites.hosts == SiteMode::Any && !sites.allow.is_empty() {
                    return Err(broken("\"allow\" is only read with \"hosts\": \"listed\"".into()));
                }
                // an entry that is no host name (a full address, a wildcard) would never match and say nothing
                if let Some(a) = sites.allow.iter().find(|a| net::policy::parse_url(&format!("https://{}/", a.trim())).map_or(true, |u| u.host != a.trim().to_ascii_lowercase())) {
                    return Err(broken(format!("\"{}\" in \"allow\" is not a site's host name such as example.org", a.escape_default())));
                }
                Ok(sites)
            }
        }
    }

    /// Whether a download may go to `host`, having passed `via` (the earlier hops of this link).
    pub fn allows(&self, host: &str, via: &[String]) -> bool {
        match self.hosts {
            SiteMode::Any => true,
            SiteMode::Listed => site_known(host, via) || self.allow.iter().any(|a| a.trim().eq_ignore_ascii_case(host)),
        }
    }

    fn refuse(host: &str) -> Error {
        Error::new(ErrorCode::Refused, format!(
            "Kiln is set to install linked mods only from sites on its list, and {host} is not on it. Nothing was downloaded. \
             To allow it, add \"{host}\" to \"allow\" in {SITES_FILE} in Kiln's data folder."))
    }
}

// ================================================================================================= the download

/// What a link's download holds: what the review shows and the install checks.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Fetched {
    /// The staging folder's name: [`ready`] and [`discard`] take it.
    pub id: String,
    /// The link, canonical.
    pub link: String,
    /// The address without its query (a query can carry a signature).
    pub address: String,
    /// The host the link names.
    pub link_host: String,
    /// The host that sent the file (another one when a redirect moved the download).
    pub file_host: String,
    /// Every host asked, in order.
    pub hops: Vec<String>,
    pub link_site_known: bool,
    pub file_site_known: bool,
    /// The hosts among `hops` Kiln does not know (each once, in order): every one of them chose where the download went.
    pub unknown_hosts: Vec<String>,
    pub size: u64,
    pub sha256: String,
    /// The link named this SHA-256 and the file has it.
    pub pinned: bool,
    #[serde(rename = "mod")]
    pub package: PackageSummary,
    /// Versions of a Kiln mod with the package's id already in the Library: the install takes their place where a profile
    /// uses one ("Updated ...: 1.2.0 -> 9.0.0"), whatever the package's name says.
    pub library: Option<LibraryMatch>,
}

/// The Library's mod with the same id as a downloaded package (its name as the Library shows it).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LibraryMatch {
    pub name: String,
    /// Newest first.
    pub versions: Vec<String>,
}

/// The package's manifest, as it says it (nothing here is verified: there is no signing).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PackageSummary {
    pub id: String,
    pub name: String,
    pub version: String,
    pub authors: Vec<String>,
    pub description: String,
    /// It has an `entryAssembly`: code that runs in the game.
    pub code: bool,
    pub side: Side,
    pub api_version: String,
    /// Mods it needs (not optional ones).
    pub requires: Vec<String>,
    /// The manifest's own web address, as written.
    pub url: Option<String>,
    /// The name, version, authors or description had characters that hide text or change its direction (bidirectional
    /// overrides, zero-width and control characters): they are left out of the strings above, and the review says so.
    pub hidden_characters: bool,
}

/// Characters that are not shown and can make a text read as another: bidirectional controls, zero-width and other
/// invisible format characters, fillers that draw as blanks, tag characters.
fn hiding(c: char) -> bool {
    matches!(c as u32,
        0x00AD | 0x034F | 0x061C | 0x115F | 0x1160 | 0x17B4 | 0x17B5 | 0x180B..=0x180F | 0x200B..=0x200F | 0x202A..=0x202E
        | 0x2060..=0x206F | 0x3164 | 0xFEFF | 0xFFA0 | 0xFFF0..=0xFFFB | 0xE0000..=0xE007F)
}

/// A manifest text as the review shows it: line breaks and tabs become spaces, hiding and control characters go
/// (`hid` says so), and at most `max` characters stay (then "…").
fn shown(text: &str, max: usize, hid: &mut bool) -> String {
    let mut out = String::with_capacity(text.len().min(max * 4));
    let mut n = 0;
    for c in text.chars() {
        let c = match c {
            '\n' | '\r' | '\t' | '\u{2028}' | '\u{2029}' => ' ',
            c if c.is_control() || hiding(c) => { *hid = true; continue; }
            c => c,
        };
        if n == max {
            out.push('…');
            break;
        }
        out.push(c);
        n += 1;
    }
    out.trim().to_string()
}

/// The manifest's words for the review ([`shown`]): the name at most 120 characters, each author 80, at most 12 authors
/// (then "and N more"), the description 600.
fn summary(m: crate::manifest::KilnManifest) -> PackageSummary {
    let mut hid = false;
    let mut authors: Vec<String> = m.authors.iter().take(12).map(|a| shown(a, 80, &mut hid)).filter(|a| !a.is_empty()).collect();
    if m.authors.len() > 12 {
        authors.push(format!("and {} more", m.authors.len() - 12));
    }
    let name = shown(&m.name, 120, &mut hid);
    PackageSummary {
        name: if name.is_empty() { m.id.clone() } else { name },
        version: shown(&m.version, 64, &mut hid),
        description: shown(&m.description, 600, &mut hid),
        authors,
        id: m.id,
        code: !m.entry_assembly.is_empty(),
        side: m.side,
        api_version: m.api_version,
        requires: m.dependencies.into_iter().filter(|d| !d.optional).map(|d| d.id).collect(),
        url: m.url,
        hidden_characters: hid,
    }
}

/// The Library's Kiln mod with this id, if there is one ([`LibraryMatch`]).
fn in_library(dirs: &DataDirs, id: &str) -> Option<LibraryMatch> {
    let mut found: Vec<crate::library::ImportRecord> = crate::library::records(dirs, crate::manifest::ModKind::Kiln)
        .into_iter().map(|(_, r)| r).filter(|r| r.id == id).collect();
    if found.is_empty() {
        return None;
    }
    found.sort_by(|a, b| crate::bundle::compare_versions(&b.version, &a.version));
    let mut hid = false;
    let name = found.iter().find_map(|r| r.name.as_deref()).map(|n| shown(n, 120, &mut hid)).filter(|n| !n.is_empty()).unwrap_or_else(|| id.to_string());
    let mut versions: Vec<String> = Vec::new();
    for r in &found {
        let v = shown(&r.version, 64, &mut hid);
        if !versions.contains(&v) {
            versions.push(v);
        }
    }
    Some(LibraryMatch { name, versions })
}

fn staging_root(dirs: &DataDirs) -> PathBuf {
    dirs.root.join("state").join(STAGING)
}

fn staging_dir(dirs: &DataDirs, id: &str) -> Result<PathBuf> {
    if id.len() != 16 || !id.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b)) {
        return Err(Error::invalid("not a mod link download"));
    }
    let root = staging_root(dirs);
    crate::engine_mods::refuse_symlink_path(&dirs.root, &root)?;
    Ok(root.join(id))
}

/// Every staged download goes: for the launcher's start, when no review is open (a review never outlives the process
/// that showed it, so a download left by one that closed mid-review waits for nobody).
pub fn clear_staging(dirs: &DataDirs) -> Result<()> {
    let root = staging_root(dirs);
    crate::engine_mods::refuse_symlink_path(&dirs.root, &root)?;
    match std::fs::remove_dir_all(&root) {
        Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(crate::util::io_at(&root, "removing")(e)),
        _ => Ok(()),
    }
}

/// Downloads that waited more than a day go.
fn sweep(root: &Path) {
    for e in std::fs::read_dir(root).into_iter().flatten().flatten() {
        let old = e.metadata().and_then(|m| m.modified()).ok().and_then(|t| t.elapsed().ok()).is_some_and(|d| d.as_secs() > 86_400);
        if old {
            let _ = std::fs::remove_dir_all(e.path());
        }
    }
}

/// The next address of a redirect: an absolute https address, or a path on the same host. Anything else is refused.
fn next_hop(from: &Url, location: &str) -> Result<Url> {
    let refused = || Error::new(ErrorCode::Refused, format!("{} sent Kiln on to an address it does not follow (only https addresses are). Nothing was installed.", from.host));
    let location = location.trim();
    if location.starts_with('/') && !location.starts_with("//") {
        return net::policy::parse_url(&format!("https://{}{location}", from.host)).map_err(|_| refused());
    }
    net::policy::parse_url(location).map_err(|_| refused())
}

struct Sink<'p> {
    file: std::fs::File,
    hash: sha2::Sha256,
    n: u64,
    shown: u64,
    checked: u64,
    space: Option<crate::data_folder::Space>,
    space_err: Option<Error>,
    host: String,
    progress: &'p mut dyn Progress,
}

impl Write for Sink<'_> {
    fn write(&mut self, b: &[u8]) -> std::io::Result<usize> {
        if self.progress.canceled() {
            return Err(std::io::Error::other("canceled"));
        }
        let next = self.n.saturating_add(b.len() as u64);
        if self.checked == 0 || next.saturating_sub(self.checked) >= 16 << 20 {
            if let Err(e) = crate::quick::check_space(self.space, next, 1) {
                self.space_err = Some(e);
                return Err(std::io::Error::other("disk space"));
            }
            self.checked = next;
        }
        self.file.write_all(b)?;
        self.hash.update(b);
        self.n = next;
        if self.n - self.shown >= 1 << 20 {
            self.shown = self.n;
            self.progress.report(None, &format!("Downloading from {}: {:.1} MB", self.host, self.n as f64 / 1_048_576.0));
        }
        Ok(b.len())
    }

    fn flush(&mut self) -> std::io::Result<()> {
        self.file.flush()
    }
}

/// Downloads a link's file and checks it (see the module). `agent`: the User-Agent (`kiln-launcher/<version>`).
/// Any failure removes what was downloaded.
pub fn fetch(dirs: &DataDirs, link: &ModLink, sites: &Sites, transport: &dyn Transport, agent: &str, progress: &mut dyn Progress) -> Result<Fetched> {
    if !sites.allows(link.host(), &[]) {
        return Err(Sites::refuse(link.host()));
    }
    let root = staging_root(dirs);
    crate::engine_mods::refuse_symlink_path(&dirs.root, &root)?;
    std::fs::create_dir_all(&root).map_err(crate::util::io_at(&root, "creating"))?;
    sweep(&root);
    let id = crate::hash::hex(&crate::util::random_bytes::<8>()?);
    let dir = staging_dir(dirs, &id)?;
    std::fs::create_dir(&dir).map_err(crate::util::io_at(&dir, "creating"))?;
    let result = download_into(dirs, &dir, &id, link, sites, transport, agent, progress);
    if result.is_err() {
        let _ = std::fs::remove_dir_all(&dir);
    }
    result
}

#[allow(clippy::too_many_arguments)]
fn download_into(dirs: &DataDirs, dir: &Path, id: &str, link: &ModLink, sites: &Sites, transport: &dyn Transport, agent: &str, progress: &mut dyn Progress) -> Result<Fetched> {
    let part = dir.join("download.part");
    let mut url = link.url.clone();
    let mut hops = vec![url.host.clone()];
    progress.report(None, &format!("Downloading from {}", url.host));
    let (size, sha256) = loop {
        let space = crate::quick::space_for(dir);
        let client = Client::new(Policy::new(&format!("the mod's site {}", url.host)).plain_host(&url.host), transport, agent);
        let req = Request::get(url.wire()).header("Accept-Encoding", "identity").max_response(MAX_PACKAGE_BYTES).return_redirect();
        let file = std::fs::File::create(&part).map_err(crate::util::io_at(&part, "writing"))?;
        let mut sink = Sink { file, hash: sha2::Sha256::new(), n: 0, shown: 0, checked: 0, space, space_err: None, host: url.host.clone(), progress: &mut *progress };
        let resp = client.download(req, &mut sink);
        let Sink { file, hash, n, space_err, .. } = sink;
        if progress.canceled() {
            return Err(Error::new(ErrorCode::Canceled, "Canceled. Nothing was installed."));
        }
        if let Some(e) = space_err {
            return Err(e);
        }
        let resp = resp.map_err(|e| match e.code {
            ErrorCode::Network | ErrorCode::Timeout => Error::new(e.code, format!("Kiln could not download the mod from {}. Check your connection and try again.", url.host)),
            _ if net::is_too_large(&e) => Error::new(ErrorCode::Refused, format!("The file from {} is larger than {} GiB, the most a link downloads. Nothing was installed.", url.host, MAX_PACKAGE_BYTES >> 30))
                .with_detail(serde_json::json!({ "importLimit": "linkSize", "host": url.host })),
            _ => e,
        })?;
        if resp.is_redirect() {
            if hops.len() > MAX_REDIRECTS {
                return Err(Error::new(ErrorCode::Refused, format!("{} sent Kiln through more than {MAX_REDIRECTS} redirects. Nothing was installed: link straight to the .kiln file.", link.host())));
            }
            let next = next_hop(&url, resp.header("location").unwrap_or(""))?;
            if !sites.allows(&next.host, &hops) {
                return Err(Sites::refuse(&next.host));
            }
            url = next;
            hops.push(url.host.clone());
            continue;
        }
        if resp.status != 200 {
            return Err(Error::new(ErrorCode::NotFound, format!("{} answered {} for this mod: the file is not there. Ask the author for a new link.", url.host, resp.status)));
        }
        file.sync_all().map_err(crate::util::io_at(&part, "writing"))?;
        drop(file);
        break (n, crate::hash::hex(hash.finalize().as_slice()));
    };
    let file_host = url.host.clone();
    if size == 0 {
        return Err(Error::invalid(format!("The file from {file_host} is empty. Nothing was installed.")));
    }
    if link.sha256.as_ref().is_some_and(|pin| *pin != sha256) {
        return Err(Error::new(ErrorCode::HashMismatch, format!(
            "The file from {file_host} is not the one the link names (its SHA-256 differs). Nothing was installed. Ask the author for a new link.")));
    }
    let staged = dir.join(STAGED_NAME);
    crate::util::rename_replace(&part, &staged)?;
    let not_a_package = |e: Error| if e.code == ErrorCode::Canceled { Error::new(ErrorCode::Canceled, "Canceled. Nothing was installed.") } else {
        Error::new(ErrorCode::Unsupported, format!(
            "The file from {file_host} is not a Kiln mod package (.kiln): {} The link may point at a web page instead of the file.", e.message))
    };
    progress.report(None, &format!("Checking the file from {file_host}"));
    // the strict package checks and the manifest in one pass the player can cancel: a hostile file can inflate to far
    // more than it weighs
    let m = {
        let p: &dyn Progress = &*progress;
        crate::mod_package::manifest_until(&staged, &|| p.canceled()).map_err(not_a_package)?
    };
    let via = &hops[..hops.len() - 1];
    let mut unknown_hosts: Vec<String> = Vec::new();
    for (i, h) in hops.iter().enumerate() {
        if !site_known(h, &hops[..i]) && !unknown_hosts.contains(h) {
            unknown_hosts.push(h.clone());
        }
    }
    Ok(Fetched {
        id: id.to_string(),
        link: link.to_link(),
        address: link.url.redacted(),
        link_host: link.host().to_string(),
        file_site_known: site_known(&file_host, via),
        file_host,
        link_site_known: site_known(link.host(), &[]),
        unknown_hosts,
        hops,
        size,
        pinned: link.sha256.is_some(),
        sha256,
        library: in_library(dirs, &m.id),
        package: summary(m),
    })
}

/// The reviewed download's path for the install, once it still has the SHA-256 the review showed.
pub fn ready(dirs: &DataDirs, id: &str, sha256: &str) -> Result<PathBuf> {
    let path = staging_dir(dirs, id)?.join(STAGED_NAME);
    let gone = || Error::new(ErrorCode::NotFound, "The downloaded mod is gone. Open the link again.");
    match std::fs::symlink_metadata(&path) {
        Ok(m) if m.is_file() => {}
        _ => return Err(gone()),
    }
    if !crate::hash::sha256_file(&path)?.0.eq_ignore_ascii_case(sha256) {
        return Err(Error::new(ErrorCode::HashMismatch, "The downloaded mod changed since you looked at it. Nothing was installed. Open the link again."));
    }
    Ok(path)
}

/// Removes a download (after its install, or when the player said no).
pub fn discard(dirs: &DataDirs, id: &str) -> Result<()> {
    let dir = staging_dir(dirs, id)?;
    match std::fs::remove_dir_all(&dir) {
        Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(crate::util::io_at(&dir, "removing")(e)),
        _ => Ok(()),
    }
}

#[cfg(test)]
mod tests;
