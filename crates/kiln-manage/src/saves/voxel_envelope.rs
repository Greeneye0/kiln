//! Read-only `.ksd` voxel-store envelope scanner and Kiln version guard.
//!
//! Enshrouded's vanilla Solid `VoxelStore` has a fixed `38 MiB` TLSF heap and
//! `32,768`-chunk table (`0.2.0-dev.33.10` expands both dynamically in Kiln).
//! Because the client/host builds L5..L0 mipmaps on top of the saved L6 chunks,
//! worlds past ~25,000 unique L6 chunks or ~26 MiB estimated L6 TLSF footprint
//! may cross vanilla's ceiling on load — causing hall-of-mirrors texture smearing
//! or silent block loss that becomes permanent on the next autosave.
//!
//! This module scans local `world*.ksd` SV2C saves strictly read-only, parses
//! `world_metadata` (for display name) and `base*` v6 voxel blobs (format
//! verified against `native/services/build/voxel_save.h` and `docs/re/build.md`),
//! deduplicates `(x, y, z)` chunks across overlapping bases, and computes the
//! calibrated L6 TLSF footprint from `FINDINGS.md` / `SMEAR-RE.md`.

use crate::game::{GameInstall, GameKind};
use crate::saves::{self, SaveDir};
use crate::steam::SteamRoot;
use crate::semver::SemVersion;
use serde::{Deserialize, Serialize};
use std::cmp::Ordering;
use std::collections::HashMap;
use std::io::{Cursor, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};

/// Unique L6 chunk count at or above which a world exceeds vanilla's safe envelope
/// (catches both ~28,992-chunk mip-smear worlds and 32,768+ block-drop worlds while
/// staying silent on stock <= 16-altar worlds at ~16,700 chunks).
pub const VANILLA_CHUNK_THRESHOLD: u32 = 25_000;

/// Estimated L6 TLSF footprint (MiB) at or above which a world exceeds vanilla's safe
/// envelope (leaving headroom for L5..L0 mipmaps inside vanilla's 38 MiB heap).
pub const VANILLA_MIB_THRESHOLD: f64 = 26.0;

/// First Kiln version with dynamic Solid `VoxelStore` expansion.
pub const MIN_SAFE_KILN_VERSION: &str = "0.2.0-dev.33.10";

// Hard safety bounds so corrupt or adversarial files can never OOM or hang the launcher.
const MAX_KSD_FILE_BYTES: u64 = 256 * 1024 * 1024;
const MAX_DIR_ENTRIES: usize = 4_096;
const MAX_ENTRY_NAME_BYTES: usize = 256;
// Bound work across all slots, including overlapping bases and directories without any saves.
pub(super) const MAX_VISITED_ENTRIES: usize = 16_384;
const MAX_TOTAL_VOXEL_BYTES: usize = 256 * 1024 * 1024;
#[cfg(feature = "saves")]
const MAX_WINDOW_LOG: u32 = 24; // 16 MiB of decoder history, independent of the claimed frame size
/// Enshrouded's base loader rejects voxel blobs larger than `0x00A0_0000` (10 MiB).
const MAX_VOXEL_BLOB_BYTES: usize = 0x00A0_0000;
const MAX_SCAN_DEPTH: usize = 8;
const MAX_SCANNED_FILES: usize = 64;
const VOXEL_V6_HEADER_BYTES: usize = 1 + 256 * 16; // version byte + 256 x 16B material GUIDs
// Even a uniform chunk needs an 8-byte key and 64 one-byte descriptors.
const MAX_CHUNKS_PER_BASE: usize = (MAX_VOXEL_BLOB_BYTES - VOXEL_V6_HEADER_BYTES) / (8 + 64);
const MAX_UNIQUE_CHUNKS: usize = 262_144;
const MAX_BRICK_PAYLOAD_LEN: usize = 2_048;

// Calibrated Solid VoxelStore TLSF constants (FINDINGS.md §1.1 / SMEAR-RE.md §2.1):
const TLSF_CONTROL_BYTES: u64 = 0x1988; // 6,536 B TLSF control_t
const TLSF_MIN_PAYLOAD_BYTES: u64 = 24; // minimum TLSF allocation payload
const TLSF_HEADER_BYTES: u64 = 8; // uncounted 8-byte TLSF block header per allocation
const HASHMAP_SMALL_BYTES: u64 = 1_056_768 + 24; // <= 32,768 chunks (65,536 buckets)
const HASHMAP_LARGE_BYTES: u64 = 4_227_072 + 24; // > 32,768 chunks (262,144 buckets)
const CHUNK_SLAB_CAPACITY: u64 = 1_024; // chunks per VoxelChunkSlab
const CHUNK_SLAB_BYTES: u64 = 327_688 + TLSF_HEADER_BYTES; // 327,688 B slab + 8 B header

/// Voxel envelope summary for a single scanned `world*.ksd` file.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WorldVoxelEnvelope {
    /// Display name from `world_metadata` when available and valid UTF-8.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_name: Option<String>,
    /// File basename (e.g. `world0.ksd`).
    pub file: String,
    /// Full path on disk.
    pub path: String,
    /// Steam user ID when inside Steam `userdata/`, else `None`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub steam_id: Option<String>,
    /// Number of valid `base*` records found in the save.
    pub base_count: u32,
    /// Number of unique level-6 chunk keys `(x, y, z)` across all bases.
    pub unique_l6_chunks: u32,
    /// Estimated in-memory TLSF footprint (MiB) of L6 chunks, brick tables, and mixed bricks.
    pub estimated_l6_mib: f64,
    /// `true` when `unique_l6_chunks >= VANILLA_CHUNK_THRESHOLD` or `estimated_l6_mib >= VANILLA_MIB_THRESHOLD`.
    pub exceeds_vanilla: bool,
}

/// Result of scanning local saves for worlds exceeding vanilla's building-memory envelope.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VoxelEnvelopeReport {
    /// Only worlds where `exceeds_vanilla == true`, sorted deterministically by file/path.
    pub worlds: Vec<WorldVoxelEnvelope>,
    /// A slot could not be checked completely. Never describe this as a clean scan.
    #[serde(default)]
    pub incomplete: bool,
    /// Local-only backup requirements for slots whose size could not be determined.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub unchecked_worlds: Vec<String>,
    pub chunk_threshold: u32,
    pub mib_threshold: f64,
    pub min_safe_kiln_version: String,
}

impl Default for VoxelEnvelopeReport {
    fn default() -> Self {
        Self {
            worlds: Vec::new(),
            incomplete: false,
            unchecked_worlds: Vec::new(),
            chunk_threshold: VANILLA_CHUNK_THRESHOLD,
            mib_threshold: VANILLA_MIB_THRESHOLD,
            min_safe_kiln_version: MIN_SAFE_KILN_VERSION.to_string(),
        }
    }
}

/// Pure in-memory metrics parsed from a single SV2C `.ksd` byte buffer.
#[derive(Debug, Clone, PartialEq)]
pub struct ParsedWorldEnvelope {
    pub incomplete: bool,
    pub display_name: Option<String>,
    pub base_count: u32,
    pub unique_l6_chunks: u32,
    pub estimated_l6_mib: f64,
    pub exceeds_vanilla: bool,
}

#[inline]
fn read_u32_le(buf: &[u8], off: usize) -> Option<u32> {
    let slice = buf.get(off..off.checked_add(4)?)?;
    Some(u32::from_le_bytes(slice.try_into().ok()?))
}

#[inline]
fn read_i16_le(buf: &[u8], off: usize) -> Option<i16> {
    let slice = buf.get(off..off.checked_add(2)?)?;
    Some(i16::from_le_bytes(slice.try_into().ok()?))
}

#[inline]
fn tlsf_alloc_bytes(payload: u64) -> u64 {
    let aligned = (payload + 7) & !7;
    aligned.max(TLSF_MIN_PAYLOAD_BYTES) + TLSF_HEADER_BYTES
}

/// A directory entry is a hard input boundary. Only read the fields of interest,
/// even if the raw or zstd body has a very large trailing entity list.
fn read_block<T>(
    mut input: impl Read,
    expected_kind: u8,
    parse: impl FnOnce(u32, &mut dyn Read) -> Option<T>,
) -> Option<T> {
    let mut header = [0u8; 14];
    input.read_exact(&mut header).ok()?;
    if &header[..4] != b"S2BH" || read_u32_le(&header, 4)? != 2 || header[8] != expected_kind {
        return None;
    }
    let version = read_u32_le(&header, 10)?;
    match header[9] {
        0 => parse(version, &mut input),
        #[cfg(feature = "saves")]
        1 => {
            let mut decoder = zstd::stream::read::Decoder::new(input).ok()?;
            decoder.window_log_max(MAX_WINDOW_LOG).ok()?;
            parse(version, &mut decoder)
        }
        _ => None,
    }
}

