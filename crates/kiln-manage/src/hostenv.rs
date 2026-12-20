// SPDX-License-Identifier: MIT
//! The environment of programs the launcher starts on the host.
//!
//! The launcher's Linux AppImage runs under AppRun, which points the process at the files inside the mounted image:
//! `PYTHONHOME`, `PYTHONPATH`, `PERLLIB`, `LD_LIBRARY_PATH`, `PATH`, `XDG_DATA_DIRS`, `QT_PLUGIN_PATH`,
//! `GSETTINGS_SCHEMA_DIR`, the GStreamer plugin paths, all with entries under `$APPDIR`. A child process inherits them.
//! On 2026-11-11 a player pressed Play while Steam was closed: `xdg-open steam://...` started Steam with that
//! environment, Proton's launch script (Python) found no standard library under `PYTHONHOME=$APPDIR/usr/` ("Fatal
//! Python error: Failed to import encodings module"), and every game start of that Steam session ended within two
//! seconds, before the game's exe ran.
//!
//! So a program of the host is started through [`command`] (or a `Command` passed to [`clean`]): every entry of the
//! AppImage's is taken out of every variable, a variable left empty is removed, and the AppImage's own variables
//! (`APPDIR`, `APPIMAGE`, `ARGV0`, `OWD`) do not go along. Outside an AppImage (`APPDIR` unset) nothing changes.
//!
//! An entry is the AppImage's when it lies under `$APPDIR` (as written, or as the file system resolves it), or inside
//! a folder an AppImage runtime makes in the temporary folder (`$TMPDIR` or `/tmp`: a mount `.mount_<name><random>`,
//! an extraction `appimage_extracted_<md5>`), whichever AppImage's that is (kiln#164 on 0.2.0-dev.32, [`AppImage`]):
//! after an update in place the launcher restarts with the previous launcher's environment, whose mount stays, and
//! `$APPDIR` names only the new one. A folder of the player's own named like that elsewhere stays.
//!
//! The desktop's opener (xdg-open, kde-open, gio, gdbus: the launcher's "Open folder", "Open", links) goes through
//! [`desktop_command`]: the session's environment as it was before the AppImage started, as far as it can be told
//! (kiln#164), and a working folder outside the AppImage's mount.
use std::ffi::{OsStr, OsString};
use std::process::Command;

/// The AppImage runtime's own variables: of no use to a program of the host.
#[cfg(unix)]
const OWN: [&str; 4] = ["APPDIR", "APPIMAGE", "ARGV0", "OWD"];

/// The Linux launcher's software mode (launcher/src-tauri/src/render.rs) sets these for its own webview, and names the
/// ones it set (not the user's own) in [`RENDER_SET`], comma-separated; so does its choice against WebKit's DMA-BUF
/// renderer (`WEBKIT_DISABLE_DMABUF_RENDERER`, 0.2.0-dev.29.19: set only where that renderer failed), and its switch to
/// X11 on Wayland (`GDK_BACKEND=x11`, 0.2.0-dev.30: only where WebKit drew without the GPU on Wayland), and its opt-in
/// past Ubuntu WebKit's NVIDIA block (`WEBKIT_FORCE_DMABUF_RENDERER`, with the shared-memory step
/// `WEBKIT_DMABUF_RENDERER_FORCE_SHM`, 0.2.0-dev.30.7). They are the launcher's, not the host's: a Steam, game or server
/// it starts would draw its own window in software (or without DMA-BUF, or past a driver guard it never asked to pass),
/// so a program of the host never gets them.
pub const RENDER_VARS: [&str; 7] = [
    "WEBKIT_DISABLE_COMPOSITING_MODE",
    "WEBKIT_SKIA_ENABLE_CPU_RENDERING",
    "LIBGL_ALWAYS_SOFTWARE",
    "WEBKIT_DISABLE_DMABUF_RENDERER",
    "GDK_BACKEND",
    "WEBKIT_FORCE_DMABUF_RENDERER",
    "WEBKIT_DMABUF_RENDERER_FORCE_SHM",
];
pub const RENDER_SET: &str = "KILN_LAUNCHER_RENDER_SET";
/// (dev.29.18) The Linux launcher turns WebKit's process sandbox off for its own webview when the player chose so
/// (launcher/src-tauri/src/sandbox.rs) and names the variable in [`SANDBOX_SET`] when it set it (not the player's own).
/// A browser or another WebKit program the launcher starts keeps its sandbox: a program of the host never gets it.
pub const SANDBOX_VARS: [&str; 1] = ["WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS"];
pub const SANDBOX_SET: &str = "KILN_LAUNCHER_SANDBOX_SET";

/// Each list variable and the launcher's own variables it may name: what the launcher set for its webview only.
#[cfg(unix)]
const LAUNCHER_ONLY: [(&str, &[&str]); 2] = [(RENDER_SET, &RENDER_VARS), (SANDBOX_SET, &SANDBOX_VARS)];

/// [`RENDER_SET`], [`SANDBOX_SET`] and the variables they name ([`RENDER_VARS`], [`SANDBOX_VARS`]), as removals. Any
/// other name in a list is left alone.
#[cfg(unix)]
fn launcher_only_removals(vars: &[(OsString, OsString)]) -> Vec<(OsString, Option<OsString>)> {
    let mut out: Vec<(OsString, Option<OsString>)> = Vec::new();
    for (set, names) in LAUNCHER_ONLY {
        let Some((_, list)) = vars.iter().find(|(k, _)| k == set) else { continue };
        let list = list.to_string_lossy();
        out.extend(names.iter()
            .filter(|v| list.split(',').any(|x| x.trim() == **v) && vars.iter().any(|(k, _)| k == **v))
            .map(|v| (OsString::from(v), None)));
        out.push((OsString::from(set), None));
    }
    out
}

/// What the launcher's environment says of the AppImage it runs from: which entries are the AppImage's.
///
/// The type 2 runtime (github.com/AppImage/type2-runtime, the shipped AppImage's fedfad5) mounts the image at
/// `$TMPDIR/.mount_<up to 6 bytes of the file's name><6 random>` (`/tmp` without TMPDIR) and sets `APPDIR` to that
/// path as written; AppRun.wrapped (AppImageKit's AppRun.c) starts its entries with its own folder as
/// `realpath("/proc/self/exe")` resolves it. The two differ when TMPDIR ends in `/` or goes through a link (`/home` is
/// a link to `/var/home` on Fedora Atomic systems such as Bazzite). And after an update in place the launcher restarts
/// through Tauri's `AppHandle::restart` with the old launcher's whole environment: the new runtime sets `APPDIR` to the
/// new mount and AppRun.wrapped puts the new mount's entries in front of the old one's, which stays mounted (the new
/// launcher inherited the old runtime's keepalive pipe). So `$APPDIR` alone misses entries: the system's `gdbus`
/// loaded the old mount's libglib 2.72 (kiln#164: "undefined symbol: g_string_free_and_steal").
///
/// A runtime makes its folders ([`runtime_folder`]) directly in its temporary folder, `$TMPDIR` or `/tmp`, and nowhere
/// else: a folder of the player's own with a name of that form elsewhere (`~/.mount_nas001`, an AppImage they extracted
/// and installed on purpose) is the host's.
#[cfg(unix)]
struct AppImage {
    /// `$APPDIR` tidied ([`tidy`]), and as the file system resolves it when that differs.
    roots: Vec<Vec<u8>>,
    /// Where a runtime makes its folders, absolute and tidied, as written and as resolved: `$TMPDIR` (when set), `/tmp`,
    /// and the folder `$APPDIR` is in.
    temp: Vec<Vec<u8>>,
}

