//! Usage counts (Kiln 1.0): after a game this launcher started has ended, one `POST` to frostdev.io saying which of
//! Kiln's own hooks, game functions, registries, events and API areas the loaded mods name, and how many mods name each
//! (capped at 3). What is in the message is made by [`kiln_manage::usage_counts`]; here is when it is made, where it
//! goes and what is kept of it.
//!
//! - On by default, one switch (`usageCounts`). Off: nothing is made and nothing is sent.
//! - Only after a game whose start was asked of this launcher: not for a dedicated server, not for a start without the
//!   launcher, not under KILN_LAUNCH_DRY_RUN (which starts nothing). Never while the game runs.
//! - Only from a build that may be published ([`released`]): a build by hand, a test build of a working tree and a
//!   `--host-build` one send nothing.
//! - One request a game session at most, in its own thread, 5 s bound, no retry, no redirect followed, one line in
//!   launcher.log. It carries no cookie, id or credential.
//! - Exactly the bytes of the last message are kept in the data folder ([`LAST_FILE`]) before they go, for Settings to
//!   show.
//!
//! Documented for players in docs/kiln/launcher/app.md ("What the launcher sends").

use crate::game_start::{AGENT, HOST, TIMEOUT};
use kiln_manage::game::GameInstall;
use kiln_manage::net::{Body, Client, Method, Policy, Request, Transport};
use kiln_manage::usage_counts as counts;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

/// The address; `{channel}` is the update check's channel. The one place it is written.
const URL: &str = "https://frostdev.io/kiln/usage/{channel}";

/// Kiln's own names, made from Kiln's sources (tools/launcher/usage_names.py): only these leave the computer.
const NAMES: &str = include_str!("../usage/names.json");

/// The last message, exactly as it was sent, in the launcher's data folder.
pub const LAST_FILE: &str = "usage-counts-last.json";

/// A start asked of this launcher is taken for the game seen running within this long, as long as the launcher's own
/// record of a start waits for Steam.
const START_WINDOW: Duration = Duration::from_millis(kiln_manage::start_progress::STEAM_FORGET_MS);

/// The address for `channel`.
pub fn url(channel: &str) -> String {
    URL.replace("{channel}", channel)
}

/// A number as a version writes it.
fn number(s: &str) -> bool {
    !s.is_empty() && s.len() <= 9 && s.bytes().all(|b| b.is_ascii_digit())
}

/// A release's version: `X.Y.Z`, or `X.Y.Z-dev.N` (`.M` for a quick fix), as tools/release/version.sh takes it. A
/// build of a tree calls itself `X.Y.Z-dev` or `…-dev.N.local`: neither is one.
fn release_form(v: &str) -> bool {
    let (core, pre) = v.split_once('-').map_or((v, None), |(core, pre)| (core, Some(pre)));
    let core: Vec<&str> = core.split('.').collect();
    core.len() == 3
        && core.iter().all(|s| number(s))
        && pre.is_none_or(|pre| {
            let pre: Vec<&str> = pre.split('.').collect();
            (2..=3).contains(&pre.len()) && pre[0] == "dev" && pre[1..].iter().all(|s| number(s))
        })
}

/// Whether this build may send: tools/release/release.sh bakes `marker` into a build that may be published, and such a
/// build has a release's version.
pub fn released(marker: Option<&str>, version: &str) -> bool {
    marker == Some("1") && release_form(version)
}

fn this_build_is_released() -> bool {
    released(option_env!("KILN_LAUNCHER_RELEASED"), crate::commands::community::version())
}

