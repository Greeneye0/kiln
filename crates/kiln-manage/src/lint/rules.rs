//! The checks beyond the schemas: definitions and references across files and mods, the manifest against the
//! content, assets, cook recipes, natives, schematics and licences. Each finding carries a code of codes.rs.

use super::catalog::{Catalog, parse_id};
use super::json::{Node, ptr_seg};
use super::schema::Annot;
use super::{Diagnostic, Fix, LFile, LMod, Linter, Severity, Span, TextEdit, codes, display, suggest};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};

// ------------------------------------------------------------------------------------------------- helpers ----

/// The GUID's 16 bytes in the game's resource-id order (.NET Guid.ToByteArray()).
pub fn guid_bytes(s: &str) -> Option<[u8; 16]> {
    let hex: String = s.chars().filter(|c| *c != '-' && *c != '{' && *c != '}').collect();
    if hex.len() != 32 || !hex.bytes().all(|b| b.is_ascii_hexdigit()) {
        return None;
    }
    let mut b = [0u8; 16];
    for (i, x) in b.iter_mut().enumerate() {
        *x = u8::from_str_radix(&hex[i * 2..i * 2 + 2], 16).ok()?;
    }
    Some([b[3], b[2], b[1], b[0], b[5], b[4], b[7], b[6], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]])
}

pub fn fnv1a(b: &[u8]) -> u32 {
    let mut h: u32 = 0x811c9dc5;
    for x in b {
        h ^= u32::from(*x);
        h = h.wrapping_mul(0x01000193);
    }
    h
}

/// The id the game (and Kiln) give a definition: FNV-1a over the GUID's bytes.
pub fn id_of_guid(s: &str) -> Option<u32> {
    guid_bytes(s).map(|b| fnv1a(&b))
}

fn is_guid(s: &str) -> bool {
    let b = s.as_bytes();
    b.len() == 36 && [8, 13, 18, 23].iter().all(|&i| b[i] == b'-') && b.iter().enumerate().all(|(i, c)| [8, 13, 18, 23].contains(&i) || c.is_ascii_hexdigit())
}

fn quote(s: &str) -> String {
    serde_json::to_string(s).unwrap_or_else(|_| format!("\"{s}\""))
}

/// Reads the JSON header out of a .kschem file: (start, end) byte range, or the problem.
pub fn kschem_header(b: &[u8]) -> Result<(usize, usize), (Span, String)> {
    const MAGIC: &[u8] = b"KSCHEM\r\n";
    let u32_at = |o: usize| b.get(o..o + 4).map(|x| u32::from_le_bytes([x[0], x[1], x[2], x[3]]));
    if !b.starts_with(MAGIC) {
        return Err((Span::new(0, b.len().min(8)), "not a .kschem file (the magic KSCHEM\\r\\n is missing)".into()));
    }
    let v = u32_at(8).ok_or((Span::new(8, b.len()), "cut short before the version".to_string()))?;
    if v != 1 {
        return Err((Span::new(8, 12), format!(".kschem version {v} (this Kiln reads 1)")));
    }
    let h = u32_at(12).ok_or((Span::new(12, b.len()), "cut short before the header length".to_string()))? as usize;
    if h > 64 << 20 || 16 + h > b.len() {
        return Err((Span::new(12, 16), format!("header length {h} runs past the end of the file ({} bytes)", b.len())));
    }
    let c = u32_at(16 + h).ok_or((Span::new(16 + h, b.len()), "cut short before the cell data length".to_string()))? as usize;
    if 20 + h + c > b.len() {
        return Err((Span::new(16 + h, 20 + h), format!("cell data length {c} runs past the end of the file")));
    }
    Ok((16, 16 + h))
}

struct Out<'a> {
    diags: Vec<Diagnostic>,
    mods: &'a [LMod],
    vfx_copies: HashMap<String, &'a str>,
}

impl<'a> Out<'a> {
    fn copied_vfx(&self, m: &LMod, name: &str) -> Option<&'a str> {
        if self.vfx_copies.is_empty() {
            return None;
        }
        let guid = name.strip_prefix("game:").unwrap_or(name);
        if is_guid(guid) {
            self.vfx_copies.get(&guid.to_ascii_lowercase())
        } else if name.contains(':') {
            self.vfx_copies.get(name)
        } else {
            self.vfx_copies.get(&format!("{}:{name}", m.id.as_deref()?))
        }.copied()
    }

    fn push(&mut self, d: Diagnostic) {
        self.diags.push(d);
    }
}

fn manifest_root(m: &LMod) -> Option<&Node> {
    m.manifest().and_then(|f| f.root.as_ref())
}

/// side and clients as Kiln reads them (defaults from side).
fn side_clients(m: &LMod) -> (String, String, bool) {
    let r = manifest_root(m);
    let default_side = if m.native { "client" } else { "server" };
    let side = r.and_then(|r| r.str_of("side")).unwrap_or(default_side).to_string();
    let explicit = r.and_then(|r| r.str_of("clients"));
    let clients = explicit.map(str::to_string).unwrap_or_else(|| if side == "server" { "none".into() } else { "mod".into() });
    (side, clients, explicit.is_some())
}

fn deps_of(m: &LMod) -> HashSet<String> {
    let mut s = HashSet::new();
    let Some(r) = manifest_root(m) else { return s };
    if let Some(d) = r.get("dependencies") {
        if let Some(o) = d.as_object() {
            s.extend(o.iter().map(|x| x.key.clone()));
        }
        for e in d.as_array().into_iter().flatten() {
            if let Some(id) = e.str_of("id") {
                s.insert(id.to_string());
            }
        }
    }
    for k in ["loadAfter", "requires", "after"] {
        for e in r.get(k).and_then(Node::as_array).into_iter().flatten() {
            if let Some(id) = e.as_str() {
                s.insert(id.to_string());
            }
        }
    }
    s
}

// ------------------------------------------------------------------------------------------------- entry ----

pub(crate) fn run(l: &mut Linter) {
    let schema_errors: HashSet<String> = l.diags.iter().filter(|d| d.severity == Severity::Error && (d.code.starts_with("KL0") || d.code.starts_with("KL1"))).map(|d| d.file.clone()).collect();
    // where those errors are, for a rule that asks which definitions are valid
    let schema_spans: Vec<(String, Span)> = l.diags.iter().filter(|d| d.severity == Severity::Error && schema_errors.contains(&d.file)).map(|d| (d.file.clone(), d.span)).collect();
    let mut out = Out { diags: vec![], mods: &l.mods, vfx_copies: vfx_copies(&l.mods) };
    let cat = l.catalog.as_ref();
    let defs = Defs::collect(&l.mods);
    let code = Code::collect(&l.mods);
    let mut skipped_refs = 0usize;
    for (mi, m) in l.mods.iter().enumerate() {
        if !m.report {
            continue;
        }
        manifest_rules(&mut out, m, &defs, mi);
        manifest_reader(&mut out, m, &schema_errors);
        mod_icon(&mut out, m);
        for f in &m.files {
            skipped_refs += refs(&mut out, m, mi, f, cat, &defs, &code);
            files(&mut out, Some(m), f);
            skipped_refs += fields(&mut out, m, f, cat, &defs);
            match f.kind.as_str() {
                "assets" => assets(&mut out, m, f, cat),
                "cook" => cook(&mut out, m, f),
                "natives" => natives(&mut out, m, f),
                "schematic" => schematic(&mut out, f),
                "source" => { if let Ok(text) = std::str::from_utf8(&f.bytes) { out.diags.extend(super::package_paths::check(&f.display, text)); } },
                "skills" => skills(&mut out, f),
                "blocks" => { if let Some(root) = &f.root { block_relations(&mut out, &f.display, root, "", ""); } },
                _ => {}
            }
        }
        crafted_rolled(&mut out, m, cat);
        recipe_water(&mut out, m, cat);
        loot_slots_cap(&mut out, m);
        quests(&mut out, m);
        blocks(&mut out, m, &code, cat);
        resource_ids(&mut out, m, &schema_spans);
        ui_rows(&mut out, m);
        run_bindings(&mut out, m);
        leech_places(&mut out, m);
        perk_values(&mut out, m);
        skipped_refs += vfx(&mut out, m, cat);
        hook_modules(&mut out, m);
        surfaces(&mut out, m);
        quests_native(&mut out, m);
        mod_values(&mut out, &m.files.iter().filter(|f| f.kind == "mod-values").collect::<Vec<_>>(), Some(&m.root));
        licences(&mut out, m);
        locale_keys(&mut out, &mut l.texts, m);
        config_text_names(&mut out, m);
    }
    for f in &l.loose {
        let alone = LMod::empty();
        skipped_refs += refs(&mut out, &alone, usize::MAX, f, cat, &defs, &code);
        files(&mut out, None, f);
        match f.kind.as_str() {
            "cook" => cook(&mut out, &alone, f),
            "natives" => natives(&mut out, &alone, f),
            "schematic" => schematic(&mut out, f),
            "skills" => skills(&mut out, f),
            "mod-values" => mod_values(&mut out, &[f], None),
            "blocks" => { if let Some(root) = &f.root { block_relations(&mut out, &f.display, root, "", ""); } },
            _ => {}
        }
    }
    defs.check(&mut out, cat);
    profile(&mut out);
    data_conflicts(&mut out, cat);
    let first = l.mods.iter().find(|m| m.report).and_then(|m| m.manifest().or(m.files.first())).or(l.loose.first()).map(|f| f.display.clone());
    if let Some(file) = first {
        if let Some(p) = &l.catalog_problem {
            out.push(Diagnostic::new(&file, codes::CATALOG_BAD, Span::default(), &format!("the game-data catalog cannot be used: {p}")));
        }
        if cat.is_none() && skipped_refs > 0 {
            let hint = l.opts.no_catalog_hint.as_deref().unwrap_or("make one with `kiln catalog`, or pass --catalog");
            out.push(Diagnostic::new(&file, codes::NO_CATALOG, Span::default(), &format!(
                "no game-data catalog: {skipped_refs} reference(s) to the game's items, templates, ... were not checked ({hint})"
            )));
        }
    }
    let diags = out.diags;
    // a data-pack section a mod's code registers (Content.RegisterSection("x", ...)) is not unknown
    l.diags.retain(|d| {
        let section = d.pointer.as_deref().and_then(|p| p.strip_prefix('/')).filter(|p| !p.contains('/'));
        !(d.code == codes::UNKNOWN_KEY && d.schema.as_deref() == Some("content-pack.schema.json") && section.is_some_and(|s| code.mentions(s)))
    });
    l.diags.extend(diags);
}

impl LMod {
    fn empty() -> LMod {
        LMod { root: PathBuf::new(), display: String::new(), id: None, native: false, report: true, files: vec![] }
    }
}

// --------------------------------------------------------------------------------------------- definitions ----

#[derive(Clone)]
struct DefRec {
    m: usize,
    file: String,
    ns: String,
    value: String,
    span: Span,
}

/// Every GUID and name the mods define (Def / DefName annotations and block-made item names), with derived ids.
struct Defs {
    guids: Vec<DefRec>,
    names: Vec<DefRec>,
    /// ns -> name -> mods
    by_name: HashMap<String, HashMap<String, Vec<usize>>>,
    by_guid: HashMap<String, HashMap<String, Vec<usize>>>,
    by_id: HashMap<String, HashMap<u32, Vec<usize>>>,
    /// Every GUID a mod makes exist (definitions, assets.json resources, cook outputs): for "resources" references.
    resources: HashMap<String, Vec<usize>>,
    /// The ids of the linted mods: a dotted reference that starts with one names a mod's item (`<mod-id>.<block-key>`).
    mod_ids: HashSet<String>,
    /// Drop table ids added through `"registry": {"add": [{"registry": "drops", "entry": "add", "id": ...}]}` (lower-case -> mods).
    drop_adds: HashMap<String, Vec<usize>>,
}

/// GUID namespaces that share one id space at run time.
fn guid_group(ns: &str) -> &str {
    match ns {
        "templates" | "sequences" | "perks" | "buffs" => "gamedata",
        x => x,
    }
}

impl Defs {
    fn collect(mods: &[LMod]) -> Defs {
        let mut d = Defs { guids: vec![], names: vec![], by_name: HashMap::new(), by_guid: HashMap::new(), by_id: HashMap::new(), resources: HashMap::new(), mod_ids: mods.iter().filter_map(|m| m.id.clone()).collect(), drop_adds: HashMap::new() };
        for (mi, m) in mods.iter().enumerate() {
            for f in &m.files {
                for a in &f.annots {
                    match a {
                        Annot::Def { ns, value, span, .. } => {
                            let g = value.to_ascii_lowercase();
                            d.by_guid.entry(ns.clone()).or_default().entry(g.clone()).or_default().push(mi);
                            if let Some(id) = id_of_guid(&g) {
                                d.by_id.entry(ns.clone()).or_default().entry(id).or_default().push(mi);
                            }
                            d.resources.entry(g.clone()).or_default().push(mi);
                            d.guids.push(DefRec { m: mi, file: f.display.clone(), ns: ns.clone(), value: g, span: *span });
                        }
                        Annot::DefName { ns, value, span, .. } => {
                            d.by_name.entry(ns.clone()).or_default().entry(value.clone()).or_default().push(mi);
                            d.names.push(DefRec { m: mi, file: f.display.clone(), ns: ns.clone(), value: value.clone(), span: *span });
                        }
                        _ => {}
                    }
                }
                // resources a mod serves or cooks
                if let Some(r) = &f.root {
                    match f.kind.as_str() {
                        "assets" => {
                            for e in r.get("entries").and_then(Node::as_array).into_iter().flatten() {
                                if let Some(g) = e.str_of("guid") {
                                    d.resources.entry(g.to_ascii_lowercase()).or_default().push(mi);
                                }
                            }
                        }
                        "cook" => {
                            for s in r.get("steps").and_then(Node::as_array).into_iter().flatten() {
                                if let Some(g) = s.str_of("guid").filter(|g| is_guid(g)) {
                                    d.resources.entry(g.to_ascii_lowercase()).or_default().push(mi);
                                }
                            }
                        }
                        "content" => {
                            for e in r.pointer("/registry/add").and_then(Node::as_array).into_iter().flatten() {
                                if e.str_of("registry") == Some("drops")
                                    && e.str_of("entry") == Some("add")
                                    && let Some(id) = e.str_of("id")
                                {
                                    d.drop_adds.entry(id.to_ascii_lowercase()).or_default().push(mi);
                                }
                            }
                        }
                        _ => {}
                    }
                }
            }
        }
        for r in block_item_names(mods) {
            d.by_name.entry(r.ns.clone()).or_default().entry(r.value.clone()).or_default().push(r.m);
            d.names.push(r);
        }
        // A PerkBlock (blocks/*.json "perks") is a perk clone of its mod: kitbash "perks" names it by its GUID, by its block
        // name (own mod), "<mod>:<name>" or its clone name "<mod>.<name>" (0.2.0-dev.32.37). Only indexed: the blocks rules
        // check the blocks themselves.
        for (mi, names, guid) in block_perks(mods) {
            for n in names {
                d.by_name.entry("perks".into()).or_default().entry(n).or_default().push(mi);
            }
            if let Some(id) = id_of_guid(&guid) {
                d.by_id.entry("perks".into()).or_default().entry(id).or_default().push(mi);
            }
            d.by_guid.entry("perks".into()).or_default().entry(guid).or_default().push(mi);
        }
        d
    }

    fn check(&self, out: &mut Out, cat: Option<&Catalog>) {
        // GUIDs: twice in a mod, in two mods, the game's own, id collisions
        let mut seen: HashMap<(String, String), &DefRec> = HashMap::new();
        let mut ids: HashMap<(String, u32), &DefRec> = HashMap::new();
        for r in &self.guids {
            let reported = out.mods[r.m].report;
            let key = (guid_group(&r.ns).to_string(), r.value.clone());
            if let Some(first) = seen.get(&key) {
                if reported {
                    let (code, msg) = if first.m == r.m {
                        (codes::DUPLICATE_GUID, format!("GUID {} is defined twice in this mod (the later definition replaces the earlier one)", r.value))
                    } else {
                        (codes::PROFILE_DUPLICATE_GUID, format!("GUID {} is also defined by mod {}: one definition replaces the other", r.value, mod_name(out.mods, first.m)))
                    };
                    out.push(Diagnostic::new(&r.file, code, r.span, &msg).with_related(&first.file, first.span, "defined here first"));
                }
                continue;
            }
            seen.insert(key, r);
            if let Some(id) = id_of_guid(&r.value) {
                let k = (guid_group(&r.ns).to_string(), id);
                if let Some(first) = ids.get(&k) {
                    if reported && first.value != r.value {
                        out.push(
                            Diagnostic::new(&r.file, codes::ID_COLLISION, r.span, &format!("GUID {} hashes to id 0x{id:08x}, like {}: Kiln refuses the second one (pick a new GUID)", r.value, first.value))
                                .with_related(&first.file, first.span, "the other GUID"),
                        );
                    }
                } else {
                    ids.insert(k, r);
                }
                if reported
                    && let Some(s) = cat.and_then(|c| c.section(&r.ns))
                {
                    if s.guids.contains(&r.value) {
                        out.push(Diagnostic::new(&r.file, codes::GAME_GUID, r.span, &format!("GUID {} is the game's own {} (a definition needs a new GUID)", r.value, singular(&r.ns))));
                    } else if s.ids.contains(&id) {
                        out.push(Diagnostic::new(&r.file, codes::GAME_GUID, r.span, &format!("GUID {} hashes to id 0x{id:08x}, a game {}'s id: Kiln refuses it for every world (pick a new GUID)", r.value, singular(&r.ns))));
                    }
                }
            }
        }
        // names: twice, in two mods, the game's
        let mut seen: HashMap<(String, String), &DefRec> = HashMap::new();
        for r in &self.names {
            let reported = out.mods[r.m].report;
            let key = (r.ns.clone(), r.value.clone());
            if let Some(first) = seen.get(&key) {
                if reported {
                    let sev = if r.ns == "variants" { Severity::Warning } else { Severity::Error };
                    let (code, msg) = if first.m == r.m {
                        (codes::DUPLICATE_NAME, format!("{} \"{}\" is defined twice in this mod", name_kind(&r.ns), r.value))
                    } else {
                        (codes::PROFILE_DUPLICATE_NAME, format!("{} \"{}\" is also defined by mod {}", name_kind(&r.ns), r.value, mod_name(out.mods, first.m)))
                    };
                    out.push(Diagnostic::new(&r.file, code, r.span, &msg).severity(sev).with_related(&first.file, first.span, "defined here first"));
                }
                continue;
            }
            seen.insert(key, r);
            if reported
                && let Some(s) = cat.and_then(|c| c.section(&r.ns))
                && s.names.contains(&r.value)
            {
                let sev = if matches!(r.ns.as_str(), "items" | "recipes") { Severity::Error } else { Severity::Warning };
                out.push(
                    Diagnostic::new(&r.file, codes::GAME_NAME, r.span, &format!("\"{}\" is the name of a game {}: {}", r.value, singular(&r.ns), if sev == Severity::Error { "Kiln refuses the definition (use a prefix of your own, e.g. MyMod_...)" } else { "selectors that name it become ambiguous" }))
                        .severity(sev),
                );
            }
        }
    }
}

/// The sections of blocks/*.json whose blocks are an item "<mod>.<name>" (a terrain material when it is placeable, a terrain brush once a tool has it).
const ITEM_SECTIONS: [&str; 21] = ["spells", "weapons", "items", "wands", "armor", "stations", "props", "cosmetics", "containers", "doors", "beds", "seats", "blueprints", "scaledShapes", "hair", "beards", "bodyParts", "buildingMaterials", "terrainMaterials", "buildingTools", "terrainBrushes"];

/// The item debug names emitted by Kiln.Blocks' Compiler, Items/Draft and Tools/ToolCompiler. Display names and Was
/// do not change these names: Was keeps the GUID, but the current block key is still the item's debug name.
fn block_item_names(mods: &[LMod]) -> Vec<DefRec> {
    // A terrain brush is only a part until a building tool owns it (possibly a tool in another linted mod).
    let mut brushes = HashSet::new();
    for m in mods {
        let Some(id) = m.id.as_deref() else { continue };
        for f in m.files.iter().filter(|f| f.kind == "blocks") {
            for tool in f.root.as_ref().and_then(|r| r.get("buildingTools")).and_then(Node::as_object).into_iter().flatten() {
                for brush in tool.value.get("brushes").and_then(Node::as_array).into_iter().flatten().filter_map(Node::as_str) {
                    let (owner, key) = brush.split_once(':').unwrap_or((id, brush));
                    brushes.insert((owner.to_string(), key.to_string()));
                }
            }
        }
    }
    let mut names = Vec::new();
    for (mi, m) in mods.iter().enumerate() {
        let Some(id) = m.id.as_deref() else { continue };
        // A block key defined twice is the blocks rule's KL305 (which_stays says what it comes to): one item, one finding.
        let mut keys = HashSet::new();
        for f in m.files.iter().filter(|f| f.kind == "blocks") {
            let Some(root) = &f.root else { continue };
            for section in ITEM_SECTIONS.into_iter().chain(["abilities"]) {
                for b in root.get(section).and_then(Node::as_object).into_iter().flatten() {
                    if b.value.as_object().is_none() { continue; }
                    if section == "terrainMaterials" && b.value.get("placeable").and_then(Node::as_bool) != Some(true) { continue; }
                    if section == "terrainBrushes" && !brushes.contains(&(id.to_string(), b.key.clone())) { continue; }
                    // AbilityCompiler defines an ItemBlock called "<ability>.item" only when Item is present.
                    let suffix = if section == "abilities" {
                        if b.value.get("item").and_then(Node::as_object).is_none() { continue; }
                        ".item"
                    } else { "" };
                    if !keys.insert(b.key.clone()) { continue; }
                    names.push(DefRec { m: mi, file: f.display.clone(), ns: "items".into(), value: format!("{id}.{}{suffix}", b.key), span: b.key_span });
                }
            }
        }
    }
    names
}

/// The PerkBlocks of the linted mods: (mod, the names a kitbash "perks" entry may give it, its GUID as Kiln.Blocks derives it).
fn block_perks(mods: &[LMod]) -> Vec<(usize, Vec<String>, String)> {
    let mut out = Vec::new();
    for (mi, m) in mods.iter().enumerate() {
        let Some(id) = m.id.as_deref() else { continue };
        for f in m.files.iter().filter(|f| f.kind == "blocks") {
            for b in f.root.as_ref().and_then(|r| r.get("perks")).and_then(Node::as_object).into_iter().flatten() {
                if b.value.as_object().is_none() {
                    continue;
                }
                let key = b.value.str_of("was").unwrap_or(b.key.as_str());
                out.push((mi, vec![b.key.clone(), format!("{id}:{}", b.key), format!("{id}.{}", b.key)], block_guid(id, "perk", key)));
            }
        }
    }
    out
}

/// Kiln.Blocks' BlockIds.Derive: UUIDv5 (SHA-1) of "<mod>:<kind>:<name>" in Kiln's namespace, as GUID text.
pub fn block_guid(m: &str, kind: &str, name: &str) -> String {
    const NS: [u8; 16] = [0x6f, 0x6d, 0x2a, 0x44, 0x53, 0xc1, 0x5c, 0x52, 0x9d, 0x51, 0x0a, 0x3c, 0x6e, 0x1f, 0x2b, 0x77];
    let mut data = NS.to_vec();
    data.extend_from_slice(format!("{m}:{kind}:{name}").as_bytes());
    let mut h = sha1(&data);
    h[6] = (h[6] & 0x0f) | 0x50;
    h[8] = (h[8] & 0x3f) | 0x80;
    let x = |r: std::ops::Range<usize>| h[r].iter().map(|b| format!("{b:02x}")).collect::<String>();
    format!("{}-{}-{}-{}-{}", x(0..4), x(4..6), x(6..8), x(8..10), x(10..16))
}

fn sha1(data: &[u8]) -> [u8; 20] {
    let mut h: [u32; 5] = [0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476, 0xc3d2e1f0];
    let mut msg = data.to_vec();
    let bits = (data.len() as u64).wrapping_mul(8);
    msg.push(0x80);
    while msg.len() % 64 != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bits.to_be_bytes());
    for chunk in msg.chunks(64) {
        let mut w = [0u32; 80];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([chunk[i * 4], chunk[i * 4 + 1], chunk[i * 4 + 2], chunk[i * 4 + 3]]);
        }
        for i in 16..80 {
            w[i] = (w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16]).rotate_left(1);
        }
        let (mut a, mut b, mut c, mut d, mut e) = (h[0], h[1], h[2], h[3], h[4]);
        for (i, wi) in w.iter().enumerate() {
            let (f, k) = match i {
                0..=19 => ((b & c) | (!b & d), 0x5a827999),
                20..=39 => (b ^ c ^ d, 0x6ed9eba1),
                40..=59 => ((b & c) | (b & d) | (c & d), 0x8f1bbcdc),
                _ => (b ^ c ^ d, 0xca62c1d6),
            };
            let t = a.rotate_left(5).wrapping_add(f).wrapping_add(e).wrapping_add(k).wrapping_add(*wi);
            e = d;
            d = c;
            c = b.rotate_left(30);
            b = a;
            a = t;
        }
        for (x, y) in h.iter_mut().zip([a, b, c, d, e]) {
            *x = x.wrapping_add(y);
        }
    }
    let mut out = [0u8; 20];
    for (i, x) in h.iter().enumerate() {
        out[i * 4..i * 4 + 4].copy_from_slice(&x.to_be_bytes());
    }
    out
}

/// KL406: a recipe makes an item that rolls its rarity or level. The game's recipe tooltip shows `rarity` and the lowest
/// level; a craft passes neither to the game, so such an item comes out different (docs/re/items.md section 10). New items
/// are fixed by default, so this finds the opt-ins and the game's own loot weapons. Code definitions: kiln.log at run time.
fn crafted_rolled(out: &mut Out, m: &LMod, cat: Option<&Catalog>) {
    let content: Vec<&LFile> = m.files.iter().filter(|f| f.kind == "content").collect();
    let mut rolled: HashMap<String, String> = HashMap::new();
    let mut fixed_rule: HashSet<String> = HashSet::new();
    for f in &content {
        let Some(r) = &f.root else { continue };
        for it in r.pointer("/items/add").and_then(Node::as_array).into_iter().flatten() {
            let Some(name) = it.str_of("name") else { continue };
            let fields = it.get("fields");
            let num = |k: &str| fields.and_then(|x| x.get(k)).and_then(Node::as_f64);
            let mut why = vec![];
            if it.get("rolledLoot").and_then(Node::as_bool) == Some(true) {
                why.push("\"rolledLoot\": true");
            }
            if fields.and_then(|x| x.get("generateRarity")).and_then(Node::as_bool) == Some(true) {
                why.push("\"generateRarity\": true");
            }
            if let Some(hi) = num("itemLevelRange.maxLevel")
                && num("itemLevelRange.minLevel") != Some(hi)
            {
                why.push("a level range");
            }
            if !why.is_empty() {
                rolled.insert(name.to_ascii_lowercase(), why.join(", "));
            }
        }
        // a rule that turns a game item's rolling off answers the warning
        for mem in r.get("items").and_then(Node::as_object).into_iter().flatten() {
            if mem.value.get("generateRarity").and_then(Node::as_bool) == Some(false) {
                fixed_rule.insert(mem.key.to_ascii_lowercase());
            }
        }
    }
    let game = cat.and_then(|c| c.section("items"));
    for f in &content {
        let Some(r) = &f.root else { continue };
        let mut recipes: Vec<(String, &[Node])> = vec![];
        for rec in r.pointer("/recipes/add").and_then(Node::as_array).into_iter().flatten() {
            if let Some(outs) = rec.get("outputs").and_then(Node::as_array) {
                recipes.push((rec.str_of("name").unwrap_or("?").to_string(), outs));
            }
        }
        for mem in r.get("recipes").and_then(Node::as_object).into_iter().flatten() {
            if let Some(outs) = mem.value.get("outputs").and_then(Node::as_array) {
                recipes.push((mem.key.clone(), outs));
            }
        }
        for (recipe, outs) in recipes {
            for o in outs {
                let Some(item) = o.get("item").filter(|i| i.as_str().is_some()) else { continue };
                let name = item.as_str().unwrap_or("");
                let lower = name.to_ascii_lowercase();
                if fixed_rule.contains(&lower) {
                    continue;
                }
                let msg = if let Some(why) = rolled.get(&lower) {
                    format!("recipe \"{recipe}\" makes \"{name}\", which rolls ({why}): a craft comes out as the lowest allowed rarity or a random level while the recipe tooltip shows its rarity and lowest level; remove that for a fixed item")
                } else if game.is_some_and(|g| g.generated_rarity.contains(name)) {
                    format!("recipe \"{recipe}\" makes the game's loot item \"{name}\", which keeps generateRarity: a craft comes out as the lowest allowed rarity at a random level; add a new item based on it (fixed by default), or a rule with \"generateRarity\": false and one level")
                } else {
                    continue;
                };
                out.push(Diagnostic::new(&f.display, codes::CRAFTED_ROLLED, item.span, &msg));
            }
        }
    }
}

/// The slots nearly every container that rolls random loot holds (docs/re/content.md 8.4a: 275 of the 312 game templates with a slots
/// count; the others hold 4, 10, 12 or 16 to 104, mostly the players' own chests, which roll nothing). kiln lint has no per-container slot count, so KL409 judges against this one and says so.
const LOOT_SLOTS: f64 = 8.0;

/// KL409: a container's random item count (`loot.slots.min`, the storage registry's for a loot chest or loot container, the creatures'
/// for what a creature's death leaves) above the slots the container holds. The game then gives the container **no** random items at
/// all, never a clamped few, so a pack that raises it past 8 (or whose relative change has a floor above 8) can empty the containers.
/// An information, never a refusal: Kiln sets no limit of its own, a few containers hold more than 8, and a relative change without a
/// floor (`mul`, `add`) cannot be judged without the game's values (`mul` with a `max` of 8 is the way to double safely).
fn loot_slots_cap(out: &mut Out, m: &LMod) {
    for f in m.files.iter().filter(|f| f.kind == "content") {
        let Some(section) = f.root.as_ref().and_then(|r| r.get("registry")) else { continue };
        for phase in ["add", "alter", "final"] {
            for (i, edit) in section.get(phase).and_then(Node::as_array).into_iter().flatten().enumerate() {
                let registry = edit.str_of("registry");
                if !matches!(registry, Some("storage" | "creatures")) || edit.str_of("field") != Some("loot.slots.min") {
                    continue;
                }
                let Some(op) = edit.get("op") else { continue };
                // the value the edit leaves at least: a number sets it; an object's own floor (min), unless its ceiling (max) is
                // at or under the slots; set stands for the number it sets
                let (floor, at) = match op.as_f64() {
                    Some(n) => (n, op),
                    None => {
                        if op.get("max").and_then(Node::as_f64).is_some_and(|c| c <= LOOT_SLOTS) {
                            continue;
                        }
                        let only_set = op.as_object().is_some_and(|o| o.len() == 1);
                        match (op.get("set").filter(|_| only_set).and_then(Node::as_f64), op.get("min").and_then(Node::as_f64)) {
                            (Some(n), _) => (n, op.get("set").unwrap_or(op)),
                            (None, Some(n)) => (n, op.get("min").unwrap_or(op)),
                            _ => continue,
                        }
                    }
                };
                if floor <= LOOT_SLOTS {
                    continue;
                }
                let what = if registry == Some("creatures") {
                    "the container a creature leaves when it dies holds"
                } else {
                    "nearly every loot chest and loot container holds"
                };
                out.push(
                    Diagnostic::new(&f.display, codes::LOOT_SLOTS_CAP, at.span, &format!(
                        "{}.loot.slots.min can be {floor}, more than the 8 slots {what}. A container whose minimum is above its slot count gives no random items at all. Keep the minimum at 8 or under, or give a relative change a ceiling (\"max\": 8). kiln lint cannot tell which containers hold more than 8",
                        registry.unwrap_or_default()
                    ))
                    .pointer(&format!("/registry/{phase}/{i}/op")),
                );
            }
        }
    }
}

/// KL408: a recipe's water. An input naming the game's old Water canteen item ([`crate::catalog::STATION_WATER`]) takes
/// that item, never the station's tank: the recipe's water is `"water"` (a definition) or `"waterCharges"` (a change
/// to a recipe). Water at a factory station without a tank, or more than its tank holds, never lets a craft start
/// (docs/re/stations.md section 3.6). The station: a definition's `"0x<workshop id>"`, or the workshop of the game
/// recipe it names as its station or base (needs the catalog); a crafting menu takes water from the crafter and the base.
fn recipe_water(out: &mut Out, m: &LMod, cat: Option<&Catalog>) {
    use crate::catalog::{STATION_WATER, StationWater, station_water};
    let workshop_of = |recipe: &str| cat.and_then(|c| c.recipe_workshops.get(&recipe.to_ascii_lowercase()).copied());
    for f in m.files.iter().filter(|f| f.kind == "content") {
        let Some(r) = &f.root else { continue };
        // (recipe, its inputs, its water node, the key that holds the water, its workshop)
        let mut recipes: Vec<(String, Option<&[Node]>, Option<&Node>, &str, Option<u32>)> = vec![];
        for rec in r.pointer("/recipes/add").and_then(Node::as_array).into_iter().flatten() {
            let station = rec.str_of("station").unwrap_or("");
            let ws = if station.starts_with("0x") || station.starts_with("0X") {
                parse_id(station)
            } else if station.is_empty() || station.eq_ignore_ascii_case("hand") || station.eq_ignore_ascii_case("gem-forge") || station.eq_ignore_ascii_case("player") || station.starts_with("workshop:") {
                if station.is_empty() { rec.str_of("base").and_then(workshop_of) } else { None }
            } else {
                workshop_of(station)
            };
            recipes.push((rec.str_of("name").unwrap_or("?").to_string(), rec.get("inputs").and_then(Node::as_array), rec.get("water"), "water", ws));
        }
        for mem in r.get("recipes").and_then(Node::as_object).into_iter().flatten() {
            if mem.key == "add" {
                continue;
            }
            let ws = if mem.key.contains(['*', '?']) { None } else { workshop_of(&mem.key) };
            recipes.push((mem.key.clone(), mem.value.get("inputs").and_then(Node::as_array), mem.value.get("waterCharges"), "waterCharges", ws));
        }
        for (recipe, inputs, water, key, ws) in recipes {
            for s in inputs.into_iter().flatten() {
                // an item names it in any case (as crafted_rolled reads names); an item with a category picks the category, not the item
                let Some(item) = s.get("item").filter(|i| i.as_str().is_some_and(|n| n.eq_ignore_ascii_case(STATION_WATER))) else { continue };
                if s.get("category").is_some() {
                    continue;
                }
                let count = s.get("count").and_then(Node::as_f64).unwrap_or(1.0);
                out.push(Diagnostic::new(&f.display, codes::RECIPE_WATER, item.span, &format!(
                    "recipe \"{recipe}\" takes \"{STATION_WATER}\", the game's old Water canteen item, as an ingredient: a craft takes {count} of that item, never water from the station's tank. For the station's tank water, remove this input and give the recipe \"{key}\": {count} (water charges a craft)"
                )));
            }
            let Some(w) = water else { continue };
            let Some(n) = w.as_f64().filter(|n| *n > 0.0) else { continue };
            match ws.map(station_water) {
                Some(StationWater::NoTank { name }) => out.push(Diagnostic::new(&f.display, codes::RECIPE_WATER, w.span, &format!(
                    "recipe \"{recipe}\" needs {n} water a craft at the {name}, which has no water tank: the station never starts it (it takes a recipe's water from its own tank only). Stations with a tank: {}; or leave the water out",
                    crate::catalog::TANK_STATIONS.iter().map(|s| s.2).collect::<Vec<_>>().join(", ")
                ))),
                Some(StationWater::Tank { charges, name }) if n > f64::from(charges) => out.push(Diagnostic::new(&f.display, codes::RECIPE_WATER, w.span, &format!(
                    "recipe \"{recipe}\" needs {n} water a craft, more than the {name}'s tank holds ({charges}): the station never starts it"
                ))),
                _ => {}
            }
        }
    }
}

fn singular(ns: &str) -> &str {
    match ns {
        "items" => "item",
        "recipes" => "recipe",
        "templates" => "template",
        "sequences" => "sequence",
        "perks" => "perk",
        "buffs" => "buff",
        "resources" => "resource",
        "variants" => "variant",
        "natives" => "native",
        "skillNodes" => "skill-tree node",
        "talentTrees" => "talent tree",
        "drops" => "drop table",
        "skills" => "skill node",
        "arsenals" => "arsenal",
        "workshops" => "workshop",
        "itemCategories" => "item category",
        "loot" => "random-loot item",
        x => x,
    }
}

