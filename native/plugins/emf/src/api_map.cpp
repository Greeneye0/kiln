// SPDX-License-Identifier: MIT
// EMF v34 map cursor/clicks and v35 fog/game-map snapshots on kiln.map, kiln.ui and kiln.markers.map.
// Clicks run inline on the window thread and always pass to the game. Fog is copied only on the main thread,
// at most twice a second while requested in the last ten seconds; every public query reads a session-scoped copy.
#include <intrin.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <memory>

#include <functional>

#include "canvas_host.h"
#include "map_services.h"

namespace kemf {
namespace {
constexpr uint64_t kViewFreshMs = 120;  // EMF map_input.h, kMapGestureFreshMs
constexpr uint64_t kFogRefreshMs = 500, kFogKeepMs = 10000;

bool current_client(KilnClientState* out) {
    *out = {};
    out->size = sizeof *out;
    return g_side != KILN_SIDE_SERVER && S.client && S.client->state && S.client->state(out) == KILN_OK &&
           g_api && g_api->world && g_api->world(KILN_WORLD_CLIENT);
}

bool map_view(KilnMapView* out) {
    *out = {};
    out->size = sizeof *out;
    const auto* api = map_services::map();
    if (!api || api->header.size < offsetof(KilnMapApi, view) + sizeof(api->view) || !api->view ||
        api->view(out) != KILN_OK || !(out->flags & KILN_MAP_VIEW_OPEN) || out->age_ms > kViewFreshMs)
        return false;
    KilnClientState st{};
    return current_client(&st) && out->session == st.client_session;
}

bool on_map(const KilnMapView& v, double x, double z) {
    if (!std::isfinite(x) || !std::isfinite(z) || !(v.world_width > 0) || !(v.world_depth > 0) ||
        x < 0 || z < 0 || x > v.world_width || z > v.world_depth)
        return false;
    if (!(v.flags & KILN_MAP_VIEW_CLIP)) return true;  // EMF uses the whole map where no clip is known
    const double ux = v.map_x + x / v.world_width * v.map_width;
    const double uy = v.map_y + (1.0 - z / v.world_depth) * v.map_height;
    return v.clip_width > 0 && v.clip_height > 0 && ux >= v.clip_x && uy >= v.clip_y &&
           ux <= v.clip_x + v.clip_width && uy <= v.clip_y + v.clip_height;
}

bool api_map_cursor(double* x, double* z) {
    note_call("map_cursor");
    if (!x || !z) return false;
    const auto* api = map_services::map();
    if (api && api->header.size >= offsetof(KilnMapApi, cursor) + sizeof(api->cursor) && api->cursor) {
        KilnClientState st{};
        return current_client(&st) && api->cursor(x, z) == KILN_OK;
    }
    KilnMapView v{};
    if (!map_view(&v) || !(v.flags & KILN_MAP_VIEW_CURSOR) || !on_map(v, v.cursor_x, v.cursor_z)) return false;
    *x = v.cursor_x;
    *z = v.cursor_z;
    return true;
}

struct ClickListener {
    Mod* mod;
    EmfMapClickCallback cb;
    void* user;
    std::atomic<bool> live{true};
    ClickListener(Mod* m, EmfMapClickCallback c, void* u) : mod(m), cb(c), user(u) {}
};
std::mutex g_click_mu;
std::vector<std::shared_ptr<ClickListener>> g_clicks;
KilnHandle g_pointer = 0;
bool g_stopped = false;

uint32_t KILN_CALL on_pointer(const KilnUiPointerPress* p, void*) {
    if (!p || p->size < sizeof *p || (p->button != 1 && p->button != 3)) return KILN_UI_POINTER_PASS;
    KilnMapView v{};
    if (!map_view(&v) || !(v.flags & KILN_MAP_VIEW_PIXELS) || !(v.map_width > 0) || !(v.map_height > 0) ||
        !(v.pixels_per_unit > 0) || !(p->client_width > 0) || !(p->client_height > 0)) return KILN_UI_POINTER_PASS;
    const double vw = v.viewport_width + 2.0 * v.viewport_x, vh = v.viewport_height + 2.0 * v.viewport_y;
    if (!(vw > 0) || !(vh > 0)) return KILN_UI_POINTER_PASS;
    const double kx = p->client_width / vw, ky = p->client_height / vh;
    const double ux = (p->x / kx - v.viewport_x) / v.pixels_per_unit;
    const double uy = (p->y / ky - v.viewport_y) / v.pixels_per_unit;
    const double x = (ux - v.map_x) / v.map_width * v.world_width;
    const double z = (1.0 - (uy - v.map_y) / v.map_height) * v.world_depth;
    if (!on_map(v, x, z)) return KILN_UI_POINTER_PASS;
    EmfMapClick click{};
    click.size = sizeof click;
    click.button = p->button == 1 ? 0u : 1u;
    click.mods = ((p->mods & KILN_UI_MOD_SHIFT) ? EMF_MAP_SHIFT : 0u) |
                 ((p->mods & KILN_UI_MOD_CTRL) ? EMF_MAP_CTRL : 0u) |
                 ((p->mods & KILN_UI_MOD_ALT) ? EMF_MAP_ALT : 0u);
    click.x = x;
    click.z = z;
    std::vector<std::shared_ptr<ClickListener>> listeners;
    {
        std::lock_guard lock(g_click_mu);
        if (g_stopped) return KILN_UI_POINTER_PASS;
        listeners = g_clicks;
    }
    for (const auto& l : listeners) {
        if (!l->live.load()) continue;
        ContextScope scope(l->mod, nullptr, false);  // input thread, never a world callback
        struct Call { const ClickListener* listener; const EmfMapClick* click; } call{l.get(), &click};
        if (!guarded(l->mod, "a map click callback", [](void* p) {
                const auto& c = *static_cast<Call*>(p);
                c.listener->cb(c.click, c.listener->user);
            }, &call)) l->live.store(false);
    }
    return KILN_UI_POINTER_PASS;
}

bool api_on_map_click(EmfMapClickCallback cb, void* user) {
    note_call("on_map_click");
    if (!cb) return false;
    Mod* m = caller_mod(_ReturnAddress());
    if (g_side == KILN_SIDE_SERVER) {
        // The listener limit and registration result are process-wide in EMF, even without a game window.
        std::lock_guard lock(g_click_mu);
        if (g_stopped || g_clicks.size() >= 16) return false;
        g_clicks.push_back(std::make_shared<ClickListener>(m, cb, user));
        return true;
    }
    if (!S.ui || S.ui->header.size < offsetof(KilnUiApi, subscribe_pointer_press) + sizeof(S.ui->subscribe_pointer_press) ||
        !S.ui->subscribe_pointer_press || !S.ui->unsubscribe) {
        unsupported(m, "on_map_click", "kiln.ui pointer presses are not available");
        return false;
    }
    // Start the native view capture before the first press. No frame is required to register, as on EMF.
    if (const auto* api = map_services::map();
        api && api->header.size >= offsetof(KilnMapApi, view) + sizeof(api->view) && api->view) {
        KilnMapView v{};
        v.size = sizeof v;
        api->view(&v);
    } else {
        unsupported(m, "on_map_click", "kiln.map is not available");
        return false;
    }
    std::lock_guard lock(g_click_mu);
    if (g_stopped || g_clicks.size() >= 16) return false;
    if (!g_pointer && (S.ui->subscribe_pointer_press(g_owner, &on_pointer, nullptr, &g_pointer) != KILN_OK || !g_pointer)) {
        g_pointer = 0;
        return false;
    }
    g_clicks.push_back(std::make_shared<ClickListener>(m, cb, user));
    return true;
}

struct FogSnapshot {
    KilnMapFog info{};
    uint32_t generation = 0;
    uint64_t taken_ms = 0;
    double world_width = 0;
    std::vector<uint8_t> bytes;
};
std::mutex g_fog_mu;
std::shared_ptr<const FogSnapshot> g_fog;
std::atomic<uint64_t> g_fog_asked{0};

// The fog copy of this moment for this client world and session, null without one. Asking keeps the copy fresh.
std::shared_ptr<const FogSnapshot> current_fog() {
    g_fog_asked.store(now_ms());
    KilnClientState st{};
    if (!current_client(&st)) return nullptr;
    std::shared_ptr<const FogSnapshot> snap;
    {
        std::lock_guard lock(g_fog_mu);
        snap = g_fog;
    }
    if (!snap || snap->generation != st.generation || snap->info.session != st.client_session) return nullptr;
    return snap;
}

// 0 unexplored .. 1 explored at a world point; outside the map 0.
float fog_value(const FogSnapshot& snap, double x, double z) {
    const auto& f = snap.info;
    const double width = snap.world_width;
    if (std::isfinite(x) && std::isfinite(z) && x >= 0 && z >= 0 && x < width && z <= f.world_depth) {
        const double row = (f.world_depth - z) / f.texel_metres;
        const double col = x / f.texel_metres;
        if (row >= 0 && row < f.height && col < f.width)
            return snap.bytes[static_cast<size_t>(row) * f.width + static_cast<size_t>(col)] / 255.0f;
    }
    return 0;
}

bool api_fog_at(double x, double z, float* explored) {
    note_call("fog_at");
    if (g_side == KILN_SIDE_SERVER) return false;
    g_fog_asked.store(now_ms());
    if (!explored) return false;
    const auto snap = current_fog();
    if (!snap) return false;
    *explored = fog_value(*snap, x, z);
    return true;
}

uint32_t api_map_markers(EmfGameMarker* out, uint32_t cap) {
    note_call("map_markers");
    std::vector<KilnMarkerGameRowDetail> rows;
    if (!map_services::game_rows(&rows)) return 0;
    rows.erase(std::remove_if(rows.begin(), rows.end(), [](const KilnMarkerGameRowDetail& row) { return !row.entity || !row.marker.type; }), rows.end());
    const auto count = static_cast<uint32_t>(std::min<size_t>(rows.size(), 512));
    for (uint32_t i = 0; out && i < cap && i < count; ++i) {
        const auto& r = rows[i].marker;
        EmfGameMarker marker{};
        marker.size = sizeof marker;
        marker.type = r.type;
        // The game's original list, before Kiln's HIDE/SHOW/RETYPE presentation rules (as EMF captures it).
        marker.flags = r.visibility == KILN_MARKER_GAME_VISIBLE || r.visibility == KILN_MARKER_GAME_COMPLETED
                           ? EMF_GAME_MARKER_SHOWN : 0u;
        marker.x = r.position.x;
        marker.y = r.position.y;
        marker.z = r.position.z;
        out[i] = marker;
    }
    return count;
}
}  // namespace

// A canvas's FOG command (canvas_host.cpp): the copy of this moment, kept by the sampler for as long as it is used.
bool fog_source(std::function<float(double, double)>* out) {
    if (g_side == KILN_SIDE_SERVER) return false;
    const auto snap = current_fog();
    if (!snap) return false;
    *out = [snap](double x, double z) { return fog_value(*snap, x, z); };
    return true;
}

void fill_map(EmfApi* t) {
    t->map_cursor = &api_map_cursor;
    t->on_map_click = &api_on_map_click;
    t->fog_at = &api_fog_at;
    t->map_markers = &api_map_markers;
}

void map_client_step() {
    if (g_side == KILN_SIDE_SERVER) return;
    const uint64_t now = now_ms(), asked = g_fog_asked.load();
    if (!asked || now < asked || now - asked >= kFogKeepMs) return;
    KilnClientState st{};
    const auto* api = map_services::map();
    if (!current_client(&st) || !S.client->on_client_thread || !S.client->on_client_thread() || !api ||
        api->header.size < offsetof(KilnMapApi, fog_read) + sizeof(api->fog_read) || !api->fog || !api->fog_read) return;
    {
        std::lock_guard lock(g_fog_mu);
        if (g_fog && g_fog->generation == st.generation && g_fog->info.session == st.client_session &&
            now >= g_fog->taken_ms && now - g_fog->taken_ms < kFogRefreshMs) return;
    }
    auto next = std::make_shared<FogSnapshot>();
    auto& f = next->info;
    f.size = sizeof f;
    const bool have = api->fog(&f) == KILN_OK && (f.flags & (KILN_MAP_FOG_READ | KILN_MAP_FOG_PRESENT)) ==
                     (KILN_MAP_FOG_READ | KILN_MAP_FOG_PRESENT) && f.session == st.client_session &&
                     std::isfinite(f.texel_metres) && f.texel_metres > 0 && std::isfinite(f.world_depth) && f.world_depth > 0 &&
                     f.width && f.height;
    if (!have) {
        std::lock_guard lock(g_fog_mu);
        g_fog.reset();
        return;
    }
    next->world_width = double(f.width) * f.texel_metres; // legacy hosts lack the exact extent tail
    const bool exact = api->header.size >= offsetof(KilnMapApi, fog_extent) + sizeof(api->fog_extent) && api->fog_extent;
    if (exact) {
        KilnMapFogExtent extent{}; extent.size = sizeof extent;
        if (api->fog_extent(&extent) != KILN_OK || extent.session != f.session || extent.world_depth != f.world_depth ||
            !std::isfinite(extent.world_width) || !(extent.world_width > 0) || extent.world_width > next->world_width) {
            std::lock_guard lock(g_fog_mu); g_fog.reset(); return;
        }
        next->world_width = extent.world_width;
    }
    next->bytes.resize(size_t(f.width) * f.height);
    // fog_read's format limit is 4096 texels a side per request, not a limit on a mod's map.
    for (uint32_t y = 0; y < f.height; y += std::min(4096u, f.height - y))
        for (uint32_t x = 0; x < f.width; x += std::min(4096u, f.width - x))
            if (api->fog_read(x, y, std::min(4096u, f.width - x), std::min(4096u, f.height - y),
                              next->bytes.data() + size_t(y) * f.width + x, f.width) != KILN_OK) return;
    KilnClientState after{};
    KilnMapFog check{};
    check.size = sizeof check;
    if (!current_client(&after) || after.generation != st.generation || after.client_session != st.client_session ||
        api->fog(&check) != KILN_OK || check.session != f.session || check.width != f.width || check.height != f.height ||
        check.texel_metres != f.texel_metres || check.world_depth != f.world_depth) return;
    if (exact) {
        KilnMapFogExtent after{}; after.size = sizeof after;
        if (api->fog_extent(&after) != KILN_OK || after.session != f.session || after.world_width != next->world_width ||
            after.world_depth != f.world_depth) return;
    }
    next->generation = st.generation;
    next->taken_ms = now;
    std::lock_guard lock(g_fog_mu);
    g_fog = std::move(next);
}

void map_world_stopping(uint8_t kind) {
    if (kind != KILN_WORLD_CLIENT) return;
    std::lock_guard lock(g_fog_mu);
    g_fog.reset();
    g_fog_asked.store(0);
}

void map_shutdown() {
    KilnHandle pointer = 0;
    {
        std::lock_guard lock(g_click_mu);
        g_stopped = true;
        for (const auto& l : g_clicks) l->live.store(false);
        g_clicks.clear();
        pointer = g_pointer;
        g_pointer = 0;
    }
    // Unsubscribe outside the lock: it waits for a callback already in flight.
    if (pointer && S.ui && S.ui->unsubscribe) S.ui->unsubscribe(pointer);
    map_world_stopping(KILN_WORLD_CLIENT);
}
}  // namespace kemf
