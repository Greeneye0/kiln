//! "Open folder" / "Show in folder" (`app_open_path`) and "Open <file>" (`app_open_file`): what the desktop is handed
//! for a path, and how.
//!
//! Windows Explorer opens the player's Documents folder for any path it cannot resolve: a `\\?\` verbatim prefix, a
//! path with `/` in it (`C:\Games\Enshrouded/kiln/plugins/perfdiag.dll`), a relative path, a file it is asked to open
//! as a folder. So the path is made absolute (joined onto the game folder when the front end sends a game-relative
//! one), written with `\` and without the verbatim prefix, and checked: a file is shown selected in its folder
//! (`explorer /select,"<file>"`), a missing path opens its nearest existing parent folder, nothing at all is an error
//! (never Documents). On Linux (also with the game under Proton: the paths are the host's) a file is shown with the
//! file manager's `org.freedesktop.FileManager1.ShowItems` when one answers, else its folder opens with xdg-open; a
//! folder opens with xdg-open. Since kiln#164 (Bazzite KDE: "Open folder" did nothing, and nothing said why) the end of
//! each is waited for, a failed one is followed by the next ([`openers`]: kde-open on KDE, then gio), launcher.log
//! says what each did, and the player sees the error when none of them showed it. They start with the session's
//! environment, not the AppImage's (kiln_manage::hostenv::desktop_command). An exit with 0 is "opened" only where the
//! file manager itself answered (ShowItems over D-Bus); xdg-open, kde-open and gio exit 0 once they handed the folder
//! on, whether or not a window then opened (0.2.0-dev.32 on Bazzite: "xdg-open: opened" and nothing appeared), so
//! that is "started".
//!
//! "Open <file>" ([`Ask::Open`], 0.2.0-dev.32.1; Dark-Thoughts on Bazzite KDE: "Open extended.mod.json" showed the file
//! in Dolphin, the button says open) opens the file itself in the desktop's default app for its type: on Linux
//! xdg-open, kde-open/kde-open5 (KDE) and gio open with the file, on Windows ShellExecuteEx "open" (not
//! `explorer /select`), on macOS `open`. When no app took it (none is set for the type, or each failed) the file is
//! shown selected in its folder the way "Show in folder" ([`Ask::Show`]) shows it, and the player is told so. Windows
//! is the exception for a type with no app: its "open" then asks which app to use ("How do you want to open this?",
//! as a double-click in Explorer does) and that is no error to ShellExecuteEx, so the folder is shown only when the call
//! fails. Only settings and text files are opened in an app ([`opens_in_app`]): the path comes from the window.

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::time::Duration;

/// What the desktop opens.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Target {
    /// A folder: opened.
    Folder(PathBuf),
    /// A file: its folder opened with it selected ([`Ask::Show`]), or the file in its app ([`Ask::Open`]).
    File(PathBuf),
}

/// `\\?\C:\x` -> `C:\x`, `\\?\UNC\srv\x` -> `\\srv\x`; `/` -> `\`; runs of `\` -> one (a UNC path keeps its leading
/// `\\`); `.` parts dropped, `..` taken back; no trailing `\` (except a drive root, `C:\`).
pub fn windows_form(s: &str) -> String {
    let s = s.trim().replace('/', "\\");
    let (lead, rest) = if let Some(r) = s.strip_prefix(r"\\?\UNC\") {
        (r"\\", r)
    } else if let Some(r) = s.strip_prefix(r"\\?\") {
        ("", r)
    } else if let Some(r) = s.strip_prefix(r"\\.\") {
        ("", r)
    } else if let Some(r) = s.strip_prefix(r"\\") {
        (r"\\", r)
    } else if let Some(r) = s.strip_prefix('\\') {
        ("\\", r)
    } else {
        ("", s.as_str())
    };
    let mut parts: Vec<&str> = Vec::new();
    for p in rest.split('\\') {
        match p {
            "" | "." => {}
            ".." if parts.last().is_some_and(|l| is_drive(l)) => {} // nothing above a drive root
            ".." if parts.last().is_some_and(|l| *l != "..") => {
                parts.pop();
            }
            p => parts.push(p),
        }
    }
    let mut out = format!("{lead}{}", parts.join("\\"));
    if parts.len() == 1 && lead.is_empty() && is_drive(parts[0]) {
        out.push('\\'); // `C:` alone is the drive's current folder, `C:\` its root
    }
    out
}

fn is_drive(p: &str) -> bool {
    let b = p.as_bytes();
    b.len() == 2 && b[0].is_ascii_alphabetic() && b[1] == b':'
}

/// A Windows path is absolute: `C:\x` or `\\server\share`.
pub fn windows_absolute(s: &str) -> bool {
    let b = s.as_bytes();
    s.starts_with(r"\\") || (b.len() >= 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && b[2] == b'\\')
}

/// The path the front end means: `path`, joined onto `base` (the game folder) when it is relative, in the platform's
/// form (Windows: [`windows_form`]; elsewhere `.`/`..`/`//` cleaned lexically). None: no absolute path comes of it.
pub fn absolute(base: Option<&str>, path: &str, windows: bool) -> Option<PathBuf> {
    let path = path.trim();
    let base = base.map(str::trim).filter(|b| !b.is_empty());
    if windows {
        let p = windows_form(path);
        let full = if windows_absolute(&p) {
            p
        } else {
            let b = windows_form(base?);
            if p.is_empty() { b } else { windows_form(&format!("{b}\\{p}")) }
        };
        return windows_absolute(&full).then(|| PathBuf::from(full));
    }
    let p = Path::new(path);
    let full = if p.is_absolute() {
        p.to_path_buf()
    } else {
        let b = Path::new(base?);
        if path.is_empty() { b.to_path_buf() } else { b.join(p) }
    };
    let clean = unix_clean(&full);
    clean.is_absolute().then_some(clean)
}

fn unix_clean(p: &Path) -> PathBuf {
    use std::path::Component;
    let mut out = PathBuf::new();
    for c in p.components() {
        match c {
            Component::CurDir => {}
            Component::ParentDir => {
                if !out.pop() {
                    out.push(c);
                }
            }
            c => out.push(c),
        }
    }
    out
}

/// What to open for an absolute path: the file or folder itself, else the nearest existing parent folder. None:
/// nothing on the way up exists (a drive that is gone).
pub fn target(p: &Path) -> Option<Target> {
    match std::fs::metadata(p) {
        Ok(m) if m.is_dir() => return Some(Target::Folder(p.to_path_buf())),
        Ok(_) => return Some(Target::File(p.to_path_buf())),
        Err(_) => {}
    }
    p.ancestors().skip(1).find(|a| !a.as_os_str().is_empty() && a.is_dir()).map(|a| Target::Folder(a.to_path_buf()))
}

/// Explorer's command line after `explorer` (written raw: Explorer parses its own, `/select,"C:\a b\c.dll"`).
pub fn explorer_line(t: &Target) -> String {
    match t {
        // a drive root (`C:\`) unquoted: `"C:\"` would end in an escaped quote
        Target::Folder(p) if p.to_string_lossy().ends_with('\\') => p.display().to_string(),
        Target::Folder(p) => format!("\"{}\"", p.display()),
        Target::File(p) => format!("/select,\"{}\"", p.display()),
    }
}

/// `file://` URI of an absolute Unix path (the FileManager1 interface takes URIs).
pub fn file_uri(p: &Path) -> String {
    let mut out = String::from("file://");
    for &b in p.as_os_str().as_encoded_bytes() {
        if b.is_ascii_alphanumeric() || b"/-._~".contains(&b) {
            out.push(b as char);
        } else {
            out.push_str(&format!("%{b:02X}"));
        }
    }
    out
}

/// What the player asked for: the button's words.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Ask {
    /// "Open folder", "Show in folder" (`app_open_path`): a folder opens, a file is shown selected in its folder.
    Show,
    /// "Open <file>" (`app_open_file`): a file opens in the desktop's default app for its type; when no app took it
    /// (none is set for the type, or each opener failed) it is shown selected in its folder instead. A folder (or a
    /// file that is gone: its nearest folder) opens as with [`Ask::Show`].
    Open,
}

/// Whose openers: the platform the launcher runs on ([`Desktop::this`]); the tests ask for each on any host.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Desktop {
    /// Linux (also with the game under Proton: the paths are the host's): the freedesktop openers, with kde-open and
    /// kde-open5 in a Plasma session (`kde`, [`kde_session`]).
    Free { kde: bool },
    Windows,
    Mac,
}

impl Desktop {
    /// The desktop the launcher runs on.
    pub fn this() -> Desktop {
        if cfg!(windows) {
            Desktop::Windows
        } else if cfg!(target_os = "macos") {
            Desktop::Mac
        } else {
            Desktop::Free { kde: kde_session(std::env::var("XDG_CURRENT_DESKTOP").ok().as_deref(), std::env::var("KDE_FULL_SESSION").ok().as_deref()) }
        }
    }
}