fn name_kind(ns: &str) -> String {
    match ns {
        "variants" => "variant id".into(),
        "natives" => "native".into(),
        x => format!("{} name", singular(x)),
    }
}

fn mod_name(mods: &[LMod], i: usize) -> String {
    mods.get(i).map(|m| m.id.clone().unwrap_or_else(|| m.display.clone())).unwrap_or_default()
}

/// What the mods' code may define: the text of their C# sources and the UTF-16 strings of their assemblies. A name
/// that only code registers (Content.Items.Register(...)) is not reported as unknown.
struct Code {
    sources: String,
    assemblies: Vec<Vec<u8>>,
    /// The mods have code, also where it isn't read here: a big DLL, another language, a project that compiles files of another folder.
    any: bool,
}

impl Code {
    fn collect(mods: &[LMod]) -> Code {
        let mut c = Code { sources: String::new(), assemblies: vec![], any: false };
        for m in mods {
            let mut all = Vec::new();
            walk_files(&m.root, 0, &mut all);
            for p in all {
                let ext = p.extension().and_then(|x| x.to_str()).map(str::to_ascii_lowercase);
                c.any |= match ext.as_deref() {
                    Some("cs" | "fs" | "vb" | "dll") => true,
                    Some("csproj" | "fsproj" | "vbproj" | "props" | "targets") => {
                        std::fs::read_to_string(&p).map_or(true, |t| ["<Compile", "<ProjectReference", "<Reference", "<Import"].iter().any(|x| t.contains(x)))
                    }
                    _ => false,
                };
                match ext.as_deref() {
                    Some("cs") => {
                        if let Ok(t) = std::fs::read_to_string(&p) {
                            c.sources.push_str(&t);
                            c.sources.push('\n');
                        }
                    }
                    Some("dll") if p.metadata().is_ok_and(|x| x.len() < 32 << 20) => {
                        if let Ok(b) = std::fs::read(&p) {
                            c.assemblies.push(b);
                        }
                    }
                    _ => {}
                }
            }
        }
        c
    }

    fn mentions(&self, name: &str) -> bool {
        if name.len() < 4 {
            return false;
        }
        if self.sources.contains(&format!("\"{name}\"")) {
            return true;
        }
        let w: Vec<u8> = name.encode_utf16().flat_map(u16::to_le_bytes).collect();
        self.assemblies.iter().any(|a| a.windows(w.len()).any(|x| x == w.as_slice()))
    }
}

// ------------------------------------------------------------------------------------------------- locales ----

/// The dotted keys of a locale file: `{ "shop": { "buy": "Buy" } }` is `shop.buy` (Kiln.Api's `ModLocale` flattens it the same way). Strings, numbers and
/// booleans are texts; anything else is not a text and ModLocale ignores it.
fn locale_flatten(members: &[super::json::Member], prefix: &str, keys: &mut Vec<(String, Span)>) {
    for mem in members {
        let key = if prefix.is_empty() { mem.key.clone() } else { format!("{prefix}.{}", mem.key) };
        match &mem.value.value {
            super::json::Value::Object(inner) => locale_flatten(inner, &key, keys),
            super::json::Value::String(_) | super::json::Value::Number(..) | super::json::Value::Bool(_) => keys.push((key, mem.key_span)),
            _ => {}
        }
    }
}

/// KL212 over one mod: the files of `locales/` (`<language>.json`, a mod's texts for `Mod.Text`) against the English one. A player whose language lacks a key
/// reads English for it, so a gap is a warning: a translation can be late, but it should be known. A key only a translation has is a hint (a typo, or the English
/// file forgot it). A settings text for every section (`config.*.enabled.name`) is a text for the sections' own keys too, and the other way round. A regional file (`pt-BR.json`) that sits beside its main language's (`pt.json`) only has to hold what differs: its gaps are the main file's too.
/// A settings text's key with `*` for its section (`config.*.enabled.name`, `config.server/*.enabled.name`) stands for `key` in any section: the same file
/// part (none: any file) and the same end after a dot.
fn star_covers(star: &str, key: &str) -> bool {
    let (Some(star), Some(key)) = (star.strip_prefix("config."), key.strip_prefix("config.")) else { return false };
    let split = |k: &'_ str| -> (Option<String>, String) { k.split_once('/').map_or((None, k.to_string()), |(f, p)| (Some(f.to_string()), p.to_string())) };
    let ((star_file, star_path), (file, path)) = (split(star), split(key));
    let Some(tail) = star_path.strip_prefix('*').filter(|t| t.starts_with('.')) else { return false };
    (star_file.is_none() || star_file == file) && path.len() > tail.len() && path.ends_with(tail)
}

fn locale_keys(out: &mut Out, texts: &mut HashMap<String, Vec<u8>>, m: &LMod) {
    if super::isolated() {
        return;
    }
    let Ok(rd) = std::fs::read_dir(m.root.join("locales")) else { return };
    let mut paths: Vec<PathBuf> = rd.flatten().map(|e| e.path()).filter(|p| p.is_file() && p.extension().is_some_and(|x| x.eq_ignore_ascii_case("json"))).collect();
    paths.sort();
    struct Loc {
        tag: String,
        display: String,
        root: Span,
        keys: Vec<(String, Span)>,
    }
    let mut locs: Vec<Loc> = vec![];
    for p in paths {
        let tag = p.file_stem().map(|s| s.to_string_lossy().to_lowercase().replace('_', "-")).unwrap_or_default();
        let Ok(bytes) = std::fs::read(&p) else { continue };
        let d = display(&p);
        texts.insert(d.clone(), bytes.clone());
        let Ok(text) = std::str::from_utf8(&bytes) else {
            out.push(Diagnostic::new(&d, codes::NOT_UTF8, Span::new(0, 1), "not valid UTF-8 (Kiln's readers take UTF-8)"));
            continue;
        };
        let parsed = super::json::parse(&d, text, 0, super::json::Dialect::JSONC);
        for x in parsed.diagnostics {
            out.push(x);
        }
        let Some(root) = parsed.root else { continue };
        let Some(members) = root.as_object() else {
            out.push(Diagnostic::new(&d, codes::TYPE, root.span, "a locale file holds one { ... } object of texts"));
            continue;
        };
        let mut keys = vec![];
        locale_flatten(members, "", &mut keys);
        locs.push(Loc { tag, display: d, root: Span::new(root.span.start, root.span.start + 1), keys });
    }
    if locs.is_empty() {
        return;
    }
    let english = locs.iter().find(|l| l.tag == "en").or_else(|| locs.iter().find(|l| l.tag == "en-us"));
    let Some(english) = english else {
        // A mod whose locales/ only translates settings (config.*) falls back to its code's words and [Comment]s, so it needs no en.json.
        if locs.iter().any(|l| !l.keys.is_empty()) && locs.iter().all(|l| l.keys.iter().all(|(k, _)| k.starts_with("config."))) {
            return;
        }
        let first = &locs[0];
        out.push(Diagnostic::new(&first.display, codes::LOCALE_KEY, first.root, "this mod's locales/ has no en.json: a language without a text of its own falls back to English, so without it a player sees the key itself"));
        return;
    };
    let eng: HashSet<&str> = english.keys.iter().map(|(k, _)| k.as_str()).collect();
    let eng_list: Vec<&str> = english.keys.iter().map(|(k, _)| k.as_str()).collect();
    for l in locs.iter().filter(|l| !std::ptr::eq(*l, english) && l.tag != "en" && !l.tag.starts_with("en-")) {
        // what this language has: its own keys, and its main language's file when it is a regional one
        let mut have: HashSet<&str> = l.keys.iter().map(|(k, _)| k.as_str()).collect();
        if let Some((primary, _)) = l.tag.split_once('-')
            && let Some(main) = locs.iter().find(|x| x.tag == primary)
        {
            have.extend(main.keys.iter().map(|(k, _)| k.as_str()));
        }
        let missing: Vec<&str> = eng_list.iter().copied().filter(|k| !have.contains(k) && !(k.starts_with("config.") && have.iter().any(|h| star_covers(h, k) || star_covers(k, h)))).collect();
        if !missing.is_empty() {
            let shown: Vec<&str> = missing.iter().copied().take(5).collect();
            let more = if missing.len() > 5 { format!(" and {} more", missing.len() - 5) } else { String::new() };
            out.push(Diagnostic::new(
                &l.display,
                codes::LOCALE_KEY,
                l.root,
                &format!("{}.json has no text for {} key(s) that en.json has: {}{more}; a player in this language reads English for {}", l.tag, missing.len(), shown.join(", "), if missing.len() == 1 { "it" } else { "them" }),
            ));
        }
        for (key, span) in l.keys.iter().filter(|(k, _)| !eng.contains(k.as_str()) && !k.starts_with("config.")) {
            let mut d = Diagnostic::new(&l.display, codes::LOCALE_KEY, *span, &format!("\"{key}\": en.json has no such key (a typo, or the English text is missing)")).severity(Severity::Hint);
            if let Some(sug) = suggest::best(key, &eng_list) {
                d.message.push_str(&format!("; did you mean \"{sug}\"?"));
            }
            out.push(d);
        }
    }
}

/// KL212 over one mod's settings texts (kiln#505): a `config.*` name, description or option whose setting, section or option the mod's code never names is
/// a hint, most likely a typo in its path. Lint has no list of a mod's settings (they exist once the mod runs), so it goes by the words of the mod's C# (F#, VB)
/// sources and assemblies: a member's name or a `[ConfigKey]`, compared without case, `-` and `_`. Only keys that end in `.name` or `.description` or have
/// `.options.`, since a mod may keep other texts of its own under `config.`; a config's caption (`config.<file>/name`), the file part and a name with letters
/// outside ASCII are not checked. Without code in the folder, or with a project that also compiles code from elsewhere, nothing is said. The exact check is the line Kiln logs for a key that matches
/// no setting.
fn config_text_names(out: &mut Out, m: &LMod) {
    if super::isolated() {
        return;
    }
    let Ok(rd) = std::fs::read_dir(m.root.join("locales")) else { return };
    let mut paths: Vec<PathBuf> = rd.flatten().map(|e| e.path()).filter(|p| p.is_file() && p.extension().is_some_and(|x| x.eq_ignore_ascii_case("json"))).collect();
    paths.sort();
    let mut code: Option<CodeWords> = None;  // read at the first settings text: most mods with texts have none
    for p in paths {
        let Ok(text) = std::fs::read_to_string(&p) else { continue };  // not UTF-8: locale_keys says so
        let d = display(&p);
        let Some(root) = super::json::parse(&d, &text, 0, super::json::Dialect::JSONC).root else { continue };
        let Some(members) = root.as_object() else { continue };
        let mut keys = vec![];
        locale_flatten(members, "", &mut keys);
        for (key, span) in keys {
            let parts = config_text_parts(&key);
            if parts.is_empty() {
                continue;
            }
            if code.is_none() {
                code = config_code_words(m);
            }
            let Some(words) = &code else { return };
            let Some(word) = parts.into_iter().find(|w| !words.has(w)) else { continue };
            out.push(Diagnostic::new(&d, codes::LOCALE_KEY, span, &format!(
                "\"{key}\": the mod's code has no setting, section or option called \"{word}\" (a member or a [ConfigKey], case aside), so this text most likely shows nowhere; a typo in the path? When the mod runs, Kiln logs the keys that match no setting"
            )).severity(Severity::Hint));
        }
    }
}

/// The parts of a settings text's path, and its option, that the mod's code must name; empty when the key is no setting's name, description or option.
/// `*` (any section), the file part before `/` and a part [`config_code_words`] cannot see (letters outside ASCII) are left out.
fn config_text_parts(key: &str) -> Vec<&str> {
    let Some(rest) = key.strip_prefix("config.") else { return vec![] };
    let rest = rest.split_once('/').map_or(rest, |(_, path)| path);
    let (path, option) = match rest.rsplit_once(".options.") {
        Some((path, option)) if !option.contains('.') => (path, Some(option)),
        // also a setting in a section called "options" (hud.options.scale.name)
        _ => match rest.strip_suffix(".name").or_else(|| rest.strip_suffix(".description")) {
            Some(path) => (path, None),
            None => return vec![],
        },
    };
    path.split('.').chain(option).filter(|w| !w.is_empty() && w.bytes().all(config_word_byte)).collect()
}

fn config_word_byte(b: u8) -> bool {
    b.is_ascii_alphanumeric() || b == b'_' || b == b'-'
}

/// A name as compared: lower case, without `-` and `_` ("YourLimit", "yourLimit" and "your-limit" are one).
fn config_word(w: &str) -> String {
    w.chars().filter(|c| *c != '-' && *c != '_').flat_map(char::to_lowercase).collect()
}

/// The words of a mod's code, as [`config_word`] makes them. An assembly keeps a name that is the end of another one only as that end ("On" in "AlwaysOn",
/// "Enabled" in "set_Enabled"), so there the end of a word counts too.
struct CodeWords {
    words: HashSet<String>,
    assembly: HashSet<String>,
}

impl CodeWords {
    fn has(&self, name: &str) -> bool {
        let w = config_word(name);
        self.words.contains(&w) || self.assembly.contains(&w) || self.assembly.iter().any(|x| x.ends_with(&w))
    }
}

/// The words of a mod's code: every name-like run of its sources and of its assemblies (whose member names and attribute texts are UTF-8). None without
/// code to read, or when a project also compiles another folder's code or references a project other than Kiln's (its members may live there) and no
/// assembly is here.
fn config_code_words(m: &LMod) -> Option<CodeWords> {
    let mut all = Vec::new();
    walk_files(&m.root, 0, &mut all);
    let mut code = CodeWords { words: HashSet::new(), assembly: HashSet::new() };
    let (mut sources, mut assemblies, mut elsewhere) = (false, false, false);
    for p in all {
        let ext = p.extension().and_then(|x| x.to_str()).map(str::to_ascii_lowercase);
        match ext.as_deref() {
            Some(x @ ("cs" | "fs" | "vb" | "dll")) if p.metadata().is_ok_and(|md| md.len() < 32 << 20) => {
                let Ok(bytes) = std::fs::read(&p) else { continue };
                let words = if x == "dll" {
                    assemblies = true;
                    &mut code.assembly
                } else {
                    sources = true;
                    &mut code.words
                };
                for run in bytes.split(|b| !config_word_byte(*b)).filter(|r| !r.is_empty() && r.len() <= 128) {
                    let run = String::from_utf8_lossy(run);
                    words.insert(config_word(&run));
                    if run.contains('-') {
                        words.extend(run.split('-').filter(|x| !x.is_empty()).map(config_word));
                    }
                }
            }
            Some("csproj" | "fsproj" | "vbproj" | "props" | "targets") => {
                // Kiln's own projects (a mod inside Kiln's repository) hold no setting of the mod
                elsewhere |= std::fs::read_to_string(&p).is_ok_and(|t| {
                    t.contains("<Compile Include")
                        || t.contains(".projitems")
                        || t.split("<ProjectReference").skip(1).any(|r| {
                            let include = r.split_once("Include=\"").and_then(|(_, x)| x.split_once('"')).map_or("", |(x, _)| x);
                            !include.rsplit(['/', '\\']).next().unwrap_or("").starts_with("Kiln.")
                        })
                });
            }
            _ => {}
        }
    }
    (assemblies || (sources && !elsewhere)).then_some(code)
}

// --------------------------------------------------------------------------------------------- references ----

enum Form {
    Name(String),
    Guid(String),
    Id(u32),
    Glob(String),
    Lang(String),
    Skip,
}

fn classify(value: &str, forms: &[String], section: &str, defs: &Defs) -> (String, Form) {
    let has = |f: &str| forms.iter().any(|x| x == f);
    let sec = section.to_string();
    if section == "languages" || has("lang") {
        return ("languages".into(), if value == "*" { Form::Skip } else { Form::Lang(value.to_ascii_lowercase().replace('_', "-")) });
    }
    if matches!(value, "none" | "hand" | "*" | "add") || (section == "recipes" && value.eq_ignore_ascii_case("gem-forge")) {
        return (sec, Form::Skip);
    }
    for (prefix, target) in [("item:", "items"), ("like:", "items"), ("template:", "templates")] {
        if let Some(rest) = value.strip_prefix(prefix) {
            // Block-made items have dotted names. Resolve the complete known name before reading an optional
            // field suffix (item:<mod>.<block>.iconModel), rather than truncating it to the mod id.
            // Unknown: a game name has no dots (item:<name>.<field>), but one under a linted mod's id is that mod's
            // missing item, said and fixed whole rather than as the mod id.
            let first = rest.split('.').next().unwrap_or(rest);
            let name = defs.by_name.get(target).into_iter().flat_map(|names| names.keys())
                .filter(|name| rest.strip_prefix(name.as_str()).is_some_and(|tail| tail.is_empty() || tail.starts_with('.')))
                .max_by_key(|name| name.len()).map(String::as_str)
                .unwrap_or(if defs.mod_ids.contains(first) { rest } else { first }).to_string();
            return (target.into(), if suggest::has_wild(&name) { Form::Glob(name) } else { Form::Name(name) });
        }
    }
    for prefix in ["buff_", "skill_"] {
        if let Some(h) = value.strip_prefix(prefix)
            && let Ok(id) = u32::from_str_radix(h, 16)
        {
            return (sec, Form::Id(id));
        }
    }
    if let Some((g, k)) = value.split_once('#')
        && is_guid(g)
        && k.bytes().all(|b| b.is_ascii_digit())
    {
        return (sec, Form::Guid(g.to_ascii_lowercase()));
    }
    if suggest::has_wild(value) {
        return (sec, Form::Glob(value.to_string()));
    }
    if is_guid(value) {
        return (sec, Form::Guid(value.to_ascii_lowercase()));
    }
    if (value.starts_with("0x") || value.starts_with("0X") || value.bytes().all(|b| b.is_ascii_digit()))
        && let Some(id) = parse_id(value)
    {
        return (sec, Form::Id(id));
    }
    (sec, Form::Name(value.to_string()))
}

/// Sections whose entries only mods define (no catalog needed).
fn local_only(section: &str) -> bool {
    matches!(section, "variants" | "natives" | "skillNodes" | "talentTrees")
}

/// Checks the references of one file. Returns how many could not be checked for want of a catalog.
fn refs(out: &mut Out, m: &LMod, mi: usize, f: &LFile, cat: Option<&Catalog>, defs: &Defs, code: &Code) -> usize {
    let mut skipped = 0;
    let deps = deps_of(m);
    for a in &f.annots {
        let Annot::Ref { section, forms, missing, value, span, pointer } = a else { continue };
        let (section, form) = classify(value, forms, section, defs);
        let csec = cat.and_then(|c| c.section(&section));
        // local definitions of this section: which mods define it
        let local: Option<Vec<usize>> = match &form {
            Form::Name(n) => defs.by_name.get(&section).and_then(|x| x.get(n)).cloned(),
            Form::Guid(g) => {
                if section == "resources" {
                    defs.resources.get(g).cloned()
                } else {
                    defs.by_guid.get(&section).and_then(|x| x.get(g)).cloned()
                }
            }
            Form::Id(id) => defs.by_id.get(&section).and_then(|x| x.get(id)).cloned(),
            Form::Glob(p) => {
                let v: Vec<usize> = defs.by_name.get(&section).into_iter().flat_map(|x| x.iter()).filter(|(n, _)| suggest::glob_ci(p, n)).flat_map(|(_, ms)| ms.iter().copied()).collect();
                if v.is_empty() { None } else { Some(v) }
            }
            _ => None,
        };
        let in_game = match (&form, csec) {
            (Form::Skip, _) => Some(true),
            (Form::Lang(k), _) => {
                let langs = cat.map(|c| &c.languages).filter(|l| !l.is_empty());
                match langs {
                    None => Some(true),
                    Some(ls) => Some(ls.iter().any(|g| g == k || g.split('-').next() == Some(k.as_str()) || k.split('-').next() == Some(g.as_str()))),
                }
            }
            (_, None) => None,
            (Form::Name(n), Some(s)) => {
                if s.names.contains(n) || (section == "templates" && s.display.contains(n)) {
                    Some(true)
                } else if let Some(exact) = s.lower.get(&n.to_ascii_lowercase()) {
                    // Kiln's registries match names without regard to case
                    let new = value.replacen(n.as_str(), exact, 1);
                    out.push(
                        Diagnostic::new(&f.display, codes::CASE, *span, &format!("\"{n}\" matches the game's \"{exact}\" (Kiln ignores case); write it as the game names it"))
                            .pointer(pointer)
                            .with_fix(Fix::new(&format!("Write \"{exact}\""), vec![TextEdit::new(&f.display, *span, &quote(&new))])),
                    );
                    Some(true)
                } else {
                    Some(false)
                }
            }
            (Form::Guid(g), Some(s)) => Some(s.guids.contains(g) || (section == "resources" && cat.is_some_and(|c| c.sections.values().any(|x| x.guids.contains(g))))),
            (Form::Id(id), Some(s)) => Some(s.ids.contains(id)),
            (Form::Glob(p), Some(s)) => Some(if section == "drops" { s.guids.iter().any(|g| suggest::glob_ci(p, g)) } else { s.names_list.iter().any(|n| suggest::glob_ci(p, n)) }),
        };
        if let Some(ms) = &local {
            // defined by a mod: fine when it is this mod or one it depends on
            if in_game != Some(true) && m.report && mi != usize::MAX && !ms.contains(&mi) && !ms.iter().any(|o| out.mods[*o].id.as_ref().is_some_and(|id| deps.contains(id))) {
                let other = mod_name(out.mods, ms[0]);
                let mf = m.manifest().map(|x| x.display.clone()).unwrap_or_else(|| f.display.clone());
                out.push(
                    Diagnostic::new(&f.display, codes::UNDECLARED_DEPENDENCY, *span, &format!("{value} comes from mod {other}, which this mod does not depend on (rules apply in load order: add \"{other}\" to dependencies or loadAfter)"))
                        .pointer(pointer)
                        .with_related(&mf, Span::default(), "this mod's manifest"),
                );
            }
            continue;
        }
        // a name the mod's (or another mod's) code registers: C# sources or the built assemblies mention it
        if let Form::Name(n) = &form
            && in_game != Some(true)
            && code.mentions(n)
        {
            continue;
        }
        // the game's own old, test or unused entry: it works, but may do nothing in the game (Pack Studio hides these)
        if in_game == Some(true)
            && let Form::Name(n) = &form
            && crate::catalog::is_hidden_name(n)
            && !cat.is_some_and(|c| c.used.contains(n))
        {
            let what = singular(&section);
            out.push(
                Diagnostic::new(&f.display, codes::HIDDEN_ENTRY, *span, &format!("\"{n}\" is one of the game's old, test or unused {what} entries (its name says so): it may do nothing in the game"))
                    .pointer(pointer),
            );
        }
        match in_game {
            Some(true) => continue,
            None if !local_only(&section) => {
                skipped += 1;
                continue;
            }
            _ => {}
        }
        // not found
        let what = singular(&section);
        let mut d = match &form {
            Form::Glob(p) => Diagnostic::new(&f.display, codes::GLOB_EMPTY, *span, &format!("\"{p}\" matches no {what} (Kiln warns \"matches nothing\")")),
            Form::Lang(k) => Diagnostic::new(&f.display, codes::UNKNOWN_LANGUAGE, *span, &format!("no game language is \"{k}\" (the game has {}): this text never shows", cat.map(|c| c.languages.join(", ")).unwrap_or_default())),
            Form::Name(n) => {
                let mut d = Diagnostic::new(&f.display, codes::UNKNOWN_REF, *span, &format!("no {what} \"{n}\" in the game{}", if local_only(&section) { "" } else { " or the mods" })).severity(*missing);
                let mut cands: Vec<&str> = csec.map(|s| s.names_list.iter().map(String::as_str).collect()).unwrap_or_default();
                if let Some(x) = defs.by_name.get(&section) {
                    cands.extend(x.keys().map(String::as_str));
                }
                if local_only(&section) {
                    d.message = format!("no {what} \"{n}\" is defined");
                }
                if let Some(s) = suggest::best(n, &cands) {
                    d.message.push_str(&format!("; did you mean \"{s}\"?"));
                    let new = value.replacen(n.as_str(), s, 1);
                    d.fixes.push(Fix::new(&format!("Replace with \"{s}\""), vec![TextEdit::new(&f.display, *span, &quote(&new))]));
                }
                d
            }
            Form::Guid(g) => Diagnostic::new(&f.display, codes::UNKNOWN_REF, *span, &format!("no {what} with GUID {g} in the game or the mods")).severity(*missing),
            Form::Id(id) => Diagnostic::new(&f.display, codes::UNKNOWN_REF, *span, &format!("no {what} with id 0x{id:08x} in the game or the mods")).severity(*missing),
            Form::Skip => continue,
        };
        d = d.pointer(pointer);
        out.push(d);
    }
    skipped
}

fn check_drop_table_ref(out: &mut Out, m: &LMod, f: &LFile, node: &Node, pointer: &str, cat: Option<&Catalog>, defs: &Defs) -> usize {
    let val = node.get("set").unwrap_or(node);
    let Some(raw) = val.as_str() else { return 0 };
    if raw == "none" {
        return 0;
    }
    if raw.eq_ignore_ascii_case("none") {
        let mut d = Diagnostic::new(&f.display, codes::UNKNOWN_REF, val.span, &format!("drop table reference \"{raw}\" must be \"none\" in lowercase (or \"game:<name>\", \"<mod>:<name>\", a GUID)")).severity(Severity::Warning).pointer(pointer);
        d.fixes.push(Fix::new("Replace with \"none\"", vec![TextEdit::new(&f.display, val.span, &quote("none"))]));
        out.push(d);
        return 0;
    }
    if is_guid(raw) {
        let low = raw.to_ascii_lowercase();
        if low == "00000000-0000-0000-0000-000000000000" || defs.resources.contains_key(&low) {
            return 0;
        }
        let Some(s) = cat.and_then(|c| c.section("drops")) else { return 1 };
        if !s.guids.contains(&low) {
            out.push(Diagnostic::new(&f.display, codes::UNKNOWN_REF, val.span, &format!("no drop table with GUID {raw} in the game or the mods")).severity(Severity::Warning).pointer(pointer));
        }
        return 0;
    }
    if let Some((ns, rest)) = raw.split_once(':') {
        if ns.is_empty() || rest.is_empty() {
            out.push(Diagnostic::new(&f.display, codes::UNKNOWN_REF, val.span, &format!("drop table reference \"{raw}\" must be \"game:<name>\", \"<mod>:<name>\", a GUID, or \"none\"")).severity(Severity::Warning).pointer(pointer));
            return 0;
        }
        if !ns.eq_ignore_ascii_case("game") {
            let low = raw.to_ascii_lowercase();
            let known_mod = m.id.as_deref().is_some_and(|id| id.eq_ignore_ascii_case(ns))
                || defs.mod_ids.iter().any(|id| id.eq_ignore_ascii_case(ns));
            if !defs.drop_adds.contains_key(&low) && known_mod {
                let cands: Vec<&str> = defs.drop_adds.keys().map(String::as_str).collect();
                let mut d = Diagnostic::new(&f.display, codes::UNKNOWN_REF, val.span, &format!("no drop table \"{raw}\" in the mods")).severity(Severity::Warning).pointer(pointer);
                if let Some(best) = suggest::best(&low, &cands) {
                    d.message.push_str(&format!("; did you mean \"{best}\"?"));
                    d.fixes.push(Fix::new(&format!("Replace with \"{best}\""), vec![TextEdit::new(&f.display, val.span, &quote(best))]));
                }
                out.push(d);
            }
        }
        return 0;
    }
    out.push(Diagnostic::new(&f.display, codes::UNKNOWN_REF, val.span, &format!("drop table reference \"{raw}\" must be \"game:<name>\", \"<mod>:<name>\", a GUID, or \"none\"")).severity(Severity::Warning).pointer(pointer));
    0
}

fn base_comp(k: &str) -> &str {
    k.split('#').next().unwrap_or(k)
}

fn fields(out: &mut Out, m: &LMod, f: &LFile, cat: Option<&Catalog>, defs: &Defs) -> usize {
    let mut skipped = 0usize;
    for a in &f.annots {
        let Annot::FieldKey { section, key, span, pointer, value } = a else { continue };
        let is_drop_comp = section == "templates"
            && matches!(key.split_once('.'), Some((c, "defaultInventory")) if matches!(base_comp(c), "DefaultInventory" | "TransformToLoot"));
        if section == "templates" && let Some(v) = value && !pointer.contains("/@where/") {
            if is_drop_comp {
                skipped += check_drop_table_ref(out, m, f, v, pointer, cat, defs);
            } else if !key.contains('.') && matches!(base_comp(key), "DefaultInventory" | "TransformToLoot") {
                let obj = v.get("set").unwrap_or(v);
                if let Some(members) = obj.as_object()
                    && let Some(sub) = members.iter().find(|mb| mb.key == "defaultInventory")
                {
                    let sub_ptr = if v.get("set").is_some() { format!("{pointer}/set/defaultInventory") } else { format!("{pointer}/defaultInventory") };
                    skipped += check_drop_table_ref(out, m, f, &sub.value, &sub_ptr, cat, defs);
                }
            }
        }
        let Some(c) = cat else { continue };
        if let (Some(fd), Some(v)) = (c.field(section, key), value)
            && !pointer.contains("/@where/")
        {
            if section == "templates" && !is_drop_comp
                && matches!(fd.ty.as_str(), "keen::ecs::DefaultInventoryReference" | "keen::ObjectReference<keen::ecs::DefaultInventorySetup>")
            {
                skipped += check_drop_table_ref(out, m, f, v, pointer, cat, defs);
            } else {
                field_value(out, f, fd, v, pointer);
            }
        }
        let first = key.split(['.', '[']).next().unwrap_or(key);
        // kiln.gamedata's paths on top of the reflection: config values by alias / 0x id, tooltip values, item lists
        let gamedata_path = matches!(first, "impactValues" | "configValues" | "uiValues" | "sequences" | "ImpactConfiguration")
            && key.len() > first.len();
        let known = match c.field_known(section, key) {
            Some(_) if gamedata_path => true,
            Some(k) => k,
            None if section == "templates" => {
                // without a template field list: a component type name must be one some template has
                let comps = c.section("templates").map(|s| &s.components).filter(|s| !s.is_empty());
                let first = key.split(['.', '[', '#']).next().unwrap_or(key);
                match comps {
                    Some(cs) if first.starts_with(|ch: char| ch.is_ascii_uppercase()) => cs.contains(first),
                    _ => true,
                }
            }
            None => true,
        };
        if !known {
            let mut d = Diagnostic::new(&f.display, codes::UNKNOWN_FIELD, *span, &format!("\"{key}\": no such {} field in the game's reflection (Kiln reports \"unknown field\")", singular(section))).pointer(pointer);
            let comp_sug = || {
                let first = key.split(['.', '[', '#']).next().unwrap_or(key);
                let comps: Vec<&str> = c.section("templates").map(|s| s.components.iter().map(String::as_str).collect()).unwrap_or_default();
                suggest::best(first, &comps).map(|b| key.replacen(first, b, 1))
            };
            if let Some(s) = c.field_suggestion(section, key).or_else(|| if section == "templates" { comp_sug() } else { None }) {
                d.message.push_str(&format!("; did you mean \"{s}\"?"));
                d.fixes.push(Fix::new(&format!("Rename to \"{s}\""), vec![TextEdit::new(&f.display, *span, &quote(&s))]));
            }
            out.push(d);
        }
    }
    skipped
}

/// A value against the field's reflected type (when the catalog lists it): numbers for numeric fields, the enum's
/// names for enums and flag sets.
fn field_value(out: &mut Out, f: &LFile, fd: &super::catalog::Field, v: &Node, pointer: &str) {
    let t = fd.ty.trim_start_matches("keen::").to_ascii_lowercase();
    let numeric = t.starts_with("uint") || t.starts_with("sint") || t.starts_with("int") || t.starts_with("float") || t == "double" || t == "time" || t == "bool";
    match &v.value {
        super::json::Value::String(s) if numeric && fd.enums.is_empty() && !s.starts_with("0x") => {
            out.push(Diagnostic::new(&f.display, codes::TYPE, v.span, &format!("{} is a {}: expected a number (or an op like {{\"mul\": 2}}), found \"{s}\"", fd.path, fd.ty)).severity(Severity::Warning).pointer(pointer));
        }
        super::json::Value::String(s) if !fd.enums.is_empty() => {
            let names: Vec<&str> = fd.enums.iter().map(String::as_str).collect();
            let bare = s.trim_start_matches(['+', '-', '!']);
            if !names.iter().any(|n| n.eq_ignore_ascii_case(bare)) {
                let mut d = Diagnostic::new(&f.display, codes::ENUM, v.span, &format!("\"{s}\" is not a value of {} ({})", fd.ty, names.iter().take(12).copied().collect::<Vec<_>>().join(", "))).severity(Severity::Warning).pointer(pointer);
                if let Some(b) = suggest::best(bare, &names) {
                    d.message.push_str(&format!("; did you mean \"{b}\"?"));
                    d.fixes.push(Fix::new(&format!("Replace with \"{b}\""), vec![TextEdit::new(&f.display, v.span, &quote(&s.replacen(bare, b, 1)))]));
                }
                out.push(d);
            }
        }
        _ => {}
    }
}

// --------------------------------------------------------------------------------------------- files ----

const PNG: &[u8] = b"\x89PNG\r\n\x1a\n";

fn exists_ci(p: &Path) -> bool {
    if super::isolated() {
        return true;
    }
    if p.exists() {
        return true;
    }
    // Windows (where Kiln runs) does not care about case
    let (Some(dir), Some(name)) = (p.parent(), p.file_name()) else { return false };
    let n = name.to_string_lossy().to_lowercase();
    exists_ci(dir) && std::fs::read_dir(dir).is_ok_and(|rd| rd.flatten().any(|e| e.file_name().to_string_lossy().to_lowercase() == n))
}

/// Outputs the mod's cook recipes write (absolute paths).
fn cook_outputs(m: &LMod) -> Vec<PathBuf> {
    let mut v = Vec::new();
    for f in m.files.iter().filter(|f| f.kind == "cook") {
        let Some(r) = &f.root else { continue };
        let dir = f.path.parent().unwrap_or(Path::new("."));
        let impact = r.str_of("tool") == Some("impact");
        let out = dir.join(r.str_of("out").unwrap_or(if impact { "../assets/cooked/impact" } else { "cooked" }));
        for s in r.get("steps").and_then(Node::as_array).into_iter().flatten() {
            // a worn step's files are named after its model's path in the mod: models/hat.glb -> models_hat
            if s.str_of("op") == Some("worn")
                && let Some(model) = s.str_of("model")
            {
                let p = model.replace('\\', "/");
                let stem = match p.rfind('.') {
                    Some(dot) if dot > p.rfind('/').map_or(0, |x| x + 1) => &p[..dot],
                    _ => p.as_str(),
                }
                .replace('/', "_");
                for ext in ["bin", "blob", "model.json"] {
                    v.push(normalize(&out.join(format!("{stem}.{ext}"))));
                }
                continue;
            }
            if let Some(stem) = s.str_of("stem") {
                v.push(normalize(&out.join(format!("{stem}.bin"))));
                if s.str_of("op") == Some("model") {
                    v.push(normalize(&out.join(format!("{stem}.blob"))));
                }
            }
        }
        v.push(normalize(&out.join("cook-report.json")));
    }
    v
}

fn normalize(p: &Path) -> PathBuf {
    let mut out = PathBuf::new();
    for c in p.components() {
        match c {
            std::path::Component::ParentDir => {
                out.pop();
            }
            std::path::Component::CurDir => {}
            c => out.push(c),
        }
    }
    out
}

// The runtime resolves links before opening a block's PNG. Do the same before even reading its header here;
// a case-insensitive lookup also needs the real path on Unix, not just a boolean that the name exists on Windows.
fn block_icon_path(dir: &Path, value: &str) -> Result<PathBuf, String> {
    let relative = value.replace('\\', "/");
    if relative.is_empty() || relative.starts_with('/') || relative.contains([':', '\0'])
        || relative.split('/').any(|p| p == ".." || p != "." && p.ends_with(['.', ' ']))
    {
        return Err(format!("{value}: a file in the mod's folder, with a relative path (no '..', colon, or trailing dots or spaces)"));
    }
    let candidate = normalize(&dir.join(relative));
    let mut actual = PathBuf::new();
    for component in candidate.components() {
        let name = component.as_os_str();
        let next = actual.join(name);
        actual = if next.exists() { next } else {
            std::fs::read_dir(&actual).ok().and_then(|entries| entries.flatten()
                .find(|e| e.file_name().to_string_lossy().to_lowercase() == name.to_string_lossy().to_lowercase())
                .map(|e| e.path())).unwrap_or(next)
        };
    }
    if let (Ok(root), Ok(file)) = (dir.canonicalize(), actual.canonicalize()) {
        let inside = if cfg!(windows) {
            file.to_string_lossy().to_lowercase().starts_with(&(root.to_string_lossy().trim_end_matches(['/', '\\']).to_lowercase() + "\\"))
        } else { file.starts_with(&root) && file != root };
        if !inside {
            return Err(format!("{value}: links cannot leave the mod's folder ({})", display(&file)));
        }
        return Ok(file);
    }
    Ok(actual)
}

