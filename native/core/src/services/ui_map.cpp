// SPDX-License-Identifier: MIT
// gate: binder localMap (the game's world map as this client draws it, read in each UI frame: the client-owned kind
// localMap, schema/registry/localMap.json; DESIGN 8.1 G15)
// kiln.map v1 (abi/services/kiln_map.h; GitHub issue 154): the game's world map as this client draws it, read in each UI
// frame. Plain C++ over Env (ui_values_internal.h), so native/core/tests/ui_map_test.cpp builds it against fakes.
// Evidence: docs/re/map.md "The map screen"; definitions: sigdb/symbols/client.d/map-view.json (client 26430625).
//
//   ui.gameUiFrame before/after at priority 90   via kiln.gate.functions (raw link fallback in host tests): begins
//                                                this thread's map collector, lets the game and kiln.ui run (kiln.ui
//                                                publishes its screen in after@0), then publishes what the frame drew:
//                                                open with the numbers, or closed;
//   mid ui/MapCenteringOpen                     right after the map menu opened "MapCenteringFrame" (rsp +
//                                                map/centering.scope is the scope object on the stack, its node at
//                                                + ui/scope.node): that node's rectangle is where the map shows (feature
//                                                map.view.clip; the game sizes it 0 x 0, so on the game there is
//                                                none and map layers clip to the game window: kiln#184);
//   raw link on ui/MapCanvasDraw                void(UiScope* scope, const MapViewBlock* view), called once per frame
//                                                with the "mapScaled" scope the game just sized to the whole world: its
//                                                node's rectangle (the frame before's layout, UI units), the view's
//                                                zoom, size and cursor.
// Only values are copied. A read that faults or a value out of range drops that frame's view; nothing is written to the
// game and no game function is called, so the game's own map is never in danger. Threads: the links run on the game's
// UI thread; view() on any thread (a copy under a mutex). Installation (the map-178 review): the first view(), state()
// or request() resolves and checks every site on its own thread and patches nothing; the hooks go in on kiln.ui's
// post-frame UI tick (map_ensure, on_map_tick), as ui.confirm's and ui.entityscreens' do.
//
// v2 (GitHub issue 178; sigdb/symbols/client.d/map-control.json, docs/re/map.md "Closing, opening and the menu's tabs"):
// the map's screen state and a small control, each part behind its own sigdb feature and measured-build qualification:
//   mid ui/HudMenuTabRead      map.tabs: the game's HUD menu reads its tab (rcx = GameUiData's tab, a u64): the menu
//                              draws this frame. SWITCH_TAB and OPEN_MENU select the requested tab before this read.
//                              OPEN always selects the map. Each uses the game's own tab-key write.
//   mid ui/HudMenuCloseTest    map.close: the menu's own close decision (test bl, bl; bl = back pressed | the shown
//                              tab's key): CLOSE sets bl = 1 for one frame, so the game runs its own close (the menu's
//                              state, sound, fade, toggleHudScreen to the return screen, its UI-state reset);
//   mid ui/ConfirmFrameInsert  map.open: GameUiFrame's insertion point (UiApp published): OPEN and OPEN_MENU call
//                              toggleHudScreen(UiApp, Map or InGameMenu), the call every game UI path makes;
//   call ui/MapViewFocus       map.center (map-178-center): from the MapCanvasDraw link above, after the game drew the
//                              map (inside MapCanvas, where the game's own marker buttons call it), CENTER calls the
//                              map's own focus(view, point in the map's metres, false): the game glides there and keeps
//                              its view on the map; map.zoom: the zoom buttons' own writes for a zoom step (the index
//                              behind map/view.zoom_index, map/view.zoom_mode 1, the animation from the zoom at the
//                              focus's time), and the state's zoom step read in each frame (Kiln orders the steps by
//                              scale: 0 the widest).
// The game's own marker under the cursor (0.2.0-dev.32.12, lane ge-map-bits; sigdb/symbols/client.d/map-hover.json,
// docs/re/map.md "The marker under the cursor"):
//   mid ui/MapHoverRead        map.hover: the hover-card function's entry (rcx = the live map screen). Copy its tooltip
//                              entry's position, type, marker id and name tag (markers/entry.*, map/entry.loca) at the
//                              game's own use, through guarded reads. The collector keeps only numbers and their client
//                              session until publication, never game pointers. Read only; a fault, an out-of-range value
//                              or a changed session drops the hover of that frame.
// The frame link above publishes the state after each frame (map drawn, menu drawn, its tab, the HUD screen, the
// generation) and ends requests; their done() runs there, after the game's frame. Requests are made on the UI thread
// only; owner_retired may come from another (ctl_mu). Game values: HudScreenType by name (kiln.types), the tab numbers
// and sites from sigdb (per build).
// v4 (kiln#184 lane b; ui_map_layers.cpp, sigdb/symbols/client.d/map-layers.json): map layers draw from the same
// MapCanvasDraw link, after the game drew the map, in every call whose UI context records draws; the frame link gives
// them the UI thread and the client session.
// Open (kiln#282): MapCanvasDraw can have other callers than the map screen (a mod's HUD minimap draws the game's map
// canvas every HUD frame). Only the map screen's own draw (screen_draw_now: the HUD menu read the map's tab and has not
// reached its close decision) counts as the map showing: Map.View, Map.State, OPEN's "shows already", CLOSE, CENTER, the
// hover read and map layers. Another caller's draw only sets `drawn`. The rule without those mids and its limits:
// screen_draw_now.
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <type_traits>
#include <vector>

#if defined(_MSC_VER) && !defined(__clang__)
#include <intrin.h>
#endif
#include "game_functions/ui.g.h"
#include "ui_values_internal.h"

namespace kiln::uivalues {
namespace {

constexpr const char* kClipRow = "map.view.clip";

struct MapLayout {
    int64_t scope_node = 0, node_rect = 0, zoom = 0, size = 0, cursor = 0, centering_scope = 0;
    int64_t node_parent = 0;  // a node's pointer to its parent: optional (sigdb "ui/node.parent")
    bool parent_known = false;  // node_parent is that offset on this build
    int64_t frame_arg = 0, viewport = 0, ppu = 0, canvas_w = 0, canvas_h = 0;
    bool clip = false;
    // map.hover: the map screen's tooltip entry, and the list entry's fields (sigdb, per build)
    bool hover = false;
    int64_t tooltip = 0, e_pos = 0, e_z = 0, e_type = 0, e_marker = 0, e_loca = 0;
};
MapLayout g_ml;  // written by install_map only, before any link that reads it goes in
std::atomic<uintptr_t> g_last_sys10{0};  // the UI system of the last UI frame (map_play_data)
std::atomic<bool> g_hover_on{false};  // map.hover's mid is in (install_map); state's KILN_MAP_STATE_HOVER

using FrameFn = void (*)(void*, void*);
using DrawFn = void (*)(void*, const void*);
FrameFn g_map_frame_next = nullptr;
DrawFn g_map_draw_next = nullptr;

struct MapCollect {
    uintptr_t sys10 = 0;  // this frame's UI system, for the live HUD read before CENTER acts
    // drawn: the game's map canvas drew in this frame, anywhere (also a mod's HUD minimap through the same function);
    // shown: the map screen's own canvas drew (the M map or the menu's map tab: screen_draw_now): the numbers below are
    // that draw's, and only it counts as the map being open (kiln#282)
    bool drawn = false, shown = false, ok = false, clip = false, cursor = false;
    // the map screen draws now: the HUD menu read the map's tab in this frame and its close decision has not come yet
    // (with the tab read's mid in; screen_draw_now)
    bool screen = false;
    float rect[4] = {}, clip_rect[4] = {};
    // map layers' clip when the game's frame has none (a zero-size anchor): the nearest ancestor with an area (kiln#184)
    bool centered = false;  // the centering mid ran in this frame
    ClipSource alt_src = kClipNone;
    float alt_rect[4] = {};
    ClipSource layer_src = kClipNone;  // what the layers' view clips to this frame (set when it is built)
    float zoom = 0, width = 0, depth = 0, cursor_x = 0, cursor_z = 0;
    // v2: the HUD menu in this frame
    bool menu = false;        // its tab read ran (the tabbed menu draws)
    int64_t tab = -1;         // the game's tab number it drew (after a Kiln switch)
    bool decided = false;     // its close decision was reached
    bool game_close = false;  // its close decision was set by the game (Escape, the shown tab's key)
    bool kiln_close = false;  // Kiln set it (CLOSE)
    int32_t zoom_step = -1;   // Kiln's zoom step of the map drawn (map.zoom), -1 unknown
    uint32_t zoom_steps = 0;
    KilnMapView hover{};      // map.hover: only copied numbers, never a borrowed screen or entry pointer
    uint64_t hover_session = 0;
    KilnMapView layer_view{};  // v4: the view map layers get in this frame (built at their first drawing call)
    bool layer_view_built = false;
    bool trace = false;
};
static_assert(std::is_trivially_destructible_v<MapCollect>);
#if defined(__clang__) || defined(__GNUC__)
__attribute__((noinline)) uintptr_t map_frame_sp() noexcept {
    return reinterpret_cast<uintptr_t>(__builtin_frame_address(0));
}
#elif defined(_MSC_VER)
__declspec(noinline) uintptr_t map_frame_sp() noexcept {
    return reinterpret_cast<uintptr_t>(_AddressOfReturnAddress());
}
#else
uintptr_t map_frame_sp() noexcept {
    volatile uintptr_t anchor = 0;
    return reinterpret_cast<uintptr_t>(&anchor);
}
#endif

struct MapFrameDepth {
    static constexpr uint32_t kMaxSp = 32;
    uint32_t depth = 0;
    uintptr_t sp[kMaxSp]{};

