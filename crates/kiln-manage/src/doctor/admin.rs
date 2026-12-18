//! Kiln Doctor's administrator-only Windows fixes (owner 2026-12-12: "UAC prompts"; catalog #23;
//! docs/kiln/launcher/doctor.md "Windows settings"). Windows settings outside the game folder that stop the game from
//! loading Kiln, each fixed behind Windows' own administrator prompt (UAC), each with an Undo.
//!
//! **The allowlist** ([`Action`]): nothing else can be changed, and only these values, found by the helper itself:
//! - `ifeo-debugger`: `Debugger` on `HKLM\...\Image File Execution Options\enshrouded.exe` (and on its UseFilter
//!   subkeys for this game's exe): Windows starts that program instead of the game. Removed.
//! - `ifeo-verifier`: Application Verifier on the same keys (`VerifierDlls`, and the verifier bit 0x100 of
//!   `GlobalFlag`; its other bits stay). Removed.
//! - `appcompat-layer`: all-users compatibility layers (`HKLM\...\AppCompatFlags\Layers`) for the game's exes
//!   (`enshrouded.exe`, `enshrouded_server.exe`), `<game>\shroudforge\shroudforge.exe`, and `kiln-launcher.exe`:
//!   elevation layers (`RUNASADMIN`, `RUNASHIGHEST`, `ELEVATECREATEPROCESS`) and Windows compatibility modes go;
//!   display settings and custom flags stay.
//! - `knowndlls-dinput8` (**lowers a Windows protection**): a `KnownDLLs` entry for `dinput8.dll`. Removed (Windows'
//!   default list has no such entry); takes effect after a restart.
//! - `mitigation-prefer-system32` (**lowers a Windows protection**): exploit protection's "Prefer System32 images" in
//!   `MitigationOptions` of `IFEO\enshrouded.exe` (and its UseFilter subkeys for this exe). Set back to Windows' default
//!   for the game only; every other mitigation bit stays.
//!
//! **Detection** ([`scan`]) runs unelevated: reading HKLM needs no administrator rights.
//!
//! **The repair** runs in a minimal elevated helper: the launcher passes a bounded hex plan directly to its own exe
//! with [`HELPER_ARG`] and the `runas` verb (UAC). The helper ([`run_plan`]) accepts only a plan that names one
//! [`Action`] and the hashes of the values the preview showed ([`Entry::hash`]): it lists the candidates itself from the
//! compiled-in places, changes exactly those whose hash the plan names and only if every hash still matches one
//! (otherwise nothing: a value that changed since the preview is refused). No key, value name or data crosses from the
//! unelevated side, except the game exe's path, which only selects among this game's entries. Before any change it
//! records the exact old values in `HKLM\SOFTWARE\Kiln\Doctor\Undo\<request>` ([`UNDO_KEY`]): a key ordinary users can
//! read but not write, so Undo can never be made to write data the player didn't have. Undo ([`Plan::Undo`]) writes
//! the old values back only while the values are still as the repair left them, then deletes the record. The helper
//! shows no window, uses no network, writes no file and reports by exit code ([`Exit`]).
//!
//! **Protections**: the two that lower a Windows protection are never offered among other fixes; the page says plainly
//! what is lowered and why, the player chooses it on its own, the choice is remembered ([`Choices`]) and Undo puts the
//! protection back. A declined UAC prompt changes nothing and is not an error ([`Elevated::Declined`]).

use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// The launcher's one-shot elevated mode: `<launcher> --kiln-doctor-elevated <choice> <hex plan>`.
pub const HELPER_ARG: &str = "--kiln-doctor-elevated";
/// `HKLM\` + this: the game's Image File Execution Options.
pub const IFEO: &str = r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\enshrouded.exe";
/// `HKLM\` + this: all-users compatibility layers, one value per program path.
pub const LAYERS: &str = r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
/// `HKLM\` + this: KnownDLLs.
pub const KNOWN_DLLS: &str = r"SYSTEM\CurrentControlSet\Control\Session Manager\KnownDLLs";
/// `HKLM\` + this: the helper's undo records (admin-only: users can read, not write).
pub const UNDO_KEY: &str = r"SOFTWARE\Kiln\Doctor\Undo";
/// The game's exe name: every key and value here is about it.
pub const GAME_EXE: &str = "enshrouded.exe";
/// A plan larger than this is refused.
pub const PLAN_MAX: u64 = 8 * 1024;
/// An undo record larger than this is not written (nor read).
pub const RECORD_MAX: usize = 64 * 1024;
/// `GlobalFlag`'s Application Verifier bit (FLG_APPLICATION_VERIFIER).
pub const FLG_APPLICATION_VERIFIER: u32 = 0x100;
/// `MitigationOptions`: the "Prefer System32 images" field (PROCESS_CREATION_MITIGATION_POLICY_IMAGE_LOAD_PREFER_SYSTEM32
/// in WinBase.h: 2 bits at 60; 1 = always on, 2 = always off, 0 = Windows' default).
pub const PREFER_SYSTEM32_SHIFT: u32 = 60;
pub const PREFER_SYSTEM32_MASK: u64 = 0x3 << PREFER_SYSTEM32_SHIFT;
pub const PREFER_SYSTEM32_ON: u64 = 0x1 << PREFER_SYSTEM32_SHIFT;

// ---------------------------------------------------------------- the registry

/// A registry value's data.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "kebab-case")]
pub enum RegData {
    Sz(String),
    ExpandSz(String),
    MultiSz(Vec<String>),
    Dword(u32),
    /// As hex text (`"0x..."`): a 64-bit number does not survive JavaScript's numbers.
    Qword(#[serde(with = "qword_text")] u64),
    Binary(Vec<u8>),
    /// Any other type (its number and bytes): never written by the Doctor except back as it was.
    Other { kind: u32, bytes: Vec<u8> },
}

/// A QWORD as `"0x<16 hex digits>"`; a plain number is read too.
mod qword_text {
    use serde::{Deserialize, Deserializer, Serializer};

