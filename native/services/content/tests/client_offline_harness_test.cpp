// SPDX-License-Identifier: MIT
// The offline client proof's host harness (client_offline_host.h, client-only step 3) on a small fixture: a reflection dump in
// kfc.py's shape, one copied resource, a regmap/common folder, and the generated schema with three of balance's boot fields made
// client-local (side client, joinedClient localOnly; no shipped registry has one yet). On the host with ASan/UBSan:
//   - each client-local boot row: read, the probe written by Kiln's real boot writer, read back, the original written back the same
//     way (the bytes are the base's again), the bytes it changed inside the field's own members (a list: its element 0 only);
//   - recipes.unlock (the shipped schema's client-local live field) through its conversion lifted out of the live binder
//     (registry/live_conv.h) on a copied recipe resource; a shared live row and an unlifted client-local live row are never sampled;
//   - a shared row is not part of it; every sample says provenance client-offline and its back-end; the document carries the
//     request's identities;
//   - an identity that does not hold (the resource's bytes, the reflection's exe, the regmap/common) refuses the whole proof.
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <map>
#include <limits>
#include <fstream>
#include <stdexcept>
#include <string>

#include "../../../core/src/services/boot_gamedata.h"
#include "../registry/schema_ir.h"
#include "client_offline_host.h"
#include <sstream>
#include <vector>

namespace kc::rbtest {  // registry_model_fakes.cpp: the client's UI bundle (the game's member names) in a compact layout, and its bytes
extern const char* const kUiOptions[29];
std::vector<uint8_t> ui_bundle_bytes();
std::vector<uint8_t> fog_bytes();
std::vector<uint8_t> marker_bytes(const std::vector<std::pair<uint32_t, bool>>& kinds);
}

namespace {
using namespace kc::registry;
namespace fs = std::filesystem;
int checks = 0;
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    ++checks;
}
const std::string kExe = std::string(64, 'c');
const char* kGuid = "82706b40-61b1-4b8f-8b23-dcec6971bda1";

std::string sha(const std::string& b) { return kiln::boot_gd::hex_of(kiln::boot_gd::sha256(b)); }
void put(const fs::path& p, const std::string& text) {
    fs::create_directories(p.parent_path());
    std::ofstream(p, std::ios::binary | std::ios::trunc) << text;
}

// test::Looks {cap u32 +0, keep u32 +4, levels BlobArray<u32> +8, tail u32 +16, spare f32 +20}, 24 bytes; the list's four
// elements at 32 (its header's offset is relative to itself)
std::string resource() {
    std::string b(48, '\0');
    auto u32 = [&](size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); };
    u32(0, 50), u32(4, 7), u32(12, 4), u32(16, 0xdeadbeefu);
    const int32_t rel = 32 - 8;
    std::memcpy(b.data() + 8, &rel, 4);
    const float spare = 2.0f;
    std::memcpy(b.data() + 20, &spare, 4);
    for (uint32_t i = 0; i < 4; ++i) u32(32 + 4 * i, i + 1);
    return b;
}

