// SPDX-License-Identifier: MIT
//! The portable part of Kiln.Host/LibraryManifest.cs and LibraryImage.cs. Managed pins need the SDK or host.
//! Discovery does not load the provider, install anything or attest the target's runtime.
use crate::jsonc::Node;
use crate::manifest::{Dependency, KilnManifest, RunSide, Side, is_mod_id};
use crate::semver::{SemVersion, VersionRange};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::{BTreeMap, BTreeSet};

pub(crate) mod installed;

pub const FIXTURE_API: &str = "0.2.63-libraries.1";
pub const LOCAL_API: &str = "0.2.63";
pub const GAME_FUNCTION_API: &str = "0.2.64";
pub const LOCAL_PIN: &str = "csharp/1/1/0.2.63";
const MAX_MEMBERS: usize = 128;

pub(crate) fn is_local_api(api: &str) -> bool {
    api == LOCAL_API || api == GAME_FUNCTION_API
}

/// The pin and the 0.2.63 and 0.2.64 floors name the binding a package was built for, not the
/// running API. A stable 1.x runtime keeps binding 1. A later major needs its own binding evidence.
pub const LAST_BINDING_MAJOR: u64 = 1;

/// A running API that can carry binding 1: a stable release without build metadata, either 0.x
/// from [`LOCAL_API`] on or any 1.x. This qualifies the version only. Callers still need the
/// installation evidence (receipt, bundle, pins and file hashes).
pub(crate) fn qualified_runtime_api(api: &SemVersion) -> bool {
    !api.is_prerelease() && api.build.is_empty() && match api.major {
        0 => SemVersion::try_parse(LOCAL_API).is_some_and(|floor| api.compare(&floor).is_ge()),
        major => major == LAST_BINDING_MAJOR,
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum MemberMode {
    Fixture,
    Local63,
    Local64,
    Reference,
    Peer,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Libraries {
    pub binding: u32,
    pub provides: BTreeMap<String, Member>,
    pub uses: BTreeMap<String, Member>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub observations: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub numbers: BTreeMap<String, DeclaredNumber>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub peers: BTreeMap<String, Peer>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub protocols: BTreeMap<String, u16>,
    /// Available only from the source document. A public reference or cached summary cannot
    /// substitute for the selected file when validating a function contribution.
    #[serde(skip)]
    mappings: BTreeMap<String, String>,
}

/// A delivery requirement for another process, never a local dependency.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Peer {
    pub id: String,
    pub range: String,
    pub protocol: String,
    pub wire: u16,
    pub members: Vec<Member>,
}

impl Peer {
    pub fn mismatch(&self, authority: &KilnManifest, client: Option<&KilnManifest>) -> Option<String> {
        let need = format!("{} {} needs client {} {} for {} wire {}",
            authority.id, authority.version, self.id, self.range, self.protocol, self.wire);
        let Some(client) = client.filter(|c| c.id == self.id && c.side != Side::Server) else {
            return Some(format!("MissingDependency: {need}. Install and enable the client package and its dependencies."));
        };
        let found = format!("{} {}", client.id, client.version);
        if !SemVersion::try_parse(&client.version)
            .is_some_and(|v| VersionRange::try_parse(&self.range).is_ok_and(|r| r.satisfies(&v))) {
            return Some(format!("RangeMismatch: {need}, found {found}. Install a matching client release."));
        }
        let wire = client.libraries.as_ref().and_then(|l| l.protocols.get(&self.protocol));
        if wire != Some(&self.wire) {
            let actual = wire.map(|w| format!("wire {w}")).unwrap_or_else(|| "no protocol".to_owned());
            return Some(format!("ContractMismatch: {need}, {found} declares {actual}. Update the client integration."));
        }
        self.members.iter().find_map(|m| m.mismatch(authority, Some(client)))
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Member {
    pub id: String,
    pub owner: String,
    pub kind: String,
    pub effect: String,
    pub version: Option<String>,
    pub range: Option<String>,
    pub major: u32,
    pub canonical: String,
    pub fingerprint: String,
    pub optional: bool,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Target {
    pub api: String,
    pub format: u32,
    pub binding: u32,
}

impl Target {
    /// Explicit input for offline fixtures. Production readers must verify the selected bundle separately.
    pub fn fixture() -> Self {
        Self { api: FIXTURE_API.into(), format: 1, binding: 1 }
    }

    /// Model one API for the entire graph. This supplies no installation evidence.
    /// A graph containing both bindings fails the older package's exact API check.
    pub(crate) fn offline<'a>(manifests: impl Iterator<Item = &'a KilnManifest>) -> Self {
        let mut fixture = false;
        for m in manifests {
            if m.libraries.is_none() { continue; }
            if is_local_api(&m.api_version) { fixture = false; break; }
            fixture = true;
        }
        if fixture { Self::fixture() } else { Self { api: crate::profile::KILN_API.into(), format: 1, binding: 1 } }
    }

    pub(crate) fn refusal(m: &KilnManifest, actual: &SemVersion, target: Option<&Self>, checking_offer: bool, process: RunSide) -> Option<String> {
        let libraries = m.libraries.as_ref()?;
        let local = is_local_api(&m.api_version);
        let has_game_function = libraries.provides.values().chain(libraries.uses.values()).any(|m| m.kind == "gameFunction");
        let required_floor = if has_game_function { GAME_FUNCTION_API } else { LOCAL_API };
        if !target.is_some_and(|t| t.format == 1 && t.binding == libraries.binding && t.api == actual.to_string()
            && if local {
                qualified_runtime_api(actual)
                    && SemVersion::try_parse(&m.api_version).is_some_and(|declared| actual.compare(&declared).is_ge())
                    && SemVersion::try_parse(required_floor).is_some_and(|floor| actual.compare(&floor).is_ge())
            } else { !has_game_function && t.api == FIXTURE_API && m.api_version == format!("={FIXTURE_API}") }) {
            return Some(format!("Unavailable: {} {} needs library format 1 binding {}. Verify the target runtime before loading.",
                m.id, m.version, libraries.binding));
        }
        if libraries.provides.values().chain(libraries.uses.values()).any(|m| m.effect != "query" && m.kind != "gameFunction") {
            return Some(format!("Unavailable: {} requires an unqualified mutation. Use a query-only integration.", m.id));
        }
        if libraries.provides.values().chain(libraries.uses.values()).any(|m| m.kind == "function") {
            if !local {
                return Some(format!("Unavailable: {} requires a shared function binding. Use a target with a qualified mapping.", m.id));
            }
            if process != RunSide::Server {
                return Some(format!("Unavailable: {} requires a dedicated server for catalog observations. Remove this integration on the client.", m.id));
            }
        }
        // Static file selection for the local binding precedes registry staging.
        // Live admission always requires the content service and an applied revision.
        if !libraries.numbers.is_empty() && !local {
            return Some(format!("Unavailable: {} requires applied declared data. Use a target with verified data support.", m.id));
        }
        if !checking_offer && !libraries.peers.is_empty() {
            return Some(format!("Unavailable: {} requires mandatory peer admission. Use a target with verified client readiness.", m.id));
        }
        if m.boot {
            return Some(format!("Unavailable: {} requires a boot author. Keep boot work separate from portable runtime bindings.", m.id));
        }
        None
    }
}

impl Member {
    pub fn mismatch(&self, importer: &KilnManifest, provider: Option<&KilnManifest>) -> Option<String> {
        let shape: Value = serde_json::from_str(&self.canonical).unwrap_or_default();
        let role = shape["role"].as_str().unwrap_or("unknown");
        let range = self.range.as_deref().unwrap_or("");
        let want = format!("{} {} needs {} ({} {range}, {role}/world)", importer.id, importer.version, self.id, self.kind);
        let Some(provider) = provider else {
            return Some(format!("MissingDependency: {want}, {} absent. Install a compatible provider.", self.owner));
        };
        let found = format!("{} {}", provider.id, provider.version);
        let Some(a) = provider.libraries.as_ref().and_then(|l| l.provides.get(&self.id)) else {
            return Some(format!("ContractMismatch: {want}, {found} has no such member. Update the integration or provider."));
        };
        let version = a.version.as_deref().unwrap_or("");
        let found = format!("{found} supplies {} {version}", a.kind);
        if a.major != self.major || !SemVersion::try_parse(version).is_some_and(|v| VersionRange::try_parse(range).is_ok_and(|r| r.satisfies(&v))) {
            return Some(format!("RangeMismatch: {want}, {found}. Choose a compatible version."));
        }
        if self.fingerprint == a.fingerprint && self.canonical == a.canonical {
            return None;
        }
        let actual: Value = serde_json::from_str(&a.canonical).unwrap_or_default();
        let keys = |v: &Value| v.as_object().map(|m| m.keys().cloned().collect::<BTreeSet<_>>()).unwrap_or_default();
        let key = keys(&shape).union(&keys(&actual)).find(|k| shape.get(*k) != actual.get(*k)).cloned().unwrap_or("shape".into());
        Some(format!("ContractMismatch: {want}, {found} with different {key}. Update the integration or provider."))
    }
}

fn bad(why: impl std::fmt::Display) -> Error {
    Error::new(ErrorCode::Schema, format!("kiln.mod.json: libraries: {why}"))
}

pub(crate) fn valid_owner(id: &str) -> bool {
    is_mod_id(id) && !id.ends_with('\n') && !matches!(id, "kiln" | "native" | "game" | "permissions" | "enshrouded")
        && !id.starts_with("kiln.") && !id.starts_with("native.")
}

fn identifier(s: &str) -> bool {
    s.len() <= 64 && s.as_bytes().first().is_some_and(u8::is_ascii_lowercase) && s.bytes().all(|b| b.is_ascii_alphanumeric())
}

fn unique(node: &Node) -> Result<()> {
    let mut seen = BTreeSet::new();
    for m in node.members() {
        if !seen.insert(&m.key) {
            return Err(bad(format!("duplicate key '{}'", m.key)));
        }
        unique(&m.value)?;
    }
    for item in node.elements() {
        unique(&item.node)?;
    }
    if let Some(s) = node.as_number()
        && !s.parse::<i32>().is_ok_and(|n| n >= 0 && n.to_string() == s)
    {
        return Err(bad("expected a non-negative 32-bit integer"));
    }
    Ok(())
}

fn keys(obj: &Value, allowed: &[&str]) -> Result<()> {
    for key in obj.as_object().ok_or_else(|| bad("expected an object"))?.keys() {
        if !allowed.contains(&key.as_str()) {
            return Err(bad(format!("unknown or misplaced key '{key}'")));
        }
    }
    Ok(())
}

fn text<'a>(obj: &'a Value, key: &str) -> Result<&'a str> {
    obj[key].as_str().filter(|s| !s.is_empty() && s.encode_utf16().count() <= 256).ok_or_else(|| bad(format!("invalid {key}")))
}

fn one_of<'a>(obj: &'a Value, key: &str, options: &[&str]) -> Result<&'a str> {
    let s = text(obj, key)?;
    if !options.contains(&s) {
        return Err(bad(format!("unsupported {key} '{s}'")));
    }
    Ok(s)
}