#[cfg(unix)]
impl AppImage {
    /// None outside an AppImage: `APPDIR` unset, empty or `/`. `real` resolves a path (links, `.`, `..`) when it exists.
    fn of(vars: &[(OsString, OsString)], real: &dyn Fn(&std::path::Path) -> Option<std::path::PathBuf>) -> Option<Self> {
        use std::os::unix::ffi::OsStrExt;
        let get = |name: &str| vars.iter().find(|(k, _)| k == name).map(|(_, v)| v.as_os_str()).filter(|v| !v.is_empty());
        // `p` tidied and as `real` resolves it (when it does), each once
        let forms = |p: &OsStr| -> Vec<Vec<u8>> {
            let mut out = vec![tidy(p.as_bytes())];
            if let Some(r) = real(std::path::Path::new(p)) {
                let r = tidy(r.as_os_str().as_bytes());
                if !out.contains(&r) {
                    out.push(r);
                }
            }
            out
        };
        let roots: Vec<Vec<u8>> = forms(get("APPDIR")?).into_iter().filter(|r| r.len() > 1).collect();
        if roots.is_empty() {
            return None;
        }
        let mut temp: Vec<Vec<u8>> = Vec::new();
        let mut add = |p: Vec<u8>| {
            if p.first() == Some(&b'/') && !temp.contains(&p) {
                temp.push(p);
            }
        };
        for t in get("TMPDIR").into_iter().chain([OsStr::new("/tmp")]) {
            forms(t).into_iter().for_each(&mut add);
        }
        for r in &roots {
            if let Some(i) = r.iter().rposition(|b| *b == b'/') {
                add(if i == 0 { b"/".to_vec() } else { r[..i].to_vec() });
            }
        }
        Some(Self { roots, temp })
    }

    /// `entry` (an entry of a list, or a path) is the AppImage's: under one of [`Self::roots`], or inside a folder an
    /// AppImage runtime makes ([`runtime_folder`]) in one of [`Self::temp`], whichever AppImage's it is.
    fn owns(&self, entry: &[u8]) -> bool {
        let e = tidy(entry);
        self.roots.iter().any(|r| under(&e, r))
            || self.temp.iter().any(|t| {
                let rest = if t == b"/" { e.strip_prefix(b"/") } else { e.strip_prefix(t.as_slice()).and_then(|r| r.strip_prefix(b"/")) };
                rest.and_then(|r| r.split(|b| *b == b'/').next()).is_some_and(runtime_folder)
            })
    }
}

/// A folder an AppImage runtime makes for a running AppImage in its temporary folder, by its name:
/// - its mount, `.mount_` + up to 6 bytes of the AppImage file's name + 6 letters or digits (mkdtemp's): the type 2
///   runtime and AppImageKit's (whose type 1 mount had no name part: `.mount_` + 6);
/// - `--appimage-extract-and-run`'s folder, `appimage_extracted_` + the file's MD5 in hex.
#[cfg(unix)]
fn runtime_folder(name: &[u8]) -> bool {
    let mount = name.starts_with(b".mount_")
        && (13..=19).contains(&name.len())
        && name[name.len() - 6..].iter().all(u8::is_ascii_alphanumeric);
    let extracted = name.strip_prefix(b"appimage_extracted_").is_some_and(|h| h.len() == 32 && h.iter().all(u8::is_ascii_hexdigit));
    mount || extracted
}

/// A path with runs of `/` as one, without `.` folders and without a `/` at its end (`/` itself stays): how
/// `/tmp//.mount_x/./usr/lib/` and `/tmp/.mount_x/usr/lib` compare. `..` stays as written.
#[cfg(unix)]
fn tidy(p: &[u8]) -> Vec<u8> {
    let parts: Vec<&[u8]> = p.split(|b| *b == b'/').filter(|s| !s.is_empty() && *s != b".").collect();
    let mut out = if p.first() == Some(&b'/') { vec![b'/'] } else { Vec::new() };
    out.extend(parts.join(&b'/'));
    out
}

/// The real path of `p` when it exists (`std::fs::canonicalize`).
#[cfg(unix)]
fn real_path(p: &std::path::Path) -> Option<std::path::PathBuf> {
    std::fs::canonicalize(p).ok()
}

/// What has to change in `vars` (a process environment) before a host program gets it: `(name, None)` removes the
/// variable, `(name, Some(value))` replaces it. The launcher's own software-mode variables ([`RENDER_SET`]) always
/// go; the rest is empty when `APPDIR` is unset or empty.
///
/// A value is read as a `:`-separated list (a single path is a list of one). An entry is the AppImage's as
/// [`AppImage::owns`] says; AppRun writes `$APPDIR/usr/lib/:$OLD`, so with nothing in `$OLD` the list ends in an empty
/// entry, which for `PATH`-like variables means the current folder: empty entries at the ends go with them.
#[cfg(unix)]
pub fn changes<I>(vars: I) -> Vec<(OsString, Option<OsString>)>
where
    I: IntoIterator<Item = (OsString, OsString)>,
{
    changes_with(vars, &real_path)
}

/// [`changes`], with `real` resolving `$APPDIR`.
#[cfg(unix)]
fn changes_with<I>(vars: I, real: &dyn Fn(&std::path::Path) -> Option<std::path::PathBuf>) -> Vec<(OsString, Option<OsString>)>
where
    I: IntoIterator<Item = (OsString, OsString)>,
{
    use std::os::unix::ffi::{OsStrExt, OsStringExt};
    let vars: Vec<(OsString, OsString)> = vars.into_iter().collect();
    let mut out = launcher_only_removals(&vars);
    let Some(image) = AppImage::of(&vars, real) else { return out };
    for (name, value) in &vars {
        if out.iter().any(|(k, _)| k == name) {
            continue;  // a software-mode variable already removed
        }
        if OWN.iter().any(|own| name == own) {
            out.push((name.clone(), None));
            continue;
        }
        // The Linux dynamic loader accepts additional separators for these two variables.
        let entries: Vec<&[u8]> = value.as_bytes().split(|b| *b == b':' || (name == "LD_PRELOAD" && *b == b' ')
            || (name == "LD_LIBRARY_PATH" && *b == b';')).collect();
        if !entries.iter().any(|e| image.owns(e)) { continue; }
        let mut kept: Vec<&[u8]> = entries.into_iter().filter(|e| !image.owns(e)).collect();
        while kept.last().is_some_and(|e| e.is_empty()) { kept.pop(); }
        while kept.first().is_some_and(|e| e.is_empty()) { kept.remove(0); }
        out.push((name.clone(), (!kept.is_empty()).then(|| OsString::from_vec(kept.join(&b':')))));
    }
    out
}

/// Windows has no AppImage: nothing to change.
#[cfg(not(unix))]
pub fn changes<I>(_vars: I) -> Vec<(OsString, Option<OsString>)>
where
    I: IntoIterator<Item = (OsString, OsString)>,
{
    Vec::new()
}

/// Applies [`changes`] of `vars` to `cmd`. Call it before the caller's own `env` calls: those then win.
pub fn clean_with<I>(cmd: &mut Command, vars: I) -> &mut Command
where
    I: IntoIterator<Item = (OsString, OsString)>,
{
    for (name, value) in changes(vars) {
        match value {
            Some(v) => cmd.env(name, v),
            None => cmd.env_remove(name),
        };
    }
    cmd
}

/// Takes the AppImage's entries out of what `cmd` inherits from this process.
pub fn clean(cmd: &mut Command) -> &mut Command {
    clean_with(cmd, std::env::vars_os())
}

/// A `Command` for a program of the host (Steam, Wine, SteamCMD, tar, ssh, an archive tool): it inherits this
/// process's environment without the AppImage's entries. The desktop's opener: [`desktop_command`].
pub fn command<S: AsRef<OsStr>>(program: S) -> Command {
    let mut cmd = Command::new(program);
    clean(&mut cmd);
    cmd
}

/// The variables a desktop gives the program it starts, for its first window only (Wayland's xdg-activation token, the
/// X11 startup id): the launcher's own, used once by its window.
#[cfg(unix)]
const START_TOKENS: [&str; 2] = ["XDG_ACTIVATION_TOKEN", "DESKTOP_STARTUP_ID"];

/// What the AppImage's start sets that is no path, so [`changes`] cannot tell it from the host's: the GTK hook
/// (apprun-hooks/linuxdeploy-plugin-gtk.sh) sets `GTK_THEME` to `$APPIMAGE_GTK_THEME`, by default `Adwaita:light` or
/// `Adwaita:dark` after the desktop's colour scheme; AppRun sets `PYTHONDONTWRITEBYTECODE=1`.
#[cfg(unix)]
fn appimage_values(vars: &[(OsString, OsString)]) -> Vec<(OsString, Option<OsString>)> {
    let get = |name: &str| vars.iter().find(|(k, _)| k == name).map(|(_, v)| v.as_os_str());
    let mut out = Vec::new();
    if let Some(theme) = get("GTK_THEME")
        && (theme == "Adwaita:light" || theme == "Adwaita:dark" || get("APPIMAGE_GTK_THEME").is_some_and(|t| t == theme))
    {
        out.push((OsString::from("GTK_THEME"), None));
    }
    if get("PYTHONDONTWRITEBYTECODE").is_some_and(|v| v == "1") {
        out.push((OsString::from("PYTHONDONTWRITEBYTECODE"), None));
    }
    out
}

