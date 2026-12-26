// SPDX-License-Identifier: MIT
// gate: binder localMap (the game's world map as this client draws it: map canvases draw it into a rectangle of the play
// HUD, client-owned kind localMap, schema/registry/localMap.json; DESIGN 8.1 G15)
// kiln.map v5 map canvases (dev.33 lane atlas, Q6; abi/services/kiln_map.h "v5"): the game's world map drawn by the
// game's own map renderer into a rectangle of the play HUD a mod names (a minimap, a region view). A mid on the play
// HUD path before its visibility scope closes (ui/PlayHudClose, inside PlayStateUi after the HUD screen, the loot log and every HUD widget),
// so canvases draw over the HUD in the game's own UI pass. Per canvas, in a frame whose UI context records draws:
//   UiScopeOpen(scope, Kiln's node name for the canvas)        the node belongs to the visible HUD scope
//   node rectangle := the projected world (saved first)        MapCanvasDraw lays the map out from it
//   ClipPush(ctx, the canvas rectangle, intersect)             the game's own UI scissor (its depth checked after)
//   MapCanvasDraw(scope, Kiln's view block)                    zoom (UI units a metre), the world's size, its fit
//   ClipPop(ctx); node rectangle := the saved one; UiFrameEnd(scope)
// A round canvas (KILN_MAP_CANVAS_ROUND, 0.2.0-dev.33.17, kiln#329) repeats ClipPush / MapCanvasDraw / ClipPop once per
// piece of its ellipse's stepped outline (mapcanvas::round_pieces), each piece checked as the rectangle is.
// The frame's draw limit (0.2.0-dev.33.27): before the first canvas is drawn, the ones that fit whole into what is left
// of the frame's scissor rectangles are picked (mapcanvas::share_room); the others draw nothing and answer
// KILN_MAP_CANVAS_WHY_DRAW_LIMIT.
// Each call is the game's own code under a structured-exception guard; a fault turns canvases off until the game
// restarts (the clip is still popped and the scope closed when the fault came later). Before drawing Kiln checks the
// map materials, the window stack UiScopeOpen increments and the active window (map-canvas.json). kiln.map's own
// MapCanvasDraw links skip these calls (map_set_canvas_call): the M map's view, CENTER, the zoom steps and map layers
// see only the game's map.
// Evidence: sigdb/symbols/client.d/map-canvas.json (client 27234833, static only); projection: ui_map_canvas_core.h.
#include <algorithm>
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

constexpr const char* kCanvasRow = "map.canvas";
constexpr const char* kTurnRow = "map.canvas_rotation";  // turned canvases (since 1.0): optional on top of map.canvas
// kiln-game-value: not a game value: Kiln's own zeroed block for the view MapCanvasDraw reads (only zoom and fit, map-canvas.json).
// It is larger than the game's view block (0x270, the map view's init); the fields are written at sigdb map/view.zoom,
// map/view.size and map/view.fit, which the constants load below limits to 0x3f8 and 0x3fc so they always fit.
constexpr size_t kCanvasView = 0x400;
// kiln-game-value: not a game value: Kiln's own zeroed buffer for the scope UiScopeOpen fills (0x28 bytes; map menu scopes sit
// 0x28 apart), larger than that; the constants load below limits sigdb ui/scope.node to 0x30.
constexpr size_t kCanvasScope = 0x40;

struct CanvasSites {
    uintptr_t grid_gate = 0, submitted = 0, ui_global = 0, layer_pop = 0;
    int64_t active_command = 0, owner_ctx = 0, layer_depth = 0, layer = 0;
    uintptr_t close = 0, scope_open = 0, frame_end = 0, draw = 0, clip_push = 0, clip_pop = 0, frame_ctx = 0, fit_base = 0;
    int64_t scope_node = 0, node_rect = 0, ctx_kind = 0, kind_draw = 0, draw_list = 0, clip_depth = 0;
    int64_t scissor_depth = 0, scissor_count = 0, windows = 0, window_count = 0, window_node = 0, terrain = 0, fog = 0;
    int64_t zoom = 0, size = 0, fit = 0, hud_flags = 0, hide_hud = 0;
    int64_t lod = 0, lod_count = 0, transform_depth = 0, transforms = 0;
    int64_t commands = 0, command_count = 0, terrain_layer = 0;
    int64_t frame_play = 0, frame_draw = 0, play_data = 0, world_size = 0, material = 0;
    int64_t sys_data = 0, state_ui = 0, state_play = 0, play_hud = 0, frame_arg = 0, canvas_w = 0, canvas_h = 0;
    uintptr_t quad_turn = 0, edge_gate = 0;  // kTurnRow's mids
    int64_t turn_rect = 0, turn_angle = 0;   // MapTerrainQuad's locals, from its rsp
};
CanvasSites g_cs;                          // map_canvas_plan's (inst_mu), read on the UI thread once the mid is in
std::atomic<int> g_canvas_plan{0};         // 0 not planned, 1 planned, -1 off (CanvasState::why says why)
std::atomic<bool> g_canvas_hooked{false};  // the mid is in
thread_local bool t_canvas_call = false;
std::atomic<bool> g_can_turn{false};     // kTurnRow planned, and its mids not refused
std::atomic<bool> g_turn_wanted{false};  // a canvas asked to be turned: only then do kTurnRow's mids go in
std::atomic<bool> g_turn_hooked{false};  // they are in
thread_local bool t_turning = false;  // Kiln's own draw of a turned canvas is running
thread_local mapcanvas::Turn t_turn;
// MapCanvasDraw can return normally before emitting terrain. Only its post-submit mid on our draw list counts.
thread_local uintptr_t t_expected_list = 0;
thread_local bool t_submitted = false;
thread_local uint16_t t_scissor = 0, t_shader = 0;

// The resource becomes available only inside MapCanvasDraw. At its null test the game
// holds a reference until cleanup. Take the same exit for an unusable grid, keeping
// r12 intact so cleanup still releases it. Never steer the ordinary map.
void KILN_CALL on_canvas_grid(KilnRegisters* r, void*) {
    if (!r || !t_canvas_call || !t_expected_list || !r->r12) return;
    // kiln-game-value: kept: the game's two tile-id tables hold 100 entries each (400 bytes of 32-bit ids on 27234833; ui/MapCanvasGridGate
    // names them); checked against the exe by map_canvas_pan_sigdb_test.py, reviewed in the 33.3 check fix.
    constexpr uint64_t cells = 100;
    uint32_t grid[2];
    if (!env().read(grid, r->r12, sizeof grid) || !grid[0] || !grid[1] ||
        uint64_t{grid[0]} * grid[1] > cells)
        r->rflags |= 1u << 6;  // ZF at JE, before either table is populated
}

// The quad routine can return without submitting (e.g. zero alpha, no shader, failed growth).
// A new scissor index is unique in this list. Only a terrain command using it can witness this call.
// The game's draw command, copied verbatim.
struct CanvasCommand {
    uint16_t layer, order;
    uint32_t reserved, texture;
    uint16_t geometry[4];
    uint16_t shader, scissor, other, flags, binding, tail;
};
// kiln-game-value: sigdb @map/canvas.commands (its pattern holds the append's `shl rcx, 5` and the two 16-byte copies: a
// command of another size no longer matches and map.canvas is held)
static_assert(sizeof(CanvasCommand) == 32 && offsetof(CanvasCommand, shader) == 20 &&
              offsetof(CanvasCommand, scissor) == 22 && offsetof(CanvasCommand, binding) == 28);

void KILN_CALL on_terrain_submitted(KilnRegisters* r, void*) {
    if (!t_canvas_call || !r || !t_expected_list || r->rbx != t_expected_list) return;
    uintptr_t commands = 0;
    uint64_t count = 0;
    CanvasCommand last{};
    if (game_read(r->rbx + g_cs.command_count, &count) && count &&
        game_read(r->rbx + g_cs.commands, &commands) && commands &&
        count <= (UINTPTR_MAX - commands) / sizeof last &&
        game_read(commands + (count - 1) * sizeof last, &last) &&
        (last.layer & 0xff) == g_cs.terrain_layer && last.scissor == t_scissor &&
        last.shader == t_shader && last.binding && (last.flags >> 8) != 0xff)
        t_submitted = true;
}

// A turned canvas (KilnMapCanvasDesc.rotation), only inside Kiln's own draw of one: MapTerrainQuad's rectangle and
// angle are its locals, and the game's vertex builder turns the quad about that rectangle's own centre.
void KILN_CALL on_quad_turn(KilnRegisters* r, void*) {
    if (!t_turning || !t_canvas_call || !r || !r->rsp) return;
    const uintptr_t rect_at = r->rsp + static_cast<uintptr_t>(g_cs.turn_rect);
    const uintptr_t angle_at = r->rsp + static_cast<uintptr_t>(g_cs.turn_angle);
    float rect[4], angle = 0;
    if (!env().write || !env().read(rect, rect_at, sizeof rect) || !env().read(&angle, angle_at, sizeof angle)) return;
    mapcanvas::turn_quad(t_turn, rect);
    angle += t_turn.radians;
    env().write(rect_at, rect, sizeof rect);
    env().write(angle_at, &angle, sizeof angle);
}

