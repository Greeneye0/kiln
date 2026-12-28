// SPDX-License-Identifier: MIT
//! Player save archives: archive any Enshrouded world or character (including sibling files and Kiln sidecars) into
//! `<data>/backups/save-archives/<gameId>/<archiveId>/`, verify every archived file before freeing the active save slot,
//! and restore into an open (or explicitly confirmed) slot with clean slot ID remapping.

use super::{
    BackupReason, CHARACTER_ITEMS, RestoreInstall, SaveDir, WORLD_FILE_SPAWN, WORLD_FILE_TRANSIENT, active_profile,
    backup_into, backup_lock, backup_relative, client_store, collect_world_files, copy_verified, files_of, is_old_copy,
    is_old_copy_dir, kiln_restore_folder, new_build_lock, normalize_world_id, path_key, prune_in, remove_stale_partials,
    restore_files_with_aside, restore_path, rfc3339, stamp, verify_transient_pairs, with_kiln_world_dirs,
    world_file_id, world_file_restore_folder,
};
use crate::game::{GameInstall, GameKind};
use crate::hash;
use crate::paths::DataDirs;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

pub const ARCHIVE_JSON: &str = "archive.json";
pub const MAX_SLOTS: u32 = 10;

/// Enshrouded's 10 fixed legacy (pre-Save2) world slot hex IDs, slots 1..=10.
pub const LEGACY_WORLD_SLOTS: [&str; 10] = [
    "3ad85aea",
    "3bd85c7d",
    "38d857c4",
    "39d85957",
    "36d8549e",
    "37d85631",
    "34d85178",
    "35d8530b",
    "32d84e52",
    "33d84fe5",
];

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ArchiveKind {
    World,
    Character,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum SlotFormat {
    Ksd,
    LegacyHex,
    LegacyCharacters,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LogicalSaveSlot {
    pub id: String,
    pub kind: ArchiveKind,
    pub format: SlotFormat,
    /// Slot key: `world0`..`world9`, `character0`..`character9`, `3ad85aea`, or `characters`.
    pub slot_key: String,
    /// 0-based slot index (0..=9) when numbered, else None.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub slot_index: Option<u32>,
    pub primary_file: String,
    pub primary_path: String,
    /// All active save filenames belonging to this slot in its folder.
    pub files: Vec<String>,
    pub file_count: u32,
    pub size: u64,
    pub modified: String,
    pub dir_label: String,
    #[serde(default)]
    pub subdir: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub steam_id: Option<String>,
    pub steam_cloud: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub entity_guid: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_name: Option<String>,
    pub has_kiln_data: bool,
    pub kiln_data_files: u32,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ArchiveEntry {
    /// `"slot"` for files in Enshrouded's save directory, or a Kiln sidecar label (`"kiln-worlds"`, etc.).
    pub role: String,
    /// Original SaveDir label (e.g. `"steam-12345678"`, `"local"`, or Kiln sidecar label).
    pub dir: String,
    /// `'/'`-separated path relative to the SaveDir (and `<archive>/<dir>/`).
    pub rel: String,
    /// Original host path (informational only; never authorizes a restore destination).
    pub source: String,
    pub size: u64,
    pub sha256: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveArchive {
    pub id: String,
    pub game_id: String,
    pub name: String,
    pub kind: ArchiveKind,
    pub slot_format: SlotFormat,
    pub original_slot: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub original_slot_index: Option<u32>,
    pub source_dir_label: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub source_subdir: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub steam_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub entity_guid: Option<String>,
    pub created: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub note: Option<String>,
    #[serde(default)]
    pub freed_slot: bool,
    #[serde(default)]
    pub has_kiln_data: bool,
    pub files: u32,
    pub bytes: u64,
    pub manifest_sha256: String,
    /// (0.2.0-dev.33.33) The files came out of a `migrated` folder ([`super::OLD_COPIES_FOLDER`]): a save of the game's
    /// old format, which goes back there and nowhere else. Worked out from `source_subdir` when listed, never written.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub from_old_copies: bool,
    /// (1.0.0) The world's or character's own name, read from the archived save when listed, never written. `None` when
    /// it can't be read.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_name: Option<String>,
}

/// (1.0.0) A world or character inside a save backup ([`backup_slots`]).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BackupSlot {
    pub kind: ArchiveKind,
    pub format: SlotFormat,
    pub slot_key: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub slot_index: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_name: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ArchiveManifest {
    pub format: u32,
    #[serde(flatten)]
    pub archive: SaveArchive,
    pub entries: Vec<ArchiveEntry>,
    /// (1.0.0) Per-world Kiln files (`kiln-transient`, `kiln-spawn`) archived with a world slot. Present even when
    /// empty (`Some([])`) on world archives made since 1.0.0; absent (`None`) on older archives and character archives.
    /// Kept outside `entries` and `manifest_sha256` so 33.x still verifies and restores the archive.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub world_files: Option<Vec<ArchiveEntry>>,
    /// (1.0.0) SHA-256 digest of `world_files`, verified alongside `manifest_sha256`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub world_files_sha256: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ArchiveSlotResult {
    pub archive: SaveArchive,
    pub freed_files: Vec<String>,
    pub steam_cloud_warning: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SlotOccupancy {
    pub slot_key: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub slot_index: Option<u32>,
    pub file: String,
    pub occupied: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub existing_file: Option<String>,
    /// (1.0.0) The own name of the world or character in an occupied slot, when it can be read.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub existing_name: Option<String>,
    pub is_original: bool,
    pub recommended: bool,
    pub target_dir_label: String,
    pub steam_cloud: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RestoreArchiveResult {
    pub archive_id: String,
    pub restored_slot: String,
    pub restored_files: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub backup_id: Option<String>,
    pub steam_cloud_warning: bool,
    /// True when a world archive made by an earlier Kiln had no `worldFiles` list, so existing
    /// `kiln.build/transient` and `spawn` files were left as they are.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub world_files_omitted: bool,
    /// Host paths of live world files moved aside as `<name>.before-restore-<stamp>` during this restore.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub world_files_aside: Vec<String>,
}

// ---- slot identification & SV2C metadata ----

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct SlotIdentity {
    pub kind: ArchiveKind,
    pub format: SlotFormat,
    pub slot_key: String,
    pub slot_index: Option<u32>,
    pub is_primary: bool,
}

/// Identifies whether `file` (basename) belongs to an Enshrouded world or character slot.
/// Handles both modern Save2 (`world<N>.ksd`, `character<N>.ksd`) and legacy (`3ad85aea*`, `characters*`).
pub(crate) fn classify_save_file(file: &str) -> Option<SlotIdentity> {
    let low = file.to_ascii_lowercase();
    if let Some(stem) = low.strip_suffix(".ksd") {
        if let Some(digits) = stem.strip_prefix("world")
            && !digits.is_empty()
            && digits.bytes().all(|b| b.is_ascii_digit())
        {
            return Some(SlotIdentity {
                kind: ArchiveKind::World,
                format: SlotFormat::Ksd,
                slot_key: format!("world{digits}"),
                slot_index: digits.parse::<u32>().ok(),
                is_primary: true,
            });
        }
        if let Some(digits) = stem.strip_prefix("character")
            && !digits.is_empty()
            && digits.bytes().all(|b| b.is_ascii_digit())
        {
            return Some(SlotIdentity {
                kind: ArchiveKind::Character,
                format: SlotFormat::Ksd,
                slot_key: format!("character{digits}"),
                slot_index: digits.parse::<u32>().ok(),
                is_primary: true,
            });
        }
        return None;
    }

    // Legacy character save: `characters`, `characters-index`, `characters-<digits>`
    if let Some(rest) = low.strip_prefix("characters") {
        let valid = rest.is_empty()
            || rest == "-index"
            || rest.strip_prefix('-').is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()));
        if valid {
            return Some(SlotIdentity {
                kind: ArchiveKind::Character,
                format: SlotFormat::LegacyCharacters,
                slot_key: "characters".into(),
                slot_index: None,
                is_primary: rest.is_empty(),
            });
        }
        return None;
    }

    // Legacy 8-hex world save: `<hex8>`, `<hex8>_info`, `<hex8>-index`, `<hex8>_info-index`, `<hex8>-<N>`, `<hex8>_info-<N>`
    if low.len() >= 8 && low.is_char_boundary(8) && low[..8].bytes().all(|b| b.is_ascii_hexdigit()) {
        let hex8 = &low[..8];
        let rest = &low[8..];
        let after_info = rest.strip_prefix("_info").unwrap_or(rest);
        let valid = after_info.is_empty()
            || after_info == "-index"
            || after_info.strip_prefix('-').is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()));
        if valid {
            let slot_index = LEGACY_WORLD_SLOTS.iter().position(|s| *s == hex8).map(|i| i as u32);
            return Some(SlotIdentity {
                kind: ArchiveKind::World,
                format: SlotFormat::LegacyHex,
                slot_key: hex8.to_string(),
                slot_index,
                is_primary: rest.is_empty(),
            });
        }
    }

    None
}

/// True when a file inside a Steam/local save folder is a managed world or character save (not `global.ksd`,
/// `user_settings.json`, or other config files).
pub(crate) fn is_managed_save_file(file: &str) -> bool {
    classify_save_file(file).is_some()
}

/// Extracts the Windows-endian GUID at `+0x0C` from an Enshrouded `"SV2C"` save file.
pub(crate) fn read_sv2c_guid(path: &Path) -> Option<String> {
    use std::io::Read;
    let mut f = std::fs::File::open(path).ok()?;
    let mut header = [0u8; 48];
    f.read_exact(&mut header).ok()?;
    if &header[..4] != b"SV2C" {
        return None;
    }
    let b = &header[12..28];
    if b.iter().all(|&x| x == 0) {
        return None;
    }
    Some(format!(
        "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{}-{}",
        b[3],
        b[2],
        b[1],
        b[0],
        b[5],
        b[4],
        b[7],
        b[6],
        hash::hex(&b[8..10]),
        hash::hex(&b[10..16])
    ))
}

/// Best-effort extraction of the character's display name from an SV2C `character<N>.ksd` file.
#[cfg(feature = "saves")]
fn read_character_display_name(path: &Path) -> Option<String> {
    let data = std::fs::read(path).ok()?;
    if data.len() < 0x30 || &data[..4] != b"SV2C" {
        return None;
    }
    let dir_off = u32::from_le_bytes(data[0x28..0x2c].try_into().ok()?) as usize + 40;
    let count = u32::from_le_bytes(data[0x2c..0x30].try_into().ok()?) as usize;
    if count > 256 || dir_off.checked_add(count.checked_mul(20)?)? > data.len() {
        return None;
    }
    for i in 0..count {
        let e = dir_off + 20 * i;
        let name_rel = u32::from_le_bytes(data[e..e + 4].try_into().ok()?) as usize;
        let name_len = u32::from_le_bytes(data[e + 4..e + 8].try_into().ok()?) as usize;
        let off = u32::from_le_bytes(data[e + 8..e + 12].try_into().ok()?) as usize;
        let size = u32::from_le_bytes(data[e + 12..e + 16].try_into().ok()?) as usize;
        let name_start = e.checked_add(name_rel)?;
        let name_end = name_start.checked_add(name_len)?;
        if name_end > data.len() || off.checked_add(size)? > data.len() {
            continue;
        }
        if &data[name_start..name_end] != b"character_data" {
            continue;
        }
        let raw = &data[off..off + size];
        if raw.len() < 14 || &raw[..4] != b"S2BH" {
            return None;
        }
        let payload = if raw[9] == 1 {
            super::editor::zstd_decompress(&raw[14..]).ok()?
        } else {
            raw[14..].to_vec()
        };
        if payload.len() < 9 {
            return None;
        }
        let len = (u32::from_le_bytes(payload[5..9].try_into().ok()?) as usize).min(64);
        if 9 + len > payload.len() {
            return None;
        }
        let name = std::str::from_utf8(&payload[9..9 + len]).ok()?.trim().to_string();
        return (!name.is_empty()).then_some(name);
    }
    None
}

#[cfg(not(feature = "saves"))]
fn read_character_display_name(_path: &Path) -> Option<String> {
    None
}

/// The own name of the world or character saved in `path`, for the formats that carry one Kiln can read.
fn read_display_name(kind: ArchiveKind, format: SlotFormat, path: &Path) -> Option<String> {
    match (kind, format) {
        (ArchiveKind::World, SlotFormat::Ksd) => super::voxel_envelope::world_name(path),
        (ArchiveKind::Character, SlotFormat::Ksd) => read_character_display_name(path),
        _ => None,
    }
}

fn split_rel(rel: &str) -> (&str, &str) {
    match rel.rsplit_once('/') {
        Some((sub, file)) => (sub, file),
        None => ("", rel),
    }
}

fn join_rel(sub: &str, file: &str) -> String {
    if sub.is_empty() {
        file.to_string()
    } else {
        format!("{sub}/{file}")
    }
}

pub(super) fn is_kiln_dir_label(label: &str) -> bool {
    kiln_restore_folder(label).is_some()
}

/// Collects Kiln sidecar files for a specific world or character slot: `(label, rel, abs_path)`.
fn collect_kiln_sidecars(
    install: &GameInstall,
    kind: ArchiveKind,
    format: SlotFormat,
    slot_key: &str,
    entity_guid: Option<&str>,
) -> Result<Vec<(String, String, PathBuf)>> {
    if install.kind != GameKind::Client {
        return Ok(Vec::new());
    }
    let mut out = Vec::new();
    let data = install.path.join(crate::paths::game::DATA);
    if !data.is_dir() {
        return Ok(out);
    }

    match kind {
        ArchiveKind::World => {
            let mut ids: Vec<String> = Vec::new();
            if let Some(g) = entity_guid {
                ids.push(g.to_ascii_lowercase());
                let compact = g.replace('-', "").to_ascii_lowercase();
                if compact != g.to_ascii_lowercase() {
                    ids.push(compact);
                }
            }
            if format == SlotFormat::LegacyHex && !ids.iter().any(|x| x.eq_ignore_ascii_case(slot_key)) {
                ids.push(slot_key.to_ascii_lowercase());
            }
            if ids.is_empty() {
                return Ok(out);
            }
            let matches_id = |name: &str| ids.iter().any(|id| name.eq_ignore_ascii_case(id));
            let matches_json = |name: &str| {
                name.strip_suffix(".json")
                    .or_else(|| name.strip_suffix(".JSON"))
                    .is_some_and(matches_id)
            };

            // Directory-per-world roots: kiln-worlds (`kiln/data/worlds/<id>/`) and kiln-terrain (`kiln/data/kiln.terrain/<id>/`)
            for (label, rel_root) in [("kiln-worlds", "kiln/data/worlds"), ("kiln-terrain", "kiln/data/kiln.terrain")] {
                let root = restore_path(&install.path, rel_root)?;
                if !root.is_dir() {
                    continue;
                }
                let mut entries: Vec<_> = std::fs::read_dir(&root)?.flatten().collect();
                entries.sort_by_key(|e| e.file_name());
                for e in entries {
                    let name = e.file_name().to_string_lossy().into_owned();
                    if !matches_id(&name) {
                        continue;
                    }
                    let sub_path = e.path();
                    let md = std::fs::symlink_metadata(&sub_path)?;
                    if crate::util::is_link_path(&sub_path, &md) {
                        return Err(Error::new(ErrorCode::Refused, format!("refusing symlinked Kiln data: {}", sub_path.display())));
                    }
                    if md.file_type().is_dir() {
                        let d = SaveDir { label: label.into(), path: sub_path, steam_id: None, recursive: true };
                        for (rel, abs) in files_of(&d)? {
                            out.push((label.to_string(), format!("{name}/{rel}"), abs));
                        }
                    }
                }
            }

            // File-per-world roots: kiln-worldtables (`kiln/data/worldtables/worlds/<id>.json`) and kiln-build-regions (`kiln/data/kiln.build/regions/<id>.json`)
            for (label, rel_root) in [
                ("kiln-worldtables", "kiln/data/worldtables/worlds"),
                ("kiln-build-regions", "kiln/data/kiln.build/regions"),
            ] {
                let root = restore_path(&install.path, rel_root)?;
                if !root.is_dir() {
                    continue;
                }
                let mut entries: Vec<_> = std::fs::read_dir(&root)?.flatten().collect();
                entries.sort_by_key(|e| e.file_name());
                for e in entries {
                    let name = e.file_name().to_string_lossy().into_owned();
                    if !matches_json(&name) {
                        continue;
                    }
                    let path = e.path();
                    let md = std::fs::symlink_metadata(&path)?;
                    if crate::util::is_link_path(&path, &md) {
                        return Err(Error::new(ErrorCode::Refused, format!("refusing symlinked Kiln data: {}", path.display())));
                    }
                    if md.file_type().is_file() {
                        out.push((label.to_string(), name, path));
                    }
                }
            }
        }
        ArchiveKind::Character => {
            let root = restore_path(&install.path, "kiln/data/characters")?;
            if !root.is_dir() {
                return Ok(out);
            }
            let mut entries: Vec<_> = std::fs::read_dir(&root)?.flatten().map(|e| (String::new(), e)).collect();
            // the item values that travel with the characters: the same file names, one folder down
            let items = restore_path(&install.path, "kiln/data/characters/items")?;
            if items.is_dir() {
                entries.extend(std::fs::read_dir(&items)?.flatten().map(|e| (CHARACTER_ITEMS.to_string(), e)));
            }
            entries.sort_by_key(|(folder, e)| (folder.clone(), e.file_name()));
            match format {
                SlotFormat::Ksd => {
                    let Some(g) = entity_guid else { return Ok(out) };
                    let compact = g.replace('-', "").to_ascii_lowercase();
                    let hyph = g.to_ascii_lowercase();
                    let wanted = [
                        format!("{compact}.json"),
                        format!("{compact}.json.prev"),
                        format!("{hyph}.json"),
                    ];
                    for (folder, e) in entries {
                        let name = e.file_name().to_string_lossy().into_owned();
                        if !wanted.iter().any(|w| w.eq_ignore_ascii_case(&name)) {
                            continue;
                        }
                        let path = e.path();
                        let md = std::fs::symlink_metadata(&path)?;
                        if crate::util::is_link_path(&path, &md) {
                            return Err(Error::new(ErrorCode::Refused, format!("refusing symlinked Kiln data: {}", path.display())));
                        }
                        if md.file_type().is_file() {
                            out.push(("kiln-characters".into(), format!("{folder}{name}"), path));
                        }
                    }
                }
                SlotFormat::LegacyCharacters => {
                    for (folder, e) in entries {
                        let name = e.file_name().to_string_lossy().into_owned();
                        if name.ends_with(".kiln-tmp") || name.ends_with(".kiln-editor-lock") {
                            continue;
                        }
                        let path = e.path();
                        let md = std::fs::symlink_metadata(&path)?;
                        if crate::util::is_link_path(&path, &md) {
                            return Err(Error::new(
                                ErrorCode::Refused,
                                format!("refusing symlinked Kiln data: {}", path.display()),
                            ));
                        }
                        if md.file_type().is_file() {
                            out.push(("kiln-characters".into(), format!("{folder}{name}"), path));
                        }
                    }
                }
                SlotFormat::LegacyHex => {}
            }
        }
    }

    Ok(out)
}

/// Collects per-world Kiln files (`kiln-transient` `.bin`/`.log`, `kiln-spawn` `.json`) for a world slot.
fn collect_world_files_for_slot(
    install: &GameInstall,
    kind: ArchiveKind,
    format: SlotFormat,
    slot_key: &str,
    entity_guid: Option<&str>,
) -> Result<Vec<(String, String, PathBuf)>> {
    if install.kind != GameKind::Client || kind != ArchiveKind::World {
        return Ok(Vec::new());
    }
    let mut ids = BTreeSet::new();
    if let Some(g) = entity_guid
        && let Some(id) = normalize_world_id(g)
    {
        ids.insert(id);
    }
    if format == SlotFormat::LegacyHex
        && let Some(id) = normalize_world_id(slot_key)
    {
        ids.insert(id);
    }
    if ids.is_empty() {
        return Ok(Vec::new());
    }
    collect_world_files(Some(&install.path), &[], Some(&ids), true)
}

// ---- slot discovery ----

struct GroupedSlot {
    dir: SaveDir,
    subdir: String,
    id: SlotIdentity,
    /// `(rel_in_dir, basename, abs_path, size, modified_time)`
    files: Vec<(String, String, PathBuf, u64, SystemTime)>,
}

/// The save files of `saves` grouped into worlds and characters: the ones the game loads, or (`old`) the old copies in
/// its `migrated` folders.
fn scan_grouped_slots(saves: &[SaveDir], old: bool) -> Result<Vec<GroupedSlot>> {
    let mut map: BTreeMap<(String, String, String), GroupedSlot> = BTreeMap::new();
    for d in saves {
        if is_kiln_dir_label(&d.label) {
            continue;
        }
        for (rel, abs) in files_of(d)? {
            if is_old_copy(d, &rel) != old {
                continue;
            }
            let (sub, file) = split_rel(&rel);
            let sub = sub.to_string();
            let file_name = file.to_string();
            let Some(ident) = classify_save_file(&file_name) else {
                continue;
            };
            let md = std::fs::metadata(&abs)?;
            let mtime = md.modified().unwrap_or(UNIX_EPOCH);
            let key = (d.label.clone(), sub.clone(), ident.slot_key.clone());
            let entry = map.entry(key).or_insert_with(|| GroupedSlot {
                dir: d.clone(),
                subdir: sub,
                id: ident.clone(),
                files: Vec::new(),
            });
            if ident.is_primary {
                entry.id.is_primary = true;
            }
            entry.files.push((rel, file_name, abs, md.len(), mtime));
        }
    }
    let mut groups: Vec<GroupedSlot> = map.into_values().collect();
    for g in &mut groups {
        // Put the primary file first, then deterministic alphabetical order.
        g.files.sort_by(|a, b| {
            let ap = classify_save_file(&a.1).is_some_and(|i| i.is_primary);
            let bp = classify_save_file(&b.1).is_some_and(|i| i.is_primary);
            bp.cmp(&ap).then_with(|| a.1.cmp(&b.1))
        });
    }
    groups.sort_by(|a, b| {
        a.id.kind
            .cmp(&b.id.kind)
            .then_with(|| a.id.slot_index.unwrap_or(u32::MAX).cmp(&b.id.slot_index.unwrap_or(u32::MAX)))
            .then_with(|| a.id.slot_key.cmp(&b.id.slot_key))
            .then_with(|| a.dir.label.cmp(&b.dir.label))
            .then_with(|| a.subdir.cmp(&b.subdir))
    });
    Ok(groups)
}

fn to_logical_slot(install: &GameInstall, g: &GroupedSlot) -> Result<LogicalSaveSlot> {
    let primary = &g.files[0];
    let entity_guid = read_sv2c_guid(&primary.2);
    let display_name = read_display_name(g.id.kind, g.id.format, &primary.2);
    let sidecars = collect_kiln_sidecars(install, g.id.kind, g.id.format, &g.id.slot_key, entity_guid.as_deref())?;
    let world_files = collect_world_files_for_slot(install, g.id.kind, g.id.format, &g.id.slot_key, entity_guid.as_deref())?;
    let kiln_total = sidecars.len() + world_files.len();
    let total_size: u64 = g.files.iter().map(|f| f.3).sum();
    let newest = g.files.iter().map(|f| f.4).max().unwrap_or(UNIX_EPOCH);
    let id = format!("{}:{}:{}", g.dir.label, g.subdir, g.id.slot_key);
    Ok(LogicalSaveSlot {
        id,
        kind: g.id.kind,
        format: g.id.format,
        slot_key: g.id.slot_key.clone(),
        slot_index: g.id.slot_index,
        primary_file: primary.1.clone(),
        primary_path: primary.2.display().to_string(),
        files: g.files.iter().map(|f| f.1.clone()).collect(),
        file_count: g.files.len() as u32,
        size: total_size,
        modified: rfc3339(newest),
        dir_label: g.dir.label.clone(),
        subdir: g.subdir.clone(),
        steam_id: g.dir.steam_id.clone(),
        steam_cloud: g.dir.steam_id.is_some(),
        entity_guid,
        display_name,
        has_kiln_data: kiln_total > 0,
        kiln_data_files: kiln_total as u32,
    })
}

pub fn list_slots_in(install: &GameInstall, saves: &[SaveDir]) -> Result<Vec<LogicalSaveSlot>> {
    let groups = scan_grouped_slots(saves, false)?;
    groups.iter().map(|g| to_logical_slot(install, g)).collect()
}

pub fn list_slots(install: &GameInstall) -> Result<Vec<LogicalSaveSlot>> {
    list_slots_in(install, &super::save_dirs(install)?)
}

/// (0.2.0-dev.33.33) A `migrated` folder that holds saves of the old format, and how many worlds and characters.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OldSaveCopies {
    pub folder: String,
    pub count: u32,
}

/// The `migrated` folders of `saves` that hold saves of the old format, by path. Empty when there are none.
pub fn old_copies_in(saves: &[SaveDir]) -> Result<Vec<OldSaveCopies>> {
    let mut folders: BTreeMap<PathBuf, u32> = BTreeMap::new();
    for g in scan_grouped_slots(saves, true)? {
        let mut folder = g.dir.path.clone();
        for part in g.subdir.split('/') {
            folder.push(part);
            if is_old_copy_dir(part) {
                break;
            }
        }
        *folders.entry(folder).or_default() += 1;
    }
    Ok(folders.into_iter().map(|(folder, count)| OldSaveCopies { folder: folder.display().to_string(), count }).collect())
}

pub fn old_copies(install: &GameInstall) -> Result<Vec<OldSaveCopies>> {
    old_copies_in(&super::save_dirs(install)?)
}

// ---- archive storage ----

pub fn archives_root(dirs: &DataDirs, install: &GameInstall) -> PathBuf {
    dirs.backups().join("save-archives").join(&install.id)
}

fn check_archive_id(id: &str) -> Result<()> {
    if id.is_empty()
        || id.len() > 96
        || !id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
    {
        return Err(Error::invalid(format!("invalid archive id: {id:?}")));
    }
    Ok(())
}

pub fn archive_dir(dirs: &DataDirs, install: &GameInstall, archive_id: &str) -> Result<PathBuf> {
    crate::game::check_install_id(&install.id)?;
    check_archive_id(archive_id)?;
    let dir = archives_root(dirs, install).join(archive_id);
    crate::engine_mods::refuse_symlink_path(&dirs.backups(), &dir)?;
    let archive_json = dir.join(ARCHIVE_JSON);
    if !std::fs::symlink_metadata(&dir).is_ok_and(|m| m.is_dir() && !crate::util::is_link_path(&dir, &m))
        || !std::fs::symlink_metadata(&archive_json)
            .is_ok_and(|m| m.is_file() && !crate::util::is_link_path(&archive_json, &m))
    {
        return Err(Error::not_found(format!("no save archive {archive_id} for {}", install.id)));
    }
    let m = read_manifest_from(&dir)?;
    if m.archive.game_id != install.id || m.archive.id != archive_id {
        return Err(Error::new(
            ErrorCode::Schema,
            format!("archive {archive_id} manifest identity mismatch"),
        ));
    }
    Ok(dir)
}

fn compute_manifest_sha256(entries: &[ArchiveEntry]) -> String {
    let mut rows: Vec<(&str, &str, &str, u64, &str)> = entries
        .iter()
        .map(|e| (e.role.as_str(), e.dir.as_str(), e.rel.as_str(), e.size, e.sha256.as_str()))
        .collect();
    rows.sort();
    let mut buf = String::new();
    for (role, dir, rel, size, sha) in rows {
        buf.push_str(&format!("{role}|{dir}|{rel}|{size}|{sha}\n"));
    }
    hash::sha256_hex(buf.as_bytes())
}

fn slug_for_id(name: &str) -> String {
    let mut s = String::new();
    for c in name.to_ascii_lowercase().chars() {
        if c.is_ascii_alphanumeric() {
            s.push(c);
        } else if !s.ends_with('-') && !s.is_empty() {
            s.push('-');
        }
        if s.len() >= 28 {
            break;
        }
    }
    let s = s.trim_matches('-').to_string();
    if s.is_empty() { "save".into() } else { s }
}

fn next_archive_id(root: &Path, now: SystemTime, name: &str) -> String {
    let base = format!("{}-{}", stamp(now), slug_for_id(name));
    if !root.join(&base).exists() && !root.join(format!(".{base}.partial")).exists() {
        return base;
    }
    for n in 2u32.. {
        let cand = format!("{base}-{n}");
        if !root.join(&cand).exists() && !root.join(format!(".{cand}.partial")).exists() {
            return cand;
        }
    }
    base
}

fn read_manifest_from(dir: &Path) -> Result<ArchiveManifest> {
    let text = std::fs::read_to_string(dir.join(ARCHIVE_JSON))?;
    let m: ArchiveManifest = serde_json::from_str(&text)?;
    if m.format != 1 {
        return Err(Error::new(
            ErrorCode::Unsupported,
            format!("save archive format {} (this Kiln reads format 1)", m.format),
        ));
    }
    Ok(m)
}

/// Independently reads `archive.json` and verifies EVERY archived entry is a regular file on disk whose byte length and
/// SHA-256 match the manifest, and whose overall `manifest_sha256` digest matches.
fn verify_archive_dir(dir: &Path) -> Result<ArchiveManifest> {
    let dir_md = std::fs::symlink_metadata(dir)?;
    if !dir_md.file_type().is_dir() {
        return Err(Error::new(ErrorCode::Refused, format!("archive root is not a real folder: {}", dir.display())));
    }
    let m = read_manifest_from(dir)?;
    crate::game::check_install_id(&m.archive.game_id)?;
    check_archive_id(&m.archive.id)?;
    if !m.archive.source_subdir.is_empty() {
        backup_relative(&m.archive.source_subdir)?;
    }
    let expected_digest = compute_manifest_sha256(&m.entries);
    if !m.archive.manifest_sha256.eq_ignore_ascii_case(&expected_digest) {
        return Err(Error::new(
            ErrorCode::HashMismatch,
            format!("archive {} manifest checksum mismatch", m.archive.id),
        ));
    }
    if m.entries.is_empty() {
        return Err(Error::new(ErrorCode::Schema, format!("archive {} contains no files", m.archive.id)));
    }
    let mut verified_sv2c_worlds: BTreeSet<String> = BTreeSet::new();
    for e in &m.entries {
        backup_relative(&e.dir)?;
        if e.dir.contains('/') {
            return Err(Error::new(ErrorCode::Schema, "bad archive folder label"));
        }
        backup_relative(&e.rel)?;
        if e.role == "slot" {
            let (_, file) = split_rel(&e.rel);
            let valid_slot = classify_save_file(file).is_some_and(|id| {
                id.format == m.archive.slot_format && id.slot_key.eq_ignore_ascii_case(&m.archive.original_slot)
            });
            if !valid_slot {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("archive entry {:?} does not match slot {:?}", e.rel, m.archive.original_slot),
                ));
            }
        } else if kiln_restore_folder(&e.role).is_none() || e.role != e.dir {
            return Err(Error::new(ErrorCode::Schema, format!("bad archive entry role {:?}", e.role)));
        }
        let p = restore_path(dir, &format!("{}/{}", e.dir, e.rel))?;
        let md = std::fs::symlink_metadata(&p)?;
        if !md.file_type().is_file() {
            return Err(Error::new(ErrorCode::Refused, format!("archive entry is not a regular file: {}", e.rel)));
        }
        let (got_sha, got_size) = hash::sha256_file(&p)?;
        if got_size != e.size || !got_sha.eq_ignore_ascii_case(&e.sha256) {
            return Err(Error::new(
                ErrorCode::HashMismatch,
                format!("archive {}: {}/{} failed integrity verification", m.archive.id, e.dir, e.rel),
            ));
        }
        if e.role == "slot"
            && m.archive.kind == ArchiveKind::World
            && let Some(guid) = read_sv2c_guid(&p)
            && let Some(id) = normalize_world_id(&guid)
        {
            verified_sv2c_worlds.insert(id);
        }
    }
    if m.world_files.is_none() && m.world_files_sha256.is_some() {
        return Err(Error::new(
            ErrorCode::Schema,
            format!("archive {} has worldFilesSha256 without worldFiles", m.archive.id),
        ));
    }
    if let Some(wf) = &m.world_files {
        if m.archive.kind != ArchiveKind::World {
            return Err(Error::new(
                ErrorCode::Schema,
                format!("archive {} is not a world archive and cannot carry worldFiles", m.archive.id),
            ));
        }
        let want_wf = m.world_files_sha256.as_deref().ok_or_else(|| {
            Error::new(
                ErrorCode::Schema,
                format!("archive {} is missing worldFilesSha256", m.archive.id),
            )
        })?;
        let got_wf = compute_manifest_sha256(wf);
        if !want_wf.eq_ignore_ascii_case(&got_wf) {
            return Err(Error::new(
                ErrorCode::HashMismatch,
                format!("archive {} worldFiles checksum mismatch", m.archive.id),
            ));
        }
        let mut allowed_worlds = BTreeSet::new();
        if !verified_sv2c_worlds.is_empty() {
            if let Some(g) = &m.archive.entity_guid
                && let Some(id) = normalize_world_id(g)
                && !verified_sv2c_worlds.contains(&id)
            {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("archive {} entityGuid does not match the archived world file", m.archive.id),
                ));
            }
            allowed_worlds.extend(verified_sv2c_worlds);
        } else if let Some(g) = &m.archive.entity_guid
            && let Some(id) = normalize_world_id(g)
        {
            allowed_worlds.insert(id);
        }
        if m.archive.slot_format == SlotFormat::LegacyHex
            && let Some(id) = normalize_world_id(&m.archive.original_slot)
        {
            allowed_worlds.insert(id);
        }
        let mut seen_wf = BTreeSet::new();
        for e in wf {
            backup_relative(&e.dir)?;
            backup_relative(&e.rel)?;
            let Some(wid) = world_file_id(&e.dir, &e.rel) else {
                return Err(Error::new(ErrorCode::Schema, format!("bad archive world file {}/{}", e.dir, e.rel)));
            };
            if e.role != e.dir || world_file_restore_folder(&e.role).is_none() {
                return Err(Error::new(ErrorCode::Schema, format!("bad archive world file {}/{}", e.dir, e.rel)));
            }
            if !allowed_worlds.contains(&wid) {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("archive {} world file {}/{} does not belong to this world", m.archive.id, e.dir, e.rel),
                ));
            }
            if !seen_wf.insert((e.dir.clone(), e.rel.to_ascii_lowercase())) {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("archive {} has duplicate world file {}/{}", m.archive.id, e.dir, e.rel),
                ));
            }
            let p = restore_path(dir, &format!("{}/{}", e.dir, e.rel))?;
            let md = std::fs::symlink_metadata(&p)?;
            if !md.file_type().is_file() {
                return Err(Error::new(ErrorCode::Refused, format!("archive world file is not a regular file: {}", e.rel)));
            }
            let (got_sha, got_size) = hash::sha256_file(&p)?;
            if got_size != e.size || !got_sha.eq_ignore_ascii_case(&e.sha256) {
                return Err(Error::new(
                    ErrorCode::HashMismatch,
                    format!("archive {}: {}/{} failed integrity verification", m.archive.id, e.dir, e.rel),
                ));
            }
        }
    }
    Ok(m)
}

