// SPDX-License-Identifier: MIT
//! Installed mods' character looks for the launcher's 3D preview (lane char3d-parts): `modded/looks.json` and the glTF
//! files it names under `modded/looks/<mod>/`, read by `launcher/src/editor/kiln/look-parts.js` (`readModLooks`).
//!
//! Made from what Kiln.Blocks reports for each mod, `data/blocks/<mod>.json` two folders above the mod ([`report_of`]; each
//! block's lowered JSON, written when the game loads the mod): a hair or beard block (`bodyLook`), a body part
//! (`bodyPart`, or `placedPart` for one in a mod's place), a place (`bodyPlace`), a region of the body (`bodyRegion`), a
//! character colour (`characterColor`) and a character preset (`characterPreset`). A look's `worn.model` and `worn.visualModels[].model`
//! are either `item:<name>` (a game item's model) or the GUID Kiln derives from the mod's glTF path
//! (`BlockIds.Derive(mod, "model", path without the extension)`, CosmeticCompiler.WornModelGuid, tools/modelcook
//! cook/worn.py). The GUID is matched against the cooked models' sidecars (`assets/cooked/<stem>.model.json`: `guid`,
//! `name`, `attach`) and against the mod's own `.glb` / `.gltf` files; a match is copied (a `.gltf` with the buffers and
//! images it names, every file inside the mod's folder) and named by its url under the editor art (`modded/looks/...`).
//! The morph targets a glTF names (`meshes[].extras.targetNames`) go with it: the blend shapes the preview may raise.
//!
//! A mod is its folder or its packaged `.kiln`, read from the package itself ([`super::mod_tree`]). A rigid model's
//! `attach` is what the mod's own cook recipe or blocks files say, which the cook takes it from (Kiln.Blocks refuses a look
//! whose cooked model says another): it is right before any cook. Where they say none (a model step of the recipe), the
//! cooked sidecar does; a package's are in the folder the game unpacks it into ([`content_cooked`]), not in it.
//!
//! A model weighted to a bone set of the mod's own (a look's `bones`, or the `boneSet` its cooked sidecar has) is marked
//! `bones`: the preview draws its own bones at rest. Where the blocks files give the set's model (`boneSets.<name>.model`),
//! it goes with it as `rig`, so that a rigid model on an own bone finds where that bone is.
//!
//! No report (the game has not loaded the mod yet, or there is no game): the mod has no looks here. A look (or one of its
//! `visualModels`) whose model is not found has `model: null`; the preview then draws the game's own look there
//! (look-parts.js falls back, never blank, and says so).
use super::mod_tree::{inside, is_package, read_capped, ModTree, Trees};
use super::modded::{item_id, ModSource};
use super::work::write_file;
use crate::Result;
use serde_json::{json, Map, Value};
use sha1::{Digest, Sha1};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::rc::Rc;

/// The file in `modded/` (and the folder of the copied models next to it).
pub const FILE: &str = "looks.json";
pub const DIR: &str = "looks";
/// Kiln.Blocks' BlockIds namespace (6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77), big-endian.
const NS: [u8; 16] = [0x6f, 0x6d, 0x2a, 0x44, 0x53, 0xc1, 0x5c, 0x52, 0x9d, 0x51, 0x0a, 0x3c, 0x6e, 0x1f, 0x2b, 0x77];
/// The largest file copied (a model or one of a .gltf's buffers or images).
const MAX_FILE: u64 = 64 << 20;
/// The most one mod copies in all, and the most files one model names (its buffers and images).
const MAX_MOD_BYTES: u64 = 256 << 20;
const MAX_DEPS: usize = 256;
/// The largest block report and cooked sidecar read (both JSON Kiln writes; a bigger one is not Kiln's).
const MAX_REPORT: u64 = 32 << 20;
const MAX_SIDECAR: u64 = 1 << 20;
/// How many folder entries the search for a mod's glTF files looks at, and how deep.
const MAX_WALK: usize = 4000;
const MAX_DEPTH: usize = 6;

/// `BlockIds.Derive(mod, kind, name)`: a UUIDv5 of "<mod>:<kind>:<name>" in Kiln.Blocks' namespace, as GUID text.
pub fn derive_guid(mod_id: &str, kind: &str, name: &str) -> String {
    let mut h = Sha1::new();
    h.update(NS);
    h.update(format!("{mod_id}:{kind}:{name}").as_bytes());
    let d = h.finalize();
    let mut b = [0u8; 16];
    b.copy_from_slice(&d[..16]);
    b[6] = (b[6] & 0x0f) | 0x50;
    b[8] = (b[8] & 0x3f) | 0x80;
    let x: String = b.iter().map(|v| format!("{v:02x}")).collect();
    format!("{}-{}-{}-{}-{}", &x[0..8], &x[8..12], &x[12..16], &x[16..20], &x[20..32])
}

/// A model file's name as Kiln derives its GUID from it: forward slashes, without the extension (WornModelName).
pub fn model_name(file: &str) -> String {
    let p = file.replace('\\', "/");
    match (p.rfind('.'), p.rfind('/')) {
        (Some(dot), None) => p[..dot].to_string(),
        (Some(dot), Some(slash)) if dot > slash => p[..dot].to_string(),
        _ => p,
    }
}

/// What tells the looks of one model file apart: a hash of the materials, slot and levels a look or its recipe step says, as
/// the cook and Kiln.Blocks work it out (tools/modelcook cook/worn.py look_key, Items/OwnLooks.cs). The cooked model of a look
/// that wears another look's file in its own way is named `<file's name>-look-<this>`. `levels`: the file is the look's
/// model, whose levels are its own. None: a field says it in no way a look can.
fn look_key(look: &Value, levels: bool) -> Option<String> {
    let list = |k: &str| match look.get(k).filter(|v| levels && !v.is_null()) {
        Some(v) => v.as_array().map(Vec::as_slice),
        None => Some(&[][..]),
    };
    let text = |k: &str| match look.get(k).filter(|v| !v.is_null()) {
        Some(v) => v.as_str(),
        None => Some(""),
    };
    let mut said = vec!["attach".to_string(), text("attach")?.to_string(), "lods".into()];
    for f in list("lods")? {
        said.push(f.as_str()?.replace('\\', "/"));
    }
    said.push("pixelSizes".into());
    for size in list("pixelSizes")? {
        let n = size.as_f64()? as f32;
        said.push(format!("{:08x}", if n == 0.0 { 0 } else { n.to_bits() }));
    }
    said.push("materials".into());
    if let Some(v) = look.get("materials").filter(|v| !v.is_null()) {
        let sorted: BTreeMap<&String, &Value> = v.as_object()?.iter().collect();
        for (name, material) in sorted {
            said.extend([name.clone(), material.as_str()?.to_string()]);
        }
    }
    Some(crate::hash::sha256_hex(said.join("\0").as_bytes())[..8].to_string())
}

/// Where Kiln.Blocks writes the report of a mod in the game's `kiln/mods`.
pub fn report_path(game: &Path, mod_id: &str) -> PathBuf {
    game.join("kiln/data/blocks").join(format!("{mod_id}.json"))
}

/// The report of the mod at `dir`. Kiln writes it two folders above the folder or package it loads
/// (`BlocksBridge.BlockReportFile`): beside a mod in the Library or in the game's profile copy, and at [`report_path`] only
/// for a drop-in, whose old report counts while the mod has none of its own.
fn report_of(dir: &Path, game: &Path, mod_id: &str) -> PathBuf {
    dir.parent()
        .and_then(Path::parent)
        .map(|d| d.join("data/blocks").join(format!("{mod_id}.json")))
        .filter(|p| p.is_file())
        .unwrap_or_else(|| report_path(game, mod_id))
}

fn safe_dir(name: &str) -> String {
    name.chars().map(|c| if c.is_ascii_alphanumeric() || c == '_' || c == '-' || c == '.' { c } else { '_' }).collect::<String>().trim_start_matches('.').to_string()
}

/// Whether a mod id can name its block report (`<id>.json` beside the others): one plain file name on every system.
/// A mod's `kiln.mod.json` id is the mod author's text; any other is skipped (never a path out of the folder).
fn safe_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 128
        && id != "."
        && id != ".."
        && !id.chars().any(|c| c.is_control() || matches!(c, '/' | '\\' | ':' | '*' | '?' | '"' | '<' | '>' | '|'))
}

/// The folder of a mod's copied models under `looks/`: the id when it is a plain portable name already, else the id made
/// plain (no dots: `con.txt` stays a device name on Windows) plus a hash of it, so two ids never share one and none is
/// empty, hidden or a Windows device name (`con`, `nul`, `com1` ...).
fn look_dir(id: &str) -> String {
    let plain = safe_dir(id);
    let stem = plain.split('.').next().unwrap_or("").to_ascii_lowercase();
    let device = matches!(stem.as_str(), "con" | "prn" | "aux" | "nul")
        || (stem.len() == 4 && (stem.starts_with("com") || stem.starts_with("lpt")) && stem.as_bytes()[3].is_ascii_digit());
    if plain == id && !device && !plain.is_empty() && !plain.ends_with('.') {
        return plain;
    }
    let h = Sha1::digest(id.as_bytes());
    let stem: String = plain.replace('.', "_").chars().take(64).collect();
    format!("{stem}{}{:02x}{:02x}{:02x}{:02x}", if stem.is_empty() { "" } else { "-" }, h[0], h[1], h[2], h[3])
}

/// A relative path as a url path: each segment percent-encoded but the unreserved characters.
fn url_path(rel: &str) -> String {
    rel.split('/')
        .map(|seg| {
            seg.bytes()
                .map(|b| if b.is_ascii_alphanumeric() || b"-._~".contains(&b) { (b as char).to_string() } else { format!("%{b:02X}") })
                .collect::<String>()
        })
        .collect::<Vec<_>>()
        .join("/")
}