    pub fn serialize<S: Serializer>(v: &u64, s: S) -> std::result::Result<S::Ok, S::Error> {
        s.serialize_str(&format!("0x{v:016x}"))
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(d: D) -> std::result::Result<u64, D::Error> {
        #[derive(Deserialize)]
        #[serde(untagged)]
        enum Either {
            Text(String),
            Number(u64),
        }
        match Either::deserialize(d)? {
            Either::Number(n) => Ok(n),
            Either::Text(t) => {
                let hex = t.strip_prefix("0x").or_else(|| t.strip_prefix("0X")).ok_or_else(|| serde::de::Error::custom("a QWORD is 0x<hex>"))?;
                u64::from_str_radix(hex, 16).map_err(serde::de::Error::custom)
            }
        }
    }
}

impl RegData {
    /// The data in words for a preview: text as it is, numbers in hex, bytes as hex pairs.
    pub fn text(&self) -> String {
        match self {
            RegData::Sz(s) | RegData::ExpandSz(s) => s.clone(),
            RegData::MultiSz(v) => v.join("; "),
            RegData::Dword(n) => format!("0x{n:08x}"),
            RegData::Qword(n) => format!("0x{n:016x}"),
            RegData::Binary(b) | RegData::Other { bytes: b, .. } => b.iter().map(|x| format!("{x:02x}")).collect::<Vec<_>>().join(" "),
        }
    }

    fn string(&self) -> Option<&str> {
        match self {
            RegData::Sz(s) | RegData::ExpandSz(s) => Some(s),
            _ => None,
        }
    }
}

/// HKLM (the 64-bit view), as the Doctor reads and the helper changes it. Key paths are relative to HKLM, `\`
/// separated. The Windows one is [`win::Hklm`]; tests use [`Fake`]. A missing key reads as empty, never as an error.
pub trait Registry {
    fn value(&self, key: &str, name: &str) -> Result<Option<RegData>>;
    /// Every value of `key` (name, data).
    fn values(&self, key: &str) -> Result<Vec<(String, RegData)>>;
    /// The names of `key`'s subkeys.
    fn subkeys(&self, key: &str) -> Result<Vec<String>>;
    /// Writes a value, making the key when it is not there.
    fn set(&mut self, key: &str, name: &str, data: &RegData) -> Result<()>;
    /// Removes a value (Ok when it is gone already).
    fn delete(&mut self, key: &str, name: &str) -> Result<()>;
    /// Removes a key without subkeys (Ok when it is gone already). Used for the helper's own undo records only.
    fn delete_key(&mut self, key: &str) -> Result<()>;
}

/// An in-memory registry for tests (keys compared without case, as Windows does).
#[derive(Debug, Clone, Default)]
pub struct Fake {
    /// lower-case key -> (value name -> (name as written, data)); keys made by [`Registry::set`] or [`Fake::put`].
    keys: BTreeMap<String, BTreeMap<String, (String, RegData)>>,
    /// The write with this number (counted from 0, failed ones too) fails, to test rollback.
    pub fail_at: Option<usize>,
    #[cfg(test)]
    pub unreadable: Option<String>,
    /// Writes tried so far.
    pub writes: usize,
}

impl Fake {
    pub fn put(&mut self, key: &str, name: &str, data: RegData) {
        self.keys.entry(key.to_lowercase()).or_default().insert(name.to_lowercase(), (name.to_string(), data));
    }

    fn write(&mut self) -> Result<()> {
        let n = self.writes;
        self.writes += 1;
        if self.fail_at == Some(n) {
            return Err(Error::new(ErrorCode::Permission, "access denied (test)"));
        }
        Ok(())
    }
}

impl Registry for Fake {
    fn value(&self, key: &str, name: &str) -> Result<Option<RegData>> {
        #[cfg(test)]
        if self.unreadable.as_deref() == Some(name) {
            return Err(Error::new(ErrorCode::Permission, "could not read setting (test)"));
        }
        Ok(self.keys.get(&key.to_lowercase()).and_then(|k| k.get(&name.to_lowercase())).map(|(_, d)| d.clone()))
    }

    fn values(&self, key: &str) -> Result<Vec<(String, RegData)>> {
        Ok(self.keys.get(&key.to_lowercase()).map(|k| k.values().cloned().collect()).unwrap_or_default())
    }

    fn subkeys(&self, key: &str) -> Result<Vec<String>> {
        let prefix = format!("{}\\", key.to_lowercase());
        let mut out: Vec<String> = self
            .keys
            .keys()
            .filter_map(|k| k.strip_prefix(&prefix))
            .filter_map(|rest| rest.split('\\').next())
            .map(str::to_string)
            .collect();
        out.dedup();
        Ok(out)
    }

    fn set(&mut self, key: &str, name: &str, data: &RegData) -> Result<()> {
        self.write()?;
        self.put(key, name, data.clone());
        Ok(())
    }

    fn delete(&mut self, key: &str, name: &str) -> Result<()> {
        self.write()?;
        if let Some(k) = self.keys.get_mut(&key.to_lowercase()) {
            k.remove(&name.to_lowercase());
        }
        Ok(())
    }

    fn delete_key(&mut self, key: &str) -> Result<()> {
        self.write()?;
        self.keys.remove(&key.to_lowercase());
        Ok(())
    }
}

// ---------------------------------------------------------------- the allowlist

/// The fixes the helper may carry out: nothing else.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum Action {
    IfeoDebugger,
    IfeoVerifier,
    AppcompatLayer,
    KnowndllsDinput8,
    MitigationPreferSystem32,
}

pub const ACTIONS: [Action; 5] =
    [Action::IfeoDebugger, Action::IfeoVerifier, Action::AppcompatLayer, Action::KnowndllsDinput8, Action::MitigationPreferSystem32];

impl Action {
    /// Its id (the finding's too).
    pub fn id(self) -> &'static str {
        match self {
            Action::IfeoDebugger => "ifeo-debugger",
            Action::IfeoVerifier => "ifeo-verifier",
            Action::AppcompatLayer => "appcompat-layer",
            Action::KnowndllsDinput8 => "knowndlls-dinput8",
            Action::MitigationPreferSystem32 => "mitigation-prefer-system32",
        }
    }

    pub fn from_id(id: &str) -> Option<Action> {
        ACTIONS.into_iter().find(|a| a.id() == id)
    }

    /// Fixing it lowers a Windows protection: chosen on its own, never among other fixes.
    pub fn lowers_protection(self) -> bool {
        matches!(self, Action::KnowndllsDinput8 | Action::MitigationPreferSystem32)
    }
}

