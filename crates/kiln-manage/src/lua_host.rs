//! EMF Lua host comparison and inspection (bundled `kiln/plugins/emf-lua/` vs a separate `lua` mod).
//!
//! Mirrors `native/plugins/emf/src/bundled_lua.h` and `mods.cpp`:
//! - Kiln ships its own source-built EMF Lua host at `<game>/kiln/plugins/emf-lua/` (exporting `kiln_emf_libraries_v1`
//!   and compiled against the current game's reflected ECS types).
//! - A player's profile or `emf/mods/` may also carry a separate `lua` mod (for example, an older EMF release that keeps
//!   the same `"version": "1.43.0"` string).
//! - Switched-off separate copies never block Kiln's bundled host (unless `kiln.json` sets `"emf": {"luaHost": "separate"}`)
//!   and never count as a problem.
//! - Enabled separate copies are compared factually by version, PE reflection table (`emf::gen::reflect::kTypes[]`),
//!   `kiln_emf_libraries_v1` export, non-repro PE build timestamp, and SHA-256 — never by guess.
//! - Owner rule: Kiln warns, it does not refuse; `kiln.json` `"emf": {"luaHost": "separate"}` keeps the separate copy.

use crate::emf_deps;
use crate::game::GameInstall;
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::{FolderMod, ProfileFile};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};

pub const BUNDLED_REL: &str = "kiln/plugins/emf-lua";
pub const EMF_LOAD_EXPORT: &str = "emf_mod_load";
pub const KILN_LIBRARIES_EXPORT: &str = "kiln_emf_libraries_v1";
const MAX_DLL_READ: u64 = 64 * 1024 * 1024;
const ENTRY_SIZE: usize = 40;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "kebab-case")]
pub enum Policy {
    #[default]
    Auto,
    Bundled,
    Separate,
}

impl Policy {
    pub fn parse(s: &str) -> Option<Self> {
        match s.trim().to_ascii_lowercase().as_str() {
            "auto" => Some(Self::Auto),
            "bundled" => Some(Self::Bundled),
            "separate" => Some(Self::Separate),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Auto => "auto",
            Self::Bundled => "bundled",
            Self::Separate => "separate",
        }
    }
}

/// Reads `emf.luaHost` from `<game>/kiln/kiln.json` (JSONC). Missing or unrecognized values default to [`Policy::Auto`].
pub fn read_policy(game: &Path) -> Policy {
    let Ok(text) = fs::read_to_string(game.join("kiln/kiln.json")) else {
        return Policy::Auto;
    };
    let Ok(v) = crate::jsonc::parse(&text) else {
        return Policy::Auto;
    };
    v.get("emf")
        .and_then(|e| e.get("luaHost"))
        .and_then(|x| x.as_str())
        .and_then(Policy::parse)
        .unwrap_or(Policy::Auto)
}

pub const fn fnv1a_32(s: &str) -> u32 {
    let bytes = s.as_bytes();
    let mut h = 0x811c_9dc5u32;
    let mut i = 0;
    while i < bytes.len() {
        h ^= bytes[i] as u32;
        h = h.wrapping_mul(0x0100_0193);
        i += 1;
    }
    h
}

