//! Two other mods on the same game code (0.2.0-dev.32.12): the launcher's warning about any two non-Kiln mods
//! (ShroudForge, EML, Greeneye, Library natives, any other DLL in the game) whose patches met at the last start. Mechanism,
//! not policy: it names both mods and the place and offers "switch one off"; it never blocks a start or changes anything.
//! Docs: docs/kiln/engines/README.md "When two other mods change the same game code".
//!
//! The data is the last start's `<game>/kiln/state/hooks.json` `codePatches` (sigdb's patch map, since 0.2.0-dev.29.8):
//! every place where the live code differed from the exe file's, with the module its jump or redirected call goes into
//! (`by`; kiln-core follows a relay stub to the module it serves). A patch is that module's mod's
//! ([`Attribution`]): a Library mod by its folder (`.kiln-library.json` in Kiln's game-folder copy, a Library or Copy-mode
//! path), a player's own `greeneye/<id>/` folder by its own `mod.json` (that names the folder and this DLL), else by its
//! folder's name among the profile's mods, else the DLL itself. Greeneye's hot-reload shadow copies,
//! `<mod folder>/.hot/<stem>.<pid>.<n>.dll`, are their mod's when the stem is its `mod.json` `dll` (one mod across
//! starts, whatever the process id). Kiln's own patches go into its detours (no module) or Kiln's own folders; foreign
//! files in `kiln/chain` and `kiln/profiles` still count. Kiln mods and plugins chain through Kiln's hooks and
//! registries: none of them count.
//!
//! Two mods meet ([`ClashHow`]) when
//! - `bytes`: their patched ranges overlap (not proof of breakage: hooks may chain);
//! - `function`: both patch inside one function of the game's code, by the exe's own function table (its x64
//!   exception directory, [`crate::pe::function_table`]; one entry per function chunk, as tools/sigport's `chunk_of`).
//!   Only when the exe is the one that start ran (boot.json `exe.sha256` of the same pid); else this test is off;
//! - `needs`: one patches bytes another mod looks for when it starts. `<game>/kiln/sigdb/foreign/<id>.json` lists them
//!   (sigdb/foreign in the repo: a mod's scans, the Kiln symbols on each scan's bytes and the feature that needs it;
//!   located on the build by the build record `kiln/sigdb/builds/<side>/<sha>.json`). A mod that only reads leaves no
//!   patch of its own, so this is how Building Tools with Transmogrification Station shows: Transmog's jump on
//!   ui/NativeTextLine, the text line Building Tools' menu finds by its bytes.
//!
//! Patches of one mod (or of one DLL Kiln knows no mod for) never pair. A pair a compat rule already names (one `when`
//! matcher for each side, e.g. the curated Creative Mode + Building Tools warnings, which warn before the first start)
//! is left to that rule ([`ForeignClashes::curated`]). A mod switched off in the profile since that start ends its pairs.
//!
//! Pairs left to their engine (kiln#343, 0.2.0-dev.33.15): two mods of one engine that only share a function (every
//! place `function`: no byte in common, no startup scan hit) go to [`ForeignClashes::engine_managed`] instead of the
//! warning when both mods' own manifests say their engine manages that (`"kilnSharedFunctions": "engine"`, read from
//! Greeneye's `mod.json`) and Kiln is certain whose every module of both is ([`ClashMod::engine_managed`]: Kiln's copy,
//! the Library, Copy mode, or the player's own `greeneye/<id>/` folder; a shadow copy only of this start's process).
//! `bytes`, `needs`, a compat rule's pair, two engines, a mod of no known engine and one uncertain module keep the
//! warning. Mechanism, not policy: the mod's author opts in, the pair stays in the data and in the launcher log.

use crate::compat::{self, CodePatchRow, HooksState, Matcher, SourcedRule};
use crate::game::{GameInstall, GameKind};
use crate::library::LibraryEntry;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::profile::Profile;
use crate::{Error, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashMap};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

/// Where an installed Kiln keeps the foreign-scan registry (tools/package/stage.sh copies `sigdb/foreign/*.json` there).
pub const FOREIGN_DIR: &str = "kiln/sigdb/foreign";
/// boot.json of the last start.
pub const BOOT_JSON: &str = "kiln/state/boot.json";
/// Pairs reported, places kept per pair, registry files and their size, owners told apart.
pub const MAX_CLASHES: usize = 64;
pub const MAX_PLACES: usize = 8;
const MAX_FOREIGN_FILES: usize = 64;
const MAX_FOREIGN_BYTES: u64 = 1 << 20;
const MAX_OWNERS: usize = 256;
const MAX_DLLS: usize = 32;
const MAX_LABEL: usize = 260;
const MAX_SCAN_SYMBOLS: usize = 1024;
/// The top-level key of a mod's own manifest, and its one value, that leave same-function pairs between mods of its
/// engine to that engine (#343). Any other value, or a value that is no string, is no opt-in.
pub const SHARED_FUNCTIONS_KEY: &str = "kilnSharedFunctions";
pub const SHARED_FUNCTIONS_ENGINE: &str = "engine";
/// Greeneye's shadow copies' folder in a mod's folder (hot reload, native/plugins/greeneye/src/hot.cpp `Load`).
pub const HOT_DIR: &str = ".hot";
const GREENEYE_MANIFEST: &str = "mod.json";
const MAX_MANIFEST_BYTES: u64 = 64 << 10;

/// How two mods meet, worst first.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ClashHow {
    /// `a` changed bytes `b` looks for when it starts (the foreign-scan registry): `b`'s feature stays off.
    Needs,
    /// Their patched ranges overlap; chaining may still preserve both hooks.
    Bytes,
    /// Both patch inside one function of the game.
    Function,
}

/// One side of a pair: a mod the launcher knows (kind and id), or a DLL it knows no mod for.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ClashMod {
    pub kind: Option<ModKind>,
    pub id: Option<String>,
    /// The Library entry's name, else the mod's id, else the DLL's file name and folder.
    pub name: String,
    /// Its DLLs' file names: the modules its patches go into, then the DLLs of its Library version.
    pub modules: Vec<String>,
    /// Unmanaged DLL identity, when the snapshot provides a path. Same-named DLLs in different folders are distinct;
    /// this is display/identity text only and is never opened. Absent for a known mod or an older snapshot.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub module_path: Option<String>,
    /// In the profile: on (true) or switched off (false). None: the profile does not list it (a DLL Kiln does not manage,
    /// or a mod of another profile), so the launcher has no switch for it.
    pub on: Option<bool>,
    /// The version in the profile (else the Library's newest when known; None for an unmanaged DLL).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub version: Option<String>,
    /// Kiln is certain whose this module is, it is the DLL the mod's own manifest names (or a shadow copy this start
    /// made of it), and that manifest leaves same-function pairs with mods of its engine to that engine
    /// (`"kilnSharedFunctions": "engine"`, #343). A mod is so only while every one of its modules is ([`sites`]).
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub engine_managed: bool,
}

impl ClashMod {
    pub fn key(&self) -> String {
        match (&self.kind, &self.id) {
            (Some(k), Some(id)) => format!("{}:{}", k.as_str(), id.to_ascii_lowercase()),
            _ => format!("dll:{}", self.module_path.as_deref().or_else(|| self.modules.first().map(String::as_str)).unwrap_or_default().to_ascii_lowercase()),
        }
    }
}

/// Where a pair meets.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ClashPlace {
    pub how: ClashHow,
    /// RVA in the game's exe (hex): the first byte both patched, the function's start, or the Kiln symbol `b` looks for.
    pub rva: String,
    /// sigdb's name of the place or of the function there, when Kiln has one (the launcher says it in words).
    pub symbol: Option<String>,
    /// `needs`: the scan of `b` that no longer finds its bytes, and the feature of `b` that then stays off, as the
    /// registry says them ("UI_BEGIN_TEXT", "its menu (required)").
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub scan: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub feature: Option<String>,
}

/// Two mods that met. For `needs`, `a` patched and `b` looks for the bytes.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ForeignClash {
    /// Both sides' keys, sorted ("shroudforge:building-tools|shroudforge:transmog-station"): stable across starts.
    pub key: String,
    pub a: ClashMod,
    pub b: ClashMod,
    /// The worst of `places`.
    pub how: ClashHow,
    /// Worst first, at most [`MAX_PLACES`].
    pub places: Vec<ClashPlace>,
}

/// A pair a compat rule names: that rule's warning says it, this one does not.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CuratedPair {
    pub rule: String,
    pub key: String,
}