/// One registry value a fix changes: where, what it is now and what it becomes (None: removed).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Entry {
    /// Relative to HKLM.
    pub key: String,
    pub name: String,
    pub data: RegData,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub after: Option<RegData>,
}

impl Entry {
    /// The fingerprint a plan names this value by: its key, name and data (case of the key ignored).
    pub fn hash(&self) -> String {
        let data = serde_json::to_string(&self.data).unwrap_or_default();
        crate::hash::sha256_hex(format!("{}\0{}\0{data}", self.key.to_lowercase(), self.name.to_lowercase()).as_bytes())
    }
}

/// `path` is a full local Windows path whose file is the game's exe (`C:\...\enshrouded.exe`, `\\?\C:\...`).
pub fn is_game_exe_path(path: &str) -> bool {
    crate::compat_layers::is_valid_local_windows_path(path)
        && crate::compat_layers::program(path).eq_ignore_ascii_case(GAME_EXE)
}

/// `path` is a full local Windows path to `enshrouded.exe` or `enshrouded_server.exe`.
pub fn is_supported_game_exe(path: &str) -> bool {
    crate::compat_layers::is_valid_local_windows_path(path)
        && crate::compat_layers::GAME_EXES
            .iter()
            .any(|exe| crate::compat_layers::program(path).eq_ignore_ascii_case(exe))
}