    bool enter(uintptr_t cur_sp) noexcept {
        while (depth > 0 && depth <= kMaxSp && cur_sp >= sp[depth - 1]) --depth;
        if (depth < kMaxSp) sp[depth] = cur_sp;
        return depth++ == 0;
    }
    bool leave(uintptr_t cur_sp) noexcept {
        if (depth == 0) return false;
        while (depth > 1 && depth <= kMaxSp && cur_sp > sp[depth - 1]) {
            const uintptr_t above_inner = cur_sp - sp[depth - 1];
            const uintptr_t dist_to_parent =
                cur_sp >= sp[depth - 2] ? (cur_sp - sp[depth - 2]) : (sp[depth - 2] - cur_sp);
            if (dist_to_parent >= above_inner) break;
            --depth;
        }
        if (depth > 1) {
            --depth;
            return false;
        }
        depth = 0;
        return true;
    }
    void reset() noexcept { depth = 0; }
};
static_assert(std::is_trivially_destructible_v<MapFrameDepth>);
thread_local MapCollect* t_map = nullptr;
thread_local MapCollect t_map_storage{};
thread_local MapFrameDepth t_map_frames{};

struct MapGfSubs {
    gf::Subscription draw_before;
    gf::Subscription draw_after;
    gf::Subscription centering;
    gf::Subscription hover;
    gf::Subscription frame_before;
    gf::Subscription frame_after;
    gf::Subscription close_test;
    gf::Subscription tab_read;
    gf::Subscription confirm_insert;
};
MapGfSubs& map_gf_subs() {
    static auto* s = new MapGfSubs;  // never destroyed: UI thread may publish while process ends
    return *s;
}
struct MapDrawStack {
    static constexpr size_t kMax = 8;
    MapCollect* first[kMax]{};
    bool screen[kMax]{};  // that call is the map screen's (map layers draw in it)
    size_t depth = 0;
    uint32_t overflow = 0;
};
static_assert(std::is_trivially_destructible_v<MapDrawStack>);
thread_local MapDrawStack t_map_draw_stack{};
void layers_after_draw(void* scope, MapCollect& c);  // v4 map layers (below view_of)

std::mutex& map_mu() {
    static std::mutex* m = new std::mutex;  // never destroyed: the UI thread may publish while the process ends
    return *m;
}
KilnMapView g_map_latest{};  // under map_mu

bool finite_all(const float* v, int n) {
    for (int i = 0; i < n; ++i)
        if (!std::isfinite(v[i])) return false;
    return true;
}
bool in_range(float v, float lo, float hi) { return std::isfinite(v) && v >= lo && v <= hi; }

// A scope's node (guarded read; 0 when there is none) and a node's rectangle as the game keeps it, whatever it holds.
uintptr_t scope_node_of(uintptr_t scope) {
    uintptr_t node = 0;
    if (!scope || !game_read(scope + static_cast<uintptr_t>(g_ml.scope_node), &node)) return 0;
    return node;
}
bool node_rect_at(uintptr_t node, float out[4]) {
    return node && env().read(out, node + static_cast<uintptr_t>(g_ml.node_rect), sizeof(float) * 4);
}
bool node_rect_ok(const float out[4]) {
    return finite_all(out, 4) && out[2] > 0 && out[3] > 0 && in_range(out[0], -1e6f, 1e6f) &&
           in_range(out[1], -1e6f, 1e6f) && out[2] < 1e7f && out[3] < 1e7f;
}
bool node_rect_of(uintptr_t scope, float out[4]) {
    return node_rect_at(scope_node_of(scope), out) && node_rect_ok(out);
}
// A node's parent (guarded read; 0 when unknown on this build or there is none).
uintptr_t parent_of(uintptr_t node) {
    uintptr_t parent = 0;
    if (!node || !g_ml.parent_known || !game_read(node + static_cast<uintptr_t>(g_ml.node_parent), &parent)) return 0;
    return parent;
}

// MapCenteringFrame is a point (the game sizes it 0 x 0), so no frame to clip to: map layers use the nearest ancestor with
// an area, its parent first, up the nodes' own parent pointers where the build gives them (sigdb "ui/node.parent"; no
// build does yet, so on the game today this finds nothing and layers go on to the window).
void clip_from_ancestors(MapCollect* c, uintptr_t node) {
    // kiln-game-value: not a game value: Kiln's bound on how far up it looks (also ends a parent chain that loops)
    constexpr int kUp = 8;
    for (int depth = 0; depth < kUp && (node = parent_of(node)) != 0; ++depth) {
        float r[4];
        if (node_rect_at(node, r) && node_rect_ok(r)) {
            std::memcpy(c->alt_rect, r, sizeof r);
            c->alt_src = depth ? kClipAncestor : kClipParent;
            return;
        }
    }
}

// The scope object itself is in the map menu's frame at rsp + map/centering.scope (`lea rcx, [rsp+d8]` before
// UiScopeOpen, which fills it: + ui/scope.node the frame's own node; its [0] is the UI's context, not a node, and is
// not read), as MapCanvasDraw's argument is the address of mapScaled's: so its address goes to scope_node_of, nothing
// is read from that slot first.
void on_centering_impl(uintptr_t rsp) {
    MapCollect* c = t_map;
    if (!c || !rsp) return;
    float rect[4] = {};
    const uintptr_t node = scope_node_of(rsp + static_cast<uintptr_t>(g_ml.centering_scope));
    const bool read = node_rect_at(node, rect);
    c->clip = read && node_rect_ok(rect);
    c->centered = true;
    c->alt_src = kClipNone;
    if (c->clip) std::memcpy(c->clip_rect, rect, sizeof rect);
    else clip_from_ancestors(c, node);
    if (map_trace_on()) {  // the trace's: what the game's node held (also when it is no clip), and its parent's rectangle
        float prect[4] = {};
        const bool pread = node_rect_at(parent_of(node), prect);
        map_trace_centering(read, rect, pread, prect, c->clip);
    }
}
void KILN_CALL on_centering(KilnRegisters* r, void*) {
    if (r) on_centering_impl(r->rsp);
}

// The world box a hovered entry's position must be in (Kiln's own bound for marker positions, kiln.markers' select.h).
// kiln-game-value: not a game value: Kiln's bound for a marker position, metres
constexpr double kHoverMin = -1000, kHoverMaxXZ = 12000, kHoverMaxY = 5000;

// The live tooltip entry at the game's hover-card use: true with the numbers, false for none (no entry,
// a read that faults, a position out of the world, type 0).
bool read_hover(uintptr_t screen, KilnMapView* v) {
    uintptr_t e = 0;
    if (!screen || !game_read(screen + static_cast<uintptr_t>(g_ml.tooltip), &e) || !e) return false;
    int64_t p[3] = {};
    uint32_t type = 0, marker = 0, loca = 0;
    if (!game_read(e + static_cast<uintptr_t>(g_ml.e_pos), &p[0]) ||
        !game_read(e + static_cast<uintptr_t>(g_ml.e_pos + 8), &p[1]) ||
        !game_read(e + static_cast<uintptr_t>(g_ml.e_z), &p[2]) ||
        !game_read(e + static_cast<uintptr_t>(g_ml.e_type), &type) ||
        !game_read(e + static_cast<uintptr_t>(g_ml.e_marker), &marker) ||
        !game_read(e + static_cast<uintptr_t>(g_ml.e_loca), &loca) || !type)
        return false;
    // kiln-game-value: not a game value: 32.32 fixed point, the list entry's position format (docs/re/map.md, MapEntry)
    constexpr double kFixed = 4294967296.0;
    const double x = static_cast<double>(p[0]) / kFixed, y = static_cast<double>(p[1]) / kFixed,
                 z = static_cast<double>(p[2]) / kFixed;
    if (!(x >= kHoverMin && x <= kHoverMaxXZ && z >= kHoverMin && z <= kHoverMaxXZ && y >= kHoverMin && y <= kHoverMaxY))
        return false;
    v->hover_x = x, v->hover_y = y, v->hover_z = z;
    v->hover_type = type, v->hover_marker = marker, v->hover_name = loca;
    return true;
}

bool screen_draw_now(const MapCollect& c);  // the control section below: the map screen draws now (kiln#282)

// The hover-card entry's rcx is the live screen, before its prologue changes registers (ui/MapHoverRead). Copy now:
// screen/list storage can be retired or reused later in GameUiFrame, before publish_map. All reads use guard::copy.
// Only the map screen's own MapCanvas: another caller's (a mod's minimap) is not the map's hover.
void on_hover_read_impl(uintptr_t screen) {
    MapCollect* c = t_map;
    if (!c || !g_ml.hover || !screen_draw_now(*c)) return;
    map_hold_card(screen);  // since 1.0: a marker a mod points at becomes the card's first
    c->hover = {};
    c->hover_session = 0;
    ClientNow now{};
    if (env().client && env().client(&now) && now.session && read_hover(screen, &c->hover)) {
        c->hover.flags = KILN_MAP_VIEW_HOVER;
        c->hover_session = now.session;
    }
}
void KILN_CALL on_hover_read(KilnRegisters* r, void*) {
    if (r) on_hover_read_impl(r->rcx);
}

void map_draw_after(uintptr_t view, MapCollect& c);  // v2's part of the draw link (the control section below)

// A MapCanvasDraw call begins. *screen: it is the map screen's own (the M map or the menu's map tab), not another
// caller's such as a mod's HUD minimap (kiln#282): only those count as the map showing, give the view its numbers and
// get map layers. Returns this frame's collector when this is the map screen's first draw of the frame.
MapCollect* map_draw_begin_impl(uintptr_t scope, uintptr_t v, bool* screen) {
    MapCollect* first = nullptr;
    MapCollect* c = t_map;
    *screen = c && screen_draw_now(*c);
    if (c) c->drawn = true;
    if (c && *screen && !c->shown) {
        first = c;
        c->shown = true;
        float size[2] = {}, cursor[2] = {};
        float zoom = 0;
        c->ok = v && node_rect_of(scope, c->rect) &&
                game_read(v + static_cast<uintptr_t>(g_ml.zoom), &zoom) &&
                env().read(size, v + static_cast<uintptr_t>(g_ml.size), sizeof size) && in_range(zoom, 1e-6f, 1e4f) &&
                in_range(size[0], 100.0f, 1e6f) && in_range(size[1], 100.0f, 1e6f);
        if (c->ok) {
            c->zoom = zoom;
            c->width = size[0];
            c->depth = size[1];
            // the game's own world point under its mouse cursor (MapCanvas 0xc36497): x, depth - y
            c->cursor = env().read(cursor, v + static_cast<uintptr_t>(g_ml.cursor), sizeof cursor) &&
                        finite_all(cursor, 2);
            if (c->cursor) {
                c->cursor_x = cursor[0];
                c->cursor_z = size[1] - cursor[1];
            }
        }
    }
    if (map_trace_on()) map_trace_link(first != nullptr, first && first->ok);
    return first;
}

void map_draw_before_gf(void* scope, const void* view) {
    if (map_in_canvas_call()) return;  // v5: Kiln's own call for a canvas is not the game's map (nothing pushed: after skips too)
    bool screen = false;
    MapCollect* first =
        map_draw_begin_impl(reinterpret_cast<uintptr_t>(scope), reinterpret_cast<uintptr_t>(view), &screen);
    if (t_map_draw_stack.depth >= MapDrawStack::kMax) {
        ++t_map_draw_stack.overflow;
        return;
    }
    t_map_draw_stack.screen[t_map_draw_stack.depth] = screen;
    t_map_draw_stack.first[t_map_draw_stack.depth++] = first;
}

void map_draw_after_gf(void* scope, const void* view) {
    if (map_in_canvas_call()) return;  // v5: a canvas (see map_draw_before_gf)
    if (t_map_draw_stack.overflow > 0) {
        --t_map_draw_stack.overflow;
        return;
    }
    if (t_map_draw_stack.depth == 0) return;
    --t_map_draw_stack.depth;
    MapCollect* first = t_map_draw_stack.first[t_map_draw_stack.depth];
    const bool screen = t_map_draw_stack.screen[t_map_draw_stack.depth];
    if (first && first->ok) map_draw_after(reinterpret_cast<uintptr_t>(view), *first);
    if (MapCollect* c = t_map; c && screen) layers_after_draw(scope, *c);
}

void hk_map_draw(void* scope, const void* view) {
    if (map_in_canvas_call()) {  // v5: Kiln's own call for a canvas: only the game's draw
        g_map_draw_next(scope, view);
        return;
    }
    bool screen = false;
    MapCollect* first =
        map_draw_begin_impl(reinterpret_cast<uintptr_t>(scope), reinterpret_cast<uintptr_t>(view), &screen);
    g_map_draw_next(scope, view);
    // v2 (map-178-center): after the game drew the map, still inside MapCanvas: the zoom step, a CENTER
    if (first && first->ok) map_draw_after(reinterpret_cast<uintptr_t>(view), *first);
    // v4: map layers, in every call of the map screen in the frame whose UI context records draws (map_layers_draw
    // checks the gate); not in another caller's draw (a mod's minimap: kiln#282)
    if (MapCollect* c = t_map; c && screen) layers_after_draw(scope, *c);
}

// The view a frame's collector shows (view() publishes it after the frame; map layers get it during the frame).
void view_of(const MapCollect& c, uintptr_t sys10, KilnMapView& v) {
    v = KilnMapView{};
    v.size = sizeof v;
    KilnUiScreen screen{};
    if (env().screen && env().screen(&screen)) {
        v.frame = screen.frame;
        v.hud_screen = screen.hud_screen;
    }
    ClientNow now{};
    if (env().client && env().client(&now)) v.session = now.session;
    v.capture_ms = env().tick_ms ? env().tick_ms() : 0;
    if (c.shown && c.ok) {
        v.flags = KILN_MAP_VIEW_OPEN;
        v.map_x = c.rect[0], v.map_y = c.rect[1], v.map_width = c.rect[2], v.map_height = c.rect[3];
        v.world_width = c.width, v.world_depth = c.depth, v.zoom = c.zoom;
        if (c.clip) {
            v.flags |= KILN_MAP_VIEW_CLIP;
            v.clip_x = c.clip_rect[0], v.clip_y = c.clip_rect[1], v.clip_width = c.clip_rect[2],
            v.clip_height = c.clip_rect[3];
        }
        if (c.cursor) {
            v.flags |= KILN_MAP_VIEW_CURSOR;
            v.cursor_x = c.cursor_x, v.cursor_z = c.cursor_z;
        }
        // Only the copy made at the game's own use, and only in the same client session. No post-frame game pointer read.
        if (g_ml.hover && (c.hover.flags & KILN_MAP_VIEW_HOVER) && c.hover_session == v.session) {
            v.flags |= KILN_MAP_VIEW_HOVER;
            v.hover_x = c.hover.hover_x, v.hover_y = c.hover.hover_y, v.hover_z = c.hover.hover_z;
            v.hover_type = c.hover.hover_type, v.hover_marker = c.hover.hover_marker, v.hover_name = c.hover.hover_name;
        }
        // the UI system's mapping (the slots' read, ui_values_slots.cpp)
        const uintptr_t sys = sys10 - static_cast<uintptr_t>(g_ml.frame_arg);
        float vp[4] = {};
        float ppu = 0, cw = 0, ch = 0;
        if (sys10 && env().read(vp, sys + static_cast<uintptr_t>(g_ml.viewport), sizeof vp) &&
            game_read(sys + static_cast<uintptr_t>(g_ml.ppu), &ppu) &&
            game_read(sys + static_cast<uintptr_t>(g_ml.canvas_w), &cw) &&
            game_read(sys + static_cast<uintptr_t>(g_ml.canvas_h), &ch) && in_range(ppu, 0.05f, 50.0f) &&
            in_range(cw, 100.0f, 100000.0f) && in_range(ch, 100.0f, 100000.0f) && in_range(vp[2], 1.0f, 65536.0f) &&
            in_range(vp[3], 1.0f, 65536.0f) && in_range(vp[0], -65536.0f, 65536.0f) &&
            in_range(vp[1], -65536.0f, 65536.0f)) {
            v.flags |= KILN_MAP_VIEW_PIXELS;
            v.viewport_x = vp[0], v.viewport_y = vp[1], v.viewport_width = vp[2], v.viewport_height = vp[3];
            v.pixels_per_unit = ppu, v.canvas_width = cw, v.canvas_height = ch;
        }
    }
}

// The game window in UI units, as the UI system's mapping gives it (the trace's `window=`; map layers' last resort).
bool window_of(const KilnMapView& v, float out[4]) {
    if (!(v.flags & KILN_MAP_VIEW_PIXELS)) return false;
    const double ppu = v.pixels_per_unit;
    out[0] = static_cast<float>((0.0 - v.viewport_x) / ppu);
    out[1] = static_cast<float>((0.0 - v.viewport_y) / ppu);
    out[2] = static_cast<float>((v.viewport_width + 2.0 * v.viewport_x) / ppu);
    out[3] = static_cast<float>((v.viewport_height + 2.0 * v.viewport_y) / ppu);
    return true;
}

// What map layers clip to in this frame, and where it came from: the game's own frame when it has an area; else (the game
// sizes MapCenteringFrame 0 x 0) the nearest ancestor with one that the centering mid read (only where the build gives
// the parent pointer); else, in a frame that mid ran in, the game window. Only the layers' view gets it: Map.View and
// HasVisibleFrame keep the game's own frame (kiln#184).
ClipSource layer_clip_of(const MapCollect& c, const KilnMapView& v, float out[4]) {
    if (c.clip) {
        std::memcpy(out, c.clip_rect, sizeof c.clip_rect);
        return kClipNode;
    }
    if (!c.centered) return kClipNone;
    if (c.alt_src) {
        std::memcpy(out, c.alt_rect, sizeof c.alt_rect);
        return c.alt_src;
    }
    return window_of(v, out) && node_rect_ok(out) ? kClipWindow : kClipNone;
}

void publish_map(const MapCollect& c, uintptr_t sys10) {
    KilnMapView v;
    view_of(c, sys10, v);
    std::lock_guard lk(map_mu());
    g_map_latest = v;
}

uint32_t layer_screen(const MapCollect& c, uint32_t hud);  // the control section below: the map screen drawn now

// v4: after the game drew the map (every drawing call of the frame): map layers, with the view of this frame. Its frame
// number is the frame being drawn (kiln.ui's last completed one + 1; provisional until kiln.ui says the frame it builds).
void layers_after_draw(void* scope, MapCollect& c) {
    const bool go = c.ok && map_layers_drawing();
    if (go && !c.layer_view_built) {
        view_of(c, c.sys10, c.layer_view);
        c.layer_view.frame += 1;
        c.layer_view.capture_ms = env().tick_ms ? env().tick_ms() : 0;
        float r[4];
        c.layer_src = layer_clip_of(c, c.layer_view, r);
        if (c.layer_src != kClipNone && !(c.layer_view.flags & KILN_MAP_VIEW_CLIP)) {  // not the game's frame: the layers' clip
            c.layer_view.flags |= KILN_MAP_VIEW_CLIP;
            c.layer_view.clip_x = r[0], c.layer_view.clip_y = r[1];
            c.layer_view.clip_width = r[2], c.layer_view.clip_height = r[3];
        }
        c.layer_view_built = true;
    }
    if (map_trace_on()) map_trace_gate(c.ok, !go || c.layer_src != kClipNone);
    if (!go || c.layer_src == kClipNone) return;
    MapLayerDraw d;
    d.scope = reinterpret_cast<uintptr_t>(scope);
    d.view = &c.layer_view;
    d.screen = layer_screen(c, c.layer_view.hud_screen);
    map_layers_draw(d);
}

// ---- v2: the screen state and the control (GitHub issue 178) ----

constexpr const char* kCloseRow = "map.close";
constexpr const char* kTabsRow = "map.tabs";
constexpr const char* kOpenRow = "map.open";
constexpr const char* kCenterRow = "map.center";
constexpr const char* kZoomRow = "map.zoom";
constexpr const char* kHoverRow = "map.hover";
constexpr uint32_t kOpBits = (1u << KILN_MAP_OP_CLOSE) | (1u << KILN_MAP_OP_OPEN) | (1u << KILN_MAP_OP_SWITCH_TAB);
// The mouse buttons a CLOSE waits for (left, right, middle, the two side buttons).
// kiln-game-value: not a game value: Win32 virtual-key codes
constexpr uint32_t kMouseKeys[] = {0x01, 0x02, 0x04, 0x05, 0x06};
// Kiln's close keeps presses only while UI frames come: a published state older than this (no UI frame any more: the
// frame link went off after a fault, the game stalls) keeps none, so presses are never kept for ever.
// kiln-game-value: not a game value: Kiln's own bound in milliseconds
constexpr uint64_t kKilnClosingStaleMs = 2000;
constexpr const char* kTabNames[] = {"no tab", "Map",       "Journal", "Crafting", "Inventory",
                                     "Character", "Skills", "Social",  "another tab"};

// map.zoom: the view block's zoom fields (sigdb, per build) and how many scales fit before the count byte
struct ZoomLayout {
    int64_t step_count = 0, steps = 0, index = 0, mode = 0, from = 0, time = 0;
    uint32_t max_steps = 0;
};

struct Control {
    std::atomic<uint32_t> ops{0};  // KILN_MAP_OP_* bits whose hooks are in (a fault clears one for the session)
    std::atomic<bool> zoom{false};  // map.zoom: the steps are read and CENTER takes a zoom step (a fault clears it)
    // the menu's tab read (ui/HudMenuTabRead) is in: it says when the map screen draws (screen_draw_now). Its own flag:
    // a faulted tab write takes SWITCH_TAB out of ops, but the mid stays in and still reads the tab. A fault in the mid
    // itself takes it out (tabs_off_after_fault): then the HUD screen tells the map screen's draw again.
    std::atomic<bool> tab_read{false};
    std::string why_close, why_tabs, why_open, why_center, why_zoom, why_hover;  // why_mu
    uintptr_t focus = 0;     // ui/MapViewFocus
    int64_t focus_time = 0;  // map/view.focus_time: the UI time the focus stamps (the zoom's animation starts there)
    // The same current-HUD pointer chain kiln.ui reads after a frame, but read inside this frame (live_hud): before CENTER
    // acts, for the map screen a draw is on (layer_screen) and, without the tab read's mid, to tell the map screen's draw
    // (screen_draw_now). live: its offsets resolved.
    int64_t sys_data = 0, state_ui = 0, state_play = 0, play_hud = 0;
    bool live = false;
    ZoomLayout zl;
    uintptr_t ui_app = 0, toggle = 0;
    int64_t tab_of[KILN_MAP_TAB_OTHER + 1] = {-1, -1, -1, -1, -1, -1, -1, -1, -1};  // the game's tab number per Kiln tab
    int64_t tab_last = -1;
    std::atomic<int64_t> hud_ingame{-1}, hud_map{-1}, hud_menu{-1};  // keen::HudScreenType by name (kiln.types)
};
Control g_ctl;

std::mutex& ctl_mu() {
    static std::mutex* m = new std::mutex;  // never destroyed (as map_mu)
    return *m;
}
std::mutex& why_mu() {  // g_ctl.why_*: written at the plan and the tick, read by state() on any thread (a leaf lock)
    static std::mutex* m = new std::mutex;
    return *m;
}

struct Req {
    uint64_t id = 0;
    KilnOwner owner = 0;
    KilnMapDoneFn done = nullptr;
    void* user = nullptr;
    uint32_t op = 0, screen = 0, tab = 0;
    uint64_t session = 0, generation = 0, made_ms = 0;
    double x = 0, z = 0;     // CENTER: world metres
    int32_t zoom_step = -1;  // CENTER: Kiln's zoom step, -1 keep
    uint32_t frames = 0;      // UI frames waited (since made; since asked for an asked OPEN)
    bool asked = false;       // OPEN: toggleHudScreen was called (or the tab switched)
    bool switch_tab = false;  // OPEN or OPEN_MENU: select the tab at the menu's next read
    bool ended = false;
};
std::vector<Req> g_reqs;  // under ctl_mu
uint64_t g_next_id = 1;   // under ctl_mu

struct Ended {
    KilnMapResult r;
    KilnMapDoneFn done;
    void* user;
    KilnOwner owner;
};
std::vector<Ended> g_ended;  // under ctl_mu: ends not delivered yet

// The screen state of the last completed frame (the UI thread's; state() reads its published copy under map_mu).
struct Track {
    uint64_t frame = 0, session = 0, generation = 0;
    bool open = false, menu = false, closing = false, kiln_closing = false, in_game = false;
    int64_t hud = -1, tab = -1, kiln_hud = -1;  // kiln_hud: the HUD screen Kiln's close began on
    uint32_t kiln_frames = 0;
};
Track g_tr;
uint64_t g_generations = 0;
KilnMapState g_state_latest{};  // under map_mu
uint64_t g_state_ms = 0;        // under map_mu: when it was published (tick_ms)

uint64_t session_now() {
    ClientNow now{};
    return env().client && env().client(&now) ? now.session : 0;
}

bool huds_known() {
    if (g_ctl.hud_ingame.load() >= 0 && g_ctl.hud_map.load() >= 0 && g_ctl.hud_menu.load() >= 0) return true;
    if (!env().hud_value) return false;
    g_ctl.hud_ingame = env().hud_value("InGame");  // kiln.types may load after kiln.map's first use: asked again
    g_ctl.hud_map = env().hud_value("Map");
    g_ctl.hud_menu = env().hud_value("InGameMenu");
    return g_ctl.hud_ingame.load() >= 0 && g_ctl.hud_map.load() >= 0 && g_ctl.hud_menu.load() >= 0;
}

// The HUD screen this frame draws, read now through kiln.ui's own pointer chain from the frame's UI system (kiln.ui's
// published screen is the last completed frame's): -1 when the chain is not known here, a read faults or no world's HUD
// runs (the UI state is not play).
int64_t live_hud(uintptr_t sys10) {
    if (!g_ctl.live || !sys10) return -1;
    uintptr_t data = 0, state = 0, play = 0;
    uint8_t ui = 0, hud = 0;
    if (!game_read(sys10 + static_cast<uintptr_t>(g_ctl.sys_data), &data) || !data || !game_read(data, &state) ||
        !state || !game_read(state + static_cast<uintptr_t>(g_ctl.state_ui), &ui) || ui != KILN_UI_STATE_PLAY ||
        !game_read(state + static_cast<uintptr_t>(g_ctl.state_play), &play) || !play ||
        !game_read(play + static_cast<uintptr_t>(g_ctl.play_hud), &hud))
        return -1;
    return hud;
}

// Whether a MapCanvasDraw call now is the map screen's (kiln#282). The game draws the map on one path: the HUD menu reads
// its tab, its tab 1 calls the map menu, the map menu MapCanvas, MapCanvas MapCanvasDraw (docs/re/map.md section 9), for
// the M map (HUD Map, the menu on tab 1) and the menu's map tab alike, before the menu's close decision. Another caller
// of the same function (a mod's HUD minimap; Kiln's own canvases are skipped before this) is not the map screen.
// With the tab read's mid in (every measured build): the menu read the map's tab in this frame and has not reached its
// close decision (without the close decision's mid, to the frame's end). Without it: any HUD screen but the plain game
// HUD (read live, else kiln.ui's last completed frame's; not known: any, as before kiln#282), so there a mod's canvas over
// a tabbed or another game screen counts as the map (hook_control logs which rule this session uses).
// A mod that calls MapCanvasDraw itself inside the menu's map tab (between the tab read and the close decision) still
// counts as the map screen. Its return address would tell it apart, but a detour another mod puts on MapCanvasDraw hides
// the game's caller (the gate gives it 0 behind a chained link), so Kiln does not use it.
bool screen_draw_now(const MapCollect& c) {
    if (g_ctl.tab_read.load(std::memory_order_relaxed)) return c.screen;
    if (!huds_known()) return true;
    int64_t hud = live_hud(c.sys10);
    KilnUiScreen s{};
    s.size = sizeof s;
    if (hud < 0 && env().screen && env().screen(&s) && s.ui_state == KILN_UI_STATE_PLAY) hud = s.hud_screen;
    return hud < 0 || hud != g_ctl.hud_ingame.load();
}

// v4: the map screen a drawing call of this frame is on. The HUD menu draws both (the M map is HUD Map with the menu on
// its map tab, so its tab read runs there too): the HUD screen this frame draws decides, read live: Map is the map key's
// map, another (the in-game menu, a tabbed screen on its map tab) the menu tab. Where the live HUD cannot be read, the last
// completed frame's HUD screen and the tab read: Map is the M map; the in-game menu, or a tab read in this frame, the
// menu's tab; else the M map. (On the M map's first frame that HUD screen still says InGame and the menu's tab read runs,
// so that one frame says the menu's tab.)
uint32_t layer_screen(const MapCollect& c, uint32_t hud) {
    if (huds_known()) {
        if (const int64_t now = live_hud(c.sys10); now >= 0)
            return now == g_ctl.hud_map.load() ? KILN_MAP_SCREEN_STANDALONE : KILN_MAP_SCREEN_MENU_TAB;
        if (static_cast<int64_t>(hud) == g_ctl.hud_map.load()) return KILN_MAP_SCREEN_STANDALONE;
    }
    if (c.menu || (huds_known() && static_cast<int64_t>(hud) == g_ctl.hud_menu.load())) return KILN_MAP_SCREEN_MENU_TAB;
    return KILN_MAP_SCREEN_STANDALONE;
}

// OPEN_MENU has its own request bit so an older core cannot silently open the map instead.
// It depends on two existing hooks, both of which can be disabled independently after a fault.
uint32_t with_open_menu(uint32_t ops) {
    constexpr uint32_t need = (1u << KILN_MAP_OP_OPEN) | (1u << KILN_MAP_OP_SWITCH_TAB);
    return (ops & need) == need ? ops | (1u << KILN_MAP_OP_OPEN_MENU) : ops;
}

// The ops request() takes now and why the others are missing.
uint32_t ops_now(std::string* why) {
    uint32_t ops = g_ctl.ops.load();
    std::string why_close, why_tabs, why_open, why_center, why_zoom, why_hover;
    {
        std::lock_guard lk(why_mu());
        why_close = g_ctl.why_close, why_tabs = g_ctl.why_tabs, why_open = g_ctl.why_open;
        why_center = g_ctl.why_center, why_zoom = g_ctl.why_zoom, why_hover = g_ctl.why_hover;
    }
    std::string w;
    auto add = [&](const std::string& t) {
        if (!t.empty()) w += (w.empty() ? "" : "; ") + t;
    };
    if (!(ops & (1u << KILN_MAP_OP_CLOSE))) add(why_close.empty() ? "map.close is off" : why_close);
    if (!(ops & (1u << KILN_MAP_OP_SWITCH_TAB))) add(why_tabs.empty() ? "map.tabs is off" : why_tabs);
    if (!(ops & (1u << KILN_MAP_OP_OPEN))) {
        add(why_open.empty() ? "map.open is off" : why_open);
    } else if (!huds_known()) {
        ops &= ~(1u << KILN_MAP_OP_OPEN);
        add("map.open: kiln.types does not name keen::HudScreenType InGame, Map and InGameMenu here");
    }
    if (!(ops & (1u << KILN_MAP_OP_CENTER))) add(why_center.empty() ? "map.center is off" : why_center);
    if (!g_ctl.zoom.load()) add(why_zoom.empty() ? "map.zoom is off" : why_zoom);
    if (!g_hover_on.load()) add(why_hover.empty() ? "map.hover is off" : why_hover);
    if (why) *why = w;
    return with_open_menu(ops);
}

int64_t game_tab(uint32_t tab) { return tab <= KILN_MAP_TAB_OTHER ? g_ctl.tab_of[tab] : -1; }
uint32_t kiln_tab(int64_t game) {
    if (game < 0) return KILN_MAP_TAB_NONE;
    for (uint32_t t = KILN_MAP_TAB_MAP; t <= KILN_MAP_TAB_SOCIAL; ++t)
        if (g_ctl.tab_of[t] == game) return t;
    return KILN_MAP_TAB_OTHER;
}

// Ends request q (under ctl_mu): its done comes after the frame.
void end_locked(Req& q, uint32_t status, uint32_t why, const char* fmt, ...) {
    if (q.ended) return;
    q.ended = true;
    Ended e{};
    e.r.size = sizeof e.r;
    e.r.op = q.op;
    e.r.id = q.id;
    e.r.status = status;
    e.r.why = why;
    KilnUiScreen s{};
    if (env().screen && env().screen(&s)) e.r.frame = s.frame;
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(e.r.reason, sizeof e.r.reason, fmt, ap);
    va_end(ap);
    e.done = q.done;
    e.user = q.user;
    e.owner = q.owner;
    g_ended.push_back(e);
}
void done_locked(Req& q, const char* text) { end_locked(q, KILN_MAP_DONE, KILN_MAP_WHY_NONE, "%s", text); }

Req* first_locked(uint32_t op) {
    for (Req& q : g_reqs)
        if (!q.ended && q.op == op) return &q;
    return nullptr;
}

// Serve one opener at a time. A queued toggle can take several frames to reach the menu.
Req* first_open_locked() {
    for (Req& q : g_reqs)
        if (!q.ended && (q.op == KILN_MAP_OP_OPEN || q.op == KILN_MAP_OP_OPEN_MENU)) return &q;
    return nullptr;
}

bool stale_session_locked(Req& q, uint64_t session) {
    if (!q.session || q.session == session) return false;
    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_STALE_SESSION,
               "the client session changed (another world or the main menu): nothing was done");
    return true;
}

// The generation the map has in this frame (the map screen's MapCanvasDraw drew it): the last frame's when it showed then
// too, in the same session; 0 when this is a new showing (no handle names it yet).
uint64_t map_generation(const MapCollect& c, uint64_t session) {
    return g_tr.open && c.shown && g_tr.session == session ? g_tr.generation : 0;
}
uint64_t menu_generation(uint64_t session) { return g_tr.menu && g_tr.session == session ? g_tr.generation : 0; }

void tab_read_body(MapCollect* c, uintptr_t slot);

// The menu's tab read: a requested switch first, then whether the tab it draws now is the map's (screen_draw_now).
void on_tab_read_impl(uintptr_t slot) {
    MapCollect* c = t_map;
    if (!c || !slot) return;
    tab_read_body(c, slot);
    const int64_t map_tab = game_tab(KILN_MAP_TAB_MAP);
    c->screen = map_tab >= 0 && c->tab == map_tab;
}

void tab_read_body(MapCollect* c, uintptr_t slot) {
    c->menu = true;
    uint64_t tab = 0;
    if (!game_read(slot, &tab)) return;
    c->tab = static_cast<int64_t>(tab);
    std::lock_guard lk(ctl_mu());
    Req* q = first_locked(KILN_MAP_OP_SWITCH_TAB);
    // A menu that already shows needs no toggle. Select on this read, before the tab's jump table.
    if (Req* o = first_open_locked(); o && (!q || o->id < q->id) &&
        (o->switch_tab || (o->op == KILN_MAP_OP_OPEN_MENU && !o->asked)))
        q = o;
    if (!q) return;
    const uint64_t session = session_now();
    if (stale_session_locked(*q, session)) return;
    if (q->op == KILN_MAP_OP_SWITCH_TAB && q->generation && q->generation != menu_generation(session)) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_STALE_SCREEN,
                   "the menu that showed is gone (closed, or another screen): the tab was not switched");
        return;
    }
    if (g_tr.closing && menu_generation(session)) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_CLOSING, "the menu is closing: the tab was not switched");
        return;
    }
    const uint32_t want_tab = q->op == KILN_MAP_OP_OPEN ? static_cast<uint32_t>(KILN_MAP_TAB_MAP) : q->tab;
    const int64_t want = game_tab(want_tab);
    const uint32_t needed = q->op == KILN_MAP_OP_OPEN_MENU ? KILN_MAP_OP_OPEN_MENU : KILN_MAP_OP_SWITCH_TAB;
    const uint32_t ops = g_ctl.ops.load();
    if (want < 0 || !(with_open_menu(ops) & (1u << needed))) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE,
                   q->op == KILN_MAP_OP_OPEN_MENU && want >= 0 && (ops & (1u << KILN_MAP_OP_SWITCH_TAB))
                       ? "opening the menu on a tab is off for this session"
                       : "the menu's tabs are off on this build");
        return;
    }
    if (static_cast<uint64_t>(want) != tab) {
        const uint64_t v = static_cast<uint64_t>(want);
        if (!env().write || !env().write(slot, &v, sizeof v)) {
            g_ctl.ops &= ~(1u << KILN_MAP_OP_SWITCH_TAB);
            logf(KILN_LOG_ERROR, "kiln.map: writing the menu's tab faulted: map.tabs is off for this session");
            end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE, "switching the menu's tab faulted: off for this session");
            return;
        }
        c->tab = want;
    }
    if (q->op == KILN_MAP_OP_SWITCH_TAB) {
        end_locked(*q, KILN_MAP_DONE, KILN_MAP_WHY_NONE, static_cast<uint64_t>(want) == tab ? "the menu showed %s already"
                                                                                           : "the menu shows %s",
                   kTabNames[want_tab]);
    } else {
        q->switch_tab = false;  // complete after this frame confirms the requested tab
        q->asked = true;
        q->frames = 0;
    }
}
void KILN_CALL on_tab_read(KilnRegisters* r, void*) {
    if (r) on_tab_read_impl(r->rcx);
}

