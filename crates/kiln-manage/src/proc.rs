//! Running processes: Linux /proc (Wine/Proton games show as `enshrouded.exe` in comm, their cwd is the game folder,
//! argv[0] is the Windows path of the exe), Windows Toolhelp + QueryFullProcessImageNameW.

use crate::Result;
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessInfo {
    /// Host pid (Linux pid of the wine process; Windows pid).
    pub pid: u32,
    pub name: String,
    pub exe: Option<PathBuf>,
    pub cmdline: Vec<String>,
}

/// Linux: the extra facts `find_game` matches on (cwd), kept out of the serialized ProcessInfo.
#[derive(Debug, Clone, Default)]
struct Extra {
    cwd: Option<PathBuf>,
}

/// A failed scan is different from a successful scan with no matches. Only this
/// particular refusal may be resolved by the player. Windows errors (including
/// a matching process with a hidden image path) keep their original meaning.
#[cfg(any(not(windows), test))]
fn unavailable() -> crate::Error {
    crate::Error::new(crate::ErrorCode::ConsentRequired,
        "Kiln can't check which programs are running. Close Enshrouded and any local server first.")
        .with_detail(serde_json::json!({ "kind": "processTableUnavailable" }))
}

pub fn table_unavailable(e: &crate::Error) -> bool {
    e.code == crate::ErrorCode::ConsentRequired
        && e.detail.as_ref().is_some_and(|d| d["kind"] == "processTableUnavailable")
}

#[derive(Clone, Copy)]
enum Answer {
    Unasked,
    Ask(fn() -> Result<()>),
    Closed,
    Declined,
}

thread_local! {
    static ANSWER: std::cell::Cell<Answer> = const { std::cell::Cell::new(Answer::Unasked) };
}

/// One synchronous command or task. Ask at its first inconclusive write guard,
/// before any retry could replay a partial change. A worker thread may be reused,
/// so restore its old state even on unwind. Other threads never inherit consent.
pub fn with_closed_check<T>(ask: fn() -> Result<()>, work: impl FnOnce() -> T) -> T {
    struct Restore(Answer);
    impl Drop for Restore {
        fn drop(&mut self) { ANSWER.set(self.0); }
    }
    let _restore = Restore(ANSWER.replace(Answer::Ask(ask)));
    work()
}

/// Only for a guard that needs the game closed. Status, watchers and process
/// identity checks continue to see the real scan result, even after consent.
pub fn for_change<T: Default>(scan: Result<T>) -> Result<T> {
    let Err(e) = &scan else { return scan };
    if !table_unavailable(e) { return scan; }
    match ANSWER.get() {
        Answer::Unasked => return scan,
        Answer::Declined => return Err(crate::Error::new(crate::ErrorCode::Canceled, "Canceled.")),
        Answer::Closed => {}
        Answer::Ask(ask) => {
            ANSWER.set(Answer::Declined);
            ask()?;
            ANSWER.set(Answer::Closed);
        }
    }
    Ok(T::default())
}

pub fn check_game(install: &crate::game::GameInstall) -> Result<Option<ProcessInfo>> {
    for_change(find_game(install))
}

pub fn check_exe(dir: &Path, exe: &str) -> Result<Option<ProcessInfo>> {
    for_change(find_exe(dir, exe))
}

/// For local server guards that also consult Wine's prefix and working directory.
/// Windows uses its own process and run-record checks.
pub fn local_programs() -> Result<()> {
    #[cfg(not(windows))]
    imp::pids()?;
    Ok(())
}

pub fn check_local_programs() -> Result<()> {
    for_change(local_programs())
}

pub fn list() -> Result<Vec<ProcessInfo>> {
    Ok(list_with_extra()?.into_iter().map(|(p, _)| p).collect())
}

/// Running processes whose image name matches `exe`, case-insensitively.
pub fn find_named(exe: &str) -> Result<Vec<ProcessInfo>> {
    #[cfg(windows)]
    {
        Ok(imp::list_named(exe)?.into_iter().map(|(p, _)| p).collect())
    }
    #[cfg(not(windows))]
    {
        Ok(list()?.into_iter().filter(|p| name_matches(p, exe)).collect())
    }
}

/// Parent PID of `pid`, when Windows' process snapshot has one (None elsewhere or when absent/0).
pub fn parent_pid(pid: u32) -> Option<u32> {
    #[cfg(windows)]
    {
        imp::parent_pid(pid)
    }
    #[cfg(not(windows))]
    {
        let _ = pid;
        None
    }
}

/// The running process of this install's exe, if any (matched by full path, not by name alone).
pub fn find_game(install: &crate::game::GameInstall) -> Result<Option<ProcessInfo>> {
    find_exe(&install.path, &install.exe)
}

/// Every running process of this install's exe (matched by full path, sorted by PID).
pub fn find_game_all(install: &crate::game::GameInstall) -> Result<Vec<ProcessInfo>> {
    find_exe_all(&install.path, &install.exe)
}

/// The running process of `<dir>/<exe>` (`exe` is a file name such as `enshrouded.exe`).
pub fn find_exe(dir: &Path, exe: &str) -> Result<Option<ProcessInfo>> {
    Finder::default().find(dir, exe)
}

/// Every running process of `<dir>/<exe>` (sorted by PID).
pub fn find_exe_all(dir: &Path, exe: &str) -> Result<Vec<ProcessInfo>> {
    Finder::default().find_all(dir, exe)
}

/// `pid` when it still is the running process of `<dir>/<exe>` (as [`find_exe`] matches it), without listing every
/// process: for a watcher that found the game once and checks every second that it still runs. None: it ended (or the
/// pid is another process now); look again with [`find_exe`].
pub fn still_running(pid: u32, dir: &Path, exe: &str) -> Option<ProcessInfo> {
    #[cfg(not(windows))]
    {
        let l = imp::light(pid)?;
        let probe = ProcessInfo { pid, name: l.name.clone(), exe: None, cmdline: l.cmdline.clone() };
        if !name_matches(&probe, exe) {
            return None;
        }
        let (p, extra) = imp::full(&l)?;
        let want_dir = canon(dir);
        matches_exe(&p, &extra, &want_dir, &want_dir.join(exe), exe).then_some(p)
    }
    #[cfg(windows)]
    {
        find_exe(dir, exe).ok().flatten().filter(|p| p.pid == pid)
    }
}

/// [`find_exe`] for several folders and exe names from one look at the process table: Linux lists /proc once, Windows
/// once per exe name. For one decision over many folders (the Library's removal guard); the listing is not refreshed.
#[derive(Default)]
pub struct Finder {
    all: Option<Vec<(ProcessInfo, Extra)>>,
    named: std::collections::HashMap<String, Vec<(ProcessInfo, Extra)>>,
    /// Linux: every process's name and command line, read once; the rest only for name matches (`find_light`).
    #[cfg(not(windows))]
    light: Option<Vec<imp::Light>>,
}

impl Finder {
    pub fn check(&mut self, dir: &Path, exe: &str) -> Result<Option<ProcessInfo>> {
        for_change(self.find(dir, exe))
    }

    pub fn find(&mut self, dir: &Path, exe: &str) -> Result<Option<ProcessInfo>> {
        Ok(self.find_all(dir, exe)?.into_iter().min_by_key(|p| p.pid))
    }

    pub fn find_all(&mut self, dir: &Path, exe: &str) -> Result<Vec<ProcessInfo>> {
        #[cfg(not(windows))]
        {
            return self.find_light_all(dir, exe);
        }
        #[cfg(windows)]
        self.find_listed_all(dir, exe)
    }

