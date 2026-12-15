// SPDX-License-Identifier: MIT
//! Where things are: the Kiln repository (cook tools, labs), the MDK feed, the Kiln.Sdk native folder, external tools.

use crate::out::CliError;
use anyhow::Result;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitStatus};

const VERSION_PROPS: &str = include_str!("../../../managed/Kiln.Sdk/Sdk/Kiln.Version.props");

/// The MDK version this kiln came with: the release's (`KILN_SDK_VERSION` when it was built, tools/release/release.sh), else
/// Kiln.Sdk's base version (Kiln.Version.props), which a feed packed from a working tree extends (`<base>-dev.local.<date>.<time>`).
pub fn sdk_version() -> &'static str {
    if let Some(v) = option_env!("KILN_SDK_VERSION").filter(|v| !v.is_empty()) {
        return v;
    }
    let s = VERSION_PROPS;
    s.split("<KilnSdkVersion>").nth(1).and_then(|r| r.split("</KilnSdkVersion>").next()).unwrap_or("0.0.0").trim()
}

/// `<id>.<version>.nupkg` in a feed: this kiln's own version when the feed has it, else the newest package of the same base
/// version (by file time), which is what managed/Kiln.Sdk/pack.sh made last from a working tree. The version is the second value.
pub fn feed_package(feed: &Path, id: &str) -> Option<(PathBuf, String)> {
    let v = sdk_version();
    let exact = feed.join(format!("{id}.{v}.nupkg"));
    if exact.is_file() {
        return Some((exact, v.to_string()));
    }
    let base = v.split(['-', '+']).next().unwrap_or(v);
    let prefix = format!("{id}.{base}");
    std::fs::read_dir(feed)
        .ok()?
        .flatten()
        .filter_map(|e| {
            let name = e.file_name().to_string_lossy().into_owned();
            let ver = name.strip_suffix(".nupkg")?.strip_prefix(&format!("{id}."))?.to_string();
            let ok = name.starts_with(&prefix) && (ver == base || ver.starts_with(&format!("{base}-")) || ver.starts_with(&format!("{base}+")));
            ok.then(|| (e.metadata().and_then(|m| m.modified()).ok(), e.path(), ver))
        })
        .max_by_key(|(t, _, _)| *t)
        .map(|(_, p, ver)| (p, ver))
}

/// The Kiln repository: $KILN_REPO, else the checkout this kiln was built from (if it is still there; a release build,
/// with `KILN_RELEASE_BUILD` set while compiling, knows no checkout).
pub fn repo() -> Option<PathBuf> {
    if let Some(r) = std::env::var_os("KILN_REPO").filter(|v| !v.is_empty()) {
        return Some(kiln_manage::winpath::plain(PathBuf::from(r)));
    }
    const TREE: &str = match option_env!("KILN_RELEASE_BUILD") {
        Some(_) => "",
        None => env!("CARGO_MANIFEST_DIR"),
    };
    if TREE.is_empty() {
        return None;
    }
    let built = Path::new(TREE).join("../..");
    built.join("managed/Kiln.Sdk/Sdk/Sdk.props").is_file().then(|| {
        kiln_manage::winpath::plain(built.canonicalize().unwrap_or(built))
    })
}

pub fn need_repo(what: &str) -> Result<PathBuf> {
    repo().ok_or_else(|| {
        CliError::new("not_found", format!("{what} needs a Kiln checkout: set KILN_REPO to it (the tools live in <repo>/tools)")).into()
    })
}

/// The local NuGet feed with Kiln.Sdk / Kiln.Api / Kiln.Templates: --feed, $KILN_FEED, $KILN_OUT/nuget,
/// <data>/sdk/nuget.
pub fn feed(explicit: Option<&Path>) -> Option<PathBuf> {
    if let Some(f) = explicit {
        return Some(f.to_path_buf());
    }
    if let Some(f) = std::env::var_os("KILN_FEED").filter(|v| !v.is_empty()) {
        return Some(PathBuf::from(f));
    }
    if let Some(o) = std::env::var_os("KILN_OUT").filter(|v| !v.is_empty()) {
        let f = PathBuf::from(o).join("nuget");
        if f.is_dir() {
            return Some(f);
        }
    }
    let d = kiln_manage::paths::DataDirs::locate().ok()?.root.join("sdk/nuget");
    d.is_dir().then_some(d)
}

fn nuget_packages() -> Option<PathBuf> {
    if let Some(p) = std::env::var_os("NUGET_PACKAGES").filter(|v| !v.is_empty()) {
        return Some(PathBuf::from(p));
    }
    Some(kiln_manage::util::home().join(".nuget/packages"))
}

