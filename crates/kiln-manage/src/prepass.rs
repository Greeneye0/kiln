// SPDX-License-Identifier: MIT
//! Pre-start ShroudForge asset pass (`pass-ahead`): runs Kiln's standalone Windows helper (`kiln-prepass.exe`) after
//! the last background mod cook (`crate::cook_ahead`) while the game is closed, so the next game start finds the
//! prepared `.kfc` and `.kfc_resources` already up to date.
//!
//! Contracts & safety invariants:
//! - Runs as part of `cook_ahead` (same task kind `cook_ahead::TASK_KIND`), never a new task kind: 1.0's updates,
//!   Undo, automatic updates and server updates leave `cook_ahead` out of their busy check and ask it off via
//!   `crate::give_way`.
//! - Holds the Kiln runtime version it runs from in use via [`RuntimeHold`] / [`active_runtime_versions`] (for 1.0's
//!   "Remove old runtimes" `runtime_cleanup`) while also holding `give_way::Background` and `lock_game` so no install
//!   or uninstall changes `<game>/kiln/.install.json` underneath it.
//! - Uses only `<game>/kiln/plugins/shroudforge/kiln-prepass.exe` verified against `<game>/kiln/.install.json`.
//!   Never runs a native Linux binary against a Wine/Proton game folder (nanosecond vs 100-ns mtime mismatch): on
//!   Linux it runs `kiln-prepass.exe` inside the game's Proton/Wine runner, or skips cleanly when none is available.
//! - Gives way immediately on `give_way`, Cancel, launcher close, Steam update, or a game start: writes
//!   `kiln/state/prepass.stop`, waits briefly for cooperative exit, then terminates the child process tree/job and
//!   repairs any in-flight `.shroudforge-stage/pending.json` or `.bak.partial` leftovers.

use crate::game::{GameInstall, GameKind, Platform};
use crate::paths::DataDirs;
use serde::{Deserialize, Serialize};
use std::collections::HashSet;
use std::ffi::OsString;
use std::hash::{Hash, Hasher};
use std::io::{BufRead, BufReader, Read};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::mpsc::{Receiver, RecvTimeoutError, channel};
use std::sync::{LazyLock, Mutex, MutexGuard};
use std::time::{Duration, Instant};

/// OS exclusive lock held by `kiln-prepass.exe` (and checked by `kiln-shroudforge` `prepass_guard.h`).
pub const LOCK_REL: &str = "kiln/state/prepass.lock";
/// Atomic JSON record saying whether a pre-start pass is running, by whom and since when, or how it ended.
pub const STATE_REL: &str = "kiln/state/prepass.json";
/// Cooperative stop flag watched by `kiln-prepass.exe` and written by `kiln-manage` / `kiln-shroudforge`.
pub const STOP_REL: &str = "kiln/state/prepass.stop";

/// Relative path of the helper inside the game folder (shipped with the `shroudforge` runtime component).
pub const HELPER_REL: &str = "kiln/plugins/shroudforge/kiln-prepass.exe";
/// Relative path of Kiln's bundled ShroudForge runtime DLL.
pub const RUNTIME_REL: &str = "kiln/plugins/shroudforge/shroudforge-runtime.dll";

/// Exit codes defined by `tools/prepass/native/main.cpp`.
pub const EXIT_OK: i32 = 0;
pub const EXIT_BUSY: i32 = 10;
pub const EXIT_CANCELED: i32 = 11;

/// How long `kiln-manage` waits for `kiln-prepass.exe` to exit cooperatively after writing `prepass.stop`.
/// Chosen with `KILL_WAIT` so launcher shutdown (`LEAVE_WAIT = 3 s`) finishes stop + kill + stage repair cleanly.
pub const COOP_STOP_WAIT: Duration = Duration::from_millis(1200);
/// Hard cap on terminating a stuck child tree after `COOP_STOP_WAIT`.
#[cfg(windows)]
const KILL_WAIT: Duration = Duration::from_millis(1500);
/// Minimum extra free disk headroom required alongside the game archives before running a pre-start pass.
const FREE_SPACE_HEADROOM: u64 = 256 * 1024 * 1024;
/// Maximum wall-clock duration for a single background pre-start pass (heavy mod sets can take several minutes).
pub const MAX_DURATION: Duration = Duration::from_secs(600);
/// Poll interval while waiting on `kiln-prepass.exe` (keeps `give_way` responsive within tens of milliseconds).
const POLL_STEP: Duration = Duration::from_millis(50);

// ---------------------------------------------------------------- runtime version hold (1.0 Condition 3)

static ACTIVE_VERSIONS: LazyLock<Mutex<Vec<String>>> = LazyLock::new(Default::default);

/// Holds a Kiln runtime version in use while a pre-start pass runs from it.
/// 1.0's "Remove old runtimes" (`runtime_cleanup` / `pair.rs`) reads [`active_runtime_versions`] alongside
/// `pair::chosen()` so a runtime version currently driving a pre-start pass is never deleted.
#[derive(Debug)]
pub struct RuntimeHold {
    version: String,
}

impl RuntimeHold {
    pub fn new(version: impl Into<String>) -> Self {
        let version = version.into();
        if !version.is_empty() {
            ACTIVE_VERSIONS.lock().unwrap_or_else(|e| e.into_inner()).push(version.clone());
        }
        Self { version }
    }

    pub fn version(&self) -> &str {
        &self.version
    }
}

impl Drop for RuntimeHold {
    fn drop(&mut self) {
        if !self.version.is_empty() {
            let mut v = ACTIVE_VERSIONS.lock().unwrap_or_else(|e| e.into_inner());
            if let Some(i) = v.iter().position(|x| x == &self.version) {
                v.swap_remove(i);
            }
        }
    }
}

/// Lock guard over the active pre-start pass runtime versions.
/// Held across runtime cleanup deletion (`pair.rs`) so no new `RuntimeHold` can claim a version being removed.
pub struct ActiveRuntimeVersionsGuard(MutexGuard<'static, Vec<String>>);

impl ActiveRuntimeVersionsGuard {
    pub fn versions(&self) -> Vec<String> {
        let mut versions = self.0.clone();
        versions.sort();
        versions.dedup();
        versions
    }
}

/// Locks the active pre-start pass runtime versions until the returned guard is dropped.
pub fn lock_active_runtime_versions() -> ActiveRuntimeVersionsGuard {
    ActiveRuntimeVersionsGuard(ACTIVE_VERSIONS.lock().unwrap_or_else(|e| e.into_inner()))
}

/// Kiln runtime versions currently in use by a running pre-start pass (sorted and deduplicated).
pub fn active_runtime_versions() -> Vec<String> {
    lock_active_runtime_versions().versions()
}

// ---------------------------------------------------------------- progress & record types

/// Live per-mod progress emitted by `kiln-prepass.exe` (`native/plugins/shroudforge/src/pass_progress.h`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProgressEvent {
    #[serde(default)]
    pub stage: String,
    #[serde(default)]
    pub mod_id: String,
    #[serde(default)]
    pub mod_name: String,
    #[serde(default)]
    pub current: u32,
    #[serde(default)]
    pub total: u32,
}

