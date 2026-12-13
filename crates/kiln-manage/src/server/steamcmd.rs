//! SteamCMD: install / update app 2278520 (anonymous) into a server folder.

use crate::task::Progress;
use crate::{Error, Result};
use std::path::Path;

/// `app_update 2278520 validate` into `dir` (anonymous). Progress from SteamCMD's "progress: NN.NN" lines.
pub fn install(dir: &Path, progress: &mut dyn Progress) -> Result<()> {
    std::fs::create_dir_all(dir).map_err(crate::util::io_at(dir, "creating"))?;
    let mut canceled = false;
    let r = app_update(dir, &mut |l: &str| {
        if canceled || l.trim().is_empty() {
            return;
        }
        canceled = progress.canceled();
        progress.report(parse_progress(l), l.trim());
    });
    r?;
    if !dir.join(super::game::EXE).exists() {
        return Err(Error::new(crate::ErrorCode::Io, format!("steamcmd reported success but {} is missing", dir.join(super::game::EXE).display())));
    }
    Ok(())
}

/// Like install; returns the new build id when it changed.
pub fn update(dir: &Path, progress: &mut dyn Progress) -> Result<Option<String>> {
    let before = buildid(dir);
    install(dir, progress)?;
    let after = buildid(dir);
    Ok(if after != before { after } else { None })
}

/// (0.2.0-dev.31.31) The update before a supervised restart: `app_update` without `validate` (only what changed);
/// returns the new build id when it changed. The server must be stopped.
pub fn update_quick(dir: &Path, line: &mut dyn FnMut(&str)) -> Result<Option<String>> {
    let before = buildid(dir);
    app_update_with(dir, false, line)?;
    if !dir.join(super::game::EXE).exists() {
        return Err(Error::new(crate::ErrorCode::Io, format!("steamcmd reported success but {} is missing", dir.join(super::game::EXE).display())));
    }
    let after = buildid(dir);
    Ok(if after != before { after } else { None })
}

/// `Update state (0x61) downloading, progress: 45.23 (...)` -> 0.4523
pub fn parse_progress(line: &str) -> Option<f32> {
    let i = line.find("progress: ")? + "progress: ".len();
    let num: String = line[i..].chars().take_while(|c| c.is_ascii_digit() || *c == '.').collect();
    num.parse::<f32>().ok().map(|p| (p / 100.0).clamp(0.0, 1.0))
}

// ---- kilnctl's SteamCMD calls ------------------------------
// Anonymous login; the dedicated server is app 2278520, a Windows depot.

use crate::ErrorCode;
use std::io::{BufRead, BufReader};
use std::process::Stdio;

pub const APP_ID: &str = "2278520";

pub fn steamcmd_args(dir: &Path) -> Vec<String> {
    steamcmd_args_with(dir, true)
}

/// [`steamcmd_args`]; `validate: false` (the update before a restart) only downloads what changed, it does not check
/// every file again.
pub fn steamcmd_args_with(dir: &Path, validate: bool) -> Vec<String> {
    let dir = dir.display().to_string();
    let mut a = vec!["+@sSteamCmdForcePlatformType", "windows", "+force_install_dir", &dir, "+login", "anonymous", "+app_update", APP_ID];
    if validate {
        a.push("validate");
    }
    a.push("+quit");
    a.into_iter().map(str::to_string).collect()
}

// ---- which SteamCMD (0.2.0-dev.31.31) -----------------------
// The launcher's setting (Settings > Game & Kiln) or kilnctl's instance key `steamcmd`; never anything a web panel or a
// server's own files say (that would let them make this machine run another program). Default: `steamcmd` on PATH.

static PROGRAM: std::sync::RwLock<Option<std::path::PathBuf>> = std::sync::RwLock::new(None);

/// Tests that change the process-wide program hold this.
#[cfg(test)]
pub(crate) static PROGRAM_TEST: std::sync::Mutex<()> = std::sync::Mutex::new(());

