//! `kilnctl regproof` end to end on synthetic files (invented types, ids and values; no game data, no Python): the
//! inputs given as files, the lab's outputs found in a Kiln data folder by content, the record written verified only
//! when every step is green, nothing written into the Kiln tree.
use serde_json::{Value, json};
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

const NEW: &str = "1111111111111111111111111111111111111111111111111111111111111111";
const OLD: &str = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

fn scratch(name: &str) -> PathBuf {
    let t = std::env::temp_dir().join(format!("kilnctl-regproof-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&t);
    std::fs::create_dir_all(&t).unwrap();
    t
}

fn put(p: &Path, v: &Value) {
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, serde_json::to_string_pretty(v).unwrap()).unwrap();
}

fn types(sha: &str) -> Value {
    let prim = |n: &str, k: u32, s: u32| json!({"name": n, "kind": k, "size": s, "layout": 0, "inner": null});
    json!({"exe_sha256": sha, "types": [
        prim("demo::bool", 1, 1), prim("demo::u16", 4, 2), prim("demo::u32", 6, 4), prim("demo::f32", 10, 4), prim("demo::Guid", 29, 16),
        {"name": "demo::Gadget", "kind": 18, "size": 32, "layout": 7, "inner": null, "fields": [
            {"name": "stackLimit", "type": "demo::u16", "offset": 0}, {"name": "limit", "type": "demo::f32", "offset": 4},
            {"name": "isSet", "type": "demo::bool", "offset": 8}, {"name": "uid", "type": "demo::Guid", "offset": 12},
            {"name": "num", "type": "demo::u32", "offset": 28}]}]})
}

fn table(sha: &str) -> Value {
    json!({"format": 1, "side": "server", "exeSha256": sha, "registries": {"gadgets": {"g1": "game:a", "g2": "game:b"}}})
}

/// The regmapDigest contract (regmap/README.md): sha256 over "<file name>\n<sha256 of its bytes>\n" per regmap/common file.
fn digest(tree: &Path) -> String {
    let mut files: Vec<PathBuf> = std::fs::read_dir(tree.join("regmap/common")).unwrap().flatten().map(|e| e.path()).collect();
    files.sort();
    let mut text = String::new();
    for f in files {
        text.push_str(&format!("{}\n{}\n", f.file_name().unwrap().to_string_lossy(), kiln_manage::hash::sha256_hex(&std::fs::read(&f).unwrap())));
    }
    kiln_manage::hash::sha256_hex(text.as_bytes())
}

fn values(sha: &str, size: u32, digest: &str) -> Value {
    json!({"format": 1, "kind": "registry-values", "side": "server", "exeSha256": sha, "gameBuild": "100", "regmapDigest": digest,
           "base": {"origin": "live", "writer": "none"}, "registries": {"gadgets": {"game:a": {"size": size, "cap": 1.5, "label": true}}}})
}

fn sample(field: &str, extra: Value) -> Value {
    let b = "ab".repeat(32);
    let mut s = json!({"field": field, "entry": "game:a", "reverted": true, "bytesBefore": b, "bytesAfter": b});
    for (k, v) in extra.as_object().unwrap() {
        s[k] = v.clone();
    }
    s
}

/// A Kiln tree (regmap only), the inputs and a lab's data folder with every output.
fn setup(t: &Path) -> (PathBuf, PathBuf) {
    let tree = t.join("kiln");
    std::fs::create_dir_all(tree.join(".git")).unwrap();
    put(&tree.join("regmap/common/gadgets.json"), &json!({"regmap": 1, "registry": "gadgets",
        "entries": {"kind": "resource", "resourceType": "demo::Gadget", "guid": "uid", "id": "num"},
        "rows": {"size": {"paths": ["stackLimit"], "conv": "int", "read": "now", "backend": "live"},
                 "cap": {"paths": ["limit"], "conv": "float", "read": "restart", "backend": "boot"},
                 "label": {"paths": ["isSet"], "conv": "bool", "read": "now", "backend": "none"}}}));
    // the old build's record (the build the regmap was last proven on): the removal history carries through it
    put(&tree.join(format!("regmap/server/{OLD}.json")), &json!({"regmap": 1, "side": "server", "exeSha256": OLD, "gameBuild": "100",
        "verified": true, "rows": {"gadgets.size": "ok", "gadgets.cap": "ok", "gadgets.label": "ok"},
        "aliases": {"renames": [], "removals": [], "suffixes": []}}));
    let inp = t.join("inputs");
    put(&inp.join("refl-new.json"), &types(NEW));
    put(&inp.join("refl-old.json"), &types(OLD));
    put(&inp.join("record.json"), &json!({"regmap": 1, "side": "server", "exeSha256": NEW, "gameBuild": "101", "steamBuild": "2",
        "verified": true, "proof": "regmap_check.py --exe", "layouts": {"demo::Gadget": "0x00000007"},
        "rows": {"gadgets.size": "ok", "gadgets.cap": "ok", "gadgets.label": "ok"}, "aliases": {"renames": [], "removals": [], "suffixes": []}}));
    put(&inp.join("ids-new.json"), &json!({"format": 1, "side": "server", "exeSha256": NEW, "registries": {"gadgets": {"g1": "game:a", "g2": "game:b"}}}));
    // the lab's Kiln data folder: kiln.content's id tables, the proof producer's suites and values export
    let data = t.join("gate/kiln/data");
    put(&data.join(format!("content/registry/ids-server-{NEW}.json")), &table(NEW));
    put(&data.join(format!("content/registry/ids-server-{OLD}.json")), &table(OLD));
    let d = digest(&tree);
    let suite = |generation: &str, samples: Value| json!({"format": 1, "kind": "registry-roundtrip", "side": "server", "exeSha256": NEW,
                                                          "generation": generation, "regmapDigest": d, "samples": samples});
    put(&data.join("content/registry/proof/live.json"), &suite("live", json!([
        sample("gadgets.size", json!({"read": 20, "probe": 21, "readBack": 21, "rawBefore": [20], "rawAfter": [21]})),
        sample("gadgets.label", json!({"read": true, "rawBefore": [1]}))])));
    put(&data.join("content/registry/proof/boot.json"), &suite("boot", json!([
        sample("gadgets.cap", json!({"read": 1.5, "probe": 2.5, "readBack": 2.5, "rawBefore": [1.5], "rawAfter": [2.5]}))])));
    put(&data.join("content/registry/proof/values-new.json"), &values(NEW, 40, &d));
    put(&inp.join("values-old.json"), &values(OLD, 20, &d));
    (tree, data)
}

fn kilnctl(t: &Path, args: &[&str]) -> Output {
    Command::new(env!("CARGO_BIN_EXE_kilnctl"))
        .env("HOME", t.join("home"))
        .env("XDG_STATE_HOME", t.join("xdg-state"))
        .env("XDG_CONFIG_HOME", t.join("xdg-config"))
        .env("XDG_DATA_HOME", t.join("xdg-data"))
        .env("KILN_DATA_DIR", t.join("data-root"))
        .env("KILN_REGMAP_IDS", t.join("store"))
        .args(args)
        .output()
        .unwrap()
}

fn text(o: &Output) -> String {
    format!("{}{}", String::from_utf8_lossy(&o.stdout), String::from_utf8_lossy(&o.stderr))
}

fn args<'a>(t: &'a Path, tree: &'a Path, data: &'a Path, out: &'a Path) -> Vec<String> {
    let i = t.join("inputs");
    let s = |p: PathBuf| p.to_string_lossy().into_owned();
    vec!["regproof".into(), "--tree".into(), s(tree.to_path_buf()), "--new-refl".into(), s(i.join("refl-new.json")),
         "--old-refl".into(), s(i.join("refl-old.json")), "--record".into(), s(i.join("record.json")), "--ids".into(), s(i.join("ids-new.json")),
         "--evidence".into(), s(data.to_path_buf()), "--evidence".into(), s(i.join("values-old.json")), "--out".into(), s(out.to_path_buf())]
}