/// `XDG_DATA_DIRS` as the session had it before the AppImage started: the GTK hook writes `$APPDIR/usr/share:/usr/share:`
/// in front of it and AppRun `$APPDIR/usr/share/:` in front of that, once for each AppImage start in the chain (a
/// restart after an update in place adds a second set). [`changes`] takes the AppImage's entries out and keeps the
/// hooks' `/usr/share`, which moves the system's folder ahead of the session's (Flatpak's exports, the desktop's own):
/// the list a program sees is no longer the session's (KDE keeps its application cache per list). A hook's `/usr/share`
/// is the one right after an AppImage's `<folder>/usr/share` (the hook writes it without a `/` at its end, AppRun with
/// one); any other `/usr/share` is the session's. None: nothing of the AppImage's in it; Some(None): the session had no
/// list.
#[cfg(unix)]
fn session_data_dirs(vars: &[(OsString, OsString)], image: &AppImage) -> Option<Option<OsString>> {
    use std::os::unix::ffi::{OsStrExt, OsStringExt};
    let value = vars.iter().find(|(k, _)| k == "XDG_DATA_DIRS")?.1.as_bytes();
    let entries: Vec<&[u8]> = value.split(|b| *b == b':').collect();
    if !entries.iter().any(|e| image.owns(e)) {
        return None;
    }
    let mut kept: Vec<&[u8]> = Vec::new();
    let mut after_hook = false;
    for e in entries {
        let owned = image.owns(e);
        let hooks = after_hook && e == b"/usr/share";
        after_hook = owned && e.ends_with(b"/usr/share");
        if !owned && !hooks {
            kept.push(e);
        }
    }
    while kept.last().is_some_and(|e| e.is_empty()) { kept.pop(); }
    while kept.first().is_some_and(|e| e.is_empty()) { kept.remove(0); }
    Some((!kept.is_empty()).then(|| OsString::from_vec(kept.join(&b':'))))
}

/// An entry is under `root` when it is `root` or lies under it (both tidied, `root` without a trailing `/`).
#[cfg(unix)]
fn under(entry: &[u8], root: &[u8]) -> bool {
    entry.strip_prefix(root).is_some_and(|rest| rest.is_empty() || rest[0] == b'/')
}

/// [`changes`] for the desktop's opener (xdg-open, kde-open, gio, gdbus: what shows a folder, a file or a link in
/// the player's own programs), kiln#164: the program the desktop then starts (the file manager, through KDE's
/// launcher or D-Bus) gets the session's environment, not one the AppImage made. On top of [`changes`]:
/// - `XDG_DATA_DIRS` as the session had it (see [`session_data_dirs`]);
/// - the AppImage's values that are no paths: the GTK hook's `GTK_THEME`, AppRun's `PYTHONDONTWRITEBYTECODE`;
/// - the launcher's start-up token (`XDG_ACTIVATION_TOKEN`, `DESKTOP_STARTUP_ID`, in and outside an AppImage): the
///   desktop gave it to the launcher's window, for one use.
#[cfg(unix)]
pub fn desktop_changes<I>(vars: I) -> Vec<(OsString, Option<OsString>)>
where
    I: IntoIterator<Item = (OsString, OsString)>,
{
    desktop_changes_with(vars, &real_path)
}

/// [`desktop_changes`], with `real` resolving `$APPDIR`.
#[cfg(unix)]
fn desktop_changes_with<I>(vars: I, real: &dyn Fn(&std::path::Path) -> Option<std::path::PathBuf>) -> Vec<(OsString, Option<OsString>)>
where
    I: IntoIterator<Item = (OsString, OsString)>,
{
    let vars: Vec<(OsString, OsString)> = vars.into_iter().collect();
    let mut out = changes_with(vars.iter().cloned(), real);
    let mut put = |name: OsString, value: Option<OsString>| {
        out.retain(|(k, _)| *k != name);
        out.push((name, value));
    };
    for t in START_TOKENS {
        if vars.iter().any(|(k, _)| k == t) {
            put(OsString::from(t), None);
        }
    }
    if let Some(image) = AppImage::of(&vars, real) {
        for (name, value) in appimage_values(&vars) {
            put(name, value);
        }
        if let Some(dirs) = session_data_dirs(&vars, &image) {
            put(OsString::from("XDG_DATA_DIRS"), dirs);
        }
    }
    out
}

/// Windows has no AppImage: nothing to change.
#[cfg(not(unix))]
pub fn desktop_changes<I>(_vars: I) -> Vec<(OsString, Option<OsString>)>
where
    I: IntoIterator<Item = (OsString, OsString)>,
{
    Vec::new()
}

/// Where the desktop's opener starts: AppRun starts the launcher in `$APPDIR/usr`, inside the AppImage's mount (gone
/// when the launcher quits); an opener there would start the file manager there. Then `$HOME` (`/` without one). None:
/// `cwd` is the host's, nothing changes.
#[cfg(unix)]
pub fn desktop_dir(cwd: &std::path::Path, vars: &[(OsString, OsString)]) -> Option<std::path::PathBuf> {
    desktop_dir_with(cwd, vars, &real_path)
}

/// [`desktop_dir`], with `real` resolving `$APPDIR` and the temporary folders.
#[cfg(unix)]
fn desktop_dir_with(cwd: &std::path::Path, vars: &[(OsString, OsString)], real: &dyn Fn(&std::path::Path) -> Option<std::path::PathBuf>)
    -> Option<std::path::PathBuf> {
    use std::os::unix::ffi::OsStrExt;
    let image = AppImage::of(vars, real)?;
    if !image.owns(cwd.as_os_str().as_bytes()) {
        return None;
    }
    let home = vars.iter().find(|(k, _)| k == "HOME").map(|(_, v)| std::path::PathBuf::from(v)).filter(|h| h.is_absolute());
    Some(home.unwrap_or_else(|| std::path::PathBuf::from("/")))
}

#[cfg(not(unix))]
pub fn desktop_dir(_cwd: &std::path::Path, _vars: &[(OsString, OsString)]) -> Option<std::path::PathBuf> {
    None
}

/// Applies [`desktop_changes`] of `vars` and [`desktop_dir`] of `cwd` to `cmd`.
pub fn desktop_clean_with<'a, I>(cmd: &'a mut Command, vars: I, cwd: &std::path::Path) -> &'a mut Command
where
    I: IntoIterator<Item = (OsString, OsString)>,
{
    let vars: Vec<(OsString, OsString)> = vars.into_iter().collect();
    for (name, value) in desktop_changes(vars.iter().cloned()) {
        match value {
            Some(v) => cmd.env(name, v),
            None => cmd.env_remove(name),
        };
    }
    if let Some(dir) = desktop_dir(cwd, &vars) {
        cmd.current_dir(dir);
    }
    cmd
}

/// A `Command` for the desktop's opener (xdg-open, kde-open, gio, gdbus): see [`desktop_changes`] and [`desktop_dir`].
pub fn desktop_command<S: AsRef<OsStr>>(program: S) -> Command {
    let mut cmd = Command::new(program);
    let cwd = std::env::current_dir().unwrap_or_default();
    desktop_clean_with(&mut cmd, std::env::vars_os(), &cwd);
    cmd
}

#[cfg(all(test, unix))]
mod tests {
    use super::*;
    use std::path::{Path, PathBuf};