fn decimal(value: &Value, lo: i128, hi: i128) -> Result<i128> {
    let s = value.as_str().ok_or_else(|| bad("expected decimal string"))?;
    s.parse::<i128>().ok().filter(|v| *v >= lo && *v <= hi && v.to_string() == s).ok_or_else(|| bad("invalid integer bound"))
}

/// Private scalar requirements are not part of the public reference shape.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct DeclaredNumber {
    pub registry: String,
    pub entry: String,
    pub field: String,
    pub version: String,
    pub minimum: i32,
    pub maximum: i32,
    pub fallback: i32,
    pub ops: String,
    pub applies: String,
    pub contributor: Option<String>,
    pub key: Option<String>,
    pub effective: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub data_pack: Option<String>,
}

fn number(id: &str, v: &Value, deps: &[Dependency]) -> Result<DeclaredNumber> {
    keys(v, &["registry", "entry", "field", "version", "type", "min", "max", "default", "ops", "applies", "edit", "dataPack"])?;
    let registry = text(v, "registry")?;
    let entry = text(v, "entry")?;
    let field = text(v, "field")?;
    let data_pack = if v.get("dataPack").is_some() {
        let owner = text(v, "dataPack")?;
        if !valid_owner(owner) || owner == id || !deps.iter().any(|d| d.id == owner && !d.optional)
            || v.get("edit").is_some() || v["applies"] != "restart" {
            return Err(bad("a data pack must be a direct required dependency with a cold declaration and no live edit"));
        }
        Some(owner.to_owned())
    } else { None };
    let local = format!("{}:", data_pack.as_deref().unwrap_or(id));
    if !registry.strip_prefix(&local).is_some_and(identifier) ||
        !entry.strip_prefix(&local).is_some_and(|s| is_mod_id(s) && !s.ends_with('\n')) || !identifier(field) {
        return Err(bad("numbers must use an exact field owned by the declared source"));
    }
    let version = text(v, "version")?;
    if !SemVersion::try_parse(version).is_some_and(|n| n.to_string() == version)
        || !version.split('.').all(|part| part.len() <= 9 && part.bytes().all(|b| b.is_ascii_digit())) {
        return Err(bad("an exact registry schema version is required"));
    }
    one_of(v, "type", &["int"])?;
    let minimum = decimal(&v["min"], i32::MIN as i128, i32::MAX as i128)?;
    let maximum = decimal(&v["max"], minimum, i32::MAX as i128)?;
    let fallback = decimal(&v["default"], minimum, maximum)?;
    let ops = one_of(v, "ops", &["number", "set"])?;
    let applies = one_of(v, "applies", &["now", "worldLoad", "restart"])?;
    let (contributor, key, effective) = if let Some(edit) = v.get("edit") {
        keys(edit, &["owner", "key", "op", "proof"])?;
        let owner = text(edit, "owner")?;
        let key = text(edit, "key")?;
        if !valid_owner(owner) || !identifier(key) || !deps.iter().any(|d| d.id == owner) {
            return Err(bad("a named edit needs a direct dependency"));
        }
        one_of(edit, "op", &["set"])?;
        (Some(owner.to_owned()), Some(key.to_owned()), one_of(edit, "proof", &["accepted", "effective"])? == "effective")
    } else { (None, None, false) };
    Ok(DeclaredNumber { registry: registry.into(), entry: entry.into(), field: field.into(), version: version.into(),
        minimum: minimum as i32, maximum: maximum as i32, fallback: fallback as i32, ops: ops.into(), applies: applies.into(),
        contributor, key, effective, data_pack })
}

