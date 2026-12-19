// SPDX-License-Identifier: MIT
//! Installed mods' character looks for the launcher's 3D preview (lane char3d-parts): `modded/looks.json` and the glTF
//! files it names under `modded/looks/<mod>/`, read by `launcher/src/editor/kiln/look-parts.js` (`readModLooks`).
//!
//! Made from what Kiln.Blocks reports for each mod, `<game>/kiln/data/blocks/<mod>.json` (each block's lowered JSON,
//! written when the game loads the mod): a hair or beard block (`bodyLook`), a body part (`bodyPart`), a character colour
//! (`characterColor`) and a character preset (`characterPreset`). A look's `worn.model` and `worn.visualModels[].model`
//! are either `item:<name>` (a game item's model) or the GUID Kiln derives from the mod's glTF path
//! (`BlockIds.Derive(mod, "model", path without the extension)`, CosmeticCompiler.WornModelGuid, tools/modelcook
//! cook/worn.py). The GUID is matched against the cooked models' sidecars (`assets/cooked/<stem>.model.json`: `guid`,
//! `name`, `attach`) and against the mod's own `.glb` / `.gltf` files; a match is copied (a `.gltf` with the buffers and
//! images it names, every file inside the mod's folder) and named by its url under the editor art (`modded/looks/...`).
//! The morph targets a glTF names (`meshes[].extras.targetNames`) go with it: the blend shapes the preview may raise.
//!
//! No report (the game has not loaded the mod yet, or there is no game): the mod has no looks here. A look (or one of its
//! `visualModels`) whose model is not found has `model: null`; the preview then draws the game's own look there
//! (look-parts.js falls back, never blank, and says so).
use super::modded::{item_id, ModSource};
use super::work::write_file;
use crate::Result;
use serde_json::{json, Map, Value};
use sha1::{Digest, Sha1};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::path::{Path, PathBuf};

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

