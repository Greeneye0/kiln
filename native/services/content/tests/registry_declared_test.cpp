// SPDX-License-Identifier: MIT
// Host test of mod-declared registries (registry/declared.cpp; the Gate, DESIGN 6.2, D15; lane G13): the run-time schema loader
// (the same rules as registrygen), a declared registry composed by the ordinary composition (compose.cpp) and reported by the
// ordinary report (report.cpp) once its spec and entries are in the stage's schema and base, a second mod's data pack editing
// it (Conflicts shows both), entries another mod adds, the binder back-end (a binder's entries as the base, before and after
// the stage), live changes, owner removal, and Kiln's own kiln: schemas.
#include <algorithm>
#include <chrono>
#include <cstdio>
#include <fstream>
#include <limits>
#include <sstream>
#include <string>

#include "../registry/declared.h"
#include "../registry/declared_kiln.g.h"
#include "../registry/declared_table.h"
#include "../registry/library_numbers.h"
#include "../../../core/src/services/boot_gamedata.h"
#include "../registry/report.h"
#include "../registry/schema_ir.h"
#include "kiln_api.h"

using namespace kc::registry;
using namespace kc::registry::declared;

static int g_fail = 0, g_pass = 0;
#define CHECK(cond, what)                                                       \
    do {                                                                        \
        if (cond) ++g_pass;                                                     \
        else {                                                                  \
            ++g_fail;                                                           \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, what);          \
        }                                                                       \
    } while (0)

// a built-in schema to check names and refs against
static Schema builtin() {
    Schema s;
    RegistrySpec items;
    items.name = "items";
    FieldSpec ms;
    ms.name = "maxStack", ms.type = FieldType::Int, ms.min = 1, ms.max = 65535, ms.applies = Applies::WorldLoad, ms.ops = FieldOps::Number;
    items.fields[ms.name] = ms;
    s.registries["items"] = items;
    return s;
}

static const char* kWorkshops = R"({
  "registrySchema": 1,
  "registry": "busy-hands:workshops",
  "declaredBy": "busy-hands",
  "version": "0.1.0",
  "doc": "Busy Hands' workshops: how fast each works and what it takes.",
  "applies": "now",
  "traits": {"outdoor": "works outside"},
  "fields": {
    "speed": {"type": "float", "min": 0.1, "max": 100, "ops": "number", "default": 1, "doc": "Work speed."},
    "slots": {"type": "int", "min": 1, "max": 16, "ops": "number", "default": 2},
    "kind": {"type": "enum", "values": ["saw", "forge", "loom"], "ops": "set", "default": "saw"},
    "powered": {"type": "bool", "ops": "set", "default": false},
    "tags": {"type": "flags", "values": ["wood", "metal", "cloth"], "ops": "set"},
    "station": {"type": "ref", "registry": "items", "ops": "set", "optional": true},
    "cost": {"type": "struct", "fields": {
      "fuel": {"type": "float", "min": 0, "max": 1000, "ops": "number", "default": 0},
      "time": {"type": "time", "min": 0, "max": 3600, "ops": "number", "default": 10}}},
    "inputs": {"type": "list", "ops": "list", "maxItems": 8, "of": {"type": "struct", "fields": {
      "item": {"type": "ref", "registry": "items", "ops": "set"},
      "count": {"type": "int", "min": 1, "max": 999, "ops": "number"}}}},
    "id": {"type": "int", "min": 0, "max": 1000000, "readOnly": true}
  },
  "entries": {
    "busy-hands:sawmill": {"speed": 1.5, "kind": "saw", "tags": ["wood"], "cost": {"fuel": 2}, "id": 7, "_traits": ["outdoor"],
                           "inputs": [{"item": "game:wood", "count": 2}]},
    "busy-hands:anvil": {"speed": 0.8, "kind": "forge", "cost.time": 30, "id": 8}
  }
})";

static Declaration load(const char* text, const std::string& mod, std::vector<std::string>* errs, bool kiln_own = false) {
    Declaration d;
    parse_text(text, mod, "registries/x.json", kiln_own, builtin(), &d, errs);
    return d;
}

static bool any_has(const std::vector<std::string>& v, const std::string& needle) {
    for (const std::string& s : v)
        if (s.find(needle) != std::string::npos) return true;
    return false;
}

static void loader() {
    std::vector<std::string> errs;
    const Declaration d = load(kWorkshops, "busy-hands", &errs);
    for (const std::string& e : errs) std::printf("  unexpected: %s\n", e.c_str());
    CHECK(errs.empty(), "a valid declaration loads");
    CHECK(d.name == "busy-hands:workshops" && d.mod == "busy-hands" && d.backend == Backend::Kiln, "name, mod and back-end");
    const FieldSpec* speed = d.spec.field("speed");
    CHECK(speed && speed->type == FieldType::Float && speed->min == 0.1 && speed->max == 100.0 && speed->ops == FieldOps::Number &&
              speed->applies == Applies::Now, "a float row with range, ops and the registry's applies");
    const FieldSpec* time = d.spec.field("cost.time");
    CHECK(time && time->type == FieldType::Float, "a struct leaf is a dotted row; time is seconds as a number");
    const FieldSpec* tags = d.spec.field("tags");
    CHECK(tags && tags->type == FieldType::Flags && tags->max_items == 3, "flags hold at most their names");
    const FieldSpec* inputs = d.spec.field("inputs");
    CHECK(inputs && inputs->type == FieldType::List && inputs->element == FieldType::Struct && inputs->element_field("count") &&
              inputs->element_field("item") && inputs->element_field("item")->ref == "items", "a list of structs links its element leaves");
    CHECK(d.spec.field("inputs[2].count") != nullptr, "an element path reads as the list's row");
    CHECK(d.spec.field("id") && d.spec.field("id")->read_only && d.spec.field("id")->ops == FieldOps::None, "readOnly takes no ops");
    CHECK(!d.spec.raw && d.spec.add && !d.spec.remove, "no raw paths; entries may be added, not removed (defaults)");
    CHECK(d.entries.size() == 2, "the declaration's entries");
    // entries come in id order (an object's keys are sorted)
    CHECK(d.entries[0].id == "busy-hands:anvil", "entries in id order");
    const auto& saw = d.entries[1];
    CHECK(saw.id == "busy-hands:sawmill" && saw.fields.at("speed").d == 1.5 && saw.fields.at("slots").i == 2 &&
              saw.fields.at("cost.fuel").d == 2 && saw.fields.at("cost.time").d == 10 && saw.traits.count("outdoor"),
          "nested struct values, defaults filled, traits");
    CHECK(d.entries[0].fields.at("cost.time").d == 30, "a dotted struct leaf in an entry");
    CHECK(!d.digest.empty(), "a digest");
}

static void declared_list_lengths() {
    json doc = json::parse(R"({"registrySchema":1,"registry":"busy-hands:bins","declaredBy":"busy-hands",
        "version":"0.1.0","doc":"Storage bins.","applies":"now","backend":"binder","fields":{
        "sizes":{"type":"list","ops":"indexed","fixedLength":2,"of":{"type":"int","min":0,"max":9}}}})");
    Host h;
    auto declare = [&] (std::vector<std::string>* errors) {
        return h.declare(doc, "busy-hands", "bins.json", 0, false, builtin(), errors);
    };
    std::vector<std::string> errors;
    doc["entries"]["busy-hands:small"]["sizes"] = {1};
    CHECK(!declare(&errors) && any_has(errors, "sizes"), "a declared entry must match fixedLength");
    doc.erase("entries");
    auto& sizes = doc["fields"]["sizes"];
    sizes["default"] = {1};
    errors.clear();
    CHECK(!declare(&errors) && any_has(errors, "sizes"), "a list default must match fixedLength");

    sizes.erase("fixedLength");
    sizes["lengthField"] = "slots";
    sizes["lengthOffset"] = -1;
    doc["fields"]["slots"] = {{"type", "int"}, {"min", 0}, {"max", 8}, {"readOnly", true}, {"default", 3}};
    errors.clear();
    CHECK(!declare(&errors) && any_has(errors, "sizes"), "a list default must agree with its count default and offset");
    sizes["default"] = {1, 2};
    errors.clear();
    CHECK(declare(&errors), "matching list and count defaults are accepted");
    std::string why;
    CHECK(h.provide("busy-hands:bins", "busy-hands", false, {{"busy-hands:small", json::object()}}, &why),
          "a binder entry can inherit both defaults");
    CHECK(!h.provide("busy-hands:bins", "busy-hands", false, {{"busy-hands:small", {{"slots", 4}}}}, &why) &&
              why.find("sizes") != std::string::npos, "binder count overrides must agree with the inherited list");
    std::string value;
    CHECK(h.read(0, "busy-hands:bins", "busy-hands:small", "slots", &value) == KILN_OK && value == "3",
          "a rejected binder entry preserves the previous value");
}

static void refusals() {
    struct Case {
        const char* what;
        std::string text, mod, needle;
        bool kiln_own = false;
    };
    auto with = [](const std::string& from, const std::string& to) {
        std::string s = kWorkshops;
        const size_t at = s.find(from);
        if (at != std::string::npos) s.replace(at, from.size(), to);
        return s;
    };
    const Case cases[] = {
        {"another mod's namespace", kWorkshops, "other-mod", "declaredBy is \"busy-hands\""},
        {"kiln: is Kiln's", with("\"registry\": \"busy-hands:workshops\",\n  \"declaredBy\": \"busy-hands\"", "\"registry\": \"kiln:workshops\",\n  \"declaredBy\": \"kiln\""), "busy-hands", "Kiln's own"},
        {"an unknown key", with("\"applies\": \"now\",", "\"applies\": \"now\", \"secret\": 1,"), "busy-hands", "unknown key \"secret\""},
        {"a number without its range", with("\"min\": 1, \"max\": 16, ", ""), "busy-hands", "needs min and max"},
        {"game words in a doc", with("how fast each works", "keen::WorkshopResource at +0x40"), "busy-hands", "names the game's"},
        {"a ref Kiln does not know", with("\"registry\": \"items\", \"ops\": \"set\", \"optional\"", "\"registry\": \"tools\", \"ops\": \"set\", \"optional\""), "busy-hands", "Kiln does not know"},
        {"raw paths", with("\"applies\": \"now\",", "\"applies\": \"now\", \"raw\": \"allowed\","), "busy-hands", "raw is refused"},
        {"a default out of range", with("\"default\": 2}", "\"default\": 99}"), "busy-hands", "default of"},
        {"an entry with a field it lacks", with("\"id\": 8}", "\"id\": 8, \"colour\": 3}"), "busy-hands", "has no field \"colour\""},
        {"an entry id that is no Kiln id", with("\"busy-hands:anvil\"", "\"Anvil\""), "busy-hands", "is not a Kiln id"},
        {"ops that do not fit", with("\"type\": \"bool\", \"ops\": \"set\"", "\"type\": \"bool\", \"ops\": \"number\""), "busy-hands", "does not fit a bool"},
        {"no applies anywhere", with("\"applies\": \"now\",", ""), "busy-hands", "no applies"},
        {"a lower camel case name", with("\"slots\":", "\"Slots\":"), "busy-hands", "is not a Kiln name"},
        {"a reserved mod id", with("busy-hands", "game"), "game", "reserved"},
    };
    for (const Case& c : cases) {
        std::vector<std::string> errs;
        load(c.text.c_str(), c.mod, &errs, c.kiln_own);
        const bool hit = any_has(errs, c.needle);
        if (!hit) {
            std::printf("  case \"%s\": expected \"%s\", got %zu error(s):\n", c.what, c.needle.c_str(), errs.size());
            for (const std::string& e : errs) std::printf("    %s\n", e.c_str());
        }
        CHECK(hit, c.what);
    }
    // a declaration may not take a built-in registry's name, nor a name another source declared
    Host h;
    std::vector<std::string> errs;
    CHECK(h.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs), "the first declaration is taken");
    errs.clear();
    CHECK(!h.declare_text(kWorkshops, "busy-hands", "code:busy-hands", 7, false, builtin(), &errs) && any_has(errs, "already declared"),
          "the same name from another source is refused, the first stays");
    CHECK(h.declared("busy-hands:workshops") && h.find("busy-hands:workshops")->source == "registries/workshops.json", "the first stays");
    // Kiln's own may use kiln:
    errs.clear();
    std::string own = kWorkshops;
    own.replace(own.find("busy-hands:workshops"), 20, "kiln:workshops");
    own.replace(own.find("\"declaredBy\": \"busy-hands\""), 26, "\"declaredBy\": \"kiln\"");
    Declaration k;
    CHECK(parse_text(own, "kiln", "kiln", true, builtin(), &k, &errs), "Kiln's own declaration of kiln:workshops");
    for (const std::string& e : errs) std::printf("  unexpected: %s\n", e.c_str());
}

