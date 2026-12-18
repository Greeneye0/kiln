// SPDX-License-Identifier: MIT
// kiln.spawn's loot node (loot_node.h; since 0.2.0-dev.33.17): the layout from a fake kiln.types shaped like the
// reflection of server 27235125 / client 27410447 (RandomLootContainer 12 bytes, parentNodeId +4 of typedef
// keen::LootContainerId -> keen::HashKey32; SceneLootNodeId 4 bytes, id +0), the game's node rule (SceneLootNodeId.id,
// else parentNodeId), which entities lend their node (a placed spawner or what a spawner made; never a chest: review
// 33.17, the world's special items), the nearest pick, the bytes the game's spawners pass, and the per-world cache. Host
// only: no game.
// The spawn path itself (the component reaching the engine's create) is in gate_spawn_test.cpp. Run by tests/run.sh.
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <string>
#include <string_view>
#include <vector>

#include "loot_node.h"

namespace {
int checks = 0, failures = 0;
void check(bool ok, const std::string& what) {
    ++checks;
    if (!ok) ++failures;
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what.c_str());
}

// ---- a fake kiln.types with typedefs ----
struct Field { const char* name; const char* type; uint64_t offset; };
struct Type { const char* qname; uint8_t kind; uint32_t size; uint32_t hash; const char* inner; std::vector<Field> fields; };
const std::vector<Type> kReal = {
    {"keen::ecs::RandomLootContainer", KILN_TYPE_STRUCT, 12, 0x061dda01u, nullptr,
     {{"spawnedLootVersion", "keen::uint32", 0}, {"parentNodeId", "keen::LootContainerId", 4},
      {"defaultLabelsId", "keen::LootContainerId", 8}}},
    {"keen::ecs::SceneLootNodeId", KILN_TYPE_STRUCT, 4, 0x688d481au, nullptr, {{"id", "keen::LootContainerId", 0}}},
    {"keen::LootContainerId", KILN_TYPE_TYPEDEF, 4, 0x439dcdfau, "keen::HashKey32", {}},
    {"keen::HashKey32", KILN_TYPE_U32, 4, 0, nullptr, {}},
    {"keen::uint32", KILN_TYPE_U32, 4, 0, nullptr, {}},
};
// a build where parentNodeId is 8 bytes wide: refused (the value Kiln writes is 4 bytes)
const std::vector<Type> kWide = {
    {"keen::ecs::RandomLootContainer", KILN_TYPE_STRUCT, 16, 0x061dda01u, nullptr,
     {{"spawnedLootVersion", "keen::uint32", 0}, {"parentNodeId", "keen::uint64", 8}}},
    {"keen::ecs::SceneLootNodeId", KILN_TYPE_STRUCT, 4, 0x688d481au, nullptr, {{"id", "keen::uint32", 0}}},
    {"keen::uint32", KILN_TYPE_U32, 4, 0, nullptr, {}},
    {"keen::uint64", KILN_TYPE_U64, 8, 0, nullptr, {}},
};
// a build whose SceneLootNodeId is missing
const std::vector<Type> kNoScene = {kReal[0], kReal[2], kReal[3], kReal[4]};
const std::vector<Type>* g_build = &kReal;