fn percent_decode(s: &str) -> String {
    let b = s.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    let hex = |c: u8| (c as char).to_digit(16).map(|d| d as u8);
    while i < b.len() {
        if b[i] == b'%' && i + 2 < b.len() {
            if let (Some(h), Some(l)) = (hex(b[i + 1]), hex(b[i + 2])) {
                out.push(h << 4 | l);
                i += 3;
                continue;
            }
        }
        out.push(b[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

/// A glTF `uri` a url parser can only resolve against the model's own url: no scheme or drive (`:`), not absolute or a
/// host (`/`, `//`), and none of what a parser drops or reads as a slash (spaces at the ends, tabs, newlines, `\`). The
/// renderer fetches the uri as the file writes it, so anything else could leave the mod's copied folder or the machine.
fn plain_uri(uri: &str) -> bool {
    !uri.is_empty() && uri.trim() == uri && !uri.starts_with('/') && !uri.chars().any(|c| c.is_control() || c == '\\' || c == ':')
}

/// The morph target names of a glTF's JSON (`meshes[].extras.targetNames`, then the primitives'), each once, in order.
fn target_names(doc: &Value) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    let mut add = |v: Option<&Value>| {
        for n in v.and_then(Value::as_array).into_iter().flatten().filter_map(Value::as_str) {
            if !out.iter().any(|x| x == n) {
                out.push(n.to_string());
            }
        }
    };
    for m in doc.get("meshes").and_then(Value::as_array).into_iter().flatten() {
        add(m.pointer("/extras/targetNames"));
        for p in m.get("primitives").and_then(Value::as_array).into_iter().flatten() {
            add(p.pointer("/extras/targetNames"));
        }
    }
    out
}

/// The JSON chunk of a binary glTF.
fn glb_json(b: &[u8]) -> Option<Value> {
    if b.len() < 20 || &b[0..4] != b"glTF" || u32::from_le_bytes(b[4..8].try_into().ok()?) != 2 {
        return None;
    }
    let len = u32::from_le_bytes(b[12..16].try_into().ok()?) as usize;
    if &b[16..20] != b"JSON" || 20 + len > b.len() {
        return None;
    }
    serde_json::from_slice(&b[20..20 + len]).ok()
}

/// A model's material mapping from a `materials` object (`{ "gltfMat": "guid-or-name", "*": "..." }`) or a model step's
/// `material` / `materialMap` fields. Trims values and drops blanks.
fn read_materials(v: Option<&Value>) -> BTreeMap<String, String> {
    let mut out = BTreeMap::new();
    let Some(map) = v.and_then(Value::as_object) else { return out };
    for (k, val) in map {
        if let Some(s) = val.as_str().map(str::trim).filter(|s| !s.is_empty()) {
            out.insert(k.clone(), s.to_string());
        }
    }
    out
}

type NamedModel = (String, Option<String>, Option<BTreeMap<String, String>>);
/// A model a mod's files name: [`NamedModel`] by its name as written, and what a worn step or look says of its bones
/// (None: nothing, a model step; Some(None): the player's; Some(set): bones of the mod's own), and a look's [`look_key`].
type Named = (String, Option<String>, Option<BTreeMap<String, String>>, Option<Option<String>>, Option<String>);

/// The models the mod's own files name, each name as written (the game derives a model's GUID from that, whatever case
/// the file has) with the `attach`, `materials` mapping and `bones` they give it: the look in a blocks file that names the
/// file, or a "worn" / "model" step of its cook recipe (tools/modelcook cook/worn.py: what the cooked sidecar says is from
/// these). The mapping is None where the file doesn't tell it: a model step that leaves the materials to its base model.
fn named_models(tree: &ModTree) -> Vec<Named> {
    fn take(out: &mut Vec<Named>, look: &Value) {
        let attach = look.get("attach").and_then(Value::as_str);
        let mats = read_materials(look.get("materials"));
        let bones = look.get("bones").and_then(Value::as_str).map(str::trim).filter(|b| !b.is_empty());
        let files = [look.get("model"), look.get("female")];
        let variants = look.get("variants").and_then(Value::as_object).into_iter().flat_map(Map::values);
        let model = files[0].and_then(Value::as_str);
        for f in files.into_iter().flatten().chain(variants).filter_map(Value::as_str) {
            let key = look_key(look, model.is_some_and(|m| m.replace('\\', "/") == f.replace('\\', "/")));
            out.push((model_name(f), attach.map(str::to_string), Some(mats.clone()), Some(bones.map(str::to_string)), key));
        }
    }
    let mut out = Vec::new();
    let recipe = read_jsonc(tree, "assets/cook.json", MAX_BLOCKS);
    // the recipe first, from its end: a step that names the same file as a block or an earlier step wins in the cook (cook/recipe.py)
    for step in recipe.as_ref().and_then(|r| r.get("steps")).and_then(Value::as_array).into_iter().flatten().rev() {
        match step.get("op").and_then(Value::as_str) {
            Some("worn") => take(&mut out, step),
            Some("model") => {
                let attach = step.get("attach").and_then(Value::as_str).map(str::to_string);
                let mut mats = read_materials(step.get("materialMap"));
                if let Some(m) = step.get("material").and_then(Value::as_str).map(str::trim).filter(|s| !s.is_empty()) {
                    mats.insert("*".into(), m.to_string());
                }
                let file = step.get("gltf").and_then(|g| g.as_str().or_else(|| g.as_array().and_then(|a| a.first()).and_then(Value::as_str)));
                let name = step.get("name").and_then(Value::as_str).map(model_name).or_else(|| file.map(model_name));
                if let Some(n) = name {
                    let bones = step.get("bones").and_then(Value::as_str).map(|b| Some(b.trim().to_string()));
                    out.push((n, attach, (!mats.is_empty() || step.get("base").is_none()).then_some(mats), bones, None));
                }
            }
            _ => {}
        }
    }
    // serde_json maps may sort keys. Preserve the cook's file and declaration order, including
    // the first position but last value of a repeated key.
    fn ordered(object: &crate::jsonc::Node) -> impl Iterator<Item = &crate::jsonc::Node> {
        let mut last: HashMap<_, _> = object.members().iter().map(|m| (&m.key, &m.value)).collect();
        object.members().iter().filter_map(move |m| last.remove(&m.key))
    }
    for f in block_files(tree) {
        let Ok(bytes) = tree.read(Path::new(&f), MAX_BLOCKS) else { continue };
        let Ok((_, doc)) = crate::jsonc::parse_tree_bytes(&bytes) else { continue };
        let entries = |sec: &str| doc.get(sec).into_iter().flat_map(ordered);
        entries("wornLooks").for_each(|v| take(&mut out, &v.to_value()));
        for sec in ["cosmetics", "armor", "hair", "beards", "bodyParts"] {
            entries(sec).filter_map(|c| c.get("look")).for_each(|v| take(&mut out, &v.to_value()));
        }
        entries("armorSets").flat_map(ordered).for_each(|v| take(&mut out, &v.to_value()));
    }
    out
}

/// The model file of each of the mod's bone sets, as its cook takes them (cook/recipe.py): a "boneSet" step of its recipe
/// (a set declared in code), else the last `boneSets.<name>.model` of its blocks files.
fn bone_set_models(tree: &ModTree) -> HashMap<String, String> {
    let mut out = HashMap::new();
    for f in block_files(tree) {
        let Some(doc) = read_jsonc(tree, &f, MAX_BLOCKS) else { continue };
        for (name, set) in doc.get("boneSets").and_then(Value::as_object).into_iter().flatten() {
            if let Some(m) = set.get("model").and_then(Value::as_str) {
                out.insert(name.clone(), m.to_string());
            }
        }
    }
    let recipe = read_jsonc(tree, "assets/cook.json", MAX_BLOCKS);
    for step in recipe.as_ref().and_then(|r| r.get("steps")).and_then(Value::as_array).into_iter().flatten() {
        let text = |k: &str| step.get(k).and_then(Value::as_str);
        if let (Some("boneSet"), Some(name), Some(m)) = (text("op"), text("name"), text("model")) {
            out.insert(name.to_string(), m.to_string());
        }
    }
    out
}

/// The cooked folders of a packaged mod, one for each package the game or a cook unpacked (named by its SHA-256):
/// `<data>/<id>/.kiln-content/<sha256>/assets/cooked` ([`crate::mod_package::Content::folder`]).
fn content_cooked(data: &Path, mod_id: &str) -> Vec<(String, PathBuf)> {
    let mut v: Vec<(String, PathBuf)> = std::fs::read_dir(data.join(mod_id).join(crate::mod_package::CONTENT))
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| (e.file_name().to_string_lossy().into_owned(), e.path().join(crate::hash::COOKED)))
        .filter(|(name, _)| name.len() == 64 && name.bytes().all(|b| b.is_ascii_hexdigit()))
        .collect();
    v.sort();
    v
}

/// The cooked models' sidecars (`<stem>.model.json`) in a cooked folder, sorted.
fn sidecar_files(cooked: &Path) -> Vec<PathBuf> {
    let mut v: Vec<PathBuf> = std::fs::read_dir(cooked)
        .into_iter()
        .flatten()
        .flatten()
        .filter(|e| e.file_name().to_string_lossy().ends_with(".model.json"))
        .map(|e| e.path())
        .collect();
    v.sort();
    v
}

/// The sidecars of a mod's cooked models: its own, and for a package those the cook made of exactly this package.
fn sidecars(tree: &ModTree, mod_id: &str, data: Option<&Path>) -> Vec<Value> {
    let own = tree.list(crate::hash::COOKED, "json").into_iter().filter(|f| f.ends_with(".model.json"));
    let mut texts: Vec<Vec<u8>> = own.filter_map(|f| tree.read(Path::new(&f), MAX_SIDECAR).ok()).collect();
    if let Some((package, data)) = tree.package().zip(data) {
        let made: Vec<(String, Vec<PathBuf>)> =
            content_cooked(data, mod_id).into_iter().map(|(sha, dir)| (sha, sidecar_files(&dir))).filter(|(_, f)| !f.is_empty()).collect();
        // the package is read through for its hash only when there is something to find by it
        if !made.is_empty() && let Ok((sha, _)) = crate::hash::sha256_file(package) {
            let files = made.into_iter().filter(|(name, _)| name.eq_ignore_ascii_case(&sha)).flat_map(|(_, f)| f);
            texts.extend(files.filter_map(|f| read_capped(&f, MAX_SIDECAR).ok()));
        }
    }
    texts.iter().filter_map(|b| serde_json::from_slice(b).ok()).collect()
}

/// If a cooked sidecar's `materials` array names exactly one unique material GUID, map `"*"` to it, for a model whose
/// materials no file of the mod tells. Several (which glTF material has which is not in the sidecar): None.
fn sidecar_single_material(v: &Value) -> Option<BTreeMap<String, String>> {
    let arr = v.get("materials").and_then(Value::as_array)?;
    let mut first: Option<&str> = None;
    for item in arr {
        let s = item.as_str().map(str::trim).filter(|s| !s.is_empty())?;
        match first {
            None => first = Some(s),
            Some(prev) if prev.eq_ignore_ascii_case(s) => {}
            Some(_) => return None,
        }
    }
    first.map(|m| BTreeMap::from([("*".to_string(), m.to_string())]))
}

/// One mod's models: its glTF files by derived GUID and the cooked sidecars', copied once each.
struct Models<'a> {
    mod_id: &'a str,
    tree: Rc<ModTree>,
    dest: PathBuf,
    url: String,
    /// GUID (lower case) -> (file relative to the mod, attach, the materials its cook takes: the recipe's step for the
    /// file, else the first look in a blocks file that names it, else the cooked sidecar's; None: none of them says)
    by_guid: HashMap<String, NamedModel>,
    /// GUID a look of this mod has for a model -> the model's name and the other GUID its cooked file says
    strays: HashMap<String, (String, String)>,
    /// GUID of a model on bones of the mod's own -> the set's name, also as `mod:set` (empty: an old cooked file says no more)
    boned: HashMap<String, String>,
    rigs: HashMap<String, String>,
    done: HashMap<String, Value>,
    copied: HashSet<String>,
    files: usize,
    /// What it has copied, in bytes (at most MAX_MOD_BYTES).
    bytes: u64,
}

impl<'a> Models<'a> {
    fn new(tree: Rc<ModTree>, mod_id: &'a str, folder: &str, out: &Path, data: Option<&Path>) -> Self {
        let files = tree.gltf_files(MAX_WALK, MAX_DEPTH);
        let mut by_guid: HashMap<String, NamedModel> = HashMap::new();
        let lower: HashMap<String, String> = files.iter().map(|f| (model_name(f).to_ascii_lowercase(), f.clone())).collect();
        let mut hints: HashMap<String, String> = HashMap::new();
        let mut mat_hints: HashMap<String, BTreeMap<String, String>> = HashMap::new();
        let named = named_models(&tree);
        let mut bone_hints: HashMap<String, Option<String>> = HashMap::new();
        let mut boned: HashMap<String, String> = HashMap::new();
        // a look that wears another look's file in its own way has a model of its own: whichever does, the block report says it
        let mut own_looks: HashMap<String, NamedModel> = HashMap::new();
        for (name, attach, mats, bones, look) in &named {
            let key = name.to_ascii_lowercase();
            if let (Some(look), Some(file)) = (look, lower.get(&key)) {
                let guid = derive_guid(mod_id, "model", &format!("{name}-look-{look}"));
                // Hash what was written. The cook takes omitted fields from the file's plain model.
                if let Some(set) = bones.as_ref().and_then(Option::as_ref).or_else(|| bone_hints.get(&key).and_then(Option::as_ref)) {
                    boned.entry(guid.clone()).or_insert_with(|| set.clone());
                }
                let at = attach.clone().or_else(|| hints.get(&key).cloned());
                let mapping = mats.clone().filter(|m| !m.is_empty()).or_else(|| mat_hints.get(&key).cloned()).or_else(|| mats.clone());
                own_looks.entry(guid).or_insert_with(|| (file.clone(), at, mapping));
            }
            if let Some(a) = attach {
                if !bone_hints.contains_key(&key) {
                    hints.entry(key.clone()).or_insert_with(|| a.clone());
                }
            }
            // as in the cook, the first worn step or look to name the file says, also that it is on the player's bones
            if let Some(b) = bones {
                bone_hints.entry(key.clone()).or_insert_with(|| b.clone());
                if let Some(set) = &bone_hints[&key] {
                    boned.entry(derive_guid(mod_id, "model", name)).or_insert_with(|| set.clone());
                }
            }
            // the first to name the file, as in the cook, also when it maps nothing (the glTF's own are cooked then)
            if let Some(m) = mats {
                mat_hints.entry(key).or_insert_with(|| m.clone());
            }
        }
        let mut strays: HashMap<String, (String, String)> = HashMap::new();
        // the cooked sidecars: the GUID the cook gave each model, its name as the block wrote it, where a rigid one sits
        // (what the mod's own files say of that comes first: an older cook may say another)
        for v in sidecars(&tree, mod_id, data) {
            let (Some(guid), Some(name)) = (v.get("guid").and_then(Value::as_str), v.get("name").and_then(Value::as_str)) else { continue };
            if own_looks.contains_key(&guid.to_ascii_lowercase()) && !guid.eq_ignore_ascii_case(&derive_guid(mod_id, "model", name)) {
                continue;
            }
            let key = name.replace('\\', "/").to_ascii_lowercase();
            let Some(file) = lower.get(&key) else { continue };
            let attach = hints.get(&key).cloned().or_else(|| v.get("attach").and_then(Value::as_str).map(str::to_string));
            let mats = mat_hints.get(&key).cloned().or_else(|| sidecar_single_material(&v));
            let cooked_on = v.get("boneSet").and_then(|b| b.get("name")).and_then(Value::as_str).map(str::to_string);
            let set = bone_hints.get(&key).cloned().flatten().or(cooked_on);
            if set.is_some() || v.get("boneSet").is_some_and(Value::is_object) {
                boned.insert(guid.to_ascii_lowercase(), set.unwrap_or_default());
            }
            by_guid.insert(guid.to_ascii_lowercase(), (file.clone(), attach, mats));
            let ours = derive_guid(mod_id, "model", &name.replace('\\', "/"));
            if !guid.eq_ignore_ascii_case(&ours) {
                strays.insert(ours, (name.to_string(), guid.to_string()));
            }
        }
        // one that fits is there too (a package's own beside those the cook made)
        strays.retain(|ours, _| !by_guid.contains_key(ours));
        for (name, ..) in &named {
            let key = name.to_ascii_lowercase();
            if let Some(file) = lower.get(&key) {
                by_guid.entry(derive_guid(mod_id, "model", name)).or_insert_with(|| {
                    (file.clone(), hints.get(&key).cloned(), mat_hints.get(&key).cloned())
                });
            }
        }
        for f in &files {
            let name = model_name(f);
            let key = name.to_ascii_lowercase();
            if let Some(Some(b)) = bone_hints.get(&key) {
                boned.entry(derive_guid(mod_id, "model", &name)).or_insert_with(|| b.clone());
            }
            by_guid.entry(derive_guid(mod_id, "model", &name)).or_insert_with(|| {
                (f.clone(), hints.get(&key).cloned(), mat_hints.get(&key).cloned())
            });
        }
        for (guid, own) in own_looks {
            by_guid.entry(guid).or_insert(own);
        }
        let rigs = if boned.is_empty() { HashMap::new() } else { bone_set_models(&tree) };
        Models {
            mod_id,
            tree,
            dest: out.join(DIR).join(folder),
            url: format!("{}/{DIR}/{}", super::modded::DIR, url_path(folder)),
            by_guid,
            strays,
            boned,
            rigs,
            done: HashMap::new(),
            copied: HashSet::new(),
            files: 0,
            bytes: 0,
        }
    }

    /// A model entry as look-parts.js reads it: `{item}`, `{gltf, morphs, attach[, materials][, bones, rig]}`, or null (not
    /// found, not copied).
    /// The materials are the ones the model's cook takes ([`Models::by_guid`]: a cooked model of the file, or a look's own). `item_mats`, the look block's own `worn.materials` (from the block report), count where none of those says:
    /// a look in code whose file has no step yet.
    fn entry(&mut self, v: Option<&Value>, what: &str, item_mats: &BTreeMap<String, String>, problems: &mut Vec<String>) -> Value {
        let Some(s) = v.and_then(Value::as_str) else { return Value::Null };
        if let Some(name) = s.strip_prefix("item:") {
            return json!({ "item": name });
        }
        let guid = s.trim().trim_matches(['{', '}']).to_ascii_lowercase();
        let base = if let Some(e) = self.done.get(&guid) {
            e.clone()
        } else {
            if let Some((name, theirs)) = self.strays.get(&guid) {
                problems.push(format!(
                    "{}: {what}: the cooked file of {name} has the model GUID {theirs}, and this mod's look asks for {guid}, so it is not used. It was probably cooked under another mod id: run kiln cook for this mod",
                    self.mod_id
                ));
            }
            let e = match self.by_guid.get(&guid).cloned() {
                Some((file, attach, _)) => match self.copy(&file, problems) {
                    Some((url, morphs)) => {
                        let mut e = json!({ "gltf": url, "morphs": morphs, "attach": attach });
                        if let Some(set) = self.boned.get(&guid).cloned() {
                            e["bones"] = json!(true);
                            // where the set's bones are, for a rigid model on one of them
                            let short = set.rsplit(':').next().unwrap_or_default();
                            let rig = self.rigs.get(short).cloned().filter(|_| e["attach"].is_string());
                            if let Some((url, _)) = rig.and_then(|f| self.copy(&f, problems)) {
                                e["rig"] = json!(url);
                            }
                        }
                        e
                    }
                    None => Value::Null,
                },
                None => {
                    problems.push(format!("{}: {what}: no glTF file of the mod has the model {guid}", self.mod_id));
                    Value::Null
                }
            };
            self.done.insert(guid.clone(), e.clone());
            e
        };
        let mut e = base;
        if let Some(obj) = e.as_object_mut() {
            let mats = self.by_guid.get(&guid).and_then(|(_, _, m)| m.as_ref()).unwrap_or(item_mats);
            if !mats.is_empty() {
                obj.insert("materials".into(), json!(mats));
            }
        }
        e
    }

    /// The file at `rel` (already free of `..` and absolute forms, [`inside`]), read only when it really is in the mod
    /// ([`ModTree::read_inside`]).
    fn read(&self, rel: &str, problems: &mut Vec<String>) -> Option<Vec<u8>> {
        match self.tree.read_inside(rel, MAX_FILE) {
            Ok(b) => Some(b),
            Err(e) => {
                let why = e.unwrap_or_else(|| "not a file in the mod's folder".into());
                problems.push(format!("{}: {rel}: {why}", self.mod_id));
                None
            }
        }
    }

    fn put(&mut self, rel: &str, bytes: &[u8], problems: &mut Vec<String>) -> bool {
        if self.copied.contains(rel) {
            return true;
        }
        if self.bytes + bytes.len() as u64 > MAX_MOD_BYTES {
            problems.push(format!("{}: {rel}: the mod's looks are over {} MB; not copied", self.mod_id, MAX_MOD_BYTES >> 20));
            return false;
        }
        self.copied.insert(rel.to_string());
        match write_file(&self.dest.join(rel), bytes) {
            Ok(_) => {
                self.files += 1;
                self.bytes += bytes.len() as u64;
                true
            }
            Err(e) => {
                problems.push(e.message);
                false
            }
        }
    }

    /// Copies a model (a .glb or .gltf with the files it names) and returns its url and morph target names.
    fn copy(&mut self, file: &str, problems: &mut Vec<String>) -> Option<(String, Vec<String>)> {
        let rel = inside(file)?;
        let bytes = self.read(&rel, problems)?;
        let doc = if rel.to_ascii_lowercase().ends_with(".glb") {
            glb_json(&bytes)
        } else {
            serde_json::from_slice::<Value>(&bytes).ok()
        };
        let Some(doc) = doc else {
            problems.push(format!("{}: {rel}: not a glTF 2.0 file", self.mod_id));
            return None;
        };
        {
            // the buffers and images it names (a .glb may name some too, besides its own BIN chunk), next to it as in the
            // mod; one outside the mod's folder, or anything but a relative path (http:, file:, ...), refuses the model:
            // the renderer would fetch it as written
            let parent = rel.rsplit_once('/').map(|(d, _)| d).unwrap_or("");
            let mut deps = Vec::new();
            for key in ["buffers", "images"] {
                for x in doc.get(key).and_then(Value::as_array).into_iter().flatten() {
                    let Some(uri) = x.get("uri").and_then(Value::as_str) else { continue };
                    if uri.starts_with("data:") {
                        continue;
                    }
                    let joined = if parent.is_empty() { percent_decode(uri) } else { format!("{parent}/{}", percent_decode(uri)) };
                    match inside(&joined).filter(|_| plain_uri(uri)) {
                        Some(d) if deps.contains(&d) => {}
                        Some(_) if deps.len() >= MAX_DEPS => {
                            problems.push(format!("{}: {rel}: names more than {MAX_DEPS} files", self.mod_id));
                            return None;
                        }
                        Some(d) => deps.push(d),
                        None => {
                            problems.push(format!("{}: {rel}: {uri} is outside the mod's folder", self.mod_id));
                            return None;
                        }
                    }
                }
            }
            // each read once (a file another model already copied is not read again), all before any is written, and
            // never more in memory than the mod may still copy
            let mut got = Vec::new();
            let mut sum = bytes.len() as u64;
            for d in deps.into_iter().filter(|d| !self.copied.contains(d)) {
                let b = self.read(&d, problems)?;
                sum += b.len() as u64;
                if self.bytes + sum > MAX_MOD_BYTES {
                    problems.push(format!("{}: {rel}: the mod's looks are over {} MB; not copied", self.mod_id, MAX_MOD_BYTES >> 20));
                    return None;
                }
                got.push((b, d));
            }
            for (b, d) in got {
                if !self.put(&d, &b, problems) {
                    return None;
                }
            }
        }
        if !self.put(&rel, &bytes, problems) {
            return None;
        }
        Some((format!("{}/{}", self.url, url_path(&rel)), target_names(&doc)))
    }
}

fn names(v: Option<&Value>) -> Option<Value> {
    v.and_then(Value::as_array).map(|a| Value::Array(a.iter().filter(|x| x.is_string()).cloned().collect()))
}

/// Kiln.Visuals' table of the game's looks (`kind  number  id  knowledge  debugName` rows).
const TABLE: &str = include_str!("../../../../managed/services/Kiln.Visuals/Data/character-looks.tsv");
/// The largest `blocks/*.json` and `kiln.mod.json` read, and the largest entry DLL looked into.
const MAX_BLOCKS: u64 = 4 << 20;
const MAX_DLL: u64 = 64 << 20;
/// The largest preview picture copied.
const MAX_PICTURE: u64 = 8 << 20;
/// The block sections of `blocks/*.json` that make looks (FurnitureModel's hair, beards, bodyParts and bodyPlaces;
/// CharacterLookBlocks).
const LOOK_SECTIONS: [&str; 6] = ["characterColors", "characterPresets", "hair", "beards", "bodyParts", "bodyPlaces"];
/// The block types a mod's code makes looks with: their names in its entry DLL's metadata say it has looks to read.
const LOOK_TYPES: [&[u8]; 6] = [b"HairBlock\0", b"BeardBlock\0", b"BodyPartBlock\0", b"BodyPlaceBlock\0", b"CharacterColorBlock\0",
    b"CharacterPresetBlock\0"];

/// The game's hairstyles and beards by debug name (lower case): a mod style that is `like` one has it as its base, the
/// style the game's bytes keep under it (Kiln.Blocks HairBlocks: CharacterCatalog.GameStyleNamed).
fn game_styles() -> &'static HashMap<String, u32> {
    static S: std::sync::OnceLock<HashMap<String, u32>> = std::sync::OnceLock::new();
    S.get_or_init(|| {
        TABLE
            .lines()
            .filter_map(|l| {
                let f: Vec<&str> = l.trim_end_matches('\r').split('\t').collect();
                let id = u32::from_str_radix(f.get(2)?, 16).ok().filter(|id| *id != 0)?;
                (matches!(f[0], "hairstyle" | "beard") && f.len() > 4 && f[4] != "-").then(|| (f[4].to_ascii_lowercase(), id))
            })
            .collect()
    })
}

