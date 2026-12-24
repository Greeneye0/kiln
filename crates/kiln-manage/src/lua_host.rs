//! EMF Lua host inspection and comparison (bundled `kiln/plugins/emf-lua/` vs a separate `lua` mod).
//!
//! Only the game side (`native/plugins/emf/src/bundled_lua.h`) parses `emf::gen::reflect::kTypes[]` against the
//! running game's live `kiln.types` table and writes its verdict to `kiln/state/emf.json` (`"luaHost"`).
//! Here (`kiln-manage`) we reuse `crate::pe::parse` (bounded to 64 MiB, never loading or executing any DLL), adopt
//! a matching fresh `"luaHost"` entry from `emf.json` after a start, and otherwise run the exact same `choose_host`
//! rule offline with `ReflectionFit::Unknown` (verified against `native/plugins/emf/tests/lua_host_cases.txt`).

use crate::emf_deps;
use crate::game::GameInstall;
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::{FolderMod, ProfileFile};
use serde::{Deserialize, Serialize};
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};

pub const EMF_LOAD_EXPORT: &str = "emf_mod_load";
pub const KILN_LIBRARIES_EXPORT: &str = "kiln_emf_libraries_v1";
const MAX_DLL_READ: u64 = 64 * 1024 * 1024;
const IMAGE_FILE_DLL: u16 = 0x2000;
const IMAGE_FILE_MACHINE_AMD64: u16 = 0x8664;
const PE32_PLUS: u16 = 0x20b;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "kebab-case")]
pub enum Policy { #[default] Auto, Bundled, Separate }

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
        match self { Self::Auto => "auto", Self::Bundled => "bundled", Self::Separate => "separate" }
    }
}

/// Reads `emf.luaHost` from `<game>/kiln/kiln.json` (JSONC). Unrecognized or missing values default to `Policy::Auto`.
pub fn read_policy(game: &Path) -> Policy {
    let Ok(f) = fs::File::open(game.join("kiln/kiln.json")) else { return Policy::Auto };
    let Ok(meta) = f.metadata() else { return Policy::Auto };
    if !meta.is_file() || meta.len() > 1024 * 1024 { return Policy::Auto; }
    let mut text = String::new();
    if f.take(1024 * 1024 + 1).read_to_string(&mut text).is_err() || text.len() > 1024 * 1024 { return Policy::Auto; }
    crate::jsonc::parse(&text).ok()
        .and_then(|v| v.get("emf")?.get("luaHost")?.as_str().and_then(Policy::parse))
        .unwrap_or(Policy::Auto)
}