/// Extracts the world display name from a decompressed `world_metadata` S2BH block (`kind == 11`).
///
/// Binary layout verified on Enshrouded `client-26430625` (`inner_ver == 2`) and Hotfix 9
/// `client-27410447` (`inner_ver == 3`): 57-byte fixed header (`GUID[16] + 3*u64 + u8 + u32 + u64 + u32`)
/// followed by `u32_le name_len` and UTF-8 bytes.
fn parse_world_metadata_name(inner_ver: u32, payload: &mut dyn Read) -> Option<String> {
    if inner_ver < 2 {
        return None;
    }
    let mut header = [0u8; 61];
    payload.read_exact(&mut header).ok()?;
    let name_len = read_u32_le(&header, 57)? as usize;
    let mut buf = [0u8; 128];
    let name = buf.get_mut(..name_len)?;
    payload.read_exact(name).ok()?;
    let trimmed = std::str::from_utf8(name).ok()?.trim();
    if trimmed.is_empty() || trimmed.chars().any(char::is_control) {
        return None;
    }
    Some(trimmed.to_string())
}

type Chunks = HashMap<(i16, i16, i16), [u16; 64]>;

fn parse_base(inner_ver: u32, body: &mut dyn Read, chunks: &mut Chunks, remaining: &mut usize) -> Option<()> {
    // BaseId[16], then 6*i32 bounds (v2) or 2*float4 bounds (v0/1).
    let offset = match inner_ver {
        2 => 40,
        0 | 1 => 48,
        _ => return None,
    };
    let mut header = [0u8; 52];
    body.read_exact(&mut header[..offset + 4]).ok()?;
    let len = read_u32_le(&header, offset)? as usize;
    if len == 0 {
        return Some(());
    }
    if !(VOXEL_V6_HEADER_BYTES..=MAX_VOXEL_BLOB_BYTES).contains(&len) {
        return None;
    }
    *remaining = remaining.checked_sub(len)?;
    let mut blob = Vec::with_capacity(len.min(64 * 1024));
    body.take(len as u64).read_to_end(&mut blob).ok()?;
    if blob.len() != len || blob[0] != 6 {
        return None;
    }

    // Commit only complete v6 records. A malformed last chunk must not add a
    // valid-looking prefix to the next base's totals or change its brick lengths.
    let mut pending = Vec::new();
    let mut pos = VOXEL_V6_HEADER_BYTES;
    while pos < blob.len() {
        if pending.len() >= MAX_CHUNKS_PER_BASE {
            return None;
        }
        let x = read_i16_le(&blob, pos)?;
        let y = read_i16_le(&blob, pos + 2)?;
        let z = read_i16_le(&blob, pos + 4)?;
        if read_i16_le(&blob, pos + 6)? != 6 || x % 32 != 0 || y % 32 != 0 || z % 32 != 0 {
            return None;
        }
        pos += 8;
        let mut bricks = [0u16; 64];
        for brick in &mut bricks {
            match *blob.get(pos)? {
                0..=0x80 => pos += 1, // absent or uniform
                tag @ 0xc0..=0xff => {
                    let payload = (usize::from(tag & 0x3f) << 8) | usize::from(*blob.get(pos + 1)?);
                    if !(3..=MAX_BRICK_PAYLOAD_LEN).contains(&payload) || 2 + payload > blob.len() - pos {
                        return None;
                    }
                    *brick = (payload - 2) as u16; // trailing XXH3 check is not stored in memory
                    pos += 2 + payload;
                }
                _ => return None,
            }
        }
        pending.push(((x, y, z), bricks));
    }
    for (key, bricks) in pending {
        if let Some(existing) = chunks.get_mut(&key) {
            for (dst, src) in existing.iter_mut().zip(bricks) {
                *dst = (*dst).max(src);
            }
        } else if chunks.len() < MAX_UNIQUE_CHUNKS {
            chunks.insert(key, bricks);
        } else {
            return None;
        }
    }
    Some(())
}

/// Computes the calibrated L6 Solid `VoxelStore` TLSF footprint in MiB from deduplicated L6 chunks.
///
/// Formula (calibrated against `FINDINGS.md` §1.1 & `SMEAR-RE.md` §2.1):
/// - TLSF `control_t` (`0x1988` B)
/// - Chunk HashMap (`1,056,768 + 24` B up to 32,768 chunks; quadruples above)
/// - `ceil(unique_l6_chunks / 1024)` chunk slabs (`327,688 + 8` B each)
/// - Per-chunk brick pointer table (`align8(next_pow2(mixed) * 16).max(24) + 8` B) for chunks with mixed bricks
/// - Per-mixed-brick TLSF block (`align8(mem_len).max(24) + 8` B)
fn estimate_l6_tlsf_mib(chunks: &Chunks) -> f64 {
    let unique = chunks.len() as u64;
    if unique == 0 {
        return 0.0;
    }
    let hashmap_bytes = if unique > 32_768 { HASHMAP_LARGE_BYTES } else { HASHMAP_SMALL_BYTES };
    let slab_count = unique.div_ceil(CHUNK_SLAB_CAPACITY);
    let mut total_bytes = TLSF_CONTROL_BYTES + hashmap_bytes + slab_count * CHUNK_SLAB_BYTES;

    for bricks in chunks.values() {
        let mut mixed_count = 0usize;
        for &mem_len in bricks {
            if mem_len > 0 {
                mixed_count += 1;
                total_bytes = total_bytes.saturating_add(tlsf_alloc_bytes(u64::from(mem_len)));
            }
        }
        if mixed_count > 0 {
            let table_payload = (mixed_count.next_power_of_two() as u64) * 16;
            total_bytes = total_bytes.saturating_add(tlsf_alloc_bytes(table_payload));
        }
    }

    (total_bytes as f64) / (1024.0 * 1024.0)
}

/// Scans an in-memory `.ksd` SV2C save buffer and computes its L6 voxel envelope.
///
/// Returns `None` if `data` is not a valid SV2C container. Corrupt or unrecognized individual
/// blocks are skipped gracefully with zero panics.
pub fn scan_bytes(data: &[u8]) -> Option<ParsedWorldEnvelope> {
    let mut remaining = MAX_TOTAL_VOXEL_BYTES;
    scan_reader(&mut Cursor::new(data), data.len() as u64, &mut remaining)
}

fn exceeds_vanilla_envelope(chunks: u32, mib: f64) -> bool {
    chunks >= VANILLA_CHUNK_THRESHOLD || mib >= VANILLA_MIB_THRESHOLD
}

/// Where the block directory of an SV2C file starts, and its 20-byte rows.
fn read_directory(input: &mut (impl Read + Seek), size: u64) -> Option<(u64, Vec<u8>)> {
    let mut header = [0u8; 48];
    input.read_exact(&mut header).ok()?;
    if &header[..4] != b"SV2C" {
        return None;
    }
    let dir_off = u64::from(read_u32_le(&header, 40)?) + 40;
    let count = read_u32_le(&header, 44)? as usize;
    if dir_off < 48 || count > MAX_DIR_ENTRIES || dir_off + count as u64 * 20 > size {
        return None;
    }
    input.seek(SeekFrom::Start(dir_off)).ok()?;
    let mut directory = vec![0; count * 20];
    input.read_exact(&mut directory).ok()?;
    Some((dir_off, directory))
}

/// The name of a world, from its save's directory and its small `world_metadata` block alone: nothing else of the file
/// is read, however big it is. `Err` when the file could not be read, `Ok(None)` when it has no name to show.
fn read_name(input: &mut (impl Read + Seek), size: u64) -> std::io::Result<Option<String>> {
    let Some((dir_off, directory)) = read_directory(input, size) else {
        return Ok(None);
    };
    const WANTED: &[u8] = b"world_metadata";
    for (i, entry) in directory.chunks_exact(20).enumerate() {
        let word = |at| u64::from(read_u32_le(entry, at).unwrap_or(0));
        let (name_off, off, len) = (dir_off + (i * 20) as u64 + word(0), word(8), word(12));
        if word(4) != WANTED.len() as u64 || name_off + WANTED.len() as u64 > size {
            continue;
        }
        let mut name = [0; WANTED.len()];
        input.seek(SeekFrom::Start(name_off))?;
        input.read_exact(&mut name)?;
        if name == WANTED {
            if off < 48 || off + len > size {
                return Ok(None);
            }
            input.seek(SeekFrom::Start(off))?;
            return Ok(read_block(input.take(len), 11, parse_world_metadata_name));
        }
    }
    Ok(None)
}

