// SPDX-License-Identifier: MIT
// The loot node of what kiln.spawn makes (since 0.2.0-dev.33.17; HadToRegister's report 12-18: champion pack adds spawned
// through kiln.spawn showed "E Loot" and could not be looted).
//
// A creature's random loot is rolled from a loot node: the place whose table (`SceneRandomLootResource.lootContainer`,
// docs/re/content.md 8.4c) picks the tier group. The fill (random_loot_on_interaction, server f0d824be 0x1ab520) takes
// `SceneLootNodeId.id` when the entity has one, else `RandomLootContainer.parentNodeId` (0x1ab79e..0x1ab7ab). A node of
// 0 fills nothing (lab kiln#244: a Kiln-spawned Enemy_Fogger_Ranger01, parentNodeId 0, filled nothing; with a world node
// written before the open it filled), so the corpse stays an empty container whose offer the game turns off
// (remove_interaction_on_empty_inventory 0xa8f80) while the client still shows the prompt.
//
// The game's own spawners hand their node to what they spawn: random_spawner's executor (0xe7630 -> 0xec290) reads the
// spawner's SceneLootNodeId (0xec3f2..0xec41d) and spawns the creature with RandomLootContainer {spawnedLootVersion 0,
// parentNodeId = that node, defaultLabelsId 0} (pushed at 0xec927); trigger_spawner, multi_trigger_box_spawner and
// whitebox_random_spawner do the same through 0xe2b80 (0xe2d7a); a creature's own spawns copy its node (actor spawn
// builder 0x423e0). kiln.spawn has no spawner, so it gives the same component with the node the game itself hands to
// creatures nearby: that of the nearest loaded placed spawner, or of the nearest entity a spawner or creature made (its
// RandomLootContainer.parentNodeId). Only for templates that roll random loot (RandomLoot and RandomLootContainer both in
// the template; the labels then come from RandomLoot, so defaultLabelsId 0 is the spawners' own value), and never when
// the caller passes RandomLootContainer or SceneLootNodeId itself (SpawnOptions.Components: the mod's value wins, as for
// every component).
//
// Never the node of a chest or other placed entity (review, 33.17): the node also carries the world's special items.
// The loot system deals each SceneRandomLootResource.specialItems entry (660 on server 27410843, `amount` copies over
// its lootContainerCandidates: 10,704 of the 62,156 nodes) to random candidate nodes as its area loads (server f0d824be
// 0x16aae0..0x16adbc: per copy the node's ImportantLootContainerFillInfo gets the item and the node's loot version goes
// up), and every container that carries such a node places those items when it fills (0x16ae30: 0x16ae81..0x16afd8;
// the single-slot roll 0x16d0f5 too); nothing clears them. A chest's node is a one-off container's, so each corpse that
// borrowed it would get another copy of the chest's special items. A spawner's node already goes to every creature the
// spawner makes (and random_spawner checks whether its node holds special items, 0x104c12), so a kiln.spawn creature
// that takes it is one more of those.
//
// Pure: no game calls. spawn.cpp reads the world (kiln.world find, component, position) and the reflection (kiln.types).
#pragma once
#include <cmath>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

#include "pickup.h"  // pickup::detail::strip / field: a struct's field through kiln.types
#include "services/kiln_spawn.h"
#include "services/kiln_types.h"

