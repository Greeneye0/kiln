//! Steam can update one archive while leaving Kiln's last output beside it (#306).
//! Never restore the pair, the seal or any containers. The receipt proves one displacement,
//! Steam proves both resulting files, and only a confirmed Doctor repair can write anything.

use super::*;
use crate::engine_mods::refuse_symlink_path;
use crate::hash::{sha256_file, sha256_hex};
use crate::util::LockedFile;
use std::fs::{self, File};
use std::io::Read;
use std::time::Instant;

const RECEIPT: &str = "kiln/eml/ownership/enshrouded.json";
const BOOT: &str = "kiln/data/boot-gamedata";
const STANDALONE_EML_PHRASE: &str = "EML's own loader patched the game files this start";

/// A standalone EML loader positively identified on disk AND in current-start evidence as writing the game files.
pub(super) struct StandaloneEmlWriter {
    /// Safe game-relative path (`dbghelp.dll`, `kiln/chain/eml-dinput8.dll`).
    pub file: String,
    /// Modified EML loader's extra feature (e.g. Holster Toggle), when present.
    pub modified: Option<String>,
    /// Affected EML / ShroudForge mod IDs from the active profile and current `eml.json`.
    pub mods: String,
}

pub(super) fn latest_start_pid(game: &Path, log_boot: Option<&crate::logs::BootState>) -> Option<u64> {
    if let Some(pid) = log_boot.and_then(|b| b.pid) {
        return Some(u64::from(pid));
    }
    let boot = quick::small_json::<serde_json::Value>(game, crate::paths::game::BOOT_JSON);
    let progress = quick::small_json::<serde_json::Value>(game, crate::start_progress::PROGRESS_JSON)
        .filter(|v| v["format"].as_u64() == Some(1));
    let boot_pid = boot.as_ref().and_then(|v| v["pid"].as_u64());
    let prog_pid = progress.as_ref().and_then(|v| v["pid"].as_u64()).filter(|&p| p > 0);
    match (boot_pid, prog_pid) {
        (Some(bp), Some(pp)) if bp != pp => {
            let p_ms = progress.as_ref().and_then(|v| v["started"].as_str()).and_then(crate::start_progress::parse_ms);
            let b_ms = boot.as_ref()
                .and_then(|v| v["bootStarted"].as_str().or_else(|| v["written"].as_str()).or_else(|| v["started"].as_str()))
                .and_then(crate::start_progress::parse_ms);
            if let (Some(pm), Some(bm)) = (p_ms, b_ms) {
                return Some(if pm >= bm { pp } else { bp });
            }
            let p_state = progress.as_ref().and_then(|v| v["state"].as_str());
            if matches!(p_state, Some("booting" | "loading")) {
                return Some(pp);
            }
            Some(bp)
        }
        (Some(bp), _) => Some(bp),
        (None, Some(pp)) => Some(pp),
        (None, None) => None,
    }
}

fn eml_json_mods(state: &serde_json::Value) -> Vec<String> {
    let mut out = Vec::new();
    let Some(list) = state.get("mods").and_then(|v| v.as_array()) else { return out };
    for m in list.iter().take(64) {
        let st = m.get("state").and_then(|v| v.as_str()).unwrap_or("");
        if matches!(st, "disabled" | "other-side") {
            continue;
        }
        let id = m.get("id").and_then(|v| v.as_str()).filter(|s| !s.trim().is_empty())
            .or_else(|| m.get("name").and_then(|v| v.as_str()).filter(|s| !s.trim().is_empty()));
        if let Some(id) = id {
            out.push(id.trim().to_owned());
        }
    }
    out
}

fn combine_mods(game: &Path, extra: &[String]) -> String {
    let mut seen = std::collections::BTreeSet::new();
    let mut names = Vec::new();
    let mut push = |id: &str| {
        if !id.is_empty() && seen.insert(id.to_owned()) {
            names.push(id.to_owned());
        }
    };
    let existing = mods(game);
    for id in existing.split(", ").filter(|s| !s.is_empty()) {
        push(id);
    }
    for id in extra {
        push(id);
    }
    names.join(", ")
}

pub(super) fn normalize_chain_rel(entry_path: &str) -> Option<String> {
    let mut parts: Vec<&str> = vec!["kiln"];
    for comp in entry_path.split(['\\', '/']).filter(|s| !s.is_empty() && *s != ".") {
        if comp == ".." {
            if parts.is_empty() {
                return None;
            }
            parts.pop();
        } else if comp.contains(':') || comp.ends_with([' ', '.']) || crate::winpath::dos_device_name(comp) {
            return None;
        } else {
            parts.push(comp);
        }
    }
    (!parts.is_empty()).then(|| parts.join("/"))
}