/// Parses one stdout line from `kiln-prepass.exe` when it is a progress update.
pub fn parse_progress_line(line: &str) -> Option<ProgressEvent> {
    let v: serde_json::Value = serde_json::from_str(line.trim()).ok()?;
    if v.get("type")?.as_str()? != "progress" {
        return None;
    }
    serde_json::from_value(v).ok()
}

/// Final stdout summary line emitted by `kiln-prepass.exe`.
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
struct HelperResult {
    #[serde(default)]
    status: String,
    #[serde(default)]
    applied: bool,
    #[serde(default)]
    took_ms: f64,
    #[serde(default)]
    mods: i64,
    #[serde(default)]
    reason: String,
}

fn parse_result_line(line: &str) -> Option<HelperResult> {
    let v: serde_json::Value = serde_json::from_str(line.trim()).ok()?;
    if v.get("type")?.as_str()? != "result" {
        return None;
    }
    serde_json::from_value(v).ok()
}

/// On-disk record in `<game>/kiln/state/prepass.json` (shared schema with `prepass_guard.h`).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PrepassRecord {
    pub format: u32,
    pub status: String,
    #[serde(default)]
    pub pid: u32,
    #[serde(default)]
    pub create_time: u64,
    #[serde(default)]
    pub started_at: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub completed_at: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub took_ms: Option<f64>,
    #[serde(default)]
    pub target: String,
    #[serde(default)]
    pub side: String,
    #[serde(default)]
    pub host: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kiln_version: Option<String>,
    #[serde(default)]
    pub applied: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub assets_completed_at: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mods: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(default)]
    pub repaired: bool,
}

pub fn read_record(game_dir: &Path) -> Option<PrepassRecord> {
    crate::util::read_json::<PrepassRecord>(&game_dir.join(STATE_REL))
        .ok()
        .flatten()
        .filter(|r| r.format == 1)
}

/// Writes `<game>/kiln/state/prepass.stop` atomically so any running `kiln-prepass.exe` exits cooperatively.
pub fn request_stop(game_dir: &Path) {
    let stop = game_dir.join(STOP_REL);
    let _ = crate::util::write_atomic(&stop, b"stop\n");
}

// ---------------------------------------------------------------- interrupted stage recovery (Rust side)

fn valid_asset_name(stem: &str, name: &str) -> bool {
    name == format!("{stem}.kfc")
        || name == format!("{stem}.kfc_resources")
        || name
            .strip_prefix(&format!("{stem}_"))
            .and_then(|s| s.strip_suffix(".dat"))
            .is_some_and(|d| !d.is_empty() && d.bytes().all(|b| b.is_ascii_digit()))
}

fn is_plain_file(path: &Path) -> bool {
    std::fs::symlink_metadata(path).is_ok_and(|m| m.is_file() && !m.file_type().is_symlink() && !crate::hash::is_reparse_point(&m))
}

fn is_plain_dir(path: &Path) -> bool {
    std::fs::symlink_metadata(path).is_ok_and(|m| m.is_dir() && !m.file_type().is_symlink() && !crate::hash::is_reparse_point(&m))
}

/// Mirrors `shroudforge_game_assets::transaction::recover` + cleans `.bak.partial` copies after a hard kill.
/// Returns `Ok(true)` if anything was repaired or cleaned.
pub fn recover_stage(game_dir: &Path, stem: &str) -> std::io::Result<bool> {
    let mut repaired = false;
    let stage = game_dir.join(format!(".{stem}.shroudforge-stage"));
    if let Ok(meta) = std::fs::symlink_metadata(&stage) {
        if !meta.is_dir() || meta.file_type().is_symlink() || crate::hash::is_reparse_point(&meta) {
            return Err(std::io::Error::other("unsafe ShroudForge stage path"));
        }
        let pending = stage.join("pending.json");
        if std::fs::symlink_metadata(&pending).is_ok() {
            if !is_plain_file(&pending) {
                return Err(std::io::Error::other("unsafe ShroudForge pending.json"));
            }
            let bytes = std::fs::read(&pending)?;
            let records: Vec<(String, bool)> =
                serde_json::from_slice(&bytes).map_err(|_| std::io::Error::other("invalid pending.json"))?;
            let mut seen = HashSet::new();
            if records.len() > 16384
                || records.iter().any(|(n, _)| !valid_asset_name(stem, n) || !seen.insert(n.as_str()))
            {
                return Err(std::io::Error::other("unsafe asset name in pending.json"));
            }
            for (name, existed) in &records {
                let target = game_dir.join(name);
                if std::fs::symlink_metadata(&target).is_ok() && !is_plain_file(&target) {
                    return Err(std::io::Error::other(format!("unsafe live asset {name}")));
                }
                if *existed && !is_plain_file(&stage.join(format!("{name}.rollback"))) {
                    return Err(std::io::Error::other(format!("missing rollback copy for {name}")));
                }
            }
            for (name, existed) in &records {
                let target = game_dir.join(name);
                if *existed {
                    let restore = stage.join(format!("{name}.restore"));
                    std::fs::copy(stage.join(format!("{name}.rollback")), &restore)?;
                    std::fs::OpenOptions::new().write(true).open(&restore)?.sync_all()?;
                    std::fs::rename(&restore, &target)?;
                } else if target.exists() {
                    std::fs::remove_file(&target)?;
                }
            }
            std::fs::rename(&pending, stage.join("completed.json"))?;
            repaired = true;
        }
        // Remove plain files in stage and remove dir (move aside if removal fails).
        let mut files = Vec::new();
        let mut plain_only = true;
        for entry in std::fs::read_dir(&stage)? {
            let entry = entry?;
            if !is_plain_file(&entry.path()) {
                plain_only = false;
                break;
            }
            files.push(entry.path());
        }
        if plain_only {
            for f in files {
                let _ = std::fs::remove_file(f);
            }
            if std::fs::remove_dir(&stage).is_err() {
                for n in 1..=64u32 {
                    let aside = game_dir.join(format!(".{stem}.shroudforge-stage.stale-{n}"));
                    if std::fs::symlink_metadata(&aside).is_err() && std::fs::rename(&stage, &aside).is_ok() {
                        break;
                    }
                }
            }
            repaired = true;
        }
    }
    for ext in [".kfc.bak.partial", ".kfc_resources.bak.partial"] {
        let p = game_dir.join(format!("{stem}{ext}"));
        if is_plain_file(&p) && std::fs::remove_file(&p).is_ok() {
            repaired = true;
        }
    }
    Ok(repaired)
}

