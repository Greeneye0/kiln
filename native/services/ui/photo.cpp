// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, worker calls and order)
// gate: binder localRender (client photo, via named GF links and copied kiln.world rows)
// gate: raw-function continuations published by kiln.gate.functions only.
#include <windows.h>
#include "photo.h"
#include "photo_draw.h"
#include "render_texture.h"
#include "frame_stages.h"
#include "ui.h"
#include "game_functions/players.g.h"
#include "game_functions/camera.g.h"
#include "game_functions/render.g.h"
#include "services/kiln_client.h"
#include "services/kiln_world.h"
#include "kiln_game_enum.hpp"
#include <cstring>
#include <vector>

namespace kui::photo {
namespace {
namespace gf = kiln::gate::functions;
using Body = float (*)();
using Equipment = uint8_t (*)(void*, uint8_t);
using View = void* (*)(void*, void*, void*, void*, void*);
struct Link {
    KilnHandle handle{};
    void* next{};
    template<class Fn> Fn continuation() const { return reinterpret_cast<Fn>(next); }
};
Link body, equipment, view;
Link primary, project, inner_view, capture;
std::atomic<const Hooks*> hooks{};
std::atomic<bool> hide_requested{};
KilnHandle watch{};
std::atomic<bool> installed{};
std::atomic<int64_t> area_offset{};
bool area_loaded(uintptr_t client) {
    const auto offset = area_offset.load();
    if (!client || offset <= 0 || client > UINTPTR_MAX - uintptr_t(offset)) return false;
    __try { return *reinterpret_cast<const uint8_t*>(client + offset) == 1; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
float threshold() {
    const auto id = active();
    const auto native = body.continuation<Body>()();
    return hide_requested.load() && workers.observe(id, false, now_ms()) ? 1e30f : native;
}
uint8_t hide(void* camera, uint8_t mode) {
    const auto id = active();
    const auto native = equipment.continuation<Equipment>()(camera, mode);
    return hide_requested.load() && workers.observe(id, true, now_ms()) ? 1 : native;
}
void* borrow(void* result, void* scene, void* context, void* input, void* target) {
    const auto id = active();
    const auto next = view.continuation<View>();
    auto* f = stages::current;
    if (!id || !f || f->kind != stages::Kind::primary || scene != f->scene ||
        context != f->context || input != f->input || target != f->target)
        return next(result, scene, context, input, target);
    stages::Borrow scope(stages::Kind::photo);
    scope.frame = *f;
    scope.frame.kind = stages::Kind::photo;
    scope.frame.photo = id;
    scope.frame.area_ready = area_loaded(f->client);
    return next(result, scene, context, input, target);
}
bool copy_field(void* dest, const void* source, size_t size, size_t offset = 0) {
    if (!source || uintptr_t(source) > UINTPTR_MAX - size - offset) return false;
    __try { std::memcpy(dest, static_cast<const uint8_t*>(source) + offset, size); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
constexpr auto view_bytes = offsetof(kphoto::View, kind) + 1;
// kiln-game-value: sigdb qualified/render.primary_frame checks both ends of the copy at input+56.
constexpr size_t view_offset = 56;
bool unchanged(const Visit& visit, float pass_near = 0) {
    kphoto::View now{}, expected = visit.draw.view;
    if (pass_near) expected.near_plane = pass_near;
    return copy_field(&now, visit.frame.input, view_bytes, view_offset) &&
           !std::memcmp(&now, &expected, view_bytes);
}
void projection(void* output, const void* descriptor) {
    using Project = void (*)(void*, const void*);
    auto* v = visiting;
    const auto next = project.continuation<Project>();
    if (!v || !v->inside || stages::current != &v->frame) {
#if defined(__clang__)
        [[clang::musttail]]
#endif
        return next(output, descriptor);
    }
    Perspective p{};
    constexpr size_t bytes = offsetof(Perspective, reverse) + 1;
    const bool valid = !v->projected && !v->frame.photo_passes &&
                       copy_field(&p, descriptor, bytes) && unchanged(*v);
    next(output, descriptor);
    Perspective after{};
    float matrix[16]{}, pass_near{};
    if (!valid || v->projected || !copy_field(&after, descriptor, bytes) || std::memcmp(&p, &after, bytes) ||
        !copy_field(matrix, output, sizeof matrix) || !perspective(p, v->draw, matrix, pass_near) || !unchanged(*v, pass_near))
        v->failed = true;
    else {
        v->projected = true;
        v->draw.aspect = p.aspect;
    }
}
void* innermost(void* r, void* s, void* c, void* i, void* t) {
    auto* v = visiting;
    const auto next = inner_view.continuation<View>();
    if (!v || stages::current != &v->frame) return next(r,s,c,i,t);
    if (v->inside || v->returned || !v->same(r,s,c,i,t) || !unchanged(*v)) {
        v->failed = true;
        return next(r,s,c,i,t);
    }
    v->inside = true;
    void* answer = next(r,s,c,i,t);
    v->inside = false;
    v->returned = answer == r && unchanged(*v) && stages::photo_complete(v->frame, r);
    if (!v->returned) v->failed = true;
    return answer;
}
void* camera_view(void* r, void* s, void* c, void* i, void* t) {
    auto* v = visiting;
    auto* f = stages::current;
    const auto next = view.continuation<View>();
    const auto* sink = hooks.load();
    if (!v || !sink || !f || f->kind != stages::Kind::primary || !v->id || v->id != active())
        return next(r,s,c,i,t);
    if (v->frame.photo || !v->same(r,s,c,i,t) || f->scene != s || f->context != c || f->input != i ||
        f->target != t || !unchanged(*v)) {
        v->failed = true;
        return next(r,s,c,i,t);
    }
    v->frame = *f;
    v->frame.kind = stages::Kind::photo;
    v->frame.photo = v->id;
    v->frame.area_ready = area_loaded(f->client);
    if (!sink->enter(*v)) {
        v->failed = true;
        return next(r,s,c,i,t);
    }
    stages::Scope scope(&v->frame);
    return next(r,s,c,i,t);
}
void* primary_view(void* r, void* s, void* c, void* i, void* t) {
    const auto next = primary.continuation<View>();
    const auto* sink = hooks.load();
    const auto id = active();
    if (!sink || !id || visiting || stages::current) return next(r,s,c,i,t);
    Visit visit{};
    visit.id = id;
    visit.result = r;
    visit.frame.scene = s;
    visit.frame.context = c;
    visit.frame.input = i;
    visit.frame.target = t;
    if (!copy_field(&visit.draw.view, i, view_bytes, view_offset)) return next(r,s,c,i,t);
    struct Scope { ~Scope() { visiting = nullptr; } } scope;
    visiting = &visit;
    void* answer = next(r,s,c,i,t);
    if (answer != r || !unchanged(visit) || !stages::photo_complete(visit.frame, r)) visit.failed = true;
    sink->returned(visit);
    return answer;
}
void frame_ready(const gf::camera::visualFrameReady::tap_frameReady::Event& ev) {
    if (const auto* sink = hooks.load())
        if (auto id = active()) sink->ready(id, uintptr_t(ev.renderer));
}
#ifdef _WIN32
PTP_TIMER timer{};
void CALLBACK timeout(PTP_CALLBACK_INSTANCE, void*, PTP_TIMER) {
    // The callback may already be queued at cancellation. Recheck the current
    // generation and deadline under the texture lock before doing anything.
    if (const auto id = deadline_id.load()) rtex::expire_photo(id);
}
#endif
} // namespace

void schedule(uint64_t delay) {
#ifdef _WIN32
    if (!timer) return;
    ULARGE_INTEGER ticks;
    ticks.QuadPart = 0 - delay * 10000; // relative, 100 ns
    FILETIME due{ticks.LowPart, ticks.HighPart};
    SetThreadpoolTimer(timer, delay ? &due : nullptr, 0, 0);
#else
    (void)delay; // host fixture advances the fake clock explicitly
#endif
}
bool linked() { return installed.load(); }
void disconnect() {
    schedule(0);
    hide_requested.store(false);
    hooks.store(nullptr);
    for (Link* l : {&primary, &capture, &project, &inner_view, &view, &equipment, &body}) {
        if (l->handle) gf::bound()->unsubscribe(l->handle);
        l->handle = 0;
    }
    if (watch) stages::read(g_owner, watch, nullptr);
    watch = 0;
    installed.store(false);
}
static bool install(const Hooks* sink, bool hide_local) {
    auto* api = gf::bound();
    constexpr char qualified[] = "qualified/render.primary_frame";
    if (sink && (!g_api->feature || !g_api->feature({qualified, sizeof qualified - 1}))) return false;
    if (!api || api->header.size < offsetof(KilnGateFunctionsApi, wrap) + sizeof api->wrap ||
        !api->wrap || !api->unsubscribe) return false;
#ifdef _WIN32
    if (!timer) timer = CreateThreadpoolTimer(&timeout, nullptr, nullptr);
    if (!timer) return false;
#endif
    int64_t offset{};
    constexpr char key[] = "ui/client.area_ready";
    if (!g_api->constant || g_api->constant({key, sizeof key - 1}, &offset) != KILN_OK || offset <= 0) return false;
    area_offset.store(offset);
    KilnRenderStages status{};
    status.size = sizeof status;
    KilnHookOrder order{};
    order.size = sizeof order;
    order.priority = 50; // inside the stage identifier, outside ordinary subscribers
    auto add = [&](Link& l, uint32_t id, auto fn) {
        return api->wrap(g_owner, id, &order, reinterpret_cast<void*>(fn), &l.next, &l.handle) == KILN_OK;
    };
    if (stages::watch(g_owner, KILN_RENDER_AFTER_SCENE, &watch) != KILN_OK ||
        stages::read(g_owner, watch, &status) != KILN_OK || !status.supported ||
        (hide_local && (!add(body, gf::render::hideThreshold::kStableId, &threshold) ||
                        !add(equipment, gf::players::equipmentVisibility::kStableId, &hide))) ||
        !add(view, gf::render::view::kStableId, sink ? &camera_view : &borrow)) {
        disconnect();
        return false;
    }
    if (sink) {
        using Primary = gf::render::primaryFrame::call_primaryView;
        using Projection = gf::render::sceneDraw::call_sceneProjection;
        using Ready = gf::camera::visualFrameReady::tap_frameReady;
        // Inspect the source lens before the camera's innermost level link,
        // and the returned matrix and temporary pass number after it.
        order.priority = INT32_MIN + 1;
        auto observer = Ready::observe<&frame_ready>(g_owner, -200);
        capture.handle = observer.detach();
        if (!capture.handle || !add(inner_view, gf::render::view::kStableId, &innermost) ||
            Projection::wrap(g_owner, &order, reinterpret_cast<void*>(&projection), &project.next, &project.handle) != KILN_OK ||
            Primary::wrap(g_owner, &order, reinterpret_cast<void*>(&primary_view), &primary.next, &primary.handle) != KILN_OK) {
            disconnect();
            return false;
        }
        hooks.store(sink);
    }
    // An earlier hide link may still be entering after unsubscribe. The new
    // request's generation alone cannot authorize it during a portrait.
    hide_requested.store(hide_local);
    installed.store(true);
    return true;
}
bool connect() { return install(nullptr, true); }
bool connect_camera(const Hooks& sink, bool hide_local) { return install(&sink, hide_local); }

// Silence is ambiguous. Ask the client ECS about the same linked visual entities
// the equipment system processes. Missing layout, partial query or a changed
// entity is never evidence of absence. Nothing from the query survives this call.
bool no_equipment(uint32_t session) try {
    if (!g_api || !g_api->service) return false;
    auto service = [](const char* name, uint32_t v) { return g_api->service({name, std::strlen(name)}, v); };
    const auto* client = static_cast<const KilnClientApi*>(service(KILN_CLIENT_SERVICE, KILN_CLIENT_VERSION));
    const auto* world = static_cast<const KilnWorldApi*>(service(KILN_WORLD_SERVICE, 4));
    KilnClientState state{};
    state.size = sizeof state;
    if (!client || client->header.size < offsetof(KilnClientApi, state) + sizeof(void*) || !client->state ||
        !world || world->header.size < offsetof(KilnWorldApi, ecs_snapshot) + sizeof(void*) ||
        !world->ecs_query || !world->ecs_snapshot || !world->component_hash ||
        client->state(&state) != KILN_OK || !state.local_player || state.client_session != session) return false;
    const auto* types = kiln::game_enum::types(g_api);
    uint64_t offset{};
    uint32_t size{};
    if (!types || !kiln::game_enum::field(types, "keen::ecs::DespawnLink", "parentEntityId", &offset, &size) ||
        size != sizeof state.local_player) return false;
    const uint32_t hashes[] = {world->component_hash({"VisualEquipment", 15}), world->component_hash({"DespawnLink", 11})};
    KilnEcsQueryRequest q{};
    q.size = sizeof q;
    q.world_kind = KILN_WORLD_CLIENT;
    q.component_count = 2;
    q.components = hashes;
    std::vector<KilnObjectRef> rows(32);
    uint32_t count{};
    if (!hashes[0] || !hashes[1]) return false;
    auto query = [&] { return world->ecs_query(g_owner, &q, rows.data(), uint32_t(rows.size()), &count, nullptr); };
    auto rc = query();
    if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
        rows.resize(count);
        rc = query();
    }
    if (rc != KILN_OK || count > rows.size()) return false;
    for (uint32_t i = 0; i < count; ++i) {
        uint8_t link[64]{};
        uint32_t bytes{};
        if (world->ecs_snapshot(g_owner, rows.data() + i, hashes[1], link, sizeof link, &bytes) != KILN_OK ||
            offset > bytes || bytes - offset < size || !std::memcmp(link + offset, &state.local_player, size)) return false;
    }
    // Even a complete walk can straddle a respawn in the same client session.
    KilnClientState after{};
    after.size = sizeof after;
    return client->state(&after) == KILN_OK && after.client_session == session &&
           after.generation == state.generation && after.local_player == state.local_player;
} catch (...) {
    return false;
}
} // namespace kui::photo