/// " (did you mean \"textures/steel.png\"?)": the mod's file of the same type with nearly that path, or that name in another folder.
fn near_file(root: &Path, value: &str) -> String {
    let want = value.replace('\\', "/");
    let Some(ext) = Path::new(&want).extension().and_then(|x| x.to_str()) else { return String::new() };
    let have: Vec<String> = super::find_files(root, ext).iter().filter_map(|p| Some(p.strip_prefix(root).ok()?.to_string_lossy().replace('\\', "/"))).collect();
    let name = |p: &str| p.rsplit('/').next().unwrap_or(p).to_ascii_lowercase();
    let refs: Vec<&str> = have.iter().map(String::as_str).collect();
    let hit = refs.iter().find(|p| name(p) == name(&want)).copied().or_else(|| super::suggest::best(&want, &refs));
    hit.map(|h| format!(" (did you mean \"{h}\"?)")).unwrap_or_default()
}

fn files(out: &mut Out, m: Option<&LMod>, f: &LFile) {
    if super::isolated() {
        return;
    }
    let cooked = m.map(cook_outputs).unwrap_or_default();
    let has_cook = m.is_some_and(|m| m.files.iter().any(|x| x.kind == "cook"));
    for a in &f.annots {
        let Annot::File { base, kind, value, span, pointer } = a else { continue };
        let dir = match (base.as_str(), m) {
            ("mod", Some(m)) => m.root.clone(),
            ("assets", Some(m)) => m.root.join("assets"),
            ("assets", None) | ("self", _) | ("mod", None) => f.path.parent().unwrap_or(Path::new(".")).to_path_buf(),
            _ => continue,
        };
        let block_icon = f.kind == "blocks" && kind.as_deref() == Some("png") && pointer.ends_with("/icon");
        let p = if block_icon {
            match block_icon_path(&dir, value) {
                Ok(p) => p,
                Err(problem) => {
                    out.push(Diagnostic::new(&f.display, codes::PATTERN, *span, &problem).pointer(pointer));
                    continue;
                }
            }
        } else { normalize(&dir.join(value.replace('\\', "/"))) };
        if if block_icon { !p.is_file() } else { !exists_ci(&p) } {
            let made = cooked.contains(&p) || (has_cook && value.replace('\\', "/").split('/').any(|s| s == "cooked"));
            let d = if made {
                Diagnostic::new(&f.display, codes::COOK_OUTPUT_MISSING, *span, &format!("{value} is made by the cook and is not there yet: run the mod's cook recipe (tools/modelcook, tools/impact, or the launcher at install)"))
            } else {
                // a picture of a block: the paths start at the mod's folder, whatever folder the block's own file is in
                let more = if base == "mod" { format!(": paths start at the mod's folder; put the file there or correct the name{}", near_file(&dir, value)) } else { String::new() };
                Diagnostic::new(&f.display, codes::FILE_MISSING, *span, &format!("{value}: no such file ({}){more}", display(&p)))
            };
            out.push(d.pointer(pointer));
            continue;
        }
        if kind.as_deref() == Some("png")
            && let Ok(mut fh) = std::fs::File::open(&p)
        {
            use std::io::Read;
            let mut head = [0u8; 8];
            let n = fh.read(&mut head).unwrap_or(0);
            if n < 8 || head != PNG {
                out.push(Diagnostic::new(&f.display, codes::NOT_PNG, *span, &format!("{value} is not a PNG file (kiln.assets decodes PNG only)")).pointer(pointer));
            }
        }
    }
}

// --------------------------------------------------------------------------------------------- manifest ----

/// Facts about what a mod contains, for the manifest rules.
struct Contents {
    definition: Option<(String, Span, String)>,
    /// A node added to the game's own skill tree (every client must build the same tree).
    game_nodes: Option<(String, Span)>,
    native_journal: Option<(String, Span)>,
    /// A guide in the game's journal: it has no chat form a player without the mod could read.
    guide: Option<(String, Span)>,
    voice_asset: Option<(String, Span)>,
    /// A Kiln talent tree (vanilla players still reach it through /talents).
    talent_tree: Option<(String, Span)>,
    /// A talent or talent tree block, which Kiln.Blocks refuses below clients "mod" (every player's game builds the tree from the mod's files).
    block_talents: Option<(String, Span)>,
    /// A VFX only the mod's own files can give a client: a block of the `vfx` section, or a `vfx` field that names one.
    new_vfx: Option<(String, Span, &'static str)>,
    client_assets: Option<(String, Span, String)>,
    /// The PNG icon of an item: optional, so it asks nothing of players' games, but only a game with the mod draws it.
    item_icon: Option<(String, Span)>,
    anything: bool,
}

/// The fields of blocks/*.json that hold an item's look, and the sections whose blocks are one (Kiln.Sdk's DataClients has the same lists).
const ITEM_LOOK_FIELDS: [&str; 7] = ["visual", "look", "head", "chest", "arms", "legs", "feet"];
const ITEM_LOOK_SECTIONS: [&str; 2] = ["looks", "wornLooks"];

fn contents(m: &LMod) -> Contents {
    let mut c = Contents { definition: None, game_nodes: None, native_journal: None, guide: None, voice_asset: None, talent_tree: None, block_talents: None, new_vfx: None, client_assets: None, item_icon: None, anything: false };
    for f in &m.files {
        if matches!(f.kind.as_str(), "content" | "assets" | "cook") {
            c.anything = true;
        }
        for a in &f.annots {
            if let Annot::Def { ns, span, .. } = a
                && matches!(ns.as_str(), "items" | "recipes" | "templates" | "sequences" | "perks" | "buffs")
                && f.kind == "content"
                && c.definition.is_none()
            {
                c.definition = Some((f.display.clone(), *span, format!("a new {}", singular(ns))));
            }
        }
        let Some(r) = &f.root else { continue };
        if matches!(f.kind.as_str(), "blocks" | "quests")
            && c.guide.is_none()
            && let Some(g) = r.get("guides").and_then(Node::as_object).and_then(|o| o.first())
        {
            c.guide = Some((f.display.clone(), g.key_span));
        }
        match f.kind.as_str() {
            "blocks" => {
                c.anything = true;
                // talents are nodes of a tree every client builds from the mod's own files, as skills/*.json
                if let Some(t) = r.get("talents").and_then(Node::as_object).and_then(|o| o.iter().find(|b| b.value.get("game").is_some())) {
                    c.game_nodes.get_or_insert((f.display.clone(), t.key_span));
                }
                for section in ["talents", "talentTrees"] {
                    if let Some(t) = r.get(section).and_then(Node::as_object).and_then(|o| o.first()) {
                        c.block_talents.get_or_insert((f.display.clone(), t.key_span));
                    }
                }
                // every player's game draws and moves a mod's bones from the mod's own files
                for section in ["boneSets", "boneClips"] {
                    if c.client_assets.is_none()
                        && let Some(b) = r.get(section).and_then(Node::as_object).and_then(|o| o.first())
                    {
                        c.client_assets = Some((f.display.clone(), b.key_span, "bones or bone clips of the mod's own".into()));
                    }
                }
                // a quest block is in the game's journal, a dialogue block in its NPC menu and a knowledge block in its knowledge table, all built by
                // every client from the mod's files
                for section in ["quests", "dialogues", "knowledge"] {
                    if c.native_journal.is_none()
                        && let Some(b) = r.get(section).and_then(Node::as_object).and_then(|o| o.first())
                    {
                        c.native_journal = Some((f.display.clone(), b.key_span));
                    }
                }
                // an ability that places something makes new templates; one with only effects on the caster asks nothing
                if c.definition.is_none()
                    && let Some(a) = r.get("abilities").and_then(Node::as_object).and_then(|o| o.iter().find(|b| b.value.get("delivery").is_some() || b.value.get("item").is_some()))
                {
                    c.definition = Some((f.display.clone(), a.key_span, "a new ability that places something".to_string()));
                }
                if c.new_vfx.is_none() {
                    if let Some(b) = r.get("vfx").and_then(Node::as_object).and_then(|o| o.first()) {
                        c.new_vfx = Some((f.display.clone(), b.key_span, "a new VFX"));
                    } else if let Some(b) = r.get("materials").and_then(Node::as_object).and_then(|o| o.first()) {
                        c.new_vfx = Some((f.display.clone(), b.key_span, "a new material"));
                    } else if let Some(u) = vfx_uses(r).into_iter().find(|u| !u.is_game()) {
                        c.new_vfx = Some((f.display.clone(), u.span, "a field that names a new VFX"));
                    }
                }
                for (key, what) in [("spells", "a new spell"), ("weapons", "a new weapon"), ("statuses", "a new status"), ("items", "a new item"), ("wands", "a new wand"), ("armor", "a new piece of armor"), ("stations", "a new station"), ("props", "a new prop"), ("cosmetics", "a new cosmetic"), ("perks", "a new perk"), ("containers", "a new container"), ("doors", "a new door"), ("beds", "a new bed"), ("seats", "a new seat"), ("hair", "a new hair style"), ("beards", "a new beard"), ("bodyParts", "a new body part"), ("bodyPlaces", "a new body place"), ("recipes", "a new recipe")] {
                    if c.definition.is_none()
                        && let Some(b) = r.get(key).and_then(Node::as_object).and_then(|o| o.first())
                    {
                        c.definition = Some((f.display.clone(), b.key_span, what.to_string()));
                    }
                }
                // what only the players' game can hold: a model of the mod's own, or a status's or a perk's PNG icon (Kiln.Blocks refuses these below
                // clients "mod"). `item_look`: the object is an item's look, whose PNG icon is optional: a game without the file draws the item's other icon
                fn own_look(n: &Node, item_look: bool, out: &mut Option<(Span, &'static str)>, item_icon: &mut Option<Span>) {
                    if out.is_some() {
                        return;
                    }
                    if let Some(o) = n.as_object() {
                        for mm in o {
                            // what a VFX needs has its own rule
                            if mm.key == "vfx" {
                                continue;
                            }
                            let text = mm.value.as_str().unwrap_or("");
                            if mm.key == "icon" && text.to_ascii_lowercase().ends_with(".png") {
                                if item_look {
                                    item_icon.get_or_insert(mm.value.span);
                                } else {
                                    out.get_or_insert((mm.value.span, "a PNG icon that isn't an item's"));
                                }
                            } else if mm.key == "animated" && ["model", "graph"].iter().any(|k| mm.value.str_of(k).is_some_and(|s| !s.is_empty())) {
                                out.get_or_insert((mm.value.span, "a model of the mod's own"));
                            } else if mm.key == "model" && text.len() == 36 && text.bytes().filter(|b| *b == b'-').count() == 4 {
                                *out = Some((mm.value.span, "a model of the mod's own"));
                            } else if matches!(mm.key.as_str(), "model" | "female") && { let t = text.to_ascii_lowercase(); t.ends_with(".glb") || t.ends_with(".gltf") } {
                                *out = Some((mm.value.span, "a model of the mod's own"));
                            } else if mm.key == "sound" && !text.is_empty() && !is_guid(text) && !text.contains(':') {
                                *out = Some((mm.value.span, "a sound of the mod's own"));
                            } else {
                                own_look(&mm.value, ITEM_LOOK_FIELDS.contains(&mm.key.as_str()), out, item_icon);
                            }
                        }
                    } else if let Some(a) = n.as_array() {
                        for x in a {
                            own_look(x, item_look, out, item_icon);
                        }
                    }
                }
                let (mut look, mut icon) = (None, None);
                for s in r.as_object().into_iter().flatten().filter(|s| s.key != "vfx") {
                    for b in s.value.as_object().into_iter().flatten() {
                        own_look(&b.value, ITEM_LOOK_SECTIONS.contains(&s.key.as_str()), &mut look, &mut icon);
                    }
                }
                if let Some(span) = icon {
                    c.item_icon.get_or_insert((f.display.clone(), span));
                }
                if let Some((span, what)) = look {
                    c.client_assets.get_or_insert((f.display.clone(), span, what.into()));
                }
                // a hidden region's shape is made on each player's PC from their own game files: every player needs the mod
                if c.client_assets.is_none()
                    && let Some(b) = r.get("bodyRegions").and_then(Node::as_object).and_then(|o| o.first())
                {
                    c.client_assets = Some((f.display.clone(), b.key_span, "a hidden region of the body".into()));
                }
            }
            "assets" => {
                for e in r.get("entries").and_then(Node::as_array).into_iter().flatten() {
                    let kind = e.str_of("kind").unwrap_or("");
                    let ty = e.str_of("type").unwrap_or("");
                    let drawn = matches!(kind, "icon" | "texture") || (kind == "resource" && (ty.contains("RenderModel") || ty.contains("UiTexture") || ty.contains("RenderMaterial")));
                    if drawn && c.client_assets.is_none() {
                        c.client_assets = Some((f.display.clone(), e.span, format!("assets.json {kind} {ty}").trim_end().to_string()));
                    }
                }
            }
            "content" => {
                for it in r.pointer("/items/add").and_then(Node::as_array).into_iter().flatten() {
                    if let Some(icon) = it.get("icon").filter(|i| i.as_str().is_some_and(|s| s.to_ascii_lowercase().ends_with(".png"))) {
                        c.item_icon.get_or_insert((f.display.clone(), icon.span));
                    }
                }
            }
            "cook" if r.str_of("tool") != Some("impact") => {
                for s in r.get("steps").and_then(Node::as_array).into_iter().flatten() {
                    let what = match s.str_of("op") {
                        Some("model" | "worn") => "a cooked 3D model",
                        Some("sound") | Some("cue") => "cooked sounds (heard only on clients)",
                        Some("voiceover") => "cooked voice-overs (heard only on clients)",
                        _ => continue,
                    };
                    if c.client_assets.is_none() {
                        c.client_assets = Some((f.display.clone(), s.span, what.into()));
                    }
                }
            }
            "skills" => {
                c.anything = true;
                // "gameTree" is {"nodes": [...]} or the list itself (native/services/skills load_file)
                let nodes = r.pointer("/gameTree/nodes").or_else(|| r.get("gameTree")).and_then(Node::as_array);
                if c.game_nodes.is_none()
                    && let Some(n) = nodes.and_then(|a| a.first())
                {
                    c.game_nodes = Some((f.display.clone(), n.span));
                }
                if c.talent_tree.is_none()
                    && let Some(t) = r.get("trees").and_then(Node::as_array).and_then(|a| a.first())
                {
                    c.talent_tree = Some((f.display.clone(), t.span));
                }
            }
            "quests" => {
                c.anything = true;
                // the game's journal is the default: only "journal": "chat" stays out of it
                for q in r.get("quests").and_then(Node::as_object).into_iter().flatten() {
                    if c.native_journal.is_none() && q.value.str_of("journal") != Some("chat") {
                        c.native_journal = Some((f.display.clone(), q.value.get("journal").map_or(q.key_span, |j| j.span)));
                    }
                }
                // an NPC clone and a native dialogue are client data like the journal
                for n in r.get("npcs").and_then(Node::as_object).into_iter().flatten() {
                    if c.native_journal.is_none()
                        && let Some(cl) = n.value.get("clone")
                        && cl.as_bool() != Some(false)
                    {
                        c.native_journal = Some((f.display.clone(), cl.span));
                    }
                }
                // and so is the game's NPC menu: only "native": false stays out of it
                for d in r.get("dialogues").and_then(Node::as_object).into_iter().flatten() {
                    if c.native_journal.is_none() && d.value.get("native").and_then(Node::as_bool) != Some(false) {
                        c.native_journal = Some((f.display.clone(), d.value.get("native").map_or(d.key_span, |n| n.span)));
                    }
                }
                for d in r.get("dialogues").and_then(Node::as_object).into_iter().flatten() {
                    for n in d.value.get("nodes").and_then(Node::as_object).into_iter().flatten() {
                        if c.voice_asset.is_none()
                            && let Some(v) = n.value.get("voice")
                            && v.as_str().is_some_and(|s| !is_guid(s))
                        {
                            c.voice_asset = Some((f.display.clone(), v.span));
                        }
                    }
                }
            }
            _ => {}
        }
    }
    c
}

fn insert_member_fix(mf: &LFile, key: &str, value: &str) -> Option<Fix> {
    let r = mf.root.as_ref()?;
    let anchor = r.member("side").or_else(|| r.member("version")).or_else(|| r.member("id"))?;
    let at = anchor.value.span.end;
    Some(Fix::new(&format!("Add \"{key}\": \"{value}\""), vec![TextEdit::new(&mf.display, Span::new(at, at), &format!(",\n  \"{key}\": \"{value}\""))]))
}

fn manifest_rules(out: &mut Out, m: &LMod, _defs: &Defs, _mi: usize) {
    let Some(mf) = m.manifest() else { return };
    let Some(root) = &mf.root else { return };
    let (side, clients, explicit) = side_clients(m);
    let c = contents(m);
    let at = root.member("clients").map(|x| x.value.span).or_else(|| root.member("side").map(|x| x.key_span)).unwrap_or(Span::new(root.span.start, root.span.start + 1));
    let how = if explicit { format!("\"clients\": \"{clients}\"") } else { format!("no \"clients\" (side \"{side}\" means \"{clients}\")") };
    if let Some(suggested) = super::registry::clients(m, out.mods)
        && side != "client"
        && (clients != suggested || suggested == "mod" && side != "both")
    {
        let why = match suggested {
            "none" => "these fields need no client copy; requiring Kiln would also refuse vanilla clients",
            "kiln" => "ContentSync supplies these live values to Kiln clients; vanilla UI/prediction keeps its own values",
            _ => "each client must author these values locally; use side \"both\" and matching files/settings (boot values require a restart)",
        };
        let choice = if suggested == "kiln" { " (an intentional vanilla UI/prediction difference may keep \"none\")" } else { "" };
        let assumed = super::registry::assumed(m, out.mods).map(|n| format!(" ({n})")).unwrap_or_default();  // G13
        let d = Diagnostic::new(&mf.display, codes::REGISTRY_CLIENTS, at, &format!(
            "this registry-only pack says {how}; its fields suggest \"clients\": \"{suggested}\": {why}{choice}{assumed}"
        ));
        // Advice only: changing admission or a mod's side is the author/operator's choice.
        out.push(d);
    }
    if let Some((file, span, what)) = &c.definition
        && clients == "none"
    {
        let mut d = Diagnostic::new(&mf.display, codes::CLIENTS_DEFINITIONS, at, &format!(
            "this mod adds {what} (and maybe more) but says {how}: vanilla clients cannot show it (\"[Invalid Item Stack]\"); declare \"clients\": \"kiln\" (the server sends the definitions to Kiln clients and refuses vanilla ones) or \"mod\" (players install the mod)"
        ))
        .with_related(file, *span, "defined here");
        if let Some(fx) = if explicit { Some(Fix::new("Set \"clients\": \"kiln\"", vec![TextEdit::new(&mf.display, at, "\"kiln\"")])) } else { insert_member_fix(mf, "clients", "kiln") } {
            d.fixes.push(fx);
        }
        out.push(d);
    }
    if let Some((file, span, what)) = &c.client_assets
        && clients != "mod"
    {
        let why = if clients == "kiln" {
            "the server does not send assets (textures, models, sounds, the PNG icon of a status or a perk): Kiln clients without the mod go without them"
        } else {
            "players without the mod never see them"
        };
        let mut d = Diagnostic::new(&mf.display, codes::CLIENTS_ASSETS, at, &format!("this mod ships {what} but says {how}: {why}; declare \"clients\": \"mod\" so the server's modpack delivers it")).with_related(file, *span, "here");
        if let Some(fx) = if explicit { Some(Fix::new("Set \"clients\": \"mod\"", vec![TextEdit::new(&mf.display, at, "\"mod\"")])) } else { insert_member_fix(mf, "clients", "mod") } {
            d.fixes.push(fx);
        }
        out.push(d);
    }
    if side == "server"
        && let Some((file, span, what)) = &c.client_assets
    {
        let sat = root.member("side").map(|x| x.value.span).unwrap_or(at);
        let mut d = Diagnostic::new(&mf.display, codes::SIDE_ASSETS, sat, &format!("{what} is drawn by clients, but side \"server\" mods do not load on a joined client (only when a player hosts); use side \"both\"")).with_related(file, *span, "here");
        if root.member("side").is_some() {
            d.fixes.push(Fix::new("Set \"side\": \"both\"", vec![TextEdit::new(&mf.display, sat, "\"both\"")]));
        } else if let Some(fx) = insert_member_fix(mf, "side", "both") {
            d.fixes.push(fx);
        }
        out.push(d);
    }
    // an item's PNG icon needs nothing, but nobody who joins sees it from a server-side mod
    if side == "server"
        && c.client_assets.is_none()
        && let Some((file, span)) = &c.item_icon
    {
        let sat = root.member("side").map(|x| x.value.span).unwrap_or(at);
        let mut d = Diagnostic::new(&mf.display, codes::SIDE_ASSETS, sat, "a PNG item icon is drawn from the mod's own files, but side \"server\" mods do not load on a joined client (only when a player hosts): players who join see the item's other icon (the item its look is like, or its base). Use side \"both\" for players who install the mod to see the PNG, with \"clients\": \"kiln\" if the others may still join").with_related(file, *span, "here");
        if root.member("side").is_some() {
            d.fixes.push(Fix::new("Set \"side\": \"both\"", vec![TextEdit::new(&mf.display, sat, "\"both\"")]));
        } else if let Some(fx) = insert_member_fix(mf, "side", "both") {
            d.fixes.push(fx);
        }
        out.push(d);
    }
    // (kiln.skills reads gameTree natively for every mod in the load order, on any side: not a contradiction there)
    if side == "server" && clients == "mod" && explicit && c.client_assets.is_none() && c.item_icon.is_none() && c.game_nodes.is_none() {
        out.push(Diagnostic::new(&mf.display, codes::SIDE_CLIENTS, at, "\"clients\": \"mod\" makes players install this mod, but a side \"server\" mod never loads on a joined client: did you mean side \"both\", or \"clients\": \"kiln\" / \"none\"?"));
    }
    if let Some((file, span)) = &c.native_journal
        && clients != "mod"
    {
        // the client rebuilds its journal, knowledge and templates at boot from the mod's own files: no server sends them
        let mut d = Diagnostic::new(&mf.display, codes::CLIENTS_QUESTS, at, &format!(
            "this mod has a quest in the game's journal (the default), dialogue in the game's NPC menu or an NPC clone but says {how}: a client builds them at boot from the mod's files, so a player without those sees nothing; declare \"clients\": \"mod\" and side \"both\" (servers then refuse players without it). For a mod vanilla clients join, every quest says \"journal\": \"chat\" and every dialogue \"native\": false"
        ))
        .with_related(file, *span, "here");
        if let Some(fx) = if explicit { Some(Fix::new("Set \"clients\": \"mod\"", vec![TextEdit::new(&mf.display, at, "\"mod\"")])) } else { insert_member_fix(mf, "clients", "mod") } {
            d.fixes.push(fx);
        }
        out.push(d);
    }
    if let Some((file, span)) = &c.guide
        && clients != "mod"
    {
        let mut d = Diagnostic::new(&mf.display, codes::CLIENTS_QUESTS, at, &format!(
            "this mod has a guide in the game's journal but says {how}: a client builds its pages at boot from the mod's files, so a player without those sees nothing; declare \"clients\": \"mod\" and side \"both\" (servers then refuse players without it)"
        ))
        .with_related(file, *span, "here");
        if let Some(fx) = if explicit { Some(Fix::new("Set \"clients\": \"mod\"", vec![TextEdit::new(&mf.display, at, "\"mod\"")])) } else { insert_member_fix(mf, "clients", "mod") } {
            d.fixes.push(fx);
        }
        out.push(d);
    }
    if let Some((file, span)) = &c.voice_asset
        && clients != "mod"
    {
        out.push(Diagnostic::new(&mf.display, codes::CLIENTS_ASSETS, at, &format!(
            "a conversation names a voice-over from this mod's cooked audio but the mod says {how}: only players with the mod's files hear it; declare \"clients\": \"mod\" and side \"both\", or use a game line's GUID"
        ))
        .with_related(file, *span, "here"));
    }
    if let Some((file, span, what)) = &c.new_vfx {
        if clients != "mod" {
            let mut d = Diagnostic::new(&mf.display, codes::CLIENTS_VFX, at, &format!(
                "this mod has {what} but says {how}: a client builds it at boot from the mod's own files, and the server never sends assets; declare \"clients\": \"mod\". A VFX of the game (\"game:<name>\") needs no such thing"
            ))
            .with_related(file, *span, "here");
            if let Some(fx) = if explicit { Some(Fix::new("Set \"clients\": \"mod\"", vec![TextEdit::new(&mf.display, at, "\"mod\"")])) } else { insert_member_fix(mf, "clients", "mod") } {
                d.fixes.push(fx);
            }
            out.push(d);
        }
        if side == "server" {
            let sat = root.member("side").map(|x| x.value.span).unwrap_or(at);
            let mut d = Diagnostic::new(&mf.display, codes::SIDE_ASSETS, sat, &format!("{what} is drawn by clients, but side \"server\" mods do not load on a joined client (only when a player hosts); use side \"both\"")).with_related(file, *span, "here");
            if root.member("side").is_some() {
                d.fixes.push(Fix::new("Set \"side\": \"both\"", vec![TextEdit::new(&mf.display, sat, "\"both\"")]));
            } else if let Some(fx) = insert_member_fix(mf, "side", "both") {
                d.fixes.push(fx);
            }
            out.push(d);
        }
    }
    // 0: nodes in the game's tree, 1: talent blocks, 2: a tree of skills/*.json
    let skills = c.game_nodes.as_ref().map(|(f, s)| (f, s, 0)).or(c.block_talents.as_ref().map(|(f, s)| (f, s, 1))).or(c.talent_tree.as_ref().map(|(f, s)| (f, s, 2)));
    if let Some((file, span, kind)) = skills
        && clients != "mod"
    {
        let mut d = if kind == 0 {
            Diagnostic::new(&mf.display, codes::CLIENTS_SKILLS, at, &format!(
                "this mod has nodes in the game's skill tree but says {how}: every client must build the same tree from the mod's own files (the server sends no tree definitions); declare \"clients\": \"mod\""
            ))
        } else if kind == 1 {
            Diagnostic::new(&mf.display, codes::CLIENTS_SKILLS, at, &format!(
                "this mod has talents but says {how}: every player's game builds the tree and draws it from the mod's own files, so Kiln.Blocks refuses them below \"clients\": \"mod\"; declare \"clients\": \"mod\" and side \"both\""
            ))
        } else {
            Diagnostic::new(&mf.display, codes::CLIENTS_SKILLS, at, &format!(
                "this mod has a talent tree but says {how}: players without the mod can only use it through the /talents chat command; to draw its screen on their game, declare \"clients\": \"mod\" and side \"both\" (vanilla clients are then refused, unless the server's modSync is off)"
            ))
            .severity(Severity::Info)
        }
        .with_related(file, *span, "here");
        if let Some(fx) = if explicit { Some(Fix::new("Set \"clients\": \"mod\"", vec![TextEdit::new(&mf.display, at, "\"mod\"")])) } else { insert_member_fix(mf, "clients", "mod") } {
            d.fixes.push(fx);
        }
        out.push(d);
    }
    // entryAssembly / exports in a built mod folder (a source folder with a .csproj builds them)
    if mf.kind == "manifest" {
        let source = super::isolated() || std::fs::read_dir(&m.root).is_ok_and(|rd| rd.flatten().any(|e| e.path().extension().is_some_and(|x| x.eq_ignore_ascii_case("csproj"))));
        if !source {
            let mut check = |node: &Node| {
                if let Some(dll) = node.as_str()
                    && !dll.is_empty()
                    && !exists_ci(&m.root.join(dll))
                {
                    out.push(Diagnostic::new(&mf.display, codes::ENTRY_MISSING, node.span, &format!("{dll} is not in the mod folder (Kiln.Host fails to load the mod)")));
                }
            };
            if let Some(e) = root.get("entryAssembly") {
                check(e);
            }
            for e in root.get("exports").and_then(Node::as_array).into_iter().flatten() {
                check(e);
            }
        }
    }
}

/// The real manifest readers (kiln_manage::manifest, the parity-tested port of Manifest.cs / the native loader):
/// a refusal the schema did not already report (loadBefore and loadAfter, self-dependency, range syntax, ...), and
/// Manifest.cs's unknown keys. Those are checked here rather than taken from the reader's warnings: a refused manifest
/// returns no warnings, and a misspelled "dependecies" must not hide behind a wrong "version".
fn manifest_reader(out: &mut Out, m: &LMod, schema_errors: &HashSet<String>) {
    let Some(mf) = m.manifest() else { return };
    let Some(root) = &mf.root else { return };
    let Ok(text) = std::str::from_utf8(&mf.bytes) else { return };
    let err = if mf.kind == "manifest" { crate::manifest::parse_kiln(text).err() } else { crate::manifest::parse_native(text).err() }.map(|e| e.message);
    if let Some(msg) = err
        && !schema_errors.contains(&mf.display)
    {
        // underline the key the message names ('a', 'dependencies', apiVersion: ...)
        let named = root.as_object().into_iter().flatten().find(|x| msg.contains(&format!("'{}'", x.key)) || msg.contains(&format!(": {}:", x.key)) || msg.contains(&format!("{} ", x.key)));
        let span = named.map(|x| x.key_span.union(x.value.span)).unwrap_or(Span::new(root.span.start, root.span.start + 1));
        let who = if mf.kind == "manifest" { "Kiln.Host" } else { "the native loader" };
        out.push(Diagnostic::new(&mf.display, codes::MANIFEST_REFUSED, span, &format!("{who} refuses this manifest: {msg}")));
    }
    if mf.kind != "manifest" {
        return;
    }
    // Manifest.cs's Known set (manifest_fixtures_agree_with_kiln_host compares the findings with Kiln.Host's warnings)
    let known: Vec<&str> = vec![
        "$schema", "id", "name", "version", "authors", "author", "description", "license", "url", "apiVersion", "side", "clients",
        "dependencies", "loadBefore", "loadAfter", "incompatible", "features", "entryAssembly", "entryType", "exports", "advanced", "native", "tests",
        "kilnBuild", "writes", "boot", "updates", "steamMessages", "systems", "views", "gate", "icon", "built", "joinEffects", "changelog", "libraries", "settingsFor",
    ];
    for mem in root.as_object().into_iter().flatten().filter(|x| !known.contains(&x.key.as_str())) {
        let key = mem.key.as_str();
        let mut d = Diagnostic::new(&mf.display, codes::UNKNOWN_KEY, mem.key_span, &format!("\"{key}\": unknown key (Kiln.Host ignores it and logs a warning)")).pointer(&format!("/{}", super::json::ptr_seg(key)));
        if let Some(sug) = suggest::best(key, &known) {
            d.message.push_str(&format!("; did you mean \"{sug}\"?"));
            d.fixes.push(Fix::new(&format!("Rename to \"{sug}\""), vec![TextEdit::new(&mf.display, mem.key_span, &quote(sug))]));
        }
        out.push(d);
    }
    // a kilnBuild Kiln.Host can't read: ignored with a warning, as an unknown key is (never a reason to refuse the mod)
    if let Ok(parsed) = crate::manifest::parse_kiln(text)
        && parsed.warnings.iter().any(|w| w.starts_with("kilnBuild"))
        && let Some(mem) = root.as_object().into_iter().flatten().find(|x| x.key == "kilnBuild")
    {
        out.push(
            Diagnostic::new(&mf.display, codes::UNKNOWN_KEY, mem.key_span,
                "\"kilnBuild\": Kiln.Host ignores it: it is {\"version\", \"created\"} as Kiln.Sdk writes it; leave it out of a hand-written manifest")
                .pointer("/kilnBuild"),
        );
    }
    // a "built" Kiln.Host can't read (0.2.0-dev.32.17): the same (the mod loads; the launcher does not date it)
    if let Ok(parsed) = crate::manifest::parse_kiln(text)
        && parsed.warnings.iter().any(|w| w == crate::manifest::BUILT_WARNING)
        && let Some(mem) = root.as_object().into_iter().flatten().rfind(|x| x.key == "built")
    {
        out.push(
            Diagnostic::new(&mf.display, codes::UNKNOWN_KEY, mem.key_span,
                "\"built\": Kiln ignores it: it is the UTC time Kiln.Sdk built the mod (yyyy-MM-ddTHH:mm:ssZ); leave it out of a hand-written manifest")
                .pointer("/built"),
        );
    }
    // an "updates" Kiln.Host can't read: the same (the mod loads; update checks do not know where to look)
    if let Ok(parsed) = crate::manifest::parse_kiln(text)
        && let Some(why) = parsed.warnings.iter().find_map(|w| w.strip_prefix("\"updates\" is not read"))
        && let Some(mem) = root.as_object().into_iter().flatten().rfind(|x| x.key == "updates")
    {
        let why = why.rsplit_once("): ").map_or(why, |x| x.1);
        out.push(
            Diagnostic::new(&mf.display, codes::UNKNOWN_KEY, mem.key_span, &format!("\"updates\": Kiln ignores it, so it cannot look for new versions of this mod: {why}"))
                .pointer("/updates"),
        );
    }
    if let Ok(parsed) = crate::manifest::parse_kiln(text)
        && parsed.warnings.iter().any(|w| w == crate::manifest::SETTINGS_WARNING)
        && let Some(mem) = root.as_object().into_iter().flatten().find(|x| x.key == "settingsFor")
    {
        out.push(Diagnostic::new(&mf.display, codes::UNKNOWN_KEY, mem.key_span, crate::manifest::SETTINGS_WARNING).pointer("/settingsFor"));
    }
    // a "joinEffects" Kiln can't read, or a part of it (0.2.0-dev.32.27): the mod loads, but the launcher's server Mods page
    // does not know what it changes when players join (or says only that it changes something)
    if let Ok(parsed) = crate::manifest::parse_kiln(text)
        && let Some(mem) = root.as_object().into_iter().flatten().rfind(|x| x.key == "joinEffects")
    {
        for w in parsed.warnings.iter().filter(|w| w.starts_with("\"joinEffects\"")) {
            out.push(Diagnostic::new(&mf.display, codes::UNKNOWN_KEY, mem.key_span, w).pointer("/joinEffects"));
        }
    }
    // a "changelog" Kiln can't read, or entries of it (since 0.2.0-dev.32.28): the mod loads, but Kiln shows no notes for those
    // entries when the mod updates
    if let Ok(parsed) = crate::manifest::parse_kiln(text) {
        if let Some(mem) = root.as_object().into_iter().flatten().rfind(|x| x.key == "changelog") {
            for w in parsed.warnings.iter().filter(|w| w.starts_with("\"changelog\"")) {
                out.push(Diagnostic::new(&mf.display, codes::UNKNOWN_KEY, mem.key_span, w).pointer("/changelog"));
            }
        }
        changelog_current(out, mf, root, &parsed);
        icon_unread(out, mf, root, &parsed.warnings);
    }
}

/// KL214: a manifest with a readable changelog but no entry for its own version: players who update to this version see no
/// notes. A manifest without a changelog (or with none Kiln can read: KL103 says so) never gets it.
fn changelog_current(out: &mut Out, mf: &LFile, root: &Node, parsed: &crate::manifest::KilnManifest) {
    use crate::semver::SemVersion;
    use std::cmp::Ordering;
    if parsed.changelog.is_empty() {
        return;
    }
    let Some(own) = SemVersion::try_parse(&parsed.parsed_version) else { return };
    if parsed.changelog.iter().any(|e| SemVersion::try_parse(&e.version).is_some_and(|v| v.compare(&own) == Ordering::Equal)) {
        return;
    }
    let Some(at) = root.as_object().into_iter().flatten().rfind(|x| x.key == "version") else { return };
    let v = &parsed.version;
    out.push(
        Diagnostic::new(&mf.display, codes::CHANGELOG_CURRENT, at.value.span, &format!(
            "the changelog has no entry for version {v}: players who update to it see no notes (add {{\"version\": \"{v}\", \"notes\": [...]}} to \"changelog\")"
        ))
        .pointer("/version"),
    );
}

// --------------------------------------------------------------------------------------------- mod icon ----

/// The mod's icon (crate::mod_icons, docs/kiln/modding/mod-icons.md): the file kiln.mod.json names (`"icon"`), else a
/// `mod-icon.png` at the mod's root. There (KL501, a named file), a PNG (KL503), and as the spec asks: 256 x 256, sRGB,
/// with transparency, and one Kiln reads at all (KL506). A path Kiln.Host does not read is KL103 (manifest_reader).
fn mod_icon(out: &mut Out, m: &LMod) {
    use crate::mod_icons;
    let Some(mf) = m.manifest() else { return };
    let named = mf.root.as_ref().and_then(|r| r.member("icon")).filter(|_| mf.kind == "manifest")
        .and_then(|mem| mem.value.as_str().filter(|rel| crate::manifest::icon_path_rule(rel).is_ok()).map(|rel| (rel.to_string(), mem.value.span)));
    let (rel, span, pointer) = match named {
        Some((rel, span)) => (rel, span, "/icon"),
        None if m.root.join(mod_icons::CONVENTION).is_file() => {
            let at = mf.root.as_ref().map_or(Span::new(0, 1), |r| Span::new(r.span.start, r.span.start + 1));
            (mod_icons::CONVENTION.to_string(), at, "")
        }
        None => return,
    };
    let p = m.root.join(&rel);
    if !p.is_file() {
        out.push(Diagnostic::new(&mf.display, codes::FILE_MISSING, span, &format!("{rel}: no such file ({}): the mod shows the default Kiln emblem", display(&p))).pointer(pointer));
        return;
    }
    let size = std::fs::metadata(&p).map(|x| x.len()).unwrap_or(0);
    let head = {
        use std::io::Read;
        let mut b = Vec::new();
        let _ = std::fs::File::open(&p).and_then(|f| f.take(64 * 1024).read_to_end(&mut b));
        b
    };
    let Some(h) = mod_icons::png_header(&head) else {
        out.push(Diagnostic::new(&mf.display, codes::NOT_PNG, span, &format!("{rel} is not a PNG file: the mod shows the default Kiln emblem")).pointer(pointer));
        return;
    };
    if size > mod_icons::MAX_BYTES {
        out.push(Diagnostic::new(&mf.display, codes::MOD_ICON, span, &format!(
            "{rel} is {size} bytes: Kiln shows the default emblem for an icon file over {} bytes; save it smaller (a 256 x 256 icon is far less)", mod_icons::MAX_BYTES
        )).pointer(pointer));
    }
    for finding in mod_icons::spec_findings(&h) {
        out.push(Diagnostic::new(&mf.display, codes::MOD_ICON, span, &format!("{rel}: {finding}")).pointer(pointer));
    }
}

// an "icon" Kiln.Host can't read: KL103, as for "updates" (the mod loads and shows its engine's default emblem)
fn icon_unread(out: &mut Out, mf: &LFile, root: &super::json::Node, warnings: &[String]) {
    let Some(why) = warnings.iter().find_map(|w| w.strip_prefix("\"icon\" is not read")) else { return };
    let Some(mem) = root.as_object().into_iter().flatten().rfind(|x| x.key == "icon") else { return };
    let why = why.rsplit_once("): ").map_or(why, |x| x.1);
    out.push(
        Diagnostic::new(&mf.display, codes::UNKNOWN_KEY, mem.key_span, &format!("\"icon\": Kiln ignores it and shows the default emblem: {why}"))
            .pointer("/icon"),
    );
}

// --------------------------------------------------------------------------------------------- assets ----

fn assets(out: &mut Out, m: &LMod, f: &LFile, cat: Option<&Catalog>) {
    let Some(r) = &f.root else { return };
    let dir = m.root.join("assets");
    let res = cat.and_then(|c| c.section("resources"));
    let mut seen: HashMap<(String, String, String, i64), Span> = HashMap::new();
    for e in r.get("entries").and_then(Node::as_array).into_iter().flatten() {
        let kind = e.str_of("kind").unwrap_or("");
        let file = e.str_of("file").unwrap_or("");
        let fpath = normalize(&dir.join(file.replace('\\', "/")));
        if let Some(g) = e.str_of("guid") {
            let ty = e.str_of("type").unwrap_or(if kind == "texture" { "keen::UiTextureResource" } else { "" }).to_string();
            let part = e.get("part").and_then(Node::as_f64).unwrap_or(0.0) as i64;
            let key = (kind.to_string(), g.to_ascii_lowercase(), ty.clone(), part);
            let gspan = e.get("guid").map(|x| x.span).unwrap_or(e.span);
            if let Some(first) = seen.get(&key) {
                out.push(Diagnostic::new(&f.display, codes::DUPLICATE_ASSET, gspan, &format!("{} is served twice in this file (the later entry wins)", format!("{kind} {g} {ty}").trim_end())).with_related(&f.display, *first, "first here"));
            } else {
                seen.insert(key, gspan);
            }
            if kind == "resource"
                && let Some(s) = res
            {
                let in_game = s.guids.contains(&g.to_ascii_lowercase());
                match e.str_of("mode") {
                    Some("override") if !in_game => out.push(Diagnostic::new(&f.display, codes::ASSET_MODE, gspan, &format!("\"mode\": \"override\" but the game has no resource {g}: kiln.assets refuses the entry"))),
                    Some("new") if in_game => out.push(Diagnostic::new(&f.display, codes::ASSET_MODE, gspan, &format!("\"mode\": \"new\" but {g} is a game resource: use \"override\" or a new GUID"))),
                    _ => {}
                }
            }
        }
        let len = if super::isolated() { None } else { std::fs::metadata(&fpath).ok().map(|x| x.len()) };
        if kind == "blob"
            && let (Some(h), Some(len)) = (e.get("hash"), len)
            && let Some(size) = h.as_str().and_then(|s| s.split('-').next()).and_then(|s| s.parse::<u64>().ok())
            && size != len
        {
            out.push(Diagnostic::new(&f.display, codes::BLOB_SIZE, h.span, &format!("the hash says {size} bytes, {file} has {len}: kiln.assets refuses the override")));
        }
        if kind == "resource"
            && let Some(len) = len
        {
            for p in e.get("patch").and_then(Node::as_array).into_iter().flatten() {
                if let Some(o) = p.get("offset")
                    && let Some(off) = o.as_f64()
                    && off as u64 + 16 > len
                {
                    out.push(Diagnostic::new(&f.display, codes::PATCH_OFFSET, o.span, &format!("offset {off} + 16 bytes runs past the end of {file} ({len} bytes)")));
                }
            }
        }
    }
}

// --------------------------------------------------------------------------------------------- cook ----

fn cook(out: &mut Out, m: &LMod, f: &LFile) {
    let Some(r) = &f.root else { return };
    let file_tool = r.str_of("tool").unwrap_or("modelcook");
    let impact = file_tool == "impact";
    let inputs: HashMap<&str, &str> = r.get("inputs").and_then(Node::as_object).into_iter().flatten().map(|x| (x.key.as_str(), x.value.str_of("type").unwrap_or(if impact { "keen::ImpactProgram" } else { "" }))).collect();
    let mut stems: HashMap<&str, Span> = HashMap::new();
    let mut names: HashMap<(&str, &str), Span> = HashMap::new();
    let dir = f.path.parent().unwrap_or(Path::new(".")).to_path_buf();
    let out_dir = dir.join(r.str_of("out").unwrap_or(if impact { "../assets/cooked/impact" } else { "cooked" }));
    let manifest_path = normalize(&if impact { dir.join(r.str_of("manifest").unwrap_or("../assets/assets.json")) } else { dir.join("assets.json") });
    let served: Option<HashSet<PathBuf>> = m.files.iter().find(|x| normalize(&x.path) == manifest_path).and_then(|x| x.root.as_ref()).map(|ar| {
        let base = manifest_path.parent().unwrap_or(Path::new(".")).to_path_buf();
        ar.get("entries").and_then(Node::as_array).into_iter().flatten().filter_map(|e| e.str_of("file")).map(|fl| normalize(&base.join(fl))).collect()
    });
    let steps: Vec<&Node> = r.get("steps").and_then(Node::as_array).into_iter().flatten().collect();
    fn tool_of<'n>(s: &'n Node, impact: bool, file_tool: &'n str) -> &'n str {
        if impact { "impact" } else { s.str_of("tool").unwrap_or(file_tool) }
    }
    let sound_names: HashSet<&str> = steps.iter().filter(|s| tool_of(s, impact, file_tool) == "soundcook" && s.str_of("op") == Some("sound")).filter_map(|s| s.str_of("name")).collect();
    let skeleton_names: HashSet<&str> = steps.iter().filter(|s| tool_of(s, impact, file_tool) == "animcook" && s.str_of("op") == Some("skeleton")).filter_map(|s| s.str_of("name")).collect();
    let input_type = |out: &mut Out, b: &Node, i: usize, op: &str, want: &str| {
        let Some(id) = b.as_str() else { return };
        match inputs.get(id) {
            None => out.push(Diagnostic::new(&f.display, codes::COOK_BASE, b.span, &format!("step {i} ({op}): base \"{id}\" is not an input (the cook stops)"))),
            Some(t) if !t.is_empty() && *t != want => out.push(Diagnostic::new(&f.display, codes::COOK_BASE, b.span, &format!("step {i} ({op}): base {id} is a {t}, needs {want}"))),
            _ => {}
        }
    };
    for (i, s) in steps.iter().enumerate() {
        let tool = tool_of(s, impact, file_tool);
        let op = s.str_of("op").unwrap_or("");
        if !matches!(tool, "modelcook" | "soundcook" | "animcook" | "impact") {
            continue;
        }
        // @input references anywhere in the step
        fn at_refs<'n>(n: &'n Node, acc: &mut Vec<&'n Node>) {
            match &n.value {
                super::json::Value::String(s) if s.starts_with('@') => acc.push(n),
                super::json::Value::Array(a) => a.iter().for_each(|x| at_refs(x, acc)),
                super::json::Value::Object(o) => o.iter().filter(|x| !matches!(x.key.as_str(), "edits" | "comment" | "subtitles")).for_each(|x| at_refs(&x.value, acc)),
                _ => {}
            }
        }
        let mut refs = Vec::new();
        if tool == "animcook" {
            // Animation and joint names may begin with '@'; only resource references name recipe inputs.
            for key in ["skeleton", "guid"] {
                if let Some(n) = s.get(key) { at_refs(n, &mut refs); }
            }
            for clip in s.get("clips").and_then(Node::as_object).into_iter().flatten() {
                if let Some(n) = clip.value.get("guid") { at_refs(n, &mut refs); }
            }
        } else {
            at_refs(s, &mut refs);
        }
        for n in refs {
            let id = &n.as_str().unwrap_or("")[1..];
            // @player is the player's skeleton, with no input to declare (tools/modelcook)
            let player = id == "player" && tool == "modelcook" && s.get("skeleton").is_some_and(|sk| std::ptr::eq(sk, n));
            if !inputs.contains_key(id) && !player {
                let mut d = Diagnostic::new(&f.display, codes::COOK_INPUT, n.span, &format!("@{id}: no such input"));
                let c: Vec<&str> = inputs.keys().copied().collect();
                if let Some(b) = suggest::best(id, &c) {
                    d.message.push_str(&format!("; did you mean @{b}?"));
                    d.fixes.push(Fix::new(&format!("Replace with @{b}"), vec![TextEdit::new(&f.display, n.span, &quote(&format!("@{b}")))]));
                }
                out.push(d);
            }
        }
        if tool == "soundcook" {
            if let Some(nm) = s.get("name")
                && let Some(name) = nm.as_str()
            {
                let mut claim = |out: &mut Out, kind: &'static str, span: Span| {
                    if let Some(first) = names.get(&(kind, name)) {
                        out.push(Diagnostic::new(&f.display, codes::COOK_STEM, span, &format!("{kind} \"{name}\" is defined twice in this recipe (soundcook stops)")).with_related(&f.display, *first, "first here"));
                    } else {
                        names.insert((kind, name), span);
                    }
                };
                match op {
                    "sound" => {
                        claim(out, "sound", nm.span);
                        if s.get("cue").is_some() {
                            claim(out, "cue", nm.span);
                        }
                    }
                    "cue" => claim(out, "cue", nm.span),
                    "voiceover" => claim(out, "voiceover", nm.span),
                    _ => {}
                }
            }
            if let Some(b) = s.get("base") {
                match op {
                    "cue" => input_type(out, b, i, op, "keen::SoundContainerResource"),
                    "voiceover" => input_type(out, b, i, op, "keen::VoiceoverResource"),
                    _ => {}
                }
            }
            for k in ["sounds", "addSounds"] {
                for t in s.get(k).and_then(Node::as_array).into_iter().flatten() {
                    let (node, name) = match t.as_str() {
                        Some(x) => (t, x),
                        None => match t.get("sound") {
                            Some(sn) => (sn, sn.as_str().unwrap_or("")),
                            None => continue,
                        },
                    };
                    if name.starts_with('@') || is_guid(name) || sound_names.contains(name) {
                        continue;
                    }
                    let mut d = Diagnostic::new(&f.display, codes::COOK_INPUT, node.span, &format!("take \"{name}\" is not a sound of this recipe, an @input or a GUID"));
                    let c: Vec<&str> = sound_names.iter().copied().collect();
                    if let Some(b) = suggest::best(name, &c) {
                        d.message.push_str(&format!("; did you mean \"{b}\"?"));
                        d.fixes.push(Fix::new(&format!("Replace with \"{b}\""), vec![TextEdit::new(&f.display, node.span, &quote(b))]));
                    }
                    out.push(d);
                }
            }
            continue; // soundcook writes its own assets.json entries
        }
        if ((tool == "modelcook" && op == "model") || (tool == "animcook" && matches!(op, "clips" | "graph")))
            && let Some(sk) = s.get("skeleton")
            && let Some(name) = sk.as_str()
        {
            if let Some(id) = name.strip_prefix('@') {
                if let Some(t) = inputs.get(id).filter(|t| !t.is_empty() && **t != "keen::ModelHierarchyResource") {
                    out.push(Diagnostic::new(&f.display, codes::COOK_SKELETON, sk.span, &format!("step {i} ({op}): skeleton @{id} is a {t}, needs keen::ModelHierarchyResource")));
                }
            } else if !skeleton_names.contains(name) {
                let mut d = Diagnostic::new(&f.display, codes::COOK_SKELETON, sk.span, &format!("step {i} ({op}): no skeleton step is named \"{name}\" in this recipe (a game skeleton is @input)"));
                let c: Vec<&str> = skeleton_names.iter().copied().collect();
                if let Some(b) = suggest::best(name, &c) {
                    d.message.push_str(&format!("; did you mean \"{b}\"?"));
                    d.fixes.push(Fix::new(&format!("Replace with \"{b}\""), vec![TextEdit::new(&f.display, sk.span, &quote(b))]));
                }
                out.push(d);
            }
        }
        if tool == "animcook" { continue; } // animcook writes its own assets.json entries
        if let Some(b) = s.get("base") {
            let want = match (impact, op) {
                (false, "model") => "keen::RenderModel",
                (false, "visual") => "keen::ecs::TemplateResource",
                _ => "keen::ImpactProgram",
            };
            input_type(out, b, i, op, want);
        }
        if let Some(st) = s.get("stem")
            && let Some(stem) = st.as_str()
        {
            if let Some(first) = stems.get(stem) {
                out.push(Diagnostic::new(&f.display, codes::COOK_STEM, st.span, &format!("stem \"{stem}\" is used by an earlier step too: the outputs overwrite each other")).with_related(&f.display, *first, "first here"));
            } else {
                stems.insert(stem, st.span);
            }
            let bin = normalize(&out_dir.join(format!("{stem}.bin")));
            match &served {
                Some(set) if !set.contains(&bin) => {
                    let rel = pathdiff(&bin, manifest_path.parent().unwrap_or(Path::new(".")));
                    out.push(Diagnostic::new(&f.display, codes::COOK_UNLISTED, st.span, &format!("this step writes {rel}, which {} does not list: kiln.assets will not serve it, and a .kiln whose cook at install adds it is refused (cook with --update-manifest, then pack)", display_rel(&manifest_path, &m.root))));
                }
                None => out.push(Diagnostic::new(&f.display, codes::COOK_UNLISTED, st.span, &format!("this step writes {stem}.bin, but there is no {} to serve it, and a .kiln whose cook at install writes one is refused", display_rel(&manifest_path, &m.root)))),
                _ => {}
            }
        }
    }
}