fn game_dir_of(exe: &str) -> Option<std::path::PathBuf> {
    let stripped = exe.strip_prefix(r"\\?\").unwrap_or(exe);
    let idx = stripped.rfind(['\\', '/'])?;
    if idx < 2 {
        return None;
    }
    Some(std::path::PathBuf::from(&stripped[..idx]))
}

/// Second guard for `HKLM\...\AppCompatFlags\Layers` value names: only local Windows paths to the game's exes,
/// `shroudforge\shroudforge.exe`, or `kiln-launcher.exe`.
fn is_allowed_layer_target(path: &str) -> bool {
    if !crate::compat_layers::is_valid_local_windows_path(path) {
        return false;
    }
    let p = crate::compat_layers::norm(path);
    let file = p.rsplit('\\').next().unwrap_or("");
    crate::compat_layers::GAME_EXES.iter().any(|exe| file == *exe)
        || file == crate::compat_layers::LAUNCHER_EXE
        || p.ends_with(&format!(r"\{}", crate::compat_layers::SHROUDFORGE_REL))
}

/// Two Windows paths name the same file (case and separators ignored, `\\?\` dropped).
fn same_path(a: &str, b: &str) -> bool {
    let norm = |s: &str| s.strip_prefix(r"\\?\").unwrap_or(s).replace('/', "\\").trim_end_matches('\\').to_lowercase();
    norm(a) == norm(b)
}

/// The IFEO keys that apply to this game: `IFEO\enshrouded.exe` itself, and each UseFilter subkey whose `FilterFullPath`
/// is this exe.
fn ifeo_keys(reg: &dyn Registry, exe: &str) -> Result<Vec<String>> {
    let mut keys = vec![IFEO.to_string()];
    if !matches!(reg.value(IFEO, "UseFilter")?, Some(RegData::Dword(1))) {
        return Ok(keys);
    }
    for sub in reg.subkeys(IFEO)? {
        if sub.contains('\\') || sub.is_empty() || sub.chars().any(char::is_control) {
            continue;
        }
        let key = format!(r"{IFEO}\{sub}");
        if reg.value(&key, "FilterFullPath")?.as_ref().and_then(RegData::string).is_some_and(|p| is_game_exe_path(p) && same_path(p, exe)) {
            keys.push(key);
        }
    }
    Ok(keys)
}

/// A `GlobalFlag` value as a number (REG_DWORD, or REG_SZ in hex `0x...` or decimal).
fn global_flag(d: &RegData) -> Option<u32> {
    match d {
        RegData::Dword(n) => Some(*n),
        RegData::Sz(s) => {
            let s = s.trim();
            match s.strip_prefix("0x").or_else(|| s.strip_prefix("0X")) {
                Some(h) => u32::from_str_radix(h, 16).ok(),
                None => s.parse().ok(),
            }
        }
        _ => None,
    }
}

/// `MitigationOptions`' first 64 bits (REG_QWORD, or the first 8 bytes of REG_BINARY, little endian).
fn mitigation_bits(d: &RegData) -> Option<u64> {
    match d {
        RegData::Qword(n) => Some(*n),
        RegData::Binary(b) if b.len() >= 8 => Some(u64::from_le_bytes(b[..8].try_into().ok()?)),
        _ => None,
    }
}

fn with_mitigation_bits(d: &RegData, bits: u64) -> Option<RegData> {
    match d {
        RegData::Qword(_) => Some(RegData::Qword(bits)),
        RegData::Binary(b) if b.len() >= 8 => {
            let mut b = b.clone();
            b[..8].copy_from_slice(&bits.to_le_bytes());
            Some(RegData::Binary(b))
        }
        _ => None,
    }
}

/// A layer value's flags (markers left out).
pub fn layer_flags(value: &str) -> Vec<String> {
    crate::compat_layers::layer_flags(value)
}

/// The values action `a` would change now, each with what it becomes. The helper and the scan both use this: nothing
/// outside these places is ever a candidate.
pub fn candidates(reg: &dyn Registry, a: Action, exe: &str) -> Result<Vec<Entry>> {
    let mut out = Vec::new();
    let exe_ok = if a == Action::AppcompatLayer {
        is_supported_game_exe(exe)
    } else {
        is_game_exe_path(exe)
    };
    if !exe_ok {
        return Err(Error::invalid("Expected a local path to enshrouded.exe."));
    }
    let entry = |key: &str, name: &str, data: RegData, after: Option<RegData>| Entry { key: key.to_string(), name: name.to_string(), data, after };
    match a {
        Action::IfeoDebugger => {
            for key in ifeo_keys(reg, exe)? {
                if let Some(d) = reg.value(&key, "Debugger")? {
                    out.push(entry(&key, "Debugger", d, None));
                }
            }
        }
        Action::IfeoVerifier => {
            for key in ifeo_keys(reg, exe)? {
                if let Some(d) = reg.value(&key, "VerifierDlls")? {
                    out.push(entry(&key, "VerifierDlls", d, None));
                }
                if let Some(d) = reg.value(&key, "GlobalFlag")?
                    && let Some(n) = global_flag(&d).filter(|n| n & FLG_APPLICATION_VERIFIER != 0)
                {
                    let rest = n & !FLG_APPLICATION_VERIFIER;
                    let after = (rest != 0).then(|| match &d {
                        RegData::Sz(_) => RegData::Sz(format!("0x{rest:08x}")),
                        _ => RegData::Dword(rest),
                    });
                    out.push(entry(&key, "GlobalFlag", d, after));
                }
            }
        }
        Action::AppcompatLayer => {
            let Some(game_dir) = game_dir_of(exe) else {
                return Err(Error::invalid("Expected a local path to enshrouded.exe."));
            };
            for (name, d) in reg.values(LAYERS)? {
                if !crate::compat_layers::is_valid_local_windows_path(&name)
                    || !crate::compat_layers::is_doctor_target(&name, &game_dir, "", None)
                {
                    continue;
                }
                if crate::compat_layers::value_text(&d).is_none_or(|s| s.contains('\0')) {
                    continue; // not text, or text with a NUL inside: allowed() refuses to write such data back
                }
                let Some(after) = crate::compat_layers::after_reg_data(&d) else {
                    continue; // display settings only: nothing that breaks starts or stops Kiln
                };
                out.push(entry(LAYERS, &name, d, after));
            }
            out.sort_by(|a, b| a.name.to_lowercase().cmp(&b.name.to_lowercase()));
            out.truncate(16);
        }
        Action::KnowndllsDinput8 => {
            for (name, d) in reg.values(KNOWN_DLLS)? {
                if d.string().is_some_and(|s| s.trim().eq_ignore_ascii_case("dinput8.dll")) {
                    out.push(entry(KNOWN_DLLS, &name, d, None));
                }
            }
        }
        Action::MitigationPreferSystem32 => {
            for key in ifeo_keys(reg, exe)? {
                if let Some(d) = reg.value(&key, "MitigationOptions")?
                    && let Some(bits) = mitigation_bits(&d).filter(|b| b & PREFER_SYSTEM32_MASK == PREFER_SYSTEM32_ON)
                    && let Some(after) = with_mitigation_bits(&d, bits & !PREFER_SYSTEM32_MASK)
                {
                    out.push(entry(&key, "MitigationOptions", d, Some(after)));
                }
            }
        }
    }
    out.retain(|e| allowed(&e.key, &e.name, Some(&e.data)) && allowed(&e.key, &e.name, e.after.as_ref()));
    Ok(out)
}

/// A change the helper may write (to apply or to undo): only the allowlisted places, names and data shapes. A second
/// guard after [`candidates`]: undo records are checked with it too.
pub fn allowed(key: &str, name: &str, data: Option<&RegData>) -> bool {
    if key.chars().chain(name.chars()).any(char::is_control) || data.and_then(RegData::string).is_some_and(|s| s.contains('\0')) {
        return false;
    }
    let ifeo_key = {
        let k = key.to_lowercase();
        let base = IFEO.to_lowercase();
        k == base || k.strip_prefix(&format!("{base}\\")).is_some_and(|sub| !sub.is_empty() && !sub.contains('\\'))
    };
    let text = |d: Option<&RegData>| d.is_none_or(|d| d.string().is_some());
    if ifeo_key {
        return match name.to_lowercase().as_str() {
            "debugger" | "verifierdlls" => text(data),
            "globalflag" => data.is_none_or(|d| global_flag(d).is_some()),
            "mitigationoptions" => data.is_none_or(|d| mitigation_bits(d).is_some()),
            _ => false,
        };
    }
    if key.eq_ignore_ascii_case(LAYERS) {
        let layer_text = data.is_none_or(|d| crate::compat_layers::value_text(d).is_some_and(|s| !s.contains('\0')));
        return is_allowed_layer_target(name) && layer_text;
    }
    if key.eq_ignore_ascii_case(KNOWN_DLLS) {
        return (name.eq_ignore_ascii_case("dinput8") || name.eq_ignore_ascii_case("dinput8.dll"))
            && data.is_none_or(|d| d.string().is_some_and(|s| s.eq_ignore_ascii_case("dinput8.dll")));
    }
    false
}

// ---------------------------------------------------------------- the plan and the helper

/// What the launcher asks the elevated helper. Written and read as a [`PlanFile`] and strictly checked by
/// [`Plan::parse`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Plan {
    /// Carry out `action` on exactly the values whose [`Entry::hash`] is in `expect`.
    Apply { request: String, action: Action, exe: String, expect: Vec<String> },
    /// Put back what the repair with this request changed (its record in [`UNDO_KEY`]).
    Undo { request: String, record: String, digest: String },
}

/// The plan (JSON): `{"format":1,"op":"apply","request":..,"action":..,"exe":..,"expect":[..]}` or
/// `{"format":1,"op":"undo","request":..,"record":..,"expect":[..]}`. Any other field is refused.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct PlanFile {
    pub format: u32,
    /// `apply` or `undo`.
    pub op: String,
    pub request: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action: Option<Action>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exe: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expect: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub record: Option<String>,
}

