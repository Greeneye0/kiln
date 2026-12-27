//! Live launcher status feed: conditional HTTP polling (ETag / If-None-Match) of
//! `https://frostdev.io/kiln/status/feed.json` every 60-180 seconds with jitter, plus focus and sleep/wake checks.
//!
//! Works in both Direct (`self-update`) and Nexus (`--no-default-features`) builds:
//! - Both builds receive announcements, channel release metadata, and instant `buildpacks::wake()` on pack updates.
//! - Direct builds compare `feed.latest[effective_channel]` against the running build and wake the self-update's check
//!   (crate::program) once per newly discovered release version when automatic update checks are enabled.
//! - Nexus builds link zero updater code and zero updater endpoints; the UI shows only a passive link to Nexus Mods.

use kiln_manage::net::{self, Policy, Request, Transport, WireRequest};
use serde::{Deserialize, Serialize};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Condvar, LazyLock, Mutex, Once};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use tauri::{AppHandle, Emitter};

/// Canonical public status feed URL (never under the self-updater path).
pub const FEED_URL: &str = "https://frostdev.io/kiln/status/feed.json";
/// Tauri event emitted whenever feed state meaningfully changes (new content or error cleared).
pub const EVENT: &str = "kiln://status-feed";
/// Schema format supported by this client.
pub const SUPPORTED_FORMAT: u32 = 1;
/// Hard response size ceiling (256 KiB).
pub const MAX_FEED_BYTES: u64 = 256 * 1024;

const STARTUP_DELAY: Duration = Duration::from_secs(5);
const DEFAULT_MIN_POLL_SECS: u64 = 60;
const DEFAULT_MAX_POLL_SECS: u64 = 180;
const MIN_POLL_BOUND_SECS: u64 = 60;
const MAX_POLL_BOUND_SECS: u64 = 3600;
const FOCUS_COOLDOWN: Duration = Duration::from_secs(30);
const MANUAL_DEBOUNCE: Duration = Duration::from_secs(2);
const SLEEP_POLL_CHUNK: Duration = Duration::from_secs(15);
const SLEEP_JUMP_THRESHOLD: Duration = Duration::from_secs(20);
const CONNECT_TIMEOUT: Duration = Duration::from_secs(5);
const RESPONSE_TIMEOUT: Duration = Duration::from_secs(15);
const MAX_ETAG_BYTES: usize = 512;
const BACKOFF_STEPS_SECS: [u64; 5] = [60, 120, 240, 480, 600];

fn null_as_default<'de, D, T>(de: D) -> Result<T, D::Error>
where
    D: serde::Deserializer<'de>,
    T: Default + serde::Deserialize<'de>,
{
    Ok(Option::<T>::deserialize(de)?.unwrap_or_default())
}

