// Kiln Launcher.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod this_program;

/// Release builds are GUI programs on Windows (no console): `--selftest` attaches to the console it was started from
/// (cmd, PowerShell), so its report is visible there. Output redirected to a file or pipe is left alone.
#[cfg(windows)]
fn attach_parent_console() {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn AttachConsole(process_id: u32) -> i32;
        fn GetStdHandle(std_handle: u32) -> *mut core::ffi::c_void;
    }
    const ATTACH_PARENT_PROCESS: u32 = u32::MAX;
    const STD_OUTPUT_HANDLE: u32 = -11i32 as u32;
    // SAFETY: plain Win32 calls without pointers; failure (no parent console) is harmless.
    unsafe {
        let out = GetStdHandle(STD_OUTPUT_HANDLE);
        if out.is_null() || out as isize == -1 {
            AttachConsole(ATTACH_PARENT_PROCESS);
        }
    }
}

/// URL invocations have their own argument shape. A quote in an OS-supplied link must never turn into a launcher
/// option (especially the console helper or selftest). The registered handlers pass exactly one link.
fn nxm_argument(args: &[String]) -> Result<Option<&str>, ()> {
    let is_url = |s: &str| s.get(..6).is_some_and(|p| p.eq_ignore_ascii_case("nxm://"));
    if !args.iter().skip(1).any(|a| a == "--nxm" || is_url(a)) { return Ok(None); }
    match args {
        [_, flag, url] if flag == "--nxm" && is_url(url) => Ok(Some(url)),
        [_, url] if is_url(url) => Ok(Some(url)),
        _ => Err(()),
    }
}

/// A kiln:// link (Crucible): `--link <url>` (what Kiln registers) or a bare `kiln:` argument, nothing else with it. The
/// system sends every link of the `kiln:` kind here, also one without the slashes: the window says it cannot open that.
fn link_argument(args: &[String]) -> Result<Option<&str>, ()> {
    let is_url = |s: &str| s.get(..5).is_some_and(|p| p.eq_ignore_ascii_case("kiln:"));
    if !args.iter().skip(1).any(|a| a == "--link" || is_url(a)) { return Ok(None); }
    match args {
        [_, flag, url] if flag == "--link" && is_url(url) => Ok(Some(url)),
        [_, url] if is_url(url) => Ok(Some(url)),
        _ => Err(()),
    }
}

/// `--mcp` and nothing else (a link or a file with it is not this start).
fn mcp_argument(args: &[String]) -> bool {
    matches!(args, [_, flag] if flag == kiln_launcher_lib::mcp::bridge::ARG)
}

