// SPDX-License-Identifier: GPL-3.0-or-later
//! A resource's bytes as the JSON the boot game-data snapshot holds for it: tools/bootsnap/bootdata/live.py, rule for
//! rule, over the type graph of the executable's reflection. The two are held together by boot_files' equality test
//! (the snapshot tool's answers and these, from one archive): a rule changes in both or in neither.
//!
//! Enums and flag sets by name, GUIDs as text ("none" for the null GUID), keen::Time in seconds, strings only when they
//! are printable ASCII of at most 512 bytes, arrays of more than 16 bytes as "(N bytes)", variants with "$type", impact
//! configurations by their alias, "..." below depth 12. A read outside the blob is null.

use std::cell::OnceCell;
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use kfc::reflection::TypeRegistry;
use serde_json::{Map, Number, Value};

// Kinds: the reflection's primitive type byte.
pub const K_BOOL: u8 = 1;
pub const K_U8: u8 = 2;
pub const K_S8: u8 = 3;
pub const K_S16: u8 = 5;
pub const K_S32: u8 = 7;
pub const K_S64: u8 = 9;
pub const K_F32: u8 = 10;
pub const K_F64: u8 = 11;
pub const K_ENUM: u8 = 12;
pub const K_BM8: u8 = 13;
pub const K_BM64: u8 = 16;
pub const K_TYPEDEF: u8 = 17;
pub const K_STRUCT: u8 = 18;
pub const K_ARRAY: u8 = 19;
pub const K_BLOBARRAY: u8 = 24;
pub const K_BLOBSTRING: u8 = 25;
pub const K_BLOBOPT: u8 = 26;
pub const K_BLOBVAR: u8 = 27;
pub const K_REF: u8 = 28;
pub const K_GUID: u8 = 29;

/// A whole record is read 12 levels deep (gamedata_api.cpp t_get_json).
pub const ROOT_DEPTH: u32 = 12;
/// JSON nodes one item, template, skill or material may have.
pub const KIND_NODES: i64 = 100_000;
/// JSON nodes any other resource may have (registries have more).
pub const RESOURCE_NODES: i64 = 1_000_000;
/// Bytes of one value (snapshot.py VALUE_MAX).
pub const VALUE_MAX: usize = (4 << 20) - 256;

const TYPES_MAX: usize = 100_000;
const MEMBERS_MAX: usize = 1_000_000;

// Config ids the game's C++ reads, named before any impact program names them (live.py BUILTIN_CONFIGS).
const BUILTIN_CONFIGS: [(u32, &str); 6] = [
    (0xaf23_6ece, "ManaCost"),
    (0x727d_7f78, "StaminaCost"),
    (0x2de5_f1f5, "SpecialAbilityCost"),
    (0xc849_2400, "FuelAmount"),
    (0xe99a_aff8, "FuelCharges"),
    (0x220e_6b10, "UsedItem"),
];

fn signed_kind(kind: u8) -> bool {
    matches!(kind, K_S8 | K_S16 | K_S32 | K_S64)
}

/// "keen::ecs::LifeTime" -> "LifeTime"; a template keeps its arguments.
pub fn brief_of(name: &str) -> &str {
    let end = name.find('<').unwrap_or(name.len());
    match name[..end].rfind("::") {
        Some(at) => &name[at + 2..],
        None => name,
    }
}

/// keen::Guid memory order {u32, u16, u16, u8[8]} as text.
pub fn guid_text(b: &[u8]) -> String {
    let d1 = u32::from_le_bytes([b[0], b[1], b[2], b[3]]);
    let d2 = u16::from_le_bytes([b[4], b[5]]);
    let d3 = u16::from_le_bytes([b[6], b[7]]);
    let mut out = format!("{d1:08x}-{d2:04x}-{d3:04x}-{:02x}{:02x}-", b[8], b[9]);
    for x in &b[10..16] {
        out.push_str(&format!("{x:02x}"));
    }
    out
}

fn ref_text(b: &[u8]) -> String {
    if b.iter().all(|&x| x == 0) { "none".into() } else { guid_text(b) }
}

// ---- the blob reads: None outside the buffer ----

pub fn bytes_at(b: &[u8], at: i64, size: usize) -> Option<&[u8]> {
    let at = usize::try_from(at).ok()?;
    b.get(at..at.checked_add(size)?)
}