fn display_rel(p: &Path, root: &Path) -> String {
    p.strip_prefix(root).map(|x| x.to_string_lossy().replace('\\', "/")).unwrap_or_else(|_| display(p))
}

fn pathdiff(p: &Path, base: &Path) -> String {
    p.strip_prefix(base).map(|x| x.to_string_lossy().replace('\\', "/")).unwrap_or_else(|_| display(p))
}

// --------------------------------------------------------------------------------------------- natives ----

fn natives(out: &mut Out, m: &LMod, f: &LFile) {
    let Some(r) = &f.root else { return };
    for n in r.get("natives").and_then(Node::as_array).into_iter().flatten() {
        let Some(name_node) = n.get("name") else { continue };
        let Some(name) = name_node.as_str() else { continue };
        let want = fnv1a(name.as_bytes());
        if let Some(h) = n.get("hash") {
            let got = h.as_str().and_then(parse_id).or_else(|| h.as_f64().map(|x| x as u32));
            if got.is_some_and(|g| g != want) {
                out.push(
                    Diagnostic::new(&f.display, codes::NATIVE_HASH, h.span, &format!("hash 0x{:08x} is not FNV-1a(\"{name}\") = 0x{want:08x}: the ECALLs would call nothing", got.unwrap_or(0)))
                        .with_fix(Fix::new(&format!("Write \"0x{want:08x}\""), vec![TextEdit::new(&f.display, h.span, &format!("\"0x{want:08x}\""))])),
                );
            }
        }
        if let (Some(a), Some(args)) = (n.get("argc"), n.get("args").and_then(Node::as_array))
            && let Some(argc) = a.as_f64()
            && !args.is_empty()
            && args.len() != argc as usize
        {
            out.push(Diagnostic::new(&f.display, codes::NATIVE_HASH, a.span, &format!("argc {argc} but {} args are listed", args.len())));
        }
        // Keep in sync with kKilnOwnedNatives in kiln.abilities' natives_core.h.
        if let Some(kiln) = ["kiln.AimPoint", "kiln.Summon", "kiln.ZoneGround", "kiln.ZoneLine", "kiln.MaxHealthShare", "kiln.HasMovement", "kiln.AreaProps", "kiln.AreaPropNext"]
            .into_iter()
            .find(|k| *k != name && fnv1a(k.as_bytes()) == want)
        {
            out.push(Diagnostic::new(&f.display, codes::NATIVE_HASH, name_node.span, &format!(
                "FNV-1a(\"{name}\") = 0x{want:08x} matches the reserved hash of {kiln}. Rename the mod native before registering it."
            )));
        }
        let prefix = name.split('.').next().unwrap_or("");
        if prefix.eq_ignore_ascii_case("kiln") {
            out.push(Diagnostic::new(&f.display, codes::NATIVE_PREFIX, name_node.span, "mod id \"kiln\" is reserved for Kiln's built-in natives").severity(Severity::Error));
        } else if let Some(id) = &m.id
            && prefix != id
        {
            out.push(Diagnostic::new(&f.display, codes::NATIVE_PREFIX, name_node.span, &format!("a Kiln native is named \"<modid>.<Name>\": this mod's id is \"{id}\", not \"{prefix}\"")));
        }
    }
}

// ------------------------------------------------------------------------------------------ run bindings ----

/// An effect's `"run": "<modid>.<Name>"` (EffectBlock.Run, 0.2.0-dev.29): Kiln.Blocks binds the native's parameters by name (self,
/// target, attacker, caster, position, attackMod, damage). With the native's declaration in this mod's impact/natives.json (its build
/// writes the [ImpactNative] entries there), a parameter of another name is KL340, and so is a required attackMod or damage in an
/// effect that deals no damage (nothing to bind), a parameter of another type or size than its binding, a declaration that is not
/// `"sync": true`, and one whose argc is not its number of named parameters (Kiln.Blocks refuses each when it loads the block).
/// Another mod's native, or one this mod's files do not declare yet, is not checked.
fn run_bindings(out: &mut Out, m: &LMod) {
    const BINDINGS: &[&str] = &["self", "target", "attacker", "caster", "position", "attackMod", "damage"];
    // a declaration of this mod's impact/natives.json: "sync", argc, [(parameter, optional, type, size)]
    type Declared = (bool, Option<f64>, Vec<(String, bool, String, f64)>);
    let mut declared: HashMap<String, Declared> = HashMap::new();
    for f in m.files.iter().filter(|f| f.kind == "natives") {
        for n in f.root.as_ref().and_then(|r| r.get("natives")).and_then(Node::as_array).into_iter().flatten() {
            let Some(name) = n.get("name").and_then(Node::as_str) else { continue };
            let args = n.get("args").and_then(Node::as_array).into_iter().flatten()
                .filter_map(|a| Some((a.get("name")?.as_str()?.to_string(), a.get("optional").and_then(|o| o.as_bool()).unwrap_or(false),
                    a.get("type").and_then(Node::as_str).unwrap_or("any").to_string(), a.get("size").and_then(Node::as_f64).unwrap_or(0.0))))
                .collect();
            let sync = n.get("sync").and_then(|s| s.as_bool()).unwrap_or(false);
            declared.insert(name.to_string(), (sync, n.get("argc").and_then(Node::as_f64), args));
        }
    }
    fn walk(out: &mut Out, file: &str, node: &Node, declared: &HashMap<String, Declared>) {
        if let Some(members) = node.as_object() {
            if let Some(run) = node.get("run")
                && let Some(full) = run.as_str()
                && let Some((sync, argc, params)) = declared.get(full)
            {
                if !sync {
                    out.push(Diagnostic::new(file, codes::RUN_BINDING, run.span, &format!(
                        "run {full}: its declaration is not \"sync\": true; a native that answers a step later cannot run inside the effect")));
                }
                if argc.is_none_or(|a| a != params.len() as f64) {
                    out.push(Diagnostic::new(file, codes::RUN_BINDING, run.span, &format!(
                        "run {full}: its declaration's argc ({}) is not its {} named parameter(s)",
                        argc.map_or("none".to_string(), |a| a.to_string()), params.len())));
                }
                let damage = node.get("damage").is_some();
                let hits = damage || node.get("knockback").and_then(Node::as_str).is_some_and(|k| k != "none");
                for (p, optional, ty, size) in params {
                    if !BINDINGS.contains(&p.as_str()) {
                        out.push(Diagnostic::new(file, codes::RUN_BINDING, run.span, &format!(
                            "run {full}: parameter '{p}' names nothing a run native gets; its parameters are named {}", BINDINGS.join(", "))));
                    } else if !optional && ((p == "attackMod" && !hits) || (p == "damage" && !damage)) {
                        out.push(Diagnostic::new(file, codes::RUN_BINDING, run.span, &format!(
                            "run {full}: parameter '{p}' has nothing to bind to: this effect deals no damage (give it damage, or make the parameter Optional)")));
                    } else if (p != "attackMod" || hits) && (p != "damage" || damage) {
                        let (want, bytes) = match p.as_str() {
                            "position" => ("float3", 12.0),
                            "attackMod" => ("float32", 4.0),
                            "damage" => ("impact.DamageSetup", 52.0),
                            _ => ("ecs.EntityId", 4.0),
                        };
                        if ty != "any" && ty != want {
                            out.push(Diagnostic::new(file, codes::RUN_BINDING, run.span, &format!(
                                "run {full}: parameter '{p}' is {ty}; what it binds to is {want}")));
                        } else if *size != 0.0 && *size != bytes {
                            out.push(Diagnostic::new(file, codes::RUN_BINDING, run.span, &format!(
                                "run {full}: parameter '{p}' has size {size}; what it binds to has size {bytes}")));
                        }
                    }
                }
            }
            for mb in members {
                walk(out, file, &mb.value, declared);
            }
        } else if let Some(items) = node.as_array() {
            for x in items {
                walk(out, file, x, declared);
            }
        }
    }
    if declared.is_empty() {
        return;
    }
    for f in m.files.iter().filter(|f| f.kind == "blocks") {
        if let Some(root) = &f.root {
            walk(out, &f.display, root, &declared);
        }
    }
}

// ------------------------------------------------------------------------------------------ leech places ----

/// An effect's `leech` (0.2.0-dev.32.37) reads the hit that triggered it, which only a wielder's onHit or onKill has (a weapon's,
/// armour's, perk's or talent's). A spell block's programs read no hit: a leech in a spell, inline or in a named effect the spell
/// uses, is KL341 (Kiln.Blocks refuses it when it compiles the spell). The message points to a perk's leech, which runs on every hit
/// of a spell's delivery (debuff-perkhits, 32.37: a spell's own hits are no longer marked Other), and to the C# recipe.
fn leech_places(out: &mut Out, m: &LMod) {
    const RECIPE: &str = "for a spell's own hits, give the caster a perk with the leech (a perk's leech runs on every hit of a spell's delivery since 0.2.0-dev.32.37), or use the C# recipe (EntityDamagedEvent, Abilities.CauseOf, Combat.Heal: docs/kiln/modding/blocks.md, \"Leech from code\")";
    let files: Vec<&LFile> = m.files.iter().filter(|f| f.kind == "blocks").collect();
    // named effects (the "effects" map of every blocks file) that leech, anywhere inside them
    fn leeches(node: &Node) -> bool {
        if let Some(members) = node.as_object() {
            members.iter().any(|mb| mb.key == "leech" || leeches(&mb.value))
        } else {
            node.as_array().is_some_and(|items| items.iter().any(leeches))
        }
    }
    let mut named: HashSet<&str> = HashSet::new();
    for f in &files {
        for mb in f.root.as_ref().and_then(|r| r.get("effects")).and_then(Node::as_object).into_iter().flatten() {
            if leeches(&mb.value) {
                named.insert(mb.key.as_str());
            }
        }
    }
    fn walk(out: &mut Out, file: &str, spell: &str, node: &Node, named: &HashSet<&str>, recipe: &str) {
        if let Some(members) = node.as_object() {
            for mb in members {
                if mb.key == "leech" {
                    out.push(Diagnostic::new(file, codes::LEECH_PLACE, mb.key_span, &format!(
                        "spell \"{spell}\": leech gives back a share of the hit that triggered the effect, and a spell's programs read none; {recipe}")));
                } else {
                    walk(out, file, spell, &mb.value, named, recipe);
                }
            }
        } else if let Some(items) = node.as_array() {
            for x in items {
                if let Some(name) = x.as_str()
                    && named.contains(name)
                {
                    out.push(Diagnostic::new(file, codes::LEECH_PLACE, x.span, &format!(
                        "spell \"{spell}\": effect \"{name}\" leeches, and a spell's programs read no hit; {recipe}")));
                } else {
                    walk(out, file, spell, x, named, recipe);
                }
            }
        }
    }
    for f in &files {
        for mb in f.root.as_ref().and_then(|r| r.get("spells")).and_then(Node::as_object).into_iter().flatten() {
            walk(out, &f.display, &mb.key, &mb.value, &named, RECIPE);
        }
    }
}

// ------------------------------------------------------------------------------------------- perk values ----

/// A perk's tooltip number is its `value` (since 0.2.0-dev.32.37 Kiln.Blocks guesses none: a single `modifies` entry or an on-hit
/// chance once gave the row, which showed a mod attribute's code 8 as "+800%"). A perk that changes a stat or has an on-hit chance
/// and no value is KL342: its tooltip shows no number. Perks are the "perks" section of a blocks file and a block's inline perks
/// (an object in a "perks" list).
fn perk_values(out: &mut Out, m: &LMod) {
    fn has_value(perk: &Node) -> bool {
        perk.get("value").and_then(Node::as_str).is_some_and(|v| !v.trim().is_empty())
    }
    fn numbered(perk: &Node) -> Option<&'static str> {
        if perk.get("modifies").and_then(Node::as_object).is_some_and(|m| !m.is_empty()) {
            return Some("changes a stat");
        }
        let chance = |key: &str| perk.get(key).and_then(Node::as_array).is_some_and(|hits| hits.iter().any(|h| h.get("chance").is_some()));
        (chance("onHit") || chance("onKill") || chance("onHitTaken")).then_some("has an on-hit chance")
    }
    fn check(out: &mut Out, file: &str, name: &str, perk: &Node, span: Span) {
        if perk.as_object().is_none() || has_value(perk) {
            return;
        }
        if let Some(what) = numbered(perk) {
            out.push(Diagnostic::new(file, codes::PERK_VALUE, span, &format!(
                "perk \"{name}\" {what} and has no value: its tooltip shows no number (Kiln guesses none since 0.2.0-dev.32.37); say what players read, \"value\": \"5%\", \"12\", \"2.5\" or \"8s\"")));
        }
    }
    // inline perks: objects in any "perks" list
    fn walk(out: &mut Out, file: &str, node: &Node) {
        if let Some(members) = node.as_object() {
            for mb in members {
                if mb.key == "perks"
                    && let Some(items) = mb.value.as_array()
                {
                    for (i, x) in items.iter().enumerate() {
                        let name = x.get("name").and_then(Node::as_str).map_or_else(|| format!("perks[{i}]"), str::to_string);
                        check(out, file, &name, x, x.span);
                    }
                }
                walk(out, file, &mb.value);
            }
        } else if let Some(items) = node.as_array() {
            for x in items {
                walk(out, file, x);
            }
        }
    }
    for f in m.files.iter().filter(|f| f.kind == "blocks") {
        let Some(root) = f.root.as_ref() else { continue };
        for mb in root.get("perks").and_then(Node::as_object).into_iter().flatten() {
            check(out, &f.display, &mb.key, &mb.value, mb.key_span);
        }
        for mb in root.as_object().into_iter().flatten() {
            if mb.key != "perks" {
                walk(out, &f.display, &mb.value);
            }
        }
    }
}

// --------------------------------------------------------------------------------------------- quests ----

/// References inside a mod's quests/*.json files: what Kiln.Quests would refuse or never find. Ids with a ':' name another
/// mod's entry and are not checked; C# definitions are invisible here, so these are warnings.
fn quests(out: &mut Out, m: &LMod) {
    // quests/*.json, and the quest, dialogue, guide and NPC blocks of blocks/*.json (the same keys: a block's rewards are a bundle, and no key here reads them)
    let files: Vec<&LFile> = m.files.iter().filter(|f| f.kind == "quests" || (f.kind == "blocks" && ["quests", "dialogues", "npcs", "guides"].iter().any(|k| f.root.as_ref().is_some_and(|r| r.get(k).is_some())))).collect();
    if files.is_empty() {
        return;
    }
    let section = |f: &'_ LFile, key: &str| -> Vec<(String, Span)> {
        f.root.as_ref().and_then(|r| r.get(key)).and_then(Node::as_object).into_iter().flatten().map(|mm| (mm.key.clone(), mm.key_span)).collect()
    };
    let mut quest_steps: HashMap<String, Vec<String>> = HashMap::new();
    let (mut npcs, mut dialogues): (Vec<String>, Vec<String>) = (vec![], vec![]);
    let mut seen: HashMap<(&'static str, String), (String, Span)> = HashMap::new();
    for f in &files {
        for (kind, key) in [("quest", "quests"), ("NPC", "npcs"), ("dialogue", "dialogues"), ("guide", "guides")] {
            for b in f.root.as_ref().and_then(|r| r.get(key)).and_then(Node::as_object).into_iter().flatten() {
                let (id, span) = (b.key.clone(), b.key_span);
                if let Some((file, first)) = seen.get(&(kind, id.clone())) {
                    out.push(Diagnostic::new(&f.display, codes::DUPLICATE_NAME, span, &format!("{kind} \"{id}\" is defined twice in this mod ({})", which_stays(kind, &b.value, *file == f.display))).with_related(file, *first, "first here"));
                } else {
                    seen.insert((kind, id), (f.display.clone(), span));
                }
            }
        }
        npcs.extend(section(f, "npcs").into_iter().map(|x| x.0));
        dialogues.extend(section(f, "dialogues").into_iter().map(|x| x.0));
        for q in f.root.as_ref().and_then(|r| r.get("quests")).and_then(Node::as_object).into_iter().flatten() {
            let steps: Vec<String> = q.value.get("steps").and_then(Node::as_array).into_iter().flatten().filter_map(|s| s.str_of("id").map(str::to_string)).collect();
            quest_steps.insert(q.key.clone(), steps);
        }
    }
    let quest_ids: Vec<&str> = quest_steps.keys().map(String::as_str).collect();
    let npc_ids: Vec<&str> = npcs.iter().map(String::as_str).collect();
    let dialogue_ids: Vec<&str> = dialogues.iter().map(String::as_str).collect();
    let refer = |out: &mut Out, f: &LFile, n: &Node, what: &str, known: &[&str]| {
        let Some(name) = n.as_str() else { return };
        if name.contains(':') || known.contains(&name) {
            return;
        }
        let mut d = Diagnostic::new(&f.display, codes::QUEST_REF, n.span, &format!("no {what} \"{name}\" in this mod's quest files"));
        let mut sorted = known.to_vec();
        sorted.sort_unstable();
        sorted.dedup();
        if let Some(b) = suggest::best(name, &sorted) {
            d.message.push_str(&format!("; did you mean \"{b}\"?"));
            d.fixes.push(Fix::new(&format!("Replace with \"{b}\""), vec![TextEdit::new(&f.display, n.span, &quote(b))]));
        }
        out.push(d);
    };
    let step_ref = |out: &mut Out, f: &LFile, n: &Node| {
        let Some(name) = n.as_str() else { return };
        let (q, s) = name.rsplit_once('.').map_or((name, None), |(q, s)| (q, Some(s)));
        if q.contains(':') {
            return;
        }
        match (quest_steps.get(q), s) {
            (None, _) => refer(out, f, n, "quest", &quest_ids),
            (Some(steps), Some(s)) if !steps.iter().any(|x| x == s) => {
                out.push(Diagnostic::new(&f.display, codes::QUEST_REF, n.span, &format!("quest \"{q}\" has no step \"{s}\" (it has {})", steps.join(", "))));
            }
            _ => {}
        }
    };
    // walks every condition and action under a node
    fn walk(n: &Node, visit: &mut dyn FnMut(&str, &Node)) {
        if let Some(o) = n.as_object() {
            for mm in o {
                visit(&mm.key, &mm.value);
                walk(&mm.value, visit);
            }
        } else if let Some(a) = n.as_array() {
            for x in a {
                walk(x, visit);
            }
        }
    }
    for f in &files {
        let Some(r) = f.root.as_ref() else { continue };
        for n in r.get("npcs").and_then(Node::as_object).into_iter().flatten() {
            if let Some(d) = n.value.get("dialogue") {
                refer(out, f, d, "dialogue", &dialogue_ids);
            }
            // an NPC block's "talk": a dialogue block, or one of quests/*.json (a C# one is invisible here, so only a file that has dialogues is checked)
            if f.kind == "blocks"
                && let Some(t) = n.value.get("talk")
                && !dialogue_ids.is_empty()
            {
                refer(out, f, t, "dialogue", &dialogue_ids);
            }
        }
        for q in r.get("quests").and_then(Node::as_object).into_iter().flatten() {
            if let Some(g) = q.value.get("giver") {
                refer(out, f, g, "NPC", &npc_ids);
            }
            let mut step_seen: HashMap<&str, Span> = HashMap::new();
            for s in q.value.get("steps").and_then(Node::as_array).into_iter().flatten() {
                if let Some(idn) = s.get("id")
                    && let Some(id) = idn.as_str()
                {
                    if let Some(first) = step_seen.get(id) {
                        out.push(Diagnostic::new(&f.display, codes::DUPLICATE_NAME, idn.span, &format!("quest {}: step \"{id}\" twice (Kiln.Quests refuses the quest)", q.key)).severity(Severity::Error).with_related(&f.display, *first, "first here"));
                    } else {
                        step_seen.insert(id, idn.span);
                    }
                }
                let objectives: Vec<&Node> = s.get("objective").into_iter().chain(s.get("objectives").and_then(Node::as_array).into_iter().flatten()).collect();
                for o in objectives {
                    if let Some(to) = o.pointer("/deliver/to") {
                        refer(out, f, to, "NPC", &npc_ids);
                    }
                }
            }
        }
        for g in r.get("guides").and_then(Node::as_object).into_iter().flatten() {
            let mut page_seen: HashMap<&str, Span> = HashMap::new();
            for idn in g.value.get("pages").and_then(Node::as_array).into_iter().flatten().filter_map(|p| p.get("id")) {
                let Some(id) = idn.as_str() else { continue };
                if let Some(first) = page_seen.get(id) {
                    out.push(Diagnostic::new(&f.display, codes::DUPLICATE_NAME, idn.span, &format!("guide {}: page \"{id}\" twice (Kiln refuses the guide)", g.key)).severity(Severity::Error).with_related(&f.display, *first, "first here"));
                } else {
                    page_seen.insert(id, idn.span);
                }
            }
        }
        for d in r.get("dialogues").and_then(Node::as_object).into_iter().flatten() {
            let nodes: Vec<&str> = d.value.get("nodes").and_then(Node::as_object).into_iter().flatten().map(|m| m.key.as_str()).collect();
            let start = d.value.get("start");
            match start {
                Some(s) => refer(out, f, s, "node", &nodes),
                None if !nodes.contains(&"start") => {
                    out.push(Diagnostic::new(&f.display, codes::QUEST_REF, d.key_span, &format!("dialogue \"{}\" has no \"start\" and no node called start", d.key)).severity(Severity::Error));
                }
                None => {}
            }
            let mut with_end = nodes.clone();
            with_end.push("end");
            for n in d.value.get("nodes").and_then(Node::as_object).into_iter().flatten() {
                if let Some(g) = n.value.get("goto") {
                    refer(out, f, g, "node", &with_end);
                }
                for o in n.value.get("options").and_then(Node::as_array).into_iter().flatten() {
                    if let Some(g) = o.get("goto") {
                        refer(out, f, g, "node", &with_end);
                    }
                }
            }
        }
        // conditions and actions, wherever they are: only keys the format gives these meanings
        for key in ["quests", "dialogues"] {
            let Some(sec) = r.get(key) else { continue };
            walk(sec, &mut |k, v| match k {
                "start" | "complete" | "fail" | "reset" | "quest" if v.as_str().is_some() && !(k == "start" && key == "dialogues" && !looks_like_action_start(sec, v)) => refer(out, f, v, "quest", &quest_ids),
                "step" | "advance" if v.as_str().is_some() => step_ref(out, f, v),
                "talk" if v.as_str().is_some() => refer(out, f, v, "dialogue", &dialogue_ids),
                _ => {}
            });
        }
    }
}