/// How one opener is run ([`run_opener`]).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Run {
    /// A program with its arguments (Linux, macOS), started with the session's environment
    /// (kiln_manage::hostenv::desktop_command); its end is waited for up to [`Opener::wait`].
    Program(&'static str, Vec<OsString>),
    /// Windows: `explorer` with its own command line ([`explorer_line`]); started, never waited for (Explorer's exit
    /// code is the same whether it showed the target or not).
    Explorer(String),
    /// Windows: ShellExecuteEx's "open" of the file, without the shell's error dialogs: the default app for the file's
    /// type starts. A type with no app is not an error to it: Windows asks which app to use (see `windows::shell_open`).
    ShellOpen(PathBuf),
}

/// One opener the desktop is asked to show a target with, and how long its end is waited for.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Opener {
    /// What launcher.log and the error call it.
    pub label: &'static str,
    pub run: Run,
    pub wait: Duration,
    /// Its exit with 0 is the file manager's own answer (a D-Bus call to it): [`Ended::Opened`]. Otherwise an exit with
    /// 0 only says the target was handed on: [`Ended::Started`].
    pub answers: bool,
}

/// Is this a KDE Plasma session: `XDG_CURRENT_DESKTOP` names KDE (a `:` list), or `KDE_FULL_SESSION` is set.
pub fn kde_session(current_desktop: Option<&str>, kde_full_session: Option<&str>) -> bool {
    current_desktop.is_some_and(|d| d.split(':').any(|x| x.trim().eq_ignore_ascii_case("kde")))
        || kde_full_session.is_some_and(|v| !v.trim().is_empty())
}

/// What is asked to show `t` as asked on desktop `d`, in order, until one of them does (kiln#164: one that failed was
/// never seen).
///
/// - Linux, a file shown in its folder: the file manager over D-Bus (`org.freedesktop.FileManager1.ShowItems`, it shows
///   the file selected), then its folder as a folder is. A folder: `xdg-open`; on KDE then `kde-open` (Plasma 6) and
///   `kde-open5` (Plasma 5), which xdg-open itself calls there; then GLib's `gio open`. A file opened: the same three
///   with the file (the desktop's default app for its type).
/// - Windows: ShellExecuteEx "open" of a file opened; Explorer for a folder, and `/select` for a file shown.
/// - macOS: `open <file>`, `open -R <file>` (Finder, selected), `open <folder>`.
pub fn openers(t: &Target, ask: Ask, d: Desktop) -> Vec<Opener> {
    let o = |label, program, args: Vec<OsString>, wait| Opener { label, run: Run::Program(program, args), wait: Duration::from_secs(wait), answers: false };
    match d {
        Desktop::Windows => vec![match (t, ask) {
            (Target::File(f), Ask::Open) => Opener { label: "ShellExecute open", run: Run::ShellOpen(f.clone()), wait: Duration::ZERO, answers: false },
            _ => Opener { label: "explorer", run: Run::Explorer(explorer_line(t)), wait: Duration::ZERO, answers: false },
        }],
        Desktop::Mac => vec![match (t, ask) {
            (Target::File(f), Ask::Show) => o("open -R", "open", vec!["-R".into(), f.into()], 3),
            // Launch Services treats application bundles as programs even though their filesystem type is directory.
            (Target::Folder(p), _) if mac_bundle(p) => o("open -R", "open", vec!["-R".into(), p.into()], 3),
            (Target::File(p), Ask::Open) | (Target::Folder(p), _) => o("open", "open", vec![p.into()], 3),
        }],
        Desktop::Free { kde } => {
            let mut out = Vec::new();
            let what = match (t, ask) {
                (Target::Folder(d), _) => d.clone(),
                (Target::File(f), Ask::Open) => f.clone(),
                (Target::File(f), Ask::Show) => {
                    // a method call to the file manager: gdbus exits 0 with its reply, after it showed the file
                    out.push(Opener { answers: true, ..o("gdbus FileManager1.ShowItems", "gdbus", ["call", "--session", "--timeout", "5", "--dest",
                        "org.freedesktop.FileManager1", "--object-path", "/org/freedesktop/FileManager1", "--method", "org.freedesktop.FileManager1.ShowItems"]
                        .into_iter().map(Into::into).chain([format!("['{}']", file_uri(f)).into(), "".into()]).collect(), 6) });
                    f.parent().map(Path::to_path_buf).unwrap_or_else(|| PathBuf::from("/"))
                }
            };
            out.push(o("xdg-open", "xdg-open", vec![what.clone().into()], 3));
            if kde {
                out.push(o("kde-open", "kde-open", vec![what.clone().into()], 3));
                out.push(o("kde-open5", "kde-open5", vec![what.clone().into()], 3));
            }
            out.push(o("gio open", "gio", vec!["open".into(), what.into()], 3));
            out
        }
    }
}

/// macOS: a folder `open` would hand to Launch Services as a program or package instead of showing it: an `.app`, or a
/// bundle with `Contents/Info.plist`. Checked as named and as its links resolve: `open` follows a link, so a link to a
/// bundle (an `.app` without Info.plist, which Launch Services still starts) is one too.
fn mac_bundle(p: &Path) -> bool {
    let bundle = |p: &Path| p.extension().is_some_and(|ext| ext.eq_ignore_ascii_case("app")) || p.join("Contents/Info.plist").is_file();
    bundle(p) || p.canonicalize().is_ok_and(|r| bundle(&r))
}

/// How one opener ended.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Ended {
    /// It exited with 0 and that was the file manager's own answer ([`Opener::answers`]): shown.
    Opened,
    /// It exited with 0 after handing the target on (xdg-open, kde-open, gio, macOS's open): the desktop took it,
    /// whether a window then opened is not seen. The next opener is not asked (it would open a second window when the
    /// first worked).
    Started,
    /// Windows took it (Explorer started, or ShellExecuteEx started the file's app): whether a window then opened is
    /// not seen.
    Handed,
    /// Still running after its wait (a file manager that stays in front, or the program it started): taken as started;
    /// it is reaped in the background.
    Running,
    /// Not on this system.
    Missing,
    /// It could not start, or exited otherwise: how, and what it wrote to stderr.
    Failed(String),
}

impl Ended {
    /// The desktop took it: no next opener.
    fn taken(&self) -> bool {
        matches!(self, Ended::Opened | Ended::Started | Ended::Handed | Ended::Running)
    }
    fn said(&self) -> String {
        match self {
            Ended::Opened => "opened".into(),
            Ended::Started => "started (exit 0; whether a window opened is not known)".into(),
            Ended::Handed => "handed to Windows (whether a window opened is not known)".into(),
            Ended::Running => "still running after its wait, taken as started".into(),
            Ended::Missing => "not installed".into(),
            Ended::Failed(why) => why.clone(),
        }
    }
}

/// What the openers did for one target: each one asked, in order, and how it ended.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Tried(pub Vec<(&'static str, Ended)>);

impl Tried {
    /// The last one asked took it (opened, started or still running).
    pub fn taken(&self) -> bool {
        self.0.last().is_some_and(|(_, e)| e.taken())
    }
    /// Each opener asked and how it ended, `; ` between them.
    fn steps(&self) -> String {
        self.0.iter().map(|(l, e)| format!("{l}: {}", e.said())).collect::<Vec<_>>().join("; ")
    }
}

/// Asks the openers in order with `run` until one of them takes the target.
pub fn try_openers(list: &[Opener], mut run: impl FnMut(&Opener) -> Ended) -> Tried {
    let mut out = Vec::new();
    for o in list {
        let e = run(o);
        let done = e.taken();
        out.push((o.label, e));
        if done {
            break;
        }
    }
    Tried(out)
}

/// How a target was shown.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Shown {
    /// As asked: the folder, the file selected in its folder ([`Ask::Show`]), the file in its app ([`Ask::Open`]).
    AsAsked,
    /// [`Ask::Open`]: no app took the file, it is shown selected in its folder instead.
    InFolder,
}

/// What [`attempt`] did for one target.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Outcome {
    pub ask: Ask,
    /// The openers of what was asked: each one asked, and how it ended.
    pub tried: Tried,
    /// [`Ask::Open`] of a file that none of them took: the openers that showed it in its folder instead.
    pub instead: Option<Tried>,
}

