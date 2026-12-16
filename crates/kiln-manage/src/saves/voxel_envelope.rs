//! Read-only `.ksd` voxel-store envelope scanner and Kiln version guard.
//!
//! Enshrouded's vanilla Solid `VoxelStore` has a fixed `38 MiB` TLSF heap and
//! `32,768`-chunk table (`0.2.0-dev.33.10` expands both dynamically in Kiln).
//! Because the client/host builds L5..L0 mipmaps on top of the saved L6 chunks,
//! worlds past ~25,000 unique L6 chunks or ~26 MiB estimated L6 TLSF footprint
//! cross vanilla's ceiling on load — causing hall-of-mirrors texture smearing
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
use serde::{Deserialize, Serialize};
use std::cmp::Ordering;
use std::collections::HashMap;
use std::io::Read;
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
const MAX_WORLD_METADATA_BYTES: usize = 1024 * 1024;
/// Enshrouded's base loader rejects voxel blobs larger than `0x00A0_0000` (10 MiB).
const MAX_VOXEL_BLOB_BYTES: usize = 0x00A0_0000;
const MAX_SCAN_DEPTH: usize = 8;
const MAX_SCANNED_FILES: usize = 64;
const VOXEL_V6_HEADER_BYTES: usize = 1 + 256 * 16; // version byte + 256 x 16B material GUIDs
const MAX_CHUNKS_PER_BASE: usize = 131_072;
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
    pub chunk_threshold: u32,
    pub mib_threshold: f64,
    pub min_safe_kiln_version: String,
}

impl Default for VoxelEnvelopeReport {
    fn default() -> Self {
        Self {
            worlds: Vec::new(),
            chunk_threshold: VANILLA_CHUNK_THRESHOLD,
            mib_threshold: VANILLA_MIB_THRESHOLD,
            min_safe_kiln_version: MIN_SAFE_KILN_VERSION.to_string(),
        }
    }
}

/// Pure in-memory metrics parsed from a single SV2C `.ksd` byte buffer.
#[derive(Debug, Clone, PartialEq)]
pub struct ParsedWorldEnvelope {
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

/// Parses the 14-byte S2BH block header (`header_ver == 2`), returning `(kind, comp, inner_ver, body)`.
fn parse_s2bh_header(raw: &[u8]) -> Option<(u8, u8, u32, &[u8])> {
    if raw.len() < 14 || &raw[..4] != b"S2BH" {
        return None;
    }
    let header_ver = read_u32_le(raw, 4)?;
    if header_ver != 2 {
        return None;
    }
    let kind = raw[8];
    let comp = raw[9];
    let inner_ver = read_u32_le(raw, 10)?;
    Some((kind, comp, inner_ver, &raw[14..]))
}

/// Decompresses an S2BH block body (`comp == 0` raw, `comp == 1` zstd) with a hard output limit.
fn decode_s2bh_body<'a>(comp: u8, body: &'a [u8], max_out: usize) -> Option<std::borrow::Cow<'a, [u8]>> {
    match comp {
        0 => {
            if body.len() > max_out {
                return None;
            }
            Some(std::borrow::Cow::Borrowed(body))
        }
        1 => {
            let decoded = decompress_zstd_bounded(body, max_out)?;
            Some(std::borrow::Cow::Owned(decoded))
        }
        _ => None,
    }
}

#[cfg(feature = "saves")]
fn decompress_zstd_bounded(input: &[u8], max_out: usize) -> Option<Vec<u8>> {
    let decoder = zstd::stream::read::Decoder::new(std::io::Cursor::new(input)).ok()?;
    let mut limited = decoder.take((max_out as u64).saturating_add(1));
    let mut out = Vec::new();
    limited.read_to_end(&mut out).ok()?;
    if out.len() > max_out {
        return None;
    }
    Some(out)
}

#[cfg(not(feature = "saves"))]
fn decompress_zstd_bounded(_input: &[u8], _max_out: usize) -> Option<Vec<u8>> {
    None
}