fn atom(v: &Value, field: bool) -> Result<()> {
    let ty = match v.as_str() {
        Some(s) if !field => s,
        _ => text(v, "type")?,
    };
    let mut allowed = vec!["type", "nullable"];
    if field {
        allowed.extend(["name", "optional"]);
    }
    match ty {
        "i8" | "u8" | "i16" | "u16" | "i32" | "u32" | "i64" | "u64" => {
            let bits = ty[1..].parse::<u32>().map_err(bad)?;
            let signed = ty.starts_with('i');
            let hi = 1i128 << (bits - u32::from(signed));
            let mut lo = if signed { -hi } else { 0 };
            if let Some(min) = v.get("min") { lo = decimal(min, lo, hi - 1)?; }
            if let Some(max) = v.get("max") { decimal(max, lo, hi - 1)?; }
            allowed.extend(["min", "max"]);
        }
        "text" | "bytes" => {
            if !matches!(v["maxBytes"].as_u64(), Some(1..=65536)) {
                return Err(bad("maxBytes must be 1 to 65536"));
            }
            allowed.push("maxBytes");
        }
        "enum" => {
            let values = v["values"].as_object().filter(|m| (1..=64).contains(&m.len())).ok_or_else(|| bad("invalid enum values"))?;
            let mut used = BTreeSet::new();
            for (key, n) in values {
                if !key.as_bytes().first().is_some_and(u8::is_ascii_alphabetic) || key.len() > 64 || !key.bytes().all(|b| b.is_ascii_alphanumeric())
                    || !used.insert(decimal(n, i32::MIN.into(), i32::MAX.into())?)
                {
                    return Err(bad("invalid enum name or alias"));
                }
            }
            allowed.push("values");
        }
        "f32" | "f64" | "bool" | "playerKey" | "contentId" => (),
        _ => return Err(bad(format!("unsupported atom '{ty}'"))),
    }
    if v.is_string() { return Ok(()); }
    keys(v, &allowed)?;
    if ["nullable", "optional"].iter().any(|key| v.get(key).is_some_and(|b| b != true)) {
        return Err(bad("omit optional and nullable unless true"));
    }
    if !field && v.as_object().is_some_and(|m| m.len() == 1) {
        return Err(bad("use the scalar spelling for an unconstrained atom"));
    }
    Ok(())
}

fn shape(v: &Value) -> Result<()> {
    let Some(fields) = v.get("fields") else { return atom(v, false) };
    keys(v, &["fields"])?;
    let mut names = BTreeSet::new();
    for f in fields.as_array().filter(|a| (2..=7).contains(&a.len())).ok_or_else(|| bad("a flat record has 2 to 7 ordered fields"))? {
        let name = text(f, "name")?;
        if !identifier(name) || !names.insert(name) {
            return Err(bad(format!("invalid or repeated field '{name}'")));
        }
        atom(f, true)?;
    }
    Ok(())
}