/// Kiln.Sdk's native/ folder (KilnPlugin.cmake, the ABI headers, the Linux toolchain): $KILN_SDK_DIR, the restored
/// package, the package unpacked from the feed into <data>/sdk/, or the checkout's managed/Kiln.Sdk/native.
pub fn sdk_native_dir(feed_hint: Option<&Path>) -> Result<PathBuf> {
    if let Some(d) = std::env::var_os("KILN_SDK_DIR").filter(|v| !v.is_empty()) {
        return Ok(PathBuf::from(d));
    }
    let own = sdk_version();
    let found = feed(feed_hint).and_then(|f| feed_package(&f, "Kiln.Sdk"));
    let v = found.as_ref().map_or(own, |(_, v)| v.as_str());
    if let Some(p) = nuget_packages().map(|p| p.join("kiln.sdk").join(v.to_lowercase()).join("native")) {
        if p.join("cmake/KilnPlugin.cmake").is_file() {
            return Ok(p);
        }
    }
    if let Some((nupkg, _)) = &found {
        let dest = kiln_manage::paths::DataDirs::locate()?.root.join("sdk").join(format!("kiln.sdk-{v}"));
        if !dest.join("native/cmake/KilnPlugin.cmake").is_file() || newer(nupkg, &dest.join("native")) {
            let _ = unzip_native(nupkg, &dest); // an older package without native/: try the next source
        }
        if dest.join("native/cmake/KilnPlugin.cmake").is_file() {
            return Ok(dest.join("native"));
        }
    }
    if let Some(r) = repo() {
        let d = r.join("managed/Kiln.Sdk/native");
        if d.join("cmake/KilnPlugin.cmake").is_file() {
            return Ok(d);
        }
    }
    Err(CliError::new("not_found", "no Kiln native SDK: set KILN_SDK_DIR, KILN_FEED (the MDK feed) or KILN_REPO").into())
}

fn newer(a: &Path, b: &Path) -> bool {
    let m = |p: &Path| std::fs::metadata(p).and_then(|m| m.modified()).ok();
    matches!((m(a), m(b)), (Some(x), Some(y)) if x > y)
}

/// Unpacks `native/**` of a Kiln.Sdk .nupkg with the system's unzip (bsdtar on Windows 10+: `tar -xf`). Without the
/// entries' times: NuGet stores UTC, unzip reads it as local time, and a file from the future west of Greenwich makes
/// ninja re-run CMake forever ("manifest 'build.ninja' still dirty after 100 tries").
fn unzip_native(nupkg: &Path, dest: &Path) -> Result<()> {
    std::fs::create_dir_all(dest)?;
    let ok = if cfg!(windows) {
        Command::new("tar").arg("-xmf").arg(nupkg).arg("-C").arg(dest).arg("native").status()
    } else {
        Command::new("unzip").arg("-qq").arg("-DD").arg("-o").arg(nupkg).arg("native/*").arg("-d").arg(dest).stderr(std::process::Stdio::null()).status()
    };
    match ok {
        Ok(s) if s.success() => Ok(()),
        _ => Err(CliError::new("tool_missing", format!("could not unpack {} (unzip/tar)", nupkg.display())).into()),
    }
}

/// The cook tools and the Python that runs them (kiln_manage::cooktools): a checkout's when there is one
/// ([`repo`]: `$KILN_REPO`, or the tree a development build came from), else the copy this kiln carries, unpacked
/// once under the data folder (`<data>/cooktools/`). `$KILN_PYTHON` names a Python by hand.
pub fn cook_tools() -> Result<kiln_manage::cooktools::CookTools> {
    let cache = kiln_manage::paths::DataDirs::locate().ok().map(|d| d.root.join("cooktools"));
    locate_cook_tools(&kiln_manage::cooktools::Locate::from_process(repo(), cache, None), true)
}

/// [`cook_tools`] for steps that never read the game's zstd-compressed KFC archives (`kiln cook --check`,
/// sound blocks, and `--no-game` sound/animation cooks). Prefers a zstd-capable Python when available,
/// otherwise accepts any Python [`kiln_manage::cooktools::MIN_PYTHON`] (3.10) or newer.
pub fn cook_tools_without_zstd() -> Result<kiln_manage::cooktools::CookTools> {
    let cache = kiln_manage::paths::DataDirs::locate().ok().map(|d| d.root.join("cooktools"));
    locate_cook_tools(&kiln_manage::cooktools::Locate::from_process(repo(), cache, None), false)
}