/// A pair the player marked OK for these exact versions (order-independent); re-shows if either version changes.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AcknowledgedClash {
    /// Order-independent pair key (`"<aId>|<bId>"`, sorted), matching [`ForeignClash::key`].
    pub key: String,
    pub a_id: String,
    pub a_version: String,
    pub b_id: String,
    pub b_version: String,
}

/// The last start's pairs for a profile.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ForeignClashes {
    /// When kiln-core wrote hooks.json (None: no hooks.json, or it did not read).
    pub session: Option<String>,
    pub clashes: Vec<ForeignClash>,
    pub curated: Vec<CuratedPair>,
    /// Tests that did not run on this data, and why, in a sentence each (an older Kiln, the game changed since).
    pub off: Vec<String>,
    /// Pairs the player marked OK for this profile (each tied to both mods' versions).
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub acknowledged: Vec<AcknowledgedClash>,
    /// Pairs left to their engine (#343): two mods of one engine, both [`ClashMod::engine_managed`], whose places are
    /// all `function`. No warning; the Mods page lists them with the hidden warnings, the launcher log names them.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub engine_managed: Vec<ForeignClash>,
}

// ---------------------------------------------------------------------------------------------------------------------
// who made a patch

/// The module a `codePatches` row names.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PatchModule {
    /// File name ("transmog_station.dll").
    pub file: String,
    /// The bracket's path text: relative to the game folder with '/' ("mods/transmog-station/transmog_station.dll"),
    /// the file name for a module in the game folder itself, a full path outside it, or empty (an older core).
    pub path: String,
    /// A redirected call (`call redirected to`), not a jump over the place.
    pub call: bool,
}

/// The module of a row's `by`; None for Kiln's own detours (`jmp to 0x...`), bytes changed in place and other text.
pub fn patch_module(by: &str) -> Option<PatchModule> {
    let (rest, call) = if let Some(r) = by.strip_prefix("call redirected to ") {
        (r, true)
    } else if let Some(r) = by.strip_prefix("jmp to ") {
        (r, false)
    } else {
        return None;
    };
    // a relay stub kiln-core followed to the module it serves: "a relay at 0x7ff79e480000 for <module>"
    let rest = match rest.strip_prefix("a relay at ") {
        Some(r) => r.split_once(" for ")?.1,
        None => rest,
    };
    let (head, path) = match rest.strip_suffix(']').and_then(|r| r.rsplit_once(" [")) {
        Some((h, p)) => (h, p),
        None => (rest, ""),
    };
    let (file, offset) = head.rsplit_once("+0x")?;
    if file.is_empty() || file.starts_with("0x") || file.len() > MAX_LABEL || offset.is_empty()
        || !offset.bytes().all(|b| b.is_ascii_hexdigit()) || file.contains(['/', '\\']) {
        return None;
    }
    if path.len() > 32768 { return None; }
    let path = if path == "game folder" { file.to_string() } else { path.to_string() };
    Some(PatchModule { file: file.to_string(), path, call })
}

/// The path's parts ('\' or '/'), a `\\?\` prefix dropped.
fn parts(path: &str) -> Vec<&str> {
    path.strip_prefix("\\\\?\\").unwrap_or(path).split(['/', '\\']).filter(|s| !s.is_empty() && *s != ".").collect()
}

/// Relative to the game folder (what kiln-core writes for a module below it).
fn game_relative(path: &str) -> bool {
    !path.is_empty() && path.len() <= 32768 && !path.starts_with(['/', '\\']) && !path.contains(':')
        && parts(path).iter().all(|s| {
            let stem = s.split('.').next().unwrap_or_default().trim_end().to_ascii_uppercase();
            let device = matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$")
                || ["COM", "LPT"].iter().any(|p| stem.strip_prefix(p).is_some_and(|n| matches!(n, "0" | "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³")));
            !s.ends_with(['.', ' ']) && !device && !s.chars().any(|c| c.is_control() || "<>\"|?*".contains(c))
        })
}

/// Kiln's own code: `kiln-*.dll`, and every module in Kiln's folder except the DLLs it chain-loads for others
/// (`kiln/chain/`) and Copy mode's copies of a profile's mods (`kiln/profiles/`, told by their kind).
pub fn is_kiln_own(m: &PatchModule) -> bool {
    let f = m.file.to_ascii_lowercase();
    let p = parts(&m.path);
    // A foreign mod may itself be named kiln-*.dll. Its location wins over its file name.
    if game_relative(&m.path) && p.len() > 1 {
        return p[0].eq_ignore_ascii_case("kiln")
            && !p[1].eq_ignore_ascii_case("chain") && !p[1].eq_ignore_ascii_case("profiles");
    }
    (m.path.is_empty() || game_relative(&m.path)) && f.starts_with("kiln-") && f.ends_with(".dll")
}

/// (kind, id) a path names by Kiln's own layouts: `<data>/library/<kind>/<id>/...` and Copy mode's
/// `<game>/kiln/profiles/<pid>/<kind>/<id>/...`.
fn kind_id_of_path(path: &str) -> Option<(ModKind, String)> {
    let p = parts(path);
    if game_relative(path) && p.len() >= 6 && p[0].eq_ignore_ascii_case("kiln") && p[1].eq_ignore_ascii_case("profiles") {
        if let Some(k) = ModKind::parse(&p[3].to_ascii_lowercase()) {
            return Some((k, p[4].to_string()));
        }
    }
    if game_relative(path) && p.len() >= 4 && p[0].eq_ignore_ascii_case("library") {
        return ModKind::parse(&p[1].to_ascii_lowercase()).map(|k| (k, p[2].to_string()));
    }
    None
}

// Compare game-written Windows paths with a trusted host root, including Proton's Z: spelling. This only compares
// text: no absolute path from hooks.json is ever opened.
fn below(root: &Path, text: &str) -> Option<String> {
    let plain = crate::winpath::strip_verbatim(text);
    let host = crate::winpath::z_to_unix(&plain).unwrap_or_else(|| PathBuf::from(plain.as_ref()));
    let rel = crate::winpath::windows_below(root.to_str()?, host.to_str()?)?.join("/");
    game_relative(&rel).then_some(rel)
}

// Resolve links before reading; a module's game-relative text is not permission to follow a marker outside the
// game or Library. Callers open the resolved path, never the untrusted spelling. No file contents are read here.
fn confined(root: &Path, path: &Path) -> Option<PathBuf> {
    let root = root.canonicalize().ok()?;
    let path = path.canonicalize().ok()?;
    path.starts_with(root).then_some(path)
}

fn unknown(m: &PatchModule) -> ClashMod {
    let plain = crate::winpath::strip_verbatim(&m.path);
    let path = plain.replace('\\', "/");
    let lead = if path.starts_with("//") { "//" } else if path.starts_with('/') { "/" } else { "" };
    let p = parts(&path);
    let name = if p.len() > 1 { format!("{} ({lead}{})", m.file, p[..p.len() - 1].join("/")) } else { m.file.clone() };
    ClashMod { kind: None, id: None, name, modules: vec![m.file.clone()],
        module_path: (!path.is_empty()).then(|| format!("{lead}{}", p.join("/"))), on: None, version: None, engine_managed: false }
}