/// The time was up before the reported loader was read ([`standalone_eml_writer`]).
pub(super) struct OutOfTime;

fn classify_standalone_eml_rel(game: &Path, rel: &str, deadline: Option<Instant>) -> std::result::Result<Option<(String, Option<String>)>, OutOfTime> {
    let Ok(Some(path)) = game_file(game, rel) else { return Ok(None) };
    let class = match loader_read::loader_class(&path, deadline) {
        Ok(Some(class)) if class.kind == crate::pe::ProxyKind::Eml => class,
        Err(loader_read::Unread::OutOfTime) => return Err(OutOfTime),
        _ => return Ok(None),
    };
    let display = path.strip_prefix(game)
        .ok()
        .map(|p| p.to_string_lossy().replace('\\', "/"))
        .unwrap_or_else(|| rel.to_string());
    Ok(Some((display, class.modified)))
}

fn resolve_reported_eml_loader(game: &Path, reported: &str, deadline: Option<Instant>) -> std::result::Result<Option<(String, Option<String>)>, OutOfTime> {
    let trimmed = reported.trim();
    let base = trimmed.rsplit(['\\', '/']).next().unwrap_or("").trim();
    if base.is_empty()
        || base == "."
        || base == ".."
        || !base.to_ascii_lowercase().ends_with(".dll")
        || base.contains(':')
        || crate::winpath::dos_device_name(base)
    {
        return Ok(None);
    }
    let normalized = trimmed.replace('\\', "/");
    let lower = normalized.to_ascii_lowercase();
    let mut candidates: Vec<String> = Vec::new();
    let mut push_cand = |rel: String| {
        if !rel.eq_ignore_ascii_case("dinput8.dll")
            && !rel.eq_ignore_ascii_case("steam_api64.dll")
            && !candidates.iter().any(|c| c.eq_ignore_ascii_case(&rel))
        {
            candidates.push(rel);
        }
    };
    if let Some(idx) = lower.rfind("/kiln/chain/") {
        let tail = &normalized[idx + 1..];
        if tail.split('/').count() >= 3 && crate::bundle::safe_rel_path(tail).is_ok() {
            push_cand(tail.to_string());
        }
    } else if lower.starts_with("kiln/chain/")
        && lower.split('/').count() >= 3
        && crate::bundle::safe_rel_path(&normalized).is_ok()
    {
        push_cand(normalized);
    }
    if let Ok(Some(bytes)) = chain_bytes(game) {
        for entry in crate::chain::parse(&bytes).chain {
            if entry.relative && entry.status == crate::chain::EntryStatus::Ok {
                let entry_base = entry.path.rsplit(['\\', '/']).next().unwrap_or("");
                if entry_base.eq_ignore_ascii_case(base)
                    && let Some(rel) = normalize_chain_rel(&entry.path)
                {
                    push_cand(rel);
                }
            }
        }
    }
    if !lower.contains("/kiln/chain/") && !lower.starts_with("kiln/chain/") {
        push_cand(base.to_string());
    }
    for rel in candidates {
        if let Some(hit) = classify_standalone_eml_rel(game, &rel, deadline)? {
            return Ok(Some(hit));
        }
    }
    Ok(None)
}

fn extract_aside_loader_path(aside: &str) -> Option<String> {
    let (before, _) = aside.split_once(&format!(" is loaded: {STANDALONE_EML_PHRASE}"))?;
    let path = before.rsplit_once(". ").map_or(before, |(_, tail)| tail).trim();
    (!path.is_empty()).then(|| path.to_string())
}