/// The SteamCMD this process runs from now on (None: `steamcmd` on PATH). The caller checked it ([`check_program`]).
pub fn set_program(p: Option<std::path::PathBuf>) {
    *PROGRAM.write().unwrap_or_else(|e| e.into_inner()) = p;
}

/// The program [`app_update`] runs.
pub fn program() -> std::path::PathBuf {
    PROGRAM.read().unwrap_or_else(|e| e.into_inner()).clone().unwrap_or_else(|| "steamcmd".into())
}

/// The program in words (the supervisor's state file, logs): its path, or `steamcmd (PATH)`.
pub fn program_label() -> String {
    match PROGRAM.read().unwrap_or_else(|e| e.into_inner()).as_deref() {
        Some(p) => p.display().to_string(),
        None => "steamcmd (PATH)".into(),
    }
}

/// The SteamCMD file names allowed on `windows` or not: `steamcmd.exe` there; `steamcmd.sh` or `steamcmd` elsewhere
/// (the Windows SteamCMD is refused off Windows: it would run under Wine). Pure, so both are tested everywhere.
pub fn program_name_ok(name: &str, windows: bool) -> std::result::Result<(), String> {
    let l = name.to_ascii_lowercase();
    if windows {
        return if l == "steamcmd.exe" { Ok(()) } else { Err(format!("{name} is not SteamCMD: pick steamcmd.exe")) };
    }
    match l.as_str() {
        "steamcmd" | "steamcmd.sh" => Ok(()),
        "steamcmd.exe" => Err("steamcmd.exe is the Windows SteamCMD: on Linux pick steamcmd.sh (from Valve's steamcmd_linux.tar.gz) or the steamcmd your distribution installs".into()),
        _ => Err(format!("{name} is not SteamCMD: pick steamcmd.sh or steamcmd")),
    }
}

/// Checks a SteamCMD location typed in a setting: an absolute path to the program, or to the folder that holds it
/// (then the program in it); it must exist, be named like SteamCMD ([`program_name_ok`]) and, off Windows, be
/// executable. Nothing is run. Returns the program's path.
pub fn check_program(input: &str) -> Result<std::path::PathBuf> {
    let windows = cfg!(windows);
    let t = input.trim();
    if t.is_empty() {
        return Err(Error::invalid("the SteamCMD location is empty (clear the setting to use steamcmd on PATH)"));
    }
    let p = std::path::PathBuf::from(t);
    if !p.is_absolute() {
        return Err(Error::invalid(format!("{t} is not an absolute path")));
    }
    let md = std::fs::metadata(&p).map_err(|_| Error::not_found(format!("nothing at {t}")))?;
    let file = if md.is_dir() {
        let names: &[&str] = if windows { &["steamcmd.exe"] } else { &["steamcmd.sh", "steamcmd"] };
        names.iter().map(|n| p.join(n)).find(|c| c.is_file()).ok_or_else(|| {
            Error::not_found(format!("{t} has no {}", names.join(" or ")))
        })?
    } else {
        p
    };
    let name = file.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
    program_name_ok(&name, windows).map_err(Error::invalid)?;
    if !windows && !crate::util::is_executable(&file) {
        return Err(Error::new(ErrorCode::Permission, format!("{} is not executable (chmod +x it)", file.display())));
    }
    Ok(file)
}

/// Drops ANSI escape sequences (SteamCMD colours its output even into a pipe).
pub fn strip_ansi(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut chars = s.chars().peekable();
    while let Some(c) = chars.next() {
        if c == '\u{1b}' {
            if chars.peek() == Some(&'[') {
                chars.next();
                for d in chars.by_ref() {
                    if d.is_ascii_alphabetic() {
                        break;
                    }
                }
            }
            continue;
        }
        out.push(c);
    }
    out
}

