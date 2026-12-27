// SPDX-License-Identifier: MIT
// gate: binder localMap (the game's world map as this client draws it: the unexplored area's colour and opacity, the
// terrain left out, the player arrows' tint, client-owned kind localMap, schema/registry/localMap.json; DESIGN 8.1 G15)
// kiln.map since 1.0 (kiln#453 points 6, 7 and 8; abi/services/kiln_map.h "map.fog_look"): how the world map looks.
//   mid ui/MapFogColour     the unexplored area's colour, three floats the game just stored (rax)
//   mid ui/MapFogQuad       its quad's vertex colour, where the opacity goes, in the draw's frame ([rbp + map/fog.quad])
//   mid ui/MapTerrainLayer  the terrain's start: with a visible layer that hides the terrain, on to ui/MapTerrainSkip, where
//                           the game's own two tests right before go when there is no terrain
//   mid ui/MapArrowDraw     one player arrow is ready: its colour is a u32 in the frame ([rbp + map/arrow.colour])
// The mids go in at the UI tick after a mod first asked for that part. They act in the map screen's own draw only: a map
// canvas and another caller's draw keep the game's look. Each reads one atomic value and takes no lock a mod can hold.
// Evidence: sigdb/symbols/client.d/map-look.json (static only), docs/re/map.md section 17.
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <initializer_list>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "ui_values_internal.h"