pub fn u32_at(b: &[u8], at: i64) -> Option<u32> {
    bytes_at(b, at, 4).map(|x| u32::from_le_bytes([x[0], x[1], x[2], x[3]]))
}

pub fn i32_at(b: &[u8], at: i64) -> Option<i32> {
    u32_at(b, at).map(|x| x as i32)
}

/// "" unless {i32 rel != 0, u32 len 1..512} at `at` points at printable ASCII.
pub fn blob_string(b: &[u8], at: i64) -> &str {
    let (Some(rel), Some(n)) = (i32_at(b, at), u32_at(b, at.saturating_add(4))) else { return "" };
    if rel == 0 || n == 0 || n > 512 {
        return "";
    }
    match bytes_at(b, at + i64::from(rel), n as usize) {
        Some(s) if s.iter().all(|&c| (0x20..0x7f).contains(&c)) => std::str::from_utf8(s).unwrap_or(""),
        _ => "",
    }
}

// ---- the type graph ----

/// A struct member: the name, the type (an index into the graph) and the offset in the struct.
#[derive(Debug, Clone)]
pub struct Field {
    pub name: String,
    pub ty: Option<usize>,
    pub offset: u32,
}

/// One reflection record.
#[derive(Debug)]
pub struct Type {
    /// The qualified name.
    pub name: String,
    /// FNV-1a of the qualified name: the archive's type hash.
    pub hash: u32,
    pub size: u32,
    /// Fields, enum values or array elements.
    pub count: u32,
    pub kind: u8,
    pub inner: Option<usize>,
    /// The record's own members (structs).
    pub own: Vec<Field>,
    /// Enum values as i64, in record order; none for more than 4096.
    pub values: Vec<(String, i64)>,
    /// The members with the base chain's first, built at the first use.
    fields: OnceCell<Arc<[Field]>>,
}

impl Type {
    pub fn new(name: String, hash: u32, size: u32, count: u32, kind: u8, inner: Option<usize>) -> Self {
        Self { name, hash, size, count, kind, inner, own: Vec::new(), values: Vec::new(), fields: OnceCell::new() }
    }
}

/// How a scalar is read: (what it prints as, bytes, signed, offset inside the value, enum values' type).
#[derive(Debug, Clone, Copy)]
pub struct Leaf {
    pub what: What,
    pub size: usize,
    pub signed: bool,
    pub offset: u32,
    pub values: Option<usize>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum What {
    Bool,
    Int,
    Enum,
    Flags,
    Float,
    Time,
    Guid,
}

/// The type graph of one executable.
#[derive(Debug)]
pub struct Graph {
    types: Vec<Type>,
    by_name: HashMap<String, usize>,
    by_hash: HashMap<u32, usize>,
    /// What is left of the inherited-field budget (a damaged reflection must not grow without end).
    field_budget: std::cell::Cell<usize>,
}

impl Graph {
    pub fn new(types: Vec<Type>) -> Result<Self, String> {
        let members: usize = types.iter().map(|t| t.own.len() + t.values.len()).sum();
        if types.len() > TYPES_MAX || members > MEMBERS_MAX {
            return Err("the game's reflection is larger than its budget".into());
        }
        let mut by_name = HashMap::with_capacity(types.len());
        let mut by_hash = HashMap::with_capacity(types.len());
        for (index, t) in types.iter().enumerate() {
            by_name.insert(t.name.clone(), index);
            by_hash.entry(t.hash).or_insert(index);
        }
        Ok(Self { types, by_name, by_hash, field_budget: std::cell::Cell::new(MEMBERS_MAX) })
    }