    /// Linux: what `find_listed_all` answers, from fewer reads: a process can only match by its name (comm) or argv[0],
    /// so its state, exe and cwd are read only for those (the watcher looks every second; /proc has hundreds of
    /// processes, and five reads each was most of a status poll).
    #[cfg(not(windows))]
    fn find_light_all(&mut self, dir: &Path, exe: &str) -> Result<Vec<ProcessInfo>> {
        let light = match &mut self.light {
            Some(l) => l,
            None => self.light.insert(imp::list_light()?),
        };
        let want_dir = canon(dir);
        let want_exe = want_dir.join(exe);
        let mut out = Vec::new();
        for l in light.iter() {
            let probe = ProcessInfo { pid: l.pid, name: l.name.clone(), exe: None, cmdline: l.cmdline.clone() };
            if !name_matches(&probe, exe) {
                continue;
            }
            let Some((p, extra)) = imp::full(l) else { continue };
            if matches_exe(&p, &extra, &want_dir, &want_exe, exe) {
                out.push(p);
            }
        }
        Ok(out)
    }

    #[cfg_attr(not(windows), allow(dead_code))]
    fn find_listed_all(&mut self, dir: &Path, exe: &str) -> Result<Vec<ProcessInfo>> {
        // Windows: only processes with the exe's image name get their full image path looked up (the launcher's
        // watcher calls find_exe every second; opening and canonicalizing every process each time is wasteful)
        let candidates: &[(ProcessInfo, Extra)] = if cfg!(windows) {
            match self.named.entry(exe.to_ascii_lowercase()) {
                std::collections::hash_map::Entry::Occupied(e) => e.into_mut(),
                std::collections::hash_map::Entry::Vacant(e) => e.insert(imp::list_named(exe)?),
            }
        } else {
            match &mut self.all {
                Some(all) => all,
                None => self.all.insert(list_with_extra()?),
            }
        };
        #[cfg(windows)]
        require_image_paths(candidates)?;
        let want_dir = canon(dir);
        let want_exe = want_dir.join(exe);
        let mut out: Vec<ProcessInfo> = candidates.iter()
            .filter(|(p, extra)| matches_exe(p, extra, &want_dir, &want_exe, exe))
            .map(|(p, _)| p.clone())
            .collect();
        out.sort_by_key(|p| p.pid);
        Ok(out)
    }
}

/// The process table of a watcher that looks every second (the launcher's `kiln-watch`): one look a round serves every
/// game, and on Linux only what is new since the last look is read. Reading every process anew for every game, every
/// second, took about a fifth of a core with nine game installs and a desktop's thousand processes (33.30).
///
/// Linux: each look lists /proc (one read). A process's name and first argument are read when it appears and on its next
/// [`YOUNG_LOOKS`] looks (between fork and exec it still looks like its parent). Its name alone is read again every
/// [`RENAME_LOOKS`]th look, so an older process that became another program is seen too, and the rest of it only when
/// the name changed. A process that matches the game by name is read afresh by every [`Table::find`].
///
/// Windows: one Toolhelp snapshot per exe name per look ([`Finder`]).
#[derive(Default)]
pub struct Table {
    #[cfg(not(windows))]
    rows: std::collections::BTreeMap<u32, Row>,
    #[cfg(not(windows))]
    looks: u64,
    #[cfg(windows)]
    finder: Finder,
}

#[cfg(not(windows))]
const YOUNG_LOOKS: u8 = 10;
#[cfg(not(windows))]
const RENAME_LOOKS: u64 = 10;

#[cfg(not(windows))]
struct Row {
    /// Which process of its pid it is ([`Source::pids`]).
    life: u64,
    name: String,
    argv0: Option<String>,
    /// Looks left in which it is read again whole.
    young: u8,
}

/// What a look reads (/proc; the tests count it).
#[cfg(not(windows))]
trait Source {
    /// Every pid, with what tells its process from a later one of the same pid (the inode of its /proc folder: part of
    /// the listing, no read of its own).
    fn pids(&mut self) -> Result<Vec<(u32, u64)>>;
    fn name(&mut self, pid: u32) -> Option<String>;
    fn argv0(&mut self, pid: u32) -> Option<String>;
}

#[cfg(not(windows))]
fn read(source: &mut impl Source, pid: u32, life: u64, young: u8) -> Option<Row> {
    source.name(pid).map(|name| Row { life, name, argv0: source.argv0(pid), young })
}

#[cfg(not(windows))]
impl Table {
    /// Looks at the process table: once a round, before the round's [`Table::find`]s. `whole`: every process is read, as
    /// [`find_exe`] does (while a start waits for its game: a Wine that updated its prefix first becomes the game after
    /// more than its [`YOUNG_LOOKS`]).
    pub fn look(&mut self, whole: bool) -> Result<()> {
        self.look_with(&mut imp::Procfs, whole)
    }

    fn look_with(&mut self, source: &mut impl Source, whole: bool) -> Result<()> {
        let pids = source.pids()?;
        let first = self.looks == 0;
        self.looks += 1;
        let renames = self.looks % RENAME_LOOKS == 0;
        let mut rows = std::collections::BTreeMap::new();
        for (pid, life) in pids {
            // a pid another process got meanwhile is a new process
            let row = match self.rows.remove(&pid).filter(|row| row.life == life) {
                Some(row) if whole || row.young > 0 => read(source, pid, life, row.young.saturating_sub(1)),
                Some(row) if renames => match source.name(pid) {
                    Some(name) if name == row.name => Some(row),
                    Some(_) => read(source, pid, life, YOUNG_LOOKS),
                    None => None,
                },
                Some(row) => Some(row),
                // the first look's processes have been running for a while
                None => read(source, pid, life, if first { 0 } else { YOUNG_LOOKS }),
            };
            if let Some(row) = row {
                rows.insert(pid, row);
            }
        }
        self.rows = rows;
        Ok(())
    }

    /// The processes of the last look that are named after `exe`, by pid.
    fn named<'a>(&'a self, exe: &'a str) -> impl Iterator<Item = u32> + 'a {
        self.rows.iter().filter(move |(_, row)| named(&row.name, row.argv0.as_deref(), exe)).map(|(pid, _)| *pid)
    }

    /// [`find_exe`] among the processes of the last look (the lowest pid of those that match).
    pub fn find(&mut self, dir: &Path, exe: &str) -> Option<ProcessInfo> {
        self.named(exe).find_map(|pid| still_running(pid, dir, exe))
    }
}

#[cfg(windows)]
impl Table {
    pub fn look(&mut self, _whole: bool) -> Result<()> {
        self.finder = Finder::default();
        Ok(())
    }

    pub fn find(&mut self, dir: &Path, exe: &str) -> Option<ProcessInfo> {
        self.finder.find(dir, exe).ok().flatten()
    }
}

#[cfg(any(windows, test))]
fn require_image_paths(candidates: &[(ProcessInfo, Extra)]) -> Result<()> {
    if let Some((p, _)) = candidates.iter().find(|(p, _)| p.exe.is_none()) {
        return Err(crate::Error::new(crate::ErrorCode::Refused, format!(
            "Cannot check which game folder {} (pid {}) is running from; quit it before changing mods or starting the game", p.name, p.pid)));
    }
    Ok(())
}

fn canon(p: &Path) -> PathBuf {
    std::fs::canonicalize(p).unwrap_or_else(|_| p.components().collect())
}

/// Linux/Wine: the kernel truncates comm to 15 bytes (`enshrouded_server.exe` -> `enshrouded_serv`).
fn comm_of(exe: &str) -> String {
    exe.bytes().take(15).map(char::from).collect()
}

fn eq_path(a: &Path, b: &Path) -> bool {
    crate::steam::same_path(a, b)
}