// ---------------------------------------------------------------- planning & fingerprinting

/// Ready-to-run pre-start pass plan.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Due {
    pub exe: PathBuf,
    pub runtime_dir: PathBuf,
    pub side: &'static str,
    pub stem: &'static str,
    pub kiln_version: String,
    pub sf_fingerprint: u64,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Plan {
    Due(Due),
    Skip(String),
}

pub fn side_and_stem(kind: GameKind) -> (&'static str, &'static str) {
    match kind {
        GameKind::Client => ("client", "enshrouded"),
        GameKind::Server => ("server", "enshrouded_server"),
    }
}

/// Bytes of free space required on `game_dir`'s volume before running a pre-start pass.
/// Accounts for staged output + rollback copy (+ baseline backup pair when `.bak` does not exist yet) + headroom.
pub fn required_free_bytes(game_dir: &Path, stem: &str) -> u64 {
    let len = |name: String| std::fs::metadata(game_dir.join(name)).map(|m| m.len()).unwrap_or(0);
    let pair = len(format!("{stem}.kfc")).saturating_add(len(format!("{stem}.kfc_resources")));
    if pair == 0 {
        return 0;
    }
    let has_bak =
        game_dir.join(format!("{stem}.kfc.bak")).is_file() && game_dir.join(format!("{stem}.kfc_resources.bak")).is_file();
    let mult = if has_bak { 3 } else { 4 };
    pair.saturating_mul(mult).saturating_add(FREE_SPACE_HEADROOM)
}

#[cfg(unix)]
fn available_disk_bytes(dir: &Path) -> Option<u64> {
    use std::os::unix::ffi::OsStrExt;
    let c = std::ffi::CString::new(dir.as_os_str().as_bytes()).ok()?;
    let mut st: libc::statvfs = unsafe { std::mem::zeroed() };
    // SAFETY: NUL-terminated path and zeroed statvfs struct.
    if unsafe { libc::statvfs(c.as_ptr(), &mut st) } != 0 {
        return None;
    }
    let unit = if st.f_frsize > 0 { st.f_frsize as u64 } else { st.f_bsize as u64 };
    Some((st.f_bavail as u64).saturating_mul(unit.max(1)))
}

#[cfg(windows)]
fn available_disk_bytes(dir: &Path) -> Option<u64> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::GetDiskFreeSpaceExW;
    let wide: Vec<u16> = dir.as_os_str().encode_wide().chain(Some(0)).collect();
    let (mut free, mut total, mut all) = (0u64, 0u64, 0u64);
    // SAFETY: NUL-terminated UTF-16 path and valid output pointers.
    if unsafe { GetDiskFreeSpaceExW(wide.as_ptr(), &mut free, &mut total, &mut all) } == 0 {
        return None;
    }
    Some(free)
}

/// Checks whether a pre-start ShroudForge pass is eligible and due for `install`. Reads only; starts no process.
pub fn plan(install: &GameInstall) -> Plan {
    plan_with_free_space(install, available_disk_bytes(&install.path))
}

/// Like [`plan`], with an explicit free-space reading (for deterministic low-disk testing).
pub fn plan_with_free_space(install: &GameInstall, free_bytes: Option<u64>) -> Plan {
    let (side, stem) = side_and_stem(install.kind);
    let game_dir = &install.path;
    if matches!(install.source.as_str(), "rented" | "remote" | "control") {
        return Plan::Skip("pre-start pass only runs for local game folders".into());
    }
    if !is_plain_dir(game_dir) && !game_dir.is_dir() {
        return Plan::Skip("game folder is missing".into());
    }
    if !game_dir.join(format!("{stem}.exe")).is_file() {
        return Plan::Skip(format!("missing {stem}.exe in game folder"));
    }
    // Never run over a pending play-once start.
    if game_dir.join(crate::paths::game::PLAY_ONCE).exists() {
        return Plan::Skip("play-once start is pending".into());
    }
    // Check Kiln install receipt (Condition 3: binds the Kiln version we run from and verifies helper + runtime DLL).
    let receipt = match crate::install::read_receipt(game_dir) {
        Ok(Some(r)) => r,
        Ok(None) => return Plan::Skip("Kiln is not installed in this game folder".into()),
        Err(_) => return Plan::Skip("Kiln install receipt cannot be read".into()),
    };
    if !is_plain_dir(&game_dir.join("kiln"))
        || !is_plain_dir(&game_dir.join("kiln/plugins"))
        || !is_plain_dir(&game_dir.join("kiln/plugins/shroudforge"))
    {
        return Plan::Skip("kiln/plugins/shroudforge is missing or not a plain folder".into());
    }
    let helper = game_dir.join(HELPER_REL);
    let runtime_dll = game_dir.join(RUNTIME_REL);
    if !is_plain_file(&helper) || !is_plain_file(&runtime_dll) {
        return Plan::Skip("bundled ShroudForge prepass helper or runtime DLL is not installed".into());
    }
    // Require BOTH kiln-prepass.exe and shroudforge-runtime.dll in receipt.files with matching SHA-256 on disk.
    for (rel, path, label) in [
        (HELPER_REL, &helper, "kiln-prepass.exe"),
        (RUNTIME_REL, &runtime_dll, "shroudforge-runtime.dll"),
    ] {
        let Some(rf) = receipt.files.iter().find(|f| f.path == rel) else {
            return Plan::Skip(format!("{label} is not listed in the install receipt"));
        };
        match crate::util::sha256(path) {
            Ok(actual) if actual.eq_ignore_ascii_case(&rf.sha256) => {}
            Ok(_) => return Plan::Skip(format!("{label} does not match the install receipt")),
            Err(_) => return Plan::Skip(format!("{label} could not be hashed")),
        }
    }
    // Respect kiln.json settings (plugins, shroudforge.backend, useInstalled).
    if let Some(why) = kiln_json_skips_hosted_sf(game_dir) {
        return Plan::Skip(why);
    }
    // On Windows installs, a standalone ShroudForge dbghelp.dll self-hosts instead of Kiln's bundled runtime.
    if install.platform == Platform::Windows
        && crate::pe::classify_proxy(&game_dir.join("dbghelp.dll"))
            .is_ok_and(|c| c.kind == crate::pe::ProxyKind::ShroudForge)
    {
        return Plan::Skip("standalone ShroudForge dbghelp.dll is present".into());
    }
    // Profile / legacy hosting decision + whether any startup asset mod (or prior pass) exists.
    if let Some(why) = profile_skips_prepass(game_dir, install.kind == GameKind::Server) {
        return Plan::Skip(why);
    }
    // Check free disk space before staging multi-hundred-megabyte archive copies.
    let need = required_free_bytes(game_dir, stem);
    if let Some(free) = free_bytes
        && need > 0
        && free < need
    {
        return Plan::Skip(format!(
            "not enough free disk space for pre-start pass ({} MiB free, need {} MiB)",
            free / (1024 * 1024),
            need.div_ceil(1024 * 1024)
        ));
    }
    let sf_fp = sf_fingerprint(install);
    Plan::Due(Due {
        exe: helper,
        runtime_dir: game_dir.join("kiln/plugins/shroudforge"),
        side,
        stem,
        kiln_version: receipt.runtime.version,
        sf_fingerprint: sf_fp,
    })
}