#[test]
fn a_complete_proof_writes_a_verified_record_outside_the_tree() {
    let t = scratch("green");
    let (tree, data) = setup(&t);
    let out = t.join("out");
    let a = args(&t, &tree, &data, &out);
    let o = kilnctl(&t, &a.iter().map(String::as_str).collect::<Vec<_>>());
    assert!(o.status.success(), "{}", text(&o));
    assert!(text(&o).contains("VERIFIED") || text(&o).contains("verified"), "{}", text(&o));
    let rec: Value = serde_json::from_str(&std::fs::read_to_string(out.join(format!("regmap-server-{NEW}.json"))).unwrap()).unwrap();
    assert_eq!(rec["verified"], true);
    assert_eq!(rec["rows"], json!({"gadgets.cap": "ok", "gadgets.label": "ok", "gadgets.size": "ok"}));
    assert!(rec["proof"].as_str().unwrap().contains("kilnctl regproof"), "{rec}");
    assert!(std::fs::read_to_string(out.join("values-changelog.txt")).unwrap().contains("game:a  size 20 -> 40"));
    assert!(std::fs::read_to_string(out.join("NEXT.txt")).unwrap().starts_with("nothing left to do"));
    // the new build's table and values are kept for the next update; the lab's tables were harvested
    assert!(t.join(format!("store/server/ids-server-{NEW}.json")).is_file());
    assert!(t.join(format!("store/server/harvested/ids-server-{OLD}.json")).is_file(), "harvested tables are kept apart from proven ones");
    assert!(!t.join(format!("store/server/ids-server-{OLD}.json")).exists());
    assert!(t.join(format!("store/server/values-server-{NEW}.json")).is_file());
    // nothing was written into the Kiln tree
    // paths, not strings: on Windows tree.join("a/b") keeps the '/' that read_dir gives back as '\\'
    let mut files: Vec<std::path::PathBuf> = Vec::new();
    let mut todo = vec![tree.clone()];
    while let Some(d) = todo.pop() {
        for e in std::fs::read_dir(&d).unwrap().flatten() {
            if e.file_type().unwrap().is_dir() { todo.push(e.path()) } else { files.push(e.path()) }
        }
    }
    files.sort();
    assert_eq!(files, [tree.join("regmap/common/gadgets.json"), tree.join(format!("regmap/server/{OLD}.json"))]);
    let _ = std::fs::remove_dir_all(&t);
}