/// A JSON file of the mod as Kiln reads it (comments and trailing commas allowed), at most `max` bytes; `Err` says why
/// not.
fn jsonc(tree: &ModTree, rel: &str, max: u64) -> std::result::Result<Value, String> {
    let b = tree.read(Path::new(rel), max)?;
    super::modded::parse_jsonc(String::from_utf8_lossy(&b).trim_start_matches('\u{feff}')).map_err(|e| e.message)
}

fn read_jsonc(tree: &ModTree, rel: &str, max: u64) -> Option<Value> {
    jsonc(tree, rel, max).ok()
}

/// The mod's `blocks/*.json` and `blocks/generated/*.json` (Kiln.Blocks reads both), sorted.
fn block_files(tree: &ModTree) -> Vec<String> {
    let mut v = tree.list("blocks", "json");
    v.sort_by(|a, b| a.encode_utf16().cmp(b.encode_utf16()));
    v.extend(tree.list("blocks/generated", "json"));
    v
}

/// What the mod's own files say about its looks, read before the game has loaded it: each look block's name (the `name`
/// its `blocks/*.json` gives it: the report has none for colours and presets), and whether it has looks at all (a look
/// section in a blocks file, or a look block type its DLL's code uses).
struct ModFiles {
    names: HashMap<String, String>,
    has_looks: bool,
}

impl ModFiles {
    fn read(mod_id: &str, tree: &ModTree, with_dlls: bool, problems: &mut Vec<String>) -> Self {
        let mut names = HashMap::new();
        let mut has_looks = false;
        for f in block_files(tree) {
            let doc = match jsonc(tree, &f, MAX_BLOCKS) {
                Ok(doc) => doc,
                Err(e) => {
                    problems.push(format!("{mod_id}: {f}: {e}"));
                    continue;
                }
            };
            for sec in LOOK_SECTIONS {
                let Some(blocks) = doc.get(sec).and_then(Value::as_object) else { continue };
                has_looks |= !blocks.is_empty();
                for (name, b) in blocks {
                    if let Some(n) = b.get("name").and_then(Value::as_str).map(str::trim).filter(|n| !n.is_empty()) {
                        names.entry(name.clone()).or_insert_with(|| n.to_string());
                    }
                }
            }
        }
        if with_dlls && !has_looks {
            // the DLLs at the top of the mod (its entry assembly among them)
            has_looks = tree.list("", "dll").iter().any(|d| {
                tree.read(Path::new(d), MAX_DLL).is_ok_and(|b| {
                    // each type name in the metadata's strings: "...Block\0" preceded by one of the look types
                    b.windows(6).enumerate().any(|(i, w)| {
                        w == b"Block\0" && LOOK_TYPES.iter().any(|t| i + 6 >= t.len() && &b[i + 6 - t.len()..i + 6] == *t
                            && (i + 6 == t.len() || !b[i + 5 - t.len()].is_ascii_alphanumeric()))
                    })
                })
            });
        }
        ModFiles { names, has_looks }
    }
}

/// The mod's name from its `kiln.mod.json` (else its id).
fn mod_name(tree: &ModTree, id: &str) -> String {
    read_jsonc(tree, "kiln.mod.json", MAX_BLOCKS)
        .and_then(|v| v.get("name").and_then(Value::as_str).map(str::trim).filter(|n| !n.is_empty()).map(String::from))
        .unwrap_or_else(|| id.to_string())
}

