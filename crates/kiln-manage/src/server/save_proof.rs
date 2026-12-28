//! (0.2.0-dev.33.35) Whether a stopping server's save is on disk, so that a game that hangs afterwards can be ended
//! without a warning about the save. On Linux a server now and then hangs while it takes Steam down
//! (docs/kiln/kilnctl.md, "A stop that hangs").
//!
//! Time never proves a save. A fact that is missing, or a line that reads differently, means "not proven": the old wait
//! and the old warning. [`Watch::proven`] needs all of these, and from the logs only lines written since the watch began
//! (the run's start, or this stop), so an earlier run or stop never speaks for this one:
//! - the game left its `Shutdown` state in time and logged no failed save. It stays there while a save is pending or
//!   running, a player's too, but goes on after 10 s even when one isn't finished (docs/re/saves.md, serverShutdown);
//! - Kiln.Saves logged the shutdown's own save, and its last line about a world write names the file, revision and time
//!   that are on disk now. A server without Kiln has no such line;
//! - the world file is whole, and the system puts it on the disk without an error (a full disk, a network drive);
//! - the mods' data of exactly this save is there: Kiln.Saves stages some for every save.
//!
//! A game is ended before its time is over only when it also hangs in that one step and nothing was written for
//! [`QUIET_LOOKS`] looks ([`Watch::poll`]). The save system, the world, the resources and the game's file system are down
//! by then, and the mods got their `OnUnload` before the save. Only the exit steps of Kiln and of native plugins come
//! later, and they can't run while the step hangs.
use super::console::split_game_line;
use serde::{Deserialize, Serialize};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

/// Looks in a row, at least [`LOOK_EVERY`] apart, that must find nothing written: 30 s. The step takes 0.2 s when it
/// works. Looks are counted, not time: after a suspended container or machine the clock jumps, but nothing could have been
/// written meanwhile.
const QUIET_LOOKS: u32 = if cfg!(test) { 3 } else { 30 };
const LOOK_EVERY: Duration = Duration::from_secs(1);
/// The game stops waiting for its saves after 10 s in the `Shutdown` state, finished or not.
const SAVE_LIMIT: Duration = Duration::from_secs(9);
/// The game's destruction step that hangs.
const STEAM_STEP: &str = "Init_Steamworks";
/// A longer directory is not one the game wrote (native/services/saves/save_budget.h has the same limit).
const DIRECTORY_MAX: u64 = 1 << 20;

/// A whole world file.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Saved {
    pub file: PathBuf,
    /// The world's id, as Kiln.Saves names its folder.
    pub world: String,
    pub revision: u32,
    /// When the game wrote it (UTC seconds, from its header).
    pub unix: u32,
    pub bytes: u64,
}

impl Saved {
    /// `world0.ksd, revision 18, 41.9 KB, 2026-12-25 09:14:20Z`
    pub fn text(&self) -> String {
        format!(
            "{}, revision {}, {}, {}",
            self.file.file_name().unwrap_or_default().to_string_lossy(),
            self.revision,
            crate::util::human_size(self.bytes),
            crate::util::fmt_utc(SystemTime::UNIX_EPOCH + Duration::from_secs(self.unix.into()))
        )
    }

    /// What every place says about such a stop.
    pub fn hung_text(&self) -> String {
        format!("the world is saved ({}). The game then hung while shutting down, so Kiln ended it", self.text())
    }
}