/// Pure UTC `YYYY-MM-DD` from Unix seconds (Howard Hinnant's civil-from-days).
pub fn format_utc_date(unix_seconds: u32) -> String {
    let z = (unix_seconds / 86_400) as i64 + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let mut y = yoe as i64 + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    if m <= 2 {
        y += 1;
    }
    format!("{y:04}-{m:02}-{d:02}")
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ReflectedType {
    pub name: String,
    pub short_name: String,
    pub hash: u32,
    pub size: u32,
    pub flags: u32,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct DllFacts {
    pub valid_pe: bool,
    pub has_emf_mod_load: bool,
    pub has_kiln_libraries: bool,
    /// Non-repro COFF TimeDateStamp when in 2020..2100 UTC and no `IMAGE_DEBUG_TYPE_REPRO` entry is present.
    pub build_timestamp: Option<u32>,
    pub repro_timestamp: bool,
    pub sha256: String,
    /// Component/event entries parsed from embedded `emf::gen::reflect::kTypes[]`.
    pub types: Vec<ReflectedType>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ReflectionDiff {
    pub compared: u32,
    pub diffs: u32,
    pub first_diff: Option<String>,
}

fn u16_le(b: &[u8], off: usize) -> Option<u16> {
    Some(u16::from_le_bytes(b.get(off..off.checked_add(2)?)?.try_into().ok()?))
}

fn u32_le(b: &[u8], off: usize) -> Option<u32> {
    Some(u32::from_le_bytes(b.get(off..off.checked_add(4)?)?.try_into().ok()?))
}

fn u64_le(b: &[u8], off: usize) -> Option<u64> {
    Some(u64::from_le_bytes(b.get(off..off.checked_add(8)?)?.try_into().ok()?))
}

fn ascii_type_name(s: &str) -> bool {
    !s.is_empty() && s.len() <= 256 && s.bytes().all(|c| (0x21..=0x7e).contains(&c))
}

fn short_tail(name: &str) -> &str {
    name.rsplit_once("::").map(|(_, tail)| tail).unwrap_or(name)
}

fn is_priority_type(short_name: &str) -> bool {
    matches!(
        short_name,
        "PlayerState" | "PlayerInput" | "DynamicAggro" | "Enemy01BehaviorState" | "PickupItem" | "HitEvent"
    )
}

/// Reads factual metadata from a Windows x64 `lua.dll` byte buffer without loading or executing it.
pub fn inspect_dll_bytes(b: &[u8]) -> DllFacts {
    let mut out = DllFacts::default();
    if b.is_empty() {
        return out;
    }
    out.sha256 = crate::hash::sha256_hex(b);
    if b.len() < 64 || b.get(0..2) != Some(b"MZ") {
        return out;
    }
    let Some(pe) = u32_le(b, 0x3c).map(|v| v as usize) else { return out };
    if b.get(pe..pe.saturating_add(4)) != Some(b"PE\0\0") {
        return out;
    }
    let (Some(machine), Some(nsect), Some(coff_ts), Some(opt_size), Some(chars)) = (
        u16_le(b, pe + 4),
        u16_le(b, pe + 6).map(|v| v as usize),
        u32_le(b, pe + 8),
        u16_le(b, pe + 20).map(|v| v as usize),
        u16_le(b, pe + 22),
    ) else {
        return out;
    };
    if machine != 0x8664 || (chars & 0x2000) == 0 {
        return out;
    }
    let opt = pe + 24;
    if opt_size < 120 || opt.checked_add(opt_size).is_none_or(|e| e > b.len()) || u16_le(b, opt) != Some(0x20b) {
        return out;
    }
    let Some(image_base) = u64_le(b, opt + 24) else { return out };
    let Some(raw_ndirs) = u32_le(b, opt + 108) else { return out };
    let ndirs = (raw_ndirs as usize).min((opt_size - 112) / 8);
    let sec0 = opt + opt_size;
    if nsect == 0 || nsect > 96 || sec0.checked_add(nsect * 40).is_none_or(|e| e > b.len()) {
        return out;
    }

    struct Sec {
        va: u32,
        raw: usize,
        rsz: usize,
        chars: u32,
    }
    let mut secs = Vec::with_capacity(nsect);
    for i in 0..nsect {
        let s = sec0 + i * 40;
        let va = u32_le(b, s + 12).unwrap();
        let rsz = u32_le(b, s + 16).unwrap() as usize;
        let raw = u32_le(b, s + 20).unwrap() as usize;
        let sch = u32_le(b, s + 36).unwrap();
        if raw.checked_add(rsz).is_none_or(|e| e > b.len()) {
            return out;
        }
        secs.push(Sec { va, raw, rsz, chars: sch });
    }
    out.valid_pe = true;

    let rva_to_off = |rva: u32, n: usize| -> Option<usize> {
        secs.iter().find_map(|s| {
            let delta = rva.checked_sub(s.va)? as usize;
            (delta <= s.rsz && n <= s.rsz - delta).then_some(s.raw + delta)
        })
    };
    let va_to_off = |va: u64, n: usize| -> Option<usize> {
        let rva = va.checked_sub(image_base)?;
        let rva = u32::try_from(rva).ok()?;
        rva_to_off(rva, n)
    };
    let read_va_cstr = |va: u64| -> Option<String> {
        let off = va_to_off(va, 1)?;
        let end = secs
            .iter()
            .find(|s| off >= s.raw && off < s.raw + s.rsz)
            .map(|s| s.raw + s.rsz)
            .unwrap_or(b.len());
        let slice = &b[off..end.min(off + 256)];
        let nul = slice.iter().position(|&c| c == 0)?;
        if nul == 0 {
            return None;
        }
        std::str::from_utf8(&slice[..nul]).ok().map(str::to_string)
    };

    // Debug directory (#6): detect IMAGE_DEBUG_TYPE_REPRO (16).
    if ndirs > 6 {
        let dbg_rva = u32_le(b, opt + 112 + 6 * 8).unwrap_or(0);
        let dbg_sz = u32_le(b, opt + 112 + 6 * 8 + 4).unwrap_or(0) as usize;
        if dbg_rva != 0 && dbg_sz >= 28 {
            let nentries = (dbg_sz / 28).min(32);
            if let Some(dbg_off) = rva_to_off(dbg_rva, nentries * 28) {
                for i in 0..nentries {
                    if u32_le(b, dbg_off + i * 28 + 12) == Some(16) {
                        out.repro_timestamp = true;
                        break;
                    }
                }
            }
        }
    }
    if !out.repro_timestamp && (1_577_836_800..=4_102_444_800).contains(&coff_ts) {
        out.build_timestamp = Some(coff_ts);
    }

    // Export directory (#0).
    if ndirs > 0 {
        let exp_rva = u32_le(b, opt + 112).unwrap_or(0);
        let exp_sz = u32_le(b, opt + 116).unwrap_or(0) as usize;
        if exp_rva != 0 && exp_sz >= 40
            && let Some(ed) = rva_to_off(exp_rva, 40)
        {
            let count = u32_le(b, ed + 24).unwrap_or(0) as usize;
            let names_rva = u32_le(b, ed + 32).unwrap_or(0);
            if count > 0 && count <= 65_536
                && let Some(tbl) = rva_to_off(names_rva, count * 4)
            {
                for i in 0..count {
                    let nrva = u32_le(b, tbl + i * 4).unwrap_or(0);
                    let Some(noff) = rva_to_off(nrva, 1) else { continue };
                    let slice = &b[noff..b.len().min(noff + 256)];
                    let Some(nul) = slice.iter().position(|&c| c == 0) else { continue };
                    if let Ok(name) = std::str::from_utf8(&slice[..nul]) {
                        if name == EMF_LOAD_EXPORT {
                            out.has_emf_mod_load = true;
                        } else if name == KILN_LIBRARIES_EXPORT {
                            out.has_kiln_libraries = true;
                        }
                    }
                }
            }
        }
    }

    // Embedded emf::gen::reflect::kTypes[] (40-byte entries in initialized non-executable sections).
    const ANCHORS: [(&str, u32); 4] = [
        ("keen::ecs::PlayerState", fnv1a_32("keen::ecs::PlayerState")),
        ("keen::ecs::CurrentTransform", fnv1a_32("keen::ecs::CurrentTransform")),
        ("keen::ecs::PlayerInput", fnv1a_32("keen::ecs::PlayerInput")),
        ("keen::ecs::HitEvent", fnv1a_32("keen::ecs::HitEvent")),
    ];
    let parse_type = |off: usize| -> Option<ReflectedType> {
        let name_va = u64_le(b, off)?;
        let short_va = u64_le(b, off + 8)?;
        let hash = u32_le(b, off + 16)?;
        let size = u32_le(b, off + 20)?;
        let flags = u32_le(b, off + 32)?;
        let pad = u32_le(b, off + 36)?;
        if pad != 0 || flags > 3 || size == 0 || size >= (1 << 20) {
            return None;
        }
        let name = read_va_cstr(name_va)?;
        if !ascii_type_name(&name) || fnv1a_32(&name) != hash {
            return None;
        }
        let short_name = read_va_cstr(short_va)?;
        if short_name != short_tail(&name) {
            return None;
        }
        Some(ReflectedType { name, short_name, hash, size, flags })
    };

    for s in &secs {
        if (s.chars & 0x2000_0000) != 0 || (s.chars & 0x0000_0040) == 0 || s.rsz < ENTRY_SIZE {
            continue;
        }
        let sec_begin = s.raw;
        let sec_end = s.raw + s.rsz;
        let mut anchor_off = None;
        let mut off = sec_begin;
        while off + ENTRY_SIZE <= sec_end {
            let h = u32_le(b, off + 16).unwrap_or(0);
            if let Some(&(expected_name, _)) = ANCHORS.iter().find(|&&(_, ah)| ah == h)
                && let Some(probe) = parse_type(off)
                && probe.name == expected_name
                && (probe.flags & 3) != 0
            {
                anchor_off = Some(off);
                break;
            }
            off += 8;
        }
        let Some(anchor) = anchor_off else { continue };
        let mut start = anchor;
        while start >= sec_begin + ENTRY_SIZE
            && (anchor - start) / ENTRY_SIZE < 16_384
            && parse_type(start - ENTRY_SIZE).is_some()
        {
            start -= ENTRY_SIZE;
        }
        let mut cur = start;
        while cur + ENTRY_SIZE <= sec_end && out.types.len() < 16_384 {
            let Some(entry) = parse_type(cur) else { break };
            if (entry.flags & 3) != 0 {
                out.types.push(entry);
            }
            cur += ENTRY_SIZE;
        }
        if !out.types.is_empty() {
            break;
        }
    }
    out
}

/// Reads and inspects a `lua.dll` on disk (capped at 64 MiB). Returns default (empty) facts if unreadable.
pub fn inspect_dll(path: &Path) -> DllFacts {
    let Ok(f) = fs::File::open(path) else { return DllFacts::default() };
    let Ok(meta) = f.metadata() else { return DllFacts::default() };
    if !meta.is_file() || meta.len() == 0 || meta.len() > MAX_DLL_READ {
        return DllFacts::default();
    }
    let mut buf = Vec::with_capacity(meta.len() as usize);
    if f.take(MAX_DLL_READ + 1).read_to_end(&mut buf).is_err() {
        return DllFacts::default();
    }
    inspect_dll_bytes(&buf)
}

/// Compares reflected component/event sizes between two `lua.dll` builds.
pub fn compare_reflections(sep: &DllFacts, bun: &DllFacts) -> ReflectionDiff {
    let mut diff = ReflectionDiff::default();
    if sep.types.is_empty() || bun.types.is_empty() {
        return diff;
    }
    let bun_map: HashMap<u32, u32> = bun.types.iter().filter(|t| (t.flags & 3) != 0).map(|t| (t.hash, t.size)).collect();
    let mut have_priority = false;
    for t in sep.types.iter().filter(|t| (t.flags & 3) != 0) {
        let Some(&bun_size) = bun_map.get(&t.hash) else { continue };
        diff.compared += 1;
        if t.size != bun_size {
            diff.diffs += 1;
            let prio = is_priority_type(&t.short_name);
            if diff.first_diff.is_none() || (!have_priority && prio) {
                diff.first_diff = Some(format!("{} ({} vs {})", t.short_name, t.size, bun_size));
                have_priority = prio;
            }
        }
    }
    diff
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DecisionKind {
    BundledSkippedSeparate,
    BundledForced,
    SeparateUsed,
    SeparateForced,
}

impl DecisionKind {
    pub fn use_bundled(self) -> bool {
        matches!(self, Self::BundledSkippedSeparate | Self::BundledForced)
    }

    pub fn from_emf_json(s: &str) -> Option<Self> {
        match s {
            "bundled-skipped-separate" => Some(Self::BundledSkippedSeparate),
            "bundled-forced" => Some(Self::BundledForced),
            "separate-used" => Some(Self::SeparateUsed),
            "separate-forced" => Some(Self::SeparateForced),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Decision {
    pub kind: DecisionKind,
    pub separate_has_issue: bool,
    pub why: String,
}

impl Decision {
    pub fn use_bundled(&self) -> bool {
        self.kind.use_bundled()
    }
}

#[derive(Debug, Clone)]
pub struct Candidate {
    pub version_text: String,
    pub version: Option<[u64; 3]>,
    pub dll: DllFacts,
    /// True when the candidate's folder was accessible on this machine so missing/invalid DLL is proven.
    pub readable_on_disk: bool,
    pub broken: Option<String>,
}

pub fn parse_emf_version(s: &str) -> Option<[u64; 3]> {
    let mut v = [0u64; 3];
    let mut parts = 0usize;
    for part in s.trim().split('.') {
        if part.is_empty() || parts >= 3 || !part.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        v[parts] = part.parse::<u64>().ok()?;
        parts += 1;
    }
    (parts > 0).then_some(v)
}

fn short_hash(h: &str) -> &str {
    h.get(..8).unwrap_or(h)
}

/// Offline comparison between an enabled separate Lua host and Kiln's bundled Lua host.
/// Mirrors `native/plugins/emf/src/bundled_lua.h`'s `choose_host` using all offline-available facts.
pub fn choose_offline(sep: &Candidate, bun: &Candidate, policy: Policy) -> Decision {
    let auto_decision = || -> Decision {
        if let Some(why) = &sep.broken {
            return Decision {
                kind: DecisionKind::BundledSkippedSeparate,
                separate_has_issue: true,
                why: format!("separate copy cannot load ({why}); Kiln's bundled copy runs instead"),
            };
        }
        if sep.readable_on_disk && (!sep.dll.valid_pe || !sep.dll.has_emf_mod_load) {
            let why = if !sep.dll.valid_pe {
                "lua.dll is missing or not a valid 64-bit DLL"
            } else {
                "lua.dll does not export emf_mod_load"
            };
            return Decision {
                kind: DecisionKind::BundledSkippedSeparate,
                separate_has_issue: true,
                why: format!("separate copy cannot load ({why}); Kiln's bundled copy runs instead"),
            };
        }

        let rdiff = compare_reflections(&sep.dll, &bun.dll);

        // 1. Manifest version (semver major.minor.patch).
        if let (Some(sv), Some(bv)) = (sep.version, bun.version) {
            if sv > bv {
                let mut why = format!("newer version ({} vs Kiln's bundled {})", sep.version_text, bun.version_text);
                if bun.dll.has_kiln_libraries && sep.dll.valid_pe && !sep.dll.has_kiln_libraries {
                    why.push_str("; lacks Kiln's Lua library bridge (kiln_emf_libraries_v1)");
                }
                return Decision { kind: DecisionKind::SeparateUsed, separate_has_issue: false, why };
            }
            if sv < bv {
                return Decision {
                    kind: DecisionKind::BundledSkippedSeparate,
                    separate_has_issue: true,
                    why: format!("older version ({} vs Kiln's bundled {})", sep.version_text, bun.version_text),
                };
            }
        }

        // 2. Identical binary bytes.
        if !sep.dll.sha256.is_empty() && sep.dll.sha256 == bun.dll.sha256 {
            return Decision {
                kind: DecisionKind::BundledSkippedSeparate,
                separate_has_issue: false,
                why: format!("identical to Kiln's bundled Lua host (sha256 {})", short_hash(&sep.dll.sha256)),
            };
        }

        // 3. Same version: Kiln's Lua library bridge export + reflection layout differences.
        if bun.dll.has_kiln_libraries && sep.dll.valid_pe && !sep.dll.has_kiln_libraries {
            let mut why = if rdiff.diffs > 0 {
                let mut s = format!(
                    "same version {}, but built for different game types ({} difference(s) from Kiln's bundled host",
                    sep.version_text, rdiff.diffs
                );
                if let Some(first) = &rdiff.first_diff {
                    s.push_str(&format!(", including {first}"));
                }
                s.push_str(") and without Kiln's Lua library bridge");
                s
            } else {
                format!(
                    "same version {} without Kiln's Lua library bridge (kiln_emf_libraries_v1)",
                    sep.version_text
                )
            };
            if let (Some(st), Some(bt)) = (sep.dll.build_timestamp, bun.dll.build_timestamp)
                && st < bt
            {
                why.push_str(&format!(", built {} vs bundled {}", format_utc_date(st), format_utc_date(bt)));
            }
            return Decision { kind: DecisionKind::BundledSkippedSeparate, separate_has_issue: true, why };
        }
        if sep.dll.has_kiln_libraries && bun.dll.valid_pe && !bun.dll.has_kiln_libraries {
            return Decision {
                kind: DecisionKind::SeparateUsed,
                separate_has_issue: false,
                why: format!("same version {} with Kiln's Lua library bridge (kiln_emf_libraries_v1)", sep.version_text),
            };
        }

        // 4. Same version and bridge capability: genuine non-repro PE build timestamp.
        if let (Some(st), Some(bt)) = (sep.dll.build_timestamp, bun.dll.build_timestamp)
            && st != bt
        {
            let (sd, bd) = (format_utc_date(st), format_utc_date(bt));
            if st > bt {
                return Decision {
                    kind: DecisionKind::SeparateUsed,
                    separate_has_issue: false,
                    why: format!("same version {}, newer build ({sd} vs bundled {bd})", sep.version_text),
                };
            }
            let mut why = format!("same version {}, older build ({sd} vs bundled {bd})", sep.version_text);
            if rdiff.diffs > 0 {
                why.push_str(&format!(
                    " with {} game type difference(s){}",
                    rdiff.diffs,
                    rdiff.first_diff.as_deref().map(|f| format!(" ({f})")).unwrap_or_default()
                ));
            }
            return Decision { kind: DecisionKind::BundledSkippedSeparate, separate_has_issue: true, why };
        }

        // 5. Same version with different compiled game types and no timestamp proving separate is newer.
        if rdiff.diffs > 0 {
            let mut why = format!(
                "same version {}, built for different game types ({} difference(s) from Kiln's bundled host",
                sep.version_text, rdiff.diffs
            );
            if let Some(first) = &rdiff.first_diff {
                why.push_str(&format!(", including {first}"));
            }
            why.push(')');
            return Decision { kind: DecisionKind::BundledSkippedSeparate, separate_has_issue: true, why };
        }

        // 6. Tie with no factual proof separate is newer: Kiln's bundled copy is used by default.
        let mut why = format!("same version {}", sep.version_text);
        if !sep.dll.sha256.is_empty() && !bun.dll.sha256.is_empty() {
            why.push_str(&format!(" (sha256 {} vs bundled {})", short_hash(&sep.dll.sha256), short_hash(&bun.dll.sha256)));
        }
        why.push_str("; Kiln's bundled copy is used by default");
        Decision { kind: DecisionKind::BundledSkippedSeparate, separate_has_issue: false, why }
    };

    let mut d = auto_decision();
    match policy {
        Policy::Separate => {
            d.kind = DecisionKind::SeparateForced;
            d.why = format!("kept by kiln.json emf.luaHost=\"separate\" ({})", d.why);
        }
        Policy::Bundled => {
            d.kind = DecisionKind::BundledForced;
            d.why = format!("skipped by kiln.json emf.luaHost=\"bundled\" ({})", d.why);
        }
        Policy::Auto => {}
    }
    d
}

/// Finds the DLL path for an EMF Lua host folder (manifest `"dll"` or default `lua.dll`, or a direct loose `.dll`).
pub fn dll_path_of(folder_or_dll: &Path) -> PathBuf {
    if folder_or_dll.is_file() {
        return folder_or_dll.to_path_buf();
    }
    if let Ok(text) = crate::manifest::read_text(&folder_or_dll.join("mod.json"))
        && let Ok(j) = crate::jsonc::parse(&text)
        && let Some(dll) = j.get("dll").and_then(|v| v.as_str()).filter(|s| !s.is_empty())
        && !dll.contains("..")
        && !dll.contains(':')
    {
        return folder_or_dll.join(dll);
    }
    folder_or_dll.join("lua.dll")
}

/// Compares a separate EMF Lua host folder/DLL against Kiln's bundled `kiln/plugins/emf-lua` folder.
pub fn choose_folders(
    sep_path: &Path,
    sep_version: &str,
    sep_broken: Option<String>,
    bun_folder: &Path,
    bun_version: &str,
    policy: Policy,
) -> Decision {
    let sep_readable = sep_path.exists();
    let sep = Candidate {
        version_text: sep_version.to_string(),
        version: parse_emf_version(sep_version),
        dll: if sep_readable { inspect_dll(&dll_path_of(sep_path)) } else { DllFacts::default() },
        readable_on_disk: sep_readable,
        broken: sep_broken,
    };
    let bun = Candidate {
        version_text: bun_version.to_string(),
        version: parse_emf_version(bun_version),
        dll: inspect_dll(&bun_folder.join("lua.dll")),
        readable_on_disk: bun_folder.is_dir(),
        broken: None,
    };
    choose_offline(&sep, &bun, policy)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SeparateOrigin {
    Profile,
    Dropin,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LuaHostStatus {
    pub origin: SeparateOrigin,
    pub decision: DecisionKind,
    pub policy: Policy,
    pub separate_has_issue: bool,
    pub id: String,
    pub name: String,
    pub version: String,
    pub bundled_version: String,
    /// Relative drop-in path (`emf/mods/lua`) or profile entry path.
    pub path: String,
    pub why: String,
}

/// Resolves a profile entry's game-side path (`D:\...`, `Z:\...`, `profiles\...`, or `/...`) to a host folder,
/// falling back to the Library folder via `dirs` when available. Works for both Windows and Linux paths.
pub fn resolve_profile_folder(
    dirs: Option<&DataDirs>,
    install: Option<&GameInstall>,
    game: &Path,
    entry: &FolderMod,
) -> Option<PathBuf> {
    if let Some(inst) = install
        && let Ok(p) = crate::winpath::to_host(&entry.path, inst)
        && p.is_dir()
    {
        return Some(p);
    }
    if let Some(p) = crate::winpath::z_to_unix(&entry.path)
        && p.is_dir()
    {
        return Some(p);
    }
    let raw = entry.path.trim();
    if !raw.is_empty() && !crate::winpath::is_absolute_game_path(raw) && !raw.starts_with('/') {
        let rel = game.join("kiln").join(raw.replace('\\', "/"));
        if rel.is_dir() {
            return Some(rel);
        }
    }
    if !raw.is_empty() {
        let direct = PathBuf::from(raw);
        if direct.is_dir() {
            return Some(direct);
        }
    }
    if let Some(d) = dirs
        && let Some(hash) = entry.hash.as_deref().filter(|h| !h.is_empty())
        && let Some(version) = entry.version.as_deref().filter(|v| !v.is_empty())
    {
        let r = LibraryRef {
            kind: ModKind::Emf,
            id: entry.id.clone(),
            version: version.to_string(),
            hash: hash.to_string(),
        };
        if let Ok(p) = crate::library::path_of(d, &r)
            && p.is_dir()
        {
            return Some(p);
        }
    }
    None
}

fn bundled_info(game: &Path) -> Option<(PathBuf, String)> {
    let folder = game.join(BUNDLED_REL);
    if !folder.join("lua.dll").is_file() {
        return None;
    }
    let m = emf_deps::read_folder(&folder, None, true)?;
    if m.id != "lua" || m.broken.is_some() {
        return None;
    }
    let text = crate::manifest::read_text(&folder.join("mod.json")).ok()?;
    let j = crate::jsonc::parse(&text).ok()?;
    let s = |k: &str| j.get(k).and_then(|v| v.as_str()).unwrap_or_default();
    if !s("main").is_empty()
        || !matches!(s("dll"), "" | "lua.dll")
        || j.get("settings").is_some_and(|v| !v.is_null() && !v.is_array())
    {
        return None;
    }
    Some((folder, m.version))
}

fn apply_live_emf_state(status: &mut LuaHostStatus, emf_state: Option<&serde_json::Value>) {
    let Some(lh) = emf_state.and_then(|v| v.get("luaHost")).filter(|v| v.is_object()) else {
        return;
    };
    let sep = lh.get("separate");
    let origin_matches = match (status.origin, sep.and_then(|s| s.get("origin")).and_then(|v| v.as_str())) {
        (SeparateOrigin::Profile, Some("profile")) | (SeparateOrigin::Dropin, Some("legacy")) => true,
        _ => false,
    };
    let policy_matches = lh.get("policy").and_then(|v| v.as_str()) == Some(status.policy.as_str());
    let ver_matches = sep.and_then(|s| s.get("version")).and_then(|v| v.as_str()) == Some(status.version.as_str());
    if !origin_matches || !policy_matches || !ver_matches {
        return;
    }
    if let Some(dec) = lh.get("decision").and_then(|v| v.as_str()).and_then(DecisionKind::from_emf_json) {
        status.decision = dec;
    }
    if let Some(issue) = lh.get("separateHasIssue").and_then(|v| v.as_bool()) {
        status.separate_has_issue = issue;
    }
    if let Some(why) = lh.get("why").and_then(|v| v.as_str()).filter(|s| !s.is_empty()) {
        status.why = why.to_string();
    }
}

/// Inspects a game folder and active profile for an enabled separate EMF `lua` host alongside Kiln's bundled host.
///
/// Returns `None` when:
/// - Kiln's bundled `kiln/plugins/emf-lua/` is absent or invalid,
/// - no separate `lua` host is present, or
/// - the separate `lua` host is switched off (a switched-off old copy is not a problem).
pub fn inspect(
    dirs: Option<&DataDirs>,
    game: &Path,
    install: Option<&GameInstall>,
    profile_file: Option<&ProfileFile>,
    emf_state: Option<&serde_json::Value>,
) -> Option<LuaHostStatus> {
    let (bun_folder, bun_ver) = bundled_info(game)?;
    let policy = read_policy(game);

    // 1. Check profile.json EMF entries first (kiln-emf loads profile entries before drop-ins).
    if let Some(pf) = profile_file {
        if let Some(entry) = pf.mods.emf.iter().find(|m| m.id.eq_ignore_ascii_case("lua")) {
            if !entry.enabled {
                return None;
            }
            let folder = resolve_profile_folder(dirs, install, game, entry);
            let parsed = folder.as_deref().and_then(|f| emf_deps::read_folder(f, Some(&entry.id), true));
            let name = parsed
                .as_ref()
                .map(|m| m.name.clone())
                .filter(|n| !n.is_empty())
                .unwrap_or_else(|| "Lua Scripts".to_string());
            let version = parsed
                .as_ref()
                .map(|m| m.version.clone())
                .filter(|v| !v.is_empty())
                .or_else(|| entry.version.clone())
                .unwrap_or_default();
            let broken = parsed.as_ref().and_then(|m| m.broken.clone());
            let sep_cand = Candidate {
                version_text: version.clone(),
                version: parse_emf_version(&version),
                dll: folder.as_deref().map(|f| inspect_dll(&dll_path_of(f))).unwrap_or_default(),
                readable_on_disk: folder.is_some(),
                broken,
            };
            let bun_cand = Candidate {
                version_text: bun_ver.clone(),
                version: parse_emf_version(&bun_ver),
                dll: inspect_dll(&bun_folder.join("lua.dll")),
                readable_on_disk: true,
                broken: None,
            };
            let dec = choose_offline(&sep_cand, &bun_cand, policy);
            let mut status = LuaHostStatus {
                origin: SeparateOrigin::Profile,
                decision: dec.kind,
                policy,
                separate_has_issue: dec.separate_has_issue,
                id: entry.id.clone(),
                name,
                version,
                bundled_version: bun_ver,
                path: entry.path.clone(),
                why: dec.why,
            };
            apply_live_emf_state(&mut status, emf_state);
            return Some(status);
        }
    }

    // 2. Check drop-ins in <game>/emf/mods/ when drop-ins are active (legacy mode or profile enables EMF drop-ins).
    let dropins_on = profile_file.is_none_or(|pf| pf.dropins.names(ModKind::Emf));
    if !dropins_on {
        return None;
    }
    let dropin_dir = game.join(crate::paths::game::DROPIN_EMF);
    for (m, path) in emf_deps::dropin_candidates(&dropin_dir) {
        if m.id != "lua" {
            continue;
        }
        if !m.enabled || !dropin_enabled(&path) {
            return None;
        }
        let rel = path
            .strip_prefix(game)
            .map(|p| p.to_string_lossy().replace('\\', "/"))
            .unwrap_or_else(|_| "emf/mods/lua".to_string());
        let dec = choose_folders(&path, &m.version, m.broken.clone(), &bun_folder, &bun_ver, policy);
        let mut status = LuaHostStatus {
            origin: SeparateOrigin::Dropin,
            decision: dec.kind,
            policy,
            separate_has_issue: dec.separate_has_issue,
            id: m.id,
            name: if m.name.is_empty() { "Lua Scripts".to_string() } else { m.name },
            version: m.version,
            bundled_version: bun_ver,
            path: rel,
            why: dec.why,
        };
        apply_live_emf_state(&mut status, emf_state);
        return Some(status);
    }

    None
}

fn dropin_enabled(path: &Path) -> bool {
    if !path.is_dir() {
        return true;
    }
    let Ok(text) = crate::manifest::read_text(&path.join("mod.json")) else {
        return true;
    };
    let Ok(j) = crate::jsonc::parse(&text) else {
        return true;
    };
    j.get("enabled").and_then(|v| v.as_bool()).unwrap_or(true)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::game::{GameInstall, GameKind, PathMode, Platform};
    use crate::profile::ProfileFile;

    struct Tmp(PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }
    fn tmp(tag: &str) -> Tmp {
        let p = std::env::temp_dir().join(format!("km-lua-host-{tag}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&p);
        fs::create_dir_all(&p).unwrap();
        Tmp(p)
    }
    fn put(root: &Path, rel: &str, data: &[u8]) {
        let p = root.join(rel);
        fs::create_dir_all(p.parent().unwrap()).unwrap();
        fs::write(p, data).unwrap();
    }

    fn build_lua_pe(exports: &[&str], timestamp: u32, repro: bool, types: &[(&str, &str, u32, u32)]) -> Vec<u8> {
        const IMAGE_BASE: u64 = 0x18000_0000;
        const SEC_RVA: u32 = 0x1000;
        const SEC_RAW: usize = 0x200;

        let mut sec = Vec::new();
        let align8 = |v: &mut Vec<u8>| while v.len() % 8 != 0 { v.push(0); };
        let append_cstr = |v: &mut Vec<u8>, s: &str| -> u32 {
            let rva = SEC_RVA + v.len() as u32;
            v.extend_from_slice(s.as_bytes());
            v.push(0);
            rva
        };

        let (mut exp_rva, mut exp_sz) = (0u32, 0u32);
        if !exports.is_empty() {
            let mut nrvas = Vec::new();
            for e in exports {
                nrvas.push(append_cstr(&mut sec, e));
            }
            align8(&mut sec);
            let tbl_rva = SEC_RVA + sec.len() as u32;
            for r in nrvas {
                sec.extend_from_slice(&r.to_le_bytes());
            }
            align8(&mut sec);
            exp_rva = SEC_RVA + sec.len() as u32;
            exp_sz = 40;
            let ed = sec.len();
            sec.resize(ed + 40, 0);
            sec[ed + 24..ed + 28].copy_from_slice(&(exports.len() as u32).to_le_bytes());
            sec[ed + 32..ed + 36].copy_from_slice(&tbl_rva.to_le_bytes());
        }

        let (mut dbg_rva, mut dbg_sz) = (0u32, 0u32);
        if repro {
            align8(&mut sec);
            dbg_rva = SEC_RVA + sec.len() as u32;
            dbg_sz = 28;
            let dd = sec.len();
            sec.resize(dd + 28, 0);
            sec[dd + 12..dd + 16].copy_from_slice(&16u32.to_le_bytes());
        }

        if !types.is_empty() {
            let mut str_rvas = Vec::new();
            for &(name, short, _, _) in types {
                let nr = append_cstr(&mut sec, name);
                let sr = append_cstr(&mut sec, short);
                str_rvas.push((nr, sr));
            }
            align8(&mut sec);
            for (i, &(name, _, size, flags)) in types.iter().enumerate() {
                let (nr, sr) = str_rvas[i];
                sec.extend_from_slice(&(IMAGE_BASE + nr as u64).to_le_bytes());
                sec.extend_from_slice(&(IMAGE_BASE + sr as u64).to_le_bytes());
                sec.extend_from_slice(&fnv1a_32(name).to_le_bytes());
                sec.extend_from_slice(&size.to_le_bytes());
                sec.extend_from_slice(&(i as u32).to_le_bytes());
                sec.extend_from_slice(&1u32.to_le_bytes());
                sec.extend_from_slice(&flags.to_le_bytes());
                sec.extend_from_slice(&0u32.to_le_bytes());
            }
        }

        while sec.len() < 0x200 || sec.len() % 0x200 != 0 {
            sec.push(0);
        }
        let mut pe = vec![0u8; SEC_RAW];
        pe[0..2].copy_from_slice(b"MZ");
        let nt = 0x80usize;
        pe[0x3c..0x40].copy_from_slice(&(nt as u32).to_le_bytes());
        pe[nt..nt + 4].copy_from_slice(b"PE\0\0");
        pe[nt + 4..nt + 6].copy_from_slice(&0x8664u16.to_le_bytes());
        pe[nt + 6..nt + 8].copy_from_slice(&1u16.to_le_bytes());
        pe[nt + 8..nt + 12].copy_from_slice(&timestamp.to_le_bytes());
        let opt_size = 240usize;
        pe[nt + 20..nt + 22].copy_from_slice(&(opt_size as u16).to_le_bytes());
        pe[nt + 22..nt + 24].copy_from_slice(&0x2022u16.to_le_bytes());
        let opt = nt + 24;
        pe[opt..opt + 2].copy_from_slice(&0x20bu16.to_le_bytes());
        pe[opt + 24..opt + 32].copy_from_slice(&IMAGE_BASE.to_le_bytes());
        pe[opt + 108..opt + 112].copy_from_slice(&16u32.to_le_bytes());
        if exp_rva != 0 {
            pe[opt + 112..opt + 116].copy_from_slice(&exp_rva.to_le_bytes());
            pe[opt + 116..opt + 120].copy_from_slice(&exp_sz.to_le_bytes());
        }
        if dbg_rva != 0 {
            pe[opt + 112 + 48..opt + 116 + 48].copy_from_slice(&dbg_rva.to_le_bytes());
            pe[opt + 116 + 48..opt + 120 + 48].copy_from_slice(&dbg_sz.to_le_bytes());
        }
        let s0 = opt + opt_size;
        pe[s0..s0 + 8].copy_from_slice(b".rdata\0\0");
        pe[s0 + 8..s0 + 12].copy_from_slice(&(sec.len() as u32).to_le_bytes());
        pe[s0 + 12..s0 + 16].copy_from_slice(&SEC_RVA.to_le_bytes());
        pe[s0 + 16..s0 + 20].copy_from_slice(&(sec.len() as u32).to_le_bytes());
        pe[s0 + 20..s0 + 24].copy_from_slice(&(SEC_RAW as u32).to_le_bytes());
        pe[s0 + 36..s0 + 40].copy_from_slice(&0x4000_0040u32.to_le_bytes());
        pe.extend_from_slice(&sec);
        pe
    }

    #[test]
    fn report_old_same_version_143_vs_bundled_143_is_caught_factually() {
        let old_dll = build_lua_pe(
            &["emf_mod_load"],
            1_796_083_200, // 2026-12-01
            false,
            &[
                ("keen::ecs::CurrentTransform", "CurrentTransform", 48, 1),
                ("keen::ecs::PlayerState", "PlayerState", 96, 1),
            ],
        );
        let bun_dll = build_lua_pe(
            &["emf_mod_load", "kiln_emf_libraries_v1"],
            1_797_724_800, // 2026-12-20
            false,
            &[
                ("keen::ecs::CurrentTransform", "CurrentTransform", 48, 1),
                ("keen::ecs::PlayerState", "PlayerState", 104, 1),
            ],
        );
        let old_f = inspect_dll_bytes(&old_dll);
        let bun_f = inspect_dll_bytes(&bun_dll);
        assert!(old_f.valid_pe && old_f.has_emf_mod_load && !old_f.has_kiln_libraries);
        assert!(bun_f.valid_pe && bun_f.has_emf_mod_load && bun_f.has_kiln_libraries);
        let diff = compare_reflections(&old_f, &bun_f);
        assert_eq!((diff.compared, diff.diffs, diff.first_diff.as_deref()), (2, 1, Some("PlayerState (96 vs 104)")));

        let sep = Candidate {
            version_text: "1.43.0".into(),
            version: Some([1, 43, 0]),
            dll: old_f,
            readable_on_disk: true,
            broken: None,
        };
        let bun = Candidate {
            version_text: "1.43.0".into(),
            version: Some([1, 43, 0]),
            dll: bun_f,
            readable_on_disk: true,
            broken: None,
        };
        let d = choose_offline(&sep, &bun, Policy::Auto);
        assert_eq!(d.kind, DecisionKind::BundledSkippedSeparate);
        assert!(d.use_bundled() && d.separate_has_issue);
        assert!(d.why.contains("PlayerState (96 vs 104)"), "{}", d.why);
        assert!(d.why.contains("Lua library bridge"), "{}", d.why);

        // Owner rule: kiln.json emf.luaHost="separate" keeps even the old copy while warning
        let forced = choose_offline(&sep, &bun, Policy::Separate);
        assert_eq!(forced.kind, DecisionKind::SeparateForced);
        assert!(!forced.use_bundled() && forced.separate_has_issue);
        assert!(forced.why.contains("emf.luaHost=\"separate\""), "{}", forced.why);
    }

    #[test]
    fn newer_separate_copy_and_repro_timestamps_behave_factually() {
        let bun_dll = build_lua_pe(
            &["emf_mod_load", "kiln_emf_libraries_v1"],
            1_797_724_800,
            false,
            &[("keen::ecs::PlayerState", "PlayerState", 104, 1)],
        );
        let newer_dll = build_lua_pe(
            &["emf_mod_load"],
            1_798_500_000,
            false,
            &[("keen::ecs::PlayerState", "PlayerState", 112, 1)],
        );
        let repro_dll = build_lua_pe(
            &["emf_mod_load", "kiln_emf_libraries_v1"],
            1_799_999_999,
            true,
            &[("keen::ecs::PlayerState", "PlayerState", 104, 1)],
        );
        let bun = Candidate {
            version_text: "1.43.0".into(),
            version: Some([1, 43, 0]),
            dll: inspect_dll_bytes(&bun_dll),
            readable_on_disk: true,
            broken: None,
        };
        // Newer 1.44.0 separate copy wins cleanly in Auto
        let newer = Candidate {
            version_text: "1.44.0".into(),
            version: Some([1, 44, 0]),
            dll: inspect_dll_bytes(&newer_dll),
            readable_on_disk: true,
            broken: None,
        };
        let d = choose_offline(&newer, &bun, Policy::Auto);
        assert_eq!(d.kind, DecisionKind::SeparateUsed);
        assert!(!d.use_bundled() && !d.separate_has_issue);

        // Policy::Bundled overrides even a newer separate copy
        let b = choose_offline(&newer, &bun, Policy::Bundled);
        assert_eq!(b.kind, DecisionKind::BundledForced);
        assert!(b.use_bundled());

        // REPRO debug entry prevents treating a deterministic hash as a newer build date
        let repro_f = inspect_dll_bytes(&repro_dll);
        assert!(repro_f.repro_timestamp && repro_f.build_timestamp.is_none());
        let repro = Candidate {
            version_text: "1.43.0".into(),
            version: Some([1, 43, 0]),
            dll: repro_f,
            readable_on_disk: true,
            broken: None,
        };
        let r = choose_offline(&repro, &bun, Policy::Auto);
        assert_eq!(r.kind, DecisionKind::BundledSkippedSeparate);
        assert!(!r.separate_has_issue);
    }

    #[test]
    fn windows_and_linux_paths_both_resolve_for_profile_and_dropin() {
        let t = tmp("paths");
        let dirs = DataDirs::at(t.0.join("data"));
        let game = t.0.join("game");
        put(&game, "kiln/plugins/emf-lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
        put(
            &game,
            "kiln/plugins/emf-lua/lua.dll",
            &build_lua_pe(
                &["emf_mod_load", "kiln_emf_libraries_v1"],
                1_797_724_800,
                false,
                &[("keen::ecs::PlayerState", "PlayerState", 104, 1)],
            ),
        );
        // Put old 1.43.0 in Library under its kdh1 folder so Windows-path fallback resolves via dirs too.
        let old_src = t.0.join("src-old");
        put(&old_src, "mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
        put(
            &old_src,
            "lua.dll",
            &build_lua_pe(
                &["emf_mod_load"],
                1_796_083_200,
                false,
                &[("keen::ecs::PlayerState", "PlayerState", 96, 1)],
            ),
        );
        let imp = crate::library::import(&dirs, &[old_src], &mut crate::task::NoProgress).unwrap();
        let lib_ref = imp.imported.first().unwrap();
        let lib_folder = crate::library::path_of(&dirs, lib_ref).unwrap();

        let make_pf = |path: String, enabled: bool| -> ProfileFile {
            serde_json::from_value(serde_json::json!({
                "format": 1,
                "id": "desjay",
                "name": "Desjay",
                "generation": 644,
                "dropins": false,
                "mods": {
                    "emf": [{
                        "id": "lua",
                        "version": "1.43.0",
                        "path": path,
                        "enabled": enabled,
                        "hash": lib_ref.hash
                    }]
                }
            }))
            .unwrap()
        };

        // 1. Windows drive path (like HadToRegister's D:\Game Tools\...\1.43.0+99ed6bea)
        let win_pf = make_pf(
            r"D:\Game Tools\Enshrouded\Kiln Mods\library\emf\lua\1.43.0+99ed6bea".into(),
            true,
        );
        let win_st = inspect(Some(&dirs), &game, None, Some(&win_pf), None).unwrap();
        assert_eq!((win_st.origin, win_st.decision, win_st.separate_has_issue),
            (SeparateOrigin::Profile, DecisionKind::BundledSkippedSeparate, true));
        assert!(win_st.why.contains("PlayerState (96 vs 104)"), "{}", win_st.why);

        // 2. Linux native path
        let lin_pf = make_pf(lib_folder.to_string_lossy().into_owned(), true);
        let lin_st = inspect(None, &game, None, Some(&lin_pf), None).unwrap();
        assert_eq!(lin_st.decision, DecisionKind::BundledSkippedSeparate);
        assert!(lin_st.why.contains("PlayerState (96 vs 104)"), "{}", lin_st.why);

        // 3. Proton Z:\ path (without dirs, using winpath::z_to_unix)
        #[cfg(unix)]
        {
            let z_path = crate::winpath::unix_to_z(&lib_folder).unwrap();
            let z_pf = make_pf(z_path, true);
            let z_st = inspect(None, &game, None, Some(&z_pf), None).unwrap();
            assert_eq!(z_st.decision, DecisionKind::BundledSkippedSeparate);
            assert!(z_st.why.contains("PlayerState (96 vs 104)"), "{}", z_st.why);
        }

        // 4. Copy-mode relative Windows path under kiln/profiles/
        let copy_rel = r"profiles\desjay\emf\lua";
        put(&game, "kiln/profiles/desjay/emf/lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
        put(&game, "kiln/profiles/desjay/emf/lua/lua.dll", &fs::read(lib_folder.join("lua.dll")).unwrap());
        let copy_pf = make_pf(copy_rel.into(), true);
        let copy_st = inspect(None, &game, None, Some(&copy_pf), None).unwrap();
        assert_eq!(copy_st.decision, DecisionKind::BundledSkippedSeparate);
        assert!(copy_st.why.contains("PlayerState (96 vs 104)"), "{}", copy_st.why);

        // 5. Switched-off separate copy in profile -> None (never counts as a problem!)
        let off_pf = make_pf(lib_folder.to_string_lossy().into_owned(), false);
        assert_eq!(inspect(Some(&dirs), &game, None, Some(&off_pf), None), None);

        // 6. Live emf.json enrichment replaces offline detail with live game proof (and ignores stale mismatched entries)
        let live = serde_json::json!({
            "luaHost": {
                "policy": "auto",
                "decision": "bundled-skipped-separate",
                "separateHasIssue": true,
                "why": "compiled for different game types (43 mismatch(es), including PlayerState (96 vs game 104))",
                "separate": {"origin": "profile", "version": "1.43.0"}
            }
        });
        let enriched = inspect(None, &game, None, Some(&lin_pf), Some(&live)).unwrap();
        assert!(enriched.why.contains("PlayerState (96 vs game 104)"), "{}", enriched.why);

        // 7. Drop-in in emf/mods/ (disabled via mod.json -> None; enabled -> Dropin)
        put(&game, "emf/mods/lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20,"enabled":false}"#);
        put(&game, "emf/mods/lua/lua.dll", &fs::read(lib_folder.join("lua.dll")).unwrap());
        assert_eq!(inspect(None, &game, None, None, None), None);
        put(&game, "emf/mods/lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
        let drop_st = inspect(None, &game, None, None, None).unwrap();
        assert_eq!((drop_st.origin, drop_st.path.as_str(), drop_st.decision),
            (SeparateOrigin::Dropin, "emf/mods/lua", DecisionKind::BundledSkippedSeparate));

        // 8. Windows GameInstall path translation check
        let win_inst = GameInstall {
            id: "w".into(), kind: GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: Platform::Windows, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Native, source: "manual".into(),
        };
        assert_eq!(resolve_profile_folder(Some(&dirs), Some(&win_inst), &game, &win_pf.mods.emf[0]), Some(lib_folder));
    }
}

