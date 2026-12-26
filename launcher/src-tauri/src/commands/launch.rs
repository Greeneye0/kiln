//! Tauri commands: launch. Names and arguments: docs/kiln/launcher/contracts.md section 9.
//! The launch flow is kiln_manage::launch::play (play-once/once files, save backup, steam:// URI); the watcher
//! (crate::watch) reports started/boot/mods/native/stopped as `kiln://game`.

use crate::state::{blocking, dirs};
use kiln_manage::Error;
use kiln_manage::launch::{LaunchRequest, LaunchResult};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use tauri::AppHandle;

/// `launch_state`: the game's state files, read together (launcher-only type).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BootState {
    pub boot: Option<kiln_manage::state::BootJson>,
    /// Current run only; absent for older runtimes or unreadable/mismatched files (since 0.2.0-dev.32.15).
    #[serde(default)]
    pub capabilities: Option<kiln_manage::state::CapabilitiesJson>,
    pub stopped_start: Option<kiln_manage::stopped_start::StoppedStart>,
    pub mods: Option<kiln_manage::state::ModsJson>,
    pub native: Option<kiln_manage::state::NativeJson>,
    /// boot.json is not from the game process that runs now (`launch::boot_is_current`).
    pub stale: bool,
    /// The error lines kiln.log has for the run that wrote boot.json (errors after the boot: service ticks, mods,
    /// the menu). None when kiln.log is from another run or missing.
    #[serde(default)]
    pub log: Option<LogErrors>,
    /// The mods and DLLs that failed in the run that wrote boot.json, each with its cause for the player
    /// (`kiln_manage::start_failures`: the support report's "failed at the last start" finding reads the same files).
    #[serde(default)]
    pub failed: Vec<kiln_manage::start_failures::StartFailure>,
    /// Windows: running client started with `PreferSystem32Images` and did not load Kiln (kiln#241).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub prefer_system32: Option<kiln_manage::launch::PreferSystem32>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LogErrors {
    /// `[E ...]` lines since the start (`counted_error`: an older runtime's slow-writer line is not one).
    pub errors: u32,
    /// The first few, as written (trimmed to 300 characters).
    pub first: Vec<String>,
    /// (0.2.0-dev.33.15, kiln#344) The same lines by what they say ([`group_key`]: `threw (1x)` and `threw (2x)` are one
    /// group), in the order each first appeared; at most [`MAX_GROUPS`]. The counts and `ungrouped` add up to `errors`.
    #[serde(default)]
    pub groups: Vec<LogGroup>,
    /// Error lines past the [`MAX_GROUPS`]th distinct one, in no group.
    #[serde(default)]
    pub ungrouped: u32,
}

/// One kind of error line of kiln.log (`LogErrors::groups`).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LogGroup {
    /// [`group_key`] of its lines: what they say without their time and numbers.
    pub key: String,
    /// Its first line, as written (trimmed to 300 characters).
    pub text: String,
    /// How many lines say it.
    pub count: u32,
    /// Where its first line is in kiln.log (1-based).
    pub line: u32,
}

/// At most this many groups of error lines are kept; the lines of further kinds are counted in `ungrouped`.
const MAX_GROUPS: usize = 64;
/// A kept line (`first`, a group's text, a health entry and its continuation lines) is cut to this many characters.
const LINE_CHARS: usize = 300;

/// What has been counted of one kiln.log: its first line (a new run truncates the file and writes a new one), how far,
/// and the errors so far. launch_state runs every few seconds; only new bytes are read.
#[derive(Default)]
struct LogScan {
    head: String,
    offset: u64,
    tally: Tally,
}

/// The error lines of kiln.log up to some whole line: how many lines that is (for each group's line number), the count,
/// the first few and the groups with their index by key.
#[derive(Debug, Clone, Default)]
struct Tally {
    lines: u32,
    errors: u32,
    first: Vec<String>,
    groups: Vec<LogGroup>,
    index: std::collections::HashMap<String, usize>,
    ungrouped: u32,
}

/// Where one line went in a [`Tally`].
#[derive(Debug, PartialEq, Eq)]
enum Counted {
    /// Not an error line.
    No,
    /// An error line of the group at this index.
    Group(usize),
    /// An error line past the [`MAX_GROUPS`]th kind.
    Ungrouped,
}

impl Tally {
    /// Counts one whole line (its `\n` and a `\r` before it already cut off).
    fn line(&mut self, line: &[u8]) -> Counted {
        self.lines = self.lines.saturating_add(1);
        if !counted_error(line) {
            return Counted::No;
        }
        self.errors = self.errors.saturating_add(1);
        if self.first.len() < 5 {
            self.first.push(kept(line));
        }
        let key = group_key(&String::from_utf8_lossy(line));
        if let Some(&i) = self.index.get(&key) {
            self.groups[i].count = self.groups[i].count.saturating_add(1);
            return Counted::Group(i);
        }
        if self.groups.len() >= MAX_GROUPS {
            self.ungrouped = self.ungrouped.saturating_add(1);
            return Counted::Ungrouped;
        }
        self.index.insert(key.clone(), self.groups.len());
        self.groups.push(LogGroup { key, text: kept(line), count: 1, line: self.lines });
        Counted::Group(self.groups.len() - 1)
    }

    /// Counts every line of `slice`, which ends with a whole line (its `\n`).
    fn scan(&mut self, slice: &[u8]) {
        for line in slice.split_inclusive(|&b| b == b'\n') {
            self.line(trim_eol(line));
        }
    }

    fn errors(&self) -> LogErrors {
        LogErrors { errors: self.errors, first: self.first.clone(), groups: self.groups.clone(), ungrouped: self.ungrouped }
    }
}

static SCANS: std::sync::LazyLock<std::sync::Mutex<std::collections::HashMap<PathBuf, LogScan>>> = std::sync::LazyLock::new(Default::default);

/// Whether a kiln.log line counts as an error. Kiln 0.2.0-dev.31 to 31.4 logged a world write that went ahead of a slow
/// Kiln.Saves writer as `[E] ... player-storage: persistence degraded: world generation N completed before storage became
/// durable (write failed or bounded barrier wait expired)` at every save (one player's launcher showed "373 errors since
/// start"); later runtimes log it as a warning (docs/kiln/services/saves.md, "A slow writer"). A staging that really failed
/// also has its own error lines in those runtimes ("pending generation N could not be written", "writing mod data
/// generation N failed"), which still count.
fn counted_error(line: &[u8]) -> bool {
    const SLOW_WRITER: &[u8] = b"completed before storage became durable (write failed or bounded barrier wait expired)";
    line.starts_with(b"[E ") && !line.windows(SLOW_WRITER.len()).any(|w| w == SLOW_WRITER)
}

/// A line without its `\n` (and a `\r` before it).
fn trim_eol(line: &[u8]) -> &[u8] {
    let line = line.strip_suffix(b"\n").unwrap_or(line);
    line.strip_suffix(b"\r").unwrap_or(line)
}

/// A line as kept: text, its end trimmed, cut to [`LINE_CHARS`] characters.
fn kept(line: &[u8]) -> String {
    String::from_utf8_lossy(line).trim_end().chars().take(LINE_CHARS).collect()
}

/// Whether a kiln.log line starts an entry of its own: one of Kiln's levels (`E`, `W`, `I`, `D`, `T`: native/core
/// log.cpp) with its time (`[E 12:00:01.250] `) or alone (`[W] `). The lines after an error that do not (a stack trace,
/// a message over several lines) are that error's, `[0x7ff6a1b2]`, `[Kiln.Host]` or `[A] ...` at their start too.
fn starts_entry(line: &[u8]) -> bool {
    matches!(line, [b'[', b'E' | b'W' | b'I' | b'D' | b'T', b']', ..] | [b'[', b'E' | b'W' | b'I' | b'D' | b'T', b' ', b'0'..=b'9', ..])
}

/// What an error line says, the same for each time it is said (kiln#344): without its `[E hh:mm:ss.fff] ` prefix, with
/// every number on its own (`12`, `1.5`, `02:00:20`, a repeat counter's `2x`, `0x7ff6a1b2`) written `#`, cut to
/// [`LINE_CHARS`] characters. A number inside a word (`dinput8`, `kiln2`) stays.
fn group_key(line: &str) -> String {
    let line = line.trim_end();
    let rest = if line.starts_with('[') { line.find("] ").map_or(line, |i| &line[i + 2..]) } else { line };
    let word = |c: char| c.is_alphanumeric() || c == '_';
    let chars: Vec<char> = rest.chars().collect();
    let mut out: Vec<char> = Vec::with_capacity(chars.len().min(LINE_CHARS));
    let mut i = 0;
    while i < chars.len() && out.len() < LINE_CHARS {
        let c = chars[i];
        if c.is_ascii_digit() && (i == 0 || !word(chars[i - 1])) {
            let mut j = i;
            if c == '0' && matches!(chars.get(i + 1), Some('x' | 'X')) && chars.get(i + 2).is_some_and(char::is_ascii_hexdigit) {
                // a hex number: 0x7ff6a1b2
                j = i + 2;
                while chars.get(j).is_some_and(char::is_ascii_hexdigit) {
                    j += 1;
                }
            } else {
                // digits, and more digits after each `.` or `:` (1.5, 02:00:20.749)
                while chars.get(j).is_some_and(char::is_ascii_digit) {
                    j += 1;
                    if matches!(chars.get(j), Some('.' | ':')) && chars.get(j + 1).is_some_and(char::is_ascii_digit) {
                        j += 1;
                    }
                }
                // a repeat counter: (2x)
                if chars.get(j) == Some(&'x') && !chars.get(j + 1).is_some_and(|&n| word(n)) {
                    out.extend(['#', 'x']);
                    i = j + 1;
                    continue;
                }
            }
            if !chars.get(j).is_some_and(|&n| word(n)) {
                out.push('#');
                i = j;
                continue;
            }
            // a number that runs into a word (`2nd`, `64bit`): kept as written
            out.extend(&chars[i..j]);
            i = j;
            continue;
        }
        out.push(c);
        i += 1;
    }
    out.into_iter().take(LINE_CHARS).collect()
}

/// kiln.log's first line (at most 512 bytes: a new run truncates the file and writes a new one, naming its pid).
fn read_head(r: &mut impl std::io::BufRead) -> Option<String> {
    use std::io::{BufRead, Read};
    let mut head = Vec::new();
    r.by_ref().take(512).read_until(b'\n', &mut head).ok()?;
    Some(String::from_utf8_lossy(&head).trim_end().to_string())
}

/// The pid kiln.log's first line names (`Kiln 0.2.0-dev starting (pid 384)`).
fn head_pid(head: &str) -> Option<u32> {
    head.split("(pid ").nth(1).and_then(|r| r.split(')').next()).and_then(|p| p.trim().parse::<u32>().ok())
}

