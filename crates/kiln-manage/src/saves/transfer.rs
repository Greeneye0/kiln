// SPDX-License-Identifier: MIT
//! Portable export & import of Kiln character/world mod data (and optional full Enshrouded save + Kiln bundles)
//! across machines (Windows <-> Linux / Steam Deck, and wipe recovery).
//!
//! Security & safety invariants:
//! - Strict zip-slip, path traversal (`..`, `.`), drive/UNC/absolute, NUL/control character, Windows reserved device name,
//!   trailing dot/space, dotfile, symlink/reparse point, local-vs-central header mismatch, and decompression bomb guards.
//! - Whitelist ONLY `kiln-transfer.json`, Kiln character/world mod data paths (`kiln/data/characters/...`,
//!   `kiln/data/worlds/...`, `kiln/data/worldtables/worlds/...`, `kiln/data/kiln.build/regions/...`,
//!   `kiln/data/kiln.terrain/...`), and (in `Full` scope only) validated Enshrouded save files (`saves/<dir>/<file>`).
//! - Rejects any executable, script, DLL, or unexpected path anywhere in the archive.
//! - The item values that travel with a character (`kiln/data/characters/items/<character>.json`, since 1.0.0) are in the
//!   archive as `kiln/data/characters/items-<character>.json`: a Kiln before 1.0.0 refuses a whole archive for a folder it
//!   doesn't know there, and takes this file, which nothing of it reads.
//! - Refuses export and import while Enshrouded is running and holds the launcher/core save locks.
//! - Creates an automatic safety backup via `saves::backup_into` (`BackupReason::Restore`) before overwriting any file,
//!   stages extraction privately, verifies SHA-256 + byte lengths, and commits atomically via `saves::restore_files`.

use super::archive::{ArchiveKind, SlotFormat, classify_save_file, is_kiln_dir_label};
use super::{
    CHARACTER_ITEMS, SaveDir, WORLD_FILE_SPAWN, WORLD_FILE_TRANSIENT, active_profile, collect_world_files,
    normalize_world_id, restore_path, save_dirs_in, world_file_id, world_file_restore_folder,
};
#[cfg(feature = "zip")]
use super::{
    BackupReason, RestoreInstall, backup_into, backup_lock, client_store, kiln_restore_folder, local_settings_dirs,
    new_build_lock, path_key, prune_in, restore_files_with_aside, rfc3339, verify_transient_pairs,
    with_kiln_world_dirs,
};
use crate::game::{GameInstall, GameKind, Platform};
#[cfg(feature = "zip")]
use crate::hash;
#[cfg(feature = "zip")]
use crate::library::TempDir;
use crate::modpack::pack::{fold_name, windows_device};
use crate::paths::DataDirs;
use crate::profile::DataDirMode;
use crate::steam::{self, SteamRoot};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
#[cfg(feature = "zip")]
use std::collections::BTreeMap;
use std::collections::BTreeSet;
use std::path::{Path, PathBuf};
#[cfg(feature = "zip")]
use std::time::SystemTime;

pub const TRANSFER_MANIFEST: &str = "kiln-transfer.json";
pub const TRANSFER_FORMAT: u32 = 1;
pub const MAX_TRANSFER_ENTRIES: usize = 20_000;
pub const MAX_TRANSFER_FILE_BYTES: u64 = 512 * 1024 * 1024;
pub const MAX_TRANSFER_TOTAL_BYTES: u64 = 2 * 1024 * 1024 * 1024;
pub const MAX_MANIFEST_BYTES: u64 = 16 * 1024 * 1024;
pub const MAX_PATH_DEPTH: usize = 12;

const KILN_DATA_ROOTS: [(&str, &str, bool); 5] = [
    ("kiln-characters", "kiln/data/characters", false),
    ("kiln-worlds", "kiln/data/worlds", true),
    ("kiln-worldtables", "kiln/data/worldtables/worlds", false),
    ("kiln-build-regions", "kiln/data/kiln.build/regions", false),
    ("kiln-terrain", "kiln/data/kiln.terrain", true),
];

/// How a file of `kiln/data/characters/items/` is named in an archive, beside the character's own record.
const ARCHIVED_ITEMS: &str = "items-";
/// How files of `kiln/data/kiln.build/transient/` and `kiln/data/spawn/` are named in an archive under
/// `kiln/data/kiln.build/regions/`: an earlier Kiln (33.x) refuses unknown folders, accepts these filenames in
/// `regions/`, and never reads them there. 1.0.0+ installs them into their own folders.
const ARCHIVED_TRANSIENT: &str = "transient-";
const ARCHIVED_SPAWN: &str = "spawn-";

/// A file name Kiln.Saves gives a character's item values: `<32 hex digits>.json` and its `.prev`.
fn is_character_items(name: &str) -> bool {
    name.strip_suffix(".prev")
        .unwrap_or(name)
        .strip_suffix(".json")
        .is_some_and(|id| id.len() == 32 && id.bytes().all(|b| b.is_ascii_hexdigit()))
}

/// The name in an archive of a file below `kiln/data/characters`; none: a file in a folder there that Kiln didn't write.
fn archived_character_rel(rel: &str) -> Option<String> {
    match rel.strip_prefix(CHARACTER_ITEMS) {
        Some(name) => is_character_items(name).then(|| format!("{ARCHIVED_ITEMS}{name}")),
        None => (!rel.contains('/')).then(|| rel.to_string()),
    }
}

/// The archive filename inside `kiln/data/kiln.build/regions/` for a world file in `kiln-transient` or `kiln-spawn`.
fn archived_world_file_rel(label: &str, name: &str) -> Option<String> {
    world_file_id(label, name)?;
    match label {
        WORLD_FILE_TRANSIENT => Some(format!("{ARCHIVED_TRANSIENT}{name}")),
        WORLD_FILE_SPAWN => Some(format!("{ARCHIVED_SPAWN}{name}")),
        _ => None,
    }
}

/// If a `kiln-build-regions` entry encodes a per-world file (`transient-<world>.bin/.log` or `spawn-<world>.json`),
/// returns `(world_file_label, live_filename)`.
fn installed_world_file(category: &str, rel: &str) -> Option<(&'static str, String)> {
    if category != "kiln-build-regions" {
        return None;
    }
    if let Some(name) = rel.strip_prefix(ARCHIVED_TRANSIENT)
        && world_file_id(WORLD_FILE_TRANSIENT, name).is_some()
    {
        return Some((WORLD_FILE_TRANSIENT, name.to_string()));
    }
    if let Some(name) = rel.strip_prefix(ARCHIVED_SPAWN)
        && world_file_id(WORLD_FILE_SPAWN, name).is_some()
    {
        return Some((WORLD_FILE_SPAWN, name.to_string()));
    }
    None
}

/// Parses the Windows-endian SV2C GUID at `+0x0C` from an in-memory header prefix.
#[cfg(feature = "zip")]
fn sv2c_guid_from_bytes(header: &[u8]) -> Option<String> {
    if header.len() < 28 || &header[..4] != b"SV2C" {
        return None;
    }
    let b = &header[12..28];
    if b.iter().all(|&x| x == 0) {
        return None;
    }
    Some(format!(
        "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{}-{}",
        b[3], b[2], b[1], b[0], b[5], b[4], b[7], b[6],
        hash::hex(&b[8..10]),
        hash::hex(&b[10..16])
    ))
}

/// Where a file of an archive goes below its folder in the game (the way back of [`archived_character_rel`]).
#[cfg(feature = "zip")]
fn installed_rel(category: &str, rel: &str) -> String {
    match rel.strip_prefix(ARCHIVED_ITEMS) {
        Some(name) if category == "kiln-characters" && is_character_items(name) => format!("{CHARACTER_ITEMS}{name}"),
        _ => rel.to_string(),
    }
}

