// SPDX-License-Identifier: MIT
// kiln.content registry stage: B2 per-resource base cache, build-time decoder fingerprint, KBC1 binary
// integrity guards, and multi-process/OS failure tests. No game, no Wine.
#include <algorithm>
#include <array>
#include <cerrno>
#include <chrono>
#include <csignal>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <regex>
#include <set>
#include <stdexcept>
#include <string>
#include <sys/resource.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <thread>
#include <unistd.h>
#include <vector>

#include "../../../core/src/services/boot_gamedata.h"
#include "../registry/base_early.h"
#include "../registry/base_parts.h"
#include "../registry/model.h"
#include "../registry/plan_cache.h"
#include "../registry/regmap.h"
#include "../registry/schema_ir.h"
#include "../registry/stage.h"

namespace kc {
std::string guid_text(const uint8_t g[16]);
bool guid_parse(const std::string& s, uint8_t out[16]);
}  // namespace kc

namespace kc::registry::stage {
std::string cache_family(const Env& env, const map::RegMap& rm, const model::Need& need);
std::string cache_path(const std::string& family);
}  // namespace kc::registry::stage

namespace {

using namespace kc::registry;
namespace fs = std::filesystem;

int g_checks = 0;
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    ++g_checks;
}

std::string g(int n) {
    char b[40];
    std::snprintf(b, sizeof b, "%08x-0000-4000-8000-%012x", n, n);
    return b;
}

KilnAssetKey key_of(const std::string& guid, const std::string& type) {
    KilnAssetKey k{};
    kc::guid_parse(guid, k.guid);
    k.type = kiln::boot_gd::fnv1a32(type);
    return k;
}

const char* kBalance = "82706b40-61b1-4b8f-8b23-dcec6971bda1";
const char* kLootItems = "3064d35d-7342-40ca-bdc9-aad58f83bf45";
const std::string kExe = "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2";
const std::string kExeNext = "1111111111111111111111111111111111111111111111111111111111111111";

// Canonical JSON serialization of a full decoded base for exact byte-for-byte comparison.
json value_canon(const Value& v) {
    switch (v.kind) {
        case Value::Int: return {{"i", v.i}};
        case Value::Num: return {{"d", v.d}};
        case Value::Bool: return {{"b", v.b}};
        case Value::Text: return {{"t", v.t}};
        case Value::List: {
            json a = json::array();
            for (const Value& x : v.list) a.push_back(value_canon(x));
            return {{"l", a}};
        }
        case Value::Struct: {
            json a = json::array();
            for (const Value& x : v.list) a.push_back(value_canon(x));
            return {{"k", v.keys}, {"s", a}};
        }
        default: return nullptr;
    }
}

std::string canonical_base(const BaseModel& b, const std::map<std::string, std::string>& ids,
                           const std::map<std::string, uint32_t>& nums, const std::set<std::string>& decoded,
                           const std::string& digest) {
    json regs = json::object();
    for (const auto& [reg, es] : b.registries) {
        json a = json::array();
        for (const BaseModel::Entry& e : es) {
            json f = json::object();
            for (const auto& [k, v] : e.fields) f[k] = value_canon(v);
            json row = {{"id", e.id}, {"fields", f}};
            if (!e.traits.empty()) row["traits"] = e.traits;
            if (!e.removed_in.empty()) row["removedIn"] = e.removed_in;
            if (!e.drop_groups.empty()) row["dropGroups"] = e.drop_groups;
            if (!e.covers.empty()) row["covers"] = e.covers;
            a.push_back(std::move(row));
        }
        regs[reg] = std::move(a);
    }
    json cover = json::object();
    for (const auto& [reg, m] : b.raw_cover)
        for (const auto& [k, c] : m) cover[reg][k] = {{"field", c.field}, {"converted", c.converted}};
    json doc = {{"digest", digest},
                {"registries", regs},
                {"rawCover", cover},
                {"sameAs", b.same_as},
                {"retired", b.retired},
                {"ids", ids},
                {"nums", nums},
                {"decoded", decoded}};
    return doc.dump();
}

struct TreeView final : kiln::boot_view::BaseView {
    std::map<std::string, json> values;
    std::map<std::string, std::vector<std::string>> types;
    std::set<std::string> served;
    bool released = false;
    const char* source() const override { return "live"; }
    bool ready(std::string*) override { return true; }
    std::string digest() override {
        std::string d;
        for (const std::string& s : served) d += s + values[s].dump();
        return kiln::boot_gd::hex_of(kiln::boot_gd::sha256(d));
    }
    KilnResult tree(std::string_view q, size_t cap, size_t, uint64_t, std::string* out, size_t* req, size_t*,
                    std::string* why) override {
        const std::string guid(q.substr(9, 36));
        const auto it = values.find(guid);
        if (it == values.end()) return *why = "none", KILN_ERR_NOT_FOUND;
        const std::string text = json{{"value", it->second}}.dump();
        if (text.size() + 1 > cap) return *req = text.size() + 1, KILN_ERR_BUFFER_TOO_SMALL;
        served.insert(guid);
        *out = text;
        return KILN_OK;
    }
    KilnResult bytes(const KilnAssetKey&, size_t, std::string*, std::string* why) override {
        return *why = "trees", KILN_ERR_UNAVAILABLE;
    }
    void release() override { released = true; }
    void reset() {
        released = false;
        served.clear();
    }
    void add(const std::string& type, const std::string& guid, json v) {
        types[type].push_back(guid);
        values[guid] = std::move(v);
    }
    void remove(const std::string& type, const std::string& guid) {
        auto& vec = types[type];
        vec.erase(std::remove(vec.begin(), vec.end(), guid), vec.end());
        values.erase(guid);
    }
};

TreeView make_world() {
    TreeView v;
    auto item = [&](int n, const std::string& name, int stack, double dmg_mod = 0.0, bool has_dmg = false) {
        v.add("keen::ItemInfo", g(n),
              {{"itemId", 1000 + n},
               {"objectId", g(n)},
               {"debugName", name},
               {"maxStackSize", stack},
               {"rarity", "Common"},
               {"damageSetup", {{"dmgMod", dmg_mod}, {"speedMod", 1.0}, {"isSet", has_dmg}}},
               {"itemLevelRange", {{"minLevel", 1}, {"maxLevel", 10}}}});
    };
    item(1, "Material_T1_Wood_Logs", 10);
    item(2, "Plank", 20);
    item(3, "Iron_Sword", 1, 1.5, true);
    item(4, "Stone", 50);

    json in1 = {{"itemStack", {{"item", 1001}, {"itemRef", g(1)}, {"count", 3}}},
                {"inputItemCategory", {{"category", 0}, {"categoryRef", "none"}, {"count", 0}}}};
    json in2 = {{"itemStack", {{"item", 1002}, {"itemRef", g(2)}, {"count", 2}}},
                {"inputItemCategory", {{"category", 0}, {"categoryRef", "none"}, {"count", 0}}}};
    v.add("keen::RecipeRegistryResource", g(100),
          {{"recipes",
            json::array({{{"debugName", "Craft_Planks"},
                          {"recipeGuid", g(101)},
                          {"recipeId", 5001},
                          {"input", json::array({in1})},
                          {"output", json::array({{{"item", 1002}, {"itemRef", g(2)}, {"count", 1}}})},
                          {"craftingDuration", 2.0}},
                         {{"debugName", "Craft_Sword"},
                          {"recipeGuid", g(102)},
                          {"recipeId", 5002},
                          {"input", json::array({in2})},
                          {"output", json::array({{{"item", 1003}, {"itemRef", g(3)}, {"count", 1}}})},
                          {"craftingDuration", 4.0}}})},
           {"inputCategories", json::array()}});
    v.add("keen::LootableItemsResource", kLootItems,
          {{"globalRarityDropRates", json::array({40.0, 30.0, 20.0, 8.0, 2.0})},
           {"items", json::array({{{"itemId", 1002}, {"stackSizeMin", 1}, {"stackSizeMax", 2}}})}});
    v.add("keen::ecs::DefaultInventoryResource", g(300),
          {{"rootGroup",
            {{"stacks",
              json::array({{{"item", 1002},
                            {"itemRef", g(2)},
                            {"countMin", 1},
                            {"countMax", 1},
                            {"spawnProbability", 1.0},
                            {"weight", 1.0}}})}}}});
    v.add("keen::ecs::TemplateResource", g(400),
          {{"name", "Chest_A"},
           {"components", json::array({{{"$type", "DefaultInventory"}, {"defaultInventory", g(300)}},
                                       {{"$type", "InventorySetup"}}})}});
    v.add("keen::ecs::TemplateResource", g(401),
          {{"name", "Wolf_Alpha"},
           {"components", json::array({{{"$type", "Enemy01BehaviorState"}},
                                       {{"$type", "Health"}, {"maxHealth", 120}}})}});
    v.add("keen::Perk", g(700), {{"debugName", "Perk_Tough"}});
    v.add("keen::BalancingTable", kBalance,
          {{"playerLevelCap", 50},
           {"skillPointsPerLevel", 2},
           {"genericWeaponSeed", 10.0},
           {"powerCreepWeapon", 0.15},
           {"armorSetup", {{"offset", 23.0}, {"gradient", 15.0}}},
           {"durabilityStart", 100.0}});
    return v;
}