fn main() {
    // What this program is, Kiln's version with it, before anything can ask (kiln_launcher_lib::program)
    let program = kiln_launcher_lib::program::set(this_program::this_program());
    // `<launcher> --cook-clips`: hidden compiled skeletal clip cooker for animcook. Checked on raw OS strings before
    // `args()` (never panics on non-UTF-8 argv[0]), before single-instance locking, update checks, or any window.
    let args_os: Vec<std::ffi::OsString> = std::env::args_os().collect();
    if kiln_manage::cookclips::is_cli_arg_os(&args_os) {
        std::process::exit(kiln_manage::cookclips::run_stdio());
    }
    if kiln_manage::cookmodels::is_cli_arg_os(&args_os) {
        std::process::exit(kiln_manage::cookmodels::run_stdio());
    }
    if kiln_manage::cooksounds::is_cli_arg_os(&args_os) {
        std::process::exit(kiln_manage::cooksounds::run_stdio());
    }
    // `<launcher> --kiln-ctrl-c <pid>`: the short-lived helper that sends a Windows server its Ctrl-C (Stop), so the
    // launcher itself never attaches to the server's console (kiln_manage::server::run::set_ctrl_c_helper)
    let args: Vec<String> = std::env::args().collect();
    // Never fall through to the full launcher on a malformed elevated invocation.
    if args.get(1).is_some_and(|a| a == kiln_manage::doctor::admin::HELPER_ARG) {
        std::process::exit(match args.as_slice() {
            [_, _, choice, plan] => kiln_manage::doctor::admin::helper_main(choice, plan),
            _ => kiln_manage::doctor::admin::Exit::NotAllowed as i32,
        });
    }
    let nxm = match nxm_argument(&args) {
        Ok(link) => link,
        Err(()) => std::process::exit(1),
    };
    let link = match link_argument(&args) {
        Ok(link) => link,
        Err(()) => std::process::exit(1),
    };
    if args.len() == 3 && args[1] == kiln_manage::server::run::CTRL_C_HELPER_ARG {
        let pid = args[2].parse::<u32>().unwrap_or(0);
        std::process::exit(if pid == 0 { 1 } else { kiln_manage::server::run::ctrl_c_helper_main(pid) });
    }
    // `<launcher> --mcp` (alone): the stdio MCP server an AI assistant's client starts, a relay to the running launcher's
    // server (Settings > Advanced > AI assistants; crate::mcp::bridge). No window, no data folder lock, nothing written.
    // On Windows the release exe is a GUI program: the client's pipes are its stdin and stdout all the same.
    if mcp_argument(&args) {
        std::process::exit(kiln_launcher_lib::mcp::bridge::main());
    }
    if let Ok(exe) = std::env::current_exe() {
        kiln_manage::server::run::set_ctrl_c_helper(exe);
    }
    let appimage = if cfg!(target_os = "linux") {
        std::env::var_os("APPIMAGE").filter(|a| !a.is_empty()).map(std::path::PathBuf::from)
    } else {
        None
    };
    if let Some(exe) = appimage {
        kiln_manage::cookclips::set_helper_from_env(exe);
    } else if let Ok(exe) = std::env::current_exe() {
        kiln_manage::cookclips::set_helper(exe);
    }
    // `--nxm <link>` (what Kiln registers as the nxm:// handler) or a bare `nxm://` argument: another game's link goes to
    // its mod manager and this process ends; one for this game is held for the window (given to it once the data folder's
    // gates open, lib.rs `after_snapshot`), or handed to the launcher that runs (`instance::entry` below)
    if let Some(url) = nxm
        && !kiln_launcher_lib::nxm_entry(url)
    {
        std::process::exit(0);
    }
    // `--link <kiln://...>`: held the same way
    if let Some(url) = link {
        kiln_launcher_lib::link_entry(url);
    }
    let file = match kiln_launcher_lib::mod_files::argument(&args) {
        Ok(file) => file,
        Err(()) => std::process::exit(1),
    };
    if let Some(path) = file { kiln_launcher_lib::mod_files::entry(path); }
    if file.is_none() && nxm.is_none() && link.is_none() && args.iter().any(|a| a == "--selftest") {
        #[cfg(windows)]
        attach_parent_console();
        std::process::exit(kiln_launcher_lib::selftest());
    }
    // One launcher per data folder: a launcher that runs comes forward, with this start's link or file, and this process
    // ends (instance.rs)
    let carries = nxm.is_some() || link.is_some() || file.is_some();
    let options = if carries { &[] } else { args.get(1..).unwrap_or_default() };
    if !kiln_launcher_lib::instance::entry(options, carries) {
        std::process::exit(0);
    }
    // Windows: the AppUserModelID of the installer's shortcuts, so the pinned shortcut and the window are one button
    #[cfg(windows)]
    kiln_launcher_lib::desktop::set_app_user_model_id();
    // the window's Wayland app id and X11 WM_CLASS: `kiln-launcher`, whatever the executable is called, so taskbars and
    // docks find the entry and its icon (desktop.rs)
    #[cfg(target_os = "linux")]
    kiln_launcher_lib::desktop::set_app_id();
    // How the window is drawn: `--software-render` / `--gpu-render` (here, after the nxm check above: a link start has
    // no other argument), `KILN_LAUNCHER_RENDER`, the marker; software mode's variables, the watchdog (render.rs). And
    // WebKit's DMA-BUF renderer (0.2.0-dev.29.19): on by default (compositing; up to 29.18 always off here, for "Gdk
    // Error 71 (Protocol error)" on GNOME + NVIDIA, which made large windows lag), with its start guard and the
    // watchdog's step without it before software mode; `--dmabuf` / `--no-dmabuf`, `KILN_LAUNCHER_DMABUF`, and the
    // user's own WEBKIT_DISABLE_DMABUF_RENDERER, which always wins (render.rs).
    #[cfg(target_os = "linux")]
    kiln_launcher_lib::render::prepare(&args);
    // WebKit's sandbox (`--no-webkit-sandbox` / `--webkit-sandbox`, KILN_LAUNCHER_WEBKIT_SANDBOX, the marker; its
    // variable before GTK and WebKit start), the probe of bwrap and, when WebKit would run a sandbox that cannot start,
    // the player's message (sandbox.rs, dialog.rs). Then the render watchdog.
    #[cfg(target_os = "linux")]
    kiln_launcher_lib::sandbox::prepare(&args);
    #[cfg(target_os = "linux")]
    kiln_launcher_lib::render::watch();
    kiln_launcher_lib::run(program)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Every way in (a window, a link, `--mcp`, `--selftest`, a helper) starts here, so nothing may come before it.
    #[test]
    fn main_says_what_this_program_is_before_anything_else() {
        let main = include_str!("main.rs").split("\nfn main() {\n").nth(1).unwrap();
        let first = main.lines().map(str::trim).find(|l| !l.is_empty() && !l.starts_with("//")).unwrap();
        assert_eq!(first, "let program = kiln_launcher_lib::program::set(this_program::this_program());");
    }

    #[test]
    fn the_feature_is_the_distribution() {
        let p = this_program::this_program();
        assert_eq!(p.self_update.is_some(), cfg!(feature = "self-update"));
        assert_eq!(p.mod_updates.is_some(), cfg!(feature = "self-update"));
        assert_eq!(p.distribution_marker, if cfg!(feature = "self-update") { "KILN-LAUNCHER-DISTRIBUTION:direct:self-update=1" }
            else { "KILN-LAUNCHER-DISTRIBUTION:nexus:self-update=0" });
        // only a direct build downloads its runtime (Cargo.toml: runtime-fetch brings self-update)
        assert_eq!(p.runtime.is_some(), cfg!(feature = "runtime-fetch"));
        assert!(p.runtime_marker.ends_with(if cfg!(feature = "runtime-fetch") { ":fetch" } else { ":carried" }));
        assert!(cfg!(feature = "self-update") || !cfg!(feature = "runtime-fetch"));
        // the tests are built without a channel, a beta number and a runtime pin
        assert_eq!((p.channel, p.beta, p.base_release), ("", "", ""));
        assert!(p.runtime.and_then(|r| r.version()).is_none());
        #[cfg(feature = "runtime-fetch")]
        assert!(include_str!(concat!(env!("OUT_DIR"), "/kiln-runtime-pin.json")).is_empty());
    }

    // test = true: no second copy of the macOS Info.plist section (this_program's context already embeds it; two copies of the
    // `_EMBED_INFO_PLIST` symbol in this test binary do not link on macOS). The config is the same.
    fn context() -> tauri::Context {
        tauri::generate_context!(test = true)
    }

    #[test]
    fn embedded_updater_config_matches_the_feature() {
        let context = context();
        assert_eq!(context.config().plugins.0.contains_key("updater"), cfg!(feature = "self-update"));
        #[cfg(feature = "self-update")]
        assert!(context.config().plugins.0["updater"].get("pubkey").is_some());
    }

    #[test]
    fn main_window_config_defers_creation_with_expected_defaults() {
        let context = context();
        let cfg = context.config().app.windows.iter().find(|w| w.label == "main").expect("main window config");
        assert!(!cfg.create, "main window creation must be deferred to setup to avoid a default-size flash");
        let bounds = kiln_launcher_lib::window::bounds_from_config(cfg);
        assert_eq!((bounds.default_width, bounds.default_height, bounds.min_width, bounds.min_height), (1280, 800, 1024, 640));
    }

    fn args(tail: &[&str]) -> Vec<String> { std::iter::once("kiln").chain(tail.iter().copied()).map(str::to_string).collect() }
    #[test]
    fn nxm_invocations_cannot_inject_launcher_options() {
        let url = "nxm://enshrouded/mods/1/files/2";
        assert_eq!(nxm_argument(&args(&["--nxm", url])), Ok(Some(url)));
        assert_eq!(nxm_argument(&args(&[url])), Ok(Some(url)));
        assert_eq!(nxm_argument(&args(&["--selftest"])), Ok(None));
        for tail in [vec!["--nxm"], vec!["--nxm", "--selftest"], vec!["--nxm", url, "--kiln-ctrl-c", "1"], vec!["--kiln-ctrl-c", "1", url], vec![url, "--selftest"],
            vec!["--nxm", url, "--software-render"], vec!["--gpu-render", url], vec!["--nxm", url, "--no-webkit-sandbox"],
            vec!["--nxm", url, "--no-dmabuf"], vec!["--dmabuf", url], vec![url, "--no-dmabuf"]] {
            assert!(nxm_argument(&args(&tail)).is_err());
        }
    }

    #[test]
    fn mcp_is_the_only_argument() {
        assert!(mcp_argument(&args(&["--mcp"])));
        for tail in [vec![], vec!["--mcp", "--selftest"], vec!["--selftest", "--mcp"], vec!["--mcp", "nxm://enshrouded/mods/1/files/2"],
            vec!["--link", "kiln://crucible/H7QK-3MZP", "--mcp"], vec!["--MCP"]] {
            assert!(!mcp_argument(&args(&tail)), "{tail:?}");
        }
        // a link start with --mcp beside it stays a refused link start, never the bridge
        assert!(nxm_argument(&args(&["--nxm", "nxm://enshrouded/mods/1/files/2", "--mcp"])).is_err());
    }

    #[test]
    fn link_invocations_cannot_inject_launcher_options() {
        let url = "kiln://crucible/H7QK-3MZP";
        assert_eq!(link_argument(&args(&["--link", url])), Ok(Some(url)));
        assert_eq!(link_argument(&args(&[url])), Ok(Some(url)));
        assert_eq!(link_argument(&args(&["--link", "kiln:later"])), Ok(Some("kiln:later")));
        assert_eq!(link_argument(&args(&["--deck"])), Ok(None));
        for tail in [vec!["--link"], vec!["--link", "--selftest"], vec!["--link", url, "--selftest"], vec![url, "--software-render"],
            vec!["--kiln-ctrl-c", "1", url], vec!["--link", "nxm://enshrouded/mods/1/files/2"]] {
            assert!(link_argument(&args(&tail)).is_err(), "{tail:?}");
        }
        // a mod link (kiln_manage::install_link) starts the same way, and nothing rides along with it either
        let m = "kiln://mod?url=https%3A%2F%2Fgithub.com%2Fme%2Fnight-owl%2Freleases%2Flatest%2Fdownload%2Fnight-owl.kiln";
        assert_eq!(link_argument(&args(&["--link", m])), Ok(Some(m)));
        assert_eq!(link_argument(&args(&[m])), Ok(Some(m)));
        for tail in [vec!["--link", m, "--selftest"], vec![m, "--mcp"], vec!["--software-render", m], vec!["--link", m, m]] {
            assert!(link_argument(&args(&tail)).is_err(), "{tail:?}");
        }
    }
}
