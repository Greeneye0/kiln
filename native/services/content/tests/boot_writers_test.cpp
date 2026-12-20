// SPDX-License-Identifier: MIT
// The registry's boot back-end (registry/boot_bridge.cpp write, lane G4), on the host with ASan/UBSan, over synthetic resources:
//   - array entries (entries kind array: one element of a resource's list is one entry, G11's materials): a restart field of
//     element 1 is written in element 1 only, through its element in the copy; an array entry whose element the stage did not
//     hand over is refused, never written at the list's root; a single entry's field is written as before, byte for byte;
//     the lab proof samples an array entry's boot field (registry/proof.cpp boot_sample) on its element; a kept plan keeps
//     each array entry's element (plan_cache.h Plan::elements).
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <string>
#include <tuple>
#include <vector>

#include "../gamedata.h"
#include "../registry/boot_hooks.h"
#include "../registry/plan_cache.h"
#include "../registry/proof.h"
#include "../registry/schema_ir.h"
#include "../registry/stage.h"
#include <fstream>
#include <sstream>

namespace kc::gd {
std::map<std::string, const TType*>& named();  // registry_model_fakes.cpp: the build's types, by name
}
namespace kc::rbtest {  // registry_model_fakes.cpp: the client's UI bundle (keen::FbUiBundle, the game's member names) and its bytes
extern const char* const kUiOptions[29];
void ui_bundle_types();
std::vector<uint8_t> ui_bundle_bytes();
std::vector<float> ui_steps(size_t i);
void fog_types();  // keen::VolumetricFog3Resource in the game's layout, and its shipped values
std::vector<uint8_t> fog_bytes();
void marker_types();  // keen::MapMarkerRegistryResource in the game's layout: mapMarkers.values[] of 80-byte kinds
std::vector<uint8_t> marker_bytes(const std::vector<std::pair<uint32_t, bool>>& kinds);
}

namespace {
using namespace kc::registry;
namespace plan = kc::registry::plan_cache;
int checks = 0, failures = 0;
void check(bool ok, const std::string& what) {
    ++checks;
    if (!ok) {
        ++failures;
        std::printf("FAIL %s\n", what.c_str());
    }
}

// ---- keen::TerraformingEfficiencyRegistryResource (synthetic): {buildingConfigs BlobArray<BuildingMaterialConfig> +0,
// terrainConfigs BlobArray<TerrainMaterialConfig> +8}; a config {material {value u8} +0, hardness enum u8 +1, healthPoints u32 +4}
const char* kTerra = "keen::TerraformingEfficiencyRegistryResource";
void terra_types() {
    using namespace kc::gd;
    static TType u8, u32, mat, hard, cfg, arr, tcfg, tarr, res;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u8.name = u8.brief = "uint8", u8.kind = K_U8, u8.size = 1;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    mat.name = "keen::BuildingMaterial", mat.brief = "BuildingMaterial", mat.kind = K_STRUCT, mat.size = 1, mat.fields = {{"value", rec(u8), 0}};
    hard.name = "keen::Hardness", hard.brief = "Hardness", hard.kind = K_ENUM, hard.size = 1, hard.inner_rec = rec(u8);
    hard.en = std::make_shared<kc::EnumInfo>();
    hard.en->values = {{"Soft", 0}, {"Medium", 1}, {"Hard", 2}};
    cfg.name = "keen::BuildingMaterialConfig", cfg.brief = "BuildingMaterialConfig", cfg.kind = K_STRUCT, cfg.size = 8;
    cfg.fields = {{"buildingMaterial", rec(mat), 0}, {"hardness", rec(hard), 1}, {"healthPoints", rec(u32), 4}};
    arr.name = arr.brief = "keen::BlobArray<keen::BuildingMaterialConfig>", arr.kind = K_BLOBARRAY, arr.size = 8, arr.inner_rec = rec(cfg);
    tcfg.name = "keen::TerrainMaterialConfig", tcfg.brief = "TerrainMaterialConfig", tcfg.kind = K_STRUCT, tcfg.size = 8;
    tcfg.fields = {{"terrainMaterial", rec(mat), 0}, {"healthPoints", rec(u32), 4}};
    tarr.name = tarr.brief = "keen::BlobArray<keen::TerrainMaterialConfig>", tarr.kind = K_BLOBARRAY, tarr.size = 8, tarr.inner_rec = rec(tcfg);
    res.name = kTerra, res.brief = "TerraformingEfficiencyRegistryResource", res.kind = K_STRUCT, res.size = 16;
    res.fields = {{"buildingConfigs", rec(arr), 0}, {"terrainConfigs", rec(tarr), 8}};
    named()[res.name] = &res;
}
// the resource's bytes: the header, two building configs at 16 (materials 2 and 5), one terrain config at 32 (material 7)
std::vector<uint8_t> terra_bytes() {
    std::vector<uint8_t> b(48, 0);
    auto u32 = [&](size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); };
    auto s32 = [&](size_t at, int32_t v) { std::memcpy(b.data() + at, &v, 4); };
    s32(0, 16), u32(4, 2);   // buildingConfigs: 16 bytes on, 2 elements
    s32(8, 24), u32(12, 1);  // terrainConfigs: at 32
    b[16] = 2, b[17] = 1, u32(20, 100);  // building 2: Medium, 100 hp
    b[24] = 5, b[25] = 2, u32(28, 300);  // building 5: Hard, 300 hp
    b[32] = 7, u32(36, 50);              // terrain 7: 50 hp
    return b;
}
uint32_t u32_at(const std::vector<uint8_t>& b, size_t at) {
    uint32_t v = 0;
    std::memcpy(&v, b.data() + at, 4);
    return v;
}