/// Positively identifies a standalone EML loader that wrote the game files in the latest start.
/// Requires BOTH current-start evidence (`kiln/state/eml.json` matching the latest start PID, or
/// `kiln.log` fallback in full scans when `eml.json` is absent) AND PE classification on disk as
/// `ProxyKind::Eml`. A filename alone is never sufficient. Err: `deadline` passed before its file was read.
pub(super) fn standalone_eml_writer(
    game: &Path,
    log_boot: Option<&crate::logs::BootState>,
    deadline: Option<Instant>,
) -> std::result::Result<Option<StandaloneEmlWriter>, OutOfTime> {
    let latest_pid = latest_start_pid(game, log_boot);
    let eml_state = quick::small_json::<serde_json::Value>(game, crate::prestart::EML_JSON);
    let mut reported_paths: Vec<String> = Vec::new();
    let mut eml_mods: Vec<String> = Vec::new();
    let mut eml_current = false;

    if let Some(st) = eml_state.as_ref().filter(|v| v["format"].as_u64() == Some(1)) {
        let Some(pid) = st["pid"].as_u64().filter(|&p| p > 0) else {
            return Ok(None);
        };
        if latest_pid.is_none_or(|lp| lp == pid) {
            eml_current = true;
            if st["phase"].as_str() != Some("aside") {
                return Ok(None);
            }
            let aside = st["aside"].as_str().unwrap_or("");
            if !aside.contains(STANDALONE_EML_PHRASE) {
                return Ok(None);
            }
            if let Some(arr) = st.get("loaders").and_then(|v| v.as_array()) {
                for item in arr.iter().take(8) {
                    if let Some(s) = item.as_str() && !s.trim().is_empty() {
                        reported_paths.push(s.to_string());
                    }
                }
            }
            if reported_paths.is_empty()
                && let Some(p) = extract_aside_loader_path(aside)
            {
                reported_paths.push(p);
            }
            eml_mods = eml_json_mods(st);
        }
    }

    if !eml_current {
        // Only fall back to kiln.log in full scans when eml.json did not speak for the latest start.
        if let Some(lb) = log_boot.filter(|b| b.started && !b.eml_standalone_loaders.is_empty()) {
            reported_paths.extend(lb.eml_standalone_loaders.iter().cloned());
        } else {
            return Ok(None);
        }
    }

    for reported in &reported_paths {
        if let Some((file, modified)) = resolve_reported_eml_loader(game, reported, deadline)? {
            return Ok(Some(StandaloneEmlWriter {
                file,
                modified,
                mods: combine_mods(game, &eml_mods),
            }));
        }
    }
    Ok(None)
}

pub(super) fn has_shroudforge_data_ownership(game: &Path) -> bool {
    game_file(game, "enshrouded.kfc.prepared.json").ok().flatten().is_some()
        || game_file(game, ".enshrouded.shroudforge-stage/pending.json").ok().flatten().is_some()
        || crate::restore_data::shroudforge_writes(game).ok().flatten().is_some()
}

/// kiln-eml's completed receipt names `file` (one of the data files) at `size`: that is its output, even when the other
/// file is not (a game update that replaced one of the two, or a pass whose pair another tool then changed). By size
/// only, so it is a reason not to name another writer, never proof of one.
pub(super) fn kiln_eml_wrote(game: &Path, file: &str, size: u64) -> bool {
    receipt(game).is_ok_and(|(r, _)| r.files.get(file).is_some_and(|d| d.size > 0 && d.size == size))
}

pub(super) fn has_kiln_eml_live_header(game: &Path, live_header_size: u64, hash: bool) -> bool {
    let Ok((r, _)) = receipt(game) else { return false };
    let Some(owned) = r.files.get(DATA_FILES[0]) else { return false };
    if owned.size != live_header_size || owned.size == 0 {
        return false;
    }
    if !hash && live_header_size > 16 << 20 {
        return true;
    }
    let Ok(path) = regular(game, DATA_FILES[0]) else { return false };
    match loader_read::limited_bytes(&path) {
        Some(bytes) => bytes.ok().flatten().is_some_and(|b| b.len() as u64 == owned.size && sha256_hex(&b) == owned.sha256),
        None => sha256_file(&path).ok() == Some((owned.sha256.clone(), owned.size)),
    }
}

/// When kiln-eml's last pass ended (unix seconds: when it wrote its completed ownership receipt), when that receipt names
/// the live data pair as its own output: the resources file has the size it recorded, and the header its digest
/// ([`has_kiln_eml_live_header`]; before Play a header over 16 MiB by size). Kiln Doctor then knows kiln-eml wrote them,
/// as long as nothing wrote them after that pass ended (KR-2QZ6). kiln-eml writes the receipt as it publishes (`prepare_from`)
/// and again once the new header is live (`committed`, gpl/kiln-eml ownership.rs), so its time is the pass's end.
pub(super) fn kiln_eml_pass_end(game: &Path, hash: bool) -> Option<i64> {
    let (r, _) = receipt(game).ok()?;
    let size = |name: &str| regular(game, name).ok().and_then(|p| fs::metadata(p).ok()).map(|m| m.len());
    let header = size(DATA_FILES[0])?;
    let live = r.files.get(DATA_FILES[1]).is_some_and(|d| d.size > 0 && size(DATA_FILES[1]) == Some(d.size))
        && has_kiln_eml_live_header(game, header, hash);
    let written = fs::metadata(regular(game, RECEIPT).ok()?).ok()?.modified().ok()?;
    live.then(|| written.duration_since(std::time::UNIX_EPOCH).ok().and_then(|d| i64::try_from(d.as_secs()).ok())).flatten()
}