fn list(obj: &Value, key: &str, valid: fn(&str) -> bool) -> Result<()> {
    let mut prior = "";
    for item in obj[key].as_array().filter(|a| (1..=32).contains(&a.len())).ok_or_else(|| bad(format!("invalid {key}")))? {
        let s = item.as_str().filter(|s| valid(s) && *s > prior).ok_or_else(|| bad(format!("invalid, repeated or unordered {key}")))?;
        prior = s;
    }
    Ok(())
}

fn valid_game_function_mode(s: &str) -> bool {
    matches!(s, "after" | "before" | "call" | "cancel" | "edit" | "observe" | "override")
}

fn member(entry: &Value, owner: &str, provides: bool, side: Side, deps: &[Dependency], mode: MemberMode) -> Result<Member> {
    let mut allowed = vec!["kind", "role", "thread", "scope", "effect", "input", "units"];
    let (owner, name, version, range, major, optional) = if provides {
        allowed.extend(["name", "version"]);
        let v = SemVersion::try_parse(text(entry, "version")?).ok_or_else(|| bad("invalid member version"))?;
        (owner, text(entry, "name")?, Some(v.to_string()), None, v.major as u32, false)
    } else {
        allowed.extend(["id", "range", "major"]);
        let (provider, name) = text(entry, "id")?.split_once(':').filter(|(id, _)| valid_owner(id))
            .ok_or_else(|| bad("invalid qualified id"))?;
        let d = deps.iter().find(|d| d.id == provider).ok_or_else(|| bad(format!("add a direct dependency on {provider} to use {name}")))?;
        let range = text(entry, "range")?;
        if range.trim().is_empty() { return Err(bad("empty member range")); }
        VersionRange::try_parse(range).map_err(bad)?;
        let major = entry["major"].as_u64().ok_or_else(|| bad("invalid major"))?;
        (provider, name, None, Some(range.trim().to_string()), major as u32, d.optional)
    };
    if name.len() > 128 || !name.contains('.') || !name.split('.').all(|s|
        s.as_bytes().first().is_some_and(u8::is_ascii_lowercase) && s.bytes().all(|b| b.is_ascii_alphanumeric()))
    {
        return Err(bad(format!("invalid local name '{name}'")));
    }
    let id = format!("{owner}:{name}");
    let role = one_of(entry, "role", &["authority", "client"])?;
    if matches!((role, side), ("authority", Side::Client) | ("client", Side::Server)) {
        return Err(bad(format!("{id} role conflicts with package side")));
    }
    one_of(entry, "thread", &[if role == "authority" { "serverTick" } else { "clientTick" }])?;
    one_of(entry, "scope", &["world"])?;
    if !identifier(text(entry, "units")?) { return Err(bad(format!("invalid units for {id}"))); }
    let kind = text(entry, "kind")?;
    let effect = one_of(entry, "effect", if matches!(kind, "call" | "gameFunction") { &["query", "mutation"] } else { &["query"] })?;
    shape(&entry["input"])?;
    match kind {
        "call" => {
            shape(&entry["output"])?;
            allowed.push("output");
        }
        "modifier" => {
            shape(&entry["output"])?;
            one_of(entry, "order", &["points"])?;
            one_of(entry, "refusal", &["stop"])?;
            allowed.extend(["output", "order", "refusal"]);
        }
        "decision" => {
            one_of(entry, "order", &["points"])?;
            one_of(entry, "default", &["allow", "deny"])?;
            one_of(entry, "fault", &["allow", "deny"])?;
            allowed.extend(["order", "default", "fault"]);
        }
        "notice" => {
            one_of(entry, "order", &["points"])?;
            one_of(entry, "phase", &["final"])?;
            allowed.extend(["order", "phase"]);
        }
        "function" if matches!(mode, MemberMode::Local63 | MemberMode::Local64) => {
            if side != Side::Server || role != "authority" || entry["input"] != "i64" ||
                entry["units"] != "sampleTimestamp" || entry["stage"] != "observe" ||
                entry["sides"] != serde_json::json!(["server"]) ||
                entry["capabilities"] != serde_json::json!(["weatherSample"]) {
                return Err(bad(format!("{id} requires the dedicated server weather timestamp observation")));
            }
            allowed.extend(["stage", "sides", "capabilities"]);
            if provides {
                if !identifier(text(entry, "mapping")?) { return Err(bad(format!("invalid mapping for {id}"))); }
                allowed.push("mapping");
            }
        }
        "function" if matches!(mode, MemberMode::Fixture | MemberMode::Reference) => {
            one_of(entry, "stage", &["observe"])?;
            list(entry, "sides", |s| matches!(s, "client" | "server"))?;
            list(entry, "capabilities", identifier)?;
            allowed.extend(["stage", "sides", "capabilities"]);
            if provides {
                if !identifier(text(entry, "mapping")?) { return Err(bad(format!("invalid mapping for {id}"))); }
                allowed.push("mapping");
            }
        }
        "gameFunction" if matches!(mode, MemberMode::Local64 | MemberMode::Reference) => {
            shape(&entry["output"])?;
            list(entry, "modes", valid_game_function_mode)?;
            let modes = entry["modes"].as_array().ok_or_else(|| bad("invalid modes"))?;
            let has = |m: &str| modes.iter().any(|v| v.as_str() == Some(m));
            if (has("cancel") || has("edit")) && !has("before") {
                return Err(bad(format!("{id}: cancel and edit modes require before")));
            }
            allowed.extend(["output", "modes"]);
        }
        "gameFunction" => {
            return Err(bad(format!("{id} requires apiVersion {GAME_FUNCTION_API}")));
        }
        _ => return Err(bad(format!("unsupported kind '{kind}'"))),
    }
    keys(entry, &allowed)?;
    let mut normalized = entry.clone();
    let map = normalized.as_object_mut().ok_or_else(|| bad("expected a member"))?;
    for key in ["name", "version", "range", "mapping"] { map.remove(key); }
    map.insert("id".into(), Value::String(id.clone()));
    map.insert("major".into(), Value::from(major));
    // Also deterministic with serde_json's preserve_order feature enabled by another crate.
    normalized.sort_all_objects();
    let canonical = serde_json::to_string(&normalized).map_err(bad)?;
    let fingerprint = crate::hash::sha256_hex(canonical.as_bytes());
    Ok(Member { id, owner: owner.into(), kind: kind.into(), effect: effect.into(), version, range, major, canonical, fingerprint, optional })
}