json dump() {
    auto prim = [](const char* n, int k, int s) { return json{{"name", n}, {"kind", k}, {"size", s}, {"inner", nullptr}, {"layout", 0}}; };
    return {{"exe_sha256", kExe}, {"types", json::array({
        prim("test::u32", 6, 4), prim("test::f32", 10, 4),
        {{"name", "test::BlobArray<test::u32>"}, {"kind", 24}, {"size", 8}, {"inner", "test::u32"}},
        {{"name", "test::Base"}, {"kind", 18}, {"size", 8}, {"inner", nullptr}, {"fields", json::array({{{"name", "cap"}, {"type", "test::u32"}, {"offset", 0}},
                                                                                                    {{"name", "keep"}, {"type", "test::u32"}, {"offset", 4}}})}},
        {{"name", "test::Looks"}, {"kind", 18}, {"size", 24}, {"inner", "test::Base"}, {"fields", json::array({
            {{"name", "levels"}, {"type", "test::BlobArray<test::u32>"}, {"offset", 8}}, {{"name", "tail"}, {"type", "test::u32"}, {"offset", 16}},
            {{"name", "spare"}, {"type", "test::f32"}, {"offset", 20}}})}},
        // recipes.unlock's shape (client-only step 3): a recipe's knowledge requirement, a 12-byte query, inline in the registry
        // resource's recipes array (registries.cpp: "RecipeInfo lives inline in the RecipeRegistryResource's array")
        // rel322: its kind an enum whose zero is a name (the game's compareOperator "GreaterThan", type "Extern"): cleared bytes read
        // as that name, never as "none", and still mean no requirement
        {{"name", "test::KnowledgeType"}, {"kind", 12}, {"size", 4}, {"inner", nullptr},
         {"values", json::array({{{"name", "Extern"}, {"value", 0}}, {{"name", "Item"}, {"value", 1}}})}},
        {{"name", "test::Knowledge"}, {"kind", 18}, {"size", 12}, {"inner", nullptr}, {"fields", json::array({{{"name", "kind"}, {"type", "test::KnowledgeType"}, {"offset", 0}},
            {{"name", "item"}, {"type", "test::u32"}, {"offset", 4}}, {{"name", "level"}, {"type", "test::u32"}, {"offset", 8}}})}},
        {{"name", "test::Recipe"}, {"kind", 18}, {"size", 20}, {"inner", nullptr}, {"fields", json::array({{{"name", "recipeId"}, {"type", "test::u32"}, {"offset", 0}},
            {{"name", "knowledgeRequirement"}, {"type", "test::Knowledge"}, {"offset", 4}}, {{"name", "craftTime"}, {"type", "test::u32"}, {"offset", 16}}})}},
        {{"name", "test::BlobArray<test::Recipe>"}, {"kind", 24}, {"size", 8}, {"inner", "test::Recipe"}},
        {{"name", "test::Recipes"}, {"kind", 18}, {"size", 12}, {"inner", nullptr}, {"fields", json::array({{{"name", "recipes"}, {"type", "test::BlobArray<test::Recipe>"}, {"offset", 0}},
            {{"name", "after"}, {"type", "test::u32"}, {"offset", 8}}})}}})}};
}

// two recipes at 16: the first needs no knowledge (it reads "always": a probe there changes nothing), the second needs some
std::string recipes_resource() {
    std::string b(56, '\0');
    auto u32 = [&](size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); };
    const int32_t rel = 16;
    std::memcpy(b.data(), &rel, 4);
    u32(4, 2), u32(8, 0xabcdef01u);
    u32(16, 7), u32(32, 30);                                       // recipe 7: no requirement, craft time 30
    u32(36, 9), u32(40, 1), u32(44, 0x1234), u32(48, 2), u32(52, 45);  // recipe 9: requirement {1, 0x1234, 2}, craft time 45
    return b;
}
const char* kRecipesGuid = "5b0b0b0b-0000-4000-8000-00000000abcd";
const char* kRecipes = R"({"regmap": 1, "registry": "recipes",
  "entries": {"kind": "array", "resourceType": "test::Recipes", "array": "recipes", "id": "recipeId", "unnamed": "recipe_%08x"},
  "rows": {"unlock": {"paths": ["knowledgeRequirement"], "conv": "unlock", "read": "now", "backend": "live", "clientNeeds": true},
           "duration": {"paths": ["craftTime"], "conv": "int", "read": "now", "backend": "live", "clientNeeds": true}}})";

const char* kRegmap = R"({"regmap": 1, "registry": "balance",
  "entries": {"kind": "single", "resourceType": "test::Looks", "resourceGuid": "82706b40-61b1-4b8f-8b23-dcec6971bda1", "unnamed": "balance"},
  "rows": {"levelCap": {"paths": ["cap"], "conv": "int", "read": "restart", "backend": "boot", "clientNeeds": true},
           "skillPointsPerLevel": {"paths": ["keep"], "conv": "int", "read": "restart", "backend": "boot", "clientNeeds": true},
           "altarsPerFlameLevel": {"paths": ["levels"], "conv": "list", "read": "restart", "backend": "boot", "clientNeeds": true},
           "durability.start": {"paths": ["spare"], "conv": "float", "read": "restart", "backend": "boot", "clientNeeds": true}}})";

Schema fixture_schema() {
    Schema s = generated_schema();
    for (const char* f : {"levelCap", "altarsPerFlameLevel", "durability.start"}) {
        FieldSpec& spec = s.registries.at("balance").fields.at(f);
        spec.side = "client", spec.joined_client = "localOnly";
    }
    return s;
}