fn matches_exe(p: &ProcessInfo, extra: &Extra, want_dir: &Path, want_exe: &Path, exe: &str) -> bool {
    if cfg!(windows) {
        return p.exe.as_deref().is_some_and(|e| eq_path(&canon(e), want_exe));
    }
    // Wine/Proton: the game process is named after the exe; argv[0] is its Windows path (Z:\... or C:\...), cwd the
    // game folder. A name match alone is not enough (another install of the same game may run).
    if !name_matches(p, exe) {
        return false;
    }
    if let Some(a0) = p.cmdline.first()
        && let Some(host) = crate::winpath::z_to_unix(a0)
        && eq_path(&canon(&host), want_exe)
    {
        return true;
    }
    extra.cwd.as_deref().is_some_and(|c| eq_path(&canon(c), want_dir))
}

/// Linux/Wine: the process is named after the exe (comm), or its argv[0] is the exe's path.
fn name_matches(p: &ProcessInfo, exe: &str) -> bool {
    named(&p.name, p.cmdline.first().map(String::as_str), exe)
}

fn named(name: &str, argv0: Option<&str>, exe: &str) -> bool {
    name.eq_ignore_ascii_case(&comm_of(exe)) || argv0.is_some_and(|a| win_basename(a).eq_ignore_ascii_case(exe))
}

fn win_basename(s: &str) -> &str {
    s.rsplit(['\\', '/']).next().unwrap_or(s)
}

pub fn alive(pid: u32) -> bool {
    imp::alive(pid)
}

/// When the process started (wall clock), None when it is gone or unreadable. Linux: `/proc/<pid>/stat` starttime after
/// `/proc/stat` btime (a whole second's precision, the same value on every read); Windows: the creation time of
/// GetProcessTimes. Under Wine/Proton this is the host process: the game's real start, whoever started it.
pub fn start_time(pid: u32) -> Option<std::time::SystemTime> {
    imp::start_time(pid)
}

/// Whether the process has `key=value` in the environment it was started with (Linux: `/proc/<pid>/environ`). False where
/// it cannot be read, and always on Windows and macOS.
pub fn has_env(pid: u32, key: &str, value: &str) -> bool {
    let want = format!("{key}={value}");
    std::fs::read(format!("/proc/{pid}/environ")).is_ok_and(|env| env.split(|&b| b == 0).any(|v| v == want.as_bytes()))
}

/// `start_time` as RFC 3339 UTC (`2026-11-06T13:05:09Z`).
pub fn start_rfc3339(pid: u32) -> Option<String> {
    start_time(pid).map(|t| crate::util::rfc3339(crate::util::unix(t)))
}

/// (0.2.0-dev.32.14) One process's start, exact: two reads of the same process give the same text, and a later process
/// that got the same pid never does. Linux `linux:<boot id>:<starttime>` (`/proc/sys/kernel/random/boot_id`, field 22 of
/// `/proc/<pid>/stat` in clock ticks after boot: the boot id keeps a tick count of an earlier boot from matching),
/// Windows `windows:<creation time>` (GetProcessTimes, 100 ns units since 1601). None: gone, or unreadable here.
/// With the pid and the program, what names a server run across launcher restarts (server::adopt).
pub fn start_stamp(pid: u32) -> Option<String> {
    imp::start_stamp(pid)
}

/// `linux:<boot id>:<ticks>` from a boot id file's text and a `/proc/<pid>/stat` line.
pub fn linux_start_stamp(boot_id: &str, stat: &str) -> Option<String> {
    let id = boot_id.trim();
    if id.is_empty() || id.contains(char::is_whitespace) {
        return None;
    }
    Some(format!("linux:{id}:{}", parse_start_ticks(stat)?))
}

/// `windows:<creation FILETIME>`.
pub fn windows_start_stamp(creation: u64) -> String {
    format!("windows:{creation}")
}

/// (0.2.0-dev.32.14) Whether `pid` is the running program `<dir>/<exe>`, looked at for that pid alone (as
/// [`still_running`] matches it; on Windows by its image path). Some(false): another program, or it ended. None: it is a
/// process named after `exe` that this user may not look into (Windows: OpenProcess refused, as for another user's
/// process or, where even the limited query is refused, an elevated one), so it may be that program.
pub fn runs_exe(pid: u32, dir: &Path, exe: &str) -> Option<bool> {
    #[cfg(not(windows))]
    {
        if !cfg!(target_os = "linux") || std::fs::read_dir(proc_root()).is_err() { return None; }
        Some(still_running(pid, dir, exe).is_some())
    }
    #[cfg(windows)]
    {
        match imp::image_of(pid) {
            imp::Image::Gone => Some(false),
            imp::Image::Path(p) => Some(alive(pid) && eq_path(&canon(&p), &canon(dir).join(exe))),
            imp::Image::Denied => {
                // named after the exe in the process list (which needs no access to the process): it may be it
                let named = imp::list_named(exe).map(|v| v.iter().any(|(p, _)| p.pid == pid)).unwrap_or(false);
                if named { None } else { Some(false) }
            }
        }
    }
}

/// (0.2.0-dev.32.14) Whether this user may end `pid`: Windows PROCESS_TERMINATE, Unix a signal (`kill(pid, 0)`).
/// None: there is no such process (or it cannot be told).
pub fn can_end(pid: u32) -> Option<bool> {
    imp::can_end(pid)
}

/// (0.2.0-dev.32.14) [`find_exe`] for a server's status: a process named after `exe` that this user cannot look into
/// does not hide the others (Windows: [`find_exe`] refuses the whole answer then, which the game's removal guard
/// needs); it is left out. Linux: [`find_exe`].
pub fn find_exe_readable(dir: &Path, exe: &str) -> Option<ProcessInfo> {
    #[cfg(not(windows))]
    {
        find_exe(dir, exe).ok().flatten()
    }
    #[cfg(windows)]
    {
        let want_dir = canon(dir);
        let want_exe = want_dir.join(exe);
        imp::list_named(exe)
            .ok()?
            .into_iter()
            .filter(|(p, extra)| p.exe.is_some() && matches_exe(p, extra, &want_dir, &want_exe, exe))
            .map(|(p, _)| p)
            .min_by_key(|p| p.pid)
    }
}

/// Linux: field 22 of `/proc/<pid>/stat` (starttime, clock ticks after boot), read after the last `)` so a name with
/// spaces or parentheses in it cannot shift the fields. With the boot id and the PID it names one process's lifetime.
pub fn parse_start_ticks(stat: &str) -> Option<u64> {
    stat.rsplit_once(')')?.1.split_whitespace().nth(19)?.parse().ok()
}

/// Linux: the start from `/proc/<pid>/stat` (field 22, starttime, in clock ticks after boot) and `/proc/stat`'s btime.
pub fn parse_start(stat: &str, proc_stat: &str, ticks_per_s: u64) -> Option<std::time::SystemTime> {
    let ticks = parse_start_ticks(stat)?;
    let btime: u64 = proc_stat.lines().find_map(|l| l.strip_prefix("btime ")?.trim().parse().ok())?;
    let hz = ticks_per_s.max(1);
    let since_boot = std::time::Duration::from_secs(ticks / hz) + std::time::Duration::from_nanos((ticks % hz) * 1_000_000_000 / hz);
    Some(std::time::UNIX_EPOCH + std::time::Duration::from_secs(btime) + since_boot)
}

/// Windows FILETIME (100 ns units since 1601-01-01) as a SystemTime; None before 1970.
pub fn filetime_to_system(ticks: u64) -> Option<std::time::SystemTime> {
    const UNIX_EPOCH_AS_FILETIME: u64 = 116_444_736_000_000_000;
    let since_unix = ticks.checked_sub(UNIX_EPOCH_AS_FILETIME)?;
    Some(std::time::UNIX_EPOCH + std::time::Duration::from_nanos(since_unix.checked_mul(100)?))
}

