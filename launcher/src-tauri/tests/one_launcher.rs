//! One launcher per data folder, with the real program: several launchers started at once, as quick clicks on a web page
//! or on the menu entry do. Each test has its own home, data and runtime folders and, on Linux, its own X server (Xvfb,
//! no Wayland, no D-Bus), so nothing of the person who runs it is read, written or shown. No kiln:// registration is
//! made (`KILN_CRUCIBLE_DEV`). Ignored in ordinary runs, because they open windows (Linux: Xvfb; Windows: a session
//! with a desktop):
//!
//!     cargo test -p kiln-launcher --test one_launcher -- --ignored --test-threads 1
//!
//! The rules themselves, without a window, are tested in src/instance.rs on every system.
#![cfg(any(target_os = "linux", windows))]

use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

const PACK: &str = "kiln://crucible/H7QK-3MZP";
const MOD: &str = "kiln://mod?url=https%3A%2F%2Fgithub.com%2Fme%2Fnight-owl%2Freleases%2Flatest%2Fdownload%2Fnight-owl.kiln";
/// No launcher knows this form.
const NEWER: &str = "kiln://crucible/one/two/three";

/// A home of its own, and the launchers started in it: they end with it.
struct Desk {
    root: PathBuf,
    display: Option<(Child, String)>,
    started: Vec<Child>,
}

impl Desk {
    fn new(tag: &str) -> Desk {
        let root = std::env::temp_dir().join(format!("kl-one-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        for d in ["home", "run", "tmp", "data", "config", "state", "cache"] {
            std::fs::create_dir_all(root.join(d)).unwrap();
        }
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(root.join("run"), std::fs::Permissions::from_mode(0o700)).unwrap();
        }
        let display = cfg!(target_os = "linux").then(xvfb);
        Desk { root, display, started: Vec::new() }
    }

    fn data(&self) -> PathBuf {
        self.root.join("data").join(if cfg!(windows) { "Kiln" } else { "kiln" })
    }

    fn command(&self, args: &[&str]) -> Command {
        let mut c = Command::new(env!("CARGO_BIN_EXE_kiln-launcher"));
        let at = |d: &str| self.root.join(d);
        if let Some((_, display)) = &self.display {
            c.env_clear().env("PATH", std::env::var_os("PATH").unwrap_or_default()).env("DISPLAY", display)
                .env("GDK_BACKEND", "x11").env("DBUS_SESSION_BUS_ADDRESS", "unix:path=/nonexistent").env("NO_AT_BRIDGE", "1")
                .env("LANG", "C.UTF-8");
        }
        c.args(args).env("HOME", at("home")).env("USERPROFILE", at("home")).env("XDG_DATA_HOME", at("data"))
            .env("LOCALAPPDATA", at("data")).env("APPDATA", at("config")).env("XDG_CONFIG_HOME", at("config"))
            .env("XDG_STATE_HOME", at("state")).env("XDG_CACHE_HOME", at("cache")).env("XDG_RUNTIME_DIR", at("run"))
            .env("TMPDIR", at("tmp")).env("TEMP", at("tmp")).env("TMP", at("tmp"))
            .env("KILN_CRUCIBLE_DEV", "api=http://127.0.0.1:9/kiln/crucible/api/v1 cdn=http://127.0.0.1:9/cdn")
            .stdin(Stdio::null()).stdout(self.output()).stderr(self.output());
        c
    }

    /// What the launchers print, for a test that fails.
    fn output(&self) -> std::fs::File {
        std::fs::File::options().create(true).append(true).open(self.root.join("output.txt")).unwrap()
    }

    fn start(&mut self, args: &[&str]) -> u32 {
        let child = self.command(args).spawn().expect("the launcher starts");
        let pid = child.id();
        self.started.push(child);
        pid
    }

    /// The launchers that still run.
    fn running(&mut self) -> Vec<u32> {
        self.started.iter_mut().filter_map(|c| c.try_wait().unwrap().is_none().then(|| c.id())).collect()
    }

