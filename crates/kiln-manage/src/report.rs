//! Support reports: one zip with what a maintainer needs to diagnose "mods don't load", with nothing private in it
//! (docs/kiln/launcher/support-report.md). The launcher's "Save report..." (`report_save`) and `kilnctl report` write
//! it; "Copy summary" (`report_summary`) is [`Report::short`].
//!
//! - [`build`] reads everything (each section on its own: one that fails says why and the rest is still written) and
//!   returns the summary, the findings and the files, already redacted. Nothing is written to the game folder.
//! - [`redact`] is the one redaction function every text goes through: the home folder in Linux, Windows and Wine `Z:\`
//!   form (also with doubled backslashes inside JSON), the user name and the machine name alone, Steam ids, IP (v4 and v6)
//!   and MAC addresses, mail addresses, other players' names in Kiln's and ShroudLink's log lines ([`player_names`]), and
//!   the value after a secret's name in plain text (`password=...`).
//!   [`redact_json`] also blanks fields whose names say they hold a secret or an address.
//! - [`write_zip`] (feature `zip`) writes the zip.
//!
//! Layout of the zip: `summary.txt` (for a forum post), `report.json` (findings and failed sections), `game/<path>`
//! (tails of kiln.log, kiln.prev.log (the session before), proxy.log, eml.log, tick-stats.jsonl, shroudlink_client.log, the game's own enshrouded.log or
//! logs/enshrouded_server.log ([`GAME_LOGS`], included whole up to [`GAME_LOG_MAX`], else head + tail) and the graphics
//! lines at the start of the client's log ([`STARTUP_GRAPHICS_FILE`]), XHL-Core's XHL-Native-Plugin-Host.log,
//! other mods' logs in the game folder (BuildingTools.log, shroudlink.log, auto-loot-plus.log: OTHER_MOD_LOGS; Advanced Terrain
//! Edit's AdvancedTerrainEdit/*.log: FOLDER_MOD_LOGS), the newest crash
//! report; `kiln/state/*.json`, `kiln/state/overlay-start.guard`, `kiln/profile.json`,
//! `kiln/chain.ini`, `kiln/kiln.json`, `kiln/.install.json`), `greeneye-mods/<id>/<game|library>/*.log|*.status` (tails of each Greeneye
//! mod's own log and status files, with Greeneye Loader's logs under `game/`), `mod-data/<id>/*.log` (tails of each enabled
//! Kiln and native mod's own logs in its data folder: [`mod_data_logs`]), `launcher/launcher.log` (tail), `listings/*.txt` (names,
//! sizes and times of the game folder's top level, `kiln/` two levels deep, each engine's mods folder, and the top level of
//! ShroudForge's folder `shroudforge/` when there is one: [`shroudforge_folder`]).

use crate::engine_mods;
use crate::game::{GameInstall, GameKind, Platform};
use crate::install::InstallReceipt;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::pe::{ProxyClass, ProxyKind};
use crate::profile::{Dropins, ProfileFile};
use crate::steam::SteamRoot;
use serde::{Deserialize, Serialize};
use std::fmt::Write as _;
use std::path::{Path, PathBuf};
use std::time::SystemTime;

/// Tail of kiln.log in the zip.
pub const KILN_LOG_MAX: u64 = 1 << 20;
/// Tail of kiln.prev.log (the log of the session before: Kiln renames kiln.log at every start) in the zip.
pub const KILN_PREV_LOG_MAX: u64 = 512 * 1024;
/// How much of kiln.prev.log's start is read for its boot line when the tail does not reach it.
const KILN_PREV_LOG_HEAD: u64 = 64 * 1024;
const KILN_PREV_LOG: &str = "kiln/logs/kiln.prev.log";
/// Tail of proxy.log, eml.log, shroudlink_client.log, launcher.log.
pub const SMALL_LOG_MAX: u64 = 192 * 1024;
/// Tail of tick-stats.jsonl (one line a minute per world, about 2 KiB each since 0.2.0-dev.29: about 3 hours of a hosted
/// session with three worlds, 8 of a dedicated server).
pub const TICK_STATS_MAX: u64 = 1024 * 1024;
/// The newest crash report.
pub const CRASH_MAX: u64 = 64 * 1024;
/// Safety cap for the game's own log ([`GAME_LOGS`]) in the zip. Normal logs (~150-500 KiB) are included whole from
/// line 1 to EOF (preserving startup headers, 'Receive building zones', and the end of the run). Only a runaway log
/// larger than this is capped, keeping [`GAME_LOG_CAP_HEAD`] from the start and [`GAME_LOG_CAP_TAIL`] from the end.
pub const GAME_LOG_MAX: u64 = 2 << 20;
/// Head bytes preserved when a runaway game log exceeds [`GAME_LOG_MAX`].
pub const GAME_LOG_CAP_HEAD: u64 = 512 * 1024;
/// Tail bytes preserved when a runaway game log exceeds [`GAME_LOG_MAX`].
pub const GAME_LOG_CAP_TAIL: u64 = GAME_LOG_MAX - GAME_LOG_CAP_HEAD;
/// The game's own log: the client's `enshrouded.log` in the game folder, a dedicated server's `logs/enshrouded_server.log`.
pub const GAME_LOGS: [&str; 2] = ["enshrouded.log", "logs/enshrouded_server.log"];
/// (support-report-gfx, after 0.2.0-dev.32.25) Distilled startup graphics summary of the client's log: the Vulkan
/// devices, vendor ids, and DLSS/XeSS/FSR decisions from its first [`GAME_LOG_HEAD_MAX`] bytes, with extension and
/// memory lists removed, written to [`STARTUP_GRAPHICS_FILE`].
pub const GAME_LOG_HEAD_MAX: u64 = 256 * 1024;
/// At most this many of those lines, the first ones, with their lists of extensions, features and memory left out
/// ([`startup_graphics`]).
pub const STARTUP_GRAPHICS_LINES: usize = 80;
/// After that many lines, a line that names an upscaler (DLSS, XeSS, FSR, NGX) is still kept, this many of them more.
pub const STARTUP_GRAPHICS_UPSCALER_EXTRA: usize = 20;
/// The file's lines together, in bytes.
pub const STARTUP_GRAPHICS_MAX: usize = 16 * 1024;
/// A line longer than this is left out whole (a cut line could leave the start of a path the redaction does not know).
const STARTUP_GRAPHICS_LINE_MAX: usize = 1000;
/// Where those lines are in the zip: not a file of the game folder, but what the game's log starts with.
pub const STARTUP_GRAPHICS_FILE: &str = "game/enshrouded-startup-graphics.txt";
/// Bounded, redacted evidence (startup lines, errors and warnings, the lines around a stopped runtime) from ShroudForge's
/// client log at its fixed in-root path
/// (`<game>/shroudforge/logs/shroudforge-client.log`, client only, excludable under [`FileGroup::Mods`]).
pub const SF_CLIENT_LOG_FILE: &str = "game/shroudforge/logs/shroudforge-client.log";
/// Maximum tail bytes scanned from `shroudforge/logs/shroudforge-client.log` through one pinned handle.
pub const SF_CLIENT_LOG_SCAN_MAX: u64 = 192 * 1024;
/// Maximum filtered startup lines kept from `shroudforge/logs/shroudforge-client.log`.
pub const SF_STARTUP_MAX_LINES: usize = 160;
/// Maximum bytes of filtered startup lines kept from `shroudforge/logs/shroudforge-client.log`.
pub const SF_STARTUP_MAX_BYTES: usize = 32 * 1024;
/// A single ShroudForge client log line longer than this is left out whole (a cut line could split a path or secret).
const SF_STARTUP_LINE_MAX: usize = 1000;
/// Maximum error and warning lines (`[E …]`, `[W …]`) kept from `shroudforge/logs/shroudforge-client.log`, from any
/// time of the session (startup-relevant or not).
pub const SF_ISSUE_MAX_LINES: usize = 60;
/// Maximum bytes of those error and warning lines.
pub const SF_ISSUE_MAX_BYTES: usize = 12 * 1024;
/// When Kiln's state file says ShroudForge's runtime stopped (KR-4HAR), every line of
/// `shroudforge/logs/shroudforge-client.log` written from this many seconds before the stop ...
pub const SF_STOP_BEFORE_SECS: i64 = 20;
/// ... to this many seconds after it ...
pub const SF_STOP_AFTER_SECS: i64 = 5;
/// ... and at least this many lines written before that (a runtime that went quiet well before it stopped).
pub const SF_STOP_LAST_LINES: usize = 10;
/// Maximum lines kept around a stopped runtime.
pub const SF_STOP_MAX_LINES: usize = 60;
/// Maximum bytes of the lines kept around a stopped runtime.
pub const SF_STOP_MAX_BYTES: usize = 12 * 1024;
/// While the game is running with a current `proxy.log` and no fresh `kiln.log`/`boot.json` yet, stay informational
/// below this elapsed time so a healthy slow startup is never diagnosed as stalled or failed.
const EARLY_PROXY_WAIT: std::time::Duration = std::time::Duration::from_secs(60);
/// Files of the game folder that matter for upscalers and are listed by name, size and time ([`upscaler_files`]).
const UPSCALER_FILES_MAX: usize = 40;
/// One Greeneye log or status file (Greeneye Loader's loader.log, a Greeneye mod's own log in its folder).
pub const GREENEYE_LOG_MAX: u64 = 64 * 1024;
/// Greeneye mod folders whose own log and status files are read, and files read in each.
const GREENEYE_MOD_FOLDERS: usize = 12;
const GREENEYE_FILES_PER_MOD: usize = 4;
/// (0.2.0-dev.32.3) One mod's own `*.log` in its data folder (`kiln/data/<id>/`, [`mod_data_logs`]).
pub const MOD_DATA_LOG_MAX: u64 = 128 * 1024;
/// One rotated `*.log.old` beside it, read only while [`MOD_DATA_TOTAL`] has room after every mod's current logs.
pub const MOD_DATA_OLD_MAX: u64 = 64 * 1024;
/// All mods' data-folder logs together (inside [`TOTAL_MAX`]).
pub const MOD_DATA_TOTAL: u64 = 1 << 20;
/// Mod data folders read, and files read in each.
const MOD_DATA_FOLDERS: usize = 12;
const MOD_DATA_FILES_PER_MOD: usize = 2;
/// One JSON or INI file (hooks.json may be 8 MiB: its head is kept).
pub const FILE_MAX: u64 = 1 << 20;
/// Lines of one listing.
pub const LIST_MAX: usize = 2000;
/// All files together, before compression (the zip is a fraction of this): 7.5 MiB (owner 12-10; 6 MiB before). The
/// relay takes at most 8 MiB of entries in all, uncompressed, and a zip of at most 8 MiB (kilnbot relay/zipcheck.mjs);
/// with [`SUMMARY_MAX`] and [`REPORT_JSON_MAX`] this leaves 256 KiB for the zip's own bytes (headers and central
/// directory of at most [`FILES_MAX`] entries, deflate's stored blocks for bytes that do not compress).
pub const TOTAL_MAX: usize = 7 * (1 << 20) + (1 << 19);
/// One file, after redaction: the relay refuses a whole report when a file in its zip is larger, uncompressed ("2 MiB an
/// entry", kilnbot docs/relay-api.md). Redaction can lengthen a text (`<player>` for a short name, three bytes for a byte
/// that is not UTF-8), so a file read within its own cap can still reach it ([`Ctx::add_redacted`]).
pub const ENTRY_MAX: usize = 2 << 20;
/// summary.txt, outside [`TOTAL_MAX`] ([`cap_summary`]; the largest of 130 real reports: 17 KB).
pub const SUMMARY_MAX: usize = 192 * 1024;
/// Files the Embervale Toolkit turned off that its finding names.
const EMBERVALE_RENAMED_MAX: usize = 8;
/// report.json, outside [`TOTAL_MAX`] ([`report_json`]; the relay takes 512 KiB; the largest of 130 real reports: 3 KB).
pub const REPORT_JSON_MAX: usize = 64 * 1024;
/// Entries in the zip, summary.txt and report.json among them: the relay refuses more than 300. Kiln.Host writes a
/// `kiln/state/mod-files-<pid>.json` at each game start, deletes those of ended games at the next start (under Wine only
/// those over a day old), and each is a state file.
pub const FILES_MAX: usize = 250;

/// summary.txt within [`SUMMARY_MAX`]: its first whole lines, then a line that says the rest was left out.
fn cap_summary(mut s: String) -> String {
    const NOTE: &str = "... (summary.txt stops here: the rest is over its size limit)\n";
    if s.len() > SUMMARY_MAX {
        s.truncate(line_end_within(&s, SUMMARY_MAX - NOTE.len()));
        s.push_str(NOTE);
    }
    s
}

/// report.json (`doc` of the findings and the unread files) within [`REPORT_JSON_MAX`]: the unread files halved until
/// it fits, then the findings (summary.txt has them all). The relay reads its format, tool and findings list.
fn report_json(findings: &[Finding], errors: &[String], doc: impl Fn(&[Finding], &[String]) -> serde_json::Value) -> Vec<u8> {
    let (mut f, mut e) = (findings.len(), errors.len());
    loop {
        let json = serde_json::to_vec_pretty(&doc(&findings[..f], &errors[..e])).unwrap_or_default();
        if json.len() <= REPORT_JSON_MAX || f + e == 0 {
            return json;
        }
        if e > 0 {
            e /= 2;
        } else {
            f /= 2;
        }
    }
}
/// chain.ini as quoted in summary.txt.
const CHAIN_IN_SUMMARY: usize = 4096;
/// The short summary ("Copy summary"), in characters.
const SHORT_MAX: usize = 3500;

// ---------------------------------------------------------------- redaction

/// What [`redact`] replaces. Build it with [`Redactor::new`] (tests, explicit values) or [`Redactor::current`] (this
/// machine: home, user, host, the Steam accounts in loginusers.vdf). [`Redactor::off`] replaces nothing: only for what
/// stays on this PC (the launcher's MCP server answers the player's own assistant); a report built with it is never
/// written or sent ([`Report::unredacted`]).
#[derive(Debug, Clone, Default)]
pub struct Redactor {
    paths: Vec<PathNeedle>,
    words: Vec<Word>,
    players_overflow: bool,
    off: bool,
}

#[derive(Debug, Clone)]
struct PathNeedle {
    /// Linux form: a separator comes first (`/home/x`); the Windows and Wine forms start with their drive.
    lead_sep: bool,
    comps: Vec<Vec<char>>,
}

#[derive(Debug, Clone)]
struct Word {
    text: Vec<char>,
    token: &'static str,
    /// Only where no letter or digit is next to it (short or common names, display names: `Oryx593_world` too); else
    /// anywhere (`ivan-pc`, `IVAN~1`).
    whole: bool,
}

/// Words a user name may be that Kiln's own files are full of: such a name is replaced only inside the home folder.
const COMMON: &[&str] = &[
    "kiln", "mod", "mods", "game", "games", "steam", "user", "users", "admin", "root", "test", "data", "log", "logs",
    "home", "server", "client", "host", "config", "state", "local", "share", "proton", "wine", "plugin", "plugins",
    "native", "emf", "eml", "set", "flame", "ember", "enshrouded", "player", "default", "public", "guest", "owner",
    // default account names that name nobody: every Steam Deck's user is `deck`, Proton's prefix user is `steamuser`
    "deck", "steamuser", "desktop", "windows", "linux",
    // the tokens themselves: a report redacted twice must not change
    "redacted", "steamid", "name", "steam-name", "ip", "mac", "email",
];

fn lower(c: char) -> char {
    c.to_lowercase().next().unwrap_or(c)
}

fn is_word(c: char) -> bool {
    c.is_alphanumeric() || c == '_'
}

fn is_sep(c: char) -> bool {
    c == '/' || c == '\\'
}

impl Redactor {
    /// (0.2.0-dev.32.36) Replaces nothing: [`redact`] gives the text back as it is. Only for answers that stay on this PC
    /// (the launcher's MCP server, for the player's own assistant). A [`Report`] built with it says so
    /// ([`Report::unredacted`]): [`write_zip`] and [`zip_bytes`] refuse it and [`public_json`] gives nothing, so it can
    /// never become a support report that is saved, uploaded or posted.
    pub fn off() -> Self {
        Redactor { off: true, ..Redactor::default() }
    }

    /// [`Redactor::off`]'s.
    pub fn is_off(&self) -> bool {
        self.off
    }

    /// `home`: a home folder in Linux (`/home/x`) or Windows (`C:\Users\x`) form; `user`, `host`: names.
    pub fn new(home: Option<&str>, user: Option<&str>, host: Option<&str>) -> Self {
        let mut r = Redactor::default();
        if let Some(h) = home {
            r.add_home(h);
        }
        if let Some(h) = host {
            r.add_word(h, "<host>");
        }
        if let Some(u) = user {
            r.add_word(u, "<user>");
        }
        r
    }

    /// This machine: the home folder, the user name (and the home folder's last component when it differs), the
    /// machine name, and the account and persona names in Steam's loginusers.vdf (read, never written).
    pub fn current(roots: &[SteamRoot]) -> Self {
        let home = crate::util::home();
        let home_s = home.to_string_lossy().into_owned();
        let user = ["USER", "USERNAME", "LOGNAME"].iter().find_map(|k| std::env::var(k).ok().filter(|v| !v.trim().is_empty()));
        // a machine named after its distribution (`omarchy`, `steamdeck`) keeps that word in the OS line
        let (os_name, os_id) = std::fs::read_to_string("/etc/os-release").map(|t| os_release(&t)).unwrap_or_default();
        let host = host_name().filter(|h| {
            let h = h.to_ascii_lowercase();
            os_id.as_deref() != Some(h.as_str()) && !os_name.as_deref().is_some_and(|n| n.to_ascii_lowercase().split_whitespace().any(|w| w == h))
                && h != "steamdeck"
        });
        let mut r = Redactor::new(Some(&home_s), None, host.as_deref());
        if let Some(u) = &user {
            r.add_word(u, "<user>");
        }
        if let Some(last) = home.file_name().map(|n| n.to_string_lossy().into_owned()) {
            r.add_word(&last, "<user>");
        }
        r.add_steam_accounts(roots, &home);
        r
    }

    /// The Steam accounts of this machine (read only): AccountName (`<user>`) and PersonaName (`<steam-name>`) of every
    /// account in each root's `config/loginusers.vdf`; the PersonaName of each `userdata/<id>/config/localconfig.vdf` (the
    /// account that signed in there, also when loginusers.vdf does not remember it); and AutoLoginUser of Steam's
    /// `registry.vdf` under `home` (native `~/.steam`, Flatpak, Snap). The roots are `steam::roots`' (native, Debian,
    /// Flatpak, Snap, a Deck's `~/.local/share/Steam`; Windows: the registry's).
    pub fn add_steam_accounts(&mut self, roots: &[SteamRoot], home: &Path) {
        let read = |p: &Path| std::fs::read(p).ok().and_then(|b| crate::vdf::parse(&String::from_utf8_lossy(&b)).ok());
        for root in roots {
            for e in std::fs::read_dir(root.path.join("userdata")).into_iter().flatten().flatten() {
                if let Some(v) = read(&e.path().join("config/localconfig.vdf"))
                    && let Some(p) = v.path(&["UserLocalConfigStore", "friends", "PersonaName"]).and_then(|x| x.as_str())
                {
                    self.add_whole_word(p, "<steam-name>");
                }
            }
        }
        for rel in [".steam/registry.vdf", ".var/app/com.valvesoftware.Steam/.steam/registry.vdf", "snap/steam/common/.steam/registry.vdf"] {
            if let Some(v) = read(&home.join(rel))
                && let Some(a) = v.path(&["Registry", "HKCU", "Software", "Valve", "Steam", "AutoLoginUser"]).and_then(|x| x.as_str())
            {
                self.add_word(a, "<user>");
            }
        }
        for root in roots {
            let Ok(text) = std::fs::read(root.path.join("config/loginusers.vdf")) else { continue };
            let Ok(v) = crate::vdf::parse(&String::from_utf8_lossy(&text)) else { continue };
            for (_, u) in v.get("users").map(|u| u.entries()).unwrap_or_default() {
                if let Some(a) = u.get("AccountName").and_then(|x| x.as_str()) {
                    self.add_word(a, "<user>");
                }
                if let Some(p) = u.get("PersonaName").and_then(|x| x.as_str()) {
                    self.add_whole_word(p, "<steam-name>");
                }
            }
        }
    }

    /// Adds a home folder (Linux form also matched as Wine's `Z:\...`; Windows form with its drive).
    pub fn add_home(&mut self, home: &str) {
        let comps: Vec<Vec<char>> =
            home.split(is_sep).filter(|c| !c.is_empty()).map(|c| c.chars().map(lower).collect()).collect();
        if comps.is_empty() || comps.iter().map(Vec::len).sum::<usize>() < 3 {
            return;
        }
        let drive = comps[0].len() == 2 && comps[0][1] == ':';
        if drive {
            if comps.len() < 2 {
                return;
            }
            self.paths.push(PathNeedle { lead_sep: false, comps });
        } else {
            // Wine's Z:\ form first: at the Z it is the longer match
            let mut wine = vec![vec!['z', ':']];
            wine.extend(comps.iter().cloned());
            self.paths.push(PathNeedle { lead_sep: false, comps: wine });
            self.paths.push(PathNeedle { lead_sep: true, comps });
        }
    }

    /// Replaces `word` with `token` (case ignored), also inside other words; names of 3 characters or fewer only as
    /// whole words. A common word (`user`, `steam`, `kiln`...) is left alone outside the home folder: replacing it
    /// everywhere would make the report unreadable, and it names nobody.
    pub fn add_word(&mut self, word: &str, token: &'static str) {
        let w = word.trim();
        if w.chars().count() < 2 || COMMON.iter().any(|c| c.eq_ignore_ascii_case(w)) {
            return;
        }
        self.push_word(w, token, w.chars().count() <= 3);
    }

    /// Replaces `word` only as a whole word (display names that may be ordinary words), at least 3 characters.
    pub fn add_whole_word(&mut self, word: &str, token: &'static str) {
        let w = word.trim();
        if w.chars().count() >= 3 && !COMMON.iter().any(|c| c.eq_ignore_ascii_case(w)) {
            self.push_word(w, token, true);
        }
    }

    /// Adds the players a log names ([`player_names`]) as whole words (`<player>`): the lines that name a player without
    /// saying so (`peer Name: dropped frame`, a mod's own line) lose the name too.
    pub fn add_players_from(&mut self, log: &str) {
        if self.players_overflow {
            return;
        }
        let (names, overflow) = bounded_player_names(log);
        for n in names {
            if self.words.iter().any(|w| w.text.iter().copied().eq(n.chars().map(lower))) {
                continue;
            }
            if self.words.iter().filter(|w| w.token == "<player>").count() >= PLAYER_NAMES_MAX {
                self.players_overflow = true;
                break;
            }
            // A log explicitly identifies this as a name, even if it is short, punctuation or a common system word.
            self.push_word(&n, "<player>", true);
        }
        // Fail closed rather than publish names beyond the bounded dictionary in unrelated lines or files.
        self.players_overflow |= overflow;
    }

    fn push_word(&mut self, w: &str, token: &'static str, whole: bool) {
        let text: Vec<char> = w.chars().map(lower).collect();
        if !self.words.iter().any(|x| x.text == text) {
            self.words.push(Word { text, token, whole });
        }
    }
}

/// The machine name (Windows `COMPUTERNAME`; elsewhere the kernel's hostname, `/etc/hostname`, `HOSTNAME`).
pub fn host_name() -> Option<String> {
    let clean = |s: String| Some(s.trim().to_string()).filter(|s| !s.is_empty());
    if cfg!(windows) {
        return std::env::var("COMPUTERNAME").ok().and_then(clean);
    }
    std::fs::read_to_string("/proc/sys/kernel/hostname")
        .ok()
        .and_then(clean)
        .or_else(|| std::fs::read_to_string("/etc/hostname").ok().and_then(clean))
        .or_else(|| std::env::var("HOSTNAME").ok().and_then(clean))
}

/// Every text in a report goes through this: the home folder (any separator style, case ignored) becomes `<home>`, the
/// machine name `<host>`, the user name `<user>` (also inside other words), Steam ids `<steamid>`, IPv4 addresses other
/// than loopback `<ip>`.
pub fn redact(text: &str, r: &Redactor) -> String {
    if r.off {
        return text.to_string();
    }
    if r.players_overflow {
        return "Contents withheld: player-name safety limit exceeded.".into();
    }
    let text = without_voxel_peers(text);
    let mut chars: Vec<char> = text.chars().collect();
    if !r.paths.is_empty() {
        chars = redact_paths(&chars, &r.paths);
    }
    for w in &r.words {
        redact_word_in_place(&mut chars, w);
    }
    chars = redact_steam_ids(&chars);
    chars = redact_ips(&chars);
    chars = redact_ipv6_and_macs(&chars);
    chars = redact_emails(&chars);
    let text: String = chars.into_iter().collect();
    redact_secret_values(&redact_player_lines(&text))
}

// ---------------------------------------------------------------- player names

/// Where one log line names a player (byte ranges of the name), in the lines Kiln and ShroudLink write about the
/// players of a session: other people's names, which [`Redactor::current`] cannot know. Kiln's players service
/// (`players: joined slot 0 entity 1 'Name' (steam ...)`), Kiln.Network (`net: Name (0x80) joined with Kiln ...`,
/// `net: peer Name (0x80) left`, `kick`/`kicking`/`banned`/`refusing`, `peer Name said bye`, `peer Name: ...`,
/// `... sent to Name`), Kiln.Saves (`Kiln.Saves: Name has no character id`), ShroudLink's host (`shroudlink: client
/// <id> is Name`, `world: client <id> is player 1 (Name)`).
fn player_spans(line: &str) -> Vec<(usize, usize)> {
    let mut out = Vec::new();
    let mut push = |s: usize, e: usize| {
        let name = line[s..e].trim();
        if !name.is_empty() && !["<player>", "<steam-name>", "<user>", "<host>", "<redacted>"].contains(&name) {
            let lead = line[s..e].len() - line[s..e].trim_start().len();
            out.push((s + lead, s + lead + name.len()));
        }
    };
    // Kiln's players service
    if let Some(p) = line.find("players: ")
        && let Some(e) = line[p..].find(" entity ")
    {
        let at = p + e + " entity ".len();
        let digits = line[at..].bytes().take_while(u8::is_ascii_digit).count();
        if digits > 0 && line[at + digits..].starts_with(" '") {
            let s = at + digits + 2;
            if let Some(q) = line[s..].rfind("' (steam ") {
                push(s, s + q);
            }
        }
    }
    // Kiln.Network
    if let Some(p) = line.find("net: ") {
        let mut s = p + "net: ".len();
        let mut verb = "";
        for w in ["admission: ", "peer ", "kicking ", "kick ", "banned ", "refusing "] {
            if line[s..].starts_with(w) {
                s += w.len();
                verb = w;
                break;
            }
        }
        let rest = &line[s..];
        if let Some(e) = hex_paren(rest) {
            push(s, s + e);
        } else if verb == "refusing " && let Some(e) = rest.find(" (Kiln ") {
            push(s, s + e);
        } else if verb == "peer " {
            if let Some(e) = rest.find(" said bye").or_else(|| rest.find(": ")) {
                push(s, s + e);
            }
        } else if rest.starts_with("config state ") && let Some(e) = rest.rfind(" sent to ") {
            push(s + e + " sent to ".len(), line.len());
        }
    }
    // Kiln.Saves
    if let Some(p) = line.find("Kiln.Saves: ")
        && let Some(e) = line[p..].find(" has no character id")
    {
        push(p + "Kiln.Saves: ".len(), p + e);
    }
    // the game's own log (a server's logs/enshrouded_server.log, a co-op host's enshrouded.log; the shapes
    // native/services/players/log_tracker.h follows): `[server] Player 'Name' logged in with Permissions:`,
    // `[server] Remove Entity for Player 'Name'`, `[server] Remove Player 'Name'`
    for lead in ["[server] Player '", "[server] Remove Entity for Player '", "[server] Remove Player '"] {
        let Some(p) = line.find(lead) else { continue };
        let s = p + lead.len();
        let rest = &line[s..];
        if let Some(e) = if lead == "[server] Player '" { rest.rfind("' logged in") } else { rest.rfind('\'') } {
            push(s, s + e);
        }
    }
    // ShroudLink's host (native/plugins/shroudlink: mods.rs, world.rs)
    for lead in ["shroudlink: client ", "world: client "] {
        let Some(p) = line.find(lead) else { continue };
        let at = p + lead.len();
        let hex = line[at..].bytes().take_while(u8::is_ascii_hexdigit).count();
        if hex == 0 || !line[at + hex..].starts_with(" is ") {
            continue;
        }
        let s = at + hex + " is ".len();
        let rest = line[s..].trim_end();
        if rest.starts_with("player ") {
            // `is player 1 (Name)`, `is player 1 (the only unmatched one) (Name)`
            if rest.ends_with(')') && let Some(o) = rest.rfind(" (") {
                let name = &rest[o + 2..rest.len() - 1];
                if name != "the only unmatched one" {
                    push(s + o + 2, s + rest.len() - 1);
                }
            }
        } else if lead == "shroudlink: client " && !rest.starts_with("addon ") && !rest.starts_with("an addon") {
            push(s, s + rest.len());
        }
    }
    out
}

/// The length of the name before ` (0x<hex>)` at the start of `s` (Kiln.Network's `Name (0x80)`).
fn hex_paren(s: &str) -> Option<usize> {
    let mut from = 0;
    while let Some(i) = s[from..].find(" (0x") {
        let at = from + i;
        let hex = s[at + 4..].bytes().take_while(u8::is_ascii_hexdigit).count();
        if hex > 0 && s[at + 4 + hex..].starts_with(')') {
            return (at > 0).then_some(at);
        }
        from = at + 4;
    }
    None
}

fn is_kiln_log_line(line: &str) -> bool {
    let line = line.trim_end_matches(['\r', '\n']);
    let Some(rest) = line.strip_prefix('[') else { return false };
    let Some((head, rest)) = rest.split_once("] [") else { return false };
    let Some((source, tail)) = rest.split_once(']') else { return false };
    let b = head.as_bytes();
    b.len() == 14
        && matches!(b[0], b'I' | b'W' | b'E' | b'D' | b'T')
        && b[1] == b' '
        && b[4] == b':' && b[7] == b':' && b[10] == b'.'
        && [2, 3, 5, 6, 8, 9, 11, 12, 13].into_iter().all(|i| b[i].is_ascii_digit())
        && !source.is_empty()
        && (tail.is_empty() || tail.starts_with(' '))
}

/// Remove Kiln.Network's free-form peer list before a user, host or player name
/// can replace part of its marker. The logger preserves newlines in names.
fn without_voxel_peers(text: &str) -> std::borrow::Cow<'_, str> {
    const MARKER: &str = "net: voxel store: world crossed vanilla limit mid-session (";
    if !text.contains(MARKER) {
        return text.into();
    }
    let mut out = String::with_capacity(text.len());
    let mut peers = false;
    for line in text.split_inclusive('\n') {
        if peers && !is_kiln_log_line(line) {
            continue;
        }
        peers = false;
        if line.contains(MARKER) && let Some((counts, _)) = line.split_once("; already-connected peer(s)") {
            out.push_str(counts);
            out.push_str("; already-connected peer(s): <player>");
            if line.ends_with('\n') { out.push('\n'); }
            peers = is_kiln_log_line(line);
        } else {
            out.push_str(line);
        }
    }
    out.into()
}

/// Every name [`player_spans`] finds becomes `<player>` in its line.
fn redact_player_lines(text: &str) -> String {
    if !text.contains("players: ") && !text.contains("net: ") && !text.contains("Kiln.Saves: ") && !text.contains(" client ")
        && !text.contains("Player '")
    {
        return text.to_string();
    }
    let mut out = String::with_capacity(text.len());
    for line in text.split_inclusive('\n') {
        let spans = player_spans(line);
        if spans.is_empty() {
            out.push_str(line);
            continue;
        }
        let mut at = 0;
        let mut spans = spans;
        spans.sort();
        for (s, e) in spans {
            if s < at {
                continue;
            }
            out.push_str(&line[at..s]);
            out.push_str("<player>");
            at = e;
        }
        out.push_str(&line[at..]);
    }
    out
}

/// A report-wide bound on the dictionary and on the number of redaction passes per file.
const PLAYER_NAMES_MAX: usize = 256;

/// The names of the players a log shows ([`player_spans`]), each once, at most [`PLAYER_NAMES_MAX`].
pub fn player_names(text: &str) -> Vec<String> {
    bounded_player_names(text).0
}

fn bounded_player_names(text: &str) -> (Vec<String>, bool) {
    let text = without_voxel_peers(text);
    let mut names = Vec::new();
    let mut seen = std::collections::HashSet::new();
    for line in text.lines() {
        for (s, e) in player_spans(line) {
            let n = &line[s..e];
            if n.chars().take(65).count() > 64 {
                return (names, true);
            }
            if !seen.contains(n) {
                if names.len() == PLAYER_NAMES_MAX {
                    return (names, true);
                }
                seen.insert(n.to_string());
                names.push(n.to_string());
            }
        }
    }
    (names, false)
}

// ---------------------------------------------------------------- addresses, mail, secrets in plain text

/// IPv6 addresses (`<ip>`, not `::1` and `::`) and MAC addresses (`<mac>`).
fn redact_ipv6_and_macs(text: &[char]) -> Vec<char> {
    let hexc = |c: char| c.is_ascii_hexdigit() || c == ':';
    let mut out = Vec::with_capacity(text.len());
    let mut i = 0;
    while i < text.len() {
        let c = text[i];
        let start_ok = hexc(c) && (i == 0 || !(text[i - 1].is_alphanumeric() || matches!(text[i - 1], ':' | '.' | '_')));
        if start_ok {
            let mut j = i;
            while j < text.len() && hexc(text[j]) {
                j += 1;
            }
            let word_goes_on = j < text.len() && (text[j].is_alphanumeric() || text[j] == '_');
            // a sentence's colon after the address is no part of it
            let mut end = j;
            if end >= i + 2 && text[end - 1] == ':' && text[end - 2] != ':' {
                end -= 1;
            }
            let tok: String = text[i..end].iter().collect();
            let kind = if word_goes_on { None } else { address_kind(&tok) };
            if let Some(token) = kind {
                out.extend(token.chars());
                out.extend(&text[end..j]);
                i = j;
                continue;
            }
            out.extend(&text[i..j]);
            i = j;
            continue;
        }
        out.push(c);
        i += 1;
    }
    out
}

/// `<ip>` for an IPv6 address other than `::1`/`::`, `<mac>` for a MAC address, else None.
fn address_kind(tok: &str) -> Option<&'static str> {
    if tok.matches(':').count() < 2 || tok.contains(":::") || tok == "::1" || tok == "::" {
        return None;
    }
    let groups: Vec<&str> = tok.split(':').collect();
    let hex = |g: &str| !g.is_empty() && g.len() <= 4 && g.bytes().all(|b| b.is_ascii_hexdigit());
    match tok.matches("::").count() {
        0 if groups.len() == 6 && groups.iter().all(|g| g.len() == 2 && hex(g)) => Some("<mac>"),
        0 if groups.len() == 8 && groups.iter().all(|g| hex(g)) => Some("<ip>"),
        1 => {
            let full: Vec<&&str> = groups.iter().filter(|g| !g.is_empty()).collect();
            // `fe80::1`, `2001:db8::7`; not C++'s `abc::def` (an address has a digit)
            (full.len() >= 2 && full.len() <= 7 && full.iter().all(|g| hex(g)) && tok.bytes().any(|b| b.is_ascii_digit())).then_some("<ip>")
        }
        _ => None,
    }
}

/// Mail addresses (`name@example.org`) become `<email>`.
fn redact_emails(text: &[char]) -> Vec<char> {
    if !text.contains(&'@') {
        return text.to_vec();
    }
    let local = |c: char| c.is_ascii_alphanumeric() || matches!(c, '.' | '_' | '%' | '+' | '-');
    let domain = |c: char| c.is_ascii_alphanumeric() || matches!(c, '.' | '-');
    let mut out: Vec<char> = Vec::with_capacity(text.len());
    let mut i = 0;
    while i < text.len() {
        if text[i] == '@' {
            let mut l = 0;
            while l < out.len() && local(out[out.len() - 1 - l]) {
                l += 1;
            }
            let mut r = i + 1;
            while r < text.len() && domain(text[r]) {
                r += 1;
            }
            while r > i + 1 && text[r - 1] == '.' {
                r -= 1;
            }
            let dom: String = text[i + 1..r].iter().collect();
            let tld = dom.rsplit('.').next().unwrap_or("");
            if l > 0 && dom.contains('.') && !dom.starts_with('.') && tld.len() >= 2 && tld.chars().all(|c| c.is_ascii_alphabetic()) {
                out.truncate(out.len() - l);
                out.extend("<email>".chars());
                i = r;
                continue;
            }
        }
        out.push(text[i]);
        i += 1;
    }
    out
}

/// A word that names a secret in plain text (`password=...`, `ApiKey = ...`, `token: ...`, `--password ...`).
fn is_secret_word(k: &str) -> bool {
    let k = k.trim_start_matches('-').to_ascii_lowercase();
    ["token", "password", "passwd", "passphrase", "secret", "apikey", "api_key", "api-key", "cookie", "credential"].iter().any(|p| k.contains(p))
}

/// Logs and INI files: the value after a secret's name (`password=hunter2`, `ApiKey = abc`, `token: abc`,
/// `?token=abc&`, `--password abc`) becomes `<redacted>`, as [`redact_json`] does for JSON fields.
fn redact_secret_values(text: &str) -> String {
    let b = text.as_bytes();
    let ident = |c: u8| c.is_ascii_alphanumeric() || matches!(c, b'_' | b'.' | b'-');
    let mut out = String::with_capacity(text.len());
    let mut at = 0; // copied up to here
    let mut i = 0;
    while i < b.len() {
        if !ident(b[i]) || (i > 0 && ident(b[i - 1])) {
            i += 1;
            continue;
        }
        let mut j = i;
        while j < b.len() && ident(b[j]) {
            j += 1;
        }
        if !is_secret_word(&text[i..j]) {
            i = j;
            continue;
        }
        let mut k = j;
        if k < b.len() && matches!(b[k], b'"' | b'\'') {
            k += 1;
        }
        while k < b.len() && matches!(b[k], b' ' | b'\t') {
            k += 1;
        }
        let sep = k < b.len() && (b[k] == b'=' || (b[k] == b':' && b.get(k + 1) != Some(&b':')));
        let flag = !sep && text[i..j].starts_with('-') && k == j + 1 && b[j] == b' ' && k < b.len() && b[k] != b'-';
        if !sep && !flag {
            i = j;
            continue;
        }
        if sep {
            k += 1;
            while k < b.len() && matches!(b[k], b' ' | b'\t') {
                k += 1;
            }
        }
        let (v, e) = match b.get(k) {
            Some(&q @ (b'"' | b'\'')) => {
                let e = text[k + 1..].find(q as char).map(|e| k + 1 + e).unwrap_or(k + 1);
                (k + 1, e)
            }
            Some(b'[' | b'{') | None => (k, k),
            Some(_) => {
                let mut e = k;
                while e < b.len() && !b[e].is_ascii_whitespace() && !matches!(b[e], b',' | b';' | b'&' | b')' | b']' | b'}' | b'"' | b'\'') {
                    e += 1;
                }
                (k, e)
            }
        };
        if e > v && &text[v..e] != "<redacted>" && text.is_char_boundary(v) && text.is_char_boundary(e) {
            out.push_str(&text[at..v]);
            out.push_str("<redacted>");
            at = e;
        }
        i = e.max(j);
    }
    out.push_str(&text[at..]);
    out
}

fn redact_paths(text: &[char], needles: &[PathNeedle]) -> Vec<char> {
    let low: Vec<char> = text.iter().map(|&c| lower(c)).collect();
    let mut out = Vec::with_capacity(text.len());
    let mut i = 0;
    while i < text.len() {
        let hit = needles.iter().find_map(|n| match_path(&low, i, n));
        match hit {
            Some(end) => {
                out.extend("<home>".chars());
                i = end;
            }
            None => {
                out.push(text[i]);
                i += 1;
            }
        }
    }
    out
}

/// The end of `n` matched at `i` (separators: any run of `/` and `\`), None when it does not match there.
fn match_path(low: &[char], i: usize, n: &PathNeedle) -> Option<usize> {
    let mut p = i;
    let seps = |p: &mut usize| {
        let s = *p;
        while *p < low.len() && is_sep(low[*p]) {
            *p += 1;
        }
        *p > s
    };
    if n.lead_sep {
        if !seps(&mut p) {
            return None;
        }
    } else if i > 0 && is_word(low[i - 1]) {
        return None;
    }
    for (k, c) in n.comps.iter().enumerate() {
        if low.len() < p + c.len() || low[p..p + c.len()] != c[..] {
            return None;
        }
        p += c.len();
        if k + 1 < n.comps.len() && !seps(&mut p) {
            return None;
        }
    }
    (p == low.len() || !is_word(low[p])).then_some(p)
}

fn word_matches_at(text: &[char], i: usize, w: &Word, token_word: bool) -> bool {
    let n = w.text.len();
    i + n <= text.len()
        && text[i..i + n].iter().zip(&w.text).all(|(&a, &b)| lower(a) == b)
        && (!w.whole || ((i == 0 || !text[i - 1].is_alphanumeric()) && (i + n == text.len() || !text[i + n].is_alphanumeric())))
        && !(token_word && i > 0 && text[i - 1] == '<' && text.get(i + n) == Some(&'>'))
}

fn redact_word_in_place(text: &mut Vec<char>, w: &Word) {
    let n = w.text.len();
    if n == 0 || text.len() < n {
        return;
    }
    let token_word = ["home", "user", "host", "steam-name", "steamid", "player", "ip", "mac", "email", "redacted"]
        .iter().any(|t| w.text.iter().copied().eq(t.chars()));
    let Some(first) = (0..=text.len() - n).find(|&i| word_matches_at(text, i, w, token_word)) else {
        return;
    };
    let mut out = Vec::with_capacity(text.len());
    out.extend_from_slice(&text[..first]);
    let mut i = first;
    while i < text.len() {
        // Explicit player names may be common words, but must not rewrite an existing redaction token.
        if word_matches_at(text, i, w, token_word) {
            out.extend(w.token.chars());
            i += n;
        } else {
            out.push(text[i]);
            i += 1;
        }
    }
    *text = out;
}

fn ends_with_ci(out: &[char], s: &str) -> bool {
    let s: Vec<char> = s.chars().collect();
    out.len() >= s.len() && out[out.len() - s.len()..].iter().zip(&s).all(|(&a, &b)| lower(a) == b)
}

/// A Steam game server's SteamID64 (public universe, account type GameServer or AnonGameServer): a dedicated server's log
/// names its own at every start (`Server SteamId: 9029...`), a client's the one it joined (`Added peer 0(1) (9029...)`),
/// and Steam's Web API (IGameServersService/GetServerIPsBySteamID) answers that server's address for it.
fn game_server_id64(run: &str) -> bool {
    const FIRST: u64 = 0x0130_0000_0000_0000; // universe 1, type 3 (GameServer)
    const LAST: u64 = 0x014F_FFFF_FFFF_FFFF; // universe 1, type 4 (AnonGameServer)
    run.parse::<u64>().is_ok_and(|v| (FIRST..=LAST).contains(&v))
}

/// SteamID64s (`7656119` + 10 digits, and a game server's: [`game_server_id64`]), the account number in `userdata/<n>`
/// and in `[U:1:<n>]`.
fn redact_steam_ids(text: &[char]) -> Vec<char> {
    let mut out: Vec<char> = Vec::with_capacity(text.len());
    let mut i = 0;
    while i < text.len() {
        if !text[i].is_ascii_digit() || (i > 0 && text[i - 1].is_ascii_digit()) {
            out.push(text[i]);
            i += 1;
            continue;
        }
        let mut j = i;
        while j < text.len() && text[j].is_ascii_digit() {
            j += 1;
        }
        let run: String = text[i..j].iter().collect();
        let after_userdata = {
            let mut k = out.len();
            while k > 0 && is_sep(out[k - 1]) {
                k -= 1;
            }
            k < out.len() && ends_with_ci(&out[..k], "userdata")
        };
        let id64 = run.len() == 17 && (run.starts_with("7656119") || game_server_id64(&run));
        if id64 || after_userdata || ends_with_ci(&out, "[u:1:") {
            out.extend("<steamid>".chars());
        } else {
            out.extend(text[i..j].iter());
        }
        i = j;
    }
    out
}

/// Dotted IPv4 addresses (each part 0-255) except 127.x.x.x and 0.x.x.x.
fn redact_ips(text: &[char]) -> Vec<char> {
    let mut out = Vec::with_capacity(text.len());
    let mut i = 0;
    while i < text.len() {
        let start_ok = text[i].is_ascii_digit() && (i == 0 || !(text[i - 1].is_alphanumeric() || text[i - 1] == '.'));
        if start_ok && let Some((end, parts)) = ipv4_at(text, i) {
            // 0.x.x.x is no host's address (and is a version number: `Kiln.Host 0.2.0.0`)
            if parts[0] == 127 || parts[0] == 0 {
                out.extend(&text[i..end]);
            } else {
                out.extend("<ip>".chars());
            }
            i = end;
            continue;
        }
        out.push(text[i]);
        i += 1;
    }
    out
}

fn ipv4_at(t: &[char], i: usize) -> Option<(usize, [u32; 4])> {
    let mut p = i;
    let mut parts = [0u32; 4];
    for (k, part) in parts.iter_mut().enumerate() {
        let s = p;
        while p < t.len() && t[p].is_ascii_digit() && p - s < 4 {
            p += 1;
        }
        let n = p - s;
        if n == 0 || n > 3 {
            return None;
        }
        *part = t[s..p].iter().collect::<String>().parse().ok()?;
        if *part > 255 {
            return None;
        }
        if k < 3 {
            if p >= t.len() || t[p] != '.' {
                return None;
            }
            p += 1;
        }
    }
    let next_digit = p < t.len() && t[p].is_ascii_digit();
    let next_part = p + 1 < t.len() && t[p] == '.' && t[p + 1].is_ascii_digit();
    (!next_digit && !next_part).then_some((p, parts))
}

/// Field names whose string or number values never go into a report.
pub fn is_secret_key(key: &str) -> bool {
    let k = key.to_ascii_lowercase();
    const PART: &[&str] = &["token", "password", "passwd", "passphrase", "secret", "apikey", "api_key", "cookie", "credential", "private"];
    const EXACT: &[&str] = &["auth", "key", "ip", "host", "hostname", "endpoint", "sid", "steamid", "steam_id", "steamid64", "nonce"];
    // names of people: an account, a player, a character, a mail address
    let bare: String = k.chars().filter(|c| !matches!(c, '_' | '-')).collect();
    const PERSON: &[&str] = &["username", "accountname", "personaname", "playername", "charactername", "email"];
    PART.iter().any(|p| k.contains(p))
        || bare.contains("apikey")
        || PERSON.iter().any(|p| bare.ends_with(p))
        || EXACT.contains(&k.as_str())
        || k.ends_with("address")
        || k.ends_with("url")
        || k.ends_with("steamid")
        || k.ends_with("oauth")
}

/// Blanks the string and number values of secret-looking fields ([`is_secret_key`]) anywhere in `v` with `<redacted>`;
/// objects and arrays under such a name are walked, not dropped (a `host` section of settings stays readable).
pub fn redact_json(v: &mut serde_json::Value) {
    match v {
        serde_json::Value::Object(m) => {
            for (k, x) in m.iter_mut() {
                if is_secret_key(k) && (x.is_string() || x.is_number()) {
                    *x = serde_json::Value::String("<redacted>".into());
                } else {
                    redact_json(x);
                }
            }
        }
        serde_json::Value::Array(a) => a.iter_mut().for_each(redact_json),
        _ => {}
    }
}

/// (0.2.0-dev.32.36) JSON inside log lines (launcher.log's MCP lines carry a change tool's arguments as the agent sent
/// them, only credentials blanked): the string and number value of every `"<secret key>": value` ([`is_secret_key`]:
/// addresses, hosts, URLs, account names, tokens ...) becomes `"<redacted>"`, as [`redact_json`] does for a JSON file;
/// the rest of the line stays.
fn redact_json_fields(text: &str) -> String {
    let b = text.as_bytes();
    // the closing quote of the string opened at `open` (escapes skipped), on the same line
    let close = |open: usize| {
        let mut j = open + 1;
        while j < b.len() {
            match b[j] {
                b'\\' => j += 2,
                b'"' => return Some(j),
                b'\n' => return None,
                _ => j += 1,
            }
        }
        None
    };
    let mut out = String::with_capacity(text.len());
    let mut at = 0; // copied up to here
    let mut i = 0;
    while i < b.len() {
        if b[i] != b'"' {
            i += 1;
            continue;
        }
        let Some(end) = close(i) else {
            i += 1;
            continue;
        };
        let mut k = end + 1;
        while k < b.len() && matches!(b[k], b' ' | b'\t') {
            k += 1;
        }
        if k < b.len() && b[k] == b':' && is_secret_key(&text[i + 1..end]) {
            k += 1;
            while k < b.len() && matches!(b[k], b' ' | b'\t') {
                k += 1;
            }
            let value = match b.get(k) {
                Some(b'"') => close(k).map(|e| e + 1),
                Some(c) if c.is_ascii_digit() || *c == b'-' => {
                    let mut e = k + 1;
                    while e < b.len() && (b[e].is_ascii_digit() || matches!(b[e], b'.' | b'e' | b'E' | b'+' | b'-')) {
                        e += 1;
                    }
                    Some(e)
                }
                _ => None,
            };
            if let Some(e) = value {
                out.push_str(&text[at..k]);
                out.push_str("\"<redacted>\"");
                at = e;
                i = e;
                continue;
            }
        }
        i = end + 1;
    }
    out.push_str(&text[at..]);
    out
}

/// For JSON that does not parse (or was cut): every `"<secret key>": value` keeps only its name.
fn redact_json_lines(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    for line in text.split_inclusive('\n') {
        let mut done = false;
        let mut rest = line;
        let mut at = 0;
        while let Some(q) = rest.find('"') {
            let after = &rest[q + 1..];
            let Some(e) = after.find('"') else { break };
            let key = &after[..e];
            let tail = after[e + 1..].trim_start();
            if tail.starts_with(':') && is_secret_key(key) {
                let cut = at + q + 1 + e + 1;
                let colon = line[cut..].find(':').map(|c| cut + c + 1).unwrap_or(cut);
                out.push_str(&line[..colon]);
                out.push_str(" \"<redacted>\"");
                if line.trim_end().ends_with(',') {
                    out.push(',');
                }
                if line.ends_with('\n') {
                    out.push('\n');
                }
                done = true;
                break;
            }
            at += q + 1 + e + 1;
            rest = &after[e + 1..];
        }
        if !done {
            out.push_str(line);
        }
    }
    out
}

// ---------------------------------------------------------------- input and output

/// What the caller knows about where the report runs.
#[derive(Debug, Clone, Default)]
pub struct ReportInput {
    /// The game or server (None: only the system and the launcher log).
    pub install: Option<GameInstall>,
    /// A folder without an install description (inspected; kilnctl's servers, a broken folder).
    pub game_dir: Option<PathBuf>,
    pub dirs: Option<DataDirs>,
    /// Who writes it: `kiln-launcher 0.2.0-dev.22`, `kilnctl 0.2.0-dev.22`.
    pub tool: String,
    /// The launcher's own log (default `<data>/logs/launcher.log`).
    pub launcher_log: Option<PathBuf>,
    /// A Steam Deck / SteamOS / gamescope, when the caller detected it (the launcher's deck detection).
    pub deck: Option<bool>,
    /// Steam roots (default `steam::roots()`).
    pub roots: Option<Vec<SteamRoot>>,
    /// True when the caller could not resolve all configured Steam roots (e.g. unreadable settings).
    pub roots_incomplete: bool,
    /// Extra facts for summary.txt (kilnctl: the instance's Wine runner).
    pub facts: Vec<(String, String)>,
    /// (dev.29.18) Findings only the caller can know (the Linux launcher: WebKit's sandbox, `webkit-sandbox`), listed
    /// with the report's own (redacted like them).
    pub findings: Vec<Finding>,
    /// (dev.29) The launcher's update channel: summary.txt, the short summary and report.json say it (a tester's report
    /// says which test build). None: not a launcher (kilnctl) or not known.
    pub channel: Option<ReportChannel>,
    /// Default [`Redactor::current`].
    pub redactor: Option<Redactor>,
    /// (dev.29.22) Files the player leaves out of the zip (the launcher's "What's in this report", `kilnctl report
    /// --exclude`): zip paths, or [`EXCLUDE_OTHER_MODS`] for all of them. Only [`excludable`] files (other mods' and
    /// tools' own files) can be left out; any other name here is ignored, since support needs Kiln's own logs, the
    /// settings and the listings to diagnose anything. A file left out is still read and redacted ([`Report::left_out`],
    /// for [`contents`]) but is not in the zip; summary.txt names it.
    pub exclude: Vec<String>,
    /// Windows `PreferSystem32Images` status of the launcher, `steam.exe`, and running game (`None`: probed on Windows).
    pub prefer_system32: Option<PreferSystem32Report>,
    /// Webview runtime version reported by the launcher (Windows: WebView2 runtime version; Linux: WebKitGTK version;
    /// `None` for CLI/headless callers). Sanitized to safe non-PII version characters before inclusion.
    pub webview_version: Option<String>,
    /// Active keyboard layout identifier (Windows: standard 8-hex KLID like `00000409` plus HKL; Linux: safe non-PII
    /// XKB layout code like `us` or `de (nodeadkeys)`). `None` probes the current OS automatically (or omits when
    /// unavailable); `Some("")` suppresses probing.
    pub keyboard_layout: Option<String>,
    /// (0.2.0-dev.33.17) Windows' Compatibility-tab settings (`AppCompatFlags\Layers`, HKCU and HKLM): `None` reads them
    /// on Windows (nothing elsewhere); the report lists those of the game folder's programs and the launcher.
    pub compat_layers: Option<std::result::Result<Vec<crate::compat_layers::Layer>, String>>,
}

/// Windows `PreferSystem32Images` status of the launcher, `steam.exe`, and the running game process
/// (`ReportInput::prefer_system32`; `None` fields mean absent/unknown).
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct PreferSystem32Report {
    pub launcher: Option<bool>,
    pub steam: Option<bool>,
    pub game: Option<bool>,
}

fn probe_prefer_system32(running_pid: Option<u32>) -> PreferSystem32Report {
    PreferSystem32Report {
        launcher: crate::server::run::launcher_prefers_system32(),
        steam: crate::launch::steam_prefers_system32(running_pid),
        game: running_pid.and_then(crate::launch::pid_prefers_system32),
    }
}

/// The launcher's channel for a report: the channel its build belongs to, its beta number (a test build), and the
/// channel it follows (the setting).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReportChannel {
    /// "stable", "dev" or "beta".
    pub build: String,
    pub beta: Option<u32>,
    pub follows: String,
}

impl ReportChannel {
    /// "Beta, test build 3 (follows Beta)", "Release (follows Release)".
    pub fn words(&self) -> String {
        let name = |c: &str| match c {
            "beta" => "Beta",
            "stable" => "Stable",
            _ => "Release",
        };
        let build = match self.beta {
            Some(n) => format!("{}, test build {n}", name(&self.build)),
            None => name(&self.build).to_string(),
        };
        format!("{build} (follows {})", name(&self.follows))
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Level {
    Problem,
    Warning,
    Info,
}

/// One check that explains a common failure, in a plain sentence.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Finding {
    /// Stable name: `not-installed`, `proxy-not-kiln`, `files-missing`, `files-changed`, `not-loaded`,
    /// `proton-override`, `proton-chained-override`, `unknown-build`, `safe-idle`, `own-loader`, `loader-in-folder`, `unlisted-mods`,
    /// `runtime-in-library`, `voxel-store-capped`, `voxel-store-over-vanilla`, `fog-store-full` (0.2.0-dev.33.17),
    /// `missing-content` (0.2.0-dev.33.23: a world was loaded without things from mods it was saved with),
    /// `creature-room-low` (0.2.0-dev.33.28: hardly any room left for mods' creature templates or action sequences),
    /// `effect-textures-full` (0.2.0-dev.33.28: the game had no room for an effect's texture, so effects are invisible),
    /// `effect-data-full` (0.2.0-dev.33.28: the game had no room for an effect's data, so effects are invisible),
    /// `model-room-full` (0.2.0-dev.33.35: the game had no room for a model, so it is missing),
    /// `program-room-full` (0.2.0-dev.33.40: the game's list of effect programs was full, so spells and buffs of mods do nothing),
    /// `mod-failed`, `boot-content`, `hosted-mods`, `hosted-off`, `crash`, `profile-invalid`, `newer-mods`, `mod-built-for-older-game`, `no-game`,
    /// `sf-profile-missing`, `sf-startup-failed`, `sf-startup-skipped`,
    /// `sf-mod-bundled-newer`, `ioring-kiln-content`, `server-usergroups-capital-keys`, `auto-loot-double`,
    /// `clr-failed`, `optiscaler`, `optiscaler-twice`, `optiscaler-dbghelp-wine`, `foreign-dbghelp`, `optiscaler-menu-key`, `install-blocked`,
    /// `ual-startup-failed`, `compat-run-as-admin` (0.2.0-dev.33.17), `embervale-toolkit`,
    /// `doctor-repairs` (0.2.0-dev.33: the repairs Kiln Doctor ran); from the launcher ([`ReportInput::findings`]): `webkit-sandbox`, `launcher-files-missing`,
    /// `doctor-offers` and `game-data-not-steam` (Kiln Doctor's check, [`crate::doctor::report_finding`]),
    /// `server-kiln-silent` (since 0.2.0-dev.32.17: a local server runs without the Kiln in its folder, server::run::kiln_silent_finding).
    pub id: String,
    pub level: Level,
    pub text: String,
}

/// What a public post about the report may say of the setup (the launcher's "Send to Kiln support",
/// docs/kiln/launcher/discord.md): versions, the system and how the game runs, how many mods are on. Never which mods.
/// In report.json as `versions` ([`PublicFacts::versions`]).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PublicFacts {
    /// Kiln's version in the game (None: not installed).
    pub kiln: Option<String>,
    /// Who wrote the report (`kiln-launcher 0.2.0-dev.29.18`).
    pub tool: String,
    /// The operating system's name (`Arch Linux`, `SteamOS 3.7`, `Windows 11`).
    pub os: String,
    pub deck: bool,
    /// How the game runs: the Proton or Wine build, or `Windows`.
    pub runner: Option<String>,
    /// The game's Steam build.
    pub game_build: Option<String>,
    /// Mods on in the active profile, every kind (None: no profile).
    pub mods_on: Option<usize>,
}

impl PublicFacts {
    /// The launcher's version from `tool` (`kiln-launcher 0.2.0-dev.29.18 beta 3` -> `0.2.0-dev.29.18`).
    pub fn launcher(&self) -> Option<&str> {
        self.tool.strip_prefix("kiln-launcher ")?.split_whitespace().next().filter(|v| v.starts_with(|c: char| c.is_ascii_digit()))
    }

    /// report.json's `versions` (the relay's contract, docs/relay-api.md in the kilnbot repo: `{kiln, launcher, os,
    /// runner, gameBuild, modsOn, deck}`, strings of at most 60 characters, `modsOn` a number, `deck` a boolean). A
    /// fact that is not known is left out.
    pub fn versions(&self) -> serde_json::Value {
        let cut = |s: &str, n: usize| -> Option<String> {
            let s: String = s.chars().filter(|c| !c.is_control()).collect::<String>().trim().chars().take(n).collect();
            (!s.is_empty()).then_some(s)
        };
        let mut v = serde_json::Map::new();
        let mut put = |k: &str, x: Option<String>| {
            if let Some(x) = x {
                v.insert(k.to_string(), serde_json::Value::String(x));
            }
        };
        put("kiln", self.kiln.as_deref().and_then(|x| cut(x, 40)));
        put("launcher", self.launcher().and_then(|x| cut(x, 40)));
        put("os", cut(&self.os, 60));
        put("runner", self.runner.as_deref().and_then(|x| cut(x, 60)));
        put("gameBuild", self.game_build.as_deref().and_then(|x| cut(x, 20)));
        if let Some(n) = self.mods_on {
            v.insert("modsOn".into(), serde_json::json!(n));
        }
        v.insert("deck".into(), serde_json::json!(self.deck));
        serde_json::Value::Object(v)
    }
}

/// report.json alone with only what a public post shows (the launcher's version, the findings, the versions): what
/// "Send to Kiln support" sends in place of the zip when the player chooses that nobody gets the zip (the relay builds
/// the post from it; the privacy page: "only the facts shown in the post go to frostdev.io"). Not when the report was
/// written, not a test build's number, not the sections that could not be read, not the channel.
pub fn public_json(r: &Report) -> Vec<u8> {
    // a report built without redaction (the MCP server's, [`Report::unredacted`]) gives nothing to send
    if r.unredacted {
        return Vec::new();
    }
    // the relay takes `kiln-launcher <version>`: the version the post shows, without a test build's " beta N"
    let tool = r.facts.launcher().map(|v| format!("kiln-launcher {v}")).unwrap_or_else(|| r.facts.tool.clone());
    serde_json::to_vec_pretty(&serde_json::json!({
        "format": 1, "tool": tool, "findings": r.findings, "versions": r.facts.versions(),
    }))
    .unwrap_or_default()
}

/// Where Kiln's current build verification status for the installed executable comes from.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum BuildSource {
    /// Kiln's own `kiln/sigdb/builds/<side>/<sha256>.json`.
    BuiltIn,
    /// An accepted data-only build pack under `kiln/packs/<id>/`.
    Pack,
    /// No valid built-in record or accepted build pack applies to this executable.
    None,
}

/// Current installed build verification status (from the executable on disk, install receipt, built-in records
/// and installed build packs — kept independent of `boot.json` and logs from past starts).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstalledBuild {
    /// `"client"` or `"server"`.
    pub side: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub steam_build: Option<String>,
    pub exe_sha256: String,
    pub verified: bool,
    pub source: BuildSource,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pack_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pack_created: Option<String>,
}

/// One installed build pack the runtime skipped at the last start (`boot.json` `buildPack.skipped` or `kiln.log`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SkippedBuildPack {
    pub id: String,
    pub reason: String,
}

/// What the last start recorded about its executable and build pack (`boot.json`, or `kiln.log` when `boot.json`
/// is missing or from an earlier pid). Kept separate from [`InstalledBuild`].
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LastStartBuild {
    /// `"boot.json"` or `"kiln.log"`.
    pub from: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub side: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exe_sha256: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub verified: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source: Option<BuildSource>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pack_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pack_created: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pack_reason: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub pack_skipped: Vec<SkippedBuildPack>,
    /// True when the last start's recorded side, exe hash (if present), verified status and selected source/pack
    /// agree with [`InstalledBuild`].
    pub matches_installed: bool,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub differences: Vec<String>,
}

/// Structured build-verification report: current installed data and last-start evidence kept distinct.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReportBuild {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub installed: Option<InstalledBuild>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_start: Option<LastStartBuild>,
}

/// A built report. Everything in it is redacted (except in one built with [`Redactor::off`]: [`Report::unredacted`]).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Report {
    pub written: String,
    /// summary.txt
    pub summary: String,
    /// A few lines for a forum post ("Copy summary").
    pub short: String,
    pub findings: Vec<Finding>,
    /// Sections that could not be read, with why.
    pub errors: Vec<String>,
    /// (0.2.0-dev.29.18+) The setup a public post may name.
    #[serde(default)]
    pub facts: PublicFacts,
    /// Current installed build verification status and last-start build evidence (kept distinct).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub build: Option<ReportBuild>,
    /// (path in the zip, bytes), summary.txt and report.json included.
    #[serde(skip)]
    pub files: Vec<(String, Vec<u8>)>,
    /// (dev.29.22) The files [`ReportInput::exclude`] left out, as they would have been in the zip (redacted): not
    /// written, only described by [`contents`].
    #[serde(skip)]
    pub left_out: Vec<(String, Vec<u8>)>,
    /// (0.2.0-dev.32.36) Built with [`Redactor::off`] (the launcher's MCP server reads it on this PC): nothing in it is
    /// redacted, so it is never a support report: [`write_zip`] and [`zip_bytes`] refuse it, [`public_json`] gives nothing.
    #[serde(skip)]
    pub unredacted: bool,
}

/// [`Report::unredacted`]: refused wherever a report would leave this PC or be saved (the zip writers, [`save_zip`] before
/// it reserves a file name, the launcher's Copy summary before its text reaches the clipboard).
pub fn shareable(r: &Report) -> crate::Result<()> {
    if r.unredacted {
        return Err(crate::Error::new(crate::ErrorCode::Unsupported,
            "This report was built without redaction for this PC only; it is never saved or sent. Build the support report again."));
    }
    Ok(())
}

// ---------------------------------------------------------------- what is in a report (the launcher's preview)

/// [`ReportInput::exclude`]: every other mod's and tool's file ([`excludable`]).
pub const EXCLUDE_OTHER_MODS: &str = "other-mods";

/// The groups "What's in this report" shows a report's files in.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum FileGroup {
    /// Kiln's and the launcher's own logs, summary.txt, report.json, the crash report.
    Kiln,
    /// Other mods' and tools' own files (their logs; OptiScaler's settings): the player may leave these out.
    Mods,
    /// Kiln's state files, the profile, the chain, the install receipt.
    Settings,
    /// The listings of folders (names, sizes, times; no contents).
    Listings,
}

/// What one file in a report is: its group and a stable name for what it holds (the launcher's words for it are
/// `report.about.<name>`). A file this does not know is another mod's (it can be left out).
pub fn file_kind(path: &str) -> (FileGroup, &'static str) {
    use FileGroup::*;
    let low = path.to_ascii_lowercase();
    let name = low.rsplit('/').next().unwrap_or("");
    // (0.2.0-dev.32.3) a mod's own log from its data folder, whatever its file is called
    if path.starts_with("mod-data/") {
        return (Mods, "mod-data-log");
    }
    match path {
        "summary.txt" => return (Kiln, "summary"),
        "report.json" => return (Kiln, "findings"),
        "launcher/launcher.log" => return (Kiln, "launcher-log"),
        "launcher/game-start.log" => return (Kiln, "game-start"),
        "game/kiln/logs/kiln.log" => return (Kiln, "kiln-log"),
        "game/kiln/logs/kiln.prev.log" => return (Kiln, "kiln-prev-log"),
        "game/kiln/logs/proxy.log" => return (Kiln, "proxy-log"),
        "game/kiln/logs/eml.log" => return (Kiln, "eml-log"),
        "game/kiln/logs/tick-stats.jsonl" => return (Kiln, "tick-stats"),
        "game/kiln/logs/greeneye-loader.log" => return (Kiln, "greeneye-bridge"),
        // (0.2.0-dev.32.24) the game's own log: support needs it, as the launcher's game-start.log
        "game/enshrouded.log" | "game/logs/enshrouded_server.log" => return (Kiln, "game-log"),
        // (support-report-gfx) the start of the client's log, its graphics lines only
        STARTUP_GRAPHICS_FILE => return (Kiln, "game-graphics"),
        // bounded, filtered startup lines from ShroudForge's client log (fixed in-root path only; player may leave it out)
        SF_CLIENT_LOG_FILE => return (Mods, "shroudforge-log"),
        "game/kiln/profile.json" => return (Settings, "profile"),
        "game/kiln/chain.ini" | "game/dinput8-chain.ini" => return (Settings, "chain"),
        // (0.2.0-dev.33) the repairs Kiln Doctor ran (doctor::HISTORY)
        "game/kiln/doctor/history.json" => return (Settings, "doctor"),
        "game/kiln/kiln.json" => return (Settings, "kiln-json"),
        "game/kiln/.install.json" => return (Settings, "receipt"),
        "listings/game-folder.txt" => return (Listings, "game-folder"),
        "listings/kiln-folder.txt" => return (Listings, "kiln-folder"),
        "listings/mod-folders.txt" => return (Listings, "mod-folders"),
        _ => {}
    }
    if path.starts_with("game/kiln/crash-reports/") {
        (Kiln, "crash")
    } else if path.starts_with("game/kiln/state/") {
        (Settings, "state")
    } else if path.starts_with("listings/") {
        (Listings, "listing")
    } else if name == engine_mods::XHL_CORE_LOG.to_ascii_lowercase() {
        (Mods, "xhl-core")
    } else if path.starts_with("game/kiln/logs/") {
        (Kiln, "kiln-other")
    } else if path.starts_with("greeneye-mods/") || low.starts_with("game/greeneye/") {
        (Mods, "greeneye")
    } else if name.starts_with("buildingtools") {
        (Mods, "building-tools")
    } else if name.starts_with("shroudlink") {
        (Mods, "shroudlink")
    } else if name == "auto-loot-plus.log" {
        (Mods, "auto-loot")
    } else if name == "optiscaler.ini" {
        (Mods, "optiscaler-settings")
    } else if name == "optiscaler.log" {
        (Mods, "optiscaler-log")
    } else {
        (Mods, "mod-log")
    }
}

/// Whether the player may leave a file out ([`ReportInput::exclude`]): other mods' and tools' files only.
pub fn excludable(path: &str) -> bool {
    file_kind(path).0 == FileGroup::Mods
}

/// What [`redact`] and [`redact_json`] put in place of what they take out, by the name [`contents`] counts them
/// under (`home` for `<home>`).
pub const TOKENS: [&str; 10] = ["<home>", "<user>", "<host>", "<steam-name>", "<steamid>", "<player>", "<ip>", "<mac>", "<email>", "<redacted>"];

/// How often each replacement token stands in a text (only those that do), by name without the brackets.
pub fn replacements(text: &str) -> std::collections::BTreeMap<String, usize> {
    TOKENS.iter()
        .map(|t| (t.trim_matches(|c| c == '<' || c == '>').to_string(), text.matches(t).count()))
        .filter(|(_, n)| *n > 0)
        .collect()
}

/// One file of [`Contents`].
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ContentsFile {
    /// The path in the zip.
    pub path: String,
    pub group: FileGroup,
    /// What it holds ([`file_kind`]).
    pub about: String,
    /// Bytes before compression.
    pub size: u64,
    /// The player may leave it out ([`excludable`]).
    pub excludable: bool,
    /// Left out by [`ReportInput::exclude`]: not in the zip.
    pub excluded: bool,
    /// How often each replacement stands in it (`{"home": 169, "player": 3}`); summary.txt's own "Left out"
    /// section, which names every token once, is not counted.
    pub replaced: std::collections::BTreeMap<String, usize>,
}

/// One thing a report never holds ([`NEVER_COLLECTED`]).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct NeverItem {
    pub id: String,
    pub text: String,
}

/// "What's in this report" (the launcher's `report_preview`, `kilnctl report --contents`): each file with its size and
/// replacements, those left out, and what a report never holds. Built from a [`Report`], so it describes exactly the
/// zip that report writes.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Contents {
    pub files: Vec<ContentsFile>,
    /// All files in the zip together (before compression).
    pub size: u64,
    /// summary.txt (the launcher's "View").
    pub summary: String,
    pub never: Vec<NeverItem>,
}

/// What a report holds ([`Contents`]).
pub fn contents(r: &Report) -> Contents {
    let own = replacements(LEFT_OUT);
    let line = |path: &str, bytes: &[u8], excluded: bool| {
        let (group, about) = file_kind(path);
        let text = String::from_utf8_lossy(bytes);
        let mut replaced = replacements(&text);
        if path == "summary.txt" && text.contains(LEFT_OUT) {
            for (k, n) in &own {
                if let Some(v) = replaced.get_mut(k) {
                    *v = v.saturating_sub(*n);
                }
            }
            replaced.retain(|_, n| *n > 0);
        }
        ContentsFile { path: path.to_string(), group, about: about.to_string(), size: bytes.len() as u64, excludable: group == FileGroup::Mods, excluded, replaced }
    };
    let mut files: Vec<ContentsFile> = r.files.iter().map(|(n, b)| line(n, b, false)).collect();
    files.extend(r.left_out.iter().map(|(n, b)| line(n, b, true)));
    Contents {
        size: r.files.iter().map(|(_, b)| b.len() as u64).sum(),
        summary: r.summary.clone(),
        never: NEVER_COLLECTED.iter().map(|(id, text)| NeverItem { id: id.to_string(), text: text.to_string() }).collect(),
        files,
    }
}

/// `kiln-report-2026-11-10.zip`
pub fn file_name(t: SystemTime) -> String {
    let (y, mo, d, ..) = crate::util::utc(t);
    format!("kiln-report-{y:04}-{mo:02}-{d:02}.zip")
}

fn rfc(t: SystemTime) -> String {
    crate::util::rfc3339(crate::util::unix(t))
}

// ---------------------------------------------------------------- the system

/// What the operating system is.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct OsInfo {
    /// `Windows 11 (23H2, build 22631)`, `Arch Linux`, `SteamOS`.
    pub name: String,
    pub kernel: Option<String>,
    pub deck: bool,
    /// What said it is a Deck.
    pub deck_signals: Vec<String>,
}

/// `PRETTY_NAME` (else `NAME`) and `ID` of an os-release file.
pub fn os_release(text: &str) -> (Option<String>, Option<String>) {
    let get = |key: &str| {
        text.lines().find_map(|l| l.trim().strip_prefix(key)?.strip_prefix('=').map(|v| v.trim().trim_matches(['"', '\'']).to_string()))
            .filter(|v| !v.is_empty())
    };
    (get("PRETTY_NAME").or_else(|| get("NAME")), get("ID").map(|s| s.to_ascii_lowercase()))
}

/// Windows: ProductName, DisplayVersion and CurrentBuild from the registry (read only).
#[cfg(windows)]
pub fn os_info() -> OsInfo {
    use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;
    let key = r"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    let get = |v: &str| crate::steam::win::reg_string(HKEY_LOCAL_MACHINE, key, v);
    let build = get("CurrentBuild");
    let mut product = get("ProductName").unwrap_or_else(|| "Windows".into());
    // Windows 11 still says "Windows 10" in ProductName; its builds start at 22000
    if build.as_deref().and_then(|b| b.parse::<u32>().ok()).is_some_and(|b| b >= 22000) {
        product = product.replace("Windows 10", "Windows 11");
    }
    let detail: Vec<String> = [get("DisplayVersion"), build.map(|b| format!("build {b}"))].into_iter().flatten().collect();
    let wine = std::env::var_os("WINEPREFIX").is_some();
    OsInfo {
        name: format!("{product}{}{}", if detail.is_empty() { String::new() } else { format!(" ({})", detail.join(", ")) },
            if wine { " under Wine" } else { "" }),
        kernel: None,
        deck: false,
        deck_signals: Vec::new(),
    }
}

/// Linux and others: os-release, the kernel, and whether this is a Steam Deck (DMI product name, SteamOS, `SteamDeck=1`).
#[cfg(not(windows))]
pub fn os_info() -> OsInfo {
    let (pretty, id) = std::fs::read_to_string("/etc/os-release").map(|t| os_release(&t)).unwrap_or_default();
    let mut signals = Vec::new();
    if let Ok(p) = std::fs::read_to_string("/sys/class/dmi/id/product_name") {
        let p = p.trim();
        if p.eq_ignore_ascii_case("jupiter") || p.eq_ignore_ascii_case("galileo") {
            signals.push(format!("dmi:{p}"));
        }
    }
    if id.as_deref() == Some("steamos") {
        signals.push("os-release:steamos".into());
    }
    if std::env::var("SteamDeck").is_ok_and(|v| v.trim() == "1") {
        signals.push("SteamDeck=1".into());
    }
    OsInfo {
        name: pretty.unwrap_or_else(|| std::env::consts::OS.to_string()),
        kernel: std::fs::read_to_string("/proc/sys/kernel/osrelease").ok().map(|s| s.trim().to_string()).filter(|s| !s.is_empty()),
        deck: !signals.is_empty(),
        deck_signals: signals,
    }
}

/// Sanitizes a launcher-supplied webview runtime version into a safe non-PII form
/// (`WebView2 v131.0.2903.112`, `WebView2 v134.0.3124.93 beta`, `WebKitGTK v2.50.4`).
/// Prefixing the version digits with `v` ensures 4-part versions whose octets all happen to be `<= 255`
/// (e.g. `135.0.200.45`) are never mistaken for IPv4 addresses by [`redact_ips`].
pub fn sanitize_webview_version(raw: &str) -> Option<String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed.len() > 64 || trimmed.chars().any(char::is_control) {
        return None;
    }
    let parts: Vec<&str> = trimmed.split_ascii_whitespace().collect();
    if parts.is_empty() || parts.len() > 3 {
        return None;
    }
    let mut idx = 0;
    let engine = match parts[idx].to_ascii_lowercase().as_str() {
        "webview2" => { idx += 1; Some("WebView2") }
        "webkitgtk" => { idx += 1; Some("WebKitGTK") }
        "wkwebview" => { idx += 1; Some("WKWebView") }
        "webview" => { idx += 1; Some("WebView") }
        _ => None,
    };
    let ver_tok = *parts.get(idx)?;
    idx += 1;
    let ver = ver_tok.strip_prefix(['v', 'V']).unwrap_or(ver_tok);
    let ver_ok = !ver.is_empty()
        && ver.len() <= 40
        && ver.as_bytes()[0].is_ascii_digit()
        && ver.contains('.')
        && !ver.ends_with('.')
        && !ver.contains("..")
        && ver.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'-' | b'_' | b'+'));
    if !ver_ok {
        return None;
    }
    let channel = match parts.get(idx).copied() {
        None => None,
        Some(ch) if idx + 1 == parts.len() => match ch.to_ascii_lowercase().as_str() {
            "beta" => Some("beta"),
            "dev" => Some("dev"),
            "canary" => Some("canary"),
            _ => return None,
        },
        Some(_) => return None,
    };
    let mut out = String::new();
    if let Some(eng) = engine {
        out.push_str(eng);
        out.push(' ');
    }
    out.push('v');
    out.push_str(ver);
    if let Some(ch) = channel {
        out.push(' ');
        out.push_str(ch);
    }
    Some(out)
}

fn is_hex8(s: &str) -> bool {
    s.len() == 8 && s.bytes().all(|b| b.is_ascii_hexdigit())
}

fn sanitize_xkb_token(raw: &str) -> Option<String> {
    let s = raw.trim();
    if s.is_empty() || s.len() > 32 || s.chars().any(char::is_control) {
        return None;
    }
    let segs: Vec<&str> = s.split(',').collect();
    if segs.len() > 4 {
        return None;
    }
    let mut has_non_empty = false;
    for seg in &segs {
        if seg.is_empty() {
            continue;
        }
        has_non_empty = true;
        if seg.len() > 16 || !seg.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-')) {
            return None;
        }
    }
    has_non_empty.then(|| s.to_string())
}

/// Formats Windows `GetKeyboardLayoutNameW` (8-hex KLID) and `GetKeyboardLayout(0)` (HKL) into a privacy-safe
/// diagnostic string (zero PII; pure hex layout identifiers).
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn format_windows_keyboard_layout(klid: Option<&str>, hkl: usize) -> Option<String> {
    let klid = klid.map(str::trim).filter(|s| is_hex8(s)).map(|s| s.to_ascii_uppercase());
    let hkl32 = (hkl & 0xFFFF_FFFF) as u32;
    match (klid, hkl32) {
        (Some(k), 0) => Some(k),
        (Some(k), h) => Some(format!("{k} (hkl 0x{h:08X})")),
        (None, 0) => None,
        (None, h) => Some(format!("hkl 0x{h:08X}")),
    }
}

/// Extracts non-PII Linux XKB layout (and optional variant) from environment variables.
#[cfg_attr(windows, allow(dead_code))]
pub(crate) fn linux_keyboard_layout(mut env: impl FnMut(&str) -> Option<String>) -> Option<String> {
    let layout = env("XKB_DEFAULT_LAYOUT").and_then(|v| sanitize_xkb_token(&v))?;
    match env("XKB_DEFAULT_VARIANT").and_then(|v| sanitize_xkb_token(&v)) {
        Some(variant) => Some(format!("{layout} ({variant})")),
        None => Some(layout),
    }
}

/// Sanitizes a keyboard layout identifier to safe non-PII values: Windows KLID (`00000409`),
/// Windows KLID + HKL (`00000409 (hkl 0x04090409)`), Windows HKL (`hkl 0x04090409`), or Linux XKB
/// layout (`us`, `de (nodeadkeys)`). Rejects paths, emails, control characters, and free-form text.
pub fn sanitize_keyboard_layout(raw: &str) -> Option<String> {
    let s = raw.trim();
    if s.is_empty() || s.len() > 67 || s.chars().any(char::is_control) {
        return None;
    }
    if is_hex8(s) {
        return Some(s.to_ascii_uppercase());
    }
    if let Some(rest) = s.strip_prefix("hkl 0x").or_else(|| s.strip_prefix("HKL 0x")) {
        return is_hex8(rest).then(|| format!("hkl 0x{}", rest.to_ascii_uppercase()));
    }
    if let Some((head, tail)) = s.split_once(" (")
        && let Some(inner) = tail.strip_suffix(')')
    {
        if is_hex8(head)
            && let Some(hex) = inner.strip_prefix("hkl 0x").or_else(|| inner.strip_prefix("HKL 0x"))
            && is_hex8(hex)
        {
            return Some(format!("{} (hkl 0x{})", head.to_ascii_uppercase(), hex.to_ascii_uppercase()));
        }
        let layout = sanitize_xkb_token(head)?;
        let variant = sanitize_xkb_token(inner)?;
        return Some(format!("{layout} ({variant})"));
    }
    sanitize_xkb_token(s)
}

/// Active keyboard layout of the calling thread (Windows: `GetKeyboardLayoutNameW` + `GetKeyboardLayout(0)`)
/// or XKB environment (Linux: `XKB_DEFAULT_LAYOUT` [+ `XKB_DEFAULT_VARIANT`]). Zero PII.
#[cfg(windows)]
pub fn current_keyboard_layout() -> Option<String> {
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{GetKeyboardLayout, GetKeyboardLayoutNameW};
    const KL_NAMELENGTH: usize = 9;
    let mut buf = [0u16; KL_NAMELENGTH];
    // SAFETY: `buf` is a writable UTF-16 buffer of `KL_NAMELENGTH` code units per Win32 docs.
    let ok = unsafe { GetKeyboardLayoutNameW(buf.as_mut_ptr()) };
    let klid = (ok != 0).then(|| {
        let len = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
        String::from_utf16_lossy(&buf[..len])
    });
    // SAFETY: `GetKeyboardLayout(0)` queries the calling thread's active input locale identifier (HKL).
    let hkl = unsafe { GetKeyboardLayout(0) } as usize;
    format_windows_keyboard_layout(klid.as_deref(), hkl)
}

/// Active keyboard layout on non-Windows systems from safe non-PII XKB environment variables, or `None` if unset.
#[cfg(not(windows))]
pub fn current_keyboard_layout() -> Option<String> {
    linux_keyboard_layout(|k| std::env::var(k).ok())
}

// ---------------------------------------------------------------- reading helpers

/// kiln.ui's overlay crash guard record (native/services/ui/overlay_guard.h `encode`, format 5 since 0.2.0-dev.32.8).
const OVERLAY_GUARD: &str = "kiln/state/overlay-start.guard";
const OVERLAY_GUARD_UNREADABLE: &str = "a record this launcher does not read";

/// The record in words: phase, the overlay's start stage it last reached, earlier closes. "trying" with a stage before
/// "first frame presented" and the game not running: that start ended there without a normal exit.
fn overlay_guard_line(text: &str) -> String {
    let Some(g) = crate::doctor::parse_overlay_guard(text) else {
        return OVERLAY_GUARD_UNREADABLE.into();
    };
    let earlier = if g.failures > 0 {
        format!("; {} earlier close at {}", g.failures, g.failed_stage.label())
    } else {
        String::new()
    };
    format!("{}, stage {}{earlier}", g.phase.label(), g.stage.label())
}

fn rel(game: &Path, r: &str) -> PathBuf {
    r.split('/').fold(game.to_path_buf(), |p, c| p.join(c))
}

/// The last `max` bytes of a file (from a line start), CR removed. Err: why it is not readable. A link is never followed
/// (the addon's log sits in the game root, where no Kiln component writes and an unpacked archive can leave one).
fn tail(path: &Path, max: u64) -> std::result::Result<Option<(String, bool)>, String> {
    match std::fs::symlink_metadata(path) {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e.to_string()),
        Ok(m) if crate::quick::import_is_link(&m) => return Err("a link, not followed".into()),
        Ok(m) if !m.is_file() => return Err("not a file".into()),
        Ok(_) => {}
    }
    crate::logs::read_path(path, None, Some(max)).map(|c| Some((c.text, c.truncated))).map_err(|e| e.message)
}

/// kiln.prev.log in a few words for summary.txt: which Kiln, from when to when (the log's own clock; the file's time has
/// the date) and whether it says that the game stopped normally. `text`: its tail, `cut` when lines before it are left out.
fn session_before(game: &Path, text: &str, cut: bool) -> String {
    let path = rel(game, KILN_PREV_LOG);
    let mut st = crate::logs::boot_state(text);
    if !st.started && cut
        && let Ok(Some((bytes, _))) = head(&path, KILN_PREV_LOG_HEAD)
    {
        let first = crate::logs::boot_state(&String::from_utf8_lossy(&bytes));
        (st.started, st.kiln, st.start_time) = (first.started, first.kiln, first.start_time);
    }
    let written = regular_mtime(&path).map(|t| format!(" (file written {})", rfc(t))).unwrap_or_default();
    if !st.started {
        return format!("no Kiln start in it{written}");
    }
    let lines = || text.lines().rev().filter_map(crate::logs::parse_line);
    let end = lines().next().map(|l| l.time).unwrap_or_else(|| "?".into());
    // boot_state does not count this exit (code 0 as well) as a normal one; findings are built on that, so it stays there
    let stopped = st.normal_exit || lines().any(|l| l.source == "kiln" && l.message.starts_with("unload: the process exits from under the loader lock"));
    format!("Kiln {}, {} to {end}{written}, {}", st.kiln.as_deref().unwrap_or("?"), st.start_time.as_deref().unwrap_or("?"),
        if stopped { "stopped normally" } else { "no line about a normal stop (a crash, a forced close or an exit Kiln did not see)" })
}

struct GameLog {
    name: &'static str,
    content: std::result::Result<Option<GameLogContent>, String>,
}

struct GameLogContent {
    /// Complete lines of the last [`GAME_LOG_SCAN_MAX`] bytes (the whole file when `<= GAME_LOG_SCAN_MAX`), reused
    /// for findings, player-name collection, and the zip attachment when `!truncated`.
    text: String,
    /// (support-report-gfx) The start of the client's log: its first [`GAME_LOG_HEAD_MAX`] bytes, whole lines only (empty
    /// for a server's log).
    head: String,
    /// Set only when `truncated` (file exceeded [`GAME_LOG_MAX`]): first [`GAME_LOG_CAP_HEAD`] bytes, whole lines only.
    report_head: String,
    /// Set only when `truncated` (file exceeded [`GAME_LOG_MAX`]): last [`GAME_LOG_CAP_TAIL`] bytes, whole lines only.
    report_tail: String,
    truncated: bool,
    modified: Option<SystemTime>,
}

/// Open only the two known game logs, pinning the parent while opening the leaf. Checking the leaf's metadata alone
/// follows a linked `logs/` directory and races a replaced file. Hard links are refused too: their other name may be
/// outside the game. The selected game folder itself may have been reached through a Steam library link.
fn open_game_log(game: &Path, name: &str) -> std::io::Result<std::fs::File> {
    if !GAME_LOGS.contains(&name) {
        return Err(std::io::Error::other("not a game log"));
    }
    #[cfg(unix)]
    {
        use std::ffi::CStr;
        use std::os::{fd::{AsRawFd, FromRawFd}, unix::fs::OpenOptionsExt};
        fn child(dir: &std::fs::File, name: &CStr, directory: bool) -> std::io::Result<std::fs::File> {
            let flags = libc::O_RDONLY | libc::O_CLOEXEC | libc::O_NOFOLLOW | libc::O_NONBLOCK
                | if directory { libc::O_DIRECTORY } else { 0 };
            // SAFETY: a live directory handle, a NUL-terminated fixed name and no create flag. A successful fd is owned.
            let fd = unsafe { libc::openat(dir.as_raw_fd(), name.as_ptr(), flags) };
            if fd < 0 {
                let e = std::io::Error::last_os_error();
                return Err(if matches!(e.raw_os_error(), Some(libc::ELOOP | libc::ENOTDIR)) {
                    std::io::Error::other("a link or non-directory, not followed")
                } else { e });
            }
            // SAFETY: openat returned a new owned fd.
            Ok(unsafe { std::fs::File::from_raw_fd(fd) })
        }
        let root = std::fs::OpenOptions::new().read(true).custom_flags(libc::O_DIRECTORY | libc::O_CLOEXEC).open(game)?;
        if name == GAME_LOGS[0] {
            child(&root, c"enshrouded.log", false)
        } else {
            let logs = child(&root, c"logs", true)?;
            child(&logs, c"enshrouded_server.log", false)
        }
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
            FILE_READ_ATTRIBUTES, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE};
        fn pin(path: &Path) -> std::io::Result<std::fs::File> {
            // No FILE_SHARE_DELETE: keep this directory in place until the child handle is open.
            let f = std::fs::OpenOptions::new().access_mode(FILE_READ_ATTRIBUTES).share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
                .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT).open(path)?;
            let m = f.metadata()?;
            if crate::quick::import_is_link(&m) || !m.is_dir() {
                return Err(std::io::Error::other("a link or non-directory, not followed"));
            }
            Ok(f)
        }
        let root = game.canonicalize()?;
        let _root = pin(&root)?;
        let _logs = if name == GAME_LOGS[1] { Some(pin(&root.join("logs"))?) } else { None };
        std::fs::OpenOptions::new().read(true).share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT).open(root.join(name))
    }
    #[cfg(not(any(unix, windows)))]
    Err(std::io::Error::other("safe game log reads are not supported on this platform"))
}

/// Discard the first partial line even when no newline fits in the window. Keeping that suffix would lose the path,
/// player or secret prefix that tells the redactor what it is. Only complete lines are published while a log grows.
fn game_log_text(bytes: &[u8], cut: bool) -> String {
    let from = if cut { bytes.iter().position(|&b| b == b'\n').map_or(bytes.len(), |i| i + 1) } else { 0 };
    let to = bytes.iter().rposition(|&b| b == b'\n').map_or(from, |i| (i + 1).max(from));
    String::from_utf8_lossy(&bytes[from..to]).replace('\r', "")
}

/// The game log's file within `max` bytes once redacted, which can make it longer than the bytes read
/// ([`Ctx::add_game_log`]: `max` is [`ENTRY_MAX`], or what is left of [`TOTAL_MAX`] when that is less): `head` whole when
/// it fits and no `tail` was read apart, else its first lines within a quarter of `max` ([`GAME_LOG_CAP_HEAD`] of
/// [`GAME_LOG_MAX`]), `marker`, and as many of the last lines of `tail` (without one: the rest of `head`) as fit. Both are
/// whole redacted lines.
fn fit_game_log(head: &str, tail: Option<&str>, marker: &str, max: usize) -> String {
    let first = (max as u64 * GAME_LOG_CAP_HEAD / GAME_LOG_MAX) as usize;
    let (head, tail) = match tail {
        Some(t) => (&head[..line_end_within(head, first)], t),
        None if head.len() <= max => return head.to_string(),
        None => head.split_at(line_end_within(head, first)),
    };
    let room = max.saturating_sub(head.len() + marker.len());
    let tail = if tail.len() > room {
        // from the first line that starts in the last `room` bytes
        let from = tail.len() - room;
        let start = if tail.as_bytes()[from - 1] == b'\n' {
            from
        } else {
            tail.as_bytes()[from..].iter().position(|&b| b == b'\n').map_or(tail.len(), |i| from + i + 1)
        };
        &tail[start..]
    } else {
        tail
    };
    let mut out = String::with_capacity(head.len() + marker.len() + tail.len());
    out.push_str(head);
    out.push_str(marker);
    out.push_str(tail);
    out
}

/// The end of the last whole line within the first `max` bytes of `text` (all of it when it is not longer).
fn line_end_within(text: &str, max: usize) -> usize {
    if text.len() <= max {
        return text.len();
    }
    text.as_bytes()[..max].iter().rposition(|&b| b == b'\n').map_or(0, |i| i + 1)
}

/// One bounded snapshot, reused for name collection, both findings and the attachment. Read no bytes appended after
/// the handle's length was sampled. A shrink is harmless: read_to_end returns the available bytes, still within the cap.
fn read_game_log(game: &Path, name: &str) -> std::result::Result<Option<GameLogContent>, String> {
    use std::io::{Read, Seek, SeekFrom};
    let mut f = match open_game_log(game, name) {
        Ok(f) => f,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e.to_string()),
    };
    let m = f.metadata().map_err(|e| e.to_string())?;
    if crate::quick::import_is_link(&m) || link_count(&f, &m) != Some(1) {
        return Err("a link or hard link, not followed".into());
    }
    if !m.is_file() {
        return Err("not a file".into());
    }
    let len = m.len();
    let client = name == GAME_LOGS[0];
    if len <= GAME_LOG_SCAN_MAX {
        let mut bytes = Vec::new();
        f.take(len).read_to_end(&mut bytes).map_err(|e| e.to_string())?;
        let head = if client {
            game_log_text(&bytes[..bytes.len().min(GAME_LOG_HEAD_MAX as usize)], false)
        } else {
            String::new()
        };
        let (report_head, report_tail, truncated) = if bytes.len() as u64 > GAME_LOG_MAX {
            let head_end = GAME_LOG_CAP_HEAD as usize;
            let tail_start = bytes.len() - GAME_LOG_CAP_TAIL as usize;
            (game_log_text(&bytes[..head_end], false), game_log_text(&bytes[tail_start..], true), true)
        } else {
            (String::new(), String::new(), false)
        };
        return Ok(Some(GameLogContent {
            text: game_log_text(&bytes, false),
            head,
            report_head,
            report_tail,
            truncated,
            modified: m.modified().ok(),
        }));
    }
    // Larger than GAME_LOG_SCAN_MAX (also > GAME_LOG_MAX): read the startup head first, then seek to the scan tail,
    // all through the same pinned handle and within the sampled length.
    let mut head_bytes = Vec::new();
    (&mut f).take(GAME_LOG_CAP_HEAD).read_to_end(&mut head_bytes).map_err(|e| e.to_string())?;
    let head = if client {
        game_log_text(&head_bytes[..head_bytes.len().min(GAME_LOG_HEAD_MAX as usize)], false)
    } else {
        String::new()
    };
    let report_head = game_log_text(&head_bytes, false);
    let start = len - GAME_LOG_SCAN_MAX;
    f.seek(SeekFrom::Start(start)).map_err(|e| e.to_string())?;
    let mut bytes = Vec::new();
    f.take(len - start).read_to_end(&mut bytes).map_err(|e| e.to_string())?;
    let tail_start = bytes.len().saturating_sub(GAME_LOG_CAP_TAIL as usize);
    Ok(Some(GameLogContent {
        text: game_log_text(&bytes, true),
        head,
        report_head,
        report_tail: game_log_text(&bytes[tail_start..], true),
        truncated: true,
        modified: m.modified().ok(),
    }))
}

/// `[I 00:00:28,936] [graphics] text` is `("graphics", "text")`; a line without the level and time group in front
/// (`[graphics] text`) too. None: a line that does not start with a tag.
fn log_tag(line: &str) -> Option<(&str, &str)> {
    fn bracket(s: &str) -> Option<(&str, &str)> {
        let s = s.strip_prefix('[')?;
        let end = s.find(']')?;
        Some((&s[..end], s[end + 1..].trim_start()))
    }
    // "I 00:00:28,936": one level letter and a time
    fn stamp(g: &str) -> bool {
        let mut p = g.split(' ');
        matches!((p.next(), p.next(), p.next()), (Some(l), Some(t), None)
            if l.len() == 1 && l.bytes().all(|b| b.is_ascii_alphabetic())
                && !t.is_empty() && t.bytes().all(|b| b.is_ascii_digit() || matches!(b, b':' | b',' | b'.')))
    }
    let (first, rest) = bracket(line)?;
    if stamp(first) { bracket(rest) } else { Some((first, rest)) }
}

/// What the game prints in its startup graphics lines by the hundred: the Vulkan layers, instance and device extensions
/// it found, the bullets of the device's features, each memory type, and (later) every device memory it creates or frees.
/// None of them says what the GPU is or what the game decided about it.
fn startup_graphics_chatter(tag: &str, msg: &str) -> bool {
    const ANY: [&str; 5] = ["created device memory", "freed device memory", "prio:", "Vulkan Memory Type #", "Allocated bindless descriptor range"];
    ANY.iter().any(|p| msg.starts_with(p))
        || (tag.eq_ignore_ascii_case("vulkan") && (msg.starts_with("- ") || msg.starts_with("Found vulkan ") || msg.starts_with("VkPhysicalDevice")))
}

/// A line that names an upscaler or the library behind DLSS (the game's verdicts: "Skipping DLSS on non-Nvidia GPU",
/// "DLSS is not supported on this GPU!!", "XeSS ...", "Required DLSS instance extension [ ... ] is not supported").
fn names_upscaler(msg: &str) -> bool {
    let low = msg.to_ascii_lowercase();
    ["dlss", "xess", "fsr", "ngx", "mfsr", "upscal"].iter().any(|k| low.contains(k))
}

/// [`startup_graphics`]: the lines, how many, and what was left out.
#[derive(Debug, Default)]
struct StartupGraphics {
    text: String,
    kept: usize,
    /// Lines of the lists of [`startup_graphics_chatter`].
    chatter: usize,
    /// Other lines past the limits (lines, bytes, or longer than [`STARTUP_GRAPHICS_LINE_MAX`]).
    over: usize,
}

/// (support-report-gfx) The `[graphics]`, `[render]` and `[vulkan]` lines at the start of the game's log, the first
/// [`STARTUP_GRAPHICS_LINES`] of them without the lists of [`startup_graphics_chatter`] and within [`STARTUP_GRAPHICS_MAX`]
/// bytes. After those, [`STARTUP_GRAPHICS_UPSCALER_EXTRA`] more lines that name an upscaler ([`names_upscaler`]), so a
/// verdict printed after the device's own lines is not lost. Whole lines only: a line is kept as it is or left out, since a
/// cut path could be one the redaction does not know. `head` is [`GameLogContent::head`].
fn startup_graphics(head: &str) -> StartupGraphics {
    let head = head.strip_prefix('\u{feff}').unwrap_or(head);
    let mut out = StartupGraphics::default();
    let (mut plain, mut upscaler) = (0, 0);
    for line in head.lines() {
        let Some((tag, msg)) = log_tag(line) else { continue };
        if !["graphics", "render", "vulkan"].iter().any(|t| tag.eq_ignore_ascii_case(t)) {
            continue;
        }
        if startup_graphics_chatter(tag, msg) {
            out.chatter += 1;
            continue;
        }
        let fits = line.len() <= STARTUP_GRAPHICS_LINE_MAX && out.text.len() + line.len() < STARTUP_GRAPHICS_MAX;
        if fits && plain < STARTUP_GRAPHICS_LINES {
            plain += 1;
        } else if fits && upscaler < STARTUP_GRAPHICS_UPSCALER_EXTRA && names_upscaler(msg) {
            upscaler += 1;
        } else {
            out.over += 1;
            continue;
        }
        out.text.push_str(line);
        out.text.push('\n');
        out.kept += 1;
    }
    out
}

/// Why a line of `shroudforge/logs/shroudforge-client.log` is in the report (a line can have more than one reason).
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
struct SfKeep {
    /// startup, loader, asset-prep or mod-discovery evidence ([`sf_line_startup_relevant`])
    startup: bool,
    /// an error or a warning ([`sf_line_issue`]), from any time of the session
    issue: bool,
    /// written around when ShroudForge's runtime stopped ([`SF_STOP_BEFORE_SECS`], [`SF_STOP_AFTER_SECS`],
    /// [`SF_STOP_LAST_LINES`])
    stop: bool,
}

impl SfKeep {
    fn any(self) -> bool {
        self.startup || self.issue || self.stop
    }
}

/// Filtered lines from `<game>/shroudforge/logs/shroudforge-client.log`, in file order, each with why it is kept.
#[derive(Debug, Default)]
struct SfClientLog {
    lines: Vec<(String, SfKeep)>,
    omitted: usize,
    truncated_read: bool,
    modified: Option<SystemTime>,
    /// When Kiln's state file says ShroudForge's runtime stopped ([`sf_runtime_stopped_at`]), unix seconds.
    stopped_at: Option<i64>,
}

/// Finds a unique case-insensitive child name directly on an already-pinned directory file descriptor
/// (so Proton case variants match with zero path re-traversal TOCTOU and never guess on collisions).
#[cfg(unix)]
fn ci_single_entry_fd(dir: &std::fs::File, want: &str) -> std::io::Result<Option<std::ffi::OsString>> {
    use std::ffi::{CStr, OsStr, OsString};
    use std::os::{fd::AsRawFd, unix::ffi::OsStrExt};
    struct DirGuard(*mut libc::DIR);
    impl Drop for DirGuard {
        fn drop(&mut self) {
            // SAFETY: self.0 was returned by libc::fdopendir and has not yet been closed.
            unsafe {
                libc::closedir(self.0);
            }
        }
    }
    // SAFETY: live directory fd, static NUL-terminated ".", read-only directory open.
    let scan_fd = unsafe {
        libc::openat(
            dir.as_raw_fd(),
            c".".as_ptr(),
            libc::O_RDONLY | libc::O_DIRECTORY | libc::O_CLOEXEC,
        )
    };
    if scan_fd < 0 {
        return Err(std::io::Error::last_os_error());
    }
    // SAFETY: scan_fd is a newly opened owned directory fd.
    let dp = unsafe { libc::fdopendir(scan_fd) };
    if dp.is_null() {
        let e = std::io::Error::last_os_error();
        // SAFETY: fdopendir failed, so scan_fd is still owned by us.
        unsafe {
            libc::close(scan_fd);
        }
        return Err(e);
    }
    let _guard = DirGuard(dp);
    let mut found: Option<OsString> = None;
    loop {
        // SAFETY: dp is a live DIR* owned by _guard.
        let entry = unsafe { libc::readdir(dp) };
        if entry.is_null() {
            break;
        }
        // SAFETY: d_name is NUL-terminated for the lifetime of this readdir call.
        let bytes = unsafe { CStr::from_ptr((*entry).d_name.as_ptr()).to_bytes() };
        if bytes == b"." || bytes == b".." {
            continue;
        }
        let name = OsStr::from_bytes(bytes);
        if name.to_string_lossy().eq_ignore_ascii_case(want) {
            if found.is_some() {
                return Err(std::io::Error::other("ambiguous case-variant path, not followed"));
            }
            found = Some(name.to_os_string());
        }
    }
    Ok(found)
}

/// Opens only `<game>/shroudforge/logs/shroudforge-client.log` (never a configured out-of-root path), pinning every
/// parent segment and refusing symlinks, junctions, and non-directories along the way.
fn open_sf_client_log(game: &Path) -> std::io::Result<std::fs::File> {
    #[cfg(unix)]
    {
        use std::ffi::CString;
        use std::os::{
            fd::{AsRawFd, FromRawFd},
            unix::{ffi::OsStrExt, fs::OpenOptionsExt},
        };
        fn child(dir: &std::fs::File, name: &std::ffi::OsStr, directory: bool) -> std::io::Result<std::fs::File> {
            let cname = CString::new(name.as_bytes()).map_err(|_| std::io::Error::other("invalid file name"))?;
            let flags = libc::O_RDONLY
                | libc::O_CLOEXEC
                | libc::O_NOFOLLOW
                | libc::O_NONBLOCK
                | if directory { libc::O_DIRECTORY } else { 0 };
            // SAFETY: live directory handle, NUL-terminated single segment name, no create flag.
            let fd = unsafe { libc::openat(dir.as_raw_fd(), cname.as_ptr(), flags) };
            if fd < 0 {
                let e = std::io::Error::last_os_error();
                return Err(if matches!(e.raw_os_error(), Some(libc::ELOOP | libc::ENOTDIR)) {
                    std::io::Error::other("a link or non-directory, not followed")
                } else {
                    e
                });
            }
            // SAFETY: openat returned a new owned fd.
            Ok(unsafe { std::fs::File::from_raw_fd(fd) })
        }
        let root = std::fs::OpenOptions::new().read(true).custom_flags(libc::O_DIRECTORY | libc::O_CLOEXEC).open(game)?;
        let Some(sf_name) = ci_single_entry_fd(&root, "shroudforge")? else {
            return Err(std::io::Error::from(std::io::ErrorKind::NotFound));
        };
        let sf_dir = child(&root, &sf_name, true)?;
        let Some(logs_name) = ci_single_entry_fd(&sf_dir, "logs")? else {
            return Err(std::io::Error::from(std::io::ErrorKind::NotFound));
        };
        let logs_dir = child(&sf_dir, &logs_name, true)?;
        let Some(file_name) = ci_single_entry_fd(&logs_dir, "shroudforge-client.log")? else {
            return Err(std::io::Error::from(std::io::ErrorKind::NotFound));
        };
        child(&logs_dir, &file_name, false)
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES, FILE_SHARE_DELETE,
            FILE_SHARE_READ, FILE_SHARE_WRITE,
        };
        fn pin(path: &Path) -> std::io::Result<std::fs::File> {
            let f = std::fs::OpenOptions::new()
                .access_mode(FILE_READ_ATTRIBUTES)
                .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
                .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
                .open(path)?;
            let m = f.metadata()?;
            if crate::quick::import_is_link(&m) || !m.is_dir() {
                return Err(std::io::Error::other("a link or non-directory, not followed"));
            }
            Ok(f)
        }
        let root = game.canonicalize()?;
        let _root = pin(&root)?;
        let sf_dir = root.join("shroudforge");
        let _sf = pin(&sf_dir)?;
        let logs_dir = sf_dir.join("logs");
        let _logs = pin(&logs_dir)?;
        std::fs::OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(logs_dir.join("shroudforge-client.log"))
    }
    #[cfg(not(any(unix, windows)))]
    Err(std::io::Error::other("safe ShroudForge log reads are not supported on this platform"))
}

fn has_token_prefix(low: &str, prefix: &str) -> bool {
    let b = low.as_bytes();
    let mut from = 0;
    while let Some(pos) = low[from..].find(prefix) {
        let at = from + pos;
        if at == 0 || !b[at - 1].is_ascii_alphanumeric() {
            return true;
        }
        from = at + prefix.len();
    }
    false
}

fn has_secret_kv(low: &str) -> bool {
    const KEYS: &[&str] = &[
        "secret", "token", "private_key", "private-key", "session_id", "sessionid",
        "apikey", "api_key", "api-key", "password", "passwd", "passphrase", "credential",
    ];
    let b = low.as_bytes();
    let ident = |c: u8| c.is_ascii_alphanumeric() || matches!(c, b'_' | b'-');
    let mut i = 0;
    while i < b.len() {
        if !ident(b[i]) || (i > 0 && ident(b[i - 1])) {
            i += 1;
            continue;
        }
        let mut j = i;
        while j < b.len() && ident(b[j]) {
            j += 1;
        }
        let word = &low[i..j];
        if KEYS.iter().any(|k| word.contains(k)) {
            let mut k = j;
            if k < b.len() && matches!(b[k], b'"' | b'\'') {
                k += 1;
            }
            while k < b.len() && matches!(b[k], b' ' | b'\t') {
                k += 1;
            }
            if k < b.len() && (b[k] == b'=' || (b[k] == b':' && b.get(k + 1) != Some(&b':'))) {
                return true;
            }
        }
        i = j;
    }
    false
}

fn has_url_userinfo(low: &str) -> bool {
    let mut from = 0;
    while let Some(pos) = low[from..].find("://") {
        let auth_start = from + pos + 3;
        let rest = &low[auth_start..];
        let auth_end = rest
            .find(|c: char| matches!(c, '/' | '?' | '#' | ' ' | '\t' | '"' | '\'' | ')' | ']'))
            .unwrap_or(rest.len());
        let authority = &rest[..auth_end];
        if let Some(at) = authority.find('@')
            && authority[..at].contains(':')
        {
            return true;
        }
        from = auth_start;
    }
    false
}

/// Hard privacy denylist for `shroudforge/logs/shroudforge-client.log`: lines matching chat, credentials/auth/keys,
/// webhooks, URL userinfo, or player/account chatter are always dropped even if they also mention startup or errors.
fn sf_line_private(low: &str) -> bool {
    const DENY: &[&str] = &[
        // chat / messaging
        "[chat]", "chat:", "chat message", "chat_message", "sent message", "world chat", "party chat",
        "global chat", "guild chat", "player chat", "whisper", "[whisper]", "[guild]", "[party]",
        "[world]", "[tell]", "tell:", "[msg]", "[say]", "say:", "said:", "[dm]", "private message",
        // credentials / auth / private keys / webhooks
        "authorization:", "proxy-authorization:", "bearer ", "x-api-key", "x-auth-token",
        "set-cookie", "cookie:", "-----begin ", "ssh-rsa", "ssh-ed25519",
        "discord.com/api/webhooks", "discordapp.com/api/webhooks", "webhook",
        "password", "passwd", "passphrase", "apikey", "api_key", "api-key", "credential",
        "access_token", "refresh_token", "auth_token", "session_token",
        "client_secret", "api_secret", "private_key", "private-key", "session_id", "sessionid",
        // player / account session chatter
        "player '", "logged in", "remove player", "character name", "character_name",
        "steam account", "account name", "display name",
    ];
    const PREFIX_TOKENS: &[&str] = &[
        "ghp_", "gho_", "ghs_", "ghu_", "github_pat_", "sk-", "sk_live_", "sk_test_", "eyjhbg",
    ];
    DENY.iter().any(|k| low.contains(k))
        || PREFIX_TOKENS.iter().any(|p| has_token_prefix(low, p))
        || has_secret_kv(low)
        || has_url_userinfo(low)
}

/// Startup, loader, asset-prep, backup/restore, mod-discovery, and error/warning relevance filter for
/// `shroudforge/logs/shroudforge-client.log`.
fn sf_line_startup_relevant(low: &str) -> bool {
    const ALLOW: &[&str] = &[
        // severity / failures
        "[error]", "[warn]", "[warning]", "[fatal]", "error:", "warn:", "warning:", "fatal",
        "panic", "exception", "failed", "refused", "mismatch", "stale", "corrupt", "abort",
        "timeout", "timed out", "blocked", "access denied", "os error", "permission denied",
        // startup / loader / lifecycle
        "shroudforge", "bootstrap", "runtime", "version", "starting", "initialized", "initialised",
        "init", "shutdown", "exit", "entry", "hook", "loader", "winmm", "dbghelp", "dinput8",
        "kiln", "host", "pid",
        // game data / startup pass / backups / verify
        "asset", "pregame", "startup", "prepare", "preparing", "applied", "baseline", "backup",
        ".bak", "restore", "restoring", "recover", "recovery", "verify", "enshrouded.kfc", "kfc",
        "eml", "patch", "patching", "fingerprint", "profile", "game build", "build",
        // mod discovery / load
        "modloader", "loading mod", "loaded mod", "skipping mod", "skipped mod", "enabled mod",
        "discovered", "manifest", "mod.json", "extended.mod.json",
    ];
    ALLOW.iter().any(|k| low.contains(k))
}

fn sf_line_notable(low: &str) -> bool {
    const NOTABLE: &[&str] = &[
        "[error]", "[warn]", "[warning]", "[fatal]", "error:", "warn:", "warning:", "fatal",
        "panic", "failed", "refused", "mismatch", "stale", "corrupt", "timeout", "timed out",
        "backup", ".bak", "restore", "recover", "verify",
    ];
    NOTABLE.iter().any(|k| low.contains(k))
}

/// An error or a warning line of `shroudforge/logs/shroudforge-client.log`: ShroudForge's own `[E <time> UTC]` and
/// `[W <time> UTC]` (shroudforge_logging, also `[F …]`), or the older `[ERROR]`, `[WARN]`, `[WARNING]` and `[FATAL]`.
fn sf_line_issue(line: &str) -> bool {
    let b = line.trim_start().as_bytes();
    if b.len() >= 4 && b[0] == b'[' && matches!(b[1], b'E' | b'W' | b'F') && b[2] == b' ' && b[3].is_ascii_digit() {
        return true;
    }
    ["[ERROR]", "[WARN]", "[WARNING]", "[FATAL]"]
        .iter()
        .any(|p| b.get(..p.len()).is_some_and(|head| head.eq_ignore_ascii_case(p.as_bytes())))
}

/// The time of a line of `shroudforge/logs/shroudforge-client.log` (`[L YYYY-MM-DD HH:MM:SS,mmm UTC] [source] …`,
/// shroudforge_logging), in unix seconds; `None` for a line without one (an older format or a continued line).
fn sf_line_time(line: &str) -> Option<i64> {
    let b = line.trim_start().as_bytes();
    // [L YYYY-MM-DD HH:MM:SS
    // 0123456789012345678901
    let at = |i: usize, c: u8| b.get(i) == Some(&c);
    if !(at(0, b'[') && at(2, b' ') && at(7, b'-') && at(10, b'-') && at(13, b' ') && at(16, b':') && at(19, b':')) {
        return None;
    }
    // the time is UTC: "... UTC]" closes its bracket
    let close = b.iter().take(40).position(|&c| c == b']')?;
    if close < 26 || !b[..close].ends_with(b" UTC") {
        return None;
    }
    let num = |from: usize, n: usize| -> Option<i64> {
        let part = b.get(from..from + n)?;
        part.iter().all(u8::is_ascii_digit).then(|| part.iter().fold(0i64, |a, c| a * 10 + i64::from(c - b'0')))
    };
    let (y, mo, d, h, mi, s) = (num(3, 4)?, num(8, 2)?, num(11, 2)?, num(14, 2)?, num(17, 2)?, num(20, 2)?);
    if !(1..=12).contains(&mo) || !(1..=31).contains(&d) || h > 23 || mi > 59 || s > 60 {
        return None;
    }
    Some(crate::util::days_from_civil(y, mo as u32, d as u32) * 86_400 + h * 3_600 + mi * 60 + s)
}

/// When ShroudForge's runtime stopped, from Kiln's state file (`kiln/state/shroudforge.json`, kiln-shroudforge's
/// `finish("failed")`): its `failure.time` (0.2.0-dev.33.18 on), else the file's `updated` while it says `failed` with
/// the runtime `stopped` (that write is the stop's own in older Kiln: KR-4HAR's file, 19 Dec 2026).
fn sf_runtime_stopped_at(state: &serde_json::Value) -> Option<i64> {
    if jstr(state.get("mode")).as_deref() != Some("failed") {
        return None;
    }
    state.pointer("/failure/time").and_then(|v| v.as_i64()).or_else(|| {
        (jstr(state.get("runtime")).as_deref() == Some("stopped")).then(|| state.get("updated")?.as_i64()).flatten()
    })
}

/// [`sf_runtime_stopped_at`] of `<game>/kiln/state/shroudforge.json` (a regular file, never a link, at most 1 MB).
fn read_sf_stopped_at(game: &Path) -> Option<i64> {
    let path = rel(game, "kiln/state/shroudforge.json");
    let m = std::fs::symlink_metadata(&path).ok()?;
    if !m.is_file() || crate::quick::import_is_link(&m) || m.len() > 1024 * 1024 {
        return None;
    }
    sf_runtime_stopped_at(&serde_json::from_slice(&std::fs::read(&path).ok()?).ok()?)
}

/// Which lines each reason keeps: for each reason, the newest lines with it, a contiguous run of them, within its
/// own line and byte caps ([`SF_STARTUP_MAX_LINES`]/[`SF_STARTUP_MAX_BYTES`], [`SF_ISSUE_MAX_LINES`]/
/// [`SF_ISSUE_MAX_BYTES`], [`SF_STOP_MAX_LINES`]/[`SF_STOP_MAX_BYTES`]). A line stays when any of its reasons keeps it.
fn bound_sf_lines<S: AsRef<str>>(lines: &[(S, SfKeep)]) -> Vec<bool> {
    let mut keep = vec![false; lines.len()];
    let reasons: [(fn(SfKeep) -> bool, usize, usize); 3] = [
        (|k| k.startup, SF_STARTUP_MAX_LINES, SF_STARTUP_MAX_BYTES),
        (|k| k.issue, SF_ISSUE_MAX_LINES, SF_ISSUE_MAX_BYTES),
        (|k| k.stop, SF_STOP_MAX_LINES, SF_STOP_MAX_BYTES),
    ];
    for (has, max_lines, max_bytes) in reasons {
        let (mut n, mut bytes) = (0usize, 0usize);
        for (i, (line, why)) in lines.iter().enumerate().rev() {
            if !has(*why) {
                continue;
            }
            let add = line.as_ref().len() + 1;
            if n >= max_lines || bytes + add > max_bytes {
                break;
            }
            n += 1;
            bytes += add;
            keep[i] = true;
        }
    }
    keep
}

/// Distills complete lines of `shroudforge/logs/shroudforge-client.log` down to bounded evidence: drops
/// chat/credential/private chatter first, then keeps startup-relevant lines, errors and warnings from any time, and
/// the lines written around a stopped runtime (`stopped_at`, KR-4HAR: the runtime stopped mid-game and the report kept
/// none of its last lines), each reason within its own caps ([`bound_sf_lines`]).
fn distill_sf_client_log(raw: &str, truncated_read: bool, modified: Option<SystemTime>, stopped_at: Option<i64>) -> SfClientLog {
    let raw = raw.strip_prefix('\u{feff}').unwrap_or(raw);
    let mut candidates: Vec<(&str, SfKeep, Option<i64>)> = Vec::new();
    let mut omitted = 0usize;
    // a line without its own time (a message's later lines) is of the time of the line before it
    let mut time: Option<i64> = None;
    for line in raw.lines() {
        if line.trim().is_empty() {
            continue;
        }
        if let Some(t) = sf_line_time(line) {
            time = Some(t);
        }
        if line.len() > SF_STARTUP_LINE_MAX {
            omitted += 1;
            continue;
        }
        let low = line.to_ascii_lowercase();
        if sf_line_private(&low) {
            omitted += 1;
            continue;
        }
        let stop = stopped_at
            .zip(time)
            .is_some_and(|(at, t)| (at - SF_STOP_BEFORE_SECS..=at + SF_STOP_AFTER_SECS).contains(&t));
        candidates.push((line, SfKeep { startup: sf_line_startup_relevant(&low), issue: sf_line_issue(line), stop }, time));
    }
    // and at least the last SF_STOP_LAST_LINES lines written before the window closed, however long before the stop
    if let Some(at) = stopped_at {
        candidates
            .iter_mut()
            .rev()
            .filter(|(_, _, t)| t.is_some_and(|t| t <= at + SF_STOP_AFTER_SECS))
            .take(SF_STOP_LAST_LINES)
            .for_each(|(_, why, _)| why.stop = true);
    }
    let reasons: Vec<(&str, SfKeep)> = candidates
        .into_iter()
        .filter_map(|(line, why, _)| {
            if why.any() {
                Some((line, why))
            } else {
                omitted += 1;
                None
            }
        })
        .collect();
    let keep = bound_sf_lines(&reasons);
    let lines: Vec<(String, SfKeep)> =
        reasons.iter().zip(&keep).filter(|(_, k)| **k).map(|((l, why), _)| (l.to_string(), *why)).collect();
    let omitted = omitted + reasons.len() - lines.len();
    SfClientLog { lines, omitted, truncated_read, modified, stopped_at }
}

/// A distilled ShroudForge log, redacted and within its caps again ([`finalize_sf_client_log`]).
#[derive(Debug)]
struct SfLogBody {
    body: String,
    /// lines in `body`, and of them those kept for each reason (a line can count for more than one)
    kept: usize,
    startup: usize,
    issues: usize,
    stop: usize,
    omitted: usize,
    /// the newest error, warning or other notable line, else the last line
    notable: Option<String>,
}

/// Redacts a distilled ShroudForge log line by line and re-enforces each reason's caps after redaction expansion
/// ([`bound_sf_lines`]).
fn finalize_sf_client_log(sf: &SfClientLog, red: &Redactor) -> SfLogBody {
    let count = |f: fn(SfKeep) -> bool| sf.lines.iter().filter(|(_, why)| f(*why)).count();
    if red.players_overflow {
        let text: String = sf.lines.iter().map(|(l, _)| format!("{l}\n")).collect();
        let withheld = redact(&text, red);
        return SfLogBody {
            body: withheld.clone(),
            kept: sf.lines.len(),
            startup: count(|k| k.startup),
            issues: count(|k| k.issue),
            stop: count(|k| k.stop),
            omitted: sf.omitted,
            notable: Some(withheld),
        };
    }
    let redacted: Vec<(String, SfKeep)> = sf
        .lines
        .iter()
        .map(|(line, why)| (redact(line, red).replace(['\r', '\n'], " "), *why))
        .filter(|(line, _)| !line.trim().is_empty())
        .collect();
    let keep = bound_sf_lines(&redacted);
    let kept: Vec<&(String, SfKeep)> = redacted.iter().zip(&keep).filter(|(_, k)| **k).map(|(l, _)| l).collect();
    let mut body = String::new();
    for (line, _) in &kept {
        body.push_str(line);
        body.push('\n');
    }
    let notable = kept
        .iter()
        .rev()
        .find(|(l, _)| sf_line_issue(l) || sf_line_notable(&l.to_ascii_lowercase()))
        .or_else(|| kept.last())
        .map(|(l, _)| l.trim().to_string());
    let of = |f: fn(SfKeep) -> bool| kept.iter().filter(|(_, why)| f(*why)).count();
    SfLogBody {
        kept: kept.len(),
        startup: of(|k| k.startup),
        issues: of(|k| k.issue),
        stop: of(|k| k.stop),
        omitted: sf.omitted + sf.lines.len() - kept.len(),
        notable,
        body,
    }
}

/// `YYYY-MM-DD HH:MM:SS UTC` of a unix time, for the notes on a stopped runtime.
fn utc_time(t: i64) -> String {
    let s = t.rem_euclid(86_400);
    let (y, m, d) = crate::util::civil_from_days(t.div_euclid(86_400));
    format!("{y:04}-{m:02}-{d:02} {:02}:{:02}:{:02} UTC", s / 3_600, s / 60 % 60, s % 60)
}

/// Regular non-symlink file mtime (never follows symlinks or junctions).
fn regular_mtime(path: &Path) -> Option<SystemTime> {
    let m = std::fs::symlink_metadata(path).ok()?;
    (m.is_file() && !crate::quick::import_is_link(&m)).then(|| m.modified().ok()).flatten()
}

/// Reads bounded, filtered evidence from `<game>/shroudforge/logs/shroudforge-client.log` through one pinned,
/// non-following handle (refusing links and hard links): startup lines, errors and warnings, and the lines around a
/// stopped runtime ([`distill_sf_client_log`]). Returns `Ok(None)` when absent or when no line survives filtering.
fn read_sf_client_log(game: &Path) -> std::result::Result<Option<SfClientLog>, String> {
    use std::io::{Read, Seek, SeekFrom};
    let mut f = match open_sf_client_log(game) {
        Ok(f) => f,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e.to_string()),
    };
    let m = f.metadata().map_err(|e| e.to_string())?;
    if crate::quick::import_is_link(&m) || link_count(&f, &m) != Some(1) {
        return Err("a link or hard link, not followed".into());
    }
    if !m.is_file() {
        return Err("not a file".into());
    }
    let len = m.len();
    let start = len.saturating_sub(SF_CLIENT_LOG_SCAN_MAX);
    if start > 0 {
        f.seek(SeekFrom::Start(start)).map_err(|e| e.to_string())?;
    }
    let mut bytes = Vec::new();
    f.take(len - start).read_to_end(&mut bytes).map_err(|e| e.to_string())?;
    let raw = game_log_text(&bytes, start > 0);
    let distilled = distill_sf_client_log(&raw, start > 0, m.modified().ok(), read_sf_stopped_at(game));
    Ok((!distilled.lines.is_empty()).then_some(distilled))
}

/// The first `max` bytes of a file; (bytes, cut).
fn head(path: &Path, max: u64) -> std::result::Result<Option<(Vec<u8>, bool)>, String> {
    use std::io::Read;
    // as in `tail`: the file itself, never what a link points at (the zip is posted in public)
    match std::fs::symlink_metadata(path) {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e.to_string()),
        Ok(m) if crate::quick::import_is_link(&m) => return Err("a link, not followed".into()),
        Ok(m) if !m.is_file() => return Err("not a file".into()),
        Ok(_) => {}
    }
    let f = match std::fs::File::open(path) {
        Ok(f) => f,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e.to_string()),
    };
    let mut buf = Vec::new();
    f.take(max + 1).read_to_end(&mut buf).map_err(|e| e.to_string())?;
    let cut = buf.len() as u64 > max;
    buf.truncate(max as usize);
    Ok(Some((buf, cut)))
}

/// `<kind> <size> <modified> <path>` lines, `depth` levels below `root` (symlinks are listed, never followed).
fn listing(root: &Path, prefix: &str, depth: usize, out: &mut Vec<String>, skip: &dyn Fn(&str) -> bool) {
    listing_max(root, prefix, depth, LIST_MAX, out, skip);
}

/// [`listing`] that stops at `max` lines (and says so in one more).
fn listing_max(root: &Path, prefix: &str, depth: usize, max: usize, out: &mut Vec<String>, skip: &dyn Fn(&str) -> bool) {
    let Ok(rd) = std::fs::read_dir(root) else { return };
    let mut entries: Vec<_> = rd.flatten().collect();
    entries.sort_by_key(|e| e.file_name());
    for e in entries {
        if out.len() >= max {
            out.push(format!("... (cut at {max} lines)"));
            return;
        }
        let name = e.file_name().to_string_lossy().into_owned();
        let path = if prefix.is_empty() { name.clone() } else { format!("{prefix}/{name}") };
        if skip(&path) {
            continue;
        }
        let Ok(md) = std::fs::symlink_metadata(e.path()) else {
            out.push(format!("?  -  -  {path}"));
            continue;
        };
        let when = md.modified().map(|t| crate::util::fmt_utc(t)).unwrap_or_else(|_| "-".into());
        let (k, size) = if md.file_type().is_symlink() {
            ("l", "-".to_string())
        } else if md.is_dir() {
            ("d", "-".to_string())
        } else {
            ("f", md.len().to_string())
        };
        out.push(format!("{k}  {size:>10}  {when}  {path}{}", if k == "d" { "/" } else { "" }));
        if k == "d" && depth > 1 {
            listing_max(&e.path(), &path, depth - 1, max, out, skip);
            if out.last().is_some_and(|l| l.starts_with("... (cut")) {
                return;
            }
        }
    }
}

/// (0.2.0-dev.33.15, KR-GDZD/KR-9ADC) The listing of ShroudForge's folder in the game folder ([`shroudforge_folder`]).
pub const SF_FOLDER_LISTING: &str = "listings/shroudforge-folder.txt";
/// Lines of [`SF_FOLDER_LISTING`] at most (its top level only).
pub const SF_FOLDER_LIST_MAX: usize = 200;
/// Lines of it summary.txt shows; the rest are in the listing.
pub const SF_FOLDER_SUMMARY_MAX: usize = 16;

/// (0.2.0-dev.33.15, KR-GDZD/KR-9ADC) ShroudForge's folder in the game folder, `<game>/shroudforge/` (found as Windows finds
/// it: another case of its name too): its top level as [`listing`]'s `<kind> <size> <modified> <name>` lines, names from
/// the game folder down, never a file's contents, at most [`SF_FOLDER_LIST_MAX`] lines. A standalone ShroudForge's files
/// left there beside Kiln's own (`shroudforge-runtime.dll`, `shroudforge-updater.exe`, `version.json`, `config/`,
/// `backups/` ...) decide what ShroudForge does after a game update, and no report showed them: a leftover
/// `shroudforge-runtime.dll` without its Updater kept every startup pass failing ("ShroudForge Updater is unavailable").
/// None when there is no such folder. A link in its place is one line and is not followed, nor is a link inside it.
fn shroudforge_folder(game: &Path) -> Option<Vec<String>> {
    let dir = crate::sf_paths::ci_child(game, "shroudforge");
    let asked = dir.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_else(|| "shroudforge".into());
    // the folder's name as the game folder holds it: where the file system ignores case (Windows, and macOS by default)
    // ci_child keeps the name it was asked for, which listed a `ShroudForge` folder as `shroudforge/`. An exact match
    // comes first, so a case-sensitive file system keeps the name ci_child found.
    let name = {
        let names: Vec<String> =
            std::fs::read_dir(game).into_iter().flatten().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect();
        names.iter().find(|n| **n == asked).or_else(|| names.iter().find(|n| n.to_lowercase() == asked.to_lowercase()))
            .cloned().unwrap_or(asked)
    };
    let md = match std::fs::symlink_metadata(&dir) {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return None,
        Err(e) => return Some(vec![format!("?  {:>10}  -  {name}/ (could not be read: {e})", "-")]),
        Ok(m) => m,
    };
    let when = md.modified().map(crate::util::fmt_utc).unwrap_or_else(|_| "-".into());
    if crate::quick::import_is_link(&md) {
        return Some(vec![format!("l  {:>10}  {when}  {name} (a link, not followed)", "-")]);
    }
    if !md.is_dir() {
        return Some(vec![format!("f  {:>10}  {when}  {name} (a file, not a folder)", md.len())]);
    }
    let mut lines = Vec::new();
    listing_max(&dir, &name, 1, SF_FOLDER_LIST_MAX, &mut lines, &|_| false);
    if lines.is_empty() {
        lines.push(format!("d  {:>10}  {when}  {name}/ (empty)", "-"));
    }
    Some(lines)
}

/// (support-report-gfx) A file name that matters for upscalers: NVIDIA's nvapi64.dll, fakenvapi's two files, nvngx.dll (the
/// DLSS loader another tool left; the game's own `nvngx_dlss.dll` is not one), the backups other tools make of the
/// DLLs they replace: `*.dll.b` (Decky Framegen's `fgmod.sh`), `*.orig.dll`, and (0.2.0-dev.33.1) every name Kiln's graphics
/// tools step aside for in the game folder's top level (`game::graphics_step_aside`: the FidelityFX and XeSS DLLs of
/// [`crate::game::UPSCALER_FILES`], the game's own libxess.dll included, `sl.interposer.dll`, `EnshroudedVKFG.ini`,
/// `dlsstweaks.ini`), so a report shows what made Kiln's upscaler step aside. Names match in any case.
fn is_upscaler_file(name: &str) -> bool {
    let low = name.to_ascii_lowercase();
    ["nvapi64.dll", "fakenvapi.dll", "fakenvapi.ini", "nvngx.dll", "_nvngx.dll", "sl.interposer.dll", "enshroudedvkfg.ini", "dlsstweaks.ini"]
        .contains(&low.as_str())
        || crate::game::UPSCALER_FILES.contains(&low.as_str())
        || low.ends_with(".dll.b")
        || low.ends_with(".orig.dll")
}

/// The files of the game folder's top level that [`is_upscaler_file`] names, as `<type> <size> <modified> <name>` lines
/// ([`listing`]'s form: names, sizes and times, never contents), the first [`UPSCALER_FILES_MAX`] by name, and how many
/// more there are. A folder of such a name is none; a link is listed, never followed.
fn upscaler_files(game: &Path) -> (Vec<String>, usize) {
    let mut found: Vec<(String, std::fs::Metadata)> = std::fs::read_dir(game)
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|e| {
            let name = e.file_name().to_string_lossy().into_owned();
            // the name first: no stat of every other file of the game folder
            if !is_upscaler_file(&name) {
                return None;
            }
            let md = std::fs::symlink_metadata(e.path()).ok()?;
            (md.is_file() || md.file_type().is_symlink()).then_some((name, md))
        })
        .collect();
    found.sort_by(|a, b| a.0.cmp(&b.0));
    let more = found.len().saturating_sub(UPSCALER_FILES_MAX);
    let lines = found
        .into_iter()
        .take(UPSCALER_FILES_MAX)
        .map(|(name, md)| {
            let when = md.modified().map(crate::util::fmt_utc).unwrap_or_else(|_| "-".into());
            let (kind, size) = if md.file_type().is_symlink() { ("l", "-".to_string()) } else { ("f", md.len().to_string()) };
            format!("{kind}  {size:>10}  {when}  {name}")
        })
        .collect();
    (lines, more)
}

/// What a proxy DLL is, for a person: `Kiln 0.2.0-dev.21`, `EML (Enshrouded Mod Loader) (text eml_log_file_path)`.
fn proxy_text(c: &ProxyClass) -> String {
    let name = match c.kind {
        ProxyKind::None => return "missing".into(),
        ProxyKind::Unknown if c.detail.as_deref() == Some(crate::pe::STEAMWORKS_DETAIL) => return format!("Steam's own Steamworks DLL{}",
            c.size.map(|n| format!(", {}", crate::util::human_size(n))).unwrap_or_default()),
        ProxyKind::Unknown => "an unknown DLL".to_string(),
        ProxyKind::NotDll => "not a 64-bit DLL".to_string(),
        k => crate::engines::Engine::of_proxy(k).map(|e| e.name().to_string()).unwrap_or_else(|| format!("{k:?}")),
    };
    let mut s = name;
    if let Some(v) = &c.version {
        let _ = write!(s, " {v}");
    }
    if let Some(n) = c.size {
        let _ = write!(s, ", {}", crate::util::human_size(n));
    }
    if let Some(d) = c.detail.as_deref().filter(|_| c.kind != ProxyKind::Kiln) {
        let _ = write!(s, " ({d})");
    }
    s
}

/// An engine's name without its explanation: `EML`, `Ember`.
fn short_name(e: crate::engines::Engine) -> &'static str {
    let n = e.name();
    n.split(" (").next().unwrap_or(n)
}

pub(crate) fn kind_name(k: ModKind) -> &'static str {
    match k.engine() {
        Some(e) => short_name(e),
        None => match k {
            ModKind::Kiln => "Kiln",
            ModKind::Native => "native",
            _ => "plugin",
        },
    }
}

// ---------------------------------------------------------------- engine state files

type Obj = serde_json::Map<String, serde_json::Value>;

fn jstr(v: Option<&serde_json::Value>) -> Option<String> {
    match v? {
        serde_json::Value::String(s) if !s.is_empty() => Some(s.clone()),
        serde_json::Value::Number(n) => Some(n.to_string()),
        _ => None,
    }
}

/// The state word of an engine plugin's state file (the launcher's `headline` in components/EngineStatus.tsx).
pub fn engine_headline(state: &serde_json::Value) -> Option<String> {
    let o = state.as_object()?;
    if let Some(w) = jstr(o.get("status")).or_else(|| jstr(o.get("phase"))).or_else(|| jstr(o.get("mode"))).or_else(|| jstr(o.get("state"))) {
        return Some(w);
    }
    if o.get("steppedAside").and_then(|v| v.as_bool()) == Some(true) {
        return Some("stepped aside".into());
    }
    if o.get("abi").is_some_and(|a| a.is_null()) {
        return Some("waiting for Ember's ABI".into());
    }
    o.get("started").and_then(|v| v.as_bool()).map(|s| if s { "running" } else { "idle" }.to_string())
}

/// (id, state, reason) of each mod in a state file (the launcher's `modLines`).
pub fn engine_mod_lines(state: &serde_json::Value) -> Vec<(String, Option<String>, Option<String>)> {
    let Some(mods) = state.get("mods").and_then(|m| m.as_array()) else { return Vec::new() };
    mods.iter()
        .filter_map(|m| m.as_object())
        .map(|m: &Obj| {
            let id = jstr(m.get("id")).or_else(|| jstr(m.get("name"))).or_else(|| jstr(m.get("folder"))).unwrap_or_else(|| "?".into());
            let state = jstr(m.get("state")).or_else(|| jstr(m.get("status"))).or_else(|| jstr(m.get("action")))
                .or_else(|| m.get("active").and_then(|a| a.as_bool()).map(|a| if a { "active" } else { "off" }.to_string()));
            let reason = jstr(m.get("reason")).or_else(|| jstr(m.get("detail"))).or_else(|| jstr(m.get("error"))).or_else(|| jstr(m.get("note")));
            (id, state, reason)
        })
        .collect()
}

/// An engine plugin's `own-loader` reason for a mod the profile has off that ran from a folder or file of the player's own,
/// which Kiln never writes into: kiln-eml's "… although it is off in the profile: it is your own folder …", the compat
/// loaders' "runs (your own folder …; …) although it is off in the profile: …" (compat-aside-truth, own_off.h). Kiln's copy
/// ("runs (Kiln's copy … is still there; …)") is not: the next Play takes it out.
fn ran_off_from_own(reason: &str) -> bool {
    let Some((head, tail)) = reason.split_once(" although it is off in the profile: ") else { return false };
    tail.starts_with("it is your own folder ") || head.starts_with("runs (your own folder ") || head.starts_with("runs (your own file ")
}

/// The plugin stood aside for the engine's own loader (EML `aside`, ShroudForge `self-hosted`, `steppedAside`).
pub(crate) fn stood_aside(state: &serde_json::Value) -> bool {
    state.get("steppedAside").and_then(|v| v.as_bool()) == Some(true)
        || engine_headline(state).is_some_and(|w| {
            let w = w.to_ascii_lowercase();
            w.contains("aside") || w == "self-hosted"
        })
}

/// When the last start began (Unix ms): boot.json's `bootStarted`, else `started`, else `written` less `bootMs` (an older
/// Kiln's, which wrote neither). None without any of them: `written` alone is not the start, as the engine plugins write
/// their files before boot.json (`start_failures::Run`), and taking it would call those files an earlier start's.
fn boot_start_ms(b: &crate::state::BootJson) -> Option<i64> {
    let secs = |t: &Option<String>| t.as_deref().and_then(crate::util::parse_rfc3339).map(|s| s.saturating_mul(1000));
    secs(&b.boot_started).or_else(|| secs(&b.started)).or_else(|| {
        let ms = b.boot_ms.filter(|m| m.is_finite() && *m >= 0.0)? as i64;
        crate::util::parse_rfc3339(&b.written).map(|w| w.saturating_mul(1000).saturating_sub(ms))
    })
}

/// When an engine plugin's state file was written (Unix ms) if that is before the last start began (2 s of slack, as
/// `start_failures::Run`): an earlier start's file, which says nothing about the last one. kiln#201: kiln-shroudtopia's, from
/// a start with Shroudtopia's loader, read as "stood aside at the last start" in a start with no Shroudtopia mod, where the
/// plugin stayed idle and wrote none. A file that names the last start's pid, or gives no time, is taken as the last start's.
fn written_before_start(st: &serde_json::Value, start_ms: Option<i64>, boot_pid: Option<u64>) -> Option<i64> {
    if boot_pid.is_some() && st.get("pid").and_then(|v| v.as_u64()) == boot_pid {
        return None;
    }
    let at = crate::start_failures::engine_written_ms(st)?;
    (at < start_ms?.saturating_sub(2000)).then_some(at)
}

/// KR-EXKR: the profile check runs before ShroudForge writes its own startup record. Only the
/// mods the plugin actually skipped are affected. An installation receipt can postdate that boot.
fn sf_profile_missing(st: &serde_json::Value, log: Option<&crate::logs::BootState>,
                      boot: Option<&crate::state::BootJson>, receipt: Option<&InstallReceipt>) -> Option<(Level, String)> {
    if st.get("mode")?.as_str()? != "off" || st.pointer("/gameProfile/exact")?.as_bool()? {
        return None;
    }
    let pid = st.get("pid")?.as_u64().filter(|&p| p != 0)?;
    let logged_pid = log.and_then(|l| l.pid);
    if u64::from(logged_pid.or_else(|| boot.map(|b| b.pid))?) != pid {
        return None;
    }
    let boot = boot.filter(|b| u64::from(b.pid) == pid);
    // Wine reuses process ids. Keep the time check even with a matching pid.
    if written_before_start(st, boot.and_then(boot_start_ms), None).is_some() {
        return None;
    }
    let mut skipped = st.get("mods")?.as_array()?.iter()
        .filter(|m| m.get("state").and_then(|v| v.as_str()) == Some("skipped"))
        .filter_map(|m| m.get("id")?.as_str().filter(|s| !s.trim().is_empty()));
    let mut names = skipped.by_ref().take(5).collect::<Vec<_>>().join(", ");
    if names.is_empty() { return None; }
    let more = skipped.count();
    if more > 0 { let _ = write!(names, " and {more} more"); }

    let ran = log.filter(|l| l.pid.is_some()).and_then(|l| l.kiln.as_deref()).or_else(|| boot.map(|b| b.kiln.as_str()))?;
    let msg = format!("At the last start, Kiln {ran} skipped {names} because ShroudForge had no matching profile for that game build.");
    if let Some(r) = receipt {
        let installed = r.runtime.version.as_str();
        // boot.json omits the build metadata that kiln.log and the receipt can include.
        let changed = if ran.contains('+') && installed.contains('+') { ran != installed }
                      else { ran.split('+').next() != installed.split('+').next() };
        let installed_at = crate::util::parse_rfc3339(r.updated.as_deref().unwrap_or(&r.installed));
        let recorded_at = crate::start_failures::engine_written_ms(st).or_else(|| boot.and_then(boot_start_ms));
        if changed || installed_at.zip(recorded_at).is_some_and(|(at, recorded)| at.saturating_mul(1000) > recorded) {
            return Some((Level::Warning, format!(
                "{msg} The game folder now has Kiln {installed}. Restart the game or server and try again. If the mods still fail, create a new report after that start."
            )));
        }
    }
    Some((Level::Problem, format!("{msg} Check for a Kiln update for this game build.")))
}

/// kiln-eml stood aside for ShroudForge, not for EML's own loader (docs/kiln/eml.md, "ShroudForge asset mods and EML mods
/// together"): ShroudForge is the one writer of the game data in such a start and runs the EML packages that are switched
/// on in its mods folder. kiln-eml's `aside` is the reason Kiln's ShroudForge plugin gives it when it takes the start's
/// data writer (it starts with the engine's name; the reason for EML's own loader names the loader's DLL), so kiln-eml's
/// own file says whom it stood aside for. Whether that file is of the last start is its pid's to say: the pid of
/// kiln/state/shroudforge.json when that says `hosted` and is of the last start (`sf_hosted_pid`), or the last start's
/// own (`last_pid`: kiln.log's last boot, else boot.json). A player's report of 13 Nov 2026 read "EML's own loader runs
/// in the game" in a start that had no such loader; KR-YNQZ (26 Nov) again, written before ShroudForge's state file.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum EmlHandoff {
    /// In the last start; `kiln_hosted`: no ShroudForge state of that start says another mode than `hosted`.
    LastStart { kiln_hosted: bool },
    /// In the start the file is of (`pid`), which is not known to be the last start.
    OtherStart { pid: Option<u64> },
}

/// The EML packs kiln-eml's file says run under ShroudForge (`own-loader` rows: "runs under ShroudForge ...").
fn handed_packs(state: &serde_json::Value) -> usize {
    engine_mod_lines(state).iter().filter(|(_, st, _)| st.as_deref() == Some("own-loader")).count()
}

fn eml_handoff(kind: ModKind, state: &serde_json::Value, sf: Option<(u64, &str)>, sf_hosted_pid: Option<u64>,
               last_pid: Option<u64>) -> Option<EmlHandoff> {
    if kind != ModKind::Eml || !jstr(state.get("aside")).is_some_and(|a| a.starts_with("ShroudForge ")) { return None; }
    let pid = state.get("pid").and_then(|v| v.as_u64());
    if pid.is_none() || (pid != sf_hosted_pid && pid != last_pid) { return Some(EmlHandoff::OtherStart { pid }); }
    let kiln_hosted = !sf.is_some_and(|(p, mode)| Some(p) == pid && mode != "hosted");
    Some(EmlHandoff::LastStart { kiln_hosted })
}

/// kiln-emf stood aside because EMF's own loader or core runs in the game (kiln-emf's `steppedAsideReason`, plugin.cpp
/// emf_in_process): the reason, for the finding. EMF then runs the EMF mods of emf\mods itself.
fn emf_runs_its_own(kind: ModKind, state: &serde_json::Value) -> Option<String> {
    if kind != ModKind::Emf { return None; }
    jstr(state.get("steppedAsideReason")).filter(|r| r.starts_with("EMF's loader is loaded") || r.starts_with("EMF's core is loaded"))
}

pub(crate) fn failed_word(w: &str) -> bool {
    let w = w.to_ascii_lowercase();
    w.contains("fail") || w.contains("error") || w.contains("refus")
}

/// Reason `kiln/state/mods.json` is stale from an earlier run, or `None` when it belongs to the last boot.
/// Prefers `bootId` comparison with `boot.json`; falls back to CLR failure, safe idle, pid, and start timestamp for older files.
fn mods_stale_reason(
    m: &crate::state::ModsJson,
    boot: Option<&crate::state::BootJson>,
    log_boot: Option<&crate::logs::BootState>,
    clr_failed: bool,
) -> Option<String> {
    let log_pid = log_boot.and_then(|s| s.pid).map(u64::from);
    let boot_pid = boot.map(|b| u64::from(b.pid));
    let last_pid = log_pid.or(boot_pid);
    let boot_matches_log = log_pid.is_none() || boot_pid == log_pid;
    if clr_failed {
        return Some(match m.boot_id.as_deref() {
            Some(m_id) => format!("the .NET host failed at the last start (mods.json is from bootId {m_id})"),
            None => "the .NET host failed at the last start (mods.json has no bootId)".into(),
        });
    }
    if boot_matches_log && let Some(b) = boot {
        if b.safe_idle.is_some() {
            return Some("Kiln stayed idle at the last start and did not start .NET".into());
        }
        if let (Some(b_id), Some(m_id)) = (b.boot_id.as_deref(), m.boot_id.as_deref()) {
            return (b_id != m_id).then(|| format!("bootId {m_id} != last start's {b_id}"));
        }
    }
    if let Some(p) = last_pid
        && u64::from(m.pid) != p
    {
        return Some(format!("written by pid {}, last start was pid {p}", m.pid));
    }
    if boot_matches_log && let Some(b) = boot
        && let (Some(w), Some(start_ms)) = (crate::util::parse_rfc3339(&m.written), boot_start_ms(b))
        && w.saturating_mul(1000) < start_ms.saturating_sub(2000)
    {
        return Some(format!("written at {}, before the last start began", m.written));
    }
    None
}

fn menu_key_name_is_insert(key: &str) -> bool {
    let low = key.trim().to_ascii_lowercase();
    if matches!(
        low.as_str(),
        "" | "none" | "insert" | "wheelup" | "wheeldown" | "wheelleft" | "wheelright"
    ) || low.starts_with("pad:")
    {
        return true;
    }
    low.strip_prefix("key")
        .is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()) && n.parse::<u32>() == Ok(45))
}

/// True unless `<config>/keybinds.json` explicitly binds `"kiln.menu"` away from `Insert`.
fn kiln_menu_key_is_insert(
    game: &Path,
    dirs: Option<&DataDirs>,
    profile: Option<&ProfileFile>,
    boot: Option<&crate::state::BootJson>,
    install: Option<&crate::game::GameInstall>,
) -> bool {
    let mut paths = Vec::new();
    if let (Some(d), Some(p)) = (dirs, profile) {
        paths.push(d.profile(&p.id).join("config/keybinds.json"));
        paths.push(game.join("kiln/profiles").join(&p.id).join("config/keybinds.json"));
    }
    if let (Some(b), Some(i)) = (boot, install)
        && let Some(cfg) = b.paths.config.as_deref()
        && let Ok(host) = crate::winpath::to_host(cfg, i)
    {
        paths.push(host.join("keybinds.json"));
    }
    paths.push(game.join(crate::paths::game::CONFIG).join("keybinds.json"));
    for p in paths {
        if let Ok(meta) = std::fs::metadata(&p)
            && meta.is_file()
        {
            if meta.len() <= 1024 * 1024
                && let Ok(text) = std::fs::read_to_string(&p)
                && let Ok(v) = crate::jsonc::parse(&text)
                && let Some(key) = v.pointer("/bindings/kiln.menu").and_then(|k| k.as_str())
            {
                return menu_key_name_is_insert(key);
            }
            return true;
        }
    }
    true
}

// ---------------------------------------------------------------- mods in the game folder

/// The game's `kiln/profile.json` as a launcher profile, for [`crate::found::scan`]: the same lists and the same
/// `dropins`, so the report judges the game folder by what the game reads, with the rules of the launcher's Game folder
/// panel.
pub fn profile_view(file: &ProfileFile) -> crate::profile::Profile {
    use crate::profile::ProfileMod;
    let mut mods = crate::profile::ProfileMods::default();
    for kind in ModKind::ALL {
        let list: Vec<ProfileMod> = match file.mods.folders(kind) {
            Some(l) => l.iter().map(|m| ProfileMod {
                id: m.id.clone(), version: m.version.clone().unwrap_or_default(), hash: m.hash.clone().unwrap_or_default(), enabled: m.enabled,
            }).collect(),
            None => file.mods.plugin.iter().map(|m| ProfileMod {
                id: m.id.clone().unwrap_or_else(|| {
                    let name = m.path.rsplit(['/', '\\']).next().unwrap_or_default();
                    name.strip_suffix(".dll").or_else(|| name.strip_suffix(".DLL")).unwrap_or(name).to_string()
                }),
                version: m.version.clone().unwrap_or_default(), hash: m.hash.clone().unwrap_or_default(), enabled: m.enabled,
            }).collect(),
        };
        *mods.list_mut(kind) = list;
    }
    let dropins = match &file.dropins {
        Dropins::All(true) => ModKind::ALL.to_vec(),
        Dropins::All(false) => Vec::new(),
        Dropins::Kinds(l) => l.clone(),
    };
    crate::profile::Profile {
        format: 1,
        id: file.id.clone(),
        name: file.name.clone().unwrap_or_else(|| file.id.clone()),
        created: String::new(),
        updated: String::new(),
        generation: file.generation,
        notes: String::new(),
        mods,
        dropins,
        dropins_engines: true,
        data_dir: Default::default(),
        server: file.server.clone(),
        late: Vec::new(),
        mod_sets: Vec::new(),
        isolated_saves: false,
        companion_opt_outs: Vec::new(),
    }
}

// ---------------------------------------------------------------- the report

struct Ctx<'a> {
    game: Option<&'a Path>,
    red: &'a Redactor,
    exclude: &'a [String],
    files: Vec<(String, Vec<u8>)>,
    left_out: Vec<(String, Vec<u8>)>,
    total: usize,
    errors: Vec<String>,
    findings: Vec<Finding>,
}

// Only a verified mods[i].library can be copied to the support attachment. JSON
// keys may be escaped, and an unrecognized parent may itself contain a library.
fn filter_library_state(state: &mut serde_json::Value) {
    crate::library_state::filter_mods_state(state);
}

impl Ctx<'_> {
    fn err(&mut self, what: &str, why: impl std::fmt::Display) {
        self.errors.push(redact(&format!("{what}: {why}"), self.red));
    }

    fn find(&mut self, id: &str, level: Level, text: impl Into<String>) {
        self.findings.push(Finding { id: id.into(), level, text: redact(&text.into(), self.red) });
    }

    /// Adds a text file (redacted); cut to what is left of [`TOTAL_MAX`], keeping the head.
    fn add_text(&mut self, name: &str, text: &str, note: Option<&str>) {
        self.add_text_with(name, text, note, false);
    }

    /// Adds a log/jsonl text file (redacted); if [`TOTAL_MAX`] is reached, keeps the newest tail aligned to a line boundary.
    fn add_log_text(&mut self, name: &str, text: &str, note: Option<&str>) {
        self.add_text_with(name, text, note, true);
    }

    fn add_text_with(&mut self, name: &str, text: &str, note: Option<&str>, keep_tail: bool) {
        let body = redact(text, self.red);
        self.add_redacted(name, body, note, keep_tail);
    }

    /// Adds a text [`redact`] already went through; cut to what is left of [`TOTAL_MAX`] and to [`ENTRY_MAX`].
    fn add_redacted(&mut self, name: &str, body: String, note: Option<&str>, keep_tail: bool) {
        let mut t = match note {
            Some(n) => format!("{n}\n{body}"),
            None => body.clone(),
        };
        // left out by the player: described, never in the zip, and takes nothing of TOTAL_MAX
        if excludable(name) && self.exclude.iter().any(|e| e == name || e == EXCLUDE_OTHER_MODS) {
            self.left_out.push((name.to_string(), t.into_bytes()));
            return;
        }
        // the relay refuses a zip of more than 300 entries; summary.txt and report.json are two of FILES_MAX
        if self.files.len() + 2 >= FILES_MAX {
            self.err(name, format!("left out, a report holds at most {FILES_MAX} files"));
            return;
        }
        let room = TOTAL_MAX.saturating_sub(self.total);
        let left = room.min(ENTRY_MAX);
        if t.len() > left {
            if keep_tail {
                t = tail_truncate(&body, left);
            } else {
                const NOTE: &str = "\n... (the report's size limit cut this file)\n";
                let mut cut = left.saturating_sub(NOTE.len());
                while cut > 0 && !t.is_char_boundary(cut) {
                    cut -= 1;
                }
                t.truncate(cut);
                if left >= NOTE.len() {
                    t.push_str(NOTE);
                }
            }
            self.errors.push(if left < room {
                format!("{name}: cut to {}, the largest file a report holds", crate::util::human_size(ENTRY_MAX as u64))
            } else {
                format!("{name}: cut, the report reached its size limit")
            });
        }
        self.total += t.len();
        self.files.push((name.to_string(), t.into_bytes()));
    }

    /// Adds an already-read tail result as `name`, returning its text when present.
    fn add_tail_result(&mut self, name: &str, read: &std::result::Result<Option<(String, bool)>, String>, max: u64) -> Option<String> {
        match read {
            Ok(Some((text, cut))) => {
                let note = cut.then(|| format!("... (older lines left out: the last {} only)", crate::util::human_size(max)));
                self.add_log_text(name, text, note.as_deref());
                Some(text.clone())
            }
            Ok(None) => None,
            Err(e) => {
                self.err(name, format!("could not read: {e}"));
                None
            }
        }
    }

    /// A game file's tail (logs).
    fn add_tail(&mut self, r: &str, max: u64) -> Option<String> {
        let game = self.game?;
        let read = tail(&rel(game, r), max);
        self.add_tail_result(&format!("game/{r}"), &read, max)
    }

    /// A file's tail by its own path (a Greeneye mod's log in its folder, which may be in the launcher's Library).
    fn add_tail_at(&mut self, name: &str, p: &Path, max: u64) {
        let read = tail(p, max);
        let _ = self.add_tail_result(name, &read, max);
    }

    /// The game's own log ([`GAME_LOGS`]): included whole up to [`GAME_LOG_MAX`], else first [`GAME_LOG_CAP_HEAD`] and
    /// last [`GAME_LOG_CAP_TAIL`] bytes with a middle omission marker, redacted as every file, and then within
    /// [`ENTRY_MAX`] still with its first lines and its end ([`fit_game_log`]); within what is left of [`TOTAL_MAX`] the
    /// same way, when that is less (summary.txt names it).
    fn add_game_log(&mut self, log: &GameLog) {
        match &log.content {
            Ok(Some(t)) => {
                let path = format!("game/{}", log.name);
                if self.red.players_overflow {
                    // every text is withheld alike
                    self.add_log_text(&path, &t.text, None);
                    return;
                }
                let marker = format!(
                    "... (middle lines left out: log exceeded {}; first {} and last {} kept)\n",
                    crate::util::human_size(GAME_LOG_MAX),
                    crate::util::human_size(GAME_LOG_CAP_HEAD),
                    crate::util::human_size(GAME_LOG_CAP_TAIL),
                );
                // head and tail are redacted apart (both whole lines): the marker between them is no part of the log
                let (head, tail) = if t.truncated {
                    (redact(&t.report_head, self.red), Some(redact(&t.report_tail, self.red)))
                } else {
                    (redact(&t.text, self.red), None)
                };
                let mut body = fit_game_log(&head, tail.as_deref(), &marker, ENTRY_MAX);
                // (owner 12-10) where the budget ends first, its middle goes as well, never its first lines
                const BUDGET_MARKER: &str = "... (middle lines left out: the report's size limit; its first and last lines kept)\n";
                let room = TOTAL_MAX.saturating_sub(self.total);
                if body.len() > room && room > BUDGET_MARKER.len() {
                    body = fit_game_log(&head, tail.as_deref(), BUDGET_MARKER, room);
                    self.err(&path, "middle lines left out, the report reached its size limit");
                }
                self.add_redacted(&path, body, None, true);
            }
            Ok(None) => {}
            Err(e) => self.err(&format!("game/{}", log.name), format!("could not read: {e}")),
        }
    }

    /// (support-report-gfx) The client's startup graphics lines ([`startup_graphics`]) as [`STARTUP_GRAPHICS_FILE`], with a
    /// first line that says what they are and what was left out; redacted as every file. No file without such a line.
    fn add_startup_graphics(&mut self, log: &GameLog) {
        let Ok(Some(t)) = &log.content else { return };
        let g = startup_graphics(&t.head);
        if g.kept == 0 {
            return;
        }
        let mut left = format!("{} lines of the lists of extensions, features and memory", g.chatter);
        if g.over > 0 {
            let _ = write!(left, ", {} more lines over the limit", g.over);
        }
        let note = format!(
            "The game's startup graphics lines: the first {} [graphics], [render] and [vulkan] lines of {} (read from its first {}; {left} left out). \
             The game's log is in game/{}.",
            g.kept, log.name, crate::util::human_size(GAME_LOG_HEAD_MAX), log.name);
        self.add_text(STARTUP_GRAPHICS_FILE, &g.text, Some(&note));
    }

    /// A JSON or INI game file, redacted (JSON field by field when it parses).
    fn add_file(&mut self, r: &str) {
        let Some(game) = self.game else { return };
        self.add_path(&format!("game/{r}"), &rel(game, r));
    }

    fn add_path(&mut self, name: &str, p: &Path) {
        match head(p, FILE_MAX) {
            Ok(None) => {}
            Err(e) => self.err(name, format!("could not read: {e}")),
            Ok(Some((bytes, cut))) => {
                let text = String::from_utf8_lossy(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes)).replace('\r', "");
                let json = name.ends_with(".json");
                let parsed = (json && !cut).then(|| serde_json::from_str::<serde_json::Value>(&text).ok()).flatten();
                let body = match parsed {
                    Some(mut v) => {
                        if name == "game/kiln/state/mods.json" { filter_library_state(&mut v); }
                        redact_json(&mut v);
                        serde_json::to_string_pretty(&v).unwrap_or_default()
                    }
                    None if name == "game/kiln/state/mods.json" =>
                        "Incomplete managed state omitted.".to_string(),
                    None if json => redact_json_lines(&text),
                    None => text,
                };
                let note = if cut { Some(format!("... (only the first {} of this file)", crate::util::human_size(FILE_MAX))) } else { None };
                self.add_text(name, &body, note.as_deref());
            }
        }
    }
}

/// Reads everything a support report holds. Never fails: a section that cannot be read is named in `errors` (and in
/// summary.txt) and the rest is still there.
pub fn build(input: &ReportInput) -> Report {
    let now = SystemTime::now();
    let (roots, roots_incomplete) = match &input.roots {
        Some(r) => (r.clone(), input.roots_incomplete),
        None => match crate::steam::roots() {
            Ok(r) => (r, input.roots_incomplete),
            Err(_) => (Vec::new(), true),
        },
    };
    let mut red = input.redactor.clone().unwrap_or_else(|| Redactor::current(&roots));
    let dirs = input.dirs.clone().or_else(|| DataDirs::locate().ok());
    let install: Option<GameInstall> = input.install.clone().or_else(|| {
        let d = input.game_dir.as_ref()?;
        let data_root = dirs.as_ref().map(|d| d.root.clone()).unwrap_or_default();
        crate::game::inspect_with(d, &roots, &data_root).ok()
    });
    let game_dir: Option<PathBuf> = install.as_ref().map(|i| i.path.clone()).or_else(|| input.game_dir.clone());
    // Read once: names, attachments and findings must describe the same bytes even while the game appends or rotates.
    let game_logs = game_dir.as_deref().map(|g| GAME_LOGS.map(|name| GameLog { name, content: read_game_log(g, name) }));
    let kiln_log_read = game_dir.as_deref().map(|g| tail(&rel(g, "kiln/logs/kiln.log"), KILN_LOG_MAX));
    let kiln_prev_log_read = game_dir.as_deref().map(|g| tail(&rel(g, KILN_PREV_LOG), KILN_PREV_LOG_MAX));
    let shroudlink_log_read = game_dir.as_deref().map(|g| tail(&rel(g, "shroudlink.log"), SMALL_LOG_MAX));
    let sf_log_excluded = input.exclude.iter().any(|e| e == SF_CLIENT_LOG_FILE || e == EXCLUDE_OTHER_MODS);
    let sf_client_log_read = game_dir
        .as_deref()
        .filter(|g| {
            install.as_ref().map_or_else(
                || !(g.join(crate::game::SERVER_EXE).is_file() && !g.join(crate::game::CLIENT_EXE).is_file()),
                |i| i.kind != GameKind::Server,
            )
        })
        .map(read_sf_client_log);
    // other people's names: the players the logs in the report name (a co-op host's friends, a server's players)
    for read in [&kiln_log_read, &shroudlink_log_read].into_iter().flatten() {
        if let Ok(Some((t, _))) = read {
            red.add_players_from(t);
        }
    }
    if !sf_log_excluded
        && let Some(Ok(Some(sf))) = &sf_client_log_read
    {
        let text: String = sf.lines.iter().map(|(line, _)| format!("{line}\n")).collect();
        red.add_players_from(&text);
    }
    for log in game_logs.iter().flatten() {
        if let Ok(Some(t)) = &log.content {
            if !t.report_head.is_empty() {
                red.add_players_from(&t.report_head);
            }
            red.add_players_from(&t.text);
        }
    }
    // (0.2.0-dev.32.3) the enabled mods' own logs in their data folders: read now, so that the players they name are
    // known before any file is redacted (kiln/profile.json is read again, with its errors, in the profile section)
    let mod_logs = game_dir.as_deref().map(|g| {
        let launcher = dirs.as_ref().map(|d| d.root.as_path());
        mod_data_logs(g, install.as_ref(), launcher, crate::profile::read_game_profile(g).ok().flatten().as_ref())
    }).unwrap_or_default();
    for (_, text, _, _) in &mod_logs.files {
        red.add_players_from(text);
    }
    // The session before has players of its own. Their names are taken out of its log only: findings and every other file
    // stay what they are without it, also when it names more players than the redactor takes.
    let mut prev_red = red.clone();
    if let Some(Ok(Some((t, _)))) = &kiln_prev_log_read {
        prev_red.add_players_from(t);
    }
    let mut cx = Ctx { game: game_dir.as_deref(), red: &red, exclude: &input.exclude, files: Vec::new(), left_out: Vec::new(), total: 0, errors: Vec::new(),
        findings: Vec::new() };
    let mut s = String::new();
    let tool = if input.tool.is_empty() { format!("kiln-manage {}", crate::version()) } else { input.tool.clone() };

    let _ = writeln!(s, "Kiln support report");
    let _ = writeln!(s, "Written {} by {tool} (kiln-manage {}).", rfc(now), crate::version());
    if red.is_off() {
        let _ = writeln!(s, "{UNREDACTED_NOTE}");
    } else {
        let _ = writeln!(s, "Paths, user and machine names are replaced: see \"Left out\" at the end.");
    }

    let running = install.as_ref().and_then(|i| crate::proc::find_game(i).ok().flatten());
    let ps = input.prefer_system32.clone().unwrap_or_else(|| {
        probe_prefer_system32(running.as_ref().map(|p| p.pid))
    });

    // ---- system
    let os = os_info();
    let deck = input.deck.unwrap_or(os.deck);
    let mut sys = String::new();
    let _ = writeln!(sys, "OS:            {}{}", os.name, os.kernel.as_deref().map(|k| format!(" (kernel {k})")).unwrap_or_default());
    let _ = writeln!(sys, "Steam Deck:    {}{}", if deck { "yes" } else { "no" },
        if os.deck_signals.is_empty() { String::new() } else { format!(" ({})", os.deck_signals.join(", ")) });
    if let Some(c) = &input.channel {
        let _ = writeln!(sys, "{:<15}{}", "Channel:", c.words());
    }
    let webview = input.webview_version.as_deref().and_then(sanitize_webview_version);
    let keyboard = match &input.keyboard_layout {
        Some(raw) => sanitize_keyboard_layout(raw),
        None => current_keyboard_layout().as_deref().and_then(sanitize_keyboard_layout),
    };
    if let Some(wv) = &webview
        && !input.facts.iter().any(|(k, _)| k == "WebView")
    {
        let _ = writeln!(sys, "{:<15}{wv}", "WebView:");
    }
    if let Some(kb) = &keyboard
        && !input.facts.iter().any(|(k, _)| k == "Keyboard layout")
    {
        let _ = writeln!(sys, "Keyboard layout: {kb}");
    }
    for (k, v) in &input.facts {
        let _ = writeln!(sys, "{:<15}{v}", format!("{k}:"));
    }
    if !input.facts.iter().any(|(k, _)| k == "Prefer system images")
        && let Some(on) = ps.launcher
    {
        let _ = writeln!(sys, "Prefer system images: {}", if on {
            "yes: inherited from what started the launcher (often its installer); servers and Steam launches go through the desktop without it"
        } else {
            "no"
        });
    }
    if ps.steam.is_some() || cfg!(windows) {
        let _ = writeln!(sys, "Steam PreferSystem32: {}", match ps.steam {
            Some(true) => "yes (steam.exe has PreferSystem32Images)",
            Some(false) => "no",
            None => "not running (or unknown)",
        });
    }
    for f in &input.findings {
        cx.find(&f.id, f.level, f.text.clone());
    }

    let mut facts = Facts {
        webview_version: webview,
        keyboard_layout: keyboard,
        ..Facts::default()
    };
    let Some(game) = game_dir.as_deref() else {
        cx.find("no-game", Level::Info, "No game folder was given: this report has the system and the launcher's log only.");
        return finish(cx, s, sys, String::new(), input, dirs.as_ref(), &tool, now, &facts);
    };
    let mut g = String::new();

    // ---- the game
    let exists = game.is_dir();
    let _ = writeln!(g, "Folder:        {}{}", game.display(), if exists { "" } else { " (does not exist)" });
    if !exists {
        cx.err("game folder", "does not exist or is not readable");
    }
    if input.game_dir.is_some() && input.install.is_none() && install.is_none() && exists {
        cx.err("game folder", "has neither enshrouded.exe nor enshrouded_server.exe");
    }
    if let Some(i) = &install {
        let side = match i.kind { GameKind::Client => "client", GameKind::Server => "dedicated server" };
        let _ = writeln!(g, "Kind:          {side} ({}), {:?}, found by {}", i.exe, i.platform, i.source);
        let _ = writeln!(g, "Steam build:   {}", i.build_id.as_deref().unwrap_or("unknown"));
        if let Some(p) = &i.prefix {
            let _ = writeln!(g, "Prefix:        {}", p.display());
        }
        // how the launcher starts it: through Steam, or directly (direct.rs) with its umu-run, Proton or Wine and prefix
        let start = (i.kind == GameKind::Client).then(|| {
            let settings = dirs.as_ref().map(|d| crate::direct::settings(d, i)).unwrap_or_default();
            (crate::direct::effective_mode(i, Some(&settings)), settings)
        });
        let direct = matches!(start, Some((crate::direct::StartMode::Direct, _)));
        facts.direct = direct;
        // compat tool and Proton version: Steam's config.vdf (a start through Steam only), the build that ran the prefix last
        // (its config_info names the build's files, whose version file names the build) and the prefix's own version file,
        // which is the prefix format (CURRENT_PREFIX_VERSION, e.g. 11.0-100), not the Proton release (11.0-3): read only
        if i.platform == Platform::Proton {
            let tool = (!direct).then(|| roots.iter().find_map(|r| crate::steam::compat_tool(r, i.app_id).ok().flatten())).flatten();
            let version = i.prefix.as_ref().and_then(|p| p.parent()).and_then(|c| std::fs::read_to_string(c.join("version")).ok())
                .and_then(|v| v.lines().next().map(|l| l.trim().to_string())).filter(|v| !v.is_empty());
            let build = i.prefix.as_deref().and_then(crate::game::last_proton_build);
            let format = version.as_deref().map(|v| format!("prefix format {v}")).unwrap_or_else(|| "no prefix version file yet".into());
            let ran = build.as_deref().map(|b| format!("last run with {b}; {format}")).unwrap_or(format);
            if direct {
                let _ = writeln!(g, "Prefix Proton: {ran}");
            } else {
                let _ = writeln!(g, "Compat tool:   {} ({ran})", tool.as_deref().unwrap_or("Steam's default"));
            }
            facts.proton = build.or(tool).or(version);
        }
        if crate::direct::is_custom(i) {
            let _ = writeln!(g, "Custom folder: yes (no Steam library knows it)");
        }
        match &start {
            Some((crate::direct::StartMode::Direct, settings)) => {
                let how = if cfg!(windows) {
                    "the launcher starts enshrouded.exe itself".to_string()
                } else {
                    match crate::direct::plan(i, settings, &roots) {
                        Ok(c) => {
                            let r = c.runner.as_ref();
                            let env = |k: &str| c.env.iter().find(|(n, _)| n == k).map(|(_, v)| v.clone());
                            if let Some(r) = r && r.kind != crate::direct::RunnerKind::Wine {
                                facts.proton.get_or_insert_with(|| r.proton.as_ref().and_then(|p| p.file_name()).map(|n| n.to_string_lossy().into_owned())
                                    .unwrap_or_else(|| r.label.clone()));
                            }
                            format!("{}{}{} (WINEDLLOVERRIDES {})", r.map(|r| format!("{:?} {}", r.kind, r.label)).unwrap_or_default(),
                                r.and_then(|r| r.proton.as_ref()).map(|p| format!(" with {}", p.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default())).unwrap_or_default(),
                                r.map(|r| if r.source == "custom" { ", the player's choice" } else if settings.runner.is_none() { ", automatic" } else { "" }).unwrap_or_default(),
                                env("WINEDLLOVERRIDES").unwrap_or_else(|| "-".into()))
                        }
                        Err(e) => format!("cannot start: {}", e.message),
                    }
                };
                let _ = writeln!(g, "Start:         directly ({how})");
                if let Some(d) = dirs.as_ref() {
                    cx.add_tail_at("launcher/game-start.log", &crate::launch::direct_log(d, i), SMALL_LOG_MAX);
                }
            }
            Some((crate::direct::StartMode::Steam, _)) => {
                let _ = writeln!(g, "Start:         through Steam (steam://rungameid/{})", i.app_id);
            }
            None => {}
        }
        if let Some(lo) = (!direct).then(|| crate::game::launch_options_info(i, &roots)).flatten() {
            // what the last start under Proton did with Kiln's dinput8.dll decides first, the runner second (game.rs)
            let start = crate::game::last_proton_start(i).1;
            let at = start.map(|t| format!(" ({})", crate::util::rfc3339(crate::util::unix(t)))).unwrap_or_default();
            let override_word = match (lo.has_dll_override, lo.dinput8_override_needed) {
                (true, _) => "yes",
                (false, true) => "no",
                (false, false) if lo.last_start == Some(crate::game::LastStart::Loaded) => "no, not needed: Kiln loaded without it",
                (false, false) => "no, not needed with this Proton",
            };
            let last_start = match lo.last_start {
                Some(crate::game::LastStart::Loaded) => format!("; the last start under Proton{at} loaded Kiln's dinput8.dll"),
                Some(crate::game::LastStart::NotLoaded) => format!("; the last start under Proton{at} did not load Kiln's dinput8.dll"),
                None => String::new(),
            };
            let _ = writeln!(g, "Launch opts:   {} (dinput8 override: {override_word}; chained xinput9_1_0 override missing: {}{last_start})", lo.value.as_deref().unwrap_or("(none)"),
                if lo.chained_override_missing { "yes" } else { "no" });
            facts.override_missing = lo.dinput8_override_needed;
            facts.override_not_loaded = (lo.last_start == Some(crate::game::LastStart::NotLoaded)).then_some(at);
            facts.has_dinput8_override = lo.has_dll_override;
            if lo.chained_override_missing {
                cx.find("proton-chained-override", Level::Warning, format!("Ultimate ASI Loader is chained as xinput9_1_0.dll and neither Steam's launch options nor the prefix registry sets xinput9_1_0 to native first: under Valve's Proton, Wine loads its own xinput9_1_0 instead and the loader with its .asi plugins does not start (GE-Proton loads it without). Set: {}", lo.advice.as_deref().unwrap_or(crate::game::CHAINED_DLL_OVERRIDE_ADVICE)));
            }
            facts.override_advice = lo.fallback_advice;
        }
        facts.running = running.is_some();
        facts.running_pid = running.as_ref().map(|p| p.pid);
        facts.running_started = running.as_ref().and_then(|p| crate::proc::start_time(p.pid));
        facts.prefer_system32 = ps.clone();
        let _ = writeln!(g, "Running:       {}", match &running {
            Some(p) => format!("yes (pid {}{})", p.pid, crate::proc::start_rfc3339(p.pid).map(|t| format!(", since {t}")).unwrap_or_default()),
            None => "no".into(),
        });
        if ps.game.is_some() || (running.is_some() && cfg!(windows)) {
            let _ = writeln!(g, "PreferSystem32: {}", match ps.game {
                Some(true) => format!("yes ({} has PreferSystem32Images)", i.exe),
                Some(false) => "no".into(),
                None => "unknown".into(),
            });
        }
        facts.side = Some(if i.kind == GameKind::Client { "client" } else { "server" });
        facts.platform = Some(i.platform);
        facts.build = i.build_id.clone();
    }
    // Read the install receipt first so installed build-pack selection uses the installed runtime version
    // without disturbing error ordering when the receipt cannot be read.
    let receipt_res = crate::install::read_receipt(&game);
    let receipt_ver = receipt_res.as_ref().ok().and_then(|r| r.as_ref()).map(|r| r.runtime.version.clone());
    // the exe's build and whether Kiln has a verified record for it (built-in kiln/sigdb/builds/<side>/<sha256>.json
    // or an accepted build pack under kiln/packs/<id>, following the runtime's side/hash/pack precedence rules)
    let exe = install.as_ref().map(|i| i.exe.clone()).or_else(|| {
        [crate::game::CLIENT_EXE, crate::game::SERVER_EXE].into_iter().find(|e| game.join(e).is_file()).map(str::to_string)
    });
    if let Some(exe) = &exe {
        let side = install
            .as_ref()
            .map(|i| if i.kind == GameKind::Server { "server" } else { "client" })
            .unwrap_or_else(|| if exe.eq_ignore_ascii_case(crate::game::SERVER_EXE) { "server" } else { "client" });
        facts.side.get_or_insert(side);
        match crate::filecache::sha256(&game.join(exe)) {
            Ok(sha) => {
                let sha = sha.to_ascii_lowercase();
                let (installed, own_record) = select_installed_build(&game, side, facts.build.clone(), &sha, receipt_ver.as_deref());
                let _ = writeln!(g, "Exe sha256:    {sha}");
                let _ = writeln!(g, "Known to Kiln: {}", installed_known_line(&installed, own_record));
                facts.exe_sha = Some(sha);
                facts.installed_build = Some(installed);
            }
            Err(e) => cx.err(&format!("game/{exe}"), format!("could not hash it: {}", e.message)),
        }
    }

    // ---- Kiln in the game
    let mut k = String::new();
    let receipt = match receipt_res {
        Ok(r) => r,
        Err(e) => {
            cx.err("kiln/.install.json", &e.message);
            None
        }
    };
    let proxies = crate::engines::scan_proxies(&game);
    let dinput8 = proxies.iter().find(|p| p.name.eq_ignore_ascii_case("dinput8.dll")).map(|p| p.class.clone());
    match &receipt {
        Some(r) => {
            let _ = writeln!(k, "Installed:     Kiln {} on {} by {} ({} files, components {})", r.runtime.version,
                r.updated.as_deref().unwrap_or(&r.installed), r.installer.as_deref().unwrap_or("?"), r.files.len(), r.runtime.components.join(", "));
            facts.kiln = Some(r.runtime.version.clone());
        }
        None => {
            let _ = writeln!(k, "Installed:     no install receipt (kiln/.install.json)");
        }
    }
    check_install(&mut cx, &game, receipt.as_ref(), dinput8.as_ref());
    facts.game = Some(game.to_path_buf());
    facts.receipt_at = receipt.as_ref().and_then(|r| crate::util::parse_rfc3339(r.updated.as_deref().unwrap_or(&r.installed)));
    let _ = writeln!(k, "Proxies next to the game:");
    if proxies.is_empty() {
        let _ = writeln!(k, "  (none)");
    }
    for p in &proxies {
        let _ = writeln!(k, "  {:<16} {}", p.name, proxy_text(&p.class));
    }
    // (dev.29.18) OptiScaler next to the game, under any of its names: what Kiln's overlay does next to it (kiln.ui
    // decides the same from the same OptiScaler.ini: native/services/ui/overlay_optiscaler.h)
    for g in crate::game::graphics_tools(&game) {
        let _ = writeln!(k, "Graphics tool: {} ({}): Kiln's overlay {}", g.engine.name(), g.file,
            if g.kiln_overlay { "draws next to it (its own menu and frame generation are off in OptiScaler.ini)" }
            // its frame generation: kiln.ui tries with the switch on, and its drawing turns off at the first frame
            else if g.frame_gen && crate::game::overlay_anyway(&game) {
                "cannot draw next to its frame generation (set in OptiScaler.ini), though kiln.json ui.overlay \"on\" tries"
            }
            else if crate::game::overlay_anyway(&game) { "is drawn anyway (kiln.json ui.overlay \"on\")" } else { "drawing steps aside" });
        cx.find("optiscaler", Level::Info, format!("{} is installed ({}). {}", g.engine.name(), g.file, g.text));
        // its settings (OverlayMenu, frame generation), and the tail of its own log when it writes one ([Log]
        // LogToFile=true; it can grow large, so a log's budget, as for the other tools' logs), under their names on disk
        // (a Linux folder is case sensitive; the finding read the ini in any case)
        let on_disk = |name: &str| {
            std::fs::read_dir(&game).into_iter().flatten().flatten()
                .map(|e| e.file_name().to_string_lossy().into_owned())
                .find(|n| n.eq_ignore_ascii_case(name))
                .unwrap_or_else(|| name.to_string())
        };
        cx.add_file(&on_disk("OptiScaler.ini"));
        cx.add_tail(&on_disk("OptiScaler.log"), SMALL_LOG_MAX);
    }
    // the Embervale Toolkit: named (certain or probably), and what it renamed
    if let Some(t) = crate::engines::embervale_toolkit_in(&game) {
        let mut text = crate::doctor::toolkit::text(&t);
        let renamed = crate::engines::embervale_renamed(&game);
        if !renamed.is_empty() {
            let more = renamed.len().saturating_sub(EMBERVALE_RENAMED_MAX);
            let _ = write!(text, " Turned off by it: {}{}.", renamed[..renamed.len() - more].join(", "),
                if more > 0 { format!(" and {more} more") } else { String::new() });
        }
        cx.find("embervale-toolkit", Level::Info, text);
    }
    // (support-report-gfx) OptiScaler under more than one name (report somamint-1207: dxgi.dll and version.dll, both loaded):
    // the finding above names the first; this one names every file
    let copies = crate::engines::optiscalers_in(&game);
    if copies.len() > 1 {
        cx.find("optiscaler-twice", Level::Warning, format!(
            "OptiScaler is installed more than once in the game folder: {}. More than one copy can run at the same time, and they work against \
             each other (each hooks the same graphics calls). Keep one copy and remove the others.", copies.join(", ")));
    }
    let is_wine = matches!(facts.platform, Some(crate::game::Platform::Proton | crate::game::Platform::Wine));
    // (support-report-gfx) the files that decide what an upscaler sees, by name, size and time only (a dedicated server draws
    // nothing: not listed there)
    if facts.side != Some("server") {
        let (lines, more) = upscaler_files(&game);
        if lines.is_empty() {
            let _ = writeln!(k, "Upscaler files: none found (nvapi64.dll, fakenvapi.dll and .ini, nvngx.dll, the FidelityFX and XeSS DLLs, \
                sl.interposer.dll, EnshroudedVKFG.ini, dlsstweaks.ini, *.dll.b and *.orig.dll backups)");
        } else {
            let _ = writeln!(k, "Upscaler files in the game folder (type, size, modified, name; no contents):");
            for l in &lines {
                let _ = writeln!(k, "  {l}");
            }
            if more > 0 {
                let _ = writeln!(k, "  ... and {more} more");
            }
        }
    }
    // (0.2.0-dev.33.15, KR-GDZD/KR-9ADC) ShroudForge's folder: a standalone ShroudForge's files left there change what
    // ShroudForge does after a game update, whoever runs it
    match shroudforge_folder(&game) {
        None => {
            let _ = writeln!(k, "ShroudForge's folder: none (no shroudforge/ in the game folder)");
        }
        Some(lines) => {
            let _ = writeln!(k, "ShroudForge's folder, its top level (type, size, modified, name; no contents):");
            for l in lines.iter().take(SF_FOLDER_SUMMARY_MAX) {
                let _ = writeln!(k, "  {l}");
            }
            if lines.len() > SF_FOLDER_SUMMARY_MAX {
                let _ = writeln!(k, "  ... and {} more lines ({SF_FOLDER_LISTING})", lines.len() - SF_FOLDER_SUMMARY_MAX);
            }
        }
    }
    match crate::chain::read_raw(&game) {
        Ok(t) if t.trim().is_empty() => {
            let _ = writeln!(k, "chain.ini:     (none)");
        }
        Ok(t) => {
            let _ = writeln!(k, "chain.ini:");
            let mut shown: String = t.chars().take(CHAIN_IN_SUMMARY).collect();
            if shown.len() < t.len() {
                shown.push_str("\n... (cut; the whole file is in game/kiln/chain.ini)");
            }
            for l in shown.replace('\r', "").lines() {
                let _ = writeln!(k, "  {l}");
            }
        }
        Err(e) => cx.err("kiln/chain.ini", e.message),
    }

    // ---- profile
    let mut pr = String::new();
    let profile = match crate::profile::read_game_profile(&game) {
        Ok(p) => p,
        Err(e) => {
            cx.err("kiln/profile.json", &e.message);
            cx.find("profile-invalid", Level::Problem, format!("kiln/profile.json is not readable ({}). Kiln loads no mods with a broken profile: activate the profile again in the launcher.", e.message));
            facts.profile_broken = true;
            None
        }
    };
    match &profile {
        Some(p) => {
            let dropins = match &p.dropins {
                Dropins::All(true) => "all".to_string(),
                Dropins::All(false) => "none".to_string(),
                Dropins::Kinds(l) => l.iter().map(|k| k.as_str()).collect::<Vec<_>>().join(", "),
            };
            let _ = writeln!(pr, "Active:        {} ({}), generation {}, drop-ins: {dropins}", p.name.as_deref().unwrap_or("?"), p.id, p.generation);
            let mut n = 0;
            let mut off = 0;
            for kind in ModKind::ALL {
                let rows: Vec<(String, Option<String>, bool)> = match p.mods.folders(kind) {
                    Some(l) => l.iter().map(|m| (m.id.clone(), m.version.clone(), m.enabled)).collect(),
                    None => p.mods.plugin.iter().map(|m| (m.id.clone().unwrap_or_else(|| m.path.rsplit(['/', '\\']).next().unwrap_or("?").to_string()), m.version.clone(), m.enabled)).collect(),
                };
                for (id, v, on) in rows {
                    n += 1;
                    // an EML mod the player has on that activation could not apply (emlRuntimeBlocked) is written
                    // enabled: false; it is the player's "on", not applied (inbox 38)
                    let blocked = (kind == ModKind::Eml && !on).then(|| p.eml_runtime_blocked.get(&id)).flatten();
                    off += usize::from(!on && blocked.is_none());
                    let state = match blocked {
                        Some(why) => format!("on, not applied: {why}"),
                        None => (if on { "on" } else { "off" }).to_string(),
                    };
                    let _ = writeln!(pr, "  {:<12} {:<32} {:<16} {state}", kind.as_str(), id, v.as_deref().unwrap_or("-"));
                }
            }
            if n == 0 {
                let _ = writeln!(pr, "  (no mods)");
            }
            facts.profile = Some(format!("{} ({}{})", p.name.as_deref().unwrap_or(&p.id), plural(n, "mod", "mods"), if off > 0 { format!(", {off} off") } else { String::new() }));
            facts.mods_on = Some(n.saturating_sub(off));
        }
        None if !facts.profile_broken => {
            let _ = writeln!(pr, "Active:        none (legacy layout: the drop-in folders load)");
            facts.profile = Some("none (legacy layout)".into());
        }
        None => {
            let _ = writeln!(pr, "Active:        kiln/profile.json is broken");
        }
    }
    let found = found_in_game(install.as_ref(), dirs.as_ref(), profile.as_ref());
    check_unlisted(&mut cx, install.as_ref(), profile.as_ref(), found.as_ref());
    check_outside_mods(&mut cx, install.as_ref(), dirs.as_ref(), profile.as_ref(), found.as_ref());
    if let Some(d) = dirs.as_ref() {
        check_runtime_in_library(&mut cx, d);
    }
    if let (Some(g), Some(p)) = (install.as_ref(), profile.as_ref()) {
        #[cfg(feature = "cooktools")]
        if let Some(f) = crate::doctor::cook_finding(g, p) {
            cx.find(&f.id, f.level, format!("{}. {}", f.title, f.text));
        }
        let fallback = DataDirs::at(g.path.join("kiln/report-no-library"));
        match crate::compat::shroudlink_report_missing(dirs.as_ref().unwrap_or(&fallback), g, p) {
            Ok(true) => {
                let mods = p.mods.shroudlink.iter().filter(|m| m.enabled).map(|m| m.id.clone()).collect::<Vec<_>>();
                cx.find("shroudlink-client-addon", Level::Info, shroudlink_finding_text(p.name.as_deref().unwrap_or(&p.id), &mods));
            }
            Err(e) => cx.err("shroudlink-client-addon", &e.message),
            _ => {}
        }
    }

    // ---- the last start
    let mut ls = String::new();
    let proxy_log_path = rel(&game, crate::paths::game::PROXY_LOG);
    let proxy_log_read = tail(&proxy_log_path, SMALL_LOG_MAX);
    let proxy_time = regular_mtime(&proxy_log_path);
    let proxy_started_at = proxy_start(&proxy_log_path);
    let proxy_state = match &proxy_log_read {
        Ok(Some((text, true))) => {
            let head_lines = head(&proxy_log_path, 512)
                .ok()
                .flatten()
                .map(|(b, cut)| {
                    if cut {
                        game_log_text(&b, false)
                    } else {
                        String::from_utf8_lossy(&b).replace('\r', "")
                    }
                })
                .filter(|s| !s.is_empty());
            match head_lines {
                Some(first) => crate::logs::proxy_state(&format!("{first}\n{text}")),
                None => crate::logs::proxy_state(text),
            }
        }
        Ok(Some((text, false))) => crate::logs::proxy_state(text),
        _ => crate::logs::ProxyState::default(),
    };
    let boot = match crate::state::read_boot(&game) {
        Ok(b) => b,
        Err(e) => {
            cx.err("kiln/state/boot.json", e.message);
            None
        }
    };
    let boot_time = regular_mtime(&game.join(crate::paths::game::BOOT_JSON));
    let boot_pack = boot.as_ref().and_then(|_| read_boot_build_pack(&game));
    if proxy_state.started {
        let ver = proxy_state.version.as_deref().unwrap_or("?");
        let pid_part = proxy_state.pid.map(|p| format!("pid {p}")).unwrap_or_else(|| "pid ?".into());
        let when = proxy_state.started_local.as_deref().map(|t| format!(", {t}")).unwrap_or_default();
        let _ = writeln!(ls, "proxy.log:     Kiln proxy {ver} ({pid_part}{when}), {}", proxy_stage_short(&proxy_state));
    }
    match &boot {
        Some(b) => {
            let _ = writeln!(ls, "boot.json:     Kiln {} ({}) at {}, pid {}, hooks {}, policy {}{}", b.kiln, format!("{:?}", b.side).to_lowercase(), b.written, b.pid,
                if b.hooks { "on" } else { "off" }, b.policy.as_deref().unwrap_or("?"),
                b.boot_ms.map(|m| format!(", boot {m:.0} ms")).unwrap_or_default());
            if b.unverified_allowed == Some(true) {
                let _ = writeln!(ls, "Build policy:  unverified mods allowed for this start");
            }
            if let Some(e) = &b.exe {
                let sha_part = e
                    .sha256
                    .as_deref()
                    .map(str::trim)
                    .filter(|s| is_hex64(s))
                    .map(|h| format!(" (sha256 {})", h.to_ascii_lowercase()))
                    .unwrap_or_default();
                let _ = writeln!(ls, "Exe:           {} verified {}{sha_part}", e.name.as_deref().unwrap_or("?"),
                    e.verified.map(|v| if v { "yes" } else { "no" }).unwrap_or("?"));
            }
            if let Some(bp) = &boot_pack {
                if let Some(id) = &bp.id {
                    let mut meta = Vec::new();
                    if let Some(c) = &bp.created {
                        meta.push(format!("created {c}"));
                    }
                    if let Some(r) = &bp.reason {
                        meta.push(r.clone());
                    }
                    let tail = if meta.is_empty() { String::new() } else { format!(" ({})", meta.join("; ")) };
                    let _ = writeln!(ls, "Build pack:    {id}{tail}");
                } else if bp.reason.is_some() || !bp.skipped.is_empty() {
                    let why = bp.reason.as_deref().map(|r| format!(" ({r})")).unwrap_or_default();
                    let _ = writeln!(ls, "Build pack:    none{why}");
                }
                for sk in bp.skipped.iter().take(8) {
                    let _ = writeln!(ls, "  pack skip {}: {}", sk.id, sk.reason);
                }
            }
            let _ = writeln!(ls, "Profile:       {:?}{}{}", b.profile.mode, b.profile.id.as_deref().map(|i| format!(" {i}, generation {}", b.profile.generation)).unwrap_or_default(),
                b.profile.error.as_deref().map(|e| format!(" ({e})")).unwrap_or_default());
            if let Some(p) = &b.play_once {
                let _ = writeln!(ls, "Play once:     {}", p.mode);
            }
            if let Some(x) = &b.safe_idle {
                let _ = writeln!(ls, "Safe idle:     {x}");
            }
            for c in &b.chain {
                let _ = writeln!(ls, "  chain    {:<8} {}{}", format!("{:?}", c.status).to_lowercase(), c.path,
                    c.detail.map(|d| format!(" ({})", format!("{d:?}").to_lowercase())).unwrap_or_default());
            }
            for p in &b.plugins {
                let _ = writeln!(ls, "  plugin   {:<8} {}{}{}", p.status, p.file, p.version.as_deref().map(|v| format!(" {v}")).unwrap_or_default(),
                    p.error.as_deref().map(|e| format!(": {e}")).unwrap_or_default());
            }
            for e in &b.errors {
                let _ = writeln!(ls, "  error    {e}");
            }
            facts.last_start = Some(format!("{}, hooks {}", b.written, if b.hooks { "on" } else { "off" }));
        }
        None => {
            if proxy_state.started {
                if proxy_state.play_once_vanilla {
                    let _ = writeln!(ls, "boot.json:     none (the last proxy.log was play-once vanilla, so Kiln's core did not run)");
                } else {
                    let _ = writeln!(ls, "boot.json:     none (Kiln's proxy ran in proxy.log, but Kiln's core did not write boot.json)");
                }
                let pid_part = proxy_state.pid.map(|p| format!("pid {p}, ")).unwrap_or_default();
                facts.last_start = Some(format!("proxy ran ({pid_part}{}); no boot.json", proxy_stage_short(&proxy_state)));
            } else {
                let _ = writeln!(ls, "boot.json:     none (Kiln has not started in this game, or this is not where it writes)");
            }
        }
    }
    if let Ok(Some((bytes, cut))) = head(&rel(&game, OVERLAY_GUARD), 512) {
        let line = if cut { OVERLAY_GUARD_UNREADABLE.into() } else { overlay_guard_line(&String::from_utf8_lossy(&bytes)) };
        let _ = writeln!(ls, "Overlay guard: {line}");
    }
    if !copies.is_empty()
        && crate::game::overlay_anyway(&game)
        && crate::engines::OptiScalerIni::read(&game).overlay_menu != Some(false)
        && crate::engines::OptiScalerIni::read_shortcut_is_insert(&game)
        && kiln_menu_key_is_insert(&game, dirs.as_ref(), profile.as_ref(), boot.as_ref(), install.as_ref())
    {
        cx.find("optiscaler-menu-key", Level::Warning,
            "Kiln's in-game overlay (kiln.json ui.overlay \"on\") and OptiScaler's menu are both enabled and both default to Insert. \
             Opening one menu may trigger both or leave input captured by OptiScaler. Rebind one key (e.g. ShortcutKey=0x24 in \
             OptiScaler.ini for Home, or Kiln > Keys in-game) or turn off one overlay (OverlayMenu=false in OptiScaler.ini or ui.overlay to auto).");
    }
    let kiln_log_boot = kiln_log_read
        .as_ref()
        .and_then(|r| r.as_ref().ok())
        .and_then(|o| o.as_ref())
        .map(|(text, _)| crate::logs::boot_state(text));
    let boot_pid = boot.as_ref().map(|b| u64::from(b.pid));
    let log_pid = kiln_log_boot.as_ref().and_then(|s| s.pid).map(u64::from);
    let last_pid = log_pid.or(boot_pid);
    let boot_matches_log = log_pid.is_none() || boot_pid == log_pid;
    let log_clr_ok = kiln_log_boot.as_ref().is_some_and(|s| s.started && s.clr_started);
    let log_clr_failed = kiln_log_boot.as_ref().is_some_and(|s| s.started && !s.clr_started && !s.clr_errors.is_empty());
    let boot_clr_failed = !log_clr_ok && boot_matches_log && boot.as_ref().and_then(|b| b.clr.as_ref()).is_some_and(|c| !c.started && c.error.is_some());
    let clr_failed = log_clr_failed || boot_clr_failed;
    if clr_failed {
        let detail = kiln_log_boot.as_ref()
            .filter(|s| !s.clr_errors.is_empty())
            .map(|s| s.clr_errors.iter().filter(|e| !e.starts_with("clr: OptiScaler is loaded as dbghelp.dll"))
                .take(3).cloned().collect::<Vec<_>>().join("; "))
            .filter(|detail| !detail.is_empty())
            .or_else(|| boot.as_ref().and_then(|b| b.clr.as_ref()).and_then(|c| c.error.clone()))
            .unwrap_or_else(|| "see [kiln] clr lines in kiln.log".into());
        let _ = writeln!(ls, "CLR host:      failed ({detail})");
        cx.find("clr-failed", Level::Problem, format!(
            "Kiln's .NET host (Kiln.Host) failed to start at the last start, so no C# mods or Kiln menus loaded ({detail})."));
    }
    // Presence on disk does not establish that Wine loaded it. Only flag the matching assembly failure.
    let dbghelp_failure = is_wine && log_clr_failed && kiln_log_boot.as_ref().is_some_and(|s|
        s.clr_errors.iter().any(|e| e.eq_ignore_ascii_case("clr: loading Kiln.Host.Entry.Init failed (0x8007013d)")));
    if dbghelp_failure && copies.iter().any(|c| c.eq_ignore_ascii_case("dbghelp.dll")) {
        cx.find("optiscaler-dbghelp-wine", Level::Problem,
            ".NET failed to start (0x8007013d). If Wine or Proton loaded dbghelp.dll from the game folder, it may lack a function .NET needs. \
             Please update Kiln and check the clr lines in kiln.log.");
    }
    check_foreign_dbghelp(&mut cx, &game, &proxies, dbghelp_failure);
    let mods = crate::state::read_mods(&game).unwrap_or_else(|e| {
        cx.err("kiln/state/mods.json", e.message);
        None
    });
    let mods_stale = mods.as_ref().and_then(|m| mods_stale_reason(m, boot.as_ref(), kiln_log_boot.as_ref(), clr_failed));
    let native = crate::state::read_native(&game).unwrap_or_else(|e| {
        cx.err("kiln/state/native.json", e.message);
        None
    });
    let engines = engine_mods::status(&game);
    // a client's server mods: skipped in the menu, they start with the player's own world (docs/kiln/client.md)
    let (mut hosted, mut hosted_off): (Vec<&str>, Vec<&str>) = (Vec::new(), Vec::new());
    let boot_current = facts.running
        && install.as_ref().zip(boot.as_ref()).is_some_and(|(i, b)| crate::launch::boot_is_current(i, b));
    let mut saw_library_report = false;
    let mut lib_unsupported: Vec<String> = Vec::new();
    let mut lib_issues: Vec<String> = Vec::new();
    let mut lib_optional: Vec<String> = Vec::new();
    if let Some(m) = &mods {
        if let Some(why) = &mods_stale {
            let _ = writeln!(ls, "Kiln mods (mods.json, {}): stale from an earlier run ({why}); skipped.", m.written);
        } else {
            let freshness = if boot_current { "live session" } else { "last start, not running" };
            let _ = writeln!(ls, "Kiln mods (mods.json, {}):", m.written);
            for x in &m.mods {
                let st = format!("{:?}", x.state).to_lowercase();
                let _ = writeln!(ls, "  {:<32} {:<16} {:<9}{}", x.id, x.version.as_deref().unwrap_or("-"), st, x.reason.as_deref().map(|r| format!(" {r}")).unwrap_or_default());
                if let Some(report) = x.library_report().filter(|r| r.matches_header(m.side, m.api.as_deref())) {
                    saw_library_report = true;
                    let _ = writeln!(ls, "    library ({freshness}, side {}, Kiln {}, API {}, gen {}):",
                        report.side, report.build, report.api, report.generation);
                    for fact in &report.members {
                        let _ = writeln!(ls, "    {} [{} {}]  {}", fact.chain.join(" > "), report.side,
                            if fact.optional { "optional" } else { fact.direction.as_str() }, fact.summary);
                        let _ = writeln!(ls, "      {} {} · provider {} {} · caller {} · executes as {} · gen {} · calls {} · refusals {} · last {}",
                            fact.kind, fact.stage, fact.provider, fact.provider_version.as_deref().unwrap_or("-"),
                            fact.caller.as_deref().unwrap_or("-"), fact.execution_owner, fact.generation,
                            fact.calls, fact.refusals, fact.last_result.as_deref().unwrap_or("-"));
                        if let Some(denied) = &fact.last_call_refusal {
                            let _ = writeln!(ls, "      {}", denied.explanation());
                        }
                        if !fact.aliases.is_empty() {
                            let _ = writeln!(ls, "      shared site: {}", fact.aliases.join(", "));
                        }
                        for row in &fact.order {
                            let mut line = format!("      order {}. {} {} · priority {} · calls {} · {}",
                                row.position, row.owner, row.version, row.priority, row.calls, row.status);
                            if row.member != fact.id { let _ = write!(line, " · via {}", row.member); }
                            if !row.before.is_empty() { let _ = write!(line, " · before {}", row.before.join(", ")); }
                            if !row.after.is_empty() { let _ = write!(line, " · after {}", row.after.join(", ")); }
                            if row.unmatched_before != 0 { let _ = write!(line, " · {} unmatched before", row.unmatched_before); }
                            if row.unmatched_after != 0 { let _ = write!(line, " · {} unmatched after", row.unmatched_after); }
                            let _ = writeln!(ls, "{line}");
                        }
                        if fact.truncated { let _ = writeln!(ls, "      Some listener or alias details omitted."); }
                        if fact.is_issue() {
                            if fact.status == "Unsupported" {
                                if !lib_unsupported.contains(&report.owner) { lib_unsupported.push(report.owner.clone()); }
                            } else {
                                let mut item = format!("{} ({}, {}): {}", fact.chain.join(" > "), fact.status, report.side, fact.summary);
                                if let Some(denied) = &fact.last_call_refusal {
                                    let _ = write!(item, " {}", denied.explanation());
                                }
                                let bucket = if fact.optional { &mut lib_optional } else { &mut lib_issues };
                                bucket.push(item);
                            }
                        }
                    }
                    if report.truncated { let _ = writeln!(ls, "    Additional library members omitted."); }
                }
                if x.state == crate::state::ManagedState::Skipped {
                    match x.reason.as_deref() {
                        Some(crate::profile::GAME_HOSTED_WAITING) => hosted.push(&x.id),
                        Some(crate::profile::GAME_HOSTED_OFF) => hosted_off.push(&x.id),
                        _ => {}
                    }
                }
            }
        }
    }
    let cl_enabled = crate::community_libraries::installed::library_setting(&game);
    if cl_enabled == Ok(Some(true)) || saw_library_report {
        let run_side = install.as_ref().map(|i| if i.kind == GameKind::Client { crate::manifest::RunSide::Client } else { crate::manifest::RunSide::Server })
            .or_else(|| receipt.as_ref().map(|r| r.side))
            .or_else(|| boot.as_ref().map(|b| b.side));
        let verified = dirs.as_ref().zip(run_side)
            .and_then(|(d, s)| crate::community_libraries::Target::installed(d, &game, s));
        let line = match (cl_enabled, verified) {
            (_, Some(t)) => format!("enabled (verified local binding API {})", t.api),
            (Err(_), None) => "invalid or unreadable kiln/kiln.json settings".into(),
            (Ok(None), None) if mods.as_ref().and_then(|m| m.api.as_deref()) != Some(crate::community_libraries::LOCAL_API) =>
                "using runtime default, local binding files unverified".into(),
            (Ok(Some(true)), None) => "enabled in kiln/kiln.json (mods.community_libraries = true), but local binding files are unverified".into(),
            _ => "off (mods.community_libraries is not enabled in kiln/kiln.json)".into(),
        };
        let _ = writeln!(ls, "Community libraries: {line}");
    }
    if !lib_unsupported.is_empty() {
        let shown: Vec<&str> = lib_unsupported.iter().take(12).map(String::as_str).collect();
        let more = if lib_unsupported.len() > 12 { ", ..." } else { "" };
        cx.find("library-unsupported", Level::Warning, format!(
            "Community library runtime was unavailable at the last start for {}{more}. Check the installed runtime and compatible providers. If mods.community_libraries was disabled in kiln/kiln.json, turn it back on and restart.",
            shown.join(", ")));
    }
    if !lib_issues.is_empty() {
        let shown: Vec<&str> = lib_issues.iter().take(12).map(String::as_str).collect();
        let more = if lib_issues.len() > 12 { "; ..." } else { "" };
        cx.find("library-issue", Level::Warning, format!(
            "{} reported at the last start: {}{more}",
            plural(lib_issues.len(), "community library issue", "community library issues"),
            shown.join("; ")));
    }
    if !lib_optional.is_empty() {
        let shown: Vec<&str> = lib_optional.iter().take(12).map(String::as_str).collect();
        let more = if lib_optional.len() > 12 { "; ..." } else { "" };
        cx.find("library-optional-issue", Level::Info, format!(
            "{} at the last start: {}{more}",
            plural(lib_optional.len(), "optional community library integration unavailable", "optional community library integrations unavailable"),
            shown.join("; ")));
    }
    if !hosted.is_empty() {
        let one = hosted.len() == 1;
        cx.find("hosted-mods", Level::Info, format!("{} {} with the player's own world (single-player or co-op), so \"skipped\" in the main \
            menu is expected; {} not run in someone else's world.", hosted.join(", "), if one { "starts" } else { "start" }, if one { "it does" } else { "they do" }));
    }
    if !hosted_off.is_empty() {
        cx.find("hosted-off", Level::Warning, format!("kiln/kiln.json has \"mods\": {{\"hosted\": false}}, so {} never {} in this game, not even \
            in the player's own world.", hosted_off.join(", "), if hosted_off.len() == 1 { "starts" } else { "start" }));
    }
    if let Some(n) = &native {
        let _ = writeln!(ls, "Native mods (native.json, {}, policy {}):", n.written, n.policy);
        // 0.2.0-dev.31.12 (compat-aside-truth): an off native mod whose DLL the player also put in as a chain proxy
        // (kiln\chain.ini [chain], EMF's dinput8-chain.ini; never Kiln's own [profile] rows): Kiln's proxy loaded it
        // before kiln-core read the profile, so its DllMain ran (`chainProxy` names the line's file)
        let proxied: Vec<&str> = n.mods.iter().filter(|x| x.chain_proxy.is_some()).map(|x| x.id.as_str()).collect();
        if !proxied.is_empty() {
            let one = proxied.len() == 1;
            cx.find("off-but-runs", Level::Warning, format!(
                "{} ran at the last start although {} off: {}. A DLL of {} also loads as a chain proxy (kiln\\chain.ini [chain] or \
                 dinput8-chain.ini), which Kiln's proxy loads before kiln-core reads the profile. The lines under \"Native mods\" in \
                 \"The last start\" name the file and how to take {} out.",
                plural(proxied.len(), "native mod", "native mods"), if one { "it is" } else { "they are" }, proxied.join(", "),
                if one { "it" } else { "each" }, if one { "it" } else { "each" }));
        }
        for x in &n.mods {
            let st = format!("{:?}", x.state).to_lowercase();
            let _ = writeln!(ls, "  {:<32} {:<16} {:<9}{}", x.id, x.version.as_deref().unwrap_or("-"), st, x.reason.as_deref().map(|r| format!(" {r}")).unwrap_or_default());
        }
    }
    // The state files of the last start. An engine plugin's file written before that start began is of an earlier one: the
    // Engines list shows it marked, and nothing below reads it as the last start's (a missing file says as much).
    let start_ms = boot.as_ref().and_then(boot_start_ms);
    let earlier = |st: &serde_json::Value| written_before_start(st, start_ms, boot_pid);
    fn current<'a>(e: &'a engine_mods::EngineStatus, earlier: &dyn Fn(&serde_json::Value) -> Option<i64>) -> Option<&'a serde_json::Value> {
        e.state.as_ref().filter(|st| earlier(st).is_none())
    }
    // the profile's native mods that are another engine's own loader (r1110: SET's powrprof.dll imported as a native mod)
    let native_loaders: Vec<(String, crate::engines::Engine, String)> = match (&profile, &install) {
        (Some(p), Some(i)) => p.mods.native.iter().filter(|m| m.enabled)
            .filter_map(|m| {
                let host = crate::winpath::to_host(&m.path, i).ok()?;
                let (engine, file) = crate::engines::own_loader_in(&host)?;
                Some((m.id.clone(), engine, file))
            }).collect(),
        _ => Vec::new(),
    };
    for (id, engine, file) in &native_loaders {
        let aside = engines.iter().any(|e| e.kind.engine() == Some(*engine) && current(e, &earlier).is_some_and(stood_aside));
        if !aside {
            cx.find("native-loader", Level::Warning, format!("The profile's {}.", crate::profile::native_loader_warning(id, *engine, file)));
        }
    }
    // the last start's process: kiln.log's last boot (written first: a start that did not get to boot.json, KR-YNQZ),
    // else boot.json's (already parsed before mods.json above)
    // Kiln hosted ShroudForge in the start its state file is of: that file's pid, when it is the last start's (the
    // process above, when one is known; boot.json's alone would take a pair of the start before for a later start
    // that ended before its boot.json). Without a pid the file is of no known start.
    let sf_hosted_pid = engines.iter().filter(|e| e.kind == ModKind::ShroudForge).filter_map(|e| e.state.as_ref())
        .find(|st| jstr(st.get("mode")).as_deref() == Some("hosted"))
        .and_then(|st| st.get("pid").and_then(|v| v.as_u64()))
        .filter(|pid| last_pid.is_none_or(|b| b == *pid));
    // ShroudForge's state file: its pid and mode (kiln-eml's handoff names Kiln's ShroudForge unless that start's file
    // says another mode)
    let sf_state: Option<(u64, String)> = engines.iter().filter(|e| e.kind == ModKind::ShroudForge).filter_map(|e| e.state.as_ref())
        .find_map(|st| Some((st.get("pid").and_then(|v| v.as_u64())?, jstr(st.get("mode")).unwrap_or_default())));
    let sf = sf_state.as_ref().map(|(p, m)| (*p, m.as_str()));
    let handoff = |kind: ModKind, st: &serde_json::Value| eml_handoff(kind, st, sf, sf_hosted_pid, last_pid);
    // the profile has no mod of that engine switched on: a plugin that stood aside left nothing unloaded
    let none_on = |kind: ModKind| profile.as_ref().is_some_and(|p| !p.mods.folders(kind).is_some_and(|l| l.iter().any(|m| m.enabled)));
    let _ = writeln!(ls, "Engines:");
    let mut any_engine = false;
    for e in &engines {
        if let Some(err) = &e.error {
            any_engine = true;
            let _ = writeln!(ls, "  {:<18} unreadable: {err}", e.plugin);
            cx.err(&format!("kiln/state/{}", engine_mods::state_file(e.kind).unwrap_or("?")), err);
            continue;
        }
        let Some(st) = &e.state else { continue };
        any_engine = true;
        let word = engine_headline(st).unwrap_or_else(|| "?".into());
        let reason = jstr(st.get("reason")).or_else(|| jstr(st.get("error")));
        let old = earlier(st);
        let ge_host = (e.kind == ModKind::Greeneye).then(|| crate::native_hosts::state_host(st)).flatten();
        let host_label = ge_host
            .as_ref()
            .filter(|h| !h.stepped_aside && h.name != e.plugin)
            .map(|h| format!(" (hosted by {})", h.name))
            .unwrap_or_default();
        let _ = writeln!(ls, "  {:<18} {word}{host_label}{}{}", e.plugin, reason.as_deref().map(|r| format!(": {r}")).unwrap_or_default(),
            old.map(|at| format!(" [state file from an earlier start, written {}]", crate::util::rfc3339(at.div_euclid(1000)))).unwrap_or_default());
        for (id, state, why) in engine_mod_lines(st) {
            let _ = writeln!(ls, "    {:<30} {:<10}{}", id, state.as_deref().unwrap_or("-"), why.as_deref().map(|r| format!(" {r}")).unwrap_or_default());
        }
        if let Some(at) = old {
            if stood_aside(st) {
                cx.find("engine-state-old", Level::Info, format!(
                    "{}'s state file is from an earlier start (written {}, before the last start began): it says nothing about the last start.",
                    e.plugin, crate::util::rfc3339(at.div_euclid(1000))));
            }
            continue;
        }
        if e.kind == ModKind::ShroudForge
            && let Some((level, text)) = sf_profile_missing(st, kiln_log_boot.as_ref(), boot.as_ref(), receipt.as_ref())
        {
            cx.find("sf-profile-missing", level, text);
        }
        // 0.2.0-dev.31.12: a mod the profile has off that ran all the same, from a folder of the player's that nothing could
        // skip (kiln-eml's `own-loader` row "… although it is off in the profile: it is your own folder …"; the `status`
        // rows of emf.json, greeneye.json, shroudtopia.json and flame.json "runs (your own folder …; …) although it is off in
        // the profile: …" (compat-aside-truth); kiln-shroudforge's `profileOff` rows with `own`). Kiln's copy that ran so
        // is Kiln's ("runs (Kiln's copy … is still there; …)"), and the next Play switches it off: no finding about a
        // player's folder.
        let ran_off: Vec<String> = match e.kind {
            ModKind::ShroudForge => st.get("profileOff").and_then(|v| v.as_array()).into_iter().flatten()
                .filter(|r| r.get("skipped").and_then(|b| b.as_bool()) == Some(false) && r.get("own").and_then(|b| b.as_bool()) == Some(true))
                .filter_map(|r| jstr(r.get("id"))).collect(),
            _ => st.get("mods").and_then(|v| v.as_array()).into_iter().flatten()
                .filter(|m| [m.get("state"), m.get("status")].into_iter().any(|s| jstr(s).as_deref() == Some("own-loader"))
                    && jstr(m.get("reason")).is_some_and(|r| ran_off_from_own(&r)))
                .filter_map(|m| jstr(m.get("id")).or_else(|| jstr(m.get("name")))).collect(),
        };
        if !ran_off.is_empty() {
            cx.find("off-but-runs", Level::Warning, format!(
                "{} ran at the last start although the profile has {} off: {}. {} in a folder of the player's own, which Kiln never \
                 writes into, and nothing skipped {}. The lines under {} in \"The last start\" say why and how to turn {} off.",
                plural(ran_off.len(), &format!("{} mod", kind_name(e.kind)), &format!("{} mods", kind_name(e.kind))),
                if ran_off.len() == 1 { "it" } else { "them" }, ran_off.join(", "),
                if ran_off.len() == 1 { "It is" } else { "They are" }, if ran_off.len() == 1 { "it" } else { "them" },
                e.plugin, if ran_off.len() == 1 { "it" } else { "each" }));
        }
        if stood_aside(st) && let Some((id, engine, file)) = native_loaders.iter().find(|(_, en, _)| Some(*en) == e.kind.engine()) {
            cx.find("native-loader", Level::Problem, format!("{} stood aside at the last start: the profile's {}.",
                e.plugin, crate::profile::native_loader_warning(id, *engine, file)));
        } else if stood_aside(st) && let Some(EmlHandoff::OtherStart { pid }) = handoff(e.kind, st) {
            // kiln-eml handed the packs to ShroudForge in the start its file is of: that, and not an own loader the file
            // does not show (a loader in the game folder has its own finding: check_loaders_in_folder)
            let n = handed_packs(st);
            let of = match (pid, last_pid) {
                (Some(p), Some(l)) => format!("an earlier start (pid {p}) than the last one (pid {l})"),
                (Some(p), None) => format!("a start (pid {p}) that no file here names as the last one"),
                (None, _) => "a start it does not name (no pid)".to_string(),
            };
            cx.find("eml-under-shroudforge", Level::Info, format!(
                "{}'s state file is of {of}: in that start it handed {} to ShroudForge. It says nothing about the last start.",
                e.plugin, if n == 0 { "its EML packs".to_string() } else { plural(n, "EML pack", "EML packs") }));
        } else if stood_aside(st) && let Some(EmlHandoff::LastStart { kiln_hosted }) = handoff(e.kind, st) {
            // by design, and no own loader: the mods that did not run are the finding, if there are any
            let off: Vec<String> = engine_mod_lines(st).into_iter()
                .filter(|(_, state, _)| matches!(state.as_deref(), Some("off-in-shroudforge" | "not-loaded")))
                .map(|(id, _, _)| id).collect();
            // dev.30.3: also the drop-ins nothing runs (source game-mods or kiln-dropin), which no profile names
            let dropins = st.get("mods").and_then(|m| m.as_array()).is_some_and(|mods| mods.iter().any(|m| {
                matches!(jstr(m.get("state")).as_deref(), Some("off-in-shroudforge" | "not-loaded"))
                    && jstr(m.get("source")).is_some_and(|s| s != "profile")
            }));
            let (one, many) = if dropins { ("EML mod", "EML mods") } else { ("EML mod of the profile", "EML mods of the profile") };
            let sf_name = if kiln_hosted { "Kiln's ShroudForge" } else { "ShroudForge" };
            if off.is_empty() {
                // what kiln-eml did: the packs it handed over (KR-YNQZ: "handed your 8 EML packs to Kiln's ShroudForge")
                let n = handed_packs(st);
                let packs = if n == 0 { "the EML packs".to_string() } else { format!("your {}", plural(n, "EML pack", "EML packs")) };
                cx.find("eml-under-shroudforge", Level::Info, format!(
                    "{} handed {packs} to {sf_name} at the last start: ShroudForge alone writes the game data then, and it runs \
                     the EML packs that are switched on in its mods folder. This is how the two work together.", e.plugin));
            } else {
                cx.find("eml-under-shroudforge", Level::Warning, format!(
                    "{} did not run at the last start: {} ShroudForge, which runs the EML mods then, and {} switched off in \
                     ShroudForge or missing from its mods folder: {}. The lines under {} in \"The last start\" say what to do for each.",
                    plural(off.len(), one, many), if kiln_hosted { "Kiln hosted" } else { "kiln-eml handed them to" },
                    if off.len() == 1 { "this one is" } else { "these are" }, off.join(", "), e.plugin));
            }
        } else if stood_aside(st) && e.kind == ModKind::Shroudlink && !none_on(e.kind)
            && let Some(core) = jstr(st.get("corePath")).filter(|p| !p.is_empty())
        {
            // The plugin records the actual loaded core, which may also be under kiln/chain/.
            cx.find("own-loader", Level::Problem, format!(
                "{} stood aside at the last start for shroudlink's own core ({core}). That core runs only the mods in shroudlink_mods, \
                 so the shroudlink mods in the profile did not load through Kiln. Remove {core}: Kiln then runs them, and the client \
                 addon keeps its MODS tab.", e.plugin));
        } else if stood_aside(st) && let Some(why) = emf_runs_its_own(e.kind, st) {
            // EMF's own loader (or core) chained on purpose: EMF runs its mods, which is how that setup works. A problem
            // only when it ran none (its core went idle) or a profile mod is not where it reads (PepegaJedi, 2026-11-21).
            let lost: Vec<String> = engine_mod_lines(st).into_iter()
                .filter(|(_, state, _)| state.as_deref() == Some("not-loaded")).map(|(id, _, _)| id).collect();
            if let Some(idle) = jstr(st.get("emfIdle")).filter(|s| !s.is_empty()) {
                cx.find("own-loader", Level::Problem, format!(
                    "{} stood aside at the last start for EMF's own loader ({why}), and {idle}. To let Kiln run the EMF mods instead, \
                     switch EMF's loader off: put ';' in front of its line in kiln/chain.ini, then start again.", e.plugin));
            } else if !lost.is_empty() {
                cx.find("own-loader", Level::Problem, format!(
                    "{} stood aside at the last start: EMF runs its own mods ({why}), but {} not in emf\\mods, where EMF reads: {}. \
                     The lines under {} in \"The last start\" say what to do for each.",
                    e.plugin, plural(lost.len(), "EMF mod of the profile is", "EMF mods of the profile are"), lost.join(", "), e.plugin));
            } else {
                cx.find("own-loader", Level::Info, format!(
                    "EMF runs its own mods; that's how this setup works. {} stood aside at the last start for EMF's own loader ({why}), \
                     which runs the EMF mods in emf\\mods.", e.plugin));
            }
        } else if stood_aside(st) && none_on(e.kind) {
            // kiln#201: a shroudtopia.dll of some other mod (the RU voice mod's) was taken for Shroudtopia's loader. A player's
            // Greeneye mods in greeneye/ ran under their own loader, as they should. With no mod of the engine switched on in
            // the profile, standing aside left nothing unloaded: a note, and no advice to switch a file off, which may be a
            // mod's own.
            let n = kind_name(e.kind);
            let why = jstr(st.get("steppedAsideReason")).or_else(|| jstr(st.get("aside"))).or(reason)
                .unwrap_or_else(|| format!("{n}'s own loader runs in the game"));
            cx.find("own-loader", Level::Info, format!(
                "{} stood aside at the last start: {why}. The profile has no {n} mods, so none was left unloaded.", e.plugin));
        } else if let Some(h) = &ge_host && h.failed {
            let msg = reason
                .clone()
                .unwrap_or_else(|| format!("{} was to host them and failed", h.name));
            let dot = if msg.ends_with('.') { "" } else { "." };
            cx.find("engine-host-failed", Level::Problem, format!("{msg}{dot}"));
        } else if stood_aside(st) && let Some(h) = &ge_host {
            cx.find("engine-host", Level::Info, format!(
                "{} stood aside at the last start: {} hosts the Greeneye mods.", e.plugin, h.name));
        } else if stood_aside(st) {
            let n = kind_name(e.kind);
            cx.find("own-loader", Level::Problem, format!(
                "{} stood aside at the last start: {n}'s own loader runs in the game{}. The {n} mods in the profile did not load through Kiln; only the mods in {n}'s own folder ran.",
                e.plugin, reason.as_deref().map(|r| format!(" ({r})")).unwrap_or_default()));
        }
    }
    if !any_engine {
        let _ = writeln!(ls, "  (no engine plugin wrote a state file)");
    }
    let emf_state = engines.iter().find(|e| e.kind == ModKind::Emf).and_then(|e| current(e, &earlier));
    if let Some(lh) = crate::lua_host::inspect(input.dirs.as_ref(), &game, install.as_ref(), profile.as_ref(), emf_state) {
        let f = crate::doctor::lua_host::report_finding(&lh);
        cx.find(&f.id, f.level, f.text);
    }
    // ShroudForge's own record of its startup pass (sf_startup.rs): a failed pass leaves out every mod it writes into
    // the game data, and only ShroudForge's own log said so (player report 327). Its words are redacted whole, before
    // they are put on one line and cut (a cut name, or a home folder's collapsed spaces, would not match).
    let under_wine = install.as_ref().map(|i| i.platform != Platform::Windows).unwrap_or(cfg!(not(windows)));
    // in kiln mode that record belongs to a hosted start: it is not read (Kiln's interpreter has the
    // start; its own record is kiln/state/sfi.json, in the raw state files)
    let sf_record = !crate::sfi_routing::route_of(&game).interpreter();
    if let Some(f) = sf_record.then(|| crate::sf_startup::failure(&game, under_wine)).flatten().map(|f| f.redacted(|t| redact(t, cx.red))) {
        let _ = writeln!(ls, "ShroudForge's record of its startup pass (state.json \"assets\"): {}", f.line());
        cx.find("sf-startup-failed", Level::Problem, format!("{}.", f.text()));
    }
    // Kiln's ShroudForge ran the pass once more without the mod it failed in: the others loaded, that one did not.
    if let Some(s) = sf_record.then(|| crate::sf_startup::skipped(game)).flatten().map(|s| s.redacted(|t| redact(t, cx.red))) {
        let _ = writeln!(ls, "ShroudForge's record of its startup pass (state.json \"assets\"): {}", s.line());
        cx.find("sf-startup-skipped", Level::Warning, format!("{}.", s.text()));
    }
    let aside: Vec<ModKind> = engines.iter()
        .filter(|e| current(e, &earlier).is_some_and(|st| {
            stood_aside(st)
                && handoff(e.kind, st).is_none()
                && !(e.kind == ModKind::Greeneye && crate::native_hosts::state_host(st).is_some())
        }))
        .map(|e| e.kind).collect();
    // a plugin that says it did not stand aside, in a state file of the last start (boot.json's time or later)
    // of the last start: the process boot.json names (kiln-greeneye writes its pid; it writes before boot.json, so the
    // times say nothing). A state file without a pid (an older plugin) is not taken as this start's.
    let ran: Vec<ModKind> = engines.iter().filter(|e| current(e, &earlier).is_some_and(|st| {
        st.get("steppedAside").and_then(|v| v.as_bool()) == Some(false)
            && boot_pid.is_some() && st.get("pid").and_then(|v| v.as_u64()) == boot_pid
    })).map(|e| e.kind).collect();
    check_loaders_in_folder(&mut cx, &proxies, facts.platform, &aside, &ran);
    // the files of the last start, as the launcher's Play page reads them (start_failures.rs), of whatever start here, bar the engine
    // files an earlier start wrote
    let failed: Vec<String> = crate::start_failures::collect(boot.as_ref(), if mods_stale.is_some() { None } else { mods.as_ref() }, native.as_ref(),
        &crate::start_failures::engine_states(&engines).into_iter().filter(|(_, st)| earlier(st).is_none()).collect::<Vec<_>>(), None)
        .iter().map(|f| f.report_line()).collect();
    if !failed.is_empty() {
        let shown: Vec<&String> = failed.iter().take(20).collect();
        cx.find("mod-failed", Level::Problem, format!("{} failed at the last start: {}{}", plural(failed.len(), "mod or DLL", "mods or DLLs"),
            shown.iter().map(|s| s.as_str()).collect::<Vec<_>>().join("; "), if failed.len() > 20 { "; ..." } else { "" }));
    }
    if let Some(b) = &boot {
        if let Some(x) = &b.safe_idle {
            cx.find("safe-idle", Level::Problem, format!("Kiln stayed idle at the last start and loaded no mods: {x}."));
        }
        if b.profile.mode == crate::state::ProfileMode::Invalid && !facts.profile_broken {
            cx.find("profile-invalid", Level::Problem, format!("The last start found the profile invalid and loaded no mods: {}.", b.profile.error.as_deref().unwrap_or("no reason given")));
        }
        if let Some((level, text)) = boot_refusal(&game) {
            cx.find("boot-content", level, text);
        }
    }
    // kiln.log: the last boot as the log tells it (logs::boot_state)
    let kiln_text = kiln_log_read
        .as_ref()
        .and_then(|r| cx.add_tail_result("game/kiln/logs/kiln.log", r, KILN_LOG_MAX));
    if let Some(text) = &kiln_text {
        let st = crate::logs::boot_state(&text);
        if st.started {
            let mut line = format!("kiln.log:      last boot Kiln {}", st.kiln.as_deref().unwrap_or("?"));
            if let Some(t) = &st.start_time {
                let _ = write!(line, " at {t}");
            }
            if let Some(p) = st.pid {
                let _ = write!(line, " (pid {p})");
            }
            if let Some(x) = &st.side {
                let _ = write!(line, ", side {x}");
            }
            if let Some(x) = &st.build {
                let _ = write!(line, ", build {x}");
            }
            if let Some(x) = &st.safe_idle {
                let _ = write!(line, ", safe idle: {x}");
            }
            let _ = writeln!(ls, "{line}, boot complete {}, {} warnings, {} errors", if st.boot_complete { "yes" } else { "no" }, st.warnings, st.errors.len());
            for e in st.errors.iter().take(15) {
                let _ = writeln!(ls, "  {e}");
            }
            // The game drew, but Kiln never got its graphics device: nothing of Kiln's shows in the game.
            if st.ui_swapchain && !st.ui_device {
                let who = st.ui_patched_by.as_deref().map(|w| format!(" ({w} has its hook on the same graphics functions)")).unwrap_or_default();
                let _ = writeln!(ls, "Overlay:       cannot draw: kiln.ui saw the game's swapchain but never its Vulkan device{who}");
                cx.find("overlay-off", Level::Problem, format!(
                    "Kiln could not draw in the game at the last start: it never saw the game's graphics device{who}. The in-game Mods page and Kiln's menus stay empty. \
                     The mods themselves are not affected. Another program that hooks the game's graphics (ReShade, an overlay, another loader's in-game window) \
                     next to Kiln does this; Kiln 0.2.0-dev.24 and later take the device over when the PC has one graphics device."));
            }
            if let Some(words) = &st.world_writes_off {
                cx.find("world-writes-off", Level::Problem, format!(
                    "Kiln's own world write program did not start at the last start, so World.Write was off: mods that change creatures, items or \
                     other things in the world through it did not work (kiln.log: {words}). If the world program slots were full too, \
                     update Kiln and your mods: a newer Kiln keeps a slot for this program."));
            }
            if !st.world_programs_refused.is_empty() {
                const NAMED: usize = 8;
                let named = st.world_programs_refused.iter().take(NAMED).map(String::as_str).collect::<Vec<_>>().join(", ");
                let more = st.world_programs_refused.len().saturating_sub(NAMED);
                let more = if more > 0 { format!(" and {more} more") } else { String::new() };
                cx.find("world-programs-full", Level::Warning, format!(
                    "Kiln's 64 world program slots were full at the last start, so these world programs did not start: {named}{more}. \
                     Parts of the mods that use them did not work. Update Kiln and your mods: a newer version may need fewer slots."));
            }
        }
    } else {
        let _ = writeln!(ls, "kiln.log:      none");
    }
    if let Some(Ok(Some((text, cut)))) = &kiln_prev_log_read {
        let _ = writeln!(ls, "kiln.prev.log: the session before: {}", redact(&session_before(game, text, *cut), cx.red));
    }
    {
        let voxel_log = kiln_text
            .as_deref()
            .map(crate::doctor::voxel_store::parse_voxel_store_log)
            .unwrap_or_default();
        let mut voxel_saves = install
            .as_ref()
            .filter(|i| i.kind == GameKind::Client)
            .map(|i| crate::saves::voxel_envelope::scan_install_in(i, &roots))
            .unwrap_or_default();
        if install.as_ref().is_some_and(|i| i.kind == GameKind::Client) {
            voxel_saves.incomplete |= roots_incomplete;
        }
        let (voxel_lines, voxel_findings) = crate::doctor::voxel_store::report_entries(&voxel_log, &voxel_saves);
        for line in voxel_lines {
            let _ = writeln!(ls, "{}", redact(&line, cx.red));
        }
        for f in voxel_findings {
            cx.find(&f.id, f.level, f.text);
        }
    }
    if let Some(f) = kiln_text.as_deref().and_then(crate::doctor::missing_content::report_finding) {
        cx.find(&f.id, f.level, f.text);
    }
    if let Some(f) = kiln_text.as_deref().and_then(crate::doctor::creature_room::report_finding) {
        cx.find(&f.id, f.level, f.text);
    }
    if let Some(f) = kiln_text.as_deref().and_then(crate::doctor::effect_textures::report_finding) {
        cx.find(&f.id, f.level, f.text);
    }
    if let Some(f) = kiln_text.as_deref().and_then(crate::doctor::effect_data::report_finding) {
        cx.find(&f.id, f.level, f.text);
    }
    if let Some(f) = kiln_text.as_deref().and_then(crate::doctor::model_room::report_finding) {
        cx.find(&f.id, f.level, f.text);
    }
    if let Some(f) = kiln_text.as_deref().and_then(crate::doctor::program_room::report_finding) {
        cx.find(&f.id, f.level, f.text);
    }
    if let Some(line) = kiln_text.as_deref().and_then(crate::doctor::model_room::memory_in_use) {
        let _ = writeln!(ls, "Memory:        {}", redact(&line, cx.red));
    }
    if !facts.running && install.as_ref().is_none_or(|i| i.kind == GameKind::Client) {
        let platform = facts.platform.unwrap_or(if cfg!(windows) { Platform::Windows } else { Platform::Proton });
        if let Some(f) = crate::doctor::ual_startup_report_finding(game, platform, kiln_log_boot.as_ref()) {
            cx.find(&f.id, f.level, f.text);
        }
    }
    let kiln_log_build = kiln_text.as_deref().and_then(kiln_log_last_build);
    if let Some(lb) = &kiln_log_build
        && (!boot_matches_log || boot_pack.is_none())
        && (lb.pack_id.is_some() || lb.pack_reason.is_some() || !lb.pack_skipped.is_empty())
    {
        let label = lb.pack_id.as_deref().unwrap_or("none");
        let why = lb.pack_reason.as_deref().map(|r| format!(" ({r})")).unwrap_or_default();
        let _ = writeln!(ls, "kiln.log pack: {label}{why}");
        for sk in lb.pack_skipped.iter().take(8) {
            let _ = writeln!(ls, "  pack skip {}: {}", sk.id, sk.reason);
        }
    }
    let mut last_start_build = if boot_matches_log
        && let Some(b) = &boot
    {
        let mut last = boot_last_build(b, boot_pack.as_ref());
        if boot_pid.is_some()
            && log_pid == boot_pid
            && let Some(lb) = kiln_log_build.as_ref()
        {
            if last.exe_sha256.is_none() {
                last.exe_sha256 = lb.exe_sha256.clone();
            }
            if boot_pack.is_none() {
                if last.pack_id.is_none() {
                    last.pack_id = lb.pack_id.clone();
                    last.pack_created = lb.pack_created.clone();
                }
                if last.pack_reason.is_none() {
                    last.pack_reason = lb.pack_reason.clone();
                }
                if last.pack_skipped.is_empty() {
                    last.pack_skipped = lb.pack_skipped.clone();
                }
                if last.pack_id.is_some() {
                    last.source = Some(BuildSource::Pack);
                }
            }
        }
        Some(last)
    } else if let Some(lb) = kiln_log_build {
        Some(lb)
    } else if kiln_log_boot.as_ref().is_none_or(|s| !s.started)
        && let Some(b) = &boot
    {
        Some(boot_last_build(b, boot_pack.as_ref()))
    } else {
        None
    };
    if let Some(last) = &mut last_start_build {
        compare_last_start(last, facts.installed_build.as_ref());
        if !last.matches_installed {
            let _ = writeln!(ls, "Build diff:    last start ({}) differs from installed game: {}", last.from, last.differences.join("; "));
        }
    }
    facts.last_start_build = last_start_build;
    check_ioring_content(&mut cx, kiln_log_read.as_ref(), game_logs.as_ref().and_then(|logs| logs[0].content.as_ref().ok()?.as_ref()),
        receipt.as_ref().map(|r| r.runtime.version.as_str()));
    check_server_rights(&mut cx, game);
    let proxy_log = cx.add_tail_result(&format!("game/{}", crate::paths::game::PROXY_LOG), &proxy_log_read, SMALL_LOG_MAX);
    let proxy_log_current = facts.running
        && crate::launch::written_after_start(proxy_time, facts.running_started);
    let kiln_log_time = regular_mtime(&rel(&game, "kiln/logs/kiln.log"));
    let game_log_time = game_logs
        .iter()
        .flatten()
        .filter_map(|l| l.content.as_ref().ok()?.as_ref()?.modified)
        .max();
    let sf_finalized = (facts.side != Some("server"))
        .then(|| {
            sf_client_log_read
                .as_ref()
                .and_then(|r| r.as_ref().ok())
                .and_then(|o| o.as_ref())
                .map(|sf| (sf, finalize_sf_client_log(sf, cx.red)))
        })
        .flatten();
    let sf_client_log_included = !sf_log_excluded && sf_finalized.is_some();
    if sf_client_log_included
        && let Some((sf, out)) = &sf_finalized
    {
        let start_ref = [facts.running_started, proxy_started_at.or(proxy_time), boot_time]
            .into_iter()
            .flatten()
            .max();
        let stale_tag = match (sf.modified, start_ref) {
            (Some(m), Some(r)) if m + std::time::Duration::from_secs(120) < r => {
                format!(" [older than last start, modified {}]", rfc(m))
            }
            _ => String::new(),
        };
        let preview = out
            .notable
            .as_deref()
            .map(|r| {
                let flat: String = r.split_whitespace().collect::<Vec<_>>().join(" ");
                if flat.chars().count() > 200 {
                    let cut: String = flat.chars().take(197).collect();
                    format!("{cut}...")
                } else {
                    flat
                }
            })
            .filter(|p| !p.is_empty())
            .map(|p| format!("; last notable: {p}"))
            .unwrap_or_default();
        // errors and warnings from any time, and the lines around a stopped runtime (KR-4HAR), after the startup lines
        let mut also = String::new();
        if out.issues > 0 {
            let _ = write!(also, "; {}", plural(out.issues, "error or warning line", "error or warning lines"));
        }
        if let Some(at) = sf.stopped_at {
            let _ = write!(also, "; {} from around when its runtime stopped ({})", plural(out.stop, "line", "lines"), utc_time(at));
        }
        let _ = writeln!(
            ls,
            "ShroudForge log: {} in {SF_CLIENT_LOG_FILE}{also}{stale_tag}{preview}",
            plural(out.startup, "startup line", "startup lines")
        );
    }
    cx.add_tail("kiln/logs/eml.log", SMALL_LOG_MAX);
    // Kiln's per-minute step times of each world (core/src/tick.cpp; rewritten at every game start): whether a slow
    // session was slow inside the steps, between them (saves), or in Kiln's own Pre / Post (GitHub issue 39)
    cx.add_tail("kiln/logs/tick-stats.jsonl", TICK_STATS_MAX);
    // Native UI initialization and later player-menu visibility are separate addon paths; kiln.log alone cannot
    // distinguish them. Read only this bounded log, not the addon's key bindings or per-server mod settings.
    cx.add_tail("shroudlink_client.log", SMALL_LOG_MAX);
    xhl_core_logs(&mut cx, game);
    let proxy_ctx = ProxyBootCtx {
        proxy_log: proxy_log.is_some(),
        proxy_log_current,
        proxy_state: proxy_state.started.then_some(&proxy_state),
        proxy_time,
        proxy_started_at,
        kiln_log_boot: kiln_log_boot.as_ref(),
        kiln_log_time,
        game_log_time,
        proxies: &proxies,
        sf_client_log_included,
        now: Some(now),
    };
    check_not_loaded(&mut cx, install.as_ref(), dirs.as_ref(), receipt.is_some() || dinput8.as_ref().is_some_and(|d| d.kind == ProxyKind::Kiln),
        boot.as_ref(), boot_time, &proxy_ctx, &facts);
    if receipt.is_some() && facts.installed_build.as_ref().is_some_and(|b| !b.verified) {
        let short = facts.exe_sha.as_deref().map(|h| &h[..8.min(h.len())]).unwrap_or("?");
        cx.find("unknown-build", Level::Warning, crate::direct::unknown_build_sentence(short));
    }
    // the newest crash report
    match crate::logs::crash_reports(&game) {
        Ok(list) => {
            if let Some(c) = list.first() {
                let _ = writeln!(ls, "Crash report:  {} ({}, {} reports in all)", c.name, c.created, list.len());
                cx.find("crash", Level::Warning, format!("Kiln wrote a crash report on {}: {} ({} in all; the newest is in this report).", c.created, c.name, list.len()));
                cx.add_tail(&c.name, CRASH_MAX);
            }
        }
        Err(e) => cx.err("kiln/crash-reports", e.message),
    }
    // (owner 12-10) Kiln's small files and the listings before the game's log: a large log is cut, never them
    let early_state = add_early_files(&mut cx, game);
    if let Some(logs) = &game_logs {
        check_game_logs(&mut cx, &mut ls, game, logs);
    }
    // launcher.log belongs with Kiln's own logs, before other mods' logs and large state JSONs can fill TOTAL_MAX
    add_launcher_log(&mut cx, input, dirs.as_ref(), &facts);
    // the session before, after everything of the last start: where the budget ends early, this is cut before kiln.log
    match &kiln_prev_log_read {
        Some(Ok(Some((text, cut)))) => {
            let note = cut.then(|| format!("... (older lines left out: the last {} only)", crate::util::human_size(KILN_PREV_LOG_MAX)));
            cx.add_redacted(&format!("game/{KILN_PREV_LOG}"), redact(text, &prev_red), note.as_deref(), true);
        }
        Some(Err(e)) => cx.err(&format!("game/{KILN_PREV_LOG}"), format!("could not read: {e}")),
        _ => {}
    }
    // after Kiln's own logs and the crash report, so they never take TOTAL_MAX's room from those
    for name in OTHER_MOD_LOGS {
        if name == "shroudlink.log" {
            if let Some(read) = &shroudlink_log_read {
                cx.add_tail_result("game/shroudlink.log", read, SMALL_LOG_MAX);
            }
        } else {
            cx.add_tail(name, SMALL_LOG_MAX);
        }
    }
    folder_mod_logs(&mut cx, game);
    if facts.side != Some("server") {
        if let Some((sf, out)) = sf_finalized {
            let scope = if sf.truncated_read {
                format!("the last {}", crate::util::human_size(SF_CLIENT_LOG_SCAN_MAX))
            } else {
                "the file".into()
            };
            let stop = sf
                .stopped_at
                .map(|at| {
                    format!(
                        ", and the lines from {SF_STOP_BEFORE_SECS} s before to {SF_STOP_AFTER_SECS} s after its runtime stopped at {}",
                        utc_time(at)
                    )
                })
                .unwrap_or_default();
            let note = format!(
                "Filtered lines from shroudforge/logs/shroudforge-client.log: startup lines, errors and warnings{stop} ({} kept from {scope}; {} other or filtered lines omitted).",
                plural(out.kept, "line", "lines"),
                out.omitted,
            );
            cx.add_redacted(SF_CLIENT_LOG_FILE, out.body, Some(&note), true);
        } else if let Some(Err(e)) = &sf_client_log_read {
            cx.err(SF_CLIENT_LOG_FILE, format!("could not read: {e}"));
        }
    }
    check_auto_loot_double(&mut cx, game, profile.as_ref());
    // the profile's Kiln mods that need a newer Kiln (game::newer_mods_for_receipt, as on Play)
    if let Some(d) = dirs.as_ref() {
        let newer = crate::game::newer_mods_for_receipt(d, receipt.as_ref(), profile.as_ref().map(|p| p.id.as_str()));
        if !newer.is_empty() {
            cx.find("newer-mods", Level::Warning, format!("{} {} a newer Kiln than the one in the game: update Kiln on the launcher's Runtime page.",
                newer.iter().map(|m| m.id.as_str()).collect::<Vec<_>>().join(", "), if newer.len() == 1 { "needs" } else { "need" }));
        }
    }

    // the profile's mods made before the current game update (mod_age, as the Mods list's note); a note, never a refusal
    if let (Some(d), Some(i), Some(p)) = (dirs.as_ref(), install.as_ref(), profile.as_ref())
        && let Ok(full) = crate::profile::get(d, &p.id)
        && let (Some(g), named) = crate::mod_age::in_profile(d, i, &full)
        && !named.is_empty()
    {
        cx.find(crate::mod_age::FINDING, Level::Warning, crate::mod_age::sentence(&g, &named));
    }

    check_sf_mod_bundled_newer(&mut cx, game);

    // ---- raw files
    let mut state_files: Vec<String> = std::fs::read_dir(game.join(crate::paths::game::STATE))
        .into_iter()
        .flatten()
        .flatten()
        .filter(|e| e.file_type().is_ok_and(|t| t.is_file()))
        .map(|e| e.file_name().to_string_lossy().into_owned())
        .filter(|n| (n.ends_with(".json") && !n.starts_with('.')) || format!("kiln/state/{n}") == OVERLAY_GUARD)
        .filter(|n| !early_state.contains(n))
        .collect();
    state_files.sort();
    for n in state_files {
        cx.add_file(&format!("kiln/state/{n}"));
    }
    // Kiln's interpreter: the launch plans kiln-manage pinned and kiln-eml's ownership and clean-up
    // records (what its startup pass published or left to clean), the newest three of each, read like the state files
    // (bounded, JSON redacted); no package bytes
    for dir in ["kiln/launch-plans", "kiln/eml/ownership"] {
        let mut files: Vec<(std::time::SystemTime, String)> = std::fs::read_dir(game.join(dir))
            .into_iter()
            .flatten()
            .flatten()
            .filter(|e| e.file_type().is_ok_and(|t| t.is_file()))
            .filter_map(|e| {
                let n = e.file_name().to_string_lossy().into_owned();
                (n.ends_with(".json") && !n.starts_with('.'))
                    .then(|| (e.metadata().and_then(|m| m.modified()).unwrap_or(std::time::UNIX_EPOCH), n))
            })
            .collect();
        files.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| a.1.cmp(&b.1)));
        for (_, n) in files.into_iter().take(3) {
            cx.add_file(&format!("{dir}/{n}"));
        }
    }
    greeneye_logs(&mut cx, &game, install.as_ref(), dirs.as_ref());
    for (name, why) in &mod_logs.skipped {
        cx.err(name, why);
    }
    for (name, text, cut, max) in &mod_logs.files {
        let note = cut.then(|| format!("... (older lines left out: the last {} only)", crate::util::human_size(*max)));
        cx.add_log_text(name, text, note.as_deref());
    }

    let cl = compat_layers_section(&mut cx, input, game);
    let mut body = String::new();
    let _ = writeln!(body, "\n== Game ==\n{g}\n== Kiln in the game ==\n{k}\n== Profile ==\n{pr}\n== The last start ==\n{ls}");
    if let Some(cl) = cl {
        let _ = writeln!(body, "== Windows compatibility settings ==\n{cl}");
    }
    finish(cx, s, sys, body, input, dirs.as_ref(), &tool, now, &facts)
}

/// (0.2.0-dev.33.17, MrIngramm) summary.txt's "Windows compatibility settings": the Compatibility-tab values
/// (`AppCompatFlags\Layers`, HKCU and HKLM) of programs in the game folder and of the launcher, with their text (paths
/// redacted with the rest of summary.txt), and the finding `compat-run-as-admin` when one says "run as administrator".
/// None (no section): not Windows and none given.
fn compat_layers_section(cx: &mut Ctx<'_>, input: &ReportInput, game: &Path) -> Option<String> {
    use crate::compat_layers::{self as cl, Scope};
    #[cfg(windows)]
    let read = || Some(cl::read());
    #[cfg(not(windows))]
    let read = || None;
    let all = match input.compat_layers.clone().or_else(read)? {
        Ok(all) => all,
        Err(why) => return Some(format!("could not be read: {why}\n")),
    };
    let launcher = std::env::current_exe().ok();
    let layers = cl::concerning(all, game, launcher.as_deref());
    if layers.is_empty() {
        return Some("none for the game folder's programs or the launcher\n".into());
    }
    let mut out = String::new();
    for l in &layers {
        let whose = match l.scope {
            Scope::User => "this account",
            Scope::AllUsers => "all users",
        };
        let _ = writeln!(out, "{} ({whose}) {}: {}{}", l.scope.hive(), l.path, l.value,
            if l.run_as_admin() { "  <- runs it as administrator" } else { "" });
    }
    let admin: Vec<&cl::Layer> = layers.iter().filter(|l| l.run_as_admin()).collect();
    if !admin.is_empty() {
        let names = cl::programs(&admin);
        let names = match names.split_last() {
            Some((last, [])) => last.to_string(),
            Some((last, rest)) => format!("{} and {last}", rest.join(", ")),
            None => String::new(),
        };
        let each: Vec<String> = admin.iter().map(|l| format!("{} ({}: {})", l.path, match l.scope {
            Scope::User => "for this account",
            Scope::AllUsers => "for all users",
        }, cl::untick_advice(l))).collect();
        cx.find("compat-run-as-admin", Level::Warning, format!(
            "Windows is set to run {names} as administrator. A game that runs without administrator rights can't start a \
             program set that way (Windows error 740): before Kiln 0.2.0-dev.33.17 this stopped ShroudForge's Modloader \
             and World Editor windows and its keyboard helper, which Kiln now starts anyway. To change it: {}.",
            each.join("; ")));
    }
    Some(out)
}

/// Facts the short summary and the checks share.
#[derive(Debug, Default)]
struct Facts {
    side: Option<&'static str>,
    platform: Option<Platform>,
    build: Option<String>,
    exe_sha: Option<String>,
    installed_build: Option<InstalledBuild>,
    last_start_build: Option<LastStartBuild>,
    kiln: Option<String>,
    proton: Option<String>,
    override_missing: bool,
    /// The last start under Proton did not load Kiln's dinput8.dll: " (its time)", or "" when the time is unknown.
    override_not_loaded: Option<String>,
    /// Whether an explicit dinput8 override is already configured, not whether the runner needs one.
    has_dinput8_override: bool,
    override_advice: Option<String>,
    /// The launcher starts this client directly (direct.rs), not through Steam.
    direct: bool,
    running: bool,
    running_pid: Option<u32>,
    running_started: Option<SystemTime>,
    prefer_system32: PreferSystem32Report,
    profile: Option<String>,
    profile_broken: bool,
    last_start: Option<String>,
    /// Mods on in the active profile (every kind).
    mods_on: Option<usize>,
    /// The game folder, for the launcher.log check of a blocked install (`install-blocked`).
    game: Option<PathBuf>,
    /// When the receipt was written last (an install, update or Repair that worked), Unix seconds.
    receipt_at: Option<i64>,
    /// Sanitized webview runtime version (e.g. `WebView2 v131.0.2903.112`, `WebKitGTK v2.50.4`).
    webview_version: Option<String>,
    /// Sanitized active keyboard layout (e.g. `00000409 (hkl 0x04090409)`, `us`, `de (nodeadkeys)`).
    keyboard_layout: Option<String>,
}

// ---------------------------------------------------------------- the definition phase (boot.json "boot")

const BOOT_JSON_MAX: u64 = 8 << 20;
const BOOT_CAUSES_MAX: usize = 5;

/// What the definition phase (Mod.OnBoot's content) refused at the last start: the causes, not the mods that fell with
/// them ("GenerationAborted"). Every stopped start (boot.json `boot.exitCode`) is a problem finding at the top of the
/// report, naming the mod, its cleaned message, and what to do; a refusal the start went on without is a warning.
/// KR-Q5EY: two boot mods set one field (0x4B01); KR-GYU5: a required boot mod's OnBoot threw (CallbackFailed, 0x4B01).
fn boot_refusal(game: &Path) -> Option<(Level, String)> {
    let bytes = read_plain_bounded(&game.join(crate::paths::game::BOOT_JSON), BOOT_JSON_MAX)?;
    let v: serde_json::Value = serde_json::from_slice(&bytes).ok()?;
    let boot = v.get("boot")?;
    let stopped = boot.get("exitCode").is_some_and(|c| !c.is_null() && c.as_u64() != Some(0));
    let issues = crate::stopped_start::boot_issues(boot);
    let mut causes: Vec<String> = Vec::new();
    let mut any_needs_action = false;
    for i in &issues {
        let cause = match (&i.mod_id, &i.other_mod, &i.conflict_field) {
            (Some(one), Some(other), Some(field)) => format!("{one} and {other} both change the same value of the game ({field}), \
                and Kiln does not combine two mods on one value: switch one of them off"),
            (Some(one), _, _) => {
                any_needs_action = true;
                format!("{one}: {}", i.message)
            }
            (None, _, _) => {
                any_needs_action = true;
                i.message.clone()
            }
        };
        if !causes.contains(&cause) {
            causes.push(cause);
        }
    }
    if causes.is_empty() {
        if !stopped {
            return None;
        }
        let fallback = boot.get("stop").and_then(|s| s.get("reason")).and_then(serde_json::Value::as_str)
            .or_else(|| boot.get("reason").and_then(serde_json::Value::as_str))
            .and_then(|s| clean_build_text(s, 400))
            .unwrap_or_else(|| "a required boot mod or service refused the start".to_string());
        return Some((Level::Problem, format!(
            "Kiln stopped the last start before the game's main menu, so no save was loaded: {fallback}. Correct that setting or switch the mod off."
        )));
    }
    let more = if causes.len() > BOOT_CAUSES_MAX { "; ..." } else { "" };
    causes.truncate(BOOT_CAUSES_MAX);
    let causes = causes.join("; ");
    let dot = if causes.ends_with('.') || !more.is_empty() { "" } else { "." };
    Some(if stopped {
        let action = if any_needs_action { " Correct that setting or switch the mod off." } else { "" };
        (Level::Problem, format!("Kiln stopped the last start before the game's main menu, so no save was loaded: {causes}{more}{dot}{action}"))
    } else {
        (Level::Warning, format!("Kiln left out mod content at the last start: {causes}{more}{dot}"))
    })
}

// ---------------------------------------------------------------- build verification and build packs

/// The state of Kiln's built-in `kiln/sigdb/builds/<side>/<sha256>.json` file.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum OwnRecord {
    Missing,
    Verified,
    Unverified,
    Invalid,
}

/// `buildPack` section from `kiln/state/boot.json` (written by native/core/src/boot.cpp since 0.2.0-dev.32.15).
#[derive(Debug, Clone, Default)]
struct BootBuildPack {
    id: Option<String>,
    created: Option<String>,
    reason: Option<String>,
    skipped: Vec<SkippedBuildPack>,
}

const PACK_SMALL_MAX: u64 = 1 << 20;
const PACK_FOLDERS_MAX: usize = 64;
const PACK_SKIPPED_MAX: usize = 8;

fn read_plain_bounded(path: &Path, max: u64) -> Option<Vec<u8>> {
    match head(path, max) {
        Ok(Some((bytes, false))) => Some(bytes),
        _ => None,
    }
}

fn is_hex64(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| b.is_ascii_hexdigit())
}

fn is_hex64_lower(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

fn created_ok(s: &str) -> bool {
    const SHAPE: &[u8] = b"dddd-dd-ddTdd:dd:ddZ";
    s.len() == SHAPE.len()
        && s.bytes()
            .zip(SHAPE.iter())
            .all(|(c, &w)| if w == b'd' { c.is_ascii_digit() } else { c == w })
}

fn clean_build_text(s: &str, max_chars: usize) -> Option<String> {
    let cleaned: String = s.chars().map(|c| if c.is_control() { ' ' } else { c }).collect();
    let trimmed = cleaned.trim();
    (!trimmed.is_empty()).then(|| trimmed.chars().take(max_chars).collect())
}

fn overlay_remove_ok(remove: &serde_json::Value) -> bool {
    const SECTIONS: [&str; 6] = ["symbols", "constants", "features", "sigs", "sites", "structs"];
    let Some(obj) = remove.as_object() else { return false };
    obj.iter().all(|(k, v)| {
        SECTIONS.contains(&k.as_str())
            && v.as_array().is_some_and(|arr| arr.iter().all(serde_json::Value::is_string))
    })
}

/// Parses JSON while rejecting duplicate object keys at every nesting level (matching `packs.cpp::parse_unique`).
fn parse_unique_json(bytes: &[u8]) -> Option<serde_json::Value> {
    use serde::de::{self, DeserializeSeed, MapAccess, SeqAccess, Visitor};
    use serde_json::Value;
    use std::collections::HashSet;
    use std::fmt;

    struct UniqueSeed;
    impl<'de> DeserializeSeed<'de> for UniqueSeed {
        type Value = Value;
        fn deserialize<D: de::Deserializer<'de>>(self, deserializer: D) -> Result<Value, D::Error> {
            deserializer.deserialize_any(UniqueVisitor)
        }
    }
    struct UniqueVisitor;
    impl<'de> Visitor<'de> for UniqueVisitor {
        type Value = Value;
        fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
            f.write_str("JSON with unique object keys")
        }
        fn visit_bool<E>(self, v: bool) -> Result<Value, E> { Ok(Value::Bool(v)) }
        fn visit_i64<E>(self, v: i64) -> Result<Value, E> { Ok(Value::Number(v.into())) }
        fn visit_u64<E>(self, v: u64) -> Result<Value, E> { Ok(Value::Number(v.into())) }
        fn visit_f64<E: de::Error>(self, v: f64) -> Result<Value, E> {
            serde_json::Number::from_f64(v).map(Value::Number).ok_or_else(|| de::Error::custom("non-finite float"))
        }
        fn visit_str<E>(self, v: &str) -> Result<Value, E> { Ok(Value::String(v.to_owned())) }
        fn visit_string<E>(self, v: String) -> Result<Value, E> { Ok(Value::String(v)) }
        fn visit_unit<E>(self) -> Result<Value, E> { Ok(Value::Null) }
        fn visit_none<E>(self) -> Result<Value, E> { Ok(Value::Null) }
        fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Value, A::Error> {
            let mut out = Vec::new();
            while let Some(v) = seq.next_element_seed(UniqueSeed)? {
                out.push(v);
            }
            Ok(Value::Array(out))
        }
        fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Value, A::Error> {
            let mut seen = HashSet::new();
            let mut out = serde_json::Map::new();
            while let Some(k) = map.next_key::<String>()? {
                if !seen.insert(k.clone()) {
                    return Err(de::Error::custom("duplicate JSON key"));
                }
                let v = map.next_value_seed(UniqueSeed)?;
                out.insert(k, v);
            }
            Ok(Value::Object(out))
        }
    }
    let mut de = serde_json::Deserializer::from_slice(bytes);
    let val = UniqueSeed.deserialize(&mut de).ok()?;
    de.end().ok()?;
    Some(val)
}

/// Validates Kiln's own `kiln/sigdb/builds/<side>/<sha>.json`: filename alone never suffices — the JSON must be a
/// regular non-symlink object naming `sha` and `side` (when `side` is present) and matching `direct::known_in_game`.
fn inspect_own_record(game: &Path, side: &str, sha: &str) -> OwnRecord {
    let path = game.join("kiln/sigdb/builds").join(side).join(format!("{sha}.json"));
    let meta = match std::fs::symlink_metadata(&path) {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return OwnRecord::Missing,
        Err(_) => return OwnRecord::Invalid,
        Ok(m) => m,
    };
    if crate::quick::import_is_link(&meta)
        || !meta.is_file()
        || meta.len() > crate::buildpacks::MAX_FILE
        || crate::engine_mods::refuse_symlink_path(game, &path).is_err()
    {
        return OwnRecord::Invalid;
    }
    let Some(bytes) = read_plain_bounded(&path, crate::buildpacks::MAX_FILE) else {
        return OwnRecord::Invalid;
    };
    let Ok(v) = serde_json::from_slice::<serde_json::Value>(&bytes) else {
        return OwnRecord::Invalid;
    };
    let Some(obj) = v.as_object() else {
        return OwnRecord::Invalid;
    };
    if obj.get("sha256").and_then(serde_json::Value::as_str) != Some(sha) {
        return OwnRecord::Invalid;
    }
    if obj.get("side").is_some_and(|s| s.as_str() != Some(side)) {
        return OwnRecord::Invalid;
    }
    match obj.get("verified") {
        Some(serde_json::Value::Bool(true)) => {
            if crate::direct::known_in_game(game, side, sha) == Some(true) {
                OwnRecord::Verified
            } else {
                OwnRecord::Invalid
            }
        }
        Some(serde_json::Value::Bool(false)) | None => OwnRecord::Unverified,
        Some(_) => OwnRecord::Invalid,
    }
}

/// "+YYYYMMDD.<git>" -> "YYYYMMDD", matching `native/core/src/packs.cpp::stamp_day`.
fn kiln_stamp_day(version: &str) -> Option<&str> {
    let after = version.split_once('+')?.1;
    let day = after.get(..8)?;
    (day.bytes().all(|b| b.is_ascii_digit()) && after.as_bytes().get(8) == Some(&b'.')).then_some(day)
}

fn pack_later_than_kiln(created: &str, kiln: &str) -> bool {
    let Some(day) = kiln_stamp_day(kiln) else { return false };
    let compact = created.replace('-', "");
    compact.get(..8).is_some_and(|c| c > day)
}

/// Validates one installed pack folder directly against `native/core/src/packs.cpp::check_pack` (bounded reads,
/// symlink refusal, manifest/file hashes, unique-key JSON, regmap/overlay structural rules, no unlisted files).
/// Returns `Some((created, verified))` when valid for `(side, sha, running)`.
fn check_installed_pack(
    game: &Path,
    pack_dir: &Path,
    folder: &str,
    side: &str,
    sha: &str,
    running: &crate::semver::SemVersion,
) -> Option<(String, bool)> {
    use serde_json::Value;

    if !crate::buildpacks::id_ok(folder) {
        return None;
    }
    crate::engine_mods::refuse_symlink_path(game, pack_dir).ok()?;
    let dir_meta = std::fs::symlink_metadata(pack_dir).ok()?;
    if !dir_meta.is_dir() || crate::quick::import_is_link(&dir_meta) {
        return None;
    }

    let inst_path = pack_dir.join("installed.json");
    crate::engine_mods::refuse_symlink_path(pack_dir, &inst_path).ok()?;
    let inst_bytes = read_plain_bounded(&inst_path, PACK_SMALL_MAX)?;
    let inst: Value = serde_json::from_slice(&inst_bytes).ok()?;
    let inst_obj = inst.as_object()?;
    if inst_obj.get("format").and_then(Value::as_u64) != Some(1) {
        return None;
    }
    let entry = inst_obj.get("entry")?.as_object()?;
    if entry.get("id").and_then(Value::as_str) != Some(folder) {
        return None;
    }
    if entry.get("withdrawn").and_then(Value::as_bool) != Some(false) {
        return None;
    }
    let want_manifest_sha = entry.get("manifest_sha256").and_then(Value::as_str).filter(|s| is_hex64_lower(s))?;

    let manifest_path = pack_dir.join("kiln-pack.json");
    crate::engine_mods::refuse_symlink_path(pack_dir, &manifest_path).ok()?;
    let mbytes = read_plain_bounded(&manifest_path, PACK_SMALL_MAX)?;
    if crate::hash::sha256_hex(&mbytes) != want_manifest_sha {
        return None;
    }
    let m: Value = serde_json::from_slice(&mbytes).ok()?;
    let mo = m.as_object()?;
    if mo.get("format").and_then(Value::as_u64) != Some(1)
        || mo.get("id").and_then(Value::as_str) != Some(folder)
    {
        return None;
    }
    let created = mo.get("created").and_then(Value::as_str)?;
    if !created_ok(created) || entry.get("created").and_then(Value::as_str) != Some(created) {
        return None;
    }
    let kiln_val = mo.get("kiln").filter(|k| k.is_object())?;
    if entry.get("kiln") != Some(kiln_val) {
        return None;
    }
    let ko = kiln_val.as_object()?;
    let vlo = crate::semver::SemVersion::try_parse(ko.get("min").and_then(Value::as_str)?)?;
    let vhi = crate::semver::SemVersion::try_parse(ko.get("max").and_then(Value::as_str)?)?;
    if running.compare(&vlo).is_lt() || running.compare(&vhi).is_gt() {
        return None;
    }
    let builds = mo.get("builds").and_then(Value::as_array)?;
    let lists_build = builds.iter().any(|b| {
        b.as_object().is_some_and(|o| {
            o.get("side").and_then(Value::as_str) == Some(side)
                && o.get("sha256").and_then(Value::as_str) == Some(sha)
        })
    });
    if !lists_build {
        return None;
    }
    let files = mo.get("files").and_then(Value::as_array)?;
    if files.len() > crate::buildpacks::MAX_FILES {
        return None;
    }

    let record_rel = format!("sigdb/builds/{side}/{sha}.json");
    let overlay_rel = format!("sigdb/overlay/{side}.json");
    let regmap_rel = format!("regmap/{side}/{sha}.json");
    let engine_prefix = format!("sigdb/engine/{side}/");
    let mut listed = std::collections::HashSet::new();
    let mut record_verified: Option<bool> = None;

    for f in files {
        let fo = f.as_object()?;
        let path = fo.get("path").and_then(Value::as_str)?;
        if !crate::buildpacks::allowed_path(path) || path == "kiln-pack.json" || !listed.insert(path) {
            return None;
        }
        let want_sha = fo.get("sha256").and_then(Value::as_str).filter(|s| is_hex64_lower(s))?;
        let want_size = fo.get("size").and_then(Value::as_u64).filter(|&n| n <= crate::buildpacks::MAX_FILE)?;
        if path != record_rel && path != overlay_rel && path != regmap_rel && !path.starts_with(&engine_prefix) {
            continue;
        }
        let full = rel(pack_dir, path);
        crate::engine_mods::refuse_symlink_path(pack_dir, &full).ok()?;
        let bytes = read_plain_bounded(&full, crate::buildpacks::MAX_FILE)?;
        if bytes.len() as u64 != want_size || crate::hash::sha256_hex(&bytes) != want_sha {
            return None;
        }
        if path == record_rel {
            let rec = parse_unique_json(&bytes)?;
            let ro = rec.as_object()?;
            if ro.get("sha256").and_then(Value::as_str) != Some(sha)
                || ro.get("side").is_some_and(|s| s.as_str() != Some(side))
            {
                return None;
            }
            record_verified = Some(ro.get("verified").and_then(Value::as_bool) == Some(true));
        } else if path == regmap_rel {
            let rm = parse_unique_json(&bytes)?;
            let rmo = rm.as_object()?;
            if rmo.get("exeSha256").and_then(Value::as_str) != Some(sha)
                || rmo.get("side").and_then(Value::as_str) != Some(side)
                || rmo.contains_key("markedLocally")
            {
                return None;
            }
        } else if path == overlay_rel {
            let ov = parse_unique_json(&bytes)?;
            let ovo = ov.as_object()?;
            if ovo.get("format").and_then(Value::as_u64) != Some(1)
                || ovo.get("overlay").and_then(Value::as_u64) != Some(1)
                || ovo.get("side").is_some_and(|s| s.as_str() != Some(side))
                || ovo.get("remove").is_some_and(|r| !overlay_remove_ok(r))
            {
                return None;
            }
        }
    }

    let verified = record_verified?;
    for extra in [&overlay_rel, &regmap_rel] {
        let full = rel(pack_dir, extra);
        crate::engine_mods::refuse_symlink_path(pack_dir, &full).ok()?;
        if !listed.contains(extra.as_str()) && std::fs::symlink_metadata(&full).is_ok() {
            return None;
        }
    }
    let engine_dir = rel(pack_dir, &format!("sigdb/engine/{side}"));
    crate::engine_mods::refuse_symlink_path(pack_dir, &engine_dir).ok()?;
    if let Ok(md) = std::fs::symlink_metadata(&engine_dir) {
        if crate::quick::import_is_link(&md) || !md.is_dir() {
            return None;
        }
        let rd = std::fs::read_dir(&engine_dir).ok()?;
        for item in rd {
            let item = item.ok()?;
            let name = item.file_name().to_string_lossy().into_owned();
            let candidate = format!("{engine_prefix}{name}");
            if !listed.contains(candidate.as_str()) {
                return None;
            }
        }
    }
    Some((created.to_string(), verified))
}

/// Evaluates installed build support following `direct::known_in_game` for built-in records and
/// `native/core/src/packs.cpp::select` for installed build packs (bounded, symlink-refusing, 64-folder cap).
fn select_installed_build(
    game: &Path,
    side: &str,
    steam_build: Option<String>,
    sha: &str,
    kiln_version: Option<&str>,
) -> (InstalledBuild, OwnRecord) {
    let own = inspect_own_record(game, side, sha);
    if own == OwnRecord::Verified {
        return (
            InstalledBuild {
                side: side.to_string(),
                steam_build,
                exe_sha256: sha.to_string(),
                verified: true,
                source: BuildSource::BuiltIn,
                pack_id: None,
                pack_created: None,
            },
            own,
        );
    }

    if let Some(kiln) = kiln_version
        && let Some(running) = crate::semver::SemVersion::try_parse(kiln)
    {
        let packs_root = game.join(crate::buildpacks::PACKS_DIR);
        if crate::engine_mods::refuse_symlink_path(game, &packs_root).is_ok()
            && let Ok(root_md) = std::fs::symlink_metadata(&packs_root)
            && root_md.is_dir()
            && !crate::quick::import_is_link(&root_md)
            && let Ok(rd) = std::fs::read_dir(&packs_root)
        {
            let mut folders: Vec<(String, PathBuf)> = Vec::new();
            for entry in rd.flatten() {
                let name = entry.file_name().to_string_lossy().into_owned();
                if name.is_empty() || name.starts_with('.') {
                    continue;
                }
                let path = entry.path();
                let Ok(md) = std::fs::symlink_metadata(&path) else { continue };
                if !md.is_dir() || crate::quick::import_is_link(&md) {
                    continue;
                }
                folders.push((name, path));
            }
            folders.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
            folders.truncate(PACK_FOLDERS_MAX);

            let mut best: Option<(String, String, bool)> = None;
            for (folder, dir) in folders {
                let Some((created, verified)) = check_installed_pack(game, &dir, &folder, side, sha, &running) else {
                    continue;
                };
                if best
                    .as_ref()
                    .is_none_or(|(bid, bcreated, _)| (created.as_str(), folder.as_str()) > (bcreated.as_str(), bid.as_str()))
                {
                    best = Some((folder, created, verified));
                }
            }
            if let Some((id, created, verified)) = best {
                let allowed = own == OwnRecord::Missing || pack_later_than_kiln(&created, kiln);
                if allowed {
                    return (
                        InstalledBuild {
                            side: side.to_string(),
                            steam_build,
                            exe_sha256: sha.to_string(),
                            verified,
                            source: BuildSource::Pack,
                            pack_id: Some(id),
                            pack_created: Some(created),
                        },
                        own,
                    );
                }
            }
        }
    }

    let source = match own {
        OwnRecord::Unverified => BuildSource::BuiltIn,
        OwnRecord::Missing | OwnRecord::Invalid | OwnRecord::Verified => BuildSource::None,
    };
    (
        InstalledBuild {
            side: side.to_string(),
            steam_build,
            exe_sha256: sha.to_string(),
            verified: false,
            source,
            pack_id: None,
            pack_created: None,
        },
        own,
    )
}

fn installed_known_line(b: &InstalledBuild, own: OwnRecord) -> String {
    match (b.source, b.verified) {
        (BuildSource::BuiltIn, true) => "yes (verified built-in build record)".into(),
        (BuildSource::Pack, true) => {
            let id = b.pack_id.as_deref().unwrap_or("?");
            match b.pack_created.as_deref() {
                Some(c) => format!("yes (verified build pack {id}, created {c})"),
                None => format!("yes (verified build pack {id})"),
            }
        }
        (BuildSource::Pack, false) => {
            let id = b.pack_id.as_deref().unwrap_or("?");
            match b.pack_created.as_deref() {
                Some(c) => format!("no (build pack {id}, created {c}, not verified)"),
                None => format!("no (build pack {id}, not verified)"),
            }
        }
        (BuildSource::BuiltIn, false) => "no (built-in build record, not verified)".into(),
        (BuildSource::None, _) if own == OwnRecord::Invalid => {
            "no (no valid build record: built-in file is unreadable or does not match this exe/side)".into()
        }
        (BuildSource::None, _) => "no (no build record)".into(),
    }
}

fn read_boot_build_pack(game: &Path) -> Option<BootBuildPack> {
    let boot_path = game.join(crate::paths::game::BOOT_JSON);
    crate::engine_mods::refuse_symlink_path(game, &boot_path).ok()?;
    let bytes = read_plain_bounded(&boot_path, FILE_MAX)?;
    let v: serde_json::Value = serde_json::from_slice(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes)).ok()?;
    let bp = v.get("buildPack")?.as_object()?;
    let str_opt = |k: &str, max: usize| bp.get(k).and_then(serde_json::Value::as_str).and_then(|s| clean_build_text(s, max));
    let skipped = bp
        .get("skipped")
        .and_then(serde_json::Value::as_array)
        .into_iter()
        .flatten()
        .filter_map(|item| {
            let o = item.as_object()?;
            let id = o.get("id")?.as_str().and_then(|s| clean_build_text(s, 128))?;
            let reason = o.get("reason").and_then(serde_json::Value::as_str).and_then(|s| clean_build_text(s, 256)).unwrap_or_default();
            Some(SkippedBuildPack { id, reason })
        })
        .take(PACK_SKIPPED_MAX)
        .collect();
    Some(BootBuildPack {
        id: str_opt("id", 128),
        created: str_opt("created", 64),
        reason: str_opt("reason", 512),
        skipped,
    })
}

fn boot_last_build(b: &crate::state::BootJson, bp: Option<&BootBuildPack>) -> LastStartBuild {
    let side = Some(match b.side {
        crate::manifest::RunSide::Client => "client".to_string(),
        crate::manifest::RunSide::Server => "server".to_string(),
    });
    let exe_sha256 = b
        .exe
        .as_ref()
        .and_then(|e| e.sha256.as_deref())
        .map(str::trim)
        .filter(|s| is_hex64(s))
        .map(|s| s.to_ascii_lowercase());
    let verified = b.exe.as_ref().and_then(|e| e.verified);
    let pack_id = bp.and_then(|p| p.id.clone());
    let pack_created = bp.and_then(|p| p.created.clone());
    let pack_reason = bp.and_then(|p| p.reason.clone());
    let pack_skipped = bp.map(|p| p.skipped.clone()).unwrap_or_default();
    let source = if pack_id.is_some() {
        Some(BuildSource::Pack)
    } else if verified == Some(true) {
        Some(BuildSource::BuiltIn)
    } else {
        None
    };
    LastStartBuild {
        from: "boot.json".into(),
        side,
        exe_sha256,
        verified,
        source,
        pack_id,
        pack_created,
        pack_reason,
        pack_skipped,
        matches_installed: false,
        differences: Vec::new(),
    }
}

/// Parses build/pack evidence from the last boot section of `kiln.log` only (from the final `Kiln ... starting` line).
fn kiln_log_last_build(text: &str) -> Option<LastStartBuild> {
    let lines: Vec<&str> = text.lines().collect();
    let start = lines.iter().rposition(|l| {
        crate::logs::parse_line(l).is_some_and(|p| p.source == "kiln" && p.message.starts_with("Kiln ") && p.message.contains(" starting"))
    })?;
    let mut side: Option<String> = None;
    let mut exe_sha256: Option<String> = None;
    let mut verified: Option<bool> = None;
    let mut pack_id: Option<String> = None;
    let mut pack_created: Option<String> = None;
    let mut pack_reason: Option<String> = None;
    let mut pack_skipped: Vec<SkippedBuildPack> = Vec::new();
    for l in &lines[start..] {
        let Some(p) = crate::logs::parse_line(l) else { continue };
        if p.source != "kiln" {
            continue;
        }
        let m = p.message.as_str();
        if let Some(rest) = m.strip_prefix("side: ") {
            if let Some(w) = rest.split_whitespace().next()
                && matches!(w, "client" | "server")
            {
                side = Some(w.to_string());
            }
        } else if let Some(rest) = m.strip_prefix("config: \"")
            && let Some((s, _)) = rest.split_once("\" section:")
            && matches!(s, "client" | "server")
        {
            side.get_or_insert_with(|| s.to_string());
        } else if let Some(rest) = m.strip_prefix("build pack: ") {
            if let Some(inner) = rest.strip_prefix("none (").and_then(|s| s.strip_suffix(')')) {
                pack_id = None;
                pack_created = None;
                pack_reason = clean_build_text(inner, 512);
            } else if rest == "none" {
                pack_id = None;
                pack_created = None;
            } else {
                pack_reason = clean_build_text(rest, 512);
                if let Some(at) = rest.find("build pack ") {
                    let after = &rest[at + "build pack ".len()..];
                    if let Some((id, tail)) = after.split_once(" (")
                        && crate::buildpacks::id_ok(id)
                        && let Some((created, _)) = tail.split_once(')')
                        && created_ok(created)
                    {
                        pack_id = Some(id.to_string());
                        pack_created = Some(created.to_string());
                    }
                }
            }
        } else if let Some(rest) = m.strip_prefix("build pack ")
            && let Some((id, why)) = rest.split_once(" is not used: ")
            && pack_skipped.len() < PACK_SKIPPED_MAX
        {
            if let Some(id) = clean_build_text(id, 128) {
                let reason = clean_build_text(why, 256).unwrap_or_default();
                pack_skipped.push(SkippedBuildPack { id, reason });
            }
        } else if let Some(rest) = m.strip_prefix("build ")
            && let Some((hash, verdict)) = rest.split_once(": ")
            && is_hex64(hash)
        {
            exe_sha256 = Some(hash.to_ascii_lowercase());
            let v = verdict.trim_end();
            if v.ends_with(" [client]") {
                side = Some("client".into());
            } else if v.ends_with(" [server]") {
                side = Some("server".into());
            }
            let bare = v.strip_suffix(" [client]").or_else(|| v.strip_suffix(" [server]")).unwrap_or(v).trim_end();
            if bare == "verified" {
                verified = Some(true);
            } else if bare.starts_with("UNVERIFIED") || bare.eq_ignore_ascii_case("unverified") {
                verified = Some(false);
            }
        } else if let Some(rest) = m.strip_prefix("safe idle: build ")
            && let Some((hash, tail)) = rest.split_once(' ')
            && is_hex64(hash)
            && tail.starts_with("is not verified")
        {
            exe_sha256.get_or_insert_with(|| hash.to_ascii_lowercase());
            verified.get_or_insert(false);
        } else if let Some(rest) = m.strip_prefix("This game version is not verified by Kiln yet (build ")
            && let Some((hash, _)) = rest.split_once(").")
            && is_hex64(hash)
        {
            exe_sha256.get_or_insert_with(|| hash.to_ascii_lowercase());
            verified.get_or_insert(false);
        }
    }
    if exe_sha256.is_none() && verified.is_none() && pack_id.is_none() && pack_reason.is_none() && pack_skipped.is_empty() {
        return None;
    }
    let source = if pack_id.is_some() {
        Some(BuildSource::Pack)
    } else if verified == Some(true) {
        Some(BuildSource::BuiltIn)
    } else {
        None
    };
    Some(LastStartBuild {
        from: "kiln.log".into(),
        side,
        exe_sha256,
        verified,
        source,
        pack_id,
        pack_created,
        pack_reason,
        pack_skipped,
        matches_installed: false,
        differences: Vec::new(),
    })
}

fn build_source_label(source: BuildSource) -> &'static str {
    match source {
        BuildSource::BuiltIn => "built-in build record",
        BuildSource::Pack => "build pack",
        BuildSource::None => "no build record",
    }
}

fn compare_last_start(last: &mut LastStartBuild, installed: Option<&InstalledBuild>) {
    last.differences.clear();
    let Some(inst) = installed else {
        last.differences.push("current game executable could not be inspected".into());
        last.matches_installed = false;
        return;
    };
    if let Some(ls) = last.side.as_deref()
        && ls != inst.side
    {
        last.differences.push(format!("last start was {ls}, installed game is {}", inst.side));
    }
    if let Some(lh) = last.exe_sha256.as_deref()
        && !lh.eq_ignore_ascii_case(&inst.exe_sha256)
    {
        let l8: String = lh.chars().take(8).collect();
        let i8: String = inst.exe_sha256.chars().take(8).collect();
        last.differences.push(format!("last start ran exe {l8}, installed exe is {i8}"));
    }
    if let Some(lv) = last.verified
        && lv != inst.verified
    {
        last.differences.push(format!(
            "last start was {}, installed data is {}",
            if lv { "verified" } else { "not verified" },
            if inst.verified { "verified" } else { "not verified" }
        ));
    }
    if last.pack_id != inst.pack_id {
        let skipped_selected = inst
            .pack_id
            .as_deref()
            .and_then(|ip| last.pack_skipped.iter().find(|s| s.id == ip));
        let msg = match (last.pack_id.as_deref(), inst.pack_id.as_deref(), skipped_selected) {
            (Some(lp), Some(ip), Some(sk)) if !sk.reason.is_empty() => format!(
                "last start used build pack {lp} (skipped {ip}: {}), installed data selects build pack {ip}",
                sk.reason
            ),
            (Some(lp), Some(ip), _) => format!("last start used build pack {lp}, installed data selects build pack {ip}"),
            (Some(lp), None, _) => format!("last start used build pack {lp}, installed data selects {}", build_source_label(inst.source)),
            (None, Some(ip), Some(sk)) if !sk.reason.is_empty() => format!(
                "last start skipped build pack {ip} ({}), installed data selects build pack {ip}",
                sk.reason
            ),
            (None, Some(ip), _) => format!("last start used no build pack, installed data selects build pack {ip}"),
            (None, None, _) => String::new(),
        };
        if !msg.is_empty() {
            last.differences.push(msg);
        }
    } else {
        if let (Some(lp), Some(ip)) = (last.pack_id.as_deref(), inst.pack_id.as_deref())
            && lp == ip
            && let (Some(lc), Some(ic)) = (last.pack_created.as_deref(), inst.pack_created.as_deref())
            && lc != ic
        {
            last.differences.push(format!("last start used build pack {lp} ({lc}), installed pack {ip} was created {ic}"));
        }
        if let Some(ls) = last.source
            && ls != inst.source
        {
            last.differences.push(format!(
                "last start used {}, installed data selects {}",
                build_source_label(ls),
                build_source_label(inst.source)
            ));
        }
    }
    last.matches_installed = last.differences.is_empty();
}

fn redact_report_build(b: &mut ReportBuild, red: &Redactor) {
    if let Some(inst) = &mut b.installed {
        if red.players_overflow {
            inst.exe_sha256 = redact(&inst.exe_sha256, red);
        }
        if let Some(s) = &mut inst.steam_build { *s = redact(s, red); }
        if let Some(s) = &mut inst.pack_id { *s = redact(s, red); }
        if let Some(s) = &mut inst.pack_created { *s = redact(s, red); }
    }
    if let Some(last) = &mut b.last_start {
        if red.players_overflow
            && let Some(s) = &mut last.exe_sha256
        {
            *s = redact(s, red);
        }
        if let Some(s) = &mut last.pack_id { *s = redact(s, red); }
        if let Some(s) = &mut last.pack_created { *s = redact(s, red); }
        if let Some(s) = &mut last.pack_reason { *s = redact(s, red); }
        for sk in &mut last.pack_skipped {
            sk.id = redact(&sk.id, red);
            sk.reason = redact(&sk.reason, red);
        }
        for d in &mut last.differences {
            *d = redact(d, red);
        }
    }
}

fn plural(n: usize, one: &str, many: &str) -> String {
    format!("{n} {}", if n == 1 { one } else { many })
}

/// The folders each engine reads mods from, game-relative.
fn mod_roots(game: &Path) -> Vec<String> {
    let mut v: Vec<String> = vec![
        crate::paths::game::DROPIN_KILN.into(),
        crate::paths::game::DROPIN_NATIVE.into(),
        crate::paths::game::DROPIN_PLUGIN.into(),
        crate::paths::game::DROPIN_EMF.into(),
        "kiln/eml/mods".into(),
        "mods".into(),
    ];
    for k in ModKind::ALL {
        if let Some(r) = engine_mods::server_root(k, game).and_then(|r| r.strip_prefix(game).ok().map(|x| x.to_string_lossy().replace('\\', "/"))) {
            if !r.is_empty() && !v.contains(&r) {
                v.push(r);
            }
        }
    }
    v
}

/// XHL-Core's own log, `XHL-Native-Plugin-Host.log` ([`engine_mods::XHL_CORE_LOG`]): which plugin folders of `mods/` it
/// loaded, skipped or refused (inbox 86: a mod the profile had off that XHL-Core loaded anyway). XHL-Core writes it next
/// to the DLL it runs as: the game's `dinput8.dll` (its author's instructions) or Kiln's copy of it,
/// `kiln/chain/<id>/xhl-core.dll` (a Native mod of the profile). The tail of each that is there, at most
/// [`XHL_CORE_LOGS`], redacted as Kiln's logs are; a link is not followed (neither the folder nor the file).
fn xhl_core_logs(cx: &mut Ctx, game: &Path) {
    cx.add_tail(engine_mods::XHL_CORE_LOG, SMALL_LOG_MAX);
    let chain = rel(game, crate::paths::game::CHAIN_DIR);
    let real_dir = |p: &Path| std::fs::symlink_metadata(p).is_ok_and(|m| m.is_dir() && !crate::quick::import_is_link(&m));
    if !real_dir(&chain) { return; }
    let mut ids: Vec<String> = std::fs::read_dir(&chain).into_iter().flatten().flatten()
        .filter(|e| real_dir(&e.path()) && e.path().join(engine_mods::XHL_CORE_LOG).exists())
        .filter_map(|e| e.file_name().to_str().filter(|id| crate::manifest::is_mod_id(id)).map(str::to_owned))
        .collect();
    ids.sort();
    for id in ids.into_iter().take(XHL_CORE_LOGS) {
        cx.add_tail(&format!("{}/{id}/{}", crate::paths::game::CHAIN_DIR, engine_mods::XHL_CORE_LOG), SMALL_LOG_MAX);
    }
}

/// Other mods' and loaders' own logs in the game folder, by the names recent support reports listed (netjunk's report
/// 2026-11-20 had Building Tools' only in the listing): Building Tools (`BuildingTools.log`, and `.prev.log` from the start
/// before), ShroudLink's core (`shroudlink.log`; its client addon's is `shroudlink_client.log` above), Auto Loot Plus'
/// native part (`auto-loot-plus.log`: which of its code patterns it found). Each a bounded tail, redacted as Kiln's logs;
/// their settings files are never read.
const OTHER_MOD_LOGS: [&str; 4] = ["BuildingTools.log", "BuildingTools.prev.log", "shroudlink.log", "auto-loot-plus.log"];

/// Other mods' own logs in a folder of their own in the game folder: Advanced Terrain Edit (Nexus 206) writes
/// `AdvancedTerrainEdit/AdvancedTerrainEdit.log` next to the game's exe wherever its DLL runs from (Kiln's Library too),
/// with the state of its own Windows input hooks (`Selection: mouse hook on`, `Blueprint: key hook saw Q down (game in
/// front 1, ...)`), and `AdvancedTerrainEdit_crash.log`: Kiln never sees the wheel turns its Q + wheel takes
/// (docs/re/input-ownership.md, "Mods that hook the mouse themselves"). Read only when the folder is a real folder (not a
/// link or a junction) and each file not a link; a bounded tail, redacted as Kiln's logs; its settings and blueprints
/// are never read.
const FOLDER_MOD_LOGS: [(&str, &[&str]); 1] = [("AdvancedTerrainEdit", &["AdvancedTerrainEdit.log", "AdvancedTerrainEdit_crash.log"])];

fn folder_mod_logs(cx: &mut Ctx, game: &Path) {
    for (dir, names) in FOLDER_MOD_LOGS {
        let real_dir = std::fs::symlink_metadata(rel(game, dir)).is_ok_and(|m| m.is_dir() && !crate::quick::import_is_link(&m));
        if !real_dir { continue; }
        for name in names {
            cx.add_tail(&format!("{dir}/{name}"), SMALL_LOG_MAX);
        }
    }
}

/// Kiln's copies of XHL-Core whose logs [`xhl_core_logs`] reads (a profile has one; more are copies of other profiles).
const XHL_CORE_LOGS: usize = 4;

/// Greeneye's logs (docs/kiln/engines/greeneye.md): kiln-greeneye's `kiln/logs/greeneye-loader.log`, Greeneye Loader's own
/// `greeneye/loader.log` (and `loader.second-copy.log`), and each Greeneye mod's own `*.log` and `*.status` files in its
/// folder. A Greeneye mod writes what it found and patched only there (The Worst Map Mod: unlock_map_markers.log,
/// UnlockMapMarkers.status), not through the loader into kiln.log. The folders are the ones `kiln/state/greeneye.json`
/// names (Kiln's copy in `greeneye/`, or a Library entry under an older Kiln) and those in `<game>/greeneye/`. The zip is
/// posted in public, so a folder is read only when it lies inside `<game>/greeneye/` or the launcher's Library folder for
/// Greeneye mods, after resolving it and with links refused from that root down; any other folder is left out with a
/// note. Top-level files only, each a bounded tail, redacted like every file; settings (`.ini`) and data are never read.
fn greeneye_logs(cx: &mut Ctx, game: &Path, install: Option<&GameInstall>, dirs: Option<&DataDirs>) {
    cx.add_tail("kiln/logs/greeneye-loader.log", GREENEYE_LOG_MAX);
    cx.add_tail("greeneye/loader.log", GREENEYE_LOG_MAX);
    cx.add_tail("greeneye/loader.second-copy.log", GREENEYE_LOG_MAX);
    let roots: Vec<(&str, PathBuf)> = std::iter::once(("game", game.join(crate::engine_mods::GREENEYE_MODS)))
        .chain(dirs.map(|d| ("library", d.library().join(ModKind::Greeneye.as_str())))).collect();
    // The root a folder lies in ("game": <game>/greeneye, "library": the launcher's Library), or None: no `..`, neither
    // the root nor the folder a link, and the resolved folder strictly inside the resolved root. Compared resolved, so a
    // case or alias difference on Windows is the same folder; a link further down that leads out resolves outside.
    let is_link = |p: &Path| std::fs::symlink_metadata(p).is_ok_and(|m| crate::quick::import_is_link(&m));
    let place = |dir: &Path| -> Option<&str> {
        if dir.components().any(|c| matches!(c, std::path::Component::ParentDir)) || is_link(dir) { return None; }
        let d = dir.canonicalize().ok()?;
        roots.iter().find_map(|(label, root)| {
            let r = root.canonicalize().ok()?;
            (!is_link(root) && d != r && d.starts_with(&r)).then_some(*label)
        })
    };
    let mut used: Vec<String> = Vec::new();
    let mut folders: Vec<(String, PathBuf)> = Vec::new();
    let state = crate::util::read_json::<serde_json::Value>(&game.join(crate::paths::game::STATE).join("greeneye.json")).ok().flatten();
    for m in state.as_ref().and_then(|s| s.get("mods")).and_then(|m| m.as_array()).into_iter().flatten() {
        let (Some(id), Some(folder)) = (jstr(m.get("id")), jstr(m.get("folder"))) else { continue };
        let host = match install {
            Some(i) => crate::winpath::to_host(&folder, i).ok(),
            None => Some(PathBuf::from(&folder)),
        };
        if let Some(h) = host { folders.push((id, h)); }
    }
    let mut own: Vec<PathBuf> = std::fs::read_dir(game.join(crate::engine_mods::GREENEYE_MODS)).into_iter().flatten().flatten()
        .map(|e| e.path()).filter(|p| p.join("mod.json").is_file()).collect();
    own.sort();
    for p in own {
        let name = p.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
        folders.push((name, p));
    }
    let mut seen: Vec<PathBuf> = Vec::new();
    let mut skipped: Vec<String> = Vec::new();
    for (id, dir) in folders {
        if !dir.is_dir() { continue; }
        let Some(label) = place(&dir) else {
            if !skipped.contains(&id) { skipped.push(id); }
            continue;
        };
        let key = dir.canonicalize().unwrap_or_else(|_| dir.clone());
        if seen.contains(&key) { continue; }
        if seen.len() == GREENEYE_MOD_FOLDERS {
            cx.err("greeneye mod logs", format!("more than {GREENEYE_MOD_FOLDERS} Greeneye mod folders: the others are left out"));
            break;
        }
        seen.push(key);
        let safe: String = id.chars().map(|c| if c.is_ascii_alphanumeric() || "._+-".contains(c) { c } else { '_' }).collect();
        let mut logs: Vec<PathBuf> = std::fs::read_dir(&dir).into_iter().flatten().flatten().map(|e| e.path())
            .filter(|p| std::fs::symlink_metadata(p).is_ok_and(|m| m.is_file()))
            .filter(|p| p.extension().is_some_and(|x| x.eq_ignore_ascii_case("log") || x.eq_ignore_ascii_case("status")))
            .collect();
        logs.sort();
        // one zip folder per mod folder: `greeneye-mods/<id>/game/` (the copy in greeneye/) and `.../library/` (a Library
        // entry), so one id with logs in both never gives two entries of one name (the zip refuses those)
        let mut at = format!("greeneye-mods/{safe}/{label}");
        let mut n = 2;
        while used.contains(&at) {
            at = format!("greeneye-mods/{safe}/{label}-{n}");
            n += 1;
        }
        used.push(at.clone());
        for p in logs.into_iter().take(GREENEYE_FILES_PER_MOD) {
            let file: String = p.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()
                .chars().map(|c| if c.is_ascii_alphanumeric() || "._+-".contains(c) { c } else { '_' }).collect();
            cx.add_tail_at(&format!("{at}/{file}"), &p, GREENEYE_LOG_MAX);
        }
    }
    if !skipped.is_empty() {
        cx.find("greeneye-log-skipped", Level::Info, format!(
            "The logs of {} were left out: {} folder is not inside the game's greeneye folder or the launcher's Library \
             (or is reached through a link), and the report reads no other folder.",
            skipped.join(", "), if skipped.len() == 1 { "its" } else { "their" }));
    }
}

/// [`mod_data_logs`]' result, read once: (name in the zip, the tail's text, older lines cut, bytes asked) and (name in the
/// zip, why it is left out).
#[derive(Debug, Default)]
struct ModDataLogs {
    files: Vec<(String, String, bool, u64)>,
    skipped: Vec<(String, String)>,
}

/// Folders of the data root that are never a mod's, whatever a profile says: world data, Kiln's characters, Kiln.Admin's
/// token and endpoint, Kiln.Network's server keys, Kiln's player bans, and the web panels' accounts and sign-in files
/// (Kilnwarden, Kiln Web Admin): their logs may hold sign-in codes, so they are left out whole. Kiln's own `kiln.*`
/// folders too ([`mod_data_never`]).
const MOD_DATA_NEVER: [&str; 7] = ["worlds", "characters", "kiln-admin", "kiln-network", "kiln-players", "kilnwarden", "kiln-webadmin"];

/// True for a folder name of [`MOD_DATA_NEVER`] (or a `kiln.*` one) as Windows and Wine open it: case ignored, trailing dots
/// and spaces dropped (the id `kiln-admin.` opens kiln-admin/ there).
fn mod_data_never(name: &str) -> bool {
    let n = name.trim_end_matches(['.', ' ']);
    MOD_DATA_NEVER.iter().any(|x| x.eq_ignore_ascii_case(n)) || n.get(..5).is_some_and(|p| p.eq_ignore_ascii_case("kiln."))
}

/// `root` resolved, when it is a data root Kiln itself makes: `<game>/kiln/data`, Copy mode's
/// `<game>/kiln/profiles/<pid>/data`, or the launcher's `<launcher data>/profiles/<pid>/data`, by the path the profile
/// gives or once resolved (a link the player put in its place is followed); Ok(None): such a path, not there (yet). Any
/// other folder, a path with `..` or a network path (never opened: Windows would sign in to its server): Err. Windows'
/// verbatim prefix names the folder its plain spelling names (`\\?\C:\x` is `C:\x`, [`crate::winpath::plain`]): a game
/// folder named with it is compared without it, `\\?\UNC\server\share` is the network path `\\server\share`, and a
/// path that has no plain spelling (a volume without a drive letter) keeps the prefix and is refused.
fn kiln_data_root(root: &Path, game: &Path, launcher: Option<&Path>) -> std::result::Result<Option<PathBuf>, ()> {
    use std::path::Component;
    let plain = |p: &Path| crate::winpath::plain(p.to_path_buf());
    let (root, game, launcher) = (plain(root), plain(game), launcher.map(plain));
    let (root, launcher) = (root.as_path(), launcher.as_deref());
    let text = root.to_string_lossy();
    if text.starts_with("\\\\") || text.starts_with("//") || root.components().any(|c| c == Component::ParentDir) {
        return Err(());
    }
    // `p` below `base` as `data` (only under kiln/) or `profiles/<pid>/data`
    let shaped = |p: &Path, base: &Path, kiln: bool| -> bool {
        let Ok(rest) = p.strip_prefix(base) else { return false };
        let parts: Vec<String> = rest.components().map(|c| match c {
            Component::Normal(n) => n.to_string_lossy().to_ascii_lowercase(),
            _ => String::from(".."),
        }).collect();
        match parts.as_slice() {
            [d] => kiln && d == "data",
            [profiles, pid, d] => profiles == "profiles" && pid != ".." && d == "data",
            _ => false,
        }
    };
    let kiln = game.join(crate::paths::game::KILN);
    let by_name = shaped(root, &kiln, true) || launcher.is_some_and(|l| shaped(root, l, false));
    let Ok(real) = root.canonicalize() else {
        return if by_name { Ok(None) } else { Err(()) };
    };
    let resolved = kiln.canonicalize().is_ok_and(|k| shaped(&real, &k, true))
        || launcher.and_then(|l| l.canonicalize().ok()).is_some_and(|l| shaped(&real, &l, false));
    if by_name || resolved { Ok(Some(real)) } else { Err(()) }
}

/// How many names a file has (hard links), from its open handle.
#[cfg(unix)]
fn link_count(_: &std::fs::File, m: &std::fs::Metadata) -> Option<u64> {
    use std::os::unix::fs::MetadataExt;
    Some(m.nlink())
}

#[cfg(windows)]
fn link_count(f: &std::fs::File, _: &std::fs::Metadata) -> Option<u64> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle};
    // SAFETY: a valid open handle and a zeroed out-struct of the right type.
    unsafe {
        let mut info: BY_HANDLE_FILE_INFORMATION = std::mem::zeroed();
        (GetFileInformationByHandle(f.as_raw_handle() as _, &mut info) != 0).then_some(u64::from(info.nNumberOfLinks))
    }
}

#[cfg(not(any(unix, windows)))]
fn link_count(_: &std::fs::File, _: &std::fs::Metadata) -> Option<u64> {
    None
}

/// The last `max` bytes of a mod's own log (from a line start), CR removed: (text, older lines cut). One handle, opened
/// without following a link (Unix O_NOFOLLOW; Windows: the reparse point itself, which is then refused), and read only
/// when it is a plain file with one name: a hard link to a file elsewhere (a token in kiln-admin/) is refused as a link
/// is. At most `max` bytes are read however large the file is or grows meanwhile.
fn mod_log_tail(path: &Path, max: u64) -> std::result::Result<(String, bool), String> {
    use std::io::{Read, Seek, SeekFrom};
    const LINK: &str = "a link, not followed";
    let mut o = std::fs::OpenOptions::new();
    o.read(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        o.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        o.custom_flags(0x0020_0000); // FILE_FLAG_OPEN_REPARSE_POINT
    }
    let mut f = o.open(path).map_err(|e| {
        #[cfg(unix)]
        {
            if e.raw_os_error() == Some(libc::ELOOP) {
                return LINK.to_string();
            }
        }
        e.to_string()
    })?;
    let m = f.metadata().map_err(|e| e.to_string())?;
    if crate::quick::import_is_link(&m) {
        return Err(LINK.into());
    }
    if !m.is_file() {
        return Err("not a file".into());
    }
    if link_count(&f, &m) != Some(1) {
        return Err("the file has more than one name (a hard link), not read".into());
    }
    let start = m.len().saturating_sub(max);
    f.seek(SeekFrom::Start(start)).map_err(|e| e.to_string())?;
    let mut buf = Vec::new();
    f.take(max).read_to_end(&mut buf).map_err(|e| e.to_string())?;
    // begin at the first full line (unless the tail has no line break at all)
    let from = if start > 0 { buf.iter().position(|&b| b == b'\n').map_or(0, |i| i + 1) } else { 0 };
    Ok((String::from_utf8_lossy(&buf[from..]).replace('\r', ""), start > 0))
}

/// The data root mods write to (`Context.DataDirectory` = `<root>/<id>`): the profile's `dataDir` (a game-side path,
/// relative to `<game>/kiln/` or absolute: Copy mode's `profiles/<pid>/data`, or the launcher's `<data>/profiles/<pid>/data`),
/// else `<game>/kiln/data` (docs/kiln/profiles.md).
fn mod_data_root(game: &Path, install: Option<&GameInstall>, profile: &ProfileFile) -> Option<PathBuf> {
    let Some(d) = profile.data_dir.as_deref().map(str::trim).filter(|d| !d.is_empty()) else {
        return Some(game.join(crate::paths::game::DATA));
    };
    match install {
        Some(i) => crate::winpath::to_host(d, i).ok(),
        None if d.starts_with('/') => Some(PathBuf::from(d)),
        None if !crate::winpath::is_absolute_game_path(d) => {
            let parts: Vec<&str> = d.split(['\\', '/']).filter(|c| !c.is_empty() && *c != ".").collect();
            (!parts.contains(&"..")).then(|| parts.iter().fold(game.join(crate::paths::game::KILN), |p, c| p.join(c)))
        }
        None => None,
    }
}

/// (0.2.0-dev.32.3) Each enabled Kiln and native mod's own logs in its data folder (Kiln Auto Loot's kiln-auto-loot.log, HTR's
/// barrel case of 11-30): the `*.log` files directly in `<data root>/<id>/` ([`mod_data_root`]), newest first, then each
/// one's rotated `*.log.old` while [`MOD_DATA_TOTAL`] has room; at most [`MOD_DATA_FILES_PER_MOD`] files of
/// [`MOD_DATA_FOLDERS`] mods, each a tail of [`MOD_DATA_LOG_MAX`] (`.log.old`: [`MOD_DATA_OLD_MAX`]), the budget counted in
/// bytes read. Never a subfolder (worlds/, a mod's own data), never another file (settings, saved data), never
/// [`MOD_DATA_NEVER`]'s folders (as Windows opens names: [`mod_data_never`]), never a data root Kiln does not make
/// ([`kiln_data_root`]), never through a link or a hard link (neither the mod's folder nor the file, [`mod_log_tail`]; named in
/// the report's errors), and the folder must lie directly inside the resolved root under the id's own name. Zip names
/// `mod-data/<id>/<file>` ([`file_kind`] `mod-data-log`: the player may leave them out). Read once, before the redactor is
/// made, so the players these logs name are replaced in every file.
fn mod_data_logs(game: &Path, install: Option<&GameInstall>, launcher: Option<&Path>, profile: Option<&ProfileFile>) -> ModDataLogs {
    let mut out = ModDataLogs::default();
    let Some(p) = profile else { return out };
    let Some(root) = mod_data_root(game, install, p) else { return out };
    let real_root = match kiln_data_root(&root, game, launcher) {
        Ok(Some(r)) => r,
        Ok(None) => return out, // not made yet: no mod wrote anything there
        Err(()) => {
            out.skipped.push(("mod-data".into(), "the profile's data folder (dataDir) is none of Kiln's data folders: its mods' logs are not read".into()));
            return out;
        }
    };
    let mut ids: Vec<&str> = Vec::new();
    for m in p.mods.kiln.iter().chain(&p.mods.native).filter(|m| m.enabled) {
        let id = m.id.as_str();
        if crate::manifest::is_mod_id(id) && !id.ends_with('\n') && !mod_data_never(id) && !ids.contains(&id) {
            ids.push(id);
        }
    }
    let ends = |n: &str, s: &str| n.len() > s.len() && n.is_char_boundary(n.len() - s.len()) && n[n.len() - s.len()..].eq_ignore_ascii_case(s);
    type Row = (SystemTime, String, PathBuf);
    // per mod folder: current logs and rotated logs, each newest first
    let mut found: Vec<(Vec<Row>, Vec<Row>)> = Vec::new();
    for id in ids {
        let dir = real_root.join(id);
        let link = match std::fs::symlink_metadata(&dir) {
            Ok(m) if crate::quick::import_is_link(&m) => true,
            Ok(m) if m.is_dir() => false,
            _ => continue,
        };
        // itself (not a link), directly in the root, under its own name once resolved (Windows opens `x.` as `x`, any case)
        let own = !link
            && dir.canonicalize().is_ok_and(|d| d.parent() == Some(real_root.as_path())
                && d.file_name().is_some_and(|n| n.to_string_lossy().eq_ignore_ascii_case(id) && !mod_data_never(&n.to_string_lossy())));
        if !own {
            out.skipped.push((format!("mod-data/{id}"), "its data folder is a link or not the mod's own folder in the data folder: not followed".into()));
            continue;
        }
        let (mut logs, mut old): (Vec<Row>, Vec<Row>) = (Vec::new(), Vec::new());
        for e in std::fs::read_dir(&dir).into_iter().flatten().flatten() {
            let name = e.file_name().to_string_lossy().into_owned();
            let rotated = ends(&name, ".log.old");
            if !rotated && !ends(&name, ".log") { continue; }
            let safe: String = name.chars().map(|c| if c.is_ascii_alphanumeric() || "._+-".contains(c) { c } else { '_' }).collect();
            let zip = format!("mod-data/{id}/{safe}");
            let Ok(m) = std::fs::symlink_metadata(e.path()) else { continue };
            if crate::quick::import_is_link(&m) {
                out.skipped.push((zip, "a link, not followed".into()));
                continue;
            }
            if !m.is_file() { continue; }
            let row = (m.modified().unwrap_or(SystemTime::UNIX_EPOCH), zip, e.path());
            if rotated { old.push(row) } else { logs.push(row) }
        }
        if logs.is_empty() && old.is_empty() { continue; }
        if found.len() == MOD_DATA_FOLDERS {
            out.skipped.push(("mod-data".into(), format!("more than {MOD_DATA_FOLDERS} mods have logs in their data folders: the others are left out")));
            break;
        }
        for v in [&mut logs, &mut old] {
            v.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| a.1.cmp(&b.1)));
        }
        found.push((logs, old));
    }
    // every mod's current logs first, then the rotated ones while the budget lasts (bytes as read, not as listed: a log
    // may grow between the two)
    let mut budget = MOD_DATA_TOTAL;
    let mut taken: Vec<usize> = vec![0; found.len()];
    for rotated in [false, true] {
        for (i, (logs, old)) in found.iter().enumerate() {
            let (list, cap) = if rotated { (old, MOD_DATA_OLD_MAX) } else { (logs, MOD_DATA_LOG_MAX) };
            for (_, zip, path) in list {
                if taken[i] == MOD_DATA_FILES_PER_MOD || budget == 0 { break; }
                if out.files.iter().any(|f| f.0 == *zip) { continue; } // two names that read the same once made safe
                let max = cap.min(budget);
                match mod_log_tail(path, max) {
                    Ok((text, cut)) => {
                        budget = budget.saturating_sub(text.len() as u64);
                        taken[i] += 1;
                        out.files.push((zip.clone(), text, cut, max));
                    }
                    Err(why) => out.skipped.push((zip.clone(), format!("could not read: {why}"))),
                }
            }
        }
    }
    out
}

/// Other auto loot mods that do what Kiln Auto Loot does: (profile id, name, what both do, folder names of a copy installed
/// by hand in the game's mods/, its mod.json id there, its own log in the game folder). Auto Loot Plus (and Lite, the same
/// Library id): imported from its package a native `auto-loot-plus` (dinput8.dll) and, Full only, an EML `auto-loot-plus`;
/// installed by hand mods/AutoLootPlus or mods/auto-loot-plus (mod.json id auto-loot-plus), its native part writing
/// auto-loot-plus.log next to the game. XHL Auto Loot (picks up drops on the ground, smashes nothing): XHL's Kiln build,
/// his EML + XHL-Core package (an EML `xhl-auto-loot` in the Library) or plugin, mods/XHL-Auto-Loot (mod.json id
/// XHL-Auto-Loot).
const OTHER_AUTO_LOOT: [(&str, &str, &str, &[&str], &str, Option<&str>); 2] = [
    ("auto-loot-plus", "Auto Loot Plus", "smash and loot", &["AutoLootPlus", "auto-loot-plus"], "auto-loot-plus", Some("auto-loot-plus.log")),
    ("xhl-auto-loot", "XHL Auto Loot", "pick up", &["XHL-Auto-Loot"], "XHL-Auto-Loot", None),
];

/// Kiln's own auto loot mod.
const KILN_AUTO_LOOT: &str = "kiln-auto-loot";

/// When the last start began, for "written at the last start": the time on proxy.log's first line ([`proxy_start`]); without
/// it, kiln/logs/proxy.log's or kiln/state/boot.json's last write less two minutes (the proxy's last line can come after a
/// chained DLL's, and its entry-gate line after the core's boot).
fn last_start(game: &Path) -> Option<SystemTime> {
    if let Some(t) = proxy_start(&rel(game, crate::paths::game::PROXY_LOG)) {
        return Some(t);
    }
    let at = [crate::paths::game::PROXY_LOG, crate::paths::game::BOOT_JSON].iter()
        .find_map(|r| std::fs::metadata(rel(game, r)).and_then(|m| m.modified()).ok())?;
    at.checked_sub(std::time::Duration::from_secs(120))
}

/// When the proxy began the last start, less 2 s: proxy.log's first line, written anew before any chained DLL loads, is
/// `Kiln proxy <version> (dinput8.dll, pid <n>) YYYY-MM-DD HH:MM:SS` in local time (native/proxy/dinput8.cpp open_log). The
/// clock's offset from UTC is the whole quarter hour that puts that time just before the file's last write (the proxy's
/// lines end seconds after its first, its entry-gate line after the core's boot). None when the line or the times do not
/// fit (more than 7.5 minutes apart, an offset beyond 14 hours).
fn proxy_start(proxy: &Path) -> Option<SystemTime> {
    let (bytes, _) = head(proxy, 512).ok()??;
    let text = String::from_utf8_lossy(&bytes);
    let line = text.lines().next()?.trim_end();
    if !line.starts_with("Kiln proxy ") || line.len() < 19 + 11 {
        return None;
    }
    let stamp = line.get(line.len() - 19..)?.as_bytes();
    let num = |a: usize, b: usize| -> Option<i64> {
        stamp.get(a..b)?.iter().try_fold(0i64, |n, c| c.is_ascii_digit().then(|| n * 10 + i64::from(c - b'0')))
    };
    if (stamp[4], stamp[7], stamp[10], stamp[13], stamp[16]) != (b'-', b'-', b' ', b':', b':') {
        return None;
    }
    let (y, mo, d, h, mi, s) = (num(0, 4)?, num(5, 7)?, num(8, 10)?, num(11, 13)?, num(14, 16)?, num(17, 19)?);
    if !(1..=12).contains(&mo) || !(1..=31).contains(&d) || h > 23 || mi > 59 || s > 60 {
        return None;
    }
    let local = crate::util::days_from_civil(y, mo as u32, d as u32) * 86_400 + h * 3600 + mi * 60 + s;
    let written = crate::util::unix(std::fs::metadata(proxy).ok()?.modified().ok()?);
    let offset = (local - written + 450).div_euclid(900) * 900;
    let start = local - offset;
    if offset.abs() > 14 * 3600 || !(-2..450).contains(&(written - start)) || start < 2 {
        return None;
    }
    Some(SystemTime::UNIX_EPOCH + std::time::Duration::from_secs((start - 2) as u64))
}

/// (0.2.0-dev.32.3, HTR's barrel case) `auto-loot-double`: Kiln Auto Loot is on in the profile and another auto loot mod
/// ([`OTHER_AUTO_LOOT`]) runs beside it: on in the profile (any kind), its own folder in the game's mods/ that a loader runs
/// (by name with a mod.json or native-plugin.ini, or by its mod.json id; a folder of settings alone runs nothing; only when
/// the profile does not list the mod, else the profile's switch decides and the folder is Kiln's copy), or its own log
/// written at the last start ([`last_start`]).
fn check_auto_loot_double(cx: &mut Ctx, game: &Path, profile: Option<&ProfileFile>) {
    let Some(p) = profile else { return };
    if !p.mods.kiln.iter().any(|m| m.enabled && m.id == KILN_AUTO_LOOT) { return; }
    // the profile's switches for an id, every kind
    let switches = |id: &str| -> Vec<bool> {
        ModKind::ALL.iter().flat_map(|k| match p.mods.folders(*k) {
            Some(l) => l.iter().filter(|m| m.id == id).map(|m| m.enabled).collect::<Vec<_>>(),
            None => p.mods.plugin.iter().filter(|m| m.id.as_deref() == Some(id)).map(|m| m.enabled).collect(),
        }).collect()
    };
    let folders: Vec<PathBuf> = std::fs::read_dir(game.join("mods")).into_iter().flatten().flatten()
        .filter(|e| std::fs::symlink_metadata(e.path()).is_ok_and(|m| m.is_dir()))
        .map(|e| e.path()).collect();
    let folder_name = |f: &Path| f.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
    let manifest_id = |f: &Path| match head(&f.join("mod.json"), 64 * 1024) {
        Ok(Some((b, false))) => serde_json::from_slice::<serde_json::Value>(b.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&b)).ok()
            .and_then(|v| v.get("id").and_then(|i| i.as_str()).map(str::to_owned)),
        _ => None,
    };
    // what a loader runs: an EML mod (mod.json) or an XHL-Core plugin (native-plugin.ini); Auto Loot Plus Lite's
    // config.txt alone, left when its DLL is gone, runs nothing (the DLL, when it runs, writes its log)
    let runs = |f: &Path| ["mod.json", "native-plugin.ini"].iter().any(|n| std::fs::symlink_metadata(f.join(n)).is_ok_and(|m| m.is_file()));
    let since = last_start(game);
    let mut found: Vec<String> = Vec::new();
    let mut smash = false;
    for (id, name, what, own_folders, own_id, log) in OTHER_AUTO_LOOT {
        let listed = switches(id);
        let own = || folders.iter().find(|f| {
            (own_folders.iter().any(|x| x.eq_ignore_ascii_case(&folder_name(f))) && runs(f))
                || manifest_id(f).is_some_and(|m| m.eq_ignore_ascii_case(own_id) || m.eq_ignore_ascii_case(id))
        });
        let fresh_log = || log.filter(|l| since.is_some_and(|s| std::fs::symlink_metadata(rel(game, l))
            .is_ok_and(|m| m.is_file() && m.modified().is_ok_and(|t| t >= s))));
        let before = found.len();
        if listed.iter().any(|on| *on) {
            found.push(format!("{name} is on in the profile"));
        } else if let Some(f) = listed.is_empty().then(own).flatten() {
            found.push(format!("{name}'s own folder mods/{} is in the game folder", folder_name(f)));
        } else if let Some(l) = fresh_log() {
            found.push(format!("{name} wrote {l} at the last start"));
        }
        smash |= found.len() > before && what == "smash and loot";
    }
    if found.is_empty() { return; }
    cx.find("auto-loot-double", Level::Warning, format!(
        "Kiln Auto Loot and {} both run in this game ({}): both {} the same things. Turn one of them off.",
        if found.len() == 1 { "another auto loot mod" } else { "other auto loot mods" }, found.join("; "),
        if smash { "smash and loot" } else { "pick up" }));
}

/// Identify packages without the general detector's INI/DLL probes: a report reads manifests, never native payloads.
/// Native-only packages without explicit ShroudForge metadata are ambiguous, so leave them out rather than guess.
fn sf_report_is_mod(folder: &Path) -> std::result::Result<bool, String> {
    let extended = folder.join("extended.mod.json").is_file(); // both manifests have already passed the link checks
    let manifest = match head(&folder.join("mod.json"), crate::shroudforge::MAX_FILE_BYTES as u64)? {
        None if !extended => return Ok(false), // native plugins and unrelated folders need no Lua manifest
        None => return Err("mod.json is missing".into()),
        Some((_, true)) => return Err("mod.json is larger than 2 MiB".into()),
        Some((bytes, false)) => serde_json::from_slice::<serde_json::Value>(&bytes).map_err(|e| e.to_string())?,
    };
    if ["dll", "main", "emf", "emfMin", "emf_api"].iter().any(|k| manifest.get(*k).is_some()) {
        return Ok(false);
    }
    if extended || manifest.get("$schema").and_then(|s| s.as_str()).is_some_and(|s| s.to_ascii_lowercase().contains("shroudforge")) {
        if !["id", "name", "version"].iter().all(|k| manifest.get(*k).and_then(|v| v.as_str()).is_some()) {
            return Err("mod.json must name an id, name and version".into());
        }
        return Ok(true);
    }
    // Legacy Lua packages: inspect names only, and never enumerate a linked src folder.
    for file in ["mod.lua", "src"] {
        let path = folder.join(file);
        match std::fs::symlink_metadata(&path) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(e.to_string()),
            Ok(m) if crate::quick::import_is_link(&m) => return Err(format!("{file}: a link, not followed")),
            Ok(m) if file == "mod.lua" && m.is_file() => return Ok(true),
            Ok(m) if file == "src" && m.is_dir() => {
                for entry in std::fs::read_dir(path).map_err(|e| e.to_string())? {
                    let entry = entry.map_err(|e| e.to_string())?;
                    if entry.path().extension().is_some_and(|x| x == "lua") {
                        return Ok(true);
                    }
                }
            }
            Ok(_) => {}
        }
    }
    Ok(false)
}

/// Package metadata only: the shared ShroudForge reader, bounded and without following links into another folder.
fn sf_report_versions(cx: &mut Ctx, game: &Path, root: &str) -> Vec<(crate::shroudforge::SfMod, crate::semver::SemVersion)> {
    let mut dir = game.to_path_buf();
    for part in root.split('/') {
        dir = crate::sf_paths::ci_child(&dir, part);
        match std::fs::symlink_metadata(&dir) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Vec::new(),
            Err(e) => { cx.err(root, e); return Vec::new(); }
            Ok(m) if crate::quick::import_is_link(&m) => { cx.err(root, "a link, not followed"); return Vec::new(); }
            Ok(m) if !m.is_dir() => { cx.err(root, "not a folder"); return Vec::new(); }
            Ok(_) => {}
        }
    }
    let entries = match std::fs::read_dir(&dir) {
        Ok(rd) => rd,
        Err(e) => { cx.err(root, e); return Vec::new(); }
    };
    let mut folders = Vec::new();
    for entry in entries {
        let entry = match entry { Ok(e) => e, Err(e) => { cx.err(root, e); continue; } };
        let name = format!("{root}/{}", entry.file_name().to_string_lossy());
        match std::fs::symlink_metadata(entry.path()) {
            Ok(m) if crate::quick::import_is_link(&m) => cx.err(&name, "a link, not followed"),
            Ok(m) if m.is_dir() => folders.push((name, entry.path())),
            Ok(_) => {}
            Err(e) => cx.err(&name, e),
        }
    }
    folders.sort();
    let mut mods = Vec::new();
    'folder: for (name, folder) in folders {
        for file in ["mod.json", "extended.mod.json"] {
            let why = match std::fs::symlink_metadata(folder.join(file)) {
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
                Err(e) => Some(e.to_string()),
                Ok(m) if crate::quick::import_is_link(&m) => Some("a link, not followed".into()),
                Ok(m) if !m.is_file() => Some("not a file".into()),
                Ok(_) => None,
            };
            if let Some(why) = why {
                cx.err(&format!("{name}/{file}"), format!("could not read: {why}"));
                continue 'folder;
            }
        }
        match sf_report_is_mod(&folder) {
            Ok(true) => {}
            Ok(false) => continue,
            Err(e) => { cx.err(&name, format!("could not read: {e}")); continue; }
        }
        match crate::shroudforge::read_mod(&folder) {
            Ok(m) => match crate::semver::SemVersion::parse(&m.version) {
                Ok(v) => mods.push((m, v)),
                Err(e) => cx.err(&format!("{name}/mod.json"), e.message),
            },
            Err(e) => cx.err(&name, format!("could not read: {}", e.message)),
        }
    }
    mods
}

/// The game's own log is scanned up to this far from the end for the findings below (and the players it names);
/// the zip keeps the whole log up to [`GAME_LOG_MAX`], or head + tail beyond that ([`Ctx::add_game_log`]).
const GAME_LOG_SCAN_MAX: u64 = 4 << 20;

/// The game's fatal when one of its arrays that keeps its first values in place, with no allocator, is asked to grow past
/// them. Report somamint-1206: every start whose game data held three EML packs' changes stopped there while it set up its
/// game data (its game server's `Load` state: template infos, after the data files loaded and before a save is read).
/// HTR 12-18 (0.2.0-dev.33.17): the same fatal in the menu, when the world settings' Detailed Settings opened with a slider
/// of more than 32 steps, with no game data being set up ([`allocator_when`]).
const ALLOCATOR_FATAL: &str = "No allocator set in BaseDynamicArray";

/// (0.2.0-dev.32.24, bugs-1206) The game's own logs: their tails go into the zip, and a log that stopped with
/// [`ALLOCATOR_FATAL`] while the game set up its game data and ShroudForge's last startup pass had written startup mods into
/// that side's game data ([`crate::sf_startup::applied`]) is the warning `allocator-fatal-startup-mods`; otherwise a line in
/// "The last start" ([`allocator_fatal`]). In Kiln's interpreter mode ShroudForge's record is not read (as for `sf-startup-failed`).
/// The state files that say what the last start did, read before the game's log ([`add_early_files`]).
const EARLY_STATE: [&str; 4] = ["boot.json", "mods.json", "native.json", "progress.json"];
/// registry.json goes in with them when it is at most this large on disk (HTR's, 12-08: 925 KB, so it waits).
const EARLY_REGISTRY_MAX: u64 = 256 * 1024;

/// (owner 12-10) The small Kiln files a helper reads first, before the game's log can take the room they need:
/// [`EARLY_STATE`], registry.json when it is small, the profile, the chain, kiln.json, the install receipt, EMF's chain
/// and the listings. Returns the state files it read: the pass over all state files leaves those alone.
fn add_early_files(cx: &mut Ctx, game: &Path) -> Vec<String> {
    let mut state: Vec<String> = EARLY_STATE.iter().map(|n| n.to_string()).collect();
    let registry = rel(game, crate::paths::game::STATE).join("registry.json");
    if std::fs::symlink_metadata(&registry).is_ok_and(|m| m.is_file() && m.len() <= EARLY_REGISTRY_MAX) {
        state.push("registry.json".into());
    }
    for n in &state {
        cx.add_file(&format!("{}/{n}", crate::paths::game::STATE));
    }
    for f in [crate::paths::game::PROFILE, crate::paths::game::CHAIN, "kiln/kiln.json", crate::paths::game::RECEIPT, crate::paths::game::EMF_CHAIN] {
        cx.add_file(f);
    }
    check_doctor_history(cx, game);
    add_listings(cx, game);
    state
}

/// The listings: names, sizes and times only.
fn add_listings(cx: &mut Ctx, game: &Path) {
    let skip_none = |_: &str| false;
    let mut top = Vec::new();
    listing(game, "", 1, &mut top, &skip_none);
    cx.add_text("listings/game-folder.txt", &(top.join("\n") + "\n"), Some("The game folder's top level: type, size, modified, name."));
    let mut kl = Vec::new();
    listing(&game.join("kiln"), "kiln", 2, &mut kl, &skip_none);
    cx.add_text("listings/kiln-folder.txt", &(kl.join("\n") + "\n"), Some("kiln/, two levels deep: type, size, modified, name."));
    // (0.2.0-dev.33.15, KR-GDZD/KR-9ADC) a standalone ShroudForge's files left in the game folder
    if let Some(sf) = shroudforge_folder(game) {
        cx.add_text(SF_FOLDER_LISTING, &(sf.join("\n") + "\n"),
            Some("shroudforge/, its top level only: type, size, modified, name. No file contents."));
    }
    let mut ml = Vec::new();
    let mut roots_listed: Vec<String> = Vec::new();
    for root in mod_roots(game) {
        if roots_listed.contains(&root) || !rel(game, &root).is_dir() {
            continue;
        }
        let mut lines = Vec::new();
        listing(&rel(game, &root), &root, 2, &mut lines, &skip_none);
        ml.push(format!("[{root}]"));
        ml.extend(lines);
        roots_listed.push(root);
    }
    cx.add_text("listings/mod-folders.txt", &(ml.join("\n") + "\n"), Some("Each engine's mods folder, two levels deep: type, size, modified, name. No file contents."));
}

fn check_game_logs(cx: &mut Ctx, ls: &mut String, game: &Path, logs: &[GameLog; 2]) {
    for log in logs {
        // the distilled graphics lines (at most STARTUP_GRAPHICS_MAX) before the log they come from, as the small Kiln files
        cx.add_startup_graphics(log);
        cx.add_game_log(log);
    }
    let pass = (!crate::sfi_routing::route_of(game).interpreter()).then(|| crate::sf_startup::applied(game)).flatten();
    for log in logs {
        let Ok(Some(t)) = &log.content else { continue };
        let server = log.name != GAME_LOGS[0];
        // An old fatal cannot describe a pass applied later. Permit the same bounded clock slack as the data guard.
        let pass = pass.as_ref().filter(|p| p.server == server
            && t.modified.and_then(|t| t.checked_add(std::time::Duration::from_secs(120))).is_some_and(|t| t >= p.completed_at));
        match allocator_fatal(&t.text, log.name, pass) {
            Some(Ok(text)) => cx.find("allocator-fatal-startup-mods", Level::Warning, text),
            Some(Err(line)) => {
                let _ = writeln!(ls, "{line}");
            }
            None => {}
        }
    }
}

/// What the game was doing when its log stopped with [`ALLOCATOR_FATAL`] (0.2.0-dev.33.17), from the lines before it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum AllocatorWhen {
    /// Its game server's last state was `Load`: it was setting up its game data, which ShroudForge's startup mods change.
    Load,
    /// The line before it is the world settings' Detailed Settings opening: the menu copies each slider's steps into 32
    /// places that cannot grow (docs/re/world-settings.md), so a slider of more than 32 steps stops the game there.
    DetailedSettings,
    /// Anything else (in the menu, in a world): nothing in the log ties it to the game data.
    Other,
}

fn allocator_when(before: &[&str]) -> AllocatorWhen {
    if before.iter().rev().find(|l| !l.trim().is_empty()).is_some_and(|l| l.contains("[GameUi] Open Difficulty Detailed Settings")) {
        return AllocatorWhen::DetailedSettings;
    }
    let state = before.iter().rev().find_map(|l| l.split_once("[game_server] Switching state from ").and_then(|(_, r)| r.split_once(" to ")))
        .and_then(|(_, to)| to.split_whitespace().next());
    if state == Some("Load") { AllocatorWhen::Load } else { AllocatorWhen::Other }
}

/// None: `log` (the game log `name`) has no [`ALLOCATOR_FATAL`]. Ok: the finding's sentence, naming the mods of `pass`, only
/// when the log shows the game setting up its game data then ([`AllocatorWhen::Load`]; 0.2.0-dev.33.17: HTR's Detailed
/// Settings stop named 13 startup mods that had nothing to do with it). Err: the neutral line for "The last start".
fn allocator_fatal(log: &str, name: &str, pass: Option<&crate::sf_startup::SfAppliedPass>) -> Option<std::result::Result<String, String>> {
    let lines: Vec<&str> = log.lines().collect();
    let at = lines.iter().position(|l| l.contains(ALLOCATOR_FATAL))?;
    let file = name.rsplit('/').next().unwrap_or(name);
    let p = match (pass, allocator_when(&lines[..at])) {
        (_, AllocatorWhen::DetailedSettings) => return Some(Err(format!(
            "Game log:      {file} has the game's fatal \"{ALLOCATOR_FATAL}\" right after the world settings' Detailed Settings opened: \
             a settings slider with more than 32 steps does this (a mod's difficultyUi list, which Kiln refuses since 0.2.0-dev.33.17 \
             with a kiln.log line, or a game-data mod that lengthens the menu's steps)"))),
        (None, _) => return Some(Err(format!(
            "Game log:      {file} has the game's fatal \"{ALLOCATOR_FATAL}\"; no ShroudForge startup pass on record wrote startup mods into this game data"))),
        (Some(_), AllocatorWhen::Other) => return Some(Err(format!(
            "Game log:      {file} has the game's fatal \"{ALLOCATOR_FATAL}\", not while the game set up its game data, so ShroudForge's \
             startup mods are not named"))),
        (Some(p), AllocatorWhen::Load) => p,
    };
    let when = p.at.as_deref().map(|t| format!(" ({t})")).unwrap_or_default();
    let (which, test) = if p.mods.len() == 1 {
        ("this startup mod", "To test whether it causes this, switch it off, start the game once, then turn it back on.")
    } else {
        ("these startup mods", "To test whether one of them causes this, switch them off, start the game once, then turn them back on \
            one at a time, starting the game after each.")
    };
    Some(Ok(format!(
        "The game stopped with \"{ALLOCATOR_FATAL}\" ({file}) while it was setting up its game data. ShroudForge's last startup \
         pass{when} wrote changes from {which} into that game data: {}. {test}", p.mods.join(", "))))
}

/// KR-KZRX (0.2.0-dev.31.28 and older): on Windows 11 the game reads its files through the I/O ring, which those Kilns do not
/// answer for their own container, so a mod's served blobs (models, materials, VFX) read as an empty file and the game stops
/// in the main menu. Raised when the game's log (enshrouded.log, the last start) shows the ring and has the fatal mip-tail
/// read or the ring's end-of-file completion, and kiln.log's last boot served content blobs (without a boot in kiln.log: the
/// game read Kiln's container on the ring).
/// A server's enshrouded_server.json with user group rights under the capitalised keys Kiln up to 0.2.0-dev.32.1 wrote
/// (the game never reads them): `server-usergroups-capital-keys`.
fn check_server_rights(cx: &mut Ctx, game: &Path) {
    let Ok(text) = std::fs::read_to_string(rel(game, crate::server::game::CONFIG)) else { return };
    if let Some(text) = server_rights_finding(&text) {
        cx.find("server-usergroups-capital-keys", Level::Warning, text);
    }
}

/// The finding's sentence, or None: counts and rights only, never a group's name or password.
fn server_rights_finding(config: &str) -> Option<String> {
    let l = crate::server::settings::legacy_rights(&crate::admin::parse_jsonc(config).ok()?);
    if l.affected == 0 {
        return None;
    }
    let mut parts = Vec::new();
    if l.only > 0 {
        parts.push(format!("{} with only those (Kiln moves them to the game's keys at the next start or save of the groups)",
            l.only));
    }
    if l.both > 0 {
        parts.push(format!("{} beside the game's own keys, which the game uses (check those groups' rights on the Server settings page)",
            l.both));
    }
    Some(format!("enshrouded_server.json has user group rights under capitalised keys an older Kiln wrote ({}), which the game \
        does not read: in {} of {} groups; {}.", l.rights.join(", "), l.affected, l.groups, parts.join("; ")))
}

fn check_ioring_content(cx: &mut Ctx, kiln_log_read: Option<&std::result::Result<Option<(String, bool)>, String>>, log: Option<&GameLogContent>, installed_version: Option<&str>) {
    let Some(log) = log else { return };
    let game_log = &log.text;
    let (kiln_log, kiln_log_incomplete) = match kiln_log_read {
        Some(Ok(log)) => log.clone().unwrap_or_default(),
        Some(Err(_)) | None => (String::new(), true),
    };
    if let Some(text) = ioring_content_finding(game_log, &kiln_log, installed_version, kiln_log_incomplete) {
        cx.find("ioring-kiln-content", Level::Problem, text);
    }
}

/// The finding's sentence, or None. `game_log`: enshrouded.log; `kiln_log`: kiln.log (its last boot is read).
/// Without a boot, the installed version distinguishes old Kiln's read path from a newer Kiln that did not start.
/// A truncated or unreadable kiln.log cannot establish that Kiln did not start just because its boot line is missing.
fn ioring_content_finding(game_log: &str, kiln_log: &str, installed_version: Option<&str>, kiln_log_incomplete: bool) -> Option<String> {
    let mip_tail = game_log.contains("error loading streamed texture mip tail");
    let ring_eof = game_log.lines().any(|l| l.contains("PopIoRingCompletion returned with error") && l.to_ascii_lowercase().contains("0x80070026"));
    if !mip_tail && !ring_eof {
        return None;
    }
    // The game read through the ring at all: its start line ("Using IoRing for async io...", "[os] Using IO Ring API for async
    // io queue"), the ring's completion error, or a file on the ring's path ("[os] Enabled bypass io for file" is only there).
    // Windows 10, Proton and a Kiln that keeps the game off the ring read through ReadFile, which Kiln answers: not this.
    let ring = ring_eof
        || game_log.lines().any(|l| l.contains("Using IoRing for async io") || l.contains("Using IO Ring API for async io") || l.contains("Enabled bypass io for file"));
    if !ring {
        return None;
    }
    // the ring read Kiln's container ("[os] Enabled bypass io for file '...kiln-content.dat'")
    let ring_on_kiln = game_log.lines().any(|l| l.contains("bypass io") && l.contains("kiln-content.dat"));
    // the last boot: from the last "[kiln] Kiln <version> starting (pid N)" line on
    let mut boot = kiln_log;
    let mut boot_found = false;
    let mut at = 0;
    for line in kiln_log.split_inclusive('\n') {
        if line.contains("] [kiln] Kiln ") && line.contains(" starting (pid ") {
            boot = &kiln_log[at..];
            boot_found = true;
        }
        at += line.len();
    }
    let kiln_entries = boot.lines().filter_map(|l| {
        let rest = &l[l.find("assets: content map rebuilt: ")?..];
        let plus = rest.find(" + ")?;
        rest[plus + 3..].split(' ').next()?.parse::<u64>().ok()
    }).max().unwrap_or(0);
    // Kiln's container is on the ring in every such start, also with no mod blob: when the last boot's map had no Kiln entry
    // the game never asked that container for a blob. Only without a boot in kiln.log is the ring on it the sign.
    if kiln_entries == 0 && (boot_found || !ring_on_kiln) {
        return None;
    }
    let what = if mip_tail { "stopped with \"error loading streamed texture mip tail: eof reached\"" } else { "could not read Kiln's content (PopIoRingCompletion: end of file)" };
    // A real disk container on the ring is expected. A failed read alone cannot identify which file failed.
    if boot.lines().any(|l| (l.contains("assets: I/O ring decision:") && l.contains("reads Kiln's container from"))
        || (l.contains("assets: async IO queue ") && l.contains(" + Kiln's as #") && l.contains(", on disk)")))
    {
        return Some("The game reported a file read error while using the Windows 11 I/O ring. Kiln served mod content from a file. \
            To try loading it from memory, set \"assets\": {\"ioRing\": \"off\"} in kiln.json and restart the game. \
            If you use KILN_IORING, set it to off too.".to_string());
    }
    // KR-TQU9: with no boot and the empty placeholder on the ring, explain that Kiln did not start.
    if !boot_found && let Some(version) = installed_version.and_then(crate::semver::SemVersion::try_parse)
        && version.compare(&crate::semver::SemVersion::parse("0.2.0-dev.31.29").expect("valid version")).is_ge()
    {
        if kiln_log_incomplete {
            return None;
        }
        return Some(format!("The game {what}. Kiln did not start in this game session, so the game read Kiln's content as empty."));
    }
    // the mods whose blobs Kiln served: "assets: <folder>\<id>\<version>: icons 0, textures 0, resources 2, blobs 2, errors 0"
    // (a library mod), or "assets: <game>\kiln\mods\<folder>: ..." (a drop-in)
    let mut mods: Vec<String> = Vec::new();
    for l in boot.lines() {
        let Some(at) = l.find("[service:kiln-assets.dll] assets: ") else { continue };
        let rest = &l[at + "[service:kiln-assets.dll] assets: ".len()..];
        let Some(colon) = rest.find(": icons ") else { continue };
        let blobs = rest[colon..].split(", ").find_map(|p| p.strip_prefix("blobs ")).and_then(|n| n.parse::<u64>().ok()).unwrap_or(0);
        if blobs == 0 {
            continue;
        }
        let parts: Vec<&str> = rest[..colon].split(['\\', '/']).filter(|p| !p.is_empty()).collect();
        let id = match parts.as_slice() {
            [.., parent, last] if last.starts_with(|c: char| c.is_ascii_digit()) && !parent.eq_ignore_ascii_case("mods") => *parent,
            [.., last] => *last,
            [] => continue,
        };
        if !mods.iter().any(|m| m == id) {
            mods.push(id.to_string());
        }
    }
    let whose = if mods.is_empty() { "a mod's".to_string() } else { format!("{}'s", mods.join(", ")) };
    Some(format!(
        "The game {what}. On Windows 11 the game reads its files through the I/O ring (IoRing), and Kiln 0.2.0-dev.31.28 and older \
         answer their own content ({whose} models, materials or VFX) only on the older read path, so the game read an empty file. \
         Add --disable-ioring to Enshrouded's launch options in Steam (Properties > General > Launch Options), or update Kiln: \
         0.2.0-dev.31.29 and newer handle mod content on Windows 11."))
}

/// An older copy in the player's mods folder is context, never a reason to change that copy or its switch.
fn check_sf_mod_bundled_newer(cx: &mut Ctx, game: &Path) {
    let own = sf_report_versions(cx, game, "mods");
    let bundled = sf_report_versions(cx, game, "kiln/plugins/shroudforge/mods");
    for (m, version) in own {
        if let Some((newer, _)) = bundled.iter().find(|(b, v)| b.id == m.id && version.compare(v).is_lt()) {
            cx.find("sf-mod-bundled-newer", Level::Info, format!(
                "{} {} is older than the {} Kiln brings.", m.id, m.version, newer.version));
        }
    }
}

/// The repairs Kiln Doctor ran in this game (the launcher's Doctor page; `kiln/doctor/history.json`, which the report
/// carries too): the newest [`DOCTOR_LINES`], with when, who asked, and whether it is done, waiting, failed or undone.
fn check_doctor_history(cx: &mut Ctx, game: &Path) {
    let (mut attachment, lines) = match crate::doctor::report_history(game) {
        Ok(result) => result,
        Err(_) => {
            cx.err(crate::doctor::HISTORY, "Could not read the repair history. It was left out.");
            return;
        }
    };
    if lines.is_empty() {
        return;
    }
    redact_json(&mut attachment);
    cx.add_text(&format!("game/{}", crate::doctor::HISTORY), &attachment.to_string(), None);
    let more = lines.len().saturating_sub(DOCTOR_LINES);
    let mut text = format!("Kiln Doctor ran {} {} in this game (newest first): {}", lines.len(),
        if lines.len() == 1 { "repair" } else { "repairs" }, lines[..lines.len().min(DOCTOR_LINES)].join(" | "));
    if more > 0 {
        text.push_str(&format!(" | and {more} older ({})", crate::doctor::HISTORY));
    }
    cx.find("doctor-repairs", Level::Info, text);
}

/// The Doctor repairs the `doctor-repairs` finding names.
const DOCTOR_LINES: usize = 5;

/// Kiln not installed, another DLL at dinput8.dll, Kiln's files missing or changed against the receipt.
fn check_install(cx: &mut Ctx, game: &Path, receipt: Option<&InstallReceipt>, dinput8: Option<&ProxyClass>) {
    let kind = dinput8.map(|d| d.kind).unwrap_or(ProxyKind::None);
    match (receipt, kind) {
        (None, ProxyKind::None) => cx.find("not-installed", Level::Problem,
            "Kiln is not installed in this game folder: there is no kiln/.install.json and no dinput8.dll. Install Kiln on the launcher's Runtime page."),
        (None, ProxyKind::Kiln) => cx.find("not-installed", Level::Info,
            "Kiln's dinput8.dll is there but no install receipt: Kiln was copied in by hand or by a script, so its files can't be checked."),
        (None, _) => cx.find("proxy-not-kiln", Level::Problem, format!(
            "Kiln is not installed: dinput8.dll is {}, not Kiln. Install Kiln on the launcher's Runtime page; it keeps that DLL and loads it after Kiln.", proxy_text(dinput8.expect("some")))),
        (Some(_), ProxyKind::Kiln | ProxyKind::None) => {}
        (Some(_), _) => cx.find("proxy-not-kiln", Level::Problem, format!(
            "Kiln is installed, but dinput8.dll is now {}: another mod's installer replaced Kiln's. Reinstall Kiln on the launcher's Runtime page; it keeps the other DLL and loads it after Kiln.",
            proxy_text(dinput8.expect("some")))),
    }
    let Some(r) = receipt else { return };
    let modified = crate::install::modified_files(game, r);
    let (missing, changed): (Vec<String>, Vec<String>) = modified.into_iter().partition(|p| !rel(game, p).exists());
    let names = |v: &[String]| {
        let mut s = v.iter().take(12).cloned().collect::<Vec<_>>().join(", ");
        if v.len() > 12 {
            let _ = write!(s, " and {} more", v.len() - 12);
        }
        s
    };
    if !missing.is_empty() {
        cx.find("files-missing", Level::Problem, format!(
            "{} of Kiln's installed files {} missing: {}. An antivirus often removes or quarantines DLLs like these: restore them from its quarantine or add an exception for the game folder, then reinstall Kiln on the launcher's Runtime page.",
            missing.len(), if missing.len() == 1 { "is" } else { "are" }, names(&missing)));
    }
    if !changed.is_empty() {
        cx.find("files-changed", Level::Warning, format!(
            "{} of Kiln's installed files changed since the install: {}. Another installer, a manual copy or an antivirus changed them; reinstalling Kiln puts them back.",
            changed.len(), names(&changed)));
    }
}

/// (dev.29.18, inbox 92) The last install, update, Repair or rollback of Kiln in this game folder failed because Windows
/// refused one of Kiln's DLLs or exes (an antivirus, or another program: crate::blocked), as launcher.log says, and no
/// install worked since (the receipt is older, or there is none).
fn check_blocked_install(cx: &mut Ctx, launcher_log: &str, facts: &Facts) {
    let Some(game) = facts.game.as_deref() else { return };
    let Some(l) = crate::blocked::last_in_log(launcher_log, game) else { return };
    let at = crate::util::parse_rfc3339(&l.at);
    if facts.receipt_at.is_some_and(|r| at.is_none_or(|a| r >= a)) {
        return;
    }
    cx.find("install-blocked", Level::Problem, crate::blocked::finding_text(&l));
}

/// Other engines' own loaders under the proxy names the game loads (EML's dbghelp.dll, SET's powrprof.dll ...).
/// `ran`: the kinds whose plugin wrote at the last start that it did not stand aside (kiln-greeneye: the loader's
/// claim was not there): the loader file is in the folder but did not start, and Kiln ran its mods itself.
fn check_loaders_in_folder(cx: &mut Ctx, proxies: &[crate::engines::ProxySlot], platform: Option<Platform>, aside: &[ModKind],
                           ran: &[ModKind]) {
    use crate::engines::Engine;
    for p in proxies.iter().filter(|p| !p.name.eq_ignore_ascii_case("dinput8.dll")) {
        let Some(engine) = Engine::of_proxy(p.class.kind).filter(|e| *e != Engine::Kiln) else { continue };
        let Some(kind) = ModKind::ALL.into_iter().find(|k| k.engine() == Some(engine)) else { continue };
        if aside.contains(&kind) {
            continue; // the own-loader finding says it, from what the plugin saw
        }
        let windows = platform == Some(Platform::Windows);
        // a modified EML loader (Holster Toggle's dbghelp.dll): its own code runs only while it is the loader that runs
        let is = match p.class.modified.as_deref().filter(|_| engine == Engine::Eml) {
            Some(what) => format!("{} is a modified EML loader with code of its own ({what})", p.name),
            None => format!("{} is {}'s own loader", p.name, engine.name()),
        };
        let own_code = if p.class.modified.is_some() && engine == Engine::Eml { " nor its own code" } else { "" };
        if ran.contains(&kind) {
            // r1111 (Steam Deck, no dbgcore override): the note said kiln-greeneye stood aside while it had run the mods
            cx.find("loader-in-folder", Level::Info, format!(
                "{is}. It did not start at the last start ({}), so Kiln's {} plugin ran the {} mods itself{}.",
                if windows { "something kept it from loading" } else { "under Wine or Proton it loads only with a DLL override for that name" },
                short_name(engine), short_name(engine),
                if own_code.is_empty() { "" } else { " (their EML part; the loader's own code did not run)" }));
            continue;
        }
        cx.find("loader-in-folder", if windows { Level::Warning } else { Level::Info }, format!(
            "{is}. {}, and Kiln's {} plugin then stands aside for it: the {} mods in the profile do not load through Kiln.{}",
            if windows { "On Windows the game always loads it" } else { "Under Wine or Proton it loads only with a DLL override for that name" },
            short_name(engine), short_name(engine),
            if own_code.is_empty() || windows { String::new() } else {
                format!(" Without that override neither EML{own_code} runs from it, and Kiln runs the EML mods' data part itself.")
            }));
    }
}

/// A game-folder `dbghelp.dll` may lack a function Wine needs to load a .NET assembly.
fn check_foreign_dbghelp(cx: &mut Ctx, game: &Path, proxies: &[crate::engines::ProxySlot], dbghelp_failure: bool) {
    use crate::pe::ProxyKind;
    let Some(p) = proxies.iter().find(|p| p.name.eq_ignore_ascii_case("dbghelp.dll")
        && !matches!(p.class.kind, ProxyKind::None | ProxyKind::NotDll | ProxyKind::Kiln | ProxyKind::OptiScaler)) else { return };
    let known = crate::engines::Engine::of_proxy(p.class.kind).map(|e| e.name().to_string());
    // a known loader without a fault already has its own line (check_loaders_in_folder)
    if known.is_some() && !dbghelp_failure {
        return;
    }
    let who = known.unwrap_or_else(|| {
        let Some(bytes) = read_plain_bounded(&game.join(&p.name), 64 << 20) else { return "version unavailable".into() };
        let mut about: Vec<String> = ["FileDescription", "CompanyName"].iter().filter_map(|k| crate::library::dll_version_text(&bytes, k)).collect();
        about.extend(crate::library::dll_file_version(&bytes).map(|v| format!("file version {v}")));
        if about.is_empty() { "another tool; the file has no name or version in it".into() } else { about.join(", ") }
    });
    if dbghelp_failure {
        cx.find("foreign-dbghelp", Level::Problem, format!(
            ".NET failed to start (0x8007013d). If Wine or Proton loaded {} from the game folder ({who}), it may lack a function .NET needs. \
             Please update Kiln and check the clr lines in kiln.log.", p.name));
    } else {
        cx.find("foreign-dbghelp", Level::Info, format!(
            "The game folder contains {} ({who}). The game can load it in place of the system copy.", p.name));
    }
}

/// The mods in the game folder: [`crate::found::scan`] over the game's profile.json, the same scan as the launcher's
/// Game folder panel. None without a game or a profile.json.
fn found_in_game(install: Option<&GameInstall>, dirs: Option<&DataDirs>, profile: Option<&ProfileFile>) -> Option<crate::found::FoundReport> {
    let (Some(p), Some(install)) = (profile, install) else { return None };
    // without the launcher's data folder (a server's report) no Library copy is known: the scan matches by id only
    let none = DataDirs::at(install.path.join(crate::paths::game::KILN).join(".no-launcher-data"));
    Some(crate::found::scan(dirs.unwrap_or(&none), install, &profile_view(p)))
}

/// Mods that are on and change the game outside Kiln (crate::outside_mods): support sees them at once.
fn check_outside_mods(cx: &mut Ctx, install: Option<&GameInstall>, dirs: Option<&DataDirs>, profile: Option<&ProfileFile>, found: Option<&crate::found::FoundReport>) {
    let Some(install) = install else { return };
    let names = crate::outside_mods::in_game(dirs, &install.path, profile, found);
    if !names.is_empty() {
        cx.find("outside-mods", Level::Warning, crate::outside_mods::text(&names));
    }
}

/// Mods in the game folder the active profile does not load (drop-ins switched off, an engine the profile manages), of
/// [`found_in_game`].
fn check_unlisted(cx: &mut Ctx, install: Option<&GameInstall>, profile: Option<&ProfileFile>, found: Option<&crate::found::FoundReport>) {
    let (Some(p), Some(install), Some(found)) = (profile, install, found) else { return };
    // Kiln not installed: the not-installed finding says what to do
    if !found.kiln_installed {
        return;
    }
    let off: Vec<&crate::found::FoundMod> = found.mods.iter().filter(|m| m.state == crate::found::FoundState::Off).collect();
    if off.is_empty() {
        return;
    }
    let server = install.kind == GameKind::Server;
    let profile_name = p.name.as_deref().unwrap_or(&p.id);
    let kind_of = |m: &crate::found::FoundMod| m.kind.map(kind_name).unwrap_or("folder");
    let (sf_off, other): (Vec<&crate::found::FoundMod>, Vec<&crate::found::FoundMod>) =
        off.iter().copied().partition(|m| m.is_shroudforge_switched_off());

    if sf_off.is_empty() {
        let mut kinds: Vec<&str> = other.iter().map(|m| kind_of(m)).collect();
        kinds.dedup();
        let shown: Vec<String> = other.iter().take(15).map(|m| format!("{} ({})", m.path, kind_of(m))).collect();
        cx.find("unlisted-mods", Level::Warning, format!(
            "{} in the game folder {} not loaded by the profile '{}': {}{}. Add {} to the profile in the Library, or turn on drop-ins for {} in the profile's settings.",
            plural(other.len(), "mod", "mods"), if other.len() == 1 { "is" } else { "are" }, profile_name,
            shown.join(", "), if other.len() > 15 { ", ..." } else { "" }, if other.len() == 1 { "it" } else { "them" }, kinds.join(", ")));
        return;
    }

    let sf_shown: Vec<String> = sf_off.iter().take(15).map(|m| format!("{} ({})", m.path, kind_of(m))).collect();
    let sf_one = sf_off.len() == 1;
    let sf_action = if server {
        format!(
            "A server has no in-game menu: remove {} from mods/ and add {} with Add mods so Kiln places its own {} switched on.",
            if sf_one { "the folder" } else { "the folders" },
            if sf_one { "it" } else { "them" },
            if sf_one { "copy" } else { "copies" }
        )
    } else {
        format!(
            "Play has no Add button for {} and EML drop-ins do not switch {} on: switch {} on in-game (MODS > Mods > ShroudForge) and restart, or remove {} from mods/ and add {} with Add mods.",
            if sf_one { "it" } else { "them" },
            if sf_one { "it" } else { "them" },
            if sf_one { "it" } else { "them" },
            if sf_one { "the folder" } else { "the folders" },
            if sf_one { "it" } else { "them" }
        )
    };
    if other.is_empty() {
        cx.find("unlisted-mods", Level::Warning, format!(
            "{} hand-placed EML {} in the {} folder {} switched off in ShroudForge while ShroudForge manages EML for the profile '{}': {}{}. {sf_action}",
            sf_off.len(), if sf_one { "mod" } else { "mods" }, if server { "server" } else { "game" },
            if sf_one { "is" } else { "are" }, profile_name,
            sf_shown.join(", "), if sf_off.len() > 15 { ", ..." } else { "" }));
        return;
    }

    let mut kinds: Vec<&str> = other.iter().map(|m| kind_of(m)).collect();
    kinds.dedup();
    let other_shown: Vec<String> = other.iter().take(15).map(|m| format!("{} ({})", m.path, kind_of(m))).collect();
    cx.find("unlisted-mods", Level::Warning, format!(
        "{} in the game folder {} not loaded by the profile '{}': {}{} (add {} to the profile in the Library, or turn on drop-ins for {} in the profile's settings). \
         Also {} hand-placed EML {} switched off in ShroudForge: {}{}. {sf_action}",
        plural(other.len(), "mod", "mods"), if other.len() == 1 { "is" } else { "are" }, profile_name,
        other_shown.join(", "), if other.len() > 15 { ", ..." } else { "" },
        if other.len() == 1 { "it" } else { "them" }, kinds.join(", "),
        sf_off.len(), if sf_one { "mod is" } else { "mods are" },
        sf_shown.join(", "), if sf_off.len() > 15 { ", ..." } else { "" }));
}

/// Kiln or .NET runtime DLLs mistakenly imported into the mod Library (KR-ZY7P).
fn check_runtime_in_library(cx: &mut Ctx, dirs: &DataDirs) {
    let entries = crate::library::runtime_dll_entries(dirs);
    if entries.is_empty() {
        return;
    }
    let count = entries.len();
    let shown: Vec<&str> = entries.iter().take(5).map(|(_, name)| name.as_str()).collect();
    let files = if count > shown.len() {
        format!("{}, ...", shown.join(", "))
    } else {
        shown.join(", ")
    };
    let one = count == 1;
    cx.find("runtime-in-library", Level::Warning, format!(
        "The Library holds {count} Kiln or .NET runtime {} imported as {} ({files}). {}: close the game, remove any added to a profile, then run Settings > Mods & profiles > Library > Clean up.",
        if one { "DLL" } else { "DLLs" },
        if one { "a mod" } else { "mods" },
        if one { "It is not a mod" } else { "They are not mods" }
    ));
}

/// The progress.json of a start that began at `launched` (unix seconds) or later, give or take boot.json's 30 s, and ended
/// while Kiln was starting: not `ready`, `idle` or `failed` (each written with boot.json, or after it).
fn stopped_while_starting(game: &Path, launched: i64) -> Option<crate::start_progress::Progress> {
    let p = crate::start_progress::parse_progress(&std::fs::read_to_string(rel(game, crate::start_progress::PROGRESS_JSON)).ok()?)?;
    let started = crate::start_progress::parse_ms(&p.started)?.div_euclid(1000);
    (started + 30 >= launched && !p.is_final()).then_some(p)
}

/// The step a start began last, as the launcher's start window says it: "Running the early plugins (ShroudForge, 3 of 5)",
/// or for 1.0 structured progress steps "Preparing the game's files: <mod>, 3 of 14" / "Reading the game's data after an
/// update: 62 %".
fn progress_step(p: &crate::start_progress::Progress) -> Option<String> {
    let s = p.steps.last()?;
    let label = if s.label.is_empty() { s.id.as_str() } else { s.label.as_str() };
    if let Some(kind) = crate::start_progress::parse_detail(label, s.detail.as_deref()) {
        return Some(crate::start_progress::format_detail(&kind));
    }
    let count = match (s.done, s.total) {
        (Some(d), Some(t)) => Some(format!("{d} of {t}")),
        _ => None,
    };
    let more: Vec<String> = [s.detail.clone().filter(|d| !d.is_empty()), count].into_iter().flatten().collect();
    Some(if more.is_empty() { label.to_string() } else { format!("{label} ({})", more.join(", ")) })
}

fn prefer_system32_why(ps: &PreferSystem32Report, game_running: bool, via_steam: bool, exe: &str) -> String {
    if !via_steam {
        let launcher = if ps.launcher == Some(true) {
            " Kiln Launcher also inherited this flag (often from its installer): close and reopen Kiln Launcher from the Start menu before starting again."
        } else {
            ""
        };
        return format!(
            " Windows started {exe} with \"Prefer System32\" image loading (PreferSystem32Images), so Windows loaded System32's dinput8.dll instead of Kiln's. \
             Close {exe} and start it again.{launcher} If it happens again, check Windows Exploit Protection settings for {exe}."
        );
    }
    let who = if game_running || ps.game == Some(true) {
        " Windows started enshrouded.exe with \"Prefer System32\" image loading (PreferSystem32Images), so Windows loaded System32's dinput8.dll instead of Kiln's."
    } else {
        " Steam (steam.exe) currently has Windows' \"Prefer System32\" image loading (PreferSystem32Images), which passes to enshrouded.exe so Windows loads System32's dinput8.dll instead of Kiln's."
    };
    let action = match ps.steam {
        Some(true) => " Steam itself inherited this flag: close Enshrouded, quit Steam completely via Steam > Exit (system tray -> Exit), start Steam fresh from the Start menu (and close and reopen Kiln Launcher if opened right after installing), and press Play again.",
        Some(false) => " Steam itself does not have this flag, so Windows or Steam set PreferSystem32 on the game process: close Enshrouded, quit Steam completely via Steam > Exit, start Steam fresh from the Start menu, and press Play again. If it happens again, check Windows Exploit Protection settings for enshrouded.exe.",
        None => " Close Enshrouded, quit Steam completely via Steam > Exit (system tray -> Exit), start Steam fresh from the Start menu (and reopen Kiln Launcher if opened right after installing), and press Play again, or check Windows Exploit Protection settings for enshrouded.exe.",
    };
    format!("{who}{action}")
}

#[derive(Default)]
struct ProxyBootCtx<'a> {
    proxy_log: bool,
    proxy_log_current: bool,
    proxy_state: Option<&'a crate::logs::ProxyState>,
    proxy_time: Option<SystemTime>,
    proxy_started_at: Option<SystemTime>,
    kiln_log_boot: Option<&'a crate::logs::BootState>,
    kiln_log_time: Option<SystemTime>,
    game_log_time: Option<SystemTime>,
    proxies: &'a [crate::engines::ProxySlot],
    sf_client_log_included: bool,
    now: Option<SystemTime>,
}

fn proxy_stage_short(ps: &crate::logs::ProxyState) -> &'static str {
    if ps.play_once_vanilla {
        "play-once vanilla"
    } else if ps.entry_gate_failed {
        "entry gate not installed; Kiln is off"
    } else if ps.entry_gate_after_boot {
        "entry gate installed; post-boot entry patch noted"
    } else if ps.chain_handled {
        "entry gate installed; chain handled"
    } else if ps.entry_gate_installed {
        "entry gate installed"
    } else {
        "opened proxy.log (before entry gate)"
    }
}

fn proxy_stage_detail(ps: &crate::logs::ProxyState) -> &'static str {
    if ps.entry_gate_failed {
        "could not install its entry gate (\"entry gate not installed; Kiln is off\")"
    } else if ps.entry_gate_after_boot {
        "reached its post-boot entry gate handoff"
    } else if ps.chain_handled {
        "ran its entry gate and handled chained DLLs, before Kiln's core wrote kiln.log or boot.json"
    } else if ps.entry_gate_installed {
        "stopped after \"entry gate installed\" (before the game's entry point reached Kiln's core)"
    } else {
        "stopped right after opening kiln/logs/proxy.log (before installing its entry gate)"
    }
}

/// Confirmed non-Kiln mod/DLL loaders found in the game folder (PE-verified, never by filename alone and excluding
/// graphics tools like OptiScaler/ReShade).
fn confirmed_other_loaders(proxies: &[crate::engines::ProxySlot]) -> Vec<String> {
    use crate::engines::Engine;
    proxies
        .iter()
        .filter(|p| !p.name.eq_ignore_ascii_case("dinput8.dll"))
        .filter_map(|p| {
            let engine = Engine::of_proxy(p.class.kind).filter(|e| *e != Engine::Kiln)?;
            if matches!(engine, Engine::OptiScaler | Engine::ReShade | Engine::Aldrich | Engine::LiveMap | Engine::SharedXp) {
                return None;
            }
            let label = match p.class.modified.as_deref().filter(|_| engine == Engine::Eml) {
                Some(what) => format!("{} (modified EML: {what})", p.name),
                None => format!("{} ({})", p.name, engine.name()),
            };
            Some(label)
        })
        .collect()
}

fn stale_logs_note(
    boot: Option<&crate::state::BootJson>,
    boot_time: Option<SystemTime>,
    kiln_log_boot: Option<&crate::logs::BootState>,
    kiln_log_time: Option<SystemTime>,
) -> String {
    let kiln_part = match kiln_log_boot.filter(|b| b.started) {
        Some(k) => {
            let mut details = Vec::new();
            if let Some(t) = kiln_log_time {
                details.push(rfc(t));
            }
            if let Some(p) = k.pid {
                details.push(format!("pid {p}"));
            }
            if details.is_empty() {
                "kiln.log is from an earlier start".into()
            } else {
                format!("kiln.log is older ({})", details.join(", "))
            }
        }
        None => match kiln_log_time {
            Some(t) => format!("kiln.log is older ({})", rfc(t)),
            None => "kiln.log is missing".into(),
        },
    };
    let boot_part = match boot {
        Some(b) => {
            let when = if !b.written.is_empty() {
                Some(b.written.clone())
            } else {
                boot_time.map(rfc)
            };
            match when {
                Some(w) => format!("boot.json is older ({w}, pid {})", b.pid),
                None => format!("boot.json is older (pid {})", b.pid),
            }
        }
        None => match boot_time {
            Some(t) => format!("boot.json is older or unreadable ({})", rfc(t)),
            None => "boot.json is missing".into(),
        },
    };
    format!("{kiln_part}; {boot_part}")
}

fn proxy_loaders_and_inspect(install: &GameInstall, ctx: &ProxyBootCtx<'_>) -> String {
    let loaders = confirmed_other_loaders(ctx.proxies);
    let mut out = String::new();
    if !loaders.is_empty() {
        let _ = write!(
            out,
            " Other confirmed loaders in the game folder: {}. Their presence alone does not identify which component held startup.",
            loaders.join(", ")
        );
    }
    let game_log_name = if install.kind == GameKind::Server { GAME_LOGS[1] } else { GAME_LOGS[0] };
    let has_sf_loader = install.kind != GameKind::Server
        && ctx.proxies.iter().any(|p| p.class.kind == ProxyKind::ShroudForge);
    if ctx.sf_client_log_included || has_sf_loader {
        let _ = write!(
            out,
            " Inspect kiln/logs/proxy.log, {game_log_name}, shroudforge/logs/shroudforge-client.log (if present), and Kiln Doctor."
        );
    } else {
        let _ = write!(out, " Inspect kiln/logs/proxy.log, {game_log_name}, and Kiln Doctor.");
    }
    out
}

/// The last start did not load Kiln, or loaded Kiln's proxy without finishing Kiln's boot: the game runs without a
/// fresh boot.json, a launch from the launcher wrote none, or proxy.log records an incomplete start. Under Proton
/// without the DLL override, or Windows PreferSystem32Images, explains why only when the proxy did not run.
#[allow(clippy::too_many_arguments)]
fn check_not_loaded(cx: &mut Ctx, install: Option<&GameInstall>, dirs: Option<&DataDirs>, kiln_there: bool,
    boot: Option<&crate::state::BootJson>, boot_time: Option<SystemTime>, ctx: &ProxyBootCtx<'_>, facts: &Facts) {
    let Some(i) = install else { return };
    if !kiln_there {
        return;
    }
    let ps = &facts.prefer_system32;
    let via_steam = i.kind == GameKind::Client && !facts.direct;
    let ps_why = (ps.game == Some(true) && !ctx.proxy_log_current)
        .then(|| prefer_system32_why(ps, facts.running, via_steam, &i.exe))
        .or_else(|| (via_steam && !facts.running && ps.steam == Some(true)).then(|| prefer_system32_why(ps, false, true, &i.exe)));
    let proton = i.platform == Platform::Proton;
    let why = if let Some(w) = ps_why {
        w
    } else if facts.direct && i.platform != Platform::Windows {
        // a direct start sets WINEDLLOVERRIDES itself (direct.rs): its own output says what went wrong
        " The launcher starts this game directly with dinput8 native first: see launcher/game-start.log for what umu-run, Proton or Wine said, and check that dinput8.dll in the game folder is Kiln's.".to_string()
    } else if proton && facts.has_dinput8_override {
        // The override is already set: repeating it cannot fix a failed start.
        " Check Steam's launch options for Enshrouded (WINEDLLOVERRIDES) and the Proton version.".to_string()
    } else if proton {
        format!(" If Steam did not load Kiln's dinput8.dll, try this fallback in Enshrouded's Steam launch options: {}. If Kiln still does not load, check the Proton version and kiln/logs/proxy.log.", facts.override_advice.as_deref().unwrap_or(crate::game::DLL_OVERRIDE_ADVICE))
    } else {
        " Check that dinput8.dll in the game folder is Kiln's and that no antivirus blocks it.".to_string()
    };

    let proxy_state = ctx.proxy_state.filter(|p| p.started);
    let proxy_event_sec = ctx.proxy_started_at.or(ctx.proxy_time).map(crate::util::unix);
    let boot_at = boot_time.map(crate::util::unix);
    let kiln_log_at = ctx.kiln_log_time.map(crate::util::unix);
    let game_log_at = ctx.game_log_time.map(crate::util::unix);
    let last_launch = dirs.and_then(|d| crate::launch::last_launch(d, i).ok().flatten());
    let last_launched_sec = last_launch
        .as_ref()
        .and_then(|l| crate::util::parse_rfc3339(&l.launched));
    let progress_path = rel(&i.path, crate::start_progress::PROGRESS_JSON);
    let progress = head(&progress_path, 256 * 1024)
        .ok()
        .flatten()
        .filter(|(_, cut)| !*cut)
        .and_then(|(b, _)| std::str::from_utf8(&b).ok().and_then(crate::start_progress::parse_progress));
    let progress_time = regular_mtime(&progress_path);
    let progress_sec = progress
        .as_ref()
        .and_then(|p| crate::start_progress::parse_ms(&p.started).map(|m| m.div_euclid(1000)))
        .or_else(|| progress_time.map(crate::util::unix));

    let boot_matches_proxy = |p: &crate::logs::ProxyState| -> bool {
        let Some(b) = boot else { return false };
        let pid_ok = p.pid.is_none_or(|pp| pp == b.pid);
        let time_ok = boot_at.zip(proxy_event_sec).is_none_or(|(ba, pa)| {
            ba + 10 >= pa
                // After a slow boot (>450 s), gate_entry may append a post-boot entry-gate line to proxy.log
                // after boot.json was written, causing proxy_start() to return None and proxy_event_sec to reflect
                // that post-boot append time rather than process start.
                || (p.pid == Some(b.pid) && p.entry_gate_after_boot && ctx.proxy_started_at.is_none() && ba + 300 >= pa)
        });
        pid_ok && time_ok
    };
    let kiln_log_matches_proxy = |p: &crate::logs::ProxyState| -> bool {
        let Some(k) = ctx.kiln_log_boot.filter(|b| b.started) else { return false };
        let pid_ok = k.pid.zip(p.pid).is_none_or(|(kp, pp)| kp == pp);
        let time_ok = kiln_log_at.zip(proxy_event_sec).is_none_or(|(ka, pa)| ka + 10 >= pa);
        pid_ok && time_ok
    };
    let progress_matches_proxy = |p: &crate::logs::ProxyState| -> bool {
        let Some(pr) = progress.as_ref() else { return false };
        let pid_ok = p.pid.is_none_or(|pp| pr.pid == 0 || pr.pid == pp);
        let time_ok = progress_sec.zip(proxy_event_sec).is_none_or(|(ps_sec, pa)| ps_sec + 10 >= pa);
        pid_ok && time_ok
    };
    let pid_text = |p: &crate::logs::ProxyState| -> String {
        p.pid.map(|pid| format!(", pid {pid}")).unwrap_or_default()
    };
    let game_log_name = if i.kind == GameKind::Server { GAME_LOGS[1] } else { GAME_LOGS[0] };

    let mut said = false;
    if facts.running {
        let current = boot.is_some_and(|b| crate::launch::boot_is_current(i, b));
        if !current {
            let unknown_start_stale = facts.running_started.is_none()
                && (boot_at.zip(proxy_event_sec).is_some_and(|(ba, pa)| ba > pa + 10)
                    || last_launched_sec.zip(proxy_event_sec).is_some_and(|(la, pa)| pa + 30 < la)
                    || (i.platform != Platform::Windows && facts.override_not_loaded.is_some()));
            let proxy_running_current = proxy_state.filter(|p| {
                ctx.proxy_log_current
                    && !unknown_start_stale
                    && (i.platform != Platform::Windows
                        || facts.running_pid.zip(p.pid).is_none_or(|(rp, pp)| rp == pp))
            });
            if let Some(p) = proxy_running_current {
                if p.play_once_vanilla {
                    said = true;
                } else {
                    let prog_running = progress.as_ref().filter(|pr| {
                        crate::launch::written_after_start(progress_time, facts.running_started)
                            && (i.platform != Platform::Windows || facts.running_pid.is_none_or(|rp| pr.pid == 0 || pr.pid == rp))
                            && p.pid.is_none_or(|pp| pr.pid == 0 || pr.pid == pp)
                    });
                    let kiln_running = ctx.kiln_log_boot.is_some_and(|k| {
                        k.started
                            && crate::launch::written_after_start(ctx.kiln_log_time, facts.running_started)
                            && (i.platform != Platform::Windows || facts.running_pid.zip(k.pid).is_none_or(|(rp, kp)| rp == kp))
                            && p.pid.zip(k.pid).is_none_or(|(pp, kp)| pp == kp)
                    });
                    if let Some(pr) = prog_running.filter(|pr| pr.state == "failed") {
                        let step = progress_step(pr).map(|s| format!(" at \"{s}\"")).unwrap_or_default();
                        cx.find(
                            "proxy-boot-incomplete",
                            Level::Problem,
                            format!(
                                "The game is running and Kiln's proxy (dinput8.dll{}) loaded and started Kiln's core, but Kiln failed during startup{step} before writing boot.json ({}). Because kiln/logs/proxy.log is from this start, dinput8.dll was not missing or skipped. Inspect kiln/logs/kiln.log, kiln/logs/proxy.log, and {game_log_name}.",
                                pid_text(p),
                                crate::start_progress::PROGRESS_JSON,
                            ),
                        );
                        said = true;
                    } else if prog_running.is_some_and(|pr| !pr.is_final()) || kiln_running {
                        cx.find(
                            "proxy-starting",
                            Level::Info,
                            format!(
                                "The game is still starting: Kiln's proxy (dinput8.dll{}) loaded and Kiln's core has started, with no boot.json yet. Wait for startup to finish before treating this as a failure.",
                                pid_text(p),
                            ),
                        );
                        said = true;
                    } else if p.entry_gate_failed {
                        let stale = stale_logs_note(boot, boot_time, ctx.kiln_log_boot, ctx.kiln_log_time);
                        let tail = proxy_loaders_and_inspect(i, ctx);
                        cx.find(
                            "proxy-boot-incomplete",
                            Level::Problem,
                            format!(
                                "The game is running and Kiln's proxy (dinput8.dll{}) loaded in this start, but {} so Kiln's core did not start ({stale}). Because kiln/logs/proxy.log is from this start, dinput8.dll was not missing or skipped.{tail}",
                                pid_text(p),
                                proxy_stage_detail(p),
                            ),
                        );
                        said = true;
                    } else {
                        let now = ctx.now.unwrap_or_else(SystemTime::now);
                        let started_at = facts.running_started.or(ctx.proxy_started_at).or(ctx.proxy_time);
                        let elapsed = started_at.and_then(|s| now.duration_since(s).ok());
                        if elapsed.is_none_or(|e| e < EARLY_PROXY_WAIT) {
                            cx.find(
                                "proxy-starting",
                                Level::Info,
                                format!(
                                    "The game is starting now: Kiln's proxy (dinput8.dll{}) loaded and reached \"{}\", with no fresh kiln.log or boot.json yet. Early startup can still be running before Kiln's core starts; wait for startup to finish before treating this as a failure.",
                                    pid_text(p),
                                    proxy_stage_short(p),
                                ),
                            );
                        } else {
                            let secs = elapsed.unwrap().as_secs();
                            let stale = stale_logs_note(boot, boot_time, ctx.kiln_log_boot, ctx.kiln_log_time);
                            let tail = proxy_loaders_and_inspect(i, ctx);
                            cx.find(
                                "proxy-boot-incomplete",
                                Level::Warning,
                                format!(
                                    "The game has been running for about {secs} s and Kiln's proxy (dinput8.dll{}) loaded in this start, reaching \"{}\", with no fresh kiln.log or boot.json yet ({stale}). Because kiln/logs/proxy.log is from this start, dinput8.dll was not missing or skipped. If another component is still preparing game data, startup may still be running slowly rather than hung.{tail}",
                                    pid_text(p),
                                    proxy_stage_short(p),
                                ),
                            );
                        }
                        said = true;
                    }
                }
            } else {
                cx.find("not-loaded", Level::Problem, format!("The game runs now, but Kiln did not start in it: there is no boot.json from this start.{why}"));
                said = true;
            }
        }
    } else if let Some(last) = last_launch.as_ref()
        && let Some(launched) = last_launched_sec
        && last.mode != crate::launch::LaunchMode::Vanilla
    {
        if boot_at.is_none_or(|b| b + 30 < launched) {
            let boot_is = boot_at.map(|b| format!("older ({})", crate::util::rfc3339(b))).unwrap_or_else(|| "missing".into());
            // Kiln loaded in that start when its progress.json is of it: the game ended while Kiln was starting (KR-YNQZ:
            // in ShroudForge's early step, 1.2 s in), which is no reason to doubt dinput8.dll
            if let Some(p) = stopped_while_starting(&i.path, launched) {
                let secs = p.at_ms as f64 / 1000.0;
                let at = progress_step(&p).map(|s| format!("its last step, {secs:.1} s in, was \"{s}\""))
                    .unwrap_or_else(|| format!("{secs:.1} s in, before its first step"));
                cx.find("not-loaded", Level::Problem, format!("The last start from the launcher ({}) loaded Kiln (pid {}), but the game ended before Kiln finished starting: \
                    {at} ({}), and boot.json is {boot_is}.", last.launched, p.pid, crate::start_progress::PROGRESS_JSON));
                said = true;
            } else if let Some(p) = proxy_state.filter(|_| proxy_event_sec.is_some_and(|t| t + 30 >= launched)) {
                if p.play_once_vanilla {
                    said = true;
                } else if kiln_log_matches_proxy(p) || progress_matches_proxy(p) {
                    let core_src = match (kiln_log_matches_proxy(p), progress_matches_proxy(p)) {
                        (true, true) => "kiln.log and progress.json are from that start",
                        (true, false) => "kiln.log is from that start",
                        _ => "progress.json is from that start",
                    };
                    let step = progress_matches_proxy(p)
                        .then(|| progress.as_ref().and_then(progress_step))
                        .flatten()
                        .map(|s| format!(" at \"{s}\""))
                        .unwrap_or_default();
                    cx.find(
                        "proxy-boot-incomplete",
                        Level::Problem,
                        format!(
                            "The last start from the launcher ({}) loaded Kiln's proxy (dinput8.dll{}) and started Kiln's core ({core_src}), but ended{step} without writing a fresh boot.json (boot.json is {boot_is}). Because kiln/logs/proxy.log is from that start, dinput8.dll was not missing or skipped. Inspect kiln/logs/kiln.log, kiln/logs/proxy.log, and {game_log_name} for the later startup failure.",
                            last.launched,
                            pid_text(p),
                        ),
                    );
                    said = true;
                } else {
                    let stale = stale_logs_note(boot, boot_time, ctx.kiln_log_boot, ctx.kiln_log_time);
                    let tail = proxy_loaders_and_inspect(i, ctx);
                    cx.find(
                        "proxy-boot-incomplete",
                        Level::Problem,
                        format!(
                            "The last start from the launcher ({}) ran Kiln's proxy (dinput8.dll{}), which {}, and wrote no fresh kiln.log or boot.json ({stale}). Because kiln/logs/proxy.log is from that start, Kiln's proxy loaded (dinput8.dll was not missing or skipped).{tail}",
                            last.launched,
                            pid_text(p),
                            proxy_stage_detail(p),
                        ),
                    );
                    said = true;
                }
            } else {
                cx.find("not-loaded", Level::Problem, format!("The last start from the launcher ({}) did not load Kiln: boot.json is {boot_is}.{why}", last.launched));
                said = true;
            }
        }
    }
    if !said && !facts.running
        && let Some(p) = proxy_state
        && !p.play_once_vanilla
        && facts.override_not_loaded.is_none()
        && !boot_matches_proxy(p)
    {
        let kiln_matches = kiln_log_matches_proxy(p);
        let prog_matches = progress_matches_proxy(p);
        let boot_is_newer = boot_at.zip(proxy_event_sec).is_some_and(|(ba, pa)| ba > pa + 10);
        // Only a kiln.log from a DIFFERENT start supersedes proxy.log; a matching-PID kiln.log belongs to this start.
        let kiln_log_is_newer = !kiln_matches
            && kiln_log_at.zip(proxy_event_sec).is_some_and(|(ka, pa)| ka > pa + 10);
        let this_start_latest = [
            proxy_event_sec,
            kiln_matches.then_some(kiln_log_at).flatten(),
            prog_matches.then(|| progress_time.map(crate::util::unix)).flatten(),
        ]
        .into_iter()
        .flatten()
        .max();
        let game_log_much_newer = game_log_at.zip(this_start_latest).is_some_and(|(ga, sa)| ga > sa + 600);
        if !boot_is_newer && !kiln_log_is_newer && !game_log_much_newer {
            if kiln_matches || prog_matches {
                let core_src = match (kiln_matches, prog_matches) {
                    (true, true) => "kiln.log and progress.json match that proxy start",
                    (true, false) => "kiln.log matches that proxy start",
                    _ => "progress.json matches that proxy start",
                };
                let step = prog_matches
                    .then(|| progress.as_ref().and_then(progress_step))
                    .flatten()
                    .map(|s| format!(" at \"{s}\""))
                    .unwrap_or_default();
                let boot_is = boot
                    .map(|b| format!("older ({}, pid {})", if !b.written.is_empty() { b.written.clone() } else { boot_time.map(rfc).unwrap_or_else(|| "?".into()) }, b.pid))
                    .unwrap_or_else(|| "missing".into());
                cx.find(
                    "proxy-boot-incomplete",
                    Level::Problem,
                    format!(
                        "The last recorded start ran Kiln's proxy (dinput8.dll{}) and started Kiln's core ({core_src}), but ended{step} without writing a matching boot.json (boot.json is {boot_is}). Because kiln/logs/proxy.log is from that start, dinput8.dll was not missing or skipped. Inspect kiln/logs/kiln.log, kiln/logs/proxy.log, and {game_log_name} for the later startup failure.",
                        pid_text(p),
                    ),
                );
            } else {
                let stale = stale_logs_note(boot, boot_time, ctx.kiln_log_boot, ctx.kiln_log_time);
                let tail = proxy_loaders_and_inspect(i, ctx);
                cx.find(
                    "proxy-boot-incomplete",
                    Level::Problem,
                    format!(
                        "The last recorded start ran Kiln's proxy (dinput8.dll{}), which {}, and wrote no matching kiln.log or boot.json ({stale}). Because kiln/logs/proxy.log is from that start, Kiln's proxy loaded (dinput8.dll was not missing or skipped).{tail}",
                        pid_text(p),
                        proxy_stage_detail(p),
                    ),
                );
            }
            said = true;
        }
    }
    let game_log = ["enshrouded.log", "logs/enshrouded_server.log"].iter().any(|l| rel(&i.path, l).is_file());
    if !said && boot.is_none() && !ctx.proxy_log && game_log {
        cx.find("not-loaded", Level::Problem, format!("The game has run here, but Kiln never started: there is no kiln/logs/proxy.log and no boot.json.{why}"));
        said = true;
    }
    if !said && proton && facts.override_missing {
        let set = facts.override_advice.as_deref().unwrap_or(crate::game::DLL_OVERRIDE_ADVICE);
        let text = match &facts.override_not_loaded {
            Some(at) => format!("The last start under Proton{at} did not load Kiln's dinput8.dll (kiln/logs/proxy.log and kiln/state/boot.json are older), \
                and Steam's launch options for Enshrouded have no dinput8 override. Set: {set}"),
            None => format!("Steam's launch options for Enshrouded have no dinput8 override: under Proton Kiln may not load. Set: {set}"),
        };
        cx.find("proton-override", Level::Warning, text);
    }
}

fn tail_truncate(body: &str, left: usize) -> String {
    if body.len() <= left {
        return body.to_string();
    }
    let header_for = |dropped: usize| format!("[... truncated {dropped} earlier bytes; the report reached its size limit ...]\n");
    let hdr_cap = header_for(body.len()).len();
    if left <= hdr_cap {
        return String::new();
    }
    let avail = left - hdr_cap;
    let mut start = body.len() - avail;
    while start < body.len() && !body.is_char_boundary(start) {
        start += 1;
    }
    if start > 0
        && !body.as_bytes()[start - 1..].starts_with(b"\n")
        && let Some(nl) = body[start..].find('\n')
        && start + nl + 1 < body.len()
    {
        start += nl + 1;
    }
    if start >= body.len() {
        return String::new();
    }
    let hdr = header_for(start);
    let mut out = String::with_capacity(hdr.len() + (body.len() - start));
    out.push_str(&hdr);
    out.push_str(&body[start..]);
    out
}

fn add_launcher_log(cx: &mut Ctx, input: &ReportInput, dirs: Option<&DataDirs>, facts: &Facts) {
    if cx.files.iter().any(|(n, _)| n == "launcher/launcher.log") {
        return;
    }
    let llog = input.launcher_log.clone().or_else(|| dirs.map(|d| d.logs().join("launcher.log")));
    if let Some(p) = llog {
        match tail(&p, SMALL_LOG_MAX) {
            Ok(Some((t, cut))) => {
                check_blocked_install(cx, &t, facts);
                // the MCP server's lines hold a change tool's arguments as JSON: its address, host, URL and account
                // fields are blanked as in a JSON file (the rest of the text as in every log)
                cx.add_log_text("launcher/launcher.log", &redact_json_fields(&t), cut.then_some("... (older lines left out)"));
            }
            Ok(None) => {}
            Err(e) => cx.err("launcher.log", format!("could not read: {e}")),
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn finish(mut cx: Ctx, mut s: String, sys: String, body: String, input: &ReportInput, dirs: Option<&DataDirs>, tool: &str, now: SystemTime, facts: &Facts) -> Report {
    if cx.game.is_none() {
        // when no game was given, launcher.log still goes into the report here
        add_launcher_log(&mut cx, input, dirs, facts);
    }
    cx.findings.sort_by_key(|f| (f.level, f.id != "boot-content"));
    let _ = writeln!(s, "\n== Findings ==");
    if cx.findings.is_empty() {
        let _ = writeln!(s, "Nothing that explains a common failure was found.");
    }
    for f in &cx.findings {
        let _ = writeln!(s, "- [{}] {}", match f.level { Level::Problem => "problem", Level::Warning => "warning", Level::Info => "note" }, f.text);
    }
    let _ = writeln!(s, "\n== System ==\n{sys}");
    s.push_str(&body);
    if !cx.errors.is_empty() {
        let _ = writeln!(s, "== Not readable ==");
        for e in &cx.errors {
            let _ = writeln!(s, "- {e}");
        }
        s.push('\n');
    }
    let _ = writeln!(s, "== Files in this report ==");
    for (n, b) in &cx.files {
        let _ = writeln!(s, "  {n} ({})", crate::util::human_size(b.len() as u64));
    }
    if !cx.left_out.is_empty() {
        let _ = writeln!(s, "Left out by the player (other mods' own files):");
        for (n, _) in &cx.left_out {
            let _ = writeln!(s, "  {n}");
        }
    }
    let left_out = if cx.red.is_off() { LEFT_OUT.split("\nReplaced in every file:").next().unwrap_or(LEFT_OUT) } else { LEFT_OUT };
    let _ = writeln!(s, "\n== Left out ==\n{left_out}");
    let s: String = s.lines().map(str::trim_end).collect::<Vec<_>>().join("\n") + "\n";
    let summary = cap_summary(redact(&s, cx.red));

    let mut short = String::new();
    let _ = writeln!(short, "Kiln support report, {}", rfc(now));
    let _ = writeln!(short, "{tool}; Kiln in the game: {}", facts.kiln.as_deref().unwrap_or("not installed"));
    if let Some(c) = &input.channel {
        let _ = writeln!(short, "Channel: {}", c.words());
    }
    let os = os_info();
    let _ = writeln!(short, "OS: {}{}; Steam Deck: {}", os.name, facts.proton.as_deref().map(|p| format!("; Proton: {p}")).unwrap_or_default(),
        if input.deck.unwrap_or(os.deck) { "yes" } else { "no" });
    if let Some(side) = facts.side {
        let known_words = match &facts.installed_build {
            Some(b) => match (b.source, b.verified) {
                (BuildSource::BuiltIn, true) => "yes (built-in)".to_string(),
                (BuildSource::Pack, true) => format!("yes (build pack {})", b.pack_id.as_deref().unwrap_or("?")),
                (BuildSource::Pack, false) => format!("not verified (build pack {})", b.pack_id.as_deref().unwrap_or("?")),
                (BuildSource::BuiltIn, false) => "not verified (built-in)".to_string(),
                (BuildSource::None, _) => "no".to_string(),
            },
            None => "?".to_string(),
        };
        let _ = writeln!(short, "Game: {side}, Steam build {}, known to Kiln: {known_words}", facts.build.as_deref().unwrap_or("unknown"));
    }
    if let Some(p) = &facts.profile {
        let _ = writeln!(short, "Profile: {p}");
    }
    let _ = writeln!(short, "Last start: {}", facts.last_start.as_deref().unwrap_or("no boot.json"));
    if !cx.findings.is_empty() {
        let _ = writeln!(short, "Findings:");
        for f in cx.findings.iter().filter(|f| f.level != Level::Info) {
            let _ = writeln!(short, "- {}", f.text);
        }
    }
    let mut short = redact(&short, cx.red);
    if short.chars().count() > SHORT_MAX {
        short = short.chars().take(SHORT_MAX).collect::<String>() + "\n... (more in the report's summary.txt)\n";
    }

    let deck = input.deck.unwrap_or(os.deck);
    let runner = match facts.platform {
        Some(Platform::Windows) => Some("Windows".to_string()),
        _ => facts.proton.clone(),
    };
    let public = PublicFacts {
        kiln: facts.kiln.as_deref().map(|k| redact(k, cx.red)),
        tool: redact(tool, cx.red),
        os: redact(&os.name, cx.red),
        deck,
        runner: runner.map(|r| redact(&r, cx.red)),
        game_build: facts.build.clone(),
        mods_on: facts.mods_on,
    };
    let mut report_build = (facts.installed_build.is_some() || facts.last_start_build.is_some()).then(|| ReportBuild {
        installed: facts.installed_build.clone(),
        last_start: facts.last_start_build.clone(),
    });
    if let Some(b) = &mut report_build {
        redact_report_build(b, cx.red);
    }
    let unredacted = cx.red.is_off();
    let mut report = Report { written: rfc(now), summary, short, findings: cx.findings, errors: cx.errors, facts: public,
        build: report_build, files: Vec::new(), left_out: Vec::new(), unredacted };
    let (tool, versions) = (redact(tool, cx.red), report.facts.versions());
    let left_out: Vec<&str> = cx.left_out.iter().map(|(n, _)| n.as_str()).collect();
    let build_json = report.build.as_ref().and_then(|b| serde_json::to_value(b).ok());
    let json = report_json(&report.findings, &report.errors, |findings, errors| {
        let mut doc = serde_json::json!({
            "format": 1, "written": report.written, "tool": tool, "channel": input.channel, "findings": findings, "errors": errors,
            "versions": versions, "leftOut": left_out,
        });
        if let Some(b) = &build_json {
            doc["build"] = b.clone();
        }
        if let Some(wv) = &facts.webview_version {
            doc["webviewVersion"] = serde_json::Value::String(redact(wv, cx.red));
        }
        if let Some(kb) = &facts.keyboard_layout {
            doc["keyboardLayout"] = serde_json::Value::String(redact(kb, cx.red));
        }
        doc
    });
    let mut files = vec![("summary.txt".to_string(), report.summary.clone().into_bytes()), ("report.json".to_string(), json)];
    files.append(&mut cx.files);
    report.files = files;
    report.left_out = cx.left_out;
    report
}

/// What a report never holds, one by one (id, the words in [`LEFT_OUT`]): "What's in this report" lists them.
pub const NEVER_COLLECTED: [(&str, &str); 6] = [
    ("saves", "your saves and world data (the game's savegame folder, kiln/data/worlds/, kiln/data/characters/)"),
    ("mod-data", "mods' saved data and settings in kiln/data/ or the profile's own data folder (only enabled Kiln and native mods' own log files are collected: *.log and *.log.old directly in kiln/data/<mod>/), and every file of Kiln's own folders and the web panels' folders there (server keys, tokens, bans, sign-in files)"),
    ("settings", "mod settings and Kiln's config folder (kiln/config/, the profile's config folder): they may hold server passwords and tokens"),
    ("admin", "Kiln.Admin's files (kiln/data/kiln-admin/: the admin token and endpoint)"),
    ("mods", "the contents of your mods (only folder and file names, sizes and times are listed, plus ShroudForge manifest ids and versions in findings)"),
    ("steam", "Steam's own files, besides the compat tool and launch options shown above"),
];

/// summary.txt's second line in a report built with [`Redactor::off`] (in place of "Paths ... are replaced"; its "Left
/// out" section names what is never collected, not the replacements).
pub const UNREDACTED_NOTE: &str = "Nothing is replaced in this copy: it was built for the AI assistant on this PC and is never saved or sent.";

/// What a report never holds (summary.txt's last section).
pub const LEFT_OUT: &str = "Never collected:
- your saves and world data (the game's savegame folder, kiln/data/worlds/, kiln/data/characters/);
- mods' saved data and settings in kiln/data/ or the profile's own data folder (only enabled Kiln and native mods' own log files are collected: *.log and *.log.old directly in kiln/data/<mod>/), and every file of Kiln's own folders and the web panels' folders there (server keys, tokens, bans, sign-in files);
- mod settings and Kiln's config folder (kiln/config/, the profile's config folder): they may hold server passwords and tokens;
- Kiln.Admin's files (kiln/data/kiln-admin/: the admin token and endpoint);
- the contents of your mods (only folder and file names, sizes and times are listed, plus ShroudForge manifest ids and versions in findings);
- Steam's own files, besides the compat tool and launch options shown above.
Replaced in every file: your home folder (<home>), user name (<user>), computer name (<host>), Steam names and ids
(<steam-name>, <steamid>), the names of other players in Kiln's, ShroudLink's and the game's logs (<player>), IP and MAC addresses
(<ip>, <mac>), mail addresses (<email>), and the values of fields named like passwords, tokens, keys, addresses, hosts,
URLs or account names (<redacted>; the server you joined last keeps its name, not its address).";

/// Writes the report as a zip (atomically: a temp file of its own next to `out`, `<out>.<pid>.<n>.tmp` created new,
/// renamed to `out`). Returns its size in bytes, read back from `out`: a report that is not there is an error.
#[cfg(feature = "zip")]
pub fn write_zip(report: &Report, out: &Path) -> crate::Result<u64> {
    use std::io::Write;
    shareable(report)?;
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let n = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let tmp = crate::util::with_suffix(out, &format!(".{}.{n}.tmp", std::process::id()));
    let f = std::fs::OpenOptions::new().write(true).create_new(true).open(&tmp).map_err(crate::util::io_at(&tmp, "writing"))?;
    let zerr = |e: zip::result::ZipError| crate::Error::new(crate::ErrorCode::Io, format!("{}: {e}", out.display()));
    let mut w = zip::ZipWriter::new(std::io::BufWriter::new(f));
    let opts = zip_options();
    let result = (|| -> crate::Result<()> {
        for (name, data) in &report.files {
            w.start_file(name.as_str(), opts).map_err(zerr)?;
            w.write_all(data)?;
        }
        let mut inner = w.finish().map_err(zerr)?;
        inner.flush()?;
        inner.into_inner().map_err(|e| crate::Error::from(e.into_error()))?.sync_all()?;
        Ok(())
    })();
    if let Err(e) = result {
        let _ = std::fs::remove_file(&tmp);
        return Err(e);
    }
    crate::util::rename_replace(&tmp, out).inspect_err(|_| {
        let _ = std::fs::remove_file(&tmp);
    })?;
    std::fs::metadata(out).map(|m| m.len()).map_err(crate::util::io_at(out, "reading back"))
}

/// A chosen file, or the dialog-free destinations when a native file chooser cannot be used.
#[cfg(feature = "zip")]
#[derive(Debug, Clone, Copy, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum SaveDestination {
    #[default]
    Chosen,
    Automatic,
    Downloads,
}

/// Existing launcher and user folders, supplied by the caller rather than the working directory.
#[cfg(feature = "zip")]
pub struct SaveFolders {
    pub owned: PathBuf,
    pub downloads: Vec<PathBuf>,
    pub home: Option<PathBuf>,
}

/// Saves a report, retrying from Kiln's folder and falling back to Downloads/home. Returns the actual file and size.
/// Automatic destinations get a new filename on collision: only the player's explicitly chosen file may be replaced.
#[cfg(feature = "zip")]
pub fn save_zip(report: &Report, out: &Path, destination: SaveDestination, folders: &SaveFolders, mut log: impl FnMut(String)) -> crate::Result<(PathBuf, u64)> {
    save_zip_with(report, out, destination, folders, &mut log, &mut write_zip)
}

/// Direct writes stay atomic. If a folder refuses the adjacent temporary file or rename, build the zip in Kiln's
/// state folder and copy it to the destination instead. Only Kiln's folder is created; a missing Downloads falls
/// through to home. All path operations use native Paths, including Windows drive letters and redirected Downloads.
#[cfg(feature = "zip")]
fn save_zip_with(report: &Report, out: &Path, destination: SaveDestination, folders: &SaveFolders, log: &mut impl FnMut(String), write: &mut impl FnMut(&Report, &Path) -> crate::Result<u64>) -> crate::Result<(PathBuf, u64)> {
    // before a file name is reserved: an unredacted report leaves not even an empty file behind
    shareable(report)?;
    let name = out.file_name().ok_or_else(|| crate::Error::invalid("Choose a report file name."))?;
    let mut paths = match destination {
        SaveDestination::Chosen => vec![out.to_path_buf()],
        SaveDestination::Automatic => vec![folders.owned.join(name)],
        SaveDestination::Downloads => Vec::new(),
    };
    paths.extend(folders.downloads.iter().chain(folders.home.iter()).filter(|p| p.is_absolute()).map(|p| p.join(name)));
    let mut tried = Vec::new();
    let mut failures = Vec::new();
    for path in paths {
        if tried.contains(&path) { continue; }
        tried.push(path.clone());
        log(format!("support report: trying {}", path.display()));
        let automatic = !matches!(destination, SaveDestination::Chosen) || path != out;
        let path = if automatic {
            let reserved = (|| {
                if path.parent() == Some(folders.owned.as_path()) {
                    std::fs::create_dir_all(&folders.owned).map_err(crate::util::io_at(&folders.owned, "creating Kiln's state folder"))?;
                }
                reserve_report_path(&path, log)
            })();
            match reserved {
                Ok(path) => path,
                Err(e) => {
                    let message = format!("support report: reserving {} failed: {}", path.display(), e.message);
                    log(message.clone());
                    failures.push(message);
                    continue;
                }
            }
        } else { path };
        let direct = (|| {
            if path.parent() == Some(folders.owned.as_path()) {
                std::fs::create_dir_all(&folders.owned).map_err(crate::util::io_at(&folders.owned, "creating Kiln's state folder"))?;
            }
            write(report, &path)
        })();
        match direct {
            Ok(size) => {
                log(format!("support report written to {} ({size} bytes)", path.display()));
                return Ok((path, size));
            }
            Err(e) => {
                let message = format!("support report: writing {} failed: {}", path.display(), e.message);
                log(message.clone());
                failures.push(message);
            }
        }
        // An unpredictable, per-save path: concurrent saves cannot copy or delete each other's staged zip.
        // This also helps a chosen file in Kiln's own folder when only its adjacent temporary filename is refused.
        let stage = match crate::util::random_bytes::<16>() {
            Ok(bytes) => folders.owned.join(format!(".kiln-report-{}.zip", crate::hash::hex(&bytes))),
            Err(e) => {
                let message = format!("support report: staging in {} for {} failed: {}", folders.owned.display(), path.display(), e.message);
                log(message.clone());
                failures.push(message);
                if automatic { remove_report_temp(&path, log); }
                continue;
            }
        };
        log(format!("support report: trying staging file {} for {}", stage.display(), path.display()));
        let copied = (|| {
            std::fs::create_dir_all(&folders.owned).map_err(crate::util::io_at(&folders.owned, "creating Kiln's state folder"))?;
            let size = write(report, &stage)?;
            log(format!("support report: copying {} to {}", stage.display(), path.display()));
            std::fs::copy(&stage, &path).map_err(crate::util::io_at(&path, "copying the report to"))?;
            std::fs::OpenOptions::new().write(true).open(&path).and_then(|f| f.sync_all()).map_err(crate::util::io_at(&path, "flushing"))?;
            let actual = std::fs::metadata(&path).map_err(crate::util::io_at(&path, "reading back"))?.len();
            if actual != size { return Err(crate::Error::new(crate::ErrorCode::Io, format!("{}: copied report has {actual} bytes, expected {size}", path.display()))); }
            Ok(size)
        })();
        remove_report_temp(&stage, log);
        match copied {
            Ok(size) => {
                log(format!("support report written to {} ({size} bytes, copied from Kiln's state folder)", path.display()));
                return Ok((path, size));
            }
            Err(e) => {
                let message = format!("support report: staging {} and copying to {} failed: {}", stage.display(), path.display(), e.message);
                log(message.clone());
                failures.push(message);
                if automatic { remove_report_temp(&path, log); }
            }
        }
    }
    let message = format!("The support report was NOT saved. {}", failures.join("; "));
    log(message.clone());
    Err(crate::Error::new(crate::ErrorCode::Io, message))
}

/// Reserve a new file without following or replacing an existing file/link, including a racing report save.
#[cfg(feature = "zip")]
fn reserve_report_path(path: &Path, log: &mut impl FnMut(String)) -> crate::Result<PathBuf> {
    for n in 0..1000 {
        let candidate = if n == 0 { path.to_path_buf() } else {
            let mut name = path.file_stem().unwrap_or_default().to_os_string();
            name.push(format!("-{n}.zip"));
            path.with_file_name(name)
        };
        log(format!("support report: reserving {}", candidate.display()));
        match std::fs::OpenOptions::new().write(true).create_new(true).open(&candidate) {
            Ok(_) => return Ok(candidate),
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => {
                log(format!("support report: reserving {} failed: {e}; trying a new name", candidate.display()));
            }
            Err(e) => return Err(crate::util::io_at(&candidate, "reserving a report file")(e)),
        }
    }
    Err(crate::Error::new(crate::ErrorCode::AlreadyExists, format!("{}: no free report filename", path.display())))
}

#[cfg(feature = "zip")]
fn remove_report_temp(path: &Path, log: &mut impl FnMut(String)) {
    if let Err(e) = std::fs::remove_file(path) {
        if e.kind() != std::io::ErrorKind::NotFound {
            log(format!("support report: removing temporary file {} failed: {e}", path.display()));
        }
    }
}

/// Each file's options in a report zip: deflated, the time of writing.
#[cfg(feature = "zip")]
fn zip_options() -> zip::write::SimpleFileOptions {
    let (y, mo, d, h, mi, s) = crate::util::utc(SystemTime::now());
    let when = zip::DateTime::from_date_and_time(y.clamp(1980, 2107) as u16, mo as u8, d as u8, h as u8, mi as u8, s as u8)
        .unwrap_or_else(|_| zip::DateTime::default_for_write());
    zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Deflated)
        .compression_level(Some(6))
        .last_modified_time(when)
        .unix_permissions(0o644)
}

/// The report zip [`write_zip`] writes, in memory: for a caller that sends it on (the launcher's "Send to Kiln
/// support") and must not leave it in a shared temp folder, even for a moment.
#[cfg(feature = "zip")]
pub fn zip_bytes(report: &Report) -> crate::Result<Vec<u8>> {
    use std::io::Write;
    shareable(report)?;
    let zerr = |e: zip::result::ZipError| crate::Error::new(crate::ErrorCode::Io, format!("the report zip: {e}"));
    let mut w = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
    let opts = zip_options();
    for (name, data) in &report.files {
        w.start_file(name.as_str(), opts).map_err(zerr)?;
        w.write_all(data)?;
    }
    Ok(w.finish().map_err(zerr)?.into_inner())
}

#[cfg(test)]
#[path = "report_tests.rs"]
mod tests;

fn shroudlink_finding_text(profile: &str, mods: &[String]) -> String {
    format!("Profile '{profile}' enables Shroudlink mods: {}. Shroudlink's MODS tab comes from its client addon, which this profile does not load. Your Shroudlink mods still run; switch the addon on to get the tab.", mods.join(", "))
}

#[cfg(test)]
mod ioring_content_tests {
    use super::ioring_content_finding;

    // KR-KZRX's own lines (enshrouded.log 1124, 1355-1356 and the fatal; kiln.log 577 and 674), paths shortened.
    const GAME: &str = "[I 00:00:03,915] [os] Enabled bypass io for file 'G:\\Steam\\Enshrouded\\kiln\\data\\assets\\kiln-content.dat'\n\
        [I 00:00:03,924] [os] Using IO Ring API for async io queue '' (buffers:2 max-command-count:256)\n\
        [E 00:00:04,877] [os] PopIoRingCompletion returned with error: id:9223372036854775840 result-code:0x80070026\n\
        [E 00:00:04,877] [resource] Could not complete async io request! error=eof reached\n\
        [X 00:00:05,748] error loading streamed texture mip tail: eof reached\n";
    const KILN: &str = "[I 08:30:13.776] [kiln] Kiln 0.2.0-dev.31.28+20261128.de34ba0 starting (pid 18260)\n\
        [I 08:30:16.182] [service:kiln-assets.dll] assets: <home>\\AppData\\Local\\Kiln\\library\\kiln\\kiln-auto-loot\\0.2.13+433c9b12: icons 0, textures 0, resources 1, blobs 0, errors 0\n\
        [I 08:30:16.190] [service:kiln-assets.dll] assets: <home>\\AppData\\Local\\Kiln\\library\\kiln\\kiln-storage-terminal\\0.5.1+7b1743a7: icons 0, textures 0, resources 2, blobs 2, errors 0\n\
        [I 08:30:35.952] [service:kiln-assets.dll] assets: content map rebuilt: 101511 game blobs + 58 Kiln entries (generation 60)\n";

    #[test]
    fn disk_content_on_the_ring_does_not_mean_the_game_read_an_empty_placeholder() {
        let game = GAME.replace("kiln-content.dat", "kiln-content-123-456.dat");
        let boot = KILN.replace("31.28", "33.20");
        for line in [
            "assets: I/O ring decision: \"ioRing\": \"auto\" (default): the game keeps its Windows 11 I/O ring and reads Kiln's container from C:\\kiln\\data\\assets\\kiln-content-123-456.dat",
            "assets: async IO queue 0x1: 3 game container(s) + Kiln's as #3 (kiln-content-123-456.dat, on disk)",
        ] {
            let disk = format!("{boot}{line}\n");
            let text = ioring_content_finding(&game, &disk, None, false).unwrap();
            assert!(text.contains("\"ioRing\": \"off\"") && !text.contains("empty file") && !text.contains("update Kiln"));
            assert!(ioring_content_finding("Using IoRing for async io...", &disk, None, false).is_none());
            assert_eq!(ioring_content_finding(GAME, &format!("{disk}{KILN}"), None, false),
                       ioring_content_finding(GAME, KILN, None, false));
        }
    }

    #[test]
    fn kzrx_names_ioring_the_launch_option_and_the_mod() {
        let t = ioring_content_finding(GAME, KILN, None, false).expect("finding");
        assert!(t.contains("error loading streamed texture mip tail"), "{t}");
        assert!(t.contains("IoRing") && t.contains("--disable-ioring"), "{t}");
        assert!(t.contains("kiln-storage-terminal's") && !t.contains("kiln-auto-loot"), "{t}");
    }

    #[test]
    fn the_ring_eof_alone_with_kiln_blobs_is_enough() {
        let game = "[E 00:00:04,877] [os] PopIoRingCompletion returned with error: id:1 result-code:0x80070026\n";
        let t = ioring_content_finding(game, KILN, None, false).expect("finding");
        assert!(t.contains("PopIoRingCompletion") && t.contains("--disable-ioring"), "{t}");
    }

    #[test]
    fn no_finding_without_the_failure_or_without_kiln_content() {
        // a clean start
        assert!(ioring_content_finding("[I 00:00:03,924] [os] Using IO Ring API for async io queue ''\n", KILN, None, false).is_none());
        // the failure on the ring, but Kiln served nothing and the ring never read its container: not this problem
        let fatal = "[I 00:00:03,904] Using IoRing for async io...\n[X 00:00:05,748] error loading streamed texture mip tail: eof reached\n";
        let no_blobs = "[I 08:30:13.776] [kiln] Kiln 0.2.0-dev.31.28 starting (pid 1)\n\
            [I 08:30:35.952] [service:kiln-assets.dll] assets: content map rebuilt: 101511 game blobs + 0 Kiln entries (generation 2)\n";
        assert!(ioring_content_finding(fatal, no_blobs, None, false).is_none());
        // only the last boot counts: an older boot's blobs do not make this start's failure Kiln's
        let older = format!("{KILN}[I 09:00:00.000] [kiln] Kiln 0.2.0-dev.31.28 starting (pid 2)\n");
        assert!(ioring_content_finding(fatal, &older, None, false).is_none());
        assert!(ioring_content_finding(fatal, KILN, None, false).is_some());
    }

    #[test]
    fn the_ring_on_kilns_container_counts_without_kiln_log() {
        let t = ioring_content_finding(GAME, "", None, false).expect("finding");
        assert!(t.contains("a mod's models"), "{t}");
    }

    #[test]
    fn no_boot_uses_the_installed_kiln_version() {
        let game = std::env::temp_dir().join(format!("km-report-ioring-words-{}", std::process::id()));
        std::fs::create_dir_all(game.join("kiln")).unwrap();
        std::fs::write(game.join("enshrouded.log"), GAME).unwrap();
        let input = super::ReportInput {
            game_dir: Some(game.clone()),
            dirs: Some(crate::paths::DataDirs::at(game.join("launcher"))),
            roots: Some(Vec::new()),
            redactor: Some(super::Redactor::default()),
            ..Default::default()
        };
        let mut findings = Vec::new();
        for (version, modern) in [
            ("0.2.0-dev.31.9", false),
            ("0.2.0-dev.31.28", false),
            ("0.2.0-dev.31.28+20261205.abcdef0", false),
            ("0.2.0-dev.31.29", true),
            ("0.2.0-dev.31.29+20261205.abcdef0", true),
            ("0.2.0-dev.32.20", true),
            ("0.2.0-dev.32.20+20261205.abcdef0", true),
            ("0.2.0", true),
        ] {
            let receipt = serde_json::json!({
                "format": 1, "installId": "ioring-words", "installed": "2026-12-05T10:00:00Z",
                "runtime": {"version": version}, "side": "client", "files": [],
            });
            std::fs::write(game.join("kiln/.install.json"), serde_json::to_vec(&receipt).unwrap()).unwrap();
            let report = super::build(&input);
            let text = report.findings.iter().find(|f| f.id == "ioring-kiln-content").map(|f| f.text.clone());
            findings.push((version, modern, text));
        }
        std::fs::remove_dir_all(game).unwrap();
        let legacy = ioring_content_finding(GAME, "", None, false).expect("legacy finding");
        for (version, modern, text) in findings {
            let text = text.expect(version);
            if modern {
                assert!(text.contains("Kiln did not start in this game session, so the game read Kiln's content as empty"), "{version}: {text}");
                assert!(!text.contains("31.28") && !text.contains("--disable-ioring") && !text.contains("update Kiln"), "{version}: {text}");
            } else {
                assert_eq!(text, legacy, "{version}");
            }
        }
    }

    #[test]
    fn modern_wording_keeps_the_failure_and_content_guards() {
        let version = Some("0.2.0-dev.32.20");
        let bypass = "[I 00:00:03,915] [os] Enabled bypass io for file 'kiln-content.dat'\n";
        for failure in [
            "[X 00:00:05,748] error loading streamed texture mip tail: eof reached\n",
            "[E 00:00:04,877] [os] PopIoRingCompletion returned with error: id:1 result-code:0x80070026\n",
        ] {
            let game = format!("{bypass}{failure}");
            let text = ioring_content_finding(&game, "", version, false).expect("finding");
            assert!(text.contains("Kiln did not start in this game session"), "{text}");
            assert!(!text.contains("31.28") && !text.contains("--disable-ioring"), "{text}");
            assert!(ioring_content_finding(failure, "", version, false).is_none());
        }
        assert!(ioring_content_finding(bypass, "", version, false).is_none());
        assert!(ioring_content_finding(GAME, "", Some("invalid"), false).unwrap().contains("31.28"));
        // A visible boot line remains usable even in a shortened tail, and the installed version
        // must not override evidence of an older Kiln actually serving content in that boot.
        assert_eq!(ioring_content_finding(GAME, KILN, version, true), ioring_content_finding(GAME, KILN, None, false));
    }

    #[test]
    fn an_incomplete_log_does_not_prove_kiln_did_not_start() {
        let game = std::env::temp_dir().join(format!("km-report-ioring-words-truncated-{}", std::process::id()));
        std::fs::create_dir_all(game.join("kiln/logs")).unwrap();
        std::fs::write(game.join("enshrouded.log"), GAME).unwrap();
        let input = super::ReportInput {
            game_dir: Some(game.clone()),
            dirs: Some(crate::paths::DataDirs::at(game.join("launcher"))),
            roots: Some(Vec::new()),
            redactor: Some(super::Redactor::default()),
            ..Default::default()
        };
        // The full file has a boot line, but the report's bounded tail keeps only later lines.
        let padding = "padding\n".repeat(super::KILN_LOG_MAX as usize / 8 + 1);
        let content = KILN.split_once('\n').unwrap().1;
        let mut findings = Vec::new();
        for retained in [Some(content), Some(""), None] {
            let log = game.join("kiln/logs/kiln.log");
            if let Some(retained) = retained {
                std::fs::write(&log, format!("{KILN}{padding}{retained}")).unwrap();
            } else {
                // A directory fails the same read helper on every platform, unlike permissions.
                std::fs::remove_file(&log).unwrap();
                std::fs::create_dir(&log).unwrap();
            }
            for (version, modern) in [
                ("0.2.0-dev.31.28", false),
                ("0.2.0-dev.31.29", true),
                ("0.2.0-dev.32.20", true),
            ] {
                let receipt = serde_json::json!({
                    "format": 1, "installId": "ioring-words", "installed": "2026-12-05T10:00:00Z",
                    "runtime": {"version": version}, "side": "client", "files": [],
                });
                std::fs::write(game.join("kiln/.install.json"), serde_json::to_vec(&receipt).unwrap()).unwrap();
                let report = super::build(&input);
                let text = report.findings.iter().find(|f| f.id == "ioring-kiln-content").map(|f| f.text.clone());
                findings.push((version, modern, text));
            }
        }
        std::fs::remove_dir_all(game).unwrap();
        for (version, modern, text) in findings {
            if modern {
                assert!(text.is_none(), "{version}: {text:?}");
            } else {
                let text = text.expect(version);
                assert!(text.contains("Kiln 0.2.0-dev.31.28 and older") && text.contains("--disable-ioring"), "{version}: {text}");
            }
        }
    }

    // review-3129: Windows 10, Proton and a Kiln that keeps the game off the ring (0.2.0-dev.31.29) read through the game's
    // ReadFile queue, which Kiln answers: a mip-tail failure there is something else, never IoRing.
    #[test]
    fn no_finding_when_the_game_did_not_read_through_the_ring() {
        let fallback = "[I 00:00:03,904] [os] Could not find IORing Api function 'QueryIoRingCapabilities' - IORing not available\n\
            [I 00:00:03,904] [os] Using platform specific Async I/O implementation!\n\
            [X 00:00:05,748] error loading streamed texture mip tail: eof reached\n";
        assert!(ioring_content_finding(fallback, KILN, None, false).is_none());
        // the same fatal on the ring (its start line) is this problem
        let ring = "[I 00:00:03,904] Using IoRing for async io...\n[X 00:00:05,748] error loading streamed texture mip tail: eof reached\n";
        assert!(ioring_content_finding(ring, KILN, None, false).is_some());
    }

    // review-3129: Kiln's container is on the ring in every start of an older Kiln on Windows 11, also with no mod blob. When
    // kiln.log's last boot served none, the game never asked that container for a blob, so its failure is not this one.
    #[test]
    fn the_ring_on_kilns_container_is_not_enough_when_the_last_boot_served_no_blob() {
        let none = "[I 08:30:13.776] [kiln] Kiln 0.2.0-dev.31.28 starting (pid 1)\n\
            [I 08:30:16.182] [service:kiln-assets.dll] assets: <home>\\AppData\\Local\\Kiln\\library\\kiln\\kiln-auto-loot\\0.2.13+433c9b12: icons 0, textures 0, resources 1, blobs 0, errors 0\n";
        assert!(ioring_content_finding(GAME, none, None, false).is_none());
        let zero = format!("{none}[I 08:30:35.952] [service:kiln-assets.dll] assets: content map rebuilt: 101511 game blobs + 0 Kiln entries (generation 2)\n");
        assert!(ioring_content_finding(GAME, &zero, None, false).is_none());
    }

    // review-3129: a mod in kiln/mods (a drop-in folder, no version folder under it) is named by its own folder.
    #[test]
    fn a_drop_in_mod_is_named_by_its_folder() {
        let kiln = "[I 08:30:13.776] [kiln] Kiln 0.2.0-dev.31.28 starting (pid 1)\n\
            [I 08:30:16.190] [service:kiln-assets.dll] assets: G:\\SteamLibrary\\steamapps\\common\\Enshrouded\\kiln\\mods\\my-dyes: icons 0, textures 4, resources 2, blobs 3, errors 0\n\
            [I 08:30:35.952] [service:kiln-assets.dll] assets: content map rebuilt: 101511 game blobs + 7 Kiln entries (generation 9)\n";
        let t = ioring_content_finding(GAME, kiln, None, false).expect("finding");
        assert!(t.contains("my-dyes's") && !t.contains("mods's"), "{t}");
    }
}

#[cfg(test)]
mod shroudlink_notice_tests {
    #[test]
    fn finding_names_profile_and_mods() {
        let text = super::shroudlink_finding_text("test", &["assistants".into(), "expeditions".into()]);
        assert!(text.contains("Profile 'test'") && text.contains("assistants, expeditions"));
        assert!(text.contains("MODS tab") && text.contains("mods still run"));
    }
}

#[cfg(test)]
mod prefer_system32_report_tests {
    use super::*;

    #[test]
    fn check_not_loaded_running_game_with_prefer_system32_explains_steam_vs_game() {
        let dir = std::env::temp_dir().join(format!("km-ps32-running-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("kiln/logs")).unwrap();
        let inst = GameInstall {
            id: "g-ps32".into(),
            kind: GameKind::Client,
            path: dir.clone(),
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform: Platform::Windows,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Native,
            source: "steam".into(),
        };
        let red = Redactor::new(None, None, None);
        let run_case = |steam: Option<bool>| {
            let mut cx = Ctx {
                game: Some(&dir),
                red: &red,
                exclude: &[],
                files: Vec::new(),
                left_out: Vec::new(),
                total: 0,
                errors: Vec::new(),
                findings: Vec::new(),
            };
            let facts = Facts {
                running: true,
                prefer_system32: PreferSystem32Report {
                    launcher: Some(false),
                    steam,
                    game: Some(true),
                },
                ..Default::default()
            };
            check_not_loaded(&mut cx, Some(&inst), None, true, None, None, &ProxyBootCtx::default(), &facts);
            cx.findings
        };
        let f_steam = run_case(Some(true));
        assert_eq!(f_steam.len(), 1);
        assert_eq!(f_steam[0].id, "not-loaded");
        assert!(f_steam[0].text.contains("PreferSystem32Images") && f_steam[0].text.contains("Steam itself inherited"), "{:?}", f_steam);

        let f_game = run_case(Some(false));
        assert_eq!(f_game.len(), 1);
        assert_eq!(f_game[0].id, "not-loaded");
        assert!(f_game[0].text.contains("Steam itself does not have this flag") && f_game[0].text.contains("Exploit Protection"), "{:?}", f_game);

        // Direct client or dedicated server: never blames Steam > Exit
        let mut srv = inst.clone();
        srv.kind = GameKind::Server;
        srv.exe = "enshrouded_server.exe".into();
        let mut cx = Ctx {
            game: Some(&dir),
            red: &red,
            exclude: &[],
            files: Vec::new(),
            left_out: Vec::new(),
            total: 0,
            errors: Vec::new(),
            findings: Vec::new(),
        };
        let stopped_steam_flag = Facts {
            running: false,
            prefer_system32: PreferSystem32Report { launcher: Some(false), steam: Some(true), game: None },
            ..Default::default()
        };
        std::fs::write(dir.join("enshrouded.log"), "ok\n").unwrap();
        check_not_loaded(&mut cx, Some(&srv), None, true, None, None, &ProxyBootCtx::default(), &stopped_steam_flag);
        assert!(!cx.findings[0].text.contains("Steam > Exit"), "{:?}", cx.findings);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn check_not_loaded_running_proxy_distinguishes_slow_startup_and_incomplete_boot() {
        let dir = std::env::temp_dir().join(format!("km-proxy-running-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("kiln/logs")).unwrap();
        std::fs::create_dir_all(dir.join("kiln/state")).unwrap();
        let inst = GameInstall {
            id: "g-proxy-run".into(),
            kind: GameKind::Client,
            path: dir.clone(),
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform: Platform::Windows,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Native,
            source: "steam".into(),
        };
        let red = Redactor::new(None, None, None);
        let now = SystemTime::now();
        let ps = crate::logs::proxy_state(
            "Kiln proxy 0.2.0-dev.33.5 (dinput8.dll, pid 9100) 2026-12-15 10:00:00\r\nentry gate installed\r\n",
        );
        let mk_class = |kind| ProxyClass {
            kind,
            version: None,
            abi: None,
            sha256: None,
            size: None,
            detail: None,
            modified: None,
        };
        let proxies = vec![
            crate::engines::ProxySlot { name: "dinput8.dll".into(), class: mk_class(ProxyKind::Kiln) },
            crate::engines::ProxySlot { name: "winmm.dll".into(), class: mk_class(ProxyKind::ShroudForge) },
            crate::engines::ProxySlot { name: "dbghelp.dll".into(), class: mk_class(ProxyKind::Eml) },
            crate::engines::ProxySlot { name: "powrprof.dll".into(), class: mk_class(ProxyKind::Set) },
        ];

        // 1. Healthy slow startup (running 15 s < 60 s): informational note only, no hang or not-loaded.
        let mut cx = Ctx {
            game: Some(&dir), red: &red, exclude: &[],
            files: Vec::new(), left_out: Vec::new(), total: 0, errors: Vec::new(), findings: Vec::new(),
        };
        let facts_15s = Facts {
            running: true,
            running_pid: Some(9100),
            running_started: Some(now - std::time::Duration::from_secs(15)),
            ..Default::default()
        };
        let ctx_15s = ProxyBootCtx {
            proxy_log: true,
            proxy_log_current: true,
            proxy_state: Some(&ps),
            proxy_time: Some(now - std::time::Duration::from_secs(14)),
            proxy_started_at: Some(now - std::time::Duration::from_secs(15)),
            proxies: &proxies,
            sf_client_log_included: true,
            now: Some(now),
            ..Default::default()
        };
        check_not_loaded(&mut cx, Some(&inst), None, true, None, None, &ctx_15s, &facts_15s);
        assert_eq!(cx.findings.len(), 1, "{:?}", cx.findings);
        assert_eq!(cx.findings[0].id, "proxy-starting");
        assert_eq!(cx.findings[0].level, Level::Info);
        assert!(!cx.findings[0].text.to_ascii_lowercase().contains("hung"));
        assert!(!cx.findings[0].text.to_ascii_lowercase().contains("antivirus"));

        // 2. Running >= 68 s with proxy entry gate installed and no fresh kiln.log/boot.json:
        //    proxy-boot-incomplete Warning, never not-loaded, never blames missing proxy/antivirus, names loaders without causation.
        let mut cx = Ctx {
            game: Some(&dir), red: &red, exclude: &[],
            files: Vec::new(), left_out: Vec::new(), total: 0, errors: Vec::new(), findings: Vec::new(),
        };
        let facts_68s = Facts {
            running: true,
            running_pid: Some(9100),
            running_started: Some(now - std::time::Duration::from_secs(68)),
            ..Default::default()
        };
        let ctx_68s = ProxyBootCtx {
            proxy_log: true,
            proxy_log_current: true,
            proxy_state: Some(&ps),
            proxy_time: Some(now - std::time::Duration::from_secs(67)),
            proxy_started_at: Some(now - std::time::Duration::from_secs(68)),
            proxies: &proxies,
            sf_client_log_included: true,
            now: Some(now),
            ..Default::default()
        };
        check_not_loaded(&mut cx, Some(&inst), None, true, None, None, &ctx_68s, &facts_68s);
        assert_eq!(cx.findings.len(), 1, "{:?}", cx.findings);
        let f = &cx.findings[0];
        assert_eq!(f.id, "proxy-boot-incomplete");
        assert_eq!(f.level, Level::Warning);
        assert!(f.text.contains("entry gate installed"), "{}", f.text);
        assert!(f.text.contains("winmm.dll (ShroudForge)"), "{}", f.text);
        assert!(f.text.contains("dbghelp.dll (EML"), "{}", f.text);
        assert!(f.text.contains("powrprof.dll (Shrouded Engine Tweaks)"), "{}", f.text);
        assert!(f.text.contains("presence alone does not identify"), "{}", f.text);
        assert!(f.text.contains("shroudforge/logs/shroudforge-client.log"), "{}", f.text);
        assert!(f.text.contains("Kiln Doctor"), "{}", f.text);
        assert!(!f.text.to_ascii_lowercase().contains("antivirus"), "{}", f.text);

        // 3. Running with entry gate failed: Problem (not not-loaded).
        let ps_fail = crate::logs::proxy_state(
            "Kiln proxy 0.2.0-dev.33.5 (dinput8.dll, pid 9100) 2026-12-15 10:00:00\r\nentry gate not installed; Kiln is off\r\n",
        );
        let mut cx = Ctx {
            game: Some(&dir), red: &red, exclude: &[],
            files: Vec::new(), left_out: Vec::new(), total: 0, errors: Vec::new(), findings: Vec::new(),
        };
        let ctx_fail = ProxyBootCtx { proxy_state: Some(&ps_fail), ..ctx_15s };
        check_not_loaded(&mut cx, Some(&inst), None, true, None, None, &ctx_fail, &facts_15s);
        assert_eq!(cx.findings[0].id, "proxy-boot-incomplete");
        assert_eq!(cx.findings[0].level, Level::Problem);

        // 4. Running with play-once vanilla: silent.
        let ps_van = crate::logs::proxy_state(
            "Kiln proxy 0.2.0-dev.33.5 (dinput8.dll, pid 9100) 2026-12-15 10:00:00\r\nplay-once vanilla: no chained DLL, no Kiln for this start\r\n",
        );
        let mut cx = Ctx {
            game: Some(&dir), red: &red, exclude: &[],
            files: Vec::new(), left_out: Vec::new(), total: 0, errors: Vec::new(), findings: Vec::new(),
        };
        let ctx_van = ProxyBootCtx { proxy_state: Some(&ps_van), ..ctx_68s };
        check_not_loaded(&mut cx, Some(&inst), None, true, None, None, &ctx_van, &facts_68s);
        assert!(cx.findings.is_empty(), "{:?}", cx.findings);

        // 5. Running on Windows with different PID than proxy.log: falls back to not-loaded.
        let mut cx = Ctx {
            game: Some(&dir), red: &red, exclude: &[],
            files: Vec::new(), left_out: Vec::new(), total: 0, errors: Vec::new(), findings: Vec::new(),
        };
        let facts_other_pid = Facts { running_pid: Some(7777), ..facts_68s };
        check_not_loaded(&mut cx, Some(&inst), None, true, None, None, &ctx_68s, &facts_other_pid);
        assert_eq!(cx.findings[0].id, "not-loaded");

        // 6. Running on Proton with unknown process start time and a stale proxy.log older than boot.json:
        //    must NOT treat the stale proxy.log as current; falls back to not-loaded.
        let mut proton_inst = inst.clone();
        proton_inst.platform = Platform::Proton;
        let mut cx = Ctx {
            game: Some(&dir), red: &red, exclude: &[],
            files: Vec::new(), left_out: Vec::new(), total: 0, errors: Vec::new(), findings: Vec::new(),
        };
        let facts_unknown_start = Facts { running: true, running_pid: Some(1234), running_started: None, ..Default::default() };
        let stale_ctx = ProxyBootCtx {
            proxy_log: true,
            proxy_log_current: true,
            proxy_state: Some(&ps),
            proxy_time: Some(now - std::time::Duration::from_secs(3600)),
            proxy_started_at: Some(now - std::time::Duration::from_secs(3602)),
            proxies: &proxies,
            now: Some(now),
            ..Default::default()
        };
        check_not_loaded(
            &mut cx,
            Some(&proton_inst),
            None,
            true,
            None,
            Some(now - std::time::Duration::from_secs(1800)),
            &stale_ctx,
            &facts_unknown_start,
        );
        assert_eq!(cx.findings[0].id, "not-loaded");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn webview_version_sanitizes_and_survives_ip_redaction() {
        assert_eq!(sanitize_webview_version("WebView2 131.0.2903.112").as_deref(), Some("WebView2 v131.0.2903.112"));
        assert_eq!(sanitize_webview_version("WebView2 v131.0.2903.112").as_deref(), Some("WebView2 v131.0.2903.112"));
        assert_eq!(sanitize_webview_version("WebView2 134.0.3124.93 beta").as_deref(), Some("WebView2 v134.0.3124.93 beta"));
        assert_eq!(sanitize_webview_version("WebKitGTK 2.50.4").as_deref(), Some("WebKitGTK v2.50.4"));
        assert_eq!(sanitize_webview_version("WKWebView 619.1.26").as_deref(), Some("WKWebView v619.1.26"));
        assert_eq!(sanitize_webview_version("135.0.200.45").as_deref(), Some("v135.0.200.45"));

        // Rejects paths, emails, usernames, control characters, and unknown tokens.
        assert_eq!(sanitize_webview_version(""), None);
        assert_eq!(sanitize_webview_version("C:\\Users\\alice\\WebView2 131.0.2903.112"), None);
        assert_eq!(sanitize_webview_version("alice@example.com"), None);
        assert_eq!(sanitize_webview_version("WebView2 131.0.2903.112\ninjected"), None);
        assert_eq!(sanitize_webview_version("WebView2 131.0.2903.112 custom"), None);

        // 4-part version with every octet <= 255 must NOT be redacted as an IPv4 address.
        let red = Redactor::new(Some("/home/alice"), Some("alice"), Some("workstation"));
        let wv = sanitize_webview_version("WebView2 135.0.200.45").unwrap();
        let line = format!("WebView:       {wv}");
        let redacted = redact(&line, &red);
        assert_eq!(redacted, "WebView:       WebView2 v135.0.200.45");
        assert!(!redacted.contains("<ip>"), "{redacted}");
    }

    #[test]
    fn keyboard_layout_formats_windows_klid_hkl_and_linux_xkb_without_pii() {
        assert_eq!(
            format_windows_keyboard_layout(Some("00000409"), 0x0409_0409).as_deref(),
            Some("00000409 (hkl 0x04090409)")
        );
        assert_eq!(
            format_windows_keyboard_layout(Some("00000407"), 0x0407_0407).as_deref(),
            Some("00000407 (hkl 0x04070407)")
        );
        assert_eq!(
            format_windows_keyboard_layout(Some("00020409"), 0xF001_0409).as_deref(),
            Some("00020409 (hkl 0xF0010409)")
        );
        assert_eq!(format_windows_keyboard_layout(Some("00000409"), 0).as_deref(), Some("00000409"));
        assert_eq!(format_windows_keyboard_layout(None, 0x0409_0409).as_deref(), Some("hkl 0x04090409"));
        assert_eq!(format_windows_keyboard_layout(Some("not-hex!"), 0x0407_0409).as_deref(), Some("hkl 0x04070409"));
        assert_eq!(format_windows_keyboard_layout(None, 0), None);

        // Linux XKB layout + optional variant
        let empty = |_: &str| -> Option<String> { None };
        assert_eq!(linux_keyboard_layout(empty), None);
        let us_only = |k: &str| (k == "XKB_DEFAULT_LAYOUT").then(|| "us".to_string());
        assert_eq!(linux_keyboard_layout(us_only).as_deref(), Some("us"));
        let de_var = |k: &str| match k {
            "XKB_DEFAULT_LAYOUT" => Some("de".into()),
            "XKB_DEFAULT_VARIANT" => Some("nodeadkeys".into()),
            _ => None,
        };
        assert_eq!(linux_keyboard_layout(de_var).as_deref(), Some("de (nodeadkeys)"));
        let multi = |k: &str| match k {
            "XKB_DEFAULT_LAYOUT" => Some("us,de".into()),
            "XKB_DEFAULT_VARIANT" => Some(",nodeadkeys".into()),
            _ => None,
        };
        assert_eq!(linux_keyboard_layout(multi).as_deref(), Some("us,de (,nodeadkeys)"));
        let long_multi = |k: &str| match k {
            "XKB_DEFAULT_LAYOUT" => Some("us,de,fr,ru".into()),
            "XKB_DEFAULT_VARIANT" => Some("altgr-intl,nodeadkeys,oss_latin9".into()),
            _ => None,
        };
        let long_xkb = linux_keyboard_layout(long_multi).expect("valid 4-layout XKB should be accepted");
        assert_eq!(long_xkb, "us,de,fr,ru (altgr-intl,nodeadkeys,oss_latin9)");
        assert_eq!(sanitize_keyboard_layout(&long_xkb).as_deref(), Some(long_xkb.as_str()));
        let pii = |k: &str| (k == "XKB_DEFAULT_LAYOUT").then(|| "/home/alice/keymap".to_string());
        assert_eq!(linux_keyboard_layout(pii), None);

        // Direct sanitizer checks
        assert_eq!(sanitize_keyboard_layout("00000409").as_deref(), Some("00000409"));
        assert_eq!(sanitize_keyboard_layout("00000407 (hkl 0x04070407)").as_deref(), Some("00000407 (hkl 0x04070407)"));
        assert_eq!(sanitize_keyboard_layout("hkl 0x04090409").as_deref(), Some("hkl 0x04090409"));
        assert_eq!(sanitize_keyboard_layout("us").as_deref(), Some("us"));
        assert_eq!(sanitize_keyboard_layout("de (nodeadkeys)").as_deref(), Some("de (nodeadkeys)"));
        assert_eq!(sanitize_keyboard_layout(""), None);
        assert_eq!(sanitize_keyboard_layout("alice@example.com"), None);
        assert_eq!(sanitize_keyboard_layout("C:\\Users\\alice"), None);
        assert_eq!(sanitize_keyboard_layout("us\ninjected"), None);
    }

    #[test]
    fn report_records_webview_version_and_keyboard_layout_without_leaking_to_public_json() {
        assert!(!is_secret_key("webviewVersion"));
        assert!(!is_secret_key("keyboardLayout"));

        let red = Redactor::new(Some("/home/alice"), Some("alice"), Some("workstation"));
        let input = ReportInput {
            tool: "kiln-launcher 0.2.0-dev.33.10".into(),
            roots: Some(Vec::new()),
            redactor: Some(red.clone()),
            webview_version: Some("WebView2 135.0.200.45".into()),
            keyboard_layout: Some("00000407 (hkl 0x04070407)".into()),
            ..Default::default()
        };
        let r = build(&input);
        assert!(r.summary.contains("WebView:       WebView2 v135.0.200.45\n"), "{}", r.summary);
        assert!(r.summary.contains("Keyboard layout: 00000407 (hkl 0x04070407)\n"), "{}", r.summary);
        assert!(!r.summary.contains("WebView:       WebView2 <ip>"), "{}", r.summary);

        let raw_json = r.files.iter().find(|(n, _)| n == "report.json").map(|(_, b)| b.as_slice()).unwrap();
        let doc: serde_json::Value = serde_json::from_slice(raw_json).unwrap();
        assert_eq!(doc["webviewVersion"], "WebView2 v135.0.200.45");
        assert_eq!(doc["keyboardLayout"], "00000407 (hkl 0x04070407)");

        // Public JSON contract stays strictly bounded to {findings, format, tool, versions}.
        let pub_doc: serde_json::Value = serde_json::from_slice(&public_json(&r)).unwrap();
        let mut pub_keys: Vec<&str> = pub_doc.as_object().unwrap().keys().map(String::as_str).collect();
        pub_keys.sort();
        assert_eq!(pub_keys, ["findings", "format", "tool", "versions"]);
        assert!(pub_doc["versions"].get("webviewVersion").is_none());
        assert!(pub_doc["versions"].get("keyboardLayout").is_none());

        // When omitted/empty, neither summary.txt nor report.json carries empty lines/fields.
        let omitted = build(&ReportInput {
            tool: "kiln-launcher 0.2.0-dev.33.10".into(),
            roots: Some(Vec::new()),
            redactor: Some(red),
            webview_version: None,
            keyboard_layout: Some(String::new()),
            ..Default::default()
        });
        assert!(!omitted.summary.contains("WebView:"), "{}", omitted.summary);
        assert!(!omitted.summary.contains("Keyboard layout:"), "{}", omitted.summary);
        let omitted_raw = omitted.files.iter().find(|(n, _)| n == "report.json").map(|(_, b)| b.as_slice()).unwrap();
        let omitted_doc: serde_json::Value = serde_json::from_slice(omitted_raw).unwrap();
        assert!(omitted_doc.get("webviewVersion").is_none());
        assert!(omitted_doc.get("keyboardLayout").is_none());

        // Custom XKB variant/version suffix matching a username or IP is redacted in BOTH summary.txt and report.json.
        let red_pii = Redactor::new(Some("/home/alice"), Some("alice"), Some("workstation"));
        let pii_report = build(&ReportInput {
            tool: "kiln-launcher 0.2.0-dev.33.10".into(),
            roots: Some(Vec::new()),
            redactor: Some(red_pii),
            webview_version: Some("WebView2 135.0.200.45-alice".into()),
            keyboard_layout: Some("us (alice_dvorak)".into()),
            ..Default::default()
        });
        assert!(!pii_report.summary.contains("alice"), "{}", pii_report.summary);
        let pii_raw = pii_report.files.iter().find(|(n, _)| n == "report.json").map(|(_, b)| b.as_slice()).unwrap();
        let pii_doc: serde_json::Value = serde_json::from_slice(pii_raw).unwrap();
        assert_eq!(pii_doc["webviewVersion"], "WebView2 v135.0.200.45-<user>");
        assert_eq!(pii_doc["keyboardLayout"], "us (<user>_dvorak)");
        assert!(!String::from_utf8_lossy(pii_raw).contains("alice"));
    }
}

#[cfg(test)]
mod boot_refusal_tests {
    use super::*;

    // boot.json "boot" of a player's report (KR-Q5EY), shortened
    const CONFLICT: &str = r#"{"boot":{"exitCode":19201,"status":"aborted","published":false,"issues":[
        {"code":"PrepareRefused","mod":"chest-storage-sizes","kind":"resourcePatches","phase":"prepare","warning":false,
         "reason":"collector patches: \"InventorySetup.availableSlotCount\": Conflict: mod naji_quality_of_life_pack sets this field of 669facd1-dc9a-41ab-8fa5-6b9f98c6a382/keen::ecs::TemplateResource/0 too (72); two mods on one field are not combined"},
        {"code":"GenerationAborted","mod":"backpack-upgrade-sizes","phase":"commit","warning":false,
         "reason":"not published: chest-storage-sizes's boot content is required and a collector refused it"}]}}"#;

    fn finding(tag: &str, boot_json: &str) -> Option<(Level, String)> {
        let game = std::env::temp_dir().join(format!("km-boot-refusal-{tag}-{}", std::process::id()));
        std::fs::create_dir_all(game.join("kiln/state")).unwrap();
        std::fs::write(game.join(crate::paths::game::BOOT_JSON), boot_json).unwrap();
        let out = boot_refusal(&game);
        std::fs::remove_dir_all(&game).unwrap();
        out
    }

    #[test]
    fn two_boot_mods_on_one_field_are_named_as_the_cause() {
        let (level, text) = finding("conflict", CONFLICT).expect("finding");
        assert_eq!(level, Level::Problem);
        assert!(text.contains("chest-storage-sizes and naji_quality_of_life_pack both change the same value of the game (InventorySetup.availableSlotCount)"), "{text}");
        assert!(text.contains("stopped the last start") && !text.contains("backpack-upgrade-sizes"), "the mods that fell with it are not causes: {text}");
    }

    // boot.json "boot" of a player's report (KR-GYU5): required boot mod threw in OnBoot on a bad setting
    const CALLBACK_FAILED: &str = r#"{"format":1,"kiln":"0.2.0-dev.33.28","pid":16392,"written":"2026-12-23T19:58:26Z","side":"client","hooks":true,"profile":{"mode":"active"},"safeIdle":"also noted","boot":{
        "exitCode":19201,"status":"aborted","published":false,"stop":null,"reason":"boot mod(s) backpack-upgrade-sizes (required)",
        "owners":[{"id":"backpack-upgrade-sizes","state":"excluded-callback","required":true}],
        "issues":[{"code":"CallbackFailed","mod":"backpack-upgrade-sizes","phase":"callback","warning":false,
            "reason":"OnBoot failed: InvalidOperationException: tiny must be a multiple of 8 between 8 and 128. Got 10.; none of its definitions or files are in"}]}}"#;

    #[test]
    fn callback_failed_strips_wrapper_names_mod_message_and_action() {
        let (level, text) = finding("gyu5", CALLBACK_FAILED).expect("finding");
        assert_eq!(level, Level::Problem);
        assert!(text.contains("backpack-upgrade-sizes: tiny must be a multiple of 8 between 8 and 128. Got 10."), "{text}");
        assert!(text.contains("Correct that setting or switch the mod off"), "{text}");
        assert!(!text.contains("OnBoot failed:") && !text.contains("InvalidOperationException:") && !text.contains("none of its definitions or files are in"), "{text}");
    }

    #[test]
    fn report_build_puts_stopped_start_problem_first_with_mod_message_and_action() {
        let game = std::env::temp_dir().join(format!("km-boot-refusal-build-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&game);
        std::fs::create_dir_all(game.join("kiln/state")).unwrap();
        std::fs::write(game.join(crate::paths::game::BOOT_JSON), CALLBACK_FAILED).unwrap();
        let r = build(&ReportInput {
            game_dir: Some(game.clone()),
            tool: "kiln-launcher 0.2.0-dev.33.30".into(),
            roots: Some(Vec::new()),
            redactor: Some(Redactor::new(None, None, None)),
            findings: vec![Finding { id: "earlier-problem".into(), level: Level::Problem, text: "Another problem".into() }],
            ..Default::default()
        });
        let _ = std::fs::remove_dir_all(&game);
        assert!(!r.findings.is_empty(), "expected findings in report");
        assert_eq!(r.findings[0].id, "boot-content", "stopped start must be first: {:?}", r.findings);
        assert_eq!(r.findings[0].level, Level::Problem);
        assert!(r.findings[0].text.contains("backpack-upgrade-sizes: tiny must be a multiple of 8 between 8 and 128. Got 10."), "{}", r.findings[0].text);
        assert!(r.findings[0].text.contains("Correct that setting or switch the mod off"), "{}", r.findings[0].text);
        let findings_section = r.summary.split("== Findings ==\n").nth(1).unwrap_or("");
        let first_line = findings_section.lines().next().unwrap_or("");
        assert!(first_line.starts_with("- [problem] Kiln stopped the last start") && first_line.contains("backpack-upgrade-sizes"), "{first_line}");
    }

    #[test]
    fn a_refusal_the_start_went_on_without_is_a_warning_and_a_published_start_says_nothing() {
        let (level, text) = finding("optional", r#"{"boot":{"exitCode":null,"issues":[
            {"code":"PrepareRefused","mod":"one-mod","warning":false,"reason":"collector vfx: no such effect"},
            {"code":"PrepareRefused","mod":"noisy","warning":true,"reason":"only a warning"}]}}"#).expect("finding");
        assert_eq!(level, Level::Warning);
        assert!(text.contains("one-mod: collector vfx: no such effect") && !text.contains("noisy"), "{text}");
        assert!(finding("fine", r#"{"boot":{"exitCode":null,"status":"published","issues":[]}}"#).is_none());
        assert!(finding("none", r#"{"format":1}"#).is_none());
        // a stopped start with no issue entries still becomes a problem finding via its stop/boot reason
        let (level, text) = finding("no-issues", r#"{"boot":{"exitCode":19201,"reason":"Required mod failed","issues":[]}}"#).expect("finding");
        assert_eq!(level, Level::Problem);
        assert!(text.contains("Required mod failed") && text.contains("Correct that setting or switch the mod off"), "{text}");
    }
}
