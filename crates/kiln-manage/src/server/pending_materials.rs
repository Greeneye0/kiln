//! (1.0.0) New building or terrain materials defined while a local dedicated server runs that wait for the next start
//! (`ServerStatus.pending_materials`).
//!
//! Why two files plus `mods.json` are needed (`native/services/worldtables/worldtables.cpp`):
//! - `kiln.worldtables` writes `<data>/worldtables/status.json` once at `on_resources_ready` (before C# mods run
//!   `OnLoad` and call `define_json`) with `state` (`"merged"`, `"untouched"` or `"off"`), every material placed into
//!   this run's tables under `materials` (`mod`, `block`, `state`), and every refused material under `refused`. When the
//!   service is disabled in config or hooks are off, `status.json` is not written at all in that start.
//! - A material defined from C# is written to `<data>/worldtables/pending/<mod>/<block>.json` (`buildingMaterials` or
//!   `terrainMaterials`). **A file there alone proves nothing**: a material already in this run's tables keeps its file
//!   there for the next start, and tweaks (`materialTweaks`), shapes, crafting props and pools (`@pool-<guid>.json`) do
//!   not block joins.
//! - A material therefore waits only while the server is `Running`, `status.json` and `kiln/state/mods.json` are fresh
//!   for this start, `status.json` is active (`"merged"` or `"untouched"`), its mod is loaded in `mods.json`, and
//!   `(mod, block)` is neither in `status.json`'s `materials` nor in its `refused` (nor a boot error unchanged since
//!   `status.json`). When anything is missing, stale, damaged, or outside bounds, this says nothing rather than
//!   something wrong.

use super::ServerState;
use crate::state::{BootJson, ManagedState, ModsJson};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

/// File-time slack against the server process's start time (matching `launch::written_after_start`).
const SLACK: Duration = Duration::from_secs(2);
/// Upper bounds on the files read from a server folder (files may be damaged or come from outside Kiln).
const MAX_STATUS_BYTES: u64 = 8 * 1024 * 1024;
const MAX_MODS_BYTES: u64 = 8 * 1024 * 1024;
const MAX_PENDING_FILE_BYTES: u64 = 256 * 1024;
const MAX_PENDING_TOTAL_BYTES: u64 = 8 * 1024 * 1024;
const MAX_MOD_DIRS: usize = 512;
const MAX_PENDING_FILES: usize = 1024;
const MAX_BLOCKS_PER_FILE: usize = 256;

/// New building or terrain materials waiting for the next server start (`ServerStatus.pending_materials`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PendingMaterials {
    /// Total number of new building and terrain materials waiting across all loaded mods.
    pub count: u32,
    /// Loaded mods that have waiting materials, sorted by display name (else id), then id.
    pub mods: Vec<PendingMaterialMod>,
}

/// One loaded mod's waiting new materials.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PendingMaterialMod {
    pub id: String,
    /// Display name from `kiln/state/mods.json` when present and non-empty.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    pub count: u32,
}

#[derive(Deserialize)]
struct WtStatus {
    state: String,
    #[serde(default)]
    materials: Vec<WtMaterial>,
    #[serde(default)]
    refused: Vec<Value>,
    #[serde(default)]
    errors: Vec<Value>,
}

#[derive(Deserialize)]
struct WtMaterial {
    #[serde(rename = "mod")]
    mod_id: String,
    block: String,
}

