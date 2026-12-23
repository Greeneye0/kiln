//! (0.2.0-dev.32.3) The game-start count: one request per game start this launcher hands to Steam or starts directly,
//! in every build (direct and Nexus Mods alike), so frostdev.io can count how often Kiln is played: Cloudflare counts the
//! requests to the path, nothing more. The request carries no more than the update check (crate::selfupdate) already
//! sends: `GET`, the channel in the path, a user agent that names the program and no version, no query, no body, no
//! cookie, no install id, no mod list, no game id. The address is fixed in the binary; a server never chooses it.
//!
//! The Nexus Mods build must hold nothing of the self-update (tools/release/lib/release.py `UPDATE_FEEDS`,
//! `UPDATER_PLUGIN`, checked on every release), so the address is not under `/kiln/updates/` and the agent is not
//! the updater plugin's `tauri-plugin-updater/<version>`; a test keeps both clear of the release scan's needles.
//!
//! When: right after Steam's opener or the direct start returned without an error (commands/launch.rs `start_game`).
//! A start under KILN_LAUNCH_DRY_RUN opens nothing and so counts nothing; neither does a refused start, a start that
//! stopped at its warnings (the dialog's confirmed start counts once), or a dedicated server (servers start through
//! server_start, never here). The request runs in its own thread with a 5 s bound, is never retried, and never holds
//! up, changes or fails the start. launcher.log gets one line per counted start, without the address.
//!
//! Documented for players in docs/kiln/launcher/app.md ("What the launcher sends") and on frostdev.io/kiln/privacy.

use kiln_manage::net::{Client, Policy, Request, Transport};
use std::time::Duration;

/// The one host the count goes to (the update check's first source).
pub const HOST: &str = "frostdev.io";

/// The count's address; `{channel}` is the update check's channel (stable, dev, beta).
const URL: &str = "https://frostdev.io/kiln/game-start/{channel}";

/// The user agent: the program's name and nothing else (no version, no system). The update check's agent is the
/// updater plugin's name and version, which the Nexus build may not carry; this one says less. Every build sends the
/// same text, so the count says nothing about which build made it. frostdev.io's stats (stats/kiln-downloads.mjs
/// `classifyAgent`, /kiln|tauri/i) file it under the launcher.
pub const AGENT: &str = "kiln-launcher";

/// The bound of the whole request (connect and answer).
pub const TIMEOUT: Duration = Duration::from_secs(5);

/// The count's address for `channel`.
pub fn url(channel: &str) -> String {
    URL.replace("{channel}", channel)
}

/// The update check's channel without the updater (the Nexus build compiles no crate::selfupdate): the
/// `updateChannel` setting, else the channel baked into the build, else the version's (a pre-release is dev).
/// Equal to `selfupdate::feed::Channel::effective` (a test in the direct build keeps them equal).
pub fn channel(setting: Option<&str>, baked: &str, version: &str) -> &'static str {
    fn known(s: &str) -> Option<&'static str> {
        ["stable", "dev", "beta"].into_iter().find(|c| *c == s)
    }
    setting.and_then(known).or_else(|| known(baked)).unwrap_or_else(|| match kiln_manage::semver::SemVersion::parse(version) {
        Ok(v) if !v.is_prerelease() => "stable",
        _ => "dev",
    })
}

/// This launcher's channel now. The version is the release's own (tools/release hands it to Tauri; Cargo's
/// CARGO_PKG_VERSION is the tree's placeholder 0.2.0-dev, which would make every release "dev"), as the update check
/// reads it; the `updateChannel` setting counts only in a build that follows a channel (the Nexus build follows none,
/// as commands/logs.rs `report_channel` has it: a settings file a direct build left does not move its count).
pub(crate) fn current_channel() -> &'static str {
    let setting = if crate::distribution::CURRENT.self_updates() { crate::state::read_settings().ok().and_then(|s| s.update_channel) } else { None };
    channel(setting.as_deref(), env!("KILN_LAUNCHER_BUILD_CHANNEL"), crate::commands::community::version())
}

/// What one count came to.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Outcome {
    /// frostdev.io answered (any 2xx).
    Counted,
    /// It answered with another status: the request still reached it (Cloudflare counts it all the same).
    Answered(u16),
    /// No answer within the bound, or no connection.
    NoAnswer,
}