pub(super) fn standalone_eml_finding(
    writer: &StandaloneEmlWriter,
    changed_files: &str,
    missing_backup: Option<&str>,
    evidence: &str,
) -> DoctorFinding {
    let writer_label = match &writer.modified {
        Some(what) => format!("modified EML loader ({}: {what})", writer.file),
        None => format!("EML's own loader ({})", writer.file),
    };
    let mut args = BTreeMap::from([
        ("reason".into(), "standaloneEml".into()),
        ("writer".into(), writer_label.clone()),
        ("writerFile".into(), writer.file.clone()),
        ("file".into(), changed_files.into()),
    ]);
    if let Some(what) = &writer.modified {
        args.insert("modified".into(), what.clone());
    }
    if let Some(bak) = missing_backup {
        args.insert("backupFile".into(), bak.into());
    }
    let steps = match &writer.modified {
        Some(what) => vec![
            format!("{} is a modified EML loader ({what}), so moving it out also turns off its built-in feature; Kiln never changes third-party loaders automatically.", writer.file),
            format!("To keep using {} while its mods are working: do not repeat Steam verification, because {} will patch the game files again on the next start.", writer.file, writer.file),
            if writer.file.contains('/') {
                format!("To let Kiln manage the game data instead: close the game, switch off {}'s line in kiln/chain.ini or move it out of the game folder yourself, then verify integrity of game files in Steam once before starting through Kiln.", writer.file)
            } else {
                format!("To let Kiln manage the game data instead: close the game, move {} out of the game folder yourself, then verify integrity of game files in Steam once before starting through Kiln.", writer.file)
            },
        ],
        None => vec![
            format!("Decide whether you want Kiln or standalone EML ({}) to manage your EML mods.", writer.file),
            if writer.file.contains('/') {
                format!("To use Kiln instead (and stop repeated file-mismatch warnings): close the game, switch off {}'s line in kiln/chain.ini (or use Kiln Doctor's outside-loader fix if shown), then verify integrity of game files in Steam once so Kiln can make a fresh backup on the next start.", writer.file)
            } else {
                format!("To use Kiln instead (and stop repeated file-mismatch warnings): close the game, move {} out of the game folder (or use Kiln Doctor's outside-loader fix if shown), then verify integrity of game files in Steam once so Kiln can make a fresh backup on the next start.", writer.file)
            },
            format!("To keep using standalone EML ({}): no Steam verification is needed while its mods are working — verifying in Steam will only have {} patch the game files again on the next start.", writer.file, writer.file),
        ],
    };
    let mut f = DoctorFinding {
        id: "game-data-not-steam".into(),
        check: Check::GameData,
        level: Level::Warning,
        title: format!("Standalone EML ({}) patched the game's data files.", writer.file),
        text: format!(
            "{writer_label} patched {changed_files} at the last start without keeping Kiln's clean backup pair. Verifying in Steam while {} stays in the game folder will repeat this mismatch on the next start. Keep using {} without repeating Steam Verify, or move {} out of the game folder before verifying once in Steam for Kiln.",
            writer.file, writer.file, writer.file
        ),
        args,
        fix: Some(Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps,
            token: token_of(&[
                "standalone-eml-writer".into(),
                writer.file.clone(),
                writer_label,
                changed_files.into(),
                writer.mods.clone(),
                evidence.into(),
            ]),
            blocked: None,
        }),
        fingerprint: None,
    };
    include_names(writer.mods.clone(), &mut f);
    f
}

fn changed() -> Error {
    Error::new(ErrorCode::Conflict, "The game data or its ownership changed. Check again or verify the game files in Steam.")
}

fn regular(game: &Path, name: &str) -> Result<PathBuf> {
    let p = game_file(game, name)?.ok_or_else(changed)?;
    if !fs::symlink_metadata(&p)?.is_file() {
        return Err(changed());
    }
    Ok(p)
}

fn regular_dir(game: &Path, name: &str) -> Result<PathBuf> {
    let p = game_file(game, name)?.ok_or_else(changed)?;
    if !fs::symlink_metadata(&p)?.is_dir() {
        return Err(changed());
    }
    Ok(p)
}

// Match the byte string used by bootsnap/bootdata/snapshot.py, including non-UTF8 bytes.
fn version(path: &Path) -> Result<Vec<u8>> {
    let mut bytes = Vec::new();
    File::open(path)?.take(65536).read_to_end(&mut bytes)?;
    if bytes.len() < 24 || &bytes[..4] != b"KFC4" { return Err(changed()); }
    let at = 16u64 + u32::from_le_bytes(bytes[16..20].try_into().unwrap()) as u64;
    let len = u32::from_le_bytes(bytes[20..24].try_into().unwrap()) as u64;
    if len == 0 || at + len > bytes.len() as u64 { return Err(changed()); }
    Ok(bytes[at as usize..(at + len) as usize].to_vec())
}