    pub fn from_registry(registry: &TypeRegistry) -> Result<Self, String> {
        let types = registry
            .iter()
            .map(|t| {
                let mut node = Type::new(
                    t.qualified_name.clone(),
                    t.qualified_hash,
                    t.size,
                    t.field_count,
                    t.primitive_type as u8,
                    t.inner_type.map(|i| i.as_usize()),
                );
                if node.kind == K_STRUCT && t.field_count < 4096 {
                    node.own = t
                        .struct_fields
                        .values()
                        .map(|f| Field {
                            name: f.name.clone(),
                            ty: Some(f.r#type.as_usize()),
                            offset: u32::try_from(f.data_offset).unwrap_or(u32::MAX),
                        })
                        .collect();
                }
                if node.kind == K_ENUM && t.field_count <= 4096 {
                    node.values = t.enum_fields.values().map(|v| (v.name.clone(), v.value as i64)).collect();
                }
                node
            })
            .collect();
        Self::new(types)
    }

    pub fn get(&self, index: Option<usize>) -> Option<usize> {
        index.filter(|&i| i < self.types.len())
    }

    pub fn ty(&self, index: usize) -> &Type {
        &self.types[index]
    }

    pub fn named(&self, name: &str) -> Option<usize> {
        self.by_name.get(name).copied()
    }

    pub fn hashed(&self, hash: u32) -> Option<usize> {
        self.by_hash.get(&hash).copied()
    }

    pub fn inner(&self, index: usize) -> Option<usize> {
        self.get(self.types[index].inner)
    }

    /// Through typedefs (at most 12); None when the chain does not end.
    pub fn resolved(&self, mut index: Option<usize>) -> Option<usize> {
        for _ in 0..12 {
            match index {
                Some(i) if self.types[i].kind == K_TYPEDEF => index = self.inner(i),
                _ => break,
            }
        }
        index.filter(|&i| self.types[i].kind != K_TYPEDEF)
    }

    /// A struct's members, its base chain's first (bases are inner records of kind struct, at most 16; members
    /// without a name or at an offset of 2^24 or more are left out).
    pub fn fields(&self, index: usize) -> Arc<[Field]> {
        let t = &self.types[index];
        t.fields
            .get_or_init(|| {
                let mut out = Vec::new();
                if t.kind == K_STRUCT {
                    let mut chain = Vec::new();
                    let mut base = self.inner(index);
                    while let Some(b) = base.filter(|&b| self.types[b].kind == K_STRUCT && chain.len() < 16) {
                        chain.push(b);
                        base = self.inner(b);
                    }
                    for c in chain.into_iter().rev().chain([index]) {
                        out.extend(
                            self.types[c].own.iter().filter(|f| !f.name.is_empty() && f.offset < (1 << 24)).cloned(),
                        );
                    }
                }
                match self.field_budget.get().checked_sub(out.len()) {
                    Some(left) => self.field_budget.set(left),
                    None => out.clear(),
                }
                out.into()
            })
            .clone()
    }

    /// A member by name: exact, then ignoring ASCII case.
    pub fn field(&self, index: usize, name: &str) -> Option<Field> {
        let fields = self.fields(index);
        fields
            .iter()
            .find(|f| f.name == name)
            .or_else(|| fields.iter().find(|f| f.name.eq_ignore_ascii_case(name)))
            .cloned()
    }

    /// The type whose values name an enum's or a bitmask's numbers.
    fn values_of(&self, index: usize) -> Option<usize> {
        match self.types[index].kind {
            K_ENUM => Some(index),
            K_BM8..=K_BM64 => self.inner(index).filter(|&i| self.types[i].kind == K_ENUM),
            _ => None,
        }
    }

    /// How `decl` is read when it is a scalar (live.py leaf_of).
    pub fn leaf(&self, decl: Option<usize>) -> Option<Leaf> {
        let index = self.resolved(decl)?;
        let t = &self.types[index];
        let (kind, size) = (t.kind, (t.size & 0xff) as usize);
        let sized = matches!(size, 1 | 2 | 4 | 8);
        let leaf = |what, signed, values| Some(Leaf { what, size, signed, offset: 0, values });
        match kind {
            K_BOOL..=K_S64 if sized => {
                leaf(if kind == K_BOOL { What::Bool } else { What::Int }, signed_kind(kind), None)
            }
            K_F32 | K_F64 if matches!(size, 4 | 8) => leaf(What::Float, true, None),
            K_ENUM if sized => {
                let under = self.resolved(self.inner(index));
                leaf(What::Enum, under.is_some_and(|u| signed_kind(self.types[u].kind)), self.values_of(index))
            }
            K_BM8..=K_BM64 if sized => leaf(What::Flags, false, self.values_of(index)),
            K_REF | K_GUID if t.size == 16 => {
                Some(Leaf { what: What::Guid, size: 16, signed: false, offset: 0, values: None })
            }
            K_STRUCT => {
                if t.name == "keen::Time" && t.size == 8 {
                    return Some(Leaf { what: What::Time, size: 8, signed: true, offset: 0, values: None });
                }
                // keen::HashKey32 {u32 value} and the like: the scalar
                let fields = self.fields(index);
                let [only] = &fields[..] else { return None };
                let inner = self.get(only.ty);
                let resolved = self.resolved(inner)?;
                if self.types[resolved].kind == K_STRUCT {
                    return None;
                }
                let found = self.leaf(inner).filter(|l| l.what != What::Guid)?;
                Some(Leaf { offset: only.offset, ..found })
            }
            _ => None,
        }
    }
}

// ---- the config vocabulary ----

/// The names of impact configuration ids: the C++-read ids, then every impact program's variables. An id's name is its
/// most used name that names no other id (ties: the first in byte order), else "0x%08x".
#[derive(Debug, Default)]
pub struct ConfigNames {
    left: usize,
    names: HashMap<u32, HashMap<String, u64>>,
    alias: HashMap<String, HashSet<u32>>,
    best: HashMap<u32, String>,
}

impl ConfigNames {
    pub fn new() -> Self {
        let mut out = Self { left: 1_000_000, ..Self::default() };
        for (id, name) in BUILTIN_CONFIGS {
            out.add(id, name, 1_000_000);
        }
        out
    }