struct ColdResult {
    BaseModel base;
    std::map<std::string, std::string> ids;
    std::map<std::string, uint32_t> nums;
    std::set<std::string> decoded;
    std::string digest;
    std::map<std::string, std::vector<KilnAssetKey>> lists;
    base_parts::CacheData cache;
    std::string canonical;
};

ColdResult run_cold(TreeView& view, const map::RegMap& rm, const Schema& schema, const model::Need& need,
                    const std::string& family, const std::string& fp) {
    view.reset();
    auto src = model::tree_source(view, [&view](const std::string& type, std::vector<KilnAssetKey>* out, std::string*) {
        for (const std::string& gu : view.types[type]) out->push_back(key_of(gu, type));
        return true;
    });
    std::map<std::string, std::vector<KilnAssetKey>> lists;
    struct RecSource final : model::Source {
        model::Source& in;
        std::map<std::string, std::vector<KilnAssetKey>>& lists;
        RecSource(model::Source& i, std::map<std::string, std::vector<KilnAssetKey>>& l) : in(i), lists(l) {}
        const char* name() const override { return in.name(); }
        bool list(const std::string& t, std::vector<KilnAssetKey>* o, std::string* w) override {
            const bool ok = in.list(t, o, w);
            if (ok) lists[t] = *o;
            return ok;
        }
        bool count(const model::Place& p, size_t* n, std::string* w) override { return in.count(p, n, w); }
        bool member(const model::Place& p, const std::string& path, json* o, std::string* w) override { return in.member(p, path, o, w); }
        bool has_member(const model::Place& p, const std::string& path, std::string* w) override { return in.has_member(p, path, w); }
        bool list_size(const model::Place& p, const std::string& path, size_t* n, std::string* w) override { return in.list_size(p, path, n, w); }
        std::string digest() override { return in.digest(); }
        std::vector<std::pair<KilnAssetKey, std::string>> keys_read() const override { return in.keys_read(); }
        bool touch(const KilnAssetKey& k, const std::string& t, std::string* w) override { return in.touch(k, t, w); }
        bool resource_hash(const KilnAssetKey& k, const std::string& t, std::array<uint8_t, 32>* o, std::string* w) override {
            return in.resource_hash(k, t, o, w);
        }
        void release() override { in.release(); }
    } rec(*src, lists);

    model::Model m(rec, rm, schema);
    ColdResult r;
    m.fill(need, &r.base);
    m.id_table(&r.ids, &r.nums);
    r.decoded = m.decoded();
    r.digest = rec.digest();
    r.lists = lists;
    check(base_parts::capture_from_model(family, fp, *src, lists, m, rm, need, r.base, r.ids, r.nums, r.decoded, &r.cache),
          "capture_from_model succeeded");
    r.canonical = canonical_base(r.base, r.ids, r.nums, r.decoded, r.digest);
    return r;
}

base_parts::LoadOutput run_warm(const base_parts::CacheData& cached, TreeView& view, const map::RegMap& rm,
                                const Schema& schema, const model::Need& need, const std::string& family,
                                const std::string& fp) {
    view.reset();
    auto src = model::tree_source(view, [&view](const std::string& type, std::vector<KilnAssetKey>* out, std::string*) {
        for (const std::string& gu : view.types[type]) out->push_back(key_of(gu, type));
        return true;
    });
    model::Model m(*src, rm, schema);
    auto list_fn = [&src](const std::string& type, std::vector<KilnAssetKey>* out, std::string* why) {
        return src->list(type, out, why);
    };
    return base_parts::try_load_or_update(cached, family, fp, rm, schema, need, *src, list_fn, m);
}

// Restrict need to the registries our synthetic world populates cleanly.
model::Need test_need() {
    model::Need n;
    for (const char* reg : {"items", "recipes", "loot", "drops", "balance", "perks", "creatures", "storage", "limits"}) {
        n.registries.insert(reg);
        n.traits.insert(reg);
    }
    const Schema sc = generated_schema();
    for (const std::string& reg : n.registries) {
        if (const RegistrySpec* rs = sc.registry(reg))
            for (const auto& [fn, _] : rs->fields)
                if (fn.find("[]") == std::string::npos) n.fields[reg].insert(fn);
    }
    return n;
}

