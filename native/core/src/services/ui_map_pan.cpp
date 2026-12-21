// SPDX-License-Identifier: MIT
// gate: binder localMap (the game's world map as this client draws it: pan limits keep the map view inside a mod's bounds,
// client-owned kind localMap, schema/registry/localMap.json; DESIGN 8.1 G15)
// kiln.map v5 pan limits (dev.33 lane atlas, Q7; abi/services/kiln_map.h "v5"): the world map keeps what it shows
// inside the bounds mods set, each limit for the client world it was set in (one set with no world: the next). One mid
// in the game's map view update (ui/MapViewUpdateMerge: after the game's own clamp and any zoom glide, before the pan
// and the visible rectangle are computed from the centre), acting only in the map menu's own call (its return address,
// ui/MapMenuViewUpdateReturn: the M map and the in-game menu's map tab; the update is shared with the skill tree and
// other pan-and-zoom views). It moves the centre and the drag base by the same amount, so a drag, the pad, the glide
// after a drag, a zoom about the cursor and kiln.map's CENTER all stop at the bounds. Zoom is not limited. Evidence:
// sigdb/symbols/client.d/map-pan.json (client 27234833, static only); math: ui_map_canvas_core.h.
#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

#include "ui_map_canvas_core.h"
#include "ui_values_internal.h"