map::RegistryMap materials(const char* registry, const char* array) {
    map::RegistryMap m;
    m.registry = registry;
    m.entries.kind = map::EntryKind::Array;
    m.entries.resource_type = kTerra;
    m.entries.array = array;
    map::Row hp;
    hp.field = "healthPoints", hp.paths = {"healthPoints"}, hp.conv = "int", hp.read = map::Read::Restart, hp.backend = map::Backend::Boot;
    m.rows[hp.field] = hp;
    map::Row hard;
    hard.field = "hardness", hard.paths = {"hardness"}, hard.conv = "enum", hard.read = map::Read::Restart, hard.backend = map::Backend::Boot;
    hard.values = {{"soft", "Soft"}, {"medium", "Medium"}, {"hard", "Hard"}};
    m.rows[hard.field] = hard;
    return m;
}
RegistrySpec materials_spec(const char* registry) {
    RegistrySpec rs;
    rs.name = registry;
    FieldSpec hp;
    hp.name = "healthPoints", hp.type = FieldType::Int, hp.min = 0, hp.max = 1000000, hp.applies = Applies::Restart, hp.ops = FieldOps::Number;
    rs.fields[hp.name] = hp;
    FieldSpec hard;
    hard.name = "hardness", hard.type = FieldType::Enum, hard.enum_values = {"soft", "medium", "hard"}, hard.applies = Applies::Restart, hard.ops = FieldOps::Set;
    rs.fields[hard.name] = hard;
    return rs;
}
ChainRow set_row(const Value& v) {
    ChainRow c;
    c.kind = WriterKind::Registry;
    c.mod = c.who = "materials-mod";
    c.source = "content/m.json";
    c.op.set = true;
    c.op.value = v;
    return c;
}