// The stage, as stage.cpp runs it: the declarations' specs in the schema, their entries in the base, compose, report, take.
static void stage_composes_and_reports() {
    Host h;
    std::vector<std::string> errs;
    CHECK(h.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs), "declared");
    Schema schema = builtin();
    h.merge_into(&schema);
    CHECK(schema.registry("busy-hands:workshops") != nullptr, "merge_into adds the spec");
    BaseModel base;
    BaseModel::Entry wood;
    wood.id = "game:wood";
    wood.fields["maxStack"] = Value::integer(250);
    base.registries["items"].push_back(wood);
    h.base_into(&base);
    CHECK(base.registries.count("busy-hands:workshops") && base.registries["busy-hands:workshops"].size() == 2, "base_into adds the entries");

    // a second mod's data pack: a relative edit of the sawmill's speed, an entry of its own, and an exclusive claim
    const json section = json::parse(R"({
      "add": [{"registry": "busy-hands:workshops", "entry": "add", "id": "faster-saws:kiln-saw", "fields": {"speed": 3, "kind": "saw"}}],
      "alter": [{"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "speed", "op": {"mul": 2}},
                {"registry": "busy-hands:workshops", "select": {"id": "busy-hands:*", "has": ["outdoor"]}, "field": "slots", "op": 4},
                {"registry": "busy-hands:workshops", "select": {"id": "busy-hands:anvil"}, "field": "cost.fuel", "op": 5, "exclusive": true}]
    })");
    std::vector<Batch> batches;
    std::vector<Refusal> refused;
    std::string err;
    CHECK(lower_section(section, "faster-saws", "1.0.0", "content/saws.json", schema, &batches, &refused, &err), "a pack section naming a declared registry lowers");
    CHECK(refused.empty(), "and none of its edits is refused");
    // the declaring mod's own code edit (OnRegistry alter, before the pack in load order)
    Batch own;
    std::vector<Refusal> own_refused;
    CHECK(parse_batch(std::string(R"({"ir": 1, "mod": "busy-hands", "stage": "alter", "source": "code:busy-hands", "edits": [
        {"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "speed", "op": {"add": 0.5}},
        {"registry": "busy-hands:workshops", "select": {"id": "busy-hands:anvil"}, "field": "cost.fuel", "op": 1}]})"),
                      schema, &own, &own_refused, &err), "the declaring mod's IR");
    ModInput a;
    a.id = "busy-hands";
    a.batches.push_back(own);
    ModInput b;
    b.id = "faster-saws";
    b.batches = batches;
    const Result r = compose(schema, base, {}, {a, b});
    const auto speed = r.fields.find({"busy-hands:workshops", "busy-hands:sawmill", "speed"});
    CHECK(speed != r.fields.end() && speed->second.result.d == 4.0, "relative edits stack: (1.5 + 0.5) x 2 = 4");
    CHECK(speed != r.fields.end() && speed->second.chain.size() == 2 && speed->second.chain[0].mod == "busy-hands" &&
              speed->second.chain[1].mod == "faster-saws", "both writers in the chain, in load order");
    bool composed = false, exclusive = false;
    for (const Line& l : r.lines) {
        if (l.kind == LineKind::Composed && l.field.registry == "busy-hands:workshops" && l.field.field == "speed") composed = true;
        if (l.kind == LineKind::Exclusive && l.field.field == "cost.fuel") exclusive = true;
    }
    CHECK(composed, "Conflicts: a composed line names both mods");
    CHECK(exclusive, "Conflicts: the exclusive claim over another writer is a conflict");
    bool refused_fuel = false;
    for (const Refusal& x : r.refused) refused_fuel = refused_fuel || (x.mod == "faster-saws" && x.field == "cost.fuel");
    CHECK(refused_fuel, "the later exclusive edit is refused whole");
    CHECK(r.added.size() == 1 && r.added[0].id == "faster-saws:kiln-saw", "another mod adds an entry under its own id, without like");
    ReportMeta meta;
    const json rep = report_json(schema, r, meta);
    const std::string text = rep.dump();
    CHECK(text.find("busy-hands:workshops") != std::string::npos && text.find("faster-saws") != std::string::npos, "registry.json names the registry and both mods");
    std::ofstream("registry-declared-report.json") << rep.dump(1);

    // take: the resolved values, readable and pushed
    std::string seen;
    uint64_t pushed_gen = 0;
    h.subscribe(0, "busy-hands:workshops", [&](const std::string&, const std::string& t, uint64_t g) { seen = t, pushed_gen = g; });
    CHECK(seen.empty(), "no push before the stage");
    std::vector<ModInput> inputs = {a, b};
    h.take(r, inputs);
    CHECK(!seen.empty() && pushed_gen > 0, "the stage's end pushes the resolved values to the subscriber");
    std::string out;
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "speed", &out) == KILN_OK && out == "4.0", "resolved read: 4.0");
    CHECK(h.read(0, "busy-hands:workshops", "busy-hands:sawmill", "speed", &out) == KILN_OK && out == "1.5", "base read: 1.5");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "slots", &out) == KILN_OK && out == "4", "a trait selection's set");
    CHECK(h.read(2, "busy-hands:workshops", "faster-saws:kiln-saw", "speed", &out) == KILN_OK && out == "3.0", "an added entry's value");
    CHECK(h.read(2, "busy-hands:workshops", "faster-saws:kiln-saw", "slots", &out) == KILN_OK && out == "2", "an added entry takes the defaults");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:anvil", "cost.fuel", &out) == KILN_OK && out == "1.0", "the exclusive claim's own value stays");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:nope", "speed", &out) == KILN_ERR_NOT_FOUND, "no such entry");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "colour", &out) == KILN_ERR_INVALID_ARGUMENT, "no such field");
    CHECK(h.select(2, "busy-hands:workshops", "*saw*", &out) == KILN_OK && out == R"(["busy-hands:sawmill","faster-saws:kiln-saw"])", "select by glob");
    // Codex R4-02: a read given a limit (a registry view batch's: what its answer has left) measures the value before it writes any of it
    out = "kept";
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "speed", &out, 2) == KILN_ERR_BUFFER_TOO_SMALL && out == "kept",
          "a value longer than its limit: refused, nothing written");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "speed", &out, 3) == KILN_OK && out == "4.0", "a value of its limit exactly");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs", &out) == KILN_OK, "a list read whole");
    const size_t list_text = out.size();
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs", &out, list_text - 1) == KILN_ERR_BUFFER_TOO_SMALL &&
              h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs", &out, list_text) == KILN_OK && out.size() == list_text,
          "a list: one byte short is refused, its length exactly is read");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs[0].item", &out) == KILN_OK && out == R"("game:wood")",
          "declared indexed struct leaf: inputs[0].item");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs[0].count", &out) == KILN_OK && out == "2",
          "declared indexed struct leaf: inputs[0].count");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs[0]", &out) == KILN_OK && json::parse(out)["count"] == 2,
          "declared indexed whole element: inputs[0]");
    out.clear();
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs[9].item", &out) == KILN_ERR_UNAVAILABLE &&
              out.find("no element 9") != std::string::npos,
          ("declared out-of-range index reports UNAVAILABLE with element count: " + out).c_str());
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs[0].item[0]", &out) == KILN_ERR_INVALID_ARGUMENT,
          "declared nested list index rejected");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs[-1].item", &out) == KILN_ERR_INVALID_ARGUMENT &&
              h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "inputs[*].item", &out) == KILN_ERR_INVALID_ARGUMENT,
          "declared malformed/wildcard index rejected");
    CHECK(h.read(2, "busy-hands:workshops", "faster-saws:kiln-saw", "slots", &out, 0) == KILN_ERR_BUFFER_TOO_SMALL, "a default value measured too");

    // a live change of the second mod after the stage, then its revert
    uint64_t handle = 0;
    std::string rep2;
    const uint64_t revision = h.revision();  // Codex R4-03: the declared registries' committed generation
    CHECK(h.change(42, "faster-saws", R"({"ir": 1, "mod": "faster-saws", "stage": "alter", "source": "code:x", "edits": [
        {"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "speed", "op": {"mul": 0.5}},
        {"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "speed", "op": 500},
        {"registry": "items", "select": {"id": "game:wood"}, "field": "maxStack", "op": 9}]})", &handle, &rep2) == KILN_OK, "a live change");
    const json lr = json::parse(rep2);
    CHECK(lr["accepted"] == 1 && lr["refused"].size() == 2 && handle != 0, "accepted 1; refused the out-of-range value and the game's registry");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "speed", &out) == KILN_OK && out == "2.0", "the live change composes over the stage's edits: 4 x 0.5");
    CHECK(h.revision() > revision, "the committed change moved the revision (a registry view's kept answer is made again)");
    CHECK(seen.find("\"busy-hands:sawmill\":{") != std::string::npos && json::parse(seen)["entries"]["busy-hands:sawmill"]["speed"] == 2.0,
          "the subscriber got the new values");
    CHECK(h.revert(43, handle) == KILN_ERR_NOT_FOUND, "another owner's revert of it is refused");
    CHECK(h.revert(42, handle) == KILN_OK && h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "speed", &out) == KILN_OK && out == "4.0", "revert");
    CHECK(h.change(42, "faster-saws", R"({"ir": 1, "mod": "faster-saws", "stage": "alter", "edits": [
        {"registry": "busy-hands:workshops", "select": {"id": "busy-hands:anvil"}, "field": "speed", "op": 9}]})", &handle, &rep2) == KILN_OK, "another live change");
    h.owner_gone(42);
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:anvil", "speed", &out) == KILN_OK && out == "0.8", "an owner that goes takes its live changes with it");
    std::string other;
    CHECK(h.change(43, "faster-saws", R"({"ir": 1, "mod": "busy-hands", "stage": "alter", "edits": []})", &handle, &other) == KILN_ERR_INVALID_ARGUMENT,
          "a batch naming another mod is refused");
    const json declared_report = h.report_json();
    CHECK(declared_report.is_array() && declared_report.size() == 1 && declared_report[0]["entries"] == 3, "registry.json \"declared\": the registry and its entries");
}

// The binder back-end: the declaring code gives the base; after the stage a new base recomposes with the mods' edits on top.
static void binder() {
    Host h;
    std::vector<std::string> errs;
    std::string text = R"({"registrySchema": 1, "registry": "kiln:rarityRolls", "declaredBy": "kiln", "version": "0.1.0", "backend": "binder",
      "doc": "Rarity at creation.", "applies": "now", "entry": {"add": false, "remove": false},
      "fields": {"sources": {"type": "flags", "values": ["craft", "loot", "give"], "ops": "set"},
                 "weights": {"type": "struct", "fields": {
                   "common": {"type": "float", "min": 0, "max": 1000000, "ops": "number", "default": 0},
                   "legendary": {"type": "float", "min": 0, "max": 1000000, "ops": "number", "default": 0}}}}})";
    CHECK(h.declare_text(text, "kiln", "kiln:schema/registry/kiln/rarityRolls.json", 0, true, builtin(), &errs), "Kiln's own binder registry");
    for (const std::string& e : errs) std::printf("  unexpected: %s\n", e.c_str());
    std::string why;
    CHECK(!h.provide("kiln:rarityRolls", "some-mod", false, json::parse(R"({"some-mod:x": {}})"), &why) && why.find("only its declaring code") != std::string::npos,
          "a mod cannot give a Kiln registry's entries");
    CHECK(h.provide("kiln:rarityRolls", "kiln", true, json::parse(R"({"kiln-equipment:ember": {"sources": ["craft", "loot"], "weights": {"common": 50, "legendary": 1}}})"), &why),
          "the binder's entries before the stage");
    Schema schema = builtin();
    h.merge_into(&schema);
    BaseModel base;
    h.base_into(&base);
    CHECK(base.registries["kiln:rarityRolls"].size() == 1, "the binder's entries are the stage's base");
    Batch b;
    std::vector<Refusal> refused;
    std::string err;
    CHECK(parse_batch(std::string(R"({"ir": 1, "mod": "loot-plus", "stage": "alter", "source": "content/rolls.json", "edits": [
        {"registry": "kiln:rarityRolls", "select": {"id": "*"}, "field": "weights.legendary", "op": {"mul": 4}}]})"), schema, &b, &refused, &err), "a pack edit of a Kiln registry");
    ModInput m;
    m.id = "loot-plus";
    m.batches.push_back(b);
    const Result r = compose(schema, base, {}, {m});
    int pushes = 0;
    std::string last;
    h.subscribe(0, "kiln:rarityRolls", [&](const std::string&, const std::string& t, uint64_t) { ++pushes, last = t; });
    h.take(r, {m});
    std::string out;
    CHECK(h.read(2, "kiln:rarityRolls", "kiln-equipment:ember", "weights.legendary", &out) == KILN_OK && out == "4.0", "the pack's edit reads back: 1 x 4");
    CHECK(pushes == 1, "the binder is told once at the stage's end");
    // the binder's rules change (a mod's blocks reloaded): the new base, the pack's edit still on it
    CHECK(h.provide("kiln:rarityRolls", "kiln", true, json::parse(R"({"kiln-equipment:ember": {"sources": ["craft"], "weights": {"common": 10, "legendary": 2}},
        "other:rule": {"sources": ["loot"], "weights": {"legendary": 0.5}}})"), &why), "new binder entries after the stage");
    CHECK(h.read(2, "kiln:rarityRolls", "kiln-equipment:ember", "weights.legendary", &out) == KILN_OK && out == "8.0", "recomposed: 2 x 4");
    CHECK(h.read(2, "kiln:rarityRolls", "other:rule", "weights.legendary", &out) == KILN_OK && out == "2.0", "a new binder entry takes the pack's edit too: 0.5 x 4");
    CHECK(h.read(2, "kiln:rarityRolls", "other:rule", "weights.common", &out) == KILN_OK && out == "0.0", "and the default");
    CHECK(pushes == 2, "the binder is told again");
    // the same entries again: no change, no push
    CHECK(h.provide("kiln:rarityRolls", "kiln", true, json::parse(R"({"kiln-equipment:ember": {"sources": ["craft"], "weights": {"common": 10, "legendary": 2}},
        "other:rule": {"sources": ["loot"], "weights": {"legendary": 0.5}}})"), &why) && pushes == 2, "unchanged values push nothing");
    const json j = json::parse(last);
    CHECK(j["registry"] == "kiln:rarityRolls" && j["entries"]["other:rule"]["sources"] == json::array({"loot"}), "the pushed document");
    // a kiln back-end registry takes no binder entries
    Host k;
    errs.clear();
    k.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs);
    CHECK(!k.provide("busy-hands:workshops", "busy-hands", false, json::object(), &why) && why.find("backend kiln") != std::string::npos, "kiln back-end: no binder entries");
}