fn list_with_extra() -> Result<Vec<(ProcessInfo, Extra)>> {
    imp::list()
}

/// Process state letter from `/proc/<pid>/stat` (`R`, `S`, `Z`, ...).
pub fn parse_stat_state(stat: &str) -> Option<char> {
    stat.rsplit_once(')')?.1.trim_start().chars().next()
}

#[cfg(not(windows))]
fn proc_root() -> &'static Path {
    #[cfg(any(test, feature = "test-version"))]
    if NO_TABLE.get() { return Path::new("/dev/null/no-process-table"); }
    Path::new("/proc")
}

#[cfg(all(any(test, feature = "test-version"), not(windows)))]
thread_local! { static NO_TABLE: std::cell::Cell<bool> = const { std::cell::Cell::new(false) }; }

#[cfg(all(any(test, feature = "test-version"), not(windows)))]
#[doc(hidden)]
pub fn without_table(f: impl FnOnce(&crate::game::GameInstall)) {
    use crate::game::{GameInstall, GameKind, PathMode, Platform};
    let g = GameInstall {
        id: "test".into(), kind: GameKind::Client, path: "/dev/null/game".into(),
        exe: "enshrouded.exe".into(), app_id: 1203620, library: None, platform: Platform::Proton,
        prefix: None, build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Z, source: "manual".into(),
    };
    NO_TABLE.set(true);
    f(&g);
    NO_TABLE.set(false);
}

#[cfg(not(windows))]
mod imp {
    use super::{Extra, ProcessInfo, parse_stat_state};
    use crate::Result;
    use std::fs;

    // A missing mount, an error partway through readdir or an empty stand-in
    // for procfs cannot establish absence. Individual processes can still exit
    // between this snapshot and reading their names.
    fn rows() -> Result<Vec<(u32, u64)>> {
        use std::os::unix::fs::DirEntryExt;
        if !cfg!(target_os = "linux") { return Err(super::unavailable()); }
        let entries = fs::read_dir(super::proc_root()).map_err(|_| super::unavailable())?;
        let mut rows = Vec::new();
        for entry in entries {
            let entry = entry.map_err(|_| super::unavailable())?;
            if let Some(pid) = entry.file_name().to_str().and_then(|s| s.parse().ok()) {
                rows.push((pid, entry.ino()));
            }
        }
        if !rows.iter().any(|&(pid, _)| pid == std::process::id()) { return Err(super::unavailable()); }
        Ok(rows)
    }

    pub fn pids() -> Result<Vec<u32>> {
        Ok(rows()?.into_iter().map(|(pid, _)| pid).collect())
    }

    pub fn start_time(pid: u32) -> Option<std::time::SystemTime> {
        let stat = fs::read_to_string(format!("/proc/{pid}/stat")).ok()?;
        let proc_stat = fs::read_to_string("/proc/stat").ok()?;
        super::parse_start(&stat, &proc_stat, clock_ticks())
    }

    pub fn start_stamp(pid: u32) -> Option<String> {
        let stat = fs::read_to_string(format!("/proc/{pid}/stat")).ok()?;
        if matches!(parse_stat_state(&stat), Some('X') | None) {
            return None;
        }
        let boot = fs::read_to_string("/proc/sys/kernel/random/boot_id").ok()?;
        super::linux_start_stamp(&boot, &stat)
    }

    pub fn can_end(pid: u32) -> Option<bool> {
        #[cfg(unix)]
        {
            if pid == 0 || pid > i32::MAX as u32 {
                return None;
            }
            // SAFETY: signal 0 only checks that the process exists and may be signalled.
            if unsafe { libc::kill(pid as libc::pid_t, 0) } == 0 {
                return Some(true);
            }
            match std::io::Error::last_os_error().raw_os_error() {
                Some(libc::EPERM) => Some(false),
                _ => None,
            }
        }
        #[cfg(not(unix))]
        {
            let _ = pid;
            None
        }
    }

    /// USER_HZ (100 on every common Linux).
    fn clock_ticks() -> u64 {
        #[cfg(unix)]
        {
            // SAFETY: plain libc query.
            let hz = unsafe { libc::sysconf(libc::_SC_CLK_TCK) };
            if hz > 0 {
                return hz as u64;
            }
        }
        100
    }

    pub fn alive(pid: u32) -> bool {
        entries(pid).is_some()
    }

    /// Where a running process's cmdline, exe and cwd are read: `/proc/<pid>`, or `/proc/<pid>/task/<tid>` of a thread
    /// that still runs when the process's first thread has ended. None: the process is gone, or all of it is.
    ///
    /// A process whose first thread ended shows as a zombie (`Z`) while its other threads go on, and its own cmdline,
    /// exe and cwd read empty. A game whose window thread died is in that state: no window, yet it still hosts its
    /// world, saves it and holds its files. It must count as running.
    fn entries(pid: u32) -> Option<String> {
        let stat = fs::read_to_string(format!("/proc/{pid}/stat")).ok()?;
        match parse_stat_state(&stat)? {
            'X' => None,
            'Z' => live_thread(pid).map(|tid| format!("/proc/{pid}/task/{tid}")),
            _ => Some(format!("/proc/{pid}")),
        }
    }

    /// A thread of `pid`, other than its first, that has not ended.
    fn live_thread(pid: u32) -> Option<u32> {
        fs::read_dir(format!("/proc/{pid}/task")).ok()?.flatten().filter_map(|e| e.file_name().to_str()?.parse::<u32>().ok()).find(|tid| {
            *tid != pid
                && fs::read_to_string(format!("/proc/{pid}/task/{tid}/stat"))
                    .is_ok_and(|s| !matches!(parse_stat_state(&s), Some('Z' | 'X') | None))
        })
    }

    /// Same as `list` (the name filter is a Windows optimisation; Wine processes are matched on argv[0] and cwd).
    #[allow(dead_code)]
    pub fn list_named(_exe: &str) -> Result<Vec<(ProcessInfo, Extra)>> {
        list()
    }

    fn cmdline(pid: u32) -> Vec<String> {
        cmdline_at(&format!("/proc/{pid}"))
    }

    fn cmdline_at(dir: &str) -> Vec<String> {
        let cmd = fs::read(format!("{dir}/cmdline")).unwrap_or_default();
        cmd.split(|&b| b == 0).filter(|a| !a.is_empty()).map(|a| String::from_utf8_lossy(a).into_owned()).collect()
    }

    /// cmdline, exe and cwd of a running process (`entries`); `cmdline` is what the caller already read from
    /// `/proc/<pid>` and is kept unless it is empty there.
    fn facts(pid: u32, cmdline: Vec<String>) -> Option<(Vec<String>, Option<std::path::PathBuf>, Option<std::path::PathBuf>)> {
        let dir = entries(pid)?;
        let cmdline = if cmdline.is_empty() { cmdline_at(&dir) } else { cmdline };
        Some((cmdline, fs::read_link(format!("{dir}/exe")).ok(), fs::read_link(format!("{dir}/cwd")).ok()))
    }

    pub fn list() -> Result<Vec<(ProcessInfo, Extra)>> {
        let mut out = Vec::new();
        for pid in pids()? {
            let Ok(comm) = fs::read_to_string(format!("/proc/{pid}/comm")) else { continue };
            let Some((cmdline, exe, cwd)) = facts(pid, cmdline(pid)) else { continue };
            out.push((ProcessInfo { pid, name: comm.trim_end().to_string(), exe, cmdline }, Extra { cwd }));
        }
        out.sort_by_key(|(p, _)| p.pid);
        Ok(out)
    }

