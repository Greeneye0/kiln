// SPDX-License-Identifier: MIT
//! Validate the installed checker beside the running executable before each managed review.
//! A package or profile cannot select the verifier. Release builds require a complete hash
//! manifest. A source build may also use an unpackaged companion with matching live identity.

use crate::community_libraries::{GAME_FUNCTION_API, LOCAL_API, LOCAL_PIN, qualified_runtime_api};
use crate::library::TempDir;
use crate::profile::KILN_API;
use crate::semver::SemVersion;
use crate::{Error, ErrorCode, Result, hash};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

const DIR_NAME: &str = "library-check";
const MANIFEST_NAME: &str = "manifest.json";
const TOOL_NAME: &str = "Kiln.LibraryCheck";
const MAX_MANIFEST_BYTES: u64 = 256 * 1024;
const MAX_IDENTITY_BYTES: u64 = 4096;
const IDENTITY_TIMEOUT: Duration = Duration::from_secs(30);

const REQUIRED_PAYLOAD: &[&str] = &[
    "Kiln.LibraryCheck.dll",
    "Kiln.LibraryCheck.deps.json",
    "Kiln.LibraryCheck.runtimeconfig.json",
    "Kiln.Host.dll",
    "Kiln.Api.dll",
    "Kiln.Blocks.dll",
    "Kiln.Libraries.json",
];
const GAME_FUNCTION_PAYLOAD: &[&str] = &["Kiln.Hooks.dll"];

#[derive(Clone, Debug)]
struct Expected<'a> {
    pub kiln: &'a str,
    pub api: &'a str,
    pub binding_pin: &'a str,
    pub platform: &'a str,
    pub executable: &'a str,
    pub release_build: bool,
}

impl Expected<'static> {
    pub fn current() -> Self {
        Self {
            kiln: crate::version(),
            api: KILN_API,
            binding_pin: LOCAL_PIN,
            platform: current_platform(),
            executable: current_executable(),
            release_build: option_env!("KILN_RELEASE_BUILD") == Some("1"),
        }
    }
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct VerifiedChecker {
    pub ok: bool,
    pub checker: PathBuf,
    pub kiln: String,
    pub api: String,
    pub binding_pin: String,
    pub platform: String,
    pub manifest_verified: bool,
    pub files_verified: usize,
    pub blocks_available: bool,
    pub hooks_available: bool,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct Manifest {
    format: u32,
    tool: String,
    kiln: String,
    api: String,
    binding_pin: String,
    platforms: BTreeMap<String, String>,
    files: BTreeMap<String, String>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct IdentityReply {
    format: u32,
    kiln: String,
    api: String,
    binding_pin: String,
    blocks_available: bool,
    // API 0.2.63 checkers have no provider adapter and omit this field.
    #[serde(default)]
    hooks_available: bool,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct ErrorReply {
    #[allow(dead_code)]
    format: u32,
    #[allow(dead_code)]
    accepted: bool,
    reason: Option<String>,
}

fn current_platform() -> &'static str {
    #[cfg(all(target_os = "linux", target_arch = "x86_64"))]
    { "linux-x86_64" }
    #[cfg(all(target_os = "windows", target_arch = "x86_64"))]
    { "windows-x86_64" }
    #[cfg(not(any(
        all(target_os = "linux", target_arch = "x86_64"),
        all(target_os = "windows", target_arch = "x86_64")
    )))]
    { concat!(env!("CARGO_PKG_NAME"), "-unsupported") }
}

fn current_executable() -> &'static str {
    if cfg!(windows) { "Kiln.LibraryCheck.exe" } else { "Kiln.LibraryCheck" }
}

fn conflict(message: impl Into<String>) -> Error {
    Error::new(ErrorCode::Conflict, message.into())
}

fn unsupported(message: impl Into<String>) -> Error {
    Error::new(ErrorCode::Unsupported, message.into())
}

fn companion_archive(kiln: &str) -> String {
    format!("kiln-library-check-{kiln}.zip")
}

fn is_safe_flat_name(name: &str) -> bool {
    !name.is_empty()
        && name != "."
        && name != ".."
        && name != MANIFEST_NAME
        && !name.contains('/')
        && !name.contains('\\')
        && !name.contains(':')
        && !name.chars().any(char::is_control)
        && !name.ends_with('.')
        && !name.ends_with(' ')
}