// A request over the fixture written under dir; the identities as kilnctl writes them.
json request(const fs::path& dir, bool recipes = false) {
    fs::remove_all(dir);
    put(dir / "refl.json", dump().dump());
    put(dir / "regmap" / "balance.json", kRegmap);
    put(dir / "resources" / "balance.bin", resource());
    std::string files = std::string("balance.json\n") + sha(kRegmap) + "\n";
    json resources = json::array({{{"guid", kGuid}, {"type", "test::Looks"}, {"part", 0}, {"file", (dir / "resources" / "balance.bin").string()},
                                   {"sha256", sha(resource())}}});
    if (recipes) {
        put(dir / "regmap" / "recipes.json", kRecipes);
        put(dir / "resources" / "recipes.bin", recipes_resource());
        files += std::string("recipes.json\n") + sha(kRecipes) + "\n";
        resources.push_back({{"guid", kRecipesGuid}, {"type", "test::Recipes"}, {"part", 0}, {"file", (dir / "resources" / "recipes.bin").string()},
                             {"sha256", sha(recipes_resource())}});
    }
    return {{"format", 1}, {"kind", "registry-client-offline-request"}, {"side", "client"}, {"exeSha256", kExe}, {"regmapDigest", sha(files)},
            {"archive", {{"indexSha256", std::string(64, '1')}, {"resourcesSha256", std::string(64, '2')}, {"unpatched", true}}},
            {"refl", (dir / "refl.json").string()}, {"regmap", (dir / "regmap").string()}, {"resources", std::move(resources)}};
}

// equal, numbers within a float's 32-bit precision (a probe of 0.35 * 1.25 reads back as the float32 nearest to it), lists element by element
bool close(const json& a, const json& b) {
    if (a.is_number() && b.is_number()) {
        const double x = a.get<double>(), y = b.get<double>();
        return x == y || std::abs(x - y) <= 1e-6 * std::max(std::abs(x), std::abs(y));
    }
    if (a.is_array() && b.is_array() && a.size() == b.size()) {
        for (size_t i = 0; i < a.size(); ++i)
            if (!close(a[i], b[i])) return false;
        return true;
    }
    if (a.is_object() && b.is_object() && a.size() == b.size()) {
        for (auto it = a.begin(); it != a.end(); ++it)
            if (!b.contains(it.key()) || !close(it.value(), b[it.key()])) return false;
        return true;
    }
    return a == b;
}

bool inside(const json& spans, const json& allowed) {
    for (const json& t : spans) {
        const uint64_t a = t[0], n = t[1];
        bool in = false;
        for (const json& s : allowed) in |= a >= s[0].get<uint64_t>() && a + n <= s[0].get<uint64_t>() + s[1].get<uint64_t>();
        if (!in) return false;
    }
    return true;
}

void proves_the_client_local_boot_rows(const fs::path& dir) {
    const Schema schema = fixture_schema();
    std::string why;
    const json req = request(dir);
    const json p = clientoffline::run_request(req, schema, &why);
    check(!p.is_null(), "the fixture's proof is written: " + why);
    check(p["format"] == 1 && p["kind"] == "registry-client-offline" && p["side"] == "client" && p["exeSha256"] == kExe &&
              p["regmapDigest"] == req["regmapDigest"] && p["archive"] == req["archive"] && p["reflSha256"] == sha(dump().dump()) &&
              p["resources"][0]["sha256"] == sha(resource()),
          "the proof records the exe, regmap/common, archive, reflection and resource identities: " + p.dump().substr(0, 600));
    std::map<std::string, json> by;
    for (const json& s : p["samples"]) by[s["field"]] = s;
    check(by.size() == 3 && !by.count("balance.skillPointsPerLevel"), "the three client-local rows, nothing of the shared one: " + p["samples"].dump());
    for (const auto& [f, s] : by) {
        check(s.value("provenance", "") == "client-offline" && s.value("backend", "") == "boot" && !s.contains("error"), f + ": provenance client-offline, a boot sample, no error: " + s.dump());
        check(s["readBack"] == s["probe"] && s["probe"] != s["read"], f + ": the real writer's probe reads back: " + s.dump());
        check(s["reverted"] == true && s["bytesBefore"] == sha(resource()) && s["bytesAfter"] == s["bytesBefore"],
              f + ": written back to the base's bytes exactly: " + s.dump());
        check(!s["touched"].empty() && inside(s["touched"], s["allowed"]), f + ": only the field's own bytes changed: " + s.dump());
    }
    const json& cap = by["balance.levelCap"];
    check(cap["read"] == 50 && cap["probe"] == 51 && cap["rawBefore"] == json::array({50}) && cap["rawAfter"] == json::array({51}) &&
              cap["allowed"] == json::array({json::array({0, 4})}) && cap["entry"] == "game:balance",
          "levelCap: its member at 0..4 (a base struct's field), read 50, probe 51: " + cap.dump());
    const json& spare = by["balance.durability.start"];
    check(spare["read"] == 2.0 && spare["probe"] == 2.5 && spare["allowed"] == json::array({json::array({20, 4})}), "a float member: " + spare.dump());
    const json& levels = by["balance.altarsPerFlameLevel"];
    check(levels["read"] == json::array({1, 2, 3, 4}) && levels["probe"] == json::array({2, 2, 3, 4}) &&
              levels["allowed"] == json::array({json::array({32, 4})}) && levels["touched"] == json::array({json::array({32, 1})}),
          "a list write hits its element 0 only (the list header and the other elements keep their bytes): " + levels.dump());
    check(p["unsampled"].empty(), "every client-local row sampled: " + p["unsampled"].dump());
}

