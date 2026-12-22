//! One launcher per data folder. A start that opens a window first takes `<data>/crucible/instance.lock` and holds it
//! for as long as it runs. When another launcher has it, this start hands over: the link or file it was started with
//! goes into that launcher's inbox, that launcher is asked to come forward (crate::peers) and, once it did, this process
//! ends. One that does not come forward in time is stuck: this start opens its own window, which says so and offers the
//! ways on ("Kiln Launcher is already running": crate::snapshot::startup, phase "elsewhere").
//!
//! The starts without a window (`--mcp`, `--selftest`, the helpers) never come here, and another data folder
//! (`KILN_DATA_DIR`) has a lock of its own.

use crate::commands::app::launcher_log;
use crate::folder::{self, Hold};
use kiln_manage::Error;
use kiln_manage::crucible::links;
use kiln_manage::launcher_peers::{self as lp, Presence, Request};
use kiln_manage::paths::DataDirs;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

/// How long the launcher that runs has to come forward.
const ANSWER_WITHIN: Duration = Duration::from_secs(4);
/// The same for one that is starting, from its own start on: its window is not there yet.
const START_WITHIN: Duration = Duration::from_secs(30);
/// How long a launcher that says nothing of itself has to let the lock go: it is on its way out (lib.rs
/// `leave_for_sure`), or older than 0.2.0-dev.32.7.
const LEAVE_WITHIN: Duration = Duration::from_secs(6);
/// How long another launcher may hold the whole folder: the first writes of a new version take a moment, a move longer.
const ALONE_WITHIN: Duration = Duration::from_secs(3);
const ASK_AGAIN: Duration = Duration::from_secs(2);
const LOOK: Duration = Duration::from_millis(100);

/// The lock, while this process is the launcher of its data folder.
pub(crate) static INSTANCE: Mutex<Option<links::Instance>> = Mutex::new(None);
static NO_ANSWER: AtomicBool = AtomicBool::new(false);
static LEAVING: AtomicBool = AtomicBool::new(false);

/// What this start was started with, queued for the launcher that runs: its file in the inbox, and how to forget the
/// copy this start still holds.
pub(crate) type Queued = (PathBuf, fn());

enum Answer {
    /// The launcher that runs came forward.
    Came,
    /// It ended: this start may be the launcher.
    Ended,
    /// It is another version: the player chooses in this start's window.
    OtherVersion,
    None,
}

/// `main`, for a start that opens a window, before Tauri. `options`: this start's own options (none for a link or a
/// file). True: open the window. False: the launcher that runs came forward and has the link or file; end this process.
pub fn entry(options: &[String]) -> bool {
    hand_over(&crate::context().package_info().version.to_string(), options)
}

pub(crate) fn hand_over(version: &str, options: &[String]) -> bool {
    let begun = Instant::now();
    let mut carries = false;
    loop {
        while folder::current().hold() == Hold::Elsewhere && begun.elapsed() < ALONE_WITHIN {
            std::thread::sleep(LOOK);
            folder::reopen();
        }
        // a folder that is held or cannot be used: the window says why, as for any start
        let Some(d) = folder::handoff_dirs() else { return true };
        match claim(&d) {
            Ok(true) => {
                crate::peers::announce(version);
                return true;
            }
            Ok(false) => {}
            Err(e) => {
                launcher_log("start", &format!("this launcher cannot tell whether another one runs: {}", e.message));
                return true;
            }
        }
        let queued = match pass_on(&d) {
            Ok(q) => q,
            Err(e) => {
                launcher_log("start", &format!("could not hand over to the launcher that runs: {}", e.message));
                return true;
            }
        };
        carries |= !queued.is_empty();
        // options say how this start's window is to be drawn: the player wants this one, so its window asks
        if !carries && options.iter().any(|a| a != "--deck") {
            return true;
        }
        // held no longer than this: the launcher that runs may need the folder alone (its first writes)
        folder::current().release_lock();
        let peers = lp::peers_dir(&lp::default_base(), &d.root);
        let answer = ask(&d, &peers, &queued, (!carries).then_some(version));
        if let Answer::Came = answer {
            return false;
        }
        // what still waits in the inbox is read there by the launcher; what the other one took before it got stuck or
        // ended stays with this start
        for (_, forget) in queued.iter().filter(|(file, _)| file.exists()) {
            forget();
        }
        folder::reopen();
        match answer {
            Answer::Ended => continue,
            Answer::None => NO_ANSWER.store(true, Ordering::SeqCst),
            _ => {}
        }
        return true;
    }
}