// The art around the world past the map's edges is cut to unturned rectangles, so a turned canvas has none: its function
// returns at once when it reads no window.
std::atomic<bool> g_edge_hidden{false};
std::mutex g_edge_mu;
bool g_edge_hooked = false;
void KILN_CALL on_frame_art(KilnRegisters* r, void*) {
    if (r && (t_canvas_call ? t_turning : g_edge_hidden.load(std::memory_order_acquire))) r->rax = 0;
}

// This frame's passes of the play HUD: the mid ran, a canvas drew, a canvas was left out by the draw limit.
thread_local bool t_hud_seen = false, t_hud_drew = false, t_hud_limited = false;
mapcanvas::HeldUse g_use;                    // the UI thread's
std::atomic<bool> g_limit_logged{false}, g_cut_logged{false};

struct MapCanvas {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    std::string name;
    uint32_t flags = 0;
    KilnMapWorldBounds world{};
    float clip[4] = {};
    float rotation = 0;  // the bearing at the top, degrees (desc.rotation)
    // the last UI frame of the play HUD
    uint32_t state = KILN_MAP_CANVAS_WAITING, why = KILN_MAP_CANVAS_WHY_NO_FRAME;
    bool cut = false;  // why DRAW_LIMIT, but it stopped part way: its map draws took more of the list than Kiln counts
    uint64_t frame = 0, session = 0, draws = 0;
    KilnMapWorldBounds visible{};
    float upm = 0, world_w = 0, world_d = 0, canvas_w = 0, canvas_h = 0;
};
struct CanvasState {
    std::vector<MapCanvas> list;
    KilnHandle next = 1;
    uint64_t draws = 0;       // canvases drawn, all frames
    uint64_t drawn_session = 0;  // zero if the last frame drew nothing
    std::string why;          // why the feature is off ("" while it is not)
};
std::mutex& canvas_mu() {
    static auto* m = new std::mutex;  // never destroyed: the UI thread may run the mid while the process ends
    return *m;
}
CanvasState& canvases() {
    static auto* s = new CanvasState;
    return *s;
}

// Handles increase in creation order and erasure keeps that order. HUD mods can update
// and poll every canvas each frame, so avoid a full registry scan for each operation.
MapCanvas* find_canvas_locked(KilnHandle handle) {
    auto& list = canvases().list;
    auto at = std::lower_bound(list.begin(), list.end(), handle,
                               [](const MapCanvas& c, KilnHandle h) { return c.handle < h; });
    return at != list.end() && at->handle == handle ? &*at : nullptr;
}

// The longest of the reasons below, and the one of a canvas that was picked to fit whole and stopped part way:
// KilnMapCanvasInfo.reason must hold each whole.
constexpr const char* kLimitText =
    "the frame's draw limit is reached: the canvas does not fit whole beside the game's UI and the other canvases";
static_assert(std::char_traits<char>::length(kLimitText) < KILN_MAP_REASON);
constexpr const char* kCutText =
    "the canvas stopped part way: a map draw took more clip rectangles than Kiln counts and the frame's list ran out";
static_assert(std::char_traits<char>::length(kCutText) < KILN_MAP_REASON);

const char* canvas_why_text(uint32_t why) {
    switch (why) {
        case KILN_MAP_CANVAS_WHY_NONE: return "";
        case KILN_MAP_CANVAS_WHY_UNAVAILABLE: return "map canvases are not available on this client";
        case KILN_MAP_CANVAS_WHY_NO_FRAME: return "waiting for the game's UI frames (kiln.map's hooks go in at the next one)";
        case KILN_MAP_CANVAS_WHY_NOT_PLAYING: return "no world is being played (title screen, loading)";
        case KILN_MAP_CANVAS_WHY_SCREEN: return "the play HUD is hidden or covered by another screen";
        case KILN_MAP_CANVAS_WHY_HIDDEN: return "hidden (KILN_MAP_CANVAS_HIDDEN)";
        case KILN_MAP_CANVAS_WHY_MAP_NOT_READY: return "the game's world map is not ready to draw";
        case KILN_MAP_CANVAS_WHY_FAULTED: return "a game call faulted while drawing a canvas: canvases are off until the game restarts";
        case KILN_MAP_CANVAS_WHY_OFF_SCREEN: return "the rectangle is outside the game's UI canvas";
        case KILN_MAP_CANVAS_WHY_NOT_DRAW_PASS: return "the last UI pass recorded no draws";
        case KILN_MAP_CANVAS_WHY_DRAW_LIMIT: return kLimitText;
        case KILN_MAP_CANVAS_WHY_NO_ROTATION: return "this game build cannot turn a map canvas: set its rotation to 0";
        default: return "";
    }
}

// Why a canvas is off, as the number beside the text `off`: every canvas says FAULTED once one's fault turned them all off,
// also one that did not draw in that frame.
uint32_t canvas_off_why(const std::string& off) {
    return off == canvas_why_text(KILN_MAP_CANVAS_WHY_FAULTED) ? KILN_MAP_CANVAS_WHY_FAULTED : KILN_MAP_CANVAS_WHY_UNAVAILABLE;
}

void canvas_set_off(const std::string& why) {
    std::lock_guard lk(canvas_mu());
    canvases().why = why;
    g_canvas_plan.store(-1, std::memory_order_release);
}

bool canvas_call(uintptr_t fn, uintptr_t a, uintptr_t b = 0, uintptr_t c = 0) {
    return env().call_map_canvas && env().call_map_canvas(fn, a, b, c);
}

// What this UI frame shows, read once at the mid for every canvas.
struct CanvasFrame {
    uint64_t session = 0;
    bool playing = false;       // the UI state is the play state
    bool menu = false;          // an ordinary HUD menu covered by ALL_SCREENS
    bool plain_hud = false;     // the HUD screen is InGame
    uint8_t hud = 0;            // the HUD screen (keen::HudScreenType)
    float canvas_w = 0, canvas_h = 0;
    uint16_t shader = 0;
    bool map_ready = false;     // the frame, play data and material bindings are present
    float world_w = 0, world_d = 0, fit_base = 0;
};

uint64_t canvas_session() {
    uint64_t session = 0;
    bool live = false;
    return env().map_world && env().map_world(&session, &live) && live ? session : 0;
}

// MapCanvasDraw interpolates adjacent levels when there are at least two. Its zero-offset
// path still dereferences both rows. Different zooms can reach any row in the table.
bool canvas_lod_ready(uintptr_t draw) {
    if (draw > UINTPTR_MAX - static_cast<uintptr_t>(std::max(g_cs.lod, g_cs.lod_count)) - sizeof(uint32_t)) return false;
    uint32_t count = 0;
    if (!game_read(draw + g_cs.lod_count, &count)) return false;
    if (count < 2) return true;
    int32_t offset = 0;
    const uintptr_t field = draw + g_cs.lod;
    if (!game_read(field, &offset) || !offset) return false;
    constexpr size_t stride = 28;  // kiln-game-value: sigdb @map/canvas.lod (its pattern holds `mov edx, 0x1c`, the row size MapCanvasDraw advances by)
    const uint64_t bytes = uint64_t{count} * stride;
    // The relative array must fit its blob's signed displacement range and avoid its own header.
    const int64_t end = int64_t{offset} + static_cast<int64_t>(bytes);
    if (end > INT32_MAX || (offset < 8 && end > 0)) return false;
    const uintptr_t rows = field + offset;
    if (!rows || (offset < 0 ? rows > field : rows < field) || bytes > UINTPTR_MAX - rows) return false;
    // One guarded copy per HUD pass for ordinary tables. Never scan a large range on the render thread.
    uint8_t scratch[512];
    if (bytes <= sizeof scratch) return env().read(scratch, rows, static_cast<size_t>(bytes));
    return env().map_readable_span && env().map_readable_span(rows, static_cast<size_t>(bytes));
}