/// What a block, quest, NPC or dialogue defined twice under one name comes to. Kiln.Blocks and Kiln.Quests keep the later one. What the game's start
/// builds comes from the first one, of most kinds the first valid one: cook_mods (native/services/vfx/cook/pack.cpp), the world tables (native/services/worldtables/worldtables.cpp) and
/// the quest journal (native/services/quests/questpack.cpp). Of two in one file every reader keeps the later.
fn which_stays(kind: &str, block: &Node, one_file: bool) -> &'static str {
    match kind {
        _ if one_file => "the later one replaces the earlier",
        "material" | "vfx" => "the game's start builds only the first valid one",
        "material tweak" | "building material" | "terrain material" | "blueprint" | "scaled shape" => "the game's start takes the first valid one, the rest of Kiln the last",
        "strength" | "surface" | "building material pool" | "tool material pool" => "the game's start takes the first one, the rest of Kiln the last",
        "quest" | "NPC" | "guide" => "the game's journal and conversations take the first one, the rest of Kiln the last",
        "prop" | "station" | "container" | "door" | "bed" | "seat" if block.get("provides").and_then(Node::as_bool) == Some(true) => "the game's crafting takes the first valid one, the rest of Kiln the last",
        _ => "the later one replaces the earlier",
    }
}

/// What a block puts in the game under its own name that a block of another kind can put there too: (the thing, its name). The game has one of a name, so of
/// two blocks one loses its own: the later replaces the earlier or is refused as a name that is taken, whatever "was" or "identity" say. Kiln.Blocks: every item
/// Draft and Tools/ToolCompiler, the spell in Compiler.cs, LowerDelivery and Abilities/AbilityCompiler. Only a key binding goes by the name it had ("was").
fn shared_names<'a>(section: &str, key: &'a str, block: &'a Node, brush_in_tool: bool) -> Vec<(&'static str, &'a str)> {
    let field = |n: Option<&'a Node>, k: &str| n.and_then(|n| n.get(k)).filter(|v| v.kind() != "null");
    let (own, spell, ability) = (Some(block), section == "spells", section == "abilities");
    let item = match section {
        "terrainMaterials" => block.get("placeable").and_then(Node::as_bool) == Some(true),
        "terrainBrushes" => brush_in_tool,
        _ => ITEM_SECTIONS.contains(&section),
    };
    let delivery = field(if section == "items" { field(own, "ammo") } else { own.filter(|_| spell || ability) }, "delivery");
    let cast = field(own.filter(|_| spell || ability), "cast");
    let motion = field(cast, "animation");
    let (flies, placed) = match delivery.and_then(|d| d.str_of("type")) {
        Some("projectile") => (true, false),
        // an ability's effects on the caster alone are placed only with something to show
        Some("self") | None if ability => (false, motion.is_some() || field(delivery, "vfx").is_some() || field(delivery, "tweak").and_then(Node::as_object).is_some_and(|t| !t.is_empty())),
        Some("game") | None => (false, false),
        Some(_) => (false, true),
    };
    let sequence = if spell {
        let channel = (flies || placed) && block.str_of("like").is_some_and(|l| l.to_ascii_lowercase().contains("_channel"));
        channel || ["channel", "releaseAt", "vfx"].iter().any(|k| field(cast, k).is_some()) || field(cast, "charges").and_then(Node::as_f64) == Some(0.0) || ["animation", "hitAt"].iter().any(|k| field(motion, k).is_some())
    } else {
        ability && motion.is_some()
    };
    let binding = section == "keyBindings" || ability && field(own, "key").is_some();
    [("item", item, key), ("projectile", flies, key), ("placed delivery", placed, key), ("cast sequence", sequence, key), ("key binding", binding, block.str_of("was").unwrap_or(key))]
        .into_iter()
        .filter(|x| x.1)
        .map(|x| (x.0, x.2))
        .collect()
}

/// Two materials or two VFX of a mod with one id: the game's start refuses the second (cook_mods in native/services/vfx/cook/pack.cpp). A material's id is
/// that of the game material it replaces, else it follows from its name or the one it had. A definition that is refused anyway takes no id.
fn resource_ids(out: &mut Out, m: &LMod, schema_errors: &[(String, Span)]) {
    let mut files: Vec<&LFile> = m.files.iter().filter(|f| f.kind == "blocks").collect();
    // the start reads neither from a file of another format, and the schema takes 1.0 for 1 (supported_format in pack.cpp)
    files.retain(|f| {
        let format = f.root.as_ref().and_then(|r| r.get("format"));
        if let Some(n) = format.filter(|n| n.as_f64() == Some(1.0) && n.kind() != "integer")
            && ["materials", "vfx"].iter().any(|s| f.root.as_ref().is_some_and(|r| r.get(s).is_some()))
        {
            out.push(Diagnostic::new(&f.display, codes::FORMAT_VERSION, n.span, "format is written 1: the game's start refuses this file's materials and VFX"));
        }
        format.is_none_or(|n| n.as_f64() == Some(1.0) && n.kind() == "integer")
    });
    for (section, kind) in [("materials", "material"), ("vfx", "vfx")] {
        let mut names: HashSet<&str> = HashSet::new();
        let mut ids: HashMap<(bool, String), (&str, &str, Span)> = HashMap::new();
        for f in &files {
            let blocks = f.root.as_ref().and_then(|r| r.get(section)).and_then(Node::as_object).unwrap_or_default();
            let last: HashMap<&str, Span> = blocks.iter().map(|b| (b.key.as_str(), b.key_span)).collect();
            for b in blocks.iter().filter(|b| last[b.key.as_str()] == b.key_span) {
                let refused = schema_errors.iter().any(|(file, at)| *file == f.display && b.key_span.start <= at.start && at.end <= b.value.span.end);
                if refused || !names.insert(b.key.as_str()) {
                    continue;
                }
                let replaces = b.value.str_of("replaces").filter(|_| section == "materials");
                let id = replaces.map_or_else(|| (false, b.value.str_of("was").unwrap_or(&b.key).to_string()), |g| (true, g.to_ascii_lowercase()));
                let Some((other, file, first)) = ids.get(&id) else {
                    ids.insert(id, (b.key.as_str(), f.display.as_str(), b.key_span));
                    continue;
                };
                let why = if replaces.is_some() { format!("replaces the same game material as \"{other}\"") } else { format!("has the id of \"{other}\" (check \"was\")") };
                out.push(Diagnostic::new(&f.display, codes::DUPLICATE_GUID, b.key_span, &format!("{kind} \"{}\" {why}: the game's start refuses the second one", b.key)).with_related(file, *first, "first here"));
            }
        }
    }
}

/// KL327: what an animation or body block of one file asks of the cook that is not there. The cook fails on it, and a player's game
/// goes on without the block (tools/animcook/anicook/blocks.py): a clips or model file the mod does not have (a warning), and a
/// clip the glTF has no animation by the name of. A block written in code is not seen.
fn block_cook(out: &mut Out, m: &LMod, f: &LFile) {
    let Some(r) = &f.root else { return };
    if super::isolated() {
        return;
    }
    let own = |section: &str| r.get(section).and_then(Node::as_object).into_iter().flatten();
    let mut animations: Vec<(String, &Node)> = own("animations").map(|a| (a.key.clone(), &a.value)).collect();
    let mut bodies: Vec<(String, &Node)> = own("bodies").map(|b| (b.key.clone(), &b.value)).collect();
    for c in own("creatures").chain(own("npcs")) {
        animations.extend(c.value.get("animation").map(|a| (format!("{}.animation", c.key), a)));
        bodies.extend(c.value.get("body").map(|b| (format!("{}.body", c.key), b)));
    }
    let missing = |out: &mut Out, who: String, file: &Node| {
        let Some(name) = file.as_str() else { return false };
        let gone = !m.root.join(name).is_file();
        if gone {
            // a warning: a build may make the file (`kiln pack` asks again after it)
            out.push(Diagnostic::new(&f.display, codes::BLOCK_COOK, file.span, &format!("{who}: {name} is not a file of the mod: unless the build makes it, nothing of it is cooked, and the game goes on without the block")).severity(Severity::Warning));
        }
        gone
    };
    for (name, body) in bodies {
        if let Some(model) = body.get("model") {
            missing(out, format!("body {name}"), model);
        }
    }
    for (name, a) in animations {
        let Some(file) = a.get("clips").filter(|c| c.as_str().is_some()) else { continue };
        if missing(out, format!("animation {name}"), file) {
            continue;
        }
        let file = file.as_str().unwrap_or("");
        let Some(has) = gltf_animations(&m.root.join(file)) else { continue }; // not a glTF: the cook says what it is
        for (clip, span) in block_clips(a) {
            if has.contains(&clip) {
                continue;
            }
            let mut d = Diagnostic::new(&f.display, codes::BLOCK_COOK, span, &format!("animation {name}: {file} has no animation \"{clip}\", so it cannot be cooked and the game goes on without the block"));
            if let Some(best) = suggest::best(&clip, &has.iter().map(String::as_str).collect::<Vec<_>>()) {
                d.message.push_str(&format!("; did you mean \"{best}\"?"));
                d.fixes.push(Fix::new(&format!("Replace with \"{best}\""), vec![TextEdit::new(&f.display, span, &quote(best))]));
            }
            out.push(d);
        }
    }
}

/// Every glTF animation an animation block names, with where it says it: a state's, a layer's and a blend's.
fn block_clips(a: &Node) -> Vec<(String, Span)> {
    fn of(spec: &Node, out: &mut Vec<(String, Span)>) {
        if let Some(name) = spec.as_str() {
            out.push((name.to_string(), spec.span));
            return;
        }
        for key in ["clip", "reference"] {
            if let Some(n) = spec.get(key) && let Some(name) = n.as_str() {
                out.push((name.to_string(), n.span));
            }
        }
        for item in spec.get("blend").and_then(|b| b.get("clips")).and_then(Node::as_object).into_iter().flatten() {
            of(&item.value, out);
        }
    }
    let mut out = vec![];
    for field in ["idle", "walk", "run", "sprint", "idleCombat", "fall", "idleSneak", "sneak", "dead", "stun", "hit", "stagger"] {
        if let Some(v) = a.get(field) {
            of(v, &mut out);
        }
    }
    let states = |n: &Node, out: &mut Vec<(String, Span)>| {
        for s in n.get("states").and_then(Node::as_object).into_iter().flatten() {
            of(&s.value, out);
        }
    };
    states(a, &mut out);
    for layer in a.get("layers").and_then(Node::as_array).into_iter().flatten() {
        of(layer, &mut out);
        states(layer, &mut out);
    }
    out
}

/// The names of a .glb's or .gltf's animations as the cook knows them (an unnamed one is "animation<i>"), or None when the file is
/// neither.
fn gltf_animations(path: &Path) -> Option<HashSet<String>> {
    use std::io::Read;
    const MAX_JSON: usize = 64 << 20;
    let mut file = std::fs::File::open(path).ok()?;
    let mut head = [0u8; 20];
    let json = if file.read_exact(&mut head).is_ok() && head.starts_with(b"glTF") {
        let len = u32::from_le_bytes(head[12..16].try_into().ok()?) as usize;
        let mut json = Vec::new();
        file.take(len.min(MAX_JSON) as u64).read_to_end(&mut json).ok()?;
        json
    } else {
        std::fs::read(path).ok().filter(|raw| raw.len() <= MAX_JSON)?
    };
    let doc: serde_json::Value = serde_json::from_slice(&json).ok()?;
    doc.get("asset")?;
    let animations = doc.get("animations").and_then(|a| a.as_array()).into_iter().flatten();
    Some(animations.enumerate().map(|(i, a)| a.get("name").and_then(|n| n.as_str()).filter(|n| !n.is_empty()).map_or_else(|| format!("animation{i}"), str::to_owned)).collect())
}

/// Names inside a mod's blocks/*.json: a block field takes a block inline or by name. A name with ':' is another mod's and is not checked; blocks the
/// mod's code defines count when the name appears in its code, so these are warnings. The rest is what Kiln.Blocks refuses at load, said earlier.
fn blocks(out: &mut Out, m: &LMod, code: &Code, cat: Option<&Catalog>) {
    let files: Vec<&LFile> = m.files.iter().filter(|f| f.kind == "blocks").collect();
    if files.is_empty() {
        return;
    }
    // every section of the schema (lint/sections_test.rs checks it)
    const SECTIONS: &[(&str, &str)] = &[
        ("sounds", "sound"), ("props", "prop"), ("placements", "placement"), ("comforts", "comfort"), ("processing", "processing"), ("menus", "menu"),
        ("vfx", "vfx"), ("materials", "material"), ("screenEffects", "screen effect"), ("materialTweaks", "material tweak"), ("buildingMaterials", "building material"), ("terrainMaterials", "terrain material"), ("surfaces", "surface"), ("strengths", "strength"), ("spells", "spell"), ("weapons", "weapon"), ("statuses", "status"), ("effects", "effect"), ("items", "item"), ("wands", "wand"), ("armor", "armor"), ("stations", "station"),
        ("looks", "look"), ("weaponStats", "weapon stats"), ("armorStats", "armor stats"), ("weaponClasses", "weapon class"), ("armorSlots", "armor slot"), ("armorSets", "armor set"), ("onHits", "on-hit"),
        ("cosmetics", "cosmetic"), ("wornLooks", "worn look"),
        ("containers", "container"), ("doors", "door"), ("beds", "bed"), ("seats", "seat"), ("interactions", "interaction"), ("blueprints", "blueprint"), ("scaledShapes", "scaled shape"), ("hair", "hair"), ("beards", "beard"), ("bodyParts", "body part"), ("bodyPlaces", "body place"), ("bodyRegions", "body region"), ("boneSets", "bone set"), ("boneClips", "bone clip"),
        ("perks", "perk"), ("abilities", "ability"), ("talents", "talent"), ("talentTrees", "talent tree"), ("triggers", "trigger"),
        ("creatures", "creature"), ("npcs", "NPC"), ("bodies", "body"), ("animations", "animation"), ("ais", "AI"), ("behaviours", "behaviour"), ("attacks", "attack"), ("rules", "rule"),
        ("lootTables", "loot table"), ("recipes", "recipe"),
        ("quests", "quest"), ("dialogues", "dialogue"), ("knowledge", "tracked item or recipe"), ("guides", "guide"),
        ("windows", "window"), ("hudLines", "HUD line"), ("keyBindings", "key binding"),
        ("routines", "routine"), ("npcMotions", "NPC motion"), ("pets", "pet"), ("tamings", "taming"),
        ("affixes", "affix"), ("affixPools", "affix pool"), ("rarityRolls", "rarity roll"), ("rarityUpgrades", "rarity upgrade"), ("gameFurniture", "game furniture"),
        ("characterColors", "character colour"), ("characterPresets", "character preset"),
        ("buildingMaterialPools", "building material pool"),
        ("buildingTools", "building tool"), ("terrainBrushes", "terrain brush"), ("toolMaterialPools", "tool material pool"),
    ];
    // every block by its name: its kind, where it is, and what it puts in the game under that name
    type Named<'a> = (&'static str, &'a str, Span, Vec<(&'static str, &'a str)>);
    let mut named: HashMap<&str, Vec<Named>> = HashMap::new();
    let tools = files.iter().filter_map(|f| f.root.as_ref()?.get("buildingTools")?.as_object()).flatten();
    let brushes: HashSet<&str> = tools.filter_map(|t| t.value.get("brushes")?.as_array()).flatten().filter_map(Node::as_str).map(|b| b.rsplit(':').next().unwrap_or(b)).collect();
    for f in &files {
        for &(key, kind) in SECTIONS {
            for b in f.root.as_ref().and_then(|r| r.get(key)).and_then(Node::as_object).into_iter().flatten() {
                let puts = shared_names(key, &b.key, &b.value, brushes.contains(b.key.as_str()));
                let earlier = named.entry(&b.key).or_default();
                // an affix or an affix pool shares its name with no other kind of block: Kiln.Blocks refuses that, it does not replace
                let affix = |k: &str| matches!(k, "affix" | "affix pool");
                let twice = |other: &str, what: &str| format!("block \"{}\" is defined twice in this mod, as {} {other} and as {} {kind}: {what}", b.key, a_or_an(other), a_or_an(kind));
                let found = if let Some(e) = earlier.iter().find(|e| e.0 == kind) {
                    Some((e, Severity::Error, format!("{kind} \"{}\" is defined twice in this mod ({})", b.key, which_stays(kind, &b.value, e.1 == f.display))))
                } else if let Some(e) = earlier.iter().find(|e| affix(e.0) || affix(kind)) {
                    Some((e, Severity::Error, twice(e.0, "an affix or an affix pool shares its name with no other block of its mod, so Kiln.Blocks keeps the one it compiles first and refuses the other")))
                } else if let Some((e, what)) = earlier.iter().find_map(|e| Some((e, puts.iter().find(|p| e.3.contains(p))?.0))) {
                    Some((e, Severity::Error, twice(e.0, &format!("both make the {what} of that name, so only one of them is in the game"))))
                } else {
                    // two things in the game, but Kiln.Blocks keeps one handle per name
                    earlier.first().map(|e| (e, Severity::Warning, twice(e.0, "the name alone means only one of them")))
                };
                if let Some((e, severity, message)) = found {
                    out.push(Diagnostic::new(&f.display, codes::DUPLICATE_NAME, b.key_span, &message).severity(severity).with_related(e.1, e.2, "first here"));
                }
                earlier.push((kind, &f.display, b.key_span, puts));
            }
        }
    }
    let known: HashMap<String, &'static str> = named.iter().map(|(name, blocks)| (name.to_string(), blocks[0].0)).collect();
    // the spells with an eternal twin: "<mod>.<spell>-eternal" is an item only for them
    let eternal: HashSet<String> = files
        .iter()
        .flat_map(|f| f.root.as_ref().and_then(|r| r.get("spells")).and_then(Node::as_object).into_iter().flatten())
        .filter(|b| b.value.get("eternal").is_some_and(|e| e.as_object().is_some()))
        .map(|b| b.key.clone())
        .collect();
    // What a field takes when it is a name: the kinds it accepts, and the premades that are names too.
    // The premades a look takes where it is no block's name: a delivery's (Kiln.Blocks' ProjectileLook) and a status's (StatusLook).
    const PROJECTILE_LOOKS: &[&str] = &["ice-bolt", "fireball"];
    const STATUS_LOOKS: &[&str] = &["frost", "poison", "fire"];
    fn wants(k: &str) -> Option<(&'static [&'static str], &'static str, &'static [&'static str])> {
        Some(match k {
            "onImpact" | "effects" | "onApply" | "onTick" | "onExpire" | "then" | "onUse" | "onEat" | "onRefused" | "onCast" | "onStart" | "do" | "onEnd" | "onFail" => (&["effect"], "an effect", &[]),
            "strength" => (&["strength"], "a strength", &[]),
            "onHit" | "onKill" | "onHitTaken" => (&["effect", "on-hit"], "an effect or an on-hit", &[]),
            "applies" | "status" | "feeds" | "removes" | "keeps" => (&["status"], "a status", &[]),
            "casts" | "unlocks" | "castAbility" => (&["ability"], "an ability", &[]),
            "applyEffect" => (&["effect"], "an effect", &[]),
            "openWindow" | "closeWindow" | "toggleWindow" => (&["window"], "a window", &[]),
            "visual" => (&["look"], "a look", &[]),
            "head" | "chest" | "arms" | "legs" | "feet" => (&["look", "worn look"], "a look or a worn look", &[]),
            "stats" => (&["weapon stats", "armor stats"], "stats", &[]),
            "class" => (&["weapon class"], "a weapon class", &["sword", "axe", "mace", "greatsword", "greataxe", "hammer", "daggers", "bow", "staff", "shield", "wand"]),
            "slot" => (&["armor slot"], "an armor slot", &["head", "chest", "arms", "legs", "feet", "ring"]),
            "set" => (&["armor set"], "an armor set", &["warrior", "mage", "ranger"]),
            "look" => (&["worn look"], "a worn look", &[]),
            "station" => (&["station", "NPC"], "a station or NPC", &["hand", "gem-forge"]),
            "placement" => (&["placement"], "a placement", &[]),
            "comfort" => (&["comfort"], "a comfort", &[]),
            "processing" => (&["processing"], "a processing", &[]),
            "menu" => (&["menu"], "a menu", &[]),
            "onInteract" => (&["interaction"], "an interaction", &[]),
            "vfx" => (&["vfx"], "a VFX", &[]),
            "screen" => (&["screen effect"], "a screen effect", &[]),
            // an affix pool's entry
            "affix" => (&["affix"], "an affix", &[]),
            _ => return None,
        })
    }
    fn walk(n: &Node, field: Option<&str>, out: &mut Vec<(String, &'static [&'static str], &'static str, Span)>) {
        // A VFX's object form ({ "name", "slot", "offset", "tint", "parameters" ... } under a "vfx", or a placed thing's "light") names one block, its
        // name (read at the "vfx" key below). Its slot is where the VFX attaches (the schema's enum: root, head, chest, leftHand, rightHand, feet,
        // weapon), no armor slot block, and none of its other fields names a block. A "vfx" section (a map of VFX blocks) has no string "name".
        if matches!(field, Some("vfx" | "light")) && n.get("name").is_some_and(|x| x.as_str().is_some()) {
            return;
        }
        if let Some(obj) = n.as_object() {
            for mm in obj {
                // A delivery's look (an object with a "type": projectile, beam, zone, summon ...) is a projectile look premade and an
                // inline status's (seconds, onTick ...) a status look premade, never a worn look: a premade passes, any other name is
                // the wrong kind. A cosmetic's or an armor's look still names a worn-look block.
                if mm.key == "look"
                    && let Some(text) = mm.value.as_str()
                {
                    let delivery = obj.iter().any(|x| x.key == "type" && x.value.as_str().is_some());
                    let status = !delivery
                        && obj.iter().any(|x| matches!(x.key.as_str(), "seconds" | "tickEvery" | "onTick" | "onApply" | "onExpire" | "modifies" | "refreshes" | "while"));
                    if delivery || status {
                        let (premades, kinds, what): (&[&str], &'static [&'static str], &'static str) = if delivery {
                            (PROJECTILE_LOOKS, &["projectile look"], "a projectile look (ice-bolt, fireball)")
                        } else {
                            (STATUS_LOOKS, &["status look"], "a status look (frost, poison, fire)")
                        };
                        if !premades.contains(&text) {
                            out.push((text.to_string(), kinds, what, mm.value.span));
                        }
                        continue;
                    }
                }
                // Status looks are premades. The same words in a cosmetic's look still name worn-look blocks.
                if mm.key == "statuses" {
                    for b in mm.value.as_object().into_iter().flatten() {
                        for x in b.value.as_object().into_iter().flatten() {
                            if x.key == "look" && x.value.as_str().is_some_and(|s| ["frost", "poison", "fire"].contains(&s)) {
                                continue;
                            }
                            walk(&x.value, Some(x.key.as_str()), out);
                        }
                    }
                    continue;
                }
                // Enum-valued fields that share a key with a block field are no block names (More Spells, 32.37): a dig's strength is
                // a DigStrength ("soft", "tnt"), not a strength block; an affix roll's onFail is its cost rule ("downgrade"), not an
                // effect (an effect's onFail is a list of effects, walked below).
                if mm.key == "dig"
                    && let Some(dig) = mm.value.as_object()
                {
                    for x in dig.iter().filter(|x| x.key != "strength") {
                        walk(&x.value, Some(x.key.as_str()), out);
                    }
                    continue;
                }
                if mm.key == "onFail" && mm.value.as_str().is_some() {
                    continue;
                }
                // a talent's game position names the game's class tree ("Warrior", "Mage", "Ranger", "Neutral"), not a weapon class block; a
                // talent tree's menu is the label of its pause-menu entry, not a menu block (a station's menu is one)
                if (mm.key == "class" && field == Some("game")) || (mm.key == "menu" && mm.value.as_str().is_some() && obj.iter().any(|x| x.key == "nodes")) {
                    continue;
                }
                // a body's attachment point names one of the body's engine slots ("Generic00"), no armor slot block
                if mm.key == "attachmentPoints" {
                    for point in mm.value.as_array().into_iter().flatten() {
                        for x in point.as_object().into_iter().flatten().filter(|x| x.key != "slot") {
                            walk(&x.value, Some(x.key.as_str()), out);
                        }
                    }
                    continue;
                }
                // a cosmetic's slot is a vanity slot, not an armor slot block
                if mm.key == "slot" && obj.iter().any(|x| x.key == "look") {
                    continue;
                }
                // a dig's strength is how hard it digs (meteor, soft, ...: Kiln.Blocks' DigStrength), not a strength block
                if mm.key == "dig" {
                    for x in mm.value.as_object().into_iter().flatten().filter(|x| x.key != "strength") {
                        walk(&x.value, Some(x.key.as_str()), out);
                    }
                    continue;
                }
                // a terrain material's like and look are game materials (world_tables checks them), not blocks
                if mm.key == "terrainMaterials" {
                    for b in mm.value.as_object().into_iter().flatten() {
                        for x in b.value.as_object().into_iter().flatten().filter(|x| x.key != "like" && x.key != "look") {
                            walk(&x.value, Some(x.key.as_str()), out);
                        }
                    }
                    continue;
                }
                // a character preset's parts name body parts (this mod's, another's or the game's) by an armor look's words: head, chest, arms ...
                if mm.key == "characterPresets" {
                    for b in mm.value.as_object().into_iter().flatten() {
                        for x in b.value.as_object().into_iter().flatten().filter(|x| x.key != "parts") {
                            walk(&x.value, Some(x.key.as_str()), out);
                        }
                    }
                    continue;
                }
                // { "name": "burst", "slot": "chest" } says the same as "burst"
                if mm.key == "vfx"
                    && let Some(name) = mm.value.get("name").filter(|x| x.as_str().is_some())
                {
                    walk(name, Some("vfx"), out);
                }
                walk(&mm.value, Some(mm.key.as_str()), out);
            }
        } else if let Some(arr) = n.as_array() {
            for x in arr {
                walk(x, field, out);
            }
        } else if let (Some(text), Some((kinds, what, premades))) = (n.as_str(), field.and_then(wants)) {
            let workshop = field == Some("station") && text.starts_with("0x");
            if !workshop && !premades.contains(&text) {
                out.push((text.to_string(), kinds, what, n.span));
            }
        }
    }
    // The animation graphs: the blocks of "animations", and those written in place under a body's or an NPC's "animation".
    fn graphs<'a>(n: &'a Node, out: &mut Vec<&'a Node>) {
        if let Some(obj) = n.as_object() {
            for mm in obj {
                if mm.key == "animations" {
                    out.extend(mm.value.as_object().into_iter().flatten().map(|b| &b.value));
                } else if mm.key == "animation" && mm.value.get("idle").is_some() {
                    out.push(&mm.value);
                } else {
                    graphs(&mm.value, out);
                }
            }
        } else if let Some(arr) = n.as_array() {
            for x in arr {
                graphs(x, out);
            }
        }
    }
    // A graph's clips: the "then" of one names a state of that graph, no effect block. Gives where each stands, and those no state
    // answers to (Kiln.Blocks' CheckAnimation: your own states by their exact name, the engine's that have a clip in any case).
    // The keys of a layer's "states" name states too, those every graph gets as well (CheckLayer).
    // A graph from a premade ("like") or the game's ("template") has states this file doesn't show: none is judged.
    fn clip_states(graph: &Node, seen: &mut HashSet<usize>, missing: &mut Vec<(String, Span)>) {
        const ENGINE: [&str; 10] = ["Idle", "Walk", "Run", "Sprint", "IdleCombat", "Fall", "IdleSneak", "Sneak", "Dead", "Stun"];
        let Some(fields) = graph.as_object() else { return };
        let engine = |key: &str| ENGINE.iter().copied().find(|e| e.eq_ignore_ascii_case(key));
        let states: Vec<_> = graph.get("states").and_then(Node::as_object).into_iter().flatten().collect();
        let mut names: Vec<&str> = states.iter().map(|s| s.key.as_str()).chain(fields.iter().filter_map(|f| engine(&f.key))).collect();
        names.sort_unstable();
        names.dedup();
        let judged = graph.get("like").is_none() && graph.get("template").is_none();
        let clips = states.iter().map(|s| (&s.value, true)).chain(fields.iter().filter_map(|f| {
            let own = engine(&f.key).is_some();
            (own || matches!(f.key.as_str(), "hit" | "stagger")).then_some((&f.value, own))
        }));
        for (clip, checked) in clips {
            let Some(then) = clip.get("then") else { continue };
            let Some(text) = then.as_str() else { continue };
            seen.insert(then.span.start);
            if checked && judged && !names.contains(&engine(text).unwrap_or(text)) {
                missing.push((format!("no state \"{text}\" in this animation (Kiln.Blocks refuses it at load); it has {}", names.join(", ")), then.span));
            }
        }
        const EVERY: [&str; 5] = ["IdleCombat", "Fall", "Stagger", "Stun", "Dead"];
        let layers = graph.get("layers").and_then(Node::as_array).into_iter().flatten();
        for entry in layers.filter_map(|l| l.get("states").and_then(Node::as_object)).flatten() {
            let key = engine(&entry.key).unwrap_or(&entry.key);
            if judged && !names.contains(&key) && !EVERY.contains(&key) {
                let mut all: Vec<&str> = names.iter().copied().chain(EVERY).collect();
                all.sort_unstable();
                all.dedup();
                missing.push((format!("no state \"{}\" in this animation (Kiln.Blocks refuses it at load); it has {}", entry.key, all.join(", ")), entry.key_span));
            }
        }
    }
    // Names of items: a block of this mod, or a game item. parent: the key this object is under.
    fn items(n: &Node, parent: &str, out: &mut Vec<(String, Span)>) {
        if let Some(obj) = n.as_object() {
            for mm in obj {
                if mm.key == "needs" || mm.key == "burns" || (mm.key == "extra" && parent == "recipe") {
                    for need in mm.value.as_object().into_iter().flatten() {
                        out.push((need.key.clone(), need.key_span));
                    }
                } else if let Some(text) = mm.value.as_str().filter(|_| matches!(mm.key.as_str(), "dropsLike" | "dropped" | "output") || (mm.key == "like" && matches!(parent, "visual" | "loot" | "look")) || (mm.key == "item" && parent == "entries")) {
                    out.push((text.to_string(), mm.value.span));
                } else {
                    items(&mm.value, &mm.key, out);
                }
            }
        } else if let Some(arr) = n.as_array() {
            for x in arr {
                items(x, parent, out);
            }
        }
    }
    // Names of items in the quest and dialogue sections: what an objective, a condition or an action says is "item", "take" or a build's "prop", and a reward's "items".
    fn quest_items(n: &Node, out: &mut Vec<(String, Span)>) {
        if let Some(obj) = n.as_object() {
            for mm in obj {
                if mm.key == "items" && mm.value.as_object().is_some() {
                    out.extend(mm.value.as_object().into_iter().flatten().map(|it| (it.key.clone(), it.key_span)));
                } else if let (true, Some(text)) = (matches!(mm.key.as_str(), "item" | "take" | "prop"), mm.value.as_str()) {
                    out.push((text.to_string(), mm.value.span));
                } else {
                    quest_items(&mm.value, out);
                }
            }
        } else if let Some(arr) = n.as_array() {
            for x in arr {
                quest_items(x, out);
            }
        }
    }
    fn a_or_an(word: &str) -> &'static str {
        if word.starts_with(['a', 'e', 'i', 'o', 'u']) { "an" } else { "a" }
    }
    let game = cat.and_then(|c| c.section("items"));
    let looks: HashMap<&str, &Node> = files
        .iter()
        .flat_map(|f| f.root.as_ref().and_then(|r| r.get("looks")).and_then(Node::as_object).into_iter().flatten())
        .map(|b| (b.key.as_str(), &b.value))
        .collect();
    for f in &files {
        let mut names = vec![];
        let mut item_names = vec![];
        if let Some(r) = &f.root {
            walk(r, None, &mut names);
            for c in r.get("creatures").and_then(Node::as_object).into_iter().flatten() {
                if let Some(d) = c.value.get("drops").filter(|d| d.as_str().is_some()) {
                    names.push((d.as_str().unwrap_or("").to_string(), &["loot table"], "a loot table", d.span));
                }
            }
            // a quest's and a step's reward "lootTable"
            for q in r.get("quests").and_then(Node::as_object).into_iter().flatten() {
                let steps = q.value.get("steps").and_then(Node::as_array).into_iter().flatten();
                for rewards in std::iter::once(&q.value).chain(steps).filter_map(|n| n.get("rewards")) {
                    if let Some(t) = rewards.get("lootTable").filter(|t| t.as_str().is_some()) {
                        names.push((t.as_str().unwrap_or("").to_string(), &["loot table"], "a loot table", t.span));
                    }
                }
            }
            items(r, "", &mut item_names);
            for section in ["quests", "dialogues"] {
                if let Some(s) = r.get(section) {
                    quest_items(s, &mut item_names);
                }
            }
            // the item whose icon a guide's page shows: the journal is built before the game's item names are there, so no game item by name
            for g in r.get("guides").and_then(Node::as_object).into_iter().flatten() {
                for icon in g.value.get("pages").and_then(Node::as_array).into_iter().flatten().filter_map(|p| p.get("itemIcon")) {
                    let Some(name) = icon.as_str() else { continue };
                    if name.contains(':') || name.starts_with("0x") || is_guid(name) || code.mentions(name) {
                        continue;
                    }
                    let takes = "\"itemIcon\" takes an item block, an item's \"0x...\" id or its GUID, and no game item's name (Kiln.Blocks refuses the guide at load)";
                    match known.get(name) {
                        Some(kind) if SECTIONS.iter().any(|(s, k)| k == kind && ITEM_SECTIONS.contains(s)) => {}
                        Some(other) => out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, icon.span, &format!("\"{name}\" is {} {other} block; {takes}", a_or_an(other)))),
                        None => out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, icon.span, &format!("no item block \"{name}\" in this mod's blocks/*.json or code; {takes}"))),
                    }
                }
            }
            // the "looks" section's entries are looks: their "like" is an item too
            for look in r.get("looks").and_then(Node::as_object).into_iter().flatten() {
                items(&look.value, "visual", &mut item_names);
            }
            for look in r.get("wornLooks").and_then(Node::as_object).into_iter().flatten() {
                items(&look.value, "look", &mut item_names);
            }
            // the item types an affix pool rolls on
            for pool in r.get("affixPools").and_then(Node::as_object).into_iter().flatten() {
                for it in pool.value.get("items").and_then(Node::as_array).into_iter().flatten() {
                    if let Some(text) = it.as_str() {
                        item_names.push((text.to_string(), it.span));
                    }
                }
            }
        }
        let (mut states, mut missing) = (HashSet::new(), vec![]);
        if let Some(r) = &f.root {
            let mut found = vec![];
            graphs(r, &mut found);
            for graph in found {
                clip_states(graph, &mut states, &mut missing);
            }
        }
        // what Kiln.Blocks refuses at load for certain is an error: the block goes. A name the mod has no code to make is certain too
        out.diags.extend(missing.into_iter().map(|(message, span)| Diagnostic::new(&f.display, codes::BLOCK_REF, span, &message).severity(Severity::Error)));
        let sure = if !super::isolated() && !code.any { Severity::Error } else { Severity::Warning };
        block_cook(out, m, f);
        for (name, kinds, what, span) in names {
            if states.contains(&span.start) || name.contains(':') || code.mentions(&name)
                || (kinds.contains(&"vfx") && (is_guid(&name) || out.copied_vfx(m, &name).is_some()))
            {
                continue;
            }
            // a game status: its id or GUID. The catalog knows the ids.
            if kinds.contains(&"status") && (name.starts_with("0x") || name.starts_with("buff_") || is_guid(&name)) {
                let id = name.strip_prefix("0x").or_else(|| name.strip_prefix("buff_")).and_then(|x| u32::from_str_radix(x, 16).ok());
                if let (Some(buffs), Some(id)) = (cat.and_then(|c| c.section("buffs")), id)
                    && !buffs.ids.contains(&id)
                {
                    out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, span, &format!("the game has no status {name} (the catalog has {} of them)", buffs.ids.len())));
                }
                continue;
            }
            // a look that takes premades only (a delivery's, a status's): any other name is the wrong kind, a block of the mod or not
            if matches!(kinds.first(), Some(&"projectile look") | Some(&"status look")) {
                let message = match known.get(&name) {
                    Some(other) => format!("\"{name}\" is {} {other} block; this look takes {what} (Kiln.Blocks refuses it at load)", a_or_an(other)),
                    None => format!("\"{name}\" is no premade: this look takes {what} (Kiln.Blocks refuses it at load)"),
                };
                out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, span, &message).severity(sure));
                continue;
            }
            match known.get(&name) {
                None if kinds.contains(&"vfx") => out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, span, &format!("no vfx block \"{name}\" in this mod's blocks/*.json or code (Kiln.Blocks refuses it at load); another mod's is \"mod-id:{name}\", one of the game's \"game:{name}\"")).severity(sure)),
                None => out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, span, &format!("no {} block \"{name}\" in this mod's blocks/*.json or code (Kiln.Blocks refuses it at load); another mod's is \"mod-id:{name}\"", kinds[0])).severity(sure)),
                Some(other) if !kinds.contains(other) => out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, span, &format!("\"{name}\" is {} {other} block; this field takes {what}", a_or_an(other))).severity(sure)),
                _ => {}
            }
        }
        // what an effect spawns: a game template by name, or a GUID
        fn spawned(n: &Node, out: &mut Vec<(String, Span)>) {
            if let Some(obj) = n.as_object() {
                for mm in obj {
                    if let (true, Some(text)) = (mm.key == "spawns", mm.value.as_str()) {
                        out.push((text.to_string(), mm.value.span));
                    } else {
                        spawned(&mm.value, out);
                    }
                }
            } else if let Some(arr) = n.as_array() {
                for x in arr {
                    spawned(x, out);
                }
            }
        }
        let mut spawns = vec![];
        if let Some(r) = &f.root {
            spawned(r, &mut spawns);
        }
        if let Some(templates) = cat.and_then(|c| c.section("templates")) {
            for (name, span) in spawns {
                if !is_guid(&name) && !templates.names.contains(&name) {
                    out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, span, &format!("the game has no template \"{name}\"")));
                }
            }
        }
        // "<mod>.<block>": the game name of a block's item (what Kiln.Blocks names it, and its default eternal recipe), and
        // "<mod>.<spell>-eternal" a spell's eternal twin
        let own_item = |name: &str| -> Option<String> {
            let id = m.id.as_deref()?;
            let rest = name.strip_prefix(id)?.strip_prefix('.')?;
            match known.get(rest) {
                Some(kind) if matches!(*kind, "spell" | "weapon" | "item" | "wand" | "armor" | "station" | "prop") => Some(rest.to_string()),
                _ => rest.strip_suffix("-eternal").filter(|spell| eternal.contains(*spell)).map(str::to_string),
            }
        };
        for (name, span) in item_names {
            if name.contains(':') || code.mentions(&name) || own_item(&name).is_some() {
                continue;
            }
            match known.get(&name) {
                Some(other) if !matches!(*other, "spell" | "weapon" | "item" | "wand" | "armor" | "station" | "prop") => out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, span, &format!("\"{name}\" is {} {other} block; this field takes an item", a_or_an(other)))),
                Some(_) => {}
                None => {
                    if game.is_some_and(|g| !g.names.contains(&name)) {
                        out.push(Diagnostic::new(&f.display, codes::BLOCK_REF, span, &format!("no item \"{name}\": not a block in this mod's blocks/*.json or code, and not an item of the game (the definition that names it is refused when content is ready)")));
                    }
                }
            }
        }
        // KL315: a block's own recipe that needs the block itself, by its block name: Kiln.Blocks looks the name up while it compiles that
        // block and refuses it ("refers back to itself"). An eternal twin's recipe names its spell so on purpose: the twin's recipe resolves it.
        for &(section, _) in SECTIONS {
            for b in f.root.as_ref().and_then(|r| r.get(section)).and_then(Node::as_object).into_iter().flatten() {
                let Some(recipe) = b.value.get("recipe") else { continue };
                for list in ["needs", "burns"] {
                    for need in recipe.get(list).and_then(Node::as_object).into_iter().flatten() {
                        let own = m.id.as_deref().map(|id| format!("{id}:{}", b.key));
                        if need.key == b.key || own.as_deref() == Some(need.key.as_str()) {
                            let hint = if section == "spells" {
                                format!("; for the eternal twin's recipe, put it under \"eternal\": {{ \"recipe\": {{ \"needs\": {{ \"{}\": 20 }} }} }}, where the spell's name is its item (or leave the twin's recipe out: the default is 20 of the spell)", b.key)
                            } else {
                                String::new()
                            };
                            out.push(Diagnostic::new(&f.display, codes::RECIPE_SELF, need.key_span, &format!(
                                "block \"{}\": its recipe.{list} names the block itself, which is what the recipe makes: Kiln.Blocks refuses the block (\"refers back to itself\"){hint}", b.key)));
                        }
                    }
                }
            }
        }
        // KL316: a model of the mod's own lies on the ground as itself, but these keep the held model of the game item they start from
        // (Kiln.Blocks makes a held template for a potion or food whose look says "carry", and for any look with a vfx or moving parts).
        for section in ["weapons", "wands", "items", "abilities"] {
            for b in f.root.as_ref().and_then(|r| r.get(section)).and_then(Node::as_object).into_iter().flatten() {
                // an ability's item is an item block too, a potion unless it says otherwise (Kiln.Blocks' DefineAbility)
                let ability = section == "abilities";
                let Some(item) = (if ability { b.value.get("item") } else { Some(&b.value) }) else { continue };
                // hand_less: the game holds it in no hand, so only a held template of Kiln's puts it there
                let (noun, hand_less) = if section != "items" && !ability {
                    ("a weapon", false)
                } else {
                    // as Kiln.Blocks finds the kind of an item block that does not say it
                    let kind = item.get("kind").and_then(Node::as_str).or_else(|| {
                        if ability {
                            return Some("consumable");
                        }
                        [("tool", "tool"), ("ammo", "ammo"), ("feeds", "food"), ("heals", "consumable"), ("onUse", "consumable")]
                            .into_iter()
                            .find_map(|(key, kind)| item.get(key).map(|_| kind))
                    });
                    match kind {
                        Some("consumable") => ("a potion", true),
                        Some("food") => ("food", true),
                        Some("tool") => ("a tool", false),
                        Some("ammo") => ("an arrow", false),
                        Some("watering-can") => ("a watering can", false),
                        Some("water-pouch") => ("a water pouch", false),
                        _ => continue,
                    }
                };
                let Some(visual) = item.get("visual") else { continue };
                // written in place, or the name of a look of this mod's (another mod's is not read)
                let look = match visual.as_str() {
                    Some(name) => {
                        let own = m.id.as_deref().and_then(|id| name.strip_prefix(id)?.strip_prefix(':')).unwrap_or(name);
                        match looks.get(own) {
                            Some(look) => *look,
                            None => continue,
                        }
                    }
                    None => visual,
                };
                let Some(model) = look.get("model").filter(|x| x.as_str().is_some_and(is_guid)) else { continue };
                if look.get("animated").is_some() {
                    continue;
                }
                let span = if visual.as_str().is_some() { visual.span } else { model.span };
                // An effect on a wing never promotes a rigid ground model to a skinned wing.
                if item.get("tool").and_then(|t| t.get("harvests")).and_then(Node::as_str) == Some("glider") {
                    if item.get("tweak").is_none_or(|t| t.get("equipment.placedEntity").is_none()) {
                        out.push(Diagnostic::new(&f.display, codes::LOOK_GROUND_ONLY, span, &format!(
                            "block \"{}\": its model shows lying on the ground only, not as the wing: a wing is a skinned model. Name one in \"animated\": {{ \"model\": ... }}", b.key)));
                    }
                    continue;
                }
                let carried = hand_less && look.get("carry").is_some();
                if carried || look.get("vfx").is_some() || item.get("tweak").is_some_and(|t| t.get("equipment.visualEntity").is_some()) {
                    continue;
                }
                let why = if hand_less {
                    format!("the game holds {noun} in no hand. Give the look a \"carry\" (Kiln then makes a held template with your model; \"None\" holds it plainly)")
                } else {
                    format!("{noun} keeps the held model of the game item it starts from. Give the look a \"vfx\" (Kiln then makes a held template with your model)")
                };
                out.push(Diagnostic::new(&f.display, codes::LOOK_GROUND_ONLY, span, &format!(
                    "block \"{}\": its model shows lying on the ground only, not in the hand: {why}, or point \"tweak\": {{ \"equipment.visualEntity\": ... }} at a template of your own", b.key)));
            }
        }
        // KL317. Round only counts ContainerBlock.Slots and FurnitureStorage.Slots can read. The schema reports decimals and overflow.
        let section = |name: &str| f.root.as_ref().and_then(|r| r.get(name)).and_then(Node::as_object).into_iter().flatten();
        let holders = section("containers").map(|b| (b, Some(&b.value))).chain(section("gameFurniture").map(|b| (b, b.value.get("holds"))));
        for (b, holds) in holders {
            let Some(slots) = holds.and_then(|h| h.get("slots")) else { continue };
            let super::json::Value::Number(_, raw) = &slots.value else { continue };
            let Ok(asked) = raw.parse::<i32>() else { continue };
            let gets = (asked.clamp(1, 128) + 7) / 8 * 8;
            if gets != asked {
                let unit = if asked == 1 { "slot" } else { "slots" };
                let why = if asked > 128 { "a chest has at most 128 slots" } else { "the game uses rows of 8" };
                out.push(Diagnostic::new(&f.display, codes::CONTAINER_SLOTS, slots.span,
                    &format!("block \"{}\" asks for {asked} {unit} and gets {gets} because {why}", b.key)));
            }
        }
        // KL406: a rolled item's recipe tooltip shows what a craft does not make (Kiln.Blocks refuses it at load)
        for section in ["weapons", "wands", "armor", "items", "stations"] {
            for b in f.root.as_ref().and_then(|r| r.get(section)).and_then(Node::as_object).into_iter().flatten() {
                if let Some(rolled) = b.value.get("loot").and_then(|l| l.get("rolled")).filter(|x| x.as_bool() == Some(true))
                    && b.value.get("recipe").is_some()
                {
                    out.push(Diagnostic::new(&f.display, codes::CRAFTED_ROLLED, rolled.span, &format!("block \"{}\" has a recipe and \"rolled\": true: a craft comes out as the lowest allowed rarity or a random level while the recipe tooltip shows its rarity and lowest level; Kiln.Blocks refuses it. Give it a recipe or roll it, not both", b.key)));
                }
            }
        }
    }
    rarity_rolls_crafted(out, m, &files);
}

