// SPDX-License-Identifier: MIT
// The game's side of registry_model_test.cpp: gamedata's walker (gd::resolve, gd::node_json) over hand-made types, with
// content.h's helpers faked, in a unit of its own (content.h cannot share one with the registry's headers).
#include "../gamedata_walk.cpp"
#include "../registry/model_bytes.cpp"
// dev.32 R3c: the boot back-end's hasComponent writes (storage.craftingStock) use the resource patches' add/remove of components
#include "../gamedata_bootstruct.cpp"

#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <stdexcept>
#include <tuple>


namespace kc {
void logf(int, const char*, ...) {}
uintptr_t unreadable_test_address = 0;
bool rd(uintptr_t address, void* out, size_t n) {
    if (address == unreadable_test_address) return false;
    std::memcpy(out, reinterpret_cast<const void*>(address), n);
    return true;
}
std::string read_blob_string(uintptr_t addr) {
    int32_t rel = 0;
    uint32_t len = 0;
    std::memcpy(&rel, reinterpret_cast<const void*>(addr), 4);
    std::memcpy(&len, reinterpret_cast<const void*>(addr + 4), 4);
    if (!rel || !len) return {};
    return std::string(reinterpret_cast<const char*>(addr + static_cast<intptr_t>(rel)), len);
}
std::string lower(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}
std::string guid_text(const uint8_t g[16]) {
    static constexpr char hx[] = "0123456789abcdef";
    std::string s;
    for (int i = 0; i < 16; ++i) {
        if (i == 4 || i == 6 || i == 8 || i == 10) s += '-';
        s += hx[g[i] >> 4], s += hx[g[i] & 15];
    }
    return s;
}
std::string ref_text(const uint8_t g[16]) {
    for (int i = 0; i < 16; ++i)
        if (g[i]) return guid_text(g);
    return "none";
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    std::string h;
    for (char c : s)
        if (c != '-') h += c;
    if (h.size() != 32) return false;
    for (int i = 0; i < 16; ++i) out[i] = static_cast<uint8_t>(std::stoul(h.substr(static_cast<size_t>(i) * 2, 2), nullptr, 16));
    return true;
}
uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
KilnContentValue decode(const Field& f, const uint8_t* b) {
    KilnContentValue v{};
    v.type = f.vt;
    if (f.vt == KILN_CV_GUID) std::memcpy(v.guid, b, 16);
    else if (f.vt == KILN_CV_TIME) {  // as refl.cpp: the nanoseconds in i, the seconds in f
        int64_t ns = 0;
        std::memcpy(&ns, b, 8);
        v.i = ns;
        v.f = static_cast<double>(ns) / 1e9;
    } else if (f.vt == KILN_CV_FLOAT) {
        if (f.f64) {
            std::memcpy(&v.f, b, 8);
        } else {
            float x;
            std::memcpy(&x, b, 4);
            v.f = x;
        }
    } else {
        uint64_t u = 0;
        std::memcpy(&u, b, f.bytes);
        if (f.is_signed && f.bytes < 8) {
            const uint64_t sign = 1ull << (f.bytes * 8 - 1);
            if (u & sign) u |= ~((sign << 1) - 1);
        }
        v.i = static_cast<int64_t>(u);
        v.f = f.vt == KILN_CV_TIME ? static_cast<double>(v.i) / 1e9 : (f.is_signed || f.bytes < 8 ? static_cast<double>(v.i) : static_cast<double>(u));
    }
    return v;
}
const KilnApi* g_api = nullptr;
bool path_exists(const std::string&) { return false; }
std::string data_dir() { return {}; }
double as_double(const KilnContentValue& v) { return v.type == KILN_CV_INT ? static_cast<double>(v.i) : v.f; }
bool encode(const Field& f, const KilnContentValue& v, uint8_t* bytes, std::string* why) {
    // Match refl.cpp's narrow integer checks: a reward amount is a byte, not a truncating memcpy.
    if (f.vt == KILN_CV_INT && f.bytes > 0 && f.bytes < 8) {
        const double n = as_double(v);
        const double hi = std::ldexp(1.0, static_cast<int>(f.bytes * 8 - (f.is_signed ? 1 : 0)));
        const double lo = f.is_signed ? -hi : 0;
        if (!std::isfinite(n) || n < lo || n >= hi) return *why = "integer does not fit the reflected storage", false;
    }
    if (f.vt == KILN_CV_TIME) {  // as refl.cpp: a time value's nanoseconds, else seconds as given
        const int64_t ns = v.type == KILN_CV_TIME && v.f == 0 ? v.i : static_cast<int64_t>(std::llround(as_double(v) * 1e9));
        std::memcpy(bytes, &ns, 8);
        return true;
    }
    if (f.vt == KILN_CV_FLOAT) {
        const float x = static_cast<float>(v.f);
        std::memcpy(bytes, &x, 4);
    } else {
        const int64_t i = v.type == KILN_CV_FLOAT ? static_cast<int64_t>(v.f) : v.i;
        std::memcpy(bytes, &i, f.bytes);
    }
    return true;
}
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
Registry& reg(uint32_t) {
    static Registry r;
    return r;
}
const Field* Schema::find(const std::string&) const { return nullptr; }
namespace gd {
const GEntry* GRegistry::lookup(const std::string&) const { return nullptr; }
const GEntry* GRegistry::get(uint32_t) const { return nullptr; }
GRegistry& greg(uint32_t) {
    static GRegistry r;
    return r;
}
bool buff_guid(uint32_t, uint8_t[16]) { return false; }
std::map<std::string, const TType*>& named() {
    static std::map<std::string, const TType*> m;
    return m;
}
// through typedefs, as the game's types (gamedata_types.cpp): the client offline harness loads real reflection dumps (client_offline_host.cpp)
const TType* TType::resolved() const {
    const TType* t = this;
    for (int i = 0; i < 12 && t && t->kind == K_TYPEDEF; ++i) t = t->inner();
    return t && t->kind != K_TYPEDEF ? t : nullptr;
}
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (lower(f.name) == lower(n)) return &f;
    return nullptr;
}
std::map<uint32_t, const TType*>& hashed() {
    static std::map<uint32_t, const TType*> m;
    return m;
}
const TType* type_hash(uint32_t h) {
    const auto it = hashed().find(h);
    return it == hashed().end() ? nullptr : it->second;
}
const TType* type_named(const std::string& n) {
    const auto it = named().find(n);
    return it == named().end() ? nullptr : it->second;
}
bool res_list(uint32_t, std::vector<std::array<uint8_t, 16>>*) { return false; }
// a copy of a resource holds no header a config add moved (resource_read.h): nothing past its bytes
bool config_add_bytes(uintptr_t, size_t, uintptr_t, size_t) { return false; }
uintptr_t res_data(const uint8_t[16], uint32_t, uint64_t*) { return 0; }
}  // namespace gd
namespace rbtest {
// 0.2.0-dev.32.2 (client-looks): the UI bundle's difficulty options (defined below), seen by the suites that link this file
extern const char* const kUiOptions[29];
void item_type() {
    using namespace kc::gd;
    static TType u16, u32, guid, str, item;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u16.name = u16.brief = "uint16", u16.kind = K_U16, u16.size = 2;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    guid.name = guid.brief = "keen::Guid", guid.kind = K_GUID, guid.size = 16;
    str.name = str.brief = "keen::BlobString", str.kind = K_BLOBSTRING, str.size = 8;
    item.name = "keen::ItemInfo", item.brief = "ItemInfo", item.kind = K_STRUCT, item.size = 40;
    item.fields = {{"itemId", rec(u32), 0}, {"objectId", rec(guid), 4}, {"maxStackSize", rec(u16), 0x14}, {"debugName", rec(str), 0x18}};
    named()["keen::ItemInfo"] = &item;
}
void balance_type() {
    using namespace kc::gd;
    static TType u32, bal;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    bal.name = "keen::BalancingTable", bal.brief = "BalancingTable", bal.kind = K_STRUCT, bal.size = 8;
    bal.fields = {{"playerLevelCap", reinterpret_cast<uintptr_t>(&u32), 0}, {"skillPointsPerLevel", reinterpret_cast<uintptr_t>(&u32), 4}};
    named()["keen::BalancingTable"] = &bal;
}
// keen::ByteTable {altarsPerFlameLevel u8[21] +0, playerLevelCap u32 +24}: the real balance table's per-level counts are byte
// arrays of more than 16 elements, which the gamedata dumps show as "(21 bytes)"
void knowledge_type() {
    using namespace kc::gd;
    static TType u32, u8, id, knowledge_id, reward, list, root;
    u32.name = u32.brief = "uint32"; u32.kind = K_U32; u32.size = 4;
    u8.name = u8.brief = "uint8"; u8.kind = K_U8; u8.size = 1;
    id.name = id.brief = "TestKnowledgeFlagValue"; id.kind = K_STRUCT; id.size = 4;
    id.fields = {{"value", reinterpret_cast<uintptr_t>(&u32), 0}};
    knowledge_id.name = knowledge_id.brief = "TestKnowledgeFlagId"; knowledge_id.kind = K_STRUCT; knowledge_id.size = 4;
    knowledge_id.fields = {{"id", reinterpret_cast<uintptr_t>(&id), 0}};
    reward.name = reward.brief = "TestKnowledgeReward"; reward.kind = K_STRUCT; reward.size = 8;
    reward.fields = {{"knowledgeId", reinterpret_cast<uintptr_t>(&knowledge_id), 0}, {"amount", reinterpret_cast<uintptr_t>(&u8), 4}};
    list.name = list.brief = "TestKnowledgeRewards"; list.kind = K_BLOBARRAY; list.size = 8;
    list.inner_rec = reinterpret_cast<uintptr_t>(&reward);
    root.name = "keen::GameKnowledgeResource"; root.brief = "GameKnowledgeResource"; root.kind = K_STRUCT; root.size = 8;
    root.fields = {{"skillPoints", reinterpret_cast<uintptr_t>(&list), 0}};
    named()[root.name] = &root;
}
void byte_blob_type(uintptr_t unreadable) {
    using namespace kc::gd;
    unreadable_test_address = unreadable;
    static TType u8, blob, tab;
    u8.kind = K_U8, u8.size = 1;
    blob.kind = K_BLOBARRAY, blob.size = 8, blob.inner_rec = reinterpret_cast<uintptr_t>(&u8);
    tab.kind = K_STRUCT, tab.size = 8, tab.name = "test::ByteBlob";
    tab.fields = {{"values", reinterpret_cast<uintptr_t>(&blob), 0}};
    named()[tab.name] = &tab;
}
// test::Wrapped {id: test::ItemId {value u32} +0, pair: test::Pair {a u32 +0, b u32 +4} +4}: the game's ids (keen::ItemId,
// keen::RecipeId) are one-scalar structs, which the walker reads as the scalar (gd::leaf_of), not as {"value": n}
void wrapped_id_type() {
    using namespace kc::gd;
    static TType u32, id, pair, w;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    id.name = "test::ItemId", id.brief = "ItemId", id.kind = K_STRUCT, id.size = 4;
    id.fields = {{"value", rec(u32), 0}};
    pair.name = "test::Pair", pair.brief = "Pair", pair.kind = K_STRUCT, pair.size = 8;
    pair.fields = {{"a", rec(u32), 0}, {"b", rec(u32), 4}};
    w.name = "test::Wrapped", w.brief = "Wrapped", w.kind = K_STRUCT, w.size = 12;
    w.fields = {{"id", rec(id), 0}, {"pair", rec(pair), 4}};
    named()[w.name] = &w;
}
void byte_table_type() {
    using namespace kc::gd;
    static TType u8, u32, arr, tab;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u8.name = u8.brief = "uint8", u8.kind = K_U8, u8.size = 1;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    arr.name = arr.brief = "keen::StaticArray<uint8,21>", arr.kind = K_ARRAY, arr.size = 21, arr.count = 21, arr.inner_rec = rec(u8);
    tab.name = "keen::ByteTable", tab.brief = "ByteTable", tab.kind = K_STRUCT, tab.size = 28;
    tab.fields = {{"altarsPerFlameLevel", rec(arr), 0}, {"playerLevelCap", rec(u32), 24}};
    named()["keen::ByteTable"] = &tab;
}
// dev.32 abilities: keen::actor::ActorSequenceResource {resourceId Guid +0, subSequences BlobArray<ActorSubSequenceResource> +16}, a
// sub-sequence {events BlobArray<BlobVariant<keen::SequenceEvent>> +0, length keen::Time +8, name BlobString +20} of 32 bytes, and
// two event types (keen::actor::PayUsageCost 0x4e5c0937, keen::actor::SpawnEntityEvent 0x51e20bf3; a SpawnEntityEvent of another
// namespace with the same last name, which a qualified selector must not take): each {time keen::Time +0, duration +8}
void sequence_types() {
    using namespace kc::gd;
    static TType s64, guid, str, time, base, pay, spawn, dsspawn, var, events, sub, subs, seq;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    s64.name = s64.brief = "sint64", s64.kind = K_S64, s64.size = 8;
    guid.name = guid.brief = "keen::Guid", guid.kind = K_GUID, guid.size = 16;
    str.name = str.brief = "keen::BlobString", str.kind = K_BLOBSTRING, str.size = 8;
    time.name = "keen::Time", time.brief = "Time", time.kind = K_STRUCT, time.size = 8, time.fields = {{"value", rec(s64), 0}};
    base.name = "keen::SequenceEvent", base.brief = "SequenceEvent", base.kind = K_STRUCT, base.size = 16;
    base.fields = {{"time", rec(time), 0}, {"duration", rec(time), 8}};
    for (TType* t : {&pay, &spawn, &dsspawn}) t->kind = K_STRUCT, t->size = 16, t->inner_rec = rec(base), t->fields = base.fields;
    pay.name = "keen::actor::PayUsageCost", pay.brief = "PayUsageCost", pay.hash = 0x4e5c0937u;
    spawn.name = "keen::actor::SpawnEntityEvent", spawn.brief = "SpawnEntityEvent", spawn.hash = 0x51e20bf3u;
    dsspawn.name = "keen::ds::actor::SpawnEntityEvent", dsspawn.brief = "SpawnEntityEvent", dsspawn.hash = 0xc089f628u;
    var.name = "keen::BlobVariant<keen::SequenceEvent>", var.brief = "BlobVariant<keen::SequenceEvent>", var.kind = K_BLOBVAR, var.size = 12, var.inner_rec = rec(base);
    events.name = events.brief = "keen::BlobArray<keen::BlobVariant<keen::SequenceEvent>>", events.kind = K_BLOBARRAY, events.size = 8, events.inner_rec = rec(var);
    sub.name = "keen::actor::ActorSubSequenceResource", sub.brief = "ActorSubSequenceResource", sub.kind = K_STRUCT, sub.size = 32;
    sub.fields = {{"events", rec(events), 0}, {"length", rec(time), 8}, {"name", rec(str), 20}};
    subs.name = subs.brief = "keen::BlobArray<keen::actor::ActorSubSequenceResource>", subs.kind = K_BLOBARRAY, subs.size = 8, subs.inner_rec = rec(sub);
    seq.name = "keen::actor::ActorSequenceResource", seq.brief = "ActorSequenceResource", seq.kind = K_STRUCT, seq.size = 24;
    seq.fields = {{"resourceId", rec(guid), 0}, {"subSequences", rec(subs), 16}};
    named()[seq.name] = &seq;
    for (TType* t : {&pay, &spawn, &dsspawn}) hashed()[t->hash] = t;
}
// keen::SceneResource as R3b's tests need it: {flag u32 +0, noBuildZones BlobArray<Zone> +8, tail u32 +16}, 24 bytes;
// Zone {worldBoxMin WorldPosition +0, worldBoxMax WorldPosition +0x18, marker u8 +0x30 (no Kiln field)}, 0x38 bytes;
// WorldPosition {x, y, z sint64}, 32.32 fixed-point metres. test::Nested holds a list whose elements hold a list (not movable).
void scene_type() {
    using namespace kc::gd;
    static TType u8, u32, s64, pos, zone, zones, scene, inner, outer, outers, nested;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u8.name = u8.brief = "uint8", u8.kind = K_U8, u8.size = 1;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    s64.name = s64.brief = "sint64", s64.kind = K_S64, s64.size = 8;
    pos.name = "keen::WorldPosition", pos.brief = "WorldPosition", pos.kind = K_STRUCT, pos.size = 24;
    pos.fields = {{"x", rec(s64), 0}, {"y", rec(s64), 8}, {"z", rec(s64), 16}};
    zone.name = "keen::SceneNoBuildZone", zone.brief = "SceneNoBuildZone", zone.kind = K_STRUCT, zone.size = 0x38;
    zone.fields = {{"worldBoxMin", rec(pos), 0}, {"worldBoxMax", rec(pos), 0x18}, {"marker", rec(u8), 0x30}};
    zones.name = zones.brief = "keen::BlobArray<keen::SceneNoBuildZone>", zones.kind = K_BLOBARRAY, zones.size = 8, zones.inner_rec = rec(zone);
    scene.name = "keen::SceneResource", scene.brief = "SceneResource", scene.kind = K_STRUCT, scene.size = 24;
    scene.fields = {{"flag", rec(u32), 0}, {"noBuildZones", rec(zones), 8}, {"tail", rec(u32), 16}};
    named()[scene.name] = &scene;
    inner.name = inner.brief = "keen::BlobArray<uint32>", inner.kind = K_BLOBARRAY, inner.size = 8, inner.inner_rec = rec(u32);
    outer.name = "test::Outer", outer.brief = "Outer", outer.kind = K_STRUCT, outer.size = 8;
    outer.fields = {{"values", rec(inner), 0}};
    outers.name = outers.brief = "keen::BlobArray<test::Outer>", outers.kind = K_BLOBARRAY, outers.size = 8, outers.inner_rec = rec(outer);
    nested.name = "test::Nested", nested.brief = "Nested", nested.kind = K_STRUCT, nested.size = 8;
    nested.fields = {{"lists", rec(outers), 0}};
    named()[nested.name] = &nested;
}
// test::Timed {t keen::Time +0}, keen::Time {value sint64 nanoseconds}: a boot-routed time field (difficulty's durations)
void timed_type() {
    using namespace kc::gd;
    static TType s64, time, timed;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    s64.name = s64.brief = "sint64", s64.kind = K_S64, s64.size = 8;
    time.name = "keen::Time", time.brief = "Time", time.kind = K_STRUCT, time.size = 8;
    time.fields = {{"value", rec(s64), 0}};
    timed.name = "test::Timed", timed.brief = "Timed", timed.kind = K_STRUCT, timed.size = 8;
    timed.fields = {{"t", rec(time), 0}};
    named()[timed.name] = &timed;
}
// dev.32.2: the real preset resource's layout, with just the fields this boot round trip needs. An enum identity, not an
// array index, names each 0x98-byte preset; the settings block is 0x90 bytes, and the root's presets header is at 0x120.
void difficulty_preset_types() {
    using namespace kc::gd;
    static TType u8, f32, s64, time, identity, tombstone, settings, preset, presets, resource;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u8.name = u8.brief = "uint8", u8.kind = K_U8, u8.size = 1;
    f32.name = f32.brief = "float32", f32.kind = K_F32, f32.size = 4;
    s64.name = s64.brief = "sint64", s64.kind = K_S64, s64.size = 8;
    time.name = "keen::Time", time.brief = "Time", time.kind = K_STRUCT, time.size = 8;
    time.fields = {{"value", rec(s64), 0}};
    identity.name = "keen::ecs::GameSettingsPreset", identity.brief = "GameSettingsPreset", identity.kind = K_ENUM, identity.size = 1, identity.inner_rec = rec(u8);
    identity.en = std::make_shared<EnumInfo>();
    identity.en->values = {{"Default", 0}, {"Relaxed", 1}, {"Hard", 2}, {"Survival", 3}, {"Custom", 4}};
    tombstone.name = "keen::ecs::TombstoneMode", tombstone.brief = "TombstoneMode", tombstone.kind = K_ENUM, tombstone.size = 1, tombstone.inner_rec = rec(u8);
    tombstone.en = std::make_shared<EnumInfo>();
    tombstone.en->values = {{"AddBackpackMaterials", 0}, {"Everything", 1}, {"NoTombstone", 2}};
    settings.name = "keen::ecs::GameSettings", settings.brief = "GameSettings", settings.kind = K_STRUCT, settings.size = 0x90;
    settings.fields = {{"playerHealthFactor", rec(f32), 0}, {"playerManaFactor", rec(f32), 4},
                       {"tombstoneMode", rec(tombstone), 0x2c}, {"dayTimeDuration", rec(time), 0x78}};
    preset.name = "keen::ecs::GameSettingsPresetConfig", preset.brief = "GameSettingsPresetConfig", preset.kind = K_STRUCT, preset.size = 0x98;
    preset.fields = {{"presetId", rec(identity), 0}, {"settings", rec(settings), 8}};
    presets.name = presets.brief = "keen::BlobArray<keen::ecs::GameSettingsPresetConfig>", presets.kind = K_BLOBARRAY, presets.size = 8, presets.inner_rec = rec(preset);
    resource.name = "keen::GameSettingsPresetsResource", resource.brief = "GameSettingsPresetsResource", resource.kind = K_STRUCT, resource.size = 0x128;
    resource.fields = {{"minValues", rec(settings), 0}, {"maxValues", rec(settings), 0x90}, {"presets", rec(presets), 0x120}};
    named()[resource.name] = &resource;
}
// keen::BalancingTable as the gear rules see it (gear.h lower_rules; regmap/common/balance.json's rows): the five-rarity
// factors and chances as structs of floats, the durability curve and the enhancement unlock cost (two whole numbers). The
// front-end suite (gear_frontend_test) writes it both ways, as a resource patch and through the registry's boot back-end.
size_t gear_balance_type() {
    using namespace kc::gd;
    static TType u32, f32, rarities, bal;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    f32.name = f32.brief = "float32", f32.kind = K_F32, f32.size = 4;
    rarities.name = "keen::ItemRarityFloats", rarities.brief = "ItemRarityFloats", rarities.kind = K_STRUCT, rarities.size = 20;
    rarities.fields = {{"common", rec(f32), 0}, {"uncommon", rec(f32), 4}, {"rare", rec(f32), 8}, {"epic", rec(f32), 12}, {"legendary", rec(f32), 16}};
    bal.name = "keen::BalancingTable", bal.brief = "BalancingTable", bal.kind = K_STRUCT, bal.size = 80;
    bal.fields = {{"rarityDurabilityMod", rec(rarities), 0},
                  {"gemSlotProbability", rec(rarities), 20},
                  {"durabilityStart", rec(f32), 40},
                  {"durabilityGrowth", rec(f32), 44},
                  {"perkUpgradeCostSeed", rec(u32), 48},
                  {"perkCostCreep", rec(f32), 52},
                  {"perkCostFactorWeaponsShield", rec(f32), 56},
                  {"perkCostFactorArmor", rec(f32), 60},
                  {"perkCostFactorRings", rec(f32), 64},
                  {"advancedPerkCostNominator", rec(f32), 68},
                  {"advancedPerkCostStartLevel", rec(u32), 72},
                  {"playerLevelCap", rec(u32), 76}};
    named()["keen::BalancingTable"] = &bal;
    return bal.size;
}
// dev.32 R2d: test::Buffish {impactValues keen::impact::Configurations +0} (16 bytes): Configurations {simple, scaled: each a
// BlobArray<BlobVariant<keen::impact::ImpactConfig>>} and three config types by their variant hash: Sint32ImpactConfig 0x1001
// {configId HashKey32 +0, value sint32 +4}, TimeImpactConfig 0x1002 {configId +0, value keen::Time +8}, PushBackForceConfig 0x1003
// {configId +0, value keen::PushBackForce (a u8 enum: None, Small, Big) +4}
void config_types() {
    using namespace kc::gd;
    static TType u8, u32, s32, s64, key, time, push, base, sint, tm, pb, var, arr, cfgs, buff;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u8.name = u8.brief = "uint8", u8.kind = K_U8, u8.size = 1;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    s32.name = s32.brief = "sint32", s32.kind = K_S32, s32.size = 4;
    s64.name = s64.brief = "sint64", s64.kind = K_S64, s64.size = 8;
    key.name = "keen::HashKey32", key.brief = "HashKey32", key.kind = K_STRUCT, key.size = 4, key.fields = {{"value", rec(u32), 0}};
    time.name = "keen::Time", time.brief = "Time", time.kind = K_STRUCT, time.size = 8, time.fields = {{"value", rec(s64), 0}};
    push.name = "keen::PushBackForce", push.brief = "PushBackForce", push.kind = K_ENUM, push.size = 1, push.inner_rec = rec(u8);
    push.en = std::make_shared<EnumInfo>();
    push.en->values = {{"None", 0}, {"Small", 1}, {"Big", 2}};
    base.name = "keen::impact::ImpactConfig", base.brief = "ImpactConfig", base.kind = K_STRUCT, base.size = 4, base.fields = {{"configId", rec(key), 0}};
    sint.name = "keen::impact::Sint32ImpactConfig", sint.brief = "Sint32ImpactConfig", sint.kind = K_STRUCT, sint.size = 8, sint.hash = 0x1001;
    sint.fields = {{"configId", rec(key), 0}, {"value", rec(s32), 4}};
    tm.name = "keen::impact::TimeImpactConfig", tm.brief = "TimeImpactConfig", tm.kind = K_STRUCT, tm.size = 16, tm.hash = 0x1002;
    tm.fields = {{"configId", rec(key), 0}, {"value", rec(time), 8}};
    pb.name = "keen::impact::PushBackForceConfig", pb.brief = "PushBackForceConfig", pb.kind = K_STRUCT, pb.size = 8, pb.hash = 0x1003;
    pb.fields = {{"configId", rec(key), 0}, {"value", rec(push), 4}};
    var.name = var.brief = "keen::BlobVariant<keen::impact::ImpactConfig>", var.kind = K_BLOBVAR, var.size = 12, var.inner_rec = rec(base);
    arr.name = arr.brief = "keen::BlobArray<keen::BlobVariant<keen::impact::ImpactConfig>>", arr.kind = K_BLOBARRAY, arr.size = 8, arr.inner_rec = rec(var);
    cfgs.name = "keen::impact::Configurations", cfgs.brief = "Configurations", cfgs.kind = K_STRUCT, cfgs.size = 16;
    cfgs.fields = {{"simple", rec(arr), 0}, {"scaled", rec(arr), 8}};
    buff.name = "test::Buffish", buff.brief = "Buffish", buff.kind = K_STRUCT, buff.size = 16, buff.fields = {{"impactValues", rec(cfgs), 0}};
    named()[buff.name] = &buff;
    for (TType* t : {&sint, &tm, &pb}) hashed()[t->hash] = t;
}
// dev.32 R3c: keen::ecs::TemplateResource {name BlobString +0, components BlobArray<BlobVariant<keen::ecs::Component>> +8}, 16
// bytes, and four component types: InventorySetup {genericSlotCount u8} (hash 0xc24df82a), InventoryCraftingStock
// {canReceiveAreaDeposit bool} (0xe41a0d1f), FuelCraftingStock {} (0x560461c1), Health {value u32} (0x48ea1d2f)
void template_types() {
    using namespace kc::gd;
    static TType u8, b8, u32, f32, str, comp, setup, stock, fuel, health, slopedef, slope, var, list, tmpl;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    u8.name = u8.brief = "uint8", u8.kind = K_U8, u8.size = 1;
    b8.name = b8.brief = "bool", b8.kind = K_BOOL, b8.size = 1;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    f32.name = f32.brief = "float32", f32.kind = K_F32, f32.size = 4;
    str.name = str.brief = "keen::BlobString", str.kind = K_BLOBSTRING, str.size = 8;
    comp.name = "keen::ecs::Component", comp.brief = "Component", comp.kind = K_STRUCT, comp.size = 0;
    auto component = [&](TType& t, const char* brief, uint32_t hash, uint32_t size, std::vector<TField> fields) {
        t.name = std::string("keen::ecs::") + brief, t.brief = brief, t.kind = K_STRUCT, t.size = size, t.hash = hash, t.inner_rec = rec(comp);
        t.fields = std::move(fields);
        named()[t.name] = &t;
        hashed()[hash] = &t;
    };
    component(setup, "InventorySetup", 0xc24df82au, 4, {{"genericSlotCount", rec(u8), 0}});
    component(stock, "InventoryCraftingStock", 0xe41a0d1fu, 1, {{"canReceiveAreaDeposit", rec(b8), 0}});
    component(fuel, "FuelCraftingStock", 0x560461c1u, 1, {});
    component(health, "Health", 0x48ea1d2fu, 4, {{"value", rec(u32), 0}});
    // 0.2.0-dev.32.1 (the movement registry): a player template's slope angles, a struct of four floats inside the component
    slopedef.name = "keen::SlopeDefinition", slopedef.brief = "SlopeDefinition", slopedef.kind = K_STRUCT, slopedef.size = 16;
    slopedef.fields = {{"steepFloorAngle", rec(f32), 0}, {"slidingAngle", rec(f32), 4}, {"fallDamageAngle", rec(f32), 8}, {"slidingMaterialMinAngle", rec(f32), 12}};
    named()[slopedef.name] = &slopedef;
    component(slope, "SlopeConfig", 0x013eaa80u, 32, {{"slopeDefinition", rec(slopedef), 0}});
    named()[comp.name] = &comp;
    var.name = var.brief = "keen::BlobVariant<keen::ecs::Component>", var.kind = K_BLOBVAR, var.size = 12, var.inner_rec = rec(comp);
    list.name = list.brief = "keen::BlobArray<keen::BlobVariant<keen::ecs::Component>>", list.kind = K_BLOBARRAY, list.size = 8, list.inner_rec = rec(var);
    tmpl.name = "keen::ecs::TemplateResource", tmpl.brief = "TemplateResource", tmpl.kind = K_STRUCT, tmpl.size = 16;
    tmpl.fields = {{"name", rec(str), 0}, {"components", rec(list), 8}};
    named()[tmpl.name] = &tmpl;
}
// A template's bytes as the archive lays them out: the 16-byte header, the component list at 16, each component's data after
// it (16-aligned): (hash, size, first byte) per component
std::vector<uint8_t> template_bytes(const std::vector<std::tuple<uint32_t, uint32_t, uint8_t>>& comps) {
    auto align16 = [](size_t n) { return (n + 15) & ~size_t(15); };
    size_t data_at = align16(16 + comps.size() * 12), end = data_at;
    for (const auto& c : comps) end = align16(end) + std::get<1>(c);
    std::vector<uint8_t> b(align16(end), 0);
    const int32_t rel = comps.empty() ? 0 : 16 - 8;
    const uint32_t count = static_cast<uint32_t>(comps.size());
    std::memcpy(b.data() + 8, &rel, 4), std::memcpy(b.data() + 12, &count, 4);
    for (size_t i = 0; i < comps.size(); ++i) {
        data_at = align16(data_at);
        const size_t at = 16 + i * 12;
        const auto [hash, size, first] = comps[i];
        const int32_t r = static_cast<int32_t>(static_cast<int64_t>(data_at) - static_cast<int64_t>(at + 4));
        std::memcpy(b.data() + at, &hash, 4), std::memcpy(b.data() + at + 4, &r, 4), std::memcpy(b.data() + at + 8, &size, 4);
        if (size) b[data_at] = first;
        data_at += size;
    }
    return b;
}

// ---- 0.2.0-dev.32.2 (client-looks): the client's UI bundle with the game's own type and member names (rwl section 2, rlooks
// section 1) in a compact layout of its own: keen::FbUiBundle {difficultySettings keen::FbUiDifficultySettings +0x230}, 0x3a0 bytes
// of root (its first 0x230 bytes are kept for the bundle's other members); FbUiDifficultySettings {settingValues
// keen::FbUiDifficultyOptionValues +0}, the options 12 bytes apart in the game's order, each {isAvailable bool +0, steps
// BlobArray<keen::float> +4} (keen::float a typedef of float32, as in the game). The steps of every option lie behind the root,
// option by option. The map menu (0.2.0-dev.32.2 mapZoom): keen::FbUiMenu at bundle +0x80, its map keen::FbUiAdventureMap at +0, its
// zoomConfigs (BlobArray<keen::FbUiMapZoomConfig>, 28-byte elements {zoomScale float32 +0, three isoline configs {thickness, alpha}
// +4}) at map +0x1a8 (the game's own offset there), the shipped 16, 8, 4, 2, 0.7 behind the steps, each level's isolines 1.0 + level.
// The start-up sequence (0.2.0-dev.32.2 intro): keen::FbUiPreGame at bundle +0, its startUpSequence keen::FbUiStartUpLogoSequence at
// +0 in the game's own layout (logoFadeDuration +0, logoIdleDuration +8, postLogoDelay +104, mainMenuFadeInDuration +112, each a
// keen::Time of signed nanoseconds), the shipped 1.6, 1.5, 0.6 and 1.75 s.
const char* const kUiOptions[29] = {"enemyDamage", "enemyHealth", "enemyStamina", "enemyPerceptionRange", "enemyAttackFrequency",
                                    "bossHealth", "bossDamage", "miningXp", "questXp", "combatXp", "playerHealth", "playerStamina",
                                    "playerMana", "playerDivingTime", "shroudTime", "durability", "dayTime", "nightTime", "foodDuration",
                                    "productionTime", "plantGrowTime", "weaponUpgradeCost", "perkUpgradeRecyclingFactor",
                                    "worldRefreshTime", "miningDamage", "dropAmount", "starvingTime", "bodyHeat", "flameLevelFogRemoval"};
constexpr size_t kUiDifficulty = 0x230, kUiRoot = 0x3a0, kUiMenu = 0x80, kUiZoom = kUiMenu + 0x1a8;
const float kUiZoomScales[5] = {16, 8, 4, 2, 0.7f};
// option i's steps: enemyDamage the shipped .25 .. 2.5, the day length the shipped minutes, the others i + 1, i + 2, i + 3
std::vector<float> ui_steps(size_t i) {
    if (i == 0) return {0.25f, 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 1.75f, 2.0f, 2.5f};
    if (i == 16) return {2, 4, 8, 12, 20, 30, 45, 60};
    return {float(i + 1), float(i + 2), float(i + 3)};
}
void ui_bundle_types() {
    using namespace kc::gd;
    static TType b, f32, flt, steps, value, values, settings, bundle, iso, isos, zoom, zooms, map, menu, s64, time, logos, pregame;
    static bool made = false;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    if (!made) {
        made = true;
        b.name = b.brief = "keen::bool", b.kind = K_BOOL, b.size = 1;
        f32.name = f32.brief = "keen::float32", f32.kind = K_F32, f32.size = 4;
        flt.name = "keen::float", flt.brief = "float", flt.kind = K_TYPEDEF, flt.size = 4, flt.inner_rec = rec(f32);
        steps.name = steps.brief = "keen::BlobArray<keen::float>", steps.kind = K_BLOBARRAY, steps.size = 8, steps.inner_rec = rec(flt);
        value.name = "keen::FbUiDifficultyOptionValue", value.brief = "FbUiDifficultyOptionValue", value.kind = K_STRUCT, value.size = 12;
        value.fields = {{"isAvailable", rec(b), 0}, {"steps", rec(steps), 4}};
        values.name = "keen::FbUiDifficultyOptionValues", values.brief = "FbUiDifficultyOptionValues", values.kind = K_STRUCT, values.size = 0x168;
        for (size_t i = 0; i < 29; ++i) values.fields.push_back({kUiOptions[i], rec(value), static_cast<uint32_t>(12 * i)});
        values.fields.push_back({"tombstoneMode", rec(b), 348});
        settings.name = "keen::FbUiDifficultySettings", settings.brief = "FbUiDifficultySettings", settings.kind = K_STRUCT, settings.size = 0x168;
        settings.fields = {{"settingValues", rec(values), 0}};
        iso.name = "keen::FbUiMapIsolineConfig", iso.brief = "FbUiMapIsolineConfig", iso.kind = K_STRUCT, iso.size = 8;
        iso.fields = {{"thickness", rec(f32), 0}, {"alpha", rec(f32), 4}};
        isos.name = isos.brief = "keen::StaticArray<keen::FbUiMapIsolineConfig,3>", isos.kind = K_ARRAY, isos.size = 24, isos.count = 3, isos.inner_rec = rec(iso);
        zoom.name = "keen::FbUiMapZoomConfig", zoom.brief = "FbUiMapZoomConfig", zoom.kind = K_STRUCT, zoom.size = 28;
        zoom.fields = {{"zoomScale", rec(f32), 0}, {"isolineConfigs", rec(isos), 4}};
        zooms.name = zooms.brief = "keen::BlobArray<keen::FbUiMapZoomConfig>", zooms.kind = K_BLOBARRAY, zooms.size = 8, zooms.inner_rec = rec(zoom);
        map.name = "keen::FbUiAdventureMap", map.brief = "FbUiAdventureMap", map.kind = K_STRUCT, map.size = 0x1b0;
        map.fields = {{"zoomConfigs", rec(zooms), 0x1a8}};
        menu.name = "keen::FbUiMenu", menu.brief = "FbUiMenu", menu.kind = K_STRUCT, menu.size = 0x1b0;
        menu.fields = {{"map", rec(map), 0}};
        s64.name = s64.brief = "keen::sint64", s64.kind = K_S64, s64.size = 8;
        time.name = "keen::Time", time.brief = "Time", time.kind = K_STRUCT, time.size = 8, time.fields = {{"value", rec(s64), 0}};
        logos.name = "keen::FbUiStartUpLogoSequence", logos.brief = "FbUiStartUpLogoSequence", logos.kind = K_STRUCT, logos.size = 120;
        logos.fields = {{"logoFadeDuration", rec(time), 0}, {"logoIdleDuration", rec(time), 8}, {"postLogoDelay", rec(time), 104},
                        {"mainMenuFadeInDuration", rec(time), 112}};
        pregame.name = "keen::FbUiPreGame", pregame.brief = "FbUiPreGame", pregame.kind = K_STRUCT, pregame.size = 0x80;
        pregame.fields = {{"startUpSequence", rec(logos), 0}};
        bundle.name = "keen::FbUiBundle", bundle.brief = "FbUiBundle", bundle.kind = K_STRUCT, bundle.size = kUiRoot;
        bundle.fields = {{"preGame", rec(pregame), 0}, {"menu", rec(menu), static_cast<uint32_t>(kUiMenu)},
                         {"difficultySettings", rec(settings), static_cast<uint32_t>(kUiDifficulty)}};
    }
    named()[bundle.name] = &bundle;
}
// The bundle's bytes: the root, then each option's steps (the header's offset is relative to the header itself)
std::vector<uint8_t> ui_bundle_bytes() {
    std::vector<uint8_t> b(kUiRoot, 0);
    for (const auto& [at, ns] : std::vector<std::pair<size_t, int64_t>>{{0, 1600000000}, {8, 1500000000}, {104, 600000000}, {112, 1750000000}})
        std::memcpy(b.data() + at, &ns, 8);
    for (size_t i = 0; i < 29; ++i) {
        const size_t header = kUiDifficulty + 12 * i + 4, at = b.size();
        const std::vector<float> s = ui_steps(i);
        b[kUiDifficulty + 12 * i] = 1;  // isAvailable
        b.resize(at + 4 * s.size());
        std::memcpy(b.data() + at, s.data(), 4 * s.size());
        const int32_t rel = static_cast<int32_t>(at - header);
        const uint32_t n = static_cast<uint32_t>(s.size());
        std::memcpy(b.data() + header, &rel, 4), std::memcpy(b.data() + header + 4, &n, 4);
    }
    // the map's zoom levels, 4-aligned behind the steps
    b.resize((b.size() + 3) & ~size_t(3));
    const size_t zat = b.size();
    b.resize(zat + 5 * 28);
    for (size_t i = 0; i < 5; ++i) {
        std::memcpy(b.data() + zat + 28 * i, &kUiZoomScales[i], 4);
        for (size_t k = 0; k < 6; ++k) {
            const float iso = 1.0f + float(i) + 0.125f * float(k);
            std::memcpy(b.data() + zat + 28 * i + 4 + 4 * k, &iso, 4);
        }
    }
    const int32_t zrel = static_cast<int32_t>(zat - kUiZoom);
    const uint32_t zn = 5;
    std::memcpy(b.data() + kUiZoom, &zrel, 4), std::memcpy(b.data() + kUiZoom + 4, &zn, 4);
    return b;
}
// ---- the client's fog resource (keen::VolumetricFog3Resource, rlooks section 1) in the game's own layout (280 bytes): five fog
// materials {extinction +0, albedoColor +4, densityScale +8 of the base keen::VolumetricFog3Material, noiseBlend +12} in a static
// array at 0x30, the weather's extinctions at 0x80/0x84/0x88, the height fog's material at 0x8c and the two barrier materials
// {extinction +0, ...} at 0xe0 and 0xf8; the shipped values (decorative 0.1/0.3 ... trees 0.015/0.1)
constexpr size_t kFogSize = 280;
void fog_types() {
    using namespace kc::gd;
    static TType f32, flt, f3, u32, color, mat, blend, mats, barrier, fog;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    f32.name = f32.brief = "keen::float32", f32.kind = K_F32, f32.size = 4;
    flt.name = "keen::float", flt.brief = "float", flt.kind = K_TYPEDEF, flt.size = 4, flt.inner_rec = rec(f32);
    f3.name = "keen::float3", f3.brief = "float3", f3.kind = K_STRUCT, f3.size = 12;
    f3.fields = {{"x", rec(flt), 0}, {"y", rec(flt), 4}, {"z", rec(flt), 8}};
    u32.name = u32.brief = "keen::uint32", u32.kind = K_U32, u32.size = 4;
    color.name = "keen::Color", color.brief = "Color", color.kind = K_TYPEDEF, color.size = 4, color.inner_rec = rec(u32);
    mat.name = "keen::VolumetricFog3Material", mat.brief = "VolumetricFog3Material", mat.kind = K_STRUCT, mat.size = 12;
    mat.fields = {{"extinction", rec(flt), 0}, {"albedoColor", rec(color), 4}, {"densityScale", rec(flt), 8}};
    blend.name = "keen::VolumetricFog3MaterialWithNoiseBlend", blend.brief = "VolumetricFog3MaterialWithNoiseBlend", blend.kind = K_STRUCT, blend.size = 16;
    blend.inner_rec = rec(mat), blend.fields = mat.fields, blend.fields.push_back({"noiseBlend", rec(flt), 12});
    mats.name = mats.brief = "keen::StaticArray<keen::VolumetricFog3MaterialWithNoiseBlend,5>", mats.kind = K_ARRAY, mats.size = 80, mats.count = 5;
    mats.inner_rec = rec(blend);
    barrier.name = "keen::VolumetricFog3BarrierMaterial", barrier.brief = "VolumetricFog3BarrierMaterial", barrier.kind = K_STRUCT, barrier.size = 24;
    barrier.fields = {{"extinction", rec(flt), 0}, {"albedoColor", rec(color), 4}, {"scatterBoost", rec(flt), 8}};
    fog.name = "keen::VolumetricFog3Resource", fog.brief = "VolumetricFog3Resource", fog.kind = K_STRUCT, fog.size = kFogSize;
    fog.fields = {{"detailNoiseScale", rec(f3), 0x10}, {"detailNoiseMorphSpeed", rec(flt), 0x1c}, {"materials", rec(mats), 0x30},
                  {"rainExtinction", rec(flt), 0x80}, {"snowExtinction", rec(flt), 0x84}, {"blizzardExtinction", rec(flt), 0x88},
                  {"heightFogMaterial", rec(mat), 0x8c}, {"heightFogScaleHeight", rec(flt), 0xa4},
                  {"cloudDetailNoiseTiling", rec(flt), 0xc4}, {"cloudDetailNoiseWindScale", rec(flt), 0xc8},
                  {"cameraFadeOutScale", rec(flt), 0xd0}, {"cameraFadeOutEnd", rec(flt), 0xd4}, {"cameraFadeOutPower", rec(flt), 0xd8},
                  {"dangerousBarrierFogMaterial", rec(barrier), 0xe0}, {"deadlyBarrierFogMaterial", rec(barrier), 0xf8},
                  {"barrierDetailNoiseScale", rec(flt), 0x110}, {"barrierDetailNoiseMorphSpeed", rec(flt), 0x114}};
    named()[fog.name] = &fog;
}
std::vector<uint8_t> fog_bytes() {
    std::vector<uint8_t> b(kFogSize, 0);
    auto f = [&](size_t at, float v) { std::memcpy(b.data() + at, &v, 4); };
    const float ext[5] = {0.1f, 0.35f, 0.5f, 0.5f, 0.015f}, den[5] = {0.3f, 1.0f, 0.4f, 1.0f, 0.1f}, blend[5] = {0.5f, 0, 0, 1.0f, 0};
    for (size_t i = 0; i < 5; ++i) f(0x30 + 16 * i, ext[i]), f(0x38 + 16 * i, den[i]), f(0x3c + 16 * i, blend[i]), b[0x34 + 16 * i] = 0x7f;
    f(0x10, 0.025f), f(0x14, 0.03f), f(0x18, 0.025f), f(0x1c, 0.1f);
    f(0x80, 0.00095f), f(0x84, 0.0018f), f(0x88, 0.0018f), f(0x8c, 0.15f), f(0x94, 0.0012f), f(0xa4, 50.0f);
    f(0xc4, 250.0f), f(0xc8, 0.25f);
    f(0xd0, 0.95f), f(0xd4, 350.0f), f(0xd8, 1.5f);
    f(0xe0, 0.35f), f(0xf8, 0.5f), f(0x110, 0.05f), f(0x114, 0.3f);
    return b;
}
// ---- the client's map marker registry (keen::MapMarkerRegistryResource, rlooks section 1) in the game's own layout: a 24-byte root,
// its mapMarkers a keen::MapMarkerMap {entries +0, keys +8, values +16: BlobArray<keen::MapMarkerType>}, each type 80 bytes with
// markerId (keen::MapMarkerTypeId, a typedef of HashKey32 {value u32}) at +0x10 and isFastTravelDestination (bool) at +0x18. The
// kinds in `ids` order, each one's flag `fast`; the values array behind the root at 0x40.
void marker_types() {
    using namespace kc::gd;
    static TType b, u8, u32, f32, guid, key, kind, sorting, type, values, keys, entry, entries, map, res;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    b.name = b.brief = "keen::bool", b.kind = K_BOOL, b.size = 1;
    u8.name = u8.brief = "keen::uint8", u8.kind = K_U8, u8.size = 1;
    u32.name = u32.brief = "keen::uint32", u32.kind = K_U32, u32.size = 4;
    f32.name = f32.brief = "keen::float32", f32.kind = K_F32, f32.size = 4;
    guid.name = guid.brief = "keen::LocaTagReference", guid.kind = K_GUID, guid.size = 16;
    key.name = "keen::HashKey32", key.brief = "HashKey32", key.kind = K_STRUCT, key.size = 4, key.fields = {{"value", rec(u32), 0}};
    kind.name = "keen::MapMarkerTypeId", kind.brief = "MapMarkerTypeId", kind.kind = K_TYPEDEF, kind.size = 4, kind.inner_rec = rec(key);
    sorting.name = "keen::MarkerTypeSorting", sorting.brief = "MarkerTypeSorting", sorting.kind = K_ENUM, sorting.size = 1, sorting.inner_rec = rec(u8);
    sorting.en = std::make_shared<EnumInfo>();
    sorting.en->values = {{"None", 0}, {"FlameRelated", 1}, {"Dungeons", 2}, {"Locations", 3}, {"CustomMarker", 4}};
    type.name = "keen::MapMarkerType", type.brief = "MapMarkerType", type.kind = K_STRUCT, type.size = 80;
    type.fields = {{"typeName", rec(guid), 0}, {"markerId", rec(kind), 0x10}, {"sortingCategory", rec(sorting), 0x14}, {"isHighlightable", rec(b), 0x16},
                   {"canBeFiltered", rec(b), 0x17}, {"isFastTravelDestination", rec(b), 0x18}, {"isCustomMarkerType", rec(b), 0x19},
                   {"iconDisplaySize", rec(f32), 0x3c}};
    values.name = values.brief = "keen::BlobArray<keen::MapMarkerType>", values.kind = K_BLOBARRAY, values.size = 8, values.inner_rec = rec(type);
    keys.name = keys.brief = "keen::BlobArray<keen::MapMarkerTypeId>", keys.kind = K_BLOBARRAY, keys.size = 8, keys.inner_rec = rec(kind);
    entry.name = "keen::StaticHashMapEntry", entry.brief = "StaticHashMapEntry", entry.kind = K_STRUCT, entry.size = 8;
    entry.fields = {{"start", rec(u32), 0}, {"count", rec(u32), 4}};
    entries.name = entries.brief = "keen::BlobArray<keen::StaticHashMapEntry>", entries.kind = K_BLOBARRAY, entries.size = 8, entries.inner_rec = rec(entry);
    map.name = "keen::MapMarkerMap", map.brief = "MapMarkerMap", map.kind = K_STRUCT, map.size = 24;
    map.fields = {{"entries", rec(entries), 0}, {"keys", rec(keys), 8}, {"values", rec(values), 16}};
    res.name = "keen::MapMarkerRegistryResource", res.brief = "MapMarkerRegistryResource", res.kind = K_STRUCT, res.size = 24;
    res.fields = {{"mapMarkers", rec(map), 0}};
    named()[res.name] = &res;
}
std::vector<uint8_t> marker_bytes(const std::vector<std::pair<uint32_t, bool>>& kinds) {
    const size_t values = 0x40, keys = values + 80 * kinds.size();
    std::vector<uint8_t> b(keys + 4 * kinds.size(), 0);
    auto u32 = [&](size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); };
    u32(8, static_cast<uint32_t>(keys - 8)), u32(12, static_cast<uint32_t>(kinds.size()));
    u32(16, static_cast<uint32_t>(values - 16)), u32(20, static_cast<uint32_t>(kinds.size()));
    for (size_t i = 0; i < kinds.size(); ++i) {
        const size_t at = values + 80 * i;
        u32(at + 0x10, kinds[i].first);
        b[at + 0x14] = static_cast<uint8_t>(i % 4), b[at + 0x16] = 1, b[at + 0x17] = 1, b[at + 0x18] = kinds[i].second ? 1 : 0;
        const float size = 48.0f + float(i);
        std::memcpy(b.data() + at + 0x3c, &size, 4);
        u32(keys + 4 * i, kinds[i].first);
    }
    return b;
}