fn kiln_json_skips_hosted_sf(game_dir: &Path) -> Option<String> {
    let path = game_dir.join("kiln/kiln.json");
    let Ok(text) = std::fs::read_to_string(&path) else {
        return None;
    };
    let Ok(val) = crate::jsonc::parse(&text) else {
        return None;
    };
    if val.get("plugins").and_then(|v| v.as_bool()) == Some(false) {
        return Some("kiln.json has plugins disabled".into());
    }
    if let Some(sf) = val.get("shroudforge").and_then(|v| v.as_object()) {
        if let Some(backend) = sf.get("backend") {
            match backend.as_str() {
                Some("hosted") => return None,
                Some("installed") => return Some("kiln.json selects installed ShroudForge".into()),
                Some("kiln") => return Some("kiln.json selects Kiln's interpreter".into()),
                _ => return Some("kiln.json has an unrecognized shroudforge.backend".into()),
            }
        }
        if sf.get("useInstalled").and_then(|v| v.as_bool()) == Some(true) {
            return Some("kiln.json selects installed ShroudForge".into());
        }
    }
    None
}

fn has_previous_sf_apply(game_dir: &Path) -> bool {
    let state_dir = crate::sf_paths::sf_directory(game_dir, "state", "shroudforge")
        .unwrap_or_else(|| game_dir.join("shroudforge"));
    let state = state_dir.join("state.json");
    let Ok(bytes) = std::fs::read(state) else { return false };
    let Ok(doc) = serde_json::from_slice::<serde_json::Value>(&bytes) else { return false };
    matches!(doc.pointer("/assets/status").and_then(|v| v.as_str()), Some("applied" | "preparing" | "failed"))
}

fn has_enabled_startup_mod(game_dir: &Path, server: bool) -> bool {
    let mods = crate::shroudforge::mods_dir(game_dir);
    let Ok(entries) = std::fs::read_dir(&mods) else { return false };
    for entry in entries.flatten() {
        let dir = entry.path();
        if !dir.is_dir() {
            continue;
        }
        let Ok(mod_bytes) = std::fs::read(dir.join("mod.json")) else { continue };
        let Ok(mod_doc) = serde_json::from_slice::<serde_json::Value>(&mod_bytes) else { continue };
        let has_patch = mod_doc
            .get("capabilities")
            .and_then(|c| c.as_array())
            .is_some_and(|arr| arr.iter().any(|x| x.as_str() == Some("patch")));
        if !has_patch {
            continue;
        }
        let Ok(ext_bytes) = std::fs::read(dir.join("extended.mod.json")) else { continue };
        let Ok(ext_doc) = serde_json::from_slice::<serde_json::Value>(&ext_bytes) else { continue };
        if ext_doc.get("enabled").and_then(|v| v.as_bool()) != Some(true) {
            continue;
        }
        let is_eml = ext_doc.get("launcher").and_then(|v| v.as_str()) == Some("EML");
        let target_ok = match ext_doc.get("targets").and_then(|t| t.as_array()) {
            None => !server || is_eml,
            Some(targets) => {
                let want_client = targets.iter().any(|t| t.as_str() == Some("client"));
                let want_server = targets.iter().any(|t| t.as_str() == Some("server"));
                if server { want_server } else { want_client || !want_server }
            }
        };
        if target_ok {
            return true;
        }
    }
    false
}

fn profile_skips_prepass(game_dir: &Path, server: bool) -> Option<String> {
    let profile_path = game_dir.join(crate::paths::game::PROFILE);
    let profile_wants_sf = if profile_path.exists() {
        let Ok(bytes) = std::fs::read(&profile_path) else {
            return Some("profile.json could not be read".into());
        };
        let Ok(doc) = serde_json::from_slice::<serde_json::Value>(&bytes) else {
            return Some("profile.json is invalid".into());
        };
        let has_eml_rt = doc
            .get("emlRuntime")
            .and_then(|v| v.as_array())
            .is_some_and(|a| a.iter().any(|x| x.is_string()));
        let has_sf_mod = doc
            .pointer("/mods/shroudforge")
            .and_then(|v| v.as_array())
            .is_some_and(|a| a.iter().any(|e| e.is_object() && e.get("enabled").and_then(|b| b.as_bool()).unwrap_or(true)));
        let dropins_on = match doc.get("dropins") {
            Some(serde_json::Value::Bool(b)) => *b,
            Some(serde_json::Value::Array(a)) => a.iter().any(|x| x.as_str() == Some("shroudforge")),
            _ => false,
        };
        has_eml_rt || has_sf_mod || (dropins_on && (has_enabled_startup_mod(game_dir, server) || has_previous_sf_apply(game_dir)))
    } else {
        has_enabled_startup_mod(game_dir, server) || has_previous_sf_apply(game_dir)
    };
    if !profile_wants_sf {
        return Some("active profile does not use ShroudForge".into());
    }
    if !has_enabled_startup_mod(game_dir, server) && !has_previous_sf_apply(game_dir) {
        return Some("no enabled ShroudForge startup asset mod and no previous pass".into());
    }
    None
}

/// Fast stat-only fingerprint of ShroudForge pass inputs, folded into `cook_ahead::fingerprint`.
pub fn fingerprint_into(install: &GameInstall, h: &mut impl Hasher) {
    let (_, stem) = side_and_stem(install.kind);
    let game_dir = &install.path;
    let mut stat_file = |p: &Path| {
        let m = std::fs::metadata(p).ok();
        (m.as_ref().map(std::fs::Metadata::len), m.and_then(|m| m.modified().ok())).hash(h);
    };
    stat_file(&game_dir.join(format!("{stem}.exe")));
    stat_file(&game_dir.join(format!("{stem}.kfc")));
    stat_file(&game_dir.join(format!("{stem}.kfc_resources")));
    stat_file(&game_dir.join(format!("{stem}.kfc.bak")));
    stat_file(&game_dir.join(format!("{stem}.kfc_resources.bak")));
    stat_file(&game_dir.join(crate::paths::game::PROFILE));
    stat_file(&game_dir.join("kiln/kiln.json"));
    stat_file(&game_dir.join(crate::paths::game::PLAY_ONCE));
    stat_file(&game_dir.join("kiln/plugins/shroudforge/version.json"));
    stat_file(&game_dir.join("shroudforge/config/modloader-config.json"));
    let state_dir = crate::sf_paths::sf_directory(game_dir, "state", "shroudforge")
        .unwrap_or_else(|| game_dir.join("shroudforge"));
    stat_file(&state_dir.join("state.json"));
    stat_file(&game_dir.join(format!("{stem}.kfc.prepared.json")));
    let mods_dir = crate::shroudforge::mods_dir(game_dir);
    stat_sf_mods(&mods_dir, 0, h);
}