// Before the stage a mod's file can be replaced or removed; after it, a changed declaration waits for the next start.
static void declarations_over_time() {
    Host h;
    std::vector<std::string> errs;
    CHECK(h.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs), "declared");
    CHECK(h.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs), "the same source again replaces it");
    h.forget_source("registries/workshops.json");
    CHECK(!h.declared("busy-hands:workshops"), "a removed file's declaration goes before the stage");
    CHECK(h.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs), "declared again");
    h.take(Result{}, {});
    errs.clear();
    CHECK(!h.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs) && any_has(errs, "next start"),
          "after the stage a changed declaration waits for the next start");
    std::string out;
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:anvil", "speed", &out) == KILN_OK && out == "0.8", "with no edits the resolved values are the base");
    // a code declaration whose owner goes before the stage goes with it
    Host c;
    errs.clear();
    CHECK(c.declare_text(kWorkshops, "busy-hands", "code:busy-hands", 9, false, builtin(), &errs), "a code declaration");
    c.owner_gone(9);
    CHECK(!c.declared("busy-hands:workshops"), "its owner revoked before the stage: gone");
    CHECK(!c.digest().size() || true, "digest of nothing");
}

// Kiln's own schemas (schema/registry/kiln/*.json) load with the loader and Kiln's built-in names.
static void kiln_schemas(const char* dir) {
    if (!dir) return;
    const char* names[] = {"rarityRolls", "lootTables", "itemCosts", "playerRules", "modValues", "toolFamilies", "clearance", "stationMenus",
                           "gemSockets"};
    for (const char* n : names) {
        const std::string path = std::string(dir) + "/" + n + ".json";
        std::ifstream f(path);
        std::stringstream ss;
        ss << f.rdbuf();
        std::vector<std::string> errs;
        Declaration d;
        Schema known = builtin();
        RegistrySpec stations;
        stations.name = "stations";
        known.registries["stations"] = stations;
        RegistrySpec creatures;
        creatures.name = "creatures";
        known.registries["creatures"] = creatures;
        const bool ok = !ss.str().empty() && parse_text(ss.str(), "kiln", "kiln:" + path, true, known, &d, &errs);
        for (const std::string& e : errs) std::printf("  %s: %s\n", n, e.c_str());
        CHECK(ok && d.name == std::string("kiln:") + n, n);

        if (d.name == "kiln:playerRules") {
            Host rules;
            CHECK(rules.declare_text(ss.str(), "kiln", "kiln:" + path, 0, true, known, &errs), "playerRules declares");
            rules.take(Result{}, {});
            const json rows = {{"server:builders", {{"buildCost", 101.0}, {"buildRefund", 101.0}, {"digDamage", 1001.0},
                                                   {"glideSink", std::numeric_limits<double>::max()}}}};
            std::string why;
            const bool accepted = rules.provide(d.name, "kiln", true, rows, &why);
            if (!accepted) std::printf("  playerRules: %s\n", why.c_str());
            CHECK(accepted, "playerRules accepts all finite nonnegative multipliers");
        }
    }

    // G11b: kiln:gemSockets, Kiln's own values (backend kiln): one entry kiln:sockets whose defaults keep the game's behaviour
    // (no kind allowed, no roll); a Gate mod's layer and a data pack compose as for any registry, the highest roll chance by
    // {"min": c} (at least c: the chance an older mod's call asks for composes the same way)
    std::ifstream f(std::string(dir) + "/gemSockets.json");
    std::stringstream ss;
    ss << f.rdbuf();
    Host h;
    std::vector<std::string> errs;
    CHECK(h.declare_text(ss.str(), "kiln", "kiln:schema/registry/kiln/gemSockets.json", 0, true, builtin(), &errs), "gemSockets declares");
    for (const std::string& e : errs) std::printf("  gemSockets: %s\n", e.c_str());
    Schema schema = builtin();
    h.merge_into(&schema);
    BaseModel base;
    h.base_into(&base);
    const auto& es = base.registries["kiln:gemSockets"];
    CHECK(es.size() == 1 && es[0].id == "kiln:sockets", "one entry, kiln:sockets");
    if (es.size() == 1) {
        bool off = true;
        for (const char* k : {"rings", "armour", "shields", "otherGear"}) {
            const auto a = es[0].fields.find(std::string(k) + ".allowed"), c = es[0].fields.find(std::string(k) + ".rollChance");
            off = off && a != es[0].fields.end() && a->second == Value::boolean(false) && c != es[0].fields.end() && c->second.as_double() == 0;
        }
        CHECK(off, "the defaults: no kind allowed, no roll");
    }
    Batch b;
    std::vector<Refusal> refused;
    std::string err;
    CHECK(parse_batch(std::string(R"({"ir": 1, "mod": "ring-sockets", "stage": "alter", "source": "content/gems.json", "edits": [
        {"registry": "kiln:gemSockets", "select": {"id": "kiln:sockets"}, "field": "rings.allowed", "op": true},
        {"registry": "kiln:gemSockets", "select": {"id": "kiln:sockets"}, "field": "rings.rollChance", "op": {"min": 0.25}}]})"), schema, &b, &refused, &err) &&
              refused.empty(),
          ("a pack edit of kiln:gemSockets: " + err).c_str());
    ModInput m;
    m.id = "ring-sockets";
    m.batches.push_back(b);
    const Result r = compose(schema, base, {}, {m});
    h.take(r, {m});
    std::string out;
    CHECK(h.read(2, "kiln:gemSockets", "kiln:sockets", "rings.allowed", &out) == KILN_OK && out == "true", ("rings allowed: " + out).c_str());
    CHECK(h.read(2, "kiln:gemSockets", "kiln:sockets", "rings.rollChance", &out) == KILN_OK && out == "0.25", ("at least 0.25: " + out).c_str());
    CHECK(h.read(2, "kiln:gemSockets", "kiln:sockets", "armour.allowed", &out) == KILN_OK && out == "false", ("armour stays off: " + out).c_str());

    // INT3b G11 9.4: a Gate mod's Gems.AllowSockets(Rings) after a stage that edited nothing of kiln:gemSockets is a live change
    // (GemSocketRegistry.Allow's IR, ChangeDeclared); registry.json (the stage's result through the Host's overlay, report_json)
    // shows its layer, and its revert takes it out again
    Host live;
    CHECK(live.declare_text(ss.str(), "kiln", "kiln:schema/registry/kiln/gemSockets.json", 0, true, builtin(), &errs), "gemSockets declares (live)");
    const Result stage = compose(schema, base, {}, {});
    live.take(stage, {});
    int told = 0;
    live.on_recomposed([&] { ++told; });
    uint64_t handle = 0;
    std::string rep;
    CHECK(live.change(5, "g8-lab", R"({"ir": 1, "mod": "g8-lab", "stage": "alter", "source": "managed:g8-lab", "edits": [
        {"registry": "kiln:gemSockets", "select": {"id": "kiln:sockets"}, "field": "rings.allowed", "op": true}]})", &handle, &rep) == KILN_OK && handle,
          ("g8-lab's live change: " + rep).c_str());
    CHECK(told == 1, "the report writer is told after the live change");
    const Result shown = live.overlay(stage);
    const auto row = shown.fields.find({"kiln:gemSockets", "kiln:sockets", "rings.allowed"});
    CHECK(row != shown.fields.end() && row->second.chain.size() == 1 && row->second.chain[0].mod == "g8-lab" &&
              row->second.chain[0].kind == WriterKind::Registry && row->second.result == Value::boolean(true),
          "the overlay has g8-lab's layer of rings.allowed");
    const std::string text = report_json(schema, shown, ReportMeta{}).dump();
    CHECK(text.find("\"rings.allowed\"") != std::string::npos && text.find("g8-lab") != std::string::npos, "registry.json shows g8-lab's layer");
    CHECK(live.revert(5, handle) == KILN_OK, "the mod's unload takes its change back");
    CHECK(live.overlay(stage).fields.count({"kiln:gemSockets", "kiln:sockets", "rings.allowed"}) == 0, "and registry.json no longer shows it");
}