fn add_module(modules: &mut Vec<String>, name: &str) {
    if modules.len() < MAX_DLLS && !modules.iter().any(|m| m.eq_ignore_ascii_case(name)) {
        modules.push(name.to_string());
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// a Greeneye mod's own mod.json (#343)

/// What Kiln takes from a Greeneye mod's own `mod.json` to name its DLLs: only what Greeneye Loader reads the same way.
#[derive(Debug, Clone, PartialEq, Eq)]
struct GreeneyeManifest {
    /// The top-level `id`, which Greeneye's flat key search finds first too.
    id: String,
    /// The DLL Greeneye loads (`dll`, else `<id>.dll`): a bare `*.dll` file name in the mod's folder.
    dll: String,
    /// Trimmed, at most [`MAX_LABEL`] characters, no control characters.
    name: Option<String>,
    version: Option<String>,
    /// `"kilnSharedFunctions": "engine"` at the top level.
    shared: bool,
}

impl GreeneyeManifest {
    /// What `file` is of this mod's DLL: the DLL itself in the mod's folder (`Some(None)`), or a shadow copy in its
    /// `.hot/` (`in_hot`) made by process `pid` (`Some(Some(pid))`). None for anything else: a helper DLL, another
    /// stem, a malformed generation.
    fn dll_form(&self, file: &str, in_hot: bool) -> Option<Option<u64>> {
        if !in_hot {
            return self.dll.eq_ignore_ascii_case(file).then_some(None);
        }
        let (stem, pid, _) = hot_name(file)?;
        // `dll` ends in ".dll" (checked when read): its stem is what hot.cpp names the copy by
        self.dll[..self.dll.len() - 4].eq_ignore_ascii_case(stem).then_some(Some(pid))
    }
}

/// Greeneye's name for a shadow copy (hot.cpp `Load`): `<stem>.<pid>.<generation>.dll`, both numbers as
/// `std::to_wstring` writes a Windows process id and a generation counted from 1 (decimal, no sign, no leading zero,
/// 32 bit). None for any other name.
fn hot_name(file: &str) -> Option<(&str, u64, u32)> {
    let cut = file.len().checked_sub(4)?;
    let rest = file.get(cut..).filter(|x| x.eq_ignore_ascii_case(".dll")).map(|_| &file[..cut])?;
    let (rest, generation) = rest.rsplit_once('.')?;
    let (stem, pid) = rest.rsplit_once('.')?;
    let decimal = |s: &str| !s.is_empty() && !s.starts_with('0') && s.bytes().all(|b| b.is_ascii_digit());
    if stem.is_empty() || !decimal(pid) || !decimal(generation) {
        return None;
    }
    Some((stem, u64::from(pid.parse::<u32>().ok()?), generation.parse::<u32>().ok()?))
}

/// A bare DLL file name in a mod's own folder (no folder part, no Windows path syntax).
fn is_dll_file_name(s: &str) -> bool {
    s.len() > 4 && s.len() <= MAX_LABEL && !s.contains(['/', '\\']) && game_relative(s)
        && s.get(s.len() - 4..).is_some_and(|x| x.eq_ignore_ascii_case(".dll"))
}

/// Greeneye Loader's read of a string field (native/plugins/greeneye/src/greeneye_json.h `FindKey` + `JsonString`):
/// the first `"key"` anywhere in the file (in a comment or a nested object too), the first ':' after it, blanks, then a
/// quoted string up to the next '"' or NUL, `\x` read as `x`. None where Greeneye takes its fallback instead.
fn greeneye_flat(bytes: &[u8], key: &str) -> Option<Vec<u8>> {
    let quoted = format!("\"{key}\"");
    let at = bytes.windows(quoted.len()).position(|w| w == quoted.as_bytes())? + quoted.len();
    let mut i = at + bytes[at..].iter().position(|&b| b == b':')? + 1;
    while matches!(bytes.get(i), Some(b' ' | b'\t' | b'\r' | b'\n')) {
        i += 1;
    }
    if bytes.get(i) != Some(&b'"') {
        return None;
    }
    i += 1;
    let mut out = Vec::new();
    while let Some(&c) = bytes.get(i).filter(|&&c| c != b'"' && c != 0) {
        if c == b'\\' && bytes.get(i + 1).is_some_and(|&n| n != 0) {
            i += 1;
        }
        out.push(bytes[i]);
        i += 1;
    }
    Some(out)
}

/// The author's `mod.json` at the top of `folder` (not Kiln's: [`crate::updates::coordinator::authored_manifest`],
/// at most 64 KiB, no linked folder or file), when Greeneye Loader reads the same `id` and `dll` from it. Its id is
/// otherwise uncertain: whatever the file says then, nothing is left to the engine.
fn read_greeneye_manifest(folder: &Path) -> Option<GreeneyeManifest> {
    let (bytes, root) = crate::updates::coordinator::authored_manifest(folder, GREENEYE_MANIFEST, MAX_MANIFEST_BYTES)?;
    let id = root.get("id")?.as_str()?.to_string();
    if greeneye_flat(&bytes, "id")? != id.as_bytes() {
        return None;
    }
    let default = format!("{id}.dll");
    let dll = root.get("dll").and_then(crate::jsonc::Node::as_str).map(str::to_string).unwrap_or_else(|| default.clone());
    if greeneye_flat(&bytes, "dll").unwrap_or_else(|| default.into_bytes()) != dll.as_bytes() || !is_dll_file_name(&dll) {
        return None;
    }
    let text = |key: &str| root.get(key).and_then(crate::jsonc::Node::as_str).map(str::trim)
        .filter(|s| !s.is_empty() && s.chars().count() <= MAX_LABEL && !s.chars().any(char::is_control)).map(str::to_string);
    let opt_in: Vec<_> = root.members().iter().filter(|m| m.key == SHARED_FUNCTIONS_KEY).collect();
    let shared = !opt_in.is_empty() && opt_in.iter().all(|m| m.value.as_str() == Some(SHARED_FUNCTIONS_ENGINE));
    Some(GreeneyeManifest { id, dll, name: text("name"), version: text("version"), shared })
}

/// What the launcher knows to name patches by: the game folder (markers), the Library and the profile.
pub struct Attribution<'a> {
    pub dirs: Option<&'a DataDirs>,
    pub game: &'a Path,
    pub library: &'a [LibraryEntry],
    pub profile: &'a Profile,
    /// The process of the start the patches are from (hooks.json `pid`): a Greeneye shadow copy another process made
    /// is not certainly this start's mod (#343).
    pub pid: Option<u64>,
}

/// A patch's owner: a mod, Kiln's own (`None` from [`Attribution::owner`]), or a DLL.
impl Attribution<'_> {
    fn known(&self, kind: ModKind, id: &str, module: Option<&str>) -> Option<ClashMod> {
        // Kiln mods and plugins chain through Kiln's hooks and registries: out of scope (owner 2026-12-02)
        if matches!(kind, ModKind::Kiln | ModKind::Plugin) {
            return None;
        }
        let entry = self.profile.mods.list(kind).iter().find(|m| m.id.eq_ignore_ascii_case(id));
        let lib = self.library.iter().find(|e| e.kind == kind && e.id.eq_ignore_ascii_case(id));
        let id = entry.map(|m| m.id.clone()).or_else(|| lib.map(|e| e.id.clone())).unwrap_or_else(|| id.to_string());
        let mut modules: Vec<String> = module.map(str::to_string).into_iter().collect();
        let mut version = entry.map(|m| m.version.clone());
        if let Some(l) = lib {
            let v = entry.and_then(|m| l.versions.iter().find(|v| v.version == m.version && v.hash == m.hash)).or(l.versions.first());
            if let Some(v) = v {
                if version.is_none() {
                    version = Some(v.version.clone());
                }
                let folder = self.dirs.and_then(|d| confined(&d.library(), &v.folder));
                for d in folder.as_deref().map(dlls_in).unwrap_or_default() {
                    if modules.len() < MAX_DLLS && !modules.iter().any(|m| m.eq_ignore_ascii_case(&d)) {
                        modules.push(d);
                    }
                }
            }
        }
        let name = lib.map(|l| l.name.trim()).filter(|n| !n.is_empty()).map(str::to_string).unwrap_or_else(|| id.clone());
        Some(ClashMod { kind: Some(kind), id: Some(id), name, modules, module_path: None, on: entry.map(|m| m.enabled), version, engine_managed: false })
    }

    /// The Greeneye `mod.json` in `folder` ([`read_greeneye_manifest`]), when the folder and the file are inside the
    /// game or the Library, also once links are followed. Parsed again only when the file changed: the Mods page polls.
    fn greeneye_manifest(&self, folder: &Path) -> Option<Arc<GreeneyeManifest>> {
        static PARSED: std::sync::LazyLock<crate::filecache::Memo<Option<Arc<GreeneyeManifest>>>> =
            std::sync::LazyLock::new(|| crate::filecache::Memo::new(MAX_OWNERS));
        let file = folder.join(GREENEYE_MANIFEST);
        let inside = |root: &Path| confined(root, folder).is_some() && confined(root, &file).is_some();
        if !inside(self.game) && !self.dirs.is_some_and(|d| inside(&d.library())) {
            return None;
        }
        // checked on every call (a link can appear while the file it names stays the same); again in the parse
        let (dir, meta) = (std::fs::symlink_metadata(folder).ok()?, std::fs::symlink_metadata(&file).ok()?);
        if !dir.is_dir() || dir.file_type().is_symlink() || crate::hash::is_reparse_point(&dir)
            || !meta.is_file() || meta.file_type().is_symlink() || crate::hash::is_reparse_point(&meta) || meta.len() > MAX_MANIFEST_BYTES {
            return None;
        }
        PARSED.get(&file, |_| Ok::<_, ()>(read_greeneye_manifest(folder).map(Arc::new))).ok().flatten()
    }

    /// The DLL itself, or a shadow copy this start's process made of it.
    fn this_start(&self, form: Option<Option<u64>>) -> bool {
        match form {
            Some(None) => true,
            Some(Some(pid)) => self.pid == Some(pid),
            None => false,
        }
    }

    /// A mod Kiln is certain of (its copy's marker, its Library or Copy-mode path). For a Greeneye mod, its own
    /// `mod.json` in `root` (the mod's folder, when the module is a DLL there or a shadow copy in its `.hot/`) adds the
    /// DLL a shadow copy is of, for compat rules' `module` globs, and whether this module leaves same-function pairs to
    /// Greeneye: only the DLL the manifest names, or a copy this start made of it, never a helper DLL (#343).
    fn certain(&self, kind: ModKind, id: &str, m: &PatchModule, root: Option<&Path>, in_hot: bool) -> Option<ClashMod> {
        let mut o = self.known(kind, id, Some(&m.file))?;
        if kind != ModKind::Greeneye {
            return Some(o);
        }
        let Some(g) = root.and_then(|r| self.greeneye_manifest(r)) else { return Some(o) };
        let form = g.dll_form(&m.file, in_hot);
        if form.is_some() {
            add_module(&mut o.modules, &g.dll);
        }
        o.engine_managed = g.shared && self.this_start(form);
        Some(o)
    }

    /// A player's own folder in `greeneye/` (no marker: Greeneye Loader's own layout, a mod author's build) by its own
    /// `mod.json` (#343): when that names this folder and this module is its DLL or a shadow copy this start made of it.
    /// A mod the profile lists is that mod; else the manifest's name and version. None otherwise: the folder-name guess
    /// and the DLL's own name follow, and a shadow copy of another process stays a DLL Kiln knows no mod for.
    fn greeneye_own(&self, m: &PatchModule, p: &[&str], in_hot: bool) -> Option<ClashMod> {
        if p.len() != 3 + usize::from(in_hot) || !p[0].eq_ignore_ascii_case(crate::engine_mods::GREENEYE_MODS) {
            return None;
        }
        let g = self.greeneye_manifest(&self.game.join(p[0]).join(p[1]))?;
        // Greeneye Loader matches a mod by its id case-insensitively, as Windows does folder names
        if !g.id.eq_ignore_ascii_case(p[1]) || !crate::manifest::is_mod_id(&g.id.to_ascii_lowercase())
            || !self.this_start(g.dll_form(&m.file, in_hot)) {
            return None;
        }
        let mut o = match self.profile.mods.greeneye.iter().find(|e| e.id.eq_ignore_ascii_case(&g.id)) {
            Some(e) => self.known(ModKind::Greeneye, &e.id, Some(&g.dll))?,
            None => ClashMod { kind: Some(ModKind::Greeneye), id: Some(g.id.clone()), name: g.name.clone().unwrap_or_else(|| g.id.clone()),
                modules: vec![g.dll.clone()], module_path: None, on: None, version: g.version.clone(), engine_managed: false },
        };
        add_module(&mut o.modules, &m.file);
        o.engine_managed = g.shared;
        Some(o)
    }

    /// The mod a row's module belongs to; None when it is Kiln's own.
    pub fn owner(&self, m: &PatchModule) -> Option<ClashMod> {
        let relative;
        let m = if let Some(path) = below(self.game, &m.path) {
            relative = PatchModule { path, ..m.clone() };
            &relative
        } else { m };
        if is_kiln_own(m) {
            return None;
        }
        let p = parts(&m.path);
        // a Greeneye shadow copy, `<mod folder>/.hot/<stem>.<pid>.<n>.dll`: the mod's folder is one up
        let in_hot = p.len() >= 2 && p[p.len() - 2].eq_ignore_ascii_case(HOT_DIR);
        let hot = usize::from(in_hot);
        if game_relative(&m.path) && p.len() >= 6 && p[0].eq_ignore_ascii_case("kiln") && p[1].eq_ignore_ascii_case("profiles") {
            // A manual chain can still name a different profile's copy. It has no switch in this profile.
            if !p[2].eq_ignore_ascii_case(&self.profile.id) { return Some(unknown(m)); }
            if let Some((k, id)) = kind_id_of_path(&m.path) {
                // the mod's folder: kiln/profiles/<pid>/<kind>/<id>/
                let root = (p.len() == 6 + hot).then(|| p[..5].iter().fold(self.game.to_path_buf(), |f, s| f.join(s)));
                return self.certain(k, &id, m, root.as_deref(), in_hot);
            }
        }
        if let Some((library, path)) = self.dirs.map(DataDirs::library).and_then(|l| below(&l, &m.path).map(|p| (l, p))) {
            if let Some((k, id)) = kind_id_of_path(&format!("library/{path}")) {
                // the version's folder: library/<kind>/<id>/<version>/
                let q = parts(&path);
                let root = (q.len() == 4 + hot).then(|| q[..3].iter().fold(library.clone(), |f, s| f.join(s)));
                return self.certain(k, &id, m, root.as_deref(), in_hot);
            }
        }
        if game_relative(&m.path) && p.len() >= 2 {
            // Kiln's copy in the game folder says whose it is (engine_mods::place's marker), in the DLL's folder or one up
            let mut folder: PathBuf = self.game.to_path_buf();
            for s in &p[..p.len() - 1] {
                folder.push(s);
            }
            for (up, dir) in [(false, Some(folder.as_path())), (true, (p.len() >= 3).then(|| folder.parent()).flatten())] {
                let Some(dir) = dir else { continue };
                let file = dir.join(crate::engine_mods::MARKER);
                let file = confined(self.game, &file).or_else(|| self.dirs.and_then(|d| confined(&d.library(), &file)));
                let mk = file.filter(|p| p.is_file()).and_then(|p| compat::read_capped(&p, 64 << 10).ok())
                    .and_then(|b| serde_json::from_slice::<crate::engine_mods::Marker>(&b).ok());
                if let Some(mk) = mk.filter(|m| m.format == 1 && crate::manifest::is_mod_id(&m.id)) {
                    // the marker's folder is the mod's: a DLL there, or a shadow copy in its .hot/
                    return self.certain(mk.kind, &mk.id, m, (up == in_hot).then_some(dir), in_hot);
                }
            }
            if let Some(o) = self.greeneye_own(m, &p, in_hot) {
                return Some(o);
            }
            // the player's own folder of a mod the profile has: `mods/<id>/x.dll`, `greeneye/<id>/x.dll`, an EML or XHL
            // mod's original folder name
            let folder_name = p[p.len() - 2];
            let mut hits: Vec<(ModKind, String)> = Vec::new();
            for k in ModKind::ALL.into_iter().filter(|k| !matches!(k, ModKind::Kiln | ModKind::Plugin)) {
                for e in self.profile.mods.list(k) {
                    let named = e.id.eq_ignore_ascii_case(folder_name)
                        || self.dirs.and_then(|d| crate::engine_mods::game_folder_of(d, k, e)).is_some_and(|f| f.eq_ignore_ascii_case(folder_name));
                    if named && !hits.iter().any(|(hk, hid)| *hk == k && hid == &e.id) {
                        hits.push((k, e.id.clone()));
                    }
                }
            }
            if let [(k, id)] = hits.as_slice() {
                return self.known(*k, id, Some(&m.file));
            }
        }
        // a Library native by its DLL's name (a [profile] chain entry, a path from an older core)
        let natives: Vec<&LibraryEntry> = self.library.iter()
            .filter(|e| e.kind == ModKind::Native && self.profile.mods.native.iter().any(|n| n.id == e.id))
            .filter(|e| e.versions.iter().any(|v| manifest_dlls(v.manifest.as_ref()).any(|d| compat::file_name(d).eq_ignore_ascii_case(&m.file))))
            .collect();
        if let [e] = natives.as_slice() {
            return self.known(ModKind::Native, &e.id, Some(&m.file));
        }
        Some(unknown(m))
    }

    /// The profile's mod of id `id` (any non-Kiln kind, on), for a registry file's mod that patched nothing.
    fn profile_mod(&self, id: &str) -> Option<ClashMod> {
        ModKind::ALL.into_iter()
            .filter(|k| !matches!(k, ModKind::Kiln | ModKind::Plugin))
            .find(|k| self.profile.mods.list(*k).iter().any(|m| m.enabled && m.id.eq_ignore_ascii_case(id)))
            .and_then(|k| self.known(k, id, None))
    }
}

