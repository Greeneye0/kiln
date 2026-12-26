// SPDX-License-Identifier: MIT
//! Kiln's regmap rows as the registry proof reads them: `regmap/common/<registry>.json` of a Kiln tree (the format is
//! regmap/README.md's; tools/registrygen/regmap_check.py checks it against the schema). Only what the proof needs: where a
//! registry's entries come from, and per Kiln field the game's member paths, the conversion, the back-end and the state.
//!
//! Applicability (client-only step 3): which process each row applies on. An entry source says its `side` in regmap/common
//! (`entries.side`, a kind arrays source's own; default both); a field's effective `side` and `joinedClient` are the schema's
//! (`schema/registry/<registry>.json`, inherited from the registry's default through structs and lists as registrygen.py's
//! `walk` inherits them; a test compares every field with the generated native schema). The proof judges each side's
//! applicable rows only ([`on_side`]); a client-local row ([`Row::client_local`]: side client, joinedClient localOnly) is the
//! client's own and never proven from the server's record.
use anyhow::{Context, Result};
use serde::Deserialize;
use std::collections::BTreeMap;
use std::path::Path;

/// Where a registry's entries come from (`entries` of a common file).
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Entries {
    /// resource | array | single
    #[serde(default)]
    pub kind: String,
    #[serde(default)]
    pub resource_type: String,
    /// kind array: the member holding the entries
    #[serde(default)]
    pub array: String,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub guid: String,
    #[serde(default)]
    pub id: String,
    /// drop tables: "<component type>.<member>" (the templates that use the entry name it)
    #[serde(default)]
    pub name_from: String,
    /// creatures: the entries are the templates holding a component of one of these types (by type name without namespaces)
    #[serde(default)]
    pub with_component: Vec<String>,
    /// storage (dev.32 R3c): a Kiln trait by the components a template holds ({"container": ["InventorySetup"]})
    #[serde(default)]
    pub traits: std::collections::BTreeMap<String, Vec<String>>,
    /// The registry whose ids name these entries (templates for spawns, items for loot and stations).
    #[serde(default)]
    pub key: String,
    /// stations: with key "items", the member whose 32-bit item id names the entry (the item that builds it)
    #[serde(default)]
    pub key_member: String,
    /// kind arrays (randomLoot): the game sources of the entries, each the array member of every resource of its type
    #[serde(default)]
    pub sources: Vec<Source>,
    /// a source of kind arrays without an id member: the array whose elements point at the entries and name them
    #[serde(default)]
    pub used_by: Option<UsedBy>,
    /// the process the entries exist on: both (default), server or client (client-only step 1)
    #[serde(default = "both")]
    pub side: String,
}

fn both() -> String {
    "both".into()
}

/// One game source of a kind arrays registry (`entries.sources[]`).
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Source {
    #[serde(default)]
    pub resource_type: String,
    #[serde(default)]
    pub array: String,
    #[serde(default)]
    pub id: String,
    #[serde(default)]
    pub used_by: Option<UsedBy>,
    /// the process this source exists on (both, server, client)
    #[serde(default = "both")]
    pub side: String,
}

/// `usedBy`: the elements of `array` (a member of the source's resource) point at an entry by `index` and name it by `id`.
#[derive(Debug, Clone, Default, Deserialize)]
pub struct UsedBy {
    #[serde(default)]
    pub array: String,
    #[serde(default)]
    pub index: String,
    #[serde(default)]
    pub id: String,
}

impl RegFile {
    /// A kind arrays registry as one kind array registry per source (the rows are the same for every source); any other
    /// kind as itself.
    pub fn per_source(&self) -> Vec<RegFile> {
        if self.entries.kind != "arrays" {
            return vec![self.clone()];
        }
        self.entries
            .sources
            .iter()
            .map(|s| RegFile {
                registry: self.registry.clone(),
                entries: Entries {
                    kind: "array".into(),
                    resource_type: s.resource_type.clone(),
                    array: s.array.clone(),
                    id: s.id.clone(),
                    used_by: s.used_by.clone(),
                    side: s.side.clone(),
                    ..Default::default()
                },
                rows: self.rows.clone(),
            })
            .collect()
    }
}