pub fn verify_archive(dirs: &DataDirs, install: &GameInstall, archive_id: &str) -> Result<ArchiveManifest> {
    let dir = archive_dir(dirs, install, archive_id)?;
    verify_archive_dir(&dir)
}

/// The own name of what an archive holds, from its copy of the save.
fn archived_display_name(dir: &Path, m: &ArchiveManifest) -> Option<String> {
    let entry = m.entries.iter().find(|e| {
        e.role == "slot" && classify_save_file(split_rel(&e.rel).1).is_some_and(|id| id.is_primary)
    })?;
    let copy = restore_path(&restore_path(dir, &entry.dir).ok()?, &entry.rel).ok()?;
    read_display_name(m.archive.kind, m.archive.slot_format, &copy)
}

/// (1.0.0) The worlds and characters inside a save backup, with their own names, worlds first and by slot. A slot that
/// was in Steam's folder and in the local one is there once for each different name.
pub fn backup_slots(dirs: &DataDirs, install: &GameInstall, backup_id: &str) -> Result<Vec<BackupSlot>> {
    let (dir, m) = super::find_backup(dirs, install, backup_id)?;
    let mut out: Vec<BackupSlot> = Vec::new();
    for e in m.entries.iter().filter(|e| !is_kiln_dir_label(&e.dir) && !super::is_old_copy_entry(&e.dir, &e.rel)) {
        let Some(id) = classify_save_file(split_rel(&e.rel).1).filter(|id| id.is_primary) else { continue };
        let display_name = restore_path(&dir, &e.dir)
            .and_then(|d| restore_path(&d, &e.rel))
            .ok()
            .and_then(|p| read_display_name(id.kind, id.format, &p));
        let slot =
            BackupSlot { kind: id.kind, format: id.format, slot_key: id.slot_key, slot_index: id.slot_index, display_name };
        if !out.contains(&slot) {
            out.push(slot);
        }
    }
    out.sort_by(|a, b| {
        (a.kind, a.slot_index.unwrap_or(u32::MAX), &a.slot_key).cmp(&(b.kind, b.slot_index.unwrap_or(u32::MAX), &b.slot_key))
    });
    Ok(out)
}