    fn add(&mut self, id: u32, name: &str, weight: u64) {
        let Some(left) = self.left.checked_sub(1) else { return };
        self.left = left;
        if id == 0 || name.is_empty() {
            return;
        }
        self.alias.entry(name.to_ascii_lowercase()).or_default().insert(id);
        *self.names.entry(id).or_default().entry(name.to_string()).or_default() += weight;
    }

    /// One keen::ImpactProgram resource's variables (`dataLayout`: configId, dbgName up to "::"; generic
    /// "impact_nodes." names are left out).
    pub fn add_program(&mut self, graph: &Graph, blob: &[u8]) {
        let (Some(program), Some(variable)) = (graph.named("keen::ImpactProgram"), graph.named("keen::ImpactVariable"))
        else {
            return;
        };
        let (Some(layout), Some(id), Some(name)) =
            (graph.field(program, "dataLayout"), graph.field(variable, "configId"), graph.field(variable, "dbgName"))
        else {
            return;
        };
        let at = i64::from(layout.offset);
        let (Some(rel), Some(count)) = (i32_at(blob, at), u32_at(blob, at + 4)) else { return };
        if count > 1_000_000 || rel == 0 {
            return;
        }
        let data = at + i64::from(rel);
        let stride = i64::from(graph.ty(variable).size);
        for i in 0..count.min(4096) {
            let v = data + i64::from(i) * stride;
            let Some(config) = u32_at(blob, v + i64::from(id.offset)).filter(|&c| c != 0) else { continue };
            let text = blob_string(blob, v + i64::from(name.offset));
            let text = text.split("::").next().unwrap_or("");
            if !text.is_empty() && !text.starts_with("impact_nodes.") {
                self.add(config, text, 1);
            }
        }
    }

    pub fn finish(mut self) -> Self {
        for (&id, names) in &self.names {
            let mut sorted: Vec<_> = names.iter().collect();
            sorted.sort_unstable_by(|a, b| a.0.cmp(b.0));
            let mut best: Option<(&str, u64)> = None;
            for (name, &uses) in sorted {
                let own = self.alias.get(&name.to_ascii_lowercase()).is_some_and(|ids| ids.len() == 1);
                if own && best.is_none_or(|(_, most)| uses > most) {
                    best = Some((name, uses));
                }
            }
            if let Some((name, _)) = best {
                self.best.insert(id, name.to_string());
            }
        }
        self.names = HashMap::new();
        self.alias = HashMap::new();
        self
    }