/// The message's `kiln`: the runtime that ran, as the game's boot.json says it, with `+beta.N` where the installed
/// runtime is that version's test build. None for a runtime that is no release's.
pub fn kiln_version(ran: &str, installed: Option<&str>) -> Option<String> {
    if !release_form(ran) {
        return None;
    }
    // the runtime bundle's version: `<kiln>+yyyymmdd.git`, a test build's ending `.beta.N` (kiln_manage::bundle)
    let beta = installed
        .and_then(|v| v.split_once('+'))
        .filter(|(base, _)| *base == ran)
        .and_then(|(_, stamp)| stamp.rsplit_once(".beta."))
        .map(|(_, n)| n)
        .filter(|n| number(n));
    Some(beta.map_or_else(|| ran.to_string(), |n| format!("{ran}+beta.{n}")))
}

/// The games this launcher was asked to start, until they ended.
#[derive(Default)]
pub struct Sessions(HashMap<String, Start>);

struct Start {
    asked: SystemTime,
    running: bool,
}

impl Sessions {
    /// This launcher started the game `id` (or asked Steam to).
    pub fn asked(&mut self, id: &str, now: SystemTime) {
        // while it runs, the start that made it stands
        if !self.0.get(id).is_some_and(|s| s.running) {
            self.0.insert(id.to_string(), Start { asked: now, running: false });
        }
    }

    /// The game `id` was seen to start running.
    pub fn seen(&mut self, id: &str, now: SystemTime) {
        let Some(start) = self.0.get_mut(id) else { return };
        if now.duration_since(start.asked).unwrap_or_default() <= START_WINDOW {
            start.running = true;
        } else if !start.running {
            // long after the launcher gave that start up: this one is somebody else's
            self.0.remove(id);
        }
    }

    /// The game `id` ended: when its start was asked, if it was this launcher's. Answers once per start.
    pub fn ended(&mut self, id: &str) -> Option<SystemTime> {
        if !self.0.get(id)?.running {
            return None;
        }
        self.0.remove(id).map(|s| s.asked)
    }
}

/// The last message kept in the data folder `data`, for Settings to show.
pub fn last(data: &Path) -> Option<String> {
    std::fs::read_to_string(data.join(LAST_FILE)).ok()
}

/// One game that ended, and what the launcher knows about it.
pub struct Ended<'a> {
    /// [`released`], for this build.
    pub released: bool,
    /// The `usageCounts` setting, read now.
    pub on: bool,
    pub game_dir: &'a Path,
    /// A path as the game wrote it (mods.json) as a host path.
    pub to_host: &'a dyn Fn(&str) -> Option<PathBuf>,
    /// When the start was asked, and when the game was gone: the state files of this game were written in between.
    pub played: (SystemTime, SystemTime),
    /// Where the last message is kept.
    pub keep: &'a Path,
    pub channel: &'a str,
}

/// What came of one ended game.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Outcome {
    Off,
    NotReleased,
    /// No mod was loaded, or the game left nothing to read, or its Kiln is no release's.
    Nothing,
    TooLong,
    /// The copy could not be written: what the player cannot look at does not go.
    NotKept,
    Sent,
    Answered(u16),
    /// No connection, no answer in time, or an answer that is not followed (a redirect).
    NoAnswer,
}

impl Outcome {
    /// launcher.log's line: no address, nothing of the message. None where there is nothing to say.
    pub fn line(&self) -> Option<String> {
        Some(match self {
            Outcome::Off | Outcome::Nothing => return None,
            Outcome::NotReleased => "usage counts: a build that was never released sends nothing".to_string(),
            Outcome::TooLong => "usage counts not sent (too long)".to_string(),
            Outcome::NotKept => "usage counts not sent (the copy for Settings could not be written)".to_string(),
            Outcome::Sent => "usage counts sent".to_string(),
            Outcome::Answered(status) => format!("usage counts answered {status}"),
            Outcome::NoAnswer => "usage counts not delivered (no answer)".to_string(),
        })
    }
}