const BLOCKED_EXTENSIONS: &[&str] = &[
    "exe", "dll", "so", "dylib", "asi", "pdb", "sys", "drv", "ocx", "scr", "com", "bat", "cmd", "ps1", "psm1",
    "psd1", "vbs", "vbe", "js", "jse", "mjs", "cjs", "wsf", "wsh", "sh", "bash", "zsh", "fish", "ksh", "csh",
    "py", "pyc", "pyo", "rb", "pl", "php", "jar", "class", "appimage", "deb", "rpm", "msi", "msix", "apk", "dmg",
    "pkg", "lnk", "url", "desktop", "reg", "inf", "hta", "cpl", "pif", "scf", "sct", "wsc", "msp", "mst", "chm",
    "gadget", "application", "command", "scpt", "elf",
];

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum TransferScope {
    #[default]
    KilnOnly,
    Full,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferProfileMeta {
    pub id: String,
    pub name: String,
    #[serde(default)]
    pub isolated_saves: bool,
    #[serde(default)]
    pub data_dir: DataDirMode,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferSummary {
    pub character_data_files: u32,
    pub character_data_bytes: u64,
    pub world_data_files: u32,
    pub world_data_bytes: u64,
    pub vanilla_save_files: u32,
    pub vanilla_save_bytes: u64,
    pub steam_cloud: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub profile: Option<TransferProfileMeta>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferEntry {
    pub category: String,
    pub dir: String,
    pub archive_path: String,
    pub rel: String,
    pub size: u64,
    pub sha256: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferManifest {
    pub format: u32,
    pub scope: TransferScope,
    pub created: String,
    pub source_os: String,
    pub source_platform: Platform,
    pub source_game_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kiln_version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub profile: Option<TransferProfileMeta>,
    pub files: u32,
    pub bytes: u64,
    pub manifest_sha256: String,
    pub entries: Vec<TransferEntry>,
    /// (1.0.0) Archive paths of per-world files (`kiln-transient`, `kiln-spawn`) carried in `entries` (empty `[]` when
    /// none existed at export). Absent (`None`) in transfers made by an earlier Kiln; import leaves live files as they are.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub world_files: Option<Vec<String>>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferExportResult {
    pub path: String,
    pub scope: TransferScope,
    pub files: u32,
    pub bytes: u64,
    pub archive_bytes: u64,
    pub character_data_files: u32,
    pub world_data_files: u32,
    pub vanilla_save_files: u32,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferInspectResult {
    pub format: u32,
    pub scope: TransferScope,
    pub created: String,
    pub source_os: String,
    pub source_platform: Platform,
    pub source_game_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kiln_version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub profile: Option<TransferProfileMeta>,
    pub total_files: u32,
    pub total_bytes: u64,
    pub character_data_files: u32,
    pub world_data_files: u32,
    pub vanilla_save_files: u32,
    pub overwrite_count: u32,
    pub overwrite_files: Vec<String>,
    pub steam_cloud_warning: bool,
    pub cross_platform: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferImportResult {
    pub scope: TransferScope,
    pub imported_files: u32,
    pub imported_bytes: u64,
    pub character_data_files: u32,
    pub world_data_files: u32,
    pub vanilla_save_files: u32,
    pub overwritten_files: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub backup_id: Option<String>,
    pub steam_cloud_warning: bool,
    /// True when the transfer had no `worldFiles` list (made by an earlier Kiln) and contained a world, so existing
    /// `kiln.build/transient` and `spawn` files were left as they are.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub world_files_omitted: bool,
    /// Host paths of live world files moved aside as `<name>.before-restore-<stamp>` during this import.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub world_files_aside: Vec<String>,
}

#[cfg_attr(not(feature = "zip"), allow(dead_code))]
#[derive(Debug, Clone, Copy)]
pub(crate) struct TransferLimits {
    pub max_entries: usize,
    pub max_file_bytes: u64,
    pub max_total_bytes: u64,
    pub max_manifest_bytes: u64,
}

impl Default for TransferLimits {
    fn default() -> Self {
        Self {
            max_entries: MAX_TRANSFER_ENTRIES,
            max_file_bytes: MAX_TRANSFER_FILE_BYTES,
            max_total_bytes: MAX_TRANSFER_TOTAL_BYTES,
            max_manifest_bytes: MAX_MANIFEST_BYTES,
        }
    }
}

// ---- path validation & classification ----

fn is_dangerous_extension(file_name: &str) -> bool {
    let low = file_name.to_ascii_lowercase();
    if low.ends_with(".kiln-tmp") || low.ends_with(".kiln-editor-lock") {
        return true;
    }
    let parts: Vec<&str> = low.split('.').collect();
    if parts.len() <= 1 {
        return false;
    }
    let last = *parts.last().unwrap_or(&"");
    if BLOCKED_EXTENSIONS.contains(&last) {
        return true;
    }
    if parts.len() >= 3 && matches!(last, "prev" | "bak" | "old" | "tmp") {
        let prev = parts[parts.len() - 2];
        if BLOCKED_EXTENSIONS.contains(&prev) {
            return true;
        }
    }
    false
}

fn is_os_leftover(norm: &str) -> bool {
    let base = norm.rsplit('/').next().unwrap_or(norm);
    norm == "__MACOSX"
        || norm.starts_with("__MACOSX/")
        || base.starts_with("._")
        || [".DS_Store", "Thumbs.db", "ehthumbs.db", "desktop.ini"]
            .iter()
            .any(|n| base.eq_ignore_ascii_case(n))
}

fn valid_save_dir_label(label: &str) -> bool {
    if label == "local" {
        return true;
    }
    if let Some(rest) = label.strip_prefix("local") {
        return !rest.is_empty() && rest.bytes().all(|b| b.is_ascii_digit());
    }
    if let Some(rest) = label.strip_prefix("steam-") {
        return !rest.is_empty() && rest.bytes().all(|b| b.is_ascii_digit());
    }
    false
}

/// Validates and normalizes an archive path (cross-platform `/` <-> `\`), rejecting traversal, drive letters,
/// absolute/UNC paths, NUL/control chars, Windows reserved device names, trailing dots/spaces, dotfiles, and OS leftovers.
pub(crate) fn normalize_transfer_path(raw: &str, marked_dir: bool) -> Result<(String, bool)> {
    let bad = |why: &str| Err(Error::new(ErrorCode::Refused, format!("unsafe path {raw:?} in save transfer: {why}")));
    if raw.is_empty() {
        return bad("empty path");
    }
    if raw.chars().any(|c| c.is_control() || matches!(c, ':' | '<' | '>' | '"' | '|' | '?' | '*')) {
        return bad("control character, NUL, drive/stream separator, or invalid filename character");
    }
    if raw.starts_with('/') || raw.starts_with('\\') {
        return bad("absolute or UNC path");
    }
    let dir_suffix = raw.ends_with('/') || raw.ends_with('\\');
    let is_dir = marked_dir || dir_suffix;
    let trimmed = raw.trim_end_matches(['/', '\\']);
    if trimmed.is_empty() {
        return bad("empty path");
    }
    let norm = trimmed.replace('\\', "/");
    let parts: Vec<&str> = norm.split('/').collect();
    if parts.len() > MAX_PATH_DEPTH {
        return bad("path is too deeply nested");
    }
    for part in &parts {
        if part.is_empty() || *part == "." || *part == ".." {
            return bad("empty, '.' or '..' segment");
        }
        if part.ends_with(['.', ' ']) {
            return bad("segment ending in a dot or space");
        }
        if part.starts_with('.') {
            return bad("hidden dotfile segment");
        }
        if windows_device(part) || crate::winpath::dos_device_name(part) {
            return bad("Windows reserved device name");
        }
    }
    if is_os_leftover(&norm) {
        return bad("system metadata leftover");
    }
    Ok((norm, is_dir))
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum TransferPathKind {
    Dir,
    Manifest,
    Kiln { category: String, rel: String },
    Save { dir_label: String, rel: String },
}

fn classify_transfer_path(norm: &str, is_dir: bool) -> Result<TransferPathKind> {
    if is_dir {
        let allowed_dir = norm == "kiln"
            || norm == "kiln/data"
            || norm == "kiln/data/characters"
            || norm == "kiln/data/worlds"
            || norm.starts_with("kiln/data/worlds/")
            || norm == "kiln/data/worldtables"
            || norm == "kiln/data/worldtables/worlds"
            || norm == "kiln/data/kiln.build"
            || norm == "kiln/data/kiln.build/regions"
            || norm == "kiln/data/kiln.terrain"
            || norm.starts_with("kiln/data/kiln.terrain/")
            || norm == "saves"
            || norm
                .strip_prefix("saves/")
                .is_some_and(|rest| {
                    let (label, sub) = match rest.split_once('/') {
                        Some((l, s)) => (l, Some(s)),
                        None => (rest, None),
                    };
                    if !valid_save_dir_label(label) {
                        return false;
                    }
                    match sub {
                        None => true,
                        Some(s) => label.starts_with("local") && s.split('/').count() <= 3,
                    }
                });
        if !allowed_dir {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("unexpected folder {norm:?} in save transfer archive"),
            ));
        }
        return Ok(TransferPathKind::Dir);
    }

    if norm == TRANSFER_MANIFEST {
        return Ok(TransferPathKind::Manifest);
    }

    for &(category, root_rel, recursive) in &KILN_DATA_ROOTS {
        let prefix = format!("{root_rel}/");
        if let Some(rel) = norm.strip_prefix(&prefix) {
            if !recursive && rel.contains('/') {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("unexpected subfolder inside {root_rel}: {norm:?}"),
                ));
            }
            let basename = rel.rsplit('/').next().unwrap_or(rel);
            if is_dangerous_extension(basename) {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("disallowed file type in save transfer archive: {norm:?}"),
                ));
            }
            return Ok(TransferPathKind::Kiln {
                category: category.to_string(),
                rel: rel.to_string(),
            });
        }
    }

    if let Some(rest) = norm.strip_prefix("saves/")
        && let Some((dir_label, rel)) = rest.split_once('/')
    {
        if !valid_save_dir_label(dir_label) {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("invalid save folder {dir_label:?} in transfer archive"),
            ));
        }
        if dir_label.starts_with("steam-") && rel.contains('/') {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("unexpected subfolder in Steam save folder: {norm:?}"),
            ));
        }
        if rel.split('/').count() > 4 {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("save path too deeply nested: {norm:?}"),
            ));
        }
        let basename = rel.rsplit('/').next().unwrap_or(rel);
        if is_dangerous_extension(basename) || classify_save_file(basename).is_none() {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("unexpected non-save file in save transfer archive: {norm:?}"),
            ));
        }
        return Ok(TransferPathKind::Save {
            dir_label: dir_label.to_string(),
            rel: rel.to_string(),
        });
    }

    Err(Error::new(
        ErrorCode::Refused,
        format!("unexpected file {norm:?} in save transfer archive"),
    ))
}

#[cfg(feature = "zip")]
fn compute_transfer_sha256(entries: &[TransferEntry]) -> String {
    let mut rows: Vec<(&str, &str, &str, &str, u64, &str)> = entries
        .iter()
        .map(|e| {
            (
                e.category.as_str(),
                e.dir.as_str(),
                e.archive_path.as_str(),
                e.rel.as_str(),
                e.size,
                e.sha256.as_str(),
            )
        })
        .collect();
    rows.sort();
    let mut buf = String::new();
    for (category, dir, archive_path, rel, size, sha) in rows {
        buf.push_str(&format!("{category}|{dir}|{archive_path}|{rel}|{size}|{sha}\n"));
    }
    hash::sha256_hex(buf.as_bytes())
}

#[cfg(feature = "zip")]
fn game_is_running(install: &GameInstall) -> Result<bool> {
    Ok(crate::proc::check_game(install)?.is_some())
}

fn active_profile_meta(dirs: &DataDirs, install: &GameInstall) -> Option<TransferProfileMeta> {
    let pid = active_profile(dirs, install)?;
    let p = crate::profile::get(dirs, &pid).ok()?;
    Some(TransferProfileMeta {
        id: p.id,
        name: p.name,
        isolated_saves: p.isolated_saves,
        data_dir: p.data_dir,
    })
}

/// Refuses symlinks, junctions, mount points, and non-storage Windows reparse points (WSL symlinks, DFS/NFS
/// referrals, AppExecLinks, AF_UNIX sockets, etc.) while allowing safe storage/cloud backing tags (OneDrive, dedup, WOF).
fn is_symlink_or_reparse(path: &Path, md: &std::fs::Metadata) -> bool {
    crate::util::is_link_path(path, md)
}

fn refuse_save_dir_ancestors(save_dir: &Path) -> Result<()> {
    let mut cur = Some(save_dir);
    for depth in 0..=2 {
        let Some(p) = cur else { break };
        if depth > 0 && p.parent().and_then(|g| g.parent()).is_none() {
            break;
        }
        match std::fs::symlink_metadata(p) {
            Ok(md) if is_symlink_or_reparse(p, &md) => {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("refusing symlinked save folder: {}", p.display()),
                ));
            }
            Ok(_) => {}
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(e.into()),
        }
        cur = p.parent();
    }
    Ok(())
}

#[cfg(feature = "zip")]
fn resolve_for_containment(p: &Path) -> Result<PathBuf> {
    let abs = std::path::absolute(p)?;
    let mut tail = Vec::new();
    let mut cur = abs.as_path();
    loop {
        match std::fs::symlink_metadata(cur) {
            Ok(_) => {
                let base = std::fs::canonicalize(cur).unwrap_or_else(|_| cur.to_path_buf());
                let mut out = crate::winpath::plain(base);
                for seg in tail.into_iter().rev() {
                    out.push(seg);
                }
                return Ok(out);
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                let Some(name) = cur.file_name() else {
                    return Ok(crate::winpath::plain(abs));
                };
                tail.push(name.to_os_string());
                cur = cur.parent().ok_or_else(|| Error::invalid("invalid destination path"))?;
            }
            Err(e) => return Err(e.into()),
        }
    }
}

#[cfg(feature = "zip")]
fn path_is_inside(candidate: &Path, dir: &Path) -> bool {
    let mut c_comps: Vec<String> = candidate
        .components()
        .map(|c| {
            let s = c.as_os_str().to_string_lossy();
            if cfg!(windows) { s.to_lowercase() } else { s.into_owned() }
        })
        .collect();
    let d_comps: Vec<String> = dir
        .components()
        .map(|c| {
            let s = c.as_os_str().to_string_lossy();
            if cfg!(windows) { s.to_lowercase() } else { s.into_owned() }
        })
        .collect();
    if c_comps.len() < d_comps.len() {
        return false;
    }
    c_comps.truncate(d_comps.len());
    c_comps == d_comps
}

#[cfg(feature = "zip")]
fn refuse_export_destination(install: &GameInstall, saves: &[SaveDir], out_path: &Path) -> Result<()> {
    if let Ok(md) = std::fs::symlink_metadata(out_path)
        && is_symlink_or_reparse(out_path, &md)
    {
        return Err(Error::new(
            ErrorCode::Refused,
            format!("refusing to export through a symlinked path: {}", out_path.display()),
        ));
    }
    let resolved_out = resolve_for_containment(out_path)?;
    let kiln_dir = resolve_for_containment(&install.path.join(crate::paths::game::KILN))?;
    if path_is_inside(&resolved_out, &kiln_dir) {
        return Err(Error::new(
            ErrorCode::Refused,
            "Cannot export a save transfer zip inside the game's kiln folder. Choose another folder.",
        ));
    }
    for d in saves {
        let save_root = resolve_for_containment(&d.path)?;
        if path_is_inside(&resolved_out, &save_root) {
            return Err(Error::new(
                ErrorCode::Refused,
                "Cannot export a save transfer zip inside an Enshrouded save folder. Choose another folder.",
            ));
        }
    }
    Ok(())
}

