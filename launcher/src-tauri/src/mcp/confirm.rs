//! The confirm popup: a destructive tool (and a package not built on this PC, and a server-mod change that needs the
//! player's yes) runs only after the player clicks Yes in the launcher. [`ask`] sends `kiln://mcp-confirm` with the
//! question to the page and waits for `mcp_confirm_answer`; no answer within the time (the player is away, the page is
//! closed) is No. Every answer goes into launcher.log. `mcp_status` lists the questions still open, for a page that was
//! reloaded while one waited.
//!
//! A question is a [`Question`]: a key and named values for its title, and lines (each a key and values) for what it
//! touches. The page says them in the player's language (`mcpConfirm.title.<key>`, `mcpConfirm.line.<key>` in the
//! locales); the English of [`EN`] is the same text, for launcher.log and a page without the key.

use super::host::Host;
use kiln_manage::Error;
use serde::Serialize;
use std::collections::{BTreeMap, HashMap};
use std::sync::Mutex;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::Duration;
use tokio::sync::oneshot;
use tokio_util::sync::CancellationToken;

/// The event: `{state: "ask", ...Ask}` to show a question, `{state: "gone", id}` when it is no longer open.
pub const EVENT: &str = "kiln://mcp-confirm";
/// How long a question waits for the player.
pub const TIMEOUT: Duration = Duration::from_secs(120);

static TIMEOUT_MS: AtomicU64 = AtomicU64::new(120_000);

/// How long a question waits now ([`TIMEOUT`] unless a test shortened it).
pub fn timeout() -> Duration {
    Duration::from_millis(TIMEOUT_MS.load(Ordering::Relaxed))
}

/// Tests: how long the next questions wait (no answer within it is No). The launcher never calls it.
#[doc(hidden)]
pub fn set_timeout_for_tests(d: Duration) {
    TIMEOUT_MS.store(d.as_millis().clamp(1, u128::from(u64::MAX)) as u64, Ordering::Relaxed);
}

/// One line of a question: a key (`mcpConfirm.line.<key>`) and its values.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct Line {
    pub key: String,
    pub args: BTreeMap<String, String>,
}

/// One question for the player.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Ask {
    pub id: String,
    /// The tool that asks (`server_remove`).
    pub tool: String,
    /// What will happen, in one sentence, in English ("Remove the server Lab from the launcher?").
    pub title: String,
    /// What it touches, one line each, in English.
    pub details: Vec<String>,
    pub timeout_s: u64,
    /// The title's key (`mcpConfirm.title.<key>`) and values: what the page says in the player's language.
    pub key: String,
    pub args: BTreeMap<String, String>,
    /// The detail lines as keys and values.
    pub lines: Vec<Line>,
    /// When the question stops waiting (Unix milliseconds): the page's countdown, also after a reload.
    pub expires_at: u64,
}

/// What a tool asks: built with [`Question::new`] and [`Question::line`].
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Question {
    pub key: String,
    pub args: BTreeMap<String, String>,
    pub lines: Vec<Line>,
    /// What the tool's run needs of what the player was shown (library_remove: the users the popup named), handed to
    /// it after the Yes ([`super::tools::SHOWN`]); never sent to the page.
    pub keep: serde_json::Value,
}

/// A value as the popup shows it: one line (control characters out), no direction marks or overrides (a file or server
/// name cannot turn the rest of the line around: `mod<U+202E>nlik.exe` showing as `modexe.kiln`), at most 300 characters.
pub fn clean(v: &str) -> String {
    let bidi = |c: char| matches!(c, '\u{061C}' | '\u{200E}' | '\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}');
    let s: String = v.chars().filter(|c| !bidi(*c)).map(|c| if c.is_control() { ' ' } else { c }).collect();
    let s = s.trim();
    if s.chars().count() > 300 { format!("{}…", s.chars().take(299).collect::<String>()) } else { s.to_string() }
}

