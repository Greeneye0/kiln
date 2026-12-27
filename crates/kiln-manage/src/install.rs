//! Install / upgrade / uninstall / rollback of a runtime bundle into a game folder (contracts.md, "Install").
//! Refuses while the game runs or Steam updates it. Stages in `kiln/.staging-*`, verifies, classifies the existing
//! `dinput8.dll` (pe::classify_proxy: Kiln -> replace; ShroudForge -> refuse unless `switch_from_shroudforge`, then
//! only its dinput8.dll goes to the backup; EMF -> backup only (Kiln hosts its mods); every other engine or unknown DLL -> `kiln/chain/<word>-dinput8.dll`
//! plus chain.ini [chain]; Ultimate ASI Loader -> `xinput9_1_0.dll` next to the game, the name it runs under), never
//! touches DLLs under other proxy names (dbghelp.dll, winmm.dll, powrprof.dll ... stay where they are and keep
//! working), backs up what it replaces to
//! `kiln/backups/install-<yyyymmddThhmmssZ>/`, puts `dinput8.dll` last, writes the receipt `kiln/.install.json`.
//! One install or uninstall at a time per game folder (`kiln/.install.lock`).

use crate::bundle::RuntimeManifest;
use crate::game::GameInstall;
use crate::manifest::RunSide;
use crate::paths::DataDirs;
use crate::pe::ProxyClass;
use crate::task::Progress;
use crate::{Error, Result};
use serde::{Deserialize, Serialize};
use std::path::Path;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstallReceipt {
    pub format: u32,
    pub install_id: String,
    pub installed: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub updated: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub installer: Option<String>,
    pub runtime: ReceiptRuntime,
    pub side: RunSide,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub platform: Option<crate::game::Platform>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub game: Option<ReceiptGame>,
    pub files: Vec<ReceiptFile>,
    #[serde(default)]
    pub replaced: Vec<ReplacedFile>,
    /// EMF's own content building (`[content] mode` in emf/emf_core.ini) as it was before an install first switched it
    /// off (emf_content.rs, 0.2.0-dev.32.24). Later installs keep this first record; Uninstall puts it back while the
    /// value is still Kiln's `off`. None: no setting was recorded (e.g. no emf/ folder, or an unsafe/failed edit).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub emf_content: Option<crate::emf_content::Prior>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReceiptRuntime {
    pub version: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sha256: Option<String>,
    #[serde(default)]
    pub components: Vec<String>,
    /// Default components the player turned off (an explicit choice): upgrades keep them off unless required.
    /// Other defaults, including new and newly default components, are added on upgrade. `None`: before this field
    /// (its plain list records no choice against anything, so nothing counts as turned off). Opt-outs of components
    /// a bundle no longer has are kept, so a rollback and a later update do not bring them back.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub deselected: Option<Vec<String>>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReceiptGame {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exe: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sha256: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub steam_build: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReceiptFile {
    pub path: String,
    pub sha256: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub component: Option<String>,
    #[serde(default)]
    pub config: bool,
}

/// `replaced[].class`
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ReplacedClass {
    Kiln,
    ShroudForge,
    Emf,
    Unknown,
    File,
}

/// `replaced[].action`
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ReplacedAction {
    Chained,
    BackedUp,
    Replaced,
    /// The path existed before the install with the bundle's exact bytes (e.g. a kiln/ folder deployed by
    /// deploy-server.sh or client.sh): left in place and kept by uninstall. No backup needed. Becomes `replaced` (with
    /// a backup of those bytes) when an upgrade changes the file.
    Adopted,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReplacedFile {
    pub path: String,
    pub sha256: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub class: Option<ReplacedClass>,
    pub action: ReplacedAction,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub chain_path: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub backup: Option<String>,
    /// The engine it belongs to (pe::ProxyKind), when it is one Kiln knows; `class` stays one of the five classes.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub engine: Option<ProxyKind>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstallOptions {
    /// None: the bundle's default components for this side; on an upgrade, the installed ones plus every default
    /// the player did not turn off (resolve_components). Some: the player's explicit choice; the bundle's defaults
    /// it leaves out are recorded as turned off (`runtime.deselected`).
    #[serde(default)]
    pub components: Option<Vec<String>>,
    /// Parts this install leaves out on purpose, recorded as turned off (`runtime.deselected`) like the defaults an
    /// explicit `components` leaves out ([`resolve_choice`]). With `components`: the offered parts the player unticked;
    /// GreenEye support counts as off only when named here (or turned off before), since a list naming `core` from
    /// before the part existed meant it. Without: the automatic choice less these and the parts that need them
    /// (`kilnctl --without greeneye`).
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub without: Vec<String>,
    /// (0.2.0-dev.32.37) Parts added to the automatic selection, as [`install_adding`] adds them: the player's parts
    /// stay, these come in with what they require and stop counting as turned off. The launcher sends the runtime parts
    /// a switched-on mod needs ([`crate::runtime_parts`]: the admin part for Kilnwarden on a game client).
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub add: Vec<String>,
    /// Confirmed Greeneye-only offer. Recheck the receipt and bundle under the install lock.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub greeneye: Option<GreeneyeIssue>,
    /// Move ShroudForge's dinput8.dll to the backup (never chained) instead of refusing. Its dbghelp.dll, winmm.dll
    /// and `shroudforge/` stay in place (Kiln's ShroudForge plugin drives the installed runtime).
    #[serde(default)]
    pub switch_from_shroudforge: bool,
    /// The receipt's `installer` (default `kiln-manage <VERSION>`); the launcher passes `kiln-launcher <version>`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub installer: Option<String>,
    /// The manifest of the runtime the caller checked just before (the launcher's paired one): an install of a file that
    /// holds another one by now changes nothing ([`crate::bundle::verify_checked`]). Never part of a request.
    #[serde(skip)]
    pub checked: Option<Box<crate::bundle::RuntimeManifest>>,
}

/// What an install did besides writing its receipt (not part of the receipt file).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstallReport {
    /// Kiln files changed by hand since the last install that this install replaced (game-relative paths). The
    /// changed copies are in `backup` and in `kiln/backups/install-<ts>/` of the game folder.
    #[serde(default)]
    pub changed_backed_up: Vec<String>,
    /// This install's backup folder in the launcher's data dir (`<data>/backups/install/<installId>/install-<ts>`),
    /// when it backed anything up.
    #[serde(default)]
    pub backup: Option<String>,
    #[serde(default)]
    pub restored_shroudforge: Vec<String>,
    #[serde(default)]
    pub warnings: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstallState {
    pub installed: bool,
    /// None when healthy or there is no installation to repair.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub greeneye: Option<GreeneyeIssue>,
    /// True only when a narrow GreenEye-only install/repair can safely run from the matching installed bundle.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub greeneye_can_apply: bool,
    pub receipt: Option<InstallReceipt>,
    /// What `dinput8.dll` is now.
    pub proxy: Option<ProxyClass>,
    /// Receipt files whose sha256 changed since the install (game-relative paths). Missing files count too.
    pub modified: Vec<String>,
    /// The receipt files of [`modified`](Self::modified) that are not in the game folder at all (game-relative paths,
    /// config files never): deleted by hand, or removed or quarantined by an antivirus. A reinstall of the installed
    /// bundle puts them back. Empty from older backends.
    #[serde(default)]
    pub missing_files: Vec<String>,
    /// (0.2.0-dev.33.17) True when `dinput8.dll` is in [`missing_files`](Self::missing_files) and ShroudForge's
    /// recycle bin (`shroudforge/recycle-bin/<entry>/manifest.json`, reason `"Removed legacy ShroudForge DLLs"`)
    /// shows ShroudForge's Updater moved Kiln's loader there. Runtime names ShroudForge's Updater instead of blaming
    /// an antivirus.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub dinput8_recycled_by_shroudforge: bool,
    /// A file the same bundle cannot safely restore yet, with the installer's reason.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub repair_blocked: Option<String>,
    /// A newer bundle in `<data>/runtime/` (its version).
    pub upgrade_available: Option<String>,
    /// Components of the installed bundle (when it is in `<data>/runtime/`) missing from the receipt that a
    /// reinstall adds: defaults not turned off and requirements of the resulting selection.
    #[serde(default)]
    pub missing_parts: Vec<String>,
    /// (dev.29) The game's Kiln came with a test build of the launcher and the launcher that asks ships an older one:
    /// after a switch back to the release, its next Play puts its own in ([`switch_back`]). Filled by the launcher
    /// (it knows the runtime it ships); [`status`] leaves it None.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub switch_back: Option<SwitchBack>,
    /// (0.2.0-dev.32.37) The Kiln version of `kiln/kiln-core.dll` as it is in the game now: its own marker
    /// ([`crate::pe::core_version`]), else, for a core from before the marker, the receipt's runtime version while the
    /// file is still the receipt's. None: no core, or one that cannot be told. Runtime shows it in the load chain beside
    /// the proxy's version (`proxy.version`): the last start's boot.json says only which core ran then.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub core_version: Option<String>,
    /// An install stopped in the game and could not put every file back, or the launcher closed while one ran
    /// ([`half_refusal`]): every start with Kiln is refused until an install goes through, so Runtime offers Repair
    /// even when every file the receipt lists is as it says.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub half_installed: bool,
}

/// kiln-core.dll, relative to the game.
pub const CORE: &str = "kiln/kiln-core.dll";

/// [`InstallState::core_version`]. The receipt's version is a bundle version (`0.2.0-dev.32.36+20261210.8d4bccf`):
/// its build metadata is left out, as the DLLs' markers have none.
pub fn core_version(game_dir: &Path, receipt: Option<&InstallReceipt>, modified: &[String]) -> Option<String> {
    let path = game_dir.join(CORE);
    if let Some(v) = crate::pe::core_version(&path) {
        return Some(v);
    }
    let r = receipt?;
    (path.is_file() && r.files.iter().any(|f| f.path == CORE) && !modified.iter().any(|m| m == CORE))
        .then(|| without_build(&r.runtime.version).to_owned())
}

/// A version without its `+build` metadata.
pub fn without_build(v: &str) -> &str {
    v.split_once('+').map_or(v, |(a, _)| a)
}

/// The proxy and the core in the game say different Kiln versions (both known; build metadata does not count): one of
/// them was not replaced, or was put back by hand. Runtime says so and offers Repair; a start would run a core with a
/// proxy of another build.
pub fn versions_differ(st: &InstallState) -> bool {
    match (st.proxy.as_ref().and_then(|p| p.version.as_deref()), st.core_version.as_deref()) {
        (Some(p), Some(c)) => without_build(p) != without_build(c),
        _ => false,
    }
}

/// (dev.29) Kiln from a test build in a game whose launcher went back to the release: `from` the game has, `to` the
/// launcher's own runtime (older), which its next Play installs. Install, receipts and refusals are those of any install.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SwitchBack {
    pub from: String,
    pub to: String,
}

/// The receipt's installer is a test build of the launcher: `kiln-launcher <version> beta <n>` (the launcher writes it
/// so since dev.29). Any other installer (a release launcher, kilnctl, `kiln-manage <v>`, none) is not.
pub fn installed_by_test_build(r: &InstallReceipt) -> bool {
    let Some(rest) = r.installer.as_deref().and_then(|i| i.strip_prefix("kiln-launcher ")) else { return false };
    let mut words = rest.split_whitespace();
    let _version = words.next();
    matches!((words.next(), words.next(), words.next()), (Some("beta"), Some(n), None) if !n.is_empty() && n.bytes().all(|c| c.is_ascii_digit()))
}

/// The switch back a launcher offers for a game: its Kiln came with a test build of the launcher
/// ([`installed_by_test_build`]), this launcher is not one, and the runtime it ships (`shipped`, a bundle in
/// `<data>/runtime/` for the game's side) is older than the game's. A newer shipped runtime is the ordinary update
/// ([`InstallState::upgrade_available`]); the same one is nothing to do; a test build of the launcher keeps whatever
/// the game has, as before (the player tests). Without a receipt (Kiln is not in the game, or the folder is not Kiln's)
/// there is nothing to switch back.
pub fn switch_back(receipt: Option<&InstallReceipt>, side: RunSide, shipped: Option<&str>, launcher_is_test_build: bool,
                   bundles: &[crate::bundle::RuntimeBundle]) -> Option<SwitchBack> {
    let r = receipt?;
    let shipped = shipped?;
    if launcher_is_test_build || !installed_by_test_build(r) || r.runtime.version == shipped {
        return None;
    }
    let to = bundles.iter().find(|b| b.version == shipped && b.sides.contains(&side))?;
    let older = match bundles.iter().find(|b| b.version == r.runtime.version) {
        Some(installed) => crate::bundle::compare(to, installed) == std::cmp::Ordering::Less,
        None => crate::bundle::compare_versions(&to.version, &r.runtime.version) == std::cmp::Ordering::Less,
    };
    older.then(|| SwitchBack { from: r.runtime.version.clone(), to: to.version.clone() })
}

use crate::bundle::RuntimeFile;
use crate::pe::ProxyKind;
use crate::util::{io_at, now_unix, rfc3339, ts_compact};
use crate::ErrorCode;
use std::collections::BTreeSet;
use std::path::PathBuf;

/// ShroudForge's proxy names. Only its dinput8.dll is ever moved (by "switch from ShroudForge"); the others are its
/// own loader and helper, and the same names belong to EML (dbghelp.dll) and Shroudtopia (winmm.dll) in other setups.
pub const SHROUDFORGE_DLLS: [&str; 3] = ["dbghelp.dll", "dinput8.dll", "winmm.dll"];
/// The name Ultimate ASI Loader is chained under (it refuses to run under names it does not know; the game loads
/// nothing by this name). EMF's installer does the same.
pub const ASI_LOADER_NAME: &str = "xinput9_1_0.dll";
pub const PROXY: &str = "dinput8.dll";
/// Matches native/proxy/dinput8.cpp's kMaxIni.
const MAX_CHAIN_BYTES: u64 = 256 * 1024;

pub fn read_receipt(game_dir: &Path) -> Result<Option<InstallReceipt>> {
    let r: Option<InstallReceipt> = crate::util::read_json(&game_dir.join(crate::paths::game::RECEIPT))?;
    if let Some(r) = &r
        && r.format > 1
    {
        return Err(Error::new(ErrorCode::Unsupported, format!("kiln/.install.json format {} (this Kiln reads format 1)", r.format)));
    }
    if let Some(r) = &r {
        for p in receipt_paths(r) { crate::bundle::safe_rel_path(p)?; }
    }
    Ok(r)
}

fn receipt_paths(r: &InstallReceipt) -> impl Iterator<Item = &str> {
    r.files.iter().map(|f| f.path.as_str()).chain(r.replaced.iter().flat_map(|f| {
        std::iter::once(f.path.as_str()).chain(f.chain_path.as_deref()).chain(f.backup.as_deref())
    }))
}

fn side_of(install: &GameInstall) -> RunSide {
    match install.kind {
        crate::game::GameKind::Server => RunSide::Server,
        crate::game::GameKind::Client => RunSide::Client,
    }
}

/// sha256 of a file, remembered while it is unchanged (crate::filecache: size, mtime, inode/ctime; across launcher
/// starts too): `status` re-hashes only files that changed since the last call.
fn cached_sha(p: &Path) -> Option<String> {
    crate::filecache::sha256(p).ok()
}

/// Receipt files whose content changed since the install (missing files count; config files never do). A file whose
/// size differs from the receipt's is changed without hashing; the others are hashed (cached by size and mtime).
pub fn modified_files(game_dir: &Path, receipt: &InstallReceipt) -> Vec<String> {
    receipt
        .files
        .iter()
        .filter(|f| !f.config)
        .filter(|f| {
            let p = game_dir.join(&f.path);
            match (std::fs::metadata(&p), f.size) {
                (Err(_), _) => true,
                (Ok(md), Some(size)) if md.len() != size => true,
                _ => cached_sha(&p).is_none_or(|h| h != f.sha256),
            }
        })
        .map(|f| f.path.clone())
        .collect()
}

enum ProxyOnDisk {
    Missing,
    Single(PathBuf, String),
    Collision(Vec<String>),
}

fn find_proxy_on_disk(game_dir: &Path) -> ProxyOnDisk {
    let mut variants = crate::mixed_inventory::find_proxy_variants(game_dir, PROXY);
    match variants.len() {
        0 => ProxyOnDisk::Missing,
        1 => {
            let path = variants.pop().expect("single");
            let name = path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_else(|| PROXY.into());
            ProxyOnDisk::Single(path, name)
        }
        _ => {
            let names = variants
                .into_iter()
                .map(|p| p.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default())
                .collect();
            ProxyOnDisk::Collision(names)
        }
    }
}

/// Of `modified` (from [`modified_files`]), the files that are not in `game_dir` at all, as opposed to there with other
/// bytes. Only "not found" counts: a file the system refuses to read (a lock, a permission) is there, so it stays a
/// changed file. A case-variant proxy (such as `DINPUT8.DLL` on Linux) counts as replaced, not missing.
pub fn missing_files(game_dir: &Path, modified: &[String]) -> Vec<String> {
    modified
        .iter()
        .filter(|p| {
            if p.eq_ignore_ascii_case(PROXY) {
                return matches!(find_proxy_on_disk(game_dir), ProxyOnDisk::Missing);
            }
            matches!(std::fs::metadata(game_dir.join(p)), Err(e) if e.kind() == std::io::ErrorKind::NotFound)
        })
        .cloned()
        .collect()
}