/// Reads waiting new building/terrain materials for a running local server; `None` when none wait or when the files
/// cannot prove that any do.
pub fn read(
    server_dir: &Path,
    prefix: Option<&Path>,
    state: ServerState,
    pid: Option<u32>,
    started: Option<SystemTime>,
    boot: Option<&BootJson>,
) -> Option<PendingMaterials> {
    if state != ServerState::Running {
        return None;
    }
    let started = started?;
    let data_root = resolve_data_root(server_dir, prefix, boot);
    let trust_root = if data_root.starts_with(server_dir) { server_dir } else { data_root.as_path() };
    let wt_dir = data_root.join("worldtables");
    let pending_dir = wt_dir.join("pending");

    // Fast path: most servers have no pending folder at all.
    if crate::engine_mods::refuse_symlink_path(trust_root, &pending_dir).is_err() {
        return None;
    }
    let pending_meta = std::fs::symlink_metadata(&pending_dir).ok()?;
    if crate::util::is_link_path(&pending_dir, &pending_meta) || !pending_meta.is_dir() {
        return None;
    }

    // 1. status.json: must be fresh for this start, valid, and active ("merged" or "untouched").
    let (status_bytes, status_mtime) = read_safe_file(trust_root, &wt_dir.join("status.json"), MAX_STATUS_BYTES)?;
    if !is_fresh(status_mtime, started) {
        return None;
    }
    let status: WtStatus = serde_json::from_slice(strip_bom(&status_bytes)).ok()?;
    if !matches!(status.state.as_str(), "merged" | "untouched") {
        return None;
    }

    let placed: HashSet<(String, String)> = status.materials.into_iter().map(|m| (m.mod_id, m.block)).collect();
    let refused = collect_refused(&status.refused);
    let (boot_errors, errored_files) = collect_errors(&status.errors);

    // 2. kiln/state/mods.json: must be fresh for this start, and gives the loaded mods + display names.
    let (mods_bytes, mods_mtime) = read_safe_file(server_dir, &server_dir.join(crate::paths::game::MODS_JSON), MAX_MODS_BYTES)?;
    if !is_fresh(mods_mtime, started) {
        return None;
    }
    let mods_json: ModsJson = serde_json::from_slice(strip_bom(&mods_bytes)).ok()?;
    if mods_json.format != 1 {
        return None;
    }
    if cfg!(windows) && pid.is_some_and(|p| mods_json.pid != p) {
        return None;
    }
    if let (Some(b_id), Some(m_id)) = (boot.and_then(|b| b.boot_id.as_deref()), mods_json.boot_id.as_deref())
        && b_id != m_id
    {
        return None;
    }
    let loaded_mods: HashMap<String, Option<String>> = mods_json
        .mods
        .into_iter()
        .filter(|m| m.state == ManagedState::Loaded)
        .map(|m| {
            let name = m.name.as_deref().map(str::trim).filter(|s| !s.is_empty()).map(str::to_string);
            (m.id, name)
        })
        .collect();
    if loaded_mods.is_empty() {
        return None;
    }

    // 3. pending/<mod>/<block>.json for loaded mods only.
    let mut waiting: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
    let mut files_seen = 0usize;
    let mut total_bytes = 0u64;

    let Ok(mod_entries) = std::fs::read_dir(&pending_dir) else { return None };
    for mod_entry in mod_entries.take(MAX_MOD_DIRS).flatten() {
        let mod_path = mod_entry.path();
        let Ok(mod_meta) = std::fs::symlink_metadata(&mod_path) else { continue };
        if crate::util::is_link_path(&mod_path, &mod_meta) || !mod_meta.is_dir() {
            continue;
        }
        let Some(mod_id) = mod_entry.file_name().to_str().map(str::to_string) else { continue };
        if !loaded_mods.contains_key(&mod_id) {
            continue;
        }
        let Ok(files) = std::fs::read_dir(&mod_path) else { continue };
        for file_entry in files.flatten() {
            if files_seen >= MAX_PENDING_FILES || total_bytes >= MAX_PENDING_TOTAL_BYTES {
                break;
            }
            files_seen += 1;
            let Some(file_name) = file_entry.file_name().to_str().map(str::to_string) else { continue };
            if file_name.starts_with("@pool-") {
                continue;
            }
            let file_path = file_entry.path();
            if !file_path.extension().is_some_and(|e| e.eq_ignore_ascii_case("json")) {
                continue;
            }
            let cap = MAX_PENDING_FILE_BYTES.min(MAX_PENDING_TOTAL_BYTES.saturating_sub(total_bytes));
            if cap == 0 {
                break;
            }
            let Some((bytes, file_mtime)) = read_safe_file(&pending_dir, &file_path, cap) else { continue };
            total_bytes = total_bytes.saturating_add(bytes.len() as u64);

            // If this pending file was already broken at boot and has not been rewritten since status.json, skip it.
            let unchanged_since_boot = file_mtime <= status_mtime + SLACK;
            if unchanged_since_boot && errored_files.contains(&(mod_id.clone(), file_name)) {
                continue;
            }

            let Ok(doc) = serde_json::from_slice::<Value>(strip_bom(&bytes)) else { continue };
            let Some(obj) = doc.as_object() else { continue };
            if obj.get("format").is_some_and(|v| v.as_u64() != Some(1)) {
                continue;
            }

            for section in ["buildingMaterials", "terrainMaterials"] {
                let Some(blocks) = obj.get(section).and_then(Value::as_object) else { continue };
                for (block, def) in blocks.iter().take(MAX_BLOCKS_PER_FILE) {
                    if !def.is_object() || !valid_block_name(block) {
                        continue;
                    }
                    let key = (mod_id.clone(), block.clone());
                    if placed.contains(&key) || refused.contains(&key) {
                        continue;
                    }
                    if unchanged_since_boot && boot_errors.contains(&key) {
                        continue;
                    }
                    waiting.entry(mod_id.clone()).or_default().insert(block.clone());
                }
            }
        }
        if files_seen >= MAX_PENDING_FILES || total_bytes >= MAX_PENDING_TOTAL_BYTES {
            break;
        }
    }

    let mut mods: Vec<PendingMaterialMod> = waiting
        .into_iter()
        .filter(|(_, blocks)| !blocks.is_empty())
        .map(|(id, blocks)| PendingMaterialMod {
            name: loaded_mods.get(&id).cloned().flatten(),
            id,
            count: u32::try_from(blocks.len()).unwrap_or(u32::MAX),
        })
        .collect();
    if mods.is_empty() {
        return None;
    }
    mods.sort_by(|a, b| {
        let an = a.name.as_deref().unwrap_or(&a.id).to_ascii_lowercase();
        let bn = b.name.as_deref().unwrap_or(&b.id).to_ascii_lowercase();
        an.cmp(&bn).then_with(|| a.id.cmp(&b.id))
    });
    let count = mods.iter().fold(0u32, |acc, m| acc.saturating_add(m.count));
    Some(PendingMaterials { count, mods })
}