fn is_hex(s: &str, len: usize) -> bool {
    s.len() == len && s.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

impl Plan {
    /// The plan's bytes.
    pub fn to_bytes(&self) -> Vec<u8> {
        let f = match self {
            Plan::Apply { request, action, exe, expect } => PlanFile {
                format: 1, op: "apply".into(), request: request.clone(), action: Some(*action), exe: Some(exe.clone()), expect: Some(expect.clone()), record: None,
            },
            Plan::Undo { request, record, digest } => PlanFile {
                format: 1, op: "undo".into(), request: request.clone(), action: None, exe: None, expect: Some(vec![digest.clone()]), record: Some(record.clone()),
            },
        };
        serde_json::to_vec(&f).unwrap_or_default()
    }

    /// Reads and checks a plan's bytes: format 1, a 128-bit request id, and either an allowlisted action with the
    /// game's exe path and 1 to 16 value hashes, or an undo of a record id and digest. Nothing else.
    pub fn parse(bytes: &[u8]) -> Result<Plan> {
        let bad = |why: &str| Error::new(ErrorCode::Refused, format!("Kiln Doctor's plan is not allowed: {why}"));
        if bytes.len() as u64 > PLAN_MAX {
            return Err(bad("too large"));
        }
        let f: PlanFile = serde_json::from_slice(bytes).map_err(|e| bad(&e.to_string()))?;
        if f.format != 1 || !is_hex(&f.request, 32) {
            return Err(bad("format or request id"));
        }
        match (f.op.as_str(), f.action, f.exe, f.expect, f.record) {
            ("apply", Some(action), Some(exe), Some(expect), None) => {
                let exe_ok = if action == Action::AppcompatLayer {
                    is_supported_game_exe(&exe)
                } else {
                    is_game_exe_path(&exe)
                };
                if !exe_ok {
                    return Err(bad("the game's exe path"));
                }
                if expect.is_empty() || expect.len() > 16 || !expect.iter().all(|h| is_hex(h, 64)) {
                    return Err(bad("the values to change"));
                }
                Ok(Plan::Apply { request: f.request, action, exe, expect })
            }
            ("undo", None, None, Some(expect), Some(record)) if is_hex(&record, 32) && expect.len() == 1 && is_hex(&expect[0], 64) =>
                Ok(Plan::Undo { request: f.request, record, digest: expect[0].clone() }),
            _ => Err(bad("not an apply or an undo")),
        }
    }
}

/// A new request id (128 bits, hex): unique on this PC, never secret (an undo record is found only in the admin-only
/// store).
pub fn request_id() -> String {
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let t = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0);
    let n = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    crate::hash::sha256_hex(format!("{t}-{}-{n}", std::process::id()).as_bytes())[..32].to_string()
}

/// One value an undo record keeps: before the repair, and after it (None: absent).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Kept {
    pub key: String,
    pub name: String,
    pub before: RegData,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub after: Option<RegData>,
}

/// The helper's undo record (`HKLM\SOFTWARE\Kiln\Doctor\Undo\<id>`, value `record`, JSON).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UndoRecord {
    pub format: u32,
    /// The repair's request id.
    pub id: String,
    pub action: Action,
    /// When (RFC 3339 UTC).
    pub at: String,
    /// The game exe the repair was for.
    pub exe: String,
    pub changes: Vec<Kept>,
}

/// Bind the Undo dialog to the exact administrator-owned record.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct UndoPreview {
    #[serde(flatten)]
    pub record: UndoRecord,
    pub token: String,
}

impl UndoRecord {
    pub fn token(&self) -> String {
        crate::hash::sha256_hex(&serde_json::to_vec(self).expect("serializable registry record"))
    }

    fn valid(&self, reg: &dyn Registry) -> bool {
        let exe_ok = if self.action == Action::AppcompatLayer {
            is_supported_game_exe(&self.exe)
        } else {
            is_game_exe_path(&self.exe)
        };
        if !exe_ok || !(1..=16).contains(&self.changes.len()) {
            return false;
        }
        // Recompute the allowlisted transition on a private snapshot of the old values.
        // Only filters that still target this executable qualify.
        let mut before = Fake::default();
        if is_game_exe_path(&self.exe) {
            let Ok(keys) = ifeo_keys(reg, &self.exe) else { return false };
            for key in keys.iter().skip(1) {
                before.put(IFEO, "UseFilter", RegData::Dword(1));
                before.put(key, "FilterFullPath", RegData::Sz(self.exe.clone()));
            }
        }
        for c in &self.changes {
            if !allowed(&c.key, &c.name, Some(&c.before)) || !allowed(&c.key, &c.name, c.after.as_ref()) {
                return false;
            }
            before.put(&c.key, &c.name, c.before.clone());
        }
        let Ok(expected) = candidates(&before, self.action, &self.exe) else { return false };
        let current = expected.len() == self.changes.len() && expected.iter().all(|e| self.changes.iter().any(|c|
            c.key.to_lowercase() == e.key.to_lowercase() && c.name == e.name && c.before == e.data && c.after == e.after));
        current || (self.action == Action::AppcompatLayer && self.legacy_layer_record())
    }

    /// A record from a helper before 0.2.0-dev.33.18, which cleared one value only (this game's `enshrouded.exe`) with
    /// a narrower rule: RUNASADMIN and the compatibility modes went, RUNASHIGHEST and ELEVATECREATEPROCESS stayed, and
    /// only `~` and `$` counted as markers. Its exact transition is still allowed, so an Undo made before an update
    /// still works.
    fn legacy_layer_record(&self) -> bool {
        const MODES: [&str; 14] = [
            "RUNASADMIN", "WIN95", "WIN98", "WINNT4SP5", "WIN2000", "WINXPSP2", "WINXPSP3", "WINSRV03SP1", "WINSRV08SP1",
            "VISTARTM", "VISTASP1", "VISTASP2", "WIN7RTM", "WIN8RTM",
        ];
        let [c] = self.changes.as_slice() else { return false };
        if !is_game_exe_path(&self.exe) || !c.key.eq_ignore_ascii_case(LAYERS) || !is_game_exe_path(&c.name) || !same_path(&c.name, &self.exe) {
            return false;
        }
        let Some(v) = c.before.string() else { return false };
        let marker = |w: &str| w == "~" || w == "$";
        let mode = |w: &str| MODES.iter().any(|m| m.eq_ignore_ascii_case(w));
        if !v.split_whitespace().any(|w| !marker(w) && mode(w)) {
            return false;
        }
        let kept: Vec<&str> = v.split_whitespace().filter(|w| marker(w) || !mode(w)).collect();
        let after = kept.iter().any(|w| !marker(w)).then(|| kept.join(" "))
            .map(|s| if matches!(c.before, RegData::ExpandSz(_)) { RegData::ExpandSz(s) } else { RegData::Sz(s) });
        c.after == after
    }
}

/// The helper's exit codes.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Exit {
    Done = 0,
    /// Nothing changed: the values are not what the preview showed (check again), or the undo record is gone.
    Refused = 2,
    /// Nothing changed: the plan asks for something outside the allowlist, or is not a plan.
    NotAllowed = 3,
    /// A write failed; what was written is put back.
    Failed = 4,
    /// Repair or Undo could not be verified or rolled back completely. Keep the record.
    Incomplete = 5,
}

