// SPDX-License-Identifier: MIT
// gate: binder visuals (kiln.internal.model_ref's game-free part: a resident RenderModel read with kiln.types' layout, and the descriptor cache)
// kiln.internal.model_ref's game-free logic (host-tested by tests/model_ref_test.cpp): reading a resident keen::RenderModel
// resource into a descriptor with a layout kiln.types gave for this build, and the descriptor cache.
//
// What a RenderModel holds (docs/re/models.md section 3, layout hash 0x0a4db420 on the builds read there; Kiln takes
// every offset from kiln.types, never from this comment): boundingBox {Vector3 min, max} at 0x10 (exact bounds of all
// vertices), materials BlobArray at 0x5c, meshes BlobArray<RenderModelMesh> at 0x6c, lods BlobArray<RenderModelLod
// {meshOffset, meshCount, pixelSize}> at 0x74, hierarchy ObjectReference at 0x80 (null for rigid models). A BlobArray is
// {i32 rel, u32 count} with rel counted from the field itself; a resource is the root struct then its out-of-line data.
#pragma once
#include <cmath>
#include <cstdint>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <tuple>

#include "services/kiln_model_ref.h"

namespace kmr {

// Offsets and sizes from kiln.types (model_ref.cpp fills it; tests write it by hand).
struct ModelLayout {
    uint32_t model_size = 0;                 // sizeof(keen::RenderModel)
    uint32_t bounds = 0;                     // RenderModel.boundingBox (AxisAlignedBox: min float3, max float3)
    uint32_t bounds_size = 0, vector_size = 0;  // Vector3 may have a fourth lane of padding
    uint32_t bounds_min = 0, bounds_max = 0;    // AxisAlignedBox.min / .max inside it
    uint32_t materials = 0, meshes = 0, lods = 0, hierarchy = 0;
    uint32_t material_size = 0;
    uint32_t hierarchy_bytes = 16;           // ObjectReference: a 16-byte GUID
    uint32_t mesh_size = 0, mesh_index_count = 0, mesh_vertex_count = 0, mesh_material = 0;  // RenderModelMesh
    uint32_t lod_size = 0, lod_mesh_offset = 0, lod_mesh_count = 0;  // RenderModelLod
    bool ok() const {
        auto in = [&](uint32_t off, uint32_t w, uint32_t size) { return size >= w && off <= size - w; };
        return (vector_size == 12 || vector_size == 16) && in(bounds, bounds_size, model_size) &&
               in(bounds_min, vector_size, bounds_size) && in(bounds_max, vector_size, bounds_size) &&
               bounds_min + vector_size <= bounds_max && material_size > 0 && hierarchy_bytes == 16 &&
               in(materials, 8, model_size) && in(meshes, 8, model_size) && in(lods, 8, model_size) &&
               in(hierarchy, hierarchy_bytes, model_size) && mesh_size >= 4 && in(mesh_index_count, 4, mesh_size) &&
               in(mesh_vertex_count, 4, mesh_size) && in(mesh_material, 4, mesh_size) &&
               lod_size >= 8 && in(lod_mesh_offset, 4, lod_size) && in(lod_mesh_count, 4, lod_size);
    }
};

// A BlobArray at `field` of `data` (len bytes): the element block's offset in the resource and the count, checked to lie
// inside the resource with `stride`-byte elements. False for a block that leaves the resource.
inline bool blob_array(const uint8_t* data, size_t len, uint32_t field, uint32_t stride, size_t* first, uint32_t* count) {
    if (field > len || len - field < 8) return false;
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, data + field, 4);
    std::memcpy(&n, data + field + 4, 4);
    *count = n;
    if (n == 0) {
        *first = 0;
        return true;
    }
    const int64_t at = static_cast<int64_t>(field) + rel;
    if (at < 0 || static_cast<uint64_t>(at) > len) return false;
    if (!stride || n > (len - static_cast<uint64_t>(at)) / stride) return false;
    *first = static_cast<size_t>(at);
    return true;
}