fn baseline_header_differs(game: &Path, steam_sha1: [u8; 20]) -> bool {
    let Some(doc) = quick::small_json::<serde_json::Value>(game, "enshrouded.kfc.baseline.json") else {
        return false;
    };
    if doc["scheme"] != "kiln-sf-baseline 1" || doc["target"] != "enshrouded" {
        return false;
    }
    let Some(recorded) = doc["files"]["header"]["sha1"].as_str().filter(|s| s.len() == 40) else {
        return false;
    };
    let expected: String = steam_sha1.iter().map(|b| format!("{b:02x}")).collect();
    !recorded.eq_ignore_ascii_case(&expected)
}

// A version is a pre-Play hint only. The full page always checks Steam's hashes.
// Normal EML and ShroudForge passes preserve the KFC4 build tag verbatim. Any version difference
// (update, rollback, branch switch) means the backup is stale. When tags match, ShroudForge's
// baseline record can still flag a same-tag hotfix so the caller verifies the backup header hash.
pub(super) fn stale_version(game: &Path, steam_header_sha1: Option<[u8; 20]>) -> Option<bool> {
    let read = |name| regular(game, name).and_then(|p| version(&p)).ok();
    let live = read(DATA_FILES[0])?;
    let saved = read(BACKUP_FILES[0])?;
    if live != saved {
        return Some(true);
    }
    if steam_header_sha1.is_some_and(|sha1| baseline_header_differs(game, sha1)) {
        return None;
    }
    Some(false)
}

fn mods(game: &Path) -> String {
    let Some(profile) = quick::small_json::<crate::profile::ProfileFile>(game, crate::paths::game::PROFILE)
        .filter(|p| p.format == 1) else { return String::new() };
    let mut seen = std::collections::BTreeSet::new();
    let mut names = Vec::new();
    let mut push = |id: &str| {
        if !id.is_empty() && seen.insert(id.to_owned()) {
            names.push(id.to_owned());
        }
    };
    for m in profile.mods.eml.iter().filter(|m| m.enabled) {
        push(&m.id);
    }
    for m in profile.mods.shroudforge.iter().filter(|m| m.enabled) {
        push(&m.id);
    }
    for id in &profile.eml_runtime {
        if !profile.eml_runtime_blocked.contains_key(id) {
            push(id);
        }
    }
    names.join(", ")
}

pub(super) fn add_mods(game: &Path, f: &mut DoctorFinding) {
    include_names(mods(game), f);
}

fn include_names(names: String, f: &mut DoctorFinding) {
    if !names.is_empty() {
        f.text.push_str(&format!(" Affected mods include {names}."));
        f.args.insert("mods".into(), names);
    }
}

pub(super) fn failed_backup(game: &Path) -> bool {
    let Some(state) = quick::small_json::<serde_json::Value>(game, crate::prestart::EML_JSON) else {
        return false;
    };
    if let Some(boot) = quick::small_json::<serde_json::Value>(game, crate::paths::game::BOOT_JSON)
        && let (Some(a), Some(b)) = (boot["pid"].as_u64(), state["pid"].as_u64())
        && a != b
    {
        return false;
    }
    state["phase"] == "failed" && state["error"].as_str()
        .is_some_and(|e| e.contains("create_backup:") && e.contains("Verify the game files in Steam"))
}

#[derive(Deserialize, Serialize, PartialEq, Eq)]
struct Digest { size: u64, sha256: String }

// The completed format-1 receipt written by kiln-eml's ownership.rs. Never consult a legacy
// change cache, a write-ahead generation, an unproven destination or a receipt-supplied path.
#[derive(Deserialize)]
struct Receipt {
    format: u32,
    stem: String,
    files: BTreeMap<String, Digest>,
    backups: BTreeMap<String, Digest>,
    previous: Option<serde_json::Value>,
    #[serde(default)]
    unproven: Vec<String>,
}

fn receipt(game: &Path) -> Result<(Receipt, String)> {
    let bytes = read_bounded(&regular(game, RECEIPT)?, 16 << 20)?.ok_or_else(changed)?;
    let r: Receipt = serde_json::from_slice(&bytes)?;
    if r.format != 1 || r.stem != "enshrouded" || r.previous.is_some() || !r.unproven.is_empty()
        || !DATA_FILES.iter().all(|&n| r.files.contains_key(n)) || !r.backups.contains_key(BACKUP_FILES[0])
        || r.files.keys().any(|n| !DATA_FILES.contains(&n.as_str()) && !n.strip_prefix("enshrouded_")
            .and_then(|s| s.strip_suffix(".dat")).is_some_and(|s| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit())))
        || r.files.values().chain(r.backups.values()).any(|d| crate::hash::hash8(&d.sha256).is_none() || d.sha256.len() != 64)
    {
        return Err(changed());
    }
    Ok((r, sha256_hex(&bytes)))
}