void array_entries() {
    terra_types();
    const map::RegistryMap reg = materials("materials", "buildingConfigs");
    const RegistrySpec rs = materials_spec("materials");
    KilnAssetKey key{};
    key.guid[0] = 0x7e;
    const std::vector<uint8_t> base = terra_bytes();
    // element 1 (building material 5): 300 hp -> 450, Hard -> Soft; element 0 and the terrain list untouched
    {
        stage::BootResource rb;
        rb.key = key, rb.type = kTerra;
        rb.fields.push_back({FieldRef{"materials", "game:building_00000005", "healthPoints"}, &reg, &reg.rows.at("healthPoints"),
                             rs.fields.at("healthPoints"), {set_row(Value::integer(450))}, 1});
        rb.fields.push_back({FieldRef{"materials", "game:building_00000005", "hardness"}, &reg, &reg.rows.at("hardness"), rs.fields.at("hardness"),
                             {set_row(Value::text("soft"))}, 1});
        std::vector<uint8_t> copy = base;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        const size_t n = boothook::write(key, kTerra, &copy, rb, &out, &notes);
        check(out.size() == 2 && out[0].ok && out[1].ok, "array entry: both of element 1's fields written (" + (out.empty() ? "" : out[0].why) + ")");
        check(n == 2 && u32_at(copy, 28) == 450 && copy[25] == 0, "array entry: element 1 holds 450 hp and Soft");
        std::vector<uint8_t> expect = base;
        const uint32_t hp = 450;
        std::memcpy(expect.data() + 28, &hp, 4);
        expect[25] = 0;
        check(copy == expect, "array entry: no other byte changed (element 0, the headers, the terrain list)");
        check(u32_at(copy, 20) == 100 && copy[17] == 1 && u32_at(copy, 36) == 50, "array entry: element 0 and the terrain config keep their values");
    }
    // the same row on element 0, and a terrain entry of the other array of the same resource
    {
        const map::RegistryMap treg = materials("terrainMaterials", "terrainConfigs");
        const RegistrySpec trs = materials_spec("terrainMaterials");
        stage::BootResource rb;
        rb.key = key, rb.type = kTerra;
        rb.fields.push_back({FieldRef{"materials", "game:building_00000002", "healthPoints"}, &reg, &reg.rows.at("healthPoints"),
                             rs.fields.at("healthPoints"), {set_row(Value::integer(101))}, 0});
        rb.fields.push_back({FieldRef{"terrainMaterials", "game:terrain_00000007", "healthPoints"}, &treg, &treg.rows.at("healthPoints"),
                             trs.fields.at("healthPoints"), {set_row(Value::integer(51))}, 0});
        std::vector<uint8_t> copy = base;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        boothook::write(key, kTerra, &copy, rb, &out, &notes);
        check(out.size() == 2 && out[0].ok && out[1].ok && u32_at(copy, 20) == 101 && u32_at(copy, 28) == 300 && u32_at(copy, 36) == 51,
              "array entries of two lists of one resource: each written in its own list's element");
    }
    // an array entry without its element is refused, nothing written (never the list's root, never element 0 by default)
    {
        stage::BootResource rb;
        rb.key = key, rb.type = kTerra;
        rb.fields.push_back({FieldRef{"materials", "game:building_00000005", "healthPoints"}, &reg, &reg.rows.at("healthPoints"),
                             rs.fields.at("healthPoints"), {set_row(Value::integer(450))}});
        std::vector<uint8_t> copy = base;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        const size_t n = boothook::write(key, kTerra, &copy, rb, &out, &notes);
        check(n == 0 && out.size() == 1 && !out[0].ok && out[0].why.find("place in its resource's list is not known") != std::string::npos && copy == base,
              "array entry without its element: refused with the reason, the copy as it was");
    }
    // the lab proof samples an array entry's boot field on its element: read 300, the probe written there and read back
    {
        const json s = proof::boot_sample(reg, rs, "healthPoints", "game:building_00000005", key, kTerra, base, 1);
        check(s.is_object() && s.value("read", json()) == 300 && s.contains("probe") && s["readBack"] == s["probe"] && s.value("reverted", false),
              "proof: element 1's healthPoints sampled (read 300, probe read back): " + s.dump());
        check(s.is_object() && s["rawBefore"] == json::array({300}), "proof: its raw member is element 1's: " + (s.is_object() ? s["rawBefore"].dump() : ""));
    }
    // a kept plan keeps an array entry's element (a hit has no model to ask), and a plan without one reads as before
    {
        plan::Plan p;
        p.places["materials|game:building_00000005"] = {"7e000000000000000000000000000000/00000000/0", kTerra};
        p.elements["materials|game:building_00000005"] = 1;
        const json j = plan::plan_json(p);
        plan::Plan back;
        std::string why;
        check(plan::plan_in(j, Schema{}, &back, &why) && back.elements.size() == 1 && back.elements.at("materials|game:building_00000005") == 1,
              "plan cache: the element comes back (" + why + ")");
        plan::Plan none;
        none.places = p.places;
        const json k = plan::plan_json(none);
        check(!k.contains("elements"), "plan cache: a plan without array entries has no elements member (its text as before)");
    }
}