#[test]
fn a_missing_boot_generation_leaves_the_record_unverified() {
    let t = scratch("red");
    let (tree, data) = setup(&t);
    std::fs::remove_file(data.join("content/registry/proof/boot.json")).unwrap();
    let out = t.join("out");
    let a = args(&t, &tree, &data, &out);
    let o = kilnctl(&t, &a.iter().map(String::as_str).collect::<Vec<_>>());
    assert_eq!(o.status.code(), Some(1), "{}", text(&o));
    let rec: Value = serde_json::from_str(&std::fs::read_to_string(out.join(format!("regmap-server-{NEW}.json"))).unwrap()).unwrap();
    assert_eq!(rec["verified"], false);
    // no sample in a boot generation: unproven (kept off, with its reason), not "changed"
    assert_eq!(rec["rows"]["gadgets.cap"], "unproven");
    assert!(rec["reasons"]["gadgets.cap"].as_str().is_some_and(|r| r.contains("lab round trip")), "{rec}");
    assert_eq!(rec["rows"]["gadgets.size"], "ok");
    let next = std::fs::read_to_string(out.join("NEXT.txt")).unwrap();
    assert!(next.contains("boot generation"), "{next}");
    // --mark needs an instance (the record goes into its Kiln folder)
    let mut m = a.clone();
    m.push("--mark".into());
    assert!(!kilnctl(&t, &m.iter().map(String::as_str).collect::<Vec<_>>()).status.success());
    let _ = std::fs::remove_dir_all(&t);
}

#[test]
fn outputs_inside_the_kiln_tree_are_refused() {
    let t = scratch("guard");
    let (tree, data) = setup(&t);
    let out = tree.join("out");
    let a = args(&t, &tree, &data, &out);
    let o = kilnctl(&t, &a.iter().map(String::as_str).collect::<Vec<_>>());
    assert!(!o.status.success());
    assert!(text(&o).contains("never go into the repository"), "{}", text(&o));
    assert!(!out.exists());
    let _ = std::fs::remove_dir_all(&t);
}

const CLIENT: &str = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

/// A client mirror's inputs (client-only step 3): the tree's schema makes gadgets.cap a client-local field (side client,
/// joinedClient localOnly), its server record (lab-proven) still says ok, and both exes have the same layout.
fn mirror_setup(t: &Path) -> (PathBuf, Vec<String>) {
    let tree = t.join("kiln");
    std::fs::create_dir_all(tree.join(".git")).unwrap();
    put(&tree.join("regmap/common/gadgets.json"), &json!({"regmap": 1, "registry": "gadgets",
        "entries": {"kind": "resource", "resourceType": "demo::Gadget", "guid": "uid", "id": "num"},
        "rows": {"size": {"paths": ["stackLimit"], "conv": "int", "read": "now", "backend": "live"},
                 "cap": {"paths": ["limit"], "conv": "float", "read": "restart", "backend": "boot", "clientNeeds": true},
                 "label": {"paths": ["isSet"], "conv": "bool", "read": "now", "backend": "none"}}}));
    put(&tree.join("schema/registry/gadgets.json"), &json!({"registrySchema": 1, "registry": "gadgets", "fields": {
        "size": {"type": "int", "applies": "now"},
        "cap": {"type": "float", "applies": "restart", "side": "client", "joinedClient": "localOnly"},
        "label": {"type": "bool", "readOnly": true, "applies": "now"}}}));
    let d = digest(&tree);
    let i = t.join("inputs");
    put(&i.join("server-record.json"), &json!({"regmap": 1, "side": "server", "exeSha256": NEW, "gameBuild": "101", "verified": true,
        "provenBy": "lab", "regmapDigest": d, "proof": "kilnctl regproof (lab)",
        "rows": {"gadgets.size": "ok", "gadgets.cap": "ok", "gadgets.label": "ok"}, "aliases": {"renames": [], "removals": [], "suffixes": []}}));
    put(&i.join("client-record.json"), &json!({"regmap": 1, "side": "client", "exeSha256": CLIENT, "gameBuild": "101", "verified": true,
        "proof": "regmap_check.py --exe", "layouts": {"demo::Gadget": "0x00000007"},
        "rows": {"gadgets.size": "ok", "gadgets.cap": "ok", "gadgets.label": "ok"}, "aliases": {"renames": [], "removals": [], "suffixes": []}}));
    put(&i.join("refl-server.json"), &types(NEW));
    put(&i.join("refl-client.json"), &types(CLIENT));
    let s = |p: PathBuf| p.to_string_lossy().into_owned();
    let a = vec!["regproof".into(), "--side".into(), "client".into(), "--tree".into(), s(tree.clone()), "--mirror".into(), s(i.join("server-record.json")),
                 "--server-refl".into(), s(i.join("refl-server.json")), "--new-refl".into(), s(i.join("refl-client.json")),
                 "--record".into(), s(i.join("client-record.json")), "--out".into(), s(t.join("out"))];
    (tree, a)
}