/// The world's own name out of a `world<N>.ksd`, without following a link; `None` when it can't be read.
/// Remembered by the file's time and size, so a page that asks again reads nothing.
pub(super) fn world_name(path: &Path) -> Option<String> {
    type Known = HashMap<PathBuf, (std::time::SystemTime, u64, Option<String>)>;
    static KNOWN: std::sync::LazyLock<std::sync::Mutex<Known>> = std::sync::LazyLock::new(Default::default);
    const MAX_KNOWN: usize = 4_096;

    let (mut file, md) = open_plain(path)?;
    let time = md.modified().ok()?;
    if let Some((t, size, name)) = KNOWN.lock().unwrap_or_else(|e| e.into_inner()).get(path)
        && (*t, *size) == (time, md.len())
    {
        return name.clone();
    }
    let name = read_name(&mut file, md.len()).ok()?;
    let mut known = KNOWN.lock().unwrap_or_else(|e| e.into_inner());
    if known.len() >= MAX_KNOWN {
        known.clear();
    }
    known.insert(path.to_owned(), (time, md.len(), name.clone()));
    name
}

fn scan_reader(input: &mut (impl Read + Seek), size: u64, remaining: &mut usize) -> Option<ParsedWorldEnvelope> {
    if !(48..=MAX_KSD_FILE_BYTES).contains(&size) {
        return None;
    }
    let (dir_off, directory) = read_directory(input, size)?;
    let mut blocks = Vec::new();
    let mut incomplete = false;
    for (i, entry) in directory.chunks_exact(20).enumerate() {
        let name_off = dir_off + (i * 20) as u64 + u64::from(read_u32_le(entry, 0)?);
        let name_len = read_u32_le(entry, 4)? as usize;
        let off = u64::from(read_u32_le(entry, 8)?);
        let len = u64::from(read_u32_le(entry, 12)?);
        if !(1..=MAX_ENTRY_NAME_BYTES).contains(&name_len) || name_off + name_len as u64 > size {
            incomplete = true;
            continue;
        }
        let mut name = [0; MAX_ENTRY_NAME_BYTES];
        let name = &mut name[..name_len];
        input.seek(SeekFrom::Start(name_off)).ok()?;
        input.read_exact(name).ok()?;
        let metadata = name == b"world_metadata";
        if metadata || name.starts_with(b"base") {
            if off < 48 || len < 14 || off + len > size || (off < dir_off + directory.len() as u64 && off + len > dir_off) {
                incomplete |= !metadata;
                continue;
            }
            blocks.push((off, len, metadata));
        }
    }

    let mut display_name = None;
    let mut base_count = 0;
    let mut chunks = Chunks::new();
    // SV2C blocks are disjoint. Do not decode a frame repeatedly through directory aliases.
    blocks.sort_unstable();
    let mut end = 48;
    for (off, len, metadata) in blocks {
        if off < end {
            incomplete = true;
            continue;
        }
        end = off + len;
        input.seek(SeekFrom::Start(off)).ok()?;
        let block = (&mut *input).take(len);
        if metadata {
            if display_name.is_none() {
                display_name = read_block(block, 11, parse_world_metadata_name);
            }
        } else if read_block(block, 2, |v, body| parse_base(v, body, &mut chunks, remaining)).is_some() {
            base_count += 1;
        } else {
            incomplete = true;
        }
    }

    let unique_l6_chunks = chunks.len() as u32;
    let estimated_l6_mib = estimate_l6_tlsf_mib(&chunks);
    let exceeds_vanilla = exceeds_vanilla_envelope(unique_l6_chunks, estimated_l6_mib);

    Some(ParsedWorldEnvelope {
        incomplete,
        display_name,
        base_count,
        unique_l6_chunks,
        estimated_l6_mib,
        exceeds_vanilla,
    })
}

/// Reads and scans a single `.ksd` file on disk (strictly read-only, symlink-safe, bounded size).
pub fn scan_file(path: &Path, steam_id: Option<String>) -> Option<WorldVoxelEnvelope> {
    let mut remaining = MAX_TOTAL_VOXEL_BYTES;
    scan_slot(path, steam_id, &mut remaining).map(|(world, _)| world)
}

pub(super) fn plain_directory(dir: &Path) -> bool {
    // Steam itself may be reached through a symlink. Check the save tree from
    // userdata or Saved Games down, including account and application folders.
    let root = dir.ancestors().find(|p| p.file_name().and_then(|n| n.to_str()).is_some_and(|n| {
        n.eq_ignore_ascii_case("userdata") || n.eq_ignore_ascii_case("Saved Games")
    })).unwrap_or(dir);
    let mut current = root.to_owned();
    let plain = |path: &Path| std::fs::symlink_metadata(path).is_ok_and(|m| m.is_dir() && !crate::util::is_link_path(path, &m));
    plain(&current) && dir.strip_prefix(root).is_ok_and(|rest| rest.iter().all(|part| {
        current.push(part);
        plain(&current)
    }))
}

fn scan_slot(path: &Path, steam_id: Option<String>, remaining: &mut usize) -> Option<(WorldVoxelEnvelope, bool)> {
    if !plain_directory(path.parent().filter(|p| !p.as_os_str().is_empty()).unwrap_or(Path::new("."))) {
        return None;
    }
    let (mut file, md) = open_plain(path)?;
    let parsed = scan_reader(&mut file, md.len(), remaining)?;
    let file_name = path.file_name().and_then(|s| s.to_str()).unwrap_or_default().to_string();
    Some((WorldVoxelEnvelope {
        display_name: parsed.display_name,
        file: file_name,
        path: path.display().to_string(),
        steam_id,
        base_count: parsed.base_count,
        unique_l6_chunks: parsed.unique_l6_chunks,
        estimated_l6_mib: parsed.estimated_l6_mib,
        exceeds_vanilla: parsed.exceeds_vanilla,
    }, parsed.incomplete))
}

/// Opens a plain file to read, never through a link.
fn open_plain(path: &Path) -> Option<(std::fs::File, std::fs::Metadata)> {
    let pre_md = std::fs::symlink_metadata(path).ok()?;
    if !pre_md.is_file() || crate::util::is_link_path(path, &pre_md) {
        return None;
    }
    let mut open = std::fs::OpenOptions::new();
    open.read(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        open.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
        // Keep FILE_FLAG_OPEN_REPARSE_POINT for plain files to block TOCTOU link swaps, while letting
        // verified safe storage/cloud reparse points (OneDrive, dedup, WOF) open and read normally.
        if pre_md.file_attributes() & 0x400 == 0 {
            open.custom_flags(windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT);
        }
    }
    let file = open.open(path).ok()?;
    let md = file.metadata().ok()?;
    if !md.is_file() || crate::util::is_link_path(path, &md) {
        return None;
    }
    Some((file, md))
}

/// True for Enshrouded Save2 world slot filenames (`world<digits>.ksd`, matching `saves::archive::classify_save_file`).
pub(crate) fn is_world_ksd(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    let Some(stem) = lower.strip_suffix(".ksd") else {
        return false;
    };
    let Some(digits) = stem.strip_prefix("world") else {
        return false;
    };
    !digits.is_empty() && digits.bytes().all(|b| b.is_ascii_digit())
}

#[derive(Default)]
struct Walk {
    files: Vec<(PathBuf, Option<String>)>,
    unchecked_worlds: Vec<String>,
    visited: usize,
    incomplete: bool,
}

impl Walk {
    fn collect(&mut self, dir: &Path, source: &SaveDir, include_backups: bool, depth: usize) {
        if depth > MAX_SCAN_DEPTH || self.visited >= MAX_VISITED_ENTRIES {
            self.incomplete = true;
            return;
        }
        if !plain_directory(dir) {
            self.incomplete = true;
            return;
        }
        let Ok(entries) = std::fs::read_dir(dir) else {
            self.incomplete = true;
            return;
        };
        for entry in entries {
            if self.visited >= MAX_VISITED_ENTRIES {
                self.incomplete = true;
                return;
            }
            self.visited += 1;
            let Ok(entry) = entry else { self.incomplete = true; continue };
            let path = entry.path();
            let Some(name) = path.file_name().and_then(|s| s.to_str()) else {
                self.incomplete |= source.recursive;
                continue;
            };
            let world = is_world_ksd(name);
            if world && self.files.len() + self.unchecked_worlds.len() >= MAX_SCANNED_FILES {
                self.incomplete = true;
                return;
            }
            let Ok(md) = std::fs::symlink_metadata(&path) else {
                self.incomplete = true;
                if world { self.unchecked_worlds.push(path.display().to_string()); }
                continue;
            };
            // neither the game's rolling copies nor its old-format ones are a world it loads
            let copies = name.eq_ignore_ascii_case("backup") || name.eq_ignore_ascii_case(saves::OLD_COPIES_FOLDER);
            let recurse = source.recursive && (include_backups || !copies);
            if crate::util::is_link_path(&path, &md) || (world && !md.is_file()) {
                self.incomplete |= world || recurse;
                if world { self.unchecked_worlds.push(path.display().to_string()); }
                continue;
            }
            if world {
                self.files.push((path, source.steam_id.clone()));
            } else if md.is_dir() && recurse {
                self.collect(&path, source, include_backups, depth + 1);
            }
        }
    }
}

