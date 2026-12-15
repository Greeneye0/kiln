// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: EMF packages as Gate sub-owners emf:<mod>; their writes through the services' owned members and binders, in-place component writes by diff, write_memory as raw entries; reads through Kiln's services)
// The v35 player_view adapter and the canvas functions. The complete EmfApi table's fill_map (api_map.cpp) replaces this
// file's safe fog_at/map_markers defaults with kiln.map / kiln.markers.map snapshots. canvas_set and canvas_draw keep the
// calling mod's canvases in the store of canvas_host.cpp: the game draws a MAP command through kiln.map's canvases, Kiln.Ui
// draws the rest through the private service kiln.emf.canvas (canvas_service.h). A dedicated server has no screen: both are
// unavailable there.
//
// player_view: kiln.client's local player and CurrentTransform, on that world's thread, or the latest client-step
// copy for other threads. Heading is the orientation's forward (0,0,1); camera yaw is kiln.render's camera.
// world_size is still Embervale's default 10240 m; this adapter does not consume the optional fog copy.
#include <intrin.h>

#include <atomic>

#include "buffs_model.h"
#include "canvas_host.h"
#include "emf_internal.h"
#include "services/kiln_render.h"

namespace kemf {

void view_client_step(EmfWorld* client);

namespace {

constexpr const char* kFogWhy = "kiln.map fog snapshots are unavailable";
constexpr const char* kMarkersWhy = "kiln.markers.map snapshots are unavailable";
constexpr const char* kCanvasWhy = "canvases are drawn on a player's screen: a dedicated server has none";
constexpr uint64_t kKeepMs = 10000;

const KilnRenderApi* render() {
    static const KilnRenderApi* const r = []() -> const KilnRenderApi* {
        auto* s = static_cast<const KilnRenderApi*>(g_api->service(kstr(KILN_RENDER_SERVICE), 1));
        return s && s->header.size >= offsetof(KilnRenderApi, camera) + sizeof(void*) && s->camera ? s : nullptr;
    }();
    return r;
}

struct Snap {
    bool ok = false;
    double pos[3] = {};
    float q[4] = {};
    uint32_t generation = 0;
    KilnEntity player = 0;
};
std::mutex g_mutex;
Snap g_snap;
std::atomic<uint64_t> g_asked_ms{0};

bool client_state(KilnClientState* st) {
    *st = KilnClientState{};
    st->size = sizeof *st;
    return S.client && S.client->state && S.client->state(st) == KILN_OK;
}

// The entity's CurrentTransform in `w` (on that world's thread).
bool read_transform(EmfWorld* w, KilnEntity e, Snap* s) {
    if (!w || !e) return false;
    uint64_t size = 0;
    const void* p = component_of(w, fnv1a("keen::ecs::CurrentTransform"), e, &size);
    uint8_t t[40];
    if (!p || size < sizeof t || !seh_copy(t, p, sizeof t)) return false;
    int64_t fixed[3];
    std::memcpy(fixed, t, sizeof fixed);
    for (int i = 0; i < 3; ++i) s->pos[i] = view::metres(fixed[i]);
    std::memcpy(s->q, t + 24, sizeof s->q);
    s->player = e;
    s->ok = true;
    return true;
}

bool read_now(const KilnClientState& st, Snap* s) {
    if (S.client && S.client->on_client_thread && S.client->on_client_thread())
        return read_transform(reinterpret_cast<EmfWorld*>(g_api->world(KILN_WORLD_CLIENT)), st.local_player, s);
    if (st.session == KILN_SESSION_HOST && g_api->on_tick_thread())
        return read_transform(reinterpret_cast<EmfWorld*>(g_api->world(KILN_WORLD_SERVER)), st.local_player, s);
    return false;
}

bool api_player_view(EmfPlayerView* out) {
    note_call("player_view");
    if (!out || g_side == KILN_SIDE_SERVER) return false;  // the dedicated server has no player of its own
    g_asked_ms.store(now_ms(), std::memory_order_relaxed);
    KilnClientState st;
    if (!client_state(&st) || !st.local_player) return false;  // the main menu, or before the player is known
    Snap s;
    if (!read_now(st, &s)) {
        std::lock_guard lock(g_mutex);
        s = g_snap;
        if (!s.ok || s.generation != st.generation || s.player != st.local_player) return false;
    }
    EmfPlayerView v{};
    v.size = sizeof v;
    v.x = s.pos[0];
    v.y = s.pos[1];
    v.z = s.pos[2];
    v.heading_deg = view::heading_from_quat(s.q[0], s.q[1], s.q[2], s.q[3]);
    if (const KilnRenderApi* r = render()) {
        KilnRenderCamera cam{};
        cam.size = sizeof cam;
        if (r->camera(&cam) == KILN_OK && cam.valid) {
            v.camera_yaw_deg = view::heading_from_quat(cam.rotation[0], cam.rotation[1], cam.rotation[2], cam.rotation[3]);
            v.flags |= EMF_VIEW_CAMERA;
        }
    }
    v.world_size = view::kDefaultWorldSize;
    view::copy_view(v, out);
    return true;
}

bool api_fog_at(double, double, float*) {
    unsupported(caller_mod(_ReturnAddress()), "fog_at", kFogWhy);
    return false;
}

uint32_t api_map_markers(EmfGameMarker*, uint32_t) {
    unsupported(caller_mod(_ReturnAddress()), "map_markers", kMarkersWhy);
    return 0;
}

bool api_canvas_set(const char* id, const EmfCanvas* c) {
    Mod* m = caller_mod(_ReturnAddress());
    note_call("canvas_set");
    if (g_side == KILN_SIDE_SERVER) {
        unsupported(m, "canvas_set", kCanvasWhy);
        return false;
    }
    return canvas_api_set(m, id, c);
}

bool api_canvas_draw(const char* id, const EmfCanvasCmd* cmds, uint32_t count) {
    Mod* m = caller_mod(_ReturnAddress());
    note_call("canvas_draw");
    if (g_side == KILN_SIDE_SERVER) {
        unsupported(m, "canvas_draw", kCanvasWhy);
        return false;  // an unknown canvas
    }
    return canvas_api_draw(m, id, cmds, count);
}

}  // namespace

// After each client step, on the main thread: the copy for other threads, while a mod asks.
void view_client_step(EmfWorld* client) {
    if (g_side == KILN_SIDE_SERVER) return;
    canvas_client_step();  // the kiln.map canvases of the canvases' MAP commands
    if (minimap_markers_follow())  // a minimap marker that follows an entity is where that entity is now
        minimap_follow_step([client](uint32_t entity, double* x, double* z) {
            Snap s;
            if (!read_transform(client, entity, &s)) return false;
            *x = s.pos[0];
            *z = s.pos[2];
            return true;
        });
    const uint64_t asked = g_asked_ms.load(std::memory_order_relaxed);
    if (!asked || now_ms() - asked > kKeepMs) return;
    KilnClientState st;
    Snap s;
    const bool ok = client_state(&st) && st.local_player && read_transform(client, st.local_player, &s);
    s.generation = st.generation;
    std::lock_guard lock(g_mutex);
    g_snap = ok ? s : Snap{};
}

void fill_view(EmfApi* t) {
    t->player_view = &api_player_view;
    t->fog_at = &api_fog_at;
    t->map_markers = &api_map_markers;
    t->canvas_set = &api_canvas_set;
    t->canvas_draw = &api_canvas_draw;
}

}  // namespace kemf