namespace kiln::uivalues {
namespace {

constexpr const char* kPanRow = "map.pan_bounds";

struct PanSites {
    uintptr_t merge = 0, menu_return = 0;
    int64_t ret_slot = 0;  // rsp + this at the merge = the update's return address (map/pan.frame + 8 pushes)
    int64_t zoom = 0, size = 0, centre = 0, base = 0, frame = 0, pivot = 0;
};
PanSites g_ps;                          // map_pan_plan's (inst_mu), read on the UI thread once the mid is in
std::atomic<int> g_pan_plan{0};         // 0 not planned, 1 planned, -1 off (PanState::why says why)
std::atomic<bool> g_pan_hooked{false};  // the mid is in

struct PanLimit {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    KilnMapWorldBounds bounds{};
    uint64_t world = 0;  // the exact client session, including the next one for a menu-time registration
};
struct PanState {
    std::vector<PanLimit> limits;
    KilnHandle next = 1;
    bool have = false;            // limits not empty: `bounds` is their intersection
    KilnMapWorldBounds bounds{};
    uint64_t frames = 0, moves = 0;
    std::string why;              // why the feature is off ("" while it is not)
};
std::mutex& pan_mu() {
    static auto* m = new std::mutex;  // never destroyed: the UI thread may run the mid while the process ends
    return *m;
}
PanState& pan_state() {
    static auto* s = new PanState;
    return *s;
}

void pan_recompute_locked(PanState& s) {
    s.have = false;
    for (const PanLimit& l : s.limits) {
        if (!s.have) {
            s.bounds = l.bounds;
            s.have = true;
        } else if (!mapcanvas::intersect(s.bounds, l.bounds, &s.bounds)) {
            // not reachable: pan_limit refuses a limit that empties the intersection
            s.have = false;
            return;
        }
    }
}

// Sample under pan_mu, so a delayed caller cannot prune a newer session's limits. tick::begin_world increments
// the client counter exactly once per entry. Bind the next session now, even if the map never opens in it.
uint64_t pan_world_locked(PanState& s, bool* live) {
    uint64_t session = 0;
    if (!env().map_world || !env().map_world(&session, live)) return 0;
    const uint64_t target = *live ? session : session + 1;
    if (s.have && s.limits.front().world != target) {
        s.limits.clear();
        s.have = false;
    }
    return target;
}

void pan_set_off(const std::string& why) {
    std::lock_guard lk(pan_mu());
    pan_state().why = why;
    g_pan_plan.store(-1, std::memory_order_release);
}

// The mid (the game's UI thread, inside the map view update): view block in rsi.
void on_pan_merge_impl(uintptr_t rsp, uintptr_t view) {
    if (!rsp || !view) return;
    uintptr_t ret = 0;
    if (!game_read(rsp + static_cast<uintptr_t>(g_ps.ret_slot), &ret) || ret != g_ps.menu_return) return;
    uint64_t world = 0;
    {
        std::lock_guard lk(pan_mu());
        bool live = false;
        if (!pan_state().have) return;
        world = pan_world_locked(pan_state(), &live);
        if (!world || !live || !pan_state().have) return;
    }
    mappan::ViewNow v;
    float base[2] = {};
    const bool read = game_read(view + static_cast<uintptr_t>(g_ps.zoom), &v.zoom) &&
                      env().read(v.centre, view + static_cast<uintptr_t>(g_ps.centre), sizeof v.centre) &&
                      env().read(v.pivot, view + static_cast<uintptr_t>(g_ps.pivot), sizeof v.pivot) &&
                      env().read(v.frame, view + static_cast<uintptr_t>(g_ps.frame), sizeof v.frame) &&
                      env().read(v.size, view + static_cast<uintptr_t>(g_ps.size), sizeof v.size) &&
                      env().read(base, view + static_cast<uintptr_t>(g_ps.base), sizeof base);
    float delta[2] = {};
    bool moved = false;
    if (!read) return;
    // A worker may have removed a limit during the view reads. Use the current intersection
    // and serialize only the two guarded copies with removal and client world transitions.
    std::unique_lock lk(pan_mu());
    bool live = false;
    auto& state = pan_state();
    if (pan_world_locked(state, &live) != world || !live || !state.have ||
        !mappan::clamp(v, state.bounds, delta, &moved)) return;
    bool wrote = true, base_restored = true, centre_restored = true;
    if (moved) {
        const float centre[2] = {v.centre[0] + delta[0], v.centre[1] + delta[1]};
        const float nbase[2] = {base[0] + delta[0], base[1] + delta[1]};
        if (!std::isfinite(centre[0]) || !std::isfinite(centre[1]) || !std::isfinite(nbase[0]) ||
            !std::isfinite(nbase[1])) return;
        const uintptr_t at_centre = view + static_cast<uintptr_t>(g_ps.centre);
        const uintptr_t at_base = view + static_cast<uintptr_t>(g_ps.base);
        wrote = env().write && env().write(at_centre, centre, sizeof centre);
        if (wrote && !env().write(at_base, nbase, sizeof nbase)) {
            wrote = false;
            base_restored = env().write(at_base, base, sizeof base);
        }
        if (!wrote && env().write) centre_restored = env().write(at_centre, v.centre, sizeof v.centre);
    }
    if (!wrote) {
        state.why = "writing the world map's centre failed: pan limits are off until the game restarts";
        g_pan_plan.store(-1, std::memory_order_release);
        lk.unlock();
        if (!base_restored) logf(KILN_LOG_ERROR, "kiln.map: could not restore the drag base after a failed write");
        if (!centre_restored) logf(KILN_LOG_ERROR, "kiln.map: could not restore the centre after a failed write");
        logf(KILN_LOG_ERROR, "kiln.map: writing the map's centre failed: pan limits are off until restart");
        if (env().row_off) env().row_off(kPanRow, "writing the world map's centre failed (kiln.log)");
        return;
    }
    ++state.frames;
    if (moved) ++state.moves;
}
void KILN_CALL on_pan_merge(KilnRegisters* r, void*) {
    if (r && g_pan_plan.load(std::memory_order_acquire) == 1) on_pan_merge_impl(r->rsp, r->rsi);
}

bool pan_usable() { return env().client_side && env().client_side(); }

}  // namespace

// tick::begin_world increments the counter before publishing the pointer, and STOPPING runs before
// the pointer is cleared. A worker can sample either gap. Use the two client events as the boundaries,
// storing the number and live bit together. The host's server and prediction events never change them.
static std::atomic<uint64_t> g_map_world{0};

void KILN_CALL map_world_event(const KilnWorldEvent* event, void*) {
    if (!event || event->kind != KILN_WORLD_CLIENT) return;
    if (event->event != KILN_WORLD_STARTED && event->event != KILN_WORLD_STOPPING) return;
    const uint64_t epoch = static_cast<uint64_t>(event->session) << 1;
    std::lock_guard lk(pan_mu());
    const uint64_t previous = g_map_world.load(std::memory_order_relaxed);
    // A late event from a previous client or a duplicate stop must not retire a newer limit.
    if ((previous >> 1) > event->session ||
        ((previous >> 1) == event->session && ((previous & 1) == 0 || event->event == KILN_WORLD_STARTED))) return;
    g_map_world.store(epoch | (event->event == KILN_WORLD_STARTED), std::memory_order_release);
    auto& state = pan_state();
    if (state.have && (event->event == KILN_WORLD_STOPPING || state.limits.front().world != event->session)) {
        state.limits.clear();
        state.have = false;
    }
}

bool map_world_sample(bool lifecycle, uint64_t* session, bool* live) {
    if (!lifecycle) return false;
    const uint64_t epoch = g_map_world.load(std::memory_order_acquire);
    *session = epoch >> 1;
    *live = (epoch & 1) != 0;
    return true;
}

// plan_map (inst_mu; nothing patched): map.pan_bounds resolved, qualified for this build, and its sites and offsets sane.
void map_pan_plan() {
    PanSites p;
    std::string why, q;
    int64_t frame = 0;
    auto small = [](int64_t v, int64_t hi) { return v >= 0 && v <= hi; };
    if (!env().row_available || !env().row_available(kPanRow))
        why = "map.pan_bounds did not resolve on this build";
    else if (!env().qualified || !env().qualified(kPanRow, &q))
        why = q.empty() ? "map.pan_bounds is not qualified for this build" : q;
    else if (!env().symbol("ui/MapViewUpdateMerge", &p.merge) || !p.merge ||
             !env().symbol("ui/MapMenuViewUpdateReturn", &p.menu_return) || !p.menu_return)
        why = "map.pan_bounds: the map view update's sites did not resolve";
    else if (!env().constant("map/pan.frame", &frame) || !small(frame, 0x10000) || (frame & 7) ||
             !env().constant("map/view.zoom", &p.zoom) || !small(p.zoom, 0x1000) ||
             !env().constant("map/view.size", &p.size) || !small(p.size, 0x1000) ||
             !env().constant("map/view.centre", &p.centre) || !small(p.centre, 0x1000) ||
             !env().constant("map/view.base", &p.base) || !small(p.base, 0x1000) ||
             !env().constant("map/view.frame", &p.frame) || !small(p.frame, 0x1000) ||
             !env().constant("map/view.pivot", &p.pivot) || !small(p.pivot, 0x1000))
        why = "map.pan_bounds: the map view's offsets did not resolve or look wrong";
    else if (!env().write)
        why = "map.pan_bounds: this kiln-core cannot write the game's memory";
    if (!why.empty()) {
        pan_set_off(why);
        logf(KILN_LOG_INFO, "kiln.map: pan limits are off (%s)", why.c_str());
        return;
    }
    p.ret_slot = frame + 8 * 8;  // 8 pushes between the return address and the frame (map-pan.json)
    g_ps = p;
    g_pan_plan.store(1, std::memory_order_release);
}

// install_map, after the view's links went in (the post-frame UI tick).
void map_pan_hook() {
    if (g_pan_plan.load(std::memory_order_acquire) != 1 || g_pan_hooked.load()) return;
    const KilnResult rc =
        env().hook_mid ? env().hook_mid(g_ps.merge, "map.pan_bounds/MapViewUpdateMerge", &on_pan_merge) : KILN_ERR_UNAVAILABLE;
    if (rc != KILN_OK) {
        logf(KILN_LOG_ERROR, "kiln.map: hooking the map view update failed (%d): pan limits are off", rc);
        if (env().row_off) env().row_off(kPanRow, "hooking the world map's view update failed (kiln.log)");
        pan_set_off("hooking the world map's view update failed (kiln.log)");
        return;
    }
    g_pan_hooked = true;
    logf(KILN_LOG_INFO, "kiln.map: pan limits act on the world map's view (map.pan_bounds)");
}

void map_pan_owner_retired(KilnOwner owner) {
    std::lock_guard lk(pan_mu());
    PanState& s = pan_state();
    const size_t before = s.limits.size();
    std::erase_if(s.limits, [owner](const PanLimit& l) { return l.owner == owner; });
    if (s.limits.size() != before) pan_recompute_locked(s);
}

void map_pan_reset_for_tests() {
    std::lock_guard lk(pan_mu());
    g_map_world = 0;
    pan_state() = PanState{};
    g_ps = PanSites{};
    g_pan_plan = 0;
    g_pan_hooked = false;
}

KilnResult KILN_CALL map_pan_limit(KilnOwner owner, const KilnMapWorldBounds* bounds, KilnHandle* out) {
    try {
        if (!owner || !bounds || !out || !mapcanvas::bounds_ok(*bounds)) return KILN_ERR_INVALID_ARGUMENT;
        if (!pan_usable()) return KILN_ERR_UNAVAILABLE;
        if (!map_native_ensure() || g_pan_plan.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
        if (env().owner_alive && !env().owner_alive(owner)) return KILN_ERR_REVOKED;
        std::lock_guard lk(pan_mu());
        // Retirement may have swept this owner's entries before we acquired the lock.
        if (env().owner_alive && !env().owner_alive(owner)) return KILN_ERR_REVOKED;
        if (g_pan_plan.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
        PanState& s = pan_state();
        bool live = false;
        const uint64_t world = pan_world_locked(s, &live);
        if (!world) return KILN_ERR_UNAVAILABLE;
        KilnMapWorldBounds meet = *bounds;
        if (s.have && !mapcanvas::intersect(s.bounds, *bounds, &meet)) return KILN_ERR_BUFFER_TOO_SMALL;
        s.limits.push_back({s.next++, owner, *bounds, world});
        s.bounds = meet;
        s.have = true;
        *out = s.limits.back().handle;
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_pan_limit_remove(KilnHandle limit) {
    try {
        std::lock_guard lk(pan_mu());
        PanState& s = pan_state();
        bool live = false;
        pan_world_locked(s, &live);  // even if the session is unreadable, explicit release still works
        const size_t before = s.limits.size();
        std::erase_if(s.limits, [limit](const PanLimit& l) { return l.handle == limit; });
        if (!limit || s.limits.size() == before) return KILN_ERR_NOT_FOUND;
        pan_recompute_locked(s);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

// since 1.0: what pan_limit set, by its handle (Map.PanLimitOf). Never another world's: the read prunes as remove does.
KilnResult KILN_CALL map_pan_limit_info(KilnHandle limit, KilnMapPanLimitInfo* out) {
    try {
        if (!limit || !out || out->size < sizeof(KilnMapPanLimitInfo)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lk(pan_mu());
        PanState& s = pan_state();
        bool live = false;
        const uint64_t world = pan_world_locked(s, &live);
        for (const PanLimit& l : s.limits) {
            if (l.handle != limit) continue;
            // a retiring owner's limits are as good as gone (map_pan_owner_retired takes them next)
            if (env().owner_alive && !env().owner_alive(l.owner)) return KILN_ERR_NOT_FOUND;
            KilnMapPanLimitInfo r{};
            r.size = sizeof r;
            r.flags = world && !live ? KILN_MAP_PAN_LIMIT_NEXT_WORLD : 0u;
            r.owner = l.owner;
            r.bounds = l.bounds;
            const uint32_t keep = out->size;
            std::memcpy(out, &r, sizeof r);
            out->size = keep;
            return KILN_OK;
        }
        return KILN_ERR_NOT_FOUND;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_pan_info(KilnMapPanInfo* out) {
    try {
        if (!out || out->size < sizeof(KilnMapPanInfo)) return KILN_ERR_INVALID_ARGUMENT;
        KilnMapPanInfo r{};
        r.size = sizeof r;
        std::string why;
        if (!pan_usable()) {
            why = "pan limits act on a client's world map: this is a server";
        } else if (!map_native_ensure()) {
            why = map_refused() ? "kiln.map's map view is off on this build (kiln.log says why)"
                                : "the map view or its UI tick is unavailable";
        }
        {
            std::lock_guard lk(pan_mu());
            PanState& s = pan_state();
            if (why.empty() && g_pan_plan.load(std::memory_order_acquire) < 0) why = s.why;
            bool live = false;
            if (why.empty() && !pan_world_locked(s, &live)) why = "the client world session is unavailable";
            r.limits = static_cast<uint32_t>(s.limits.size());
            if (s.have) r.bounds = s.bounds;
            r.frames = s.frames;
            r.moves = s.moves;
            r.state = !why.empty() ? KILN_MAP_PAN_OFF : s.have ? KILN_MAP_PAN_ACTIVE : KILN_MAP_PAN_IDLE;
        }
        if (!why.empty()) std::snprintf(r.reason, sizeof r.reason, "%s", why.c_str());
        std::memcpy(out, &r, sizeof r);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

}  // namespace kiln::uivalues