    pub fn name(&self, id: u32) -> String {
        self.best.get(&id).cloned().unwrap_or_else(|| format!("0x{id:08x}"))
    }
}

// ---- the walker ----

/// Why a value was not made.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Stop {
    /// More JSON nodes than the reader makes for one value.
    Nodes,
    /// More than 4 MiB.
    Bytes,
}

struct Counter(usize);

impl std::io::Write for Counter {
    fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
        self.0 += buf.len();
        Ok(buf.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

/// Compact JSON with each number that is not whole written as the boot snapshot holds it (tools/bootsnap writes it with
/// Python's json): the shortest digits that read back, in exponent form below 1e-4 and from 1e16 on, the exponent signed
/// and two digits at least. serde_json alone writes `1e-8` and `0.00001` where the snapshot has `1e-08` and `1e-05`.
struct AsSnapshot;

impl serde_json::ser::Formatter for AsSnapshot {
    fn write_f64<W: ?Sized + std::io::Write>(&mut self, out: &mut W, v: f64) -> std::io::Result<()> {
        let scientific = format!("{v:e}");
        let (digits, exponent) = scientific.split_once('e').unwrap_or((scientific.as_str(), "0"));
        let exponent: i32 = exponent.parse().unwrap_or(0);
        if (-4..16).contains(&exponent) {
            let plain = format!("{v}");
            out.write_all(plain.as_bytes())?;
            if plain.contains('.') { Ok(()) } else { out.write_all(b".0") }
        } else {
            let sign = if exponent < 0 { '-' } else { '+' };
            write!(out, "{digits}e{sign}{:02}", exponent.unsigned_abs())
        }
    }
}

fn write_json<W: std::io::Write, T: serde::Serialize + ?Sized>(out: W, value: &T) -> serde_json::Result<()> {
    value.serialize(&mut serde_json::Serializer::with_formatter(out, AsSnapshot))
}

/// `value` as compact JSON, the bytes the boot snapshot holds for it.
pub fn json_text<T: serde::Serialize + ?Sized>(value: &T) -> Result<String, String> {
    let mut out = Vec::new();
    write_json(&mut out, value).map_err(|e| e.to_string())?;
    String::from_utf8(out).map_err(|e| e.to_string())
}

/// The bytes `value` takes as compact JSON.
fn encoded<T: serde::Serialize + ?Sized>(value: &T) -> usize {
    let mut counter = Counter(0);
    // a Counter takes every byte, and a string or a scalar always serializes
    let _ = write_json(&mut counter, value);
    counter.0
}

fn float(v: f64) -> Value {
    Number::from_f64(v).map_or(Value::Null, Value::Number)
}

pub struct Walker<'a> {
    graph: &'a Graph,
    configs: &'a ConfigNames,
    nodes_left: i64,
    bytes_left: i64,
}

impl<'a> Walker<'a> {
    pub fn new(graph: &'a Graph, configs: &'a ConfigNames) -> Self {
        Self { graph, configs, nodes_left: 0, bytes_left: 0 }
    }

    /// The value of type `ty` at `offset` of `blob`, with at most `nodes` JSON nodes.
    pub fn value(&mut self, ty: usize, blob: &[u8], offset: i64, nodes: i64) -> Result<Value, Stop> {
        self.nodes_left = nodes;
        self.bytes_left = VALUE_MAX as i64;
        self.node(Some(ty), blob, offset, ROOT_DEPTH)
    }

    fn leaf_value(&self, leaf: Leaf, raw: &[u8]) -> Value {
        match leaf.what {
            What::Bool => Value::Bool(raw[0] != 0),
            What::Int | What::Enum | What::Flags => {
                let mut wide = [0u8; 8];
                wide[..leaf.size].copy_from_slice(&raw[..leaf.size]);
                let mut number = u64::from_le_bytes(wide);
                if leaf.signed && leaf.size < 8 && raw[leaf.size - 1] & 0x80 != 0 {
                    number |= u64::MAX << (leaf.size * 8);
                }
                let number = number as i64;
                let values = leaf.values.map(|t| self.graph.ty(t).values.as_slice()).unwrap_or_default();
                if leaf.what == What::Enum {
                    if let Some((name, _)) = values.iter().find(|(_, x)| *x == number) {
                        return Value::String(name.clone());
                    }
                }
                if leaf.what == What::Flags && !values.is_empty() {
                    let mut set = Vec::new();
                    let mut rest = number as u64;
                    for (name, bit) in values {
                        if (0..64).contains(bit) && (rest >> bit) & 1 != 0 {
                            set.push(Value::String(name.clone()));
                            rest &= !(1u64 << bit);
                        }
                    }
                    if rest != 0 {
                        set.push(Value::from(rest));
                    }
                    return Value::Array(set);
                }
                if !leaf.signed && leaf.size == 8 {
                    return Value::from(number as u64);
                }
                Value::from(number)
            }
            What::Float => {
                if leaf.size == 4 {
                    float(f64::from(f32::from_le_bytes([raw[0], raw[1], raw[2], raw[3]])))
                } else {
                    let mut wide = [0u8; 8];
                    wide.copy_from_slice(&raw[..8]);
                    float(f64::from_le_bytes(wide))
                }
            }
            What::Time => {
                let mut wide = [0u8; 8];
                wide.copy_from_slice(&raw[..8]);
                float(i64::from_le_bytes(wide) as f64 / 1e9)
            }
            What::Guid => Value::String(ref_text(&raw[..16])),
        }
    }