impl Outcome {
    /// launcher.log's line for it: no address, no id.
    pub fn line(&self) -> String {
        match self {
            Outcome::Counted => "game start counted".to_string(),
            Outcome::Answered(s) => format!("game start count answered {s}"),
            Outcome::NoAnswer => "game start not counted (no answer)".to_string(),
        }
    }
}

/// Sends the count to `url` through `transport`: one GET, no retry.
pub fn send(transport: &dyn Transport, url: &str) -> Outcome {
    let client = Client::new(Policy::new("Kiln's game-start count").plain_host(HOST), transport, AGENT);
    // the update check's Accept (tauri-plugin-updater asks for JSON); nothing else of ours
    match client.send(Request::get(url).header("Accept", "application/json")) {
        Ok(r) if (200..300).contains(&r.status) => Outcome::Counted,
        Ok(r) => Outcome::Answered(r.status),
        Err(_) => Outcome::NoAnswer,
    }
}

/// [`send`] in its own thread, its outcome written with `log`; the start that called it goes on at once. `target`
/// (the transport and the address) runs in that thread too, so nothing of the count (the settings file it reads, the
/// TLS setup) happens on the start's own thread.
pub fn spawn(
    target: impl FnOnce() -> (Box<dyn Transport>, String) + Send + 'static,
    log: fn(&str, &str),
) -> Option<std::thread::JoinHandle<Outcome>> {
    std::thread::Builder::new()
        .name("kiln-game-start-count".into())
        .spawn(move || {
            let (transport, url) = target();
            let o = send(transport.as_ref(), &url);
            log("start", &o.line());
            o
        })
        .ok()
}