#[derive(Serialize, PartialEq, Eq)]
struct Steam {
    build: String,
    depots: Vec<(String, String)>,
    pair: [(u64, [u8; 20]); 2],
}

impl Steam {
    fn read(input: &ScanInput<'_>) -> Result<Self> {
        let install = input.install;
        let lib = install.library.as_ref().ok_or_else(changed)?;
        let (app, text) = depot::app_record(lib, crate::CLIENT_APP_ID)?.ok_or_else(changed)?;
        if install.kind != GameKind::Client || install.app_id != app.app_id || app.updating
            || app.state_flags & crate::steam::STATE_FULLY_INSTALLED == 0
            || !crate::winpath::same_folder(&app.install_dir, &install.path)
        {
            return Err(changed());
        }
        let roots;
        let steam = match input.roots {
            Some(s) => s,
            None => { roots = crate::steam::roots()?; &roots }
        };
        let depot::Installed::Known { build: Some(build), files } = depot::installed_all(lib, app.app_id, steam) else {
            return Err(changed());
        };
        if app.build_id.as_ref() != Some(&build) || !build.bytes().all(|b| b.is_ascii_digit())
            || depot::app_record(lib, app.app_id)?.as_ref().map(|(_, t)| t) != Some(&text) {
            return Err(changed());
        }
        let entry = |n: &str| {
            let file = files.get(n).filter(|f| f.size > 0).ok_or_else(changed)?;
            Ok::<_, Error>((file.size, file.sha1.ok_or_else(changed)?))
        };
        Ok(Self { build, depots: depot::installed_depots(&text), pair: [entry(DATA_FILES[0])?, entry(DATA_FILES[1])?] })
    }

    fn verify(&self, game: &Path, name: &str, i: usize) -> Result<()> {
        let (size, hash) = self.pair[i];
        if fs::metadata(regular(game, name)?)?.len() != size || file_facts(game, name, true)? != Some((size, Some(hash))) {
            return Err(changed());
        }
        Ok(())
    }
}

// A cook made before the failed EML start can be reused after repair: the cache key
// contains the executable SHA-256 and header version, but no digest of the resources.
// Bind only that exact key and its index to the preview. Other builds are left alone.
fn snapshot(game: &Path) -> Result<Option<(String, String)>> {
    if game_file(game, BOOT)?.is_none() { return Ok(None); }
    regular_dir(game, BOOT)?;
    let version = version(&regular(game, DATA_FILES[0])?)?;
    let exe = regular(game, "enshrouded.exe")?;
    if fs::metadata(&exe)?.len() > 256 << 20 { return Err(changed()); }
    let hash = sha256_file(&exe)?.0;
    let key = sha256_hex(&[hash.as_bytes(), b"\n", &version].concat())[..32].to_owned();
    let dir = format!("{BOOT}/{key}");
    if game_file(game, &dir)?.is_none() { return Ok(None); }
    regular_dir(game, &dir)?;
    let index = read_bounded(&regular(game, &format!("{dir}/index.json"))?, 16 << 20)?.ok_or_else(changed)?;
    let json: serde_json::Value = serde_json::from_slice(&index)?;
    if json["format"] != 1 || json["key"] != key || json["exeSha256"] != hash {
        return Err(changed());
    }
    Ok(Some((dir, sha256_hex(&index))))
}

#[derive(Serialize)]
pub(super) struct Plan {
    member: usize,
    steam: Steam,
    receipt: String,
    owned: Digest,
    snapshot: Option<(String, String)>,
    mods: String,
}

impl Plan {
    pub(super) fn read(input: &ScanInput<'_>, member: usize) -> Result<Self> {
        let game = &input.install.path;
        let (mut r, receipt) = receipt(game)?;
        let live = DATA_FILES[member];
        let other = 1 - member;
        let owned = r.files.remove(live).ok_or_else(changed)?;
        let file = regular(game, live)?;
        if fs::metadata(&file)?.len() != owned.size || owned.size == 0
            || game_file(game, ".enshrouded.shroudforge-stage/pending.json")?.is_some()
            || game_file(game, "enshrouded.kfc.prepared.json")?.is_some()
            || crate::restore_data::shroudforge_writes(game)?.is_some()
        {
            return Err(changed());
        }
        let steam = Steam::read(input)?;
        steam.verify(game, DATA_FILES[other], other)?;
        // Require exactly one surviving EML output. A matching pair is the normal modded state.
        let peer = &r.files[DATA_FILES[other]];
        let (size, hash) = steam.pair[member];
        if (peer.size == steam.pair[other].0 && sha256_file(&regular(game, DATA_FILES[other])?)?.0 == peer.sha256)
            || (owned.size == size && file_facts(game, live, true)? == Some((size, Some(hash))))
            || sha256_file(&file)? != (owned.sha256.clone(), owned.size)
        {
            return Err(changed());
        }
        steam.verify(game, BACKUP_FILES[member], member)?;
        Ok(Self { member, steam, receipt, owned, snapshot: snapshot(game)?, mods: mods(game) })
    }