    /// Through typedefs, variants and optionals to what is there, and where.
    fn deref(&self, mut ty: Option<usize>, b: &[u8], mut at: i64) -> (Option<usize>, i64) {
        for _ in 0..6 {
            let Some(t) = ty else { break };
            match self.graph.ty(t).kind {
                K_TYPEDEF => ty = self.graph.resolved(ty),
                K_BLOBVAR => {
                    let (Some(hash), Some(rel), Some(_)) = (u32_at(b, at), i32_at(b, at + 4), u32_at(b, at + 8)) else {
                        return (None, 0);
                    };
                    if hash == 0 {
                        return (None, 0);
                    }
                    ty = self.graph.resolved(self.graph.hashed(hash));
                    at += 4 + i64::from(rel);
                }
                K_BLOBOPT => {
                    let Some(rel) = i32_at(b, at).filter(|&r| r != 0) else { return (None, 0) };
                    ty = self.graph.resolved(self.graph.inner(t));
                    at += i64::from(rel);
                }
                _ => break,
            }
        }
        (ty, at)
    }

    /// An array's element type, first element, count and stride.
    fn elements(&self, t: usize, b: &[u8], at: i64) -> Option<(usize, i64, u32, i64)> {
        let record = self.graph.ty(t);
        let element = self.graph.inner(t)?;
        let resolved = self.graph.resolved(Some(element))?;
        let size = self.graph.ty(resolved).size;
        match record.kind {
            K_ARRAY => {
                let stride = if size != 0 { size } else { record.size.checked_div(record.count).unwrap_or(0) };
                Some((element, at, record.count.min(4096), i64::from(stride)))
            }
            K_BLOBARRAY => {
                let (rel, n) = (i32_at(b, at)?, u32_at(b, at + 4)?);
                if n > 1_000_000 {
                    return None;
                }
                let count = if rel != 0 { n } else { 0 };
                let data = if rel != 0 && n != 0 { at + i64::from(rel) } else { 0 };
                let stride = if size != 0 { size } else { 12 };
                Some((element, data, count.min(100_000), i64::from(stride)))
            }
            _ => None,
        }
    }

    /// The struct types behind the variants of the array of type `ty` at `at`, as their "$type" names them; none are
    /// decoded (`names:templates/<component type>`).
    pub fn variants(&self, ty: Option<usize>, b: &[u8], at: i64) -> Vec<usize> {
        let graph = self.graph;
        let (Some(array), array_at) = self.deref(ty, b, at) else { return Vec::new() };
        if !matches!(graph.ty(array).kind, K_ARRAY | K_BLOBARRAY) {
            return Vec::new();
        }
        let Some((element, data, count, stride)) = self.elements(array, b, array_at) else { return Vec::new() };
        if !graph.resolved(Some(element)).is_some_and(|r| graph.ty(r).kind == K_BLOBVAR) {
            return Vec::new();
        }
        (0..count)
            .filter_map(|i| self.deref(Some(element), b, data + i64::from(i) * stride).0)
            .filter(|&t| graph.ty(t).kind == K_STRUCT)
            .collect()
    }

    fn node(&mut self, t: Option<usize>, b: &[u8], at: i64, depth: u32) -> Result<Value, Stop> {
        self.nodes_left -= 1;
        if self.nodes_left < 0 {
            return Err(Stop::Nodes);
        }
        let v = self.inner_node(t, b, at, depth)?;
        let size = match &v {
            Value::Object(o) => 2 + o.len() + o.keys().map(|k| encoded(k.as_str()) + 1).sum::<usize>(),
            Value::Array(a) => 2 + a.len(),
            other => encoded(other),
        };
        self.bytes_left -= size as i64;
        if self.bytes_left < 0 {
            return Err(Stop::Bytes);
        }
        Ok(v)
    }