#[cfg(feature = "zip")]
fn settle_pending_profile_swap(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    running: &dyn Fn() -> Result<bool>,
) -> Result<()> {
    let jp = super::profile_saves::journal_path(dirs, &install.id);
    crate::engine_mods::refuse_symlink_path(&dirs.root, &jp)?;
    if jp.is_file() {
        let _ = super::profile_saves::recover_pending_locked(dirs, install, saves, running)?;
    }
    Ok(())
}

fn ensure_client_install(install: &GameInstall) -> Result<()> {
    if install.kind != GameKind::Client {
        return Err(Error::invalid(
            "Portable save transfers are only supported for Enshrouded client installations.",
        ));
    }
    crate::game::check_install_id(&install.id)
}

// ---- collecting live files safely ----

#[derive(Debug, Clone)]
struct ExportCandidate {
    category: String,
    #[cfg_attr(not(feature = "zip"), allow(dead_code))]
    dir: String,
    archive_path: String,
    #[cfg_attr(not(feature = "zip"), allow(dead_code))]
    rel: String,
    #[cfg_attr(not(feature = "zip"), allow(dead_code))]
    abs_path: PathBuf,
    size: u64,
    #[cfg_attr(not(feature = "zip"), allow(dead_code))]
    is_live_world_file: bool,
}

fn walk_export_dir(
    dir: &Path,
    prefix: &str,
    recursive: bool,
    out: &mut Vec<(String, PathBuf, u64)>,
) -> Result<()> {
    let rd = match std::fs::read_dir(dir) {
        Ok(rd) => rd,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(e) => return Err(e.into()),
    };
    let mut entries: Vec<_> = rd.collect::<std::io::Result<Vec<_>>>()?;
    entries.sort_by_key(|e| e.file_name());
    for e in entries {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.ends_with(".kiln-tmp") || name.ends_with(".kiln-editor-lock") {
            continue;
        }
        let path = e.path();
        let md = std::fs::symlink_metadata(&path)?;
        let ft = md.file_type();
        if is_symlink_or_reparse(&path, &md) {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("refusing symlinked path in save data: {}", path.display()),
            ));
        }
        let rel = if prefix.is_empty() {
            name.clone()
        } else {
            format!("{prefix}/{name}")
        };
        if is_os_leftover(&rel) {
            continue;
        }
        if ft.is_dir() {
            if recursive {
                walk_export_dir(&path, &rel, true, out)?;
            }
        } else if ft.is_file() {
            out.push((rel, path, md.len()));
        }
    }
    Ok(())
}

/// The files of `kiln/data/characters` under their names in an archive. `items-<character>.json` can also be there itself:
/// a Kiln before 1.0.0 put it there from a transfer. It goes along, unless the character has its values in `items/`.
fn archived_characters(files: Vec<(String, PathBuf, u64)>) -> Vec<(String, PathBuf, u64)> {
    let placed: BTreeSet<String> = files
        .iter()
        .filter(|(rel, ..)| rel.contains('/'))
        .filter_map(|(rel, ..)| archived_character_rel(rel))
        .map(|name| fold_name(&name))
        .collect();
    files
        .into_iter()
        .filter(|(rel, ..)| rel.contains('/') || !placed.contains(&fold_name(rel)))
        .filter_map(|(rel, path, size)| Some((archived_character_rel(&rel)?, path, size)))
        .collect()
}

fn collect_export_candidates(
    install: &GameInstall,
    saves: &[SaveDir],
    scope: TransferScope,
    limits: TransferLimits,
) -> Result<Vec<ExportCandidate>> {
    ensure_client_install(install)?;
    let mut out = Vec::new();
    let mut seen_folded = BTreeSet::new();
    let mut total_bytes: u64 = 0;

    let mut push_candidate = |c: ExportCandidate| -> Result<()> {
        let (norm, is_dir) = normalize_transfer_path(&c.archive_path, false)?;
        if is_dir || norm != c.archive_path {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("unsafe path {:?} in save data", c.archive_path),
            ));
        }
        classify_transfer_path(&norm, false)?;
        if !seen_folded.insert(fold_name(&norm)) {
            return Err(Error::new(
                ErrorCode::Conflict,
                format!("two save data files collide case-insensitively: {norm:?}"),
            ));
        }
        if out.len() >= limits.max_entries {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("save transfer exceeds maximum file count ({})", limits.max_entries),
            ));
        }
        if c.size > limits.max_file_bytes {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("file {:?} exceeds maximum single-file transfer size", c.archive_path),
            ));
        }
        total_bytes = total_bytes
            .checked_add(c.size)
            .filter(|&sum| sum <= limits.max_total_bytes)
            .ok_or_else(|| Error::new(ErrorCode::Refused, "save transfer exceeds maximum total transfer size"))?;
        out.push(c);
        Ok(())
    };

    // Collect live per-world files (kiln.build/transient and spawn) first so they take precedence over any
    // `transient-*` / `spawn-*` files an earlier 33.x import may have left inside `kiln/data/kiln.build/regions/`.
    let mut live_wf_names: BTreeSet<String> = BTreeSet::new();
    for (wf_label, wf_name, abs_path) in collect_world_files(Some(&install.path), &[], None, true)? {
        let Some(archived_rel) = archived_world_file_rel(&wf_label, &wf_name) else { continue };
        let md = std::fs::symlink_metadata(&abs_path)?;
        live_wf_names.insert(fold_name(&archived_rel));
        let archive_path = format!("kiln/data/kiln.build/regions/{archived_rel}");
        push_candidate(ExportCandidate {
            category: "kiln-build-regions".to_string(),
            dir: "kiln-build-regions".to_string(),
            archive_path,
            rel: archived_rel,
            abs_path,
            size: md.len(),
            is_live_world_file: true,
        })?;
    }

    for &(category, rel_root, recursive) in &KILN_DATA_ROOTS {
        let root = restore_path(&install.path, rel_root)?;
        crate::engine_mods::refuse_symlink_path(&install.path, &root)?;
        match std::fs::symlink_metadata(&root) {
            Ok(md) if is_symlink_or_reparse(&root, &md) => {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("refusing symlinked Kiln data folder: {}", root.display()),
                ));
            }
            Ok(md) if md.is_dir() => {
                let mut files = Vec::new();
                let characters = category == "kiln-characters";
                walk_export_dir(&root, "", recursive || characters, &mut files)?;
                if characters {
                    files = archived_characters(files);
                } else if category == "kiln-build-regions" {
                    files.retain(|(rel, ..)| {
                        !(installed_world_file(category, rel).is_some() && live_wf_names.contains(&fold_name(rel)))
                    });
                }
                for (rel, abs_path, size) in files {
                    let archive_path = format!("{rel_root}/{rel}");
                    push_candidate(ExportCandidate {
                        category: category.to_string(),
                        dir: category.to_string(),
                        archive_path,
                        rel,
                        abs_path,
                        size,
                        is_live_world_file: false,
                    })?;
                }
            }
            Ok(_) => {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("Kiln data path is not a folder: {}", root.display()),
                ));
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(e.into()),
        }
    }

    if scope == TransferScope::Full {
        for d in saves {
            if is_kiln_dir_label(&d.label) {
                continue;
            }
            if !valid_save_dir_label(&d.label) {
                continue;
            }
            refuse_save_dir_ancestors(&d.path)?;
            match std::fs::symlink_metadata(&d.path) {
                Ok(md) if is_symlink_or_reparse(&d.path, &md) => {
                    return Err(Error::new(
                        ErrorCode::Refused,
                        format!("refusing symlinked save folder: {}", d.path.display()),
                    ));
                }
                Ok(md) if md.is_dir() => {
                    let mut files = Vec::new();
                    walk_export_dir(&d.path, "", d.recursive, &mut files)?;
                    for (rel, abs_path, size) in files {
                        let basename = rel.rsplit('/').next().unwrap_or(&rel);
                        if classify_save_file(basename).is_none() {
                            continue;
                        }
                        let archive_path = format!("saves/{}/{rel}", d.label);
                        push_candidate(ExportCandidate {
                            category: "save".to_string(),
                            dir: d.label.clone(),
                            archive_path,
                            rel,
                            abs_path,
                            size,
                            is_live_world_file: false,
                        })?;
                    }
                }
                Ok(_) => {}
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(e) => return Err(e.into()),
            }
        }
    }

    out.sort_by(|a, b| a.archive_path.cmp(&b.archive_path));
    Ok(out)
}

#[cfg(feature = "zip")]
fn count_categories<'a>(entries: impl Iterator<Item = &'a str>) -> (u32, u32, u32) {
    let (mut chars, mut worlds, mut saves) = (0u32, 0u32, 0u32);
    for cat in entries {
        match cat {
            "kiln-characters" => chars += 1,
            "kiln-worlds" | "kiln-worldtables" | "kiln-build-regions" | "kiln-terrain" => worlds += 1,
            "save" => saves += 1,
            _ => {}
        }
    }
    (chars, worlds, saves)
}

pub fn transfer_summary_in(dirs: &DataDirs, install: &GameInstall, saves: &[SaveDir]) -> Result<TransferSummary> {
    let candidates = collect_export_candidates(install, saves, TransferScope::Full, TransferLimits::default())?;
    let mut character_data_files = 0u32;
    let mut character_data_bytes = 0u64;
    let mut world_data_files = 0u32;
    let mut world_data_bytes = 0u64;
    let mut vanilla_save_files = 0u32;
    let mut vanilla_save_bytes = 0u64;

    for c in &candidates {
        match c.category.as_str() {
            "kiln-characters" => {
                character_data_files += 1;
                character_data_bytes += c.size;
            }
            "kiln-worlds" | "kiln-worldtables" | "kiln-build-regions" | "kiln-terrain" => {
                world_data_files += 1;
                world_data_bytes += c.size;
            }
            "save" => {
                vanilla_save_files += 1;
                vanilla_save_bytes += c.size;
            }
            _ => {}
        }
    }

    let steam_cloud = saves.iter().any(|d| !is_kiln_dir_label(&d.label) && d.steam_id.is_some());
    Ok(TransferSummary {
        character_data_files,
        character_data_bytes,
        world_data_files,
        world_data_bytes,
        vanilla_save_files,
        vanilla_save_bytes,
        steam_cloud,
        profile: active_profile_meta(dirs, install),
    })
}

pub fn transfer_summary(dirs: &DataDirs, install: &GameInstall) -> Result<TransferSummary> {
    transfer_summary_with_roots(dirs, install, &steam::roots().unwrap_or_default())
}

pub fn transfer_summary_with_roots(
    dirs: &DataDirs,
    install: &GameInstall,
    roots: &[SteamRoot],
) -> Result<TransferSummary> {
    transfer_summary_in(dirs, install, &save_dirs_in(install, roots))
}

// ---- export ----

#[cfg(feature = "zip")]
fn zip_options_for_size(size: u64) -> zip::write::SimpleFileOptions {
    zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Deflated)
        .system(zip::System::Unix)
        .unix_permissions(0o644)
        .large_file(size >= u32::MAX as u64)
}

#[cfg(feature = "zip")]
pub fn export_transfer(
    dirs: &DataDirs,
    install: &GameInstall,
    out_path: &Path,
    scope: TransferScope,
) -> Result<TransferExportResult> {
    export_transfer_with_roots(dirs, install, &steam::roots().unwrap_or_default(), out_path, scope)
}