/// One Kiln field's row.
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Row {
    #[serde(default)]
    pub paths: Vec<String>,
    #[serde(default)]
    pub conv: String,
    /// live | boot | none
    #[serde(default)]
    pub backend: String,
    #[serde(default)]
    pub formula: Option<String>,
    /// enum, flags, optionalEnum: Kiln name -> the game's name
    #[serde(default)]
    pub values: BTreeMap<String, String>,
    /// mapped (default) | unproven | unmapped
    #[serde(default)]
    pub state: Option<String>,
    /// why an unproven or unmapped row is not mapped, in Kiln words (players read it)
    #[serde(default)]
    pub reason: Option<String>,
    /// a hasComponent row's components a template must hold to be given its own (storage.craftingStock: an inventory)
    #[serde(default)]
    pub needs: Vec<String>,
    /// an impactConfig row's config: a Kiln name, "shown", "program", "0x<id>", or a member of it "0x<id>.<member>" (TM2: R3c's
    /// skills.amountPerLevel, whose reflection walk follows that member of the scaled kinds' types)
    #[serde(default)]
    pub config: String,
    /// attr-gear: an item field's tooltip row's number format (regmap "format": Normal, Percentage, Duration,
    /// DurationMilliseconds, Float); a tooltipRow row's raw value is the row's number in it
    #[serde(default)]
    pub format: Option<String>,
    /// the field's effective side in the schema (both, server, client; "" when the tree has no schema for it: both)
    #[serde(skip)]
    pub side: String,
    /// the field's effective joinedClient in the schema ("" when the tree has no schema for it: unknown)
    #[serde(skip)]
    pub joined_client: String,
}

impl Row {
    /// A client-local row: a field each player's own game authors (schema side client, joinedClient localOnly). It applies on
    /// the client only and is never compared at the join, so no server proof covers it: the mirror never marks it ok.
    pub fn client_local(&self) -> bool {
        self.side == "client" && self.joined_client == "localOnly"
    }

    /// The row maps the field onto members (mapped or unproven); an unmapped row has nothing to prove.
    pub fn has_mapping(&self) -> bool {
        self.state.as_deref() != Some("unmapped") && (!self.paths.is_empty() || self.kiln_valued())
    }

    /// A Kiln-valued row (G11b, items.toolWear; attr-gear, items.attackSpeed; dev.33.37, creatures.visibilityRange): no game
    /// member holds the value, a Kiln service does; it has no paths, no reflection to diff, and its one raw value is the
    /// service's own reading (regmap/README.md, regmap.h is_kiln_valued).
    pub fn kiln_valued(&self) -> bool {
        self.conv == "toolWear" || self.conv == "actionSpeed" || self.conv == "visibilityRange"
    }

    /// A write goes through a back-end (live: kiln.content's store at world load; boot: the boot generation; hook: a hooks
    /// registry's value, Kiln's own hook of the game's code, sampled in the boot generation).
    pub fn writable(&self) -> bool {
        self.backend == "live" || self.backend == "boot" || self.backend == "hook"
    }
}

/// One `regmap/common/<registry>.json`.
#[derive(Debug, Clone, Default, Deserialize)]
pub struct RegFile {
    #[serde(default)]
    pub registry: String,
    #[serde(default)]
    pub entries: Entries,
    #[serde(default)]
    pub rows: BTreeMap<String, Row>,
}

/// Every registry by name.
pub type RegMap = BTreeMap<String, RegFile>;

/// The stage's availability rule (native ir.h `side_available`): a source or field of `availability` applies on process
/// `process`; "" (no schema, or an offline caller without a side) and both apply everywhere.
pub fn available(availability: &str, process: &str) -> bool {
    process.is_empty() || availability.is_empty() || availability == "both" || availability == process
}