fn locate_cook_tools(l: &kiln_manage::cooktools::Locate, require_zstd: bool) -> Result<kiln_manage::cooktools::CookTools> {
    use kiln_manage::cooktools::{locate, unpack, CookTools, Source, TOOLS};
    match locate(l) {
        Ok(t) => Ok(t),
        Err(e) if require_zstd => Err(CliError::new("tool_missing", e.message).into()),
        Err(first_err) => {
            let has_tools = |root: &Path| {
                TOOLS.iter().all(|(_, script, _)| root.join(script).is_file())
                    && root.join("tools/kfc/kfc/archive.py").is_file()
            };
            let (root, source) = match l.repo.as_ref().filter(|r| has_tools(r)) {
                Some(r) => (r.clone(), Source::Checkout),
                None => {
                    let Some(cache) = l.cache.as_ref() else {
                        return Err(CliError::new("tool_missing", first_err.message).into());
                    };
                    let unpacked = unpack(cache).map_err(|e| CliError::new("tool_missing", e.message))?;
                    (unpacked, Source::Shipped)
                }
            };
            let python = find_python_without_zstd(l).map_err(|msg| CliError::new("tool_missing", msg))?;
            let helper_name = if cfg!(windows) { "kiln-soundcook.exe" } else { "kiln-soundcook" };
            let helper = root.join("bin").join(helper_name);
            let sound_helper = (source == Source::Shipped && helper.is_file()).then_some(helper);
            Ok(CookTools { root, source, python, sound_helper })
        }
    }
}

fn parse_version_probe(stdout: &str) -> Option<(u32, u32)> {
    let line = stdout.lines().rev().find(|l| l.starts_with("kiln-python "))?;
    let mut it = line.split_whitespace().skip(1);
    Some((it.next()?.parse().ok()?, it.next()?.parse().ok()?))
}

fn probe_python_version_within(program: &Path, limit: std::time::Duration) -> Option<(u32, u32)> {
    use std::io::Read;
    use std::process::Stdio;
    let mut cmd = kiln_manage::hostenv::command(program);
    cmd.arg("-I")
        .arg("-c")
        .arg("import sys; print('kiln-python', sys.version_info[0], sys.version_info[1])")
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
    }
    let mut child = cmd.spawn().ok()?;
    let stdout = child.stdout.take()?;
    let (tx, rx) = std::sync::mpsc::channel();
    std::thread::spawn(move || {
        let mut buf = Vec::new();
        let _ = stdout.take(4096).read_to_end(&mut buf);
        let _ = tx.send(String::from_utf8_lossy(&buf).into_owned());
    });
    let start = std::time::Instant::now();
    let status = loop {
        match child.try_wait() {
            Ok(Some(s)) => break s,
            Ok(None) if start.elapsed() < limit => std::thread::sleep(std::time::Duration::from_millis(10)),
            _ => {
                let _ = child.kill();
                let _ = child.wait();
                return None;
            }
        }
    };
    if !status.success() {
        return None;
    }
    let out = rx.recv_timeout(limit.saturating_sub(start.elapsed()).max(std::time::Duration::from_millis(50))).ok()?;
    parse_version_probe(&out)
}

fn find_python_without_zstd(l: &kiln_manage::cooktools::Locate) -> std::result::Result<kiln_manage::cooktools::Python, String> {
    use kiln_manage::cooktools::{Python, MIN_PYTHON};
    let mut given: Vec<PathBuf> = Vec::new();
    given.extend(l.python.clone());
    given.extend(l.env_python.as_ref().map(PathBuf::from));
    if cfg!(windows) {
        if let Some(dir) = std::env::current_exe().ok().and_then(|e| e.parent().map(Path::to_path_buf)) {
            given.push(dir.join("python").join("python.exe"));
        }
    }
    let names: &[&str] = if cfg!(windows) { &["python3.exe", "python.exe"] } else { &["python3", "python"] };
    let mut found = Vec::new();
    if let Some(path) = l.path.as_ref() {
        for dir in std::env::split_paths(path) {
            for n in names {
                let p = dir.join(n);
                if kiln_manage::util::is_executable(&p) && !found.contains(&p) {
                    found.push(p);
                }
            }
        }
    }
    let mut why: Option<String> = None;
    for (program, is_given) in given.iter().map(|p| (p, true)).chain(found.iter().map(|p| (p, false))) {
        if !program.is_file() {
            if is_given && (l.python.as_deref() == Some(program) || l.env_python.as_ref().map(PathBuf::from).as_deref() == Some(program)) {
                why.get_or_insert(format!("the Python at {} is not there", program.display()));
            }
            continue;
        }
        let Some(version) = probe_python_version_within(program, std::time::Duration::from_secs(15)) else {
            why.get_or_insert(format!("{} did not answer as a Python does", program.display()));
            continue;
        };
        if version < MIN_PYTHON {
            why.get_or_insert(format!(
                "{} is Python {}.{}: the cook tools need Python {}.{} or newer",
                program.display(), version.0, version.1, MIN_PYTHON.0, MIN_PYTHON.1
            ));
            continue;
        }
        return Ok(Python { program: program.clone(), version, zstd: String::new(), given: is_given });
    }
    let none = if cfg!(windows) {
        format!(
            "the cook tools need Python {}.{} or newer and none was found: Kiln's launcher brings its own, or set KILN_PYTHON to a python.exe",
            MIN_PYTHON.0, MIN_PYTHON.1
        )
    } else {
        format!(
            "the cook tools need Python {}.{} or newer and no python3 was found: install it with your system's package manager",
            MIN_PYTHON.0, MIN_PYTHON.1
        )
    };
    Err(why.unwrap_or(none))
}

