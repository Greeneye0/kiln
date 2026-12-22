//! Unified component inventory shared by launcher preview (`library::detect`) and Kiln Doctor
//! (`doctor::scan` / `doctor::quick`).
//!
//! Identifies stock loaders by binary evidence (never filename alone), groups known dependencies
//! and chained companions, labels unresolved roles or collisions by filename and installed owner,
//! and distinguishes a recognized loader from an unrelated binary with the same name.
//!
//! Never loads third-party code, never executes DLLs, never writes to disk, and never claims
//! live in-game coexistence or chaining compatibility.

use crate::engines::{self, Engine};
use crate::install::{InstallReceipt, ReplacedAction};
use crate::pe::{self, ProxyClass, ProxyKind};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

/// Maximum DLL size read, before Play too (matches `found::MAX_DLL`). Before 0.2.0-dev.33.28 the check before Play read
/// up to 8 MiB, which passed over EML's 20 MB `dbghelp.dll` and ShroudForge's 10.7 MB one.
pub const MAX_DLL_FULL: u64 = 64 * 1024 * 1024;

/// How a file or folder participates in a package or game folder.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ComponentRole {
    /// Kiln's own loader (`dinput8.dll` proven by PE export/markers).
    KilnLoader,
    /// Stock loader or standalone tool of another engine proven by PE evidence.
    StockLoader,
    /// Modified loader of another engine proven by PE markers plus custom runtime code.
    ModifiedLoader,
    /// Game's own runtime DLL (e.g. Valve's `steam_api64.dll`).
    GameRuntime,
    /// Native DLL under a Windows proxy filename without stock-loader markers.
    NativeProxy,
    /// Native companion or helper DLL (chained via `dinput8-chain.ini` or helper beside a proxy).
    NativeCompanion,
    /// Mod package / manifest folder (Kiln, EMF, EML, ShroudForge, Native, etc.).
    ModPackage,
    /// Non-mod user data / creations folder (e.g. blueprints, schematics), preserved untouched.
    UserData,
    /// Unrelated binary, non-DLL, or unresolved file occupying a loader/proxy filename.
    UnresolvedBinary,
}

/// Installed ownership of a path when inspected against a game folder and its receipts.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum FileOwner {
    /// Listed in Kiln's install receipt (`kiln/.install.json`) with matching bytes/identity.
    KilnReceipt,
    /// Listed in Kiln's install receipt, but current on-disk file was replaced outside Kiln.
    KilnReceiptReplaced,
    /// Displaced file moved into `kiln/chain/` by Kiln's installer (`kiln/.install.json` `replaced`).
    KilnChainedBackup,
    /// Placed in the game folder by Kiln's `game_files` receipts (`kiln/state/game-files.json`).
    KilnGameFile,
    /// Recognized external loader outside Kiln's receipts.
    ExternalLoader,
    /// File or folder outside Kiln's receipts (another installer or manual copy).
    ExternalFile,
    /// Present inside the inspected package/archive only.
    PackageOnly,
    /// Referenced by a DLL or chain list, but absent from the package/game folder.
    Missing,
}

/// Specific problem or unverified state identified by the component inventory.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum InventoryIssueKind {
    /// A `dinput8.dll` collides with Kiln's own loader slot (or case-collides on disk).
    LoaderSlotCollision,
    /// Multiple non-loader proxy-named native DLLs ship together and cannot be safely split.
    MultiProxyConflict,
    /// A required companion or input DLL is missing or skipped, leaving the component incomplete.
    IncompleteComponent,
    /// An unrelated binary or non-DLL occupies a known loader/proxy filename.
    UnresolvedProxyName,
    /// Kiln's own loader is healthy/restored, while a displaced chained proxy + companion remain unverified.
    UnverifiedChainedCoexistence,
}

/// Overall distribution layout classified by file roles and ownership (never archive or mod name).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum DistributionLayout {
    /// Ordinary mod package or standard Kiln installation with no mixed-editor proxy conflict.
    Standard,
    /// Clean companion layout: chain entry for a companion DLL without replacing `dinput8.dll`.
    ChainedCompanion,
    /// Known single native proxy with optional non-proxy helper dependencies.
    SingleProxy,
    /// Mixed replacement layout: ships or installs a replacement `dinput8.dll` alongside another proxy-named native DLL.
    MixedReplacement,
    /// Missing required companion DLL or unresolved binary occupying a proxy/loader filename.
    Incomplete,
}

/// One component in the unified inventory (shared by launcher preview and Doctor).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InventoryComponent {
    /// Relative path ('/'-separated), preserving original spelling.
    pub path: String,
    /// Basename, preserving original spelling.
    pub filename: String,
    pub role: ComponentRole,
    pub owner: FileOwner,
    /// Recognized engine when proven by binary/manifest evidence (never filename alone).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub engine: Option<Engine>,
    /// Binary or manifest evidence establishing the role.
    pub evidence: String,
    /// Group ID linking coupled components or known dependencies.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub group: Option<String>,
    /// Other component filenames or paths this component imports or references.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub dependencies: Vec<String>,
    /// True when this component is a known independent choice.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub independent: bool,
    /// True when omitting a conflicting DLL or missing a companion leaves this component incomplete.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub incomplete: bool,
    /// Human-readable label of the installed owner.
    pub owner_label: String,
}

/// A grouped dependency unit (single proxy + helpers, clean chained companion, or coupled multi-proxy set).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ComponentGroup {
    pub id: String,
    pub label: String,
    pub members: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub missing: Vec<String>,
    pub clean: bool,
    pub incomplete: bool,
}

/// An actionable conflict, incompleteness warning, or post-repair distinction from the inventory.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InventoryIssue {
    pub kind: InventoryIssueKind,
    pub files: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub installed_owner: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub missing_effect: Option<String>,
    pub explanation: String,
}

/// Unified component inventory for launcher preview (`Detected.inventory`) and Kiln Doctor.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ComponentInventory {
    pub layout: DistributionLayout,
    /// True when a conflicting or incomplete component must not be presented as ready before writes.
    pub blocks_ready: bool,
    /// Kiln's own `dinput8.dll` health when inspecting an installed game folder (`None` for archive preview).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kiln_loader_healthy: Option<bool>,
    /// True when a chained or companion component is present whose live in-game behavior is unverified.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub compatibility_unverified: bool,
    pub components: Vec<InventoryComponent>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub groups: Vec<ComponentGroup>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub issues: Vec<InventoryIssue>,
}

impl ComponentInventory {
    /// Prefixes relative paths in `components` and `groups` when unwrapping a single folder.
    pub(crate) fn prefix_paths(&mut self, prefix: &str) {
        let join = |p: &str| {
            if p.is_empty() {
                prefix.to_string()
            } else {
                format!("{prefix}/{p}")
            }
        };
        for c in &mut self.components {
            if c.owner != FileOwner::Missing {
                c.path = join(&c.path);
            }
        }
        for g in &mut self.groups {
            for m in &mut g.members {
                *m = join(m);
            }
        }
    }

    /// Merges a subfolder's inventory into a multi-folder archive's top-level inventory, prefixing relative paths.
    pub(crate) fn merge_child(&mut self, prefix: &str, mut child: ComponentInventory) {
        child.prefix_paths(prefix);
        let rank = |l: DistributionLayout| match l {
            DistributionLayout::Standard => 0,
            DistributionLayout::SingleProxy => 1,
            DistributionLayout::ChainedCompanion => 2,
            DistributionLayout::Incomplete => 3,
            DistributionLayout::MixedReplacement => 4,
        };
        if rank(child.layout) > rank(self.layout) {
            self.layout = child.layout;
        }
        self.blocks_ready |= child.blocks_ready;
        self.compatibility_unverified |= child.compatibility_unverified;
        for c in child.components {
            if !self.components.iter().any(|x| x.path.eq_ignore_ascii_case(&c.path)) {
                self.components.push(c);
            }
        }
        for g in child.groups {
            if !self.groups.iter().any(|x| x.id == g.id && x.members == g.members) {
                self.groups.push(g);
            }
        }
        for i in child.issues {
            if !self.issues.iter().any(|x| x.kind == i.kind && x.files == i.files && x.explanation == i.explanation) {
                self.issues.push(i);
            }
        }
    }

    /// True if any component with this relative path (case-insensitive) is blocked from being ready.
    pub(crate) fn component_blocked(&self, rel_path: &str) -> bool {
        let norm = rel_path.replace('\\', "/");
        self.components.iter().any(|c| {
            c.path.eq_ignore_ascii_case(&norm)
                && (c.incomplete || c.role == ComponentRole::UnresolvedBinary)
        })
    }

    /// Reason explaining why `rel_path` (or its filename) is blocked/incomplete.
    pub(crate) fn block_reason_for(&self, rel_path: &str) -> Option<String> {
        let norm = rel_path.replace('\\', "/");
        let comp = self.components.iter().find(|c| c.path.eq_ignore_ascii_case(&norm))?;
        if !comp.incomplete && comp.role != ComponentRole::UnresolvedBinary {
            return None;
        }
        if comp.role == ComponentRole::UnresolvedBinary {
            if let Some(issue) = self.issues.iter().find(|i| {
                i.kind == InventoryIssueKind::UnresolvedProxyName
                    && i.files.iter().any(|f| f.eq_ignore_ascii_case(&comp.filename))
            }) {
                return Some(issue.explanation.clone());
            }
            return Some(format!(
                "{} occupies a known proxy/loader filename without recognized loader evidence ({})",
                comp.filename, comp.evidence
            ));
        }
        if let Some(issue) = self.issues.iter().find(|i| {
            matches!(
                i.kind,
                InventoryIssueKind::LoaderSlotCollision
                    | InventoryIssueKind::IncompleteComponent
                    | InventoryIssueKind::MultiProxyConflict
            ) && i.files.iter().any(|f| f.eq_ignore_ascii_case(&comp.filename))
        }) {
            return Some(issue.explanation.clone());
        }
        self.issues.first().map(|i| {
            if comp.role == ComponentRole::ModPackage {
                format!(
                    "{} is packaged inside an archive whose required native input component cannot safely coexist ({}). Not added as ready; if this mod works independently, add its folder on its own or use a separate Kiln/EMF download without a replacement dinput8.dll",
                    comp.filename, i.explanation
                )
            } else {
                i.explanation.clone()
            }
        })
    }
}

// ---- bounded file & PE helpers ----

fn read_bounded(path: &Path, max: u64) -> Option<Vec<u8>> {
    let meta = std::fs::symlink_metadata(path).ok()?;
    if !meta.is_file() || crate::quick::import_is_link(&meta) || crate::hash::is_reparse_point(&meta) || meta.len() > max {
        return None;
    }
    let mut buf = Vec::new();
    std::fs::File::open(path).ok()?.take(max + 1).read_to_end(&mut buf).ok()?;
    (buf.len() as u64 <= max).then_some(buf)
}

/// True for Windows input proxy DLL names that commonly ship together in mixed editor packages.
pub fn is_input_proxy(filename: &str) -> bool {
    matches!(
        filename.to_ascii_lowercase().as_str(),
        "dinput8.dll" | "xinput1_4.dll" | "xinput9_1_0.dll"
    )
}

/// All directory entries directly in `dir` matching `wanted` case-insensitively, exact spelling first.
/// Includes links and directories so callers such as `install.rs` can refuse them rather than treating them as missing.
pub(crate) fn find_proxy_variants(dir: &Path, wanted: &str) -> Vec<PathBuf> {
    let mut matches: Vec<PathBuf> = std::fs::read_dir(dir)
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| e.path())
        .filter(|p| {
            p.file_name()
                .and_then(|n| n.to_str())
                .is_some_and(|n| n.eq_ignore_ascii_case(wanted))
        })
        .collect();
    matches.sort_by_key(|p| {
        let exact = p.file_name().and_then(|n| n.to_str()) == Some(wanted);
        (!exact, p.clone())
    });
    matches
}

pub(crate) fn file_ignoring_case(dir: &Path, wanted: &str) -> Option<PathBuf> {
    let mut matches: Vec<PathBuf> = std::fs::read_dir(dir)
        .ok()?
        .flatten()
        .map(|e| e.path())
        .filter(|p| {
            p.file_name()
                .and_then(|n| n.to_str())
                .is_some_and(|n| n.eq_ignore_ascii_case(wanted))
                && std::fs::symlink_metadata(p)
                    .is_ok_and(|m| m.is_file() && !crate::quick::import_is_link(&m))
        })
        .collect();
    matches.sort_by_key(|p| {
        let exact = p.file_name().and_then(|n| n.to_str()) == Some(wanted);
        (!exact, p.clone())
    });
    matches.into_iter().next()
}

pub(crate) fn rel_ignoring_case(root: &Path, rel: &str) -> Option<String> {
    let mut at = root.to_path_buf();
    let mut out = Vec::new();
    for part in rel.split(['/', '\\']).filter(|p| !p.is_empty()) {
        let entries: Vec<String> = std::fs::read_dir(&at)
            .ok()?
            .flatten()
            .filter_map(|e| {
                let meta = std::fs::symlink_metadata(e.path()).ok()?;
                if crate::quick::import_is_link(&meta) {
                    return None;
                }
                let name = e.file_name().to_str()?.to_string();
                name.eq_ignore_ascii_case(part).then_some(name)
            })
            .collect();
        let name = entries.iter().find(|n| n.as_str() == part).or_else(|| entries.first())?.clone();
        at.push(&name);
        out.push(name);
    }
    std::fs::symlink_metadata(&at)
        .is_ok_and(|m| m.is_file() && !crate::quick::import_is_link(&m))
        .then(|| out.join("/"))
}