fn null_as_true<'de, D>(de: D) -> Result<bool, D::Error>
where
    D: serde::Deserializer<'de>,
{
    Ok(Option::<bool>::deserialize(de)?.unwrap_or(true))
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StatusFeed {
    pub format: u32,
    #[serde(default)]
    pub updated_at: Option<String>,
    #[serde(default, deserialize_with = "null_as_default")]
    pub poll_seconds: PollSeconds,
    #[serde(default, deserialize_with = "null_as_default")]
    pub latest: LatestReleases,
    #[serde(default)]
    pub packs: Option<PacksFeed>,
    #[serde(default, deserialize_with = "null_as_default")]
    pub announcements: Vec<Announcement>,
    /// (0.2.0-dev.33.17) Play page's widget carousel above the arch: additive to format 1 (a 33.16 launcher ignores the
    /// key: none of these structs denies unknown fields). Parsed leniently ([`parse_widgets`]): a malformed value never
    /// fails the feed, it just means "no widgets key" (the launcher's defaults: news, then last played).
    #[serde(default, deserialize_with = "lenient_widgets", skip_serializing_if = "Option::is_none")]
    pub widgets: Option<WidgetsFeed>,
}

impl Default for StatusFeed {
    fn default() -> Self {
        Self::empty()
    }
}

impl StatusFeed {
    pub fn empty() -> Self {
        Self {
            format: SUPPORTED_FORMAT,
            updated_at: None,
            poll_seconds: PollSeconds::default(),
            latest: LatestReleases::default(),
            packs: None,
            announcements: Vec::new(),
            widgets: None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PollSeconds {
    #[serde(default = "default_poll_min")]
    pub min: u64,
    #[serde(default = "default_poll_max")]
    pub max: u64,
}

impl Default for PollSeconds {
    fn default() -> Self {
        Self { min: DEFAULT_MIN_POLL_SECS, max: DEFAULT_MAX_POLL_SECS }
    }
}

impl PollSeconds {
    pub fn clamped(self) -> (u64, u64) {
        let min = self.min.clamp(MIN_POLL_BOUND_SECS, MAX_POLL_BOUND_SECS);
        let max = self.max.clamp(MIN_POLL_BOUND_SECS, MAX_POLL_BOUND_SECS).max(min);
        (min, max)
    }
}

fn default_poll_min() -> u64 {
    DEFAULT_MIN_POLL_SECS
}

fn default_poll_max() -> u64 {
    DEFAULT_MAX_POLL_SECS
}

fn default_true() -> bool {
    true
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LatestReleases {
    #[serde(default)]
    pub stable: Option<ReleaseEntry>,
    #[serde(default)]
    pub dev: Option<ReleaseEntry>,
    #[serde(default)]
    pub beta: Option<ReleaseEntry>,
}

impl LatestReleases {
    pub fn for_channel(&self, channel: &str) -> Option<&ReleaseEntry> {
        match channel {
            "stable" => self.stable.as_ref(),
            "dev" => self.dev.as_ref(),
            "beta" => self.beta.as_ref(),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReleaseEntry {
    pub version: String,
    #[serde(default)]
    pub published_at: Option<String>,
    #[serde(default)]
    pub summary: Option<String>,
    #[serde(default)]
    pub notes_url: Option<String>,
    /// (0.2.0-dev.33.17) A short player-facing line for Play's news slide (feed.py `set-release --headline`; the
    /// release flow derives it from the notes). Capped at [`HEADLINE_MAX`] characters; absent in older feeds.
    #[serde(default, deserialize_with = "lenient_string", skip_serializing_if = "Option::is_none")]
    pub headline: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PacksFeed {
    #[serde(default)]
    pub updated_at: Option<String>,
    #[serde(default)]
    pub index_sha256: Option<String>,
    #[serde(default)]
    pub latest_build: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Severity {
    Info,
    Warning,
    Critical,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Announcement {
    pub id: String,
    pub severity: Severity,
    pub title: String,
    #[serde(default)]
    pub body: Option<String>,
    #[serde(default)]
    pub action_label: Option<String>,
    #[serde(default)]
    pub action_url: Option<String>,
    #[serde(default, deserialize_with = "null_as_default")]
    pub channels: Vec<String>,
    #[serde(default, deserialize_with = "null_as_default")]
    pub distributions: Vec<String>,
    #[serde(default)]
    pub min_version: Option<String>,
    #[serde(default)]
    pub max_version: Option<String>,
    #[serde(default = "default_true", deserialize_with = "null_as_true")]
    pub dismissible: bool,
    #[serde(default, deserialize_with = "null_as_default")]
    pub notify: bool,
    #[serde(default)]
    pub starts_at: Option<String>,
    #[serde(default)]
    pub expires_at: Option<String>,
}

// ---------------------------------------------------------------- Play widgets (0.2.0-dev.33.17)
//
// `widgets: { rotateSeconds, slides: [{ id, type: "news" | "lastPlayed" | "card" | "sponsored", ... }] }`: data only,
// never remote code or markup. The launcher draws each slide type itself (src/shell/PlayWidgets.tsx); a card's text is
// plain text and its one link passes `is_safe_https_url` and opens in the system browser. Unknown types and invalid
// slides are skipped one by one; the player's channel, distribution, version and the slide's dates are matched in the UI
// (statusFeed.ts `resolveWidgets`, like the live notices), so a slide whose time comes while the launcher runs shows
// without a poll.
//
// (33.17, owner: "that widget slot should also be reserved for an ad spot") A `sponsored` slide is a card the launcher
// always labels "Sponsored" (its own word, never the feed's), with the link's domain shown, and an optional picture from
// Frostdev's own hosts only ([`SPONSORED_IMAGE_HOSTS`], the same two in tauri.conf.json's CSP img-src), so showing it
// contacts no third party. At most one shows at a time (the UI keeps the `reserved` one, else the first for the player).
// No tracking: nothing reports that it was shown or clicked, and its link opens exactly as the feed gives it.

/// Slides kept from the feed (after the invalid ones are dropped).
pub const MAX_WIDGET_SLIDES: usize = 8;
pub const DEFAULT_ROTATE_SECS: u32 = 8;
pub const MIN_ROTATE_SECS: u32 = 4;
pub const MAX_ROTATE_SECS: u32 = 60;
/// Text caps in characters (longer text is cut at a word with "…").
pub const KICKER_MAX: usize = 32;
pub const TITLE_MAX: usize = 80;
pub const BODY_MAX: usize = 200;
pub const ACTION_LABEL_MAX: usize = 32;
pub const HEADLINE_MAX: usize = 160;
const VERSION_FIELD_MAX: usize = 64;
const WIDGET_ID_MAX: usize = 64;
const CHANNEL_NAMES: [&str; 3] = ["stable", "dev", "beta"];
const DISTRIBUTION_NAMES: [&str; 2] = ["direct", "nexus"];
/// The only hosts a sponsored slide's picture may come from (https, no port): Frostdev's own, never the sponsor's.
pub const SPONSORED_IMAGE_HOSTS: [&str; 2] = ["frostdev.io", "cdn.frostdev.io"];

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WidgetsFeed {
    pub rotate_seconds: u32,
    pub slides: Vec<WidgetSlide>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum WidgetKind {
    /// The latest release on the player's channel (`latest.<channel>`: version, headline, "What's new" to `notesUrl`).
    News,
    /// The world the player last played and how long ago (local saves), and the server last joined.
    LastPlayed,
    /// Generic text with an optional https link.
    Card,
    /// A card the launcher labels "Sponsored", with its link's domain and an optional picture from Frostdev's hosts.
    Sponsored,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WidgetSlide {
    pub id: String,
    #[serde(rename = "type")]
    pub kind: WidgetKind,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kicker: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub title: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub body: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action_label: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action_url: Option<String>,
    /// A sponsored slide's picture: https on [`SPONSORED_IMAGE_HOSTS`] only (else dropped, the text stays).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub image_url: Option<String>,
    /// A sponsored slide the feed holds the slot for: when it is for the player now, it is the one sponsored slide shown.
    #[serde(default, skip_serializing_if = "is_false")]
    pub reserved: bool,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub channels: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub distributions: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub min_version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub starts_at: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expires_at: Option<String>,
}

fn is_false(b: &bool) -> bool {
    !*b
}

/// A sponsored slide's picture URL: a safe https link whose host is exactly one of [`SPONSORED_IMAGE_HOSTS`] (any case,
/// no port, no userinfo).
pub fn is_sponsored_image_url(url: &str) -> bool {
    if !is_safe_https_url(url) {
        return false;
    }
    let authority = url["https://".len()..].split(['/', '?', '#']).next().unwrap_or("");
    SPONSORED_IMAGE_HOSTS.iter().any(|h| authority.eq_ignore_ascii_case(h))
}

fn lenient_widgets<'de, D>(de: D) -> Result<Option<WidgetsFeed>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    let raw = Option::<serde_json::Value>::deserialize(de)?;
    Ok(raw.as_ref().and_then(parse_widgets))
}

fn lenient_string<'de, D>(de: D) -> Result<Option<String>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    Ok(match Option::<serde_json::Value>::deserialize(de)? {
        Some(serde_json::Value::String(s)) => Some(s),
        _ => None,
    })
}

/// Feed text as one plain line: control, bidi-override and zero-width characters out, runs of whitespace one space,
/// at most `max` characters (cut at a word with "…"); empty is `None`.
pub fn clean_text(raw: &str, max: usize) -> Option<String> {
    let mut out = String::with_capacity(raw.len().min(max * 4));
    let mut space = false;
    for c in raw.chars() {
        let invisible = matches!(c, '\u{200B}'..='\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2060}'..='\u{2069}' | '\u{FEFF}');
        if c.is_whitespace() || c.is_control() {
            space = !out.is_empty();
            continue;
        }
        if invisible {
            continue;
        }
        if space {
            out.push(' ');
            space = false;
        }
        out.push(c);
    }
    if out.is_empty() {
        return None;
    }
    if out.chars().count() <= max {
        return Some(out);
    }
    let keep: String = out.chars().take(max.saturating_sub(1)).collect();
    let cut = match keep.rfind(' ') {
        Some(i) if keep[..i].chars().count() >= max / 2 => &keep[..i],
        _ => keep.as_str(),
    };
    Some(format!("{}…", cut.trim_end_matches([' ', ',', ';', ':', '.', '-'])))
}

fn widget_id_ok(id: &str) -> bool {
    let b = id.as_bytes();
    !b.is_empty()
        && b.len() <= WIDGET_ID_MAX
        && b[0].is_ascii_alphanumeric()
        && b.iter().all(|c| c.is_ascii_alphanumeric() || matches!(c, b'.' | b'_' | b'-'))
}

/// A list of known names (`channels`, `distributions`): unknown names dropped; `None` when it named only unknown ones
/// (the slide is for players this launcher can't be, so it is skipped rather than shown to everyone).
fn known_names(raw: Option<&serde_json::Value>, known: &[&str]) -> Option<Vec<String>> {
    let list = match raw {
        None | Some(serde_json::Value::Null) => return Some(Vec::new()),
        Some(serde_json::Value::Array(list)) => list,
        Some(_) => return None,
    };
    let mut out: Vec<String> = Vec::new();
    for v in list {
        if let Some(name) = v.as_str().map(|s| s.trim().to_ascii_lowercase())
            && known.contains(&name.as_str())
            && !out.contains(&name)
        {
            out.push(name);
        }
    }
    (list.is_empty() || !out.is_empty()).then_some(out)
}

fn str_field<'a>(obj: &'a serde_json::Map<String, serde_json::Value>, key: &str) -> Option<&'a str> {
    obj.get(key).and_then(|v| v.as_str())
}

/// One slide from the feed, or `None` when it must be skipped (unknown type, bad id, a card without a title, bad dates,
/// only unknown channels or distributions).
pub fn parse_slide(raw: &serde_json::Value) -> Option<WidgetSlide> {
    let obj = raw.as_object()?;
    let id = str_field(obj, "id")?.trim();
    if !widget_id_ok(id) {
        return None;
    }
    let kind = match str_field(obj, "type")? {
        "news" => WidgetKind::News,
        "lastPlayed" => WidgetKind::LastPlayed,
        "card" => WidgetKind::Card,
        "sponsored" => WidgetKind::Sponsored,
        _ => return None,
    };
    let channels = known_names(obj.get("channels"), &CHANNEL_NAMES)?;
    let distributions = known_names(obj.get("distributions"), &DISTRIBUTION_NAMES)?;
    let date = |key: &str| -> Result<Option<String>, ()> {
        match obj.get(key) {
            None | Some(serde_json::Value::Null) => Ok(None),
            Some(serde_json::Value::String(s)) => {
                kiln_manage::util::parse_rfc3339(s.trim()).map(|_| Some(s.trim().to_string())).ok_or(())
            }
            Some(_) => Err(()),
        }
    };
    let starts_at = date("startsAt").ok()?;
    let expires_at = date("expiresAt").ok()?;
    if let (Some(a), Some(b)) = (&starts_at, &expires_at)
        && kiln_manage::util::parse_rfc3339(b) <= kiln_manage::util::parse_rfc3339(a)
    {
        return None;
    }
    // a version gate that can't be read skips the slide (like a bad date or only unknown channels): dropping the gate
    // instead would show the slide to every version
    let version = |key: &str| -> Result<Option<String>, ()> {
        match obj.get(key) {
            None | Some(serde_json::Value::Null) => Ok(None),
            Some(serde_json::Value::String(s)) if !s.trim().is_empty() && s.trim().len() <= VERSION_FIELD_MAX => {
                Ok(Some(s.trim().to_string()))
            }
            Some(_) => Err(()),
        }
    };
    let min_version = version("minVersion").ok()?;
    let max_version = version("maxVersion").ok()?;
    let mut slide = WidgetSlide {
        id: id.to_string(),
        kind,
        kicker: None,
        title: None,
        body: None,
        action_label: None,
        action_url: None,
        image_url: None,
        reserved: false,
        channels,
        distributions,
        min_version,
        max_version,
        starts_at,
        expires_at,
    };
    // the built-in slides draw their own words (in the player's language); only a card or a sponsored slide carries the
    // feed's text. A sponsored slide's kicker is the launcher's own "Sponsored" (the feed's is dropped); its link may go to
    // any safe https host (the sponsor's), its picture only to Frostdev's
    if matches!(kind, WidgetKind::Card | WidgetKind::Sponsored) {
        slide.title = Some(clean_text(str_field(obj, "title")?, TITLE_MAX)?);
        if kind == WidgetKind::Card {
            slide.kicker = str_field(obj, "kicker").and_then(|s| clean_text(s, KICKER_MAX));
        }
        slide.body = str_field(obj, "body").and_then(|s| clean_text(s, BODY_MAX));
        let label = str_field(obj, "actionLabel").and_then(|s| clean_text(s, ACTION_LABEL_MAX));
        let url = str_field(obj, "actionUrl").filter(|u| is_safe_https_url(u));
        if let (Some(label), Some(url)) = (label, url) {
            slide.action_label = Some(label);
            slide.action_url = Some(url.to_string());
        }
    }
    if kind == WidgetKind::Sponsored {
        slide.image_url = str_field(obj, "imageUrl").filter(|u| is_sponsored_image_url(u)).map(String::from);
        slide.reserved = obj.get("reserved").and_then(serde_json::Value::as_bool).unwrap_or(false);
    }
    Some(slide)
}

/// The feed's `widgets` value, or `None` (the launcher's defaults) when it is not an object, has no `slides` list, or
/// every slide it lists was skipped. An explicit empty `slides: []` is kept: the operator turned the slot off.
pub fn parse_widgets(raw: &serde_json::Value) -> Option<WidgetsFeed> {
    let obj = raw.as_object()?;
    let list = obj.get("slides")?.as_array()?;
    let rotate_seconds = obj
        .get("rotateSeconds")
        .and_then(|v| v.as_f64())
        .filter(|n| n.is_finite())
        .map(|n| (n.round() as i64).clamp(i64::from(MIN_ROTATE_SECS), i64::from(MAX_ROTATE_SECS)) as u32)
        .unwrap_or(DEFAULT_ROTATE_SECS);
    let mut slides: Vec<WidgetSlide> = Vec::new();
    for raw_slide in list {
        if slides.len() >= MAX_WIDGET_SLIDES {
            break;
        }
        if let Some(slide) = parse_slide(raw_slide)
            && !slides.iter().any(|s| s.id == slide.id)
        {
            slides.push(slide);
        }
    }
    if slides.is_empty() && !list.is_empty() {
        return None;
    }
    Some(WidgetsFeed { rotate_seconds, slides })
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StatusFeedSnapshot {
    pub feed: StatusFeed,
    pub last_checked_at: Option<String>,
    pub last_success_at: Option<String>,
    pub last_error: Option<String>,
    pub etag: Option<String>,
    pub effective_channel: String,
    pub distribution: String,
    pub checking: bool,
}

/// Result of applying a single fetch or HTTP error to [`FeedEngine`].
#[derive(Debug, Default, PartialEq, Eq)]
struct PollEffects {
    emit_event: bool,
    wake_packs: bool,
    trigger_update_version: Option<String>,
    log_line: Option<String>,
}

/// Validates that an untrusted external link from the feed is strictly `https://` with a public-looking host and no
/// embedded userinfo or whitespace/control characters.
pub fn is_safe_https_url(url: &str) -> bool {
    let trimmed = url.trim();
    if trimmed != url || !trimmed.starts_with("https://") {
        return false;
    }
    if trimmed.contains('\\') || !trimmed.bytes().all(|b| (0x21..=0x7e).contains(&b)) {
        return false;
    }
    let before_frag = trimmed.split('#').next().unwrap_or("");
    let rest = &before_frag["https://".len()..];
    let authority = rest.split(['/', '?']).next().unwrap_or("");
    if authority.is_empty() || authority.contains('@') {
        return false;
    }
    let host = if authority.starts_with('[') {
        return false;
    } else {
        authority.split(':').next().unwrap_or("")
    };
    host.contains('.')
        && !host.starts_with('.')
        && !host.ends_with('.')
        && !host.eq_ignore_ascii_case("localhost")
        && kiln_manage::net::policy::parse_url(before_frag).is_ok()
}

fn sanitize_etag(raw: Option<&str>) -> Option<String> {
    let s = raw?.trim();
    if s.is_empty() || s.len() > MAX_ETAG_BYTES {
        return None;
    }
    // Match `kiln_manage::net::check_header` (visible ASCII + space) so non-ASCII tags cannot poison future polls.
    if !s.bytes().all(|b| (0x20..=0x7e).contains(&b)) {
        return None;
    }
    Some(s.to_string())
}

fn sanitize_feed(mut feed: StatusFeed) -> StatusFeed {
    for entry in [&mut feed.latest.stable, &mut feed.latest.dev, &mut feed.latest.beta].into_iter().flatten() {
        if entry.notes_url.as_deref().is_some_and(|u| !is_safe_https_url(u)) {
            entry.notes_url = None;
        }
        entry.headline = entry.headline.as_deref().and_then(|h| clean_text(h, HEADLINE_MAX));
    }
    for ann in &mut feed.announcements {
        if ann.action_url.as_deref().is_some_and(|u| !is_safe_https_url(u)) {
            ann.action_url = None;
        }
    }
    feed
}

fn packs_key(feed: &StatusFeed) -> Option<(Option<String>, Option<String>)> {
    let p = feed.packs.as_ref()?;
    if p.updated_at.is_none() && p.index_sha256.is_none() {
        return None;
    }
    Some((p.updated_at.clone(), p.index_sha256.clone()))
}

pub fn backoff_secs(consecutive_failures: u32) -> u64 {
    if consecutive_failures == 0 {
        return 0;
    }
    let idx = (consecutive_failures.saturating_sub(1) as usize).min(BACKOFF_STEPS_SECS.len() - 1);
    BACKOFF_STEPS_SECS[idx]
}

pub fn jittered_interval_secs(poll: PollSeconds, rng_u64: u64) -> u64 {
    let (min, max) = poll.clamped();
    let span = max - min + 1;
    min + (rng_u64 % span)
}

/// The self-update's rule (crate::program::SelfUpdate::accepts): is the build `remote` an update for `current` on
/// `channel`? In that order.
type Accepts = Box<dyn Fn(&str, &str, &str) -> bool + Send>;

fn should_trigger_self_update(
    accepts: &Accepts,
    feed: &StatusFeed,
    effective_channel: &str,
    current_build: &str,
    update_check_enabled: bool,
    last_triggered: Option<&(String, String)>,
) -> Option<String> {
    if !update_check_enabled {
        return None;
    }
    let remote = feed.latest.for_channel(effective_channel)?;
    if last_triggered.is_some_and(|(ch, ver)| ch == effective_channel && ver == &remote.version) {
        return None;
    }
    if accepts(current_build, &remote.version, effective_channel) {
        Some(remote.version.clone())
    } else {
        None
    }
}

/// Core state machine for live feed polling (kept independent of Tauri globals for deterministic unit testing).
struct FeedEngine {
    feed: StatusFeed,
    etag: Option<String>,
    last_checked_at: Option<String>,
    last_success_at: Option<String>,
    last_error: Option<String>,
    consecutive_failures: u32,
    logged_failure: bool,
    checking: bool,
    has_seen_feed: bool,
    last_packs_key: Option<(Option<String>, Option<String>)>,
    /// None: this launcher has no self-update, so no version wakes one.
    accepts: Option<Accepts>,
    last_triggered_update: Option<(String, String)>,
    last_attempt_at: Option<Instant>,
    last_focus_wake_at: Option<Instant>,
    rng_state: u64,
}

impl FeedEngine {
    fn new(seed: u64, accepts: Option<Accepts>) -> Self {
        Self {
            feed: StatusFeed::empty(),
            etag: None,
            last_checked_at: None,
            last_success_at: None,
            last_error: None,
            consecutive_failures: 0,
            logged_failure: false,
            checking: false,
            has_seen_feed: false,
            last_packs_key: None,
            accepts,
            last_triggered_update: None,
            last_attempt_at: None,
            last_focus_wake_at: None,
            rng_state: if seed == 0 { 0x9e37_79b9_7f4a_7c15 } else { seed },
        }
    }

    fn next_u64(&mut self) -> u64 {
        let mut x = self.rng_state;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        if x == 0 {
            x = 0x9e37_79b9_7f4a_7c15;
        }
        self.rng_state = x;
        x
    }

    fn snapshot(&self, effective_channel: &str, distribution: &str) -> StatusFeedSnapshot {
        StatusFeedSnapshot {
            feed: self.feed.clone(),
            last_checked_at: self.last_checked_at.clone(),
            last_success_at: self.last_success_at.clone(),
            last_error: self.last_error.clone(),
            etag: self.etag.clone(),
            effective_channel: effective_channel.to_string(),
            distribution: distribution.to_string(),
            checking: self.checking,
        }
    }

    fn next_delay(&mut self) -> Duration {
        if self.consecutive_failures > 0 {
            Duration::from_secs(backoff_secs(self.consecutive_failures))
        } else {
            let r = self.next_u64();
            Duration::from_secs(jittered_interval_secs(self.feed.poll_seconds, r))
        }
    }

    fn can_focus_wake(&mut self, now: Instant) -> bool {
        if let Some(prev) = self.last_focus_wake_at
            && now.saturating_duration_since(prev) < FOCUS_COOLDOWN
        {
            return false;
        }
        if let Some(prev_attempt) = self.last_attempt_at
            && now.saturating_duration_since(prev_attempt) < FOCUS_COOLDOWN
        {
            return false;
        }
        self.last_focus_wake_at = Some(now);
        true
    }

    fn apply_response(
        &mut self,
        res: Result<net::Response, kiln_manage::Error>,
        now_rfc3339: String,
        effective_channel: &str,
        current_build: &str,
        update_check_enabled: bool,
    ) -> PollEffects {
        let mut effects = PollEffects::default();
        self.last_checked_at = Some(now_rfc3339.clone());
        let had_error = self.last_error.is_some();

        let resp = match res {
            Ok(r) => r,
            Err(e) => {
                self.record_failure(e.to_string(), &mut effects);
                return effects;
            }
        };

        match resp.status {
            304 => {
                if let Some(tag) = sanitize_etag(resp.header("etag")) {
                    self.etag = Some(tag);
                }
                self.last_success_at = Some(now_rfc3339);
                self.last_error = None;
                self.consecutive_failures = 0;
                if self.logged_failure {
                    self.logged_failure = false;
                    effects.log_line = Some("status feed recovered (304 Not Modified)".to_string());
                }
                if let Some(accepts) = &self.accepts
                    && let Some(ver) = should_trigger_self_update(
                        accepts,
                        &self.feed,
                        effective_channel,
                        current_build,
                        update_check_enabled,
                        self.last_triggered_update.as_ref(),
                    )
                {
                    self.last_triggered_update = Some((effective_channel.to_string(), ver.clone()));
                    effects.trigger_update_version = Some(ver);
                }
                effects.emit_event = had_error;
            }
            404 => {
                let empty = StatusFeed::empty();
                let changed = self.feed != empty;
                self.feed = empty;
                self.etag = None;
                self.last_success_at = Some(now_rfc3339);
                self.last_error = None;
                self.consecutive_failures = 0;
                if self.logged_failure {
                    self.logged_failure = false;
                    effects.log_line = Some("status feed unavailable (404): cleared cached notices".to_string());
                }
                self.has_seen_feed = true;
                self.last_packs_key = None;
                self.last_triggered_update = None;
                effects.emit_event = changed || had_error;
            }
            200 => {
                let parsed: StatusFeed = match serde_json::from_slice(&resp.body) {
                    Ok(v) => v,
                    Err(e) => {
                        self.record_failure(format!("invalid status feed JSON: {e}"), &mut effects);
                        return effects;
                    }
                };
                if parsed.format != SUPPORTED_FORMAT {
                    self.record_failure(format!("unsupported status feed format {}", parsed.format), &mut effects);
                    return effects;
                }
                let next_feed = sanitize_feed(parsed);
                let changed = self.feed != next_feed;
                if let Some(tag) = sanitize_etag(resp.header("etag")) {
                    self.etag = Some(tag);
                } else {
                    self.etag = None;
                }
                let next_packs = packs_key(&next_feed);
                // On startup, buildpacks::start() runs its own initial check after FIRST (20 s); only wake early
                // once a baseline feed has been observed and packs metadata actually changes.
                if self.has_seen_feed && next_packs != self.last_packs_key && next_packs.is_some() {
                    effects.wake_packs = true;
                }
                self.has_seen_feed = true;
                self.last_packs_key = next_packs;

                if let Some(accepts) = &self.accepts
                    && let Some(ver) = should_trigger_self_update(
                        accepts,
                        &next_feed,
                        effective_channel,
                        current_build,
                        update_check_enabled,
                        self.last_triggered_update.as_ref(),
                    )
                {
                    self.last_triggered_update = Some((effective_channel.to_string(), ver.clone()));
                    effects.trigger_update_version = Some(ver);
                }

                self.feed = next_feed;
                self.last_success_at = Some(now_rfc3339);
                self.last_error = None;
                self.consecutive_failures = 0;
                if self.logged_failure {
                    self.logged_failure = false;
                    effects.log_line = Some("status feed recovered".to_string());
                }
                effects.emit_event = changed || had_error;
            }
            status => {
                self.record_failure(format!("HTTP {status} from status feed"), &mut effects);
            }
        }
        effects
    }

    fn record_failure(&mut self, message: String, effects: &mut PollEffects) {
        self.consecutive_failures = self.consecutive_failures.saturating_add(1);
        self.last_error = Some(message.clone());
        if !self.logged_failure {
            self.logged_failure = true;
            effects.log_line = Some(format!("status feed check failed: {message}"));
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum Endpoint {
    Https {
        url: String,
        host: String,
    },
    #[cfg(any(debug_assertions, test))]
    Loopback {
        addr: std::net::SocketAddr,
        host_header: String,
        path_and_query: String,
    },
}

fn default_endpoint() -> Endpoint {
    Endpoint::Https {
        url: FEED_URL.to_string(),
        host: "frostdev.io".to_string(),
    }
}

/// Parses an optional `KILN_STATUS_FEED_URL` override (compiled only in debug/test builds).
/// Accepts only `https://` public hosts or plain `http://` on loopback (`127.0.0.1`, `localhost`, `[::1]`).
#[cfg(any(debug_assertions, test))]
fn parse_feed_endpoint(override_url: Option<&str>) -> Result<Endpoint, String> {
    let Some(raw) = override_url.map(str::trim).filter(|s| !s.is_empty()) else {
        return Ok(default_endpoint());
    };
    if raw.bytes().any(|b| b.is_ascii_control() || b.is_ascii_whitespace()) {
        return Err("status feed override contains whitespace or control characters".to_string());
    }
    if raw.contains('?') || raw.contains('#') || raw.contains('@') {
        return Err("status feed override must not contain query parameters, fragments, or userinfo".to_string());
    }
    if raw.starts_with("https://") {
        let parsed = net::policy::parse_url(raw).map_err(|e| format!("invalid HTTPS override URL: {e}"))?;
        return Ok(Endpoint::Https { url: parsed.wire(), host: parsed.host });
    }
    if let Some(rest) = raw.strip_prefix("http://") {
        let (auth, path) = match rest.find('/') {
            Some(i) => (&rest[..i], &rest[i..]),
            None => (rest, "/"),
        };
        if auth.is_empty() {
            return Err("loopback HTTP override is missing a host".to_string());
        }
        let (host_str, port) = if auth.starts_with('[') {
            if let Some(close) = auth.find(']') {
                let inner = &auth[1..close];
                let after = &auth[close + 1..];
                let p = if after.is_empty() {
                    80u16
                } else if let Some(port_str) = after.strip_prefix(':') {
                    port_str.parse::<u16>().map_err(|_| "invalid port in IPv6 loopback URL".to_string())?
                } else {
                    return Err("invalid authority in IPv6 loopback URL".to_string());
                };
                (inner, p)
            } else {
                return Err("unclosed IPv6 bracket in loopback URL".to_string());
            }
        } else if let Some((h, p_str)) = auth.rsplit_once(':') {
            let p = p_str.parse::<u16>().map_err(|_| "invalid port in loopback URL".to_string())?;
            (h, p)
        } else {
            (auth, 80u16)
        };
        if port == 0 {
            return Err("loopback URL port must be non-zero".to_string());
        }
        let ip = if host_str.eq_ignore_ascii_case("localhost") {
            std::net::IpAddr::V4(std::net::Ipv4Addr::LOCALHOST)
        } else {
            let parsed_ip: std::net::IpAddr = host_str
                .parse()
                .map_err(|_| format!("http:// status feed override only allows loopback hosts, not {host_str:?}"))?;
            if !parsed_ip.is_loopback() {
                return Err(format!("http:// status feed override only allows loopback addresses, not {host_str:?}"));
            }
            parsed_ip
        };
        return Ok(Endpoint::Loopback {
            addr: std::net::SocketAddr::new(ip, port),
            host_header: auth.to_string(),
            path_and_query: path.to_string(),
        });
    }
    Err("status feed override must use https:// or loopback http://".to_string())
}

#[cfg(any(debug_assertions, test))]
struct LoopbackFeedTransport {
    addr: std::net::SocketAddr,
    host_header: String,
}

#[cfg(any(debug_assertions, test))]
impl Transport for LoopbackFeedTransport {
    fn exchange(&self, req: WireRequest) -> kiln_manage::Result<net::Response> {
        use std::io::{Read, Write};
        let fail = || net::network_error(&req.url);
        if !self.addr.ip().is_loopback() {
            return Err(kiln_manage::Error::new(
                kiln_manage::ErrorCode::Refused,
                "status feed loopback transport only connects to loopback addresses",
            ));
        }
        let mut c = std::net::TcpStream::connect_timeout(&self.addr, CONNECT_TIMEOUT).map_err(|_| fail())?;
        c.set_read_timeout(Some(RESPONSE_TIMEOUT)).map_err(|_| fail())?;
        let mut head = format!(
            "{} {} HTTP/1.1\r\nHost: {}\r\nConnection: close\r\n",
            req.method.as_str(),
            req.url.path_and_query,
            self.host_header
        );
        for (k, v) in &req.headers {
            head.push_str(&format!("{k}: {v}\r\n"));
        }
        head.push_str("\r\n");
        c.write_all(head.as_bytes()).map_err(|_| fail())?;

        let mut raw = Vec::new();
        c.take(req.max_response + 64 * 1024).read_to_end(&mut raw).map_err(|_| fail())?;
        let end = raw.windows(4).position(|w| w == b"\r\n\r\n").ok_or_else(fail)?;
        let text = String::from_utf8_lossy(&raw[..end]).into_owned();
        let mut lines = text.split("\r\n");
        let status: u16 = lines
            .next()
            .and_then(|l| l.split(' ').nth(1))
            .and_then(|s| s.parse().ok())
            .ok_or_else(fail)?;
        let headers: Vec<(String, String)> = lines
            .filter_map(|l| l.split_once(':'))
            .map(|(k, v)| (k.trim().to_string(), v.trim().to_string()))
            .collect();
        let mut body = if status == 304 {
            Vec::new()
        } else {
            raw[end + 4..].to_vec()
        };
        let header = |n: &str| {
            headers
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(n))
                .map(|(_, v)| v.clone())
        };
        if !body.is_empty() {
            if header("transfer-encoding").is_some_and(|v| v.eq_ignore_ascii_case("chunked")) {
                body = dechunk(&body).ok_or_else(fail)?;
            } else if let Some(n) = header("content-length").and_then(|v| v.parse::<usize>().ok()) {
                if body.len() < n {
                    return Err(fail());
                }
                body.truncate(n);
            }
        }
        if body.len() as u64 > req.max_response {
            return Err(net::too_large(&req.url));
        }
        Ok(net::Response { status, headers, body })
    }
}

#[cfg(any(debug_assertions, test))]
fn dechunk(mut b: &[u8]) -> Option<Vec<u8>> {
    let mut out = Vec::new();
    loop {
        let line = b.windows(2).position(|w| w == b"\r\n")?;
        let size = usize::from_str_radix(std::str::from_utf8(&b[..line]).ok()?.split(';').next()?.trim(), 16).ok()?;
        b = &b[line + 2..];
        if size == 0 {
            return Some(out);
        }
        if b.len() < size + 2 {
            return None;
        }
        out.extend_from_slice(&b[..size]);
        b = &b[size + 2..];
    }
}

fn fetch_with_transport(
    transport: &dyn Transport,
    url: &str,
    allowed_host: &str,
    etag: Option<&str>,
    user_agent: &str,
) -> kiln_manage::Result<net::Response> {
    let policy = Policy::new("Kiln status feed").plain_host(allowed_host);
    let client = net::Client::new(policy, transport, user_agent);
    let mut req = Request::get(url)
        .max_response(MAX_FEED_BYTES)
        .allow_redirect_to(&[allowed_host]);
    if let Some(tag) = sanitize_etag(etag) {
        req = req.header("If-None-Match", &tag);
    }
    client.send(req)
}

fn resolve_endpoint() -> Endpoint {
    #[cfg(any(debug_assertions, test))]
    {
        if let Ok(raw) = std::env::var("KILN_STATUS_FEED_URL")
            && !raw.trim().is_empty()
        {
            match parse_feed_endpoint(Some(&raw)) {
                Ok(ep) => return ep,
                Err(why) => {
                    static WARNED: Once = Once::new();
                    WARNED.call_once(|| {
                        crate::commands::app::launcher_log("status", &format!("KILN_STATUS_FEED_URL ignored: {why}"));
                    });
                }
            }
        }
    }
    default_endpoint()
}

fn send_request(etag: Option<&str>, user_agent: &str) -> kiln_manage::Result<net::Response> {
    match resolve_endpoint() {
        Endpoint::Https { url, host } => {
            let transport = net::UreqTransport::with_timeouts(CONNECT_TIMEOUT, RESPONSE_TIMEOUT);
            fetch_with_transport(&transport, &url, &host, etag, user_agent)
        }
        #[cfg(any(debug_assertions, test))]
        Endpoint::Loopback { addr, host_header, path_and_query } => {
            let transport = LoopbackFeedTransport { addr, host_header };
            let url = format!("https://status.kiln.test{path_and_query}");
            fetch_with_transport(&transport, &url, "status.kiln.test", etag, user_agent)
        }
    }
}

fn current_version_string() -> &'static str {
    crate::commands::community::version()
}

fn current_build_string() -> String {
    match crate::program::get().self_update {
        Some(update) => update.this_build(current_version_string()),
        None => current_version_string().to_string(),
    }
}

fn current_update_check_enabled() -> bool {
    crate::state::read_settings().map(|s| s.update_check).unwrap_or(true)
}

fn seed_entropy() -> u64 {
    static NONCE: AtomicU64 = AtomicU64::new(1);
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0x517c_c1b7_2722_0a95);
    let pid = u64::from(std::process::id());
    let seq = NONCE.fetch_add(1, Ordering::Relaxed);
    nanos ^ (pid << 16) ^ seq.wrapping_mul(0x9e37_79b9_7f4a_7c15)
}

#[derive(Default)]
struct WakeSignal {
    fetch_gen: u64,
    reset_gen: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum WaitOutcome {
    TimeoutOrSleepJump,
    FetchNow,
    ResetTimer,
}

static ENGINE: LazyLock<Mutex<FeedEngine>> = LazyLock::new(|| {
    let accepts = crate::program::get().self_update
        .map(|update| Box::new(move |current: &str, remote: &str, channel: &str| update.accepts(current, remote, channel)) as Accepts);
    Mutex::new(FeedEngine::new(seed_entropy(), accepts))
});
static WAKE: LazyLock<(Mutex<WakeSignal>, Condvar)> =
    LazyLock::new(|| (Mutex::new(WakeSignal::default()), Condvar::new()));
static FETCH_LOCK: Mutex<()> = Mutex::new(());
static STARTED: Once = Once::new();

fn current_context() -> (&'static str, &'static str, String, bool) {
    let channel = crate::game_start::current_channel();
    let dist = crate::distribution::current().as_str();
    let build = current_build_string();
    let update_check = current_update_check_enabled();
    (channel, dist, build, update_check)
}

/// Returns the latest cached status feed snapshot immediately without network I/O.
pub fn snapshot() -> StatusFeedSnapshot {
    let (channel, dist, _, _) = current_context();
    ENGINE.lock().unwrap_or_else(|e| e.into_inner()).snapshot(channel, dist)
}

/// Requests a background feed check on window focus / resume, subject to the 30-second minimum cooldown.
pub fn wake() {
    let now = Instant::now();
    let allowed = ENGINE.lock().unwrap_or_else(|e| e.into_inner()).can_focus_wake(now);
    if !allowed {
        return;
    }
    let (lock, cv) = &*WAKE;
    let mut g = lock.lock().unwrap_or_else(|e| e.into_inner());
    g.fetch_gen = g.fetch_gen.wrapping_add(1);
    cv.notify_all();
}

/// Performs an immediate manual refresh (bypasses the 30s focus cooldown, short 2s debounce against rapid double clicks).
pub fn refresh_now(app: &AppHandle) -> StatusFeedSnapshot {
    let _fetch_guard = FETCH_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let now = Instant::now();
    {
        let mut engine = ENGINE.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(prev) = engine.last_attempt_at
            && now.saturating_duration_since(prev) < MANUAL_DEBOUNCE
        {
            let (channel, dist, _, _) = current_context();
            return engine.snapshot(channel, dist);
        }
        engine.last_attempt_at = Some(now);
        engine.checking = true;
    }

    let snap = run_fetch_cycle(Some(app));
    // Reset the background loop's sleep timer without triggering an immediate second fetch.
    let (lock, cv) = &*WAKE;
    let mut g = lock.lock().unwrap_or_else(|e| e.into_inner());
    g.reset_gen = g.reset_gen.wrapping_add(1);
    cv.notify_all();
    snap
}

fn run_fetch_cycle(app: Option<&AppHandle>) -> StatusFeedSnapshot {
    let etag = ENGINE.lock().unwrap_or_else(|e| e.into_inner()).etag.clone();
    let user_agent = format!("kiln-launcher/{}", current_version_string());
    let res = send_request(etag.as_deref(), &user_agent);
    let now_rfc = kiln_manage::util::now_rfc3339();
    let (channel, dist, build, update_check) = current_context();

    let (effects, snap) = {
        let mut engine = ENGINE.lock().unwrap_or_else(|e| e.into_inner());
        engine.last_attempt_at = Some(Instant::now());
        engine.checking = false;
        let effects = engine.apply_response(res, now_rfc, channel, &build, update_check);
        let snap = engine.snapshot(channel, dist);
        (effects, snap)
    };

    if let Some(line) = effects.log_line {
        crate::commands::app::launcher_log("status", &line);
    }
    if effects.wake_packs {
        crate::buildpacks::wake();
    }
    if effects.trigger_update_version.is_some()
        && let Some(update) = crate::program::get().self_update
        && let Some(handle) = app
    {
        let handle_for_update = handle.clone();
        tauri::async_runtime::spawn(async move {
            let _ = update.check(&handle_for_update, false).await;
        });
    }
    if effects.emit_event
        && let Some(handle) = app
    {
        let _ = handle.emit(EVENT, &snap);
    }
    snap
}

/// Waits up to `total` while monitoring for explicit [`wake`] notifications, manual-refresh timer resets, and
/// wall-clock jumps (system sleep/wake).
fn wait_cycle_with(
    wake: &(Mutex<WakeSignal>, Condvar),
    total: Duration,
    seen_fetch: &mut u64,
    seen_reset: &mut u64,
) -> WaitOutcome {
    let deadline = Instant::now() + total;
    let mut last_wall = SystemTime::now();
    let mut last_mono = Instant::now();
    let (lock, cv) = wake;

    loop {
        let now_mono = Instant::now();
        if now_mono >= deadline {
            return WaitOutcome::TimeoutOrSleepJump;
        }
        let step = (deadline - now_mono).min(SLEEP_POLL_CHUNK);
        let guard = lock.lock().unwrap_or_else(|e| e.into_inner());
        if guard.fetch_gen != *seen_fetch {
            *seen_fetch = guard.fetch_gen;
            *seen_reset = guard.reset_gen;
            return WaitOutcome::FetchNow;
        }
        if guard.reset_gen != *seen_reset {
            *seen_reset = guard.reset_gen;
            return WaitOutcome::ResetTimer;
        }
        let (guard, _) = cv
            .wait_timeout_while(guard, step, |g| g.fetch_gen == *seen_fetch && g.reset_gen == *seen_reset)
            .unwrap_or_else(|e| e.into_inner());
        if guard.fetch_gen != *seen_fetch {
            *seen_fetch = guard.fetch_gen;
            *seen_reset = guard.reset_gen;
            return WaitOutcome::FetchNow;
        }
        if guard.reset_gen != *seen_reset {
            *seen_reset = guard.reset_gen;
            return WaitOutcome::ResetTimer;
        }
        drop(guard);

        let now_wall = SystemTime::now();
        let after_mono = Instant::now();
        if wall_clock_jumped(last_wall, now_wall, last_mono, after_mono, SLEEP_JUMP_THRESHOLD) {
            return WaitOutcome::TimeoutOrSleepJump;
        }
        last_wall = now_wall;
        last_mono = after_mono;
    }
}

fn wall_clock_jumped(
    before_wall: SystemTime,
    after_wall: SystemTime,
    before_mono: Instant,
    after_mono: Instant,
    threshold: Duration,
) -> bool {
    let wall_delta = after_wall.duration_since(before_wall).unwrap_or(Duration::ZERO);
    let mono_delta = after_mono.saturating_duration_since(before_mono);
    wall_delta.saturating_sub(mono_delta) >= threshold
}

/// Starts the background conditional HTTP status feed poller once per launcher process.
pub fn start(app: AppHandle) {
    STARTED.call_once(|| {
        let _ = std::thread::Builder::new().name("kiln-status-feed".into()).spawn(move || {
            // Seed automatic focus cooldown at launch without tripping manual refresh debounce before the first fetch.
            ENGINE.lock().unwrap_or_else(|e| e.into_inner()).last_focus_wake_at = Some(Instant::now());
            std::thread::sleep(STARTUP_DELAY);
            // Catch up counters in case wake()/refresh_now() fired during startup sleep.
            let (mut seen_fetch, mut seen_reset) = {
                let g = WAKE.0.lock().unwrap_or_else(|e| e.into_inner());
                (g.fetch_gen, g.reset_gen)
            };

            loop {
                {
                    let _fetch_guard = FETCH_LOCK.lock().unwrap_or_else(|e| e.into_inner());
                    {
                        let mut engine = ENGINE.lock().unwrap_or_else(|e| e.into_inner());
                        engine.last_attempt_at = Some(Instant::now());
                        engine.checking = true;
                    }
                    let _ = run_fetch_cycle(Some(&app));
                }
                loop {
                    let delay = ENGINE.lock().unwrap_or_else(|e| e.into_inner()).next_delay();
                    match wait_cycle_with(&WAKE, delay, &mut seen_fetch, &mut seen_reset) {
                        WaitOutcome::ResetTimer => continue,
                        WaitOutcome::FetchNow | WaitOutcome::TimeoutOrSleepJump => break,
                    }
                }
            }
        });
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use kiln_manage::net::fake::{FakeTransport, Reply};
    use kiln_manage::net::Method;
    use std::io::{Read, Write};
    use std::net::TcpListener;

    fn sample_feed_json(version: &str, updated_at: &str, packs_sha: Option<&str>) -> String {
        serde_json::json!({
            "format": 1,
            "updatedAt": updated_at,
            "pollSeconds": { "min": 60, "max": 180 },
            "latest": {
                "stable": null,
                "dev": {
                    "version": version,
                    "publishedAt": updated_at,
                    "summary": "Live update test build",
                    "notesUrl": "https://frostdev.io/kiln/changelog"
                },
                "beta": null
            },
            "packs": packs_sha.map(|sha| serde_json::json!({
                "updatedAt": updated_at,
                "indexSha256": sha,
                "latestBuild": "12345"
            })),
            "announcements": [
                {
                    "id": "patch-day",
                    "severity": "warning",
                    "title": "Enshrouded updated today",
                    "body": "Updating build compatibility automatically.",
                    "actionLabel": "Details",
                    "actionUrl": "https://frostdev.io/kiln",
                    "channels": ["dev"],
                    "distributions": ["direct", "nexus"],
                    "minVersion": null,
                    "maxVersion": null,
                    "dismissible": true,
                    "notify": false,
                    "startsAt": "2026-12-09T00:00:00Z",
                    "expiresAt": "2026-12-10T00:00:00Z"
                }
            ]
        })
        .to_string()
    }

    #[test]
    fn conditional_etag_304_leaves_feed_untouched_and_zero_event_churn() {
        let mut engine = FeedEngine::new(42, None);
        let t1 = FakeTransport::new();
        t1.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.99", "2026-12-09T16:45:00Z", Some("abcd")))
                .with_header("ETag", "\"v1-abc\""),
        );
        let r1 = fetch_with_transport(&t1, FEED_URL, "frostdev.io", engine.etag.as_deref(), "kiln-launcher/0.2.0-dev.32.32");
        let e1 = engine.apply_response(r1, "2026-12-09T16:46:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert!(e1.emit_event);
        assert!(!e1.wake_packs, "initial baseline feed must not wake buildpacks redundantly on startup");
        assert_eq!(engine.etag.as_deref(), Some("\"v1-abc\""));
        let cached_before = engine.feed.clone();

        let t2 = FakeTransport::new();
        t2.reply(Method::Get, FEED_URL, Reply::status(304));
        let r2 = fetch_with_transport(&t2, FEED_URL, "frostdev.io", engine.etag.as_deref(), "kiln-launcher/0.2.0-dev.32.32");
        let req2 = &t2.requests()[0];
        assert_eq!(req2.header("if-none-match"), Some("\"v1-abc\""));
        assert!(req2.header("cookie").is_none());
        let e2 = engine.apply_response(r2, "2026-12-09T16:47:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert!(!e2.emit_event, "304 must not churn Tauri events");
        assert!(!e2.wake_packs, "304 must not re-wake buildpacks");
        assert_eq!(e2.trigger_update_version, None);
        assert_eq!(engine.feed, cached_before);
        assert_eq!(engine.etag.as_deref(), Some("\"v1-abc\""));
    }

    #[test]
    fn not_found_404_resets_to_empty_without_error_or_backoff() {
        let mut engine = FeedEngine::new(9, None);
        let t = FakeTransport::new();
        t.reply(Method::Get, FEED_URL, Reply::status(404));
        let r = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let eff = engine.apply_response(r, "2026-12-09T16:46:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert_eq!(engine.last_error, None);
        assert_eq!(engine.consecutive_failures, 0);
        assert_eq!(engine.feed, StatusFeed::empty());
        assert!(!eff.emit_event);
        assert!(eff.log_line.is_none());

        // Cached announcements and ETag from a prior 200 are cleared cleanly on 404 without logging an error.
        t.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.99", "2026-12-09T16:45:00Z", Some("sha1")))
                .with_header("ETag", "\"cached-etag\""),
        );
        let r200 = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let e200 = engine.apply_response(r200, "2026-12-09T16:46:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert!(e200.emit_event);
        assert_eq!(engine.feed.announcements.len(), 1);
        assert_eq!(engine.etag.as_deref(), Some("\"cached-etag\""));

        t.reply(Method::Get, FEED_URL, Reply::status(404));
        let r404 = fetch_with_transport(&t, FEED_URL, "frostdev.io", engine.etag.as_deref(), "kiln-launcher/0.2.0-dev.32.32");
        let e404 = engine.apply_response(r404, "2026-12-09T16:47:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert!(e404.emit_event);
        assert!(e404.log_line.is_none());
        assert_eq!(engine.feed, StatusFeed::empty());
        assert_eq!(engine.etag, None);
        assert_eq!(engine.last_error, None);
    }

    #[test]
    fn server_error_backoff_schedule_and_single_failure_log() {
        let mut engine = FeedEngine::new(7, None);
        let t = FakeTransport::new();
        for expected_secs in [60u64, 120, 240, 480, 600, 600] {
            t.reply(Method::Get, FEED_URL, Reply::status(503));
            let r = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
            let eff = engine.apply_response(r, "2026-12-09T16:46:00Z".into(), "dev", "0.2.0-dev.32.32", true);
            if engine.consecutive_failures == 1 {
                assert!(eff.log_line.is_some(), "first failure should log once");
            } else {
                assert!(eff.log_line.is_none(), "repeat failures must not spam launcher.log");
            }
            assert_eq!(engine.next_delay().as_secs(), expected_secs);
        }

        // Recovery clears error and resets failure counter + logs recovery once.
        t.reply(Method::Get, FEED_URL, Reply::status(304));
        let r = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let eff = engine.apply_response(r, "2026-12-09T16:50:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert_eq!(engine.consecutive_failures, 0);
        assert_eq!(engine.last_error, None);
        assert!(eff.emit_event);
        assert!(eff.log_line.is_some());
    }

    #[test]
    fn poll_seconds_clamping_and_uniform_jitter_bounds() {
        assert_eq!(PollSeconds { min: 5, max: 10 }.clamped(), (60, 60));
        assert_eq!(PollSeconds { min: 200, max: 120 }.clamped(), (200, 200));
        assert_eq!(PollSeconds { min: 10, max: 99999 }.clamped(), (60, 3600));
        for seed in 0..500u64 {
            let v = jittered_interval_secs(PollSeconds::default(), seed * 997);
            assert!((60..=180).contains(&v));
        }
    }

    #[test]
    fn packs_change_wakes_only_when_updated_at_or_sha_changes() {
        let mut engine = FeedEngine::new(1, None);
        let t = FakeTransport::new();
        t.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.32", "2026-12-09T12:00:00Z", Some("sha1"))),
        );
        let r1 = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let e1 = engine.apply_response(r1, "2026-12-09T12:01:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert!(!e1.wake_packs, "startup baseline feed should not trigger redundant buildpacks fetch");

        // Identical packs payload on re-fetch must not wake buildpacks.
        t.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.33", "2026-12-09T12:00:00Z", Some("sha1"))),
        );
        let r2 = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let e2 = engine.apply_response(r2, "2026-12-09T12:02:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert!(!e2.wake_packs);

        // New sha wakes buildpacks immediately.
        t.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.33", "2026-12-09T12:05:00Z", Some("sha2"))),
        );
        let r3 = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let e3 = engine.apply_response(r3, "2026-12-09T12:06:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert!(e3.wake_packs);

        // Packs starting as None then appearing after baseline wakes buildpacks.
        let mut engine2 = FeedEngine::new(2, None);
        t.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.32", "2026-12-09T12:00:00Z", None)),
        );
        let b1 = engine2.apply_response(
            fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32"),
            "2026-12-09T12:01:00Z".into(),
            "dev",
            "0.2.0-dev.32.32",
            true,
        );
        assert!(!b1.wake_packs);
        t.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.32", "2026-12-09T12:02:00Z", Some("sha3"))),
        );
        let b2 = engine2.apply_response(
            fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32"),
            "2026-12-09T12:02:00Z".into(),
            "dev",
            "0.2.0-dev.32.32",
            true,
        );
        assert!(b2.wake_packs);
    }

    /// A stand-in for the self-update's rule: a higher version. What the real one takes on each channel, test builds
    /// included, is tested beside it (selfupdate/feed.rs).
    fn higher() -> Option<Accepts> {
        use kiln_manage::semver::SemVersion;
        Some(Box::new(|current, remote, _| {
            SemVersion::parse(remote).unwrap().compare(&SemVersion::parse(current).unwrap()) == std::cmp::Ordering::Greater
        }))
    }

    #[test]
    fn direct_build_triggers_self_update_once_per_new_version() {
        let mut engine = FeedEngine::new(3, higher());
        let t = FakeTransport::new();
        t.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.40", "2026-12-09T16:45:00Z", None)),
        );
        let r1 = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let e1 = engine.apply_response(r1, "2026-12-09T16:46:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert_eq!(e1.trigger_update_version.as_deref(), Some("0.2.0-dev.32.40"));

        // Second 200 with same newer version on same channel must NOT re-trigger selfupdate check.
        t.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.40", "2026-12-09T16:47:00Z", None)),
        );
        let r2 = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let e2 = engine.apply_response(r2, "2026-12-09T16:48:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert_eq!(e2.trigger_update_version, None);

        // Channel switching must NOT be blocked by a stale last_triggered_update from another channel.
        let both_json = serde_json::json!({
            "format": 1,
            "updatedAt": "2026-12-09T16:50:00Z",
            "latest": {
                "dev": { "version": "0.2.0-dev.32.40" },
                "beta": { "version": "0.2.0-dev.32.40" }
            }
        })
        .to_string();
        let mut ch_engine = FeedEngine::new(33, higher());
        t.reply(Method::Get, FEED_URL, Reply::json(200, &both_json));
        let c1 = ch_engine.apply_response(
            fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32"),
            "2026-12-09T16:50:00Z".into(),
            "dev",
            "0.2.0-dev.32.32",
            true,
        );
        assert_eq!(c1.trigger_update_version.as_deref(), Some("0.2.0-dev.32.40"));
        t.reply(Method::Get, FEED_URL, Reply::status(304));
        let c2 = ch_engine.apply_response(
            fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32"),
            "2026-12-09T16:51:00Z".into(),
            "beta",
            "0.2.0-dev.32.32",
            true,
        );
        assert_eq!(c2.trigger_update_version.as_deref(), Some("0.2.0-dev.32.40"));

        // A test build's beta number and the channel reach the rule as they are, and its answer decides.
        let beta_json = serde_json::json!({
            "format": 1,
            "latest": {
                "beta": { "version": "0.2.0-dev.32.40+beta.2" }
            }
        })
        .to_string();
        let asked = std::sync::Arc::new(Mutex::new(Vec::new()));
        let answers = |yes: bool| {
            let asked = asked.clone();
            Some(Box::new(move |current: &str, remote: &str, channel: &str| {
                asked.lock().unwrap().push([current, remote, channel].map(String::from));
                yes
            }) as Accepts)
        };
        let mut beta_engine = FeedEngine::new(34, answers(true));
        t.reply(Method::Get, FEED_URL, Reply::json(200, &beta_json));
        let b_up = beta_engine.apply_response(
            fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.40"),
            "2026-12-09T16:52:00Z".into(),
            "beta",
            "0.2.0-dev.32.40+beta.1",
            true,
        );
        assert_eq!(b_up.trigger_update_version.as_deref(), Some("0.2.0-dev.32.40+beta.2"));
        t.reply(Method::Get, FEED_URL, Reply::json(200, &beta_json));
        let b_down = FeedEngine::new(35, answers(false)).apply_response(
            fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.40"),
            "2026-12-09T16:52:00Z".into(),
            "beta",
            "0.2.0-dev.32.40",
            true,
        );
        assert_eq!(b_down.trigger_update_version, None);
        assert_eq!(*asked.lock().unwrap(), [
            ["0.2.0-dev.32.40+beta.1", "0.2.0-dev.32.40+beta.2", "beta"],
            ["0.2.0-dev.32.40", "0.2.0-dev.32.40+beta.2", "beta"],
        ]);

        // When update_check setting is disabled, no trigger happens even for newer version,
        // and enabling it later triggers on subsequent 304.
        let mut engine_off = FeedEngine::new(4, higher());
        t.reply(
            Method::Get,
            FEED_URL,
            Reply::json(200, &sample_feed_json("0.2.0-dev.32.50", "2026-12-09T16:49:00Z", None)),
        );
        let r3 = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let e3 = engine_off.apply_response(r3, "2026-12-09T16:50:00Z".into(), "dev", "0.2.0-dev.32.32", false);
        assert_eq!(e3.trigger_update_version, None);
        t.reply(Method::Get, FEED_URL, Reply::status(304));
        let e4 = engine_off.apply_response(
            fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32"),
            "2026-12-09T16:51:00Z".into(),
            "dev",
            "0.2.0-dev.32.32",
            true,
        );
        assert_eq!(e4.trigger_update_version.as_deref(), Some("0.2.0-dev.32.50"));

        // A launcher without a self-update (the Nexus Mods build) hears of the same version and starts nothing.
        let mut nexus = FeedEngine::new(36, None);
        for reply in [Reply::json(200, &sample_feed_json("0.2.0-dev.32.50", "2026-12-09T16:49:00Z", None)), Reply::status(304)] {
            t.reply(Method::Get, FEED_URL, reply);
            let r = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
            let e = nexus.apply_response(r, "2026-12-09T16:52:00Z".into(), "dev", "0.2.0-dev.32.32", true);
            assert_eq!(e.trigger_update_version, None);
        }
        assert_eq!(nexus.last_success_at.as_deref(), Some("2026-12-09T16:52:00Z"));
    }

    #[test]
    fn sanitizes_non_https_and_unsafe_urls() {
        assert!(is_safe_https_url("https://frostdev.io/kiln"));
        assert!(is_safe_https_url("https://frostdev.io/kiln#faq"));
        assert!(is_safe_https_url("https://www.nexusmods.com/enshrouded/mods/301"));
        assert!(!is_safe_https_url("http://frostdev.io/kiln"));
        assert!(!is_safe_https_url("javascript:alert(1)"));
        assert!(!is_safe_https_url("file:///etc/passwd"));
        assert!(!is_safe_https_url("https://localhost/feed.json"));
        assert!(!is_safe_https_url("https://user:pass@frostdev.io/kiln"));
        assert!(!is_safe_https_url("https://127.0.0.1/feed.json"));
        assert!(!is_safe_https_url("https://frostdev.io:8443/kiln"));

        let json = serde_json::json!({
            "format": 1,
            "announcements": [
                {
                    "id": "xss",
                    "severity": "info",
                    "title": "Test",
                    "actionLabel": "Click",
                    "actionUrl": "javascript:alert(1)"
                },
                {
                    "id": "ok",
                    "severity": "critical",
                    "title": "OK",
                    "actionLabel": "Read",
                    "actionUrl": "https://frostdev.io/kiln/news#latest"
                }
            ]
        });
        let parsed: StatusFeed = serde_json::from_value(json).unwrap();
        let clean = sanitize_feed(parsed);
        assert_eq!(clean.announcements[0].action_url, None);
        assert_eq!(clean.announcements[1].action_url.as_deref(), Some("https://frostdev.io/kiln/news#latest"));
    }

    #[test]
    fn etag_sanitization_rejects_control_and_non_ascii_and_null_fields_deserialize() {
        assert_eq!(sanitize_etag(Some("\"abc\"")), Some("\"abc\"".to_string()));
        assert_eq!(sanitize_etag(Some("v1\r\nX-Evil: 1")), None);
        assert_eq!(sanitize_etag(Some("v1\u{00e9}")), None);
        assert_eq!(sanitize_etag(Some(&"a".repeat(MAX_ETAG_BYTES + 1))), None);

        let parsed: StatusFeed = serde_json::from_str(
            r#"{"format":1,"pollSeconds":null,"latest":null,"packs":null,"announcements":null}"#,
        )
        .unwrap();
        assert_eq!(parsed.poll_seconds, PollSeconds::default());
        assert_eq!(parsed.latest, LatestReleases::default());
        assert!(parsed.announcements.is_empty());
    }

    #[test]
    fn status_feed_contains_zero_nexus_release_check_needles() {
        assert!(!FEED_URL.contains("/kiln/updates"));
        assert!(!FEED_URL.contains("tauri-plugin-updater"));
        assert!(!FEED_URL.contains("updates-dev"));
        assert!(!FEED_URL.contains("updates-beta"));
        assert!(!FEED_URL.contains("/releases/latest/download/latest.json"));
    }

    #[test]
    fn wait_cycle_distinguishes_timer_reset_from_fetch_wake() {
        let wake = (Mutex::new(WakeSignal::default()), Condvar::new());
        let mut seen_fetch = 0;
        let mut seen_reset = 0;
        {
            let mut g = wake.0.lock().unwrap();
            g.reset_gen += 1;
        }
        assert_eq!(
            wait_cycle_with(&wake, Duration::from_secs(5), &mut seen_fetch, &mut seen_reset),
            WaitOutcome::ResetTimer
        );
        assert_eq!(seen_reset, 1);
        assert_eq!(seen_fetch, 0);

        {
            let mut g = wake.0.lock().unwrap();
            g.fetch_gen += 1;
        }
        assert_eq!(
            wait_cycle_with(&wake, Duration::from_secs(5), &mut seen_fetch, &mut seen_reset),
            WaitOutcome::FetchNow
        );
        assert_eq!(seen_fetch, 1);
    }

    #[test]
    fn focus_cooldown_and_sleep_wall_clock_jump_detection() {
        let mut engine = FeedEngine::new(5, None);
        let t0 = Instant::now();
        // Startup seeds last_focus_wake_at (suppressing automatic focus wakes for 30s) without setting last_attempt_at.
        engine.last_focus_wake_at = Some(t0);
        assert!(engine.last_attempt_at.is_none());
        assert!(!engine.can_focus_wake(t0 + Duration::from_secs(10)));
        assert!(!engine.can_focus_wake(t0 + Duration::from_secs(29)));
        assert!(engine.can_focus_wake(t0 + Duration::from_secs(30)));
        assert!(!engine.can_focus_wake(t0 + Duration::from_secs(40)));
        assert!(engine.can_focus_wake(t0 + Duration::from_secs(60)));

        let wall0 = UNIX_EPOCH + Duration::from_secs(1_700_000_000);
        let mono0 = Instant::now();
        assert!(!wall_clock_jumped(wall0, wall0 + Duration::from_secs(10), mono0, mono0, SLEEP_JUMP_THRESHOLD));
        assert!(wall_clock_jumped(wall0, wall0 + Duration::from_secs(60), mono0, mono0, SLEEP_JUMP_THRESHOLD));
    }

    #[test]
    fn override_url_allows_only_loopback_http_or_public_https() {
        assert_eq!(parse_feed_endpoint(None).unwrap(), default_endpoint());
        assert!(matches!(parse_feed_endpoint(Some("http://127.0.0.1:8787/status/feed.json")), Ok(Endpoint::Loopback { .. })));
        assert!(matches!(parse_feed_endpoint(Some("http://localhost:8787/feed.json")), Ok(Endpoint::Loopback { .. })));
        assert!(matches!(parse_feed_endpoint(Some("https://staging.frostdev.io/feed.json")), Ok(Endpoint::Https { .. })));
        assert!(parse_feed_endpoint(Some("http://frostdev.io/feed.json")).is_err());
        assert!(parse_feed_endpoint(Some("http://192.168.1.50:8080/feed.json")).is_err());
        assert!(parse_feed_endpoint(Some("https://frostdev.io/feed.json?user=1")).is_err());
        assert!(parse_feed_endpoint(Some("file:///tmp/feed.json")).is_err());
    }

    #[test]
    fn loopback_http_server_round_trip_supports_200_and_304() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        let body = sample_feed_json("0.2.0-dev.32.99", "2026-12-09T16:45:00Z", None);
        let body_clone = body.clone();

        let server = std::thread::spawn(move || {
            for idx in 0..2 {
                let (mut stream, _) = listener.accept().unwrap();
                let mut buf = [0u8; 2048];
                let n = stream.read(&mut buf).unwrap();
                let req = String::from_utf8_lossy(&buf[..n]).to_string();
                if idx == 0 {
                    assert!(req.contains("GET /feed.json HTTP/1.1"));
                    let reply = format!(
                        "HTTP/1.1 200 OK\r\nETag: \"loop-1\"\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                        body_clone.len(),
                        body_clone
                    );
                    stream.write_all(reply.as_bytes()).unwrap();
                } else {
                    assert!(req.to_ascii_lowercase().contains("if-none-match: \"loop-1\""));
                    stream
                        .write_all(b"HTTP/1.1 304 Not Modified\r\nETag: \"loop-1\"\r\nConnection: close\r\n\r\n")
                        .unwrap();
                }
            }
        });

        let Endpoint::Loopback { addr: ep_addr, host_header, path_and_query } =
            parse_feed_endpoint(Some(&format!("http://{addr}/feed.json"))).unwrap()
        else {
            panic!("expected loopback endpoint");
        };
        let transport = LoopbackFeedTransport { addr: ep_addr, host_header };
        let mut engine = FeedEngine::new(11, None);

        let url = format!("https://status.kiln.test{path_and_query}");
        let r1 = fetch_with_transport(&transport, &url, "status.kiln.test", None, "kiln-launcher/0.2.0-dev.32.32");
        let e1 = engine.apply_response(r1, "2026-12-09T16:46:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert!(e1.emit_event);
        assert_eq!(engine.etag.as_deref(), Some("\"loop-1\""));
        assert_eq!(engine.feed.announcements.len(), 1);

        let r2 = fetch_with_transport(
            &transport,
            &url,
            "status.kiln.test",
            engine.etag.as_deref(),
            "kiln-launcher/0.2.0-dev.32.32",
        );
        let e2 = engine.apply_response(r2, "2026-12-09T16:47:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert!(!e2.emit_event);
        assert_eq!(engine.feed.announcements.len(), 1);

        server.join().unwrap();
    }

    #[test]
    fn oversize_response_is_rejected_and_enters_backoff() {
        let mut engine = FeedEngine::new(13, None);
        let t = FakeTransport::new();
        let oversized = vec![b' '; (MAX_FEED_BYTES + 128) as usize];
        t.reply(Method::Get, FEED_URL, Reply::bytes(200, &oversized));
        let r = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/0.2.0-dev.32.32");
        let eff = engine.apply_response(r, "2026-12-09T16:46:00Z".into(), "dev", "0.2.0-dev.32.32", true);
        assert_eq!(engine.consecutive_failures, 1);
        assert!(eff.log_line.is_some());
        assert_eq!(engine.feed, StatusFeed::empty());
    }

    // ---------------------------------------------------------------- Play widgets (0.2.0-dev.33.17)

    /// The 33.16 launcher's parser, frozen: the same structs and serde attributes as `status_feed.rs` at 315a87080
    /// (before `widgets` and `headline`), so a feed carrying the new keys is proven to still parse there.
    #[allow(dead_code)]
    mod v33_16 {
        use super::super::{Announcement, PacksFeed, PollSeconds, null_as_default};
        use serde::Deserialize;

        #[derive(Debug, Deserialize)]
        #[serde(rename_all = "camelCase")]
        pub struct StatusFeed {
            pub format: u32,
            #[serde(default)]
            pub updated_at: Option<String>,
            #[serde(default, deserialize_with = "null_as_default")]
            pub poll_seconds: PollSeconds,
            #[serde(default, deserialize_with = "null_as_default")]
            pub latest: LatestReleases,
            #[serde(default)]
            pub packs: Option<PacksFeed>,
            #[serde(default, deserialize_with = "null_as_default")]
            pub announcements: Vec<Announcement>,
        }
        #[derive(Debug, Default, Deserialize)]
        #[serde(rename_all = "camelCase")]
        pub struct LatestReleases {
            #[serde(default)]
            pub stable: Option<ReleaseEntry>,
            #[serde(default)]
            pub dev: Option<ReleaseEntry>,
            #[serde(default)]
            pub beta: Option<ReleaseEntry>,
        }
        #[derive(Debug, Deserialize)]
        #[serde(rename_all = "camelCase")]
        pub struct ReleaseEntry {
            pub version: String,
            #[serde(default)]
            pub published_at: Option<String>,
            #[serde(default)]
            pub summary: Option<String>,
            #[serde(default)]
            pub notes_url: Option<String>,
        }
    }

    fn widgets_feed_json(widgets: serde_json::Value) -> String {
        let mut v: serde_json::Value = serde_json::from_str(&sample_feed_json("0.2.0-dev.33.17", "2026-12-18T20:00:00Z", None)).unwrap();
        v["latest"]["dev"]["headline"] = serde_json::json!("Widgets above the arch");
        v["widgets"] = widgets;
        v.to_string()
    }

    fn full_widgets() -> serde_json::Value {
        serde_json::json!({
            "rotateSeconds": 10,
            "slides": [
                { "id": "news", "type": "news" },
                { "id": "last", "type": "lastPlayed" },
                { "id": "jam", "type": "card", "kicker": "Event", "title": "Build jam this weekend",
                  "body": "Show us your best base.", "actionLabel": "Details", "actionUrl": "https://frostdev.io/kiln",
                  "channels": ["dev", "beta"], "distributions": ["direct"], "minVersion": "0.2.0-dev.33.17",
                  "startsAt": "2026-12-19T00:00:00Z", "expiresAt": "2026-12-22T00:00:00Z" }
            ]
        })
    }

    fn slide(v: serde_json::Value) -> Option<WidgetSlide> {
        parse_slide(&v)
    }

    #[test]
    fn widgets_key_is_additive_old_parser_accepts_it_and_new_parser_accepts_feeds_without_it() {
        assert!(!include_str!("status_feed.rs").contains(concat!("deny_unknown", "_fields")));
        let with = widgets_feed_json(full_widgets());
        // a 33.16 launcher: parses, keeps everything it knows, ignores `widgets` and `headline`
        let old: v33_16::StatusFeed = serde_json::from_str(&with).expect("33.16 parser accepts a feed with widgets");
        assert_eq!(old.format, 1);
        assert_eq!(old.latest.dev.as_ref().unwrap().version, "0.2.0-dev.33.17");
        assert_eq!(old.announcements.len(), 1);
        // even a malformed widgets value is just an unknown key there
        let odd = widgets_feed_json(serde_json::json!("not an object"));
        assert!(serde_json::from_str::<v33_16::StatusFeed>(&odd).is_ok());
        // this launcher: reads them
        let new: StatusFeed = serde_json::from_str(&with).unwrap();
        let w = new.widgets.as_ref().expect("widgets parsed");
        assert_eq!(w.rotate_seconds, 10);
        assert_eq!(w.slides.iter().map(|s| s.kind).collect::<Vec<_>>(), [WidgetKind::News, WidgetKind::LastPlayed, WidgetKind::Card]);
        assert_eq!(new.latest.dev.as_ref().unwrap().headline.as_deref(), Some("Widgets above the arch"));
        // and a feed without the key (every feed before 33.17) has no widgets: the launcher's defaults
        let without: StatusFeed = serde_json::from_str(&sample_feed_json("0.2.0-dev.33.16", "2026-12-18T15:29:00Z", None)).unwrap();
        assert_eq!(without.widgets, None);
        assert_eq!(without.latest.dev.as_ref().unwrap().headline, None);
        assert_eq!(StatusFeed::empty().widgets, None);
        // the snapshot's JSON (what the UI gets) names the slide type `type`, camelCase fields, no empty extras
        let json = serde_json::to_value(&new).unwrap();
        assert_eq!(json["widgets"]["slides"][1], serde_json::json!({ "id": "last", "type": "lastPlayed" }));
        assert_eq!(json["widgets"]["slides"][2]["actionUrl"], "https://frostdev.io/kiln");
        assert!(serde_json::to_value(&without).unwrap().get("widgets").is_none());
    }

    #[test]
    fn malformed_widgets_or_headline_never_fail_the_feed() {
        for bad in [
            serde_json::json!("x"),
            serde_json::json!(42),
            serde_json::json!([]),
            serde_json::json!({}),
            serde_json::json!({ "slides": "x" }),
            serde_json::json!({ "slides": [1, "two", null, { "id": 5 }, { "id": "a", "type": "video" }] }),
        ] {
            let mut v: serde_json::Value = serde_json::from_str(&widgets_feed_json(bad.clone())).unwrap();
            v["latest"]["dev"]["headline"] = serde_json::json!({ "nested": true });
            let feed: StatusFeed = serde_json::from_value(v).unwrap_or_else(|e| panic!("{bad}: {e}"));
            assert_eq!(feed.widgets, None, "{bad} means the defaults");
            assert_eq!(feed.latest.dev.as_ref().unwrap().headline, None);
            assert_eq!(feed.announcements.len(), 1, "the notices survive a bad widgets value");
        }
        // through the engine too: a 200 with garbage widgets is a good feed, not a failure
        let mut engine = FeedEngine::new(7, None);
        let t = FakeTransport::new();
        t.reply(Method::Get, FEED_URL, Reply::json(200, &widgets_feed_json(serde_json::json!({ "slides": 3 }))));
        let r = fetch_with_transport(&t, FEED_URL, "frostdev.io", None, "kiln-launcher/test");
        let eff = engine.apply_response(r, "2026-12-18T20:00:00Z".into(), "dev", "0.2.0-dev.33.17", false);
        assert!(eff.emit_event);
        assert_eq!(engine.last_error, None);
        assert_eq!(engine.feed.widgets, None);
    }

    #[test]
    fn widget_defaults_rotation_clamp_slide_cap_and_skips() {
        let w = parse_widgets(&serde_json::json!({ "slides": [{ "id": "n", "type": "news" }] })).unwrap();
        assert_eq!(w.rotate_seconds, DEFAULT_ROTATE_SECS);
        for (given, want) in [(1.0, MIN_ROTATE_SECS), (3.6, MIN_ROTATE_SECS), (12.4, 12), (999.0, MAX_ROTATE_SECS), (-5.0, MIN_ROTATE_SECS)] {
            let w = parse_widgets(&serde_json::json!({ "rotateSeconds": given, "slides": [] })).unwrap();
            assert_eq!(w.rotate_seconds, want, "{given}");
        }
        assert_eq!(parse_widgets(&serde_json::json!({ "rotateSeconds": "fast", "slides": [] })).unwrap().rotate_seconds, DEFAULT_ROTATE_SECS);
        // explicit [] = the operator turned the slot off; a list where nothing survives = the defaults
        assert_eq!(parse_widgets(&serde_json::json!({ "slides": [] })).unwrap().slides, vec![]);
        assert_eq!(parse_widgets(&serde_json::json!({ "slides": [{ "id": "x", "type": "poll" }] })), None);
        // unknown types, bad ids, duplicate ids and title-less cards are skipped one by one
        let w = parse_widgets(&serde_json::json!({ "slides": [
            { "id": "a", "type": "poll" },
            { "id": "-bad", "type": "news" },
            { "id": "has space", "type": "news" },
            { "id": "n", "type": "news" },
            { "id": "n", "type": "lastPlayed" },
            { "id": "c1", "type": "card" },
            { "id": "c2", "type": "card", "title": "   " },
            { "id": "c3", "type": "card", "title": 7 },
            { "id": "c4", "type": "card", "title": "Kept" },
        ] }))
        .unwrap();
        assert_eq!(w.slides.iter().map(|s| s.id.as_str()).collect::<Vec<_>>(), ["n", "c4"]);
        // at most MAX_WIDGET_SLIDES
        let many: Vec<_> = (0..20).map(|i| serde_json::json!({ "id": format!("c{i}"), "type": "card", "title": "T" })).collect();
        assert_eq!(parse_widgets(&serde_json::json!({ "slides": many })).unwrap().slides.len(), MAX_WIDGET_SLIDES);
        // the built-in slides draw their own words: feed text on them is dropped
        let n = slide(serde_json::json!({ "id": "n", "type": "news", "title": "X", "body": "Y", "actionUrl": "https://frostdev.io", "actionLabel": "Go" })).unwrap();
        assert_eq!((n.title, n.body, n.action_url), (None, None, None));
    }

    #[test]
    fn widget_text_is_plain_capped_and_cleaned() {
        let long = "word ".repeat(100);
        let c = slide(serde_json::json!({ "id": "c", "type": "card", "kicker": "A very long kicker that goes on and on",
            "title": format!("Title\u{202E}evil\u{200B} \n\t with   gaps {long}"), "body": long, "actionLabel": "L".repeat(80),
            "actionUrl": "https://frostdev.io/kiln" }))
        .unwrap();
        let title = c.title.unwrap();
        assert!(title.starts_with("Titleevil with gaps word"), "{title}");
        assert!(title.chars().count() <= TITLE_MAX && title.ends_with('…'), "{title}");
        assert!(c.kicker.unwrap().chars().count() <= KICKER_MAX);
        let body = c.body.unwrap();
        assert!(body.chars().count() <= BODY_MAX && body.ends_with("word…"), "{body}");
        assert_eq!(c.action_label.unwrap().chars().count(), ACTION_LABEL_MAX);
        assert_eq!(clean_text("  a\u{0}b \r\n c  ", 10).as_deref(), Some("a b c"));
        assert_eq!(clean_text("\u{200B}\u{FEFF} ", 10), None);
        assert_eq!(clean_text("Kiln ✦ 火 news", 20).as_deref(), Some("Kiln ✦ 火 news"));
        // a headline on latest.<channel> is cleaned and capped the same way
        let mut v: serde_json::Value = serde_json::from_str(&widgets_feed_json(serde_json::Value::Null)).unwrap();
        v["latest"]["dev"]["headline"] = serde_json::json!(format!("Big\u{0007} {long}"));
        let feed = sanitize_feed(serde_json::from_value(v).unwrap());
        let h = feed.latest.dev.unwrap().headline.unwrap();
        assert!(h.starts_with("Big word") && h.chars().count() <= HEADLINE_MAX, "{h}");
    }

    #[test]
    fn widget_links_only_safe_https_with_a_label() {
        let card = |url: &str, label: Option<&str>| {
            slide(serde_json::json!({ "id": "c", "type": "card", "title": "T", "actionUrl": url, "actionLabel": label })).unwrap()
        };
        for bad in [
            "http://frostdev.io/kiln",
            "javascript:alert(1)",
            "https://localhost/x",
            "https://user@frostdev.io/",
            "https://frostdev.io/a b",
            " https://frostdev.io/",
            "file:///etc/passwd",
            "https://[::1]/",
            "https://intranet/",
        ] {
            let c = card(bad, Some("Open"));
            assert_eq!((c.action_url, c.action_label), (None, None), "{bad}");
        }
        let ok = card("https://frostdev.io/kiln/announcements/dev-33-17", Some("What's new"));
        assert_eq!(ok.action_url.as_deref(), Some("https://frostdev.io/kiln/announcements/dev-33-17"));
        assert_eq!(ok.action_label.as_deref(), Some("What's new"));
        // a link without words (or words without a link) is no button
        assert_eq!(card("https://frostdev.io/kiln", None).action_url, None);
        assert_eq!(card("https://frostdev.io/kiln", Some("  ")).action_url, None);
    }

    #[test]
    fn sponsored_slides_carry_the_launchers_label_any_https_link_and_a_frostdev_picture_only() {
        let sp = |extra: serde_json::Value| {
            let mut v = serde_json::json!({ "id": "sp", "type": "sponsored", "title": "Hosting by Example" });
            v.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            slide(v)
        };
        let s = sp(serde_json::json!({
            "kicker": "Totally not an ad", "body": "Servers from $5.", "actionLabel": "Visit",
            "actionUrl": "https://example-hosting.com/kiln", "imageUrl": "https://cdn.frostdev.io/kiln/sponsors/example.png",
            "reserved": true, "channels": ["dev"], "startsAt": "2026-12-19T00:00:00Z",
        }))
        .unwrap();
        assert_eq!(s.kind, WidgetKind::Sponsored);
        assert_eq!(s.kicker, None, "the label is the launcher's own word, never the feed's");
        assert_eq!(s.title.as_deref(), Some("Hosting by Example"));
        assert_eq!(s.body.as_deref(), Some("Servers from $5."));
        assert_eq!(s.action_url.as_deref(), Some("https://example-hosting.com/kiln"), "any safe https host, as the feed gives it");
        assert_eq!(s.image_url.as_deref(), Some("https://cdn.frostdev.io/kiln/sponsors/example.png"));
        assert!(s.reserved);
        assert_eq!(s.channels, ["dev"]);
        // the JSON the UI gets: `imageUrl`, `reserved` (only when true)
        let json = serde_json::to_value(&s).unwrap();
        assert_eq!(json["type"], "sponsored");
        assert_eq!(json["reserved"], true);
        assert!(serde_json::to_value(sp(serde_json::json!({})).unwrap()).unwrap().get("reserved").is_none());
        // a picture from anywhere but Frostdev's two hosts is dropped (the slide's text stays)
        for bad in [
            "https://example-hosting.com/banner.png",
            "https://frostdev.io.evil.example/x.png",
            "https://evilfrostdev.io/x.png",
            "https://frostdev.io:8443/x.png",
            "https://user@frostdev.io/x.png",
            "http://frostdev.io/x.png",
            "https://cdn.frostdev.io/x y.png",
            "data:image/png;base64,AAAA",
        ] {
            let s = sp(serde_json::json!({ "imageUrl": bad })).unwrap();
            assert_eq!(s.image_url, None, "{bad}");
        }
        assert!(is_sponsored_image_url("https://FrostDev.io/kiln/sponsor.png"));
        assert!(is_sponsored_image_url("https://frostdev.io"));
        // a link that is not safe https is no button; a picture or reserved on another type is dropped
        let s = sp(serde_json::json!({ "actionLabel": "Visit", "actionUrl": "http://example-hosting.com" })).unwrap();
        assert_eq!((s.action_label, s.action_url), (None, None));
        let c = slide(serde_json::json!({ "id": "c", "type": "card", "title": "T", "reserved": true,
            "imageUrl": "https://frostdev.io/a.png" }))
        .unwrap();
        assert_eq!((c.image_url, c.reserved), (None, false));
        // like a card, it needs a title; `reserved` that is not a boolean is just not reserved
        assert!(slide(serde_json::json!({ "id": "sp", "type": "sponsored" })).is_none());
        assert!(!sp(serde_json::json!({ "reserved": "yes" })).unwrap().reserved);
    }

    #[test]
    fn widget_targets_versions_and_dates_are_validated_for_the_ui_filter() {
        let base = |extra: serde_json::Value| {
            let mut v = serde_json::json!({ "id": "c", "type": "card", "title": "T" });
            v.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            slide(v)
        };
        // channels / distributions: known names kept (lower case, once), unknown dropped; only unknown = skipped
        let s = base(serde_json::json!({ "channels": ["DEV", "dev", "nightly", "beta"], "distributions": ["nexus", "steam"] })).unwrap();
        assert_eq!(s.channels, ["dev", "beta"]);
        assert_eq!(s.distributions, ["nexus"]);
        assert!(base(serde_json::json!({ "channels": ["nightly"] })).is_none());
        assert!(base(serde_json::json!({ "distributions": ["steam"] })).is_none());
        assert!(base(serde_json::json!({ "channels": "dev" })).is_none(), "a non-list target is not 'everyone'");
        assert_eq!(base(serde_json::json!({ "channels": [], "distributions": null })).unwrap().channels, Vec::<String>::new());
        // versions: trimmed strings (the UI compares them like the notices do); one that can't be read skips the slide
        // rather than dropping the gate (which would show it to every version)
        let s = base(serde_json::json!({ "minVersion": " 0.2.0-dev.33.17 ", "maxVersion": null })).unwrap();
        assert_eq!((s.min_version.as_deref(), s.max_version), (Some("0.2.0-dev.33.17"), None));
        for bad in [
            serde_json::json!({ "maxVersion": "x".repeat(65) }),
            serde_json::json!({ "minVersion": "  " }),
            serde_json::json!({ "minVersion": 33 }),
            serde_json::json!({ "maxVersion": "é".repeat(33) }),
        ] {
            assert!(base(bad.clone()).is_none(), "{bad}");
        }
        // dates: RFC 3339 with a zone, the end after the start; anything else skips the slide (never shown forever)
        let s = base(serde_json::json!({ "startsAt": "2026-12-19T00:00:00Z", "expiresAt": "2026-12-22T00:00:00+01:00" })).unwrap();
        assert_eq!(s.expires_at.as_deref(), Some("2026-12-22T00:00:00+01:00"));
        for bad in [
            serde_json::json!({ "startsAt": "tomorrow" }),
            serde_json::json!({ "expiresAt": "2026-12-22" }),
            serde_json::json!({ "expiresAt": "2026-12-22T00:00:00" }),
            serde_json::json!({ "expiresAt": 1766361600 }),
            serde_json::json!({ "startsAt": "2026-12-22T00:00:00Z", "expiresAt": "2026-12-22T00:00:00Z" }),
            serde_json::json!({ "startsAt": "2026-12-22T00:00:00Z", "expiresAt": "2026-12-21T00:00:00Z" }),
        ] {
            assert!(base(bad.clone()).is_none(), "{bad}");
        }
    }
}