// ---- centre and zoom (map-178-center) ----

// The map's zoom steps in this view (map.zoom): how many, Kiln's order of the game's indices (by scale, 0 the widest),
// where the step index is and its value, the mode byte. False: unreadable or not a measured map (then nothing is written).
struct ZoomRead {
    uint32_t count = 0;
    uint32_t order[8] = {};  // Kiln's step k -> the game's index
    uintptr_t index_at = 0;  // the u64 the view points at (the step index the game keeps for the next opening)
    uint64_t index = 0;
    uint8_t mode = 0;        // 1: the step's zoom (the buttons'); 0: the wheel's free zoom
    int32_t step = -1;       // Kiln's step of the index (the game uses index count - 1 for a larger one)
};
bool read_zoom(uintptr_t view, ZoomRead* z) {
    const ZoomLayout& l = g_ctl.zl;
    uint8_t count = 0;
    if (!game_read(view + static_cast<uintptr_t>(l.step_count), &count) || count < 1 || count > l.max_steps) return false;
    float steps[8] = {};
    if (!env().read(steps, view + static_cast<uintptr_t>(l.steps), sizeof(float) * count) || !finite_all(steps, count))
        return false;
    for (uint32_t i = 0; i < count; ++i)
        if (!(steps[i] > 0)) return false;
    uintptr_t at = 0;
    if (!game_read(view + static_cast<uintptr_t>(l.index), &at) || !at || !game_read(at, &z->index) ||
        !game_read(view + static_cast<uintptr_t>(l.mode), &z->mode))
        return false;
    z->count = count;
    z->index_at = at;
    for (uint32_t i = 0; i < count; ++i) z->order[i] = i;
    std::stable_sort(z->order, z->order + count, [&](uint32_t a, uint32_t b) { return steps[a] < steps[b]; });
    const uint64_t shown = std::min<uint64_t>(z->index, count - 1);
    for (uint32_t k = 0; k < count; ++k)
        if (z->order[k] == shown) z->step = static_cast<int32_t>(k);
    return true;
}