/// Read a reference emitted by KilnLibraryKeys. Reconstruct the canonical shape through
/// the same validator as the manifest. Neither the shape nor its digest grants a binding.
pub(crate) fn reference(root: &Node) -> Result<(String, BTreeMap<String, Member>)> {
    unique(root)?;
    let doc = root.to_value();
    keys(&doc, &["owner", "format", "binding", "members"])?;
    let owner = text(&doc, "owner")?;
    if !valid_owner(owner) || doc["format"] != 1 || doc["binding"] != 1 {
        return Err(bad("invalid owner or unsupported reference revision"));
    }
    let mut provides = BTreeMap::new();
    let rows = doc["members"].as_array().filter(|a| (1..=MAX_MEMBERS).contains(&a.len()))
        .ok_or_else(|| bad(format!("a public reference needs 1 to {MAX_MEMBERS} members")))?;
    for row in rows {
        keys(row, &["shape", "version", "sha256"])?;
        let original = &row["shape"];
        let id = text(original, "id")?;
        let name = id.strip_prefix(&format!("{owner}:")).ok_or_else(|| bad("reference owner mismatch"))?;
        let mut entry = original.clone();
        let map = entry.as_object_mut().ok_or_else(|| bad("expected a member shape"))?;
        map.remove("id");
        map.remove("major");
        map.insert("name".into(), name.into());
        map.insert("version".into(), row["version"].clone());
        // Private mappings are deliberately absent from a reference.
        if original["kind"] == "function" { map.insert("mapping".into(), "private".into()); }
        let parsed = member(&entry, owner, true, Side::Both, &[], MemberMode::Reference)?;
        if parsed.fingerprint != text(row, "sha256")? || serde_json::from_str::<Value>(&parsed.canonical).map_err(bad)? != *original {
            return Err(bad(format!("reference shape changed for {id}. Regenerate it from the provider.")));
        }
        if provides.insert(id.to_owned(), parsed).is_some() { return Err(bad(format!("duplicate member {id}"))); }
    }
    Ok((owner.into(), provides))
}

fn protocol(name: &str) -> Result<()> {
    let Some((owner, local)) = name.split_once(':') else { return Err(bad("missing protocol owner")) };
    if !valid_owner(owner) || local.len() > 128 || !local.contains('.') || !local.split('.').all(|s|
        s.as_bytes().first().is_some_and(u8::is_ascii_lowercase) && s.bytes().all(|b| b.is_ascii_alphanumeric()))
    {
        return Err(bad("a protocol needs an authority-qualified name"));
    }
    Ok(())
}

fn wire(value: &Value) -> Result<u16> {
    value.as_u64().and_then(|n| u16::try_from(n).ok()).filter(|n| *n != 0).ok_or_else(|| bad("wire must be 1 to 65535"))
}

fn peer(row: &Value, owner: &str, side: Side) -> Result<Peer> {
    keys(row, &["id", "range", "protocol", "wire", "members"])?;
    let id = text(row, "id")?;
    if !valid_owner(id) || (id == owner && side != Side::Both) {
        return Err(bad("a server-only package cannot be its own client"));
    }
    let range = text(row, "range")?.trim();
    if range.is_empty() { return Err(bad("empty peer range")); }
    VersionRange::try_parse(range).map_err(bad)?;
    let name = text(row, "protocol")?;
    protocol(name)?;
    if !name.starts_with(&format!("{owner}:")) { return Err(bad(format!("only {owner} may require its protocols"))); }
    let client = [Dependency { id: id.into(), range: range.into(), optional: false }];
    let mut members = Vec::<Member>::new();
    let items = row["members"].as_array().filter(|v| (1..=8).contains(&v.len()))
        .ok_or_else(|| bad(format!("{name} needs 1 to 8 client members")))?;
    for item in items {
        let m = member(item, owner, false, Side::Client, &client, MemberMode::Peer)?;
        if m.effect != "query" || members.iter().any(|other| other.id == m.id) {
            return Err(bad(format!("{name} requires distinct query members")));
        }
        members.push(m);
    }
    Ok(Peer { id: id.into(), range: range.into(), protocol: name.into(), wire: wire(&row["wire"])?, members })
}