fn args_of(args: &[(&str, &str)]) -> BTreeMap<String, String> {
    args.iter().map(|(k, v)| (k.to_string(), clean(v))).collect()
}

impl Question {
    pub fn new(key: &str, args: &[(&str, &str)]) -> Question {
        Question { key: key.to_string(), args: args_of(args), lines: Vec::new(), keep: serde_json::Value::Null }
    }

    /// What the run gets of this question ([`Question::keep`]).
    pub fn keep(mut self, v: serde_json::Value) -> Question {
        self.keep = v;
        self
    }

    /// Adds a line.
    pub fn line(mut self, key: &str, args: &[(&str, &str)]) -> Question {
        self.lines.push(Line { key: key.to_string(), args: args_of(args) });
        self
    }

    /// Adds a line when `on`.
    pub fn line_if(self, on: bool, key: &str, args: &[(&str, &str)]) -> Question {
        if on { self.line(key, args) } else { self }
    }

    /// The title in English.
    pub fn title(&self) -> String {
        english(&format!("title.{}", self.key), &self.args)
    }

    /// The lines in English.
    pub fn details(&self) -> Vec<String> {
        self.lines.iter().map(|l| english(&format!("line.{}", l.key), &l.args)).collect()
    }
}

/// The English of every question and line (the same text as `mcpConfirm` in launcher/src/i18n/en.json; the tests
/// check the two match). `{name}`-style values; a `{count}` line has one form here (the locales have the plural forms).
pub const EN: &[(&str, &str)] = &[
    ("title.generic", "Let your AI assistant run {tool}?"),
    ("title.library_add", "Add what your AI assistant picked to the Library and the game's profile?"),
    ("title.package_install_mod", "Install the mod package {file}?"),
    ("title.package_install_pack", "Install the pack {name} {version}?"),
    ("title.server_mods_consent", "Change the mods on the server {server}?"),
    ("title.server_remove", "Remove the server {server} from the launcher?"),
    ("title.server_remove_files", "Remove the server {server} and delete its folder?"),
    ("title.server_backup_restore", "Restore the backup {backup} on the server {server}?"),
    ("title.saves_restore", "Restore the save backup from {when}?"),
    ("title.saves_delete", "Delete the save backup from {when}?"),
    ("title.profile_delete", "Delete the profile {profile}?"),
    ("title.library_remove", "Remove {name} {version} from the Library?"),
    ("title.pack_uninstall", "Uninstall the pack {profile}?"),
    ("title.server_mods_remove", "Remove mods from the server {server}?"),
    ("title.doctor_repair_eml", "Restore one game file after the update?"),
    ("title.doctor_steam_verify", "Ask Steam to check the game's files?"),
    ("title.doctor_set_aside", "Set {loader}'s own loader aside?"),
    ("title.doctor_chain_off", "Switch off chain-load lines to missing files?"),
    ("title.doctor_compat_layers", "Clear Windows compatibility settings for this account?"),
    ("title.doctor_undo", "Undo Kiln Doctor's repair from {when}?"),
    ("line.game", "Game: {path}"),
    ("line.from", "From: {path}"),
    ("line.folder", "Folder: {path}"),
    ("line.notBuiltHere", "It was not built on this PC: it may run code from other people."),
    ("line.code", "Has code: {names}"),
    ("line.mods", "Mods: {names}"),
    ("line.keepsFiles", "Its folder and the world in it stay on disk."),
    ("line.deletesFiles", "Its folder is deleted, with the world and everything else in it."),
    ("line.serverWorld", "The server's current world is replaced by the backup's."),
    ("line.saves", "The game's current saves are replaced by the backup's."),
    ("line.note", "Note: {note}"),
    ("line.gone", "It can't be undone."),
    ("line.profileMods", "Its list of mods goes; the mods stay in the Library."),
    ("line.usedBy", "Used by: {users}"),
    ("line.settings", "Its settings go too (a copy is kept in the launcher's backups)."),
    ("line.packProfile", "The pack's profile and its own files go; mods other profiles use stay in the Library."),
    ("line.serverMods", "Removed: {names}"),
    ("line.backedUp", "They go into the launcher's backups: Undo on the server's Mods page puts them back."),
    ("line.byHand", "Also mods someone put on the server by hand."),
    ("line.skillCosts", "Players whose talent trees rely on a removed mod's cheaper skills will have their whole tree reset by the game when they next join."),
    ("line.changesCharacters", "It adds mods that change characters when players join."),
    ("line.replaceByHand", "It replaces mods someone put on the server by hand (they go into the launcher's backups)."),
    ("line.doctorRestoreEml", "Kiln keeps {file} in Doctor's backups, restores it from {backupFile} and checks both game files against Steam again."),
    ("line.doctorSteam", "Steam checks the game's files and downloads the ones that differ. Kiln records the request. Only Steam changes game data."),
    ("line.doctorMove", "Moves {file} into Kiln Doctor's backups."),
    ("line.doctorSwitchOff", "Switches off the line {line} in kiln/chain.ini."),
    ("line.doctorOnlyThere", "These mods stop running until you add them in the Library: {names}"),
    ("line.doctorUndo", "Undo on the Doctor page puts it back."),
    ("line.doctorPutBack", "Puts {file} back in the game folder."),
    ("line.doctorChainBack", "Switches {line} back on in kiln/chain.ini."),
    ("line.doctorRegChange", "Changes {name} in HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers from {from} to {to}."),
    ("line.doctorRegRemove", "Removes {name} ({value}) from HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers."),
    ("line.doctorRegPutBack", "Puts back {name} in HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers: {value}."),
];