impl RegFile {
    /// The registry's entries exist on `side` (its source there; kind arrays: one of its sources).
    pub fn source_on(&self, side: &str) -> bool {
        available(&self.entries.side, side) && (self.entries.kind != "arrays" || self.entries.sources.iter().any(|s| available(&s.side, side)))
    }

    /// Row `field` applies on `side`: the source is there, the field is that side's (a list's leaf: its list too).
    pub fn applies_on(&self, field: &str, side: &str) -> bool {
        let Some(row) = self.rows.get(field) else { return false };
        self.source_on(side) && available(&row.side, side)
            && list_of(field).and_then(|l| self.rows.get(l)).is_none_or(|parent| available(&parent.side, side))
    }
}

/// What applies on `side`: the registries whose entries exist there, their sources there, and the rows whose fields are that
/// side's. Everything else is not applicable there (never judged, never a row of that side's record).
pub fn on_side(map: &RegMap, side: &str) -> RegMap {
    let mut out = RegMap::new();
    for (name, f) in map.iter().filter(|(_, f)| f.source_on(side)) {
        let mut g = f.clone();
        g.entries.sources.retain(|s| available(&s.side, side));
        g.rows.retain(|field, _| f.applies_on(field, side));
        out.insert(name.clone(), g);
    }
    out
}

/// Each field's effective (side, joinedClient) in one registry schema, as registrygen.py's `walk` gives them: a definitions
/// registry's `side` default (an instance or asset registry: both), a field's own else its parent's, a struct's fields and a
/// list's `of` (and its fields) inheriting both.
pub fn schema_applicability(doc: &serde_json::Value) -> BTreeMap<String, (String, String)> {
    use serde_json::Value;
    fn walk(fields: &Value, prefix: &str, side: &str, joined: Option<&str>, out: &mut BTreeMap<String, (String, String)>) {
        let Some(fields) = fields.as_object() else { return };
        for (key, spec) in fields {
            let path = format!("{prefix}{key}");
            let side = spec.get("side").and_then(Value::as_str).unwrap_or(side);
            let joined = spec.get("joinedClient").and_then(Value::as_str).or(joined);
            out.insert(path.clone(), (side.to_string(), joined.unwrap_or("unknown").to_string()));
            match spec.get("type").and_then(Value::as_str) {
                Some("struct") => walk(spec.get("fields").unwrap_or(&Value::Null), &format!("{path}."), side, joined, out),
                Some("list") => {
                    let of = spec.get("of").unwrap_or(&Value::Null);
                    let element_side = of.get("side").and_then(Value::as_str).unwrap_or(side);
                    let element_joined = of.get("joinedClient").and_then(Value::as_str).or(joined);
                    if of.get("type").and_then(Value::as_str) == Some("struct") {
                        walk(of.get("fields").unwrap_or(&Value::Null), &format!("{path}[]."), element_side, element_joined, out);
                    }
                }
                _ => {}
            }
        }
    }
    let definitions = doc.get("kind").and_then(Value::as_str).is_none_or(|k| k == "definitions");
    let root = if definitions { doc.get("side").and_then(Value::as_str).unwrap_or("both") } else { "both" };
    let mut out = BTreeMap::new();
    walk(doc.get("fields").unwrap_or(&Value::Null), "", root, None, &mut out);
    out
}

/// Each row's field side and joinedClient from the tree's schema (`<root>/schema/registry/<registry>.json`); a registry
/// without a schema file keeps "" (both, unknown).
pub fn apply_schema(map: &mut RegMap, root: &Path) -> Result<()> {
    for (name, f) in map.iter_mut() {
        let p = root.join("schema/registry").join(format!("{name}.json"));
        if !p.is_file() {
            continue;
        }
        let doc: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&p).with_context(|| format!("reading {}", p.display()))?)
            .with_context(|| format!("{} is not JSON", p.display()))?;
        let a = schema_applicability(&doc);
        for (field, row) in f.rows.iter_mut() {
            if let Some((side, joined)) = a.get(field) {
                row.side = side.clone();
                row.joined_client = joined.clone();
            }
        }
    }
    Ok(())
}