/// Shows `t` as asked on desktop `d`, each opener run with `run` ([`run_opener`]; tests: a fake): its [`openers`] in
/// order until one takes it. "Open <file>" that none took (no app is set for the file's type, or each failed) is then
/// shown selected in its folder, the same way "Show in folder" is, and [`Outcome::shown`] says so.
pub fn attempt(t: &Target, ask: Ask, d: Desktop, mut run: impl FnMut(&Opener) -> Ended) -> Outcome {
    let tried = try_openers(&openers(t, ask, d), &mut run);
    let instead = (!tried.taken() && ask == Ask::Open && matches!(t, Target::File(_))).then(|| try_openers(&openers(t, Ask::Show, d), &mut run));
    Outcome { ask, tried, instead }
}

impl Outcome {
    /// How it was shown; None: not at all ([`Outcome::error`]).
    pub fn shown(&self) -> Option<Shown> {
        if self.tried.taken() {
            Some(Shown::AsAsked)
        } else if self.instead.as_ref().is_some_and(Tried::taken) {
            Some(Shown::InFolder)
        } else {
            None
        }
    }
    /// launcher.log's line: the target and what was asked, then every opener asked and how it ended.
    pub fn log_line(&self, t: &Target) -> String {
        let what = match (t, self.ask) {
            (Target::Folder(p), _) => format!("the folder {}", p.display()),
            (Target::File(p), Ask::Show) => format!("the file {} (selected in its folder)", p.display()),
            (Target::File(p), Ask::Open) => format!("the file {} (in its app)", p.display()),
        };
        let mut line = format!("{what}: {}", self.tried.steps());
        if let Some(i) = &self.instead {
            line.push_str(&format!("; no app opened it, so in its folder: {}", i.steps()));
        }
        line
    }
    /// The player's message when nothing showed it.
    pub fn error(&self, t: &Target) -> Option<String> {
        if self.shown().is_some() {
            return None;
        }
        let p = match t {
            Target::Folder(p) | Target::File(p) => p,
        };
        let mut steps = self.tried.steps();
        if let Some(i) = &self.instead {
            steps.push_str(&format!("; then in its folder: {}", i.steps()));
        }
        Some(format!("Could not open {}: {steps}.", p.display()))
    }
}

/// What an opener wrote to stderr that is kept (the start of it).
const SAID_MAX: usize = 2048;

/// Runs one opener: a program with the desktop's environment (kiln_manage::hostenv::desktop_command), waited for up
/// to its `wait`; on Windows Explorer, or ShellExecuteEx's "open". stderr is read to its end in the background: a
/// program it started (the file manager) may hold it open long after the opener ended, and must never find it closed.
pub fn run_opener(o: &Opener) -> Ended {
    match &o.run {
        Run::Program(program, _) => run_command(o, kiln_manage::hostenv::desktop_command(program)),
        #[cfg(windows)]
        Run::Explorer(line) => windows::explorer(line),
        #[cfg(windows)]
        Run::ShellOpen(file) => windows::shell_open(file),
        #[cfg(not(windows))]
        Run::Explorer(_) | Run::ShellOpen(_) => Ended::Missing,
    }
}

/// [`run_opener`] of a [`Run::Program`] with `cmd` (the opener's program, its environment and working folder) given:
/// `o`'s arguments, wait and [`Opener::answers`].
fn run_command(o: &Opener, mut cmd: std::process::Command) -> Ended {
    use std::io::Read;
    use std::process::Stdio;
    use std::sync::{Arc, Mutex, mpsc};
    use std::time::Instant;
    if let Run::Program(_, args) = &o.run {
        cmd.args(args);
    }
    let mut child = match cmd.stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::piped()).spawn() {
        Ok(c) => c,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ended::Missing,
        Err(e) => return Ended::Failed(format!("could not start it: {e}")),
    };
    let said = Arc::new(Mutex::new(Vec::<u8>::new()));
    let (ended, eof) = mpsc::channel::<()>();
    if let Some(mut err) = child.stderr.take() {
        let said = said.clone();
        std::thread::spawn(move || {
            let mut buf = [0u8; 1024];
            loop {
                match err.read(&mut buf) {
                    Ok(0) | Err(_) => break,
                    Ok(n) => {
                        let mut s = said.lock().unwrap_or_else(|e| e.into_inner());
                        let room = SAID_MAX.saturating_sub(s.len());
                        s.extend_from_slice(&buf[..n.min(room)]);
                    }
                }
            }
            let _ = ended.send(());
        });
    }
    let until = Instant::now() + o.wait;
    loop {
        match child.try_wait() {
            Ok(Some(status)) => {
                if status.success() {
                    return if o.answers { Ended::Opened } else { Ended::Started };
                }
                // what it wrote before it ended (a program it started may keep stderr open: not waited for long)
                let _ = eof.recv_timeout(Duration::from_millis(250));
                let text = String::from_utf8_lossy(&said.lock().unwrap_or_else(|e| e.into_inner())).split_whitespace().collect::<Vec<_>>().join(" ");
                let text: String = if text.chars().count() > 300 { text.chars().take(300).chain("...".chars()).collect() } else { text };
                return Ended::Failed(if text.is_empty() { status.to_string() } else { format!("{status} ({text})") });
            }
            Ok(None) if Instant::now() < until => std::thread::sleep(Duration::from_millis(20)),
            Ok(None) => {
                std::thread::spawn(move || {
                    let _ = child.wait();
                });
                return Ended::Running;
            }
            Err(e) => return Ended::Failed(format!("could not wait for it: {e}")),
        }
    }
}

/// Windows' two openers.
#[cfg(windows)]
mod windows {
    use super::Ended;
    use std::ffi::c_void;
    use std::path::Path;

    /// `explorer <line>` ([`super::explorer_line`], written raw: Explorer parses its own), started and not waited for.
    pub fn explorer(line: &str) -> Ended {
        use std::os::windows::process::CommandExt;
        match std::process::Command::new("explorer")
            .raw_arg(line)
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
        {
            Ok(_) => Ended::Handed,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ended::Missing,
            Err(e) => Ended::Failed(format!("could not start it: {e}")),
        }
    }

    /// SHELLEXECUTEINFOW (shellapi.h; natural alignment on 64-bit Windows, the only one the launcher is built for).
    #[repr(C)]
    struct ShellExecuteInfoW {
        cb_size: u32,
        f_mask: u32,
        hwnd: *mut c_void,
        lp_verb: *const u16,
        lp_file: *const u16,
        lp_parameters: *const u16,
        lp_directory: *const u16,
        n_show: i32,
        h_inst_app: *mut c_void,
        lp_id_list: *mut c_void,
        lp_class: *const u16,
        hkey_class: *mut c_void,
        dw_hot_key: u32,
        h_icon_or_monitor: *mut c_void,
        h_process: *mut c_void,
    }
    #[cfg(target_pointer_width = "64")]
    const _: () = assert!(std::mem::size_of::<ShellExecuteInfoW>() == 112);

    #[link(name = "shell32")]
    unsafe extern "system" {
        fn ShellExecuteExW(info: *mut ShellExecuteInfoW) -> i32;
    }
    #[link(name = "ole32")]
    unsafe extern "system" {
        fn CoInitializeEx(reserved: *mut c_void, coinit: u32) -> i32;
        fn CoUninitialize();
    }
    /// Return only when the app is started (the thread ends right after; the docs ask for NOASYNC on a thread without a
    /// message loop), and show none of the shell's error dialogs (the docs: "Do not display user interface (UI) error
    /// dialogs"; security prompts still show): a failure (a missing file, a broken association, ERROR_NO_ASSOCIATION
    /// e.g. for an association without "open") comes back as an error, then the file is shown in its folder
    /// ([`super::attempt`]). FLAG_NO_UI does not cover the "How do you want to open this?" picker: a type with no app
    /// falls back to Windows' "Unknown" file type, whose verbs start that picker (AssocQueryString's
    /// ASSOCF_INIT_IGNOREUNKNOWN, "the Unknown ProgID should be ignored; instead, fail", exists for that), the shell
    /// takes that for no error, and ShellExecuteEx succeeds: Windows asks the player which app to use, as a double-click
    /// in Explorer does. Kept on purpose: the player picks an editor once, and nothing guesses at associations.
    const SEE_MASK_NOASYNC: u32 = 0x0000_0100;
    const SEE_MASK_FLAG_NO_UI: u32 = 0x0000_0400;
    const SW_SHOWNORMAL: i32 = 1;
    const COINIT_APARTMENTTHREADED: u32 = 0x2;
    const COINIT_DISABLE_OLE1DDE: u32 = 0x4;

    fn wide(s: &std::ffi::OsStr) -> Vec<u16> {
        use std::os::windows::ffi::OsStrExt;
        s.encode_wide().chain([0]).collect()
    }

