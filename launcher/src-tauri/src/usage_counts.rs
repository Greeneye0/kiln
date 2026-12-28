//! Usage counts (Kiln 1.0): after a game this launcher started has ended, one `POST` to frostdev.io saying which of
//! Kiln's own hooks, game functions, registries, events and API areas are in the loaded mods' code, in how many of those
//! mods each (capped at 3), and how many other names of each kind there were (a number, never the name). What is in the
//! message is made by [`kiln_manage::usage_counts`]; here is when it is made, where it goes and what is kept of it. The
//! player's text is a promise: Kiln's privacy page, "Which Kiln features are used".
//!
//! - On by default, one switch (`usageCounts`). Off: nothing is made, read or sent, and the kept last message is deleted
//!   ([`keep_choice`]).
//! - Only after a game that came of a start of this launcher ([`Sessions`]): not for a dedicated server, not for a start
//!   without the launcher, not under KILN_LAUNCH_DRY_RUN (which starts nothing). Never while the game runs. Where it
//!   cannot be told, nothing is sent.
//! - Only from a build that is made to be published ([`released`]): any other build of release.sh, a build by hand and a
//!   test build send nothing.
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

/// The last message, exactly as it was sent, below the launcher's data folder.
pub const LAST_FILE: &str = "state/usage-counts-last.json";

/// Beside settings.json's `usageCounts: false`, below the data folder: there while the switch is off. An older launcher
/// drops a setting it does not know, and the copy from before a test build is older than the choice; neither may turn
/// this on again.
const OFF_FILE: &str = "state/usage-counts-off";

/// Steam starts a game the same way for this launcher and for its own Play button, so only the time tells whose start it
/// was: the game's process has to begin within this long of the launcher asking. Short on purpose. A Steam that takes
/// longer costs a count; a start Steam dropped, followed by the player's own, must not be counted.
const STEAM_WINDOW: Duration = Duration::from_secs(30);
/// How exact a process's start time is (Linux: whole seconds).
const SLACK: Duration = Duration::from_secs(2);

/// The variable a direct start hands the game's process on Linux, where a runner stands between the launcher and the
/// game: [`By::Direct`].
pub const MARK: &str = "KILN_LAUNCHER_START";

/// The address for `channel`.
pub fn url(channel: &str) -> String {
    URL.replace("{channel}", channel)
}

/// A number as a version writes it.
fn number(s: &str) -> bool {
    !s.is_empty() && s.len() <= 4 && s.bytes().all(|b| b.is_ascii_digit())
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

/// Whether this build may send: tools/release/release.sh bakes `marker` into a build that is made to be published
/// (`--to-publish`), and such a build has a release's version.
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

/// How a start of this launcher went out, and by what the game that came of it is told.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum By {
    /// Handed to Steam: by the time ([`STEAM_WINDOW`]).
    Steam,
    /// Started by the launcher itself: by the process it started (Windows), or by [`MARK`] in the environment of the
    /// process a runner started for it (Linux).
    Direct { pid: u32, mark: String },
}

/// A start of this launcher that went out.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Start {
    /// Just before Steam was asked, or the game started.
    pub asked: SystemTime,
    pub by: By,
    /// The play-once nonce of a start with another profile: the game's boot.json repeats it.
    pub nonce: Option<String>,
}

/// The game's process as the watcher found it.
pub struct Process<'a> {
    pub pid: u32,
    pub began: Option<SystemTime>,
    /// Whether [`MARK`] has this value in its environment.
    pub marked: &'a dyn Fn(&str) -> bool,
}

/// A game of this launcher's start, from its process's begin.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Played {
    pub pid: u32,
    pub began: SystemTime,
    pub nonce: Option<String>,
}

/// The starts this launcher made, until their game ended or was somebody else's. In memory only: a launcher closed
/// while the game runs knows nothing of it afterwards, and another launcher's window never does.
#[derive(Default)]
pub struct Sessions {
    asked: HashMap<String, Start>,
    played: HashMap<String, Played>,
}

impl Sessions {
    /// This launcher started the game `id` (or asked Steam to).
    pub fn asked(&mut self, id: &str, start: Start) {
        self.asked.insert(id.to_string(), start);
    }

    /// The game `id` was seen to start running. Whatever it is, the start that was asked is over.
    pub fn seen(&mut self, id: &str, process: &Process) {
        self.played.remove(id);
        let Some(start) = self.asked.remove(id) else { return };
        let Some(began) = process.began else { return };
        let ours = began + SLACK >= start.asked
            && match &start.by {
                By::Steam => began <= start.asked + STEAM_WINDOW,
                By::Direct { pid, mark } => if cfg!(windows) { process.pid == *pid } else { (process.marked)(mark) },
            };
        if ours {
            self.played.insert(id.to_string(), Played { pid: process.pid, began, nonce: start.nonce });
        }
    }