fn sf_fingerprint(install: &GameInstall) -> u64 {
    let mut h = std::collections::hash_map::DefaultHasher::new();
    fingerprint_into(install, &mut h);
    h.finish()
}

fn stat_sf_mods(at: &Path, depth: u32, h: &mut impl Hasher) {
    let Ok(m) = std::fs::metadata(at) else { return };
    if !m.is_dir() {
        // Ignore dot files and *.log (same exclusion as ShroudForge's calculate_preparation_fingerprint.rs).
        let name = at.file_name().and_then(|n| n.to_str()).unwrap_or_default();
        if name.starts_with('.') || at.extension().is_some_and(|e| e.eq_ignore_ascii_case("log")) {
            return;
        }
        at.hash(h);
        (m.len(), m.modified().ok()).hash(h);
        return;
    }
    if depth >= 16 {
        return;
    }
    let mut entries: Vec<_> = std::fs::read_dir(at)
        .into_iter()
        .flatten()
        .flatten()
        .filter(|e| !e.file_name().to_string_lossy().starts_with('.'))
        .map(|e| e.path())
        .collect();
    entries.sort();
    for e in entries {
        stat_sf_mods(&e, depth + 1, h);
    }
}

// ---------------------------------------------------------------- cross-platform command builder (Windows + Linux/Proton)

/// Resolved OS command to execute `kiln-prepass.exe` (directly on Windows, or under Proton/Wine on Linux).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PrepassCmd {
    pub program: PathBuf,
    pub args: Vec<OsString>,
    pub env: Vec<(String, String)>,
    pub env_remove: Vec<String>,
    pub cwd: PathBuf,
    pub platform: &'static str,
}

/// Builds the OS command to run `due` for `install` on the current platform (or with explicit `host_windows` /
/// Linux host & Steam roots for deterministic testing of both Windows and Linux/Proton!).
pub fn resolve_command(dirs: &DataDirs, install: &GameInstall, due: &Due) -> std::result::Result<PrepassCmd, String> {
    let roots = if cfg!(windows) { Vec::new() } else { crate::steam::roots().unwrap_or_default() };
    resolve_command_on(cfg!(windows), dirs, install, due, &roots, &crate::direct::Host::current())
}

pub fn resolve_command_on(
    host_windows: bool,
    dirs: &DataDirs,
    install: &GameInstall,
    due: &Due,
    roots: &[crate::steam::SteamRoot],
    host: &crate::direct::Host,
) -> std::result::Result<PrepassCmd, String> {
    if host_windows {
        let mut args = vec![
            OsString::from("--game"),
            install.path.as_os_str().to_os_string(),
            OsString::from("--side"),
            OsString::from(due.side),
        ];
        if !due.kiln_version.is_empty() {
            args.push(OsString::from("--kiln-version"));
            args.push(OsString::from(&due.kiln_version));
        }
        return Ok(PrepassCmd {
            program: due.exe.clone(),
            args,
            env: Vec::new(),
            env_remove: Vec::new(),
            cwd: due.runtime_dir.clone(),
            platform: "windows",
        });
    }

    // Linux: MUST run inside Proton or Wine (never native Linux) so file timestamps match Wine's 100-ns granularity.
    if install.platform == Platform::Windows {
        return Err("cannot run a Windows install's prepass on a non-Windows host".into());
    }
    let game_z = crate::winpath::unix_to_z(&install.path)
        .map_err(|e| format!("cannot map game folder to Z: for Proton/Wine: {}", e.message))?;
    let exe_z = crate::winpath::unix_to_z(&due.exe)
        .map_err(|e| format!("cannot map kiln-prepass.exe to Z: for Proton/Wine: {}", e.message))?;

    let mut env_remove = vec![
        "DISPLAY".to_owned(),
        "WAYLAND_DISPLAY".to_owned(),
        "WAYLAND_SOCKET".to_owned(),
        "WINESERVER".to_owned(),
        "WINELOADER".to_owned(),
        "WINEDLLPATH".to_owned(),
        "WINEARCH".to_owned(),
        "STEAM_COMPAT_DATA_PATH".to_owned(),
        "STEAM_COMPAT_CLIENT_INSTALL_PATH".to_owned(),
    ];
    let mut env = vec![
        ("WINEDEBUG".to_owned(), "-all".to_owned()),
        ("WINEDLLOVERRIDES".to_owned(), "winedbg.exe=d;mshtml=".to_owned()),
    ];

    // Pick Proton/Wine runner matching the install's own runner/prefix.
    let settings = crate::direct::settings(dirs, install);
    let runners = crate::direct::runners(roots, host);
    let runner = if let Some(custom) = settings.runner.as_deref() {
        crate::direct::runner_at(custom).ok()
    } else if install.platform == Platform::Proton {
        // Prefer GE-Proton / Proton's bundled wine binary directly (fast, headless, no steam pressure-vessel wait).
        runners
            .iter()
            .find(|r| r.kind == crate::direct::RunnerKind::Proton && r.path.join("files/bin/wine").is_file())
            .or_else(|| runners.iter().find(|r| r.kind == crate::direct::RunnerKind::Wine))
            .cloned()
    } else {
        runners
            .iter()
            .find(|r| r.kind == crate::direct::RunnerKind::Wine)
            .or_else(|| runners.iter().find(|r| r.kind == crate::direct::RunnerKind::Proton && r.path.join("files/bin/wine").is_file()))
            .cloned()
    };

    let Some(runner) = runner else {
        return Err("no Proton or Wine runner found for pre-start pass on Linux".into());
    };

    let (wine_bin, platform_label) = match runner.kind {
        crate::direct::RunnerKind::Proton => {
            let bin = runner.path.join("files/bin/wine");
            if !crate::util::is_executable(&bin) {
                return Err(format!("Proton build {} has no executable files/bin/wine", runner.path.display()));
            }
            (bin, "proton")
        }
        crate::direct::RunnerKind::Wine => (runner.path.clone(), "wine"),
        crate::direct::RunnerKind::Umu => {
            if let Some(p) = runner.proton.as_ref().map(|p| p.join("files/bin/wine")).filter(|p| crate::util::is_executable(p)) {
                (p, "proton")
            } else {
                return Err("umu-run has no local Proton wine binary for headless prepass".into());
            }
        }
    };

    // Prefix: the install's own Wine/Proton prefix (e.g., Steam compatdata/1203620/pfx or direct prefix).
    let prefix = install
        .prefix
        .clone()
        .or(settings.prefix.clone())
        .or_else(|| {
            let own = crate::direct::own_prefix(
                &crate::paths::DataEnv {
                    windows: false,
                    home: host.home.clone().map(Into::into),
                    xdg_data_home: host.xdg_data_home.clone().map(Into::into),
                    ..Default::default()
                },
                &install.id,
            )?;
            Some(own.join("pfx"))
        });
    if let Some(pfx) = prefix {
        let pfx = if pfx.join("pfx").is_dir() { pfx.join("pfx") } else { pfx };
        env.push(("WINEPREFIX".to_owned(), pfx.to_string_lossy().into_owned()));
        env_remove.retain(|k| k != "WINEPREFIX");
    }

    let mut args = vec![
        OsString::from(exe_z),
        OsString::from("--game"),
        OsString::from(game_z),
        OsString::from("--side"),
        OsString::from(due.side),
    ];
    if !due.kiln_version.is_empty() {
        args.push(OsString::from("--kiln-version"));
        args.push(OsString::from(&due.kiln_version));
    }

    Ok(PrepassCmd {
        program: wine_bin,
        args,
        env,
        env_remove,
        cwd: due.runtime_dir.clone(),
        platform: platform_label,
    })
}