CanvasFrame canvas_frame_now() {
    CanvasFrame f;
    f.session = canvas_session();
    if (!f.session) return f;
    const uintptr_t sys10 = map_frame_sys10();
    uintptr_t data = 0, state = 0, play = 0;
    uint8_t ui = 0, hud = 0;
    if (sys10 && game_read(sys10 + static_cast<uintptr_t>(g_cs.sys_data), &data) && data && game_read(data, &state) &&
        state && game_read(state + static_cast<uintptr_t>(g_cs.state_ui), &ui) && ui == KILN_UI_STATE_PLAY &&
        game_read(state + static_cast<uintptr_t>(g_cs.state_play), &play) && play &&
        game_read(play + static_cast<uintptr_t>(g_cs.play_hud), &hud)) {
        f.playing = true;
        f.hud = hud;
        uint32_t flags = 0;
        if (!game_read(play + static_cast<uintptr_t>(g_cs.hud_flags), &flags) || (flags & g_cs.hide_hud)) return f;
        // keen::HudScreenType "InGame" (kiln.types, which may load after the first frames: asked until it is known)
        static std::atomic<int64_t> s_ingame{-1};
        int64_t ingame = s_ingame.load(std::memory_order_relaxed);
        if (ingame < 0 && env().hud_value) s_ingame.store(ingame = env().hud_value("InGame"), std::memory_order_relaxed);
        f.plain_hud = ingame >= 0 && hud == ingame;
        // Only measured HUD menus. In particular never opt into hidden, photo or unknown full-screen states.
        f.menu = hud >= KILN_UI_HUD_SYSTEM_MENU && hud <= KILN_UI_HUD_SKILL_TREE;
    }
    if (!f.plain_hud && !f.menu) return f;
    if (sys10) {
        const uintptr_t sys = sys10 - static_cast<uintptr_t>(g_cs.frame_arg);
        float w = 0, h = 0;
        if (game_read(sys + static_cast<uintptr_t>(g_cs.canvas_w), &w) &&
            game_read(sys + static_cast<uintptr_t>(g_cs.canvas_h), &h) && w >= 100 && w <= 100000 && h >= 100 &&
            h <= 100000)
            f.canvas_w = w, f.canvas_h = h;
    }
    // MapCanvasDraw's own path (map-canvas.json): [UiFrameCtx] + frame_draw and + frame_play followed without a test,
    // the latter's target tested, its + play_data the play data (followed later without a test), whose material block
    // is followed without a test. The world's size as the map menu reads it.
    uintptr_t g = 0, draw_ctx = 0, pp = 0, q = 0, upd = 0, mat = 0;
    uintptr_t terrain = 0, fog = 0;
    uint16_t fog_shader = 0;
    float ws[2] = {}, base = 0;
    f.map_ready = game_read(g_cs.frame_ctx, &g) && g && game_read(g + static_cast<uintptr_t>(g_cs.frame_draw), &draw_ctx) &&
                  draw_ctx && canvas_lod_ready(draw_ctx) &&
                  game_read(g + static_cast<uintptr_t>(g_cs.frame_play), &pp) && pp && game_read(pp, &q) && q &&
                  game_read(q + static_cast<uintptr_t>(g_cs.play_data), &upd) && upd == play &&
                  game_read(upd + static_cast<uintptr_t>(g_cs.material), &mat) && mat &&
                  game_read(mat, &f.shader) && f.shader && game_read(mat + g_cs.fog - sizeof(uintptr_t), &fog_shader) &&
                  fog_shader && game_read(mat + g_cs.terrain, &terrain) && terrain && game_read(mat + g_cs.fog, &fog) && fog &&
                  env().read(ws, upd + static_cast<uintptr_t>(g_cs.world_size), sizeof ws) &&
                  game_read(g_cs.fit_base, &base) && std::isfinite(ws[0]) && std::isfinite(ws[1]) && ws[0] >= 100 &&
                  ws[1] >= 100 && ws[0] <= 1e6f && ws[1] <= 1e6f && std::isfinite(base) && base > 0 && base < 1e7f;
    if (f.map_ready) f.world_w = ws[0], f.world_d = ws[1], f.fit_base = base;
    return f;
}

struct CanvasDraw {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    uint32_t flags = 0;
    KilnMapWorldBounds world{};
    float clip[4] = {};
    float rotation = 0;
    // the result
    uint32_t state = KILN_MAP_CANVAS_WAITING, why = KILN_MAP_CANVAS_WHY_NONE;
    bool ready = false;  // nothing but the frame's draw limit is between it and a draw (why DRAW_LIMIT: that is)
    bool cut = false;    // ... or the frame's list ran out under it: part of it is drawn
    mapcanvas::Projection p{};
};

enum class CanvasDrew { drawn, not_draw_pass, not_ready, faulted };

// The top entry of the UI context's window stack: its window and the count beside it. UiScopeOpen's node push
// (0x11f3b90) increments that count, and the game's window getter dereferences the window, both without testing the
// stack's depth: on an empty stack the increment lands 16 bytes below it (the inline stack's change function).
bool window_top(uintptr_t ctx, uintptr_t* window) {
    uintptr_t windows = 0, entry[2] = {};
    uint64_t n = 0;
    constexpr size_t stride = 24;  // kiln-game-value: sigdb @map/canvas.window (its pattern holds the getter's `lea rcx, [rax+rax*2]` and the 8-byte scale: 3 pointers a window)
    if (!game_read(ctx + g_cs.window_count, &n) || !n || n >= (1 << 20) || !game_read(ctx + g_cs.windows, &windows) ||
        !windows || n > (UINTPTR_MAX - windows) / stride ||
        !env().read(entry, windows + (n - 1) * stride, sizeof entry))
        return false;
    *window = entry[0];
    return true;
}

// A draw pass: the UI context records draws (kind 4) into its draw list.
bool canvas_draw_pass(uintptr_t ctx, uintptr_t* list) {
    uint32_t kind = 0;
    return ctx && game_read(ctx + static_cast<uintptr_t>(g_cs.ctx_kind), &kind) &&
           kind == static_cast<uint32_t>(g_cs.kind_draw) &&
           game_read(ctx + static_cast<uintptr_t>(g_cs.draw_list), list) && *list;
}

// Require the live culling node and a nonempty window rectangle before asking MapCanvasDraw to use them.
bool canvas_window(uintptr_t ctx, uintptr_t* rect_at = nullptr, float* out = nullptr) {
    uintptr_t window = 0, node = 0;
    float rect[4] = {};
    const bool ok = window_top(ctx, &window) && window &&
           game_read(window + g_cs.window_node, &node) && node && env().read(rect, node + g_cs.node_rect, sizeof rect) &&
           std::isfinite(rect[0]) && std::isfinite(rect[1]) && std::isfinite(rect[2]) && std::isfinite(rect[3]) &&
           rect[2] > 0 && rect[3] > 0;
    if (ok && rect_at) *rect_at = node + static_cast<uintptr_t>(g_cs.node_rect);
    if (ok && out) std::memcpy(out, rect, sizeof rect);
    return ok;
}

// The game's slices: {data, count, capacity, change function} (map-canvas.json; r4-append-sites.log). An append
// stores at data + count * size without a test while count < capacity. Past capacity it calls the change function;
// a clip or index slice without one is the game's fatal error ("Cannot increase slice capacity", whose 0x8a75f0
// never returns). The scissor rectangles' slice has a change function too, but the renderer's list is fixed and it
// refuses to grow it: a push into a full one falls back to the default scissor, which draws uncut.
struct GameSlice {
    uintptr_t data = 0;
    uint64_t count = 0, capacity = 0;
    uintptr_t change = 0;
};
// kiln-game-value: kept: the game's slice header is data, count, capacity and a change function, four 8-byte words (map-canvas.json);
// map_canvas_pan_sigdb_test.py checks each append's count, capacity and change reads against the exe, reviewed in the 33.3 check fix
static_assert(sizeof(GameSlice) == 32);

// Coherent: storage present, count within capacity, and no element address past the top of the address space.
bool slice_at(uintptr_t header, size_t size, GameSlice* s) {
    return env().read(s, header, sizeof *s) && s->data && s->count <= s->capacity &&
           s->capacity <= (UINTPTR_MAX - s->data) / size;
}

// Element `index` of a coherent slice as it is now (0: none).
uintptr_t slice_element(uintptr_t header, size_t size, uint64_t index) {
    GameSlice s;
    return slice_at(header, size, &s) && index < s.count ? s.data + index * size : 0;
}

// The next `appends` appends (count elements now) store into readable storage, or the slice can grow once it is full
// (not the scissor rectangles: the caller checks their room).
bool slice_appendable(uintptr_t header, size_t size, uint64_t count, uint64_t appends) {
    GameSlice s;
    uint8_t slots[96];
    if (!appends || size > sizeof slots / appends || !slice_at(header, size, &s) || s.count != count) return false;
    const uint64_t fit = std::min(appends, s.capacity - s.count);
    if (fit < appends && !s.change) return false;  // the change function moves it first
    return !fit || env().read(slots, s.data + s.count * size, static_cast<size_t>(fit * size));
}

// The draw list's scissor rectangles: how many this frame has, of how many.
bool rect_list(uintptr_t list, GameSlice* s) {
    return slice_at(list + g_cs.scissor_count - sizeof(uintptr_t), 4 * sizeof(float), s);
}

