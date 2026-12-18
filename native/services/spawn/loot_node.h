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
// builder 0x423e0). kiln.spawn has no spawner, so it gives the same component with the node of the nearest loaded
// entity that has one (a placed spawner, chest or creature, or a creature its spawner made): what a natural spawn at that
// spot carries. Only for templates that roll random loot (RandomLoot and RandomLootContainer both in the template; the
// labels then come from RandomLoot, so defaultLabelsId 0 is the spawners' own value), and never when the caller passes
// RandomLootContainer or SceneLootNodeId itself (SpawnOptions.Components: the mod's value wins, as for every component).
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