pub fn require(tool: &str, hint: &str) -> Result<()> {
    if kiln_manage::util::which(tool).is_none() {
        return Err(CliError::new("tool_missing", format!("`{tool}` is not on PATH ({hint})")).into());
    }
    Ok(())
}

/// Runs a command with inherited stdout/stderr (stdout goes to stderr under --json so stdout stays one document).
pub fn run_passthrough(cmd: &mut Command, json: bool) -> Result<ExitStatus> {
    if json {
        cmd.stdout(std::process::Stdio::from(std::io::stderr()));
    }
    let shown = format!("{cmd:?}");
    cmd.status().map_err(|e| CliError::new("tool_missing", format!("cannot run {shown}: {e}")).into())
}

/// The installed Enshrouded client, for cook tools (they read the game; never write it): $KILN_GAME, else Steam.
pub fn client_dir() -> Option<PathBuf> {
    if let Some(g) = std::env::var_os("KILN_GAME").filter(|v| !v.is_empty()) {
        return Some(PathBuf::from(g));
    }
    kiln_manage::game::detect()
        .ok()?
        .into_iter()
        .find(|g| matches!(g.kind, kiln_manage::game::GameKind::Client))
        .map(|g| g.path)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_version_probe_reads_versions_and_ignores_stubs() {
        assert_eq!(parse_version_probe("kiln-python 3 13\n"), Some((3, 13)));
        assert_eq!(parse_version_probe("noise\r\nkiln-python 3 14\r\n"), Some((3, 14)));
        assert_eq!(parse_version_probe("kiln-python 3 13 -\n"), Some((3, 13)));
        assert_eq!(parse_version_probe("Python was not found; run without arguments to install from the Microsoft Store"), None);
        assert_eq!(parse_version_probe("kiln-python 3"), None);
        assert_eq!(parse_version_probe(""), None);
    }

    #[test]
    fn repo_checkout_path_has_plain_win32_spelling_and_has_tools() {
        let r = repo().expect("running inside the Kiln checkout");
        assert!(!r.to_string_lossy().starts_with(r"\\?\"), "{}", r.display());
        assert!(r.join("tools/soundcook/soundcook.py").is_file(), "{}", r.display());
    }

    #[test]
    fn missing_python_is_still_refused_without_zstd() {
        let missing = std::env::temp_dir().join(format!("kiln-cli-no-python-{}", std::process::id()));
        let loc = kiln_manage::cooktools::Locate {
            repo: repo(),
            env_python: Some(missing.clone().into_os_string()),
            ..Default::default()
        };
        let err = locate_cook_tools(&loc, false).unwrap_err();
        assert!(err.to_string().contains("is not there"), "{err}");
    }

    #[cfg(unix)]
    #[test]
    fn locate_cook_tools_allows_no_zstd_only_when_requested() {
        use std::os::unix::fs::PermissionsExt;
        let bin = std::env::temp_dir().join(format!("kiln-cli-tools-py-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&bin);
        std::fs::create_dir_all(&bin).unwrap();
        let fake = |name: &str, answer: &str| {
            let p = bin.join(name);
            std::fs::write(&p, format!("#!/bin/sh\necho '{answer}'\n")).unwrap();
            std::fs::set_permissions(&p, std::fs::Permissions::from_mode(0o755)).unwrap();
            p
        };
        let py313 = fake("python3", "kiln-python 3 13 -");
        let loc = kiln_manage::cooktools::Locate {
            repo: repo(),
            path: Some(bin.clone().into_os_string()),
            ..Default::default()
        };
        let strict_err = locate_cook_tools(&loc, true).unwrap_err();
        assert!(strict_err.to_string().contains("zstd"), "{strict_err}");
        let relaxed = locate_cook_tools(&loc, false).unwrap();
        assert_eq!(relaxed.python.program, py313);
        assert_eq!(relaxed.python.version, (3, 13));
        assert!(relaxed.python.zstd.is_empty());

        // Python older than MIN_PYTHON is still refused without zstd.
        fake("python3", "kiln-python 3 9 -");
        let old_err = locate_cook_tools(&loc, false).unwrap_err();
        assert!(old_err.to_string().contains("Python 3.9") && old_err.to_string().contains("3.10"), "{old_err}");

        let _ = std::fs::remove_dir_all(&bin);
    }
}