#[cfg(feature = "zip")]
pub fn export_transfer_with_roots(
    dirs: &DataDirs,
    install: &GameInstall,
    roots: &[SteamRoot],
    out_path: &Path,
    scope: TransferScope,
) -> Result<TransferExportResult> {
    let saves = save_dirs_in(install, roots);
    export_transfer_in(dirs, install, &saves, out_path, scope, &|| game_is_running(install))
}

#[cfg(feature = "zip")]
pub fn export_transfer_in(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    out_path: &Path,
    scope: TransferScope,
    running: &dyn Fn() -> Result<bool>,
) -> Result<TransferExportResult> {
    use sha2::Digest as _;
    use std::io::{Read, Write};
    use std::sync::atomic::{AtomicU64, Ordering};

    ensure_client_install(install)?;
    if out_path.as_os_str().is_empty() {
        return Err(Error::invalid("Choose a destination .zip path."));
    }
    let _lock = backup_lock(dirs, install)?;
    let _core = new_build_lock(&install.path)?;
    if running()? {
        return Err(Error::new(
            ErrorCode::GameRunning,
            "Quit Enshrouded before exporting save data.",
        ));
    }
    settle_pending_profile_swap(dirs, install, saves, running)?;
    refuse_export_destination(install, saves, out_path)?;

    let limits = TransferLimits::default();
    let candidates = collect_export_candidates(install, saves, scope, limits)?;
    if candidates.is_empty() {
        return Err(Error::not_found(match scope {
            TransferScope::KilnOnly => "No Kiln character or world mod data found to export.",
            TransferScope::Full => "No Enshrouded saves or Kiln mod data found to export.",
        }));
    }

    let parent = out_path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .ok_or_else(|| Error::invalid("Destination path must include a parent folder."))?;
    std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating export folder"))?;

    static SEQ: AtomicU64 = AtomicU64::new(0);
    let n = SEQ.fetch_add(1, Ordering::Relaxed);
    let tmp = crate::util::with_suffix(out_path, &format!(".{}.{n}.kiln-tmp", std::process::id()));
    let f = std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&tmp)
        .map_err(crate::util::io_at(&tmp, "creating transfer zip"))?;
    let zerr = |e: zip::result::ZipError| Error::new(ErrorCode::Io, format!("{}: {e}", out_path.display()));
    let mut writer = zip::ZipWriter::new(std::io::BufWriter::new(f));

    let write_res = (|| -> Result<TransferManifest> {
        let mut entries = Vec::with_capacity(candidates.len());
        let mut copied_wf = Vec::new();
        let mut world_file_paths = Vec::new();
        let mut total_bytes: u64 = 0;
        let mut buf = vec![0u8; 64 * 1024];

        for (_ci, c) in candidates.iter().enumerate() {
            #[cfg(test)]
            super::tests::check_fault(super::tests::RestoreStep::BackupWrite(_ci))?;
            let src_md = std::fs::symlink_metadata(&c.abs_path)?;
            if is_symlink_or_reparse(&c.abs_path, &src_md) || !src_md.file_type().is_file() {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("source path is not a regular file: {}", c.abs_path.display()),
                ));
            }
            writer
                .start_file(c.archive_path.as_str(), zip_options_for_size(c.size))
                .map_err(zerr)?;
            let mut src = std::fs::File::open(&c.abs_path).map_err(crate::util::io_at(&c.abs_path, "reading"))?;
            let mut hasher = sha2::Sha256::new();
            let mut actual_size: u64 = 0;
            loop {
                let n = src
                    .read(&mut buf)
                    .map_err(crate::util::io_at(&c.abs_path, "reading"))?;
                if n == 0 {
                    break;
                }
                actual_size = actual_size.saturating_add(n as u64);
                if actual_size > limits.max_file_bytes {
                    return Err(Error::new(
                        ErrorCode::Refused,
                        format!("file {} exceeds transfer limit", c.archive_path),
                    ));
                }
                hasher.update(&buf[..n]);
                writer.write_all(&buf[..n])?;
            }
            if actual_size != c.size {
                return Err(Error::new(
                    ErrorCode::Conflict,
                    format!("{} changed while exporting; export aborted.", c.archive_path),
                ));
            }
            total_bytes = total_bytes
                .checked_add(actual_size)
                .filter(|&sum| sum <= limits.max_total_bytes)
                .ok_or_else(|| Error::new(ErrorCode::Refused, "save transfer exceeds total byte limit"))?;
            let sha256 = hash::hex(hasher.finalize().as_slice());
            if let Some((wf_label, wf_name)) = installed_world_file(&c.category, &c.rel) {
                world_file_paths.push(c.archive_path.clone());
                if c.is_live_world_file && wf_label == WORLD_FILE_TRANSIENT {
                    copied_wf.push((wf_label.to_string(), wf_name, c.abs_path.clone(), actual_size, sha256.clone()));
                }
            }
            entries.push(TransferEntry {
                category: c.category.clone(),
                dir: c.dir.clone(),
                archive_path: c.archive_path.clone(),
                rel: c.rel.clone(),
                size: actual_size,
                sha256,
            });
        }

        verify_transient_pairs(&copied_wf)?;

        let manifest_sha256 = compute_transfer_sha256(&entries);
        let manifest = TransferManifest {
            format: TRANSFER_FORMAT,
            scope,
            created: rfc3339(SystemTime::now()),
            source_os: std::env::consts::OS.to_string(),
            source_platform: install.platform,
            source_game_id: install.id.clone(),
            kiln_version: Some(crate::version().to_string()),
            profile: active_profile_meta(dirs, install),
            files: entries.len() as u32,
            bytes: total_bytes,
            manifest_sha256,
            entries,
            world_files: Some(world_file_paths),
        };
        let mut manifest_json = serde_json::to_vec_pretty(&manifest)?;
        manifest_json.push(b'\n');
        writer
            .start_file(TRANSFER_MANIFEST, zip_options_for_size(manifest_json.len() as u64))
            .map_err(zerr)?;
        writer.write_all(&manifest_json)?;

        let mut inner = writer.finish().map_err(zerr)?;
        inner.flush()?;
        inner
            .into_inner()
            .map_err(|e| Error::from(e.into_error()))?
            .sync_all()?;
        Ok(manifest)
    })();

    let manifest = match write_res {
        Ok(m) => m,
        Err(e) => {
            #[cfg(test)]
            if super::tests::is_power_cut(&e) {
                return Err(e);
            }
            let _ = std::fs::remove_file(&tmp);
            return Err(e);
        }
    };

    if running()? {
        let _ = std::fs::remove_file(&tmp);
        return Err(Error::new(
            ErrorCode::GameRunning,
            "Enshrouded started while exporting; export canceled.",
        ));
    }

    let publish_res = (|| -> Result<()> {
        #[cfg(test)]
        super::tests::check_fault(super::tests::RestoreStep::BackupPublish)?;
        crate::util::rename_replace_new(&tmp, out_path)
    })();
    if let Err(e) = publish_res {
        #[cfg(test)]
        if super::tests::is_power_cut(&e) {
            return Err(e);
        }
        let _ = std::fs::remove_file(&tmp);
        return Err(e);
    }

    let archive_bytes = std::fs::metadata(out_path).map(|m| m.len()).unwrap_or(0);
    let (character_data_files, world_data_files, vanilla_save_files) =
        count_categories(manifest.entries.iter().map(|e| e.category.as_str()));

    Ok(TransferExportResult {
        path: out_path.display().to_string(),
        scope,
        files: manifest.files,
        bytes: manifest.bytes,
        archive_bytes,
        character_data_files,
        world_data_files,
        vanilla_save_files,
    })
}

#[cfg(not(feature = "zip"))]
pub fn export_transfer(
    _dirs: &DataDirs,
    _install: &GameInstall,
    _out_path: &Path,
    _scope: TransferScope,
) -> Result<TransferExportResult> {
    Err(Error::new(
        ErrorCode::Unsupported,
        "kiln-manage was built without the zip feature",
    ))
}

#[cfg(not(feature = "zip"))]
pub fn export_transfer_with_roots(
    _dirs: &DataDirs,
    _install: &GameInstall,
    _roots: &[SteamRoot],
    _out_path: &Path,
    _scope: TransferScope,
) -> Result<TransferExportResult> {
    Err(Error::new(
        ErrorCode::Unsupported,
        "kiln-manage was built without the zip feature",
    ))
}

#[cfg(not(feature = "zip"))]
pub fn export_transfer_in(
    _dirs: &DataDirs,
    _install: &GameInstall,
    _saves: &[SaveDir],
    _out_path: &Path,
    _scope: TransferScope,
    _running: &dyn Fn() -> Result<bool>,
) -> Result<TransferExportResult> {
    Err(Error::new(
        ErrorCode::Unsupported,
        "kiln-manage was built without the zip feature",
    ))
}

// ---- inspect & import ----

#[cfg(feature = "zip")]
fn resolve_transfer_save_dir<'a>(saves: &'a [SaveDir], source_dir_label: &str) -> Result<&'a SaveDir> {
    let candidates: Vec<&SaveDir> = saves.iter().filter(|d| !is_kiln_dir_label(&d.label)).collect();
    if let Some(d) = candidates.iter().copied().find(|d| d.label == source_dir_label) {
        return Ok(d);
    }
    if source_dir_label.starts_with("steam-") {
        if let Some(d) = candidates.iter().copied().find(|d| d.steam_id.is_some()) {
            return Ok(d);
        }
    } else if source_dir_label.starts_with("local")
        && let Some(d) = candidates.iter().copied().find(|d| d.steam_id.is_none())
    {
        return Ok(d);
    }
    candidates.into_iter().next().ok_or_else(|| {
        Error::new(
            ErrorCode::Refused,
            "No Enshrouded save folder was found. Launch Enshrouded once to initialize its save folder, close it, and import again.",
        )
    })
}

/// Discovers target SaveDirs on the current host, including wipe-recovery candidates when `remote/` or
/// `Saved Games/keen games/Enshrouded` hasn't been created yet (only when an existing Steam user or Saved Games parent exists).
#[cfg(feature = "zip")]
fn discover_target_save_dirs(
    install: &GameInstall,
    roots: &[SteamRoot],
    entries: &[TransferEntry],
) -> Vec<SaveDir> {
    let mut dirs = save_dirs_in(install, roots);
    let has_steam = dirs.iter().any(|d| !is_kiln_dir_label(&d.label) && d.steam_id.is_some());
    let has_local = dirs.iter().any(|d| !is_kiln_dir_label(&d.label) && d.steam_id.is_none());

    let wanted_steam_ids: Vec<&str> = entries
        .iter()
        .filter(|e| e.category == "save")
        .filter_map(|e| e.dir.strip_prefix("steam-"))
        .collect();
    let wants_local = entries.iter().any(|e| e.category == "save" && e.dir.starts_with("local"));

    if !has_steam && !wanted_steam_ids.is_empty() {
        let preferred_roots: Vec<SteamRoot> =
            match install.library.as_deref().and_then(|l| steam::root_of_library(roots, l)) {
                Some(r) => vec![r],
                None => roots.to_vec(),
            };
        let mut user_dirs: Vec<(String, PathBuf)> = Vec::new();
        for r in &preferred_roots {
            let userdata = r.path.join("userdata");
            if std::fs::symlink_metadata(&userdata).is_ok_and(|md| is_symlink_or_reparse(&userdata, &md)) {
                continue;
            }
            for e in std::fs::read_dir(&userdata).into_iter().flatten().flatten() {
                let p = e.path();
                let Some(uid) = p.file_name().and_then(|n| n.to_str()) else {
                    continue;
                };
                if uid.bytes().all(|b| b.is_ascii_digit())
                    && std::fs::symlink_metadata(&p).is_ok_and(|md| !is_symlink_or_reparse(&p, &md) && md.is_dir())
                {
                    user_dirs.push((uid.to_string(), p));
                }
            }
        }
        user_dirs.sort_by(|a, b| a.0.cmp(&b.0));

        if let Some((uid, user_dir)) = user_dirs
            .iter()
            .find(|(uid, _)| wanted_steam_ids.contains(&uid.as_str()))
            .or_else(|| (user_dirs.len() == 1).then(|| &user_dirs[0]))
        {
            dirs.push(SaveDir {
                label: format!("steam-{uid}"),
                path: user_dir.join(install.app_id.to_string()).join("remote"),
                steam_id: Some(uid.clone()),
                recursive: false,
            });
        }
    }

    if !has_local
        && wants_local
        && let Some(local) = local_settings_dirs(install).into_iter().next()
    {
        let parent_ok = local.parent().is_some_and(|p| p.is_dir());
        let saved_games_ok = local
            .parent()
            .and_then(|p| p.parent())
            .is_some_and(|sg| sg.is_dir());
        if parent_ok || saved_games_ok {
            dirs.push(SaveDir {
                label: "local".into(),
                path: local,
                steam_id: None,
                recursive: true,
            });
        }
    }

    dirs
}