fn count_errors(path: &Path) -> Option<(String, LogErrors)> {
    use std::io::{Read, Seek, SeekFrom};
    let f = std::fs::File::open(path).ok()?;
    let len = f.metadata().ok()?.len();
    let mut r = std::io::BufReader::new(f);
    let head = read_head(&mut r)?;

    // Snapshot offset under a brief lock, then drop SCANS before seeking, reading, and scanning.
    let (start_offset, head_matches, base) = {
        let scans = SCANS.lock().ok()?;
        match scans.get(path) {
            Some(s) if s.head == head && len >= s.offset => (s.offset, true, s.tally.clone()),
            _ => (0, false, Tally::default()),
        }
    };

    r.seek(SeekFrom::Start(start_offset)).ok()?;
    let mut buf = Vec::new();
    r.read_to_end(&mut buf).ok()?;
    // whole lines only: a line being written is counted next time
    let end = buf.iter().rposition(|&b| b == b'\n').map_or(0, |i| i + 1);
    // the tally at `start_offset` and the new lines on top: each group's line number and index carry on from it
    let mut next = base;
    next.scan(&buf[..end]);
    let new_offset = start_offset + end as u64;

    let mut scans = SCANS.lock().ok()?;
    let s = scans.entry(path.to_path_buf()).or_default();
    if !head_matches {
        if s.head != head || len < s.offset || new_offset > s.offset {
            *s = LogScan { head: head.clone(), offset: new_offset, tally: next };
        }
        return Some((head, s.tally.errors()));
    }
    if s.head == head {
        if s.offset == start_offset {
            s.tally = next;
            s.offset = new_offset;
            return Some((head, s.tally.errors()));
        } else if s.offset > start_offset {
            if s.offset < new_offset {
                // Another caller advanced part-way through `buf` while SCANS was unlocked; scan only the unread tail (its
                // tally carries the line count and the groups up to its offset).
                let delta = (s.offset - start_offset) as usize;
                s.tally.scan(&buf[delta..end]);
                s.offset = new_offset;
            }
            return Some((head, s.tally.errors()));
        }
    }
    Some((head, next.errors()))
}

/// kiln.log when it can be the log of the run that wrote `boot`: boot.json was written after the previous run's log
/// (kiln.prev.log) ended. A start that died before writing boot.json leaves an older boot.json behind, which kiln.log's
/// errors do not belong to. The caller checks that its start line names boot.json's pid (`head_pid`).
fn run_log(game: &Path) -> Option<PathBuf> {
    let logs = game.join(kiln_manage::paths::game::LOGS);
    let boot_written = std::fs::metadata(game.join(kiln_manage::paths::game::BOOT_JSON)).and_then(|m| m.modified()).ok()?;
    if let Ok(prev) = std::fs::metadata(logs.join("kiln.prev.log")).and_then(|m| m.modified())
        && boot_written <= prev
    {
        return None;
    }
    Some(logs.join("kiln.log"))
}

/// kiln.log's errors when it is the log of the run that wrote `boot`: its start line names boot.json's pid, and
/// boot.json was written after the previous run's log ended ([`run_log`]).
fn log_errors(game: &Path, boot: &kiln_manage::state::BootJson) -> Option<LogErrors> {
    let (head, errors) = count_errors(&run_log(game)?)?;
    (head_pid(&head) == Some(boot.pid)).then_some(errors)
}

/// `launch_health_log`: the error lines behind Play's Mod Health count, each with the lines under it.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HealthLog {
    /// kiln.log's errors as `launch_state.log` counts them, from this same read.
    pub log: LogErrors,
    /// The error lines of the groups, in file order: at most [`HEALTH_ENTRIES`] per group.
    pub entries: Vec<HealthLogEntry>,
    /// Some lines were left out: a group's entries past [`HEALTH_ENTRIES`], an entry's lines past [`HEALTH_MORE`], or
    /// lines under entries past [`HEALTH_MORE_TOTAL`] in all.
    pub truncated: bool,
}

/// One error line of kiln.log (`HealthLog::entries`).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HealthLogEntry {
    /// Where it is in kiln.log (1-based).
    pub line: u32,
    /// Its group's key (`LogGroup::key`).
    pub key: String,
    /// The line as written (trimmed to 300 characters).
    pub text: String,
    /// The lines under it that start no entry of their own (a stack trace): at most [`HEALTH_MORE`].
    pub more: Vec<String>,
}

/// At most this many entries of one group are sent.
const HEALTH_ENTRIES: usize = 20;
/// At most this many lines under one entry are sent.
const HEALTH_MORE: usize = 40;
/// At most this many lines under entries are sent in all (64 groups of 20 entries with 40 lines each would be 51,200):
/// the answer and the view stay small whatever kiln.log holds; the earlier entries keep theirs.
const HEALTH_MORE_TOTAL: usize = 4000;

/// kiln.log's error lines read whole when it is the log of the run that wrote `boot` (None in the same cases as
/// [`log_errors`]): its errors counted as `launch_state` counts them (whole lines only), and each group's lines with the
/// lines under them.
fn health_log(game: &Path, boot: &kiln_manage::state::BootJson) -> Option<HealthLog> {
    use std::io::{BufRead, Seek, SeekFrom};
    let path = run_log(game)?;
    let mut r = std::io::BufReader::new(std::fs::File::open(&path).ok()?);
    let head = read_head(&mut r)?;
    if head_pid(&head) != Some(boot.pid) {
        return None;
    }
    r.seek(SeekFrom::Start(0)).ok()?;
    let mut tally = Tally::default();
    let mut out = HealthLog::default();
    let mut per_group: Vec<usize> = Vec::new();
    // the entry the next lines without an entry of their own belong to
    let mut open: Option<usize> = None;
    let mut more_total = 0usize;
    let mut line = Vec::new();
    loop {
        line.clear();
        if r.read_until(b'\n', &mut line).ok()? == 0 || line.last() != Some(&b'\n') {
            // the end, or a line still being written: counted next time, as launch_state counts it
            break;
        }
        let text = trim_eol(&line);
        match tally.line(text) {
            Counted::Group(g) => {
                per_group.resize(tally.groups.len(), 0);
                if per_group[g] < HEALTH_ENTRIES {
                    per_group[g] += 1;
                    out.entries.push(HealthLogEntry { line: tally.lines, key: tally.groups[g].key.clone(), text: kept(text), more: Vec::new() });
                    open = Some(out.entries.len() - 1);
                } else {
                    out.truncated = true;
                    open = None;
                }
            }
            Counted::Ungrouped => open = None,
            Counted::No if starts_entry(text) => open = None,
            Counted::No => {
                if let Some(i) = open {
                    let e = &mut out.entries[i];
                    if e.more.len() < HEALTH_MORE && more_total < HEALTH_MORE_TOTAL {
                        e.more.push(kept(text));
                        more_total += 1;
                    } else {
                        out.truncated = true;
                    }
                }
            }
        }
    }
    out.log = tally.errors();
    Some(out)
}

/// `KILN_LAUNCH_DRY_RUN=1`: launch_play does everything except opening the steam:// URI or starting the exe.
pub fn dry_run() -> bool {
    std::env::var("KILN_LAUNCH_DRY_RUN").is_ok_and(|v| v == "1")
}

#[tauri::command]
pub async fn launch_play(app: AppHandle, window: tauri::Window, game_id: String, request: LaunchRequest) -> Result<LaunchResult, Error> {
    // (the launcher's Play starts nothing whose warnings nobody acknowledged: it answers them as a
    // preflight, which launch_confirm (commands/sfi.rs) then starts through the same steps)
    let caller = window.label().to_owned();
    start_game(app, game_id, move |dirs, g, starter| {
        kiln_manage::sfi_launch::play_interactive(kiln_manage::sfi_launch::Book::global(), dirs, g, &request, Some(&caller), None, starter)
    })
    .await
}