// ClipPush(intersect) reads the previous rectangle and appends to the context's clips and, in a draw pass, the draw
// list's scissor rectangles and indices. ClipPop removes both stacks and reads the previous scissor index; the common
// update then reads the clip on top. All from the slices' current storage without a test. Never pop an outer clip
// after a partial push or a change of draw list.
struct CanvasClip {
    // Every append between Kiln's ClipPush and its ClipPop. MapCanvasDraw's first call (0xd20ab0) draws up to four
    // parts through 0xd21440, each ClipPush(intersect) ... ClipPop on this context: one clip and one index above
    // Kiln's at a time, and a scissor rectangle each, which ClipPop leaves (map_canvas_pan_sigdb_test.py).
    static constexpr uint64_t kClipAppends = 2, kRectAppends = mapcanvas::kRectsPerDraw;
    uintptr_t ctx, list;
    uint64_t clips = 0, scissors = 0, rectangles = 0;
    uint16_t parent_index = 0;

    bool depths(uint64_t* a, uint64_t* b) const {
        uintptr_t current = 0;
        return game_read(ctx + g_cs.draw_list, &current) && current == list &&
               game_read(ctx + g_cs.clip_depth, a) && game_read(list + g_cs.scissor_depth, b);
    }

    uintptr_t clips_slice() const { return ctx + g_cs.clip_depth - sizeof(uintptr_t); }
    uintptr_t indices_slice() const { return list + g_cs.scissor_depth - sizeof(uintptr_t); }
    uintptr_t rects_slice() const { return list + g_cs.scissor_count - sizeof(uintptr_t); }

    // ClipPush may grow the index array. ClipPop unconditionally loads the previous
    // index from the current allocation, even when the depth still looks correct.
    bool read_parent(uint16_t* index) const {
        return scissors && game_read(slice_element(indices_slice(), sizeof *index, scissors - 1), index);
    }

    // The clip the common update reads once ClipPop has removed ours (current storage).
    bool prior_clip() const {
        float clip[4];
        const uintptr_t at = clips ? slice_element(clips_slice(), sizeof clip, clips - 1) : 0;
        return at && env().read(clip, at, sizeof clip);
    }

    // ClipPush and the common clip update after ClipPop both follow the top
    // transform. An empty stack selects the identity without reading a table.
    bool transform_ready() const {
        uint64_t depth = 0, capacity = 0, count = 0;
        if (!game_read(ctx + g_cs.transform_depth, &depth)) return false;
        if (!depth) return true;
        uintptr_t indices = 0, table = 0;
        uint16_t index = 0;
        float transform[3];
        constexpr size_t stride = 16;  // kiln-game-value: sigdb @map/canvas.transform (its pattern holds `add rcx, rcx` and the 8-byte scale: a 16-byte transform)
        return game_read(ctx + g_cs.transform_depth + sizeof depth, &capacity) && depth <= capacity &&
               game_read(ctx + g_cs.transform_depth - sizeof indices, &indices) && indices &&
               depth <= (UINTPTR_MAX - indices) / sizeof index &&
               game_read(indices + (depth - 1) * sizeof index, &index) &&
               game_read(ctx + g_cs.transforms, &table) && table &&
               game_read(ctx + g_cs.transforms + sizeof table, &count) && index < count &&
               game_read(ctx + g_cs.transforms + sizeof table + sizeof count, &capacity) && count <= capacity &&
               count <= (UINTPTR_MAX - table) / stride &&
               env().read(transform, table + index * stride, sizeof transform) &&
               std::isfinite(transform[0]) && std::isfinite(transform[1]) && std::isfinite(transform[2]);
    }

    bool ready() {
        if (!depths(&clips, &scissors) || !clips || !scissors || clips >= (1 << 20) || scissors >= (1 << 20))
            return false;
        float parent[4];
        uintptr_t renderer = 0, allocator = 0;
        GameSlice rects;
        const uintptr_t parent_at = slice_element(clips_slice(), sizeof parent, clips - 1);
        return game_read(list, &renderer) && renderer && game_read(list + sizeof(uintptr_t), &allocator) && allocator &&
               game_read(list + g_cs.scissor_count, &rectangles) && rectangles < UINT16_MAX &&
               parent_at && env().read(parent, parent_at, sizeof parent) &&
               std::isfinite(parent[0]) && std::isfinite(parent[1]) &&
               std::isfinite(parent[2]) && parent[2] > 0 && std::isfinite(parent[3]) && parent[3] > 0 &&
               read_parent(&parent_index) && parent_index < rectangles && transform_ready() &&
               rect_list(list, &rects) && rects.capacity - rects.count >= kRectAppends &&
               slice_appendable(clips_slice(), sizeof parent, clips, kClipAppends) &&
               slice_appendable(rects_slice(), sizeof parent, rectangles, kRectAppends) &&
               slice_appendable(indices_slice(), sizeof parent_index, scissors, kClipAppends);
    }

    // The game can push a fallback index when allocating the scissor rectangle failed. Check
    // the actual appended entry, and skip the terrain pass if the intersection has no area.
    bool has_area() const {
        GameSlice rects;
        uint16_t index = 0;
        float clip[4];
        const uintptr_t clip_at = slice_element(clips_slice(), sizeof clip, clips);
        return slice_at(rects_slice(), sizeof clip, &rects) && rects.count == rectangles + 1 &&
               game_read(slice_element(indices_slice(), sizeof index, scissors), &index) && index == rectangles &&
               clip_at && env().read(clip, clip_at, sizeof clip) &&
               std::isfinite(clip[0]) && std::isfinite(clip[1]) &&
               std::isfinite(clip[2]) && clip[2] > 0 && std::isfinite(clip[3]) && clip[3] > 0;
    }

    bool at(uint64_t extra) const {
        uint64_t a = 0, b = 0;
        uint16_t parent = 0;
        return depths(&a, &b) && a == clips + extra && b == scissors + extra &&
               read_parent(&parent) && parent == parent_index;
    }
};

// The game's epilogue resets to its defaults, even if the HUD had a different binding.
// Preserve only these fields. ClipPop restores the scissor and breaks batching. Rewinding
// the command order or the geometry and material tables would invalidate submitted draws.
struct CanvasBindings {
    uintptr_t ctx, list;
    CanvasCommand saved{};
    uint64_t depth = 0;

    bool active(uint64_t* n) const {
        uintptr_t global = 0, current = 0, draws = 0;
        return game_read(g_cs.ui_global, &global) && global &&
               game_read(global + g_cs.owner_ctx, &current) && current == ctx &&
               game_read(ctx + g_cs.draw_list, &draws) && draws == list &&
               game_read(ctx + g_cs.layer_depth, n);
    }

    // MapCanvasDraw pushes one sub-layer above the caller's at a time and pops it before the next (its first call, then
    // the terrain's and the fog's): the game's 16-bit append to {entries, depth, capacity, change function}, whose
    // full slice without a change function is the same fatal error (map_canvas_pan_sigdb_test.py).
    bool save() {
        uint16_t layer = 0;
        return active(&depth) && depth < (1 << 20) &&
               slice_appendable(ctx + g_cs.layer_depth - sizeof(uintptr_t), sizeof layer, depth, 1) &&
               game_read(list + g_cs.active_command, &saved) &&
               game_read(ctx + g_cs.layer, &layer) && layer == saved.layer;
    }

    bool restore() const {
        uint64_t n = 0;
        if (!active(&n)) return false;
        // A fault between the map's push and pop can strand one sub-layer. Only pop
        // our own entry on the same list, with the caller's exact layer on top.
        bool balanced = n == depth;
        if (n == depth + 1) {
            uintptr_t entries = 0;
            uint16_t previous = 0;
            balanced = game_read(ctx + g_cs.layer_depth - sizeof(uintptr_t), &entries) && entries &&
                       depth < (UINTPTR_MAX - entries) / sizeof previous &&
                       game_read(entries + depth * sizeof previous, &previous) && previous == saved.layer &&
                       canvas_call(g_cs.layer_pop, 0);
            if (!active(&n)) return false;
        }
        CanvasCommand now{};
        uint16_t layer = 0;
        const uintptr_t command = list + g_cs.active_command;
        if (!game_read(command, &now)) return false;
        bool ok = balanced && n == depth && game_read(ctx + g_cs.layer, &layer) &&
                  layer == saved.layer && now.layer == saved.layer;
        const auto put = [&](size_t offset, const auto& before, const auto& after) {
            if (before != after && !env().write(command + offset, &before, sizeof before)) ok = false;
        };
        put(offsetof(CanvasCommand, texture), saved.texture, now.texture);
        put(offsetof(CanvasCommand, shader), saved.shader, now.shader);
        put(offsetof(CanvasCommand, flags), saved.flags, now.flags);
        put(offsetof(CanvasCommand, binding), saved.binding, now.binding);
        return ok;
    }
};