fn resolve_data_root(server_dir: &Path, prefix: Option<&Path>, boot: Option<&BootJson>) -> PathBuf {
    boot.and_then(|b| b.profile.data_dir.as_deref())
        .map(str::trim)
        .filter(|d| !d.is_empty() && d.len() <= 32767 && !d.contains('\0'))
        .and_then(|d| crate::admin::datadir::local_host_path(server_dir, prefix, d))
        .unwrap_or_else(|| server_dir.join("kiln").join("data"))
}

fn is_fresh(written: SystemTime, started: SystemTime) -> bool {
    written + SLACK >= started
}

fn strip_bom(bytes: &[u8]) -> &[u8] {
    bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(bytes)
}

/// Matching `native/services/worldtables/merge.cpp::valid_name`.
fn valid_block_name(s: &str) -> bool {
    !s.is_empty() && s.bytes().all(|c| c.is_ascii_alphanumeric() || matches!(c, b'-' | b'_' | b'.'))
}

fn read_safe_file(root: &Path, path: &Path, max: u64) -> Option<(Vec<u8>, SystemTime)> {
    crate::engine_mods::refuse_symlink_path(root, path).ok()?;
    let meta = std::fs::symlink_metadata(path).ok()?;
    if crate::util::is_link_path(path, &meta) || !meta.is_file() {
        return None;
    }
    let mut open = std::fs::OpenOptions::new();
    open.read(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        open.custom_flags(libc::O_NOFOLLOW);
    }
    let file = open.open(path).ok()?;
    let fmeta = file.metadata().ok()?;
    if !fmeta.is_file() {
        return None;
    }
    let modified = fmeta.modified().ok()?;
    let mut buf = Vec::new();
    file.take(max.saturating_add(1)).read_to_end(&mut buf).ok()?;
    if buf.len() as u64 > max {
        return None;
    }
    Some((buf, modified))
}