fn manifest_dlls(m: Option<&serde_json::Value>) -> impl Iterator<Item = &str> {
    m.and_then(|m| m.get("dlls")).and_then(|d| d.as_array()).into_iter().flatten().filter_map(|d| d.as_str())
}

/// The DLLs in a Library version's folder and one level down (file names, at most [`MAX_DLLS`]).
fn dlls_in(folder: &Path) -> Vec<String> {
    let mut out = Vec::new();
    let visit = |dir: &Path, deep: bool, out: &mut Vec<String>| -> Vec<PathBuf> {
        let mut subs = Vec::new();
        let Ok(rd) = std::fs::read_dir(dir) else { return subs };
        for e in rd.flatten().take(512) {
            let Ok(ft) = e.file_type() else { continue };
            let name = e.file_name().to_string_lossy().into_owned();
            if ft.is_file() && name.to_ascii_lowercase().ends_with(".dll") && out.len() < MAX_DLLS {
                out.push(name);
            } else if ft.is_dir() && deep {
                subs.push(e.path());
            }
        }
        subs
    };
    for sub in visit(folder, true, &mut out) {
        visit(&sub, false, &mut out);
    }
    out.sort();
    out
}

// ---------------------------------------------------------------------------------------------------------------------
// the registry of mods that find game code by its bytes (sigdb/foreign/*.json)