#[cfg(feature = "zip")]
struct VerifiedArchive {
    manifest: TransferManifest,
    /// `(entry, zip_index, staged_path, sv2c_header_prefix)`
    files: Vec<(TransferEntry, usize, Option<PathBuf>, Vec<u8>)>,
}

#[cfg(feature = "zip")]
fn read_and_verify_zip(
    zip_path: &Path,
    stage_dir: Option<&Path>,
    limits: TransferLimits,
) -> Result<VerifiedArchive> {
    use sha2::Digest as _;
    use std::io::{Read, Seek, SeekFrom, Write};

    let md = std::fs::metadata(zip_path).map_err(crate::util::io_at(zip_path, "reading save transfer"))?;
    if !md.is_file() {
        return Err(Error::invalid(format!(
            "save transfer path is not a file: {}",
            zip_path.display()
        )));
    }

    let mut headers = std::fs::File::open(zip_path).map_err(crate::util::io_at(zip_path, "opening save transfer"))?;
    let zerr = |e: zip::result::ZipError| Error::new(ErrorCode::Parse, format!("{}: {e}", zip_path.display()));
    let mut zip = zip::ZipArchive::new(headers.try_clone()?).map_err(zerr)?;

    if zip.is_empty() {
        return Err(Error::new(ErrorCode::Schema, "save transfer archive is empty"));
    }
    if zip.len() > limits.max_entries {
        return Err(Error::new(
            ErrorCode::Refused,
            format!("save transfer archive has too many entries (limit: {})", limits.max_entries),
        ));
    }
    if zip.has_duplicate_names() || zip.has_overlapping_entries().map_err(zerr)? {
        return Err(Error::new(
            ErrorCode::Refused,
            "save transfer archive has duplicate or overlapping zip entries",
        ));
    }

    struct ScannedZipEntry {
        index: usize,
        norm: String,
        kind: TransferPathKind,
        declared_size: u64,
    }

    let zip_len = zip.len();
    let mut folded_names: BTreeMap<String, bool> = BTreeMap::new();
    let mut file_entries: Vec<ScannedZipEntry> = Vec::new();
    let mut manifest_entry: Option<(usize, u64)> = None;
    let mut total_declared: u64 = 0;

    for i in 0..zip_len {
        let entry = zip.by_index_raw(i).map_err(zerr)?;
        if entry.is_symlink() {
            return Err(Error::new(
                ErrorCode::Refused,
                "symlink entry is not allowed in a save transfer archive",
            ));
        }
        if let Some(m) = entry.unix_mode() {
            let fmt = m & 0o170000;
            if !matches!(fmt, 0 | 0o100000 | 0o040000) {
                return Err(Error::new(
                    ErrorCode::Refused,
                    "special file or link entry is not allowed in a save transfer archive",
                ));
            }
        }
        if entry.encrypted() || !matches!(entry.compression(), zip::CompressionMethod::Stored | zip::CompressionMethod::Deflated) {
            return Err(Error::new(
                ErrorCode::Refused,
                "encrypted or unsupported compression entry in save transfer archive",
            ));
        }

        // Check central directory external attributes for Windows reparse points (0x400)
        headers.seek(SeekFrom::Start(entry.central_header_start() + 38))?;
        let mut attrs = [0u8; 4];
        headers.read_exact(&mut attrs)?;
        if u32::from_le_bytes(attrs) & 0x400 != 0 {
            return Err(Error::new(
                ErrorCode::Refused,
                "reparse point entry is not allowed in a save transfer archive",
            ));
        }

        // Check local file header against central directory entry to stop header-mismatch smuggling
        headers.seek(SeekFrom::Start(entry.header_start()))?;
        let mut local = [0u8; 30];
        headers.read_exact(&mut local)?;
        if &local[..4] != b"PK\x03\x04" {
            return Err(Error::new(ErrorCode::Parse, "invalid local zip header"));
        }
        let word = |off: usize| u16::from_le_bytes([local[off], local[off + 1]]);
        let dword = |off: usize| u32::from_le_bytes(local[off..off + 4].try_into().unwrap());
        let mut raw_local_name = vec![0u8; word(26) as usize];
        headers.read_exact(&mut raw_local_name)?;
        let size_matches = |size: u32, expected: u64| size == u32::MAX || u64::from(size) == expected;
        let compression_matches = matches!(
            (word(8), entry.compression()),
            (0, zip::CompressionMethod::Stored) | (8, zip::CompressionMethod::Deflated)
        );
        let descriptors_ok = word(6) & 8 != 0
            || (dword(14) == entry.crc32()
                && size_matches(dword(18), entry.compressed_size())
                && size_matches(dword(22), entry.size()));
        if raw_local_name != entry.name_raw()
            || word(6) != entry.flags().as_u16()
            || word(6) & 0x41 != 0
            || !compression_matches
            || !descriptors_ok
        {
            return Err(Error::new(
                ErrorCode::Refused,
                "inconsistent or encrypted local zip entry header",
            ));
        }

        if i + 1 == zip_len {
            headers.seek(SeekFrom::Start(entry.central_header_start() + 28))?;
            let mut lengths = [0u8; 6];
            headers.read_exact(&mut lengths)?;
            let variable: i64 = lengths
                .chunks_exact(2)
                .map(|b| i64::from(u16::from_le_bytes([b[0], b[1]])))
                .sum();
            headers.seek(SeekFrom::Current(12 + variable))?;
            let mut end = [0u8; 4];
            headers.read_exact(&mut end)?;
            if &end != b"PK\x05\x06" && &end != b"PK\x06\x06" {
                return Err(Error::new(
                    ErrorCode::Parse,
                    "save transfer zip central directory entry count mismatch",
                ));
            }
        }

        let raw_name = entry.name().map_err(zerr)?.to_string();
        let (norm, is_dir) = normalize_transfer_path(&raw_name, entry.is_dir())?;
        if folded_names.insert(fold_name(&norm), is_dir).is_some() {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("duplicate or case-colliding zip entry: {norm:?}"),
            ));
        }

        let kind = classify_transfer_path(&norm, is_dir)?;
        if is_dir {
            continue;
        }

        let declared = entry.size();
        match kind {
            TransferPathKind::Manifest => {
                if declared > limits.max_manifest_bytes {
                    return Err(Error::new(
                        ErrorCode::Refused,
                        format!("{TRANSFER_MANIFEST} exceeds maximum manifest size"),
                    ));
                }
                manifest_entry = Some((i, declared));
            }
            TransferPathKind::Kiln { .. } | TransferPathKind::Save { .. } => {
                if declared > limits.max_file_bytes {
                    return Err(Error::new(
                        ErrorCode::Refused,
                        format!("{norm:?} exceeds maximum single-file size"),
                    ));
                }
                total_declared = total_declared
                    .checked_add(declared)
                    .filter(|&s| s <= limits.max_total_bytes)
                    .ok_or_else(|| Error::new(ErrorCode::Refused, "save transfer archive exceeds maximum total size"))?;
                file_entries.push(ScannedZipEntry {
                    index: i,
                    norm,
                    kind,
                    declared_size: declared,
                });
            }
            TransferPathKind::Dir => {}
        }
    }

    for (key, is_dir) in &folded_names {
        if !is_dir {
            let prefix = format!("{key}/");
            if folded_names
                .range(prefix.clone()..)
                .next()
                .is_some_and(|(other, _)| other.starts_with(&prefix))
            {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("zip entry is both file and folder: {key:?}"),
                ));
            }
        }
    }

    let (manifest_idx, manifest_declared) = manifest_entry.ok_or_else(|| {
        Error::new(
            ErrorCode::Schema,
            format!("not a Kiln save transfer archive (missing {TRANSFER_MANIFEST})"),
        )
    })?;

    // Read and verify manifest bytes (bounded)
    let manifest: TransferManifest = {
        let m_entry = zip.by_index(manifest_idx).map_err(zerr)?;
        let mut bytes = Vec::new();
        m_entry
            .take(limits.max_manifest_bytes.saturating_add(1))
            .read_to_end(&mut bytes)?;
        if bytes.len() as u64 > limits.max_manifest_bytes || bytes.len() as u64 != manifest_declared {
            return Err(Error::new(
                ErrorCode::Refused,
                format!("{TRANSFER_MANIFEST} actual size does not match archive header"),
            ));
        }
        serde_json::from_slice(&bytes)
            .map_err(|e| Error::new(ErrorCode::Parse, format!("invalid {TRANSFER_MANIFEST}: {e}")))?
    };

    if manifest.format != TRANSFER_FORMAT {
        return Err(Error::new(
            ErrorCode::Unsupported,
            format!(
                "unsupported save transfer format {} (this Kiln reads format {TRANSFER_FORMAT})",
                manifest.format
            ),
        ));
    }
    if manifest.entries.is_empty() {
        return Err(Error::new(
            ErrorCode::Schema,
            "save transfer manifest lists no files",
        ));
    }
    if manifest.files as usize != manifest.entries.len() {
        return Err(Error::new(
            ErrorCode::Schema,
            "save transfer manifest file count mismatch",
        ));
    }
    let expected_sum: u64 = manifest
        .entries
        .iter()
        .try_fold(0u64, |acc, e| acc.checked_add(e.size))
        .ok_or_else(|| Error::new(ErrorCode::Schema, "manifest byte count overflow"))?;
    if expected_sum != manifest.bytes || expected_sum > limits.max_total_bytes {
        return Err(Error::new(
            ErrorCode::Schema,
            "save transfer manifest total byte count mismatch or exceeds limit",
        ));
    }
    let expected_digest = compute_transfer_sha256(&manifest.entries);
    if !manifest.manifest_sha256.eq_ignore_ascii_case(&expected_digest) {
        return Err(Error::new(
            ErrorCode::HashMismatch,
            "save transfer manifest checksum mismatch",
        ));
    }

    let mut manifest_map: BTreeMap<String, &TransferEntry> = BTreeMap::new();
    for e in &manifest.entries {
        if e.archive_path.contains('\\') || e.rel.contains('\\') {
            return Err(Error::new(
                ErrorCode::Schema,
                format!("non-portable path separator in {TRANSFER_MANIFEST}: {:?}", e.archive_path),
            ));
        }
        let (norm, is_dir) = normalize_transfer_path(&e.archive_path, false)?;
        if is_dir || norm != e.archive_path {
            return Err(Error::new(
                ErrorCode::Schema,
                format!("unsafe archivePath in {TRANSFER_MANIFEST}: {:?}", e.archive_path),
            ));
        }
        match classify_transfer_path(&norm, false)? {
            TransferPathKind::Kiln { category, rel } => {
                if e.category != category || e.dir != category || e.rel != rel {
                    return Err(Error::new(
                        ErrorCode::Schema,
                        format!("manifest metadata mismatch for {:?}", e.archive_path),
                    ));
                }
            }
            TransferPathKind::Save { dir_label, rel } => {
                if manifest.scope != TransferScope::Full {
                    return Err(Error::new(
                        ErrorCode::Refused,
                        "kiln-only transfer cannot contain vanilla Enshrouded save files",
                    ));
                }
                if e.category != "save" || e.dir != dir_label || e.rel != rel {
                    return Err(Error::new(
                        ErrorCode::Schema,
                        format!("manifest save metadata mismatch for {:?}", e.archive_path),
                    ));
                }
            }
            TransferPathKind::Manifest | TransferPathKind::Dir => {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("invalid manifest entry path {:?}", e.archive_path),
                ));
            }
        }
        if manifest_map.insert(norm, e).is_some() {
            return Err(Error::new(
                ErrorCode::Schema,
                format!("duplicate entry in {TRANSFER_MANIFEST}: {:?}", e.archive_path),
            ));
        }
    }

    if let Some(wf) = &manifest.world_files {
        let mut declared_wf = BTreeSet::new();
        for p in wf {
            if p.contains('\\') {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("non-portable path separator in {TRANSFER_MANIFEST} worldFiles: {p:?}"),
                ));
            }
            let (norm, is_dir) = normalize_transfer_path(p, false)?;
            if is_dir || norm != *p {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("unsafe worldFiles entry in {TRANSFER_MANIFEST}: {p:?}"),
                ));
            }
            if !declared_wf.insert(norm) {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("duplicate worldFiles entry in {TRANSFER_MANIFEST}: {p:?}"),
                ));
            }
        }
        let expected_wf: BTreeSet<String> = manifest
            .entries
            .iter()
            .filter(|e| installed_world_file(&e.category, &e.rel).is_some())
            .map(|e| e.archive_path.clone())
            .collect();
        if declared_wf != expected_wf {
            return Err(Error::new(
                ErrorCode::Schema,
                format!("{TRANSFER_MANIFEST} worldFiles does not match the world file entries in the archive"),
            ));
        }
    }

    // Stream every file entry (decompressing + verifying CRC32 + SHA256 + strict decompression bomb cap)
    let mut verified_files = Vec::with_capacity(file_entries.len());
    let mut seen_manifest_paths = BTreeSet::new();
    let mut total_actual: u64 = 0;
    let mut buf = vec![0u8; 64 * 1024];

    for scanned in file_entries {
        let Some(&m_entry) = manifest_map.get(&scanned.norm) else {
            return Err(Error::new(
                ErrorCode::Schema,
                format!("archive file {:?} is not listed in {TRANSFER_MANIFEST}", scanned.norm),
            ));
        };
        if matches!(scanned.kind, TransferPathKind::Save { .. }) && manifest.scope != TransferScope::Full {
            return Err(Error::new(
                ErrorCode::Refused,
                "kiln-only transfer cannot contain vanilla Enshrouded save files",
            ));
        }
        if scanned.declared_size != m_entry.size {
            return Err(Error::new(
                ErrorCode::HashMismatch,
                format!("{} declared size differs from manifest", scanned.norm),
            ));
        }

        let staged_path = stage_dir.map(|d| d.join(format!("{}.part", scanned.index)));
        let mut out_file = match &staged_path {
            Some(p) => Some(std::fs::OpenOptions::new().write(true).create_new(true).open(p)?),
            None => None,
        };

        let mut entry = zip.by_index(scanned.index).map_err(zerr)?;
        let allowance = limits
            .max_file_bytes
            .min(limits.max_total_bytes.saturating_sub(total_actual));
        let cap = allowance.min(scanned.declared_size);
        let mut reader = entry.by_ref().take(cap.saturating_add(1));
        let mut hasher = sha2::Sha256::new();
        let mut actual_size: u64 = 0;
        let mut header_prefix: Vec<u8> = Vec::new();

        loop {
            let n = reader
                .read(&mut buf)
                .map_err(|e| Error::new(ErrorCode::Parse, format!("reading {}: {e}", scanned.norm)))?;
            if n == 0 {
                break;
            }
            actual_size = actual_size.saturating_add(n as u64);
            if actual_size > allowance || actual_size > scanned.declared_size {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!(
                        "{} exceeds declared size or transfer decompression limits",
                        scanned.norm
                    ),
                ));
            }
            if matches!(scanned.kind, TransferPathKind::Save { .. }) && header_prefix.len() < 48 {
                let take = (48 - header_prefix.len()).min(n);
                header_prefix.extend_from_slice(&buf[..take]);
            }
            hasher.update(&buf[..n]);
            if let Some(f) = out_file.as_mut() {
                f.write_all(&buf[..n])?;
            }
        }
        if let Some(f) = out_file.as_mut() {
            f.sync_all()?;
        }
        if actual_size != scanned.declared_size || actual_size != m_entry.size {
            return Err(Error::new(
                ErrorCode::HashMismatch,
                format!("{} size mismatch in archive", scanned.norm),
            ));
        }
        let got_sha = hash::hex(hasher.finalize().as_slice());
        if !got_sha.eq_ignore_ascii_case(&m_entry.sha256) {
            return Err(Error::new(
                ErrorCode::HashMismatch,
                format!("{} failed SHA-256 verification", scanned.norm),
            ));
        }

        total_actual = total_actual.saturating_add(actual_size);
        seen_manifest_paths.insert(scanned.norm);
        verified_files.push((m_entry.clone(), scanned.index, staged_path, header_prefix));
    }

    if let Some(missing) = manifest_map.keys().find(|p| !seen_manifest_paths.contains(*p)) {
        return Err(Error::new(
            ErrorCode::Schema,
            format!("{} is listed in {TRANSFER_MANIFEST} but missing from the archive", missing),
        ));
    }

    Ok(VerifiedArchive {
        manifest,
        files: verified_files,
    })
}

