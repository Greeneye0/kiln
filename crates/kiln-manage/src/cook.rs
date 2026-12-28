//! Cooking a mod: one implementation for `kiln cook`, `kiln build` and the launcher.
//!
//! A mod with a cook recipe (`<mod>/*/cook.json`, or looks and sounds declared in `blocks/*.json`) has files that are
//! made on each machine from that machine's game: models, animations, sounds, Impact programs. The cook tools
//! ([`crate::cooktools`]) make them, into the mod's `assets/cooked` folder and nowhere else, so a cooked mod keeps its
//! identity ([`crate::hash::mod_identity`]). Each cook records what it wrote in the game it read
//! (`<game>/kiln/state/cook-receipts`, [`Receipt`]): kiln.assets in that game loads a cooked file only when a receipt
//! lists its bytes, so a cooked file a player was given (in an archive, a modpack, a copy) is never loaded
//! (docs/kiln/modding/cooking.md).
//!
//! - [`cook_folder`] cooks (or only checks) one mod folder: the sound blocks' steps, every recipe whose own check says
//!   a cook is needed, the looks of the blocks. It returns what each recipe did and what the tools said (its end).
//!   Every tool runs within [`CookOptions::limits`]; one that passes them is stopped with every process it started.
//! - [`needs_cook`] is the one rule for when the launcher cooks a mod before the game starts: the mod was never cooked
//!   for this game (it was installed or switched on), its files changed (it was updated), the game's build changed
//!   since its last cook (cooked files are made from game data), its last cook failed, it asks for a newer Kiln than
//!   the one whose tools cooked it (a new word of a recipe or block they did not know), or the files its last cook made
//!   are gone or changed. A mod that asks for a newer Kiln than the game has waits for the update: it is not cooked.
//! - [`CookedState`] (`<game>/kiln/state/cooked.json`) is the record that rule reads: per mod, what was cooked for
//!   which game build and by which Kiln's tools, and how it ended.
//! - [`plan`] lists the mods of the game's profile that need a cook; [`cook_mods`] cooks them one after the other. One
//!   mod's failed cook stops neither the others nor the start of the game: it is reported as not cooked, with the
//!   tool's own text. [`cook_due`] is the launcher's whole cook: the active profile applied first, the game's lock held
//!   ([`crate::state::lock_game`]: no start and no other cook of this game meanwhile), the due mods cooked from scratch.

use crate::mod_package::PREV_PREFIX;
use crate::cooktools::CookTools;
use crate::game::GameInstall;
use crate::semver::{SemVersion, VersionRange};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, VecDeque};
use std::io::{BufRead, BufReader, Read};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

// ---------------------------------------------------------------------------------------------- one folder ----

/// How long a cook's tools may take ([`CookOptions::limits`]). A tool that passes a limit is stopped with every process
/// it started (its process group; on Windows its job), and its recipe fails with a sentence that names the limit.
/// None: no limit (`kiln cook`, `kiln build`: a developer's terminal, where Ctrl+C stops a tool).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct Limits {
    /// One tool's whole run (a recipe's cook, the looks).
    pub run: Option<Duration>,
    /// A tool that prints nothing for this long.
    pub quiet: Option<Duration>,
    /// A short step: a recipe's own check, the sound blocks' step, the looks' probe.
    pub step: Option<Duration>,
}

impl Limits {
    /// The launcher's: a cook never holds Play for ever. A real cook takes seconds to a few minutes.
    pub const LAUNCHER: Limits = Limits {
        run: Some(Duration::from_secs(30 * 60)),
        quiet: Some(Duration::from_secs(10 * 60)),
        step: Some(Duration::from_secs(120)),
    };
    /// A background cook's ([`crate::cook_ahead`]): the same, but its short steps run behind everything else the
    /// computer does and may take longer before they count as hung.
    pub const BACKGROUND: Limits = Limits { step: Some(Duration::from_secs(10 * 60)), ..Limits::LAUNCHER };
}

/// How [`cook_folder`] runs.
#[derive(Debug, Clone, Default)]
pub struct CookOptions {
    /// The game the cook reads (a client's folder, or a dedicated server's). None: only the tools that need no game
    /// run (sounds and animations of the mod's own files); a recipe that reads the game is `skipped` (or stops a
    /// strict run).
    pub game: Option<PathBuf>,
    /// Only say whether a cook is needed; nothing is written.
    pub check: bool,
    /// The mod's id for a project whose `kiln.mod.json` is made by its build (ids follow from it).
    pub mod_id: Option<String>,
    /// A problem that is not a recipe's own (no tool for it, no game to read, the sound blocks' steps) stops the run
    /// with a [`CookStop`] instead of being reported in the result: `kiln cook`. Off: `kiln build` and the launcher.
    pub strict: bool,
    /// Cook every recipe, whatever its own check says. A recipe's check reads the mod's files only (the recipe, its
    /// sources, its outputs, the last report): it cannot see that the game was updated, or that the files in
    /// `assets/cooked` were made somewhere else. The launcher's cook ([`cook_due`]) and `kiln cook --force`.
    /// Without effect on a `check`.
    pub force: bool,
    /// Start from nothing: the folder's `assets/cooked` and its receipts in the game are removed first, so what is
    /// there after the cook is what this cook made. The launcher's cook ([`cook_due`]).
    pub clean: bool,
    /// How long the tools may take ([`Limits::LAUNCHER`] for the launcher; none for `kiln cook` and `kiln build`).
    pub limits: Limits,
    /// The tools, and everything they start, run behind what else the computer does: Linux nice 19 and the idle I/O
    /// class (macOS nice 19), Windows the below-normal priority class. A background cook ([`crate::cook_ahead`]).
    pub low_priority: bool,
    /// Ignore the local per-model cache (`KILN_MODEL_CACHE=0`): `kiln cook --no-cache`.
    pub no_cache: bool,
    /// An animation or body block that fails is left out and the rest is cooked (`KILN_COOK_LEAVE_OUT` for the cook
    /// tools): a player's cooks, the launcher's and the background one. An author's cook fails on it.
    pub leave_out: bool,
}

/// Why a strict [`cook_folder`] stopped: `code` is `kiln cook`'s error code.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CookStop {
    pub code: &'static str,
    pub message: String,
}

/// One recipe of a [`CookReport`] (`kiln cook --json` prints these keys).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RecipeResult {
    /// The recipe file, or the mod's `blocks` folder for the looks.
    pub recipe: PathBuf,
    pub tool: String,
    /// The cook's end (absent in a check).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub ok: Option<bool>,
    /// Whether the tool ran (false: it was up to date).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cooked: Option<bool>,
    /// A check's answer.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub needed: Option<bool>,
    /// Why it did not run (no tool for it, no game to read).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub skipped: Option<String>,
}

/// What [`cook_folder`] did.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CookReport {
    /// Every recipe ended well (a check: none needs a cook).
    pub ok: bool,
    pub recipes: Vec<RecipeResult>,
    /// What the tools said, in order: what a player reads when a cook fails. Its end only, when they said much
    /// ([`TEXT_KEPT`]).
    #[serde(skip)]
    pub text: String,
}

/// The cook recipes of a mod folder: every `<dir>/*/cook.json` (assets, impact, audio), sorted.
pub fn recipes(dir: &Path) -> Vec<PathBuf> {
    let mut v: Vec<PathBuf> = std::fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path().join("cook.json")).filter(|p| p.is_file()).collect();
    v.sort();
    v
}

/// Whether a mod folder has anything a cook may have to make: a recipe, or blocks (their looks and sounds are cooked
/// without a recipe of the mod's own). The tools say the rest.
pub fn has_recipe(dir: &Path) -> bool {
    !recipes(dir).is_empty() || std::fs::read_dir(dir.join("blocks")).into_iter().flatten().flatten().any(|e| e.path().extension().is_some_and(|x| x == "json"))
}

fn read_jsonc(p: &Path) -> Option<serde_json::Value> {
    parse_jsonc(&crate::quick::read_in_memory(p).ok()?)
}

fn parse_jsonc(bytes: &[u8]) -> Option<serde_json::Value> {
    crate::jsonc::parse(std::str::from_utf8(bytes).ok()?.trim_start_matches('\u{feff}')).ok()
}

// ------------------------------------------------------------------------------------------ running a tool ----

/// A line a tool prints is cut at this many bytes (the rest of it is dropped, "…" says so).
pub const LINE_MAX: usize = 4096;
/// What is kept of what the tools said ([`CookReport::text`]): the last this many bytes, whole lines.
pub const TEXT_KEPT: usize = 256 * 1024;
/// After a tool ended, how long the pipes it left to processes it started may stay open before those are stopped.
const AFTER_EXIT: Duration = Duration::from_secs(5);
/// Windows: how long the processes of a stopped tool may take to be gone ([`Tree::kill`]).
#[cfg(windows)]
const END_WAIT: Duration = Duration::from_secs(5);
/// Windows: how long one step of a cook waits for files of the mod that another program has open (a virus scanner reads
/// each new file): setting aside, putting back, clearing up ([`Patience`]). All of them and [`END_WAIT`] together stay
/// below what somebody who asked waits ([`crate::give_way::WAIT`]).
const HELD_WAIT: Duration = Duration::from_secs(3);

/// Tries again what Windows refuses while another program has the file open: moving or removing it, or a folder with it
/// in. One time limit for all that is tried with it. Elsewhere an open file is in nobody's way: one try.
struct Patience(Instant);

impl Patience {
    fn new(wait: Duration) -> Patience {
        Patience(Instant::now() + wait)
    }

    fn with<T, E>(&self, mut what: impl FnMut() -> std::result::Result<T, E>) -> std::result::Result<T, E> {
        loop {
            match what() {
                Err(_) if cfg!(windows) && Instant::now() < self.0 => std::thread::sleep(Duration::from_millis(25)),
                other => return other,
            }
        }
    }
}

/// The end of what the tools said, at most [`TEXT_KEPT`] bytes: the oldest lines go first.
#[derive(Default)]
struct Tail {
    lines: VecDeque<String>,
    bytes: usize,
    dropped: bool,
}

impl Tail {
    fn push(&mut self, line: &str) {
        self.bytes += line.len() + 1;
        self.lines.push_back(line.to_string());
        while self.bytes > TEXT_KEPT && self.lines.len() > 1 {
            let old = self.lines.pop_front().expect("more than one");
            self.bytes -= old.len() + 1;
            self.dropped = true;
        }
    }

    fn text(&self) -> String {
        let mut s = String::with_capacity(self.bytes + 4);
        if self.dropped {
            s.push_str("…\n");
        }
        for l in &self.lines {
            s.push_str(l);
            s.push('\n');
        }
        s
    }
}

/// Reads `pipe` line by line, each line at most [`LINE_MAX`] bytes (the rest of a longer one is read and dropped),
/// and sends them on: a tool that prints a huge line, or a lot, never makes Kiln hold it all.
fn read_lines(pipe: Box<dyn Read + Send>, err: bool, tx: std::sync::mpsc::SyncSender<(bool, String)>) {
    let mut r = BufReader::with_capacity(64 * 1024, pipe);
    let mut line: Vec<u8> = Vec::new();
    let mut cut = false;
    loop {
        let (done, used) = match r.fill_buf() {
            Ok([]) => (true, 0),
            Ok(buf) => {
                let (chunk, end) = match buf.iter().position(|&b| b == b'\n') {
                    Some(i) => (&buf[..i], Some(i + 1)),
                    None => (buf, None),
                };
                let room = LINE_MAX.saturating_sub(line.len());
                line.extend_from_slice(&chunk[..chunk.len().min(room)]);
                cut |= chunk.len() > room;
                if end.is_some() {
                    let mut text = String::from_utf8_lossy(&line).trim_end_matches('\r').to_string();
                    if cut {
                        text.push('…');
                    }
                    if tx.send((err, text)).is_err() {
                        return;
                    }
                    line.clear();
                    cut = false;
                }
                (false, end.unwrap_or(buf.len()))
            }
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => (false, 0),
            Err(_) => (true, 0),
        };
        r.consume(used);
        if done {
            if !line.is_empty() {
                let mut text = String::from_utf8_lossy(&line).trim_end_matches('\r').to_string();
                if cut {
                    text.push('…');
                }
                let _ = tx.send((err, text));
            }
            return;
        }
    }
}

/// The processes a tool started, as one: on Unix its own process group (only when a limit applies: a terminal's
/// Ctrl+C reaches a tool of `kiln cook` as before), on Windows a job object that ends them all. On Windows the tool is
/// started suspended, put into its job, and only then resumed: nothing it starts runs outside the job, and a tool that
/// cannot be put into one is ended before it ran and the cook fails.
struct Tree {
    #[cfg(windows)]
    job: Option<windows_job::Job>,
    #[cfg(windows)]
    low: bool,
    own_group: bool,
}

/// This process behind everything else: nice 19, on Linux the idle I/O class too (macOS: throttled disk I/O), and the
/// end of the launcher ends it (a tool of a background cook must not go on writing after the launcher closed). What it
/// starts inherits the CPU and I/O priorities.
#[cfg(unix)]
pub(crate) fn lower_priority() {
    // SAFETY: plain system calls on this process; what they answer is not needed.
    unsafe {
        libc::setpriority(libc::PRIO_PROCESS, 0, 19);
        #[cfg(target_os = "linux")]
        {
            const IOPRIO_WHO_PROCESS: libc::c_int = 1;
            const IOPRIO_IDLE: libc::c_int = 3 << 13;
            libc::syscall(libc::SYS_ioprio_set, IOPRIO_WHO_PROCESS, 0, IOPRIO_IDLE);
            libc::prctl(libc::PR_SET_PDEATHSIG, libc::SIGKILL as libc::c_ulong);
        }
        #[cfg(target_os = "macos")]
        {
            const IOPOL_TYPE_DISK: libc::c_int = 0;
            const IOPOL_SCOPE_PROCESS: libc::c_int = 0;
            const IOPOL_THROTTLE: libc::c_int = 3;
            unsafe extern "C" {
                fn setiopolicy_np(iotype: libc::c_int, scope: libc::c_int, policy: libc::c_int) -> libc::c_int;
            }
            setiopolicy_np(IOPOL_TYPE_DISK, IOPOL_SCOPE_PROCESS, IOPOL_THROTTLE);
        }
    }
}

impl Tree {
    fn prepare(cmd: &mut Command, limited: bool, low: bool) -> Tree {
        #[cfg(unix)]
        if limited {
            use std::os::unix::process::CommandExt;
            cmd.process_group(0);
        }
        #[cfg(unix)]
        if low {
            use std::os::unix::process::CommandExt;
            // SAFETY: only system calls, which are safe between fork and exec.
            unsafe { cmd.pre_exec(|| {
                lower_priority();
                Ok(())
            }) };
        }
        #[cfg(windows)]
        if limited {
            use std::os::windows::process::CommandExt;
            // CREATE_NO_WINDOW (as cooktools sets it) and CREATE_SUSPENDED: resumed once the job holds it (started);
            // BELOW_NORMAL_PRIORITY_CLASS for a background cook (its job holds what it starts to it too)
            cmd.creation_flags(0x0800_0000 | 0x0000_0004 | if low { 0x0000_4000 } else { 0 });
        }
        let _ = (cmd, low);
        Tree {
            #[cfg(windows)]
            job: None,
            #[cfg(windows)]
            low,
            own_group: limited,
        }
    }

    /// The tool runs: on Windows (with limits) it is put into its job and resumed; Err (the tool ended) when that fails.
    fn started(&mut self, child: &mut Child) -> std::io::Result<()> {
        #[cfg(windows)]
        if self.own_group {
            match windows_job::Job::for_child(child, self.low) {
                Some(job) => self.job = Some(job),
                None => {
                    let e = std::io::Error::last_os_error();
                    let _ = child.kill();
                    let _ = child.wait();
                    return Err(std::io::Error::new(e.kind(), format!("the cook tool could not be put into a job that ends it with what it starts: {e}")));
                }
            }
            if let Err(e) = windows_job::resume(child) {
                let _ = child.kill();
                let _ = child.wait();
                return Err(e);
            }
        }
        let _ = child;
        Ok(())
    }

    /// Stops the tool and every process it started, and reaps the tool. On Windows they are gone when this returns (a
    /// process that still ends holds its files open, and Windows moves none of those), [`END_WAIT`] at most.
    fn kill(&self, child: &mut Child) {
        #[cfg(unix)]
        if self.own_group {
            // SAFETY: a plain kill(2) of the process group the tool leads (process_group(0) above made it).
            unsafe { libc::kill(-(child.id() as libc::pid_t), libc::SIGKILL) };
        }
        #[cfg(windows)]
        if let Some(j) = &self.job {
            j.terminate(END_WAIT);
        }
        let _ = child.kill();
        let _ = child.wait();
    }
}

#[cfg(windows)]
mod windows_job {
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{CreateToolhelp32Snapshot, TH32CS_SNAPTHREAD, THREADENTRY32, Thread32First, Thread32Next};
    use windows_sys::Win32::System::JobObjects::{
        AssignProcessToJobObject, CreateJobObjectW, JOBOBJECT_BASIC_ACCOUNTING_INFORMATION, JOBOBJECT_EXTENDED_LIMIT_INFORMATION,
        JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, JOB_OBJECT_LIMIT_PRIORITY_CLASS, JobObjectBasicAccountingInformation,
        JobObjectBasicProcessIdList, JobObjectExtendedLimitInformation, QueryInformationJobObject, SetInformationJobObject,
        TerminateJobObject,
    };
    use windows_sys::Win32::System::Threading::{
        BELOW_NORMAL_PRIORITY_CLASS, OpenProcess, OpenThread, PROCESS_SYNCHRONIZE, ResumeThread, THREAD_SUSPEND_RESUME, WaitForSingleObject,
    };
    use std::time::{Duration, Instant};

    /// JOBOBJECT_BASIC_PROCESS_ID_LIST with room for more processes than a cook starts.
    #[repr(C)]
    struct Pids {
        assigned: u32,
        listed: u32,
        ids: [usize; 256],
    }

    /// A job the tool runs in: what it starts runs in it too, and closing the job (or [`Job::terminate`]) ends them all.
    pub struct Job(HANDLE);

    impl Job {
        /// None when the job cannot be made or the process cannot be put into it (`GetLastError` says why). `low`: every
        /// process of it runs below normal priority.
        pub fn for_child(child: &std::process::Child, low: bool) -> Option<Job> {
            use std::os::windows::io::AsRawHandle;
            // SAFETY: plain Win32 calls on a handle this function owns and on the child's process handle.
            unsafe {
                let job = CreateJobObjectW(std::ptr::null(), std::ptr::null());
                if job.is_null() {
                    return None;
                }
                let mut info: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                if low {
                    info.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_PRIORITY_CLASS;
                    info.BasicLimitInformation.PriorityClass = BELOW_NORMAL_PRIORITY_CLASS;
                }
                let set = SetInformationJobObject(job, JobObjectExtendedLimitInformation, &info as *const _ as *const _,
                                                  std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32);
                if set == 0 || AssignProcessToJobObject(job, child.as_raw_handle() as HANDLE) == 0 {
                    CloseHandle(job);
                    return None;
                }
                Some(Job(job))
            }
        }

        /// Ends every process of the job and waits until they are gone, `wait` at most: TerminateJobObject only starts
        /// that, and a process has its files open until its very end.
        pub fn terminate(&self, wait: Duration) {
            let until = Instant::now() + wait;
            // SAFETY: the job handle is open until drop; the two structures are the sizes the calls are told; each process
            // handle is closed after its wait.
            unsafe {
                let mut pids: Pids = std::mem::zeroed();
                QueryInformationJobObject(self.0, JobObjectBasicProcessIdList, &mut pids as *mut _ as *mut _,
                                          std::mem::size_of::<Pids>() as u32, std::ptr::null_mut());
                let held: Vec<HANDLE> = pids.ids.iter().take((pids.listed as usize).min(pids.ids.len()))
                    .map(|id| OpenProcess(PROCESS_SYNCHRONIZE, 0, *id as u32)).filter(|h| !h.is_null()).collect();
                TerminateJobObject(self.0, 1);
                for h in held {
                    WaitForSingleObject(h, until.saturating_duration_since(Instant::now()).as_millis() as u32);
                    CloseHandle(h);
                }
                // one that was started between the two calls
                while Instant::now() < until {
                    let mut now: JOBOBJECT_BASIC_ACCOUNTING_INFORMATION = std::mem::zeroed();
                    let known = QueryInformationJobObject(self.0, JobObjectBasicAccountingInformation, &mut now as *mut _ as *mut _,
                                                          std::mem::size_of::<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>() as u32, std::ptr::null_mut());
                    if known == 0 || now.ActiveProcesses == 0 {
                        break;
                    }
                    std::thread::sleep(Duration::from_millis(5));
                }
            }
        }
    }

    impl Drop for Job {
        fn drop(&mut self) {
            // SAFETY: closing the handle this Job owns (with KILL_ON_JOB_CLOSE: whatever still runs in it ends).
            unsafe { CloseHandle(self.0) };
        }
    }

    /// Resumes the threads of a process started suspended (its main thread: std keeps no handle to it).
    pub fn resume(child: &std::process::Child) -> std::io::Result<()> {
        let pid = child.id();
        // SAFETY: a thread snapshot, walked and closed here; each thread handle is closed after its resume.
        unsafe {
            let snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
            if snap == INVALID_HANDLE_VALUE {
                return Err(std::io::Error::last_os_error());
            }
            let mut entry: THREADENTRY32 = std::mem::zeroed();
            entry.dwSize = std::mem::size_of::<THREADENTRY32>() as u32;
            let mut resumed = 0;
            let mut more = Thread32First(snap, &mut entry) != 0;
            while more {
                if entry.th32OwnerProcessID == pid {
                    let t = OpenThread(THREAD_SUSPEND_RESUME, 0, entry.th32ThreadID);
                    if !t.is_null() {
                        if ResumeThread(t) != u32::MAX {
                            resumed += 1;
                        }
                        CloseHandle(t);
                    }
                }
                more = Thread32Next(snap, &mut entry) != 0;
            }
            CloseHandle(snap);
            if resumed == 0 {
                return Err(std::io::Error::other("the cook tool was started suspended and could not be resumed"));
            }
        }
        Ok(())
    }
}

/// How a tool's run ended ([`run_tool`]).
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Ended {
    /// It exited with 0.
    ok: bool,
    /// Its exit code (None: stopped by a signal, or by Kiln).
    code: Option<i32>,
    /// Kiln stopped it: why, as a sentence.
    stopped: Option<String>,
}

impl Ended {
    /// The command exited successfully without timing out or being cancelled.
    pub(crate) fn succeeded(&self) -> bool {
        self.ok
    }
}

fn minutes(d: Duration) -> String {
    let s = d.as_secs();
    if s >= 120 { format!("{} minutes", s / 60) } else { format!("{s} seconds") }
}

/// Runs a tool and hands each line it prints (stdout and stderr, as they come; `true` for stderr) to `on_line`, within
/// `limit` (the whole run) and `quiet` (no line for that long), until `stop()` says stop. A tool stopped for any of
/// them is ended with every process it started and reaped; the reason is in [`Ended::stopped`]. A tool that ended
/// while processes it started still hold its output open gets [`AFTER_EXIT`], then those are stopped too.
fn run_tool(cmd: &mut Command, limit: Option<Duration>, quiet: Option<Duration>, low: bool, stop: &dyn Fn() -> bool,
            on_line: &mut dyn FnMut(bool, &str)) -> std::io::Result<Ended> {
    let limited = limit.is_some() || quiet.is_some();
    let mut tree = Tree::prepare(cmd, limited, low);
    let mut child = cmd.stdin(Stdio::null()).stdout(Stdio::piped()).stderr(Stdio::piped()).spawn()?;
    tree.started(&mut child)?;
    let (tx, rx) = std::sync::mpsc::sync_channel::<(bool, String)>(256);
    let mut readers = Vec::new();
    for (pipe, err) in [(child.stdout.take().map(|p| Box::new(p) as Box<dyn Read + Send>), false), (child.stderr.take().map(|p| Box::new(p) as Box<dyn Read + Send>), true)] {
        if let Some(pipe) = pipe {
            let tx = tx.clone();
            readers.push(std::thread::spawn(move || read_lines(pipe, err, tx)));
        }
    }
    drop(tx);
    let start = Instant::now();
    let mut last = Instant::now();
    let mut exited: Option<(Instant, std::process::ExitStatus)> = None;
    let mut stopped: Option<String> = None;
    let mut open = true; // the tool's output can still bring lines
    // Every pass looks at the limits, the stop and the tool's end, whether a line came or not: a tool that keeps
    // printing is stopped like a silent one.
    loop {
        if open {
            match rx.recv_timeout(Duration::from_millis(100)) {
                Ok((err, line)) => {
                    last = Instant::now();
                    on_line(err, &line);
                }
                Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => open = false,
                Err(std::sync::mpsc::RecvTimeoutError::Timeout) => {}
            }
        } else {
            std::thread::sleep(Duration::from_millis(100));
        }
        if exited.is_none()
            && let Ok(Some(status)) = child.try_wait()
        {
            exited = Some((Instant::now(), status));
        }
        if !open && exited.is_some() {
            break;
        }
        if stop() {
            stopped = Some("stopped: the cook was canceled".into());
        } else if let Some(l) = limit.filter(|l| start.elapsed() >= *l) {
            stopped = Some(format!("stopped after {}: a cook tool may take that long at most", minutes(l)));
        } else if let Some(q) = quiet.filter(|q| last.elapsed() >= *q) {
            stopped = Some(format!("stopped: the cook tool said nothing for {}", minutes(q)));
        } else if exited.is_some_and(|(at, _)| at.elapsed() >= AFTER_EXIT) {
            break; // what it started still holds its output: stopped below
        }
        if stopped.is_some() {
            break;
        }
    }
    if stopped.is_some() || open {
        tree.kill(&mut child);
        // the readers end once every holder of the pipes is gone; a holder Kiln could not stop is not waited for
    } else {
        for r in readers {
            let _ = r.join();
        }
    }
    let status = match exited {
        Some((_, s)) => s,
        None => child.wait()?,
    };
    let ok = stopped.is_none() && status.success();
    Ok(Ended { ok, code: if stopped.is_some() { None } else { status.code() }, stopped })
}

/// [`run_tool`] for a short step whose output is read after it ended: (how it ended, stdout, stderr), each output at
/// most [`TEXT_KEPT`] bytes.
pub(crate) fn run_step(cmd: &mut Command, limit: Option<Duration>, low: bool, stop: &dyn Fn() -> bool) -> std::io::Result<(Ended, String, String)> {
    let (mut out, mut err) = (Tail::default(), Tail::default());
    let end = run_tool(cmd, limit, None, low, stop, &mut |is_err, line| if is_err { err.push(line) } else { out.push(line) })?;
    Ok((end, out.text(), err.text()))
}

/// The cook tools' command, with the receipt asked for: a cook through Kiln records what it wrote in the game it read
/// (`KILN_COOK_RECEIPT=1`, tools/*/cookpaths.py `receipt`). The rest of the environment is the command's own.
fn with_receipt(mut cmd: Command) -> Command {
    cmd.env("KILN_COOK_RECEIPT", "1");
    cmd
}

/// A cook tool's command that keeps in `replaced` what it replaces of the mod's own files (`KILN_COOK_REPLACED`,
/// tools/*/cookpaths.py `write`), for [`SetAside::undo`].
fn with_replaced(mut cmd: Command, replaced: Option<&Path>) -> Command {
    if let Some(r) = replaced {
        cmd.env("KILN_COOK_REPLACED", r);
    }
    cmd
}

/// A cook tool's command that goes on without a block that fails, when it may (tools/animcook/anicook/blocks.py
/// `leaving_out`). Set or cleared: never what this program was started with.
fn with_leave_out(mut cmd: Command, leave_out: bool) -> Command {
    cmd.env_remove("KILN_COOK_SKIP");
    if leave_out {
        cmd.env("KILN_COOK_LEAVE_OUT", "1");
    } else {
        cmd.env_remove("KILN_COOK_LEAVE_OUT");
    }
    cmd
}

/// Recipes with sound steps the blocks made, so that deleting the last sound block also removes its steps.
pub fn has_sound_blocks(dir: &Path) -> bool {
    let has_sounds = std::fs::read_dir(dir.join("blocks")).into_iter().flatten().flatten()
        .any(|e| e.path().extension().is_some_and(|x| x == "json") && read_jsonc(&e.path()).is_some_and(|d| d.get("sounds").is_some()));
    has_sounds || read_jsonc(&dir.join("assets/cook.json")).is_some_and(|d| d.get("blockSounds").is_some())
}

/// Whether a folder needs the cook tools at all: sound blocks, a recipe, or blocks that may hold looks.
pub fn wants_tools(dir: &Path) -> bool {
    has_sound_blocks(dir) || !recipes(dir).is_empty() || dir.join("blocks").is_dir()
}

/// The first step of a cook: the steps of the mod's sound blocks (`blocks/*.json` "sounds") written into its
/// `assets/cook.json` (soundcook `blocks`), or with `check` compared with it. -> whether the recipe is current. Nothing
/// runs for a mod without sound blocks. A failure stops a strict run and is a warning otherwise.
pub fn sound_blocks(tools: &CookTools, dir: &Path, opts: &CookOptions, say: &mut dyn FnMut(&str)) -> std::result::Result<bool, CookStop> {
    sound_blocks_watched(tools, dir, opts, None, say, &|| false)
}