fn client_record(t: &Path) -> Value {
    serde_json::from_str(&std::fs::read_to_string(t.join(format!("out/regmap-client-{CLIENT}.json"))).unwrap()).unwrap()
}

/// client-only step 3: the mirror never marks a client-local row ok, even where the server record says ok and the layouts
/// agree: a field each player's own game applies is no server row. The shared rows mirror as before.
#[test]
fn the_mirror_never_oks_a_client_local_row() {
    let t = scratch("mirror-local");
    let (_, a) = mirror_setup(&t);
    let o = kilnctl(&t, &a.iter().map(String::as_str).collect::<Vec<_>>());
    assert!(o.status.success(), "{}", text(&o));
    let rec = client_record(&t);
    assert_eq!(rec["verified"], true, "{rec}");
    assert_eq!(rec["provenBy"], "mirror");
    assert_eq!(rec["rows"]["gadgets.size"], "ok", "{rec}");
    assert_eq!(rec["rows"]["gadgets.label"], "ok");
    assert_eq!(rec["rows"]["gadgets.cap"], "unproven", "{rec}");
    assert!(rec["reasons"]["gadgets.cap"].as_str().is_some_and(|r| r.contains("own game")), "{rec}");
    assert!(rec.get("provenance").is_none(), "{rec}");
    let _ = std::fs::remove_dir_all(&t);
}

/// A client game folder for the client offline proof (client-only step 3): an archive pair (a mod loader's patched one and the
/// `.bak` pair it kept, which is the game's own); kilnctl hashes the pair it would copy from. The proof's identity of it.
fn archive(t: &Path) -> (PathBuf, Value) {
    let game = t.join("game");
    for (name, bytes) in [("test.kfc", "patched index"), ("test.kfc_resources", "patched resources"), ("test.kfc.bak", "KFC4 index"),
                          ("test.kfc_resources.bak", "the game's resources")] {
        std::fs::create_dir_all(&game).unwrap();
        std::fs::write(game.join(name), bytes).unwrap();
    }
    let sha = |b: &str| kiln_manage::hash::sha256_hex(b.as_bytes());
    (game, json!({"indexSha256": sha("KFC4 index"), "resourcesSha256": sha("the game's resources"), "backup": true}))
}

/// The harness's proof (tests/client_offline_host.h): gadgets.cap round-tripped by the real boot writer on a copied resource, inside
/// its own member's bytes, written back to the base's bytes.
fn client_offline_proof(t: &Path, tree: &Path, archive: &Value) -> (PathBuf, Value) {
    let b = "ef".repeat(32);
    let cap = json!({"field": "gadgets.cap", "entry": "game:a", "element": null, "provenance": "client-offline", "backend": "boot", "read": 1.5, "probe": 2.5,
                     "readBack": 2.5, "rawBefore": [1.5], "rawAfter": [2.5], "reverted": true, "bytesBefore": b, "bytesAfter": b,
                     "allowed": [[4, 4]], "touched": [[6, 2]]});
    let p = json!({"format": 1, "kind": "registry-client-offline", "side": "client", "exeSha256": CLIENT, "regmapDigest": digest(tree),
                   "archive": archive, "reflSha256": kiln_manage::hash::sha256_hex(&std::fs::read(t.join("inputs/refl-client.json")).unwrap()),
                   "resources": [], "samples": [cap], "unsampled": {}});
    let path = t.join("inputs/client-offline.json");
    put(&path, &p);
    (path, p)
}

fn with_client_offline(a: &[String], proof: &Path, game: &Path) -> Vec<String> {
    let mut a = a.to_vec();
    a.extend(["--client-offline".into(), proof.to_string_lossy().into_owned(), "--archive".into(), game.to_string_lossy().into_owned()]);
    a
}