// Reads the model's box, counts and geometry facts into `out` (flags HAS_BOUNDS, HAS_GEOMETRY or EMPTY, SKINNED; source
// RESOURCE). False (out untouched but reason LAYOUT) when the bytes do not fit the layout: never a guessed box.
inline bool read_model(const uint8_t* data, size_t len, const ModelLayout& l, KilnModelDescriptor* out) {
    if (!data || !l.ok() || len < l.model_size) {
        out->reason = KILN_MODEL_REASON_LAYOUT;
        return false;
    }
    float mn[3], mx[3];
    std::memcpy(mn, data + l.bounds + l.bounds_min, 12);
    std::memcpy(mx, data + l.bounds + l.bounds_max, 12);
    for (int k = 0; k < 3; ++k)
        if (!std::isfinite(mn[k]) || !std::isfinite(mx[k]) || mn[k] > mx[k]) {
            out->reason = KILN_MODEL_REASON_LAYOUT;
            return false;
        }
    size_t mesh_at = 0, lod_at = 0, mat_at = 0;
    uint32_t meshes = 0, lods = 0, mats = 0;
    if (!blob_array(data, len, l.meshes, l.mesh_size, &mesh_at, &meshes) ||
        !blob_array(data, len, l.lods, l.lod_size, &lod_at, &lods) ||
        !blob_array(data, len, l.materials, l.material_size, &mat_at, &mats) ||
        (meshes && mesh_at < l.model_size) || (lods && lod_at < l.model_size) || (mats && mat_at < l.model_size)) {
        out->reason = KILN_MODEL_REASON_LAYOUT;
        return false;
    }
    // The model loader refuses a resource without LOD records (docs/re/models.md, state 0x16).
    if (!lods) {
        out->reason = KILN_MODEL_REASON_LAYOUT;
        return false;
    }
    uint32_t first = 0, count = 0;
    std::memcpy(&first, data + lod_at + l.lod_mesh_offset, 4);
    std::memcpy(&count, data + lod_at + l.lod_mesh_count, 4);
    if (first > meshes || count > meshes - first) {
        out->reason = KILN_MODEL_REASON_LAYOUT;
        return false;
    }
    bool geometry = false;
    for (uint32_t i = first; i < first + count; ++i) {
        const auto* mesh = data + mesh_at + static_cast<size_t>(i) * l.mesh_size;
        uint32_t indices = 0, vertices = 0, material = 0;
        std::memcpy(&indices, mesh + l.mesh_index_count, 4);
        if (!indices) continue;
        std::memcpy(&vertices, mesh + l.mesh_vertex_count, 4);
        std::memcpy(&material, mesh + l.mesh_material, 4);
        if (!vertices || material >= mats) {
            out->reason = KILN_MODEL_REASON_LAYOUT;
            return false;
        }
        geometry = true;
    }
    bool skinned = false;
    for (uint32_t i = 0; i < l.hierarchy_bytes; ++i) skinned = skinned || data[l.hierarchy + i] != 0;
    std::memcpy(out->local_min, mn, 12);
    std::memcpy(out->local_max, mx, 12);
    out->mesh_count = count;
    out->lod_count = lods;
    out->material_count = mats;
    out->source = KILN_MODEL_SOURCE_RESOURCE;
    uint32_t flags = KILN_MODEL_HAS_BOUNDS;
    flags |= geometry ? static_cast<uint32_t>(KILN_MODEL_HAS_GEOMETRY) : static_cast<uint32_t>(KILN_MODEL_EMPTY);
    if (skinned) flags |= KILN_MODEL_SKINNED;
    out->flags |= flags;
    return true;
}

inline bool guid_zero(const uint8_t* g) {
    for (int i = 0; i < 16; ++i)
        if (g[i]) return false;
    return true;
}

