// SPDX-License-Identifier: MIT
// Real resolver table with substituted services. No game memory or renderer.
#include <cassert>
#include <string_view>
#include "../model_ref.cpp"

bool kvis::seh::copy_in(uintptr_t addr, void* dst, size_t n) {
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}

namespace {
const KilnModelRefApi* resolver;
KilnWorldApi world{};
KilnGamedataApi gd{};
KilnWorldLifetimeInternalApi life{};
KilnSpawnApi spawn{};
KilnContentApi content{};
bool tick = true;
uint64_t session = 7, content_generation = 1;
uint32_t incarnation = 9;
uint8_t model = 6;
bool end_during_read = false;
uint32_t row_state = 0;
std::string row_text;
const void* service(KilnStr key, uint32_t) {
    std::string_view name(key.ptr, key.len);
    if (name == KILN_WORLD_SERVICE) return &world;
    if (name == KILN_CONTENT_SERVICE) return &content;
    if (name == KILN_GAMEDATA_SERVICE) return &gd;
    if (name == KILN_WORLD_LIFETIME_INTERNAL_SERVICE) return &life;
    if (name == KILN_SPAWN_SERVICE) return &spawn;
    return nullptr;
}
}  // namespace

int main() {
    KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    api.on_tick_thread = [] { return tick; };
    api.on_world_thread = [](uint32_t k) { return tick && k == KILN_WORLD_SERVER; };
    api.side = [] { return uint32_t{KILN_SIDE_CLIENT}; };
    api.register_service = [](KilnOwner, KilnStr, const void* t) -> KilnResult {
        resolver = static_cast<const KilnModelRefApi*>(t);
        return KILN_OK;
    };
    world.header = {sizeof world, KILN_WORLD_VERSION};
    world.game_world_session = [](uint32_t k) { return k == KILN_WORLD_SERVER ? session : uint64_t{0}; };
    content.header = {sizeof content, KILN_CONTENT_VERSION};
    content.status = [](KilnContentStatus* out) -> KilnResult { out->generation = content_generation; return KILN_OK; };
    life.header = {sizeof life, KILN_WORLD_LIFETIME_INTERNAL_VERSION};
    life.ready = [](char*, size_t) -> KilnResult { return KILN_OK; };
    life.same = [](uint32_t, uint32_t serial) -> int32_t { return incarnation == serial; };
    gd.header = {sizeof gd, KILN_GAMEDATA_VERSION};
    gd.find = [](uint32_t, KilnStr, KilnGdEntry* out) -> KilnResult { out->guid[0] = 2; return KILN_OK; };
    gd.get = [](uint32_t, uint32_t, KilnStr, KilnContentValue* out, KilnContentValue*) -> KilnResult {
        if (!tick) return KILN_ERR_WRONG_THREAD;
        if (end_during_read) ++session;
        out->type = KILN_CV_GUID;
        out->guid[0] = model;
        return KILN_OK;
    };
    spawn.header = {sizeof spawn, KILN_SPAWN_VERSION};
    spawn.entity_info = [](KilnEntity, KilnEntitySnapshot* s) -> KilnResult {
        s->has_template = 1;
        s->template_guid.b[0] = 2;
        return KILN_OK;
    };
    assert(kmr::model_ref_register(&api, 1) == KILN_OK);
    KilnModelRef ref{};
    ref.size = sizeof ref;
    ref.kind = KILN_MODEL_REF_ITEM;
    ref.item_id = 1;
    KilnModelDescriptor d{};
    d.size = sizeof d;
    assert(resolver->resolve(&ref, &d) == KILN_OK && d.model_guid[0] == 6);
    tick = false;
    assert(resolver->resolve(&ref, &d) == KILN_ERR_WRONG_THREAD);
    tick = true;
    auto initial = d.generation;
    model = 8;  // a reversible game data edit does not reload a content pack
    assert(resolver->resolve(&ref, &d) == KILN_OK && d.model_guid[0] == 8);
    assert(d.generation != initial);
    auto before = resolver->generation();
    ++content_generation;
    assert(resolver->generation() != before);
    // The client and server worlds can be alive together, or the server storage may lag rehosting.
    api.server_world = [] { return uintptr_t{100}; };
    world.server_world = [] { return uintptr_t{100}; };
    spawn.world_state = [] { return uint32_t{KILN_SPAWN_WORLD_RUNNING}; };
    world.in_program = [] { return 0u; };
    ref.kind = KILN_MODEL_REF_LIVE;
    ref.entity = 2222;
    ref.serial = incarnation;
    ref.session = session;
    assert(resolver->resolve(&ref, &d) == KILN_OK && (d.flags & KILN_MODEL_LIVE));
    ref.world_kind = KILN_WORLD_CLIENT;  // v1 has no client incarnation ledger: refused, never resolved as the server's
    assert(resolver->resolve(&ref, &d) == KILN_ERR_INVALID_ARGUMENT && !d.flags);
    ref.world_kind = KILN_WORLD_SERVER;
    world.server_world = [] { return uintptr_t{200}; };
    assert(resolver->resolve(&ref, &d) != KILN_OK && !d.flags);
    world.server_world = api.server_world;
    spawn.world_state = [] { return uint32_t{KILN_SPAWN_WORLD_LOADING}; };
    assert(resolver->resolve(&ref, &d) != KILN_OK && !d.flags);
    spawn.world_state = [] { return uint32_t{KILN_SPAWN_WORLD_RUNNING}; };
    world.in_program = [] { return 1u; };
    assert(resolver->resolve(&ref, &d) == KILN_ERR_WRONG_THREAD && !d.flags);
    world.in_program = [] { return 0u; };
    life.ready = [](char*, size_t) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    assert(resolver->resolve(&ref, &d) == KILN_ERR_UNAVAILABLE && !d.flags);
    life.ready = [](char*, size_t) -> KilnResult { return KILN_OK; };
    life.header.size = sizeof(KilnServiceHeader);
    assert(resolver->resolve(&ref, &d) == KILN_ERR_UNAVAILABLE);
    life.header.size = sizeof life;
    ++incarnation;
    assert(resolver->resolve(&ref, &d) == KILN_ERR_NOT_FOUND && d.flags == 0);
    ref.serial = incarnation;
    end_during_read = true;
    assert(resolver->resolve(&ref, &d) == KILN_ERR_NOT_FOUND && d.flags == 0);
    end_during_read = false;
    assert(resolver->resolve(&ref, &d) == KILN_ERR_NOT_FOUND);
    ref.session = 0;
    assert(resolver->resolve(&ref, &d) == KILN_ERR_INVALID_ARGUMENT);
    ref.kind = KILN_MODEL_REF_TEMPLATE;
    ref.template_guid[0] = 2;
    gd.get = [](uint32_t, uint32_t, KilnStr, KilnContentValue*, KilnContentValue*) -> KilnResult {
        return KILN_ERR_NOT_FOUND;
    };
    assert(resolver->resolve(&ref, &d) == KILN_OK && d.reason == KILN_MODEL_REASON_LAYOUT &&
           !(d.flags & KILN_MODEL_NO_RESOURCE));
    gd.get_json = [](uint32_t, uint32_t, KilnStr, char* detail, size_t cap, size_t*) -> KilnResult {
        std::snprintf(detail, cap, R"({"error":"no component ModelResource"})");
        return KILN_ERR_NOT_FOUND;
    };
    assert(resolver->resolve(&ref, &d) == KILN_OK && (d.flags & KILN_MODEL_NO_RESOURCE));
    // A dedicated server keeps identity but its row text names the boxes it cannot give.
    KilnCapsApi caps{};
    caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr text) -> KilnResult {
        if (std::string_view(name.ptr, name.len) == "visuals.model_ref") row_state = state, row_text.assign(text.ptr, text.len);
        return KILN_OK;
    };
    api.side = [] { return uint32_t{KILN_SIDE_SERVER}; };
    kmr::model_ref_report(&caps);
    assert(row_state == KILN_CAP_AVAILABLE && row_text.find("dedicated server") != std::string::npos);
    std::puts("model-ref runtime: PASS");
}