pub fn list_archives(dirs: &DataDirs, install: &GameInstall) -> Result<Vec<SaveArchive>> {
    crate::game::check_install_id(&install.id)?;
    let root = archives_root(dirs, install);
    let mut out = Vec::new();
    for e in std::fs::read_dir(&root).into_iter().flatten().flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.starts_with('.') {
            continue;
        }
        if !e.file_type().is_ok_and(|t| t.is_dir()) {
            continue;
        }
        let Ok(mut m) = read_manifest_from(&e.path()) else { continue };
        if m.archive.game_id == install.id && m.archive.id == name {
            m.archive.from_old_copies = is_old_copy_dir(&m.archive.source_subdir);
            m.archive.display_name = archived_display_name(&e.path(), &m);
            out.push(m.archive);
        }
    }
    out.sort_by(|a, b| b.created.cmp(&a.created).then_with(|| b.id.cmp(&a.id)));
    Ok(out)
}

fn same_host_path(a: &Path, b: &Path) -> bool {
    if a == b {
        return true;
    }
    match (std::fs::canonicalize(a), std::fs::canonicalize(b)) {
        (Ok(ca), Ok(cb)) => ca == cb,
        _ => false,
    }
}

fn game_is_running(install: &GameInstall) -> Result<bool> {
    Ok(crate::proc::check_game(install)?.is_some())
}