/// Takes the lock. False: another launcher has it.
fn claim(d: &DataDirs) -> Result<bool, Error> {
    let mut own = INSTANCE.lock().unwrap_or_else(|e| e.into_inner());
    if own.is_none() {
        *own = links::acquire_instance(d)?;
    }
    Ok(own.is_some())
}

fn pass_on(d: &DataDirs) -> Result<Vec<Queued>, Error> {
    let mut out = Vec::new();
    out.extend(crate::commands::crucible::pass_on(d)?);
    out.extend(crate::commands::nexus::pass_on(d)?);
    out.extend(crate::mod_files::pass_on(d)?);
    Ok(out)
}

/// The launchers with a window for this data folder, the one that runs longest first (the others wait beside it).
fn others(peers: &Path) -> Vec<Presence> {
    let mut all = lp::present(peers);
    all.retain(|p| p.pid != std::process::id());
    all.sort_by_key(|p| (kiln_manage::util::parse_rfc3339(&p.started), p.pid));
    all
}

/// Asks the launcher that runs to come forward. `only`: a start with nothing to hand over asks only its own version
/// (a newer download started by hand is the player wanting that one).
fn ask(d: &DataDirs, peers: &Path, queued: &[Queued], only: Option<&str>) -> Answer {
    let begun = Instant::now();
    let mut asked: Vec<u32> = Vec::new();
    let mut last: Option<Instant> = None;
    loop {
        if matches!(links::find_instance(d), Ok(links::Found::Free(_))) {
            return Answer::Ended;
        }
        if asked.iter().any(|&pid| lp::answered(peers, pid) == Some(Request::Show)) {
            return Answer::Came;
        }
        let all = others(peers);
        let to: Vec<&Presence> = all.iter().filter(|p| only.is_none_or(|v| v == p.version)).collect();
        if to.is_empty() && !all.is_empty() {
            return Answer::OtherVersion;
        }
        // one without a presence is never asked, but it reads its inbox and comes forward for what it finds there
        if to.is_empty() && !queued.is_empty() && queued.iter().all(|(file, _)| !file.exists()) {
            return Answer::Came;
        }
        if waited_enough(begun.elapsed(), to.first().map(|p| age(p))) {
            for pid in asked {
                lp::withdraw(peers, pid);
            }
            return Answer::None;
        }
        // in turn: when the first is stuck, a second one that already says so comes forward instead of a third window
        if !to.is_empty() && last.is_none_or(|t| t.elapsed() >= ASK_AGAIN) {
            let next = to.iter().find(|p| !asked.contains(&p.pid)).or(to.first()).map(|p| p.pid);
            if let Some(pid) = next {
                last = Some(Instant::now());
                if crate::peers::ask_to_show(peers, pid).is_ok() && !asked.contains(&pid) {
                    asked.push(pid);
                }
            }
        }
        std::thread::sleep(LOOK);
    }
}

/// How long ago a launcher started (None: its clock says nothing useful).
fn age(p: &Presence) -> Option<Duration> {
    let secs = kiln_manage::util::now_unix() - kiln_manage::util::parse_rfc3339(&p.started)?;
    u64::try_from(secs).ok().map(Duration::from_secs)
}

/// Whether a start waited long enough for the launcher that runs. `other`: that launcher's age ([`age`]); None: it says
/// nothing of itself.
fn waited_enough(waited: Duration, other: Option<Option<Duration>>) -> bool {
    match other {
        None => waited >= LEAVE_WITHIN,
        Some(age) => waited >= ANSWER_WITHIN && (waited >= START_WITHIN || age.is_none_or(|a| a >= START_WITHIN)),
    }
}