/// Stream-reads only the fixed base header and `voxel_len` bytes from a zstd-compressed `base*`
/// block so trailing entity/prop payloads past the voxel blob are neither decompressed nor rejected.
#[cfg(feature = "saves")]
fn decompress_base_voxel_blob(body: &[u8], voxel_len_off: usize) -> Option<Vec<u8>> {
    let voxel_start = voxel_len_off + 4;
    let mut decoder = zstd::stream::read::Decoder::new(std::io::Cursor::new(body)).ok()?;
    let mut header = [0u8; 52];
    decoder.read_exact(&mut header[..voxel_start]).ok()?;
    let voxel_len = read_u32_le(&header[..voxel_start], voxel_len_off)? as usize;
    if voxel_len == 0 {
        return Some(Vec::new());
    }
    if voxel_len > MAX_VOXEL_BLOB_BYTES {
        return None;
    }
    let mut blob = Vec::with_capacity(voxel_len.min(64 * 1024));
    decoder.take(voxel_len as u64).read_to_end(&mut blob).ok()?;
    if blob.len() != voxel_len {
        return None;
    }
    Some(blob)
}

#[cfg(not(feature = "saves"))]
fn decompress_base_voxel_blob(_body: &[u8], _voxel_len_off: usize) -> Option<Vec<u8>> {
    None
}

/// Extracts the world display name from a decompressed `world_metadata` S2BH block (`kind == 11`).
///
/// Binary layout verified on Enshrouded `client-26430625` (`inner_ver == 2`) and Hotfix 9
/// `client-27410447` (`inner_ver == 3`): 57-byte fixed header (`GUID[16] + 3*u64 + u8 + u32 + u64 + u32`)
/// followed by `u32_le name_len` and UTF-8 bytes.
fn parse_world_metadata_name(kind: u8, inner_ver: u32, payload: &[u8]) -> Option<String> {
    if kind != 11 || inner_ver < 2 || payload.len() < 61 {
        return None;
    }
    let name_len = read_u32_le(payload, 57)? as usize;
    if name_len == 0 || name_len > 128 {
        return None;
    }
    let end = 61usize.checked_add(name_len)?;
    let name_bytes = payload.get(61..end)?;
    let trimmed = std::str::from_utf8(name_bytes).ok()?.trim();
    if trimmed.is_empty() || trimmed.chars().any(char::is_control) {
        return None;
    }
    Some(trimmed.to_string())
}