/// The list a field of list elements belongs to: `inputs[].count` -> `inputs`.
pub fn list_of(field: &str) -> Option<&str> {
    field.find("[]").map(|i| &field[..i])
}

pub fn parse(text: &str, fallback_name: &str) -> Result<RegFile> {
    let mut f: RegFile = serde_json::from_str(text)?;
    if f.registry.is_empty() {
        f.registry = fallback_name.to_string();
    }
    Ok(f)
}

/// The JSON files of `<tree or kiln folder>/regmap/common`, in name order.
fn common_files(root: &Path) -> Result<Vec<std::path::PathBuf>> {
    let dir = root.join("regmap/common");
    let mut files: Vec<_> = std::fs::read_dir(&dir)
        .with_context(|| format!("reading {}", dir.display()))?
        .flatten()
        .map(|e| e.path())
        // regular files only (a link followed), as kiln.content's load_dir (review3 N5)
        .filter(|p| p.extension().is_some_and(|x| x == "json") && p.is_file())
        .collect();
    files.sort();
    Ok(files)
}

/// `regmapDigest` of the proof's lab files: the mapping a run used, `<root>/regmap/common/*.json` (root: a Kiln tree or a
/// game's Kiln folder) as sha256 over "<file name>\n<sha256 of its bytes>\n" per file in name order. The build records
/// are left out: they are what the proof writes.
pub fn digest(root: &Path) -> Result<String> {
    let mut text = String::new();
    for f in common_files(root)? {
        let bytes = std::fs::read(&f).with_context(|| format!("reading {}", f.display()))?;
        let name = f.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
        text.push_str(&format!("{name}\n{}\n", kiln_manage::hash::sha256_hex(&bytes)));
    }
    Ok(kiln_manage::hash::sha256_hex(text.as_bytes()))
}

/// How two regmap/common folders differ (file names only in one, files whose bytes differ); empty when equal.
pub fn differences(a: &Path, b: &Path) -> Result<Vec<String>> {
    let names = |root: &Path| -> Result<BTreeMap<String, std::path::PathBuf>> {
        Ok(common_files(root)?.into_iter().map(|p| (p.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default(), p)).collect())
    };
    let (x, y) = (names(a)?, names(b)?);
    let mut out = Vec::new();
    for n in x.keys().chain(y.keys()).collect::<std::collections::BTreeSet<_>>() {
        match (x.get(n), y.get(n)) {
            (Some(_), None) => out.push(format!("{n} (only in the first)")),
            (None, Some(_)) => out.push(format!("{n} (only in the second)")),
            (Some(p), Some(q)) if std::fs::read(p)? != std::fs::read(q)? => out.push(format!("{n} (different bytes)")),
            _ => {}
        }
    }
    Ok(out)
}

/// `<tree>/regmap/common/*.json`, by registry, each row with its field's side and joinedClient from `<tree>/schema`.
pub fn load(tree: &Path) -> Result<RegMap> {
    let files = common_files(tree)?;
    let mut out = RegMap::new();
    for p in files {
        let stem = p.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
        let text = std::fs::read_to_string(&p).with_context(|| format!("reading {}", p.display()))?;
        let f = parse(&text, &stem).with_context(|| format!("{} is not a regmap file", p.display()))?;
        out.insert(f.registry.clone(), f);
    }
    apply_schema(&mut out, tree)?;
    Ok(out)
}