/// Numeric relationships cannot be expressed by draft-2020-12's scalar bounds. Keep these aligned with the
/// runtime compilers using schema/fixtures/block-shapes.json (also compiled by Kiln.Blocks.Tests).
fn block_relations(out: &mut Out, file: &str, n: &Node, kind: &str, ptr: &str) {
    if let Some(a) = n.as_array() {
        for (i, child) in a.iter().enumerate() { block_relations(out, file, child, kind, &format!("{ptr}/{i}")); }
        return;
    }
    let Some(obj) = n.as_object() else { return };
    let number = |key: &str| n.get(key).and_then(Node::as_f64);
    let mut check = |field: &str, bad: bool, message: String| {
        if bad {
            let at = n.get(field).unwrap_or(n);
            out.push(Diagnostic::new(file, codes::SCHEMA_RULE, at.span, &message).pointer(&format!("{ptr}/{}", ptr_seg(field))));
        }
    };
    match kind {
        "behaviour" | "behaviours" => {
            let mut names = HashSet::new();
            for (i, attack) in n.get("attacks").and_then(Node::as_array).into_iter().flatten().enumerate() {
                if attack.as_object().is_none() { continue; }
                let name = attack.str_of("name").map(str::to_owned).unwrap_or_else(|| format!("attack{i}"));
                if !names.insert(name.clone()) {
                    out.push(Diagnostic::new(file, codes::SCHEMA_RULE, attack.span, &format!("two attacks are called {name}"))
                        .pointer(&format!("{ptr}/attacks/{i}/name")));
                }
            }
        }
        "attacks" => {
            let range = number("range").unwrap_or(2.5);
            check("minRange", number("minRange").is_some_and(|v| v >= range), format!("minRange must be at least 0 and less than range {range}"));
            if let Some(length) = number("length") {
                check("hitAt", number("hitAt").unwrap_or(0.5) >= length, format!("hitAt must be at least 0 and less than length {length}"));
            }
        }
        // a body's colliders only: a ball or capsule for cloth and bone lines says its "type" and has no height
        "colliders" if n.get("type").is_none() && n.str_of("shape").unwrap_or("capsule") == "capsule" => {
            check("height", number("height").unwrap_or(2.0) < 2.0 * number("radius").unwrap_or(0.5), "a capsule must be at least as high as it is wide (height >= 2 * radius)".into());
        }
        "hitShapes" => {
            if let Some(ori) = n.get("orientation").and_then(Node::as_array)
                && ori.len() == 4
            {
                let norm2: f64 = ori.iter().filter_map(Node::as_f64).map(|x| x * x).sum();
                check("orientation", !norm2.is_finite() || norm2 <= 1e-12, "orientation quaternion must be finite and non-zero".into());
            }
            if let Some(name) = n.str_of("name") {
                check("name", name.contains('\0') || name.len() > 63, "hit shape name must be at most 63 UTF-8 bytes without NUL".into());
            }
        }
        "roam" | "flee" => {
            check("min", number("min").zip(number("max")).is_some_and(|(lo, hi)| lo > hi), "min must be at most max".into());
        }
        "blendPoints" => {
            for point in obj {
                if !point.key.trim().parse::<f64>().is_ok_and(f64::is_finite) {
                    out.push(Diagnostic::new(file, codes::SCHEMA_RULE, point.key_span, "a blend input position must be a finite number")
                        .pointer(&format!("{ptr}/{}", ptr_seg(&point.key))));
                }
            }
        }
        "move" => {
            check("hitAt", number("hitAt").zip(number("length")).is_some_and(|(hit, len)| hit >= len), "hitAt must be more than 0 and less than length".into());
        }
        "loot" => {
            check("stackMax", number("stackMax").zip(number("stackMin")).is_some_and(|(hi, lo)| hi < lo), "stackMax must be at least stackMin".into());
        }
        "entries" => {
            check("countMax", number("countMax").is_some_and(|hi| hi < number("countMin").unwrap_or(1.0)), "countMax must be at least countMin".into());
        }
        "tables" => {
            // DropPlace defaults countMax to 1; a LootEntry instead defaults it to countMin.
            check("countMax", number("countMax").unwrap_or(1.0) < number("countMin").unwrap_or(1.0), "countMax (default 1) must be at least countMin".into());
        }
        // texts per language (0.2.0-dev.33.23): a status (a section's, or inline where a status may be), a spell and its eternal, a perk, an ability
        "statuses" | "status" | "removes" | "keeps" | "feeds" => texts_need_english(out, file, n, ptr, "a status", n.str_of("description")),
        "abilities" => texts_need_english(out, file, n, ptr, "an ability", n.str_of("description")),
        "perks" => {
            // Kiln.Blocks writes a perk's description from its modifies when there is more than one and it gives none
            let stats = n.get("modifies").and_then(Node::as_object).is_some_and(|m| m.len() > 1);
            let english = if n.get("description").is_some() { n.str_of("description") } else if stats { Some("stats") } else { None };
            texts_need_english(out, file, n, ptr, "a perk", english);
        }
        "spells" => {
            texts_need_english(out, file, n, ptr, "a spell", n.str_of("description"));
            if let Some(eternal) = n.get("eternal").filter(|e| e.as_object().is_some()) {
                // the twin without a description of its own shows the spell's
                let english = if eternal.get("description").is_some() { eternal.str_of("description") } else { n.str_of("description") };
                texts_need_english(out, file, eternal, &format!("{ptr}/eternal"), "an eternal spell", english);
            }
        }
        _ => {}
    }
    for member in obj {
        let key = member.key.as_str();
        // A section is a map of names, not itself a block. Its entries (and inline parts/arrays) use the same checks.
        if ptr.is_empty() {
            for entry in member.value.as_object().into_iter().flatten() {
                block_relations(out, file, &entry.value, key, &format!("/{}/{}", ptr_seg(key), ptr_seg(&entry.key)));
            }
            continue;
        }
        let child_kind = match (kind, key) {
            ("blend", "clips") => "blendPoints",
            (_, "primary" | "heavy" | "heavyAir" | "dodgeAttack" | "jumpAttack" | "plungeAttack" | "block" | "parry" | "special" | "execution" | "sneakAttack") => "move",
            _ => key,
        };
        block_relations(out, file, &member.value, child_kind, &format!("{ptr}/{}", ptr_seg(key)));
    }
}

/// A language's description in a block's `texts` (spells and their eternal, statuses, perks, abilities: 0.2.0-dev.33.23) needs the block's
/// own English description: it is what every language without its own shows, and without it those would show the text of the game status,
/// perk or spell the block starts from. Kiln.Blocks refuses such a block at load (BlockTexts.Check); the schema cannot say it. A blank
/// text is none.
fn texts_need_english(out: &mut Out, file: &str, n: &Node, ptr: &str, what: &str, english: Option<&str>) {
    if english.is_some_and(|e| !e.trim().is_empty()) {
        return;
    }
    for language in n.get("texts").and_then(Node::as_object).into_iter().flatten() {
        let Some(description) = language.value.get("description").filter(|d| d.as_str().is_some_and(|t| !t.trim().is_empty())) else { continue };
        out.push(Diagnostic::new(file, codes::SCHEMA_RULE, description.span, &format!(
            "texts.{}.description: give {what} a description too: it is the English text, and what every language without its own shows (without it they would show the game's text it starts from)",
            language.key)).pointer(&format!("{ptr}/texts/{}/description", ptr_seg(&language.key))));
    }
}

/// KL406 for rarity rolls: a rule that rolls crafts (sources "craft", the default) of an item this mod gives a recipe. The
/// recipe tooltip shows the item's own rarity while a craft comes out at a rolled one (docs/kiln/modding/item-blocks.md
/// "Rarity at creation"). Items of this mod by block name, "<this mod>:name" and patterns over them; game items and other
/// mods' are not looked up here.
/// Windows' rows in blocks/*.json, what Kiln.Blocks' UI compiler refuses at load (dossier 09 §4.1): an id two rows of one window
/// share (rows inside tabs and a tree's node rows included; a tab's id is its tabs row's own), and a text field in a window that does
/// not take the keyboard (only an interactive window or a screen has it). The schema checks each row's own shape.
fn ui_rows(out: &mut Out, m: &LMod) {
    fn walk<'a>(rows: &'a Node, ptr: &str, keyboard: bool, ids: &mut HashMap<&'a str, Span>, found: &mut Vec<(Span, String, String)>) {
        for (i, row) in rows.as_array().into_iter().flatten().enumerate() {
            let here = format!("{ptr}/{i}");
            if let Some(id) = row.member("id").filter(|x| x.value.as_str().is_some()) {
                let name = id.value.as_str().unwrap_or_default();
                if ids.contains_key(name) {
                    found.push((id.value.span, format!("{here}/id"), format!("\"{name}\" is the id of another row of this window: ids are unique in a window, nested rows included (Kiln.Blocks refuses the window)")));
                } else {
                    ids.insert(name, id.value.span);
                }
            }
            if row.str_of("type") == Some("input") && !keyboard {
                found.push((row.span, here.clone(), "a text field needs the keyboard: put it in an interactive window or a screen (interactive: false only shows; Kiln.Blocks refuses the window)".into()));
            }
            for (t, tab) in row.get("tabs").and_then(Node::as_array).into_iter().flatten().enumerate() {
                if let Some(inner) = tab.get("rows") {
                    walk(inner, &format!("{here}/tabs/{t}/rows"), keyboard, ids, found);
                }
            }
            if let Some(inner) = row.get("nodeRows") {
                walk(inner, &format!("{here}/nodeRows"), keyboard, ids, found);
            }
        }
    }
    for f in m.files.iter().filter(|f| f.kind == "blocks") {
        for w in f.root.as_ref().and_then(|r| r.get("windows")).and_then(Node::as_object).into_iter().flatten() {
            let screen = w.value.str_of("kind") == Some("screen");
            let keyboard = screen || w.value.get("interactive").and_then(Node::as_bool) != Some(false);
            let (mut ids, mut found) = (HashMap::new(), Vec::new());
            if let Some(rows) = w.value.get("rows") {
                walk(rows, &format!("/windows/{}/rows", super::json::ptr_seg(&w.key)), keyboard, &mut ids, &mut found);
            }
            for (span, pointer, message) in found {
                out.push(Diagnostic::new(&f.display, codes::UI_ROW, span, &format!("window {}: {message}", w.key)).pointer(&pointer));
            }
        }
    }
}

fn rarity_rolls_crafted(out: &mut Out, m: &LMod, files: &[&LFile]) {
    let mut crafted: Vec<String> = vec![];
    for f in files {
        let Some(root) = f.root.as_ref() else { continue };
        for section in ["weapons", "wands", "armor", "items", "stations"] {
            for b in root.get(section).and_then(Node::as_object).into_iter().flatten() {
                if b.value.get("recipe").is_some() {
                    crafted.push(b.key.clone());
                }
            }
        }
        for b in root.get("recipes").and_then(Node::as_object).into_iter().flatten() {
            if let Some(o) = b.value.str_of("output") {
                crafted.push(o.to_string());
            }
        }
    }
    if crafted.is_empty() {
        return;
    }
    let own = m.id.as_deref().map(|id| format!("{id}:"));
    for f in files {
        let Some(root) = f.root.as_ref() else { continue };
        for rule in root.get("rarityRolls").and_then(Node::as_object).into_iter().flatten() {
            let sources = rule.value.str_of("sources").unwrap_or("craft, loot");
            if !sources.split(',').any(|s| s.trim() == "craft") {
                continue;
            }
            for it in rule.value.get("items").and_then(Node::as_array).into_iter().flatten() {
                let Some(raw) = it.as_str() else { continue };
                let name = match &own {
                    Some(p) if raw.starts_with(p.as_str()) => &raw[p.len()..],
                    _ if raw.contains(':') => continue,
                    _ => raw,
                };
                let hits: Vec<&String> = if suggest::has_wild(name) {
                    crafted.iter().filter(|c| suggest::glob_ci(name, c)).collect()
                } else {
                    crafted.iter().filter(|c| c.as_str() == name).collect()
                };
                if let Some(first) = hits.first() {
                    let more = if hits.len() > 1 { format!(" (and {} more)", hits.len() - 1) } else { String::new() };
                    out.push(Diagnostic::new(&f.display, codes::CRAFTED_ROLLED, it.span, &format!("rarity roll \"{}\" rolls crafts of \"{first}\"{more}, which has a recipe: the recipe tooltip shows the item's own rarity while a craft comes out at a rolled one; leave \"craft\" out of \"sources\" to keep crafts as the tooltip says", rule.key)));
                }
            }
        }
    }
}

/// A copied game VFX still takes the parameters of its base resource (VfxData.LowerGameOrCopy).
fn vfx_copies(mods: &[LMod]) -> HashMap<String, &str> {
    let mut copies = HashMap::new();
    for m in mods {
        for f in m.files.iter().filter(|f| f.kind == "blocks") {
            for copy in f.root.as_ref().and_then(|r| r.get("resourceCopies")).and_then(Node::as_object).into_iter().flatten() {
                if copy.value.get("type").and_then(Node::as_str) != Some("keen::VfxResource") {
                    continue;
                }
                let Some(base) = copy.value.get("resource").and_then(Node::as_str) else { continue };
                if let Some(id) = &m.id {
                    copies.insert(format!("{id}:{}", copy.key), base);
                }
                if let Some(guid) = copy.value.get("guid").and_then(Node::as_str).filter(|g| is_guid(g)) {
                    copies.insert(guid.to_ascii_lowercase(), base);
                }
            }
        }
    }
    copies
}

/// The play settings every VFX block takes (`VfxParameterBlock.Names` in Kiln.Blocks).
const KILN_VFX_PARAMETERS: [&str; 14] = [
    "color", "size", "speed", "brightness", "count", "age", "number0", "number1", "number2", "number3", "number4", "number5", "number6", "number7",
];

/// One `vfx` field of a blocks file: "burst", "other-mod:burst", "game:<name>", a GUID, or { "name": ..., "parameters": ... }.
struct VfxUse<'a> {
    name: &'a str,
    span: Span,
    parameters: Option<&'a Node>,
    /// `"tint"` and `"size"` (0.2.0-dev.32.37): a game VFX's colour and size parameters, a VFX block's `color` and `size`.
    tint: Option<&'a Node>,
    size: Option<&'a Node>,
}

impl VfxUse<'_> {
    /// The game's own VFX: "game:<name>" or a bare GUID. Everything else has to be on the player's game through a mod.
    fn is_game(&self) -> bool {
        self.name.starts_with("game:") || is_guid(self.name)
    }
    /// A GUID or a name, without the prefix.
    fn game_name(&self) -> &str {
        self.name.strip_prefix("game:").unwrap_or(self.name)
    }
}

/// Every `vfx` field below a blocks file's root, leaving out the root's own `vfx` section of definitions.
fn vfx_uses(root: &Node) -> Vec<VfxUse<'_>> {
    fn go<'a>(n: &'a Node, out: &mut Vec<VfxUse<'a>>) {
        if let Some(o) = n.as_object() {
            for mm in o {
                if mm.key == "vfx" {
                    let name = mm.value.as_str().map(|t| (t, mm.value.span)).or_else(|| mm.value.get("name").and_then(|x| x.as_str().map(|t| (t, x.span))));
                    if let Some((name, span)) = name {
                        out.push(VfxUse {
                            name,
                            span,
                            parameters: mm.value.get("parameters"),
                            tint: mm.value.get("tint"),
                            size: mm.value.get("size"),
                        });
                    }
                    continue;
                }
                go(&mm.value, out);
            }
        } else if let Some(a) = n.as_array() {
            for x in a {
                go(x, out);
            }
        }
    }
    let mut out = vec![];
    for mm in root.as_object().into_iter().flatten().filter(|m| m.key != "vfx") {
        // a section's blocks: the key is the block's name, which says nothing about what it is
        for b in mm.value.as_object().into_iter().flatten() {
            go(&b.value, &mut out);
        }
    }
    out
}

/// The game's numbers and what its VFX system holds (`GameCounts` and `Capacity` in native/services/vfx/cook/vfxcook.h, the game's own as on client 27410447).
/// Every limit is a fatal abort in the game; Kiln refuses a mod that would reach one, and this says so before it is deployed.
mod vfx_limits {
    pub const GAME_VFX: u64 = 1611;
    pub const GAME_MESHES: u64 = 655;
    pub const GAME_SOUNDS: u64 = 6;
    pub const GAME_MESH_BYTES: u64 = 17_789_548;
    pub const VFX: u64 = 2048; // the table the game makes
    pub const VFX_LARGER: u64 = 4096; // the one Kiln can make it make (native/services/vfx/expand.h)
    pub const VFX_LARGER_SINCE: &str = "0.2.0-dev.33.29";
    pub const MESHES: u64 = 1024;
    pub const SOUNDS: u64 = 16;
    pub const MESH_BYTES: u64 = 0x110_0000;
    pub const MESH_MARGIN: u64 = 16_384;
    /// The size of a built-in mesh. `quad` and `quad-xz` are the only meshes a block can name today.
    pub const QUAD_BYTES: u64 = 140;
}

/// What a set of mods asks of the VFX system.
#[derive(Debug, Default, Clone, PartialEq)]
struct VfxNeed {
    vfx: u64,
    meshes: u64,
    mesh_bytes: u64,
    sounds: u64,
}

/// What is over, as sentences: empty when it all fits. `game_vfx`: the catalog's count when there is one.
fn vfx_over_budget(need: &VfxNeed, game_vfx: u64) -> Vec<String> {
    use vfx_limits::*;
    let mut over = vec![];
    let room = |cap: u64, used: u64| cap.saturating_sub(used);
    let vfx_room = room(VFX_LARGER, game_vfx);
    if need.vfx > vfx_room {
        over.push(format!("{} new VFX, and the game has room for {vfx_room} ({VFX_LARGER} less its {game_vfx})", need.vfx));
    }
    let mesh_room = room(MESHES, GAME_MESHES);
    if need.meshes > mesh_room {
        over.push(format!("{} new meshes, and the game has room for {mesh_room} ({MESHES} less its {GAME_MESHES})", need.meshes));
    }
    let bytes_room = room(MESH_BYTES, GAME_MESH_BYTES + MESH_MARGIN);
    if need.mesh_bytes > bytes_room {
        over.push(format!("{} bytes of VFX mesh memory, and all mods share {bytes_room}", need.mesh_bytes));
    }
    let sound_room = room(SOUNDS, GAME_SOUNDS);
    if need.sounds > sound_room {
        over.push(format!("{} sounds in VFX, and the game has room for {sound_room} ({SOUNDS} less its {GAME_SOUNDS})", need.sounds));
    }
    over
}

/// More VFX than the game's own table has room for, and no more than the larger one has: fine, on a Kiln that makes it.
fn vfx_needs_larger_table(new_vfx: u64, game_vfx: u64) -> Option<String> {
    use vfx_limits::*;
    let own = VFX.saturating_sub(game_vfx);
    (new_vfx > own && new_vfx <= VFX_LARGER.saturating_sub(game_vfx)).then(|| {
        format!(
            "{new_vfx} new VFX, more than the {own} the game's own table has room for: that needs Kiln {VFX_LARGER_SINCE} or newer, which makes the table for {VFX_LARGER} (\"kiln\": \">={VFX_LARGER_SINCE}\" in \"dependencies\")"
        )
    })
}

/// What one mod's blocks files ask for, by what is shared: a mesh or a sound counts once however many blocks name it.
fn vfx_need(mods: &[LMod]) -> VfxNeed {
    let mut blocks = 0u64;
    let mut meshes = HashSet::new();
    let mut sounds = HashSet::new();
    for m in mods {
        for f in m.files.iter().filter(|f| f.kind == "blocks") {
            for b in f.root.as_ref().and_then(|r| r.get("vfx")).and_then(Node::as_object).into_iter().flatten() {
                blocks += 1;
                if let Some(s) = b.value.str_of("sound") {
                    sounds.insert(s.to_string());
                }
                for p in b.value.get("particles").and_then(Node::as_array).into_iter().flatten() {
                    meshes.insert(p.str_of("mesh").unwrap_or("quad").to_string());
                }
            }
        }
    }
    let n = meshes.len() as u64;
    VfxNeed { vfx: blocks, meshes: n, mesh_bytes: n * vfx_limits::QUAD_BYTES, sounds: sounds.len() as u64 }
}

/// A PNG's size from its header. None: not a PNG, which other rules say.
fn png_size(p: &Path) -> Option<(u32, u32)> {
    if super::isolated() {
        return None;
    }
    use std::io::Read;
    let mut head = [0u8; 24];
    std::fs::File::open(p).ok()?.read_exact(&mut head).ok()?;
    if head[..8] != PNG[..] || head[12..16] != *b"IHDR" {
        return None;
    }
    Some((u32::from_be_bytes(head[16..20].try_into().ok()?), u32::from_be_bytes(head[20..24].try_into().ok()?)))
}

/// What a PNG's header chunks say: size, bits, colour type, and whether it's tagged sRGB or linear.
struct PngInfo {
    w: u32,
    h: u32,
    depth: u8,
    colour: u8,
    srgb: bool,
    linear: bool,
}

fn png_info(p: &Path) -> Option<PngInfo> {
    if super::isolated() {
        return None;
    }
    let data = std::fs::read(p).ok()?;
    if data.len() < 33 || data[..8] != PNG[..] || data[12..16] != *b"IHDR" {
        return None;
    }
    let be = |at: usize| u32::from_be_bytes(data[at..at + 4].try_into().unwrap_or_default());
    let mut info = PngInfo { w: be(16), h: be(20), depth: data[24], colour: data[25], srgb: false, linear: false };
    let mut at = 8;
    while at + 12 <= data.len() {
        let (len, kind) = (be(at) as usize, &data[at + 4..at + 8]);
        if kind == b"IDAT" || at + 12 + len > data.len() {
            break;
        }
        match kind {
            b"sRGB" | b"iCCP" => info.srgb = true,
            // gAMA is 1/gamma x 100000: 45455 is sRGB's, 100000 linear
            b"gAMA" if len == 4 => match be(at + 8) {
                40000..=50000 => info.srgb = true,
                90000..=110000 => info.linear = true,
                _ => {}
            },
            _ => {}
        }
        at += 12 + len;
    }
    Some(info)
}

/// KL333 over one mod: the PNGs of building surfaces, as kiln.surfaces will cook them on each client. A file that isn't there or isn't a PNG is
/// KL501 or KL503, from the schema.
fn surfaces(out: &mut Out, m: &LMod) {
    for f in m.files.iter().filter(|f| f.kind == "blocks") {
        let Some(root) = &f.root else { continue };
        let mut found: Vec<(&Node, String)> = Vec::new();
        for b in root.get("surfaces").and_then(Node::as_object).into_iter().flatten() {
            found.push((&b.value, format!("/surfaces/{}", ptr_seg(&b.key))));
        }
        for section in ["buildingMaterials", "materialTweaks"] {
            for b in root.get(section).and_then(Node::as_object).into_iter().flatten() {
                if let Some(s) = b.value.get("surface").filter(|s| s.as_object().is_some()) {
                    found.push((s, format!("/{section}/{}/surface", ptr_seg(&b.key))));
                }
            }
        }
        for (s, at) in found {
            for part in ["side", "top", "bottom", "edge", "edgeTop", "noise"] {
                let Some(layer) = s.get(part).filter(|l| l.as_object().is_some()) else { continue };
                for key in ["albedo", "emissive", "normal", "roughness", "metallic", "reflectance", "height", "ao"] {
                    let Some(v) = layer.get(key) else { continue };
                    let Some((name, span)) = v.as_str().map(|t| (t, v.span)).or_else(|| v.get("map").and_then(|x| x.as_str().map(|t| (t, x.span)))) else { continue };
                    if name.starts_with('#') {
                        continue;
                    }
                    let Some(p) = png_info(&normalize(&m.root.join(name.replace('\\', "/")))) else { continue };
                    let ptr = format!("{at}/{part}/{key}");
                    let colour = matches!(key, "albedo" | "emissive");
                    let a = if matches!(key, "albedo" | "emissive" | "ao") { "an" } else { "a" };
                    let mut say = |sev: Severity, text: String| out.push(Diagnostic::new(&f.display, codes::SURFACE_TEXTURE, span, &text).severity(sev).pointer(&ptr));
                    if !p.w.is_power_of_two() || !p.h.is_power_of_two() {
                        say(Severity::Error, format!("{name}: {}x{} is not a power of two on both sides (kiln.surfaces refuses this surface, and the material looks like Rough Stone)", p.w, p.h));
                        continue;
                    }
                    if p.w.min(p.h) < 4 || p.w.max(p.h) > 16384 {
                        say(Severity::Error, format!("{name}: {}x{} is outside 4..16384 (kiln.surfaces refuses this surface, and the material looks like Rough Stone)", p.w, p.h));
                        continue;
                    }
                    if p.w.max(p.h) > 4096 {
                        say(Severity::Warning, format!("{name}: {}x{} is larger than 4096 (high memory and cook time)", p.w, p.h));
                    }
                    let grey = matches!(p.colour, 0 | 4);
                    if key == "normal" && grey {
                        say(Severity::Warning, format!("{name} is greyscale: a normal map's red and green are its direction, so this one is flat"));
                    } else if !colour && key != "normal" && !grey {
                        say(Severity::Info, format!("{name} is in colour: {a} {key} map's red channel is read and the rest is ignored; save it as greyscale"));
                    }
                    if colour && p.linear {
                        say(Severity::Warning, format!("{name} is tagged linear, but {a} {key} map is read as sRGB colour: it will look brighter than in your editor"));
                    } else if !colour && p.srgb {
                        say(Severity::Info, format!("{name} is tagged sRGB; {a} {key} map's values are read as they are, as linear data"));
                    }
                    if p.depth == 16 {
                        say(Severity::Info, format!("{name} has 16 bits a channel: it is read at 8"));
                    }
                }
            }
        }
    }
}