// The zoom buttons' own writes for game index `gi`: the step index, step mode, and the zoom's animation from the zoom
// that shows, starting at the UI time the focus just stamped. False: a read or a write faulted.
bool write_zoom(uintptr_t view, const ZoomRead& z, uint64_t gi) {
    const ZoomLayout& l = g_ctl.zl;
    float zoom = 0;
    int64_t now = 0;
    const uint8_t one = 1;
    return game_read(view + static_cast<uintptr_t>(g_ml.zoom), &zoom) &&
           game_read(view + static_cast<uintptr_t>(g_ctl.focus_time), &now) && env().write &&
           env().write(z.index_at, &gi, sizeof gi) && env().write(view + static_cast<uintptr_t>(l.mode), &one, 1) &&
           env().write(view + static_cast<uintptr_t>(l.time), &now, sizeof now) &&
           env().write(view + static_cast<uintptr_t>(l.from), &zoom, sizeof zoom);
}

// The MapCanvasDraw link after the game drew the map (UI thread, inside MapCanvas, `c` ok): the zoom step for the state,
// and the first CENTER: checked against this screen, then the map's own focus and, with a zoom step, the buttons' writes.
void map_draw_after(uintptr_t view, MapCollect& c) {
    // v3: a mod's zoom steps first (ui_map_native.cpp), so this frame's state reads the step it leaves
    if (g_ctl.zoom.load()) {
        MapZoomFields f;
        f.step_count = g_ctl.zl.step_count, f.steps = g_ctl.zl.steps, f.index = g_ctl.zl.index, f.room = g_ctl.zl.max_steps;
        map_native_draw(view, f);
    }
    ZoomRead z;
    const bool zoom_ok = g_ctl.zoom.load() && read_zoom(view, &z);
    if (zoom_ok) {
        c.zoom_steps = z.count;
        c.zoom_step = z.step;
    }
    if (!(g_ctl.ops.load() & (1u << KILN_MAP_OP_CENTER))) return;
    std::unique_lock lk(ctl_mu());
    Req* q = first_locked(KILN_MAP_OP_CENTER);
    if (!q) return;
    const uint64_t session = session_now();
    if (stale_session_locked(*q, session)) return;
    // kiln.ui's published screen still describes the previous frame here. Read its existing sigdb pointer chain
    // from this frame's system instead, so a HUD replacement cannot use the old handle before publication catches up.
    const int64_t hud = live_hud(c.sys10);
    if (hud < 0) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE, "the current map's HUD could not be read: not centred");
        return;
    }
    const uint64_t gen = hud == g_tr.hud ? map_generation(c, session) : 0;
    if (q->generation && q->generation != gen) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_STALE_SCREEN,
                   "the map that showed is gone (closed and opened again, or another screen): not centred");
        return;
    }
    if (g_tr.closing && gen) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_CLOSING, "the map is closing: not centred");
        return;
    }
    const int32_t want = q->zoom_step;
    if (want >= 0 && !zoom_ok) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE,
                   "the map's zoom steps could not be read in this frame: nothing was done");
        return;
    }
    // the point as the game builds a marker's: the map's metres, y down (x / width * width, (1 - z / depth) * depth),
    // after the position is kept on the map (the game keeps its view there too)
    const double x = std::clamp(q->x, 0.0, static_cast<double>(c.width));
    const double zz = std::clamp(q->z, 0.0, static_cast<double>(c.depth));
    const bool edge = x != q->x || zz != q->z;
    const float fx = static_cast<float>(x), fz = static_cast<float>(zz);
    const float point[2] = {fx / c.width * c.width, (1.0f - fz / c.depth) * c.depth};
    const uint64_t id = q->id;
    lk.unlock();  // the game's code runs without Kiln's lock
    const bool ok = env().call_map_focus && env().call_map_focus(g_ctl.focus, view, point, false);
    lk.lock();
    Req* r = nullptr;
    for (Req& x2 : g_reqs)
        if (x2.id == id && !x2.ended) r = &x2;
    if (!ok) {
        g_ctl.ops &= ~(1u << KILN_MAP_OP_CENTER);
        logf(KILN_LOG_ERROR, "kiln.map: the game's map focus faulted: map.center is off for this session");
        if (r)
            end_locked(*r, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE,
                       "the game's map focus faulted: centring is off for this session");
        return;
    }
    if (!r) return;  // its owner went meanwhile: nothing more for it
    char zoom_text[112] = "";
    if (want >= 0 && z.count < 2) {
        std::snprintf(zoom_text, sizeof zoom_text, "; the map has one zoom step: the zoom stays");
    } else if (want >= 0) {
        const int32_t k = std::min<int32_t>(want, static_cast<int32_t>(z.count) - 1);
        const uint64_t gi = z.order[k];
        if (z.step == k && z.mode == 1) {
            std::snprintf(zoom_text, sizeof zoom_text, "; zoom step %d shows already", k);
        } else if (!write_zoom(view, z, gi)) {
            g_ctl.zoom = false;
            logf(KILN_LOG_ERROR, "kiln.map: writing the map's zoom step faulted: map.zoom is off for this session");
            std::snprintf(zoom_text, sizeof zoom_text,
                          "; its zoom step could not be set (a write faulted: zoom steps are off for this session)");
        } else if (k != want) {
            std::snprintf(zoom_text, sizeof zoom_text, "; zoom step %d is past the map's %u steps: the closest (%d)", want,
                          z.count, k);
        } else {
            std::snprintf(zoom_text, sizeof zoom_text, "; zoom step %d of %u", k, z.count);
        }
    }
    end_locked(*r, KILN_MAP_DONE, KILN_MAP_WHY_NONE, "the map glides to %.0f, %.0f%s%s", x, zz,
               edge ? " (kept on the map's edge)" : "", zoom_text);
}

bool mouse_held() {
    if (!env().key_down) return false;
    for (uint32_t vk : kMouseKeys)
        if (env().key_down(vk)) return true;
    return false;
}

void close_decision(MapCollect* c, uint8_t* should_close);

// The menu's close decision, at the end of its frame: after it, a canvas drawn in this frame is not the map screen's.
void on_close_test_impl(uint8_t* should_close) {
    MapCollect* c = t_map;
    if (!c) return;
    close_decision(c, should_close);
    c->screen = false;
}

void close_decision(MapCollect* c, uint8_t* should_close) {
    const bool game = *should_close != 0;
    c->decided = true;
    if (game) c->game_close = true;
    std::lock_guard lk(ctl_mu());
    Req* q = first_locked(KILN_MAP_OP_CLOSE);
    if (!q || !c->shown) return;  // a frame without the map screen: ended after the frame (NOT_OPEN)
    const uint64_t session = session_now();
    if (stale_session_locked(*q, session)) return;
    const uint64_t gen = map_generation(*c, session);
    if (q->generation && q->generation != gen) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_STALE_SCREEN,
                   "the map that showed is gone (closed and opened again, or another screen): nothing was closed");
        return;
    }
    if (game) return done_locked(*q, "the game closes the map itself (Escape or its key, this frame)");
    if (g_tr.closing && gen) return done_locked(*q, "the map was closing already");
    if (mouse_held()) {
        const uint64_t now = env().tick_ms ? env().tick_ms() : 0;
        if (now >= q->made_ms + KILN_MAP_INPUT_WAIT_MS)
            end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_INPUT_HELD,
                       "a mouse button stayed down for %u ms: the map was not closed", KILN_MAP_INPUT_WAIT_MS);
        return;  // its release goes to the map, as without Kiln; then the map closes
    }
    *should_close = 1;  // the game's own close decision, as Escape sets it
    c->kiln_close = true;
    done_locked(*q, "the game closes the map with its own close (fade, then back to the game)");
}

void KILN_CALL on_close_test(KilnRegisters* r, void*) {
    if (!r) return;
    uint8_t b = static_cast<uint8_t>(r->rbx & 0xffu);
    on_close_test_impl(&b);
    r->rbx = (r->rbx & ~uint64_t{0xff}) | b;
}