    /// Waits until as many launchers run as `n` (at most `within`), then looks again after a moment: it stays so.
    fn settle(&mut self, n: usize, within: Duration) -> Vec<u32> {
        let until = Instant::now() + within;
        while self.running().len() != n && Instant::now() < until {
            std::thread::sleep(Duration::from_millis(100));
        }
        std::thread::sleep(Duration::from_secs(2));
        self.running()
    }

    fn log(&self) -> String {
        std::fs::read_to_string(self.data().join("logs/launcher.log")).unwrap_or_default()
    }

    /// How many kiln:// links the launchers' windows were given, by launcher.log.
    fn links(&self) -> usize {
        self.log().lines().map(|l| {
            if l.contains("links: the link this launcher was started with goes to the window") { return 1; }
            l.split("links: ").nth(1).and_then(|m| m.split_once(" Kiln link(s) arrived from another start"))
                .and_then(|(n, _)| n.parse().ok()).unwrap_or(0)
        }).sum()
    }

    fn wait_for(&self, what: &str, within: Duration, done: impl Fn(&Desk) -> bool) {
        let until = Instant::now() + within;
        while !done(self) {
            assert!(Instant::now() < until, "{what}\n{}", self.log());
            std::thread::sleep(Duration::from_millis(100));
        }
    }

    /// A launcher whose window is up.
    fn first(&mut self) -> u32 {
        let pid = self.start(&[]);
        self.wait_for("the first launcher never started", Duration::from_secs(60), |d| d.log().contains("Kiln Launcher"));
        std::thread::sleep(Duration::from_secs(2));
        assert_eq!(self.running(), [pid]);
        pid
    }
}

