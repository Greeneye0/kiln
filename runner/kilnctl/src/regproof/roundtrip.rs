// SPDX-License-Identifier: MIT
//! The registry round-trip suite (registry proof step 3, BRIEF 6.1), kilnctl's half: the lab writes one file per side and
//! generation, kilnctl judges it. For every registry field a lab sample reads the value through the schema, writes a probe
//! value, reads it back through the schema and raw through reflection, reverts, and hashes the entry's resource bytes
//! before the write and after the revert. Live fields are proven in a live generation (kiln.content's store at world
//! load), boot fields in a boot generation (the boot resource patch before the game reads it), read-only fields by a
//! read. kilnctl compares the raw values with the Kiln value itself (per conversion; formulas in formula.rs) and fails
//! closed: a field without a passing sample in its generation, a failing sample, a missing generation or a suite of
//! another build leaves the field unproven.
//!
//! The file (`"kind": "registry-roundtrip"`, format 1; written by the lab's proof producer, which is not part of kilnctl):
//! ```jsonc
//! { "format": 1, "kind": "registry-roundtrip", "side": "server", "exeSha256": "<the exe's sha256>",
//!   "generation": "live",                       // live | boot
//!   "regmapDigest": "<sha256>",                 // the regmap/common the run used (regmap::digest); another one is set aside
//!   "constants": { "gear.seed": 10, "gear.creep": 0.15, "gear.armorOffset": 23, "gear.armorGradient": 15 },
//!   "kinds": { "items.manaCost": { "sint32": 138, "float": 0, "unknown": 0, "notInWorld": 55 } },   // impactConfig rows
//!   "notInWorld": { "items.manaCost": ["game:...", ...] },  // the entries counted notInWorld (in the id table, not the world)
//!   "samples": [ { "field": "items.maxStack", "entry": "game:...", "element": null,   // element: a list element's index
//!                  "read": 20, "probe": 21, "readBack": 21,                          // through the schema
//!                  "rawBefore": [20], "rawAfter": [21],                              // the row's paths, through reflection
//!                  "reverted": true, "bytesBefore": "<sha256>", "bytesAfter": "<sha256>", "error": null } ] }
//! ```
//! Raw values: numbers for int/float/bool members (a bool may be 0/1), a time member's nanoseconds, an enum member's game
//! name, a bitmask member's list of game names, an optional enum's [switch, name]. Entry ids name the game's entries:
//! suites are lab artefacts and stay outside the repository.
use super::formula;
use super::values;
use super::regmap::{RegMap, Row};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::BTreeMap;

pub const KIND: &str = "registry-roundtrip";

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Suite {
    #[serde(default)]
    pub format: u32,
    #[serde(default)]
    pub kind: String,
    #[serde(default)]
    pub side: String,
    #[serde(default)]
    pub exe_sha256: String,
    #[serde(default)]
    pub generation: String,
    /// the mapping the lab ran with ([`super::regmap::digest`] of its regmap/common)
    #[serde(default)]
    pub regmap_digest: String,
    #[serde(default)]
    pub constants: BTreeMap<String, f64>,
    /// impactConfig rows: how many of the build's entries hold the config in each kind (`sint32`, `float`, `uint32`), how many hold
    /// it in a kind the lab could not read (`unknown`), and how many of the build's id table the lab's world does not hold
    /// (`notInWorld`: nothing reads them there). A list leaf counts present elements per kind; notInWorld still names and
    /// counts parent entries (an absent ability covers all its events). Only the kinds the build has need evidence (coordinator ruling,
    /// 2026-11-23 ~1:20 PM). kilnctl compares the counts with the values export (review3 S1).
    #[serde(default)]
    pub kinds: BTreeMap<String, BTreeMap<String, u64>>,
    /// impactConfig rows: the ids of the entries counted `notInWorld` (whether they hold the config is the values export's
    /// to say)
    #[serde(default)]
    pub not_in_world: BTreeMap<String, Vec<String>>,
    /// fields the producer could not sample, with why in Kiln words (players read it as the unproven reason): for example
    /// drop tables the lab's world had not loaded
    #[serde(default)]
    pub unsampled: BTreeMap<String, String>,
    /// client-only step 3: the rows the producer found not applicable on its side (the other process's source or field), with
    /// the stage's words ("client-only: not on this side"); never sampled there
    #[serde(default)]
    pub not_applicable: BTreeMap<String, String>,
    #[serde(default)]
    pub samples: Vec<Sample>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Sample {
    pub field: String,
    #[serde(default)]
    pub entry: String,
    #[serde(default)]
    pub element: Option<u64>,
    /// what the schema read before the write: absent when the producer read nothing; a JSON null kept as one (attr-gear R4: a
    /// reference's null is "none", a value of its own, as most of abilities' releases[].skill are)
    #[serde(default, deserialize_with = "present")]
    pub read: Option<Value>,
    #[serde(default)]
    pub probe: Option<Value>,
    #[serde(default)]
    pub read_back: Option<Value>,
    #[serde(default)]
    pub raw_before: Option<Vec<Value>>,
    #[serde(default)]
    pub raw_after: Option<Vec<Value>>,
    #[serde(default)]
    pub reverted: Option<bool>,
    #[serde(default)]
    pub bytes_before: Option<String>,
    #[serde(default)]
    pub bytes_after: Option<String>,
    #[serde(default)]
    pub error: Option<String>,
    #[serde(default)]
    pub config_kind: Option<String>,
    /// a raw map row's sample (dev.32 R2d, conv configMap): the key it wrote ("0x765574f2"); its read and probe are that key's
    #[serde(default)]
    pub key: Option<String>,
    #[serde(default)]
    pub expect_refused: bool,
    #[serde(default)]
    pub refused: bool,
    #[serde(default)]
    pub refusal_reason: String,
    #[serde(default)]
    pub refusal_code: String,
}

/// A suite file; refuses another kind or format.
#[cfg(test)]
pub fn parse(text: &str) -> Result<Suite> {
    from_value(serde_json::from_str(text).context("not JSON")?)
}

pub fn from_value(v: Value) -> Result<Suite> {
    let s: Suite = serde_json::from_value(v).context("not a round-trip suite")?;
    if s.kind != KIND || s.format != 1 {
        bail!("not a {KIND} file of format 1 (kind {:?}, format {})", s.kind, s.format);
    }
    Ok(s)
}

/// How the raw values of a field were compared.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum Raw {
    /// kilnctl compared the raw member values with the Kiln value
    Compared,
    /// a formula row: formula.rs computes the formula over the raw values
    Formula,
    /// a list, reference or other structured value: proven through the schema, the revert and the bytes only
    SchemaOnly,
    /// a Kiln-valued row (G11b, items.toolWear): no game member; the one raw value is the Kiln service's own reading, compared
    Kiln,
}

#[derive(Debug, Clone, Serialize)]
pub struct FieldResult {
    pub ok: bool,
    pub samples: usize,
    pub passed: usize,
    pub raw: Raw,
    /// a step that failed: the mapping is wrong on this build
    pub problems: Vec<String>,
    /// evidence the lab did not give (no sample in the field's generation): the field is unproven, not wrong
    pub missing: Vec<String>,
    /// impactConfig rows: per config kind, what the proof holds ("proven", "none on this build", "not proven")
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    pub kinds: BTreeMap<String, String>,
    /// no sample: why, as the producer said it (Kiln words; the record's reason)
    #[serde(skip_serializing_if = "Option::is_none")]
    pub lab_reason: Option<String>,
}

/// The impact-config kinds a proof knows, as the producer names them.
/// dev.32 round 2: `time` (a TimeImpactConfig, buffs.tick.interval: its raw value is nanoseconds) and `enum` (an enum config,
/// impacts.pushBack: its raw value is the game's name): one round trip proves each.
/// dev.32 J1c: the scaled configs (a gem's values, which the game grows with the gem's level) and the unsigned whole-number ones
/// are kinds of their own: a scaled config keeps its value at another place than a plain one of the same storage, so the
/// evidence of one never stands for the other (`CONFIG_KIND_TABLE`).
/// debuff-perkhits (32.37): `buff` (a BuffImpactConfig, items.debuff): its raw value is the 16-byte reference, which the game hashes
/// (FNV-1a) to the buff's id; one round trip proves it, the reference read back as the buff Kiln wrote (`buffRef`).
pub const CONFIG_KINDS: [&str; 10] = ["sint32", "float", "time", "enum", "uint32", "scaledSint32", "scaledFloat", "scaledTime", "scaledUint32", "buff"];

/// What proves an impact-config kind.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum KindProof {
    /// a whole-number config: a whole round trip and a fractional probe refused with the named exactness reason
    Whole,
    /// a fractional config: a fractional round trip
    Fraction,
    /// a time or an enum config: one round trip (a time has no fraction to refuse; the raw value is nanoseconds or the game's name)
    Trip,
    /// an unsigned whole-number config (TM2's config-kind design: J1c's table plus R3c's rule, owner 11-27): Whole's evidence and a
    /// negative probe refused for the game's storage (not_fit), never wrapped; where the field's schema range refuses a negative
    /// number first (not_in_range), nothing negative reaches the binder, and that refusal stands for it
    Unsigned,
}

impl KindProof {
    /// A whole-number kind: its binder refuses a fraction (not_exact).
    pub fn whole(self) -> bool {
        matches!(self, KindProof::Whole | KindProof::Unsigned)
    }
}

/// One impact-config kind: its name (the producer's), the game's config type it is (kilnctl's reflection walk follows its value
/// member, `refl.rs`; none for enum configs, whose types are one per enum), what proves it, how its raw value compares (the
/// conv it compares as), the record's gap text, and whether a record names it at 0 entries (the kinds of dev.31's records).
pub struct ConfigKind {
    pub name: &'static str,
    pub game_type: Option<&'static str>,
    pub proof: KindProof,
    pub compares_as: &'static str,
    pub missing: &'static str,
    pub recorded_at_zero: bool,
}

pub const CONFIG_KIND_TABLE: [ConfigKind; 10] = [
    ConfigKind { name: "sint32", game_type: Some("keen::impact::Sint32ImpactConfig"), proof: KindProof::Whole, compares_as: "float", missing: MISSING_SINT32, recorded_at_zero: true },
    ConfigKind { name: "float", game_type: Some("keen::impact::FloatImpactConfig"), proof: KindProof::Fraction, compares_as: "float", missing: MISSING_FLOAT, recorded_at_zero: true },
    ConfigKind { name: "time", game_type: Some("keen::impact::TimeImpactConfig"), proof: KindProof::Trip, compares_as: "time", missing: MISSING_TIME, recorded_at_zero: false },
    ConfigKind { name: "enum", game_type: None, proof: KindProof::Trip, compares_as: "enum", missing: MISSING_ENUM, recorded_at_zero: false },
    ConfigKind { name: "uint32", game_type: Some("keen::impact::Uint32ImpactConfig"), proof: KindProof::Unsigned, compares_as: "float", missing: MISSING_UINT32, recorded_at_zero: false },
    ConfigKind { name: "scaledSint32", game_type: Some("keen::impact::ScaledSint32ImpactConfig"), proof: KindProof::Whole, compares_as: "float", missing: MISSING_SCALED_SINT32, recorded_at_zero: false },
    ConfigKind { name: "scaledFloat", game_type: Some("keen::impact::ScaledFloatImpactConfig"), proof: KindProof::Fraction, compares_as: "float", missing: MISSING_SCALED_FLOAT, recorded_at_zero: false },
    ConfigKind { name: "scaledTime", game_type: Some("keen::impact::ScaledTimeImpactConfig"), proof: KindProof::Trip, compares_as: "time", missing: MISSING_SCALED_TIME, recorded_at_zero: false },
    ConfigKind { name: "scaledUint32", game_type: Some("keen::impact::ScaledUint32ImpactConfig"), proof: KindProof::Unsigned, compares_as: "float", missing: MISSING_SCALED_UINT32, recorded_at_zero: false },
    ConfigKind { name: "buff", game_type: Some("keen::impact::BuffImpactConfig"), proof: KindProof::Trip, compares_as: "buffRef", missing: MISSING_BUFF, recorded_at_zero: false },
];

/// A config kind by its producer name.
pub fn config_kind_of(name: &str) -> Option<&'static ConfigKind> {
    CONFIG_KIND_TABLE.iter().find(|k| k.name == name)
}
/// The producer's count of id-table entries the lab's world does not hold (no live edit reaches them on this build).
pub const NOT_IN_WORLD: &str = "notInWorld";
/// A kind with no entry on the build: recorded, never a gap (a later build that has it must prove it).
pub const NONE_ON_THIS_BUILD: &str = "none on this build";
/// The `missing` texts of impactConfig rows (mod.rs turns them into the record's reasons).
pub const MISSING_SINT32: &str = "impact config: the build has Sint32 configs, but no Sint32 whole round trip and named fractional refusal";
pub const MISSING_FLOAT: &str = "impact config: the build has float configs, but no float fractional round trip";
pub const MISSING_TIME: &str = "impact config: the build has time configs, but no time round trip";
pub const MISSING_ENUM: &str = "impact config: the build has enum configs, but no round trip of one";
pub const MISSING_UINT32: &str = "impact config: the build has unsigned whole-number configs, but no uint32 whole round trip, named fractional \
                                  refusal and negative refusal";
pub const MISSING_SCALED_SINT32: &str =
    "impact config: the build has scaled Sint32 configs, but no scaled Sint32 whole round trip and named fractional refusal";
pub const MISSING_SCALED_FLOAT: &str = "impact config: the build has scaled float configs, but no scaled float fractional round trip";
pub const MISSING_SCALED_TIME: &str = "impact config: the build has scaled time configs, but no scaled time round trip";
pub const MISSING_SCALED_UINT32: &str = "impact config: the build has scaled unsigned whole-number configs, but no scaled uint32 whole round \
                                         trip, named fractional refusal and negative refusal";
pub const MISSING_BUFF: &str = "impact config: the build has buff configs, but no round trip of one (a buff written and read back through its reference)";
pub const MISSING_UNKNOWN: &str = "impact config: the lab could not read the config kind of some entries that hold it";
pub const MISSING_NONE: &str = "impact config: no entry of the build holds it";
pub const MISSING_KINDS: &str = "impact config: the lab did not count the config kinds of the build; need a Sint32 whole round trip, a named \
                                 fractional refusal, and a float-config fractional round trip";
/// dev.32 R2d: a raw map's writable key kinds (conv configMap, buffs.configs), as the producer names them; each kind the build has
/// needs its own round trip (sint32 and uint32 a whole one and a named fractional refusal, float a fractional one, time, bool and
/// enum one each). The read-only kinds (a reference, a scaled config, another kind) are read through the map, never written:
/// recorded with their count, no write to prove.
pub const MAP_KINDS: [&str; 6] = ["sint32", "uint32", "float", "time", "bool", "enum"];
pub const MAP_READ_ONLY: [&str; 3] = ["reference", "scaled", "other"];
pub const MISSING_MAP_KINDS: &str = "raw map: the lab did not count the keys of the build by kind";
pub const MISSING_MAP_UNKNOWN: &str = "raw map: the lab could not agree some keys' kind with the game's config type";