void on_insertion_body() {
    MapCollect* c = t_map;
    if (!c) return;
    std::unique_lock lk(ctl_mu());
    Req* q = first_open_locked();
    if (!q || q->asked) return;
    const uint64_t session = session_now();
    if (stale_session_locked(*q, session)) return;
    if (q->op == KILN_MAP_OP_OPEN_MENU && !(with_open_menu(g_ctl.ops.load()) & (1u << KILN_MAP_OP_OPEN_MENU))) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE, "opening the menu on a tab is off for this session");
        return;
    }
    if (q->switch_tab) {
        if (c->menu) {
            if ((g_tr.closing && menu_generation(session)) || c->game_close || c->kiln_close)
                end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_CLOSING, "the menu is closing: the tab was not switched");
            return;
        }
        // The menu closed before tab_read_body ran for this never-toggled request: re-evaluate from the current screen.
        q->switch_tab = false;
    }
    KilnUiScreen s{};
    s.size = sizeof s;
    if (!env().screen || !env().screen(&s) || s.ui_state != KILN_UI_STATE_PLAY || s.hud_screen == 0) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_NOT_IN_GAME, "no world's HUD shows (the main menu, loading)");
        return;
    }
    if (c->shown && q->op == KILN_MAP_OP_OPEN) return done_locked(*q, "the map shows already");
    if (c->menu) {
        if ((g_tr.closing && menu_generation(session)) || c->game_close || c->kiln_close) {
            end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_CLOSING, "the menu is closing: the tab was not switched");
            return;
        }
        if (!(g_ctl.ops.load() & (1u << KILN_MAP_OP_SWITCH_TAB))) {
            end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_BUSY,
                       "the in-game menu is up on another tab and its tabs are off on this build");
            return;
        }
        q->switch_tab = true;
        q->frames = 0;
        return;
    }
    if (!huds_known()) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE, "kiln.types does not name the game's HUD screens");
        return;
    }
    if (static_cast<int64_t>(s.hud_screen) != g_ctl.hud_ingame.load()) {
        end_locked(*q, KILN_MAP_REFUSED, KILN_MAP_WHY_BUSY,
                   q->op == KILN_MAP_OP_OPEN_MENU ? "another game screen is up: the menu was not opened"
                                                  : "another game screen is up: the map was not opened");
        return;
    }
    uintptr_t ctx = 0;
    if (!g_ctl.ui_app || !game_read(g_ctl.ui_app, &ctx) || !ctx) return;  // not published: the next frame
    const uint64_t id = q->id;
    const uint8_t type = static_cast<uint8_t>(q->screen == KILN_MAP_SCREEN_STANDALONE ? g_ctl.hud_map.load()
                                                                                      : g_ctl.hud_menu.load());
    const bool menu_tab = q->screen == KILN_MAP_SCREEN_MENU_TAB;
    lk.unlock();  // the game's code runs without Kiln's lock
    const bool ok = env().call_map_toggle && env().call_map_toggle(g_ctl.toggle, ctx, type);
    lk.lock();
    if (!ok) {
        g_ctl.ops &= ~(1u << KILN_MAP_OP_OPEN);
        logf(KILN_LOG_ERROR, "kiln.map: the game's toggleHudScreen faulted: map.open is off for this session");
    }
    for (Req& x : g_reqs) {
        if (x.id != id || x.ended) continue;
        if (!ok) {
            end_locked(x, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE,
                       x.op == KILN_MAP_OP_OPEN_MENU ? "opening the menu faulted: off for this session"
                                                     : "opening the map faulted: off for this session");
        } else {
            x.asked = true;
            x.switch_tab = menu_tab;  // override the remembered tab before the menu draws its first frame
            x.frames = 0;
        }
    }
}

void KILN_CALL on_insertion(KilnRegisters*, void*) { on_insertion_body(); }

// The ends' done calls (the UI thread, after a frame; a retired owner's go without a call).
void deliver(std::vector<Ended>& ended) {
    for (Ended& e : ended) {
        if (env().owner_alive && !env().owner_alive(e.owner)) continue;
        if (!env().call_map_done || !env().call_map_done(e.done, &e.r, e.user))
            logf(KILN_LOG_ERROR, "kiln.map: a map request's done callback faulted (request %llu)",
                 static_cast<unsigned long long>(e.r.id));
    }
}

// After each frame (UI thread): the frame's screen state, the requests it ended, their done calls.
void control_after_frame(const MapCollect& c) {
    KilnUiScreen s{};
    s.size = sizeof s;
    const bool have_screen = env().screen && env().screen(&s);
    const uint64_t session = session_now();
    const int64_t hud = have_screen && s.ui_state == KILN_UI_STATE_PLAY ? s.hud_screen : -1;
    Track t = g_tr;
    t.frame = have_screen ? s.frame : g_tr.frame + 1;
    t.open = c.shown && c.ok;  // the map screen drew with its numbers; another caller's canvas is not open (kiln#282)
    t.menu = c.menu;
    t.tab = c.menu ? c.tab : -1;
    t.in_game = hud >= 0 && hud == g_ctl.hud_ingame.load();
    if (session != g_tr.session || (t.open && !g_tr.open) || (t.menu && !g_tr.menu) || (t.menu && hud != g_tr.hud) ||
        !g_generations) {
        if (session != g_tr.session || t.open || t.menu || !g_generations) t.generation = ++g_generations;
        t.closing = false;
    }
    t.session = session;
    t.hud = hud;
    if (c.game_close || c.kiln_close) t.closing = true;
    if (!t.open && !t.menu) t.closing = false;
    // Kiln's close keeps mouse presses from the game until the menu is gone and the game left the menu's HUD screen (to
    // InGame or to the screen the menu returns to; also where kiln.types does not name InGame), KILN_MAP_FRAMES at most
    if (c.kiln_close) {
        t.kiln_closing = true, t.kiln_hud = hud;
        t.kiln_frames = 0;
    } else if (t.kiln_closing && ((!t.open && !t.menu && (t.in_game || hud < 0 || hud != t.kiln_hud)) ||
                                  ++t.kiln_frames > KILN_MAP_FRAMES)) {
        t.kiln_closing = false;
    }
    g_tr = t;
    map_hold_frame(c.shown, t.generation);  // since 1.0: holds end with their map screen

    KilnMapState st{};
    st.size = sizeof st;
    st.frame = t.frame;
    st.session = t.session;
    st.generation = t.generation;
    st.flags = (t.open ? KILN_MAP_STATE_OPEN : 0u) | (t.menu ? KILN_MAP_STATE_MENU : 0u) |
               (t.closing ? KILN_MAP_STATE_CLOSING : 0u) | (t.kiln_closing ? KILN_MAP_STATE_KILN_CLOSING : 0u) |
               (t.in_game ? KILN_MAP_STATE_IN_GAME : 0u);
    st.screen = !t.open ? KILN_MAP_SCREEN_NONE
                : hud >= 0 && hud == g_ctl.hud_map.load() ? KILN_MAP_SCREEN_STANDALONE
                                                          : KILN_MAP_SCREEN_MENU_TAB;
    st.tab = t.menu ? kiln_tab(t.tab) : KILN_MAP_TAB_NONE;
    st.zoom_step = t.open ? c.zoom_step : -1;
    st.zoom_steps = t.open && c.zoom_step >= 0 ? c.zoom_steps : 0;

    std::vector<Ended> ended;
    {
        std::lock_guard lk(ctl_mu());
        const uint32_t ops = with_open_menu(g_ctl.ops.load());  // a fault may have turned an op off since the request
        for (Req& q : g_reqs) {
            if (q.ended) continue;
            ++q.frames;
            if (stale_session_locked(q, session)) continue;
            switch (q.op) {
            case KILN_MAP_OP_CLOSE:
                if (!(ops & (1u << KILN_MAP_OP_CLOSE)))
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE,
                               "closing went off (a fault): nothing was closed");
                else if (q.generation && q.generation != t.generation)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_STALE_SCREEN,
                               "the map that showed is gone: nothing was closed");
                else if (!t.open)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_NOT_OPEN, "the map does not show: nothing was closed");
                else if (c.decided)
                    q.frames = 0;  // the decision came (it waits for the mouse there, bounded by its own time)
                else if (q.frames > KILN_MAP_FRAMES)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_NOT_SEEN,
                               "the map's menu did not reach its close decision in %u UI frames", KILN_MAP_FRAMES);
                break;
            case KILN_MAP_OP_SWITCH_TAB:
                if (!(ops & (1u << KILN_MAP_OP_SWITCH_TAB)))
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE,
                               "the menu's tabs went off (a fault): the tab was not switched");
                else if (q.generation && q.generation != t.generation)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_STALE_SCREEN, "the menu that showed is gone");
                else if (!t.menu)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_NOT_OPEN, "the in-game menu does not show");
                else if (q.frames > KILN_MAP_FRAMES)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_NOT_SEEN, "the menu did not read its tab in %u UI frames",
                               KILN_MAP_FRAMES);
                break;
            case KILN_MAP_OP_CENTER:
                if (!(ops & (1u << KILN_MAP_OP_CENTER)))
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE, "centring went off (a fault): not centred");
                else if (q.generation && q.generation != t.generation)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_STALE_SCREEN, "the map that showed is gone: not centred");
                else if (!t.open)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_NOT_OPEN, "the map does not show: not centred");
                else if (q.frames > KILN_MAP_FRAMES)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_NOT_SEEN, "the map did not draw in %u UI frames",
                               KILN_MAP_FRAMES);
                break;
            case KILN_MAP_OP_OPEN:
                if (q.asked && t.open)
                    done_locked(q, q.screen == KILN_MAP_SCREEN_MENU_TAB ? "the in-game menu shows its map tab"
                                                                        : "the map shows");
                else if (q.switch_tab && !(ops & (1u << KILN_MAP_OP_SWITCH_TAB)))
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE,
                               "the menu's tabs went off (a fault): its map tab was not shown");
                else if (q.frames > KILN_MAP_FRAMES)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_NOT_SEEN, "the game did not show the map in %u UI frames",
                               KILN_MAP_FRAMES);
                break;
            case KILN_MAP_OP_OPEN_MENU:
                if (q.asked && !q.switch_tab && t.menu && st.tab == q.tab && (q.tab != KILN_MAP_TAB_MAP || t.open))
                    end_locked(q, KILN_MAP_DONE, KILN_MAP_WHY_NONE, "the menu shows %s", kTabNames[q.tab]);
                else if (!(ops & (1u << KILN_MAP_OP_OPEN_MENU)))
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE,
                               "opening the menu on a tab went off for this session");
                else if (q.frames > KILN_MAP_FRAMES)
                    end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_NOT_SEEN, "the menu did not show %s in %u UI frames",
                               kTabNames[q.tab], KILN_MAP_FRAMES);
                break;
            default:
                break;
            }
        }
        uint32_t pending = 0;
        std::vector<Req> keep;
        for (Req& q : g_reqs)
            if (!q.ended) {
                keep.push_back(q);
                ++pending;
            }
        g_reqs.swap(keep);
        ended.swap(g_ended);
        st.pending = pending;
    }
    {
        std::lock_guard lk(map_mu());
        g_state_latest = st;
        g_state_ms = env().tick_ms ? env().tick_ms() : 0;
    }
    deliver(ended);
}

// ---- installation (the map-178 review): planned at the first use, on any thread, with nothing patched; the hooks go in
// on kiln.ui's post-frame UI tick, as ui.confirm's and ui.entityscreens' do. GameUiFrame's insertion point is a 14-byte
// jump over a call: put in while the UI thread is inside the frame, a call could return into the overwritten bytes; at
// the tick GameUiFrame has returned and no game UI code of the frame runs. ----

struct Sites {
    uintptr_t frame = 0, draw = 0, centering = 0, close = 0, tabs = 0, insert = 0, hover = 0;
};
Sites g_sites;  // plan_map's (inst_mu), read by install_map at the tick

std::mutex& inst_mu() {
    static std::mutex* m = new std::mutex;  // never destroyed (as map_mu)
    return *m;
}
std::atomic<int> g_inst{0};  // 0 not asked (or kiln.ui's tick not there yet); 1 planned, the hooks wait for the next
                             // post-frame UI tick; 2 in; -1 off for the process (kiln.log says why)
bool g_inst_tick = false;    // subscribed to kiln.ui's UI tick (inst_mu)

