// SPDX-License-Identifier: MIT
// Real resolver table with substituted services. No game memory or renderer.
#include <cassert>
#include <string_view>
#include "../model_ref.cpp"
#include "model_fixture.h"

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
KilnAssetsApi assets{};
Model render_model;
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
    if (name == KILN_ASSETS_SERVICE && assets.resource_data) return &assets;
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
    // The public model box is available before a prop exists. Resolve only the exact
    // name, preserve an off-centre pivot, and never expose stale data on refusal.
    KilnVisualsModelBox box{};
    constexpr KilnStr lamp{"Prop_Lamp", 9};
    gd.find = [](uint32_t, KilnStr, KilnGdEntry* out) -> KilnResult {
        out->guid[0] = 2;
        out->name = {"Prop_Lamp", 9};
        return KILN_OK;
    };
    gd.get = [](uint32_t, uint32_t, KilnStr, KilnContentValue* out, KilnContentValue*) -> KilnResult {
        if (!tick) return KILN_ERR_WRONG_THREAD;
        out->type = KILN_CV_GUID;
        out->guid[0] = 8;
        return KILN_OK;
    };
    tick = true;
    assert(kmr::model_bounds(0, lamp, &box) == KILN_ERR_UNAVAILABLE); // dedicated, no RenderModel
    api.side = [] { return uint32_t{KILN_SIDE_CLIENT}; };
    assert(kmr::model_bounds(0, lamp, &box) == KILN_ERR_UNAVAILABLE); // no assets yet
    assets.header = {sizeof assets, KILN_ASSETS_VERSION};
    assets.resource_data = [](const KilnAssetKey* key, const void** p, size_t* n) -> KilnResult {
        if (key->guid[0] != 8) return KILN_ERR_NOT_FOUND;
        *p = render_model.b.data();
        *n = render_model.b.size();
        return KILN_OK;
    };
    kmr::g_layout = layout();
    kmr::g_layout_state.store(1);
    float lo[3] = {-3.5f, 2, -1}, hi[3] = {5, 15, 2};
    render_model = make({3}, {{0, 1}}, false, lo, hi);
    assert(kmr::model_bounds(0, lamp, &box) == KILN_OK);
    assert(!std::memcmp(box.local_min, lo, sizeof lo) && !std::memcmp(box.local_max, hi, sizeof hi));
    assert(kmr::model_bounds(5, {}, &box) == KILN_OK);
    assert(kmr::model_bounds(0, {"prop_lamp", 9}, &box) == KILN_ERR_NOT_FOUND);
    assert(!box.local_min[0] && !box.local_max[1]);
    assert(kmr::model_bounds(0, {}, &box) == KILN_ERR_INVALID_ARGUMENT);
    assert(kmr::model_bounds(5, lamp, &box) == KILN_ERR_INVALID_ARGUMENT);
    assert(kmr::model_bounds(0, lamp, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    assert(kmr::model_bounds(0, {nullptr, 1}, &box) == KILN_ERR_INVALID_ARGUMENT);
    assert(kmr::model_bounds(0, {"Prop_Lamp\0X", 11}, &box) == KILN_ERR_INVALID_ARGUMENT);
    char oversized[128]{};
    assert(kmr::model_bounds(0, {oversized, sizeof oversized}, &box) == KILN_ERR_INVALID_ARGUMENT);
    tick = false;
    assert(kmr::model_bounds(0, lamp, &box) == KILN_ERR_WRONG_THREAD);
    tick = true;
    render_model = make({0}, {{0, 1}}, false, lo, hi);
    assert(kmr::model_bounds(0, lamp, &box) != KILN_OK); // empty mesh
    render_model.b.resize(8);
    assert(kmr::model_bounds(5, {}, &box) != KILN_OK);

    // describe: the same facts from a model's bytes the game has not loaded (kiln.vfx judges a mod's cooked file with it)
    {
        const Model file = make({3}, {{0, 1}}, true, lo, hi);
        KilnModelDescriptor f{};
        f.size = sizeof f;
        assert(resolver->describe(file.b.data(), file.b.size(), &f) == KILN_OK && !f.reason && f.generation == 0);
        assert((f.flags & KILN_MODEL_HAS_MODEL) && (f.flags & KILN_MODEL_SKINNED) && (f.flags & KILN_MODEL_HAS_GEOMETRY));
        assert(!std::memcmp(f.local_min, lo, sizeof lo) && !std::memcmp(f.local_max, hi, sizeof hi));
        assert(resolver->describe(file.b.data(), 8, &f) == KILN_OK && f.reason == KILN_MODEL_REASON_LAYOUT &&
               !(f.flags & (KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_EMPTY)));
        assert(resolver->describe(nullptr, 8, &f) == KILN_ERR_INVALID_ARGUMENT);
        assert(resolver->describe(file.b.data(), file.b.size(), nullptr) == KILN_ERR_INVALID_ARGUMENT);
        f.size = 4;
        assert(resolver->describe(file.b.data(), file.b.size(), &f) == KILN_ERR_INVALID_ARGUMENT);
        f.size = sizeof f;
        kmr::g_layout_state.store(2);  // kiln.types names no RenderModel layout on this build
        assert(resolver->describe(file.b.data(), file.b.size(), &f) == KILN_ERR_UNAVAILABLE && f.reason == KILN_MODEL_REASON_LAYOUT && !f.flags);
        kmr::g_layout_state.store(1);
    }

    // Mutable bounds, flat (zero-thickness) authored boxes, missing model assets, disappearing cached keys,
    // and off-tick rejection even when gamedata would otherwise miss.
    float flat_lo[3] = {-0.25f, 6.0f, 0.121f}, flat_hi[3] = {0.25f, 6.0f, 0.36f};
    render_model = make({3}, {{0, 1}}, false, flat_lo, flat_hi);
    assert(kmr::model_bounds(0, lamp, &box) == KILN_OK);
    assert(!std::memcmp(box.local_min, flat_lo, sizeof flat_lo) && !std::memcmp(box.local_max, flat_hi, sizeof flat_hi));

    auto gen_before_box_edit = resolver->generation();
    float grown_lo[3] = {-1.0f, 0.0f, -1.0f}, grown_hi[3] = {2.0f, 4.0f, 2.0f};
    render_model = make({3}, {{0, 1}}, false, grown_lo, grown_hi);
    assert(kmr::model_bounds(0, lamp, &box) == KILN_OK);
    assert(!std::memcmp(box.local_min, grown_lo, sizeof grown_lo) && !std::memcmp(box.local_max, grown_hi, sizeof grown_hi));
    assert(resolver->generation() != gen_before_box_edit);

    // Missing RenderModel resource reports NOT_FOUND (not UNAVAILABLE) and zeroes out.
    auto saved_resource_data = assets.resource_data;
    assets.resource_data = [](const KilnAssetKey*, const void**, size_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    assert(kmr::model_bounds(0, lamp, &box) == KILN_ERR_NOT_FOUND);
    assert(!box.local_min[0] && !box.local_max[1]);
    assets.resource_data = saved_resource_data;

    // Template with NO_MODEL (zero guid) and NO_RESOURCE both report NOT_FOUND.
    auto saved_get = gd.get;
    gd.get = [](uint32_t, uint32_t, KilnStr, KilnContentValue* out, KilnContentValue*) -> KilnResult {
        if (!tick) return KILN_ERR_WRONG_THREAD;
        out->type = KILN_CV_GUID;
        std::memset(out->guid, 0, sizeof out->guid);
        return KILN_OK;
    };
    assert(kmr::model_bounds(0, lamp, &box) == KILN_ERR_NOT_FOUND);
    gd.get = [](uint32_t, uint32_t, KilnStr, KilnContentValue*, KilnContentValue*) -> KilnResult {
        return tick ? KILN_ERR_NOT_FOUND : KILN_ERR_WRONG_THREAD;
    };
    assert(kmr::model_bounds(0, lamp, &box) == KILN_ERR_NOT_FOUND);
    gd.get = saved_get;

    // Previously cached portable key disappearing must evict cache and advance generation.
    assert(kmr::model_bounds(0, lamp, &box) == KILN_OK);
    auto gen_before_vanish = resolver->generation();
    auto saved_find = gd.find;
    gd.find = [](uint32_t, KilnStr, KilnGdEntry*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    assert(kmr::model_bounds(0, lamp, &box) == KILN_ERR_NOT_FOUND);
    assert(resolver->generation() != gen_before_vanish);
    // Off-tick call must still report WRONG_THREAD even when gamedata find misses.
    tick = false;
    assert(kmr::model_bounds(0, lamp, &box) == KILN_ERR_WRONG_THREAD);
    tick = true;
    gd.find = saved_find;
    assert(kmr::model_bounds(0, lamp, &box) == KILN_OK);

    std::puts("model-ref runtime: PASS");
}
