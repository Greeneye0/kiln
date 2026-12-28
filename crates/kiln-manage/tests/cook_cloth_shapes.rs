//! A mod whose cooked model has cloth on one part and a shape on another, cooked before 0.2.0-dev.33.41 (no rows for the shape
//! in its cloth) or by a 1.0 test build that made none either, is cooked again by the launcher, once; a mod of any other kind is not. A test program of its own: it says which Kiln it is.

use kiln_manage::cook;
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use serde_json::{Value, json};
use sha2::Digest;
use std::path::{Path, PathBuf};

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn put(path: PathBuf, text: &str) {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    std::fs::write(path, text).unwrap();
}

/// The mod `id` as a cook left it: its side file, the receipt that lists it, and its record (`by`: the Kiln that cooked it).
fn cooked(game: &Path, id: &str, side: &Value, by: Option<&str>) -> (Value, Value) {
    let folder = game.join("kiln/profiles/p/kiln").join(id);
    let side = side.to_string();
    put(folder.join("kiln.mod.json"), &json!({ "id": id, "name": id, "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }).to_string());
    put(folder.join("assets/cook.json"), r#"{ "format": 1, "tool": "modelcook", "steps": [] }"#);
    put(folder.join("assets/cooked/worn/cape.model.json"), &side);
    put(cook::receipts_dir(game).join(format!("{id}.json")), &json!({ "format": 1, "tool": "modelcook", "mod": folder, "recipe": "assets/cook.json",
        "files": { "cooked/worn/cape.model.json": kiln_manage::hash::hex(&sha2::Sha256::digest(side.as_bytes())) } }).to_string());
    let mut record = json!({ "identity": kiln_manage::hash::mod_identity(&folder).unwrap(), "gameBuild": "steam:100", "at": "2026-12-22T10:00:00Z",
        "ok": true, "files": true });
    if let Some(by) = by {
        record["kiln"] = json!(by);
    }
    (json!({ "id": id, "path": format!("profiles/p/kiln/{id}"), "enabled": true }), record)
}

#[test]
fn only_cloth_beside_shapes_is_cooked_again() {
    kiln_manage::buildinfo::set("1.0.0-beta.1");
    let s = Scratch(std::env::temp_dir().join(format!("km-cook-cloth-{}", std::process::id())));
    let _ = std::fs::remove_dir_all(&s.0);
    let old = Some("0.2.0-dev.33.40");
    let both = json!({ "morphs": ["Female"], "physics": { "cloth": 1, "chains": 0 } });
    let rows = json!({ "morphs": ["Female"], "physics": { "cloth": 1, "chains": 0, "shapeRows": 1 } });
    let fewer = json!({ "morphs": ["Female", "Strong"], "physics": { "cloth": 1, "chains": 0, "shapeRows": 1 } });
    let mods = [
        ("both", both.clone(), old, "newerKiln"),
        ("both-no-version", both.clone(), None, "newerKiln"),
        ("both-now", both.clone(), Some("0.2.0-dev.33.41"), ""),
        ("both-one-test", both, Some("1.0.0-dev.3"), "newerKiln"),
        ("rows-one-test", rows.clone(), Some("1.0.0-dev.4"), ""),
        ("rows-later", rows.clone(), Some("1.0.0-beta.1"), ""),
        ("rows-old", rows, old, ""),
        ("rows-for-fewer", fewer, Some("1.0.0-beta.1"), "newerKiln"),
        ("cloth", json!({ "morphs": [], "physics": { "cloth": 1, "chains": 0 } }), old, ""),
        ("chains", json!({ "morphs": ["Female"], "physics": { "cloth": 0, "chains": 1 } }), old, ""),
        ("shapes", json!({ "morphs": ["Female"] }), old, ""),
        ("server", json!({ "physics": { "cloth": 1, "chains": 0 }, "skipped": "server" }), old, ""),
        ("rigid", json!({ "morphs": [] }), None, ""),
    ];
    let (mut entries, mut records) = (Vec::new(), json!({}));
    for (id, side, by, _) in &mods {
        let (entry, record) = cooked(&s.0, id, side, *by);
        entries.push(entry);
        records[*id] = record;
    }
    put(s.0.join("kiln/state/cooked.json"), &json!({ "format": 1, "mods": records }).to_string());
    put(s.0.join("kiln/profile.json"), &json!({ "format": 1, "id": "p", "generation": 1, "mods": { "kiln": entries } }).to_string());
    let game = GameInstall { id: "g-cloth".into(), kind: GameKind::Client, path: s.0.clone(), exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: Platform::Proton, prefix: None, build_id: Some("100".into()), exe_sha256: None,
        steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
    let due: Vec<(String, String)> = cook::plan(&game).unwrap().into_iter()
        .map(|j| (j.id, serde_json::to_value(j.reason).unwrap().as_str().unwrap_or("").to_owned())).collect();
    assert_eq!(due, mods.iter().map(|(id, _, _, why)| (id.to_string(), why.to_string())).collect::<Vec<_>>());
}