impl Exit {
    pub fn from_code(code: u32) -> Option<Exit> {
        [Exit::Done, Exit::Refused, Exit::NotAllowed, Exit::Failed, Exit::Incomplete].into_iter().find(|e| *e as u32 == code)
    }
}

fn record_key(id: &str) -> String {
    format!(r"{UNDO_KEY}\{id}")
}

/// Writes `data` (None: removes the value).
fn write(reg: &mut dyn Registry, key: &str, name: &str, data: Option<&RegData>) -> Result<()> {
    match data {
        Some(d) => reg.set(key, name, d),
        None => reg.delete(key, name),
    }
}

type Write = (String, String, Option<RegData>, Option<RegData>);

fn matches_value(reg: &dyn Registry, key: &str, name: &str, expected: &Option<RegData>) -> bool {
    matches!(reg.value(key, name), Ok(value) if value == *expected)
}

/// Recheck before each write. Roll back only values this run wrote and verify each restoration,
/// including absence. Preserve the record if recovery could not be proved.
fn write_all(reg: &mut dyn Registry, changes: &[Write]) -> std::result::Result<(), (Exit, String)> {
    for (i, (key, name, old, new)) in changes.iter().enumerate() {
        let current = matches_value(reg, key, name, old);
        let wrote = current && write(reg, key, name, new.as_ref()).is_ok();
        if wrote && matches_value(reg, key, name, new) {
            continue;
        }
        let mut exit = if current { Exit::Failed } else { Exit::Refused };
        for (k, n, was, now) in changes[..i + usize::from(wrote)].iter().rev() {
            if !matches_value(reg, k, n, was) && (!matches_value(reg, k, n, now)
                || write(reg, k, n, was.as_ref()).is_err() || !matches_value(reg, k, n, was))
            {
                exit = Exit::Incomplete;
            }
        }
        return Err((exit, format!("could not verify change to {key} {name}")));
    }
    Ok(())
}

/// The elevated helper's work for one plan's bytes (the launcher's [`HELPER_ARG`] mode runs it on HKLM). Returns
/// the exit code and a line for the helper's own diagnostics.
pub fn run_plan(bytes: &[u8], reg: &mut dyn Registry, now: &str) -> (Exit, String) {
    let plan = match Plan::parse(bytes) {
        Ok(p) => p,
        Err(e) => return (Exit::NotAllowed, e.message),
    };
    match plan {
        Plan::Apply { request, action, exe, expect } => {
            let chosen = match candidates(reg, action, &exe) {
                Ok(entries) => entries,
                Err(e) => return (Exit::Refused, e.message),
            };
            let mut actual: Vec<_> = chosen.iter().map(Entry::hash).collect();
            let mut expected = expect;
            actual.sort();
            expected.sort();
            if actual != expected || actual.windows(2).any(|pair| pair[0] == pair[1]) {
                return (Exit::Refused, "values changed since the check".into());
            }
            if reg.values(&record_key(&request)).map(|v| !v.is_empty()).unwrap_or(true) {
                return (Exit::Refused, "this request ran already".into());
            }
            let record = UndoRecord {
                format: 1,
                id: request.clone(),
                action,
                at: now.to_string(),
                exe: exe.clone(),
                changes: chosen.iter().map(|e| Kept { key: e.key.clone(), name: e.name.clone(), before: e.data.clone(), after: e.after.clone() }).collect(),
            };
            let json = serde_json::to_string(&record).unwrap_or_default();
            if json.len() > RECORD_MAX {
                return (Exit::NotAllowed, "the undo record would be too large".into());
            }
            // the old values first: no change without its undo record
            if let Err(e) = reg.set(&record_key(&request), "record", &RegData::Sz(json)) {
                return (Exit::Failed, format!("the undo record could not be written: {}", e.message));
            }
            if read_record(reg, &request).as_ref() != Some(&record) || !record.valid(reg) {
                let _ = reg.delete_key(&record_key(&request));
                return (Exit::Failed, "could not verify the undo record".into());
            }
            let writes: Vec<_> = chosen.iter().map(|e| (e.key.clone(), e.name.clone(), Some(e.data.clone()), e.after.clone())).collect();
            match write_all(reg, &writes) {
                Ok(()) => (Exit::Done, format!("{} changed {} value(s)", action.id(), writes.len())),
                Err(failure) => {
                    if failure.0 != Exit::Incomplete {
                        let _ = reg.delete_key(&record_key(&request));
                    }
                    failure
                }
            }
        }
        Plan::Undo { record, digest, .. } => {
            let rec = match read_record(reg, &record) {
                Some(r) => r,
                None => return (Exit::Refused, "no undo record".into()),
            };
            if !rec.valid(reg) {
                return (Exit::NotAllowed, "the undo record names a value outside the allowlist".into());
            }
            if digest != rec.token() {
                return (Exit::Refused, "the undo record changed".into());
            }
            for k in &rec.changes {
                if !matches_value(reg, &k.key, &k.name, &k.after) {
                    return (Exit::Refused, format!("{}\\{} changed since the repair", k.key, k.name));
                }
            }
            let writes: Vec<_> = rec.changes.iter().map(|k| (k.key.clone(), k.name.clone(), k.after.clone(), Some(k.before.clone()))).collect();
            match write_all(reg, &writes) {
                Ok(()) => {
                    if reg.delete_key(&record_key(&record)).is_err() {
                        return (Exit::Incomplete, "could not retire the undo record".into());
                    }
                    (Exit::Done, format!("{} undone", rec.action.id()))
                }
                Err(failure) => failure,
            }
        }
    }
}

fn read_record(reg: &dyn Registry, id: &str) -> Option<UndoRecord> {
    if !is_hex(id, 32) {
        return None;
    }
    let d = reg.value(&record_key(id), "record").ok().flatten()?;
    let s = d.string()?;
    if s.len() > RECORD_MAX {
        return None;
    }
    serde_json::from_str::<UndoRecord>(s).ok().filter(|r| r.id == id && r.format == 1)
}

/// The undo records the helper keeps, newest first (readable without administrator rights).
pub fn undo_records(reg: &dyn Registry) -> Result<Vec<UndoRecord>> {
    let mut v: Vec<UndoRecord> = reg.subkeys(UNDO_KEY)?.iter().filter_map(|id| read_record(reg, id)).collect();
    v.sort_by(|a, b| b.at.cmp(&a.at));
    Ok(v)
}