// ---- archive & free slot ----

pub fn archive_slot(
    dirs: &DataDirs,
    install: &GameInstall,
    path: &str,
    name: &str,
    note: Option<&str>,
    free_slot: bool,
) -> Result<ArchiveSlotResult> {
    let saves = super::save_dirs(install)?;
    archive_slot_in(dirs, install, &saves, path, name, note, free_slot, &|| game_is_running(install))
}

#[allow(clippy::too_many_arguments)]
pub fn archive_slot_in(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    path: &str,
    name: &str,
    note: Option<&str>,
    free_slot: bool,
    running: &dyn Fn() -> Result<bool>,
) -> Result<ArchiveSlotResult> {
    let name = name.trim();
    if name.is_empty() || name.chars().count() > 128 {
        return Err(Error::invalid("Give the archive a name (1-128 characters)."));
    }
    crate::game::check_install_id(&install.id)?;
    let req_path = Path::new(path);
    if std::fs::symlink_metadata(req_path).is_ok_and(|m| crate::util::is_link_path(req_path, &m)) {
        return Err(Error::new(ErrorCode::Refused, format!("refusing symlinked save path: {}", req_path.display())));
    }
    let _lock = backup_lock(dirs, install)?;
    let _core = new_build_lock(&install.path)?;
    if free_slot && running()? {
        return Err(Error::new(
            ErrorCode::GameRunning,
            "Quit Enshrouded before archiving and freeing a save slot.",
        ));
    }
    // a profile switch that was cut short would bring back what this frees, or archive the other profile's world
    super::profile_saves::recover_pending_locked(dirs, install, saves, running)?;

    let groups = scan_grouped_slots(saves, false)?;
    let group = groups
        .into_iter()
        .find(|g| g.files.iter().any(|(_, _, abs, _, _)| same_host_path(abs, req_path)))
        .ok_or_else(|| Error::not_found(format!("no archivable world or character save at {path}")))?;

    // Reject symlinks anywhere along the target save directory or its slot files.
    if crate::util::is_link_path(&group.dir.path, &std::fs::symlink_metadata(&group.dir.path)?) {
        return Err(Error::new(ErrorCode::Refused, format!("refusing symlinked save folder: {}", group.dir.path.display())));
    }
    for (rel, _, _, _, _) in &group.files {
        restore_path(&group.dir.path, rel)?;
    }

    let entity_guid = read_sv2c_guid(&group.files[0].2);
    let sidecars = collect_kiln_sidecars(
        install,
        group.id.kind,
        group.id.format,
        &group.id.slot_key,
        entity_guid.as_deref(),
    )?;

    let root = archives_root(dirs, install);
    crate::durable::ensure_dir(&root)?;
    remove_stale_partials(&root);
    let now = SystemTime::now();
    let id = next_archive_id(&root, now, name);
    let partial = root.join(format!(".{id}.partial"));
    let final_dir = root.join(&id);
    crate::engine_mods::refuse_symlink_path(&dirs.backups(), &final_dir)?;
    let _ = std::fs::remove_dir_all(&partial);
    std::fs::create_dir_all(&partial)?;

    let mut entries: Vec<ArchiveEntry> = Vec::new();
    let mut world_file_entries: Vec<ArchiveEntry> = Vec::new();
    // Remember active slot files `(abs_path, basename, expected_size, expected_sha256)` for pre-delete verification.
    let mut active_files: Vec<(PathBuf, String, u64, String)> = Vec::new();

    let stage_res = (|| -> Result<()> {
        backup_relative(&group.dir.label)?;
        if group.dir.label.contains('/') {
            return Err(Error::new(ErrorCode::Schema, "bad save folder label"));
        }
        for (rel, basename, abs, _, _) in &group.files {
            backup_relative(rel)?;
            let dst = partial.join(&group.dir.label).join(rel);
            let (size, sha256) = copy_verified(abs, &dst)?;
            crate::durable::flush_file(&dst)?;
            active_files.push((abs.clone(), basename.clone(), size, sha256.clone()));
            entries.push(ArchiveEntry {
                role: "slot".into(),
                dir: group.dir.label.clone(),
                rel: rel.clone(),
                source: abs.display().to_string(),
                size,
                sha256,
            });
        }
        for (label, rel, abs) in &sidecars {
            backup_relative(label)?;
            backup_relative(rel)?;
            let dst = partial.join(label).join(rel);
            let (size, sha256) = copy_verified(abs, &dst)?;
            crate::durable::flush_file(&dst)?;
            entries.push(ArchiveEntry {
                role: label.clone(),
                dir: label.clone(),
                rel: rel.clone(),
                source: abs.display().to_string(),
                size,
                sha256,
            });
        }
        for attempt in 1..=3 {
            world_file_entries.clear();
            let world_file_sources = collect_world_files_for_slot(
                install,
                group.id.kind,
                group.id.format,
                &group.id.slot_key,
                entity_guid.as_deref(),
            )?;
            let mut copied_wf = Vec::new();
            let wf_res = (|| -> Result<()> {
                for (_i, (label, rel, abs)) in world_file_sources.iter().enumerate() {
                    backup_relative(label)?;
                    backup_relative(rel)?;
                    #[cfg(test)]
                    super::tests::check_fault(super::tests::RestoreStep::BackupWrite(_i))?;
                    let dst = partial.join(label).join(rel);
                    let (size, sha256) = copy_verified(abs, &dst)?;
                    crate::durable::flush_file(&dst)?;
                    copied_wf.push((label.clone(), rel.clone(), abs.clone(), size, sha256.clone()));
                    world_file_entries.push(ArchiveEntry {
                        role: label.clone(),
                        dir: label.clone(),
                        rel: rel.clone(),
                        source: abs.display().to_string(),
                        size,
                        sha256,
                    });
                }
                verify_transient_pairs(&copied_wf)
            })();
            match wf_res {
                Ok(()) => break,
                Err(e) if e.code == ErrorCode::HashMismatch && attempt < 3 => {
                    let _ = std::fs::remove_dir_all(partial.join(WORLD_FILE_TRANSIENT));
                    let _ = std::fs::remove_dir_all(partial.join(WORLD_FILE_SPAWN));
                    std::thread::sleep(std::time::Duration::from_millis(100));
                }
                Err(e) => return Err(e),
            }
        }
        Ok(())
    })();

    if let Err(e) = stage_res {
        #[cfg(test)]
        if super::tests::is_power_cut(&e) {
            return Err(e);
        }
        let _ = std::fs::remove_dir_all(&partial);
        return Err(e);
    }

    let manifest_sha256 = compute_manifest_sha256(&entries);
    let (world_files, world_files_sha256) = if group.id.kind == ArchiveKind::World {
        let sha = compute_manifest_sha256(&world_file_entries);
        (Some(world_file_entries), Some(sha))
    } else {
        (None, None)
    };
    let wf_count = world_files.as_ref().map_or(0, Vec::len);
    let wf_bytes: u64 = world_files.as_ref().map_or(0, |v| v.iter().map(|e| e.size).sum());
    let note = note.map(str::trim).filter(|s| !s.is_empty()).map(str::to_string);
    let mut archive = SaveArchive {
        id: id.clone(),
        game_id: install.id.clone(),
        name: name.to_string(),
        kind: group.id.kind,
        slot_format: group.id.format,
        original_slot: group.id.slot_key.clone(),
        original_slot_index: group.id.slot_index,
        source_dir_label: group.dir.label.clone(),
        source_subdir: group.subdir.clone(),
        steam_id: group.dir.steam_id.clone(),
        entity_guid,
        created: rfc3339(now),
        note,
        // Record `freed_slot = false` until active slot files are actually verified & removed.
        freed_slot: false,
        has_kiln_data: !sidecars.is_empty() || wf_count > 0,
        files: (entries.len() + wf_count) as u32,
        bytes: entries.iter().map(|e| e.size).sum::<u64>() + wf_bytes,
        manifest_sha256,
        from_old_copies: false,
        display_name: None,
    };
    let mut manifest = ArchiveManifest {
        format: 1,
        archive: archive.clone(),
        entries,
        world_files,
        world_files_sha256,
    };
    let mut json = serde_json::to_vec_pretty(&manifest)?;
    json.push(b'\n');

    let publish_res = (|| -> Result<()> {
        #[cfg(test)]
        super::tests::check_fault(super::tests::RestoreStep::BackupManifest)?;
        crate::durable::replace(&partial.join(ARCHIVE_JSON), &json)?;
        crate::durable::flush_tree(&partial)?;
        #[cfg(test)]
        super::tests::check_fault(super::tests::RestoreStep::BackupPublish)?;
        crate::durable::rename_dir(&partial, &final_dir)
    })();
    if let Err(e) = publish_res {
        #[cfg(test)]
        if super::tests::is_power_cut(&e) {
            return Err(e);
        }
        let _ = std::fs::remove_dir_all(&partial);
        return Err(e);
    }

    #[cfg(test)]
    tests::run_hook(tests::ArchiveHook::AfterPublish, &final_dir, &active_files);

    let mut freed_files = Vec::new();
    if free_slot {
        // 1. Independently verify the published archive on disk BEFORE touching any active save file.
        verify_archive_dir(&final_dir)?;

        // 2. Re-check game is still closed.
        if running()? {
            return Err(Error::new(
                ErrorCode::GameRunning,
                format!(
                    "Enshrouded started while archiving; active save was kept. Archive {id} is already saved."
                ),
            ));
        }

        // 3. Verify no active save file changed on disk between archiving and deletion (e.g. Steam Cloud sync).
        for (abs, basename, want_size, want_sha) in &active_files {
            let (got_sha, got_size) = hash::sha256_file(abs)?;
            if got_size != *want_size || !got_sha.eq_ignore_ascii_case(want_sha) {
                return Err(Error::new(
                    ErrorCode::Conflict,
                    format!(
                        "{basename} changed after archiving; active save was kept to prevent data loss. Archive {id} was saved."
                    ),
                ));
            }
        }

        // 4. All checks passed: remove active slot files to free the game slot.
        let mut parents = BTreeSet::new();
        for (abs, basename, _, _) in &active_files {
            std::fs::remove_file(abs).map_err(|e| {
                Error::new(
                    ErrorCode::Io,
                    format!(
                        "Could not remove {basename} to free the slot ({e}). Your save is safely archived as {id}."
                    ),
                )
            })?;
            freed_files.push(basename.clone());
            if let Some(p) = abs.parent() {
                parents.insert(p.to_path_buf());
            }
        }
        for p in parents {
            let _ = crate::durable::flush_dir(&p);
        }
        archive.freed_slot = true;
        manifest.archive.freed_slot = true;
        if let Ok(mut updated_json) = serde_json::to_vec_pretty(&manifest) {
            updated_json.push(b'\n');
            let _ = crate::durable::replace(&final_dir.join(ARCHIVE_JSON), &updated_json);
        }
    }

    Ok(ArchiveSlotResult {
        archive,
        freed_files,
        steam_cloud_warning: group.dir.steam_id.is_some(),
    })
}