// ---------------------------------------------------------------- execution & cook_ahead integration

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Outcome {
    Applied { took_ms: u64, mods: Option<usize> },
    AlreadyApplied,
    Skipped(String),
    Busy,
    Canceled,
    Failed(String),
}

/// Runs the pre-start ShroudForge pass for `install` using the OS command resolved by [`resolve_command`].
pub fn run(
    dirs: &DataDirs,
    install: &GameInstall,
    low_priority: bool,
    on_progress: &mut dyn FnMut(&ProgressEvent),
    should_stop: &dyn Fn() -> bool,
) -> Outcome {
    let due = match plan(install) {
        Plan::Due(due) => due,
        Plan::Skip(why) => return Outcome::Skipped(why),
    };
    let cmd = match resolve_command(dirs, install, &due) {
        Ok(cmd) => cmd,
        Err(why) => return Outcome::Skipped(why),
    };
    run_command(install, &due, &cmd, low_priority, MAX_DURATION, on_progress, should_stop)
}

/// Executes a prepared [`PrepassCmd`] with [`RuntimeHold`], low priority, streaming progress, cooperative stop,
/// forced process-tree cleanup, and interrupted-stage recovery.
pub fn run_command(
    install: &GameInstall,
    due: &Due,
    spec: &PrepassCmd,
    low_priority: bool,
    limit: Duration,
    on_progress: &mut dyn FnMut(&ProgressEvent),
    should_stop: &dyn Fn() -> bool,
) -> Outcome {
    if should_stop() {
        return Outcome::Canceled;
    }
    // Condition 3: hold this Kiln version in use for the entire helper run.
    let _hold = RuntimeHold::new(&due.kiln_version);

    let mut cmd = crate::hostenv::command(&spec.program);
    for k in &spec.env_remove {
        cmd.env_remove(k);
    }
    for (k, v) in &spec.env {
        cmd.env(k, v);
    }
    cmd.args(&spec.args)
        .current_dir(&spec.cwd)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());

    let mut tree = ChildTree::configure(&mut cmd, low_priority);
    let mut child = match cmd.spawn() {
        Ok(c) => c,
        Err(e) => return Outcome::Failed(format!("could not start {}: {e}", spec.program.display())),
    };
    if let Err(e) = tree.started(&mut child) {
        return Outcome::Failed(format!("could not configure prepass child job: {e}"));
    }

    // RAII guard declared AFTER `_hold` so on any panic unwind inside callbacks the child tree is killed and
    // interrupted stage files are repaired BEFORE `RuntimeHold` drops and clears `active_runtime_versions()`.
    struct ChildGuard<'a> {
        tree: ChildTree,
        child: Child,
        game_dir: &'a Path,
        stem: &'a str,
        finished: bool,
    }
    impl Drop for ChildGuard<'_> {
        fn drop(&mut self) {
            if !self.finished {
                self.tree.kill(&mut self.child);
                let _ = std::fs::remove_file(self.game_dir.join(STOP_REL));
                let _ = recover_stage(self.game_dir, self.stem);
            }
        }
    }
    let mut guard = ChildGuard {
        tree,
        child,
        game_dir: &install.path,
        stem: due.stem,
        finished: false,
    };

    let stdout_rx = guard.child.stdout.take().map(spawn_line_reader);
    let stderr_rx = guard.child.stderr.take().map(spawn_text_reader);

    let start = Instant::now();
    let mut result_line: Option<HelperResult> = None;
    let mut stopping_since: Option<Instant> = None;
    let mut timed_out = false;

    let drain_stdout = |rx: &Option<Receiver<String>>,
                        on_progress: &mut dyn FnMut(&ProgressEvent),
                        result_line: &mut Option<HelperResult>| {
        if let Some(rx) = rx {
            while let Ok(line) = rx.try_recv() {
                if let Some(ev) = parse_progress_line(&line) {
                    on_progress(&ev);
                } else if let Some(res) = parse_result_line(&line) {
                    *result_line = Some(res);
                }
            }
        }
    };

    let exit_status = loop {
        drain_stdout(&stdout_rx, on_progress, &mut result_line);
        match guard.child.try_wait() {
            Ok(Some(st)) => break Some(st),
            Ok(None) => {}
            Err(_) => {
                guard.tree.kill(&mut guard.child);
                break None;
            }
        }
        if stopping_since.is_none() {
            if should_stop() {
                request_stop(&install.path);
                stopping_since = Some(Instant::now());
            } else if start.elapsed() >= limit {
                timed_out = true;
                request_stop(&install.path);
                stopping_since = Some(Instant::now());
            }
        } else if stopping_since.is_some_and(|s| s.elapsed() >= COOP_STOP_WAIT) {
            guard.tree.kill(&mut guard.child);
            break None;
        }
        std::thread::sleep(POLL_STEP);
    };
    guard.finished = true;

    // Collect remaining stdout lines briefly (bounded so a lingering pipe can never stall).
    if let Some(rx) = &stdout_rx {
        let until = Instant::now() + Duration::from_millis(500);
        loop {
            let left = until.saturating_duration_since(Instant::now());
            if left.is_zero() {
                break;
            }
            match rx.recv_timeout(left) {
                Ok(line) => {
                    if let Some(ev) = parse_progress_line(&line) {
                        on_progress(&ev);
                    } else if let Some(res) = parse_result_line(&line) {
                        result_line = Some(res);
                    }
                }
                Err(RecvTimeoutError::Timeout | RecvTimeoutError::Disconnected) => break,
            }
        }
    }

    if stopping_since.is_some() {
        let _ = std::fs::remove_file(install.path.join(STOP_REL));
        let _ = recover_stage(&install.path, due.stem);
        // If we stopped it and it exited cleanly as done before observing stop, treat as done; otherwise Canceled/Failed.
        if let Some(ref res) = result_line
            && !timed_out
            && res.status == "done"
        {
            return Outcome::Applied {
                took_ms: res.took_ms.max(0.0) as u64,
                mods: (res.mods >= 0).then_some(res.mods as usize),
            };
        }
        return if timed_out {
            Outcome::Failed(format!("pre-start ShroudForge pass exceeded {} s limit", limit.as_secs()))
        } else {
            Outcome::Canceled
        };
    }

    let code = exit_status.and_then(|s| s.code()).unwrap_or(1);
    if let Some(res) = result_line {
        return match res.status.as_str() {
            "done" if res.applied => Outcome::Applied {
                took_ms: res.took_ms.max(0.0) as u64,
                mods: (res.mods >= 0).then_some(res.mods as usize),
            },
            "already-applied" | "done" => Outcome::AlreadyApplied,
            "skipped" => Outcome::Skipped(res.reason),
            "busy" => Outcome::Busy,
            "stopped" => Outcome::Canceled,
            _ => Outcome::Failed(if res.reason.is_empty() {
                format!("kiln-prepass failed (exit {code})")
            } else {
                res.reason
            }),
        };
    }

    match code {
        EXIT_OK => Outcome::AlreadyApplied,
        EXIT_BUSY => Outcome::Busy,
        EXIT_CANCELED => Outcome::Canceled,
        _ => {
            let err = stderr_rx
                .and_then(|rx| rx.recv_timeout(Duration::from_millis(250)).ok())
                .unwrap_or_default();
            let err = err.trim();
            Outcome::Failed(if err.is_empty() {
                format!("kiln-prepass exited with code {code}")
            } else {
                format!("kiln-prepass exited with code {code}: {err}")
            })
        }
    }
}