/// A world file, when it is whole and the system has put it on the disk. The header: `SV2C`, `+0x08` file size, `+0x0C`
/// world id, `+0x1C` revision, `+0x20` UTC seconds, `+0x28` where the directory begins, counted from this field, `+0x2C`
/// blob count. The blobs follow, one right after the other. The directory at the next multiple of 16: 20 bytes a blob
/// {name offset from the entry, name length, blob offset, size, checksum}, the names (docs/re/saves.md; all 80 world files
/// looked at are like this). The game writes the file from its start to its end, in place.
pub(super) fn whole_world(file: &Path) -> Option<Saved> {
    let mut f = std::fs::File::open(file).ok()?;
    let bytes = f.metadata().ok()?.len();
    let mut head = [0u8; 0x30];
    f.read_exact(&mut head).ok()?;
    let u32_at = |b: &[u8], at: usize| u32::from_le_bytes([b[at], b[at + 1], b[at + 2], b[at + 3]]);
    let (stored, at, count) = (u64::from(u32_at(&head, 0x08)), 0x28 + u64::from(u32_at(&head, 0x28)), u64::from(u32_at(&head, 0x2C)));
    if &head[..4] != b"SV2C" || stored != bytes || at >= bytes {
        return None;
    }
    let length = bytes - at;
    if length > DIRECTORY_MAX || count == 0 || count > length / 20 {
        return None;
    }
    f.seek(SeekFrom::Start(at)).ok()?;
    let mut dir = vec![0u8; length as usize];
    f.read_exact(&mut dir).ok()?;
    let mut end = head.len() as u64;
    for i in 0..count {
        let e = 20 * i;
        let n = |k: u64| u64::from(u32_at(&dir, (e + k) as usize));
        if e + n(0) + n(4) > length || n(8) != end {
            return None;
        }
        end += n(12);
    }
    if at != end.next_multiple_of(16) {
        return None;
    }
    #[cfg(unix)] // (Windows wants a file opened for writing here, and no Windows server is judged by this)
    f.sync_all().ok()?;
    Some(Saved {
        file: file.to_path_buf(),
        world: crate::saves::archive::read_sv2c_guid(file)?,
        revision: u32_at(&head, 0x1C),
        unix: u32_at(&head, 0x20),
        bytes,
    })
}

/// The whole lines a log gets from now on. A log that another file replaced, or that was emptied, is read from its start.
struct Tail {
    path: PathBuf,
    id: Option<(u64, u64)>,
    at: u64,
    rest: Vec<u8>,
}

impl Tail {
    fn new(path: PathBuf) -> Self {
        let md = std::fs::metadata(&path).ok();
        Self { id: md.as_ref().and_then(super::game::file_id), at: md.map_or(0, |m| m.len()), path, rest: Vec::new() }
    }

    fn each(&mut self, mut line: impl FnMut(&str)) {
        while let Ok(new) = self.read()
            && !new.is_empty()
        {
            self.rest.extend_from_slice(&new);
            let Some(end) = self.rest.iter().rposition(|&b| b == b'\n') else { continue };
            let whole: Vec<u8> = self.rest.drain(..=end).collect();
            String::from_utf8_lossy(&whole).lines().for_each(|l| line(l.trim_end_matches('\r')));
        }
    }

    fn read(&mut self) -> std::io::Result<Vec<u8>> {
        let mut f = std::fs::File::open(&self.path)?;
        let md = f.metadata()?;
        let id = super::game::file_id(&md);
        if id != self.id || md.len() < self.at {
            (self.id, self.at) = (id, 0);
            self.rest.clear();
        }
        f.seek(SeekFrom::Start(self.at))?;
        let mut new = Vec::new();
        f.take(8 << 20).read_to_end(&mut new)?;
        self.at += new.len() as u64;
        Ok(new)
    }
}

/// What the logs said.
#[derive(Debug, Default)]
struct Seen {
    /// The game's shutdown began.
    began: bool,
    /// How long the game was in its `Shutdown` state, once it left it.
    left: Option<Duration>,
    /// The game logged a failed save of its shutdown.
    failed: bool,
    /// The last destruction step the game began.
    step: Option<String>,
    /// Kiln's last line about a world write: the file, its revision and time. None: a failed one.
    written: Option<(String, u32, u32)>,
    /// Kiln wrote the shutdown's own save. (A leaving player can bring one more after it.)
    shutdown_save: bool,
    /// The last revision whose world write did not wait for its mods' data to be on disk.
    data_behind: Option<u32>,
}

impl Seen {
    fn game(&mut self, line: &str) {
        let Some((_, text)) = split_game_line(line) else { return };
        self.began |= text.starts_with("[app] Trigger gameflow shutdown");
        if !self.began {
            return;
        }
        if let Some(t) = text.strip_prefix("[game_server] Switching state from Shutdown to ") {
            self.left = t.split_once(" after ").and_then(|(_, d)| game_duration(d));
        } else if text.starts_with("[server] Failed to Save") {
            self.failed = true;
        } else if let Some(step) = text.strip_prefix("[app] start destruction step ") {
            self.step = Some(step.trim().to_string());
        }
    }