fn collect_refused(list: &[Value]) -> HashSet<(String, String)> {
    let mut out = HashSet::new();
    for item in list {
        if let Some(s) = item.as_str() {
            if let Some(pair) = parse_material_ref(s) {
                out.insert(pair);
            }
        } else if let Some(obj) = item.as_object()
            && let (Some(m), Some(b)) = (obj.get("mod").and_then(Value::as_str), obj.get("block").and_then(Value::as_str))
            && !m.is_empty()
            && valid_block_name(b)
        {
            out.insert((m.to_string(), b.to_string()));
        }
    }
    out
}

fn collect_errors(list: &[Value]) -> (HashSet<(String, String)>, HashSet<(String, String)>) {
    let mut blocks = HashSet::new();
    let mut files = HashSet::new();
    for item in list {
        let Some(s) = item.as_str() else { continue };
        if let Some(pair) = parse_material_ref(s) {
            blocks.insert(pair);
        }
        if let Some(file) = parse_kept_file_error(s) {
            files.insert(file);
        }
    }
    (blocks, files)
}

/// Parses `(mod_id, block)` from `worldtables`'s refusal/error strings:
/// - `"block buildingMaterial <block> (mod <mod>)..."`
/// - `"block terrainMaterial <block> (mod <mod>)..."`
/// - `"kept material <guid> (<block>, mod <mod>)..."`
/// - `"kept terrain material <guid> (<block>, mod <mod>)..."`
fn parse_material_ref(text: &str) -> Option<(String, String)> {
    for prefix in ["block buildingMaterial ", "block terrainMaterial "] {
        if let Some(rest) = text.strip_prefix(prefix) {
            let (block, after) = rest.split_once(" (mod ")?;
            let mod_id = after.split(')').next()?;
            return (valid_block_name(block) && !mod_id.is_empty()).then(|| (mod_id.to_string(), block.to_string()));
        }
    }
    for prefix in ["kept material ", "kept terrain material "] {
        if let Some(rest) = text.strip_prefix(prefix) {
            let (_, inside) = rest.split_once(" (")?;
            let (block, after) = inside.split_once(", mod ")?;
            let mod_id = after.split(')').next()?;
            return (valid_block_name(block) && !mod_id.is_empty()).then(|| (mod_id.to_string(), block.to_string()));
        }
    }
    None
}