/// Result of running the pre-start ShroudForge pass after `cook_ahead` finishes all due mod cooks.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum AfterCooks {
    /// Nothing due or already settled for this ShroudForge input fingerprint.
    NotDue,
    /// Pass applied, already applied, or cleanly skipped: remember `sf_fingerprint` as settled.
    Settled(u64),
    /// Pass failed softly: remember `sf_fingerprint` as failed for this build until inputs change.
    Failed(u64),
    /// Game or peer server started running in the folder.
    Running,
    /// Interrupted by `give_way` or another writer holding locks.
    Asked,
    /// Canceled by user/launcher shutdown.
    Canceled,
}

fn any_game_running_in_folder(install: &GameInstall) -> bool {
    let mut finder = crate::proc::Finder::default();
    finder.find(&install.path, crate::game::CLIENT_EXE).map_or_else(|e| crate::proc::table_unavailable(&e), |p| p.is_some())
        || finder.find(&install.path, crate::game::SERVER_EXE).map_or_else(|e| crate::proc::table_unavailable(&e), |p| p.is_some())
}

/// Runs the pre-start ShroudForge pass for `cook_ahead` once all due mod cooks finish.
/// Keeps `cook_ahead.rs`'s hook tiny so sibling lanes editing `cook_ahead.rs` stay low-conflict.
#[allow(clippy::too_many_arguments)]
pub fn run_after_cooks(
    dirs: &DataDirs,
    install: &GameInstall,
    here: &crate::give_way::Background,
    low_priority: bool,
    settled_sf_fp: Option<u64>,
    failed_sf_fp: &dyn Fn(u64) -> bool,
    asked_to_end: &dyn Fn() -> bool,
    game_runs: &dyn Fn() -> crate::Result<bool>,
    on_progress: &mut dyn FnMut(&ProgressEvent),
) -> AfterCooks {
    let Plan::Due(due) = plan(install) else { return AfterCooks::NotDue };
    if settled_sf_fp == Some(due.sf_fingerprint) || failed_sf_fp(due.sf_fingerprint) {
        return AfterCooks::NotDue;
    }
    if any_game_running_in_folder(install) {
        return AfterCooks::Running;
    }
    let looked = std::cell::Cell::new(Instant::now());
    let started = std::cell::Cell::new(false);
    let (wanted, asked_at) = (std::cell::Cell::new(false), std::cell::Cell::new(None::<Instant>));
    let halt = || {
        if !wanted.get() && asked_at.get().is_none_or(|t| t.elapsed() >= Duration::from_millis(50)) {
            asked_at.set(Some(Instant::now()));
            wanted.set(here.wanted());
        }
        if wanted.get() || asked_to_end() {
            return true;
        }
        if !started.get() && looked.get().elapsed() >= Duration::from_secs(1) {
            looked.set(Instant::now());
            started.set(game_runs().unwrap_or_else(|e| crate::proc::table_unavailable(&e)) || any_game_running_in_folder(install));
        }
        started.get()
    };
    let outcome = run(dirs, install, low_priority, on_progress, &halt);
    match outcome {
        Outcome::Applied { .. } | Outcome::AlreadyApplied | Outcome::Skipped(_) => {
            // Re-compute sf_fingerprint after apply so a subsequent unrelated Kiln mod cook sees the post-pass state
            // as settled and does not respawn kiln-prepass.exe or Wine/Proton.
            AfterCooks::Settled(sf_fingerprint(install))
        }
        Outcome::Busy => {
            if started.get() || any_game_running_in_folder(install) {
                AfterCooks::Running
            } else {
                AfterCooks::Asked
            }
        }
        Outcome::Canceled => {
            if asked_to_end() {
                AfterCooks::Canceled
            } else if started.get() || any_game_running_in_folder(install) {
                AfterCooks::Running
            } else {
                AfterCooks::Asked
            }
        }
        Outcome::Failed(_) => AfterCooks::Failed(due.sf_fingerprint),
    }
}

fn spawn_line_reader(stream: impl std::io::Read + Send + 'static) -> Receiver<String> {
    let (tx, rx) = channel();
    let _ = std::thread::Builder::new().name("kiln-prepass-out".into()).spawn(move || {
        let mut reader = BufReader::new(stream);
        let mut line = String::new();
        while reader.read_line(&mut line).unwrap_or(0) > 0 {
            let trimmed = line.trim_end_matches(['\r', '\n']).to_owned();
            if tx.send(trimmed).is_err() {
                break;
            }
            line.clear();
        }
    });
    rx
}

fn spawn_text_reader(mut stream: impl std::io::Read + Send + 'static) -> Receiver<String> {
    let (tx, rx) = channel();
    let _ = std::thread::Builder::new().name("kiln-prepass-err".into()).spawn(move || {
        let mut buf = Vec::new();
        let _ = std::io::Read::take(&mut stream, 32 * 1024).read_to_end(&mut buf);
        let _ = tx.send(String::from_utf8_lossy(&buf).into_owned());
    });
    rx
}