/// Makes the message and keeps it, or says why there is none.
fn prepare(ended: &Ended) -> Result<Vec<u8>, Outcome> {
    // off means nothing is made either
    if !ended.on {
        return Err(Outcome::Off);
    }
    if !ended.released {
        return Err(Outcome::NotReleased);
    }
    let fresh = counts::written_between(ended.played.0, ended.played.1);
    // the Kiln that ran: this game's boot.json, and the installed runtime's stamp for a test build's number
    if !fresh(&ended.game_dir.join(kiln_manage::paths::game::BOOT_JSON)) {
        return Err(Outcome::Nothing);
    }
    let boot = kiln_manage::state::read_boot(ended.game_dir).ok().flatten().ok_or(Outcome::Nothing)?;
    let installed = kiln_manage::install::read_receipt(ended.game_dir).ok().flatten().map(|r| r.runtime.version);
    let kiln = kiln_version(&boot.kiln, installed.as_deref()).ok_or(Outcome::Nothing)?;
    let names = counts::Names::parse(NAMES).map_err(|_| Outcome::Nothing)?;
    let session = counts::Session { game_dir: ended.game_dir, to_host: ended.to_host, fresh: &fresh };
    let used = counts::summarize(&names, &session).ok_or(Outcome::Nothing)?;
    let body = counts::message(&kiln, &used).ok_or(Outcome::TooLong)?;
    kiln_manage::util::write_atomic(ended.keep, &body).map_err(|_| Outcome::NotKept)?;
    Ok(body)
}

/// One `POST` of `body`: no retry, no redirect.
pub fn send(transport: &dyn Transport, url: &str, body: Vec<u8>) -> Outcome {
    let client = Client::new(Policy::new("Kiln's usage counts").plain_host(HOST), transport, AGENT);
    let request = Request::new(Method::Post, url).header("Content-Type", "application/json").body(Body::Bytes(body));
    // the answer's status is all that is looked at
    match client.send(request.max_response(4096)) {
        Ok(r) if (200..300).contains(&r.status) => Outcome::Sent,
        Ok(r) => Outcome::Answered(r.status),
        Err(_) => Outcome::NoAnswer,
    }
}

/// The work after a game. `transport` is made only when there is something to send.
pub fn after_game(ended: &Ended, transport: impl FnOnce() -> Box<dyn Transport>) -> Outcome {
    let body = {
        // the data folder is written here: a move of it waits
        let _writing = crate::state::writing();
        match prepare(ended) {
            Ok(body) => body,
            Err(outcome) => return outcome,
        }
    };
    send(transport().as_ref(), &url(ended.channel), body)
}

static SESSIONS: std::sync::LazyLock<std::sync::Mutex<Sessions>> = std::sync::LazyLock::new(Default::default);

fn sessions() -> std::sync::MutexGuard<'static, Sessions> {
    SESSIONS.lock().unwrap_or_else(|e| e.into_inner())
}

/// This launcher started `game_id` (commands/launch.rs, where the game start is counted).
pub fn asked(game_id: &str) {
    sessions().asked(game_id, SystemTime::now());
}

/// The watcher saw `game_id` start running.
pub fn seen(game_id: &str) {
    sessions().seen(game_id, SystemTime::now());
}