    /// kiln.log: `[I 09:14:20.195] [service:kiln-saves.dll] saves: ...`. The first `[...]` after the time is Kiln's own
    /// word for who logs, so a mod that logs the same text is not taken for Kiln.Saves.
    fn kiln(&mut self, line: &str) {
        let Some(text) = line.split_once("] ").and_then(|(_, t)| t.strip_prefix("[service:kiln-saves.dll] saves: ")) else { return };
        if let Some(t) = text.strip_prefix("world written: revision ") {
            self.written = written(t);
            self.shutdown_save |= t.contains("(shutdown save #");
        } else if text.starts_with("world write #") && text.contains(" FAILED ") {
            self.written = None;
        } else if let Some(t) = text.strip_prefix("the world write of revision ")
            && t.contains("an older generation of mod data")
        {
            self.data_behind = t.split(' ').next().and_then(|r| r.parse().ok());
        }
    }
}

/// `18, world0.ksd, header ok (rev 18, 1798190060), 20.1 ms after ...` -> (world0.ksd, 18, 1798190060)
fn written(t: &str) -> Option<(String, u32, u32)> {
    let (revision, t) = t.split_once(", ")?;
    let (name, t) = t.split_once(", header ok (rev ")?;
    let (header, t) = t.split_once(", ")?;
    let unix = t.split_once(')')?.0.parse().ok()?;
    if header != revision || name.contains(['/', '\\']) {
        return None;
    }
    Some((name.to_string(), revision.parse().ok()?, unix))
}

/// The game's own `128.45 ms`, `693.00 us`, `10.02 s`. None for anything else.
fn game_duration(t: &str) -> Option<Duration> {
    let (n, unit) = t.trim().split_once(' ')?;
    let scale = match unit {
        "ns" => 1e-9,
        "us" => 1e-6,
        "ms" => 1e-3,
        "s" => 1.0,
        _ => return None,
    };
    Duration::try_from_secs_f64(n.parse::<f64>().ok()? * scale).ok()
}

/// What the game has written to the disk in all, and every watched file with its size and time.
type Marks = (u64, Vec<(PathBuf, u64, SystemTime)>);

/// Follows one server's stop. Made before the stop is asked for.
pub struct Watch {
    server_dir: PathBuf,
    save_dir: PathBuf,
    game: Tail,
    kiln: Tail,
    seen: Seen,
    looked: Instant,
    marks: Option<Marks>,
    quiet: u32,
}

impl Watch {
    pub fn new(server_dir: &Path, save_dir: PathBuf, game_log: PathBuf) -> Self {
        Self {
            game: Tail::new(game_log),
            kiln: Tail::new(server_dir.join("kiln/logs/kiln.log")),
            server_dir: server_dir.to_path_buf(),
            save_dir,
            seen: Seen::default(),
            looked: Instant::now(),
            marks: None,
            quiet: 0,
        }
    }

    /// Reads what is new. `pid`: the game's process.
    pub fn look(&mut self, pid: u32) {
        let Self { game, kiln, seen, .. } = self;
        game.each(|l| seen.game(l));
        kiln.each(|l| seen.kiln(l));
        let marks = if seen.step.as_deref() == Some(STEAM_STEP) { self.marks(pid) } else { None };
        self.quiet = if marks.is_some() && marks == self.marks { self.quiet + 1 } else { 0 };
        (self.marks, self.looked) = (marks, Instant::now());
    }

    /// Call it often: it looks once a second and says None in between. The save of a game that can be ended now: it hangs
    /// where nothing is left to write, or it is `late`, its time is over.
    pub fn poll(&mut self, pid: u32, late: bool) -> Option<Saved> {
        if self.looked.elapsed() < LOOK_EVERY {
            return None;
        }
        self.look(pid);
        if late || self.quiet >= QUIET_LOOKS { self.proven() } else { None }
    }