/// ShroudForge 1.8.5+ Updater's recycle-bin reason when `migration.legacy-shroudforge-dlls` removes root DLLs.
pub const SF_LEGACY_DLLS_REASON: &str = "Removed legacy ShroudForge DLLs";
/// ShroudForge Updater's recycle-bin reason when a system update removes obsolete managed paths (including `dinput8.dll`).
pub const SF_SYSTEM_UPDATE_REASON: &str = "System update";

/// The part of a ShroudForge recycle-bin `manifest.json` the hint reads (fork `modules/updater/recycle_bin.rs`
/// `EntryManifest`). Only `files` counts as proof: `restorePaths` lists every path the Updater asked for, also one it
/// did not find and so never moved.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SfRecycleManifest {
    #[serde(default)]
    reason: String,
    #[serde(default)]
    created_at: Option<u64>,
    #[serde(default)]
    files: Vec<SfRecycleFile>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SfRecycleFile {
    #[serde(default)]
    path: String,
    #[serde(default)]
    sha256: String,
}

fn find_dir_ci(parent: &Path, wanted: &str) -> Option<PathBuf> {
    let direct = parent.join(wanted);
    if std::fs::symlink_metadata(&direct).is_ok_and(|m| m.is_dir()) {
        return Some(direct);
    }
    let rd = std::fs::read_dir(parent).ok()?;
    for entry in rd.take(256).flatten() {
        if entry.file_name().to_string_lossy().eq_ignore_ascii_case(wanted) {
            let p = entry.path();
            if std::fs::symlink_metadata(&p).is_ok_and(|m| m.is_dir()) {
                return Some(p);
            }
        }
    }
    None
}

fn is_proxy_rel(path: &str) -> bool {
    path.replace('\\', "/").trim_start_matches("./").eq_ignore_ascii_case(PROXY)
}

/// True when `dinput8.dll` is in `missing_files` and ShroudForge's recycle bin (`<game>/shroudforge/recycle-bin/*/manifest.json`)
/// has a `"Removed legacy ShroudForge DLLs"` or `"System update"` entry that stored Kiln's own `dinput8.dll`: its SHA-256 equals the install
/// receipt's. No receipt hash or no stored hash means no proof, so no hint. An entry older than Kiln's last install or
/// Repair is left out, so it does not hide a later antivirus deletion. Bounded reads; symlinks are refused.
pub fn dinput8_recycled_by_shroudforge(
    game_dir: &Path,
    receipt: Option<&InstallReceipt>,
    missing_files: &[String],
) -> bool {
    if !missing_files.iter().any(|p| p.eq_ignore_ascii_case(PROXY)) {
        return false;
    }
    let Some(receipt_sha) = receipt
        .and_then(|r| r.files.iter().find(|f| f.path.eq_ignore_ascii_case(PROXY)))
        .map(|f| f.sha256.as_str())
        .filter(|s| !s.is_empty())
    else {
        return false;
    };
    let Some(sf_dir) = find_dir_ci(game_dir, "shroudforge") else { return false };
    let Some(recycle_dir) = find_dir_ci(&sf_dir, "recycle-bin") else { return false };

    let receipt_ts = receipt.and_then(|r| {
        r.updated
            .as_deref()
            .or(Some(r.installed.as_str()))
            .and_then(crate::util::parse_rfc3339)
    });

    let Ok(rd) = std::fs::read_dir(&recycle_dir) else { return false };
    for entry in rd.take(256).flatten() {
        let dir = entry.path();
        if !std::fs::symlink_metadata(&dir).is_ok_and(|m| m.is_dir()) {
            continue;
        }
        let manifest_path = dir.join("manifest.json");
        let Ok(meta) = std::fs::symlink_metadata(&manifest_path) else { continue };
        if !meta.is_file() || meta.len() > 256 * 1024 {
            continue;
        }
        let Ok(bytes) = std::fs::read(&manifest_path) else { continue };
        let Ok(manifest) = serde_json::from_slice::<SfRecycleManifest>(
            bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes),
        ) else {
            continue;
        };
        if !matches!(manifest.reason.as_str(), SF_LEGACY_DLLS_REASON | SF_SYSTEM_UPDATE_REASON) {
            continue;
        }
        if let (Some(created), Some(installed_at)) = (manifest.created_at, receipt_ts) {
            let Ok(created_i64) = i64::try_from(created) else { continue };
            if created_i64 < installed_at.saturating_sub(5) {
                continue;
            }
        }
        if manifest
            .files
            .iter()
            .any(|f| is_proxy_rel(&f.path) && !f.sha256.is_empty() && f.sha256.eq_ignore_ascii_case(receipt_sha))
        {
            return true;
        }
    }
    false
}

pub fn status(dirs: &DataDirs, install: &GameInstall) -> Result<InstallState> {
    let receipt = read_receipt(&install.path)?;
    let proxy_disk = find_proxy_on_disk(&install.path);
    let proxy = match &proxy_disk {
        ProxyOnDisk::Missing => crate::pe::classify_proxy(&install.path.join(PROXY)).ok(),
        ProxyOnDisk::Single(path, _) => crate::pe::classify_proxy(path).ok(),
        ProxyOnDisk::Collision(names) => {
            let classes: Vec<_> = names
                .iter()
                .filter_map(|n| crate::pe::classify_proxy(&install.path.join(n)).ok())
                .collect();
            classes
                .iter()
                .find(|c| c.kind != ProxyKind::Kiln)
                .or_else(|| classes.first())
                .cloned()
        }
    };
    let modified = receipt.as_ref().map(|r| modified_files(&install.path, r)).unwrap_or_default();
    let missing_files = missing_files(&install.path, &modified);
    let dinput8_recycled_by_shroudforge =
        dinput8_recycled_by_shroudforge(&install.path, receipt.as_ref(), &missing_files);
    let collision_block = match &proxy_disk {
        ProxyOnDisk::Collision(names) => Some(format!(
            "two files match one Windows proxy slot ({}); remove or move the extra copy before repairing",
            names.join(" and ")
        )),
        _ => None,
    };
    let repair_blocked = collision_block.or_else(|| {
        modified.iter().find_map(|rel| {
            let (path, actual_rel): (PathBuf, String) = if rel == PROXY {
                match &proxy_disk {
                    ProxyOnDisk::Single(p, name) => (p.clone(), name.clone()),
                    _ => (install.path.join(rel), rel.clone()),
                }
            } else {
                (install.path.join(rel), rel.clone())
            };
            let check = || -> Result<()> {
                refuse_symlinks(&install.path, &actual_rel)?;
                if !missing_files.contains(rel) {
                    if !path.is_file() { return Err(Error::new(ErrorCode::Refused, format!("{actual_rel} is not a regular file; move it away first"))); }
                    std::fs::File::open(&path).map_err(crate::blocked::io_at(&path, "reading", &actual_rel))?;
                    if rel == PROXY { proxy_chain_slot(&install.path, &crate::pe::classify_proxy(&path)?)?; }
                }
                Ok(())
            };
            check().err().map(|e| e.message)
        })
    });
    let side = side_of(install);
    let bundles = receipt.as_ref().and_then(|_| crate::bundle::list(dirs).ok());
    let installed = receipt.as_ref().and_then(|r| {
        let b = crate::bundle::named(bundles.as_ref()?, &r.runtime.version)?;
        Some((b, crate::bundle::read(&b.file).ok()?))
    });
    let greeneye = receipt.as_ref().and_then(|r| greeneye_problem(&install.path, r, true));
    let greeneye_can_apply = receipt.as_ref().is_some_and(|r| {
        matches!(greeneye, Some(GreeneyeIssue::Off | GreeneyeIssue::Missing | GreeneyeIssue::Modified))
            && installed.as_ref().is_some_and(|(b, m)| r.side == side && greeneye_matches(r, m, Some(&b.sha256)))
            && modified.iter().all(|p| p.eq_ignore_ascii_case(GREENEYE_DLL))
    });
    let missing_parts = receipt
        .as_ref()
        .and_then(|r| {
            let (_, manifest) = installed.as_ref()?;
            let choice = resolve_components(manifest, side, Some(r), None).ok()?;
            Some(
                choice.components
                    .into_iter()
                    .filter(|p| !r.runtime.components.contains(p))
                    .collect(),
            )
        })
        .unwrap_or_default();
    let upgrade_available = receipt.as_ref().and_then(|r| newer_bundle(r, side, bundles.as_deref()?));
    crate::filecache::flush();
    let core_version = core_version(&install.path, receipt.as_ref(), &modified);
    Ok(InstallState { installed: receipt.is_some(), greeneye, greeneye_can_apply, receipt, proxy, modified, missing_files, dinput8_recycled_by_shroudforge, repair_blocked, upgrade_available, missing_parts, switch_back: None, core_version, half_installed: half_refusal(&install.path).is_some() })
}

/// The newest of `bundles` (newest first, [`crate::bundle::list`]) for `side` that is newer than the runtime of `receipt`:
/// by the list's order ([`crate::bundle::compare`]: version, build date, build time); an installed runtime that is no
/// longer in the list compares by its version alone.
pub fn newer_bundle(receipt: &InstallReceipt, side: RunSide, bundles: &[crate::bundle::RuntimeBundle]) -> Option<String> {
    let has = &receipt.runtime.version;
    let installed = bundles.iter().find(|b| b.version == *has);
    bundles
        .iter()
        .filter(|b| b.sides.contains(&side) && b.version != *has)
        .find(|b| match installed {
            Some(i) => crate::bundle::compare(b, i).is_gt(),
            None => crate::bundle::compare_versions(&b.version, has).is_gt(),
        })
        .map(|b| b.version.clone())
}

/// The components `requested` (None: defaults) for `side`, with everything they require.
pub fn select_components(manifest: &RuntimeManifest, side: RunSide, requested: Option<&[String]>) -> Result<Vec<String>> {
    let mut want: Vec<String> = match requested {
        Some(list) => {
            for c in list {
                let comp = manifest.components.get(c).ok_or_else(|| Error::invalid(format!("the bundle has no component {c}")))?;
                if !comp.is_for(side) {
                    return Err(Error::invalid(format!("component {c} is not for the {} side", side_name(side))));
                }
            }
            list.to_vec()
        }
        None => manifest
            .components
            .iter()
            .filter(|(_, c)| c.is_default_for(side))
            .map(|(n, _)| n.clone())
            .collect(),
    };
    let mut i = 0;
    while i < want.len() {
        let c = &manifest.components[&want[i]];
        for r in &c.requires {
            if !want.contains(r) {
                let rc = manifest.components.get(r).ok_or_else(|| Error::invalid(format!("component {} requires unknown {r}", want[i])))?;
                if !rc.is_for(side) {
                    return Err(Error::invalid(format!("component {} requires {r}, which is not for the {} side", want[i], side_name(side))));
                }
                want.push(r.clone());
            }
        }
        i += 1;
    }
    want.sort();
    want.dedup();
    Ok(want)
}

/// What an install puts in: `components` (with what they require) and `deselected`, the receipt's record of the
/// defaults the player turned off.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ComponentChoice {
    pub components: Vec<String>,
    pub deselected: Vec<String>,
}

/// The components an install of `manifest` puts into a `side` folder whose receipt is `old`:
/// - `requested` (an explicit choice): exactly those, plus what they require; the bundle's defaults it leaves out are
///   recorded as turned off, as are earlier opt-outs not selected (even if now optional or absent). GreenEye support
///   is the exception: a list naming `core` keeps it unless the player turned it off ([`resolve_choice`]);
/// - none and no receipt: the side's defaults;
/// - none and a receipt (update, reinstall, rollback): the installed components the bundle still has for the side,
///   plus every default of the bundle the player did not turn off (new components, components that became
///   defaults). Requirements override opt-outs for this install without erasing them. A receipt without
///   `deselected` (written before it existed) turned nothing off.
pub fn resolve_components(manifest: &RuntimeManifest, side: RunSide, old: Option<&InstallReceipt>, requested: Option<&[String]>)
                          -> Result<ComponentChoice> {
    resolve_choice(manifest, side, old, requested, &[])
}

/// [`resolve_components`] with `without` ([`InstallOptions::without`]): the parts the chooser left out on purpose.
/// - An explicit list leaves GreenEye support out only when `without` names it or the player turned it off before
///   (`runtime.deselected`): until the part existed `core` brought kiln-greeneye.dll, so a list naming `core` but not
///   `greeneye` (a kilnctl script, a saved command line) may predate it and never chose to drop it.
/// - No list: the automatic choice less `without` and every part that requires one of them, as an explicit choice
///   (so the defaults it leaves out are recorded as turned off).
pub fn resolve_choice(manifest: &RuntimeManifest, side: RunSide, old: Option<&InstallReceipt>, requested: Option<&[String]>,
                      without: &[String]) -> Result<ComponentChoice> {
    for c in without {
        let comp = manifest.components.get(c).ok_or_else(|| Error::invalid(format!("the bundle has no component {c}")))?;
        if !comp.is_for(side) {
            return Err(Error::invalid(format!("component {c} is not for the {} side", side_name(side))));
        }
    }
    let auto: Vec<String>;
    let requested = match requested {
        None if !without.is_empty() => {
            let list = resolve_choice(manifest, side, old, None, &[])?.components;
            let mut drop: Vec<String> = without.to_vec();
            loop {
                let n = drop.len();
                for c in &list {
                    if !drop.contains(c) && manifest.components[c].requires.iter().any(|r| drop.contains(r)) {
                        drop.push(c.clone());
                    }
                }
                if drop.len() == n { break; }
            }
            auto = list.into_iter().filter(|c| !drop.contains(c)).collect();
            Some(&auto[..])
        }
        r => r,
    };
    let defaults: Vec<&String> =
        manifest.components.iter().filter(|(_, c)| c.is_default_for(side)).map(|(n, _)| n).collect();
    let old = old.filter(|o| o.side == side);
    let before: Vec<String> = old.and_then(|o| o.runtime.deselected.clone()).unwrap_or_default();
    let components = match (requested, old) {
        (Some(list), _) => {
            let mut chosen = select_components(manifest, side, Some(list))?;
            let named = |c: &str| list.iter().chain(without).chain(&before).any(|x| x == c);
            if manifest.components.get(GREENEYE_PART).is_some_and(|c| c.is_for(side))
                && chosen.iter().any(|c| c == "core") && !named(GREENEYE_PART)
            {
                chosen.push(GREENEYE_PART.into());
                chosen = select_components(manifest, side, Some(&chosen))?;
            }
            chosen
        }
        (None, None) => select_components(manifest, side, None)?,
        (None, Some(o)) => {
            let mut want: Vec<String> = o
                .runtime
                .components
                .iter()
                .filter(|c| !before.contains(c) && manifest.components.get(*c).is_some_and(|m| m.is_for(side)))
                .cloned()
                .collect();
            for d in &defaults {
                if !before.contains(d) && !want.contains(d) {
                    want.push((*d).clone());
                }
            }
            select_components(manifest, side, Some(&want))?
        }
    };
    let mut deselected: Vec<String> = match requested {
        Some(_) => defaults.iter().filter(|d| !components.contains(d)).map(|d| (*d).clone())
            .chain(before.iter().filter(|c| !components.contains(c)).cloned())
            .collect(),
        None => before,
    };
    deselected.sort();
    deselected.dedup();
    Ok(ComponentChoice { components, deselected })
}

/// GreenEye support, a runtime part of its own (tools/package/stage.sh): kiln-greeneye.dll, which runs Greeneye Loader
/// mods. It was in `core` before, so it could not be left out; some antivirus tools (Kaspersky, Nexus reports
/// 2026-12-05 and 12-10) flag it and delete it after every update. Default on: an update of an install whose `core`
/// brought it puts it into this part (a default that was never turned off, [`resolve_components`]), and a player who
/// turns it off keeps it off (`runtime.deselected`); the file then goes with the update like any file a part no
/// longer brings. Kiln starts without it: the core loads the plugins that are there.
pub const GREENEYE_PART: &str = "greeneye";
/// The file of [`GREENEYE_PART`].
pub const GREENEYE_DLL: &str = "kiln/plugins/kiln-greeneye.dll";
/// What the launcher and the checks say of a Greeneye mod while [`greeneye_off`]: a note, never a refused start.
pub const GREENEYE_OFF: &str = "GreenEye support is turned off in Runtime";

/// GreenEye support is not in the game folder because Kiln's install left it out ([`GREENEYE_PART`] turned off): the
/// receipt lists no kiln-greeneye.dll and there is none. False without a receipt (no Kiln, a deploy without one) and
/// while the receipt lists it (a file an antivirus took is a missing file, which Runtime's Repair puts back).
pub fn greeneye_off(game_dir: &Path) -> bool {
    matches!(read_receipt(game_dir), Ok(Some(r)) if greeneye_problem(game_dir, &r, false) == Some(GreeneyeIssue::Off))
}

/// What the current receipt and the actual file establish. Quick Doctor only checks presence.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum GreeneyeIssue {
    Off,
    Missing,
    Modified,
    Unverified,
}

impl GreeneyeIssue {
    pub fn advice(self) -> String {
        match self {
            Self::Off => crate::engine_mods::greeneye_off_text(),
            Self::Missing => format!("{GREENEYE_DLL} is missing. Repair GreenEye support in Mods. If it disappears again, check whether antivirus quarantined it."),
            Self::Modified => format!("{GREENEYE_DLL} differs from the installed copy. Repair GreenEye support in Mods to restore the verified file."),
            Self::Unverified => "Kiln cannot verify GreenEye support. Check the installed version and its matching bundle in Runtime.".into(),
        }
    }
}

pub(crate) fn greeneye_problem(game: &Path, receipt: &InstallReceipt, hash: bool) -> Option<GreeneyeIssue> {
    greeneye_problem_with(game, receipt, hash, false)
}