    fn token(&self) -> String {
        token_of(&["repair-eml".into(), serde_json::to_string(self).expect("plan serializes")])
    }

    pub(super) fn finding(&self) -> DoctorFinding {
        let name = DATA_FILES[self.member];
        let backup = BACKUP_FILES[self.member];
        let mut changes = vec![Change { op: ChangeOp::RestoreEml, path: name.into(), to: Some(backup.into()), size: Some(self.owned.size), line: None }];
        let mut lines = vec![format!("Keep {name} in Kiln Doctor's backups and copy {backup} to {name}. Check both game files against Steam again.")];
        let mut args = BTreeMap::from([("reason".into(), "mixed".into()), ("file".into(), name.into()), ("backupFile".into(), backup.into())]);
        if let Some((dir, _)) = &self.snapshot {
            changes.push(Change { op: ChangeOp::Move, path: dir.clone(), to: None, size: None, line: None });
            lines.push(format!("Move {dir} to Kiln Doctor's backups so OnBoot can rebuild it."));
            args.insert("snapshot".into(), dir.clone());
        }
        let mut f = DoctorFinding {
            id: "game-data-not-steam".into(), check: Check::GameData, level: Level::Problem,
            title: "One EML file remains after a game update.".into(),
            text: lines.join(" "),
            args,
            fix: Some(Fix { kind: FixKind::Doctor, action: Some("repair-eml".into()), changes, lines,
                undo: false, game_closed: true, version: None, page: None, steps: vec![], token: self.token(), blocked: None }),
            fingerprint: None,
        };
        include_names(self.mods.clone(), &mut f);
        f
    }
}

// (each lock unlocked when it is dropped, not only closed: see crate::util::LockedFile)
fn writer_lock_at(game: &Path, path: &Path, busy: &str) -> Result<LockedFile> {
    refuse_symlink_path(game, path)?;
    let file = fs::OpenOptions::new().read(true).write(true).create(true).truncate(false).open(path)?;
    file.try_lock().map_err(|_| refused(busy))?;
    Ok(LockedFile(file))
}

fn guards(game: &Path) -> Result<Vec<LockedFile>> {
    let mut locks = vec![crate::restore_data::guard(game)?];
    if game_file(game, "shroudforge/config")?.is_some() {
        let cfg = regular_dir(game, "shroudforge/config")?;
        locks.push(writer_lock_at(
            game,
            &cfg.join(".shroudforge-write.lock"),
            "Another program is preparing the game's data. Wait for it to finish.",
        )?);
    }
    if game_file(game, BOOT)?.is_some() {
        let dir = regular_dir(game, BOOT)?;
        // Use the producer's own lock (_output_root in bootsnap).
        #[cfg(unix)]
        {
            let folder = File::open(dir)?;
            folder.try_lock().map_err(|_| refused("The OnBoot game data is being prepared."))?;
            locks.push(LockedFile(folder));
        }
        #[cfg(windows)]
        {
            locks.push(writer_lock_at(game, &dir.join(".producer.lock"), "The OnBoot game data is being prepared.")?);
        }
    }
    Ok(locks)
}

fn cleanup_unused_backup(backup_dir: &Path, staged: &Path) {
    let _ = fs::remove_file(staged);
    let _ = fs::remove_dir(backup_dir.join("files"));
    let _ = fs::remove_file(backup_dir.join("record.json"));
    let _ = fs::remove_dir(backup_dir);
}

pub(super) fn repair(input: &ScanInput<'_>, rec: &mut RepairRecord, token: &str) -> Result<()> {
    let game = &input.install.path;
    let _guards = guards(game)?;
    let member = DATA_FILES.iter().position(|&s| rec.changes.first().is_some_and(|c| c.op == ChangeOp::RestoreEml && c.path == s))
        .ok_or_else(changed)?;
    let plan = Plan::read(input, member)?;
    if for_game(input.install, &plan.token()) != token { return Err(changed()); }
    let name = DATA_FILES[member];
    rec.summary = format!("Restored {name} from its verified backup and checked both game files against Steam.");
    rec.files.push(MovedFile {
        from: name.into(), backup: format!("{BACKUPS}/{}/files/{name}", rec.id),
        size: plan.owned.size, sha256: plan.owned.sha256.clone(),
    });
    transaction::store_eml(game, rec)?;
    plan.apply(input, rec)
}