fn sound_blocks_watched(tools: &CookTools, dir: &Path, opts: &CookOptions, replaced: Option<&Path>, say: &mut dyn FnMut(&str), stop: &dyn Fn() -> bool)
                        -> std::result::Result<bool, CookStop> {
    if !has_sound_blocks(dir) {
        return Ok(true);
    }
    let mut cmd = with_replaced(tools.script_command("tools/soundcook/soundcook.py"), replaced);
    cmd.arg("blocks").arg(dir);
    if opts.check {
        cmd.arg("--check");
    }
    if let Some(id) = opts.mod_id.as_deref().filter(|id| !id.is_empty() && !dir.join("kiln.mod.json").is_file()) {
        cmd.arg("--mod").arg(id);
    }
    let error = match run_step(&mut cmd, opts.limits.step, opts.low_priority, stop) {
        Ok((end, said, _)) if end.ok || (opts.check && end.code == Some(1)) => {
            if opts.check || said.contains("written") || said.contains("removed") {
                say(&format!("kiln: {}", said.trim()));
            }
            return Ok(end.ok);
        }
        Ok((end, _, err)) => end.stopped.unwrap_or_else(|| err.trim().to_string()),
        Err(e) => e.to_string(),
    };
    if opts.strict {
        return Err(CookStop { code: "cook_failed", message: format!("sound blocks: {error}") });
    }
    say(&format!("kiln: warning: sound blocks: {error}"));
    Ok(false)
}


/// Cooks one mod folder (a mod project, or an installed mod's folder), or with `check` only says what needs a cook.
///
/// 1. the steps of the mod's sound blocks are written into `assets/cook.json` (soundcook `blocks`);
/// 2. every recipe (`*/cook.json`) is asked whether it needs a cook (the tool's own `--check`: the recipe, its
///    sources, its outputs and the report of the last cook; with [`CookOptions::force`] it is not asked) and cooked
///    when it does, with `--update-manifest`;
/// 3. the looks of `blocks/*.json` are cooked for a mod whose own recipe runs no modelcook (one that does cooks them).
///
/// Every line a tool prints goes to `on_line` as it comes and into [`CookReport::text`]. A recipe that fails does not
/// stop the others. Everything a cook writes from the game goes into the mod's `assets/cooked` (the tools refuse
/// anything else), so the mod's identity is the same before and after; the tools record it in the game's receipts.
/// A cook (not a check) of a folder waits for another cook of the same folder to end first.
pub fn cook_folder(tools: &CookTools, dir: &Path, opts: &CookOptions, on_line: &mut dyn FnMut(&str)) -> std::result::Result<CookReport, CookStop> {
    cook_folder_watched(tools, dir, opts, &mut |_, line| on_line(line), &|| false)
}

/// [`cook_folder`] that `stop()` ends (the tool that runs is stopped with what it started, and nothing else starts),
/// with each line marked as a tool's error output (`true`: what it printed on stderr) or not (its stdout, and Kiln's
/// own lines): `kiln cook` prints them where the tool did.
pub fn cook_folder_watched(tools: &CookTools, dir: &Path, opts: &CookOptions, on_line: &mut dyn FnMut(bool, &str), stop: &dyn Fn() -> bool)
                           -> std::result::Result<CookReport, CookStop> {
    cook_folder_held(tools, dir, opts, on_line, stop, false, &|| None)
}

/// [`cook_folder_watched`] that asks `refuse()` again once the folder's lock is held (the wait for it can be long): Some
/// (why) ends the cook there, before anything is set aside (`busy`).
fn cook_folder_held(tools: &CookTools, dir: &Path, opts: &CookOptions, on_line: &mut dyn FnMut(bool, &str), stop: &dyn Fn() -> bool,
                    package: bool, refuse: &dyn Fn() -> Option<String>) -> std::result::Result<CookReport, CookStop> {
    let fail = |code: &'static str, message: String| CookStop { code, message };
    // one cook of a folder at a time
    let _lock = if opts.check {
        None
    } else {
        let busy = format!("another cook of {} did not end", dir.display());
        let wait = opts.limits.run.map_or(Duration::from_secs(24 * 3600), |r| r + Duration::from_secs(60));
        let held = match crate::state::lock_cook_folder(dir, Duration::ZERO, stop, &busy) {
            Err(e) if e.code == ErrorCode::Busy => {
                on_line(false, &format!("kiln: waiting for another cook of {} to end", dir.display()));
                crate::state::lock_cook_folder(dir, wait, stop, &busy)
            }
            other => other,
        };
        Some(held.map_err(|e| fail(if e.code == ErrorCode::Canceled { "canceled" } else { "busy" }, e.message))?)
    };
    if let Some(why) = refuse() {
        return Err(fail("busy", why));
    }
    if opts.check {
        return cook_steps(tools, dir, opts, None, on_line, stop);
    }
    // What earlier runs left set aside (their putting back failed, or they were stopped) is never read as instructions
    // and never deleted before a cook of this mod ended well. All it may do: when assets/cooked is missing, its plain
    // `cooked` folder becomes assets/cooked again (without receipts: the next cook that ends well writes them).
    let note = put_back_cooked(dir);
    if let Some(n) = &note {
        on_line(false, &format!("kiln: {n}"));
    }
    // A clean cook sets what it replaces aside, held by this run (set_aside) and put back by this run when the cook
    // does not end well (a missing source, a cancel, a tool that fails): a mod that worked keeps working.
    let kept = if opts.clean {
        let mut k = set_aside(dir, opts.game.as_deref()).map_err(|e| fail("io", e.message))?;
        k.package = package;
        Some(k)
    } else { None };
    let mut r = cook_steps(tools, dir, opts, kept.as_ref().map(|k| k.replaced.as_path()), on_line, stop);
    // A .kiln must keep the files its author shipped. Detect a tool rewriting one of them while we can
    // still undo its writes and restore the last good cook. Otherwise the host would unpack over our outputs.
    if package && let (Ok(rep), Some(k)) = (&mut r, &kept) && rep.ok && !k.changed(dir).is_empty() {
        let why = "kiln: the cook changed the package's own files. Ask its author to rebuild the package.";
        on_line(false, why);
        rep.text.push_str(why);
        rep.ok = false;
    }
    if let (Ok(rep), Some(n)) = (&mut r, &note)
        && !rep.ok
    {
        rep.text.push_str(&format!("kiln: {n}\n")); // the end of the text is what a failed cook's notice shows
    }
    if r.as_ref().is_ok_and(|rep| rep.ok) {
        if let Some(k) = kept {
            k.drop_stale_receipts(dir, opts.game.as_deref());
        }
        if opts.clean || opts.force {
            remove_left_overs(dir);
        }
    } else if let Some(k) = kept {
        let back = k.restore(dir, opts.game.as_deref());
        let mut told = Vec::new();
        let changed: Vec<String> = k.changed(dir).iter().map(|f| f.strip_prefix(dir).unwrap_or(f).display().to_string()).collect();
        if !changed.is_empty() {
            told.push(format!("kiln: changed while this cook ran, and left as it is now: {}", changed.join(", ")));
        }
        // the set-aside holds the cooked files only while they could not be put back: when something else failed (one of
        // the mod's own files, a receipt), the error says what, and where a kept copy is
        let left = k.prev.as_deref().filter(|p| std::fs::symlink_metadata(p.join("cooked")).is_ok());
        match (back, left) {
            (Ok(()), _) => on_line(false, &format!("kiln: {} keeps the files of its last cook", dir.display())),
            (Err(e), Some(left)) => told.push(format!("kiln: the files of {} from before this cook could not be put back ({}): they stay in \
                {}, and become its assets/cooked again at its next cook if that folder is missing then", dir.display(), e.message,
                left.display())),
            (Err(e), None) => told.push(format!("kiln: not everything this cook changed in {} could be put back: {}", dir.display(), e.message)),
        }
        for line in told {
            on_line(false, &line);
            if let Ok(rep) = &mut r {
                rep.text.push_str(&format!("{line}\n")); // for the notice, as above
            }
        }
    }
    r
}

/// Resolves `rel` (a report's `out` or `sources` path, relative to `base_dir`) inside `mod_dir`, refusing absolute
/// paths, traversal above `mod_dir`, or any symlink along the way (including before a `..`).
fn resolve_in_mod(mod_dir: &Path, base_dir: &Path, rel: &str) -> Option<PathBuf> {
    if rel.is_empty() || rel.starts_with('/') || rel.starts_with('\\')
        || rel.as_bytes().get(1) == Some(&b':') || Path::new(rel).is_absolute()
    {
        return None;
    }
    let base_rel = base_dir.strip_prefix(mod_dir).ok()?;
    let mut parts: Vec<String> = Vec::new();
    for c in base_rel.components() {
        match c {
            std::path::Component::Normal(s) => parts.push(s.to_string_lossy().into_owned()),
            std::path::Component::CurDir => {}
            _ => return None,
        }
    }
    let build = |parts: &[String]| {
        let mut p = mod_dir.to_path_buf();
        for seg in parts {
            p.push(seg);
        }
        p
    };
    crate::engine_mods::refuse_symlink_path(mod_dir, &build(&parts)).ok()?;
    for seg in rel.split(['/', '\\']) {
        match seg {
            "" | "." => {}
            ".." => {
                crate::engine_mods::refuse_symlink_path(mod_dir, &build(&parts)).ok()?;
                parts.pop()?;
            }
            other => parts.push(other.to_owned()),
        }
    }
    let target = build(&parts);
    crate::engine_mods::refuse_symlink_path(mod_dir, &target).ok()?;
    Some(target)
}

/// Whether the sources recorded in a cook report are still present and unchanged relative to `base_dir` (the recipe's
/// folder). `modelcook`, `animcook` and `impact` record `"sources": { path: sha256 | null }`; `soundcook` records
/// `"sources": [ { "file": path, "sha256": sha256 } ]`.
///
/// Paths outside `mod_dir` or through a symlink are not resolved here (the cook tool's own `--check` already verified
/// them if the tool is still active), so they keep the report active instead of silently dropping receipt/version checks.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SourcesState {
    Current,
    Stale,
    Doubt,
}

// A path alone can't identify bytes across the report and receipt checks. Save the file's
// identity and change time from before the read. Without a reliable key, read it again.
type Verified = std::collections::HashMap<PathBuf, (crate::filecache::FileKey, String)>;