// One canvas in the game's UI pass (the UI thread, inside the play state's root frame).
// `limited`: the frame's list had no room for it, or ran out part way through it.
CanvasDrew canvas_draw_one(CanvasDraw& it, const CanvasFrame& f, const char** fault, bool* limited) {
    alignas(16) uint8_t scope[kCanvasScope] = {};
    // UiScopeOpen uses the hash. Its name receiver returns without keeping the string on this build.
    // Include the session so a retained handle cannot reuse the old world's node-local renderer state.
    char node_name[64];
    std::snprintf(node_name, sizeof node_name, "kilnMapCanvas%llu.%llu", static_cast<unsigned long long>(it.handle),
                  static_cast<unsigned long long>(f.session));
    const size_t length = std::strlen(node_name);
    struct NameInfo {
        const char* ptr;
        uint64_t len;
        uint64_t hash;
    } name{node_name, length, mapcanvas::fnv1a64(node_name, length)};
    const auto at = [](const void* p) { return reinterpret_cast<uintptr_t>(p); };
    // UiScopeOpen opens on the context [ui/UiGlobal] + ui/owner.ctx: never on an empty or unreadable window stack.
    uintptr_t global = 0, scope_ctx = 0, top = 0, list = 0;
    if (!game_read(g_cs.ui_global, &global) || !global || !game_read(global + g_cs.owner_ctx, &scope_ctx) || !scope_ctx)
        return CanvasDrew::not_ready;
    if (!window_top(scope_ctx, &top))
        return canvas_draw_pass(scope_ctx, &list) ? CanvasDrew::not_ready : CanvasDrew::not_draw_pass;
    if (!canvas_call(g_cs.scope_open, at(scope), at(&name))) {
        *fault = "UiScopeOpen faulted";
        return CanvasDrew::faulted;
    }
    uintptr_t ctx = 0, node = 0;
    std::memcpy(&ctx, scope, sizeof ctx);
    std::memcpy(&node, scope + g_cs.scope_node, sizeof node);
    const bool drawing = ctx && node && canvas_draw_pass(ctx, &list);
    CanvasDrew out = CanvasDrew::not_draw_pass;
    float saved[4] = {};
    const uintptr_t rect_at = node + static_cast<uintptr_t>(g_cs.node_rect);
    CanvasClip stack{ctx, list};
    CanvasBindings bindings{ctx, list};
    if (drawing) out = CanvasDrew::not_ready;
    // The canvas was picked to fit whole. A full list now means a map draw took more than measured: the draw limit too.
    GameSlice rects;
    const auto full = [&] {
        return rect_list(list, &rects) && rects.capacity - rects.count < CanvasClip::kRectAppends;
    };
    const bool readable = drawing && canvas_window(ctx) && env().read(saved, rect_at, sizeof saved);
    const bool ready = readable && stack.ready();
    if (readable && !ready) *limited = full();
    if (ready) {
        const uint64_t first = stack.rectangles;  // the list's count before this canvas
        out = CanvasDrew::faulted;
        bool submitted = false;
        alignas(16) uint8_t view[kCanvasView] = {};
        const float size[2] = {f.world_w, f.world_d};
        const float fit = mapcanvas::fit_of(f.fit_base, f.world_w, f.world_d);
        std::memcpy(view + g_cs.zoom, &it.p.units_per_metre, sizeof(float));
        std::memcpy(view + g_cs.size, size, sizeof size);
        std::memcpy(view + g_cs.fit, &fit, sizeof fit);
        // The pieces the map is cut to: the rectangle, or (KILN_MAP_CANVAS_ROUND, 0.2.0-dev.33.17) the disjoint pieces
        // of the inscribed ellipse's stepped outline, one guarded push / draw / pop each (the UI scissor cuts rectangles
        // only). The node's rectangle, and so the projection, is the same for every piece.
        float pieces[mapcanvas::kRoundPieces][4];
        int count = 1;
        std::memcpy(pieces[0], it.clip, sizeof pieces[0]);
        if (it.flags & KILN_MAP_CANVAS_ROUND) count = mapcanvas::round_pieces(it.clip, pieces);
        // A turned canvas (desc.rotation): the game culls the map's tiles against the window's rectangle, unturned, so it
        // is widened to what the turned canvas shows, and put back after.
        const bool turned = mapcanvas::bearing_of(it.rotation) != 0;
        const mapcanvas::Turn turn = mapcanvas::turn_of(it.rotation, it.clip);
        uintptr_t window_at = 0;
        float window[4] = {}, wide[4] = {};
        if (turned && canvas_window(ctx, &window_at, window) && window_at != rect_at) {
            mapcanvas::turned_window(turn, it.clip, window, wide);
            if (!env().write || !env().write(window_at, wide, sizeof wide)) *fault = "widening the map's window failed";
        } else if (turned) {
            window_at = 0;
        }
        if (!env().write || !env().write(rect_at, it.p.map, sizeof it.p.map)) {
            *fault = "writing the canvas node's rectangle failed";
        } else {
            for (int piece = 0; piece < count && !*fault; ++piece) {
                // the first piece's stacks were checked above; each later one again (the scissor rectangles grow)
                if (piece && !stack.ready()) {
                    *limited = full();
                    // More than counted taken by its own draws is not "does not fit": the reason and kiln.log say so.
                    const uint64_t counted = piece * mapcanvas::kRectsPerDraw;
                    it.cut = *limited && rects.count - first > counted;
                    if (it.cut && !g_cut_logged.exchange(true))
                        logf(KILN_LOG_WARN,
                             "kiln.map: a map canvas stopped part way: its first %d pieces took %llu clip rectangles "
                             "where Kiln counts %llu, and the frame's list ran out. Said once",
                             piece, static_cast<unsigned long long>(rects.count - first),
                             static_cast<unsigned long long>(counted));
                    submitted = false;
                    break;
                }
                if (!canvas_call(g_cs.clip_push, ctx, at(pieces[piece]), 1)) {
                    *fault = "ClipPush faulted";
                } else if (!stack.at(1)) {
                    *fault = "the UI clip and scissor stacks did not both grow by one";
                } else if (stack.has_area() && bindings.save() && canvas_session() == f.session) {
                    t_expected_list = list;
                    t_scissor = static_cast<uint16_t>(stack.rectangles);
                    t_shader = f.shader;
                    t_submitted = false;
                    map_set_canvas_call(true);
                    t_turn = turn;
                    t_turning = turned;
                    const bool drew = canvas_call(g_cs.draw, at(scope), at(view));
                    t_turning = false;
                    map_set_canvas_call(false);
                    submitted = submitted || t_submitted;
                    t_expected_list = 0;
                    if (!bindings.restore()) *fault = "restoring the HUD's map draw state failed";
                    else if (!drew) *fault = "MapCanvasDraw faulted";
                }
                if (stack.at(1) && stack.transform_ready() && stack.prior_clip()) {
                    if (!canvas_call(g_cs.clip_pop, ctx)) {
                        if (!*fault) *fault = "ClipPop faulted";
                    } else if (!stack.at(0)) {
                        if (!*fault) *fault = "the UI clip stack did not come back";
                    }
                } else if (!*fault) {
                    *fault = "the UI clip stack moved under the map draw";
                }
            }
        }
        if (window_at && (!env().write || !env().write(window_at, window, sizeof window)) && !*fault)
            *fault = "restoring the map's window rectangle failed";
        if (!env().write || !env().write(rect_at, saved, sizeof saved)) {
            if (!*fault) *fault = "restoring the canvas node's rectangle failed";
        }
        if (!*fault) out = submitted ? CanvasDrew::drawn : CanvasDrew::not_ready;
    }
    if (!canvas_call(g_cs.frame_end, at(scope)) && !*fault) {
        *fault = "UiFrameEnd faulted";
        out = CanvasDrew::faulted;
    }
    return out;
}

// The rectangles all of a canvas's map draws may add.
uint64_t canvas_cost(const CanvasDraw& d) {
    const int n = d.flags & KILN_MAP_CANVAS_ROUND ? mapcanvas::round_count(d.clip) : 1;
    return static_cast<uint64_t>(n) * mapcanvas::kRectsPerDraw;
}