#[cfg(test)]
thread_local! {
    pub(super) static AFTER_PUBLISH: std::cell::Cell<Option<fn(&Path)>> = const { std::cell::Cell::new(None) };
}

impl Plan {
    fn still_current(&self, input: &ScanInput<'_>) -> Result<()> {
        let game = &input.install.path;
        transaction::idle(input.install)?;
        if Steam::read(input)? != self.steam || receipt(game)?.1 != self.receipt || mods(game) != self.mods
            || game_file(game, ".enshrouded.shroudforge-stage/pending.json")?.is_some()
            || game_file(game, "enshrouded.kfc.prepared.json")?.is_some()
            || crate::restore_data::shroudforge_writes(game)?.is_some()
        {
            return Err(changed());
        }
        Ok(())
    }

    fn apply(&self, input: &ScanInput<'_>, rec: &mut RepairRecord) -> Result<()> {
        use transaction::move_new;
        let game = &input.install.path;
        let i = self.member;
        let root = format!("{BACKUPS}/{}", rec.id);
        let backup_dir = game.join(&root);
        let stage = format!("{root}/staged");
        let staged = game.join(&stage);
        let saved = rec.files[0].backup.clone();
        let kept = game.join(&saved);
        let cached = game.join(format!("{root}/boot-gamedata"));

        let preflight = (|| -> Result<(PathBuf, Option<PathBuf>)> {
            let live = regular(game, DATA_FILES[i])?;
            let source = regular(game, BACKUP_FILES[i])?;
            let snap_path = match &self.snapshot {
                Some((name, _)) => Some(regular_dir(game, name)?),
                None => None,
            };
            refuse_symlink_path(game, &staged)?;
            let mut output = File::create_new(&staged)?;
            std::io::copy(&mut File::open(source)?.take(self.steam.pair[i].0.saturating_add(1)), &mut output)?;
            output.sync_all()?;
            drop(output);
            self.steam.verify(game, &stage, i)?;
            self.steam.verify(game, DATA_FILES[1 - i], 1 - i)?;
            if snapshot(game)? != self.snapshot { return Err(changed()); }
            self.still_current(input)?;
            Ok((live, snap_path))
        })();
        let (live, snap_path) = match preflight {
            Ok(paths) => paths,
            Err(e) => {
                cleanup_unused_backup(&backup_dir, &staged);
                rec.files.clear();
                return Err(e);
            }
        };

        let mut archived = false;
        let mut displaced = false;
        let mut published = false;
        let result = (|| {
            if let Some(ref snap) = snap_path {
                refuse_symlink_path(game, &cached)?;
                move_new(snap, &cached)?;
                archived = true;
            }
            // Never replace a new arrival. Check the actual bytes moved before publishing.
            move_new(&live, &kept)?;
            displaced = true;
            if sha256_file(&regular(game, &saved)?)? != (self.owned.sha256.clone(), self.owned.size) { return Err(changed()); }
            move_new(&regular(game, &stage)?, &live)?;
            published = true;
            #[cfg(unix)]
            {
                let _ = crate::durable::flush_dir(game);
                if let Some(parent) = kept.parent() {
                    let _ = crate::durable::flush_dir(parent);
                }
            }
            #[cfg(test)]
            AFTER_PUBLISH.with(|f| { if let Some(hook) = f.take() { hook(game); } });
            for (n, name) in DATA_FILES.iter().enumerate() { self.steam.verify(game, name, n)?; }
            self.still_current(input)?;
            transaction::push_history(game, rec.clone())
        })();
        if let Err(e) = result {
            // Only take our own verified copy back out. Never overwrite a new file or snapshot.
            let mut failed = published && (regular(game, &saved).and_then(|p| sha256_file(&p)).ok()
                != Some((self.owned.sha256.clone(), self.owned.size))
                || self.steam.verify(game, DATA_FILES[i], i).and_then(|_| move_new(&live, &staged)).is_err());
            if displaced && !failed && move_new(&kept, &live).is_err() { failed = true; }
            if archived && let Some(ref snap) = snap_path
                && move_new(&cached, snap).is_err() { failed = true; }
            if failed {
                rec.files.retain(|m| game.join(&m.backup).is_file());
                return Err(refused(format!("Could not put every file back. Check {root} and verify in Steam before playing. {}", e.message)));
            }
            cleanup_unused_backup(&backup_dir, &staged);
            rec.files.clear();
            return Err(e);
        }
        Ok(())
    }
}