/// client-only step 3: the client offline proof makes a client-local row ok, with provenance client-offline; it is accepted for
/// client-local rows only (a sample of a shared row refuses the proof and never touches the mirrored row).
#[test]
fn client_offline_rows_are_accepted_only_for_client_local_rows() {
    let t = scratch("client-offline");
    let (tree, a) = mirror_setup(&t);
    let (game, id) = archive(&t);
    let (proof, mut p) = client_offline_proof(&t, &tree, &id);
    let o = kilnctl(&t, &with_client_offline(&a, &proof, &game).iter().map(String::as_str).collect::<Vec<_>>());
    assert!(o.status.success(), "{}", text(&o));
    let rec = client_record(&t);
    assert_eq!(rec["verified"], true, "{rec}");
    assert_eq!(rec["provenBy"], "mirror", "the record is still the mirror's");
    assert_eq!(rec["rows"]["gadgets.cap"], "ok", "{rec}");
    assert_eq!(rec["provenance"], json!({"gadgets.cap": "client-offline"}), "{rec}");
    assert!(rec.get("reasons").is_none_or(|r| r.get("gadgets.cap").is_none()), "{rec}");
    assert!(rec["proof"].as_str().unwrap().contains("client offline 1/1"), "{rec}");
    // a sample of a shared row: not a client-local field, so the proof is not taken
    let mut size = p["samples"][0].clone();
    size["field"] = json!("gadgets.size");
    p["samples"].as_array_mut().unwrap().push(size);
    put(&proof, &p);
    let o = kilnctl(&t, &with_client_offline(&a, &proof, &game).iter().map(String::as_str).collect::<Vec<_>>());
    assert_eq!(o.status.code(), Some(1), "{}", text(&o));
    assert!(text(&o).contains("client-local"), "{}", text(&o));
    let rec = client_record(&t);
    assert_eq!(rec["verified"], false);
    assert_eq!(rec["rows"]["gadgets.size"], "ok", "the shared row stays the mirror's: {rec}");
    assert!(rec.get("provenance").is_none_or(|v| v.get("gadgets.size").is_none()), "{rec}");
    let _ = std::fs::remove_dir_all(&t);
}

/// review-cl: a successful byte round trip does not prove a field's effect in the game. The common reason must survive
/// the offline judge, client mirror and record serialization (difficultyUi's unused lists and fog's overwritten height values).
#[test]
fn common_unproven_rows_stay_unproven_in_the_client_offline_record() {
    let t = scratch("client-offline-common-unproven");
    let (tree, a) = mirror_setup(&t);
    let path = tree.join("regmap/common/gadgets.json");
    let mut common: Value = serde_json::from_str(&std::fs::read_to_string(&path).unwrap()).unwrap();
    let reason = "no effective reader is known on this build";
    common["rows"]["cap"]["state"] = json!("unproven");
    common["rows"]["cap"]["reason"] = json!(reason);
    put(&path, &common);
    let server_path = t.join("inputs/server-record.json");
    let mut server: Value = serde_json::from_str(&std::fs::read_to_string(&server_path).unwrap()).unwrap();
    server["regmapDigest"] = json!(digest(&tree));
    put(&server_path, &server);
    let (game, id) = archive(&t);
    let (proof, _) = client_offline_proof(&t, &tree, &id);
    let o = kilnctl(&t, &with_client_offline(&a, &proof, &game).iter().map(String::as_str).collect::<Vec<_>>());
    assert!(o.status.success(), "{}", text(&o));
    let rec = client_record(&t);
    assert_eq!(rec["verified"], true, "{rec}");
    assert_eq!(rec["rows"]["gadgets.cap"], "unproven", "{rec}");
    assert_eq!(rec["reasons"]["gadgets.cap"], reason, "{rec}");
    assert!(rec.get("provenance").is_none_or(|v| v.get("gadgets.cap").is_none()), "{rec}");
    assert_eq!(rec["rows"]["gadgets.size"], "ok", "the shared row is unchanged: {rec}");
    let _ = std::fs::remove_dir_all(&t);
}

#[test]
fn client_offline_outputs_inside_the_game_folder_are_refused_before_writing() {
    let t = scratch("client-offline-game-output");
    let (tree, a) = mirror_setup(&t);
    let (game, id) = archive(&t);
    let (proof, _) = client_offline_proof(&t, &tree, &id);
    let mut a = with_client_offline(&a, &proof, &game);
    let out = game.join("copies");
    let i = a.iter().position(|x| x == "--out").unwrap();
    a[i + 1] = out.to_string_lossy().into_owned();
    let o = kilnctl(&t, &a.iter().map(String::as_str).collect::<Vec<_>>());
    assert!(!out.exists(), "the game folder must remain read-only: {}", text(&o));
    assert!(!o.status.success(), "{}", text(&o));
    assert!(text(&o).contains("read-only"), "{}", text(&o));
    let _ = std::fs::remove_dir_all(&t);
}