#[cfg(feature = "zip")]
struct PlannedImport {
    manifest: TransferManifest,
    /// `(staged_or_dummy_src, target_path, entry, keep_aside)`
    items: Vec<(Option<PathBuf>, PathBuf, TransferEntry, bool)>,
    asides: Vec<PathBuf>,
    overwrite_files: Vec<String>,
    steam_cloud_warning: bool,
    world_files_omitted: bool,
}

#[cfg(feature = "zip")]
fn build_import_plan(
    install: &GameInstall,
    saves: &[SaveDir],
    verified: VerifiedArchive,
) -> Result<PlannedImport> {
    ensure_client_install(install)?;

    let mut items = Vec::with_capacity(verified.files.len());
    let mut asides = Vec::new();
    let mut overwrite_files = Vec::new();
    let mut targets = BTreeSet::new();
    let mut transfer_worlds = BTreeSet::new();
    let mut transient_worlds = BTreeSet::new();
    let mut has_world_entry = false;
    let mut steam_cloud_warning = false;

    for (entry, _idx, staged, header_prefix) in verified.files {
        let mut keep_aside = false;
        let mut display_overwrite = entry.archive_path.clone();
        let target = if let Some((wf_label, wf_name)) = installed_world_file(&entry.category, &entry.rel) {
            has_world_entry = true;
            if let Some(id) = world_file_id(wf_label, &wf_name) {
                transfer_worlds.insert(id.clone());
                if wf_label == WORLD_FILE_TRANSIENT {
                    transient_worlds.insert(id);
                }
            }
            let kiln_rel = world_file_restore_folder(wf_label)
                .ok_or_else(|| Error::new(ErrorCode::Schema, format!("unknown world file label {wf_label:?}")))?;
            display_overwrite = format!("{kiln_rel}/{wf_name}");
            let target = restore_path(&install.path, &display_overwrite)?;
            keep_aside = true;
            target
        } else if let Some(kiln_rel) = kiln_restore_folder(&entry.category) {
            match entry.category.as_str() {
                "kiln-worlds" | "kiln-terrain" => {
                    has_world_entry = true;
                    if let Some(first) = entry.rel.split('/').next()
                        && let Some(id) = normalize_world_id(first)
                    {
                        transfer_worlds.insert(id);
                    }
                }
                "kiln-worldtables" | "kiln-build-regions" => {
                    has_world_entry = true;
                    if let Some(stem) = entry.rel.strip_suffix(".json").or_else(|| entry.rel.strip_suffix(".JSON"))
                        && let Some(id) = normalize_world_id(stem)
                    {
                        transfer_worlds.insert(id);
                    }
                }
                _ => {}
            }
            let rel = installed_rel(&entry.category, &entry.rel);
            restore_path(&install.path, &format!("{kiln_rel}/{rel}"))?
        } else if entry.category == "save" {
            let basename = entry.rel.rsplit('/').next().unwrap_or(&entry.rel);
            // an old copy is no world: it claims none of a world's files here
            if super::old_copy_name(&entry.rel).is_none()
                && let Some(ident) = classify_save_file(basename)
                && ident.kind == ArchiveKind::World
            {
                has_world_entry = true;
                if ident.format == SlotFormat::LegacyHex
                    && let Some(id) = normalize_world_id(&ident.slot_key)
                {
                    transfer_worlds.insert(id);
                }
                if let Some(guid) = sv2c_guid_from_bytes(&header_prefix)
                    && let Some(id) = normalize_world_id(&guid)
                {
                    transfer_worlds.insert(id);
                }
            }
            let target_dir = resolve_transfer_save_dir(saves, &entry.dir)?;
            refuse_save_dir_ancestors(&target_dir.path)?;
            if target_dir.steam_id.is_some() {
                steam_cloud_warning = true;
            }
            let target_rel = if target_dir.recursive {
                entry.rel.clone()
            } else if let Some(name) = super::old_copy_name(&entry.rel) {
                // Steam's remote/: a file in its top folder is a live save, an old copy goes where the game has its own
                format!("{}/{name}", super::OLD_COPIES_FOLDER)
            } else {
                entry.rel.rsplit('/').next().unwrap_or(&entry.rel).to_string()
            };
            let mut target = restore_path(&target_dir.path, &target_rel)?;
            // two save folders of the other PC can each have an old copy of this name: both are kept, the later one a folder
            // deeper
            if let Some(name) = super::old_copy_name(&entry.rel) {
                let mut n = 2;
                while targets.contains(&path_key(&target)) {
                    target = restore_path(&target_dir.path, &format!("{}/{n}/{name}", super::OLD_COPIES_FOLDER))?;
                    n += 1;
                }
            }
            target
        } else {
            return Err(Error::new(
                ErrorCode::Schema,
                format!("unknown transfer category {:?}", entry.category),
            ));
        };

        let key = path_key(&target);
        if !targets.insert(key) {
            return Err(Error::new(
                ErrorCode::Conflict,
                format!("duplicate target file in save transfer: {}", target.display()),
            ));
        }

        match std::fs::symlink_metadata(&target) {
            Ok(md) if is_symlink_or_reparse(&target, &md) => {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("target path is a symlink: {}", target.display()),
                ));
            }
            Ok(md) if md.file_type().is_file() => {
                overwrite_files.push(display_overwrite);
            }
            Ok(_) => {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!("target path exists and is not a regular file: {}", target.display()),
                ));
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(e.into()),
        }

        items.push((staged, target, entry, keep_aside));
    }

    let world_files_omitted = if verified.manifest.world_files.is_some() {
        if !transfer_worlds.is_empty() {
            for (wf_label, wf_name, live_path) in
                collect_world_files(Some(&install.path), &[], Some(&transfer_worlds), true)?
            {
                if !targets.contains(&path_key(&live_path)) {
                    let rel_root = world_file_restore_folder(&wf_label).unwrap_or("");
                    overwrite_files.push(format!("{rel_root}/{wf_name}"));
                    asides.push(live_path);
                }
            }
        }
        false
    } else {
        // An older 33.x re-export may carry one half of a transient pair without `worldFiles`: set aside any live
        // companion `.bin`/`.log` for those worlds so a restored snapshot never pairs with a live log of another time.
        if !transient_worlds.is_empty() {
            for (wf_label, wf_name, live_path) in
                collect_world_files(Some(&install.path), &[], Some(&transient_worlds), true)?
            {
                if wf_label == WORLD_FILE_TRANSIENT && !targets.contains(&path_key(&live_path)) {
                    let rel_root = world_file_restore_folder(&wf_label).unwrap_or("");
                    overwrite_files.push(format!("{rel_root}/{wf_name}"));
                    asides.push(live_path);
                }
            }
        }
        has_world_entry
    };

    overwrite_files.sort();
    Ok(PlannedImport {
        manifest: verified.manifest,
        items,
        asides,
        overwrite_files,
        steam_cloud_warning,
        world_files_omitted,
    })
}