// client-only step 3, the coordinator's F1: recipes.unlock (the shipped schema's client-local live field, conv unlock) proven
// through its conversion lifted out of the live binder (registry/live_conv.h, the function bind_unlock calls) on the copied
// recipe resource: the first recipe needs no knowledge (a probe changes nothing there: no evidence), the second is sampled; a
// shared live row is never produced, and a client-local live row whose conversion is not lifted is not sampled.
void proves_a_client_local_live_row_through_its_lifted_conversion(const fs::path& dir) {
    Schema schema = generated_schema();
    std::string why;
    const json p = clientoffline::run_request(request(dir, true), schema, &why);
    check(!p.is_null(), "the recipes fixture's proof is written: " + why);
    std::map<std::string, json> by;
    for (const json& s : p["samples"]) by[s["field"]] = s;
    check(by.count("recipes.unlock") && !by.count("recipes.duration"), "recipes.unlock is sampled, the shared live row is not: " + p["samples"].dump());
    check(by.count("balance.levelCap") == 0, "the shipped schema's balance rows are shared: nothing of them");
    const json& u = by["recipes.unlock"];
    check(u.value("backend", "") == "live" && u.value("provenance", "") == "client-offline" && !u.contains("error"), "a live sample, provenance client-offline: " + u.dump());
    // rel322: the model reads the requirement by the binder's own rule (live_conv.h unlock_value on its bytes): the first recipe's
    // cleared requirement (its kind reads "Extern") is "always" to both, so it gives no evidence and the second recipe is sampled
    check(u["entry"] == "game:recipe_00000009", "the cleared first recipe reads always in the model as in the binder: " + u.dump());
    check(u["read"] == "game" && u["probe"] == "always" && u["readBack"] == "always" && u["element"].is_null(),
          "the requirement read as game, cleared by the lifted conversion, read back as always: " + u.dump());
    check(u["allowed"] == json::array({json::array({40, 12})}), "the second recipe's knowledge requirement (its 12 bytes at 16 + 20 + 4): " + u.dump());
    check(inside(u["touched"], u["allowed"]) && u["touched"] == json::array({json::array({40, 1}), json::array({44, 2}), json::array({48, 1})}),
          "only the requirement's own bytes were cleared: " + u.dump());
    check(u["reverted"] == true && u["bytesBefore"] == sha(recipes_resource()) && u["bytesAfter"] == u["bytesBefore"],
          "\"game\" written back by the same conversion restores the game's bytes exactly: " + u.dump());
    // a client-local live row whose conversion has no offline-provable function: never sampled
    FieldSpec& d = schema.registries.at("recipes").fields.at("duration");
    d.side = "client", d.joined_client = "localOnly";
    const json q = clientoffline::run_request(request(dir, true), schema, &why);
    for (const json& s : q["samples"]) check(s["field"] != "recipes.duration", "an unlifted live conversion is not proven offline: " + s.dump());
}

void a_no_op_boot_probe_is_skipped(const fs::path& dir) {
    const Schema schema = fixture_schema();
    json req = request(dir);
    std::string b = resource();
    // The double probe differs, but rounds back to the same float32 subnormal.
    const float tiny = std::numeric_limits<float>::denorm_min();
    std::memcpy(b.data() + 20, &tiny, sizeof tiny);
    put(dir / "resources" / "balance.bin", b);
    req["resources"][0]["sha256"] = sha(b);
    std::string why;
    const json p = clientoffline::run_request(req, schema, &why);
    check(!p.is_null(), "the no-op fixture loads: " + why);
    for (const json& sample : p["samples"])
        check(sample["field"] != "balance.durability.start", "a no-op boot probe is not evidence: " + sample.dump());
    check(p["unsampled"].contains("balance.durability.start"), "the no-op row stays unproven");
}