/// client-only step 3: a client offline proof is tied to the exact client exe, regmap/common and archive (the `.bak` pair a loader
/// kept: the game's own); one of another refuses it, and its rows stay unproven.
#[test]
fn a_client_offline_proof_of_another_identity_is_refused() {
    let t = scratch("client-offline-identity");
    let (tree, a) = mirror_setup(&t);
    let (game, id) = archive(&t);
    type Change = fn(&mut Value);
    let cases: Vec<(Change, &str)> = vec![
        (|p| p["archive"]["resourcesSha256"] = json!("00".repeat(32)), "archive"),
        (|p| p["archive"]["backup"] = json!(false), "archive"),
        (|p| p["exeSha256"] = json!("dd".repeat(32)), "client exe"),
        (|p| p["regmapDigest"] = json!("ee".repeat(32)), "regmap/common"),
        (|p| p["side"] = json!("server"), "client's"),
        (|p| p["reflSha256"] = json!("ff".repeat(32)), "reflection dump"),
        (|p| { p.as_object_mut().unwrap().remove("reflSha256"); }, "reflection dump"),
    ];
    for (change, word) in cases {
        let (proof, mut p) = client_offline_proof(&t, &tree, &id);
        change(&mut p);
        put(&proof, &p);
        let o = kilnctl(&t, &with_client_offline(&a, &proof, &game).iter().map(String::as_str).collect::<Vec<_>>());
        assert_eq!(o.status.code(), Some(1), "{word}: {}", text(&o));
        assert!(text(&o).contains(word), "{word}: {}", text(&o));
        let rec = client_record(&t);
        assert_eq!((rec["verified"].clone(), rec["rows"]["gadgets.cap"].clone()), (json!(false), json!("unproven")), "{word}: {rec}");
        assert!(rec.get("provenance").is_none(), "{word}: {rec}");
    }
    // the archive the proof read must be given (kilnctl hashes it itself)
    let (proof, _) = client_offline_proof(&t, &tree, &id);
    let mut no_archive = a.clone();
    no_archive.extend(["--client-offline".into(), proof.to_string_lossy().into_owned()]);
    let o = kilnctl(&t, &no_archive.iter().map(String::as_str).collect::<Vec<_>>());
    assert_ne!(o.status.code(), Some(0), "{}", text(&o));
    assert!(text(&o).contains("--archive"), "{}", text(&o));
    // the game folder is only read
    assert_eq!(std::fs::read_to_string(game.join("test.kfc")).unwrap(), "patched index");
    let _ = std::fs::remove_dir_all(&t);
}

/// client-only step 3: a write that changed bytes outside the field's own members, or did not write the base's bytes back, is a
/// failed sample: the row is changed, never ok.
#[test]
fn a_client_offline_byte_preservation_failure_is_refused() {
    let t = scratch("client-offline-bytes");
    let (tree, a) = mirror_setup(&t);
    let (game, id) = archive(&t);
    type Change = fn(&mut Value);
    let cases: Vec<(Change, &str)> = vec![
        (|s| s["touched"] = json!([[6, 2], [16, 1]]), "outside"),
        (|s| s["touched"] = json!([[2, 4]]), "outside"),
        (|s| s["allowed"] = json!([]), "outside"),
        (|s| { s["reverted"] = json!(false); s["bytesAfter"] = json!("01".repeat(32)); }, "revert"),
        (|s| s["provenance"] = json!("lab"), "client-offline"),
    ];
    for (change, word) in cases {
        let (proof, mut p) = client_offline_proof(&t, &tree, &id);
        change(&mut p["samples"][0]);
        put(&proof, &p);
        let o = kilnctl(&t, &with_client_offline(&a, &proof, &game).iter().map(String::as_str).collect::<Vec<_>>());
        let rec = client_record(&t);
        assert_eq!(rec["rows"]["gadgets.cap"], "changed", "{word}: {rec}\n{}", text(&o));
        assert!(rec.get("provenance").is_none(), "{word}: {rec}");
        let report = std::fs::read_to_string(t.join("out/report.txt")).unwrap();
        assert!(report.contains(word), "{word}: {report}");
    }
    let _ = std::fs::remove_dir_all(&t);
}