namespace kspawn::loot {

constexpr double kRadius = 256.0;  // metres: farther than that, no node (the spawn goes as before)
constexpr double kTtl = 5.0;       // seconds a read of the world's nodes is reused (one read per pack, not per add)

// The two components on this build, from the reflection (layouts on server 27235125 and client 27410447:
// RandomLootContainer 12 bytes {spawnedLootVersion u32 +0, parentNodeId LootContainerId +4, defaultLabelsId +8};
// SceneLootNodeId 4 bytes {id LootContainerId +0}; LootContainerId = HashKey32, 4 bytes).
struct Layout {
    uint32_t container_hash = 0, container_size = 0;  // keen::ecs::RandomLootContainer
    int64_t parent = -1;                               // its parentNodeId
    uint32_t scene_hash = 0, scene_size = 0;           // keen::ecs::SceneLootNodeId
    int64_t scene_id = -1;                             // its id
    bool ok() const {
        return container_hash && container_size && container_size <= 64 && parent >= 0 && parent + 4 <= container_size &&
               scene_hash && scene_size && scene_size <= 64 && scene_id >= 0 && scene_id + 4 <= scene_size;
    }
};

namespace detail {
// A component struct and one 4-byte field of it.
inline bool component(const KilnTypesApi* t, const char* qname, const char* fname, uint32_t* hash, uint32_t* size,
                      int64_t* off) {
    const KilnType* ty = t->type_by_name(KilnStr{qname, std::strlen(qname)});
    KilnTypeInfo ti{};
    ty = ty ? pickup::detail::strip(t, ty, &ti) : nullptr;
    if (!ty || ti.kind != KILN_TYPE_STRUCT || !ti.type_size || !ti.hash) return false;
    uint64_t o = 0;
    uint32_t n = 0;
    if (!pickup::detail::field(t, ty, fname, &o, &n) || n != 4 || o + 4 > ti.type_size) return false;
    *hash = ti.hash;
    *size = ti.type_size;
    *off = static_cast<int64_t>(o);
    return true;
}
}  // namespace detail

// False (with why) when kiln.types is missing or this build's reflection lacks either component or field.
inline bool resolve(const KilnTypesApi* t, Layout* out, std::string* why) {
    *out = Layout{};
    if (!t || !t->type_by_name || !t->type_info || !t->type_field) {
        if (why) *why = "kiln.types is not loaded";
        return false;
    }
    Layout L;
    if (!detail::component(t, "keen::ecs::RandomLootContainer", "parentNodeId", &L.container_hash, &L.container_size, &L.parent) ||
        !detail::component(t, "keen::ecs::SceneLootNodeId", "id", &L.scene_hash, &L.scene_size, &L.scene_id) || !L.ok()) {
        if (why)
            *why = "this game build's reflection lacks keen::ecs::RandomLootContainer { parentNodeId } or "
                   "keen::ecs::SceneLootNodeId { id } (4-byte fields)";
        return false;
    }
    *out = L;
    return true;
}

// The node the game's fill uses for an entity: SceneLootNodeId.id when it has one that is not 0, else
// RandomLootContainer.parentNodeId; 0 = none. A component of another size than the build's is not read.
inline uint32_t node_of(const Layout& L, const void* scene, uint32_t scene_size, const void* container,
                        uint32_t container_size) {
    uint32_t v = 0;
    if (scene && scene_size == L.scene_size) {
        std::memcpy(&v, static_cast<const uint8_t*>(scene) + L.scene_id, 4);
        if (v) return v;
    }
    if (container && container_size == L.container_size) {
        std::memcpy(&v, static_cast<const uint8_t*>(container) + L.parent, 4);
        return v;
    }
    return 0;
}

// The per-entity components the game's spawners write (FNV-1a 32 of the names, as the reflection hashes them; on server
// f0d824be and 27410843 and client 27410447): random_spawner's DynamicRandomSpawner, trigger_spawner's TriggerSpawner and
// whitebox_random_spawner's DynamicWhiteboxRandomSpawner; each of those programs reads the spawner's own SceneLootNodeId
// (sigdb/programs). An entity with one of them and a SceneLootNodeId is a placed spawner.
constexpr uint32_t kSpawnerHashes[] = {0xc7555611u /* DynamicRandomSpawner */, 0x2c8e0433u /* TriggerSpawner */,
                                       0xb14988abu /* DynamicWhiteboxRandomSpawner */};
inline bool is_spawner_hash(uint32_t h) {
    for (uint32_t s : kSpawnerHashes)
        if (h == s) return true;
    return false;
}

// The node a loaded entity lends a kiln.spawn creature: only one the game itself hands to the creatures it spawns.
// - a placed spawner (`spawner`: it carries one of kSpawnerHashes): its SceneLootNodeId.id;
// - an entity a spawner or creature made (RandomLootContainer and no SceneLootNodeId): its parentNodeId;
// - anything else that carries a SceneLootNodeId (a chest, a barrel, a placed creature or its corpse): 0, never lent. Its
//   node is its own, and the special items the world deals to that node would come out of every corpse that borrowed it
//   (see the top of this file).
// 0 = lends none. A component of another size than the build's is not read.
inline uint32_t lent_node(const Layout& L, const void* scene, uint32_t scene_size, const void* container,
                          uint32_t container_size, bool spawner) {
    uint32_t v = 0;
    if (scene) {
        if (!spawner || scene_size != L.scene_size) return 0;
        std::memcpy(&v, static_cast<const uint8_t*>(scene) + L.scene_id, 4);
        return v;
    }
    if (spawner || !container || container_size != L.container_size) return 0;
    std::memcpy(&v, static_cast<const uint8_t*>(container) + L.parent, 4);
    return v;
}

struct Candidate {
    double x, y, z;  // metres (KilnVec3)
    uint32_t node;   // not 0
};

// The node of the candidate nearest to (x, y, z) within `radius` metres; 0 when none. Equal distances: the smaller node
// (the answer does not depend on the order the world listed them in).
inline uint32_t nearest(const Candidate* c, size_t n, double x, double y, double z, double radius) {
    if (!(radius >= 0) || !std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z)) return 0;
    const double r2 = radius * radius;
    double best = 0;
    uint32_t node = 0;
    for (size_t i = 0; i < n; ++i) {
        if (!c[i].node) continue;
        const double dx = c[i].x - x, dy = c[i].y - y, dz = c[i].z - z;
        const double d2 = dx * dx + dy * dy + dz * dz;
        if (!(d2 <= r2)) continue;  // also skips a NaN position
        if (!node || d2 < best || (d2 == best && c[i].node < node)) {
            best = d2;
            node = c[i].node;
        }
    }
    return node;
}

// The caller set the node itself (or chose none): its RandomLootContainer or SceneLootNodeId among the extras.
inline bool caller_sets(const Layout& L, const KilnSpawnComponent* extra, uint32_t n) {
    for (uint32_t i = 0; extra && i < n; ++i)
        if (extra[i].hash == L.container_hash || extra[i].hash == L.scene_hash) return true;
    return false;
}

// The component's bytes (L.container_size of them, at most 64): {spawnedLootVersion 0, parentNodeId node,
// defaultLabelsId 0}, what the game's spawners pass (server 0xec400..0xec41d).
inline void fill(const Layout& L, uint8_t* buf, uint32_t node) {
    std::memset(buf, 0, L.container_size);
    std::memcpy(buf + L.parent, &node, 4);
}

// One read of the world's nodes, reused for kTtl seconds within one server world (a pack's adds share it).
struct Area {
    uint32_t session = 0;
    double at = 0;
    bool valid = false;
    std::vector<Candidate> nodes;
    bool fresh(uint32_t s, double now) const { return valid && session == s && now >= at && now - at < kTtl; }
    void begin(uint32_t s, double now) {
        session = s;
        at = now;
        valid = false;
        nodes.clear();
    }
};

}  // namespace kspawn::loot