    /// A process as far as name matching needs it (comm, argv).
    pub struct Light {
        pub pid: u32,
        pub name: String,
        pub cmdline: Vec<String>,
    }

    pub fn light(pid: u32) -> Option<Light> {
        let comm = fs::read_to_string(format!("/proc/{pid}/comm")).ok()?;
        Some(Light { pid, name: comm.trim_end().to_string(), cmdline: cmdline(pid) })
    }

    /// [`super::Table`]'s reads.
    pub struct Procfs;

    impl super::Source for Procfs {
        fn pids(&mut self) -> Result<Vec<(u32, u64)>> {
            rows()
        }
        fn name(&mut self, pid: u32) -> Option<String> {
            fs::read_to_string(format!("/proc/{pid}/comm")).ok().map(|c| c.trim_end().to_string())
        }
        fn argv0(&mut self, pid: u32) -> Option<String> {
            cmdline(pid).into_iter().next()
        }
    }

    /// Every process's pid, comm and argv, by pid (two reads each; `list` does five).
    pub fn list_light() -> Result<Vec<Light>> {
        let mut out: Vec<Light> = pids()?.into_iter().filter_map(light).collect();
        out.sort_by_key(|l| l.pid);
        Ok(out)
    }

    /// The rest of `list`'s entry for one process (None: it ended, which `list` leaves out). A process whose first
    /// thread ended while others run is read through one of those (`entries`).
    pub fn full(l: &Light) -> Option<(ProcessInfo, Extra)> {
        let (cmdline, exe, cwd) = facts(l.pid, l.cmdline.clone())?;
        Some((ProcessInfo { pid: l.pid, name: l.name.clone(), exe, cmdline }, Extra { cwd }))
    }
}

#[cfg(windows)]
mod imp {
    use super::{Extra, ProcessInfo};
    use crate::Result;
    use std::path::PathBuf;
    use windows_sys::Win32::Foundation::{CloseHandle, ERROR_ACCESS_DENIED, FILETIME, GetLastError, INVALID_HANDLE_VALUE, STILL_ACTIVE, WAIT_TIMEOUT};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::Threading::{
        GetExitCodeProcess, GetProcessTimes, OpenProcess, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION,
        PROCESS_SYNCHRONIZE, PROCESS_TERMINATE, QueryFullProcessImageNameW, WaitForSingleObject,
    };

    fn wide_to_string(w: &[u16]) -> String {
        let n = w.iter().position(|&c| c == 0).unwrap_or(w.len());
        String::from_utf16_lossy(&w[..n])
    }

    fn image_path(pid: u32) -> Option<PathBuf> {
        // SAFETY: plain Win32 calls; the handle is closed on every path.
        unsafe {
            let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
            if h.is_null() {
                return None;
            }
            let mut buf = vec![0u16; 32768];
            let mut len = buf.len() as u32;
            let ok = QueryFullProcessImageNameW(h, PROCESS_NAME_WIN32, buf.as_mut_ptr(), &mut len);
            CloseHandle(h);
            (ok != 0).then(|| PathBuf::from(String::from_utf16_lossy(&buf[..len as usize])))
        }
    }

    /// The creation time of GetProcessTimes (PROCESS_QUERY_LIMITED_INFORMATION is enough, also for elevated games).
    pub fn start_time(pid: u32) -> Option<std::time::SystemTime> {
        super::filetime_to_system(creation(pid)?)
    }

    /// GetProcessTimes' creation time as a FILETIME count.
    fn creation(pid: u32) -> Option<u64> {
        // SAFETY: plain Win32 calls on a handle we own and close; zeroed out-structs.
        unsafe {
            let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
            if h.is_null() {
                return None;
            }
            let (mut c, mut x, mut k, mut u): (FILETIME, FILETIME, FILETIME, FILETIME) = std::mem::zeroed();
            let ok = GetProcessTimes(h, &mut c, &mut x, &mut k, &mut u) != 0;
            CloseHandle(h);
            if !ok {
                return None;
            }
            Some((u64::from(c.dwHighDateTime) << 32) | u64::from(c.dwLowDateTime))
        }
    }

    pub fn start_stamp(pid: u32) -> Option<String> {
        if !alive(pid) {
            return None;
        }
        Some(super::windows_start_stamp(creation(pid)?))
    }

    /// What OpenProcess lets this user see of a process's program.
    pub enum Image {
        Gone,
        /// The process exists but this user may not open it (another user's; an elevated one where even the limited
        /// query is refused).
        Denied,
        Path(PathBuf),
    }

    pub fn image_of(pid: u32) -> Image {
        // SAFETY: plain Win32 calls; the handle is closed on every path.
        unsafe {
            let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
            if h.is_null() {
                return if GetLastError() == ERROR_ACCESS_DENIED { Image::Denied } else { Image::Gone };
            }
            let mut buf = vec![0u16; 32768];
            let mut len = buf.len() as u32;
            let ok = QueryFullProcessImageNameW(h, PROCESS_NAME_WIN32, buf.as_mut_ptr(), &mut len);
            CloseHandle(h);
            if ok == 0 { Image::Denied } else { Image::Path(PathBuf::from(String::from_utf16_lossy(&buf[..len as usize]))) }
        }
    }

    pub fn can_end(pid: u32) -> Option<bool> {
        // SAFETY: plain Win32 calls; the handle is closed.
        unsafe {
            let h = OpenProcess(PROCESS_TERMINATE, 0, pid);
            if !h.is_null() {
                CloseHandle(h);
                return Some(true);
            }
            (GetLastError() == ERROR_ACCESS_DENIED).then_some(false)
        }
    }

    pub fn alive(pid: u32) -> bool {
        // SAFETY: plain Win32 calls; every handle is closed.
        unsafe {
            // a process object that is not signaled still runs (exit code 259 = STILL_ACTIVE would fool
            // GetExitCodeProcess alone); without SYNCHRONIZE access fall back to the exit code
            let h = OpenProcess(PROCESS_SYNCHRONIZE, 0, pid);
            if !h.is_null() {
                let r = WaitForSingleObject(h, 0);
                CloseHandle(h);
                return r == WAIT_TIMEOUT;
            }
            let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
            if h.is_null() {
                return false;
            }
            let mut code = 0u32;
            let ok = GetExitCodeProcess(h, &mut code);
            CloseHandle(h);
            ok != 0 && code == STILL_ACTIVE as u32
        }
    }

    pub fn list() -> Result<Vec<(ProcessInfo, Extra)>> {
        snapshot(None)
    }

    /// The processes whose image name (Toolhelp's szExeFile) is `exe`, case-insensitively.
    pub fn list_named(exe: &str) -> Result<Vec<(ProcessInfo, Extra)>> {
        snapshot(Some(exe))
    }

    pub fn parent_pid(pid: u32) -> Option<u32> {
        if pid == 0 {
            return None;
        }
        // SAFETY: Toolhelp snapshot walk; dwSize set as required; snapshot handle is closed.
        unsafe {
            let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if snap == INVALID_HANDLE_VALUE {
                return None;
            }
            let mut e: PROCESSENTRY32W = std::mem::zeroed();
            e.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
            let mut more = Process32FirstW(snap, &mut e) != 0;
            let mut found = None;
            while more {
                if e.th32ProcessID == pid && e.th32ParentProcessID != 0 {
                    found = Some(e.th32ParentProcessID);
                    break;
                }
                more = Process32NextW(snap, &mut e) != 0;
            }
            CloseHandle(snap);
            found
        }
    }