#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
pub struct ForeignFile {
    #[serde(default)]
    pub format: u32,
    pub id: String,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub scans: Vec<ForeignScan>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
pub struct ForeignScan {
    pub name: String,
    #[serde(default)]
    pub sides: Vec<String>,
    /// `exact`, or `jump-tolerant` (another mod's jump in the first `head` bytes is followed).
    #[serde(default)]
    pub lookup: String,
    #[serde(default)]
    pub head: u64,
    #[serde(default)]
    pub pattern: String,
    #[serde(default)]
    pub feature: String,
    /// Every Kiln symbol on the scan's bytes (with what Kiln does there).
    #[serde(default)]
    pub kiln: BTreeMap<String, serde_json::Value>,
}

impl ForeignScan {
    /// Only constrained bytes are required by the scan; changed wildcard operands still match. Parsed once per scan,
    /// not once per patch, so even a long hostile signature cannot multiply the per-site work.
    fn required(&self) -> Vec<u64> {
        self.pattern.split_whitespace().take(4096).enumerate()
            .filter(|(_, token)| token.bytes().any(|b| b.is_ascii_hexdigit())).map(|(i, _)| i as u64).collect()
    }
}

fn touches(required: &[u64], at: u64, site: &Site) -> bool {
    if site.end <= at { return false; }
    let i = required.partition_point(|r| *r < site.rva.saturating_sub(at));
    required.get(i).is_some_and(|r| *r < site.end - at)
}

/// `<game>/kiln/sigdb/foreign/*.json` (format 1); a file that does not read is left out.
pub fn read_foreign(game: &Path) -> Option<Vec<ForeignFile>> {
    let dir = confined(game, &game.join(FOREIGN_DIR))?;
    let rd = std::fs::read_dir(&dir).ok()?;
    let mut names: Vec<PathBuf> = rd.take(512).flatten().map(|e| e.path()).filter(|p| p.extension().is_some_and(|x| x.eq_ignore_ascii_case("json"))).take(MAX_FOREIGN_FILES).collect();
    names.sort();
    Some(names.iter().take(MAX_FOREIGN_FILES)
        .filter_map(|p| confined(game, p)).filter(|p| p.is_file())
        .filter_map(|p| compat::read_capped(&p, MAX_FOREIGN_BYTES).ok())
        .filter_map(|b| serde_json::from_slice::<ForeignFile>(&b).ok())
        .filter(|f| f.format == 1 && !f.id.is_empty())
        .collect())
}

// ---------------------------------------------------------------------------------------------------------------------
// pairs

/// One patched range and its owner (an index into the owners).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Site {
    pub rva: u64,
    pub end: u64,
    pub symbol: Option<String>,
    /// A jump over the place (not a redirected call): what a jump-tolerant scan follows.
    pub jump: bool,
    pub owner: usize,
}

/// The function chunks of the game's exe, sorted ([`crate::pe::function_table`]).
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Functions(pub Vec<(u32, u32)>);

impl Functions {
    /// The chunk holding `rva`.
    pub fn at(&self, rva: u64) -> Option<(u64, u64)> {
        let i = self.0.partition_point(|(b, _)| *b as u64 <= rva).checked_sub(1)?;
        let (b, e) = self.0[i];
        (rva < e as u64).then_some((b as u64, e as u64))
    }
}

fn hex_rva(s: &str) -> Option<u64> {
    u64::from_str_radix(s.strip_prefix("0x").or_else(|| s.strip_prefix("0X"))?, 16).ok()
}

/// The rows' owners and their patched ranges. Owners are merged by mod (kind and id) or DLL; Kiln's own rows are left out.
pub fn sites(rows: &[CodePatchRow], owner_of: &dyn Fn(&PatchModule) -> Option<ClashMod>) -> (Vec<ClashMod>, Vec<Site>) {
    let mut owners: Vec<ClashMod> = Vec::new();
    let mut by_module: HashMap<(String, String), Option<usize>> = HashMap::new();
    let mut out = Vec::new();
    for r in rows.iter().take(compat::MAX_PATCH_ROWS) {
        let (Some(m), Some(rva)) = (patch_module(&r.by), hex_rva(&r.rva)) else { continue };
        // A PE RVA is 32 bit; reject wrapping or out-of-image-address-space ranges before addition.
        let Some(end) = rva.checked_add(r.size).filter(|e| *e <= u32::MAX as u64 + 1) else { continue };
        if r.size == 0 || r.size > 1 << 20 {
            continue;
        }
        let at = *by_module.entry((m.file.to_ascii_lowercase(), m.path.to_ascii_lowercase())).or_insert_with(|| {
            let mut o = owner_of(&m)?;
            o.modules.truncate(MAX_DLLS);
            let key = o.key();
            if let Some(i) = owners.iter().position(|x| x.key() == key) {
                // one module Kiln is not certain of (a helper DLL, another process's shadow copy) never borrows the
                // certainty of the mod's other modules (#343)
                owners[i].engine_managed &= o.engine_managed;
                for f in o.modules.into_iter().take(MAX_DLLS) {
                    if owners[i].modules.len() < MAX_DLLS && !owners[i].modules.iter().any(|x| x.eq_ignore_ascii_case(&f)) {
                        owners[i].modules.push(f);
                    }
                }
                return Some(i);
            }
            (owners.len() < MAX_OWNERS).then(|| {
                owners.push(o);
                owners.len() - 1
            })
        });
        if let Some(owner) = at {
            out.push(Site { rva, end, symbol: r.symbol.as_ref().filter(|s| !s.is_empty() && s.len() <= MAX_LABEL).cloned(), jump: !m.call, owner });
        }
    }
    (owners, out)
}

/// One `when` matcher of a compat rule names this mod.
fn names(m: &Matcher, c: &ClashMod) -> bool {
    match m {
        Matcher::Module(g) => c.modules.iter().any(|f| compat::glob(g, f)),
        Matcher::Mod(s) => match (c.kind, &c.id) {
            (Some(k), Some(id)) => compat::canon_mod(s) == compat::canon_mod(&format!("{}:{id}", compat::kind_engine(k))),
            _ => false,
        },
        Matcher::Engine(_) | Matcher::Symbol(_) => false,
    }
}

/// The first rule whose `when` has one matcher for `a` and another for `b`.
pub fn curated_rule<'r>(rules: &'r [SourcedRule], a: &ClashMod, b: &ClashMod) -> Option<&'r str> {
    rules.iter().find(|r| {
        let w = &r.rule.when;
        // Do not hide a warning behind a rule whose remaining conditions might not hold.
        w.iter().all(|m| names(m, a) || names(m, b)) && (0..w.len()).any(|i| names(&w[i], a) && (0..w.len()).any(|j| j != i && names(&w[j], b)))
    }).map(|r| r.rule.id.as_str())
}

/// What [`clashes`] works on besides the sites.
pub struct Inputs<'a> {
    pub owners: Vec<ClashMod>,
    pub sites: Vec<Site>,
    /// None: the function test is off.
    pub functions: Option<&'a Functions>,
    /// The build record's symbols (name -> RVA) of the exe that start ran; None: `needs` only by a row's own symbol.
    pub symbols: Option<&'a HashMap<String, u64>>,
    pub foreign: &'a [ForeignFile],
    /// "client" or "server": the registry's scans of the other side are left out.
    pub side: &'a str,
    pub rules: &'a [SourcedRule],
    /// The owner of a registry file's mod that patched nothing (by the file's id): the profile's mod of that id.
    pub reader: &'a dyn Fn(&str) -> Option<ClashMod>,
}