/// Standard Windows system DLLs that are satisfied by the OS/runtime rather than bundled beside a mod.
///
/// Proxy-interceptable names in [`engines::PROXY_NAMES`] (`dinput8.dll`, `xinput1_4.dll`, `xinput9_1_0.dll`,
/// `winmm.dll`, `version.dll`, `dxgi.dll`, `dbghelp.dll`, `dbgcore.dll`, `iphlpapi.dll`, `powrprof.dll`,
/// `cfgmgr32.dll`, `umpdc.dll`, `steam_api64.dll`) are intentionally omitted here so [`analyze_dll_dependencies`]
/// keeps handling them through [`engines::is_proxy_name`] and [`is_standard_proxy_import`].
fn is_windows_system_dll(lower: &str) -> bool {
    matches!(
        lower,
        "kernel32.dll"
            | "kernelbase.dll"
            | "ntdll.dll"
            | "user32.dll"
            | "win32u.dll"
            | "gdi32.dll"
            | "gdiplus.dll"
            | "msimg32.dll"
            | "dciman32.dll"
            | "usp10.dll"
            | "mscms.dll"
            | "icm32.dll"
            | "advapi32.dll"
            | "sechost.dll"
            | "shell32.dll"
            | "shcore.dll"
            | "shfolder.dll"
            | "shlwapi.dll"
            | "ole32.dll"
            | "oleaut32.dll"
            | "oleacc.dll"
            | "oledlg.dll"
            | "ws2_32.dll"
            | "wsock32.dll"
            | "mswsock.dll"
            | "dnsapi.dll"
            | "dhcpcsvc.dll"
            | "dhcpcsvc6.dll"
            | "httpapi.dll"
            | "websocket.dll"
            | "fwpuclnt.dll"
            | "firewallapi.dll"
            | "icmp.dll"
            | "webservices.dll"
            | "combase.dll"
            | "comctl32.dll"
            | "comdlg32.dll"
            | "riched20.dll"
            | "msftedit.dll"
            | "rpcrt4.dll"
            | "crypt32.dll"
            | "cryptbase.dll"
            | "cryptnet.dll"
            | "cryptsp.dll"
            | "cryptui.dll"
            | "dpapi.dll"
            | "msasn1.dll"
            | "bcrypt.dll"
            | "bcryptprimitives.dll"
            | "ncrypt.dll"
            | "schannel.dll"
            | "wintrust.dll"
            | "secur32.dll"
            | "sspicli.dll"
            | "imm32.dll"
            | "psapi.dll"
            | "setupapi.dll"
            | "dwmapi.dll"
            | "uxtheme.dll"
            | "magnification.dll"
            | "ninput.dll"
            | "avrt.dll"
            | "opengl32.dll"
            | "glu32.dll"
            | "opencl.dll"
            | "vulkan-1.dll"
            | "ddraw.dll"
            | "d3d9.dll"
            | "d3d10.dll"
            | "d3d10_1.dll"
            | "d3d10core.dll"
            | "d3d11.dll"
            | "d3d11_1.dll"
            | "d3d12.dll"
            | "d3d12core.dll"
            | "dxcore.dll"
            | "dxva2.dll"
            | "d2d1.dll"
            | "dwrite.dll"
            | "dcomp.dll"
            | "dxguid.dll"
            | "evr.dll"
            | "quartz.dll"
            | "dinput.dll"
            | "xinput1_3.dll"
            | "xinputuap.dll"
            | "msvcrt.dll"
            | "ucrtbase.dll"
            | "mscoree.dll"
            | "winhttp.dll"
            | "wininet.dll"
            | "urlmon.dll"
            | "wldap32.dll"
            | "normaliz.dll"
            | "netapi32.dll"
            | "netutils.dll"
            | "mpr.dll"
            | "mprapi.dll"
            | "userenv.dll"
            | "profapi.dll"
            | "wtsapi32.dll"
            | "winsta.dll"
            | "propsys.dll"
            | "hid.dll"
            | "winusb.dll"
            | "bluetoothapis.dll"
            | "dsound.dll"
            | "mmdevapi.dll"
            | "msacm32.dll"
            | "ksuser.dll"
            | "rtworkq.dll"
            | "winmmbase.dll"
            | "winspool.drv"
            | "imagehlp.dll"
            | "dbgeng.dll"
            | "pdh.dll"
            | "tdh.dll"
            | "wevtapi.dll"
            | "wer.dll"
            | "faultrep.dll"
            | "apphelp.dll"
            | "mf.dll"
            | "mfcore.dll"
            | "mfplat.dll"
            | "mfplay.dll"
            | "mfreadwrite.dll"
            | "mfuuid.dll"
            | "msdmo.dll"
            | "msvfw32.dll"
            | "avifil32.dll"
            | "wmvcore.dll"
            | "cabinet.dll"
            | "lz32.dll"
            | "msdelta.dll"
            | "msi.dll"
            | "credui.dll"
            | "taskschd.dll"
            | "wlanapi.dll"
            | "sensapi.dll"
            | "rasapi32.dll"
            | "samcli.dll"
            | "samlib.dll"
            | "srvcli.dll"
            | "wkscli.dll"
            | "logoncli.dll"
            | "authz.dll"
            | "virtdisk.dll"
            | "ktmw32.dll"
            | "rstrtmgr.dll"
            | "ntmarta.dll"
            | "ntdsapi.dll"
            | "slc.dll"
            | "sppc.dll"
            | "windowscodecs.dll"
            | "wincodec.dll"
            | "uiautomationcore.dll"
            | "msctf.dll"
            | "xmllite.dll"
            | "msxml3.dll"
            | "msxml6.dll"
            | "icu.dll"
            | "icuin.dll"
            | "icuuc.dll"
            | "odbc32.dll"
            | "winsqlite3.dll"
            | "winscard.dll"
            | "synchronization.dll"
            | "onecore.dll"
            | "onecoreuap.dll"
            | "mincore.dll"
            | "runtimeobject.dll"
            | "wintypes.dll"
            | "coremessaging.dll"
            | "windows.storage.dll"
            | "windows.networking.dll"
            | "windows.ui.dll"
            | "twinapi.appcore.dll"
            | "x3daudio1_7.dll"
            | "xapofx1_5.dll"
    ) || lower.starts_with("vcruntime")
        || lower.starts_with("msvcp")
        || lower.starts_with("msvcr")
        || lower.starts_with("vccorlib")
        || lower.starts_with("concrt")
        || lower.starts_with("vcomp")
        || lower.starts_with("d3dcompiler_")
        || lower.starts_with("d3dx")
        || lower.starts_with("xaudio2_")
        || lower.starts_with("api-ms-win-")
        || lower.starts_with("ext-ms-")
}

fn is_standard_proxy_import(dll_lower: &str, sym: &str) -> bool {
    match dll_lower {
        "dinput8.dll" => matches!(
            sym,
            "DirectInput8Create"
                | "DllCanUnloadNow"
                | "DllGetClassObject"
                | "DllRegisterServer"
                | "DllUnregisterServer"
                | "GetdfDIJoystick"
        ),
        "xinput1_4.dll" | "xinput9_1_0.dll" => {
            matches!(
                sym,
                "XInputGetState"
                    | "XInputSetState"
                    | "XInputGetCapabilities"
                    | "XInputEnable"
                    | "XInputGetBatteryInformation"
                    | "XInputGetKeystroke"
                    | "XInputGetAudioDeviceIds"
                    | "XInputGetDSoundAudioDeviceGuids"
                    | "DllMain"
            ) || sym
                .strip_prefix('#')
                .and_then(|n| n.parse::<u16>().ok())
                .is_some_and(|ord| (1..=108).contains(&ord))
        }
        "winmm.dll" => {
            matches!(
                sym,
                "timeGetTime" | "timeBeginPeriod" | "timeEndPeriod" | "timeGetDevCaps" | "timeSetEvent" | "timeKillEvent"
                    | "PlaySoundA" | "PlaySoundW" | "PlaySound" | "sndPlaySoundA" | "sndPlaySoundW"
            ) || sym.starts_with("waveOut")
                || sym.starts_with("waveIn")
                || sym.starts_with("joyGet")
                || sym.starts_with("mciSend")
                || sym.starts_with("mmio")
                || sym.starts_with("mixer")
        }
        "version.dll" => {
            sym.starts_with("GetFileVersionInfo")
                || sym.starts_with("VerQueryValue")
                || sym.starts_with("VerFindFile")
                || sym.starts_with("VerInstallFile")
                || sym.starts_with("VerLanguageName")
        }
        "dxgi.dll" => matches!(
            sym,
            "CreateDXGIFactory" | "CreateDXGIFactory1" | "CreateDXGIFactory2"
                | "DXGIGetDebugInterface" | "DXGIGetDebugInterface1" | "DXGIDeclareAdapterRemovalSupport"
        ),
        "iphlpapi.dll" => {
            sym.starts_with("GetAdapters")
                || sym.starts_with("GetIp")
                || sym.starts_with("GetIf")
                || sym.starts_with("GetTcp")
                || sym.starts_with("GetUdp")
                || sym.starts_with("GetExtended")
                || sym.starts_with("GetBestInterface")
                || sym.starts_with("GetNetworkParams")
                || sym.starts_with("Notify")
                || sym == "SendARP"
        }
        "powrprof.dll" => {
            sym == "CallNtPowerInformation"
                || sym == "GetPwrCapabilities"
                || sym == "SetSuspendState"
                || sym.starts_with("Power")
        }
        "dbghelp.dll" | "dbgcore.dll" => {
            sym == "MiniDumpWriteDump"
                || sym == "StackWalk64"
                || sym == "StackWalkEx"
                || sym == "UnDecorateSymbolName"
                || sym == "ImageDirectoryEntryToData"
                || sym.starts_with("Sym")
        }
        "cfgmgr32.dll" => sym.starts_with("CM_"),
        "umpdc.dll" => sym.starts_with("Pdc"),
        _ => true,
    }
}

#[derive(Debug, Default)]
pub(crate) struct DllDeps {
    pub local: Vec<String>,
    pub missing: Vec<String>,
    pub evidence: Vec<String>,
}

pub(crate) fn analyze_dll_dependencies(
    self_name: &str,
    bytes: &[u8],
    import_siblings: &[String],
    text_scan_siblings: &[String],
    stock_loader_names: &[String],
) -> DllDeps {
    let mut out = DllDeps::default();
    let push_uniq = |list: &mut Vec<String>, item: String| {
        if !list.iter().any(|x| x.eq_ignore_ascii_case(&item)) {
            list.push(item);
        }
    };
    // Non-input Windows proxy DLLs (e.g. winmm.dll, version.dll, dxgi.dll) imported strictly for standard
    // Win32 symbols are ordinary OS calls, not custom coupling to another mod sharing that filename.
    let mut standard_non_input_imports: BTreeSet<String> = BTreeSet::new();
    if let Ok(facts) = pe::code_facts(bytes) {
        for (imp_lower, syms) in facts.imports {
            if imp_lower.eq_ignore_ascii_case(self_name) || imp_lower.eq_ignore_ascii_case("steam_api64.dll") {
                continue;
            }
            let non_input_proxy = engines::is_proxy_name(&imp_lower) && !is_input_proxy(&imp_lower);
            let only_standard_win32 = non_input_proxy
                && !syms.is_empty()
                && syms.iter().all(|s| is_standard_proxy_import(&imp_lower, s));
            if only_standard_win32 {
                standard_non_input_imports.insert(imp_lower);
                continue;
            }
            if let Some(local) = import_siblings.iter().find(|s| s.eq_ignore_ascii_case(&imp_lower)) {
                if !stock_loader_names.iter().any(|s| s.eq_ignore_ascii_case(local)) {
                    push_uniq(&mut out.local, local.clone());
                    push_uniq(&mut out.evidence, format!("imports {local}"));
                }
            } else if !stock_loader_names.iter().any(|s| s.eq_ignore_ascii_case(&imp_lower)) {
                if !is_windows_system_dll(&imp_lower) && !engines::is_proxy_name(&imp_lower) {
                    push_uniq(&mut out.missing, imp_lower.clone());
                    push_uniq(&mut out.evidence, format!("imports missing {imp_lower}"));
                } else if matches!(imp_lower.as_str(), "dinput8.dll" | "xinput1_4.dll" | "xinput9_1_0.dll")
                    && syms.iter().any(|s| !is_standard_proxy_import(&imp_lower, s))
                {
                    push_uniq(&mut out.missing, imp_lower.clone());
                    push_uniq(&mut out.evidence, format!("imports custom companion symbol from missing {imp_lower}"));
                }
            }
        }
    }
    if !text_scan_siblings.is_empty() {
        let exp_span = pe::export_module_name_span(bytes);
        let contains_ref = |needle: &str| match &exp_span {
            Some(span) => pe::contains_text(&bytes[..span.start], needle) || pe::contains_text(&bytes[span.end..], needle),
            None => pe::contains_text(bytes, needle),
        };
        for sibling in text_scan_siblings {
            if sibling.eq_ignore_ascii_case(self_name)
                || sibling.eq_ignore_ascii_case("steam_api64.dll")
                || stock_loader_names.iter().any(|s| s.eq_ignore_ascii_case(sibling))
                || standard_non_input_imports.contains(&sibling.to_ascii_lowercase())
            {
                continue;
            }
            if contains_ref(sibling) {
                push_uniq(&mut out.local, sibling.clone());
                push_uniq(&mut out.evidence, format!("references {sibling}"));
            }
        }
    }
    out
}

/// Parses `dinput8-chain.ini` (case-insensitive) directly inside `dir`, returning `(actual_filename, entries)`.
pub(crate) fn parse_chain_ini_in(dir: &Path) -> Option<(String, Vec<String>)> {
    let ini = file_ignoring_case(dir, crate::paths::game::EMF_CHAIN)?;
    let filename = ini.file_name()?.to_str()?.to_string();
    let bytes = read_bounded(&ini, crate::chain::MAX_BYTES as u64)?;
    let text = crate::chain::decode(&bytes);
    let mut entries = Vec::new();
    for line in crate::chain::lines(&text) {
        let crate::chain::IniLine::Text(section, text) = line else { continue };
        if section.is_some_and(|s| s != "chain" && s != "emf") {
            continue;
        }
        let value = crate::chain::shared_chain_value(text);
        if !value.to_ascii_lowercase().ends_with(".dll") {
            continue;
        }
        let rel = value.replace('\\', "/");
        if crate::bundle::safe_rel_path(&rel).is_err() {
            continue;
        }
        if !entries.iter().any(|e: &String| e.eq_ignore_ascii_case(&rel)) {
            entries.push(rel);
        }
    }
    Some((filename, entries))
}

struct ClassifiedDll {
    role: ComponentRole,
    engine: Option<Engine>,
    evidence: String,
    class: ProxyClass,
}