    fn snapshot(only: Option<&str>) -> Result<Vec<(ProcessInfo, Extra)>> {
        let mut out = Vec::new();
        // SAFETY: Toolhelp snapshot walk; dwSize set as required; the snapshot handle is closed.
        unsafe {
            let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if snap == INVALID_HANDLE_VALUE {
                return Err(std::io::Error::last_os_error().into());
            }
            let mut e: PROCESSENTRY32W = std::mem::zeroed();
            e.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
            let mut more = Process32FirstW(snap, &mut e) != 0;
            while more {
                let pid = e.th32ProcessID;
                let name = wide_to_string(&e.szExeFile);
                if pid != 0 && only.is_none_or(|n| name.eq_ignore_ascii_case(n)) {
                    out.push((ProcessInfo { pid, name, exe: image_path(pid), cmdline: Vec::new() }, Extra::default()));
                }
                more = Process32NextW(snap, &mut e) != 0;
            }
            CloseHandle(snap);
        }
        out.sort_by_key(|(p, _)| p.pid);
        Ok(out)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(not(windows))]
    #[test]
    fn process_table_unavailable_is_never_an_empty_list() {
        without_table(|g| {
            assert!(Table::default().look(false).is_err());
            assert!(list().is_err());
            assert!(find_game(g).is_err());
            assert!(find_game_all(g).is_err());
            assert!(find_named(&g.exe).is_err());
            assert!(crate::profile::refuse_running(g).is_err());
        });
    }

    #[cfg(not(any(windows, target_os = "linux")))]
    #[test]
    fn process_table_has_no_reader_on_this_platform() {
        assert!(table_unavailable(&list().unwrap_err()));
        assert!(table_unavailable(&local_programs().unwrap_err()));
        assert!(table_unavailable(&find_exe(Path::new("/game"), "enshrouded.exe").unwrap_err()));
        with_closed_check(|| Ok(()), || {
            assert!(check_exe(Path::new("/game"), "enshrouded.exe").unwrap().is_none());
            assert!(local_programs().is_err());
        });
    }

    #[cfg(not(windows))]
    #[test]
    fn process_table_confirmation_allows_guards_but_never_claims_a_read_succeeded() {
        without_table(|g| {
            with_closed_check(|| Ok(()), || {
                assert!(check_game(g).unwrap().is_none());
                assert!(crate::profile::refuse_running(g).is_ok());
                assert!(check_local_programs().is_ok());
                assert!(list().is_err());
                assert!(find_game(g).is_err());
            });
            assert!(check_game(g).is_err());
        });
    }

    #[test]
    fn process_table_confirmation_is_local_and_never_overrides_a_match_or_another_error() {
        thread_local! { static ASKS: std::cell::Cell<u32> = const { std::cell::Cell::new(0) }; }
        let unknown = || for_change::<bool>(Err(unavailable()));
        assert!(unknown().is_err());
        with_closed_check(|| { ASKS.set(ASKS.get() + 1); Ok(()) }, || {
            assert!(for_change(Ok(true)).unwrap());
            assert!(!for_change(Ok(false)).unwrap());
            assert_eq!(ASKS.get(), 0);
            assert!(!unknown().unwrap());
            assert!(!unknown().unwrap());
            assert_eq!(ASKS.get(), 1);
            assert!(for_change(Ok(true)).unwrap());
            let err = crate::Error::new(crate::ErrorCode::Refused, "hidden image");
            assert_eq!(for_change::<bool>(Err(err.clone())), Err(err));
            assert!(std::thread::spawn(|| for_change::<bool>(Err(unavailable())).is_err()).join().unwrap());
            with_closed_check(|| Err(crate::Error::new(crate::ErrorCode::Canceled, "Canceled.")), || {
                assert_eq!(unknown().unwrap_err().code, crate::ErrorCode::Canceled);
                assert!(unknown().is_err());
            });
        });
        assert!(unknown().is_err());
    }

