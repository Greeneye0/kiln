// SPDX-License-Identifier: MIT
// GameModelRef native contract (kiln.internal.model_ref, model_ref_core.h): reading a RenderModel resource copy with a
// reflected layout, refusing bytes that do not fit it, the cache's generation rule and the portable cache keys.
// Host-only: synthetic resources laid out as docs/re/models.md section 3 describes (offsets passed as a layout, as
// kiln.types gives them on a build).
#include <cassert>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#include "../model_ref_core.h"

namespace {
int g_checks = 0;
#define CHECK(c)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(c)) {                                                           \
            std::fprintf(stderr, "%s:%d: CHECK(%s) failed\n", __FILE__, __LINE__, #c); \
            return 1;                                                         \
        }                                                                     \
    } while (0)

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

KilnModelDescriptor fresh() {
    KilnModelDescriptor d{};
    d.size = sizeof d;
    return d;
}
}  // namespace

int main() {
    const kmr::ModelLayout l = layout();
    CHECK(l.ok());
    float mn[3] = {-0.5f, 0.0f, -0.25f}, mx[3] = {0.5f, 2.0f, 0.25f};

    // A rigid sword-like model: box copied exactly, LOD 0 has geometry, not skinned.
    {
        Model m = make({36, 12, 0}, {{0, 2}, {2, 1}}, false, mn, mx);
        KilnModelDescriptor d = fresh();
        CHECK(kmr::read_model(m.b.data(), m.b.size(), l, &d));
        CHECK(d.flags & KILN_MODEL_HAS_BOUNDS);
        CHECK(d.flags & KILN_MODEL_HAS_GEOMETRY);
        CHECK(!(d.flags & KILN_MODEL_EMPTY));
        CHECK(!(d.flags & KILN_MODEL_SKINNED));
        CHECK(d.source == KILN_MODEL_SOURCE_RESOURCE);
        CHECK(d.local_min[1] == 0.0f && d.local_max[1] == 2.0f && d.local_min[2] == -0.25f);
        CHECK(d.mesh_count == 2 && d.lod_count == 2 && d.material_count == 2);
    }
    // Every indexed LOD 0 mesh must have vertices and refer to an existing material.
    for (size_t field : {16u, 20u}) {
        Model m = make({3, 3}, {{0, 2}}, false, mn, mx);
        m.put_u(352 + 56 + field, field == 16 ? 2 : 0);
        KilnModelDescriptor d = fresh();
        CHECK(!kmr::read_model(m.b.data(), m.b.size(), l, &d));
        CHECK(d.reason == KILN_MODEL_REASON_LAYOUT && !(d.flags & (KILN_MODEL_EMPTY | KILN_MODEL_HAS_GEOMETRY)));
    }
    // Known empty: LOD 0's meshes have no indices (a later LOD has some: still empty at LOD 0).
    {
        Model m = make({0, 0, 9}, {{0, 2}, {2, 1}}, true, mn, mx);
        KilnModelDescriptor d = fresh();
        CHECK(kmr::read_model(m.b.data(), m.b.size(), l, &d));
        CHECK(d.flags & KILN_MODEL_EMPTY);
        CHECK(!(d.flags & KILN_MODEL_HAS_GEOMETRY));
        CHECK(d.flags & KILN_MODEL_SKINNED);
    }
    // The game loader refuses a missing LOD table even with meshes (docs/re/models.md, loader state 0x16).
    for (const auto& indices : {std::vector<uint32_t>{0, 3}, std::vector<uint32_t>{}}) {
        Model m = make(indices, {}, false, mn, mx);
        KilnModelDescriptor d = fresh();
        CHECK(!kmr::read_model(m.b.data(), m.b.size(), l, &d));
        CHECK(d.reason == KILN_MODEL_REASON_LAYOUT && d.flags == 0);
    }
    // No meshes at all: known empty, still a box.
    {
        Model m = make({}, {{0, 0}}, false, mn, mx);
        KilnModelDescriptor d = fresh();
        CHECK(kmr::read_model(m.b.data(), m.b.size(), l, &d));
        CHECK(d.flags & KILN_MODEL_EMPTY);
        CHECK(d.flags & KILN_MODEL_HAS_BOUNDS);
    }
    // Refusals: never a guessed box.
    {
        Model m = make({36}, {{0, 1}}, false, mn, mx);
        // truncated resource (the mesh block leaves it)
        KilnModelDescriptor d = fresh();
        CHECK(!kmr::read_model(m.b.data(), 360, l, &d));
        CHECK(d.reason == KILN_MODEL_REASON_LAYOUT && !(d.flags & KILN_MODEL_HAS_BOUNDS));
        // A truncated final material or a mesh array aliasing the header isn't usable geometry.
        CHECK(!kmr::read_model(m.b.data(), m.b.size() - 1, l, &d));
        Model alias = m;
        alias.put_i(l.meshes, 0);
        CHECK(!kmr::read_model(alias.b.data(), alias.b.size(), l, &d));
        // shorter than the struct
        d = fresh();
        CHECK(!kmr::read_model(m.b.data(), 100, l, &d));
        // a LOD naming meshes past the array
        Model bad = make({36}, {{0, 5}}, false, mn, mx);
        d = fresh();
        CHECK(!kmr::read_model(bad.b.data(), bad.b.size(), l, &d));
        // a negative relative offset before the resource
        Model neg = make({36}, {{0, 1}}, false, mn, mx);
        neg.put_i(l.meshes, -0x1000);
        d = fresh();
        CHECK(!kmr::read_model(neg.b.data(), neg.b.size(), l, &d));
        // a NaN or inverted box
        float nan_min[3] = {0.f, std::nanf(""), 0.f};
        Model n = make({36}, {{0, 1}}, false, nan_min, mx);
        d = fresh();
        CHECK(!kmr::read_model(n.b.data(), n.b.size(), l, &d));
        float inv_min[3] = {1.f, 0.f, 0.f}, inv_max[3] = {0.f, 1.f, 1.f};
        Model inv = make({36}, {{0, 1}}, false, inv_min, inv_max);
        d = fresh();
        CHECK(!kmr::read_model(inv.b.data(), inv.b.size(), l, &d));
        // a layout kiln.types did not give
        kmr::ModelLayout none;
        d = fresh();
        CHECK(!none.ok() && !kmr::read_model(m.b.data(), m.b.size(), none, &d));
        // a count so large the elements cannot fit (overflow guard)
        Model huge = make({36}, {{0, 1}}, false, mn, mx);
        huge.put_u(l.meshes + 4, 0xffffffffu);
        d = fresh();
        CHECK(!kmr::read_model(huge.b.data(), huge.b.size(), l, &d));
    }
    // Layout validation: a field past the struct is no layout.
    {
        kmr::ModelLayout bad = layout();
        bad.bounds_max = 12;  // two padded vectors cannot overlap
        CHECK(!bad.ok());
        bad.vector_size = 12;
        bad.bounds_size = 24;
        CHECK(bad.ok());
        bad = layout();
        bad.bounds_size = 28;
        CHECK(!bad.ok());
        bad = layout();
        bad.lods = 350;
        CHECK(!bad.ok());
        bad = layout();
        bad.mesh_material = 54;
        CHECK(!bad.ok());
        bad = layout();
        bad.mesh_vertex_count = 54;
        CHECK(!bad.ok());
        bad = layout();
        bad.mesh_index_count = 54;
        CHECK(!bad.ok());
    }
    // Cache: generations never mix; LIVE and malformed references are never cache keys.
    {
        kmr::Cache c;
        KilnModelDescriptor d = fresh();
        d.flags = KILN_MODEL_HAS_TEMPLATE;
        d.template_guid[0] = 7;
        c.put(5, KILN_MODEL_REF_PROP, 0, "Prop_A", d);
        KilnModelDescriptor got = fresh();
        CHECK(c.get(5, KILN_MODEL_REF_PROP, 0, "Prop_A", &got) && got.template_guid[0] == 7 && got.size == sizeof got);
        CHECK(!c.get(5, KILN_MODEL_REF_PROP, 0, "Prop_a", &got));  // keys are exact
        CHECK(!c.get(5, KILN_MODEL_REF_ITEM, 0, "Prop_A", &got));  // kinds do not mix
        CHECK(!c.get(6, KILN_MODEL_REF_PROP, 0, "Prop_A", &got));  // a new generation drops everything
        CHECK(!c.get(5, KILN_MODEL_REF_PROP, 0, "Prop_A", &got));  // ...and an older one never comes back
        CHECK(c.size() == 0);

        KilnModelRef r{};
        r.size = sizeof r;
        uint64_t id = 0;
        std::string key;
        r.kind = KILN_MODEL_REF_LIVE;
        r.entity = 1234;
        r.serial = 9;
        CHECK(!kmr::cache_key(r, &id, &key));
        r.kind = KILN_MODEL_REF_ITEM;
        CHECK(!kmr::cache_key(r, &id, &key));  // item 0
        r.item_id = 0x1234abcd;
        CHECK(kmr::cache_key(r, &id, &key) && id == 0x1234abcd && key.empty());
        r.kind = KILN_MODEL_REF_PROP;
        CHECK(!kmr::cache_key(r, &id, &key));  // empty key
        std::memset(r.key, 'x', sizeof r.key);   // no terminator
        CHECK(!kmr::cache_key(r, &id, &key));
        std::snprintf(r.key, sizeof r.key, "Prop_Lantern_01");
        CHECK(kmr::cache_key(r, &id, &key) && key == "Prop_Lantern_01");
        r.kind = KILN_MODEL_REF_TEMPLATE;
        CHECK(!kmr::cache_key(r, &id, &key));  // zero GUID
        r.template_guid[15] = 1;
        CHECK(kmr::cache_key(r, &id, &key) && key.size() == 16);
        r.kind = KILN_MODEL_REF_NONE;
        CHECK(!kmr::cache_key(r, &id, &key));
    }
    // The game's GUID id rule (ItemId.FromGuidBytes, kiln.gamedata template ids).
    {
        uint8_t g[16] = {};
        CHECK(kmr::guid_zero(g));
        CHECK(kmr::fnv_guid(g) == 0x69691905u);
        g[0] = 1;
        CHECK(!kmr::guid_zero(g));
    }
    std::printf("model-ref-tests: PASS (%d checks)\n", g_checks);
    return 0;
}