    /// The game `id`, last seen as process `pid`, ended: what this launcher knows of it if the start was its own.
    /// Answers once.
    pub fn ended(&mut self, id: &str, pid: u32) -> Option<Played> {
        self.played.remove(id).filter(|p| p.pid == pid)
    }

    /// Another process of the game `id` took the place of the one seen (it was started again within a moment): that one is
    /// not this launcher's start, and the state files are no longer the first one's.
    pub fn replaced(&mut self, id: &str) {
        self.asked.remove(id);
        self.played.remove(id);
    }
}

/// The last message kept in the data folder `data`, for Settings to show.
pub fn last(data: &Path) -> Option<String> {
    std::fs::read_to_string(data.join(LAST_FILE)).ok()
}

/// Whether the switch was turned off in the data folder `data`, whatever settings.json says ([`OFF_FILE`]).
pub fn turned_off(data: &Path) -> bool {
    data.join(OFF_FILE).exists()
}

/// A settings save (under `state::settings_write`, before the file is written): a settings file that is there and cannot
/// be read (`readable` false) may have said "off", so such a save never turns the counts on. Off also takes the kept
/// message away.
pub fn keep_choice(data: &Path, settings: &mut crate::commands::app::LauncherSettings, readable: bool) -> Result<(), kiln_manage::Error> {
    settings.usage_counts &= readable;
    let gone = |file: &str| match std::fs::remove_file(data.join(file)) {
        Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(kiln_manage::Error::from(e)),
        _ => Ok(()),
    };
    if settings.usage_counts {
        return gone(OFF_FILE);
    }
    std::fs::create_dir_all(data.join("state"))?;
    kiln_manage::util::write_atomic(&data.join(OFF_FILE), b"")?;
    gone(LAST_FILE)
}

/// One game that ended, and what the launcher knows about it.
pub struct Ended<'a> {
    /// [`released`], for this build.
    pub released: bool,
    /// The `usageCounts` setting as it is at the moment of the call.
    pub on: &'a dyn Fn() -> bool,
    pub game_dir: &'a Path,
    /// A path as the game wrote it (mods.json) as a host path.
    pub to_host: &'a dyn Fn(&str) -> Option<PathBuf>,
    /// The game's process, and when it was gone: the state files of this game were written in between.
    pub played: Played,
    pub gone: SystemTime,
    /// The data folder now, where the last message is kept; None when it is not this launcher's to write.
    pub data: &'a dyn Fn() -> Option<PathBuf>,
    pub channel: &'a str,
}

/// What came of one ended game.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Outcome {
    Off,
    NotReleased,
    /// No mod was loaded, or the game left nothing to read that is surely its own, or its Kiln is no release's.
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

/// Makes the message, or says why there is none.
fn make(ended: &Ended) -> Result<Vec<u8>, Outcome> {
    // off means nothing is read or made either
    if !(ended.on)() {
        return Err(Outcome::Off);
    }
    if !ended.released {
        return Err(Outcome::NotReleased);
    }
    let fresh = counts::written_between(ended.played.began, ended.gone);
    // the Kiln that ran: this game's boot.json, and the installed runtime's stamp for a test build's number
    if !fresh(&ended.game_dir.join(kiln_manage::paths::game::BOOT_JSON)) {
        return Err(Outcome::Nothing);
    }
    let boot = kiln_manage::state::read_boot(ended.game_dir).ok().flatten().ok_or(Outcome::Nothing)?;
    // of this very start: a client's, the process seen (under Wine the file has the game's own number for it), and with
    // the nonce it was started with
    let nonce = boot.play_once.as_ref().and_then(|p| p.nonce.as_deref());
    if boot.side != kiln_manage::manifest::RunSide::Client
        || (cfg!(windows) && boot.pid != ended.played.pid)
        || ended.played.nonce.as_deref().is_some_and(|n| nonce != Some(n))
    {
        return Err(Outcome::Nothing);
    }
    let installed = kiln_manage::install::read_receipt(ended.game_dir).ok().flatten().map(|r| r.runtime.version);
    let kiln = kiln_version(&boot.kiln, installed.as_deref()).ok_or(Outcome::Nothing)?;
    let names = counts::Names::parse(NAMES).map_err(|_| Outcome::Nothing)?;
    let session = counts::Session { game_dir: ended.game_dir, to_host: ended.to_host, fresh: &fresh };
    let used = counts::summarize(&names, &session).ok_or(Outcome::Nothing)?;
    counts::message(&kiln, &used).ok_or(Outcome::TooLong)
}

