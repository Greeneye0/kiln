// SPDX-License-Identifier: MIT
// RenderModel fixtures shared by the reader and table tests.
#pragma once
#include <cstring>
#include <utility>
#include <vector>
#include "../model_ref_core.h"

namespace {
// The layout as docs/re/models.md records it (352-byte RenderModel, 56-byte mesh, 12-byte LOD).
kmr::ModelLayout layout() {
    kmr::ModelLayout l;
    l.model_size = 352;
    l.bounds = 0x10;
    l.bounds_size = 32;
    l.vector_size = 16;
    l.bounds_min = 0;
    l.bounds_max = 16;
    l.materials = 0x5c;
    l.material_size = 20;
    l.meshes = 0x6c;
    l.lods = 0x74;
    l.hierarchy = 0x80;
    l.mesh_size = 56;
    l.mesh_material = 16;
    l.mesh_vertex_count = 20;
    l.mesh_index_count = 28;  // after boundingSphere, materialIndex, vertexCount and indexOffset
    l.lod_size = 12;
    l.lod_mesh_offset = 0;
    l.lod_mesh_count = 4;
    return l;
}

struct Model {
    std::vector<uint8_t> b;
    void put_f(size_t at, float v) { std::memcpy(b.data() + at, &v, 4); }
    void put_u(size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); }
    void put_i(size_t at, int32_t v) { std::memcpy(b.data() + at, &v, 4); }
};

// A model with `meshes` meshes (index counts as given), one LOD per entry of lods {offset,count}, 2 materials.
Model make(const std::vector<uint32_t>& indices, const std::vector<std::pair<uint32_t, uint32_t>>& lods, bool skinned,
           float mn[3], float mx[3]) {
    const kmr::ModelLayout l = layout();
    Model m;
    const size_t mesh_at = 352, lod_at = mesh_at + indices.size() * 56, mat_at = lod_at + lods.size() * 12;
    m.b.assign(mat_at + 2 * 20, 0);
    for (int k = 0; k < 3; ++k) {
        m.put_f(l.bounds + l.bounds_min + 4 * k, mn[k]);
        m.put_f(l.bounds + l.bounds_max + 4 * k, mx[k]);
    }
    m.put_i(l.meshes, static_cast<int32_t>(mesh_at - l.meshes));
    m.put_u(l.meshes + 4, static_cast<uint32_t>(indices.size()));
    for (size_t i = 0; i < indices.size(); ++i) {
        m.put_u(mesh_at + i * 56 + 20, 3);
        m.put_u(mesh_at + i * 56 + l.mesh_index_count, indices[i]);
    }
    m.put_i(l.lods, lods.empty() ? 0 : static_cast<int32_t>(lod_at - l.lods));
    m.put_u(l.lods + 4, static_cast<uint32_t>(lods.size()));
    for (size_t i = 0; i < lods.size(); ++i) {
        m.put_u(lod_at + i * 12 + l.lod_mesh_offset, lods[i].first);
        m.put_u(lod_at + i * 12 + l.lod_mesh_count, lods[i].second);
    }
    m.put_i(l.materials, static_cast<int32_t>(mat_at - l.materials));
    m.put_u(l.materials + 4, 2);
    if (skinned) m.b[l.hierarchy + 3] = 0x5a;
    return m;
}
}  // namespace