impl Drop for Desk {
    fn drop(&mut self) {
        let ended: Vec<_> = self.started.iter_mut().map(|c| c.try_wait().ok().flatten().map(|s| s.to_string())).collect();
        for c in &mut self.started {
            let _ = c.kill();
            let _ = c.wait();
        }
        if let Some((x, _)) = &mut self.display {
            let _ = x.kill();
            let _ = x.wait();
        }
        if std::thread::panicking() {
            let output = std::fs::read(self.root.join("output.txt")).unwrap_or_default();
            eprintln!("launchers that ended by themselves: {ended:?}\ntheir output:\n{}\nlauncher.log:\n{}", String::from_utf8_lossy(&output), self.log());
        }
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

/// An X server of the test's own; it picks a free display.
fn xvfb() -> (Child, String) {
    use std::io::BufRead;
    let mut x = Command::new("Xvfb").args(["-displayfd", "1", "-screen", "0", "1280x800x24", "-nolisten", "tcp"])
        .stdin(Stdio::null()).stdout(Stdio::piped()).stderr(Stdio::null()).spawn().expect("Xvfb (the package xvfb)");
    let mut n = String::new();
    std::io::BufReader::new(x.stdout.take().unwrap()).read_line(&mut n).unwrap();
    (x, format!(":{}", n.trim()))
}

const START: Duration = Duration::from_secs(45);

/// The clicks land at the same moment and no launcher runs yet, on a data folder nothing has used.
fn at_once(tag: &str, starts: &[&[&str]]) {
    let mut d = Desk::new(tag);
    for args in starts {
        d.start(args);
    }
    let left = d.settle(1, START);
    assert_eq!(left.len(), 1, "{} launchers started at once left {} windows", starts.len(), left.len());
    let links = starts.iter().filter(|a| !a.is_empty()).count();
    d.wait_for(&format!("the window did not get the {links} link(s)"), Duration::from_secs(10), |d| d.links() >= links);
    assert_eq!(d.links(), links, "each link once");
}

#[test]
#[ignore = "opens real windows (see the top of this file)"]
fn two_starts_at_once_leave_one_window() {
    at_once("two", &[&[], &[]]);
}

#[test]
#[ignore = "opens real windows (see the top of this file)"]
fn two_links_at_once_leave_one_window_with_both() {
    at_once("two-links", &[&["--link", PACK], &["--link", MOD]]);
}

#[test]
#[ignore = "opens real windows (see the top of this file)"]
fn five_starts_at_once_leave_one_window() {
    at_once("five", &[&[], &[], &[], &[], &[]]);
}

#[test]
#[ignore = "opens real windows (see the top of this file)"]
fn five_starts_with_links_at_once_leave_one_window_with_every_link() {
    at_once("five-links", &[&["--link", PACK], &["--link", MOD], &["--link", NEWER], &["--link", PACK], &[]]);
}

/// The report this file comes from: a launcher runs, and each click on a link it does not know opened one more window.
#[test]
#[ignore = "opens real windows (see the top of this file)"]
fn clicks_and_starts_while_a_launcher_runs_open_no_other_window() {
    let mut d = Desk::new("running");
    let first = d.first();
    for args in [&["--link", NEWER][..], &["--link", PACK], &[], &["--link", NEWER]] {
        d.start(args);
        assert_eq!(d.settle(1, Duration::from_secs(10)), [first], "{args:?}");
    }
    d.wait_for("the links", Duration::from_secs(10), |d| d.links() >= 3);
    assert_eq!(d.links(), 3);
    assert!(d.log().contains("asked this window to come forward"), "{}", d.log());
}

/// A second data folder is a second launcher; the starts without a window neither wait for a launcher nor stop it.
#[test]
#[ignore = "opens real windows (see the top of this file)"]
fn another_data_folder_and_starts_without_a_window_are_left_alone() {
    let mut d = Desk::new("others");
    let first = d.first();
    let other = d.root.join("other data");
    let second = d.command(&[]).env("KILN_DATA_DIR", &other).spawn().unwrap();
    let id = second.id();
    d.started.push(second);
    d.wait_for("the launcher with its own data folder never started", START, |_| log_of(&other).contains("Kiln Launcher"));
    assert_eq!(d.settle(2, Duration::from_secs(5)), [first, id]);
    // the assistants' bridge ends with its input, the self-test with its report
    for args in [&["--mcp"][..], &["--selftest"]] {
        let mut c = d.command(args).spawn().unwrap();
        let until = Instant::now() + Duration::from_secs(60);
        while c.try_wait().unwrap().is_none() {
            assert!(Instant::now() < until, "{args:?} did not end");
            std::thread::sleep(Duration::from_millis(100));
        }
    }
    assert_eq!(d.running(), [first, id]);
    assert!(!d.log().contains("asked this window to come forward"), "{}", d.log());
}

fn log_of(data: &Path) -> String {
    std::fs::read_to_string(data.join("logs/launcher.log")).unwrap_or_default()
}

/// The launcher that runs is stuck: quick clicks say so in one window of their own within seconds, and the next click
/// brings that window forward instead of opening a third.
#[cfg(target_os = "linux")]
#[test]
#[ignore = "opens real windows (see the top of this file)"]
fn a_stuck_launcher_gets_one_window_that_says_so() {
    let mut d = Desk::new("stuck");
    let first = d.first();
    assert!(Command::new("kill").args(["-STOP", &first.to_string()]).status().unwrap().success());
    // a launcher that started just now is given longer: this one runs for a while
    std::thread::sleep(Duration::from_secs(30));
    let clicked = Instant::now();
    for _ in 0..3 {
        d.start(&["--link", PACK]);
    }
    d.wait_for("the second launcher never said why it waits", Duration::from_secs(15), |d| d.log().contains("waits: another Kiln Launcher"));
    assert!(clicked.elapsed() < Duration::from_secs(12), "{:?}", clicked.elapsed());
    let two = d.settle(2, Duration::from_secs(12));
    assert!(two.len() == 2 && two[0] == first, "{two:?}");
    d.start(&["--link", PACK]);
    std::thread::sleep(Duration::from_secs(1));
    assert_eq!(d.settle(2, Duration::from_secs(12)), two);
    assert!(Command::new("kill").args(["-CONT", &first.to_string()]).status().unwrap().success());
    // it goes on: the links are its own
    d.wait_for("the links", Duration::from_secs(10), |d| d.links() >= 2);
}