fn is_lower_sha256(hex: &str) -> bool {
    hex.len() == 64 && hex.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

fn needs_hooks(api: &str) -> bool {
    SemVersion::try_parse(api)
        .zip(SemVersion::try_parse(GAME_FUNCTION_API))
        .is_some_and(|(actual, floor)| actual.compare(&floor).is_ge())
}

// The same release rule as the host and the launcher preview: a bare 0.x.y from the local floor
// on, or a bare 1.x.y. The manifest hashes and the live identity still prove the checker itself.
fn validate_runtime_api(api: &str) -> Result<()> {
    let Some(parsed) = SemVersion::try_parse(api) else {
        return Err(conflict(format!(
            "Kiln.LibraryCheck runtime API '{api}' is not a valid bare 0.x.y (minimum {LOCAL_API}) or 1.x.y version."
        )));
    };
    if parsed.release().to_string() != api || !qualified_runtime_api(&parsed) {
        return Err(conflict(format!(
            "Kiln.LibraryCheck runtime API '{api}' does not satisfy the binding floor (a bare 0.x.y >= {LOCAL_API}, or a bare 1.x.y)."
        )));
    }
    Ok(())
}

fn expected_platform_exe(platform: &str) -> Option<&'static str> {
    match platform {
        "linux-x86_64" => Some("Kiln.LibraryCheck"),
        "windows-x86_64" => Some("Kiln.LibraryCheck.exe"),
        _ => None,
    }
}