/// Scans only active world slots unless explicitly asked to include rolling backups.
pub fn scan_dirs_with_options(dirs: &[SaveDir], include_backups: bool) -> VoxelEnvelopeReport {
    let mut walk = Walk::default();
    for source in dirs.iter().filter(|d| !d.label.starts_with("kiln-")) {
        walk.collect(&source.path, source, include_backups, 0);
    }
    let mut remaining = MAX_TOTAL_VOXEL_BYTES;
    let mut report = VoxelEnvelopeReport {
        incomplete: walk.incomplete, unchecked_worlds: walk.unchecked_worlds, ..Default::default()
    };
    for (path, id) in walk.files {
        if let Some((world, partial)) = scan_slot(&path, id, &mut remaining) {
            report.incomplete |= partial;
            if world.exceeds_vanilla {
                report.worlds.push(world);
            } else if partial {
                report.unchecked_worlds.push(world.path);
            }
        } else {
            report.incomplete = true;
            report.unchecked_worlds.push(path.display().to_string());
        }
    }
    report.worlds.sort_by(|a, b| a.file.cmp(&b.file).then_with(|| a.path.cmp(&b.path)));
    report
}

/// Scans local save directories (ignoring `backup/` and `migrated/` folders) and returns worlds exceeding vanilla limits.
pub fn scan_dirs(dirs: &[SaveDir]) -> VoxelEnvelopeReport {
    scan_dirs_with_options(dirs, false)
}

/// Scans a client install's save folders under the supplied Steam roots.
pub fn scan_install_in(install: &GameInstall, roots: &[SteamRoot]) -> VoxelEnvelopeReport {
    scan_discovered(saves::discover_save_dirs(install, roots, true))
}

fn scan_discovered((dirs, incomplete): (Vec<SaveDir>, bool)) -> VoxelEnvelopeReport {
    let mut report = scan_dirs(&dirs);
    report.incomplete |= incomplete;
    report
}

/// Scans a client install's save folders (respecting test save dir overrides).
pub fn scan_install(install: &GameInstall) -> VoxelEnvelopeReport {
    if install.kind != GameKind::Client {
        return VoxelEnvelopeReport::default();
    }
    match saves::guard_dirs(install) {
        Ok(discovered) => scan_discovered(discovered),
        Err(_) => VoxelEnvelopeReport { incomplete: true, ..Default::default() },
    }
}

// ---- Kiln version comparison (< 0.2.0-dev.33.10) ----

/// Use the bundle parser and numeric ordering, including arbitrary-length prerelease
/// numbers. Interpret Kiln's extra beta marker only after comparing the base dev tag.
fn parse_kiln_version(raw: &str) -> Option<(SemVersion, SemVersion)> {
    let text = raw.trim();
    let (version, build) = text.split_once('+').unwrap_or((text, ""));
    if version.split('-').next()?.split('.').count() != 3 {
        return None;
    }
    let parsed = SemVersion::try_parse(text)?;
    let mut sub = SemVersion::new(0, 0, 0);
    if let Some((core, pre)) = version.split_once('-') {
        if let Some((primary, suffix)) = pre.split_once('-') {
            if primary.is_empty() || suffix.is_empty() {
                return None;
            }
            sub = SemVersion::try_parse(&format!("0.0.0-{}", suffix.replace('-', ".")))?;
            return Some((SemVersion::try_parse(&format!("{core}-{primary}"))?, sub));
        }
    }
    // The updater treats +beta.N as a test build only for a positive 1..9 digit N.
    if let Some(n) = build.strip_prefix("beta.") {
        if (1..=9).contains(&n.len()) && !n.starts_with('0') && n.bytes().all(|c| c.is_ascii_digit()) {
            sub.pre = vec!["beta".into(), n.into()];
        }
    }
    Some((parsed, sub))
}

/// Compares two Kiln version strings, ordering sub-prereleases like `0.2.0-dev.33.10-beta.1`
/// strictly before `0.2.0-dev.33.10` and handling multi-digit dev numbers (`33.9 < 33.10`).
pub fn compare_kiln_versions(a: &str, b: &str) -> Option<Ordering> {
    let (base_a, sub_a) = parse_kiln_version(a)?;
    let (base_b, sub_b) = parse_kiln_version(b)?;
    Some(base_a.compare(&base_b).then_with(|| sub_a.compare(&sub_b)))
}