fn add_place(have: &mut Vec<ClashPlace>, p: ClashPlace) {
    if have.contains(&p) { return; }
    have.push(p);
    have.sort_by(|p, q| p.how.cmp(&q.how).then_with(|| hex_rva(&p.rva).cmp(&hex_rva(&q.rva))));
    have.truncate(MAX_PLACES);
}

/// What [`clashes`] found.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Pairs {
    /// The warnings, worst first, at most [`MAX_CLASHES`].
    pub clashes: Vec<ForeignClash>,
    /// The pairs a compat rule names.
    pub curated: Vec<CuratedPair>,
    /// The pairs left to their engine (#343), worst first, at most [`MAX_CLASHES`] of their own, so they never take a
    /// warning's place.
    pub engine_managed: Vec<ForeignClash>,
}

/// Every pair of owners that met, worst first; the pairs a compat rule names and the pairs left to their engine apart.
pub fn clashes(mut inp: Inputs<'_>) -> Pairs {
    // (owner a, owner b) -> places; a < b except for `needs` (a patched, b reads)
    let mut met: BTreeMap<(usize, usize), Vec<ClashPlace>> = BTreeMap::new();
    let place = |how, rva: u64, symbol: Option<String>| ClashPlace { how, rva: format!("{rva:#x}"), symbol, scan: None, feature: None };
    let pair = |x: usize, y: usize| if x < y { (x, y) } else { (y, x) };

    let mut by_rva: Vec<&Site> = inp.sites.iter().collect();
    by_rva.sort_by_key(|s| (s.rva, s.end));
    for (i, s) in by_rva.iter().enumerate() {
        for t in by_rva[i + 1..].iter().take_while(|t| t.rva < s.end) {
            if s.owner != t.owner {
                add_place(met.entry(pair(s.owner, t.owner)).or_default(), place(ClashHow::Bytes, t.rva, s.symbol.clone().or_else(|| t.symbol.clone())));
            }
        }
    }
    if let Some(f) = inp.functions {
        let mut by_fn: BTreeMap<(u64, u64), Vec<&Site>> = BTreeMap::new();
        for s in &inp.sites {
            if let Some(b) = f.at(s.rva) {
                by_fn.entry(b).or_default().push(s);
            }
        }
        for ((begin, _), group) in by_fn {
            if group.iter().all(|s| s.owner == group[0].owner) {
                continue;
            }
            let symbol = group.iter().find(|s| s.rva == begin).and_then(|s| s.symbol.clone())
                .or_else(|| inp.symbols.and_then(|m| m.iter().filter(|(_, r)| **r == begin).map(|(n, _)| n.clone()).min()));
            for (i, s) in group.iter().enumerate() {
                for t in &group[i + 1..] {
                    if s.owner != t.owner {
                        let places = met.entry(pair(s.owner, t.owner)).or_default();
                        if !places.iter().any(|p| p.how == ClashHow::Function && p.rva == format!("{begin:#x}")) {
                            add_place(places, place(ClashHow::Function, begin, symbol.clone()));
                        }
                    }
                }
            }
        }
    }
    let mut scan_symbols_left = MAX_SCAN_SYMBOLS;
    for file in inp.foreign.iter().take(MAX_FOREIGN_FILES) {
        let reader = match inp.owners.iter().position(|o| o.id.as_deref().is_some_and(|id| id.eq_ignore_ascii_case(&file.id))) {
            Some(i) => i,
            None => match (inp.reader)(&file.id) {
                Some(o) if inp.owners.len() < MAX_OWNERS => {
                    inp.owners.push(o);
                    inp.owners.len() - 1
                }
                _ => continue,
            },
        };
        for scan in file.scans.iter().take(128).filter(|s| s.sides.is_empty() || s.sides.iter().any(|x| x == inp.side)) {
            if scan_symbols_left == 0 { break; }
            let tolerant = scan.lookup == "jump-tolerant";
            let required = scan.required();
            for symbol in scan.kiln.keys().filter(|s| s.len() <= MAX_LABEL).take(32) {
                if scan_symbols_left == 0 { break; }
                scan_symbols_left -= 1;
                let at = inp.symbols.and_then(|m| m.get(symbol)).copied();
                for s in inp.sites.iter().filter(|s| s.owner != reader) {
                    let start = at.or_else(|| (s.symbol.as_deref() == Some(symbol.as_str())).then_some(s.rva));
                    let on = start.is_some_and(|a| touches(&required, a, s));
                    // a jump at the start that the scan follows (its first `head` bytes)
                    let followed = tolerant && s.jump && (s.symbol.as_deref() == Some(symbol.as_str()) || at == Some(s.rva)) && s.end - s.rva <= scan.head;
                    if on && !followed {
                        let places = met.entry((s.owner, reader)).or_default();
                        if !places.iter().any(|p| p.how == ClashHow::Needs && p.scan.as_deref() == Some(scan.name.as_str())) {
                            add_place(places, ClashPlace { how: ClashHow::Needs, rva: format!("{:#x}", at.unwrap_or(s.rva)), symbol: Some(symbol.clone()),
                                scan: Some(scan.name.chars().take(MAX_LABEL).collect()), feature: Some(scan.feature.chars().take(MAX_LABEL).collect::<String>()).filter(|f| !f.trim().is_empty()) });
                        }
                    }
                }
            }
        }
    }

    // one warning per pair of mods, whichever way round
    let mut merged: BTreeMap<(usize, usize), ((usize, usize), Vec<ClashPlace>)> = BTreeMap::new();
    for ((x, y), places) in met {
        let (orientation, have) = merged.entry(pair(x, y)).or_insert_with(|| ((x, y), Vec::new()));
        if places.iter().any(|p| p.how == ClashHow::Needs) && !have.iter().any(|p| p.how == ClashHow::Needs) {
            *orientation = (x, y);
        }
        for p in places {
            // A needs place describes b's feature. Opposite-direction needs cannot share that sentence's a/b:
            // keep one direction per pair rather than naming the other mod's feature as b's.
            if p.how != ClashHow::Needs || *orientation == (x, y) { add_place(have, p); }
        }
    }
    let mut out = Pairs::default();
    for (_, ((x, y), mut places)) in merged {
        let (a, b) = (&inp.owners[x], &inp.owners[y]);
        // switched off in the profile since that start: that is the fix
        if a.on == Some(false) || b.on == Some(false) {
            continue;
        }
        let mut keys = [a.key(), b.key()];
        keys.sort();
        let key = keys.join("|");
        if let Some(rule) = curated_rule(inp.rules, a, b) {
            out.curated.push(CuratedPair { rule: rule.to_string(), key });
            continue;
        }
        places.sort_by(|p, q| p.how.cmp(&q.how).then_with(|| hex_rva(&p.rva).cmp(&hex_rva(&q.rva))));
        places.dedup();
        places.truncate(MAX_PLACES);
        // Left to their engine (#343) only when the worst place is a shared function (so every place is: no byte in
        // common, no startup scan hit), both mods are of one engine, and both are certain and opted in.
        let left = places[0].how == ClashHow::Function && a.kind.is_some() && a.kind == b.kind && a.engine_managed && b.engine_managed;
        let c = ForeignClash { key, a: a.clone(), b: b.clone(), how: places[0].how, places };
        if left { out.engine_managed.push(c) } else { out.clashes.push(c) }
    }
    for list in [&mut out.clashes, &mut out.engine_managed] {
        list.sort_by(|p, q| p.how.cmp(&q.how).then_with(|| p.key.cmp(&q.key)));
        list.truncate(MAX_CLASHES);
    }
    out
}

// ---------------------------------------------------------------------------------------------------------------------
// the launcher's view

#[derive(Debug, Default, Deserialize)]
struct BootExe {
    #[serde(default)]
    sha256: Option<String>,
}

#[derive(Debug, Default, Deserialize)]
struct BootProfile {
    id: Option<String>,
}

#[derive(Debug, Default, Deserialize)]
struct BootPaths {
    game: Option<String>,
}

#[derive(Debug, Default, Deserialize)]
struct Boot {
    pid: Option<u64>,
    exe: Option<BootExe>,
    profile: Option<BootProfile>,
    paths: Option<BootPaths>,
}