/// client-only step 3 (F1): the mirror's tree with gadgets.unlock, recipes.unlock's shape: a client-local live enum field whose
/// conversion (unlock, onto the entry's knowledge requirement) is lifted out of its live binder (registry/live_conv.h).
fn with_unlock(t: &Path, tree: &Path, conv: &str) {
    let read = |p: &Path| -> Value { serde_json::from_str(&std::fs::read_to_string(p).unwrap()).unwrap() };
    let rm = tree.join("regmap/common/gadgets.json");
    let mut m = read(&rm);
    m["rows"]["unlock"] = json!({"paths": ["knowledgeRequirement"], "conv": conv, "read": "now", "backend": "live", "clientNeeds": true});
    put(&rm, &m);
    let sc = tree.join("schema/registry/gadgets.json");
    let mut s = read(&sc);
    s["fields"]["unlock"] = json!({"type": "enum", "values": ["game", "always"], "applies": "now", "side": "client", "joinedClient": "localOnly"});
    put(&sc, &s);
    let i = t.join("inputs");
    let mut server = read(&i.join("server-record.json"));
    server["regmapDigest"] = json!(digest(tree));
    put(&i.join("server-record.json"), &server);
    let mut client = read(&i.join("client-record.json"));
    client["rows"]["gadgets.unlock"] = json!("ok");
    put(&i.join("client-record.json"), &client);
}

fn unlock_sample(extra: Value) -> Value {
    let b = "cd".repeat(32);
    let mut s = json!({"field": "gadgets.unlock", "entry": "game:a", "element": null, "provenance": "client-offline", "backend": "live",
                       "read": "game", "probe": "always", "readBack": "always", "rawBefore": [{"kind": 1, "item": 4660}],
                       "rawAfter": [{"kind": 0, "item": 0}], "reverted": true, "bytesBefore": b, "bytesAfter": b,
                       "allowed": [[40, 12]], "touched": [[40, 1], [44, 2]]});
    for (k, v) in extra.as_object().unwrap() {
        s[k] = v.clone();
    }
    s
}

/// client-only step 3 (F1): a recipes.unlock-shaped row (client-local, live, conv unlock) is proven ok offline through its lifted
/// conversion, provenance client-offline; a live sample that changed bytes outside the requirement is refused (changed).
#[test]
fn a_client_local_live_unlock_row_is_proven_offline() {
    let t = scratch("client-offline-live");
    let (tree, a) = mirror_setup(&t);
    with_unlock(&t, &tree, "unlock");
    let (game, id) = archive(&t);
    let (proof, mut p) = client_offline_proof(&t, &tree, &id);
    p["samples"].as_array_mut().unwrap().push(unlock_sample(json!({})));
    put(&proof, &p);
    let o = kilnctl(&t, &with_client_offline(&a, &proof, &game).iter().map(String::as_str).collect::<Vec<_>>());
    assert!(o.status.success(), "{}", text(&o));
    let rec = client_record(&t);
    assert_eq!(rec["rows"]["gadgets.unlock"], "ok", "{rec}");
    assert_eq!(rec["provenance"], json!({"gadgets.cap": "client-offline", "gadgets.unlock": "client-offline"}), "{rec}");
    assert!(rec["proof"].as_str().unwrap().contains("client offline 2/2"), "{rec}");
    p["samples"][1] = unlock_sample(json!({"touched": [[40, 1], [60, 4]]}));
    put(&proof, &p);
    let o = kilnctl(&t, &with_client_offline(&a, &proof, &game).iter().map(String::as_str).collect::<Vec<_>>());
    let rec = client_record(&t);
    assert_eq!(rec["rows"]["gadgets.unlock"], "changed", "{rec}\n{}", text(&o));
    assert!(rec.get("provenance").is_none_or(|v| v.get("gadgets.unlock").is_none()), "{rec}");
    assert!(std::fs::read_to_string(t.join("out/report.txt")).unwrap().contains("outside"));
    let _ = std::fs::remove_dir_all(&t);
}

/// client-only step 3 (F1): a client-local live row whose conversion is not lifted for the offline proof stays unproven with
/// that reason, and a proof's sample of it is refused (the proof covers no such row).
#[test]
fn a_client_local_live_row_without_a_lifted_conversion_stays_unproven() {
    let t = scratch("client-offline-unlifted");
    let (tree, a) = mirror_setup(&t);
    with_unlock(&t, &tree, "flag");
    let o = kilnctl(&t, &a.iter().map(String::as_str).collect::<Vec<_>>());
    assert!(o.status.success(), "{}", text(&o));
    let rec = client_record(&t);
    assert_eq!(rec["rows"]["gadgets.unlock"], "unproven", "{rec}");
    assert!(rec["reasons"]["gadgets.unlock"].as_str().is_some_and(|r| r.contains("flag") && r.contains("lifted")), "{rec}");
    let (game, id) = archive(&t);
    let (proof, mut p) = client_offline_proof(&t, &tree, &id);
    p["samples"].as_array_mut().unwrap().push(unlock_sample(json!({})));
    put(&proof, &p);
    let o = kilnctl(&t, &with_client_offline(&a, &proof, &game).iter().map(String::as_str).collect::<Vec<_>>());
    assert_eq!(o.status.code(), Some(1), "{}", text(&o));
    assert!(text(&o).contains("gadgets.unlock"), "{}", text(&o));
    let _ = std::fs::remove_dir_all(&t);
}