fn greeneye_problem_with(game: &Path, receipt: &InstallReceipt, hash: bool, uncached: bool) -> Option<GreeneyeIssue> {
    use GreeneyeIssue::*;
    let path = game.join(GREENEYE_DLL);
    let mut matches = receipt.files.iter().filter(|f| f.path.eq_ignore_ascii_case(GREENEYE_DLL));
    let file = matches.next();
    let selected = receipt.runtime.components.iter().any(|c| c == GREENEYE_PART);
    if matches.next().is_some()
        || refuse_symlinks(game, GREENEYE_DLL).is_err()
        || (selected && receipt.runtime.deselected.iter().flatten().any(|c| c == GREENEYE_PART)) {
        return Some(Unverified);
    }
    let size = match std::fs::symlink_metadata(&path) {
        Ok(md) if md.is_file() => Some(md.len()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
        _ => return Some(Unverified),
    };
    let absent = size.is_none();
    let sha_matches = |expected: &str| {
        if uncached {
            crate::hash::sha256_file(&path).ok().map(|(h, _)| h).as_deref() == Some(expected)
        } else {
            cached_sha(&path).as_deref() == Some(expected)
        }
    };
    match file {
        None if selected || !absent => Some(Unverified),
        None => Some(Off),
        Some(f) if f.config || (f.component.as_deref() == Some(GREENEYE_PART) && !selected) => Some(Unverified),
        Some(_) if absent => Some(Missing),
        Some(f) if hash && (f.size.is_some_and(|n| Some(n) != size) || !sha_matches(&f.sha256)) => Some(Modified),
        _ => None,
    }
}

pub fn greeneye_issue(game: &Path) -> Option<GreeneyeIssue> {
    match read_receipt(game) {
        Ok(Some(r)) => greeneye_problem(game, &r, true),
        Ok(None) => None,
        Err(_) => Some(GreeneyeIssue::Unverified),
    }
}

/// An offer can only restore this install. Older bundles had the plugin in core. A conflicting receipt, an
/// unowned file, a different same-version archive or an unreadable bundle requires the full Runtime page.
fn greeneye_matches(r: &InstallReceipt, m: &RuntimeManifest, sha: Option<&str>) -> bool {
    if r.format != 1 || r.runtime.version != m.version || r.runtime.sha256.as_deref().is_none_or(|s| Some(s) != sha) {
        return false;
    }
    let mut dlls = m.files.iter().filter(|f| f.path.eq_ignore_ascii_case(GREENEYE_DLL));
    let Some(f) = dlls.next() else { return false };
    if dlls.next().is_some() || f.config || !matches!(f.component.as_str(), GREENEYE_PART | "core")
        || !m.components.get(&f.component).is_some_and(|c| c.is_for(r.side)) { return false; }
    // The ordinary transaction also rewrites the other selected files. Never turn a stale component
    // list into a removal or overwrite a file missing from the receipt under this narrow confirmation.
    let Ok(expected) = plan(m, r.side, Some(&r.runtime.components)) else { return false };
    let recorded: std::collections::BTreeMap<_, _> = r.files.iter().map(|x| (x.path.as_str(), x)).collect();
    if expected.len() != recorded.len() || recorded.len() != r.files.len() { return false; }
    expected.iter().all(|x| recorded.get(x.path.as_str()).is_some_and(|old|
        old.config == x.config && old.sha256 == x.sha256 && old.size.is_none_or(|s| s == x.size)
            && old.component.as_ref().is_none_or(|part| part == &x.component)))
        && (f.component == GREENEYE_PART || r.runtime.components.contains(&f.component))
}

fn greeneye_choice(game: &Path, r: Option<&InstallReceipt>, m: &RuntimeManifest, sha: Option<&str>, issue: GreeneyeIssue) -> Result<ComponentChoice> {
    let conflict = || Error::new(ErrorCode::Conflict, "GreenEye support or the matching runtime changed. Check Runtime and try again.");
    let r = r.ok_or_else(conflict)?;
    if issue == GreeneyeIssue::Unverified || !greeneye_matches(r, m, sha) || greeneye_problem_with(game, r, true, true) != Some(issue)
        || modified_files(game, r).iter().any(|p| !p.eq_ignore_ascii_case(GREENEYE_DLL)) {
        return Err(conflict());
    }
    let mut want = r.runtime.components.clone();
    let mut deselected = r.runtime.deselected.clone().unwrap_or_default();
    if issue == GreeneyeIssue::Off {
        want.push(GREENEYE_PART.into());
        deselected.retain(|c| c != GREENEYE_PART);
    }
    want.sort();
    let components = select_components(m, r.side, Some(&want))?;
    if components != want { return Err(conflict()); }
    // Never let a narrow GreenEye-only action add or recreate user-editable config files.
    let planned = plan(m, r.side, Some(&components))?;
    if planned.iter().any(|f| f.component == GREENEYE_PART && f.config) {
        return Err(conflict());
    }
    Ok(ComponentChoice { components, deselected })
}

/// The parts an install offers to leave out when Windows or an antivirus refuses one of their files: only GreenEye
/// support (its one DLL is what antivirus tools flag; Kiln works without it).
pub const OFFER_WITHOUT: &[&str] = &[GREENEYE_PART];

/// The part of [`OFFER_WITHOUT`] that every one of `paths` (game-relative, as `files` names them) belongs to, if any.
pub fn without_part(paths: &[String], files: &[crate::bundle::RuntimeFile]) -> Option<&'static str> {
    let part_of = |p: &str| files.iter().find(|f| f.path.eq_ignore_ascii_case(p)).map(|f| f.component.as_str());
    let first = part_of(paths.first()?)?;
    let part = OFFER_WITHOUT.iter().copied().find(|c| *c == first)?;
    paths.iter().all(|p| part_of(p) == Some(part)).then_some(part)
}

/// A failed install whose refused files ([`crate::blocked`]: Windows or an antivirus would not let Kiln write one) or
/// files that were not there when read back ([`verify_tree`]: an antivirus deleted one at once) all belong to a part
/// of [`OFFER_WITHOUT`]: the error's detail gains `withoutPart`, and the launcher offers to install without it.
pub fn offer_without(mut e: Error, files: &[crate::bundle::RuntimeFile]) -> Error {
    let paths: Vec<String> = match crate::blocked::of(&e) {
        Some(b) => vec![b.path],
        None if e.code == crate::ErrorCode::HashMismatch => e.detail.as_ref().and_then(|d| d.get("files"))
            .and_then(|f| serde_json::from_value(f.clone()).ok()).unwrap_or_default(),
        None => return e,
    };
    if let Some(part) = without_part(&paths, files)
        && let Some(serde_json::Value::Object(d)) = e.detail.as_mut()
    {
        d.insert("withoutPart".into(), part.into());
    }
    e
}

fn side_name(s: RunSide) -> &'static str {
    match s {
        RunSide::Server => "server",
        RunSide::Client => "client",
    }
}

/// The files of `manifest` for `side` and `components` (None: defaults).
pub fn plan(manifest: &RuntimeManifest, side: RunSide, components: Option<&[String]>) -> Result<Vec<RuntimeFile>> {
    let selected = select_components(manifest, side, components)?;
    Ok(manifest.files.iter().filter(|f| selected.contains(&f.component)).cloned().collect())
}

/// Folders every Kiln game folder has (tools/deploy-server.sh creates the same, so a bundle install matches it).
pub fn standard_dirs(side: RunSide) -> Vec<String> {
    let s = side_name(side);
    ["host", "mods", "plugins", "services", "logs", "control", "data"]
        .iter()
        .map(|d| format!("kiln/{d}"))
        .chain([format!("kiln/sigdb/builds/{s}"), format!("kiln/sigdb/{s}.d")])
        .collect()
}

fn refuse_busy(install: &GameInstall) -> Result<()> {
    if let Some(p) = crate::proc::check_game(install)? {
        return Err(Error::new(ErrorCode::GameRunning, format!("{} is running (pid {}); quit it first", install.exe, p.pid))
            .with_detail(serde_json::json!({ "pid": p.pid })));
    }
    for lib in steam_libraries_of(install) {
        match crate::steam::app_manifest(&lib, install.app_id) {
            Ok(Some(m)) if m.updating => {
                return Err(Error::new(
                    ErrorCode::SteamUpdating,
                    format!("Steam is updating or validating the game (StateFlags {}); wait until it is done", m.state_flags),
                )
                .with_detail(serde_json::json!({ "stateFlags": m.state_flags, "library": lib })));
            }
            Ok(_) => {}
            Err(e) if e.code == ErrorCode::NotImplemented => {}
            Err(_) => {} // an unreadable manifest is Steam's business; the game files are what we check
        }
    }
    Ok(())
}

/// Steam libraries whose appmanifest describes this install: the recorded library, `<lib>/steamapps/common/<dir>`
/// above the folder, and the folder itself (SteamCMD's force_install_dir keeps `steamapps/` inside).
fn steam_libraries_of(install: &GameInstall) -> Vec<PathBuf> {
    let mut v: Vec<PathBuf> = install.library.iter().cloned().collect();
    if let Some(common) = install.path.parent()
        && common.file_name().is_some_and(|n| n == "common")
        && let Some(steamapps) = common.parent()
        && steamapps.file_name().is_some_and(|n| n == "steamapps")
        && let Some(lib) = steamapps.parent()
    {
        v.push(lib.to_path_buf());
    }
    v.push(install.path.clone());
    v.dedup();
    v
}

/// Serialize installers in this game directory. The OS lock on the game
/// drive covers its users. A second lock in the user's temporary directory
/// stays held through uninstall cleanup and also works on a drive that lacks
/// file locks. Neither handle is inherited by the game.
struct InstallLock {
    marker: Option<crate::util::LockedFile>,
    path: PathBuf,
    _local: crate::util::LockedFile,
    _asked: crate::give_way::Asked,
}

impl Drop for InstallLock {
    fn drop(&mut self) {
        self.clear_marker();
    }
}

impl InstallLock {
    fn take(game_dir: &Path) -> Result<Self> {
        use std::io::{Read, Seek, Write};
        // Stop any background cook / pre-start pass in this game folder.
        let asked = crate::give_way::ask(game_dir);
        let kiln = game_dir.join(crate::paths::game::KILN);
        let p = kiln.join(".install.lock");
        let conflict = |pid: Option<u32>| {
            let who = pid.map(|pid| format!(" (pid {pid})")).unwrap_or_default();
            Error::new(ErrorCode::Conflict, format!("another install or uninstall is running in this game folder{who}; wait for it to end"))
                .with_detail(serde_json::json!({ "pid": pid, "lock": p.display().to_string() }))
        };
        let busy = || {
            let mut text = String::new();
            let pid = std::fs::File::open(&p).and_then(|f| f.take(128).read_to_string(&mut text))
                .ok().and_then(|_| text.split_whitespace().next()?.parse().ok());
            conflict(pid)
        };
        // Take this before creating kiln/ as the last uninstall could be
        // removing the empty directory too.
        let local = crate::give_way::local_file(game_dir, "install")?;
        match local.try_lock() {
            Ok(()) => {}
            Err(std::fs::TryLockError::WouldBlock) => return Err(busy()),
            Err(std::fs::TryLockError::Error(e)) => return Err(io_at(game_dir, "locking locally")(e)),
        }
        let local = crate::util::LockedFile(local);
        std::fs::create_dir_all(&kiln).map_err(io_at(&kiln, "creating"))?;
        let mut options = std::fs::OpenOptions::new();
        options.create(true).truncate(false).read(true).write(true);
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            use windows_sys::Win32::Storage::FileSystem::{FILE_SHARE_READ, FILE_SHARE_WRITE};
            // A legacy installer cannot read a locked file on Windows.
            // Do not let it remove that file as stale while we are here.
            options.share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE);
        }
        let mut f = options.open(&p).map_err(io_at(&p, "opening"))?;
        match crate::give_way::try_game_lock(&f) {
            Ok(()) => {}
            Err(std::fs::TryLockError::WouldBlock) => return Err(busy()),
            Err(std::fs::TryLockError::Error(e)) if crate::give_way::locking_unsupported(&e) => {}
            Err(std::fs::TryLockError::Error(e)) => return Err(io_at(&p, "locking")(e)),
        }
        // Older Kiln keeps no open handle. Honor its live two-field marker
        // within an hour either way. Allow a clock correction, but don't
        // let a future stamp and a reused pid block installs indefinitely.
        // Its reader ignores our third field, so
        // an interrupted OS lock is immediately reusable even with pid reuse.
        let mut bytes = [0; 128];
        let n = f.read(&mut bytes).map_err(io_at(&p, "reading"))?;
        let text = String::from_utf8_lossy(&bytes[..n]);
        let mut fields = text.split_whitespace();
        if let (Some(pid), Some(at), None) = (fields.next(), fields.next(), fields.next())
            && let (Ok(pid), Ok(at)) = (pid.parse::<u32>(), at.parse::<i64>())
            && now_unix().abs_diff(at) < 3600 && crate::proc::alive(pid)
        {
            return Err(conflict(Some(pid)));
        }
        // Write the tag with the pid and time, without a separate write of a legacy-looking prefix.
        let marker = format!("{} {} os\n", std::process::id(), now_unix());
        f.set_len(0).and_then(|_| f.rewind()).and_then(|_| f.write_all(marker.as_bytes()))
            .map_err(io_at(&p, "writing"))?;
        Ok(Self { marker: Some(crate::util::LockedFile(f)), path: p, _local: local, _asked: asked })
    }

    fn clear_marker(&mut self) {
        if let Some(file) = self.marker.take() {
            let _ = file.0.set_len(0);
        }
    }

    /// The local lock covers both removals, including the interval after
    /// Windows needs the file closed and before it can be removed.
    fn release_for_good(mut self) {
        self.clear_marker();
        let _ = std::fs::remove_file(&self.path);
        if let Some(kiln) = self.path.parent() {
            let _ = std::fs::remove_dir(kiln);
        }
    }
}

fn rand_suffix() -> Result<String> {
    Ok(crate::hash::hex(&crate::util::random_bytes::<6>()?))
}

/// Whether `staging/previous` holds an original: a file (or link) anywhere below it. The folders the placement made to
/// move old files aside stay when an undo put every file back, and empty folders are no original to keep (they kept the
/// whole staging folder, the new runtime's copy included, for good). A folder that cannot be read counts as holding one.
fn has_previous(staging: &Path) -> bool {
    fn holds_file(dir: &Path) -> bool {
        match dir.symlink_metadata() {
            Ok(m) if m.is_dir() && !crate::util::is_link_path(dir, &m) => {}
            Ok(_) => return true,
            Err(e) => return e.kind() != std::io::ErrorKind::NotFound,
        }
        match std::fs::read_dir(dir) {
            Ok(mut entries) => entries.any(|e| e.map_or(true, |e| holds_file(&e.path()))),
            Err(_) => true,
        }
    }
    holds_file(&staging.join("previous"))
}

/// Removes abandoned extraction folders, but never the originals held by an interrupted install.
fn clean_stale_staging(kiln: &Path) {
    for e in std::fs::read_dir(kiln).into_iter().flatten().flatten() {
        if e.file_name().to_string_lossy().starts_with(".staging-") && !has_previous(&e.path()) {
            let _ = std::fs::remove_dir_all(e.path());
        }
    }
}

/// What the install did so far, undone in reverse order when a later step fails.
enum Step {
    /// `target` was created from staging; `previous` holds the file it replaced (inside the staging folder).
    Placed { target: PathBuf, previous: Option<PathBuf> },
    /// A file moved away (displaced proxy, ShroudForge DLL).
    Moved { from: PathBuf, to: PathBuf },
    /// Exact pre-edit bytes (chain.ini); rollback must also undo a failed writer.
    Edited { target: PathBuf, previous: Option<Vec<u8>> },
}

fn undo(steps: Vec<Step>) -> Result<()> {
    let mut failures = Vec::new();
    for s in steps.into_iter().rev() {
        let result = (|| {
            match s {
                Step::Placed { target, previous } => {
                    match std::fs::remove_file(&target) {
                        Ok(()) => {},
                        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {},
                        Err(e) => return Err(io_at(&target, "undoing install")(e)),
                    }
                    if let Some(p) = previous { std::fs::rename(&p, &target).map_err(io_at(&target, "restoring"))?; }
                }
                Step::Moved { from, to } => { std::fs::rename(&to, &from).map_err(io_at(&from, "restoring"))?; }
                Step::Edited { target, previous } => {
                    if let Some(bytes) = previous { crate::config::atomic_write(&target, &bytes)?; }
                    else if target.exists() { std::fs::remove_file(&target).map_err(io_at(&target, "undoing edit"))?; }
                }
            }
            Ok(())
        })();
        if let Err(e) = result { failures.push(e.message); }
    }
    if failures.is_empty() { Ok(()) }
    else { Err(Error::new(ErrorCode::Io, format!("rollback incomplete: {}", failures.join("; ")))) }
}

fn rollback_error(mark: &Mark, steps: Vec<Step>, original: Error, staging: &Path) -> Error {
    match undo(steps) {
        Ok(()) => {
            mark.undone();
            original
        }
        // the mark stays: the game is refused a start with Kiln until an install goes through (half_refusal)
        Err(e) => half_installed(Error {
            // a cancel leaves the game as it was, and this one did not: it is a failure the player has to see
            code: if original.code == ErrorCode::Canceled { e.code } else { original.code },
            message: format!("{}; {}. Recovery files remain in {} and kiln/backups", original.message, e.message, staging.display()),
            // the first failure's detail stays (a file Windows refused: crate::blocked)
            detail: original.detail,
        }),
    }
}

