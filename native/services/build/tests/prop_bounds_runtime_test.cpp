// SPDX-License-Identifier: MIT
// Production scanner, resolver and coverage calls with synthetic service leaves.
#define KILN_BUILD_PROP_BOUNDS_TEST
#include "../props.cpp"
#include <cassert>
#include <cstdio>

namespace {
KilnApi api{};
KilnSpawnApi spawn{};
KilnWorldApi world{};
KilnQueriesApi queries{};
KilnModelRefApi model{};
uint32_t side = KILN_SIDE_CLIENT, reads = 0, resolves = 0, count = 3;
uint64_t session = 1;
uintptr_t storage_world = 100;
bool entities = true;
uint32_t template_flags = 0, transforms = 0;
uint32_t walks = 0, item_reads = 0;
bool helper = false, missing = false, faulty = false, cycle = false, midstep = false, qualified = true, expired = false;
const void* service(KilnStr key, uint32_t) {
    if (kb::sv(key) == KILN_QUERIES_SERVICE) return &queries;
    if (kb::sv(key) == KILN_MODEL_REF_SERVICE) return missing ? nullptr : &model;
    return nullptr;
}
}  // namespace

namespace kb {
const KilnApi* g_api = &api;
const KilnSpawnApi* g_spawn = &spawn;
const KilnWorldApi* g_world = &world;
KilnOwner g_owner{};
Features F{};
bool world_running() { return session != 0; }
bool tick_thread() { return true; }
uintptr_t server_world() { return session ? 100 : 0; }
uint32_t fnv1a(std::string_view s, uint32_t h) {
    for (char c : s) h = (h ^ static_cast<uint8_t>(c)) * 0x01000193u;
    return h;
}
bool seh_copy(void* dst, const void* src, size_t n) { std::memcpy(dst, src, n); return true; }
}  // namespace kb