// ---------------------------------------------------------------- process group / Windows Job Object cleanup

struct ChildTree {
    #[cfg(windows)]
    job: Option<win_job::Job>,
    #[cfg(windows)]
    low: bool,
}

impl ChildTree {
    fn configure(cmd: &mut Command, low: bool) -> Self {
        #[cfg(unix)]
        {
            use std::os::unix::process::CommandExt as _;
            cmd.process_group(0);
            if low {
                // SAFETY: setpriority(PRIO_PROCESS, 0, 10) is async-signal-safe and lowers only the child's niceness.
                unsafe {
                    cmd.pre_exec(|| {
                        let _ = libc::setpriority(libc::PRIO_PROCESS, 0, 10);
                        Ok(())
                    });
                }
            }
            Self {}
        }
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt as _;
            // CREATE_NO_WINDOW | CREATE_SUSPENDED | (BELOW_NORMAL_PRIORITY_CLASS if low)
            cmd.creation_flags(0x0800_0000 | 0x0000_0004 | if low { 0x0000_4000 } else { 0 });
            Self { job: None, low }
        }
    }

    fn started(&mut self, child: &mut Child) -> std::io::Result<()> {
        #[cfg(windows)]
        {
            match win_job::Job::for_child(child, self.low) {
                Some(job) => self.job = Some(job),
                None => {
                    let e = std::io::Error::last_os_error();
                    let _ = child.kill();
                    let _ = child.wait();
                    return Err(e);
                }
            }
            if let Err(e) = win_job::resume(child) {
                let _ = child.kill();
                let _ = child.wait();
                return Err(e);
            }
        }
        let _ = child;
        Ok(())
    }

    fn kill(&self, child: &mut Child) {
        #[cfg(unix)]
        {
            // SAFETY: kill the child's own process group created with process_group(0).
            unsafe { libc::kill(-(child.id() as libc::pid_t), libc::SIGKILL) };
        }
        #[cfg(windows)]
        if let Some(job) = &self.job {
            job.terminate(KILL_WAIT);
        }
        let _ = child.kill();
        let _ = child.wait();
    }
}

#[cfg(windows)]
mod win_job {
    use std::time::{Duration, Instant};
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, TH32CS_SNAPTHREAD, THREADENTRY32, Thread32First, Thread32Next,
    };
    use windows_sys::Win32::System::JobObjects::{
        AssignProcessToJobObject, CreateJobObjectW, JOBOBJECT_BASIC_ACCOUNTING_INFORMATION,
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, JOB_OBJECT_LIMIT_PRIORITY_CLASS,
        JobObjectBasicAccountingInformation, JobObjectBasicProcessIdList, JobObjectExtendedLimitInformation,
        QueryInformationJobObject, SetInformationJobObject, TerminateJobObject,
    };
    use windows_sys::Win32::System::Threading::{
        BELOW_NORMAL_PRIORITY_CLASS, OpenProcess, OpenThread, PROCESS_SYNCHRONIZE, ResumeThread,
        THREAD_SUSPEND_RESUME, WaitForSingleObject,
    };

    #[repr(C)]
    struct Pids {
        assigned: u32,
        listed: u32,
        ids: [usize; 128],
    }

    pub struct Job(HANDLE);

    impl Job {
        pub fn for_child(child: &std::process::Child, low: bool) -> Option<Self> {
            use std::os::windows::io::AsRawHandle;
            unsafe {
                let job = CreateJobObjectW(std::ptr::null(), std::ptr::null());
                if job.is_null() {
                    return None;
                }
                let mut info: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                if low {
                    info.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_PRIORITY_CLASS;
                    info.BasicLimitInformation.PriorityClass = BELOW_NORMAL_PRIORITY_CLASS;
                }
                let set = SetInformationJobObject(
                    job,
                    JobObjectExtendedLimitInformation,
                    &info as *const _ as *const _,
                    std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
                );
                if set == 0 || AssignProcessToJobObject(job, child.as_raw_handle() as HANDLE) == 0 {
                    CloseHandle(job);
                    return None;
                }
                Some(Self(job))
            }
        }

        pub fn terminate(&self, wait: Duration) {
            let until = Instant::now() + wait;
            unsafe {
                let mut pids: Pids = std::mem::zeroed();
                QueryInformationJobObject(
                    self.0,
                    JobObjectBasicProcessIdList,
                    &mut pids as *mut _ as *mut _,
                    std::mem::size_of::<Pids>() as u32,
                    std::ptr::null_mut(),
                );
                let held: Vec<HANDLE> = pids
                    .ids
                    .iter()
                    .take((pids.listed as usize).min(pids.ids.len()))
                    .map(|id| OpenProcess(PROCESS_SYNCHRONIZE, 0, *id as u32))
                    .filter(|h| !h.is_null())
                    .collect();
                TerminateJobObject(self.0, 1);
                for h in held {
                    WaitForSingleObject(h, until.saturating_duration_since(Instant::now()).as_millis() as u32);
                    CloseHandle(h);
                }
                while Instant::now() < until {
                    let mut now: JOBOBJECT_BASIC_ACCOUNTING_INFORMATION = std::mem::zeroed();
                    let ok = QueryInformationJobObject(
                        self.0,
                        JobObjectBasicAccountingInformation,
                        &mut now as *mut _ as *mut _,
                        std::mem::size_of::<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>() as u32,
                        std::ptr::null_mut(),
                    );
                    if ok == 0 || now.ActiveProcesses == 0 {
                        break;
                    }
                    std::thread::sleep(Duration::from_millis(5));
                }
            }
        }
    }

    impl Drop for Job {
        fn drop(&mut self) {
            unsafe { CloseHandle(self.0) };
        }
    }

    pub fn resume(child: &std::process::Child) -> std::io::Result<()> {
        let pid = child.id();
        unsafe {
            let snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
            if snap == INVALID_HANDLE_VALUE {
                return Err(std::io::Error::last_os_error());
            }
            let mut entry: THREADENTRY32 = std::mem::zeroed();
            entry.dwSize = std::mem::size_of::<THREADENTRY32>() as u32;
            let mut resumed = 0;
            let mut more = Thread32First(snap, &mut entry) != 0;
            while more {
                if entry.th32OwnerProcessID == pid {
                    let t = OpenThread(THREAD_SUSPEND_RESUME, 0, entry.th32ThreadID);
                    if !t.is_null() {
                        if ResumeThread(t) != u32::MAX {
                            resumed += 1;
                        }
                        CloseHandle(t);
                    }
                }
                more = Thread32Next(snap, &mut entry) != 0;
            }
            CloseHandle(snap);
            if resumed == 0 {
                return Err(std::io::Error::other("could not resume prepass child main thread"));
            }
            Ok(())
        }
    }
}

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_defers_background_work() {
    crate::proc::without_table(|g| assert!(any_game_running_in_folder(g)));
}