/// `e` with `detail.halfInstalled`: the game folder holds neither the Kiln it had nor the new one whole. A start with
/// Kiln must not go on after it; Runtime's Repair (the install again) puts it right. A detail that is not an object is
/// kept under `detail.detail`.
pub fn half_installed(mut e: Error) -> Error {
    match e.detail.take() {
        Some(serde_json::Value::Object(mut o)) => {
            o.insert("halfInstalled".into(), true.into());
            e.detail = Some(o.into());
        }
        Some(other) => e.detail = Some(serde_json::json!({ "halfInstalled": true, "detail": other })),
        None => e.detail = Some(serde_json::json!({ "halfInstalled": true })),
    }
    e
}

/// Kiln's mark of an install that is changing the game folder, written before its first change ([`changing`]) and
/// removed once it ended whole, or was undone whole over a folder that was whole before it ([`Mark`]). It stays when the
/// undo could not put everything back, and when the launcher was closed or crashed meanwhile: then the folder holds
/// neither the Kiln it had nor the new one whole, and [`half_refusal`] refuses a start with Kiln until an install goes
/// through. Under the reserved `kiln/.install` names, so no runtime can own it.
pub(crate) const CHANGING: &str = "kiln/.install.changing";

/// What [`CHANGING`] holds: the receipt as it was when the install began (the SHA-256 of `kiln/.install.json`; `None`:
/// there was none). A receipt written since is an install that went through, also one by a launcher that does not know
/// the mark, so the mark is over then.
#[derive(Serialize, Deserialize)]
struct Changing {
    receipt: Option<String>,
}

fn receipt_sha(game_dir: &Path) -> Result<Option<String>> {
    let p = game_dir.join(crate::paths::game::RECEIPT);
    match crate::hash::sha256_file_io(&p) {
        Ok((h, _)) => Ok(Some(h)),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(io_at(&p, "reading")(e)),
    }
}

/// One install's [`CHANGING`] mark.
struct Mark<'a> {
    game_dir: &'a Path,
    /// The folder was half-installed already when this install began (an earlier one's mark applies): undone whole, it
    /// is that again, and the mark stays.
    half_before: bool,
}

/// Marks `game_dir` as being changed by an install ([`CHANGING`]); nothing has changed there yet when this fails.
fn changing(game_dir: &Path) -> Result<Mark<'_>> {
    let half_before = half_refusal(game_dir).is_some();
    if !half_before {
        let receipt = receipt_sha(game_dir)?;
        crate::util::write_json_atomic(&game_dir.join(CHANGING), &Changing { receipt })?;
    }
    Ok(Mark { game_dir, half_before })
}

impl Mark<'_> {
    /// The install went through: the folder holds the new Kiln whole. A mark that cannot be removed is over all the same,
    /// since the receipt changed ([`Changing`]).
    fn whole(&self) {
        let _ = std::fs::remove_file(self.game_dir.join(CHANGING));
    }

    /// The install was undone whole: the folder is as it was before it.
    fn undone(&self) {
        if !self.half_before {
            self.whole();
        }
    }

    /// A GreenEye-only install went through: it put one part in, not the rest a stopped install may have left, so a
    /// mark from before it goes on (naming the receipt it wrote).
    fn part_done(&self) {
        if !self.half_before {
            self.whole();
        } else if let Ok(receipt) = receipt_sha(self.game_dir) {
            let _ = crate::util::write_json_atomic(&self.game_dir.join(CHANGING), &Changing { receipt });
        }
    }
}

/// An install stopped in `game_dir` and could not put everything back, or the launcher was closed or crashed while it
/// changed the folder ([`CHANGING`]): the refusal of a start with Kiln, which would load half of one Kiln and half of
/// another (`detail.halfInstalled`). None otherwise.
pub fn half_refusal(game_dir: &Path) -> Option<Error> {
    let mark = game_dir.join(CHANGING);
    std::fs::symlink_metadata(&mark).ok()?;
    // a mark that cannot be read, or a receipt that cannot be read now, still means an install did not end
    if let (Ok(Some(m)), Ok(now)) = (crate::util::read_json::<Changing>(&mark), receipt_sha(game_dir))
        && m.receipt != now
    {
        return None;
    }
    Some(Error::new(ErrorCode::Refused,
        "Kiln is only partly installed in this folder: an install stopped before it finished and could not put every file \
         back, or the launcher closed while it ran. Repair Kiln on the Runtime page, then start again. Nothing was started.")
        .with_detail(serde_json::json!({ "halfInstalled": true })))
}

fn is_half_installed(e: &Error) -> bool {
    e.detail.as_ref().is_some_and(|d| d["halfInstalled"] == true)
}

fn copy_into_backup(game_dir: &Path, backup_rel: &str, rel: &str, mirror: Option<&Path>) -> Result<String> {
    let src = game_dir.join(rel);
    let dst_rel = format!("{backup_rel}/{rel}");
    let dst = game_dir.join(&dst_rel);
    if let Some(p) = dst.parent() {
        std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
    }
    copy_new(&src, &dst, rel)?;
    if let Some(m) = mirror {
        let mdst = m.join(rel);
        if let Some(p) = mdst.parent() {
            std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
        }
        copy_new(&src, &mdst, rel)?;
    }
    Ok(dst_rel)
}

/// Copies `src` to a new file `dst`; `rel` names the file in the game folder (a DLL Windows refuses: crate::blocked).
fn copy_new(src: &Path, dst: &Path, rel: &str) -> Result<()> {
    let mut input = std::fs::File::open(src).map_err(crate::blocked::io_at(src, "reading", rel))?;
    let mut output = std::fs::OpenOptions::new().write(true).create_new(true).open(dst).map_err(crate::blocked::io_at(dst, "creating", rel))?;
    let result = std::io::copy(&mut input, &mut output).and_then(|_| output.sync_all());
    if let Err(e) = result {
        drop(output);
        let _ = std::fs::remove_file(dst);
        return Err(crate::blocked::io_at(dst, "copying to", rel)(e));
    }
    Ok(())
}

/// Never follow a game-folder symlink while replacing or moving files (including a dangling one).
fn refuse_symlinks(game_dir: &Path, relative: &str) -> Result<()> {
    let mut p = game_dir.to_path_buf();
    for c in Path::new(relative).components() {
        p.push(c);
        match std::fs::symlink_metadata(&p) {
            Ok(md) if md.file_type().is_symlink() => return Err(Error::new(ErrorCode::Refused, format!("{} is a symlink; move it away before installing", p.display()))),
            Ok(_) => {},
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => break,
            Err(e) => return Err(io_at(&p, "reading")(e)),
        }
    }
    Ok(())
}

fn file_sha(p: &Path) -> Option<(String, u64)> {
    crate::hash::sha256_file(p).ok()
}

/// (0.2.0-dev.32.17) The files of `files` in `game_dir` as the bundle has them, each read again from disk: Err
/// (HashMismatch) names every file that is missing, unreadable or other bytes, dinput8.dll first. Config files are not
/// checked: an install writes them only when missing, and the player may edit them. An install checks its own work
/// with it after the last file was placed, inside its rollback: a proxy or kiln\ file that an antivirus took or
/// changed, another tool wrote over, or the system put elsewhere makes the install fail instead of saying "done"
/// over a folder that starts without Kiln (lane win-deploy, a player's Windows server).
pub fn verify_tree(game_dir: &Path, files: &[RuntimeFile]) -> Result<()> {
    let mut wrong: Vec<(String, &'static str)> = Vec::new();
    for f in files.iter().filter(|f| !f.config) {
        match file_sha(&game_dir.join(&f.path)) {
            Some((h, _)) if h.eq_ignore_ascii_case(&f.sha256) => {}
            Some(_) => wrong.push((f.path.clone(), "other bytes")),
            None => wrong.push((f.path.clone(), "missing or unreadable")),
        }
    }
    if wrong.is_empty() {
        return Ok(());
    }
    wrong.sort_by_key(|(p, _)| p != PROXY);
    let shown: Vec<String> = wrong.iter().take(5).map(|(p, why)| format!("{p} ({why})")).collect();
    let proxy = wrong.iter().any(|(p, _)| p == PROXY);
    Err(Error::new(ErrorCode::HashMismatch, format!(
        "the install was undone: {} file(s) were not what was just written when read back: {}{}{}",
        wrong.len(),
        shown.join(", "),
        if wrong.len() > shown.len() { ", ..." } else { "" },
        if proxy { ". Without its dinput8.dll the game starts without Kiln. An antivirus or another mod tool may have changed it: allow the folder and install again" }
        else { ". An antivirus or another mod tool may have changed them: allow the folder and install again" },
    ))
    .with_detail(serde_json::json!({ "files": wrong.iter().map(|(p, _)| p.clone()).collect::<Vec<_>>() })))
}

/// Treat every existing Windows name as occupied, including unreadable files, directories and dangling symlinks.
fn occupied(path: &Path) -> Result<bool> {
    let parent = path.parent().ok_or_else(|| Error::invalid("path has no parent"))?;
    let name = path.file_name().ok_or_else(|| Error::invalid("path has no name"))?.to_string_lossy();
    let entries = match std::fs::read_dir(parent) {
        Ok(e) => e,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(false),
        Err(e) => return Err(io_at(parent, "reading")(e)),
    };
    for e in entries {
        let e = e.map_err(io_at(parent, "reading"))?;
        if e.file_name().to_string_lossy().eq_ignore_ascii_case(&name) { return Ok(true); }
    }
    Ok(false)
}

/// The name Ultimate ASI Loader's chained copy has in the game folder (any spelling of [`ASI_LOADER_NAME`]), when that
/// is a plain file (no link, no folder) that is Ultimate ASI Loader itself (its `IsUltimateASILoader` export,
/// pe::classify_proxy). None: no such file, or another file under that name.
fn chained_ual(game_dir: &Path) -> Result<Option<String>> {
    let entries = match std::fs::read_dir(game_dir) {
        Ok(e) => e,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(io_at(game_dir, "reading")(e)),
    };
    for e in entries {
        let e = e.map_err(io_at(game_dir, "reading"))?;
        let name = e.file_name().to_string_lossy().into_owned();
        if !name.eq_ignore_ascii_case(ASI_LOADER_NAME) { continue; }
        let plain = std::fs::symlink_metadata(e.path()).is_ok_and(|m| m.file_type().is_file());
        let ual = plain && crate::pe::classify_proxy(&e.path()).is_ok_and(|c| c.kind == ProxyKind::UltimateAsiLoader);
        return Ok(ual.then_some(name));
    }
    Ok(None)
}

/// Ultimate ASI Loader's file version (VS_VERSION_INFO, `a.b.c`), when the file has one.
fn ual_version(p: &Path) -> Option<String> {
    std::fs::read(p).ok().and_then(|b| crate::library::dll_file_version(&b))
}

/// Kiln is installed in `game_dir` (its receipt is there), but `dinput8.dll` is EMF or Ultimate ASI Loader again: another mod
/// manager (Multi DLL Installer, Vortex) deployed it over Kiln's proxy, so the game would start without Kiln. The
/// sentence that says so and what to do (Play refuses a start with Kiln with it); None otherwise.
pub fn ual_over_proxy(game_dir: &Path) -> Option<String> {
    ual_refusal(game_dir).map(|e| e.message)
}

pub(crate) fn ual_refusal(game_dir: &Path) -> Option<Error> {
    read_receipt(game_dir).ok().flatten()?;
    let proxy_path = match find_proxy_on_disk(game_dir) {
        ProxyOnDisk::Single(p, _) => p,
        _ => game_dir.join(PROXY),
    };
    let c = crate::pe::classify_proxy(&proxy_path).ok()?;
    if c.kind == ProxyKind::Emf {
        return Some(Error::new(ErrorCode::Refused,
            "EMF's loader replaced Kiln's dinput8.dll. Repair Kiln on the Runtime page: Kiln runs EMF mods itself and keeps EMF's loader in a backup, not in the chain.")
            .with_detail(serde_json::json!({ "emfOverProxy": true })));
    }
    if c.kind != ProxyKind::UltimateAsiLoader { return None; }
    if let Err(e) = proxy_chain_slot(game_dir, &c) {
        return Some(Error::new(ErrorCode::Refused, e.message).with_detail(serde_json::json!({ "ualOverProxy": true, "repairBlocked": true })));
    }
    Some(Error::new(ErrorCode::Refused, format!(
        "dinput8.dll is Ultimate ASI Loader again instead of Kiln's loader, so the game would start without Kiln. Another \
         mod manager (Multi DLL Installer, Vortex) likely deployed it again. Repair Kiln on the Runtime page: it puts its \
         loader back and keeps Ultimate ASI Loader running as {ASI_LOADER_NAME}. If that manager deploys it again, press \
         Repair again (Kiln already loads Ultimate ASI Loader)."))
        .with_detail(serde_json::json!({ "ualOverProxy": true })))
}

/// A fresh slot: even identical existing files belong to the player and must survive uninstall.
fn chain_slot(game_dir: &Path, kind: &str) -> Result<String> {
    for i in 1.. {
        let name = if i == 1 { format!("{kind}-dinput8.dll") } else { format!("{kind}-dinput8-{i}.dll") };
        let rel = format!("{}/{name}", crate::paths::game::CHAIN_DIR);
        if !occupied(&game_dir.join(&rel))? { return Ok(rel); }
    }
    unreachable!()
}

/// `kiln/chain/x.dll` -> the chain.ini line (relative to kiln/, backslashes); a game-folder path outside kiln/
/// (`xinput9_1_0.dll`) -> `..\xinput9_1_0.dll`.
fn chain_line(chain_rel: &str) -> String {
    match chain_rel.strip_prefix("kiln/") {
        Some(rest) => rest.replace('/', "\\"),
        None => format!("..\\{}", chain_rel.replace('/', "\\")),
    }
}

/// The file-name word of a chained proxy's kind (`kiln/chain/<word>-dinput8.dll`).
fn chain_word(kind: ProxyKind) -> &'static str {
    match crate::engines::Engine::of_proxy(kind) {
        Some(e) => crate::engines::info(e).word,
        None => "unknown",
    }
}

/// The destination for a displaced loader (and whether it is an existing UAL), or no chain needed.
/// Both Runtime's offer and the transaction itself check the player's actual slots.
fn proxy_chain_slot(game_dir: &Path, class: &ProxyClass) -> Result<Option<(String, bool)>> {
    match class.kind {
        ProxyKind::NotDll => return Err(Error::new(ErrorCode::Refused, format!("{PROXY} is not a 64-bit DLL ({}); move it away first", class.detail.as_deref().unwrap_or_default()))),
        ProxyKind::None | ProxyKind::Kiln | ProxyKind::ShroudForge | ProxyKind::Emf => return Ok(None),
        _ if class.detail.as_deref() == Some("Wine builtin DLL") => return Ok(None),
        _ => {}
    }
    refuse_symlinks(game_dir, "kiln/chain")?;
    let (slot, existing) = if class.kind == ProxyKind::UltimateAsiLoader {
        if let Some(name) = chained_ual(game_dir)? { (name, true) }
        else if occupied(&game_dir.join(ASI_LOADER_NAME))? {
            return Err(Error::new(ErrorCode::Refused, format!("Ultimate ASI Loader (dinput8.dll) can only be chained as {ASI_LOADER_NAME}, and another file has that name; move one of them away first")));
        } else { (ASI_LOADER_NAME.to_owned(), false) }
    } else { (chain_slot(game_dir, chain_word(class.kind))?, false) };
    refuse_symlinks(game_dir, "kiln/chain.ini")?;
    if std::fs::metadata(game_dir.join(crate::paths::game::CHAIN)).is_ok_and(|m| m.len() > MAX_CHAIN_BYTES) {
        return Err(Error::new(ErrorCode::Refused, "chain.ini is over the proxy's size limit; no loader was moved"));
    }
    crate::chain::check_add_chain_entry(game_dir, &chain_line(&slot), existing)?;
    Ok(Some((slot, existing)))
}

fn is_emf_chain_line(install: &GameInstall, base: &Path, shared: bool, line: &str) -> bool {
    if line.starts_with([';', '#']) || line.starts_with("//") { return false; }
    let value = if shared { crate::chain::shared_chain_value(line) }
        else { line.split_once('=').map_or(line, |(_, v)| v.trim_start_matches([' ', '\t'])) };
    if !value.to_ascii_lowercase().ends_with(".dll") { return false; }
    let (path, relative) = crate::chain::game_path(value);
    if shared && (path.starts_with('\\') || path.contains(':') || path.split('\\').any(|s| s == "..")) { return false; }
    let host = if relative { base.join(path.replace('\\', "/")) }
        else if let Ok(p) = crate::winpath::to_host(&path, install) { p } else { return false };
    host.file_name().is_some_and(|n| n.eq_ignore_ascii_case("emf_core.dll")) ||
        (host.is_file() && crate::pe::classify_proxy(&host).is_ok_and(|c| c.kind == ProxyKind::Emf))
}