#[derive(Debug, Clone, Default, Serialize)]
pub struct Report {
    /// every generation the regmap needs has a suite of this build
    pub complete: bool,
    /// generations without a suite
    pub missing: Vec<String>,
    /// suites set aside (another side or build, an unknown generation)
    pub problems: Vec<String>,
    pub fields: BTreeMap<String, FieldResult>,
}

/// The suites of this side and exe with a known generation; the others are named in `problems`.
pub fn usable<'a>(side: &str, exe_sha256: &str, regmap_digest: &str, suites: &'a [Suite], problems: &mut Vec<String>) -> Vec<&'a Suite> {
    let mut out = Vec::new();
    for s in suites {
        if s.regmap_digest.is_empty() || !s.regmap_digest.eq_ignore_ascii_case(regmap_digest) {
            problems.push(format!("a {} suite of another mapping (regmapDigest {:?}, this proof's regmap/common is {}) was set aside: \
                                   it proves a mapping this proof does not judge", s.generation,
                                  s.regmap_digest.get(..12).unwrap_or(&s.regmap_digest), regmap_digest.get(..12).unwrap_or(regmap_digest)));
        } else if s.side != side {
            problems.push(format!("a {} suite of the {} side was set aside (this is the {side} side's proof)", s.generation, s.side));
        } else if !s.exe_sha256.eq_ignore_ascii_case(exe_sha256) {
            problems.push(format!("a {} suite of another exe ({}) was set aside", s.generation, s.exe_sha256.get(..12).unwrap_or(&s.exe_sha256)));
        } else if s.generation != "live" && s.generation != "boot" {
            problems.push(format!("a suite of generation {:?} was set aside (live or boot)", s.generation));
        } else {
            out.push(s);
        }
    }
    out
}

/// The gear constants a live suite carries (the balance registry's resolved values in the lab).
pub fn constants(suites: &[&Suite]) -> BTreeMap<String, f64> {
    suites.iter().filter(|s| s.generation == "live" && !s.constants.is_empty()).map(|s| s.constants.clone()).next().unwrap_or_default()
}

pub(crate) fn raw_kind(conv: &str) -> Raw {
    match conv {
        "int" | "knowledgeRewards" | "float" | "impactConfig" | "bool" | "time" | "eventTime" | "enum" | "flags" | "optionalEnum" | "position" | "flag" | "configMap" | "hasComponent"
        | "tooltipRow" => Raw::Compared,
        "formula" => Raw::Formula,
        "toolWear" | "actionSpeed" | "visibilityRange" | "fishingCatchCount" => Raw::Kiln,
        _ => Raw::SchemaOnly,
    }
}

fn num(v: &Value) -> Option<f64> {
    v.as_f64()
}

fn truthy(v: &Value) -> Option<bool> {
    match v {
        Value::Bool(b) => Some(*b),
        Value::Number(n) => n.as_f64().map(|x| x != 0.0),
        _ => None,
    }
}

/// Within float precision (the game keeps most numbers as 32-bit floats).
fn close(a: f64, b: f64) -> bool {
    (a - b).abs() <= 1e-6 * a.abs().max(b.abs()).max(1.0)
}

pub(super) fn same_value(a: &Value, b: &Value) -> bool {
    match (a, b) {
        (Value::Number(x), Value::Number(y)) => x.as_f64().zip(y.as_f64()).is_some_and(|(x, y)| close(x, y)),
        (Value::Array(x), Value::Array(y)) => x.len() == y.len() && x.iter().zip(y).all(|(x, y)| same_value(x, y)),
        (Value::Object(x), Value::Object(y)) => x.len() == y.len() && x.iter().all(|(k, v)| y.get(k).is_some_and(|w| same_value(v, w))),
        _ => a == b,
    }
}

fn names(v: &Value) -> Option<std::collections::BTreeSet<String>> {
    v.as_array()?.iter().map(|x| x.as_str().map(str::to_string)).collect()
}

/// Two Kiln values of a field are the same (a set of flags in any order).
fn same(conv: &str, a: &Value, b: &Value) -> bool {
    if conv == "flags" {
        return names(a).is_some_and(|x| Some(x) == names(b));
    }
    same_value(a, b)
}

/// How the raw member values differ from a Kiln value, per conversion; None when they agree.
fn raw_mismatch(row: &Row, raw: &[Value], kiln: &Value, config_kind: Option<&str>) -> Option<String> {
    let first = raw.first().unwrap_or(&Value::Null);
    if first.is_null() && row.conv != "optionalEnum" { return None; } // missing comparison, not a wrong value
    // an impact config of kind time (dev.32 round 2): the game's nanoseconds, as a time member's
    // dev.32 J1c: a scaled time config as a time; every impact-config kind compares as its table row says
    let conv = match (row.conv.as_str(), config_kind) {
        ("impactConfig", Some(k)) if config_kind_of(k).is_some_and(|t| t.compares_as != "float") => config_kind_of(k).map_or("float", |t| t.compares_as),
        // dev.32 R2d: a raw map key by its kind: a time's nanoseconds, a bool, an enum's game name as the Kiln value itself (a raw
        // map maps no names), every other kind a number
        ("configMap", Some("time")) => "time",
        ("configMap", Some("bool")) => "bool",
        ("configMap", Some("enum")) => "rawEnum",
        ("configMap", _) => "float",
        (c, _) => c,
    };
    let agree = match conv {
        "int" | "knowledgeRewards" => num(first).is_some() && num(first) == num(kiln),
        // G11b: kiln.toolwear status's cost in effect; -1 is the game's own one-point debit (the Kiln value 1)
        "toolWear" => num(first).map(|v| if v < 0.0 { 1.0 } else { v }).is_some_and(|v| Some(v) == num(kiln)),
        // attr-gear: kiln.combat's registry factor for the item in effect (1: none, the game's speed)
        "actionSpeed" => num(first).map(|v| if v <= 0.0 { 1.0 } else { v }).zip(num(kiln)).is_some_and(|(a, b)| close(a, b)),
        // dev.33.37: kiln.world.relevance's custom visibility range in metres (0: the game's own rule)
        "visibilityRange" => num(first).zip(num(kiln)).is_some_and(|(a, b)| close(a, b)),
        // 1.0: kiln.fishing's registry factor for the catch template (-1: none, the game gives one)
        "fishingCatchCount" => num(first).map(|v| if v < 0.0 { 1.0 } else { v }).zip(num(kiln)).is_some_and(|(a, b)| close(a, b)),
        // attr-gear: a tooltip row's number (ms for Duration, percent for Percentage and Float) against the Kiln value it shows
        "tooltipRow" => num(first).zip(num(kiln)).is_some_and(|(n, v)| {
            let k = match row.format.as_deref() { Some("Percentage") | Some("Float") => 100.0, Some("Duration") => 1000.0, _ => 1.0 };
            (n - (v * k).round()).abs() <= 0.5
        }),
        "float" | "impactConfig" => num(first).zip(num(kiln)).is_some_and(|(a, b)| close(a, b)),
        "bool" => truthy(first).is_some() && truthy(first) == kiln.as_bool(),
        // dev.32 R3c: whether the template holds the component (storage.craftingStock, water), the Kiln bool
        "hasComponent" => first.as_bool().is_some() && first.as_bool() == kiln.as_bool(),
        // eventTime: the first event of a kind (dev.32 abilities.timing.*), a keen::Time like time
        "time" | "eventTime" => num(first).zip(num(kiln)).is_some_and(|(ns, s)| (ns / 1e9 - s).abs() <= 1e-9 * s.abs().max(1.0)),
        // a world position's axis: the game's 32.32 fixed point, the Kiln value in metres (dev.32, world.noBuildZones)
        "position" => num(first).zip(num(kiln)).is_some_and(|(fx, m)| (fx / 4294967296.0 - m).abs() <= 1e-6 * m.abs().max(1.0)),
        "enum" => first.as_str().is_some() && first.as_str() == kiln.as_str().and_then(|k| row.values.get(k)).map(String::as_str),
        "rawEnum" => first.as_str().is_some() && first.as_str() == kiln.as_str(),
        // debuff-perkhits (32.37): a buff reference (the producer's GUID text of the 16 bytes) against the Kiln id of a game buff,
        // game:buff_<its 32-bit id>: the game finds the buff by the FNV-1a of the reference, so the reference names the buff when
        // they agree (whatever 16 bytes Kiln chose); a Kiln value that names no game buff (a mod's) never agrees, so the producer
        // probes with game buffs only (RegistryProofTestMod's buff mode)
        "buffRef" => first.as_str().and_then(buff_id_of_reference).zip(kiln.as_str().and_then(|k| k.strip_prefix("game:buff_")))
            .is_some_and(|(id, hex)| u32::from_str_radix(hex, 16).ok() == Some(id)),
        "flags" => {
            let want: Option<std::collections::BTreeSet<String>> =
                kiln.as_array().and_then(|a| a.iter().map(|k| k.as_str().and_then(|k| row.values.get(k)).cloned()).collect());
            want.is_some() && names(first) == want
        }
        // one named bit of a bitmask (creatures.tameable): set exactly when the Kiln value is true
        "flag" => match (names(first), kiln.as_bool(), row.values.values().next()) {
            (Some(set), Some(on), Some(bit)) => set.contains(bit) == on,
            _ => false,
        },
        "optionalEnum" => match kiln.as_str() {
            Some("none") => first.is_null() || truthy(first) == Some(false),
            Some(k) => (first.is_null() || truthy(first) == Some(true)) &&
                raw.get(1).is_none_or(|v| v.is_null() || v.as_str() == row.values.get(k).map(String::as_str)),
            None => false,
        },
        _ => true,
    };
    (!agree).then(|| format!("values {} do not give {kiln}", Value::Array(raw.to_vec())))
}

/// The game's id of the buff a reference names: the FNV-1a of its 16 bytes as the game stores them (a GUID's text in .NET's order:
/// the first three groups little-endian). None for text that is no GUID.
pub(crate) fn buff_id_of_reference(guid: &str) -> Option<u32> {
    let hex: String = guid.chars().filter(|c| *c != '-').collect();
    if hex.len() != 32 || !hex.chars().all(|c| c.is_ascii_hexdigit()) {
        return None;
    }
    let b: Vec<u8> = (0..16).map(|i| u8::from_str_radix(&hex[2 * i..2 * i + 2], 16).unwrap_or(0)).collect();
    let order = [3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15];
    let mut h: u32 = 0x811c9dc5;
    for i in order {
        h = (h ^ b[i] as u32).wrapping_mul(0x01000193);
    }
    Some(h)
}

/// A raw map key as the registry names it: "0x" and 8 lower-case hex digits.
fn is_map_key(k: &str) -> bool {
    k.len() == 10 && k.starts_with("0x") && k[2..].chars().all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
}

/// dev.32 R2d: the keys of a raw map field by kind in the values export, over the entries the lab's world holds (`outside`: those it
/// does not): what the producer's counts must agree with.
fn map_kind_counts(e: &values::Export, q: &str, outside: &std::collections::BTreeSet<&str>) -> Option<BTreeMap<String, u64>> {
    let (registry, field) = q.split_once('.')?;
    let entries = e.registries.get(registry)?;
    let mut c = BTreeMap::new();
    for (id, v) in entries {
        if outside.contains(id.as_str()) {
            continue;
        }
        if let Some(Value::Object(m)) = v.get(field) {
            for cell in m.values() {
                *c.entry(cell.get("kind").and_then(Value::as_str).unwrap_or("other").to_string()).or_insert(0) += 1;
            }
        }
    }
    Some(c)
}

/// A member the producer wrote, JSON null included (serde's Option alone reads a null as absent).
fn present<'de, D: serde::Deserializer<'de>>(d: D) -> std::result::Result<Option<Value>, D::Error> {
    Value::deserialize(d).map(Some)
}

fn show(v: &Option<Value>) -> String {
    v.as_ref().map(Value::to_string).unwrap_or_else(|| "nothing".into())
}