int main() {
    api.size = sizeof api;
    api.service = &service;
    api.side = [] { return side; };
    api.feature = [](KilnStr k) { return kb::sv(k) == "world.entities" ? entities : qualified; };
    world.server_world = [] { return storage_world; };
    kb::F.props = kb::F.read = true;
    world.header = {sizeof world, KILN_WORLD_VERSION};
    world.in_program = [] { return uint32_t(midstep); };
    world.game_world_session = [](uint32_t) { return session; };
    world.entity_count = [] { return count; };
    world.transform = [](KilnEntity e, KilnTransform* t) -> KilnResult {
        ++transforms;
        t->position = {e == 5000 ? 500.0 : 1000.0, 5, 5};
        t->rotation[3] = t->scale[0] = t->scale[1] = t->scale[2] = 1;
        return KILN_OK;
    };
    world.component = [](KilnEntity id, uint32_t hash, uint32_t* n) -> const void* {
        if (hash == kb::kUsedItem) ++item_reads;
        if (helper && hash == kb::kUsedItem && id == 5001) return nullptr;
        static uint32_t item = 1;
        *n = sizeof item;
        return hash == kb::kUsedItem ? &item : nullptr;
    };
    spawn.header = {sizeof spawn, KILN_SPAWN_VERSION};
    spawn.find = [](const KilnGuid*, KilnStr, KilnVec3, double radius, KilnEntity* out, size_t cap, size_t* n) -> KilnResult {
        ++walks;
        if (count > 8192) {
            *n = count;
            for (size_t i = 0; i < cap && i < count; ++i) out[i] = static_cast<KilnEntity>(5000 + i);
            return KILN_OK;
        }
        assert(radius == 0 && cap >= 3);
        out[0] = 5001;
        out[1] = 5000;
        out[2] = 5000;
        *n = count;
        return KILN_OK;
    };
    spawn.entity_info = [](KilnEntity e, KilnEntitySnapshot* s) -> KilnResult {
        ++reads;
        if (e == 5001 && helper) return KILN_ERR_NOT_FOUND;
        if (e == 5001 && faulty) return KILN_ERR_UNAVAILABLE;
        if (cycle) s->parent = e;
        s->template_guid.b[0] = 2;
        s->has_template = 1;
        return KILN_OK;
    };
    spawn.template_get = [](const KilnGuid*, KilnTemplateInfo* t) -> KilnResult { t->flags = template_flags; return KILN_OK; };
    queries.header = {sizeof queries, KILN_QUERIES_VERSION};
    queries.coverage = [](uint32_t, const KilnVec3* lo, const KilnVec3*, KilnQueryCoverage* c) -> KilnResult {
        c->resident = lo->x >= 0;
        c->cells = c->resident;
        if (expired) ++session;
        return KILN_OK;
    };
    model.header = {sizeof model, KILN_MODEL_REF_VERSION};
    model.status = [](KilnModelRefStatus* s) -> KilnResult { s->layout_ok = qualified; return KILN_OK; };
    model.resolve = [](const KilnModelRef*, KilnModelDescriptor* d) -> KilnResult {
        ++resolves;
        d->flags = KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_BOUNDS | KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_HAS_TEMPLATE;
        d->local_min[0] = -499;
        d->local_max[0] = 499;
        return KILN_OK;
    };
    KilnBuildOverlapQuery q{};
    q.size = sizeof q;
    q.extent = KILN_BUILD_EXTENT_MODEL;
    q.filter = KILN_BUILD_PROPS_PLACED;
    q.max = {10, 10, 10};
    KilnBuildOverlapResult r{};
    r.size = sizeof r;
    KilnBuildPropGeometry hit{};
    hit.size = sizeof hit;
    auto query = [&] { return kb::props_overlapping(&q, &hit, 1, &r); };
    assert(query() == KILN_OK && r.complete && r.count == 1 && r.scanned == 2 && hit.prop.entity == 5000);
    assert(reads == 2 && resolves == 1);
    assert(transforms == 2 && item_reads == 2);
    q.filter = KILN_BUILD_PROPS_SAVED;
    // An absent FLAG_KNOWN means save status is unverified, not that the template is unsaved.
    assert(query() == KILN_OK && !r.complete && !r.count && (r.incomplete & KILN_BUILD_OVERLAP_FILTER));
    template_flags = KILN_TEMPLATE_FLAG_KNOWN;
    assert(query() == KILN_OK && r.complete && r.count == 1);
    template_flags |= KILN_TEMPLATE_FLAG_DO_NOT_SAVE;
    assert(query() == KILN_OK && r.complete && !r.count);
    template_flags = 0;
    q.filter = KILN_BUILD_PROPS_PLACED;
    helper = true;
    reads = 0;
    assert(kb::prop_geometry(5000, &hit) == KILN_OK && (hit.flags & KILN_BUILD_GEO_MODEL) && reads == 2);
    assert(query() == KILN_OK && r.complete && r.count == 1 && r.scanned == 1);
    helper = false;
    q.min.x = -1;
    assert(query() == KILN_OK && !r.complete && r.count == 1);
    q.min.x = 0;
    queries.header.size = 192;
    assert(query() == KILN_OK && !r.complete && r.count == 1);
    queries.header.size = sizeof queries;
    for (auto* fault : {&faulty, &cycle, &expired}) {
        *fault = true;
        assert(query() != KILN_OK || !r.complete);
        *fault = false;
    }
    count = 0;
    assert(query() == KILN_OK && r.complete && r.count == 0);
    storage_world = 200;  // nonzero generation, but the component reader is still bound to another world
    assert(query() != KILN_OK || !r.complete);
    assert(kb::prop_geometry(5000, &hit) == KILN_ERR_UNAVAILABLE);
    storage_world = 100;
    entities = false;
    assert(query() != KILN_OK || !r.complete);
    entities = true;
    side = KILN_SIDE_SERVER;
    assert(query() == KILN_OK && !r.complete && !r.count);
    assert(kb::prop_geometry(5000, &hit) == KILN_OK && hit.flags == 0 && hit.model_reason == KILN_BUILD_GEO_REASON_NO_MODEL_DATA);
    side = KILN_SIDE_CLIENT;
    missing = true;
    assert(query() == KILN_OK && !r.complete);
    missing = false;
    qualified = false;
    assert(query() == KILN_OK && !r.complete);
    qualified = true;
    midstep = true;
    assert(query() == KILN_ERR_WRONG_THREAD);
    midstep = false;
    session = 0;
    assert(query() == KILN_ERR_UNAVAILABLE);
    session = 12;
    count = 3;
    assert(query() == KILN_OK && r.complete && r.count == 1);
    count = 9001;
    walks = transforms = reads = item_reads = resolves = 0;
    assert(query() == KILN_OK && r.complete && r.scanned == count && r.count == 1);
    assert(walks == 1 && reads == count && transforms == count && item_reads == count && resolves == 1);
    std::puts("prop bounds runtime: PASS");
}