// Disable entries, not DLLs: commenting preserves the exact player line and is reversible. The transaction
// retains the original bytes too, so a later install failure restores encoding, comments and line endings.
fn disable_emf_chain(install: &GameInstall, steps: &mut Vec<Step>, warnings: &mut Vec<String>) -> Result<()> {
    let game = &install.path;
    for rel in ["kiln/chain.ini", "kiln/chain/once.ini", "dinput8-chain.ini"] {
        let path = game.join(rel);
        // A shared list managed by another tool is not ours to replace. The proxy still checks its entries.
        if path.is_symlink() { continue; }
        refuse_symlinks(game, rel)?;
        // The proxy ignores oversized lists. Never expand or normalize a player's file just to inspect it.
        if !std::fs::metadata(&path).is_ok_and(|m| m.is_file() && m.len() <= MAX_CHAIN_BYTES) { continue; }
        let before = std::fs::read(&path).map_err(io_at(&path, "reading"))?;
        let shared = rel == "dinput8-chain.ini";
        let base = if shared { game.to_path_buf() } else { game.join("kiln") };
        let utf16 = before.starts_with(b"\xff\xfe");
        let stride = if utf16 { 2 } else { 1 };
        let bom = if utf16 { 2 } else if before.starts_with(b"\xef\xbb\xbf") { 3 } else { 0 };
        let prefix = b"; kiln: EMF loader not needed: ";
        let mut after = before[..bom].to_vec();
        let mut rest = &before[bom..];
        let mut section = String::from("chain");
        for raw in crate::chain::decode(&before).split_inclusive('\n') {
            // Locate this line in the original bytes: retain BOM, ANSI bytes and even invalid code units verbatim.
            let end = rest.chunks_exact(stride).position(|c| c == b"\n" || c == b"\n\0").map_or(rest.len(), |n| (n + 1) * stride);
            let line = raw.trim_end_matches(['\r', '\n', ' ', '\t']).trim_start_matches([' ', '\t', '\u{feff}']);
            if let Some(name) = line.strip_prefix('[').and_then(|s| s.strip_suffix(']')) {
                section = name.trim_matches([' ', '\t']).to_ascii_lowercase();
            } else {
                let used = section == "chain" || if shared { section == "emf" } else { section == "profile" || section == "late" };
                if used && is_emf_chain_line(install, &base, shared, line) {
                    for &ch in prefix { after.push(ch); if utf16 { after.push(0); } }
                }
            }
            after.extend_from_slice(&rest[..end]);
            rest = &rest[end..];
        }
        if after.len() > crate::chain::MAX_BYTES {
            warnings.push(format!("{rel}: Left this list unchanged so the other mods can still load. Kiln skips EMF's loader at startup."));
        } else if after.len() != before.len() {
            steps.push(Step::Edited { target: path.clone(), previous: Some(before) });
            crate::config::atomic_write(&path, &after)?;
            warnings.push(format!("{rel}: EMF's own loader is not needed: Kiln runs EMF mods itself. Its entries are commented out; its files are kept."));
        }
    }
    Ok(())
}

/// Never traverse a linked EMF directory, including Windows junctions and other reparse points.
fn emf_content_folder(game: &Path) -> std::result::Result<bool, String> {
    let path = game.join(crate::emf_content::DIR);
    match std::fs::symlink_metadata(&path) {
        Ok(m) if !crate::quick::import_is_link(&m) && m.is_dir() => Ok(true),
        Ok(_) => Err(format!("{}: left as it is (not a real folder, or a link/junction)", path.display())),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(false),
        Err(e) => Err(format!("{}: Kiln could not read it ({e})", path.display())),
    }
}