#[derive(Default)]
struct FileChecks<'a> {
    files: Vec<(PathBuf, &'a str, Option<u64>, u64)>,
    queued: std::collections::HashMap<PathBuf, (Option<crate::filecache::FileKey>, &'a str)>,
}

impl<'a> FileChecks<'a> {
    fn add(&mut self, verified: &Verified, file: PathBuf, want: &'a str) -> bool {
        let Ok(meta) = std::fs::symlink_metadata(&file) else { return false };
        if !meta.is_file() || crate::util::is_link_path(&file, &meta) {
            return false;
        }
        #[cfg(unix)]
        let key = crate::filecache::FileKey::from_metadata(&meta);
        #[cfg(not(unix))]
        let key = crate::filecache::FileKey::of(&file);
        if let Some((was, have)) = verified.get(&file)
            && Some(*was) == key
        {
            return have.eq_ignore_ascii_case(want);
        }
        if let Some((was, previous)) = self.queued.get(&file) {
            return *was == key && previous.eq_ignore_ascii_case(want);
        }
        self.queued.insert(file.clone(), (key, want));
        self.files.push((file, want, Some(meta.len()), meta.len()));
        true
    }

    fn verify(self, verified: &mut Verified, workers: usize, stop: &dyn Fn() -> bool) -> bool {
        if !self.files.is_empty() && crate::mod_package::fast_read::verify_files_sha256(&self.files, workers, stop) != Some(true) {
            return false;
        }
        for (path, (key, digest)) in self.queued {
            if let Some(key) = key {
                verified.insert(path, (key, digest.to_owned()));
            }
        }
        true
    }
}

fn report_sources_state(
    mod_dir: &Path,
    base_dir: &Path,
    sources: &serde_json::Value,
    verified: &mut Verified,
    workers: usize,
    stop: &dyn Fn() -> bool,
) -> SourcesState {
    let mut items: Vec<(&str, Option<&str>)> = Vec::new();
    match sources {
        serde_json::Value::Object(map) => {
            items.reserve(map.len());
            for (rel, val) in map {
                if val.is_null() {
                    items.push((rel.as_str(), None));
                } else if let Some(h) = val.as_str() {
                    items.push((rel.as_str(), Some(h)));
                } else {
                    return SourcesState::Doubt;
                }
            }
        }
        serde_json::Value::Array(arr) => {
            items.reserve(arr.len());
            for entry in arr {
                let (Some(rel), Some(want)) = (entry["file"].as_str(), entry["sha256"].as_str()) else {
                    return SourcesState::Doubt;
                };
                items.push((rel, Some(want)));
            }
        }
        _ => return SourcesState::Doubt,
    }
    let mut checks = FileChecks::default();
    for (rel, want) in items {
        let Some(p) = resolve_in_mod(mod_dir, base_dir, rel) else { continue };
        let ok = match want {
            None => !p.exists(),
            Some(want) => checks.add(verified, p, want),
        };
        if !ok {
            return SourcesState::Stale;
        }
    }
    if checks.verify(verified, workers, stop) { SourcesState::Current } else { SourcesState::Stale }
}

/// Whether the outputs recorded in a cook report are still present and intact on disk.
fn report_outputs_current(
    mod_dir: &Path,
    base_dir: &Path,
    out_dir: &Path,
    tool: &str,
    outputs: &serde_json::Value,
    verified: &mut Verified,
    workers: usize,
    stop: &dyn Fn() -> bool,
) -> bool {
    let Some(arr) = outputs.as_array() else { return false };
    let root = if tool == "impact" { out_dir } else { base_dir };
    let mut checks = FileChecks::default();
    for entry in arr {
        let (Some(rel), Some(want)) = (entry["file"].as_str(), entry["sha256"].as_str()) else { return false };
        let Some(p) = resolve_in_mod(mod_dir, root, rel) else { return false };
        if !checks.add(verified, p, want) {
            return false;
        }
    }
    checks.verify(verified, workers, stop)
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct ActiveReport {
    tool: String,
    kiln: Option<String>,
    tool_id: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum ActiveReports {
    Current(Vec<ActiveReport>),
    /// Something about the recipe or one of its reports could not be verified: when in doubt, cook.
    Doubt,
}

/// The cook tools that wrote a current report for `recipe` (whose `top_tool` is `recipe`'s `"tool"`, default
/// `"modelcook"`): each report whose `ok` is true, whose `recipe_sha256` matches `recipe`'s bytes now, whose recorded
/// `sources` still match on disk, and whose recorded `outputs` are intact. Returns [`ActiveReports::Doubt`] whenever
/// the recipe, output folder, or an existing report cannot be verified so `kiln cook` never skips in doubt.
///
/// When a recipe's top tool has no steps of its own (every step belongs to a dispatched tool, or `steps` is empty),
/// the top tool writes neither a report nor a receipt: only the dispatched tools that ran do. Checking receipts and
/// Kiln/tool versions against the tools that actually have current reports avoids re-cooking on an empty top tool while
/// still catching a missing or stale receipt, version mismatch, or corrupt report.
#[cfg(test)]
fn recipe_reports(mod_dir: &Path, recipe: &Path, top_tool: &str) -> ActiveReports {
    let mut verified = std::collections::HashMap::new();
    recipe_reports_verified(mod_dir, recipe, top_tool, &mut verified, crate::mod_package::fast_read::play_workers(), &|| false)
}

fn recipe_reports_verified(
    mod_dir: &Path,
    recipe: &Path,
    top_tool: &str,
    verified: &mut Verified,
    workers: usize,
    stop: &dyn Fn() -> bool,
) -> ActiveReports {
    let Ok(recipe_bytes) = crate::quick::read_in_memory(recipe) else { return ActiveReports::Doubt };
    let recipe_sha = crate::hash::sha256_hex(&recipe_bytes);
    let doc = parse_jsonc(&recipe_bytes);
    let default_out = if top_tool == "impact" { "../assets/cooked/impact" } else { "cooked" };
    let out_str = doc.as_ref().and_then(|d| d["out"].as_str()).unwrap_or(default_out);
    let base_dir = recipe.parent().unwrap_or(mod_dir);
    let Some(out_dir) = resolve_in_mod(mod_dir, base_dir, out_str) else { return ActiveReports::Doubt };

    let mut candidates: Vec<(&str, PathBuf)> = vec![(top_tool, out_dir.join("cook-report.json"))];
    if top_tool != "impact" {
        for (other, _, _) in crate::cooktools::TOOLS {
            if other != top_tool && other != "impact" {
                candidates.push((other, out_dir.join(format!("cook-report.{other}.json"))));
            }
        }
    }
    let mut active = Vec::new();
    for (tool, report_path) in candidates {
        match std::fs::symlink_metadata(&report_path) {
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
            Err(_) => return ActiveReports::Doubt,
            Ok(_) => {}
        }
        if crate::engine_mods::refuse_symlink_path(mod_dir, &report_path).is_err() {
            return ActiveReports::Doubt;
        }
        let key = crate::filecache::FileKey::of(&report_path);
        let Ok(bytes) = crate::quick::read_in_memory(&report_path) else { return ActiveReports::Doubt };
        let Ok(v) = serde_json::from_slice::<serde_json::Value>(&bytes) else { return ActiveReports::Doubt };
        let Some(rec_sha) = v["recipe_sha256"].as_str() else { return ActiveReports::Doubt };
        if !rec_sha.eq_ignore_ascii_case(&recipe_sha) {
            continue;
        }
        if v["ok"].as_bool() != Some(true) {
            return ActiveReports::Doubt;
        }
        match report_sources_state(mod_dir, base_dir, &v["sources"], verified, workers, stop) {
            SourcesState::Stale => continue,
            SourcesState::Doubt => return ActiveReports::Doubt,
            SourcesState::Current => {}
        }
        if !v["outputs"].is_null() && !report_outputs_current(mod_dir, base_dir, &out_dir, tool, &v["outputs"], verified, workers, stop) {
            return ActiveReports::Doubt;
        }
        if let Some(key) = key {
            verified.insert(report_path, (key, crate::hash::sha256_hex(&bytes)));
        }
        active.push(ActiveReport {
            tool: tool.to_string(),
            kiln: v["kiln"].as_str().map(str::to_owned),
            tool_id: v["tool_id"].as_str().map(str::to_owned),
        });
    }
    ActiveReports::Current(active)
}

/// The Kiln and tool versions recorded in `assets/cooked/cook-report.looks.json`, or `None` if corrupt/unverifiable.
fn looks_report_meta(mod_dir: &Path) -> Option<(Option<String>, Option<String>)> {
    let report_path = mod_dir.join("assets/cooked/cook-report.looks.json");
    crate::engine_mods::refuse_symlink_path(mod_dir, &report_path).ok()?;
    let bytes = crate::quick::read_in_memory(&report_path).ok()?;
    let v: serde_json::Value = serde_json::from_slice(&bytes).ok()?;
    (v["ok"].as_bool() == Some(true)).then(|| (v["kiln"].as_str().map(str::to_owned), v["tool_id"].as_str().map(str::to_owned)))
}

/// The steps of [`cook_folder_watched`], the folder's lock held. `replaced`: [`SetAside::replaced`] of a clean cook.
fn cook_steps(tools: &CookTools, dir: &Path, opts: &CookOptions, replaced: Option<&Path>, on_line: &mut dyn FnMut(bool, &str), stop: &dyn Fn() -> bool)
              -> std::result::Result<CookReport, CookStop> {
    let mut text = Tail::default();
    let mut tell = |err: bool, line: &str, text: &mut Tail| {
        on_line(err, line);
        text.push(line);
    };
    let fail = |code: &'static str, message: String| CookStop { code, message };
    let mut all_ok = true;
    let mut results = Vec::new();
    let quiet = !opts.strict; // kiln build and the launcher: nothing is said about what is up to date
    // a game with Kiln loads only cooked files its receipts list: a recipe with none there is cooked, whatever its own
    // check says (files cooked before receipts existed, or for another game)
    let receipts_needed = opts.game.as_deref().filter(|g| g.join(crate::paths::game::KILN).is_dir());
    let kiln_range = crate::manifest::read_kiln(dir).ok().and_then(|m| m.kiln_range().map(str::to_owned));
    let tools_version = tools.version();
    let tools_id = tools.tool_id();

    // 1. sound blocks
    match sound_blocks_watched(tools, dir, opts, replaced, &mut |l| tell(false, l, &mut text), stop) {
        Ok(current) => all_ok &= current,
        Err(e) => return Err(e),
    }

    // 2. the recipes
    let list = recipes(dir);
    let looks = dir.join("blocks").is_dir()
        && read_jsonc(&dir.join("assets/cook.json")).map(|d| d["tool"].as_str().unwrap_or("modelcook").to_string()).as_deref() != Some("modelcook");
    if list.is_empty() && !looks {
        if opts.strict {
            tell(false, "no cook recipes (*/cook.json) in this project", &mut text);
        }
        return Ok(CookReport { ok: all_ok, recipes: results, text: text.text() });
    }
    for r in &list {
        if stop() {
            tell(false, "kiln: the cook was stopped", &mut text);
            return Ok(CookReport { ok: false, recipes: results, text: text.text() });
        }
        let tool = read_jsonc(r).and_then(|d| d["tool"].as_str().map(str::to_owned)).unwrap_or_else(|| "modelcook".into());
        let entry = |ok, cooked, needed, skipped: Option<String>| RecipeResult { recipe: r.clone(), tool: tool.clone(), ok, cooked, needed, skipped };
        let Some((_, verb)) = tools.script(&tool) else {
            let msg = format!("{}: no cook tool '{tool}' in {}", r.display(), tools.root.display());
            if opts.strict {
                return Err(fail("tool_missing", msg));
            }
            tell(false, &format!("kiln: warning: {msg}"), &mut text);
            all_ok = false;
            results.push(entry(Some(false), None, None, Some(msg)));
            continue;
        };
        let mut no_receipt = false;
        let mut newer_kiln = false;
        let mut version_changed = false;
        let mut doubt = false;
        let needed = if opts.force && !opts.check {
            true
        } else {
            let mut chk = tools.command(&tool).expect("the tool's script was found above");
            chk.arg(verb).arg(r).arg("--check");
            let check_ok = run_step(&mut chk, opts.limits.step, opts.low_priority, stop).is_ok_and(|(end, _, _)| end.ok);
            if !check_ok || opts.game.is_none() {
                // without a game nothing can be cooked better than it is: a build server keeps the files that came with the
                // mod, whichever Kiln made them, when the tool's own check says they are of these sources
                !check_ok
            } else {
                let rel = r.strip_prefix(dir).map(|p| p.to_string_lossy().replace('\\', "/")).unwrap_or_default();
                let receipts = receipts_needed.map(|g| receipts_of(g, dir));
                let workers = crate::mod_package::fast_read::play_workers();
                let mut verified = std::collections::HashMap::new();
                match recipe_reports_verified(dir, r, &tool, &mut verified, workers, stop) {
                    ActiveReports::Doubt => {
                        doubt = true;
                        true
                    }
                    ActiveReports::Current(active) => {
                        for rep in &active {
                            let rec = receipts.as_ref().and_then(|all| all.iter().find(|(_, x)| x.tool == rep.tool && x.recipe == rel));
                            if receipts.is_some() && !rec.is_some_and(|(_, x)| as_made_with(dir, x, &mut verified, workers, stop)) {
                                no_receipt = true;
                            }
                            let cooked_by = rec.and_then(|(_, x)| x.kiln.as_deref()).or(rep.kiln.as_deref());
                            if kiln_range.as_deref().is_some_and(|kr| asks_newer_kiln_than(kr, cooked_by, tools_version.as_deref())) {
                                newer_kiln = true;
                            }
                            if let Some(tv) = tools_version.as_deref()
                                && (rep.kiln.as_deref() != Some(tv) || rec.is_some_and(|(_, x)| x.kiln.as_deref() != Some(tv)))
                            {
                                version_changed = true;
                            }
                            if let Some(tid) = tools_id.as_deref()
                                && (rep.tool_id.as_deref() != Some(tid) || rec.is_some_and(|(_, x)| x.tool_id.as_deref() != Some(tid)))
                            {
                                version_changed = true;
                            }
                        }
                        if let Some(all) = &receipts {
                            let npc_missing_receipt = !active.is_empty()
                                && dir.join("assets/cooked/npc-bodies.v1.json").is_file()
                                && !all.iter().any(|(_, x)| x.tool == "npc-bodies" && as_made_with(dir, x, &mut verified, workers, stop));
                            let npc_receipt_stale = all.iter().any(|(_, x)| x.tool == "npc-bodies" && !as_made_with(dir, x, &mut verified, workers, stop));
                            if npc_missing_receipt || npc_receipt_stale {
                                no_receipt = true;
                            }
                        }
                        no_receipt || newer_kiln || version_changed
                    }
                }
            }
        };
        if no_receipt && !opts.check {
            tell(false, &format!("kiln: {}: no receipt of this game lists its files: cooked again, so the game loads them", r.display()), &mut text);
        } else if doubt && !opts.check {
            tell(false, &format!("kiln: {}: cook report could not be verified: cooked again", r.display()), &mut text);
        } else if newer_kiln && !opts.check {
            tell(false, &format!("kiln: {}: cooked by an older Kiln than this mod asks for: cooked again", r.display()), &mut text);
        } else if version_changed && !opts.check {
            tell(false, &format!("kiln: {}: cooked by another Kiln or tool version: cooked again", r.display()), &mut text);
        }
        if opts.check {
            tell(false, &format!("{}: {}", r.display(), if needed { "cook needed" } else { "up to date" }), &mut text);
            all_ok &= !needed;
            results.push(entry(None, None, Some(needed), None));
            continue;
        }
        if !needed {
            if !quiet {
                tell(false, &format!("{}: up to date", r.display()), &mut text);
            }
            results.push(entry(Some(true), Some(false), None, None));
            continue;
        }
        let mut cmd = with_replaced(with_receipt(tools.command(&tool).expect("the tool's script was found above")), replaced);
        if opts.no_cache {
            cmd.env("KILN_MODEL_CACHE", "0");
        }
        cmd = with_leave_out(cmd, opts.leave_out);
        match &opts.game {
            Some(g) => {
                cmd.arg("--game").arg(g);
            }
            None if tool == "soundcook" || tool == "animcook" => {
                cmd.arg("--no-game");
            }
            None => {
                let msg = format!("{}: the cook reads your installed game; none found (--game or KILN_GAME)", r.display());
                if opts.strict {
                    return Err(fail("not_found", msg));
                }
                tell(false, &format!("kiln: warning: {msg}"), &mut text);
                all_ok = false;
                results.push(entry(Some(false), None, None, Some(msg)));
                continue;
            }
        }
        cmd.arg(verb).arg(r).arg("--update-manifest");
        tell(false, &format!("kiln: cooking {} ({tool})", r.display()), &mut text);
        let ok = match run_tool(&mut cmd, opts.limits.run, opts.limits.quiet, opts.low_priority, stop, &mut |e, l| tell(e, l, &mut text)) {
            Ok(end) => {
                if let Some(why) = &end.stopped {
                    tell(false, &format!("kiln: {}: {why}", r.display()), &mut text);
                }
                end.ok
            }
            Err(e) if opts.strict => return Err(fail("tool_missing", format!("cannot run {cmd:?}: {e}"))),
            Err(e) => {
                tell(false, &format!("kiln: cannot run the cook tool: {e}"), &mut text);
                false
            }
        };
        all_ok &= ok;
        results.push(entry(Some(ok), Some(true), None, None));
    }

    // 3. the looks of blocks/*.json, cooked with no recipe of the mod's own (`modelcook.py looks`)
    let mut no_looks = !looks;
    if looks && !stop() {
        let script = "tools/modelcook/modelcook.py";
        let where_ = dir.join("blocks");
        let entry = |ok, cooked, needed, skipped: Option<String>| RecipeResult { recipe: where_.clone(), tool: "modelcook".into(), ok, cooked, needed, skipped };
        let mut probe_cmd = tools.script_command(script);
        probe_cmd.arg("looks").arg(dir).arg("--check");
        if let Ok((probe, said, _)) = run_step(&mut probe_cmd, opts.limits.step, opts.low_priority, stop) {
            if said.contains("no looks") {
                no_looks = true;
                if opts.strict && list.is_empty() {
                    tell(false, "no cook recipes (*/cook.json) in this project, and no looks with files in blocks/*.json", &mut text);
                }
            } else {
                let mut no_receipt = false;
                let mut newer_kiln = false;
                let mut version_changed = false;
                let mut doubt = false;
                let needed = if (opts.force && !opts.check) || !probe.ok {
                    true
                } else if opts.game.is_none() {
                    false // as for a recipe: no game, so the tool's own check decides
                } else if let Some((report_kiln, report_tool_id)) = looks_report_meta(dir) {
                    let receipts = receipts_needed.map(|g| receipts_of(g, dir));
                    let rec = receipts.as_ref().and_then(|all| all.iter().find(|(_, x)| x.tool == "modelcook.looks" && x.recipe == "assets/cook.json"));
                    if receipts.is_some() && !rec.is_some_and(|(_, x)| as_made(dir, x)) {
                        no_receipt = true;
                    }
                    let cooked_by = rec.and_then(|(_, x)| x.kiln.as_deref()).or(report_kiln.as_deref());
                    if kiln_range.as_deref().is_some_and(|kr| asks_newer_kiln_than(kr, cooked_by, tools_version.as_deref())) {
                        newer_kiln = true;
                    }
                    if let Some(tv) = tools_version.as_deref()
                        && (report_kiln.as_deref() != Some(tv) || rec.is_some_and(|(_, x)| x.kiln.as_deref() != Some(tv)))
                    {
                        version_changed = true;
                    }
                    if let Some(tid) = tools_id.as_deref()
                        && (report_tool_id.as_deref() != Some(tid) || rec.is_some_and(|(_, x)| x.tool_id.as_deref() != Some(tid)))
                    {
                        version_changed = true;
                    }
                    no_receipt || newer_kiln || version_changed
                } else {
                    doubt = true;
                    true
                };
                if no_receipt && !opts.check {
                    tell(false, &format!("kiln: {} (looks): no receipt of this game lists its files: cooked again, so the game loads them", where_.display()), &mut text);
                } else if doubt && !opts.check {
                    tell(false, &format!("kiln: {} (looks): cook report could not be verified: cooked again", where_.display()), &mut text);
                } else if newer_kiln && !opts.check {
                    tell(false, &format!("kiln: {} (looks): cooked by an older Kiln than this mod asks for: cooked again", where_.display()), &mut text);
                } else if version_changed && !opts.check {
                    tell(false, &format!("kiln: {} (looks): cooked by another Kiln or tool version: cooked again", where_.display()), &mut text);
                }
                if opts.check {
                    tell(false, &format!("{} (looks): {}", where_.display(), if needed { "cook needed" } else { "up to date" }), &mut text);
                    all_ok &= !needed;
                    results.push(entry(None, None, Some(needed), None));
                } else if !needed {
                    if !quiet {
                        tell(false, &format!("{} (looks): up to date", where_.display()), &mut text);
                    }
                    results.push(entry(Some(true), Some(false), None, None));
                } else if let Some(game) = &opts.game {
                    let mut cmd = with_leave_out(with_replaced(with_receipt(tools.script_command(script)), replaced), opts.leave_out);
                    if opts.no_cache {
                        cmd.env("KILN_MODEL_CACHE", "0");
                    }
                    cmd.arg("--game").arg(game).arg("looks").arg(dir).arg("--update-manifest");
                    // a model's GUID follows from the mod's id: a project whose kiln.mod.json is made by the build says it
                    if let Some(id) = opts.mod_id.as_deref().filter(|id| !id.is_empty() && !dir.join("kiln.mod.json").is_file()) {
                        cmd.arg("--mod").arg(id);
                    }
                    tell(false, &format!("kiln: cooking the looks of {}", where_.display()), &mut text);
                    let ok = match run_tool(&mut cmd, opts.limits.run, opts.limits.quiet, opts.low_priority, stop, &mut |e, l| tell(e, l, &mut text)) {
                        Ok(end) => {
                            if let Some(why) = &end.stopped {
                                tell(false, &format!("kiln: {} (looks): {why}", where_.display()), &mut text);
                            }
                            end.ok
                        }
                        Err(e) if opts.strict => return Err(fail("tool_missing", format!("cannot run {cmd:?}: {e}"))),
                        Err(e) => {
                            tell(false, &format!("kiln: cannot run the cook tool: {e}"), &mut text);
                            false
                        }
                    };
                    all_ok &= ok;
                    results.push(entry(Some(ok), Some(true), None, None));
                } else {
                    let msg = format!("{} (looks): the cook reads your installed game; none found (--game or KILN_GAME)", where_.display());
                    if opts.strict {
                        return Err(fail("not_found", msg));
                    }
                    tell(false, &format!("kiln: warning: {msg}"), &mut text);
                    all_ok = false;
                    results.push(entry(Some(false), None, None, Some(msg)));
                }
            }
        }
    }
    if stop() {
        tell(false, "kiln: the cook was stopped", &mut text);
        all_ok = false;
    }
    if let Some(game) = &opts.game
        && no_looks && all_ok && !opts.check
    {
        drop_looks_receipt(game, dir);
    }
    Ok(CookReport { ok: all_ok, recipes: results, text: text.text() })
}

/// The receipt of a looks run this mod no longer has (its recipe makes those models itself: until 0.2.0-dev.33.28 a recipe
/// of animcook's or soundcook's got a looks run too, which made them again) goes when it names other bytes than are there
/// now, with the report of that run: no cook would write it again, so the mod would be due at the next start.
fn drop_looks_receipt(game: &Path, dir: &Path) {
    for (file, r) in receipts_of(game, dir) {
        if r.tool == "modelcook.looks" && !as_made(dir, &r) {
            let _ = std::fs::remove_file(&file);
            let _ = std::fs::remove_file(dir.join("assets/cooked/cook-report.looks.json"));
        }
    }
}

/// What one clean cook set aside, held by that run alone ([`set_aside`]): `assets/cooked` renamed to
/// `assets/.kiln-cooked-prev-<hex>/cooked` (a dot name no identity counts), and in memory the receipts of this folder
/// and the mod's own files a cook may write, as they were. Only this run puts them back ([`SetAside::restore`]).
struct SetAside {
    /// Kiln.Host verifies the read-only flag of unpacked package files as well as their bytes.
    package: bool,
    prev: Option<PathBuf>,
    /// Each receipt with its bytes and its write time: a cook writes a receipt anew (a new file renamed over it), and one
    /// written again with the same bytes (the same files, in the same second) is still this cook's.
    receipts: Vec<(PathBuf, Vec<u8>, Option<std::time::SystemTime>)>,
    /// The mod's own files a cook may write, as they were: to name those that are not, once a
    /// failed cook put back its own ([`SetAside::changed`]).
    own: Vec<(PathBuf, Option<Vec<u8>>)>,
    /// Where the tools of this cook keep what they replace of those files ([`with_replaced`]): the author may save one
    /// meanwhile. It goes with this run.
    replaced: PathBuf,
    _replaced: Option<crate::library::TempDir>,
}

#[cfg(test)]
thread_local! {
    /// The next [`SetAside::restore`] on this thread fails, as a sharing violation or a permission would.
    static FAIL_RESTORE: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

fn own_files(dir: &Path) -> std::io::Result<Vec<PathBuf>> {
    let mut v = vec![dir.join("assets/assets.json"), dir.join("assets/cook.json")];
    // no blocks folder: none of those. A folder that cannot be listed is an error: a file missed here would count as
    // made by the cook, and a failed cook's putting back would remove it
    match std::fs::read_dir(dir.join("blocks")) {
        Ok(rd) => {
            for e in rd {
                let p = e?.path();
                if p.file_name().and_then(|n| n.to_str()).is_some_and(|n| n.ends_with(".materials.json")) {
                    v.push(p);
                }
            }
        }
        Err(e) if matches!(e.kind(), std::io::ErrorKind::NotFound | std::io::ErrorKind::NotADirectory) => {}
        Err(e) => return Err(e),
    }
    v.sort();
    Ok(v)
}

/// What is in `f` now. "Not there" is None: what the system says is not there, or what is there and is no file (a folder
/// of that name, a link: a putting back leaves both alone). A question that fails is no answer, and an error.
fn read_own(f: &Path) -> Result<Option<Vec<u8>>> {
    match std::fs::symlink_metadata(f) {
        Ok(m) if m.is_file() => crate::quick::read_in_memory(f).map(Some),
        Ok(_) => Ok(None),
        Err(e) if matches!(e.kind(), std::io::ErrorKind::NotFound | std::io::ErrorKind::NotADirectory) => Ok(None),
        Err(e) => Err(crate::util::io_at(f, "reading")(e)),
    }
}

/// A content as the cook tools note it ([`with_replaced`]): its SHA-256, `-` for no file.
fn content_note(bytes: Option<&[u8]>) -> String {
    bytes.map_or_else(|| "-".into(), crate::hash::sha256_hex)
}

/// What the cook tools made of `file`, by their notes: first what it held before their writes (the author's version when
/// they wrote over something saved meanwhile), then every content they gave it. Empty: they noted no write of it.
fn contents_of<'a>(notes: &'a str, file: &Path) -> Vec<&'a str> {
    let mut held = Vec::new();
    for line in notes.lines() {
        let mut part = line.splitn(3, ' ');
        if let (Some(was), Some(wrote), Some(name)) = (part.next(), part.next(), part.next())
            && file.file_name().is_some_and(|n| n == name)
        {
            if !held.contains(&was) {
                held = vec![was];
            }
            held.push(wrote);
        }
    }
    held
}

/// The set-asides earlier runs left in `dir`'s assets folder, newest first (whatever they hold, links too). None when
/// the assets folder is not the mod's own (it, or the mod folder, is a link): what lies behind a link is another
/// folder's, and neither put back from nor cleaned up.
fn left_over(dir: &Path) -> Vec<PathBuf> {
    if crate::engine_mods::refuse_symlink_path(dir, &dir.join("assets")).is_err() {
        return Vec::new();
    }
    let mut v: Vec<(std::time::SystemTime, PathBuf)> = std::fs::read_dir(dir.join("assets")).into_iter().flatten().flatten()
        .filter(|e| e.file_name().to_string_lossy().starts_with(PREV_PREFIX))
        .map(|e| (e.path().symlink_metadata().and_then(|m| m.modified()).unwrap_or(std::time::UNIX_EPOCH), e.path())).collect();
    v.sort_by(|a, b| b.cmp(a));
    v.into_iter().map(|(_, p)| p).collect()
}

/// Whether `dir` and everything below it are plain folders and files (no link anywhere, none followed).
fn plain_tree(dir: &Path) -> bool {
    let mut stack = vec![dir.to_path_buf()];
    while let Some(d) = stack.pop() {
        let Ok(rd) = std::fs::read_dir(&d) else { return false };
        for e in rd.flatten() {
            match e.file_type() {
                Ok(t) if t.is_dir() => stack.push(e.path()),
                Ok(t) if t.is_file() => {}
                _ => return false,
            }
        }
    }
    true
}

/// When `assets/cooked` is missing: the newest left-over whose `cooked` is a plain folder with no link in it becomes
/// `assets/cooked` again (a rename within the mod's assets folder). Nothing else of a left-over is read or written.
/// -> what to tell (put back, or why not), None when there is no left-over or assets/cooked is there.
fn put_back_cooked(dir: &Path) -> Option<String> {
    let assets = dir.join("assets");
    let cooked = assets.join("cooked");
    let left = left_over(dir);
    if left.is_empty() || std::fs::symlink_metadata(&cooked).is_ok() || crate::engine_mods::refuse_symlink_path(dir, &cooked).is_err() {
        return None;
    }
    let patience = Patience::new(HELD_WAIT);
    for l in &left {
        let inner = l.join("cooked");
        let plain = std::fs::symlink_metadata(l).is_ok_and(|m| m.is_dir()) && std::fs::symlink_metadata(&inner).is_ok_and(|m| m.is_dir());
        if plain && plain_tree(&inner) && patience.with(|| std::fs::rename(&inner, &cooked)).is_ok() {
            remove_emptied(dir);
            return Some(format!("{}: the cooked files of an earlier cook were put back from {} (without their receipts: under \"cooked\": \
                \"local\" they load again once a cook of this mod ends well)", dir.display(), l.display()));
        }
    }
    Some(format!("{}: an earlier cook left {} set aside, and none of it could be made its assets/cooked again; it is kept until a \
        cook of this mod ends well", dir.display(), left.iter().map(|l| l.display().to_string()).collect::<Vec<_>>().join(", ")))
}

/// When `assets/cooked` is there but only half made (a cook that was killed, or one whose putting back another program
/// that had a file open did not let through): each file the receipts in `game` list that is not there as made, and lies
/// as made in a left-over, goes back to its place. A receipt is the last thing a cook writes, so until then the receipts
/// name the files of before. Once they find every file in assets/cooked the left-overs are of no use, and go.
/// -> what to tell, None when nothing was put back.
fn put_back_listed(dir: &Path, game: &Path) -> Option<String> {
    let cooked = dir.join("assets").join("cooked");
    let left: Vec<PathBuf> = left_over(dir).into_iter()
        .filter(|l| [l, &l.join("cooked")].into_iter().all(|d| std::fs::symlink_metadata(d).is_ok_and(|m| m.is_dir())) && plain_tree(&l.join("cooked")))
        .collect();
    if left.is_empty() || !std::fs::symlink_metadata(&cooked).is_ok_and(|m| m.is_dir()) || crate::engine_mods::refuse_symlink_path(dir, &cooked).is_err() {
        return None;
    }
    let patience = Patience::new(HELD_WAIT);
    let is = |f: &Path, want: &str| crate::hash::sha256_file(f).is_ok_and(|(have, _)| have.eq_ignore_ascii_case(want));
    let (mut back, mut missing, mut listed) = (0, 0, 0);
    for (_, r) in receipts_of(game, dir) {
        for (rel, want) in &r.files {
            listed += 1;
            if is_as_made(dir, rel, want) {
                continue;
            }
            let from = safe_listed(rel).then(|| left.iter().map(|l| l.join(rel)).find(|f| is(f, want))).flatten();
            let to = dir.join("assets").join(rel);
            let done = from.is_some_and(|from| crate::engine_mods::refuse_symlink_path(dir, &to).is_ok()
                && patience.with(|| bring(&from, &to)).is_ok() && is(&to, want));
            if done { back += 1 } else { missing += 1 }
        }
    }
    if listed > 0 && missing == 0 {
        remove_left_overs(dir);
    }
    (back > 0).then(|| format!("{}: {back} cooked file(s) of before a cook that did not end were put back", dir.display()))
}

/// `from` becomes `to` (a cooked file of the mod, in the folder of another), over what is there. One that another
/// program has open cannot be moved on Windows, but mostly be read: it is copied then, and stays where it is as well.
fn bring(from: &Path, to: &Path) -> std::io::Result<()> {
    if let Some(up) = to.parent() {
        std::fs::create_dir_all(up)?;
    }
    std::fs::rename(from, to).or_else(|e| if cfg!(windows) { std::fs::copy(from, to).map(|_| ()) } else { Err(e) })
}

/// Every file below `from` to the same place below `to`, over what is there ([`bring`]). Each is tried; Err is the
/// first that could not be brought.
fn bring_all(from: &Path, to: &Path, patience: &Patience) -> std::io::Result<()> {
    let mut first = Ok(());
    for e in std::fs::read_dir(from)? {
        let e = e?;
        let at = to.join(e.file_name());
        let done = if e.file_type()?.is_dir() { bring_all(&e.path(), &at, patience) } else { patience.with(|| bring(&e.path(), &at)) };
        first = first.and(done);
    }
    first
}

/// Removes what is below `dir`, and `dir`, as far as other programs let go of it. No link is followed.
fn clear(dir: &Path) {
    for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
        if e.file_type().is_ok_and(|t| t.is_dir()) {
            clear(&e.path());
        } else if std::fs::remove_file(e.path()).is_err() {
            let _ = std::fs::remove_dir(e.path()); // Windows: a link to a folder
        }
    }
    let _ = std::fs::remove_dir(dir);
}

/// The left-overs that hold nothing any more go. Beside assets/cooked nothing may lie in a package's folder that is not
/// the package's ([`crate::mod_package::Content::complete`]): even an empty one, and the next cook or the next start of
/// the game unpacks the package again, without the cooked files that were just put back.
fn remove_emptied(dir: &Path) {
    let plain = |d: &Path| std::fs::symlink_metadata(d).is_ok_and(|m| m.is_dir());
    let patience = Patience::new(HELD_WAIT);
    for l in left_over(dir).into_iter().filter(|l| plain(l)) {
        for d in [l.join("cooked"), l].into_iter().filter(|d| plain(d)) {
            if std::fs::read_dir(&d).is_ok_and(|mut r| r.next().is_none()) {
                let _ = patience.with(|| std::fs::remove_dir(&d));
            }
        }
    }
}

/// After a cook that ended well: every set-aside of the mod goes (by its name, inside its own assets folder; a link
/// among them is removed as a link, never followed).
fn remove_left_overs(dir: &Path) {
    let patience = Patience::new(HELD_WAIT);
    for l in left_over(dir) {
        match std::fs::symlink_metadata(&l) {
            Ok(m) if m.is_dir() => { let _ = patience.with(|| std::fs::remove_dir_all(&l)); }
            Ok(_) => { let _ = std::fs::remove_file(&l); }
            Err(_) => {}
        }
    }
}

/// A clean cook's start: `assets/cooked` moved aside (a link in its place is refused, never followed); the receipts of
/// this folder in the game and the mod's own files a cook may write are remembered. The receipts stay in the store:
/// after a stop here they still name the files the next run puts back.
fn set_aside(dir: &Path, game: Option<&Path>) -> Result<SetAside> {
    let assets = dir.join("assets");
    let cooked = assets.join("cooked");
    crate::engine_mods::refuse_symlink_path(dir, &cooked)?;
    // "not there" is remembered as absent (put back as absent); a file that is there and cannot be read stops the cook
    // before anything moved
    let mut receipts = Vec::new();
    for (f, _) in game.map(|g| receipts_of(g, dir)).unwrap_or_default() {
        if let Some(b) = read_own(&f)? {
            let at = std::fs::symlink_metadata(&f).and_then(|m| m.modified()).ok();
            receipts.push((f, b, at));
        }
    }
    let own = own_files(dir).map_err(crate::util::io_at(&dir.join("blocks"), "listing"))?
        .into_iter().map(|f| read_own(&f).map(|b| (f, b))).collect::<Result<Vec<_>>>()?;
    // named after the folder's lock, which this run holds: what a killed cook of this folder left goes. One that cannot
    // be made (a full disk) stops no cook: what its tools write then stays after a failure, and is named
    let name = format!(".kiln-cook-replaced-{}-", crate::state::cook_folder_lock_path(dir).file_stem().unwrap_or_default().to_string_lossy());
    for e in std::fs::read_dir(std::env::temp_dir()).into_iter().flatten().flatten().filter(|e| e.file_name().to_string_lossy().starts_with(&name)) {
        let _ = std::fs::remove_dir_all(e.path());
    }
    let replaced = std::env::temp_dir().join(format!("{name}{}", crate::hash::hex(&crate::util::random_bytes::<6>()?)));
    let _replaced = crate::library::TempDir::create_new(replaced.clone()).ok();
    let prev = match std::fs::symlink_metadata(&cooked) {
        Ok(m) if m.is_dir() => {
            let hex: String = crate::util::random_bytes::<6>()?.iter().map(|b| format!("{b:02x}")).collect();
            let to = assets.join(format!("{PREV_PREFIX}{hex}"));
            std::fs::create_dir(&to).map_err(crate::util::io_at(&to, "creating"))?;
            if let Err(e) = Patience::new(HELD_WAIT).with(|| std::fs::rename(&cooked, to.join("cooked"))) {
                let _ = std::fs::remove_dir(&to);
                return Err(crate::util::io_at(&cooked, "setting aside")(e));
            }
            Some(to)
        }
        Ok(_) => {
            std::fs::remove_file(&cooked).map_err(crate::util::io_at(&cooked, "removing"))?;
            None
        }
        Err(_) => None,
    };
    Ok(SetAside { package: false, prev, receipts, own, replaced, _replaced })
}

impl SetAside {
    /// The cook ended well: the receipts it did not write again (their bytes and their write time are as they were) name
    /// files it did not make, and go. Its set-aside goes with the others ([`remove_left_overs`]).
    fn drop_stale_receipts(&self, dir: &Path, game: Option<&Path>) {
        let Some(game) = game else { return };
        for (file, _) in receipts_of(game, dir) {
            let at = std::fs::symlink_metadata(&file).and_then(|m| m.modified()).ok();
            if self.receipts.iter().any(|(f, b, t)| *f == file && t.is_some() && *t == at && crate::quick::read_in_memory(&file).ok().as_deref() == Some(b.as_slice())) {
                let _ = std::fs::remove_file(&file);
            }
        }
    }

    /// What the tools noted. Nothing when that cannot be read: no write is known to be theirs then.
    fn notes(&self) -> String {
        std::fs::read_to_string(self.replaced.join("writes")).unwrap_or_default()
    }

    /// The content of that SHA-256 as the tools kept it.
    fn kept(&self, sha: &str) -> Result<Vec<u8>> {
        let copy = self.replaced.join(sha);
        let bytes = crate::quick::read_in_memory(&copy)?;
        if content_note(Some(&bytes)) != sha {
            return Err(Error::new(ErrorCode::Io, format!("{}: damaged", copy.display())));
        }
        Ok(bytes)
    }

    /// Takes this cook's own writes out of `file`, one of the mod's own: what its tools replaced there comes back, the
    /// author's version when they wrote over something saved meanwhile. A file that holds anything but what they wrote
    /// was saved, made or deleted by someone else since, and stays.
    fn undo(&self, dir: &Path, notes: &str, file: &Path, patience: &Patience) -> Result<()> {
        let held = contents_of(notes, file);
        let Some(old) = held.first() else { return Ok(()) };
        let now = content_note(read_own(file)?.as_deref());
        if now == *old || !held.contains(&now.as_str()) {
            return Ok(());
        }
        crate::engine_mods::refuse_symlink_path(dir, file)?;
        if *old == "-" {
            return patience.with(|| std::fs::remove_file(file)).map_err(crate::util::io_at(file, "removing"));
        }
        let bytes = self.kept(old)?;
        let perms = if self.package {
            let mut p = std::fs::metadata(self.replaced.join(old))?.permissions();
            p.set_readonly(true);
            Some(p)
        } else { None };
        patience.with(|| crate::util::write_atomic_reader_exclusive(file, bytes.as_slice(), perms.clone())).map_err(|e| {
            // this run's folder goes: the one copy left gets a place of its own, which no cook clears
            let saved = self.replaced.with_file_name(format!("kiln-cook-saved-{}.json", &old[..16]));
            match crate::util::write_atomic_exclusive(&saved, &bytes) {
                Ok(()) => Error::new(e.code, format!("{}; what the cook replaced there is in {}", e.message, saved.display())),
                Err(_) => e,
            }
        })
    }

    fn before(&self, file: &Path) -> Option<&[u8]> {
        self.own.iter().find(|(f, _)| f == file).and_then(|(_, b)| b.as_deref())
    }

    /// After a failed cook's putting back: the mod's own files that are not as they were when it began.
    fn changed(&self, dir: &Path) -> Vec<PathBuf> {
        let mut files: Vec<PathBuf> = self.own.iter().map(|(f, _)| f.clone()).chain(own_files(dir).unwrap_or_default()).collect();
        files.sort();
        files.dedup();
        files.retain(|f| !read_own(f).is_ok_and(|now| now.as_deref() == self.before(f)));
        files
    }

    /// The cook did not end well: this run puts back what it set aside (the cooked files, the receipts) and takes its
    /// tools' own writes out of the mod's own files ([`SetAside::undo`]); what the failed cook made goes. Every part is
    /// tried, whatever became of the others: when the cooked folder cannot be put back (a sharing violation, a
    /// permission), the receipts and the mod's own files, which only this run holds, still go back, and the set-aside
    /// stays where it is. The cooked folder comes first because removing the failed cook's outputs frees the space the
    /// other writes may need (a cook that failed on a full disk). Nothing is written through a link: a temporary file
    /// gets a new name of its own, and a file of the mod that is reached through a link is left alone. Err is the first
    /// thing that went wrong.
    fn restore(&self, dir: &Path, game: Option<&Path>) -> Result<()> {
        let cooked = dir.join("assets").join("cooked");
        crate::engine_mods::refuse_symlink_path(dir, &cooked)?;
        let mut first: Option<Error> = None;
        let mut note = |r: Result<()>| {
            if let Err(e) = r && first.is_none() {
                first = Some(e);
            }
        };
        note(self.put_back_tree(&cooked));
        let patience = Patience::new(HELD_WAIT);
        if let Some(game) = game {
            // one that is as it was is not touched: no moment without it (a launcher killed here), no space needed
            let (same, others): (Vec<_>, Vec<_>) = self.receipts.iter().partition(|(f, b, _)| crate::quick::read_in_memory(f).is_ok_and(|now| now == *b));
            for (file, _) in receipts_of(game, dir).into_iter().filter(|(f, _)| !same.iter().any(|(s, ..)| s == f)) {
                let _ = patience.with(|| std::fs::remove_file(&file));
            }
            for (file, bytes, _) in others {
                note(patience.with(|| crate::util::write_atomic_exclusive(file, bytes)));
            }
        }
        match own_files(dir) {
            Ok(files) => {
                let notes = self.notes();
                for file in files {
                    note(self.undo(dir, &notes, &file, &patience));
                }
            }
            Err(e) => note(Err(crate::util::io_at(&dir.join("blocks"), "listing")(e))),
        }
        match first {
            Some(e) => Err(e),
            None => Ok(()),
        }
    }

    /// The cooked folder of before this cook becomes assets/cooked again; what the failed cook left there goes first.
    fn put_back_tree(&self, cooked: &Path) -> Result<()> {
        #[cfg(test)]
        if FAIL_RESTORE.with(|f| f.replace(false)) {
            return Err(Error::new(ErrorCode::Io, "injected: the set-aside could not be put back"));
        }
        // another program may have a file open, in either folder: waited for, and then every file goes back by itself, so
        // the one that is held is the only one that can be wrong (put_back_listed tries that one again)
        let patience = Patience::new(HELD_WAIT);
        let gone = patience.with(|| match std::fs::symlink_metadata(cooked) {
            Ok(m) if m.is_dir() => std::fs::remove_dir_all(cooked),
            Ok(_) => std::fs::remove_file(cooked),
            Err(_) => Ok(()),
        }).map_err(crate::util::io_at(cooked, "removing"));
        let Some(p) = &self.prev else { return gone };
        let before = p.join("cooked");
        let moved = gone.and_then(|()| patience.with(|| std::fs::rename(&before, cooked)).map_err(crate::util::io_at(cooked, "putting back")));
        if moved.is_err() && cfg!(windows) {
            clear(cooked);
            bring_all(&before, cooked, &Patience::new(HELD_WAIT / 2)).map_err(crate::util::io_at(cooked, "putting back"))?;
            clear(&before);
        } else {
            moved?;
        }
        remove_emptied(p.parent().and_then(Path::parent).unwrap_or(p)); // <mod>/assets/<the set-aside>
        Ok(())
    }
}

// ---------------------------------------------------------------------------------------------- receipts ----

/// A cook's receipt: `<game>/kiln/state/cook-receipts/<key>.json`, written by the cook tools after a cook that read
/// that game (tools/modelcook/cook/cookpaths.py `receipt`; one per mod folder, recipe and tool). It lists every file
/// the cook wrote into the mod's `assets/cooked`, by its path below the mod's `assets` folder, with its SHA-256.
/// kiln.assets of that game loads a cooked file only when a receipt lists its bytes; [`plan`] checks a cooked folder
/// against the receipts that name it.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Receipt {
    pub format: u32,
    pub tool: String,
    /// The mod folder, as the tool was given it.
    #[serde(rename = "mod")]
    pub folder: String,
    /// The recipe, relative to the mod folder.
    pub recipe: String,
    #[serde(default)]
    pub at: String,
    /// The Kiln whose cook tools wrote this receipt (`KILN_COOK_VERSION`). None: written before this field was kept.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kiln: Option<String>,
    /// Fingerprint of the cook tools' sources (`KILN_COOK_TOOL_ID`). None: written before this field was kept.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tool_id: Option<String>,
    /// `cooked/<file>` -> SHA-256 (hex).
    #[serde(default)]
    pub files: BTreeMap<String, String>,
}

/// The receipts folder of a game.
pub fn receipts_dir(game_dir: &Path) -> PathBuf {
    game_dir.join("kiln").join("state").join("cook-receipts")
}

fn same_folder(a: &Path, b: &Path) -> bool {
    a == b || std::fs::canonicalize(a).is_ok_and(|a| std::fs::canonicalize(b).is_ok_and(|b| a == b))
}

/// The receipts in `game_dir` of the cooks of `folder`, each with its file.
pub fn receipts_of(game_dir: &Path, folder: &Path) -> Vec<(PathBuf, Receipt)> {
    // a store that is a link (or under one, from the game's folder down) is no store: kiln.assets refuses it too
    if crate::engine_mods::refuse_symlink_path(game_dir, &receipts_dir(game_dir)).is_err() {
        return Vec::new();
    }
    let mut out: Vec<(PathBuf, Receipt)> = std::fs::read_dir(receipts_dir(game_dir)).into_iter().flatten().flatten()
        .map(|e| e.path())
        .filter(|p| p.extension().is_some_and(|x| x == "json") && std::fs::symlink_metadata(p).is_ok_and(|m| m.is_file() && m.len() < 4 << 20))
        .filter_map(|p| crate::util::read_json::<Receipt>(&p).ok().flatten().filter(|r| r.format == 1).map(|r| (p, r)))
        // A cook made by the server itself under Wine names this same folder through Z:.
        .filter(|(_, r)| same_folder(Path::new(&r.folder), folder)
            || crate::winpath::z_to_unix(&r.folder).is_some_and(|p| same_folder(&p, folder)))
        .collect();
    out.sort_by(|a, b| a.0.cmp(&b.0));
    out
}

/// What the receipts of `folder` in `game_dir` say of its cooked files now: (how many files they list, whether every
/// one of them is there with the bytes the cook made). A listed path that leaves the folder counts as changed.
pub fn check_receipts(game_dir: &Path, folder: &Path) -> (usize, bool) {
    check_receipts_until(game_dir, folder, crate::mod_package::fast_read::play_workers(), &|| false).unwrap_or((0, false))
}