// The frame's draw limit: of the canvases ready to draw, pick those that fit whole beside the game's own UI. A pass
// that records no draws, or a list Kiln cannot read, picks nothing out: canvas_draw_one answers for those.
void limit_canvases(std::vector<CanvasDraw>& items, const CanvasFrame& f) {
    uint64_t asked = 0;
    for (const CanvasDraw& d : items)
        if (d.ready) asked += canvas_cost(d);
    uintptr_t global = 0, ctx = 0, list = 0;
    GameSlice rects;
    if (!asked || !game_read(g_cs.ui_global, &global) || !global || !game_read(global + g_cs.owner_ctx, &ctx) ||
        !canvas_draw_pass(ctx, &list) || !rect_list(list, &rects))
        return;
    const uint64_t used = g_use.take(rects.count, f.session, f.hud);
    const uint64_t taken = used + mapcanvas::kGameReserve;
    const uint64_t room = rects.capacity > taken ? rects.capacity - taken : 0;
    if (asked <= room) return;  // the usual few maps: nothing to share out
    std::vector<mapcanvas::Claim> claims;
    std::vector<CanvasDraw*> asking;
    for (CanvasDraw& d : items)
        if (d.ready) claims.push_back({d.owner, canvas_cost(d)}), asking.push_back(&d);
    mapcanvas::share_room(claims, room);
    size_t out = 0;
    for (size_t i = 0; i < claims.size(); ++i) {
        if (!claims[i].fits) asking[i]->why = KILN_MAP_CANVAS_WHY_DRAW_LIMIT, ++out;
    }
    if (!g_limit_logged.exchange(true))
        logf(KILN_LOG_WARN,
             "kiln.map: the frame's draw limit is reached: %zu of %zu map canvases are not drawn (the game holds %llu "
             "clip rectangles a frame, its own UI had %llu and Kiln leaves it %llu more; a rectangle canvas takes %llu, "
             "a round one up to %llu). Said once",
             out, claims.size(), static_cast<unsigned long long>(rects.capacity),
             static_cast<unsigned long long>(used), static_cast<unsigned long long>(mapcanvas::kGameReserve),
             static_cast<unsigned long long>(mapcanvas::kRectsPerDraw),
             static_cast<unsigned long long>(mapcanvas::kRectsPerDraw * mapcanvas::kRoundPieces));
}

void on_canvas_close_impl() {
    std::vector<CanvasDraw> items;
    {
        std::lock_guard lk(canvas_mu());
        if (canvases().list.empty()) {
            canvases().drawn_session = 0;
            return;
        }
        items.reserve(canvases().list.size());
        for (const MapCanvas& c : canvases().list) {
            CanvasDraw d;
            d.handle = c.handle, d.owner = c.owner, d.flags = c.flags, d.world = c.world, d.rotation = c.rotation;
            std::memcpy(d.clip, c.clip, sizeof d.clip);
            items.push_back(d);
        }
    }
    const CanvasFrame f = canvas_frame_now();
    uint64_t frame = 0;
    KilnUiScreen screen{};
    if (env().screen && env().screen(&screen)) frame = screen.frame + 1;  // kiln.ui's last completed frame is the one before
    const char* fault = nullptr;
    bool any = false;
    for (CanvasDraw& d : items) {
        d.state = KILN_MAP_CANVAS_WAITING;
        if (!f.playing) d.why = KILN_MAP_CANVAS_WHY_NOT_PLAYING;
        else if (d.flags & KILN_MAP_CANVAS_HIDDEN) d.state = KILN_MAP_CANVAS_SKIPPED, d.why = KILN_MAP_CANVAS_WHY_HIDDEN;
        else if (!f.plain_hud && !(f.menu && (d.flags & KILN_MAP_CANVAS_ALL_SCREENS)))
            d.why = KILN_MAP_CANVAS_WHY_SCREEN;
        else if (!mapcanvas::on_screen(d.clip, f.canvas_w, f.canvas_h))
            d.state = KILN_MAP_CANVAS_SKIPPED, d.why = KILN_MAP_CANVAS_WHY_OFF_SCREEN;
        else if (!f.map_ready || !mapcanvas::project(d.world, d.clip, f.world_w, f.world_d, &d.p))
            d.why = KILN_MAP_CANVAS_WHY_MAP_NOT_READY;
        else if (mapcanvas::bearing_of(d.rotation) != 0 && !g_can_turn.load())
            d.state = KILN_MAP_CANVAS_SKIPPED, d.why = KILN_MAP_CANVAS_WHY_NO_ROTATION;
        else if (mapcanvas::bearing_of(d.rotation) != 0 && !g_turn_hooked.load(std::memory_order_acquire))
            d.why = KILN_MAP_CANVAS_WHY_NO_FRAME;  // the first turned canvas: its mids go in at this frame's end
        else {
            d.ready = true;
            if (mapcanvas::bearing_of(d.rotation) != 0)
                d.p.visible = mapcanvas::turned_world(mapcanvas::turn_of(d.rotation, d.clip), d.p.visible);
        }
    }
    limit_canvases(items, f);
    bool left_out = false;
    for (CanvasDraw& d : items) {
        if (!d.ready) continue;
        // a world that ended or a fault is the reason then, not the limit
        if (canvas_session() != f.session) d.why = KILN_MAP_CANVAS_WHY_NO_FRAME;
        else if (fault) d.state = KILN_MAP_CANVAS_OFF, d.why = KILN_MAP_CANVAS_WHY_FAULTED;
        else if (d.why != KILN_MAP_CANVAS_WHY_DRAW_LIMIT) {
            bool limited = false;  // the list ran out before or part way through it: the draw limit as well
            const CanvasDrew r = canvas_draw_one(d, f, &fault, &limited);
            if (r == CanvasDrew::drawn) d.state = KILN_MAP_CANVAS_DRAWN, d.why = KILN_MAP_CANVAS_WHY_NONE, any = true;
            else if (r == CanvasDrew::not_ready)
                d.why = limited ? KILN_MAP_CANVAS_WHY_DRAW_LIMIT : KILN_MAP_CANVAS_WHY_MAP_NOT_READY;
            else if (r == CanvasDrew::not_draw_pass) d.why = KILN_MAP_CANVAS_WHY_NOT_DRAW_PASS;
            else d.state = KILN_MAP_CANVAS_OFF, d.why = KILN_MAP_CANVAS_WHY_FAULTED;
        }
        left_out = left_out || d.why == KILN_MAP_CANVAS_WHY_DRAW_LIMIT;
    }
    {
        std::lock_guard lk(canvas_mu());
        CanvasState& s = canvases();
        s.drawn_session = 0;
        if (fault) {
            s.why = canvas_why_text(KILN_MAP_CANVAS_WHY_FAULTED);
            g_canvas_plan.store(-1, std::memory_order_release);
        }
        // Both lists stay in creation order. Merge once, skipping handles destroyed during this frame.
        auto next = s.list.begin();
        for (const CanvasDraw& d : items) {
            while (next != s.list.end() && next->handle < d.handle) ++next;
            if (next == s.list.end()) break;
            if (next->handle != d.handle) continue;
            MapCanvas& c = *next++;
            if (d.why == KILN_MAP_CANVAS_WHY_NOT_DRAW_PASS) {
                if (t_hud_drew && c.state == KILN_MAP_CANVAS_DRAWN && c.session == f.session) {
                    s.drawn_session = f.session;
                    continue;
                }
                // the draw pass's answer stands
                if (t_hud_limited && c.why == KILN_MAP_CANVAS_WHY_DRAW_LIMIT) continue;
            }
            c.state = d.state, c.why = d.why, c.cut = d.cut;
            if (d.state == KILN_MAP_CANVAS_DRAWN) {
                s.drawn_session = f.session;
                c.canvas_w = f.canvas_w, c.canvas_h = f.canvas_h;
                c.frame = frame, c.session = f.session, ++c.draws, ++s.draws;
                c.visible = d.p.visible, c.upm = d.p.units_per_metre, c.world_w = f.world_w, c.world_d = f.world_d;
            }
        }
    }
    t_hud_drew = t_hud_drew || any;
    t_hud_limited = t_hud_limited || left_out;
    if (fault) {
        logf(KILN_LOG_ERROR, "kiln.map: drawing a map canvas failed (%s): map canvases are off until the game restarts",
             fault);
        if (env().row_off) env().row_off(kCanvasRow, "a game call faulted while drawing a map canvas (kiln.log)");
    }
}
void KILN_CALL on_canvas_close(KilnRegisters*, void*) {
    if (g_canvas_plan.load(std::memory_order_acquire) != 1 || !map_frame_sys10() || map_in_canvas_call()) return;
    t_hud_seen = true;
    on_canvas_close_impl();
}

bool canvas_usable() { return env().client_side && env().client_side(); }

// The feature's answer before any canvas exists: off (with why), or canvas_usable (the mid may still wait for its tick).
bool canvas_feature_off(std::string* why) {
    if (!canvas_usable()) {
        *why = "map canvases draw on a client's HUD: this is a server";
        return true;
    }
    if (!map_native_ensure()) {
        *why = map_refused() ? "kiln.map's map view is off on this build (kiln.log says why)"
                             : "the map view or its UI tick is unavailable";
        return true;
    }
    uint64_t session = 0;
    bool live = false;
    if (!env().map_world || !env().map_world(&session, &live)) {
        *why = "the client world session is unavailable";
        return true;
    }
    if (g_canvas_plan.load(std::memory_order_acquire) < 0) {
        std::lock_guard lk(canvas_mu());
        *why = canvases().why;
        return true;
    }
    return false;
}