// a single entry's field (a resource's own paths) is written as before: the boot back-end's bytes do not move
void single_unchanged() {
    using namespace kc::gd;
    static TType u32, bal;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    bal.name = "test::Single", bal.brief = "Single", bal.kind = K_STRUCT, bal.size = 8;
    bal.fields = {{"playerLevelCap", reinterpret_cast<uintptr_t>(&u32), 0}, {"skillPointsPerLevel", reinterpret_cast<uintptr_t>(&u32), 4}};
    named()[bal.name] = &bal;
    map::RegistryMap reg;
    reg.registry = "single";
    reg.entries.kind = map::EntryKind::Single;
    reg.entries.resource_type = "test::Single";
    map::Row cap;
    cap.field = "levelCap", cap.paths = {"playerLevelCap"}, cap.conv = "int", cap.read = map::Read::Restart, cap.backend = map::Backend::Boot;
    reg.rows[cap.field] = cap;
    FieldSpec f;
    f.name = "levelCap", f.type = FieldType::Int, f.min = 1, f.max = 1000, f.applies = Applies::Restart;
    std::vector<uint8_t> base(8, 0);
    base[0] = 50, base[4] = 3;
    stage::BootResource rb;
    rb.type = "test::Single";
    rb.fields.push_back({FieldRef{"single", "game:single", "levelCap"}, &reg, &reg.rows.at("levelCap"), f, {set_row(Value::integer(60))}});
    std::vector<uint8_t> copy = base;
    std::vector<stage::BootOutcome> out;
    std::vector<std::string> notes;
    boothook::write(rb.key, rb.type, &copy, rb, &out, &notes);
    std::vector<uint8_t> expect = base;
    expect[0] = 60;
    check(out.size() == 1 && out[0].ok && copy == expect, "a single entry's field: written at the resource's own path, nothing else");
}

// ---- 0.2.0-dev.32.2 (client-looks): the shipped mapping (regmap/common/<registry>.json, this tree's) of a registry a player's own
// game owns, written by the real boot writer on a client copy ----
map::RegistryMap shipped(const std::string& registry) {
    const std::string here = __FILE__;
    std::ifstream in(here.substr(0, here.rfind('/')) + "/../../../../regmap/common/" + registry + ".json");
    std::stringstream text;
    text << in.rdbuf();
    map::RegistryMap m;
    std::vector<std::string> errs;
    if (!map::load_common(map::json::parse(text.str()), &m, &errs) || !errs.empty()) throw std::runtime_error(registry + ": the shipped mapping does not load");
    return m;
}
float f32_at(const std::vector<uint8_t>& b, size_t at) {
    float v = 0;
    std::memcpy(&v, b.data() + at, 4);
    return v;
}
Value floats(const std::vector<float>& v) {
    std::vector<Value> out;
    for (float x : v) out.push_back(Value::number(x));
    return Value::of_list(std::move(out));
}
// the first byte that differs from `a`, the last one, and how many (none: {0, 0, 0})
std::tuple<size_t, size_t, size_t> changed(const std::vector<uint8_t>& a, const std::vector<uint8_t>& b) {
    size_t first = SIZE_MAX, last = 0, n = 0;
    for (size_t i = 0; i < std::min(a.size(), b.size()); ++i)
        if (a[i] != b[i]) first = std::min(first, i), last = i, ++n;
    return {n ? first : 0, last, n};
}