void an_identity_that_does_not_hold_refuses_the_proof(const fs::path& dir) {
    const Schema schema = fixture_schema();
    std::string why;
    json req = request(dir);
    req["resources"][0]["sha256"] = std::string(64, '0');
    check(clientoffline::run_request(req, schema, &why).is_null() && why.find("not the copied resource") != std::string::npos, "the resource's bytes: " + why);
    req = request(dir);
    req["exeSha256"] = std::string(64, 'd');
    check(clientoffline::run_request(req, schema, &why).is_null() && why.find("reflection dump is of exe") != std::string::npos, "the reflection's exe: " + why);
    req = request(dir);
    req["regmapDigest"] = std::string(64, 'e');
    check(clientoffline::run_request(req, schema, &why).is_null() && why.find("regmap") != std::string::npos, "the regmap/common: " + why);
    req = request(dir);
    req["side"] = "server";
    check(clientoffline::run_request(req, schema, &why).is_null(), "a server request");
    // the shipped schema has no client-local boot field: the proof holds nothing (it never proves a shared row)
    const json none = clientoffline::run_request(request(dir), generated_schema(), &why);
    check(!none.is_null() && none["samples"].empty(), "nothing for shared rows: " + none.dump().substr(0, 300));
}


// ---- 0.2.0-dev.32.2 (client-looks): each shipped registry a player's own game owns, proven offline on a fixture of its resource with
// the game's own type and member names (the layout of registry_model_fakes.cpp's) and its SHIPPED mapping and schema: every mapped
// client-local boot row sampled through the real boot writer, its unproven rows never ----
std::string shipped(const std::string& registry) {
    const std::string here = __FILE__;
    std::ifstream in(here.substr(0, here.rfind('/')) + "/../../../../regmap/common/" + registry + ".json");
    std::stringstream t;
    t << in.rdbuf();
    return t.str();
}
json T(const std::string& name, int kind, int size, const char* inner = nullptr, json fields = nullptr) {
    json t = {{"name", name}, {"kind", kind}, {"size", size}, {"inner", inner ? json(inner) : json(nullptr)}, {"layout", 0}};
    if (!fields.is_null()) t["fields"] = std::move(fields);
    return t;
}
json F(const std::string& name, const std::string& type, uint32_t offset) { return {{"name", name}, {"type", type}, {"offset", offset}}; }
// the UI bundle's types (kinds as kfc's dump: 1 bool, 10 float32, 17 typedef, 18 struct, 24 blob array)
json ui_types() {
    json values = json::array();
    for (uint32_t i = 0; i < 29; ++i) values.push_back(F(kc::rbtest::kUiOptions[i], "keen::FbUiDifficultyOptionValue", 12 * i));
    values.push_back(F("tombstoneMode", "keen::bool", 348));
    return json::array({T("keen::bool", 1, 1), T("keen::float32", 10, 4), T("keen::float", 17, 4, "keen::float32"),
                        T("keen::BlobArray<keen::float>", 24, 8, "keen::float"),
                        T("keen::FbUiDifficultyOptionValue", 18, 12, nullptr, json::array({F("isAvailable", "keen::bool", 0), F("steps", "keen::BlobArray<keen::float>", 4)})),
                        T("keen::FbUiDifficultyOptionValues", 18, 0x168, nullptr, values),
                        T("keen::FbUiDifficultySettings", 18, 0x168, nullptr, json::array({F("settingValues", "keen::FbUiDifficultyOptionValues", 0)})),
                        T("keen::FbUiMapIsolineConfig", 18, 8, nullptr, json::array({F("thickness", "keen::float32", 0), F("alpha", "keen::float32", 4)})),
                        [] { json t = T("keen::StaticArray<keen::FbUiMapIsolineConfig,3>", 19, 24, "keen::FbUiMapIsolineConfig"); t["count"] = 3; return t; }(),
                        T("keen::FbUiMapZoomConfig", 18, 28, nullptr, json::array({F("zoomScale", "keen::float32", 0),
                                                                                   F("isolineConfigs", "keen::StaticArray<keen::FbUiMapIsolineConfig,3>", 4)})),
                        T("keen::BlobArray<keen::FbUiMapZoomConfig>", 24, 8, "keen::FbUiMapZoomConfig"),
                        T("keen::FbUiAdventureMap", 18, 0x1b0, nullptr, json::array({F("zoomConfigs", "keen::BlobArray<keen::FbUiMapZoomConfig>", 0x1a8)})),
                        T("keen::FbUiMenu", 18, 0x1b0, nullptr, json::array({F("map", "keen::FbUiAdventureMap", 0)})),
                        T("keen::sint64", 9, 8), T("keen::Time", 18, 8, nullptr, json::array({F("value", "keen::sint64", 0)})),
                        T("keen::FbUiStartUpLogoSequence", 18, 120, nullptr, json::array({F("logoFadeDuration", "keen::Time", 0), F("logoIdleDuration", "keen::Time", 8),
                                                                                         F("postLogoDelay", "keen::Time", 104), F("mainMenuFadeInDuration", "keen::Time", 112)})),
                        T("keen::FbUiPreGame", 18, 0x80, nullptr, json::array({F("startUpSequence", "keen::FbUiStartUpLogoSequence", 0)})),
                        T("keen::FbUiBundle", 18, 0x3a0, nullptr, json::array({F("preGame", "keen::FbUiPreGame", 0), F("menu", "keen::FbUiMenu", 0x80),
                                                                               F("difficultySettings", "keen::FbUiDifficultySettings", 0x230)}))});
}
// a request over one registry's shipped mapping and one copied resource of the client
json look_request(const fs::path& dir, const std::string& registry, const json& types, const char* guid, const std::string& type, const std::string& bytes) {
    fs::remove_all(dir);
    const json refl = {{"exe_sha256", kExe}, {"types", types}};
    const std::string mapping = shipped(registry);
    put(dir / "refl.json", refl.dump());
    put(dir / "regmap" / (registry + ".json"), mapping);
    put(dir / "resources" / "look.bin", bytes);
    return {{"format", 1}, {"kind", "registry-client-offline-request"}, {"side", "client"}, {"exeSha256", kExe},
            {"regmapDigest", sha(registry + ".json\n" + sha(mapping) + "\n")},
            {"archive", {{"indexSha256", std::string(64, '1')}, {"resourcesSha256", std::string(64, '2')}, {"unpatched", true}}},
            {"refl", (dir / "refl.json").string()}, {"regmap", (dir / "regmap").string()},
            {"resources", json::array({{{"guid", guid}, {"type", type}, {"part", 0}, {"file", (dir / "resources" / "look.bin").string()}, {"sha256", sha(bytes)}}})}};
}
// the shipped schema's client-local rows of `registry` each proven: provenance client-offline, the real boot writer's probe read
// back, written back to the base's bytes exactly, the bytes it changed inside the field's own members. The rows regmap/common keeps
// unproven (`unproven`: no game code reads them) are sampled too, as the lab's producer samples them: kilnctl keeps them unproven
// by their row's reason whatever a sample says (regmap/README.md)
std::map<std::string, json> proves_shipped(const fs::path& dir, const std::string& registry, const json& request, size_t rows,
                                           const std::vector<std::string>& unproven) {
    std::string why;
    const json p = clientoffline::run_request(request, generated_schema(), &why);
    check(!p.is_null(), registry + ": the proof is written: " + why);
    std::map<std::string, json> by;
    std::string fields;
    for (const json& s : p["samples"]) by[s["field"]] = s, fields += s["field"].get<std::string>() + " ";
    check(by.size() == rows && p["unsampled"].empty(),
          registry + ": every mapped client-local row sampled: " + std::to_string(by.size()) + " samples (" + fields + "), unsampled " + p["unsampled"].dump());
    for (const std::string& f : unproven) check(by.count(registry + "." + f), registry + "." + f + ": an unproven row is sampled too (kilnctl keeps it unproven)");
    for (const auto& [f, s] : by) {
        check(s.value("provenance", "") == "client-offline" && s.value("backend", "") == "boot" && !s.contains("error"), f + ": a boot sample: " + s.dump());
        check(close(s["readBack"], s["probe"]) && s["probe"] != s["read"], f + ": the probe reads back (a float as its 32 bits keep it): " + s.dump());
        check(s["reverted"] == true && s["bytesAfter"] == s["bytesBefore"], f + ": written back to the base's bytes: " + s.dump());
        check(!s["touched"].empty() && inside(s["touched"], s["allowed"]), f + ": only the field's own bytes changed: " + s.dump());
    }
    (void)dir;
    return by;
}