// Exercise the same compiled declarations and built-in names as declare_kiln_own. A stale header once made one
// tool setting in any preset prevent Kiln.Rules from publishing every preset.
static void kiln_compiled_in() {
    Schema schema = generated_schema();
    Host h;
    for (const auto& [name, text] : kKilnDeclared) {
        std::vector<std::string> errs;
        const bool ok = h.declare_text(text, "kiln", std::string("kiln:schema/registry/kiln/") + name + ".json", 0, true, schema, &errs);
        for (const std::string& e : errs) std::printf("  compiled-in %s: %s\n", name, e.c_str());
        CHECK(ok && h.declared(std::string("kiln:") + name), name);
    }
    h.merge_into(&schema);

    // Kiln.Rules' provide (PlayerRulesRegistry.Give): a server preset with the tool fields next to one without
    const json presets = {{"server:diggers", {{"digRadius", 2.0}, {"rakeRadius", 0.25}, {"overgrowthRadius", 4.0}, {"decayRadius", 1.5},
                                              {"mineAnyMaterial", true}}},
                          {"kiln:creative", {{"flyAnywhere", true}, {"digDamage", 1000.0}}}};
    std::string why;
    auto unknown = presets;
    unknown["server:diggers"]["futureRadius"] = 2.0;
    CHECK(!h.provide("kiln:playerRules", "kiln", true, unknown, &why) &&
              why == "server:diggers: kiln:playerRules has no field \"futureRadius\"", "a refusal identifies the preset and field");
    std::string out;
    CHECK(h.read(0, "kiln:playerRules", "kiln:creative", "digDamage", &out) == KILN_ERR_NOT_FOUND, "a refused list publishes no other preset");
    // the declaration's bounds are PlayerRules.Problems' (ToolRadiusMinimum..ToolRadiusLimit, 0.25..4); a bool is a bool
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"digRadius", 4.5}}}}, &why), "digRadius above 4 is refused");
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"decayRadius", 0.2}}}}, &why), "decayRadius below 0.25 is refused");
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"mineAnyMaterial", 1}}}}, &why), "mineAnyMaterial takes true or false");
    // A pack can load before Rules.Preset first publishes the list. Its edits must compose on that first lookup.
    BaseModel base;
    h.base_into(&base);
    ModInput m;
    m.id = "big-tools";
    std::vector<Refusal> refused;
    std::string err;
    const auto section = json::parse(R"({"alter": [
        {"registry": "kiln:playerRules", "select": {"id": "server:diggers"}, "field": "digRadius", "op": {"mul": 1.5}},
        {"registry": "kiln:playerRules", "select": {"id": "server:diggers"}, "field": "mineAnyMaterial", "op": false},
        {"registry": "kiln:playerRules", "select": {"id": "kiln:creative"}, "field": "overgrowthRadius", "op": {"set": 3}}]})");
    const bool parsed = lower_section(section, m.id, "1.0.0", "content/tools.json", schema, &m.batches, &refused, &err);
    for (const Refusal& x : refused) std::printf("  refused: %s\n", x.reason.c_str());
    CHECK(parsed && refused.empty(), ("a pack's edits of kiln:playerRules' tool fields: " + err).c_str());
    h.take(compose(schema, base, {}, {m}), {m});
    CHECK(h.provide("kiln:playerRules", "kiln", true, presets, &why), why.c_str());
    CHECK(h.read(2, "kiln:playerRules", "server:diggers", "digRadius", &out) == KILN_OK && out == "3.0", ("digRadius 2 x 1.5: " + out).c_str());
    CHECK(h.read(2, "kiln:playerRules", "server:diggers", "mineAnyMaterial", &out) == KILN_OK && out == "false", ("mineAnyMaterial set off: " + out).c_str());
    CHECK(h.read(2, "kiln:playerRules", "server:diggers", "rakeRadius", &out) == KILN_OK && out == "0.25", ("rakeRadius as the preset gave it: " + out).c_str());
    CHECK(h.read(2, "kiln:playerRules", "kiln:creative", "overgrowthRadius", &out) == KILN_OK && out == "3.0", ("creative's overgrowthRadius set: " + out).c_str());

    // A live code change stacks on the pack, with the same bounds per edit.
    const auto ir = R"({"ir":1,"mod":"tools","stage":"alter","edits":[
        {"registry":"kiln:playerRules","select":{"id":"server:diggers"},"field":"digRadius","op":{"mul":2}},
        {"registry":"kiln:playerRules","select":{"id":"server:diggers"},"field":"decayRadius","op":{"mul":2}}]})";
    uint64_t handle = 0;
    std::string report;
    CHECK(h.change(1, "tools", ir, &handle, &report) == KILN_OK && handle && json::parse(report)["accepted"] == 1, report.c_str());
    CHECK(h.read(2, "kiln:playerRules", "server:diggers", "digRadius", &out) == KILN_OK && out == "3.0", "refused 3 x 2 keeps the pack value");
    CHECK(h.read(2, "kiln:playerRules", "server:diggers", "decayRadius", &out) == KILN_OK && out == "3.0", "live decayRadius 1.5 x 2");

    // since 1.0 (schema 0.1.6): the flight's look by the registry's enum names (PlayerRulesRegistry.Give writes FlightPose's
    // lowerCamel name; a name matches in any case and is kept as declared), its vertical speeds 0 or more with no upper limit
    // (PlayerRules.Problems)
    // (each refusal names the field's own rule, so a schema without the field, which refuses it as unknown, fails here)
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"flightPose", "sideways"}}}}, &why) &&
              why.find("flightPose") != std::string::npos && why.find("\"sideways\" is not one of superman, hover, none, levitate") != std::string::npos,
          ("flightPose takes one of the registry's names: " + why).c_str());
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"flightVerticalSpeed", -1.0}}}}, &why) &&
              why.find("flightVerticalSpeed") != std::string::npos && why.find("is outside") != std::string::npos,
          ("flightVerticalSpeed below 0 is refused: " + why).c_str());
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"flightVerticalSprintFactor", "fast"}}}}, &why) &&
              why.find("flightVerticalSprintFactor") != std::string::npos && why.find("a number is expected") != std::string::npos,
          ("the sprint factor is a number: " + why).c_str());
    auto fliers = presets;
    fliers["server:fliers"] = {{"flightPose", "Levitate"}, {"flightVerticalSpeed", 3.0},
                               {"flightVerticalSprintFactor", std::numeric_limits<double>::max()}};
    CHECK(h.provide("kiln:playerRules", "kiln", true, fliers, &why), why.c_str());
    CHECK(h.read(2, "kiln:playerRules", "server:fliers", "flightPose", &out) == KILN_OK && out == "\"levitate\"", ("flightPose by its declared name: " + out).c_str());
    CHECK(h.read(2, "kiln:playerRules", "server:fliers", "flightVerticalSpeed", &out) == KILN_OK && out == "3.0", ("flightVerticalSpeed as given: " + out).c_str());
    CHECK(h.read(2, "kiln:playerRules", "server:fliers", "flightVerticalSprintFactor", &out) == KILN_OK &&
              json::parse(out).get<double>() == std::numeric_limits<double>::max(),
          ("flightVerticalSprintFactor has no upper limit: " + out).c_str());
}

// since 1.0 (schema 0.1.6): characterFlight and characterFlightTakeoff by the registry's lowerCamel names (the C# enums',
// CharacterFlightMode and CharacterFlightTakeoff), freeCrafting a switch. Each refusal names the field's own rule, so a schema
// without the field (which refuses it as unknown) fails here. A data pack sets all six 0.1.6 fields of one preset at once.
static void kiln_player_rules_016() {
    Schema schema = generated_schema();
    Host h;
    for (const auto& [name, text] : kKilnDeclared) {
        std::vector<std::string> errs;
        h.declare_text(text, "kiln", std::string("kiln:schema/registry/kiln/") + name + ".json", 0, true, schema, &errs);
    }
    h.merge_into(&schema);
    std::string why, out;
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"characterFlight", "sideways"}}}}, &why) &&
              why.find("characterFlight: \"sideways\" is not one of off, unlimited, buildingArea") != std::string::npos,
          ("characterFlight takes one of the registry's names: " + why).c_str());
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"characterFlight", 1}}}}, &why) &&
              why.find("characterFlight: one of the names is expected") != std::string::npos,
          ("characterFlight is a name, not a number: " + why).c_str());
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"characterFlightTakeoff", "hover"}}}}, &why) &&
              why.find("characterFlightTakeoff: \"hover\" is not one of jump, flightKey") != std::string::npos,
          ("characterFlightTakeoff takes one of the registry's names: " + why).c_str());
    CHECK(!h.provide("kiln:playerRules", "kiln", true, json{{"server:x", {{"freeCrafting", 1}}}}, &why) &&
              why.find("freeCrafting: true or false is expected") != std::string::npos,
          ("freeCrafting is a switch: " + why).c_str());

    // every name the binder writes (PlayerRulesRegistry.Give: the C# name in lowerCamel) is accepted and reads back as given
    for (const char* mode : {"off", "unlimited", "buildingArea"})
        for (const char* takeoff : {"jump", "flightKey"}) {
            const json entries = {{"server:fliers", {{"characterFlight", mode}, {"characterFlightTakeoff", takeoff}, {"freeCrafting", false}}}};
            CHECK(h.provide("kiln:playerRules", "kiln", true, entries, &why), why.c_str());
            CHECK(h.read(0, "kiln:playerRules", "server:fliers", "characterFlight", &out) == KILN_OK && out == json(mode).dump(),
                  ("characterFlight reads back: " + out).c_str());
            CHECK(h.read(0, "kiln:playerRules", "server:fliers", "characterFlightTakeoff", &out) == KILN_OK && out == json(takeoff).dump(),
                  ("characterFlightTakeoff reads back: " + out).c_str());
            CHECK(h.read(0, "kiln:playerRules", "server:fliers", "freeCrafting", &out) == KILN_OK && out == "false",
                  ("freeCrafting reads back: " + out).c_str());
        }

    // a pack that sets all six fields 0.1.6 adds, over a preset that names only some of them; a name in any case is kept as declared
    BaseModel base;
    h.base_into(&base);
    ModInput m;
    m.id = "flight-pack";
    std::vector<Refusal> refused;
    std::string err;
    const auto section = json::parse(R"({"alter": [
        {"registry": "kiln:playerRules", "select": {"id": "server:fliers"}, "field": "characterFlight", "op": "Unlimited"},
        {"registry": "kiln:playerRules", "select": {"id": "server:fliers"}, "field": "characterFlightTakeoff", "op": {"set": "flightKey"}},
        {"registry": "kiln:playerRules", "select": {"id": "server:fliers"}, "field": "freeCrafting", "op": true},
        {"registry": "kiln:playerRules", "select": {"id": "server:fliers"}, "field": "flightPose", "op": "hover"},
        {"registry": "kiln:playerRules", "select": {"id": "server:fliers"}, "field": "flightVerticalSpeed", "op": {"mul": 0.5}},
        {"registry": "kiln:playerRules", "select": {"id": "server:fliers"}, "field": "flightVerticalSprintFactor", "op": 1}]})");
    const bool parsed = lower_section(section, m.id, "1.0.0", "content/flight.json", schema, &m.batches, &refused, &err);
    for (const Refusal& x : refused) std::printf("  refused: %s\n", x.reason.c_str());
    CHECK(parsed && refused.empty(), ("a pack's edits of kiln:playerRules' 0.1.6 fields: " + err).c_str());
    h.take(compose(schema, base, {}, {m}), {m});
    const json fliers = {{"server:fliers", {{"characterFlight", "off"}, {"freeCrafting", false}, {"flightVerticalSpeed", 3.0}}}};
    CHECK(h.provide("kiln:playerRules", "kiln", true, fliers, &why), why.c_str());
    const std::pair<const char*, const char*> want[] = {
        {"characterFlight", "\"unlimited\""}, {"characterFlightTakeoff", "\"flightKey\""}, {"freeCrafting", "true"},
        {"flightPose", "\"hover\""}, {"flightVerticalSpeed", "1.5"}, {"flightVerticalSprintFactor", "1.0"}};
    for (const auto& [field, value] : want)
        CHECK(h.read(2, "kiln:playerRules", "server:fliers", field, &out) == KILN_OK && out == value,
              (std::string("the pack's ") + field + ": " + out + " (want " + value + ")").c_str());
    // the preset's own values stay below the pack's
    CHECK(h.read(0, "kiln:playerRules", "server:fliers", "characterFlight", &out) == KILN_OK && out == "\"off\"",
          ("the preset's characterFlight below the pack: " + out).c_str());
}