/// Returns `true` when `version` is a recognized Kiln version strictly older than `0.2.0-dev.33.10`
/// (before dynamic Solid `VoxelStore` expansion).
pub fn is_below_dynamic_voxel_store(version: &str) -> bool {
    compare_kiln_versions(version, MIN_SAFE_KILN_VERSION) == Some(Ordering::Less)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Synthetic SV2C container builder for unit tests (never reads any real player saves).
    fn build_sv2c(entries: &[(&str, Vec<u8>)]) -> Vec<u8> {
        let mut body = Vec::new();
        let mut meta = Vec::new();
        let header_size = 0x30usize;
        for (name, bytes) in entries {
            let off = header_size + body.len();
            body.extend_from_slice(bytes);
            meta.push((*name, off, bytes.len()));
        }
        let dir_off = header_size + body.len();
        let count = meta.len();
        let mut names_blob = Vec::new();
        let mut name_offsets = Vec::new();
        for (name, _, _) in &meta {
            name_offsets.push(names_blob.len());
            names_blob.extend_from_slice(name.as_bytes());
        }
        let dir_size = count * 20;

        let mut out = vec![0u8; header_size];
        out[0..4].copy_from_slice(b"SV2C");
        out[0x28..0x2C].copy_from_slice(&((dir_off - 40) as u32).to_le_bytes());
        out[0x2C..0x30].copy_from_slice(&(count as u32).to_le_bytes());
        out.extend_from_slice(&body);
        for (i, (name, off, size)) in meta.iter().enumerate() {
            let entry_pos = dir_off + i * 20;
            let name_pos = dir_off + dir_size + name_offsets[i];
            let name_rel = (name_pos - entry_pos) as u32;
            out.extend_from_slice(&name_rel.to_le_bytes());
            out.extend_from_slice(&(name.len() as u32).to_le_bytes());
            out.extend_from_slice(&(*off as u32).to_le_bytes());
            out.extend_from_slice(&(*size as u32).to_le_bytes());
            out.extend_from_slice(&0u32.to_le_bytes()); // hash unused by scanner
        }
        out.extend_from_slice(&names_blob);
        out
    }

    fn build_s2bh(kind: u8, inner_ver: u32, payload: &[u8], compress: bool) -> Vec<u8> {
        let mut out = Vec::with_capacity(14 + payload.len());
        out.extend_from_slice(b"S2BH");
        out.extend_from_slice(&2u32.to_le_bytes()); // header_ver = 2
        out.push(kind);
        #[cfg(feature = "saves")]
        if compress {
            let compressed = zstd::bulk::compress(payload, 1).unwrap();
            out.push(1);
            out.extend_from_slice(&inner_ver.to_le_bytes());
            out.extend_from_slice(&compressed);
            return out;
        }
        let _ = compress;
        out.push(0);
        out.extend_from_slice(&inner_ver.to_le_bytes());
        out.extend_from_slice(payload);
        out
    }

    fn build_world_metadata(name: &str, compress: bool) -> Vec<u8> {
        let mut payload = vec![0u8; 57];
        payload.extend_from_slice(&(name.len() as u32).to_le_bytes());
        payload.extend_from_slice(name.as_bytes());
        build_s2bh(11, 3, &payload, compress)
    }

    /// Builds a synthetic `base*` block (`inner_ver == 2`, v6 voxel blob).
    /// `chunks`: list of `(x, y, z, mixed_brick_count, mixed_payload_len_including_2b_hash)`.
    fn build_base_v6(chunks: &[(i16, i16, i16, usize, usize)], compress: bool) -> Vec<u8> {
        let mut blob = Vec::new();
        blob.push(6u8); // version == 6
        blob.extend_from_slice(&vec![0u8; 256 * 16]); // materialGuids[256]

        for &(x, y, z, mixed_count, payload_len) in chunks {
            blob.extend_from_slice(&x.to_le_bytes());
            blob.extend_from_slice(&y.to_le_bytes());
            blob.extend_from_slice(&z.to_le_bytes());
            blob.extend_from_slice(&6i16.to_le_bytes()); // level = 6
            for b in 0..64 {
                if b < mixed_count {
                    assert!(payload_len > 2 && payload_len <= MAX_BRICK_PAYLOAD_LEN);
                    let hi = 0xC0u8 | (((payload_len >> 8) as u8) & 0x3F);
                    let lo = (payload_len & 0xFF) as u8;
                    blob.push(hi);
                    blob.push(lo);
                    blob.resize(blob.len() + payload_len, 0x5A);
                } else {
                    blob.push(1u8); // uniform material (1 byte, 0 TLSF brick payload)
                }
            }
        }

        let mut payload = vec![0u8; 40]; // BaseId[16] + 6*i32 bounds
        payload.extend_from_slice(&(blob.len() as u32).to_le_bytes());
        payload.extend_from_slice(&blob);
        build_s2bh(2, 2, &payload, compress)
    }

    fn grid_coords(start: usize, count: usize) -> Vec<(i16, i16, i16, usize, usize)> {
        (start..start + count)
            .map(|i| {
                let x = ((i % 128) as i16) * 32;
                let y = (((i / 128) % 64) as i16) * 32;
                let z = ((i / (128 * 64)) as i16) * 32;
                (x, y, z, 0, 0)
            })
            .collect()
    }

    #[test]
    fn a_broken_base_does_not_leave_any_chunks_in_the_next_base() {
        let mut bad = build_base_v6(&grid_coords(0, 25_001), false);
        *bad.last_mut().unwrap() = 0x90;
        let good = build_base_v6(&grid_coords(30_000, 1), true);
        let parsed = scan_bytes(&build_sv2c(&[("base00", bad), ("base01", good)])).unwrap();
        assert_eq!((parsed.base_count, parsed.unique_l6_chunks, parsed.exceeds_vanilla), (1, 1, false));
    }

    #[test]
    fn chunk_and_heap_boundaries_account_for_mip_headroom_and_table_growth() {
        assert!(!exceeds_vanilla_envelope(24_999, 26.0 - 1.0 / 1_048_576.0));
        assert!(exceeds_vanilla_envelope(1, 26.0));
        for n in [24_999, 25_000, 28_992, 32_768, 32_769] {
            let parsed = scan_bytes(&build_sv2c(&[("base00", build_base_v6(&grid_coords(0, n), true))])).unwrap();
            assert_eq!(parsed.exceeds_vanilla, n >= 25_000);
            let table = if n > 32_768 { 4_227_072 } else { 1_056_768 };
            let bytes = 6_536 + table + 24 + n.div_ceil(1024) * 327_696;
            assert_eq!(parsed.estimated_l6_mib * 1_048_576.0, bytes as f64);
        }
        // 3 mixed bricks: four pointer slots; 2 B check removed before payload alignment.
        let b = build_base_v6(&[(0, 0, 0, 3, 26)], false);
        let parsed = scan_bytes(&build_sv2c(&[("base00", b.clone()), ("base01", b)])).unwrap();
        assert_eq!(parsed.estimated_l6_mib * 1_048_576.0, (6_536 + 1_056_792 + 327_696 + 72 + 3 * 32) as f64);
    }

    #[cfg(unix)]
    #[test]
    fn linked_save_root_is_skipped_and_the_source_stays_untouched() {
        let tmp = std::env::temp_dir().join(format!("kiln-voxel-root-{}", std::process::id()));
        let real = tmp.join("real");
        std::fs::create_dir_all(&real).unwrap();
        let bytes = build_sv2c(&[("base00", build_base_v6(&grid_coords(0, 25_000), true))]);
        let slot = real.join("world0.ksd");
        std::fs::write(&slot, &bytes).unwrap();
        let before = std::fs::metadata(&slot).unwrap().modified().unwrap();
        let link = tmp.join("linked");
        std::os::unix::fs::symlink(&real, &link).unwrap();
        let dirs = [SaveDir { label: "local".into(), path: link.clone(), steam_id: None, recursive: true }];
        let report = scan_dirs(&dirs);
        let direct = scan_file(&link.join("world0.ksd"), None);
        assert!(report.incomplete);
        let userdata = tmp.join("userdata");
        std::fs::create_dir_all(&userdata).unwrap();
        std::os::unix::fs::symlink(&real, userdata.join("123")).unwrap();
        std::fs::create_dir_all(real.join("1203620/remote")).unwrap();
        std::fs::write(real.join("1203620/remote/world0.ksd"), &bytes).unwrap();
        assert!(scan_file(&userdata.join("123/1203620/remote/world0.ksd"), None).is_none());
        assert!(scan_file(&slot, None).unwrap().exceeds_vanilla);
        assert_eq!(std::fs::metadata(&slot).unwrap().modified().unwrap(), before);
        assert_eq!(std::fs::read(&slot).unwrap(), bytes);
        std::fs::remove_dir_all(tmp).unwrap();
        assert!(report.worlds.is_empty() && direct.is_none());
    }

    #[test]
    fn below_threshold_stock_world_is_clean() {
        // 16,709 unique L6 chunks (representative 16 stock altars) -> well below 25,000 / 26 MiB.
        let coords = grid_coords(0, 16_709);
        let ksd = build_sv2c(&[
            ("world_metadata", build_world_metadata("Starter Valley", false)),
            ("base00", build_base_v6(&coords[..8_000], false)),
            ("base01", build_base_v6(&coords[8_000..], false)),
        ]);
        let parsed = scan_bytes(&ksd).expect("valid SV2C");
        assert_eq!(parsed.display_name.as_deref(), Some("Starter Valley"));
        assert_eq!(parsed.base_count, 2);
        assert_eq!(parsed.unique_l6_chunks, 16_709);
        assert!(parsed.estimated_l6_mib < VANILLA_MIB_THRESHOLD, "mib={}", parsed.estimated_l6_mib);
        assert!(!parsed.exceeds_vanilla);
    }

    #[test]
    fn a_world_name_is_read_from_the_head_alone_and_remembered_by_time_and_size() {
        /// Counts what is read of a save.
        struct Counted<R>(R, u64);
        impl<R: Read> Read for Counted<R> {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                let n = self.0.read(buf)?;
                self.1 += n as u64;
                Ok(n)
            }
        }
        impl<R: Seek> Seek for Counted<R> {
            fn seek(&mut self, pos: SeekFrom) -> std::io::Result<u64> {
                self.0.seek(pos)
            }
        }
        let ksd = build_sv2c(&[
            ("base00", vec![7; 20 * 1024 * 1024]),
            ("world_metadata", build_world_metadata("Starter Valley", false)),
            ("base01", vec![7; 1024 * 1024]),
        ]);
        let mut input = Counted(Cursor::new(&ksd), 0);
        assert_eq!(read_name(&mut input, ksd.len() as u64).unwrap().as_deref(), Some("Starter Valley"));
        assert!(input.1 < 64 * 1024, "{} bytes read", input.1);

        let dir = std::env::temp_dir().join(format!("kiln-world-name-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("world0.ksd");
        let put = |bytes: &[u8], at: u64| {
            std::fs::write(&path, bytes).unwrap();
            let time = std::time::UNIX_EPOCH + std::time::Duration::from_secs(at);
            std::fs::File::options().write(true).open(&path).unwrap().set_modified(time).unwrap();
        };
        let named = |name: &str| build_sv2c(&[("world_metadata", build_world_metadata(name, false))]);
        put(&named("First"), 1_000);
        assert_eq!(world_name(&path).as_deref(), Some("First"));
        put(&named("Other"), 1_000); // the same time and size: not read again
        assert_eq!(world_name(&path).as_deref(), Some("First"));
        put(&named("Other"), 2_000);
        assert_eq!(world_name(&path).as_deref(), Some("Other"));
        put(b"no save at all", 3_000);
        assert_eq!(world_name(&path), None);
        std::fs::remove_dir_all(&dir).unwrap();
        assert_eq!(world_name(&path), None);
    }

    #[test]
    fn overlapping_bases_deduplicate_and_flag_above_chunk_threshold() {
        // Base 0: 0..15,000; Base 1: 10,000..26,000 -> 5,000 overlap -> 26,000 unique chunks.
        let base0 = grid_coords(0, 15_000);
        let base1 = grid_coords(10_000, 16_000);
        let ksd = build_sv2c(&[
            ("world_metadata", build_world_metadata("Mega Citadel", true)),
            ("base00", build_base_v6(&base0, true)),
            ("base01", build_base_v6(&base1, true)),
        ]);
        let parsed = scan_bytes(&ksd).expect("valid SV2C");
        assert_eq!(parsed.base_count, 2);
        assert_eq!(parsed.unique_l6_chunks, 26_000);
        assert!(parsed.exceeds_vanilla);
        #[cfg(feature = "saves")]
        assert_eq!(parsed.display_name.as_deref(), Some("Mega Citadel"));
    }

    #[test]
    fn overlap_alone_below_threshold_stays_clean() {
        // Two bases each with 15,000 chunks that overlap on 10,000 -> only 20,000 unique chunks (< 25,000).
        let base0 = grid_coords(0, 15_000);
        let base1 = grid_coords(5_000, 15_000);
        let ksd = build_sv2c(&[
            ("base00", build_base_v6(&base0, false)),
            ("base01", build_base_v6(&base1, false)),
        ]);
        let parsed = scan_bytes(&ksd).expect("valid SV2C");
        assert_eq!(parsed.unique_l6_chunks, 20_000);
        assert!(!parsed.exceeds_vanilla);
    }

    #[test]
    fn dense_mixed_bricks_flag_above_mib_threshold() {
        // 3,000 chunks (< 25,000) across 4 bases (750 chunks = ~7.5 MiB per base, below the 10 MiB
        // per-base voxel cap), each carrying 10 mixed bricks of ~1,000 B -> > 30 MiB TLSF footprint.
        let dense: Vec<(i16, i16, i16, usize, usize)> = (0..3_000)
            .map(|i| (((i % 128) as i16) * 32, ((i / 128) as i16) * 32, 0, 10, 1_002))
            .collect();
        let ksd = build_sv2c(&[
            ("base00", build_base_v6(&dense[0..750], false)),
            ("base01", build_base_v6(&dense[750..1_500], false)),
            ("base02", build_base_v6(&dense[1_500..2_250], false)),
            ("base03", build_base_v6(&dense[2_250..3_000], false)),
        ]);
        let parsed = scan_bytes(&ksd).expect("valid SV2C");
        assert_eq!(parsed.base_count, 4);
        assert_eq!(parsed.unique_l6_chunks, 3_000);
        assert!(parsed.estimated_l6_mib >= VANILLA_MIB_THRESHOLD, "mib={}", parsed.estimated_l6_mib);
        assert!(parsed.exceeds_vanilla);
    }

    #[test]
    fn streaming_skips_trailing_records_and_checks_work_limits_and_aliases() {
        struct ReadMeter(Cursor<Vec<u8>>, usize);
        impl Read for ReadMeter {
            fn read(&mut self, b: &mut [u8]) -> std::io::Result<usize> {
                let n = self.0.read(b)?;
                self.1 += n;
                Ok(n)
            }
        }
        impl Seek for ReadMeter {
            fn seek(&mut self, pos: SeekFrom) -> std::io::Result<u64> { self.0.seek(pos) }
        }
        let mut base = build_base_v6(&grid_coords(0, 1), false);
        base.resize(2 * 1024 * 1024, 0xab);
        let mut bytes = build_sv2c(&[("base00", base), ("base01", build_base_v6(&grid_coords(1, 1), true))]);
        let size = bytes.len() as u64;
        let mut meter = ReadMeter(Cursor::new(bytes.clone()), 0);
        let mut budget = VOXEL_V6_HEADER_BYTES + 72;
        let result = scan_reader(&mut meter, size, &mut budget).unwrap();
        assert_eq!(budget, 0);
        assert_eq!(result.base_count, 1);
        assert!(result.incomplete);
        assert!(meter.1 < 32_768, "read {} B", meter.1);
        let start = 40 + read_u32_le(&bytes, 40).unwrap() as usize;
        bytes.copy_within(start + 8..start + 16, start + 28);
        let result = scan_bytes(&bytes).unwrap();
        assert_eq!(result.base_count, 1);
        assert!(result.incomplete);
        assert!(scan_reader(&mut meter, MAX_KSD_FILE_BYTES + 1, &mut budget).is_none());
    }

    #[cfg(feature = "saves")]
    #[test]
    fn oversized_zstd_windows_are_rejected_before_decoding() {
        // Single raw block, unknown content size, 32 MiB window (log 25).
        let mut frame = vec![0x28, 0xb5, 0x2f, 0xfd, 0, 15 << 3, 9, 0, 0, 42];
        assert_eq!(zstd::stream::decode_all(&frame[..]).unwrap(), [42]);
        let mut block = build_s2bh(2, 2, &[], false);
        block[9] = 1;
        block.append(&mut frame);
        assert!(read_block(&block[..], 2, |_, r| {
            let mut byte = [0];
            r.read_exact(&mut byte).ok()
        }).is_none());
    }

    #[test]
    fn truncated_containers_and_corrupt_offsets_are_bounded() {
        let bytes = build_sv2c(&[("base00", build_base_v6(&grid_coords(0, 2), true))]);
        for end in 0..bytes.len() {
            assert!(scan_bytes(&bytes[..end]).is_none_or(|w| w.incomplete && !w.exceeds_vanilla));
        }
        let dir = 40 + read_u32_le(&bytes, 40).unwrap() as usize;
        for off in [40, 44, 48, 52, 56, 58, dir, dir + 4, dir + 8, dir + 12] {
            let mut bad = bytes.clone();
            bad[off..off + 4].fill(0xff);
            assert!(scan_bytes(&bad).is_none_or(|w| w.incomplete && w.base_count == 0));
        }
    }

    #[test]
    fn install_discovery_distinguishes_missing_folders_from_failed_checks() {
        let tmp = std::env::temp_dir().join(format!("kiln-voxel-discovery-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp);
        #[cfg(windows)]
        saves::TEST_SAVED_GAMES.with(|p| *p.borrow_mut() = Some(tmp.join("Moved")));
        let install = GameInstall {
            id: "fixture".into(), kind: GameKind::Client, path: tmp.join("game"), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: Some(tmp.join("pfx")),
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Native, source: "manual".into(),
        };
        let roots = [SteamRoot { path: tmp.join("steam"), flavor: crate::steam::SteamFlavor::Native }];
        let user = roots[0].path.join("userdata/123");
        std::fs::create_dir_all(&user).unwrap();
        assert!(!scan_install_in(&install, &roots).incomplete);
        let app = user.join(install.app_id.to_string());
        std::fs::write(&app, b"unreadable subtree").unwrap();
        assert!(scan_install_in(&install, &roots).incomplete);
        std::fs::remove_file(&app).unwrap();
        #[cfg(unix)]
        {
            std::os::unix::fs::symlink(tmp.join("missing"), &app).unwrap();
            assert!(scan_install_in(&install, &roots).incomplete);
            std::fs::remove_file(&app).unwrap();
        }
        #[cfg(windows)]
        {
            let target = tmp.join("outside");
            std::fs::create_dir_all(target.join("remote")).unwrap();
            std::fs::write(target.join("remote/world0.ksd"), build_sv2c(&[])).unwrap();
            crate::util::test_junction(&app, &target);
            assert!(scan_install_in(&install, &roots).incomplete);
            assert!(scan_file(&app.join("remote/world0.ksd"), None).is_none());
            std::fs::remove_dir(&app).unwrap();
        }
        let remote = app.join("remote");
        std::fs::create_dir_all(&remote).unwrap();
        std::fs::write(remote.join("world0.ksd"), build_sv2c(&[])).unwrap();
        let bad = remote.join("world1.ksd");
        std::fs::write(&bad, b"SV2C").unwrap();
        let partial = scan_install_in(&install, &roots);
        assert!(partial.incomplete);
        assert_eq!(partial.unchecked_worlds.len(), 1);
        assert_eq!(Path::new(&partial.unchecked_worlds[0]), bad);

        // The launcher can supply an extra Steam root outside automatic discovery.
        // Both the warning and its backup must use exactly that root.
        let bytes = build_sv2c(&[("base00", build_base_v6(&grid_coords(0, 25_000), true))]);
        std::fs::write(remote.join("world0.ksd"), &bytes).unwrap();
        let mut report = scan_install_in(&install, &roots);
        assert_eq!(report.worlds.len(), 1);
        let mut expected = std::mem::take(&mut report.unchecked_worlds);
        expected.push(report.worlds[0].path.clone());
        let dirs = crate::paths::DataDirs::at(tmp.join("data"));
        let backup = || saves::backup_for_voxel_guard(&dirs, &install, &roots, None, &expected);
        std::fs::remove_file(&bad).unwrap();
        assert!(backup().is_err());
        std::fs::write(&bad, b"SV2C").unwrap();
        let copy = saves::backup_root(&dirs, &install, None).join(backup().unwrap().id).join("steam-123");
        assert_eq!(std::fs::read(copy.join("world0.ksd")).unwrap(), bytes);
        assert_eq!(std::fs::read(copy.join("world1.ksd")).unwrap(), b"SV2C");

        // Missing/unmounted, regular-file, or broken-symlink Steam roots must never report clean.
        let missing_root = [SteamRoot { path: tmp.join("unmounted-steam"), flavor: crate::steam::SteamFlavor::Native }];
        assert!(scan_install_in(&install, &missing_root).incomplete);
        assert!(saves::backup_for_voxel_guard(&dirs, &install, &missing_root, None, &[]).is_err());

        let file_root_path = tmp.join("steam-is-a-file");
        std::fs::write(&file_root_path, b"not a dir").unwrap();
        let file_root = [SteamRoot { path: file_root_path, flavor: crate::steam::SteamFlavor::Native }];
        assert!(scan_install_in(&install, &file_root).incomplete);

        #[cfg(unix)]
        {
            let broken_link = tmp.join("broken-steam-link");
            std::os::unix::fs::symlink(tmp.join("does-not-exist"), &broken_link).unwrap();
            let broken_root = [SteamRoot { path: broken_link, flavor: crate::steam::SteamFlavor::Native }];
            assert!(scan_install_in(&install, &broken_root).incomplete);

            // A symlinked alias pointing to the same Steam root (e.g. ~/.steam/steam) stays clean.
            let alias = tmp.join("steam-alias");
            std::os::unix::fs::symlink(&roots[0].path, &alias).unwrap();
            std::fs::remove_file(&bad).unwrap();
            let aliased_roots = [
                roots[0].clone(),
                SteamRoot { path: alias, flavor: crate::steam::SteamFlavor::Native },
            ];
            let aliased = scan_install_in(&install, &aliased_roots);
            assert!(!aliased.incomplete && aliased.worlds.len() == 1);
        }

        // Two distinct Steam roots with the same account ID must not silently drop the second root's saves.
        let _ = std::fs::remove_file(&bad);
        let second_steam = tmp.join("steam-second");
        let second_remote = second_steam.join("userdata/123").join(install.app_id.to_string()).join("remote");
        std::fs::create_dir_all(&second_remote).unwrap();
        std::fs::write(second_remote.join("world0.ksd"), &bytes).unwrap();
        let colliding_roots = [
            roots[0].clone(),
            SteamRoot { path: second_steam, flavor: crate::steam::SteamFlavor::Native },
        ];
        assert!(scan_install_in(&install, &colliding_roots).incomplete);
        assert!(saves::backup_for_voxel_guard(&dirs, &install, &colliding_roots, None, &[]).is_err());

        #[cfg(windows)]
        saves::TEST_SAVED_GAMES.with(|p| *p.borrow_mut() = None);
        std::fs::remove_dir_all(tmp).unwrap();
    }

    #[test]
    fn scan_file_budget_is_global_and_skipped_slots_are_not_a_clean_result() {
        let tmp = std::env::temp_dir().join(format!("kiln-voxel-limit-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp);
        std::fs::create_dir_all(&tmp).unwrap();
        let source = SaveDir { label: "local".into(), path: tmp.clone(), steam_id: None, recursive: true };
        for i in 0..MAX_SCANNED_FILES {
            std::fs::write(tmp.join(format!("world{i}.ksd")), build_sv2c(&[])).unwrap();
        }
        std::fs::write(tmp.join("character0.ksd"), b"ignored").unwrap();
        assert!(!scan_dirs(std::slice::from_ref(&source)).incomplete);
        let other = tmp.join("second");
        std::fs::create_dir_all(&other).unwrap();
        std::fs::write(other.join("world0.ksd"), build_sv2c(&[])).unwrap();
        let report = scan_dirs(&[source]);
        assert!(report.incomplete && report.worlds.is_empty());
        std::fs::remove_dir_all(tmp).unwrap();
    }

    #[test]
    fn corrupt_and_unrecognized_ksd_handled_gracefully() {
        assert!(scan_bytes(b"").is_none());
        assert!(scan_bytes(b"NOT_SV2C_DATA_AT_ALL_0000000000000000000000000000").is_none());

        // Truncated SV2C directory
        let mut truncated = vec![0u8; 0x30];
        truncated[0..4].copy_from_slice(b"SV2C");
        truncated[0x28..0x2C].copy_from_slice(&100u32.to_le_bytes());
        truncated[0x2C..0x30].copy_from_slice(&10u32.to_le_bytes());
        assert!(scan_bytes(&truncated).is_none());

        // Valid SV2C with bad voxel version (v99), bad descriptor tag (0x90), and truncated compressed brick
        let mut bad_ver_payload = vec![0u8; 40];
        let mut bad_ver_blob = vec![99u8];
        bad_ver_blob.resize(VOXEL_V6_HEADER_BYTES, 0);
        bad_ver_payload.extend_from_slice(&(bad_ver_blob.len() as u32).to_le_bytes());
        bad_ver_payload.extend_from_slice(&bad_ver_blob);

        let mut bad_tag_blob = vec![6u8];
        bad_tag_blob.resize(VOXEL_V6_HEADER_BYTES, 0);
        bad_tag_blob.extend_from_slice(&0i16.to_le_bytes());
        bad_tag_blob.extend_from_slice(&0i16.to_le_bytes());
        bad_tag_blob.extend_from_slice(&0i16.to_le_bytes());
        bad_tag_blob.extend_from_slice(&6i16.to_le_bytes());
        bad_tag_blob.push(0x90); // invalid descriptor in 0x81..=0xBF
        let mut bad_tag_payload = vec![0u8; 40];
        bad_tag_payload.extend_from_slice(&(bad_tag_blob.len() as u32).to_le_bytes());
        bad_tag_payload.extend_from_slice(&bad_tag_blob);

        let mut trunc_brick_blob = vec![6u8];
        trunc_brick_blob.resize(VOXEL_V6_HEADER_BYTES, 0);
        trunc_brick_blob.extend_from_slice(&32i16.to_le_bytes());
        trunc_brick_blob.extend_from_slice(&0i16.to_le_bytes());
        trunc_brick_blob.extend_from_slice(&0i16.to_le_bytes());
        trunc_brick_blob.extend_from_slice(&6i16.to_le_bytes());
        trunc_brick_blob.push(0xC0);
        trunc_brick_blob.push(0x40); // claims 64 bytes, none follow
        let mut trunc_payload = vec![0u8; 40];
        trunc_payload.extend_from_slice(&(trunc_brick_blob.len() as u32).to_le_bytes());
        trunc_payload.extend_from_slice(&trunc_brick_blob);

        let ksd = build_sv2c(&[
            ("world_metadata", b"S2BH_corrupt".to_vec()),
            ("base00", build_s2bh(2, 2, &bad_ver_payload, false)),
            ("base01", build_s2bh(2, 2, &bad_tag_payload, false)),
            ("base02", build_s2bh(2, 2, &trunc_payload, false)),
            ("base03", build_s2bh(2, 99, &[0u8; 64], false)), // unknown inner_ver
        ]);
        let parsed = scan_bytes(&ksd).expect("container still parses cleanly");
        assert_eq!(parsed.base_count, 0);
        assert_eq!(parsed.unique_l6_chunks, 0);
        assert!(!parsed.exceeds_vanilla);
    }

    #[test]
    fn base_with_huge_trailing_entity_payload_still_scans_voxels() {
        // Simulate a base whose entities/props after the voxel blob push total decompressed
        // size past 18 MiB (both uncompressed and zstd-compressed).
        let coords = grid_coords(0, 128);
        let mut blob = Vec::new();
        blob.push(6u8);
        blob.extend_from_slice(&vec![0u8; 256 * 16]);
        for &(x, y, z, _, _) in &coords {
            blob.extend_from_slice(&x.to_le_bytes());
            blob.extend_from_slice(&y.to_le_bytes());
            blob.extend_from_slice(&z.to_le_bytes());
            blob.extend_from_slice(&6i16.to_le_bytes());
            blob.extend_from_slice(&[1u8; 64]);
        }
        let mut payload = vec![0u8; 40];
        payload.extend_from_slice(&(blob.len() as u32).to_le_bytes());
        payload.extend_from_slice(&blob);
        // 18 MiB of trailing entity data past the voxel blob (exceeds old 16 MiB cap).
        payload.resize(payload.len() + 18 * 1024 * 1024, 0xAB);

        for compress in [false, true] {
            let ksd = build_sv2c(&[("base00", build_s2bh(2, 2, &payload, compress))]);
            let parsed = scan_bytes(&ksd).expect("valid SV2C");
            assert_eq!(parsed.base_count, 1, "compress={compress}");
            assert_eq!(parsed.unique_l6_chunks, 128, "compress={compress}");
        }
    }

    #[test]
    fn non_slot_world_filenames_and_symlinks_are_ignored() {
        let tmp = std::env::temp_dir().join(format!("kiln-voxel-env-filter-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp);
        std::fs::create_dir_all(&tmp).unwrap();

        let big = build_sv2c(&[
            ("world_metadata", build_world_metadata("Big World", false)),
            ("base00", build_base_v6(&grid_coords(0, 25_100), false)),
        ]);
        // Non-slot custom copy must be ignored (only world<digits>.ksd are real slots).
        std::fs::write(tmp.join("world0_manual_copy.ksd"), &big).unwrap();
        std::fs::write(tmp.join("world.ksd"), &big).unwrap();
        assert!(!is_world_ksd("world0_manual_copy.ksd"));
        assert!(!is_world_ksd("world.ksd"));
        assert!(is_world_ksd("world0.ksd"));
        assert!(is_world_ksd("WORLD12.KSD"));

        #[cfg(unix)]
        {
            let outside = tmp.join("outside.ksd");
            std::fs::write(&outside, &big).unwrap();
            let link = tmp.join("world0.ksd");
            std::os::unix::fs::symlink(&outside, &link).unwrap();
            assert!(scan_file(&link, None).is_none());
        }

        let dirs = vec![SaveDir {
            label: "local".into(),
            path: tmp.clone(),
            steam_id: None,
            recursive: true,
        }];
        let report = scan_dirs(&dirs);
        assert!(report.worlds.is_empty(), "non-slot and symlink files must not trigger");
        #[cfg(unix)]
        assert_eq!(report.unchecked_worlds, [tmp.join("world0.ksd").display().to_string()]);
        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn legacy_base_inner_ver_1_uses_float4_bounds_offset() {
        let mut blob = vec![6u8];
        blob.extend_from_slice(&vec![0u8; 256 * 16]);
        blob.extend_from_slice(&32i16.to_le_bytes());
        blob.extend_from_slice(&64i16.to_le_bytes());
        blob.extend_from_slice(&96i16.to_le_bytes());
        blob.extend_from_slice(&6i16.to_le_bytes());
        blob.extend_from_slice(&[1u8; 64]);

        let mut payload = vec![0u8; 48]; // BaseId[16] + 2*float4 bounds (32 B)
        payload.extend_from_slice(&(blob.len() as u32).to_le_bytes());
        payload.extend_from_slice(&blob);

        let ksd = build_sv2c(&[("base00", build_s2bh(2, 1, &payload, false))]);
        let parsed = scan_bytes(&ksd).expect("valid SV2C");
        assert_eq!(parsed.base_count, 1);
        assert_eq!(parsed.unique_l6_chunks, 1);
    }

    #[cfg(feature = "saves")]
    #[test]
    fn corrupt_zstd_block_is_skipped_without_panic() {
        let mut bad_zstd = Vec::new();
        bad_zstd.extend_from_slice(b"S2BH");
        bad_zstd.extend_from_slice(&2u32.to_le_bytes());
        bad_zstd.push(2); // kind = base
        bad_zstd.push(1); // comp = zstd
        bad_zstd.extend_from_slice(&2u32.to_le_bytes());
        bad_zstd.extend_from_slice(&[0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01]);

        let ksd = build_sv2c(&[("base00", bad_zstd)]);
        let parsed = scan_bytes(&ksd).expect("valid SV2C");
        assert_eq!(parsed.base_count, 0);
        assert_eq!(parsed.unique_l6_chunks, 0);
    }

    #[cfg(feature = "saves")]
    #[test]
    fn truncated_zstd_base_claiming_max_blob_len_is_rejected_cleanly() {
        // Header declares voxel_len = MAX_VOXEL_BLOB_BYTES (10 MiB), but stream ends immediately.
        let mut payload = vec![0u8; 40];
        payload.extend_from_slice(&(MAX_VOXEL_BLOB_BYTES as u32).to_le_bytes());
        let block = build_s2bh(2, 2, &payload, true);
        let ksd = build_sv2c(&[("base00", block)]);
        let parsed = scan_bytes(&ksd).expect("valid SV2C");
        assert_eq!(parsed.base_count, 0);
        assert_eq!(parsed.unique_l6_chunks, 0);
    }

    #[test]
    fn scan_dirs_ignores_backup_folder_and_returns_only_exceeding_worlds() {
        let tmp = std::env::temp_dir().join(format!("kiln-voxel-env-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp);
        let remote = tmp.join("remote");
        let backup = remote.join("backup");
        std::fs::create_dir_all(&backup).unwrap();

        let small = build_sv2c(&[
            ("world_metadata", build_world_metadata("Small World", false)),
            ("base00", build_base_v6(&grid_coords(0, 100), false)),
        ]);
        let big = build_sv2c(&[
            ("world_metadata", build_world_metadata("Big World", false)),
            ("base00", build_base_v6(&grid_coords(0, 13_000), false)),
            ("base01", build_base_v6(&grid_coords(13_000, 12_500), false)),
        ]);
        std::fs::write(remote.join("world0.ksd"), &small).unwrap();
        std::fs::write(remote.join("world1.ksd"), &big).unwrap();
        std::fs::write(backup.join("world9.ksd"), &big).unwrap();
        std::fs::write(remote.join("character0.ksd"), &big).unwrap();

        let dirs = vec![SaveDir {
            label: "local".into(),
            path: remote.clone(),
            steam_id: Some("76561198000000001".into()),
            recursive: true,
        }];
        let report = scan_dirs(&dirs);
        assert_eq!(report.worlds.len(), 1);
        assert_eq!(report.worlds[0].file, "world1.ksd");
        assert_eq!(report.worlds[0].display_name.as_deref(), Some("Big World"));
        assert_eq!(report.worlds[0].base_count, 2);
        assert_eq!(report.worlds[0].unique_l6_chunks, 25_500);
        assert_eq!(report.worlds[0].steam_id.as_deref(), Some("76561198000000001"));
        assert_eq!(report.chunk_threshold, VANILLA_CHUNK_THRESHOLD);
        assert_eq!(report.min_safe_kiln_version, MIN_SAFE_KILN_VERSION);

        let with_backups = scan_dirs_with_options(&dirs, true);
        assert_eq!(with_backups.worlds.len(), 2);

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn kiln_version_comparison_handles_dev_and_beta_ordering() {
        for invalid in ["0.2.0-dev.33.9+bad+build", "0.2.0-dev.33.9+", "0.2.0-dev.33.9+foo..bar", "0.2.0-dev.33.9!", "0.2.0-dev.33.09"] {
            assert_eq!(compare_kiln_versions(invalid, MIN_SAFE_KILN_VERSION), None, "{invalid}");
        }
        assert!(is_below_dynamic_voxel_store("0.2.0-dev.32.38"));
        assert!(is_below_dynamic_voxel_store("0.2.0-dev.32.999999999999999999999"));
        for suffix in ["beta", "beta.0", "beta.01", "beta.x", "beta.3.2"] {
            assert!(!is_below_dynamic_voxel_store(&format!("{MIN_SAFE_KILN_VERSION}+{suffix}")));
        }
        assert!(is_below_dynamic_voxel_store("0.2.0-dev.33.9"));
        assert!(is_below_dynamic_voxel_store("v0.2.0-dev.33.9"));
        assert!(is_below_dynamic_voxel_store("0.2.0-dev.33.10-beta.1"));
        assert!(is_below_dynamic_voxel_store("0.2.0-dev.33.10+beta.2"));
        assert!(is_below_dynamic_voxel_store("0.1.9"));

        assert!(!is_below_dynamic_voxel_store("0.2.0-dev.33.10"));
        assert!(!is_below_dynamic_voxel_store("0.2.0-dev.33.10+20261216.abc1234"));
        assert!(!is_below_dynamic_voxel_store("0.2.0-dev.33.11"));
        assert!(!is_below_dynamic_voxel_store("0.2.0-dev.34"));
        assert!(!is_below_dynamic_voxel_store("0.2.0-dev.34.0"));
        assert!(!is_below_dynamic_voxel_store("0.2.0"));
        assert!(!is_below_dynamic_voxel_store("0.3.0-dev.1"));
        assert!(!is_below_dynamic_voxel_store("0.3.0"));
        assert!(!is_below_dynamic_voxel_store("not-a-version"));
        assert!(!is_below_dynamic_voxel_store(""));
        assert!(!is_below_dynamic_voxel_store("   "));
        assert!(!is_below_dynamic_voxel_store("0.2.0--dev"));
        assert!(!is_below_dynamic_voxel_store("0.+2.0"));
        assert!(!is_below_dynamic_voxel_store("0.2.0-dev.33.9 extra"));
        assert!(!is_below_dynamic_voxel_store("0.2.0-dev.33.10+"));

        assert_eq!(compare_kiln_versions("0.2.0--dev", "0.2.0-dev.33.10"), None);
        assert_eq!(compare_kiln_versions("0.+2.0", "0.2.0-dev.33.10"), None);
        assert_eq!(compare_kiln_versions("0.2.0-dev.33.9 extra", "0.2.0-dev.33.10"), None);
        assert_eq!(compare_kiln_versions("0.2.0-dev.33.10+", "0.2.0-dev.33.10"), None);
        assert_eq!(compare_kiln_versions("", "0.2.0-dev.33.10"), None);
        assert_eq!(compare_kiln_versions("0.2.0-dev.33.9", "0.2.0-dev.33.10-beta.1"), Some(Ordering::Less));
        assert_eq!(compare_kiln_versions("0.2.0-dev.33.10-beta.1", "0.2.0-dev.33.10"), Some(Ordering::Less));
        assert_eq!(compare_kiln_versions("0.2.0-dev.33.10-beta.2", "0.2.0-dev.33.10-beta.10"), Some(Ordering::Less));
        assert_eq!(compare_kiln_versions("0.2.0-dev.33.10", "0.2.0-dev.33.10+abc"), Some(Ordering::Equal));
        assert_eq!(compare_kiln_versions("0.2.0-dev.33.10", "0.2.0-dev.33.11"), Some(Ordering::Less));
        assert_eq!(compare_kiln_versions("0.2.0-dev.33.11", "0.2.0-dev.34.0"), Some(Ordering::Less));
    }
}