pub fn fnv1a_64_hex(bytes: &[u8]) -> String {
    let h = bytes.iter().fold(0xcbf2_9ce4_8422_2325u64, |h, &b| (h ^ u64::from(b)).wrapping_mul(0x0100_0000_01b3));
    format!("{h:016x}")
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct DllFacts {
    pub readable: bool,
    pub valid_pe: bool,
    pub has_emf_mod_load: bool,
    pub has_kiln_libraries: bool,
    pub file_size: u64,
    pub fnv64: String,
}

fn read_dll_bounded(path: &Path) -> Option<Vec<u8>> {
    let f = fs::File::open(path).ok()?;
    let meta = f.metadata().ok()?;
    if !meta.is_file() || meta.len() == 0 || meta.len() > MAX_DLL_READ { return None; }
    let mut buf = Vec::with_capacity(meta.len() as usize);
    f.take(MAX_DLL_READ + 1).read_to_end(&mut buf).ok()?;
    (!buf.is_empty() && buf.len() as u64 <= MAX_DLL_READ).then_some(buf)
}

/// Inspects a Windows x64 `lua.dll` via `crate::pe::parse` without loading or executing code.
pub fn inspect_dll_bytes(bytes: &[u8]) -> DllFacts {
    if bytes.is_empty() || bytes.len() as u64 > MAX_DLL_READ { return DllFacts::default(); }
    let mut out = DllFacts { readable: true, file_size: bytes.len() as u64, fnv64: fnv1a_64_hex(bytes), ..DllFacts::default() };
    if let Ok(info) = crate::pe::parse(bytes)
        && info.magic == PE32_PLUS && info.machine == IMAGE_FILE_MACHINE_AMD64 && (info.characteristics & IMAGE_FILE_DLL) != 0
    {
        out.valid_pe = true;
        out.has_emf_mod_load = info.exports.iter().any(|e| e == EMF_LOAD_EXPORT);
        out.has_kiln_libraries = info.exports.iter().any(|e| e == KILN_LIBRARIES_EXPORT);
    }
    out
}

fn inspect_dll_with_bytes(path: &Path) -> (DllFacts, Option<Vec<u8>>) {
    read_dll_bounded(path).map(|b| (inspect_dll_bytes(&b), Some(b))).unwrap_or_default()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ReflectionFit {
    #[default] Unknown,
    BundledFitsSepBroken,
    SepFitsBundledBroken,
    BothFit,
    BothBrokenBundledCloser,
    BothBrokenSepCloser,
    BothBrokenTied,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DecisionKind { BundledSkippedSeparate, BundledForced, SeparateUsed, SeparateKept, SeparateForced }

impl DecisionKind {
    pub fn use_bundled(self) -> bool { matches!(self, Self::BundledSkippedSeparate | Self::BundledForced) }
    pub fn code(self) -> &'static str {
        match self {
            Self::BundledSkippedSeparate => "bundled-skipped-separate",
            Self::BundledForced => "bundled-forced",
            Self::SeparateUsed => "separate-used",
            Self::SeparateKept => "separate-kept",
            Self::SeparateForced => "separate-forced",
        }
    }
    pub fn from_emf_json(s: &str) -> Option<Self> {
        match s {
            "bundled-skipped-separate" => Some(Self::BundledSkippedSeparate),
            "bundled-forced" => Some(Self::BundledForced),
            "separate-used" => Some(Self::SeparateUsed),
            "separate-kept" => Some(Self::SeparateKept),
            "separate-forced" => Some(Self::SeparateForced),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Decision {
    pub kind: DecisionKind,
    pub separate_has_issue: bool,
    pub bundled_fits_game: bool,
    pub why: String,
}
impl Decision { pub fn use_bundled(&self) -> bool { self.kind.use_bundled() } }

#[derive(Debug, Clone, Default)]
pub struct HostInput {
    pub policy: Policy,
    pub sep_usable: bool,
    pub sep_problem: Option<String>,
    pub sep_version: Option<[u64; 3]>,
    pub sep_version_text: String,
    pub sep_kiln_libs: bool,
    pub bun_version: Option<[u64; 3]>,
    pub bun_version_text: String,
    pub bun_kiln_libs: bool,
    pub same_bytes: bool,
    pub fit: ReflectionFit,
}

pub fn parse_emf_version(s: &str) -> Option<[u64; 3]> {
    let mut v = [0u64; 3];
    let mut parts = 0usize;
    for part in s.trim().split('.') {
        if part.is_empty() || parts >= 3 || !part.bytes().all(|b| b.is_ascii_digit()) { return None; }
        v[parts] = part.parse::<u64>().ok()?;
        parts += 1;
    }
    (parts > 0).then_some(v)
}

/// Unified decision rule mirroring `native/plugins/emf/src/bundled_lua.h::choose_host`
/// (verified against the shared table `native/plugins/emf/tests/lua_host_cases.txt`).
pub fn choose_host(i: &HostInput) -> Decision {
    use DecisionKind::*;
    use ReflectionFit::*;
    let mk = |kind, separate_has_issue, bundled_fits_game, why: String| Decision { kind, separate_has_issue, bundled_fits_game, why };
    let both_broken = matches!(i.fit, BothBrokenBundledCloser | BothBrokenSepCloser | BothBrokenTied);
    let bun_fits = !both_broken && i.fit != SepFitsBundledBroken;
    let fit_note = if i.fit == BothBrokenTied { "; both copies also mismatch this game update" }
        else if bun_fits { "" }
        else { "; Kiln's bundled copy mismatches this game update" };

    let mut d = if !i.sep_usable {
        let p = i.sep_problem.as_deref().filter(|s| !s.is_empty()).unwrap_or("missing or invalid DLL");
        mk(BundledSkippedSeparate, true, bun_fits, format!("cannot load ({p}){fit_note}"))
    } else {
        match i.fit {
            BundledFitsSepBroken => mk(BundledSkippedSeparate, true, true, "built for different game types; Kiln's bundled copy fits the running game".into()),
            SepFitsBundledBroken => mk(SeparateUsed, false, false, "fits the running game's types while Kiln's bundled copy mismatches".into()),
            BothBrokenBundledCloser => mk(BundledSkippedSeparate, true, false, "built for older game types; Kiln's bundled copy is closer, though this game update also changed types it uses".into()),
            BothBrokenSepCloser => mk(SeparateUsed, true, false, "closer to the running game's types than Kiln's bundled copy, though this game update also changed types it uses".into()),
            BothFit | BothBrokenTied | Unknown => {
                let same_ver = i.sep_version.is_some() && i.sep_version == i.bun_version;
                match (i.sep_version, i.bun_version) {
                    (Some(sv), Some(bv)) if sv > bv => mk(SeparateUsed, i.fit == BothBrokenTied, bun_fits, format!("newer version ({} vs Kiln's bundled {}){fit_note}", i.sep_version_text, i.bun_version_text)),
                    (Some(sv), Some(bv)) if sv < bv => mk(BundledSkippedSeparate, true, bun_fits, format!("older version ({} vs Kiln's bundled {}){fit_note}", i.sep_version_text, i.bun_version_text)),
                    _ if i.same_bytes => mk(BundledSkippedSeparate, false, bun_fits, format!("identical to Kiln's bundled Lua host{fit_note}")),
                    _ if same_ver && i.fit == BothFit && i.bun_kiln_libs && !i.sep_kiln_libs => mk(BundledSkippedSeparate, true, true, format!("same version {} without Kiln's Lua library bridge", i.sep_version_text)),
                    _ if i.fit == BothBrokenTied => mk(SeparateKept, true, false, "both copies mismatch this game update".into()),
                    _ if same_ver && i.bun_kiln_libs && !i.sep_kiln_libs => mk(SeparateKept, true, bun_fits, format!("same version {} without Kiln's Lua library bridge; Kiln checks it against the game at launch", i.sep_version_text)),
                    _ if i.sep_version.is_none() => mk(SeparateKept, false, bun_fits, "no manifest version to compare; Kiln checks it against the game at launch".into()),
                    _ => mk(SeparateKept, false, bun_fits, format!("custom build at version {}; cannot be compared automatically", i.sep_version_text)),
                }
            }
        }
    };
    match i.policy {
        Policy::Separate => { d.kind = SeparateForced; d.why = format!("kept by kiln.json emf.luaHost=\"separate\" ({})", d.why); }
        Policy::Bundled => { d.kind = BundledForced; d.why = format!("skipped by kiln.json emf.luaHost=\"bundled\" ({})", d.why); }
        Policy::Auto => {}
    }
    d
}

/// Finds the DLL path for an EMF Lua host folder (manifest `"dll"` or default `lua.dll`, or a loose `.dll`),
/// with case-insensitive fallback on Unix for Proton/mixed-case files.
pub fn dll_path_of(folder_or_dll: &Path) -> PathBuf {
    if folder_or_dll.is_file() { return folder_or_dll.to_path_buf(); }
    let name = crate::manifest::read_text(&folder_or_dll.join("mod.json")).ok()
        .and_then(|t| crate::jsonc::parse(&t).ok())
        .and_then(|j| j.get("dll")?.as_str().map(str::to_string))
        .filter(|s| !s.is_empty() && !s.contains("..") && !s.contains(':'))
        .unwrap_or_else(|| "lua.dll".to_string());
    let direct = folder_or_dll.join(&name);
    if direct.is_file() { return direct; }
    if !name.contains('/') && !name.contains('\\')
        && let Ok(entries) = fs::read_dir(folder_or_dll)
    {
        for e in entries.flatten().take(256) {
            if e.file_name().to_string_lossy().eq_ignore_ascii_case(&name) && e.path().is_file() {
                return e.path();
            }
        }
    }
    direct
}

pub(crate) fn dropin_enabled(path: &Path) -> bool {
    if !path.is_dir() { return true; }
    crate::manifest::read_text(&path.join("mod.json")).ok()
        .and_then(|t| crate::jsonc::parse(&t).ok())
        .and_then(|j| j.get("enabled")?.as_bool())
        .unwrap_or(true)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SeparateOrigin { Profile, Dropin }

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LuaHostStatus {
    pub origin: SeparateOrigin,
    pub decision: DecisionKind,
    pub policy: Policy,
    pub separate_has_issue: bool,
    pub bundled_fits_game: bool,
    pub id: String,
    pub name: String,
    /// Manifest version, or `""` for a loose DLL without `mod.json`.
    pub version: String,
    pub bundled_version: String,
    pub path: String,
    pub why: String,
}

/// Resolves a profile entry's game-side path (`D:\...`, `Z:\...`, `profiles\...`, or `/...`) to a host folder,
/// falling back to the Library folder via `dirs`. Works for both Windows and Linux paths.
pub fn resolve_profile_folder(dirs: Option<&DataDirs>, install: Option<&GameInstall>, game: &Path, entry: &FolderMod) -> Option<PathBuf> {
    if let Some(inst) = install && let Ok(p) = crate::winpath::to_host(&entry.path, inst) && p.is_dir() { return Some(p); }
    if let Some(p) = crate::winpath::z_to_unix(&entry.path) && p.is_dir() { return Some(p); }
    let raw = entry.path.trim();
    if !raw.is_empty() && !crate::winpath::is_absolute_game_path(raw) && !raw.starts_with('/') {
        let rel = game.join("kiln").join(raw.replace('\\', "/"));
        if rel.is_dir() { return Some(rel); }
    }
    if !raw.is_empty() {
        let direct = PathBuf::from(raw);
        if direct.is_dir() { return Some(direct); }
    }
    if let Some(d) = dirs
        && let Some(hash) = entry.hash.as_deref().filter(|h| !h.is_empty())
        && let Some(version) = entry.version.as_deref().filter(|v| !v.is_empty())
    {
        let r = LibraryRef { kind: ModKind::Emf, id: entry.id.clone(), version: version.to_string(), hash: hash.to_string() };
        if let Ok(p) = crate::library::path_of(d, &r) && p.is_dir() { return Some(p); }
    }
    None
}

fn dll_matches_live(facts: &DllFacts, obj: Option<&serde_json::Value>) -> bool {
    if !facts.readable { return true; }
    let Some(o) = obj else { return true };
    if o.get("fileSize").and_then(|v| v.as_u64()).is_some_and(|sz| sz != facts.file_size) { return false; }
    if o.get("fnv64").and_then(|v| v.as_str()).filter(|s| !s.is_empty()).is_some_and(|h| h != facts.fnv64) { return false; }
    true
}

fn apply_live_emf_state(status: &mut LuaHostStatus, sep_dll: &DllFacts, bun_dll: &DllFacts, emf_state: Option<&serde_json::Value>) {
    let Some(lh) = emf_state.and_then(|v| v.get("luaHost")).filter(|v| v.is_object()) else { return };
    let (sep, bun) = (lh.get("separate"), lh.get("bundled"));
    let origin_ok = matches!(
        (status.origin, sep.and_then(|s| s.get("origin")).and_then(|v| v.as_str())),
        (SeparateOrigin::Profile, Some("profile")) | (SeparateOrigin::Dropin, Some("legacy"))
    );
    let policy_ok = lh.get("policy").and_then(|v| v.as_str()) == Some(status.policy.as_str());
    let sep_ver_ok = sep.and_then(|s| s.get("version")).and_then(|v| v.as_str()) == Some(status.version.as_str());
    let bun_ver_ok = bun.and_then(|b| b.get("version")).and_then(|v| v.as_str()).is_none_or(|v| v == status.bundled_version);
    if !origin_ok || !policy_ok || !sep_ver_ok || !bun_ver_ok || !dll_matches_live(sep_dll, sep) || !dll_matches_live(bun_dll, bun) {
        return;
    }
    if let Some(dec) = lh.get("decision").and_then(|v| v.as_str()).and_then(DecisionKind::from_emf_json) { status.decision = dec; }
    if let Some(issue) = lh.get("separateHasIssue").and_then(|v| v.as_bool()) { status.separate_has_issue = issue; }
    if let Some(fits) = lh.get("bundledFitsGame").and_then(|v| v.as_bool()) { status.bundled_fits_game = fits; }
    if let Some(why) = lh.get("why").and_then(|v| v.as_str()).filter(|s| !s.is_empty()) { status.why = why.to_string(); }
}

fn evaluate_pair(
    origin: SeparateOrigin, policy: Policy, id: String, name: String, sep_version: String, sep_has_version: bool,
    sep_path_disp: String, sep_disk: Option<&Path>, sep_broken: Option<String>, bun_folder: &Path, bun_version: String,
    emf_state: Option<&serde_json::Value>,
) -> LuaHostStatus {
    let (sep_dll, sep_bytes) = sep_disk.map(|p| inspect_dll_with_bytes(&dll_path_of(p))).unwrap_or_default();
    let (bun_dll, bun_bytes) = inspect_dll_with_bytes(&bun_folder.join("lua.dll"));
    let sep_readable = sep_disk.is_some_and(Path::exists);
    let (sep_usable, sep_problem) = if let Some(why) = sep_broken {
        (false, Some(why))
    } else if sep_readable && (!sep_dll.valid_pe || !sep_dll.has_emf_mod_load) {
        let why = if !sep_dll.valid_pe { "lua.dll is missing, too large, or not a valid 64-bit DLL" } else { "lua.dll does not export emf_mod_load" };
        (false, Some(why.to_string()))
    } else { (true, None) };
    let dec = choose_host(&HostInput {
        policy, sep_usable, sep_problem,
        sep_version: sep_has_version.then(|| parse_emf_version(&sep_version)).flatten(),
        sep_version_text: if sep_has_version { sep_version.clone() } else { String::new() },
        sep_kiln_libs: sep_dll.has_kiln_libraries,
        bun_version: parse_emf_version(&bun_version), bun_version_text: bun_version.clone(),
        bun_kiln_libs: bun_dll.has_kiln_libraries,
        same_bytes: sep_bytes.is_some() && sep_bytes == bun_bytes,
        fit: ReflectionFit::Unknown,
    });
    let mut status = LuaHostStatus {
        origin, decision: dec.kind, policy, separate_has_issue: dec.separate_has_issue,
        bundled_fits_game: dec.bundled_fits_game, id, name,
        version: if sep_has_version { sep_version } else { String::new() },
        bundled_version: bun_version, path: sep_path_disp, why: dec.why,
    };
    apply_live_emf_state(&mut status, &sep_dll, &bun_dll, emf_state);
    status
}

/// Decides for `emf_deps::preview_mods` whether Kiln's bundled Lua host replaces an enabled separate copy.
pub(crate) fn preview_uses_bundled(
    game: &Path, origin: SeparateOrigin, sep_path: &Path, sep_version: &str, sep_loose: bool,
    sep_broken: Option<String>, bun_folder: &Path, bun_version: &str, policy: Policy,
) -> bool {
    let emf_state = fs::read_to_string(game.join("kiln/state/emf.json")).ok().and_then(|t| serde_json::from_str(&t).ok());
    evaluate_pair(
        origin, policy, "lua".into(), "Lua Scripts".into(), sep_version.into(), !sep_loose,
        String::new(), Some(sep_path), sep_broken, bun_folder, bun_version.into(), emf_state.as_ref(),
    ).decision.use_bundled()
}

/// Inspects a game folder and active profile for an enabled separate EMF `lua` host alongside Kiln's bundled host.
/// Returns `None` when Kiln's bundled host is absent, no separate `lua` host exists, or it is switched off.
pub fn inspect(
    dirs: Option<&DataDirs>, game: &Path, install: Option<&GameInstall>,
    profile_file: Option<&ProfileFile>, emf_state: Option<&serde_json::Value>,
) -> Option<LuaHostStatus> {
    let (bun, bun_folder) = emf_deps::bundled_lua(game)?;
    let policy = read_policy(game);

    if let Some(pf) = profile_file && let Some(entry) = pf.mods.emf.iter().find(|m| m.id.eq_ignore_ascii_case("lua")) {
        if !entry.enabled { return None; }
        let folder = resolve_profile_folder(dirs, install, game, entry);
        let parsed = folder.as_deref().and_then(|f| emf_deps::read_folder(f, Some(&entry.id), true));
        let name = parsed.as_ref().map(|m| m.name.clone()).filter(|n| !n.is_empty()).unwrap_or_else(|| "Lua Scripts".into());
        let version = parsed.as_ref().map(|m| m.version.clone()).filter(|v| !v.is_empty()).or_else(|| entry.version.clone()).unwrap_or_default();
        let has_ver = !version.is_empty();
        let broken = parsed.as_ref().and_then(|m| m.broken.clone());
        return Some(evaluate_pair(
            SeparateOrigin::Profile, policy, entry.id.clone(), name, version, has_ver,
            entry.path.clone(), folder.as_deref(), broken, &bun_folder, bun.version, emf_state,
        ));
    }

    if !profile_file.is_none_or(|pf| pf.dropins.names(ModKind::Emf)) { return None; }
    for (m, path) in emf_deps::dropin_candidates(&game.join(crate::paths::game::DROPIN_EMF)) {
        if m.id != "lua" { continue; }
        if !m.enabled || !dropin_enabled(&path) { return None; }
        let loose = path.is_file();
        let rel = path.strip_prefix(game).map(|p| p.to_string_lossy().replace('\\', "/")).unwrap_or_else(|_| "emf/mods/lua".into());
        let name = if m.name.is_empty() { "Lua Scripts".into() } else { m.name };
        return Some(evaluate_pair(
            SeparateOrigin::Dropin, policy, m.id, name, m.version, !loose,
            rel, Some(&path), m.broken, &bun_folder, bun.version, emf_state,
        ));
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::game::{GameInstall, GameKind, PathMode, Platform};
    use crate::pe::build_test_dll;
    use crate::profile::ProfileFile;

    struct Tmp(PathBuf);
    impl Drop for Tmp { fn drop(&mut self) { let _ = fs::remove_dir_all(&self.0); } }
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

    #[test]
    fn shared_decision_table_matches_cpp() {
        const TABLE: &str = include_str!("../../../native/plugins/emf/tests/lua_host_cases.txt");
        let mut count = 0usize;
        for line in TABLE.lines().map(str::trim).filter(|l| !l.is_empty() && !l.starts_with('#')) {
            let c: Vec<&str> = line.split('|').map(str::trim).collect();
            assert_eq!(c.len(), 13, "bad row: {line}");
            let fit = match c[8] {
                "unknown" => ReflectionFit::Unknown,
                "bundled-fits-sep-broken" => ReflectionFit::BundledFitsSepBroken,
                "sep-fits-bundled-broken" => ReflectionFit::SepFitsBundledBroken,
                "both-fit" => ReflectionFit::BothFit,
                "both-broken-bundled-closer" => ReflectionFit::BothBrokenBundledCloser,
                "both-broken-sep-closer" => ReflectionFit::BothBrokenSepCloser,
                "both-broken-tied" => ReflectionFit::BothBrokenTied,
                other => panic!("unknown fit {other}"),
            };
            let d = choose_host(&HostInput {
                policy: Policy::parse(c[1]).unwrap(),
                sep_usable: c[2] == "1",
                sep_problem: (c[2] != "1").then(|| "invalid DLL".into()),
                sep_version: (c[3] != "-").then(|| parse_emf_version(c[3]).unwrap()),
                sep_version_text: if c[3] == "-" { String::new() } else { c[3].into() },
                sep_kiln_libs: c[4] == "1",
                bun_version: (c[5] != "-").then(|| parse_emf_version(c[5]).unwrap()),
                bun_version_text: if c[5] == "-" { String::new() } else { c[5].into() },
                bun_kiln_libs: c[6] == "1",
                same_bytes: c[7] == "1",
                fit,
            });
            assert_eq!((d.kind.code(), d.use_bundled(), d.separate_has_issue, d.bundled_fits_game),
                (c[9], c[10] == "1", c[11] == "1", c[12] == "1"), "case {} failed: {d:?}", c[0]);
            count += 1;
        }
        assert!(count >= 20);
    }

    /// The launcher's texts say only that Kiln uses its own Lua host: that it does not fit the game stands in `why`.
    #[test]
    fn why_says_that_the_bundled_copy_does_not_fit_whenever_it_is_used() {
        use ReflectionFit::*;
        for fit in [Unknown, BundledFitsSepBroken, SepFitsBundledBroken, BothFit, BothBrokenBundledCloser, BothBrokenSepCloser, BothBrokenTied] {
            for (sep_usable, same_bytes, sep) in [(false, false, "1.43.0"), (true, true, "1.43.0"), (true, false, "1.33.0"), (true, false, "1.43.0")] {
                for policy in [Policy::Auto, Policy::Bundled] {
                    let d = choose_host(&HostInput {
                        policy, sep_usable, sep_problem: None, sep_version: parse_emf_version(sep), sep_version_text: sep.into(),
                        sep_kiln_libs: false, bun_version: parse_emf_version("1.43.0"), bun_version_text: "1.43.0".into(),
                        bun_kiln_libs: true, same_bytes, fit,
                    });
                    let said = ["mismatch", "also changed types it uses"].iter().any(|w| d.why.contains(w));
                    assert!(!d.use_bundled() || said != d.bundled_fits_game, "{fit:?}: {d:?}");
                }
            }
        }
    }

    #[test]
    fn windows_linux_proton_case_symlink_and_live_emf_json_staleness() {
        let t = tmp("paths");
        let dirs = DataDirs::at(t.0.join("data"));
        let game = t.0.join("game");
        let bun_bytes = build_test_dll(&["emf_mod_load", "kiln_emf_libraries_v1"], b"bundled-143");
        let old_bytes = build_test_dll(&["emf_mod_load"], b"old-143");
        let replaced_bytes = build_test_dll(&["emf_mod_load"], b"custom-143-replaced");
        put(&game, "kiln/plugins/emf-lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
        put(&game, "kiln/plugins/emf-lua/lua.dll", &bun_bytes);

        let old_src = t.0.join("src-old");
        put(&old_src, "mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
        put(&old_src, "lua.dll", &old_bytes);
        let imp = crate::library::import(&dirs, &[old_src], &mut crate::task::NoProgress).unwrap();
        let lib_ref = imp.imported.first().unwrap();
        let lib_folder = crate::library::path_of(&dirs, lib_ref).unwrap();

        let make_pf = |path: String, enabled: bool| -> ProfileFile {
            serde_json::from_value(serde_json::json!({
                "format": 1, "id": "desjay", "name": "Desjay", "generation": 644, "dropins": false,
                "mods": { "emf": [{ "id": "lua", "version": "1.43.0", "path": path, "enabled": enabled, "hash": lib_ref.hash }] }
            })).unwrap()
        };

        // Windows drive path (via dirs), Linux native, Proton Z:\, copy-mode relative, switched-off -> None
        let win_pf = make_pf(r"D:\Game Tools\Enshrouded\Kiln Mods\library\emf\lua\1.43.0+99ed6bea".into(), true);
        let win_st = inspect(Some(&dirs), &game, None, Some(&win_pf), None).unwrap();
        assert_eq!((win_st.origin, win_st.decision, win_st.separate_has_issue), (SeparateOrigin::Profile, DecisionKind::SeparateKept, true));

        let lin_pf = make_pf(lib_folder.to_string_lossy().into_owned(), true);
        assert_eq!(inspect(None, &game, None, Some(&lin_pf), None).unwrap().decision, DecisionKind::SeparateKept);
        #[cfg(unix)]
        assert_eq!(inspect(None, &game, None, Some(&make_pf(crate::winpath::unix_to_z(&lib_folder).unwrap(), true)), None).unwrap().decision, DecisionKind::SeparateKept);

        put(&game, "kiln/profiles/desjay/emf/lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}"#);
        put(&game, "kiln/profiles/desjay/emf/lua/lua.dll", &old_bytes);
        assert_eq!(inspect(None, &game, None, Some(&make_pf(r"profiles\desjay\emf\lua".into(), true)), None).unwrap().decision, DecisionKind::SeparateKept);
        assert_eq!(inspect(Some(&dirs), &game, None, Some(&make_pf(lib_folder.to_string_lossy().into_owned(), false)), None), None);

        // Fresh emf.json promotes to live verdict; stale emf.json (different fileSize/fnv64 at same 1.43.0) is ignored
        let make_live = |bytes: &[u8], why: &str| serde_json::json!({
            "luaHost": {
                "policy": "auto", "decision": "bundled-skipped-separate", "separateHasIssue": true, "bundledFitsGame": true, "why": why,
                "separate": { "origin": "profile", "version": "1.43.0", "fileSize": bytes.len(), "fnv64": fnv1a_64_hex(bytes) },
                "bundled": { "version": "1.43.0", "fileSize": bun_bytes.len(), "fnv64": fnv1a_64_hex(&bun_bytes) }
            }
        });
        let enriched = inspect(None, &game, None, Some(&lin_pf), Some(&make_live(&old_bytes, "PlayerState (96 vs game 104)"))).unwrap();
        assert_eq!(enriched.decision, DecisionKind::BundledSkippedSeparate);
        assert!(enriched.why.contains("PlayerState (96 vs game 104)"));
        let not_stale = inspect(None, &game, None, Some(&lin_pf), Some(&make_live(&replaced_bytes, "stale verdict"))).unwrap();
        assert_eq!(not_stale.decision, DecisionKind::SeparateKept);
        assert!(!not_stale.why.contains("stale verdict"));

        // Mixed-case folder and DLL name on Unix (emf/mods/Lua/Lua.dll) + disabled drop-in -> None
        put(&game, "emf/mods/Lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20,"enabled":false}"#);
        put(&game, "emf/mods/Lua/Lua.dll", &old_bytes);
        assert_eq!(inspect(None, &game, None, None, None), None);
        put(&game, "emf/mods/Lua/mod.json", br#"{"id":"lua","name":"Lua Scripts","version":"1.33.0","emf":20}"#);
        let case_st = inspect(None, &game, None, None, None).unwrap();
        assert_eq!((case_st.origin, case_st.path.as_str(), case_st.decision), (SeparateOrigin::Dropin, "emf/mods/Lua", DecisionKind::BundledSkippedSeparate));
        assert!(case_st.why.contains("older version"), "{}", case_st.why);

        // Symlink drop-in to bundled folder -> identical bytes -> BundledSkippedSeparate (no issue)
        #[cfg(unix)]
        {
            fs::remove_dir_all(game.join("emf/mods/Lua")).unwrap();
            std::os::unix::fs::symlink(game.join("kiln/plugins/emf-lua"), game.join("emf/mods/lua")).unwrap();
            let sym_st = inspect(None, &game, None, None, None).unwrap();
            assert_eq!((sym_st.decision, sym_st.separate_has_issue), (DecisionKind::BundledSkippedSeparate, false));
        }

        // Windows GameInstall path translation + truncated/garbage DLL never crashes
        let win_inst = GameInstall {
            id: "w".into(), kind: GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: Platform::Windows, prefix: None,
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Native, source: "manual".into(),
        };
        assert_eq!(resolve_profile_folder(Some(&dirs), Some(&win_inst), &game, &win_pf.mods.emf[0]), Some(lib_folder));
        for cut in 0..=old_bytes.len().min(256) {
            let _ = inspect_dll_bytes(&old_bytes[..cut]);
        }
    }
}