void difficulty_ui_lists() {
    kc::rbtest::ui_bundle_types();
    const map::RegistryMap reg = shipped("difficultyUi");
    const Schema schema = generated_schema();
    const RegistrySpec& rs = schema.registries.at("difficultyUi");
    const std::vector<uint8_t> base = kc::rbtest::ui_bundle_bytes();
    const char* type = "keen::FbUiBundle";
    KilnAssetKey key{};
    auto write = [&](const std::string& field, const Value& v, const std::string& side, std::vector<uint8_t>* copy) {
        stage::BootResource rb;
        rb.key = key, rb.type = type, rb.side = side;
        rb.fields.push_back({FieldRef{"difficultyUi", "game:difficulty_ui", field}, &reg, &reg.rows.at(field), rs.fields.at(field), {set_row(v)}});
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        boothook::write(key, type, copy, rb, &out, &notes);
        return out;
    };
    auto steps_at = [&](const std::vector<uint8_t>& b, size_t option) {
        const size_t header = 0x230 + 12 * option + 4;
        int32_t rel = 0;
        std::memcpy(&rel, b.data() + header, 4);
        return header + static_cast<size_t>(rel);
    };
    // an in-place edit of one step: only that float's four bytes change (the header, the other steps and every other list keep theirs)
    {
        std::vector<float> s = kc::rbtest::ui_steps(0);
        s[2] = 0.8f;
        std::vector<uint8_t> copy = base;
        const auto out = write("enemyDamage", floats(s), "client", &copy);
        check(out.size() == 1 && out[0].ok, "difficultyUi.enemyDamage: written (" + (out.empty() ? std::string() : out[0].why) + ")");
        const auto [first, last, n] = changed(base, copy);
        const size_t at = steps_at(base, 0) + 8;
        check(copy.size() == base.size() && n > 0 && first >= at && last < at + 4 && f32_at(copy, at) == 0.8f,
              "difficultyUi.enemyDamage[2]: only its own four bytes changed");
    }
    // a longer list (the menu offers more steps): placed behind the copy, its header repointed; the old bytes and every other list stay
    {
        const std::vector<float> longer = {1, 2, 4, 8, 12, 20, 30, 45, 60, 90, 120};
        std::vector<uint8_t> copy = base;
        const auto out = write("dayTime", floats(longer), "client", &copy);
        check(out.size() == 1 && out[0].ok, "difficultyUi.dayTime: a list of another length written (" + (out.empty() ? std::string() : out[0].why) + ")");
        nlohmann::json got;
        std::string why;
        check(model::bytes_member(copy.data(), copy.size(), type, "difficultySettings.settingValues.dayTime.steps", &got, &why) &&
                  got.size() == longer.size() && got[0] == 1.0 && got[10] == 120.0,
              "difficultyUi.dayTime: the longer list reads back in its order: " + got.dump() + " " + why);
        check(copy.size() > base.size() && std::equal(base.begin(), base.begin() + 0x230 + 12 * 16 + 4, copy.begin()),
              "difficultyUi.dayTime: every byte before its header kept");
        for (size_t i = 0; i < 29; ++i) {
            if (i == 16) continue;
            nlohmann::json other;
            model::bytes_member(copy.data(), copy.size(), type, std::string("difficultySettings.settingValues.") + kc::rbtest::kUiOptions[i] + ".steps", &other, &why);
            check(other.size() == kc::rbtest::ui_steps(i).size() && other[0] == double(kc::rbtest::ui_steps(i)[0]),
                  std::string("difficultyUi: ") + kc::rbtest::kUiOptions[i] + " kept its steps beside a resized list");
        }
        // and back to a shorter one than the game's
        std::vector<uint8_t> shorter = base;
        const auto out2 = write("dayTime", floats({5, 10}), "client", &shorter);
        check(out2.size() == 1 && out2[0].ok && model::bytes_member(shorter.data(), shorter.size(), type, "difficultySettings.settingValues.dayTime.steps", &got, &why) &&
                  got == nlohmann::json::array({5.0, 10.0}),
              "difficultyUi.dayTime: a shorter list: " + got.dump());
    }
    // 0.2.0-dev.33.17: a list longer than the field's maxItems (32: the menu's copy cannot grow past it and the game closes), or
    // shorter than its minItems (1), is never written, whatever path brought it; 32 and 1 are
    {
        std::vector<float> s33, s32;
        for (int i = 0; i < 33; ++i) s33.push_back(1.0f + float(i));
        s32.assign(s33.begin(), s33.begin() + 32);
        std::vector<uint8_t> copy = base;
        const auto out = write("dayTime", floats(s33), "client", &copy);
        check(out.size() == 1 && !out[0].ok && out[0].why == "dayTime: at most 32 values, not 33" && copy == base,
              "difficultyUi.dayTime: 33 steps not written: " + (out.empty() ? std::string() : out[0].why));
        const auto out32 = write("dayTime", floats(s32), "client", &copy);
        nlohmann::json got;
        std::string why;
        check(out32.size() == 1 && out32[0].ok &&
                  model::bytes_member(copy.data(), copy.size(), type, "difficultySettings.settingValues.dayTime.steps", &got, &why) && got.size() == 32,
              "difficultyUi.dayTime: 32 steps written: " + got.dump() + " " + why);        // and an empty list (minItems 1: an empty slider draws nothing and its keys read a step past the list) never; one step is
        std::vector<uint8_t> none = base;
        const auto out0 = write("dayTime", floats({}), "client", &none);
        check(out0.size() == 1 && !out0[0].ok && out0[0].why == "dayTime: at least 1 value, not 0" && none == base,
              "difficultyUi.dayTime: an empty list not written: " + (out0.empty() ? std::string() : out0[0].why));
        std::vector<uint8_t> one = base;
        const auto out1 = write("dayTime", floats({30}), "client", &one);
        check(out1.size() == 1 && out1[0].ok &&
                  model::bytes_member(one.data(), one.size(), type, "difficultySettings.settingValues.dayTime.steps", &got, &why) &&
                  got == nlohmann::json::array({30.0}),
              "difficultyUi.dayTime: one step written: " + got.dump() + " " + why);
    }
    // the server never writes a client-only field, even when one reached its plan: skipped with the reason, the bytes unchanged
    {
        std::vector<uint8_t> copy = base;
        const auto out = write("enemyDamage", floats({1, 2}), "server", &copy);
        check(out.size() == 1 && !out[0].ok && out[0].why == "client-only field: it applies on each player's own game" && copy == base,
              "difficultyUi on the server: not written: " + (out.empty() ? std::string() : out[0].why));
    }
}