/// Every `<registry>.<field>` with its row, in name order.
pub fn qualified(map: &RegMap) -> Vec<(String, &RegFile, &str, &Row)> {
    let mut v = Vec::new();
    for (name, f) in map {
        for (field, row) in &f.rows {
            v.push((format!("{name}.{field}"), f, field.as_str(), row));
        }
    }
    v
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    /// The regmapDigest the synthetic lab files carry (the proof's mapping in unit tests).
    pub(crate) const DIGEST: &str = "d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1";

    #[test]
    fn the_digest_and_the_differences_cover_the_common_files_only() {
        let root = std::env::temp_dir().join(format!("kilnctl-regmap-digest-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let (a, b) = (root.join("tree"), root.join("game/kiln"));
        for d in [&a, &b] {
            std::fs::create_dir_all(d.join("regmap/common")).unwrap();
            std::fs::create_dir_all(d.join("regmap/server")).unwrap();
            std::fs::write(d.join("regmap/common/items.json"), "{\"rows\": {}}").unwrap();
            std::fs::write(d.join("regmap/common/loot.json"), "{}").unwrap();
        }
        std::fs::write(a.join("regmap/server/x.json"), "a record").unwrap();
        let want = kiln_manage::hash::sha256_hex(format!("items.json\n{}\nloot.json\n{}\n",
            kiln_manage::hash::sha256_hex(b"{\"rows\": {}}"), kiln_manage::hash::sha256_hex(b"{}")).as_bytes());
        // review3 N5: regular files only, as kiln.content (a folder named like a file is not part of it)
        std::fs::create_dir_all(a.join("regmap/common/folder.json")).unwrap();
        assert_eq!(digest(&a).unwrap(), want, "records are not part of it");
        assert_eq!(digest(&b).unwrap(), want);
        assert!(differences(&a, &b).unwrap().is_empty());
        std::fs::write(b.join("regmap/common/loot.json"), "{ }").unwrap();
        std::fs::write(b.join("regmap/common/drops.json"), "{}").unwrap();
        assert_ne!(digest(&b).unwrap(), want);
        assert_eq!(differences(&a, &b).unwrap(), ["drops.json (only in the second)", "loot.json (different bytes)"]);
        let _ = std::fs::remove_dir_all(&root);
    }

    /// A synthetic regmap (invented types and members, the shapes of the real files): a resource registry with a
    /// scalar, an enum, a formula and an unmapped row, and an array registry with a list and a field of its elements.
    pub(crate) fn sample() -> RegMap {
        let gadgets = r#"{"regmap": 1, "registry": "gadgets",
            "entries": {"kind": "resource", "resourceType": "demo::Gadget", "name": "label", "guid": "uid", "id": "num"},
            "rows": {
              "size":  {"paths": ["stackLimit"], "conv": "int", "read": "now", "backend": "live"},
              "tier":  {"paths": ["grade"], "conv": "enum", "read": "now", "backend": "live",
                        "values": {"low": "Low", "high": "High"}},
              "power": {"paths": ["hit.mod", "hit.pace", "range.min"], "conv": "formula", "formula": "gear.power",
                        "read": "now", "backend": "live"},
              "label": {"paths": ["hit.isSet"], "conv": "bool", "read": "now", "backend": "none"},
              "glow":  {"state": "unmapped", "reason": "not found yet"}}}"#;
        let plans = r#"{"regmap": 1, "registry": "plans",
            "entries": {"kind": "array", "resourceType": "demo::PlanBook", "array": "plans", "id": "planId"},
            "rows": {
              "parts":         {"paths": ["parts"], "conv": "list", "read": "now", "backend": "live"},
              "parts[].count": {"paths": ["amount"], "conv": "int", "read": "now", "backend": "live"},
              "cap":           {"paths": ["limit"], "conv": "int", "read": "restart", "backend": "boot"}}}"#;
        let mut m = RegMap::new();
        m.insert("gadgets".into(), parse(gadgets, "gadgets").unwrap());
        m.insert("plans".into(), parse(plans, "plans").unwrap());
        m
    }

    /// client-only step 3: registrygen.py's inheritance of side and joinedClient: the registry's default through structs and
    /// lists, a field's own and a list's `of` overriding it, an instance registry without the default.
    #[test]
    fn applicability_is_inherited_as_registrygen_walks_it() {
        let doc = serde_json::json!({"registry": "looks", "side": "client", "fields": {
            "fog": {"type": "struct", "joinedClient": "localOnly", "fields": {"density": {"type": "float"}, "shared": {"type": "float", "side": "both", "joinedClient": "restart"}}},
            "levels": {"type": "list", "joinedClient": "localOnly", "of": {"type": "struct", "fields": {"scale": {"type": "float"}}}},
            "marks": {"type": "list", "of": {"type": "struct", "side": "both", "joinedClient": "unknown", "fields": {"on": {"type": "bool"}}}},
            "plain": {"type": "int"}}});
        let a = schema_applicability(&doc);
        let at = |f: &str| a.get(f).map(|(s, j)| (s.as_str(), j.as_str())).unwrap_or_else(|| panic!("{f}: {a:?}"));
        assert_eq!(at("fog.density"), ("client", "localOnly"));
        assert_eq!(at("fog.shared"), ("both", "restart"));
        assert_eq!(at("levels"), ("client", "localOnly"));
        assert_eq!(at("levels[].scale"), ("client", "localOnly"), "a list's element leaves inherit through the list");
        assert_eq!(at("marks"), ("client", "unknown"));
        assert_eq!(at("marks[].on"), ("both", "unknown"), "a list's `of` overrides for its elements");
        assert_eq!(at("plain"), ("client", "unknown"), "the registry's default reaches every field");
        let mut inst = doc.clone();
        inst["kind"] = serde_json::json!("instance");
        assert_eq!(schema_applicability(&inst)["plain"].0, "both", "an instance registry's side is not a field default");
    }

    /// The Rust inheritance against registrygen's own output: every field of the generated native schema (schema.g.h) has the
    /// side and joinedClient kilnctl computes from schema/registry (a drift guard: registrygen.py is the one definition).
    #[test]
    fn applicability_matches_the_generated_schema_for_every_field() {
        let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../..");
        let header = std::fs::read_to_string(root.join("native/services/content/registry/schema.g.h")).unwrap();
        let quoted = |s: &str| -> Vec<String> { s.split('"').skip(1).step_by(2).map(str::to_string).collect() };
        let mut docs: BTreeMap<String, BTreeMap<String, (String, String)>> = BTreeMap::new();
        let mut n = 0;
        for line in header.lines().map(str::trim).filter(|l| l.starts_with("{0x") && l.contains("Side::")) {
            let q = quoted(line);
            let (registry, path, joined) = (&q[0], &q[1], q.last().unwrap());
            let side = line.split("Side::").nth(1).unwrap().split(|c: char| !c.is_alphanumeric()).next().unwrap().to_ascii_lowercase();
            let a = docs.entry(registry.clone()).or_insert_with(|| {
                let text = std::fs::read_to_string(root.join(format!("schema/registry/{registry}.json"))).unwrap();
                schema_applicability(&serde_json::from_str(&text).unwrap())
            });
            assert_eq!(a.get(path), Some(&(side.clone(), joined.clone())), "{registry}.{path}: schema.g.h says side {side}, joinedClient {joined}");
            n += 1;
        }
        assert!(n > 300, "the generated schema's fields were read ({n})");
        assert_eq!(docs["recipes"]["unlock"], ("client".to_string(), "localOnly".to_string()), "a client-local field of the shipped schema");
    }

    /// on_side keeps what applies on a process: a client-only source's registry, a client field's row, a kind arrays source and a
    /// list leaf whose list is the other side's are left out on the server; the client keeps them.
    #[test]
    fn on_side_keeps_the_rows_that_apply_there() {
        let mut m = sample();
        m.get_mut("plans").unwrap().entries.side = "client".into();
        let g = m.get_mut("gadgets").unwrap();
        g.rows.get_mut("size").unwrap().side = "client".into();
        g.rows.get_mut("size").unwrap().joined_client = "localOnly".into();
        g.rows.get_mut("tier").unwrap().side = "server".into();
        assert!(g.rows["size"].client_local() && !g.rows["tier"].client_local());
        let s = on_side(&m, "server");
        assert!(!s.contains_key("plans"), "a client-only source's registry");
        assert!(!s["gadgets"].rows.contains_key("size") && s["gadgets"].rows.contains_key("tier") && s["gadgets"].rows.contains_key("power"));
        let c = on_side(&m, "client");
        assert!(c.contains_key("plans") && c["plans"].rows.contains_key("parts[].count"));
        assert!(c["gadgets"].rows.contains_key("size") && !c["gadgets"].rows.contains_key("tier"));
        assert_eq!(on_side(&m, "").len(), 2, "an offline caller without a side keeps everything");
        // a list's leaf goes with its list; a kind arrays registry keeps the sources of its side
        let mut m = sample();
        m.get_mut("plans").unwrap().rows.get_mut("parts").unwrap().side = "client".into();
        assert!(!on_side(&m, "server")["plans"].rows.contains_key("parts[].count"));
        let arrays = parse(r#"{"registry": "drops", "entries": {"kind": "arrays", "sources": [
            {"resourceType": "demo::A", "array": "x", "id": "i", "side": "client"}, {"resourceType": "demo::B", "array": "y", "id": "i"}]},
            "rows": {"n": {"paths": ["n"], "conv": "int", "backend": "none"}}}"#, "drops").unwrap();
        let mut m = RegMap::new();
        m.insert("drops".into(), arrays);
        assert_eq!(on_side(&m, "server")["drops"].per_source().len(), 1);
        assert_eq!(on_side(&m, "client")["drops"].per_source().len(), 2);
        m.get_mut("drops").unwrap().entries.sources[1].side = "client".into();
        assert!(on_side(&m, "server").is_empty(), "no source of a kind arrays registry on the server");
    }

    #[test]
    fn reads_rows_and_entries() {
        let m = sample();
        let g = &m["gadgets"];
        assert_eq!(g.entries.resource_type, "demo::Gadget");
        assert_eq!(g.rows["power"].formula.as_deref(), Some("gear.power"));
        assert_eq!(g.rows["tier"].values["high"], "High");
        assert!(g.rows["size"].writable() && !g.rows["label"].writable());
        assert!(!g.rows["glow"].has_mapping());
        assert_eq!(m["plans"].entries.array, "plans");
        assert_eq!(list_of("parts[].count"), Some("parts"));
        assert_eq!(list_of("cap"), None);
        let q: Vec<String> = qualified(&m).into_iter().map(|(q, ..)| q).collect();
        assert_eq!(q.first().map(String::as_str), Some("gadgets.glow"));
        assert_eq!(q.len(), 8);
    }

    #[test]
    fn loads_a_tree_and_names_a_file_by_its_stem() {
        let root = std::env::temp_dir().join(format!("kilnctl-regmap-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(root.join("regmap/common")).unwrap();
        std::fs::write(root.join("regmap/common/things.json"), r#"{"regmap": 1, "rows": {"a": {"paths": ["x"], "conv": "int"}}}"#).unwrap();
        std::fs::write(root.join("regmap/common/notes.txt"), "not json").unwrap();
        let m = load(&root).unwrap();
        assert_eq!(m.keys().collect::<Vec<_>>(), ["things"]);
        assert_eq!(m["things"].rows["a"].paths, ["x"]);
        std::fs::write(root.join("regmap/common/bad.json"), "{").unwrap();
        assert!(load(&root).is_err());
        let _ = std::fs::remove_dir_all(&root);
    }
}