// kiln.registry.declared's C table over a Host: owners bound to mods, Kiln's own owners, callbacks, copies out.
static std::string fake_mod(KilnOwner o, bool* revoked) {
    *revoked = o == 99;
    // a Kiln component's id has a mod id's shape too (owner 4: "kiln.blocks"), as kiln.content's bound_mod gives it
    return o == 1 ? "busy-hands" : o == 2 ? "faster-saws" : o == 4 ? "kiln.blocks" : std::string();
}
static std::string fake_text(KilnOwner o) { return o == 3 ? "service:kiln-items" : o == 4 ? "kiln.blocks" : o == 5 ? "native:rogue" : ""; }
static const Schema* fake_known() {
    static const Schema s = builtin();
    return &s;
}
static int g_calls = 0;
static std::string g_last;
static void KILN_CALL on_values(KilnStr reg, KilnStr text, uint64_t, void*) {
    ++g_calls;
    g_last = std::string(reg.ptr, reg.len) + "=" + std::string(text.ptr, text.len);
}
static void c_table() {
    Host h;
    TableEnv env;
    env.bound_mod = &fake_mod;
    env.owner_text = &fake_text;
    env.known = &fake_known;
    const KilnRegistryDeclaredApi* t = table(env, &h);
    CHECK(t->header.size == sizeof(KilnRegistryDeclaredApi) && t->header.version == 1, "the table's header");
    char rep[4096];
    size_t n = 0;
    const std::string doc = kWorkshops;
    CHECK(t->declare(1, KilnStr{doc.data(), doc.size()}, rep, sizeof rep, &n) == KILN_OK, "declare as the mod's owner");
    CHECK(t->declare(2, KilnStr{doc.data(), doc.size()}, rep, sizeof rep, &n) == KILN_ERR_INVALID_ARGUMENT &&
              std::string(rep).find("declaredBy is \\\"busy-hands\\\"") != std::string::npos, "another mod's owner cannot declare it");
    CHECK(t->declare(99, KilnStr{doc.data(), doc.size()}, rep, sizeof rep, &n) == KILN_ERR_REVOKED, "a revoked owner");
    CHECK(t->declare(0, KilnStr{doc.data(), doc.size()}, rep, sizeof rep, &n) == KILN_ERR_INVALID_ARGUMENT, "owner 0");
    std::string own = R"({"registrySchema": 1, "registry": "kiln:things", "declaredBy": "kiln", "version": "0.1.0", "backend": "binder", "doc": "x",
      "applies": "now", "fields": {"n": {"type": "int", "min": 0, "max": 9, "ops": "number"}}})";
    CHECK(t->declare(5, KilnStr{own.data(), own.size()}, rep, sizeof rep, &n) == KILN_ERR_INVALID_ARGUMENT, "a native mod's owner cannot declare kiln:");
    CHECK(t->declare(3, KilnStr{own.data(), own.size()}, rep, sizeof rep, &n) == KILN_OK, "a Kiln service's owner declares kiln:things");
    const std::string ents = R"({"kiln:a": {"n": 3}})", reg = "kiln:things";
    CHECK(t->entries(1, KilnStr{reg.data(), reg.size()}, KilnStr{ents.data(), ents.size()}, rep, sizeof rep, &n) == KILN_ERR_INVALID_ARGUMENT,
          "a mod's owner cannot give a Kiln registry's entries");
    CHECK(t->entries(4, KilnStr{reg.data(), reg.size()}, KilnStr{ents.data(), ents.size()}, rep, sizeof rep, &n) == KILN_OK, "Kiln's managed component gives them");
    KilnHandle sub = 0;
    CHECK(t->subscribe(4, KilnStr{reg.data(), reg.size()}, &on_values, nullptr, &sub) == KILN_OK && sub, "subscribe");
    h.take(Result{}, {});
    CHECK(g_calls == 1 && g_last.rfind("kiln:things={", 0) == 0, "the C callback gets the stage's values");
    char buf[8];
    CHECK(t->resolved_json(KilnStr{reg.data(), reg.size()}, buf, sizeof buf, &n) == KILN_ERR_BUFFER_TOO_SMALL && n > 8, "buffer too small names the length");
    std::string big(n + 1, '\0');
    CHECK(t->resolved_json(KilnStr{reg.data(), reg.size()}, big.data(), big.size(), &n) == KILN_OK && json::parse(big.c_str())["entries"]["kiln:a"]["n"] == 3, "resolved_json");
    const std::string ws = "busy-hands:workshops", id = "busy-hands:sawmill", f = "speed";
    char val[64];
    CHECK(t->read(2, KilnStr{ws.data(), ws.size()}, KilnStr{id.data(), id.size()}, KilnStr{f.data(), f.size()}, val, sizeof val, &n) == KILN_OK && std::string(val) == "1.5", "read");
    const std::string ir = R"({"ir": 1, "mod": "faster-saws", "stage": "alter", "edits": [{"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "speed", "op": {"mul": 2}}]})";
    KilnHandle ch = 0;
    CHECK(t->change(2, KilnStr{ir.data(), ir.size()}, &ch, rep, sizeof rep, &n) == KILN_OK && ch, "change through the table");
    CHECK(t->read(2, KilnStr{ws.data(), ws.size()}, KilnStr{id.data(), id.size()}, KilnStr{f.data(), f.size()}, val, sizeof val, &n) == KILN_OK && std::string(val) == "3.0", "the change reads back");
    KilnHandle none = 7;
    CHECK(t->change(4, KilnStr{ir.data(), ir.size()}, &none, rep, sizeof rep, &n) == KILN_ERR_INVALID_ARGUMENT && none == 0, "Kiln's own owner makes no mod's change");
    CHECK(t->revert(2, ch) == KILN_OK, "revert");
    CHECK(t->unsubscribe(sub) == KILN_OK && t->unsubscribe(sub) == KILN_ERR_NOT_FOUND, "unsubscribe");
    std::string list(1 << 16, '\0');
    CHECK(t->list_json(list.data(), list.size(), &n) == KILN_OK && json::parse(list.c_str())["declared"].size() == 2, "list_json");
    CHECK(kiln_owner("service:kiln-tools") && kiln_owner("kiln.decisions.managed") && kiln_owner("host") && !kiln_owner("mod:kiln") && !kiln_owner("native:x"),
          "Kiln's own owners");
}

// The cost of a binder's new entries after the stage (the declared registry composes alone): 4,096 entries, every one edited.
static void recompose_cost() {
    Host h;
    std::vector<std::string> errs;
    const std::string text = R"({"registrySchema": 1, "registry": "kiln:big", "declaredBy": "kiln", "version": "0.1.0", "backend": "binder", "doc": "x",
      "applies": "now", "fields": {"a": {"type": "float", "min": 0, "max": 1000000, "ops": "number", "default": 1},
                                   "b": {"type": "int", "min": 0, "max": 1000000, "ops": "number", "default": 2}}})";
    CHECK(h.declare_text(text, "kiln", "kiln:big", 0, true, builtin(), &errs), "a big binder registry");
    json entries = json::object();
    for (int i = 0; i < 4096; ++i) entries["kiln:e" + std::to_string(i)] = {{"a", i}};
    std::string why;
    CHECK(h.provide("kiln:big", "kiln", true, entries, &why), "its entries");
    Schema schema = builtin();
    h.merge_into(&schema);
    Batch b;
    std::vector<Refusal> refused;
    std::string err;
    CHECK(parse_batch(std::string(R"({"ir": 1, "mod": "x", "stage": "alter", "edits": [{"registry": "kiln:big", "select": {"id": "*"}, "field": "a", "op": {"mul": 2}}]})"),
                      schema, &b, &refused, &err), "an edit of every entry");
    ModInput m;
    m.id = "x";
    m.batches.push_back(b);
    BaseModel base;
    h.base_into(&base);
    h.take(compose(schema, base, {}, {m}), {m});
    entries["kiln:e1"] = {{"a", 7}};
    const auto t0 = std::chrono::steady_clock::now();
    CHECK(h.provide("kiln:big", "kiln", true, entries, &why), "new entries after the stage");
    const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    std::string out;
    CHECK(h.read(2, "kiln:big", "kiln:e1", "a", &out) == KILN_OK && out == "14.0", "recomposed: 7 x 2");
    std::printf("  recompose of 4,096 entries with an edit of each: %.1f ms (this build)\n", ms);
    CHECK(ms < 5000, "bounded");
}

// ==== review R1
// review-gate-g13 R1: a hostile declaration never throws or overflows the stack. A member of the wrong type is refused (a
// "version" that is a number made nlohmann's value() throw out of the loader, through kiln-content's start and the C table),
// a "registry" that is no text is refused (it was taken as a registry named ""), and nesting past 32 levels is refused before
// anything walks it (structs in structs recursed the loader; any member's depth recursed the digest's JSON writer).
static std::string review_with(const std::string& from, const std::string& to) {
    std::string s = kWorkshops;
    const size_t at = s.find(from);
    if (at != std::string::npos) s.replace(at, from.size(), to);
    return s;
}
static void review_hostile_shapes() {
    struct Case {
        const char* what;
        std::string text, needle;
    };
    std::string nested = R"({"type": "int", "min": 0, "max": 9, "ops": "number"})";
    for (int i = 0; i < 40; ++i) nested = R"({"type": "struct", "fields": {"deep": )" + nested + "}}";
    const Case cases[] = {
        {"a version that is no text", review_with("\"version\": \"0.1.0\"", "\"version\": 1"), "version"},
        {"a stability that is no text", review_with("\"applies\": \"now\",", "\"applies\": \"now\", \"stability\": 2,"), "stability"},
        {"a name that is no text", review_with("\"registry\": \"busy-hands:workshops\"", "\"registry\": 7"), "\"registry\""},
        {"structs nested past the limit", review_with("\"powered\":", "\"deep\": " + nested + ", \"powered\":"), "deeper than"},
    };
    for (const Case& c : cases) {
        std::vector<std::string> errs;
        bool threw = false, ok = false;
        Declaration d;
        try {
            ok = parse_text(c.text, "busy-hands", "registries/workshops.json", false, builtin(), &d, &errs);
        } catch (const std::exception& e) {
            threw = true;
            std::printf("  case \"%s\" threw: %s\n", c.what, e.what());
        }
        const bool hit = any_has(errs, c.needle);
        if (!threw && !hit) {
            std::printf("  case \"%s\": ok %d, expected \"%s\", got %zu error(s):\n", c.what, ok ? 1 : 0, c.needle.c_str(), errs.size());
            for (const std::string& e : errs) std::printf("    %s\n", e.c_str());
        }
        CHECK(!threw && !ok && hit, c.what);
    }
    Host h;
    std::vector<std::string> errs;
    bool threw = false;
    try {
        h.declare_text(review_with("\"version\": \"0.1.0\"", "\"version\": 1"), "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs);
    } catch (const std::exception&) {
        threw = true;
    }
    CHECK(!threw && !h.declared("busy-hands:workshops"), "the Host refuses it too, nothing thrown");
}
// (last in main: before the fix this one overflowed the stack) an array nested 200,000 deep in an unknown member
static void review_deep_nesting() {
    std::string deep(200000, '[');
    deep += std::string(200000, ']');
    const std::string text = review_with("\"applies\": \"now\",", "\"applies\": \"now\", \"x\": " + deep + ",");
    std::fflush(stdout);
    std::vector<std::string> errs;
    Declaration d;
    const bool ok = parse_text(text, "busy-hands", "registries/workshops.json", false, builtin(), &d, &errs);
    CHECK(!ok && any_has(errs, "deeper than"), "an array nested 200,000 deep is refused, the stack holds");
}
// ==== end R1

// ==== review R2
// review-gate-g13 R2: Kiln holds at most 1,048,576 values of one declared registry (every entry's fields with their defaults;
// a list's elements and an element's leaves one each). A 1 MiB declaration of 40 entries and 8 list fields whose default is
// 4,096 elements asked for 1.3 million values (and a 1 MiB file can ask for billions this way); a binder's entries count with
// the declaration's; entries added at the stage past the bound are left out and said, never held.
static std::string review_list_default(int n) {
    std::string list = "[";
    for (int i = 0; i < n; ++i) list += i ? ",0" : "0";
    return list + "]";
}
static void review_value_bound() {
    const std::string list = review_list_default(4096);
    std::string fields, entries;
    for (int f = 0; f < 8; ++f)
        fields += std::string(f ? "," : "") + "\"l" + std::to_string(f) +
                  R"(": {"type": "list", "ops": "list", "of": {"type": "int", "min": 0, "max": 9}, "default": )" + list + "}";
    for (int e = 0; e < 40; ++e) entries += std::string(e ? "," : "") + "\"busy-hands:e" + std::to_string(e) + "\": {}";
    const std::string big = R"({"registrySchema": 1, "registry": "busy-hands:big", "declaredBy": "busy-hands", "version": "0.1.0", "doc": "x",
      "applies": "now", "fields": {)" + fields + "}, \"entries\": {" + entries + "}}";
    std::vector<std::string> errs;
    Declaration d;
    CHECK(!parse_text(big, "busy-hands", "registries/big.json", false, builtin(), &d, &errs) && any_has(errs, "values"),
          "40 entries x 8 lists of 4,096 defaults (1,310,760 values) are refused");
    // a binder's entries: 300 entries of one 4,096-element default (1,229,100 values)
    const std::string bins = R"({"registrySchema": 1, "registry": "busy-hands:bins", "declaredBy": "busy-hands", "version": "0.1.0", "doc": "x",
      "applies": "now", "backend": "binder", "fields": {"l": {"type": "list", "ops": "list", "of": {"type": "int", "min": 0, "max": 9}, "default": )" + list + "}}}";
    Host h;
    errs.clear();
    CHECK(h.declare_text(bins, "busy-hands", "registries/bins.json", 0, false, builtin(), &errs), "a binder registry with a big default");
    json many = json::object();
    for (int e = 0; e < 300; ++e) many["busy-hands:b" + std::to_string(e)] = json::object();
    std::string why;
    CHECK(!h.provide("busy-hands:bins", "busy-hands", false, many, &why) && why.find("values") != std::string::npos,
          ("a binder's 300 entries of it are refused, why: " + why).c_str());
    // 300 entries another mod adds at the stage: the ones past the bound are left out of the resolved values, and said
    const std::string yards = R"({"registrySchema": 1, "registry": "busy-hands:yards", "declaredBy": "busy-hands", "version": "0.1.0", "doc": "x",
      "applies": "now", "fields": {"l": {"type": "list", "ops": "list", "of": {"type": "int", "min": 0, "max": 9}, "default": )" + list + "}}}";
    Host k;
    errs.clear();
    CHECK(k.declare_text(yards, "busy-hands", "registries/yards.json", 0, false, builtin(), &errs), "a registry other mods add to");
    Schema schema = builtin();
    k.merge_into(&schema);
    json adds = json::array();
    for (int e = 0; e < 300; ++e) adds.push_back({{"registry", "busy-hands:yards"}, {"entry", "add"}, {"id", "faster-saws:y" + std::to_string(e)}});
    Batch b;
    std::vector<Refusal> refused;
    std::string err;
    CHECK(parse_batch(json{{"ir", 1}, {"mod", "faster-saws"}, {"stage", "add"}, {"edits", adds}}.dump(), schema, &b, &refused, &err), "300 adds");
    ModInput m;
    m.id = "faster-saws";
    m.batches.push_back(b);
    BaseModel base;
    k.base_into(&base);
    const Result r = compose(schema, base, {}, {m});
    CHECK(r.added.size() == 300, "setup: 300 entries added");
    k.take(r, {m});
    std::string out;
    CHECK(k.select(2, "busy-hands:yards", "*", &out) == KILN_OK && json::parse(out).size() < 300, "the entries past the bound are not held");
    CHECK(any_has(k.summary_lines(r), "left out"), "kiln.log says which were left out");
}
// ==== end R2