// fog: a named material is its element of the game's static array (deadly = element 2), a barrier group's value its own member;
// each write changes only that float's four bytes
void fog_writes() {
    kc::rbtest::fog_types();
    const map::RegistryMap reg = shipped("fog");
    const Schema schema = generated_schema();
    const RegistrySpec& rs = schema.registries.at("fog");
    const std::vector<uint8_t> base = kc::rbtest::fog_bytes();
    const char* type = "keen::VolumetricFog3Resource";
    for (const auto& [field, at, value] : std::vector<std::tuple<std::string, size_t, float>>{
             {"decorative.extinction", 0x30, 0.25f}, {"decorative.density", 0x38, 0.6f},
             {"dangerous.extinction", 0x40, 0.7f}, {"dangerous.density", 0x48, 0.2f},
             {"deadly.extinction", 0x50, 0.25f}, {"deadly.density", 0x58, 0.8f},
             {"cloud.extinction", 0x60, 0.25f}, {"cloud.density", 0x68, 0.6f},
             {"trees.extinction", 0x70, 0.02f}, {"trees.density", 0x78, 0.2f},
             {"weather.rain", 0x80, 0.01f}, {"weather.snow", 0x84, 0.01f}, {"weather.blizzard", 0x88, 0.01f},
             {"barrier.dangerous", 0xe0, 0.7f}, {"barrier.deadly", 0xf8, 0.9f}}) {
        stage::BootResource rb;
        rb.type = type, rb.side = "client";
        rb.fields.push_back({FieldRef{"fog", "game:fog", field}, &reg, &reg.rows.at(field), rs.fields.at(field), {set_row(Value::number(value))}});
        std::vector<uint8_t> copy = base;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        boothook::write(rb.key, type, &copy, rb, &out, &notes);
        const auto [first, last, n] = changed(base, copy);
        check(out.size() == 1 && out[0].ok && n > 0 && first >= at && last < at + 4 && f32_at(copy, at) == value,
              "fog." + field + ": only its own four bytes at its member (" + (out.empty() ? std::string() : out[0].why) + ")");
    }
}

