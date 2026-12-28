// Tests of the pack analysis (check.rs).
use super::*;
use crate::hash::Record;
use serde_json::json;
use std::io::Write;

struct Mod {
    kind: &'static str,
    id: String,
    files: Vec<(String, Vec<u8>)>,
}

fn kiln(id: &str, extra: &[(&str, &[u8])], manifest: Value) -> Mod {
    let mut m = json!({"id": id, "name": id, "version": "1.0.0", "apiVersion": "0.2", "side": "both", "clients": "mod", "authors": ["Someone"]});
    if let (Some(o), Some(e)) = (m.as_object_mut(), manifest.as_object()) {
        o.extend(e.clone());
    }
    let mut files = vec![("kiln.mod.json".to_string(), serde_json::to_vec(&m).unwrap())];
    files.extend(extra.iter().map(|(n, b)| (n.to_string(), b.to_vec())));
    Mod { kind: "kiln", id: id.into(), files }
}

fn hash_of(m: &Mod) -> String {
    let recs = m.files.iter().map(|(p, b)| Record { path: p.clone(), size: b.len() as u64, sha256: crate::hash::sha256_hex(b) });
    if m.kind == "plugin" { crate::hash::sha256_hex(&m.files[0].1) } else { crate::hash::of_mod_records(ModKind::parse(m.kind).unwrap(), recs).unwrap() }
}

fn path_of(m: &Mod) -> String {
    if m.kind == "plugin" { format!("mods/plugin/{}", m.files[0].0) } else { format!("mods/{}/{}", m.kind, m.id) }
}

fn index(mods: &[&Mod], layer: Option<&Mod>, extra: Value) -> Value {
    let version = |m: &Mod| m.files.iter().find(|(name, _)| name == "kiln.mod.json")
        .and_then(|(_, bytes)| serde_json::from_slice::<Value>(bytes).ok())
        .and_then(|v| v.get("version").cloned()).unwrap_or_else(|| json!("1.0.0"));
    let mut ix = json!({
        "format": 2, "kind": "pack", "id": "test-pack", "name": "Test pack", "version": "1.0.0", "game": {"builds": [1]},
        "mods": mods.iter().map(|m| json!({"kind": m.kind, "id": m.id, "version": version(m), "path": path_of(m), "hash": hash_of(m), "dep": "required"})).collect::<Vec<_>>(),
        "order": {"kiln": mods.iter().filter(|m| m.kind == "kiln").map(|m| m.id.clone()).chain(layer.map(|l| l.id.clone())).collect::<Vec<_>>()},
    });
    if let Some(l) = layer {
        ix["layer"] = json!({"id": l.id, "version": "1.0.0", "path": "layer", "hash": hash_of(l)});
    }
    if let (Some(o), Some(e)) = (ix.as_object_mut(), extra.as_object()) {
        o.extend(e.clone());
    }
    ix
}

fn zip_of(path: &Path, entries: &[(String, Vec<u8>)]) {
    let mut w = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
    let o = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
    for (n, b) in entries {
        w.start_file(n.as_str(), o).unwrap();
        w.write_all(b).unwrap();
    }
    w.finish().unwrap();
}

fn whole(path: &Path, ix: &Value, mods: &[&Mod], layer: Option<&Mod>, more: &[(String, Vec<u8>)]) {
    let mut e = vec![("kiln-modpack.json".to_string(), serde_json::to_vec(ix).unwrap())];
    for m in mods {
        for (n, b) in &m.files {
            e.push((if m.kind == "plugin" { path_of(m) } else { format!("{}/{n}", path_of(m)) }, b.clone()));
        }
    }
    if let Some(l) = layer {
        e.extend(l.files.iter().map(|(n, b)| (format!("layer/{n}"), b.clone())));
    }
    e.extend(more.iter().cloned());
    zip_of(path, &e);
}

fn tmp(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("kiln-check-{tag}-{}-{}", std::process::id(), crate::hash::hex(&crate::util::random_bytes::<4>().unwrap())));
    std::fs::create_dir_all(&d).unwrap();
    d
}

fn opts(work: &Path) -> CheckOptions {
    let mut o = CheckOptions { work: Some(work.to_path_buf()), ..Default::default() };
    o.lint.no_catalog = true;
    o
}

fn codes(r: &CheckReport, level: Level) -> Vec<String> {
    r.findings.iter().filter(|f| f.level == level).map(|f| f.code.clone()).collect()
}

fn content(v: Value) -> Vec<u8> {
    serde_json::to_vec(&v).unwrap()
}

#[test]
fn a_good_pack_is_ok_with_its_conflicts_code_notes_and_credits() {
    let d = tmp("good");
    let a = kiln("big-stacks", &[("content/items.json", &content(json!({"format": 1, "items": {"Material_T1_Twigs": {"maxStackSize": 1000}}})))],
                 json!({"updates": {"provider": "github", "repository": "someone/big-stacks"}}));
    let b = kiln("kiln-auto-loot", &[("KilnAutoLoot.dll", &crate::pe::build_test_import_dll(&[("mscoree.dll", &["_CorDllMain"])], true))],
                 json!({"entryAssembly": "KilnAutoLoot.dll", "advanced": true}));
    let layer = kiln("pack.test-pack", &[("content/pack.json", &content(json!({"format": 1, "items": {"material_t1_twigs": {"maxStackSize": 600}}})))],
                     json!({"loadAfter": ["big-stacks", "kiln-auto-loot"]}));
    let ix = index(&[&a, &b], Some(&layer), json!({}));
    let p = d.join("p.kilnpack");
    whole(&p, &ix, &[&a, &b], Some(&layer), &[]);
    let mut o = opts(&d);
    o.own = Some(OwnMods { author: "frostdev".into(), mods: vec![OwnMod { kind: "kiln".into(), id: "kiln-auto-loot".into(), source: "https://github.com/frostdev-ops/kiln-auto-loot".into(), kdh1: vec![hash_of(&b)] }] });
    let r = check(Input::Pack(&p), &o).unwrap();
    assert!(r.ok, "{:#?}", r.findings);
    assert!(r.complete);
    assert_eq!(r.pack.as_ref().map(|p| p.id.as_str()), Some("test-pack"));
    assert_eq!(r.conflicts.len(), 1, "{:?}", r.conflicts);
    assert_eq!(r.conflicts[0].later.mod_id, "pack.test-pack");
    assert!(codes(&r, Level::Warning).contains(&"KL701".to_string()));
    let auto = r.mods.iter().find(|m| m.id == "kiln-auto-loot").unwrap();
    assert_eq!(auto.code.managed, ["KilnAutoLoot.dll"]);
    assert!(auto.capabilities.advanced); // legacy metadata remains readable
    assert!(!r.findings.iter().any(|f| f.message.contains("advanced API")));
    let credit = |id: &str| r.credits.iter().find(|c| c.id == id).unwrap().clone();
    assert_eq!((credit("kiln-auto-loot").match_kind.as_str(), credit("kiln-auto-loot").confidence.as_str()), ("kiln", "certain"));
    assert_eq!(credit("big-stacks").match_kind, "github");
    assert_eq!(credit("big-stacks").source.as_deref(), Some("https://github.com/someone/big-stacks"));
    assert_eq!(credit("big-stacks").author.as_deref(), Some("Someone"));
    // machine-readable: the shape Crucible stores
    let v = serde_json::to_value(&r).unwrap();
    assert_eq!(v["kind"], "kiln.pack-check");
    assert_eq!(v["credits"][0]["match"], "github");
    assert!(v["findings"].as_array().unwrap().iter().all(|f| f["level"].is_string() && f["code"].is_string()));
    std::fs::remove_dir_all(&d).ok();
}

#[test]
fn unsafe_paths_hash_mismatches_and_unlisted_entries_are_errors() {
    let d = tmp("unsafe");
    let a = kiln("a", &[], json!({}));
    let ix = index(&[&a], None, json!({}));
    for (tag, more) in [
        ("traversal", vec![("mods/kiln/a/../../../evil.txt".to_string(), b"x".to_vec())]),
        ("absolute", vec![("/etc/evil".to_string(), b"x".to_vec())]),
        ("unlisted", vec![("mods/kiln/b/x.txt".to_string(), b"x".to_vec())]),
        ("extra-in-mod", vec![("mods/kiln/a/extra.txt".to_string(), b"x".to_vec())]),
    ] {
        let p = d.join(format!("{tag}.kilnpack"));
        whole(&p, &ix, &[&a], None, &more);
        let r = check(Input::Pack(&p), &opts(&d)).unwrap();
        assert!(!r.ok, "{tag}: {:?}", r.findings);
        assert!(!r.complete, "{tag}");
        assert_eq!(r.credits.len(), 1, "{tag}: identification from the index alone still runs");
    }
    assert!(!d.join("evil.txt").exists() && !std::path::Path::new("/etc/evil").exists());
    std::fs::remove_dir_all(&d).ok();
}

#[test]
fn a_zip_bomb_and_too_many_entries_are_refused() {
    let d = tmp("bomb");
    let a = kiln("a", &[], json!({}));
    // Refuse from the directory alone, without generating or inflating several GiB.
    let p = d.join("bomb.kilnpack");
    {
        let ix = index(&[&a], None, json!({}));
        let mut w = zip::ZipWriter::new(std::fs::File::create(&p).unwrap());
        let o = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated).large_file(true);
        w.start_file("kiln-modpack.json", o).unwrap();
        w.write_all(&serde_json::to_vec(&ix).unwrap()).unwrap();
        w.start_file("mods/kiln/a/kiln.mod.json", o).unwrap();
        w.write_all(&a.files[0].1).unwrap();
        w.start_file("mods/kiln/a/zeros.bin", o).unwrap();
        w.write_all(b"x").unwrap();
        w.start_file("mods/kiln/a/more.bin", o).unwrap();
        w.write_all(b"y").unwrap();
        w.finish().unwrap();
        let mut bytes = std::fs::read(&p).unwrap();
        let entries: Vec<_> = bytes.windows(4).enumerate().filter(|(_, x)| *x == b"PK\x01\x02").map(|(i, _)| i).collect();
        for i in &entries[2..] {
            bytes[i + 24..i + 28].copy_from_slice(&(3u32 << 30).to_le_bytes());
        }
        std::fs::write(&p, bytes).unwrap();
    }
    assert!(std::fs::metadata(&p).unwrap().len() < 4 << 20);
    let r = check(Input::Pack(&p), &opts(&d)).unwrap();
    assert!(!r.ok);
    assert!(r.findings.iter().any(|f| f.message.contains("4096 MiB")), "{:?}", r.findings);
    std::fs::remove_file(&p).ok();
    // more entries than a pack may have: refused from the end record, before the zip's table is built
    let many = d.join("many.kilnpack");
    {
        let mut w = zip::ZipWriter::new(std::fs::File::create(&many).unwrap());
        let o = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        for i in 0..(MAX_ENTRIES + 1) {
            w.start_file(format!("mods/kiln/a/{i}"), o).unwrap();
        }
        w.finish().unwrap();
    }
    assert_eq!(claimed_entries(&many), Some(MAX_ENTRIES as u64 + 1));
    let r = check(Input::Pack(&many), &opts(&d)).unwrap();
    assert!(!r.ok);
    assert!(r.findings.iter().any(|f| f.code == "zip" && f.message.contains("entries")), "{:?}", r.findings);
    std::fs::remove_dir_all(&d).ok();
}