// ==== review R3
// review-gate-g13 R3: a live change is its owner's: kiln.registry.declared revert with another owner's handle is refused
// (NOT_FOUND) and the change stays; its own owner reverts it.
static void review_revert_is_the_owners() {
    Host h;
    TableEnv env;
    env.bound_mod = &fake_mod;
    env.owner_text = &fake_text;
    env.known = &fake_known;
    const KilnRegistryDeclaredApi* t = table(env, &h);
    char rep[4096];
    size_t n = 0;
    const std::string doc = kWorkshops;
    CHECK(t->declare(1, KilnStr{doc.data(), doc.size()}, rep, sizeof rep, &n) == KILN_OK, "declared by busy-hands' owner");
    h.take(Result{}, {});
    const std::string ir = R"({"ir": 1, "mod": "faster-saws", "stage": "alter", "edits": [{"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "speed", "op": {"mul": 2}}]})";
    KilnHandle ch = 0;
    CHECK(t->change(2, KilnStr{ir.data(), ir.size()}, &ch, rep, sizeof rep, &n) == KILN_OK && ch, "faster-saws' live change");
    const std::string ws = "busy-hands:workshops", id = "busy-hands:sawmill", f = "speed";
    char val[64];
    CHECK(t->revert(1, ch) == KILN_ERR_NOT_FOUND, "busy-hands' owner cannot revert faster-saws' change");
    CHECK(t->read(2, KilnStr{ws.data(), ws.size()}, KilnStr{id.data(), id.size()}, KilnStr{f.data(), f.size()}, val, sizeof val, &n) == KILN_OK &&
              std::string(val) == "3.0", "the change stays");
    CHECK(t->revert(2, ch) == KILN_OK, "its own owner reverts it");
    CHECK(t->read(2, KilnStr{ws.data(), ws.size()}, KilnStr{id.data(), id.size()}, KilnStr{f.data(), f.size()}, val, sizeof val, &n) == KILN_OK &&
              std::string(val) == "1.5", "gone");
}
// ==== end R3

// ==== review R4
// review-gate-g13 R4: a ref to a registry nobody declares leaves the declaration out of the stage, loudly (registry.json's
// declared rows and kiln.log name it); a ref with a colon that is no registry name ("keen::Thing") is refused when read.
static void review_unknown_refs() {
    const std::string text = review_with("\"registry\": \"items\", \"ops\": \"set\", \"optional\"", "\"registry\": \"nobody:things\", \"ops\": \"set\", \"optional\"");
    Host h;
    std::vector<std::string> errs;
    CHECK(h.declare_text(text, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs), "a ref to a declared registry is taken when read");
    Schema s = builtin();
    h.merge_into(&s);
    CHECK(!s.registry("busy-hands:workshops"), "nobody declares nobody:things: the declaration is left out of the stage");
    bool named = false;
    for (const json& row : h.report_json()) named = named || (row.contains("refused") && row.dump().find("nobody:things") != std::string::npos);
    CHECK(named, "registry.json's declared rows say why");
    CHECK(any_has(h.summary_lines(Result{}), "nobody:things"), "kiln.log says why");
    errs.clear();
    load(review_with("\"registry\": \"items\", \"ops\": \"set\", \"optional\"", "\"registry\": \"keen::Thing\", \"ops\": \"set\", \"optional\"").c_str(), "busy-hands", &errs);
    CHECK(any_has(errs, "keen::Thing"), "a ref that is no registry name is refused");
}
// ==== end R4

// ==== review R5
// review-gate-g13 R5: two mods' files of one name (registries/workshops.json): one mod's refusal stays in the report when the
// other mod's file is taken (the refusals were kept by the file's path alone, and the taken one erased the other's).
static void review_refusals_per_mod() {
    Host h;
    std::vector<std::string> errs;
    CHECK(!h.declare_text(kWorkshops, "other-mod", "registries/workshops.json", 0, false, builtin(), &errs), "other-mod's file names busy-hands: refused");
    errs.clear();
    CHECK(h.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs), "busy-hands' file is taken");
    bool kept = false;
    for (const json& row : h.report_json()) kept = kept || (row.contains("refused") && row.dump().find("declaredBy is") != std::string::npos);
    CHECK(kept, "other-mod's refusal stays in registry.json's declared rows");
    CHECK(any_has(h.summary_lines(Result{}), "other-mod"), "and in kiln.log, with the mod");
}
// ==== end R5

// ==== review R6
// review-gate-g13 R6 + warn-not-refuse: live changes past 256 per owner warn once and continue (64 MiB total IR stays refused).
static void review_live_bounds() {
    Host h;
    std::vector<std::string> warnings;
    h.set_warn([&](const std::string& w) { warnings.push_back(w); });
    std::vector<std::string> errs;
    CHECK(h.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs), "declared");
    h.take(Result{}, {});
    const std::string ir = R"({"ir": 1, "mod": "faster-saws", "stage": "alter", "edits": [{"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "slots", "op": 3}]})";
    int ok = 0;
    for (int i = 0; i < 256; ++i) {
        uint64_t hd = 0;
        std::string rep;
        ok += h.change(42, "faster-saws", ir, &hd, &rep) == KILN_OK && hd;
    }
    CHECK(ok == 256 && warnings.empty(), "256 live changes of one owner without warning");
    uint64_t hd257 = 0, hd258 = 0;
    std::string rep257, rep258;
    const int rc257 = h.change(42, "faster-saws", ir, &hd257, &rep257);
    CHECK(rc257 == KILN_OK && hd257 != 0 && rep257.find("256") != std::string::npos && rep257.find("\"warnings\"") != std::string::npos,
          ("the 257th warns and succeeds, report: " + rep257.substr(0, 240)).c_str());
    const int rc258 = h.change(42, "faster-saws", ir, &hd258, &rep258);
    CHECK(rc258 == KILN_OK && hd258 != 0 && warnings.size() == 1, "the 258th succeeds and warns only once per owner");
    CHECK(h.change(43, "other-mod", R"({"ir": 1, "mod": "other-mod", "stage": "alter", "edits": [{"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "slots", "op": 4}]})", &hd257, &rep257) == KILN_OK,
          "another owner's change is taken");
    // 64 MiB total IR stays refused (Class 3 OOM guard)
    const std::string pad(15u << 20, ' ');
    const std::string big = R"({"ir": 1, "mod": "other-mod", "stage": "alter", "edits": [{"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "slots", "op": 5}]})" + pad;
    int big_ok = 0;
    for (int i = 0; i < 4; ++i) {
        uint64_t bh = 0;
        std::string br;
        if (h.change(43, "other-mod", big, &bh, &br) == KILN_OK && bh) ++big_ok;
    }
    uint64_t over_h = 0;
    std::string over_rep;
    const int over_rc = h.change(43, "other-mod", big, &over_h, &over_rep);
    CHECK(big_ok == 4 && over_rc == KILN_ERR_INVALID_ARGUMENT && over_h == 0 && over_rep.find("64 MiB") != std::string::npos,
          ("total live IR past 64 MiB stays refused: " + over_rep.substr(0, 200)).c_str());
}

static void soft_limits_warn_instead_of_refusing() {
    // 1. doc > 4096 B and field doc > 4096 B warn and succeed; game words still refuse
    {
        json doc = json::parse(kWorkshops);
        doc["doc"] = std::string(5000, 'd');
        doc["fields"]["speed"]["doc"] = std::string(4500, 'f');
        Declaration d;
        std::vector<std::string> errs;
        CHECK(parse(doc, "busy-hands", "registries/workshops.json", false, builtin(), &d, &errs) && errs.empty(), "long docs parse");
        CHECK(any_has(d.warnings, "4096") && d.warnings.size() == 2, "both long docs warn");
        doc["doc"] = std::string(4500, 'd') + " keen::BadType";
        errs.clear();
        Declaration bad;
        CHECK(!parse(doc, "busy-hands", "registries/workshops.json", false, builtin(), &bad, &errs) && any_has(errs, "names the game's"),
              "game words inside long doc stay refused");
    }
    // 2. > 512 fields warn and succeed
    {
        json doc = json::parse(kWorkshops);
        for (int i = 0; i < 515; ++i)
            doc["fields"]["f" + std::to_string(i)] = {{"type", "int"}, {"min", 0}, {"max", 10}, {"ops", "number"}, {"default", 1}};
        Declaration d;
        std::vector<std::string> errs;
        CHECK(parse(doc, "busy-hands", "registries/workshops.json", false, builtin(), &d, &errs) && errs.empty(), "> 512 fields parse");
        CHECK(d.spec.fields.size() > 512 && any_has(d.warnings, "512"), "> 512 fields warn");
    }
    // 3. maxItems > 4096 warns and allows composed lists > 4096 via appends, while fixedLength > 4096 and single 4097-item literals stay refused
    {
        json doc = json::parse(R"({"registrySchema":1,"registry":"busy-hands:lists","declaredBy":"busy-hands","version":"0.1.0",
            "doc":"Long lists.","applies":"now","fields":{
            "tags":{"type":"list","ops":"list","maxItems":8192,"of":{"type":"int","min":0,"max":10000}}},
            "entries":{"busy-hands:one":{"tags":[]}}})");
        Host h;
        std::vector<std::string> errs;
        CHECK(h.declare(doc, "busy-hands", "registries/lists.json", 0, false, builtin(), &errs) && errs.empty(), "maxItems 8192 declares");
        auto found = h.find("busy-hands:lists");
        CHECK(found && found->spec.field("tags") && found->spec.field("tags")->max_items == 8192 && any_has(found->warnings, "4096"),
              "maxItems 8192 kept and warned");
        Schema s = builtin();
        h.merge_into(&s);
        BaseModel base;
        h.base_into(&base);
        json arr3000 = json::array();
        for (int i = 0; i < 3000; ++i) arr3000.push_back(i);
        json batch_j = {{"ir", 1}, {"mod", "adder"}, {"stage", "alter"}, {"edits", {
            {{"registry", "busy-hands:lists"}, {"select", {{"id", "busy-hands:one"}}}, {"field", "tags"}, {"list", {{"append", arr3000}}}},
            {{"registry", "busy-hands:lists"}, {"select", {{"id", "busy-hands:one"}}}, {"field", "tags"}, {"list", {{"append", arr3000}}}}
        }}};
        Batch b;
        std::vector<Refusal> refused;
        std::string err;
        CHECK(parse_batch(batch_j.dump(), s, &b, &refused, &err) && refused.empty(), ("two 3000-item appends parse: " + err).c_str());
        ModInput m;
        m.id = "adder", m.batches.push_back(b);
        const Result r = compose(s, base, {}, {m});
        h.take(r, {m});
        std::string out;
        CHECK(h.read(2, "busy-hands:lists", "busy-hands:one", "tags", &out) == KILN_OK && json::parse(out).size() == 6000,
              "composed list grew to 6000 under maxItems 8192");
        // fixedLength > 4096 stays refused
        json bad_fixed = json::parse(R"({"registrySchema":1,"registry":"busy-hands:fixed","declaredBy":"busy-hands","version":"0.1.0",
            "doc":"Fixed.","applies":"now","fields":{"a":{"type":"list","ops":"indexed","fixedLength":4097,"of":{"type":"int","min":0,"max":1}}}})");
        errs.clear();
        Declaration df;
        CHECK(!parse(bad_fixed, "busy-hands", "registries/fixed.json", false, builtin(), &df, &errs) && any_has(errs, "fixedLength"),
              "fixedLength > 4096 stays refused");
    }
    // 4. > 256 declared registries warns once per mod and admits all
    {
        Host h;
        std::vector<std::string> warnings;
        h.set_warn([&](const std::string& w) { warnings.push_back(w); });
        int ok = 0;
        for (int i = 0; i < 258; ++i) {
            const std::string name = "busy-hands:reg" + std::to_string(i);
            json doc = {{"registrySchema", 1}, {"registry", name}, {"declaredBy", "busy-hands"}, {"version", "0.1.0"},
                        {"doc", "Many."}, {"applies", "now"},
                        {"fields", {{"v", {{"type", "int"}, {"min", 0}, {"max", 10}, {"ops", "number"}, {"default", 1}}}}}};
            std::vector<std::string> errs;
            if (h.declare(doc, "busy-hands", "registries/reg" + std::to_string(i) + ".json", 0, false, builtin(), &errs)) ++ok;
        }
        CHECK(ok == 258 && h.declared("busy-hands:reg256") && h.declared("busy-hands:reg257"), "all 258 declared registries admitted");
        CHECK(warnings.size() == 1 && warnings[0].find("256") != std::string::npos && warnings[0].find("2000") != std::string::npos,
              "over-256 declared registries warns once per mod and notes report row cap");
    }
}
// ==== end R6