// mapZoom: a level's scale is written in its element in place (only its four bytes: the level's isolines, the other levels and the
// list's header keep theirs); a list of another length is refused (the levels' other settings are the game's)
void map_zoom_writes() {
    kc::rbtest::ui_bundle_types();
    const map::RegistryMap reg = shipped("mapZoom");
    const Schema schema = generated_schema();
    const RegistrySpec& rs = schema.registries.at("mapZoom");
    const std::vector<uint8_t> base = kc::rbtest::ui_bundle_bytes();
    const char* type = "keen::FbUiBundle";
    nlohmann::json levels;
    std::string why;
    check(model::bytes_member(base.data(), base.size(), type, "menu.map.zoomConfigs", &levels, &why) && levels.size() == 5, "five levels: " + why);
    auto list_of = [&](const std::vector<double>& scales) {
        std::vector<Value> out;
        for (double x : scales) {
            Value el;
            el.kind = Value::Struct, el.keys = {"scale"}, el.list = {Value::number(x)};
            out.push_back(el);
        }
        return Value::of_list(std::move(out));
    };
    auto write = [&](const Value& v, std::vector<uint8_t>* copy) {
        stage::BootResource rb;
        rb.type = type, rb.side = "client";
        rb.fields.push_back({FieldRef{"mapZoom", "game:map_zoom", "levels"}, &reg, &reg.rows.at("levels"), rs.fields.at("levels"), {set_row(v)}});
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        boothook::write(rb.key, type, copy, rb, &out, &notes);
        return out;
    };
    int32_t rel = 0;
    std::memcpy(&rel, base.data() + 0x80 + 0x1a8, 4);
    const size_t el2 = 0x80 + 0x1a8 + static_cast<size_t>(rel) + 2 * 28;
    {
        std::vector<uint8_t> copy = base;
        const auto out = write(list_of({16, 8, 3.5, 2, 0.7f}), &copy);
        const auto [first, last, n] = changed(base, copy);
        check(out.size() == 1 && out[0].ok && copy.size() == base.size() && n > 0 && first >= el2 && last < el2 + 4 && f32_at(copy, el2) == 3.5f,
              "mapZoom.levels[2].scale: only its own four bytes (" + (out.empty() ? std::string() : out[0].why) + ")");
    }
    {
        std::vector<uint8_t> copy = base;
        const auto out = write(list_of({16, 8, 4, 2, 0.7f, 0.3}), &copy);
        check(out.size() == 1 && !out[0].ok && out[0].why.find("cannot change") != std::string::npos && copy == base,
              "mapZoom.levels: a sixth level is refused, nothing written: " + (out.empty() ? std::string() : out[0].why));
    }
}

