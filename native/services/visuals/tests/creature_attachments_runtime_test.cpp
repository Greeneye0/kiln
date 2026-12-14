// SPDX-License-Identifier: MIT
// Production enumeration, backed by in-memory service tables and a reflected slot layout.
#include <cassert>
#include "../creature_attachments.cpp"

bool kvis::seh::copy_in(uintptr_t addr, void* dst, size_t n) {
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}

namespace {
KilnWorldBoundedFindApi complete_world{};
auto& world = complete_world.base;
bool bad_slot_map = false;
KilnSpawnApi spawn{};
KilnModelRefApi model{};
KilnWorldLifetimeInternalApi life{};
uint64_t session = 7;
uintptr_t core_world = 100, storage_world = 100;
uint32_t spawn_state = KILN_SPAWN_WORLD_RUNNING;
bool layout_ok = true, replace_child = false, replace_parent = false, parent_unreadable = false, missing_type = false;
uint32_t child_epoch = 0, parent_epoch = 0, stray_parent = 7000, row_state = 0, row_reason = 0;
uint32_t side = KILN_SIDE_CLIENT, serial = 3, visits = 0;
bool conflicting_model = false, wrong_template = false;
bool midstep = false, child = true, stray = false, unreadable = false, truncated = false, fail_model = false;
struct Slot { uint32_t target; uint8_t point; } slot{5000, 1};

const void* service(KilnStr key, uint32_t) {
    std::string_view name(key.ptr, key.len);
    if (name == KILN_WORLD_SERVICE) return &complete_world;
    if (name == KILN_MODEL_REF_SERVICE) return &model;
    if (name == KILN_WORLD_LIFETIME_INTERNAL_SERVICE) return &life;
    if (name == KILN_SPAWN_SERVICE) return &spawn;
    return nullptr;
}
}  // namespace