/// SteamCMD's exit status is unreliable (non-zero after a self-update, zero after some failures); its success line is.
pub fn is_success(line: &str) -> bool {
    let Some((_, result)) = line.split_once(&format!("Success! App '{APP_ID}' ")) else { return false };
    matches!(result.trim(), "fully installed." | "already up to date.")
}

#[derive(Default)]
struct UpdateResult {
    success: bool,
    error: Option<String>,
}

impl UpdateResult {
    fn observe(&mut self, line: &str) {
        self.success |= is_success(line);
        let lower = line.to_ascii_lowercase();
        if lower.contains("error!") || lower.contains("failed to install app") || lower.contains("failed to update app") {
            self.error = Some(line.trim().chars().take(400).collect());
        }
    }

    fn finish(self, status: &str) -> Result<()> {
        if !self.success || self.error.is_some() {
            let error = self.error.map(|e| format!(", last error: {e}")).unwrap_or_default();
            return Err(Error::new(ErrorCode::Network, format!("steamcmd did not report success ({status}{error})")));
        }
        Ok(())
    }
}

/// Installs or validates the server in `dir`; `line` receives the command line first (`steamcmd <args>`), then every
/// line SteamCMD prints (ANSI codes stripped).
pub fn app_update(dir: &Path, line: &mut dyn FnMut(&str)) -> Result<()> {
    app_update_with(dir, true, line)
}

/// [`app_update`], with or without `validate`.
pub fn app_update_with(dir: &Path, validate: bool, line: &mut dyn FnMut(&str)) -> Result<()> {
    let args = steamcmd_args_with(dir, validate);
    let prog = program();
    line(&format!("{} {}", prog.display(), args.join(" ")));
    let (out, writer) = std::io::pipe()?;
    let mut child = crate::hostenv::command(&prog)
        .args(&args)
        .stdin(Stdio::null())
        .stdout(writer.try_clone()?)
        .stderr(writer)
        .spawn()
        .map_err(|e| Error::new(ErrorCode::NotFound, format!("starting {} (is it installed? set its location in the settings): {e}", program_label())))?;
    let mut result = UpdateResult::default();
    let read = (|| -> Result<()> {
        for bytes in BufReader::new(out).split(b'\n') {
            for part in bytes?.split(|c| *c == b'\r') {
                let text = strip_ansi(&String::from_utf8_lossy(part));
                line(&text);
                result.observe(&text);
            }
        }
        Ok(())
    })();
    // Do not let a failed read release the operation lock while SteamCMD is still writing.
    let status = child.wait()?;
    read?;
    result.finish(&status.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn steamcmd_needs_an_unambiguous_completion_for_this_app() {
        for ending in ["fully installed.", "already up to date."] {
            let mut r = UpdateResult::default();
            r.observe(&strip_ansi(&format!("\x1b[32mSuccess! App '2278520' {ending}\x1b[0m")));
            assert!(r.finish("exit code: 7").is_ok(), "a self-update can exit nonzero");
        }
        for line in ["Success! App '2278520'", "Success! App '1203620' fully installed.", "Success, No Error"] {
            let mut r = UpdateResult::default();
            r.observe(line);
            assert!(r.finish("exit code: 0").is_err());
        }
        let mut r = UpdateResult::default();
        r.observe("Success! App '2278520' fully installed.");
        r.observe("ERROR! App '2278520' state is 0x6 after update job.");
        assert!(r.finish("exit code: 0").is_err());
    }
}

/// `"buildid"` from an appmanifest (VDF).
pub fn parse_buildid(acf: &str) -> Option<String> {
    acf.lines().find_map(|l| {
        let mut parts = l.split('"').filter(|s| !s.trim().is_empty());
        (parts.next()? == "buildid").then(|| parts.next().map(str::to_string))?
    })
}

pub fn buildid(dir: &Path) -> Option<String> {
    let acf = std::fs::read_to_string(dir.join(format!("steamapps/appmanifest_{APP_ID}.acf"))).ok()?;
    parse_buildid(&acf)
}