impl Models<'_> {
    /// A preview picture the block names (relative to the mod's folder): copied beside the models when it is a PNG inside
    /// the folder; its url, or None.
    fn picture(&mut self, rel: Option<&Value>, problems: &mut Vec<String>) -> Value {
        let Some(rel) = rel.and_then(Value::as_str).and_then(inside) else { return Value::Null };
        if !rel.to_ascii_lowercase().ends_with(".png") {
            return Value::Null;
        }
        if let Some(e) = self.done.get(&format!("picture:{rel}")) {
            return e.clone();
        }
        let got = self.tree.read_inside(&rel, MAX_PICTURE).ok().filter(|b| b.starts_with(b"\x89PNG\r\n\x1a\n"));
        let url = match got {
            Some(b) if self.put(&rel, &b, problems) => json!(format!("{}/{}", self.url, url_path(&rel))),
            Some(_) => Value::Null,
            None => {
                problems.push(format!("{}: {rel}: not a PNG picture in the mod's folder", self.mod_id));
                Value::Null
            }
        };
        self.done.insert(format!("picture:{rel}"), url.clone());
        url
    }
}

/// The text of a look's unlock rule as the report writes it (null: anyone may pick it).
fn unlock_of(v: Option<&Value>) -> Value {
    v.filter(|u| u.as_str().is_some_and(|s| !s.is_empty() && s != "Always")).cloned().unwrap_or(Value::Null)
}

/// The looks of the installed mods (the first of an id wins, any case; an id that is not a plain file name is skipped
/// with a problem), their models and preview pictures copied into `<out>/looks/<folder>/` ([`look_dir`]). `mods` are the
/// overlay's mods and the enabled ones without content (`ModdedInputs::looks`), in the order [`super::modded::look_sources`]
/// gives (enabled first). Returns `looks.json`'s content: `{format: 1, mods, items, placed, places, regions, colors,
/// presets, problems}` (look-parts.js readModLooks): `items` are the looks of the game's own slots, `placed` the parts in
/// mods' places. `mods[]` says for each mod whether the game loads it (`enabled`: not only in the library),
/// whether its looks are known (`report`) and, when not, whether it has looks Kiln has not read yet (`pending`: start the
/// game once with it on).
pub fn build(mods: &[ModSource], game: Option<&Path>, out: &Path) -> Value {
    build_with(mods, game, None, out, &mut Trees::default(), &[])
}

/// [`build`] with the folder the game's mods keep their data in, the mods the overlay has opened already, and the
/// problems it found before them.
fn build_with(mods: &[ModSource], game: Option<&Path>, data: Option<&Path>, out: &Path, trees: &mut Trees, found: &[String]) -> Value {
    let mut items = Vec::new();
    let mut placed = Vec::new();
    let mut places = Vec::new();
    let mut regions = Vec::new();
    let mut colors = Vec::new();
    let mut presets = Vec::new();
    let mut listed = Vec::new();
    let mut problems: Vec<String> = found.to_vec();
    let mut seen = HashSet::new();
    let mut folders = HashSet::new();
    for m in mods {
        // the first of an id wins, any case (as the launcher's mod list: unique_mod_ids)
        let mid = m.id.trim();
        if mid.is_empty() || seen.contains(&mid.to_lowercase()) {
            continue;
        }
        let tree = match trees.get(&m.dir, &|| false) {
            Ok(tree) => tree,
            Err(e) => {
                problems.push(e);
                continue;
            }
        };
        seen.insert(mid.to_lowercase());
        let Some(game) = game else { continue };
        if !safe_id(mid) {
            problems.push(format!("{mid:?}: the mod's id is not a plain file name; its looks are skipped"));
            continue;
        }
        let folder = look_dir(mid);
        if !folders.insert(folder.to_lowercase()) {
            problems.push(format!("{mid}: another mod's looks have the folder {folder}; its looks are skipped"));
            continue;
        }
        let enabled = m.origin != "library";
        let report = report_of(&m.dir, game, mid);
        let doc = match read_capped(&report, MAX_REPORT) {
            Ok(t) => match serde_json::from_slice::<Value>(&t) {
                Ok(v) => Some(v),
                Err(e) => {
                    problems.push(format!("{}: {e}", report.display()));
                    None
                }
            },
            Err(e) if report.exists() => {
                problems.push(format!("{}: {e}", report.display()));
                None
            }
            Err(_) => None,
        };
        let blocks = doc.as_ref().and_then(|d| d.get("blocks")).and_then(Value::as_object);
        // what the mod's files name: the colours' and presets' names; an enabled mod without a report that has looks is
        // one the game has not loaded yet (its DLL is only looked into then)
        let files = ModFiles::read(mid, &tree, enabled && blocks.is_none(), &mut problems);
        listed.push(json!({ "id": mid, "name": mod_name(&tree, mid), "enabled": enabled, "report": blocks.is_some(),
            "pending": enabled && blocks.is_none() && files.has_looks }));
        let Some(blocks) = blocks else { continue };
        let blocks: BTreeMap<&String, &Value> = blocks.iter().collect();
        let mut models: Option<Models> = None;
        let named = |name: &str| files.names.get(name).map(|n| json!(n)).unwrap_or(Value::Null);
        for (name, b) in blocks {
            let key = format!("{mid}:{name}");
            let in_place = b.get("placedPart").filter(|p| p.get("place").is_some_and(Value::is_string));
            let look = match (b.get("bodyLook").and_then(Value::as_str), b.get("bodyPart").and_then(Value::as_str)) {
                (Some(k @ ("hair" | "beard")), _) => Some(k),
                (_, Some(_)) => Some("part"),
                _ => in_place.map(|_| "placed"),
            };
            if let Some(kind) = look {
                let item = b.pointer("/items/0");
                let Some(id) = item.and_then(|i| i.get("guid")).and_then(Value::as_str).and_then(item_id) else {
                    problems.push(format!("{key}: no item GUID"));
                    continue;
                };
                let worn = b.get("worn").cloned().unwrap_or(Value::Null);
                let item_mats = read_materials(worn.get("materials"));
                let ms = models.get_or_insert_with(|| Models::new(tree.clone(), mid, &folder, out, data));
                let model = ms.entry(worn.get("model"), &format!("{name}.model"), &item_mats, &mut problems);
                let mut variants = Vec::new();
                for (i, v) in worn.get("visualModels").and_then(Value::as_array).into_iter().flatten().enumerate() {
                    // one whose file is not found stays, with no model: the preview falls back for that fit rather than
                    // drawing the plain file where the game would draw the variant
                    let e = ms.entry(v.get("model"), &format!("{name}.visualModels[{i}]"), &item_mats, &mut problems);
                    variants.push(json!({ "mask": names(v.get("mask")).unwrap_or(json!([])), "model": e }));
                }
                let layer = b.get("lookLayer");
                let like = worn.get("like").filter(|v| v.is_string()).cloned().unwrap_or(Value::Null);
                let mut o = Map::new();
                o.insert("id".into(), json!(format!("{id:08x}")));
                o.insert("key".into(), json!(key));
                o.insert("mod".into(), json!(mid));
                o.insert("kind".into(), json!(kind));
                o.insert("slot".into(), b.get("bodyPart").cloned().unwrap_or(Value::Null));
                o.insert("name".into(), item.and_then(|i| i.get("name")).cloned().unwrap_or(Value::Null));
                // what pickers call it: the block's display name, else the name its blocks file gives it
                let display = item.and_then(|i| i.get("displayName")).filter(|v| v.as_str().is_some_and(|s| !s.trim().is_empty()));
                o.insert("displayName".into(), display.cloned().unwrap_or_else(|| named(name)));
                o.insert("enabled".into(), json!(enabled));
                // a style's base: the game style it is like (what the game's bytes keep under it)
                let base = like.as_str().filter(|_| kind != "part").and_then(|l| game_styles().get(&l.to_ascii_lowercase()));
                o.insert("base".into(), base.map(|b| json!(format!("{b:08x}"))).unwrap_or(Value::Null));
                o.insert("like".into(), like);
                o.insert("model".into(), model);
                o.insert("visualModels".into(), Value::Array(variants));
                o.insert("colors".into(), names(layer.and_then(|l| l.get("colors"))).unwrap_or(json!([])));
                o.insert("unlock".into(), unlock_of(layer.and_then(|l| l.get("unlock"))));
                o.insert("preview".into(), ms.picture(layer.and_then(|l| l.get("preview")), &mut problems));
                // left out when the block leaves them out: a look `Like` an item takes that item's
                if let Some(h) = names(worn.get("hides")) {
                    o.insert("hides".into(), h);
                }
                if let Some(f) = names(worn.get("fits")) {
                    o.insert("fits".into(), f);
                }
                // the regions of the body it hides, by full name
                if let Some(r) = names(worn.get("hidesRegions")) {
                    o.insert("regions".into(), r);
                }
                let Some(p) = in_place else {
                    items.push(Value::Object(o));
                    continue;
                };
                // a part in a place: no slot of the game's, and what hides it and which gradient it takes
                for k in ["kind", "slot", "base", "colors", "unlock"] {
                    o.remove(k);
                }
                o.insert("place".into(), p["place"].clone());
                for k in ["hiddenWith", "hiddenBy", "hiddenFor"] {
                    if let Some(v) = names(p.get(k)) {
                        o.insert(k.into(), v);
                    }
                }
                if let Some(g @ ("hair" | "beard")) = p.get("gradient").and_then(Value::as_str) {
                    o.insert("gradient".into(), json!(g));
                }
                placed.push(Value::Object(o));
                continue;
            }
            if let Some(p) = b.get("bodyPlace").filter(|p| p.is_object()) {
                // its full name is the block's report key (a renamed block keeps its earlier one)
                let key = p.get("key").and_then(Value::as_str).map(str::to_string).unwrap_or_else(|| key.clone());
                places.push(json!({ "key": key, "mod": mid, "name": p.get("name"), "description": p.get("description"),
                    "unlock": unlock_of(p.get("unlock")), "enabled": enabled }));
            }
            if let Some(r) = b.get("bodyRegion").filter(|r| r.is_object()) {
                let key = r.get("key").and_then(Value::as_str).map(str::to_string).unwrap_or_else(|| key.clone());
                regions.push(json!({ "key": key, "mod": mid, "name": r.get("name"), "of": r.get("of"), "enabled": enabled }));
            }
            if let Some(c) = b.get("characterColor").filter(|c| c.is_object()) {
                colors.push(json!({ "id": c.get("id"), "key": key, "mod": mid, "kind": c.get("kind"), "color": c.get("color"),
                    "tips": c.get("tips"), "base": c.get("base"), "name": named(name), "unlock": unlock_of(c.get("unlock")),
                    "enabled": enabled }));
            }
            if let Some(p) = b.get("characterPreset").filter(|p| p.is_object()) {
                let ms = models.get_or_insert_with(|| Models::new(tree.clone(), mid, &folder, out, data));
                let preview = ms.picture(p.get("preview"), &mut problems);
                presets.push(json!({ "id": p.get("id"), "key": key, "mod": mid, "base": p.get("base"), "parts": p.get("parts"),
                    "name": named(name), "group": p.get("group").filter(|g| g.as_str().is_some_and(|s| !s.trim().is_empty())),
                    "look": p.get("look").filter(|l| l.is_string()), "unlock": unlock_of(p.get("unlock")), "preview": preview,
                    "enabled": enabled }));
            }
        }
    }
    problems.truncate(50);
    json!({ "format": 1, "mods": listed, "items": items, "placed": placed, "places": places, "regions": regions,
        "colors": colors, "presets": presets, "problems": problems })
}

/// Writes `<out>/looks.json` (and the models under `<out>/looks/`): `out` is the new `modded/` folder being made.
pub(super) fn write(mods: &[ModSource], game: Option<&Path>, data: Option<&Path>, out: &Path, trees: &mut Trees, found: &[String]) -> Result<Value> {
    let v = build_with(mods, game, data, out, trees, found);
    crate::util::write_json_atomic(&out.join(FILE), &v)?;
    Ok(v)
}