fn read_regular_bounded(path: &Path, limit: u64, what: &str) -> Result<Vec<u8>> {
    let meta = fs::symlink_metadata(path)
        .map_err(|_| conflict(format!("Cannot read {what} at {}.", path.display())))?;
    if meta.file_type().is_symlink() {
        return Err(conflict(format!("{what} at {} must not be a symlink.", path.display())));
    }
    if !meta.is_file() || meta.len() > limit {
        return Err(conflict(format!("{what} at {} is not a valid regular file within the size limit.", path.display())));
    }
    let mut bytes = Vec::new();
    fs::File::open(path)?.take(limit + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 != meta.len() || bytes.len() as u64 > limit {
        return Err(conflict(format!("{what} at {} changed while reading.", path.display())));
    }
    Ok(bytes)
}

fn verify_manifest(dir: &Path, expected: &Expected<'_>) -> Result<usize> {
    let mpath = dir.join(MANIFEST_NAME);
    let archive = companion_archive(expected.kiln);
    let bytes = read_regular_bounded(&mpath, MAX_MANIFEST_BYTES, "Kiln.LibraryCheck manifest")?;
    let manifest: Manifest = serde_json::from_slice(&bytes).map_err(|_| {
        conflict(format!(
            "Kiln.LibraryCheck manifest {} is invalid. Restore the matching {archive} beside kiln.",
            mpath.display()
        ))
    })?;
    if manifest.format != 1 || manifest.tool != TOOL_NAME {
        return Err(conflict(format!(
            "Kiln.LibraryCheck manifest {} has an unsupported format or tool name. Restore the matching {archive} beside kiln.",
            mpath.display()
        )));
    }
    if manifest.kiln != expected.kiln {
        return Err(conflict(format!(
            "Kiln.LibraryCheck version mismatch: companion is {}, but this kiln CLI is {}. Unpack the matching {archive} beside kiln.",
            manifest.kiln, expected.kiln
        )));
    }
    if manifest.api != expected.api || manifest.binding_pin != expected.binding_pin {
        return Err(conflict(format!(
            "Kiln.LibraryCheck API binding mismatch: companion declares API {} ({}), but this kiln CLI requires API {} ({}). Unpack the matching {archive} beside kiln.",
            manifest.api, manifest.binding_pin, expected.api, expected.binding_pin
        )));
    }
    validate_runtime_api(&manifest.api)?;
    if manifest.platforms.is_empty() {
        return Err(conflict(format!(
            "Kiln.LibraryCheck manifest {} lists no platforms. Restore the matching {archive} beside kiln.",
            mpath.display()
        )));
    }
    for (plat, exe) in &manifest.platforms {
        let Some(want_exe) = expected_platform_exe(plat) else {
            return Err(conflict(format!(
                "Kiln.LibraryCheck manifest {} lists unsupported platform {plat}. Restore the matching {archive} beside kiln.",
                mpath.display()
            )));
        };
        if exe != want_exe || !manifest.files.contains_key(exe) {
            return Err(conflict(format!(
                "Kiln.LibraryCheck manifest {} has an invalid entry for platform {plat}. Restore the matching {archive} beside kiln.",
                mpath.display()
            )));
        }
    }
    if manifest.platforms.get(expected.platform).map(String::as_str) != Some(expected.executable) {
        return Err(conflict(format!(
            "Kiln.LibraryCheck does not include platform {} ({}). Unpack the matching {archive} beside kiln.",
            expected.platform, expected.executable
        )));
    }
    for (name, sha) in &manifest.files {
        if !is_safe_flat_name(name) || !is_lower_sha256(sha) {
            return Err(conflict(format!(
                "Kiln.LibraryCheck manifest {} has an invalid file entry '{name}'. Restore the matching {archive} beside kiln.",
                mpath.display()
            )));
        }
        let lower = name.to_ascii_lowercase();
        if lower.ends_with(".pdb") || lower.ends_with(".xml") {
            return Err(conflict(format!(
                "Kiln.LibraryCheck manifest {} lists non-shipping file '{name}'. Restore the matching {archive} beside kiln.",
                mpath.display()
            )));
        }
    }
    let extra_payload: &[&str] = if needs_hooks(&manifest.api) { GAME_FUNCTION_PAYLOAD } else { &[] };
    for required in REQUIRED_PAYLOAD
        .iter()
        .chain(extra_payload.iter())
        .copied()
        .chain(std::iter::once(expected.executable))
    {
        if !manifest.files.contains_key(required) {
            return Err(conflict(format!(
                "Kiln.LibraryCheck manifest {} is missing required file {required}. Restore the matching {archive} beside kiln.",
                mpath.display()
            )));
        }
    }

    let mut actual_files = BTreeSet::new();
    for entry in fs::read_dir(dir)? {
        let entry = entry?;
        let name = entry.file_name().to_str().map(str::to_owned).ok_or_else(|| {
            conflict(format!("Kiln.LibraryCheck directory {} contains a non-UTF-8 file name.", dir.display()))
        })?;
        let path = entry.path();
        let meta = fs::symlink_metadata(&path)?;
        if meta.file_type().is_symlink() {
            return Err(conflict(format!(
                "Kiln.LibraryCheck refuses symlink {} inside {}. Restore the matching {archive} beside kiln.",
                name, dir.display()
            )));
        }
        if !meta.is_file() {
            return Err(conflict(format!(
                "Kiln.LibraryCheck refuses unexpected non-file entry {} inside {}. Restore the matching {archive} beside kiln.",
                name, dir.display()
            )));
        }
        if name != MANIFEST_NAME {
            if !manifest.files.contains_key(&name) {
                return Err(conflict(format!(
                    "Kiln.LibraryCheck refuses unlisted file {} inside {}. Restore the matching {archive} beside kiln.",
                    name, dir.display()
                )));
            }
            actual_files.insert(name);
        }
    }

    for (name, want_sha) in &manifest.files {
        if !actual_files.contains(name) {
            return Err(conflict(format!(
                "Kiln.LibraryCheck is missing file {} listed in {}. Restore the matching {archive} beside kiln.",
                name, mpath.display()
            )));
        }
        let path = dir.join(name);
        let got_sha = if name == "Kiln.Libraries.json" {
            use crate::community_libraries::installed::{MAX_MARKER_BYTES, valid_marker};
            let bytes = read_regular_bounded(&path, MAX_MARKER_BYTES, name)?;
            if !valid_marker(&bytes) {
                return Err(conflict(format!(
                    "Kiln.LibraryCheck file {name} must declare binding {LOCAL_PIN}. Restore the matching {archive} beside kiln."
                )));
            }
            hash::sha256_hex(&bytes)
        } else {
            hash::sha256_file(&path)?.0
        };
        if &got_sha != want_sha {
            return Err(conflict(format!(
                "Kiln.LibraryCheck file {} does not match its manifest SHA-256. Restore the matching {archive} beside kiln.",
                name
            )));
        }
    }

    Ok(manifest.files.len())
}

fn check_executable(tool: &Path, expected: &Expected<'_>) -> Result<()> {
    let archive = companion_archive(expected.kiln);
    let meta = match fs::symlink_metadata(tool) {
        Ok(m) => m,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
            return Err(unsupported(format!(
                "Kiln.LibraryCheck is missing beside this kiln ({}). Unpack the matching {archive} beside kiln before changing or verifying a profile.",
                tool.display()
            )));
        }
        Err(e) => return Err(e.into()),
    };
    if meta.file_type().is_symlink() {
        return Err(conflict(format!(
            "Kiln.LibraryCheck at {} must not be a symlink. Restore the matching {archive} beside kiln.",
            tool.display()
        )));
    }
    if !meta.is_file() {
        return Err(unsupported(format!(
            "Kiln.LibraryCheck is missing beside this kiln ({}). Unpack the matching {archive} beside kiln before changing or verifying a profile.",
            tool.display()
        )));
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        if meta.permissions().mode() & 0o111 == 0 {
            return Err(conflict(format!(
                "Kiln.LibraryCheck at {} is not executable. Restore permissions or unpack {archive} with executable modes preserved.",
                tool.display()
            )));
        }
    }
    Ok(())
}