void proves_difficulty_ui_offline(const fs::path& dir) {
    const std::vector<uint8_t> b = kc::rbtest::ui_bundle_bytes();
    const json req = look_request(dir, "difficultyUi", ui_types(), "46e14df6-fb8f-4f66-9463-e23b9e19e48e", "keen::FbUiBundle", std::string(b.begin(), b.end()));
    const auto by = proves_shipped(dir, "difficultyUi", req, 29, {});
    const json& d = by.at("difficultyUi.enemyDamage");
    check(d["read"].size() == 9 && d["read"][0] == 0.25 && d["probe"][0] != 0.25 && d["allowed"].size() == 1 && d["allowed"][0][1] == 4,
          "a list's sample: its element 0's four bytes: " + d.dump());
}

void proves_fog_offline(const fs::path& dir) {
    json types = json::array({T("keen::float32", 10, 4), T("keen::float", 17, 4, "keen::float32"), T("keen::uint32", 6, 4),
                                     T("keen::Color", 17, 4, "keen::uint32"),
                                     T("keen::float3", 18, 12, nullptr, json::array({F("x", "keen::float", 0), F("y", "keen::float", 4), F("z", "keen::float", 8)})),
                                     T("keen::VolumetricFog3Material", 18, 12, nullptr, json::array({F("extinction", "keen::float", 0), F("albedoColor", "keen::Color", 4),
                                                                                                     F("densityScale", "keen::float", 8)})),
                                     T("keen::VolumetricFog3MaterialWithNoiseBlend", 18, 16, "keen::VolumetricFog3Material",
                                       json::array({F("noiseBlend", "keen::float", 12)})),
                                     T("keen::StaticArray<keen::VolumetricFog3MaterialWithNoiseBlend,5>", 19, 80, "keen::VolumetricFog3MaterialWithNoiseBlend"),
                                     T("keen::VolumetricFog3BarrierMaterial", 18, 24, nullptr, json::array({F("extinction", "keen::float", 0), F("albedoColor", "keen::Color", 4),
                                                                                                            F("scatterBoost", "keen::float", 8)})),
                                     T("keen::VolumetricFog3Resource", 18, 280, nullptr, json::array({
                                         F("detailNoiseScale", "keen::float3", 0x10), F("detailNoiseMorphSpeed", "keen::float", 0x1c),
                                         F("materials", "keen::StaticArray<keen::VolumetricFog3MaterialWithNoiseBlend,5>", 0x30), F("rainExtinction", "keen::float", 0x80),
                                         F("snowExtinction", "keen::float", 0x84), F("blizzardExtinction", "keen::float", 0x88),
                                         F("heightFogMaterial", "keen::VolumetricFog3Material", 0x8c),
                                         F("cloudDetailNoiseTiling", "keen::float", 0xc4), F("cloudDetailNoiseWindScale", "keen::float", 0xc8),
                                         F("cameraFadeOutScale", "keen::float", 0xd0), F("cameraFadeOutEnd", "keen::float", 0xd4), F("cameraFadeOutPower", "keen::float", 0xd8),
                                         F("dangerousBarrierFogMaterial", "keen::VolumetricFog3BarrierMaterial", 0xe0),
                                         F("deadlyBarrierFogMaterial", "keen::VolumetricFog3BarrierMaterial", 0xf8),
                                         F("barrierDetailNoiseScale", "keen::float", 0x110), F("barrierDetailNoiseMorphSpeed", "keen::float", 0x114)}))});
    types[7]["count"] = 5;
    const std::vector<uint8_t> b = kc::rbtest::fog_bytes();
    const json req = look_request(dir, "fog", types, "55ea8659-a6c6-400f-9734-2b392524400c", "keen::VolumetricFog3Resource", std::string(b.begin(), b.end()));
    const auto by = proves_shipped(dir, "fog", req, 17, {});
    check(!by.contains("fog.cameraFade.slope") && !by.contains("fog.noise.detail.scaleY"), "renderer rows never reach boot");
    check(by.at("fog.deadly.density")["allowed"] == json::array({json::array({0x58, 4})}), "deadly is the array's element 2: " + by.at("fog.deadly.density").dump());
    check(by.at("fog.barrier.dangerous")["allowed"] == json::array({json::array({0xe0, 4})}), "a barrier's extinction: " + by.at("fog.barrier.dangerous").dump());
}