/// Counts one game start: the real request, in the background (commands/launch.rs, after Steam's opener or the direct
/// start returned without an error).
pub fn count() {
    let _ = spawn(
        || {
            let transport: Box<dyn Transport> = Box::new(kiln_manage::net::UreqTransport::with_timeouts(TIMEOUT, TIMEOUT));
            (transport, url(current_channel()))
        },
        crate::commands::app::launcher_log,
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    use kiln_manage::net::fake::{FakeTransport, Reply};
    use kiln_manage::net::Method;

    #[test]
    fn the_address_is_frostdev_io_with_the_channel_and_nothing_else() {
        for c in ["stable", "dev", "beta"] {
            let u = url(c);
            assert_eq!(u, format!("https://frostdev.io/kiln/game-start/{c}"));
            let p = kiln_manage::net::policy::parse_url(&u).unwrap();
            assert_eq!(p.host, HOST);
            assert!(!p.path_and_query.contains('?'), "{u}");
        }
    }

    #[test]
    fn one_get_with_the_update_checks_agent_and_nothing_that_names_the_player() {
        let t = FakeTransport::new();
        t.reply(Method::Get, &url("dev"), Reply::status(204));
        assert_eq!(send(&t, &url("dev")), Outcome::Counted);
        let sent = t.sent();
        assert_eq!(sent.len(), 1);
        let r = &sent[0];
        assert_eq!(r.method, Method::Get);
        assert_eq!(r.url, "https://frostdev.io/kiln/game-start/dev");
        assert_eq!(r.body_len, 0);
        assert_eq!(r.header("User-Agent"), Some(AGENT));
        assert_eq!(r.header("Accept"), Some("application/json"));
        let mut names: Vec<String> = r.headers.iter().map(|(k, _)| k.to_ascii_lowercase()).collect();
        names.sort();
        assert_eq!(names, ["accept", "user-agent"], "only the update check's headers");
        assert!(r.headers.iter().all(|(k, _)| !kiln_manage::net::policy::is_credential_header(k)));
        assert!(t.unexpected().is_empty() && t.unused().is_empty());
    }

    #[test]
    fn a_refusal_or_no_answer_is_one_request_and_no_retry() {
        for (reply, want) in [(Reply::status(500), Outcome::Answered(500)), (Reply::status(404), Outcome::Answered(404)), (Reply::Lost, Outcome::NoAnswer), (Reply::NotSent, Outcome::NoAnswer)] {
            let t = FakeTransport::new();
            t.reply(Method::Get, &url("stable"), reply);
            assert_eq!(send(&t, &url("stable")), want);
            assert_eq!(t.requests().len(), 1, "{want:?}: retried");
            assert!(t.unexpected().is_empty());
        }
    }

    #[test]
    fn the_log_line_has_no_address() {
        for o in [Outcome::Counted, Outcome::Answered(500), Outcome::NoAnswer] {
            let l = o.line();
            assert!(l.starts_with("game start "), "{l}");
            assert!(!l.contains("http") && !l.contains("frostdev"), "{l}");
        }
    }

    /// The bytes literals of a piece of Python source (`b"…"`, `b'…'`, `rb"…"`, triple-quoted too), in order, read as a
    /// tokenizer would: comments and other strings (`"rb"`, docstrings, f-strings) are passed over, never taken for one.
    /// With each: whether it is a raw one (`rb`), which is how release.py writes its patterns.
    fn python_bytes_literals(src: &str) -> Vec<(bool, &str)> {
        let s = src.as_bytes();
        let (mut out, mut i) = (Vec::new(), 0);
        while i < s.len() {
            let q = s[i];
            if q == b'#' {
                while i < s.len() && s[i] != b'\n' {
                    i += 1;
                }
                continue;
            }
            if q != b'"' && q != b'\'' {
                i += 1;
                continue;
            }
            // the prefix: the letters right before the quote (b, rb, br, f, u, ...)
            let mut p = i;
            while p > 0 && (s[p - 1].is_ascii_alphanumeric() || s[p - 1] == b'_') {
                p -= 1;
            }
            let prefix = src[p..i].to_ascii_lowercase();
            let bytes = matches!(prefix.as_str(), "b" | "rb" | "br");
            let open = if s[i..].starts_with(&[q, q, q]) { 3 } else { 1 };
            let mut j = i + open;
            loop {
                assert!(j < s.len(), "release.py: a string at byte {i} never ends");
                if s[j] == b'\\' {
                    j += 2;
                } else if s[j..].starts_with(&vec![q; open]) {
                    break;
                } else {
                    j += 1;
                }
            }
            if bytes {
                out.push((prefix.contains('r'), &src[i + open..j]));
            }
            i = j + open;
        }
        out
    }

    #[test]
    fn the_python_reader_takes_only_bytes_literals() {
        let src = "X = [(\"a\", b\"one\"), rb'two'] # b\"not\"\nopen(f, \"rb\")\n\"\"\"doc b\"no\" \"\"\"\ny = B\"thr\\\"ee\"\n";
        assert_eq!(python_bytes_literals(src), [(false, "one"), (true, "two"), (false, "thr\\\"ee")]);
    }

    /// The text every match of a release.py pattern begins with: up to its first character class, `\.` read as the dot it
    /// is. None when that would not be all plain text (another escape, a group, a choice, a repeat), or is nothing.
    fn pattern_start(pattern: &str) -> Option<String> {
        let start = pattern.split('[').next()?.replace("\\.", "\0");
        (!start.is_empty() && !start.contains(['\\', '.', '(', ')', '|', '*', '+', '?', '{', '^', '$', '\n'])).then(|| start.replace('\0', "."))
    }

    #[test]
    fn a_pattern_is_compared_by_the_text_it_begins_with() {
        assert_eq!(pattern_start(r"a\.com/b/v").as_deref(), Some("a.com/b/v"));
        assert_eq!(pattern_start(r"kiln-[0-9]*\.zst").as_deref(), Some("kiln-"));
        for no in ["", "[a]b", "a|b", "ab?", "a.b", r"a\db", "(ab)"] {
            assert_eq!(pattern_start(no), None, "{no}");
        }
    }

    /// The Nexus build's release check (tools/release/lib/release.py `updater --absent`) fails on any of the self-update's
    /// needles in the binary: neither the address nor the agent may hold one. The needles are read from release.py, so
    /// a new one is checked here too.
    #[test]
    fn nothing_the_nexus_release_check_looks_for() {
        let py = include_str!("../../../tools/release/lib/release.py");
        let from = py.find("UPDATE_FEEDS = [").expect("UPDATE_FEEDS in release.py");
        let to = from + py[from..].find("def updater_scan").expect("updater_scan in release.py");
        // the distribution markers are what the scan wants present, not absent
        let needles: Vec<String> = python_bytes_literals(&py[from..to])
            .into_iter()
            .filter(|(_, n)| !n.starts_with("KILN-LAUNCHER-DISTRIBUTION"))
            .map(|(raw, n)| {
                // an escape would be compared as its source text here: a needle that needs one has to be read another way
                let text = if raw { pattern_start(n) } else { (!n.is_empty() && !n.contains(['\\', '\n'])).then(|| n.to_string()) };
                text.unwrap_or_else(|| panic!("release.py needle {n:?} cannot be compared as written"))
            })
            .collect();
        for want in ["frostdev.io/kiln/updates", "tauri-plugin-updater", "tauri_plugin_updater", "plugin:updater|", "github.com/frostdev-ops/kiln/releases/download/v"] {
            assert!(needles.iter().any(|n| n == want), "release.py lost the needle {want}: {needles:?}");
        }
        // (1.0) the usage counts go to the same host, in every build too
        for text in [URL.to_string(), url("dev"), AGENT.to_string(), HOST.to_string(), crate::usage_counts::url("dev")] {
            for n in &needles {
                assert!(!text.contains(n.as_str()), "{text:?} holds the Nexus release check's needle {n:?}");
            }
        }
        // and the stats' launcher rule (frostdev.io stats/kiln-downloads.mjs: /kiln|tauri/i) sees it as the launcher
        assert!(AGENT.contains("kiln") && !AGENT.contains('/'), "{AGENT}: a name, no version");
    }

    #[test]
    fn the_channel_is_the_update_checks() {
        assert_eq!(channel(Some("beta"), "", "0.2.0-dev.32"), "beta");
        assert_eq!(channel(Some("nonsense"), "", "0.2.0-dev.32"), "dev");
        assert_eq!(channel(None, "beta", "0.2.0-dev.32"), "beta");
        assert_eq!(channel(None, "", "0.2.0-dev.32"), "dev");
        assert_eq!(channel(None, "", "1.0.0"), "stable");
        assert_eq!(channel(None, "", "not a version"), "dev");
        #[cfg(feature = "self-update")]
        {
            use crate::selfupdate::feed::Channel;
            for setting in [None, Some("stable"), Some("dev"), Some("beta"), Some("x")] {
                for baked in [None, Some(Channel::Stable), Some(Channel::Dev), Some(Channel::Beta)] {
                    for version in ["0.2.0-dev.32", "1.0.0", "0.2.0-dev"] {
                        let want = setting.and_then(Channel::parse).unwrap_or_else(|| Channel::of_build_with(baked, version));
                        assert_eq!(channel(setting, baked.map_or("", Channel::as_str), version), want.as_str(), "{setting:?} {baked:?} {version}");
                    }
                }
            }
        }
    }

    /// A transport that takes its time: the thread waits, the caller does not.
    struct Slow(FakeTransport, Duration);

    impl Transport for Slow {
        fn exchange(&self, req: kiln_manage::net::WireRequest) -> kiln_manage::Result<kiln_manage::net::Response> {
            std::thread::sleep(self.1);
            self.0.exchange(req)
        }
    }

    #[test]
    fn spawn_returns_at_once_and_logs_one_line() {
        let fake = FakeTransport::new();
        fake.reply(Method::Get, &url("dev"), Reply::status(204));
        static LINES: std::sync::Mutex<Vec<String>> = std::sync::Mutex::new(Vec::new());
        let started = std::time::Instant::now();
        let slow = Slow(fake, Duration::from_millis(600));
        let h = spawn(
            move || {
                // as count() does: the transport is made in the count's own thread
                std::thread::sleep(Duration::from_millis(400));
                (Box::new(slow) as Box<dyn Transport>, url("dev"))
            },
            |area, line| LINES.lock().unwrap().push(format!("{area}: {line}")),
        )
        .unwrap();
        assert!(started.elapsed() < Duration::from_millis(300), "the caller waited for the answer");
        assert_eq!(h.join().unwrap(), Outcome::Counted);
        assert_eq!(*LINES.lock().unwrap(), ["start: game start counted"]);
    }
}