    /// The mark of a direct start (the launcher's usage counts) reaches the program a runner starts, and no other has it.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_variable_given_to_a_program_is_read_back_from_its_child() {
        let mut runner = std::process::Command::new("sh")
            .args(["-c", "sleep 30 & echo $!; wait"])
            .env("KILN_TEST_MARK", "one")
            .stdout(std::process::Stdio::piped())
            .spawn()
            .unwrap();
        let mut line = String::new();
        std::io::BufRead::read_line(&mut std::io::BufReader::new(runner.stdout.take().unwrap()), &mut line).unwrap();
        let child: u32 = line.trim().parse().unwrap();
        let found = [("KILN_TEST_MARK", "one"), ("KILN_TEST_MARK", "on"), ("KILN_TEST_MARK", "two"), ("TEST_MARK", "one")].map(|(k, v)| has_env(child, k, v));
        // SAFETY: a signal to the sleep this test started.
        unsafe { libc::kill(child as libc::pid_t, libc::SIGKILL) };
        let _ = runner.wait();
        assert_eq!(found, [true, false, false, false]);
        assert!(!has_env(std::process::id(), "KILN_TEST_MARK", "one"));
    }

    /// A process table that counts what is read of it.
    #[cfg(not(windows))]
    #[derive(Default)]
    struct Fake {
        processes: std::collections::BTreeMap<u32, (&'static str, &'static str)>,
        /// The pids used again: which process of that pid runs now.
        lives: std::collections::BTreeMap<u32, u64>,
        listings: usize,
        reads: usize,
    }

    #[cfg(not(windows))]
    impl Source for Fake {
        fn pids(&mut self) -> Result<Vec<(u32, u64)>> {
            self.listings += 1;
            Ok(self.processes.keys().map(|pid| (*pid, self.lives.get(pid).copied().unwrap_or(0))).collect())
        }
        fn name(&mut self, pid: u32) -> Option<String> {
            self.reads += 1;
            self.processes.get(&pid).map(|p| p.0.to_string())
        }
        fn argv0(&mut self, pid: u32) -> Option<String> {
            self.reads += 1;
            self.processes.get(&pid).map(|p| p.1.to_string())
        }
    }

    /// The watcher's minute with nothing changing, on a desktop with a thousand processes and nine game installs: what
    /// the look a round costs. Read anew for every game it was 9 x 60 x (1 listing + 2 x 1000 reads) = 540 listings and
    /// 1,080,000 reads.
    #[cfg(not(windows))]
    #[test]
    fn a_minute_of_the_watchers_looks_reads_every_name_six_times_and_no_more() {
        let mut fake = Fake { processes: (1..=1000).map(|pid| (pid, ("bash", "/bin/bash"))).collect(), ..Default::default() };
        let mut table = Table::default();
        table.look_with(&mut fake, false).unwrap();
        assert_eq!(fake.reads, 2000, "the first look reads every process");
        (fake.listings, fake.reads) = (0, 0);
        for _ in 0..60 {
            table.look_with(&mut fake, false).unwrap();
        }
        assert_eq!((fake.listings, fake.reads), (60, 6000));
        // one new process: its two reads in the look it appears in and in the ten after
        fake.processes.insert(2000, ("sleep", "sleep"));
        fake.reads = 0;
        for _ in 0..20 {
            table.look_with(&mut fake, false).unwrap();
        }
        assert_eq!(fake.reads, 2 * 11 + 2 * 1000 + 1, "22 for the new one, two rename rounds (the new one is in one)");
    }

    /// The game is seen as soon as it was before: at the look it appears in, at the next one when it was caught between
    /// fork and exec, and within ten looks when an old process becomes it.
    #[cfg(not(windows))]
    #[test]
    fn the_watchers_looks_see_a_new_game_a_late_exec_and_a_renamed_process() {
        const EXE: &str = "enshrouded.exe";
        let mut fake = Fake { processes: [(10, ("bash", "/bin/bash"))].into(), ..Default::default() };
        let mut table = Table::default();
        table.look_with(&mut fake, false).unwrap();
        let found = |t: &Table| t.named(EXE).collect::<Vec<_>>();
        assert!(found(&table).is_empty());
        fake.processes.insert(20, ("enshrouded.exe", "Z:\\game\\enshrouded.exe"));
        fake.processes.insert(30, ("wine64", "wine64"));
        table.look_with(&mut fake, false).unwrap();
        assert_eq!(found(&table), [20], "a new process");
        fake.processes.insert(30, ("GameThread", "Z:\\game\\enshrouded.exe"));
        table.look_with(&mut fake, false).unwrap();
        assert_eq!(found(&table), [20, 30], "a young process that exec'd, matched by its first argument");
        fake.processes.remove(&20);
        table.look_with(&mut fake, false).unwrap();
        assert_eq!(found(&table), [30], "it ended");
        for _ in 0..30 {
            table.look_with(&mut fake, false).unwrap();
        }
        fake.processes.insert(10, ("enshrouded.exe", "enshrouded.exe"));
        let looks = (1..=20).find(|_| {
            table.look_with(&mut fake, false).unwrap();
            found(&table).contains(&10)
        });
        assert!(looks.is_some_and(|n| n <= 10), "an old process that became the game: {looks:?}");
    }

    /// A pid that another process got between two looks is a new process: read at once, not at the next rename round.
    #[cfg(not(windows))]
    #[test]
    fn the_watchers_looks_see_a_game_that_got_an_old_processs_pid() {
        let mut fake = Fake { processes: [(10, ("bash", "/bin/bash"))].into(), ..Default::default() };
        let mut table = Table::default();
        for _ in 0..12 {
            table.look_with(&mut fake, false).unwrap();
        }
        fake.processes.insert(10, ("enshrouded.exe", "Z:\\game\\enshrouded.exe"));
        fake.lives.insert(10, 1);
        table.look_with(&mut fake, false).unwrap();
        assert_eq!(table.named("enshrouded.exe").collect::<Vec<_>>(), [10]);
    }

    /// While a start of the launcher waits for its game, every process is read each look: one that ran for a while (a
    /// Wine that first updated its prefix) and then became the game is seen at once.
    #[cfg(not(windows))]
    #[test]
    fn a_whole_look_sees_an_old_process_that_became_the_game_at_once() {
        let mut fake = Fake { processes: [(10, ("wine64", "wine64"))].into(), ..Default::default() };
        let mut table = Table::default();
        for _ in 0..12 {
            table.look_with(&mut fake, true).unwrap();
        }
        fake.processes.insert(10, ("enshrouded.exe", "Z:\\game\\enshrouded.exe"));
        table.look_with(&mut fake, true).unwrap();
        assert_eq!(table.named("enshrouded.exe").collect::<Vec<_>>(), [10]);
    }

    /// The listing tells one process from another, and says the same of a process that goes on.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_process_keeps_its_life_from_look_to_look() {
        let me = std::process::id();
        let life = |pid: u32| imp::Procfs.pids().unwrap().into_iter().find(|(p, _)| *p == pid).map(|(_, life)| life);
        let first = life(me).unwrap();
        assert_ne!(first, 0);
        assert_eq!(life(me), Some(first));
        assert_ne!(life(1), Some(first));
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn the_watchers_table_finds_what_find_exe_finds() {
        let me = std::env::current_exe().unwrap();
        let name = me.file_name().unwrap().to_str().unwrap();
        let dir = std::env::current_dir().unwrap();
        let mut table = Table::default();
        table.look(false).unwrap();
        let found = table.find(&dir, name).map(|p| p.pid);
        assert_eq!(found, find_exe(&dir, name).unwrap().map(|p| p.pid));
        assert!(found.is_some(), "this test's own process");
        assert!(table.find(&dir, "no-such-program.exe").is_none());
    }

    #[test]
    fn windows_game_candidates_with_unreadable_image_paths_refuse_changes() {
        let mut candidate = ProcessInfo { pid: 42, name: "enshrouded.exe".into(), exe: None, cmdline: vec![] };
        assert!(require_image_paths(&[(candidate.clone(), Extra::default())]).is_err(),
            "an unreadable image path does not prove that the game is stopped");
        #[cfg(windows)]
        {
            let mut finder = Finder::default();
            finder.named.insert(candidate.name.clone(), vec![(candidate.clone(), Extra::default())]);
            assert!(finder.find_listed_all(Path::new(r"C:\game"), &candidate.name).is_err());
        }
        candidate.exe = Some(PathBuf::from(r"C:\game\enshrouded.exe"));
        assert!(require_image_paths(&[(candidate, Extra::default())]).is_ok());
        assert!(require_image_paths(&[]).is_ok());
    }

    #[test]
    fn stat_state() {
        assert_eq!(parse_stat_state("123 (enshrouded_serv) S 1 2 3"), Some('S'));
        assert_eq!(parse_stat_state("9 (a) b) c) Z 1"), Some('Z'));
        assert_eq!(parse_stat_state("garbage"), None);
    }

    /// A game whose window thread ended (seen under Proton: the window is gone, the hosted world runs on): the
    /// process's first thread is a zombie, its own cmdline and cwd read empty, and it still has to be found.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_process_whose_first_thread_ended_still_runs() {
        extern "C" fn stay(_: *mut libc::c_void) -> *mut libc::c_void {
            // SAFETY: plain libc calls in the forked child.
            unsafe {
                libc::sleep(60);
                libc::_exit(0)
            }
        }
        // SAFETY: the child only creates one thread and ends its first one; the parent reaps it below.
        let child = unsafe { libc::fork() };
        assert!(child >= 0, "fork");
        if child == 0 {
            // SAFETY: see above. SYS_exit ends this thread only (not the process, as exit_group would).
            unsafe {
                let mut t: libc::pthread_t = std::mem::zeroed();
                if libc::pthread_create(&mut t, std::ptr::null(), stay, std::ptr::null_mut()) != 0 {
                    libc::_exit(3);
                }
                libc::syscall(libc::SYS_exit, 0);
                libc::_exit(4)
            }
        }
        let pid = child as u32;
        let state = || std::fs::read_to_string(format!("/proc/{pid}/stat")).ok().and_then(|s| parse_stat_state(&s));
        let end = std::time::Instant::now() + std::time::Duration::from_secs(5);
        while state() != Some('Z') && std::time::Instant::now() < end {
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
        let found = (|| {
            if state() != Some('Z') {
                return Err("the child's first thread did not end".to_string());
            }
            if !std::fs::read(format!("/proc/{pid}/cmdline")).unwrap_or_default().is_empty() {
                return Err("expected an empty cmdline for the ended first thread".into());
            }
            if !alive(pid) {
                return Err("alive() calls it gone".into());
            }
            let comm = std::fs::read_to_string(format!("/proc/{pid}/comm")).map_err(|e| e.to_string())?.trim_end().to_string();
            let cwd = std::env::current_dir().map_err(|e| e.to_string())?;
            let p = still_running(pid, &cwd, &comm).ok_or("still_running() does not find it")?;
            if p.cmdline.is_empty() {
                return Err("its command line was not read through the running thread".into());
            }
            if !list().map_err(|e| e.to_string())?.iter().any(|x| x.pid == pid && !x.cmdline.is_empty()) {
                return Err("list() leaves it out".into());
            }
            Ok(())
        })();
        // SAFETY: our own child.
        unsafe {
            libc::kill(child, libc::SIGKILL);
            libc::waitpid(child, std::ptr::null_mut(), 0);
        }
        found.unwrap();
        assert!(!alive(pid), "gone after the kill");
    }

    #[test]
    fn start_from_proc_stat_and_btime() {
        let stat = "4242 (enshrouded.exe) S 1 4242 4242 0 -1 4194560 0 0 0 0 0 0 0 0 20 0 1 0 12345 0 0";
        let proc_stat = "cpu  1 2 3\nbtime 1762400000\nprocesses 9\n";
        let t = parse_start(stat, proc_stat, 100).unwrap();
        assert_eq!(t, std::time::UNIX_EPOCH + std::time::Duration::from_millis(1_762_400_000_000 + 123_450));
        // a name with ") " in it does not shift the fields
        let odd = "7 (a) b) S 1 7 7 0 -1 0 0 0 0 0 0 0 0 0 20 0 1 0 250 0 0";
        assert_eq!(parse_start(odd, proc_stat, 250).unwrap(), std::time::UNIX_EPOCH + std::time::Duration::from_secs(1_762_400_001));
        assert!(parse_start("garbage", proc_stat, 100).is_none());
        assert!(parse_start(stat, "cpu 1 2 3\n", 100).is_none());
    }

    #[test]
    fn filetime_conversion() {
        // 2026-11-06T13:05:09.5Z = 1_793_970_309.5 s after 1970
        let ft = 116_444_736_000_000_000u64 + 1_793_970_309 * 10_000_000 + 5_000_000;
        assert_eq!(filetime_to_system(ft).unwrap(), std::time::UNIX_EPOCH + std::time::Duration::from_millis(1_793_970_309_500));
        assert!(filetime_to_system(1).is_none(), "before 1970");
        assert_eq!(crate::util::rfc3339(crate::util::unix(filetime_to_system(ft).unwrap())), "2026-11-06T13:05:09Z");
    }

    #[test]
    #[cfg_attr(target_os = "macos", ignore = "process start times are read on Linux and Windows only; macOS isn't a Kiln target")]
    fn own_start_time_is_in_the_past_and_stable() {
        let a = start_time(std::process::id()).expect("own start time");
        let now = std::time::SystemTime::now();
        assert!(a <= now + std::time::Duration::from_secs(1), "{a:?} after {now:?}");
        assert!(now.duration_since(a).unwrap_or_default() < std::time::Duration::from_secs(3600), "started over an hour ago?");
        assert_eq!(start_time(std::process::id()), Some(a), "the same value on every read");
        assert!(start_time(u32::MAX - 3).is_none());
    }

    #[test]
    #[cfg_attr(target_os = "macos", ignore = "process liveness is read on Linux and Windows only; macOS isn't a Kiln target")]
    fn self_is_listed_and_alive() {
        assert!(alive(std::process::id()));
        let me = list().unwrap();
        assert!(me.iter().any(|p| p.pid == std::process::id()));
    }

    #[cfg(windows)]
    #[test]
    fn windows_finds_own_exe_by_image_path() {
        use std::process::{Child, Command, Stdio};
        let current = std::env::current_exe().unwrap();
        if std::env::var_os("KILN_TEST_IMAGE_HELPER").as_deref() == current.file_name() {
            std::io::copy(&mut std::io::stdin().lock(), &mut std::io::sink()).unwrap();
            return;
        }

        struct Fixture {
            dir: PathBuf,
            child: Option<Child>,
        }
        impl Drop for Fixture {
            fn drop(&mut self) {
                if let Some(child) = &mut self.child {
                    let _ = child.kill();
                    let _ = child.wait();
                }
                let _ = std::fs::remove_dir_all(&self.dir);
            }
        }

        let id = crate::util::uuid_v4().unwrap();
        let dir = std::env::temp_dir().join(format!("kiln-image-{id}"));
        std::fs::create_dir(&dir).unwrap();
        let mut fixture = Fixture { dir, child: None };
        let name = format!("kiln-image-{id}.exe");
        let image = fixture.dir.join(&name);
        std::fs::copy(current, &image).unwrap();
        fixture.child = Some(Command::new(&image)
            .args(["--exact", "proc::tests::windows_finds_own_exe_by_image_path"])
            .env("KILN_TEST_IMAGE_HELPER", &name)
            .stdin(Stdio::piped()).stdout(Stdio::null()).spawn().unwrap());
        let pid = fixture.child.as_ref().unwrap().id();

        let p = find_exe(&fixture.dir, &name).unwrap().expect("helper found by image path");
        assert_eq!(p.pid, pid);
        assert_eq!(parent_pid(pid), Some(std::process::id()));
        assert_eq!(parent_pid(0), None);
        assert!(find_named(&name.to_ascii_uppercase()).unwrap().iter().any(|q| q.pid == pid));
        assert_eq!(find_exe_all(&fixture.dir, &name.to_ascii_uppercase()).unwrap().into_iter().map(|q| q.pid).collect::<Vec<_>>(), vec![pid]);
        // the same name in another folder is not this process
        assert!(find_exe(fixture.dir.parent().unwrap(), &name).unwrap().is_none_or(|p| p.pid != pid));
        // case-insensitive file name, as Windows treats it
        assert_eq!(find_exe(&fixture.dir, &name.to_ascii_uppercase()).unwrap().map(|p| p.pid), Some(pid));
        assert!(!alive(u32::MAX - 3));

        // (0.2.0-dev.32.14) what a run record holds and checks (server::adopt): the program, the start, the right to end
        assert_eq!(runs_exe(pid, &fixture.dir, &name), Some(true));
        assert_eq!(runs_exe(pid, fixture.dir.parent().unwrap(), &name), Some(false), "the same name elsewhere");
        assert_eq!(find_exe_readable(&fixture.dir, &name).map(|p| p.pid), Some(pid));
        let stamp = start_stamp(pid).expect("a start stamp");
        assert!(stamp.starts_with("windows:"), "{stamp}");
        assert_eq!(start_stamp(pid), Some(stamp), "the same on every read");
        assert_eq!(can_end(pid), Some(true), "this user's own process");
        let mut child = fixture.child.take().unwrap();
        child.kill().unwrap();
        child.wait().unwrap();
        drop(child);
        assert_eq!(runs_exe(pid, &fixture.dir, &name), Some(false), "ended: not running, never 'may not look'");
        assert_eq!(start_stamp(pid), None);
        assert!(find_exe_readable(&fixture.dir, &name).is_none());
    }

    #[cfg(not(windows))]
    #[test]
    fn wine_game_matches_by_argv0_or_cwd_not_by_name() {
        let dir = Path::new("/srv/games/Enshrouded");
        let exe = dir.join("enshrouded.exe");
        let p = |name: &str, a0: &str| ProcessInfo { pid: 1, name: name.into(), exe: None, cmdline: vec![a0.into()] };
        let none = Extra::default();
        assert!(matches_exe(&p("enshrouded.exe", "Z:\\srv\\games\\Enshrouded\\enshrouded.exe"), &none, dir, &exe, "enshrouded.exe"));
        // same name, other install
        assert!(!matches_exe(&p("enshrouded.exe", "Z:\\other\\enshrouded.exe"), &none, dir, &exe, "enshrouded.exe"));
        // C:\ path (Proton maps the library into the prefix): cwd decides
        let cwd = Extra { cwd: Some(dir.to_path_buf()) };
        assert!(matches_exe(&p("enshrouded.exe", "C:\\x\\enshrouded.exe"), &cwd, dir, &exe, "enshrouded.exe"));
        // a shell that merely cd'ed into the folder
        assert!(!matches_exe(&p("zsh", "zsh"), &cwd, dir, &exe, "enshrouded.exe"));
        // the server's comm is truncated
        let sdir = Path::new("/srv/s");
        assert!(matches_exe(&p("enshrouded_serv", "./enshrouded_server.exe"), &Extra { cwd: Some(sdir.into()) }, sdir,
            &sdir.join("enshrouded_server.exe"), "enshrouded_server.exe"));
    }
}