fn classify_dll(filename: &str, bytes: &[u8], quick: bool) -> ClassifiedDll {
    let class = if quick { pe::inspect_bytes(bytes) } else { pe::classify_bytes(bytes) };
    let exports = pe::parse(bytes).map(|i| i.exports).unwrap_or_default();
    let has = |e: &str| exports.iter().any(|x| x == e);
    let is_proxy = engines::is_proxy_name(filename);

    if class.kind == ProxyKind::Kiln {
        let detail = class.detail.clone().unwrap_or_else(|| "Kiln loader".into());
        return ClassifiedDll { role: ComponentRole::KilnLoader, engine: Some(Engine::Kiln), evidence: detail, class };
    }
    if class.kind == ProxyKind::NotDll {
        let detail = class.detail.clone().unwrap_or_else(|| "not a 64-bit DLL".into());
        return ClassifiedDll {
            role: ComponentRole::UnresolvedBinary,
            engine: None,
            evidence: format!("not a recognized loader ({detail})"),
            class,
        };
    }
    if (class.kind == ProxyKind::Unknown && class.detail.as_deref() == Some(pe::STEAMWORKS_DETAIL))
        || (filename.eq_ignore_ascii_case("steam_api64.dll")
            && !matches!(Engine::of_proxy(class.kind), Some(Engine::Shroudlink)))
    {
        return ClassifiedDll {
            role: ComponentRole::GameRuntime,
            engine: None,
            evidence: pe::STEAMWORKS_DETAIL.into(),
            class,
        };
    }
    if let Some(engine) = Engine::of_proxy(class.kind) {
        // ChainLoader (Auto Loot Plus, XHL-Core), shroudlink client addon and Enshrouded ModLoader are native mod DLLs,
        // not stock loaders that Kiln discards as unneeded.
        let is_mod_proxy = engine == Engine::ChainLoader
            || engine == Engine::Dllmod
            || (engine == Engine::Shroudlink && engines::is_shroudlink_addon(filename, bytes, &exports));
        let is_tool_wrong_name =
            (matches!(engine, Engine::ReShade | Engine::Aldrich | Engine::NativeFolders | Engine::EmbervaleToolkit) && !is_proxy)
                || (engine == Engine::OptiScaler && !engines::is_optiscaler_name(filename));
        if !is_mod_proxy && !is_tool_wrong_name {
            let detail = class.detail.clone().unwrap_or_else(|| engine.name().to_string());
            if let Some(what) = &class.modified {
                return ClassifiedDll {
                    role: ComponentRole::ModifiedLoader,
                    engine: Some(engine),
                    evidence: format!("{detail}; modified: {what}"),
                    class,
                };
            }
            return ClassifiedDll {
                role: ComponentRole::StockLoader,
                engine: Some(engine),
                evidence: detail,
                class,
            };
        }
    }
    // Engine mod DLLs (not loaders)
    if has(pe::KILN_PLUGIN_EXPORT) {
        return ClassifiedDll { role: ComponentRole::ModPackage, engine: Some(Engine::Kiln), evidence: "export kiln_plugin_main".into(), class };
    }
    if has(pe::EMF_MOD_EXPORT) {
        return ClassifiedDll { role: ComponentRole::ModPackage, engine: Some(Engine::Emf), evidence: "export emf_mod_load".into(), class };
    }
    if has("GreeneyeModStart") {
        return ClassifiedDll { role: ComponentRole::ModPackage, engine: Some(Engine::Greeneye), evidence: "export GreeneyeModStart".into(), class };
    }
    if has("FlameStartRuntime") {
        return ClassifiedDll { role: ComponentRole::ModPackage, engine: Some(Engine::Flame), evidence: "export FlameStartRuntime".into(), class };
    }
    if has("CreateModInstance") {
        return ClassifiedDll { role: ComponentRole::ModPackage, engine: Some(Engine::Shroudtopia), evidence: "export CreateModInstance".into(), class };
    }
    if exports.iter().any(|e| matches!(e.as_str(), "enshwick_mod_abi" | "enshwick_mod_query" | "enshwick_mod_init")) {
        return ClassifiedDll { role: ComponentRole::ModPackage, engine: Some(Engine::Enshwick), evidence: "Enshwick mod export".into(), class };
    }
    if exports.iter().any(|e| matches!(e.as_str(), "shroudlink_mod_v2" | "shroudlink_mod_v1")) {
        return ClassifiedDll { role: ComponentRole::ModPackage, engine: Some(Engine::Shroudlink), evidence: "shroudlink mod export".into(), class };
    }

    // Unrelated binary occupying EML/ShroudForge's stock loader filename `dbghelp.dll` without recognized loader markers.
    if filename.eq_ignore_ascii_case("dbghelp.dll") {
        return ClassifiedDll {
            role: ComponentRole::UnresolvedBinary,
            engine: None,
            evidence: "64-bit DLL under loader filename dbghelp.dll without recognized EML, ShroudForge, EML-R, or OptiScaler markers".into(),
            class,
        };
    }

    let mut evidence = if has(pe::DINPUT8_EXPORT) {
        "64-bit DLL exporting DirectInput8Create (no recognized loader markers)".to_string()
    } else if has("XInputGetState") || has("XInputSetState") {
        "64-bit DLL exporting XInput symbols (no recognized loader markers)".to_string()
    } else if !exports.is_empty() {
        format!("64-bit DLL exporting {} (no recognized loader markers)", exports[0])
    } else {
        "64-bit DLL without known loader markers".to_string()
    };
    if crate::library::is_xhl_core(bytes) {
        evidence = "XHL-Core native plugin host (DirectInput8Create + XHL-Native-Plugin-Host.log)".into();
    }
    let role = if is_proxy { ComponentRole::NativeProxy } else { ComponentRole::NativeCompanion };
    ClassifiedDll { role, engine: None, evidence, class }
}

/// Reads `kiln/state/game-files.json` (bounded 512 KiB) into `lower_rel_path -> expected_sha256`.
/// Matches `game_files::Receipts` (`mods[*].files` JSON object map + top-level `ual.sha256`).
fn read_game_files_receipts(game_dir: &Path) -> BTreeMap<String, String> {
    let Some(bytes) = read_bounded(&game_dir.join(crate::game_files::RECEIPTS), 512 * 1024) else {
        return BTreeMap::new();
    };
    let Ok(v) = serde_json::from_slice::<serde_json::Value>(&bytes) else {
        return BTreeMap::new();
    };
    let mut map = BTreeMap::new();
    if let Some(arr) = v.get("mods").and_then(|m| m.as_array()) {
        for m in arr {
            if let Some(files) = m.get("files").and_then(|f| f.as_object()) {
                for (path, sha) in files {
                    if let Some(s) = sha.as_str() {
                        map.insert(path.replace('\\', "/").to_ascii_lowercase(), s.to_string());
                    }
                }
            }
        }
    }
    if let Some(sha) = v.get("ual").and_then(|u| u.get("sha256")).and_then(|s| s.as_str()) {
        map.insert(crate::game_files::UAL_FILE.to_ascii_lowercase(), sha.to_string());
    }
    map
}

/// Resolves installed ownership of `filename` in an optional target game folder + receipt.
fn installed_owner_of(
    filename: &str,
    game: Option<(&Path, Option<&InstallReceipt>)>,
    game_files_owned: &BTreeMap<String, String>,
) -> (FileOwner, String) {
    let Some((game_dir, receipt)) = game else {
        return (FileOwner::PackageOnly, "archive / package only".into());
    };
    let in_receipt = receipt.and_then(|r| r.files.iter().find(|f| f.path.eq_ignore_ascii_case(filename)));
    let on_disk = file_ignoring_case(game_dir, filename);
    match (in_receipt, on_disk) {
        (Some(rf), Some(path)) => {
            let matches = crate::hash::sha256_file(&path).ok().is_some_and(|(h, _)| h == rf.sha256);
            if matches {
                (FileOwner::KilnReceipt, "Kiln (kiln/.install.json)".into())
            } else {
                (FileOwner::KilnReceiptReplaced, "Kiln (kiln/.install.json, replaced outside Kiln)".into())
            }
        }
        (Some(_), None) => (FileOwner::KilnReceiptReplaced, "Kiln (kiln/.install.json, missing on disk)".into()),
        (None, Some(path)) => {
            if let Some(expected_sha) = game_files_owned.get(&filename.to_ascii_lowercase())
                && crate::hash::sha256_file(&path).ok().is_some_and(|(h, _)| h.eq_ignore_ascii_case(expected_sha))
            {
                return (FileOwner::KilnGameFile, "Kiln (kiln/state/game-files.json)".into());
            }
            if let Some(bytes) = read_bounded(&path, MAX_DLL_FULL) {
                let c = pe::inspect_bytes(&bytes);
                if let Some(eng) = Engine::of_proxy(c.kind) {
                    return (FileOwner::ExternalLoader, format!("{} (installed in game folder)", eng.name()));
                }
            }
            (FileOwner::ExternalFile, "existing file in game folder (outside Kiln)".into())
        }
        (None, None) => (FileOwner::PackageOnly, "archive / package only".into()),
    }
}

/// True when `dir` is a clean chained-companion native package: `dinput8-chain.ini` lists one or more
/// companion DLLs present in `dir`, NO replacement `dinput8.dll` exists, NO missing companions exist,
/// and NO unresolved/conflicting multi-proxy DLLs exist. Returns `(primary_path, grouped_member_paths_lower)`.
pub(crate) fn chained_companion_bundle(dir: &Path) -> Option<(PathBuf, BTreeSet<String>)> {
    if crate::library::native_bundle_proxy(dir).is_some() {
        return None;
    }
    let (_, entries) = parse_chain_ini_in(dir)?;
    if entries.is_empty() {
        return None;
    }
    let inv = inspect_package(dir, None);
    if inv.layout != DistributionLayout::ChainedCompanion || inv.blocks_ready {
        return None;
    }
    let members: BTreeSet<String> = inv
        .groups
        .iter()
        .flat_map(|g| g.members.iter())
        .map(|m| m.replace('\\', "/").to_ascii_lowercase())
        .collect();
    for rel in &entries {
        let resolved = rel_ignoring_case(dir, rel)?;
        let full = dir.join(&resolved);
        let name = full.file_name()?.to_str()?;
        let bytes = read_bounded(&full, MAX_DLL_FULL)?;
        let cls = classify_dll(name, &bytes, false);
        if matches!(cls.role, ComponentRole::NativeCompanion | ComponentRole::NativeProxy)
            && !name.eq_ignore_ascii_case(crate::install::PROXY)
        {
            return Some((full, members));
        }
    }
    None
}

/// Is `path` a mod's own DLL under a name the game loads by itself ([`crate::engines::PROXY_NAMES`]), as opposed to a
/// loader, a tool, Kiln's loader or the game's own DLL ([`classify_dll`]'s `NativeProxy`), or a copy of the system's own
/// DLL of that name (Windows' `xinput1_4.dll`, by its version resource, or Wine's builtin one)?
pub(crate) fn is_mod_proxy_dll(path: &Path) -> bool {
    let Some(name) = path.file_name().and_then(|n| n.to_str()) else { return false };
    read_bounded(path, MAX_DLL_FULL).is_some_and(|bytes| {
        classify_dll(name, &bytes, false).role == ComponentRole::NativeProxy && !is_system_dll_copy(&bytes)
    })
}

/// One of the system's own DLLs, never a mod's: Wine's builtin one (its marker at 0x40), or one whose version resource
/// names Windows itself as its product ("Microsoft® Windows® Operating System", as UTF-16 text).
fn is_system_dll_copy(bytes: &[u8]) -> bool {
    let wine = pe::WINE_BUILTIN_MARKER.as_bytes();
    let product: Vec<u8> = "Microsoft\u{ae} Windows\u{ae} Operating System".encode_utf16().flat_map(|c| c.to_le_bytes()).collect();
    bytes.get(0x40..0x40 + wine.len()) == Some(wine) || pe::contains(bytes, &product).is_some()
}

/// Primary DLL path of a clean chained-companion native package ([`chained_companion_bundle`]).
pub(crate) fn chained_companion_primary(dir: &Path) -> Option<PathBuf> {
    chained_companion_bundle(dir).map(|(p, _)| p)
}

/// Inspects a single DLL file (not a directory) for missing custom companions or unresolved proxy names.
pub fn inspect_dll_file(
    path: &Path,
    game: Option<(&Path, Option<&InstallReceipt>)>,
) -> Option<ComponentInventory> {
    let filename = path.file_name()?.to_str()?.to_string();
    let bytes = read_bounded(path, MAX_DLL_FULL)?;
    let cls = classify_dll(&filename, &bytes, false);
    let game_files_owned = game.map(|(g, _)| read_game_files_receipts(g)).unwrap_or_default();
    let (owner, owner_label) = installed_owner_of(&filename, game, &game_files_owned);
    let deps = if cls.class.kind == ProxyKind::NotDll {
        DllDeps::default()
    } else {
        analyze_dll_dependencies(&filename, &bytes, &[], &[], &[])
    };

    if cls.role == ComponentRole::UnresolvedBinary && engines::is_proxy_name(&filename) {
        let explanation = format!(
            "{filename} occupies a known proxy/loader filename without recognized loader evidence ({}). Installed owner: {owner_label}. Kiln will not treat it as a stock loader or ready mod",
            cls.evidence
        );
        return Some(ComponentInventory {
            layout: DistributionLayout::Incomplete,
            blocks_ready: true,
            kiln_loader_healthy: None,
            compatibility_unverified: false,
            components: vec![InventoryComponent {
                path: filename.clone(),
                filename: filename.clone(),
                role: ComponentRole::UnresolvedBinary,
                owner,
                engine: None,
                evidence: cls.evidence,
                group: None,
                dependencies: Vec::new(),
                independent: false,
                incomplete: true,
                owner_label: owner_label.clone(),
            }],
            groups: Vec::new(),
            issues: vec![InventoryIssue {
                kind: InventoryIssueKind::UnresolvedProxyName,
                files: vec![filename],
                installed_owner: Some(owner_label),
                missing_effect: Some("role is unresolved; file is not a recognized loader".into()),
                explanation,
            }],
        });
    }

    if !deps.missing.is_empty() {
        let missing_list = deps.missing.join(", ");
        let group_id = format!("native:{}", filename.to_ascii_lowercase());
        let explanation = format!(
            "{filename} requires missing companion DLL(s) ({missing_list}), leaving this component incomplete; add the complete package before importing"
        );
        let mut components = vec![InventoryComponent {
            path: filename.clone(),
            filename: filename.clone(),
            role: cls.role,
            owner,
            engine: cls.engine,
            evidence: if deps.evidence.is_empty() { cls.evidence } else { format!("{}; {}", cls.evidence, deps.evidence.join("; ")) },
            group: Some(group_id.clone()),
            dependencies: deps.missing.clone(),
            independent: false,
            incomplete: true,
            owner_label,
        }];
        for m in &deps.missing {
            components.push(InventoryComponent {
                path: m.clone(),
                filename: m.clone(),
                role: ComponentRole::NativeCompanion,
                owner: FileOwner::Missing,
                engine: None,
                evidence: format!("required by {filename} (PE import)"),
                group: Some(group_id.clone()),
                dependencies: Vec::new(),
                independent: false,
                incomplete: true,
                owner_label: "missing from package".into(),
            });
        }
        return Some(ComponentInventory {
            layout: DistributionLayout::Incomplete,
            blocks_ready: true,
            kiln_loader_healthy: None,
            compatibility_unverified: false,
            components,
            groups: vec![ComponentGroup {
                id: group_id,
                label: filename.clone(),
                members: vec![filename.clone()],
                missing: deps.missing.clone(),
                clean: false,
                incomplete: true,
            }],
            issues: vec![InventoryIssue {
                kind: InventoryIssueKind::IncompleteComponent,
                files: std::iter::once(filename).chain(deps.missing).collect(),
                installed_owner: None,
                missing_effect: Some(format!("missing companion DLL(s): {missing_list}")),
                explanation,
            }],
        });
    }
    None
}