fn colour_text(t: &str) -> bool {
    let h = t.strip_prefix('#').unwrap_or(t);
    matches!(h.len(), 6 | 8) && h.bytes().all(|b| b.is_ascii_hexdigit())
}

/// A parameter's value as a block says it: a number is a float, `{"int": n}` an int, `[x, y, z]` a float3, `"#rrggbb"` a colour.
fn vfx_value_type(v: &Node) -> Option<&'static str> {
    if v.as_f64().is_some() {
        return Some("float");
    }
    if let Some(t) = v.as_str() {
        return colour_text(t).then_some("color");
    }
    if let Some(a) = v.as_array() {
        return (a.len() == 3 && a.iter().all(|x| x.as_f64().is_some())).then_some("float3");
    }
    v.get("int").filter(|x| x.as_f64().is_some()).map(|_| "int")
}

/// A parameter's name as Kiln matches it: FNV-1a of the name, or `"#1a2b3c4d"`, the hash itself (a parameter whose name is not known).
fn vfx_parameter_hash(name: &str) -> u32 {
    match name.strip_prefix('#') {
        Some(h) if h.len() == 8 => u32::from_str_radix(h, 16).unwrap_or_else(|_| fnv1a(name.as_bytes())),
        _ => fnv1a(name.as_bytes()),
    }
}

/// The newest hook ABI stamp ("kiln-vfx-hooks-<n>") of a mod's compiled modules under shaders/ (`shader build` writes them to
/// shaders/build; `*.linked.spv` is only for looking at), with the first module that has an ABI of 2 or more.
fn newer_hook_module(dir: &Path, depth: u32) -> Option<PathBuf> {
    const STAMP: &[u8] = b"kiln-vfx-hooks-";
    let mut entries: Vec<PathBuf> = std::fs::read_dir(dir).ok()?.flatten().map(|e| e.path()).collect();
    entries.sort();
    for p in entries {
        if p.is_dir() {
            if depth < 4 && let Some(found) = newer_hook_module(&p, depth + 1) {
                return Some(found);
            }
            continue;
        }
        let name = p.file_name().and_then(|n| n.to_str()).unwrap_or("");
        // a hook module is small (Kiln refuses a large one): a larger file is not one
        if !name.ends_with(".spv") || name.ends_with(".linked.spv") || std::fs::metadata(&p).map_or(true, |d| d.len() > 1 << 20) {
            continue;
        }
        let Ok(bytes) = std::fs::read(&p) else { continue };
        if bytes.windows(STAMP.len() + 1).any(|w| w.starts_with(STAMP) && (b'2'..=b'9').contains(&w[STAMP.len()])) {
            return Some(p);
        }
    }
    None
}

/// KL326: a module of hook ABI 2 (its hook reads what 0.2.0-dev.33.28 added to KilnContext) is not linked by an older Kiln, which
/// draws the particle without it, so a manifest that still lets one load the mod is told what to write.
fn hook_modules(out: &mut Out, m: &LMod) {
    let Some(mf) = m.manifest().filter(|f| f.kind == "manifest") else { return };
    let (Some(root), Ok(text)) = (&mf.root, std::str::from_utf8(&mf.bytes)) else { return };
    let Ok(manifest) = crate::manifest::parse_kiln(text) else { return };
    let Some(before) = crate::semver::SemVersion::try_parse("0.2.0-dev.33.27") else { return };
    let floor = manifest.dependencies.iter().any(|d| {
        d.id == "kiln" && !d.optional && crate::semver::VersionRange::try_parse(&d.range).is_ok_and(|r| !r.satisfies_kiln(&before))
    });
    if floor {
        return;
    }
    let Some(module) = newer_hook_module(&m.root.join("shaders"), 0) else { return };
    let shown = module.strip_prefix(&m.root).unwrap_or(&module).to_string_lossy().replace('\\', "/");
    let stated = root.get("dependencies").and_then(|d| d.get("kiln"));
    let span = stated.map_or(root.span, |n| n.span);
    let mut d = Diagnostic::new(&mf.display, codes::VFX_HOOK_KILN, span, &format!(
        "{shown} has a hook that reads the particle's index, the camera or the effect's numbers, new in Kiln 0.2.0-dev.33.28: an older Kiln loads this mod and draws those particles without the hook. Write \"kiln\": \">=0.2.0-dev.33.28\" under \"dependencies\""
    ));
    // a range of several parts (an upper bound) is the author's to rewrite: the fix would drop the rest of it
    if let Some(n) = stated.filter(|n| n.as_str().is_some_and(|r| !r.trim().contains(|c: char| c.is_whitespace() || "<|,".contains(c)))) {
        d = d.with_fix(Fix::new("Require Kiln 0.2.0-dev.33.28", vec![TextEdit::new(&mf.display, n.span, "\">=0.2.0-dev.33.28\"")]));
    }
    out.push(d);
}

/// KL320 to KL325 over one mod. Returns how many references a missing catalog left unchecked.
fn vfx(out: &mut Out, m: &LMod, cat: Option<&Catalog>) -> usize {
    let mut skipped = 0;
    let files: Vec<&LFile> = m.files.iter().filter(|f| f.kind == "blocks").collect();
    for f in &files {
        let Some(root) = &f.root else { continue };
        for b in root.get("vfx").and_then(Node::as_object).into_iter().flatten() {
            for (i, p) in b.value.get("particles").and_then(Node::as_array).into_iter().flatten().enumerate() {
                // an additive sprite of nothing: since 0.2.0-dev.32.37 the builder gives it the game's soft round glow
                let additive = p.get("blend").and_then(Node::as_str) == Some("additive");
                let quad = p.get("mesh").is_none_or(|m| m.as_str() == Some("quad"));
                if additive && quad && ["texture", "material", "flipbook", "shader"].iter().all(|k| p.get(k).is_none()) {
                    out.push(Diagnostic::new(&f.display, codes::VFX_UNTEXTURED, p.span,
                        "an additive particle with no texture draws the game's soft round glow (white, fading out at its edge): give it a texture for a shape of its own")
                        .pointer(&format!("/vfx/{}/particles/{i}", ptr_seg(&b.key))));
                }
                let Some(tex) = p.get("texture") else { continue };
                let Some(file) = tex.as_str().map(|t| (t, tex.span)).or_else(|| tex.get("file").and_then(|x| x.as_str().map(|t| (t, x.span)))) else { continue };
                let (name, span) = file;
                let Some((w, h)) = png_size(&normalize(&m.root.join(name.replace('\\', "/")))) else { continue };
                let at = format!("/vfx/{}/particles/{i}/texture", ptr_seg(&b.key));
                if !w.is_power_of_two() || !h.is_power_of_two() {
                    out.push(Diagnostic::new(&f.display, codes::VFX_TEXTURE, span, &format!("{name}: {w}x{h} is not a power of two on both sides (Kiln refuses this block)")).pointer(&at));
                    continue;
                }
                if w.min(h) < 4 || w.max(h) > 16384 {
                    out.push(Diagnostic::new(&f.display, codes::VFX_TEXTURE, span, &format!("{name}: {w}x{h} is outside 4..16384 (Kiln refuses this block)")).pointer(&at));
                    continue;
                }
                if w.max(h) > 2048 {
                    // BC7: a byte a pixel, and a third more for the mip levels
                    let mib = u64::from(w) * u64::from(h) * 4 / 3 / (1 << 20);
                    out.push(Diagnostic::new(&f.display, codes::VFX_TEXTURE, span, &format!("{name}: {w}x{h} is larger than 2048: it takes about {mib} MiB of the texture pool all mods' effects share, and an effect whose texture finds no room there is invisible")).severity(Severity::Warning).pointer(&at));
                }
                if let Some(grid) = p.get("flipbook") {
                    let side = |k: &str| grid.get(k).and_then(Node::as_f64).map_or(1, |v| v as u32);
                    let (c, r) = (side("columns"), side("rows"));
                    if c > 0 && r > 0 && (w % c != 0 || h % r != 0) {
                        out.push(Diagnostic::new(&f.display, codes::VFX_FLIPBOOK, grid.span, &format!("{name}: {w}x{h} doesn't divide into {c} columns and {r} rows: frames will be cut")).pointer(&format!("/vfx/{}/particles/{i}/flipbook", ptr_seg(&b.key))));
                    }
                }
            }
        }
        // A material's maps: what the builder refuses, said earlier. Bigger than a particle's, as a surface is close to the camera.
        for b in root.get("materials").and_then(Node::as_object).into_iter().flatten() {
            let map = |key: &'static str| {
                let v = b.value.get(key)?;
                let file = v.get("map").unwrap_or(v);
                let name = file.as_str()?;
                (key != "emissive" || !name.starts_with('#')).then_some((key, name, file.span))
            };
            let surface = |(key, path)| {
                let file = b.value.get("subsurface")?.get(key)?;
                Some((path, file.as_str()?, file.span))
            };
            let maps = ["albedo", "tintMask", "anisotropy", "height", "normal", "params", "metallicRoughness", "occlusion", "emissive"];
            let scattering = [("mask", "subsurface/mask"), ("thickness", "subsurface/thickness")];
            for (key, name, span) in maps.into_iter().filter_map(map).chain(scattering.into_iter().filter_map(surface)) {
                let Some((w, h)) = png_size(&normalize(&m.root.join(name.replace('\\', "/")))) else { continue };
                let at = format!("/materials/{}/{key}", ptr_seg(&b.key));
                if !w.is_power_of_two() || !h.is_power_of_two() {
                    out.push(Diagnostic::new(&f.display, codes::VFX_TEXTURE, span, &format!("{name}: {w}x{h} is not a power of two on both sides (Kiln refuses this block)")).pointer(&at));
                } else if w.min(h) < 4 || w.max(h) > 16384 {
                    out.push(Diagnostic::new(&f.display, codes::VFX_TEXTURE, span, &format!("{name}: {w}x{h} is outside 4..16384 (Kiln refuses this block)")).pointer(&at));
                } else if w.max(h) > 4096 {
                    out.push(Diagnostic::new(&f.display, codes::VFX_TEXTURE, span, &format!("{name}: {w}x{h} is larger than 4096 (high memory and cook time)")).severity(Severity::Warning).pointer(&at));
                }
            }
        }
        for u in vfx_uses(root) {
            let base = out.copied_vfx(m, u.name);
            if let Some(p) = u.parameters {
                if base.is_none() && !u.is_game() {
                    // a VFX block (a mod's own) takes Kiln's play settings
                    for mm in p.as_object().into_iter().flatten() {
                        if !KILN_VFX_PARAMETERS.contains(&mm.key.as_str()) {
                            out.push(Diagnostic::new(&f.display, codes::VFX_PARAMETER, mm.key_span, &format!("\"{}\" is a VFX block, which has no parameter \"{}\" (Kiln.Blocks refuses it); it has {} and number0 to number7", u.name, mm.key, KILN_VFX_PARAMETERS[..6].join(", "))).severity(Severity::Error));
                        }
                    }
                }
            }
            if base.is_none() && !u.is_game() {
                continue;
            }
            let Some(c) = cat.filter(|c| c.vfx_count > 0) else {
                skipped += 1;
                continue;
            };
            let key = base.unwrap_or_else(|| u.game_name());
            let lower = key.to_ascii_lowercase();
            let hit = c.vfx.get(if is_guid(key) { lower.as_str() } else { key });
            let Some(info) = hit else {
                let mut d = if is_guid(key) {
                    Diagnostic::new(&f.display, codes::VFX_REF, u.span, &format!("no game VFX with GUID {lower}: Kiln's guard ignores it, and nothing shows"))
                } else {
                    Diagnostic::new(&f.display, codes::VFX_REF, u.span, &format!("no game VFX \"{key}\" in the catalog"))
                };
                if !is_guid(key) {
                    let mut names: Vec<&str> = c.vfx.keys().map(String::as_str).filter(|n| !is_guid(n)).collect();
                    names.sort_unstable();
                    if let Some(b) = suggest::best(key, &names) {
                        d.message.push_str(&format!("; did you mean \"{b}\"?"));
                        d.fixes.push(Fix::new(&format!("Replace with \"game:{b}\""), vec![TextEdit::new(&f.display, u.span, &quote(&format!("game:{b}")))]));
                    }
                }
                out.push(d);
                continue;
            };
            if !is_guid(key) && !info.by_name {
                out.push(
                    Diagnostic::new(&f.display, codes::VFX_REF, u.span, &format!("\"{key}\" is the catalog's label for this VFX: nothing at run time finds it by that name; use its GUID"))
                        .with_fix(Fix::new("Replace with its GUID", vec![TextEdit::new(&f.display, u.span, &quote(&format!("game:{}", info.guid)))])),
                );
            }
            // Kiln.Blocks refuses these when the block loads (a game VFX by name: when content is ready); this says so before
            // a VFX that takes a model, a mesh or a joint collection gets no block of Kiln's (their references sit beside the block in the game's component)
            if let (Some(n), Some(r)) = (u.parameters.or(u.tint).or(u.size), info.params.iter().find(|p| matches!(p.ty.as_str(), "model" | "mesh" | "jointCollection"))) {
                let label = r.name.clone().unwrap_or_else(|| format!("#{:08x}", r.hash));
                out.push(Diagnostic::new(&f.display, codes::VFX_PARAMETER, n.span, &format!("{} has a {} parameter (\"{label}\"): Kiln writes no parameter block for a VFX that takes a model, a mesh or a joint collection (the game keeps their loaded references beside the block), so its parameters, tint and size are refused on every route, a summon's style too (Kiln.Blocks refuses it). Leave them out, or pick a VFX without one", info.name, r.ty)).severity(Severity::Error));
                continue;
            }
            if let Some(t) = u.tint {
                if !info.params.iter().any(|p| p.ty == "color") {
                    out.push(Diagnostic::new(&f.display, codes::VFX_PARAMETER, t.span, &format!("{} has no colour to tint (Kiln.Blocks refuses it)", info.name)).severity(Severity::Error));
                }
            }
            if let Some(z) = u.size {
                let sized = ["scaleMultiplier", "scale", "size"].iter().any(|n| info.params.iter().any(|p| p.ty == "float" && p.name.as_deref() == Some(*n)));
                if !sized {
                    out.push(Diagnostic::new(&f.display, codes::VFX_PARAMETER, z.span, &format!("{} has no size parameter (scaleMultiplier, scale or size; Kiln.Blocks refuses it): set what it has in \"parameters\"", info.name)).severity(Severity::Error));
                }
            }
            for mm in u.parameters.and_then(Node::as_object).into_iter().flatten() {
                let hash = vfx_parameter_hash(&mm.key);
                let Some(param) = info.params.iter().find(|p| p.hash == hash) else {
                    let known: Vec<&str> = info.params.iter().filter_map(|p| p.name.as_deref()).collect();
                    let unnamed = info.params.len() - known.len();
                    let mut d = Diagnostic::new(&f.display, codes::VFX_PARAMETER, mm.key_span, &format!(
                        "{} has no parameter \"{}\", and Kiln refuses the block when it loads; it has {}{}", info.name, mm.key,
                        if known.is_empty() { "no named ones".to_string() } else { known.join(", ") },
                        if unnamed > 0 { format!(" and {unnamed} without a known name") } else { String::new() }
                    ));
                    if let Some(b) = suggest::best(&mm.key, &known) {
                        d.message.push_str(&format!("; did you mean \"{b}\"?"));
                        d.fixes.push(Fix::new(&format!("Rename to \"{b}\""), vec![TextEdit::new(&f.display, mm.key_span, &quote(b))]));
                    }
                    out.push(d.severity(Severity::Error));
                    continue;
                };
                let Some(given) = vfx_value_type(&mm.value) else { continue };
                // Kiln fits a whole number to an unsigned, a true-or-false (0 or 1) or a float parameter (VfxLayout.Apply)
                let whole = mm.value.get("int").and_then(Node::as_f64);
                let fits = given == param.ty
                    || (given == "int" && matches!(param.ty.as_str(), "uint" | "float"))
                    || (given == "int" && param.ty == "bool" && matches!(whole, Some(v) if v == 0.0 || v == 1.0));
                if !fits {
                    let settable = matches!(param.ty.as_str(), "float" | "int" | "uint" | "bool" | "float3" | "color");
                    let how = match param.ty.as_str() {
                        "float" => "a number",
                        "int" | "uint" => "{\"int\": n}",
                        "bool" => "{\"int\": 0} or {\"int\": 1}",
                        "float3" => "[x, y, z]",
                        "color" => "\"#rrggbb\"",
                        _ => "",
                    };
                    let note = if settable { format!("write it as {how}") } else { format!("a block can't set {}", param.ty) };
                    let article = |t: &str| if t.starts_with(['a', 'e', 'i', 'o', 'u']) { "an" } else { "a" };
                    out.push(Diagnostic::new(&f.display, codes::VFX_PARAMETER, mm.value.span, &format!("\"{}\" of {} is {} {}, and this is {} {given}: Kiln refuses it when the block loads; {note}", mm.key, info.name, article(&param.ty), param.ty, article(given))).severity(Severity::Error));
                }
            }
        }
    }
    world_tables(out, m, &files, cat);
    // the budget: this mod with everything it is checked against. The first block of the file says it, once per mod
    if let Some((f, b)) = files.iter().find_map(|f| f.root.as_ref().and_then(|r| r.get("vfx")).and_then(Node::as_object).and_then(|o| o.first()).map(|b| (*f, b))) {
        let game = cat.map(|c| c.vfx_count as u64).filter(|n| *n > 0).unwrap_or(vfx_limits::GAME_VFX);
        let what = if out.mods.iter().filter(|x| !x.files.is_empty()).count() > 1 { "Together, the mods checked here ask for" } else { "This mod asks for" };
        let need = vfx_need(out.mods);
        if let Some(n) = vfx_needs_larger_table(need.vfx, game) {
            out.push(Diagnostic::new(&f.display, codes::VFX_BUDGET, b.key_span, &format!("{what} {n}")).severity(Severity::Info));
        }
        let over = vfx_over_budget(&need, game);
        if !over.is_empty() {
            out.push(Diagnostic::new(&f.display, codes::VFX_BUDGET, b.key_span, &format!("{what} {}: past a limit the game aborts, so Kiln refuses the mod that reaches it and none of its VFX load", over.join("; "))));
        }
    }
    skipped
}

/// The building-material ids every mod shares (kiln.worldtables, which refuses past this at boot): 128 slots, 85 the game's, 6 of those deprecated.
const MATERIAL_ROOM: usize = 49;
/// From here on, a mod takes a real share of that room.
const MATERIAL_MANY: usize = 5;
/// The terrain-material ids every mod shares: 127 slots, 116 the game's. A room of its own, apart from the building materials'.
const TERRAIN_ROOM: usize = 11;

/// What kiln.worldtables refuses at boot, said earlier: past the room for new materials, a game material that isn't one, a material in a mod that doesn't ask players to have it.
fn world_tables(out: &mut Out, m: &LMod, files: &[&LFile], cat: Option<&Catalog>) {
    let of = |f: &LFile, key: &str| f.root.as_ref().and_then(|r| r.get(key)).and_then(Node::as_object).map(<[_]>::to_vec).unwrap_or_default();
    let (side, clients, _) = side_clients(m);
    let mine: Vec<(String, Span, String)> = files
        .iter()
        .flat_map(|f| of(f, "buildingMaterials").into_iter().map(|b| (b.key.clone(), b.key_span, f.display.clone())).collect::<Vec<_>>())
        .collect();
    if let Some((name, at, file)) = mine.first() {
        if clients != "mod" {
            out.push(Diagnostic::new(file, codes::CLIENTS_DEFINITIONS, *at, &format!("building material \"{name}\" needs \"clients\": \"mod\", and this mod says \"{clients}\": cells reach players as ids, so kiln.worldtables refuses it")));
        } else if side != "both" {
            out.push(Diagnostic::new(file, codes::CLIENTS_DEFINITIONS, *at, &format!("building material \"{name}\" needs \"side\": \"both\", and this mod says \"{side}\": both sides read the material's id from the same tables")));
        }
        if mine.len() >= MATERIAL_MANY {
            out.push(Diagnostic::new(file, codes::MATERIAL_COUNT, *at, &format!("this mod has {} building materials: all mods share {MATERIAL_ROOM} ids, and past that the game can't take more", mine.len())));
        }
    }
    // Every mod checked here takes ids in sorted GUID order, so which block is over depends on the others: all of them are named by the count.
    let total: usize = out.mods.iter().flat_map(|x| x.files.iter()).filter(|f| f.kind == "blocks").map(|f| of(f, "buildingMaterials").len()).sum();
    if total > MATERIAL_ROOM
        && let Some((name, at, file)) = mine.first()
    {
        let what = if out.mods.iter().filter(|x| !x.files.is_empty()).count() > 1 { "Together, the mods checked here have" } else { "This mod has" };
        out.push(Diagnostic::new(file, codes::MATERIAL_BUDGET, *at, &format!("{what} {total} building materials, and the game has ids for {MATERIAL_ROOM}: kiln.worldtables refuses those past that by name, starting from the last in sorted GUID order (\"{name}\" is one of this mod's)")));
    }
    // Terrain materials: the same rules, their own room.
    let terrain: Vec<(String, Span, String)> = files
        .iter()
        .flat_map(|f| of(f, "terrainMaterials").into_iter().map(|b| (b.key.clone(), b.key_span, f.display.clone())).collect::<Vec<_>>())
        .collect();
    if let Some((name, at, file)) = terrain.first() {
        if clients != "mod" {
            out.push(Diagnostic::new(file, codes::CLIENTS_DEFINITIONS, *at, &format!("terrain material \"{name}\" needs \"clients\": \"mod\", and this mod says \"{clients}\": cells reach players as ids, so kiln.worldtables refuses it")));
        } else if side != "both" {
            out.push(Diagnostic::new(file, codes::CLIENTS_DEFINITIONS, *at, &format!("terrain material \"{name}\" needs \"side\": \"both\", and this mod says \"{side}\": both sides read the material's id from the same tables")));
        }
        let total: usize = out.mods.iter().flat_map(|x| x.files.iter()).filter(|f| f.kind == "blocks").map(|f| of(f, "terrainMaterials").len()).sum();
        if total > TERRAIN_ROOM {
            let what = if out.mods.iter().filter(|x| !x.files.is_empty()).count() > 1 { "Together, the mods checked here have" } else { "This mod has" };
            out.push(Diagnostic::new(file, codes::MATERIAL_BUDGET, *at, &format!("{what} {total} terrain materials, and the game has ids for {TERRAIN_ROOM}: kiln.worldtables refuses those past that by name, starting from the last in sorted GUID order (\"{name}\" is one of this mod's)")));
        }
    }
    material_pools(out, m, files, &clients);
    // A catalog older than the section has no word on it.
    let Some(section) = cat.and_then(|c| c.section("materials")).filter(|s| !s.names.is_empty()) else { return };
    let known: Vec<&str> = section.names_list.iter().map(String::as_str).collect();
    for f in files {
        for b in of(f, "terrainMaterials") {
            for key in ["like", "look"] {
                let Some(v) = b.value.get(key) else { continue };
                let Some(text) = v.as_str() else { continue };
                let cell = text.strip_prefix("Cell").is_some_and(|n| n.parse::<u8>().is_ok_and(|x| x > 0 && x < 128));
                if cell || section.names.contains(text) {
                    continue;
                }
                let mut d = Diagnostic::new(&f.display, codes::MATERIAL_REF, v.span, &format!("\"{text}\" is not a game terrain material the catalog knows; a block that names one is refused at boot"));
                if let Some(best) = suggest::best(text, &known) {
                    d.message.push_str(&format!("; did you mean \"{best}\"?"));
                    d.fixes.push(Fix::new(&format!("Replace with \"{best}\""), vec![TextEdit::new(&f.display, v.span, &quote(best))]));
                }
                out.push(d);
            }
        }
        // a pool's gameMaterial: a game building material by the name of the item that places it
        for b in of(f, "buildingMaterialPools") {
            for e in b.value.get("materials").and_then(Node::as_array).into_iter().flatten() {
                let Some(v) = e.get("gameMaterial") else { continue };
                let Some(text) = v.as_str() else { continue };
                if section.names.contains(text) || text.starts_with("Terrain") {
                    continue;
                }
                let mut d = Diagnostic::new(&f.display, codes::MATERIAL_REF, v.span, &format!("\"{text}\" is not a game building material the catalog knows; a pool that names one is refused at boot"));
                if let Some(best) = suggest::best(text, &known) {
                    d.message.push_str(&format!("; did you mean \"{best}\"?"));
                    d.fixes.push(Fix::new(&format!("Replace with \"{best}\""), vec![TextEdit::new(&f.display, v.span, &quote(best))]));
                }
                out.push(d);
            }
        }
        for b in of(f, "materialTweaks") {
            let Some(v) = b.value.get("material") else { continue };
            let Some(text) = v.as_str() else { continue };
            let cell = text.strip_prefix("Cell").is_some_and(|n| n.parse::<u8>().is_ok_and(|x| x > 0));
            if cell || section.names.contains(text) || section.guids.contains(&text.to_ascii_lowercase()) {
                continue;
            }
            let mut d = Diagnostic::new(&f.display, codes::MATERIAL_REF, v.span, &format!("\"{text}\" is not a game material the catalog knows; a block that names one is refused at boot"));
            if let Some(best) = suggest::best(text, &known) {
                d.message.push_str(&format!("; did you mean \"{best}\"?"));
                d.fixes.push(Fix::new(&format!("Replace with \"{best}\""), vec![TextEdit::new(&f.display, v.span, &quote(best))]));
            }
            out.push(d);
        }
    }
}

/// KL201 and KL334 over one mod's building-material pools and the blueprints that name them, as kiln.worldtables refuses
/// them at boot (native/services/worldtables/merge.cpp, resolve_pools and bind_shape_pools). The 1 to 64 entries are the
/// schema's; a gameMaterial name is checked against the catalog with the material tweaks' (KL332).
fn material_pools(out: &mut Out, m: &LMod, files: &[&LFile], clients: &str) {
    let of = |f: &LFile, key: &str| f.root.as_ref().and_then(|r| r.get(key)).and_then(Node::as_object).map(<[_]>::to_vec).unwrap_or_default();
    let id = m.id.clone().unwrap_or_default();
    // the dependencies kiln.worldtables reads: the manifest's "dependencies", not loadAfter
    let declared: HashSet<String> = manifest_root(m)
        .and_then(|r| r.get("dependencies"))
        .map(|d| {
            let mut s: HashSet<String> = d.as_object().into_iter().flatten().map(|x| x.key.clone()).collect();
            s.extend(d.as_array().into_iter().flatten().filter_map(|e| e.str_of("id")).map(str::to_string));
            s
        })
        .unwrap_or_default();
    let roof_of = |v: &Node| v.get("roof").and_then(Node::as_bool).unwrap_or(false);
    let materials: HashMap<String, bool> = files.iter().flat_map(|f| of(f, "buildingMaterials")).map(|b| (b.key.clone(), roof_of(&b.value))).collect();
    let pools: HashMap<String, bool> = files.iter().flat_map(|f| of(f, "buildingMaterialPools")).map(|b| (b.key.clone(), roof_of(&b.value))).collect();
    let split = |text: &str| match text.split_once(':') {
        Some((owner, key)) => (owner.to_string(), key.to_string()),
        None => (id.clone(), text.to_string()),
    };
    let mut said_clients = false;
    for f in files {
        for b in of(f, "buildingMaterialPools") {
            if clients != "mod" && !said_clients {
                said_clients = true;
                out.push(Diagnostic::new(&f.display, codes::CLIENTS_DEFINITIONS, b.key_span, &format!("building material pool \"{}\" needs \"clients\": \"mod\", and this mod says \"{clients}\": every player's game must list the same pool, so kiln.worldtables refuses it", b.key)));
            }
            let roof = roof_of(&b.value);
            let mut seen: HashMap<String, usize> = HashMap::new();
            for (i, e) in b.value.get("materials").and_then(Node::as_array).into_iter().flatten().enumerate() {
                let entry = |text: &str| format!("pool \"{}\", materials[{i}] ({text})", b.key);
                let mut same = |key: String, span: Span, text: &str, out: &mut Out| {
                    if let Some(first) = seen.get(&key) {
                        out.push(Diagnostic::new(&f.display, codes::MATERIAL_POOL, span, &format!("{} names the same material as materials[{first}]: a pool lists each block once", entry(text))));
                    } else {
                        seen.insert(key, i);
                    }
                };
                if let Some(v) = e.get("material") {
                    let Some(text) = v.as_str() else { continue };
                    let (owner, key) = split(text);
                    let label = format!("material {text}");
                    if owner == id {
                        match materials.get(&key) {
                            None => out.push(Diagnostic::new(&f.display, codes::MATERIAL_POOL, v.span, &format!("{}: this mod has no building material \"{key}\"", entry(&label)))),
                            Some(&r) if r != roof => out.push(Diagnostic::new(&f.display, codes::MATERIAL_POOL, v.span, &format!("{}: {}", entry(&label), if r { "a roof material in a wall pool; roof must agree" } else { "a wall material in a roof pool; roof must agree" }))),
                            _ => {}
                        }
                    } else if !declared.contains(&owner) {
                        out.push(Diagnostic::new(&f.display, codes::MATERIAL_POOL, v.span, &format!("{}: the material is mod {owner}'s, which this mod does not declare in \"dependencies\"", entry(&label))));
                    }
                    same(format!("m:{owner}:{key}"), v.span, &label, out);
                } else if let Some(v) = e.get("gameMaterial") {
                    let Some(text) = v.as_str() else { continue };
                    let label = format!("gameMaterial {text}");
                    if text.starts_with("Terrain") {
                        out.push(Diagnostic::new(&f.display, codes::MATERIAL_POOL, v.span, &format!("{}: a terrain material; a pool lists building materials", entry(&label))));
                    } else if text.starts_with("Roof") != roof {
                        out.push(Diagnostic::new(&f.display, codes::MATERIAL_POOL, v.span, &format!("{}: {}", entry(&label), if roof { "the game's roof blocks are named Roof..., and this pool is a roof pool; roof must agree" } else { "a game roof block in a wall pool; roof must agree" })));
                    }
                    same(format!("g:{text}"), v.span, &label, out);
                }
            }
        }
        for b in of(f, "blueprints") {
            let Some(v) = b.value.get("materialPool") else { continue };
            let Some(text) = v.as_str() else { continue };
            let (owner, key) = split(text);
            if owner == id {
                match pools.get(&key) {
                    None => out.push(Diagnostic::new(&f.display, codes::MATERIAL_POOL, v.span, &format!("blueprint \"{}\": materialPool \"{text}\" names no pool of this mod's blocks files (a pool another mod defines is \"<mod>:<key>\", with that mod in \"dependencies\")", b.key))),
                    Some(&r) if r != roof_of(&b.value) => out.push(Diagnostic::new(&f.display, codes::MATERIAL_POOL, v.span, &format!("blueprint \"{}\" is a {} shape and materialPool \"{text}\" a {} pool; roof must agree", b.key, if r { "wall" } else { "roof" }, if r { "roof" } else { "wall" }))),
                    _ => {}
                }
            } else if !declared.contains(&owner) {
                out.push(Diagnostic::new(&f.display, codes::MATERIAL_POOL, v.span, &format!("blueprint \"{}\": materialPool \"{text}\" is mod {owner}'s, which this mod does not declare in \"dependencies\"", b.key)));
            }
        }
    }
}

/// What the boot build of native data refuses (native/services/quests/questpack.cpp): the whole mod's native data is left out,
/// so these are errors. docs/kiln/services/npcs.md.
fn quests_native(out: &mut Out, m: &LMod) {
    let files: Vec<&LFile> = m.files.iter().filter(|f| f.kind == "quests").collect();
    if files.is_empty() {
        return;
    }
    let voices: Vec<String> = m
        .files
        .iter()
        .filter(|f| f.kind == "cook")
        .filter_map(|f| f.root.as_ref())
        .filter_map(|r| r.get("steps").and_then(Node::as_array))
        .flatten()
        .filter(|s| s.str_of("op") == Some("voiceover"))
        .filter_map(|s| s.str_of("name").map(str::to_string))
        .collect();
    let mut names: Vec<String> = vec![];
    let mut npc_ids: Vec<String> = vec![];
    let mut game_dialogues: Vec<String> = vec![];
    for f in &files {
        let Some(r) = &f.root else { continue };
        names.extend(r.get("knowledge").and_then(Node::as_object).into_iter().flatten().map(|k| k.key.clone()));
        npc_ids.extend(r.get("npcs").and_then(Node::as_object).into_iter().flatten().map(|n| n.key.clone()));
        game_dialogues.extend(r.get("dialogues").and_then(Node::as_object).into_iter().flatten().filter(|d| d.value.get("native").and_then(Node::as_bool) != Some(false)).map(|d| d.key.clone()));
    }
    // "near": "player", a place, or an NPC of this mod
    let near = |out: &mut Out, f: &LFile, n: Option<&Node>, what: &str| {
        let Some(v) = n else { return };
        let Some(s) = v.as_str() else { return };
        if s != "player" && !s.contains(':') && !npc_ids.iter().any(|x| x == s) {
            out.push(Diagnostic::new(&f.display, codes::QUEST_REF, v.span, &format!("{what}: \"near\": no NPC \"{s}\" in this mod's quest files (\"player\", an id of npcs, or a place)")));
        }
    };
    // what has no form in the game's UI: it runs, and a player of a native quest does not see it
    let no_form = |out: &mut Out, f: &LFile, list: Option<&Node>, what: &str| {
        for a in list.and_then(Node::as_array).into_iter().flatten() {
            if let Some(t) = a.member("toast") {
                out.push(Diagnostic::new(&f.display, codes::NATIVE_QUEST, t.key_span, &format!("{what}: \"toast\" is a chat line now: the game has no free-text notification. Put it in a step's text or an NPC's reply")).severity(Severity::Warning));
            }
            if let Some(t) = a.member("talk") {
                out.push(Diagnostic::new(&f.display, codes::NATIVE_QUEST, t.key_span, &format!("{what}: \"talk\" opens a chat conversation: the game's menu opens only when a player talks to the NPC. Give the NPC a marker and a hint instead")).severity(Severity::Warning));
            }
        }
    };
    let bad = |out: &mut Out, f: &LFile, span: Span, msg: &str| out.push(Diagnostic::new(&f.display, codes::NATIVE_QUEST, span, msg));
    let voice = |out: &mut Out, f: &LFile, n: Option<&Node>, what: &str| {
        let Some(v) = n else { return };
        let Some(s) = v.as_str() else { return };
        if !is_guid(s) && !voices.iter().any(|x| x == s) {
            out.push(Diagnostic::new(&f.display, codes::NATIVE_QUEST, v.span, &format!("{what}: no voice-over \"{s}\" in this mod's assets/cook.json")));
        }
    };
    for f in &files {
        let Some(r) = &f.root else { continue };
        for q in r.get("quests").and_then(Node::as_object).into_iter().flatten() {
            if q.value.str_of("journal") == Some("chat") {
                continue;
            }
            if q.value.get("name").is_none() {
                bad(out, f, q.key_span, &format!("quest {}: a journal entry needs \"name\"", q.key));
            }
            let what = format!("quest {}", q.key);
            for key in ["rewards", "onStart", "onFail"] {
                no_form(out, f, q.value.get(key), &what);
            }
            for s in q.value.get("steps").and_then(Node::as_array).into_iter().flatten() {
                if s.get("text").is_none() && s.get("title").is_none() {
                    bad(out, f, s.span, &format!("quest {}: a step in the journal needs \"text\"", q.key));
                }
                voice(out, f, s.get("voice"), &what);
                for key in ["onEnter", "onDone"] {
                    no_form(out, f, s.get(key), &what);
                }
                near(out, f, s.get("site").and_then(|x| x.get("near")), &what);
                match s.get("spawn") {
                    Some(sp) if sp.as_array().is_some() => {
                        for one in sp.as_array().into_iter().flatten() {
                            near(out, f, one.get("near"), &what);
                        }
                    }
                    Some(sp) => near(out, f, sp.get("near"), &what),
                    None => {}
                }
                let objectives = s.get("objective").into_iter().chain(s.get("objectives").and_then(Node::as_array).into_iter().flatten());
                for o in objectives {
                    if let Some(site) = o.get("reach").and_then(|x| x.member("site"))
                        && s.get("site").is_none()
                    {
                        bad(out, f, site.key_span, &format!("quest {}: \"reach\": \"site\" needs the step's \"site\"", q.key));
                    }
                }
            }
        }
        for n in r.get("npcs").and_then(Node::as_object).into_iter().flatten() {
            let clone = n.value.get("clone").is_some_and(|c| c.as_bool() != Some(false));
            near(out, f, n.value.get("place").and_then(|p| p.get("near")), &format!("npc {}", n.key));
            if let Some(dn) = n.value.get("dialogue")
                && dn.as_str().is_some_and(|x| game_dialogues.iter().any(|g| g == x))
                && n.value.get("template").is_none()
            {
                bad(out, f, n.key_span, &format!("npc {}: its dialogue is in the game's menu, which belongs to an NPC's template: name one in \"template\" (or say \"native\": false on the dialogue)", n.key));
            }
            if let Some(roster) = n.value.member("roster") {
                if !clone {
                    bad(out, f, roster.key_span, &format!("npc {}: \"roster\" needs \"clone\": the game's own NPCs are in the roster already", n.key));
                }
                if let Some(u) = roster.value.get("unlock")
                    && let Some(s) = u.as_str()
                    && !s.starts_with("0x")
                    && !s.starts_with("npc:")
                    && !names.iter().any(|x| x == s)
                {
                    bad(out, f, u.span, &format!("npc {}: unknown knowledge \"{s}\" (declare it in \"knowledge\", or use 0x... or npc:<debugName>.unlock)", n.key));
                }
                // the game's Survivors list shows the summon tool's name and description for the NPC
                if let Some(tool) = roster.value.member("summonItem")
                    && tool.value.as_object().is_some()
                {
                    let per_language = |slot: &str| {
                        tool.value.get("texts").and_then(Node::as_object).into_iter().flatten().any(|l| l.value.get(slot).is_some())
                    };
                    if tool.value.get("displayName").is_some() || per_language("name") || (n.value.get("description").is_some() && (tool.value.get("description").is_some() || per_language("description"))) {
                        out.push(Diagnostic::new(&f.display, codes::SUMMON_ITEM_TEXT, tool.key_span, &format!("npc {}: the Survivors list shows this tool's name and description for the NPC, so the build uses the NPC's \"names\" and \"description\". Put what the tool is in its \"caption\" or \"lore\"", n.key)));
                    }
                }
            }
        }
        for d in r.get("dialogues").and_then(Node::as_object).into_iter().flatten() {
            if d.value.get("native").and_then(Node::as_bool) == Some(false) {
                continue;
            }
            let start = d.value.str_of("start").unwrap_or("start");
            let nodes = d.value.get("nodes");
            if nodes.and_then(|ns| ns.get(start)).is_none() {
                bad(out, f, d.key_span, &format!("dialogue {}: \"start\" must name a node (default \"start\")", d.key));
            }
            let what = format!("dialogue {}", d.key);
            for g in d.value.get("greetings").and_then(Node::as_array).into_iter().flatten() {
                voice(out, f, g.get("voice"), &what);
            }
            for key in ["farewell", "transition"] {
                for g in d.value.get(key).and_then(Node::as_array).into_iter().flatten() {
                    voice(out, f, g.get("voice"), &what);
                }
            }
            for node in nodes.and_then(Node::as_object).into_iter().flatten() {
                voice(out, f, node.value.get("voice"), &what);
                no_form(out, f, node.value.get("do"), &what);
                for o in node.value.get("options").and_then(Node::as_array).into_iter().flatten() {
                    voice(out, f, o.get("voice"), &what);
                    no_form(out, f, o.get("do"), &what);
                }
            }
        }
    }
}