#[cfg(feature = "zip")]
pub fn inspect_transfer(install: &GameInstall, zip_path: &Path) -> Result<TransferInspectResult> {
    inspect_transfer_with_roots(install, &steam::roots().unwrap_or_default(), zip_path)
}

#[cfg(feature = "zip")]
pub fn inspect_transfer_with_roots(
    install: &GameInstall,
    roots: &[SteamRoot],
    zip_path: &Path,
) -> Result<TransferInspectResult> {
    let verified = read_and_verify_zip(zip_path, None, TransferLimits::default())?;
    let saves = discover_target_save_dirs(install, roots, &verified.manifest.entries);
    inspect_plan(install, &saves, verified)
}

#[cfg(feature = "zip")]
pub fn inspect_transfer_in(
    install: &GameInstall,
    saves: &[SaveDir],
    zip_path: &Path,
) -> Result<TransferInspectResult> {
    inspect_transfer_in_with_limits(install, saves, zip_path, TransferLimits::default())
}

#[cfg(feature = "zip")]
pub(crate) fn inspect_transfer_in_with_limits(
    install: &GameInstall,
    saves: &[SaveDir],
    zip_path: &Path,
    limits: TransferLimits,
) -> Result<TransferInspectResult> {
    let verified = read_and_verify_zip(zip_path, None, limits)?;
    inspect_plan(install, saves, verified)
}

#[cfg(feature = "zip")]
fn inspect_plan(
    install: &GameInstall,
    saves: &[SaveDir],
    verified: VerifiedArchive,
) -> Result<TransferInspectResult> {
    let plan = build_import_plan(install, saves, verified)?;
    let m = plan.manifest;
    let (character_data_files, world_data_files, vanilla_save_files) =
        count_categories(m.entries.iter().map(|e| e.category.as_str()));
    let cross_platform = m.source_os != std::env::consts::OS || m.source_platform != install.platform;

    Ok(TransferInspectResult {
        format: m.format,
        scope: m.scope,
        created: m.created,
        source_os: m.source_os,
        source_platform: m.source_platform,
        source_game_id: m.source_game_id,
        kiln_version: m.kiln_version,
        profile: m.profile,
        total_files: m.files,
        total_bytes: m.bytes,
        character_data_files,
        world_data_files,
        vanilla_save_files,
        overwrite_count: plan.overwrite_files.len() as u32,
        overwrite_files: plan.overwrite_files,
        steam_cloud_warning: plan.steam_cloud_warning,
        cross_platform,
    })
}

#[cfg(feature = "zip")]
pub fn import_transfer(
    dirs: &DataDirs,
    install: &GameInstall,
    zip_path: &Path,
    allow_overwrite: bool,
) -> Result<TransferImportResult> {
    import_transfer_with_roots(
        dirs,
        install,
        &steam::roots().unwrap_or_default(),
        zip_path,
        allow_overwrite,
    )
}