/// Parses a single `base*` S2BH block (`kind == 2`) and merges its L6 chunks into `chunks`.
///
/// Only decompresses/reads through the end of the v6 voxel blob (`voxel_len <= 10 MiB`), ignoring
/// trailing entity/prop records so huge bases with many props never fail or waste CPU.
///
/// Returns `true` when the block was recognized as a valid `base*` record (including an empty
/// base with `voxel_len == 0`), or `false` if the header/version/blob was unrecognized or corrupt.
fn parse_base_s2bh(
    raw: &[u8],
    chunks: &mut HashMap<(i16, i16, i16), [u16; 64]>,
) -> bool {
    let Some((kind, comp, inner_ver, body)) = parse_s2bh_header(raw) else {
        return false;
    };
    if kind != 2 || inner_ver > 2 {
        return false;
    }
    // inner_ver >= 2: BaseId[16] + 6*i32 bounds (24 B) -> voxel_len at +40, blob at +44.
    // inner_ver <  2: BaseId[16] + 2*float4 bounds (32 B) -> voxel_len at +48, blob at +52.
    let voxel_len_off = if inner_ver >= 2 { 40 } else { 48 };
    let voxel_start = voxel_len_off + 4;

    let blob: std::borrow::Cow<'_, [u8]> = match comp {
        0 => {
            let Some(voxel_len) = read_u32_le(body, voxel_len_off).map(|n| n as usize) else {
                return false;
            };
            if voxel_len == 0 {
                return true;
            }
            if voxel_len > MAX_VOXEL_BLOB_BYTES {
                return false;
            }
            let Some(voxel_end) = voxel_start.checked_add(voxel_len) else {
                return false;
            };
            let Some(slice) = body.get(voxel_start..voxel_end) else {
                return false;
            };
            std::borrow::Cow::Borrowed(slice)
        }
        1 => {
            let Some(vec) = decompress_base_voxel_blob(body, voxel_len_off) else {
                return false;
            };
            if vec.is_empty() {
                return true;
            }
            std::borrow::Cow::Owned(vec)
        }
        _ => return false,
    };

    if blob.len() < VOXEL_V6_HEADER_BYTES || blob[0] != 6 {
        return false;
    }

    let mut pos = VOXEL_V6_HEADER_BYTES;
    let mut chunks_in_base = 0usize;
    while pos < blob.len() {
        if chunks_in_base >= MAX_CHUNKS_PER_BASE {
            break;
        }
        let (Some(x), Some(y), Some(z), Some(level)) = (
            read_i16_le(&blob, pos),
            read_i16_le(&blob, pos + 2),
            read_i16_le(&blob, pos + 4),
            read_i16_le(&blob, pos + 6),
        ) else {
            break;
        };
        if level != 6 || x % 32 != 0 || y % 32 != 0 || z % 32 != 0 {
            break;
        }
        pos += 8;

        let mut bricks = [0u16; 64];
        let mut chunk_ok = true;
        for brick in &mut bricks {
            let Some(&tag) = blob.get(pos) else {
                chunk_ok = false;
                break;
            };
            if tag <= 0x80 {
                // 0 = absent, 1..=0x80 = uniform air/terrain material (0 TLSF brick payload bytes).
                pos += 1;
            } else if tag >= 0xC0 {
                let Some(&lo) = blob.get(pos + 1) else {
                    chunk_ok = false;
                    break;
                };
                let payload_len = (((tag & 0x3F) as usize) << 8) | (lo as usize);
                // Compressed mixed brick includes a 2-byte trailing XXH3 check that is stripped
                // when stored in VoxelStore's TLSF heap (native/services/build/voxel_save.h).
                if payload_len <= 2 || payload_len > MAX_BRICK_PAYLOAD_LEN {
                    chunk_ok = false;
                    break;
                }
                let Some(next) = pos.checked_add(2).and_then(|p| p.checked_add(payload_len)) else {
                    chunk_ok = false;
                    break;
                };
                if next > blob.len() {
                    chunk_ok = false;
                    break;
                }
                *brick = (payload_len - 2) as u16;
                pos = next;
            } else {
                // Tags 0x81..=0xBF are invalid in v6 encoding.
                chunk_ok = false;
                break;
            }
        }
        if !chunk_ok {
            break;
        }

        let key = (x, y, z);
        if let Some(existing) = chunks.get_mut(&key) {
            for (dst, src) in existing.iter_mut().zip(bricks.iter()) {
                if *src > *dst {
                    *dst = *src;
                }
            }
        } else if chunks.len() < MAX_UNIQUE_CHUNKS {
            chunks.insert(key, bricks);
        }
        chunks_in_base += 1;
    }

    if blob.len() > VOXEL_V6_HEADER_BYTES && chunks_in_base == 0 {
        return false;
    }

    true
}