// True pre-optimization slow reference for parity testing: resolves via gd::resolve ONLY (never resolve_simple) and decodes
// leaves via gd::node_json + plain() ONLY (never leaf_plain, has, list_size, or member_variants).
static nlohmann::json slow_plain(const gjson& g) {
    switch (g.type()) {
        case gjson::value_t::object: {
            nlohmann::json o = nlohmann::json::object();
            for (auto it = g.begin(); it != g.end(); ++it) o[it.key()] = slow_plain(it.value());
            return o;
        }
        case gjson::value_t::array: {
            nlohmann::json a = nlohmann::json::array();
            for (const auto& x : g) a.push_back(slow_plain(x));
            return a;
        }
        case gjson::value_t::string: return g.get<std::string>();
        case gjson::value_t::boolean: return g.get<bool>();
        case gjson::value_t::number_integer: return g.get<int64_t>();
        case gjson::value_t::number_unsigned: return g.get<uint64_t>();
        case gjson::value_t::number_float: return g.get<double>();
        default: return nullptr;
    }
}
static bool slow_contains(const rbytes::Node& root, uintptr_t address, size_t count) {
    return root.size == 0 || (address >= root.begin && address - root.begin <= root.size && count <= root.size - (address - root.begin));
}
static nlohmann::json slow_json_of(const gd::Node& n, int depth, const rbytes::Node& root, bool typed);
static nlohmann::json slow_typed_object(const gd::Node& n, int depth, const rbytes::Node& root) {
    const gd::TType* t = n.t ? n.t->resolved() : nullptr;
    if (!t || t->kind != gd::K_STRUCT || !slow_contains(root, n.addr, t->size) || depth <= 0) return nullptr;
    if (t->name == "keen::impact::Configurations") {
        nlohmann::json o = slow_json_of(gd::Node{t, n.addr}, depth, root, true);
        o["$type"] = t->name;
        return o;
    }
    nlohmann::json o = nlohmann::json::object();
    for (const gd::TField& f : t->fields) o[f.name] = slow_json_of(gd::Node{f.type(), n.addr + f.offset}, depth - 1, root, true);
    o["$type"] = t->name;
    return o;
}
static nlohmann::json slow_json_of(const gd::Node& n, int depth, const rbytes::Node& root, bool typed) {
    const gd::TType* t = n.t ? n.t->resolved() : nullptr;
    if (!t || !slow_contains(root, n.addr, t->size)) return nullptr;
    if (typed && t->kind == gd::K_BLOBVAR) {
        uint32_t hash = 0, size = 0;
        uintptr_t data = 0;
        const gd::TType* vt = gd::blob_variant(n.addr, &hash, &data, &size) && hash ? gd::type_hash(hash) : nullptr;
        const gd::TType* vr = vt ? vt->resolved() : nullptr;
        if (!vr || vr->kind != gd::K_STRUCT || !data) return nullptr;
        return slow_typed_object(gd::Node{vr, data}, depth - 1, root);
    }
    Field leaf;
    if (t->kind != gd::K_BLOBVAR && gd::leaf_of(n.t, &leaf)) return slow_plain(gd::node_json(n, depth));
    if (t->kind == gd::K_ARRAY || t->kind == gd::K_BLOBARRAY) {
        const gd::TType* el = t->inner() ? t->inner()->resolved() : nullptr;
        if (!el || !el->size) return nullptr;
        uintptr_t data = n.addr;
        uint32_t count = t->count;
        if (t->kind == gd::K_BLOBARRAY && !gd::blob_array(n.addr, &data, &count)) return nullptr;
        if (count > 65536 || (count && (!data || count > SIZE_MAX / el->size || !slow_contains(root, data, static_cast<size_t>(count) * el->size))))
            return nullptr;
        if (el->kind != gd::K_U8 && depth <= 0) return nullptr;
        nlohmann::json a = nlohmann::json::array();
        if (el->kind == gd::K_U8) {
            std::vector<uint8_t> bytes(count);
            if (count && !gd::read_resource_bytes(data, bytes.data(), count)) return nullptr;
            for (uint8_t byte : bytes) a.push_back(byte);
            return a;
        }
        for (uint32_t i = 0; i < count; ++i)
            a.push_back(slow_json_of(gd::Node{el, data + static_cast<size_t>(i) * el->size}, depth - 1, root, typed));
        return a;
    }
    if (t->kind == gd::K_STRUCT && t->name == "keen::impact::Configurations") {
        nlohmann::json o = nlohmann::json::object();
        const std::vector<gd::ConfigAt> all = gd::configs_at(gd::Node{t, n.addr});
        std::map<uint32_t, size_t> last;
        for (size_t i = 0; i < all.size(); ++i) last[all[i].id] = i;
        for (size_t i = 0; i < all.size(); ++i) {
            const gd::ConfigAt& c = all[i];
            if (last[c.id] != i) continue;
            char key[16];
            std::snprintf(key, sizeof key, "0x%08x", static_cast<unsigned>(c.id));
            const gd::TField* vf = c.node.t->field("value");
            nlohmann::json cell = {{"$config", c.brief}};
            if (c.scaled) {
                nlohmann::json v = nlohmann::json::object();
                for (const char* k : {"value", "scaleFactor", "function", "source"})
                    if (const gd::TField* sf = c.node.t->field(k)) v[k] = slow_plain(gd::node_json(gd::Node{sf->type(), c.node.addr + sf->offset}, depth - 1));
                cell["value"] = std::move(v), cell["$scaled"] = true;
            } else {
                cell["value"] = vf ? slow_plain(gd::node_json(gd::Node{vf->type(), c.node.addr + vf->offset}, depth - 1)) : nlohmann::json();
                const gd::TType* vt = vf && vf->type() ? vf->type()->resolved() : nullptr;
                if (vt && vt->kind == gd::K_ENUM && vt->en) {
                    nlohmann::json names = nlohmann::json::array();
                    for (const auto& [name, value] : vt->en->values) names.push_back(name);
                    cell["$values"] = std::move(names);
                }
            }
            o[key] = std::move(cell);
        }
        return o;
    }
    if (t->kind == gd::K_STRUCT) {
        if (depth <= 0) return nullptr;
        nlohmann::json o = nlohmann::json::object();
        for (const gd::TField& f : t->fields) o[f.name] = slow_json_of(gd::Node{f.type(), n.addr + f.offset}, depth - 1, root, typed);
        return o;
    }
    return slow_plain(gd::node_json(n, depth));
}
bool slow_member(const rbytes::Node& at, const std::string& path, nlohmann::json* out, std::string* why, bool typed) {
    constexpr int kSlowDepth = 24;
    if (path.empty()) return *out = slow_json_of(gd::Node{static_cast<const gd::TType*>(at.type), at.addr}, kSlowDepth, at, typed), true;
    std::vector<gd::Resolved> rs;
    std::string err;
    if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, gd::Node{static_cast<const gd::TType*>(at.type), at.addr}, path, &rs, &err) || rs.empty())
        return *why = err.empty() ? path + ": nothing there" : err, false;
    if (rs.size() == 1) return *out = slow_json_of(rs[0].node, kSlowDepth, at, typed), true;
    nlohmann::json a = nlohmann::json::array();
    for (const gd::Resolved& r : rs) a.push_back(slow_json_of(r.node, kSlowDepth, at, typed));
    *out = std::move(a);
    return true;
}

