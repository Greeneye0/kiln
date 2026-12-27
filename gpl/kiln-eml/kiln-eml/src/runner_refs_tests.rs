// SPDX-License-Identifier: GPL-3.0-or-later
//! What a run holds of the Lua state's references (kiln#472). mlua gives each value Rust holds one slot of a stack
//! of a million and panics past it, so packs that load alone must not fill it together, a pack that does fill it is
//! the only one left out, and what the packs see and what the run writes stays as it was.

use std::rc::Rc;

use camino::{Utf8Path, Utf8PathBuf};
use kfc::{container::{KFCFile, KFCReader, KFCWriter}, guid::{Guid, ResourceId}, reflection::{LookupKey, TypeIndex, TypeRegistry}, resource::value::{Value, Variant}};
use serde_json::json;
use sha2::{Digest, Sha256};

use super::*;

pub(super) const REC: &str = "refs::Rec";
const SQUARE: usize = 8;
pub(super) const REF: &str = "0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9";

pub(super) fn types() -> serde_json::Value {
    let mut types = Vec::new();
    let text = "HAS_BLOB_STRING";
    let both = "HAS_BLOB_ARRAY | HAS_BLOB_STRING";
    for (i, (name, kind, size, inner, flags, fields)) in [
        ("U32", "UINT32", 4, None, "", json!({})),
        ("Str", "BLOB_STRING", 8, None, text, json!({})),
        ("Kind", "ENUM", 4, Some(0), "", json!({})),
        ("Strs", "BLOB_ARRAY", 8, Some(1), both, json!({})),
        ("Part", "STRUCT", 12, None, text, json!({"value": [0, 0], "label": [1, 4]})),
        ("Parts", "BLOB_ARRAY", 8, Some(4), both, json!({})),
        ("Extra", "BLOB_OPTIONAL", 4, Some(4), both, json!({})),
        ("Shape", "STRUCT", 4, None, "", json!({"side": [0, 0]})),
        ("Square", "STRUCT", 8, Some(7), "", json!({"area": [0, 4]})),
        ("AnyShape", "BLOB_VARIANT", 12, Some(7), "HAS_BLOB_ARRAY", json!({})),
        ("Spare", "UINT32", 4, None, "", json!({})),
        ("Flags", "BITMASK8", 1, Some(2), "", json!({})),
        ("Ref", "OBJECT_REFERENCE", 16, Some(14), "", json!({})),
        ("Nums", "STATIC_ARRAY", 12, Some(0), "", json!({})),
        ("Rec", "STRUCT", 72, None, both, json!({"id": [0, 0], "kind": [2, 4], "names": [3, 8], "parts": [5, 16],
            "extra": [6, 24], "shape": [9, 28], "flags": [11, 40], "ref": [12, 44], "nums": [13, 60]})),
    ].into_iter().enumerate() {
        let qualified = format!("refs::{name}");
        let fields: serde_json::Map<String, serde_json::Value> = fields.as_object().unwrap().iter()
            .map(|(f, v)| (f.clone(), json!({"name": f, "type": v[0], "dataOffset": v[1]}))).collect();
        let count = match name { "Nums" => 3, _ => fields.len() };
        types.push(json!({"index": i, "name": name, "qualifiedName": qualified, "impactName": name, "size": size,
            "alignment": 4, "elementAlignment": 4, "fieldCount": count, "primitiveType": kind, "innerType": inner,
            "flags": flags, "nameHash": kfc::hash::fnv(name), "qualifiedHash": kfc::hash::fnv(&qualified),
            "impactHash": kfc::hash::fnv(name), "internalHash": i, "structFields": fields}));
    }
    // serde_json's map keeps the order of the fields only with preserve_order, which sfi-core turns on for this graph
    types[2]["enumFields"] = json!({"Stone": {"name": "Stone", "value": 0}, "Iron": {"name": "Iron", "value": 1}});
    json!({"version": "fixture", "types": types})
}

pub(super) fn id(n: u32, part: u32) -> ResourceId {
    ResourceId::new(Guid::parse(&guid(n)).unwrap(), kfc::hash::fnv(REC), part)
}
pub(super) fn guid(n: u32) -> String {
    format!("00000000-0000-0000-0000-{n:012}")
}