pub(crate) fn read(root: &Node, id: &str, api: &str, side: Side, deps: &[Dependency]) -> Result<Option<Libraries>> {
    let Some(section) = root.get("libraries") else { return Ok(None) };
    if root.members().iter().filter(|m| m.key == "libraries").count() != 1 {
        return Err(bad("duplicate libraries selector"));
    }
    if !valid_owner(id) { return Err(bad(format!("reserved or invalid owner '{id}'"))); }
    let mode = if api == LOCAL_API {
        MemberMode::Local63
    } else if api == GAME_FUNCTION_API {
        MemberMode::Local64
    } else if api == format!("={FIXTURE_API}") {
        MemberMode::Fixture
    } else {
        return Err(bad(format!("binding 1 requires apiVersion {LOCAL_API} (or {GAME_FUNCTION_API} for gameFunction) and an explicit Gate generation")));
    };
    if !matches!(root.get("gate").and_then(Node::as_number), Some("0" | "1")) {
        return Err(bad("record the existing Gate generation explicitly before changing apiVersion"));
    }
    unique(section)?;
    let value = section.to_value();
    keys(&value, &["format", "binding", "provides", "uses", "observations", "numbers", "peers", "protocols"])?;
    if value["format"] != 1 || value["binding"] != 1 { return Err(bad("unsupported format or binding revision")); }
    let mut result = Libraries {
        binding: 1, provides: BTreeMap::new(), uses: BTreeMap::new(),
        peers: BTreeMap::new(), protocols: BTreeMap::new(),
        observations: BTreeMap::new(), numbers: BTreeMap::new(), mappings: BTreeMap::new(),
    };
    for (key, into) in [("provides", &mut result.provides), ("uses", &mut result.uses)] {
        let Some(array) = value.get(key) else { continue };
        for row in array.as_array().filter(|a| a.len() <= MAX_MEMBERS).ok_or_else(|| bad(format!("{key} must have at most {MAX_MEMBERS} entries")))? {
            let m = member(row, id, key == "provides", side, deps, mode)?;
            if key == "provides" && m.kind == "function" {
                result.mappings.insert(m.id.clone(), text(row, "mapping")?.to_owned());
            }
            if let Some(old) = into.insert(m.id.clone(), m) {
                return Err(bad(format!("duplicate member '{}' across kinds", old.id)));
            }
        }
    }
    if let Some(peers) = value.get("peers") {
        let peers = peers.as_array().filter(|v| side != Side::Client && (1..=16).contains(&v.len()))
            .ok_or_else(|| bad("a server or both-side package can require 1 to 16 client protocols"))?;
        for row in peers {
            let p = peer(row, id, side)?;
            if let Some(old) = result.peers.insert(p.protocol.clone(), p) {
                return Err(bad(format!("duplicate protocol {}", old.protocol)));
            }
        }
    }
    if let Some(protocols) = value.get("protocols") {
        let client = result.provides.values().any(|m| serde_json::from_str::<Value>(&m.canonical)
            .is_ok_and(|shape| shape["role"] == "client"));
        let protocols = protocols.as_object().filter(|v| client && side != Side::Server && (1..=16).contains(&v.len()))
            .ok_or_else(|| bad("a client provider can support 1 to 16 protocols"))?;
        for (name, version) in protocols {
            protocol(name)?;
            result.protocols.insert(name.clone(), wire(version)?);
        }
    }
    if let Some(sources) = value.get("observations") {
        let sources = sources.as_object().filter(|v| !v.is_empty())
            .ok_or_else(|| bad("observations must map local queries to required observations"))?;
        for (local, imported) in sources {
            let key = format!("{id}:{local}");
            let invalid = || bad(format!("{key} needs a local query and a direct required observation in the same role"));
            let query = result.provides.get(&key).filter(|m| m.kind == "call" && m.effect == "query").ok_or_else(invalid)?;
            let imported = imported.as_str().ok_or_else(invalid)?;
            let function = result.uses.get(imported)
                .filter(|m| m.kind == "function" && m.effect == "query" && !m.optional).ok_or_else(invalid)?;
            if serde_json::from_str::<Value>(&query.canonical).map_err(bad)?["role"]
                != serde_json::from_str::<Value>(&function.canonical).map_err(bad)?["role"] {
                return Err(invalid());
            }
            result.observations.insert(key, imported.to_owned());
        }
    }
    if let Some(inputs) = value.get("numbers") {
        for (local, row) in inputs.as_object().filter(|v| !v.is_empty())
            .ok_or_else(|| bad("numbers must map local queries to declared fields"))? {
            let key = format!("{id}:{local}");
            let invalid = || bad(format!("{key} needs a local authority query with one data source"));
            let query = result.provides.get(&key).filter(|m| m.kind == "call" && m.effect == "query").ok_or_else(invalid)?;
            if result.observations.contains_key(&key) || serde_json::from_str::<Value>(&query.canonical).map_err(bad)?["role"] != "authority" {
                return Err(invalid());
            }
            result.numbers.insert(key, number(id, row, deps)?);
        }
    }
    if result.provides.is_empty() && result.uses.is_empty() { return Err(bad("declare at least one member")); }
    Ok(Some(result))
}

pub(crate) fn folder_inventory(m: &KilnManifest, dir: &std::path::Path) -> Result<()> {
    let mut files = BTreeSet::new();
    for prefix in ["", "sigdb/", "registries/"] {
        if prefix == "registries/" && m.libraries.as_ref().is_none_or(|l| l.numbers.is_empty()) { continue; }
        let path = dir.join(prefix);
        if !path.is_dir() { continue; }
        for row in std::fs::read_dir(path)? {
            let row = row?;
            if row.file_type()?.is_file() {
                files.insert(format!("{prefix}{}", row.file_name().to_string_lossy()));
            }
        }
    }
    inventory(m, &files, |name| descriptor(std::fs::File::open(dir.join(name))?, name))
}