void proves_map_zoom_offline(const fs::path& dir) {
    const std::vector<uint8_t> b = kc::rbtest::ui_bundle_bytes();
    const json req = look_request(dir, "mapZoom", ui_types(), "46e14df6-fb8f-4f66-9463-e23b9e19e48e", "keen::FbUiBundle", std::string(b.begin(), b.end()));
    const auto by = proves_shipped(dir, "mapZoom", req, 2, {});
    const json& s = by.at("mapZoom.levels[].scale");
    check(s["read"] == 16.0 && s["element"] == 0 && s["allowed"].size() == 1 && s["allowed"][0][1] == 4,
          "a level's scale: element 0's four bytes, its isolines outside them: " + s.dump());
}

void proves_intro_offline(const fs::path& dir) {
    const std::vector<uint8_t> b = kc::rbtest::ui_bundle_bytes();
    const json req = look_request(dir, "intro", ui_types(), "46e14df6-fb8f-4f66-9463-e23b9e19e48e", "keen::FbUiBundle", std::string(b.begin(), b.end()));
    const auto by = proves_shipped(dir, "intro", req, 4, {});
    const json& s = by.at("intro.afterLogos");
    check(s["read"] == 0.6 && s["allowed"] == json::array({json::array({104, 8})}), "a time: its eight bytes, read in seconds: " + s.dump());
}