/// Keeps `body` as the last message, unless the switch was turned off since (its save deletes the kept one under the same
/// lock, so none comes back after it).
fn keep(ended: &Ended, body: &[u8]) -> Result<(), Outcome> {
    let _settings = crate::state::settings_write();
    if !(ended.on)() {
        return Err(Outcome::Off);
    }
    let file = (ended.data)().ok_or(Outcome::NotKept)?.join(LAST_FILE);
    file.parent().map_or(Ok(()), std::fs::create_dir_all).map_err(|_| Outcome::NotKept)?;
    kiln_manage::util::write_atomic(&file, body).map_err(|_| Outcome::NotKept)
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
    let kept = make(ended).and_then(|body| {
        // the data folder is written here: a move of it waits (not for the reading before)
        let _writing = crate::state::writing();
        keep(ended, &body).map(|()| body)
    });
    match kept {
        Ok(body) => send(transport().as_ref(), &url(ended.channel), body),
        Err(outcome) => outcome,
    }
}

static SESSIONS: std::sync::LazyLock<std::sync::Mutex<Sessions>> = std::sync::LazyLock::new(Default::default);

fn sessions() -> std::sync::MutexGuard<'static, Sessions> {
    SESSIONS.lock().unwrap_or_else(|e| e.into_inner())
}

/// This launcher started `game_id` with its mods (commands/launch.rs `start_game`, once the start went out).
pub fn asked(game_id: &str, start: Start) {
    sessions().asked(game_id, start);
}

/// The watcher saw `game_id` start running as `pid`.
pub fn seen(game_id: &str, pid: u32) {
    let marked = |mark: &str| kiln_manage::proc::has_env(pid, MARK, mark);
    sessions().seen(game_id, &Process { pid, began: kiln_manage::proc::start_time(pid), marked: &marked });
}

/// The watcher saw another process of `game_id` in the place of the one before.
pub fn replaced(game_id: &str) {
    sessions().replaced(game_id);
}