    fn inner_node(&mut self, t: Option<usize>, b: &[u8], at: i64, depth: u32) -> Result<Value, Stop> {
        let graph = self.graph;
        let resolved = graph.resolved(t);
        if resolved.is_some_and(|r| graph.ty(r).kind != K_BLOBVAR) {
            if let Some(leaf) = graph.leaf(t) {
                return Ok(bytes_at(b, at + i64::from(leaf.offset), leaf.size)
                    .map_or(Value::Null, |raw| self.leaf_value(leaf, raw)));
            }
        }
        if depth == 0 {
            return Ok(Value::String("...".into()));
        }
        let kind_of = |index: Option<usize>| index.map(|i| graph.ty(i).kind);
        if kind_of(resolved) == Some(K_BLOBSTRING) {
            return Ok(Value::String(blob_string(b, at).into()));
        }
        let (Some(found), found_at) = self.deref(t, b, at) else { return Ok(Value::Null) };
        match graph.ty(found).kind {
            K_BLOBSTRING => Ok(Value::String(blob_string(b, found_at).into())),
            K_STRUCT => {
                let mut out = Map::new();
                if kind_of(resolved) == Some(K_BLOBVAR) {
                    out.insert("$type".into(), Value::String(brief_of(&graph.ty(found).name).into()));
                }
                if graph.ty(found).name == "keen::impact::Configurations" {
                    self.configurations(&mut out, found, b, found_at, depth)?;
                    return Ok(Value::Object(out));
                }
                for f in graph.fields(found).iter() {
                    let v = self.node(graph.get(f.ty), b, found_at + i64::from(f.offset), depth - 1)?;
                    out.insert(f.name.clone(), v);
                }
                Ok(Value::Object(out))
            }
            K_ARRAY | K_BLOBARRAY => {
                let Some((element, data, count, stride)) = self.elements(found, b, found_at) else {
                    return Ok(Value::Null);
                };
                let plain = graph.resolved(graph.inner(found));
                if kind_of(plain) == Some(K_U8) && count > 16 {
                    return Ok(Value::String(format!("({count} bytes)")));
                }
                let mut out = Vec::new();
                for i in 0..count {
                    out.push(self.node(Some(element), b, data + i64::from(i) * stride, depth - 1)?);
                }
                Ok(Value::Array(out))
            }
            _ => Ok(Value::Null),
        }
    }

    fn configurations(
        &mut self,
        out: &mut Map<String, Value>,
        t: usize,
        b: &[u8],
        at: i64,
        depth: u32,
    ) -> Result<(), Stop> {
        let graph = self.graph;
        for array in ["simple", "scaled"] {
            let Some(field) = graph.field(t, array) else { continue };
            let Some(array_type) = graph.resolved(graph.get(field.ty)) else { continue };
            let Some((element, data, count, stride)) = self.elements(array_type, b, at + i64::from(field.offset))
            else {
                continue;
            };
            for i in 0..count {
                let (Some(config), config_at) = self.deref(Some(element), b, data + i64::from(i) * stride) else {
                    continue;
                };
                let id = graph
                    .field(config, "configId")
                    .and_then(|f| u32_at(b, config_at + i64::from(f.offset)))
                    .unwrap_or(0);
                let mut value = match graph.field(config, "value") {
                    Some(f) => self.node(graph.get(f.ty), b, config_at + i64::from(f.offset), depth.saturating_sub(1))?,
                    None => Value::Null,
                };
                if array == "scaled" {
                    let mut scaled = Map::new();
                    scaled.insert("value".into(), value);
                    for member in ["scaleFactor", "function", "source"] {
                        if let Some(f) = graph.field(config, member) {
                            let v = self.node(
                                graph.get(f.ty),
                                b,
                                config_at + i64::from(f.offset),
                                depth.saturating_sub(1),
                            )?;
                            scaled.insert(member.into(), v);
                        }
                    }
                    value = Value::Object(scaled);
                }
                let mut entry = Map::new();
                entry.insert("$config".into(), Value::String(brief_of(&graph.ty(config).name).into()));
                entry.insert("value".into(), value);
                out.insert(self.configs.name(id), Value::Object(entry));
            }
        }
        Ok(())
    }
}