// Consumers of a TEMPLATE reference need a coherent reply for that exact template.
// A missing, truncated or contradictory descriptor proves neither absence nor rigidity.
inline bool template_evidence(const KilnModelDescriptor& d, const uint8_t guid[16]) {
    if (d.size < sizeof d || d.reason || !d.generation || guid_zero(guid) ||
        std::memcmp(guid, d.template_guid, sizeof d.template_guid) || !(d.flags & KILN_MODEL_HAS_TEMPLATE)) return false;
    const auto absent = d.flags & (KILN_MODEL_NO_MODEL | KILN_MODEL_NO_RESOURCE);
    if (absent)
        return (absent == KILN_MODEL_NO_MODEL || absent == KILN_MODEL_NO_RESOURCE) &&
               d.flags == (KILN_MODEL_HAS_TEMPLATE | absent) && d.source == KILN_MODEL_SOURCE_NONE &&
               guid_zero(d.model_guid) && !d.mesh_count && !d.lod_count && !d.material_count;
    constexpr uint32_t required = KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_BOUNDS;
    const auto geometry = d.flags & (KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_EMPTY);
    if ((d.flags & required) != required || d.source != KILN_MODEL_SOURCE_RESOURCE || guid_zero(d.model_guid) ||
        !d.lod_count || !(geometry == KILN_MODEL_EMPTY || (geometry == KILN_MODEL_HAS_GEOMETRY && d.mesh_count && d.material_count)))
        return false;
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(d.local_min[i]) || !std::isfinite(d.local_max[i]) || d.local_min[i] > d.local_max[i])
            return false;
    return true;
}

// The game's id of a GUID-keyed entry (kiln.gamedata's template ids, ItemId): FNV-1a-32 of the 16 bytes.
inline uint32_t fnv_guid(const uint8_t* g) {
    uint32_t h = 0x811c9dc5u;
    for (int i = 0; i < 16; ++i) h = (h ^ g[i]) * 0x01000193u;
    return h;
}

// Descriptor cache, keyed by (kind, numeric id, text key), valid for one resolver generation. The resolver bumps the
// generation when content packs apply again, a world starts or stops, or a served resource changes; a stale entry is
// never returned. LIVE references are never cached (their incarnation is checked on every resolve).
class Cache {
public:
    bool get(uint64_t generation, uint32_t kind, uint64_t id, const std::string& key, KilnModelDescriptor* out) {
        std::lock_guard lock(mu_);
        if (generation != generation_) {
            map_.clear();
            generation_ = generation;
            return false;
        }
        auto it = map_.find({kind, id, key});
        if (it == map_.end()) return false;
        const uint32_t size = out->size;
        *out = it->second;
        out->size = size;
        ++hits_;
        return true;
    }
    void put(uint64_t generation, uint32_t kind, uint64_t id, const std::string& key, const KilnModelDescriptor& d) {
        std::lock_guard lock(mu_);
        if (generation != generation_) {
            map_.clear();
            generation_ = generation;
        }
        if (map_.size() >= kMax) map_.clear();  // a bound, not a policy: the next resolves fill it again
        map_[{kind, id, key}] = d;
    }
    bool erase(uint64_t generation, uint32_t kind, uint64_t id, const std::string& key) {
        std::lock_guard lock(mu_);
        if (generation != generation_) {
            map_.clear();
            generation_ = generation;
            return false;
        }
        return map_.erase({kind, id, key}) > 0;
    }
    size_t size() {
        std::lock_guard lock(mu_);
        return map_.size();
    }
    uint64_t hits() {
        std::lock_guard lock(mu_);
        return hits_;
    }

private:
    static constexpr size_t kMax = 16384;
    std::mutex mu_;
    uint64_t generation_ = 0;
    uint64_t hits_ = 0;
    std::map<std::tuple<uint32_t, uint64_t, std::string>, KilnModelDescriptor> map_;
};

// A cacheable key of a portable reference; false for NONE, LIVE and a malformed record.
inline bool cache_key(const KilnModelRef& r, uint64_t* id, std::string* key) {
    switch (r.kind) {
    case KILN_MODEL_REF_ITEM:
        if (!r.item_id) return false;
        *id = r.item_id;
        key->clear();
        return true;
    case KILN_MODEL_REF_PROP: {
        const size_t n = strnlen(r.key, sizeof r.key);
        if (n == 0 || n == sizeof r.key) return false;
        *id = 0;
        key->assign(r.key, n);
        return true;
    }
    case KILN_MODEL_REF_TEMPLATE:
        if (guid_zero(r.template_guid)) return false;
        *id = 0;
        key->assign(reinterpret_cast<const char*>(r.template_guid), 16);
        return true;
    default:
        return false;
    }
}

}  // namespace kmr