// The control's plan (plan_map, after the view's): each part on its own when its feature resolved, is qualified for this
// build and its values are sane; else off with the reason state() gives. Its mids go in with the view's (hook_control).
void plan_control() {
    auto feature = [](const char* row, std::string* why) {
        if (!env().row_available || !env().row_available(row)) {
            *why = std::string(row) + " did not resolve on this build";
            return false;
        }
        std::string q;
        if (!env().qualified || !env().qualified(row, &q)) {
            *why = q.empty() ? std::string(row) + " is not qualified for this build" : q;
            return false;
        }
        return true;
    };
    std::string why_close, why_tabs, why_open;
    uint32_t ops = 0;
    for (int64_t& v : g_ctl.tab_of) v = -1;
    if (feature(kCloseRow, &why_close)) {
        if (!env().symbol("ui/HudMenuCloseTest", &g_sites.close) || !g_sites.close)
            why_close = "map.close: ui/HudMenuCloseTest did not resolve";
        else
            ops |= 1u << KILN_MAP_OP_CLOSE;
    }
    if (feature(kTabsRow, &why_tabs)) {
        // the tab numbers the game's tab keys pick (sigdb); Social is the one number in 0..tab_last no key captures
        struct Need {
            const char* name;
            uint32_t tab;
        };
        const Need need[] = {{"map/tab.map", KILN_MAP_TAB_MAP},           {"map/tab.journal", KILN_MAP_TAB_JOURNAL},
                             {"map/tab.crafting", KILN_MAP_TAB_CRAFTING}, {"map/tab.inventory", KILN_MAP_TAB_INVENTORY},
                             {"map/tab.character", KILN_MAP_TAB_CHARACTER}, {"map/tab.skills", KILN_MAP_TAB_SKILLS}};
        int64_t last = -1, none = -1;
        bool ok = env().constant("map/menu.tab_last", &last) && env().constant("map/tab.none", &none) && last > 0 &&
                  last < 32 && none > last;
        uint32_t used = 0;
        for (const Need& n : need) {
            int64_t v = -1;
            ok = ok && env().constant(n.name, &v) && v >= 0 && v <= last && !(used & (1u << v));
            if (ok) {
                used |= 1u << v;
                g_ctl.tab_of[n.tab] = v;
            }
        }
        if (ok)
            for (int64_t v = 0; v <= last; ++v)
                if (!(used & (1u << v))) g_ctl.tab_of[KILN_MAP_TAB_SOCIAL] = v;
        g_ctl.tab_last = last;
        if (!ok)
            why_tabs = "map.tabs: the menu's tab numbers did not resolve or look wrong on this build";
        else if (!env().symbol("ui/HudMenuTabRead", &g_sites.tabs) || !g_sites.tabs)
            why_tabs = "map.tabs: ui/HudMenuTabRead did not resolve";
        else
            ops |= 1u << KILN_MAP_OP_SWITCH_TAB;
    }
    if (feature(kOpenRow, &why_open)) {
        if (!env().symbol("ui/ConfirmUiApp", &g_ctl.ui_app) || !g_ctl.ui_app ||
            !env().symbol("ui/EntityScreenToggle", &g_ctl.toggle) || !g_ctl.toggle ||
            !env().symbol("ui/ConfirmFrameInsert", &g_sites.insert) || !g_sites.insert)
            why_open = "map.open: UiApp, toggleHudScreen or GameUiFrame's insertion point did not resolve";
        else if (!env().hud_value)
            why_open = "map.open: no kiln.types to name the game's HUD screens";
        else
            ops |= 1u << KILN_MAP_OP_OPEN;
    }
    // kiln.ui's current-HUD pointer chain (live_hud): CENTER needs it; map layers' screen reads it and, without the tab
    // read's mid, it tells the map screen's draw (screen_draw_now)
    struct NeedHud { const char* name; int64_t* out; };
    const NeedHud hud[] = {{"ui/sys.data", &g_ctl.sys_data}, {"ui/state.ui_state", &g_ctl.state_ui},
                           {"ui/state.play", &g_ctl.state_play}, {"ui/play.hud_screen", &g_ctl.play_hud}};
    bool have_hud = true;
    for (const NeedHud& n : hud)
        have_hud = have_hud && env().constant(n.name, n.out) && *n.out >= 0 && *n.out <= 0x100000;
    g_ctl.live = have_hud;
    // map.center: the map's own focus (no hook of its own: kiln.map's MapCanvasDraw link calls it)
    std::string why_center, why_zoom;
    if (feature(kCenterRow, &why_center)) {
        int64_t ft = -1;
        if (!have_hud)
            why_center = "map.center: the current HUD's layout did not resolve or looks wrong";
        else if (!env().symbol("ui/MapViewFocus", &g_ctl.focus) || !g_ctl.focus ||
            !env().constant("map/view.focus_time", &ft) || ft < 0 || ft > 0x1000)
            why_center = "map.center: ui/MapViewFocus or map/view.focus_time did not resolve or looks wrong";
        else if (!env().call_map_focus)
            why_center = "map.center: this kiln-core cannot call the game's map focus";
        else {
            g_ctl.focus_time = ft;
            ops |= 1u << KILN_MAP_OP_CENTER;
        }
    }
    // map.zoom: the zoom's fields; the scales are floats before their count byte (2 to 8 of them fit)
    bool zoom = false;
    if (feature(kZoomRow, &why_zoom)) {
        ZoomLayout z;
        int64_t ft = -1;
        struct NeedZ {
            const char* name;
            int64_t* out;
        };
        const NeedZ need[] = {{"map/view.step_count", &z.step_count}, {"map/view.steps", &z.steps},
                              {"map/view.zoom_index", &z.index},      {"map/view.zoom_mode", &z.mode},
                              {"map/view.zoom_from", &z.from},        {"map/view.zoom_time", &z.time}};
        bool ok = env().constant("map/view.focus_time", &ft) && ft >= 0 && ft <= 0x1000;
        for (const NeedZ& n : need) ok = ok && env().constant(n.name, n.out) && *n.out >= 0 && *n.out <= 0x1000;
        const int64_t fit = ok && z.step_count > z.steps ? (z.step_count - z.steps) / 4 : 0;
        if (!ok || fit < 2 || fit > 8) {
            why_zoom = "map.zoom: the map's zoom fields did not resolve or look wrong on this build";
        } else {
            z.max_steps = static_cast<uint32_t>(fit);
            g_ctl.zl = z;
            g_ctl.focus_time = ft;
            zoom = true;
        }
    }
    huds_known();
    {
        std::lock_guard lk(why_mu());
        g_ctl.why_close = why_close, g_ctl.why_tabs = why_tabs, g_ctl.why_open = why_open;
        g_ctl.why_center = why_center, g_ctl.why_zoom = why_zoom;
    }
    g_ctl.zoom = zoom;
    g_ctl.ops = ops;  // planned: request() takes them while the hooks wait for the tick
}

// The gate's on_disabled for the menu's two mids: a fault in its callback switched that subscription off for the session.
// On the faulting UI thread, outside the gate's locks; only atomics and the leaf why_mu here. Its op goes off for the
// session (its queued requests end UNAVAILABLE after the frame). Without the tab read the HUD screen tells the map
// screen's draw again; without the close decision the map screen's span runs from the map-tab read to the frame's end
// (screen_draw_now).
void tabs_off_after_fault() {
    g_ctl.tab_read = false;
    g_ctl.ops &= ~(1u << KILN_MAP_OP_SWITCH_TAB);
    {
        std::lock_guard lk(why_mu());
        g_ctl.why_tabs = "map.tabs: the menu's tab read faulted: off for this session";
    }
    logf(KILN_LOG_ERROR, "kiln.map: the menu's tab read went off after a fault: map.tabs is off for this session, and the "
                         "HUD screen tells the map screen's draw from now on (any game screen but the HUD counts)");
}
void close_off_after_fault() {
    g_ctl.ops &= ~(1u << KILN_MAP_OP_CLOSE);
    {
        std::lock_guard lk(why_mu());
        g_ctl.why_close = "map.close: the menu's close decision faulted: off for this session";
    }
    logf(KILN_LOG_ERROR, "kiln.map: the menu's close decision went off after a fault: map.close is off for this session, "
                         "and the map screen's draw counts from the map-tab read to the end of the UI frame");
}

// Puts the planned control's mids in (install_map, at the tick, after the view's links); a refused one turns only its
// own part off.
void hook_control() {
    uint32_t ops = g_ctl.ops.load();
    auto fail_op = [&](uint32_t op, std::string* why, const char* text) {
        ops &= ~(1u << op);
        std::lock_guard lk(why_mu());
        *why = text;
    };
    const KilnGateFunctionsApi* api = gf_api();
    auto& subs = map_gf_subs();
    if (ops & (1u << KILN_MAP_OP_CLOSE)) {
        bool ok = false;
        if (gf_use_or_prod(api, api && gf::ui::hudMenuController::tap_closeTest::is_resolved(api))) {
            subs.close_test = gf::ui::hudMenuController::tap_closeTest::modify(
                api, 0, [](gf::ui::hudMenuController::tap_closeTest::ModifyEvent& ev) {
                    on_close_test_impl(&ev.shouldClose);
                },
                0, 0, "map.close/HudMenuCloseTest", [](KilnHandle) { close_off_after_fault(); });
            ok = subs.close_test.ok();
        } else {
            ok = env().hook_mid && env().hook_mid(g_sites.close, "map.close/HudMenuCloseTest", &on_close_test) == KILN_OK;
        }
        if (!ok) fail_op(KILN_MAP_OP_CLOSE, &g_ctl.why_close, "map.close: hooking the menu's close decision failed");
    }
    if (ops & (1u << KILN_MAP_OP_SWITCH_TAB)) {
        bool ok = false;
        if (gf_use_or_prod(api, api && gf::ui::hudMenuController::tap_tabRead::is_resolved(api))) {
            subs.tab_read = gf::ui::hudMenuController::tap_tabRead::observe(
                api, 0, [](const gf::ui::hudMenuController::tap_tabRead::Event& ev) {
                    on_tab_read_impl(reinterpret_cast<uintptr_t>(ev.tabSlot));
                },
                0, 0, "map.tabs/HudMenuTabRead", [](KilnHandle) { tabs_off_after_fault(); });
            ok = subs.tab_read.ok();
        } else {
            ok = env().hook_mid && env().hook_mid(g_sites.tabs, "map.tabs/HudMenuTabRead", &on_tab_read) == KILN_OK;
        }
        if (!ok) fail_op(KILN_MAP_OP_SWITCH_TAB, &g_ctl.why_tabs, "map.tabs: hooking the menu's tab read failed");
        g_ctl.tab_read = ok;  // from the next frame on, the tab read says when the map screen draws (kiln#282)
    }
    if (ops & (1u << KILN_MAP_OP_OPEN)) {
        bool ok = false;
        if (api) {
            subs.confirm_insert = gf::ui::gameUiFrame::tap_confirmInsert::observe(
                api, 0, [](const gf::ui::gameUiFrame::tap_confirmInsert::Event&) { on_insertion_body(); },
                0, 0, "map.open/GameUiFrameInsert");
            ok = subs.confirm_insert.ok();
        } else {
            ok = env().hook_mid && env().hook_mid(g_sites.insert, "map.open/GameUiFrameInsert", &on_insertion) == KILN_OK;
        }
        if (!ok) fail_op(KILN_MAP_OP_OPEN, &g_ctl.why_open, "map.open: hooking GameUiFrame's insertion point failed");
    }
    g_ctl.ops = ops;
    std::string why;
    ops_now(&why);
    logf(KILN_LOG_INFO, "kiln.map: map control: close %s, open %s, tabs %s, centre %s, zoom steps %s (%s)",
         ops & (1u << KILN_MAP_OP_CLOSE) ? "on" : "off", ops & (1u << KILN_MAP_OP_OPEN) ? "on" : "off",
         ops & (1u << KILN_MAP_OP_SWITCH_TAB) ? "on" : "off", ops & (1u << KILN_MAP_OP_CENTER) ? "on" : "off",
         g_ctl.zoom.load() ? "on" : "off", why.c_str());
    // kiln#282: which map-canvas draw counts as the map showing on this build (screen_draw_now), said once
    logf(KILN_LOG_INFO, "kiln.map: the map shows when the game's map canvas draws %s",
         !g_ctl.tab_read.load()              ? "on any game screen but the HUD (no tab read here: a mod's canvas over the "
                                               "in-game menu or another game screen counts as the map)"
         : ops & (1u << KILN_MAP_OP_CLOSE) ? "between the menu's map-tab read and its close decision"
                                             : "after the menu's map-tab read, to the end of the UI frame (no close "
                                               "decision here)");
}

// The draw-pass trace's end of a frame (ui_map_layers.cpp): the screen shown, the game window in UI units as the UI
// system's mapping says (the part of it Map.CursorWorld uses), and whether the HUD showed the M map without the link.
void trace_frame_end(const MapCollect& c) {
    MapTraceEnd e;
    e.drawn = c.shown;  // the map screen's draw (a minimap's canvas is not a map window)
    KilnUiScreen screen{};
    const bool have = env().screen && env().screen(&screen);
    e.screen = layer_screen(c, have ? screen.hud_screen : 0);
    e.hud_map_no_link = !c.drawn && have && huds_known() && static_cast<int64_t>(screen.hud_screen) == g_ctl.hud_map.load();
    if (c.shown) {
        KilnMapView v;
        view_of(c, c.sys10, v);
        if (window_of(v, e.window)) {
            e.window_ok = true;
            e.canvas[0] = v.canvas_width, e.canvas[1] = v.canvas_height;
        }
        e.clip_src = layer_clip_of(c, v, e.clip_used);
    }
    map_trace_frame_end(e);
}

#if defined(__clang__) || defined(__GNUC__)
__attribute__((noinline))
#elif defined(_MSC_VER)
__declspec(noinline)
#endif
void map_frame_begin_init(uintptr_t sys10) {
    t_map_storage = MapCollect{};
    t_map_storage.sys10 = sys10;
    g_last_sys10.store(sys10, std::memory_order_release);
    t_map = &t_map_storage;
    map_hold_begin();
    map_layers_frame();  // v4: the UI thread, a world change (the layers' next tile generation)
    t_map_storage.trace = map_trace_on();
    if (t_map_storage.trace) map_trace_frame_begin();
    map_native_frame_begin();
}

#if defined(__clang__) || defined(__GNUC__)
__attribute__((noinline))
#elif defined(_MSC_VER)
__declspec(noinline)
#endif
void map_frame_finish(MapCollect* c, uintptr_t sys10) {
    map_native_frame_end();
    map_canvas_frame_end(false);
    if (!c) return;
    const MapCollect snap = *c;
    if (snap.trace) trace_frame_end(snap);
    publish_map(snap, sys10);
    control_after_frame(snap);
}

#if defined(__clang__) || defined(__GNUC__)
__attribute__((noinline))
#elif defined(_MSC_VER)
__declspec(noinline)
#endif
void map_frame_begin(uintptr_t sys10) {
    if (!t_map_frames.enter(map_frame_sp())) return;  // a frame inside a frame (not seen): not collected on its own
    map_frame_begin_init(sys10);
}

#if defined(__clang__) || defined(__GNUC__)
__attribute__((noinline))
#elif defined(_MSC_VER)
__declspec(noinline)
#endif
void map_frame_end(uintptr_t sys10) {
    if (!t_map_frames.leave(map_frame_sp())) return;
    MapCollect* c = t_map;
    t_map = nullptr;
    map_frame_finish(c, sys10);
}

#if defined(__clang__) || defined(__GNUC__)
__attribute__((noinline))
#elif defined(_MSC_VER)
__declspec(noinline)
#endif
void map_frame_abort() {
    if (!t_map_frames.leave(map_frame_sp())) return;
    t_map = nullptr;
    map_hold_frame(false, 0);
    map_native_frame_end();
    map_canvas_frame_end(true);
}

void hk_map_frame(void* sys10, void* p2) {
    const uintptr_t s = reinterpret_cast<uintptr_t>(sys10);
    struct AbortGuard {
        bool done = false;
        ~AbortGuard() { if (!done) map_frame_abort(); }
    } guard;
    map_frame_begin(s);
    g_map_frame_next(sys10, p2);
    guard.done = true;
    map_frame_end(s);
}

// map.hover's plan (plan_map): the feature resolved and is qualified for this build, its site and the entry's fields are
// there and sane; else off with the reason state() gives (the view and the control do not depend on it).
void plan_hover(MapLayout* l, Sites* sites) {
    std::string why;
    l->hover = false;
    std::string q;
    if (!env().row_available || !env().row_available(kHoverRow)) {
        why = "map.hover did not resolve on this build";
    } else if (!env().qualified || !env().qualified(kHoverRow, &q)) {
        why = q.empty() ? "map.hover is not qualified for this build" : q;
    } else {
        struct Need {
            const char* name;
            int64_t* out;
            int64_t hi;
        };
        const Need need[] = {{"map/screen.tooltip", &l->tooltip, 0x1000},   {"markers/entry.position", &l->e_pos, 0x400},
                             {"markers/entry.z", &l->e_z, 0x400},           {"markers/entry.type", &l->e_type, 0x400},
                             {"markers/entry.tag", &l->e_marker, 0x400},    {"map/entry.loca", &l->e_loca, 0x400}};
        bool ok = true;
        for (const Need& n : need) ok = ok && env().constant(n.name, n.out) && *n.out >= 0 && *n.out <= n.hi;
        // the entry's position is x, y at +position and z at +z (the measured MapEntry: z right after y)
        if (!ok || l->e_z != l->e_pos + 16 || (l->tooltip & 7))
            why = "map.hover: the map screen's tooltip entry or the list entry's fields did not resolve or look wrong";
        else if (!env().symbol("ui/MapHoverRead", &sites->hover) || !sites->hover)
            why = "map.hover: ui/MapHoverRead did not resolve";
        else
            l->hover = true;
    }
    if (!l->hover) sites->hover = 0;
    std::lock_guard lk(why_mu());
    g_ctl.why_hover = why;
}