fn read_boot(game: &Path) -> Option<Boot> {
    let path = confined(game, &game.join(BOOT_JSON))?;
    if !path.is_file() { return None; }
    let b = compat::read_capped(&path, 4 << 20).ok()?;
    serde_json::from_slice(&b).ok()
}

/// Both files must positively identify the same start; an absent PID is not a match.
fn boot_sha(boot: &Boot, hooks: &HooksState) -> Option<String> {
    let pid = hooks.pid.filter(|p| *p > 0)?;
    if boot.pid != Some(pid) { return None; }
    let sha = boot.exe.as_ref()?.sha256.as_ref()?.to_ascii_lowercase();
    (sha.len() == 64 && sha.bytes().all(|c| c.is_ascii_hexdigit())).then_some(sha)
}

/// The build record's symbols: `<game>/kiln/sigdb/builds/<side>/<sha>.json` `symbols`.
fn build_symbols(game: &Path, side: &str, sha: &str) -> Option<Arc<HashMap<String, u64>>> {
    static PARSED: std::sync::LazyLock<crate::filecache::Memo<Arc<HashMap<String, u64>>>> =
        std::sync::LazyLock::new(|| crate::filecache::Memo::new(4));
    let p = confined(game, &game.join("kiln/sigdb/builds").join(side).join(format!("{sha}.json")))?;
    if !p.is_file() { return None; }
    PARSED.get(&p, |p| -> std::result::Result<_, ()> {
        let b = compat::read_capped(p, 16 << 20).map_err(|_| ())?;
        let v: serde_json::Value = serde_json::from_slice(&b).map_err(|_| ())?;
        let m = v.get("symbols").and_then(|s| s.as_object()).ok_or(())?;
        Ok(Arc::new(m.iter().filter(|(k, _)| k.len() <= MAX_LABEL).filter_map(|(k, v)| {
            let rva = hex_rva(v.as_str()?)?;
            (rva <= u32::MAX as u64).then(|| (k.clone(), rva))
        }).collect()))
    }).ok()
}

fn functions_of(exe: &Path) -> Option<Arc<Functions>> {
    static PARSED: std::sync::LazyLock<crate::filecache::Memo<Arc<Functions>>> = std::sync::LazyLock::new(|| crate::filecache::Memo::new(4));
    PARSED.get(exe, |p| crate::pe::function_table(p).map(|t| Arc::new(Functions(t)))).ok()
}

/// The pairs of the last start for `profile` in `install` (the active profile is the one that start ran).
pub fn view(dirs: &DataDirs, profile: &Profile, install: &GameInstall) -> Result<ForeignClashes> {
    let mut res = ForeignClashes::default();
    res.acknowledged = list_acknowledged(dirs, &profile.id).unwrap_or_default();
    let hook_path = install.path.join(compat::HOOKS_JSON);
    if std::fs::symlink_metadata(&hook_path).is_ok() && confined(&install.path, &hook_path).is_none_or(|p| !p.is_file()) {
        res.off.push("hooks.json is not a regular file inside this game folder".into());
        return Ok(res);
    }
    let hooks = match compat::read_hooks_shared(&install.path) {
        Ok(Some(h)) => h,
        Ok(None) => return Ok(res),
        Err(e) => {
            res.off.push(format!("hooks.json did not read: {}", e.message));
            return Ok(res);
        }
    };
    res.session = hooks.generated.clone();
    let rows = match &hooks.code_patches {
        None => {
            res.off.push("the last start's Kiln wrote no patch map (codePatches, since 0.2.0-dev.29.8)".into());
            return Ok(res);
        }
        Some(cp) if !cp.available => {
            res.off.push(format!("Kiln had no view of the game's code at the last start: {}", cp.reason.as_deref().unwrap_or("no reason given")));
            return Ok(res);
        }
        Some(cp) => &cp.rows,
    };
    let side = match install.kind {
        GameKind::Client => "client",
        GameKind::Server => "server",
    };
    // A selected/active profile may have changed since this game last ran. Never give that profile's switches
    // to a different start's mods, and never inspect an exe for a missing/mismatched boot PID.
    let boot = read_boot(&install.path);
    let sha = boot.as_ref().and_then(|b| boot_sha(b, &hooks));
    let scope_matches = boot.as_ref().is_some_and(|b| {
        b.profile.as_ref().and_then(|p| p.id.as_deref()) == Some(profile.id.as_str())
            && b.paths.as_ref().and_then(|p| p.game.as_deref()).is_some_and(|g| {
                let host = crate::winpath::z_to_unix(g).unwrap_or_else(|| PathBuf::from(g));
                crate::winpath::windows_same_folder(&install.path.to_string_lossy(), &host.to_string_lossy())
            })
    });
    if sha.is_none() || !scope_matches {
        res.off.push("snapshot: boot.json does not identify this start, game folder and profile".into());
        return Ok(res);
    }
    let library = crate::library::list(dirs, None).unwrap_or_default();
    let who = Attribution { dirs: Some(dirs), game: &install.path, library: &library, profile, pid: hooks.pid };
    let (owners, sites) = sites(rows, &|m| who.owner(m));

    let symbols = sha.as_deref().and_then(|s| build_symbols(&install.path, side, s));
    let exe = game_relative(&install.exe).then(|| install.path.join(&install.exe))
        .and_then(|p| confined(&install.path, &p))
        .filter(|p| std::fs::metadata(p).is_ok_and(|m| m.is_file() && m.len() <= 512 << 20));
    let functions = match (&sha, &exe) {
        (None, _) => {
            res.off.push("function: boot.json does not name the exe of the start hooks.json is from".into());
            None
        }
        (_, None) => {
            res.off.push("function: the exe is not a bounded regular file inside this game folder".into());
            None
        }
        (Some(s), Some(exe)) if crate::filecache::sha256(exe).ok().is_none_or(|now| !now.eq_ignore_ascii_case(s)) => {
            res.off.push("function: the game's exe changed since the last start".into());
            None
        }
        (Some(_), Some(exe)) => {
            let f = functions_of(exe);
            if f.as_ref().is_none_or(|f| f.0.is_empty()) {
                res.off.push("function: the game's exe has no function table Kiln can read".into());
            }
            f
        }
    };
    let foreign = read_foreign(&install.path).unwrap_or_else(|| {
        res.off.push(format!("needs: no {FOREIGN_DIR} in the game (installed with an older Kiln)"));
        Vec::new()
    });
    if symbols.is_none() && !foreign.is_empty() {
        res.off.push("needs: no build record of the exe that start ran; only patches on a listed symbol's first byte count".into());
    }
    let (rules, _) = compat::load_rules(&[
        (install.path.join(compat::SHIPPED_RULES), compat::RuleSource::Kiln),
        (dirs.profile(&profile.id).join("config").join(compat::RULES_FILE), compat::RuleSource::User),
    ]);
    let pairs = clashes(Inputs {
        owners, sites, functions: functions.as_deref(), symbols: symbols.as_deref(), foreign: &foreign, side, rules: &rules,
        reader: &|id| who.profile_mod(id),
    });
    res.clashes = pairs.clashes;
    res.curated = pairs.curated;
    res.engine_managed = pairs.engine_managed;
    if let Some(line) = engine_managed_note(res.session.as_deref(), &res.engine_managed) {
        crate::logs::launcher_note("clashes", &line);
    }
    Ok(res)
}

/// Pairs named in one log line, the line's length at most, and the lines remembered as said.
const NOTE_PAIRS: usize = 16;
const MAX_NOTE: usize = 4096;
const NOTES_SAID: usize = 16;

/// The launcher-log line for the pairs a start left to their engine (#343), once per start and set of pairs (the Mods
/// page polls, for each profile and game): "left to greeneye: Air Time + Town Portals (0x2dbe24); ...". None when
/// there is nothing new to say.
fn engine_managed_note(session: Option<&str>, pairs: &[ForeignClash]) -> Option<String> {
    static SAID: Mutex<std::collections::VecDeque<String>> = Mutex::new(std::collections::VecDeque::new());
    if pairs.is_empty() {
        return None;
    }
    let seen = format!("{}|{}", session.unwrap_or_default(), pairs.iter().map(|c| c.key.as_str()).collect::<Vec<_>>().join(","));
    {
        let mut said = SAID.lock().unwrap_or_else(|e| e.into_inner());
        if said.contains(&seen) {
            return None;
        }
        if said.len() >= NOTES_SAID {
            said.pop_front();
        }
        said.push_back(seen);
    }
    // names come from mods' own files: one line, no control characters
    let clean = |s: &str| s.chars().map(|c| if c.is_control() { ' ' } else { c }).take(MAX_LABEL).collect::<String>();
    let mut by_engine: BTreeMap<&str, Vec<String>> = BTreeMap::new();
    for c in pairs.iter().take(NOTE_PAIRS) {
        let places = c.places.iter().take(3).map(|p| clean(p.symbol.as_deref().unwrap_or(&p.rva))).collect::<Vec<_>>().join(", ");
        by_engine.entry(c.a.kind.map_or("?", ModKind::as_str)).or_default().push(format!("{} + {} ({places})", clean(&c.a.name), clean(&c.b.name)));
    }
    let mut line = by_engine.iter().map(|(e, l)| format!("left to {e}: {}", l.join("; "))).collect::<Vec<_>>().join(" | ");
    if pairs.len() > NOTE_PAIRS {
        line.push_str(&format!(" | and {} more", pairs.len() - NOTE_PAIRS));
    }
    if let Some(s) = session {
        line.push_str(&format!(" (start of {})", clean(s)));
    }
    Some(line.chars().take(MAX_NOTE).collect())
}