/// Only hex and a fixed action marker cross UAC. The elevated process never opens a caller-supplied path.
/// An ordinary confirmation cannot authorize either of the two protection changes.
pub fn helper_plan(choice: &str, encoded: &str) -> Option<Vec<u8>> {
    if encoded.len() > 2 * PLAN_MAX as usize || encoded.len() % 2 != 0 || !is_hex(encoded, encoded.len()) {
        return None;
    }
    let bytes = (0..encoded.len()).step_by(2).map(|i| u8::from_str_radix(&encoded[i..i + 2], 16))
        .collect::<std::result::Result<Vec<_>, _>>().ok()?;
    let required = match Plan::parse(&bytes).ok()? {
        Plan::Apply { action, .. } if action.lowers_protection() => action.id(),
        Plan::Apply { .. } => "fix",
        Plan::Undo { .. } => "undo",
    };
    (choice == required).then_some(bytes)
}

pub fn helper_main(choice: &str, encoded: &str) -> i32 {
    #[cfg(windows)]
    if let Some(bytes) = helper_plan(choice, encoded) {
        return win::run_serialized(&bytes) as i32;
    }
    let _ = (choice, encoded);
    Exit::NotAllowed as i32
}

// ---------------------------------------------------------------- what the page shows

/// One Windows setting found, with its fix.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AdminFinding {
    /// The action's id ([`Action::id`]).
    pub id: String,
    pub action: Action,
    pub level: crate::report::Level,
    /// English (the launcher says `doctor.admin.<id>.*`).
    pub title: String,
    pub text: String,
    /// The values the fix changes, with what each becomes (the preview).
    pub entries: Vec<Entry>,
    /// Values for the launcher's words (the debugger's program, the flags).
    #[serde(default)]
    pub args: BTreeMap<String, String>,
    /// The fix lowers a Windows protection: chosen on its own, with what is lowered said plainly.
    pub lowers_protection: bool,
    /// The player chose to keep this protection (when, RFC 3339): the page shows it quietly.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kept: Option<String>,
    /// The hashes the plan names ([`Entry::hash`]): a fresh scan's must match.
    pub token: String,
}

/// The Windows settings check.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AdminScan {
    /// Windows only (elsewhere nothing is read and the page shows nothing).
    pub supported: bool,
    pub findings: Vec<AdminFinding>,
    /// Repairs that can be undone (the helper's records), newest first.
    pub undo: Vec<UndoPreview>,
}

/// What the player chose for the fixes that lower a protection (`<data>/doctor/choices.json`).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Choices {
    #[serde(default)]
    pub format: u32,
    /// Action id -> when the player chose to keep the protection.
    #[serde(default)]
    pub keep: BTreeMap<String, String>,
    /// Action id -> when the player chose to lower it (the repair ran).
    #[serde(default)]
    pub lowered: BTreeMap<String, String>,
}

pub fn choices_path(dirs: &crate::paths::DataDirs) -> std::path::PathBuf {
    dirs.root.join("doctor").join("choices.json")
}

pub fn read_choices(dirs: &crate::paths::DataDirs) -> Choices {
    crate::util::read_json::<Choices>(&choices_path(dirs)).ok().flatten().unwrap_or_default()
}

/// Remembers the player's choice for `action` (one that lowers a protection): `keep` it, or that it was lowered.
pub fn remember(dirs: &crate::paths::DataDirs, action: Action, keep: bool) -> Result<Choices> {
    if !action.lowers_protection() {
        return Err(Error::invalid(format!("{} lowers no protection: there is no choice to remember", action.id())));
    }
    let mut c = read_choices(dirs);
    c.format = 1;
    let now = crate::util::now_rfc3339();
    if keep {
        c.lowered.remove(action.id());
        c.keep.insert(action.id().into(), now);
    } else {
        c.keep.remove(action.id());
        c.lowered.insert(action.id().into(), now);
    }
    let p = choices_path(dirs);
    if let Some(parent) = p.parent() {
        std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
    }
    crate::util::write_json_atomic(&p, &c)?;
    Ok(c)
}

/// Forgets a "keep" choice (the player wants to see the offer again).
pub fn forget(dirs: &crate::paths::DataDirs, action: Action) -> Result<Choices> {
    let mut c = read_choices(dirs);
    c.format = 1;
    c.keep.remove(action.id());
    crate::util::write_json_atomic(&choices_path(dirs), &c)?;
    Ok(c)
}

fn finding_words(a: Action, entries: &[Entry]) -> (crate::report::Level, String, String, BTreeMap<String, String>) {
    use crate::report::Level;
    let mut args = BTreeMap::new();
    let first = entries.first().map(|e| e.data.text()).unwrap_or_default();
    match a {
        Action::IfeoDebugger => {
            args.insert("program".into(), first.clone());
            (Level::Problem, "Windows starts another program instead of the game.".into(), format!(
                "A debugger setting for enshrouded.exe (Image File Execution Options) names {first}. Windows starts that program \
                 instead of the game, so Kiln never loads. The fix removes this one setting. Undo puts it back."), args)
        }
        Action::IfeoVerifier => (Level::Problem, "Windows' Application Verifier is on for the game.".into(),
            "Application Verifier is a developer tool. It loads its own checks into the game, which can stop Kiln from \
             loading. The fix switches it off for enshrouded.exe only. Undo switches it on again.".into(), args),
        Action::AppcompatLayer => {
            let texts: Vec<String> = entries.iter().filter_map(|e| crate::compat_layers::value_text(&e.data)).collect();
            let gone = crate::compat_layers::unique_breaking_flags(texts.iter().map(String::as_str));
            let mut progs: Vec<&str> = Vec::new();
            for e in entries {
                let p = crate::compat_layers::program(&e.name);
                if !progs.iter().any(|existing| existing.eq_ignore_ascii_case(p)) {
                    progs.push(p);
                }
            }
            let flags_str = gone.join(", ");
            let progs_str = progs.join(", ");
            args.insert("flags".into(), flags_str.clone());
            args.insert("programs".into(), progs_str.clone());
            let only_client_exe = progs.len() == 1 && progs[0].eq_ignore_ascii_case(GAME_EXE);
            let (title, text) = if only_client_exe {
                (
                    "The game is set to run in a compatibility mode for all users.".into(),
                    format!(
                        "Windows' compatibility settings for this game's exe (all users) say: {flags_str}. A compatibility mode or \"run as \
                         administrator\" can stop Kiln from loading. The fix clears those; display settings stay. Undo puts them back."
                    ),
                )
            } else {
                (
                    format!("Windows compatibility settings are on for {progs_str} (all users)."),
                    format!(
                        "Windows' compatibility settings for {progs_str} (all users) say: {flags_str}. Running as administrator or in a \
                         compatibility mode can break helper starts (Windows error 740) or stop Kiln from loading. The fix clears those; \
                         display settings stay. Undo puts them back."
                    ),
                )
            };
            (Level::Warning, title, text, args)
        }
        Action::KnowndllsDinput8 => (Level::Problem, "Windows always loads its own dinput8.dll, so the game never loads Kiln.".into(),
            "KnownDLLs is a Windows protection: DLLs on its list always load from Windows' own folder, never from a program's \
             folder. Windows doesn't list dinput8.dll by default; a tool added it. While it's listed, the game loads Windows' \
             dinput8.dll and never Kiln's. Removing it lowers that protection for dinput8.dll only, back to Windows' \
             default, for every program. It takes effect after a restart. Undo puts it back.".into(), args),
        Action::MitigationPreferSystem32 => (Level::Problem, "Exploit protection makes the game load Windows' DLLs first.".into(),
            "\"Prefer System32 images\" is an exploit protection setting for enshrouded.exe. With it, the game loads Windows' \
             dinput8.dll instead of Kiln's. Switching it off lowers that protection for the game only, back to Windows' \
             default; your other exploit protection settings stay. Undo switches it on again.".into(), args),
    }
}