    fn vars(list: &[(&str, &str)]) -> Vec<(OsString, OsString)> {
        list.iter().map(|(k, v)| (OsString::from(k), OsString::from(v))).collect()
    }
    fn of<'a>(changes: &'a [(OsString, Option<OsString>)], name: &str) -> Option<&'a Option<OsString>> {
        changes.iter().find(|(k, _)| k == name).map(|(_, v)| v)
    }
    fn set(value: &str) -> Option<OsString> { Some(OsString::from(value)) }

    /// The environment Steam had on 2026-11-11 after the launcher's AppImage started it (shortened): the mount point
    /// has a space, AppRun's lists end in ":" where the variable was unset before, and Steam had already put its own
    /// folders in front.
    const A: &str = "/tmp/.mount_Kiln LMJEMBn";
    fn seen() -> Vec<(OsString, OsString)> {
        vars(&[
            ("APPDIR", A),
            ("APPIMAGE", "/games/Kiln Launcher_0.2.0-dev.23.2_amd64.AppImage"),
            ("ARGV0", "/games/Kiln Launcher_0.2.0-dev.23.2_amd64.AppImage"),
            ("OWD", "/games"),
            ("PYTHONHOME", "/tmp/.mount_Kiln LMJEMBn/usr/"),
            ("PYTHONPATH", "/tmp/.mount_Kiln LMJEMBn/usr/share/pyshared/:"),
            ("PERLLIB", "/tmp/.mount_Kiln LMJEMBn/usr/share/perl5/:/tmp/.mount_Kiln LMJEMBn/usr/lib/perl5/:"),
            ("GSETTINGS_SCHEMA_DIR", "/tmp/.mount_Kiln LMJEMBn/usr/share/glib-2.0/schemas/:/tmp/.mount_Kiln LMJEMBn//usr/share/glib-2.0/schemas"),
            ("LD_LIBRARY_PATH", "/steam/ubuntu12_32:/steam/pinned_libs_64:/tmp/.mount_Kiln LMJEMBn/usr/lib/:/tmp/.mount_Kiln LMJEMBn/lib/:"),
            ("XDG_DATA_DIRS", "/tmp/.mount_Kiln LMJEMBn/usr/share/:/tmp/.mount_Kiln LMJEMBn/usr/share:/usr/share:/usr/local/share/:/usr/share/"),
            ("PATH", "/steam/bin:/tmp/.mount_Kiln LMJEMBn/usr/bin/:/tmp/.mount_Kiln LMJEMBn/usr/sbin/:/usr/local/bin:/usr/bin"),
            ("HOME", "/home/player"),
            ("LANG", "en_US.UTF-8"),
        ])
    }

    #[test]
    fn the_appimages_entries_leave_and_the_hosts_stay() {
        let c = changes(seen());
        // what broke Proton: gone
        assert_eq!(of(&c, "PYTHONHOME"), Some(&None));
        assert_eq!(of(&c, "PYTHONPATH"), Some(&None), "only AppImage entries and AppRun's trailing ':'");
        assert_eq!(of(&c, "PERLLIB"), Some(&None));
        assert_eq!(of(&c, "GSETTINGS_SCHEMA_DIR"), Some(&None), "an entry with a doubled slash is under APPDIR too");
        // lists that also hold the host's entries keep exactly those, in order, with no empty entry at an end
        assert_eq!(of(&c, "LD_LIBRARY_PATH"), Some(&set("/steam/ubuntu12_32:/steam/pinned_libs_64")));
        assert_eq!(of(&c, "XDG_DATA_DIRS"), Some(&set("/usr/share:/usr/local/share/:/usr/share/")));
        assert_eq!(of(&c, "PATH"), Some(&set("/steam/bin:/usr/local/bin:/usr/bin")));
        // the AppImage's own variables do not go along
        for own in ["APPDIR", "APPIMAGE", "ARGV0", "OWD"] { assert_eq!(of(&c, own), Some(&None), "{own}"); }
        // what has nothing of the AppImage is not touched
        assert_eq!(of(&c, "HOME"), None);
        assert_eq!(of(&c, "LANG"), None);
    }

    #[test]
    fn preload_keeps_host_libraries_around_a_space_separated_mount_entry() {
        let env = vars(&[("APPDIR", M1), ("LD_PRELOAD",
            "/usr/lib/overlay.so /tmp/.mount_kiln_lKoobjE/usr/lib/helper.so:/usr/lib/tracer.so")]);
        assert_eq!(after(&env, &changes(env.clone()), "LD_PRELOAD").as_deref(),
                   Some("/usr/lib/overlay.so:/usr/lib/tracer.so"));
    }

    #[test]
    fn library_path_keeps_host_directories_around_a_semicolon_separated_mount_entry() {
        let env = vars(&[("APPDIR", M1), ("LD_LIBRARY_PATH",
            "/opt/host libs;/tmp/.mount_kiln_lKoobjE/usr/lib:/usr/local/lib")]);
        assert_eq!(after(&env, &changes(env.clone()), "LD_LIBRARY_PATH").as_deref(),
                   Some("/opt/host libs:/usr/local/lib"));
    }

    #[test]
    fn outside_an_appimage_nothing_changes() {
        let mut v = seen();
        v.retain(|(k, _)| k != "APPDIR");
        assert!(changes(v).is_empty(), "no APPDIR: not an AppImage, even with paths that look like one");
        let mut v = seen();
        v.iter_mut().find(|(k, _)| k == "APPDIR").unwrap().1 = OsString::new();
        assert!(changes(v).is_empty(), "an empty APPDIR names no folder");
        assert!(changes(vars(&[("PATH", "/usr/bin"), ("HOME", "/home/p")])).is_empty());
    }

    #[test]
    fn only_entries_under_the_mount_are_the_appimages() {
        let c = changes(vars(&[
            ("APPDIR", "/tmp/.mount_Kiln/"),  // a trailing slash names the same folder
            ("A", "/tmp/.mount_Kiln"),  // the folder itself
            ("B", "/tmp/.mount_Kiln2/usr/lib:/tmp/.mount_Kiln/usr/lib"),  // a sibling with the same prefix is the host's
            ("C", "/data/tmp/.mount_Kiln/usr/lib"),  // the path inside another one is the host's
            ("D", "x:/tmp/.mount_Kiln/y::z"),  // an empty entry in the middle is the host's
            ("E", ":/tmp/.mount_Kiln/y:x"),  // one at the front goes (it would name the current folder)
        ]));
        assert_eq!(of(&c, "A"), Some(&None));
        assert_eq!(of(&c, "B"), Some(&set("/tmp/.mount_Kiln2/usr/lib")));
        assert_eq!(of(&c, "C"), None);
        assert_eq!(of(&c, "D"), Some(&set("x::z")));
        assert_eq!(of(&c, "E"), Some(&set("x")));
    }

    /// The launcher's software mode set its variables (and named them): a host program gets none of those, keeps the
    /// user's own value of the same kind, and an unknown name in the list is not touched. In and outside an AppImage.
    #[test]
    fn the_launchers_software_mode_variables_stay_with_the_launcher() {
        let user = vars(&[
            (RENDER_SET, "WEBKIT_SKIA_ENABLE_CPU_RENDERING, LIBGL_ALWAYS_SOFTWARE,HOME"),
            ("WEBKIT_SKIA_ENABLE_CPU_RENDERING", "1"),
            ("LIBGL_ALWAYS_SOFTWARE", "1"),
            ("WEBKIT_DISABLE_COMPOSITING_MODE", "1"),  // the user's own (not in the list)
            ("HOME", "/home/player"),
        ]);
        for env in [user.clone(), user.iter().cloned().chain(seen()).collect()] {
            let c = changes(env);
            assert_eq!(of(&c, "LIBGL_ALWAYS_SOFTWARE"), Some(&None), "{c:?}");
            assert_eq!(of(&c, "WEBKIT_SKIA_ENABLE_CPU_RENDERING"), Some(&None));
            assert_eq!(of(&c, RENDER_SET), Some(&None));
            assert_eq!(of(&c, "WEBKIT_DISABLE_COMPOSITING_MODE"), None, "the user's own value stays");
            assert_eq!(of(&c, "HOME"), None, "only the software-mode names are taken back");
            assert_eq!(c.iter().filter(|(k, _)| k == "LIBGL_ALWAYS_SOFTWARE").count(), 1, "once");
        }
        // no list: nothing of the kind changes
        assert!(changes(vars(&[("LIBGL_ALWAYS_SOFTWARE", "1")])).is_empty());
    }

    /// (dev.29.19) The launcher's own WEBKIT_DISABLE_DMABUF_RENDERER (set where the DMA-BUF renderer failed) stays with
    /// it; the user's own (not in the list) goes along to Steam as before.
    #[test]
    fn the_launchers_dmabuf_variable_stays_with_the_launcher() {
        let ours = vars(&[(RENDER_SET, "WEBKIT_DISABLE_DMABUF_RENDERER"), ("WEBKIT_DISABLE_DMABUF_RENDERER", "1")]);
        for env in [ours.clone(), ours.iter().cloned().chain(seen()).collect()] {
            let c = changes(env);
            assert_eq!(of(&c, "WEBKIT_DISABLE_DMABUF_RENDERER"), Some(&None), "{c:?}");
            assert_eq!(of(&c, RENDER_SET), Some(&None));
        }
        assert!(changes(vars(&[("WEBKIT_DISABLE_DMABUF_RENDERER", "1")])).is_empty(), "the user's own value goes along");
    }

    /// (dev.30.7) The opt-in past Ubuntu WebKit's NVIDIA block (WEBKIT_FORCE_DMABUF_RENDERER, with its shared-memory
    /// step WEBKIT_DMABUF_RENDERER_FORCE_SHM) is the launcher's own: the game, a server or Steam it starts never gets it.
    #[test]
    fn the_launchers_forced_dmabuf_variables_stay_with_the_launcher() {
        let ours = vars(&[
            (RENDER_SET, "WEBKIT_FORCE_DMABUF_RENDERER,WEBKIT_DMABUF_RENDERER_FORCE_SHM"),
            ("WEBKIT_FORCE_DMABUF_RENDERER", "1"),
            ("WEBKIT_DMABUF_RENDERER_FORCE_SHM", "1"),
        ]);
        for env in [ours.clone(), ours.iter().cloned().chain(seen()).collect()] {
            let c = changes(env);
            for name in ["WEBKIT_FORCE_DMABUF_RENDERER", "WEBKIT_DMABUF_RENDERER_FORCE_SHM"] {
                assert_eq!(of(&c, name), Some(&None), "{name}: {c:?}");
            }
            assert_eq!(of(&c, RENDER_SET), Some(&None));
        }
        // the user's own values (not in the list) go along as before
        assert!(changes(vars(&[("WEBKIT_FORCE_DMABUF_RENDERER", "1"), ("WEBKIT_DMABUF_RENDERER_FORCE_SHM", "1")])).is_empty());
        // and a program really started for the host (a server's Wine, Steam through xdg-open) sees neither. /bin/sh by
        // path: the PATH this command gets is the filtered test one (/usr/bin, no /bin), and macOS has no /usr/bin/sh
        let mut cmd = Command::new("/bin/sh");
        for (k, v) in &ours {
            cmd.env(k, v);
        }
        clean_with(&mut cmd, ours.iter().cloned().chain(seen()));
        let out = cmd.arg("-c")
            .arg("printf %s \"${WEBKIT_FORCE_DMABUF_RENDERER-unset} ${WEBKIT_DMABUF_RENDERER_FORCE_SHM-unset} ${KILN_LAUNCHER_RENDER_SET-unset}\"")
            .output().unwrap();
        assert_eq!(String::from_utf8_lossy(&out.stdout), "unset unset unset");
    }

    /// (dev.29.18) WebKit's sandbox turned off for the launcher's own page: a browser or Steam the launcher starts gets
    /// its sandbox back; a value the player set themselves (not in the list) goes along as before.
    #[test]
    fn the_launchers_sandbox_variable_stays_with_the_launcher() {
        let ours = vars(&[
            (SANDBOX_SET, "WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS"),
            ("WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS", "1"),
            (RENDER_SET, "LIBGL_ALWAYS_SOFTWARE"),
            ("LIBGL_ALWAYS_SOFTWARE", "1"),
        ]);
        for env in [ours.clone(), ours.iter().cloned().chain(seen()).collect()] {
            let c = changes(env);
            assert_eq!(of(&c, "WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS"), Some(&None), "{c:?}");
            assert_eq!(of(&c, SANDBOX_SET), Some(&None));
            assert_eq!(of(&c, "LIBGL_ALWAYS_SOFTWARE"), Some(&None), "both lists are read");
            assert_eq!(c.iter().filter(|(k, _)| k == "WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS").count(), 1, "once");
        }
        // the player's own value: no list, nothing changes
        assert!(changes(vars(&[("WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS", "1")])).is_empty());
    }

    /// kiln#164 (Bazzite KDE, the AppImage from the start menu: "Open folder" did nothing). The desktop's opener gets
    /// what [`changes`] gives every host program, and the session's environment back where the AppImage's start left
    /// more: the GTK hook's `/usr/share` in front of XDG_DATA_DIRS, its GTK_THEME, AppRun's PYTHONDONTWRITEBYTECODE,
    /// and the launcher's own start-up token. The values are the ones the shipped AppImage's AppRun, AppRun.wrapped and
    /// apprun-hooks/linuxdeploy-plugin-gtk.sh write (0.2.0-dev.29.23, read from its squashfs).
    #[test]
    fn the_desktop_opener_gets_the_sessions_environment_back() {
        let mut env = seen();
        env.extend(vars(&[
            ("GTK_THEME", "Adwaita:dark"),
            ("PYTHONDONTWRITEBYTECODE", "1"),
            ("XDG_ACTIVATION_TOKEN", "kwin-1234"),
            ("DESKTOP_STARTUP_ID", "kwin-1234"),
            ("GTK_DATA_PREFIX", A),
            ("GIO_MODULE_DIR", "/tmp/.mount_Kiln LMJEMBn//usr/lib/gio/modules"),
            ("XDG_CURRENT_DESKTOP", "KDE"),
        ]));
        let c = desktop_changes(env.clone());
        // everything changes() does, the same way
        for (name, value) in changes(env.clone()) {
            if name != "XDG_DATA_DIRS" {
                assert_eq!(of(&c, name.to_str().unwrap()), Some(&value), "{name:?}");
            }
        }
        // the hook wrote "$APPDIR/usr/share:/usr/share:" before the session's list, AppRun "$APPDIR/usr/share/:" before
        // that: the session's own list comes back as it was, in its order
        assert_eq!(of(&c, "XDG_DATA_DIRS"), Some(&set("/usr/local/share/:/usr/share/")));
        assert_eq!(of(&changes(env.clone()), "XDG_DATA_DIRS"), Some(&set("/usr/share:/usr/local/share/:/usr/share/")), "changes() as before");
        for name in ["GTK_THEME", "PYTHONDONTWRITEBYTECODE", "XDG_ACTIVATION_TOKEN", "DESKTOP_STARTUP_ID", "GTK_DATA_PREFIX", "GIO_MODULE_DIR"] {
            assert_eq!(of(&c, name), Some(&None), "{name}");
        }
        assert_eq!(of(&c, "XDG_CURRENT_DESKTOP"), None, "the session's desktop stays");
        assert_eq!(of(&c, "HOME"), None);
        assert_eq!(c.iter().filter(|(k, _)| k == "XDG_DATA_DIRS").count(), 1, "once");
    }

    /// The session had no XDG_DATA_DIRS: the opener gets none either (the spec's /usr/local/share:/usr/share), not
    /// the hook's lone /usr/share. A theme the player chose for the AppImage (APPIMAGE_GTK_THEME) is the AppImage's too.
    #[test]
    fn the_desktop_opener_without_a_session_list_and_with_the_players_appimage_theme() {
        let c = desktop_changes(vars(&[
            ("APPDIR", A),
            ("XDG_DATA_DIRS", "/tmp/.mount_Kiln LMJEMBn/usr/share/:/tmp/.mount_Kiln LMJEMBn/usr/share:/usr/share:"),
            ("APPIMAGE_GTK_THEME", "Breeze"),
            ("GTK_THEME", "Breeze"),
        ]));
        assert_eq!(of(&c, "XDG_DATA_DIRS"), Some(&None));
        assert_eq!(of(&c, "GTK_THEME"), Some(&None));
    }

    /// Outside an AppImage the opener's environment is the session's: only a start-up token the launcher was given goes
    /// (it was the launcher window's, for one use); a GTK_THEME, XDG_DATA_DIRS with /usr/share first, or
    /// PYTHONDONTWRITEBYTECODE the player has are theirs. Inside one, a /usr/share that is not the hook's stays.
    #[test]
    fn the_desktop_opener_keeps_what_is_the_players() {
        let own = vars(&[
            ("GTK_THEME", "Adwaita:dark"),
            ("PYTHONDONTWRITEBYTECODE", "1"),
            ("XDG_DATA_DIRS", "/usr/share:/usr/local/share"),
            ("XDG_ACTIVATION_TOKEN", "kwin-1"),
        ]);
        let c = desktop_changes(own.clone());
        assert_eq!(c, vec![(OsString::from("XDG_ACTIVATION_TOKEN"), None)]);
        assert!(desktop_changes(vars(&[("HOME", "/home/p")])).is_empty());
        let c = desktop_changes(vars(&[
            ("APPDIR", A),
            ("XDG_DATA_DIRS", "/usr/share:/tmp/.mount_Kiln LMJEMBn/usr/share:/usr/local/share"),
            ("GTK_THEME", "Breeze-Dark"),
        ]));
        assert_eq!(of(&c, "XDG_DATA_DIRS"), Some(&set("/usr/share:/usr/local/share")), "only the hook's own pair is the AppImage's");
        assert_eq!(of(&c, "GTK_THEME"), None, "not the hook's Adwaita, no APPIMAGE_GTK_THEME: the player's own");
    }

    /// AppRun starts the launcher in $APPDIR/usr (the sandbox probe in a player's launcher.log looked for
    /// "/tmp/.mount_kiln_lKoobjE/usr/././/bin/bwrap"): the desktop's opener starts in the home folder instead, never
    /// inside the AppImage's mount (gone when the launcher quits). A working folder of the host stays as it is.
    #[test]
    fn the_desktop_opener_starts_outside_the_appimage() {
        let env = seen();
        assert_eq!(desktop_dir(Path::new("/tmp/.mount_Kiln LMJEMBn/usr"), &env), Some(PathBuf::from("/home/player")));
        assert_eq!(desktop_dir(Path::new("/tmp/.mount_Kiln LMJEMBn"), &env), Some(PathBuf::from("/home/player")));
        assert_eq!(desktop_dir(Path::new("/tmp/.mount_Kiln LMJEMBn2"), &env), None, "a sibling with the same prefix is the host's");
        assert_eq!(desktop_dir(Path::new("/home/player/Games"), &env), None);
        let no_home: Vec<_> = env.iter().filter(|(k, _)| k != "HOME").cloned().collect();
        assert_eq!(desktop_dir(Path::new("/tmp/.mount_Kiln LMJEMBn/usr"), &no_home), Some(PathBuf::from("/")));
        assert_eq!(desktop_dir(Path::new("/tmp/.mount_Kiln LMJEMBn/usr"), &vars(&[("HOME", "/home/p")])), None, "no AppImage");
    }

    /// A real start: the opener's child sees the session's values, not the AppImage's, and starts in $HOME.
    #[test]
    fn a_desktop_command_runs_with_the_cleaned_environment() {
        let home = std::env::temp_dir();
        let mut env = seen();
        env.retain(|(k, _)| k != "HOME");
        env.push(("HOME".into(), home.clone().into()));
        env.push(("GTK_THEME".into(), "Adwaita:light".into()));
        let mut cmd = Command::new("/bin/sh");
        for (k, v) in &env {
            cmd.env(k, v);
        }
        desktop_clean_with(&mut cmd, env.clone(), Path::new("/tmp/.mount_Kiln LMJEMBn/usr"));
        let out = cmd.arg("-c").arg("printf '%s|%s|%s|%s' \"${GTK_THEME-unset}\" \"${XDG_DATA_DIRS-unset}\" \"${APPDIR-unset}\" \"$(pwd -P)\"").output().unwrap();
        let home = home.canonicalize().unwrap();
        assert_eq!(String::from_utf8_lossy(&out.stdout), format!("unset|/usr/local/share/:/usr/share/|unset|{}", home.display()));
    }

    /// What the shipped AppImage (0.2.0-dev.32, read from its squashfs, never run) gives the launcher when it starts
    /// with the environment `before`: the type 2 runtime (github.com/AppImage/type2-runtime fedfad5) mounts the image
    /// at `mount` (`$TMPDIR/.mount_<6 bytes of the file's name><6 random>`, /tmp without TMPDIR) and sets APPDIR to that
    /// string as written; AppRun sources apprun-hooks/linuxdeploy-plugin-gtk.sh (APPDIR kept) and execs AppRun.wrapped
    /// (AppImageKit's AppRun.c), whose entries start with its own folder as `realpath("/proc/self/exe")` resolves it:
    /// `real`. The values are the hook's lines and AppRun.wrapped's format strings, in their order.
    fn shipped_start(before: &[(OsString, OsString)], mount: &str, real: &str) -> Vec<(OsString, OsString)> {
        let mut env: Vec<(String, String)> =
            before.iter().map(|(k, v)| (k.to_string_lossy().into_owned(), v.to_string_lossy().into_owned())).collect();
        fn get(env: &[(String, String)], k: &str) -> String {
            env.iter().find(|(x, _)| x == k).map(|(_, v)| v.clone()).unwrap_or_default()
        }
        fn put(env: &mut Vec<(String, String)>, k: &str, v: String) {
            env.retain(|(x, _)| x != k);
            env.push((k.into(), v));
        }
        let appimage = "/home/player/AppImages/kiln_launcher.appimage";
        // the runtime
        put(&mut env, "APPIMAGE", appimage.into());
        put(&mut env, "ARGV0", appimage.into());
        put(&mut env, "APPDIR", mount.into());
        put(&mut env, "OWD", "/home/player".into());
        // apprun-hooks/linuxdeploy-plugin-gtk.sh
        let a = mount;
        put(&mut env, "GTK_DATA_PREFIX", a.into());
        put(&mut env, "GTK_THEME", "Adwaita:dark".into());
        let v = format!("{a}/usr/share:/usr/share:{}", get(&env, "XDG_DATA_DIRS"));
        put(&mut env, "XDG_DATA_DIRS", v);
        put(&mut env, "GSETTINGS_SCHEMA_DIR", format!("{a}//usr/share/glib-2.0/schemas"));
        put(&mut env, "GI_TYPELIB_PATH", format!("{a}//usr/lib/girepository-1.0"));
        put(&mut env, "GIO_MODULE_DIR", format!("{a}//usr/lib/gio/modules"));
        put(&mut env, "GTK_EXE_PREFIX", format!("{a}//usr"));
        put(&mut env, "GTK_PATH", format!("{a}//usr/lib/gtk-3.0"));
        put(&mut env, "GTK_IM_MODULE_FILE", format!("{a}//usr/lib/gtk-3.0/3.0.0/immodules.cache"));
        put(&mut env, "GDK_PIXBUF_MODULE_FILE", format!("{a}//usr/lib/gdk-pixbuf-2.0/2.10.0/loaders.cache"));
        // AppRun.wrapped
        let r = real;
        let before_of = |env: &[(String, String)], k: &str| get(env, k);
        put(&mut env, "PYTHONHOME", format!("{r}/usr/"));
        let v = format!("{r}/usr/bin/:{r}/usr/sbin/:{r}/usr/games/:{r}/bin/:{r}/sbin/:{}", before_of(&env, "PATH"));
        put(&mut env, "PATH", v);
        let v = format!("{r}/usr/lib/:{r}/usr/lib/i386-linux-gnu/:{r}/usr/lib/x86_64-linux-gnu/:{r}/usr/lib32/:{r}/usr/lib64/:\
            {r}/lib/:{r}/lib/i386-linux-gnu/:{r}/lib/x86_64-linux-gnu/:{r}/lib32/:{r}/lib64/:{}", before_of(&env, "LD_LIBRARY_PATH"));
        put(&mut env, "LD_LIBRARY_PATH", v);
        let v = format!("{r}/usr/share/pyshared/:{}", before_of(&env, "PYTHONPATH"));
        put(&mut env, "PYTHONPATH", v);
        let v = format!("{r}/usr/share/:{}", before_of(&env, "XDG_DATA_DIRS"));
        put(&mut env, "XDG_DATA_DIRS", v);
        let v = format!("{r}/usr/share/perl5/:{r}/usr/lib/perl5/:{}", before_of(&env, "PERLLIB"));
        put(&mut env, "PERLLIB", v);
        let v = format!("{r}/usr/share/glib-2.0/schemas/:{}", before_of(&env, "GSETTINGS_SCHEMA_DIR"));
        put(&mut env, "GSETTINGS_SCHEMA_DIR", v);
        let v = format!("{r}/usr/lib/qt4/plugins/:{r}/usr/lib/i386-linux-gnu/qt4/plugins/:{r}/usr/lib/x86_64-linux-gnu/qt4/plugins/:\
            {r}/usr/lib32/qt4/plugins/:{r}/usr/lib64/qt4/plugins/:{r}/usr/lib/qt5/plugins/:{r}/usr/lib/i386-linux-gnu/qt5/plugins/:\
            {r}/usr/lib/x86_64-linux-gnu/qt5/plugins/:{r}/usr/lib32/qt5/plugins/:{r}/usr/lib64/qt5/plugins/:{}", before_of(&env, "QT_PLUGIN_PATH"));
        put(&mut env, "QT_PLUGIN_PATH", v);
        let v = format!("{r}/usr/lib/gstreamer:{}", before_of(&env, "GST_PLUGIN_SYSTEM_PATH"));
        put(&mut env, "GST_PLUGIN_SYSTEM_PATH", v);
        let v = format!("{r}/usr/lib/gstreamer-1.0:{}", before_of(&env, "GST_PLUGIN_SYSTEM_PATH_1_0"));
        put(&mut env, "GST_PLUGIN_SYSTEM_PATH_1_0", v);
        put(&mut env, "PYTHONDONTWRITEBYTECODE", "1".into());
        env.into_iter().map(|(k, v)| (k.into(), v.into())).collect()
    }

    /// A Plasma session as the start menu gives it to a program (Bazzite KDE: Flatpak's exports in XDG_DATA_DIRS, no
    /// LD_LIBRARY_PATH).
    fn plasma() -> Vec<(OsString, OsString)> {
        vars(&[
            ("HOME", "/home/player"),
            ("PATH", "/home/player/.local/bin:/usr/local/bin:/usr/bin"),
            ("XDG_DATA_DIRS", "/home/player/.local/share/flatpak/exports/share:/var/lib/flatpak/exports/share:/usr/local/share:/usr/share"),
            ("XDG_CURRENT_DESKTOP", "KDE"),
            ("KDE_SESSION_VERSION", "6"),
            ("LANG", "en_US.UTF-8"),
        ])
    }

    /// What a host program gets from `env` after `changes` (the session's variables that `changes` leaves alone, the
    /// changed ones as changed, the removed ones gone): the variable `name`'s value.
    fn after(env: &[(OsString, OsString)], c: &[(OsString, Option<OsString>)], name: &str) -> Option<String> {
        match of(c, name) {
            Some(v) => v.as_ref().map(|v| v.to_string_lossy().into_owned()),
            None => env.iter().find(|(k, _)| k == name).map(|(_, v)| v.to_string_lossy().into_owned()),
        }
    }

    /// Every variable a host program gets from `env` after `c` holds nothing of an AppImage mount: the bundled
    /// libraries (`<mount>/usr/lib/libglib-2.0.so.0` 2.72), plugins, schemas, Python and the mount's programs.
    fn nothing_of_a_mount(env: &[(OsString, OsString)], c: &[(OsString, Option<OsString>)]) {
        for (k, _) in env {
            let name = k.to_str().unwrap();
            if let Some(v) = after(env, c, name) {
                assert!(!v.contains(".mount_"), "{name}={v}");
            }
        }
    }

    const M1: &str = "/tmp/.mount_kiln_lKoobjE";
    const M2: &str = "/tmp/.mount_kiln_lQ7fXwa";

    /// kiln#164 on 0.2.0-dev.32 (Bazzite KDE): `gdbus: symbol lookup error: gdbus: undefined symbol:
    /// g_string_free_and_steal`, the system's gdbus (glib >= 2.76) loading the AppImage's libglib 2.72. The launcher
    /// updates itself in place and restarts through Tauri's `AppHandle::restart` (selfupdate::restart): the new AppImage
    /// starts with the old launcher's whole environment, and the old mount stays (the new launcher inherited the old
    /// runtime's keepalive pipe). The new runtime sets APPDIR to the new mount; AppRun.wrapped puts the new mount's
    /// entries in front of the old ones. Only the new mount's entries were taken out: LD_LIBRARY_PATH kept the old
    /// mount's /usr/lib for every program the launcher started (gdbus, xdg-open's kde-open and the Dolphin it starts).
    #[test]
    fn a_restart_after_an_in_place_update_hands_host_programs_no_mount_at_all() {
        let first = shipped_start(&plasma(), M1, M1);
        let env = shipped_start(&first, M2, M2);
        assert!(after(&env, &[], "LD_LIBRARY_PATH").unwrap().contains(&format!("{M1}/usr/lib/")), "the shipped chain");
        // the desktop's openers: the session's own environment
        let c = desktop_changes(env.clone());
        nothing_of_a_mount(&env, &c);
        assert_eq!(after(&env, &c, "LD_LIBRARY_PATH"), None);
        assert_eq!(after(&env, &c, "PATH").as_deref(), Some("/home/player/.local/bin:/usr/local/bin:/usr/bin"));
        assert_eq!(after(&env, &c, "XDG_DATA_DIRS"), after(&plasma(), &[], "XDG_DATA_DIRS"), "both hooks' /usr/share go");
        for name in ["PYTHONHOME", "PYTHONPATH", "PERLLIB", "QT_PLUGIN_PATH", "GSETTINGS_SCHEMA_DIR", "GST_PLUGIN_SYSTEM_PATH",
            "GST_PLUGIN_SYSTEM_PATH_1_0", "GIO_MODULE_DIR", "GI_TYPELIB_PATH", "GDK_PIXBUF_MODULE_FILE", "GTK_PATH", "GTK_THEME",
            "PYTHONDONTWRITEBYTECODE", "APPDIR", "APPIMAGE"] {
            assert_eq!(after(&env, &c, name), None, "{name}");
        }
        assert_eq!(after(&env, &c, "XDG_CURRENT_DESKTOP").as_deref(), Some("KDE"));
        // every other host program (Steam, Wine, tar): the same, the hook's /usr/share aside (changes() keeps it)
        let c = changes(env.clone());
        nothing_of_a_mount(&env, &c);
        assert_eq!(after(&env, &c, "LD_LIBRARY_PATH"), None);
        assert_eq!(after(&env, &c, "PATH").as_deref(), Some("/home/player/.local/bin:/usr/local/bin:/usr/bin"));
        // and a fresh start from the menu, as before
        let fresh = shipped_start(&plasma(), M1, M1);
        let c = desktop_changes(fresh.clone());
        nothing_of_a_mount(&fresh, &c);
        assert_eq!(after(&fresh, &c, "XDG_DATA_DIRS"), after(&plasma(), &[], "XDG_DATA_DIRS"));
    }

    /// The file system of a Fedora Atomic system (Bazzite): `/home` is a link to `/var/home`; what [`real_path`] gives
    /// there for any path (the launcher's $APPDIR, $TMPDIR and /tmp exist while it runs).
    fn bazzite(p: &Path) -> Option<PathBuf> {
        use std::os::unix::ffi::{OsStrExt, OsStringExt};
        let t = tidy(p.as_os_str().as_bytes());
        let t = if t == b"/home" || t.starts_with(b"/home/") { [b"/var".as_slice(), &t].concat() } else { t };
        Some(PathBuf::from(OsString::from_vec(t)))
    }

    /// The runtime writes APPDIR from TMPDIR as it is written; AppRun.wrapped's entries start with the resolved folder.
    /// TMPDIR=/tmp/ gives APPDIR /tmp//.mount_..., a TMPDIR under /home (a link to /var/home on Bazzite and other
    /// Fedora Atomic systems) gives APPDIR /home/... and entries /var/home/...: no entry started with APPDIR. A restart
    /// after an update in place adds the old mount's entries, written and resolved the same way.
    #[test]
    fn appdir_written_otherwise_than_apprun_resolved_it() {
        for (tmpdir, mount, real) in [
            ("/tmp/", "/tmp//.mount_kiln_lKoobjE", "/tmp/.mount_kiln_lKoobjE"),
            ("/home/player/tmp", "/home/player/tmp/.mount_kiln_lKoobjE", "/var/home/player/tmp/.mount_kiln_lKoobjE"),
            ("/home/player/tmp/", "/home/player/tmp//.mount_kiln_lKoobjE", "/var/home/player/tmp/.mount_kiln_lKoobjE"),
            ("/run/user/1000/.", "/run/user/1000/./.mount_Kiln LMJEMBn", "/run/user/1000/.mount_Kiln LMJEMBn"),
        ] {
            let mut before = plasma();
            before.push(("TMPDIR".into(), tmpdir.into()));
            let fresh = shipped_start(&before, mount, real);
            let (old, old_real) = (mount.replace("lKoobjE", "lQ7fXwa"), real.replace("lKoobjE", "lQ7fXwa"));
            let restarted = shipped_start(&shipped_start(&before, &old, &old_real), mount, real);
            for env in [fresh, restarted] {
                for c in [changes_with(env.clone(), &bazzite), desktop_changes_with(env.clone(), &bazzite)] {
                    nothing_of_a_mount(&env, &c);
                    assert_eq!(after(&env, &c, "LD_LIBRARY_PATH"), None, "{mount}");
                    assert_eq!(after(&env, &c, "PATH").as_deref(), Some("/home/player/.local/bin:/usr/local/bin:/usr/bin"), "{mount}");
                    assert_eq!(after(&env, &c, "TMPDIR").as_deref(), Some(tmpdir), "the session's own");
                }
                assert_eq!(after(&env, &desktop_changes_with(env.clone(), &bazzite), "XDG_DATA_DIRS"), after(&plasma(), &[], "XDG_DATA_DIRS"), "{mount}");
                // the opener's working folder: AppRun.wrapped's chdir("<real>/usr"), as getcwd gives it
                assert_eq!(desktop_dir_with(Path::new(&format!("{real}/usr")), &env, &bazzite), Some(PathBuf::from("/home/player")), "{mount}");
            }
        }
    }

    /// --appimage-extract-and-run (or APPIMAGE_EXTRACT_AND_RUN=1): the runtime extracts to
    /// `$TMPDIR/appimage_extracted_<md5>` and sets APPDIR to that; an AppImage extracted by hand runs with APPDIR as
    /// written and entries as resolved. A folder of the host that only looks alike stays.
    #[test]
    fn extracted_appimages_and_lookalikes() {
        let x = "tmp/appimage_extracted_0123456789abcdef0123456789abcdef";
        let mut before = plasma();
        before.push(("TMPDIR".into(), "/home/player/tmp".into()));
        let env = shipped_start(&before, &format!("/home/player/{x}"), &format!("/var/home/player/{x}"));
        let c = changes_with(env.clone(), &bazzite);
        nothing_of_a_mount(&env, &c);
        assert_eq!(after(&env, &c, "LD_LIBRARY_PATH"), None);
        // an update in place restarted it from a mounted one: the old mount's entries go too
        let env = shipped_start(&shipped_start(&before, "/home/player/tmp/.mount_kiln_lQ7fXwa", "/var/home/player/tmp/.mount_kiln_lQ7fXwa"),
                                &format!("/home/player/{x}"), &format!("/var/home/player/{x}"));
        let c = changes_with(env.clone(), &bazzite);
        nothing_of_a_mount(&env, &c);
        assert_eq!(after(&env, &c, "LD_LIBRARY_PATH"), None);
        // a folder extracted by hand, reached through a link: APPDIR is the link's path, AppRun.wrapped's the real one
        let root = std::env::temp_dir().join(format!("kiln-hostenv-164-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(root.join("real/squashfs-root/usr/lib")).unwrap();
        std::os::unix::fs::symlink(root.join("real"), root.join("link")).unwrap();
        let mount = root.join("link/squashfs-root");
        let real = root.join("real/squashfs-root").canonicalize().unwrap();
        let env = shipped_start(&plasma(), mount.to_str().unwrap(), real.to_str().unwrap());
        let c = changes(env.clone());
        assert_eq!(after(&env, &c, "LD_LIBRARY_PATH"), None, "{c:?}");
        assert_eq!(after(&env, &c, "PATH").as_deref(), Some("/home/player/.local/bin:/usr/local/bin:/usr/bin"));
        let _ = std::fs::remove_dir_all(&root);
        // the host's own folders with a likeness: kept
        let c = changes(vars(&[
            ("APPDIR", M1),
            ("LD_LIBRARY_PATH", "/opt/.mount_point/lib:/opt/x/.mount_/lib:/data/appimage_extracted_notahash/lib:/usr/lib/.mount_kiln_lKoobjE_and_more/lib"),
        ]));
        assert_eq!(of(&c, "LD_LIBRARY_PATH"), None, "nothing to change: {c:?}");
    }

    /// Folders of the player's own whose names only look like a runtime's (a NAS mounted at ~/.mount_nas001, a backup
    /// folder /srv/.mount_backups, an AppImage the player extracted and installed on purpose in a folder named as the
    /// runtime names its extractions) are the host's: a runtime makes its folders in the temporary folder ($TMPDIR, /tmp)
    /// and nowhere else, so only one there is an AppImage's. Every program the launcher starts keeps the player's entries.
    #[test]
    fn the_players_own_folders_that_only_look_like_a_runtime_folder_stay() {
        let own = "/srv/.mount_backups/bin:/home/player/.mount_nas001/bin:\
                   /home/player/Apps/appimage_extracted_0123456789abcdef0123456789abcdef/usr/bin";
        let mut before = plasma();
        before.retain(|(k, _)| k != "PATH");
        before.extend(vars(&[
            ("PATH", &format!("{own}:/home/player/.local/bin:/usr/local/bin:/usr/bin")),
            ("LD_LIBRARY_PATH", "/home/player/.mount_nas001/lib:/opt/x/lib"),
        ]));
        let env = shipped_start(&shipped_start(&before, M1, M1), M2, M2);
        for c in [changes(env.clone()), desktop_changes(env.clone())] {
            assert_eq!(after(&env, &c, "PATH").as_deref(), Some(format!("{own}:/home/player/.local/bin:/usr/local/bin:/usr/bin").as_str()));
            assert_eq!(after(&env, &c, "LD_LIBRARY_PATH").as_deref(), Some("/home/player/.mount_nas001/lib:/opt/x/lib"));
        }
        // the opener's working folder in one of them is the host's too
        assert_eq!(desktop_dir(Path::new("/home/player/.mount_nas001/photos"), &env), None);
    }

    /// A real start of a host program from the shipped chain's environment (the restart after an update): the child
    /// sees no AppImage library folder, no AppImage program folder, and the session's data folders.
    #[test]
    fn a_host_program_started_after_an_update_restart_loads_nothing_of_a_mount() {
        let env = shipped_start(&shipped_start(&plasma(), M1, M1), M2, M2);
        let script = "printf '%s|%s|%s' \"${LD_LIBRARY_PATH-unset}\" \"$PATH\" \"${XDG_DATA_DIRS-unset}\"";
        let mut cmd = Command::new("/bin/sh");
        cmd.env_clear().envs(env.iter().cloned());
        desktop_clean_with(&mut cmd, env.clone(), Path::new("/"));
        let out = cmd.arg("-c").arg(script).output().unwrap();
        assert_eq!(String::from_utf8_lossy(&out.stdout),
                   "unset|/home/player/.local/bin:/usr/local/bin:/usr/bin|\
                    /home/player/.local/share/flatpak/exports/share:/var/lib/flatpak/exports/share:/usr/local/share:/usr/share");
        let mut cmd = Command::new("/bin/sh");
        cmd.env_clear().envs(env.iter().cloned());
        clean_with(&mut cmd, env.clone());
        let out = cmd.arg("-c").arg(script).output().unwrap();
        assert!(String::from_utf8_lossy(&out.stdout).starts_with("unset|/home/player/.local/bin:/usr/local/bin:/usr/bin|"),
                "{}", String::from_utf8_lossy(&out.stdout));
    }

    /// A command built for the host carries the removals, and the caller's own `env` after it wins.
    #[test]
    #[cfg_attr(target_os = "macos", ignore = "AppImage host environments exist on Linux only")]
    fn a_host_command_does_not_get_the_appimages_python() {
        let mut cmd = Command::new("sh");
        cmd.env("PYTHONHOME", "/tmp/.mount_Kiln LMJEMBn/usr/").env("LD_LIBRARY_PATH", "/tmp/.mount_Kiln LMJEMBn/usr/lib/:/opt/lib");
        clean_with(&mut cmd, seen());
        cmd.env("LANG", "C");
        let envs: Vec<(String, Option<String>)> = cmd.get_envs()
            .map(|(k, v)| (k.to_string_lossy().into_owned(), v.map(|v| v.to_string_lossy().into_owned()))).collect();
        let get = |name: &str| envs.iter().find(|(k, _)| k == name).map(|(_, v)| v.clone());
        assert_eq!(get("PYTHONHOME"), Some(None));
        assert_eq!(get("LD_LIBRARY_PATH"), Some(Some("/steam/ubuntu12_32:/steam/pinned_libs_64".into())));
        assert_eq!(get("LANG"), Some(Some("C".into())));
        // and it holds when the program really runs: the child sees no PYTHONHOME
        let out = cmd.arg("-c").arg("printf %s \"${PYTHONHOME-unset}\"").output().unwrap();
        assert_eq!(String::from_utf8_lossy(&out.stdout), "unset");
    }
}