// ---- slot occupancy & remapping ----

fn resolve_target_dir<'a>(saves: &'a [SaveDir], archive: &SaveArchive) -> Result<&'a SaveDir> {
    // An old copy goes back to where it came from or stays in the archive: anywhere else (Steam's remote/ has no sub
    // folders) a file of its name is a save the game loads.
    if is_old_copy_dir(&archive.source_subdir) {
        return saves
            .iter()
            .find(|d| d.label == archive.source_dir_label && d.recursive && !is_kiln_dir_label(&d.label))
            .ok_or_else(|| {
                Error::new(ErrorCode::Refused, "The folder this old copy came from is not there, so it stays in the archive.")
            });
    }
    if let Some(d) = saves.iter().find(|d| d.label == archive.source_dir_label && !is_kiln_dir_label(&d.label)) {
        return Ok(d);
    }
    if archive.steam_id.is_some()
        && let Some(d) = saves.iter().find(|d| d.steam_id.is_some())
    {
        return Ok(d);
    }
    saves
        .iter()
        .find(|d| !is_kiln_dir_label(&d.label))
        .ok_or_else(|| Error::new(ErrorCode::Refused, "No save folder is available to restore into."))
}

fn candidate_slots(kind: ArchiveKind, format: SlotFormat) -> Vec<(String, Option<u32>, String)> {
    match (kind, format) {
        (ArchiveKind::World, SlotFormat::Ksd) => (0..MAX_SLOTS)
            .map(|i| (format!("world{i}"), Some(i), format!("world{i}.ksd")))
            .collect(),
        (ArchiveKind::Character, SlotFormat::Ksd) => (0..MAX_SLOTS)
            .map(|i| (format!("character{i}"), Some(i), format!("character{i}.ksd")))
            .collect(),
        (ArchiveKind::World, SlotFormat::LegacyHex) => LEGACY_WORLD_SLOTS
            .iter()
            .enumerate()
            .map(|(i, hex)| ((*hex).to_string(), Some(i as u32), (*hex).to_string()))
            .collect(),
        (ArchiveKind::Character, SlotFormat::LegacyCharacters) => {
            vec![("characters".to_string(), None, "characters".to_string())]
        }
        _ => Vec::new(),
    }
}