/// The launcher's own reads of a pack a player opens (the format peek, the install and verify read, a server's drop) use
/// the check's entry guard before the zip crate builds its table: the hostile shapes above (more entries than a pack may
/// have behind a stray end record that claims 1, or an end record marked for zip64) are refused with a plain message,
/// and so is a bare end record that claims too many, which has no table to build (without the guard it was "no zip").
#[test]
fn the_install_read_refuses_too_many_entries_from_the_end_record() {
    let d = tmp("install-many");
    let refused = |p: &Path| {
        let reads = [pack::peek_format(p).map(|_| ()), pack::read(p, None, None).map(|_| ()), pack::peek_parts(p).map(|_| ())];
        for r in reads {
            let e = r.unwrap_err();
            assert_eq!(e.code, ErrorCode::Refused, "{e:?}");
            assert!(e.message.ends_with(&format!("more than {MAX_ENTRIES} entries, more than a pack may hold")), "{}", e.message);
        }
    };
    let many = d.join("many.kilnpack");
    {
        let mut w = zip::ZipWriter::new(std::fs::File::create(&many).unwrap());
        let o = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        for i in 0..(MAX_ENTRIES + 1) {
            w.start_file(format!("mods/kiln/a/{i}"), o).unwrap();
        }
        w.finish().unwrap();
    }
    let real = std::fs::read(&many).unwrap();
    refused(&many);
    // a stray end record after the real one claims 1 entry
    let mut bytes = real.clone();
    bytes.extend_from_slice(b"PK\x05\x06\0\0\0\0\x01\0\x01\0\0\0\0\0\0\0\0\0\xff\xff");
    std::fs::write(&many, &bytes).unwrap();
    assert_eq!(claimed_entries(&many), Some(MAX_ENTRIES as u64 + 1));
    refused(&many);
    // the real end record marked for zip64 (its counts at 0xffff): the central headers are counted
    let mut bytes = real.clone();
    let end = bytes.len() - 22;
    assert_eq!(&bytes[end..end + 4], b"PK\x05\x06");
    bytes[end + 8..end + 12].copy_from_slice(&[0xff; 4]);
    std::fs::write(&many, &bytes).unwrap();
    refused(&many);
    // an end record alone that claims one entry more than a pack may hold: refused before any table is read
    let mut bare = b"PK\x05\x06\0\0\0\0".to_vec();
    let n = u16::try_from(MAX_ENTRIES + 1).unwrap().to_le_bytes();
    bare.extend_from_slice(&[n[0], n[1], n[0], n[1], 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
    assert_eq!(bare.len(), 22);
    std::fs::write(&many, &bare).unwrap();
    assert!(zip::ZipArchive::new(std::fs::File::open(&many).unwrap()).is_err(), "no zip the crate reads");
    refused(&many);
    std::fs::remove_dir_all(&d).ok();
}

#[test]
fn blocked_hashes_secrets_and_missing_dependencies_are_errors() {
    let d = tmp("block");
    let a = kiln("a", &[], json!({"dependencies": [{"id": "not-in-pack", "version": ">=1.0.0"}]}));
    // built at run time: a webhook-shaped literal in the source trips push protection
    let secret = format!(r#"{{"webhook": "https://discord.com/api/{}/123456789012345678/{}"}}"#, "webhooks", "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJ".repeat(1)).into_bytes();
    let ix = index(&[&a], None, json!({"overrides": [{"path": "a.json", "mode": "merge-patch", "side": "both", "sha256": crate::hash::sha256_hex(&secret), "size": secret.len()}]}));
    let p = d.join("p.kilnpack");
    whole(&p, &ix, &[&a], None, &[("overrides/a.json".to_string(), secret)]);
    let mut o = opts(&d);
    o.blocked.insert(hash_of(&a).to_ascii_lowercase());
    let r = check(Input::Pack(&p), &o).unwrap();
    let errors = codes(&r, Level::Error);
    assert!(errors.contains(&"blocked".to_string()), "{:?}", r.findings);
    assert!(errors.contains(&"secret".to_string()), "{:?}", r.findings);
    assert!(errors.contains(&"resolve".to_string()), "{:?}", r.findings);
    assert!(r.mods[0].blocked);
    assert_eq!(CheckOptions::read_blocklist(&json!({"blocked": [{"sha256": "AB"}]})), BTreeSet::from(["ab".to_string()]));
    assert_eq!(CheckOptions::read_blocklist(&json!(["kdh1:X"])), BTreeSet::from(["kdh1:x".to_string()]));
    std::fs::remove_dir_all(&d).ok();
}

#[test]
fn native_code_that_touches_the_network_or_starts_programs_is_a_warning_not_an_error() {
    let d = tmp("native");
    let dll = crate::pe::build_test_import_dll(&[("WS2_32.dll", &["connect"]), ("KERNEL32.dll", &["CreateProcessW", "GetTickCount"]), ("ADVAPI32.dll", &["RegSetValueExW"])], false);
    let plugin = Mod { kind: "plugin", id: "spy".into(), files: vec![("spy.dll".into(), dll)] };
    let ix = index(&[&plugin], None, json!({}));
    let p = d.join("p.kilnpack");
    whole(&p, &ix, &[&plugin], None, &[]);
    let r = check(Input::Pack(&p), &opts(&d)).unwrap();
    assert!(r.ok, "{:?}", r.findings);
    let w = codes(&r, Level::Warning);
    for c in ["code-network", "code-process", "code-registry"] {
        assert!(w.contains(&c.to_string()), "{c}: {:?}", r.findings);
    }
    assert_eq!(r.mods[0].code.native, ["spy.dll"]);
    assert!(r.findings.iter().any(|f| f.message.contains("ws2_32.dll")));
    std::fs::remove_dir_all(&d).ok();
}

/// Crucible's stored form: each archive by its sha256, assembled and checked like a whole pack.
#[test]
fn the_stored_form_is_assembled_and_checked() {
    let d = tmp("stored");
    let files = d.join("files");
    std::fs::create_dir_all(&files).unwrap();
    let a = kiln("a", &[("content/x.json", &content(json!({"items": {"X": {"weight": 1}}})))], json!({}));
    let layer = kiln("pack.test-pack", &[("content/y.json", &content(json!({"items": {"X": {"weight": 2}}})))], json!({"loadAfter": ["a"]}));
    let store = |m: &Mod| -> Value {
        let tmpz = files.join("tmp.zip");
        zip_of(&tmpz, &m.files);
        let (sha, size) = crate::hash::sha256_file(&tmpz).unwrap();
        std::fs::rename(&tmpz, files.join(&sha)).unwrap();
        json!({"sha256": sha, "size": size})
    };
    let ov = br#"{"range": 5}"#.to_vec();
    let ov_sha = crate::hash::sha256_hex(&ov);
    std::fs::write(files.join(&ov_sha), &ov).unwrap();
    let mut ix = index(&[&a], Some(&layer), json!({"overrides": [{"path": "a.json", "mode": "merge-patch", "side": "both", "sha256": ov_sha, "size": ov.len()}]}));
    ix["mods"][0]["file"] = store(&a);
    ix["layer"]["file"] = store(&layer);
    let ixp = d.join("index.json");
    std::fs::write(&ixp, serde_json::to_vec(&ix).unwrap()).unwrap();
    let r = check(Input::Stored { index: &ixp, files: &files }, &opts(&d)).unwrap();
    assert!(r.ok && r.complete, "{:?}", r.findings);
    assert_eq!(r.conflicts.len(), 1);
    assert_eq!(r.pack.as_ref().unwrap().sha256, None);
    // a file whose bytes are not what the index says; a missing one; a sha256 that is a path
    let mut bad = ix.clone();
    bad["mods"][0]["file"]["sha256"] = json!(ov_sha);
    bad["mods"][0]["file"]["size"] = json!(ov.len());
    std::fs::write(&ixp, serde_json::to_vec(&bad).unwrap()).unwrap();
    let r = check(Input::Stored { index: &ixp, files: &files }, &opts(&d)).unwrap();
    assert!(!r.ok, "a valid file that is not the mod's archive: {:?}", r.findings);
    for (sha, code) in [("0".repeat(64), "missing-file"), ("../../../../etc/passwd".to_string(), "index")] {
        let mut bad = ix.clone();
        bad["mods"][0]["file"]["sha256"] = json!(sha);
        std::fs::write(&ixp, serde_json::to_vec(&bad).unwrap()).unwrap();
        let r = check(Input::Stored { index: &ixp, files: &files }, &opts(&d)).unwrap();
        assert!(codes(&r, Level::Error).contains(&code.to_string()), "{sha}: {:?}", r.findings);
    }
    // an archive with a traversal entry: refused by the same rules as a whole pack
    let evil = files.join("evil.zip");
    zip_of(&evil, &[("kiln.mod.json".into(), a.files[0].1.clone()), ("../../escape.txt".into(), b"x".to_vec())]);
    let (sha, size) = crate::hash::sha256_file(&evil).unwrap();
    std::fs::rename(&evil, files.join(&sha)).unwrap();
    let mut bad = ix.clone();
    bad["mods"][0]["file"] = json!({"sha256": sha, "size": size});
    std::fs::write(&ixp, serde_json::to_vec(&bad).unwrap()).unwrap();
    let r = check(Input::Stored { index: &ixp, files: &files }, &opts(&d)).unwrap();
    assert!(!r.ok, "{:?}", r.findings);
    assert!(!d.join("escape.txt").exists());
    std::fs::remove_dir_all(&d).ok();
}

/// Since 0.2.0-dev.33.31 the game leaves one broken block out and loads the mod's other blocks, and `kiln lint` calls
/// such a block an error (KL314, KL327). The pack check warns: it must not refuse what the game only leaves a block out of.
/// A file the lint refuses for itself is an error as before.
#[test]
fn a_layer_block_the_game_would_leave_out_warns_and_does_not_refuse_the_pack() {
    let d = tmp("leftout");
    let a = kiln("a", &[("content/x.json", &content(json!({"format": 1, "items": {"X": {"weight": 1}}})))], json!({}));
    let gltf = content(json!({"asset": {"version": "2.0"}, "animations": [{"name": "Idle"}]}));
    let blocks = content(json!({"format": 1,
        "vfx": {"spark": {"light": {"radius": 2}}},
        "effects": {"good": {"vfx": "spark"}, "bad": {"vfx": "spork"}},
        "animations": {"fox-moves": {"clips": "models/fox.gltf", "idle": "Idle", "walk": "Wlak"}}}));
    let layered = |tag: &str, blocks: &[u8]| {
        let layer = kiln("pack.test-pack", &[("blocks/a.json", blocks), ("models/fox.gltf", &gltf)], json!({"loadAfter": ["a"]}));
        let p = d.join(format!("{tag}.kilnpack"));
        whole(&p, &index(&[&a], Some(&layer), json!({})), &[&a], Some(&layer), &[]);
        check(Input::Pack(&p), &opts(&d)).unwrap()
    };
    let r = layered("left-out", &blocks);
    assert!(r.ok && r.complete, "{:#?}", r.findings);
    for code in [crate::lint::codes::BLOCK_REF, crate::lint::codes::BLOCK_COOK] {
        assert!(codes(&r, Level::Warning).iter().any(|c| c == code), "{code}: {:#?}", r.findings);
    }
    let broken = layered("broken", &content(json!({"format": 1, "effects": {"bad": {"vfx": 5}}})));
    assert!(!broken.ok, "{:#?}", broken.findings);
    std::fs::remove_dir_all(&d).ok();
}

#[test]
fn identification_order_and_flags() {
    let mk = |id: &str, hash: &str, credit: Option<Value>| -> PackMod {
        let mut v = json!({"kind": "kiln", "id": id, "version": "1.0.0", "path": format!("mods/kiln/{id}"), "hash": hash, "dep": "required"});
        if let Some(c) = credit { v["credit"] = c; }
        serde_json::from_value(v).unwrap()
    };
    let ix: PackIndex = serde_json::from_value(json!({"format": 2, "kind": "pack", "id": "p", "name": "P", "version": "1.0.0", "mods": []})).unwrap();
    let ix = PackIndex { mods: vec![
        mk("seen", "kdh1:aa", Some(json!({"author": "Other", "source": "https://example.org/x"}))),
        mk("twice", "kdh1:bb", None),
        mk("nexus", "kdh1:cc", None),
        mk("mine", "kdh1:dd", Some(json!({"author": "Me", "source": "https://www.nexusmods.com/enshrouded/mods/42"}))),
        mk("nothing", "kdh1:ee", None),
    ], ..ix };
    let mut reports: Vec<ModReport> = ix.mods.iter().map(|m| ModReport { kind: m.kind, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone(), name: None,
        authors: vec![], url: None, license: None, updates: None, code: CodeScan::default(), capabilities: Capabilities::default(), blocked: false }).collect();
    reports[2].updates = Some(UpdatesSpec::Nexus { game_id: 5811, mod_id: 310, file_chain_id: "x".into() });
    reports[2].authors = vec!["NexusAuthor".into()];
    let o = CheckOptions { known: vec![
        KnownCredit { kdh1: "kdh1:aa".into(), author: "Author".into(), source: "https://github.com/a/seen".into() },
        KnownCredit { kdh1: "kdh1:bb".into(), author: "One".into(), source: "https://github.com/one/x".into() },
        KnownCredit { kdh1: "kdh1:bb".into(), author: "Two".into(), source: "https://github.com/two/x".into() },
    ], ..Default::default() };
    let c = identify(&ix, &reports, &o);
    assert_eq!((c[0].match_kind.as_str(), c[0].confidence.as_str()), ("crucible", "likely"));
    assert!(c[0].flag.as_deref().is_some_and(|f| f.contains("Other")), "the creator's credit differs: {:?}", c[0].flag);
    assert_eq!((c[1].match_kind.as_str(), c[1].confidence.as_str()), ("crucible", "conflict"));
    assert_eq!((c[2].match_kind.as_str(), c[2].nexus_mod_id, c[2].author.as_deref()), ("nexus", Some(310), Some("NexusAuthor")));
    assert_eq!((c[3].match_kind.as_str(), c[3].confidence.as_str(), c[3].nexus_mod_id), ("manual", "creator", Some(42)));
    assert_eq!((c[4].match_kind.as_str(), c[4].confidence.as_str(), c[4].author.clone()), ("manual", "none", None));
}

// ------------------------------------------------------------------------------------- packages inside a pack's mods

fn managed_dll() -> Vec<u8> {
    crate::pe::build_test_import_dll(&[("mscoree.dll", &["_CorDllMain"])], true)
}

/// A `.kiln` package of `m`'s files (zipped as `kiln pack` does: deflate, the files at the root).
fn package(m: &Mod, scratch: &Path) -> Vec<u8> {
    let at = scratch.join(format!("{}.kiln.tmp", m.id));
    zip_of(&at, &m.files);
    let b = std::fs::read(&at).unwrap();
    std::fs::remove_file(&at).ok();
    b
}

/// Crucible's packaged mod: the Library wrapper mod_package::stage makes (the package's kiln.mod.json, its
/// mod-icon.png if it has one, `<id>.kiln`) and the package's logical kdh1 (the index's contentHash).
fn wrapped(pkg: &Mod, bytes: Vec<u8>) -> (Mod, String) {
    let mut files: Vec<(String, Vec<u8>)> = pkg.files.iter().filter(|(n, _)| n == "kiln.mod.json" || n == "mod-icon.png").cloned().collect();
    files.push((format!("{}.kiln", pkg.id), bytes));
    (Mod { kind: "kiln", id: pkg.id.clone(), files }, hash_of(pkg))
}

/// Crucible's stored form of `mods` (each archive by its sha256 in `files`); `content` gives mods[i].contentHash.
fn stored(d: &Path, mods: &[&Mod], layer: Option<&Mod>, content: &[(usize, &str)]) -> (PathBuf, PathBuf) {
    let files = d.join("files");
    std::fs::create_dir_all(&files).unwrap();
    let store = |m: &Mod| -> Value {
        let tmpz = files.join("tmp.zip");
        zip_of(&tmpz, &m.files);
        let (sha, size) = crate::hash::sha256_file(&tmpz).unwrap();
        std::fs::rename(&tmpz, files.join(&sha)).unwrap();
        json!({"sha256": sha, "size": size})
    };
    let mut ix = index(mods, layer, json!({}));
    for (i, m) in mods.iter().enumerate() {
        ix["mods"][i]["file"] = store(m);
    }
    for (i, h) in content {
        ix["mods"][*i]["contentHash"] = json!(h);
    }
    if let Some(l) = layer {
        ix["layer"]["file"] = store(l);
    }
    let ixp = d.join("index.json");
    std::fs::write(&ixp, serde_json::to_vec(&ix).unwrap()).unwrap();
    (ixp, files)
}

fn mod_of<'a>(r: &'a CheckReport, id: &str) -> &'a ModReport {
    r.mods.iter().find(|m| m.id == id).unwrap()
}

fn package_findings(r: &CheckReport) -> Vec<&Finding> {
    r.findings.iter().filter(|f| f.code == "package").collect()
}

/// The three ways a mod's code reaches a pack: a folder mod, a bare `.kiln` uploaded as the mod (Crucible stores its
/// entries as the mod's archive), and Crucible's packaged mod (kiln.mod.json, mod-icon.png and a nested `<id>.kiln`).
/// The nested package is read through the launcher's reader and checked as Kiln.Host loads it: its code, its data
/// (conflicts with the layer), any other `.kiln` a folder mod carries.
#[test]
fn code_is_found_in_a_folder_mod_a_bare_package_and_a_nested_package() {
    let d = tmp("nested");
    let folder = kiln("folder-mod", &[("FolderMod.dll", &managed_dll())], json!({"entryAssembly": "FolderMod.dll"}));
    // a .kiln uploaded as the mod: Crucible stores the package's own entries as the mod's archive
    let bare = kiln("bare-mod", &[("BareMod.dll", &managed_dll())], json!({"entryAssembly": "BareMod.dll"}));
    let net_dll = crate::pe::build_test_import_dll(&[("WS2_32.dll", &["connect"])], false);
    let altars = kiln("altars", &[("Altars.dll", &managed_dll()), ("native/helper.dll", &net_dll), ("mod-icon.png", b"\x89PNG icon"),
        ("content/items.json", &content(json!({"items": {"X": {"weight": 1}}})))], json!({"entryAssembly": "Altars.dll"}));
    let (altars_w, altars_h) = wrapped(&altars, package(&altars, &d));
    let scripts = kiln("scripted", &[("scripts/main.lua", b"print(1)"), ("web/app.js", b"1")], json!({}));
    let (scripts_w, scripts_h) = wrapped(&scripts, package(&scripts, &d));
    // a folder mod that carries a package of its own (no contentHash: installed as a folder, its code is still code)
    let tool = kiln("tool", &[("Tool.dll", &managed_dll())], json!({}));
    let carrier = kiln("carrier", &[("extra/tool.kiln", &package(&tool, &d))], json!({}));
    let layer = kiln("pack.test-pack", &[("content/y.json", &content(json!({"items": {"X": {"weight": 2}}})))], json!({"loadAfter": ["altars"]}));
    let mods = [&folder, &bare, &altars_w, &scripts_w, &carrier];
    let content_hashes = [(2, altars_h.as_str()), (3, scripts_h.as_str())];
    let (ixp, files) = stored(&d, &mods, Some(&layer), &content_hashes);
    let check_stored = check(Input::Stored { index: &ixp, files: &files }, &opts(&d)).unwrap();
    // the same pack as one .kilnpack
    let mut ix = index(&mods, Some(&layer), json!({}));
    for (i, h) in content_hashes {
        ix["mods"][i]["contentHash"] = json!(h);
    }
    let p = d.join("p.kilnpack");
    whole(&p, &ix, &mods, Some(&layer), &[]);
    let check_whole = check(Input::Pack(&p), &opts(&d)).unwrap();
    for (what, r) in [("stored", &check_stored), ("whole", &check_whole)] {
        assert!(r.ok && r.complete, "{what}: {:#?}", r.findings);
        assert!(package_findings(r).is_empty(), "{what}: {:#?}", r.findings);
        assert_eq!(mod_of(r, "folder-mod").code.managed, ["FolderMod.dll"], "{what}");
        assert_eq!(mod_of(r, "bare-mod").code.managed, ["BareMod.dll"], "{what}");
        let a = mod_of(r, "altars");
        assert_eq!(a.code.managed, ["altars.kiln/Altars.dll"], "{what}");
        assert_eq!(a.code.native, ["altars.kiln/native/helper.dll"], "{what}");
        assert!(a.code.touches.contains("network"), "{what}: {:?}", a.code);
        assert!(r.findings.iter().any(|f| f.code == "code-network" && f.mod_id.as_deref() == Some("altars")), "{what}");
        let s = mod_of(r, "scripted");
        assert!(s.code.managed.is_empty() && s.code.native.is_empty(), "{what}: {:?}", s.code);
        assert_eq!(s.code.scripts, ["scripted.kiln/scripts/main.lua", "scripted.kiln/web/app.js"], "{what}");
        assert_eq!(mod_of(r, "carrier").code.managed, ["extra/tool.kiln/Tool.dll"], "{what}");
        // the package's data is the mod's: the layer's change of it is a conflict
        assert_eq!(r.conflicts.len(), 1, "{what}: {:?}", r.conflicts);
        assert_eq!((r.conflicts[0].earlier.mod_id.as_str(), r.conflicts[0].later.mod_id.as_str()), ("altars", "pack.test-pack"), "{what}");
        // the credits and the manifest facts come from the package's own manifest
        assert_eq!(a.authors, ["Someone"], "{what}");
    }
    std::fs::remove_dir_all(&d).ok();
}

/// A package that cannot be read, a hostile one and one inside a package are findings: nothing panics, nothing past the
/// pack's limits is inflated, and the rest of the pack is still checked.
#[test]
fn a_nested_package_that_cannot_be_read_is_a_finding_not_a_crash() {
    let d = tmp("nested-bad");
    let good = kiln("good", &[("Good.dll", &managed_dll())], json!({}));
    // garbage, a package whose bytes were damaged (its CRC fails) and one whose central directory declares 3 GiB entries
    let junk = kiln("junk", &[], json!({}));
    let (junk_w, junk_h) = wrapped(&junk, b"not a zip at all".to_vec());
    let cut = kiln("cut", &[("Cut.dll", &managed_dll())], json!({}));
    let mut cut_bytes = package(&cut, &d);
    // a byte of Cut.dll's compressed data (after its local header: 30 bytes, the name, the extra field)
    let lh = (0..cut_bytes.len() - 4).find(|&i| cut_bytes[i..i + 4] == *b"PK\x03\x04" && cut_bytes[i + 30..].starts_with(b"Cut.dll")).unwrap();
    let field = |at: usize| u16::from_le_bytes([cut_bytes[at], cut_bytes[at + 1]]) as usize;
    let data = lh + 30 + field(lh + 26) + field(lh + 28);
    cut_bytes[data + 5] ^= 0x5a;
    let (cut_w, cut_h) = wrapped(&cut, cut_bytes);
    let huge = kiln("huge", &[("Huge.dll", &managed_dll())], json!({}));
    let mut huge_bytes = package(&huge, &d);
    let cd = (0..huge_bytes.len() - 4).filter(|&i| huge_bytes[i..i + 4] == *b"PK\x01\x02").collect::<Vec<_>>();
    assert!(!cd.is_empty());
    for at in cd {
        huge_bytes[at + 24..at + 28].copy_from_slice(&(3u32 << 30).to_le_bytes());
    }
    let (huge_w, huge_h) = wrapped(&huge, huge_bytes);
    // a package inside a package: listed, never opened
    let inner = kiln("inner", &[("Inner.dll", &managed_dll())], json!({}));
    let outer = kiln("outer", &[("Outer.dll", &managed_dll()), ("inner.kiln", &package(&inner, &d))], json!({}));
    let (outer_w, outer_h) = wrapped(&outer, package(&outer, &d));
    // a folder mod's own .kiln file that is not a package: its code (if any) unchecked, a warning
    let blob = kiln("blob", &[("data/blob.kiln", b"opaque")], json!({}));
    let mods = [&good, &junk_w, &cut_w, &huge_w, &outer_w, &blob];
    let (ixp, files) = stored(&d, &mods, None, &[(1, junk_h.as_str()), (2, cut_h.as_str()), (3, huge_h.as_str()), (4, outer_h.as_str())]);
    let r = check(Input::Stored { index: &ixp, files: &files }, &opts(&d)).unwrap();
    assert!(r.complete, "the pack itself reads: {:#?}", r.findings);
    assert!(!r.ok);
    let finding = |id: &str| package_findings(&r).into_iter().filter(|f| f.mod_id.as_deref() == Some(id)).cloned().collect::<Vec<_>>();
    for id in ["junk", "cut", "huge"] {
        let f = finding(id);
        assert_eq!(f.len(), 1, "{id}: one finding: {:#?}", r.findings);
        assert_eq!((f[0].level, f[0].file.clone()), (Level::Error, Some(format!("{id}.kiln"))), "{id}: {:?}", f[0]);
        assert!(mod_of(&r, id).code.managed.is_empty(), "{id}");
    }
    assert!(finding("huge")[0].message.contains("4096 MiB"), "refused from its central directory: {:?}", finding("huge"));
    let o = finding("outer");
    assert_eq!((o.len(), o[0].level, o[0].file.as_deref()), (1, Level::Note, Some("outer.kiln/inner.kiln")), "{o:?}");
    assert_eq!(mod_of(&r, "outer").code.managed, ["outer.kiln/Outer.dll"]);
    let b = finding("blob");
    assert_eq!((b.len(), b[0].level), (1, Level::Warning), "{b:?}");
    assert_eq!(mod_of(&r, "good").code.managed, ["Good.dll"], "the rest of the pack is still checked");
    std::fs::remove_dir_all(&d).ok();
}

/// The launcher installs a packaged mod only when its wrapper is the package's own and the package is the contentHash's
/// (mod_package::pack_import_path): a wrapper whose kiln.mod.json says something else (a side, an API version, an entry
/// assembly) than the package Kiln.Host loads, a package of other content, or no package at all are errors.
#[test]
fn a_packaged_mod_the_launcher_would_refuse_is_an_error() {
    let d = tmp("nested-wrapper");
    let pkg = kiln("altars", &[("Altars.dll", &managed_dll())], json!({"entryAssembly": "Altars.dll"}));
    let bytes = package(&pkg, &d);
    let (good_w, good_h) = wrapped(&pkg, bytes.clone());
    // the wrapper's manifest claims another side and API version than the package's
    let mut lying = good_w.files.clone();
    lying[0].1 = serde_json::to_vec(&json!({"id": "altars", "name": "altars", "version": "1.0.0", "apiVersion": "0.1", "side": "client", "clients": "mod",
        "authors": ["Someone"], "entryAssembly": "Altars.dll"})).unwrap();
    let lying = Mod { kind: "kiln", id: "altars".into(), files: lying };
    let other = hash_of(&kiln("altars", &[("Other.dll", &managed_dll())], json!({})));
    let no_package = Mod { kind: "kiln", id: "altars".into(), files: vec![good_w.files[0].clone()] };
    for (tag, m, h, says) in [
        ("lying", &lying, good_h.as_str(), "kiln.mod.json"),
        ("other-content", &good_w, other.as_str(), "contentHash says"),
        ("no-package", &no_package, good_h.as_str(), "holds no altars.kiln"),
    ] {
        let dd = d.join(tag);
        std::fs::create_dir_all(&dd).unwrap();
        let (ixp, files) = stored(&dd, &[m], None, &[(0, h)]);
        let r = check(Input::Stored { index: &ixp, files: &files }, &opts(&dd)).unwrap();
        assert!(r.complete && !r.ok, "{tag}: {:#?}", r.findings);
        let f = package_findings(&r);
        assert!(f.iter().any(|f| f.level == Level::Error && f.message.contains(says)), "{tag}: {:#?}", r.findings);
        if tag != "no-package" {
            // its code is still shown (from the package, as it is)
            assert_eq!(mod_of(&r, "altars").code.managed, ["altars.kiln/Altars.dll"], "{tag}");
        }
    }
    // the wrapper as stage makes it is fine
    let (ixp, files) = stored(&d, &[&good_w], None, &[(0, good_h.as_str())]);
    let r = check(Input::Stored { index: &ixp, files: &files }, &opts(&d)).unwrap();
    assert!(r.ok && package_findings(&r).is_empty(), "{:#?}", r.findings);
    std::fs::remove_dir_all(&d).ok();
}

/// `bytes` with every `from` (same length) made `to`: a zip's local and central headers both name an entry.
fn patched(bytes: &[u8], from: &[u8], to: &[u8]) -> Vec<u8> {
    assert_eq!(from.len(), to.len());
    let mut b = bytes.to_vec();
    let at: Vec<usize> = (0..b.len().saturating_sub(from.len() - 1)).filter(|&i| b[i..].starts_with(from)).collect();
    assert!(!at.is_empty(), "{:?} not found", String::from_utf8_lossy(from));
    for i in at {
        b[i..i + to.len()].copy_from_slice(to);
    }
    b
}

/// The header offsets (local `PK\3\4`, central `PK\1\2`) of the entry called `name`.
fn headers_of(b: &[u8], name: &[u8]) -> (Vec<usize>, Vec<usize>) {
    let at = |sig: &[u8; 4], name_at: usize| (0..b.len().saturating_sub(name_at + name.len())).filter(|&i| b[i..].starts_with(sig) && b[i + name_at..].starts_with(name)).collect();
    (at(b"PK\x03\x04", 30), at(b"PK\x01\x02", 46))
}

fn zip_bytes(scratch: &Path, entries: &[(&str, &[u8])]) -> Vec<u8> {
    let at = scratch.join("raw.zip.tmp");
    zip_of(&at, &entries.iter().map(|(n, b)| (n.to_string(), b.to_vec())).collect::<Vec<_>>());
    let b = std::fs::read(&at).unwrap();
    std::fs::remove_file(&at).ok();
    b
}

/// Every file below `dir` (for "nothing was written there").
fn all_files(dir: &Path) -> Vec<PathBuf> {
    let mut v = Vec::new();
    walk(dir, &mut v);
    v.into_iter().map(|(_, p)| p).collect()
}

/// The pack's limits on its packages (small ones here), from the central directories alone: exactly at a limit is in,
/// one more is out, before anything is inflated. A stray end record after the real one, or an end record marked for
/// zip64, cannot hide entries from the count (the zip crate falls back to an earlier end record, or reads a zip64 one).
#[test]
fn package_limits_hold_exactly_and_refuse_one_more() {
    let d = tmp("nested-limits");
    let pkg = |name: &str, files: &[(&str, &[u8])]| -> PathBuf {
        let p = d.join(name);
        std::fs::write(&p, zip_bytes(&d, files)).unwrap();
        p
    };
    let a = pkg("a.kiln", &[("one", &[1u8; 10]), ("two", &[2u8; 100])]); // 2 entries, 110 bytes, 100 the largest
    let b = pkg("b.kiln", &[("three", &[3u8; 50]), ("four", &[4u8; 40])]); // 2 entries, 90 bytes
    let c = pkg("c.kiln", &[("five", &[5u8; 1])]);
    let any = u64::MAX;
    let limits = |file, expanded, entries| Nested::new(d.join("unused"), Limits { file, expanded, entries });
    let limited = |r: std::result::Result<(), Shut>| matches!(r, Err(Shut::Limits(_)));
    // a file
    assert_eq!(limits(100, any, any).admit(&a), Ok(()));
    assert!(limited(limits(99, any, any).admit(&a)));
    // entries in all
    let mut n = limits(any, any, 4);
    assert_eq!((n.admit(&a), n.admit(&b)), (Ok(()), Ok(())));
    assert!(limited(n.admit(&c)), "a fifth entry");
    let mut n = limits(any, any, 3);
    assert_eq!(n.admit(&a), Ok(()));
    assert!(limited(n.admit(&b)));
    // bytes in all
    let mut n = limits(any, 200, any);
    assert_eq!((n.admit(&a), n.admit(&b)), (Ok(()), Ok(())));
    assert!(limited(n.admit(&c)), "a 201st byte");
    let mut n = limits(any, 199, any);
    assert_eq!(n.admit(&a), Ok(()));
    assert!(limited(n.admit(&b)));
    // a huge compression ratio: 1 MiB of zeros in a few KiB, refused by its declared size before it is inflated
    let bomb = pkg("bomb.kiln", &[("zeros", &vec![0u8; 1 << 20])]);
    assert!(std::fs::metadata(&bomb).unwrap().len() < 16 << 10);
    let mut n = limits(64 << 10, any, any);
    match n.admit(&bomb) {
        Err(Shut::Limits(why)) => assert!(why.contains("1048576 bytes") && why.contains("65536 bytes"), "{why}"),
        r => panic!("{r:?}"),
    }
    // not a zip
    std::fs::write(d.join("junk.kiln"), b"no zip here").unwrap();
    assert!(matches!(limits(any, any, any).admit(&d.join("junk.kiln")), Err(Shut::Unreadable(_))));
    // a stray end record after the real one claims 1 entry; the zip crate gives up on it and lists all 5
    let five: Vec<(String, Vec<u8>)> = (0..5).map(|i| (format!("f{i}"), vec![i as u8; 3])).collect();
    let stray = d.join("stray.kiln");
    zip_of(&stray, &five);
    let mut bytes = std::fs::read(&stray).unwrap();
    bytes.extend_from_slice(b"PK\x05\x06\0\0\0\0\x01\0\x01\0\0\0\0\0\0\0\0\0\xff\xff");
    std::fs::write(&stray, &bytes).unwrap();
    assert_eq!(zip::ZipArchive::new(std::fs::File::open(&stray).unwrap()).unwrap().len(), 5, "the zip crate reads past it");
    assert_eq!(claimed_entries(&stray), Some(5));
    assert!(limited(limits(any, any, 3).admit(&stray)));
    // an end record marked for zip64 (its counts at 0xffff): every central header in the file is counted
    let marked = d.join("marked.kiln");
    zip_of(&marked, &five[..3]);
    let mut bytes = std::fs::read(&marked).unwrap();
    let end = bytes.len() - 22;
    assert_eq!(&bytes[end..end + 4], b"PK\x05\x06");
    bytes[end + 8..end + 12].copy_from_slice(&[0xff; 4]);
    std::fs::write(&marked, &bytes).unwrap();
    assert_eq!(claimed_entries(&marked), Some(3));
    std::fs::remove_dir_all(&d).ok();
}

/// Packages a stranger may upload, each as a packaged mod's own `.kiln`: a path out of the package (`..`, absolute, a
/// drive), a link, two entries of one name (exactly, or as Windows sees it), a size that lies and a cut-off file. Each is
/// a finding (an error: Kiln's reader refuses it, so it does not install either), nothing is written outside the check's
/// work folder, that folder is gone after the check, and the rest of the pack is still checked. A name that is no UTF-8
/// under the UTF-8 flag is decoded by Kiln's reader, not refused (it installs): it is checked like any other. A file 40
/// folders deep in a good package is still seen.
#[test]
fn hostile_packages_are_findings_and_nothing_leaves_the_work_folder() {
    let d = tmp("nested-hostile");
    let src = d.join("src");
    std::fs::create_dir_all(&src).unwrap();
    let dll = managed_dll();
    let manifest = |id: &str| serde_json::to_vec(&json!({"id": id, "name": id, "version": "1.0.0", "apiVersion": "0.2", "side": "both", "clients": "mod", "authors": ["Someone"]})).unwrap();
    let mut hostile: Vec<(&str, Vec<u8>)> = Vec::new();
    for (id, name) in [("slip", "../escape.dll"), ("absolute", "/abs.dll"), ("drive", "C:/drive.dll"), ("case", "MOD.dll")] {
        let m = manifest(id);
        let mut e: Vec<(&str, &[u8])> = vec![("kiln.mod.json", &m), (name, &dll)];
        if id == "case" {
            e.push(("mod.dll", &dll));
        }
        hostile.push((id, zip_bytes(&src, &e)));
    }
    // a link entry
    {
        let at = src.join("link.tmp");
        let mut w = zip::ZipWriter::new(std::fs::File::create(&at).unwrap());
        let o = zip::write::SimpleFileOptions::default();
        w.start_file("kiln.mod.json", o).unwrap();
        w.write_all(&manifest("link")).unwrap();
        w.add_symlink("evil.dll", "/etc/passwd", o).unwrap();
        w.finish().unwrap();
        hostile.push(("link", std::fs::read(&at).unwrap()));
    }
    // two entries of one name: written as dupa/dupb, then both headers of the second renamed
    let m = manifest("dupe");
    hostile.push(("dupe", patched(&zip_bytes(&src, &[("kiln.mod.json", &m), ("dupa.dll", &dll), ("dupb.dll", b"other")]), b"dupb.dll", b"dupa.dll")));
    // a size that lies (one byte less than the entry holds, in both headers)
    let m = manifest("lying");
    let mut b = zip_bytes(&src, &[("kiln.mod.json", &m), ("lie.bin", &[9u8; 1000])]);
    let (local, central) = headers_of(&b, b"lie.bin");
    for at in local.iter().map(|l| l + 22).chain(central.iter().map(|c| c + 24)) {
        b[at..at + 4].copy_from_slice(&999u32.to_le_bytes());
    }
    hostile.push(("lying", b));
    // cut off half way
    let m = manifest("cut");
    let b = zip_bytes(&src, &[("kiln.mod.json", &m), ("Cut.dll", &dll)]);
    hostile.push(("cut", b[..b.len() / 2].to_vec()));
    // a name that is no UTF-8 although its flag says so
    let m = manifest("utf8");
    let mut b = patched(&zip_bytes(&src, &[("kiln.mod.json", &m), ("bad-X.dll", &dll)]), b"bad-X.dll", b"bad-\xff.dll");
    let (local, central) = headers_of(&b, b"bad-\xff.dll");
    for at in local.iter().map(|l| l + 6).chain(central.iter().map(|c| c + 8)) {
        b[at + 1] |= 0x08; // general purpose bit 11: the name is UTF-8
    }
    hostile.push(("utf8", b));
    let mut mods: Vec<Mod> = hostile.into_iter().map(|(id, bytes)| wrapped(&kiln(id, &[], json!({})), bytes).0).collect();
    let mut content_hashes: Vec<String> = mods.iter().map(|m| hash_of(&kiln(&m.id, &[], json!({})))).collect();
    // Kiln's reader takes the bad name (as Kiln.Host does: decoded, not refused), so that one installs: its real contentHash
    let utf8 = mods.iter().position(|m| m.id == "utf8").unwrap();
    let at = src.join("utf8.kiln");
    std::fs::write(&at, &mods[utf8].files.iter().find(|(n, _)| n == "utf8.kiln").unwrap().1).unwrap();
    content_hashes[utf8] = crate::mod_package::logical_hash(&at).unwrap();
    // a good package with its code 40 folders down, and a good folder mod
    let deep_name = format!("{}Deep.dll", "a/".repeat(40));
    let deep = kiln("deep", &[(deep_name.as_str(), &dll)], json!({}));
    let (deep_w, deep_h) = wrapped(&deep, package(&deep, &src));
    mods.push(deep_w);
    content_hashes.push(deep_h);
    mods.push(kiln("good", &[("Good.dll", &dll)], json!({})));
    let refs: Vec<&Mod> = mods.iter().collect();
    let packaged: Vec<(usize, &str)> = content_hashes.iter().enumerate().map(|(i, h)| (i, h.as_str())).collect();
    let (ixp, files) = stored(&d, &refs, None, &packaged);
    let work = d.join("work");
    let r = check(Input::Stored { index: &ixp, files: &files }, &opts(&work)).unwrap();
    assert!(r.complete && !r.ok, "{:#?}", r.findings);
    let finding = |id: &str| package_findings(&r).into_iter().filter(|f| f.mod_id.as_deref() == Some(id)).cloned().collect::<Vec<_>>();
    for id in ["slip", "absolute", "drive", "case", "link", "dupe", "lying", "cut"] {
        let f = finding(id);
        assert_eq!(f.len(), 1, "{id}: {:#?}", r.findings);
        assert_eq!((f[0].level, f[0].file.clone()), (Level::Error, Some(format!("{id}.kiln"))), "{id}");
        assert!(f[0].message.contains("is no .kiln package Kiln can read"), "{id}: {}", f[0].message);
        assert!(mod_of(&r, id).code.managed.is_empty(), "{id}");
    }
    assert!(finding("deep").is_empty() && finding("good").is_empty() && finding("utf8").is_empty(), "{:#?}", r.findings);
    // the name as the reader decodes it; its code is still found
    let u = &mod_of(&r, "utf8").code.managed;
    assert!(u.len() == 1 && u[0].starts_with("utf8.kiln/bad-") && u[0].ends_with(".dll"), "{u:?}");
    assert_eq!(mod_of(&r, "deep").code.managed, [format!("deep.kiln/{deep_name}")]);
    assert_eq!(mod_of(&r, "good").code.managed, ["Good.dll"]);
    // nothing escaped, and the work folder is gone
    let names: Vec<String> = all_files(&d).iter().filter_map(|p| p.file_name()).map(|n| n.to_string_lossy().into_owned()).collect();
    for escaped in ["escape.dll", "abs.dll", "drive.dll", "evil.dll"] {
        assert!(!names.iter().any(|n| n == escaped), "{escaped} was written: {names:?}");
    }
    assert_eq!(std::fs::read_dir(&work).unwrap().count(), 0, "the work folder is removed");
    std::fs::remove_dir_all(&d).ok();
}

/// The install preview's "this pack runs code" (pack::inspect): a packaged mod counts when its package names code
/// (managed, scripts) or cannot be read; a data-only package does not, and the wrapper's own files never count.
#[test]
fn the_install_preview_counts_packaged_mods_by_what_their_package_holds() {
    let d = tmp("nested-preview");
    let coded = kiln("coded", &[("Coded.dll", &managed_dll())], json!({"entryAssembly": "Coded.dll"}));
    let scripted = kiln("scripted", &[("scripts/main.lua", b"print(1)")], json!({}));
    let data = kiln("data-only", &[("content/items.json", &content(json!({"items": {}}))), ("mod-icon.png", b"\x89PNG icon")], json!({}));
    let mut mods = Vec::new();
    let mut hashes = Vec::new();
    for m in [&coded, &scripted, &data] {
        let (w, h) = wrapped(m, package(m, &d));
        mods.push(w);
        hashes.push(h);
    }
    let (junk, junk_h) = wrapped(&kiln("junk", &[], json!({})), b"not a zip".to_vec());
    mods.push(junk);
    hashes.push(junk_h);
    mods.push(kiln("folder", &[("Folder.dll", &managed_dll())], json!({})));
    mods.push(kiln("plain-data", &[("content/x.json", &content(json!({"items": {}})))], json!({})));
    let refs: Vec<&Mod> = mods.iter().collect();
    let mut ix = index(&refs, None, json!({}));
    for (i, h) in hashes.iter().enumerate() {
        ix["mods"][i]["contentHash"] = json!(h);
    }
    let p = d.join("p.kilnpack");
    whole(&p, &ix, &refs, None, &[]);
    let dirs = crate::paths::DataDirs::at(d.join("data"));
    let preview = super::pack::inspect(&dirs, &p, None).unwrap();
    assert_eq!(preview.code, ["coded", "folder", "junk", "scripted"]);
    let left: Vec<_> = std::fs::read_dir(dirs.root.join("modpacks")).map(|rd| rd.flatten().map(|e| e.file_name()).collect()).unwrap_or_default();
    assert!(left.iter().all(|n| !n.to_string_lossy().starts_with(".preview")), "the scratch folder is removed: {left:?}");
    std::fs::remove_dir_all(&d).ok();
}

/// A pack of Kiln mods, each with its pack `env` (None: both sides), checked: the report and its resolve findings.
fn check_sides(tag: &str, mods: &[(&Mod, Option<Value>)]) -> (CheckReport, Vec<(Level, String)>) {
    let d = tmp(tag);
    let list: Vec<&Mod> = mods.iter().map(|(m, _)| *m).collect();
    let mut ix = index(&list, None, json!({}));
    for (i, (_, env)) in mods.iter().enumerate() {
        if let Some(e) = env {
            ix["mods"][i]["env"] = e.clone();
        }
    }
    let p = d.join("p.kilnpack");
    whole(&p, &ix, &list, None, &[]);
    let r = check(Input::Pack(&p), &opts(&d)).unwrap();
    std::fs::remove_dir_all(&d).ok();
    let found = r.findings.iter().filter(|f| f.code == "resolve").map(|f| (f.level, f.message.clone())).collect();
    (r, found)
}

/// A side-server mod (Kilnwarden's shape) with these dependencies.
fn server_mod(id: &str, deps: Value) -> Mod {
    kiln(id, &[], json!({"side": "server", "clients": "none", "dependencies": deps}))
}

fn server_only() -> Option<Value> {
    Some(json!({"client": "unsupported", "server": "required"}))
}

fn client_only() -> Option<Value> {
    Some(json!({"client": "required", "server": "unsupported"}))
}

/// The Kiln.Admin Kiln ships (mods/Kiln.Admin/kiln.mod.json).
fn kilns_admin() -> crate::manifest::KilnManifest {
    crate::runtime_parts::bundled_admin().unwrap().0.manifest
}

/// Servers install Kiln.Admin by default. Mods the pack excludes from game clients only resolve on the server.
#[test]
fn a_server_mod_that_needs_kiln_admin_loads_with_kilns_own() {
    let warden = server_mod("kilnwarden", json!({"kiln": ">=0.2.0-dev", "kiln-admin": "*"}));
    let (r, found) = check_sides("admin-server", &[(&warden, server_only())]);
    assert!(found.is_empty(), "{:#?}", r.findings);
    assert!(r.ok, "{:#?}", r.findings);
    // a range the shipped version meets
    let ranged = server_mod("ranged", json!({"kiln-admin": format!(">={}", kilns_admin().version)}));
    let (r, found) = check_sides("admin-range", &[(&ranged, server_only())]);
    assert!(found.is_empty(), "{:#?}", r.findings);
    // an optional dependency on it is fine, and must match the copy that is there
    let optional = server_mod("optional", json!({"kiln-admin": {"version": "*", "optional": true}}));
    let (_, found) = check_sides("admin-optional", &[(&optional, server_only())]);
    assert!(found.is_empty(), "{found:?}");
}

/// A game client that hosts a world gets the admin part from Play when a switched-on mod needs it
/// (runtime_parts::needed). The pack lists a side-server mod for both sides.
#[test]
fn a_hosting_client_gets_kilns_admin_for_a_mod_that_needs_it() {
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let (r, found) = check_sides("admin-both", &[(&warden, None)]);
    assert!(found.is_empty(), "{:#?}", r.findings);
    assert!(r.ok, "{:#?}", r.findings);
    // client only (a side-both mod), so the server pass does not see it
    let both = kiln("hud-admin", &[], json!({"dependencies": {"kiln-admin": "*"}}));
    let (r, found) = check_sides("admin-client", &[(&both, client_only())]);
    assert!(found.is_empty(), "{:#?}", r.findings);
    assert!(r.ok);
}

#[test]
fn stored_pack_with_or_without_an_explicit_admin_passes() {
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let admin = kiln("kiln-admin", &[], json!({"version": "0.2.0", "side": "server", "clients": "none"}));
    for mods in [vec![&warden], vec![&warden, &admin]] {
        let d = tmp("admin-stored");
        let (ixp, files) = stored(&d, &mods, None, &[]);
        let r = check(Input::Stored { index: &ixp, files: &files }, &opts(&d)).unwrap();
        std::fs::remove_dir_all(&d).ok();
        assert!(r.complete && r.ok, "{:#?}", r.findings);
        // the explicit copy passes, with the one warning that a local dedicated server refuses it
        let warned: Vec<&str> = r.findings.iter().map(|f| f.code.as_str()).collect();
        assert_eq!(warned, if mods.len() == 2 { vec!["server-install"] } else { vec![] }, "{:#?}", r.findings);
        assert_eq!(r.mods.len(), mods.len());
        assert_eq!(r.mods.iter().find(|m| m.id == "kiln-admin").map(|m| m.version.as_str()), (mods.len() == 2).then_some("0.2.0"));
    }
}

/// A range Kiln's own Kiln.Admin does not meet is still an error, on each side, saying which copy was found.
#[test]
fn a_kiln_admin_version_kiln_does_not_ship_is_still_an_error() {
    let v = kilns_admin().version;
    let newer = server_mod("newer", json!({"kiln-admin": ">=9.0.0"}));
    let (r, found) = check_sides("admin-newer-server", &[(&newer, server_only())]);
    assert_eq!(found, [(Level::Error, format!("newer does not load on servers: needs kiln-admin >=9.0.0, found kiln-admin {v} (the one that comes with Kiln)"))]);
    assert!(!r.ok);
    let (r, found) = check_sides("admin-newer-client", &[(&newer, client_only())]);
    assert_eq!(found, [(Level::Error, format!("newer does not load on game clients: needs kiln-admin >=9.0.0, found kiln-admin {v} (the one that comes with Kiln)"))]);
    assert!(!r.ok);
    // an optional dependency must match when present: on a server it is
    let optional = server_mod("optional-newer", json!({"kiln-admin": {"version": ">=9.0.0", "optional": true}}));
    let (_, found) = check_sides("admin-newer-optional", &[(&optional, server_only())]);
    assert_eq!(found, [(Level::Error, format!("optional-newer does not load on servers: needs kiln-admin >=9.0.0, found kiln-admin {v} \
        (the one that comes with Kiln) (an optional dependency must match when present)"))]);
}

#[test]
fn admin_version_errors_distinguish_copies_even_at_the_same_version() {
    let v = kilns_admin().version;
    let admin = kiln("kiln-admin", &[], json!({"version": v, "side": "server", "clients": "none"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": ">=9.0.0"}));
    let addon = server_mod("warden-addon", json!({"kilnwarden": "*"}));
    let (_, found) = check_sides("admin-different-sources", &[(&warden, None), (&addon, None), (&admin, server_only())]);
    let reason = format!("needs kiln-admin >=9.0.0, found kiln-admin {v}");
    for (side, suffix) in [("servers", ""), ("game clients", " (the one that comes with Kiln)")] {
        assert!(found.contains(&(Level::Error, format!("kilnwarden does not load on {side}: {reason}{suffix}"))), "{found:?}");
        assert!(found.contains(&(Level::Error, format!("warden-addon does not load on {side}: dependency kilnwarden * did not load (failed: {reason}{suffix})"))), "{found:?}");
    }
}

/// Every other dependency the pack does not hold is still missing, with today's text.
#[test]
fn other_missing_dependencies_are_still_errors() {
    let m = server_mod("needs-lib", json!({"kiln-admin": "*", "some-lib": "^1"}));
    let (r, found) = check_sides("admin-other-server", &[(&m, server_only())]);
    assert_eq!(found, [(Level::Error, "needs-lib does not load on servers: missing dependency some-lib ^1".to_string())]);
    assert!(!r.ok);
    let (_, found) = check_sides("admin-other-both", &[(&m, None)]);
    assert_eq!(found, [(Level::Error, "needs-lib does not load on servers: missing dependency some-lib ^1".to_string())]);
    let (_, found) = check_sides("admin-other-client", &[(&m, client_only())]);
    assert_eq!(found, [(Level::Error, "needs-lib does not load on game clients: missing dependency some-lib ^1".to_string())]);
}

/// On each side, check the pack's own copy even if its API or version is incompatible.
#[test]
fn a_pack_that_ships_kiln_admin_has_its_own_copy_checked() {
    // Only the pack's copy satisfies this exact version.
    let version = if kilns_admin().version == "1.0.0" { "2.0.0" } else { "1.0.0" };
    let ours = kiln("kiln-admin", &[], json!({"side": "server", "clients": "none", "version": version}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": format!("={version}")}));
    for (tag, env) in [("own-admin-both", None), ("own-admin-server", server_only()), ("own-admin-client", client_only())] {
        let (r, found) = check_sides(tag, &[(&warden, env.clone()), (&ours, env)]);
        assert!(found.is_empty(), "{tag}: {:#?}", r.findings);
        assert!(r.ok, "{tag}");
    }
    // a copy that fails is reported as before, and its dependents with it; Kiln's does not stand in on either side
    let broken = kiln("kiln-admin", &[], json!({"side": "server", "clients": "none", "apiVersion": "9.0"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let (r, found) = check_sides("own-admin-broken", &[(&warden, None), (&broken, None)]);
    assert!(found.iter().all(|(_, m)| !m.contains("already loaded")), "{found:?}");
    let api = crate::profile::KILN_API;
    assert_eq!(found, [
        (Level::Error, format!("kilnwarden does not load on servers: dependency kiln-admin * did not load (failed: needs Kiln API 9.0; this Kiln provides API {api}. Update Kiln)")),
        (Level::Warning, format!("kiln-admin does not load on servers: needs Kiln API 9.0; this Kiln provides API {api}. Update Kiln")),
    ]);
    assert!(!r.ok);
    let (_, found) = check_sides("own-admin-broken-client", &[(&warden, client_only()), (&broken, client_only())]);
    assert_eq!(found.len(), 2, "{found:?}");
    assert!(found[0].1.starts_with("kilnwarden does not load on game clients: dependency kiln-admin * did not load (failed: needs Kiln API 9.0"), "{found:?}");
    // its own version conflict too
    let old = kiln("kiln-admin", &[], json!({"side": "server", "clients": "none", "version": "0.1.0"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": ">=0.2.0"}));
    let (_, found) = check_sides("own-admin-old", &[(&warden, None), (&old, None)]);
    assert_eq!(found, [(Level::Error, "kilnwarden does not load on servers: needs kiln-admin >=0.2.0, found kiln-admin 0.1.0".to_string())]);
}

/// The pack's index reserves the id even when its candidate's manifest names a different mod.
#[test]
fn a_mislabeled_admin_is_not_replaced_by_the_bundled_copy() {
    let mislabeled = kiln("kiln-admin", &[], json!({"id": "other-mod"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    for (env, side) in [(server_only(), "servers"), (client_only(), "game clients")] {
        let (r, found) = check_sides("admin-wrong-id", &[(&warden, env.clone()), (&mislabeled, env)]);
        assert_eq!(found, [(Level::Error, format!("kilnwarden does not load on {side}: missing dependency kiln-admin *"))]);
        assert!(!r.ok);
    }
}

/// On a game client, nothing changes for mods that do not need Kiln.Admin: Play adds the part only for a dependency
/// that is not optional (runtime_parts::needed), so an optional one stays missing (fine), an incompatible one finds
/// nothing, and the client's other findings read as before.
#[test]
fn a_client_without_a_mod_that_needs_kiln_admin_is_unchanged() {
    let hud = kiln("hud", &[], json!({"side": "client", "dependencies": {"ui-lib": "^1"}}));
    let (_, found) = check_sides("client-plain", &[(&hud, client_only())]);
    assert_eq!(found, [(Level::Error, "hud does not load on game clients: missing dependency ui-lib ^1".to_string())]);
    let optional = kiln("panel", &[], json!({"dependencies": {"kiln-admin": {"version": ">=9.0.0", "optional": true}}}));
    let (r, found) = check_sides("client-optional", &[(&optional, client_only())]);
    assert!(found.is_empty(), "{:#?}", r.findings);
    let shy = kiln("shy", &[], json!({"side": "server", "clients": "none", "incompatible": {"kiln-admin": "*"}}));
    let (r, found) = check_sides("client-incompatible", &[(&shy, client_only())]);
    assert!(found.is_empty(), "{:#?}", r.findings);
    assert!(r.ok);
    // Only a dependency that is on for clients can bring in the part on that side.
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let (r, found) = check_sides("client-unsupported", &[(&shy, client_only()), (&warden, server_only())]);
    assert!(r.ok && found.is_empty(), "{found:?}");
    let (_, found) = check_sides("client-needed", &[(&shy, client_only()), (&warden, None)]);
    assert_eq!(found, [(Level::Error, format!("shy does not load on game clients: incompatible with kiln-admin {} (declared in its incompatible list)", kilns_admin().version))]);
    // on a server Kiln.Admin is there, so the incompatibility counts (as it does in the game)
    let (_, found) = check_sides("server-incompatible", &[(&shy, server_only())]);
    assert_eq!(found, [(Level::Error, format!("shy does not load on servers: incompatible with kiln-admin {} (declared in its incompatible list)", kilns_admin().version))]);
}

/// The warning for a pack whose server part brings its own Kiln.Admin (code `server-install`).
const ADMIN_SERVER_INSTALL: &str = "A local dedicated server won't install this pack while it includes kiln-admin. \
    Remove the bundled copy or exclude it from the server side. Kiln supplies its own.";

/// A pack checked, then put through the local dedicated server install's preview on an empty server folder
/// (pack::plan_server: server_part's default selection, then server::manage::exact_plan; nothing is placed).
struct OnServer {
    report: CheckReport,
    /// The report's server-install findings.
    warned: Vec<Finding>,
    /// Its resolve findings, as check_sides gives them.
    resolve: Vec<(Level, String)>,
    /// The preview's refused items (id, reason): any of them makes server::manage::exact refuse the whole placement.
    refused: Vec<(String, String)>,
    /// What the preview leaves out as made for the game client only (not refused), by id.
    not_needed: Vec<String>,
    /// The preview's error when the install fails before its plan (nothing refused or left out then).
    failed: Option<String>,
}

fn on_server(tag: &str, mods: &[&Mod], layer: Option<&Mod>, edit: impl Fn(&mut Value)) -> OnServer {
    let d = tmp(tag);
    let mut ix = index(mods, layer, json!({}));
    edit(&mut ix);
    let p = d.join("p.kilnpack");
    whole(&p, &ix, mods, layer, &[]);
    let report = check(Input::Pack(&p), &opts(&d)).unwrap();
    let server = d.join("server");
    std::fs::create_dir_all(server.join("kiln/mods")).unwrap();
    let inst = crate::server::instance::steam_instance("pack-check", &server, None);
    let req = crate::modpack::pack::ServerInstallRequest { source: crate::modpack::ModpackSource::Path { path: p, sha256: None }, consent: true,
        allow_http: false, optional: BTreeMap::new(), settings: false, modpack_out: None, answers: Default::default() };
    let plan = crate::modpack::pack::plan_server(&crate::paths::DataDirs::at(d.join("data")), &inst, &req, &mut crate::task::NoProgress);
    std::fs::remove_dir_all(&d).ok();
    let (refused, not_needed, failed) = match plan {
        Ok(plan) => (plan.plan.refused.iter().map(|i| (i.entry.id.clone(), i.reason.clone().unwrap_or_default())).collect(),
            plan.plan.not_needed.iter().map(|i| i.entry.id.clone()).collect(), None),
        Err(e) => (Vec::new(), Vec::new(), Some(e.message)),
    };
    OnServer {
        warned: report.findings.iter().filter(|f| f.code == "server-install").cloned().collect(),
        resolve: report.findings.iter().filter(|f| f.code == "resolve").map(|f| (f.level, f.message.clone())).collect(),
        refused, not_needed, failed, report,
    }
}

impl OnServer {
    /// For a pack whose preview goes through: the check warns, once, exactly when the server install refuses the pack
    /// because of its Kiln.Admin copy.
    fn agrees(&self, tag: &str) {
        assert_eq!(self.failed, None, "{tag}: the server install's preview failed");
        let admin = self.refused.iter().any(|(id, why)| id == "kiln-admin" && why.starts_with("Kiln.Admin is part of Kiln"));
        assert_eq!(!self.warned.is_empty(), admin, "{tag}: warned {:#?}, refused {:?}", self.warned, self.refused);
        assert!(self.warned.len() <= 1, "{tag}: once per pack: {:#?}", self.warned);
    }

    /// The install can't take the pack's kiln-admin copy itself: it fails at the Library import
    /// (pack::import_parts), not at Kiln.Admin's refusal, so no warning.
    fn fails_before_its_plan(&self, tag: &str) {
        let failed = self.failed.as_deref().unwrap_or_else(|| panic!("{tag}: the preview went through: refused {:?}", self.refused));
        assert!(failed.starts_with("the library did not take kiln kiln-admin"), "{tag}: {failed}");
        assert!(self.warned.is_empty(), "{tag}: {:#?}", self.warned);
    }
}

fn set(v: &mut Value, with: Value) {
    for (k, x) in with.as_object().unwrap() {
        v[k] = x.clone();
    }
}

fn admin_warning() -> Finding {
    Finding { level: Level::Warning, code: "server-install".into(), message: ADMIN_SERVER_INSTALL.into(), mod_id: Some("kiln-admin".into()), file: None }
}

/// The install refusal of a pack's own Kiln.Admin (server::manage::kiln_owned), which the preview shows.
const ADMIN_REFUSED: &str = "Kiln.Admin is part of Kiln: it is installed and updated with Kiln, not from the Library.";

/// A pack that ships a working Kiln.Admin passes, with one warning: a local dedicated server's install of it refuses the
/// whole pack (server_part takes the copy, server::manage::exact refuses it).
#[test]
fn a_pack_with_its_own_kiln_admin_is_ok_and_warned_that_a_local_server_refuses_it() {
    let admin = kiln("kiln-admin", &[], json!({"version": kilns_admin().version, "side": "server", "clients": "none"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let c = on_server("admin-warn", &[&warden, &admin], None, |_| {});
    assert!(c.report.ok && c.report.complete, "{:#?}", c.report.findings);
    assert_eq!(c.report.summary, Summary { errors: 0, warnings: 1, notes: 0 });
    assert_eq!(c.report.findings, [admin_warning()]);
    assert_eq!(c.refused, [("kiln-admin".to_string(), ADMIN_REFUSED.to_string())]);
    c.agrees("admin-warn");
    // for servers only, or optional and on by default: the same
    for (tag, entry) in [
        ("admin-warn-server-only", json!({"env": {"client": "unsupported", "server": "required"}})),
        ("admin-warn-optional", json!({"dep": "optional"})),
        ("admin-warn-optional-on", json!({"dep": "optional", "default": true})),
    ] {
        let c = on_server(tag, &[&warden, &admin], None, |ix| set(&mut ix["mods"][1], entry.clone()));
        assert!(c.report.ok, "{tag}: {:#?}", c.report.findings);
        assert_eq!(c.warned, [admin_warning()], "{tag}");
        c.agrees(tag);
    }
}

/// No warning when the server install takes no Kiln.Admin from the pack: the copy is not for servers (env), off by
/// default, made for the game client only (its manifest's side: the install leaves it out, not refused), or not
/// shipped at all (the mod that needs it gets the one that comes with Kiln).
#[test]
fn no_server_install_warning_when_a_local_server_takes_no_kiln_admin_from_the_pack() {
    let v = kilns_admin().version;
    let admin = kiln("kiln-admin", &[], json!({"version": v, "side": "server", "clients": "none"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    for (tag, entry) in [
        ("admin-not-for-servers", json!({"env": {"client": "required", "server": "unsupported"}})),
        ("admin-off-by-default", json!({"dep": "optional", "default": false})),
    ] {
        let c = on_server(tag, &[&warden, &admin], None, |ix| set(&mut ix["mods"][1], entry.clone()));
        assert!(c.report.ok, "{tag}: {:#?}", c.report.findings);
        assert!(c.report.findings.is_empty(), "{tag}: {:#?}", c.report.findings);
        assert!(c.refused.is_empty(), "{tag}: {:?}", c.refused);
        c.agrees(tag);
    }
    // only needed, not shipped: the server pass resolves with Kiln's own copy, and nothing is refused
    for (tag, env) in [("admin-needed-server", server_only()), ("admin-needed-both", None)] {
        let c = on_server(tag, &[&warden], None, |ix| if let Some(e) = &env { ix["mods"][0]["env"] = e.clone() });
        assert!(c.report.ok && c.report.findings.is_empty(), "{tag}: {:#?}", c.report.findings);
        assert!(c.refused.is_empty(), "{tag}: {:?}", c.refused);
        c.agrees(tag);
    }
    // a readable manifest that says side "client": the install marks it not needed before Kiln.Admin's refusal
    // (server::add::plan_one), so the server uses the copy that comes with Kiln
    let client_admin = kiln("kiln-admin", &[], json!({"version": v, "side": "client"}));
    let c = on_server("admin-side-client", &[&warden, &client_admin], None, |_| {});
    assert!(c.warned.is_empty(), "{:#?}", c.report.findings);
    assert!(c.refused.is_empty(), "{:?}", c.refused);
    assert_eq!(c.not_needed, ["kiln-admin"]);
    assert!(c.report.ok && c.report.findings.is_empty(), "{:#?}", c.report.findings);
    c.agrees("admin-side-client");
}

/// A broken or mismatched copy keeps its findings exactly. The warning follows what the install does with the copy: one
/// it takes into the Library as kiln-admin (another Kiln API, another version) reaches Kiln.Admin's refusal and is warned
/// of; one it takes as another mod (its manifest names another id) or not at all (unreadable) fails the install earlier,
/// at the import, and is not.
#[test]
fn a_broken_or_mismatched_kiln_admin_keeps_its_findings_and_is_warned_of_when_refused() {
    let api = crate::profile::KILN_API;
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let broken = kiln("kiln-admin", &[], json!({"side": "server", "clients": "none", "apiVersion": "9.0"}));
    let c = on_server("admin-broken-warn", &[&warden, &broken], None, |_| {});
    assert_eq!(c.resolve, [
        (Level::Error, format!("kilnwarden does not load on servers: dependency kiln-admin * did not load (failed: needs Kiln API 9.0; this Kiln provides API {api}. Update Kiln)")),
        (Level::Warning, format!("kiln-admin does not load on servers: needs Kiln API 9.0; this Kiln provides API {api}. Update Kiln")),
    ]);
    assert!(!c.report.ok);
    assert_eq!(c.warned, [admin_warning()]);
    c.agrees("admin-broken-warn");
    let old = kiln("kiln-admin", &[], json!({"side": "server", "clients": "none", "version": "0.1.0"}));
    let warden_new = server_mod("kilnwarden", json!({"kiln-admin": ">=0.2.0"}));
    let c = on_server("admin-old-warn", &[&warden_new, &old], None, |_| {});
    assert_eq!(c.resolve, [(Level::Error, "kilnwarden does not load on servers: needs kiln-admin >=0.2.0, found kiln-admin 0.1.0".to_string())]);
    assert_eq!(c.warned, [admin_warning()]);
    c.agrees("admin-old-warn");
    // listed as kiln-admin, its manifest another mod: the Library takes it as other-mod, so the install fails at its
    // import, before Kiln.Admin's refusal; no warning, the error as before
    let mislabeled = kiln("kiln-admin", &[], json!({"id": "other-mod", "side": "server", "clients": "none"}));
    let c = on_server("admin-mislabeled", &[&warden, &mislabeled], None, |ix| {
        for i in 0..2 { ix["mods"][i]["env"] = server_only().unwrap(); }
    });
    assert_eq!(c.resolve, [(Level::Error, "kilnwarden does not load on servers: missing dependency kiln-admin *".to_string())]);
    assert_eq!(c.report.findings.len(), 1, "{:#?}", c.report.findings);
    c.fails_before_its_plan("admin-mislabeled");
    // a manifest that does not read: the same (the Library does not take it); its findings as before
    let unreadable = Mod { kind: "kiln", id: "kiln-admin".into(), files: vec![("kiln.mod.json".into(), b"{ not json".to_vec())] };
    let c = on_server("admin-unreadable", &[&warden, &unreadable], None, |_| {});
    assert!(!c.report.ok && !c.resolve.is_empty(), "{:#?}", c.report.findings);
    assert!(c.report.findings.iter().all(|f| f.code != "server-install"), "{:#?}", c.report.findings);
    c.fails_before_its_plan("admin-unreadable");
}

/// One warning per pack, however often it names kiln-admin: a Kiln mod and a native mod of that id (the index allows
/// one of each kind; only the Kiln mod is Kiln.Admin), a layer and mods that need it. A Kiln mod listed twice is an
/// index error: the pack is not read, and no server installs it.
#[test]
fn kiln_admin_named_more_than_once_is_warned_of_once() {
    let admin = kiln("kiln-admin", &[], json!({"version": kilns_admin().version, "side": "server", "clients": "none"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let dll = crate::pe::build_test_import_dll(&[("kernel32.dll", &["GetTickCount"])], false);
    let native = Mod { kind: "native", id: "kiln-admin".into(), files: vec![
        ("native.json".into(), content(json!({"id": "kiln-admin", "version": "1.0.0", "side": "server", "dlls": ["kiln_admin.dll"]}))),
        ("kiln_admin.dll".into(), dll),
    ] };
    let c = on_server("admin-twice-kinds", &[&warden, &admin, &native], None, |_| {});
    assert_eq!(c.warned, [admin_warning()]);
    assert_eq!(c.refused.len(), 1, "{:?}", c.refused);
    c.agrees("admin-twice-kinds");
    // the native mod alone is not Kiln.Admin
    let c = on_server("admin-native-only", &[&warden, &native], None, |_| {});
    assert!(c.warned.is_empty() && c.refused.is_empty(), "{:#?} {:?}", c.warned, c.refused);
    c.agrees("admin-native-only");
    // a layer and two mods that need it
    let layer = kiln("pack.test-pack", &[], json!({"dependencies": {"kiln-admin": "*"}, "loadAfter": ["kiln-admin"]}));
    let other = server_mod("warden-addon", json!({"kiln-admin": "*", "kilnwarden": "*"}));
    let c = on_server("admin-twice-layer", &[&warden, &other, &admin], Some(&layer), |_| {});
    assert!(c.report.ok, "{:#?}", c.report.findings);
    assert_eq!(c.warned, [admin_warning()]);
    c.agrees("admin-twice-layer");
    // listed twice: the index is refused
    let d = tmp("admin-twice-listed");
    let mut ix = index(&[&warden, &admin], None, json!({}));
    let entry = ix["mods"][1].clone();
    ix["mods"].as_array_mut().unwrap().push(entry);
    let p = d.join("p.kilnpack");
    whole(&p, &ix, &[&warden, &admin], None, &[]);
    let r = check(Input::Pack(&p), &opts(&d)).unwrap();
    std::fs::remove_dir_all(&d).ok();
    assert!(!r.complete && r.findings.iter().any(|f| f.level == Level::Error && f.message.contains("mod kiln-admin is listed twice")), "{:#?}", r.findings);
    assert!(r.findings.iter().all(|f| f.code != "server-install"), "{:#?}", r.findings);
}

#[test]
fn only_the_server_uses_bundled_admin_when_the_pack_copy_is_for_clients() {
    let admin = kiln("kiln-admin", &[], json!({"version": "0.1.0", "side": "client"}));
    for (tag, range, expected) in [
        ("client-admin-enough", ">=0.2.0", vec![]),
        ("client-admin-too-old", ">0.2.0", vec![(Level::Error,
            "kilnwarden does not load on servers: needs kiln-admin >0.2.0, found kiln-admin 0.2.0 (the one that comes with Kiln)".to_string())]),
    ] {
        let warden = server_mod("kilnwarden", json!({"kiln-admin": range}));
        let c = on_server(tag, &[&warden, &admin], None, |ix| ix["mods"][0]["env"] = server_only().unwrap());
        c.agrees(tag);
        assert_eq!(c.not_needed, ["kiln-admin"]);
        assert_eq!(c.resolve, expected, "{tag}");
        assert_eq!(c.report.ok, expected.is_empty());
        assert_eq!(c.report.findings.len(), expected.len());

        // A hosted world sees the profile's own version even for a mod with side "server".
        let c = on_server(tag, &[&warden, &admin], None, |_| {});
        c.agrees(tag);
        let mut both = expected;
        both.push((Level::Error, format!("kilnwarden does not load on game clients: needs kiln-admin {range}, found kiln-admin 0.1.0")));
        assert_eq!(c.resolve, both, "{tag}");
    }
}

#[test]
fn an_excluded_or_disabled_old_copy_cannot_satisfy_a_server_dependency() {
    let admin = kiln("kiln-admin", &[], json!({"version": "0.1.0", "side": "server", "clients": "none"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": ">0.2.0"}));
    for (tag, entry) in [
        ("unsupported-old-admin", json!({"env": client_only()})),
        ("disabled-old-admin", json!({"dep": "optional", "default": false})),
    ] {
        let c = on_server(tag, &[&warden, &admin], None, |ix| {
            ix["mods"][0]["env"] = server_only().unwrap();
            set(&mut ix["mods"][1], entry.clone());
        });
        c.agrees(tag);
        assert!(c.not_needed.is_empty() && c.refused.is_empty());
        assert_eq!(c.resolve, [(Level::Error,
            "kilnwarden does not load on servers: needs kiln-admin >0.2.0, found kiln-admin 0.2.0 (the one that comes with Kiln)".to_string())]);
    }
}

#[test]
fn a_client_manifest_with_the_wrong_id_does_not_free_the_admin_slot() {
    let admin = kiln("kiln-admin", &[], json!({"id": "other-mod", "side": "client"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let c = on_server("wrong-client-id", &[&warden, &admin], None, |_| {});
    c.fails_before_its_plan("wrong-client-id");
    assert_eq!(c.resolve, [(Level::Error, "kilnwarden does not load on servers: missing dependency kiln-admin *".to_string())]);
}

#[test]
fn the_plan_must_find_the_index_version_in_the_library() {
    let admin = kiln("kiln-admin", &[], json!({"version": "0.2.0"}));
    let c = on_server("wrong-index-version", &[&admin], None, |ix| ix["mods"][0]["version"] = json!("1.0.0"));
    assert!(c.failed.as_deref().is_some_and(|s| s.contains("kiln-admin")), "{:?}", c.failed);
    assert!(c.report.findings.is_empty(), "{:#?}", c.report.findings);
}

/// The check asks about the kiln-admin copy alone, so another mod that stops the install at its import (which comes first)
/// does not hide the warning: that server still won't install the pack while it includes kiln-admin.
#[test]
fn another_mod_that_fails_the_server_import_does_not_hide_the_admin_warning() {
    let admin = kiln("kiln-admin", &[], json!({}));
    let other = kiln("other", &[], json!({"id": "different"}));
    let native = Mod { kind: "native", id: "kiln-admin".into(), files: vec![
        ("native.json".into(), content(json!({"id": "kiln-admin", "version": "1.0.0", "dlls": []}))),
    ] };
    let layer = kiln("pack.test-pack", &[], json!({"id": "another-layer"}));
    for (tag, mods, layer, why) in [
        ("wrong-other", vec![&admin, &other], None, "kiln other"),
        ("wrong-native", vec![&native, &admin], None, "native kiln-admin"),
        ("wrong-layer", vec![&admin], Some(&layer), "kiln pack.test-pack"),
    ] {
        let c = on_server(tag, &mods, layer, |_| {});
        assert!(c.failed.as_deref().is_some_and(|s| s.starts_with(&format!("the library did not take {why}"))), "{tag}: {:?}", c.failed);
        assert_eq!(c.warned, [admin_warning()], "{tag}");
    }
    // A server never imports the excluded mod.
    let c = on_server("other-excluded", &[&admin, &other], None, |ix| ix["mods"][1]["env"] = client_only().unwrap());
    c.agrees("other-excluded");
    assert_eq!(c.warned, [admin_warning()]);
}

/// The check imports the kiln-admin copy and nothing else of the pack. The Library flushes every file it takes to disk: a
/// pack of 48,912 small files took minutes in Crucible's sandbox when all of it was imported.
#[test]
fn the_check_imports_no_mod_but_the_admin_copy() {
    fn imported(dir: &Path, out: &mut Vec<String>) {
        for e in std::fs::read_dir(dir).unwrap().flatten() {
            if e.path().is_dir() {
                imported(&e.path(), out);
            } else if e.file_name() == "kiln.mod.json" {
                // library/kiln/<id>/<version>+<hash>/kiln.mod.json
                out.push(e.path().ancestors().nth(2).unwrap().file_name().unwrap().to_string_lossy().into_owned());
            }
        }
    }
    let (admin, other, layer) = (kiln("kiln-admin", &[], json!({})), kiln("other", &[], json!({})), kiln("pack.test-pack", &[], json!({})));
    let d = tmp("admin-alone");
    let p = d.join("p.kilnpack");
    whole(&p, &index(&[&admin, &other], Some(&layer), json!({})), &[&admin, &other], Some(&layer), &[]);
    let r = pack::read(&p, None, Some(&d.join("x"))).unwrap();
    assert!(server_admin(&r, &d.join("x"), &d.join("scratch")) == Some(ServerAdmin::Refused));
    let mut ids = Vec::new();
    imported(&d.join("scratch"), &mut ids);
    assert_eq!(ids, ["kiln-admin"]);
    std::fs::remove_dir_all(&d).unwrap();
}

/// A mod folder past the Library's import limits (32 folders deep) stops the install. Another mod's doesn't hide the
/// warning; with the kiln-admin copy itself past them, the server never gets to refuse it as part of Kiln.
#[test]
fn only_an_admin_copy_past_the_library_limits_goes_without_the_warning() {
    let admin = kiln("kiln-admin", &[], json!({}));
    let deep = kiln("deep", &[(&format!("{}data.txt", "d/".repeat(40)), b"data")], json!({}));
    let c = on_server("library-limits", &[&admin, &deep], None, |_| {});
    assert!(c.failed.as_deref().is_some_and(|s| s.starts_with("Too many files or folders")), "{:?}", c.failed);
    assert_eq!(c.warned, [admin_warning()]);
    let deep_admin = kiln("kiln-admin", &[(&format!("{}data.txt", "d/".repeat(40)), b"data")], json!({}));
    let c = on_server("library-limits-admin", &[&deep_admin], None, |_| {});
    assert!(c.failed.as_deref().is_some_and(|s| s.starts_with("Too many files or folders")), "{:?}", c.failed);
    assert!(c.warned.is_empty(), "{:#?}", c.warned);
}

#[test]
fn a_package_must_pass_the_wrapper_check_before_the_admin_refusal() {
    let d = tmp("admin-packages");
    // Package contents are not imported as folders. A deep data file is legal in the package.
    let deep = format!("{}data.txt", "sub/".repeat(40));
    let admin = kiln("kiln-admin", &[(&deep, b"data")], json!({"version": "0.2.0"}));
    let (wrapper, hash) = wrapped(&admin, package(&admin, &d));
    std::fs::remove_dir_all(&d).unwrap();
    let c = on_server("admin-package-hash", &[&wrapper], None, |ix| ix["mods"][0]["contentHash"] = json!(hash_of(&wrapper)));
    assert!(c.failed.as_deref().is_some_and(|s| s.contains("logical identity")), "{:?}", c.failed);
    assert_eq!(codes(&c.report, Level::Error), ["package"]);
    assert!(c.warned.is_empty(), "{:#?}", c.warned);
    let c = on_server("admin-package", &[&wrapper], None, |ix| ix["mods"][0]["contentHash"] = json!(hash));
    c.agrees("admin-package");
    assert_eq!(c.warned, [admin_warning()]);
}

#[test]
fn admin_warning_survives_a_full_report_without_displacing_other_findings() {
    let admin = kiln("kiln-admin", &[], json!({}));
    let c = on_server("admin-full", &[&admin], None, |ix| {
        ix["server"] = json!({"settings": {"gameSettings": {"token": vec!["example text"; MAX_FINDINGS]}}});
    });
    c.agrees("admin-full");
    assert_eq!(c.warned, [admin_warning()]);
    assert_eq!(c.report.summary.errors, MAX_FINDINGS);
    assert!(c.report.findings.iter().take(MAX_FINDINGS).all(|f| f.code == "secret"));
    assert!(!c.report.ok);
}

/// The install checks settings and overrides before the mods, so it can fail on those first. The warning stays: fixing them
/// only leads to Kiln.Admin's refusal.
#[test]
fn the_server_checks_settings_and_overrides_before_refusing_an_existing_admin() {
    use crate::modpack::{ModpackSource, pack::{ServerInstallRequest, install_server, plan_server}};
    use crate::task::NoProgress;

    let admin = kiln("kiln-admin", &[], json!({"version": "0.2.0", "side": "server", "clients": "none"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let mods = [&warden, &admin];
    let d = tmp("admin-existing");
    let server = d.join("server");
    let installed = server.join("kiln/mods/kiln-admin");
    std::fs::create_dir_all(&installed).unwrap();
    let manifest = include_bytes!("../../../../mods/Kiln.Admin/kiln.mod.json");
    std::fs::write(installed.join("kiln.mod.json"), manifest).unwrap();
    std::fs::write(server.join("enshrouded_server.json"), "{}").unwrap();
    let inst = crate::server::instance::steam_instance("pack-check", &server, None);
    let dirs = crate::paths::DataDirs::at(d.join("data"));
    let p = d.join("p.kilnpack");
    let req = ServerInstallRequest { source: ModpackSource::Path { path: p.clone(), sha256: None }, consent: true,
        allow_http: false, optional: BTreeMap::new(), settings: true, modpack_out: None, answers: Default::default() };
    for (tag, health, base, refused) in [
        ("valid", 1, "{}", true),
        ("bad-settings", 9, "{}", false),
        ("bad-merge", 1, "[]", false),
    ] {
        let patch = br#"{"level": 2}"#;
        let extra = json!({
            "server": {"settings": {"gameSettings": {"playerHealthFactor": health}}},
            "overrides": [
                {"path": "levels.json", "mode": "replace", "sha256": crate::hash::sha256_hex(base.as_bytes())},
                {"path": "levels.json", "mode": "merge-patch", "side": "server", "sha256": crate::hash::sha256_hex(patch)},
            ],
        });
        whole(&p, &index(&mods, None, extra), &mods, None, &[
            ("overrides/levels.json".into(), base.as_bytes().to_vec()), ("server-overrides/levels.json".into(), patch.to_vec()),
        ]);
        let report = check(Input::Pack(&p), &opts(&d)).unwrap();
        assert!(report.ok && report.complete, "{tag}: {:?}", report.findings);
        // The preview only plans the mods. The install can still fail earlier.
        let preview = plan_server(&dirs, &inst, &req, &mut NoProgress).unwrap();
        assert_eq!(preview.plan.refused[0].reason.as_deref(), Some(ADMIN_REFUSED));
        let error = install_server(&dirs, &inst, &req, &mut NoProgress).unwrap_err();
        if refused {
            assert_eq!(error.code, ErrorCode::Refused);
            assert_eq!(error.message, format!("1 mod(s) can't go on this server: kiln-admin: {ADMIN_REFUSED}"));
        } else {
            assert!(error.message.contains(if tag == "bad-merge" { "levels.json" } else { "Health" }), "{tag}: {error:?}");
        }
        assert_eq!(report.findings, [admin_warning()], "{tag}");
        assert_eq!(std::fs::read(installed.join("kiln.mod.json")).unwrap(), manifest);
        assert!(!server.join("kiln/mods/kilnwarden").exists());
        assert!(!server.join("kiln/config/levels.json").exists());
        assert_eq!(std::fs::read_to_string(server.join("enshrouded_server.json")).unwrap(), "{}");
    }
    std::fs::remove_dir_all(&d).unwrap();
}

#[test]
fn other_engines_mods_do_not_change_the_admin_warning() {
    let admin = kiln("kiln-admin", &[], json!({}));
    let engine = Mod { kind: "eml", id: "stacks".into(), files: vec![
        ("mod.json".into(), content(json!({"id": "Stacks", "name": "Stacks", "version": "1.0.0"}))),
        ("src/mod.lua".into(), b"return {}".to_vec()),
    ] };
    let xhl = Mod { kind: "xhl", id: "unsupported".into(), files: vec![("readme.txt".into(), vec![])] };
    let c = on_server("engine-and-admin", &[&engine, &xhl, &admin], None, |_| {});
    c.agrees("engine-and-admin");
    assert_eq!(c.warned, [admin_warning()]);
    let c = on_server("missing-engine-version", &[&engine, &admin], None, |ix| ix["mods"][0]["version"] = json!("1.1.0"));
    assert!(c.failed.as_deref().is_some_and(|s| s.contains("stacks")), "{:?}", c.failed);
    assert_eq!(c.warned, [admin_warning()]);
}

#[test]
fn missing_files_keep_their_error_even_when_only_the_server_part_is_complete() {
    let admin = kiln("kiln-admin", &[], json!({}));
    let omitted = kiln("omitted", &[], json!({}));
    for (tag, env, warns) in [("missing-client", client_only(), true), ("missing-server", server_only(), false)] {
        let c = on_server(tag, &[&admin], None, |ix| {
            *ix = index(&[&admin, &omitted], None, json!({}));
            ix["mods"][1]["env"] = env.clone().unwrap();
        });
        assert!(!c.report.complete && !c.report.ok);
        assert_eq!(codes(&c.report, Level::Error), ["refused"]);
        assert!(c.report.findings[0].message.starts_with("mod omitted has no files in the pack"));
        assert_eq!(c.failed.is_none(), warns, "{tag}: {:?}", c.failed);
        if warns {
            c.agrees(tag);
            assert_eq!(c.warned, [admin_warning()]);
        } else {
            assert!(c.warned.is_empty());
        }
    }
}

#[test]
fn unrelated_settings_do_not_change_the_server_dependency_candidate() {
    let admin = kiln("kiln-admin", &[], json!({"side": "client"}));
    let warden = server_mod("kilnwarden", json!({"kiln-admin": "*"}));
    let c = on_server("client-invalid-settings", &[&admin, &warden], None, |ix| {
        ix["server"] = json!({"settings": {"gameSettings": {"playerHealthFactor": 9}}});
    });
    assert_eq!(c.not_needed, ["kiln-admin"]);
    assert!(c.report.ok && c.report.findings.is_empty(), "{:#?}", c.report.findings);
}

#[test]
fn raw_copy_relocates_zip64_member() {
    use std::io::{self, Cursor, Read, Seek, SeekFrom};

    // Store just the tail of each archive. Both members need ZIP64 offsets,
    // and adding a pack prefix moves the header away from its source offset.
    const BASE: u64 = 1 << 32;
    struct Tail(Cursor<Vec<u8>>);
    impl Write for Tail {
        fn write(&mut self, data: &[u8]) -> io::Result<usize> { self.0.write(data) }
        fn flush(&mut self) -> io::Result<()> { Ok(()) }
    }
    impl Read for Tail {
        fn read(&mut self, data: &mut [u8]) -> io::Result<usize> { self.0.read(data) }
    }
    impl Seek for Tail {
        fn seek(&mut self, pos: SeekFrom) -> io::Result<u64> {
            let pos = match pos {
                SeekFrom::Start(n) => SeekFrom::Start(n.checked_sub(BASE).expect("seek before ZIP tail")),
                other => other,
            };
            Ok(BASE + self.0.seek(pos)?)
        }
    }

    let writer = |start| {
        let mut data = Cursor::new(Vec::new());
        data.set_position(start);
        zip::ZipWriter::new(Tail(data))
    };
    let mut source = writer(65536);
    source.start_file("file", zip::write::SimpleFileOptions::default()).unwrap();
    source.write_all(b"hello").unwrap();
    let mut source = zip::ZipArchive::new(source.finish().unwrap()).unwrap();

    let mut dest = writer(65536 + 700);
    dest.raw_copy_file_rename(source.by_index_raw(0).unwrap(), "mod/file").unwrap();
    let mut copy = zip::ZipArchive::new(dest.finish().unwrap()).unwrap();
    let mut file = copy.by_name("mod/file").unwrap();
    assert_eq!(file.header_start(), BASE + 65536 + 700);
    let mut contents = Vec::new();
    file.read_to_end(&mut contents).unwrap();
    assert_eq!(contents, b"hello");
}