/// The start's gate (crate::snapshot::startup): another launcher runs with the data folder `root`. Else this process
/// has the lock from now on, if there is one.
pub fn another(root: &Path) -> bool {
    let mut own = INSTANCE.lock().unwrap_or_else(|e| e.into_inner());
    if own.is_some() {
        return false;
    }
    match links::find_instance(&DataDirs::at(root)) {
        Ok(links::Found::Running) => true,
        Ok(links::Found::Free(i)) => {
            *own = i;
            false
        }
        Err(_) => false,
    }
}

/// The launcher that runs was asked to come forward before this window opened, and did not.
pub fn no_answer() -> bool {
    NO_ANSWER.load(Ordering::SeqCst)
}

/// At exit: this process takes nothing more from the inboxes, so a link that arrives now is the next launcher's. The
/// lock goes with the process.
pub fn leave() {
    LEAVING.store(true, Ordering::SeqCst);
}

pub fn leaving() -> bool {
    LEAVING.load(Ordering::SeqCst)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::process::{Child, Command, Stdio};
    use std::sync::Arc;

    const PACK: &str = "kiln://crucible/H7QK-3MZP";
    const MOD: &str = "kiln://mod?url=https%3A%2F%2Fgithub.com%2Fme%2Fnight-owl%2Freleases%2Flatest%2Fdownload%2Fnight-owl.kiln";

    /// A launcher without a window, in a process of its own: everything `main` and the start's gate do about other
    /// launchers, on the real locks, inboxes and requests. `<desk>/said` has what it did.
    #[test]
    #[ignore = "child process: a launcher, started by the tests below"]
    fn a_launcher() {
        let desk = PathBuf::from(std::env::var_os("KILN_TEST_DESK").unwrap());
        let var = |v: &str| std::env::var(v).ok();
        let version = var("KILN_TEST_VERSION").unwrap();
        let root = PathBuf::from(var("KILN_TEST_DATA").unwrap());
        let me = std::process::id();
        let say = |what: &str| {
            use std::io::Write;
            let mut f = std::fs::File::options().create(true).append(true).open(desk.join("said")).unwrap();
            f.write_all(format!("{me} {what}\n").as_bytes()).unwrap();
        };
        folder::replace(Arc::new(folder::Folder::open(kiln_manage::paths::DataEnv { kiln_data_dir: Some(root.clone().into()), ..Default::default() })));
        let _gate = crate::snapshot::startup::TestGate::preparing();
        if let Some(link) = var("KILN_TEST_LINK") {
            crate::commands::crucible::link_entry(&link);
        }
        let options: Vec<String> = var("KILN_TEST_OPTION").into_iter().collect();
        if !hand_over(&version, &options) {
            return say("ended");
        }
        let _ = crate::snapshot::startup::start(&root, &version, "dev", None);
        let gate = crate::snapshot::startup::status();
        say(&format!("window {}{}", gate.phase, if gate.no_answer { ", no answer" } else { "" }));
        crate::peers::announce(&version);
        let told = |what: &str| std::fs::read_to_string(desk.join(what)).is_ok_and(|t| t == me.to_string());
        std::thread::scope(|s| {
            s.spawn(|| crate::peers::serve(|peers, req, _| if !told("stuck") {
                lp::answer(&peers, me, req).unwrap();
                say("came forward");
            }));
            while !told("leave") {
                if gate.phase == "ready" && !told("stuck") {
                    for link in crate::commands::crucible::test_links() {
                        say(&format!("link {link}"));
                    }
                }
                std::thread::sleep(LOOK);
            }
            leave();
            crate::peers::leaving();
        });
        // the rest of an exit takes a while
        std::thread::sleep(Duration::from_secs(1));
    }

    struct Desk {
        at: PathBuf,
        started: Vec<Child>,
    }

    impl Desk {
        fn new(tag: &str) -> Desk {
            let at = std::env::temp_dir().join(format!("kl-instance-{tag}-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&at);
            std::fs::create_dir_all(at.join("run")).unwrap();
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                std::fs::set_permissions(at.join("run"), std::fs::Permissions::from_mode(0o700)).unwrap();
            }
            Desk { at, started: Vec::new() }
        }

        fn command(&self, link: Option<&str>) -> Command {
            let mut c = Command::new(std::env::current_exe().unwrap());
            c.args(["--exact", "instance::tests::a_launcher", "--ignored"]).stdout(Stdio::null()).stderr(Stdio::null())
                .env("KILN_TEST_DESK", &self.at).env("KILN_TEST_DATA", self.at.join("data")).env("KILN_TEST_VERSION", "0.2.0-dev.1")
                .env("XDG_RUNTIME_DIR", self.at.join("run")).env("TMP", self.at.join("run")).env("TEMP", self.at.join("run"));
            if let Some(link) = link {
                c.env("KILN_TEST_LINK", link);
            }
            c
        }

        fn start(&mut self, c: &mut Command) -> u32 {
            let child = c.spawn().unwrap();
            let pid = child.id();
            self.started.push(child);
            pid
        }

        fn click(&mut self, link: Option<&str>) -> u32 {
            let mut c = self.command(link);
            self.start(&mut c)
        }

        /// What the launchers did, one `<pid> <what>` a line.
        fn said(&self) -> Vec<String> {
            std::fs::read_to_string(self.at.join("said")).unwrap_or_default().lines().map(str::to_string).collect()
        }

        fn count(&self, what: &str) -> usize {
            self.said().iter().filter(|l| l.split_once(' ').is_some_and(|(_, w)| w == what)).count()
        }

        #[track_caller]
        fn until(&self, what: &str, n: usize) {
            let end = Instant::now() + Duration::from_secs(60);
            while self.count(what) < n {
                assert!(Instant::now() < end, "{n} x {what:?}: {:#?}", self.said());
                std::thread::sleep(LOOK);
            }
        }

        #[track_caller]
        fn does(&self, pid: u32, what: &str) {
            let end = Instant::now() + Duration::from_secs(60);
            while !self.said().contains(&format!("{pid} {what}")) {
                assert!(Instant::now() < end, "{pid} {what:?}: {:#?}", self.said());
                std::thread::sleep(LOOK);
            }
        }

        fn tell(&self, pid: u32, what: &str) {
            std::fs::write(self.at.join(what), pid.to_string()).unwrap();
        }

        /// `pid` started long ago.
        fn age(&self, pid: u32) {
            let file = std::fs::read_dir(self.at.join("run/kiln-launcher")).unwrap().flatten()
                .map(|e| e.path().join(format!("{pid}.json"))).find(|p| p.exists()).unwrap();
            let mut p: Presence = serde_json::from_slice(&std::fs::read(&file).unwrap()).unwrap();
            p.started = "2026-01-01T00:00:00Z".into();
            std::fs::write(file, serde_json::to_vec(&p).unwrap()).unwrap();
        }
    }

    impl Drop for Desk {
        fn drop(&mut self) {
            for c in &mut self.started {
                let _ = c.kill();
                let _ = c.wait();
            }
            let _ = std::fs::remove_dir_all(&self.at);
        }
    }

    /// Quick clicks, on a data folder no launcher has used: one window, and it gets every link once.
    #[test]
    fn starts_at_the_same_moment_leave_one_window_with_every_link() {
        for links in [&[None, None][..], &[Some(PACK), Some(MOD)], &[None; 5], &[Some(PACK), Some(MOD), Some("kiln://later"), Some(PACK), None]] {
            let mut d = Desk::new("race");
            for link in links {
                d.click(*link);
            }
            d.until("ended", links.len() - 1);
            d.until("window ready", 1);
            let wanted = |l: &str| links.iter().flatten().filter(|k| **k == l).count();
            for link in [PACK, MOD] {
                d.until(&format!("link {link}"), wanted(link));
            }
            d.until(&format!("link {}", links::UNKNOWN), wanted("kiln://later"));
            std::thread::sleep(Duration::from_secs(1));
            let windows = d.said().iter().filter(|l| l.contains(" window ")).count();
            let got = d.said().iter().filter(|l| l.contains(" link ")).count();
            assert_eq!((windows, got), (1, links.iter().flatten().count()), "{links:?}: {:#?}", d.said());
        }
    }

    #[test]
    fn a_later_start_brings_the_launcher_that_runs_forward_and_ends() {
        let mut d = Desk::new("later");
        let first = d.click(None);
        d.does(first, "window ready");
        let again = d.click(None);
        d.does(again, "ended");
        d.does(first, "came forward");
        // a link goes to the launcher that runs, whatever its version
        let link = d.command(Some(PACK)).env("KILN_TEST_VERSION", "0.2.0-dev.2").spawn().unwrap();
        let id = link.id();
        d.started.push(link);
        d.does(id, "ended");
        d.does(first, &format!("link {PACK}"));
        // another version, or one to be drawn another way, is what the player started: its window asks
        for (var, value) in [("KILN_TEST_VERSION", "0.2.0-dev.2"), ("KILN_TEST_OPTION", "--software-render")] {
            let mut c = d.command(None);
            let other = d.start(c.env(var, value));
            d.does(other, "window elsewhere");
        }
        // another data folder is another launcher
        let mut c = d.command(None);
        c.env("KILN_TEST_DATA", d.at.join("other data"));
        let other = d.start(&mut c);
        d.does(other, "window ready");
    }

    /// The window that says so comes within seconds, and the next click brings that one forward: never a third.
    #[test]
    fn a_stuck_launcher_is_said_once() {
        let mut d = Desk::new("stuck");
        let first = d.click(None);
        d.does(first, "window ready");
        d.age(first);
        d.tell(first, "stuck");
        let clicked = Instant::now();
        let second = d.click(Some(PACK));
        d.does(second, "window elsewhere, no answer");
        assert!(clicked.elapsed() >= ANSWER_WITHIN && clicked.elapsed() < ANSWER_WITHIN * 4, "{:?}", clicked.elapsed());
        let third = d.click(Some(MOD));
        d.does(third, "ended");
        d.does(second, "came forward");
        // it goes on: the links waited for it
        d.tell(0, "stuck");
        d.does(first, &format!("link {PACK}"));
        d.does(first, &format!("link {MOD}"));
        assert_eq!(d.said().iter().filter(|l| l.contains(" link ")).count(), 2, "{:#?}", d.said());
    }

    /// A restart, or a click while the launcher closes: the next one waits for the lock instead of asking.
    #[test]
    fn a_start_while_the_launcher_closes_is_the_next_launcher() {
        let mut d = Desk::new("leaving");
        let first = d.click(None);
        d.does(first, "window ready");
        d.tell(first, "leave");
        std::thread::sleep(Duration::from_millis(500));
        let next = d.click(Some(PACK));
        d.does(next, "window ready");
        d.does(next, &format!("link {PACK}"));
        assert_eq!(d.said().iter().filter(|l| l.contains(" link ")).count(), 1, "{:#?}", d.said());
    }

    #[test]
    fn a_launcher_that_is_still_starting_is_given_longer() {
        let s = Duration::from_secs;
        assert!(!waited_enough(s(5), None) && waited_enough(s(6), None));
        assert!(!waited_enough(s(3), Some(Some(s(500)))) && waited_enough(s(4), Some(Some(s(500)))));
        assert!(!waited_enough(s(10), Some(Some(s(29)))) && waited_enough(s(10), Some(Some(s(30)))));
        // a clock that was set back never makes it wait for good
        assert!(!waited_enough(s(3), Some(None)) && waited_enough(s(4), Some(None)));
        assert!(waited_enough(s(30), Some(Some(s(1)))));
    }
}