/// Inspects an unpacked archive or package directory (`dir`) using the unified component inventory.
/// Unwraps up to 4 single-folder archive wrappers (e.g. `SynthEditor-0.1.1/...`) and prefixes component paths.
pub fn inspect_package(
    dir: &Path,
    game: Option<(&Path, Option<&InstallReceipt>)>,
) -> ComponentInventory {
    inspect_package_depth(dir, game, 0)
}

fn inspect_package_depth(
    dir: &Path,
    game: Option<(&Path, Option<&InstallReceipt>)>,
    depth: usize,
) -> ComponentInventory {
    let mut entries: Vec<PathBuf> = std::fs::read_dir(dir)
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| e.path())
        .filter(|p| p.file_name().and_then(|n| n.to_str()).is_some_and(|n| !n.starts_with('.')))
        .collect();
    entries.sort();

    // Unwrap a single non-mod wrapper folder when the root has no DLLs, chain files, or manifests beside it.
    if depth < 4 {
        let mut meaningful_dirs: Vec<(&PathBuf, &str)> = Vec::new();
        let mut has_meaningful_file = false;
        for p in &entries {
            let Ok(meta) = std::fs::symlink_metadata(p) else { continue };
            if crate::quick::import_is_link(&meta) {
                has_meaningful_file = true;
                break;
            }
            let Some(name) = p.file_name().and_then(|n| n.to_str()) else { continue };
            if meta.is_dir() {
                if !is_junk_dir_name(name) && !crate::library::is_helper_only_dir(p) {
                    meaningful_dirs.push((p, name));
                }
            } else if meta.is_file()
                && !crate::library::is_docs_file(name)
                && !crate::library::is_os_metadata_file(name)
            {
                has_meaningful_file = true;
                break;
            }
        }
        if !has_meaningful_file && meaningful_dirs.len() == 1 {
            let (sub, sub_name) = meaningful_dirs[0];
            if !sub_name.eq_ignore_ascii_case("mods")
                && !sub_name.eq_ignore_ascii_case(crate::engine_mods::SHROUDLINK_MODS)
                && classify_mod_dir(sub).is_none()
            {
                let mut inner = inspect_package_depth(sub, game, depth + 1);
                inner.prefix_paths(sub_name);
                return inner;
            }
        }
    }

    // Detect Windows case collisions directly in the package root.
    let mut lower_seen: BTreeMap<String, Vec<String>> = BTreeMap::new();
    for p in &entries {
        if let Some(name) = p.file_name().and_then(|n| n.to_str()) {
            lower_seen.entry(name.to_ascii_lowercase()).or_default().push(name.to_string());
        }
    }
    let case_collisions: Vec<Vec<String>> = lower_seen.into_values().filter(|v| v.len() > 1).collect();

    // First pass: inspect all top-level DLLs and any non-DLL file occupying a proxy name.
    let game_files_owned = game.map(|(g, _)| read_game_files_receipts(g)).unwrap_or_default();
    struct RawDll {
        filename: String,
        bytes: Vec<u8>,
        cls: ClassifiedDll,
        owner: FileOwner,
        owner_label: String,
    }
    let mut raw_dlls: Vec<RawDll> = Vec::new();
    for p in &entries {
        let Ok(meta) = std::fs::symlink_metadata(p) else { continue };
        if !meta.is_file() || crate::quick::import_is_link(&meta) {
            continue;
        }
        let Some(name) = p.file_name().and_then(|n| n.to_str()) else { continue };
        let is_dll_ext = p.extension().is_some_and(|e| e.eq_ignore_ascii_case("dll"));
        if !is_dll_ext && !engines::is_proxy_name(name) {
            continue;
        }
        let Some(bytes) = read_bounded(p, MAX_DLL_FULL) else { continue };
        let cls = classify_dll(name, &bytes, false);
        let (owner, owner_label) = installed_owner_of(name, game, &game_files_owned);
        raw_dlls.push(RawDll { filename: name.to_string(), bytes, cls, owner, owner_label });
    }

    let sibling_dlls: Vec<String> = raw_dlls.iter().map(|d| d.filename.clone()).collect();
    let stock_loader_names: Vec<String> = raw_dlls
        .iter()
        .filter(|d| matches!(d.cls.role, ComponentRole::StockLoader | ComponentRole::ModifiedLoader | ComponentRole::KilnLoader))
        .map(|d| d.filename.clone())
        .collect();

    // Parse dinput8-chain.ini if present.
    let chain_ini = parse_chain_ini_in(dir);
    let mut chain_present: Vec<String> = Vec::new();
    let mut chain_missing: Vec<String> = Vec::new();
    if let Some((_, ref chain_entries)) = chain_ini {
        for rel in chain_entries {
            if let Some(resolved) = rel_ignoring_case(dir, rel) {
                if !stock_loader_names.iter().any(|s| s.eq_ignore_ascii_case(&resolved)) {
                    chain_present.push(resolved);
                }
            } else if !stock_loader_names.iter().any(|s| s.eq_ignore_ascii_case(rel)) {
                chain_missing.push(rel.clone());
            }
        }
    }

    let mut components: Vec<InventoryComponent> = Vec::new();
    let mut missing_from_imports: Vec<(String, String)> = Vec::new(); // (requiring_file, missing_dll)

    for d in &raw_dlls {
        let deps = if d.cls.class.kind == ProxyKind::NotDll {
            DllDeps::default()
        } else {
            analyze_dll_dependencies(&d.filename, &d.bytes, &sibling_dlls, &sibling_dlls, &stock_loader_names)
        };
        for m in &deps.missing {
            missing_from_imports.push((d.filename.clone(), m.clone()));
        }
        let mut evidence = d.cls.evidence.clone();
        if !deps.evidence.is_empty() {
            evidence.push_str("; ");
            evidence.push_str(&deps.evidence.join("; "));
        }
        let mut dependencies = deps.local;
        for m in deps.missing {
            if !dependencies.iter().any(|x| x.eq_ignore_ascii_case(&m)) {
                dependencies.push(m);
            }
        }
        components.push(InventoryComponent {
            path: d.filename.clone(),
            filename: d.filename.clone(),
            role: d.cls.role,
            owner: d.owner,
            engine: d.cls.engine,
            evidence,
            group: None,
            dependencies,
            independent: false,
            incomplete: false,
            owner_label: d.owner_label.clone(),
        });
    }

    // Add chained companion DLLs located in subfolders (if not already in top-level components).
    for rel in &chain_present {
        if !components.iter().any(|c| c.path.eq_ignore_ascii_case(rel)) {
            let full = dir.join(rel);
            let filename = full.file_name().and_then(|n| n.to_str()).unwrap_or(rel).to_string();
            if let Some(bytes) = read_bounded(&full, MAX_DLL_FULL) {
                let cls = classify_dll(&filename, &bytes, false);
                let mut sub_siblings = sibling_dlls.clone();
                if let Some(parent) = full.parent() {
                    for p in engines::dlls_in(parent) {
                        if let Some(n) = p.file_name().and_then(|n| n.to_str())
                            && !sub_siblings.iter().any(|s| s.eq_ignore_ascii_case(n))
                        {
                            sub_siblings.push(n.to_string());
                        }
                    }
                }
                let deps = if cls.class.kind == ProxyKind::NotDll {
                    DllDeps::default()
                } else {
                    analyze_dll_dependencies(&filename, &bytes, &sub_siblings, &sub_siblings, &stock_loader_names)
                };
                for m in &deps.missing {
                    missing_from_imports.push((rel.clone(), m.clone()));
                }
                let mut evidence = format!("chained via dinput8-chain.ini; {}", cls.evidence);
                if !deps.evidence.is_empty() {
                    evidence.push_str("; ");
                    evidence.push_str(&deps.evidence.join("; "));
                }
                components.push(InventoryComponent {
                    path: rel.clone(),
                    filename,
                    role: if cls.role == ComponentRole::UnresolvedBinary { ComponentRole::UnresolvedBinary } else { ComponentRole::NativeCompanion },
                    owner: FileOwner::PackageOnly,
                    engine: cls.engine,
                    evidence,
                    group: None,
                    dependencies: deps.local.into_iter().chain(deps.missing).collect(),
                    independent: false,
                    incomplete: false,
                    owner_label: "archive / package only".into(),
                });
            }
        }
    }

    // Inspect subfolders in two passes so alphabetical order never hides UserData folders before `mods/`.
    let mut mod_indices: Vec<usize> = Vec::new();
    let mut candidate_user_dirs: Vec<(PathBuf, String)> = Vec::new();
    for p in &entries {
        let Ok(meta) = std::fs::symlink_metadata(p) else { continue };
        if !meta.is_dir() || crate::quick::import_is_link(&meta) {
            continue;
        }
        let Some(name) = p.file_name().and_then(|n| n.to_str()) else { continue };
        if name.eq_ignore_ascii_case("mods") {
            let mut sub: Vec<PathBuf> = std::fs::read_dir(p)
                .into_iter()
                .flatten()
                .flatten()
                .map(|e| e.path())
                .filter(|sp| sp.file_name().and_then(|n| n.to_str()).is_some_and(|n| !n.starts_with('.')))
                .collect();
            sub.sort();
            for sp in sub {
                if !sp.is_dir() || sp.is_symlink() {
                    continue;
                }
                let Some(sn) = sp.file_name().and_then(|n| n.to_str()) else { continue };
                let rel = format!("{name}/{sn}");
                if let Some((eng, ev)) = classify_mod_dir(&sp) {
                    let idx = components.len();
                    components.push(InventoryComponent {
                        path: rel,
                        filename: sn.to_string(),
                        role: ComponentRole::ModPackage,
                        owner: FileOwner::PackageOnly,
                        engine: eng,
                        evidence: ev,
                        group: None,
                        dependencies: Vec::new(),
                        independent: true,
                        incomplete: false,
                        owner_label: "archive / package only".into(),
                    });
                    mod_indices.push(idx);
                }
            }
            continue;
        }
        if crate::library::is_helper_only_dir(p) || is_junk_dir_name(name) {
            continue;
        }
        if let Some((eng, ev)) = classify_mod_dir(p) {
            let idx = components.len();
            components.push(InventoryComponent {
                path: name.to_string(),
                filename: name.to_string(),
                role: ComponentRole::ModPackage,
                owner: FileOwner::PackageOnly,
                engine: eng,
                evidence: ev,
                group: None,
                dependencies: Vec::new(),
                independent: true,
                incomplete: false,
                owner_label: "archive / package only".into(),
            });
            mod_indices.push(idx);
        } else if !name.eq_ignore_ascii_case(crate::engine_mods::SHROUDLINK_MODS)
            && !name.eq_ignore_ascii_case("greeneye")
            && !name.eq_ignore_ascii_case("emf")
            && !name.eq_ignore_ascii_case("plugins")
            && !name.eq_ignore_ascii_case("scripts")
            && !dir.file_name().and_then(|n| n.to_str()).is_some_and(|dn| {
                matches!(
                    dn.to_ascii_lowercase().as_str(),
                    "mods" | "greeneye" | "shroudlink_mods" | "emf" | "plugins" | "scripts"
                )
            })
            && !engines::is_container(p)
            && crate::addons::detect(p).is_none()
            && !chain_present.iter().any(|c| {
                c.split('/').next().is_some_and(|first| first.eq_ignore_ascii_case(name))
            })
            && is_user_data_dir(p)
        {
            candidate_user_dirs.push((p.clone(), name.to_string()));
        }
    }

    // Partition native components.
    let native_proxy_indices: Vec<usize> = components
        .iter()
        .enumerate()
        .filter(|(_, c)| c.role == ComponentRole::NativeProxy)
        .map(|(i, _)| i)
        .collect();
    let dinput8_indices: Vec<usize> = native_proxy_indices
        .iter()
        .copied()
        .filter(|&i| components[i].filename.eq_ignore_ascii_case(crate::install::PROXY))
        .collect();
    let other_proxy_indices: Vec<usize> = native_proxy_indices
        .iter()
        .copied()
        .filter(|&i| !components[i].filename.eq_ignore_ascii_case(crate::install::PROXY))
        .collect();
    let helper_indices: Vec<usize> = components
        .iter()
        .enumerate()
        .filter(|(_, c)| c.role == ComponentRole::NativeCompanion)
        .map(|(i, _)| i)
        .collect();
    let unresolved_proxy_indices: Vec<usize> = components
        .iter()
        .enumerate()
        .filter(|(_, c)| c.role == ComponentRole::UnresolvedBinary && engines::is_proxy_name(&c.filename))
        .map(|(i, _)| i)
        .collect();
    let unresolved_chained_indices: Vec<usize> = components
        .iter()
        .enumerate()
        .filter(|(_, c)| {
            c.role == ComponentRole::UnresolvedBinary
                && !engines::is_proxy_name(&c.filename)
                && chain_present.iter().any(|cp| cp.eq_ignore_ascii_case(&c.path))
        })
        .map(|(i, _)| i)
        .collect();

    let mut groups: Vec<ComponentGroup> = Vec::new();
    let mut issues: Vec<InventoryIssue> = Vec::new();
    let mut blocks_ready = false;
    let mut compatibility_unverified = false;
    let mut layout = DistributionLayout::Standard;

    // 1. Report any Windows case collisions on proxy/loader names.
    for names in &case_collisions {
        if engines::is_proxy_name(&names[0]) {
            blocks_ready = true;
            layout = DistributionLayout::Incomplete;
            let joined = names.join(" and ");
            issues.push(InventoryIssue {
                kind: InventoryIssueKind::LoaderSlotCollision,
                files: names.clone(),
                installed_owner: None,
                missing_effect: Some("two files share the same Windows proxy name".into()),
                explanation: format!(
                    "Archive contains colliding case variants ({joined}) for one Windows proxy slot; remove the duplicate before importing"
                ),
            });
            for c in &mut components {
                if names.iter().any(|n| n == &c.filename) {
                    c.incomplete = true;
                    c.independent = false;
                }
            }
        }
    }

    // 2. Mixed replacement layout: replacement dinput8.dll + another non-loader proxy-named DLL that is
    // coupled with it (two input DLLs such as dinput8.dll + xinput1_4.dll, binary import/reference coupling,
    // or co-packaged with a stock loader / mods/ folder). Uncoupled non-input proxies keep existing flows.
    let coupled_other_proxies: Vec<usize> = other_proxy_indices
        .iter()
        .copied()
        .filter(|&oi| {
            let other_name = &components[oi].filename;
            let has_stock_or_mods = !stock_loader_names.is_empty() || !mod_indices.is_empty();
            is_input_proxy(other_name)
                || has_stock_or_mods
                || components[oi]
                    .dependencies
                    .iter()
                    .any(|dep| dep.eq_ignore_ascii_case(crate::install::PROXY))
                || dinput8_indices.iter().any(|&di| {
                    components[di]
                        .dependencies
                        .iter()
                        .any(|dep| dep.eq_ignore_ascii_case(other_name))
                })
        })
        .collect();
    if !dinput8_indices.is_empty() && !coupled_other_proxies.is_empty() {
        layout = DistributionLayout::MixedReplacement;
        blocks_ready = true;
        compatibility_unverified = true;
        let dinput8_name = components[dinput8_indices[0]].filename.clone();
        let other_names: Vec<String> = coupled_other_proxies.iter().map(|&i| components[i].filename.clone()).collect();
        let coupled_indices: Vec<usize> = dinput8_indices.iter().copied().chain(coupled_other_proxies.iter().copied()).collect();
        let all_native_names: Vec<String> = coupled_indices.iter().map(|&i| components[i].filename.clone()).collect();
        let owner_label = match components[dinput8_indices[0]].owner {
            FileOwner::PackageOnly => "Kiln (dinput8.dll)".to_string(),
            _ => components[dinput8_indices[0]].owner_label.clone(),
        };
        let group_id = format!("mixed-native:{}", dinput8_name.to_ascii_lowercase());
        let mut members: Vec<String> = coupled_indices.iter().map(|&i| components[i].path.clone()).collect();
        for &i in &coupled_indices {
            components[i].group = Some(group_id.clone());
            components[i].incomplete = true;
            components[i].independent = false;
        }
        // Attach non-proxy helpers referenced by the mixed pair.
        for &hi in &helper_indices {
            components[hi].group = Some(group_id.clone());
            components[hi].incomplete = true;
            components[hi].independent = false;
            members.push(components[hi].path.clone());
        }
        // Co-packaged EML/ShroudForge/legacy mods under mods/ cannot be presumed independent of the
        // conflicting native editor pair; Kiln/EMF mods with their own explicit manifests stay independent.
        for &mi in &mod_indices {
            let explicit_kiln_or_emf = matches!(components[mi].engine, Some(Engine::Kiln | Engine::Emf));
            if !explicit_kiln_or_emf {
                components[mi].group = Some(group_id.clone());
                components[mi].incomplete = true;
                components[mi].independent = false;
            }
        }
        let others_joined = other_names.join(", ");
        let stock_note = components
            .iter()
            .find(|c| c.role == ComponentRole::StockLoader && c.engine == Some(Engine::Eml))
            .map(|c| format!(" ({} is stock EML by binary evidence and is not needed under Kiln)", c.filename))
            .unwrap_or_default();
        let coupling_note = {
            let refs: Vec<String> = coupled_indices
                .iter()
                .filter(|&&i| !components[i].dependencies.is_empty())
                .map(|&i| format!("{} -> {}", components[i].filename, components[i].dependencies.join(", ")))
                .collect();
            if refs.is_empty() {
                String::new()
            } else {
                format!(" ({})", refs.join("; "))
            }
        };
        let missing_effect = format!(
            "skipping {dinput8_name} omits the required input DLL and leaves {others_joined} incomplete (features such as an editor menu will not open)"
        );
        let explanation = format!(
            "{dinput8_name} conflicts with Kiln's own loader slot (owner: {owner_label}) and is packaged alongside {others_joined}{coupling_note}{stock_note}. Do not copy {dinput8_name} over Kiln's loader. Skipping {dinput8_name} leaves {others_joined} incomplete (its required input component is missing, so its menu will not open), so Kiln will not present a partial editor as ready and cannot confirm in-game coexistence through chaining. Look for a separate Kiln/EMF download without a replacement dinput8.dll"
        );
        issues.push(InventoryIssue {
            kind: InventoryIssueKind::LoaderSlotCollision,
            files: all_native_names.clone(),
            installed_owner: Some(owner_label),
            missing_effect: Some(missing_effect.clone()),
            explanation,
        });
        issues.push(InventoryIssue {
            kind: InventoryIssueKind::MultiProxyConflict,
            files: all_native_names.clone(),
            installed_owner: None,
            missing_effect: Some(missing_effect),
            explanation: format!(
                "Multiple native proxy DLLs ({}) ship together and cannot be safely split into independent mods",
                all_native_names.join(" + ")
            ),
        });
        groups.push(ComponentGroup {
            id: group_id,
            label: all_native_names.join(" + "),
            members,
            missing: chain_missing.clone(),
            clean: false,
            incomplete: true,
        });
    } else if !chain_missing.is_empty() || !missing_from_imports.is_empty() {
        // 3. Missing companion (declared in dinput8-chain.ini or imported as a custom dependency).
        layout = DistributionLayout::Incomplete;
        blocks_ready = true;
        let mut all_missing: Vec<String> = Vec::new();
        for m in chain_missing.iter().chain(missing_from_imports.iter().map(|(_, m)| m)) {
            if !all_missing.iter().any(|x| x.eq_ignore_ascii_case(m)) {
                all_missing.push(m.clone());
            }
        }
        let group_id = "incomplete:companion".to_string();
        let mut members: Vec<String> = Vec::new();
        for &i in native_proxy_indices.iter().chain(&helper_indices) {
            components[i].group = Some(group_id.clone());
            components[i].incomplete = true;
            components[i].independent = false;
            members.push(components[i].path.clone());
        }
        for &mi in &mod_indices {
            let explicit_kiln_or_emf = matches!(components[mi].engine, Some(Engine::Kiln | Engine::Emf));
            if !explicit_kiln_or_emf {
                components[mi].group = Some(group_id.clone());
                components[mi].incomplete = true;
                components[mi].independent = false;
            }
        }
        for m in &all_missing {
            let via = if chain_missing.iter().any(|x| x.eq_ignore_ascii_case(m)) {
                format!(
                    "listed in {} but absent from package",
                    chain_ini.as_ref().map(|(n, _)| n.as_str()).unwrap_or("dinput8-chain.ini")
                )
            } else {
                let by: Vec<&str> = missing_from_imports
                    .iter()
                    .filter(|(_, x)| x.eq_ignore_ascii_case(m))
                    .map(|(f, _)| f.as_str())
                    .collect();
                format!("required by {} (PE import) but absent from package", by.join(", "))
            };
            components.push(InventoryComponent {
                path: m.clone(),
                filename: Path::new(m).file_name().and_then(|n| n.to_str()).unwrap_or(m).to_string(),
                role: ComponentRole::NativeCompanion,
                owner: FileOwner::Missing,
                engine: None,
                evidence: via,
                group: Some(group_id.clone()),
                dependencies: Vec::new(),
                independent: false,
                incomplete: true,
                owner_label: "missing from package".into(),
            });
        }
        let missing_joined = all_missing.join(", ");
        let present_joined = if members.is_empty() {
            chain_ini.as_ref().map(|(n, _)| n.clone()).unwrap_or_else(|| "this package".into())
        } else {
            members.join(", ")
        };
        issues.push(InventoryIssue {
            kind: InventoryIssueKind::IncompleteComponent,
            files: members.iter().cloned().chain(all_missing.iter().cloned()).collect(),
            installed_owner: None,
            missing_effect: Some(format!("missing required companion DLL(s): {missing_joined}")),
            explanation: format!(
                "{present_joined} requires missing companion DLL(s) ({missing_joined}), leaving the package incomplete; Kiln will not present it as ready until the complete download is added"
            ),
        });
        groups.push(ComponentGroup {
            id: group_id,
            label: present_joined,
            members,
            missing: all_missing,
            clean: false,
            incomplete: true,
        });
    } else if dinput8_indices.is_empty() && !chain_present.is_empty() && other_proxy_indices.len() <= 1 {
        // 4. Clean 0.1.2-style chained companion layout (no replacement dinput8.dll!).
        layout = DistributionLayout::ChainedCompanion;
        compatibility_unverified = true;
        let group_id = format!("chain:{}", chain_present[0].to_ascii_lowercase());
        let mut members: Vec<String> = Vec::new();
        for &i in helper_indices.iter().chain(&other_proxy_indices) {
            components[i].group = Some(group_id.clone());
            components[i].independent = true;
            members.push(components[i].path.clone());
        }
        if !members.is_empty() {
            groups.push(ComponentGroup {
                id: group_id,
                label: chain_present.join(" + "),
                members,
                missing: Vec::new(),
                clean: true,
                incomplete: false,
            });
        }
    } else if native_proxy_indices.len() == 1 {
        // 5. Known single proxy with optional non-proxy helper dependencies.
        layout = DistributionLayout::SingleProxy;
        let proxy_idx = native_proxy_indices[0];
        let proxy_name = components[proxy_idx].filename.clone();
        let group_id = format!("native:{}", proxy_name.to_ascii_lowercase());
        let mut members = vec![components[proxy_idx].path.clone()];
        components[proxy_idx].group = Some(group_id.clone());
        components[proxy_idx].independent = true;
        for &hi in &helper_indices {
            components[hi].group = Some(group_id.clone());
            components[hi].independent = true;
            members.push(components[hi].path.clone());
        }
        groups.push(ComponentGroup {
            id: group_id,
            label: proxy_name,
            members,
            missing: Vec::new(),
            clean: true,
            incomplete: false,
        });
    } else if native_proxy_indices.len() > 1 && dinput8_indices.is_empty() {
        // Two non-dinput8 proxy DLLs together (e.g. winmm.dll + xinput1_4.dll) — ambiguous multi-proxy.
        layout = DistributionLayout::Incomplete;
        blocks_ready = true;
        let names: Vec<String> = native_proxy_indices.iter().map(|&i| components[i].filename.clone()).collect();
        let group_id = "mixed-native:multi-proxy".to_string();
        for &i in &native_proxy_indices {
            components[i].group = Some(group_id.clone());
            components[i].incomplete = true;
            components[i].independent = false;
        }
        issues.push(InventoryIssue {
            kind: InventoryIssueKind::MultiProxyConflict,
            files: names.clone(),
            installed_owner: None,
            missing_effect: Some("multiple proxy-named DLLs have an unresolved grouping".into()),
            explanation: format!(
                "Multiple native proxy DLLs ({}) ship together without a single clear entry point; Kiln will not split them as independent mods",
                names.join(" + ")
            ),
        });
        groups.push(ComponentGroup {
            id: group_id,
            label: names.join(" + "),
            members: names,
            missing: Vec::new(),
            clean: false,
            incomplete: true,
        });
    }

    // 6. Unresolved binaries under known proxy/loader filenames (e.g. non-DLL or unrelated binary named dbghelp.dll).
    if !unresolved_proxy_indices.is_empty() {
        blocks_ready = true;
        if layout == DistributionLayout::Standard {
            layout = DistributionLayout::Incomplete;
        }
        for &ui in &unresolved_proxy_indices {
            components[ui].incomplete = true;
            components[ui].independent = false;
            let filename = components[ui].filename.clone();
            let ev = components[ui].evidence.clone();
            let owner_label = components[ui].owner_label.clone();
            issues.push(InventoryIssue {
                kind: InventoryIssueKind::UnresolvedProxyName,
                files: vec![filename.clone()],
                installed_owner: Some(owner_label.clone()),
                missing_effect: Some(format!("{filename} is not a recognized loader ({ev})")),
                explanation: format!(
                    "{filename} uses a known loader/proxy filename, but its bytes do not match a recognized loader ({ev}; owner: {owner_label}). Kiln does not mistake it for a stock loader"
                ),
            });
        }
    }

    // 7. Non-proxy files explicitly listed in dinput8-chain.ini that are not valid 64-bit Windows DLLs.
    if !unresolved_chained_indices.is_empty() {
        blocks_ready = true;
        layout = DistributionLayout::Incomplete;
        let ini_name = chain_ini.as_ref().map(|(n, _)| n.as_str()).unwrap_or("dinput8-chain.ini");
        for &ui in &unresolved_chained_indices {
            components[ui].incomplete = true;
            components[ui].independent = false;
            let path = components[ui].path.clone();
            let ev = components[ui].evidence.clone();
            issues.push(InventoryIssue {
                kind: InventoryIssueKind::IncompleteComponent,
                files: vec![path.clone()],
                installed_owner: None,
                missing_effect: Some(format!("{path} listed in {ini_name} is not a valid 64-bit Windows DLL")),
                explanation: format!(
                    "{path} listed in {ini_name} is not a valid 64-bit Windows DLL ({ev}); Kiln will not present this package as ready"
                ),
            });
        }
    }

    // 8. Non-mod user data folders (second pass, after mod folders and native layout are known).
    // Explicit user-creations folders (e.g. blueprints/) are always preserved as UserData. Arbitrary non-mod
    // subfolders (e.g. config/, data/) next to a clean single-proxy or chained-companion native mod belong to
    // that native mod as companion files, so only classify them as UserData when not absorbed by a native bundle.
    let has_content = !raw_dlls.is_empty() || !mod_indices.is_empty() || chain_ini.is_some();
    if has_content {
        for (_p, name) in candidate_user_dirs {
            let absorb_as_native_data =
                !blocks_ready && matches!(layout, DistributionLayout::SingleProxy | DistributionLayout::ChainedCompanion);
            if is_user_data_folder_name(&name) || !absorb_as_native_data {
                components.push(InventoryComponent {
                    path: name.clone(),
                    filename: name,
                    role: ComponentRole::UserData,
                    owner: FileOwner::PackageOnly,
                    engine: None,
                    evidence: "non-mod user data folder (preserved, never imported as a mod)".into(),
                    group: None,
                    dependencies: Vec::new(),
                    independent: true,
                    incomplete: false,
                    owner_label: "archive / package only".into(),
                });
            }
        }
    }

    ComponentInventory {
        layout,
        blocks_ready,
        kiln_loader_healthy: None,
        compatibility_unverified,
        components,
        groups,
        issues,
    }
}