/// The maintainers' guide names the command, the maintainer folder, the statuses and both lab file contracts.
#[test]
fn the_docs_describe_regproof_and_its_contracts() {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../..");
    let read = |p: &str| std::fs::read_to_string(root.join(p)).unwrap();
    let check = |file: &str, words: &[&str]| {
        let text = read(file);
        for w in words {
            assert!(text.contains(w), "{file} does not mention {w:?}");
        }
    };
    check("docs/kiln/kilnctl.md", &["`regproof", "KILN_REGMAP_IDS", "registry-roundtrip", "registry-values", "--accept", "--first-build",
                                    "regmap-ids", "regproof/<name>", "--replace", "harvested/"]);
    check("docs/kiln/sigport.md", &["kilnctl regproof", "registry proof", "unproven", "boot generation", "content/registry/proof", "--replace",
                                    "green gate", "verified regmap record"]);
    check("regmap/README.md", &["kilnctl regproof", "KILN_REGMAP_IDS", "registry-roundtrip", "registry-values", "unproven", "\"reasons\"",
                                "rawBefore", "bytesBefore", "\"base\"", "content/registry/proof", "regmapDigest", "harvested/", "removal history"]);
}

/// An exact-layout carry is not a lab: reads may carry, layout-dependent writes must wait for new evidence.
#[test]
fn static_carry_keeps_writes_held() {
    let t = scratch("static-carry");
    let (tree, _) = setup(&t);
    let source = tree.join(format!("regmap/server/{OLD}.json"));
    let mut r: Value = serde_json::from_slice(&std::fs::read(&source).unwrap()).unwrap();
    r["regmapDigest"] = json!(digest(&tree));
    r["provenBy"] = json!("lab");
    r["layouts"] = json!({"demo::Gadget": "0x00000007"});
    put(&source, &r);
    let out = t.join("carry");
    let i = t.join("inputs");
    let o = kilnctl(&t, &["regproof", "--tree", tree.to_str().unwrap(), "--carry-from", source.to_str().unwrap(),
        "--old-refl", i.join("refl-old.json").to_str().unwrap(), "--new-refl", i.join("refl-new.json").to_str().unwrap(),
        "--record", i.join("record.json").to_str().unwrap(), "--out", out.to_str().unwrap()]);
    assert!(o.status.success(), "{}", text(&o));
    let r: Value = serde_json::from_slice(&std::fs::read(out.join(format!("regmap-server-{NEW}.json"))).unwrap()).unwrap();
    assert_eq!(r["verified"], true);
    assert_eq!(r["provenBy"], "carry");
    assert_eq!(r["rows"]["gadgets.label"], "ok");
    for q in ["gadgets.size", "gadgets.cap"] {
        assert_eq!(r["rows"][q], "unproven");
        assert!(r["reasons"][q].as_str().unwrap().contains("lab"));
    }
    let p: Value = serde_json::from_slice(&std::fs::read(out.join("proof.json")).unwrap()).unwrap();
    assert_eq!(p["refl"]["rows"]["gadgets.label"]["status"], "carried");
    assert!(r["proof"].as_str().unwrap().contains(OLD));
    assert!(r["proof"].as_str().unwrap().contains("0x00000007"));
    std::fs::remove_dir_all(t).unwrap();
}

#[test]
fn carried_writes_still_need_fresh_successful_lab_samples() {
    let t = scratch("carry-lab");
    let (tree, data) = setup(&t);
    let source = tree.join(format!("regmap/server/{OLD}.json"));
    let mut r: Value = serde_json::from_slice(&std::fs::read(&source).unwrap()).unwrap();
    r["regmapDigest"] = json!(digest(&tree));
    r["provenBy"] = json!("lab");
    r["layouts"] = json!({"demo::Gadget": "0x00000007"});
    put(&source, &r);
    for (name, corrupt) in [("good", false), ("bad", true)] {
        if corrupt {
            let path = data.join("content/registry/proof/boot.json");
            let mut suite: Value = serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
            suite["samples"][0]["readBack"] = json!(99);
            put(&path, &suite);
        }
        let out = t.join(name);
        let mut a = args(&t, &tree, &data, &out);
        a.extend(["--carry-from".into(), source.to_string_lossy().into_owned()]);
        let o = kilnctl(&t, &a.iter().map(String::as_str).collect::<Vec<_>>());
        assert!(o.status.success(), "{}", text(&o));
        let p: Value = serde_json::from_slice(&std::fs::read(out.join("proof.json")).unwrap()).unwrap();
        assert_eq!(p["refl"]["rows"]["gadgets.cap"]["status"], "carried");
        assert_eq!(p["rows"]["gadgets.cap"]["state"], if corrupt { "changed" } else { "ok" });
    }
    std::fs::remove_dir_all(t).unwrap();
}