namespace kiln::uivalues {
namespace {

constexpr const char* kFogLookRow = "map.fog_look";
constexpr const char* kTerrainRow = "map.hide_terrain";
constexpr const char* kArrowRow = "map.arrow_tint";
constexpr uint32_t kFogParts = KILN_MAP_LOOK_FOG_COLOUR | KILN_MAP_LOOK_FOG_OPACITY;
constexpr uint32_t kArrowParts = KILN_MAP_LOOK_OWN_ARROW | KILN_MAP_LOOK_OTHER_ARROWS;
constexpr uint32_t kLookParts = kFogParts | kArrowParts;

struct LookSites {
    uintptr_t fog_colour = 0, fog_quad = 0, terrain = 0, terrain_skip = 0, arrow = 0;
    int64_t grey = 0, quad = 0, arrow_colour = 0;
};
LookSites g_ks;                          // map_look_plan's (inst_mu), read by the mids once they are in
std::atomic<uint32_t> g_can{0};          // KILN_MAP_LOOK_* parts that work here (planned, and no hook refused)
std::atomic<uint32_t> g_look_wanted{0};  // parts a mod asked for: only then do their mids go in
std::atomic<uint32_t> g_look_hooked{0};  // parts whose mids are in

struct Look {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    KilnMapLook look{};
};
struct LookState {
    std::vector<Look> list;  // oldest first
    KilnHandle next = 1;
    std::string why_fog, why_terrain, why_arrow;
};
std::mutex& look_mu() {
    static auto* m = new std::mutex;  // never destroyed: the UI thread may run a mid while the process ends
    return *m;
}
LookState& looks() {
    static auto* s = new LookState;
    return *s;
}

// What shows, for the mids. Three colours packed into one word, so a mid never sees half of a change: bit 63 says a mod
// sets it, 21 bits each.
constexpr uint64_t kSet = 1ull << 63;
constexpr float kFine = 2097151.0f;  // 21 bits
std::atomic<uint64_t> g_fog_colour{0};
std::atomic<uint32_t> g_fog_alpha{0};                  // 0x100 | alpha, 0: the game's
std::atomic<uint64_t> g_own_arrow{0}, g_other_arrows{0};  // kSet | colour, 0: the game's

uint64_t pack(const KilnMapLook& l) {
    auto f = [](float v) { return static_cast<uint64_t>(std::lround(std::clamp(v, 0.0f, 1.0f) * kFine)); };
    return kSet | f(l.fog_red) | (f(l.fog_green) << 21) | (f(l.fog_blue) << 42);
}

const Look* newest_locked(const LookState& s, uint32_t part) {
    for (auto it = s.list.rbegin(); it != s.list.rend(); ++it)
        if (it->look.flags & part) return &*it;
    return nullptr;
}
void publish_locked(const LookState& s) {
    const Look* c = newest_locked(s, KILN_MAP_LOOK_FOG_COLOUR);
    const Look* o = newest_locked(s, KILN_MAP_LOOK_FOG_OPACITY);
    const Look* own = newest_locked(s, KILN_MAP_LOOK_OWN_ARROW);
    const Look* others = newest_locked(s, KILN_MAP_LOOK_OTHER_ARROWS);
    g_fog_colour = c ? pack(c->look) : 0;
    g_fog_alpha = o ? 0x100u | static_cast<uint32_t>(std::lround(o->look.fog_opacity * 255.0f)) : 0u;
    g_own_arrow = own ? kSet | own->look.own_arrow : 0;
    g_other_arrows = others ? kSet | others->look.other_arrows : 0;
}

// ---- the mids (the UI thread, inside the game's map draw) ----

void KILN_CALL on_fog_colour(KilnRegisters* r, void*) {
    if (!(g_look_hooked.load(std::memory_order_acquire) & KILN_MAP_LOOK_FOG_COLOUR)) return;
    const uint64_t v = g_fog_colour.load(std::memory_order_acquire);
    if (!v || !r || !r->rax || !map_screen_draw()) return;
    constexpr uint64_t kMask = (1u << 21) - 1;
    const float rgb[3] = {static_cast<float>(v & kMask) / kFine, static_cast<float>((v >> 21) & kMask) / kFine,
                          static_cast<float>((v >> 42) & kMask) / kFine};
    if (env().write) env().write(r->rax, rgb, sizeof rgb);
}
void KILN_CALL on_fog_quad(KilnRegisters* r, void*) {
    if (!(g_look_hooked.load(std::memory_order_acquire) & KILN_MAP_LOOK_FOG_OPACITY)) return;
    const uint32_t v = g_fog_alpha.load(std::memory_order_acquire);
    if (!v || !r || !r->rbp || !map_screen_draw()) return;
    // the game's white with the look's opacity: red in the low byte, alpha in the high one
    const uint32_t colour = 0x00ffffffu | ((v & 0xffu) << 24);
    if (env().write) env().write(r->rbp + static_cast<uintptr_t>(g_ks.quad), &colour, sizeof colour);
}
void KILN_CALL on_terrain(KilnRegisters* r, void*) {
    if (!r || !map_screen_draw() || !map_layers_hide_terrain()) return;
    r->rip = g_ks.terrain_skip;
}
void KILN_CALL on_arrow(KilnRegisters* r, void*) {
    const uint64_t own = g_own_arrow.load(std::memory_order_acquire), others = g_other_arrows.load(std::memory_order_acquire);
    if (!(own | others) || !r || !r->rbp || !map_screen_draw()) return;
    uint8_t is_own = 0;
    if (!game_read(r->r14 + r->rdi, &is_own)) return;
    const uint64_t v = is_own ? own : others;
    if (!v) return;
    const uint32_t colour = static_cast<uint32_t>(v);
    if (env().write) env().write(r->rbp + static_cast<uintptr_t>(g_ks.arrow_colour), &colour, sizeof colour);
}

// ---- plan and hooks ----

std::string look_row(const char* row) {
    std::string q;
    if (!env().row_available || !env().row_available(row)) return std::string(row) + " did not resolve on this build";
    if (!env().qualified || !env().qualified(row, &q))
        return q.empty() ? std::string(row) + " is not qualified for this build" : q;
    if (!env().write) return std::string(row) + ": this kiln-core cannot write the game's memory";
    return {};
}

bool look_ok(const KilnMapLook* l) {
    if (!l || l->size < sizeof(KilnMapLook) || !(l->flags & kLookParts) || (l->flags & ~kLookParts)) return false;
    auto unit = [](float v) { return std::isfinite(v) && v >= 0 && v <= 1; };
    if ((l->flags & KILN_MAP_LOOK_FOG_COLOUR) && !(unit(l->fog_red) && unit(l->fog_green) && unit(l->fog_blue))) return false;
    return !(l->flags & KILN_MAP_LOOK_FOG_OPACITY) || unit(l->fog_opacity);
}

// The mids of one group; false: refused, and the group is off until the game restarts.
bool hook_group(uint32_t parts, const char* row, std::string LookState::*why, std::initializer_list<std::pair<uintptr_t, KilnMidFn>> mids) {
    for (const auto& [target, fn] : mids) {
        const KilnResult rc = env().hook_mid ? env().hook_mid(target, row, fn) : KILN_ERR_UNAVAILABLE;
        if (rc == KILN_OK) continue;
        g_can.fetch_and(~parts);
        {
            std::lock_guard lk(look_mu());
            looks().*why = std::string(row) + ": hooking the map's draw failed (kiln.log)";
        }
        logf(KILN_LOG_ERROR, "kiln.map: hooking the map's draw failed (%d): %s is off until the game restarts", rc, row);
        if (env().row_off) env().row_off(row, "hooking the world map's draw failed (kiln.log)");
        return false;
    }
    g_look_hooked.fetch_or(parts);
    logf(KILN_LOG_INFO, "kiln.map: a mod changes how the world map looks (%s)", row);
    return true;
}

}  // namespace

// plan_map (inst_mu; nothing patched).
void map_look_plan() {
    LookSites s;
    uint32_t can = 0;
    std::string fog = look_row(kFogLookRow);
    if (fog.empty() && (!sig_symbol("ui/MapFogColour", &s.fog_colour) || !sig_symbol("ui/MapFogQuad", &s.fog_quad) ||
                        !env().constant("map/fog.grey", &s.grey) || !env().constant("map/fog.quad", &s.quad) || s.quad <= 0 ||
                        s.quad > 0x10000 || (s.quad & 3)))
        fog = "map.fog_look: the unexplored area's draw did not resolve or looks wrong";
    std::string terrain = look_row(kTerrainRow);
    if (terrain.empty() && (!sig_symbol("ui/MapTerrainLayer", &s.terrain) || !sig_symbol("ui/MapTerrainSkip", &s.terrain_skip) ||
                            s.terrain_skip <= s.terrain))
        terrain = "map.hide_terrain: the terrain's draw did not resolve or looks wrong";
    std::string arrow = look_row(kArrowRow);
    if (arrow.empty() && (!sig_symbol("ui/MapArrowDraw", &s.arrow) || !env().constant("map/arrow.colour", &s.arrow_colour) ||
                          s.arrow_colour < 0 || s.arrow_colour > 0x7f))
        arrow = "map.arrow_tint: the player arrows' draw did not resolve or looks wrong";
    if (fog.empty()) can |= kFogParts;
    if (terrain.empty()) can |= KILN_MAP_LOOK_TERRAIN;
    if (arrow.empty()) can |= kArrowParts;
    for (const std::string* w : {&fog, &terrain, &arrow})
        if (!w->empty()) logf(KILN_LOG_INFO, "kiln.map: %s", w->c_str());
    g_ks = s;
    std::lock_guard lk(look_mu());
    looks().why_fog = std::move(fog);
    looks().why_terrain = std::move(terrain);
    looks().why_arrow = std::move(arrow);
    g_can.store(can, std::memory_order_release);
}

// A layer that hides the terrain was made (any thread): its mid goes in at the next tick.
void map_look_want_terrain() { g_look_wanted.fetch_or(KILN_MAP_LOOK_TERRAIN); }

// Each UI tick once installed: the mids a mod asked for.
void map_look_tick() {
    const uint32_t todo = g_look_wanted.load(std::memory_order_acquire) & g_can.load(std::memory_order_acquire) &
                          ~g_look_hooked.load(std::memory_order_relaxed);
    if (!todo) return;
    if (todo & kFogParts)
        hook_group(kFogParts, kFogLookRow, &LookState::why_fog, {{g_ks.fog_colour, &on_fog_colour}, {g_ks.fog_quad, &on_fog_quad}});
    if (todo & KILN_MAP_LOOK_TERRAIN)
        hook_group(KILN_MAP_LOOK_TERRAIN, kTerrainRow, &LookState::why_terrain, {{g_ks.terrain, &on_terrain}});
    if (todo & kArrowParts) hook_group(kArrowParts, kArrowRow, &LookState::why_arrow, {{g_ks.arrow, &on_arrow}});
}

void map_look_owner_retired(KilnOwner owner) {
    std::lock_guard lk(look_mu());
    LookState& s = looks();
    if (std::erase_if(s.list, [owner](const Look& l) { return l.owner == owner; })) publish_locked(s);
}

void map_look_reset_for_tests() {
    std::lock_guard lk(look_mu());
    looks() = LookState{};
    publish_locked(looks());
    g_ks = LookSites{};
    g_can = g_look_wanted = g_look_hooked = 0;
}

KilnResult KILN_CALL map_look_set(KilnOwner owner, const KilnMapLook* look, KilnHandle* out) {
    try {
        if (!owner || !out || !look_ok(look)) return KILN_ERR_INVALID_ARGUMENT;
        if (!env().client_side || !env().client_side() || !map_native_ensure() || !(g_can.load() & look->flags))
            return KILN_ERR_UNAVAILABLE;
        std::lock_guard lk(look_mu());
        // under the lock: a retirement's sweep either sees this entry or happened before
        if (env().owner_alive && !env().owner_alive(owner)) return KILN_ERR_REVOKED;
        LookState& s = looks();
        Look l;
        l.handle = s.next++;
        l.owner = owner;
        l.look = *look;
        l.look.size = sizeof l.look;
        s.list.push_back(l);
        publish_locked(s);
        g_look_wanted.fetch_or(look->flags & kLookParts);
        *out = l.handle;
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_look_remove(KilnHandle look) {
    try {
        std::lock_guard lk(look_mu());
        LookState& s = looks();
        if (!look || !std::erase_if(s.list, [look](const Look& l) { return l.handle == look; })) return KILN_ERR_NOT_FOUND;
        publish_locked(s);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_look_info(KilnHandle look, KilnMapLookInfo* out) {
    try {
        if (!out || out->size < sizeof(KilnMapLookInfo)) return KILN_ERR_INVALID_ARGUMENT;
        const bool client = env().client_side && env().client_side();
        const bool on = client && map_native_ensure();
        KilnMapLookInfo r{};
        r.size = sizeof r;
        r.available = on ? g_can.load(std::memory_order_acquire) : 0u;
        std::string why;
        if (!client) why = "the world map is a game client's";
        else if (!on) why = map_refused() ? "kiln.map's map view is off on this build (kiln.log says why)"
                                          : "the map view or its UI tick is unavailable";
        std::lock_guard lk(look_mu());
        const LookState& s = looks();
        r.looks = static_cast<uint32_t>(s.list.size());
        if (why.empty())
            for (const std::string* w : {&s.why_fog, &s.why_terrain, &s.why_arrow})
                if (!w->empty()) why += (why.empty() ? "" : "; ") + *w;
        const Look* show[4] = {};
        for (uint32_t i = 0; i < 4; ++i) {
            show[i] = newest_locked(s, 1u << i);
            r.showing[i] = show[i] ? show[i]->owner : 0;
        }
        if (look) {
            const auto it = std::find_if(s.list.begin(), s.list.end(), [look](const Look& l) { return l.handle == look; });
            if (it == s.list.end() || (env().owner_alive && !env().owner_alive(it->owner))) return KILN_ERR_NOT_FOUND;
            r.owner = it->owner;
            r.look = it->look;
        } else {
            float grey = 0;
            const uint32_t bits = static_cast<uint32_t>(g_ks.grey);
            std::memcpy(&grey, &bits, sizeof grey);
            r.look.size = sizeof r.look;
            r.look.fog_red = show[0] ? show[0]->look.fog_red : grey;
            r.look.fog_green = show[0] ? show[0]->look.fog_green : grey;
            r.look.fog_blue = show[0] ? show[0]->look.fog_blue : grey;
            r.look.fog_opacity = show[1] ? show[1]->look.fog_opacity : 1.0f;
            r.look.own_arrow = show[2] ? show[2]->look.own_arrow : 0xffffffffu;
            r.look.other_arrows = show[3] ? show[3]->look.other_arrows : 0xffffffffu;
            for (uint32_t i = 0; i < 4; ++i)
                if (show[i]) r.look.flags |= 1u << i;
        }
        std::snprintf(r.reason, sizeof r.reason, "%s", why.c_str());
        std::memcpy(out, &r, sizeof r);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

}  // namespace kiln::uivalues
