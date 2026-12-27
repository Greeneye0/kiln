// SPDX-License-Identifier: MIT
//! Where things are: the Kiln repository (cook tools, labs), the MDK feed, the Kiln.Sdk native folder, external tools.

use crate::out::CliError;
use anyhow::Result;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitStatus};

const VERSION_PROPS: &str = include_str!("../../../managed/Kiln.Sdk/Sdk/Kiln.Version.props");

static SDK_VERSION: std::sync::OnceLock<&'static str> = std::sync::OnceLock::new();

/// What the program was built with (main.rs), so a new release's number compiles no more than that file.
pub fn set_sdk_version(v: Option<&'static str>) {
    if let Some(v) = v.filter(|v| !v.is_empty()) {
        let _ = SDK_VERSION.set(v);
    }
}

/// The MDK version this kiln came with: the release's (`KILN_SDK_VERSION` when it was built, tools/release/release.sh), else
/// Kiln.Sdk's base version (Kiln.Version.props), which a feed packed from a working tree extends (`<base>-dev.local.<date>.<time>`).
pub fn sdk_version() -> &'static str {
    if let Some(v) = SDK_VERSION.get() {
        return v;
    }
    let s = VERSION_PROPS;
    s.split("<KilnSdkVersion>").nth(1).and_then(|r| r.split("</KilnSdkVersion>").next()).unwrap_or("0.0.0").trim()
}

/// Whether a feed's package of version `ver` may stand in for `own`, which the feed lacks: the same base version, and never
/// a test build's (`<base>-beta.N`) for a release's kiln, so a final kiln does not take a beta's SDK.
pub fn stands_in(ver: &str, own: &str) -> bool {
    let base = own.split(['-', '+']).next().unwrap_or(own);
    let same = ver == base || ver.starts_with(&format!("{base}-")) || ver.starts_with(&format!("{base}+"));
    same && !(own == base && ver.starts_with(&format!("{base}-beta.")))
}

/// `<id>.<version>.nupkg` in a feed: this kiln's own version when the feed has it, else the newest package that may stand in
/// for it (by file time), which is what managed/Kiln.Sdk/pack.sh made last from a working tree. The version is the second value.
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
            let ok = name.starts_with(&prefix) && stands_in(&ver, v);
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
    use kiln_manage::cooktools::{locate, locate_offline};
    let tools = if require_zstd { locate(l) } else { locate_offline(l) };
    tools.map_err(|e| CliError::new("tool_missing", e.message).into())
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
    fn a_releases_kiln_never_takes_a_test_builds_package() {
        for (ver, own, ok) in [
            ("1.0.0-beta.2", "1.0.0", false),
            ("1.0.0-dev.local.20261222.1", "1.0.0", true),
            ("1.0.0", "1.0.0-beta.2", true),
            ("1.0.0-beta.3", "1.0.0-beta.2", true),
            ("1.0.1", "1.0.0", false),
        ] {
            assert_eq!(stands_in(ver, own), ok, "{ver} for {own}");
        }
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
    fn a_failed_python_probe_is_not_an_offline_fallback() {
        use std::os::unix::fs::PermissionsExt;
        let bin = std::env::temp_dir().join(format!("kiln-cli-bad-probe-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&bin);
        std::fs::create_dir_all(&bin).unwrap();
        let python = bin.join("python3");
        std::fs::write(&python, "#!/bin/sh\necho 'kiln-python 3 14 stdlib'\nexit 1\n").unwrap();
        std::fs::set_permissions(&python, std::fs::Permissions::from_mode(0o755)).unwrap();
        let loc = kiln_manage::cooktools::Locate {
            repo: repo(),
            python: Some(python),
            ..Default::default()
        };
        assert!(locate_cook_tools(&loc, false).is_err());
        std::fs::remove_dir_all(bin).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn offline_selection_reuses_a_decoderless_probe_and_still_prefers_a_decoder() {
        use std::os::unix::fs::PermissionsExt;
        let bin = std::env::temp_dir().join(format!("kiln-cli-offline-probe-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&bin);
        std::fs::create_dir_all(&bin).unwrap();
        let first = bin.join("python3");
        std::fs::write(&first, "#!/bin/sh\necho probe >> \"$0.calls\"\necho 'kiln-python 3 13 -'\n").unwrap();
        std::fs::set_permissions(&first, std::fs::Permissions::from_mode(0o755)).unwrap();
        let loc = kiln_manage::cooktools::Locate {
            repo: repo(),
            env_python: Some(first.clone().into_os_string()),
            path: Some(bin.clone().into_os_string()),
            ..Default::default()
        };
        assert_eq!(locate_cook_tools(&loc, false).unwrap().python.program, first);
        assert_eq!(std::fs::read_to_string(bin.join("python3.calls")).unwrap(), "probe\n");

        let second = bin.join("python");
        std::fs::write(&second, "#!/bin/sh\necho 'kiln-python 3 14 stdlib'\n").unwrap();
        std::fs::set_permissions(&second, std::fs::Permissions::from_mode(0o755)).unwrap();
        assert_eq!(locate_cook_tools(&loc, false).unwrap().python.program, second);
        std::fs::remove_dir_all(bin).unwrap();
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