fn validate_target_slot(kind: ArchiveKind, format: SlotFormat, slot: &str) -> Result<String> {
    let low = slot.trim().to_ascii_lowercase();
    match (kind, format) {
        (ArchiveKind::World, SlotFormat::Ksd) => {
            let digits = low
                .strip_prefix("world")
                .filter(|d| !d.is_empty() && d.bytes().all(|b| b.is_ascii_digit()))
                .ok_or_else(|| Error::invalid(format!("invalid world slot {slot:?} (expected world0..world9)")))?;
            let idx: u32 = digits.parse().map_err(|_| Error::invalid("invalid world slot index"))?;
            if idx >= MAX_SLOTS {
                return Err(Error::invalid(format!("world slot {idx} is out of Enshrouded's 0..9 range")));
            }
            Ok(format!("world{idx}"))
        }
        (ArchiveKind::Character, SlotFormat::Ksd) => {
            let digits = low
                .strip_prefix("character")
                .filter(|d| !d.is_empty() && d.bytes().all(|b| b.is_ascii_digit()))
                .ok_or_else(|| Error::invalid(format!("invalid character slot {slot:?} (expected character0..character9)")))?;
            let idx: u32 = digits.parse().map_err(|_| Error::invalid("invalid character slot index"))?;
            if idx >= MAX_SLOTS {
                return Err(Error::invalid(format!("character slot {idx} is out of Enshrouded's 0..9 range")));
            }
            Ok(format!("character{idx}"))
        }
        (ArchiveKind::World, SlotFormat::LegacyHex) => {
            if low.len() == 8 && low.bytes().all(|b| b.is_ascii_hexdigit()) {
                Ok(low)
            } else {
                Err(Error::invalid(format!("invalid legacy world slot {slot:?} (expected 8 hex digits)")))
            }
        }
        (ArchiveKind::Character, SlotFormat::LegacyCharacters) => {
            if low == "characters" {
                Ok(low)
            } else {
                Err(Error::invalid(format!("legacy character archive restores to \"characters\", not {slot:?}")))
            }
        }
        _ => Err(Error::invalid("unsupported archive kind/format combination")),
    }
}

fn effective_subdir<'a>(target_dir: &SaveDir, archive: &'a SaveArchive) -> &'a str {
    if target_dir.recursive {
        archive.source_subdir.as_str()
    } else {
        ""
    }
}

fn existing_files_in_slot(dir: &SaveDir, subdir: &str, slot_key: &str) -> Result<Vec<(String, PathBuf)>> {
    let mut out = Vec::new();
    for (rel, abs) in files_of(dir)? {
        let (sub, file) = split_rel(&rel);
        if sub != subdir {
            continue;
        }
        if classify_save_file(file).is_some_and(|id| id.slot_key.eq_ignore_ascii_case(slot_key)) {
            out.push((file.to_string(), abs));
        }
    }
    Ok(out)
}

/// The first file of an archived old copy whose place in the `migrated` folder holds something else. Nothing there is
/// ever written over: the game reads none of it, so neither copy is worth the other.
fn other_old_copy(dir: &SaveDir, m: &ArchiveManifest) -> Result<Option<String>> {
    for e in m.entries.iter().filter(|e| e.role == "slot") {
        let file = split_rel(&e.rel).1;
        let there = restore_path(&dir.path, &join_rel(&m.archive.source_subdir, file))?;
        match std::fs::symlink_metadata(&there) {
            Ok(md) if md.is_file() && md.len() == e.size && hash::sha256_file(&there)?.0.eq_ignore_ascii_case(&e.sha256) => {}
            Ok(_) => return Ok(Some(file.to_string())),
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => {}
            Err(err) => return Err(err.into()),
        }
    }
    Ok(None)
}

pub fn slot_options_in(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    archive_id: &str,
) -> Result<Vec<SlotOccupancy>> {
    let dir = archive_dir(dirs, install, archive_id)?;
    let m = read_manifest_from(&dir)?;
    let target_dir = resolve_target_dir(saves, &m.archive)?;
    let subdir = effective_subdir(target_dir, &m.archive);
    let mut cands = candidate_slots(m.archive.kind, m.archive.slot_format);
    if is_old_copy_dir(&m.archive.source_subdir) {
        // an old copy has no slot of the game to go to, only the place it came from
        cands = vec![(m.archive.original_slot.clone(), m.archive.original_slot_index, m.archive.original_slot.clone())];
    } else if m.archive.slot_format == SlotFormat::LegacyHex
        && !cands.iter().any(|(k, _, _)| k.eq_ignore_ascii_case(&m.archive.original_slot))
    {
        cands.insert(0, (m.archive.original_slot.clone(), m.archive.original_slot_index, m.archive.original_slot.clone()));
    }

    let mut out = Vec::new();
    for (slot_key, slot_index, file) in cands {
        let mut existing_name = None;
        let existing = if is_old_copy_dir(&m.archive.source_subdir) {
            other_old_copy(target_dir, &m)?.into_iter().collect()
        } else {
            let found = existing_files_in_slot(target_dir, subdir, &slot_key)?;
            existing_name = found
                .iter()
                .find(|(f, _)| classify_save_file(f).is_some_and(|id| id.is_primary))
                .and_then(|(_, path)| read_display_name(m.archive.kind, m.archive.slot_format, path));
            found.into_iter().map(|(f, _)| f).collect::<Vec<_>>()
        };
        let is_original = slot_key.eq_ignore_ascii_case(&m.archive.original_slot);
        out.push(SlotOccupancy {
            slot_key,
            slot_index,
            file,
            occupied: !existing.is_empty(),
            existing_file: existing.into_iter().next(),
            existing_name,
            is_original,
            recommended: false,
            target_dir_label: target_dir.label.clone(),
            steam_cloud: target_dir.steam_id.is_some(),
        });
    }

    // Recommend original slot if free, else first free slot.
    if let Some(orig) = out.iter_mut().find(|s| s.is_original && !s.occupied) {
        orig.recommended = true;
    } else if let Some(first_free) = out.iter_mut().find(|s| !s.occupied) {
        first_free.recommended = true;
    }

    Ok(out)
}

pub fn slot_options(dirs: &DataDirs, install: &GameInstall, archive_id: &str) -> Result<Vec<SlotOccupancy>> {
    slot_options_in(dirs, install, &super::save_dirs(install)?, archive_id)
}