// intro: seconds in, signed nanoseconds in the game's keen::Time; each value its own eight bytes
void intro_writes() {
    kc::rbtest::ui_bundle_types();
    const map::RegistryMap reg = shipped("intro");
    const Schema schema = generated_schema();
    const RegistrySpec& rs = schema.registries.at("intro");
    const std::vector<uint8_t> base = kc::rbtest::ui_bundle_bytes();
    const char* type = "keen::FbUiBundle";
    for (const auto& [field, at, seconds, ns] : std::vector<std::tuple<std::string, size_t, double, int64_t>>{
             {"logoFade", 0, 0.5, 500000000}, {"logoHold", 8, 0.25, 250000000}, {"afterLogos", 104, 0.0, 0}, {"menuFade", 112, 3.0, 3000000000}}) {
        stage::BootResource rb;
        rb.type = type, rb.side = "client";
        rb.fields.push_back({FieldRef{"intro", "game:intro", field}, &reg, &reg.rows.at(field), rs.fields.at(field), {set_row(Value::number(seconds))}});
        std::vector<uint8_t> copy = base;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        boothook::write(rb.key, type, &copy, rb, &out, &notes);
        int64_t got = 0;
        std::memcpy(&got, copy.data() + at, 8);
        const auto [first, last, n] = changed(base, copy);
        check(out.size() == 1 && out[0].ok && n > 0 && first >= at && last < at + 8 && got == ns,
              "intro." + field + ": its nanoseconds, nothing else (" + (out.empty() ? std::string() : out[0].why) + ")");
    }
}

// mapMarkerLooks: an array entry (an element of mapMarkers.values) is written through "mapMarkers.values[<its element>]." in the copy:
// only its own flag's byte changes, never another kind's or the list's root
void map_marker_looks_writes() {
    kc::rbtest::marker_types();
    const map::RegistryMap reg = shipped("mapMarkerLooks");
    const Schema schema = generated_schema();
    const RegistrySpec& rs = schema.registries.at("mapMarkerLooks");
    const std::vector<std::pair<uint32_t, bool>> kinds = {{0x5f4e9d84u, false}, {0x1095684eu, true}, {0xa17072beu, true}, {0x0000002au, false}};
    const std::vector<uint8_t> base = kc::rbtest::marker_bytes(kinds);
    const char* type = "keen::MapMarkerRegistryResource";
    check(reg.entries.kind == map::EntryKind::Array && reg.entries.array == "mapMarkers.values", "the shipped source: the kinds' list by its path");
    for (const auto& [element, value] : std::vector<std::pair<int32_t, bool>>{{2, false}, {0, true}, {3, true}}) {
        stage::BootResource rb;
        rb.type = type, rb.side = "client";
        rb.fields.push_back({FieldRef{"mapMarkerLooks", "game:marker", "fastTravelAction"}, &reg, &reg.rows.at("fastTravelAction"),
                             rs.fields.at("fastTravelAction"), {set_row(Value::boolean(value))}, element});
        std::vector<uint8_t> copy = base;
        std::vector<stage::BootOutcome> out;
        std::vector<std::string> notes;
        boothook::write(rb.key, type, &copy, rb, &out, &notes);
        const size_t at = 0x40 + 80 * static_cast<size_t>(element) + 0x18;
        const auto [first, last, n] = changed(base, copy);
        check(out.size() == 1 && out[0].ok && n == 1 && first == at && copy[at] == (value ? 1 : 0),
              "mapMarkerLooks element " + std::to_string(element) + ": only its own flag (" + (out.empty() ? std::string() : out[0].why) + ")");
    }
    // without its element (a stage that lost it): refused, nothing written at the list's root
    stage::BootResource rb;
    rb.type = type, rb.side = "client";
    rb.fields.push_back({FieldRef{"mapMarkerLooks", "game:marker", "fastTravelAction"}, &reg, &reg.rows.at("fastTravelAction"),
                         rs.fields.at("fastTravelAction"), {set_row(Value::boolean(false))}});
    std::vector<uint8_t> copy = base;
    std::vector<stage::BootOutcome> out;
    std::vector<std::string> notes;
    boothook::write(rb.key, type, &copy, rb, &out, &notes);
    check(out.size() == 1 && !out[0].ok && copy == base, "mapMarkerLooks without its element: refused, nothing written");
}
}  // namespace

int main() {
    try {
        array_entries();
        single_unchanged();
        difficulty_ui_lists();
        fog_writes();
        map_zoom_writes();
        intro_writes();
        map_marker_looks_writes();
    } catch (const std::exception& e) {
        std::printf("FAIL exception: %s\n", e.what());
        ++failures;
    }
    std::printf("boot-writers: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