/// Where Kiln.Blocks writes a mod's report in the game folder.
pub fn report_path(game: &Path, mod_id: &str) -> PathBuf {
    game.join("kiln/data/blocks").join(format!("{mod_id}.json"))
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

/// A file's bytes when it is a file of at most `max` bytes (read through `take`, so a file that grows meanwhile is
/// still cut off); `Err` says why not.
fn read_capped(path: &Path, max: u64) -> std::result::Result<Vec<u8>, String> {
    use std::io::Read;
    let f = std::fs::File::open(path).map_err(|e| e.to_string())?;
    if !f.metadata().map_err(|e| e.to_string())?.is_file() {
        return Err("not a file".into());
    }
    let mut b = Vec::new();
    f.take(max + 1).read_to_end(&mut b).map_err(|e| e.to_string())?;
    if b.len() as u64 > max {
        return Err(format!("larger than {} MB", (max >> 20).max(1)));
    }
    Ok(b)
}

/// A glTF `uri` a url parser can only resolve against the model's own url: no scheme or drive (`:`), not absolute or a
/// host (`/`, `//`), and none of what a parser drops or reads as a slash (spaces at the ends, tabs, newlines, `\`). The
/// renderer fetches the uri as the file writes it, so anything else could leave the mod's copied folder or the machine.
fn plain_uri(uri: &str) -> bool {
    !uri.is_empty() && uri.trim() == uri && !uri.starts_with('/') && !uri.chars().any(|c| c.is_control() || c == '\\' || c == ':')
}

/// A path relative to the mod's folder that stays inside it (no `..` out, not absolute), with forward slashes.
fn inside(rel: &str) -> Option<String> {
    let mut parts: Vec<&str> = Vec::new();
    let p = rel.replace('\\', "/");
    if p.starts_with('/') || p.contains(':') {
        return None;
    }
    for seg in p.split('/') {
        match seg {
            "" | "." => {}
            ".." => {
                parts.pop()?;
            }
            s => parts.push(s),
        }
    }
    (!parts.is_empty()).then(|| parts.join("/"))
}

/// The mod's `.glb` / `.gltf` files (relative, forward slashes), a bounded walk that skips hidden folders and links.
fn gltf_files(root: &Path) -> Vec<String> {
    let mut out = Vec::new();
    let mut stack = vec![(root.to_path_buf(), 0usize)];
    let mut seen = 0usize;
    while let Some((dir, depth)) = stack.pop() {
        let Ok(rd) = std::fs::read_dir(&dir) else { continue };
        for e in rd.flatten() {
            seen += 1;
            if seen > MAX_WALK {
                return out;
            }
            let name = e.file_name().to_string_lossy().into_owned();
            if name.starts_with('.') {
                continue;
            }
            let Ok(ft) = e.file_type() else { continue };
            let path = e.path();
            if ft.is_dir() {
                if depth + 1 < MAX_DEPTH {
                    stack.push((path, depth + 1));
                }
            } else if ft.is_file() {
                let lower = name.to_ascii_lowercase();
                if lower.ends_with(".glb") || lower.ends_with(".gltf") {
                    if let Ok(rel) = path.strip_prefix(root) {
                        out.push(rel.to_string_lossy().replace('\\', "/"));
                    }
                }
            }
        }
    }
    out.sort();
    out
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

/// One mod's models: its glTF files by derived GUID and the cooked sidecars', copied once each.
struct Models<'a> {
    mod_id: &'a str,
    dir: &'a Path,
    /// The mod's folder with every link and junction resolved: everything read must be under it.
    root: Option<PathBuf>,
    dest: PathBuf,
    url: String,
    /// GUID (lower case) -> (file relative to the mod, attach)
    by_guid: HashMap<String, (String, Option<String>)>,
    done: HashMap<String, Value>,
    copied: HashSet<String>,
    files: usize,
    /// What it has copied, in bytes (at most MAX_MOD_BYTES).
    bytes: u64,
}

impl<'a> Models<'a> {
    fn new(m: &'a ModSource, mod_id: &'a str, folder: &str, out: &Path) -> Self {
        let files = gltf_files(&m.dir);
        let mut by_guid: HashMap<String, (String, Option<String>)> = HashMap::new();
        let lower: HashMap<String, String> = files.iter().map(|f| (model_name(f).to_ascii_lowercase(), f.clone())).collect();
        // the cooked sidecars: the GUID the cook gave each model, its name as the block wrote it, where a rigid one sits
        for side in std::fs::read_dir(m.dir.join("assets/cooked")).into_iter().flatten().flatten() {
            let p = side.path();
            if !p.to_string_lossy().ends_with(".model.json") {
                continue;
            }
            let Some(v) = read_capped(&p, MAX_SIDECAR).ok().and_then(|b| serde_json::from_slice::<Value>(&b).ok()) else { continue };
            let (Some(guid), Some(name)) = (v.get("guid").and_then(Value::as_str), v.get("name").and_then(Value::as_str)) else { continue };
            let Some(file) = lower.get(&name.replace('\\', "/").to_ascii_lowercase()) else { continue };
            let attach = v.get("attach").and_then(Value::as_str).map(str::to_string);
            by_guid.insert(guid.to_ascii_lowercase(), (file.clone(), attach));
        }
        for f in &files {
            by_guid.entry(derive_guid(mod_id, "model", &model_name(f))).or_insert_with(|| (f.clone(), None));
        }
        Models {
            mod_id,
            dir: &m.dir,
            root: std::fs::canonicalize(&m.dir).ok(),
            dest: out.join(DIR).join(folder),
            url: format!("{}/{DIR}/{}", super::modded::DIR, url_path(folder)),
            by_guid,
            done: HashMap::new(),
            copied: HashSet::new(),
            files: 0,
            bytes: 0,
        }
    }

    /// A model entry as look-parts.js reads it: `{item}`, `{gltf, morphs, attach}`, or null (not found, not copied).
    fn entry(&mut self, v: Option<&Value>, what: &str, problems: &mut Vec<String>) -> Value {
        let Some(s) = v.and_then(Value::as_str) else { return Value::Null };
        if let Some(name) = s.strip_prefix("item:") {
            return json!({ "item": name });
        }
        let guid = s.trim().trim_matches(['{', '}']).to_ascii_lowercase();
        if let Some(e) = self.done.get(&guid) {
            return e.clone();
        }
        let e = match self.by_guid.get(&guid).cloned() {
            Some((file, attach)) => match self.copy(&file, problems) {
                Some((url, morphs)) => json!({ "gltf": url, "morphs": morphs, "attach": attach }),
                None => Value::Null,
            },
            None => {
                problems.push(format!("{}: {what}: no glTF file of the mod has the model {guid}", self.mod_id));
                Value::Null
            }
        };
        self.done.insert(guid, e.clone());
        e
    }

    /// The file at `rel` (already free of `..` and absolute forms, [`inside`]), read only when it really is inside the
    /// mod's folder: a symlink or a junction anywhere on its way that leads out of the folder refuses it.
    fn read(&self, rel: &str, problems: &mut Vec<String>) -> Option<Vec<u8>> {
        let real = std::fs::canonicalize(self.dir.join(rel)).ok().filter(|r| self.root.as_ref().is_some_and(|root| r.starts_with(root)));
        let Some(p) = real.filter(|r| r.is_file()) else {
            problems.push(format!("{}: {rel}: not a file in the mod's folder", self.mod_id));
            return None;
        };
        match read_capped(&p, MAX_FILE) {
            Ok(b) => Some(b),
            Err(e) => {
                problems.push(format!("{}: {rel}: {e}", self.mod_id));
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

/// The looks of the installed mods (the first of an id wins, any case; an id that is not a plain file name is skipped
/// with a problem), their models copied into `<out>/looks/<folder>/` ([`look_dir`]). Returns
/// `looks.json`'s content: `{format: 1, items, colors, presets, problems}` (look-parts.js readModLooks).
pub fn build(mods: &[ModSource], game: Option<&Path>, out: &Path) -> Value {
    let mut items = Vec::new();
    let mut colors = Vec::new();
    let mut presets = Vec::new();
    let mut problems: Vec<String> = Vec::new();
    let mut seen = HashSet::new();
    let mut folders = HashSet::new();
    for m in mods {
        // the first of an id wins, any case (as the launcher's mod list: unique_mod_ids)
        let mid = m.id.trim();
        if mid.is_empty() || !seen.insert(mid.to_lowercase()) {
            continue;
        }
        let Some(game) = game else { break };
        if !safe_id(mid) {
            problems.push(format!("{mid:?}: the mod's id is not a plain file name; its looks are skipped"));
            continue;
        }
        let folder = look_dir(mid);
        if !folders.insert(folder.to_lowercase()) {
            problems.push(format!("{mid}: another mod's looks have the folder {folder}; its looks are skipped"));
            continue;
        }
        let report = report_path(game, mid);
        let text = match read_capped(&report, MAX_REPORT) {
            Ok(t) => t,
            Err(e) if report.exists() => {
                problems.push(format!("{}: {e}", report.display()));
                continue;
            }
            Err(_) => continue,
        };
        let doc: Value = match serde_json::from_slice(&text) {
            Ok(v) => v,
            Err(e) => {
                problems.push(format!("{}: {e}", report.display()));
                continue;
            }
        };
        let Some(blocks) = doc.get("blocks").and_then(Value::as_object) else { continue };
        let blocks: BTreeMap<&String, &Value> = blocks.iter().collect();
        let mut models: Option<Models> = None;
        for (name, b) in blocks {
            let key = format!("{mid}:{name}");
            let look = match (b.get("bodyLook").and_then(Value::as_str), b.get("bodyPart").and_then(Value::as_str)) {
                (Some(k @ ("hair" | "beard")), _) => Some(k),
                (_, Some(_)) => Some("part"),
                _ => None,
            };
            if let Some(kind) = look {
                let item = b.pointer("/items/0");
                let Some(id) = item.and_then(|i| i.get("guid")).and_then(Value::as_str).and_then(item_id) else {
                    problems.push(format!("{key}: no item GUID"));
                    continue;
                };
                let worn = b.get("worn").cloned().unwrap_or(Value::Null);
                let ms = models.get_or_insert_with(|| Models::new(m, mid, &folder, out));
                let model = ms.entry(worn.get("model"), &format!("{name}.model"), &mut problems);
                let mut variants = Vec::new();
                for (i, v) in worn.get("visualModels").and_then(Value::as_array).into_iter().flatten().enumerate() {
                    // one whose file is not found stays, with no model: the preview falls back for that fit rather than
                    // drawing the plain file where the game would draw the variant
                    let e = ms.entry(v.get("model"), &format!("{name}.visualModels[{i}]"), &mut problems);
                    variants.push(json!({ "mask": names(v.get("mask")).unwrap_or(json!([])), "model": e }));
                }
                let mut o = Map::new();
                o.insert("id".into(), json!(format!("{id:08x}")));
                o.insert("key".into(), json!(key));
                o.insert("mod".into(), json!(mid));
                o.insert("kind".into(), json!(kind));
                o.insert("slot".into(), b.get("bodyPart").cloned().unwrap_or(Value::Null));
                o.insert("name".into(), item.and_then(|i| i.get("name")).cloned().unwrap_or(Value::Null));
                o.insert("like".into(), worn.get("like").filter(|v| v.is_string()).cloned().unwrap_or(Value::Null));
                o.insert("model".into(), model);
                o.insert("visualModels".into(), Value::Array(variants));
                // left out when the block leaves them out: a look `Like` an item takes that item's
                if let Some(h) = names(worn.get("hides")) {
                    o.insert("hides".into(), h);
                }
                if let Some(f) = names(worn.get("fits")) {
                    o.insert("fits".into(), f);
                }
                items.push(Value::Object(o));
            }
            if let Some(c) = b.get("characterColor").filter(|c| c.is_object()) {
                colors.push(json!({ "id": c.get("id"), "key": key, "mod": mid, "kind": c.get("kind"), "color": c.get("color"),
                    "tips": c.get("tips"), "base": c.get("base") }));
            }
            if let Some(p) = b.get("characterPreset").filter(|p| p.is_object()) {
                presets.push(json!({ "id": p.get("id"), "key": key, "mod": mid, "base": p.get("base"), "parts": p.get("parts") }));
            }
        }
    }
    problems.truncate(50);
    json!({ "format": 1, "items": items, "colors": colors, "presets": presets, "problems": problems })
}

/// Writes `<out>/looks.json` (and the models under `<out>/looks/`): `out` is the new `modded/` folder being made.
pub fn write(mods: &[ModSource], game: Option<&Path>, out: &Path) -> Result<Value> {
    let v = build(mods, game, out);
    crate::util::write_json_atomic(&out.join(FILE), &v)?;
    Ok(v)
}

/// What `modded/` depends on for the looks: each mod's block report (rewritten when the game loads the mods).
pub fn fingerprint_lines(mods: &[ModSource], game: Option<&Path>) -> Vec<PathBuf> {
    game.map(|g| mods.iter().map(|m| m.id.trim()).filter(|id| safe_id(id)).map(|id| report_path(g, id)).collect()).unwrap_or_default()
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
        assert_eq!(fingerprint_lines(&mods, Some(&game)), expected.drain(..).map(|id| report_path(&game, id)).collect::<Vec<_>>());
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
        let v = write(&mods, Some(&game), &out).unwrap();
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
            "tips": "#ffffff", "base": "0x234d55c1" }]));
        assert_eq!(v["presets"], json!([{ "id": "0x7f00d001", "key": "character-looks:tiefling", "mod": id, "base": "0x8dda1c5c",
            "parts": { "Head": "VC_Head_Male_11" } }]));
        // no game (or no report): no looks, no error
        assert_eq!(build(&mods, None, &root.join("out2"))["items"], json!([]));
        assert_eq!(fingerprint_lines(&mods, Some(&game)), vec![report_path(&game, id)]);
        let _ = std::fs::remove_dir_all(&root);
    }
}