fn remap_slot_rel(
    format: SlotFormat,
    original_slot: &str,
    target_slot: &str,
    target_sub: &str,
    rel: &str,
) -> Result<String> {
    let (_, file) = split_rel(rel);
    let valid = classify_save_file(file)
        .is_some_and(|id| id.format == format && id.slot_key.eq_ignore_ascii_case(original_slot));
    if !valid {
        return Err(Error::new(
            ErrorCode::Schema,
            format!("archived file {file:?} does not match original slot {original_slot:?}"),
        ));
    }
    if original_slot.eq_ignore_ascii_case(target_slot) {
        return Ok(join_rel(target_sub, file));
    }
    let remapped = match format {
        SlotFormat::Ksd => format!("{target_slot}.ksd"),
        SlotFormat::LegacyHex => {
            if file.len() >= 8 && file.is_char_boundary(8) && file[..8].eq_ignore_ascii_case(original_slot) {
                format!("{target_slot}{}", &file[8..])
            } else {
                return Err(Error::new(
                    ErrorCode::Schema,
                    format!("archived file {file:?} does not match original slot {original_slot:?}"),
                ));
            }
        }
        SlotFormat::LegacyCharacters => file.to_string(),
    };
    Ok(join_rel(target_sub, &remapped))
}

fn remap_legacy_kiln_rel(
    archive: &SaveArchive,
    label: &str,
    rel: &str,
    target_slot: &str,
) -> String {
    // Only remap Kiln sidecars for legacy hex worlds without an SV2C GUID (where sidecar paths are keyed by slot hex).
    // SV2C worlds & characters key sidecars by the GUID inside the binary header, so those paths stay identical.
    if archive.slot_format != SlotFormat::LegacyHex
        || archive.entity_guid.is_some()
        || archive.original_slot.eq_ignore_ascii_case(target_slot)
    {
        return rel.to_string();
    }
    match label {
        "kiln-worlds" | "kiln-terrain" => {
            if let Some((first, rest)) = rel.split_once('/')
                && first.eq_ignore_ascii_case(&archive.original_slot)
            {
                return format!("{target_slot}/{rest}");
            }
            rel.to_string()
        }
        "kiln-worldtables" | "kiln-build-regions" => {
            if let Some(stem) = rel.strip_suffix(".json").or_else(|| rel.strip_suffix(".JSON"))
                && stem.eq_ignore_ascii_case(&archive.original_slot)
            {
                return format!("{target_slot}.json");
            }
            rel.to_string()
        }
        WORLD_FILE_TRANSIENT => {
            if let Some(ext) = rel.strip_prefix(&archive.original_slot).filter(|e| e.eq_ignore_ascii_case(".bin") || e.eq_ignore_ascii_case(".log")) {
                return format!("{target_slot}{ext}");
            }
            let low = rel.to_ascii_lowercase();
            if let Some(ext) = low.strip_prefix(&archive.original_slot.to_ascii_lowercase()).filter(|e| *e == ".bin" || *e == ".log") {
                return format!("{target_slot}{ext}");
            }
            rel.to_string()
        }
        WORLD_FILE_SPAWN => {
            if let Some(stem) = rel.strip_suffix(".json").or_else(|| rel.strip_suffix(".JSON"))
                && stem.eq_ignore_ascii_case(&archive.original_slot)
            {
                return format!("{target_slot}.json");
            }
            rel.to_string()
        }
        _ => rel.to_string(),
    }
}

// ---- restore & delete ----

pub fn restore_archive(
    dirs: &DataDirs,
    install: &GameInstall,
    archive_id: &str,
    target_slot: Option<&str>,
    allow_overwrite: bool,
) -> Result<RestoreArchiveResult> {
    let saves = super::save_dirs(install)?;
    restore_archive_in(
        dirs,
        install,
        &saves,
        archive_id,
        target_slot,
        allow_overwrite,
        &|| game_is_running(install),
    )
}

#[allow(clippy::too_many_arguments)]
pub fn restore_archive_in(
    dirs: &DataDirs,
    install: &GameInstall,
    saves: &[SaveDir],
    archive_id: &str,
    target_slot: Option<&str>,
    allow_overwrite: bool,
    running: &dyn Fn() -> Result<bool>,
) -> Result<RestoreArchiveResult> {
    let _lock = backup_lock(dirs, install)?;
    let _core = new_build_lock(&install.path)?;
    if running()? {
        return Err(Error::new(
            ErrorCode::GameRunning,
            "Quit Enshrouded before restoring an archived save.",
        ));
    }
    // a profile switch that was cut short would take the restored world out of its slot again
    super::profile_saves::recover_pending_locked(dirs, install, saves, running)?;

    let dir = archive_dir(dirs, install, archive_id)?;
    // Verify EVERY archived file before touching any live file.
    let m = verify_archive_dir(&dir)?;
    let target_dir = resolve_target_dir(saves, &m.archive)?;
    if crate::util::is_link_path(&target_dir.path, &std::fs::symlink_metadata(&target_dir.path)?) {
        return Err(Error::new(
            ErrorCode::Refused,
            format!("refusing symlinked target save folder: {}", target_dir.path.display()),
        ));
    }
    let subdir = effective_subdir(target_dir, &m.archive);
    let old_copy = is_old_copy_dir(&m.archive.source_subdir);

    let chosen_slot = match target_slot {
        Some(s) if old_copy && !s.trim().eq_ignore_ascii_case(&m.archive.original_slot) => {
            return Err(Error::invalid("An old copy goes back where it came from, not into another slot."));
        }
        Some(s) => validate_target_slot(m.archive.kind, m.archive.slot_format, s)?,
        None if old_copy => m.archive.original_slot.clone(),
        None => {
            let opts = slot_options_in(dirs, install, saves, archive_id)?;
            opts.into_iter()
                .find(|o| o.recommended)
                .map(|o| o.slot_key)
                .ok_or_else(|| {
                    Error::new(
                        ErrorCode::Conflict,
                        "All save slots are currently occupied. Archive and free a slot first, or choose a slot to replace.",
                    )
                })?
        }
    };

    if old_copy && let Some(file) = other_old_copy(target_dir, &m)? {
        return Err(Error::new(
            ErrorCode::Conflict,
            format!("{subdir} already has a different {file}. Kiln doesn't replace it, so this old copy stays in the archive."),
        ));
    }
    let existing_in_slot = if old_copy { Vec::new() } else { existing_files_in_slot(target_dir, subdir, &chosen_slot)? };
    if !existing_in_slot.is_empty() && !allow_overwrite {
        return Err(Error::new(
            ErrorCode::Conflict,
            format!(
                "Slot {chosen_slot} is already occupied. Pick an open slot or confirm overwriting with a safety backup."
            ),
        ));
    }

    let mut plan: Vec<RestoreInstall> = Vec::new();
    let mut asides: Vec<PathBuf> = Vec::new();
    let mut restored_files: Vec<String> = Vec::new();
    let mut targets = BTreeSet::new();
    let mut planned_slot_targets: BTreeSet<PathBuf> = BTreeSet::new();
    let mut will_overwrite_any = !existing_in_slot.is_empty();

    for e in &m.entries {
        // Kiln's records in an old copy's archive are from the day it was made. Freeing the "slot" left the ones in the
        // game folder, which the characters and worlds of today use: those stay.
        if old_copy && e.role != "slot" {
            continue;
        }
        let src = restore_path(&dir, &format!("{}/{}", e.dir, e.rel))?;
        let target = if e.role == "slot" {
            let remapped_rel = remap_slot_rel(
                m.archive.slot_format,
                &m.archive.original_slot,
                &chosen_slot,
                subdir,
                &e.rel,
            )?;
            let target = restore_path(&target_dir.path, &remapped_rel)?;
            restored_files.push(split_rel(&remapped_rel).1.to_string());
            if old_copy && std::fs::symlink_metadata(&target).is_ok() {
                continue; // the same file is there already (other_old_copy)
            }
            planned_slot_targets.insert(target.clone());
            target
        } else if let Some(kiln_rel) = kiln_restore_folder(&e.role) {
            let remapped_rel = remap_legacy_kiln_rel(&m.archive, &e.role, &e.rel, &chosen_slot);
            restore_path(&install.path, &format!("{kiln_rel}/{remapped_rel}"))?
        } else {
            return Err(Error::new(ErrorCode::Schema, format!("unknown archive entry role {:?}", e.role)));
        };
        if std::fs::symlink_metadata(&target).is_ok() {
            will_overwrite_any = true;
        }
        let key = path_key(&target);
        if !targets.insert(key) {
            return Err(Error::new(ErrorCode::Schema, "duplicate restore target in archive"));
        }
        plan.push(RestoreInstall { src, target, sha256: e.sha256.clone(), size: e.size, keep_aside: false });
    }

    // An old copy claims no world's files either: those there are today's, as Kiln's other records are.
    let world_files_omitted = if m.archive.kind == ArchiveKind::World && !old_copy {
        match &m.world_files {
            Some(wf) => {
                let mut world_ids = BTreeSet::new();
                if let Some(g) = &m.archive.entity_guid
                    && let Some(id) = normalize_world_id(g)
                {
                    world_ids.insert(id);
                }
                for e in &m.entries {
                    if e.role == "slot"
                        && let Ok(src) = restore_path(&dir, &format!("{}/{}", e.dir, e.rel))
                        && let Some(guid) = read_sv2c_guid(&src)
                        && let Some(id) = normalize_world_id(&guid)
                    {
                        world_ids.insert(id);
                    }
                }
                if m.archive.slot_format == SlotFormat::LegacyHex
                    && let Some(id) = normalize_world_id(&chosen_slot)
                {
                    world_ids.insert(id);
                }
                for e in wf {
                    let src = restore_path(&dir, &format!("{}/{}", e.dir, e.rel))?;
                    let kiln_rel = world_file_restore_folder(&e.role)
                        .ok_or_else(|| Error::new(ErrorCode::Schema, format!("unknown archive world file role {:?}", e.role)))?;
                    let remapped_rel = remap_legacy_kiln_rel(&m.archive, &e.role, &e.rel, &chosen_slot);
                    if let Some(id) = world_file_id(&e.dir, &remapped_rel) {
                        world_ids.insert(id);
                    }
                    let target = restore_path(&install.path, &format!("{kiln_rel}/{remapped_rel}"))?;
                    if std::fs::symlink_metadata(&target).is_ok() {
                        will_overwrite_any = true;
                    }
                    let key = path_key(&target);
                    if !targets.insert(key) {
                        return Err(Error::new(ErrorCode::Schema, "duplicate restore target in archive"));
                    }
                    plan.push(RestoreInstall { src, target, sha256: e.sha256.clone(), size: e.size, keep_aside: true });
                }
                if !world_ids.is_empty() {
                    for (_, _, live_path) in collect_world_files(Some(&install.path), &[], Some(&world_ids), true)? {
                        if !targets.contains(&path_key(&live_path)) {
                            will_overwrite_any = true;
                            asides.push(live_path);
                        }
                    }
                }
                false
            }
            None => true,
        }
    } else {
        false
    };

    // Back up current saves whenever any occupied slot or existing sidecar will be touched.
    let backup_id = if will_overwrite_any {
        let store = client_store(dirs, install, active_profile(dirs, install));
        let b_dirs = with_kiln_world_dirs(install, saves);
        let note = format!("before restoring archive \"{}\" into {chosen_slot}", m.archive.name);
        let b = backup_into(&store, &b_dirs, BackupReason::Restore, Some(&note), None, None)?;
        let _ = prune_in(&store, Some(&b.id));
        Some(b.id)
    } else {
        None
    };

    if running()? {
        return Err(Error::new(
            ErrorCode::GameRunning,
            "Enshrouded started before restoring; active saves were not changed.",
        ));
    }

    let world_files_aside = restore_files_with_aside(&plan, &asides).map_err(|e| match &backup_id {
        Some(bid) => Error::new(e.code, format!("{}; pre-restore backup: {bid}", e.message)),
        None => e,
    })?;

    // If replacing a multi-file legacy slot that had extra stale rolling files, clean them up AFTER commit.
    if allow_overwrite {
        let mut flushed_parents = BTreeSet::new();
        for (_, old_abs) in &existing_in_slot {
            if !planned_slot_targets.iter().any(|t| same_host_path(t, old_abs)) {
                if std::fs::remove_file(old_abs).is_ok()
                    && let Some(p) = old_abs.parent()
                {
                    flushed_parents.insert(p.to_path_buf());
                }
            }
        }
        for p in flushed_parents {
            let _ = crate::durable::flush_dir(&p);
        }
    }

    Ok(RestoreArchiveResult {
        archive_id: m.archive.id,
        restored_slot: chosen_slot,
        restored_files,
        backup_id,
        steam_cloud_warning: target_dir.steam_id.is_some(),
        world_files_omitted,
        world_files_aside,
    })
}

