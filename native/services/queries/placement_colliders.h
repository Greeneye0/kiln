// SPDX-License-Identifier: MIT
#pragma once
#include "kiln_api.h"
#include "services/kiln_queries.h"
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>

namespace kq {

struct VolumeResult { bool known, occupied; const char* reason; };

struct ColliderCollectResult {
    bool ok{};
    bool unavailable{};
    bool complete{};
    const char* reason{};
    std::vector<KilnEntity> entities;
};

// A truncated private hit list can prove obstruction, never clearance. `part` says of an entity that isn't excluded itself
// whether it is a part of one that is.
template <typename Part = bool (*)(uint32_t)>
VolumeResult classify_contacts(const uint8_t* hits, size_t count, size_t capacity,
                               size_t stride, size_t entity_offset, bool complete,
                               const uint32_t* excluded, uint32_t excluded_count,
                               Part part = [](uint32_t) { return false; }) {
    if (count > capacity) return {false, false, "InvalidColliderCount"};
    for (size_t i = 0; i < count; ++i) {
        uint32_t entity{};
        std::memcpy(&entity, hits + i * stride + entity_offset, sizeof(entity));
        bool skip = false;
        for (uint32_t j = 0; j < excluded_count; ++j)
            if (entity != 0 && entity == excluded[j]) { skip = true; break; }
        if (!skip && !(entity != 0 && excluded_count && part(entity))) return {true, true, "ColliderInBody"};
    }
    if (!complete) return {false, false, "ColliderHitLimit"};
    return {true, false, nullptr};
}

// Extracts deduplicated non-zero entity ids (omitting world/terrain voxel contacts and `exclude`) from a
// ColliderVolume hit buffer. Returns false when count exceeds capacity.
inline bool collect_collider_entities(const uint8_t* hits, size_t count, size_t capacity,
                                      size_t stride, size_t entity_offset, KilnEntity exclude,
                                      std::vector<KilnEntity>& out) {
    out.clear();
    if (count > capacity) return false;
    out.reserve(count);
    for (size_t i = 0; i < count; ++i) {
        uint32_t entity{};
        std::memcpy(&entity, hits + i * stride + entity_offset, sizeof(entity));
        if (entity == 0 || entity == exclude) continue;
        out.push_back(entity);
    }
    std::sort(out.begin(), out.end());
    out.erase(std::unique(out.begin(), out.end()), out.end());
    return true;
}

void resolve_collider_volume();
VolumeResult check_collider_volume(const KilnQueryEntityRequest& box, const KilnEntity* excluded, uint32_t count);
ColliderCollectResult query_collider_volume(const KilnQueryEntityRequest& req);
} // namespace kq