/// Reject an incomplete inventory even during a static preview. Presence is not a binding attestation.
pub(crate) fn inventory(m: &KilnManifest, names: &BTreeSet<String>, mut read: impl FnMut(&str) -> Result<Value>) -> Result<()> {
    let Some(libraries) = &m.libraries else { return Ok(()); };
    let require = |file: &str| if names.contains(file) { Ok(()) } else {
        Err(bad(format!("{} {} missing {file}. Include it in the final package with this exact spelling.", m.id, m.version)))
    };
    if m.entry_assembly.is_empty() { return Err(bad("a C# contract requires an entryAssembly")); }
    require(&m.entry_assembly)?;
    for export in &m.exports { require(export)?; }
    for f in libraries.provides.values().filter(|f| f.kind == "function") {
        require("gameFunctions.json")?;
        if is_local_api(&m.api_version) { continue; }
        let shape: Value = serde_json::from_str(&f.canonical).map_err(bad)?;
        for side in shape["sides"].as_array().ok_or_else(|| bad("missing executable sides"))? {
            require(&format!("sigdb/{}.json", side.as_str().ok_or_else(|| bad("invalid executable side"))?))?;
        }
    }
    if let Some(extra) = names.iter().find(|f| !f.contains('/') && f.to_ascii_lowercase().ends_with(".dll") && **f != m.entry_assembly) {
        return Err(bad(format!("AmbiguousExport: additional DLL {extra}. Binding 1 uses one entry assembly. Move CLR integrations to a required adapter.")));
    }
    if !libraries.mappings.is_empty() && is_local_api(&m.api_version) {
        if names.iter().any(|s| s.get(..6).is_some_and(|prefix| prefix.eq_ignore_ascii_case("sigdb/"))) {
            return Err(bad("a catalog contribution cannot also supply a private sigdb fragment. Keep it in a separate package."));
        }
        catalog(m, libraries, read("gameFunctions.json")?)?;
    } else if !libraries.mappings.is_empty() {
        require("sigdb/server.json")?;
        observations(m, libraries, read("gameFunctions.json")?, read("sigdb/server.json")?)?;
    }
    let mut registries = BTreeMap::new();
    for (query, input) in &libraries.numbers {
        // Foreign schemas are checked only against a selected data pack by the
        // staging host. Static selection never proves an applied number.
        if input.data_pack.is_some() { continue; }
        let local = input.registry.strip_prefix(&format!("{}:", m.id)).filter(|name| identifier(name))
            .ok_or_else(|| bad("invalid local registry"))?;
        let name = format!("registries/{local}.json");
        require(&name)?;
        if !registries.contains_key(&name) { registries.insert(name.clone(), read(&name)?); }
        if !declares_number(m, input, &registries[&name]) {
            return Err(bad(format!("{query} requires {} {} {}. Repair the pinned schema in {name} before starting.",
                input.registry, input.entry, input.field)));
        }
    }
    Ok(())
}

// A private input is an additional restriction on the existing declaration. The native
// composer still checks the whole schema and owns all edit and merge decisions.
pub(crate) fn declares_number(m: &KilnManifest, n: &DeclaredNumber, schema: &Value) -> bool {
    let field = &schema["fields"][&n.field];
    let value = &schema["entries"][&n.entry][&n.field];
    let Some(version) = schema["version"].as_str() else { return false };
    let (Some(v), Some(floor)) = (SemVersion::try_parse(version), SemVersion::try_parse(&n.version)) else { return false };
    schema["registrySchema"].as_i64() == Some(1) && schema["registry"] == n.registry && schema["declaredBy"] == m.id
        && schema.get("backend").is_none_or(|v| v == "kiln")
        && version == v.to_string() && version.split('.').all(|p| p.len() <= 9 && p.bytes().all(|b| b.is_ascii_digit()))
        && v.major == floor.major && (v.major != 0 || v.minor == floor.minor) && !v.compare(&floor).is_lt()
        && field["type"] == "int" && field["min"].as_i64() == Some(n.minimum.into())
        && field["max"].as_i64() == Some(n.maximum.into()) && field["default"].as_i64() == Some(n.fallback.into())
        && field["ops"] == n.ops && *field.get("applies").unwrap_or(&schema["applies"]) == n.applies
        && value.as_i64().is_some_and(|v| (i64::from(n.minimum)..=i64::from(n.maximum)).contains(&v))
}

pub(crate) fn descriptor(input: impl std::io::Read, name: &str) -> Result<Value> {
    use std::io::Read;
    let mut bytes = Vec::new();
    const MAX: usize = 256 * 1024;
    input.take(MAX as u64 + 1).read_to_end(&mut bytes)?;
    if bytes.len() > MAX { return Err(bad(format!("{name} exceeds 256 KiB"))); }
    let invalid = || bad(format!("{name}: malformed or ambiguous private descriptor"));
    let source = std::str::from_utf8(&bytes).map_err(|_| invalid())?;
    unique(&crate::jsonc::parse_tree(source).map_err(|_| invalid())?).map_err(|_| invalid())?;
    // Private files are strict JSON. JSONC remains supported in the manifest itself.
    serde_json::from_str(source).map_err(|_| invalid())
}

fn catalog(m: &KilnManifest, library: &Libraries, registry: Value) -> Result<()> {
    use serde_json::json;
    let mismatch = || bad(format!("{} {} gameFunctions.json: expected a checked weather.sampleAt timestamp projection", m.id, m.version));
    let entries = registry["entries"].as_array().filter(|a| a.len() == library.mappings.len()).ok_or_else(mismatch)?;
    if registry["registrySchema"] != 1 || registry.as_object().is_none_or(|r| r.len() != 2) { return Err(mismatch()); }
    let mut seen = BTreeSet::new();
    for row in entries {
        let local = row["id"].as_str().ok_or_else(mismatch)?;
        if !seen.insert(local) { return Err(mismatch()); }
        let mapping = library.mappings.get(&format!("{}:{local}", m.id)).ok_or_else(mismatch)?;
        if row != &json!({"id":local, "mapping":mapping, "catalog":"weather.sampleAt", "capability":"weather.sample",
                         "argument":"now", "mode":"observe"}) { return Err(mismatch()); }
    }
    Ok(())
}