/// Parses `(mod_id, file_name)` from `read_mod`'s error lines: `"<mod>: kept from code: <file>: ..."`.
fn parse_kept_file_error(text: &str) -> Option<(String, String)> {
    let (mod_id, rest) = text.split_once(": kept from code: ")?;
    let (file, _) = rest.split_once(": ")?;
    (!mod_id.is_empty() && !file.is_empty()).then(|| (mod_id.to_string(), file.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use std::fs;

    struct Fixture {
        dir: crate::library::TempDir,
        started: SystemTime,
    }

    impl Fixture {
        fn new() -> Self {
            let dir = crate::library::TempDir::new(&std::env::temp_dir(), "kiln-pending-mat").unwrap();
            let started = SystemTime::now() - Duration::from_secs(60);
            Self { dir, started }
        }

        fn write(&self, rel: &str, bytes: &[u8]) -> PathBuf {
            let p = self.dir.path().join(rel);
            fs::create_dir_all(p.parent().unwrap()).unwrap();
            fs::write(&p, bytes).unwrap();
            p
        }

        fn set_status(&self, doc: Value) -> PathBuf {
            self.write("kiln/data/worldtables/status.json", doc.to_string().as_bytes())
        }

        fn set_mods(&self, mods: Value) -> PathBuf {
            self.write(
                "kiln/state/mods.json",
                json!({
                    "format": 1,
                    "pid": 4242,
                    "written": "2026-12-28T10:00:00Z",
                    "generation": 1,
                    "mods": mods
                })
                .to_string()
                .as_bytes(),
            )
        }

        fn set_pending(&self, mod_id: &str, file: &str, doc: Value) -> PathBuf {
            self.write(&format!("kiln/data/worldtables/pending/{mod_id}/{file}"), doc.to_string().as_bytes())
        }

        fn read_running(&self) -> Option<PendingMaterials> {
            read(self.dir.path(), None, ServerState::Running, Some(4242), Some(self.started), None)
        }
    }

    fn set_mtime(path: &Path, time: SystemTime) {
        fs::File::options().write(true).open(path).unwrap().set_modified(time).unwrap();
    }

    #[test]
    fn building_and_terrain_materials_wait_for_next_start() {
        let f = Fixture::new();
        f.set_status(json!({ "state": "untouched", "materials": [], "refused": [] }));
        f.set_mods(json!([
            { "id": "brick-pack", "name": "Brick Pack", "state": "loaded" },
            { "id": "stone-craft", "state": "loaded" }
        ]));
        f.set_pending("brick-pack", "red-brick.json", json!({ "format": 1, "buildingMaterials": { "red-brick": { "name": "Red Brick" } } }));
        f.set_pending("brick-pack", "blue-brick.json", json!({ "format": 1, "buildingMaterials": { "blue-brick": { "name": "Blue Brick" } } }));
        f.set_pending("stone-craft", "slate.json", json!({ "format": 1, "terrainMaterials": { "slate": { "name": "Slate" } } }));
        // Tweaks, shapes, crafting props, and pools must NOT count.
        f.set_pending("brick-pack", "tweak.json", json!({ "format": 1, "materialTweaks": { "harder": { "material": "StoneRough" } } }));
        f.set_pending("brick-pack", "arch.json", json!({ "format": 1, "blueprints": { "arch": {} } }));
        f.set_pending("brick-pack", "@pool-11111111-2222-3333-4444-555555555555.json", json!({ "format": 1, "buildingMaterials": { "not-a-mat": {} } }));

        assert_eq!(
            f.read_running(),
            Some(PendingMaterials {
                count: 3,
                mods: vec![
                    PendingMaterialMod { id: "brick-pack".into(), name: Some("Brick Pack".into()), count: 2 },
                    PendingMaterialMod { id: "stone-craft".into(), name: None, count: 1 },
                ],
            })
        );
    }

    #[test]
    fn materials_already_in_tables_do_not_wait() {
        let f = Fixture::new();
        f.set_status(json!({
            "state": "merged",
            "materials": [
                { "mod": "brick-pack", "block": "red-brick", "state": "live" },
                { "mod": "brick-pack", "block": "old-stone", "state": "kept" }
            ],
            "refused": []
        }));
        f.set_mods(json!([{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]));
        // Both keep their pending files for the next start, and red-brick may even have changed properties.
        f.set_pending("brick-pack", "red-brick.json", json!({ "format": 1, "buildingMaterials": { "red-brick": { "name": "Red Brick v2" } } }));
        f.set_pending("brick-pack", "old-stone.json", json!({ "format": 1, "terrainMaterials": { "old-stone": { "name": "Old Stone" } } }));

        assert_eq!(f.read_running(), None);

        // Adding one brand new material makes only that 1 wait.
        f.set_pending("brick-pack", "yellow-brick.json", json!({ "format": 1, "buildingMaterials": { "yellow-brick": { "name": "Yellow Brick" } } }));
        assert_eq!(
            f.read_running(),
            Some(PendingMaterials {
                count: 1,
                mods: vec![PendingMaterialMod { id: "brick-pack".into(), name: Some("Brick Pack".into()), count: 1 }],
            })
        );
    }

    #[test]
    fn refused_and_boot_errored_materials_do_not_wait() {
        let f = Fixture::new();
        f.set_status(json!({
            "state": "merged",
            "materials": [],
            "refused": [
                "block buildingMaterial w03 (mod brick-pack): refused: the game's build menu lists at most 64 wall materials and has 61 of its own: 3 new ones fit across all mods",
                "block terrainMaterial o11 (mod brick-pack): refused: the game has room for 11 new terrain materials across all mods",
                "kept material 00000000-0000-0000-0000-000000000001 (k01, mod brick-pack): no room left: a world's cells of it are lost when it loads"
            ],
            "errors": [
                "block buildingMaterial dup (mod brick-pack): another block has its GUID: a \"was\" that names another block?",
                "brick-pack: kept from code: broken-meta.json: block buildingMaterial bm, name: is required: what players read"
            ]
        }));
        f.set_mods(json!([{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]));
        f.set_pending("brick-pack", "w03.json", json!({ "format": 1, "buildingMaterials": { "w03": { "name": "Wall 4" } } }));
        f.set_pending("brick-pack", "o11.json", json!({ "format": 1, "terrainMaterials": { "o11": { "name": "Ore 12" } } }));
        f.set_pending("brick-pack", "k01.json", json!({ "format": 1, "buildingMaterials": { "k01": { "name": "Kept 1" } } }));
        f.set_pending("brick-pack", "dup.json", json!({ "format": 1, "buildingMaterials": { "dup": { "name": "Dup" } } }));
        f.set_pending("brick-pack", "broken-meta.json", json!({ "format": 1, "buildingMaterials": { "bm": {} } }));

        assert_eq!(f.read_running(), None);
    }

    #[test]
    fn unloaded_mods_do_not_count() {
        let f = Fixture::new();
        f.set_status(json!({ "state": "untouched", "materials": [], "refused": [] }));
        f.set_mods(json!([
            { "id": "off-mod", "name": "Off Mod", "state": "disabled" },
            { "id": "failed-mod", "name": "Failed Mod", "state": "failed" },
            { "id": "unloaded-mod", "name": "Unloaded Mod", "state": "unloaded" },
            { "id": "skipped-mod", "name": "Skipped Mod", "state": "skipped" }
        ]));
        for id in ["off-mod", "failed-mod", "unloaded-mod", "skipped-mod", "absent-mod"] {
            f.set_pending(id, "m1.json", json!({ "format": 1, "buildingMaterials": { "m1": { "name": "M1" } } }));
        }
        assert_eq!(f.read_running(), None);
    }

    #[test]
    fn stopped_or_not_running_server_says_nothing() {
        let f = Fixture::new();
        f.set_status(json!({ "state": "untouched", "materials": [], "refused": [] }));
        f.set_mods(json!([{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]));
        f.set_pending("brick-pack", "m1.json", json!({ "format": 1, "buildingMaterials": { "m1": { "name": "M1" } } }));

        for st in [ServerState::Stopped, ServerState::Starting, ServerState::Stopping, ServerState::Unknown] {
            assert_eq!(read(f.dir.path(), None, st, Some(4242), Some(f.started), None), None, "{st:?}");
        }
        assert_eq!(read(f.dir.path(), None, ServerState::Running, Some(4242), None, None), None, "unknown start time");
    }

    #[test]
    fn old_missing_and_off_status_or_mods_say_nothing() {
        let f = Fixture::new();
        f.set_mods(json!([{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]));
        f.set_pending("brick-pack", "m1.json", json!({ "format": 1, "buildingMaterials": { "m1": { "name": "M1" } } }));

        // Missing status.json
        assert_eq!(f.read_running(), None);

        // status.json state = "off"
        let status_path = f.set_status(json!({ "state": "off", "materials": [], "refused": [] }));
        assert_eq!(f.read_running(), None);

        // status.json older than server start
        f.set_status(json!({ "state": "untouched", "materials": [], "refused": [] }));
        set_mtime(&status_path, f.started - Duration::from_secs(60));
        assert_eq!(f.read_running(), None);

        // Fresh status.json, but mods.json older than server start
        set_mtime(&status_path, SystemTime::now());
        let mods_path = f.dir.path().join("kiln/state/mods.json");
        set_mtime(&mods_path, f.started - Duration::from_secs(60));
        assert_eq!(f.read_running(), None);

        // Fresh both -> works
        set_mtime(&mods_path, SystemTime::now());
        assert_eq!(f.read_running().map(|p| p.count), Some(1));

        // Missing mods.json
        fs::remove_file(&mods_path).unwrap();
        assert_eq!(f.read_running(), None);
    }

    #[test]
    fn damaged_and_huge_files_never_panic_and_are_ignored() {
        let f = Fixture::new();
        f.set_mods(json!([{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]));
        f.set_pending("brick-pack", "good.json", json!({ "format": 1, "buildingMaterials": { "good": { "name": "Good" } } }));

        // Damaged status.json -> None
        f.write("kiln/data/worldtables/status.json", b"{not valid json");
        assert_eq!(f.read_running(), None);

        // Huge status.json -> None
        let huge = vec![b' '; (MAX_STATUS_BYTES as usize) + 16];
        f.write("kiln/data/worldtables/status.json", &huge);
        assert_eq!(f.read_running(), None);

        // Good status.json, damaged mods.json -> None
        f.set_status(json!({ "state": "untouched", "materials": [], "refused": [] }));
        f.write("kiln/state/mods.json", b"[broken");
        assert_eq!(f.read_running(), None);

        // Good status.json + mods.json, damaged & huge pending files alongside good.json
        f.set_mods(json!([{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]));
        f.write("kiln/data/worldtables/pending/brick-pack/damaged.json", b"{{{");
        f.write("kiln/data/worldtables/pending/brick-pack/wrong-format.json", br#"{"format":2,"buildingMaterials":{"x":{}}}"#);
        f.write("kiln/data/worldtables/pending/brick-pack/bad-name.json", br#"{"format":1,"buildingMaterials":{"bad name!":{}}}"#);
        let huge_pending = vec![b' '; (MAX_PENDING_FILE_BYTES as usize) + 16];
        f.write("kiln/data/worldtables/pending/brick-pack/huge.json", &huge_pending);

        assert_eq!(f.read_running().map(|p| p.count), Some(1), "only good.json counts");
    }

    #[cfg(unix)]
    #[test]
    fn symlinks_are_not_followed() {
        use std::os::unix::fs::symlink;

        let outside = crate::library::TempDir::new(&std::env::temp_dir(), "kiln-pending-out").unwrap();
        let outside_mat = outside.path().join("secret.json");
        fs::write(&outside_mat, br#"{"format":1,"buildingMaterials":{"ext":{"name":"Ext"}}}"#).unwrap();

        let f = Fixture::new();
        f.set_status(json!({ "state": "untouched", "materials": [], "refused": [] }));
        f.set_mods(json!([{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]));

        // Symlinked pending file inside loaded mod dir is skipped.
        let mod_dir = f.dir.path().join("kiln/data/worldtables/pending/brick-pack");
        fs::create_dir_all(&mod_dir).unwrap();
        symlink(&outside_mat, mod_dir.join("ext.json")).unwrap();
        assert_eq!(f.read_running(), None);

        // Symlinked mod dir inside pending/ is skipped.
        let outside_mod = outside.path().join("moddir");
        fs::create_dir_all(&outside_mod).unwrap();
        fs::write(outside_mod.join("m2.json"), br#"{"format":1,"buildingMaterials":{"m2":{"name":"M2"}}}"#).unwrap();
        fs::remove_dir_all(&mod_dir).unwrap();
        symlink(&outside_mod, &mod_dir).unwrap();
        assert_eq!(f.read_running(), None);

        // Real pending file, but symlinked status.json -> None.
        fs::remove_file(&mod_dir).unwrap();
        f.set_pending("brick-pack", "m1.json", json!({ "format": 1, "buildingMaterials": { "m1": { "name": "M1" } } }));
        assert_eq!(f.read_running().map(|p| p.count), Some(1));

        let real_status = outside.path().join("status.json");
        fs::write(&real_status, br#"{"state":"untouched","materials":[],"refused":[]}"#).unwrap();
        let status_path = f.dir.path().join("kiln/data/worldtables/status.json");
        fs::remove_file(&status_path).unwrap();
        symlink(&real_status, &status_path).unwrap();
        assert_eq!(f.read_running(), None);
    }

    #[test]
    fn profile_data_dir_from_boot_json_is_used() {
        let f = Fixture::new();
        f.write(
            "kiln/custom-data/worldtables/status.json",
            json!({ "state": "untouched", "materials": [], "refused": [] }).to_string().as_bytes(),
        );
        f.write(
            "kiln/custom-data/worldtables/pending/brick-pack/m1.json",
            json!({ "format": 1, "buildingMaterials": { "m1": { "name": "M1" } } }).to_string().as_bytes(),
        );
        f.set_mods(json!([{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]));
        let boot: BootJson = serde_json::from_value(json!({
            "format": 1,
            "kiln": "1.0.0",
            "pid": 4242,
            "written": "2026-12-28T10:00:00Z",
            "side": "server",
            "hooks": true,
            "profile": { "mode": "active", "dataDir": "custom-data" }
        }))
        .unwrap();

        assert_eq!(
            read(f.dir.path(), None, ServerState::Running, Some(4242), Some(f.started), Some(&boot)),
            Some(PendingMaterials {
                count: 1,
                mods: vec![PendingMaterialMod { id: "brick-pack".into(), name: Some("Brick Pack".into()), count: 1 }],
            })
        );
    }

    #[test]
    fn mismatched_boot_id_in_mods_json_says_nothing() {
        let f = Fixture::new();
        f.set_status(json!({ "state": "untouched", "materials": [], "refused": [] }));
        f.write(
            "kiln/state/mods.json",
            json!({
                "format": 1,
                "pid": 4242,
                "written": "2026-12-28T10:00:00Z",
                "generation": 1,
                "bootId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "mods": [{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]
            })
            .to_string()
            .as_bytes(),
        );
        f.set_pending("brick-pack", "m1.json", json!({ "format": 1, "buildingMaterials": { "m1": { "name": "M1" } } }));
        let boot: BootJson = serde_json::from_value(json!({
            "format": 1,
            "kiln": "1.0.0",
            "pid": 4242,
            "written": "2026-12-28T10:00:00Z",
            "bootId": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            "side": "server",
            "hooks": true,
            "profile": { "mode": "legacy" }
        }))
        .unwrap();

        assert_eq!(read(f.dir.path(), None, ServerState::Running, Some(4242), Some(f.started), Some(&boot)), None);
    }

    #[test]
    fn file_count_is_bounded() {
        let f = Fixture::new();
        f.set_status(json!({ "state": "untouched", "materials": [], "refused": [] }));
        f.set_mods(json!([{ "id": "brick-pack", "name": "Brick Pack", "state": "loaded" }]));
        for i in 0..(MAX_PENDING_FILES + 25) {
            let name = format!("m{i:04}");
            f.set_pending("brick-pack", &format!("{name}.json"), json!({ "format": 1, "buildingMaterials": { name: { "name": "M" } } }));
        }
        let got = f.read_running().expect("bounded scan still reads up to the limit");
        assert!(got.count as usize <= MAX_PENDING_FILES, "counted {} > {MAX_PENDING_FILES}", got.count);
        assert!(got.count > 0);
    }
}