pub(crate) fn sample_problems(row: &Row, x: &Sample, raw: Raw) -> Vec<String> {
    let mut e = if x.entry.is_empty() { "(no entry)".to_string() } else { x.entry.clone() };
    if let Some(i) = x.element {
        e.push_str(&format!("[{i}]"));
    }
    if let Some(k) = &x.key {
        e.push_str(&format!(" key {k}"));
    }
    let mut p = Vec::new();
    // a raw map's sample names the key it wrote, of a kind the map knows (dev.32 R2d)
    if row.conv == "configMap" && (x.key.as_deref().is_none_or(|k| !is_map_key(k)) ||
                                   x.config_kind.as_deref().is_none_or(|k| !MAP_KINDS.contains(&k))) {
        p.push(format!("{e}: a raw map sample names its key (0x and 8 hex digits) and a writable kind"));
        return p;
    }
    if let Some(err) = &x.error {
        p.push(format!("{e}: the lab reported an error: {err}"));
        return p;
    }
    // a null read is a value only of a reference (none); any other kind read as null was not read
    let Some(read) = x.read.as_ref().filter(|v| !v.is_null() || row.conv == "ref") else {
        p.push(format!("{e}: no value was read through the schema"));
        return p;
    };
    let n = if raw == Raw::Kiln { 1 } else { row.paths.len() };  // a Kiln-valued row: the service's one reading
    let raw_check = |what: &str, v: &Option<Vec<Value>>, kiln: &Value, p: &mut Vec<String>| match v {
        None => p.push(format!("{e}: no raw values were read {what} the write")),
        Some(v) if v.len() != n => p.push(format!("{e}: {} raw values {what} the write, the row has {n} paths", v.len())),
        Some(v) => {
            if raw == Raw::Compared || raw == Raw::Kiln {
                if let Some(m) = raw_mismatch(row, v, kiln, x.config_kind.as_deref()) {
                    p.push(format!("{e}: {what} the write the raw member {m}"));
                }
            }
        }
    };
    raw_check("before", &x.raw_before, read, &mut p);
    if !row.writable() {
        if x.probe.is_some() {
            p.push(format!("{e}: a read-only field was written"));
        }
        return p;
    }
    let Some(probe) = &x.probe else {
        p.push(format!("{e}: no probe value was written"));
        return p;
    };
    if x.expect_refused {
        // a fractional probe of a whole-number config: impactConfig's whole kinds (Sint32, Uint32 and their scaled kinds, dev.32
        // J1c), a raw map's sint32 or uint32 key (dev.32 R2d); a negative probe of an unsigned config kind (TM2: R3c's rule on J1c's
        // table), refused for the game's storage, or by the field's schema range before it
        let kind = x.config_kind.as_deref().and_then(config_kind_of);
        let whole = match row.conv.as_str() {
            "impactConfig" => kind.is_some_and(|k| k.proof.whole()),
            "configMap" => matches!(x.config_kind.as_deref(), Some("sint32") | Some("uint32")),
            _ => false,
        };
        let fractional = num(probe).is_some_and(|n| n.is_finite() && n.fract() != 0.0);
        let negative = row.conv == "impactConfig" && num(probe).is_some_and(|n| n.is_finite() && n < 0.0 && n.fract() == 0.0);
        if negative && !kind.is_some_and(|k| k.proof == KindProof::Unsigned) {
            p.push(format!("{e}: a negative probe is refusal evidence of an unsigned kind only"));
        } else if !negative && (!whole || !fractional) {
            p.push(format!("{e}: not a fractional Sint32 refusal probe"));
        }
        let code_ok = if negative { matches!(x.refusal_code.as_str(), "not_fit" | "not_in_range") } else { x.refusal_code == "not_exact" };
        if !x.refused || !code_ok || x.refusal_reason.is_empty() {
            p.push(if negative { format!("{e}: a negative unsigned value was not refused with a named storage (or range) reason") }
                   else { format!("{e}: a fractional whole-number value was not refused with a named exactness reason") });
        }
        if x.read_back.as_ref().is_none_or(|b| !same(&row.conv, b, read)) {
            p.push(format!("{e}: the refused probe changed the schema value"));
        }
        raw_check("after", &x.raw_after, read, &mut p);
        if x.raw_before != x.raw_after || x.bytes_before.as_ref().is_none_or(String::is_empty) || x.bytes_before != x.bytes_after {
            p.push(format!("{e}: the refused probe changed the raw value or resource bytes"));
        }
        return p;
    }
    if same(&row.conv, probe, read) {
        p.push(format!("{e}: the probe equals the value before the write: the write proves nothing"));
    }
    match &x.read_back {
        Some(b) if same(&row.conv, b, probe) => {}
        b => p.push(format!("{e}: read back {} after writing {probe}", show(b))),
    }
    raw_check("after", &x.raw_after, probe, &mut p);
    if raw == Raw::Compared {
        if let (Some(before), Some(after)) = (&x.raw_before, &x.raw_after) {
            if before.iter().zip(after).any(|(a, b)| !a.is_null() && b.is_null()) {
                p.push(format!("{e}: a raw member became unreadable after the write"));
            }
        }
    }
    // structured values are proven through Kiln's own mapping both ways: the game's members must at least have moved
    if raw == Raw::SchemaOnly && !same(&row.conv, probe, read) {
        if let (Some(a), Some(b)) = (&x.raw_before, &x.raw_after) {
            if a.len() == n && a == b {
                p.push(format!("{e}: the raw members did not change after a write that changed the value"));
            }
        }
    }
    if x.reverted != Some(true) {
        p.push(format!("{e}: the write was not reverted"));
    }
    match (&x.bytes_before, &x.bytes_after) {
        (Some(a), Some(b)) if !a.is_empty() && a.eq_ignore_ascii_case(b) => {}
        (Some(_), Some(_)) => p.push(format!("{e}: the resource bytes after the revert differ from before")),
        _ => p.push(format!("{e}: the resource bytes were not hashed before the write and after the revert")),
    }
    p
}

/// Every mapped row of the regmap against the suites of this side and exe.
///
/// impactConfig rows are judged against the producer's kind counts, which must account for every entry `values` (the new
/// build's values export) holds the config for (review3 S1).
pub fn check(all: &RegMap, side: &str, exe_sha256: &str, regmap_digest: &str, suites: &[Suite], values: Option<&values::Export>) -> Report {
    let mut r = Report::default();
    let good = usable(side, exe_sha256, regmap_digest, suites, &mut r.problems);
    // client-only step 3: the rows that apply on this side; a lab sample of another side's row is set aside (named), never judged
    let map = &super::regmap::on_side(all, side);
    let here: std::collections::BTreeSet<String> = super::regmap::qualified(map).into_iter().map(|(q, ..)| q).collect();
    let known: std::collections::BTreeSet<String> = super::regmap::qualified(all).into_iter().map(|(q, ..)| q).collect();
    let aside: std::collections::BTreeSet<&str> = good.iter().flat_map(|s| s.samples.iter())
        .map(|x| x.field.as_str()).filter(|q| known.contains(*q) && !here.contains(*q)).collect();
    for q in aside {
        r.problems.push(format!("a sample of {q} was set aside: the field is not applicable on the {side} side"));
    }
    let rows: Vec<(String, &Row)> = super::regmap::qualified(map).into_iter().filter(|(_, _, _, row)| row.has_mapping()).map(|(q, _, _, row)| (q, row)).collect();
    let needs_boot = rows.iter().any(|(_, row)| row.backend == "boot" || row.backend == "hook");
    for g in ["live", "boot"] {
        if (g == "live" || needs_boot) && !good.iter().any(|s| s.generation == g) {
            r.missing.push(g.to_string());
        }
    }
    r.complete = r.missing.is_empty();
    for (q, row) in rows {
        let want = match row.backend.as_str() {
            // a hooks registry's value (limits): the producer samples Kiln's hook at resources-ready, with the boot fields
            "boot" | "hook" => Some("boot"),
            "live" => Some("live"),
            _ => None,
        };
        let raw = raw_kind(&row.conv);
        let (mut problems, mut samples, mut passed, mut in_generation) = (Vec::new(), 0, 0, false);
        let mut unread = false;
        // impactConfig: per config kind (a whole or plain round trip, a fractional round trip, a named fractional refusal)
        let mut evidence: BTreeMap<&str, (bool, bool, bool, bool)> = BTreeMap::new();  // ..., a negative refused (an unsigned kind)
        let mut map_trips: BTreeMap<String, (bool, bool)> = BTreeMap::new();  // a raw map: per kind (a round trip, a fractional refusal)
        for s in &good {
            for x in s.samples.iter().filter(|x| x.field == q) {
                // a member the lab could not read raw: no evidence for the comparison (missing), not a wrong value
                let null = |v: &Option<Vec<Value>>| v.as_ref().is_some_and(|v| v.iter().any(Value::is_null));
                let incomplete = (raw == Raw::Compared || raw == Raw::Kiln) && (null(&x.raw_before) || null(&x.raw_after));
                unread |= incomplete;
                samples += 1;
                let p = sample_problems(row, x, raw); // still judge read-back, revert, bytes, and readable members
                if p.is_empty() && !incomplete {
                    passed += 1;
                    let right_generation = want.is_none_or(|g| g == s.generation);
                    in_generation |= right_generation;
                    if right_generation && row.conv == "configMap" {
                        if let Some(k) = x.config_kind.as_deref() {
                            let fractional = x.probe.as_ref().and_then(num).is_some_and(|n| n.fract() != 0.0);
                            let t = map_trips.entry(k.to_string()).or_default();
                            if x.expect_refused { t.1 |= fractional } else { t.0 |= k != "float" || fractional }
                        }
                    }
                    if right_generation && row.conv == "impactConfig" {
                        let fractional = x.probe.as_ref().and_then(num).is_some_and(|n| n.fract() != 0.0);
                        if let Some(k) = x.config_kind.as_deref().and_then(config_kind_of) {
                            let e = evidence.entry(k.name).or_default();
                            let negative = x.probe.as_ref().and_then(num).is_some_and(|n| n < 0.0 && n.fract() == 0.0);
                            e.0 |= !fractional && !x.expect_refused;
                            e.1 |= fractional && !x.expect_refused;
                            e.2 |= fractional && x.expect_refused;
                            e.3 |= negative && x.expect_refused;
                        }
                    }
                }
                problems.extend(p.into_iter().map(|m| format!("{} generation: {m}", s.generation)));
            }
        }
        let where_ = want.map(|g| format!(" in a {g} generation")).unwrap_or_default();
        let mut missing = Vec::new();
        let mut lab_reason = None;
        if !in_generation && unread {
            missing.push(format!("the lab could read no raw value of the field's members{where_}: the field is not proven on this build"));
        } else if samples == 0 {
            missing.push(format!("no round-trip sample{where_}: the field is not proven on this build"));
            lab_reason = good.iter().filter(|s| want.is_none_or(|g| g == s.generation)).find_map(|s| s.unsampled.get(&q)).cloned();
            // the producer's view of the field's side is not kilnctl's (another schema): it stays unproven, with the producer's why
            if let Some(w) = good.iter().find_map(|s| s.not_applicable.get(&q)) {
                missing.push(format!("the lab's producer found it not applicable on the {side} side ({w}), the tree's schema does not"));
            }
        } else if !in_generation && problems.is_empty() {
            missing.push(format!("no round-trip sample{where_} (only in another generation): the field is not proven on this build"));
        }
        let mut kinds = BTreeMap::new();
        if row.conv == "configMap" {
            // dev.32 R2d: the producer's count of the build's keys by kind (entries the lab's world does not hold counted apart), agreed
            // with the values export's keys; each writable kind the build has needs its round trip, a whole-number kind its refusal
            let counts = good.iter().filter(|s| want.is_none_or(|g| g == s.generation)).find_map(|s| Some((s.kinds.get(&q)?, s)));
            match counts {
                None => missing.push(MISSING_MAP_KINDS.into()),
                Some((c, suite)) => {
                    let n = |k: &str| c.get(k).copied().unwrap_or(0);
                    let listed: std::collections::BTreeSet<&str> =
                        suite.not_in_world.get(&q).map(|v| v.iter().map(String::as_str).collect()).unwrap_or_default();
                    if listed.len() as u64 != n(NOT_IN_WORLD) {
                        missing.push(format!("{MISSING_MAP_UNKNOWN} (the lab counted {} entries outside its world but named {})", n(NOT_IN_WORLD), listed.len()));
                    }
                    match values.and_then(|v| map_kind_counts(v, &q, &listed)) {
                        None => missing.push(format!("{MISSING_MAP_UNKNOWN} (no values export of this build to check the lab's counts against)")),
                        Some(export) => {
                            for k in MAP_KINDS.iter().chain(MAP_READ_ONLY.iter()) {
                                let have = export.get(*k).copied().unwrap_or(0);
                                if have != n(k) {
                                    missing.push(format!("{MISSING_MAP_UNKNOWN} ({k}: the values export holds {have} keys in the lab's world, the lab counted {})", n(k)));
                                }
                            }
                            for (k, have) in export.iter().filter(|(k, _)| !MAP_KINDS.contains(&k.as_str()) && !MAP_READ_ONLY.contains(&k.as_str())) {
                                missing.push(format!("{MISSING_MAP_UNKNOWN} ({have} keys of kind {k:?}, which kilnctl does not know)"));
                            }
                        }
                    }
                    for k in MAP_KINDS {
                        let (trip, refusal) = map_trips.get(k).copied().unwrap_or_default();
                        let whole = k == "sint32" || k == "uint32";
                        let state = if n(k) == 0 {
                            NONE_ON_THIS_BUILD.to_string()
                        } else if trip && (refusal || !whole) {
                            format!("proven ({} keys on this build)", n(k))
                        } else {
                            missing.push(format!("raw map: the build has {k} keys, but no {}", if whole && trip { "named fractional refusal of one" } else { "round trip of one" }));
                            format!("not proven ({} keys on this build)", n(k))
                        };
                        kinds.insert(k.to_string(), state);
                    }
                    for k in MAP_READ_ONLY {
                        if n(k) > 0 {
                            kinds.insert(k.to_string(), format!("read only ({} keys on this build; the raw map never writes them)", n(k)));
                        }
                    }
                    if n("unknown") > 0 {
                        missing.push(format!("{MISSING_MAP_UNKNOWN} ({} keys)", n("unknown")));
                        kinds.insert("unknown".into(), format!("{} keys", n("unknown")));
                    }
                    if n(NOT_IN_WORLD) > 0 {
                        kinds.insert(NOT_IN_WORLD.into(), format!("{} entries not in the lab's world (no edit reaches them on this build)", n(NOT_IN_WORLD)));
                    }
                }
            }
        }
        if row.conv == "impactConfig" {
            // the producer's count of the build's entries per config kind, from a suite of the row's generation
            let counts = good.iter().filter(|s| want.is_none_or(|g| g == s.generation)).find_map(|s| Some((s.kinds.get(&q)?, s)));
            match counts {
                None => {
                    let ev = |k: &str| evidence.get(k).copied().unwrap_or_default();
                    if !(ev("sint32").0 && ev("sint32").2 && ev("float").1) {
                        missing.push(MISSING_KINDS.into());
                    }
                }
                Some((c, suite)) => {
                    let n = |k: &str| c.get(k).copied().unwrap_or(0);
                    // review3 S1: the counts decide "none on this build" only when they classify every entry the values
                    // export holds the config for (in a kind, or not in the lab's world); any other difference is unknown
                    let mut unexplained = 0;
                    match values.and_then(|v| values::holders(v, &q)) {
                        None => missing.push(format!("{MISSING_UNKNOWN} (no values export of this build to check the lab's counts against)")),
                        Some(holders) => {
                            let listed: std::collections::BTreeSet<&str> =
                                suite.not_in_world.get(&q).map(|v| v.iter().map(String::as_str).collect()).unwrap_or_default();
                            // A list leaf's holders are indexed; a parent entry named outside the world covers all its elements.
                            let off_world = holders.iter().filter(|h| listed.contains(h.as_str()) ||
                                (q.contains("[].") && h.rsplit_once('[').is_some_and(|(entry, _)| listed.contains(entry)))).count() as u64;
                            let in_world = holders.len() as u64 - off_world;
                            let counted = CONFIG_KINDS.iter().map(|k| n(k)).sum::<u64>() + n("unknown");
                            if listed.len() as u64 != n(NOT_IN_WORLD) {
                                missing.push(format!("{MISSING_UNKNOWN} (the lab counted {} entries outside its world but named {})",
                                                     n(NOT_IN_WORLD), listed.len()));
                            }
                            unexplained = in_world.abs_diff(counted);
                            if unexplained > 0 {
                                missing.push(format!("{MISSING_UNKNOWN} ({unexplained} entries: the values export holds it for {in_world} entries in the \
                                                      lab's world, the lab counted {counted})"));
                            }
                            if off_world > 0 && row.backend != "live" {
                                // a boot edit reaches entries the world has not loaded: there the counts prove nothing
                                missing.push(format!("{MISSING_UNKNOWN} ({off_world} entries outside the lab's world, which a boot edit reaches)"));
                                unexplained += off_world;
                            } else if off_world > 0 {
                                kinds.insert(NOT_IN_WORLD.into(), format!("{off_world} entries not in the lab's world (no edit reaches them on this build)"));
                            }
                        }
                    }
                    for k in &CONFIG_KIND_TABLE {
                        let (kind, gap) = (k.name, k.missing);
                        let (plain, fraction, refusal, negative) = evidence.get(kind).copied().unwrap_or_default();
                        let have = match k.proof {
                            KindProof::Whole => plain && refusal,
                            KindProof::Unsigned => plain && refusal && negative,
                            KindProof::Fraction => fraction,
                            KindProof::Trip => plain || fraction,
                        };
                        if !k.recorded_at_zero && n(kind) == 0 {
                            continue;  // a kind of dev.32's configs only: the records of dev.31's number configs keep their shape
                        }
                        let state = if n(kind) == 0 {
                            NONE_ON_THIS_BUILD.to_string()
                        } else if have {
                            format!("proven ({} entries on this build)", n(kind))
                        } else {
                            missing.push(gap.into());
                            format!("not proven ({} entries on this build)", n(kind))
                        };
                        kinds.insert(kind.to_string(), state);
                    }
                    if n("unknown") > 0 {
                        missing.push(format!("{MISSING_UNKNOWN} ({} entries)", n("unknown")));
                    }
                    // review3 S2: a kind kilnctl does not know (a later producer or build) is never proven by the others
                    for (kind, count) in c.iter().filter(|(k, v)| **v > 0 && !CONFIG_KINDS.contains(&k.as_str()) && *k != "unknown" && *k != NOT_IN_WORLD) {
                        missing.push(format!("{MISSING_UNKNOWN} ({count} entries of kind {kind:?}, which kilnctl does not know)"));
                        kinds.insert(kind.clone(), format!("not proven ({count} entries on this build; kilnctl does not know this kind)"));
                    }
                    if n("unknown") + unexplained > 0 {
                        kinds.insert("unknown".into(), format!("{} entries", n("unknown") + unexplained));
                    }
                    if CONFIG_KINDS.iter().all(|k| n(k) == 0) && n("unknown") == 0 {
                        missing.push(MISSING_NONE.into());
                    }
                }
            }
        }
        r.fields.insert(q, FieldResult { ok: problems.is_empty() && missing.is_empty(), samples, passed, raw, problems, missing, kinds, lab_reason });
    }
    r
}