void canvas_fill(MapCanvas& c, const KilnMapCanvasDesc& d, std::string&& name) {
    c.name = std::move(name);
    c.flags = d.flags;
    c.world = d.world;
    c.clip[0] = d.clip_x, c.clip[1] = d.clip_y, c.clip[2] = d.clip_width, c.clip[3] = d.clip_height;
    c.rotation = d.rotation;
    if (mapcanvas::bearing_of(d.rotation) != 0) g_turn_wanted.store(true, std::memory_order_release);
}

}  // namespace

void map_canvas_frame_end(bool aborted) {
    const bool skipped = aborted || !t_hud_seen;
    t_hud_seen = t_hud_drew = t_hud_limited = false;
    if (!skipped || !g_canvas_hooked.load() || g_canvas_plan.load() != 1) return;
    std::lock_guard lk(canvas_mu());
    CanvasState& s = canvases();
    s.drawn_session = 0;
    for (MapCanvas& c : s.list) {
        c.state = KILN_MAP_CANVAS_WAITING;
        c.why = KILN_MAP_CANVAS_WHY_SCREEN;
        c.cut = false;
    }
}

bool map_in_canvas_call() { return t_canvas_call; }
void map_set_canvas_call(bool on) { t_canvas_call = on; }

// Turned canvases (since 1.0): map.canvas_rotation resolved and qualified for this build. Without it canvases still draw,
// north up; one that asks to be turned is not drawn.
static bool turn_plan(CanvasSites* s, std::string* why) {
    std::string q;
    if (!env().row_available || !env().row_available(kTurnRow)) {
        *why = "map.canvas_rotation did not resolve on this build";
    } else if (!env().qualified || !env().qualified(kTurnRow, &q)) {
        *why = q.empty() ? "map.canvas_rotation is not qualified for this build" : q;
    } else if (!env().symbol("ui/MapQuadTurn", &s->quad_turn) || !s->quad_turn ||
               !env().symbol("ui/MapCanvasEdgeGate", &s->edge_gate) || !s->edge_gate) {
        *why = "the turn's sites did not resolve";
    } else if (!env().constant("map/turn.rect", &s->turn_rect) || !env().constant("map/turn.angle", &s->turn_angle) ||
               s->turn_rect < 0 || s->turn_rect > 0x1000 || s->turn_angle < 0 || s->turn_angle > 0x1000) {
        *why = "the turn's offsets did not resolve or look wrong";
    } else {
        return true;
    }
    return false;
}

// plan_map (inst_mu; nothing patched): map.canvas resolved, qualified for this build, its sites and offsets sane.
void map_canvas_plan() {
    CanvasSites s;
    std::string why, q;
    auto small = [](int64_t v, int64_t hi) { return v >= 0 && v <= hi; };
    struct Sym { const char* name; uintptr_t* out; };
    const Sym syms[] = {{"ui/PlayHudClose", &s.close},     {"ui/UiScopeOpen", &s.scope_open}, {"ui/UiFrameEnd", &s.frame_end},
                        {"ui/MapCanvasDraw", &s.draw},     {"ui/ClipPush", &s.clip_push},     {"ui/ClipPop", &s.clip_pop},
                        {"menu/UiFrameCtx", &s.frame_ctx}, {"map/FitBase", &s.fit_base},
                        {"ui/UiGlobal", &s.ui_global},     {"ui/SubLayerPop", &s.layer_pop},
                        {"ui/MapCanvasGridGate", &s.grid_gate}, {"ui/MapFogLayer", &s.submitted}};
    struct Const { const char* name; int64_t* out; int64_t hi; };
    const Const consts[] = {{"ui/scope.node", &s.scope_node, 0x30},       {"ui/node.rect", &s.node_rect, 0x1000},
                            {"ui/ctx.kind", &s.ctx_kind, 0x1000},         {"ui/ctx.kind_draw", &s.kind_draw, 0xff},
                            {"ui/ctx.draw_list", &s.draw_list, 0x100000}, {"ui/ctx.clip_depth", &s.clip_depth, 0x100000},
                            {"ui/owner.ctx", &s.owner_ctx, 0x1000}, {"map/canvas.layer", &s.layer, 0x100000},
                            {"map/canvas.layer_depth", &s.layer_depth, 0x1000},
                            {"map/canvas.active_command", &s.active_command, 0x100000},
                            {"map/canvas.commands", &s.commands, 0x100000},
                            {"map/canvas.command_count", &s.command_count, 0x100000},
                            {"map/layer.terrain", &s.terrain_layer, 0xff},
                            {"map/canvas.scissor_depth", &s.scissor_depth, 0x100000},
                            {"map/canvas.scissor_count", &s.scissor_count, 0x100000},
                            {"map/canvas.transform_depth", &s.transform_depth, 0x100000},
                            {"map/canvas.transforms", &s.transforms, 0x100000},
                            {"map/canvas.windows", &s.windows, 0x100000}, {"map/canvas.window_count", &s.window_count, 0x100000},
                            {"map/canvas.window_node", &s.window_node, 0x1000},
                            {"map/canvas.terrain", &s.terrain, 0x1000}, {"map/canvas.fog", &s.fog, 0x1000},
                            {"map/view.zoom", &s.zoom, 0x3f8},            {"map/view.size", &s.size, 0x3f8},
                            {"map/view.fit", &s.fit, 0x3fc},              {"map/canvas.frame_play", &s.frame_play, 0x10000},
                            {"map/canvas.frame_draw", &s.frame_draw, 0x10000}, {"map/canvas.play_data", &s.play_data, 0x10000},
                            {"map/canvas.lod", &s.lod, 0x10000}, {"map/canvas.lod_count", &s.lod_count, 0x10000},
                            {"map/canvas.world_size", &s.world_size, 0x1000000}, {"map/canvas.material", &s.material, 0x1000000},
                            {"map/canvas.hud_flags", &s.hud_flags, 0x100000}, {"map/canvas.hide_hud", &s.hide_hud, 0x7fffffff},
                            {"ui/sys.data", &s.sys_data, 0x100000},       {"ui/state.ui_state", &s.state_ui, 0x100000},
                            {"ui/state.play", &s.state_play, 0x100000},   {"ui/play.hud_screen", &s.play_hud, 0x100000},
                            {"ui/sys.frame_arg", &s.frame_arg, 0x10000},  {"ui/sys.canvas_w", &s.canvas_w, 0x10000},
                            {"ui/sys.canvas_h", &s.canvas_h, 0x10000}};
    if (!env().row_available || !env().row_available(kCanvasRow)) {
        why = "map.canvas did not resolve on this build";
    } else if (!env().qualified || !env().qualified(kCanvasRow, &q)) {
        why = q.empty() ? "map.canvas is not qualified for this build" : q;
    } else {
        for (const Sym& x : syms)
            if (why.empty() && (!env().symbol(x.name, x.out) || !*x.out))
                why = std::string("map.canvas: ") + x.name + " did not resolve";
        for (const Const& x : consts)
            if (why.empty() && (!env().constant(x.name, x.out) || !small(*x.out, x.hi)))
                why = std::string("map.canvas: ") + x.name + " did not resolve or looks wrong";
        if (why.empty() && (s.layer_depth < 8 || s.clip_depth < 8 || s.scissor_depth < 8 ||
                            s.transform_depth < 8 || s.fog < 8))
            why = "map.canvas: invalid UI stack offsets";
        if (why.empty() && (!env().call_map_canvas || !env().write))
            why = "map.canvas: this kiln-core cannot call the game's UI from a canvas";
    }
    if (!why.empty()) {
        canvas_set_off(why);
        logf(KILN_LOG_INFO, "kiln.map: map canvases are off (%s)", why.c_str());
        return;
    }
    std::string turn_why;
    const bool can_turn = turn_plan(&s, &turn_why);
    if (!can_turn) logf(KILN_LOG_INFO, "kiln.map: map canvases cannot be turned (%s)", turn_why.c_str());
    g_can_turn.store(can_turn);
    g_cs = s;
    g_canvas_plan.store(1, std::memory_order_release);
}

void map_canvas_hook() {
    if (g_canvas_plan.load(std::memory_order_acquire) != 1 || g_canvas_hooked.load()) return;
    KilnResult rc = env().hook_mid
        ? env().hook_mid(g_cs.submitted, "map.canvas/MapTerrainSubmitted", &on_terrain_submitted)
        : KILN_ERR_UNAVAILABLE;
    if (rc == KILN_OK)
        rc = env().hook_mid(g_cs.grid_gate, "map.canvas/MapCanvasGridGate", &on_canvas_grid);
    if (rc == KILN_OK) rc = env().hook_mid(g_cs.close, "map.canvas/PlayHudClose", &on_canvas_close);
    if (rc != KILN_OK) {
        logf(KILN_LOG_ERROR, "kiln.map: installing the HUD, tile grid or terrain hook failed (%d): map canvases are off", rc);
        if (env().row_off) env().row_off(kCanvasRow, "installing a map canvas hook failed (kiln.log)");
        canvas_set_off("installing a map canvas hook failed (kiln.log)");
        return;
    }
    g_canvas_hooked = true;
    logf(KILN_LOG_INFO, "kiln.map: map canvases draw on the play HUD (map.canvas)");
}