/// Inspects an installed game folder (`game_dir`) using the same component inventory rules.
/// When `quick_budget` is `Some((start, budget))`, nothing is hashed and it stops at the budget, in the middle of a file
/// too: the caller drops what it returns after that.
pub fn inspect_game(
    game_dir: &Path,
    receipt: Option<&InstallReceipt>,
    quick_budget: Option<(Instant, Duration)>,
) -> ComponentInventory {
    let quick = quick_budget.is_some();
    // skips a DLL over MAX_DLL_FULL without misclassifying it
    let read_dll = |path: &Path| match quick_budget {
        Some((t0, budget)) => crate::doctor::loader_read::dll_bytes(path, t0.checked_add(budget)).ok().flatten(),
        None => read_bounded(path, MAX_DLL_FULL),
    };
    let over_budget = || quick_budget.is_some_and(|(t0, b)| t0.elapsed() >= b);

    let mut entries: Vec<PathBuf> = std::fs::read_dir(game_dir)
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| e.path())
        .collect();
    entries.sort();

    // Detect Windows case collisions on proxy filenames (e.g. dinput8.dll + DINPUT8.DLL on Linux).
    let mut proxy_by_lower: BTreeMap<String, Vec<String>> = BTreeMap::new();
    for p in &entries {
        if let Some(name) = p.file_name().and_then(|n| n.to_str())
            && engines::is_proxy_name(name)
            && std::fs::symlink_metadata(p).is_ok_and(|m| m.is_file() && !crate::quick::import_is_link(&m))
        {
            proxy_by_lower.entry(name.to_ascii_lowercase()).or_default().push(name.to_string());
        }
    }
    let proxy_case_collisions: Vec<Vec<String>> = proxy_by_lower.into_values().filter(|v| v.len() > 1).collect();

    // Read Kiln game-files placement receipt if present (bounded; matches game_files::Receipts schema).
    let game_files_owned = read_game_files_receipts(game_dir);

    struct GameDll {
        rel: String,
        filename: String,
        bytes: Vec<u8>,
        cls: ClassifiedDll,
        owner: FileOwner,
        owner_label: String,
        chained_displaced: bool,
    }
    let mut raw_dlls: Vec<GameDll> = Vec::new();
    let mut dinput8_kiln_ok = false;
    let mut dinput8_foreign_present = false;
    let mut dinput8_case_collision = false;

    for names in &proxy_case_collisions {
        if names[0].eq_ignore_ascii_case(crate::install::PROXY) {
            dinput8_case_collision = true;
        }
    }

    for p in &entries {
        if over_budget() {
            break;
        }
        let Ok(meta) = std::fs::symlink_metadata(p) else { continue };
        if !meta.is_file() || crate::quick::import_is_link(&meta) {
            continue;
        }
        let Some(name) = p.file_name().and_then(|n| n.to_str()) else { continue };
        if !engines::is_proxy_name(name) {
            continue;
        }
        let Some(bytes) = read_dll(p) else { continue };
        let cls = classify_dll(name, &bytes, quick);
        let is_dinput8 = name.eq_ignore_ascii_case(crate::install::PROXY);
        let receipt_entry = receipt.and_then(|r| r.files.iter().find(|f| f.path.eq_ignore_ascii_case(name)));

        let (owner, owner_label) = if let Some(rf) = receipt_entry {
            let matches_kiln = cls.role == ComponentRole::KilnLoader
                && (quick || cls.class.sha256.as_deref() == Some(rf.sha256.as_str()));
            if matches_kiln {
                if is_dinput8 {
                    dinput8_kiln_ok = true;
                }
                (FileOwner::KilnReceipt, "Kiln (kiln/.install.json)".into())
            } else {
                if is_dinput8 {
                    dinput8_foreign_present = true;
                }
                (FileOwner::KilnReceiptReplaced, "Kiln (kiln/.install.json, replaced outside Kiln)".into())
            }
        } else if let Some(expected_sha) = game_files_owned.get(&name.to_ascii_lowercase()) {
            let matches_gf = quick || cls.class.sha256.as_deref().is_some_and(|h| h.eq_ignore_ascii_case(expected_sha));
            if matches_gf {
                (FileOwner::KilnGameFile, "Kiln (kiln/state/game-files.json)".into())
            } else if matches!(cls.role, ComponentRole::StockLoader | ComponentRole::ModifiedLoader) {
                let eng_name = cls.engine.map(Engine::name).unwrap_or("external loader");
                (FileOwner::ExternalLoader, format!("{eng_name} (outside Kiln)"))
            } else {
                (FileOwner::ExternalFile, "outside Kiln (replaced a Kiln game file)".into())
            }
        } else if matches!(cls.role, ComponentRole::StockLoader | ComponentRole::ModifiedLoader) {
            let eng_name = cls.engine.map(Engine::name).unwrap_or("external loader");
            (FileOwner::ExternalLoader, format!("{eng_name} (outside Kiln)"))
        } else if cls.role == ComponentRole::GameRuntime {
            (FileOwner::ExternalFile, "Enshrouded (game file)".into())
        } else {
            if is_dinput8 {
                if cls.role == ComponentRole::KilnLoader {
                    dinput8_kiln_ok = true;
                } else {
                    dinput8_foreign_present = true;
                }
            }
            (FileOwner::ExternalFile, "outside Kiln (not in kiln/.install.json)".into())
        };

        raw_dlls.push(GameDll {
            rel: name.to_string(),
            filename: name.to_string(),
            bytes,
            cls,
            owner,
            owner_label,
            chained_displaced: false,
        });
    }

    // Inspect active displaced `dinput8.dll` entries recorded in `receipt.replaced` and listed in `kiln/chain.ini`
    // (both [chain] and [late]).
    let active_chain_lines: Vec<String> = if !over_budget() {
        read_bounded(&game_dir.join(crate::paths::game::CHAIN), crate::chain::MAX_BYTES as u64)
            .map(|b| {
                let parsed = crate::chain::parse(&b);
                parsed
                    .chain
                    .into_iter()
                    .chain(parsed.late)
                    .filter(|e| e.status == crate::chain::EntryStatus::Ok && e.relative)
                    .map(|e| format!("kiln/{}", e.path.replace('\\', "/")))
                    .collect()
            })
            .unwrap_or_default()
    } else {
        Vec::new()
    };

    if let Some(r) = receipt {
        for rep in &r.replaced {
            if over_budget() {
                break;
            }
            if !rep.path.eq_ignore_ascii_case(crate::install::PROXY) || rep.action != ReplacedAction::Chained {
                continue;
            }
            let Some(chain_rel) = &rep.chain_path else { continue };
            let norm = chain_rel.replace('\\', "/");
            if !active_chain_lines.iter().any(|c| c.eq_ignore_ascii_case(&norm)) {
                continue;
            }
            let Some(resolved) = rel_ignoring_case(game_dir, &norm) else { continue };
            if raw_dlls.iter().any(|d| d.rel.eq_ignore_ascii_case(&resolved)) {
                continue;
            }
            let full = game_dir.join(&resolved);
            let Some(bytes) = read_dll(&full) else { continue };
            let fname = full.file_name().and_then(|n| n.to_str()).unwrap_or(&resolved).to_string();
            let mut cls = classify_dll(&fname, &bytes, quick);
            // Displaced dinput8.dll is a NativeProxy unless proven to be a stock loader.
            if cls.role == ComponentRole::NativeCompanion {
                cls.role = ComponentRole::NativeProxy;
            }
            raw_dlls.push(GameDll {
                rel: resolved,
                filename: fname,
                bytes,
                cls,
                owner: FileOwner::KilnChainedBackup,
                owner_label: "displaced dinput8.dll (chained by Kiln)".into(),
                chained_displaced: true,
            });
        }
    }

    // Inspect shared `dinput8-chain.ini` in the game folder (clean 0.1.2 companion layout or missing companion).
    let shared_chain = if !over_budget() { parse_chain_ini_in(game_dir) } else { None };
    let mut shared_chain_present: Vec<String> = Vec::new();
    let mut shared_chain_missing: Vec<String> = Vec::new();
    if let Some((_, ref entries)) = shared_chain {
        for rel in entries {
            if let Some(resolved) = rel_ignoring_case(game_dir, rel) {
                shared_chain_present.push(resolved.clone());
                if !raw_dlls.iter().any(|d| d.rel.eq_ignore_ascii_case(&resolved)) {
                    let full = game_dir.join(&resolved);
                    if !over_budget()
                        && let Some(bytes) = read_dll(&full)
                    {
                        let fname = full.file_name().and_then(|n| n.to_str()).unwrap_or(&resolved).to_string();
                        let cls = classify_dll(&fname, &bytes, quick);
                        raw_dlls.push(GameDll {
                            rel: resolved,
                            filename: fname,
                            bytes,
                            cls,
                            owner: FileOwner::ExternalFile,
                            owner_label: "chained via dinput8-chain.ini (outside Kiln)".into(),
                            chained_displaced: false,
                        });
                    }
                }
            } else {
                shared_chain_missing.push(rel.clone());
            }
        }
    }

    let raw_dll_names: Vec<String> = raw_dlls.iter().map(|d| d.filename.clone()).collect();
    let mut sibling_dlls: Vec<String> = raw_dll_names.clone();
    for p in &entries {
        if let Some(name) = p.file_name().and_then(|n| n.to_str())
            && p.extension().is_some_and(|e| e.eq_ignore_ascii_case("dll"))
            && std::fs::symlink_metadata(p).is_ok_and(|m| m.is_file() && !crate::quick::import_is_link(&m))
            && !sibling_dlls.iter().any(|s| s.eq_ignore_ascii_case(name))
        {
            sibling_dlls.push(name.to_string());
        }
    }
    let stock_loader_names: Vec<String> = raw_dlls
        .iter()
        .filter(|d| matches!(d.cls.role, ComponentRole::StockLoader | ComponentRole::ModifiedLoader | ComponentRole::KilnLoader))
        .map(|d| d.filename.clone())
        .collect();
    // In quick mode (before Play), rely on O(imports) PE IAT + is_input_proxy instead of raw multi-MiB
    // byte scans. In full mode, scan only against inspected proxy/chained DLLs (never ~30 unrelated game engine DLLs).
    let text_scan_siblings: &[String] = if quick { &[] } else { &raw_dll_names };

    let mut components: Vec<InventoryComponent> = Vec::new();
    let mut missing_from_imports: Vec<(String, String)> = Vec::new();

    for d in &raw_dlls {
        if over_budget() {
            break;
        }
        let mut deps = if d.cls.class.kind == ProxyKind::NotDll
            || matches!(d.cls.role, ComponentRole::KilnLoader | ComponentRole::StockLoader | ComponentRole::ModifiedLoader | ComponentRole::GameRuntime)
        {
            DllDeps::default()
        } else if d.rel.contains('/') {
            let mut local_siblings = sibling_dlls.clone();
            if let Some(parent) = game_dir.join(&d.rel).parent() {
                for p in engines::dlls_in(parent) {
                    if let Some(n) = p.file_name().and_then(|n| n.to_str())
                        && !local_siblings.iter().any(|s| s.eq_ignore_ascii_case(n))
                    {
                        local_siblings.push(n.to_string());
                    }
                }
            }
            analyze_dll_dependencies(&d.filename, &d.bytes, &local_siblings, text_scan_siblings, &stock_loader_names)
        } else {
            analyze_dll_dependencies(&d.filename, &d.bytes, &sibling_dlls, text_scan_siblings, &stock_loader_names)
        };
        // Also check if a non-loader root proxy (like xinput1_4.dll) imports a custom non-Win32 symbol from dinput8.dll
        // while dinput8.dll is Kiln's own loader (so the required custom dinput8.dll is absent!).
        if d.cls.role == ComponentRole::NativeProxy
            && !d.rel.eq_ignore_ascii_case(crate::install::PROXY)
            && dinput8_kiln_ok
            && !raw_dlls.iter().any(|x| x.chained_displaced)
            && let Ok(facts) = pe::code_facts(&d.bytes)
        {
            for (imp_lower, syms) in facts.imports {
                if imp_lower == crate::install::PROXY
                    && syms.iter().any(|s| !is_standard_proxy_import(&imp_lower, s))
                    && !deps.missing.iter().any(|x| x.eq_ignore_ascii_case(crate::install::PROXY))
                {
                    deps.missing.push(crate::install::PROXY.into());
                    deps.evidence.push(format!("imports custom companion symbol from missing {}", crate::install::PROXY));
                }
            }
        }
        for m in &deps.missing {
            missing_from_imports.push((d.rel.clone(), m.clone()));
        }

        let mut evidence = d.cls.evidence.clone();
        if !deps.evidence.is_empty() {
            evidence.push_str("; ");
            evidence.push_str(&deps.evidence.join("; "));
        }
        let mut dependencies = deps.local;
        for m in deps.missing {
            if !dependencies.iter().any(|x| x.eq_ignore_ascii_case(&m)) {
                dependencies.push(m);
            }
        }
        components.push(InventoryComponent {
            path: d.rel.clone(),
            filename: d.filename.clone(),
            role: d.cls.role,
            owner: d.owner,
            engine: d.cls.engine,
            evidence,
            group: None,
            dependencies,
            independent: matches!(d.owner, FileOwner::KilnReceipt | FileOwner::KilnGameFile)
                || shared_chain_present.iter().any(|s| s.eq_ignore_ascii_case(&d.rel)),
            incomplete: false,
            owner_label: d.owner_label.clone(),
        });
    }

    let kiln_loader_healthy = receipt.map(|_| dinput8_kiln_ok && !dinput8_foreign_present && !dinput8_case_collision);

    // Non-loader root proxies besides dinput8.dll (and besides Kiln-owned game_files like powrprof/UAL).
    let root_other_proxy_indices: Vec<usize> = components
        .iter()
        .enumerate()
        .filter(|(_, c)| {
            c.role == ComponentRole::NativeProxy
                && !c.path.contains('/')
                && !c.filename.eq_ignore_ascii_case(crate::install::PROXY)
                && c.owner != FileOwner::KilnGameFile
        })
        .map(|(i, _)| i)
        .collect();
    let root_foreign_dinput8_indices: Vec<usize> = components
        .iter()
        .enumerate()
        .filter(|(_, c)| {
            c.role == ComponentRole::NativeProxy
                && !c.path.contains('/')
                && c.filename.eq_ignore_ascii_case(crate::install::PROXY)
        })
        .map(|(i, _)| i)
        .collect();
    let chained_displaced_indices: Vec<usize> = components
        .iter()
        .enumerate()
        .filter(|(_, c)| c.owner == FileOwner::KilnChainedBackup && c.role == ComponentRole::NativeProxy)
        .map(|(i, _)| i)
        .collect();
    let unresolved_indices: Vec<usize> = components
        .iter()
        .enumerate()
        .filter(|(_, c)| c.role == ComponentRole::UnresolvedBinary && engines::is_proxy_name(&c.filename))
        .map(|(i, _)| i)
        .collect();

    let mut groups: Vec<ComponentGroup> = Vec::new();
    let mut issues: Vec<InventoryIssue> = Vec::new();
    let mut blocks_ready = false;
    let mut compatibility_unverified = false;
    let mut layout = DistributionLayout::Standard;

    // Case 1: Dual-case proxy collision on disk (e.g. dinput8.dll + DINPUT8.DLL on Linux).
    for names in &proxy_case_collisions {
        blocks_ready = true;
        layout = DistributionLayout::Incomplete;
        issues.push(InventoryIssue {
            kind: InventoryIssueKind::LoaderSlotCollision,
            files: names.clone(),
            installed_owner: receipt.map(|_| "Kiln (kiln/.install.json)".into()),
            missing_effect: Some("two files share one Windows proxy filename".into()),
            explanation: format!(
                "Two files match one Windows proxy slot ({}). Remove or move the extra copy so Windows and Proton resolve a single file.",
                names.join(" and ")
            ),
        });
    }

    // Case 2: Foreign dinput8.dll + coupled non-loader root proxy (e.g. xinput1_4.dll) -> mixed replacement in game folder.
    let coupled_with = |d8_list: &[usize]| -> Vec<usize> {
        root_other_proxy_indices
            .iter()
            .copied()
            .filter(|&oi| {
                let other_name = &components[oi].filename;
                is_input_proxy(other_name)
                    || components[oi]
                        .dependencies
                        .iter()
                        .any(|dep| dep.eq_ignore_ascii_case(crate::install::PROXY))
                    || d8_list.iter().any(|&di| {
                        components[di]
                            .dependencies
                            .iter()
                            .any(|dep| dep.eq_ignore_ascii_case(other_name))
                    })
            })
            .collect()
    };
    let coupled_foreign_others = coupled_with(&root_foreign_dinput8_indices);
    let coupled_chained_others = coupled_with(&chained_displaced_indices);

    if !root_foreign_dinput8_indices.is_empty() && !coupled_foreign_others.is_empty() {
        layout = DistributionLayout::MixedReplacement;
        blocks_ready = true;
        compatibility_unverified = true;
        let d8 = &components[root_foreign_dinput8_indices[0]];
        let d8_name = d8.filename.clone();
        let owner_label = d8.owner_label.clone();
        let others: Vec<String> = coupled_foreign_others.iter().map(|&i| components[i].filename.clone()).collect();
        let all_files: Vec<String> = std::iter::once(d8_name.clone()).chain(others.iter().cloned()).collect();
        let group_id = format!("mixed-native:{}", d8_name.to_ascii_lowercase());
        for &i in root_foreign_dinput8_indices.iter().chain(&coupled_foreign_others) {
            components[i].group = Some(group_id.clone());
            components[i].incomplete = true;
            components[i].independent = false;
        }
        let others_joined = others.join(", ");
        let stock_note = components
            .iter()
            .find(|c| c.role == ComponentRole::StockLoader && c.engine == Some(Engine::Eml))
            .map(|c| format!(" {} is identified as stock EML by binary evidence.", c.filename))
            .unwrap_or_default();
        issues.push(InventoryIssue {
            kind: InventoryIssueKind::LoaderSlotCollision,
            files: all_files.clone(),
            installed_owner: Some(owner_label.clone()),
            missing_effect: Some(format!(
                "omitting {d8_name} leaves {others_joined} incomplete; repairing Kiln restores Kiln's loader without confirming editor compatibility through chaining"
            )),
            explanation: format!(
                "{d8_name} (owner: {owner_label}) is paired with {others_joined} in the game folder.{stock_note} Repairing Kiln restores Kiln's dinput8.dll and backs up or chains the replaced file, but repair alone does not establish that an editor works through chaining (and omitting {d8_name} leaves {others_joined} incomplete)."
            ),
        });
        groups.push(ComponentGroup {
            id: group_id,
            label: all_files.join(" + "),
            members: all_files,
            missing: Vec::new(),
            clean: false,
            incomplete: true,
        });
    } else if kiln_loader_healthy == Some(true)
        && !chained_displaced_indices.is_empty()
        && !coupled_chained_others.is_empty()
    {
        // Case 3: Post-repair state — Kiln's own dinput8.dll IS healthy, while a displaced dinput8.dll
        // in kiln/chain/ + coupled root proxy (e.g. xinput1_4.dll) remain. Distinguish Kiln loader health from editor compatibility!
        layout = DistributionLayout::MixedReplacement;
        compatibility_unverified = true;
        let chained_paths: Vec<String> = chained_displaced_indices.iter().map(|&i| components[i].path.clone()).collect();
        let other_names: Vec<String> = coupled_chained_others.iter().map(|&i| components[i].filename.clone()).collect();
        let all_files: Vec<String> = chained_paths.iter().cloned().chain(other_names.iter().cloned()).collect();
        let group_id = "post-repair:chained-mixed".to_string();
        for &i in chained_displaced_indices.iter().chain(&coupled_chained_others) {
            components[i].group = Some(group_id.clone());
            components[i].independent = false;
        }
        issues.push(InventoryIssue {
            kind: InventoryIssueKind::UnverifiedChainedCoexistence,
            files: all_files.clone(),
            installed_owner: Some("Kiln (kiln/.install.json — dinput8.dll healthy)".into()),
            missing_effect: Some(format!(
                "Kiln's loader is healthy, but chaining {} alongside {} is unverified",
                chained_paths.join(", "),
                other_names.join(", ")
            )),
            explanation: format!(
                "Kiln's own loader (dinput8.dll) is restored and healthy, but {} (the displaced dinput8.dll) and {} remain in the game folder. Repairing Kiln alone does not establish that the editor works through chaining. Remove the conflicting editor files per its own uninstall steps (keeping Kiln's files and your blueprints), or switch to a separate Kiln/EMF download without a replacement dinput8.dll.",
                chained_paths.join(", "),
                other_names.join(", ")
            ),
        });
        groups.push(ComponentGroup {
            id: group_id,
            label: all_files.join(" + "),
            members: all_files,
            missing: Vec::new(),
            clean: false,
            incomplete: false,
        });
    } else if !shared_chain_missing.is_empty() || !missing_from_imports.is_empty() {
        // Case 4: Missing companion in dinput8-chain.ini or missing custom PE import (e.g. orphaned xinput1_4.dll).
        layout = DistributionLayout::Incomplete;
        let mut all_missing: Vec<String> = Vec::new();
        for m in shared_chain_missing.iter().chain(missing_from_imports.iter().map(|(_, m)| m)) {
            if !all_missing.iter().any(|x| x.eq_ignore_ascii_case(m)) {
                all_missing.push(m.clone());
            }
        }
        let mut affected: Vec<String> = Vec::new();
        for f in missing_from_imports.iter().map(|(f, _)| f.clone()).chain(
            (!shared_chain_missing.is_empty()).then(|| {
                shared_chain.as_ref().map(|(n, _)| n.clone()).unwrap_or_else(|| "dinput8-chain.ini".into())
            }),
        ) {
            if !affected.iter().any(|x| x.eq_ignore_ascii_case(&f)) {
                affected.push(f);
            }
        }
        for c in &mut components {
            if affected.iter().any(|a| a.eq_ignore_ascii_case(&c.path)) {
                c.group = Some("incomplete:companion".into());
                c.incomplete = true;
                c.independent = false;
            }
        }
        for m in &all_missing {
            components.push(InventoryComponent {
                path: m.clone(),
                filename: Path::new(m).file_name().and_then(|n| n.to_str()).unwrap_or(m).to_string(),
                role: ComponentRole::NativeCompanion,
                owner: FileOwner::Missing,
                engine: None,
                evidence: "referenced companion DLL is missing from the game folder".into(),
                group: Some("incomplete:companion".into()),
                dependencies: Vec::new(),
                independent: false,
                incomplete: true,
                owner_label: "missing on disk".into(),
            });
        }
        let kiln_note = if kiln_loader_healthy == Some(true) {
            "Kiln's own loader (dinput8.dll) is healthy, but "
        } else {
            ""
        };
        issues.push(InventoryIssue {
            kind: InventoryIssueKind::IncompleteComponent,
            files: affected.clone(),
            installed_owner: kiln_loader_healthy.map(|ok| {
                if ok { "Kiln (kiln/.install.json — dinput8.dll healthy)".into() } else { "Kiln (kiln/.install.json — repair needed)".into() }
            }),
            missing_effect: Some(format!("missing companion DLL(s): {}", all_missing.join(", "))),
            explanation: format!(
                "{kiln_note}{} is missing required companion DLL(s) ({}), so that component is incomplete.",
                affected.join(", "),
                all_missing.join(", ")
            ),
        });
        groups.push(ComponentGroup {
            id: "incomplete:companion".into(),
            label: affected.join(", "),
            members: affected,
            missing: all_missing,
            clean: false,
            incomplete: true,
        });
    } else if kiln_loader_healthy == Some(true) && !shared_chain_present.is_empty() {
        // Case 5: Clean chained companion in game folder without replacing Kiln's dinput8.dll!
        layout = DistributionLayout::ChainedCompanion;
        compatibility_unverified = true;
        groups.push(ComponentGroup {
            id: "chain:dinput8-chain.ini".into(),
            label: shared_chain_present.join(" + "),
            members: shared_chain_present,
            missing: Vec::new(),
            clean: true,
            incomplete: false,
        });
    }

    // Unresolved binaries under proxy names (e.g. non-DLL occupying dbghelp.dll / dinput8.dll / xinput1_4.dll,
    // or unrelated DLL occupying dbghelp.dll when NOT a recognized loader).
    if !unresolved_indices.is_empty() {
        if layout == DistributionLayout::Standard {
            layout = DistributionLayout::Incomplete;
        }
        for &ui in &unresolved_indices {
            let fname = components[ui].filename.clone();
            let ev = components[ui].evidence.clone();
            let owner_label = components[ui].owner_label.clone();
            issues.push(InventoryIssue {
                kind: InventoryIssueKind::UnresolvedProxyName,
                files: vec![fname.clone()],
                installed_owner: Some(owner_label.clone()),
                missing_effect: Some(format!("{fname} is not a recognized loader ({ev})")),
                explanation: format!(
                    "{fname} occupies a known proxy/loader filename without recognized loader evidence ({ev}; owner: {owner_label}). Kiln leaves the file untouched rather than treating it as a stock loader."
                ),
            });
        }
    }

    ComponentInventory {
        layout,
        blocks_ready,
        kiln_loader_healthy,
        compatibility_unverified,
        components,
        groups,
        issues,
    }
}