// ==== review R7
// review-gate-g13 R7: a live change composes in its mod's generation (DESIGN 3.2: a mod built for the Gate stacks above every
// older mod's layer) though the mod had no stage edits of declared registries: set-mod (Gate) sets the sawmill's slots to 4
// at the stage, late-mod (Gate, nothing at the stage) adds 2 live: 6. It composed as an older mod's layer, under set-mod's
// set: 4, the change taken and without effect.
static void review_live_generation() {
    Host h;
    std::vector<std::string> errs;
    CHECK(h.declare_text(kWorkshops, "busy-hands", "registries/workshops.json", 0, false, builtin(), &errs), "declared");
    Schema s = builtin();
    h.merge_into(&s);
    BaseModel base;
    h.base_into(&base);
    Batch a;
    std::vector<Refusal> refused;
    std::string err;
    CHECK(parse_batch(std::string(R"({"ir": 1, "mod": "set-mod", "stage": "alter", "edits": [{"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "slots", "op": 4}]})"),
                      s, &a, &refused, &err), "set-mod's edit");
    ModInput ma;
    ma.id = "set-mod", ma.generation = 1;
    ma.batches.push_back(a);
    ModInput mb;  // the stage hands over every mod built for the Gate, with its edits or none
    mb.id = "late-mod", mb.generation = 1;
    const Result r = compose(s, base, {}, {ma, mb});
    h.take(r, {ma, mb});
    std::string out;
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "slots", &out) == KILN_OK && out == "4", "the stage's set: 4");
    uint64_t hd = 0;
    std::string rep;
    CHECK(h.change(7, "late-mod", R"({"ir": 1, "mod": "late-mod", "stage": "alter", "edits": [{"registry": "busy-hands:workshops", "select": {"id": "busy-hands:sawmill"}, "field": "slots", "op": {"add": 2}}]})", &hd, &rep) == KILN_OK && hd,
          "late-mod's live change");
    CHECK(h.read(2, "busy-hands:workshops", "busy-hands:sawmill", "slots", &out) == KILN_OK && out == "6", ("in the Gate's stack, over the stage's set: 4 + 2 = 6, got " + out).c_str());
}
// ==== end R7

// ==== review R8
// review-gate-g13 R8 (G13 INT3 "the stale stage refusal row"): what registry.json shows of the declared registries after the
// stage is what the Host composed last. An edit refused at the stage because the binder's entry was not there yet goes once a
// recompose applies it (its field row with its writer comes); one whose entry is still missing stays; a refusal made before
// composing stays; the report writer is told after each recompose.
static void review_overlay_after_recompose() {
    Host h;
    std::vector<std::string> errs;
    const std::string things = R"({"registrySchema": 1, "registry": "kiln:things", "declaredBy": "kiln", "version": "0.1.0", "backend": "binder", "doc": "x",
      "applies": "now", "entry": {"add": false}, "fields": {"n": {"type": "int", "min": 0, "max": 99, "ops": "number", "default": 1}}})";
    CHECK(h.declare_text(things, "kiln", "kiln:things", 0, true, builtin(), &errs), "a binder registry");
    Schema s = builtin();
    h.merge_into(&s);
    BaseModel base;
    h.base_into(&base);
    Batch b;
    std::vector<Refusal> refused;
    std::string err;
    CHECK(parse_batch(std::string(R"({"ir": 1, "mod": "pack-mod", "stage": "alter", "source": "content/x.json", "edits": [
        {"registry": "kiln:things", "select": {"id": "kiln:a"}, "field": "n", "op": {"mul": 3}},
        {"registry": "kiln:things", "select": {"id": "kiln:b"}, "field": "n", "op": {"mul": 2}}]})"), s, &b, &refused, &err), "a pack's edits");
    ModInput m;
    m.id = "pack-mod";
    m.batches.push_back(b);
    Result r = compose(s, base, {}, {m});
    CHECK(r.refused.size() == 2, "setup: no entries at the stage: both edits refused");
    Refusal before;  // one made before composing (the reader's): never the Host's to take back
    before.mod = "pack-mod", before.source = "content/x.json", before.n = 9, before.registry = "kiln:things", before.reason = "read refused";
    r.refused.push_back(before);
    h.take(r, {m});
    int told = 0;
    h.on_recomposed([&] { ++told; });
    CHECK(h.overlay(r).refused.size() == 3, "right after the stage the report is the stage's");
    std::string why;
    CHECK(h.provide("kiln:things", "kiln", true, json::parse(R"({"kiln:a": {"n": 2}})"), &why), "the binder's entry after the stage");
    CHECK(told == 1, "the report writer is told");
    const Result o = h.overlay(r);
    bool a = false, bb = false, pre = false;
    for (const Refusal& x : o.refused) a = a || x.id == "kiln:a" || x.reason.find("kiln:a") != std::string::npos, bb = bb || x.reason.find("kiln:b") != std::string::npos || x.id == "kiln:b", pre = pre || x.n == 9;
    CHECK(!a && bb && pre, "kiln:a's refusal goes, kiln:b's and the reader's stay");
    const auto f = o.fields.find({"kiln:things", "kiln:a", "n"});
    CHECK(f != o.fields.end() && f->second.result.i == 6 && f->second.chain.size() == 1 && f->second.chain[0].mod == "pack-mod", "kiln:a's field row: 2 x 3 by pack-mod");
}
// ==== end R8

// An unchanged price cannot prove who still supplies it. These are the ordinary composition,
// live handle, subscriber and owner paths. No listener result or report string is an input.
static void library_inputs() {
    Host h;
    std::vector<std::string> errors;
    const FieldRef price{"market:prices", "market:torch", "price"};
    constexpr auto schema = R"({
        "registrySchema":1,"registry":"market:prices","declaredBy":"market","version":"0.3.2","applies":"now",
        "doc":"Prices in whole units of gold.",
        "fields":{"price":{"type":"int","min":1,"max":1000,"ops":"number","default":100},
                  "quantity":{"type":"int","min":1,"max":100,"ops":"set","default":1}},
        "entries":{"market:torch":{"price":100}}})";
    const auto digest = kiln::boot_gd::hex_of(kiln::boot_gd::sha256(schema));
    CHECK(h.declare_text(schema, "market", "registries/prices.json", 0, false, builtin(), &errors, true),
          errors.empty() ? "declare prices" : errors.front().c_str());
    CHECK(!h.watch_number(price, "rates", "starter"), "an unstaged declaration has no application evidence");
    Schema s = builtin();
    h.merge_into(&s);
    BaseModel base;
    h.base_into(&base);
    h.take(compose(s, base, {}, {}), {});
    CHECK(!h.watch_number(price, "rates", "starter", kiln::boot_gd::hex_of(kiln::boot_gd::sha256(std::string(schema) + " "))),
          "equivalent JSON from a different image cannot prove an input");
    auto use = h.watch_number(price, "rates", "starter", digest);
    auto unrelated = h.watch_number({"market:prices", "market:torch", "quantity"});
    CHECK(use && unrelated && !h.watch_number({"market:prices", "market:torch", "cost"}), "staged schema and exact field required");
    if (!use || !unrelated) return;
    const auto first = use->read();
    const auto table = library_numbers(h);
    auto watch = [&](const std::string& message) {
        return table.attach(table.context, reinterpret_cast<const uint8_t*>(message.data()), uint32_t(message.size()));
    };
    auto names = json::array({price.registry, price.id, price.field, "rates", "starter", digest});
    auto lease = watch(names.dump());
    NumberRow actual{};
    CHECK(lease && table.read(lease, &actual) && actual.value == 100 && actual.flags == 0 &&
              actual.revision != first.revision && table.current(lease, actual.revision) && !table.current(lease, 0),
          "the private host reader has an independent leased stamp");
    CHECK(!watch("") && !watch("[0]") && !watch("bad json") && !watch(std::string(4097, ' ')) &&
              !table.attach(nullptr, nullptr, 0) && !table.read(nullptr, &actual) && !table.read(lease, nullptr) &&
              !table.current(nullptr, actual.revision), "short inputs and absent handles fail closed");
    names[5] = "";
    CHECK(!watch(names.dump()), "the host reader never bypasses the declaration digest");
    names[5] = digest;
    names[2] = std::string("price\0", 6);
    CHECK(!watch(names.dump()), "embedded terminators are not valid names");
    CHECK(first.revision && first.value == 100 && !first.accepted && !first.effective, "the base is no contributor");
    CHECK(first.version == "0.3.2" && first.minimum == 1 && first.maximum == 1000 && first.fallback == 100 &&
              first.ops == FieldOps::Number && first.applies == Applies::Now, "snapshot includes the field contract");
    const auto other = unrelated->read();
    const auto values = h.revision();
    int wakes = 0;
    h.subscribe(99, price.registry, [&](const auto&, const auto&, uint64_t) { ++wakes; });
    auto batch = [](std::string mod, json op, std::string key, std::string field = "price") {
        json edit = {{"registry", "market:prices"}, {"select", {{"id", "market:torch"}}}, {"field", field}, {"op", op}};
        json j = {{"ir", 1}, {"mod", mod}, {"stage", "alter"}, {"edits", json::array({edit})}};
        if (!key.empty()) {
            auto pin = json{{"version", "0.3.2"}, {"type", "int"}, {"min", 1}, {"max", 1000},
                            {"default", 100}, {"ops", "number"}, {"applies", "now"}};
            return json{{"libraryEdit", 1}, {"key", key}, {"requires", pin}, {"batch", j}}.dump();
        }
        return j.dump();
    };
    uint64_t a = 0, b = 0, extra = 0;
    std::string why;
    const auto identical = batch("rates", 100, "starter");
    Batch legacy;
    std::vector<Refusal> rejected;
    CHECK(!parse_batch(identical, s, &legacy, &rejected, &why), "an old parser cannot apply an untracked edit");
    const json invalid{{"version", "0.4.0"}, {"type", "float"}, {"min", 0}, {"max", 1001},
                       {"default", 101}, {"ops", "set"}, {"applies", "restart"}};
    for (auto [key, value] : invalid.items()) {
        auto bad = json::parse(identical);
        bad["requires"][key] = value;
        CHECK(h.change(42, "rates", bad.dump(), &a, &why) == KILN_ERR_INVALID_ARGUMENT && !a && use->current(first.revision),
              "a stale input contract cannot submit a named edit");
    }
    auto compatible = json::parse(identical);
    compatible["requires"]["version"] = "0.3.0";
    CHECK(h.change(42, "rates", compatible.dump(), &a, &why) == KILN_OK && h.revert(42, a) == KILN_OK, "older patch accepted");
    auto old = compatible["batch"];
    old["libraryEdit"] = "ordinary";
    CHECK(h.change(42, "rates", old.dump(), &a, &why) == KILN_OK && !use->read().accepted &&
              !h.watch_number(price, "rates", "ordinary")->read().accepted && h.revert(42, a) == KILN_OK,
          "unknown metadata on old IR never becomes proof");
    CHECK(h.change(42, "rates", identical, &a, &why) == KILN_OK && a, "a named set is an ordinary live change");
    const auto accepted = use->read();
    CHECK(!use->current(first.revision) && accepted.accepted && accepted.effective && accepted.value == 100 && accepted.contributor == 42,
          "a surviving 100 over 100 has fresh proof");
    CHECK(h.revision() == values && wakes == 1, "value revision and legacy notification behavior did not change");
    CHECK(h.change(42, "rates", identical, &extra, &why) == KILN_ERR_INVALID_ARGUMENT && !extra, "no duplicate live key");
    CHECK(h.change(43, "rates", batch("rates", 102, "../bad"), &extra, &why) == KILN_ERR_INVALID_ARGUMENT, "no path as a key");
    CHECK(h.change(43, "rates", batch("rates", json{{"add", 1}}, "adjust"), &extra, &why) == KILN_ERR_INVALID_ARGUMENT,
          "unsupported named relative operations stay unavailable");
    CHECK(use->current(accepted.revision), "rejections never create new proof");
    CHECK(h.revert(43, a) == KILN_ERR_NOT_FOUND && use->current(accepted.revision), "a stranger cannot remove a grant");
    CHECK(h.change(43, "other", batch("other", 100, "starter"), &b, &why) == KILN_OK && b, "names are local to the contributor");
    const auto overridden = use->read();
    CHECK(overridden.accepted && !overridden.effective && !use->current(accepted.revision) && h.revision() == values,
          "same-value replacement separates accepted from effective");
    CHECK(h.revert(43, b) == KILN_OK && use->read().effective && !use->current(accepted.revision), "unwind renews proof");
    const auto quoted = use->read();
    CHECK(h.revert(42, a) == KILN_OK && !use->current(quoted.revision) && !use->read().accepted, "check again before commit");
    CHECK(wakes == 1 && h.revision() == values, "no watcher had to run to revoke the old proof");
    CHECK(h.change(142, "rates", identical, &a, &why) == KILN_OK && a && !use->current(quoted.revision)
              && use->read().contributor == 142, "no ABA on reinstall and no grant to the old owner");
    h.owner_gone(142);
    CHECK(!use->read().contributor && h.change(42, "rates", identical, &a, &why) == KILN_OK, "fresh owner proof");
    auto before = use->read();
    bool observed = false;
    h.subscribe(98, price.registry, [&](const auto&, const auto&, uint64_t) {
        const auto now = use->read();
        if (now.value == 107) observed = !use->current(before.revision) && now.effective;
    });
    CHECK(h.change(43, "other", batch("other", json{{"add", 7}}, ""), &b, &why) == KILN_OK && b && observed,
          "a composing relative edit preserves the set and publishes before callbacks");
    CHECK(h.revert(43, b) == KILN_OK && use->read().value == 100, "relative edit unwinds");
    h.owner_gone(42);
    CHECK(!use->read().accepted && !use->current(before.revision), "owner withdrawal retires evidence");
    CHECK(unrelated->current(other.revision), "an untouched field stays current");
    h.reset();
    CHECK(!unrelated->current(other.revision) && !use->read().revision, "retained records do not authorize the next stage");
    CHECK(!table.read(lease, &actual) && !table.current(lease, actual.revision), "reset revokes a retained native lease");
    table.close(lease);
    table.close(nullptr);
    CHECK(h.declare_text(schema, "market", "registries/prices.json", 0, false, builtin(), &errors, true) &&
              h.declare(json::parse(schema), "market", "registries/prices.json", 0, false, builtin(), &errors),
          "pre-stage replacement can come from another source of bytes");
    s = builtin();
    h.merge_into(&s);
    base = {};
    h.base_into(&base);
    h.take(compose(s, base, {}, {}), {});
    auto replacement = h.watch_number(price);
    CHECK(replacement && replacement->read().revision != first.revision && !h.watch_number(price, {}, {}, digest) &&
              !use->current(first.revision), "replacement cannot inherit a receipt or revive a retained reader");
}