pub fn delete_archive(dirs: &DataDirs, install: &GameInstall, archive_id: &str) -> Result<()> {
    let _lock = backup_lock(dirs, install)?;
    let dir = archive_dir(dirs, install, archive_id)?;
    std::fs::remove_dir_all(dir)?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::game::{PathMode, Platform};
    use std::cell::RefCell;
    use std::sync::atomic::{AtomicU64, Ordering};

    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    pub(super) enum ArchiveHook {
        AfterPublish,
    }

    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    enum Fault {
        CorruptPublishedArchive,
        MutateActiveSaveBeforeDelete,
    }

    thread_local! {
        static FAULT: RefCell<Option<Fault>> = const { RefCell::new(None) };
    }

    pub(super) fn run_hook(hook: ArchiveHook, final_dir: &Path, active_files: &[(PathBuf, String, u64, String)]) {
        if hook != ArchiveHook::AfterPublish {
            return;
        }
        match FAULT.with(|f| f.borrow_mut().take()) {
            Some(Fault::CorruptPublishedArchive) => {
                let p = final_dir.join("steam-12345/world0.ksd");
                std::fs::write(p, b"corrupted-after-publish").unwrap();
            }
            Some(Fault::MutateActiveSaveBeforeDelete) => {
                if let Some((abs, _, _, _)) = active_files.first() {
                    std::fs::write(abs, b"steam-cloud-or-user-changed-this-save").unwrap();
                }
            }
            None => {}
        }
    }

    fn temp_fixture(name: &str) -> (PathBuf, DataDirs, GameInstall, PathBuf, Vec<SaveDir>) {
        static NEXT: AtomicU64 = AtomicU64::new(0);
        let root = std::env::temp_dir().join(format!(
            "kiln-archive-unit-{name}-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = std::fs::remove_dir_all(&root);
        let dirs = DataDirs::at(root.join("data"));
        let game = root.join("game");
        let remote = root.join("steam/userdata/12345/1203620/remote");
        std::fs::create_dir_all(game.join("kiln")).unwrap();
        std::fs::create_dir_all(&remote).unwrap();
        let install = GameInstall {
            id: format!("unit-{name}"),
            kind: GameKind::Client,
            path: game,
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform: Platform::Proton,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Copy,
            source: "manual".into(),
        };
        let saves = vec![SaveDir {
            label: "steam-12345".into(),
            path: remote.clone(),
            steam_id: Some("12345".into()),
            recursive: false,
        }];
        (root, dirs, install, remote, saves)
    }

    #[test]
    fn free_slot_never_deletes_active_save_when_archive_verification_fails() {
        let (root, dirs, install, remote, saves) = temp_fixture("verify-fail");
        let w0 = remote.join("world0.ksd");
        std::fs::write(&w0, b"SV2C-precious-world").unwrap();
        FAULT.with(|f| *f.borrow_mut() = Some(Fault::CorruptPublishedArchive));
        let err = archive_slot_in(
            &dirs, &install, &saves, w0.to_str().unwrap(), "World 0", None, true, &|| Ok(false),
        )
        .unwrap_err();
        assert_eq!(err.code, ErrorCode::HashMismatch);
        assert_eq!(std::fs::read(&w0).unwrap(), b"SV2C-precious-world", "active save MUST survive verification failure");
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn free_slot_never_deletes_active_save_if_it_changed_between_copy_and_delete() {
        let (root, dirs, install, remote, saves) = temp_fixture("changed-mid-op");
        let w0 = remote.join("world0.ksd");
        std::fs::write(&w0, b"SV2C-original-world").unwrap();
        FAULT.with(|f| *f.borrow_mut() = Some(Fault::MutateActiveSaveBeforeDelete));
        let err = archive_slot_in(
            &dirs, &install, &saves, w0.to_str().unwrap(), "World 0", None, true, &|| Ok(false),
        )
        .unwrap_err();
        assert_eq!(err.code, ErrorCode::Conflict);
        assert_eq!(
            std::fs::read(&w0).unwrap(),
            b"steam-cloud-or-user-changed-this-save",
            "newer active save must NEVER be deleted"
        );
        let archives = list_archives(&dirs, &install).unwrap();
        assert_eq!(archives.len(), 1);
        assert!(!archives[0].freed_slot, "archive must not claim freedSlot when active save was kept");
        std::fs::remove_dir_all(root).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn legacy_characters_archive_refuses_symlinked_kiln_sidecar() {
        let (root, dirs, install, remote, saves) = temp_fixture("legacy-char-symlink");
        let chars = remote.join("characters");
        std::fs::write(&chars, b"legacy-chars").unwrap();
        let kiln_chars = install.path.join("kiln/data/characters");
        std::fs::create_dir_all(&kiln_chars).unwrap();
        let secret = root.join("secret.txt");
        std::fs::write(&secret, b"do-not-read").unwrap();
        std::os::unix::fs::symlink(&secret, kiln_chars.join("evil.json")).unwrap();

        let err = archive_slot_in(
            &dirs, &install, &saves, chars.to_str().unwrap(), "Legacy", None, false, &|| Ok(false),
        ).unwrap_err();
        assert_eq!(err.code, ErrorCode::Refused);
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn classify_recognizes_ksd_and_legacy_slots_and_ignores_settings() {
        assert_eq!(classify_save_file("world0.ksd").unwrap().slot_key, "world0");
        assert_eq!(classify_save_file("world9.ksd").unwrap().slot_index, Some(9));
        assert_eq!(classify_save_file("character3.ksd").unwrap().kind, ArchiveKind::Character);
        assert_eq!(classify_save_file("3ad85aea").unwrap().slot_index, Some(0));
        assert_eq!(classify_save_file("3ad85aea_info").unwrap().slot_key, "3ad85aea");
        assert_eq!(classify_save_file("3ad85aea-index").unwrap().slot_key, "3ad85aea");
        assert_eq!(classify_save_file("3ad85aea_info-index").unwrap().slot_key, "3ad85aea");
        assert_eq!(classify_save_file("3ad85aea-1").unwrap().slot_key, "3ad85aea");
        assert_eq!(classify_save_file("3bd85c7d_info-2").unwrap().slot_index, Some(1));
        assert_eq!(classify_save_file("characters").unwrap().format, SlotFormat::LegacyCharacters);
        assert_eq!(classify_save_file("characters-index").unwrap().slot_key, "characters");
        assert_eq!(classify_save_file("characters-4").unwrap().slot_key, "characters");
        assert!(classify_save_file("global.ksd").is_none());
        assert!(classify_save_file("user_settings.json").is_none());
        assert!(classify_save_file("enshrouded_local.json").is_none());
    }
}

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_stops_changes() {
    crate::proc::without_table(|g| {
        let error = game_is_running(g).err().expect("the game could still be running");
        assert_eq!(error.code, crate::ErrorCode::ConsentRequired);
    });
}