/// What `modded/` depends on for the looks: each mod's block report (rewritten when the game loads the mods), the
/// `blocks/*.json` its names come from, the cooked models' sidecars and the cook recipe (a cook may run after the overlay was
/// made), and for a mod without a report its DLLs (whether it has looks to read). `data`: [`super::modded::ModdedInputs::data`].
pub fn fingerprint_lines(mods: &[ModSource], game: Option<&Path>, data: Option<&Path>) -> Vec<PathBuf> {
    let Some(g) = game else { return Vec::new() };
    let mut v = Vec::new();
    for m in mods.iter().filter(|m| safe_id(m.id.trim())) {
        let report = report_of(&m.dir, g, m.id.trim());
        let has = report.is_file();
        v.push(report);
        if is_package(&m.dir) {
            v.push(m.dir.clone());
            if let Some(data) = data.filter(|_| has) {
                v.extend(content_cooked(data, m.id.trim()).iter().flat_map(|(_, dir)| sidecar_files(dir)));
            }
            continue;
        }
        if has {
            v.extend(Some(m.dir.join("assets/cook.json")).filter(|f| f.is_file()));
            v.extend(sidecar_files(&m.dir.join(crate::hash::COOKED)));
        }
        let tree = |sub: &str, ext: &str| {
            std::fs::read_dir(m.dir.join(sub))
                .into_iter()
                .flatten()
                .flatten()
                .map(|e| e.path())
                .filter(|p| p.is_file() && p.extension().is_some_and(|x| x.eq_ignore_ascii_case(ext)))
                .collect::<std::collections::BTreeSet<_>>()
        };
        v.extend(tree("blocks", "json"));
        v.extend(tree("blocks/generated", "json"));
        if !has && m.origin != "library" {
            v.extend(tree("", "dll"));
        }
    }
    v
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tmp(tag: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("kiln-modded-looks-{tag}-{}-{:x}", std::process::id(), crate::util::now_unix()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    fn glb(json: &Value) -> Vec<u8> {
        let mut j = serde_json::to_vec(json).unwrap();
        while j.len() % 4 != 0 {
            j.push(b' ');
        }
        let mut b = Vec::new();
        b.extend_from_slice(b"glTF");
        b.extend_from_slice(&2u32.to_le_bytes());
        b.extend_from_slice(&((20 + j.len()) as u32).to_le_bytes());
        b.extend_from_slice(&(j.len() as u32).to_le_bytes());
        b.extend_from_slice(b"JSON");
        b.extend_from_slice(&j);
        b
    }

    fn put(p: &Path, b: &[u8]) {
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, b).unwrap();
    }

    /// A hair look whose .gltf names `uri`, in a mod `id` at `dir`; returns looks.json.
    fn one_gltf(root: &Path, id: &str, dir: &Path, gltf: &Value) -> Value {
        let game = root.join("game");
        put(&dir.join("models/hair.gltf"), serde_json::to_vec(gltf).unwrap().as_slice());
        let report = json!({ "format": 1, "mod": id, "blocks": { "hair": { "items": [{ "guid": "41111111-2222-3333-4444-555555555555",
            "name": "Kiln_Hair" }], "bodyLook": "hair", "worn": { "model": derive_guid(id, "model", "models/hair") } } } });
        put(&report_path(&game, id), serde_json::to_vec(&report).unwrap().as_slice());
        build(&[ModSource { id: id.into(), dir: dir.to_path_buf(), origin: "profile".into() }], Some(&game), &root.join("out/modded"))
    }

    #[test]
    fn places_parts_in_places_regions_and_own_bones_are_read() {
        let root = tmp("places");
        let game = root.join("game");
        let dir = root.join("mods/fox");
        let id = "fox";
        let model = glb(&json!({ "asset": { "version": "2.0" } }));
        for m in ["tail", "tail-set", "ears", "wing", "plain"] {
            put(&dir.join(format!("models/{m}.glb")), &model);
        }
        put(&dir.join("blocks/fox.json"), br#"{ "boneSets": { "tail-bones": { "model": "models/tail-set.glb" } },
            "bodyPlaces": { "tail": { "name": "Tail" } },
            "bodyParts": { "fox-tail": { "name": "Fox Tail", "place": "tail",
                "look": { "model": "models/tail.glb", "bones": "tail-bones", "attach": "tail_2" } } },
            "wornLooks": { "fox-plain": { "model": "models/plain.glb", "bones": "tail-bones" } } }"#);
        // the recipe's step for a file says how it is cooked, so also that this one is on the player's bones
        put(&dir.join("assets/cook.json"), br#"{ "format": 1, "tool": "modelcook", "steps": [{ "op": "worn", "model": "models/plain.glb" }] }"#);
        let g = |p: &str| derive_guid(id, "model", p);
        // a wing cooked on bones of its own, named by no blocks file (a mod's code made its block)
        let wing = "61111111-2222-5333-8444-555555555555";
        put(&dir.join("assets/cooked/models_wing.model.json"), serde_json::to_vec(&json!({ "format": 1, "guid": wing,
            "name": "models/wing", "boneSet": { "number": 7 } })).unwrap().as_slice());
        let report = json!({ "format": 1, "mod": id, "blocks": {
            "tail": { "bodyPlace": { "key": "fox:tail", "name": "Tail", "description": null, "unlock": "Always" } },
            "ears": { "bodyPlace": { "key": "fox:old-ears", "name": "Ears", "unlock": "Mods only" } },
            "human-ears": { "bodyRegion": { "key": "fox:human-ears", "name": "Ears", "of": "Head", "shape": "0" } },
            "fox-tail": { "items": [{ "guid": "41111111-2222-3333-4444-555555555555", "name": "Kiln_FoxTail", "displayName": "Fox Tail" }],
                "worn": { "model": g("models/tail") },
                "placedPart": { "place": "fox:tail", "hiddenWith": ["Waist"], "gradient": "hair" } },
            "fox-ears": { "items": [{ "guid": "51111111-2222-3333-4444-555555555555", "name": "Kiln_FoxEars" }],
                "worn": { "model": g("models/ears"), "hides": [], "fits": [], "hidesRegions": ["fox:human-ears"] },
                "placedPart": { "place": "fox:old-ears", "hiddenFor": ["Hood"] } },
            "fox-wing": { "items": [{ "guid": "71111111-2222-3333-4444-555555555555", "name": "Kiln_FoxWing" }],
                "worn": { "model": wing }, "placedPart": { "place": "other:back" } },
            "fox-plain": { "items": [{ "guid": "81111111-2222-3333-4444-555555555555", "name": "Kiln_FoxPlain" }],
                "worn": { "model": g("models/plain") }, "placedPart": { "place": "fox:tail" } } } });
        put(&report_path(&game, id), serde_json::to_vec(&report).unwrap().as_slice());
        let v = build(&[ModSource { id: id.into(), dir: dir.clone(), origin: "profile".into() }], Some(&game), &root.join("out/modded"));
        assert_eq!(v["items"], json!([]), "{v}");
        assert_eq!(v["places"], json!([
            { "key": "fox:old-ears", "mod": "fox", "name": "Ears", "description": null, "unlock": "Mods only", "enabled": true },
            { "key": "fox:tail", "mod": "fox", "name": "Tail", "description": null, "unlock": null, "enabled": true }]), "{v}");
        assert_eq!(v["regions"], json!([{ "key": "fox:human-ears", "mod": "fox", "name": "Ears", "of": "Head", "enabled": true }]), "{v}");
        let placed = v["placed"].as_array().unwrap();
        let by = |k: &str| placed.iter().find(|p| p["key"] == format!("fox:{k}")).unwrap_or_else(|| panic!("{k}: {v}"));
        assert_eq!(placed.len(), 4, "{v}");
        assert_eq!(by("fox-plain")["model"], json!({ "gltf": "modded/looks/fox/models/plain.glb", "morphs": [], "attach": null }), "{v}");
        let tail = by("fox-tail");
        assert_eq!((tail["place"].as_str(), tail["displayName"].as_str(), tail["gradient"].as_str()), (Some("fox:tail"), Some("Fox Tail"), Some("hair")));
        assert_eq!(tail["hiddenWith"], json!(["Waist"]));
        assert_eq!(tail["model"], json!({ "gltf": "modded/looks/fox/models/tail.glb", "morphs": [], "attach": "tail_2", "bones": true,
            "rig": "modded/looks/fox/models/tail-set.glb" }), "{v}");
        assert!(root.join("out/modded/looks/fox/models/tail-set.glb").is_file());
        for gone in ["kind", "slot", "base", "colors", "unlock"] {
            assert!(tail.get(gone).is_none(), "{gone}: {tail}");
        }
        let ears = by("fox-ears");
        assert_eq!((ears["regions"].clone(), ears["hiddenFor"].clone()), (json!(["fox:human-ears"]), json!(["Hood"])));
        assert_eq!(ears["model"], json!({ "gltf": "modded/looks/fox/models/ears.glb", "morphs": [], "attach": null }));
        // another mod's place; the cooked file alone says the model has bones of its own
        assert_eq!(by("fox-wing")["place"], "other:back");
        assert_eq!(by("fox-wing")["model"]["bones"], json!(true), "{v}");
        // a mod that only makes places has looks Kiln has not read yet
        let only = root.join("mods/stands");
        put(&only.join("blocks/a.json"), br#"{ "bodyPlaces": { "back": { "name": "Back" } } }"#);
        let v = build(&[ModSource { id: "stands".into(), dir: only, origin: "profile".into() }], Some(&game), &root.join("out2/modded"));
        assert_eq!(v["mods"][0]["pending"], json!(true), "{v}");
        let _ = std::fs::remove_dir_all(&root);
    }

    /// The bone set a rigid model sits on is found as the cook finds it: by its full name too, from a "boneSet" step of the
    /// recipe (a set in code) before a block of that name, from the last block of a name, and from the cooked file alone.
    #[test]
    fn a_rigid_models_bone_set_is_the_cooks() {
        let root = tmp("rigs");
        let (game, dir, id) = (root.join("game"), root.join("mods/fox"), "fox");
        for m in ["full", "code", "step", "twice", "set-a", "set-b", "set-c", "set-d"] {
            put(&dir.join(format!("models/{m}.glb")), &glb(&json!({ "asset": { "version": "2.0" } })));
        }
        put(&dir.join("blocks/a.json"), br#"{ "boneSets": { "a": { "model": "models/set-a.glb" }, "b": { "model": "models/set-a.glb" },
            "d": { "model": "models/set-a.glb" } },
            "bodyParts": { "full": { "place": "p", "look": { "model": "models/full.glb", "bones": "fox:a", "attach": "x" } },
                "twice": { "place": "p", "look": { "model": "models/twice.glb", "bones": "d", "attach": "x" } } } }"#);
        put(&dir.join("blocks/b.json"), br#"{ "boneSets": { "d": { "model": "models/set-d.glb" } } }"#);
        put(&dir.join("assets/cook.json"), br#"{ "format": 1, "tool": "modelcook", "steps": [
            { "op": "boneSet", "name": "b", "model": "models/set-b.glb" }, { "op": "boneSet", "name": "c", "model": "models/set-c.glb" },
            { "op": "model", "gltf": "../models/step.glb", "name": "models/step", "material": "m", "bones": "b", "attach": "x" }] }"#);
        let g = |m: &str| derive_guid(id, "model", &format!("models/{m}"));
        // a look in code: no file but the cooked one names its set
        put(&dir.join("assets/cooked/models_code.model.json"), serde_json::to_vec(&json!({ "format": 1, "guid": g("code"), "name": "models/code",
            "attach": "x", "boneSet": { "name": "fox:c", "number": 7 } })).unwrap().as_slice());
        let blocks: Map<String, Value> = ["full", "code", "step", "twice"].iter().enumerate().map(|(i, m)| (m.to_string(), json!({
            "items": [{ "guid": format!("{}1111111-2222-3333-4444-555555555555", i + 4), "name": m }],
            "worn": { "model": g(m) }, "placedPart": { "place": "fox:p" } }))).collect();
        put(&report_path(&game, id), serde_json::to_vec(&json!({ "format": 1, "mod": id, "blocks": blocks })).unwrap().as_slice());
        let v = build(&[ModSource { id: id.into(), dir, origin: "profile".into() }], Some(&game), &root.join("out/modded"));
        for (m, set) in [("full", "set-a"), ("code", "set-c"), ("step", "set-b"), ("twice", "set-d")] {
            let p = v["placed"].as_array().unwrap().iter().find(|p| p["key"] == format!("fox:{m}")).unwrap_or_else(|| panic!("{m}: {v}"));
            assert_eq!((p["model"]["bones"].clone(), p["model"]["rig"].clone()), (json!(true), json!(format!("modded/looks/fox/models/{set}.glb"))), "{m}: {p}");
        }
        let _ = std::fs::remove_dir_all(&root);
    }

    /// A folder link inside the mod that leads out of it: a .gltf naming a file through it is refused and nothing outside
    /// is copied (`read` resolves every link and junction on the way). A mod whose own folder is a link still works.
    fn escape_through(tag: &str, link: impl Fn(&Path, &Path) -> bool) {
        let root = tmp(tag);
        put(&root.join("outside/secret.bin"), b"secret");
        let dir = root.join("mods/linky");
        std::fs::create_dir_all(&dir).unwrap();
        if !link(&root.join("outside"), &dir.join("link")) {
            eprintln!("{tag}: this system made no link; skipped");
            return;
        }
        let v = one_gltf(&root, "linky", &dir, &json!({ "asset": { "version": "2.0" }, "buffers": [{ "uri": "../link/secret.bin" }] }));
        assert_eq!(v["items"][0]["model"], Value::Null, "{v}");
        assert!(!root.join("out/modded/looks/linky/link").exists());
        assert!(v["problems"].as_array().unwrap().iter().any(|p| p.as_str().unwrap().contains("link/secret.bin: not a file in the mod's folder")), "{v}");
        // the mod's folder itself through a link: its own files are inside the folder it leads to
        put(&root.join("real/models/hair.bin"), b"bin");
        if link(&root.join("real"), &root.join("mods/linked")) {
            let v = one_gltf(&root, "linked", &root.join("mods/linked"), &json!({ "asset": { "version": "2.0" }, "buffers": [{ "uri": "hair.bin" }] }));
            assert_eq!(v["items"][0]["model"]["gltf"], "modded/looks/linked/models/hair.gltf", "{v}");
            assert_eq!(std::fs::read(root.join("out/modded/looks/linked/models/hair.bin")).unwrap(), b"bin");
        }
        let _ = std::fs::remove_dir_all(&root);
    }

    #[cfg(unix)]
    #[test]
    fn a_symlink_out_of_the_mod_is_refused() {
        escape_through("symlink", |target, link| std::os::unix::fs::symlink(target, link).is_ok());
    }

    #[cfg(windows)]
    #[test]
    fn a_junction_out_of_the_mod_is_refused() {
        // a junction needs no rights (a symlink does): mklink /J, as a mod's archive or a player could leave one
        // cmd reads a forward slash as a switch: backslashes only
        let win = |p: &Path| p.to_string_lossy().replace('/', "\\");
        escape_through("junction", |target, link| {
            let r = std::process::Command::new("cmd").args(["/C", "mklink", "/J"]).arg(win(link)).arg(win(target)).output();
            if let Ok(o) = &r {
                if !o.status.success() {
                    eprintln!("mklink: {} {} {}", o.status, String::from_utf8_lossy(&o.stdout), String::from_utf8_lossy(&o.stderr));
                }
            }
            r.is_ok_and(|o| o.status.success())
        });
    }

    #[test]
    fn a_glb_names_its_files_too() {
        let root = tmp("glbdeps");
        let dir = root.join("mods/glbs");
        put(&dir.join("models/tex/skin.png"), b"png");
        let mut ids = Vec::new();
        let mut blocks = Map::new();
        // one .glb per uri: a relative one is copied beside it; every other form is refused, the model not copied
        let uris = ["tex/skin.png", "http://example.com/x.png", "//example.com/x.png", "\\\\example.com\\x.png", " //example.com/x.png",
            "/\t/example.com/x.png", "file:///etc/passwd", "C:/x.png", "../../outside.png", "%2e%2e/%2e%2e/outside.png"];
        for (i, uri) in uris.iter().enumerate() {
            put(&dir.join(format!("models/m{i}.glb")), &glb(&json!({ "asset": { "version": "2.0" }, "images": [{ "uri": uri }] })));
            let guid = format!("{:08x}-2222-3333-4444-555555555555", 0x5000_0000u32 + i as u32);
            blocks.insert(format!("m{i}"), json!({ "items": [{ "guid": guid, "name": format!("Kiln_M{i}") }], "bodyLook": "hair",
                "worn": { "model": derive_guid("glbs", "model", &format!("models/m{i}")) } }));
            ids.push(i);
        }
        put(&root.join("mods/outside.png"), b"secret");
        let game = root.join("game");
        put(&report_path(&game, "glbs"), serde_json::to_vec(&json!({ "format": 1, "blocks": blocks })).unwrap().as_slice());
        let out = root.join("out/modded");
        let v = build(&[ModSource { id: "glbs".into(), dir: dir.clone(), origin: "profile".into() }], Some(&game), &out);
        let model = |i: usize| v["items"].as_array().unwrap().iter().find(|x| x["key"] == format!("glbs:m{i}")).unwrap()["model"].clone();
        assert_eq!(model(0)["gltf"], "modded/looks/glbs/models/m0.glb", "{v}");
        assert_eq!(std::fs::read(out.join("looks/glbs/models/tex/skin.png")).unwrap(), b"png");
        for i in ids.into_iter().skip(1) {
            assert_eq!(model(i), Value::Null, "{} {v}", uris[i]);
            assert!(!out.join(format!("looks/glbs/models/m{i}.glb")).exists());
        }
        assert!(!root.join("out/outside.png").exists() && !out.join("looks/outside.png").exists() && !out.join("looks/glbs/outside.png").exists());
        assert_eq!(v["problems"].as_array().unwrap().iter().filter(|p| p.as_str().unwrap().contains("is outside the mod's folder")).count(), uris.len() - 1, "{v}");
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn copies_are_bounded() {
        let root = tmp("bounds");
        // the same buffer named three ways: read and copied once, the model kept
        let dir = root.join("mods/dupes");
        put(&dir.join("models/a.bin"), b"bin");
        let v = one_gltf(&root, "dupes", &dir, &json!({ "asset": { "version": "2.0" },
            "buffers": [{ "uri": "a.bin" }, { "uri": "./a.bin" }, { "uri": "../models/a.bin" }], "images": [{ "uri": "a%2Ebin" }] }));
        assert_eq!(v["items"][0]["model"]["gltf"], "modded/looks/dupes/models/hair.gltf", "{v}");
        assert_eq!(std::fs::read(root.join("out/modded/looks/dupes/models/a.bin")).unwrap(), b"bin");
        // more files than a model may name: refused before any is read
        let many: Vec<Value> = (0..=MAX_DEPS).map(|i| json!({ "uri": format!("t{i}.png") })).collect();
        let dir = root.join("mods/many");
        let v = one_gltf(&root, "many", &dir, &json!({ "asset": { "version": "2.0" }, "images": many }));
        assert_eq!(v["items"][0]["model"], Value::Null, "{v}");
        assert!(v["problems"][0].as_str().unwrap().contains(&format!("names more than {MAX_DEPS} files")), "{v}");
        // a capped read stops at the cap, a folder is not a file
        put(&root.join("big.bin"), &[7u8; 10]);
        assert_eq!(read_capped(&root.join("big.bin"), 10).unwrap().len(), 10);
        assert!(read_capped(&root.join("big.bin"), 9).unwrap_err().contains("larger than"));
        assert!(read_capped(&root, 9).is_err());
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn mod_ids_are_plain_file_names() {
        assert!(safe_id("character-looks") && safe_id("Kiln.Auto Loot") && safe_id("..x"));
        for bad in ["", ".", "..", "../x", "a/b", "a\\b", "C:x", "a\0b", "a*b", "a?b", "a|b"] {
            assert!(!safe_id(bad), "{bad:?}");
        }
        assert_eq!(look_dir("character-looks"), "character-looks");
        assert_eq!(look_dir("Kiln.Looks_2"), "Kiln.Looks_2");
        let hashed = |id: &str, stem: &str| {
            let d = look_dir(id);
            assert!(d.starts_with(stem) && d.len() == stem.len() + 8 + usize::from(!stem.is_empty()), "{id:?} -> {d}");
            assert!(d[d.len() - 8..].bytes().all(|b| b.is_ascii_hexdigit()), "{d}");
            d
        };
        // made plain, so a hash keeps it apart from the id it now looks like
        assert_ne!(hashed("a b", "a_b"), look_dir("a_b"));
        // Windows device names, with or without an extension, any case; hidden; trailing dots
        hashed("con", "con");
        hashed("NUL", "NUL");
        hashed("CON.txt", "CON_txt");
        hashed("com1", "com1");
        hashed("lpt9.looks", "lpt9_looks");
        hashed(".hidden", "hidden");
        hashed("..x", "x");
        hashed("looks.", "looks_");
        hashed("\u{e9}t\u{e9}", "_t_");
        assert_eq!(look_dir("comet"), "comet");

        let root = tmp("ids");
        let game = root.join("game");
        let report = |id: &str| json!({ "format": 1, "blocks": { "hair": { "items": [{ "guid": "41111111-2222-3333-4444-555555555555",
            "name": "Kiln_Hair" }], "bodyLook": "hair", "worn": { "model": derive_guid(id, "model", "models/hair") } } } });
        let glb_bytes = glb(&json!({ "asset": { "version": "2.0" } }));
        let mut mods = Vec::new();
        // a device name only off Windows: there the game could not write `con.json` (and this test could not either)
        let device = if cfg!(windows) { None } else { Some(("con", "device")) };
        for (id, dir) in [Some(("../escape", "escape")), device, Some(("a b", "ab")), Some(("A B", "ab2")), Some((" spaced ", "spaced"))].into_iter().flatten() {
            put(&root.join("mods").join(dir).join("models/hair.glb"), &glb_bytes);
            mods.push(ModSource { id: id.into(), dir: root.join("mods").join(dir), origin: "profile".into() });
        }
        // a report where "../escape" would point: never read
        put(&game.join("kiln/data/escape.json"), serde_json::to_vec(&report("../escape")).unwrap().as_slice());
        let ids: Vec<&str> = ["con", "a b", "spaced"].into_iter().filter(|id| device.is_some() || *id != "con").collect();
        for id in &ids {
            put(&report_path(&game, id), serde_json::to_vec(&report(id)).unwrap().as_slice());
        }
        let out = root.join("out/modded");
        let v = build(&mods, Some(&game), &out);
        let items = v["items"].as_array().unwrap();
        assert_eq!(items.iter().map(|i| i["mod"].as_str().unwrap()).collect::<Vec<_>>(), ids, "{v}");
        for i in items {
            let id = i["mod"].as_str().unwrap();
            let url = format!("modded/looks/{}/models/hair.glb", url_path(&look_dir(id)));
            assert_eq!(i["model"]["gltf"], json!(url), "{v}");
            assert!(out.join(DIR).join(look_dir(id)).join("models/hair.glb").is_file());
        }
        assert!(!out.join("escape").exists() && !root.join("out/escape").exists());
        assert!(v["problems"].as_array().unwrap().iter().any(|p| p.as_str().unwrap().contains("\"../escape\": the mod's id is not a plain file name")), "{v}");
        let mut expected: Vec<&str> = ["con", "a b", "A B", "spaced"].into_iter().filter(|id| device.is_some() || *id != "con").collect();
        assert_eq!(fingerprint_lines(&mods, Some(&game), None), expected.drain(..).map(|id| report_path(&game, id)).collect::<Vec<_>>());
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn derive_matches_kiln_blocks() {
        // tools/modelcook/tests/test_worn.py: uuid5(BlockIds namespace, "cosmetic-sample:model:models/frost-hood")
        assert_eq!(derive_guid("cosmetic-sample", "model", "models/frost-hood"), "c965271f-57f6-5e8e-b8aa-cf274ec1426e");
        assert_eq!(model_name("models\\frost-hood.glb"), "models/frost-hood");
        assert_eq!(model_name("models.v2/hood"), "models.v2/hood");
        assert_eq!(model_name("hood.gltf"), "hood");
        assert_eq!(url_path("models/my hood#1.glb"), "models/my%20hood%231.glb");
        assert_eq!(inside("a/../b/./c.bin").as_deref(), Some("b/c.bin"));
        assert_eq!(inside("../x.bin"), None);
        assert_eq!(inside("/etc/passwd"), None);
        assert_eq!(inside("C:/x.bin"), None);
        assert_eq!(percent_decode("my%20hood.bin"), "my hood.bin");
        assert!(plain_uri("tex/a%20b.png") && plain_uri("../tex/a.png"));
        for bad in ["", "http://x/a.png", "//x/a.png", "/a.png", "\\\\x\\a.png", "tex\\a.png", " //x/a.png", "a.png ", "/\t/x/a.png", "a\nb.png",
            "file:a.png", "C:a.png", "blob:x"] {
            assert!(!plain_uri(bad), "{bad:?}");
        }
    }

    #[test]
    fn looks_from_the_block_report() {
        let root = tmp("report");
        let game = root.join("game");
        let dir = root.join("mods/character-looks");
        let id = "character-looks";
        // a .glb with morph targets, a .gltf with a buffer and an image, one escaping the mod's folder, a cooked sidecar
        let braids = glb(&json!({ "asset": { "version": "2.0" }, "meshes": [{ "extras": { "targetNames": ["Female", "Hat"] },
            "primitives": [{ "extras": { "targetNames": ["Hat", "Hood"] } }] }] }));
        put(&dir.join("models/braids.glb"), &braids);
        put(&dir.join("models/braids_hood.glb"), &glb(&json!({ "asset": { "version": "2.0" } })));
        put(&dir.join("models/claws.gltf"), serde_json::to_vec(&json!({ "asset": { "version": "2.0" },
            "buffers": [{ "uri": "claws%20data.bin" }, { "uri": "data:application/octet-stream;base64,AAAA" }],
            "images": [{ "uri": "../textures/claws.png" }] })).unwrap().as_slice());
        put(&dir.join("models/claws data.bin"), b"bin");
        put(&dir.join("textures/claws.png"), b"png");
        put(&dir.join("models/escape.gltf"), serde_json::to_vec(&json!({ "buffers": [{ "uri": "../../outside.bin" }] })).unwrap().as_slice());
        put(&root.join("mods/outside.bin"), b"secret");
        let claws_guid = "11111111-2222-5333-8444-555555555555";
        put(&dir.join("assets/cooked/models_claws.model.json"), serde_json::to_vec(&json!({ "format": 1, "guid": claws_guid,
            "name": "models/claws", "attach": "HandL" })).unwrap().as_slice());
        let g = |p: &str| derive_guid(id, "model", p);
        let hair_guid = "0f8d4b7e-61a3-4c0f-9b9a-7e3a52c1d0a4";
        let report = json!({ "format": 1, "mod": id, "blocks": {
            "braids": { "items": [{ "guid": hair_guid, "name": "Kiln_Braids" }], "bodyLook": "hair",
                "worn": { "model": g("models/braids"), "visualModels": [{ "mask": ["Hood"], "model": g("models/braids_hood") },
                    { "mask": ["Hat"], "model": g("models/braids_hat") }],
                    "hides": [], "fits": [] } },
            "long-beard": { "items": [{ "guid": "7d3e9b52-1c84-4f0a-a6d7-5e2b8c9f1a03", "name": "Kiln_LongBeard" }], "bodyLook": "beard",
                "worn": { "like": "VC_Beard_03", "model": "item:VC_Beard_03" } },
            "claws": { "items": [{ "guid": "010932d7-557d-4dd5-9960-e538ff6e1c9e", "name": "Kiln_Claws" }], "bodyPart": "Hands",
                "worn": { "model": claws_guid, "hides": [], "fits": [] } },
            "escape": { "items": [{ "guid": "11111111-2222-3333-4444-555555555555", "name": "Kiln_Escape" }], "bodyLook": "hair",
                "worn": { "model": g("models/escape") } },
            "gone": { "items": [{ "guid": "21111111-2222-3333-4444-555555555555", "name": "Kiln_Gone" }], "bodyLook": "hair",
                "worn": { "model": g("models/not-there") } },
            "frost": { "characterColor": { "id": "0x7f00c002", "kind": "Hair", "color": "#a0d8ff", "tips": "#ffffff", "base": "0x234d55c1" } },
            "tiefling": { "characterPreset": { "id": "0x7f00d001", "group": "x", "base": "0x8dda1c5c", "parts": { "Head": "VC_Head_Male_11" } } },
            "sword": { "items": [{ "guid": "31111111-2222-3333-4444-555555555555" }] } } });
        put(&report_path(&game, id), serde_json::to_vec(&report).unwrap().as_slice());
        let out = root.join("out/modded");
        let mods = [ModSource { id: id.into(), dir: dir.clone(), origin: "profile".into() }];
        let v = write(&mods, Some(&game), None, &out, &mut Trees::default(), &[]).unwrap();
        assert_eq!(serde_json::from_slice::<Value>(&std::fs::read(out.join(FILE)).unwrap()).unwrap(), v);
        let item = |k: &str| v["items"].as_array().unwrap().iter().find(|i| i["key"] == format!("{id}:{k}")).cloned().unwrap();
        let braids_v = item("braids");
        assert_eq!(braids_v["id"], json!(format!("{:08x}", item_id(hair_guid).unwrap())));
        assert_eq!(braids_v["id"], json!("68338301"));
        assert_eq!(braids_v["kind"], "hair");
        assert_eq!(braids_v["model"], json!({ "gltf": "modded/looks/character-looks/models/braids.glb", "morphs": ["Female", "Hat", "Hood"], "attach": null }));
        assert_eq!(braids_v["visualModels"][0]["mask"], json!(["Hood"]));
        assert_eq!(braids_v["visualModels"][0]["model"]["gltf"], "modded/looks/character-looks/models/braids_hood.glb");
        // a variant whose file is not there keeps its place with no model (the preview falls back for that fit)
        assert_eq!(braids_v["visualModels"][1], json!({ "mask": ["Hat"], "model": null }));
        assert_eq!(std::fs::read(out.join("looks/character-looks/models/braids.glb")).unwrap(), braids);
        // like a game item: its name, no own model file, hides and fits left out
        let beard = item("long-beard");
        assert_eq!((beard["like"].clone(), beard["model"].clone()), (json!("VC_Beard_03"), json!({ "item": "VC_Beard_03" })));
        assert!(beard.get("hides").is_none() && beard.get("fits").is_none());
        // a body part's .gltf: by the cooked sidecar's GUID, with its buffer and image; attach from the sidecar
        let claws = item("claws");
        assert_eq!((claws["kind"].clone(), claws["slot"].clone()), (json!("part"), json!("Hands")));
        assert_eq!(claws["model"], json!({ "gltf": "modded/looks/character-looks/models/claws.gltf", "morphs": [], "attach": "HandL" }));
        assert_eq!(std::fs::read(out.join("looks/character-looks/models/claws data.bin")).unwrap(), b"bin");
        assert_eq!(std::fs::read(out.join("looks/character-looks/textures/claws.png")).unwrap(), b"png");
        // outside the mod's folder: refused, nothing copied; no file for the GUID: null; both said
        assert_eq!(item("escape")["model"], Value::Null);
        assert_eq!(item("gone")["model"], Value::Null);
        assert!(!out.join("looks/character-looks/models/escape.gltf").exists());
        assert!(!out.join("outside.bin").exists() && !out.join("looks/outside.bin").exists());
        let problems = v["problems"].as_array().unwrap();
        assert!(problems.iter().any(|p| p.as_str().unwrap().contains("outside the mod's folder")), "{problems:?}");
        assert!(problems.iter().any(|p| p.as_str().unwrap().contains("Kiln_Gone") || p.as_str().unwrap().contains("gone.model")), "{problems:?}");
        // an item that is not a look is not here
        assert_eq!(v["items"].as_array().unwrap().len(), 5);
        assert_eq!(v["colors"], json!([{ "id": "0x7f00c002", "key": "character-looks:frost", "mod": id, "kind": "Hair", "color": "#a0d8ff",
            "tips": "#ffffff", "base": "0x234d55c1", "name": null, "unlock": null, "enabled": true }]));
        assert_eq!(v["presets"], json!([{ "id": "0x7f00d001", "key": "character-looks:tiefling", "mod": id, "base": "0x8dda1c5c",
            "parts": { "Head": "VC_Head_Male_11" }, "name": null, "group": "x", "look": null, "unlock": null, "preview": null, "enabled": true }]));
        assert_eq!(v["mods"], json!([{ "id": id, "name": id, "enabled": true, "report": true, "pending": false }]));
        // no game (or no report): no looks, no error
        assert_eq!(build(&mods, None, &root.join("out2"))["items"], json!([]));
        assert_eq!(fingerprint_lines(&mods, Some(&game), None), vec![report_path(&game, id), dir.join("assets/cooked/models_claws.model.json")]);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn the_pickers_get_names_pictures_bases_and_the_mods_not_read_yet() {
        let root = tmp("pickers");
        let game = root.join("game");
        let png = |tag: &[u8]| [b"\x89PNG\r\n\x1a\n".as_slice(), tag].concat();
        // a race pack: its blocks file names the colours and presets (the report does not), pictures beside it
        let races = root.join("mods/races");
        put(&races.join("kiln.mod.json"), br#"{ "id": "races", // a comment
            "name": "Race Pack", }"#);
        put(&races.join("blocks/races.json"), br##"{ "format": 1,
            "characterColors": { "ember": { "name": "Ember", "kind": "skin", "color": "#b8452c" }, "night": { "name": "Night", "kind": "hair",
                "color": "#1d1b26", "unlock": "mods" } },
            "hair": { "braid": { "name": "Elven Braid", "look": { "like": "VC_Hair_04_01_pixie" } } },
            "characterPresets": { "elf": { "name": "Elf", "group": "Race", "base": "Preset 06" } }, }"##);
        put(&races.join("pics/elf.png"), &png(b"elf"));
        put(&races.join("pics/braid.png"), &png(b"braid"));
        put(&races.join("pics/fake.png"), b"not a png");
        let elf_look = "0".repeat(76);
        put(&report_path(&game, "races"), serde_json::to_vec(&json!({ "format": 1, "mod": "races", "blocks": {
            "ember": { "characterColor": { "id": "0x7f00c001", "kind": "Skin", "color": "#b8452c", "tips": "#b8452c", "base": null, "unlock": "Always" } },
            "night": { "characterColor": { "id": "0x7f00c002", "kind": "Hair", "color": "#1d1b26", "tips": "#3c3a5a", "base": null, "unlock": "Mods only" } },
            "braid": { "items": [{ "guid": "41111111-2222-3333-4444-555555555555", "name": "Kiln_Braid", "displayName": "Elven Braid" }],
                "bodyLook": "hair", "worn": { "like": "VC_Hair_04_01_pixie", "model": "item:VC_Hair_04_01_pixie" },
                "lookLayer": { "colors": ["0x7f00c002"], "unlock": "Knowledge: braids", "preview": "pics/braid.png" } },
            "elf": { "characterPreset": { "id": "0x7f00d001", "group": "Race", "base": "0x8dda1c5c", "look": elf_look, "parts": {},
                "preview": "pics/elf.png", "unlock": "Always" } },
            "half": { "characterPreset": { "id": "0x7f00d002", "group": " ", "base": "0x8dda1c5c", "look": elf_look, "parts": {},
                "preview": "pics/fake.png", "unlock": "Always" } } } })).unwrap().as_slice());
        // enabled, never loaded: looks in a blocks file, looks in the DLL's code, none at all
        let json_mod = root.join("mods/json-looks");
        put(&json_mod.join("kiln.mod.json"), br#"{ "id": "json-looks", "name": "Json Looks" }"#);
        put(&json_mod.join("blocks/looks.json"), br#"{ "bodyParts": { "claws": { "name": "Claws" } } }"#);
        let dll_mod = root.join("mods/dll-looks");
        put(&dll_mod.join("kiln.mod.json"), br#"{ "id": "dll-looks" }"#);
        put(&dll_mod.join("DllLooks.dll"), b"MZ\0\0<Module>\0BodyPartBlock\0Kiln.Blocks\0");
        let plain = root.join("mods/plain");
        put(&plain.join("kiln.mod.json"), br#"{ "id": "plain" }"#);
        put(&plain.join("Plain.dll"), b"MZ\0\0<Module>\0MyBodyPartBlock\0ItemBlock\0");
        // in the library only: its looks are listed (a character may carry them), not enabled
        let lib = root.join("lib/old");
        put(&report_path(&game, "old"), serde_json::to_vec(&json!({ "format": 1, "blocks": {
            "gold": { "characterColor": { "id": "0x7f00c009", "kind": "Eyes", "color": "#f2b632", "tips": "#f2b632", "base": null } } } }))
            .unwrap().as_slice());
        let src = |id: &str, dir: &Path, origin: &str| ModSource { id: id.into(), dir: dir.to_path_buf(), origin: origin.into() };
        let mods = [src("races", &races, "game"), src("json-looks", &json_mod, "profile"), src("dll-looks", &dll_mod, "profile"),
            src("plain", &plain, "game"), src("old", &lib, "library")];
        let out = root.join("out/modded");
        let v = build(&mods, Some(&game), &out);
        assert_eq!(v["mods"], json!([
            { "id": "races", "name": "Race Pack", "enabled": true, "report": true, "pending": false },
            { "id": "json-looks", "name": "Json Looks", "enabled": true, "report": false, "pending": true },
            { "id": "dll-looks", "name": "dll-looks", "enabled": true, "report": false, "pending": true },
            { "id": "plain", "name": "plain", "enabled": true, "report": false, "pending": false },
            { "id": "old", "name": "old", "enabled": false, "report": true, "pending": false }]), "{v}");
        let color = |id: &str| v["colors"].as_array().unwrap().iter().find(|c| c["id"] == id).cloned().unwrap();
        assert_eq!((color("0x7f00c001")["name"].clone(), color("0x7f00c001")["unlock"].clone()), (json!("Ember"), Value::Null));
        assert_eq!((color("0x7f00c002")["name"].clone(), color("0x7f00c002")["unlock"].clone()), (json!("Night"), json!("Mods only")));
        assert_eq!((color("0x7f00c009")["name"].clone(), color("0x7f00c009")["enabled"].clone()), (Value::Null, json!(false)));
        let braid = v["items"][0].clone();
        assert_eq!(braid["displayName"], "Elven Braid");
        // the game's pixie cut (hairstyle 22, d26218b3) is what the bytes keep under it
        assert_eq!(braid["base"], "d26218b3");
        assert_eq!((braid["colors"].clone(), braid["unlock"].clone()), (json!(["0x7f00c002"]), json!("Knowledge: braids")));
        assert_eq!(braid["preview"], "modded/looks/races/pics/braid.png");
        assert_eq!(std::fs::read(out.join("looks/races/pics/braid.png")).unwrap(), png(b"braid"));
        let preset = |id: &str| v["presets"].as_array().unwrap().iter().find(|c| c["id"] == id).cloned().unwrap();
        let elf = preset("0x7f00d001");
        assert_eq!((elf["name"].clone(), elf["group"].clone(), elf["look"].clone()), (json!("Elf"), json!("Race"), json!(elf_look)));
        assert_eq!((elf["preview"].clone(), elf["unlock"].clone(), elf["enabled"].clone()), (json!("modded/looks/races/pics/elf.png"), Value::Null, json!(true)));
        // not a PNG: no picture, said; a blank group is none
        let half = preset("0x7f00d002");
        assert_eq!((half["preview"].clone(), half["group"].clone(), half["name"].clone()), (Value::Null, Value::Null, Value::Null));
        assert!(!out.join("looks/races/pics/fake.png").exists());
        assert!(v["problems"].as_array().unwrap().iter().any(|p| p.as_str().unwrap().contains("pics/fake.png: not a PNG picture")), "{v}");
        // the fingerprint follows each mod's report, blocks files, and the DLLs of an enabled mod without a report
        let lines = fingerprint_lines(&mods, Some(&game), None);
        for f in [report_path(&game, "races"), races.join("blocks/races.json"), json_mod.join("blocks/looks.json"), dll_mod.join("DllLooks.dll"),
            report_path(&game, "plain"), plain.join("Plain.dll"), report_path(&game, "old")] {
            assert!(lines.contains(&f), "{f:?} {lines:?}");
        }
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn body_part_materials_from_report_blocks_recipe_and_sidecar() {
        let root = tmp("materials");
        let game = root.join("game");
        let dir = root.join("mods/skin-parts");
        let id = "skin-parts";
        let skin_guid = "00000000-0000-0000-0000-00000000b0d1";
        let face_guid = "00000000-0000-0000-0000-00000000fac3";
        let blank = glb(&json!({ "asset": { "version": "2.0" } }));
        for name in ["brow", "brow_jaw3", "ears", "horns", "claws", "multi", "shared", "shared_hint", "bare", "based"] {
            put(&dir.join(format!("models/{name}.glb")), &blank);
        }
        // blocks/*.json gives `ears` its materials and gives `horns` one that assets/cook.json overrides;
        // `shared_hint` is a file two blocks use: the cook makes one model of it, with the data file's materials
        put(&dir.join("blocks/parts.json"), serde_json::to_vec(&json!({
            "format": 1,
            "bodyParts": {
                "ears": { "name": "Ears", "part": "eyeBrow", "look": { "model": "models/ears.glb", "materials": { "Skin": face_guid } } },
                "horns": { "name": "Horns", "part": "head", "look": { "model": "models/horns.glb", "materials": { "*": face_guid } } },
                "shared_hint": { "name": "Shared Hint", "part": "hands", "look": { "model": "models/shared_hint.glb", "materials": { "Skin": face_guid } } }
            }
        })).unwrap().as_slice());
        // cook.json overrides `horns`
        put(&dir.join("assets/cook.json"), serde_json::to_vec(&json!({
            "format": 1, "tool": "modelcook",
            "steps": [
                { "op": "worn", "model": "models/horns.glb", "materials": { "*": skin_guid } },
                { "op": "worn", "model": "models/bare.glb" },
                { "op": "model", "gltf": "../models/based.glb", "name": "models/based", "base": "body" }
            ]
        })).unwrap().as_slice());
        // sidecars: single unique material falls back to "*", multiple distinct materials do not guess
        let claws_guid = derive_guid(id, "model", "models/claws");
        let multi_guid = derive_guid(id, "model", "models/multi");
        put(&dir.join("assets/cooked/models_claws.model.json"), serde_json::to_vec(&json!({
            "format": 1, "guid": claws_guid, "name": "models/claws", "materials": [skin_guid, skin_guid]
        })).unwrap().as_slice());
        put(&dir.join("assets/cooked/models_multi.model.json"), serde_json::to_vec(&json!({
            "format": 1, "guid": multi_guid, "name": "models/multi", "materials": [skin_guid, face_guid]
        })).unwrap().as_slice());
        let based_guid = derive_guid(id, "model", "models/based");
        put(&dir.join("assets/cooked/models_based.model.json"), serde_json::to_vec(&json!({
            "format": 1, "guid": based_guid, "name": "models/based", "materials": [skin_guid]
        })).unwrap().as_slice());
        let g = |p: &str| derive_guid(id, "model", p);
        let report = json!({ "format": 1, "mod": id, "blocks": {
            "brow": { "items": [{ "guid": "10000001-0000-4000-8000-000000000001", "name": "Kiln_Brow" }], "bodyPart": "EyeBrow",
                "worn": { "model": g("models/brow"), "materials": { "*": skin_guid },
                    "visualModels": [{ "mask": ["Jaw03"], "model": g("models/brow_jaw3") }] } },
            "ears": { "items": [{ "guid": "10000002-0000-4000-8000-000000000002", "name": "Kiln_Ears" }], "bodyPart": "EyeBrow",
                "worn": { "model": g("models/ears") } },
            "horns": { "items": [{ "guid": "10000003-0000-4000-8000-000000000003", "name": "Kiln_Horns" }], "bodyPart": "Head",
                "worn": { "model": g("models/horns"), "materials": { "*": face_guid } } },
            "claws": { "items": [{ "guid": "10000004-0000-4000-8000-000000000004", "name": "Kiln_Claws" }], "bodyPart": "Hands",
                "worn": { "model": claws_guid } },
            "multi": { "items": [{ "guid": "10000005-0000-4000-8000-000000000005", "name": "Kiln_Multi" }], "bodyPart": "Hands",
                "worn": { "model": multi_guid } },
            "shared_a": { "items": [{ "guid": "10000006-0000-4000-8000-000000000006", "name": "Kiln_SharedA" }], "bodyPart": "Hands",
                "worn": { "model": g("models/shared"), "materials": { "*": skin_guid } } },
            "shared_b": { "items": [{ "guid": "10000007-0000-4000-8000-000000000007", "name": "Kiln_SharedB" }], "bodyPart": "Hands",
                "worn": { "model": g("models/shared") } },
            "shared_own": { "items": [{ "guid": "10000008-0000-4000-8000-000000000008", "name": "Kiln_SharedOwn" }], "bodyPart": "Hands",
                "worn": { "model": g("models/shared_hint"), "materials": { "*": skin_guid } } },
            "bare": { "items": [{ "guid": "10000009-0000-4000-8000-000000000009", "name": "Kiln_Bare" }], "bodyPart": "Hands",
                "worn": { "model": g("models/bare"), "materials": { "*": skin_guid } } },
            "based": { "items": [{ "guid": "1000000a-0000-4000-8000-00000000000a", "name": "Kiln_Based" }], "bodyPart": "Hands",
                "worn": { "model": based_guid, "materials": { "*": face_guid } } }
        } });
        put(&report_path(&game, id), serde_json::to_vec(&report).unwrap().as_slice());
        let out = root.join("out/modded");
        let mods = [ModSource { id: id.into(), dir: dir.clone(), origin: "profile".into() }];
        let v = build(&mods, Some(&game), &out);
        let item = |k: &str| v["items"].as_array().unwrap().iter().find(|i| i["key"] == format!("{id}:{k}")).cloned().unwrap();
        assert_eq!(item("brow")["model"]["materials"], json!({ "*": skin_guid }));
        assert_eq!(item("brow")["visualModels"][0]["model"]["materials"], json!({ "*": skin_guid }));
        assert_eq!(item("ears")["model"]["materials"], json!({ "Skin": face_guid }));
        assert_eq!(item("horns")["model"]["materials"], json!({ "*": skin_guid }));
        assert_eq!(item("claws")["model"]["materials"], json!({ "*": skin_guid }));
        assert!(item("multi")["model"].get("materials").is_none());
        // item-level worn.materials does not leak through the per-model cache onto another block using the same glTF
        assert_eq!(item("shared_a")["model"]["materials"], json!({ "*": skin_guid }));
        assert!(item("shared_b")["model"].get("materials").is_none());
        // what the cook takes them from counts, not what a look in code says: the data file that names the file first ...
        assert_eq!(item("shared_own")["model"]["materials"], json!({ "Skin": face_guid }));
        // ... a recipe step without materials (the cook makes them from the glTF's own) ...
        assert!(item("bare")["model"].get("materials").is_none());
        // ... and for a step that only names a base model, the cooked file
        assert_eq!(item("based")["model"]["materials"], json!({ "*": skin_guid }));
        let _ = std::fs::remove_dir_all(&root);
    }

    /// The same looks and keys as the cook's test (tools/modelcook/tests/test_two_looks.py, KEYS).
    #[test]
    fn a_looks_key_is_the_cooks() {
        let look = |m: &str| json!({ "model": "models/hat.gltf", "attach": "Head", "materials": { "*": m } });
        assert_eq!(look_key(&look("red"), true).as_deref(), Some("6ed0ede2"));
        assert_eq!(look_key(&look("blue"), true).as_deref(), Some("90f17e2b"));
        assert_eq!(look_key(&json!({ "model": "models/hat.gltf", "attach": null }), true).as_deref(), Some("92d3006d"));
        let all = json!({ "model": "models/hat.gltf", "attach": "Hips", "lods": ["models\\hat1.gltf", "models/hat2.gltf"], "pixelSizes": [0.01, 0.0000025, 3],
            "materials": { "b": "x", "a": "y", "*": "z", "\u{e9}": "w", "\u{1f600}": "v", "\u{ffee}": "u" } });
        assert_eq!(look_key(&all, true).as_deref(), Some("a1266550"));
        assert_ne!(look_key(&all, false).as_deref(), Some("a1266550"));
        assert_eq!(look_key(&json!({ "materials": [] }), true), None);
        assert_ne!(look_key(&json!({"pixelSizes": [0, 0.0000011]}), true), look_key(&json!({"pixelSizes": [0.0, 0.0000012]}), true));
    }

    /// Two looks of one file, each with a cooked model of its own or (an older cook) both with the file's.
    #[test]
    fn looks_of_one_file_have_their_own_materials() {
        let root = tmp("two-looks");
        let game = root.join("game");
        let id = "two-looks";
        let dir = root.join("mods").join(id);
        let (red, blue) = ("00000000-0000-0000-0000-00000000b0d1", "00000000-0000-0000-0000-00000000fac3");
        for name in ["hat", "cap", "rig"] {
            put(&dir.join(format!("models/{name}.glb")), &glb(&json!({ "asset": { "version": "2.0" } })));
        }
        let look = |file: &str, m: &str, attach: &str| json!({ "model": file, "attach": attach, "materials": { "*": m } });
        let coat = json!({ "model": "models/hat.glb", "attach": "Neck" });
        let dye = json!({ "model": "models/hat.glb", "materials": { "*": blue } });
        let blocks = format!(r#"{{ "format": 1, "cosmetics": {{
            "z": {{ "look": {} }}, // first even when a JSON map would sort it last
            "a": {{ "look": {} }}, "c": {{ "look": {coat} }}, "d": {{ "look": {dye} }},
        }} }}"#, look("models/hat.glb", red, "Head"), look("models/hat.glb", blue, "Hips"));
        put(&dir.join("blocks/hats.json"), format!("\u{feff}{blocks}").as_bytes());
        let step = |m: &str| json!({ "op": "worn", "model": "models/cap.glb", "attach": "Head", "materials": { "*": m } });
        let mut last = step(blue);
        last["bones"] = json!("cap");
        let rig = json!({ "op": "boneSet", "name": "cap", "model": "models/rig.glb" });
        put(&dir.join("assets/cook.json"), serde_json::to_vec(&json!({ "format": 1, "steps": [rig, step(red), last] })).unwrap().as_slice());
        let own = |file: &str, look: &Value| derive_guid(id, "model", &format!("{file}-look-{}", look_key(look, true).unwrap()));
        let plain = |file: &str| derive_guid(id, "model", file);
        let hat_b = own("models/hat", &look("", blue, "Hips"));
        let cap_a = own("models/cap", &look("", red, "Head"));
        let hat_c = own("models/hat", &coat);
        let hat_d = own("models/hat", &dye);
        for (stem, guid, name, m) in [("models_hat", plain("models/hat"), "models/hat", red), ("models_hat-look-1", hat_b.clone(), "models/hat", blue),
            ("models_cap", plain("models/cap"), "models/cap", blue), ("models_cap-look-1", cap_a.clone(), "models/cap", red)] {
            put(&dir.join(format!("assets/cooked/{stem}.model.json")), serde_json::to_vec(&json!({ "format": 1, "guid": guid, "name": name, "materials": [m] })).unwrap().as_slice());
        }
        let block = |n: u32, model: String| json!({ "items": [{ "guid": format!("1000000{n}-0000-4000-8000-000000000001"), "name": format!("Kiln_{n}") }], "bodyPart": "Head", "worn": { "model": model } });
        let report = json!({ "format": 1, "mod": id, "blocks": { "a": block(1, plain("models/hat")), "b": block(2, hat_b), "c": block(3, cap_a), "d": block(4, plain("models/cap")), "e": block(5, hat_c), "f": block(6, hat_d) } });
        put(&report_path(&game, id), serde_json::to_vec(&report).unwrap().as_slice());
        let v = build(&[ModSource { id: id.into(), dir: dir.clone(), origin: "profile".into() }], Some(&game), &root.join("out/modded"));
        let model = |k: &str| v["items"].as_array().unwrap().iter().find(|i| i["key"] == format!("{id}:{k}")).unwrap()["model"].clone();
        for (k, m, attach) in [("a", red, "Head"), ("b", blue, "Hips"), ("c", red, "Head"), ("d", blue, "Head"), ("e", red, "Neck"), ("f", blue, "Head")] {
            assert_eq!((&model(k)["materials"], &model(k)["attach"]), (&json!({ "*": m }), &json!(attach)), "{k}");
        }
        assert_eq!(model("a")["gltf"], model("b")["gltf"]);
        for k in ["c", "d"] {
            assert_eq!(model(k)["bones"], true, "{k}");
            assert_eq!(model(k)["rig"], "modded/looks/two-looks/models/rig.glb", "{k}");
        }
        assert!(v["problems"].as_array().is_none_or(Vec::is_empty), "{}", v["problems"]);
        let _ = std::fs::remove_dir_all(&root);
    }
}