fn probe_identity(dir: &Path, tool: &Path, expected: &Expected<'_>, require_services: bool) -> Result<IdentityReply> {
    let archive = companion_archive(expected.kiln);
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-check-id")?;
    let output = temp.path().join("identity.json");
    let mut child = Command::new(tool)
        .arg("--identity")
        .current_dir(dir)
        .env_remove("DOTNET_STARTUP_HOOKS")
        .env_remove("DOTNET_ADDITIONAL_DEPS")
        .stdin(Stdio::null())
        .stdout(fs::File::create_new(&output)?)
        .stderr(Stdio::null())
        .spawn()
        .map_err(|_| conflict(format!(
            "Could not start Kiln.LibraryCheck. Repair the CLI, unpack the matching {archive} beside kiln, and verify its .NET 10 runtime."
        )))?;
    let started = Instant::now();
    let status = loop {
        if let Some(status) = child.try_wait()? {
            break status;
        }
        if started.elapsed() >= IDENTITY_TIMEOUT {
            let _ = child.kill();
            let _ = child.wait();
            return Err(conflict("Kiln.LibraryCheck identity check timed out. Repair the CLI and its .NET runtime."));
        }
        std::thread::sleep(Duration::from_millis(20));
    };
    let bytes = read_regular_bounded(&output, MAX_IDENTITY_BYTES, "Kiln.LibraryCheck identity response")?;
    if !status.success() {
        if let Ok(err) = serde_json::from_slice::<ErrorReply>(&bytes) {
            if let Some(reason) = err.reason.filter(|r| !r.trim().is_empty()) {
                return Err(conflict(format!("Kiln.LibraryCheck refused identity check. {reason}")));
            }
        }
        return Err(conflict(format!(
            "Kiln.LibraryCheck failed its identity check. Restore the matching {archive} beside kiln and verify its .NET 10 runtime."
        )));
    }
    let reply: IdentityReply = serde_json::from_slice(&bytes).map_err(|_| {
        conflict(format!(
            "Invalid Kiln.LibraryCheck identity response. Restore the matching {archive} beside kiln."
        ))
    })?;
    if reply.format != 1 {
        return Err(conflict(format!(
            "Unsupported Kiln.LibraryCheck identity format {}. Restore the matching {archive} beside kiln.",
            reply.format
        )));
    }
    if reply.kiln != expected.kiln {
        return Err(conflict(format!(
            "Kiln.LibraryCheck version mismatch: companion reported Kiln {}, but this kiln CLI is {}. Unpack the matching {archive} beside kiln.",
            reply.kiln, expected.kiln
        )));
    }
    if reply.api != expected.api || reply.binding_pin != expected.binding_pin {
        return Err(conflict(format!(
            "Kiln.LibraryCheck API binding mismatch: companion reported API {} ({}), but this kiln CLI requires API {} ({}). Unpack the matching {archive} beside kiln.",
            reply.api, reply.binding_pin, expected.api, expected.binding_pin
        )));
    }
    validate_runtime_api(&reply.api)?;
    if require_services && !reply.blocks_available {
        return Err(conflict(format!(
            "Kiln.LibraryCheck is missing a matching Kiln.Blocks service assembly. Restore the matching {archive} beside kiln."
        )));
    }
    if require_services && needs_hooks(&reply.api) && !reply.hooks_available {
        return Err(conflict(format!(
            "Kiln.LibraryCheck could not load a matching Kiln.Hooks service. Restore the matching {archive} beside kiln."
        )));
    }
    Ok(reply)
}

/// Verify the trusted `library-check` companion beside the running `kiln` executable.
pub fn verify_checker(require_manifest: bool) -> Result<VerifiedChecker> {
    let exe = std::env::current_exe()?;
    let beside = exe
        .parent()
        .ok_or_else(|| conflict("Cannot locate the application directory."))?;
    verify_in(beside, &Expected::current(), require_manifest)
}