/// `key` in English with its values; the key itself when the table has none.
pub fn english(key: &str, args: &BTreeMap<String, String>) -> String {
    let template = EN.iter().find(|(k, _)| *k == key).map(|(_, v)| *v).unwrap_or(key);
    let mut out = template.to_string();
    for (k, v) in args {
        out = out.replace(&format!("{{{k}}}"), v);
    }
    out
}

/// What became of a question.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Answer {
    Yes,
    No,
    /// Nobody answered in time.
    TimedOut,
    /// Not asked: [`MAX_OPEN`] questions wait for the player already.
    Busy,
    /// The call that asked ended first (the client went away, the server stopped): the question went with it.
    Gone,
}

/// At most this many questions wait for the player at once; one more is refused unasked ([`Answer::Busy`]), so an agent
/// cannot pile up questions until a Yes slips through.
pub const MAX_OPEN: usize = 3;

type Waiting = HashMap<String, (u64, Ask, oneshot::Sender<bool>)>;
static PENDING: Mutex<Option<Waiting>> = Mutex::new(None);
static SEQ: AtomicU64 = AtomicU64::new(0);

fn pending_map<R>(f: impl FnOnce(&mut Waiting) -> R) -> R {
    let mut g = PENDING.lock().unwrap_or_else(|e| e.into_inner());
    f(g.get_or_insert_with(HashMap::new))
}

fn now_ms() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_millis() as u64).unwrap_or(0)
}

/// Asks the player and waits for the answer (at most `timeout`).
pub async fn ask(host: &dyn Host, tool: &str, q: &Question, timeout: Duration) -> Answer {
    ask_until(host, tool, q, timeout, &CancellationToken::new()).await
}