// The view's sites and layout, and the control's plan (inst_mu; nothing patched). False: kiln.log says what is missing.
bool plan_map() {
    MapLayout l;
    Sites sites;
    const char* missing = nullptr;
    struct Need { const char* name; int64_t* out; };
    const Need consts[] = {{"ui/scope.node", &l.scope_node},   {"ui/node.rect", &l.node_rect},
                           {"map/view.zoom", &l.zoom},         {"map/view.size", &l.size},
                           {"map/view.cursor", &l.cursor},     {"ui/sys.frame_arg", &l.frame_arg},
                           {"ui/sys.viewport", &l.viewport},   {"ui/sys.px_per_unit", &l.ppu},
                           {"ui/sys.canvas_w", &l.canvas_w},   {"ui/sys.canvas_h", &l.canvas_h}};
    if (!env().symbol || !env().constant) missing = "sigdb";
    else if (!env().symbol("ui/GameUiFrame", &sites.frame)) missing = "ui/GameUiFrame";
    else if (!env().symbol("ui/MapCanvasDraw", &sites.draw)) missing = "ui/MapCanvasDraw";
    for (const Need& n : consts)
        if (!missing && !env().constant(n.name, n.out)) missing = n.name;
    if (missing) {
        logf(KILN_LOG_ERROR, "kiln.map: %s did not resolve on this build: no map view (the game's map is untouched)", missing);
        return false;
    }
    // what the reads rely on: small offsets into a scope, a node, the view block, the UI system
    auto small = [](int64_t v, int64_t hi) { return v >= 0 && v <= hi; };
    if (!small(l.scope_node, 0x40) || !small(l.node_rect, 0x1000) || !small(l.zoom, 0x1000) || !small(l.size, 0x1000) ||
        !small(l.cursor, 0x1000) || !small(l.frame_arg, 0x10000) || !small(l.viewport, 0x10000) ||
        !small(l.ppu, 0x10000) || !small(l.canvas_w, 0x10000) || !small(l.canvas_h, 0x10000)) {
        logf(KILN_LOG_ERROR, "kiln.map: the map view's constants look wrong on this build: no map view");
        return false;
    }
    l.clip = env().row_available && env().row_available(kClipRow) &&
             env().symbol("ui/MapCenteringOpen", &sites.centering) &&
             env().constant("map/centering.scope", &l.centering_scope) && small(l.centering_scope, 0x1000);
    // optional, in no build's sigdb yet (kiln#184): without it map layers go from the centering frame to the window
    l.parent_known =
        env().constant("ui/node.parent", &l.node_parent) && small(l.node_parent, 0x1000) && !(l.node_parent & 7);
    if (!l.parent_known) l.node_parent = 0;
    plan_hover(&l, &sites);
    g_ml = l;
    g_sites = sites;
    plan_control();
    map_native_plan();  // v3: the explored map and the zoom steps (ui_map_native.cpp)
    map_layers_plan(l.clip);  // v4: map layers (ui_map_layers.cpp)
    map_canvas_plan();        // v5: map canvases (ui_map_canvas.cpp)
    map_pan_plan();           // v5: pan limits (ui_map_pan.cpp)
    map_hold_plan(l.hover);   // since 1.0: the held map, a marker pointed at or selected, the hover card (ui_map_hold.cpp)
    map_look_plan();          // the unexplored area's look, no terrain, the arrows' tint (ui_map_look.cpp)
    map_reads_plan();         // the filters and the player arrows (ui_map_reads.cpp)
    return true;
}

// The installer ensure_installed calls for kListMap: only at the post-frame UI tick (on_map_tick). The view's links,
// then the control's mids.
bool install_map(uint32_t list) {
    if (list != kListMap) return false;
    // the draw link and the mid first, then the frame: each records only into the collector the frame link begins
    KilnResult rc = KILN_OK;
    bool draw_ok = false;
    bool frame_ok = false;
    const KilnGateFunctionsApi* api = gf_api();
    auto& subs = map_gf_subs();
    if (gf_use_or_prod(api, api && gf::ui::mapCanvasDraw::is_resolved(api))) {
        // Subscribe after first, then before, for MapCanvasDraw.
        auto draw_after = gf::ui::mapCanvasDraw::after(
            api, 0, [](const gf::ui::mapCanvasDraw::AfterEvent& ev) { map_draw_after_gf(ev.scope, ev.view); },
            0, 0, "ui.map/MapCanvasDraw");
        gf::Subscription draw_before;
        if (draw_after) {
            draw_before = gf::ui::mapCanvasDraw::before(
                api, 0, [](const gf::ui::mapCanvasDraw::BeforeEvent& ev) { map_draw_before_gf(ev.scope, ev.view); },
                0, 0, "ui.map/MapCanvasDraw");
        }
        if (draw_after && draw_before) {
            subs.draw_after = std::move(draw_after);
            subs.draw_before = std::move(draw_before);
            draw_ok = true;
        } else {
            rc = !draw_after ? draw_after.status() : draw_before.status();
            draw_before.reset();
            draw_after.reset();
        }
    } else {
        rc = env().hook_raw ? env().hook_raw(g_sites.draw, "ui.map/MapCanvasDraw", 0, reinterpret_cast<void*>(&hk_map_draw),
                                             reinterpret_cast<void**>(&g_map_draw_next))
                            : KILN_ERR_UNAVAILABLE;
        draw_ok = rc == KILN_OK && g_map_draw_next != nullptr;
    }
    if (rc == KILN_OK && g_ml.clip) {
        bool clip_ok = false;
        if (gf_use_or_prod(api, api && gf::ui::mapCentering::tap_open::is_resolved(api))) {
            subs.centering = gf::ui::mapCentering::tap_open::observe(
                api, 0, [](const gf::ui::mapCentering::tap_open::Event& ev) {
                    on_centering_impl(reinterpret_cast<uintptr_t>(ev.stackPtr));
                },
                0, 0, "ui.map/MapCenteringOpen");
            clip_ok = subs.centering.ok();
        } else {
            clip_ok = env().hook_mid && env().hook_mid(g_sites.centering, "ui.map/MapCenteringOpen", &on_centering) == KILN_OK;
        }
        if (!clip_ok) {
            logf(KILN_LOG_WARN, "kiln.map: hooking MapCenteringFrame failed: the view has no clip rectangle");
            g_ml.clip = false;
        }
    }
    if (rc == KILN_OK && g_ml.hover) {
        bool hover_ok = false;
        if (gf_use_or_prod(api, api && gf::ui::mapHoverCard::tap_entry::is_resolved(api))) {
            subs.hover = gf::ui::mapHoverCard::tap_entry::observe(
                api, 0, [](const gf::ui::mapHoverCard::tap_entry::Event& ev) {
                    on_hover_read_impl(reinterpret_cast<uintptr_t>(ev.mapScreen));
                },
                0, 0, "map.hover/MapHoverRead");
            hover_ok = subs.hover.ok();
        } else {
            hover_ok = env().hook_mid && env().hook_mid(g_sites.hover, "map.hover/MapHoverRead", &on_hover_read) == KILN_OK;
        }
        if (hover_ok) {
            g_hover_on = true;
        } else {
            g_ml.hover = false;
            {
                std::lock_guard lk(why_mu());
                g_ctl.why_hover = "map.hover: hooking the map's hover-card read failed";
            }
            map_hold_no_screen();
        }
        logf(KILN_LOG_INFO, "kiln.map: the game's own marker under the cursor is %s",
             g_hover_on.load() ? "read in each frame (map.hover)" : "not read: hooking the map's hover-card read failed");
    } else if (rc == KILN_OK) {
        std::string why;
        {
            std::lock_guard lk(why_mu());
            why = g_ctl.why_hover;
        }
        logf(KILN_LOG_INFO, "kiln.map: the game's own marker under the cursor is not read (%s)", why.c_str());
    }
    if (rc == KILN_OK) {
        if (api) {
            // Subscribe after first, then before, so an in-flight UI frame can never run before without after.
            auto after = gf::ui::gameUiFrame::after(
                api, 0, [](const gf::ui::gameUiFrame::AfterEvent& ev) {
                    map_frame_end(reinterpret_cast<uintptr_t>(ev.uiSystem));
                },
                /*priority=*/90, 0, "ui.map/GameUiFrame");
            gf::Subscription before;
            if (after) {
                before = gf::ui::gameUiFrame::before(
                    api, 0, [](const gf::ui::gameUiFrame::BeforeEvent& ev) {
                        map_frame_begin(reinterpret_cast<uintptr_t>(ev.uiSystem));
                    },
                    /*priority=*/90, 0, "ui.map/GameUiFrame");
            }
            if (after && before) {
                subs.frame_after = std::move(after);
                subs.frame_before = std::move(before);
                frame_ok = true;
            } else {
                rc = !after ? after.status() : before.status();
                before.reset();
                after.reset();
            }
        } else {
            rc = env().hook_raw ? env().hook_raw(g_sites.frame, "ui.map/GameUiFrame", 90, reinterpret_cast<void*>(&hk_map_frame),
                                                 reinterpret_cast<void**>(&g_map_frame_next))
                                : KILN_ERR_UNAVAILABLE;
            frame_ok = rc == KILN_OK && g_map_frame_next != nullptr;
        }
    }
    if (rc != KILN_OK || !draw_ok || !frame_ok) {
        subs.frame_before.reset();
        subs.frame_after.reset();
        subs.hover.reset();
        subs.centering.reset();
        subs.draw_before.reset();
        subs.draw_after.reset();
        logf(KILN_LOG_ERROR, "kiln.map: hooking the map screen failed (%d): no map view (the game's map is untouched)", rc);
        g_ctl.ops = 0;
        g_hover_on = false;
        return false;
    }
    logf(KILN_LOG_INFO, "kiln.map: the world map's view is read in each UI frame (clip %s)", g_ml.clip ? "on" : "off");
    hook_control();
    map_native_hook();  // v3: the link on the game's discover (map.fog.reveal)
    map_layers_hook(g_ml.clip);  // v4: map layers draw from the MapCanvasDraw link from now on
    map_canvas_hook();           // v5: canvases draw on the play HUD's close (they need this frame link's collector)
    map_pan_hook();              // v5: pan limits act in the map view update
    return true;
}

struct MapInstaller {
    MapInstaller() { set_installer(kListMap, &install_map); }
} g_map_installer;

void install_tick();
// kiln.ui's UI tick, after the game's UI frame (the UI thread): puts the planned hooks in once. A refused install
// (the view's links or an individual control mid) ends its queued requests UNAVAILABLE here; the others keep waiting.
void on_map_tick(uint64_t, void*) {
    if (g_inst.load(std::memory_order_acquire) == 1) install_tick();
    // v3, at every tick once installed or refused: the explored map's header, the reveals' ends (ui_map_native.cpp)
    const int s = g_inst.load(std::memory_order_acquire);
    if (s == 2 || s == -1) map_native_tick(s == 2);
    if (s != 2) return;
    map_canvas_turn_tick();  // a turned canvas's mids, once one is asked for
    map_hold_tick();         // the same for a held map, the hover card's texts,
    map_look_tick();         // the map's look and the terrain
}

void install_tick() {
    std::lock_guard lk(inst_mu());
    if (g_inst.load(std::memory_order_acquire) != 1) return;
    const bool ok = ensure_installed(kListMap);
    g_inst.store(ok ? 2 : -1, std::memory_order_release);
    std::vector<Ended> ended;
    {
        std::lock_guard cl(ctl_mu());
        const uint32_t ops = with_open_menu(g_ctl.ops.load());
        for (Req& q : g_reqs)
            if (!ok || !(ops & (1u << q.op)) ||
                (q.op == KILN_MAP_OP_OPEN && q.screen == KILN_MAP_SCREEN_MENU_TAB &&
                 !(ops & (1u << KILN_MAP_OP_SWITCH_TAB))))
                end_locked(q, KILN_MAP_REFUSED, KILN_MAP_WHY_UNAVAILABLE,
                           "kiln.map could not put this operation's hooks in (kiln.log says why): nothing was done");
        g_reqs.erase(std::remove_if(g_reqs.begin(), g_reqs.end(), [](const Req& q) { return q.ended; }), g_reqs.end());
        ended.swap(g_ended);
    }
    deliver(ended);
}

// True when the hooks are in or planned for the next post-frame UI tick (then requests queue). Any thread; nothing is
// patched here. False: off for the process (map.view off, its row reported off) or not yet (kiln.ui's tick not there,
// kiln.caps holding map.view: asked again at the next use).
bool map_ensure() {
    const int s = g_inst.load(std::memory_order_acquire);
    if (s != 0) return s > 0;
    std::lock_guard lk(inst_mu());
    if (g_inst.load(std::memory_order_acquire) != 0) return g_inst.load(std::memory_order_acquire) > 0;
    // ensure_installed's own gates first (it runs them again at the tick)
    if (!env().row_available || !env().row_available(row_of(kListMap))) return false;
    if (!env().layout_supported || !env().layout_supported()) {
        disable_kind(kListMap, "private UI layout is not measured for this client image");
        g_inst.store(-1, std::memory_order_release);
        return false;
    }
    if (!plan_map()) {
        if (env().row_off) env().row_off(row_of(kListMap), "kiln.map could not resolve its game sites; kiln.log says why");
        g_inst.store(-1, std::memory_order_release);
        return false;
    }
    if (!g_inst_tick) {
        if (!env().subscribe_ui_tick || !env().subscribe_ui_tick(&on_map_tick, nullptr)) return false;
        g_inst_tick = true;
    }
    g_inst.store(1, std::memory_order_release);
    return true;
}

