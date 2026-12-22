//! (0.2.0-dev.32.7) This launcher among the others of its data folder (kiln_manage::launcher_peers): its presence (its pid
//! and version, outside the data folder), the requests another launcher sends it ("show": the window comes forward;
//! "quit": the window closes as its own close button does, the page's close guard included), and, for a start that
//! waits for another launcher (crate::snapshot::startup, phase "elsewhere"), the launchers that hold the folder and the
//! three ways on: Show it, Close it and continue (asked first; ended only after the player confirms, and only a process
//! the kernel confirms holds the folder's lock and runs the launcher's program), Quit.

use kiln_manage::launcher_peers::{self as lp, Holder, LockId, Request};
use kiln_manage::{Error, ErrorCode};
use serde::Serialize;
use std::path::PathBuf;
use std::sync::Mutex;
use std::time::{Duration, Instant};
use tauri::{AppHandle, Manager};

static ANNOUNCED: Mutex<Option<lp::Announced>> = Mutex::new(None);

/// How long a launcher has to answer a request (it looks about twice a second).
pub const ANSWER_WITHIN: Duration = Duration::from_secs(3);
/// How long a launcher that agreed to close has to let the folder go (its page may still be saving).
pub const CLOSE_WITHIN: Duration = Duration::from_secs(20);
/// How long a launcher ended with SIGTERM has to let the folder go.
pub const END_WITHIN: Duration = Duration::from_secs(10);
/// A request this window gets to later than this after it was read is not acted on: the window was stuck, and the
/// launcher that asked says so by now (less than [`ANSWER_WITHIN`] by the half second between two looks).
const ACT_WITHIN: Duration = Duration::from_secs(2);

/// The data folder's lock file as this process holds it (None: it holds none) and this folder's peers folder (None: the
/// pointer is broken).
fn paths() -> Option<(Option<LockId>, PathBuf)> {
    let f = crate::folder::current();
    let root = f.located().ok()?.dirs.root.clone();
    let lock = f.lock().as_ref().and_then(|l| l.id());
    Some((lock, lp::peers_dir(&lp::default_base(), &root)))
}

/// The launchers other than this one that hold the data folder.
pub fn holders() -> Vec<Holder> {
    paths().map(|(lock, peers)| lp::holders(lock, &peers)).unwrap_or_default()
}

/// This launcher's presence, from the moment it is the one for its data folder (crate::instance): a start right after it
/// finds it while its window is still coming. Best effort (a launcher without a presence still runs; the others then
/// see it as an older one).
pub fn announce(version: &str) {
    let Some((_, peers)) = paths() else { return };
    let mut own = ANNOUNCED.lock().unwrap_or_else(|e| e.into_inner());
    if own.is_none() {
        match lp::announce(&peers, std::process::id(), version) {
            Ok(a) => *own = Some(a),
            Err(e) => eprintln!("launcher peers: {}", e.message),
        }
    }
}

/// At setup: this launcher's presence, unless it is there already, and the thread that takes requests.
pub fn start(app: &AppHandle) {
    announce(&app.package_info().version.to_string());
    let app = app.clone();
    std::thread::spawn(move || serve(|peers, req, token| act(&app, peers, req, token)));
}

/// Takes this launcher's requests until it leaves.
pub(crate) fn serve(mut act: impl FnMut(PathBuf, Request, Option<String>)) {
    let pid = std::process::id();
    loop {
        let Some(peers) = ANNOUNCED.lock().unwrap_or_else(|e| e.into_inner()).as_ref().map(|a| a.dir().to_path_buf()) else { return };
        if let Some(req) = lp::take(&peers, pid) {
            let token = lp::take_token(&peers, pid);
            act(peers, req, token);
        }
        std::thread::sleep(Duration::from_millis(500));
    }
}

/// What a request does here, on the thread of the window: a window that is stuck does not answer.
fn act(app: &AppHandle, peers: PathBuf, req: Request, token: Option<String>) {
    crate::commands::app::launcher_log("start", match req {
        Request::Show => "another Kiln Launcher that was started asked this window to come forward",
        Request::Quit => "another Kiln Launcher that was started asked this one to close",
    });
    let (a, read) = (app.clone(), Instant::now());
    let _ = app.run_on_main_thread(move || {
        if read.elapsed() > ACT_WITHIN { return; }
        let window = a.get_webview_window("main");
        // "show" is answered only by a launcher with a window to show: the asking one quits on that answer
        if window.is_none() && req == Request::Show { return; }
        let _ = lp::answer(&peers, std::process::id(), req);
        let Some(w) = window else { return a.exit(0) };
        // shown, restored, focused: also out of the tray (crate::tray)
        come_forward(&a, token);
        // as the window's own close: the page may still ask about unsaved work, in this window, now in front. The tray's
        // Quit path: this close quits even with "Keep running in the tray when closed" on (the other launcher asked)
        if req == Request::Quit {
            crate::tray::quit_next_close();
            let _ = w.close();
        }
    });
}