/// [`ask`] for a call that may end first (`cancel`: rmcp's token of the request): the question goes then, from the open
/// list and from the page, and the answer is [`Answer::Gone`].
pub async fn ask_until(host: &dyn Host, tool: &str, q: &Question, timeout: Duration, cancel: &CancellationToken) -> Answer {
    let id = match kiln_manage::util::random_bytes::<8>() {
        Ok(b) => format!("ask-{}", kiln_manage::hash::hex(&b)),
        Err(_) => return Answer::No,
    };
    let title = q.title();
    let ask = Ask {
        id: id.clone(),
        tool: tool.to_string(),
        title: title.clone(),
        details: q.details(),
        timeout_s: timeout.as_secs().max(1),
        key: q.key.clone(),
        args: q.args.clone(),
        lines: q.lines.clone(),
        expires_at: now_ms() + timeout.as_millis() as u64,
    };
    let (tx, rx) = oneshot::channel();
    let seq = SEQ.fetch_add(1, Ordering::Relaxed);
    let open = pending_map(|m| {
        if m.len() >= MAX_OPEN {
            return false;
        }
        m.insert(id.clone(), (seq, ask.clone(), tx));
        true
    });
    if !open {
        super::audit::event(&format!("{tool}: not asked \"{title}\": {MAX_OPEN} questions wait for the player already (refused)"));
        return Answer::Busy;
    }
    // the call can end before an answer (the client went away, rmcp cancelled the handler): the question goes with it,
    // from the open list and from the page
    let mut open = Open { host, id: &id, tool, done: false };
    let mut shown = serde_json::to_value(&ask).unwrap_or_default();
    shown["state"] = "ask".into();
    host.emit(EVENT, shown);
    let answer = tokio::select! {
        r = tokio::time::timeout(timeout, rx) => match r {
            Ok(Ok(true)) => Answer::Yes,
            Ok(Ok(false)) => Answer::No,
            Ok(Err(_)) | Err(_) => Answer::TimedOut,
        },
        _ = cancel.cancelled() => Answer::Gone,
    };
    open.close();
    super::audit::event(&format!("{tool}: the player was asked \"{title}\": {}", match answer {
        Answer::Yes => "yes",
        Answer::No => "no",
        Answer::TimedOut | Answer::Busy => "no answer (refused)",
        Answer::Gone => "the call ended before the player answered (refused)",
    }));
    answer
}

/// An open question: closed (out of the open list, `gone` to the page) when it was answered or timed out, and also when
/// the call that asked it ends first.
struct Open<'a> {
    host: &'a dyn Host,
    id: &'a str,
    tool: &'a str,
    done: bool,
}

impl Open<'_> {
    fn close(&mut self) {
        if !self.done {
            self.done = true;
            pending_map(|m| m.remove(self.id));
            self.host.emit(EVENT, serde_json::json!({"state": "gone", "id": self.id}));
        }
    }
}

impl Drop for Open<'_> {
    fn drop(&mut self) {
        if !self.done {
            self.close();
            super::audit::event(&format!("{}: the call ended before the player answered: the question is gone (refused)", self.tool));
        }
    }
}

/// The player's click (`mcp_confirm_answer`).
pub fn answer(id: &str, yes: bool) -> Result<(), Error> {
    match pending_map(|m| m.remove(id)) {
        Some((_, _, tx)) => {
            let _ = tx.send(yes);
            Ok(())
        }
        None => Err(Error::not_found("That question is no longer open.")),
    }
}

/// The questions waiting now, oldest first.
pub fn pending() -> Vec<Ask> {
    let mut v: Vec<(u64, Ask)> = pending_map(|m| m.values().map(|(n, a, _)| (*n, a.clone())).collect());
    v.sort_by_key(|(n, _)| *n);
    v.into_iter().map(|(_, a)| a).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_value_cannot_turn_the_popups_line_around() {
        // a right-to-left override would show "mod\u{202E}nlik.exe" as "modexe.kiln"
        assert_eq!(clean("mod\u{202E}nlik.exe"), "modnlik.exe");
        assert_eq!(clean("a\u{2066}b\u{2069}\u{200F}\nc"), "ab c");
        let q = Question::new("library_add", &[]).line("from", &[("path", "C:\\mods\\\u{202E}nlik.exe")]);
        assert_eq!(q.details(), ["From: C:\\mods\\nlik.exe"]);
        assert_eq!(clean(&"x".repeat(400)).chars().count(), 300);
    }
}