/// EMF builds the EML mods' content itself unless `[content] mode=off` in emf/emf_core.ini, and Kiln builds it: switched
/// off when the game has EMF's folder (emf_content.rs). `first`: an earlier install's record, kept as it is (it says what
/// was there before Kiln). The record for the receipt. A file Kiln cannot read or write is left as it is with a warning:
/// it is EMF's file, and the install goes on.
fn emf_content_off(game: &Path, first: Option<crate::emf_content::Prior>, steps: &mut Vec<Step>, warnings: &mut Vec<String>,
                   progress: &mut dyn Progress) -> Option<crate::emf_content::Prior> {
    use crate::emf_content::{self as ec, INI};
    match emf_content_folder(game) {
        Ok(true) => {},
        Ok(false) => return first,
        Err(why) => {
            warnings.push(format!("{why}; EMF may still build EML mod content next to Kiln."));
            return first;
        }
    }
    let path = game.join(INI);
    let before = match std::fs::symlink_metadata(&path) {
        Ok(m) if !crate::quick::import_is_link(&m) && m.is_file() && m.len() <= ec::MAX_BYTES => match std::fs::read(&path) {
            Ok(b) => Some(b),
            Err(e) => {
                warnings.push(format!("{INI}: Kiln could not read it ({e}), so EMF may still build EML mod content next to Kiln."));
                return first;
            }
        },
        Ok(_) => {
            warnings.push(format!("{INI}: Left it as it is (a link, a folder or a large file), so EMF may still build EML mod content next to Kiln."));
            return first;
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
        Err(e) => {
            warnings.push(format!("{INI}: Kiln could not read it ({e}), so EMF may still build EML mod content next to Kiln."));
            return first;
        }
    };
    let (after, prior) = ec::switch_off(before.as_deref());
    if let Some(bytes) = after {
        if let Err(e) = crate::config::atomic_write(&path, &bytes) {
            warnings.push(format!("{INI}: {}. EMF may still build EML mod content next to Kiln.", e.message));
            return first;
        }
        steps.push(Step::Edited { target: path, previous: before });
        let record = first.as_ref().unwrap_or(&prior);
        progress.report(None, &format!("{INI}: switched EMF's own content building off ([content] mode=off, was {}): Kiln \
            builds the EML mods' content. Uninstalling Kiln puts back {}.", ec::describe(&prior), ec::describe(record)));
    }
    Some(first.unwrap_or(prior))
}

/// Uninstall: EMF's own content building as it was before Kiln (emf_content.rs), unless the player changed it since.
/// What happened, for the log; Err: a file Kiln could not write (a warning for the player).
fn emf_content_put_back(game: &Path, prior: &crate::emf_content::Prior) -> std::result::Result<Option<String>, String> {
    use crate::emf_content::{self as ec, INI, PutBack};
    match emf_content_folder(game) {
        Ok(true) => {},
        Ok(false) => return Ok(None), // the player removed the directory
        Err(why) => return Ok(Some(why)),
    }
    let path = game.join(INI);
    let now = match std::fs::symlink_metadata(&path) {
        Ok(m) if !crate::quick::import_is_link(&m) && m.is_file() && m.len() <= ec::MAX_BYTES => Some(std::fs::read(&path).map_err(|e| format!("{INI}: Kiln could not read it ({e})"))?),
        Ok(_) => return Ok(Some(format!("{INI}: left as it is (a link, a folder or a large file)"))),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
        Err(e) => return Err(format!("{INI}: Kiln could not read it ({e})")),
    };
    let what = format!("{INI}: put EMF's own content building back as it was before Kiln ({})", ec::describe(prior));
    match ec::put_back(now.as_deref(), prior) {
        PutBack::Nothing => Ok(None),
        PutBack::Keep(why) => Ok(Some(why)),
        PutBack::Write(bytes) => crate::config::atomic_write(&path, &bytes).map(|_| Some(what)).map_err(|e| e.message),
        PutBack::Remove => std::fs::remove_file(&path).map(|_| Some(what)).map_err(|e| format!("{INI}: Kiln could not remove it ({e})")),
    }
}

/// Installs or upgrades (an existing receipt: deletes obsolete files only when unchanged).
pub fn install(dirs: &DataDirs, install: &GameInstall, bundle: &Path, options: &InstallOptions,
               progress: &mut dyn Progress) -> Result<InstallReceipt> {
    install_report(dirs, install, bundle, options, progress).map(|(r, _)| r)
}

/// `install`, with what it backed up besides the receipt (hand-changed Kiln files).
pub fn install_report(dirs: &DataDirs, install: &GameInstall, bundle: &Path, options: &InstallOptions,
                      progress: &mut dyn Progress) -> Result<(InstallReceipt, InstallReport)> {
    install_report_adding(dirs, install, bundle, options, &[], progress)
}

/// Install while adding named parts to the automatic selection (e.g. `deploy --samples`). This is not an
/// explicit replacement of the player's selection: only the named additions clear earlier opt-outs.
pub fn install_adding(dirs: &DataDirs, install: &GameInstall, bundle: &Path, options: &InstallOptions,
                      additions: &[String], progress: &mut dyn Progress) -> Result<InstallReceipt> {
    install_report_adding(dirs, install, bundle, options, additions, progress).map(|(r, _)| r)
}

fn install_report_adding(dirs: &DataDirs, install: &GameInstall, bundle: &Path, options: &InstallOptions,
                         additions: &[String], progress: &mut dyn Progress) -> Result<(InstallReceipt, InstallReport)> {
    let game_dir = install.path.as_path();
    let exe = game_dir.join(&install.exe);
    if !exe.is_file() {
        return Err(Error::not_found(format!("{} has no {}", game_dir.display(), install.exe)));
    }
    let side = side_of(install);
    let expected_exe = match side {
        RunSide::Server => "enshrouded_server.exe",
        RunSide::Client => "enshrouded.exe",
    };
    if !install.exe.eq_ignore_ascii_case(expected_exe) {
        return Err(Error::invalid(format!("a {} install runs {expected_exe}, not {}", side_name(side), install.exe)));
    }
    refuse_busy(install)?;
    refuse_symlinks(game_dir, "kiln/.install.lock")?;
    // A repair/upgrade of an existing client must not replace the runtime under a modded start. Keep the
    // installer lock's existing conflict semantics; a fresh install need not create a cook lock in an empty game.
    let existing_client = side == RunSide::Client && game_dir.join(crate::paths::game::KILN).is_dir();
    let _lock = InstallLock::take(game_dir)?;
    let _start = if existing_client { crate::state::lock_game(game_dir, std::time::Duration::ZERO, &|| false)? } else { None };
    progress.report(Some(0.0), "verifying the bundle");
    let manifest = crate::bundle::verify_checked(bundle, options.checked.as_deref(), progress)?;
    // the zip's sha256 for the receipt; none for an unpacked bundle folder (bundle::zip_sha256)
    let bundle_sha = crate::bundle::zip_sha256(bundle)?;
    let old = read_receipt(game_dir)?;
    if let Some(r) = &old {
        for p in receipt_paths(r) { refuse_symlinks(game_dir, p)?; }
    }
    if let Some(o) = &old
        && o.side != side
    {
        return Err(Error::new(ErrorCode::Conflict, format!("the receipt says {} side, this is a {} install", side_name(o.side), side_name(side))));
    }
    let mut choice = if let Some(issue) = options.greeneye {
        if options.components.is_some() || !options.without.is_empty() || !options.add.is_empty() || !additions.is_empty() || options.switch_from_shroudforge {
            return Err(Error::invalid("GreenEye support must be confirmed separately from other runtime changes."));
        }
        greeneye_choice(game_dir, old.as_ref(), &manifest, bundle_sha.as_deref(), issue)?
    } else {
        resolve_choice(&manifest, side, old.as_ref(), options.components.as_deref(), &options.without)?
    };
    let additions: Vec<String> = additions.iter().chain(&options.add).cloned().collect();
    let additions = &additions[..];
    if !additions.is_empty() {
        choice.components.extend_from_slice(additions);
        choice.components = select_components(&manifest, side, Some(&choice.components))?;
        choice.deselected.retain(|c| !additions.contains(c));
    }
    let files = plan(&manifest, side, Some(&choice.components))?;
    // a part's Kiln mod folder the receipt does not own yet (kiln/mods/kiln-admin on a client): only a copy of that same
    // mod is taken over; a player's own mod that happens to use the folder name is never overwritten (0.2.0-dev.32.37)
    crate::runtime_parts::refuse_foreign_folders(game_dir, bundle, &manifest, &files, old.as_ref())?;
    for f in &files {
        let low = f.path.to_ascii_lowercase();
        if (crate::engines::is_proxy_name(&low) && low != PROXY)
            || low.starts_with("kiln/chain/") || low.starts_with("kiln/backups/")
            || low.starts_with("kiln/.install") || low.starts_with("kiln/.staging-")
            || (low == "kiln/chain.ini" && !f.config)
        {
            return Err(Error::new(ErrorCode::Refused, format!("a runtime cannot own {}: other proxy slots and installer recovery paths are reserved", f.path)));
        }
    }
    for rel in files.iter().map(|f| f.path.as_str()).chain(["kiln/chain", "kiln/backups", "kiln/chain.ini", "kiln/.install.json"]) {
        refuse_symlinks(game_dir, rel)?;
    }
    if !files.iter().any(|f| f.path == PROXY) {
        return Err(Error::invalid(format!("the selected components have no {PROXY}; select core")));
    }
    let kiln = game_dir.join(crate::paths::game::KILN);
    std::fs::create_dir_all(&kiln).map_err(io_at(&kiln, "creating"))?;
    clean_stale_staging(&kiln);
    let staging = kiln.join(format!(".staging-{}", rand_suffix()?));
    let result = if let Some(issue) = options.greeneye {
        let old = old.ok_or_else(|| Error::new(ErrorCode::Conflict, "GreenEye support or the matching runtime changed. Check Runtime and try again."))?;
        let res = install_greeneye_staged(dirs, install, bundle, &manifest, &choice, &files, old, issue, &staging, progress);
        if res.is_ok() || !has_previous(&staging) { let _ = std::fs::remove_dir_all(&staging); }
        res
    } else {
        // engine profiles a build pack landed in Kiln's catalogs go first, so the release never meets one as a foreign
        // file, and come back after it when the pack still stands in (buildpacks::land; since 0.2.0-dev.32.15)
        for l in crate::buildpacks::unland_all(game_dir) { progress.report(None, &l); }
        let res = install_staged(dirs, install, bundle, bundle_sha.as_deref(), &manifest, &choice, &files, old, options, &staging, progress);
        if res.is_ok() || !has_previous(&staging) { let _ = std::fs::remove_dir_all(&staging); }
        if let (Ok(Some(r)), Ok(sha)) = (read_receipt(game_dir), crate::filecache::sha256(&exe)) {
            for l in crate::buildpacks::land(game_dir, side_name(side), &sha.to_ascii_lowercase(), &r.runtime.version) { progress.report(None, &l); }
        }
        res
    };
    // a failed or canceled install over a folder an earlier one left half installed leaves it so (undone, it is as it
    // was): said with the failure, as Play refuses until an install goes through (half_refusal). Under the install lock,
    // so the mark is no other install's that is running.
    result.map_err(|e| offer_without(started_meanwhile(install, e), &files))
        .map_err(|e| if !is_half_installed(&e) && half_refusal(game_dir).is_some() { half_installed(e) } else { e })
}

/// A file Windows refused ([`crate::blocked`]) while the game runs: the game started during the install and may be
/// what holds it, so it is no antivirus hint but the game's own case, with the installer's words after it.
fn started_meanwhile(install: &GameInstall, e: Error) -> Error {
    let Some(b) = crate::blocked::of(&e) else { return e };
    match crate::proc::find_game(install) {
        Ok(Some(p)) => {
            let running = Error::new(ErrorCode::GameRunning, format!("{} started during the install and may hold {}; quit it and install again ({})", install.exe, b.path, e.message))
                .with_detail(serde_json::json!({ "pid": p.pid }));
            if is_half_installed(&e) { half_installed(running) } else { running }
        }
        _ => e,
    }
}

/// Narrow transaction for a confirmed GreenEye-only install/repair. Extracts, places and verifies only the
/// GreenEye support file(s), never mutating configs, chain.ini, EMF settings, ShroudForge helpers or other parts.
#[allow(clippy::too_many_arguments)]
fn install_greeneye_staged(dirs: &DataDirs, install: &GameInstall, bundle: &Path, manifest: &RuntimeManifest,
                           choice: &ComponentChoice, files: &[RuntimeFile], old: InstallReceipt, issue: GreeneyeIssue,
                           staging: &Path, progress: &mut dyn Progress) -> Result<(InstallReceipt, InstallReport)> {
    let game_dir = install.path.as_path();
    let target_files: Vec<RuntimeFile> = files
        .iter()
        .filter(|f| !f.config && (f.path.eq_ignore_ascii_case(GREENEYE_DLL) || f.component == GREENEYE_PART))
        .cloned()
        .collect();
    if !target_files.iter().any(|f| f.path.eq_ignore_ascii_case(GREENEYE_DLL)) {
        return Err(Error::new(ErrorCode::Conflict, "GreenEye support or the matching runtime changed. Check Runtime and try again."));
    }
    let new_dir = staging.join("new");
    let prev_dir = staging.join("previous");
    progress.report(Some(0.3), "staging GreenEye support");
    crate::bundle::extract(bundle, &target_files, &new_dir, progress)?;
    if progress.canceled() {
        return Err(Error::new(ErrorCode::Canceled, "canceled"));
    }
    let now = now_unix();
    let backup_name = format!("install-{}-{}", ts_compact(now), rand_suffix()?);
    let backup_rel = format!("{}/{backup_name}", crate::paths::game::BACKUPS);
    let mirror = dirs.backups().join("install").join(&old.install_id).join(&backup_name);
    let old_files: std::collections::BTreeMap<&str, &ReceiptFile> =
        old.files.iter().map(|f| (f.path.as_str(), f)).collect();
    let mut steps: Vec<Step> = Vec::new();
    let mut changed_backed_up: Vec<String> = Vec::new();

    let mark = changing(game_dir)?;
    let outcome: Result<()> = (|| {
        for f in &target_files {
            if progress.canceled() {
                return Err(Error::new(ErrorCode::Canceled, "canceled"));
            }
            let target = game_dir.join(&f.path);
            let current = match crate::hash::sha256_file_io(&target) {
                Ok(bytes) => Some(bytes),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
                Err(e) => return Err(crate::blocked::io_at(&target, "reading", &f.path)(e)),
            };
            if let Some((h, _)) = &current {
                let ours = old_files.contains_key(f.path.as_str());
                if !ours {
                    return Err(Error::new(ErrorCode::Conflict, "GreenEye support or the matching runtime changed. Check Runtime and try again."));
                }
                if *h != f.sha256 {
                    let b = copy_into_backup(game_dir, &backup_rel, &f.path, Some(&mirror))?;
                    progress.report(None, &format!("{} was changed since the last install; the changed file is in {b}", f.path));
                    changed_backed_up.push(f.path.clone());
                } else {
                    continue;
                }
            }
            if let Some(p) = target.parent() {
                std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
            }
            let previous = if current.is_some() {
                let hold = prev_dir.join(&f.path);
                if let Some(p) = hold.parent() {
                    std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
                }
                std::fs::rename(&target, &hold).map_err(crate::blocked::io_at(&target, "moving aside", &f.path))?;
                Some(hold)
            } else {
                None
            };
            let src = new_dir.join(&f.path);
            if let Err(e) = std::fs::rename(&src, &target) {
                let e = crate::blocked::io_at(&target, "installing", &f.path)(e);
                // the old file goes back with the rest, and the undo says so when it cannot
                steps.extend(previous.map(|to| Step::Moved { from: target, to }));
                return Err(e);
            }
            steps.push(Step::Placed { target, previous });
            progress.report(Some(0.8), &format!("installed {}", f.path));
        }
        progress.report(Some(0.9), "checking GreenEye support");
        verify_tree(game_dir, &target_files)
    })();
    if let Err(e) = outcome {
        return Err(rollback_error(&mark, steps, e, staging));
    }

    let finish = (|| {
        let mut receipt = old.clone();
        receipt.updated = Some(rfc3339(now));
        if issue == GreeneyeIssue::Off {
            receipt.runtime.components = choice.components.clone();
            receipt.runtime.deselected = Some(choice.deselected.clone());
            for f in &target_files {
                if !old_files.contains_key(f.path.as_str()) {
                    receipt.files.push(ReceiptFile {
                        path: f.path.clone(),
                        sha256: f.sha256.clone(),
                        size: Some(f.size),
                        component: Some(f.component.clone()),
                        config: false,
                    });
                }
            }
        }
        crate::util::write_json_atomic(&game_dir.join(crate::paths::game::RECEIPT), &receipt)?;
        write_record(dirs, install, &receipt);
        progress.report(Some(1.0), &format!("GreenEye support is ready for Kiln {}", manifest.version));
        let backup = mirror.is_dir().then(|| mirror.to_string_lossy().into_owned());
        Ok((receipt, InstallReport { changed_backed_up, backup, restored_shroudforge: Vec::new(), warnings: Vec::new() }))
    })();
    match finish {
        Ok(r) => {
            mark.part_done();
            Ok(r)
        }
        Err(e) => Err(rollback_error(&mark, steps, e, staging)),
    }
}

#[allow(clippy::too_many_arguments)]
fn install_staged(dirs: &DataDirs, install: &GameInstall, bundle: &Path, bundle_sha: Option<&str>, manifest: &RuntimeManifest,
                  choice: &ComponentChoice, files: &[RuntimeFile], old: Option<InstallReceipt>, options: &InstallOptions,
                  staging: &Path, progress: &mut dyn Progress) -> Result<(InstallReceipt, InstallReport)> {
    let game_dir = install.path.as_path();
    let side = side_of(install);
    let new_dir = staging.join("new");
    let prev_dir = staging.join("previous");
    progress.report(Some(0.3), "staging");
    crate::bundle::extract(bundle, files, &new_dir, progress)?;
    if progress.canceled() {
        return Err(Error::new(ErrorCode::Canceled, "canceled"));
    }
    let now = now_unix();
    // the id stays what the folder had: the receipt's, else the install's path-derived UUID (game::install_id_for)
    let install_id = match &old {
        Some(o) => o.install_id.clone(),
        None if crate::game::is_uuid(&install.id) => install.id.clone(),
        None => crate::game::path_install_id(&install.path),
    };
    let backup_name = format!("install-{}-{}", ts_compact(now), rand_suffix()?);
    let backup_rel = format!("{}/{backup_name}", crate::paths::game::BACKUPS);
    let mirror = dirs.backups().join("install").join(&install_id).join(&backup_name);
    let old_files: std::collections::BTreeMap<&str, &ReceiptFile> =
        old.iter().flat_map(|o| o.files.iter()).map(|f| (f.path.as_str(), f)).collect();
    let mut replaced: Vec<ReplacedFile> = old.as_ref().map(|o| o.replaced.clone()).unwrap_or_default();
    let mut steps: Vec<Step> = Vec::new();
    let mut changed_backed_up: Vec<String> = Vec::new();
    let mut restored_shroudforge = Vec::new();
    let mut warnings = Vec::new();
    let mut emf_content = old.as_ref().and_then(|o| o.emf_content.clone());

    let mark = changing(game_dir)?;
    let outcome: Result<()> = (|| {
        disable_emf_chain(install, &mut steps, &mut warnings)?;
        emf_content = emf_content_off(game_dir, emf_content.take(), &mut steps, &mut warnings, progress);
        // Older switch-from-SF installs displaced all three DLLs. Restore only missing helpers with proven original
        // hashes. Never chain them or overwrite a helper the player has since installed. This is a courtesy for files
        // Kiln does not own: only while ShroudForge itself is still in the game folder, and a backup that is gone is a
        // warning, never a refused install.
        let sf_installed = crate::shroudforge::detect(game_dir).is_some();
        for rel in ["dbghelp.dll", "winmm.dll"] {
            let Some(r) = replaced.iter().find(|r| r.path == rel) else { continue };
            if r.class != Some(ReplacedClass::ShroudForge) || r.action != ReplacedAction::BackedUp || !sf_installed { continue; }
            let target = game_dir.join(rel);
            if occupied(&target)? {
                if file_sha(&target).is_none_or(|(h, _)| h != r.sha256) {
                    warnings.push(format!("Kept current {rel}; it differs from the previous ShroudForge helper. The original remains in {}.", r.backup.as_deref().unwrap_or("the install backup")));
                }
                continue;
            }
            // the backup in the game folder, else the second copy every install backup has in the launcher's data folder
            let good = |p: &Path| file_sha(p).is_some_and(|(h, _)| h == r.sha256);
            let copies = r.backup.as_ref().map(|b| {
                let mirrored = b.strip_prefix(&format!("{}/", crate::paths::game::BACKUPS))
                    .map(|rest| dirs.backups().join("install").join(&install_id).join(rest));
                [Some(game_dir.join(b)), mirrored]
            });
            let Some(backup) = copies.into_iter().flatten().flatten().find(|p| good(p)) else {
                warnings.push(format!("Did not restore ShroudForge's {rel}: its backup {} is missing or changed, and the launcher's backups hold no copy either. Reinstall ShroudForge if you need it.",
                    r.backup.as_deref().unwrap_or("(none recorded)")));
                continue;
            };
            copy_new(&backup, &target, rel)?;
            steps.push(Step::Placed { target: target.clone(), previous: None });
            if file_sha(&target).is_none_or(|(h, _)| h != r.sha256) {
                return Err(Error::new(ErrorCode::HashMismatch, format!("recovered ShroudForge {rel} does not match its original")));
            }
            restored_shroudforge.push(rel.to_owned());
            progress.report(None, &format!("restored {rel} from the earlier switch-from-ShroudForge backup"));
        }
        // 1. dinput8.dll: what is there now decides (case-insensitively on POSIX so DINPUT8.DLL is never duplicated)
        let pre_inventory = crate::mixed_inventory::inspect_game(game_dir, old.as_ref(), None);
        let (proxy_path, proxy_name) = match find_proxy_on_disk(game_dir) {
            ProxyOnDisk::Missing => (game_dir.join(PROXY), PROXY.to_string()),
            ProxyOnDisk::Single(p, name) => {
                refuse_symlinks(game_dir, &name)?;
                (p, name)
            }
            ProxyOnDisk::Collision(names) => {
                return Err(Error::new(
                    ErrorCode::Refused,
                    format!(
                        "two files match one Windows proxy slot ({}); remove or move the extra copy before installing",
                        names.join(" and ")
                    ),
                ));
            }
        };
        let class = crate::pe::classify_proxy(&proxy_path)?;
        let ours = class.sha256.as_deref().is_some_and(|h| old_files.get(PROXY).is_some_and(|f| f.sha256 == h));
        // (KR-NXM5) Ultimate ASI Loader at dinput8.dll while its chained copy is already under xinput9_1_0.dll: an
        // earlier install chained it there and another mod manager (Multi DLL Installer, Vortex) wrote it back over
        // Kiln's proxy, or the player put both there
        let chain = if ours { None } else { proxy_chain_slot(game_dir, &class)? };
        match class.kind {
            ProxyKind::None => {}
            _ if ours => {} // our previous install: replaced below like every receipt file
            ProxyKind::UltimateAsiLoader if matches!(chain, Some((_, true))) => {
                // never refused: the newer copy (by file version; the chained one when that does not tell) runs as
                // xinput9_1_0.dll, the other goes to this install's backup, Kiln's proxy becomes dinput8.dll below
                let (slot_rel, _) = chain.expect("checked");
                let slot = game_dir.join(&slot_rel);
                let chain_path = game_dir.join(crate::paths::game::CHAIN);
                let (sha_d, size_d) = file_sha(&proxy_path).ok_or_else(|| Error::not_found(format!("{} vanished", proxy_path.display())))?;
                let (sha_x, size_x) = file_sha(&slot).ok_or_else(|| Error::not_found(format!("{} vanished", slot.display())))?;
                let (ver_d, ver_x) = (ual_version(&proxy_path), ual_version(&slot));
                let proxy_newer = sha_d != sha_x && match (&ver_d, &ver_x) {
                    (Some(d), Some(x)) => crate::bundle::compare_versions(d, x) == std::cmp::Ordering::Greater,
                    (Some(_), None) => true,
                    _ => false,
                };
                let backup_d = copy_into_backup(game_dir, &backup_rel, &proxy_name, Some(&mirror))?;
                std::fs::create_dir_all(&prev_dir).map_err(io_at(&prev_dir, "creating"))?;
                let ver = |v: &Option<String>| v.as_ref().map(|v| format!(" {v}")).unwrap_or_default();
                // (31.25 review) an installed Kiln's proxy came back; a first install (the launcher offered Install, not
                // Repair) puts nothing back. What to do next time: Repair again, never "turn off the other manager's
                // deployment" (a Vortex purge could then delete what is by then Kiln's dinput8.dll, and Multi DLL Installer
                // may have no such switch)
                let put = if old.is_some() { "Kiln put its loader back as dinput8.dll" } else { "Kiln installed its loader as dinput8.dll" };
                let again = "Another mod manager (Multi DLL Installer, Vortex) likely deployed it there; if it does so again, press \
                    Repair on the Runtime page again (Kiln already loads Ultimate ASI Loader).";
                let note = if proxy_newer {
                    // the newer copy takes the chained name; the older chained copy goes to the backup
                    let backup_x = copy_into_backup(game_dir, &backup_rel, &slot_rel, Some(&mirror))?;
                    let hold = prev_dir.join(&slot_rel);
                    std::fs::rename(&slot, &hold).map_err(io_at(&slot, "moving"))?;
                    steps.push(Step::Moved { from: slot.clone(), to: hold });
                    copy_new(&proxy_path, &slot, &slot_rel)?;
                    if let Err(e) = std::fs::remove_file(&proxy_path) {
                        let _ = std::fs::remove_file(&slot);
                        return Err(io_at(&proxy_path, "moving the proxy from")(e));
                    }
                    steps.push(Step::Moved { from: proxy_path.clone(), to: slot.clone() });
                    // an earlier install's record of the chained copy now names the newer bytes, so uninstall puts the
                    // newer one back as dinput8.dll; without one, both originals are recorded (uninstall restores both)
                    let first = replaced.iter().position(|r| r.path == PROXY);
                    let kilns = first.filter(|&i| {
                        let r = &replaced[i];
                        r.action == ReplacedAction::Chained && r.sha256 == sha_x
                            && r.chain_path.as_deref().is_some_and(|c| c.eq_ignore_ascii_case(&slot_rel))
                    });
                    match kilns {
                        Some(i) => {
                            let r = &mut replaced[i];
                            r.sha256 = sha_d.clone();
                            r.size = Some(size_d);
                            r.backup = Some(backup_d.clone());
                        }
                        None => {
                            replaced.push(ReplacedFile {
                                path: PROXY.into(),
                                sha256: sha_d.clone(),
                                size: Some(size_d),
                                class: Some(ReplacedClass::Unknown),
                                action: ReplacedAction::Chained,
                                chain_path: Some(slot_rel.clone()),
                                backup: Some(backup_d.clone()),
                                engine: Some(ProxyKind::UltimateAsiLoader),
                            });
                            replaced.push(ReplacedFile {
                                path: slot_rel.clone(),
                                sha256: sha_x.clone(),
                                size: Some(size_x),
                                class: Some(ReplacedClass::Unknown),
                                action: ReplacedAction::Replaced,
                                chain_path: None,
                                backup: Some(backup_x.clone()),
                                engine: Some(ProxyKind::UltimateAsiLoader),
                            });
                        }
                    }
                    format!("{put} and moved the second copy of Ultimate ASI Loader to {backup_x}: the newer copy{} from \
                        dinput8.dll now runs as {slot_rel} in place of the older{}. {again}", ver(&ver_d), ver(&ver_x))
                } else {
                    let hold = prev_dir.join(&proxy_name);
                    std::fs::rename(&proxy_path, &hold).map_err(io_at(&proxy_path, "moving"))?;
                    steps.push(Step::Moved { from: proxy_path.clone(), to: hold });
                    replaced.push(ReplacedFile {
                        path: PROXY.into(),
                        sha256: sha_d.clone(),
                        size: Some(size_d),
                        class: Some(ReplacedClass::Unknown),
                        action: ReplacedAction::BackedUp,
                        chain_path: None,
                        backup: Some(backup_d.clone()),
                        engine: Some(ProxyKind::UltimateAsiLoader),
                    });
                    let which = match (&ver_d, &ver_x) {
                        _ if sha_d == sha_x => String::new(),
                        (Some(d), Some(x)) if d == x => format!(" (the same version as the one running as {slot_rel}, other bytes)"),
                        (Some(_), Some(x)) => format!(" (older than the {x} running as {slot_rel})"),
                        _ => format!(" (not known to be newer than the one running as {slot_rel})"),
                    };
                    format!("{put} and moved the second copy of Ultimate ASI Loader{}{which} to {backup_d}; Ultimate ASI \
                        Loader keeps running as {slot_rel}. {again}", ver(&ver_d))
                };
                // the kept copy is loaded by Kiln's proxy (already so when an earlier install chained it)
                let previous = match std::fs::read(&chain_path) {
                    Ok(b) => Some(b),
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
                    Err(e) => return Err(io_at(&chain_path, "reading")(e)),
                };
                let line = chain_line(&slot_rel);
                if !crate::chain::read(game_dir)?.chain.iter().any(|e| e.path.eq_ignore_ascii_case(&line)) {
                    if crate::chain::read(game_dir)?.chain.len() >= crate::chain::MAX_ENTRIES {
                        return Err(Error::new(ErrorCode::Refused, "chain.ini is at the proxy's entry limit; Ultimate ASI Loader could not be chained"));
                    }
                    steps.push(Step::Edited { target: chain_path.clone(), previous });
                    crate::chain::add_chain_entry(game_dir, &line)?;
                    if std::fs::metadata(&chain_path).map_err(io_at(game_dir, "reading chain.ini"))?.len() > MAX_CHAIN_BYTES {
                        return Err(Error::new(ErrorCode::Refused, "adding Ultimate ASI Loader would exceed the proxy's chain.ini size limit"));
                    }
                }
                warnings.push(note); // said in the log with the other warnings once the install worked
            }
            ProxyKind::Emf => {
                let backup = copy_into_backup(game_dir, &backup_rel, &proxy_name, Some(&mirror))?;
                replaced.push(ReplacedFile {
                    path: PROXY.into(), sha256: class.sha256.clone().unwrap_or_default(), size: class.size,
                    class: Some(ReplacedClass::Emf), action: ReplacedAction::BackedUp,
                    chain_path: None, backup: Some(backup), engine: Some(ProxyKind::Emf),
                });
                warnings.push("EMF's own loader is not needed: Kiln runs EMF mods itself. Its files are kept in the install backup.".into());
            }
            ProxyKind::Kiln => {
                let backup = copy_into_backup(game_dir, &backup_rel, &proxy_name, Some(&mirror))?;
                replaced.push(ReplacedFile {
                    path: PROXY.into(),
                    sha256: class.sha256.clone().unwrap_or_default(),
                    size: class.size,
                    class: Some(ReplacedClass::Kiln),
                    action: ReplacedAction::Replaced,
                    chain_path: None,
                    backup: Some(backup),
                    engine: Some(ProxyKind::Kiln),
                });
            }
            ProxyKind::ShroudForge => {
                if !options.switch_from_shroudforge {
                    return Err(Error::new(
                        ErrorCode::Refused,
                        "ShroudForge's mod loader is installed (dinput8.dll); choose \"switch from ShroudForge\" to move it to a \
                         backup (it is never chained with Kiln)",
                    )
                    .with_detail(serde_json::json!({ "detail": class.detail })));
                }
                // only ShroudForge's dinput8.dll: Kiln's proxy takes that name. Its dbghelp.dll, winmm.dll and
                // shroudforge/ stay (Kiln's ShroudForge plugin drives the installed runtime; its repair check only
                // looks for the files)
                let (sha, size) = file_sha(&proxy_path).ok_or_else(|| Error::not_found(format!("{} vanished", proxy_path.display())))?;
                let backup = copy_into_backup(game_dir, &backup_rel, &proxy_name, Some(&mirror))?;
                let hold = prev_dir.join(&proxy_name);
                std::fs::create_dir_all(&prev_dir).map_err(io_at(&prev_dir, "creating"))?;
                std::fs::rename(&proxy_path, &hold).map_err(io_at(&proxy_path, "moving"))?;
                steps.push(Step::Moved { from: proxy_path.clone(), to: hold });
                replaced.push(ReplacedFile {
                    path: PROXY.into(),
                    sha256: sha,
                    size: Some(size),
                    class: Some(ReplacedClass::ShroudForge),
                    action: ReplacedAction::BackedUp,
                    chain_path: None,
                    backup: Some(backup),
                    engine: Some(ProxyKind::ShroudForge),
                });
            }
            _ if chain.is_some() => {
                let (chain_rel, _) = chain.expect("checked");
                let sha = class.sha256.clone().unwrap_or_default();
                let chain_path = game_dir.join(crate::paths::game::CHAIN);
                let backup = copy_into_backup(game_dir, &backup_rel, &proxy_name, Some(&mirror))?;
                let dst = game_dir.join(&chain_rel);
                if let Some(p) = dst.parent() {
                    std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
                }
                // create_new prevents a race from replacing a file that appeared after slot selection.
                copy_new(&proxy_path, &dst, &chain_rel)?;
                if let Err(e) = std::fs::remove_file(&proxy_path) {
                    let _ = std::fs::remove_file(&dst);
                    return Err(io_at(&proxy_path, "moving the proxy from")(e));
                }
                steps.push(Step::Moved { from: proxy_path.clone(), to: dst });
                let line = chain_line(&chain_rel);
                let previous = match std::fs::read(&chain_path) {
                    Ok(b) => Some(b),
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
                    Err(e) => return Err(io_at(&chain_path, "reading")(e)),
                };
                steps.push(Step::Edited { target: chain_path, previous });
                crate::chain::add_chain_entry(game_dir, &line)?;
                if std::fs::metadata(game_dir.join(crate::paths::game::CHAIN)).map_err(io_at(game_dir, "reading chain.ini"))?.len() > MAX_CHAIN_BYTES {
                    return Err(Error::new(ErrorCode::Refused, "adding this loader would exceed the proxy's chain.ini size limit"));
                }
                replaced.push(ReplacedFile {
                    path: PROXY.into(),
                    sha256: sha,
                    size: class.size,
                    class: Some(if class.kind == ProxyKind::Emf { ReplacedClass::Emf } else { ReplacedClass::Unknown }),
                    action: ReplacedAction::Chained,
                    chain_path: Some(chain_rel),
                    backup: Some(backup),
                    engine: crate::engines::Engine::of_proxy(class.kind).map(|_| class.kind),
                });
            }
            _ => {
                // a Wine builtin copied into the folder: kept in the backup, never chained
                let backup = copy_into_backup(game_dir, &backup_rel, &proxy_name, Some(&mirror))?;
                replaced.push(ReplacedFile {
                    path: PROXY.into(),
                    sha256: class.sha256.clone().unwrap_or_default(),
                    size: class.size,
                    class: Some(ReplacedClass::File),
                    action: ReplacedAction::BackedUp,
                    chain_path: None,
                    backup: Some(backup),
                    engine: None,
                });
            }
        }
        // On case-sensitive filesystems, ensure a case-variant proxy (e.g. DINPUT8.DLL) is never left beside dinput8.dll.
        if proxy_name != PROXY && std::fs::symlink_metadata(&proxy_path).is_ok() {
            std::fs::create_dir_all(&prev_dir).map_err(io_at(&prev_dir, "creating"))?;
            let hold = prev_dir.join(&proxy_name);
            std::fs::rename(&proxy_path, &hold).map_err(io_at(&proxy_path, "moving"))?;
            steps.push(Step::Moved { from: proxy_path.clone(), to: hold });
        }
        if pre_inventory.layout == crate::mixed_inventory::DistributionLayout::MixedReplacement
            && !matches!(class.kind, ProxyKind::None | ProxyKind::Kiln)
            && !ours
        {
            let paired: Vec<&str> = pre_inventory
                .components
                .iter()
                .filter(|c| {
                    c.role == crate::mixed_inventory::ComponentRole::NativeProxy
                        && !c.path.contains('/')
                        && !c.filename.eq_ignore_ascii_case(PROXY)
                        && c.owner != crate::mixed_inventory::FileOwner::KilnGameFile
                        && c.group.as_deref().is_some_and(|g| g.starts_with("mixed-native:"))
                })
                .map(|c| c.filename.as_str())
                .collect();
            if !paired.is_empty() {
                let msg = if old.is_some() {
                    format!(
                        "Kiln restored its own dinput8.dll and moved the replaced {proxy_name}, while {} stayed in the game folder. Repairing Kiln restores Kiln's loader, but repair alone does not establish that an editor works through chaining.",
                        paired.join(", ")
                    )
                } else {
                    format!(
                        "Kiln installed its own dinput8.dll and moved the replaced {proxy_name}, while {} stayed in the game folder. Installing Kiln puts Kiln's loader in place, but installing Kiln alone does not establish that an editor works through chaining.",
                        paired.join(", ")
                    )
                };
                warnings.push(msg);
            }
        }
        // every other loader under its own proxy name is left in place, said once
        for slot in crate::engines::scan_proxies(game_dir).iter().filter(|s| !s.name.eq_ignore_ascii_case(PROXY)) {
            if let Some(e) = crate::engines::Engine::of_proxy(slot.class.kind) {
                let detail = if e == crate::engines::Engine::EmlR { "stays in place" } else { "stays in place and keeps running next to Kiln" };
                progress.report(None, &format!("{} ({}) {detail}", slot.name, e.name()));
            }
        }
        // 2. every other file, dinput8.dll last. Every path that existed before is recorded: identical bytes (and
        // config files, never touched) as `adopted`, other bytes backed up as `replaced`; uninstall keeps or restores
        // them, and removes only files that did not exist.
        let mut order: Vec<&RuntimeFile> = files.iter().filter(|f| f.path != PROXY).collect();
        order.extend(files.iter().filter(|f| f.path == PROXY));
        let total = order.len().max(1);
        for (i, f) in order.iter().enumerate() {
            if progress.canceled() {
                return Err(Error::new(ErrorCode::Canceled, "canceled"));
            }
            let target = game_dir.join(&f.path);
            // Only NotFound means there is nothing to preserve. On Unix a rename can replace
            // an unreadable file in a writable directory, bypassing the backup entirely.
            let current = match crate::hash::sha256_file_io(&target) {
                Ok(bytes) => Some(bytes),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
                Err(e) => return Err(crate::blocked::io_at(&target, "reading", &f.path)(e)),
            };
            if let Some((h, size)) = &current {
                // ours = the previous install brought it (it was not there before); tracked = still its bytes
                let ours = old_files.contains_key(f.path.as_str());
                let tracked = old_files.get(f.path.as_str()).is_some_and(|o| o.sha256 == *h);
                let has_record = replaced.iter().any(|r| r.path == f.path);
                if f.path == PROXY {
                    // classified above
                } else if ours && !tracked && !f.config && *h != f.sha256 {
                    // one of our files, changed by hand: keep a copy of the edit, but it is no original
                    let b = copy_into_backup(game_dir, &backup_rel, &f.path, Some(&mirror))?;
                    progress.report(None, &format!("{} was changed since the last install; the changed file is in {b}", f.path));
                    changed_backed_up.push(f.path.clone());
                } else if !ours {
                    if !has_record && (f.config || *h == f.sha256) {
                        replaced.push(ReplacedFile {
                            path: f.path.clone(),
                            sha256: h.clone(),
                            size: Some(*size),
                            class: Some(ReplacedClass::File),
                            action: ReplacedAction::Adopted,
                            chain_path: None,
                            backup: None,
                            engine: None,
                        });
                    } else if !f.config && *h != f.sha256 {
                        let backup = copy_into_backup(game_dir, &backup_rel, &f.path, Some(&mirror))?;
                        replaced.push(ReplacedFile {
                            path: f.path.clone(),
                            sha256: h.clone(),
                            size: Some(*size),
                            class: Some(ReplacedClass::File),
                            action: ReplacedAction::Replaced,
                            chain_path: None,
                            backup: Some(backup),
                            engine: None,
                        });
                    }
                } else if *h != f.sha256 && !f.config
                    && let Some(r) = replaced.iter_mut().find(|r| r.path == f.path && r.action == ReplacedAction::Adopted && r.sha256 == *h)
                {
                    // an adopted file the upgrade changes: keep its original bytes for uninstall
                    r.backup = Some(copy_into_backup(game_dir, &backup_rel, &f.path, Some(&mirror))?);
                    r.action = ReplacedAction::Replaced;
                }
            }
            if f.config && current.is_some() {
                continue; // user-editable: installed only when missing
            }
            if current.as_ref().is_some_and(|(h, _)| *h == f.sha256) {
                // (kiln-eml-inspect: an earlier install's helper that lost its execute bits gets them
                // back, only when it is Kiln's own file: listed with these bytes and this component in the receipt, and
                // not a file that was there before Kiln (adopted). Proven again on its open handle before the chmod.)
                #[cfg(unix)]
                if crate::bundle::executable(&f.path, &f.component)
                    && old_files.get(f.path.as_str()).is_some_and(|o| o.sha256 == f.sha256 && o.component.as_deref() == Some(f.component.as_str()))
                    && !replaced.iter().any(|r| r.path == f.path && r.action == ReplacedAction::Adopted)
                {
                    match crate::bundle::restore_executable(&target, &f.sha256) {
                        Ok(true) => progress.report(None, &format!("{} can run again (its execute permission was missing)", f.path)),
                        Ok(false) => {}
                        Err(e) => progress.report(None, &format!("{}: its execute permission could not be restored ({e}); Kiln's archive inspector cannot run from this folder", f.path)),
                    }
                }
                continue; // already these bytes
            }
            if let Some(p) = target.parent() {
                std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
            }
            let previous = if current.is_some() {
                let hold = prev_dir.join(&f.path);
                if let Some(p) = hold.parent() {
                    std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
                }
                std::fs::rename(&target, &hold).map_err(crate::blocked::io_at(&target, "moving aside", &f.path))?;
                Some(hold)
            } else {
                None
            };
            let src = new_dir.join(&f.path);
            if let Err(e) = std::fs::rename(&src, &target) {
                let e = crate::blocked::io_at(&target, "installing", &f.path)(e);
                // the old file goes back with the rest, and the undo says so when it cannot
                steps.extend(previous.map(|to| Step::Moved { from: target, to }));
                return Err(e);
            }
            steps.push(Step::Placed { target, previous });
            progress.report(Some(0.5 + 0.4 * (i + 1) as f32 / total as f32), &format!("installed {}", f.path));
        }
        // (0.2.0-dev.32.17) what the folder holds now is read again: a write that did not hold fails the install
        // (rolled back), never "done" with a folder that would start without Kiln
        progress.report(Some(0.9), "checking the installed files");
        verify_tree(game_dir, files)
    })();
    if let Err(e) = outcome {
        return Err(rollback_error(&mark, steps, e, staging));
    }

    // All remaining mutations, including the receipt, are in the same rollback boundary.
    let finish = (|| {
        // 3. upgrade: files the new bundle no longer has go when they are unchanged
        let mut kept_obsolete = Vec::new();
        if let Some(o) = &old {
            let new_paths: BTreeSet<&str> = files.iter().map(|f| f.path.as_str()).collect();
            for f in o.files.iter().filter(|f| !new_paths.contains(f.path.as_str()) && !f.config) {
                let p = game_dir.join(&f.path);
                let original = replaced.iter().position(|r| r.path == f.path);
                match file_sha(&p) {
                    Some((h, _)) if h == f.sha256 => match original.map(|i| (i, replaced[i].action)) {
                        // it was there before the first install with these bytes: it stays the user's
                        Some((_, ReplacedAction::Adopted)) => {}
                        // the bundle no longer brings it: the original comes back now
                        Some((i, ReplacedAction::Replaced)) if replaced[i].backup.is_some() => {
                            let b = game_dir.join(replaced[i].backup.as_deref().expect("checked"));
                            if file_sha(&b).is_some_and(|(bh, _)| bh == replaced[i].sha256) {
                                steps.push(Step::Edited { target: p.clone(), previous: Some(std::fs::read(&p).map_err(crate::blocked::io_at(&p, "reading", &f.path))?) });
                                std::fs::copy(&b, &p).map_err(crate::blocked::io_at(&p, "restoring", &f.path))?;
                                replaced.remove(i);
                            } else {
                                kept_obsolete.push(f.path.clone());
                            }
                        }
                        _ => {
                            steps.push(Step::Edited { target: p.clone(), previous: Some(std::fs::read(&p).map_err(crate::blocked::io_at(&p, "reading", &f.path))?) });
                            std::fs::remove_file(&p).map_err(crate::blocked::io_at(&p, "removing", &f.path))?;
                        }
                    },
                    Some(_) => kept_obsolete.push(f.path.clone()),
                    None => {}
                }
            }
        }
        for d in standard_dirs(side) {
            let _ = std::fs::create_dir_all(game_dir.join(d));
        }
        // 4. the receipt, last
        let exe_sha = crate::hash::sha256_file(&game_dir.join(&install.exe)).ok().map(|(h, _)| h);
        let receipt = InstallReceipt {
            format: 1,
            install_id: install_id.clone(),
            installed: old.as_ref().map(|o| o.installed.clone()).unwrap_or_else(|| rfc3339(now)),
            updated: old.as_ref().map(|_| rfc3339(now)),
            installer: Some(options.installer.clone().unwrap_or_else(|| format!("kiln-manage {}", crate::version()))),
            runtime: ReceiptRuntime {
                version: manifest.version.clone(),
                sha256: bundle_sha.map(str::to_string),
                components: choice.components.clone(),
                deselected: Some(choice.deselected.clone()),
            },
            side,
            platform: Some(install.platform),
            game: Some(ReceiptGame { exe: Some(install.exe.clone()), sha256: exe_sha, steam_build: install.build_id.clone() }),
            files: files
                .iter()
                .map(|f| ReceiptFile { path: f.path.clone(), sha256: f.sha256.clone(), size: Some(f.size), component: Some(f.component.clone()), config: f.config })
                .collect(),
            replaced,
            emf_content,
        };
        crate::util::write_json_atomic(&game_dir.join(crate::paths::game::RECEIPT), &receipt)?;
        write_record(dirs, install, &receipt);
        if !kept_obsolete.is_empty() {
            progress.report(Some(1.0), &format!("kept {} changed file(s) the new bundle no longer has: {}", kept_obsolete.len(), kept_obsolete.join(", ")));
        }
        progress.report(Some(1.0), &format!("installed Kiln {} ({} files)", manifest.version, files.len()));
        let backup = mirror.is_dir().then(|| mirror.to_string_lossy().into_owned());
        for warning in &warnings { progress.report(None, warning); }
        Ok((receipt, InstallReport { changed_backed_up, backup, restored_shroudforge, warnings }))
    })();
    match finish {
        Ok(r) => {
            mark.whole();
            Ok(r)
        }
        Err(e) => Err(rollback_error(&mark, steps, e, staging)),
    }
}

/// `<data>/installs/<installId>.json` (game::write_record): the install under its receipt id, with a copy of the
/// receipt. Best effort: the receipt in the game folder is the source of truth.
fn write_record(dirs: &DataDirs, install: &GameInstall, receipt: &InstallReceipt) {
    let mut gi = install.clone();
    gi.id = receipt.install_id.clone();
    let _ = crate::game::write_record(dirs, &gi, serde_json::to_value(receipt).ok());
}

fn remove_empty_parents(game_dir: &Path, file: &Path) {
    let kiln = game_dir.join(crate::paths::game::KILN);
    let mut d = file.parent();
    while let Some(dir) = d {
        if dir == game_dir || dir == kiln || !dir.starts_with(&kiln) {
            break;
        }
        if std::fs::remove_dir(dir).is_err() {
            break;
        }
        d = dir.parent();
    }
}

/// What `uninstall` left in place (changed files are never deleted).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UninstallReport {
    pub removed: u32,
    pub restored: Vec<String>,
    /// Files that existed before the install with the bundle's bytes (`adopted`): left in place.
    #[serde(default)]
    pub adopted: Vec<String>,
    /// Receipt files whose content changed: left in place.
    pub kept: Vec<String>,
    /// Fixed-folder profile copies removed or retained (with reasons) outside kiln/.
    #[serde(default)]
    pub placements: crate::engine_mods::PlacementCleanup,
    /// Current player files that conflict with restoration: original backup locations and next steps.
    #[serde(default)]
    pub warnings: Vec<String>,
}