/// The formula samples of a field (raw values as numbers), for formula.rs.
pub fn formula_samples(suites: &[&Suite], field: &str) -> Vec<formula::Sample> {
    let nums = |v: &Option<Vec<Value>>| v.as_ref().map(|v| v.iter().filter_map(Value::as_f64).collect()).unwrap_or_default();
    suites
        .iter()
        .flat_map(|s| s.samples.iter().filter(|x| x.field == field))
        .map(|x| formula::Sample {
            entry: x.entry.clone(),
            read: x.read.as_ref().and_then(Value::as_f64),
            probe: x.probe.as_ref().and_then(Value::as_f64),
            raw_before: nums(&x.raw_before),
            raw_after: nums(&x.raw_after),
        })
        .collect()
}


#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::regproof::regmap::tests::{DIGEST, sample};
    use serde_json::json;

    pub(crate) const SHA: &str = "1111111111111111111111111111111111111111111111111111111111111111";

    /// dev.32: an eventTime row (abilities.timing.*: the first event of a kind) compares its raw keen::Time (nanoseconds) with
    /// the Kiln seconds, as a time row does; it is a compared kind, not schema-only.
    #[test]
    fn event_time_rows_compare_nanoseconds_with_seconds() {
        let row = Row { paths: vec!["subSequences[0].events[keen::actor::SpawnEntityEvent#0].time".into()], conv: "eventTime".into(),
                        backend: "live".into(), ..Default::default() };
        assert_eq!(raw_kind("eventTime"), Raw::Compared);
        assert!(raw_mismatch(&row, &[json!(650000000)], &json!(0.65), None).is_none());
        assert!(raw_mismatch(&row, &[json!(900000000)], &json!(0.65), None).is_some(), "another event's time does not give the field's");
    }

    #[test]
    fn gamedata_list_scalar_samples_compare_the_element() {
        let map = RegMap::from([("abilities".into(), crate::regproof::regmap::parse(&json!({
            "regmap": 1, "registry": "abilities", "entries": {"kind": "resource", "resourceType": "keen::actor::ActorSequenceResource"},
            "rows": {
                "releases[].time": {"paths": ["time"], "conv": "time", "read": "now", "backend": "live"},
                "impulses[].upright.y": {"paths": ["uprightImpulse.y"], "conv": "float", "read": "now", "backend": "live"},
                "costs[].ignore": {"paths": ["ignoreCostMask"], "conv": "flags", "read": "now", "backend": "live", "values": {"fuel": "FuelAmount", "mana": "Mana"}}
            }}).to_string(), "abilities").unwrap())]);
        let bytes = "ab".repeat(32);
        let mk = |field: &str, extra: Value| {
            let mut x = json!({"field": field, "entry": "game:cast", "element": 1, "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
            x.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            x
        };
        let suite = from_value(json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "regmapDigest": DIGEST,
            "generation": "live", "samples": [
                mk("abilities.releases[].time", json!({"read": 0.65, "probe": 0.4, "readBack": 0.4, "rawBefore": [650000000], "rawAfter": [400000000]})),
                mk("abilities.impulses[].upright.y", json!({"read": 2.0, "probe": 2.5, "readBack": 2.5, "rawBefore": [2.0], "rawAfter": [2.5]})),
                mk("abilities.costs[].ignore", json!({"read": ["fuel"], "probe": ["mana"], "readBack": ["mana"], "rawBefore": [["FuelAmount"]], "rawAfter": [["Mana"]]}))
            ]})).unwrap();
        let r = check(&map, "server", SHA, DIGEST, &[suite.clone()]);
        assert!(r.complete && r.fields.values().all(|f| f.ok), "{r:?}");
        let mut bad = suite;
        bad.samples[0].raw_after = Some(vec![json!(900000000)]);
        let r = check(&map, "server", SHA, DIGEST, &[bad]);
        assert!(!r.fields["abilities.releases[].time"].ok);
        assert!(r.fields["abilities.releases[].time"].problems.iter().any(|p| p.contains("game:cast[1]")), "{r:?}");
    }

    #[test]
    fn gamedata_list_config_samples_account_for_all_elements() {
        let map = RegMap::from([("abilities".into(), crate::regproof::regmap::parse(&json!({
            "regmap": 1, "registry": "abilities", "entries": {"kind": "resource", "resourceType": "keen::actor::ActorSequenceResource"},
            "rows": {"buffs[].duration": {"paths": ["impactValues"], "conv": "impactConfig", "config": "0xbee6d4a9", "read": "now", "backend": "live"}}
        }).to_string(), "abilities").unwrap())]);
        // The native values exporter stores list elements inside the parent list, never at a literal "buffs[].duration" key.
        let values = super::super::values::tests::export(SHA, "1", "none", json!({"abilities": {
            "game:cast": {"buffs": [{"duration": 2.0}, {"duration": null}, {"duration": 3.0}]},
            "game:empty": {"buffs": [{"duration": null}]},
            "game:outside": {"buffs": [{"duration": 4.0}, {"duration": 5.0}]}
        }}));
        let bytes = "ab".repeat(32);
        let mut suite = from_value(json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "regmapDigest": DIGEST,
            "generation": "live", "kinds": {"abilities.buffs[].duration": {"time": 2, "unknown": 0, "notInWorld": 1}},
            "notInWorld": {"abilities.buffs[].duration": ["game:outside"]},
            "samples": [{"field": "abilities.buffs[].duration", "entry": "game:cast", "element": 2, "configKind": "time",
                "read": 3.0, "probe": 2.25, "readBack": 2.25, "rawBefore": [3000000000u64], "rawAfter": [2250000000u64],
                "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes}]})).unwrap();
        let r = super::check(&map, "server", SHA, DIGEST, &[suite.clone()], Some(&values));
        let f = &r.fields["abilities.buffs[].duration"];
        assert!(f.ok && f.samples == 1 && f.passed == 1, "{f:?}");
        assert!(f.kinds["notInWorld"].starts_with("2 entries"), "both events of an absent ability are outside: {f:?}");
        // Counting only one of an ability's two present configs must leave the row unproven, not declare another kind absent.
        suite.kinds.get_mut("abilities.buffs[].duration").unwrap().insert("time".into(), 1);
        let r = super::check(&map, "server", SHA, DIGEST, &[suite], Some(&values));
        let f = &r.fields["abilities.buffs[].duration"];
        assert!(!f.ok && f.missing.iter().any(|s| s.starts_with(MISSING_UNKNOWN)), "{f:?}");
    }

    /// The check without a values export (the rows these tests judge have no kind counts).
    fn check(map: &RegMap, side: &str, exe_sha256: &str, regmap_digest: &str, suites: &[Suite]) -> Report {
        super::check(map, side, exe_sha256, regmap_digest, suites, None)
    }

    /// A values export where `holders` entries of plans hold `cap` (and one entry does not).
    fn cap_holders(holders: &[&str]) -> super::super::values::Export {
        let mut plans: serde_json::Map<String, Value> = holders.iter().map(|h| (h.to_string(), json!({"cap": 2}))).collect();
        plans.insert("game:capless".into(), json!({"other": 1}));
        super::super::values::tests::export(SHA, "1", "none", json!({"plans": plans}))
    }

    pub(crate) fn good_sample(field: &str) -> Value {
        let bytes = "ab".repeat(32);
        let base = json!({"field": field, "entry": "game:thing", "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
        let mut s = base.as_object().unwrap().clone();
        let extra = match field {
            "gadgets.size" => json!({"read": 20, "probe": 21, "readBack": 21, "rawBefore": [20], "rawAfter": [21]}),
            "gadgets.tier" => json!({"read": "low", "probe": "high", "readBack": "high", "rawBefore": ["Low"], "rawAfter": ["High"]}),
            "gadgets.power" => json!({"read": 30, "probe": 44, "readBack": 44, "rawBefore": [1.525, 1.25, 4], "rawAfter": [2.225, 1.25, 4]}),
            "gadgets.label" => json!({"read": true, "rawBefore": [1], "reverted": null, "bytesAfter": null}),
            "plans.parts" => json!({"read": [{"item": "game:a", "count": 2}], "probe": [{"item": "game:a", "count": 3}],
                                    "readBack": [{"item": "game:a", "count": 3}], "rawBefore": [[7]], "rawAfter": [[7, 1]]}),
            "plans.parts[].count" => json!({"element": 0, "read": 2, "probe": 5, "readBack": 5, "rawBefore": [2], "rawAfter": [5]}),
            "plans.cap" => json!({"read": 1.5, "probe": 2.25, "readBack": 2.25, "rawBefore": [1.5], "rawAfter": [2.25]}),
            _ => json!({}),
        };
        for (k, v) in extra.as_object().unwrap() {
            s.insert(k.clone(), v.clone());
        }
        Value::Object(s)
    }

    pub(crate) fn suite(generation: &str, fields: &[&str]) -> Suite {
        let samples: Vec<Value> = fields.iter().map(|f| good_sample(f)).collect();
        parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": generation, "regmapDigest": DIGEST,
                      "constants": {"gear.seed": 10, "gear.creep": 0.15, "gear.armorOffset": 23, "gear.armorGradient": 15},
                      "samples": samples}).to_string()).unwrap()
    }

    pub(crate) fn full() -> Vec<Suite> {
        vec![suite("live", &["gadgets.size", "gadgets.tier", "gadgets.power", "gadgets.label", "plans.parts", "plans.parts[].count"]),
             suite("boot", &["plans.cap"])]
    }

    fn map_with_float_cap() -> RegMap {
        let mut m = sample();
        m.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().conv = "float".into();
        m
    }

    fn edit(suites: &mut [Suite], field: &str, f: impl Fn(&mut Sample)) {
        for s in suites {
            for x in &mut s.samples {
                if x.field == field {
                    f(x);
                }
            }
        }
    }

    #[test]
    fn a_suite_of_another_mapping_is_set_aside() {
        // a lab run with another regmap/common (an older deploy, a row fixed since) proves nothing about this one
        let mut other = full();
        other[0].regmap_digest = "e2".repeat(32);
        other[1].regmap_digest.clear();
        let r = check(&map_with_float_cap(), "server", SHA, DIGEST, &other);
        assert!(!r.complete, "{r:?}");
        assert_eq!(r.problems.len(), 2, "{:?}", r.problems);
        assert!(r.problems.iter().all(|p| p.contains("another mapping")), "{:?}", r.problems);
        assert!(r.fields.values().all(|f| !f.ok));
    }

    #[test]
    fn parses_only_round_trip_suites() {
        assert!(parse(r#"{"format": 1, "kind": "registry-values"}"#).is_err());
        assert!(parse(r#"{"format": 2, "kind": "registry-roundtrip"}"#).is_err());
        assert!(parse("[").is_err());
        assert_eq!(full()[0].samples.len(), 6);
    }

    #[test]
    fn a_complete_suite_proves_every_mapped_field() {
        let r = check(&map_with_float_cap(), "server", SHA, DIGEST, &full());
        assert!(r.complete, "{r:?}");
        for (q, f) in &r.fields {
            assert!(f.ok, "{q}: {f:?}");
        }
        assert_eq!(r.fields.len(), 7, "{:?}", r.fields.keys().collect::<Vec<_>>());
        assert_eq!(r.fields["gadgets.size"].raw, Raw::Compared);
        assert_eq!(r.fields["gadgets.power"].raw, Raw::Formula);
        assert_eq!(r.fields["plans.parts"].raw, Raw::SchemaOnly);
        assert!(!r.fields.contains_key("gadgets.glow"), "an unmapped row is not proven by a lab");
    }

    #[test]
    fn a_missing_generation_or_another_build_fails_closed() {
        let only_live = vec![full().remove(0)];
        let r = check(&map_with_float_cap(), "server", SHA, DIGEST, &only_live);
        assert!(!r.complete);
        assert_eq!(r.missing, ["boot"]);
        assert!(!r.fields["plans.cap"].ok);
        assert!(r.fields["plans.cap"].missing.iter().any(|p| p.contains("boot generation")), "{:?}", r.fields["plans.cap"]);
        assert!(r.fields["plans.cap"].problems.is_empty(), "missing evidence is not a failed step: {:?}", r.fields["plans.cap"]);
        // the boot field proven in a live generation proves nothing about the boot back-end
        let mut wrong = full();
        wrong[1].generation = "live".into();
        assert!(!check(&map_with_float_cap(), "server", SHA, DIGEST, &wrong).fields["plans.cap"].ok);
        // a suite of another exe or side is set aside
        let mut other = full();
        other[0].exe_sha256 = "22".repeat(32);
        other[1].side = "client".into();
        let r2 = check(&map_with_float_cap(), "server", SHA, DIGEST, &other);
        assert!(!r2.complete && r2.problems.len() == 2, "{:?}", r2.problems);
        assert!(r2.fields.values().all(|f| !f.ok));
        // a field without a sample
        let mut thin = full();
        thin[0].samples.retain(|s| s.field != "gadgets.tier");
        let r3 = check(&map_with_float_cap(), "server", SHA, DIGEST, &thin);
        assert!(r3.complete);
        assert!(r3.fields["gadgets.tier"].missing.iter().any(|p| p.contains("no round-trip sample")));
        assert!(!r3.fields["gadgets.tier"].ok && r3.fields["gadgets.tier"].problems.is_empty());
    }

    #[test]
    fn each_failing_step_leaves_the_field_unproven() {
        type Edit = fn(&mut Sample);
        let cases: Vec<(&str, Edit, &str)> = vec![
            ("gadgets.size", |s| s.read_back = Some(json!(20)), "read back"),
            ("gadgets.size", |s| s.raw_after = Some(vec![json!(22)]), "raw"),
            ("gadgets.size", |s| s.raw_before = Some(vec![json!(19)]), "raw"),
            ("gadgets.size", |s| s.bytes_after = Some("cd".repeat(32)), "bytes"),
            ("gadgets.size", |s| s.reverted = Some(false), "revert"),
            ("gadgets.size", |s| s.error = Some("the write was refused".into()), "refused"),
            ("gadgets.size", |s| s.probe = Some(json!(20)), "proves nothing"),
            ("gadgets.size", |s| s.raw_after = None, "raw"),
            ("gadgets.tier", |s| s.raw_after = Some(vec![json!("Low")]), "raw"),
            ("gadgets.label", |s| s.probe = Some(json!(false)), "read-only"),
            ("gadgets.label", |s| s.raw_before = Some(vec![json!(0)]), "raw"),
            ("plans.parts", |s| s.bytes_before = None, "bytes"),
        ];
        for (field, f, word) in cases {
            let mut suites = full();
            edit(&mut suites, field, f);
            let r = check(&map_with_float_cap(), "server", SHA, DIGEST, &suites);
            let x = &r.fields[field];
            assert!(!x.ok, "{field} ({word}) should fail: {x:?}");
            assert!(x.problems.iter().any(|p| p.contains(word)), "{field}: {word:?} not in {:?}", x.problems);
            assert!(r.fields.iter().filter(|(q, _)| q.as_str() != field).all(|(_, o)| o.ok), "only {field} fails");
        }
    }

    #[test]
    fn unreadable_raw_members_do_not_hide_failed_steps() {
        for step in ["readBack", "reverted", "bytes", "became unreadable"] {
            let mut suites = full();
            edit(&mut suites, "gadgets.size", |s| {
                s.raw_before = Some(vec![Value::Null]);
                s.raw_after = Some(vec![Value::Null]);
                match step {
                    "readBack" => s.read_back = Some(json!(999)),
                    "reverted" => s.reverted = Some(false),
                    "bytes" => s.bytes_after = Some("different".into()),
                    _ => s.raw_before = Some(vec![json!(20)]),
                }
            });
            let f = &check(&map_with_float_cap(), "server", SHA, DIGEST, &suites).fields["gadgets.size"];
            assert!(!f.problems.is_empty(), "{step} is a disproof even with unreadable raw values: {f:?}");
        }
    }

    /// The lab could not read a member raw (a null in rawBefore/rawAfter of a compared row): missing evidence, so the
    /// field is unproven, not changed (a wrong value read raw stays a failed step).
    #[test]
    fn a_member_the_lab_could_not_read_raw_leaves_the_field_unproven() {
        let mut suites = full();
        edit(&mut suites, "gadgets.size", |s| s.raw_before = Some(vec![Value::Null]));
        let r = check(&map_with_float_cap(), "server", SHA, DIGEST, &suites);
        let f = &r.fields["gadgets.size"];
        assert!(!f.ok && f.problems.is_empty(), "{f:?}");
        assert!(f.missing.iter().any(|m| m.contains("no raw value")), "{f:?}");
        edit(&mut suites, "gadgets.size", |s| s.raw_before = Some(vec![json!(19)]));
        assert!(!check(&map_with_float_cap(), "server", SHA, DIGEST, &suites).fields["gadgets.size"].problems.is_empty());
    }

    /// A list or reference row is not compared value by value, so a write through a wrong conversion and a read back
    /// through the same one would pass: the game's members must at least have changed.
    #[test]
    fn a_schema_only_write_must_change_the_raw_members() {
        let mut suites = full();
        edit(&mut suites, "plans.parts", |s| s.raw_after = s.raw_before.clone());
        let r = check(&map_with_float_cap(), "server", SHA, DIGEST, &suites);
        assert!(!r.fields["plans.parts"].ok);
        assert!(r.fields["plans.parts"].problems.iter().any(|p| p.contains("did not change")), "{:?}", r.fields["plans.parts"]);
    }

    #[test]
    fn floats_compare_within_float_precision_and_formulas_go_to_formula_rs() {
        let mut suites = full();
        edit(&mut suites, "plans.cap", |s| s.raw_after = Some(vec![json!(2.25f32 as f64 + 1e-8)]));
        assert!(check(&map_with_float_cap(), "server", SHA, DIGEST, &suites).fields["plans.cap"].ok);
        edit(&mut suites, "plans.cap", |s| s.raw_after = Some(vec![json!(2.3)]));
        assert!(!check(&map_with_float_cap(), "server", SHA, DIGEST, &suites).fields["plans.cap"].ok);
        let owned = full();
        let mut why = Vec::new();
        let all = usable("server", SHA, DIGEST, &owned, &mut why);
        assert_eq!((all.len(), why.len()), (2, 0));
        assert_eq!(constants(&all)["gear.creep"], 0.15);
        let fs = formula_samples(&all, "gadgets.power");
        assert_eq!(fs, [formula::Sample { entry: "game:thing".into(), read: Some(30.0), probe: Some(44.0),
                                         raw_before: vec![1.525, 1.25, 4.0], raw_after: vec![2.225, 1.25, 4.0] }]);
    }

    #[test]
    fn impact_configs_require_whole_fractional_and_refusal_evidence() {
        let mut map = map_with_float_cap();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().conv = "impactConfig".into();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().backend = "live".into();
        let bytes = "ab".repeat(32);
        let mk = |extra: Value| {
            let mut s = json!({"field": "plans.cap", "entry": "game:cost", "read": 2, "rawBefore": [2],
                               "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
            s.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            s
        };
        let whole = mk(json!({"configKind": "sint32", "probe": 3, "readBack": 3, "rawAfter": [3]}));
        let float = mk(json!({"configKind": "float", "probe": 2.5, "readBack": 2.5, "rawAfter": [2.5]}));
        let refused = mk(json!({"configKind": "sint32", "probe": 2.5, "expectRefused": true, "refused": true,
                                "refusalReason": "not_exact: value cannot be represented exactly", "refusalCode": "not_exact", "readBack": 2, "rawAfter": [2]}));
        let run = |samples: Vec<Value>| {
            let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA,
                                     "generation": "live", "regmapDigest": DIGEST, "samples": samples}).to_string()).unwrap();
            check(&map, "server", SHA, DIGEST, &[suite]).fields.remove("plans.cap").unwrap()
        };
        assert!(!run(vec![whole.clone()]).ok, "a whole-only probe hides Sint32 rounding");
        assert!(run(vec![whole.clone(), float.clone(), refused.clone()]).ok);
        let mut rounded = refused.clone();
        rounded["refused"] = json!(false);
        rounded["readBack"] = json!(2);
        assert!(!run(vec![whole.clone(), float.clone(), rounded]).problems.is_empty(), "accepting a fraction is a disproof");
        let mut wrong_code = refused.clone();
        wrong_code["refusalCode"] = json!("unproven");
        assert!(!run(vec![whole.clone(), float.clone(), wrong_code]).ok);
        let mut unnamed = refused;
        unnamed["refusalReason"] = json!("");
        assert!(!run(vec![whole, float, unnamed]).ok, "refusals must name their reason");
    }

    /// Coordinator ruling (2026-11-23 ~1:20 PM): evidence is required only for the config kinds the build has; a kind with
    /// no entry is recorded "none on this build" and does not block the row.
    #[test]
    fn impact_configs_need_evidence_only_for_the_kinds_the_build_has() {
        let mut map = map_with_float_cap();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().conv = "impactConfig".into();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().backend = "live".into();
        let bytes = "ab".repeat(32);
        let mk = |extra: Value| {
            let mut s = json!({"field": "plans.cap", "entry": "game:cost", "read": 2, "rawBefore": [2],
                               "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
            s.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            s
        };
        let whole = mk(json!({"configKind": "sint32", "probe": 3, "readBack": 3, "rawAfter": [3]}));
        let float = mk(json!({"configKind": "float", "probe": 2.5, "readBack": 2.5, "rawAfter": [2.5]}));
        let refused = mk(json!({"configKind": "sint32", "probe": 2.5, "expectRefused": true, "refused": true,
                                "refusalReason": "not_exact: value cannot be represented exactly", "refusalCode": "not_exact", "readBack": 2, "rawAfter": [2]}));
        let run = |samples: Vec<Value>, kinds: Value| {
            // the values export holds as many entries as the lab counted (review3 S1: the counts must cover it)
            let n: u64 = kinds.as_object().unwrap().values().filter_map(Value::as_u64).sum();
            let names: Vec<String> = (0..n).map(|i| format!("game:e{i}")).collect();
            let values = cap_holders(&names.iter().map(String::as_str).collect::<Vec<_>>());
            let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                     "regmapDigest": DIGEST, "kinds": {"plans.cap": kinds}, "samples": samples}).to_string()).unwrap();
            super::check(&map, "server", SHA, DIGEST, &[suite], Some(&values)).fields.remove("plans.cap").unwrap()
        };
        // a build with Sint32 configs only (f0d824be): the float kind is recorded, not required
        let f = run(vec![whole.clone(), refused.clone()], json!({"sint32": 141, "float": 0, "unknown": 0}));
        assert!(f.ok, "{f:?}");
        assert_eq!(f.kinds["float"], NONE_ON_THIS_BUILD);
        assert!(f.kinds["sint32"].starts_with("proven"), "{f:?}");
        // the build has float configs too: their fractional round trip is required
        let f = run(vec![whole.clone(), refused.clone()], json!({"sint32": 141, "float": 3, "unknown": 0}));
        assert!(!f.ok && f.problems.is_empty() && f.missing.contains(&MISSING_FLOAT.to_string()), "{f:?}");
        // a float-only build needs no Sint32 evidence
        let f = run(vec![float.clone()], json!({"sint32": 0, "float": 4}));
        assert!(f.ok && f.kinds["sint32"] == NONE_ON_THIS_BUILD, "{f:?}");
        // Sint32 configs present: the whole round trip alone does not prove the row (the refusal is required)
        let f = run(vec![whole.clone()], json!({"sint32": 2, "float": 0}));
        assert!(!f.ok && f.missing.contains(&MISSING_SINT32.to_string()), "{f:?}");
        // entries whose config kind the lab could not read: never assumed absent
        let f = run(vec![whole.clone(), refused.clone()], json!({"sint32": 141, "float": 0, "unknown": 3}));
        assert!(!f.ok && f.missing.iter().any(|m| m.starts_with(MISSING_UNKNOWN)), "{f:?}");
        // no entry holds the config: nothing proves it
        let f = run(vec![], json!({"sint32": 0, "float": 0}));
        assert!(!f.ok && f.missing.contains(&MISSING_NONE.to_string()), "{f:?}");
        // a suite without counts: every kind is required, as before
        let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                  "regmapDigest": DIGEST, "samples": [whole, refused]}).to_string()).unwrap();
        let f = check(&map, "server", SHA, DIGEST, &[suite]).fields.remove("plans.cap").unwrap();
        assert!(!f.ok && f.missing.contains(&MISSING_KINDS.to_string()), "{f:?}");
    }

    /// dev.32 round 2 (buffs.tick.interval): a time config (TimeImpactConfig) is a kind of its own: its raw value is the game's
    /// nanoseconds against the Kiln seconds, and one round trip of it proves the kind (a time has no fraction to refuse); a
    /// build without time configs records nothing for the kind
    #[test]
    fn a_time_config_is_a_kind_proven_by_a_time_round_trip() {
        let mut map = map_with_float_cap();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().conv = "impactConfig".into();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().backend = "live".into();
        let bytes = "ab".repeat(32);
        let mk = |extra: Value| {
            let mut s = json!({"field": "plans.cap", "entry": "game:wait", "read": 0.9, "rawBefore": [900000000],
                               "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
            s.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            s
        };
        let time = mk(json!({"configKind": "time", "probe": 0.5, "readBack": 0.5, "rawAfter": [500000000]}));
        let run = |samples: Vec<Value>, kinds: Value| {
            let n: u64 = kinds.as_object().unwrap().values().filter_map(Value::as_u64).sum();
            let names: Vec<String> = (0..n).map(|i| format!("game:e{i}")).collect();
            let values = cap_holders(&names.iter().map(String::as_str).collect::<Vec<_>>());
            let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                     "regmapDigest": DIGEST, "kinds": {"plans.cap": kinds}, "samples": samples}).to_string()).unwrap();
            super::check(&map, "server", SHA, DIGEST, &[suite], Some(&values)).fields.remove("plans.cap").unwrap()
        };
        let f = run(vec![time.clone()], json!({"sint32": 0, "float": 0, "time": 16, "unknown": 0}));
        assert!(f.ok, "{f:?}");
        assert!(f.kinds["time"].starts_with("proven (16 entries"), "{f:?}");
        // the raw nanoseconds must give the Kiln seconds
        let mut off = time.clone();
        off["rawAfter"] = json!([600000000]);
        let f = run(vec![off], json!({"time": 16}));
        assert!(!f.problems.is_empty(), "{f:?}");
        // time configs present but no time round trip: not proven
        let f = run(vec![], json!({"time": 4}));
        assert!(!f.ok && f.missing.contains(&MISSING_TIME.to_string()), "{f:?}");
        // a build of Sint32 and float configs only records no time kind (the records of items' and perks' rows keep their shape)
        let whole = mk(json!({"configKind": "sint32", "read": 2, "rawBefore": [2], "probe": 3, "readBack": 3, "rawAfter": [3]}));
        let refused = mk(json!({"configKind": "sint32", "read": 2, "rawBefore": [2], "probe": 2.5, "expectRefused": true, "refused": true,
                                "refusalReason": "not_exact: value cannot be represented exactly", "refusalCode": "not_exact", "readBack": 2, "rawAfter": [2]}));
        let f = run(vec![whole, refused], json!({"sint32": 3, "float": 0, "unknown": 0}));
        assert!(f.ok && !f.kinds.contains_key("time") && !f.kinds.contains_key("enum"), "{f:?}");
    }

    /// debuff-perkhits (32.37, items.debuff): a buff config (BuffImpactConfig) is a kind of its own: its raw value is the reference's
    /// GUID text, which must hash (FNV-1a of the 16 bytes as the game stores them) to the id of the game buff the Kiln value names;
    /// one round trip proves the kind; a build without buff configs records nothing for it
    #[test]
    fn a_buff_config_is_proven_by_a_reference_round_trip() {
        // the game's Poisoned (0x5f425faf) and Burning (0x25e2886a), as Kiln writes their references (registry/buff_ref.h)
        const POISONED: &str = "6059524b-6e67-7c75-838a-91981b8f20f4";
        const BURNING: &str = "6059524b-6e67-7c75-838a-91986977b728";
        assert_eq!(buff_id_of_reference(POISONED), Some(0x5f425faf));
        assert_eq!(buff_id_of_reference(BURNING), Some(0x25e2886a));
        assert_eq!(buff_id_of_reference("not a guid"), None);
        let mut map = map_with_float_cap();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().conv = "impactConfig".into();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().backend = "live".into();
        let bytes = "ab".repeat(32);
        let trip = json!({"field": "plans.cap", "entry": "game:gem", "configKind": "buff", "read": "game:buff_5f425faf", "rawBefore": [POISONED],
                          "probe": "game:buff_25e2886a", "readBack": "game:buff_25e2886a", "rawAfter": [BURNING],
                          "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
        let run = |samples: Vec<Value>, kinds: Value| {
            let n: u64 = kinds.as_object().unwrap().values().filter_map(Value::as_u64).sum();
            let names: Vec<String> = (0..n).map(|i| format!("game:e{i}")).collect();
            let values = cap_holders(&names.iter().map(String::as_str).collect::<Vec<_>>());
            let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                     "regmapDigest": DIGEST, "kinds": {"plans.cap": kinds}, "samples": samples}).to_string()).unwrap();
            super::check(&map, "server", SHA, DIGEST, &[suite], Some(&values)).fields.remove("plans.cap").unwrap()
        };
        let f = run(vec![trip.clone()], json!({"sint32": 0, "float": 0, "buff": 8, "unknown": 0}));
        assert!(f.ok, "{f:?}");
        assert!(f.kinds["buff"].starts_with("proven (8 entries"), "{f:?}");
        // a reference that names another buff than the one written: a wrong value
        let mut off = trip.clone();
        off["rawAfter"] = json!([POISONED]);
        assert!(!run(vec![off], json!({"buff": 8})).problems.is_empty());
        // buff configs on the build but no round trip of one: not proven
        let f = run(vec![], json!({"buff": 8}));
        assert!(!f.ok && f.missing.contains(&MISSING_BUFF.to_string()), "{f:?}");
        // a build without buff configs records no buff kind
        let f = run(vec![trip], json!({"sint32": 0, "float": 0, "buff": 0, "time": 1}));
        assert!(!f.kinds.contains_key("buff"), "{f:?}");
    }

    /// dev.32 round 2 (impacts.pushBack): an enum config is a kind of its own: its raw value is the game's name the row's values
    /// map the Kiln name to; one round trip proves it
    #[test]
    fn an_enum_config_is_a_kind_proven_by_a_round_trip() {
        let mut map = map_with_float_cap();
        let cap = map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap();
        cap.conv = "impactConfig".into();
        cap.backend = "live".into();
        cap.values = [("small".to_string(), "Small".to_string()), ("big".to_string(), "Big".to_string())].into();
        let bytes = "ab".repeat(32);
        let run = |samples: Vec<Value>, kinds: Value| {
            let n: u64 = kinds.as_object().unwrap().values().filter_map(Value::as_u64).sum();
            let names: Vec<String> = (0..n).map(|i| format!("game:e{i}")).collect();
            let values = cap_holders(&names.iter().map(String::as_str).collect::<Vec<_>>());
            let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                     "regmapDigest": DIGEST, "kinds": {"plans.cap": kinds}, "samples": samples}).to_string()).unwrap();
            super::check(&map, "server", SHA, DIGEST, &[suite], Some(&values)).fields.remove("plans.cap").unwrap()
        };
        let named = json!({"field": "plans.cap", "entry": "game:blast", "configKind": "enum", "read": "small", "rawBefore": ["Small"],
                           "probe": "big", "readBack": "big", "rawAfter": ["Big"], "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
        let f = run(vec![named.clone()], json!({"enum": 5}));
        assert!(f.ok && f.kinds["enum"].starts_with("proven (5 entries"), "{f:?}");
        let mut wrong = named;
        wrong["rawAfter"] = json!(["Small"]);
        assert!(!run(vec![wrong], json!({"enum": 5})).problems.is_empty());
        let f = run(vec![], json!({"enum": 5}));
        assert!(!f.ok && f.missing.contains(&MISSING_ENUM.to_string()), "{f:?}");
    }

    /// dev.32 R2d (buffs.configs): a raw map row is proven per key kind: each writable kind the build has by its own round trip of
    /// one key (sint32 and uint32 with a named fractional refusal too; float fractional; time, enum and bool one each), the lab's
    /// key counts agreeing with the values export's; read-only kinds are recorded, never required; a sample names its key; an
    /// enum key's raw value is the game's name itself; a missing kind leaves the row unproven
    #[test]
    fn a_raw_map_is_proven_per_key_kind() {
        let mut map = map_with_float_cap();
        let cap = map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap();
        cap.conv = "configMap".into();
        cap.backend = "live".into();
        let bytes = "ab".repeat(32);
        let mk = |key: &str, kind: &str, extra: Value| {
            let mut s = json!({"field": "plans.cap", "entry": "game:burn", "key": key, "configKind": kind, "reverted": true,
                               "bytesBefore": bytes, "bytesAfter": bytes});
            s.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            s
        };
        let whole = |kind: &str| mk("0x33333333", kind, json!({"read": 7, "rawBefore": [7], "probe": 8, "readBack": 8, "rawAfter": [8]}));
        let refusal = |kind: &str| mk("0x33333333", kind, json!({"read": 7, "rawBefore": [7], "probe": 7.5, "expectRefused": true, "refused": true,
                                                                  "refusalReason": "not_exact: a whole number on this build", "refusalCode": "not_exact",
                                                                  "readBack": 7, "rawAfter": [7]}));
        let float = mk("0xc24ecbbb", "float", json!({"read": 0.5, "rawBefore": [0.5], "probe": 0.75, "readBack": 0.75, "rawAfter": [0.75]}));
        let time = mk("0x765574f2", "time", json!({"read": 0.9, "rawBefore": [900000000], "probe": 1.15, "readBack": 1.15, "rawAfter": [1150000000]}));
        let en = mk("0xe5254945", "enum", json!({"read": "Small", "rawBefore": ["Small"], "probe": "Big", "readBack": "Big", "rawAfter": ["Big"]}));
        // the values export: entry -> configs {key: {kind, value}}, as the model reads it
        let export = |cells: &[(&str, &str)]| {
            let configs: serde_json::Map<String, Value> =
                cells.iter().enumerate().map(|(i, (_, k))| (format!("0x{i:08x}"), json!({"kind": k, "value": 1}))).collect();
            super::super::values::tests::export(SHA, "1", "none", json!({"plans": {"game:burn": {"cap": configs}, "game:other": {"x": 1}}}))
        };
        let run = |samples: Vec<Value>, kinds: Value, cells: &[(&str, &str)]| {
            let values = export(cells);
            let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                     "regmapDigest": DIGEST, "kinds": {"plans.cap": kinds}, "samples": samples}).to_string()).unwrap();
            super::check(&map, "server", SHA, DIGEST, &[suite], Some(&values)).fields.remove("plans.cap").unwrap()
        };
        let cells = [("a", "sint32"), ("b", "sint32"), ("c", "uint32"), ("d", "float"), ("e", "time"), ("f", "enum"), ("g", "reference")];
        let counts = json!({"sint32": 2, "uint32": 1, "float": 1, "time": 1, "enum": 1, "reference": 1, "bool": 0, "unknown": 0, "notInWorld": 0});
        let all = vec![whole("sint32"), refusal("sint32"), whole("uint32"), refusal("uint32"), float.clone(), time.clone(), en.clone()];
        let f = run(all.clone(), counts.clone(), &cells);
        assert!(f.ok, "{f:?}");
        assert!(f.kinds["sint32"].starts_with("proven (2 keys") && f.kinds["bool"] == NONE_ON_THIS_BUILD && f.kinds["reference"].starts_with("read only (1 keys"),
                "{f:?}");
        // a kind the build has without its evidence: unproven, named
        let f = run(all.iter().filter(|x| x["configKind"] != "uint32").cloned().collect(), counts.clone(), &cells);
        assert!(!f.ok && f.problems.is_empty() && f.missing.iter().any(|m| m.contains("uint32 keys")), "{f:?}");
        let f = run(all.iter().filter(|x| !x["expectRefused"].as_bool().unwrap_or(false) || x["configKind"] != "sint32").cloned().collect(), counts.clone(), &cells);
        assert!(!f.ok && f.missing.iter().any(|m| m.contains("sint32 keys") && m.contains("refusal")), "{f:?}");
        // the lab's counts must agree with the export's keys
        let f = run(all.clone(), json!({"sint32": 1, "uint32": 1, "float": 1, "time": 1, "enum": 1, "reference": 1}), &cells);
        assert!(!f.ok && f.missing.iter().any(|m| m.starts_with(MISSING_MAP_UNKNOWN)), "{f:?}");
        let f = run(all.clone(), json!({"sint32": 2, "uint32": 1, "float": 1, "time": 1, "enum": 1, "reference": 1, "unknown": 2}), &cells);
        assert!(!f.ok && f.missing.iter().any(|m| m.starts_with(MISSING_MAP_UNKNOWN) && m.contains("2 keys")), "{f:?}");
        // an enum key's raw value is the game's name the Kiln value is; another raw name is a disagreement
        let mut wrong = en.clone();
        wrong["rawAfter"] = json!(["Small"]);
        let mut with_wrong = all.clone();
        with_wrong.retain(|x| x["configKind"] != "enum");
        with_wrong.push(wrong);
        assert!(!run(with_wrong, counts.clone(), &cells).problems.is_empty());
        // a sample without its key, or of a kind the map does not write, is a problem
        let mut keyless = float.clone();
        keyless.as_object_mut().unwrap().remove("key");
        let f = run(vec![keyless], counts.clone(), &cells);
        assert!(f.problems.iter().any(|p| p.contains("names its key")), "{f:?}");
        assert!(run(vec![mk("0x5adb2644", "reference", json!({"read": "x", "rawBefore": ["x"], "probe": "y", "readBack": "y", "rawAfter": ["y"]}))],
                    counts.clone(), &cells).problems.iter().any(|p| p.contains("names its key")));
        // no counts at all: unproven
        let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                  "regmapDigest": DIGEST, "samples": all}).to_string()).unwrap();
        let f = check(&map, "server", SHA, DIGEST, &[suite]).fields.remove("plans.cap").unwrap();
        assert!(!f.ok && f.missing.contains(&MISSING_MAP_KINDS.to_string()), "{f:?}");
    }

    /// dev.32 J1c (items.gem.*): a scaled config (a gem's ScaledSint32 damage, its ScaledTime debuff duration, a ScaledFloat
    /// chance) keeps its value at another place than a plain one, so it is a kind of its own: a scaled whole-number config needs
    /// its own whole round trip and named fractional refusal (a plain Sint32's never stands for it, nor the other way), a scaled
    /// time its own time round trip (raw nanoseconds), a scaled float its own fractional round trip. A build without scaled
    /// configs records no scaled kind (the records of items' costs keep their shape)
    #[test]
    fn scaled_configs_are_kinds_of_their_own() {
        let mut map = map_with_float_cap();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().conv = "impactConfig".into();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().backend = "live".into();
        let bytes = "ab".repeat(32);
        let mk = |extra: Value| {
            let mut s = json!({"field": "plans.cap", "entry": "game:gem", "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
            s.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            s
        };
        let whole = |kind: &str| mk(json!({"configKind": kind, "read": 8, "rawBefore": [8], "probe": 9, "readBack": 9, "rawAfter": [9]}));
        let refused = |kind: &str| mk(json!({"configKind": kind, "read": 8, "rawBefore": [8], "probe": 8.5, "expectRefused": true, "refused": true,
                                             "refusalReason": "not_exact: value cannot be represented exactly", "refusalCode": "not_exact",
                                             "readBack": 8, "rawAfter": [8]}));
        let time = |kind: &str, after_ns: i64| mk(json!({"configKind": kind, "read": 6.0, "rawBefore": [6000000000i64], "probe": 4.5,
                                                         "readBack": 4.5, "rawAfter": [after_ns]}));
        let fraction = |kind: &str| mk(json!({"configKind": kind, "read": 0.3, "rawBefore": [0.3], "probe": 0.375, "readBack": 0.375,
                                              "rawAfter": [0.375]}));
        let run = |samples: Vec<Value>, kinds: Value| {
            let n: u64 = kinds.as_object().unwrap().values().filter_map(Value::as_u64).sum();
            let names: Vec<String> = (0..n).map(|i| format!("game:e{i}")).collect();
            let values = cap_holders(&names.iter().map(String::as_str).collect::<Vec<_>>());
            let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                     "regmapDigest": DIGEST, "kinds": {"plans.cap": kinds}, "samples": samples}).to_string()).unwrap();
            super::check(&map, "server", SHA, DIGEST, &[suite], Some(&values)).fields.remove("plans.cap").unwrap()
        };
        // every kind with its own evidence: proven, each named in the record
        let all = json!({"sint32": 2, "float": 0, "scaledSint32": 16, "scaledTime": 6, "scaledFloat": 9, "unknown": 0});
        let f = run(vec![whole("sint32"), refused("sint32"), whole("scaledSint32"), refused("scaledSint32"), time("scaledTime", 4500000000),
                         fraction("scaledFloat")], all.clone());
        assert!(f.ok, "{f:?}");
        assert!(f.kinds["scaledSint32"].starts_with("proven (16 entries") && f.kinds["scaledTime"].starts_with("proven (6 entries")
                && f.kinds["scaledFloat"].starts_with("proven (9 entries"), "{f:?}");
        // a plain Sint32's evidence does not prove the scaled kind, nor the other way
        let f = run(vec![whole("sint32"), refused("sint32"), time("scaledTime", 4500000000), fraction("scaledFloat")], all.clone());
        assert!(!f.ok && f.missing.contains(&MISSING_SCALED_SINT32.to_string()) && f.kinds["scaledSint32"].starts_with("not proven"), "{f:?}");
        let f = run(vec![whole("scaledSint32"), refused("scaledSint32"), time("scaledTime", 4500000000), fraction("scaledFloat")], all.clone());
        assert!(!f.ok && f.missing.contains(&MISSING_SINT32.to_string()), "{f:?}");
        // a scaled whole-number kind needs its fractional refusal too
        let f = run(vec![whole("sint32"), refused("sint32"), whole("scaledSint32"), time("scaledTime", 4500000000), fraction("scaledFloat")],
                    all.clone());
        assert!(!f.ok && f.missing.contains(&MISSING_SCALED_SINT32.to_string()), "{f:?}");
        // a scaled time's raw value is the game's nanoseconds: another time is a problem, a missing trip a gap
        let f = run(vec![whole("sint32"), refused("sint32"), whole("scaledSint32"), refused("scaledSint32"), time("scaledTime", 6000000000),
                         fraction("scaledFloat")], all.clone());
        assert!(!f.problems.is_empty(), "{f:?}");
        let f = run(vec![whole("sint32"), refused("sint32"), whole("scaledSint32"), refused("scaledSint32"), fraction("scaledFloat")], all.clone());
        assert!(!f.ok && f.missing.contains(&MISSING_SCALED_TIME.to_string()), "{f:?}");
        // a scaled float needs a fractional round trip of its own (a whole probe proves nothing of it)
        let f = run(vec![whole("sint32"), refused("sint32"), whole("scaledSint32"), refused("scaledSint32"), time("scaledTime", 4500000000),
                         whole("scaledFloat")], all);
        assert!(!f.ok && f.missing.contains(&MISSING_SCALED_FLOAT.to_string()), "{f:?}");
        // a build of plain configs only: no scaled kind in the record
        let f = run(vec![whole("sint32"), refused("sint32")], json!({"sint32": 3, "float": 0, "unknown": 0}));
        assert!(f.ok && f.kinds.keys().all(|k| k == "sint32" || k == "float"), "{f:?}");
        // the whole-number kinds of unsigned storage (a gem's ScaledUint32 level, a resistance's Uint32) are kinds too; TM2 (the
        // config-kind design: J1c's table plus R3c's negative refusal, owner 11-27): each also needs a negative probe refused for
        // its storage (not_fit), never wrapped
        let negative = |kind: &str| mk(json!({"configKind": kind, "read": 8, "rawBefore": [8], "probe": -1, "expectRefused": true, "refused": true,
                                              "refusalReason": "plans.cap: -1 does not fit the game's storage of this field", "refusalCode": "not_fit",
                                              "readBack": 8, "rawAfter": [8]}));
        let f = run(vec![whole("uint32"), refused("uint32"), negative("uint32"), whole("scaledUint32"), refused("scaledUint32"), negative("scaledUint32")],
                    json!({"uint32": 2, "scaledUint32": 5}));
        assert!(f.ok && f.kinds["uint32"].starts_with("proven") && f.kinds["scaledUint32"].starts_with("proven"), "{f:?}");
        assert!(CONFIG_KINDS.contains(&"scaledSint32") && CONFIG_KINDS.contains(&"scaledTime") && CONFIG_KINDS.contains(&"scaledFloat"));
    }

    /// TM2's config-kind design (review of J1c, review of R3c, owner 11-27): an unsigned whole-number config (Uint32, ScaledUint32)
    /// is proven only with a whole round trip, a fraction refused not_exact AND a negative number refused for its storage
    /// (not_fit, never wrapped to 4294967295): without the negative refusal a binder that wraps would pass. Where the field's
    /// schema range already refuses a negative number (refusalCode not_in_range: nothing negative reaches the binder) that refusal
    /// stands for it. A negative probe proves nothing of a signed kind, and a wrapped negative written is a disproof.
    #[test]
    fn unsigned_config_kinds_need_a_negative_refusal_too() {
        let mut map = map_with_float_cap();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().conv = "impactConfig".into();
        map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().backend = "live".into();
        let bytes = "ab".repeat(32);
        let mk = |extra: Value| {
            let mut s = json!({"field": "plans.cap", "entry": "game:e", "read": 0, "rawBefore": [0], "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
            s.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            s
        };
        let whole = |k: &str| mk(json!({"configKind": k, "probe": 1, "readBack": 1, "rawAfter": [1]}));
        let fraction = |k: &str| mk(json!({"configKind": k, "probe": 0.5, "expectRefused": true, "refused": true, "refusalCode": "not_exact",
                                           "refusalReason": "not_exact: plans.cap is a whole number on this build", "readBack": 0, "rawAfter": [0]}));
        let negative = |k: &str| mk(json!({"configKind": k, "probe": -1, "expectRefused": true, "refused": true, "refusalCode": "not_fit",
                                           "refusalReason": "plans.cap: -1 does not fit the game's storage of this field", "readBack": 0, "rawAfter": [0]}));
        let run = |samples: Vec<Value>, kinds: Value| {
            let n: u64 = kinds.as_object().unwrap().values().filter_map(Value::as_u64).sum();
            let names: Vec<String> = (0..n).map(|i| format!("game:e{i}")).collect();
            let values = cap_holders(&names.iter().map(String::as_str).collect::<Vec<_>>());
            let suite = parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                     "regmapDigest": DIGEST, "kinds": {"plans.cap": kinds}, "samples": samples}).to_string()).unwrap();
            super::check(&map, "server", SHA, DIGEST, &[suite], Some(&values)).fields.remove("plans.cap").unwrap()
        };
        for k in ["uint32", "scaledUint32"] {
            let kinds = json!({"sint32": 0, "float": 0, k: 1});
            let f = run(vec![whole(k), fraction(k), negative(k)], kinds.clone());
            assert!(f.ok && f.kinds[k].starts_with("proven (1 entries"), "{k}: {f:?}");
            // without the negative refusal a wrap would go unseen: not proven
            let f = run(vec![whole(k), fraction(k)], kinds.clone());
            assert!(!f.ok && f.problems.is_empty() && f.kinds[k].starts_with("not proven"), "{k} without its negative refusal: {f:?}");
            // the schema's own range refusing the negative stands for it (no negative reaches the binder)
            let mut ranged = negative(k);
            ranged["refusalCode"] = json!("not_in_range");
            ranged["refusalReason"] = json!("plans.cap: -1 is outside the field's range");
            let f = run(vec![whole(k), fraction(k), ranged], kinds.clone());
            assert!(f.ok, "{k}: a range refusal of the negative: {f:?}");
            // a negative probe written and wrapped is a disproof
            let mut wrapped = negative(k);
            wrapped["refused"] = json!(false);
            wrapped["refusalCode"] = json!("");
            wrapped["readBack"] = json!(4294967295u64);
            wrapped["rawAfter"] = json!([4294967295u64]);
            assert!(!run(vec![whole(k), fraction(k), wrapped], kinds.clone()).problems.is_empty(), "{k}: a wrapped negative is a disproof");
            // refused, but not for its storage or range: no evidence of the rule
            let mut other = negative(k);
            other["refusalCode"] = json!("not_exact");
            assert!(!run(vec![whole(k), fraction(k), other], kinds).problems.is_empty(), "{k}: a negative refused for another reason");
        }
        // a negative probe is no refusal evidence for a signed kind
        let f = run(vec![whole("sint32"), fraction("sint32"), negative("sint32")], json!({"sint32": 1, "float": 0}));
        assert!(!f.problems.is_empty(), "{f:?}");
        // the record's gap names the negative refusal
        assert!(MISSING_UINT32.contains("negative") && MISSING_SCALED_UINT32.contains("negative"));
    }

    /// review3 S1 (coordinator ruling): the counts never decide "none on this build" over a count with gaps. Every entry the
    /// values export holds the config for is classified: counted in a kind, or named by the producer as not in the lab's
    /// world (no live edit reaches it: recorded with its count, never blocking); any other difference is unknown and blocks.
    #[test]
    fn every_entry_that_holds_an_impact_config_is_classified() {
        let mut map = map_with_float_cap();
        let cap = map.get_mut("plans").unwrap().rows.get_mut("cap").unwrap();
        cap.conv = "impactConfig".into();
        cap.backend = "live".into();
        let bytes = "ab".repeat(32);
        let mk = |extra: Value| {
            let mut s = json!({"field": "plans.cap", "entry": "game:h0", "read": 2, "rawBefore": [2],
                               "reverted": true, "bytesBefore": bytes, "bytesAfter": bytes});
            s.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
            s
        };
        let samples = vec![mk(json!({"configKind": "sint32", "probe": 3, "readBack": 3, "rawAfter": [3]})),
                           mk(json!({"configKind": "sint32", "probe": 2.5, "expectRefused": true, "refused": true, "refusalCode": "not_exact",
                                     "refusalReason": "not_exact: plans.cap is a whole number on this build", "readBack": 2, "rawAfter": [2]}))];
        // five entries hold the config; h3 and h4 are in the build's id table but not in the lab's world
        let values = cap_holders(&["game:h0", "game:h1", "game:h2", "game:h3", "game:h4"]);
        let run = |map: &RegMap, generation: &str, kinds: Value, not_in_world: Option<Value>, values: Option<&super::super::values::Export>| {
            let mut doc = json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": generation,
                                 "regmapDigest": DIGEST, "kinds": {"plans.cap": kinds}, "samples": samples.clone()});
            if let Some(n) = not_in_world {
                doc["notInWorld"] = json!({"plans.cap": n});
            }
            super::check(map, "server", SHA, DIGEST, &[parse(&doc.to_string()).unwrap()], values).fields.remove("plans.cap").unwrap()
        };
        let unknown = |f: &FieldResult| !f.ok && f.problems.is_empty() && f.missing.iter().any(|m| m.starts_with(MISSING_UNKNOWN));
        // 3 counted in the world + 2 not in it (the producer names 3 entries outside the world; one holds no config): ok
        let f = run(&map, "live", json!({"sint32": 3, "float": 0, "unknown": 0, "notInWorld": 3}),
                    Some(json!(["game:h3", "game:h4", "game:capless"])), Some(&values));
        assert!(f.ok, "{f:?}");
        assert_eq!(f.kinds["float"], NONE_ON_THIS_BUILD);
        assert!(f.kinds["notInWorld"].starts_with("2 entries"), "recorded with their count: {f:?}");
        // the old producer (no notInWorld): the 2 entries it skipped are unaccounted for, so unknown
        let f = run(&map, "live", json!({"sint32": 3, "float": 0, "unknown": 0}), None, Some(&values));
        assert!(unknown(&f), "{f:?}");
        assert!(f.kinds["unknown"].starts_with("2 entries"), "{f:?}");
        // a count over the values export is no proof either
        let f = run(&map, "live", json!({"sint32": 4, "float": 0, "unknown": 0, "notInWorld": 2}), Some(json!(["game:h3", "game:h4"])), Some(&values));
        assert!(unknown(&f), "{f:?}");
        // a notInWorld count that is not the entries it names
        let f = run(&map, "live", json!({"sint32": 3, "float": 0, "unknown": 0, "notInWorld": 5}), Some(json!(["game:h3", "game:h4"])), Some(&values));
        assert!(unknown(&f), "{f:?}");
        // the "none on this build" of a kind: only over a complete count (the float holders the lab skipped stay unknown)
        let f = run(&map, "live", json!({"sint32": 1, "float": 0, "unknown": 0, "notInWorld": 2}), Some(json!(["game:h3", "game:h4"])), Some(&values));
        assert!(unknown(&f), "{f:?}");
        // no values export to compare with
        let f = run(&map, "live", json!({"sint32": 3, "float": 0, "unknown": 0, "notInWorld": 2}), Some(json!(["game:h3", "game:h4"])), None);
        assert!(unknown(&f), "{f:?}");
        // a boot edit reaches entries outside the world: there they are not proven
        let mut boot = map.clone();
        boot.get_mut("plans").unwrap().rows.get_mut("cap").unwrap().backend = "boot".into();
        let f = run(&boot, "boot", json!({"sint32": 3, "float": 0, "unknown": 0, "notInWorld": 2}), Some(json!(["game:h3", "game:h4"])), Some(&values));
        assert!(unknown(&f), "{f:?}");
        // review3 S2: a kind kilnctl does not know is never proven (the counts alone match the export here; dev.32 J1c made uint32
        // a kind kilnctl knows, so the unknown one here is a three-float config)
        let f = run(&map, "live", json!({"sint32": 3, "float": 0, "unknown": 0, "notInWorld": 2, "float3": 1}),
                    Some(json!(["game:h3", "game:h4"])), Some(&values));
        assert!(unknown(&f) && f.missing.iter().any(|m| m.contains("float3")), "{f:?}");
        assert!(f.kinds["float3"].starts_with("not proven"), "{f:?}");
        // a known name with no entry is no problem
        let f = run(&map, "live", json!({"sint32": 3, "float": 0, "unknown": 0, "notInWorld": 2, "uint32": 0}),
                    Some(json!(["game:h3", "game:h4"])), Some(&values));
        assert!(f.ok, "{f:?}");
    }

    // dev.32 TAME review: a flag row (creatures.tameable) is one bit of a bitmask, read-only: the lab's read is compared
    // with the bit in the raw bitmask
    #[test]
    fn a_flag_row_compares_its_one_bit_raw() {
        let rows = r#"{"regmap": 1, "registry": "kit",
            "entries": {"kind": "resource", "resourceType": "demo::Kit"},
            "rows": {"tame": {"paths": ["mask"], "conv": "flag", "read": "now", "backend": "none", "values": {"tame": "Tameable"}}}}"#;
        let mut map = RegMap::new();
        map.insert("kit".into(), crate::regproof::regmap::parse(rows, "kit").unwrap());
        let mk = |samples: Value| parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                                "regmapDigest": DIGEST, "samples": samples}).to_string()).unwrap();
        let ok = mk(json!([
            {"field": "kit.tame", "entry": "game:dog", "read": true, "rawBefore": [["Roaming", "Tameable"]]},
            {"field": "kit.tame", "entry": "game:deer", "read": false, "rawBefore": [["Roaming"]]}]));
        let r = check(&map, "server", SHA, DIGEST, &[ok]);
        assert!(r.fields["kit.tame"].ok, "{:?}", r.fields["kit.tame"]);
        let bad = mk(json!([{"field": "kit.tame", "entry": "game:deer", "read": true, "rawBefore": [["Roaming"]]}]));
        let r2 = check(&map, "server", SHA, DIGEST, &[bad]);
        assert!(!r2.fields["kit.tame"].ok, "a read true over a bitmask without the bit must fail: {:?}", r2.fields["kit.tame"]);
    }

    // dev.32 R3c (storage.craftingStock, water): a hasComponent row's raw value is whether the template holds the component,
    // compared with the Kiln bool (a read of true over a template without it is a disproof, never a pass)
    #[test]
    fn a_has_component_row_compares_whether_the_template_holds_it() {
        let rows = r#"{"regmap": 1, "registry": "box",
            "entries": {"kind": "resource", "resourceType": "keen::ecs::TemplateResource"},
            "rows": {"stock": {"paths": ["Stock"], "conv": "hasComponent", "read": "restart", "backend": "boot"},
                     "water": {"paths": ["Water"], "conv": "hasComponent", "read": "restart", "backend": "none"}}}"#;
        let mut map = RegMap::new();
        map.insert("box".into(), crate::regproof::regmap::parse(rows, "box").unwrap());
        let b = "ab".repeat(32);
        let mk = |stock_after: bool, water: bool| parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "boot",
            "regmapDigest": DIGEST, "samples": [
                {"field": "box.stock", "entry": "game:chest", "read": false, "probe": true, "readBack": true, "rawBefore": [false],
                 "rawAfter": [stock_after], "reverted": true, "bytesBefore": b, "bytesAfter": b},
                {"field": "box.water", "entry": "game:well", "read": true, "rawBefore": [water]}]}).to_string()).unwrap();
        let r = check(&map, "server", SHA, DIGEST, &[mk(true, true)]);
        assert!(r.fields["box.stock"].ok, "{:?}", r.fields["box.stock"]);
        assert!(r.fields["box.water"].ok, "{:?}", r.fields["box.water"]);
        let r2 = check(&map, "server", SHA, DIGEST, &[mk(false, false)]);
        assert!(!r2.fields["box.stock"].ok, "a write the template does not show must fail: {:?}", r2.fields["box.stock"]);
        assert!(!r2.fields["box.water"].ok, "a read of true over a template without it must fail: {:?}", r2.fields["box.water"]);
    }

    // G11b (items.toolWear): a Kiln-valued row names no game member; its one raw value is what the Kiln service applies (the
    // producer reads kiln.toolwear status: the cost in effect, -1 for the game's own debit, which is the Kiln value 1)
    #[test]
    fn a_kiln_valued_row_compares_the_services_own_reading() {
        let rows = r#"{"regmap": 1, "registry": "items", "entries": {"kind": "resource", "resourceType": "demo::Item"},
            "rows": {"toolWear": {"conv": "toolWear", "read": "now", "backend": "live"}}}"#;
        let mut map = RegMap::new();
        map.insert("items".into(), crate::regproof::regmap::parse(rows, "items").unwrap());
        assert!(map["items"].rows["toolWear"].has_mapping(), "a Kiln-valued row has a mapping without paths");
        assert_eq!(raw_kind("toolWear"), Raw::Kiln);
        let b = "cd".repeat(32);
        let mk = |after: i64| parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live", "regmapDigest": DIGEST,
            "samples": [{"field": "items.toolWear", "entry": "game:pickaxe", "read": 1, "probe": 2, "readBack": 2,
                         "rawBefore": [-1], "rawAfter": [after], "reverted": true, "bytesBefore": b, "bytesAfter": b}]}).to_string()).unwrap();
        let r = check(&map, "server", SHA, DIGEST, &[mk(2)]);
        assert!(r.fields["items.toolWear"].ok, "{:?}", r.fields["items.toolWear"]);
        let r2 = check(&map, "server", SHA, DIGEST, &[mk(-1)]);  // kiln.items did not take the value: a disproof
        assert!(!r2.fields["items.toolWear"].ok, "{:?}", r2.fields["items.toolWear"]);
    }

    // attr-gear: items.attackSpeed (Kiln-valued: kiln.combat's registry factor in effect, 1 for none) and items.attackSpeedShown (a
    // tooltip row's number: ms for a Duration row, against the Kiln value in seconds)
    #[test]
    fn attack_speed_and_a_tooltip_row_compare_their_own_readings() {
        let rows = r#"{"regmap": 1, "registry": "items", "entries": {"kind": "resource", "resourceType": "demo::Item"},
            "rows": {"attackSpeed": {"conv": "actionSpeed", "read": "now", "backend": "live"},
                     "attackSpeedShown": {"paths": ["uiValues"], "conv": "tooltipRow", "read": "now", "backend": "live", "row": "0xce1adcb5", "format": "Duration"}}}"#;
        let mut map = RegMap::new();
        map.insert("items".into(), crate::regproof::regmap::parse(rows, "items").unwrap());
        assert!(map["items"].rows["attackSpeed"].has_mapping() && map["items"].rows["attackSpeed"].kiln_valued(), "a Kiln-valued row");
        assert_eq!((raw_kind("actionSpeed"), raw_kind("tooltipRow")), (Raw::Kiln, Raw::Compared));
        let b = "cd".repeat(32);
        let mk = |rate: f64, row: i64| parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live", "regmapDigest": DIGEST,
            "samples": [{"field": "items.attackSpeed", "entry": "game:sword", "read": 1.0, "probe": 1.25, "readBack": 1.25,
                         "rawBefore": [1.0], "rawAfter": [rate], "reverted": true, "bytesBefore": b, "bytesAfter": b},
                        {"field": "items.attackSpeedShown", "entry": "game:sword", "read": 0.6, "probe": 0.75, "readBack": 0.75,
                         "rawBefore": [600], "rawAfter": [row], "reverted": true, "bytesBefore": b, "bytesAfter": b}]}).to_string()).unwrap();
        let r = check(&map, "server", SHA, DIGEST, &[mk(1.25, 750)]);
        assert!(r.fields["items.attackSpeed"].ok, "{:?}", r.fields["items.attackSpeed"]);
        assert!(r.fields["items.attackSpeedShown"].ok, "{:?}", r.fields["items.attackSpeedShown"]);
        let r2 = check(&map, "server", SHA, DIGEST, &[mk(1.0, 600)]);  // kiln.combat and the row did not take the values: disproofs
        assert!(!r2.fields["items.attackSpeed"].ok && !r2.fields["items.attackSpeedShown"].ok, "{:?}", r2.fields);
    }

    // dev.33.37: creatures.visibilityRange is Kiln-valued (kiln.world.relevance's effective custom range in metres, 0 = game rule)
    #[test]
    fn visibility_range_compares_kiln_world_relevance_reading() {
        let rows = r#"{"regmap": 1, "registry": "creatures", "entries": {"kind": "resource", "resourceType": "demo::Template"},
            "rows": {"visibilityRange": {"conv": "visibilityRange", "read": "now", "backend": "live"}}}"#;
        let mut map = RegMap::new();
        map.insert("creatures".into(), crate::regproof::regmap::parse(rows, "creatures").unwrap());
        assert!(map["creatures"].rows["visibilityRange"].has_mapping() && map["creatures"].rows["visibilityRange"].kiln_valued());
        assert_eq!(raw_kind("visibilityRange"), Raw::Kiln);
        let b = "ef".repeat(32);
        let mk = |after: f64| parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live", "regmapDigest": DIGEST,
            "samples": [{"field": "creatures.visibilityRange", "entry": "game:enemy_vukah_melee", "read": 0.0, "probe": 250.0, "readBack": 250.0,
                         "rawBefore": [0.0], "rawAfter": [after], "reverted": true, "bytesBefore": b, "bytesAfter": b}]}).to_string()).unwrap();
        let r = check(&map, "server", SHA, DIGEST, &[mk(250.0)]);
        assert!(r.fields["creatures.visibilityRange"].ok, "{:?}", r.fields["creatures.visibilityRange"]);
        let r2 = check(&map, "server", SHA, DIGEST, &[mk(0.0)]);
        assert!(!r2.fields["creatures.visibilityRange"].ok, "{:?}", r2.fields["creatures.visibilityRange"]);
    }

    // attr-gear R4: a reference leaf of an event list read as none (null: most releases name no skill, none a forbidden one) is
    // probed like any other value: written, read back, the game's members moved, reverted; any other kind read as null is unread
    #[test]
    fn a_reference_read_as_none_is_a_value_of_its_own() {
        let rows = r#"{"regmap": 1, "registry": "abilities", "entries": {"kind": "resource", "resourceType": "demo::Ability"},
            "rows": {"releases": {"paths": ["events"], "conv": "list", "read": "now", "backend": "live"},
                     "releases[].skill": {"paths": ["requiredSkill"], "conv": "ref", "read": "now", "backend": "live"},
                     "releases[].chance": {"paths": ["chance"], "conv": "float", "read": "now", "backend": "live"}}}"#;
        let mut map = RegMap::new();
        map.insert("abilities".into(), crate::regproof::regmap::parse(rows, "abilities").unwrap());
        let b = "ab".repeat(32);
        let mk = |field: &str, probe: Value, raw_after: &str| parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
            "regmapDigest": DIGEST, "samples": [{"field": field, "entry": "game:cast", "element": 0, "read": null, "probe": probe, "readBack": probe,
                         "rawBefore": ["resource:aa"], "rawAfter": [raw_after], "reverted": true, "bytesBefore": b, "bytesAfter": b}]}).to_string()).unwrap();
        let r = check(&map, "server", SHA, DIGEST, &[mk("abilities.releases[].skill", json!("game:skill_1"), "resource:bb")]);
        assert!(r.fields["abilities.releases[].skill"].ok, "{:?}", r.fields["abilities.releases[].skill"]);
        let r2 = check(&map, "server", SHA, DIGEST, &[mk("abilities.releases[].skill", json!("game:skill_1"), "resource:aa")]);
        assert!(!r2.fields["abilities.releases[].skill"].ok, "the game's members did not move: {:?}", r2.fields);
        let r3 = check(&map, "server", SHA, DIGEST, &[mk("abilities.releases[].chance", json!(0.5), "resource:bb")]);
        assert!(r3.fields["abilities.releases[].chance"].problems.iter().any(|p| p.contains("no value was read through the schema")),
                "{:?}", r3.fields["abilities.releases[].chance"]);
    }

    #[test]
    fn a_position_compares_its_fixed_point_raw_value_in_metres() {
        let rows = r#"{"regmap": 1, "registry": "zones", "entries": {"kind": "single", "resourceType": "demo::Scene", "resourceGuid": "509feadb-4c60-425f-9c7c-deeefd9b6920"},
            "rows": {"boxes": {"paths": ["boxes"], "conv": "list", "read": "worldLoad", "backend": "boot", "resize": true},
                     "boxes[].min.x": {"paths": ["lo.x"], "conv": "position", "read": "worldLoad", "backend": "boot"}}}"#;
        let mut map = RegMap::new();
        map.insert("zones".into(), crate::regproof::regmap::parse(rows, "zones").unwrap());
        let b = "ef".repeat(32);
        let mk = |raw_after: i64| parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "boot", "regmapDigest": DIGEST,
            "samples": [{"field": "zones.boxes[].min.x", "entry": "game:world", "element": 0, "read": -364.0, "probe": -455.0, "readBack": -455.0,
                         "rawBefore": [-364i64 * 4294967296], "rawAfter": [raw_after], "reverted": true, "bytesBefore": b, "bytesAfter": b}]}).to_string()).unwrap();
        let r = check(&map, "server", SHA, DIGEST, &[mk(-455i64 * 4294967296)]);
        assert!(r.fields["zones.boxes[].min.x"].ok, "{:?}", r.fields["zones.boxes[].min.x"]);
        let r2 = check(&map, "server", SHA, DIGEST, &[mk(-455)]);  // the metres written as a plain number: a disproof
        assert!(!r2.fields["zones.boxes[].min.x"].ok, "{:?}", r2.fields["zones.boxes[].min.x"]);
    }

    #[test]
    fn a_hook_row_is_proven_by_a_boot_generation_sample() {
        // a hooks registry's value (limits, dev.32): the producer samples Kiln's hook at resources-ready, in the boot generation
        let rows = r#"{"regmap": 1, "registry": "caps", "entries": {"kind": "hooks", "unnamed": "caps"},
            "rows": {"most": {"paths": ["altarCap"], "conv": "int", "read": "now", "backend": "hook"}}}"#;
        let mut map = RegMap::new();
        map.insert("caps".into(), crate::regproof::regmap::parse(rows, "caps").unwrap());
        assert!(map["caps"].rows["most"].writable());
        let b = "cd".repeat(32);
        let mk = |generation: &str, samples: Value| parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": generation,
                                                                  "regmapDigest": DIGEST, "samples": samples}).to_string()).unwrap();
        let sample = json!([{"field": "caps.most", "entry": "game:caps", "read": 16, "probe": 17, "readBack": 17, "rawBefore": [16], "rawAfter": [17],
                             "reverted": true, "bytesBefore": b, "bytesAfter": b}]);
        let r = check(&map, "server", SHA, DIGEST, &[mk("boot", sample.clone())]);
        assert!(r.fields["caps.most"].ok, "{:?}", r.fields["caps.most"]);
        // the same sample in a live generation proves nothing: the value is taken at start
        let r2 = check(&map, "server", SHA, DIGEST, &[mk("live", sample)]);
        assert!(!r2.fields["caps.most"].ok, "{:?}", r2.fields["caps.most"]);
        // the game's function answering the old value after the probe is a disproof
        let bad = json!([{"field": "caps.most", "entry": "game:caps", "read": 16, "probe": 17, "readBack": 16, "rawBefore": [16], "rawAfter": [16],
                          "reverted": true, "bytesBefore": b, "bytesAfter": b}]);
        let r3 = check(&map, "server", SHA, DIGEST, &[mk("boot", bad)]);
        assert!(!r3.fields["caps.most"].ok, "{:?}", r3.fields["caps.most"]);
    }

    #[test]
    fn time_flags_and_optional_enums_compare_raw() {
        let rows = r#"{"regmap": 1, "registry": "kit",
            "entries": {"kind": "resource", "resourceType": "demo::Kit"},
            "rows": {
              "burn":  {"paths": ["burnTime"], "conv": "time", "read": "now", "backend": "live"},
              "kinds": {"paths": ["mask"], "conv": "flags", "read": "now", "backend": "live", "values": {"a": "A", "b": "B"}},
              "fixed": {"paths": ["on", "which"], "conv": "optionalEnum", "read": "now", "backend": "live", "values": {"none": "", "a": "A", "b": "B"}}}}"#;
        let mut map = RegMap::new();
        map.insert("kit".into(), crate::regproof::regmap::parse(rows, "kit").unwrap());
        let b = "ab".repeat(32);
        let mk = |samples: Value| parse(&json!({"format": 1, "kind": KIND, "side": "server", "exeSha256": SHA, "generation": "live",
                                                "regmapDigest": DIGEST, "samples": samples}).to_string()).unwrap();
        let ok = mk(json!([
            {"field": "kit.burn", "read": 1.5, "probe": 2, "readBack": 2, "rawBefore": [1500000000i64], "rawAfter": [2000000000i64], "reverted": true, "bytesBefore": b, "bytesAfter": b},
            {"field": "kit.kinds", "read": ["a"], "probe": ["a", "b"], "readBack": ["b", "a"], "rawBefore": [["A"]], "rawAfter": [["B", "A"]], "reverted": true, "bytesBefore": b, "bytesAfter": b},
            {"field": "kit.fixed", "read": "none", "probe": "b", "readBack": "b", "rawBefore": [false, "A"], "rawAfter": [true, "B"], "reverted": true, "bytesBefore": b, "bytesAfter": b}]));
        let r = check(&map, "server", SHA, DIGEST, &[ok]);
        assert_eq!(r.fields.len(), 3);
        for (q, f) in &r.fields {
            assert!(f.ok, "{q}: {f:?}");
        }
        let bad = mk(json!([
            {"field": "kit.burn", "read": 1.5, "probe": 2, "readBack": 2, "rawBefore": [1500000000], "rawAfter": [2000000001000i64], "reverted": true, "bytesBefore": b, "bytesAfter": b},
            {"field": "kit.kinds", "read": ["a"], "probe": ["a", "b"], "readBack": ["a", "b"], "rawBefore": [["A"]], "rawAfter": [["A"]], "reverted": true, "bytesBefore": b, "bytesAfter": b},
            {"field": "kit.fixed", "read": "none", "probe": "b", "readBack": "b", "rawBefore": [true, "A"], "rawAfter": [true, "B"], "reverted": true, "bytesBefore": b, "bytesAfter": b}]));
        let r2 = check(&map, "server", SHA, DIGEST, &[bad]);
        assert_eq!(r2.fields.len(), 3);
        for (q, f) in &r2.fields {
            assert!(!f.ok, "{q} should fail: {f:?}");
        }
    }
}