/// Computes the calibrated L6 Solid `VoxelStore` TLSF footprint in MiB from deduplicated L6 chunks.
///
/// Formula (calibrated against `FINDINGS.md` §1.1 & `SMEAR-RE.md` §2.1):
/// - TLSF `control_t` (`0x1988` B)
/// - Chunk HashMap (`1,056,768 + 24` B up to 32,768 chunks; quadruples above)
/// - `ceil(unique_l6_chunks / 1024)` chunk slabs (`327,688 + 8` B each)
/// - Per-chunk brick pointer table (`align8(next_pow2(mixed) * 16).max(24) + 8` B) for chunks with mixed bricks
/// - Per-mixed-brick TLSF block (`align8(mem_len).max(24) + 8` B)
fn estimate_l6_tlsf_mib(chunks: &HashMap<(i16, i16, i16), [u16; 64]>) -> f64 {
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
    if data.len() < 0x30 || &data[..4] != b"SV2C" {
        return None;
    }
    let dir_off = (read_u32_le(data, 0x28)? as usize).checked_add(40)?;
    let count = read_u32_le(data, 0x2C)? as usize;
    if count > MAX_DIR_ENTRIES {
        return None;
    }
    let dir_end = dir_off.checked_add(count.checked_mul(20)?)?;
    if dir_end > data.len() {
        return None;
    }

    let mut display_name: Option<String> = None;
    let mut base_count: u32 = 0;
    let mut chunks: HashMap<(i16, i16, i16), [u16; 64]> = HashMap::new();

    for i in 0..count {
        let e = dir_off + 20 * i;
        let Some(name_rel) = read_u32_le(data, e).map(|v| v as usize) else { continue };
        let Some(name_len) = read_u32_le(data, e + 4).map(|v| v as usize) else { continue };
        let Some(off) = read_u32_le(data, e + 8).map(|v| v as usize) else { continue };
        let Some(size) = read_u32_le(data, e + 12).map(|v| v as usize) else { continue };
        if name_len == 0 || name_len > MAX_ENTRY_NAME_BYTES {
            continue;
        }
        let Some(name_start) = e.checked_add(name_rel) else { continue };
        let Some(name_end) = name_start.checked_add(name_len) else { continue };
        let Some(block_end) = off.checked_add(size) else { continue };
        if name_end > data.len() || block_end > data.len() {
            continue;
        }
        let name = &data[name_start..name_end];
        let raw = &data[off..block_end];

        if name == b"world_metadata" {
            if raw.len() <= MAX_WORLD_METADATA_BYTES {
                if let Some((kind, comp, inner_ver, body)) = parse_s2bh_header(raw) {
                    if kind == 11 && inner_ver >= 2 {
                        if let Some(payload) = decode_s2bh_body(comp, body, MAX_WORLD_METADATA_BYTES) {
                            if let Some(parsed) = parse_world_metadata_name(kind, inner_ver, &payload) {
                                display_name = Some(parsed);
                            }
                        }
                    }
                }
            }
        } else if name.starts_with(b"base") {
            if parse_base_s2bh(raw, &mut chunks) {
                base_count = base_count.saturating_add(1);
            }
        }
    }

    let unique_l6_chunks = chunks.len() as u32;
    let estimated_l6_mib = estimate_l6_tlsf_mib(&chunks);
    let exceeds_vanilla = unique_l6_chunks >= VANILLA_CHUNK_THRESHOLD || estimated_l6_mib >= VANILLA_MIB_THRESHOLD;

    Some(ParsedWorldEnvelope {
        display_name,
        base_count,
        unique_l6_chunks,
        estimated_l6_mib,
        exceeds_vanilla,
    })
}