#[cfg(not(target_os = "linux"))]
fn come_forward(app: &AppHandle, _token: Option<String>) {
    crate::tray::show_window(app);
}

/// The window in front of the others. Wayland lets a program raise its window only with the activation token the desktop
/// gave the start that asks, and a start from a menu, a key or a terminal often has none. A window that did not get the
/// focus is taken down and shown again then, once: a new window comes to the front. (X11: the token has the click's
/// time, which a desktop that guards the focus looks at.)
#[cfg(target_os = "linux")]
fn come_forward(app: &AppHandle, token: Option<String>) {
    use gtk::gdk::prelude::DisplayExtManual;
    use gtk::prelude::*;
    let Some(w) = app.get_webview_window("main").and_then(|w| w.gtk_window().ok()) else { return };
    let (wayland, was_visible) = (w.display().backend().is_wayland(), w.is_visible());
    match token {
        Some(t) if wayland => wayland_token(&w.display(), &t),
        Some(t) => w.set_startup_id(&t),
        None => {}
    }
    crate::tray::show_window(app);
    if wayland && was_visible {
        gtk::glib::timeout_add_local_once(Duration::from_millis(400), move || {
            // a question of the launcher's own stays in front of its window only while that one stays up
            let asks = gtk::Window::list_toplevels().iter().any(|t| t.is_visible() && t != w.upcast_ref::<gtk::Widget>());
            if !w.is_visible() || w.is_active() || asks {
                return;
            }
            w.hide();
            w.show();
            w.present();
        });
    }
}

/// The token the window's next `present` uses.
#[cfg(target_os = "linux")]
fn wayland_token(display: &gtk::gdk::Display, token: &str) {
    use gtk::glib::translate::ToGlibPtr;
    unsafe extern "C" {
        fn gdk_wayland_display_set_startup_notification_id(display: *mut gtk::gdk::ffi::GdkDisplay, startup_id: *const std::ffi::c_char);
    }
    let Ok(token) = std::ffi::CString::new(token) else { return };
    // SAFETY: the display is GDK's Wayland one (the caller checked), and GDK copies the string.
    unsafe { gdk_wayland_display_set_startup_notification_id(display.to_glib_none().0, token.as_ptr()) }
}

/// Asks the launcher `pid` to bring its window forward, with what this start may pass on for that: Linux, the desktop's
/// activation token; Windows, the right to come to the front (it belongs to the program the player just started).
pub(crate) fn ask_to_show(peers: &std::path::Path, pid: u32) -> Result<(), Error> {
    #[cfg(target_os = "linux")]
    if let Some(token) = ["XDG_ACTIVATION_TOKEN", "DESKTOP_STARTUP_ID"].iter().find_map(|v| std::env::var(v).ok().filter(|t| !t.is_empty())) {
        lp::send_token(peers, pid, &token);
    }
    #[cfg(windows)]
    {
        #[link(name = "user32")]
        unsafe extern "system" {
            fn AllowSetForegroundWindow(process_id: u32) -> i32;
        }
        // SAFETY: a plain Win32 call without pointers; refused (this process has no such right) it changes nothing.
        unsafe { AllowSetForegroundWindow(pid) };
    }
    lp::send(peers, pid, Request::Show)
}

/// (0.2.0-dev.32.9) This launcher runs with its window hidden in the tray (`on`), or shows it again: another start sees
/// it (kiln_manage::launcher_peers::mark_tray) and brings this window forward by itself. Best effort.
pub fn mark_tray(on: bool) {
    let g = ANNOUNCED.lock().unwrap_or_else(|e| e.into_inner());
    let Some(a) = g.as_ref() else { return };
    if let Err(e) = lp::mark_tray(a.dir(), a.pid(), on) {
        eprintln!("launcher peers: {}", e.message);
    }
}