/// Verify the trusted `library-check` companion under `beside/library-check/`.
fn verify_in(beside: &Path, expected: &Expected<'_>, require_manifest: bool) -> Result<VerifiedChecker> {
    validate_runtime_api(expected.api)?;
    let archive = companion_archive(expected.kiln);
    let dir = beside.join(DIR_NAME);
    let dir_meta = match fs::symlink_metadata(&dir) {
        Ok(m) => m,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
            return Err(unsupported(format!(
                "Kiln.LibraryCheck is missing beside this kiln ({}). Unpack the matching {archive} beside kiln before changing or verifying a profile.",
                dir.display()
            )));
        }
        Err(e) => return Err(e.into()),
    };
    if dir_meta.file_type().is_symlink() {
        return Err(conflict(format!(
            "Kiln.LibraryCheck directory {} must not be a symlink. Restore the matching {archive} beside kiln.",
            dir.display()
        )));
    }
    if !dir_meta.is_dir() {
        return Err(unsupported(format!(
            "Kiln.LibraryCheck is missing beside this kiln ({}). Unpack the matching {archive} beside kiln before changing or verifying a profile.",
            dir.display()
        )));
    }

    let mpath = dir.join(MANIFEST_NAME);
    let has_manifest = match fs::symlink_metadata(&mpath) {
        Ok(_) => true,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => false,
        Err(e) => return Err(e.into()),
    };

    let (manifest_verified, files_verified) = if has_manifest {
        (true, verify_manifest(&dir, expected)?)
    } else if require_manifest || expected.release_build {
        return Err(conflict(format!(
            "Kiln.LibraryCheck is missing {}. Unpack the matching {archive} beside kiln.",
            mpath.display()
        )));
    } else {
        for entry in fs::read_dir(&dir)? {
            let entry = entry?;
            let meta = fs::symlink_metadata(entry.path())?;
            if meta.file_type().is_symlink() {
                return Err(conflict(format!(
                    "Kiln.LibraryCheck refuses symlink {} inside {}. Restore the matching {archive} beside kiln.",
                    entry.file_name().to_string_lossy(),
                    dir.display()
                )));
            }
        }
        (false, 0)
    };

    let tool = dir.join(expected.executable);
    check_executable(&tool, expected)?;
    crate::engine_mods::refuse_symlink_path(beside, &tool)?;
    let identity = probe_identity(&dir, &tool, expected, manifest_verified || require_manifest || expected.release_build)?;
    Ok(VerifiedChecker {
        ok: true,
        checker: tool,
        kiln: identity.kiln,
        api: identity.api,
        binding_pin: identity.binding_pin,
        platform: expected.platform.to_owned(),
        manifest_verified,
        files_verified,
        blocks_available: identity.blocks_available,
        hooks_available: identity.hooks_available,
    })
}

#[cfg(all(test, unix))]
mod tests {
    use super::*;
    use serde_json::json;