#[cfg(feature = "zip")]
enum TargetSaveDirs<'a> {
    Fixed(&'a [SaveDir]),
    Discover(&'a [SteamRoot]),
}

#[cfg(feature = "zip")]
pub fn import_transfer_with_roots(
    dirs: &DataDirs,
    install: &GameInstall,
    roots: &[SteamRoot],
    zip_path: &Path,
    allow_overwrite: bool,
) -> Result<TransferImportResult> {
    import_transfer_core(
        dirs,
        install,
        TargetSaveDirs::Discover(roots),
        zip_path,
        allow_overwrite,
        &|| game_is_running(install),
        TransferLimits::default(),
    )
}

#[cfg(feature = "zip")]
pub fn import_transfer_in(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    zip_path: &Path,
    allow_overwrite: bool,
    running: &dyn Fn() -> Result<bool>,
) -> Result<TransferImportResult> {
    import_transfer_in_with_limits(
        dirs,
        install,
        saves,
        zip_path,
        allow_overwrite,
        running,
        TransferLimits::default(),
    )
}

#[cfg(feature = "zip")]
pub(crate) fn import_transfer_in_with_limits(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    zip_path: &Path,
    allow_overwrite: bool,
    running: &dyn Fn() -> Result<bool>,
    limits: TransferLimits,
) -> Result<TransferImportResult> {
    import_transfer_core(
        dirs,
        install,
        TargetSaveDirs::Fixed(saves),
        zip_path,
        allow_overwrite,
        running,
        limits,
    )
}

#[cfg(feature = "zip")]
fn import_transfer_core(
    dirs: &DataDirs,
    install: &GameInstall,
    target_saves: TargetSaveDirs<'_>,
    zip_path: &Path,
    allow_overwrite: bool,
    running: &dyn Fn() -> Result<bool>,
    limits: TransferLimits,
) -> Result<TransferImportResult> {
    ensure_client_install(install)?;
    let _lock = backup_lock(dirs, install)?;
    let _core = new_build_lock(&install.path)?;
    if running()? {
        return Err(Error::new(
            ErrorCode::GameRunning,
            "Quit Enshrouded before importing save data.",
        ));
    }

    match target_saves {
        TargetSaveDirs::Fixed(saves) => settle_pending_profile_swap(dirs, install, saves, running)?,
        TargetSaveDirs::Discover(roots) => {
            let current_saves = save_dirs_in(install, roots);
            settle_pending_profile_swap(dirs, install, &current_saves, running)?;
        }
    }

    std::fs::create_dir_all(dirs.backups())?;
    let stage = TempDir::new(&dirs.backups(), "kiln-transfer-import")?;
    let verified = read_and_verify_zip(zip_path, Some(stage.path()), limits)?;
    let discovered_saves;
    let saves: &[SaveDir] = match target_saves {
        TargetSaveDirs::Fixed(s) => s,
        TargetSaveDirs::Discover(roots) => {
            discovered_saves = discover_target_save_dirs(install, roots, &verified.manifest.entries);
            &discovered_saves
        }
    };
    let plan = build_import_plan(install, saves, verified)?;

    if !plan.overwrite_files.is_empty() && !allow_overwrite {
        return Err(Error::new(
            ErrorCode::Conflict,
            format!(
                "Importing this bundle would overwrite {} existing file(s). Confirm overwriting to create a safety backup and proceed.",
                plan.overwrite_files.len()
            ),
        ));
    }

    let will_overwrite_any = !plan.overwrite_files.is_empty();
    let backup_id = if will_overwrite_any {
        let store = client_store(dirs, install, active_profile(dirs, install));
        let b_dirs = with_kiln_world_dirs(install, saves);
        let scope_label = match plan.manifest.scope {
            TransferScope::KilnOnly => "Kiln mod data",
            TransferScope::Full => "full save bundle",
        };
        let note = format!("before importing save transfer ({scope_label})");
        let b = backup_into(&store, &b_dirs, BackupReason::Restore, Some(&note), None, None)?;
        let _ = prune_in(&store, Some(&b.id));
        Some(b.id)
    } else {
        None
    };

    if running()? {
        return Err(Error::new(
            ErrorCode::GameRunning,
            "Enshrouded started before importing; active saves were not changed.",
        ));
    }

    let mut restore_plan = Vec::with_capacity(plan.items.len());
    for (staged, target, entry, keep_aside) in &plan.items {
        let src = staged
            .as_ref()
            .ok_or_else(|| Error::new(ErrorCode::Internal, "missing staged transfer file"))?;
        restore_plan.push(RestoreInstall {
            src: src.clone(),
            target: target.clone(),
            sha256: entry.sha256.clone(),
            size: entry.size,
            keep_aside: *keep_aside,
        });
    }

    let world_files_aside = restore_files_with_aside(&restore_plan, &plan.asides).map_err(|e| match &backup_id {
        Some(bid) => Error::new(e.code, format!("{}; pre-import safety backup: {bid}", e.message)),
        None => e,
    })?;

    let (character_data_files, world_data_files, vanilla_save_files) =
        count_categories(plan.manifest.entries.iter().map(|e| e.category.as_str()));

    Ok(TransferImportResult {
        scope: plan.manifest.scope,
        imported_files: plan.manifest.files,
        imported_bytes: plan.manifest.bytes,
        character_data_files,
        world_data_files,
        vanilla_save_files,
        overwritten_files: plan.overwrite_files.len() as u32,
        backup_id,
        steam_cloud_warning: plan.steam_cloud_warning,
        world_files_omitted: plan.world_files_omitted,
        world_files_aside,
    })
}

#[cfg(not(feature = "zip"))]
pub fn inspect_transfer(_install: &GameInstall, _zip_path: &Path) -> Result<TransferInspectResult> {
    Err(Error::new(
        ErrorCode::Unsupported,
        "kiln-manage was built without the zip feature",
    ))
}

#[cfg(not(feature = "zip"))]
pub fn inspect_transfer_with_roots(
    _install: &GameInstall,
    _roots: &[SteamRoot],
    _zip_path: &Path,
) -> Result<TransferInspectResult> {
    Err(Error::new(
        ErrorCode::Unsupported,
        "kiln-manage was built without the zip feature",
    ))
}

#[cfg(not(feature = "zip"))]
pub fn inspect_transfer_in(
    _install: &GameInstall,
    _saves: &[SaveDir],
    _zip_path: &Path,
) -> Result<TransferInspectResult> {
    Err(Error::new(
        ErrorCode::Unsupported,
        "kiln-manage was built without the zip feature",
    ))
}

#[cfg(not(feature = "zip"))]
pub fn import_transfer(
    _dirs: &DataDirs,
    _install: &GameInstall,
    _zip_path: &Path,
    _allow_overwrite: bool,
) -> Result<TransferImportResult> {
    Err(Error::new(
        ErrorCode::Unsupported,
        "kiln-manage was built without the zip feature",
    ))
}

#[cfg(not(feature = "zip"))]
pub fn import_transfer_with_roots(
    _dirs: &DataDirs,
    _install: &GameInstall,
    _roots: &[SteamRoot],
    _zip_path: &Path,
    _allow_overwrite: bool,
) -> Result<TransferImportResult> {
    Err(Error::new(
        ErrorCode::Unsupported,
        "kiln-manage was built without the zip feature",
    ))
}

#[cfg(not(feature = "zip"))]
pub fn import_transfer_in(
    _dirs: &DataDirs,
    _install: &GameInstall,
    _saves: &[SaveDir],
    _zip_path: &Path,
    _allow_overwrite: bool,
    _running: &dyn Fn() -> Result<bool>,
) -> Result<TransferImportResult> {
    Err(Error::new(
        ErrorCode::Unsupported,
        "kiln-manage was built without the zip feature",
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalize_transfer_path_handles_cross_platform_and_rejects_traversal() {
        assert_eq!(
            normalize_transfer_path("kiln\\data\\characters\\hero.json", false).unwrap(),
            ("kiln/data/characters/hero.json".to_string(), false)
        );
        assert_eq!(
            normalize_transfer_path("kiln/data/worlds/abc/", true).unwrap(),
            ("kiln/data/worlds/abc".to_string(), true)
        );
        assert_eq!(
            normalize_transfer_path("kiln\\data\\worlds\\abc\\", false).unwrap(),
            ("kiln/data/worlds/abc".to_string(), true)
        );

        for bad in [
            "",
            "../evil.json",
            "kiln/data/worlds/../../evil.json",
            "kiln\\data\\worlds\\..\\..\\evil.json",
            "/etc/passwd",
            "\\Windows\\win.ini",
            "\\\\server\\share\\file",
            "C:\\Users\\test\\file.json",
            "C:relative.json",
            "kiln/data/characters/foo:bar",
            "kiln/data/characters/foo?bar.json",
            "kiln/data/characters/foo*bar.json",
            "kiln/data/characters/foo\0bar.json",
            "kiln/data/characters/foo\x7fbar.json",
            "kiln/data/characters/CON",
            "kiln/data/characters/nul.json",
            "kiln/data/worlds/COM0/a.json",
            "kiln/data/worlds/LPT1/a.json",
            "kiln/data/characters/trailing.",
            "kiln/data/characters/trailing ",
            "kiln/data/characters/.hidden",
            "__MACOSX/kiln/data/characters/a.json",
            "kiln/data/characters/Thumbs.db",
        ] {
            let err = normalize_transfer_path(bad, false).unwrap_err();
            assert_eq!(err.code, ErrorCode::Refused, "expected Refused for {bad:?}, got {err:?}");
        }
    }

    #[test]
    fn classify_transfer_path_whitelists_only_expected_paths_and_blocks_executables() {
        assert_eq!(
            classify_transfer_path("kiln-transfer.json", false).unwrap(),
            TransferPathKind::Manifest
        );
        assert!(matches!(
            classify_transfer_path("kiln/data/characters/0123.json", false).unwrap(),
            TransferPathKind::Kiln { category, .. } if category == "kiln-characters"
        ));
        for ext in ["json", "bin", "ksd", "dat", "txt", "db", "json.prev"] {
            assert!(
                classify_transfer_path(&format!("kiln/data/characters/moddata.{ext}"), false).is_ok(),
                "expected legitimate mod data extension .{ext} to be allowed"
            );
        }
        assert!(matches!(
            classify_transfer_path("kiln/data/worlds/guid/manifests/7.json", false).unwrap(),
            TransferPathKind::Kiln { category, .. } if category == "kiln-worlds"
        ));
        assert!(matches!(
            classify_transfer_path("kiln/data/kiln.terrain/guid/witness.bin", false).unwrap(),
            TransferPathKind::Kiln { category, .. } if category == "kiln-terrain"
        ));
        assert!(matches!(
            classify_transfer_path("saves/steam-12345/world0.ksd", false).unwrap(),
            TransferPathKind::Save { dir_label, rel } if dir_label == "steam-12345" && rel == "world0.ksd"
        ));
        assert!(matches!(
            classify_transfer_path("saves/local/0/character0.ksd", false).unwrap(),
            TransferPathKind::Save { dir_label, rel } if dir_label == "local" && rel == "0/character0.ksd"
        ));

        for rejected in [
            "kiln/kiln-core.dll",
            "mods/my-mod.dll",
            "kiln/data/characters/sub/nested.json",
            "kiln/data/characters/payload.exe",
            "kiln/data/worlds/guid/inject.dll",
            "kiln/data/worlds/guid/run.bat",
            "kiln/data/worlds/guid/script.ps1",
            "kiln/data/worlds/guid/script.sh",
            "kiln/data/worlds/guid/macro.vbs",
            "kiln/data/worlds/guid/setup.msi",
            "kiln/data/worlds/guid/shortcut.lnk",
            "kiln/data/worlds/guid/payload.so",
            "kiln/data/kiln.terrain/guid/evil.dll.prev",
            "kiln/data/kiln.terrain/guid/evil.exe.bak",
            "saves/steam-12345/sub/world0.ksd",
            "saves/steam-12345/global.ksd",
            "saves/steam-12345/user_settings.json",
            "saves/steam-12345/evil.exe",
            "saves/unknown/world0.ksd",
        ] {
            let err = classify_transfer_path(rejected, false).unwrap_err();
            assert_eq!(err.code, ErrorCode::Refused, "expected Refused for {rejected:?}, got {err:?}");
        }
    }

    #[cfg(feature = "zip")]
    #[test]
    fn enforces_entry_and_byte_limits_against_decompression_bombs() {
        use std::io::Write;
        use std::sync::atomic::{AtomicU64, Ordering};
        static NEXT: AtomicU64 = AtomicU64::new(0);
        let root = std::env::temp_dir().join(format!(
            "kiln-transfer-limits-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(root.join("game/kiln/data/characters")).unwrap();
        let dirs = DataDirs::at(root.join("data"));
        let install = GameInstall {
            id: "unit-limits".into(),
            kind: GameKind::Client,
            path: root.join("game"),
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform: Platform::Proton,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Copy,
            source: "manual".into(),
        };

        // Build a valid transfer zip with 3 files (~4 KiB each)
        for i in 0..3 {
            std::fs::write(
                install.path.join(format!("kiln/data/characters/c{i}.json")),
                vec![b'a'; 4096],
            )
            .unwrap();
        }
        let zip_path = root.join("bundle.zip");
        export_transfer_in(&dirs, &install, &[], &zip_path, TransferScope::KilnOnly, &|| Ok(false)).unwrap();

        // Tight file limit
        let tight_file = TransferLimits {
            max_entries: 100,
            max_file_bytes: 2048,
            max_total_bytes: 65536,
            max_manifest_bytes: 65536,
        };
        let err = inspect_transfer_in_with_limits(&install, &[], &zip_path, tight_file).unwrap_err();
        assert_eq!(err.code, ErrorCode::Refused);

        // Tight total limit
        let tight_total = TransferLimits {
            max_entries: 100,
            max_file_bytes: 8192,
            max_total_bytes: 8192,
            max_manifest_bytes: 65536,
        };
        let err = inspect_transfer_in_with_limits(&install, &[], &zip_path, tight_total).unwrap_err();
        assert_eq!(err.code, ErrorCode::Refused);

        // Tight entry count limit (3 files + 1 manifest = 4 entries)
        let tight_entries = TransferLimits {
            max_entries: 3,
            max_file_bytes: 65536,
            max_total_bytes: 65536,
            max_manifest_bytes: 65536,
        };
        let err = inspect_transfer_in_with_limits(&install, &[], &zip_path, tight_entries).unwrap_err();
        assert_eq!(err.code, ErrorCode::Refused);

        // Dishonest compressed stream (declared 10 bytes in manifest/header, actually more bytes in stream)
        let bomb_zip = root.join("dishonest.zip");
        {
            let f = std::fs::File::create(&bomb_zip).unwrap();
            let mut w = zip::ZipWriter::new(f);
            let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
            let payload = vec![b'0'; 4096];
            w.start_file("kiln/data/characters/c0.json", opts).unwrap();
            w.write_all(&payload).unwrap();
            let sha = crate::hash::sha256_hex(&payload);
            let entry = TransferEntry {
                category: "kiln-characters".into(),
                dir: "kiln-characters".into(),
                archive_path: "kiln/data/characters/c0.json".into(),
                rel: "c0.json".into(),
                size: 10,
                sha256: sha,
            };
            let m = TransferManifest {
                format: TRANSFER_FORMAT,
                scope: TransferScope::KilnOnly,
                created: "2026-12-09T00:00:00Z".into(),
                source_os: "linux".into(),
                source_platform: Platform::Proton,
                source_game_id: "x".into(),
                kiln_version: None,
                profile: None,
                files: 1,
                bytes: 10,
                manifest_sha256: compute_transfer_sha256(std::slice::from_ref(&entry)),
                entries: vec![entry],
                world_files: None,
            };
            w.start_file(TRANSFER_MANIFEST, opts).unwrap();
            w.write_all(&serde_json::to_vec(&m).unwrap()).unwrap();
            w.finish().unwrap();
        }
        let err = inspect_transfer_in_with_limits(&install, &[], &bomb_zip, TransferLimits::default()).unwrap_err();
        assert_eq!(err.code, ErrorCode::HashMismatch);

        let _ = std::fs::remove_dir_all(root);
    }

    #[cfg(feature = "zip")]
    #[test]
    fn discover_target_save_dirs_finds_both_steam_and_missing_local_parent() {
        use std::sync::atomic::{AtomicU64, Ordering};
        static NEXT: AtomicU64 = AtomicU64::new(0);
        let root = std::env::temp_dir().join(format!(
            "kiln-transfer-discover-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = std::fs::remove_dir_all(&root);
        let remote = root.join("steam/userdata/999999/1203620/remote");
        let saved_games = root.join("prefix/drive_c/users/steamuser/Saved Games");
        std::fs::create_dir_all(root.join("game/kiln")).unwrap();
        std::fs::create_dir_all(&remote).unwrap();
        std::fs::create_dir_all(&saved_games).unwrap();

        #[cfg(windows)]
        {
            super::super::TEST_SAVED_GAMES.with(|p| *p.borrow_mut() = Some(saved_games.clone()));
        }

        let install = GameInstall {
            id: "unit-discover".into(),
            kind: GameKind::Client,
            path: root.join("game"),
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform: Platform::Proton,
            prefix: Some(root.join("prefix")),
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Copy,
            source: "manual".into(),
        };
        let roots = vec![SteamRoot {
            path: root.join("steam"),
            flavor: steam::SteamFlavor::Native,
        }];
        let entries = vec![
            TransferEntry {
                category: "save".into(),
                dir: "steam-111111".into(),
                archive_path: "saves/steam-111111/world0.ksd".into(),
                rel: "world0.ksd".into(),
                size: 4,
                sha256: "0".repeat(64),
            },
            TransferEntry {
                category: "save".into(),
                dir: "local".into(),
                archive_path: "saves/local/0/character0.ksd".into(),
                rel: "0/character0.ksd".into(),
                size: 4,
                sha256: "0".repeat(64),
            },
        ];

        let dirs = discover_target_save_dirs(&install, &roots, &entries);

        #[cfg(windows)]
        {
            super::super::TEST_SAVED_GAMES.with(|p| *p.borrow_mut() = None);
        }

        assert!(dirs.iter().any(|d| d.label == "steam-999999"), "missing steam dir: {dirs:?}");
        assert!(
            dirs.iter().any(|d| d.label == "local" && d.path == saved_games.join("keen games").join("Enshrouded")),
            "missing local dir: {dirs:?}"
        );
        let _ = std::fs::remove_dir_all(root);
    }
}

#[cfg(all(test, feature = "zip", not(windows)))]
#[test]
fn process_table_unknown_stops_changes() {
    crate::proc::without_table(|g| {
        let error = game_is_running(g).err().expect("the game could still be running");
        assert_eq!(error.code, crate::ErrorCode::ConsentRequired);
    });
}