pub(super) fn record(n: u64) -> Value {
    let part = |value: u64, label: &str| Value::Struct(Box::new([("value".to_owned(), Value::UInt(value)),
        ("label".to_owned(), Value::String(label.into()))].into_iter().collect()));
    let square = [("side", 3), ("area", 9)].map(|(k, v)| (k.to_owned(), Value::UInt(v))).into_iter().collect();
    Value::Struct(Box::new([
        ("id", Value::UInt(n)),
        ("kind", Value::String("Stone".into())),
        ("names", Value::Array(vec![Value::String("one".into()), Value::String("two".into())])),
        ("parts", Value::Array(vec![part(1, "part"), part(2, "other")])),
        ("extra", Value::None),
        ("shape", Value::Variant(Box::new(Variant { type_index: TypeIndex::new(SQUARE), value: square }))),
        ("flags", Value::UInt(1)),
        ("ref", Value::Guid(Guid::parse(REF).unwrap())),
        ("nums", Value::Array(vec![Value::UInt(1), Value::UInt(2), Value::UInt(3)])),
    ].map(|(k, v)| (k.to_owned(), v)).into_iter().collect()))
}

/// A game folder with two records of `refs::Rec` in its vanilla data, and EML mods beside it.
pub(super) struct Fixture { pub(super) root: Utf8PathBuf, pub(super) cfg: RunConfig }