int main() {
    KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    api.on_tick_thread = [] { return true; };
    api.server_world = [] { return core_world; };
    api.feature = [](KilnStr) { return true; };
    world.server_world = [] { return storage_world; };
    spawn.world_state = [] { return spawn_state; };
    model.status = [](KilnModelRefStatus* s) -> KilnResult { s->layout_ok = layout_ok; return KILN_OK; };
    api.side = [] { return side; };
    world.header = {sizeof complete_world, KILN_WORLD_VERSION};
    world.game_world_session = [](uint32_t k) { return k == KILN_WORLD_SERVER ? session : uint64_t{0}; };
    world.in_program = [] { return uint32_t(midstep); };
    world.entity_count = [] { return 200u; };
    world.find = [](uint32_t hash, KilnEntity* out, uint32_t cap, uint32_t* count) -> KilnResult {
        if (bad_slot_map && hash == kav::ecs_hash("ServerSlotAttachment")) return KILN_ERR_NOT_FOUND;
        assert(cap >= 200);
        *count = child ? 1 : 0;
        out[0] = 6000;  // both slot queries see it
        if (stray) out[(*count)++] = 6001;  // a helper record on another creature
        return KILN_OK;
    };
    complete_world.find_bounded = [](uint32_t hash, KilnEntity* out, uint32_t cap, uint32_t slots, uint32_t* count) -> KilnResult {
        assert(slots >= cap);
        return world.find(hash, out, cap, count);
    };
    world.component = [](KilnEntity, uint32_t hash, uint32_t* n) -> const void* {
        if (hash != kav::ecs_hash("ServerSlotAttachment")) return nullptr;
        *n = truncated ? 2 : sizeof slot;
        return &slot;
    };
    life.header = {sizeof life, KILN_WORLD_LIFETIME_INTERNAL_VERSION};
    life.ready = [](char*, size_t) -> KilnResult { return KILN_OK; };
    life.current = [](KilnEntity id, uint32_t* out) -> KilnResult {
        *out = serial + (id == 6000 ? child_epoch : parent_epoch);
        return KILN_OK;
    };
    life.same = [](KilnEntity id, uint32_t inc) -> int32_t {
        return inc == serial + (id == 6000 ? child_epoch : parent_epoch);
    };
    model.header = {sizeof model, KILN_MODEL_REF_VERSION};
    model.resolve = [](const KilnModelRef* ref, KilnModelDescriptor* d) -> KilnResult {
        if (replace_child) ++child_epoch;
        d->flags = KILN_MODEL_HAS_TEMPLATE | KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_BOUNDS | KILN_MODEL_HAS_GEOMETRY;
        std::memcpy(d->template_guid, ref->template_guid, sizeof d->template_guid);
        d->model_guid[0] = 7;
        d->generation = 1;
        d->source = KILN_MODEL_SOURCE_RESOURCE;
        d->lod_count = d->mesh_count = d->material_count = 1;
        if (conflicting_model) d->flags |= KILN_MODEL_EMPTY;
        if (wrong_template) ++d->template_guid[0];
        return fail_model ? KILN_ERR_NOT_FOUND : KILN_OK;
    };
    spawn.header = {sizeof spawn, KILN_SPAWN_VERSION};
    spawn.entity_info = [](KilnEntity id, KilnEntitySnapshot* s) -> KilnResult {
        if (id == 5000 && parent_unreadable) return KILN_ERR_UNAVAILABLE;
        if (id == 5000 && replace_parent) ++parent_epoch;
        if (id == 6001) {  // kiln.spawn names the record's parent but answers NOT_FOUND without template and pose
            s->parent = stray_parent;
            return KILN_ERR_NOT_FOUND;
        }
        if (id == 6000) {
            ++visits;
            if (unreadable) return KILN_ERR_UNAVAILABLE;
            s->parent = 5000;
        }
        s->has_template = 1;
        s->template_guid.b[0] = 2;
        return KILN_OK;
    };
    spawn.template_get = [](const KilnGuid*, KilnTemplateInfo* ti) -> KilnResult {
        if (missing_type) return KILN_ERR_UNAVAILABLE;
        ti->kind = KILN_TEMPLATE_CREATURE;
        return KILN_OK;
    };
    kav::attachments_init(&api, 1);
    kav::g_layout_state = 1;
    kav::g_layout.slot_off = offsetof(Slot, point);
    kav::g_layout.target_off = offsetof(Slot, target);
    kav::g_layout.slots.add(1, "HandR");
    KilnVisualsAttachmentList result{};
    result.size = sizeof result;
    KilnVisualsAttachment row{};
    row.size = sizeof row;
    auto list = [&] { return kav::creature_attachments(5000, &row, 1, &result); };
    assert(list() == KILN_OK && result.ok && result.total == 1 && visits == 1);
    const auto first = row;
    ++serial;
    assert(list() == KILN_OK && result.ok && row.child == first.child && row.incarnation != first.incarnation);
    --serial;
    ++session;
    assert(list() == KILN_OK && result.ok && row.incarnation == first.incarnation && row.session != first.session);
    session = 0;
    assert(list() == KILN_OK && !result.ok);
    session = 9;
    slot.target = 8000;
    assert(list() == KILN_OK && result.ok && !result.total);
    slot.target = 0;
    for (auto* fault : {&truncated, &unreadable, &fail_model, &conflicting_model, &wrong_template}) {
        *fault = true;
        assert(list() == KILN_OK && !result.ok && result.reason);
        *fault = false;
    }
    assert(list() == KILN_OK && result.ok && row.session == 9);
    // A slotted helper record that belongs to another creature (or to no record at all) is not this creature's child.
    stray = true;
    for (uint32_t other : {7000u, 0u}) {
        stray_parent = other;
        assert(list() == KILN_OK && result.ok && result.total == 1 && row.child == 6000);
    }
    stray_parent = 5000;  // this creature's own child without template or pose cannot be told: no list
    assert(list() == KILN_OK && !result.ok && result.reason == KILN_VISUALS_ATTACH_SERVICES);
    stray = false;
    for (auto* replace : {&replace_child, &replace_parent}) {
        *replace = true;
        assert(list() == KILN_OK && !result.ok && result.reason == KILN_VISUALS_ATTACH_INCARNATION);
        *replace = false;
    }
    for (auto* fault : {&parent_unreadable, &missing_type}) {
        *fault = true;
        assert(list() == KILN_OK && !result.ok && result.reason == KILN_VISUALS_ATTACH_SERVICES);
        *fault = false;
    }
    midstep = true;
    assert(list() == KILN_ERR_WRONG_THREAD);
    midstep = false;
    child = false;
    assert(list() == KILN_OK && result.ok && !result.total);
    // An unreadable map for one slot type and zero matches for the other cannot prove an empty list.
    bad_slot_map = true;
    assert(list() == KILN_OK && !result.ok && result.reason == KILN_VISUALS_ATTACH_SERVICES);
    bad_slot_map = false;
    world.header.size = sizeof(KilnWorldApi);
    assert(list() == KILN_OK && !result.ok);
    world.header.size = sizeof complete_world;
    ++session;  // STOPPING also advances game_world_session, so it stays nonzero in the menu.
    core_world = 0;
    assert(list() == KILN_OK && !result.ok && result.reason == KILN_VISUALS_ATTACH_NO_WORLD);
    core_world = 200;
    assert(list() == KILN_OK && !result.ok);
    storage_world = core_world;
    spawn_state = KILN_SPAWN_WORLD_LOADING;
    assert(list() == KILN_OK && !result.ok);
    spawn_state = KILN_SPAWN_WORLD_RUNNING;
    layout_ok = false;
    assert(list() == KILN_OK && !result.ok);
    layout_ok = true;
    assert(list() == KILN_OK && result.ok && !result.total);
    side = KILN_SIDE_SERVER;
    assert(list() == KILN_OK && !result.ok && result.reason == KILN_VISUALS_ATTACH_MODEL);
    // The row says why: a dedicated server is the wrong side for model data, not a missing service.
    KilnCapsApi caps{};
    caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr) -> KilnResult {
        if (std::string_view(name.ptr, name.len) == "visuals.creature_attachments") row_state = state, row_reason = reason;
        return KILN_OK;
    };
    kav::attachments_ready(&caps);
    assert(row_state == KILN_CAP_UNAVAILABLE && row_reason == KILN_CAP_REASON_WRONG_SIDE);
    std::puts("attachment enumeration runtime: PASS");
}