/// "start" is both a dialogue's first node (a member of the dialogue object) and an action (a member of an action
/// object): an action's value is what this looks at, so a dialogue's own "start" is left out.
fn looks_like_action_start(dialogues: &Node, v: &Node) -> bool {
    !dialogues.as_object().into_iter().flatten().any(|d| d.value.get("start").is_some_and(|s| s.span.start == v.span.start))
}

// ------------------------------------------------------------------------------------------------ mod values ----

/// A whole number in the form mod-values/*.json writes it (an optional '-', no '+', no leading zeros, not "-0", at most
/// 19 digits) as an i128; None for any other form, which the schema reports (KL106).
fn mod_value_number(s: &str) -> Option<i128> {
    let digits = s.strip_prefix('-').unwrap_or(s);
    if digits.is_empty() || digits.len() > 19 || !digits.bytes().all(|b| b.is_ascii_digit()) || (digits.len() > 1 && digits.starts_with('0')) || s == "-0" {
        return None;
    }
    s.parse::<i128>().ok()
}

/// The size limits of one definition, in bytes of compact JSON (UTF-8): dossier 05b section 4.1.
const MOD_VALUE_LABEL_BYTES: usize = 1024;
const MOD_VALUE_FORMAT_BYTES: usize = 256;
const MOD_VALUE_DEFINITION_BYTES: usize = 4096;
const MOD_VALUES_PER_MOD: usize = 128;

/// A number field of a definition as an i64: None when it is not in the file's number form (the schema's finding) or
/// outside the 64-bit range (KL350, said here).
fn mod_value_int(out: &mut Out, f: &LFile, id: &str, key: &str, n: &Node, ptr: &str) -> Option<i64> {
    let s = n.as_str()?;
    let v = mod_value_number(s)?;
    match i64::try_from(v) {
        Ok(v) => Some(v),
        Err(_) => {
            out.push(Diagnostic::new(&f.display, codes::MOD_VALUE_NUMBER, n.span, &format!(
                "value {id}: {key} \"{s}\" is outside the 64-bit range Kiln stores (-9223372036854775808 to 9223372036854775807)")).pointer(ptr));
            None
        }
    }
}

fn compact_len(n: &Node) -> usize {
    serde_json::to_string(&n.to_json()).map(|s| s.len()).unwrap_or(0)
}

/// mod-values/*.json beyond its schema (kiln-mod-values.schema.json): numbers in the 64-bit range, min <= max, initial
/// within them, thresholds that strictly increase (as whole numbers), the size limits, and with `root` (the files are
/// one mod's, in name order) ids across the files and the 128 values a mod may have: what Kiln.ModValues refuses at
/// load. And one warning: a carried value with no explicit max (KL356).
fn mod_values(out: &mut Out, files: &[&LFile], root: Option<&Path>) {
    for f in files {
        let Some(defs) = f.root.as_ref().and_then(|r| r.get("values")).and_then(Node::as_object) else { continue };
        for m in defs {
            let d = &m.value;
            if d.as_object().is_none() {
                continue;
            }
            let base = format!("/values/{}", ptr_seg(&m.key));
            // a field written wrong is the schema's finding: the bounds are compared only when every one involved is a number
            let field = |out: &mut Out, key: &str| -> Option<(bool, i64)> {
                match d.get(key) {
                    None => Some((false, 0)),
                    Some(n) => mod_value_int(out, f, &m.key, key, n, &format!("{base}/{key}")).map(|v| (true, v)),
                }
            };
            let (min, max, initial) = (field(out, "min"), field(out, "max"), field(out, "initial"));
            if let (Some((min_set, min_v)), Some((max_set, max_v))) = (min, max) {
                let lo = if min_set { min_v } else { 0 };
                let hi = if max_set { max_v } else { i64::MAX };
                let said = |set: bool, v: i64| if set { format!("\"{v}\"") } else { format!("\"{v}\" (the default)") };
                let span_of = |key: &str| d.get(key).map_or(m.key_span, |n| n.span);
                if lo > hi {
                    let key = if min_set { "min" } else { "max" };
                    out.push(Diagnostic::new(&f.display, codes::MOD_VALUE_BOUNDS, span_of(key), &format!(
                        "value {}: min {} is above max {}: Kiln refuses the definition", m.key, said(min_set, lo), said(max_set, hi))).pointer(&format!("{base}/{key}")));
                } else if let Some((true, v)) = initial
                    && (v < lo || v > hi)
                {
                    out.push(Diagnostic::new(&f.display, codes::MOD_VALUE_BOUNDS, span_of("initial"), &format!(
                        "value {}: initial \"{v}\" is outside min {} and max {}: Kiln refuses the definition (it never clamps)", m.key, said(min_set, lo), said(max_set, hi))).pointer(&format!("{base}/initial")));
                }
            }
            if let Some(steps) = d.get("thresholds").and_then(Node::as_array) {
                let mut prev: Option<i64> = None;
                for (i, s) in steps.iter().enumerate() {
                    let v = mod_value_int(out, f, &m.key, &format!("thresholds[{i}]"), s, &format!("{base}/thresholds/{i}"));
                    if let (Some(p), Some(v)) = (prev, v)
                        && v <= p
                    {
                        out.push(Diagnostic::new(&f.display, codes::MOD_VALUE_THRESHOLDS, s.span, &format!(
                            "value {}: thresholds[{i}] \"{v}\" is not above thresholds[{}] \"{p}\": thresholds strictly increase (Kiln refuses the definition)", m.key, i - 1))
                            .pointer(&format!("{base}/thresholds/{i}")));
                    }
                    prev = v;
                }
            }
            for (key, limit) in [("label", MOD_VALUE_LABEL_BYTES), ("numberFormat", MOD_VALUE_FORMAT_BYTES)] {
                if let Some(n) = d.get(key) {
                    let len = compact_len(n);
                    if len > limit {
                        out.push(Diagnostic::new(&f.display, codes::MOD_VALUE_SIZE, n.span, &format!(
                            "value {}: {key} is {len} bytes as compact JSON, and Kiln takes at most {limit} per definition (all its languages together)", m.key)).pointer(&format!("{base}/{key}")));
                    }
                }
            }
            // a carried value merges by maximum: the higher of the world's value and the copy a player's client brings wins,
            // so without a max of its own a client can raise it to the top of the 64-bit range (counters and experience
            // values are the kinds that can be carried; the rest is the schema's finding)
            if d.str_of("persistence") == Some("carried")
                && d.get("trustClientImports").and_then(Node::as_bool) == Some(true)
                && matches!(d.str_of("kind"), Some("counter" | "experience"))
                && d.get("max").is_none()
            {
                out.push(Diagnostic::new(&f.display, codes::MOD_VALUE_CARRIED_MAX, m.key_span, &format!(
                    "value {}: a carried value without \"max\" can be raised as far as {} by a player's own copy (Kiln keeps the higher of the world's value and the copy a client brings); give it a real max", m.key, i64::MAX))
                    .pointer(&base));
            }
            let len = compact_len(d);
            if len > MOD_VALUE_DEFINITION_BYTES {
                out.push(Diagnostic::new(&f.display, codes::MOD_VALUE_SIZE, m.key_span, &format!(
                    "value {}: the definition is {len} bytes as compact JSON, and Kiln takes at most {MOD_VALUE_DEFINITION_BYTES}", m.key)).pointer(&base));
            }
        }
    }
    let Some(root) = root else { return };
    // ids across the mod's files (a key twice inside one file is KL004), and the count: one file over the limit is the schema's KL108
    fn of(f: &LFile) -> &[super::json::Member] {
        f.root.as_ref().and_then(|r| r.get("values")).and_then(Node::as_object).unwrap_or(&[])
    }
    let one_file_over = files.iter().any(|f| of(f).len() > MOD_VALUES_PER_MOD);
    let mut seen: HashMap<&str, (&LFile, Span)> = HashMap::new();
    let mut count = 0usize;
    let total: HashSet<&str> = files.iter().flat_map(|f| of(f).iter().map(|m| m.key.as_str())).collect();
    for f in files {
        for m in of(f) {
            if let Some((first, span)) = seen.get(m.key.as_str()) {
                if first.path != f.path {
                    let there = display_rel(&first.path, root);
                    out.push(Diagnostic::new(&f.display, codes::MOD_VALUE_DUPLICATE, m.key_span, &format!(
                        "value {} is also defined in {there}: an id is defined once per mod, across all its mod-values files (Kiln refuses the second definition)", m.key))
                        .pointer(&format!("/values/{}", ptr_seg(&m.key)))
                        .with_related(&first.display, *span, "defined here first"));
                }
                continue;
            }
            seen.insert(&m.key, (*f, m.key_span));
            count += 1;
            if count == MOD_VALUES_PER_MOD + 1 && !one_file_over {
                out.push(Diagnostic::new(&f.display, codes::MOD_VALUE_COUNT, m.key_span, &format!(
                    "value {} is this mod's value number {count} of {}: Kiln takes at most {MOD_VALUES_PER_MOD} per mod, across all its mod-values files", m.key, total.len()))
                    .pointer(&format!("/values/{}", ptr_seg(&m.key))));
            }
        }
    }
}

// --------------------------------------------------------------------------------------------- skills ----

/// The native node reader and Kiln.Skills' Validate (TreeRuntime.cs) also check relationships between fields.
fn skills(out: &mut Out, f: &LFile) {
    let Some(r) = &f.root else { return };
    let nodes = r.pointer("/gameTree/nodes").or_else(|| r.get("gameTree")).and_then(Node::as_array);
    for n in nodes.into_iter().flatten() {
        let Some(values) = n.get("tooltipValues") else { continue };
        let Some(rows) = values.as_array().filter(|a| !a.is_empty()) else { continue };
        for row in rows {
            let Some(per_node) = row.get("perLevel") else { continue };
            let Some(per) = per_node.as_f64() else { continue };
            let Some(fmt) = row.str_of("format") else { continue };
            let scale = match fmt {
                "percent" => 100.0,
                "integer" => {
                    if per.fract() != 0.0 && (per.round() - per).abs() <= 1e-9 * per.abs().max(1.0) {
                        out.push(Diagnostic::new(&f.display, codes::SCHEMA_RULE, per_node.span,
                            "integer tooltipValues perLevel must be a whole number"));
                        continue;
                    }
                    1.0
                }
                _ => continue,
            };
            if !(per * scale * 7.0).is_finite() {
                out.push(Diagnostic::new(&f.display, codes::SCHEMA_RULE, per_node.span,
                    "tooltipValues totals must be finite"));
            }
        }
        let mut any = false;
        let mut check = |text: &Node| {
            for field in ["description", "perLevel"] {
                let Some(line) = text.get(field) else { continue };
                let count = line.as_str().unwrap_or("").matches("%k").count();
                if count == 0 {
                    continue;
                }
                any = true;
                if count != rows.len() {
                    out.push(Diagnostic::new(&f.display, codes::SCHEMA_RULE, line.span,
                        &format!("{field} has {count} %k placeholders but tooltipValues has {} entries", rows.len())));
                }
            }
        };
        if let Some(texts) = n.get("texts") {
            for lang in texts.as_object().into_iter().flatten() {
                check(&lang.value);
            }
        } else if n.get("displayName").is_some() || n.get("description").is_some() {
            check(n);
        }
        if !any {
            out.push(Diagnostic::new(&f.display, codes::SCHEMA_RULE, values.span, "tooltipValues needs %k in the node's own description or perLevel text"));
        }
    }
    for t in r.get("trees").and_then(Node::as_array).into_iter().flatten() {
        let nodes: Vec<&Node> = t.get("nodes").and_then(Node::as_array).into_iter().flatten().collect();
        let ids: Vec<&str> = nodes.iter().filter_map(|n| n.str_of("id")).collect();
        let tree = t.str_of("id").unwrap_or("?");
        let mut seen: HashMap<&str, Span> = HashMap::new();
        let mut cells: HashMap<(i64, i64), Span> = HashMap::new();
        for n in &nodes {
            if let Some(idn) = n.get("id")
                && let Some(id) = idn.as_str()
            {
                if let Some(first) = seen.get(id) {
                    out.push(Diagnostic::new(&f.display, codes::DUPLICATE_NAME, idn.span, &format!("tree {tree}: node \"{id}\" twice (Kiln.Skills refuses the tree)")).with_related(&f.display, *first, "first here"));
                } else {
                    seen.insert(id, idn.span);
                }
            }
            // "col" / "row" win over "position"; a node with neither sits at 0, 0
            let at = |key: &str, i: usize| {
                n.get(key).and_then(Node::as_f64).or_else(|| n.get("position").and_then(Node::as_array).filter(|p| p.len() == 2).and_then(|p| p[i].as_f64())).unwrap_or(0.0) as i64
            };
            let cell = (at("col", 0), at("row", 1));
            if let Some(first) = cells.get(&cell) {
                out.push(Diagnostic::new(&f.display, codes::TALENT_CELL, n.span, &format!("tree {tree}: two nodes at column {}, row {} (Kiln.Skills refuses the tree; a node without \"col\" and \"row\" sits at 0, 0)", cell.0, cell.1)).with_related(&f.display, *first, "the other node"));
            } else {
                cells.insert(cell, n.span);
            }
            let req: Vec<&Node> = match n.get("requires") {
                Some(x) if x.as_str().is_some() => vec![x],
                Some(x) => x.as_array().into_iter().flatten().collect(),
                None => vec![],
            };
            for x in req {
                let Some(name) = x.as_str() else { continue };
                if ids.contains(&name) {
                    continue;
                }
                let mut d = Diagnostic::new(&f.display, codes::UNKNOWN_REF, x.span, &format!("tree {tree}: requires unknown node \"{name}\" (Kiln.Skills refuses the tree)")).severity(Severity::Error);
                // a node id given twice must not tie with itself
                let mut candidates = ids.clone();
                candidates.sort_unstable();
                candidates.dedup();
                if let Some(b) = suggest::best(name, &candidates) {
                    d.message.push_str(&format!("; did you mean \"{b}\"?"));
                    d.fixes.push(Fix::new(&format!("Replace with \"{b}\""), vec![TextEdit::new(&f.display, x.span, &quote(b))]));
                }
                out.push(d);
            }
        }
    }
}

// --------------------------------------------------------------------------------------------- schematics ----

fn schematic(out: &mut Out, f: &LFile) {
    let Some(r) = &f.root else { return };
    if let Some(sz) = r.get("size")
        && let Some(a) = sz.as_array()
        && a.len() == 3
    {
        let n: f64 = a.iter().map(|x| x.as_f64().unwrap_or(0.0)).product();
        if n > (1u64 << 22) as f64 {
            out.push(Diagnostic::new(&f.display, codes::SCHEMATIC_SIZE, sz.span, &format!("{n} cells: Kiln.Build reads schematics of at most 4,194,304 cells")));
        }
    }
}

// --------------------------------------------------------------------------------------------- licences ----

const SPDX: &[&str] = &[
    "0BSD", "AFL-3.0", "AGPL-3.0-only", "AGPL-3.0-or-later", "Apache-2.0", "Artistic-2.0", "BSD-1-Clause", "BSD-2-Clause", "BSD-3-Clause",
    "BSD-3-Clause-Clear", "BSL-1.0", "BlueOak-1.0.0", "CC-BY-3.0", "CC-BY-4.0", "CC-BY-NC-4.0", "CC-BY-NC-SA-4.0", "CC-BY-ND-4.0",
    "CC-BY-SA-3.0", "CC-BY-SA-4.0", "CC0-1.0", "CDDL-1.0", "ECL-2.0", "EPL-1.0", "EPL-2.0", "EUPL-1.2", "GPL-2.0-only",
    "GPL-2.0-or-later", "GPL-3.0-only", "GPL-3.0-or-later", "ISC", "LGPL-2.1-only", "LGPL-2.1-or-later", "LGPL-3.0-only",
    "LGPL-3.0-or-later", "MIT", "MIT-0", "MPL-2.0", "MS-PL", "MS-RL", "NCSA", "ODbL-1.0", "OFL-1.1", "OSL-3.0", "PostgreSQL",
    "Python-2.0", "Unlicense", "UPL-1.0", "Vim", "WTFPL", "X11", "Zlib", "zlib-acknowledgement", "LicenseRef-Proprietary",
];
const SPDX_DEPRECATED: &[(&str, &str)] = &[
    ("GPL-2.0", "GPL-2.0-only"), ("GPL-2.0+", "GPL-2.0-or-later"), ("GPL-3.0", "GPL-3.0-only"), ("GPL-3.0+", "GPL-3.0-or-later"),
    ("LGPL-2.1", "LGPL-2.1-only"), ("LGPL-3.0", "LGPL-3.0-only"), ("AGPL-3.0", "AGPL-3.0-only"), ("MIT License", "MIT"),
    ("Apache 2.0", "Apache-2.0"), ("Apache2", "Apache-2.0"), ("Apache-2", "Apache-2.0"), ("Apache License 2.0", "Apache-2.0"),
    ("GPLv3", "GPL-3.0-only"), ("GPLv2", "GPL-2.0-only"), ("BSD", "BSD-3-Clause"), ("CC0", "CC0-1.0"), ("Public Domain", "Unlicense"),
    ("MPL2", "MPL-2.0"), ("MPL 2.0", "MPL-2.0"),
];

/// Checks an SPDX expression: Some(problem, suggestion) when it is not one.
pub fn spdx_problem(expr: &str) -> Option<(String, Option<String>)> {
    let e = expr.trim();
    if let Some((_, good)) = SPDX_DEPRECATED.iter().find(|(bad, _)| bad.eq_ignore_ascii_case(e)) {
        return Some((format!("\"{e}\" is not an SPDX licence expression"), Some(good.to_string())));
    }
    let toks: Vec<String> = e.replace('(', " ( ").replace(')', " ) ").split_whitespace().map(str::to_string).collect();
    let mut want_id = true;
    let mut depth = 0i32;
    for t in &toks {
        match t.as_str() {
            "(" if want_id => depth += 1,
            ")" if !want_id => {
                depth -= 1;
                if depth < 0 {
                    return Some(("unbalanced parentheses".into(), None));
                }
            }
            "AND" | "OR" | "WITH" if !want_id => want_id = true,
            id if want_id => {
                let base = id.trim_end_matches('+');
                if !(SPDX.iter().any(|s| s.eq_ignore_ascii_case(base)) || base.starts_with("LicenseRef-") || base.starts_with("DocumentRef-") || base.ends_with("-exception")) {
                    let sug = SPDX.iter().find(|s| suggest::distance(s, base) <= 2).map(|s| s.to_string());
                    return Some((format!("\"{id}\" is not a licence id kiln lint knows (SPDX ids: MIT, Apache-2.0, GPL-3.0-only, ...; LicenseRef-<name> for your own)"), sug));
                }
                want_id = false;
            }
            other => return Some((format!("unexpected \"{other}\" in the licence expression"), None)),
        }
    }
    if want_id || depth != 0 {
        return Some(("an incomplete licence expression".into(), None));
    }
    None
}

const NOTICE_PREFIXES: &[&str] = &["license", "licence", "notice", "third-party", "third_party", "thirdparty", "copying", "credits"];

fn is_game_file(name: &str) -> bool {
    let n = name.to_ascii_lowercase();
    n.ends_with(".kfc") || n.ends_with(".kfc_resources") || n == "enshrouded.exe" || n == "enshrouded_server.exe" || (n.starts_with("enshrouded_") && n.ends_with(".dat"))
}

fn walk_files(root: &Path, depth: usize, out: &mut Vec<PathBuf>) {
    if super::isolated() {
        return;
    }
    if depth > 6 {
        return;
    }
    let Ok(rd) = std::fs::read_dir(root) else { return };
    for e in rd.flatten() {
        let p = e.path();
        let name = e.file_name().to_string_lossy().into_owned();
        if p.is_dir() {
            if !super::SKIP_DIRS.contains(&name.as_str()) && !(depth > 0 && Linter::is_mod_root(&p)) {
                walk_files(&p, depth + 1, out);
            }
        } else {
            out.push(p);
        }
    }
}

fn licences(out: &mut Out, m: &LMod) {
    let Some(mf) = m.manifest() else { return };
    let Some(root) = &mf.root else { return };
    match root.get("license") {
        None => out.push(
            Diagnostic::new(&mf.display, codes::NO_LICENSE, Span::new(root.span.start, root.span.start + 1), "no \"license\": say how others may use the mod (an SPDX expression, e.g. MIT)")
                .with_fix(insert_member_fix(mf, "license", "MIT").unwrap_or_else(|| Fix::new("Add a licence", vec![]))),
        ),
        Some(l) => {
            if let Some(s) = l.as_str()
                && let Some((msg, sug)) = spdx_problem(s)
            {
                let mut d = Diagnostic::new(&mf.display, codes::BAD_LICENSE, l.span, &msg);
                if let Some(g) = sug {
                    d.message.push_str(&format!("; did you mean \"{g}\"?"));
                    d.fixes.push(Fix::new(&format!("Write \"{g}\""), vec![TextEdit::new(&mf.display, l.span, &quote(&g))]));
                }
                out.push(d);
            }
        }
    }
    if super::isolated() {
        return;
    }
    let mut all = Vec::new();
    walk_files(&m.root, 0, &mut all);
    all.sort();
    // game files must never be in a mod
    for p in all.iter().filter(|p| p.file_name().is_some_and(|n| is_game_file(&n.to_string_lossy()))) {
        out.push(Diagnostic::new(&display(p), codes::GAME_DATA, Span::default(), "a game file inside the mod: mods ship sources and a cook recipe, never the game's data (docs/kiln/modding/models.md)").with_related(&mf.display, Span::default(), "the mod"));
    }
    // bundled third-party DLLs need a notice
    let notice = std::fs::read_dir(&m.root).is_ok_and(|rd| {
        rd.flatten().any(|e| {
            let n = e.file_name().to_string_lossy().to_ascii_lowercase();
            NOTICE_PREFIXES.iter().any(|p| n.starts_with(p)) || n == "licenses" || n == "licences"
        })
    });
    if !notice {
        let mut own: HashSet<String> = HashSet::new();
        for k in ["entryAssembly"] {
            if let Some(s) = root.str_of(k) {
                own.insert(s.to_ascii_lowercase());
            }
        }
        for k in ["exports", "dlls"] {
            for e in root.get(k).and_then(Node::as_array).into_iter().flatten() {
                if let Some(s) = e.as_str() {
                    own.insert(s.replace('\\', "/").to_ascii_lowercase());
                }
            }
        }
        let third: Vec<String> = all
            .iter()
            .filter(|p| p.extension().is_some_and(|x| x.eq_ignore_ascii_case("dll")))
            .filter_map(|p| p.strip_prefix(&m.root).ok().map(|r| r.to_string_lossy().replace('\\', "/")))
            .filter(|r| !own.contains(&r.to_ascii_lowercase()) && !r.rsplit('/').next().unwrap_or("").to_ascii_lowercase().starts_with("kiln."))
            .collect();
        if !third.is_empty() {
            out.push(Diagnostic::new(&mf.display, codes::THIRD_PARTY, Span::new(root.span.start, root.span.start + 1), &format!(
                "the mod bundles {} that it does not build ({}): add their licence texts (a LICENSE / THIRD-PARTY-NOTICES file or a licenses/ folder in the mod)",
                if third.len() == 1 { "a DLL".to_string() } else { format!("{} DLLs", third.len()) },
                third.iter().take(5).cloned().collect::<Vec<_>>().join(", ")
            )));
        }
    }
    // cooked game-derived files in a git work tree must be ignored
    let cooked: Vec<PathBuf> = [m.root.join("assets/cooked")].into_iter().filter(|p| p.is_dir()).collect();
    if !cooked.is_empty() && in_git(&m.root) && !gitignored(&m.root) {
        out.push(Diagnostic::new(&mf.display, codes::COOKED_COMMITTED, Span::default(), "assets/cooked/ holds files made from the game's data: add \"assets/cooked/\" to the mod's .gitignore (they must never be committed or shipped)"));
    }
}

fn in_git(dir: &Path) -> bool {
    dir.ancestors().any(|a| a.join(".git").exists())
}

fn gitignored(dir: &Path) -> bool {
    for a in dir.ancestors() {
        if let Ok(t) = std::fs::read_to_string(a.join(".gitignore"))
            && t.lines().any(|l| !l.trim_start().starts_with('#') && l.contains("cooked"))
        {
            return true;
        }
        if a.join(".git").exists() {
            break;
        }
    }
    false
}

// --------------------------------------------------------------------------------------------- profile ----

fn profile(out: &mut Out) {
    let mut seen: HashMap<&str, usize> = HashMap::new();
    for (i, m) in out.mods.iter().enumerate() {
        let Some(id) = m.id.as_deref() else { continue };
        if let Some(&j) = seen.get(id) {
            let (a, b) = if out.mods[i].report { (i, j) } else { (j, i) };
            if out.mods[a].report {
                let fa = out.mods[a].manifest().map(|f| f.display.clone()).unwrap_or_else(|| out.mods[a].display.clone());
                let fb = out.mods[b].manifest().map(|f| f.display.clone()).unwrap_or_else(|| out.mods[b].display.clone());
                let span = out.mods[a].manifest().and_then(|f| f.root.as_ref()).and_then(|r| r.get("id")).map(|n| n.span).unwrap_or_default();
                let d = Diagnostic::new(&fa, codes::PROFILE_DUPLICATE_MOD, span, &format!("mod id \"{id}\" is also used by {}: Kiln loads only one of them (the first folder in name order)", out.mods[b].display)).with_related(&fb, Span::default(), "the other mod");
                out.diags.push(d);
            }
        } else {
            seen.insert(id, i);
        }
    }
}

/// KL701: data packs of two mods setting one field differently (super::conflicts), reported on the later mod's entry.
fn data_conflicts(out: &mut Out, cat: Option<&Catalog>) {
    let mut packs = Vec::new();
    let mut index = Vec::new();
    for (mi, m) in out.mods.iter().enumerate() {
        let Some(id) = m.id.clone() else { continue };
        let files: Vec<super::conflicts::PackFile> = m.files.iter().filter(|f| f.kind == "content").filter_map(|f| {
            crate::jsonc::parse(&crate::manifest::decode_text(&f.bytes)).ok().map(|root| super::conflicts::PackFile { file: f.display.clone(), root })
        }).collect();
        if !files.is_empty() {
            packs.push(super::conflicts::ModPacks { id, files });
            index.push(mi);
        }
    }
    if packs.len() < 2 {
        return;
    }
    let found = super::conflicts::analyze(&packs, cat);
    let pos = |id: &str| packs.iter().position(|p| p.id == id).map(|k| index[k]);
    for c in found {
        let Some(li) = pos(&c.later.mod_id) else { continue };
        if !out.mods[li].report {
            continue;
        }
        let span = out.mods[li].files.iter().find(|f| f.display == c.later.file).and_then(|f| f.root.as_ref())
            .and_then(|r| r.get(&c.section)).and_then(|s| s.member(&c.later.selector)).map(|m| m.key_span).unwrap_or_default();
        let d = Diagnostic::new(&c.later.file, codes::DATA_CONFLICT, span, &c.message())
            .with_related(&c.earlier.file, Span::default(), &format!("{} sets {}", c.earlier.mod_id, c.earlier.value));
        out.push(d);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ids() {
        // docs/kiln/services/content.md: placeholder-items' Kiln_PH_Sword is 0x3f56132f; known pairs from kiln.log
        assert_eq!(guid_bytes("54b131f3-525f-451c-9976-a4bbcd8393c6").unwrap()[0], 0xf3);
        assert_eq!(fnv1a(b"kiln.Log"), 0xc0b137a7);
        assert_eq!(fnv1a(b"kiln.Signal"), 0x38b05baf);
        assert!(is_guid("54b131f3-525f-451c-9976-a4bbcd8393c6"));
        assert!(!is_guid("54b131f3525f451c9976a4bbcd8393c6"));
    }

    #[test]
    fn vfx_budget_at_each_limit() {
        use vfx_limits::*;
        let need = |vfx, meshes, mesh_bytes, sounds| VfxNeed { vfx, meshes, mesh_bytes, sounds };
        let room = MESH_BYTES - GAME_MESH_BYTES - MESH_MARGIN;
        assert!(vfx_over_budget(&need(2485, 369, room, 10), GAME_VFX).is_empty(), "exactly full fits");
        assert!(vfx_over_budget(&need(2486, 0, 0, 0), GAME_VFX)[0].contains("2486 new VFX"));
        assert!(vfx_needs_larger_table(437, GAME_VFX).is_none(), "the game's own table holds them");
        assert!(vfx_needs_larger_table(438, GAME_VFX).unwrap().contains("needs Kiln 0.2.0-dev.33.29 or newer"));
        assert!(vfx_needs_larger_table(2485, GAME_VFX).is_some());
        assert!(vfx_needs_larger_table(2486, GAME_VFX).is_none(), "past every table it is the error that speaks");
        assert!(vfx_over_budget(&need(0, 370, 0, 0), GAME_VFX)[0].contains("370 new meshes"));
        assert!(vfx_over_budget(&need(0, 0, room + 1, 0), GAME_VFX)[0].contains("VFX mesh memory"));
        assert!(vfx_over_budget(&need(0, 0, 0, 11), GAME_VFX)[0].contains("11 sounds"));
        assert_eq!(vfx_over_budget(&need(2486, 370, room + 1, 11), GAME_VFX).len(), 4);
        // the catalog's count decides when there is one: a game with more VFX leaves less room
        assert!(vfx_over_budget(&need(2485, 0, 0, 0), GAME_VFX + 1)[0].contains("room for 2484"));
        assert_eq!(room, 19_860, "about 20 KB for all mods");
    }

    /// The same numbers as the builder, which refuses at boot what this says first.
    #[test]
    fn vfx_limits_match_the_builder() {
        use vfx_limits::*;
        let h = include_str!("../../../../native/services/vfx/cook/vfxcook.h");
        assert!(h.contains(&format!("uint32_t vfx = {GAME_VFX}, meshes = {GAME_MESHES}, curves = 8, sounds = {GAME_SOUNDS};")));
        assert!(h.contains(&format!("uint64_t mesh_bytes = {GAME_MESH_BYTES};")));
        assert!(h.contains(&format!("uint32_t vfx = {VFX}, meshes = {MESHES}, curves = 16, sounds = {SOUNDS};")));
        assert!(h.contains(&format!("uint64_t mesh_bytes = 0x{MESH_BYTES:x};")));
        assert!(h.contains(&format!("uint64_t mesh_margin = {MESH_MARGIN};")));
        let larger = include_str!("../../../../native/services/vfx/expand.h");
        assert!(larger.contains(&format!("kStockResources = {VFX};")) && larger.contains(&format!("kExpandedResources = {VFX_LARGER};")));
    }

    #[test]
    fn a_vfx_value_says_its_type() {
        let p = |t: &str| super::super::json::parse("x", t, 0, super::super::json::Dialect::STRICT).root.unwrap();
        assert_eq!(vfx_value_type(&p("3")), Some("float"), "a plain integer is still a float");
        assert_eq!(vfx_value_type(&p("{\"int\": 7}")), Some("int"));
        assert_eq!(vfx_value_type(&p("[1, 2, 3]")), Some("float3"));
        assert_eq!(vfx_value_type(&p("\"#ff0000\"")), Some("color"));
        assert_eq!(vfx_value_type(&p("\"#ff0000aa\"")), Some("color"));
        assert_eq!(vfx_value_type(&p("\"red\"")), None);
        assert_eq!(vfx_value_type(&p("[1, 2]")), None);
    }

    #[test]
    fn a_vfx_parameter_is_named_or_its_hash() {
        assert_eq!(vfx_parameter_hash("radius"), fnv1a(b"radius"));
        assert_eq!(vfx_parameter_hash("#f6fed1f8"), 0xf6fed1f8);
        assert_eq!(vfx_parameter_hash("#nothex00"), fnv1a(b"#nothex00"));
        assert_eq!(vfx_parameter_hash("#123"), fnv1a(b"#123"));
    }

    #[test]
    fn spdx() {
        assert!(spdx_problem("MIT").is_none());
        assert!(spdx_problem("MIT OR Apache-2.0").is_none());
        assert!(spdx_problem("(MIT AND Zlib) OR LicenseRef-Mine").is_none());
        assert!(spdx_problem("GPL-2.0-or-later WITH Classpath-exception").is_none());
        assert_eq!(spdx_problem("MIT License").unwrap().1.as_deref(), Some("MIT"));
        assert_eq!(spdx_problem("GPL-3.0").unwrap().1.as_deref(), Some("GPL-3.0-only"));
        assert!(spdx_problem("MIT OR").is_some());
        assert_eq!(spdx_problem("Apche-2.0").unwrap().1.as_deref(), Some("Apache-2.0"));
    }

    #[test]
    fn kschem() {
        let h = br#"{"size":[1,1,1]}"#;
        let mut b = b"KSCHEM\r\n".to_vec();
        b.extend(1u32.to_le_bytes());
        b.extend((h.len() as u32).to_le_bytes());
        b.extend(h);
        b.extend(2u32.to_le_bytes());
        b.extend([0, 0]);
        assert_eq!(kschem_header(&b), Ok((16, 16 + h.len())));
        b.truncate(b.len() - 1);
        assert!(kschem_header(&b).is_err());
        assert!(kschem_header(b"nope").is_err());
    }
}