    /// None when anything of it can't be read: then the game is not taken for quiet.
    fn marks(&self, pid: u32) -> Option<Marks> {
        let mut files = vec![self.game.path.clone(), self.kiln.path.clone()];
        let kiln = self.server_dir.join("kiln");
        for d in [self.save_dir.clone(), self.save_dir.join("backup"), kiln.join("state"), kiln.join("backups")] {
            match std::fs::read_dir(d) {
                Ok(entries) => {
                    for e in entries {
                        files.push(e.ok()?.path());
                    }
                }
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(_) => return None,
            }
        }
        files.sort();
        let mark = |p: PathBuf| std::fs::metadata(&p).ok().and_then(|m| Some((p, m.len(), m.modified().ok()?)));
        Some((super::procs::written(pid)?, files.into_iter().map(mark).collect::<Option<_>>()?))
    }

    /// This stop's save, when it is safely on disk (module docs).
    pub fn proven(&self) -> Option<Saved> {
        let s = &self.seen;
        let (name, revision, unix) = s.written.as_ref()?;
        if !s.shutdown_save || s.failed || s.data_behind == Some(*revision) || s.left.is_none_or(|d| d >= SAVE_LIMIT) {
            return None;
        }
        let w = whole_world(&self.save_dir.join(name))?;
        // committed, or staged and not yet renamed: a start loads either (managed/services/Kiln.Saves/Store.cs)
        let data = self.server_dir.join("kiln/data/worlds").join(&w.world).join("manifests");
        let there = [format!("{revision:010}-{unix}.json"), format!("{revision:010}.pending.json")].iter().any(|n| data.join(n).is_file());
        ((w.revision, w.unix) == (*revision, *unix) && there).then_some(w)
    }
}

/// How a wait for a stopping server ended.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum End {
    /// The process ended by itself.
    Itself,
    /// It hangs with its save on disk and nothing left to write: it can be ended now.
    Hung(Saved),
    /// It still runs after the time given to it; the save, when that is proven.
    Late(Option<Saved>),
}

/// Waits up to `timeout` for a server that was asked to stop. Ends nothing itself.
pub fn wait_end(pid: u32, alive: &dyn Fn() -> bool, watch: &mut Watch, timeout: Duration) -> End {
    let began = Instant::now();
    while alive() {
        let hung = watch.poll(pid, false);
        let late = began.elapsed() >= timeout;
        if late {
            watch.look(pid);
        }
        // (the process may have ended while the files were read)
        match hung {
            Some(s) if alive() => return End::Hung(s),
            None if late && alive() => return End::Late(watch.proven()),
            _ => std::thread::sleep(Duration::from_millis(100)),
        }
    }
    End::Itself
}

/// `<state>/<name>.run.hung-stop.json`: the last run ended this way. Kiln's own note beside the run's log, for `status`,
/// the report and the other one of `kilnctl stop` and `kilnctl run`. So it is written before the game is ended; the next
/// start removes it.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HungStop {
    pub format: u32,
    /// RFC 3339 UTC.
    pub at: String,
    pub save: Saved,
}

impl HungStop {
    pub fn text(&self) -> String {
        format!("{} ({})", self.save.hung_text(), self.at)
    }
}

/// `run_log`: the run's capture file (`<name>.run.log`).
fn note_path(run_log: &Path) -> PathBuf {
    run_log.with_extension("hung-stop.json")
}

pub fn write_note(run_log: &Path, save: &Saved) {
    let _ = crate::util::write_json_atomic(&note_path(run_log), &HungStop { format: 1, at: crate::util::now_rfc3339(), save: save.clone() });
}

pub fn clear_note(run_log: &Path) {
    let _ = std::fs::remove_file(note_path(run_log));
}

/// The note, while it still is about the last run: a start Kiln didn't make writes a newer game log.
pub fn read_note(run_log: &Path, game_log: &Path) -> Option<HungStop> {
    let n: HungStop = crate::util::read_json(&note_path(run_log)).ok().flatten()?;
    let at = crate::util::parse_rfc3339(&n.at)?;
    let log = std::fs::metadata(game_log).and_then(|m| m.modified()).ok();
    log.is_none_or(|t| crate::util::unix(t) <= at + 5).then_some(n)
}

#[cfg(test)]
#[path = "save_proof_tests.rs"]
pub(crate) mod tests;