void test_fingerprint_and_binary_guards(const std::string& regmap_dir) {
    // 1. Build fingerprint sanity (64 lowercase hex digits, not all zero).
    const std::string fp = base_parts::build_fingerprint();
    check(fp.size() == 64 && fp != std::string(64, '0'), "build_fingerprint is 64 non-zero hex chars: " + fp);
    for (char c : fp) check((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'), "build_fingerprint hex char");

    map::RegMap rm;
    std::vector<std::string> errs;
    check(map::load_dir(regmap_dir, "server", kExe, &rm, &errs), "load regmap");
    const Schema sc = generated_schema();
    const model::Need need = test_need();

    int64_t hook_altars = 10;
    model::set_hook_values([&hook_altars](const std::string& name, json* out, std::string* w) {
        if (name == "altarCap") return *out = hook_altars, true;
        if (name == "giftRange") return *out = 100.0, true;
        return *w = "unknown", false;
    });

    TreeView w = make_world();
    const std::string fam = std::string(64, 'a');
    ColdResult cold = run_cold(w, rm, sc, need, fam, fp);

    // 2. Round-trip KBC1 binary serialization.
    std::string bin;
    check(base_parts::serialize(cold.cache, &bin), "KBC1 serialize succeeded");
    check(bin.size() > 56 && bin.compare(0, 8, "KILNBC01") == 0, "KBC1 magic present");

    base_parts::CacheData parsed;
    std::string why;
    check(base_parts::deserialize(bin, &parsed, &why), "KBC1 deserialize succeeded: " + why);

    // 3. Exact hit (nothing changed): 0 decoded, byte-for-byte identical.
    auto hit = run_warm(parsed, w, rm, sc, need, fam, fp);
    check(hit.status == base_parts::LoadStatus::Hit, "unchanged world is a 100% cache hit");
    check(hit.resources_decoded == 0 && hit.resources_kept == hit.resources_total && hit.resources_total > 0,
          "unchanged hit decoded 0 resources");
    check(canonical_base(hit.base, hit.ids, hit.nums, hit.decoded, hit.digest) == cold.canonical,
          "unchanged cache hit is byte-for-byte identical to cold decode");

    // 4. Hooks registry (`limits`) changed while all game resources unchanged -> live refresh, never stale!
    hook_altars = 24;
    auto hit_hooks = run_warm(parsed, w, rm, sc, need, fam, fp);
    check(hit_hooks.status == base_parts::LoadStatus::Hit, "hooks change still hits resource cache");
    const ColdResult cold_hooks = run_cold(w, rm, sc, need, fam, fp);
    check(canonical_base(hit_hooks.base, hit_hooks.ids, hit_hooks.nums, hit_hooks.decoded, hit_hooks.digest) ==
              cold_hooks.canonical,
          "hooks value refreshed live on cache hit (24, never stale 10)");
    hook_altars = 10;

    // 5. Corrupted / damaged cache files: empty, cut-off, trailing byte, bit-flipped header, bit-flipped payload, crafted OOM.
    base_parts::CacheData bad;
    check(!base_parts::deserialize("", &bad, &why), "empty cache rejected");
    for (size_t cut : {size_t{1}, size_t{7}, size_t{55}, size_t{56}, bin.size() / 2, bin.size() - 1}) {
        check(!base_parts::deserialize(std::string_view(bin).substr(0, cut), &bad, &why),
              "truncated cache rejected at " + std::to_string(cut));
    }
    check(!base_parts::deserialize(bin + '\0', &bad, &why), "trailing byte rejected");

    // Flip 1 bit in magic, version, flags, payload_size, sha256, and across multiple payload positions.
    for (size_t pos : {size_t{0}, size_t{8}, size_t{12}, size_t{16}, size_t{24}, size_t{56},
                       56 + (bin.size() - 56) / 4, 56 + (bin.size() - 56) / 2, bin.size() - 1}) {
        std::string flipped = bin;
        flipped[pos] ^= 0x01;
        check(!base_parts::deserialize(flipped, &bad, &why),
              "single bit flip rejected at offset " + std::to_string(pos));
    }

    // Crafted malicious payload with valid recomputed SHA-256 (huge string count -> must reject without OOM).
    auto make_crafted = [](const std::string& payload) {
        std::string out;
        out.append("KILNBC01", 8);
        uint32_t ver = 1, fl = 0;
        uint64_t sz = payload.size();
        out.append(reinterpret_cast<const char*>(&ver), 4);
        out.append(reinterpret_cast<const char*>(&fl), 4);
        out.append(reinterpret_cast<const char*>(&sz), 8);
        const auto sha = kiln::boot_gd::sha256(payload);
        out.append(reinterpret_cast<const char*>(sha.data()), 32);
        out.append(payload);
        return out;
    };
    {
        // varint(1000000) strings in a 4-byte payload -> must fail remaining-bytes check.
        const std::string huge_count = std::string("\x80\x84\x3d\x00", 4);
        check(!base_parts::deserialize(make_crafted(huge_count), &bad, &why), "crafted huge string count rejected");
        // Valid 0 strings + invalid family str_ref index 0 -> must fail bounds check.
        const std::string bad_ref = std::string("\x00\x00", 2);
        check(!base_parts::deserialize(make_crafted(bad_ref), &bad, &why), "crafted out-of-range string ref rejected");
        // Trailing garbage inside payload with valid SHA-256.
        std::string with_trail = bin.substr(56) + '\x42';
        check(!base_parts::deserialize(make_crafted(with_trail), &bad, &why), "crafted trailing payload byte rejected");
    }

    // 6. Fingerprint & family mismatch guard (two fingerprints, same resources).
    const std::string other_fp = std::string(64, '9');
    auto wrong_fp = run_warm(parsed, w, rm, sc, need, fam, other_fp);
    check(wrong_fp.status == base_parts::LoadStatus::Miss, "mismatched fingerprint rejected even with matching family");
    auto wrong_fam = run_warm(parsed, w, rm, sc, need, std::string(64, 'b'), fp);
    check(wrong_fam.status == base_parts::LoadStatus::Miss, "mismatched family rejected");
}

void test_b2_incremental_parity(const std::string& regmap_dir) {
    map::RegMap rm;
    std::vector<std::string> errs;
    check(map::load_dir(regmap_dir, "server", kExe, &rm, &errs), "load regmap");
    const Schema sc = generated_schema();
    const model::Need need = test_need();
    const std::string fp = base_parts::build_fingerprint();
    const std::string fam = std::string(64, 'c');

    model::set_hook_values([](const std::string& name, json* out, std::string* w) {
        if (name == "altarCap") return *out = 10, true;
        if (name == "giftRange") return *out = 100.0, true;
        return *w = "unknown", false;
    });

    TreeView w = make_world();
    ColdResult c0 = run_cold(w, rm, sc, need, fam, fp);
    std::string bin0;
    check(base_parts::serialize(c0.cache, &bin0), "serialize baseline");
    base_parts::CacheData cur_cache;
    check(base_parts::deserialize(bin0, &cur_cache), "deserialize baseline");

    auto assert_inc_equals_cold = [&](const std::string& label, TreeView& world, bool expect_partial_decode,
                                      size_t max_decoded = SIZE_MAX) {
        const ColdResult want = run_cold(world, rm, sc, need, fam, fp);
        const auto got = run_warm(cur_cache, world, rm, sc, need, fam, fp);
        check(got.status == base_parts::LoadStatus::Incremental, label + ": expected Incremental status");
        check(got.updated_cache.has_value(), label + ": updated_cache produced");
        if (expect_partial_decode) {
            check(got.resources_kept > 0 && got.resources_decoded > 0 && got.resources_decoded <= max_decoded,
                  label + ": expected partial decode (kept=" + std::to_string(got.resources_kept) +
                      ", decoded=" + std::to_string(got.resources_decoded) + ")");
        }
        const std::string got_canon = canonical_base(got.base, got.ids, got.nums, got.decoded, got.digest);
        check(got_canon == want.canonical, label + ": incremental base differs from cold full decode");

        // Round-trip updated cache and verify the very next unchanged start is a 100% Hit!
        std::string bin_next;
        check(base_parts::serialize(*got.updated_cache, &bin_next), label + ": serialize updated cache");
        check(base_parts::deserialize(bin_next, &cur_cache), label + ": deserialize updated cache");
        const auto next_hit = run_warm(cur_cache, world, rm, sc, need, fam, fp);
        check(next_hit.status == base_parts::LoadStatus::Hit && next_hit.resources_decoded == 0,
              label + ": next unchanged start must be 100% Hit");
        check(canonical_base(next_hit.base, next_hit.ids, next_hit.nums, next_hit.decoded, next_hit.digest) ==
                  want.canonical,
              label + ": next hit must stay byte-for-byte identical");
    };

    // Case A: Single item value changed (Plank maxStackSize 20 -> 99; name/id unchanged -> ONLY 1 resource decoded!).
    w.values[g(2)]["maxStackSize"] = 99;
    assert_inc_equals_cold("changed item value", w, true, 1);

    // Case B: Single item renamed (Plank -> Timber_Board -> ID changes, recipes/loot/drops referencing it MUST update!).
    w.values[g(2)]["debugName"] = "Timber_Board";
    assert_inc_equals_cold("renamed item propagates to refs", w, true);

    // Case C: Added item with a slug colliding with an existing item ("Stone" -> second gets ~<guid8>).
    w.add("keen::ItemInfo", g(5),
          {{"itemId", 1005},
           {"objectId", g(5)},
           {"debugName", "Stone"},
           {"maxStackSize", 75},
           {"rarity", "Uncommon"},
           {"damageSetup", {{"dmgMod", 0.0}, {"speedMod", 1.0}, {"isSet", false}}},
           {"itemLevelRange", {{"minLevel", 1}, {"maxLevel", 5}}}});
    assert_inc_equals_cold("added item with slug collision", w, true);

    // Case D: Removed resource (remove first "Stone" g(4) so g(5) reclaims game:stone, AND remove g(1) so Craft_Planks
    // input ref becomes null!).
    w.remove("keen::ItemInfo", g(4));
    w.remove("keen::ItemInfo", g(1));
    assert_inc_equals_cold("removed resources update collision + dangling refs", w, true);

    // Case E: Non-gear balance change (playerLevelCap 50 -> 60): items stay cached (only balance decoded!).
    w.values[kBalance]["playerLevelCap"] = 60;
    assert_inc_equals_cold("non-gear balance change keeps items cached", w, true, 1);

    // Case F: Balance gear constant change (genericWeaponSeed 10.0 -> 20.0): items formula fields MUST re-decode!
    w.values[kBalance]["genericWeaponSeed"] = 20.0;
    assert_inc_equals_cold("balance gear constant change invalidates formula items", w, true);

    // Case G: Template changed (Chest_A renamed -> drops nameFrom changes; Wolf_Alpha gains/loses creature component).
    w.values[g(400)]["name"] = "Golden_Chest";
    assert_inc_equals_cold("template rename propagates to drops nameFrom", w, true);

    w.values[g(401)]["components"] = json::array({{{"$type", "Health"}, {"maxHealth", 120}}});
    assert_inc_equals_cold("template loses creature component", w, false);

    w.add("keen::ecs::TemplateResource", g(402),
          {{"name", "Bear_Boss"},
           {"components", json::array({{{"$type", "Enemy01BehaviorState"}},
                                       {{"$type", "Health"}, {"maxHealth", 500}}})}});
    assert_inc_equals_cold("added creature template", w, true);

    // Case H: Previously-absent Array registry (`knowledge`) appears -> MUST Miss (never skip newly-present registry!),
    // then modifying `knowledge` propagates to `balance.skillPoints.*` via `knowledgeRewards` while keeping items cached!
    w.add("keen::GameKnowledgeResource", g(800),
          {{"skillPoints",
            json::array({{{"knowledgeId", {{"id", {{"value", 9001}}}}}, {"amount", 1}},
                         {{"knowledgeId", {{"id", {{"value", 9002}}}}}, {"amount", 3}}})}});
    w.add("keen::GameKnowledgeQueryResourceDb", g(801),
          {{"queries",
            json::array({{{"actions",
                           json::array({{{"type", "Knowledge"},
                                         {"name", "plant_1"},
                                         {"query", {{"knowledgeOrQueryId", {{"value", 9001}}}}}},
                                        {{"type", "Knowledge"},
                                         {"name", "well_01"},
                                         {"query", {{"knowledgeOrQueryId", {{"value", 9002}}}}}}})}}})}});
    {
        const auto newly_present = run_warm(cur_cache, w, rm, sc, need, fam, fp);
        check(newly_present.status == base_parts::LoadStatus::Miss,
              "newly appearing knowledge resource must trigger full decode Miss");
        const ColdResult ck = run_cold(w, rm, sc, need, fam, fp);
        std::string bink;
        check(base_parts::serialize(ck.cache, &bink), "serialize cache with knowledge");
        check(base_parts::deserialize(bink, &cur_cache), "deserialize cache with knowledge");
    }
    w.values[g(800)]["skillPoints"][1]["amount"] = 5;
    assert_inc_equals_cold("knowledge change propagates to balance knowledgeRewards", w, true, 2);
}

void test_stage_kiln_update_and_two_fingerprints(const std::string& regmap_dir) {
    struct MemFiles {
        std::map<std::string, std::string> data;
        std::string report;
        std::vector<std::string> log;
    };
    auto make_env = [&](TreeView* view, MemFiles* files, const std::string& kiln_ver, const std::string& exe_sha) {
        stage::Env e;
        e.side = "server";
        e.exe_sha256 = exe_sha;
        e.kiln_version = kiln_ver;
        e.pid = 42;
        e.now = [] { return std::string("2026-12-23T00:00:00Z"); };
        e.source = [view](std::string*) {
            view->reset();
            return model::tree_source(*view, [view](const std::string& type, std::vector<KilnAssetKey>* out, std::string*) {
                for (const std::string& gu : view->types[type]) out->push_back(key_of(gu, type));
                return true;
            });
        };
        e.regmap = [regmap_dir, exe_sha](map::RegMap* out, std::vector<std::string>* errs) {
            return map::load_dir(regmap_dir, "server", exe_sha, out, errs);
        };
        e.data = [](const Schema& sc) {
            std::vector<stage::Env::DataFile> out;
            Batch b;
            std::vector<Refusal> rf;
            std::string err;
            parse_batch(
                std::string(R"({"ir":1,"mod":"testmod","stage":"alter","edits":[{"registry":"items","select":{"id":"game:plank"},"field":"maxStack","op":50}]})"),
                sc, &b, &rf, &err);
            out.push_back({"testmod", "1.0.0", "content/a.json", {b}, rf, "", "both"});
            return out;
        };
        e.folders = [] { return std::vector<std::pair<std::string, std::string>>{{"testmod", "1.0.0"}}; };
        e.write_report = [files](const std::string& t) { return files->report = t, true; };
        e.write_data = [files](const std::string& rel, const std::string& t) { return files->data[rel] = t, true; };
        e.read_data = [files](const std::string& rel) -> std::optional<std::string> {
            const auto it = files->data.find(rel);
            return it == files->data.end() ? std::nullopt : std::optional<std::string>(it->second);
        };
        e.log = [files](int lvl, const std::string& line) { files->log.push_back(std::to_string(lvl) + " " + line); };
        return e;
    };

    auto has_log = [](const MemFiles& f, const std::string& sub) {
        for (const std::string& l : f.log)
            if (l.find(sub) != std::string::npos) return true;
        return false;
    };

    TreeView w = make_world();
    MemFiles shared;

    // Warm up id table + cache on Kiln 0.2.0-dev.33.30.
    {
        stage::Runner r(make_env(&w, &shared, "0.2.0-dev.33.30", kExe));
        r.run({});
        r.finish({});
    }
    const std::string report_3330 = shared.report;
    check(!has_log(shared, "the cache holds the base of this start"), "cold start decoded base");
    check(has_log(shared, "was decoded in full") && has_log(shared, "first start on this game build"),
          "first cold start logged plain full-decode reason");

    // 1. Kiln update with SAME decoder (0.2.0-dev.33.30 -> 0.2.0-dev.33.31): MUST hit base cache!
    {
        MemFiles f2;
        f2.data = shared.data;
        stage::Runner r(make_env(&w, &f2, "0.2.0-dev.33.31", kExe));
        r.run({});
        r.finish({});
        check(has_log(f2, "the cache holds the base of this start (0 of "), "Kiln update with same decoder hits base cache");
        json j1 = json::parse(report_3330), j2 = json::parse(f2.report);
        check(j2.value("kiln", std::string()) == "0.2.0-dev.33.31", "report carries new Kiln version");
        j1.erase("kiln"); j2.erase("kiln");
        j1.erase("plan"); j2.erase("plan");
        check(j1 == j2, "Kiln update cache hit gives identical composed report");
    }

    // 2. Two fingerprints, same resources (33.x <-> 1.0 in BOTH directions): MUST miss across fingerprints!
    const std::string fp_33 = std::string(64, '3');
    const std::string fp_10 = std::string(64, '1');
    MemFiles switch_files;
    {
        base_parts::ScopedFingerprint g33(fp_33);
        stage::Runner r1(make_env(&w, &switch_files, "0.2.0-dev.33.30", kExe));
        r1.run({});
        r1.finish({});
        // Second 33.x start hits 33.x cache.
        MemFiles f_hit;
        f_hit.data = switch_files.data;
        stage::Runner r2(make_env(&w, &f_hit, "0.2.0-dev.33.30", kExe));
        r2.run({});
        r2.finish({});
        check(has_log(f_hit, "the cache holds the base of this start (0 of "), "33.x hits its own cache");
    }
    {
        // Switch 33.x -> 1.0 (same resources, even same kiln_version): MUST MISS!
        base_parts::ScopedFingerprint g10(fp_10);
        MemFiles f_10;
        f_10.data = switch_files.data;
        stage::Runner r3(make_env(&w, &f_10, "0.2.0-dev.33.30", kExe));
        r3.run({});
        r3.finish({});
        check(!has_log(f_10, "the cache holds the base of this start") && has_log(f_10, "was decoded in full"),
              "33.x -> 1.0 fingerprint switch MUST be a full cache miss");
        switch_files.data = f_10.data;
    }
    {
        // Switch 1.0 -> 33.x: 33.x's own cache still hits cleanly and never reads 1.0's cache!
        base_parts::ScopedFingerprint g33(fp_33);
        MemFiles f_back;
        f_back.data = switch_files.data;
        // Remove 33.x cache file to prove 1.0's cache file is NEVER picked up by 33.x.
        std::string fam10_path;
        {
            base_parts::ScopedFingerprint g10_tmp(fp_10);
            map::RegMap rm;
            std::vector<std::string> errs;
            map::load_dir(regmap_dir, "server", kExe, &rm, &errs);
            stage::Env e = make_env(&w, &f_back, "0.2.0-dev.33.30", kExe);
            model::Need n;
            n.fields["items"].insert("maxStack");
            n.registries.insert("items");
            fam10_path = stage::cache_path(stage::cache_family(e, rm, n));
        }
        for (auto it = f_back.data.begin(); it != f_back.data.end();)
            it = (it->first.rfind("cache/", 0) == 0 && it->first != fam10_path) ? f_back.data.erase(it) : std::next(it);
        stage::Runner r4(make_env(&w, &f_back, "0.2.0-dev.33.30", kExe));
        r4.run({});
        r4.finish({});
        check(!has_log(f_back, "the cache holds the base of this start") && has_log(f_back, "was decoded in full"),
              "1.0 -> 33.x never consumes 1.0's cache file");
    }

    // 3. Game update (exe_sha256 changes): MUST miss!
    {
        MemFiles f_upd;
        f_upd.data = shared.data;
        stage::Runner r(make_env(&w, &f_upd, "0.2.0-dev.33.30", kExeNext));
        r.run({});
        r.finish({});
        check(!has_log(f_upd, "the cache holds the base of this start") && has_log(f_upd, "was decoded in full"),
              "game update (new exe_sha256) MUST miss base cache");
    }

    // 4. Corrupted KBC1 cache file in stage::Runner -> silent fallback to full decode, exact result!
    {
        MemFiles f_corrupt;
        f_corrupt.data = shared.data;
        bool corrupted_any = false;
        for (auto& [k, v] : f_corrupt.data) {
            if (k.rfind("cache/", 0) == 0 && v.size() > 60) {
                v[60] ^= 0x01;  // flip 1 bit inside payload
                corrupted_any = true;
            }
        }
        check(corrupted_any, "found cache file to corrupt");
        stage::Runner r(make_env(&w, &f_corrupt, "0.2.0-dev.33.30", kExe));
        r.run({});
        r.finish({});
        check(!has_log(f_corrupt, "the cache holds the base of this start") && has_log(f_corrupt, "cache file unreadable"),
              "corrupted cache rejected by Runner with plain log reason");
        check(f_corrupt.report == report_3330, "corrupted cache falls back to full decode with identical report");
    }
}

void test_disk_failures_and_two_processes(const std::string& regmap_dir) {
    map::RegMap rm;
    std::vector<std::string> errs;
    check(map::load_dir(regmap_dir, "server", kExe, &rm, &errs), "load regmap");
    const Schema sc = generated_schema();
    const model::Need need = test_need();
    const std::string fp = base_parts::build_fingerprint();
    const std::string fam = std::string(64, 'd');

    TreeView w = make_world();
    ColdResult cold = run_cold(w, rm, sc, need, fam, fp);
    std::string bin_a;
    check(base_parts::serialize(cold.cache, &bin_a), "serialize bin_a");

    w.values[g(2)]["maxStackSize"] = 77;
    ColdResult cold_b = run_cold(w, rm, sc, need, fam, fp);
    std::string bin_b;
    check(base_parts::serialize(cold_b.cache, &bin_b), "serialize bin_b");
    check(bin_a != bin_b, "bin_a and bin_b differ");

    const fs::path root = fs::temp_directory_path() / ("kiln-base-cache-test-" + std::to_string(::getpid()));
    std::error_code ec;
    fs::remove_all(root, ec);
    fs::create_directories(root, ec);
    struct Rm {
        fs::path p;
        ~Rm() {
            std::error_code e;
            // Restore write permissions before cleanup in case a test left a read-only dir.
            for (auto it = fs::recursive_directory_iterator(p, e); !e && it != fs::recursive_directory_iterator(); it.increment(e))
                ::chmod(it->path().c_str(), 0755);
            ::chmod(p.c_str(), 0755);
            fs::remove_all(p, e);
        }
    } guard{root};

    // 1. Atomic write + read_file_shared.
    const fs::path cache_file = root / "cache" / "sample.kbc";
    std::string why;
    check(base_parts::write_file_atomic(cache_file, bin_a, &why), "atomic write succeeded: " + why);
    std::string read_back;
    check(base_parts::read_file_shared(cache_file, &read_back, size_t{64} << 20, &why) && read_back == bin_a,
          "read_file_shared matches written bytes");

    // 2. Kill while writing: orphan truncated .tmp.<pid>.0 beside intact cache file -> intact cache untouched & readable!
    {
        const fs::path orphan = root / "cache" / "sample.kbc.tmp.99999.0";
        std::ofstream f(orphan, std::ios::binary | std::ios::trunc);
        f.write(bin_b.data(), static_cast<std::streamsize>(std::min<size_t>(bin_b.size(), 40)));
        f.close();
        check(fs::exists(orphan), "orphan temp file simulated");
        std::string got;
        check(base_parts::read_file_shared(cache_file, &got) && got == bin_a,
              "killed writer's orphan .tmp does not disturb live cache file");
        base_parts::CacheData d;
        check(base_parts::deserialize(got, &d), "live cache still deserializes cleanly");
        fs::remove(orphan, ec);
    }

    // 3. Read-only folder: write_file_atomic fails cleanly (false), no temp files left, existing file untouched!
    if (::geteuid() != 0) {
        const fs::path ro_dir = root / "ro_cache";
        fs::create_directories(ro_dir, ec);
        const fs::path ro_file = ro_dir / "keep.kbc";
        check(base_parts::write_file_atomic(ro_file, bin_a, &why), "seed file before chmod 0555");
        check(::chmod(ro_dir.c_str(), 0555) == 0, "chmod 0555 read-only folder");
        const bool ok_ro = base_parts::write_file_atomic(ro_file, bin_b, &why);
        ::chmod(ro_dir.c_str(), 0755);
        check(!ok_ro, "write into read-only folder returns false");
        std::string still;
        check(base_parts::read_file_shared(ro_file, &still) && still == bin_a,
              "read-only failure left existing cache intact");
        size_t temps = 0;
        for (const auto& e : fs::directory_iterator(ro_dir))
            if (e.path().filename().string().find(".tmp.") != std::string::npos) ++temps;
        check(temps == 0, "no temp files left in read-only folder");
    }

    // 4. Full disk (simulated via RLIMIT_FSIZE in a forked child process -> write() returns EFBIG, same as ENOSPC):
    // write_file_atomic must return false, remove its temp file, and leave the pre-existing valid cache file 100% intact!
    {
        const fs::path full_dir = root / "full_disk";
        fs::create_directories(full_dir, ec);
        const fs::path target = full_dir / "target.kbc";
        // Pad bin_b conceptually by verifying bin_b.size() > 1024; write bin_a first while limit is normal.
        check(bin_a.size() > 512 && bin_b.size() > 512, "cache blobs large enough for RLIMIT_FSIZE");
        check(base_parts::write_file_atomic(target, bin_a, &why), "seed target.kbc before full-disk test");
        const pid_t pid = ::fork();
        check(pid >= 0, "fork full-disk child");
        if (pid == 0) {
            std::signal(SIGXFSZ, SIG_IGN);
            struct rlimit rl{};
            rl.rlim_cur = 256;  // smaller than bin_b -> write() fails with EFBIG
            rl.rlim_max = 256;
            if (::setrlimit(RLIMIT_FSIZE, &rl) != 0) _exit(2);
            std::string err;
            const bool wrote = base_parts::write_file_atomic(target, bin_b, &err);
            _exit(wrote ? 3 : 0);
        }
        int status = 0;
        check(::waitpid(pid, &status, 0) == pid && WIFEXITED(status) && WEXITSTATUS(status) == 0,
              "full-disk child rejected short write cleanly (status=" + std::to_string(status) + ")");
        // Verify pre-existing target.kbc is 100% intact and zero .tmp.* files remain!
        std::string still;
        check(base_parts::read_file_shared(target, &still) && still == bin_a,
              "full-disk write failure left pre-existing cache file intact");
        size_t temps = 0;
        for (const auto& e : fs::directory_iterator(full_dir))
            if (e.path().filename().string().find(".tmp.") != std::string::npos) ++temps;
        check(temps == 0, "full-disk failure cleaned up its temp file");
    }

    // 5. Two game processes at once (server + client hammering the same cache file concurrently):
    // every read MUST deserialize cleanly to either bin_a or bin_b (never torn, never corrupt), zero orphan temps!
    {
        const fs::path shared_dir = root / "two_procs";
        fs::create_directories(shared_dir, ec);
        const fs::path target = shared_dir / "shared.kbc";
        check(base_parts::write_file_atomic(target, bin_a, &why), "seed shared.kbc");

        const pid_t child = ::fork();
        check(child >= 0, "fork second game process");
        if (child == 0) {
            for (int i = 0; i < 60; ++i) {
                std::string werr;
                if (!base_parts::write_file_atomic(target, (i % 2 == 0) ? bin_b : bin_a, &werr)) _exit(10);
                std::string buf;
                if (base_parts::read_file_shared(target, &buf)) {
                    base_parts::CacheData d;
                    if (!base_parts::deserialize(buf, &d) || (buf != bin_a && buf != bin_b)) _exit(11);
                }
            }
            _exit(0);
        }
        for (int i = 0; i < 60; ++i) {
            std::string werr;
            check(base_parts::write_file_atomic(target, (i % 2 == 0) ? bin_a : bin_b, &werr),
                  "parent atomic write succeeded: " + werr);
            std::string buf;
            if (base_parts::read_file_shared(target, &buf)) {
                base_parts::CacheData d;
                check(base_parts::deserialize(buf, &d) && (buf == bin_a || buf == bin_b),
                      "parent read valid uncorrupted snapshot");
            }
        }
        int status = 0;
        check(::waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 0,
              "second process completed cleanly with zero torn/corrupt reads");
        size_t temps = 0;
        for (const auto& e : fs::directory_iterator(shared_dir))
            if (e.path().filename().string().find(".tmp.") != std::string::npos) ++temps;
        check(temps == 0, "zero leftover .tmp files after concurrent two-process run");
    }
}

void test_stage_early_reader_integration(const std::string& regmap_dir) {
    const fs::path root = fs::temp_directory_path() / ("kiln-stage-early-test-" + std::to_string(::getpid()));
    std::error_code ec;
    fs::remove_all(root, ec);
    fs::create_directories(root, ec);
    struct Cleanup {
        fs::path p;
        ~Cleanup() {
            base_early::global_early_reader().cancel_and_wait(std::chrono::milliseconds(500));
            std::error_code e;
            fs::remove_all(p, e);
        }
    } guard{root};

    TreeView w = make_world();
    auto make_disk_env = [&](std::vector<std::string>* log, std::string* report, int* cache_reads) {
        stage::Env e;
        e.side = "server";
        e.exe_sha256 = kExe;
        e.kiln_version = "0.2.0-dev.33.30";
        e.pid = 42;
        e.now = [] { return std::string("2026-12-23T00:00:00Z"); };
        e.source = [&w](std::string*) {
            return model::tree_source(w, [&w](const std::string& type, std::vector<KilnAssetKey>* out, std::string*) {
                for (const auto& gu : w.types[type]) out->push_back(key_of(gu, type));
                return true;
            });
        };
        e.regmap = [regmap_dir](map::RegMap* out, std::vector<std::string>* errs) {
            return map::load_dir(regmap_dir, "server", kExe, out, errs);
        };
        e.folders = [] { return std::vector<std::pair<std::string, std::string>>{{"m1", "1.0.0"}}; };
        e.data = [](const Schema& sc) {
            return stage::read_sections("m1", "1.0.0",
                {{"content/a.json", R"({"registry":{"alter":[{"registry":"items","select":{"id":"game:plank"},"field":"maxStack","op":{"add":5}}]}})"}}, sc);
        };
        e.write_report = [report](const std::string& t) { return *report = t, true; };
        e.write_data = [root](const std::string& rel, const std::string& t) {
            return base_parts::write_file_atomic(root / rel, t);
        };
        e.read_data = [root, cache_reads](const std::string& rel) -> std::optional<std::string> {
            if (rel.rfind("cache/", 0) == 0 && cache_reads) ++(*cache_reads);
            std::string buf;
            if (!base_parts::read_file_shared(root / rel, &buf)) return std::nullopt;
            return buf;
        };
        e.log = [log](int, const std::string& l) { log->push_back(l); };
        return e;
    };
    auto has_log = [](const std::vector<std::string>& log, const std::string& sub) {
        for (const std::string& l : log)
            if (l.find(sub) != std::string::npos) return true;
        return false;
    };

    // 1. Cold start: early reader starts on empty dir (no cache yet); stage decodes, writes KBC1 + cache-last.txt.
    std::vector<std::string> log1;
    std::string rep1;
    int reads1 = 0;
    base_early::global_early_reader().start(root);
    while (base_early::global_early_reader().active()) std::this_thread::sleep_for(std::chrono::milliseconds(2));
    {
        stage::Runner r(make_disk_env(&log1, &rep1, &reads1));
        r.run({});
        r.finish({});
    }
    check(fs::is_regular_file(root / "cache-last.txt"), "cold Runner::run wrote cache-last.txt via note_written()");

    // 2. Warm start: early reader prefetches on background thread; stage takes prefetched CacheData with 0 cache reads!
    std::vector<std::string> log2;
    std::string rep2;
    int reads2 = 0;
    base_early::global_early_reader().start(root);
    while (base_early::global_early_reader().active()) std::this_thread::sleep_for(std::chrono::milliseconds(2));
    {
        stage::Runner r(make_disk_env(&log2, &rep2, &reads2));
        r.run({});
        r.finish({});
    }
    check(reads2 == 0, "stage consumed prefetched cache without calling env.read_data on cache/* (reads=" + std::to_string(reads2) + ")");
    check(has_log(log2, "the cache holds the base of this start (0 of ") && has_log(log2, "read ahead"),
          "stage logged prefetched early cache hit");
    {
        json j1 = json::parse(rep1), j2 = json::parse(rep2);
        j1.erase("plan");
        j2.erase("plan");
        check(j1 == j2, "early prefetched stage report matches cold report");
    }

    // 3. Replaced cache file before stage arrives -> early reader rejects Replaced, stage falls back to env.read_data!
    std::vector<std::string> log3;
    std::string rep3;
    int reads3 = 0;
    base_early::global_early_reader().start(root);
    while (base_early::global_early_reader().active()) std::this_thread::sleep_for(std::chrono::milliseconds(2));
    std::string fam_txt;
    check(base_parts::read_file_shared(root / "cache-last.txt", &fam_txt), "read cache-last.txt");
    const fs::path kbc_path = root / "cache" / (fam_txt.substr(0, 32) + ".kbc");
    std::string orig_kbc;
    check(base_parts::read_file_shared(kbc_path, &orig_kbc), "read kbc");
    // Atomically rewrite the exact same bytes (new inode/mtime!) to trigger Replaced.
    check(base_parts::write_file_atomic(kbc_path, orig_kbc), "rewrite kbc atomically");
    {
        stage::Runner r(make_disk_env(&log3, &rep3, &reads3));
        r.run({});
        r.finish({});
    }
    check(reads3 == 1, "replaced file forced stage fallback to env.read_data (reads=" + std::to_string(reads3) + ")");
    check(has_log(log3, "the cache holds the base of this start (0 of ") && has_log(log3, "from disk"),
          "stage fell back cleanly to synchronous disk cache hit");
    {
        json j1 = json::parse(rep1), j3 = json::parse(rep3);
        j1.erase("plan");
        j3.erase("plan");
        check(j1 == j3, "fallback stage report matches cold report");
    }
}

void test_review_hardening_and_1_0_guarantees(const std::string& regmap_dir) {
    map::RegMap rm;
    std::vector<std::string> errs;
    check(map::load_dir(regmap_dir, "server", kExe, &rm, &errs), "load regmap for review tests");
    const Schema sc = generated_schema();

    // 1. Model::seed_entries preserves EntryKind::Arrays num==0 in by_num.
    {
        TreeView v;
        v.add("keen::ItemInfo", g(1), {{"itemId", 1001}, {"objectId", g(1)}, {"debugName", "Alpha"}, {"x", 100}});
        Schema sc2 = sc;
        FieldSpec rfs;
        rfs.name = "testRef";
        rfs.type = FieldType::Id;
        rfs.ref = "randomLoot";
        sc2.registries["items"].fields["testRef"] = rfs;
        map::RegMap rm2 = rm;
        map::Row row;
        row.conv = "ref";
        row.num_range = true;
        row.num_lo = 100;
        row.num_hi = 200;
        row.paths = {"x"};
        rm2.registries["items"].rows["testRef"] = row;
        auto src = model::tree_source(v, [&v](const std::string& t, std::vector<KilnAssetKey>* out, std::string*) {
            for (const auto& gu : v.types[t]) out->push_back(key_of(gu, t));
            return true;
        });
        model::Model m(*src, rm2, sc2);
        model::Entry e;
        e.id = "game:zero_chest";
        e.num = 0;
        e.place = model::Place{KilnAssetKey{}, "keen::WorldResource", "containers", 0};
        m.seed_entries("randomLoot", {e}, false);
        std::string why;
        auto val = m.value("items", 0, "testRef", &why);
        check(val && val->kind == Value::Text && val->t == "game:zero_chest",
              "seed_entries keeps EntryKind::Arrays num==0 resolvable by ref");
    }

    // 2. capture_from_model refuses !need.raw.empty().
    {
        TreeView v = make_world();
        auto src = model::tree_source(v, [&v](const std::string& t, std::vector<KilnAssetKey>* out, std::string*) {
            for (const auto& gu : v.types[t]) out->push_back(key_of(gu, t));
            return true;
        });
        model::Model m(*src, rm, sc);
        model::Need need;
        need.registries.insert("items");
        need.fields["items"].insert("maxStack");
        need.raw["items"].insert("maxStackSize");
        BaseModel base;
        m.fill(need, &base);
        std::map<std::string, std::string> ids;
        std::map<std::string, uint32_t> nums;
        m.id_table(&ids, &nums);
        base_parts::CacheData cd;
        check(!base_parts::capture_from_model(std::string(64, 'a'), base_parts::active_fingerprint(), *src,
                                              {{"keen::ItemInfo", {key_of(g(1), "keen::ItemInfo")}}}, m, rm, need,
                                              base, ids, nums, m.decoded(), &cd),
              "capture_from_model refuses !need.raw.empty()");
    }

    // 3. Adversarial binary payloads with VALID recomputed SHA-256:
    //    truncation at EVERY section cut, duplicate keys, invalid elem < -1, 4 GiB sparse file rejected without OOM!
    {
        TreeView w = make_world();
        ColdResult cold = run_cold(w, rm, sc, test_need(), std::string(64, 'a'), base_parts::build_fingerprint());
        std::string good_bin;
        check(base_parts::serialize(cold.cache, &good_bin), "serialize for crafted truncation sweep");
        const std::string payload = good_bin.substr(56);

        auto pack = [](const std::string& pl) {
            std::string out;
            out.append("KILNBC01", 8);
            uint32_t ver = 1, fl = 0;
            uint64_t sz = pl.size();
            out.append(reinterpret_cast<const char*>(&ver), 4);
            out.append(reinterpret_cast<const char*>(&fl), 4);
            out.append(reinterpret_cast<const char*>(&sz), 8);
            const auto sha = kiln::boot_gd::sha256(pl);
            out.append(reinterpret_cast<const char*>(sha.data()), 32);
            out.append(pl);
            return out;
        };

        // Sweep 20 interior truncation points WITH valid recomputed SHA-256 across every section of the payload.
        base_parts::CacheData out;
        std::string why;
        for (int step = 0; step < 20; ++step) {
            const size_t cut = (payload.size() * static_cast<size_t>(step)) / 20;
            check(!base_parts::deserialize(pack(payload.substr(0, cut)), &out, &why),
                  "re-signed truncated payload rejected at step " + std::to_string(step));
        }

        // Crafted wrong header length fields (0, UINT64_MAX, +1, -1).
        for (uint64_t bad_sz : {uint64_t{0}, UINT64_MAX, uint64_t(payload.size() + 1), uint64_t(payload.size() - 1)}) {
            std::string b = good_bin;
            std::memcpy(b.data() + 16, &bad_sz, 8);
            check(!base_parts::deserialize(b, &out, &why), "wrong header payload_size rejected");
        }

        // 4 GiB sparse file on disk rejected BEFORE allocation by read_file_shared!
        const fs::path big_path = fs::temp_directory_path() / ("kiln-sparse-4g-" + std::to_string(::getpid()) + ".kbc");
        {
            std::ofstream f(big_path, std::ios::binary | std::ios::trunc);
            check(bool(f), "create sparse 4 GiB test file");
        }
        if (::truncate(big_path.c_str(), off_t(4) * 1024 * 1024 * 1024) == 0) {
            std::string buf;
            check(!base_parts::read_file_shared(big_path, &buf, size_t{256} << 20, &why),
                  "4 GiB sparse file rejected before allocating");
            check(buf.empty(), "rejected 4 GiB file allocated nothing");
        }
        std::error_code ec;
        fs::remove(big_path, ec);
    }

    // 4. Mod edits NEVER contaminate .kbc on disk (cold write AND incremental update); need.raw skips cache AND discards EarlyReader;
    //    client and server in one shared folder stay isolated and both hit EarlyReader; stage times has no nested parens!
    {
        const fs::path root = fs::temp_directory_path() / ("kiln-review-stage-" + std::to_string(::getpid()));
        std::error_code ec;
        fs::remove_all(root, ec);
        fs::create_directories(root / "cache", ec);
        struct Rm {
            fs::path p;
            ~Rm() {
                base_early::global_early_reader().discard();
                std::error_code e;
                fs::remove_all(p, e);
            }
        } guard{root};

        TreeView w = make_world();
        auto make_env_side = [&](const std::string& side, const std::string& exe_sha, const std::string& mod_json,
                                 std::vector<std::string>* logs, int* kbc_writes = nullptr) {
            stage::Env e;
            e.side = side;
            e.exe_sha256 = exe_sha;
            e.kiln_version = "0.2.0-dev.33.30";
            e.pid = 7;
            e.now = [] { return std::string("2026-12-23T00:00:00Z"); };
            e.source = [&w](std::string*) {
                w.reset();
                return model::tree_source(w, [&w](const std::string& t, std::vector<KilnAssetKey>* out, std::string*) {
                    for (const auto& gu : w.types[t]) out->push_back(key_of(gu, t));
                    return true;
                });
            };
            e.regmap = [regmap_dir, side, exe_sha](map::RegMap* out, std::vector<std::string>* er) {
                return map::load_dir(regmap_dir, side, exe_sha, out, er);
            };
            e.folders = [] { return std::vector<std::pair<std::string, std::string>>{{"m1", "1.0.0"}}; };
            e.data = [mod_json](const Schema& s) { return stage::read_sections("m1", "1.0.0", {{"content/a.json", mod_json}}, s); };
            e.write_data = [root, kbc_writes](const std::string& rel, const std::string& t) {
                if (kbc_writes && rel.rfind("cache/", 0) == 0 && rel.ends_with(".kbc")) ++(*kbc_writes);
                return base_parts::write_file_atomic(root / rel, t);
            };
            e.read_data = [root](const std::string& rel) -> std::optional<std::string> {
                std::string b;
                return base_parts::read_file_shared(root / rel, &b) ? std::optional<std::string>(b) : std::nullopt;
            };
            e.log = [logs](int, const std::string& l) { logs->push_back(l); };
            return e;
        };

        const std::string mod_edit = R"({"registry":{"alter":[{"registry":"items","select":{"id":"game:plank"},"field":"maxStack","op":999}]}})";
        // Cold server start with mod setting plank.maxStack = 999 (game value is 20!).
        std::vector<std::string> logs_srv;
        base_early::global_early_reader().start(root, {}, {}, "server");
        while (base_early::global_early_reader().active()) std::this_thread::sleep_for(std::chrono::milliseconds(2));
        {
            stage::Runner r(make_env_side("server", kExe, mod_edit, &logs_srv));
            r.run({});
            r.finish({});
        }
        std::string srv_fam;
        check(base_parts::read_file_shared(root / "cache-last-server.txt", &srv_fam), "server wrote cache-last-server.txt");
        std::string srv_bin;
        check(base_parts::read_file_shared(root / "cache" / (srv_fam.substr(0, 32) + ".kbc"), &srv_bin), "read server .kbc");
        base_parts::CacheData srv_cd;
        check(base_parts::deserialize(srv_bin, &srv_cd), "deserialize server .kbc");
        // Verify cached .kbc holds the game's own 20, NEVER the mod's 999!
        bool found_plank = false;
        for (const auto& re : srv_cd.registries.at("items").res_entries) {
            if (re.base_entry.id == "game:plank") {
                found_plank = true;
                check(re.base_entry.fields.at("maxStack").i == 20, "cold .kbc holds game value 20, never mod edit 999");
            }
        }
        check(found_plank, "plank present in cold .kbc");

        // Incremental server start (game value changes 20 -> 35 while mod still forces 999):
        // updated .kbc MUST hold 35 (never 999!), AND stage times must have NO nested parens!
        w.values[g(2)]["maxStackSize"] = 35;
        std::vector<std::string> logs_inc;
        base_early::global_early_reader().start(root, {}, {}, "server");
        while (base_early::global_early_reader().active()) std::this_thread::sleep_for(std::chrono::milliseconds(2));
        {
            stage::Runner r(make_env_side("server", kExe, mod_edit, &logs_inc));
            r.run({});
            r.finish({});
        }
        check(base_parts::read_file_shared(root / "cache" / (srv_fam.substr(0, 32) + ".kbc"), &srv_bin), "read updated .kbc");
        check(base_parts::deserialize(srv_bin, &srv_cd), "deserialize updated .kbc");
        for (const auto& re : srv_cd.registries.at("items").res_entries) {
            if (re.base_entry.id == "game:plank")
                check(re.base_entry.fields.at("maxStack").i == 35, "incremental .kbc holds game value 35, never mod edit 999");
        }
        bool matched_times = false;
        std::regex re_times(R"(stage times:.*?base ([\d.]+) ms \(([^)]*)\))");
        for (const auto& l : logs_inc) {
            std::smatch m;
            if (std::regex_search(l, m, re_times)) {
                matched_times = true;
                check(m[2].str().find('(') == std::string::npos && m[2].str().find("1 of ") != std::string::npos,
                      "incremental stage times has no nested parens: " + m[2].str());
            }
        }
        check(matched_times, "incremental start logged parseable stage times");

        // Client in the SAME folder: writes cache-last-client.txt without clobbering cache-last-server.txt!
        std::vector<std::string> logs_cli;
        base_early::global_early_reader().start(root, {}, {}, "client");
        while (base_early::global_early_reader().active()) std::this_thread::sleep_for(std::chrono::milliseconds(2));
        {
            stage::Runner r(make_env_side("client", kExeNext, mod_edit, &logs_cli));
            r.run({});
            r.finish({});
        }
        std::string cli_fam;
        check(base_parts::read_file_shared(root / "cache-last-client.txt", &cli_fam), "client wrote cache-last-client.txt");
        check(cli_fam != srv_fam, "client and server families in same folder differ");
        // Now server starts again in the same folder -> STILL hits EarlyReader via cache-last-server.txt!
        std::vector<std::string> logs_srv2;
        base_early::global_early_reader().start(root, {}, {}, "server");
        while (base_early::global_early_reader().active()) std::this_thread::sleep_for(std::chrono::milliseconds(2));
        {
            stage::Runner r(make_env_side("server", kExe, mod_edit, &logs_srv2));
            r.run({});
            r.finish({});
        }
        bool srv2_early_hit = false;
        for (const auto& l : logs_srv2)
            if (l.find("the cache holds the base of this start (0 of ") != std::string::npos && l.find("read ahead") != std::string::npos)
                srv2_early_hit = true;
        check(srv2_early_hit, "server still gets EarlyReader hit after client ran in the same folder");

        // Deferred prepare_live() in a start with active mod edits: whole .kbc written by prepare_live() MUST hold
        // only the game's own 35, never the mod's 999!
        {
            std::vector<std::string> logs_live;
            stage::Env elive = make_env_side("server", kExe, mod_edit, &logs_live);
            elive.prepare_live = true;
            stage::Runner r(std::move(elive));
            r.run({});
            r.finish({});
            std::string val_out;
            check(r.read(2, "items", "game:plank", "maxStack", &val_out) == KILN_OK && val_out == "999",
                  "prepare_live composed view returns mod edit 999");
            std::string live_fam;
            check(base_parts::read_file_shared(root / "cache-last-server.txt", &live_fam), "prepare_live wrote cache-last-server.txt");
            std::string live_bin;
            check(base_parts::read_file_shared(root / "cache" / (live_fam.substr(0, 32) + ".kbc"), &live_bin), "read prepare_live .kbc");
            base_parts::CacheData live_cd;
            check(base_parts::deserialize(live_bin, &live_cd), "deserialize prepare_live .kbc");
            for (const auto& re : live_cd.registries.at("items").res_entries) {
                if (re.base_entry.id == "game:plank")
                    check(re.base_entry.fields.at("maxStack").i == 35,
                          "prepare_live .kbc holds game value 35, never mod edit 999");
            }
        }

        // Raw edit (need.raw): skips cache read & write, discards global_early_reader, logs plain reason!
        const std::string raw_mod = R"({"registry":{"alter":[{"registry":"items","select":{"id":"game:plank"},"raw":{"maxStackSize":77}}]}})";
        std::vector<std::string> logs_raw;
        int raw_kbc_writes = 0;
        base_early::global_early_reader().start(root, {}, {}, "server");
        while (base_early::global_early_reader().active()) std::this_thread::sleep_for(std::chrono::milliseconds(2));
        {
            stage::Runner r(make_env_side("server", kExe, raw_mod, &logs_raw, &raw_kbc_writes));
            r.run({});
            r.finish({});
        }
        check(raw_kbc_writes == 0, "need.raw start never writes a .kbc cache file");
        auto after_raw = base_early::global_early_reader().take(srv_fam, base_parts::active_fingerprint());
        check(after_raw.result == base_early::TakeResult::Empty, "need.raw start discarded global_early_reader");
        bool saw_raw_reason = false;
        for (const auto& l : logs_raw)
            if (l.find("was decoded in full") != std::string::npos && l.find("raw member edits active") != std::string::npos)
                saw_raw_reason = true;
        check(saw_raw_reason, "need.raw start logged plain full-decode reason");

        // Deferred prepare_live() with a raw edit in inputs (a Gate document batch taken during a data-only start):
        // must skip BOTH read_base_cache() and write_base_cache(), discard global_early_reader, and still resolve the raw edit.
        {
            std::vector<std::string> logs_raw_live;
            int raw_live_writes = 0;
            int raw_live_reads = 0;
            stage::Env elive = make_env_side("server", kExe, mod_edit, &logs_raw_live, &raw_live_writes);
            elive.prepare_live = true;
            elive.read_data = [root, &raw_live_reads](const std::string& rel) -> std::optional<std::string> {
                if (rel.rfind("cache/", 0) == 0 && rel.ends_with(".kbc")) ++raw_live_reads;
                std::string b;
                return base_parts::read_file_shared(root / rel, &b) ? std::optional<std::string>(b) : std::nullopt;
            };
            const std::string raw_mod_stone = R"({"registry":{"alter":[{"registry":"items","select":{"id":"game:stone"},"raw":{"maxStackSize":77}}]}})";
            const auto raw_sections = stage::read_sections("m1", "1.0.0", {{"content/raw.json", raw_mod_stone}}, sc);
            check(raw_sections.size() == 1 && raw_sections[0].batches.size() == 1, "parse raw Gate document batch");
            auto raw_batch = std::make_shared<const Batch>(raw_sections[0].batches[0]);
            std::function<bool(stage::LiveData*, std::string*)> prepare_fn;
            stage::Runner r(std::move(elive));
            r.set_live([&](const stage::LiveHandoff& h) { prepare_fn = h.prepare; });
            r.run([raw_batch](model::Model&) {
                OldWrite ow;
                ow.mod = "m1";
                ow.who = "m1/raw.json";
                ow.batch = raw_batch;
                return std::vector<OldWrite>{ow};
            });
            r.finish({});
            check(bool(prepare_fn), "data-only start with raw Gate batch installed deferred prepare_live callback");
            // Now arm EarlyReader with the cached .kbc on disk and reset counters before triggering prepare_live().
            raw_live_writes = 0;
            raw_live_reads = 0;
            logs_raw_live.clear();
            base_early::global_early_reader().start(root, {}, {}, "server");
            while (base_early::global_early_reader().active()) std::this_thread::sleep_for(std::chrono::milliseconds(2));
            stage::LiveData live_out;
            std::string live_why;
            check(prepare_fn(&live_out, &live_why), "prepare_live with raw input succeeded: " + live_why);
            check(raw_live_reads == 0, "prepare_live with raw input skipped read_base_cache (reads=" + std::to_string(raw_live_reads) + ")");
            check(raw_live_writes == 0, "prepare_live with raw input skipped write_base_cache (writes=" + std::to_string(raw_live_writes) + ")");
            auto after_live_raw = base_early::global_early_reader().take(srv_fam, base_parts::active_fingerprint());
            check(after_live_raw.result == base_early::TakeResult::Empty, "prepare_live with raw input discarded global_early_reader");
            bool saw_live_raw_reason = false;
            for (const auto& l : logs_raw_live)
                if (l.find("was decoded in full") != std::string::npos && l.find("raw member edits active") != std::string::npos)
                    saw_live_raw_reason = true;
            check(saw_live_raw_reason, "prepare_live with raw input logged plain full-decode reason");
            const auto rit = live_out.result.fields.find({"items", "game:stone", "maxStack"});
            check(rit != live_out.result.fields.end() && rit->second.result.i == 77,
                  "prepare_live with raw input composed raw edit maxStackSize=77");
        }
    }

    // 5. Main's 14-day old cache cleanup: removes only Kiln's own >= 14-day files, max 4 per start, never anything else!
    {
        check(base_parts::is_kiln_base_cache_file("0123456789abcdef0123456789abcdef.json"), "32hex.json matches");
        check(base_parts::is_kiln_base_cache_file("0123456789abcdef0123456789abcdef.kbc"), "32hex.kbc matches");
        check(base_parts::is_kiln_base_cache_file("0123456789abcdef0123456789abcdef.kbc.tmp.123.0"), "orphan .tmp matches");
        check(!base_parts::is_kiln_base_cache_file("notes.json"), "notes.json never matches");
        check(!base_parts::is_kiln_base_cache_file("0123456789abcdef0123456789abcde.json"), "31hex never matches");
        check(!base_parts::is_kiln_base_cache_file("0123456789ABCDEF0123456789ABCDEF.json"), "uppercase never matches");
        check(!base_parts::is_kiln_base_cache_file("0123456789abcdef0123456789abcdef.txt"), "other ext never matches");

        const fs::path pdir = fs::temp_directory_path() / ("kiln-prune-old-" + std::to_string(::getpid()));
        std::error_code ec;
        fs::remove_all(pdir, ec);
        fs::create_directories(pdir / "subdir", ec);
        struct Rm { fs::path p; ~Rm() { std::error_code e; fs::remove_all(p, e); } } guard{pdir};

        const auto old_time = fs::file_time_type::clock::now() - std::chrono::hours(15 * 24);
        const auto fresh_time = fs::file_time_type::clock::now() - std::chrono::hours(2 * 24);
        auto mk = [&](const std::string& name, fs::file_time_type t) {
            const fs::path f = pdir / name;
            base_parts::write_file_atomic(f, "{}");
            fs::last_write_time(f, t);
        };
        // 6 old Kiln files (5 old .json + 1 old orphan .tmp), 1 kept old .kbc, 1 recent .json, 2 non-Kiln old files, 1 symlink.
        const std::string keep_kbc = "ffffffffffffffffffffffffffffffff.kbc";
        mk(keep_kbc, old_time);
        for (int i = 0; i < 5; ++i) mk(std::string(31, '0') + std::to_string(i) + ".json", old_time - std::chrono::hours(i));
        mk("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.kbc.tmp.999.1", old_time - std::chrono::hours(10));
        mk("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.json", fresh_time);
        mk("player-notes.json", old_time - std::chrono::hours(100));
        mk("README.txt", old_time - std::chrono::hours(100));
        fs::create_symlink(pdir / "player-notes.json", pdir / "cccccccccccccccccccccccccccccccc.json", ec);

        // First call removes at most 4 (handful cap!), oldest first!
        const size_t n1 = base_parts::prune_old_caches(pdir, keep_kbc, 4, std::chrono::hours(14 * 24));
        check(n1 == 4, "first prune removed at most 4 old Kiln files (got " + std::to_string(n1) + ")");
        check(fs::exists(pdir / keep_kbc), "keep_filename preserved");
        check(fs::exists(pdir / "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.json"), "recent (< 14d) .json preserved");
        check(fs::exists(pdir / "player-notes.json") && fs::exists(pdir / "README.txt"), "non-Kiln files preserved");
        check(fs::is_symlink(pdir / "cccccccccccccccccccccccccccccccc.json"), "symlink preserved");
        check(fs::is_directory(pdir / "subdir"), "subdir preserved");

        // Second call finishes the remaining 2 old Kiln files, still leaving all protected files intact.
        const size_t n2 = base_parts::prune_old_caches(pdir, keep_kbc, 4, std::chrono::hours(14 * 24));
        check(n2 == 2, "second prune removed remaining 2 old Kiln files (got " + std::to_string(n2) + ")");
        check(fs::exists(pdir / "player-notes.json") && fs::exists(pdir / "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.json"),
              "protected files still intact after second prune");
    }
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 2) {
        std::fprintf(stderr, "usage: %s <regmap-dir>\n", argv[0]);
        return 2;
    }
    try {
        test_fingerprint_and_binary_guards(argv[1]);
        test_b2_incremental_parity(argv[1]);
        test_stage_kiln_update_and_two_fingerprints(argv[1]);
        test_disk_failures_and_two_processes(argv[1]);
        test_stage_early_reader_integration(argv[1]);
        test_review_hardening_and_1_0_guarantees(argv[1]);
        std::printf("registry-base-cache-test: %d checks passed\n", g_checks);
        return 0;
    } catch (const std::exception& e) {
        std::fprintf(stderr, "registry-base-cache-test FAIL: %s\n", e.what());
        return 1;
    }
}