KilnResult KILN_CALL map_view(KilnMapView* out) {
    if (!out || out->size < KILN_MAP_VIEW_V1_SIZE) return KILN_ERR_INVALID_ARGUMENT;
    try {
        if (!env().client_side || !env().client_side()) return KILN_ERR_UNAVAILABLE;
        if (!map_ensure()) return KILN_ERR_UNAVAILABLE;
        KilnMapView v;
        {
            std::lock_guard lk(map_mu());
            v = g_map_latest;
        }
        const uint64_t now = env().tick_ms ? env().tick_ms() : 0;
        // a v1 caller (128 bytes) gets v1: no hover flag without its fields
        const uint32_t n = out->size < sizeof v ? KILN_MAP_VIEW_V1_SIZE : static_cast<uint32_t>(sizeof v);
        if (n < KILN_MAP_VIEW_HOVER_SIZE) v.flags &= ~uint32_t{KILN_MAP_VIEW_HOVER};
        v.size = n;
        v.age_ms = v.capture_ms && now >= v.capture_ms ? now - v.capture_ms : 0;
        std::memcpy(out, &v, n);  // a larger caller struct keeps its tail
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}


KilnResult KILN_CALL map_cursor(double* x, double* z) {
    if (!x || !z) return KILN_ERR_INVALID_ARGUMENT;
    KilnMapView v{};
    v.size = sizeof v;
    const KilnResult rc = map_view(&v);
    if (rc != KILN_OK) return rc;
    ClientNow before{};
    if (!(v.flags & KILN_MAP_VIEW_OPEN) || !(v.flags & KILN_MAP_VIEW_PIXELS) || !v.capture_ms || v.age_ms > 120 ||
        !env().client || !env().client(&before) || before.session != v.session || !env().cursor_client)
        return KILN_ERR_NOT_FOUND;
    float px = 0, py = 0, cw = 0, ch = 0;
    if (!env().cursor_client(&px, &py, &cw, &ch) || !std::isfinite(px) || !std::isfinite(py) ||
        !std::isfinite(cw) || !std::isfinite(ch) || !(cw > 0) || !(ch > 0) || !(v.pixels_per_unit > 0) ||
        !(v.map_width > 0) || !(v.map_height > 0)) return KILN_ERR_NOT_FOUND;
    const double vw = v.viewport_width + 2.0 * v.viewport_x, vh = v.viewport_height + 2.0 * v.viewport_y;
    if (!(vw > 0) || !(vh > 0)) return KILN_ERR_NOT_FOUND;
    const double ux = (px * vw / cw - v.viewport_x) / v.pixels_per_unit;
    const double uy = (py * vh / ch - v.viewport_y) / v.pixels_per_unit;
    const double wx = (ux - v.map_x) / v.map_width * v.world_width;
    const double wz = (1.0 - (uy - v.map_y) / v.map_height) * v.world_depth;
    if (!std::isfinite(wx) || !std::isfinite(wz) || wx < 0 || wz < 0 || wx > v.world_width || wz > v.world_depth ||
        ((v.flags & KILN_MAP_VIEW_CLIP) && (ux < v.clip_x || uy < v.clip_y || ux > v.clip_x + v.clip_width ||
                                         uy > v.clip_y + v.clip_height))) return KILN_ERR_NOT_FOUND;
    ClientNow after{};
    if (!env().client(&after) || after.session != before.session) return KILN_ERR_NOT_FOUND;
    *x = wx;
    *z = wz;
    return KILN_OK;
}

KilnResult KILN_CALL map_state(KilnMapState* out) {
    if (!out || out->size < sizeof(KilnMapState)) return KILN_ERR_INVALID_ARGUMENT;
    try {
        KilnMapState st{};
        st.size = sizeof st;
        if (!env().client_side || !env().client_side()) {
            std::snprintf(st.reason, sizeof st.reason, "the world map is a game client's");
            std::memcpy(out, &st, sizeof st);
            return KILN_ERR_UNAVAILABLE;
        }
        if (!map_ensure()) {
            std::snprintf(st.reason, sizeof st.reason, "kiln.map's view (map.view) is off on this build");
            std::memcpy(out, &st, sizeof st);
            return KILN_ERR_UNAVAILABLE;
        }
        {
            std::lock_guard lk(map_mu());
            st = g_state_latest;
            const uint64_t now = env().tick_ms ? env().tick_ms() : 0;
            if (now > g_state_ms + kKilnClosingStaleMs) st.flags &= ~uint32_t{KILN_MAP_STATE_KILN_CLOSING};
        }
        st.size = sizeof st;
        if (st.frame == 0) st.zoom_step = -1, st.zoom_steps = 0;  // no frame published yet
        if (g_ctl.zoom.load()) st.flags |= KILN_MAP_STATE_ZOOM;
        if (g_hover_on.load()) st.flags |= KILN_MAP_STATE_HOVER;
        std::string why;
        st.ops = ops_now(&why);
        std::snprintf(st.reason, sizeof st.reason, "%s", why.c_str());
        {
            std::lock_guard lk(ctl_mu());
            uint32_t n = 0;
            for (const Req& q : g_reqs) n += q.ended ? 0 : 1;
            st.pending = n;
        }
        std::memcpy(out, &st, sizeof st);  // a larger caller struct keeps its tail
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_request(KilnOwner owner, const KilnMapRequest* req, KilnMapDoneFn done, void* user,
                                 uint64_t* id) {
    if (id) *id = 0;
    if (!owner || !req || !done || !id || req->size < sizeof(KilnMapRequest)) return KILN_ERR_INVALID_ARGUMENT;
    const bool open_menu = req->op == KILN_MAP_OP_OPEN_MENU;
    if (!open_menu && (req->op < KILN_MAP_OP_CLOSE || req->op > KILN_MAP_OP_CENTER)) return KILN_ERR_INVALID_ARGUMENT;
    if (open_menu && req->screen != KILN_MAP_SCREEN_MENU_TAB) return KILN_ERR_INVALID_ARGUMENT;
    if (req->op == KILN_MAP_OP_OPEN && req->screen != KILN_MAP_SCREEN_STANDALONE && req->screen != KILN_MAP_SCREEN_MENU_TAB)
        return KILN_ERR_INVALID_ARGUMENT;
    if ((open_menu || req->op == KILN_MAP_OP_SWITCH_TAB) && (req->tab < KILN_MAP_TAB_MAP || req->tab > KILN_MAP_TAB_SOCIAL))
        return KILN_ERR_INVALID_ARGUMENT;
    if (req->op == KILN_MAP_OP_CENTER && (!std::isfinite(req->x) || !std::isfinite(req->z) || req->zoom_step < -1))
        return KILN_ERR_INVALID_ARGUMENT;
    try {
        if (!env().client_side || !env().client_side()) return KILN_ERR_UNAVAILABLE;
        if (env().owner_alive && !env().owner_alive(owner)) return KILN_ERR_REVOKED;
        if (!map_ensure()) return KILN_ERR_UNAVAILABLE;
        if (!(ops_now(nullptr) & (1u << req->op))) return KILN_ERR_UNAVAILABLE;
        if (req->op == KILN_MAP_OP_CENTER && req->zoom_step >= 0 && !g_ctl.zoom.load()) return KILN_ERR_UNAVAILABLE;
        if ((open_menu || req->op == KILN_MAP_OP_SWITCH_TAB) && (req->tab == KILN_MAP_TAB_SOCIAL || game_tab(req->tab) < 0))
            return KILN_ERR_UNAVAILABLE;  // Social: the game offers it only in some sessions (its gate is not mapped)
        if (req->op == KILN_MAP_OP_OPEN && req->screen == KILN_MAP_SCREEN_MENU_TAB &&
            !(ops_now(nullptr) & (1u << KILN_MAP_OP_SWITCH_TAB)))
            return KILN_ERR_UNAVAILABLE;
        KilnUiScreen s{};
        s.size = sizeof s;
        if (!env().thread_id || !env().screen || !env().screen(&s) || !s.ui_thread || env().thread_id() != s.ui_thread)
            return KILN_ERR_WRONG_THREAD;
        std::lock_guard lk(ctl_mu());
        uint32_t open = 0;
        for (const Req& q : g_reqs) open += q.ended ? 0 : 1;
        if (open >= KILN_MAP_REQUESTS) return KILN_ERR_BUFFER_TOO_SMALL;
        Req q;
        q.id = g_next_id++;
        q.owner = owner;
        q.done = done;
        q.user = user;
        q.op = req->op;
        q.screen = req->screen;
        q.tab = req->tab;
        q.session = req->session;
        q.generation = req->generation;
        q.x = req->x;
        q.z = req->z;
        q.zoom_step = req->zoom_step;
        q.made_ms = env().tick_ms ? env().tick_ms() : 0;
        g_reqs.push_back(q);
        *id = q.id;
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

const KilnMapApi g_map_api = {{sizeof(KilnMapApi), KILN_MAP_VERSION}, &map_view, &map_state, &map_request,
                               &map_fog, &map_fog_read, &map_fog_reveal, &map_fog_range, &map_zoom_steps,
                               &map_invalidate_markers, &map_cursor, &map_fog_extent,
                               // v4: map layers (ui_map_layers.cpp)
                               &map_layer_create, &map_layer_update, &map_layer_destroy, &map_layer_draw_tile,
                               &map_layer_supply, &map_layer_release_tile, &map_layer_clear, &map_layer_info,
                               // v5: map canvases (ui_map_canvas.cpp) and pan limits (ui_map_pan.cpp)
                               &map_canvas_create, &map_canvas_update, &map_canvas_destroy, &map_canvas_info,
                               &map_pan_limit, &map_pan_limit_remove, &map_pan_info,
                               // since 1.0: a pan limit read back (ui_map_pan.cpp)
                               &map_pan_limit_info,
                               // since 1.0 (kiln#453): ui_map_hold.cpp, ui_map_look.cpp, ui_map_reads.cpp
                               &map_hold, &map_hold_remove, &map_hold_info, &map_selected, &map_select, &map_card,
                               &map_look_set, &map_look_remove, &map_look_info, &map_filters, &map_players};
static_assert(sizeof(KilnMapApi) == KILN_MAP_V7_SIZE, "every slot is filled above");

}  // namespace

const KilnMapApi* map_table() { return &g_map_api; }
bool map_native_ensure() { return map_ensure(); }
bool map_installed() { return g_inst.load(std::memory_order_acquire) == 2; }
bool map_refused() { return g_inst.load(std::memory_order_acquire) == -1; }
uintptr_t map_frame_sys10() { return t_map && t_map_frames.depth == 1 ? t_map->sys10 : 0; }
bool map_screen_draw() { return t_map && !map_in_canvas_call() && screen_draw_now(*t_map); }
bool map_same_session() { return g_tr.session && session_now() == g_tr.session; }
bool map_mouse_held() { return mouse_held(); }
bool map_ui_thread() {
    KilnUiScreen s{};
    s.size = sizeof s;
    return env().thread_id && env().screen && env().screen(&s) && s.ui_thread && env().thread_id() == s.ui_thread;
}
uintptr_t map_play_data() {
    const uintptr_t sys10 = g_last_sys10.load(std::memory_order_acquire);
    uintptr_t data = 0, state = 0, play = 0;
    uint8_t ui = 0;
    if (!g_ctl.live || !sys10 || !game_read(sys10 + static_cast<uintptr_t>(g_ctl.sys_data), &data) || !data ||
        !game_read(data, &state) || !state || !game_read(state + static_cast<uintptr_t>(g_ctl.state_ui), &ui) ||
        ui != KILN_UI_STATE_PLAY || !game_read(state + static_cast<uintptr_t>(g_ctl.state_play), &play))
        return 0;
    return play;
}
uint32_t map_zoom_room() { return g_ctl.zoom.load() ? g_ctl.zl.max_steps : 0; }

void map_owner_retired(KilnOwner owner) {
    map_native_owner_retired(owner);  // v3: its reveals, discovery range and zoom steps
    map_layers_owner_retired(owner);  // v4: its layers end (their release runs once their last callback returned)
    map_canvas_owner_retired(owner);  // v5: its canvases are gone from the next UI frame
    map_pan_owner_retired(owner);     // v5: its pan limits end
    map_hold_owner_retired(owner);    // since 1.0: the map it held moves again
    map_look_owner_retired(owner);
    std::lock_guard lk(ctl_mu());
    for (Req& q : g_reqs)
        if (q.owner == owner) q.ended = true;  // without a call
    std::vector<Ended> keep;
    for (Ended& e : g_ended)
        if (e.owner != owner) keep.push_back(e);
    g_ended.swap(keep);
}

void map_reset_for_tests() {
    auto& subs = map_gf_subs();
    subs.confirm_insert.reset();
    subs.tab_read.reset();
    subs.close_test.reset();
    subs.frame_before.reset();
    subs.frame_after.reset();
    subs.hover.reset();
    subs.centering.reset();
    subs.draw_before.reset();
    subs.draw_after.reset();
    t_map_draw_stack.depth = 0;
    t_map_draw_stack.overflow = 0;
    t_map = nullptr;
    t_map_frames.reset();
    reset_for_tests();
    map_native_reset_for_tests();
    map_layers_reset_for_tests();
    map_canvas_reset_for_tests();
    map_pan_reset_for_tests();
    map_hold_reset_for_tests();
    map_look_reset_for_tests();
    map_reads_reset_for_tests();
    g_last_sys10 = 0;
    g_ml = MapLayout{};
    g_map_frame_next = nullptr;
    g_map_draw_next = nullptr;
    {
        std::lock_guard lk(map_mu());
        g_map_latest = KilnMapView{};
        g_state_latest = KilnMapState{};
        g_state_ms = 0;
    }
    {
        std::lock_guard il(inst_mu());
        g_inst = 0;
        g_inst_tick = false;
        g_sites = Sites{};
    }
    std::lock_guard lk(ctl_mu());
    g_reqs.clear();
    g_ended.clear();
    g_next_id = 1;
    g_tr = Track{};
    g_generations = 0;
    g_ctl.ops = 0;
    g_ctl.zoom = false;
    g_ctl.tab_read = false;
    g_ctl.live = false;
    {
        std::lock_guard wl(why_mu());
        g_ctl.why_close.clear();
        g_ctl.why_tabs.clear();
        g_ctl.why_open.clear();
        g_ctl.why_center.clear();
        g_ctl.why_zoom.clear();
        g_ctl.why_hover.clear();
    }
    g_hover_on = false;
    g_ctl.focus = 0;
    g_ctl.focus_time = 0;
    g_ctl.zl = ZoomLayout{};
    g_ctl.ui_app = g_ctl.toggle = 0;
    for (int64_t& v : g_ctl.tab_of) v = -1;
    g_ctl.tab_last = -1;
    g_ctl.hud_ingame = g_ctl.hud_map = g_ctl.hud_menu = -1;
}

}  // namespace kiln::uivalues