/// The Windows settings that stop this game (`exe`: its full path) from loading Kiln. Reads only.
pub fn scan(reg: &dyn Registry, exe: &str, choices: &Choices) -> Result<AdminScan> {
    if !is_supported_game_exe(exe) {
        return Err(Error::invalid("Expected a local path to enshrouded.exe."));
    }
    let mut findings = Vec::new();
    for a in ACTIONS {
        if a != Action::AppcompatLayer && !is_game_exe_path(exe) {
            continue;
        }
        let entries = candidates(reg, a, exe)?;
        if entries.is_empty() {
            continue;
        }
        let (level, title, text, args) = finding_words(a, &entries);
        let kept = a.lowers_protection().then(|| choices.keep.get(a.id()).cloned()).flatten();
        let mut hashes: Vec<String> = entries.iter().map(Entry::hash).collect();
        hashes.sort();
        findings.push(AdminFinding {
            id: a.id().into(),
            action: a,
            level: if kept.is_some() { crate::report::Level::Info } else { level },
            title,
            text,
            entries,
            args,
            lowers_protection: a.lowers_protection(),
            kept,
            token: super::token_of(&[exe.into(), a.id().into(), hashes.join(",")]),
        });
    }
    findings.sort_by(|a, b| a.level.cmp(&b.level).then(a.action.cmp(&b.action)));
    Ok(AdminScan { supported: true, findings, undo: undo_records(reg)?.into_iter()
        .filter(|r| r.valid(reg) && (r.action == Action::KnowndllsDinput8 || same_path(&r.exe, exe)))
        .map(|record| UndoPreview { token: record.token(), record }).collect() })
}

/// The plan for finding `id` of a fresh scan, the one whose preview showed `token`. Refused when it changed since.
pub fn plan_for(scan: &AdminScan, id: &str, token: &str, exe: &str, request: &str) -> Result<Plan> {
    let f = scan.findings.iter().find(|f| f.id == id).ok_or_else(|| Error::not_found(format!("Kiln Doctor finds no \"{id}\" now: check again.")))?;
    if f.kept.is_some() || f.token != token {
        return Err(Error::new(ErrorCode::Conflict, "The Windows setting changed since the check: check again, then look at the repair before you say yes."));
    }
    Ok(Plan::Apply { request: request.into(), action: f.action, exe: exe.into(), expect: f.entries.iter().map(Entry::hash).collect() })
}

/// How the elevated helper's run ended, as the launcher sees it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Elevated {
    /// The helper ran and exited with this.
    Exited(u32),
    /// The player said No to Windows' prompt: nothing changed.
    Declined,
}

/// What the launcher tells the page after a repair or an undo.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AdminOutcome {
    /// `done`, `declined` (the UAC prompt was answered No: nothing changed).
    pub state: String,
    pub action: Action,
    /// The request (an apply's undo record id).
    pub request: String,
    /// English, one sentence.
    pub summary: String,
}

/// The outcome of a helper run, or the error the page shows (a refusal says "check again"; a failure says nothing was
/// left half changed).
pub fn outcome(e: Elevated, action: Action, request: &str, undo: bool) -> Result<AdminOutcome> {
    let what = if undo { "Undo" } else { "The fix" };
    match e {
        Elevated::Declined => Ok(AdminOutcome {
            state: "declined".into(),
            action,
            request: request.into(),
            summary: "Windows' administrator prompt was answered No. Nothing was changed.".into(),
        }),
        Elevated::Exited(code) => match Exit::from_code(code) {
            Some(Exit::Done) => Ok(AdminOutcome {
                state: "done".into(),
                action,
                request: request.into(),
                summary: if undo { format!("{} is back as it was.", action.id()) } else { format!("{} is fixed. Undo puts it back.", action.id()) },
            }),
            Some(Exit::Refused) => Err(Error::new(ErrorCode::Conflict, format!("{what} changed nothing: the Windows setting is not as the check showed. Check again."))),
            Some(Exit::NotAllowed) => Err(Error::new(ErrorCode::Refused, format!("{what} changed nothing: Kiln Doctor's helper refused it."))),
            Some(Exit::Failed) => Err(Error::new(ErrorCode::Permission, format!("{what} could not change the setting; what it had changed is back as it was."))),
            Some(Exit::Incomplete) => Err(Error::new(ErrorCode::Io, format!("{what} could not be verified. Check the Windows settings and the saved Undo record before trying again."))),
            None => Err(Error::new(ErrorCode::Internal, format!("Kiln Doctor's helper ended with {code}."))),
        },
    }
}

#[cfg(windows)]
pub mod win;

#[cfg(test)]
#[path = "admin_tests.rs"]
mod tests;