fn is_junk_dir_name(name: &str) -> bool {
    matches!(
        name.to_ascii_lowercase().as_str(),
        "__macosx" | "fomod" | "docs" | "doc" | "documentation" | "screenshots" | "licenses" | "licences" | "images"
    )
}

pub(crate) fn is_user_data_folder_name(name: &str) -> bool {
    matches!(
        name.to_ascii_lowercase().as_str(),
        "blueprints" | "schematics" | "saves" | "builds" | "structures" | "prefabs" | "worlds" | "characters" | "userdata" | "user_data"
    )
}

pub(crate) fn is_user_data_dir(dir: &Path) -> bool {
    fn walk(d: &Path, depth: usize, seen: &mut usize, has_file: &mut bool) -> bool {
        if depth > 8 || *seen > 512 {
            return false;
        }
        for e in std::fs::read_dir(d).into_iter().flatten().flatten() {
            *seen += 1;
            if *seen > 512 {
                return false;
            }
            let p = e.path();
            let Ok(m) = std::fs::symlink_metadata(&p) else { continue };
            if crate::quick::import_is_link(&m) {
                return false;
            }
            if m.is_file() {
                let low = e.file_name().to_string_lossy().to_ascii_lowercase();
                if crate::library::is_mod_or_code_name(&low) {
                    return false;
                }
                *has_file = true;
            } else if m.is_dir() && !walk(&p, depth + 1, seen, has_file) {
                return false;
            }
        }
        true
    }
    let mut seen = 0usize;
    let mut has_file = false;
    walk(dir, 0, &mut seen, &mut has_file) && has_file
}