    /// ShellExecuteEx "open" of `file`: the app Windows has for its type. On a thread of its own with COM set up as
    /// the shell's handlers need it (single-threaded apartment).
    pub fn shell_open(file: &Path) -> Ended {
        let file = wide(file.as_os_str());
        let dir = file_dir(file.as_slice());
        let call = move || -> Result<(), std::io::Error> {
            let verb = wide(std::ffi::OsStr::new("open"));
            let mut info = ShellExecuteInfoW {
                cb_size: std::mem::size_of::<ShellExecuteInfoW>() as u32,
                f_mask: SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI,
                hwnd: std::ptr::null_mut(),
                lp_verb: verb.as_ptr(),
                lp_file: file.as_ptr(),
                lp_parameters: std::ptr::null(),
                lp_directory: dir.as_ref().map_or(std::ptr::null(), |d| d.as_ptr()),
                n_show: SW_SHOWNORMAL,
                h_inst_app: std::ptr::null_mut(),
                lp_id_list: std::ptr::null_mut(),
                lp_class: std::ptr::null(),
                hkey_class: std::ptr::null_mut(),
                dw_hot_key: 0,
                h_icon_or_monitor: std::ptr::null_mut(),
                h_process: std::ptr::null_mut(),
            };
            // SAFETY: COM is set up on this thread only and taken down after the call when this set it up; `info` and
            // the NUL-terminated strings it points to outlive the call, no process handle is asked for.
            unsafe {
                let co = CoInitializeEx(std::ptr::null_mut(), COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
                let ok = ShellExecuteExW(&mut info);
                let err = std::io::Error::last_os_error();
                if co >= 0 {
                    CoUninitialize();
                }
                if ok != 0 { Ok(()) } else { Err(err) }
            }
        };
        match std::thread::Builder::new().name("shell-open".into()).spawn(call).map(|h| h.join()) {
            Ok(Ok(Ok(()))) => Ended::Handed,
            Ok(Ok(Err(e))) => Ended::Failed(e.to_string()),
            Ok(Err(_)) => Ended::Failed("ShellExecuteEx's thread failed".into()),
            Err(e) => Ended::Failed(format!("could not start it: {e}")),
        }
    }

    /// The file's folder (NUL-terminated), the app's working folder: what Explorer gives an app it opens a file with.
    fn file_dir(file: &[u16]) -> Option<Vec<u16>> {
        let end = file.iter().rposition(|&c| c == u16::from(b'\\'))?;
        let mut dir = file[..end].to_vec();
        if dir.len() == 2 && dir[1] == u16::from(b':') {
            dir.push(u16::from(b'\\')); // `C:` alone is the drive's current folder, `C:\` its root
        }
        dir.push(0);
        Some(dir)
    }
}

/// The file types "Open <file>" ([`Ask::Open`]) hands to the desktop's app: files a player reads or edits as text
/// (settings, notes, logs). `app_open_file` takes its path from the window, and the desktop's "open" runs what it is
/// given (ShellExecute of an .exe, .bat or .lnk; macOS open of a .command or an .app; a .desktop file), so nothing else
/// is opened in an app. Not .lua or .js: Windows can run those with an installed interpreter or its script host.
pub const OPENS_IN_APP: &[&str] = &["json", "jsonc", "json5", "txt", "toml", "ini", "cfg", "conf", "yaml", "yml", "log", "md"];

/// Is `p` a file [`Ask::Open`] may hand to its app: the last part of its name (after `/` or `\`) ends in `.<one of
/// OPENS_IN_APP>` (any case) and has no `:` (on Windows `evil.exe:x.json` is a stream of the program).
pub fn opens_in_app(p: &Path) -> bool {
    let s = p.as_os_str().to_string_lossy();
    let name = s.rsplit(['/', '\\']).next().unwrap_or_default();
    !name.contains(':') && name.rsplit_once('.').is_some_and(|(stem, ext)| !stem.is_empty() && OPENS_IN_APP.iter().any(|e| e.eq_ignore_ascii_case(ext)))
}

/// What [`open`] shows for `path` (relative ones under `base`, the game folder) as asked: the [`target`] of its absolute
/// form ([`absolute`]; `windows`: the Windows form). "Open <file>" of a file that is not a settings or text file
/// ([`opens_in_app`], by its name and by the name of the file a link leads to) is refused: no opener is asked.
pub fn target_for(base: Option<&str>, path: &str, ask: Ask, windows: bool) -> Result<Target, kiln_manage::Error> {
    use kiln_manage::{Error, ErrorCode};
    let shown = if path.trim().is_empty() { base.unwrap_or_default() } else { path };
    let abs = absolute(base, path, windows).ok_or_else(|| Error::not_found(format!("{shown} is not a folder Kiln can open")))?;
    let t = target(&abs).ok_or_else(|| Error::not_found(format!("{} does not exist", abs.display())))?;
    if ask == Ask::Open {
        let selected = match &t { Target::File(f) | Target::Folder(f) => f };
        let resolved = selected.canonicalize().map_err(|_| Error::new(ErrorCode::Refused, "Could not resolve the selected path."))?;
        if let Some(base) = base.filter(|_| absolute(None, path, windows).is_none()) {
            let root = Path::new(base.trim()).canonicalize().map_err(|_| Error::new(ErrorCode::Refused, "Could not resolve the base folder."))?;
            if !resolved.starts_with(root) {
                return Err(Error::new(ErrorCode::Refused, "The selected path is outside the base folder."));
            }
        }
        if let Target::File(f) = &t {
            if !resolved.is_file() || !opens_in_app(f) || !opens_in_app(&resolved) {
                return Err(Error::new(ErrorCode::Refused, format!("Kiln opens only settings and text files in their app (.{}), not {}",
                    OPENS_IN_APP.join(", ."), f.display())));
            }
            // Hand the opener the file we checked. On Windows the desktop expects an ordinary DOS or UNC path.
            return Ok(Target::File(if windows { PathBuf::from(windows_form(&resolved.to_string_lossy())) } else { resolved }));
        }
    }
    Ok(t)
}

/// Asks any background cook working on `t`'s folder (or the Kiln mod folder containing `t`, up to 3 levels above)
/// to step aside and put its files back before the desktop file manager or editor opens it. Only that mod stops;
/// other mods cooking in parallel keep running.
fn ask_for_target(t: &Target) -> Vec<kiln_manage::give_way::Asked> {
    let dir = match t {
        Target::Folder(p) => p.as_path(),
        Target::File(p) => p.parent().unwrap_or(p.as_path()),
    };
    let mut holds = vec![kiln_manage::give_way::ask(dir)];
    for ancestor in dir.ancestors().skip(1).take(3) {
        if ancestor.join(kiln_manage::hash::MOD_MANIFEST).is_file() {
            holds.push(kiln_manage::give_way::ask(ancestor));
            break;
        }
    }
    holds
}

/// Shows `path` (relative ones under `base`) as asked with the desktop; see the module docs. On Linux and macOS it
/// waits for each opener's end (a few seconds at most each, [`openers`]): run it off the UI thread. launcher.log gets
/// one line: the target, what was asked, and how each opener asked ended; the error, when none of them showed it, is
/// the player's message (kiln#164). A refused "Open <file>" ([`target_for`]) is logged too.
pub fn open(base: Option<&str>, path: &str, ask: Ask) -> Result<Shown, kiln_manage::Error> {
    use kiln_manage::{Error, ErrorCode};
    let t = target_for(base, path, ask, cfg!(windows)).inspect_err(|e| {
        if e.code == ErrorCode::Refused {
            crate::commands::app::launcher_log("open", &format!("refused: {}", e.message));
        }
    })?;
    let _asked = ask_for_target(&t);
    let out = attempt(&t, ask, Desktop::this(), run_opener);
    crate::commands::app::launcher_log("open", &out.log_line(&t));
    match (out.shown(), out.error(&t)) {
        (Some(s), _) => Ok(s),
        (None, msg) => Err(Error::new(ErrorCode::Unsupported, msg.unwrap_or_else(|| match &t {
            Target::Folder(p) | Target::File(p) => format!("Could not open {}.", p.display()),
        }))),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn windows_form_strips_verbatim_and_fixes_slashes() {
        assert_eq!(windows_form(r"\\?\C:\Games\Enshrouded\kiln\plugins"), r"C:\Games\Enshrouded\kiln\plugins");
        assert_eq!(windows_form(r"\\?\UNC\nas\games\Enshrouded"), r"\\nas\games\Enshrouded");
        assert_eq!(windows_form(r"C:\Games\Enshrouded/kiln/plugins/perfdiag.dll"), r"C:\Games\Enshrouded\kiln\plugins\perfdiag.dll");
        assert_eq!(windows_form("c:/program files (x86)/steam/"), r"c:\program files (x86)\steam");
        assert_eq!(windows_form(r"C:\Games\\Enshrouded\.\kiln\..\mods\"), r"C:\Games\Enshrouded\mods");
        assert_eq!(windows_form(r"\\nas\share\x"), r"\\nas\share\x");
        assert_eq!(windows_form("C:"), r"C:\");
        assert_eq!(windows_form(r"C:\.."), r"C:\");
    }

    #[test]
    fn windows_absolute_paths() {
        // the bug: game folder + "/" + the entry's game-relative path, a DLL in kiln/plugins
        assert_eq!(absolute(Some(r"C:\Games\Enshrouded"), "kiln/plugins/perfdiag.dll", true),
                   Some(PathBuf::from(r"C:\Games\Enshrouded\kiln\plugins\perfdiag.dll")));
        assert_eq!(absolute(Some(r"\\?\D:\SteamLibrary\steamapps\common\Enshrouded"), "mods/MyMod", true),
                   Some(PathBuf::from(r"D:\SteamLibrary\steamapps\common\Enshrouded\mods\MyMod")));
        // ShroudForge's mods folder outside the game: absolute, the game folder is not prefixed
        assert_eq!(absolute(Some(r"C:\Games\Enshrouded"), "E:/SF/mods", true), Some(PathBuf::from(r"E:\SF\mods")));
        // a Library folder (absolute, verbatim)
        assert_eq!(absolute(None, r"\\?\C:\Users\p\AppData\Roaming\kiln\library\x\1.0.0", true),
                   Some(PathBuf::from(r"C:\Users\p\AppData\Roaming\kiln\library\x\1.0.0")));
        // no path: the game folder itself
        assert_eq!(absolute(Some(r"C:\Games\Enshrouded\"), "", true), Some(PathBuf::from(r"C:\Games\Enshrouded")));
        // relative with nothing to anchor it, or empty: refused (Explorer would open Documents)
        assert_eq!(absolute(None, "kiln/plugins", true), None);
        assert_eq!(absolute(None, "", true), None);
        assert_eq!(absolute(Some("Enshrouded"), "kiln", true), None);
    }

    #[cfg(unix)] // Unix paths and the Linux desktop (an AppImage, XDG folders): no such paths on Windows
    #[test]
    fn unix_absolute_paths() {
        let game = "/home/p/.local/share/Steam/steamapps/common/Enshrouded";
        assert_eq!(absolute(Some(game), "kiln/plugins/perfdiag.dll", false), Some(PathBuf::from(format!("{game}/kiln/plugins/perfdiag.dll"))));
        assert_eq!(absolute(Some(game), "/mnt/sf/mods", false), Some(PathBuf::from("/mnt/sf/mods")));
        assert_eq!(absolute(Some(&format!("{game}/")), "./mods//x/../y", false), Some(PathBuf::from(format!("{game}/mods/y"))));
        assert_eq!(absolute(Some(game), "", false), Some(PathBuf::from(game)));
        assert_eq!(absolute(None, "kiln/plugins", false), None);
        assert_eq!(absolute(None, "  ", false), None);
    }

    #[test]
    fn target_per_kind() {
        let root = std::env::temp_dir().join(format!("kiln-reveal-{}", std::process::id()));
        let plugins = root.join("kiln").join("plugins");
        std::fs::create_dir_all(&plugins).unwrap();
        std::fs::create_dir_all(root.join("mods").join("SomeEml")).unwrap();
        std::fs::write(plugins.join("perfdiag.dll"), b"MZ").unwrap();
        let game = root.to_str().unwrap();
        let t = |rel: &str| target(&absolute(Some(game), rel, cfg!(windows)).unwrap());
        // a hand-placed DLL in kiln/plugins: its folder, the DLL selected
        assert_eq!(t("kiln/plugins/perfdiag.dll"), Some(Target::File(plugins.join("perfdiag.dll"))));
        // a mod folder (EML, SF, EMF, Shroudtopia): the folder itself
        assert_eq!(t("mods/SomeEml"), Some(Target::Folder(root.join("mods").join("SomeEml"))));
        // gone since the scan: the nearest folder that is there, never somewhere else
        assert_eq!(t("kiln/plugins/gone.dll"), Some(Target::Folder(plugins.clone())));
        assert_eq!(t("mods/Gone/sub/x.pak"), Some(Target::Folder(root.join("mods"))));
        assert_eq!(t(""), Some(Target::Folder(root.clone())));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn explorer_command_lines() {
        assert_eq!(explorer_line(&Target::File(PathBuf::from(r"C:\Games\Enshrouded\kiln\plugins\perfdiag.dll"))),
                   r#"/select,"C:\Games\Enshrouded\kiln\plugins\perfdiag.dll""#);
        assert_eq!(explorer_line(&Target::Folder(PathBuf::from(r"C:\Program Files\x"))), r#""C:\Program Files\x""#);
        assert_eq!(explorer_line(&Target::Folder(PathBuf::from(r"D:\"))), r"D:\");
    }

    const KDE: Desktop = Desktop::Free { kde: true };
    const FREE: Desktop = Desktop::Free { kde: false };
    fn program(o: &Opener) -> &'static str {
        match &o.run {
            Run::Program(p, _) => p,
            r => panic!("{r:?}"),
        }
    }
    fn args(o: &Opener) -> &[OsString] {
        match &o.run {
            Run::Program(_, a) => a,
            r => panic!("{r:?}"),
        }
    }

    /// kiln#164: what is asked, in which order. A folder: xdg-open, kde-open/kde-open5 on KDE only, gio open last. A
    /// file: the file manager's ShowItems (the file selected) first, then its folder the same way.
    #[test]
    fn openers_in_order() {
        let labels = |t: &Target, d| openers(t, Ask::Show, d).iter().map(|o| o.label).collect::<Vec<_>>();
        let dir = Target::Folder(PathBuf::from("/home/p/Steam Library/Enshrouded/mods/first-person"));
        assert_eq!(labels(&dir, FREE), ["xdg-open", "gio open"]);
        assert_eq!(labels(&dir, KDE), ["xdg-open", "kde-open", "kde-open5", "gio open"]);
        let file = Target::File(PathBuf::from("/home/p/Steam Library/Enshrouded/mods/first-person/extended.mod.json"));
        assert_eq!(labels(&file, KDE), ["gdbus FileManager1.ShowItems", "xdg-open", "kde-open", "kde-open5", "gio open"]);
        let o = openers(&file, Ask::Show, KDE);
        let folder = OsString::from("/home/p/Steam Library/Enshrouded/mods/first-person");
        assert_eq!(program(&o[0]), "gdbus");
        assert_eq!(args(&o[0]).last().map(|a| a.as_os_str()), Some(std::ffi::OsStr::new("")), "no startup id");
        assert!(args(&o[0]).iter().any(|a| a == "['file:///home/p/Steam%20Library/Enshrouded/mods/first-person/extended.mod.json']"), "{:?}", o[0]);
        assert!(o[0].wait > Duration::from_secs(5), "longer than gdbus's own --timeout 5");
        // every other one gets the file's folder
        assert!(o[1..].iter().all(|x| args(x).last() == Some(&folder)), "{o:?}");
        assert_eq!(program(&o[4]), "gio");
        assert_eq!(args(&o[4])[0], "open");
        assert!(o.iter().all(|x| x.wait <= Duration::from_secs(6)), "bounded");
        // only ShowItems' exit 0 is the file manager's own answer
        assert_eq!(o.iter().map(|x| x.answers).collect::<Vec<_>>(), [true, false, false, false, false]);
        assert!(openers(&dir, Ask::Show, KDE).iter().all(|x| !x.answers));
    }

    /// Dark-Thoughts (kiln#164 follow-up, Bazzite KDE): "Open extended.mod.json" logged `the file ... (selected in its
    /// folder): gdbus FileManager1.ShowItems: opened` and showed Dolphin; the button says open. Per desktop, what opens
    /// a file ("Open <file>"), shows it in its folder ("Show in folder", "Open folder" of a file) and opens a folder.
    #[test]
    fn the_opener_choice_per_desktop_file_folder_and_reveal() {
        let f = PathBuf::from("/home/p/Steam Library/Enshrouded/mods/first-person/extended.mod.json");
        let file = Target::File(f.clone());
        let dir = Target::Folder(PathBuf::from("/home/p/Steam Library/Enshrouded/mods/first-person"));
        let runs = |t: &Target, ask, d| openers(t, ask, d).into_iter().map(|o| (o.label, o.run)).collect::<Vec<_>>();
        let prog = |p: &'static str, a: &[&str]| Run::Program(p, a.iter().map(OsString::from).collect());
        let fs = f.to_str().unwrap();
        // Linux: the file itself to xdg-open, then kde-open/kde-open5 on KDE, then gio open; never ShowItems
        assert_eq!(runs(&file, Ask::Open, KDE), [
            ("xdg-open", prog("xdg-open", &[fs])),
            ("kde-open", prog("kde-open", &[fs])),
            ("kde-open5", prog("kde-open5", &[fs])),
            ("gio open", prog("gio", &["open", fs])),
        ]);
        assert_eq!(runs(&file, Ask::Open, FREE), [("xdg-open", prog("xdg-open", &[fs])), ("gio open", prog("gio", &["open", fs]))]);
        assert!(openers(&file, Ask::Open, KDE).iter().all(|o| !o.answers && o.wait <= Duration::from_secs(3)));
        // the reveal stays as it was (ShowItems first); a folder opens the same for either ask
        assert_eq!(runs(&file, Ask::Show, KDE)[0].0, "gdbus FileManager1.ShowItems");
        assert_eq!(runs(&dir, Ask::Open, KDE), runs(&dir, Ask::Show, KDE));
        // Windows: ShellExecute "open" of the file (its default app), not explorer /select
        let wf = PathBuf::from(r"C:\Games\Enshrouded\mods\first-person\extended.mod.json");
        assert_eq!(runs(&Target::File(wf.clone()), Ask::Open, Desktop::Windows), [("ShellExecute open", Run::ShellOpen(wf.clone()))]);
        assert_eq!(runs(&Target::File(wf.clone()), Ask::Show, Desktop::Windows),
                   [("explorer", Run::Explorer(r#"/select,"C:\Games\Enshrouded\mods\first-person\extended.mod.json""#.into()))]);
        let wd = Target::Folder(PathBuf::from(r"C:\Games\Enshrouded\mods"));
        assert_eq!(runs(&wd, Ask::Open, Desktop::Windows), [("explorer", Run::Explorer(r#""C:\Games\Enshrouded\mods""#.into()))]);
        assert_eq!(runs(&wd, Ask::Show, Desktop::Windows), runs(&wd, Ask::Open, Desktop::Windows));
        // macOS: open <file>; open -R <file> shows it in Finder; open <folder>
        assert_eq!(runs(&file, Ask::Open, Desktop::Mac), [("open", prog("open", &[fs]))]);
        assert_eq!(runs(&file, Ask::Show, Desktop::Mac), [("open -R", prog("open", &["-R", fs]))]);
        assert_eq!(runs(&dir, Ask::Open, Desktop::Mac), [("open", prog("open", &["/home/p/Steam Library/Enshrouded/mods/first-person"]))]);
        assert_eq!(runs(&dir, Ask::Show, Desktop::Mac), runs(&dir, Ask::Open, Desktop::Mac));
        let bundle = Target::Folder(PathBuf::from("/Applications/Tool.app"));
        for ask in [Ask::Open, Ask::Show] {
            assert_eq!(runs(&bundle, ask, Desktop::Mac), [("open -R", prog("open", &["-R", "/Applications/Tool.app"]))]);
        }
        for d in [KDE, FREE, Desktop::Windows, Desktop::Mac] {
            for t in [&file, &dir] {
                for ask in [Ask::Open, Ask::Show] {
                    assert!(openers(t, ask, d).iter().all(|o| o.wait <= Duration::from_secs(6)), "bounded: {d:?} {ask:?}");
                }
            }
        }
    }

    /// macOS: a folder that is an application bundle is shown in Finder, never started: with only Contents/Info.plist,
    /// and through a link to an `.app` without Info.plist (`open` follows the link and Launch Services starts it). A
    /// plain folder still opens.
    #[cfg(unix)]
    #[test]
    fn mac_bundles_are_revealed_through_links_too() {
        let root = std::env::temp_dir().join(format!("kiln-reveal-bundle-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let store = root.join("store");
        let app = store.join("Evil.app");
        std::fs::create_dir_all(app.join("Contents/MacOS")).unwrap();
        std::fs::write(app.join("Contents/MacOS/Evil"), "#!/bin/sh\n").unwrap();
        let plist = store.join("Tool");
        std::fs::create_dir_all(plist.join("Contents")).unwrap();
        std::fs::write(plist.join("Contents/Info.plist"), "<plist/>").unwrap();
        let mods = root.join("mods");
        std::fs::create_dir_all(mods.join("plain")).unwrap();
        std::os::unix::fs::symlink(&app, mods.join("first-person")).unwrap();
        let runs = |p: &Path, ask| openers(&Target::Folder(p.to_path_buf()), ask, Desktop::Mac).into_iter()
            .map(|o| (o.label, args(&o).to_vec())).collect::<Vec<_>>();
        for p in [mods.join("first-person"), plist, app] {
            for ask in [Ask::Open, Ask::Show] {
                assert_eq!(runs(&p, ask), [("open -R", vec![OsString::from("-R"), p.clone().into_os_string()])], "{p:?} {ask:?}");
            }
        }
        assert_eq!(runs(&mods.join("plain"), Ask::Show), [("open", vec![mods.join("plain").into_os_string()])]);
        let _ = std::fs::remove_dir_all(&root);
    }

    /// "Open <file>" that no app takes (none set for its type, or each failed): the file is shown selected in its
    /// folder, the same way "Show in folder" does, and the outcome says so (the toast). With the runner fake.
    #[test]
    fn open_file_without_an_app_falls_back_to_its_folder() {
        let file = Target::File(PathBuf::from("/home/p/mods/x/extended.mod.json"));
        let no_app = "exit status: 4 (gio: file:///home/p/mods/x/extended.mod.json: No application is registered as handling this file)";
        let mut asked = Vec::new();
        let out = attempt(&file, Ask::Open, KDE, |o| {
            asked.push((o.label, args(o).last().cloned().unwrap_or_default()));
            match o.label {
                "xdg-open" if args(o).last() == Some(&OsString::from("/home/p/mods/x/extended.mod.json")) => Ended::Failed(no_app.into()),
                "kde-open" | "kde-open5" => Ended::Missing,
                "gio open" => Ended::Failed("exit status: 2".into()),
                "gdbus FileManager1.ShowItems" => Ended::Opened,
                l => panic!("{l} asked"),
            }
        });
        let f = OsString::from("/home/p/mods/x/extended.mod.json");
        assert_eq!(asked, [("xdg-open", f.clone()), ("kde-open", f.clone()), ("kde-open5", f.clone()), ("gio open", f), ("gdbus FileManager1.ShowItems", OsString::new())]);
        assert_eq!(out.shown(), Some(Shown::InFolder));
        assert_eq!(out.error(&file), None);
        assert_eq!(out.log_line(&file), format!("the file /home/p/mods/x/extended.mod.json (in its app): xdg-open: {no_app}; kde-open: not installed; \
            kde-open5: not installed; gio open: exit status: 2; no app opened it, so in its folder: gdbus FileManager1.ShowItems: opened"));

        // the first one takes it: the file's app, nothing else asked
        let out = attempt(&file, Ask::Open, KDE, |o| if o.label == "xdg-open" { Ended::Started } else { panic!("{} asked", o.label) });
        assert_eq!(out.shown(), Some(Shown::AsAsked));
        assert_eq!(out.instead, None);
        assert_eq!(out.log_line(&file), "the file /home/p/mods/x/extended.mod.json (in its app): xdg-open: started (exit 0; whether a window opened is not known)");

        // nothing at all: the player's error names each, the file's openers and then the folder's
        let out = attempt(&file, Ask::Open, FREE, |o| if o.label == "gdbus FileManager1.ShowItems" { Ended::Missing } else { Ended::Failed("exit status: 1".into()) });
        assert_eq!(out.shown(), None);
        assert_eq!(out.error(&file).as_deref(), Some("Could not open /home/p/mods/x/extended.mod.json: xdg-open: exit status: 1; gio open: exit status: 1; \
            then in its folder: gdbus FileManager1.ShowItems: not installed; xdg-open: exit status: 1; gio open: exit status: 1."));

        // Windows: ShellExecuteEx failed (e.g. ERROR_NO_ASSOCIATION; a type with no app at all gets Windows' own "How do
        // you want to open this?" and is no error) -> explorer /select
        let wf = PathBuf::from(r"C:\Games\Enshrouded\mods\x\extended.mod.json");
        let mut asked = Vec::new();
        let out = attempt(&Target::File(wf.clone()), Ask::Open, Desktop::Windows, |o| {
            asked.push(o.run.clone());
            if o.label == "ShellExecute open" { Ended::Failed("Application not found (os error 1155)".into()) } else { Ended::Handed }
        });
        assert_eq!(asked, [Run::ShellOpen(wf.clone()), Run::Explorer(r#"/select,"C:\Games\Enshrouded\mods\x\extended.mod.json""#.into())]);
        assert_eq!(out.shown(), Some(Shown::InFolder));
        assert_eq!(out.log_line(&Target::File(wf)), r"the file C:\Games\Enshrouded\mods\x\extended.mod.json (in its app): ShellExecute open: Application not found (os error 1155); no app opened it, so in its folder: explorer: handed to Windows (whether a window opened is not known)");

        // macOS: open fails (no app knows the type) -> open -R
        let mut asked = Vec::new();
        let out = attempt(&file, Ask::Open, Desktop::Mac, |o| {
            asked.push(args(o).to_vec());
            if o.label == "open" { Ended::Failed("exit status: 1 (No application knows how to open URL file:///home/p/mods/x/extended.mod.json)".into()) } else { Ended::Started }
        });
        assert_eq!(asked, [vec![OsString::from("/home/p/mods/x/extended.mod.json")], vec!["-R".into(), "/home/p/mods/x/extended.mod.json".into()]]);
        assert_eq!(out.shown(), Some(Shown::InFolder));

        // "Show in folder" and a folder: no second round
        let out = attempt(&file, Ask::Show, KDE, |_| Ended::Failed("exit status: 1".into()));
        assert_eq!((out.shown(), out.instead), (None, None));
        let dir = Target::Folder(PathBuf::from("/home/p/mods"));
        let mut n = 0;
        let out = attempt(&dir, Ask::Open, KDE, |_| { n += 1; Ended::Failed("exit status: 1".into()) });
        assert_eq!((n, out.shown(), out.instead), (4, None, None));
    }

    /// app_open_file takes its path from the window, and the desktop's "open" runs what it is given (ShellExecute of an
    /// .exe, .bat or .lnk, macOS open of a .command or .app, a .desktop file): "Open <file>" hands only settings and text
    /// files to their app and refuses the rest before any opener is asked. "Show in folder" of the same file still shows
    /// it; a folder, or a file that is gone (its nearest folder), opens as before.
    #[test]
    fn open_in_app_is_only_for_settings_and_text_files() {
        use kiln_manage::ErrorCode;
        let root = std::env::temp_dir().join(format!("kiln-reveal-open-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let mods = root.join("mods").join("first-person");
        std::fs::create_dir_all(mods.join("tools.exe")).unwrap();
        let ok = ["extended.mod.json", "shroudtopia.json", "config.txt", "CONFIG.INI", "settings.toml", "a.yaml", "kiln.log"];
        let bad = ["payload.exe", "run.bat", "Kiln.lnk", "setup.msi", "run.sh", "start.command", "kiln.desktop", "x.ps1",
                   "x.vbs", "x.js", "x.lua", "x.json.exe", "x.json.", "noext", "evil.exe:x.json"];
        for f in ok.iter().chain(&bad) {
            std::fs::write(mods.join(f), b"{}").unwrap();
        }
        let game = root.to_str().unwrap();
        let ask = |rel: &str, a| target_for(Some(game), &format!("mods/first-person/{rel}"), a, false);
        for f in ok {
            assert_eq!(ask(f, Ask::Open), Ok(Target::File(mods.join(f).canonicalize().unwrap())), "{f}");
        }
        for f in bad {
            let e = ask(f, Ask::Open).expect_err(f);
            assert_eq!(e.code, ErrorCode::Refused, "{f}: {e:?}");
            assert!(e.message.contains(f), "{f}: {}", e.message);
            assert_eq!(ask(f, Ask::Show), Ok(Target::File(mods.join(f))), "{f}: Show in folder shows it");
        }
        // A game-relative file must still be under the selected base after path resolution.
        assert_eq!(target_for(Some(mods.to_str().unwrap()), "../../../outside.txt", Ask::Open, false).unwrap_err().code,
                   ErrorCode::Refused);
        // a link with a settings file's name to a program: refused by what it leads to
        #[cfg(unix)]
        {
            std::os::unix::fs::symlink(mods.join("payload.exe"), mods.join("linked.json")).unwrap();
            assert_eq!(ask("linked.json", Ask::Open).map_err(|e| e.code), Err(ErrorCode::Refused));
            assert_eq!(ask("linked.json", Ask::Show), Ok(Target::File(mods.join("linked.json"))));
            std::os::unix::fs::symlink(mods.join("config.txt"), mods.join("settings.json")).unwrap();
            assert_eq!(ask("settings.json", Ask::Open), Ok(Target::File(mods.join("config.txt").canonicalize().unwrap())));
            std::os::unix::fs::symlink(&root, mods.join("elsewhere")).unwrap();
            std::fs::write(root.join("outside.txt"), "notes").unwrap();
            assert_eq!(target_for(Some(mods.to_str().unwrap()), "elsewhere/outside.txt", Ask::Open, false).unwrap_err().code,
                       ErrorCode::Refused);
        }
        // a folder (even one named like a program) and a file that is gone open their folder as before
        assert_eq!(ask("tools.exe", Ask::Open), Ok(Target::Folder(mods.join("tools.exe"))));
        assert_eq!(ask("gone.exe", Ask::Open), Ok(Target::Folder(mods.clone())));
        // the name checks on their own, Windows paths too (a stream of a program, Windows' dropped trailing dot)
        assert!(opens_in_app(Path::new(r"C:\Games\Enshrouded\mods\first-person\extended.mod.json")));
        assert!(opens_in_app(Path::new("/home/p/x/Shroudtopia.JSON")));
        assert!(!opens_in_app(Path::new(r"C:\Games\Enshrouded\mods\evil.exe:x.json")));
        assert!(!opens_in_app(Path::new(r"C:\Games\Enshrouded\mods\evil.exe.")));
        assert!(!opens_in_app(Path::new(r"C:\Games\Enshrouded\mods\x.json ")));
        assert!(!opens_in_app(Path::new(r"C:\Games\Enshrouded\mods\")));
        assert!(!opens_in_app(Path::new("/home/p/x/kiln.desktop")));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn kde_sessions() {
        assert!(kde_session(Some("KDE"), None));
        assert!(kde_session(Some("ubuntu:KDE"), None));
        assert!(kde_session(None, Some("true")));
        assert!(!kde_session(Some("GNOME"), None));
        assert!(!kde_session(Some("Hyprland"), Some("")));
        assert!(!kde_session(None, None));
    }

    /// The next one is asked after one that failed or is not there, never after one that took it (opened, started or
    /// still running: a second opener would open a second window); the log line and the error say what each did.
    #[test]
    fn a_failed_opener_is_followed_by_the_next() {
        let dir = Target::Folder(PathBuf::from("/home/p/mods"));
        let mut asked = Vec::new();
        let out = attempt(&dir, Ask::Show, KDE, |o| {
            asked.push(o.label);
            match o.label {
                "xdg-open" => Ended::Failed("exit status: 4 (kde-open: cannot start)".into()),
                "kde-open" => Ended::Missing,
                _ => Ended::Started,
            }
        });
        assert_eq!(asked, ["xdg-open", "kde-open", "kde-open5"], "gio is not asked after kde-open5 started");
        assert!(out.tried.taken());
        assert_eq!(out.error(&dir), None);
        assert_eq!(out.log_line(&dir),
                   "the folder /home/p/mods: xdg-open: exit status: 4 (kde-open: cannot start); kde-open: not installed; \
                    kde-open5: started (exit 0; whether a window opened is not known)");
        // the first one works: only it
        let out = attempt(&dir, Ask::Show, KDE, |_| Ended::Running);
        assert_eq!(out.tried.0.len(), 1);
        assert!(out.tried.taken());
        assert_eq!(out.log_line(&dir), "the folder /home/p/mods: xdg-open: still running after its wait, taken as started");
        // none: the player's message names each
        let out = attempt(&dir, Ask::Show, KDE, |o| if o.label == "gio open" { Ended::Missing } else { Ended::Failed("exit status: 1".into()) });
        assert!(!out.tried.taken());
        assert_eq!(out.error(&dir).as_deref(),
                   Some("Could not open /home/p/mods: xdg-open: exit status: 1; kde-open: exit status: 1; kde-open5: exit status: 1; gio open: not installed."));
        let file = Target::File(PathBuf::from("/home/p/mods/x/extended.mod.json"));
        let out = attempt(&file, Ask::Show, FREE, |o| if program(o) == "gdbus" { Ended::Failed("exit status: 1 (Error: GDBus.Error:org.freedesktop.DBus.Error.ServiceUnknown)".into()) } else { Ended::Started });
        assert_eq!(out.log_line(&file), "the file /home/p/mods/x/extended.mod.json (selected in its folder): gdbus FileManager1.ShowItems: \
            exit status: 1 (Error: GDBus.Error:org.freedesktop.DBus.Error.ServiceUnknown); xdg-open: started (exit 0; whether a window opened is not known)");
        // the file manager answered ShowItems: opened, nothing else asked
        let out = attempt(&file, Ask::Show, KDE, |o| if o.answers { Ended::Opened } else { panic!("{} asked", o.label) });
        assert_eq!(out.log_line(&file), "the file /home/p/mods/x/extended.mod.json (selected in its folder): gdbus FileManager1.ShowItems: opened");
        assert_eq!(out.shown(), Some(Shown::AsAsked));
    }

    /// kiln#164 on 0.2.0-dev.32, the player's two lines: "xdg-open: opened" while nothing appeared, and "gdbus
    /// FileManager1.ShowItems: exit status: 127 (gdbus: symbol lookup error ...)". The runner with a stand-in for gdbus
    /// that fails as the system's gdbus did when an AppImage mount's /usr/lib was in LD_LIBRARY_PATH, started as the
    /// launcher starts it (kiln_manage::hostenv::desktop_clean_with) from the environment the shipped AppImage gives a
    /// launcher that restarted after an update in place (AppRun.wrapped's LD_LIBRARY_PATH and PATH for the new mount in
    /// front of the old one's; the old mount stays): it answers, and an exit 0 of a program that hands on is "started".
    #[cfg(unix)]
    #[test]
    fn the_opener_runs_without_any_appimage_library() {
        let block = |m: &str| format!("{m}/usr/lib/:{m}/usr/lib/i386-linux-gnu/:{m}/usr/lib/x86_64-linux-gnu/:{m}/usr/lib32/:{m}/usr/lib64/:\
            {m}/lib/:{m}/lib/i386-linux-gnu/:{m}/lib/x86_64-linux-gnu/:{m}/lib32/:{m}/lib64/:");
        let bins = |m: &str| format!("{m}/usr/bin/:{m}/usr/sbin/:{m}/usr/games/:{m}/bin/:{m}/sbin/:");
        let (old, new) = ("/tmp/.mount_kiln_lKoobjE", "/tmp/.mount_kiln_lQ7fXwa");
        let env: Vec<(OsString, OsString)> = [
            ("APPDIR", new.to_string()),
            ("APPIMAGE", "/home/player/AppImages/kiln_launcher.appimage".into()),
            ("LD_LIBRARY_PATH", format!("{}{}", block(new), block(old))),
            ("PATH", format!("{}{}/usr/local/bin:/usr/bin:/bin", bins(new), bins(old))),
            ("HOME", "/home/player".into()),
            ("XDG_CURRENT_DESKTOP", "KDE".into()),
        ].into_iter().map(|(k, v)| (k.into(), v.into())).collect();
        // the system's gdbus (GLib >= 2.76) with an AppImage's libglib 2.72 first: the dynamic loader's error, exit 127
        let gdbus = "case \":$LD_LIBRARY_PATH:\" in *.mount_*) echo 'gdbus: symbol lookup error: gdbus: undefined symbol: g_string_free_and_steal' >&2; exit 127;; esac; exit 0";
        let run = |script: &str, answers| {
            let mut cmd = std::process::Command::new("/bin/sh");
            cmd.env_clear().envs(env.iter().cloned());
            kiln_manage::hostenv::desktop_clean_with(&mut cmd, env.iter().cloned(), Path::new("/"));
            let o = Opener { label: "sh", run: Run::Program("/bin/sh", vec!["-c".into(), script.into()]), wait: Duration::from_secs(3), answers };
            run_command(&o, cmd)
        };
        assert_eq!(run(gdbus, true), Ended::Opened);
        assert_eq!(run(gdbus, false), Ended::Started);
        // and what it sees: no library or program folder of either mount
        assert_eq!(run("case \"$LD_LIBRARY_PATH:$PATH\" in *.mount_*) exit 9;; esac; [ -z \"${LD_LIBRARY_PATH+set}\" ] || exit 8", true), Ended::Opened);
    }

    /// The real start and wait (programs of the test, never the desktop's): an exit with 0 is "started", or "opened"
    /// where it is the file manager's own answer, another exit is a failure with what it wrote to stderr, a missing
    /// program is "not installed", one still running after its wait is taken as started, and the wait is bounded even
    /// when what it started keeps stderr open.
    #[cfg(unix)]
    #[test]
    fn run_opener_waits_for_the_end_and_reads_stderr() {
        use std::time::Instant;
        let sh = |script: &str, wait_ms| Opener { label: "sh", run: Run::Program("/bin/sh", vec!["-c".into(), script.into()]), wait: Duration::from_millis(wait_ms), answers: false };
        assert_eq!(run_opener(&sh("exit 0", 3000)), Ended::Started);
        assert_eq!(run_opener(&Opener { answers: true, ..sh("exit 0", 3000) }), Ended::Opened);
        assert_eq!(run_opener(&sh("printf 'kde-open: could not launch\\n  dolphin\\n' >&2; exit 4", 3000)),
                   Ended::Failed("exit status: 4 (kde-open: could not launch dolphin)".into()));
        assert_eq!(run_opener(&sh("exit 3", 3000)), Ended::Failed("exit status: 3".into()));
        assert_eq!(run_opener(&Opener { label: "x", run: Run::Program("kiln-no-such-opener-164", vec![]), wait: Duration::from_secs(1), answers: false }), Ended::Missing);
        let at = Instant::now();
        assert_eq!(run_opener(&sh("sleep 5", 300)), Ended::Running);
        assert!(at.elapsed() < Duration::from_secs(2), "{:?}", at.elapsed());
        // a program it started keeps stderr: the end is still seen, and the opener's own words are kept
        let at = Instant::now();
        assert_eq!(run_opener(&sh("sleep 5 & echo failed >&2; exit 2", 3000)),
                   Ended::Failed("exit status: 2 (failed)".into()));
        assert!(at.elapsed() < Duration::from_secs(2), "{:?}", at.elapsed());
        // a long stderr is cut
        match run_opener(&sh("i=0; while [ $i -lt 400 ]; do printf 'word '; i=$((i+1)); done >&2; exit 1", 3000)) {
            Ended::Failed(s) => assert!(s.len() < 340 && s.ends_with("...)"), "{s}"),
            e => panic!("{e:?}"),
        }
        // Windows' openers are never run elsewhere
        assert_eq!(run_opener(&Opener { label: "explorer", run: Run::Explorer("x".into()), wait: Duration::ZERO, answers: false }), Ended::Missing);
        assert_eq!(run_opener(&Opener { label: "ShellExecute open", run: Run::ShellOpen("/x".into()), wait: Duration::ZERO, answers: false }), Ended::Missing);
    }

    #[test]
    fn file_uris() {
        assert_eq!(file_uri(Path::new("/home/p/Steam Library/kiln/plugins/perf'diag.dll")),
                   "file:///home/p/Steam%20Library/kiln/plugins/perf%27diag.dll");
    }

    #[test]
    fn ask_for_target_stops_only_the_opened_mod_and_its_files() {
        use std::sync::atomic::{AtomicBool, Ordering};
        let root = kiln_manage::library::TempDir::new(&std::env::temp_dir(), "reveal-give-way").unwrap();
        let mod_a = root.path().join("mod-a");
        let mod_b = root.path().join("mod-b");
        std::fs::create_dir_all(mod_a.join("assets")).unwrap();
        std::fs::create_dir_all(mod_b.join("assets")).unwrap();
        std::fs::write(mod_a.join("kiln.mod.json"), br#"{"id":"mod-a"}"#).unwrap();
        std::fs::write(mod_a.join("assets/cook.json"), br#"{}"#).unwrap();
        std::fs::write(mod_b.join("kiln.mod.json"), br#"{"id":"mod-b"}"#).unwrap();

        let (tx_a, rx_a) = std::sync::mpsc::channel();
        let (tx_b, rx_b) = std::sync::mpsc::channel();
        let done_b = AtomicBool::new(false);
        let b_wanted = AtomicBool::new(false);
        let mod_a_c = mod_a.clone();
        let mod_b_c = mod_b.clone();
        std::thread::scope(|s| {
            let h_a = s.spawn(move || {
                let bg = kiln_manage::give_way::background(&[&mod_a_c]).unwrap().unwrap();
                tx_a.send(()).unwrap();
                while !bg.wanted() {
                    std::thread::sleep(Duration::from_millis(10));
                }
            });
            let h_b = s.spawn(|| {
                let bg = kiln_manage::give_way::background(&[&mod_b_c]).unwrap().unwrap();
                tx_b.send(()).unwrap();
                while !done_b.load(Ordering::Acquire) {
                    if bg.wanted() {
                        b_wanted.store(true, Ordering::Release);
                    }
                    std::thread::sleep(Duration::from_millis(10));
                }
            });
            rx_a.recv().unwrap();
            rx_b.recv().unwrap();
            // Opening a nested file inside mod_a asks mod_a off (not mod_b).
            let holds = ask_for_target(&Target::File(mod_a.join("assets/cook.json")));
            h_a.join().unwrap();
            done_b.store(true, Ordering::Release);
            h_b.join().unwrap();
            assert!(!b_wanted.load(Ordering::Acquire), "opening mod_a must not disturb mod_b");
            drop(holds);
        });
    }
}