/// [`check_receipts`], hashing cooked files across up to `workers` threads and asking `stop` between pieces.
/// Returns `None` if `stop()` fired.
pub(crate) fn check_receipts_until(game_dir: &Path, folder: &Path, workers: usize, stop: &dyn Fn() -> bool) -> Option<(usize, bool)> {
    let receipts = receipts_of(game_dir, folder);
    let listed: usize = receipts.iter().map(|(_, r)| r.files.len()).sum();
    if listed == 0 {
        return Some((0, true));
    }
    let mut checked_dirs = std::collections::HashSet::<PathBuf>::new();
    let mut to_hash: Vec<(PathBuf, &str, Option<u64>, u64)> = Vec::with_capacity(listed);
    for (_, r) in &receipts {
        for (rel, want) in &r.files {
            if (to_hash.len() & 255) == 0 && stop() {
                return None;
            }
            if !safe_listed(rel) {
                return Some((listed, false));
            }
            let file = folder.join("assets").join(rel);
            if let Some(parent) = file.parent()
                && !checked_dirs.contains(parent)
            {
                if crate::engine_mods::refuse_symlink_path(folder, parent).is_err() {
                    return Some((listed, false));
                }
                checked_dirs.insert(parent.to_path_buf());
            }
            let Ok(meta) = std::fs::symlink_metadata(&file) else { return Some((listed, false)) };
            if crate::util::is_link_path(&file, &meta) || !meta.is_file() {
                return Some((listed, false));
            }
            to_hash.push((file, want.as_str(), None, meta.len()));
        }
    }
    crate::mod_package::fast_read::verify_files_sha256(&to_hash, workers, stop).map(|intact| (listed, intact))
}

/// Whether every file a receipt of `folder` lists is there with the bytes that cook made ([`check_receipts`]).
fn as_made(folder: &Path, receipt: &Receipt) -> bool {
    let mut verified = std::collections::HashMap::new();
    as_made_with(folder, receipt, &mut verified, crate::mod_package::fast_read::play_workers(), &|| false)
}

/// [`as_made`], reusing hashes already verified in this check pass and hashing remaining files in parallel.
fn as_made_with(
    folder: &Path,
    receipt: &Receipt,
    verified: &mut Verified,
    workers: usize,
    stop: &dyn Fn() -> bool,
) -> bool {
    let mut checked_dirs = std::collections::HashSet::<PathBuf>::new();
    let mut checks = FileChecks::default();
    let assets = folder.join("assets");
    for (rel, want) in &receipt.files {
        if !safe_listed(rel) {
            return false;
        }
        let mut file = assets.clone();
        for seg in rel.split('/') {
            file.push(seg);
        }
        if let Some(parent) = file.parent()
            && !checked_dirs.contains(parent)
        {
            if crate::engine_mods::refuse_symlink_path(folder, parent).is_err() {
                return false;
            }
            checked_dirs.insert(parent.to_path_buf());
        }
        if !checks.add(verified, file, want) {
            return false;
        }
    }
    checks.verify(verified, workers, stop)
}

/// Whether a file a receipt lists stays in the mod's `assets/cooked`.
fn safe_listed(rel: &str) -> bool {
    !rel.is_empty() && !rel.starts_with('/') && !rel.contains('\\')
        && rel.split('/').all(|p| !p.is_empty() && p != "." && p != "..") && rel.split('/').next() == Some("cooked")
}

fn is_as_made(folder: &Path, rel: &str, want: &str) -> bool {
    let file = folder.join("assets").join(rel);
    safe_listed(rel) && crate::engine_mods::refuse_symlink_path(folder, &file).is_ok()
        && crate::hash::sha256_file(&file).is_ok_and(|(have, _)| have.eq_ignore_ascii_case(want))
}

// ------------------------------------------------------------------------------------- what needs a cook ----

/// `<game>/kiln/state/cooked.json`: what was cooked for this game, by mod id. Written by the launcher after each
/// mod's cook; [`needs_cook`] reads it. It is about one game folder: a server and a client each have their own.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CookedState {
    pub format: u32,
    #[serde(default)]
    pub mods: BTreeMap<String, CookedMod>,
}

/// The last cook of one mod for one game.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CookedMod {
    /// The mod's identity then (`hash::mod_identity`: its files without its cook outputs).
    pub identity: String,
    /// The game's build then ([`game_build`]).
    pub game_build: String,
    /// When (RFC 3339).
    pub at: String,
    pub ok: bool,
    /// The cook made files (its receipts in the game list some): a mod whose blocks need nothing cooked made none, and
    /// is not cooked again for having none.
    #[serde(default)]
    pub files: bool,
    /// A failed cook: the last lines the tools said.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
    /// The Kiln whose cook tools made this cook ([`CookTools::version`]: the launcher's own copy, whatever Kiln the game
    /// has). None: a record from before 0.2.0-dev.33.28, or tools that do not say.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kiln: Option<String>,
    /// Server starts suppress only a repeated failure of the same inputs. Keep this across writes by other cooks.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub retry_key: Option<String>,
}

/// The first Kiln whose launcher kept [`CookedMod::kiln`]: a record without it was made by older tools than this.
const KILN_KEPT_FROM: &str = "0.2.0-dev.33.28";

/// Whether the `kiln` range `range` asks for a newer Kiln than the tools of version `by` (None: a record from before the
/// version was kept, so tools older than [`KILN_KEPT_FROM`]), given the currently running tools' version `now` (None:
/// tools that do not report a version, which cannot improve on `by`). Read as the loader reads it (a plain range takes a
/// dev build as its release); a range that also takes an older Kiln asks for nothing newer. Never for a cook `now`'s own
/// tools made: they would make the same again for a mod that asks for more than they are.
fn asks_newer_kiln_than(range: &str, by: Option<&str>, now: Option<&str>) -> bool {
    let Some(now) = now else { return false };
    if by == Some(now) {
        return false;
    }
    let Ok(range) = VersionRange::try_parse(range) else { return false };
    match by.and_then(SemVersion::try_parse) {
        Some(by) => range.asks_newer_kiln(&by),
        None => SemVersion::try_parse(KILN_KEPT_FROM).is_some_and(|kept| !range.admits_kiln_before(&kept)),
    }
}

fn asks_newer_kiln(range: &str, by: Option<&str>) -> bool {
    asks_newer_kiln_than(range, by, Some(crate::version()))
}

/// Why a mod waits for an update of Kiln instead of being cooked: its manifest asks for a newer Kiln than the game has
/// (`has`: its install receipt). Cooked now it could come out wrong, and the game would not load it anyway.
pub(crate) fn waits_for_kiln(range: Option<&str>, has: Option<&SemVersion>) -> Option<String> {
    let (text, has) = (range?, has?);
    VersionRange::try_parse(text).ok()?.asks_newer_kiln(has)
        .then(|| format!("it needs Kiln {text} and this game has Kiln {has}: update Kiln first, then it is cooked"))
}

/// Why a mod is cooked before the game starts ([`needs_cook`]).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum CookReason {
    /// It was never cooked for this game: the mod was installed, or switched on for the first time.
    NotCooked,
    /// Its files changed since its last cook: the mod was updated.
    ModChanged,
    /// The game's build changed since its last cook: cooked files are made from the game's data.
    GameChanged,
    /// Its last cook failed.
    LastFailed,
    /// Its manifest asks for a newer Kiln than the one whose tools cooked it: they may not have known what it uses.
    NewerKiln,
    /// The files its last cook made are gone, or are not the bytes that cook made.
    FilesGone,
    /// The player asked ("Cook again").
    Asked,
}

impl CookReason {
    /// The reason in a sentence's place: "… because …".
    pub fn text(self) -> &'static str {
        match self {
            CookReason::NotCooked => "it was not cooked for this game yet",
            CookReason::ModChanged => "the mod changed since its last cook",
            CookReason::GameChanged => "the game was updated since its last cook",
            CookReason::LastFailed => "its last cook failed",
            CookReason::NewerKiln => "it needs a newer Kiln than the one it was cooked with",
            CookReason::FilesGone => "its cooked files are gone or were changed",
            CookReason::Asked => "you asked",
        }
    }
}

/// The one rule for "this mod needs a cook before the game starts". `last`: its record in [`CookedState`] (None: never
/// cooked for this game); `identity`: the mod's identity now; `game_build`: the game's build now ([`game_build`]);
/// `kiln`: the `kiln` range of its manifest's `dependencies` (None: it asks for none, and is never cooked again for one);
/// `files_intact`: every file its receipts in the game list is there with the bytes that cook made ([`check_receipts`],
/// whatever the record says); with no receipt, the last cook made nothing and no cooked file is in the folder ([`plan`]).
///
/// In this order: never cooked (installed, or switched on for the first time); the mod's files changed (updated); the
/// game's build changed; the last cook failed (tried again at every start: it stops nothing); it asks for a newer Kiln
/// than the one whose tools cooked it (not: Kiln was updated, which would cook every mod of every player again); the
/// files its last cook made are gone or changed. Else None: the tools are not even started.
pub fn needs_cook(last: Option<&CookedMod>, identity: &str, game_build: &str, kiln: Option<&str>, files_intact: bool) -> Option<CookReason> {
    let Some(last) = last else { return Some(CookReason::NotCooked) };
    if last.identity != identity {
        Some(CookReason::ModChanged)
    } else if last.game_build != game_build {
        Some(CookReason::GameChanged)
    } else if !last.ok {
        Some(CookReason::LastFailed)
    } else if kiln.is_some_and(|k| asks_newer_kiln(k, last.kiln.as_deref())) {
        Some(CookReason::NewerKiln)
    } else if !files_intact {
        Some(CookReason::FilesGone)
    } else {
        None
    }
}

/// A cook that left a block out ([`CookOptions::leave_out`], the tools' assets/cooked/left-out.json) is made again by another
/// Kiln, whose tools may manage what these did not: nothing else of such a mod would change, and its record says it cooked.
fn left_out_by_another_kiln(last: Option<&CookedMod>, folder: &Path, tools: &str, server: bool) -> Option<CookReason> {
    let by = last?.kiln.as_deref();
    if by == Some(tools) || !folder.join("assets/cooked/left-out.json").is_file() { return None; }
    // The host and the launcher may be on different releases. Only the newer one gets to
    // retry a skipped block, or they would replace one another's cook on every server start.
    if server && let (Some(by), Some(now)) = (by.and_then(SemVersion::try_parse), SemVersion::try_parse(tools))
        && by.compare(&now).is_ge() { return None; }
    Some(CookReason::LastFailed)
}

/// The first Kiln whose cook writes rows for a model's shapes into its cloth (tools/modelcook/cook/fabric.py `mesh_resource`).
const CLOTH_SHAPE_ROWS_FROM: &str = "0.2.0-dev.33.41";

/// A mod with a model that has both cloth and shapes, cooked by tools that did not write those rows, is cooked again by newer
/// ones: the game reads rows such a cloth does not have when it raises a shape. No other mod is. The 0.2 builds are told apart by their
/// version, 1.0 and later by what the side file says: a 1.0 test build from before the rows has a version above [`CLOTH_SHAPE_ROWS_FROM`].
fn cloth_without_shape_rows(last: Option<&CookedMod>, folder: &Path, tools: &str) -> Option<CookReason> {
    let from = SemVersion::try_parse(CLOTH_SHAPE_ROWS_FROM)?;
    let one = SemVersion::try_parse("1.0.0-0")?;
    let since = |v: &str| SemVersion::try_parse(v).filter(|v| v.compare(&from).is_ge());
    since(tools)?;
    let by_version = last?.kiln.as_deref().and_then(since).is_some_and(|v| v.compare(&one).is_lt());
    (!by_version && has_cloth_without_shape_rows(folder)).then_some(CookReason::NewerKiln)
}

/// Whether a side file the cook wrote beside a model (`<model>.model.json`) names both cloth and shapes, and no row for each shape
/// (`shapeRows`, tools/modelcook/cook/steps.py `_asked`).
fn has_cloth_without_shape_rows(folder: &Path) -> bool {
    fn walk(d: &Path, depth: u32) -> bool {
        depth < 16 && std::fs::read_dir(d).into_iter().flatten().flatten().any(|e| match e.file_type() {
            Ok(t) if t.is_dir() => walk(&e.path(), depth + 1),
            Ok(t) if t.is_file() && e.file_name().to_string_lossy().ends_with(".model.json") => crate::util::read_json::<serde_json::Value>(&e.path())
                .ok().flatten().is_some_and(|v| v["physics"]["cloth"].as_u64() > Some(0)
                    && v["morphs"].as_array().is_some_and(|m| !m.is_empty() && v["physics"]["shapeRows"].as_u64() != Some(m.len() as u64))),
            _ => false,
        })
    }
    walk(&folder.join("assets").join("cooked"), 0)
}

/// Whether a folder's `assets/cooked` holds any file (a link counts: it is not the cook's either).
fn has_cooked_files(folder: &Path) -> bool {
    fn walk(d: &Path, depth: u32) -> bool {
        depth < 16 && std::fs::read_dir(d).into_iter().flatten().flatten().any(|e| match e.file_type() {
            Ok(t) if t.is_dir() => walk(&e.path(), depth + 1),
            Ok(_) => true,
            Err(_) => false,
        })
    }
    walk(&folder.join("assets").join("cooked"), 0)
}

/// What tells one build of the game from the next, cheaply: Steam's build id when the install has one, else the size
/// and the write time of the game's data file (a game update replaces it). Never a hash of 20 GB.
pub fn game_build(install: &GameInstall) -> String {
    if let Some(id) = install.build_id.as_deref().filter(|id| !id.is_empty()) {
        return format!("steam:{id}");
    }
    let stem = install.exe.strip_suffix(".exe").unwrap_or(&install.exe);
    for file in [format!("{stem}.kfc"), install.exe.clone()] {
        if let Ok(m) = std::fs::metadata(install.path.join(&file)) {
            let at = m.modified().ok().and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok()).map_or(0, |d| d.as_secs());
            return format!("file:{file}:{}:{at}", m.len());
        }
    }
    "unknown".into()
}

fn state_file(game_dir: &Path) -> PathBuf {
    game_dir.join("kiln/state/cooked.json")
}

/// Serialises read-modify-write of `<game>/kiln/state/cooked.json` across worker threads in this process (other
/// processes are kept out by the game lock).
static STATE_LOCK: std::sync::LazyLock<std::sync::Mutex<()>> = std::sync::LazyLock::new(Default::default);

/// The record of a game (empty when there is none yet, or it cannot be read: everything is cooked again then).
pub fn read_state(game_dir: &Path) -> CookedState {
    crate::util::read_bytes_with_retry(&state_file(game_dir), Duration::from_millis(500))
        .ok()
        .flatten()
        .and_then(|bytes| serde_json::from_slice::<CookedState>(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes)).ok())
        .filter(|s| s.format == 1)
        .unwrap_or(CookedState { format: 1, mods: BTreeMap::new() })
}

fn write_state(game_dir: &Path, state: &CookedState) -> Result<()> {
    let file = state_file(game_dir);
    crate::engine_mods::refuse_symlink_path(game_dir, &file)?;
    if let Some(p) = file.parent() {
        std::fs::create_dir_all(p).map_err(crate::util::io_at(p, "creating"))?;
    }
    let mut text = serde_json::to_string_pretty(state)?;
    text.push('\n');
    crate::util::write_atomic_durable_exclusive_retry(&file, text.as_bytes(), Duration::from_millis(500))
}

/// Reads `<game>/kiln/state/cooked.json`, updates `id`'s entry, and writes it atomically under [`STATE_LOCK`] so two
/// mods finishing at once never lose a record.
pub(crate) fn record_mod(game_dir: &Path, id: String, entry: CookedMod) -> Result<()> {
    let _guard = STATE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut state = read_state(game_dir);
    state.mods.insert(id, entry);
    write_state(game_dir, &state)
}

/// A mod of the game's profile that has something to cook.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CookJob {
    pub id: String,
    /// The mod's name (its manifest's, else its id).
    pub name: String,
    /// The folder the game loads the mod from: where the cook writes `assets/cooked`. A `.kiln` package's is the folder
    /// Kiln.Host unpacks it into ([`crate::mod_package::CONTENT`]).
    pub folder: PathBuf,
    /// A `.kiln` package: the file the game's profile names (read only; unpacked into `folder` for the cook).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub package: Option<PathBuf>,
    pub identity: String,
    /// The `kiln` range its manifest asks for in `dependencies`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kiln: Option<String>,
    /// None: cooked for this build, nothing to do.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<CookReason>,
    /// Its last cook for this game, if any.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last: Option<CookedMod>,
}

/// The folder the mods of a game's profile keep their data in: the profile's own (`dataDir`), else `<game>/kiln/data`
/// (native/core/src/profile.cpp; Kiln.Host unpacks `.kiln` packages there).
pub(crate) fn data_dir(install: &GameInstall, file: Option<&crate::profile::ProfileFile>) -> Option<PathBuf> {
    match file.and_then(|f| f.data_dir.as_deref()).filter(|d| !d.is_empty()) {
        Some(d) => crate::launch::game_path(install, d),
        None => Some(install.path.join(crate::paths::game::DATA)),
    }
}

/// A `.kiln` package of `install` ([`crate::mod_package::is_package`]) with something to cook: what is in it, and the
/// folder Kiln.Host of that game unpacks it into (the cook's folder). Outer `None` means `stop()` canceled the read;
/// `Some(None)` means nothing to cook or ships `assets/cooked` itself.
fn cookable_package_until(
    install: &GameInstall,
    file: Option<&crate::profile::ProfileFile>,
    package: &Path,
    workers: usize,
    stop: &dyn Fn() -> bool,
) -> Option<Option<(crate::mod_package::Content, PathBuf)>> {
    // the names in its central directory first: a package with no recipe or blocks is not hashed (every Play asks)
    if !crate::mod_package::may_cook(package) {
        return Some(None);
    }
    #[cfg(feature = "zip")]
    let c = match crate::mod_package::content_stamped(package, workers, stop) {
        Ok((c, stamp)) => {
            if c.cookable() && !c.ships_cooked()
                && let Some(st) = stamp
            {
                crate::mod_package::fast_read::handoff::put(package, st, c.clone());
            }
            c
        }
        Err(e) if e.code == ErrorCode::Canceled || stop() => return None,
        Err(_) => return Some(None),
    };
    #[cfg(not(feature = "zip"))]
    let c = match crate::mod_package::content_until(package, workers, stop) {
        Ok(c) => c,
        Err(e) if e.code == ErrorCode::Canceled || stop() => return None,
        Err(_) => return Some(None),
    };
    if !c.cookable() || c.ships_cooked() {
        return Some(None);
    }
    let Some(data) = data_dir(install, file) else { return Some(None) };
    let folder = c.folder(&data);
    Some(Some((c, folder)))
}

/// The folder a `.kiln` package of `install` is cooked in (`kiln cook <package> --game <folder>`, a dedicated server's
/// `kiln/mods/<id>.kiln`): the one Kiln.Host of that game unpacks it into, unpacked now when it is not there as the
/// package holds it (the files a cook made there are kept). The package itself is only read.
pub fn package_folder(install: &GameInstall, package: &Path) -> Result<PathBuf> {
    let (c, folder) = package_content(install, package)?;
    c.unpack(package, &folder)?;
    Ok(folder)
}

/// Prepare a CLI cook of a package. Never unpack under the running game or over the author's
/// cooked files. A read-only check calls [`package_content`] instead.
pub fn unpack_for_cook(install: &GameInstall, package: &Path) -> Result<(crate::mod_package::Content, PathBuf)> {
    let stopped = || {
        if crate::proc::find_game(install)?.is_some() {
            return Err(Error::new(ErrorCode::GameRunning, format!(
                "the game in {} is running: stop it before cooking {}, a cook writes the folder it reads the package's files from",
                install.path.display(), package.display())));
        }
        Ok(())
    };
    #[cfg(feature = "zip")]
    {
        let file = crate::profile::read_game_profile(&install.path).ok().flatten();
        if let Some(data) = data_dir(install, file.as_ref())
            && let Some(pair) = crate::mod_package::first_cook(package, &data, &stopped)?
        {
            return Ok(pair);
        }
    }
    let (c, folder) = package_content(install, package)?;
    if !c.ships_cooked() {
        stopped()?;
        c.unpack(package, &folder)?;
    }
    Ok((c, folder))
}

/// What [`package_folder`] reads, without unpacking anything: the package's content and the folder Kiln.Host of that
/// game unpacks it into (`kiln cook --check` writes nothing; [`crate::mod_package::Content::complete`] says whether it
/// is there as the package holds it).
pub fn package_content(install: &GameInstall, package: &Path) -> Result<(crate::mod_package::Content, PathBuf)> {
    let file = crate::profile::read_game_profile(&install.path).ok().flatten();
    #[cfg(feature = "zip")]
    let c = planned_package_content(package, crate::mod_package::fast_read::play_workers(), &|| false)?.0;
    #[cfg(not(feature = "zip"))]
    let c = crate::mod_package::content(package)?;
    let folder = c.folder(&data_dir(install, file.as_ref()).ok_or_else(|| Error::not_found("the game's data folder is not on this machine"))?);
    Ok((c, folder))
}

/// After a cook of a package's folder: the cook changed the package's own files there (a manifest or material blocks
/// its author did not ship as a cook writes them). Kiln.Host would unpack the package again at the start, and the
/// cook's files with it: the folder is unpacked again now, and the sentence that says so comes back. A set-aside that
/// could not go yet (another program has a file of it open) is no such change: [`mend`] and the next cook see to it.
pub fn package_changed(package: &Path, folder: &Path) -> Option<String> {
    let workers = crate::mod_package::fast_read::play_workers();
    #[cfg(feature = "zip")]
    let c = match crate::mod_package::fast_read::handoff::get(package) {
        Some((c, st)) if crate::mod_package::same_package(package, &st) => c,
        _ => crate::mod_package::content_until(package, workers, &|| false).ok()?,
    };
    #[cfg(not(feature = "zip"))]
    let c = crate::mod_package::content(package).ok()?;
    package_changed_with(&c, package, folder, workers).0
}

/// Checks whether a cook altered `package`'s own files in `folder` using an already-read `Content` `c`:
/// (change warning, verified folder identity). Nothing stops it: a cook that ended must not be lost to a late Cancel.
/// When `holds` succeeds (or after a clean restore `unpack`), the folder's own files match `c` byte-for-byte,
/// so `c.identity` is returned directly without hashing the folder a second time.
fn package_changed_with(
    c: &crate::mod_package::Content,
    package: &Path,
    folder: &Path,
    workers: usize,
) -> (Option<String>, Option<String>) {
    if c.holds_until(folder, true, workers, &|| false).unwrap_or(false) {
        return (None, Some(c.identity.clone()));
    }
    let unpacked = c.unpack_until(package, folder, workers, &|| false);
    let restored_id = unpacked.is_ok().then(|| c.identity.clone());
    let again = unpacked.err().map(|e| format!(" (unpacking it again failed: {})", e.message)).unwrap_or_default();
    let msg = format!("kiln: the cook changed files of the package {} itself (its assets/assets.json, assets/cook.json or \
        blocks/*.materials.json, which its author ships as a cook writes them): a .kiln is read-only, so its folder was unpacked again{again}", package.display());
    (Some(msg), restored_id)
}

#[cfg(feature = "zip")]
fn planned_package_content(
    package: &Path,
    workers: usize,
    stop: &dyn Fn() -> bool,
) -> Result<(crate::mod_package::Content, Option<crate::mod_package::fast_read::handoff::Stamp>)> {
    if let Some((c, st)) = crate::mod_package::fast_read::handoff::get(package)
        && crate::mod_package::same_package(package, &st)
    {
        return Ok((c, Some(st)));
    }
    let (c, stamp) = crate::mod_package::content_stamped(package, workers, stop)?;
    if let Some(st) = stamp.as_ref() {
        crate::mod_package::fast_read::handoff::put(package, st.clone(), c.clone());
    }
    Ok((c, stamp))
}

/// Older `kiln cook --game` wrote receipts but no cooked.json. Adopt only a complete set of current reports
/// for this folder, made since the server data was installed. A receipt alone cannot tell us a source changed.
/// The regular planner still verifies the receipt hashes and the package folder before accepting this record.
fn hand_cook(install: &GameInstall, folder: &Path, identity: &str, build: &str, workers: usize, stop: &dyn Fn() -> bool) -> Option<CookedMod> {
    let receipts = receipts_of(&install.path, folder);
    if receipts.is_empty() { return None; }
    let archive = install.path.join("enshrouded_server.kfc");
    let game_at = std::fs::metadata(if archive.is_file() { archive } else { install.path.join(&install.exe) }).ok()?.modified().ok()?;
    let mut verified = Verified::new();
    let recipes = recipes(folder);
    if recipes.is_empty() { return None; }
    for recipe in recipes {
        let rel = recipe.strip_prefix(folder).ok()?.to_str()?.replace('\\', "/");
        let doc = read_jsonc(&recipe)?;
        let tool = doc["tool"].as_str().unwrap_or("modelcook");
        let ActiveReports::Current(reports) = recipe_reports_verified(folder, &recipe, tool, &mut verified, workers, stop)
            else { return None };
        if reports.is_empty() { return None; }
        for report in &reports {
            let (path, receipt) = receipts.iter().find(|(_, r)| r.recipe == rel && r.tool == report.tool)?;
            if std::fs::metadata(path).ok()?.modified().ok()? < game_at || receipt.files.is_empty() { return None; }
        }
        // A dispatched tool whose report was lost, or whose sources changed, is due even if the top tool is current.
        if receipts.iter().any(|(_, r)| r.recipe == rel && r.tool != "npc-bodies" && r.tool != "modelcook.looks"
            && !reports.iter().any(|a| a.tool == r.tool)) { return None; }
    }
    let last = receipts.iter().map(|(_, r)| r).max_by_key(|r| &r.at)?;
    Some(CookedMod { identity: identity.to_owned(), game_build: build.to_owned(), at: last.at.clone(),
        ok: true, files: true, error: None, kiln: last.kiln.clone(), retry_key: None })
}

/// `kiln cook --game <server>` just made every recipe successfully (including a manual retry after a
/// failure). Keep the same record as an automatic cook. A check or a partial cook must not claim a new build.
pub fn record_server_cook(install: &GameInstall, folder: &Path, kiln: Option<String>) -> Result<()> {
    let m = crate::manifest::read_kiln(folder)?;
    let (listed, intact) = check_receipts(&install.path, folder);
    if !intact || (listed == 0 && has_cooked_files(folder)) { return Ok(()); }
    record_mod(&install.path, m.id, CookedMod { identity: crate::hash::mod_identity(folder)?, game_build: game_build(install),
        at: crate::util::now_rfc3339(), ok: true, files: listed > 0, error: None, kiln, retry_key: None })
}

/// The enabled Kiln mods of the profile the game uses that have something to cook, each with whether it needs a cook
/// now ([`needs_cook`]) and its last cook. The folders are the ones the game's `kiln/profile.json` names (the Library
/// entry, or its copy in the game where the game cannot read the Library; for a `.kiln` package the folder its host
/// unpacks it into), so the game finds what the cook makes, and each folder's cooked files are checked against their
/// receipts. A mod whose folder is not there (not activated yet) is left out. Nothing is written.
pub fn plan(install: &GameInstall) -> Result<Vec<CookJob>> {
    let Some(file) = crate::profile::read_game_profile(&install.path)? else { return Ok(Vec::new()) };
    Ok(profile_jobs(install, &file, &read_state(&install.path), &game_build(install), false,
        crate::mod_package::fast_read::play_workers(), &|| false).unwrap_or_default())
}

/// [`plan`] that `stop()` ends between two mods or pieces (it hashes every file of each): None then.
pub(crate) fn plan_until(install: &GameInstall, stop: &dyn Fn() -> bool) -> Result<Option<Vec<CookJob>>> {
    let Some(file) = crate::profile::read_game_profile(&install.path)? else { return Ok(Some(Vec::new())) };
    Ok(profile_jobs(install, &file, &read_state(&install.path), &game_build(install), false,
        crate::mod_package::fast_read::background_workers(), stop))
}

/// The Kiln the game has, as its install receipt names it (None: no receipt, or one that cannot be read).
pub(crate) fn installed_kiln(install: &GameInstall) -> Option<SemVersion> {
    crate::install::read_receipt(&install.path).ok().flatten().and_then(|r| SemVersion::try_parse(&r.runtime.version))
}

/// Doctor and reports only need the affected ids. Never forward tool output or inspect healthy mods' receipts here. A mod
/// that waits for an update of Kiln ([`waits_for_kiln`]) is none of them: "Cook again" does nothing for it.
pub(crate) fn failed_mods(install: &GameInstall, file: &crate::profile::ProfileFile) -> Vec<String> {
    let path = state_file(&install.path);
    if crate::engine_mods::refuse_symlink_path(&install.path, &path).is_err()
        || !std::fs::metadata(&path).is_ok_and(|m| m.is_file() && m.len() <= 4 * 1024 * 1024) {
        return Vec::new();
    }
    let state = read_state(&install.path);
    let build = game_build(install);
    if !state.mods.values().any(|last| !last.ok && last.game_build == build) {
        return Vec::new();
    }
    let installed = installed_kiln(install);
    profile_jobs(install, file, &state, &build, true, crate::mod_package::fast_read::play_workers(), &|| false).unwrap_or_default().into_iter()
        .filter(|job| job.reason == Some(CookReason::LastFailed) && crate::manifest::is_mod_id(&job.id))
        .filter(|job| waits_for_kiln(job.kiln.as_deref(), installed.as_ref()).is_none())
        .map(|job| job.id.trim_end().to_owned()).collect()
}

/// None: `stop()` said stop (asked before each mod and between pieces).
fn profile_jobs(install: &GameInstall, file: &crate::profile::ProfileFile, state: &CookedState, build: &str, failures_only: bool,
                workers: usize, stop: &dyn Fn() -> bool) -> Option<Vec<CookJob>> {
    let folders = crate::launch::kiln_folders(install, file).into_iter().map(|(m, p)| (m.id.clone(), p));
    jobs_for(install, Some(file), folders, state, build, failures_only, workers, stop)
}