fn classify_mod_dir(dir: &Path) -> Option<(Option<Engine>, String)> {
    if dir.join(crate::manifest::KILN_MANIFEST).is_file() {
        return Some((Some(Engine::Kiln), "Kiln mod (kiln.mod.json)".into()));
    }
    if dir.join(crate::manifest::NATIVE_MANIFEST).is_file() {
        return Some((Some(Engine::Kiln), "Kiln native mod (native.json)".into()));
    }
    if dir.join("mod.json").is_file() && dir.join("src").join("mod.lua").is_file() {
        if crate::shroudforge::is_sf_own_mod(dir) {
            return Some((Some(Engine::ShroudForge), "ShroudForge mod (mod.json + src/mod.lua)".into()));
        }
        return Some((Some(Engine::Eml), "EML mod (mod.json + src/mod.lua)".into()));
    }
    if dir.join("mod.json").is_file() {
        if crate::library::is_emf_lua(dir) || crate::library::emf_dll_mod_id(dir).is_some() {
            return Some((Some(Engine::Emf), "EMF mod (mod.json)".into()));
        }
        if crate::shroudforge::is_sf_mod(dir) {
            return Some((Some(Engine::ShroudForge), "ShroudForge package (mod.json)".into()));
        }
        if crate::engine_mods::has_xhl_plugin_ini(dir) {
            return Some((None, "XHL-Core plugin companion (native-plugin.ini)".into()));
        }
    }
    if dir.join("flame.json").is_file() {
        return Some((Some(Engine::Flame), "Flame mod (flame.json)".into()));
    }
    if dir.join("pack.toml").is_file() {
        return Some((Some(Engine::Enshwick), "Enshwick pack (pack.toml)".into()));
    }
    if dir.join("init.lua").is_file() {
        return Some((Some(Engine::Set), "Shrouded Engine Tweaks mod (init.lua)".into()));
    }
    if crate::engine_mods::has_xhl_plugin_ini(dir) {
        return Some((None, "XHL-Core plugin companion (native-plugin.ini)".into()));
    }
    if let Some(d) = engines::detect_folder(dir) {
        return Some((d.engine, d.reason));
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::pe::{build_test_dll, build_test_dll_with_imports};
    use std::sync::atomic::{AtomicUsize, Ordering};

    struct Tmp(PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn tmp(tag: &str) -> Tmp {
        static N: AtomicUsize = AtomicUsize::new(0);
        let n = N.fetch_add(1, Ordering::SeqCst);
        let p = std::env::temp_dir().join(format!("km-mixed-inv-{tag}-{}-{n}", std::process::id()));
        let _ = std::fs::remove_dir_all(&p);
        std::fs::create_dir_all(&p).unwrap();
        Tmp(p)
    }

    fn put(root: &Path, rel: &str, data: &[u8]) {
        let p = root.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, data).unwrap();
    }

    #[test]
    fn windows_system_dlls_are_strictly_disjoint_from_proxy_names() {
        for proxy in engines::PROXY_NAMES {
            assert!(
                !is_windows_system_dll(proxy),
                "proxy-interceptable DLL {proxy} must stay out of is_windows_system_dll so proxy/standard-import handling stays intact"
            );
        }
    }

    /// A package's own DLL under a name the game loads by itself reads its EML mods in the game folder
    /// (library::package_native_dll): a mod's DLL counts, a loader or a copy of the system's own DLL of that name never.
    #[test]
    fn only_a_mods_own_proxy_named_dll_counts_never_a_loader_or_the_systems_own() {
        let t = tmp("mod-proxy");
        let file = |name: &str, bytes: &[u8]| { put(&t.0, name, bytes); t.0.join(name) };
        assert!(is_mod_proxy_dll(&file("xinput1_4.dll", &build_test_dll(&["XInputGetState"], b"rusty_runtime.log"))));
        // Windows' own, by its version resource's product name (UTF-16)
        let product: Vec<u8> = "Microsoft\u{ae} Windows\u{ae} Operating System".encode_utf16().flat_map(|c| c.to_le_bytes()).collect();
        assert!(!is_mod_proxy_dll(&file("ms/xinput1_4.dll", &build_test_dll(&["XInputGetState"], &product))));
        // Wine's builtin one (its marker at 0x40, before the PE header this test DLL has at 0x80)
        let mut wine = build_test_dll(&["XInputGetState"], b"");
        wine[0x40..0x40 + pe::WINE_BUILTIN_MARKER.len()].copy_from_slice(pe::WINE_BUILTIN_MARKER.as_bytes());
        assert!(!is_mod_proxy_dll(&file("wine/xinput1_4.dll", &wine)));
        // loaders under those names: EML's, ShroudForge's bootstrap
        assert!(!is_mod_proxy_dll(&file("eml/dbghelp.dll", &build_test_dll(&[], b"EML_LOG_FILE_PATH"))));
        assert!(!is_mod_proxy_dll(&file("sf/winmm.dll", &build_test_dll(&["timeGetTime", "ShroudforgeStop"], b"shroudforge.log"))));
        // a mod DLL under a name the game does not load by itself is no proxy
        assert!(!is_mod_proxy_dll(&file("rusty_boot.dll", &build_test_dll(&["RustyBootStart"], b""))));
    }

    #[test]
    fn bcryptprimitives_and_audited_windows_system_dlls_are_accepted() {
        let added = [
            "bcryptprimitives.dll",
            "cryptbase.dll",
            "cryptnet.dll",
            "cryptsp.dll",
            "cryptui.dll",
            "dpapi.dll",
            "msasn1.dll",
            "schannel.dll",
            "sechost.dll",
            "d3d10core.dll",
            "d3d12core.dll",
            "dxcore.dll",
            "dxva2.dll",
            "ddraw.dll",
            "opencl.dll",
            "mscms.dll",
            "icm32.dll",
            "usp10.dll",
            "dciman32.dll",
            "evr.dll",
            "quartz.dll",
            "ksuser.dll",
            "rtworkq.dll",
            "mfcore.dll",
            "mfplay.dll",
            "msdmo.dll",
            "msvfw32.dll",
            "avifil32.dll",
            "wmvcore.dll",
            "winusb.dll",
            "bluetoothapis.dll",
            "xinputuap.dll",
            "wsock32.dll",
            "dhcpcsvc.dll",
            "dhcpcsvc6.dll",
            "httpapi.dll",
            "websocket.dll",
            "fwpuclnt.dll",
            "firewallapi.dll",
            "icmp.dll",
            "webservices.dll",
            "mprapi.dll",
            "shfolder.dll",
            "win32u.dll",
            "wintypes.dll",
            "coremessaging.dll",
            "windows.networking.dll",
            "windows.ui.dll",
            "oledlg.dll",
            "riched20.dll",
            "msftedit.dll",
            "xmllite.dll",
            "msxml3.dll",
            "msxml6.dll",
            "icu.dll",
            "icuin.dll",
            "icuuc.dll",
            "tdh.dll",
            "dbgeng.dll",
            "winsta.dll",
            "lz32.dll",
            "msdelta.dll",
            "apphelp.dll",
            "odbc32.dll",
            "winsqlite3.dll",
            "winscard.dll",
            "samlib.dll",
            "magnification.dll",
            "ninput.dll",
        ];
        for dll in added {
            assert!(is_windows_system_dll(dll), "expected {dll} to be recognized as a Windows system DLL");
        }

        // Rust-built DLL importing bcryptprimitives.dll (mixed case), other audited OS DLLs, and xinput1_4.dll.
        let bytes = build_test_dll_with_imports(
            &["RustyBootInit"],
            &[
                ("BcryptPrimitives.dll", &["ProcessPrng"]),
                ("cryptbase.dll", &["SystemFunction036"]),
                ("dpapi.dll", &["CryptProtectData"]),
                ("shfolder.dll", &["SHGetFolderPathW"]),
                ("cryptsp.dll", &["CryptAcquireContextW"]),
                ("dhcpcsvc.dll", &["DhcpRequestParams"]),
                ("winusb.dll", &["WinUsb_Initialize"]),
                ("d3d12core.dll", &["D3D12GetInterface"]),
                ("dxcore.dll", &["DXCoreCreateAdapterFactory"]),
                ("ksuser.dll", &["KsCreatePin"]),
                ("xinput1_4.dll", &["XInputGetState"]),
            ],
            b"rusty-boot-synthetic",
        );

        let solo = analyze_dll_dependencies("rusty_boot.dll", &bytes, &[], &[], &[]);
        assert!(solo.missing.is_empty(), "standard system imports must not be reported missing: {solo:?}");

        let paired = analyze_dll_dependencies(
            "rusty_boot.dll",
            &bytes,
            &["rusty_boot.dll".into(), "xinput1_4.dll".into()],
            &[],
            &[],
        );
        assert!(paired.missing.is_empty(), "paired xinput1_4.dll + system DLLs must have no missing deps: {paired:?}");
        assert_eq!(paired.local, vec!["xinput1_4.dll"]);

        // Full 0.1.2-style chained companion package with xinput1_4.dll + rusty_boot.dll importing bcryptprimitives.dll.
        let t = tmp("bcryptprimitives-pkg");
        let xinput = build_test_dll_with_imports(
            &["XInputGetState", "XInputSetState"],
            &[("bcryptprimitives.dll", &["ProcessPrng"]), ("dxcore.dll", &["DXCoreCreateAdapterFactory"])],
            b"rusty-xinput-synthetic",
        );
        put(&t.0, "dinput8-chain.ini", b"[Chain]\nrusty_boot.dll\nxinput1_4.dll\n");
        put(&t.0, "rusty_boot.dll", &bytes);
        put(&t.0, "xinput1_4.dll", &xinput);
        put(&t.0, "mods/rusty_core/mod.json", br#"{"id":"rusty_core","name":"Rusty Core","version":"0.1.2"}"#);
        put(&t.0, "mods/rusty_core/src/mod.lua", b"return {}");

        let inv = inspect_package(&t.0, None);
        assert_eq!(inv.layout, DistributionLayout::ChainedCompanion, "{inv:#?}");
        assert!(!inv.blocks_ready, "system DLL imports must not block package: {inv:#?}");
        assert!(inv.issues.is_empty(), "expected no issues: {inv:#?}");
        assert!(inv.components.iter().all(|c| c.owner != FileOwner::Missing && !c.incomplete), "{inv:#?}");
    }

    #[test]
    fn real_missing_custom_companion_dll_is_still_rejected() {
        let bytes = build_test_dll_with_imports(
            &["ModInit"],
            &[
                ("bcryptprimitives.dll", &["ProcessPrng"]),
                ("missing_custom_companion.dll", &["CustomInit"]),
            ],
            b"custom-companion-user",
        );
        let deps = analyze_dll_dependencies("mod_main.dll", &bytes, &[], &[], &[]);
        assert_eq!(deps.missing, vec!["missing_custom_companion.dll"]);

        let t = tmp("missing-custom");
        let dll_path = t.0.join("mod_main.dll");
        std::fs::write(&dll_path, &bytes).unwrap();
        let inv = inspect_dll_file(&dll_path, None).expect("missing companion must produce blocking inventory");
        assert_eq!(inv.layout, DistributionLayout::Incomplete);
        assert!(inv.blocks_ready);
        assert!(
            inv.issues.iter().any(|i| {
                i.kind == InventoryIssueKind::IncompleteComponent
                    && i.explanation.contains("missing_custom_companion.dll")
                    && !i.explanation.contains("bcryptprimitives.dll")
            }),
            "{inv:#?}"
        );
    }

    #[test]
    fn proxy_dll_detection_and_standard_vs_custom_proxy_imports_stay_intact() {
        // Proxy DLL classification for dinput8, xinput1_4, winmm, and version remains NativeProxy.
        for (name, export) in [
            ("dinput8.dll", "DirectInput8Create"),
            ("xinput1_4.dll", "XInputGetState"),
            ("winmm.dll", "timeGetTime"),
            ("version.dll", "GetFileVersionInfoW"),
        ] {
            let bytes = build_test_dll(&[export], b"synthetic-native-proxy");
            let cls = classify_dll(name, &bytes, false);
            assert_eq!(cls.role, ComponentRole::NativeProxy, "{name} should remain NativeProxy");
            assert!(engines::is_proxy_name(name));
        }

        // Standard Win32 imports from non-input proxies (winmm.dll, version.dll, dxgi.dll) do not couple or mark missing.
        let std_proxy_caller = build_test_dll_with_imports(
            &["ModInit"],
            &[
                ("winmm.dll", &["timeGetTime"]),
                ("version.dll", &["GetFileVersionInfoW"]),
                ("dxgi.dll", &["CreateDXGIFactory1"]),
                ("dbghelp.dll", &["SymInitialize"]),
                ("iphlpapi.dll", &["GetAdaptersAddresses"]),
                ("powrprof.dll", &["PowerGetActiveScheme"]),
                ("cfgmgr32.dll", &["CM_Get_Device_IDW"]),
            ],
            b"uses-standard-win32-proxies",
        );
        let siblings = vec![
            "mod.dll".into(),
            "winmm.dll".into(),
            "version.dll".into(),
            "dxgi.dll".into(),
        ];
        let deps = analyze_dll_dependencies("mod.dll", &std_proxy_caller, &siblings, &siblings, &[]);
        assert!(deps.local.is_empty(), "standard Win32 proxy calls must not couple to sibling proxies: {deps:?}");
        assert!(deps.missing.is_empty(), "standard Win32 proxy calls must not flag missing: {deps:?}");

        // Custom non-Win32 import from a sibling winmm.dll still couples.
        let custom_winmm = build_test_dll_with_imports(
            &["ModInit"],
            &[("winmm.dll", &["CustomModBridgeInit"])],
            b"uses-custom-winmm",
        );
        let deps_winmm = analyze_dll_dependencies("mod.dll", &custom_winmm, &siblings, &[], &[]);
        assert_eq!(deps_winmm.local, vec!["winmm.dll"]);

        // Custom non-Win32 import from absent dinput8.dll / xinput1_4.dll is still flagged missing.
        let custom_input_proxy = build_test_dll_with_imports(
            &["XInputGetState"],
            &[
                ("dinput8.dll", &["EditorToggleMenu"]),
                ("bcryptprimitives.dll", &["ProcessPrng"]),
            ],
            b"orphan-xinput",
        );
        let deps_missing_d8 = analyze_dll_dependencies("xinput1_4.dll", &custom_input_proxy, &[], &[], &[]);
        assert_eq!(deps_missing_d8.missing, vec!["dinput8.dll"]);

        // Mixed replacement package (dinput8.dll + xinput1_4.dll) still triggers MixedReplacement even with system imports.
        let t = tmp("mixed-proxy-intact");
        let d8 = build_test_dll_with_imports(
            &["DirectInput8Create"],
            &[("bcryptprimitives.dll", &["ProcessPrng"])],
            b"mixed-dinput8",
        );
        let xi = build_test_dll_with_imports(
            &["XInputGetState"],
            &[("bcryptprimitives.dll", &["ProcessPrng"])],
            b"mixed-xinput",
        );
        put(&t.0, "dinput8.dll", &d8);
        put(&t.0, "xinput1_4.dll", &xi);
        let inv = inspect_package(&t.0, None);
        assert_eq!(inv.layout, DistributionLayout::MixedReplacement, "{inv:#?}");
        assert!(inv.blocks_ready);
        assert!(inv.issues.iter().any(|i| i.kind == InventoryIssueKind::LoaderSlotCollision));
        assert!(inv.issues.iter().any(|i| i.kind == InventoryIssueKind::MultiProxyConflict));
    }
}