// Edge-case types: signed/unsigned ints, f32/f64 (for NaN/Inf/negatives), keen::Time, enum, flags bitmask, BlobString,
// empty BlobArray, BlobOptional, and a 28-level deep nested struct exceeding kDepth (24).
void edge_types() {
    using namespace kc::gd;
    static TType b, u8, s8, s16, s32, s64, u64, f32, f64, tm, en, bm, str, arr, opt, opt_val, root;
    static TType deep[28];
    static bool made = false;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    if (!made) {
        made = true;
        b.name = b.brief = "bool", b.kind = K_BOOL, b.size = 1;
        u8.name = u8.brief = "uint8", u8.kind = K_U8, u8.size = 1;
        s8.name = s8.brief = "sint8", s8.kind = K_S8, s8.size = 1;
        s16.name = s16.brief = "sint16", s16.kind = K_S16, s16.size = 2;
        s32.name = s32.brief = "sint32", s32.kind = K_S32, s32.size = 4;
        s64.name = s64.brief = "sint64", s64.kind = K_S64, s64.size = 8;
        u64.name = u64.brief = "uint64", u64.kind = K_U64, u64.size = 8;
        f32.name = f32.brief = "float32", f32.kind = K_F32, f32.size = 4;
        f64.name = f64.brief = "float64", f64.kind = K_F64, f64.size = 8;
        tm.name = "keen::Time", tm.brief = "Time", tm.kind = K_STRUCT, tm.size = 8, tm.fields = {{"value", rec(s64), 0}};
        en.name = "test::Mood", en.brief = "Mood", en.kind = K_ENUM, en.size = 1, en.inner_rec = rec(s8);
        en.en = std::make_shared<EnumInfo>();
        en.en->values = {{"Sad", -1}, {"Calm", 0}, {"Bold", 2}};
        bm.name = "test::Flags8", bm.brief = "Flags8", bm.kind = K_BM8, bm.size = 1, bm.inner_rec = rec(en);
        bm.en = std::make_shared<EnumInfo>();
        bm.en->values = {{"Alpha", 0}, {"Beta", 2}, {"Gamma", 5}};
        str.name = str.brief = "keen::BlobString", str.kind = K_BLOBSTRING, str.size = 8;
        arr.name = arr.brief = "keen::BlobArray<sint32>", arr.kind = K_BLOBARRAY, arr.size = 8, arr.inner_rec = rec(s32);
        opt_val.name = "test::OptVal", opt_val.brief = "OptVal", opt_val.kind = K_STRUCT, opt_val.size = 4, opt_val.fields = {{"n", rec(s32), 0}};
        opt.name = opt.brief = "keen::BlobOptional<test::OptVal>", opt.kind = K_BLOBOPT, opt.size = 4, opt.inner_rec = rec(opt_val);
        deep[27].name = "test::Deep27", deep[27].brief = "Deep27", deep[27].kind = K_STRUCT, deep[27].size = 12;
        deep[27].fields = {{"leaf", rec(s32), 0}, {"text", rec(str), 4}};
        for (int i = 26; i >= 0; --i) {
            deep[i].name = "test::Deep" + std::to_string(i);
            deep[i].brief = "Deep" + std::to_string(i);
            deep[i].kind = K_STRUCT;
            deep[i].size = 12;
            deep[i].fields = {{"next", rec(deep[i + 1]), 0}};
        }
        root.name = "test::EdgeBag", root.brief = "EdgeBag", root.kind = K_STRUCT, root.size = 88;
        root.fields = {{"b", rec(b), 0},     {"s8", rec(s8), 1},   {"s16", rec(s16), 2}, {"s32", rec(s32), 4},
                       {"s64", rec(s64), 8}, {"u64", rec(u64), 16}, {"f32", rec(f32), 24}, {"f64", rec(f64), 32},
                       {"t", rec(tm), 40},   {"mood", rec(en), 48}, {"flags", rec(bm), 49}, {"text", rec(str), 52},
                       {"emptyArr", rec(arr), 60}, {"opt", rec(opt), 68}, {"deep", rec(deep[0]), 72}};
    }
    named()[root.name] = &root;
}
}  // namespace rbtest
}  // namespace kc