impl Fixture {
    pub(super) fn new(tag: &str, mods: &[(&str, &str)]) -> Self {
        let root = Utf8PathBuf::from_path_buf(std::env::temp_dir()).unwrap()
            .join(format!("kiln-eml-refs-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let game = root.join("game");
        std::fs::create_dir_all(game.join("kiln/eml/cache")).unwrap();
        for name in ["enshrouded.kfc", "enshrouded.kfc_resources"] { std::fs::File::create(game.join(name)).unwrap(); }
        let json = serde_json::to_vec(&types()).unwrap();
        let registry: TypeRegistry = serde_json::from_slice(&json).unwrap();
        let registry = Rc::new(registry);
        let mut writer = KFCWriter::<Rc<KFCFile>, _>::new(game.as_std_path(), "enshrouded", registry.clone(), "fixture").unwrap();
        let rec = registry.get_by_name(LookupKey::Qualified(REC)).unwrap();
        for n in 1..=2u32 {
            let mut bytes = Vec::new();
            record(u64::from(n)).write_into(&registry, rec, &mut bytes).unwrap();
            writer.write_resource(&id(n, 0), &bytes).unwrap();
        }
        writer.finalize().unwrap();
        std::fs::write(game.join("kiln/eml/cache/enshrouded-types.json"), json).unwrap();
        for (name, lua) in mods {
            let module = root.join("mods").join(name);
            std::fs::create_dir_all(module.join("src")).unwrap();
            std::fs::write(module.join("mod.json"), format!(r#"{{"id":"{name}","name":"{name}","version":"1.0.0","capabilities":["patch"]}}"#)).unwrap();
            std::fs::write(module.join("src/mod.lua"), lua).unwrap();
        }
        let cfg = RunConfig { game_dir: game.clone(), file_name: Some("enshrouded".into()), cache_dir: game.join("kiln/eml/cache"), patch: true, ..Default::default() };
        Self { root, cfg }
    }

    pub(super) fn run(&self, mods: &[&str]) -> Outcome {
        let candidates: Vec<_> = mods.iter().map(|m| crate::discover::Candidate { path: self.root.join("mods").join(m), source: "test".into(), enabled: true }).collect();
        let (paths, entries) = crate::discover::resolve(&candidates);
        run(&self.cfg, paths, entries)
    }

    fn resource(&self, id: ResourceId) -> Vec<u8> {
        let mut reader = KFCReader::new(self.game(), "enshrouded").unwrap().into_cursor().unwrap();
        reader.read_resource(&id).unwrap().unwrap_or_else(|| panic!("no resource {id}"))
    }

    fn game(&self) -> &Utf8Path { &self.cfg.game_dir }
}

impl Drop for Fixture {
    fn drop(&mut self) {
        release_game_lock(&self.cfg.game_dir);
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

fn states(out: &Outcome) -> Vec<(String, String)> {
    let mut states: Vec<_> = out.mods.iter().map(|m| (m.id.clone().unwrap_or_default(), m.state.clone())).collect();
    states.sort();
    states
}
fn said(pairs: &[(&str, &str)]) -> Vec<(String, String)> {
    pairs.iter().map(|(a, b)| ((*a).to_owned(), (*b).to_owned())).collect()
}

/// A content pack: 60 records of 10,000 names each, 600,000 values the run keeps until it has written them.
pub(super) fn content_pack(n: u32) -> String {
    format!(r#"
for part = 1, 60 do
    local names = {{}}
    for i = 1, 10000 do names[i] = "n" end
    game.assets.create_resource({{ id = part, kind = "Iron", names = names, parts = {{}}, shape = {{ type = "refs::Square",
        value = {{ side = 1, area = 1 }} }}, flags = {{}}, ref = "{REF}", nums = {{ 1, 2, 3 }} }}, "{REC}", "{}", part)
end
"#, guid(n))
}

/// The fault of kiln#472: two packs that each load, and together pass a million references.
#[test]
fn packs_that_each_load_alone_load_together() {
    let (a, b) = (content_pack(10), content_pack(11));
    let game = Fixture::new("together", &[("a", &a), ("b", &b)]);
    let started = std::time::Instant::now();
    let alone = game.run(&["a"]);
    assert_eq!((alone.phase, states(&alone)), (Phase::Done, said(&[("a", "loaded")])), "{:?}", alone.error);
    println!("kiln#472 one pack of 600,000 values: {} records, {:.0} ms", alone.patched, alone.ms);
    let both = game.run(&["a", "b"]);
    assert_eq!((both.phase, states(&both)), (Phase::Done, said(&[("a", "loaded"), ("b", "loaded")])), "{:?}", both.error);
    assert_eq!(both.patched, 120);
    println!("kiln#472 two packs: {} records, {:.0} ms, test {:?}", both.patched, both.ms, started.elapsed());
}

/// The limit can still be reached by one pack's own doing (here: a million values handed to one call, over the few
/// hundred the run holds for the pack's modules). That pack is named and left out, and the others load.
#[test]
fn a_pack_that_runs_the_references_out_is_the_only_one_dropped() {
    let hog = r#"
for i = 1, 500 do require("m" .. i) end
local many = {}
for i = 1, 999900 do many[i] = "x" end
print(table.unpack(many))
"#;
    let small = format!(r#"game.assets.create_content(buffer.wrap("kept")) assert(game.assets.get_resource("{}", "{REC}"))"#, guid(1));
    let game = Fixture::new("hog", &[("fine", &small), ("hog", hog), ("too", &small)]);
    for i in 1..=500 {
        std::fs::write(game.root.join(format!("mods/hog/src/m{i}.lua")), "return {}").unwrap();
    }
    let out = game.run(&["fine", "hog", "too"]);
    assert_eq!((out.phase, states(&out)), (Phase::Done, said(&[("fine", "loaded"), ("hog", "failed"), ("too", "loaded")])), "{:?}", out.error);
    let reason = out.mods.iter().find(|m| m.id.as_deref() == Some("hog")).and_then(|m| m.reason.clone()).unwrap();
    println!("kiln#472 the reason written for the mod: {reason}");
    assert!(reason.contains("mods.hog") && reason.contains("references") && reason.contains("1000000") && reason.contains("author"), "{reason}");
}

/// Every kind of value wrapper, read, changed, copied, replaced and walked, with a stale wrapper held across the
/// replacement: the Lua sees what it saw, and the records written are byte for byte what EML wrote before.
pub(super) const EVERY_KIND: &str = r#"
local all = game.assets.get_resources_by_type("refs::Rec")
assert(#all == 2, #all)
for _, res in ipairs(all) do
    local d = res.data
    assert(d == res.data and d.names == d.names and d.parts[1] == d.parts[1], "one object for one value")
    assert(#d.names == 2 and d.names[1] == "one" and d.kind == "Stone" and d.extra == nil and d.ref == "0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9")
    d.names[2] = "two, changed"
    table.insert(d.names, "three")
    table.insert(d.names, 1, "zero")
    assert(table.remove(d.names, 2) == "one")
    local seen = {}
    for i, v in pairs(d.names) do seen[#seen + 1] = i .. "=" .. v end
    -- EML's pairs over a list of the game's walks its original length: what it did stays
    assert(table.concat(seen, ";") == "1=zero;2=two, changed", table.concat(seen, ";"))
    assert(tostring(d.names) == '["zero","two, changed","three"]', tostring(d.names))

    d.parts[1].value = d.parts[1].value + 10
    table.insert(d.parts, d.parts[1])
    d.parts[#d.parts].label = "copy"
    assert(d.parts[1].label == "part", "an inserted value is a copy")
    assert(tostring(d.parts[1]) == '{"value":11,"label":"part"}', tostring(d.parts[1]))
    local keys = {}
    for k, v in pairs(d.parts[1]) do keys[#keys + 1] = k .. "=" .. tostring(v) end
    assert(table.concat(keys, ";") == "value=11;label=part", table.concat(keys, ";"))
    -- a value replaced many times over: the one held from before keeps its own
    d.parts[2] = { value = 1, label = "first" }
    local first = d.parts[2]
    for i = 1, 300 do
        d.parts[2] = { value = i, label = "loop" .. i }
        assert(d.parts[2].label == "loop" .. i)
        collectgarbage()
    end
    assert(first.value == 1 and first.label == "first", tostring(first.label))
    local it, state, key = pairs(d.parts)
    collectgarbage()
    local walked = 0
    for _, part in it, state, key do walked = walked + part.value end
    assert(walked == 11 + 300, walked)
    assert(table.remove(d.parts).label == "copy")

    d.kind = 1
    assert(d.kind == "Iron")
    d.extra = { value = 5, label = "extra" }
    assert(d.extra.label == "extra")
    d.extra.value = 6
    assert(d.shape.type == "refs::Square" and d.shape.value == d.shape.value)
    d.shape.value.area = d.shape.value.area + 1
    assert(#d.flags == 1 and d.flags[1] == "Stone")
    table.insert(d.flags, "Iron")
    d.nums[2] = 20
    local names = d.names
    d.names = names
    assert(d.names ~= names and d.names[3] == "three" and names[3] == "three")
end

local made = game.assets.create_resource({ id = 7, kind = "Iron", names = { "a", "b" }, parts = { { value = 1, label = "x" } },
    shape = { type = "refs::Square", value = { side = 1, area = 2 } }, flags = { "Iron" },
    ref = "0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9", nums = { 1, 2, 3 } }, "refs::Rec", "00000000-0000-0000-0000-000000000007", 1)
local m = made.data
for k, v in pairs(m) do end
for i, v in pairs(m.names) do assert(v == m.names[i]) end
assert(tostring(m.names) == '["a","b"]', tostring(m.names))
assert(m.shape.type == "refs::Square" and m.shape.value.area == 2 and #m == 9 and #m.names == 2)
m.names[1] = "A"
table.insert(m.names, "c")
assert(table.remove(m.names, 2) == "b")
m.shape.value.side = 5
m.shape.value = { side = 6, area = 7 }
m.parts[1] = m.parts[1]
made.data = made.data
assert(made.data.names[2] == "c" and made.data.shape.value.side == 6)

-- a whole record copied into a new one, from the game's data and from a created one
-- (a named one: the order of the list is not the same from run to run)
local one = game.assets.get_resource("00000000-0000-0000-0000-000000000001", "refs::Rec")
local copy = game.assets.create_resource(one.data, "refs::Rec", "00000000-0000-0000-0000-000000000007", 2)
game.assets.create_resource(made.data, "refs::Rec", "00000000-0000-0000-0000-000000000007", 3)
assert(copy.data.parts[1].value == 11 and copy.data ~= one.data)

local rec = game.types.get_by_qualified_name("refs::Rec")
assert(rec == game.types.get_by_qualified_name("refs::Rec"))
local fields = rec.struct_fields
assert(fields == rec.struct_fields and fields.names == fields.names and #fields == 9, #fields)
assert(fields.names.type.qualified_name == "refs::Strs" and fields.names.name == "names" and fields.names.data_offset == 8)
for name, field in pairs(fields) do assert(field.name == name and field.type.name and #field.attributes == 0) end
assert(fields.kind.type.enum_fields.Iron.value == 1 and fields.kind.type.enum_fields.Iron.name == "Iron")
assert(#rec.namespace == 0 and #rec.attributes == 0 and fields.nope == nil)
for _, t in pairs(game.types.get_all()) do assert(t.qualified_name) end
"#;

#[test]
fn every_kind_of_value_is_seen_and_written_as_before() {
    let game = Fixture::new("kinds", &[("kinds", EVERY_KIND)]);
    let out = game.run(&["kinds"]);
    assert_eq!((out.phase, states(&out)), (Phase::Done, said(&[("kinds", "loaded")])), "{:?} {:?}", out.error, out.mods);
    assert_eq!(out.patched, 5);
    let mut all = Sha256::new();
    for wanted in [id(1, 0), id(2, 0), id(7, 1), id(7, 2), id(7, 3)] {
        let bytes = game.resource(wanted);
        all.update((bytes.len() as u64).to_le_bytes());
        all.update(bytes);
    }
    let digest: String = all.finalize().iter().map(|b| format!("{b:02x}")).collect();
    assert_eq!(digest, "a87d4706e4f833a424037b2d480b9e1de8aa356f333360fe6b4ce3e7bb6b2a3c");
}

#[test]
fn reference_limit_in_a_callback_names_the_code_that_ran() {
    let source = r#"
return function()
    for i = 1, 500 do require("m" .. i) end
    local many = {}
    for i = 1, 999900 do many[i] = "x" end
    print(table.unpack(many))
end
"#;
    let caller = r#"
local ok, run = pcall(require, "mods.lib")
if ok then run() end
game.assets.create_content(buffer.wrap("kept"))
"#;
    for (tag, call) in [
        ("callback", "run()"),
        ("resumed", "coroutine.resume(coroutine.create(run))"),
    ] {
        let caller = caller.replace("run()", call);
        let game = Fixture::new(tag, &[("caller", &caller), ("lib", source)]);
        for i in 1..=500 {
            std::fs::write(game.root.join(format!("mods/lib/src/m{i}.lua")), "return {}").unwrap();
        }
        let out = game.run(&["caller", "lib"]);
        assert_eq!(states(&out), said(&[("caller", "loaded"), ("lib", "failed")]), "{tag}: {:?}", out.mods);
        assert!(out.mods.iter().any(|m| m.reason.as_deref().is_some_and(|r| r.contains("mods.lib") && r.contains("references"))));
    }
}

#[test]
fn protected_nested_entry_still_reports_the_reference_limit() {
    let source = r#"
for i = 1, 500 do require("m" .. i) end
local many = {}
for i = 1, 999900 do many[i] = "x" end
print(table.unpack(many))
"#;
    // A submodule is only run on demand, independent of the randomized order of entrypoints.
    let game = Fixture::new("nested", &[("caller", "pcall(require, 'mods.lib.work')"), ("lib", "return {}")]);
    let root = game.root.join("mods/lib/src");
    std::fs::write(root.join("work.lua"), source).unwrap();
    for i in 1..=500 {
        std::fs::write(root.join(format!("m{i}.lua")), "return {}").unwrap();
    }
    let out = game.run(&["caller", "lib"]);
    assert_eq!(states(&out), said(&[("caller", "loaded"), ("lib", "failed")]), "{:?}", out.mods);
}

#[test]
fn another_packs_name_in_a_lua_error_is_not_its_source() {
    let game = Fixture::new("names", &[("a", "error('mods.unrelated: failed to load module: mods.unrelated')"), ("unrelated", "return {}")]);
    let out = game.run(&["a", "unrelated"]);
    assert_eq!(states(&out), said(&[("a", "failed"), ("unrelated", "loaded")]), "{:?}", out.mods);
}

#[test]
fn aliases_copies_and_detached_values_survive_sort_clear_and_coroutine_gc() {
    let body = r#"
local res = game.assets.get_resource("00000000-0000-0000-0000-000000000001", "refs::Rec")
local d = res.data
local second = game.assets.get_resource("00000000-0000-0000-0000-000000000002", "refs::Rec").data
local names = d.names
local part = d.parts[1]
local co = coroutine.create(function()
    assert(rawequal(d, res.data) and rawequal(part, d.parts[1]))
    second.parts[1] = part
    table.insert(d.parts, part)
    table.sort(d.nums, function(a,b) return a > b end)
    coroutine.yield(d.parts[3])
    collectgarbage()
    assert(part.label == "part" and part.value == 1)
    assert(second.parts[1].label == "new" and #names == 0)
end)
local ok, copy = coroutine.resume(co)
assert(ok, tostring(copy))
assert(d.nums[1] == 3 and d.nums[3] == 1)
second.parts[1].label = "new"
assert(part ~= copy and copy ~= second.parts[1] and copy.label == "part")
table.clear(d.parts)
table.clear(names)
d.names = {"one", nil, "three"}
assert(#d.names == 1 and d.names[1] == "one")
d.names[1] = "a\0\255"
assert(d.names[1] == "a\0\255")
d.names[1] = "ok"
local cycle = {}; cycle[1] = cycle
assert(not pcall(function() d.nums = cycle end))
assert(not pcall(function() table.insert(d.nums, d.nums) end))
collectgarbage()
assert(copy.value == 1)
local resumed, why = coroutine.resume(co)
assert(resumed, tostring(why))
"#;
    let game = Fixture::new("aliases", &[("a", body)]);
    let out = game.run(&["a"]);
    assert_eq!(states(&out), said(&[("a", "loaded")]), "{:?}", out.mods);
}

#[test]
fn a_reference_panic_cannot_be_hidden_by_protected_calls() {
    for (tag, call) in [
        ("protected", "pcall(consume)"),
        ("wrap", "pcall(coroutine.wrap(consume))"),
        ("handler", "xpcall(consume, function() return 'ignored' end)"),
    ] {
        let source = format!(r#"
for i = 1, 500 do require("m" .. i) end
local many = {{}}
for i = 1, 999900 do many[i] = "x" end
local function consume() print(table.unpack(many)) end
{call}
"#);
        let game = Fixture::new(tag, &[("ok", "return {}"), ("full", &source)]);
        for i in 1..=500 {
            std::fs::write(game.root.join(format!("mods/full/src/m{i}.lua")), "return {}").unwrap();
        }
        let out = game.run(&["ok", "full"]);
        assert_eq!(states(&out), said(&[("full", "failed"), ("ok", "loaded")]), "{tag}: {:?}", out.mods);
        assert!(out.mods.iter().any(|m| m.reason.as_deref().is_some_and(|r| r.contains("references"))));
    }
}

#[test]
fn protected_calls_keep_errors_yields_close_and_multiple_results() {
    let body = r#"
local token = setmetatable({}, {__tostring = function() error("should not stringify") end})
local ok, err = pcall(error, token)
assert(not ok and rawequal(err, token))
ok, err = xpcall(error, function(t) return {t} end, token)
assert(not ok and rawequal(err[1], token))
assert(not pcall(pcall))
local function f(a, b, c) coroutine.yield(a, b, c) return c, b, a end
local run = coroutine.wrap(function() return pcall(f, 1, nil, 3) end)
local x, y, z = run()
assert(x == 1 and y == nil and z == 3)
local r = table.pack(run())
assert(r.n == 4 and r[1] and r[2] == 3 and r[3] == nil and r[4] == 1)
local closed = false
local co = coroutine.create(function()
    local guard <close> = setmetatable({}, {__close = function() closed = true end})
    error(token)
end)
ok, err = coroutine.resume(co)
assert(not ok and rawequal(err, token) and not closed)
coroutine.close(co)
assert(closed)
"#;
    let game = Fixture::new("protected-values", &[("a", body)]);
    let out = game.run(&["a"]);
    assert_eq!(states(&out), said(&[("a", "loaded")]), "{:?}", out.mods);
}