/// Restores `replaced` originals byte-identically unless a newer player file occupies their path (kept with a
/// recovery warning). Removes unchanged receipt files and profile placements; `config` files and `kiln/` player
/// data (mods, configs, logs, backups) stay.
pub fn uninstall(dirs: &DataDirs, install: &GameInstall, progress: &mut dyn Progress) -> Result<()> {
    uninstall_report(dirs, install, progress).map(|_| ())
}

pub fn uninstall_report(dirs: &DataDirs, install: &GameInstall, progress: &mut dyn Progress) -> Result<UninstallReport> {
    let game_dir = install.path.as_path();
    refuse_busy(install)?;
    // unplace below edits engine folders that a client and a server installed in this folder share
    crate::profile::refuse_running(install)?;
    if !game_dir.join(crate::paths::game::RECEIPT).try_exists()? {
        return Err(Error::not_found(format!("Kiln is not installed in {} (no kiln/.install.json)", game_dir.display())));
    }
    refuse_symlinks(game_dir, "kiln/.install.lock")?;
    let lock = InstallLock::take(game_dir)?;
    let receipt = read_receipt(game_dir)?
        .ok_or_else(|| Error::not_found(format!("Kiln is not installed in {} (no kiln/.install.json)", game_dir.display())))?;
    for p in receipt_paths(&receipt).chain(["kiln/chain.ini", "kiln/backups"]) {
        refuse_symlinks(game_dir, p)?;
    }
    // engine profiles a build pack landed go with Kiln (since 0.2.0-dev.32.15)
    for l in crate::buildpacks::unland_all(game_dir) { progress.report(None, &l); }
    // The oldest record per path is the original (an upgrade may add newer ones). Check every restore source first:
    // nothing is removed when an original cannot come back.
    let mut originals: Vec<&ReplacedFile> = Vec::new();
    for r in &receipt.replaced {
        if !originals.iter().any(|o| o.path == r.path) {
            originals.push(r);
        }
    }
    // adopted originals were there before with the bundle's bytes: they stay where they are
    let adopted: BTreeSet<String> =
        originals.iter().filter(|r| r.action == ReplacedAction::Adopted).map(|r| r.path.clone()).collect();
    // Player/world stores belong to saves, even if an old bundle receipt accidentally listed them.
    let storage_data = |path: &str| {
        let path = path.replace('\\', "/").to_ascii_lowercase();
        path.starts_with("kiln/data/characters/") || path.starts_with("kiln/data/worlds/")
    };
    originals.retain(|r| r.action != ReplacedAction::Adopted && !storage_data(&r.path));
    // the chained copy, the backup in the game folder, else that backup's second copy in the launcher's data folder
    let source = |r: &ReplacedFile| -> Option<PathBuf> {
        let ok = |p: PathBuf| file_sha(&p).is_some_and(|(h, _)| h == r.sha256).then_some(p);
        let mirrored = |b: &String| b.strip_prefix(&format!("{}/", crate::paths::game::BACKUPS))
            .map(|rest| dirs.backups().join("install").join(&receipt.install_id).join(rest));
        r.chain_path.as_ref().and_then(|c| ok(game_dir.join(c))).or_else(|| r.backup.as_ref().and_then(|b| ok(game_dir.join(b))))
            .or_else(|| r.backup.as_ref().and_then(mirrored).and_then(ok))
    };
    let in_place = |r: &ReplacedFile| file_sha(&game_dir.join(&r.path)).is_some_and(|(h, _)| h == r.sha256);
    // a ShroudForge helper an early switch-from-ShroudForge displaced: a courtesy restore, as on install
    let helper = |r: &ReplacedFile| r.class == Some(ReplacedClass::ShroudForge) && r.action == ReplacedAction::BackedUp
        && matches!(r.path.as_str(), "dbghelp.dll" | "winmm.dll");
    for r in &originals {
        if source(r).is_none() && !in_place(r) && !helper(r) {
            return Err(Error::new(ErrorCode::HashMismatch, format!(
                "cannot restore the original {}: neither {} nor {} holds it (sha256 {})",
                r.path,
                r.chain_path.as_deref().unwrap_or("-"),
                r.backup.as_deref().unwrap_or("-"),
                r.sha256
            )));
        }
    }
    // (an unfinished kiln-mode activation is settled before a copy is removed: rolled forward or back
    // exactly as the next activation settles it, so unplace never meets half-placed game files)
    #[cfg(feature = "sfi-scan")]
    let settled = crate::profile::sfi::settle(dirs, install)?;
    let mut report = UninstallReport { placements: crate::engine_mods::unplace(dirs, game_dir)?, ..Default::default() };
    #[cfg(feature = "sfi-scan")]
    for note in settled {
        progress.report(None, &note);
        report.warnings.push(note);
    }
    // native mods placed in the game folder itself (game_files): Kiln's files go, Ultimate ASI Loader as well
    let files = crate::game_files::unplace(game_dir)?;
    report.placements.removed.extend(files.removed);
    report.placements.retained.extend(files.retained);
    report.placements.kept_files.extend(files.kept_files);
    if let Some(warning) = report.placements.warning() { progress.report(None, &warning); }
    for kept in &report.placements.kept_files { progress.report(None, kept); }
    let total = receipt.files.len().max(1);
    for (i, f) in receipt.files.iter().enumerate() {
        if storage_data(&f.path) {
            report.kept.push(f.path.clone());
            continue;
        }
        if f.config {
            continue;
        }
        if adopted.contains(&f.path) {
            report.adopted.push(f.path.clone());
            continue;
        }
        let p = game_dir.join(&f.path);
        match file_sha(&p) {
            // Preflight accepts an original already at its path even when every backup is gone. It may also match
            // this bundle's file (an update brought those bytes back); never delete our only surviving restore source.
            Some((h, _)) if originals.iter().any(|r| r.path == f.path && r.sha256 == h && source(r).is_none()) => {}
            Some((h, _)) if h == f.sha256 => {
                std::fs::remove_file(&p).map_err(io_at(&p, "removing"))?;
                report.removed += 1;
                remove_empty_parents(game_dir, &p);
            }
            Some(_) => report.kept.push(f.path.clone()),
            None => {}
        }
        progress.report(Some(0.8 * (i + 1) as f32 / total as f32), &format!("removed {}", f.path));
    }
    for r in &receipt.replaced {
        if let Some(c) = &r.chain_path {
            let _ = crate::chain::remove_chain_entry(game_dir, &chain_line(c));
        }
    }
    for r in originals {
        let target = game_dir.join(&r.path);
        let Some(src) = source(r) else {
            // let through above: already the original, or a ShroudForge helper with no backup left anywhere
            if !in_place(r) {
                let warning = format!("Did not restore ShroudForge's {}: its backup {} is missing or changed, and the launcher's backups hold no copy either.",
                    r.path, r.backup.as_deref().unwrap_or("(none recorded)"));
                progress.report(None, &warning);
                report.warnings.push(warning);
            }
            continue;
        };
        if occupied(&target)? {
            if file_sha(&target).is_some_and(|(h, _)| h == r.sha256) {
                // Already the original (e.g. a recovered legacy SF helper): do not replace the same path again.
                continue;
            }
            if r.path == PROXY && crate::pe::classify_proxy(&target).is_ok_and(|c| c.kind == ProxyKind::Kiln) {
                // Kiln's own proxy, changed since the install (a hand-deployed build): it goes to kiln/backups and the
                // original comes back. Left in place, the game would load a Kiln proxy without its runtime while the
                // original loader is no longer chained and the receipt is gone.
                let aside = game_dir.join(crate::paths::game::BACKUPS).join(format!("uninstall-{}-{}", ts_compact(now_unix()), rand_suffix()?)).join(&r.path);
                if let Some(p) = aside.parent() {
                    std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
                }
                std::fs::rename(&target, &aside).map_err(io_at(&target, "moving aside"))?;
                report.kept.retain(|k| k != &r.path);
                let warning = format!("Moved the changed Kiln {} to {} and put the original back.", r.path, aside.display());
                progress.report(None, &warning);
                report.warnings.push(warning);
            } else {
                // another loader's file the player put there since: theirs to keep
                if !report.kept.contains(&r.path) { report.kept.push(r.path.clone()); }
                let warning = format!("Kept current {} because it changed outside Kiln. The original is preserved at {}; with the game closed, compare the files and restore that backup manually if wanted.", r.path, src.display());
                progress.report(None, &warning);
                report.warnings.push(warning);
                continue;
            }
        }
        if let Some(p) = target.parent() {
            std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
        }
        if r.chain_path.as_ref().is_some_and(|c| game_dir.join(c) == src) {
            std::fs::rename(&src, &target).map_err(io_at(&target, "restoring"))?;
        } else {
            std::fs::copy(&src, &target).map_err(io_at(&target, "restoring"))?;
        }
        if file_sha(&target).map(|(h, _)| h) != Some(r.sha256.clone()) {
            return Err(Error::new(ErrorCode::HashMismatch, format!("restored {} does not match its receipt sha256", r.path)));
        }
        report.restored.push(r.path.clone());
    }
    if let Some(prior) = &receipt.emf_content {
        match emf_content_put_back(game_dir, prior) {
            Ok(Some(note)) => progress.report(None, &note),
            Ok(None) => {}
            Err(e) => {
                let warning = format!("{e}. EMF's own content building stays off: set [content] mode in {} yourself if you want it back ({}).",
                    crate::emf_content::INI, crate::emf_content::describe(prior));
                progress.report(None, &warning);
                report.warnings.push(warning);
            }
        }
    }
    let chain_dir = game_dir.join(crate::paths::game::CHAIN_DIR);
    let _ = std::fs::remove_dir(&chain_dir);
    // build packs (since 0.2.0-dev.32.15): Kiln's downloaded data for the game build, no player data; they go with
    // Kiln, so a later install never starts with a pack of this one (their engine profiles went first, unland_all)
    if let Some(warning) = crate::buildpacks::remove_all(game_dir) {
        progress.report(None, &warning);
        report.warnings.push(warning);
    }
    let receipt_path = game_dir.join(crate::paths::game::RECEIPT);
    std::fs::remove_file(&receipt_path).map_err(io_at(&receipt_path, "removing"))?;
    // (a refused kiln-mode activation, as settling left it, goes with Kiln as a deactivation removes it:
    // a reinstall does not start with the planned start refused; nothing fails the uninstall now)
    #[cfg(feature = "sfi-scan")]
    let _ = crate::sfi_activation::supersede_refused(game_dir);
    if let Ok(Some(rec)) = crate::game::record(dirs, &receipt.install_id) {
        let _ = crate::game::write_record(dirs, &rec.install, None);
    }
    progress.report(Some(1.0), &format!(
        "uninstalled: {} file(s) removed, {} restored, {} adopted file(s) left as they were, {} changed file(s) kept",
        report.removed,
        report.restored.len(),
        report.adopted.len(),
        report.kept.len()
    ));
    lock.release_for_good();
    Ok(report)
}