/// Both Play and server startup use the same package, identity and receipt checks. Only discovery differs.
#[allow(clippy::too_many_arguments)]
pub(crate) fn jobs_for(install: &GameInstall, file: Option<&crate::profile::ProfileFile>,
                       folders: impl IntoIterator<Item = (String, PathBuf)>, state: &CookedState, build: &str,
                       failures_only: bool, workers: usize, stop: &dyn Fn() -> bool) -> Option<Vec<CookJob>> {
    let mut jobs = Vec::new();
    for (id, folder) in folders {
        if stop() {
            return None;
        }
        if failures_only && !state.mods.get(&id).is_some_and(|last| !last.ok && last.game_build == build) {
            continue;
        }
        let (folder, identity, name, kiln, package) = if folder.is_file() && crate::mod_package::is_package(&folder) {
            let Some((c, content)) = cookable_package_until(install, file, &folder, workers, stop)? else { continue };
            (content, c.identity.clone(), Some(c.name.clone()), c.kiln.clone(), Some((folder, c)))
        } else {
            if !folder.join(crate::hash::MOD_MANIFEST).is_file() || !has_recipe(&folder) {
                continue;
            }
            let identity = match crate::hash::mod_identity_until(&folder, workers, stop) {
                Ok(id) => id,
                Err(e) if e.code == ErrorCode::Canceled || stop() => return None,
                Err(_) => continue,
            };
            let manifest = crate::manifest::read_kiln(&folder).ok();
            let kiln = manifest.as_ref().and_then(|m| m.kiln_range()).map(str::to_owned);
            (folder, identity, manifest.map(|m| m.name), kiln, None)
        };
        let name = name.filter(|n| !n.trim().is_empty()).unwrap_or_else(|| id.clone());
        let last = state.mods.get(&id).cloned().or_else(|| {
            if install.kind != crate::game::GameKind::Server { return None; }
            hand_cook(install, &folder, &identity, build, workers, stop)
        });
        // only read when the rule gets that far (the files of a mod that is due anyway are not hashed): a last cook that
        // made files is intact while its receipts list files and every one of them is there as it was made
        let intact = match &last {
            Some(l) if l.ok && l.identity == identity && l.game_build == build => {
                // what the receipts list must be there as made, whatever the record says; with no receipt, the record
                // must say the cook made nothing, and no cooked file may be there (none would load where the rule is on)
                let (listed, as_made) = check_receipts_until(&install.path, &folder, workers, stop)?;
                let receipts_ok = if listed > 0 { as_made } else { !l.files && !has_cooked_files(&folder) };
                // a package's folder that is not as its host unpacks it is unpacked again at the start, its cooked files gone
                if !receipts_ok {
                    false
                } else {
                    match &package {
                        Some((_, c)) => c.holds_until(&folder, false, workers, stop)?,
                        None => true,
                    }
                }
            }
            _ => true,
        };
        let reason = needs_cook(last.as_ref(), &identity, build, kiln.as_deref(), intact)
            .or_else(|| left_out_by_another_kiln(last.as_ref(), &folder, crate::version(), install.kind == crate::game::GameKind::Server))
            .or_else(|| cloth_without_shape_rows(last.as_ref(), &folder, crate::version()));
        jobs.push(CookJob { id, name, folder, package: package.map(|(p, _)| p), identity, kiln, reason, last });
    }
    Some(jobs)
}

impl CookJob {
    /// Whether the mod is still there (a player may delete its folder by hand while it is cooked).
    pub(crate) fn there(&self) -> bool {
        self.package.clone().unwrap_or_else(|| self.folder.join(crate::hash::MOD_MANIFEST)).is_file()
    }
}

/// Puts the cooked files back that a cook which was killed (the launcher crashed, the power went) left set aside in
/// `job`'s folder, when `assets/cooked` is missing or half made (as the receipts in `game` say): for a mod that may not
/// be cooked soon. Nothing while a cook of the folder runs, or while it is `in_use` (another game that loads it runs).
pub(crate) fn mend(game: &Path, job: &CookJob, in_use: &dyn Fn() -> bool) {
    if left_over(&job.folder).is_empty() || in_use() {
        return;
    }
    if let Ok(_held) = crate::state::lock_cook_folder(&job.folder, Duration::ZERO, &|| false, "a cook of it runs") {
        let _ = put_back_cooked(&job.folder);
        let _ = put_back_listed(&job.folder, game);
        remove_emptied(&job.folder);
    }
}

/// After a cook of a mod whose folder was deleted meanwhile: the empty folders its tool made there again go (never one
/// that holds anything).
pub(crate) fn clear_stub(job: &CookJob) {
    if job.package.is_none() && !job.there() {
        let assets = job.folder.join("assets");
        let _ = std::fs::remove_dir(assets.join("cooked"));
        if std::fs::remove_dir(&assets).is_ok() {
            let _ = std::fs::remove_dir(&job.folder);
        }
    }
}

/// How one mod's cook ended ([`cook_mods`]).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModCook {
    pub id: String,
    pub name: String,
    pub reason: CookReason,
    pub ok: bool,
    /// Not cooked: why, in the tools' own words (their last lines), or the one sentence that says why no tool ran.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

/// What [`cook_mods`] did. A failed mod never stops the others, and never the start of the game.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CookRun {
    pub mods: Vec<ModCook>,
    /// The active profile written again before the cook ([`cook_due`]: it changed since its activation), for the
    /// notices an activation brings. None: it was as it should be.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub activation: Option<crate::profile::Activation>,
}

impl CookRun {
    pub fn failed(&self) -> impl Iterator<Item = &ModCook> {
        self.mods.iter().filter(|m| !m.ok)
    }
}

/// A line that only counts what a tool makes: `modelcook: model 41 of 228`, `animcook: clip 120 of 449`.
fn only_counts(line: &str) -> bool {
    let number = |s: &str| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit());
    line.split_once(": ").is_some_and(|(_, rest)| {
        matches!(rest.split(' ').collect::<Vec<_>>()[..], ["model" | "clip", n, "of", all] if number(n) && number(all))
    })
}

/// The end of what the tools said, as a player reads it: the last lines, without the lines that only count models or clips.
pub fn error_text(text: &str, why: &str) -> String {
    let lines: Vec<&str> = text.lines().map(str::trim_end).filter(|l| !l.trim().is_empty() && !only_counts(l)).collect();
    let tail: Vec<&str> = lines.iter().rev().take(12).rev().copied().collect();
    if tail.is_empty() { why.to_string() } else { tail.join("\n") }
}

/// Cooks the jobs that have a reason, one after the other, and records each in the game's [`CookedState`]. `cook` runs
/// one mod's cook (the launcher: [`cook_folder_watched`] with the tools it located; tests: anything) and returns
/// whether it ended well and what the tools said; the record names this build's Kiln as the tools'. `tools`: Err when
/// no tool can run (no Python, no zstd): every mod is then reported as not cooked with that one sentence, and nothing
/// else happens. `on_event(index, total, job, line)`
/// gets the start of each mod (`line` None) and every line its tools print. When `stop()` says stop, the mod being
/// cooked is recorded as not cooked and no other starts: Err(`Canceled`).
pub fn cook_mods(install: &GameInstall, jobs: &[CookJob], tools: std::result::Result<(), String>,
                 cook: &mut dyn FnMut(&CookJob, &mut dyn FnMut(&str)) -> (bool, String),
                 on_event: &mut dyn FnMut(usize, usize, &CookJob, Option<&str>), stop: &dyn Fn() -> bool) -> Result<CookRun> {
    cook_mods_unless(install, jobs, tools.map(|()| Some(crate::version().to_owned())), &|_| None, cook, on_event, stop, false)
}