/// The watcher saw `game`, last running as `pid`, end: the summary and the one request, in their own thread.
pub fn ended(game: &GameInstall, pid: u32) {
    let Some(played) = sessions().ended(&game.id, pid) else { return };
    let (game, gone) = (game.clone(), SystemTime::now());
    let _ = std::thread::Builder::new().name("kiln-usage-counts".into()).spawn(move || {
        let to_host = |path: &str| kiln_manage::winpath::to_host(path, &game).ok();
        let outcome = after_game(
            &Ended {
                released: this_build_is_released(),
                // settings that cannot be read say nothing about the player's choice: send nothing then
                on: &|| crate::state::read_settings().is_ok_and(|s| s.usage_counts),
                game_dir: &game.path,
                to_host: &to_host,
                played,
                gone,
                data: &|| crate::state::dirs().ok().map(|d| d.root.clone()),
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
                &[("Kiln.Api", "Kiln.PlayerJoinedEvent"), ("Kiln.Api", "Kiln.ZzOwnEvent"), ("Kiln.Sigs", "Kiln.Sigs.Items.AttrFind"), ("Kiln.Sigs", "Kiln.Sigs.Items.ZzOwn")],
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

        fn data(&self) -> PathBuf {
            self.0.path().join("data")
        }

        fn kept(&self) -> PathBuf {
            self.data().join(LAST_FILE)
        }

        /// The work after a game that ran just now, against `server`.
        fn ended(&self, released: bool, on: bool, server: &Server) -> Outcome {
            self.ended_as(released, &|| on, None, server)
        }

        fn ended_as(&self, released: bool, on: &dyn Fn() -> bool, nonce: Option<&str>, server: &Server) -> Outcome {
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
                    // (boot.json's own number for the process)
                    played: Played { pid: 1, began: now - Duration::from_secs(60), nonce: nonce.map(str::to_string) },
                    gone: now,
                    data: &|| Some(self.data()),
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
        for v in ["0.2.0-dev", "1.0.1-dev", "0.2.0-dev.33.27.local", "1.0.0.local", "1.0.0-beta.1", "1.0.0+x", "1.0", "", "1.0.0-dev.", "1.0.0-dev.1.2.3", "1.0.76561198"] {
            assert!(!released(Some("1"), v), "{v:?}");
        }
        assert!(!this_build_is_released(), "a test build never sends");
    }

    #[test]
    fn release_sh_marks_only_a_build_that_may_be_published() {
        let sh = std::fs::read_to_string(Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../tools/release/release.sh")).unwrap();
        assert!(sh.contains("\nunset KILN_LAUNCHER_RELEASED\n"), "never inherited from the caller");
        assert!(sh.contains("\nif ((to_publish)); then export KILN_LAUNCHER_RELEASED=1; fi\n"), "only with --to-publish");
        assert!(sh.contains("--env KILN_LAUNCHER_RELEASED "), "the Linux build container gets it");
        assert_eq!(sh.matches("KILN_LAUNCHER_RELEASED=").count(), 1, "set in one place");

        let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../..");
        let engine = std::fs::read_to_string(root.join("tools/pipe/release.py")).unwrap();
        assert!(engine.contains(r#""KILN_LAUNCHER_RELEASED": "1" if publishing else None"#));
        assert!(engine.contains(r#"publishing != d["version"] or d["test_keys"]"#));
        let steps = std::fs::read_to_string(root.join("pipeline/steps.toml")).unwrap();
        for step in ["rust-linux", "rust-windows", "rust-stamped-linux", "rust-stamped-windows"] {
            let block = steps.split(&format!("[step.{step}]")).nth(1).unwrap().split("\n[").next().unwrap();
            assert!(block.contains("KILN_LAUNCHER_RELEASED"), "{step}");
        }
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
        assert_eq!(
            body,
            r#"{"v":1,"kiln":"1.0.0+beta.2","used":{"api":{"Kiln.Api":1,"Kiln.Sigs":1},"events":{"Kiln.PlayerJoinedEvent":1},"hooks":{"items/AttrFind":1}},"other":{"events":1,"hooks":1}}"#
        );
        for secret in SECRETS {
            assert!(!request.to_lowercase().contains(secret), "{secret} is in {request}");
        }
        assert_eq!(last(&game.data()).as_deref(), Some(body), "what Settings shows is what went out");
    }

    #[test]
    fn nothing_is_made_or_sent_when_switched_off_or_by_a_build_never_released() {
        let (game, server) = (Game::new(), Server::answering(NO_CONTENT));
        for (released, on, want) in [(true, false, Outcome::Off), (false, true, Outcome::NotReleased), (false, false, Outcome::Off)] {
            assert_eq!(game.ended(released, on, &server), want);
            assert_eq!(last(&game.data()), None, "{want:?}: a message was made");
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
    fn a_boot_that_is_not_this_starts_sends_nothing() {
        let server = Server::answering(NO_CONTENT);
        let boot = |side: &str, nonce: &str| {
            format!(r#"{{"format":1,"kiln":"1.0.0","pid":1,"written":"2026-01-01T00:00:00Z","side":"{side}","hooks":true,"profile":{{"mode":"once"}},"playOnce":{{"mode":"profile","nonce":"{nonce}"}}}}"#)
        };
        let game = Game::new();
        game.write("kiln/state/boot.json", boot("client", "aa").as_bytes());
        assert_eq!(game.ended_as(true, &|| true, Some("bb"), &server), Outcome::Nothing, "another start's profile");
        game.write("kiln/state/boot.json", boot("server", "aa").as_bytes());
        assert_eq!(game.ended_as(true, &|| true, Some("aa"), &server), Outcome::Nothing, "a dedicated server");
        assert_eq!(server.requests(), Vec::<String>::new());
        game.write("kiln/state/boot.json", boot("client", "aa").as_bytes());
        assert_eq!(game.ended_as(true, &|| true, Some("aa"), &server), Outcome::Sent);
    }

    #[test]
    fn a_switch_turned_off_while_the_message_is_made_keeps_and_sends_nothing() {
        let (game, server) = (Game::new(), Server::answering(NO_CONTENT));
        let asked = std::cell::Cell::new(0);
        let on = || asked.replace(asked.get() + 1) == 0;
        assert_eq!(game.ended_as(true, &on, None, &server), Outcome::Off);
        assert_eq!((last(&game.data()), server.requests().len()), (None, 0));
    }

    #[test]
    fn turning_it_off_deletes_the_last_message_and_outlives_what_drops_the_setting() {
        let (game, server) = (Game::new(), Server::answering(NO_CONTENT));
        assert_eq!(game.ended(true, true, &server), Outcome::Sent);
        let data = game.data();
        assert!(last(&data).is_some() && !turned_off(&data));
        let mut s = crate::commands::app::LauncherSettings { usage_counts: false, ..Default::default() };
        keep_choice(&data, &mut s, true).unwrap();
        assert!(last(&data).is_none() && turned_off(&data) && !s.usage_counts);
        // a file that lost the setting (an older launcher's save, a copy put back) reads as off
        let old: crate::commands::app::LauncherSettings = serde_json::from_str("{}").unwrap();
        assert!(old.usage_counts && !crate::state::with_choices(&data, old).usage_counts);
        // the player turns it on again
        s.usage_counts = true;
        keep_choice(&data, &mut s, true).unwrap();
        assert!(s.usage_counts && !turned_off(&data));
        // a save over a settings file that cannot be read: it may have said "off"
        keep_choice(&data, &mut s, false).unwrap();
        assert!(!s.usage_counts && turned_off(&data));
    }

    fn process(pid: u32, began: SystemTime, marked: &dyn Fn(&str) -> bool) -> Process<'_> {
        Process { pid, began: Some(began), marked }
    }

    #[test]
    fn only_a_game_this_launcher_started_and_saw_end_and_once() {
        let t0 = SystemTime::now();
        let at = |s: u64| t0 + Duration::from_secs(s);
        let steam = |asked: u64| Start { asked: at(asked), by: By::Steam, nonce: None };
        let no = |_: &str| false;
        let mut s = Sessions::default();
        s.seen("a", &process(1, at(1), &no));
        assert_eq!(s.ended("a", 1), None, "started without the launcher");
        s.asked("a", steam(10));
        assert_eq!(s.ended("a", 1), None, "not seen running yet");
        s.seen("b", &process(2, at(11), &no));
        assert_eq!(s.ended("b", 2), None, "another game, at the same time");
        s.seen("a", &process(3, at(25), &no));
        assert_eq!(s.ended("a", 3), Some(Played { pid: 3, began: at(25), nonce: None }));
        assert_eq!(s.ended("a", 3), None, "one message a game");
        s.seen("a", &process(4, at(30), &no));
        assert_eq!(s.ended("a", 4), None, "the next game was not started here");
    }

    /// Steam never started the launcher's game and the player starts it from Steam: longer than the window after, it is
    /// known to be theirs.
    #[test]
    fn a_start_that_never_began_is_not_taken_for_the_players_own() {
        let t0 = SystemTime::now();
        let at = |s: u64| t0 + Duration::from_secs(s);
        let no = |_: &str| false;
        for (began, ours) in [(8, false), (9, true), (40, true), (41, false), (600, false)] {
            let mut s = Sessions::default();
            s.asked("a", Start { asked: at(10), by: By::Steam, nonce: None });
            // (whole seconds: SLACK before, none after)
            s.seen("a", &process(1, at(began) - Duration::from_millis(1), &no));
            assert_eq!(s.ended("a", 1).is_some(), ours, "{began}");
        }
        // and it stays theirs: the start that was asked is over once a game was seen
        let mut s = Sessions::default();
        s.asked("a", Start { asked: at(10), by: By::Steam, nonce: None });
        s.seen("a", &process(1, at(100), &no));
        s.seen("a", &process(2, at(12), &no));
        assert_eq!(s.ended("a", 2), None);
        // a process whose start cannot be told
        s.asked("a", Start { asked: at(10), by: By::Steam, nonce: None });
        s.seen("a", &Process { pid: 1, began: None, marked: &no });
        assert_eq!(s.ended("a", 1), None);
    }

    #[test]
    fn a_direct_start_is_told_by_its_process() {
        let t0 = SystemTime::now();
        let start = || Start { asked: t0, by: By::Direct { pid: 7, mark: "m1".into() }, nonce: None };
        let run = |pid: u32, mark: &'static str| {
            let mut s = Sessions::default();
            s.asked("a", start());
            s.seen("a", &process(pid, t0 + Duration::from_secs(120), &|m| m == mark));
            s.ended("a", pid).is_some()
        };
        // Windows: the process itself; Linux: what the runner's child carries
        assert!(run(7, "m1"));
        assert!(!run(8, "m2"), "the player's own start of the same copy");
        assert_eq!(run(7, "m2"), cfg!(windows));
    }

    #[test]
    fn a_game_that_was_started_again_in_a_moment_is_not_the_launchers() {
        let t0 = SystemTime::now();
        let no = |_: &str| false;
        let mut s = Sessions::default();
        s.asked("a", Start { asked: t0, by: By::Steam, nonce: None });
        s.seen("a", &process(1, t0, &no));
        s.replaced("a");
        assert_eq!((s.ended("a", 1), s.ended("a", 2)), (None, None));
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