/// The watcher saw `game` end: the summary and the one request, in their own thread.
pub fn ended(game: &GameInstall) {
    let Some(asked) = sessions().ended(&game.id) else { return };
    let (game, gone) = (game.clone(), SystemTime::now());
    let _ = std::thread::Builder::new().name("kiln-usage-counts".into()).spawn(move || {
        let Ok(dirs) = crate::state::dirs() else { return };
        // settings that cannot be read say nothing about the player's choice: send nothing then
        let on = crate::state::read_settings().is_ok_and(|s| s.usage_counts);
        let to_host = |path: &str| kiln_manage::winpath::to_host(path, &game).ok();
        let outcome = after_game(
            &Ended {
                released: this_build_is_released(),
                on,
                game_dir: &game.path,
                to_host: &to_host,
                played: (asked, gone),
                keep: &dirs.root.join(LAST_FILE),
                channel: crate::game_start::current_channel(),
            },
            || Box::new(kiln_manage::net::UreqTransport::with_timeouts(TIMEOUT, TIMEOUT)),
        );
        if let Some(line) = outcome.line() {
            crate::commands::app::launcher_log("usage", &line);
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use kiln_manage::net::{Response, WireRequest};
    use std::io::{Read, Write};
    use std::net::{TcpListener, TcpStream};
    use std::sync::mpsc;

    /// A server of the test's own on 127.0.0.1: it keeps the bytes of every request and answers each with `answer`.
    struct Server {
        port: u16,
        got: mpsc::Receiver<Vec<u8>>,
    }

    impl Server {
        fn answering(answer: &'static str) -> Server {
            let listener = TcpListener::bind("127.0.0.1:0").unwrap();
            let port = listener.local_addr().unwrap().port();
            let (tx, got) = mpsc::channel();
            std::thread::spawn(move || {
                for stream in listener.incoming() {
                    let Ok(mut stream) = stream else { return };
                    let request = read_request(&mut stream);
                    if tx.send(request).is_err() {
                        return;
                    }
                    let _ = stream.write_all(answer.as_bytes());
                }
            });
            Server { port, got }
        }

        /// The requests that arrived so far, as text.
        fn requests(&self) -> Vec<String> {
            self.got.try_iter().map(|b| String::from_utf8(b).unwrap()).collect()
        }
    }

    const NO_CONTENT: &str = "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";

    fn read_request(stream: &mut TcpStream) -> Vec<u8> {
        let mut bytes = Vec::new();
        let mut chunk = [0u8; 4096];
        loop {
            let n = stream.read(&mut chunk).unwrap_or(0);
            bytes.extend_from_slice(&chunk[..n]);
            let text = String::from_utf8_lossy(&bytes);
            let complete = text.split_once("\r\n\r\n").is_some_and(|(head, body)| {
                let length = head.lines().find_map(|l| l.strip_prefix("Content-Length: ")).map_or(0, |v| v.parse().unwrap());
                body.len() >= length
            });
            if n == 0 || complete {
                return bytes;
            }
        }
    }

    /// The wire to that server: the request as the client made it, in plain HTTP to 127.0.0.1, whatever host it names.
    struct Loopback(u16);

    impl Transport for Loopback {
        fn exchange(&self, req: WireRequest) -> kiln_manage::Result<Response> {
            let mut stream = TcpStream::connect(("127.0.0.1", self.0)).unwrap();
            let mut head = format!("{} {} HTTP/1.1\r\nHost: {}\r\n", req.method.as_str(), req.url.path_and_query, req.url.host);
            for (name, value) in &req.headers {
                head += &format!("{name}: {value}\r\n");
            }
            let Body::Bytes(body) = req.body else { panic!("a body of bytes") };
            head += &format!("Content-Length: {}\r\n\r\n", body.len());
            stream.write_all(head.as_bytes()).unwrap();
            stream.write_all(&body).unwrap();
            let mut answer = String::new();
            stream.read_to_string(&mut answer).unwrap();
            let mut lines = answer.lines();
            let status = lines.next().unwrap().split(' ').nth(1).unwrap().parse().unwrap();
            let headers = lines.filter_map(|l| l.split_once(": ")).map(|(k, v)| (k.to_string(), v.to_string())).collect();
            Ok(Response { status, headers, body: Vec::new() })
        }
    }

    /// Words of the player's own that no byte of a request may hold.
    const SECRETS: [&str; 9] = ["zzsecretmod", "zzname", "zzauthor", "9.8.7", "zzassembly", "zzfolder", "zzuser", "zzworld", "zzown"];

    /// A game folder as a session with one mod leaves it, everything about the mod named with [`SECRETS`].
    struct Game(kiln_manage::library::TempDir);

    impl Game {
        fn new() -> Game {
            let game = Game(kiln_manage::library::TempDir::new(&std::env::temp_dir(), "kiln-usage-launcher").unwrap());
            game.write(
                "kiln/state/boot.json",
                br#"{"format":1,"kiln":"1.0.0","pid":1,"written":"2026-01-01T00:00:00Z","side":"client","hooks":true,"profile":{"mode":"active","name":"zzworld"}}"#,
            );
            game.write(
                "kiln/.install.json",
                br#"{"format":1,"installId":"zzuser","installed":"2026-01-01T00:00:00Z","runtime":{"version":"1.0.0+20260101.abc1234.beta.2"},"side":"client","files":[]}"#,
            );
            game.write(
                "kiln/state/mods.json",
                br#"{"format":1,"mods":[{"id":"zzsecretmod","name":"zzname","version":"9.8.7","author":"zzauthor","state":"loaded","folder":"Z:\\zzfolder"}]}"#,
            );
            let dll = kiln_manage::usage_counts::build_test_assembly(
                "zzassembly",
                &[("Kiln.Api", "Kiln.PlayerJoinedEvent"), ("Kiln.Api", "Kiln.ZzOwnEvent")],
                &[],
            );
            game.write("zzfolder/zzassembly.dll", &dll);
            game
        }

        fn write(&self, rel: &str, bytes: &[u8]) {
            let path = self.0.path().join(rel);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, bytes).unwrap();
        }

        fn kept(&self) -> PathBuf {
            self.0.path().join("data").join(LAST_FILE)
        }

        /// The work after a game that ran just now, against `server`.
        fn ended(&self, released: bool, on: bool, server: &Server) -> Outcome {
            std::fs::create_dir_all(self.0.path().join("data")).unwrap();
            let root = self.0.path().to_path_buf();
            let to_host = move |p: &str| p.strip_prefix("Z:\\").map(|rel| root.join(rel));
            let now = SystemTime::now();
            let port = server.port;
            after_game(
                &Ended {
                    released,
                    on,
                    game_dir: self.0.path(),
                    to_host: &to_host,
                    played: (now - Duration::from_secs(60), now),
                    keep: &self.kept(),
                    channel: "beta",
                },
                move || Box::new(Loopback(port)),
            )
        }
    }

    #[test]
    fn the_address_is_frostdev_io_with_the_channel_and_nothing_else() {
        for c in ["stable", "dev", "beta"] {
            let u = url(c);
            assert_eq!(u, format!("https://frostdev.io/kiln/usage/{c}"));
            let p = kiln_manage::net::policy::parse_url(&u).unwrap();
            assert_eq!(p.host, HOST);
            assert!(!p.path_and_query.contains('?'), "{u}");
        }
        assert_eq!(TIMEOUT, Duration::from_secs(5));
    }

    #[test]
    fn only_a_build_made_to_be_published_with_a_releases_version_may_send() {
        for v in ["1.0.0", "0.2.0-dev.33", "0.2.0-dev.33.27", "12.4.0"] {
            assert!(released(Some("1"), v), "{v}");
            assert!(!released(None, v), "{v} without release.sh's marker");
            assert!(!released(Some(""), v) && !released(Some("0"), v), "{v}");
        }
        // what a build of a tree calls itself, and what is no version of Kiln's
        for v in ["0.2.0-dev", "1.0.1-dev", "0.2.0-dev.33.27.local", "1.0.0.local", "1.0.0-beta.1", "1.0.0+x", "1.0", "", "1.0.0-dev.", "1.0.0-dev.1.2.3"] {
            assert!(!released(Some("1"), v), "{v:?}");
        }
        assert!(!this_build_is_released(), "a test build never sends");
    }

    #[test]
    fn release_sh_marks_only_a_build_that_may_be_published() {
        let sh = include_str!("../../../tools/release/release.sh");
        assert!(sh.contains("\nunset KILN_LAUNCHER_RELEASED\n"), "never inherited from the caller");
        assert!(sh.contains("\nif ((to_publish)); then export KILN_LAUNCHER_RELEASED=1; fi\n"), "only with --to-publish");
        assert!(sh.contains("--env KILN_LAUNCHER_RELEASED "), "the Linux build container gets it");
        assert_eq!(sh.matches("KILN_LAUNCHER_RELEASED=").count(), 1, "set in one place");
    }

    #[test]
    fn the_kiln_version_is_the_runtimes_with_a_test_builds_number() {
        let v = |ran: &str, installed: Option<&str>| kiln_version(ran, installed);
        assert_eq!(v("1.0.0", None).as_deref(), Some("1.0.0"));
        assert_eq!(v("1.0.0", Some("1.0.0+20260101.abc1234")).as_deref(), Some("1.0.0"));
        assert_eq!(v("1.0.0", Some("1.0.0+20260101.abc1234.beta.2")).as_deref(), Some("1.0.0+beta.2"));
        assert_eq!(v("0.2.0-dev.33", Some("0.2.0-dev.33+20260101.abc1234")).as_deref(), Some("0.2.0-dev.33"));
        // the receipt of another version than ran says nothing about this one
        assert_eq!(v("1.0.0", Some("1.0.1+20260101.abc1234.beta.2")).as_deref(), Some("1.0.0"));
        assert_eq!(v("1.0.0", Some("1.0.0+20260101.abc1234.beta.x")).as_deref(), Some("1.0.0"));
        // a runtime built from a tree is no release's
        assert_eq!(v("0.2.0-dev.33.27.local", None), None);
        assert_eq!(v("0.2.0-dev", None), None);
        assert_eq!(v("Z:\\home\\me", None), None);
    }

    #[test]
    fn one_post_with_the_message_as_its_body_and_nothing_about_the_player() {
        let (game, server) = (Game::new(), Server::answering(NO_CONTENT));
        assert_eq!(game.ended(true, true, &server), Outcome::Sent);
        let requests = server.requests();
        assert_eq!(requests.len(), 1);
        let request = &requests[0];
        let (head, body) = request.split_once("\r\n\r\n").unwrap();
        let mut lines = head.lines();
        assert_eq!(lines.next(), Some("POST /kiln/usage/beta HTTP/1.1"));
        let mut headers: Vec<String> = lines.map(str::to_string).collect();
        headers.sort();
        assert_eq!(
            headers,
            [format!("Content-Length: {}", body.len()), "Content-Type: application/json".to_string(), "Host: frostdev.io".to_string(), format!("User-Agent: {AGENT}")],
            "no cookie, no credential, nothing else"
        );
        assert_eq!(body, r#"{"v":1,"kiln":"1.0.0+beta.2","used":{"api":{"Kiln.Api":1},"events":{"Kiln.PlayerJoinedEvent":1}},"other":{"events":1}}"#);
        for secret in SECRETS {
            assert!(!request.to_lowercase().contains(secret), "{secret} is in {request}");
        }
        assert_eq!(last(&game.0.path().join("data")).as_deref(), Some(body), "what Settings shows is what went out");
    }

    #[test]
    fn nothing_is_made_or_sent_when_switched_off_or_by_a_build_never_released() {
        let (game, server) = (Game::new(), Server::answering(NO_CONTENT));
        for (released, on, want) in [(true, false, Outcome::Off), (false, true, Outcome::NotReleased), (false, false, Outcome::Off)] {
            assert_eq!(game.ended(released, on, &server), want);
            assert_eq!(last(&game.0.path().join("data")), None, "{want:?}: a message was made");
        }
        assert_eq!(server.requests(), Vec::<String>::new());
    }

    #[test]
    fn a_game_without_mods_or_with_a_local_runtime_sends_nothing() {
        let server = Server::answering(NO_CONTENT);
        let game = Game::new();
        game.write("kiln/state/mods.json", br#"{"format":1,"mods":[]}"#);
        assert_eq!(game.ended(true, true, &server), Outcome::Nothing);
        let game = Game::new();
        game.write(
            "kiln/state/boot.json",
            br#"{"format":1,"kiln":"0.2.0-dev.33.27.local","pid":1,"written":"2026-01-01T00:00:00Z","side":"client","hooks":true,"profile":{"mode":"active"}}"#,
        );
        assert_eq!(game.ended(true, true, &server), Outcome::Nothing);
        let game = Game::new();
        std::fs::remove_file(game.0.path().join("kiln/state/boot.json")).unwrap();
        assert_eq!(game.ended(true, true, &server), Outcome::Nothing, "the game never booted Kiln");
        assert_eq!(server.requests(), Vec::<String>::new());
    }

    #[test]
    fn what_cannot_be_kept_is_not_sent() {
        let (game, server) = (Game::new(), Server::answering(NO_CONTENT));
        // the copy's place is a folder
        std::fs::create_dir_all(game.kept()).unwrap();
        assert_eq!(game.ended(true, true, &server), Outcome::NotKept);
        assert_eq!(server.requests(), Vec::<String>::new());
    }

    #[test]
    fn a_refusal_or_a_redirect_is_one_request_and_no_other() {
        let other = Server::answering(NO_CONTENT);
        // the redirect's target is told in the answer; nobody may go there
        let moved: &'static str = Box::leak(
            format!("HTTP/1.1 307 Temporary Redirect\r\nLocation: https://127.0.0.1:{}/kiln/usage/beta\r\nConnection: close\r\n\r\n", other.port).into_boxed_str(),
        );
        for (answer, want) in [
            ("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n", Outcome::Answered(400)),
            ("HTTP/1.1 429 Too Many Requests\r\nRetry-After: 1\r\nConnection: close\r\n\r\n", Outcome::Answered(429)),
            ("HTTP/1.1 500 Internal Server Error\r\nConnection: close\r\n\r\n", Outcome::Answered(500)),
            (moved, Outcome::NoAnswer),
        ] {
            let (game, server) = (Game::new(), Server::answering(answer));
            assert_eq!(game.ended(true, true, &server), want);
            assert_eq!(server.requests().len(), 1, "{want:?}: sent again");
        }
        assert_eq!(other.requests(), Vec::<String>::new(), "a redirect was followed");
    }

    #[test]
    fn only_a_game_this_launcher_started_and_saw_end_and_once() {
        let t0 = SystemTime::now();
        let at = |s: u64| t0 + Duration::from_secs(s);
        let mut s = Sessions::default();
        s.seen("a", at(1));
        assert_eq!(s.ended("a"), None, "started without the launcher");
        s.asked("a", at(10));
        assert_eq!(s.ended("a"), None, "not seen running yet");
        s.seen("b", at(11));
        assert_eq!(s.ended("b"), None, "another game");
        s.seen("a", at(70));
        s.asked("a", at(80));
        assert_eq!(s.ended("a"), Some(at(10)), "a second Play while it runs keeps the first start");
        assert_eq!(s.ended("a"), None, "one message a game");
        s.seen("a", at(100));
        assert_eq!(s.ended("a"), None, "the next game was not started here");
        // Steam never started it, and hours later the player did, without the launcher
        s.asked("a", at(200));
        s.seen("a", at(200) + START_WINDOW + Duration::from_secs(1));
        assert_eq!(s.ended("a"), None);
    }

    #[test]
    fn one_log_line_without_the_address_where_there_is_something_to_say() {
        for o in [Outcome::Sent, Outcome::Answered(400), Outcome::NoAnswer, Outcome::TooLong, Outcome::NotKept, Outcome::NotReleased] {
            let l = o.line().unwrap_or_else(|| panic!("{o:?}: no line"));
            assert!(l.starts_with("usage counts") && !l.contains('\n'), "{l}");
            assert!(!l.contains("http") && !l.contains("frostdev"), "{l}");
        }
        assert_eq!(Outcome::Off.line(), None);
        assert_eq!(Outcome::Nothing.line(), None);
    }
}