/// Match LibraryFunctionMap.Read's deliberately narrow, descriptor-only observation shape.
/// No address search, installation or authority can result from passing a static inventory.
fn observations(m: &KilnManifest, libraries: &Libraries, registry: Value, fragment: Value) -> Result<()> {
    use serde_json::json;
    let mismatch = || bad(format!("{} {} gameFunctions.json: expected an advanced server observation matching its contract", m.id, m.version));
    let entries = registry["entries"].as_array().filter(|a| a.len() == libraries.mappings.len()).ok_or_else(mismatch)?;
    if registry["registrySchema"] != 1 || registry.as_object().is_none_or(|r| r.len() != 2) { return Err(mismatch()); }
    let mut seen = BTreeSet::new();
    let mut sigs = BTreeMap::new();
    for row in entries {
        let local = row["id"].as_str().filter(|s| s.matches('.').count() == 1).ok_or_else(mismatch)?;
        if !seen.insert(local) { return Err(mismatch()); }
        let id = format!("{}:{local}", m.id);
        let private = libraries.mappings.get(&id).ok_or_else(mismatch)?;
        let symbol = format!("{}/{private}", m.id);
        let shape: Value = serde_json::from_str(&libraries.provides.get(&id).ok_or_else(mismatch)?.canonical).map_err(bad)?;
        if shape["input"] != "u32" || shape["role"] != "authority" || shape["sides"] != json!(["server"])
            || shape["capabilities"].as_array().is_none_or(|a| a.len() != 1) { return Err(mismatch()); }
        let units = &shape["units"];
        let mut expected = json!({
            "id": local, "side": "server", "thread": "serverTick", "stability": "advanced",
            "symbol": symbol, "capability": format!("sig/{symbol}"), "callingConvention": "win64",
            "modes": ["observe"], "params": [{"name": units, "type": "u32", "reg": "rcx"}], "returns": "void",
        });
        if let Some(display) = row.get("displayName") {
            let name = display.as_str().ok_or_else(mismatch)?;
            if name.trim().is_empty() || name.encode_utf16().count() > 128 || name.chars().any(char::is_control) {
                return Err(mismatch());
            }
            expected["displayName"] = display.clone();
        }
        if row != &expected { return Err(mismatch()); }
        let sig = json!({
            "conv": "win64", "ret": "void", "invoke": "none", "args": [{"name": units, "type": "u32"}],
            "abi": {"reads": ["rcx"], "stack": [], "ret": "none"},
        });
        if sigs.insert(symbol, sig.clone()).is_some_and(|other| other != sig) { return Err(mismatch()); }
    }
    if fragment != json!({"format":1, "side":"server", "sigs":sigs}) {
        return Err(bad(format!("{} {} sigdb/server.json: missing or mismatched private descriptor", m.id, m.version)));
    }
    Ok(())
}

#[cfg(test)]
mod version_one_tests {
    use super::*;
    use crate::manifest::parse_kiln;

    const MARKET: &str = include_str!("../../../mods/samples/Community/Local/Market/kiln.mod.json");
    const ORCHARD: &str = include_str!("../../../schema/fixtures/libraries/game-functions/orchard.json");
    const FIXTURE_MARKET: &str = include_str!("../../../schema/fixtures/libraries/market.json");

    fn target(api: &str) -> Target {
        Target { api: api.into(), format: 1, binding: 1 }
    }

    fn refusal(text: &str, api: &str, t: Option<&Target>) -> Option<String> {
        let m = parse_kiln(text).unwrap();
        Target::refusal(&m, &SemVersion::try_parse(api).unwrap(), t, false, RunSide::Server)
    }

    #[test]
    fn only_a_stable_release_of_a_binding_major_qualifies() {
        for (api, qualified) in [
            ("0.2.63", true), ("0.2.64", true), ("0.2.69", true), ("1.0.0", true), ("1.4.2", true),
            ("0.2.62", false), ("0.1.9", false), ("0.2.63-libraries.1", false), ("1.0.0-rc.1", false),
            ("1.0.0+build.7", false), ("2.0.0", false), ("3.1.0", false),
        ] {
            assert_eq!(qualified_runtime_api(&SemVersion::try_parse(api).unwrap()), qualified, "{api}");
        }
        assert_eq!(LAST_BINDING_MAJOR, 1);
    }

    #[test]
    fn a_1x_target_admits_the_0263_and_0264_floors_and_keeps_every_refusal() {
        // The declarations stay as authored: 0.2.63 and 0.2.64 floors, pin csharp/1/1/0.2.63.
        assert_eq!(parse_kiln(MARKET).unwrap().api_version, LOCAL_API);
        assert_eq!(parse_kiln(ORCHARD).unwrap().api_version, GAME_FUNCTION_API);
        for api in ["1.0.0", "1.4.2"] {
            assert_eq!(refusal(MARKET, api, Some(&target(api))), None, "{api}");
            assert_eq!(refusal(ORCHARD, api, Some(&target(api))), None, "{api}");
        }
        let one = target("1.0.0");
        let binding = |r: Option<String>| assert!(r.is_some_and(|r| r.contains("library format 1 binding")));
        // No target, another API than the evidence, another format or binding revision.
        binding(refusal(MARKET, "1.0.0", None));
        binding(refusal(MARKET, "1.0.1", Some(&one)));
        binding(refusal(MARKET, "1.0.0", Some(&Target { format: 2, ..one.clone() })));
        binding(refusal(MARKET, "1.0.0", Some(&Target { binding: 2, ..one.clone() })));
        // The exact fixture prerelease never runs on a product target.
        binding(refusal(FIXTURE_MARKET, "1.0.0", Some(&one)));
        // A later major, a 1.x prerelease or build metadata, even with a matching target.
        for api in ["2.0.0", "1.0.0-rc.1", "1.1.0-beta.2", "1.0.0+build.7"] {
            binding(refusal(MARKET, api, Some(&target(api))));
            binding(refusal(ORCHARD, api, Some(&target(api))));
        }
        // 0.x is unchanged: 0.2.63 runs Market but not a 0.2.64 game function.
        assert_eq!(refusal(MARKET, "0.2.63", Some(&target("0.2.63"))), None);
        binding(refusal(ORCHARD, "0.2.63", Some(&target("0.2.63"))));
        assert_eq!(refusal(ORCHARD, "0.2.69", Some(&target("0.2.69"))), None);
        // Mutations stay refused on 1.x.
        let mutation = MARKET.replacen("\"effect\":\"query\"", "\"effect\":\"mutation\"", 1);
        assert_ne!(mutation, MARKET);
        assert!(refusal(&mutation, "1.0.0", Some(&one)).is_some_and(|r| r.contains("unqualified mutation")));
    }
}