const KilnType* find(std::string_view q) {
    for (const Type& t : *g_build)
        if (q == t.qname) return reinterpret_cast<const KilnType*>(&t);
    return nullptr;
}
const KilnType* KILN_CALL by_name(KilnStr n) { return find(std::string_view(n.ptr, n.len)); }
KilnResult KILN_CALL info(const KilnType* ty, KilnTypeInfo* out) {
    const auto* t = reinterpret_cast<const Type*>(ty);
    out->kind = t->kind;
    out->type_size = t->size;
    out->hash = t->hash;
    out->field_count = static_cast<uint32_t>(t->fields.size());
    out->qualified_name = KilnStr{t->qname, std::strlen(t->qname)};
    out->inner = t->inner ? find(t->inner) : nullptr;
    return KILN_OK;
}
KilnResult KILN_CALL field(const KilnType* ty, uint32_t i, KilnTypeField* out) {
    const auto* t = reinterpret_cast<const Type*>(ty);
    if (i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    out->name = KilnStr{t->fields[i].name, std::strlen(t->fields[i].name)};
    out->type = find(t->fields[i].type);
    out->offset = t->fields[i].offset;
    return out->type ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnTypesApi make_types() {
    KilnTypesApi a{};
    a.header.size = sizeof a;
    a.header.version = KILN_TYPES_VERSION;
    a.type_by_name = &by_name;
    a.type_info = &info;
    a.type_field = &field;
    return a;
}
const KilnTypesApi kTypes = make_types();

using namespace kspawn::loot;

void test_resolve() {
    Layout L;
    std::string why;
    g_build = &kReal;
    check(resolve(&kTypes, &L, &why) && L.ok(), "the build's layout resolves through the typedef LootContainerId -> HashKey32");
    check(L.container_hash == 0x061dda01u && L.container_size == 12 && L.parent == 4,
          "RandomLootContainer 0x061dda01, 12 bytes, parentNodeId +4");
    check(L.scene_hash == 0x688d481au && L.scene_size == 4 && L.scene_id == 0, "SceneLootNodeId 0x688d481a, 4 bytes, id +0");

    g_build = &kWide;
    check(!resolve(&kTypes, &L, &why) && !L.ok() && !why.empty(), "an 8-byte parentNodeId is refused: " + why);
    g_build = &kNoScene;
    check(!resolve(&kTypes, &L, &why) && !L.ok(), "a build without SceneLootNodeId is refused");
    check(!resolve(nullptr, &L, &why) && why == "kiln.types is not loaded", "no kiln.types: refused, said why");
    g_build = &kReal;
}

Layout real() {
    Layout L;
    g_build = &kReal;
    resolve(&kTypes, &L, nullptr);
    return L;
}

void test_node_of() {
    const Layout L = real();
    const uint8_t cont[12] = {1, 0, 0, 0, 0xd4, 0x6a, 0x02, 0, 9, 9, 9, 9};  // version 1, parent 0x00026ad4, labels
    const uint32_t scene = 0x11111, zero = 0;
    check(node_of(L, &scene, 4, cont, 12) == 0x11111u, "SceneLootNodeId.id comes first (random_loot_on_interaction 0x1ab79e)");
    check(node_of(L, nullptr, 0, cont, 12) == 0x26ad4u, "else RandomLootContainer.parentNodeId");
    check(node_of(L, &zero, 4, cont, 12) == 0x26ad4u, "a SceneLootNodeId of 0 falls through to parentNodeId");
    check(node_of(L, nullptr, 0, nullptr, 0) == 0, "neither: 0");
    check(node_of(L, &scene, 8, cont, 16) == 0, "components of another size than the build's are not read");
}

constexpr uint32_t fnv(const char* s) {
    uint32_t h = 0x811c9dc5u;
    while (*s) h = (h ^ static_cast<uint8_t>(*s++)) * 0x01000193u;
    return h;
}
static_assert(kSpawnerHashes[0] == fnv("keen::ecs::DynamicRandomSpawner") && kSpawnerHashes[1] == fnv("keen::ecs::TriggerSpawner") &&
              kSpawnerHashes[2] == fnv("keen::ecs::DynamicWhiteboxRandomSpawner"));

void test_lent_node() {
    const Layout L = real();
    const uint8_t made[12] = {1, 0, 0, 0, 0xd4, 0x6a, 0x02, 0, 9, 9, 9, 9};  // a spawner's creature: parent 0x00026ad4
    const uint8_t own[12] = {0, 0, 0, 0, 0x11, 0x11, 0x01, 0, 0, 0, 0, 0};   // a corpse transform_to_loot gave its own node
    const uint8_t none[12] = {};
    const uint32_t scene = 0x22222, zero = 0;
    check(lent_node(L, &scene, 4, nullptr, 0, true) == 0x22222u, "a placed spawner lends its SceneLootNodeId (what its creatures get)");
    check(lent_node(L, nullptr, 0, made, 12, false) == 0x26ad4u, "a creature a spawner made lends its parentNodeId");
    check(lent_node(L, &scene, 4, nullptr, 0, false) == 0, "a chest's SceneLootNodeId is never lent (its special items would be copied)");
    check(lent_node(L, &scene, 4, own, 12, false) == 0,
          "nor a placed creature's or its corpse's (SceneLootNodeId, RandomLootContainer with the same node)");
    check(lent_node(L, nullptr, 0, none, 12, false) == 0, "a creature with node 0 lends none");
    check(lent_node(L, &zero, 4, nullptr, 0, true) == 0, "a spawner whose node is 0 lends none");
    check(lent_node(L, nullptr, 0, made, 12, true) == 0, "a spawner without a SceneLootNodeId lends none");
    check(lent_node(L, &scene, 8, nullptr, 0, true) == 0 && lent_node(L, nullptr, 0, made, 16, false) == 0,
          "components of another size than the build's are not read");
    check(is_spawner_hash(0xc7555611u) && is_spawner_hash(0x2c8e0433u) && is_spawner_hash(0xb14988abu) &&
              !is_spawner_hash(0x688d481au) && !is_spawner_hash(0x061dda01u),
          "the spawners' own components (DynamicRandomSpawner, TriggerSpawner, DynamicWhiteboxRandomSpawner) mark a spawner");
}

void test_nearest() {
    const std::vector<Candidate> c = {
        {12, 20, 30, 0x26ad4},    // a natural hound 2 m away
        {10, 20, 30, 0},          // node 0 never counts, even at distance 0
        {100, 20, 30, 0x11111},   // a spawner 90 m away
        {400, 20, 30, 0x22222},   // another spawner 390 m away
    };
    check(nearest(c.data(), c.size(), 10, 20, 30, kRadius) == 0x26ad4u, "the nearest node wins; node 0 is skipped");
    check(nearest(c.data(), c.size(), 100, 20, 31, kRadius) == 0x11111u, "another spot: its own nearest");
    check(nearest(c.data(), c.size(), 1000, 20, 30, kRadius) == 0, "none within 256 m: 0 (the spawn goes as before)");
    check(nearest(c.data(), c.size(), 400 + 256, 20, 30, kRadius) == 0x22222u, "exactly at the radius counts");
    check(nearest(nullptr, 0, 0, 0, 0, kRadius) == 0, "an empty world: 0");
    const std::vector<Candidate> tie = {{0, 0, 5, 0x500}, {0, 0, -5, 0x300}, {5, 0, 0, 0x400}};
    check(nearest(tie.data(), tie.size(), 0, 0, 0, kRadius) == 0x300u, "equal distances: the smaller node, whatever the order");
    const double nan = std::numeric_limits<double>::quiet_NaN();
    const std::vector<Candidate> bad = {{nan, 0, 0, 0x777}, {3, 0, 0, 0x888}};
    check(nearest(bad.data(), bad.size(), 0, 0, 0, kRadius) == 0x888u, "a candidate with a NaN position is skipped");
    check(nearest(bad.data(), bad.size(), nan, 0, 0, kRadius) == 0, "a NaN spot picks nothing");
}

void test_fill_and_caller() {
    const Layout L = real();
    uint8_t buf[64];
    std::memset(buf, 0xcc, sizeof buf);
    fill(L, buf, 0x00026ad4u);
    const uint8_t want[12] = {0, 0, 0, 0, 0xd4, 0x6a, 0x02, 0, 0, 0, 0, 0};
    check(std::memcmp(buf, want, 12) == 0 && buf[12] == 0xcc,
          "the value is {spawnedLootVersion 0, parentNodeId node, defaultLabelsId 0}, as the game's spawners pass (0xec400)");

    const uint32_t v = 7;
    const KilnSpawnComponent faction{0xa1f30f21u, 0, &v, 4};
    const KilnSpawnComponent cont{0x061dda01u, 0, buf, 12};
    const KilnSpawnComponent scene{0x688d481au, 0, &v, 4};
    check(!caller_sets(L, nullptr, 0) && !caller_sets(L, &faction, 1), "other components leave the node to Kiln");
    const KilnSpawnComponent a[2] = {faction, cont}, b[2] = {scene, faction};
    check(caller_sets(L, a, 2) && caller_sets(L, b, 2), "the caller's RandomLootContainer or SceneLootNodeId wins");
}

void test_area() {
    Area a;
    check(!a.fresh(1, 100.0), "a new area is not fresh");
    a.begin(1, 100.0);
    check(!a.fresh(1, 100.0), "begun but not marked valid: not fresh (a failed read is not kept)");
    a.valid = true;
    check(a.fresh(1, 100.0) && a.fresh(1, 104.9), "reused within 5 s");
    check(!a.fresh(1, 105.0) && !a.fresh(2, 101.0) && !a.fresh(1, 99.0),
          "read again after 5 s, in another world, or if the clock went back");
    a.nodes.push_back({0, 0, 0, 1});
    a.begin(2, 200.0);
    check(a.nodes.empty() && a.session == 2 && !a.valid, "begin drops the last read");
}
}  // namespace

int main() {
    test_resolve();
    test_node_of();
    test_lent_node();
    test_nearest();
    test_fill_and_caller();
    test_area();
    std::printf("loot_node_test: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