void proves_map_marker_looks_offline(const fs::path& dir) {
    json types = json::array({T("keen::bool", 1, 1), T("keen::uint8", 2, 1), T("keen::uint32", 6, 4), T("keen::float32", 10, 4),
                              T("keen::ObjectReference<keen::LocaTag>", 28, 16), T("keen::LocaTagReference", 17, 16, "keen::ObjectReference<keen::LocaTag>"),
                              T("keen::HashKey32", 18, 4, nullptr, json::array({F("value", "keen::uint32", 0)})),
                              T("keen::MapMarkerTypeId", 17, 4, "keen::HashKey32"),
                              T("keen::MapMarkerType", 18, 80, nullptr, json::array({F("typeName", "keen::LocaTagReference", 0), F("markerId", "keen::MapMarkerTypeId", 0x10),
                                                                                    F("canBeFiltered", "keen::bool", 0x17), F("isFastTravelDestination", "keen::bool", 0x18),
                                                                                    F("iconDisplaySize", "keen::float32", 0x3c)})),
                              T("keen::BlobArray<keen::MapMarkerType>", 24, 8, "keen::MapMarkerType"),
                              T("keen::BlobArray<keen::MapMarkerTypeId>", 24, 8, "keen::MapMarkerTypeId"),
                              T("keen::MapMarkerMap", 18, 24, nullptr, json::array({F("keys", "keen::BlobArray<keen::MapMarkerTypeId>", 8),
                                                                                   F("values", "keen::BlobArray<keen::MapMarkerType>", 16)})),
                              T("keen::MapMarkerRegistryResource", 18, 24, nullptr, json::array({F("mapMarkers", "keen::MapMarkerMap", 0)}))});
    const std::vector<uint8_t> b = kc::rbtest::marker_bytes({{0x5f4e9d84u, false}, {0x1095684eu, true}, {0xa17072beu, true}});
    const json req = look_request(dir, "mapMarkerLooks", types, "d165e819-f603-42a3-8f7d-827e9e8cb97a", "keen::MapMarkerRegistryResource",
                                  std::string(b.begin(), b.end()));
    const auto by = proves_shipped(dir, "mapMarkerLooks", req, 1, {});
    const json& s = by.at("mapMarkerLooks.fastTravelAction");
    check(s["entry"] == "game:marker_5f4e9d84" && s["read"] == false && s["probe"] == true && s["allowed"] == json::array({json::array({0x40 + 0x18, 1})}),
          "an array entry: its own element's flag byte, the entry named by its kind's id: " + s.dump());
}
}  // namespace

int main() {
    const char* out = std::getenv("KILN_OUT");
    const fs::path dir = fs::path(out ? out : "/tmp") / "client-offline-harness-fixture";
    fs::remove_all(dir);
    int failed = 0;
    const std::pair<const char*, void (*)(const fs::path&)> groups[] = {{"proves_the_client_local_boot_rows", proves_the_client_local_boot_rows},
                                                                       {"proves_a_client_local_live_row_through_its_lifted_conversion",
                                                                        proves_a_client_local_live_row_through_its_lifted_conversion},
                                                                       {"a_no_op_boot_probe_is_skipped", a_no_op_boot_probe_is_skipped},
                                                                       {"an_identity_that_does_not_hold_refuses_the_proof", an_identity_that_does_not_hold_refuses_the_proof},
                                                                       {"proves_difficulty_ui_offline", proves_difficulty_ui_offline},
                                                                       {"proves_fog_offline", proves_fog_offline},
                                                                       {"proves_map_zoom_offline", proves_map_zoom_offline},
                                                                       {"proves_intro_offline", proves_intro_offline},
                                                                       {"proves_map_marker_looks_offline", proves_map_marker_looks_offline}};
    for (const auto& [name, fn] : groups) {
        try {
            fn(dir);
        } catch (const std::exception& e) {
            ++failed;
            std::printf("client-offline-harness-test: FAIL %s: %s (after %d checks)\n", name, e.what(), checks);
        }
    }
    fs::remove_all(dir);
    if (failed) {
        std::printf("client-offline-harness-test: %d group(s) failed, %d checks passed\n", failed, checks);
        return 1;
    }
    std::printf("client-offline-harness-test: %d checks passed\n", checks);
    return 0;
}