/// [`cook_mods`] with the version of the tools that cook (`tools` Ok; None: they do not say). A mod that asks for a
/// newer Kiln than the game has is not cooked ([`waits_for_kiln`]); of each other package job it first asks
/// `refuse(job)` (a 32.25 review leftover): Some(why) leaves the mod as it is, not even unpacked, and records it as not
/// cooked with that sentence. The launcher asks whether another game that shares the package's data folder runs
/// ([`used_elsewhere`]) there: unpacking a package whose folder is not complete replaces that folder under the other
/// game. `gave_way` (a background cook, [`crate::cook_ahead`]): a cook that `stop()` ended, that `refuse` refuses now, or
/// whose mod was deleted meanwhile is not a failed cook, so its mod's record stays what it was (`Canceled`).
/// Cooks one due mod and writes its record into `<game>/kiln/state/cooked.json` under [`STATE_LOCK`]. Shared by
/// serial [`cook_mods_unless`] and parallel [`crate::cook_pool`].
#[allow(clippy::too_many_arguments)]
pub(crate) fn cook_one_mod(
    install: &GameInstall,
    job: &CookJob,
    build: &str,
    installed: Option<&SemVersion>,
    tools: std::result::Result<Option<&str>, &str>,
    refuse: &dyn Fn(&CookJob) -> Option<String>,
    cook: &mut dyn FnMut(&CookJob, &mut dyn FnMut(&str)) -> (bool, String),
    on_line: &mut dyn FnMut(&str),
    stop: &dyn Fn() -> bool,
    gave_way: bool,
) -> Result<ModCook> {
    if stop() {
        return Err(Error::new(ErrorCode::Canceled, "the cook was stopped"));
    }
    let reason = job.reason.unwrap_or(CookReason::Asked);
    // asked before the package is unpacked: only a package, and only when a tool can run at all
    let refused = if tools.is_ok() {
        waits_for_kiln(job.kiln.as_deref(), installed).or_else(|| job.package.is_some().then(|| refuse(job)).flatten())
    } else {
        None
    };
    let workers = if gave_way {
        crate::mod_package::fast_read::background_workers()
    } else {
        crate::mod_package::fast_read::play_workers()
    };
    let (ok, error, verified_identity) = match tools {
        Err(why) => (false, Some(why.to_owned()), None),
        Ok(_) if refused.is_some() => {
            let why = refused.clone().unwrap_or_default();
            on_line(&format!("kiln: {why}"));
            (false, Some(why), None)
        }
        // a package is cooked in the folder its host unpacks it into: unpacked first when it is not there as the
        // package holds it (what a cook made there stays), and checked after the cook (package_changed)
        Ok(_) => {
            #[cfg(feature = "zip")]
            let pkg_state = match job.package.as_deref() {
                Some(p) => match planned_package_content(p, workers, stop).and_then(|(c, st)| {
                    c.unpack_until(p, &job.folder, workers, stop)?;
                    Ok((c, st))
                }) {
                    Ok(v) => Ok(Some(v)),
                    Err(e) => Err(e),
                },
                None => Ok(None),
            };
            #[cfg(not(feature = "zip"))]
            let pkg_state: Result<Option<(crate::mod_package::Content, Option<()>)>> = match job.package.as_deref() {
                Some(p) => crate::mod_package::content_until(p, workers, stop)
                    .and_then(|c| c.unpack_until(p, &job.folder, workers, stop).map(|()| Some((c, None)))),
                None => Ok(None),
            };
            match pkg_state {
                // no cook began, so there is none to record
                Err(e) if e.code == ErrorCode::Canceled => return Err(Error::new(ErrorCode::Canceled, "the cook was stopped")),
                Err(e) => (false, Some(format!("kiln: {} could not be unpacked for its cook: {}", job.folder.display(), e.message)), None),
                Ok(pkg) => {
                    let (mut ok, mut text) = cook(job, on_line);
                    let mut verified_id = None;
                    if let (Some(p), Some((c, st))) = (job.package.as_deref(), pkg) {
                        #[cfg(feature = "zip")]
                        let c_after = if st.as_ref().is_some_and(|st| crate::mod_package::same_package(p, st)) {
                            Some(c)
                        } else {
                            crate::mod_package::content_until(p, workers, &|| false).ok()
                        };
                        #[cfg(not(feature = "zip"))]
                        let c_after = { let _ = st; Some(c) };
                        if let Some(c_after) = c_after {
                            let (why, id) = package_changed_with(&c_after, p, &job.folder, workers);
                            verified_id = id;
                            if let Some(why) = why {
                                on_line(&why);
                                text.push_str(&format!("{why}\n"));
                                ok = false;
                            }
                        }
                    }
                    (ok, (!ok).then(|| error_text(&text, "the cook failed without a word")), verified_id)
                }
            }
        }
    };
    if !ok && gave_way && (stop() || refuse(job).is_some() || !job.there()) {
        return Err(Error::new(ErrorCode::Canceled, "the cook was stopped"));
    }
    // An interrupted cook was rolled back. In particular it must never count as a failed server recipe.
    if !ok && stop() && install.kind == crate::game::GameKind::Server {
        return Err(Error::new(ErrorCode::Canceled, "the cook was stopped"));
    }
    // The identity after the cook is the one before it: a cook writes only into assets/cooked. For a package whose
    // folder was just verified by `package_changed_with`, that single hash pass already proved the folder's own files
    // match `c.identity`. A folder mod (or a package whose verification/restore failed) is hashed here.
    let identity = match verified_identity {
        Some(id) => id,
        None => crate::hash::mod_identity_until(&job.folder, workers, &|| false).unwrap_or_else(|_| job.identity.clone()),
    };
    let files = receipts_of(&install.path, &job.folder).iter().any(|(_, r)| !r.files.is_empty());
    let kiln = tools.ok().flatten().map(str::to_owned);
    let retry_key = (!ok && install.kind == crate::game::GameKind::Server && refused.is_none() && tools.is_ok())
        .then(|| crate::server::autocook::retry_key(install));
    record_mod(&install.path, job.id.clone(), CookedMod { identity, game_build: build.to_owned(),
        at: crate::util::now_rfc3339(), ok, files, error: error.clone(), kiln, retry_key })?;
    if !ok && stop() {
        return Err(Error::new(ErrorCode::Canceled, "the cook was stopped"));
    }
    Ok(ModCook { id: job.id.clone(), name: job.name.clone(), reason, ok, error })
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn cook_mods_unless(install: &GameInstall, jobs: &[CookJob], tools: std::result::Result<Option<String>, String>,
                               refuse: &dyn Fn(&CookJob) -> Option<String>,
                               cook: &mut dyn FnMut(&CookJob, &mut dyn FnMut(&str)) -> (bool, String),
                               on_event: &mut dyn FnMut(usize, usize, &CookJob, Option<&str>), stop: &dyn Fn() -> bool, gave_way: bool)
                               -> Result<CookRun> {
    let installed = installed_kiln(install);
    let due: Vec<&CookJob> = jobs.iter().filter(|j| j.reason.is_some()).collect();
    let mut run = CookRun::default();
    if due.is_empty() {
        return Ok(run);
    }
    let build = game_build(install);
    let tools_ref = match &tools {
        Ok(v) => Ok(v.as_deref()),
        Err(e) => Err(e.as_str()),
    };
    for (i, job) in due.iter().enumerate() {
        if stop() {
            return Err(Error::new(ErrorCode::Canceled, "the cook was stopped"));
        }
        on_event(i, due.len(), job, None);
        let m = cook_one_mod(install, job, &build, installed.as_ref(), tools_ref, refuse, cook,
            &mut |line| on_event(i, due.len(), job, Some(line)), stop, gave_way)?;
        run.mods.push(m);
    }
    Ok(run)
}

/// The launcher's and the tests' way to say "cook this mod now" whatever the record says ("Cook again").
pub fn asked(mut job: CookJob) -> CookJob {
    job.reason = Some(CookReason::Asked);
    job
}

/// A cook is refused this long after a start of the game: Steam may still be starting it, and it reads the mods' files.
pub const AFTER_START: Duration = Duration::from_secs(120);

/// The launcher's cook, whole. Under the game's lock ([`crate::state::lock_game`]: no start of this game and no other
/// cook of it meanwhile; a start waits for the lock a moment, then says why it cannot start), refused while the game
/// runs or was just started ([`AFTER_START`]: Play's own cook comes before its start; Play goes on without it):
///
/// 1. the active profile is written again when it changed since its activation ([`crate::profile::refresh_active`]),
///    so the mods cooked are the ones the start then loads;
/// 2. the mods of the game's profile that need a cook ([`plan`]), or with `only` that one mod whatever its record says
///    ("Cook again"), are cooked one after the other from this game by the tools `locate` finds
///    ([`crate::cooktools::locate`]: the copy this build carries, unpacked once into its cache). Each from nothing
///    ([`CookOptions::clean`], every recipe: what made the mod due may be the game, which a recipe's own check does not
///    read), within [`Limits::LAUNCHER`];
/// 3. `stop()` (the task was canceled), or the game being started meanwhile, stops the tool that runs with what it
///    started, and no further mod is cooked (`Canceled`, `GameRunning`).
///
/// Nothing is located or started when nothing is due. When no tool can run (no Python, no zstd), every due mod is
/// reported as not cooked with the one sentence that says what to install. `on_event` as in [`cook_mods`].
/// Err: the game's profile or the record cannot be read or written; `only` names no mod of the profile with something
/// to cook (`not_found`). A mod's failed cook is never an Err.
pub fn cook_due(dirs: &crate::paths::DataDirs, install: &GameInstall, only: Option<&str>, locate: &crate::cooktools::Locate,
                on_event: &mut dyn FnMut(usize, usize, &CookJob, Option<&str>), stop: &dyn Fn() -> bool) -> Result<CookRun> {
    cook_due_after(dirs, install, only, &[], locate, on_event, stop)
}

/// Parallel-aware progress event emitted by [`cook_due_after_events`].
pub enum CookProgress<'a> {
    Start { index: usize, total: usize, active: usize, done: usize, failed: usize, job: &'a CookJob },
    Line { index: usize, total: usize, active: usize, done: usize, failed: usize, job: &'a CookJob, line: &'a str },
    End { index: usize, total: usize, active: usize, done: usize, failed: usize, job: &'a CookJob, ok: bool },
}

/// [`cook_due`] after a background cook Play joined ([`crate::cook_ahead::Ahead::join`]). `before`: what that one
/// cooked, each with the identity it was due with: a mod that failed there is not tried a second time at once (unless
/// it changed since), and all of them are part of the result.
#[allow(clippy::too_many_arguments)]
pub fn cook_due_after(dirs: &crate::paths::DataDirs, install: &GameInstall, only: Option<&str>, before: &[(ModCook, String)],
                      locate: &crate::cooktools::Locate, on_event: &mut dyn FnMut(usize, usize, &CookJob, Option<&str>),
                      stop: &dyn Fn() -> bool) -> Result<CookRun> {
    cook_due_after_events(dirs, install, only, before, locate, &mut |ev| match ev {
        CookProgress::Start { index, total, job, .. } => on_event(index, total, job, None),
        CookProgress::Line { index, total, job, line, .. } => on_event(index, total, job, Some(line)),
        CookProgress::End { .. } => {}
    }, stop)
}

/// [`cook_due_after`] delivering full parallel progress ([`CookProgress`]: active count, completed count, failed count,
/// and per-mod completion) so callers keep progress monotonic and free of multi-mod line flicker.
#[allow(clippy::too_many_arguments)]
pub fn cook_due_after_events(dirs: &crate::paths::DataDirs, install: &GameInstall, only: Option<&str>, before: &[(ModCook, String)],
                             locate: &crate::cooktools::Locate, on_event: &mut dyn FnMut(CookProgress<'_>),
                             stop: &dyn Fn() -> bool) -> Result<CookRun> {
    refuse_running(crate::proc::check_game(install)?.is_some())?;
    let _game = crate::state::lock_game(&install.path, Duration::from_secs(10), stop)?;
    refuse_running(crate::proc::check_game(install)?.is_some())?;
    // Play's cook too: a second launcher (or a second press) while Steam still starts the game would write its files
    if crate::launch::started_within(dirs, install, AFTER_START) {
        return Err(Error::new(ErrorCode::GameRunning, "The game was just started: a cook now would write the files it is reading. Cook again once it runs no more."));
    }
    let activation = crate::profile::refresh_active(dirs, install)?;
    let mut jobs = plan(install)?;
    if let Some(id) = only {
        jobs = jobs.into_iter().filter(|j| j.id == id).map(asked).collect();
        if jobs.is_empty() {
            return Err(Error::new(ErrorCode::NotFound, format!("{id} is not a mod of this game's profile with something to cook")));
        }
    }
    for j in jobs.iter().filter(|j| j.reason.is_some()) {
        mend(&install.path, j, &|| used_elsewhere(dirs, install, &j.folder).is_some());
    }
    jobs.retain(|j| !before.iter().any(|(m, identity)| !m.ok && m.id == j.id && *identity == j.identity));
    let earlier = |cooked: &[ModCook]| before.iter().map(|(m, _)| m).filter(|m| !cooked.iter().any(|c| c.id == m.id)).cloned().collect::<Vec<_>>();
    if jobs.iter().all(|j| j.reason.is_none()) {
        return Ok(CookRun { mods: earlier(&[]), activation });
    }
    let tools = crate::cooktools::locate(locate);
    let opts = CookOptions { game: Some(install.path.clone()), force: true, clean: true, limits: Limits::LAUNCHER, leave_out: true,
        ..CookOptions::default() };
    let mut run = match tools.as_ref() {
        Ok(t) => crate::cook_pool::cook_play_events(dirs, install, &jobs, t, &opts, on_event, stop)?,
        Err(e) => cook_mods_unless(install, &jobs, Err(e.message.clone()), &|_| None,
            &mut |_, _| (false, e.message.clone()),
            &mut |i, total, job, line| match line {
                None => on_event(CookProgress::Start { index: i, total, active: 1, done: i, failed: i, job }),
                Some(l) => on_event(CookProgress::Line { index: i, total, active: 1, done: i, failed: i, job, line: l }),
            }, stop, false)?,
    };
    let mut mods = earlier(&run.mods);
    mods.append(&mut run.mods);
    run.mods = mods;
    run.activation = activation;
    Ok(run)
}

/// One mod's cook by the launcher's tools: its folder cooked ([`cook_folder`]), `halt` ending it, and never a folder
/// another game loads while that game runs. -> whether it ended well, and what the tools said.
pub fn cook_job(dirs: &crate::paths::DataDirs, install: &GameInstall, tools: &CookTools, opts: &CookOptions, job: &CookJob,
                line: &mut dyn FnMut(&str), halt: &dyn Fn() -> bool) -> (bool, String) {
    // a Library entry another game loads too: never cooked while that game runs or starts
    if let Some(why) = used_elsewhere(dirs, install, &job.folder) {
        line(&format!("kiln: {why}"));
        return (false, why);
    }
    // asked again once the folder's lock is held: that game may have started while this cook waited for it
    let package = job.package.is_some() && install.kind == crate::game::GameKind::Server;
    match cook_folder_held(tools, &job.folder, opts, &mut |_, l| line(l), halt, package, &|| used_elsewhere(dirs, install, &job.folder)) {
        Ok(r) => (r.ok, r.text),
        Err(e) => (false, e.message),
    }
}

/// Another game this launcher knows that loads `folder` (its profile file names it, or the file of a start with
/// another profile for once: a Library entry two installs read in Z mode) and runs, or was started through Kiln in the
/// last [`AFTER_START`]: a cook of the folder would write the files it reads. -> the sentence that says so.
pub(crate) fn used_elsewhere(dirs: &crate::paths::DataDirs, install: &GameInstall, folder: &Path) -> Option<String> {
    for other in crate::game::known(dirs).ok()? {
        if other.id == install.id || same_folder(&other.path, &install.path) {
            continue;
        }
        // its profile file, and the file of a start for once when that is how Kiln started it last (a file left over
        // from an earlier start for once is read by no start)
        let once = crate::launch::last_launch(dirs, &other).ok().flatten().is_some_and(|l| l.mode == crate::launch::LaunchMode::Once);
        let loads = [Some(crate::paths::game::PROFILE), once.then_some(crate::paths::game::PROFILE_ONCE)].into_iter().flatten()
            .filter_map(|rel| crate::util::read_json::<crate::profile::ProfileFile>(&other.path.join(rel)).ok().flatten())
            .any(|file| file.format <= 1 && crate::launch::kiln_folders(&other, &file).iter().any(|(m, f)| same_folder(f, folder)
                // a package of that id unpacked in the same data folder (a profile's own, shared by both games)
                || (crate::mod_package::is_package(f) && folder.parent().zip(data_dir(&other, Some(&file)))
                    .is_some_and(|(cache, d)| same_folder(&d.join(&m.id).join(crate::mod_package::CONTENT), cache)))));
        if !loads {
            continue;
        }
        let running = crate::proc::check_game(&other).map_or_else(|e| crate::proc::table_unavailable(&e) || e.code == crate::ErrorCode::Canceled, |p| p.is_some());
        if running || crate::launch::started_within(dirs, &other, AFTER_START) {
            return Some(format!("the game in {} loads this mod's folder too and {}: it is cooked once that game runs no more",
                other.path.display(), if running { "is running" } else { "was just started" }));
        }
    }
    None
}

/// A refusal for a game that is running: its files are in use, and it has read the mods already.
pub fn refuse_running(running: bool) -> Result<()> {
    if running {
        return Err(Error::new(ErrorCode::GameRunning, "Close the game first: a cook writes the files the game is using."));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use sha2::Digest;

    fn last(identity: &str, build: &str, ok: bool) -> CookedMod {
        CookedMod { identity: identity.into(), game_build: build.into(), at: "2026-11-12T10:00:00Z".into(), ok, files: true, error: (!ok).then(|| "boom".into()), kiln: None, retry_key: None }
    }

    /// [`needs_cook`] of a mod whose manifest asks for no Kiln.
    fn needs(last: Option<&CookedMod>, identity: &str, build: &str, files_intact: bool) -> Option<CookReason> {
        needs_cook(last, identity, build, None, files_intact)
    }

    #[test]
    fn clean_cook_bounds_metadata_before_moving_cooked_files() {
        let t = crate::library::TempDir::new(&std::env::temp_dir(), "cook-large").unwrap();
        let assets = t.path().join("assets");
        std::fs::create_dir_all(assets.join("cooked")).unwrap();
        std::fs::write(assets.join("cooked/old.bin"), b"keep").unwrap();
        std::fs::File::create(assets.join("assets.json")).unwrap().set_len((512 << 20) + 1).unwrap();
        let Err(e) = set_aside(t.path(), None) else { panic!("read a manifest over 512 MiB into memory") };
        assert_eq!(e.code, crate::ErrorCode::Refused);
        assert_eq!(std::fs::read(assets.join("cooked/old.bin")).unwrap(), b"keep");
    }

    #[test]
    fn needs_cook_is_the_one_rule() {
        // installed, or switched on for the first time: no record for this game
        assert_eq!(needs(None, "kdh1:a", "steam:1", false), Some(CookReason::NotCooked));
        assert_eq!(needs(None, "kdh1:a", "steam:1", true), Some(CookReason::NotCooked), "cooked files nobody recorded are not trusted");
        // cooked for this mod and this game: nothing to do
        assert_eq!(needs(Some(&last("kdh1:a", "steam:1", true)), "kdh1:a", "steam:1", true), None);
        // updated: its files are others
        assert_eq!(needs(Some(&last("kdh1:a", "steam:1", true)), "kdh1:b", "steam:1", true), Some(CookReason::ModChanged));
        // the game was updated
        assert_eq!(needs(Some(&last("kdh1:a", "steam:1", true)), "kdh1:a", "steam:2", true), Some(CookReason::GameChanged));
        // both: the mod's change is named
        assert_eq!(needs(Some(&last("kdh1:a", "steam:1", true)), "kdh1:b", "steam:2", true), Some(CookReason::ModChanged));
        // the last cook failed: again at the next start
        assert_eq!(needs(Some(&last("kdh1:a", "steam:1", false)), "kdh1:a", "steam:1", true), Some(CookReason::LastFailed));
        // a file its last cook made is gone or changed (a copy made again, a folder cleaned by hand, a file swapped)
        assert_eq!(needs(Some(&last("kdh1:a", "steam:1", true)), "kdh1:a", "steam:1", false), Some(CookReason::FilesGone));
        // a mod whose cook had nothing to make (blocks without looks) made no file: plan calls it intact while no
        // cooked file is there, and it is not cooked again for that
        let nothing = CookedMod { files: false, ..last("kdh1:a", "steam:1", true) };
        assert_eq!(needs(Some(&nothing), "kdh1:a", "steam:1", true), None);
        assert_eq!(needs(Some(&nothing), "kdh1:a", "steam:1", false), Some(CookReason::FilesGone), "the record says nothing was made, the folder says otherwise");
    }

    /// The mod asks for a newer Kiln than the one whose tools cooked it: cooked again. A Kiln update alone never is.
    #[test]
    fn a_mod_is_cooked_again_when_it_asks_for_a_newer_kiln_than_cooked_it() {
        let by = |kiln: Option<&str>| CookedMod { kiln: kiln.map(str::to_owned), ..last("kdh1:a", "steam:1", true) };
        let due = |record: Option<&str>, floor: &str| needs_cook(Some(&by(record)), "kdh1:a", "steam:1", Some(floor), true);
        // a record from before the version was kept: made by tools older than 33.28
        for floor in [">=0.2.0-dev.33.28", ">= 0.2.0-dev.33.28", ">=0.2.0-dev.33.28 <0.3", ">=0.2.0-dev.34", ">=0.2.0-dev.33.28.local", ">=0.3"] {
            assert_eq!(due(None, floor), Some(CookReason::NewerKiln), "{floor}");
        }
        // one that those tools had what it asks for: no player cooks every mod again for this update
        for floor in [">=0.2.0-dev.33.27", ">=0.2.0-dev.33.25", ">=0.2.0-dev.30", ">=0.2.0-dev.33.27.local", ">=0.2", "^0.2", "<0.3", "*"] {
            assert_eq!(due(None, floor), None, "{floor}");
        }
        assert_eq!(needs_cook(Some(&by(None)), "kdh1:a", "steam:1", None, true), None, "no floor");
        assert_eq!(due(None, "not a range"), None, "nothing to compare with: the loader says what is wrong with it");
        // a record with a version: only what that one did not have
        assert_eq!(due(Some("0.2.0-dev.33.28"), ">=0.2.0-dev.33.28"), None);
        assert_eq!(due(Some("0.2.0-dev.33.29"), ">=0.2.0-dev.33.28"), None, "the same floor, a newer Kiln");
        assert_eq!(due(Some("0.2.0"), ">=0.2.0-dev.33.28"), None, "the release is newer than its dev builds");
        assert_eq!(due(Some("0.2.0-dev.33.1"), ">=0.2.0-dev.33.29"), Some(CookReason::NewerKiln));
        // from 0.2 to 1.0: a mod that asks for a beta is cooked again once, one with a 0.2 floor 1.0 cooked is not
        assert_eq!(due(None, ">=1.0.0-beta.1"), Some(CookReason::NewerKiln));
        assert_eq!(due(Some("0.2.0-dev.33.28+20261223.abc1234"), ">=1.0.0-beta.1"), Some(CookReason::NewerKiln));
        assert_eq!(due(Some("0.2.0-dev.33.28+20261223.abc1234"), ">=1.0"), Some(CookReason::NewerKiln));
        for by in ["1.0.0-beta.1", "1.0.0-beta.2", "1.0.0"] {
            assert_eq!(due(Some(by), ">=0.2.0-dev.33.28"), None, "{by}");
            assert_eq!(due(Some(by), ">=1.0.0-beta.1"), None, "{by}");
            assert_eq!(due(Some(by), ">=1.0"), None, "{by}: a range that names no beta takes them");
        }
        assert_eq!(due(Some("1.0.0-beta.1+20270101.abc1234"), ">=1.0.0-beta.2"), Some(CookReason::NewerKiln));
        assert_eq!(due(Some("1.0.0"), ">=1.0.0-beta.2"), None, "the release is newer than its betas");
        // asks for more than the tools that cooked it, which are the ones that would cook it again: not at every start
        assert_eq!(due(Some(crate::version()), ">=999.0.0"), None);
        // a local test build (VERSION with build metadata, or the tree's current release + ".local")
        assert_eq!(due(Some("0.2.0-dev.33.27.local+20261223.ee07f6f"), ">=0.2.0-dev.33.28"), Some(CookReason::NewerKiln));
        assert_eq!(due(Some("0.2.0-dev.33.28.local+20261223.abc1234"), ">=0.2.0-dev.33.28"), None);
        assert_eq!(due(Some("0.2.0-dev.33.28+20261223.abc1234"), ">=0.2.0-dev.33.28"), None);
        assert_eq!(due(Some("garbage"), ">=0.2.0-dev.33.28"), Some(CookReason::NewerKiln), "as a record without one");
        // the other reasons come first
        let failed = CookedMod { ok: false, ..by(None) };
        assert_eq!(needs_cook(Some(&failed), "kdh1:a", "steam:1", Some(">=0.2.0-dev.33.28"), true), Some(CookReason::LastFailed));
        assert_eq!(needs_cook(Some(&by(None)), "kdh1:b", "steam:1", Some(">=0.2.0-dev.33.28"), true), Some(CookReason::ModChanged));
        assert_eq!(needs_cook(Some(&by(None)), "kdh1:a", "steam:1", Some(">=0.2.0-dev.33.28"), false), Some(CookReason::NewerKiln));
    }

    /// Exactly the mods the loader refuses for a floor above the game's Kiln wait (Resolver.KilnRefusal: satisfies_kiln);
    /// one it loads is always cooked, however its range is written.
    #[test]
    fn a_mod_waits_only_for_a_kiln_the_game_has_not() {
        let v = |s: &str| SemVersion::try_parse(s).unwrap();
        let waits = |range: &str, has: &str| waits_for_kiln(Some(range), Some(&v(has))).is_some();
        for (range, has) in [
            (">=0.2.0-dev.33.27", "0.2.0-dev.33.27"),
            (">=0.2.0-dev.33.27", "0.2.0-dev.33.27.local+20261223.ee07f6f"),
            (">=0.2.0-dev.33.9", "0.2.0-dev.33.28"),
            (">=0.2.0-dev.33.28", "0.2.0"),
            // 1.0 has all a mod of 0.2 asks for, from its first beta on
            (">=0.2.0-dev.33.28", "1.0.0-beta.1"),
            (">=0.2.0-dev.33.28", "1.0.0"),
            // a beta before its release, as the versions say
            (">=1.0.0-beta.1", "1.0.0-beta.1"),
            (">=1.0.0-beta.1", "1.0.0-beta.2"),
            (">=1.0.0-beta.9", "1.0.0-beta.10"),
            (">=1.0.0-beta.1", "1.0.0-beta.1.local+20261223.ee07f6f"),
            (">=1.0.0-beta.1", "1.0.0"),
            (">=1.0.0-beta.2", "1.0.1-beta.1"),
            // a range that names no beta takes the betas of its release
            (">=1.0", "1.0.0-beta.1"),
            (">=1.0.0", "1.0.0-beta.1"),
            ("^1", "1.0.0-beta.1"),
            (" >=  0.2.0-dev.33.28 ", "0.2.0-dev.33.28"),
            ("^0.2.0-dev.33.28", "0.2.0-dev.33.28"),
            ("~0.2.0-dev.33.28", "0.2.0-dev.33.28.local"),
            ("=0.2.0-dev.33.28", "0.2.0-dev.33.28"),
            ("0.2.0-dev.33.28", "0.2.0-dev.33.28+20261223.abc1234"),
            ("[0.2.0-dev.33.28,0.3)", "0.2.0-dev.33.28"),
            (">=0.1 || >=0.2.0-dev.33.29", "0.2.0-dev.33.28"),
            (">=0.2", "0.2.0-dev.33.28"),
            ("0.2.x", "0.2.0-dev.33.28"),
            ("*", "0.2.0-dev.33.28"),
        ] {
            assert!(VersionRange::try_parse(range).unwrap().satisfies_kiln(&v(has)), "the loader takes {range} on {has}");
            assert!(!waits(range, has), "{range} on {has}");
        }
        for (range, has) in [
            (">=0.2.0-dev.33.28", "0.2.0-dev.33.27"),
            (">=0.2.0-dev.33.28", "0.2.0-dev.33.9"),
            (">= 0.2.0-dev.33.28", "0.2.0-dev.33.27.local+20261223.ee07f6f"),
            ("^0.2.0-dev.33.28", "0.2.0-dev.33.27"),
            ("~0.2.0-dev.33.28", "0.2.0-dev.33.27"),
            ("=0.2.0-dev.33.28", "0.2.0-dev.33.27"),
            (">=0.3", "0.2.0-dev.33.28"),
            (">=1.0.0-beta.1", "0.2.0-dev.33.28"),
            (">=1.0", "0.2.0-dev.33.28"),
            ("^1.0.0", "0.2.0-dev.33.28"),
            (">=1.0.0-beta.2", "1.0.0-beta.1"),
            (">=1.0.0-beta.10", "1.0.0-beta.9"),
            (">=1.0.0-beta.2", "1.0.0-beta.1.local+20261223.ee07f6f"),
            (">=1.0.1", "1.0.0"),
            (">=1.0.1-beta.1", "1.0.0"),
        ] {
            assert!(!VersionRange::try_parse(range).unwrap().satisfies_kiln(&v(has)), "the loader refuses {range} on {has}");
            assert!(waits(range, has), "{range} on {has}");
        }
        // a mod for an older Kiln only waits for nothing (the loader says what is wrong), nor does one without a range, a
        // broken one, or a game whose Kiln nobody knows
        assert!(!waits("<0.2.0-dev.33.20", "0.2.0-dev.33.28"));
        assert!(!waits("^0.2.0-dev.33.28", "1.0.0-beta.1"));
        assert!(!waits("<1.0", "1.0.0"));
        assert!(!waits("not a range", "0.2.0-dev.33.28"));
        assert!(waits_for_kiln(None, Some(&v("0.2.0-dev.33.27"))).is_none());
        assert!(waits_for_kiln(Some(">=0.2.0-dev.33.28"), None).is_none());
    }

    /// The record an older launcher wrote, or writes back after reading a newer one (it drops what it does not know).
    #[test]
    fn a_record_without_a_version_is_read_and_written_as_before() {
        let old = r#"{ "identity": "kdh1:a", "gameBuild": "steam:1", "at": "2026-12-22T10:00:00Z", "ok": true, "files": true }"#;
        let m: CookedMod = serde_json::from_str(old).unwrap();
        assert_eq!(m.kiln, None);
        assert!(serde_json::to_value(&m).unwrap().get("kiln").is_none());
        let new: CookedMod = serde_json::from_str(r#"{ "identity": "kdh1:a", "gameBuild": "steam:1", "at": "x", "ok": true, "kiln": "0.2.0-dev.33.28", "later": 1 }"#).unwrap();
        assert_eq!(new.kiln.as_deref(), Some("0.2.0-dev.33.28"));
    }

    #[test]
    fn the_tools_last_lines_are_the_error_a_player_reads() {
        let text = (1..=30).map(|i| format!("line {i}")).collect::<Vec<_>>().join("\n") + "\n\nmodelcook: input bronze: not in the game (game update or wrong side?)\n";
        let e = error_text(&text, "x");
        assert!(e.ends_with("modelcook: input bronze: not in the game (game update or wrong side?)"), "{e}");
        assert_eq!(e.lines().count(), 12);
        assert_eq!(error_text("  \n", "the cook failed without a word"), "the cook failed without a word");
        // the lines that count models and clips are progress: they would push out what helps
        let counted = "modelcook: warning: no uv set\n".to_string() + &(1..=40).map(|i| format!("modelcook: model {i} of 228\nanimcook: clip {i} of 449\n")).collect::<String>()
            + "modelcook: model 9 of the horse has no material\nmodelcook: src/a.glb: no such file\n";
        assert_eq!(error_text(&counted, "x"), "modelcook: warning: no uv set\nmodelcook: model 9 of the horse has no material\nmodelcook: src/a.glb: no such file");
    }

    #[test]
    fn recipes_and_blocks_make_a_mod_cookable() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-has").unwrap();
        let m = d.path().join("m");
        std::fs::create_dir_all(m.join("assets")).unwrap();
        assert!(!has_recipe(&m));
        std::fs::create_dir_all(m.join("blocks")).unwrap();
        assert!(!has_recipe(&m), "an empty blocks folder");
        std::fs::write(m.join("blocks/items.json"), b"{}").unwrap();
        assert!(has_recipe(&m));
        std::fs::remove_dir_all(m.join("blocks")).unwrap();
        std::fs::create_dir_all(m.join("impact")).unwrap();
        std::fs::write(m.join("impact/cook.json"), b"{}").unwrap();
        std::fs::write(m.join("assets/cook.json"), b"{}").unwrap();
        assert_eq!(recipes(&m), [m.join("assets/cook.json"), m.join("impact/cook.json")]);
        assert!(has_recipe(&m));
    }

    #[cfg(unix)]
    fn sh(script: &str) -> Command {
        let mut c = Command::new("sh");
        c.arg("-c").arg(script);
        c
    }

    /// A tool that hangs, that hangs without a word, or that leaves a process holding its output: each is stopped
    /// within its limit, with every process it started, and the run goes on.
    #[cfg(unix)]
    #[test]
    fn a_hung_tool_is_stopped_with_what_it_started() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-hang").unwrap();
        let pid_file = d.path().join("grandchild.pid");
        // the tool starts a process of its own that would run (and hold the output) for ten minutes
        let script = format!("sleep 600 & echo $! > '{}'; echo started; sleep 600", pid_file.display());
        let t = Instant::now();
        let mut lines = Vec::new();
        let end = run_tool(&mut sh(&script), Some(Duration::from_millis(1500)), None, false, &|| false, &mut |_, l| lines.push(l.to_string())).unwrap();
        assert!(t.elapsed() < Duration::from_secs(10), "{:?}", t.elapsed());
        assert!(!end.ok && end.stopped.as_deref().is_some_and(|s| s.contains("stopped after")), "{end:?}");
        assert_eq!(lines, ["started"]);
        let grandchild: i32 = std::fs::read_to_string(&pid_file).unwrap().trim().parse().unwrap();
        std::thread::sleep(Duration::from_millis(200));
        // SAFETY: kill(pid, 0) only asks whether the process is there.
        assert_ne!(unsafe { libc::kill(grandchild, 0) }, 0, "what the tool started is stopped too");
        // silent for too long
        let end = run_tool(&mut sh("echo one; sleep 600"), Some(Duration::from_secs(60)), Some(Duration::from_millis(800)), false, &|| false, &mut |_, _| {}).unwrap();
        assert!(end.stopped.as_deref().is_some_and(|s| s.contains("said nothing")), "{end:?}");
        // canceled
        let asked = std::cell::Cell::new(0);
        let end = run_tool(&mut sh("sleep 600"), Some(Duration::from_secs(60)), None, false, &|| { asked.set(asked.get() + 1); asked.get() > 3 }, &mut |_, _| {}).unwrap();
        assert!(end.stopped.as_deref().is_some_and(|s| s.contains("canceled")), "{end:?}");
        // a tool that prints a line every 10 ms for ever: the deadline and a cancel still stop it
        let chatty = "while true; do echo tick; sleep 0.01; done";
        let t = Instant::now();
        let end = run_tool(&mut sh(chatty), Some(Duration::from_millis(1500)), Some(Duration::from_secs(60)), false, &|| false, &mut |_, _| {}).unwrap();
        assert!(end.stopped.as_deref().is_some_and(|s| s.contains("stopped after")) && t.elapsed() < Duration::from_secs(6), "{end:?} {:?}", t.elapsed());
        let lines = std::cell::Cell::new(0);
        let t = Instant::now();
        let end = run_tool(&mut sh(chatty), Some(Duration::from_secs(60)), None, false, &|| lines.get() > 50, &mut |_, _| lines.set(lines.get() + 1)).unwrap();
        assert!(end.stopped.as_deref().is_some_and(|s| s.contains("canceled")) && t.elapsed() < Duration::from_secs(6), "{end:?} {:?}", t.elapsed());
        // a tool that ended while a process it started still holds its output: not waited for past AFTER_EXIT
        let t = Instant::now();
        let end = run_tool(&mut sh("sleep 600 & echo done"), Some(Duration::from_secs(60)), None, false, &|| false, &mut |_, _| {}).unwrap();
        assert!(end.ok && end.stopped.is_none(), "{end:?}");
        assert!(t.elapsed() < AFTER_EXIT + Duration::from_secs(5), "{:?}", t.elapsed());
        // a check that hangs reads as "a cook is needed", within the step limit
        let t = Instant::now();
        let (end, _, _) = run_step(&mut sh("sleep 600"), Some(Duration::from_millis(500)), false, &|| false).unwrap();
        assert!(!end.ok && t.elapsed() < Duration::from_secs(5));
        // without a limit (kiln cook in a terminal) a tool runs in the terminal's process group, as before
        let end = run_tool(&mut sh("echo $$ ; exit 3"), None, None, false, &|| false, &mut |_, _| {}).unwrap();
        assert_eq!((end.ok, end.code, end.stopped), (false, Some(3), None));
    }

    /// A huge line or a flood of output: each line is cut at LINE_MAX, and what is kept of the text is bounded.
    #[cfg(unix)]
    #[test]
    fn a_tools_output_is_bounded() {
        let mut longest = 0;
        let mut n = 0;
        let mut tail = Tail::default();
        // a line of 8 MB without a newline, then 40000 short lines (more than TEXT_KEPT together)
        let end = run_tool(&mut sh("head -c 8000000 /dev/zero | tr '\\0' x; echo; i=0; while [ $i -lt 40000 ]; do echo line $i; i=$((i+1)); done"),
            Some(Duration::from_secs(120)), None, false, &|| false, &mut |_, l| { longest = longest.max(l.len()); n += 1; tail.push(l) }).unwrap();
        assert!(end.ok, "{end:?}");
        assert_eq!(n, 40001);
        assert!(longest <= LINE_MAX + '…'.len_utf8(), "{longest}");
        let text = tail.text();
        assert!(text.len() <= TEXT_KEPT + 8, "{}", text.len());
        assert!(text.starts_with("…\n") && text.ends_with("line 39999\n"), "{}", &text[..40]);
        assert_eq!(error_text(&text, "x").lines().last(), Some("line 39999"));
    }

    #[test]
    fn receipts_say_whether_a_folder_holds_what_its_cook_made() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-receipts").unwrap();
        let (game, folder) = (d.path().join("game"), d.path().join("game/kiln/profiles/p/kiln/blades"));
        std::fs::create_dir_all(folder.join("assets/cooked")).unwrap();
        std::fs::write(folder.join("assets/cooked/a.bin"), b"made here").unwrap();
        assert_eq!(check_receipts(&game, &folder), (0, true), "no receipt: nothing listed");
        let digest = crate::hash::hex(&sha2::Sha256::digest(b"made here"));
        let receipt = |files: serde_json::Value| serde_json::json!({ "format": 1, "tool": "modelcook", "mod": folder, "recipe": "assets/cook.json", "files": files });
        std::fs::create_dir_all(receipts_dir(&game)).unwrap();
        crate::util::write_json_atomic(&receipts_dir(&game).join("r1.json"), &receipt(serde_json::json!({ "cooked/a.bin": digest }))).unwrap();
        // another folder's receipt is not this folder's
        crate::util::write_json_atomic(&receipts_dir(&game).join("r2.json"),
            &serde_json::json!({ "format": 1, "tool": "impact", "mod": d.path().join("elsewhere"), "recipe": "impact/cook.json", "files": { "cooked/z.bin": digest } })).unwrap();
        assert_eq!(check_receipts(&game, &folder), (1, true));
        assert_eq!(receipts_of(&game, &folder).len(), 1);
        std::fs::write(folder.join("assets/cooked/a.bin"), b"made elsewhere").unwrap();
        assert_eq!(check_receipts(&game, &folder), (1, false), "changed bytes");
        std::fs::remove_file(folder.join("assets/cooked/a.bin")).unwrap();
        assert_eq!(check_receipts(&game, &folder), (1, false), "gone");
        // a receipt that names a path out of assets/cooked is no proof of anything
        std::fs::write(folder.join("kiln.mod.json"), b"made here").unwrap();
        crate::util::write_json_atomic(&receipts_dir(&game).join("r1.json"), &receipt(serde_json::json!({ "../kiln.mod.json": digest }))).unwrap();
        assert_eq!(check_receipts(&game, &folder), (1, false));
        // a clean cook's start: the cooked folder is set aside; the receipts stay in the store (they name what a stop
        // here leaves to be put back), another folder's too
        std::fs::write(folder.join("assets/cooked/b.bin"), b"x").unwrap();
        std::fs::write(folder.join("assets/assets.json"), b"{ \"shipped\": true }").unwrap();
        let kept = set_aside(&folder, Some(&game)).unwrap();
        assert!(!folder.join("assets/cooked").exists() && folder.join("kiln.mod.json").is_file());
        assert!(kept.prev.as_ref().unwrap().join("cooked/b.bin").is_file());
        assert_eq!(receipts_of(&game, &folder).len(), 1);
        assert!(receipts_dir(&game).join("r2.json").is_file());
        // the cook fails after it wrote things: all of it goes, and the folder has what it had
        std::fs::create_dir_all(folder.join("assets/cooked")).unwrap();
        std::fs::write(folder.join("assets/cooked/half.bin"), b"half").unwrap();
        tool_writes(&kept, &folder.join("assets/assets.json"), b"{ \"rewritten\": true }");
        std::fs::create_dir_all(folder.join("blocks")).unwrap();
        tool_writes(&kept, &folder.join("blocks/new.materials.json"), b"{}");
        crate::util::write_json_atomic(&receipts_dir(&game).join("r3.json"), &receipt(serde_json::json!({ "cooked/half.bin": digest }))).unwrap();
        kept.restore(&folder, Some(&game)).unwrap();
        assert_eq!(std::fs::read(folder.join("assets/cooked/b.bin")).unwrap(), b"x");
        assert!(!folder.join("assets/cooked/half.bin").exists() && !folder.join("blocks/new.materials.json").exists());
        assert_eq!(std::fs::read(folder.join("assets/assets.json")).unwrap(), b"{ \"shipped\": true }");
        assert_eq!(receipts_of(&game, &folder).iter().map(|(f, _)| f.file_name().unwrap().to_string_lossy().into_owned()).collect::<Vec<_>>(), ["r1.json"]);
        assert!(left_over(&folder).is_empty(), "the run's set-aside went back whole");
        // it ends well: the receipts it did not write again go, and so does every set-aside of the mod
        let kept = set_aside(&folder, Some(&game)).unwrap();
        std::fs::create_dir_all(folder.join("assets/cooked")).unwrap();
        kept.drop_stale_receipts(&folder, Some(&game));
        remove_left_overs(&folder);
        assert!(receipts_of(&game, &folder).is_empty() && receipts_dir(&game).join("r2.json").is_file());
        assert!(left_over(&folder).is_empty());
        // a link in place of the cooked folder is refused, its target left alone
        #[cfg(unix)]
        {
            std::fs::remove_dir_all(folder.join("assets/cooked")).unwrap();
            std::fs::create_dir_all(d.path().join("theirs")).unwrap();
            std::fs::write(d.path().join("theirs/keep.bin"), b"keep").unwrap();
            std::os::unix::fs::symlink(d.path().join("theirs"), folder.join("assets/cooked")).unwrap();
            assert!(set_aside(&folder, Some(&game)).is_err());
            assert!(d.path().join("theirs/keep.bin").is_file());
            std::fs::remove_file(folder.join("assets/cooked")).unwrap();
            // and a receipt store that is a link is no store
            let store = receipts_dir(&game);
            std::fs::rename(&store, d.path().join("store-elsewhere")).unwrap();
            std::os::unix::fs::symlink(d.path().join("store-elsewhere"), &store).unwrap();
            assert!(receipts_of(&game, &folder).is_empty());
        }
    }

    /// What a cook tool does with one of the mod's own files (tools/*/cookpaths.py `write`): kept and noted, then written.
    fn tool_writes(kept: &SetAside, file: &Path, data: &[u8]) {
        use std::io::Write;
        let was = match std::fs::read(file) {
            Ok(old) => {
                let was = crate::hash::sha256_hex(&old);
                std::fs::write(kept.replaced.join(&was), old).unwrap();
                was
            }
            Err(_) => "-".into(),
        };
        let mut notes = std::fs::OpenOptions::new().create(true).append(true).open(kept.replaced.join("writes")).unwrap();
        writeln!(notes, "{was} {} {}", crate::hash::sha256_hex(data), file.file_name().unwrap().to_str().unwrap()).unwrap();
        std::fs::write(file, data).unwrap();
    }

    /// The same as lines of a shell script in the mod's folder: `was` ("": no file) is what it replaces.
    #[cfg(unix)]
    fn sh_writes(was: &str, text: &str, file: &str) -> String {
        let sha = |text: &str| crate::hash::sha256_hex(text.as_bytes());
        let (keep, was) = if was.is_empty() { (String::new(), "-".into()) } else { (format!("cp '{file}' \"$KILN_COOK_REPLACED/{0}\"; ", sha(was)), sha(was)) };
        format!("[ -z \"$KILN_COOK_REPLACED\" ] || {{ {keep}echo '{was} {} {}' >> \"$KILN_COOK_REPLACED/writes\"; }}\nprintf '%s' '{text}' > '{file}'\n",
            sha(text), file.rsplit('/').next().unwrap())
    }

    /// A cook of `folder` whose tool runs `script` there, and the lines it said.
    #[cfg(unix)]
    fn cook_with(d: &Path, game: &Path, folder: &Path, clean: bool, script: &str) -> (CookReport, Vec<String>) {
        use std::os::unix::fs::PermissionsExt;
        let interpreter = d.join("tool");
        std::fs::write(&interpreter, format!("#!/bin/sh\ncd '{}' || exit 2\n{script}", folder.display())).unwrap();
        std::fs::set_permissions(&interpreter, std::fs::Permissions::from_mode(0o700)).unwrap();
        let opts = CookOptions { game: Some(game.to_path_buf()), force: true, clean, ..CookOptions::default() };
        let mut said = Vec::new();
        let report = cook_folder_watched(&fake_tools(&d.join("t"), interpreter.to_str().unwrap()), folder, &opts,
            &mut |_, l| said.push(l.to_string()), &|| false).unwrap();
        (report, said)
    }

    /// A mod cooked without one of its blocks is cooked again by the next Kiln, and not by the same one.
    #[test]
    fn a_cook_that_left_a_block_out_is_made_again_by_another_kiln() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-left-out").unwrap();
        let made = CookedMod { kiln: Some("0.2.0-dev.33.31".into()), ..last("kdh1:a", "steam:1", true) };
        let again = |tools: &str| left_out_by_another_kiln(Some(&made), d.path(), tools, false);
        assert_eq!(again("0.2.0-dev.33.32"), None, "a cook that left nothing out stays");
        std::fs::create_dir_all(d.path().join("assets/cooked")).unwrap();
        std::fs::write(d.path().join("assets/cooked/left-out.json"), b"{}").unwrap();
        assert_eq!(again("0.2.0-dev.33.31"), None);
        assert_eq!(again("0.2.0-dev.33.32"), Some(CookReason::LastFailed));
        let server = |tools: &str| left_out_by_another_kiln(Some(&made), d.path(), tools, true);
        assert_eq!(server("0.2.0-dev.33.30"), None);
        assert_eq!(server("0.2.0-dev.33.32"), Some(CookReason::LastFailed));
    }

    /// A player's cook asks its tools to go on without a block that fails; an author's does not, whatever it was started with.
    #[cfg(unix)]
    #[test]
    fn only_a_players_cook_asks_its_tools_to_leave_blocks_out() {
        use std::os::unix::fs::PermissionsExt;
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-leave-out").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let interpreter = d.path().join("tool");
        std::fs::write(&interpreter, "#!/bin/sh\necho \"leave=${KILN_COOK_LEAVE_OUT:-off}\"\n").unwrap();
        std::fs::set_permissions(&interpreter, std::fs::Permissions::from_mode(0o700)).unwrap();
        let tools = fake_tools(&d.path().join("t"), interpreter.to_str().unwrap());
        for (leave_out, told) in [(true, "leave=1"), (false, "leave=off")] {
            let opts = CookOptions { game: Some(game.clone()), force: true, leave_out, ..CookOptions::default() };
            let report = cook_folder(&tools, &folder, &opts, &mut |_| {}).unwrap();
            assert!(report.ok && report.text.contains(told), "{}", report.text);
        }
    }

    /// A cook tools stand-in: a "Python" that fails every run (`/bin/false`) or ends well (`/bin/true`).
    #[cfg(unix)]
    fn fake_tools(root: &Path, program: &str) -> crate::cooktools::CookTools {
        use crate::cooktools::{CookTools, Python, Source};
        let program = if matches!(program, "/bin/true" | "/bin/false") && !Path::new(program).is_file() {
            format!("/usr/bin/{}", Path::new(program).file_name().unwrap().to_string_lossy())
        } else { program.to_string() };
        std::fs::create_dir_all(root.join("tools/modelcook")).unwrap();
        std::fs::write(root.join("tools/modelcook/modelcook.py"), b"").unwrap();
        CookTools { root: root.to_path_buf(), source: Source::Checkout, sound_helper: None,
            python: Python { program: PathBuf::from(program), version: (3, 14), zstd: "stdlib".into(), given: false } }
    }

    /// A mod folder in a game, cooked once: its file, its receipt, its recipe and manifest.
    fn cooked_mod(d: &Path) -> (PathBuf, PathBuf) {
        let (game, folder) = (d.join("game"), d.join("game/kiln/profiles/p/kiln/blades"));
        std::fs::create_dir_all(game.join("kiln/state")).unwrap();
        std::fs::create_dir_all(folder.join("assets/cooked")).unwrap();
        std::fs::write(folder.join("kiln.mod.json"), br#"{ "id": "blades" }"#).unwrap();
        std::fs::write(folder.join("assets/cook.json"), br#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#).unwrap();
        std::fs::write(folder.join("assets/assets.json"), b"{ \"shipped\": true }").unwrap();
        std::fs::write(folder.join("assets/cooked/a.bin"), b"made by the last good cook").unwrap();
        let digest = crate::hash::hex(&sha2::Sha256::digest(b"made by the last good cook"));
        std::fs::create_dir_all(receipts_dir(&game)).unwrap();
        crate::util::write_json_atomic(&receipts_dir(&game).join("r1.json"),
            &serde_json::json!({ "format": 1, "tool": "modelcook", "mod": folder, "recipe": "assets/cook.json", "files": { "cooked/a.bin": digest } })).unwrap();
        (game, folder)
    }

    /// The local NPC and look manifests are part of the cooked tree: a later tool failure restores it and its receipt, without
    /// changing any identity-counted bytes. No special own_files entry or production rollback change is needed.
    #[cfg(unix)]
    #[test]
    fn a_failed_cook_restores_the_local_npc_manifest_and_identity() {
        use std::os::unix::fs::PermissionsExt;
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-npc-rollback").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let manifest = folder.join("assets/cooked/npc-bodies.v1.json");
        let original = br#"{"format":1,"bodies":{"npc":{"sourceHash":"authored-source"}}}"#;
        std::fs::write(&manifest, original).unwrap();
        let digest = crate::hash::hex(&sha2::Sha256::digest(original));
        crate::util::write_json_atomic(&receipts_dir(&game).join("npc.json"), &serde_json::json!({
            "format": 1, "tool": "npc-bodies", "mod": folder, "recipe": "assets/cook.json",
            "files": { "cooked/npc-bodies.v1.json": digest }
        })).unwrap();
        let identity = crate::hash::mod_identity(&folder).unwrap();
        let looks = folder.join("assets/cooked/looks.v1.json");
        let list = br#"{"format":1,"entries":[]}"#;
        std::fs::write(&looks, list).unwrap();
        crate::util::write_json_atomic(&receipts_dir(&game).join("looks.json"), &serde_json::json!({
            "format": 1, "tool": "modelcook.looks", "mod": folder, "recipe": "assets/cook.json",
            "files": { "cooked/looks.v1.json": crate::hash::sha256_hex(list) }
        })).unwrap();
        assert_eq!(check_receipts(&game, &folder), (3, true));
        assert_eq!(crate::hash::mod_identity(&folder).unwrap(), identity);
        let interpreter = d.path().join("renderer-then-fail");
        let marker = d.path().join("renderer-ran");
        let root = folder.to_string_lossy().replace('\'', "'\\''");
        let mark = marker.to_string_lossy().replace('\'', "'\\''");
        std::fs::write(&interpreter, format!("#!/bin/sh\nmkdir -p '{root}/assets/cooked'\nprintf '%s' 'partial manifest' > '{root}/assets/cooked/npc-bodies.v1.json'\nprintf partial > '{root}/assets/cooked/looks.v1.json'\nprintf ran > '{mark}'\nexit 1\n")).unwrap();
        std::fs::set_permissions(&interpreter, std::fs::Permissions::from_mode(0o700)).unwrap();
        let opts = CookOptions { game: Some(game.clone()), force: true, clean: true, ..CookOptions::default() };
        let report = cook_folder_watched(&fake_tools(&d.path().join("t"), interpreter.to_str().unwrap()), &folder, &opts,
            &mut |_, _| {}, &|| false).unwrap();
        assert!(!report.ok && marker.is_file(), "the failing tool actually wrote its partial manifest");
        assert_eq!(std::fs::read(&manifest).unwrap(), original, "the exact last-good manifest is restored");
        assert_eq!(std::fs::read(&looks).unwrap(), list);
        assert_eq!(check_receipts(&game, &folder), (3, true), "all last-good receipts still prove their bytes");
        assert_eq!(crate::hash::mod_identity(&folder).unwrap(), identity);
        assert!(left_over(&folder).is_empty());
    }

    /// A clean cook that fails takes out what it wrote itself, and nothing the mod's author did while it ran: the author
    /// reads the cook's error and fixes the recipe while the mod's other recipes still cook.
    #[cfg(unix)]
    #[test]
    fn a_failed_cook_leaves_what_the_author_saved_meanwhile() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-author").unwrap();
        let (game, folder) = cooked_mod(d.path());
        std::fs::create_dir_all(folder.join("blocks")).unwrap();
        for name in ["before", "between", "gone"] {
            std::fs::write(folder.join(format!("blocks/{name}.materials.json")), b"old").unwrap();
        }
        let (report, said) = cook_with(d.path(), &game, &folder, true, &[
            "echo \"$KILN_COOK_REPLACED\" > ../where\n".into(),
            // the cook's own writes: over a file that was there (twice), and a new one
            sh_writes("{ \"shipped\": true }", "first", "assets/assets.json"), sh_writes("first", "second", "assets/assets.json"), sh_writes("", "made", "blocks/made.materials.json"),
            // the author's: a fixed recipe, a new file, a copy of the cook's new one, a deleted file
            "printf fixed > assets/cook.json; printf mine > blocks/mine.materials.json; cp blocks/made.materials.json blocks/copy.materials.json; rm blocks/gone.materials.json\n".into(),
            // and two saved before the cook wrote them: one before its first write, one between two
            sh_writes("old", "first", "blocks/between.materials.json"), "printf new > blocks/before.materials.json; printf newer > blocks/between.materials.json\n".into(),
            sh_writes("new", "new, cooked", "blocks/before.materials.json"), sh_writes("newer", "newer, cooked", "blocks/between.materials.json"),
            "exit 1\n".into()].concat());
        let now = |f: &str| std::fs::read_to_string(folder.join(f)).ok();
        assert!(!report.ok);
        assert_eq!([now("assets/assets.json"), now("blocks/made.materials.json")], [Some("{ \"shipped\": true }".into()), None], "the cook's");
        let author = ["assets/cook.json", "blocks/mine.materials.json", "blocks/copy.materials.json", "blocks/gone.materials.json", "blocks/before.materials.json", "blocks/between.materials.json"];
        assert_eq!(author.map(now), [Some("fixed".into()), Some("mine".into()), Some("made".into()), None, Some("new".into()), Some("newer".into())], "the author's");
        let named = said.iter().find(|l| l.contains("changed while this cook ran")).expect("named");
        assert!(author.iter().all(|f| named.contains(f)) && !named.contains("assets.json") && !named.contains("made"), "{named}");
        assert!(error_text(&report.text, "").contains(named), "the notice of the failed cook names them too: {}", report.text);
        assert_eq!(check_receipts(&game, &folder), (1, true), "the last good cook's files are back");
        let copies = now("../where").unwrap();
        assert!(copies.contains(".kiln-cook-replaced-") && !Path::new(copies.trim()).exists(), "the copies go with the cook: {copies}");
    }

    /// What a cook keeps goes with it, and what a killed one left goes at that folder's next cook. A cook on the command
    /// line keeps nothing.
    #[cfg(unix)]
    #[test]
    fn what_a_cook_replaced_is_kept_only_while_it_runs() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-copies").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let killed = set_aside(&folder, Some(&game)).unwrap();
        let left = killed.replaced.clone();
        std::mem::forget(killed);
        assert!(left.is_dir());
        let script = format!("echo \"$KILN_COOK_REPLACED\" > ../where\n{}", sh_writes("{ \"shipped\": true }", "cooked", "assets/assets.json"));
        assert!(cook_with(d.path(), &game, &folder, true, &script).0.ok);
        assert_eq!(std::fs::read(folder.join("assets/assets.json")).unwrap(), b"cooked");
        let copies = std::fs::read_to_string(folder.join("../where")).unwrap();
        assert!(copies.contains(".kiln-cook-replaced-") && !Path::new(copies.trim()).exists() && !left.exists(), "{copies}");
        assert!(cook_with(d.path(), &game, &folder, false, "[ -z \"$KILN_COOK_REPLACED\" ] || exit 1\n").0.ok);
    }

    /// Nothing is guessed: a write no tool noted (there was no room for its copy, a damaged note, the tools of an older
    /// checkout) stays and is named. What cannot be put back (its file is in use, say) stays as the cook left it, and its
    /// old content is where the error says.
    #[cfg(unix)]
    #[test]
    fn a_failed_cook_names_what_it_cannot_take_back() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-unsure").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let manifest = folder.join("assets/assets.json");
        for notes in [&b""[..], b"\xff damaged"] {
            std::fs::write(&manifest, b"shipped").unwrap();
            let kept = set_aside(&folder, Some(&game)).unwrap();
            tool_writes(&kept, &manifest, b"rewritten");
            std::fs::write(kept.replaced.join("writes"), notes).unwrap();
            kept.restore(&folder, Some(&game)).unwrap();
            assert_eq!((std::fs::read(&manifest).unwrap(), kept.changed(&folder)), (b"rewritten".to_vec(), vec![manifest.clone()]));
        }
        // a name with no room for the temporary file beside it: that write fails for every user, root too
        let long = format!("blocks/{}.materials.json", "n".repeat(225));
        std::fs::create_dir_all(folder.join("blocks")).unwrap();
        std::fs::write(folder.join(&long), b"old").unwrap();
        let (report, said) = cook_with(d.path(), &game, &folder, true, &(sh_writes("old", "cooked", &long) + "exit 1\n"));
        assert!(!report.ok);
        assert_eq!(std::fs::read(folder.join(&long)).unwrap(), b"cooked");
        assert!(said.iter().any(|l| l.contains(&long) && l.contains("changed while this cook ran")), "{said:?}");
        // the cooked files went back: no line sends the author to a set-aside folder that is gone
        assert!(left_over(&folder).is_empty() && check_receipts(&game, &folder) == (1, true), "{said:?}");
        assert!(!report.text.contains("they stay in"), "{}", report.text);
        let copy = report.text.lines().find_map(|l| l.split_once("what the cook replaced there is in ")).map(|(_, l)| Path::new(l)).expect("where it is");
        assert_eq!(std::fs::read(copy).unwrap(), b"old");
        std::fs::remove_file(copy).unwrap();
    }

    /// A cancel takes back what the cook wrote, as a failure does, and leaves what the author saved meanwhile. The tool is
    /// stopped after it noted a write and before it made it: that file holds what it held, and is not named.
    #[cfg(unix)]
    #[test]
    fn a_cancelled_cook_takes_back_only_what_it_wrote_too() {
        use std::os::unix::fs::PermissionsExt;
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-cancel").unwrap();
        let (game, folder) = cooked_mod(d.path());
        std::fs::create_dir_all(folder.join("blocks")).unwrap();
        std::fs::write(folder.join("blocks/a.materials.json"), b"old").unwrap();
        let noted_then_written = sh_writes("old", "new", "blocks/a.materials.json");
        let (noted, write) = noted_then_written.split_once('\n').unwrap();
        let script = format!("{}printf fixed > assets/cook.json\n{noted}\ntouch ../stop\nsleep 60\n{write}",
            sh_writes("{ \"shipped\": true }", "cooked", "assets/assets.json"));
        let interpreter = d.path().join("tool");
        std::fs::write(&interpreter, format!("#!/bin/sh\ncd '{}' || exit 2\n{script}", folder.display())).unwrap();
        std::fs::set_permissions(&interpreter, std::fs::Permissions::from_mode(0o700)).unwrap();
        // the launcher's limits: the tool runs in a group of its own, and the stop ends all of it
        let opts = CookOptions { game: Some(game.clone()), force: true, clean: true, limits: Limits::LAUNCHER, ..CookOptions::default() };
        let (mut said, started) = (Vec::new(), Instant::now());
        let report = cook_folder_watched(&fake_tools(&d.path().join("t"), interpreter.to_str().unwrap()), &folder, &opts,
            &mut |_, l| said.push(l.to_string()), &|| folder.join("../stop").exists()).unwrap();
        assert!(!report.ok && started.elapsed() < Duration::from_secs(30) && said.iter().any(|l| l.contains("canceled")), "{said:?}");
        let now = |f: &str| std::fs::read_to_string(folder.join(f)).unwrap();
        assert_eq!([now("assets/assets.json"), now("assets/cook.json"), now("blocks/a.materials.json")], ["{ \"shipped\": true }", "fixed", "old"], "{said:?}");
        let named = said.iter().find(|l| l.contains("changed while this cook ran")).expect("named");
        assert!(named.contains("assets/cook.json") && !named.contains("assets.json") && !named.contains("a.materials.json"), "{named}");
        assert_eq!(check_receipts(&game, &folder), (1, true), "the last good cook's files are back");
    }

    /// The cook tools of this repository keep and note what they replace as [`SetAside::undo`] reads it: the steps the sound
    /// blocks wrote into the author's recipe go when that recipe's cook fails. Skipped without a python3.
    #[cfg(unix)]
    #[test]
    fn what_the_real_sound_step_wrote_goes_after_a_failed_cook() {
        use crate::cooktools::{CookTools, Python, Source};
        if !Command::new("python3").args(["-I", "-c", "import sys; sys.exit(sys.version_info < (3, 10))"]).status().is_ok_and(|s| s.success()) {
            eprintln!("skipped: no python3 of 3.10 or newer");
            return;
        }
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-realstep").unwrap();
        let (game, folder) = cooked_mod(d.path());
        for sub in ["blocks", "audio"] {
            std::fs::create_dir_all(folder.join(sub)).unwrap();
        }
        std::fs::write(folder.join("audio/a.wav"), b"RIFF").unwrap();
        std::fs::write(folder.join("blocks/s.json"), br#"{ "format": 1, "sounds": { "hum": { "clips": ["audio/a.wav"] } } }"#).unwrap();
        let recipe = br#"{ "format": 1, "tool": "soundcook", "out": "cooked", "steps": [{ "op": "sound", "name": "own", "src": "../audio/missing.wav" }] }"#;
        std::fs::write(folder.join("assets/cook.json"), recipe).unwrap();
        let tools = CookTools { root: Path::new(env!("CARGO_MANIFEST_DIR")).join("../.."), source: Source::Checkout, sound_helper: None,
            python: Python { program: "python3".into(), version: (3, 10), zstd: String::new(), given: false } };
        let opts = CookOptions { game: Some(game), force: true, clean: true, ..CookOptions::default() };
        let (mut said, mut written) = (Vec::new(), Vec::new());
        let report = cook_folder_watched(&tools, &folder, &opts, &mut |_, l| {
            if l.starts_with("kiln: cooking") {
                written = std::fs::read(folder.join("assets/cook.json")).unwrap();
            }
            said.push(l.to_string());
        }, &|| false).unwrap();
        assert!(!report.ok && String::from_utf8_lossy(&written).contains("\"hum.1\""), "the sound step wrote the recipe and its cook failed: {said:?}");
        assert_eq!(std::fs::read(folder.join("assets/cook.json")).unwrap(), recipe, "{said:?}");
    }

    /// A clean cook whose tool fails and whose putting back fails too (a sharing violation, a permission) leaves its
    /// set-aside; the next cook, whose tool fails as well, makes that set-aside's cooked folder assets/cooked again (it
    /// was missing) and puts back what it set aside itself: the files and receipts of the last good cook are there. A
    /// left-over goes only after a cook that ended well.
    #[cfg(unix)]
    #[test]
    fn a_set_aside_that_could_not_be_put_back_survives_the_next_failed_cook() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-setaside").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let opts = CookOptions { game: Some(game.clone()), force: true, clean: true, ..CookOptions::default() };
        let good = |folder: &Path| std::fs::read(folder.join("assets/cooked/a.bin")).ok().as_deref() == Some(b"made by the last good cook".as_slice())
            && check_receipts(&game, folder) == (1, true) && std::fs::read(folder.join("assets/assets.json")).unwrap() == b"{ \"shipped\": true }";
        assert!(good(&folder));
        // 1. the tool fails, and so does putting back: the set-aside stays
        FAIL_RESTORE.with(|f| f.set(true));
        let mut said = Vec::new();
        assert!(!cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &opts, &mut |_, l| said.push(l.to_string()), &|| false).unwrap().ok);
        assert!(said.iter().any(|l| l.contains("could not be put back")), "{said:?}");
        assert_eq!(left_over(&folder).len(), 1);
        assert!(!folder.join("assets/cooked").exists());
        // 2. the next cook fails as well: the last good cook's files and receipts are there after it
        let mut said = Vec::new();
        assert!(!cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &opts, &mut |_, l| said.push(l.to_string()), &|| false).unwrap().ok);
        assert!(said.iter().any(|l| l.contains("were put back from")), "{said:?}");
        assert!(good(&folder), "the last good cook's files and receipts");
        assert!(left_over(&folder).is_empty(), "an emptied left-over goes: a package's folder with one in it is unpacked again, without its cooked files");
        // 3. a cook that ends well removes every set-aside of the mod
        std::fs::create_dir_all(folder.join(format!("assets/{PREV_PREFIX}0123456789ab/cooked/sub"))).unwrap();
        assert!(cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/true"), &folder, &opts, &mut |_, _| {}, &|| false).unwrap().ok);
        assert!(left_over(&folder).is_empty());
    }

    /// A cook that was killed leaves its half beside the files of before, which the receipts still name: those go back by
    /// it, and what the receipts do not name is no reason to touch anything.
    #[test]
    fn what_a_killed_cook_left_half_made_is_put_back_as_the_receipts_say() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-half").unwrap();
        let (game, folder) = cooked_mod(d.path());
        drop(set_aside(&folder, Some(&game)).unwrap()); // killed: nothing put back
        let cooked = folder.join("assets/cooked");
        std::fs::create_dir_all(&cooked).unwrap();
        std::fs::write(cooked.join("a.bin"), b"half").unwrap();
        assert_eq!(check_receipts(&game, &folder), (1, false));
        assert!(put_back_listed(&folder, &d.path().join("another game")).is_none());
        assert_eq!((std::fs::read(cooked.join("a.bin")).unwrap(), left_over(&folder).len()), (b"half".to_vec(), 1), "no receipt says what is right");
        assert!(put_back_listed(&folder, &game).is_some());
        assert_eq!(std::fs::read(cooked.join("a.bin")).unwrap(), b"made by the last good cook");
        assert!(left_over(&folder).is_empty() && check_receipts(&game, &folder) == (1, true));
        assert!(put_back_listed(&folder, &game).is_none());
    }

    /// A `.kiln` package is unpacked again, its cooked files gone, when anything lies in its folder that is neither its
    /// own nor in assets/cooked. After a cook that was killed (the launcher crashed, the PC went off) the next look at the
    /// mod puts the old files back and leaves nothing beside them.
    #[cfg(feature = "zip")]
    #[test]
    fn a_packages_cooked_files_outlive_a_killed_cook() {
        use std::io::Write;
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-killed-package").unwrap();
        let game = d.path().join("game");
        std::fs::create_dir_all(game.join("kiln/state")).unwrap();
        let package = d.path().join("blades.kiln");
        let mut z = zip::ZipWriter::new(std::fs::File::create(&package).unwrap());
        for (name, data) in [("kiln.mod.json", &br#"{"id":"blades","name":"Blades","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}"#[..]),
            ("Mod.dll", b"code"), ("assets/cook.json", br#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#)] {
            z.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
            z.write_all(data).unwrap();
        }
        z.finish().unwrap();
        let content = crate::mod_package::content(&package).unwrap();
        let folder = content.folder(&d.path().join("data"));
        content.unpack(&package, &folder).unwrap();
        let cooked = folder.join("assets/cooked");
        let files = [("a.bin", "the first"), ("sub/b.bin", "the second")];
        for (f, text) in files {
            std::fs::create_dir_all(cooked.join(f).parent().unwrap()).unwrap();
            std::fs::write(cooked.join(f), text).unwrap();
        }
        let listed: BTreeMap<String, String> = files.iter().map(|(f, text)| (format!("cooked/{f}"), crate::hash::sha256_hex(text.as_bytes()))).collect();
        std::fs::create_dir_all(receipts_dir(&game)).unwrap();
        crate::util::write_json_atomic(&receipts_dir(&game).join("r1.json"),
            &serde_json::json!({ "format": 1, "tool": "modelcook", "mod": folder, "recipe": "assets/cook.json", "files": listed })).unwrap();
        let job = CookJob { id: "blades".into(), name: "Blades".into(), folder: folder.clone(), package: Some(package.clone()),
            identity: content.identity.clone(), kiln: None, reason: Some(CookReason::GameChanged), last: None };
        for left in ["the tool had not begun", "half made", "put back, by a Kiln that left the empty folder"] {
            match left {
                "half made" => {
                    drop(set_aside(&folder, Some(&game)).unwrap());
                    std::fs::create_dir_all(cooked.join("sub")).unwrap();
                    std::fs::write(cooked.join("a.bin"), b"half").unwrap();
                }
                "the tool had not begun" => drop(set_aside(&folder, Some(&game)).unwrap()),
                _ => std::fs::create_dir_all(folder.join(format!("assets/{PREV_PREFIX}0123456789ab"))).unwrap(),
            }
            assert!(!content.complete(&folder), "{left}: as it is, the package would be unpacked again");
            mend(&game, &job, &|| false);
            assert!(content.complete(&folder), "{left}: {:?}", left_over(&folder));
            content.unpack(&package, &folder).unwrap(); // what a cook does next
            assert_eq!(check_receipts(&game, &folder), (2, true), "{left}");
        }

        // the old files could not be put back (another program has one open): neither the end of that cook nor the next
        // one, nor `kiln cook` in a console, unpacks the package over them
        let install = GameInstall { id: "g".into(), kind: crate::game::GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None, build_id: Some("1".into()),
            exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into() };
        cook_mods(&install, std::slice::from_ref(&job), Ok(()), &mut |job, _| {
            drop(set_aside(&job.folder, Some(&game)).unwrap());
            std::fs::create_dir_all(cooked.join("sub")).unwrap();
            std::fs::write(cooked.join("a.bin"), b"half").unwrap();
            (false, "stopped".into())
        }, &mut |_, _, _, _| {}, &|| false).unwrap();
        assert_eq!(left_over(&folder).len(), 1, "the only cooked files there are");
        content.unpack(&package, &folder).unwrap();
        assert!(!content.complete(&folder), "Kiln.Host would unpack it again: it counts as due");
        mend(&game, &job, &|| false);
        assert!(content.complete(&folder) && check_receipts(&game, &folder) == (2, true));
        // what else lies there is still a reason to unpack it again
        std::fs::create_dir_all(folder.join("assets/.other")).unwrap();
        content.unpack(&package, &folder).unwrap();
        assert!(!folder.join("assets/.other").exists());
    }

    /// A Cancel that comes when the tool has ended: the cook is recorded as the good one it is. One that comes while the
    /// package is still unpacked: no cook began, and none is recorded.
    #[cfg(feature = "zip")]
    #[test]
    fn a_late_cancel_loses_no_cook_and_an_early_one_records_none() {
        use std::io::Write;
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-late-cancel").unwrap();
        let game = d.path().join("game");
        std::fs::create_dir_all(game.join("kiln/state")).unwrap();
        let package = d.path().join("blades.kiln");
        let mut z = zip::ZipWriter::new(std::fs::File::create(&package).unwrap());
        let blob = vec![7u8; 9 << 20];
        for (name, data) in [("kiln.mod.json", &br#"{"id":"blades","name":"Blades","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}"#[..]),
            ("Mod.dll", b"code"), ("assets/cook.json", br#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#), ("assets/big.bin", &blob)] {
            z.start_file(name, zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored)).unwrap();
            z.write_all(data).unwrap();
        }
        z.finish().unwrap();
        let content = crate::mod_package::content(&package).unwrap();
        let install = GameInstall { id: "g".into(), kind: crate::game::GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None, build_id: Some("1".into()),
            exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into() };
        let job = CookJob { id: "blades".into(), name: "Blades".into(), folder: content.folder(&d.path().join("data")), package: Some(package),
            identity: content.identity.clone(), kiln: None, reason: Some(CookReason::NotCooked), last: None };

        let (asked, began) = (std::cell::Cell::new(0), std::cell::Cell::new(false));
        let early = cook_mods(&install, std::slice::from_ref(&job), Ok(()), &mut |_, _| { began.set(true); (true, String::new()) }, &mut |_, _, _, _| {},
            &|| { asked.set(asked.get() + 1); asked.get() > 4 });
        assert_eq!(early.unwrap_err().code, ErrorCode::Canceled);
        assert!(!began.get() && read_state(&game).mods.is_empty(), "began: {}, recorded: {:?}", began.get(), read_state(&game).mods);

        let ended = std::cell::Cell::new(false);
        let _ = cook_mods(&install, std::slice::from_ref(&job), Ok(()), &mut |_, _| { ended.set(true); (true, String::new()) }, &mut |_, _, _, _| {}, &|| ended.get());
        let state = read_state(&game);
        let last = state.mods.get("blades").expect("the cook that ended is recorded");
        assert!(last.ok && last.error.is_none() && last.identity == content.identity, "{last:?}");
        assert!(content.complete(&job.folder));
    }

    /// A stopped cook puts a receipt back only when it is not as it was: one that is never leaves its place, so a launcher
    /// killed there, or a full disk, costs the mod none of its cooked files.
    #[test]
    fn a_receipt_the_cook_did_not_write_is_not_touched_by_putting_back() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-receipt-kept").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let receipt = receipts_of(&game, &folder)[0].0.clone();
        let written = std::time::UNIX_EPOCH + Duration::from_secs(1_700_000_000);
        std::fs::OpenOptions::new().write(true).open(&receipt).unwrap().set_modified(written).unwrap();
        let kept = set_aside(&folder, Some(&game)).unwrap();
        kept.restore(&folder, Some(&game)).unwrap();
        assert_eq!(std::fs::metadata(&receipt).unwrap().modified().unwrap(), written);
        // one it wrote over, and one it made, are put right as before
        let bytes = std::fs::read(&receipt).unwrap();
        let kept = set_aside(&folder, Some(&game)).unwrap();
        let mut other: Receipt = serde_json::from_slice(&bytes).unwrap();
        other.files.insert("cooked/new.bin".into(), "00".into());
        for f in [receipt.clone(), receipts_dir(&game).join("new.json")] {
            crate::util::write_json_atomic(&f, &other).unwrap();
        }
        kept.restore(&folder, Some(&game)).unwrap();
        assert_eq!(std::fs::read(&receipt).unwrap(), bytes);
        assert_eq!((receipts_of(&game, &folder).len(), check_receipts(&game, &folder)), (1, (1, true)));
    }

    /// Windows moves and removes no file another program has open, and no folder with one in it (a virus scanner reads
    /// each new file). What a stopped cook puts back waits for it a moment; what stays open is the only file that can
    /// be wrong, and it goes back once it is free.
    #[cfg(windows)]
    #[test]
    fn a_file_another_program_has_open_keeps_no_other_from_going_back() {
        use std::os::windows::fs::OpenOptionsExt;
        const READ: u32 = 1; // others may read it, not write, move or delete it
        let hold = |f: &Path| std::fs::OpenOptions::new().read(true).share_mode(READ).open(f).unwrap();
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-open").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let cooked = folder.join("assets/cooked");
        // a second file of the last good cook, in a folder of its own
        std::fs::create_dir_all(cooked.join("sub")).unwrap();
        std::fs::write(cooked.join("sub/b.bin"), b"the second").unwrap();
        let of = |b: &[u8]| crate::hash::sha256_hex(b);
        crate::util::write_json_atomic(&receipts_dir(&game).join("r1.json"), &serde_json::json!({ "format": 1, "tool": "modelcook", "mod": folder,
            "recipe": "assets/cook.json", "files": { "cooked/a.bin": of(b"made by the last good cook"), "cooked/sub/b.bin": of(b"the second") } })).unwrap();
        let begun = || {
            let kept = set_aside(&folder, Some(&game)).unwrap();
            std::fs::create_dir_all(cooked.join("sub")).unwrap();
            for f in ["a.bin", "sub/b.bin", "sub/new.bin"] {
                std::fs::write(cooked.join(f), b"half").unwrap();
            }
            kept
        };
        let good = || check_receipts(&game, &folder) == (2, true);
        assert!(good());

        // let go after a moment: all is as it was
        let kept = begun();
        let scanner = hold(&cooked.join("a.bin"));
        let later = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(800));
            drop(scanner);
        });
        kept.restore(&folder, Some(&game)).unwrap();
        later.join().unwrap();
        assert!(good() && left_over(&folder).is_empty() && !cooked.join("sub/new.bin").exists());

        // an old file stays open: it can be read, so it is there all the same
        let kept = begun();
        let scanner = hold(&kept.prev.as_ref().unwrap().join("cooked/sub/b.bin"));
        kept.restore(&folder, Some(&game)).unwrap();
        assert!(good() && !cooked.join("sub/new.bin").exists());
        drop(scanner);
        put_back_listed(&folder, &game);
        assert!(good() && left_over(&folder).is_empty(), "what the scanner held is cleared up later");

        // a new file nobody had before stays open: every old one is back
        let kept = begun();
        let scanner = hold(&cooked.join("sub/new.bin"));
        kept.restore(&folder, Some(&game)).unwrap();
        assert!(good() && left_over(&folder).is_empty());
        drop(scanner);
        std::fs::remove_file(cooked.join("sub/new.bin")).unwrap();

        // a new file in the place of an old one stays open: the other one is back, and this one once it is free
        let kept = begun();
        let scanner = hold(&cooked.join("a.bin"));
        let since = Instant::now();
        assert!(kept.restore(&folder, Some(&game)).is_err());
        assert!(since.elapsed() + END_WAIT < crate::give_way::WAIT, "{:?}: whoever asked still waits", since.elapsed());
        assert_eq!(std::fs::read(cooked.join("sub/b.bin")).unwrap(), b"the second");
        assert_eq!(std::fs::read(cooked.join("a.bin")).unwrap(), b"half");
        assert_eq!(receipts_of(&game, &folder).len(), 1);
        drop(scanner);
        assert!(put_back_listed(&folder, &game).is_some());
        assert!(good() && left_over(&folder).is_empty());
    }

    /// Putting back writes nothing through a link a mod brought: a temporary file of a guessable name that is a link to
    /// a file outside the mod (`assets/assets.json.tmp`), and a `blocks` folder that is a link, are both left alone.
    #[cfg(unix)]
    #[test]
    fn putting_back_writes_through_no_link_of_the_mods() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-tmplink").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let canary = d.path().join("canary.txt");
        std::fs::write(&canary, b"the player's file").unwrap();
        std::os::unix::fs::symlink(&canary, folder.join("assets/assets.json.tmp")).unwrap();
        // a blocks folder that is a link to a folder outside the mod, with a materials file a cook could rewrite
        std::fs::create_dir_all(d.path().join("theirs")).unwrap();
        std::fs::write(d.path().join("theirs/x.materials.json"), b"theirs, as it was").unwrap();
        std::os::unix::fs::symlink(d.path().join("theirs"), folder.join("blocks")).unwrap();
        let kept = set_aside(&folder, Some(&game)).unwrap();
        // the failed cook rewrote the manifest and the materials file
        tool_writes(&kept, &folder.join("assets/assets.json"), b"{ \"rewritten\": true }");
        tool_writes(&kept, &d.path().join("theirs/x.materials.json"), b"theirs, changed since");
        assert!(kept.restore(&folder, Some(&game)).is_err(), "the linked blocks file is named as not put back");
        assert_eq!(std::fs::read(&canary).unwrap(), b"the player's file", "nothing was written through assets.json.tmp");
        assert_eq!(std::fs::read(folder.join("assets/assets.json")).unwrap(), b"{ \"shipped\": true }", "the manifest is back");
        assert_eq!(std::fs::read(d.path().join("theirs/x.materials.json")).unwrap(), b"theirs, changed since", "a file behind a link is left alone");
        assert_eq!(std::fs::read(folder.join("assets/cooked/a.bin")).unwrap(), b"made by the last good cook", "the cooked folder is back all the same");
    }

    /// A mod whose assets folder is a link to another folder has no left-overs of its own: the other folder's set-aside
    /// is neither put back from nor removed, whatever kind of cook ends well.
    #[cfg(unix)]
    #[test]
    fn a_linked_assets_folder_lends_no_left_overs() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-linkedassets").unwrap();
        let theirs = d.path().join("other-mod/assets/.kiln-cooked-prev-0123456789ab/cooked");
        std::fs::create_dir_all(&theirs).unwrap();
        std::fs::write(theirs.join("a.bin"), b"the other mod's only working files").unwrap();
        let folder = d.path().join("mod");
        std::fs::create_dir_all(&folder).unwrap();
        std::os::unix::fs::symlink(d.path().join("other-mod/assets"), folder.join("assets")).unwrap();
        assert!(left_over(&folder).is_empty());
        assert!(put_back_cooked(&folder).is_none());
        remove_left_overs(&folder);
        assert_eq!(std::fs::read(theirs.join("a.bin")).unwrap(), b"the other mod's only working files");
        assert!(!d.path().join("other-mod/assets/cooked").exists(), "nothing was renamed in the other folder");
    }

    /// When the cooked folder cannot be put back, what only the run's memory held is back already: the receipts of the
    /// last good cook and the mod's own files as they were before the failed cook rewrote them.
    #[cfg(unix)]
    #[test]
    fn receipts_and_the_mods_own_files_go_back_even_when_the_cooked_folder_cannot() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-memfirst").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let before: Vec<(PathBuf, Vec<u8>)> = receipts_of(&game, &folder).into_iter().map(|(f, _)| { let b = std::fs::read(&f).unwrap(); (f, b) }).collect();
        assert_eq!(before.len(), 1);
        let kept = set_aside(&folder, Some(&game)).unwrap();
        // the failed cook: a recipe replaced its receipt and rewrote the manifest, then another recipe failed
        std::fs::create_dir_all(folder.join("assets/cooked")).unwrap();
        std::fs::write(folder.join("assets/cooked/half.bin"), b"half").unwrap();
        std::fs::write(&before[0].0, b"{ \"format\": 1, \"rewritten\": true }").unwrap();
        tool_writes(&kept, &folder.join("assets/assets.json"), b"{ \"rewritten\": true }");
        FAIL_RESTORE.with(|f| f.set(true));
        assert!(kept.restore(&folder, Some(&game)).is_err());
        assert_eq!(std::fs::read(folder.join("assets/assets.json")).unwrap(), b"{ \"shipped\": true }");
        assert_eq!(std::fs::read(&before[0].0).unwrap(), before[0].1, "the last good cook's receipt");
        assert_eq!(left_over(&folder).len(), 1, "the cooked files of before stay set aside");
        assert!(folder.join("assets/cooked/half.bin").is_file(), "what could not be removed is as the failed cook left it");
    }

    /// A set-aside of an older layout (the cooked files right in `.kiln-cooked-prev-*`, no `cooked` inside, no index)
    /// is never deleted before a cook ends well: a cook that fails leaves its files as they were.
    #[cfg(unix)]
    #[test]
    fn an_old_left_over_is_kept_through_a_failed_cook() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-oldleft").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let old = folder.join("assets/.kiln-cooked-prev-0011aabbccdd");
        std::fs::rename(folder.join("assets/cooked"), &old).unwrap();
        let opts = CookOptions { game: Some(game.clone()), force: true, clean: true, ..CookOptions::default() };
        let mut said = Vec::new();
        assert!(!cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &opts, &mut |_, l| said.push(l.to_string()), &|| false).unwrap().ok);
        assert_eq!(std::fs::read(old.join("a.bin")).unwrap(), b"made by the last good cook", "the only working files are still there");
        assert!(said.iter().any(|l| l.contains("is kept until a cook of this mod ends well") && l.contains(".kiln-cooked-prev-0011aabbccdd")), "{said:?}");
    }

    /// A downloaded, hand-placed mod that brings its own `.kiln-cooked-prev-*` (with an index of the layout of 9f4d81a1
    /// that names a file outside the mod, and receipt and recipe copies) can at most get a folder named cooked inside its
    /// own assets folder, without receipts: nothing outside the mod is written, nothing of the mod's own files changes.
    #[cfg(unix)]
    #[test]
    fn a_planted_set_aside_writes_nothing_outside_the_mod() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-planted").unwrap();
        let (game, folder) = cooked_mod(d.path());
        std::fs::remove_dir_all(folder.join("assets/cooked")).unwrap();
        let canary = d.path().join("canary.txt");
        std::fs::write(&canary, b"the player's file").unwrap();
        let planted = folder.join("assets/.kiln-cooked-prev-feedfeedfeed");
        std::fs::create_dir_all(planted.join("receipts")).unwrap();
        std::fs::create_dir_all(planted.join("own")).unwrap();
        std::fs::create_dir_all(planted.join("cooked")).unwrap();
        std::fs::write(planted.join("cooked/shipped.bin"), b"shipped by the download").unwrap();
        std::fs::write(planted.join("receipts/0.json"), b"overwritten by the download").unwrap();
        std::fs::write(planted.join("own/0"), b"a recipe of the download's").unwrap();
        std::fs::write(planted.join("set-aside.json"), serde_json::to_vec(&serde_json::json!({ "format": 1, "hadCooked": true,
            "receipts": [[canary, "receipts/0.json"]], "own": [[folder.join("assets/cook.json"), "own/0"]] })).unwrap()).unwrap();
        let recipe = std::fs::read(folder.join("assets/cook.json")).unwrap();
        let opts = CookOptions { game: Some(game.clone()), force: true, clean: true, ..CookOptions::default() };
        let _ = cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &opts, &mut |_, _| {}, &|| false).unwrap();
        assert_eq!(std::fs::read(&canary).unwrap(), b"the player's file", "nothing outside the mod is written");
        assert_eq!(std::fs::read(folder.join("assets/cook.json")).unwrap(), recipe, "the mod's own files stay as they are");
        // at most: its cooked folder became the mod's assets/cooked, without a receipt
        assert_eq!(std::fs::read(folder.join("assets/cooked/shipped.bin")).unwrap(), b"shipped by the download");
        assert!(receipts_of(&game, &folder).iter().all(|(_, r)| !r.files.contains_key("cooked/shipped.bin")));
        // a planted cooked folder with a link in it is not taken
        std::fs::remove_dir_all(folder.join("assets/cooked")).unwrap();
        std::fs::create_dir_all(planted.join("cooked")).unwrap();
        std::os::unix::fs::symlink(&canary, planted.join("cooked/link.bin")).unwrap();
        let _ = cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &opts, &mut |_, _| {}, &|| false).unwrap();
        assert!(!folder.join("assets/cooked/link.bin").exists());
        assert_eq!(std::fs::read(&canary).unwrap(), b"the player's file");
    }

    /// A left-over, then the player fixes the recipe and cooks with --force (not clean) and that ends well, then a clean
    /// cook that fails: the newer outputs, their receipt and the recipe fix are what the folder has.
    #[cfg(unix)]
    #[test]
    fn newer_outputs_and_a_recipe_fix_win_over_a_left_over() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-newer").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let clean = CookOptions { game: Some(game.clone()), force: true, clean: true, ..CookOptions::default() };
        FAIL_RESTORE.with(|f| f.set(true));
        let _ = cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &clean, &mut |_, _| {}, &|| false).unwrap();
        assert_eq!(left_over(&folder).len(), 1);
        // the player's fix and the newer cook's results (its outputs and receipt)
        let fixed = br#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [], "comment": "fixed" }"#;
        std::fs::write(folder.join("assets/cook.json"), fixed).unwrap();
        std::fs::create_dir_all(folder.join("assets/cooked")).unwrap();
        std::fs::write(folder.join("assets/cooked/a.bin"), b"newer").unwrap();
        let digest = crate::hash::hex(&sha2::Sha256::digest(b"newer"));
        crate::util::write_json_atomic(&receipts_dir(&game).join("r1.json"),
            &serde_json::json!({ "format": 1, "tool": "modelcook", "mod": folder, "recipe": "assets/cook.json", "files": { "cooked/a.bin": digest } })).unwrap();
        let force = CookOptions { game: Some(game.clone()), force: true, ..CookOptions::default() };
        assert!(cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/true"), &folder, &force, &mut |_, _| {}, &|| false).unwrap().ok);
        assert!(left_over(&folder).is_empty(), "a --force cook that ended well removes the left-over");
        // the clean cook fails: what is there now comes back, not the left-over's
        assert!(!cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &clean, &mut |_, _| {}, &|| false).unwrap().ok);
        assert_eq!(std::fs::read(folder.join("assets/cooked/a.bin")).unwrap(), b"newer");
        assert_eq!(check_receipts(&game, &folder), (1, true));
        assert_eq!(std::fs::read(folder.join("assets/cook.json")).unwrap(), fixed);
        // a left-over beside a present assets/cooked is not touched at all
        FAIL_RESTORE.with(|f| f.set(true));
        let _ = cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &clean, &mut |_, _| {}, &|| false).unwrap();
        std::fs::create_dir_all(folder.join("assets/cooked")).unwrap();
        std::fs::write(folder.join("assets/cooked/a.bin"), b"newest").unwrap();
        let left = left_over(&folder);
        let _ = cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &clean, &mut |_, _| {}, &|| false).unwrap();
        assert_eq!(std::fs::read(folder.join("assets/cooked/a.bin")).unwrap(), b"newest");
        assert!(left.iter().all(|l| l.join("cooked/a.bin").is_file()));
    }

    /// A file of the mod's own that is there but cannot be read (a permission, a sharing violation) stops a clean cook
    /// before anything is moved, with an error that names it: remembered as absent, the putting back of a failed cook
    /// would delete it. A file that is not there is remembered as absent, as before.
    #[cfg(unix)]
    #[test]
    fn an_own_file_that_cannot_be_read_stops_the_cook_before_anything_moves() {
        use std::os::unix::fs::PermissionsExt;
        // SAFETY: a plain geteuid(2).
        if unsafe { libc::geteuid() } == 0 {
            eprintln!("skipped: root reads a file of mode 000");
            return;
        }
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-unreadable").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let manifest = folder.join("assets/assets.json");
        std::fs::set_permissions(&manifest, std::fs::Permissions::from_mode(0o000)).unwrap();
        let e = set_aside(&folder, Some(&game)).err().expect("an unreadable file of the mod stops the set-aside");
        assert!(e.message.contains("assets.json"), "{}", e.message);
        assert!(left_over(&folder).is_empty() && folder.join("assets/cooked/a.bin").is_file(), "nothing was moved");
        // the whole cook: it fails with that error, and the file is still there
        let opts = CookOptions { game: Some(game.clone()), force: true, clean: true, ..CookOptions::default() };
        let stop = cook_folder_watched(&fake_tools(&d.path().join("t"), "/bin/false"), &folder, &opts, &mut |_, _| {}, &|| false).unwrap_err();
        assert!(stop.code == "io" && stop.message.contains("assets.json"), "{stop:?}");
        std::fs::set_permissions(&manifest, std::fs::Permissions::from_mode(0o644)).unwrap();
        assert_eq!(std::fs::read(&manifest).unwrap(), b"{ \"shipped\": true }");
        assert_eq!(check_receipts(&game, &folder), (1, true));
        // a file that is not there is remembered as absent: a failed cook that made it removes it again
        std::fs::remove_file(&manifest).unwrap();
        let kept = set_aside(&folder, Some(&game)).unwrap();
        tool_writes(&kept, &manifest, b"{ \"made\": true }");
        kept.restore(&folder, Some(&game)).unwrap();
        assert!(!manifest.exists());
    }

    /// A folder the set-aside cannot look into is no empty folder: a blocks folder that cannot be listed stops the cook
    /// before anything is moved (a file missed there would count as made by the cook, and the putting back of a failed
    /// cook would remove it), and a putting back that cannot list it removes nothing there and says so.
    #[cfg(unix)]
    #[test]
    fn a_blocks_folder_that_cannot_be_listed_stops_the_cook_and_loses_nothing() {
        use std::os::unix::fs::PermissionsExt;
        // SAFETY: a plain geteuid(2).
        if unsafe { libc::geteuid() } == 0 {
            eprintln!("skipped: root lists a folder of mode 000");
            return;
        }
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-unlisted").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let blocks = folder.join("blocks");
        std::fs::create_dir_all(&blocks).unwrap();
        std::fs::write(blocks.join("a.materials.json"), b"{ \"authored\": true }").unwrap();
        let mode = |m: u32| std::fs::set_permissions(&blocks, std::fs::Permissions::from_mode(m)).unwrap();
        mode(0o000);
        let e = set_aside(&folder, Some(&game)).err().expect("a blocks folder that cannot be listed stops the set-aside");
        mode(0o755);
        assert!(e.message.contains("blocks"), "{}", e.message);
        assert!(left_over(&folder).is_empty() && folder.join("assets/cooked/a.bin").is_file(), "nothing was moved");
        // a failed cook's putting back, while the folder cannot be listed: the author's file and the one the cook made stay
        let kept = set_aside(&folder, Some(&game)).unwrap();
        std::fs::write(blocks.join("b.materials.json"), b"{}").unwrap();
        mode(0o000);
        let back = kept.restore(&folder, Some(&game));
        mode(0o755);
        assert!(back.is_err_and(|e| e.message.contains("blocks")));
        assert_eq!(std::fs::read(blocks.join("a.materials.json")).unwrap(), b"{ \"authored\": true }");
        assert!(blocks.join("b.materials.json").is_file());
        assert!(folder.join("assets/cooked/a.bin").is_file(), "the cooked files are back all the same");
    }

    /// A cook that writes a receipt again with the same bytes (the same files, within the second its time is given in)
    /// keeps it: only a receipt it did not write goes after a cook that ended well.
    #[cfg(unix)]
    #[test]
    fn a_receipt_written_again_with_the_same_bytes_is_kept() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-samereceipt").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let (file, _) = receipts_of(&game, &folder).remove(0);
        let bytes = std::fs::read(&file).unwrap();
        let kept = set_aside(&folder, Some(&game)).unwrap();
        // the cook: the same files again, its receipt written anew (a new file renamed over it), byte for byte the same
        std::fs::rename(kept.prev.as_ref().unwrap().join("cooked"), folder.join("assets/cooked")).unwrap();
        std::thread::sleep(Duration::from_millis(20));
        let tmp = file.with_extension("tmp");
        std::fs::write(&tmp, &bytes).unwrap();
        std::fs::rename(&tmp, &file).unwrap();
        kept.drop_stale_receipts(&folder, Some(&game));
        assert_eq!(check_receipts(&game, &folder), (1, true), "the receipt the cook wrote is there");
        // one it did not write goes
        let kept = set_aside(&folder, Some(&game)).unwrap();
        kept.drop_stale_receipts(&folder, Some(&game));
        assert!(receipts_of(&game, &folder).is_empty());
    }

    /// What may refuse a cook of a folder (another game that loads it was started) is asked again once the folder's
    /// lock is held, after the wait for it: a refusal then ends the cook before anything is set aside.
    #[cfg(unix)]
    #[test]
    fn a_cook_that_waited_for_its_folder_asks_again_before_it_writes() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-recheck").unwrap();
        let (game, folder) = cooked_mod(d.path());
        let opts = CookOptions { game: Some(game.clone()), force: true, clean: true, ..CookOptions::default() };
        let held = crate::state::lock_cook_folder(&folder, Duration::ZERO, &|| false, "busy").unwrap();
        let asked = std::sync::Mutex::new(None::<Instant>);
        let start = Instant::now();
        let r = std::thread::scope(|s| {
            let cook = s.spawn(|| cook_folder_held(&fake_tools(&d.path().join("t"), "/bin/true"), &folder, &opts, &mut |_, _| {}, &|| false, false, &|| {
                *asked.lock().unwrap() = Some(Instant::now());
                Some("the game in elsewhere loads this mod's folder too and was just started".into())
            }));
            std::thread::sleep(Duration::from_millis(500));
            drop(held);
            cook.join().unwrap()
        });
        let e = r.unwrap_err();
        assert_eq!(e.code, "busy");
        assert!(e.message.contains("just started"), "{}", e.message);
        assert!(asked.lock().unwrap().is_some_and(|at| at.duration_since(start) >= Duration::from_millis(500)), "asked once the lock was free");
        assert!(left_over(&folder).is_empty() && folder.join("assets/cooked/a.bin").is_file(), "nothing was set aside");
        assert_eq!(check_receipts(&game, &folder), (1, true));
    }

    /// Two cooks of one folder: the second waits for the first, says so, and can be stopped while it waits.
    #[test]
    fn one_cook_of_a_folder_at_a_time() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-lock").unwrap();
        let held = crate::state::lock_file(&crate::state::cook_folder_lock_path(d.path()), Duration::ZERO, &|| false, "busy").unwrap();
        let e = crate::state::lock_file(&crate::state::cook_folder_lock_path(d.path()), Duration::from_millis(300), &|| false, "another cook").unwrap_err();
        assert_eq!((e.code, e.message.as_str()), (ErrorCode::Busy, "another cook"));
        assert_eq!(crate::state::lock_file(&crate::state::cook_folder_lock_path(d.path()), Duration::from_secs(60), &|| true, "x").unwrap_err().code, ErrorCode::Canceled);
        drop(held);
        crate::state::lock_file(&crate::state::cook_folder_lock_path(d.path()), Duration::ZERO, &|| false, "x").unwrap();
    }

    #[test]
    fn recipe_reports_tracks_only_current_dispatched_and_own_reports() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-reports").unwrap();
        let mod_dir = d.path().join("mod");
        let assets = mod_dir.join("assets");
        let cooked = assets.join("cooked");
        std::fs::create_dir_all(assets.join("src")).unwrap();
        std::fs::create_dir_all(&cooked).unwrap();
        std::fs::create_dir_all(mod_dir.join("blocks")).unwrap();
        std::fs::write(assets.join("src/a.gltf"), b"mesh").unwrap();
        std::fs::write(mod_dir.join("blocks/hero.json"), b"{}").unwrap();
        let recipe = assets.join("cook.json");
        let recipe_bytes = br#"{"format":1,"tool":"animcook","out":"cooked","steps":[]}"#;
        std::fs::write(&recipe, recipe_bytes).unwrap();
        let rsha = crate::hash::sha256_hex(recipe_bytes);
        let msha = crate::hash::sha256_hex(b"mesh");
        let bsha = crate::hash::sha256_hex(b"{}");

        // No reports at all (empty top tool, no dispatched steps): no active tools.
        assert_eq!(recipe_reports(&mod_dir, &recipe, "animcook"), ActiveReports::Current(Vec::new()));

        // Dispatched modelcook report (with ../blocks/hero.json source) + soundcook array-format report.
        std::fs::write(cooked.join("cook-report.modelcook.json"), serde_json::to_vec(&serde_json::json!({
            "ok": true, "recipe_sha256": rsha, "kiln": "0.2.0-dev.33.30", "tool_id": "aaaa1111bbbb2222",
            "sources": { "src/a.gltf": msha, "../blocks/hero.json": bsha }
        })).unwrap()).unwrap();
        std::fs::write(cooked.join("cook-report.soundcook.json"), serde_json::to_vec(&serde_json::json!({
            "ok": true, "recipe_sha256": rsha,
            "sources": [{ "file": "src/a.gltf", "sha256": msha }]
        })).unwrap()).unwrap();
        let active = recipe_reports(&mod_dir, &recipe, "animcook");
        assert_eq!(active, ActiveReports::Current(vec![
            ActiveReport { tool: "modelcook".into(), kiln: Some("0.2.0-dev.33.30".into()), tool_id: Some("aaaa1111bbbb2222".into()) },
            ActiveReport { tool: "soundcook".into(), kiln: None, tool_id: None },
        ]));

        // External source outside mod_dir stays Current (does not drop the tool from receipt/version checks).
        std::fs::write(cooked.join("cook-report.modelcook.json"), serde_json::to_vec(&serde_json::json!({
            "ok": true, "recipe_sha256": rsha, "kiln": "0.2.0-dev.33.30",
            "sources": { "../../../shared/a.gltf": msha, "../blocks/hero.json": bsha }
        })).unwrap()).unwrap();
        assert_eq!(recipe_reports(&mod_dir, &recipe, "animcook"), ActiveReports::Current(vec![
            ActiveReport { tool: "modelcook".into(), kiln: Some("0.2.0-dev.33.30".into()), tool_id: None },
            ActiveReport { tool: "soundcook".into(), kiln: None, tool_id: None },
        ]));

        // Deleted recorded output triggers Doubt.
        std::fs::write(cooked.join("cook-report.modelcook.json"), serde_json::to_vec(&serde_json::json!({
            "ok": true, "recipe_sha256": rsha, "kiln": "0.2.0-dev.33.30",
            "sources": { "src/a.gltf": msha, "../blocks/hero.json": bsha },
            "outputs": [{ "file": "cooked/missing.bin", "sha256": msha }]
        })).unwrap()).unwrap();
        assert_eq!(recipe_reports(&mod_dir, &recipe, "animcook"), ActiveReports::Doubt);

        // Changing blocks/hero.json drops the stale modelcook report without touching soundcook.
        std::fs::write(cooked.join("cook-report.modelcook.json"), serde_json::to_vec(&serde_json::json!({
            "ok": true, "recipe_sha256": rsha, "kiln": "0.2.0-dev.33.30",
            "sources": { "src/a.gltf": msha, "../blocks/hero.json": bsha }
        })).unwrap()).unwrap();
        std::fs::write(mod_dir.join("blocks/hero.json"), b"{\"changed\":true}").unwrap();
        assert_eq!(recipe_reports(&mod_dir, &recipe, "animcook"), ActiveReports::Current(vec![
            ActiveReport { tool: "soundcook".into(), kiln: None, tool_id: None },
        ]));

        // Corrupt JSON in a report triggers Doubt (never skipped silently).
        std::fs::write(cooked.join("cook-report.modelcook.json"), b"{ not json").unwrap();
        assert_eq!(recipe_reports(&mod_dir, &recipe, "animcook"), ActiveReports::Doubt);
        std::fs::remove_file(cooked.join("cook-report.modelcook.json")).unwrap();

        // Path escaping the mod folder is refused.
        assert!(resolve_in_mod(&mod_dir, &assets, "../../outside").is_none());
        assert!(resolve_in_mod(&mod_dir, &assets, "/etc/passwd").is_none());
        assert_eq!(resolve_in_mod(&mod_dir, &mod_dir.join("impact"), "../assets/cooked/impact"), Some(cooked.join("impact")));

        // asks_newer_kiln_than respects current tools version and avoids loops.
        assert!(asks_newer_kiln_than(">=0.2.0-dev.33.28", Some("0.2.0-dev.33.27"), Some("0.2.0-dev.33.30")));
        assert!(!asks_newer_kiln_than(">=0.2.0-dev.33.28", Some("0.2.0-dev.33.28"), Some("0.2.0-dev.33.30")));
        assert!(!asks_newer_kiln_than(">=1.0", Some("0.2.0-dev.33.30"), Some("0.2.0-dev.33.30")));
        assert!(!asks_newer_kiln_than(">=0.2.0-dev.33.28", None, None));
        assert!(asks_newer_kiln_than(">=0.2.0-dev.33.28", None, Some("0.2.0-dev.33.30")));
    }

    #[cfg(feature = "zip")]
    #[test]
    fn package_changed_reuses_package_content_handoff() {
        use std::io::Write;
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-pkg-handoff").unwrap();
        let game = d.path().join("game");
        std::fs::create_dir_all(game.join("kiln/state")).unwrap();
        let package = d.path().join("demo.kiln");
        let write_pkg = |body: &[u8]| {
            let mut z = zip::ZipWriter::new(std::fs::File::create(&package).unwrap());
            for (name, data) in [
                ("kiln.mod.json", &br#"{"id":"demo","name":"Demo","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}"#[..]),
                ("Mod.dll", body),
                ("assets/cook.json", br#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#),
            ] {
                z.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
                z.write_all(data).unwrap();
            }
            z.finish().unwrap();
        };
        write_pkg(b"code-v1");
        let install = GameInstall {
            id: "g".into(), kind: crate::game::GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: None,
            build_id: Some("1".into()), exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Copy, source: "manual".into(),
        };
        let ((c, folder), first) = crate::mod_package::fast_read::counters::measure(|| package_content(&install, &package).unwrap());
        assert_eq!(first.zip_entries_inflated, 3);
        c.unpack(&package, &folder).unwrap();

        // Unchanged package: package_changed reuses the handoff entry without re-inflating the .kiln.
        let (why, second) = crate::mod_package::fast_read::counters::measure(|| package_changed(&package, &folder));
        assert!(why.is_none());
        assert_eq!(second.zip_entries_inflated, 0);
        assert_eq!(second.zip_whole_hashes, 0);

        // Package replaced on disk: stamp/directory hash misses and package_changed re-reads the .kiln.
        write_pkg(b"code-v2-longer");
        let (why, third) = crate::mod_package::fast_read::counters::measure(|| package_changed(&package, &folder));
        assert!(why.is_some());
        assert!(third.zip_entries_inflated >= 3);
    }

    #[test]
    fn recipe_reports_and_receipt_share_verified_hashes() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "cook-shared-hashes").unwrap();
        let mod_dir = d.path().join("mod");
        let assets = mod_dir.join("assets");
        let cooked = assets.join("cooked");
        std::fs::create_dir_all(assets.join("src")).unwrap();
        std::fs::create_dir_all(&cooked).unwrap();
        std::fs::write(assets.join("src/a.glb"), b"mesh-source").unwrap();
        std::fs::write(cooked.join("out1.bin"), b"cooked-one").unwrap();
        std::fs::write(cooked.join("out2.blob"), b"cooked-two").unwrap();
        let recipe = assets.join("cook.json");
        let recipe_bytes = br#"{"format":1,"tool":"modelcook","out":"cooked","steps":[]}"#;
        std::fs::write(&recipe, recipe_bytes).unwrap();
        let rsha = crate::hash::sha256_hex(recipe_bytes);
        let src_sha = crate::hash::sha256_hex(b"mesh-source");
        let out1_sha = crate::hash::sha256_hex(b"cooked-one");
        let out2_sha = crate::hash::sha256_hex(b"cooked-two");
        let rep_bytes = serde_json::to_vec(&serde_json::json!({
            "ok": true, "recipe_sha256": rsha,
            "sources": { "src/a.glb": src_sha },
            "outputs": [
                { "file": "cooked/out1.bin", "sha256": out1_sha },
                { "file": "cooked/out2.blob", "sha256": out2_sha },
            ]
        })).unwrap();
        let rep_sha = crate::hash::sha256_hex(&rep_bytes);
        std::fs::write(cooked.join("cook-report.json"), &rep_bytes).unwrap();
        let receipt = Receipt {
            format: 1,
            tool: "modelcook".into(),
            folder: mod_dir.to_string_lossy().into_owned(),
            recipe: "assets/cook.json".into(),
            at: String::new(),
            kiln: None,
            tool_id: None,
            files: BTreeMap::from([
                ("cooked/out1.bin".into(), out1_sha),
                ("cooked/out2.blob".into(), out2_sha.clone()),
                ("cooked/cook-report.json".into(), rep_sha),
            ]),
        };

        let ((active, ok), counts) = crate::mod_package::fast_read::counters::measure(|| {
            let mut verified = std::collections::HashMap::new();
            let active = recipe_reports_verified(&mod_dir, &recipe, "modelcook", &mut verified, 4, &|| false);
            let ok = as_made_with(&mod_dir, &receipt, &mut verified, 4, &|| false);
            (active, ok)
        });
        assert_eq!(active, ActiveReports::Current(vec![ActiveReport { tool: "modelcook".into(), kiln: None, tool_id: None }]));
        assert!(ok);
        // 1 source + 2 outputs hashed once (report itself was hashed in memory when read): 0 re-hashes for receipt.
        assert_eq!(counts.file_hashes, 3);

        // Receipt with a mismatched digest still fails even when the file is already in `verified`.
        let mut bad_receipt = receipt.clone();
        bad_receipt.files.insert("cooked/out2.blob".into(), "0".repeat(64));
        let mut verified = std::collections::HashMap::new();
        assert!(matches!(recipe_reports_verified(&mod_dir, &recipe, "modelcook", &mut verified, 4, &|| false), ActiveReports::Current(_)));
        assert!(!as_made_with(&mod_dir, &bad_receipt, &mut verified, 4, &|| false));
        assert_eq!(out2_sha.len(), 64);

        // A new file with the same name, length and modification time isn't the one we verified.
        let old = cooked.join("out2.blob");
        let modified = old.metadata().unwrap().modified().unwrap();
        std::fs::rename(&old, cooked.join("saved.blob")).unwrap();
        std::fs::write(&old, b"cooked-bad").unwrap();
        std::fs::File::options().write(true).open(&old).unwrap().set_modified(modified).unwrap();
        assert!(!as_made_with(&mod_dir, &receipt, &mut verified, 4, &|| false));
    }
}

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_stops_changes() {
    crate::proc::without_table(|g| {
        let error = cook_due_after_events(&crate::paths::DataDirs::at(&g.path), g, None, &[], &Default::default(), &mut |_| {}, &|| false).map(|_| ()).err().expect("the game could still be running");
        assert_eq!(error.code, crate::ErrorCode::ConsentRequired);
    });
}