/// A start of this launcher (launch_play, launch_confirm): the install as it starts, its steps timed, the game started
/// by `run` with Steam's opener or the launcher's direct start (neither under KILN_LAUNCH_DRY_RUN).
pub(crate) async fn start_game(
    app: AppHandle,
    game_id: String,
    run: impl FnOnce(&kiln_manage::paths::DataDirs, &kiln_manage::game::GameInstall, kiln_manage::launch::Starter<'_>) -> Result<LaunchResult, Error>
        + Send
        + 'static,
) -> Result<LaunchResult, Error> {
    let id = game_id.clone();
    let r = blocking(move || {
        let g = crate::state::game(&id)?;
        crate::state::refuse_running(&g)?;
        // (0.2.0-dev.31.13) no second start while one is pending (Steam asked, no game yet; or another launch_play in
        // here now): held until this start's own steps are done
        let _claim = claim(&id, now_ms())?;
        // the pass that updates mods by itself never holds up Play
        #[cfg(feature = "mod-updates")]
        crate::commands::mod_updates::stop_automatic();
        // the start's own steps: the profile is checked now, Steam is asked when the opener runs
        track(&id, |t| t.begin("profile", now_ms()));
        let dirs = dirs()?;
        // (dev.29.17) a folder that starts directly: the launcher starts its exe (umu-run, Proton or Wine on Linux)
        // instead of asking Steam, which only ever starts the copy in its own library; nothing of Steam is needed. The
        // command is built before anything is written, so a missing runner refuses the start as it is.
        let mut g = g;
        let direct = if kiln_manage::direct::mode_of(&dirs, &g) == kiln_manage::direct::StartMode::Direct {
            // the install as it starts directly (its prefix: the saves backed up, the path mode), then the command
            let roots = crate::state::steam_roots();
            g = kiln_manage::game::sync_start(&dirs, &g, &roots).unwrap_or(g);
            Some(kiln_manage::direct::plan(&g, &kiln_manage::direct::settings(&dirs, &g), &roots)?)
        } else {
            None
        };
        // (the starter built apart: a test drives it with its own opener)
        let log = kiln_manage::launch::direct_log(&dirs, &g);
        // (0.2.0-dev.32.3) a start handed to Steam or started directly is counted (crate::game_start); with_starter
        // calls neither under KILN_LAUNCH_DRY_RUN, and a refused start or one stopped at its warnings never gets here
        let kind = g.kind;
        let count = crate::game_start::count;
        // (1.0) how the start went out: such a game's end sends the usage counts (crate::usage_counts)
        let went = std::cell::RefCell::new(None);
        let open = |uri: &str| {
            let at = std::time::SystemTime::now();
            let r = kiln_manage::launch::desktop_open(uri);
            went.replace(r.is_ok().then_some((at, crate::usage_counts::By::Steam)));
            count_if_started(kind, r, &count)
        };
        let spawn = |c: &kiln_manage::direct::DirectCommand, log: &Path| {
            // (a start whose mark could not be made has none to be told by)
            let mark = kiln_manage::playonce::new_nonce().unwrap_or_default();
            let mut c = c.clone();
            c.env.push((crate::usage_counts::MARK.into(), mark.clone()));
            let at = std::time::SystemTime::now();
            let r = kiln_manage::direct::spawn(&c, Some(log));
            went.replace(r.as_ref().ok().filter(|_| !mark.is_empty()).map(|&pid| (at, crate::usage_counts::By::Direct { pid, mark })));
            count_if_started(kind, r.map(|_| ()), &count)
        };
        let r = with_starter(&id, direct.as_ref().map(|c| (c, log.as_path())), dry_run(), &open,
            &spawn, &crate::commands::app::launcher_log, |starter| run(&dirs, &g, starter));
        match &r {
            // the start's mod set, as the launch record has it
            Ok(res) => {
                use kiln_manage::launch::LaunchMode;
                // a start without mods has nothing to count, and a game that follows it is not its own
                if let Some((asked, by)) = went.take()
                    && matches!(res.mode, LaunchMode::Profile | LaunchMode::Once)
                {
                    crate::usage_counts::asked(&id, crate::usage_counts::Start { asked, by, nonce: res.nonce.clone() });
                }
                // the active profile written again before the start (profile::refresh_active): what it kept and noted
                if let Some(a) = &res.activation {
                    crate::commands::app::launcher_log("profile", &format!("{} written again before the start ({})", a.profile_id, g.path.display()));
                    crate::commands::profile::log_notes(a);
                }
                let fp = kiln_manage::launch::last_launch(&dirs, &g).ok().flatten().map(|l| l.fingerprint);
                track(&id, |t| t.fingerprint = fp.or(t.fingerprint.take()));
            }
            Err(e) => failed(&id, e),
        }
        r
    })
    .await?;
    crate::watch::emit_status(&app, &game_id);
    Ok(r)
}

/// `started`, what Steam's opener or the direct start of a `kind` install returned, as it is; when it is a game client's
/// start that went out, `count` runs once (crate::game_start::count: the game-start count). Servers never start
/// through launch_play (kiln_manage::launch refuses them before the opener); the kind is checked here all the same.
pub(crate) fn count_if_started(kind: kiln_manage::game::GameKind, started: Result<(), Error>, count: &dyn Fn()) -> Result<(), Error> {
    if started.is_ok() && kind == kiln_manage::game::GameKind::Client {
        count();
    }
    started
}

/// The starter of a start of this launcher, `f` run with it: Steam's opener (`open`, the desktop's) or the direct start
/// (`spawn` with its log file), each timed as the start's "steam" step and the direct one written to the launcher's log
/// (`log`). Under KILN_LAUNCH_DRY_RUN (`dry`) neither is asked: tests against game copies write the play-once files and
/// back up, but never open steam:// (that would start the real game through Steam) or start the exe.
pub(crate) fn with_starter<T>(
    id: &str,
    direct: Option<(&kiln_manage::direct::DirectCommand, &Path)>,
    dry: bool,
    open: &dyn Fn(&str) -> Result<(), Error>,
    spawn: &dyn Fn(&kiln_manage::direct::DirectCommand, &Path) -> Result<(), Error>,
    log: &dyn Fn(&str, &str),
    f: impl FnOnce(kiln_manage::launch::Starter<'_>) -> T,
) -> T {
    match direct {
        Some((cmd, file)) => {
            let go = |c: &kiln_manage::direct::DirectCommand| {
                track(id, |t| {
                    // the step keeps its id (the timeline's contract) and says what it is: no Steam in it
                    t.direct = true;
                    t.begin("steam", now_ms());
                    if let Some(s) = t.steps.iter_mut().rev().find(|s| s.id == "steam") {
                        s.label = kiln_manage::start_progress::DIRECT_STEP_LABEL.into();
                    }
                    t.asked = true;
                });
                log("start", &format!("{}: {} {:?} in {}", id, c.program.display(), c.args, c.cwd.display()));
                if dry {
                    eprintln!("KILN_LAUNCH_DRY_RUN: not starting {}", c.program.display());
                    return Ok(());
                }
                spawn(c, file)
            };
            f(kiln_manage::launch::Starter::Direct(cmd, &go))
        }
        None => {
            let steam = |uri: &str| {
                track(id, |t| {
                    t.begin("steam", now_ms());
                    t.asked = true;
                });
                if dry {
                    eprintln!("KILN_LAUNCH_DRY_RUN: not opening {uri}");
                    return Ok(());
                }
                open(uri)
            };
            f(kiln_manage::launch::Starter::Steam(&steam))
        }
    }
}

// ---------------------------------------------------------------- what a start is doing (kiln_manage::start_progress)

/// The starts this launcher makes, per game: its own steps, timed here (Play, the cook, the profile, Steam).
static STARTS: std::sync::LazyLock<std::sync::Mutex<std::collections::HashMap<String, kiln_manage::start_progress::LauncherStart>>> =
    std::sync::LazyLock::new(Default::default);


pub(crate) fn now_ms() -> i64 {
    kiln_manage::start_progress::unix_ms(std::time::SystemTime::now())
}

/// The watcher's round for one game: a start this launcher tracks is kept or given up by its deadlines
/// (LauncherStart::keep_tracking) whatever the window does; `running`: the game's process runs now.
pub(crate) fn prune(game_id: &str, running: bool) {
    let mut starts = STARTS.lock().unwrap_or_else(|e| e.into_inner());
    if starts.get_mut(game_id).is_some_and(|t| !t.keep_tracking(running, now_ms()) || (t.vanilla() && t.seen)) {
        starts.remove(game_id);
    }
}

/// Changes the record of `game_id`'s start, when there is one.
pub(crate) fn track(game_id: &str, f: impl FnOnce(&mut kiln_manage::start_progress::LauncherStart)) {
    if let Some(t) = STARTS.lock().unwrap_or_else(|e| e.into_inner()).get_mut(game_id) {
        f(t);
    }
}

/// A start of this launcher is under way for some game and its process is not there yet (Play pressed, the cook, the
/// warning before Play, Steam asked): the update's restart waits (kiln-launcher-update's restart; a running game does not
/// hold it). Such a start is given up by its deadlines (LauncherStart::keep_tracking), so this never holds for long.
pub fn start_tracked() -> bool {
    STARTS.lock().unwrap_or_else(|e| e.into_inner()).values().any(|t| !t.seen)
}

/// A start of this launcher is on its way to the game: Play was pressed for a start with mods and Steam has not been
/// asked yet (its cook, the warning before it), or launch_play is inside it. It takes the game's lock next, so a "Cook
/// again" waits for it (commands/cook.rs).
pub(crate) fn start_coming(game_id: &str) -> bool {
    use kiln_manage::launch::LaunchMode;
    let coming = STARTS.lock().unwrap_or_else(|e| e.into_inner()).get(game_id)
        .is_some_and(|t| !t.asked && !t.seen && matches!(t.mode, Some(LaunchMode::Profile | LaunchMode::Once)));
    coming || PLAYING.lock().unwrap_or_else(|e| e.into_inner()).contains(game_id)
}

/// A start of this launcher is on its way: Steam (or Wine) was asked, and its game has not been seen yet.
pub(crate) fn start_asked() -> bool {
    STARTS.lock().unwrap_or_else(|e| e.into_inner()).values().any(|t| t.asked && !t.seen)
}

/// Whether the launcher is currently tracking a Vanilla launch for `game_id`.
pub(crate) fn is_vanilla_start(game_id: &str) -> bool {
    STARTS.lock().unwrap_or_else(|e| e.into_inner()).get(game_id).is_some_and(|t| t.vanilla())
}

pub(crate) fn forget(game_id: &str) {
    STARTS.lock().unwrap_or_else(|e| e.into_inner()).remove(game_id);
}

/// A start of this launcher ended with `e` before the game existed: its record goes (the window shows what it showed
/// before Play, and the next start is not held by it). Warnings to acknowledge keep it (the dialog follows, and the start
/// the launcher times with it).
fn failed(game_id: &str, e: &Error) {
    if kiln_manage::sfi_launch::preflight_of(e).is_none() {
        forget(game_id);
    }
}

// ---------------------------------------------------------------- one start at a time (0.2.0-dev.31.13)

/// The `detail.kind` of the refusal of a second start ([`already_starting`]); the window tells it by this
/// (src/shell/play.ts `isAlreadyStarting`).
pub(crate) const ALREADY_STARTING: &str = "already_starting";

/// The refusal of a start while another start of the game is pending: `busy`, said as the window shows it.
pub(crate) fn already_starting() -> Error {
    Error::new(kiln_manage::ErrorCode::Busy, "The game is already starting.").with_detail(serde_json::json!({ "kind": ALREADY_STARTING }))
}

/// The games a launch_play (or launch_confirm) is inside its start for now: from its checks to Steam asked (or the
/// direct start made). A second one meanwhile is refused.
static PLAYING: std::sync::LazyLock<std::sync::Mutex<std::collections::HashSet<String>>> = std::sync::LazyLock::new(Default::default);

/// Refuses a start of `game_id` at `now` (unix ms) while another one is pending: a start this launcher tracks holds it
/// (Steam asked, no game process seen yet, within the window's wait: [`LauncherStart::holds_next_start`]; Kiln and
/// Vanilla starts alike), or a launch_play is inside its start for the game ([`PLAYING`]). A start the window ended
/// (launch_end: Stop waiting, a failed Play), one that failed, one whose game was seen, and one past the wait hold nothing.
///
/// [`LauncherStart::holds_next_start`]: kiln_manage::start_progress::LauncherStart::holds_next_start
pub(crate) fn refuse_pending(game_id: &str, now: i64) -> Result<(), Error> {
    let held = STARTS.lock().unwrap_or_else(|e| e.into_inner()).get(game_id).is_some_and(|t| t.holds_next_start(now));
    if held || PLAYING.lock().unwrap_or_else(|e| e.into_inner()).contains(game_id) {
        return Err(already_starting());
    }
    Ok(())
}

/// This launcher is starting `game_id`: a start is pending ([`refuse_pending`]), so its mods may be read before its
/// process can be seen (the installing of mod updates leaves such a game alone).
#[cfg_attr(not(feature = "mod-updates"), allow(dead_code))]
pub(crate) fn busy_starting(game_id: &str) -> bool {
    refuse_pending(game_id, now_ms()).is_err()
}

/// A launch_play's hold on its game ([`claim`]): let go when it is dropped (the start's own steps done, whatever came).
pub(crate) struct Claim(String);

impl Drop for Claim {
    fn drop(&mut self) {
        PLAYING.lock().unwrap_or_else(|e| e.into_inner()).remove(&self.0);
    }
}

/// [`refuse_pending`], then holds `game_id` for this start until the returned claim is dropped.
pub(crate) fn claim(game_id: &str, now: i64) -> Result<Claim, Error> {
    // (one lock for the check and the hold: two launch_plays at once cannot both pass)
    let mut playing = PLAYING.lock().unwrap_or_else(|e| e.into_inner());
    let held = STARTS.lock().unwrap_or_else(|e| e.into_inner()).get(game_id).is_some_and(|t| t.holds_next_start(now));
    if held || !playing.insert(game_id.to_owned()) {
        return Err(already_starting());
    }
    Ok(Claim(game_id.to_owned()))
}

/// The Kiln runtime in the game (its install receipt's version).
fn runtime_version(g: &kiln_manage::game::GameInstall) -> Option<String> {
    kiln_manage::install::read_receipt(&g.path).ok().flatten().map(|r| r.runtime.version)
}

/// `launch_begin`: Play was pressed (before the cook): the start's own steps are timed from now. `mode` as
/// launch_play's; a start with the active profile cooks first (its `cook` step, with the mods due as Play's plan says).
/// (0.2.0-dev.31.13) A Vanilla start is tracked too (its profile and Steam steps, the wait for its process), so it holds
/// the next start as a Kiln start does; the window shows it without a bar, as before. Refused (`busy`,
/// [`already_starting`]) while another start of the game is pending ([`refuse_pending`]): that start's record stays.
#[tauri::command]
pub async fn launch_begin(game_id: String, mode: kiln_manage::launch::LaunchMode) -> Result<(), Error> {
    blocking(move || {
        let g = crate::state::game(&game_id)?;
        begin_start(&game_id, || crate::state::refuse_running(&g), || Ok(new_start(&dirs()?, &g, mode, now_ms())))
    })
    .await
}

/// launch_begin's steps for `game_id`: refused while another start is pending ([`refuse_pending`]), a game that runs
/// already (`running`: `state::refuse_running`, asked only then) refused as such first, as launch_play refuses it;
/// otherwise the record `make` builds becomes the game's start, checked again as it is put in.
pub(crate) fn begin_start(
    game_id: &str,
    running: impl FnOnce() -> Result<(), Error>,
    make: impl FnOnce() -> Result<kiln_manage::start_progress::LauncherStart, Error>,
) -> Result<(), Error> {
    if refuse_pending(game_id, now_ms()).is_err() {
        running()?;
        return Err(already_starting());
    }
    // (the record is built from the game's folder, which takes a while: a launch_play may claim and ask Steam meanwhile)
    let t = make()?;
    {
        // the check again, with the insert under the locks claim takes, in its order (PLAYING, then STARTS): a start that
        // was claimed or asked Steam meanwhile keeps its record, and this one is refused
        let playing = PLAYING.lock().unwrap_or_else(|e| e.into_inner());
        let mut starts = STARTS.lock().unwrap_or_else(|e| e.into_inner());
        if playing.contains(game_id) || starts.get(game_id).is_some_and(|s| s.holds_next_start(now_ms())) {
            return Err(already_starting());
        }
        starts.insert(game_id.to_owned(), t);
    }
    STOPS.lock().unwrap_or_else(|e| e.into_inner()).remove(game_id);
    Ok(())
}

/// The record of a start Play began at `at` with `mode`: a Vanilla start has no Kiln, no cook and no mods to time.
fn new_start(dirs: &kiln_manage::paths::DataDirs, g: &kiln_manage::game::GameInstall, mode: kiln_manage::launch::LaunchMode, at: i64)
    -> kiln_manage::start_progress::LauncherStart {
    use kiln_manage::launch::LaunchMode;
    let mut t = if mode == LaunchMode::Vanilla {
        kiln_manage::start_progress::LauncherStart::new(at, None, None, None)
    } else {
        let cook = (mode == LaunchMode::Profile).then(|| {
            kiln_manage::cook::plan(g).unwrap_or_default().into_iter().filter(|j| j.reason.is_some())
                .map(|j| kiln_manage::start_progress::cook_key(&j.id, &j.identity)).collect()
        });
        let request = LaunchRequest { mode, profile_id: None, skip_backup: true, unverified_build: None };
        let fp = if mode == LaunchMode::Once { None } else { kiln_manage::launch::launch_fingerprint(dirs, g, &request).ok() };
        kiln_manage::start_progress::LauncherStart::new(at, cook, runtime_version(g), fp)
    };
    // a direct start's last launcher step is the launcher starting the game, not Steam (its label before it begins)
    t.direct = kiln_manage::direct::mode_of(dirs, g) == kiln_manage::direct::StartMode::Direct;
    t.mode = Some(mode);
    t
}

/// One look at a game's start: the timeline (None: nothing to show, no start of this launcher and no progress.json of
/// the running game), and the start kept in the history once it reached `ready`. The watcher calls it when
/// progress.json changes, `launch_progress` when the window asks.
pub(crate) fn progress_round(dirs: &kiln_manage::paths::DataDirs, g: &kiln_manage::game::GameInstall) -> Option<kiln_manage::start_progress::Timeline> {
    use kiln_manage::start_progress as sp;
    let side = sp::game_side(g);
    let now = now_ms();
    let mut starts = STARTS.lock().unwrap_or_else(|e| e.into_inner());
    // the deadlines first, then the process is this start's (LauncherStart::keep_tracking); a Vanilla start is over once
    // its game is there (nothing of Kiln to follow: the window shows the running game as before)
    if starts.get_mut(&g.id).is_some_and(|t| !t.keep_tracking(side.running, now) || (t.vanilla() && t.seen)) {
        starts.remove(&g.id);
    }
    let launcher = starts.get(&g.id).cloned();
    drop(starts);
    // a progress.json of another start than this launcher's (Steam's Play while this one waited): its own timeline
    let launcher = launcher.filter(|l| side.progress.as_ref().and_then(|p| sp::parse_ms(&p.started)).is_none_or(|s| s >= l.began));
    // the version a start is stored and looked up by is progress.json's `kiln`; the receipt's only finds it before then
    let receipt = launcher.as_ref().and_then(|l| l.kiln.clone()).or_else(|| runtime_version(g));
    let fingerprint = launcher.as_ref().and_then(|l| l.fingerprint.clone()).or_else(|| {
        let req = LaunchRequest { mode: kiln_manage::launch::LaunchMode::Profile, profile_id: None, skip_backup: true, unverified_build: None };
        side.progress.as_ref().and_then(|_| kiln_manage::launch::launch_fingerprint(dirs, g, &req).ok())
    });
    let r = {
        let mut steady = STEADY.lock().unwrap_or_else(|e| e.into_inner());
        sp::round(dirs, &g.id, launcher.as_ref(), &side, receipt.as_deref(), fingerprint.as_deref(), now, &mut steady)
    };
    match &r.kept {
        Some(sp::Kept::Kept | sp::Kept::Already) => track(&g.id, |t| t.kept = true),
        Some(sp::Kept::LeftAlone(why)) => {
            // said once per launcher run: every finished start would say it again
            static SAID: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
            if !SAID.swap(true, std::sync::atomic::Ordering::SeqCst) {
                crate::commands::app::launcher_log("start times", why);
            }
            track(&g.id, |t| t.kept = true);
        }
        None => {}
    }
    let tl = r.timeline?;
    if tl.phase == sp::Phase::Ended || (!side.running && launcher.as_ref().is_some_and(|l| l.kept)) {
        forget(&g.id);
    }
    Some(tl)
}

/// The bar's highest point per start: it never moves back, whoever looks.
static STEADY: std::sync::LazyLock<std::sync::Mutex<kiln_manage::start_progress::Steady>> = std::sync::LazyLock::new(Default::default);

/// `launch_end`: Play ended before the game's process existed (the start was refused before Steam was asked, or the
/// window gave it up): the start this launcher was timing is over, and the window shows what it showed before Play.
#[tauri::command]
pub async fn launch_end(game_id: String) -> Result<(), Error> {
    forget(&game_id);
    Ok(())
}

/// `launch_progress`: what the start of the game is doing now, as one timeline (`kiln_manage::start_progress::Timeline`:
/// the launcher's own steps, then progress.json's, the running step, the time left from this PC's earlier starts), or
/// null when there is none to show (the window shows the game's state as before). A runtime without progress.json
/// (0.2.0-dev.26) says `legacy` once its boot.json is there. Polled by the window every second while a start runs.
#[tauri::command]
pub async fn launch_progress(game_id: String) -> Result<Option<kiln_manage::start_progress::Timeline>, Error> {
    blocking(move || {
        let g = crate::state::game(&game_id)?;
        Ok(progress_round(&dirs()?, &g))
    })
    .await
}

/// `launch_prestart`: what kiln-eml is doing before the game's window exists (a first start that fingerprints the game's data
/// files, a patch run): `kiln/state/eml.json` with phase `running`, while the game runs and the file is fresh. None otherwise.
/// The Play page polls it faster than `launch_state` while it waits for Kiln to boot.
#[tauri::command]
pub async fn launch_prestart(game_id: String) -> Result<Option<kiln_manage::prestart::PreStart>, Error> {
    blocking(move || kiln_manage::prestart::read(&crate::state::game(&game_id)?)).await
}

fn read_sanitized_mods(game: &Path) -> Result<Option<kiln_manage::state::ModsJson>, Error> {
    let Some(mods) = kiln_manage::state::read_mods(game)? else { return Ok(None) };
    let Ok(mut value) = serde_json::to_value(&mods) else { return Ok(Some(mods)) };
    kiln_manage::library_state::filter_mods_state(&mut value);
    Ok(serde_json::from_value(value).ok().or(Some(mods)))
}

#[tauri::command]
pub async fn launch_state(game_id: String) -> Result<BootState, Error> {
    blocking(move || {
        let g = crate::state::game(&game_id)?;
        let boot = kiln_manage::stopped_start::boot_state(&g.path);
        let mods = read_sanitized_mods(&g.path)?;
        let native = kiln_manage::state::read_native(&g.path)?;
        // under Proton the pid in boot.json is the game's Windows pid: boot_is_current compares write and start times
        let stale = boot.as_ref().is_some_and(|b| !kiln_manage::launch::boot_is_current(&g, b));
        let log = boot.as_ref().and_then(|b| log_errors(&g.path, b));
        let library = dirs().ok().map(|d| d.library().join(kiln_manage::manifest::ModKind::Greeneye.as_str()));
        let failed = kiln_manage::start_failures::last_start(&g, boot.as_ref(), mods.as_ref(), native.as_ref(), library.as_deref());
        if let Ok(found) = kiln_manage::proc::find_game(&g) { observe_stop(&g, found.map(|p| p.pid)); }
        let stopped_start = STOPS.lock().unwrap_or_else(|e| e.into_inner()).get(&game_id).and_then(|s| s.result.clone());
        let capabilities = boot.as_ref().filter(|_| !stale).and_then(|b| kiln_manage::state::read_capabilities_for(&g.path, b));
        let boot_current = boot.as_ref().is_some_and(|_| !stale);
        let progress_current = kiln_manage::start_progress::read_progress(&g).is_some();
        let prefer_system32 = if is_vanilla_start(&game_id) {
            None
        } else {
            kiln_manage::launch::client_prefer_system32(&g, boot_current, progress_current)
        };
        Ok(BootState { boot, capabilities, mods, native, stale, log, stopped_start, failed, prefer_system32 })
    })
    .await
}

/// `launch_health_log` (0.2.0-dev.33.15, kiln#344): Play's Mod Health opens Logs on the issues behind its count, and this
/// is their kiln.log side: the error lines of the run that wrote boot.json, by group, each with the lines under it (a
/// stack trace). None in the same cases as `launch_state.log` (no boot.json, kiln.log of another run or missing).
#[tauri::command]
pub async fn launch_health_log(game_id: String) -> Result<Option<HealthLog>, Error> {
    blocking(move || {
        let g = crate::state::game(&game_id)?;
        let boot = kiln_manage::stopped_start::boot_state(&g.path);
        Ok(boot.as_ref().and_then(|b| health_log(&g.path, b)))
    })
    .await
}

/// The folder of a target whose crash-skip list is on this PC: None for a remote or rented server.
fn crash_skip_dir(target: &crate::commands::logs::LogTarget) -> Result<Option<std::path::PathBuf>, Error> {
    use crate::commands::logs::LogTarget;
    Ok(match target {
        LogTarget::Game(id) => Some(crate::state::game(id)?.path),
        LogTarget::Server(id) => kiln_manage::server::instance::get(id)?.dir,
    })
}

/// `launch_crash_skips` (1.0): the mods Kiln's crash guard leaves out of this game's or server's starts, because the
/// game stopped while their start code was running (`kiln_manage::crash_skips`).
#[tauri::command]
pub async fn launch_crash_skips(target: crate::commands::logs::LogTarget) -> Result<Vec<kiln_manage::crash_skips::CrashSkip>, Error> {
    blocking(move || Ok(crash_skip_dir(&target)?.map(|dir| kiln_manage::crash_skips::list(&dir)).unwrap_or_default())).await
}

/// `launch_try_again` (1.0): takes one mod off that list, so the next start of the game starts it. False when it is not
/// on it (any more).
#[tauri::command]
pub async fn launch_try_again(target: crate::commands::logs::LogTarget, side: String, kind: String, id: String) -> Result<bool, Error> {
    blocking(move || match crash_skip_dir(&target)? {
        Some(dir) => kiln_manage::crash_skips::try_again(&dir, &side, &kind, &id),
        None => Ok(false),
    })
    .await
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{Duration, SystemTime};

    fn put(p: &Path, text: &str, at: SystemTime) {
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, text).unwrap();
        std::fs::File::options().write(true).open(p).unwrap().set_modified(at).unwrap();
    }

    #[test]
    fn last_boot_counts_the_error_lines_of_its_own_run() {
        let game = std::env::temp_dir().join(format!("kl-logerr-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&game);
        let t0 = SystemTime::now() - Duration::from_secs(600);
        let boot: kiln_manage::state::BootJson = serde_json::from_str(
            r#"{"format":1,"kiln":"0.2.0-dev","pid":384,"written":"2026-11-06T07:00:02Z","side":"client","hooks":true,"profile":{"mode":"active"}}"#,
        )
        .unwrap();
        let logs = game.join("kiln/logs");
        put(&logs.join("kiln.prev.log"), "[I 01:50:00.000] [kiln] Kiln 0.2.0-dev starting (pid 384)\n", t0);
        put(&game.join("kiln/state/boot.json"), "{}", t0 + Duration::from_secs(60));
        let start = "[I 02:00:00.000] [kiln] Kiln 0.2.0-dev+20261106.8d20598 starting (pid 384)\n";
        let clean = format!("{start}[I 02:00:01.000] [kiln] boot complete; handing control to the game\n");
        put(&logs.join("kiln.log"), &clean, t0 + Duration::from_secs(61));
        assert_eq!(log_errors(&game, &boot).unwrap().errors, 0, "a clean boot");
        // errors after the boot, a stack trace under one of them, and a line still being written
        let later = format!(
            "{clean}[E 02:00:20.749] [kiln] kiln service tick 'kiln creature brains' threw (1x): boom\n   at Kiln.World.Find()\n[W 02:00:21.000] [kiln] slow\n[E 02:00:22.073] [kiln] kiln service tick 'kiln creature brains' threw (2x): boom\n[E 02:00:23"
        );
        put(&logs.join("kiln.log"), &later, t0 + Duration::from_secs(90));
        let e = log_errors(&game, &boot).unwrap();
        assert_eq!(e.errors, 2, "{e:?}");
        assert!(e.first[0].starts_with("[E 02:00:20.749] [kiln] kiln service tick"));
        // (kiln#344) the repeated line is one group: its first line, where it is, how many times
        assert_eq!(e.groups.len(), 1, "{e:?}");
        assert_eq!(e.groups[0].count, 2);
        assert_eq!(e.groups[0].line, 3);
        assert_eq!(e.groups[0].key, "[kiln] kiln service tick 'kiln creature brains' threw (#x): boom");
        assert!(e.groups[0].text.starts_with("[E 02:00:20.749] [kiln] kiln service tick 'kiln creature brains' threw (1x)"));
        assert_eq!(e.ungrouped, 0);
        // the half line completes: counted once, from where the last read stopped, with its own line number
        put(&logs.join("kiln.log"), &format!("{later}.407] [kiln] third\n"), t0 + Duration::from_secs(95));
        let e = log_errors(&game, &boot).unwrap();
        assert_eq!(e.errors, 3);
        assert_eq!(e.groups.iter().map(|g| (g.key.as_str(), g.count, g.line)).collect::<Vec<_>>(),
            [("[kiln] kiln service tick 'kiln creature brains' threw (#x): boom", 2, 3), ("[kiln] third", 1, 7)]);
        // read again with nothing new: the same
        assert_eq!(log_errors(&game, &boot).unwrap().groups, e.groups);
        // another process's log (the pid differs) is not this boot's
        let other: kiln_manage::state::BootJson = serde_json::from_value(serde_json::json!({
            "format": 1, "kiln": "0.2.0-dev", "pid": 512, "written": "2026-11-06T07:00:02Z", "side": "client", "hooks": true, "profile": { "mode": "active" }
        }))
        .unwrap();
        assert!(log_errors(&game, &other).is_none());
        // a new start died before writing boot.json: kiln.log is the new run's, boot.json the old one's
        put(&logs.join("kiln.prev.log"), &later, t0 + Duration::from_secs(120));
        put(&logs.join("kiln.log"), &format!("{start}[E 02:10:00.000] [kiln] cannot parse the game image\n"), t0 + Duration::from_secs(130));
        assert!(log_errors(&game, &boot).is_none());
        let _ = std::fs::remove_dir_all(&game);
    }

    /// Kiln 0.2.0-dev.31 to 31.4 logged a world write that went ahead of a slow Kiln.Saves writer as an error at every
    /// autosave (one player's launcher said "373 errors since start"); later runtimes log it as a warning. That old line
    /// is not counted; a staging that really failed still is, by its own error lines.
    #[test]
    fn a_slow_writer_line_of_an_older_runtime_is_not_an_error() {
        let game = std::env::temp_dir().join(format!("kl-slowwriter-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&game);
        let t0 = SystemTime::now() - Duration::from_secs(600);
        let boot: kiln_manage::state::BootJson = serde_json::from_str(
            r#"{"format":1,"kiln":"0.2.0-dev","pid":384,"written":"2026-11-06T07:00:02Z","side":"client","hooks":true,"profile":{"mode":"active"}}"#,
        )
        .unwrap();
        let logs = game.join("kiln/logs");
        put(&game.join("kiln/state/boot.json"), "{}", t0);
        let log = [
            "[I 02:00:00.000] [kiln] Kiln 0.2.0-dev.31.2 starting (pid 384)",
            "[W 02:00:30.100] [service:kiln-saves.dll] saves: the world write of revision 120 waited 6001 ms for Kiln.Saves' writer and went ahead (staging 40 of 41 on disk); a crash before the writer finishes loads an older generation of mod data",
            "[E 02:00:30.100] [kiln] player-storage: persistence degraded: world generation 120 completed before storage became durable (write failed or bounded barrier wait expired); pairs kept in memory, next save retries",
            "[E 02:01:00.100] [kiln] player-storage: persistence degraded: world generation 121 completed before storage became durable (write failed or bounded barrier wait expired); pairs kept in memory, next save retries",
            "[W 02:01:30.100] [kiln] player-storage: world generation 122 was written before its storage reached the disk: Kiln.Saves' writer is slow here (a delay, not an error)",
            "[E 02:02:00.000] [kiln] Kiln.Saves: writing mod data generation 123 failed 3 times: injected (the world write goes ahead without it)",
            "[E 02:02:00.100] [kiln] player-storage: persistence degraded: pending generation 123 could not be written; pairs kept in memory, next save retries",
            "[E 02:02:00.200] [kiln] player-storage: persistence degraded: world generation 123 completed before storage became durable (its staging could not be written); pairs kept in memory, next save retries",
            "",
        ]
        .join("\n");
        put(&logs.join("kiln.log"), &log, t0 + Duration::from_secs(60));
        let e = log_errors(&game, &boot).unwrap();
        assert_eq!(e.errors, 3, "{e:?}");
        assert!(e.first.iter().all(|l| !l.contains("bounded barrier wait expired")), "{e:?}");
        assert!(e.first[0].contains("writing mod data generation 123 failed"), "{e:?}");
        // (kiln#344) no group of the slow-writer line; the three counted lines are three groups
        assert!(e.groups.iter().all(|g| !g.text.contains("bounded barrier wait expired")), "{e:?}");
        assert_eq!(e.groups.iter().map(|g| g.count).sum::<u32>(), 3);
        assert_eq!(e.groups.iter().map(|g| g.line).collect::<Vec<_>>(), [6, 7, 8]);
        let h = health_log(&game, &boot).unwrap();
        assert_eq!(h.log.errors, 3);
        assert_eq!(h.entries.len(), 3);
        assert!(h.entries.iter().all(|x| !x.text.contains("bounded barrier wait expired")), "{h:?}");
        let _ = std::fs::remove_dir_all(&game);
    }

    #[test]
    fn concurrent_count_errors_does_not_double_count() {
        let dir = std::env::temp_dir().join(format!("kl-logerr-conc-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let path = dir.join("kiln.log");
        let t0 = SystemTime::now();
        let mut text = String::from("[I 02:00:00.000] [kiln] Kiln 0.2.0-dev starting (pid 777)\n");
        for i in 0..20 {
            text.push_str(&format!("[E 02:00:{i:02}.000] [kiln] boom {i}\n"));
        }
        put(&path, &text, t0);
        let threads: Vec<_> = (0..6)
            .map(|_| {
                let p = path.clone();
                std::thread::spawn(move || count_errors(&p).unwrap().1)
            })
            .collect();
        for th in threads {
            let res = th.join().unwrap();
            assert_eq!(res.errors, 20);
            assert_eq!(res.first.len(), 5);
            // (kiln#344) "boom 0" to "boom 19" say one thing: one group, its first line the file's second
            assert_eq!(res.groups.iter().map(|g| g.count).sum::<u32>() + res.ungrouped, res.errors, "{res:?}");
            assert_eq!(res.groups.iter().map(|g| (g.key.as_str(), g.count, g.line)).collect::<Vec<_>>(), [("[kiln] boom #", 20, 2)]);
        }
        // more lines, read by several callers at once from the kept offset: each line is counted once, in its group,
        // with the line number it has in the file (the catch-up of a caller that another one overtook included)
        for (i, word) in ["alpha", "beta", "gamma", "delta", "epsilon"].iter().cycle().take(30).enumerate() {
            text.push_str(&format!("[E 02:01:{:02}.000] [kiln] {word} failed {i} times\n   at Kiln.{word}()\n", i % 60));
        }
        put(&path, &text, t0 + Duration::from_secs(5));
        let threads: Vec<_> = (0..8)
            .map(|_| {
                let p = path.clone();
                std::thread::spawn(move || count_errors(&p).unwrap().1)
            })
            .collect();
        for th in threads {
            let res = th.join().unwrap();
            assert_eq!(res.errors, 50, "{res:?}");
            assert_eq!(res.groups.iter().map(|g| g.count).sum::<u32>() + res.ungrouped, res.errors, "{res:?}");
            assert_eq!(res.groups.iter().map(|g| (g.count, g.line)).collect::<Vec<_>>(), [(20, 2), (6, 22), (6, 24), (6, 26), (6, 28), (6, 30)]);
        }
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// (kiln#344) What a line says, the same each time it is said.
    #[test]
    fn group_keys_leave_out_the_time_and_numbers() {
        let k = |l: &str| group_key(l);
        assert_eq!(k("[E 02:00:20.749] [kiln] kiln service tick 'brains' threw (1x): boom"), "[kiln] kiln service tick 'brains' threw (#x): boom");
        assert_eq!(k("[E 02:00:22.073] [kiln] kiln service tick 'brains' threw (12x): boom"), k("[E 09:59:59.999] [kiln] kiln service tick 'brains' threw (1x): boom"));
        assert_eq!(k("[E 01:00:00.000] [host] mod xhl-vein-mining 1.0.0 not loaded: took 12 ms at 0x7ff6a1b2"), "[host] mod xhl-vein-mining # not loaded: took # ms at #");
        // a number inside a word stays: dinput8.dll, kiln2, a 64bit build, the 2nd try
        assert_eq!(k("[E 01:00:00.000] [proxy] dinput8.dll from kiln2: 64bit, 2nd try"), "[proxy] dinput8.dll from kiln2: 64bit, 2nd try");
        // without a time, and the line's end trimmed
        assert_eq!(k("[E] [kiln] boom 3   \r"), "[kiln] boom #");
        // cut to 300 characters
        assert_eq!(k(&format!("[E 01:00:00.000] {}", "a".repeat(500))).chars().count(), LINE_CHARS);
    }

    /// (kiln#344) Past 64 kinds of error line, further kinds are counted, in no group; the kept kinds still count.
    #[test]
    fn groups_stop_at_64_and_the_rest_are_counted() {
        let dir = std::env::temp_dir().join(format!("kl-logerr-cap-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let path = dir.join("kiln.log");
        let word = |i: usize| format!("{}{}", (b'a' + (i / 26) as u8) as char, (b'a' + (i % 26) as u8) as char);
        let mut text = String::from("[I 02:00:00.000] [kiln] Kiln 0.2.0-dev starting (pid 777)\n");
        for i in 0..70 {
            text.push_str(&format!("[E 02:00:01.000] [kiln] kind {} broke\n", word(i)));
        }
        // once more each: one kept kind, one past the cap
        text.push_str("[E 02:00:02.000] [kiln] kind aa broke\n[E 02:00:02.000] [kiln] kind cr broke\n");
        put(&path, &text, SystemTime::now());
        let (_, e) = count_errors(&path).unwrap();
        assert_eq!(e.errors, 72);
        assert_eq!(e.groups.len(), MAX_GROUPS);
        assert_eq!(e.ungrouped, 7, "six kinds past the cap and one of them again");
        assert_eq!(e.groups[0].count, 2);
        assert_eq!(e.groups.iter().map(|g| g.count).sum::<u32>() + e.ungrouped, e.errors);
        assert_eq!(e.groups[63].line, 65);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// (kiln#344) launch_health_log: the same run's kiln.log only (None where launch_state.log is None), each error line of
    /// a group with the lines under it, capped, and keys that are the groups' own.
    #[test]
    fn the_health_log_is_the_runs_error_lines_with_their_stack_traces() {
        let game = std::env::temp_dir().join(format!("kl-healthlog-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&game);
        let t0 = SystemTime::now() - Duration::from_secs(600);
        let boot: kiln_manage::state::BootJson = serde_json::from_str(
            r#"{"format":1,"kiln":"0.2.0-dev","pid":384,"written":"2026-11-06T07:00:02Z","side":"client","hooks":true,"profile":{"mode":"active"}}"#,
        )
        .unwrap();
        let logs = game.join("kiln/logs");
        // no boot.json, no kiln.log: nothing, as launch_state.log
        assert!(health_log(&game, &boot).is_none() && log_errors(&game, &boot).is_none());
        put(&game.join("kiln/state/boot.json"), "{}", t0 + Duration::from_secs(60));
        assert!(health_log(&game, &boot).is_none() && log_errors(&game, &boot).is_none());
        let mut text = String::from("[I 02:00:00.000] [kiln] Kiln 0.2.0-dev starting (pid 384)\n");
        text.push_str("[E 02:00:01.000] [host] mod xhl-vein-mining 1.0.0 not loaded: mod xhl-vein-mining: OnLoad failed (boom)\n");
        text.push_str("System.InvalidOperationException: boom\n   at Xhl.Core.Start()\n   at Kiln.Host.Mods.Load()\n");
        text.push_str("[W 02:00:01.500] [host] slow\n   not the error's\n");
        // 25 of one kind: 20 sent; the first one with 45 lines under it: 40 sent
        for i in 0..25 {
            text.push_str(&format!("[E 02:00:{:02}.000] [kiln] tick threw ({}x): wrong thread\n", 2 + i, i + 1));
            if i == 0 {
                for j in 0..45 {
                    text.push_str(&format!("   at Frame{j}()\n"));
                }
            }
        }
        text.push_str("[E 02:00:59.000] [kiln] last");
        put(&logs.join("kiln.log"), &text, t0 + Duration::from_secs(70));
        let h = health_log(&game, &boot).unwrap();
        // the same count as launch_state's, from the same rules (the line still being written is not counted)
        let e = log_errors(&game, &boot).unwrap();
        assert_eq!((h.log.errors, &h.log.groups, h.log.ungrouped), (e.errors, &e.groups, e.ungrouped));
        assert_eq!(h.log.errors, 26);
        assert!(h.truncated);
        let first = &h.entries[0];
        assert_eq!(first.line, 2);
        assert!(first.text.starts_with("[E 02:00:01.000] [host] mod xhl-vein-mining 1.0.0 not loaded"));
        assert_eq!(first.more, ["System.InvalidOperationException: boom", "   at Xhl.Core.Start()", "   at Kiln.Host.Mods.Load()"]);
        let ticks: Vec<_> = h.entries.iter().filter(|x| x.key == h.log.groups[1].key).collect();
        assert_eq!(ticks.len(), HEALTH_ENTRIES);
        assert_eq!(ticks[0].line, h.log.groups[1].line);
        assert_eq!(ticks[0].line, 8);
        assert_eq!(ticks[0].more.len(), HEALTH_MORE);
        assert_eq!(ticks[0].more[0], "   at Frame0()");
        assert_eq!(ticks[1].line, 8 + 46);
        assert!(ticks[1].more.is_empty());
        // every entry's key is its group's
        assert!(h.entries.iter().all(|x| h.log.groups.iter().any(|g| g.key == x.key)));
        assert_eq!(h.entries.len(), 1 + HEALTH_ENTRIES);
        // under the caps: nothing left out
        let small = format!("[I 02:00:00.000] [kiln] Kiln 0.2.0-dev starting (pid 384)\n[E 02:00:01.000] [kiln] once\n   at A()\n");
        put(&logs.join("kiln.log"), &small, t0 + Duration::from_secs(80));
        let h = health_log(&game, &boot).unwrap();
        assert!(!h.truncated);
        assert_eq!(h.entries, [HealthLogEntry { line: 2, key: "[kiln] once".into(), text: "[E 02:00:01.000] [kiln] once".into(), more: vec!["   at A()".into()] }]);
        // another process's log
        let other: kiln_manage::state::BootJson = serde_json::from_value(serde_json::json!({
            "format": 1, "kiln": "0.2.0-dev", "pid": 512, "written": "2026-11-06T07:00:02Z", "side": "client", "hooks": true, "profile": { "mode": "active" }
        }))
        .unwrap();
        assert!(health_log(&game, &other).is_none() && log_errors(&game, &other).is_none());
        // a new start died before writing boot.json: kiln.prev.log is newer than boot.json
        put(&logs.join("kiln.prev.log"), &small, t0 + Duration::from_secs(120));
        assert!(health_log(&game, &boot).is_none() && log_errors(&game, &boot).is_none());
        let _ = std::fs::remove_dir_all(&game);
    }

    /// (kiln#344) Only Kiln's own entries (`[E 12:00:01.000] `, `[W] `: its five levels) end an error's stack trace; a
    /// trace's own `[0x7ff...]`, `[Kiln.Host]` or `[A] ...` lines stay under it. The lines under entries are capped in all.
    #[test]
    fn stack_traces_end_at_kilns_own_entries_and_are_capped_in_all() {
        for (line, entry) in [
            ("[E 02:00:01.000] [kiln] x", true), ("[W 02:00:01.000] [kiln] x", true), ("[I] [kiln] x", true), ("[D 02:00:01.000] x", true),
            ("[T 02:00:01.000] x", true), ("[E]", true), ("[0x7ff6a1b2] kiln-core.dll+0x1234", false), ("[Kiln.Host] at Load()", false),
            ("[A] inner", false), ("[E x] not a time", false), ("[e 02:00:01.000] x", false), ("   at A()", false), ("", false), ("[", false),
        ] {
            assert_eq!(starts_entry(line.as_bytes()), entry, "{line:?}");
        }
        let game = std::env::temp_dir().join(format!("kl-healthtrace-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&game);
        let t0 = SystemTime::now() - Duration::from_secs(600);
        let boot: kiln_manage::state::BootJson = serde_json::from_str(
            r#"{"format":1,"kiln":"0.2.0-dev","pid":384,"written":"2026-11-06T07:00:02Z","side":"client","hooks":true,"profile":{"mode":"active"}}"#,
        )
        .unwrap();
        put(&game.join("kiln/state/boot.json"), "{}", t0 + Duration::from_secs(60));
        let mut text = String::from("[I 02:00:00.000] [kiln] Kiln 0.2.0-dev starting (pid 384)\n");
        text.push_str("[E 02:00:01.000] [kiln] native fault in Tick\n[0x7ff6a1b2] kiln-core.dll+0x1234\n[Kiln.Host] at Load()\n[A] inner\n");
        text.push_str("[W 02:00:01.500] [kiln] after\n[0x1] not the error's\n");
        put(&game.join("kiln/logs/kiln.log"), &text, t0 + Duration::from_secs(70));
        let h = health_log(&game, &boot).unwrap();
        assert_eq!(h.entries.len(), 1);
        assert_eq!(h.entries[0].more, ["[0x7ff6a1b2] kiln-core.dll+0x1234", "[Kiln.Host] at Load()", "[A] inner"]);
        assert!(!h.truncated);
        // six kinds, 20 times each, 40 lines under each: 4,800 lines, of which 4,000 are sent, the earlier entries' first
        let mut text = String::from("[I 02:00:00.000] [kiln] Kiln 0.2.0-dev starting (pid 384)\n");
        for i in 0..120 {
            text.push_str(&format!("[E 02:00:01.000] [kiln] kind {} broke\n", ["a", "b", "c", "d", "e", "f"][i % 6]));
            for j in 0..40 {
                text.push_str(&format!("   at F{j}()\n"));
            }
        }
        put(&game.join("kiln/logs/kiln.log"), &text, t0 + Duration::from_secs(80));
        let h = health_log(&game, &boot).unwrap();
        assert_eq!((h.log.errors, h.entries.len()), (120, 120));
        assert_eq!(h.entries.iter().map(|e| e.more.len()).sum::<usize>(), HEALTH_MORE_TOTAL);
        assert_eq!(h.entries[0].more.len(), HEALTH_MORE);
        assert!(h.entries[119].more.is_empty());
        assert!(h.truncated);
        let _ = std::fs::remove_dir_all(&game);
    }
}

// Retain the process identity through exit: state_file_is_current requires a live process and cannot be used then.
#[derive(Default)]
struct StopRun {
    identity: Option<kiln_manage::stopped_start::StartIdentity>,
    result: Option<kiln_manage::stopped_start::StoppedStart>,
    looked: Looked,
}

/// How often the files of a stop are read again while they look the same: one could not be opened a moment ago (a virus
/// scanner).
const STOP_AGAIN: std::time::Duration = std::time::Duration::from_secs(30);
/// How long after a change they are read at every look.
const STOP_SETTLES: std::time::Duration = std::time::Duration::from_secs(5);

/// What a look for a stop was made from: the run it is about, and the times and sizes of the files it reads.
#[derive(Clone, PartialEq)]
struct StopInputs {
    began_ms: i64,
    pid: Option<u32>,
    ended: bool,
    files: [Option<(std::time::SystemTime, u64)>; 4],
}

impl StopInputs {
    fn of(game: &std::path::Path, run: &kiln_manage::stopped_start::StartIdentity) -> StopInputs {
        let files = ["roster-refused.json", "content-refused.json", "boot.json", "progress.json"].map(|name| {
            std::fs::metadata(game.join("kiln/state").join(name)).ok().and_then(|m| Some((m.modified().ok()?, m.len())))
        });
        StopInputs { began_ms: run.began_ms, pid: run.pid, ended: run.ended_ms.is_some(), files }
    }
}

/// The last look for a stop. The watcher asks every second, for as long as the launcher is open after a game: the files
/// are read and parsed only when one of them or the run changed (33.30 read them every second, also while the game ran),
/// and for [`STOP_SETTLES`] after that: a second write in the same tick of the file system's clock changes no time, and a
/// file may not be whole at the first look.
#[derive(Default)]
struct Looked(Option<LastLook>);

struct LastLook {
    inputs: StopInputs,
    changed: std::time::Instant,
    at: std::time::Instant,
}

impl Looked {
    fn due(&mut self, inputs: StopInputs, now: std::time::Instant) -> bool {
        let changed = match &self.0 {
            Some(l) if l.inputs == inputs => {
                if now.duration_since(l.changed) >= STOP_SETTLES && now.duration_since(l.at) < STOP_AGAIN {
                    return false;
                }
                l.changed
            }
            _ => now,
        };
        self.0 = Some(LastLook { inputs, changed, at: now });
        true
    }
}
static STOPS: std::sync::LazyLock<std::sync::Mutex<std::collections::HashMap<String, StopRun>>> = std::sync::LazyLock::new(Default::default);

fn adopt_stop_process(run: &mut StopRun, pid: u32, at: i64, began: Option<i64>) {
    if began.is_none_or(|b| at >= b - 1000)
        && run.identity.as_ref().is_none_or(|i| i.began_ms != at)
    {
        *run = StopRun { identity: Some(kiln_manage::stopped_start::StartIdentity {
            pid: cfg!(windows).then_some(pid), began_ms: at, ended_ms: None,
        }), result: None, looked: Looked::default() };
    }
}

pub(crate) fn observe_stop(g: &kiln_manage::game::GameInstall, pid: Option<u32>) {
    use kiln_manage::{stopped_start as ss, start_progress as sp};
    let began = STARTS.lock().unwrap_or_else(|e| e.into_inner()).get(&g.id).filter(|s| s.asked && !s.vanilla()).map(|s| s.began + s.steps.iter().find(|step| step.id == "steam").map_or(0, |step| step.ms as i64));
    let mut all = STOPS.lock().unwrap_or_else(|e| e.into_inner());
    let run = all.entry(g.id.clone()).or_default();
    if let Some(pid) = pid {
        if let Some(at) = kiln_manage::proc::start_time(pid).map(sp::unix_ms) {
            adopt_stop_process(run, pid, at, began);
        }
    } else if let Some(i) = &mut run.identity {
        i.ended_ms.get_or_insert_with(now_ms);
    }
    if run.identity.is_none() && let Some(asked) = began {
        run.identity = ss::failed_identity(&g.path, asked, now_ms());
    }
    let Some(identity) = &mut run.identity else { return };
    if run.result.is_some() || !run.looked.due(StopInputs::of(&g.path, identity), std::time::Instant::now()) { return; }
    if pid.is_some() && let Some((progress, _)) = sp::read_progress(g) {
        identity.pid = Some(progress.pid);
    }
    // A stop is final even while the client's message box is still open. Only deliberate stop evidence qualifies.
    if let Some(mut stop) = ss::read(&g.path, identity, &Default::default()) {
        if let Ok(d) = dirs() && let Ok(entries) = kiln_manage::library::list(&d, Some(kiln_manage::manifest::ModKind::Kiln)) {
            let lib_names: std::collections::BTreeMap<String, String> = entries.into_iter().map(|e| (e.id, e.name)).collect();
            if let Some(named) = ss::read(&g.path, identity, &lib_names) {
                stop = named;
            }
        }
        identity.pid = Some(stop.pid);
        let detail = if stop.causes.is_empty() {
            stop.reason.clone()
        } else {
            let cs: Vec<String> = stop.causes.iter().map(|c| match c.mod_id.as_deref() {
                Some(id) => format!("{id}: {}", c.message),
                None => c.message.clone(),
            }).collect();
            format!("{} ({})", stop.reason, cs.join("; "))
        };
        crate::commands::app::launcher_log("stopped start", &format!("{}: {detail}", g.id));
        run.result = Some(stop);
    }
}

#[cfg(test)]
mod stop_process_tests {
    use super::*;

    /// A launcher that sat open for a minute after a game read the stop's files sixty times; now twice, and at once when
    /// one of them changes or the game ends.
    #[test]
    fn the_stops_files_are_read_when_they_change() {
        let tmp = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "stop-looked").unwrap();
        std::fs::create_dir_all(tmp.path().join("kiln/state")).unwrap();
        std::fs::write(tmp.path().join("kiln/state/boot.json"), b"{}").unwrap();
        let mut run = kiln_manage::stopped_start::StartIdentity { pid: None, began_ms: 1000, ended_ms: None };
        let mut looked = Looked::default();
        let t0 = std::time::Instant::now();
        let at = |s: u64| t0 + std::time::Duration::from_secs(s);
        let mut reads = |run: &kiln_manage::stopped_start::StartIdentity, from: u64, to: u64| {
            (from..to).filter(|s| looked.due(StopInputs::of(tmp.path(), run), at(*s))).count()
        };
        // each second while they may still be written (a second write in the same tick of the file system's clock, a file
        // that was not whole yet), then twice a minute
        assert_eq!(reads(&run, 0, 60), 6);
        std::fs::write(tmp.path().join("kiln/state/boot.json"), b"{\"format\":1}").unwrap();
        assert_eq!(reads(&run, 60, 80), 5, "a file was written");
        run.ended_ms = Some(2000);
        assert_eq!(reads(&run, 80, 100), 5, "the game ended");
        std::fs::write(tmp.path().join("kiln/state/roster-refused.json"), b"{}").unwrap();
        assert_eq!(reads(&run, 100, 120), 5, "a file appeared");
        assert_eq!(reads(&run, 120, 420), 10, "an open launcher after a game");
    }
    #[test]
    fn a_later_external_process_replaces_the_refused_run_without_a_launcher_request() {
        let stop = kiln_manage::stopped_start::StoppedStart {
            kind: kiln_manage::stopped_start::StopKind::Roster, reason: "full".into(), mods: vec![], names: vec![], advice: "switch one off".into(),
            utc: "2026-11-15T12:00:00Z".into(), exit_code: 19202, pid: 42, causes: vec![],
        };
        let mut run = StopRun { identity: Some(kiln_manage::stopped_start::StartIdentity {
            pid: Some(42), began_ms: 1000, ended_ms: Some(1500),
        }), result: Some(stop.clone()), looked: Looked::default() };
        adopt_stop_process(&mut run, 9000, 2000, None);
        assert_eq!(run.identity.as_ref().unwrap().began_ms, 2000);
        assert!(run.result.is_none(), "old refusal must not be returned for the later Steam process");
        run.result = Some(stop.clone());
        adopt_stop_process(&mut run, 42, 2000, None);
        assert_eq!(run.result, Some(stop), "the refused process with its message box still open keeps its notice");
        let mut fresh = StopRun::default();
        adopt_stop_process(&mut fresh, 9000, 3000, None);
        assert_eq!(fresh.identity.unwrap().began_ms, 3000, "reopening during a Steam start adopts its identity");
    }
}

/// (0.2.0-dev.31.13) One start at a time: a start Steam was asked for (or a direct start's) holds the next one, Kiln and
/// Vanilla alike, until its game is seen, the window's wait is over, the window ends it (Stop waiting) or it fails.
#[cfg(test)]
mod guard_tests {
    use super::*;
    use kiln_manage::launch::{LaunchMode, Starter};
    use kiln_manage::start_progress::{LauncherStart, STEAM_WAIT_MS};

    /// Play pressed for `id` at `at` with `mode` (what launch_begin records, without a game folder).
    fn begin(id: &str, mode: LaunchMode, at: i64) {
        let cook = (mode == LaunchMode::Profile).then(Vec::new);
        let mut t = LauncherStart::new(at, cook, None, None);
        t.mode = Some(mode);
        STARTS.lock().unwrap().insert(id.to_owned(), t);
    }

    /// launch_play's steps for `id`: the profile, then Steam asked through `open` (dry: nothing is opened), with the
    /// claim held meanwhile as start_game holds it. The record is dropped on a failure, as start_game drops it.
    fn play(id: &str, open: &dyn Fn(&str) -> Result<(), Error>) -> Result<(), Error> {
        let _claim = claim(id, now_ms())?;
        track(id, |t| t.begin("profile", now_ms()));
        let spawn = |_: &kiln_manage::direct::DirectCommand, _: &Path| -> Result<(), Error> { unreachable!("no direct start here") };
        let r = with_starter(id, None, false, open, &spawn, &|_, _| {}, |s| match s {
            Starter::Steam(f) => f("steam://rungameid/1203620"),
            Starter::Direct(..) => unreachable!(),
        });
        if let Err(e) = &r {
            failed(id, e);
        }
        r
    }

    fn steam_ok(_: &str) -> Result<(), Error> {
        Ok(())
    }

    fn refused(r: Result<(), Error>) -> bool {
        match r {
            Err(e) => {
                assert_eq!(e.code, kiln_manage::ErrorCode::Busy);
                assert_eq!(e.message, "The game is already starting.");
                assert_eq!(e.detail.as_ref().and_then(|d| d["kind"].as_str()), Some(ALREADY_STARTING));
                true
            }
            Ok(()) => false,
        }
    }

    /// The watcher reads every process each second only while a start waits for its game.
    #[test]
    fn a_start_is_asked_from_steam_until_its_game_is_seen() {
        let id = "guard-asked";
        let mine = || STARTS.lock().unwrap().get(id).is_some_and(|t| t.asked && !t.seen);
        begin(id, LaunchMode::Vanilla, now_ms());
        assert!(!mine());
        play(id, &steam_ok).unwrap();
        assert!(mine() && start_asked(), "Steam was asked");
        track(id, |t| t.seen = true);
        assert!(!mine());
        forget(id);
    }

    /// "Cook again" waits for a start with mods from Play to Steam asked: the start takes the game's lock next.
    #[test]
    fn a_start_with_mods_is_on_its_way_until_steam_is_asked() {
        let id = "guard-coming";
        assert!(!start_coming(id));
        begin(id, LaunchMode::Profile, now_ms());
        assert!(start_coming(id), "Play pressed: the cook, the warning before Play");
        play(id, &|_| {
            assert!(start_coming(id), "launch_play is inside the start");
            Ok(())
        })
        .unwrap();
        assert!(!start_coming(id), "Steam was asked: a cook is refused now (cook::AFTER_START), not made to wait");
        forget(id);
        // a vanilla start takes no lock: nothing waits for it
        begin(id, LaunchMode::Vanilla, now_ms());
        assert!(!start_coming(id));
        forget(id);
    }

    #[test]
    fn a_vanilla_start_steam_was_asked_for_refuses_a_second_vanilla_and_a_kiln_start() {
        let id = "guard-vanilla";
        begin(id, LaunchMode::Vanilla, now_ms());
        play(id, &steam_ok).unwrap();
        let t = STARTS.lock().unwrap().get(id).cloned().unwrap();
        assert!(t.asked && t.vanilla(), "the Vanilla start is tracked and Steam was asked: {t:?}");
        // a second Play of either kind: launch_begin and launch_play (and launch_confirm) refuse it
        assert!(refused(refuse_pending(id, now_ms())), "a second launch_begin");
        assert!(refused(play(id, &|_| panic!("Steam asked a second time"))), "a second Vanilla launch_play");
        assert!(refused(claim(id, now_ms()).map(|_| ())), "a Kiln start's launch_play");
        // the refusal leaves the pending start as it was (no launch_end, no forget)
        assert_eq!(STARTS.lock().unwrap().get(id), Some(&t));
        forget(id);
    }

    #[test]
    fn a_kiln_start_steam_was_asked_for_refuses_a_vanilla_start() {
        let id = "guard-kiln";
        begin(id, LaunchMode::Profile, now_ms());
        // the cook ran, then launch_play
        track(id, |t| t.cook_done(now_ms()));
        play(id, &steam_ok).unwrap();
        assert!(refused(refuse_pending(id, now_ms())), "Vanilla's launch_begin");
        assert!(refused(play(id, &|_| panic!("Steam asked a second time"))), "Vanilla's launch_play");
        forget(id);
    }

    #[test]
    fn a_launch_play_inside_its_start_refuses_another_until_it_is_done() {
        let id = "guard-inflight";
        begin(id, LaunchMode::Vanilla, now_ms());
        let held = claim(id, now_ms()).unwrap();
        // the first launch_play has not asked Steam yet (it writes the play-once file): a second one waits for nothing
        assert!(refused(claim(id, now_ms()).map(|_| ())));
        assert!(refused(refuse_pending(id, now_ms())));
        drop(held);
        // done (here without Steam asked: a refusal before it): nothing holds the next start
        assert!(refuse_pending(id, now_ms()).is_ok());
        forget(id);
    }

    #[test]
    fn nothing_holds_a_start_before_steam_is_asked() {
        // Play pressed, the cook or the warning before Play under way: the next Play replaces that start, as before
        let id = "guard-unasked";
        begin(id, LaunchMode::Profile, now_ms());
        assert!(refuse_pending(id, now_ms()).is_ok());
        begin(id, LaunchMode::Vanilla, now_ms());
        track(id, |t| t.begin("profile", now_ms()));
        assert!(refuse_pending(id, now_ms()).is_ok());
        forget(id);
    }

    #[test]
    fn the_hold_ends_when_the_game_is_seen() {
        for (id, mode) in [("guard-seen-vanilla", LaunchMode::Vanilla), ("guard-seen-kiln", LaunchMode::NoMods)] {
            begin(id, mode, now_ms());
            play(id, &steam_ok).unwrap();
            assert!(refused(refuse_pending(id, now_ms())));
            // the watcher's round sees the game's process (the game-running checks refuse a second start from now on)
            prune(id, true);
            assert!(refuse_pending(id, now_ms()).is_ok(), "{mode:?}");
            // a Vanilla start is over then (nothing of Kiln to follow); a Kiln start goes on being followed
            assert_eq!(STARTS.lock().unwrap().contains_key(id), mode != LaunchMode::Vanilla, "{mode:?}");
            forget(id);
        }
    }

    #[test]
    fn the_hold_ends_with_the_windows_wait() {
        let id = "guard-timeout";
        begin(id, LaunchMode::Vanilla, now_ms());
        play(id, &steam_ok).unwrap();
        let now = now_ms();
        assert!(refused(refuse_pending(id, now + STEAM_WAIT_MS as i64 - 1_000)));
        // the window offers Play again after STEAM_WAIT_MS: that Play is not refused, and replaces the start as before
        assert!(refuse_pending(id, now + STEAM_WAIT_MS as i64 + 1_000).is_ok());
        assert!(claim(id, now + STEAM_WAIT_MS as i64 + 1_000).is_ok());
        assert!(STARTS.lock().unwrap().get(id).is_some_and(|t| t.holds_next_start(now) && !t.holds_next_start(now + STEAM_WAIT_MS as i64 + 1_000)));
        forget(id);
    }

    #[test]
    fn the_hold_ends_when_the_window_stops_waiting() {
        let id = "guard-cancel";
        begin(id, LaunchMode::Vanilla, now_ms());
        play(id, &steam_ok).unwrap();
        assert!(refused(refuse_pending(id, now_ms())));
        // Stop waiting (and a Play that failed in the window): launch_end
        tauri::async_runtime::block_on(launch_end(id.to_owned())).unwrap();
        assert!(refuse_pending(id, now_ms()).is_ok());
        assert!(!STARTS.lock().unwrap().contains_key(id));
    }

    #[test]
    fn the_hold_ends_when_the_start_fails() {
        let id = "guard-failed";
        begin(id, LaunchMode::Vanilla, now_ms());
        // Steam's opener failed: the start is over, and the claim went with it
        let e = play(id, &|_| Err(Error::new(kiln_manage::ErrorCode::Io, "xdg-open failed"))).unwrap_err();
        assert_eq!(e.code, kiln_manage::ErrorCode::Io);
        assert!(!STARTS.lock().unwrap().contains_key(id));
        assert!(refuse_pending(id, now_ms()).is_ok());
        // and Play again goes through
        begin(id, LaunchMode::Vanilla, now_ms());
        play(id, &steam_ok).unwrap();
        forget(id);
    }

    /// What launch_begin does for `id` (`running`: the game runs now), the record built as `begin` builds it.
    fn launch_begin_with(id: &str, mode: LaunchMode, running: bool, meanwhile: impl FnOnce()) -> Result<(), Error> {
        let up = || if running { Err(Error::new(kiln_manage::ErrorCode::GameRunning, "Close the game first.")) } else { Ok(()) };
        begin_start(id, up, || {
            // (the record is built from the game's folder: the cook plan, the fingerprint; another start goes on meanwhile)
            meanwhile();
            let mut t = LauncherStart::new(now_ms(), (mode == LaunchMode::Profile).then(Vec::new), None, None);
            t.mode = Some(mode);
            Ok(t)
        })
    }

    #[test]
    fn a_start_steam_was_asked_for_while_launch_begin_built_its_record_is_not_overwritten() {
        // Play pressed in two windows: the first one's launch_play asks Steam while the second one's launch_begin reads
        // the game's folder for its record. That record must not replace the asked one (its `asked` would be lost, and
        // the second window's launch_play would then ask Steam again)
        let id = "guard-begin-race";
        begin(id, LaunchMode::Vanilla, now_ms());
        let r = launch_begin_with(id, LaunchMode::Vanilla, false, || play(id, &steam_ok).unwrap());
        assert!(refused(r), "the second launch_begin is refused once the first start asked Steam");
        assert!(STARTS.lock().unwrap().get(id).is_some_and(|t| t.asked), "the asked start stays the game's start");
        assert!(refused(play(id, &|_| panic!("Steam asked a second time"))), "the second launch_play");
        forget(id);
    }

    #[test]
    fn launch_begin_says_game_running_first() {
        // the game's process is there and the watcher's round has not marked the start seen yet: the game runs, which is
        // what launch_play says too, not "already starting"
        let id = "guard-begin-running";
        begin(id, LaunchMode::Profile, now_ms());
        play(id, &steam_ok).unwrap();
        let e = launch_begin_with(id, LaunchMode::Vanilla, true, || {}).unwrap_err();
        assert_eq!(e.code, kiln_manage::ErrorCode::GameRunning);
        assert!(STARTS.lock().unwrap().get(id).is_some_and(|t| t.asked), "the pending start is left as it is");
        // not running: the refusal of a pending start, as before
        assert!(refused(launch_begin_with(id, LaunchMode::Vanilla, false, || {})));
        // nothing pending: launch_begin records the new start
        forget(id);
        launch_begin_with(id, LaunchMode::Vanilla, false, || {}).unwrap();
        assert!(STARTS.lock().unwrap().get(id).is_some_and(|t| t.vanilla() && !t.asked));
        forget(id);
    }

    #[test]
    fn a_vanilla_starts_timeline_says_it_is_vanilla() {
        let id = "guard-timeline";
        let at = now_ms();
        begin(id, LaunchMode::Vanilla, at);
        play(id, &steam_ok).unwrap();
        let t = STARTS.lock().unwrap().get(id).cloned().unwrap();
        let tl = kiln_manage::start_progress::timeline(&kiln_manage::start_progress::Inputs { launcher: Some(&t), now: now_ms(), ..Default::default() }).unwrap();
        assert_eq!(tl.mode, Some(LaunchMode::Vanilla));
        assert_eq!(tl.phase, kiln_manage::start_progress::Phase::Launcher);
        assert!(tl.steps.iter().any(|s| s.id == "steam" && s.state == kiln_manage::start_progress::StepState::Running), "{tl:?}");
        assert!(tl.steps.iter().all(|s| s.id != "cook"), "a Vanilla start cooks nothing");
        let json = serde_json::to_value(&tl).unwrap();
        assert_eq!(json["mode"], "vanilla");
        forget(id);
        // a start without a mode says none (the field is left out)
        let plain = LauncherStart::new(at, None, None, None);
        let tl = kiln_manage::start_progress::timeline(&kiln_manage::start_progress::Inputs { launcher: Some(&plain), now: at, ..Default::default() }).unwrap();
        assert!(serde_json::to_value(&tl).unwrap().get("mode").is_none());
    }

    #[test]
    fn launch_state_bridge_keeps_verified_local_binding_reports_and_strips_mismatched_ones() {
        let game = std::env::temp_dir().join(format!("kl-libbridge-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&game);
        let state_path = game.join("kiln/state/mods.json");
        let valid_remedy = kiln_manage::library_state::UNSUPPORTED_LOCAL_REMEDY;
        let valid_summary = format!("market 2.3.1 provides market:api.quote. authority/world Unsupported. {valid_remedy}");
        let member = serde_json::json!({
            "id": "market:api.quote",
            "kind": "call",
            "direction": "provides",
            "stage": "invoke",
            "role": "authority",
            "scope": "world",
            "provider": "market",
            "providerVersion": "2.3.1",
            "packageRange": null,
            "contractRange": null,
            "contractVersion": "1.1.0",
            "optional": false,
            "chain": ["market"],
            "generation": 0,
            "status": "Unsupported",
            "conflictField": null,
            "caller": null,
            "executionOwner": "market",
            "lastResult": null,
            "calls": 0,
            "refusals": 0,
            "cycle": false,
            "truncated": false,
            "aliases": [],
            "order": [],
            "remedy": valid_remedy,
            "summary": valid_summary
        });
        let market_row = serde_json::json!({
            "id": "market",
            "version": "2.3.1",
            "state": "failed",
            "side": "server",
            "library": {
                "format": 1, "api": "0.2.63", "build": "0.2.0-dev",
                "owner": "market", "version": "2.3.1", "side": "server",
                "generation": 0, "truncated": false, "members": [member]
            }
        });
        let spoof_row = serde_json::json!({
            "id": "spoof",
            "version": "1.0.0",
            "state": "loaded",
            "side": "server",
            "library": {
                "format": 1, "api": "0.2.63", "build": "0.2.0-dev",
                "owner": "market", "version": "2.3.1", "side": "server",
                "generation": 0, "truncated": false, "members": []
            }
        });
        let cross_side_row = serde_json::json!({
            "id": "cross-side",
            "version": "1.0.0",
            "state": "loaded",
            "side": "client",
            "library": {
                "format": 1, "api": "0.2.63", "build": "0.2.0-dev",
                "owner": "cross-side", "version": "1.0.0", "side": "client",
                "generation": 0, "truncated": false, "members": []
            }
        });
        let payload = serde_json::json!({
            "format": 1, "pid": 42, "written": "2026-12-15T12:00:00Z",
            "generation": 2, "side": "server", "api": "0.2.63",
            "mods": [market_row, spoof_row, cross_side_row]
        });
        std::fs::create_dir_all(state_path.parent().unwrap()).unwrap();
        std::fs::write(&state_path, payload.to_string()).unwrap();
        let sanitized = read_sanitized_mods(&game).unwrap().unwrap();
        let serialized = serde_json::to_value(&sanitized).unwrap();
        assert!(sanitized.mods[0].library_report().is_some());
        assert!(serialized["mods"][0].get("library").is_some());
        assert!(serialized["mods"][1].get("library").is_none(), "cross-owner library must be stripped at bridge");
        assert!(serialized["mods"][2].get("library").is_none(), "cross-side library must be stripped at bridge");
        let _ = std::fs::remove_dir_all(&game);
    }
}