// The turn's mids, at the first UI tick after a canvas asked to be turned. MapTerrainQuad draws the game's own images
// too, so nothing goes into it for mods whose canvases stay north up.
KilnResult map_edge_prepare() {
    std::lock_guard lk(g_edge_mu);
    if (g_edge_hooked) return KILN_OK;
    uintptr_t gate = 0;
    if (!env().hook_mid || !env().symbol || !env().symbol("ui/MapCanvasEdgeGate", &gate) || !gate)
        return KILN_ERR_UNAVAILABLE;
    const KilnResult rc = env().hook_mid(gate, "map.canvas/MapCanvasEdgeGate", &on_frame_art);
    g_edge_hooked = rc == KILN_OK;
    return rc;
}

void map_edge_hide(bool hide) { g_edge_hidden.store(hide, std::memory_order_release); }
bool map_edge_hidden() { return g_edge_hidden.load(std::memory_order_acquire); }

void map_canvas_turn_tick() {
    if (!g_turn_wanted.load(std::memory_order_acquire) || g_turn_hooked.load(std::memory_order_relaxed) || !g_can_turn.load() ||
        !g_canvas_hooked.load() || g_canvas_plan.load(std::memory_order_acquire) != 1)
        return;
    KilnResult rc = env().hook_mid
        ? env().hook_mid(g_cs.quad_turn, "map.canvas/MapQuadTurn", &on_quad_turn)
        : KILN_ERR_UNAVAILABLE;
    if (rc == KILN_OK) rc = map_edge_prepare();
    if (rc != KILN_OK) {
        g_can_turn = false;
        logf(KILN_LOG_ERROR, "kiln.map: installing a turned canvas's hook failed (%d): canvases stay north up", rc);
        if (env().row_off) env().row_off(kTurnRow, "installing a map canvas turn hook failed (kiln.log)");
        return;
    }
    g_turn_hooked.store(true, std::memory_order_release);
    logf(KILN_LOG_INFO, "kiln.map: a mod turns a map canvas (map.canvas_rotation)");
}

void map_canvas_owner_retired(KilnOwner owner) {
    std::lock_guard lk(canvas_mu());
    std::erase_if(canvases().list, [owner](const MapCanvas& c) { return c.owner == owner; });
}

void map_canvas_reset_for_tests() {
    std::lock_guard lk(canvas_mu());
    canvases() = CanvasState{};
    g_cs = CanvasSites{};
    g_canvas_plan = 0;
    g_canvas_hooked = false;
    t_canvas_call = t_hud_seen = t_hud_drew = t_hud_limited = false;
    g_use = mapcanvas::HeldUse{};
    g_limit_logged = g_cut_logged = false;
    g_can_turn = g_turn_wanted = g_turn_hooked = false;
    g_edge_hidden = g_edge_hooked = false;
    t_turning = false;
}

KilnResult KILN_CALL map_canvas_create(KilnOwner owner, const KilnMapCanvasDesc* desc, KilnHandle* out) {
    try {
        std::string name;
        if (!owner || !out || !mapcanvas::desc_ok(desc, &name)) return KILN_ERR_INVALID_ARGUMENT;
        std::string why;
        if (canvas_feature_off(&why)) return KILN_ERR_UNAVAILABLE;
        if (env().owner_alive && !env().owner_alive(owner)) return KILN_ERR_REVOKED;
        std::lock_guard lk(canvas_mu());
        // Retirement may have swept this owner's entries before we acquired the lock.
        if (env().owner_alive && !env().owner_alive(owner)) return KILN_ERR_REVOKED;
        if (g_canvas_plan.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
        CanvasState& s = canvases();
        MapCanvas c;
        c.handle = s.next++;
        c.owner = owner;
        canvas_fill(c, *desc, std::move(name));
        s.list.push_back(std::move(c));
        *out = s.list.back().handle;
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_canvas_update(KilnHandle canvas, const KilnMapCanvasDesc* desc) {
    try {
        std::string name;
        {
            std::lock_guard lk(canvas_mu());
            if (!find_canvas_locked(canvas)) return KILN_ERR_NOT_FOUND;
        }
        if (!mapcanvas::desc_ok(desc, &name)) return KILN_ERR_INVALID_ARGUMENT;
        std::string why;
        if (canvas_feature_off(&why)) return KILN_ERR_UNAVAILABLE;
        std::lock_guard lk(canvas_mu());
        if (g_canvas_plan.load(std::memory_order_acquire) != 1) return KILN_ERR_UNAVAILABLE;
        MapCanvas* c = find_canvas_locked(canvas);
        if (!c) return KILN_ERR_NOT_FOUND;  // destroyed meanwhile
        if (env().owner_alive && !env().owner_alive(c->owner)) return KILN_ERR_REVOKED;
        canvas_fill(*c, *desc, std::move(name));
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_canvas_destroy(KilnHandle canvas) {
    try {
        std::lock_guard lk(canvas_mu());
        const size_t before = canvases().list.size();
        std::erase_if(canvases().list, [canvas](const MapCanvas& c) { return c.handle == canvas; });
        return canvas && canvases().list.size() != before ? KILN_OK : KILN_ERR_NOT_FOUND;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_canvas_info(KilnHandle canvas, KilnMapCanvasInfo* out) {
    try {
        if (!out || out->size < sizeof(KilnMapCanvasInfo)) return KILN_ERR_INVALID_ARGUMENT;
        KilnMapCanvasInfo r{};
        r.size = sizeof r;
        std::string off;
        bool is_off = canvas_feature_off(&off);
        const uint64_t live = is_off ? 0 : canvas_session();
        std::string reason;
        {
            std::lock_guard lk(canvas_mu());
            const CanvasState& s = canvases();
            if (!is_off && g_canvas_plan.load(std::memory_order_acquire) < 0) {
                is_off = true;
                off = s.why;
            }
            if (canvas == 0) {
                r.canvases = static_cast<uint32_t>(s.list.size());
                r.flags = !is_off && g_can_turn.load() ? uint32_t{KILN_MAP_CANVAS_CAN_ROTATE} : 0u;
                r.draws = s.draws;
                r.state = is_off ? KILN_MAP_CANVAS_OFF : live && live == s.drawn_session ? KILN_MAP_CANVAS_DRAWN
                                                                                          : KILN_MAP_CANVAS_WAITING;
                r.why = is_off ? canvas_off_why(off) : uint32_t{KILN_MAP_CANVAS_WHY_NONE};
                std::snprintf(r.display_name, sizeof r.display_name, "%s", "Map canvases");
                reason = is_off ? off : (!g_canvas_hooked.load() ? canvas_why_text(KILN_MAP_CANVAS_WHY_NO_FRAME) : "");
            } else {
                const MapCanvas* c = find_canvas_locked(canvas);
                if (!c) return KILN_ERR_NOT_FOUND;
                r.flags = c->flags;
                r.frame = c->frame, r.session = c->session, r.draws = c->draws;
                r.visible = c->visible;
                r.clip_x = c->clip[0], r.clip_y = c->clip[1], r.clip_width = c->clip[2], r.clip_height = c->clip[3];
                r.units_per_metre = c->upm, r.world_width = c->world_w, r.world_depth = c->world_d;
                r.canvas_width = c->canvas_w, r.canvas_height = c->canvas_h;
                std::snprintf(r.display_name, sizeof r.display_name, "%s", c->name.c_str());
                if (is_off) {
                    r.state = KILN_MAP_CANVAS_OFF;
                    r.why = canvas_off_why(off);
                    reason = off;
                } else if (!live || (c->state == KILN_MAP_CANVAS_DRAWN && live != c->session)) {
                    r.state = KILN_MAP_CANVAS_WAITING;
                    r.why = live ? KILN_MAP_CANVAS_WHY_NO_FRAME : KILN_MAP_CANVAS_WHY_NOT_PLAYING;
                    reason = canvas_why_text(r.why);
                } else if (!g_canvas_hooked.load()) {
                    r.state = KILN_MAP_CANVAS_WAITING, r.why = KILN_MAP_CANVAS_WHY_NO_FRAME;
                    reason = canvas_why_text(r.why);
                } else {
                    r.state = c->state, r.why = c->why;
                    reason = c->cut ? kCutText : canvas_why_text(c->why);
                }
            }
        }
        std::snprintf(r.reason, sizeof r.reason, "%s", reason.c_str());
        std::memcpy(out, &r, sizeof r);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

}  // namespace kiln::uivalues