/// Reads and scans a single `.ksd` file on disk (strictly read-only, symlink-safe, bounded size).
pub fn scan_file(path: &Path, steam_id: Option<String>) -> Option<WorldVoxelEnvelope> {
    let md = std::fs::symlink_metadata(path).ok()?;
    if !md.file_type().is_file() || md.len() > MAX_KSD_FILE_BYTES {
        return None;
    }
    let file = std::fs::File::open(path).ok()?;
    let mut data = Vec::with_capacity((md.len() as usize).min(1024 * 1024));
    file.take(MAX_KSD_FILE_BYTES + 1).read_to_end(&mut data).ok()?;
    if (data.len() as u64) > MAX_KSD_FILE_BYTES {
        return None;
    }
    let parsed = scan_bytes(&data)?;
    let file_name = path.file_name().and_then(|s| s.to_str()).unwrap_or_default().to_string();
    Some(WorldVoxelEnvelope {
        display_name: parsed.display_name,
        file: file_name,
        path: path.display().to_string(),
        steam_id,
        base_count: parsed.base_count,
        unique_l6_chunks: parsed.unique_l6_chunks,
        estimated_l6_mib: parsed.estimated_l6_mib,
        exceeds_vanilla: parsed.exceeds_vanilla,
    })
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

fn collect_world_ksds(
    dir: &Path,
    recursive: bool,
    include_backups: bool,
    depth: usize,
    out: &mut Vec<PathBuf>,
) {
    if depth > MAX_SCAN_DEPTH || out.len() >= MAX_SCANNED_FILES {
        return;
    }
    let Ok(rd) = std::fs::read_dir(dir) else { return };
    let mut entries: Vec<PathBuf> = rd.flatten().map(|e| e.path()).collect();
    entries.sort();
    for path in entries {
        if out.len() >= MAX_SCANNED_FILES {
            break;
        }
        let Some(name) = path.file_name().and_then(|s| s.to_str()) else { continue };
        let Ok(md) = std::fs::symlink_metadata(&path) else { continue };
        let ft = md.file_type();
        if ft.is_file() {
            if is_world_ksd(name) {
                out.push(path);
            }
        } else if ft.is_dir() && recursive {
            if !include_backups && name.eq_ignore_ascii_case("backup") {
                continue;
            }
            collect_world_ksds(&path, true, include_backups, depth + 1, out);
        }
    }
}

/// Scans `world<N>.ksd` files in `dirs` (ignoring `backup/` unless `include_backups` is true, and
/// skipping Kiln sidecar folders) and returns only worlds with `exceeds_vanilla == true`.
pub fn scan_dirs_with_options(dirs: &[SaveDir], include_backups: bool) -> VoxelEnvelopeReport {
    let mut worlds = Vec::new();
    for d in dirs {
        if d.label.starts_with("kiln-") {
            continue;
        }
        let mut files = Vec::new();
        collect_world_ksds(&d.path, d.recursive, include_backups, 0, &mut files);
        for p in files {
            if let Some(env) = scan_file(&p, d.steam_id.clone()) {
                if env.exceeds_vanilla {
                    worlds.push(env);
                }
            }
        }
    }
    worlds.sort_by(|a, b| a.file.cmp(&b.file).then_with(|| a.path.cmp(&b.path)));
    VoxelEnvelopeReport {
        worlds,
        ..VoxelEnvelopeReport::default()
    }
}

/// Scans local save directories (ignoring `backup/` folders) and returns worlds exceeding vanilla limits.
pub fn scan_dirs(dirs: &[SaveDir]) -> VoxelEnvelopeReport {
    scan_dirs_with_options(dirs, false)
}

/// Scans a client install's save folders under the supplied Steam roots.
pub fn scan_install_in(install: &GameInstall, roots: &[SteamRoot]) -> VoxelEnvelopeReport {
    if install.kind != GameKind::Client {
        return VoxelEnvelopeReport::default();
    }
    scan_dirs(&saves::save_dirs_in(install, roots))
}

/// Scans a client install's save folders (respecting test save dir overrides).
pub fn scan_install(install: &GameInstall) -> VoxelEnvelopeReport {
    if install.kind != GameKind::Client {
        return VoxelEnvelopeReport::default();
    }
    match saves::save_dirs(install) {
        Ok(dirs) => scan_dirs(&dirs),
        Err(_) => VoxelEnvelopeReport::default(),
    }
}

// ---- Kiln version comparison (< 0.2.0-dev.33.10) ----

#[derive(Debug, Clone, PartialEq, Eq)]
enum PreId {
    Num(u64),
    Text(String),
}

impl Ord for PreId {
    fn cmp(&self, other: &Self) -> Ordering {
        match (self, other) {
            (PreId::Num(a), PreId::Num(b)) => a.cmp(b),
            (PreId::Num(_), PreId::Text(_)) => Ordering::Less,
            (PreId::Text(_), PreId::Num(_)) => Ordering::Greater,
            (PreId::Text(a), PreId::Text(b)) => a.cmp(b),
        }
    }
}

impl PartialOrd for PreId {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct KilnVersion {
    major: u64,
    minor: u64,
    patch: u64,
    /// Primary prerelease segments (e.g. `["dev", 33, 10]`); empty for stable releases (`0.2.0`).
    pre: Vec<PreId>,
    /// Sub-prerelease tags like `-beta.1` (on `0.2.0-dev.33.10-beta.1`) or `+beta.1`.
    /// Non-empty orders strictly BEFORE empty for the same `(major, minor, patch, pre)`.
    sub_pre: Vec<PreId>,
}

fn parse_pre_id(s: &str) -> Option<PreId> {
    if s.is_empty() {
        return None;
    }
    if s.bytes().all(|b| b.is_ascii_digit()) {
        s.parse::<u64>().ok().map(PreId::Num)
    } else {
        Some(PreId::Text(s.to_ascii_lowercase()))
    }
}

fn parse_u64_digits(s: &str) -> Option<u64> {
    if s.is_empty() || !s.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    s.parse::<u64>().ok()
}

fn parse_kiln_version(raw: &str) -> Option<KilnVersion> {
    let trimmed = raw.trim();
    let s = trimmed.strip_prefix('v').or_else(|| trimmed.strip_prefix('V')).unwrap_or(trimmed);
    if s.is_empty() || s.bytes().any(|b| b.is_ascii_whitespace()) {
        return None;
    }
    let (without_build, build_opt) = match s.split_once('+') {
        Some((head, build)) => {
            if build.is_empty() {
                return None;
            }
            (head, Some(build))
        }
        None => (s, None),
    };
    let (core, pre_opt) = match without_build.split_once('-') {
        Some((head, pre)) => (head, Some(pre)),
        None => (without_build, None),
    };
    let mut parts = core.split('.');
    let major = parse_u64_digits(parts.next()?)?;
    let minor = parse_u64_digits(parts.next()?)?;
    let patch = parse_u64_digits(parts.next()?)?;
    if parts.next().is_some() {
        return None;
    }

    let mut pre = Vec::new();
    let mut sub_pre = Vec::new();

    if let Some(pre_str) = pre_opt {
        if pre_str.is_empty() {
            return None;
        }
        let mut in_sub = false;
        for seg in pre_str.split('.') {
            if seg.is_empty() {
                return None;
            }
            if !in_sub {
                if let Some((before_dash, after_dash)) = seg.split_once('-') {
                    if before_dash.is_empty() {
                        return None;
                    }
                    pre.push(parse_pre_id(before_dash)?);
                    in_sub = true;
                    for sub_seg in after_dash.split('-') {
                        sub_pre.push(parse_pre_id(sub_seg)?);
                    }
                } else {
                    pre.push(parse_pre_id(seg)?);
                }
            } else {
                for sub_seg in seg.split('-') {
                    sub_pre.push(parse_pre_id(sub_seg)?);
                }
            }
        }
    }

    // Launcher beta feeds use `+beta.<N>` metadata (launcher/src-tauri/src/selfupdate/feed.rs).
    if let Some(build) = build_opt {
        let lower = build.to_ascii_lowercase();
        if let Some(rest) = lower.strip_prefix("beta.") {
            if sub_pre.is_empty() && !rest.is_empty() {
                sub_pre.push(PreId::Text("beta".to_string()));
                for seg in rest.split('.') {
                    if let Some(id) = parse_pre_id(seg) {
                        sub_pre.push(id);
                    }
                }
            }
        }
    }

    Some(KilnVersion { major, minor, patch, pre, sub_pre })
}

fn cmp_pre_lists(a: &[PreId], b: &[PreId]) -> Ordering {
    match (a.is_empty(), b.is_empty()) {
        (true, true) => Ordering::Equal,
        (true, false) => Ordering::Greater, // release > prerelease
        (false, true) => Ordering::Less,    // prerelease < release
        (false, false) => a.cmp(b),
    }
}

impl Ord for KilnVersion {
    fn cmp(&self, other: &Self) -> Ordering {
        (self.major, self.minor, self.patch)
            .cmp(&(other.major, other.minor, other.patch))
            .then_with(|| cmp_pre_lists(&self.pre, &other.pre))
            .then_with(|| cmp_pre_lists(&self.sub_pre, &other.sub_pre))
    }
}

impl PartialOrd for KilnVersion {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

/// Compares two Kiln version strings, ordering sub-prereleases like `0.2.0-dev.33.10-beta.1`
/// strictly before `0.2.0-dev.33.10` and handling multi-digit dev numbers (`33.9 < 33.10`).
pub fn compare_kiln_versions(a: &str, b: &str) -> Option<Ordering> {
    Some(parse_kiln_version(a)?.cmp(&parse_kiln_version(b)?))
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
        assert!(is_below_dynamic_voxel_store("0.2.0-dev.32.38"));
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
