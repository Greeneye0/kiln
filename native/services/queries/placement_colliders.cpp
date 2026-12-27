// SPDX-License-Identifier: MIT
// gate: binder frame (read-only stock geometry overlap with a caller-owned hit buffer)
#include "placement_colliders.h"
#include "game_functions/queries.g.h"
#include "internal.h"
#include "seh.h"
#include "services/kiln_spawn.h"
#include <windows.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <limits>

namespace kq {
namespace {
struct ShapeRef { const void* data; uint64_t bytes; };
struct alignas(16) Pose { float xyz[3]; float scale; float rotation[4]; };
struct alignas(16) PosePair { Pose end, start; };
struct Buffer { void* data; size_t count, capacity; void* grow; };
namespace overlap = kiln::gate::functions::queries::colliderVolume;
struct Layout {
    int64_t physics{}, mask{}, rotation{}, half{}, shape_bytes{}, entity{}, stride{}, box_type{}, skin_um{};
};
Layout layout;
bool available{};
bool failed{};
constexpr size_t capacity = 32;
constexpr int64_t max_hit_bytes = 128, max_shape_bytes = 128;
KilnStr str(const char* s) {return {s, std::strlen(s)};}

bool within(int64_t offset, size_t width, int64_t bytes) {
    return offset >= 0 && bytes >= 0 && uint64_t(offset) + width <= uint64_t(bytes);
}

// The game keeps a creature's hit shapes (chest, wings, a weak spot) and what a body holds as entities of their own under it.
// They go where an excluded body goes, so they don't stand in its way. What has a MovementCollider moves by itself: it counts,
// whatever it is under.
bool part_of(uint32_t entity, const KilnEntity* excluded, uint32_t count) {
    constexpr int kDeepest = 4;
    const auto* spawn = static_cast<const KilnSpawnApi*>(g_api->service(str(KILN_SPAWN_SERVICE), KILN_SPAWN_VERSION));
    if (!spawn || spawn->header.size < offsetof(KilnSpawnApi, entity_info) + sizeof spawn->entity_info || !spawn->entity_info ||
        !g_world || !g_world->component || !g_world->component_hash) return false;
    const uint32_t moves = g_world->component_hash(str("MovementCollider"));
    for (int hop = 0; hop < kDeepest; ++hop) {
        uint32_t size = 0;
        if (g_world->component(entity, moves, &size)) return false;
        KilnEntitySnapshot is{};
        is.size = sizeof is;
        if (spawn->entity_info(entity, &is) != KILN_OK || !is.parent) return false;
        entity = is.parent;
        if (std::find(excluded, excluded + count, entity) != excluded + count) return true;
    }
    return false;
}
}

void resolve_collider_volume() {
    KilnBuildInfo build{sizeof(KilnBuildInfo)};
    available = false;
    auto constant = [](const char* name, int64_t& out) {
        return g_api->constant(str(name), &out) == KILN_OK;
    };
    if (g_api->build_info(&build) != KILN_OK || !build.verified ||
        !g_api->feature(str("qualified/queries.collider_volume")) ||
        !overlap::is_resolved() ||
        !constant("queries/volume.physics", layout.physics) || !constant("speed/cast.box", layout.box_type) ||
        !constant("queries/box.mask", layout.mask) || !constant("queries/box.rotation_w", layout.rotation) ||
        !constant("queries/box.half", layout.half) || !constant("queries/box.bytes", layout.shape_bytes) ||
        !constant("queries/box.max_skin_um", layout.skin_um) || layout.skin_um < 1 || layout.skin_um > 100000 ||
        !constant("queries/hit.entity", layout.entity) || !constant("queries/hit.stride", layout.stride) ||
        layout.physics <= 0 || layout.physics > 65536 || layout.box_type < 0 || layout.box_type > UINT32_MAX ||
        layout.shape_bytes > max_shape_bytes ||
        layout.stride > max_hit_bytes || !within(layout.entity, 4, layout.stride) ||
        !within(layout.mask, 4, layout.shape_bytes) || !within(layout.rotation, 4, layout.shape_bytes) ||
        !within(layout.half, 12, layout.shape_bytes)) return;
    available = true;
}
VolumeResult check_collider_volume(const KilnQueryEntityRequest& box, const KilnEntity* excluded, uint32_t count) {
    if (!available || failed) return {false, false, "ColliderQueryUnavailable"};
    if (!g_api->on_tick_thread()) return {false, false, "ColliderQueryUnavailable"};
    const uintptr_t world = g_api->server_world();
    if (!world) return {false, false, "ColliderWorldNotReady"};
    const uintptr_t system = g_api->singleton(world, str("ecs::ColliderSystem"));
    uintptr_t physics{};
    if (!system || !seh_copy(system + layout.physics, &physics, sizeof(physics)) || !physics)
        return {false, false, "ColliderWorldNotReady"};

    const double coord[]{box.center.x, box.center.y, box.center.z};
    const double half[]{box.half_extents.x, box.half_extents.y, box.half_extents.z};
    Pose pose{{}, 1.0f, {0, 0, 0, 1}};
    float extents[3]{};
    for (size_t i = 0; i < 3; ++i) {
        if (!std::isfinite(coord[i]) || std::abs(coord[i]) > 1e6 || !std::isfinite(half[i]) ||
            half[i] <= 0 || half[i] > 16) return {false, false, "ColliderVolumeOutOfRange"};
        pose.xyz[i] = static_cast<float>(coord[i]);
        // Enclose the requested square corners even when the stock box uses its convex radius.
        const double outward = half[i] + (layout.skin_um / 1e6) + std::abs(coord[i] - pose.xyz[i]);
        extents[i] = std::nextafter(static_cast<float>(outward), std::numeric_limits<float>::infinity());
    }
    const PosePair pair{pose, pose};
    alignas(16) uint8_t shape[max_shape_bytes]{};
    const uint32_t mask = UINT32_MAX;
    std::memcpy(shape + layout.mask, &mask, 4);
    std::memcpy(shape + layout.rotation, &pose.rotation[3], 4);
    std::memcpy(shape + layout.half, extents, sizeof extents);
    const ShapeRef ref{shape, static_cast<uint64_t>(layout.shape_bytes)};
    alignas(16) uint8_t contacts[capacity * max_hit_bytes]{};
    Buffer out{contacts, 0, capacity, nullptr};
    const auto result = overlap::call(g_owner, &out, reinterpret_cast<void*>(system), UINT32_MAX, UINT32_MAX,
                                      static_cast<uint32_t>(layout.box_type), &ref, &pair, 0);
    // A policy or thread refusal never entered the game. Only a fault in the
    // actual call permanently disables this query.
    if (result.status == KILN_GF_ERR_FAULTED) {
        failed = true;
        return {false, false, "ColliderQueryFault"};
    }
    if (!result.ok()) return {false, false, "ColliderQueryUnavailable"};
    if (out.data != contacts || out.capacity != capacity) return {false, false, "InvalidColliderBuffer"};
    return classify_contacts(contacts, out.count, capacity, layout.stride, layout.entity, result.value, excluded, count,
                             [&](uint32_t entity) { return part_of(entity, excluded, count); });
}

ColliderCollectResult query_collider_volume(const KilnQueryEntityRequest& req) {
    if (!available || failed) return {false, true, false, "ColliderQueryUnavailable", {}};
    if (!g_api->on_tick_thread()) return {false, false, false, "WrongThread", {}};
    const uintptr_t world = g_api->server_world();
    if (!world) return {false, false, false, "WorldNotReady", {}};
    const uintptr_t system = g_api->singleton(world, str("ecs::ColliderSystem"));
    uintptr_t physics{};
    if (!system || !seh_copy(system + layout.physics, &physics, sizeof(physics)) || !physics)
        return {false, false, false, "WorldNotReady", {}};

    const double coord[]{req.center.x, req.center.y, req.center.z};
    const bool is_box = req.shape == KILN_QUERY_SHAPE_BOX;
    const double raw_half[]{
        is_box ? req.half_extents.x : req.radius,
        is_box ? req.half_extents.y : req.radius,
        is_box ? req.half_extents.z : req.radius,
    };
    Pose pose{{}, 1.0f, {0, 0, 0, 1}};
    float extents[3]{};
    constexpr double kMinHalf = 0.001;
    for (size_t i = 0; i < 3; ++i) {
        if (!std::isfinite(coord[i]) || std::abs(coord[i]) > 1e6 || !std::isfinite(raw_half[i]) ||
            raw_half[i] < 0 || raw_half[i] > KILN_QUERY_COLLIDER_MAX_EXTENT)
            return {false, false, false, "ColliderVolumeOutOfRange", {}};
        pose.xyz[i] = static_cast<float>(coord[i]);
        const double h = raw_half[i] < kMinHalf ? kMinHalf : raw_half[i];
        const double outward = h + (layout.skin_um / 1e6) + std::abs(coord[i] - pose.xyz[i]);
        extents[i] = std::nextafter(static_cast<float>(outward), std::numeric_limits<float>::infinity());
    }
    const PosePair pair{pose, pose};
    alignas(16) uint8_t shape[max_shape_bytes]{};
    const uint32_t mask = UINT32_MAX;
    std::memcpy(shape + layout.mask, &mask, 4);
    std::memcpy(shape + layout.rotation, &pose.rotation[3], 4);
    std::memcpy(shape + layout.half, extents, sizeof extents);
    const ShapeRef ref{shape, static_cast<uint64_t>(layout.shape_bytes)};

    // Tick-thread scratch buffer; grows up to 16,384 contacts if the dense area overflows 1,024.
    static std::vector<uint8_t> scratch;
    constexpr size_t kInitialCap = 1024;
    constexpr size_t kMaxCap = 16384;
    const size_t stride = static_cast<size_t>(layout.stride);
    size_t cap = kInitialCap;
    for (;;) {
        const size_t need = cap * stride + 16;
        if (scratch.size() < need) scratch.resize(need);
        uintptr_t base = reinterpret_cast<uintptr_t>(scratch.data());
        uint8_t* aligned = reinterpret_cast<uint8_t*>((base + 15u) & ~uintptr_t(15u));
        std::memset(aligned, 0, cap * stride);
        Buffer out{aligned, 0, cap, nullptr};
        const auto result = overlap::call(g_owner, &out, reinterpret_cast<void*>(system), UINT32_MAX, UINT32_MAX,
                                          static_cast<uint32_t>(layout.box_type), &ref, &pair, 0);
        if (result.status == KILN_GF_ERR_FAULTED) {
            failed = true;
            return {false, true, false, "ColliderQueryFault", {}};
        }
        if (!result.ok()) return {false, true, false, "ColliderQueryUnavailable", {}};
        if (out.data != aligned || out.capacity != cap || out.count > cap)
            return {false, false, false, "InvalidColliderBuffer", {}};
        if (!result.value && cap < kMaxCap) {
            cap = std::min(cap * 4, kMaxCap);
            continue;
        }
        ColliderCollectResult collected{};
        if (!collect_collider_entities(aligned, out.count, cap, stride, static_cast<size_t>(layout.entity),
                                       req.exclude, collected.entities))
            return {false, false, false, "InvalidColliderCount", {}};
        collected.ok = true;
        collected.complete = result.value;
        return collected;
    }
}
} // namespace kq