/// At exit: the presence goes.
pub fn leaving() {
    ANNOUNCED.lock().unwrap_or_else(|e| e.into_inner()).take();
}

/// What Close it and continue came to.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum Closed {
    /// It let the folder go: the start may go on (`launcher_peer_retry`).
    Closed,
    /// It does not answer (older than 0.2.0-dev.32.7, or stuck): the page may offer to end it (`canEnd`).
    NoAnswer,
    /// It answered (or was ended) but still holds the folder: it may be asking about unsaved work in its window.
    StillRunning,
}

fn holder(pid: u32) -> Result<Holder, Error> {
    holders().into_iter().find(|h| h.pid == pid)
        .ok_or_else(|| Error::new(ErrorCode::NotFound, "That launcher no longer holds the data folder."))
}

fn wait_until(within: Duration, mut done: impl FnMut() -> bool) -> bool {
    let until = Instant::now() + within;
    loop {
        if done() { return true; }
        if Instant::now() >= until { return false; }
        std::thread::sleep(Duration::from_millis(200));
    }
}

/// Show it: asks `pid` to bring its window forward. True: it answered (this launcher may quit now).
pub fn show(pid: u32) -> Result<bool, Error> {
    let h = holder(pid)?;
    let (_, peers) = paths().ok_or_else(|| Error::invalid("No data folder."))?;
    if !h.answers { return Ok(false); }
    ask_to_show(&peers, pid)?;
    let shown = wait_until(ANSWER_WITHIN, || lp::answered(&peers, pid) == Some(Request::Show));
    // no answer: the request goes, so that launcher does not act on it later, when no one waits any more
    if !shown { lp::withdraw(&peers, pid); }
    Ok(shown)
}

/// Close it and continue: asks `pid` to close (`end`: false), or ends it (`end`: true, after the player confirmed; only a
/// process the kernel confirms, kiln_manage::launcher_peers::terminate). Then waits for it to let the folder go.
pub fn close(pid: u32, end: bool) -> Result<Closed, Error> {
    let h = holder(pid)?;
    let (lock, peers) = paths().ok_or_else(|| Error::invalid("No data folder."))?;
    let gone = || !lp::still_holds(lock, &peers, pid);
    if end {
        let Some(lock) = lock.filter(|_| h.can_end) else {
            return Err(Error::new(ErrorCode::Refused, "Kiln cannot end that launcher on this system. Close it yourself."));
        };
        lp::terminate(lock, pid)?;
        crate::commands::app::launcher_log("start", &format!(
            "ended the Kiln Launcher that held the data folder (pid {pid}, {}) after the player confirmed",
            h.version.as_deref().unwrap_or("version not known")));
        return Ok(if wait_until(END_WITHIN, gone) { Closed::Closed } else { Closed::StillRunning });
    }
    if !h.answers { return Ok(Closed::NoAnswer); }
    lp::send(&peers, pid, Request::Quit)?;
    if !wait_until(ANSWER_WITHIN, || lp::answered(&peers, pid) == Some(Request::Quit) || gone()) {
        // the player decides what next (end it, or not): a launcher that wakes up later does not close on this request
        lp::withdraw(&peers, pid);
        return Ok(Closed::NoAnswer);
    }
    Ok(if wait_until(CLOSE_WITHIN, gone) { Closed::Closed } else { Closed::StillRunning })
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A pid that does not hold the folder is never asked, never ended: whatever the page sends.
    #[test]
    fn only_a_launcher_that_holds_the_folder_is_asked_or_ended() {
        let _serial = crate::folder::test_serial();
        let t = std::env::temp_dir().join(format!("kiln-peers-launcher-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        std::fs::create_dir_all(&t).unwrap();
        crate::folder::replace(std::sync::Arc::new(crate::folder::Folder::open(kiln_manage::paths::DataEnv {
            kiln_data_dir: Some(t.clone().into()), ..Default::default()
        })));
        assert!(holders().is_empty(), "this process is no peer of its own");
        let me = std::process::id();
        for pid in [me, 1, u32::MAX] {
            assert_eq!(show(pid).unwrap_err().code, ErrorCode::NotFound);
            assert_eq!(close(pid, false).unwrap_err().code, ErrorCode::NotFound);
            assert_eq!(close(pid, true).unwrap_err().code, ErrorCode::NotFound);
        }
        let _ = std::fs::remove_dir_all(&t);
    }
}