    fn expected<'a>(kiln: &'a str, release_build: bool) -> Expected<'a> {
        expected_with_api(kiln, KILN_API, release_build)
    }

    fn expected_with_api<'a>(kiln: &'a str, api: &'a str, release_build: bool) -> Expected<'a> {
        // The shell stub represents the Linux payload, including when this
        // test runs on another Unix host. The CLI tests use the real platform.
        Expected {
            kiln,
            api,
            binding_pin: LOCAL_PIN,
            platform: "linux-x86_64",
            executable: "Kiln.LibraryCheck",
            release_build,
        }
    }

    fn write_fake_checker(dir: &Path, kiln: &str, api: &str, pin: &str, blocks: bool, with_manifest: bool) {
        let hooks = needs_hooks(api).then_some(true);
        write_checker_identity(dir, kiln, api, pin, blocks, with_manifest, hooks);
    }

    fn write_checker_identity(dir: &Path, kiln: &str, api: &str, pin: &str, blocks: bool, with_manifest: bool, hooks: Option<bool>) {
        use std::os::unix::fs::PermissionsExt;
        fs::create_dir_all(dir).unwrap();
        let exe_name = current_executable();
        let mut reply = json!({
            "format": 1,
            "kiln": kiln,
            "api": api,
            "bindingPin": pin,
            "blocksAvailable": blocks,
        });
        if let Some(available) = hooks {
            reply["hooksAvailable"] = json!(available);
        }
        let script = format!("#!/bin/sh\nif [ \"$1\" = \"--identity\" ]; then printf '%s\\n' '{reply}'; exit 0; fi\nexit 1\n");
        let exe_path = dir.join(exe_name);
        fs::write(&exe_path, script.as_bytes()).unwrap();
        fs::set_permissions(&exe_path, fs::Permissions::from_mode(0o755)).unwrap();
        let extra_payload: &[&str] = if needs_hooks(api) { GAME_FUNCTION_PAYLOAD } else { &[] };
        for name in REQUIRED_PAYLOAD.iter().chain(extra_payload.iter()).copied() {
            fs::write(dir.join(name), format!("fixture {name}")).unwrap();
        }
        fs::write(dir.join("Kiln.Libraries.json"), json!({"binding":pin}).to_string()).unwrap();
        if with_manifest {
            let mut files = BTreeMap::new();
            for name in REQUIRED_PAYLOAD
                .iter()
                .chain(extra_payload.iter())
                .copied()
                .chain(std::iter::once(exe_name))
            {
                files.insert(name, hash::sha256_file(&dir.join(name)).unwrap().0);
            }
            let manifest = json!({
                "format": 1,
                "tool": TOOL_NAME,
                "kiln": kiln,
                "api": api,
                "bindingPin": pin,
                "platforms": { "linux-x86_64": exe_name },
                "files": files,
            });
            fs::write(dir.join(MANIFEST_NAME), serde_json::to_vec_pretty(&manifest).unwrap()).unwrap();
        } else if dir.join(MANIFEST_NAME).exists() {
            fs::remove_file(dir.join(MANIFEST_NAME)).unwrap();
        }
    }

    #[test]
    fn a_hashed_marker_for_another_binding_does_not_qualify_a_1x_checker() {
        let scratch = TempDir::new(&std::env::temp_dir(), "cli-checker-marker").unwrap();
        let root = scratch.path();
        let dir = root.join(DIR_NAME);
        let exp = expected_with_api("1.0.1", "1.0.0", true);
        write_fake_checker(&dir, exp.kiln, exp.api, LOCAL_PIN, true, true);
        let marker = "Kiln.Libraries.json";
        for bytes in [r#"{"binding":"csharp/1/1/1.0.0"}"#, r#"{"binding":"unknown","binding":"csharp/1/1/0.2.63"}"#,
                      r#"["csharp/1/1/0.2.63"]"#] {
            fs::write(dir.join(marker), bytes).unwrap();
            let mut manifest: serde_json::Value = serde_json::from_slice(&fs::read(dir.join(MANIFEST_NAME)).unwrap()).unwrap();
            manifest["files"][marker] = json!(hash::sha256_hex(bytes.as_bytes()));
            fs::write(dir.join(MANIFEST_NAME), serde_json::to_vec_pretty(&manifest).unwrap()).unwrap();
            let err = verify_in(root, &exp, true).unwrap_err();
            assert!(err.message.contains(marker), "{}", err.message);
        }
    }

    #[test]
    fn accepts_matching_manifest_and_refuses_missing_tampered_extra_mismatched_and_symlink() {
        let scratch = TempDir::new(&std::env::temp_dir(), "cli-checker-unit").unwrap();
        let root = scratch.path();
        let exp = expected("0.2.0-dev.33.6.local", true);

        // Missing library-check directory
        let missing = verify_in(root, &exp, true).unwrap_err();
        assert_eq!(missing.code, ErrorCode::Unsupported);
        assert!(missing.message.contains("Kiln.LibraryCheck"));
        assert!(missing.message.contains("kiln-library-check-0.2.0-dev.33.6.local.zip"));

        // Valid staged companion
        let dir = root.join(DIR_NAME);
        write_fake_checker(&dir, exp.kiln, exp.api, LOCAL_PIN, true, true);
        let ok = verify_in(root, &exp, true).unwrap();
        assert!(ok.manifest_verified);
        assert!(ok.blocks_available);
        assert_eq!(ok.files_verified, REQUIRED_PAYLOAD.len() + GAME_FUNCTION_PAYLOAD.len() + 1);

        let unsupported = Expected { platform: "other-os", ..exp.clone() };
        let err = verify_in(root, &unsupported, false).unwrap_err();
        assert!(err.message.contains("does not include platform other-os"), "{}", err.message);

        // Tampered file hash
        fs::write(dir.join("Kiln.Host.dll"), b"tampered").unwrap();
        let err = verify_in(root, &exp, true).unwrap_err();
        assert!(err.message.contains("SHA-256"), "{}", err.message);
        write_fake_checker(&dir, exp.kiln, exp.api, LOCAL_PIN, true, true);

        // Extra unlisted file
        fs::write(dir.join("Extra.dll"), b"unlisted").unwrap();
        let err = verify_in(root, &exp, true).unwrap_err();
        assert!(err.message.contains("unlisted"), "{}", err.message);
        fs::remove_file(dir.join("Extra.dll")).unwrap();

        // Missing manifest in release build fails closed
        fs::remove_file(dir.join(MANIFEST_NAME)).unwrap();
        let err = verify_in(root, &exp, false).unwrap_err();
        assert!(err.message.contains("manifest.json"), "{}", err.message);

        // Dev build without manifest still verifies live --identity
        let dev_exp = expected("0.2.0-dev.33.6.local", false);
        let dev_ok = verify_in(root, &dev_exp, false).unwrap();
        assert!(!dev_ok.manifest_verified);
        assert_eq!(dev_ok.kiln, dev_exp.kiln);

        // Mismatched version without manifest is still refused via --identity
        write_fake_checker(&dir, "0.2.0-dev.33.5", dev_exp.api, LOCAL_PIN, true, false);
        let err = verify_in(root, &dev_exp, false).unwrap_err();
        assert!(err.message.contains("version mismatch"), "{}", err.message);

        // Mismatched version with manifest is refused before execution
        write_fake_checker(&dir, "0.2.0-dev.33.5", dev_exp.api, LOCAL_PIN, true, true);
        let err = verify_in(root, &dev_exp, false).unwrap_err();
        assert!(err.message.contains("version mismatch"), "{}", err.message);

        // Missing Kiln.Blocks availability in bundle mode is refused
        write_fake_checker(&dir, exp.kiln, exp.api, LOCAL_PIN, false, true);
        let err = verify_in(root, &exp, true).unwrap_err();
        assert!(err.message.contains("Kiln.Blocks"), "{}", err.message);

        // Symlinked library-check directory is refused
        let alt = root.join("real-checker");
        fs::rename(&dir, &alt).unwrap();
        std::os::unix::fs::symlink(&alt, &dir).unwrap();
        let err = verify_in(root, &dev_exp, false).unwrap_err();
        assert!(err.message.contains("symlink"), "{}", err.message);
    }

    #[test]
    fn game_function_bundle_needs_a_usable_hooks_service_as_well_as_a_file() {
        let scratch = TempDir::new(&std::env::temp_dir(), "cli-checker-hooks").unwrap();
        let dir = scratch.path().join(DIR_NAME);
        let expected = expected_with_api("0.2.0-dev.33.8", "0.2.64", true);
        for hooks in [None, Some(false), Some(true)] {
            write_checker_identity(&dir, expected.kiln, expected.api, LOCAL_PIN, true, true, hooks);
            let verified = verify_in(scratch.path(), &expected, true);
            if hooks == Some(true) {
                verified.unwrap();
            } else {
                let err = verified.unwrap_err();
                assert!(err.message.contains("Kiln.Hooks"), "{}", err.message);
            }
        }
    }

    #[test]
    fn newer_runtime_api_preserves_binding_pin_and_rejects_exact_mismatch_and_floor_violations() {
        let scratch = TempDir::new(&std::env::temp_dir(), "cli-checker-api").unwrap();
        let root = scratch.path();
        let dir = root.join(DIR_NAME);

        // Newer combined release (API 0.2.64) preserving binding pin csharp/1/1/0.2.63 passes when CLI and companion match.
        let exp_64 = expected_with_api("0.2.0-dev.34.0", "0.2.64", true);
        write_fake_checker(&dir, exp_64.kiln, "0.2.64", LOCAL_PIN, true, true);
        let ok = verify_in(root, &exp_64, true).unwrap();
        assert_eq!(ok.api, "0.2.64");
        assert_eq!(ok.binding_pin, LOCAL_PIN);

        // Missing Kiln.Hooks.dll in a 0.2.64 companion manifest is refused; 0.2.63 does not require it.
        let mut no_hooks: serde_json::Value = serde_json::from_slice(&fs::read(dir.join(MANIFEST_NAME)).unwrap()).unwrap();
        no_hooks["files"].as_object_mut().unwrap().remove("Kiln.Hooks.dll");
        fs::remove_file(dir.join("Kiln.Hooks.dll")).unwrap();
        fs::write(dir.join(MANIFEST_NAME), serde_json::to_vec_pretty(&no_hooks).unwrap()).unwrap();
        let err = verify_in(root, &exp_64, true).unwrap_err();
        assert!(err.message.contains("Kiln.Hooks.dll"), "{}", err.message);
        let exp_63 = expected_with_api("0.2.0-dev.33.7", "0.2.63", true);
        write_fake_checker(&dir, exp_63.kiln, "0.2.63", LOCAL_PIN, true, true);
        assert_eq!(verify_in(root, &exp_63, true).unwrap().api, "0.2.63");

        // Exact API mismatch (0.2.63 or 0.2.65 companion against 0.2.64 CLI) is refused both with and without manifest.
        for wrong_api in ["0.2.63", "0.2.65"] {
            write_fake_checker(&dir, exp_64.kiln, wrong_api, LOCAL_PIN, true, true);
            let err = verify_in(root, &exp_64, true).unwrap_err();
            assert!(err.message.contains("API binding mismatch"), "{wrong_api}: {}", err.message);

            let dev_64 = expected_with_api("0.2.0-dev.34.0", "0.2.64", false);
            write_fake_checker(&dir, dev_64.kiln, wrong_api, LOCAL_PIN, true, false);
            assert!(!dir.join(MANIFEST_NAME).exists());
            let err = verify_in(root, &dev_64, false).unwrap_err();
            assert!(err.message.contains("companion reported API"), "{wrong_api}: {}", err.message);
        }

        // Changed binding pin is refused even when API matches.
        write_fake_checker(&dir, exp_64.kiln, "0.2.64", "csharp/1/1/0.2.64", true, true);
        let err = verify_in(root, &exp_64, true).unwrap_err();
        assert!(err.message.contains("API binding mismatch"), "{}", err.message);

        // Kiln 1.x keeps binding 1 with the same pin, so a matching 1.x CLI and companion verify.
        // The pin, the hashes and the Kiln.Hooks payload are still required.
        for good_api in ["1.0.0", "1.3.2"] {
            let good_exp = expected_with_api(good_api, good_api, true);
            write_fake_checker(&dir, good_exp.kiln, good_api, LOCAL_PIN, true, true);
            let ok = verify_in(root, &good_exp, true).unwrap();
            assert_eq!((ok.api.as_str(), ok.binding_pin.as_str()), (good_api, LOCAL_PIN));
            write_fake_checker(&dir, good_exp.kiln, good_api, "csharp/1/1/1.0.0", true, true);
            let err = verify_in(root, &good_exp, true).unwrap_err();
            assert!(err.message.contains("API binding mismatch"), "{good_api}: {}", err.message);
            write_fake_checker(&dir, good_exp.kiln, "0.2.69", LOCAL_PIN, true, true);
            let err = verify_in(root, &good_exp, true).unwrap_err();
            assert!(err.message.contains("API binding mismatch"), "{good_api}: {}", err.message);
        }
        let one = expected_with_api("1.0.0", "1.0.0", true);
        write_fake_checker(&dir, one.kiln, "1.0.0", LOCAL_PIN, true, true);
        let mut no_hooks: serde_json::Value = serde_json::from_slice(&fs::read(dir.join(MANIFEST_NAME)).unwrap()).unwrap();
        no_hooks["files"].as_object_mut().unwrap().remove("Kiln.Hooks.dll");
        fs::remove_file(dir.join("Kiln.Hooks.dll")).unwrap();
        fs::write(dir.join(MANIFEST_NAME), serde_json::to_vec_pretty(&no_hooks).unwrap()).unwrap();
        let err = verify_in(root, &one, true).unwrap_err();
        assert!(err.message.contains("Kiln.Hooks.dll"), "{}", err.message);

        // Below-floor, prerelease, build-tagged, partial or later-major API versions are refused even if
        // expected and companion agree.
        for bad_api in ["0.2.62", "0.2.63-libraries.1", "0.2.64-alpha.1", "1.0.0-rc.1", "1.0.0+build.7", "1.0", "2.0.0"] {
            let bad_exp = expected_with_api("0.2.0-dev.34.0", bad_api, true);
            write_fake_checker(&dir, bad_exp.kiln, bad_api, LOCAL_PIN, true, true);
            let err = verify_in(root, &bad_exp, true).unwrap_err();
            assert!(err.message.contains("floor"), "{bad_api}: {}", err.message);
        }
    }
}