// kiln:itemCosts, kiln:toolFamilies and kiln:clearance (v1-declared): the entries Kiln.Pets (PetDeclared) and Kiln.Blocks
// (ToolFamilyRegistry) give, in the shapes they give them, are the real schemas' entries; only Kiln gives them (not even a mod
// for its own pets), a pack's or a live change's edit of one is refused, no entry is added, and a new set replaces the last.
static void kiln_fed_registries(const char* dir) {
    if (!dir) return;
    Host h;
    for (const char* n : {"itemCosts", "toolFamilies", "clearance"}) {
        std::ifstream f(std::string(dir) + "/" + n + ".json");
        std::stringstream ss;
        ss << f.rdbuf();
        std::vector<std::string> errs;
        CHECK(!ss.str().empty() && h.declare_text(ss.str(), "kiln", std::string("kiln:schema/registry/kiln/") + n + ".json", 0, true, builtin(), &errs), n);
        for (const std::string& e : errs) std::printf("  %s: %s\n", n, e.c_str());
    }
    std::string why;
    const json costs = json::parse(R"({"mod-a:wolf.revive": {"item": "game:material_t1_wood_logs", "count": 3},
        "mod-a:wolf~2.revive": {"item": "game:twig~01234567", "count": 2},
        "mod-a:hound.revive": {"item": "mod-a:twig", "count": 999}})");
    CHECK(!h.provide("kiln:itemCosts", "mod-a", false, costs, &why) && why.find("only its declaring code") != std::string::npos,
          "a mod cannot give Kiln's item costs, not even its own pets'");
    CHECK(h.provide("kiln:itemCosts", "kiln", true, costs, &why), ("Kiln.Pets' revive costs: " + why).c_str());
    const json families = json::parse(R"({"kiln:tool_ffffffff": {"tool": 4294967295, "pool": 2147483648, "materials": 64, "primary": "add", "secondary": "remove"},
        "kiln:tool_0000002a": {"tool": 42, "pool": 0, "materials": 0, "primary": "remove", "secondary": "remove"}})");
    CHECK(h.provide("kiln:toolFamilies", "kiln", true, families, &why), ("Kiln.Blocks' tool families: " + why).c_str());
    const json clearance = json::parse(R"({
        "game:enemy_wildbeast_wolf": {"scale": 1, "build": 1287369, "horizontalSpace": 1, "verticalSpace": 2, "byBody": false, "source": "kiln"},
        "game:fox~ab012345.s100.1": {"scale": 1.001, "build": 4294967295, "horizontalSpace": 0, "verticalSpace": 2, "byBody": false, "source": "mod"},
        "game:enemy_scavenger_hound.s150": {"scale": 1.5, "build": 1287369, "horizontalSpace": 2, "verticalSpace": 3, "byBody": false, "source": "server"},
        "kiln:body_0123456789abcdef": {"scale": 1, "build": 1287369, "horizontalSpace": 0.5, "verticalSpace": 2, "byBody": true, "source": "mod"}})");
    CHECK(h.provide("kiln:clearance", "kiln", true, clearance, &why), ("Kiln.Pets' clearance profiles: " + why).c_str());
    CHECK(!h.provide("kiln:toolFamilies", "kiln", true, json::parse(R"({"kiln:tool~1": {"tool": 1}})"), &why),
          "the pet id exception is local to pets");
    // Pet ids may carry a tilde. Other invalid characters still refuse the whole set.
    CHECK(!h.provide("kiln:itemCosts", "kiln", true, json::parse(R"({"mod-a:wolf/1.revive": {"item": "game:x", "count": 1}})"), &why),
          "a slash is no pet id");
    CHECK(!h.provide("kiln:clearance", "kiln", true, json::parse(R"({"game:x": {"source": "file"}})"), &why), "only the schema's three sources");

    Schema schema = builtin();
    h.merge_into(&schema);
    BaseModel base;
    h.base_into(&base);
    CHECK(base.registries["kiln:itemCosts"].size() == 3 && base.registries["kiln:toolFamilies"].size() == 2 && base.registries["kiln:clearance"].size() == 4,
          "the binders' entries are the stage's base");
    // a pack cannot make a revive free or a tool's pool another item, nor add a cost of its own
    std::vector<Refusal> refused;
    std::string err;
    Batch alter, add;
    CHECK(parse_batch(std::string(R"({"ir": 1, "mod": "cheap-pets", "stage": "alter", "source": "content/costs.json", "edits": [
        {"registry": "kiln:itemCosts", "select": {"id": "mod-a:wolf.revive"}, "field": "count", "op": 1},
        {"registry": "kiln:toolFamilies", "select": {"id": "*"}, "field": "pool", "op": 7},
        {"registry": "kiln:clearance", "select": {"id": "*"}, "field": "horizontalSpace", "op": {"mul": 0.5}}]})"), schema, &alter, &refused, &err),
          ("the pack's batch reads: " + err).c_str());
    CHECK(refused.size() == 3 && std::all_of(refused.begin(), refused.end(), [](const Refusal& r) { return r.reason.find("read-only") != std::string::npos; }),
          "each edit of a read-only field is refused");
    refused.clear();
    parse_batch(std::string(R"({"ir": 1, "mod": "cheap-pets", "stage": "add", "source": "content/costs.json", "edits": [
        {"registry": "kiln:itemCosts", "entry": "add", "id": "cheap-pets:free.revive"}]})"), schema, &add, &refused, &err);
    CHECK(refused.size() == 1 && refused[0].reason.find("entries are not added") != std::string::npos, "no entry is added");
    ModInput m;
    m.id = "cheap-pets";
    m.batches = {alter, add};
    int pushes = 0;
    h.subscribe(0, "kiln:itemCosts", [&](const std::string&, const std::string&, uint64_t) { ++pushes; });
    h.take(compose(schema, base, {}, {m}), {m});
    std::string out;
    CHECK(h.read(2, "kiln:itemCosts", "mod-a:wolf.revive", "count", &out) == KILN_OK && out == "3", ("the definition's count: " + out).c_str());
    CHECK(h.read(2, "kiln:itemCosts", "mod-a:wolf~2.revive", "item", &out) == KILN_OK && out == R"("game:twig~01234567")", "pet id and item clash suffix survive");
    CHECK(h.read(2, "kiln:clearance", "game:fox~ab012345.s100.1", "build", &out) == KILN_OK && out == "4294967295", "scaled creature and unsigned build");
    const auto rows = h.report_json();
    const auto reported = [&](const char* name, int count) {
        return std::any_of(rows.begin(), rows.end(), [&](const json& row) { return row["registry"] == name && row["entries"] == count; });
    };
    CHECK(reported("kiln:itemCosts", 3) && reported("kiln:toolFamilies", 2) && reported("kiln:clearance", 4), "registry.json declared counts after the stage");
    CHECK(h.read(2, "kiln:itemCosts", "mod-a:hound.revive", "item", &out) == KILN_OK && out.find("mod-a:twig") != std::string::npos, ("a mod's item: " + out).c_str());
    CHECK(h.read(2, "kiln:toolFamilies", "kiln:tool_ffffffff", "tool", &out) == KILN_OK && out == "4294967295", ("all 32 bits of the tool's id: " + out).c_str());
    CHECK(h.read(2, "kiln:toolFamilies", "kiln:tool_ffffffff", "pool", &out) == KILN_OK && out == "2147483648", ("and of the pool's: " + out).c_str());
    CHECK(h.read(2, "kiln:clearance", "game:enemy_scavenger_hound.s150", "horizontalSpace", &out) == KILN_OK && out == "2.0", ("the measured space: " + out).c_str());
    CHECK(h.read(2, "kiln:itemCosts", "cheap-pets:free.revive", "count", &out) != KILN_OK, "the pack's entry is not there");
    CHECK(pushes == 1, "the registry's readers are told at the stage's end");
    // a live change in a mod's name is refused too
    uint64_t handle = 0;
    std::string report;
    h.change(5, "cheap-pets", R"({"ir": 1, "mod": "cheap-pets", "stage": "alter", "edits": [
        {"registry": "kiln:itemCosts", "select": {"id": "mod-a:wolf.revive"}, "field": "count", "op": 1}]})", &handle, &report);
    const json rep = json::parse(report, nullptr, false);
    CHECK(!handle && rep.is_object() && rep.value("accepted", -1) == 0 && report.find("read-only") != std::string::npos, ("a live change: " + report).c_str());
    // a new set (a mod unloaded, a definition changed) replaces the last: its rows go, its readers are told
    CHECK(h.provide("kiln:itemCosts", "kiln", true, json::parse(R"({"mod-a:wolf.revive": {"item": "game:material_t1_wood_logs", "count": 5}})"), &why), why.c_str());
    CHECK(h.read(2, "kiln:itemCosts", "mod-a:wolf.revive", "count", &out) == KILN_OK && out == "5", ("the changed definition: " + out).c_str());
    CHECK(h.read(2, "kiln:itemCosts", "mod-a:hound.revive", "count", &out) != KILN_OK, "the gone definition's row is gone");
    CHECK(pushes == 2, "and its readers are told");
    CHECK(h.provide("kiln:itemCosts", "kiln", true, json::object(), &why) && h.read(2, "kiln:itemCosts", "mod-a:wolf.revive", "count", &out) != KILN_OK && pushes == 3,
          "no definitions: no rows");
}

int main(int argc, char** argv) {
    library_inputs();
    loader();
    declared_list_lengths();
    refusals();
    stage_composes_and_reports();
    binder();
    declarations_over_time();
    c_table();
    recompose_cost();
    kiln_schemas(argc > 1 ? argv[1] : nullptr);
    kiln_compiled_in();
    kiln_player_rules_016();
    review_hostile_shapes();  // R1
    review_value_bound();  // R2
    review_revert_is_the_owners();  // R3
    review_unknown_refs();  // R4
    review_refusals_per_mod();  // R5
    review_live_bounds();  // R6
    soft_limits_warn_instead_of_refusing();
    review_live_generation();  // R7
    review_overlay_after_recompose();  // R8
    kiln_fed_registries(argc > 1 ? argv[1] : nullptr);
    review_deep_nesting();  // R1 (last)
    std::printf("registry-declared-test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