/// Installs an older bundle from `<data>/runtime/` by version, keeping the player's parts (resolve_components:
/// the installed ones the bundle has, its defaults unless turned off; components it lacks are simply left out).
pub fn rollback(dirs: &DataDirs, install: &GameInstall, version: &str, progress: &mut dyn Progress) -> Result<InstallReceipt> {
    let b = crate::bundle::find(dirs, version)?;
    let options = InstallOptions::default();
    self::install(dirs, install, &b.file, &options, progress)
}

#[cfg(test)]
mod changing_tests {
    use super::*;

    fn game(tag: &str) -> std::path::PathBuf {
        let p = std::env::temp_dir().join(format!("km-changing-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&p);
        std::fs::create_dir_all(p.join("kiln")).unwrap();
        p
    }

    #[test]
    fn a_dead_install_releases_its_lock_even_while_its_child_lives() {
        use std::process::{Command, Stdio};
        let key = "KILN_TEST_INSTALL_LOCK_GAME";
        if let Some(g) = std::env::var_os(key) {
            let g = Path::new(&g);
            if std::env::var_os("KILN_TEST_INSTALL_LOCK_CHILD").is_some() {
                std::fs::write(g.join("ready"), b"ready").unwrap();
                for _ in 0..500 {
                    if g.join("stop").exists() { break; }
                    std::thread::sleep(std::time::Duration::from_millis(20));
                }
                std::fs::write(g.join("done"), b"done").unwrap();
                return;
            }
            let _held = InstallLock::take(g).unwrap();
            let mut child = Command::new(std::env::current_exe().unwrap())
                .arg("a_dead_install_releases_its_lock_even_while_its_child_lives")
                .env("KILN_TEST_INSTALL_LOCK_CHILD", "1").stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null())
                .spawn().unwrap();
            for _ in 0..500 {
                if g.join("ready").exists() { std::process::exit(0); }
                std::thread::sleep(std::time::Duration::from_millis(20));
            }
            let _ = child.wait();
            panic!("the child did not start");
        }
        let g = game("dead-install");
        let status = Command::new(std::env::current_exe().unwrap())
            .arg("a_dead_install_releases_its_lock_even_while_its_child_lives").env(key, &g).status().unwrap();
        assert!(status.success() && g.join("ready").exists());
        let acquired = InstallLock::take(&g);
        let alive = !g.join("done").exists();
        std::fs::write(g.join("stop"), b"stop").unwrap();
        for _ in 0..500 {
            if g.join("done").exists() { break; }
            std::thread::sleep(std::time::Duration::from_millis(20));
        }
        assert!(alive && g.join("done").exists());
        drop(acquired.unwrap());
        std::fs::remove_dir_all(g).unwrap();
    }

    #[test]
    fn a_game_drive_without_locks_still_serializes_installs_and_cooks() {
        let g = game("local-locks");
        let cook = || crate::state::lock_game(&g, std::time::Duration::ZERO, &|| false);
        crate::give_way::NO_GAME_LOCKS.set(true);
        let held = InstallLock::take(&g).unwrap();
        let cooking = cook().unwrap().unwrap();
        assert_eq!(InstallLock::take(&g).err().unwrap().code, ErrorCode::Conflict);
        assert_eq!(cook().unwrap_err().code, ErrorCode::Busy);
        drop((held, cooking));
        drop(InstallLock::take(&g).unwrap());
        drop(cook().unwrap().unwrap());
        crate::give_way::NO_GAME_LOCKS.set(false);
        std::fs::remove_dir_all(g).unwrap();
    }

    #[test]
    fn review_move_legacy_marker_cannot_hold_a_reused_pid_indefinitely() {
        let g = game("legacy-clock");
        let path = g.join("kiln/.install.lock");
        let pid = std::process::id();
        // A small clock correction must not interrupt an older launcher.
        std::fs::write(&path, format!("{pid} {}\n", now_unix() + 5)).unwrap();
        let busy = InstallLock::take(&g).err().unwrap();
        assert_eq!(busy.code, ErrorCode::Conflict);
        assert!(busy.message.contains("wait"));
        // A far-future stamp left behind before the clock was corrected must age out too.
        for stamp in [now_unix() + 86400, i64::MAX, i64::MIN] {
            std::fs::write(&path, format!("{pid} {stamp}\n")).unwrap();
            drop(InstallLock::take(&g).unwrap());
            assert!(std::fs::read(&path).unwrap().is_empty());
        }
        std::fs::remove_dir_all(g).unwrap();
    }

    #[test]
    fn review_live_legacy_install_stays_in_charge() {
        let g = game("legacy-install");
        let path = g.join("kiln/.install.lock");
        let text = format!("{} {}\n", std::process::id(), now_unix());
        std::fs::write(&path, &text).unwrap();
        let declined = InstallLock::take(&g).err().expect("an older installer still has this folder");
        assert_eq!(declined.code, ErrorCode::Conflict);
        assert_eq!(std::fs::read_to_string(&path).unwrap(), text);
        std::fs::write(&path, format!("{} {}", std::process::id(), now_unix() - 3700)).unwrap();
        let held = InstallLock::take(&g).unwrap();
        std::thread::scope(|s| {
            s.spawn(|| assert_eq!(InstallLock::take(&g).err().unwrap().code, ErrorCode::Conflict));
        });
        drop(held);
        assert!(std::fs::read(path).unwrap().is_empty());
        std::fs::remove_dir_all(g).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn review_previous_link_counts_as_an_original() {
        let g = game("previous-link");
        std::os::unix::fs::symlink(g.join("kiln"), g.join("previous")).unwrap();
        assert!(has_previous(&g));
        std::fs::remove_dir_all(g).unwrap();
    }

    fn receipt(g: &Path, n: u32) {
        std::fs::write(g.join(crate::paths::game::RECEIPT), format!("{{\"n\":{n}}}")).unwrap();
    }

    /// GreenEye's narrow install puts one DLL in and writes the receipt again; it does not put right what a stopped
    /// install left (a file the old receipt does not list), so the refusal goes on until a whole install.
    #[test]
    fn a_greeneye_only_install_over_a_half_folder_keeps_the_refusal() {
        let g = game("greeneye");
        receipt(&g, 1);
        let stopped = changing(&g).unwrap();
        drop(stopped); // the launcher closed: neither whole nor undone
        assert!(half_refusal(&g).is_some());
        let narrow = changing(&g).unwrap();
        assert!(narrow.half_before);
        receipt(&g, 2);
        narrow.part_done();
        assert!(half_refusal(&g).is_some(), "GreenEye alone ended a stopped install's refusal");
        let undone = changing(&g).unwrap();
        undone.undone();
        assert!(half_refusal(&g).is_some(), "a canceled try ended an earlier stopped install's refusal");
        let whole = changing(&g).unwrap();
        receipt(&g, 3);
        whole.whole();
        assert!(half_refusal(&g).is_none());
        // over a whole folder: refused only while the install runs
        let narrow = changing(&g).unwrap();
        assert!(!narrow.half_before && half_refusal(&g).is_some());
        receipt(&g, 4);
        narrow.part_done();
        assert!(half_refusal(&g).is_none());
        let _ = std::fs::remove_dir_all(&g);
    }

    /// A mark that cannot be read still refuses: an install began and nothing says it ended.
    #[test]
    fn an_unreadable_mark_still_refuses() {
        let g = game("unreadable");
        receipt(&g, 1);
        std::fs::write(g.join(CHANGING), b"not json").unwrap();
        assert!(half_refusal(&g).is_some());
        let _ = std::fs::remove_dir_all(&g);
    }
}

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_stops_changes() {
    crate::proc::without_table(|g| {
        let error = refuse_busy(g).err().expect("the game could still be running");
        assert_eq!(error.code, crate::ErrorCode::ConsentRequired);
    });
}