// ---------------------------------------------------------------------------------------------------------------------
// acknowledged pairs (per profile, version-pinned)

/// Per-profile memory of pairs the player marked OK: `<data>/profiles/<pid>/foreign-clashes-ok.json`.
pub const ACK_FILE: &str = "foreign-clashes-ok.json";
/// Maximum acknowledged pairs kept per profile (oldest dropped first).
pub const MAX_ACKNOWLEDGED: usize = 256;

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct AcknowledgedFile {
    format: u32,
    #[serde(default)]
    pairs: Vec<AcknowledgedClash>,
}

static ACK_LOCK: Mutex<()> = Mutex::new(());

fn ack_lock_across_processes(path: &Path) -> Option<crate::util::LockedFile> {
    let lock = path.with_extension("lock");
    if let Some(dir) = lock.parent() {
        let _ = std::fs::create_dir_all(dir);
    }
    let file = std::fs::OpenOptions::new().create(true).truncate(false).read(true).write(true).open(&lock).ok()?;
    file.lock().ok()?;
    Some(crate::util::LockedFile(file))
}

fn ack_path(dirs: &DataDirs, profile_id: &str) -> Result<PathBuf> {
    if !crate::profile::is_profile_id(profile_id) {
        return Err(Error::invalid("invalid profile id"));
    }
    Ok(dirs.profile(profile_id).join(ACK_FILE))
}

/// Maximum length of a normalized side identifier (`<kind>:<id>` or `dll:<path>`).
const MAX_SIDE_ID: usize = 512;

fn check_side(id: &str, version: &str) -> Result<(String, String)> {
    let id = id.trim();
    if id.is_empty() || id.len() > MAX_SIDE_ID || id.contains('|') || id.chars().any(char::is_control) {
        return Err(Error::invalid("invalid mod identifier"));
    }
    let version = version.trim();
    if version.len() > MAX_LABEL || version.chars().any(char::is_control) {
        return Err(Error::invalid("invalid mod version"));
    }
    Ok((id.to_ascii_lowercase(), version.to_string()))
}

impl AcknowledgedClash {
    /// Normalizes a pair order-independently so `(A, vA, B, vB)` and `(B, vB, A, vA)` produce the exact same record.
    pub fn new(a_id: &str, a_version: &str, b_id: &str, b_version: &str) -> Result<Self> {
        let a = check_side(a_id, a_version)?;
        let b = check_side(b_id, b_version)?;
        if a.0 == b.0 {
            return Err(Error::invalid("a clash pair must name two distinct mods"));
        }
        let ((a_id, a_version), (b_id, b_version)) = if a <= b { (a, b) } else { (b, a) };
        let key = format!("{a_id}|{b_id}");
        Ok(Self { key, a_id, a_version, b_id, b_version })
    }

    /// True when `clash` names the exact same pair at the exact same versions (order-independent).
    pub fn matches_clash(&self, clash: &ForeignClash) -> bool {
        let Ok(cur) = Self::new(
            &clash.a.key(),
            clash.a.version.as_deref().unwrap_or(""),
            &clash.b.key(),
            clash.b.version.as_deref().unwrap_or(""),
        ) else {
            return false;
        };
        self.key == cur.key
            && self.a_id == cur.a_id
            && self.a_version == cur.a_version
            && self.b_id == cur.b_id
            && self.b_version == cur.b_version
    }
}

/// True when `clash` matches an entry in `acked` for both mods' exact current versions.
pub fn is_acknowledged(clash: &ForeignClash, acked: &[AcknowledgedClash]) -> bool {
    acked.iter().any(|a| a.matches_clash(clash))
}

fn read_acked(path: &Path) -> Vec<AcknowledgedClash> {
    let Ok(Some(file)) = crate::util::read_json::<AcknowledgedFile>(path) else {
        return Vec::new();
    };
    if file.format > 1 {
        return Vec::new();
    }
    file.pairs.into_iter().filter_map(|p| AcknowledgedClash::new(&p.a_id, &p.a_version, &p.b_id, &p.b_version).ok()).collect()
}

fn write_acked(path: &Path, pairs: &[AcknowledgedClash]) -> Result<()> {
    if pairs.is_empty() {
        return match std::fs::remove_file(path) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(e) => Err(crate::util::io_at(path, "removing")(e)),
        };
    }
    let file = AcknowledgedFile { format: 1, pairs: pairs.to_vec() };
    let mut text = serde_json::to_string_pretty(&file)?;
    text.push('\n');
    crate::util::write_atomic_exclusive(path, text.as_bytes())
}

fn normalize_pair_key(key: &str) -> String {
    let trimmed = key.trim().to_ascii_lowercase();
    if let Some((a, b)) = trimmed.split_once('|') {
        let (a, b) = (a.trim(), b.trim());
        if !b.contains('|') {
            return if a <= b { format!("{a}|{b}") } else { format!("{b}|{a}") };
        }
    }
    trimmed
}

/// The pairs marked OK for `profile_id` (empty when the file is missing or unreadable).
pub fn list_acknowledged(dirs: &DataDirs, profile_id: &str) -> Result<Vec<AcknowledgedClash>> {
    let path = ack_path(dirs, profile_id)?;
    Ok(read_acked(&path))
}

/// Persists an order-independent acknowledged pair for `profile_id`, replacing any earlier entry for the same pair.
pub fn acknowledge_pair(
    dirs: &DataDirs,
    profile_id: &str,
    a_id: &str,
    a_version: &str,
    b_id: &str,
    b_version: &str,
) -> Result<Vec<AcknowledgedClash>> {
    let path = ack_path(dirs, profile_id)?;
    let entry = AcknowledgedClash::new(a_id, a_version, b_id, b_version)?;
    let _profile_guard = crate::profile::one_at_a_time();
    crate::profile::get(dirs, profile_id)?;
    let _one = ACK_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let _across = ack_lock_across_processes(&path);
    let mut pairs = read_acked(&path);
    pairs.retain(|p| p.key != entry.key);
    pairs.push(entry);
    if pairs.len() > MAX_ACKNOWLEDGED {
        let extra = pairs.len() - MAX_ACKNOWLEDGED;
        pairs.drain(..extra);
    }
    write_acked(&path, &pairs)?;
    Ok(pairs)
}

/// Removes one acknowledged pair (by normalized `key`) for `profile_id`.
pub fn unacknowledge_pair(dirs: &DataDirs, profile_id: &str, key: &str) -> Result<Vec<AcknowledgedClash>> {
    let path = ack_path(dirs, profile_id)?;
    let target = normalize_pair_key(key);
    let _profile_guard = crate::profile::one_at_a_time();
    crate::profile::get(dirs, profile_id)?;
    let _one = ACK_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    if !path.exists() {
        return Ok(Vec::new());
    }
    let _across = ack_lock_across_processes(&path);
    let mut pairs = read_acked(&path);
    pairs.retain(|p| p.key != target);
    write_acked(&path, &pairs)?;
    Ok(pairs)
}

/// Clears every acknowledged pair for `profile_id`.
pub fn clear_acknowledged(dirs: &DataDirs, profile_id: &str) -> Result<()> {
    let path = ack_path(dirs, profile_id)?;
    let _profile_guard = crate::profile::one_at_a_time();
    crate::profile::get(dirs, profile_id)?;
    let _one = ACK_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    if !path.exists() {
        return Ok(());
    }
    let _across = ack_lock_across_processes(&path);
    write_acked(&path, &[])
}

#[cfg(test)]
#[path = "foreign_overlap_tests.rs"]
mod tests;
