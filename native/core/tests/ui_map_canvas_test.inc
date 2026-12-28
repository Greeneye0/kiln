// SPDX-License-Identifier: MIT
// Host tests of kiln.map v5 (dev.33 lane atlas): map canvases (src/services/ui_map_canvas.cpp, Q6) and pan limits
// (src/services/ui_map_pan.cpp, Q7), included by ui_map_test.cpp after ui_map_layers_test.inc (the control's fakes: the UI
// frame, the HUD chain, the thread, the qualification; the layers' UI context constants). The game's UI calls a canvas
// makes (UiScopeOpen, ClipPush, ClipPop, MapCanvasDraw, UiFrameEnd) are fakes that record them and keep a fake clip
// depth; MapCanvasDraw's own unchecked pointers are a fake frame context; the play HUD's close and the map view update's
// merge are mids called the way kiln.hooks would. The pure arithmetic (ui_map_canvas_core.h) is checked first.
// The EMF canvas contract (P) has its acceptance fixture in ui_map_emf_contract_test.inc.

namespace cnv {

constexpr uintptr_t kClose = 0xb100, kOpen = 0xb200, kEnd = 0xb300, kPush = 0xb400, kPop = 0xb500, kDraw = 0x2000;
constexpr uintptr_t kSubmitted = 0xb600, kGrid = 0xb800;
constexpr uintptr_t kTurn = 0xb900, kEdges = 0xba00;  // map.canvas_rotation's mids
bool submit_terrain = true;
constexpr uintptr_t kMerge = 0xc100, kMenuRet = 0xc3bf28, kSkillRet = 0xcd3999;
constexpr int64_t kDepth = 0x48, kFramePlay = 0xd0, kFrameDraw = 0xc8, kPlayData = 0x38, kWorld = 0x108, kMaterial = 0x100;
constexpr int64_t kPanFrame = 0x138;

// MapCanvasDraw's unchecked path: [UiFrameCtx] -> G; G + 0xc8, G + 0xd0 -> pp -> q; q + 0x38 -> upd; upd + 0x100 (material)
struct MapCtx {
    alignas(16) uint8_t g[0x100] = {};
    alignas(16) uint8_t q[0x80] = {};
    alignas(16) uint8_t upd[0x200] = {};
    uintptr_t frame_ctx = 0, pp = 0, material[4] = {7, 0x5151, 8, 0x5252};
    float fit_base = 2048.0f;
    struct { int32_t offset; uint32_t count; float rows[7 * 192]; } lod{8, 2, {}};
    void wire(bool ready = true) {
        frame_ctx = reinterpret_cast<uintptr_t>(g);
        FakeGame::put(g, kFrameDraw, reinterpret_cast<uintptr_t>(&lod) - 8);
        pp = reinterpret_cast<uintptr_t>(q);
        FakeGame::put(g, kFramePlay, reinterpret_cast<uintptr_t>(&pp));
        FakeGame::put(q, kPlayData, reinterpret_cast<uintptr_t>(upd));
        FakeGame::put(upd, kMaterial, ready ? reinterpret_cast<uintptr_t>(material) : uintptr_t{0});
        FakeGame::put(upd, kWorld, 10240.0f);
        FakeGame::put(upd, kWorld + 4, 10240.0f);
    }
};
MapCtx g_mc;

// The UI context UiScopeOpen stores at scope[0] (kind 4 + a draw list: a pass that records draws) and the nodes it finds.
// ClipPush appends to three of the game's slices {data, count, capacity, change function} (r4-clip-sites.log): the
// context's clips at clip_depth - 8, the draw list's scissor indices at + 0x50 and its scissor rectangles at
// scissor_count - 8. The fake keeps all three and appends the way the game does (UiCtx::append).
constexpr uintptr_t kChange = 0xc4a6e;  // a slice's change function (the fake grows the slice itself)
struct UiCtx {
    std::vector<uint8_t> ctx = std::vector<uint8_t>(0x6d00);
    uint64_t list[14] = {};
    uintptr_t global = 0, owner[4] = {};
    uint16_t current[16] = {};
    uint16_t layers[4] = {};  // the sub-layer slice {layers, depth, capacity, change function} at ctx + 0x18
    uint16_t grown_layers[8] = {};
    bool leave_layer = false;
    uint32_t grid[2] = {10, 10};
    bool grid_released = false;
    uint16_t commands[1024][16] = {};  // room for a frame's every map draw
    bool skip_command = false, wrong_scissor = false, unbound = false, binding_failed = false;
    uintptr_t windows[3] = {}, window[11] = {};
    uint8_t root[0x200] = {};
    float parent[4] = {0, 0, 1920, 1080};
    float child[4] = {};
    float nested[4] = {};  // MapCanvasDraw's own parts push one more clip above Kiln's (0xd21440)
    float grown_clips[8][4] = {};
    uint16_t indices[3] = {};
    uint16_t grown_indices[8] = {};
    uintptr_t rect_data = 0;  // the scissor rectangles' slice: {rect_data, rectangles, rect_capacity, rect_change}
    uint64_t rectangles = 1;
    uint64_t rect_capacity = 4096;
    // as the game's: the list has its grow function, which refuses (the renderer reserves it fixed, map-canvas.json)
    uintptr_t rect_change = kChange;
    std::vector<std::array<float, 4>> rect_store = std::vector<std::array<float, 4>>(4096);
    uint64_t game_rects = 1;  // what the game's own UI has in the list when the canvases' turn comes, each frame
    bool no_rect = false, wrong_index = false, clipped_out = false;
    bool partial = false;
    int parts = 4;  // the parts MapCanvasDraw's 0xd20ab0 draws, each between its own ClipPush and ClipPop
    std::string fatal;  // what the game itself would have done wrong: a store into missing storage, a fatal error
    void initialize() {
        windows[0] = reinterpret_cast<uintptr_t>(window);
        window[10] = reinterpret_cast<uintptr_t>(root);
        std::memcpy(root + 0x114, parent, sizeof parent);
        FakeGame::put(ctx.data(), 0x4690, reinterpret_cast<uintptr_t>(windows));
        FakeGame::put(ctx.data(), 0x4698, uint64_t{1});
        FakeGame::put(ctx.data(), kDepth - 8, reinterpret_cast<uintptr_t>(parent));
        FakeGame::put(ctx.data(), kDepth, int64_t{1});
        FakeGame::put(ctx.data(), kDepth + 8, uint64_t{3});  // parent, Kiln's clip and the map draw's own
        FakeGame::put(ctx.data(), kDepth + 16, uintptr_t{0});  // a fixed slice (no change function)
        global = reinterpret_cast<uintptr_t>(owner);
        owner[3] = reinterpret_cast<uintptr_t>(ctx.data());
        current[0] = 0x42;
        current[4] = 21;
        current[10] = 23;
        current[13] = 24;
        current[14] = 25;
        FakeGame::put(ctx.data(), 0x18, reinterpret_cast<uintptr_t>(layers));
        FakeGame::put(ctx.data(), 0x20, uint64_t{0});
        FakeGame::put(ctx.data(), 0x28, uint64_t{4});
        FakeGame::put(ctx.data(), 0x30, uintptr_t{0});
        FakeGame::put(ctx.data(), 0x6ce8, current[0]);
        list[0] = reinterpret_cast<uintptr_t>(root);
        list[1] = reinterpret_cast<uintptr_t>(root);
        list[3] = reinterpret_cast<uintptr_t>(commands);
        list[10] = reinterpret_cast<uintptr_t>(indices);
        list[11] = 1;
        list[12] = 3;  // the indices' capacity: Kiln's and the map draw's own
        list[13] = 0;
        rect_data = reinterpret_cast<uintptr_t>(rect_store.data());
    }
    // The game's append at 0x11f2a9b, 0x11f35a9 and 0x11f360d: past capacity it calls the change function (here: the
    // slice moves into `grown`, which holds `room` elements) or, with none, reports the game's fatal error ("Cannot
    // increase slice capacity", 0x8a75f0 never returns). `fallback`: the scissor rectangles, whose change function
    // refuses to grow the renderer's list, so a full list gives the default scissor.
    // Within capacity it stores at data + count * size without a test: missing or unmapped storage faults.
    enum class Append { stored, fallback, fatal };
    Append append(uintptr_t header, size_t size, const void* value, void* grown, uint64_t room, bool fallback) {
        struct Slice { uintptr_t data; uint64_t count, capacity; uintptr_t change; } sl{};
        std::memcpy(&sl, reinterpret_cast<const void*>(header), sizeof sl);
        if (sl.count + 1 > sl.capacity) {
            if (fallback) return Append::fallback;
            if (!sl.change) {
                fatal = "a full slice without a change function";
                return Append::fatal;
            }
            if (sl.count > sl.capacity || sl.count > room) {
                fatal = "the change function copied elements past the slice's storage";
                return Append::fatal;
            }
            if (sl.count) std::memcpy(grown, reinterpret_cast<const void*>(sl.data), sl.count * size);
            sl.data = reinterpret_cast<uintptr_t>(grown), sl.capacity = room;
        }
        const uintptr_t at = sl.data + sl.count * size;
        if (!sl.data || std::any_of(fake::unreadable.begin(), fake::unreadable.end(),
                                    [&](uintptr_t p) { return p >= at && p - at < size; })) {
            fatal = "a store into missing slice storage";
            return Append::fatal;
        }
        std::memcpy(reinterpret_cast<void*>(at), value, size);
        ++sl.count;
        std::memcpy(reinterpret_cast<void*>(header), &sl, sizeof sl);
        return Append::stored;
    }
    // MapCanvasDraw's own clipped parts (0xd20ab0, its first call): each ClipPush(intersect) with its scissor
    // rectangle and index (0xd21440), then ClipPop, which leaves the rectangle. A part on the default scissor would
    // draw outside the canvas: the fake reports it with the game's own errors.
    bool draw_parts() {
        for (int part = 0; part < parts; ++part) {
            const float r[4] = {0, 0, 1, 1};
            if (append(clips_header(), sizeof r, r, grown_clips, 8, false) == Append::fatal) return false;
            const auto rect = append(rects_header(), sizeof r, r, nullptr, 0, true);
            if (rect == Append::fatal) return false;
            if (rect == Append::fallback) {
                fatal = "a part of the map drawn on the default scissor (outside the canvas)";
                return false;
            }
            const auto index = static_cast<uint16_t>(rectangles - 1);
            if (append(indices_header(), sizeof index, &index, grown_indices, 8, false) == Append::fatal) return false;
            FakeGame::put(ctx.data(), kDepth, depth() - 1);
            --list[11];
        }
        return true;
    }
    // The game's sub-layer push (0x11f3750 -> 0x9405a0): the active layer onto the slice, then the new one on top.
    // SubLayerPop takes the previous layer back.
    bool push_layer(uint16_t layer) {
        if (append(layers_header(), sizeof current[0], &current[0], grown_layers, 8, false) == Append::fatal)
            return false;
        current[0] = layer;
        FakeGame::put(ctx.data(), 0x6ce8, current[0]);
        return true;
    }
    void pop_layer() {
        struct Slice { uintptr_t data; uint64_t count; } sl{};
        std::memcpy(&sl, reinterpret_cast<const void*>(layers_header()), sizeof sl);
        current[0] = reinterpret_cast<const uint16_t*>(sl.data)[sl.count - 1];
        FakeGame::put(ctx.data(), 0x6ce8, current[0]);
        FakeGame::put(ctx.data(), 0x20, sl.count - 1);
    }
    uintptr_t layers_header() { return reinterpret_cast<uintptr_t>(ctx.data()) + 0x18; }
    uintptr_t clips_header() { return reinterpret_cast<uintptr_t>(ctx.data()) + kDepth - 8; }
    uintptr_t indices_header() { return reinterpret_cast<uintptr_t>(&list[10]); }
    uintptr_t rects_header() { return reinterpret_cast<uintptr_t>(&rect_data); }
    uint16_t top_index() const {
        return list[10] && list[11] ? reinterpret_cast<const uint16_t*>(list[10])[list[11] - 1] : uint16_t{0xffff};
    }
    void wire(bool drawing) {
        FakeGame::put(ctx.data(), lay::kKind, uint32_t{drawing ? 4u : 2u});
        FakeGame::put(ctx.data(), lay::kList, drawing ? reinterpret_cast<uintptr_t>(&list) : uintptr_t{0});
    }
    int64_t depth() const {
        int64_t d = 0;
        std::memcpy(&d, ctx.data() + kDepth, sizeof d);
        return d;
    }
};
UiCtx g_ui;
std::map<std::string, std::vector<uint8_t>> nodes;  // by node name: each 0x200 bytes, rect at + 0x114
const float kStale[4] = {1, 2, 3, 4};                // what a node's rectangle holds before Kiln's call

struct Drawn {
    std::string node;
    float rect[4];
    float zoom, size[2], fit;
    bool guarded;
    int64_t depth;
    float clip[4];
    float quad[4] = {}, angle = 0, window[4] = {};  // the terrain quad's locals after the turn mid, the window's rect
    uintptr_t art = 0;                              // what the frame art's window read answers
};
std::vector<std::string> calls;  // "open <name>", "push", "draw <name>", "pop", "close"
std::vector<Drawn> drawn;
std::vector<std::array<float, 4>> pushes;
uintptr_t fault_at = 0;  // the call that faults (0: none)
bool hash_ok = true;
std::string last_name;
std::string open_node;

bool fake_call(uintptr_t fn, uintptr_t a, uintptr_t b, uintptr_t c) {
    const bool faults = fn == fault_at;
    if (fn == kOpen) {
        struct NameInfo { const char* ptr; uint64_t len; uint64_t hash; };
        NameInfo n{};
        std::memcpy(&n, reinterpret_cast<const void*>(b), sizeof n);
        const std::string name(n.ptr, n.len);
        hash_ok = hash_ok && n.hash == mapcanvas::fnv1a64(n.ptr, n.len);
        auto& node = nodes[name];
        if (node.empty()) {
            node.resize(0x200);
            std::memcpy(node.data() + 0x114, kStale, sizeof kStale);
        }
        FakeGame::put(reinterpret_cast<uint8_t*>(a), 0, reinterpret_cast<uintptr_t>(g_ui.ctx.data()));
        FakeGame::put(reinterpret_cast<uint8_t*>(a), 8, reinterpret_cast<uintptr_t>(node.data()));
        // its node push (0x11f3b90) reads and increments the count beside the top window without testing the depth
        uint64_t windows = 0;
        std::memcpy(&windows, g_ui.ctx.data() + 0x4698, sizeof windows);
        if (!windows) g_ui.fatal = "UiScopeOpen on an empty window stack (an increment below the stack)";
        calls.push_back("open " + name);
        open_node = name;
    } else if (fn == kPush) {
        std::array<float, 4> r{};
        std::memcpy(r.data(), reinterpret_cast<const void*>(b), sizeof(float) * 4);
        pushes.push_back(r);
        if (a != reinterpret_cast<uintptr_t>(g_ui.ctx.data()) || c != 1) return false;
        calls.emplace_back("push");
        if (g_ui.clipped_out) r[2] = 0;
        // the clip, then (a draw pass) the scissor rectangle and its index, as ClipPush and 0x11f3590 append them
        const auto clip = g_ui.append(g_ui.clips_header(), sizeof r, r.data(), g_ui.grown_clips, 8, false);
        if (clip == UiCtx::Append::fatal) return false;
        if (!g_ui.partial) {
            uint16_t index = 0;  // the default scissor (the fallback at 0x11f35fa)
            const auto rect = g_ui.no_rect ? UiCtx::Append::fallback
                                           : g_ui.append(g_ui.rects_header(), sizeof r, r.data(), nullptr, 0, true);
            if (rect == UiCtx::Append::fatal) return false;
            if (rect == UiCtx::Append::stored) index = static_cast<uint16_t>(g_ui.rectangles - 1);
            if (g_ui.no_rect) index = static_cast<uint16_t>(g_ui.rectangles);  // a failed allocation's stale index
            if (g_ui.wrong_index) index = 0;
            if (g_ui.append(g_ui.indices_header(), sizeof index, &index, g_ui.grown_indices, 8, false) ==
                UiCtx::Append::fatal)
                return false;
        }
    } else if (fn == kPop) {
        if (a != reinterpret_cast<uintptr_t>(g_ui.ctx.data())) return false;
        FakeGame::put(g_ui.ctx.data(), kDepth, g_ui.depth() - 1);
        --g_ui.list[11];
        calls.emplace_back("pop");
        // ClipPop reads the previous index (0x11f1560) and the common update the clip now on top (0x12085c5), both
        // from the slices' current storage without a test
        uintptr_t clips = 0;
        std::memcpy(&clips, g_ui.ctx.data() + kDepth - 8, sizeof clips);
        if (!g_ui.list[10] || (g_ui.depth() && !clips)) g_ui.fatal = "ClipPop read missing slice storage";
    } else if (fn == kDraw) {
        Drawn d{};
        d.node = open_node;
        uintptr_t node = 0;
        std::memcpy(&node, reinterpret_cast<const void*>(a + 8), sizeof node);
        std::memcpy(d.rect, reinterpret_cast<const void*>(node + 0x114), sizeof d.rect);
        std::memcpy(&d.zoom, reinterpret_cast<const void*>(b + 0x10), 4);
        std::memcpy(d.size, reinterpret_cast<const void*>(b + 0x38), 8);
        std::memcpy(&d.fit, reinterpret_cast<const void*>(b + 0x58), 4);
        d.guarded = map_in_canvas_call();
        // MapTerrainQuad's locals just before it builds the terrain quad: the rectangle it got and angle 0
        if (auto mid = ctl::mid_at(kTurn)) {
            alignas(16) uint8_t stack[0x80] = {};
            std::memcpy(stack + 0x40, d.rect, sizeof d.rect);
            KilnRegisters r{};
            r.rsp = reinterpret_cast<uintptr_t>(stack);
            mid(&r, nullptr);
            std::memcpy(d.quad, stack + 0x40, sizeof d.quad);
            std::memcpy(&d.angle, stack + 0x30, sizeof d.angle);
        }
        if (auto mid = ctl::mid_at(kEdges)) {
            KilnRegisters r{};
            r.rax = 0x1234;
            mid(&r, nullptr);
            d.art = r.rax;
        }
        std::memcpy(d.window, g_ui.root + 0x114, sizeof d.window);
        d.depth = g_ui.depth();
        if (!pushes.empty()) std::memcpy(d.clip, pushes.back().data(), sizeof d.clip);
        drawn.push_back(d);
        // the game's MapCanvasDraw is kiln.map's raw link: it must pass Kiln's own call straight through
        if (DrawHook h = draw_hook()) h(reinterpret_cast<void*>(a), reinterpret_cast<const void*>(b));
        // its first call's sub-layer around the parts, then the terrain's (0x80) and the fog's (0x82), one at a time;
        // the game never returns from its fatal error
        if (!g_ui.push_layer(0x81) || !g_ui.draw_parts()) return false;
        g_ui.pop_layer();
        if (!g_ui.push_layer(0x80)) return false;
        // The game's existing resource-missing branch bypasses both tile arrays and still
        // releases a non-null resource. Preserve that pointer and every flag except ZF.
        KilnRegisters grid{};
        grid.r12 = reinterpret_cast<uintptr_t>(g_ui.grid);
        grid.rflags = 0x202;
        if (auto mid = ctl::mid_at(kGrid)) mid(&grid, nullptr);
        g_ui.grid_released = grid.r12 == reinterpret_cast<uintptr_t>(g_ui.grid) && (grid.rflags & ~0x40u) == 0x202;
        if (submit_terrain && !(grid.rflags & 0x40)) {
            if (!g_ui.skip_command && g_ui.list[4] < std::size(g_ui.commands)) {
                auto& cmd = g_ui.commands[g_ui.list[4]++];
                cmd[0] = 0x180;
                cmd[10] = static_cast<uint16_t>(g_mc.material[0]);
                cmd[11] = g_ui.wrong_scissor ? 0 : g_ui.top_index();
                cmd[13] = g_ui.binding_failed ? 0xff00 : 0;  // failed bind can leave the previous index
                cmd[14] = g_ui.unbound ? 0 : 1;
            }
            KilnRegisters r{};
            r.rbx = reinterpret_cast<uintptr_t>(g_ui.list);
            if (auto mid = ctl::mid_at(kSubmitted)) mid(&r, nullptr);
        }
        g_ui.pop_layer();
        if (!g_ui.push_layer(0x82)) return false;
        g_ui.pop_layer();
        // The game selects a texture, resets its shader to the default and drops the binding.
        ++g_ui.current[1];  // draw ordering advances even when the surrounding state is restored
        g_ui.current[4] = 1;
        g_ui.current[10] = 2;
        g_ui.current[13] = 0;
        g_ui.current[14] = 0;
        if (g_ui.leave_layer && !g_ui.push_layer(0x180)) return false;  // a sub-layer the draw never popped
        calls.push_back("draw " + open_node);
    } else if (fn == 0xb700) {
        g_ui.pop_layer();
        calls.emplace_back("layer pop");
    } else if (fn == kEnd) {
        calls.emplace_back("close");
    } else {
        return false;
    }
    return !faults;
}

bool live_world = true;
size_t end_world_after = 0;  // the world ends once this many map draws are done (0: it stays)
void install() {
    env().map_readable_span = [](uintptr_t start, size_t bytes) {
        const auto rows = reinterpret_cast<uintptr_t>(g_mc.lod.rows);
        return start == rows && bytes <= sizeof g_mc.lod.rows &&
               std::none_of(fake::unreadable.begin(), fake::unreadable.end(),
                            [&](uintptr_t p) { return p >= start && p - start < bytes; });
    };
    env().map_world = [](uint64_t* session, bool* live) {
        *session = fake::client.session;
        *live = live_world && *session != 0 && !(end_world_after && drawn.size() >= end_world_after);
        return fake::have_client;
    };
    env().call_map_canvas = [](uintptr_t fn, uintptr_t a, uintptr_t b, uintptr_t c) { return fake_call(fn, a, b, c); };
}

void measured() {
    fake::rows.insert({"map.canvas", "map.canvas_rotation", "map.pan_bounds"});
    fake::symbols["ui/MapQuadTurn"] = kTurn;
    fake::symbols["ui/MapCanvasEdgeGate"] = kEdges;
    fake::constants["map/turn.angle"] = 0x30;
    fake::constants["map/turn.rect"] = 0x40;
    fake::symbols["ui/PlayHudClose"] = kClose;
    fake::symbols["ui/UiScopeOpen"] = kOpen;
    fake::symbols["ui/MapFogLayer"] = kSubmitted;
    fake::symbols["ui/MapCanvasGridGate"] = kGrid;
    fake::symbols["ui/UiFrameEnd"] = kEnd;
    fake::symbols["ui/ClipPush"] = kPush;
    fake::symbols["ui/ClipPop"] = kPop;
    fake::symbols["menu/UiFrameCtx"] = reinterpret_cast<uintptr_t>(&g_mc.frame_ctx);
    fake::symbols["map/FitBase"] = reinterpret_cast<uintptr_t>(&g_mc.fit_base);
    fake::constants["ui/ctx.clip_depth"] = kDepth;
    fake::symbols["ui/UiGlobal"] = reinterpret_cast<uintptr_t>(&g_ui.global);
    fake::symbols["ui/SubLayerPop"] = 0xb700;
    fake::constants["map/canvas.active_command"] = offsetof(UiCtx, current) - offsetof(UiCtx, list);
    fake::constants["map/canvas.layer_depth"] = 0x20;
    fake::constants["map/canvas.layer"] = 0x6ce8;
    fake::constants["map/canvas.commands"] = 0x18;
    fake::constants["map/canvas.command_count"] = 0x20;
    fake::constants["map/canvas.scissor_depth"] = 0x58;
    fake::constants["map/canvas.transform_depth"] = 0x4210;
    fake::constants["map/canvas.transforms"] = 0x21e0;
    fake::constants["map/canvas.scissor_count"] = offsetof(UiCtx, rectangles) - offsetof(UiCtx, list);
    fake::constants["map/canvas.windows"] = 0x4690;
    fake::constants["map/canvas.window_count"] = 0x4698;
    fake::constants["map/canvas.window_node"] = 0x50;
    fake::constants["map/canvas.terrain"] = 8;
    fake::constants["map/canvas.fog"] = 24;
    fake::constants["map/view.fit"] = 0x58;
    fake::constants["map/canvas.frame_play"] = kFramePlay;
    fake::constants["map/canvas.frame_draw"] = kFrameDraw;
    fake::constants["map/canvas.lod"] = 8;
    fake::constants["map/canvas.lod_count"] = 12;
    fake::constants["map/canvas.play_data"] = kPlayData;
    fake::constants["map/canvas.world_size"] = kWorld;
    fake::constants["map/canvas.material"] = kMaterial;
    fake::constants["map/canvas.hud_flags"] = 0xb0;
    fake::constants["map/canvas.hide_hud"] = 0x1000;
    // pan limits (map-pan.json on 27234833)
    fake::symbols["ui/MapViewUpdateMerge"] = kMerge;
    fake::symbols["ui/MapMenuViewUpdateReturn"] = kMenuRet;
    fake::constants["map/pan.frame"] = kPanFrame;
    fake::constants["map/view.centre"] = 0x20;
    fake::constants["map/view.base"] = 0x30;
    fake::constants["map/view.frame"] = 0x1c0;
    fake::constants["map/view.pivot"] = 0x188;
}

void reset() {
    live_world = submit_terrain = true;
    end_world_after = 0;
    lay::reset();  // the control's and the layers' measured clients, map_reset_for_tests
    measured();
    ctl::unqualified.clear();
    ctl::huds = {{"InGame", ctl::kInGame}, {"InGameMenu", ctl::kMenu}, {"Map", ctl::kMap}};
    g_mc = MapCtx{};
    g_mc.wire();
    g_ui = UiCtx{};
    g_ui.initialize();
    g_ui.wire(true);
    nodes.clear();
    calls.clear();
    drawn.clear();
    pushes.clear();
    fault_at = 0;
    hash_ok = true;
    open_node.clear();
}

// One UI frame of the play state: the M map's draw when `map` (the game's map first, as PlayStateUi's HUD screen draws
// it), then the play HUD's visibility scope close (Kiln's canvases). `passes`: whether each pass's UI context records draws.
bool g_map = false, nested_hud = false;
std::vector<bool> g_passes = {true};
uint8_t g_hud = ctl::kInGame;
uint64_t g_frame = 900;
void inner(void*, void*) {
    ++fake::frame_calls;
    if (nested_hud) {
        nested_hud = false;
        frame_hook()(g_game->sys10(), nullptr);
        return;
    }
    for (bool drawing : g_passes) {
        g_ui.wire(drawing);
        if (g_map) {
            ctl::read_map_tab();  // the HUD menu on the map's tab: the M map's draw follows
            if (DrawHook d = draw_hook()) d(g_game->scope_scaled, g_game->view);
        }
        if (KilnMidFn m = ctl::mid_at(kClose)) {
            KilnRegisters r{};
            m(&r, nullptr);
        }
    }
    // kiln.ui publishes the frame (its number, its HUD) only after the game's frame returned
    fake::screen.hud_screen = g_hud;
    fake::screen.frame = g_frame;
}
void frame(FakeGame& g) {
    g_game = &g;
    fake::screen.frame = g_frame++;  // the last completed frame while this one runs
    g_ui.rectangles = g_ui.game_rects;  // the game empties its lists each frame and draws its own UI first
    g_ui.list[4] = 0;                   // ... and the draw commands with them
    alignas(8) uint8_t state[16] = {};
    const uintptr_t data = reinterpret_cast<uintptr_t>(state);
    FakeGame::put(g.sys, 0x80, reinterpret_cast<uintptr_t>(&data));  // sys10 + ui/sys.data
    state[0] = static_cast<uint8_t>(fake::screen.ui_state);
    FakeGame::put(state, 8, reinterpret_cast<uintptr_t>(g_mc.upd));
    g_mc.upd[0] = g_hud;
    for (auto& r : fake::raws)
        if (r.target == 0x1000) *r.original = reinterpret_cast<void*>(&inner);
    frame_hook()(g.sys10(), nullptr);
}

KilnMapCanvasDesc desc(const char* name, KilnMapWorldBounds w, float x, float y, float cw, float ch, uint32_t flags = 0) {
    KilnMapCanvasDesc d{};
    d.size = sizeof d;
    d.flags = flags;
    d.display_name = KilnStr{name, std::strlen(name)};
    d.world = w;
    d.clip_x = x, d.clip_y = y, d.clip_width = cw, d.clip_height = ch;
    return d;
}
KilnMapCanvasInfo info(KilnHandle h = 0, KilnResult* rc = nullptr) {
    KilnMapCanvasInfo i{};
    i.size = sizeof i;
    const KilnResult r = map_table()->canvas_info(h, &i);
    if (rc) *rc = r;
    return i;
}
bool near(double a, double b, double eps = 1e-3) { return std::fabs(a - b) <= eps; }
int count(const std::string& what) {
    int n = 0;
    for (const auto& c : calls) n += c.rfind(what, 0) == 0;
    return n;
}

// ---- the pure arithmetic ----
void arithmetic() {
    CHECK(mapcanvas::fnv1a64("mapScaled", 9) == 0x6211bce57d3fd2f3ull &&
              mapcanvas::fnv1a64("mouseZoomPivot", 14) == 0x8985f8b8d2edf59dull,
          "node names hash as the game's UiScopeOpen names (mapScaled, mouseZoomPivot: FNV-1a 64)");
    CHECK(near(mapcanvas::fit_of(2048, 10240, 8192), 0.25) && mapcanvas::fit_of(2048, 0, 10) == 1.0f,
          "fit = base / the shorter side, 1 when that is 0 (the map view's init)");
    // a 1000 x 500 m region into a 400 x 400 rectangle at (100, 50): 0.4 units a metre, z widened to 1000 m
    mapcanvas::Projection p;
    const float clip[4] = {100, 50, 400, 400};
    CHECK(mapcanvas::project({2000, 3000, 3000, 3500}, clip, 10240, 10240, &p) && near(p.units_per_metre, 0.4f) &&
              near(p.map[0], 300 - 2500 * 0.4) && near(p.map[1], 250 - (10240 - 3250) * 0.4, 1e-2) &&
              near(p.map[2], 4096) && near(p.map[3], 4096) && near(p.visible.min_x, 2000) &&
              near(p.visible.max_x, 3000) && near(p.visible.min_z, 2750) && near(p.visible.max_z, 3750),
          "projection: contain scale, the bounds' middle at the rectangle's middle, north up, z widened");
    const float tall[4] = {0, 0, 100, 400};
    CHECK(mapcanvas::project({0, 0, 1000, 1000}, tall, 10240, 10240, &p) && near(p.units_per_metre, 0.1f) &&
              near(p.visible.min_x, 0) && near(p.visible.max_x, 1000) && near(p.visible.min_z, -1500) &&
              near(p.visible.max_z, 2500),
          "projection: a tall rectangle shows more world north and south");
    const float bad[4] = {0, 0, 0, 10};
    CHECK(!mapcanvas::project({0, 0, 1, 1}, bad, 10240, 10240, &p) &&
              !mapcanvas::project({0, 0, 1, 1}, clip, 0, 10240, &p) &&
              !mapcanvas::project({0, 0, 0, 1}, clip, 10240, 10240, &p),
          "projection refuses an empty rectangle, an unknown world, empty bounds");
    KilnMapWorldBounds m{};
    CHECK(mapcanvas::intersect({0, 0, 10, 10}, {5, -5, 20, 6}, &m) && m.min_x == 5 && m.min_z == 0 && m.max_x == 10 &&
              m.max_z == 6 && !mapcanvas::intersect({0, 0, 10, 10}, {10, 0, 20, 10}, &m),
          "intersect: the overlap; touching edges do not overlap");
    const float scr[4] = {1900, 1000, 100, 100}, out[4] = {1920, 0, 50, 50};
    CHECK(mapcanvas::on_screen(scr, 1920, 1080) && !mapcanvas::on_screen(out, 1920, 1080) &&
              mapcanvas::on_screen(out, 0, 0),
          "on_screen: any overlap with the UI canvas; an unknown canvas counts as on screen");
    std::string name;
    KilnMapCanvasDesc d = desc("Minimap", {0, 0, 100, 100}, 10, 10, 200, 200);
    CHECK(mapcanvas::desc_ok(&d, &name) && name == "Minimap", "a good description");
    auto tiny = d;
    tiny.world = {0, 0, 1e-100, 1e-100};
    CHECK(!mapcanvas::desc_ok(&tiny, &name), "a scale which cannot fit the canvas view is refused");
    d.flags = KILN_MAP_CANVAS_ROUND;
    CHECK(mapcanvas::desc_ok(&d, &name), "ROUND is a known flag (0.2.0-dev.33.17)");
    d.flags = 8;
    CHECK(!mapcanvas::desc_ok(&d, &name), "unknown flags are refused");
    d = desc("", {0, 0, 100, 100}, 10, 10, 200, 200);
    CHECK(!mapcanvas::desc_ok(&d, &name), "an empty name is refused");
    d = desc("a\0b", {0, 0, 100, 100}, 10, 10, 200, 200);
    d.display_name.len = 3;
    CHECK(!mapcanvas::desc_ok(&d, &name), "a NUL inside the name is refused");
    d = desc("M", {0, 0, NAN, 100}, 10, 10, 200, 200);
    KilnMapCanvasDesc e = desc("M", {0, 0, 100, 100}, 10, 10, -1, 200);
    KilnMapCanvasDesc f = desc("M", {0, 0, 100, 100}, INFINITY, 10, 1, 200);
    CHECK(!mapcanvas::desc_ok(&d, &name) && !mapcanvas::desc_ok(&e, &name) && !mapcanvas::desc_ok(&f, &name),
          "non-finite bounds, a negative width, a non-finite corner are refused");
    std::string longname(300, 'x');
    longname[126] = '\xc3', longname[127] = '\xa9';  // a 2-byte character across the cut
    d = desc(longname.c_str(), {0, 0, 100, 100}, 10, 10, 200, 200);
    CHECK(mapcanvas::desc_ok(&d, &name) && name.size() == 126, "a long name is cut before a character, not inside it");
    d = desc("M", {0, 0, 100, 100}, 10, 10, 200, 200);
    d.size = 72;
    CHECK(!mapcanvas::desc_ok(&d, &name), "a description smaller than v5's is refused");

    // the pan clamp: a 1000 x 600 UI frame at 0.5 units a metre shows 2000 x 1200 m
    mappan::ViewNow v;
    v.zoom = 0.5f, v.frame[0] = 1000, v.frame[1] = 600, v.size[0] = 10240, v.size[1] = 10240;
    v.centre[0] = 500, v.centre[1] = 10240 - 500;  // middle at world (500, 500)
    float dl[2] = {};
    bool moved = false;
    CHECK(mappan::clamp(v, {1000, 1000, 9000, 9000}, dl, &moved) && moved && near(dl[0], 1500) && near(dl[1], -1100),
          "pan clamp: the view's edges stop at the bounds (middle to 2000, 1600 world)");
    v.centre[0] = 5000, v.centre[1] = 10240 - 5000;
    CHECK(mappan::clamp(v, {1000, 1000, 9000, 9000}, dl, &moved) && !moved && dl[0] == 0 && dl[1] == 0,
          "pan clamp: inside already, no move");
    CHECK(mappan::clamp(v, {4500, 4800, 5500, 5400}, dl, &moved) && moved && near(dl[0], 0) && near(dl[1], -100),
          "pan clamp: a view wider than the bounds shows them centred");
    v.pivot[0] = 100, v.pivot[1] = -50;  // a zoom about the cursor: the middle is centre - pivot / zoom
    double mx = 0, mz = 0;
    CHECK(mappan::middle_of(v, &mx, &mz) && near(mx, 4800) && near(mz, 5000 - 100),
          "the shown middle accounts for the zoom pivot (map y runs down)");
    v = {};
    v.zoom = 1;
    v.frame[0] = v.frame[1] = 1;
    v.size[0] = v.size[1] = 10240;
    v.centre[0] = 0.4995f;
    v.centre[1] = 5000;
    CHECK(mappan::clamp(v, {0, 0, 10000, 10000}, dl, &moved) && moved && v.centre[0] + dl[0] >= 0.5f,
          "a representable edge correction smaller than a millimetre is applied");
    v.zoom = 0;
    CHECK(!mappan::clamp(v, {0, 0, 10, 10}, dl, &moved), "pan clamp refuses a zero zoom");
}

// ---- canvases ----
void table_and_plan() {
    reset();
    const KilnMapApi* t = map_table();
    CHECK(t->header.version == KILN_MAP_VERSION && t->header.size >= KILN_MAP_V5_SIZE && t->canvas_create &&
              t->canvas_update && t->canvas_destroy && t->canvas_info && t->pan_limit && t->pan_limit_remove &&
              t->pan_info,
          "the table has v5's slots (the version stays 4: callers check header.size)");
    CHECK(t->header.size >= KILN_MAP_V6_SIZE && t->pan_limit_info, "and 1.0's pan_limit_info after them");
    KilnHandle h = 0;
    KilnMapCanvasDesc d = desc("Minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
    fake::client_side = false;
    KilnResult rc;
    KilnMapCanvasInfo i = info(0, &rc);
    CHECK(t->canvas_create(9, &d, &h) == KILN_ERR_UNAVAILABLE && h == 0 && rc == KILN_OK &&
              i.state == KILN_MAP_CANVAS_OFF && std::string(i.reason).find("server") != std::string::npos &&
              std::string(i.display_name) == "Map canvases",
          "a server: canvas_create UNAVAILABLE, info(0) OFF and says why");
    fake::client_side = true;
    CHECK(t->canvas_create(0, &d, &h) == KILN_ERR_INVALID_ARGUMENT && t->canvas_create(9, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT &&
              t->canvas_create(9, &d, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "owner 0, no desc, no out: INVALID_ARGUMENT");
    i.size = 100;
    CHECK(t->canvas_info(0, &i) == KILN_ERR_INVALID_ARGUMENT && t->canvas_info(0, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "info: a short or missing struct is an invalid argument");

    reset();
    fake::rows.erase("map.canvas");
    CHECK(t->canvas_create(9, &d, &h) == KILN_ERR_UNAVAILABLE &&
              std::string(info().reason).find("did not resolve") != std::string::npos,
          "map.canvas not resolved: UNAVAILABLE with the reason");
    reset();
    ctl::unqualified.insert("map.canvas");
    CHECK(t->canvas_create(9, &d, &h) == KILN_ERR_UNAVAILABLE &&
              std::string(info().reason).find("measured on game builds") != std::string::npos,
          "map.canvas not qualified for this build: UNAVAILABLE with sigdb's reason");
    reset();
    fake::constants["map/canvas.material"] = -8;
    CHECK(t->canvas_create(9, &d, &h) == KILN_ERR_UNAVAILABLE &&
              std::string(info().reason).find("map/canvas.material") != std::string::npos,
          "a constant that looks wrong: UNAVAILABLE naming it");

    reset();
    CHECK(t->canvas_create(9, &d, &h) == KILN_OK && h != 0, "a canvas before kiln.map's hooks are in");
    i = info(h);
    CHECK(i.state == KILN_MAP_CANVAS_WAITING && i.why == KILN_MAP_CANVAS_WHY_NO_FRAME && std::string(i.display_name) == "Minimap" &&
              i.frame == 0 && i.clip_width == 280 && ctl::mid_at(kClose) == nullptr,
          "it waits for the hooks (nothing patched before kiln.ui's tick)");
    fake::tick();
    CHECK(ctl::mid_at(kClose) != nullptr && fake::hooks_outside_tick == 0, "the play HUD's close mid goes in at the tick");
}

void draws() {
    reset();
    FakeGame g;
    const KilnMapApi* t = map_table();
    KilnHandle h = 0;
    KilnMapCanvasDesc d = desc("Minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
    CHECK(t->canvas_create(9, &d, &h) == KILN_OK, "a 280 x 280 canvas over 1000 x 1000 m");
    fake::tick();
    const int before = fake::draw_calls;
    frame(g);
    const std::vector<std::string> want = {"open kilnMapCanvas1.3", "push", "draw kilnMapCanvas1.3", "pop", "close"};
    CHECK(calls == want, "one frame: scope open, clip push, MapCanvasDraw, clip pop, scope close (in that order)");
    CHECK(drawn.size() == 1 && near(drawn[0].zoom, 0.28) && drawn[0].size[0] == 10240 && drawn[0].size[1] == 10240 &&
              near(drawn[0].fit, 0.2) && drawn[0].guarded && drawn[0].depth == 2,
          "MapCanvasDraw gets zoom 0.28 units a metre, the world's size, the game's fit, inside Kiln's guard, clip pushed");
    CHECK(drawn.size() == 1 && near(drawn[0].rect[0], 1740 - 1500 * 0.28, 1e-2) &&
              near(drawn[0].rect[1], 180 - (10240 - 1500) * 0.28, 1e-2) && near(drawn[0].rect[2], 10240 * 0.28, 1e-2) &&
              near(drawn[0].rect[3], 10240 * 0.28, 1e-2),
          "the node's rectangle during the call is the whole world projected (region middle at the canvas middle)");
    CHECK(drawn.size() == 1 && drawn[0].clip[0] == 1600 && drawn[0].clip[1] == 40 && drawn[0].clip[2] == 280 &&
              drawn[0].clip[3] == 280,
          "the clip pushed is the canvas's rectangle");
    float after[4];
    std::memcpy(after, nodes["kilnMapCanvas1.3"].data() + 0x114, sizeof after);
    CHECK(std::memcmp(after, kStale, sizeof after) == 0 && g_ui.depth() == 1 && g_ui.list[11] == 1 && hash_ok,
          "after: the node's rectangle is the game's again, the clip depth is back, the name's hash is the game's");
    CHECK(fake::draw_calls == before + 1, "kiln.map's MapCanvasDraw link passed Kiln's own call to the game");
    KilnResult rc;
    KilnMapView v = view_now(&rc);
    CHECK(rc == KILN_OK && v.flags == 0, "Kiln's canvas call is not the game's map: the map view stays closed");
    KilnMapCanvasInfo i = info(h);
    CHECK(i.state == KILN_MAP_CANVAS_DRAWN && i.why == 0 && i.draws == 1 && i.frame == fake::screen.frame &&
              i.session == 3 && near(i.units_per_metre, 0.28) && near(i.visible.min_x, 1000) &&
              near(i.visible.max_z, 2000) && i.world_width == 10240 && i.canvas_width == 1920 &&
              i.canvas_height == 1080 && i.reason[0] == 0,
          "info: DRAWN in this frame, its session, scale, visible world, the world and the UI canvas");
    KilnMapCanvasInfo s = info(0);
    CHECK(s.state == KILN_MAP_CANVAS_DRAWN && s.canvases == 1 && s.draws == 1, "info(0): one canvas, drawn");

    // the M map and a canvas in one frame: the map view is the game's map, not the canvas
    calls.clear();
    g_map = true;
    frame(g);
    g_map = false;
    v = view_now(&rc);
    CHECK(rc == KILN_OK && (v.flags & KILN_MAP_VIEW_OPEN) && v.map_x == -400 && v.zoom == 0.25f && count("draw ") == 1,
          "with the M map open in the same frame (canvas on ALL_SCREENS off: the HUD byte is InGame here) the view is the game's map");

    // a second canvas: both drawn, each with its own node
    KilnHandle h2 = 0;
    KilnMapCanvasDesc d2 = desc("Region", {0, 0, 10240, 10240}, 20, 20, 200, 100);
    CHECK(t->canvas_create(10, &d2, &h2) == KILN_OK && h2 != h, "a second canvas");
    calls.clear();
    drawn.clear();
    frame(g);
    CHECK(drawn.size() == 2 && drawn[0].node == "kilnMapCanvas1.3" && drawn[1].node == "kilnMapCanvas2.3" &&
              near(drawn[1].zoom, 100.0 / 10240) && g_ui.depth() == 1 && g_ui.list[11] == 1,
          "two canvases: two scopes, each clip pushed and popped");
    i = info(h2);
    CHECK(i.state == KILN_MAP_CANVAS_DRAWN && near(i.visible.min_x, -5120) && near(i.visible.max_x, 15360) &&
              near(i.visible.min_z, 0) && near(i.visible.max_z, 10240),
          "the wide canvas shows the whole world with more east and west");

    // update: new rectangle from the next frame
    d2.clip_x = 40;
    CHECK(t->canvas_update(h2, &d2) == KILN_OK, "update");
    drawn.clear();
    frame(g);
    CHECK(drawn.size() == 2 && drawn[1].clip[0] == 40, "the update shows in the next frame");
    // destroy
    CHECK(t->canvas_destroy(h2) == KILN_OK && t->canvas_destroy(h2) == KILN_ERR_NOT_FOUND &&
              t->canvas_update(h2, &d2) == KILN_ERR_NOT_FOUND && info(h2, &rc).state == 0 && rc == KILN_ERR_NOT_FOUND,
          "destroy: gone; again, update and info: NOT_FOUND");
    drawn.clear();
    frame(g);
    CHECK(drawn.size() == 1, "a destroyed canvas is not drawn");
    CHECK(t->canvas_destroy(0) == KILN_ERR_NOT_FOUND, "destroy(0): NOT_FOUND");
    t->canvas_destroy(h);
    frame(g);
    CHECK(!info().canvases && info().state == KILN_MAP_CANVAS_WAITING, "no stale service draw after last release");
}

// KILN_MAP_CANVAS_ROUND (0.2.0-dev.33.17, kiln#329): the pieces of the inscribed ellipse, then the draw per piece.
bool round_covers(const float clip[4], int n, const float (*p)[4], double inner, double outer, std::string* why) {
    const double a = clip[2] / 2.0, b = clip[3] / 2.0, cx = clip[0] + a, cy = clip[1] + b;
    for (int i = 0; i < n; ++i) {
        if (!(p[i][2] > 0) || !(p[i][3] > 0)) { *why = "a piece without area"; return false; }
        if (p[i][0] < clip[0] - 1e-3 || p[i][1] < clip[1] - 1e-3 || p[i][0] + p[i][2] > clip[0] + clip[2] + 1e-3 ||
            p[i][1] + p[i][3] > clip[1] + clip[3] + 1e-3) { *why = "a piece outside the clip"; return false; }
        for (int j = i + 1; j < n; ++j) {
            const double w = std::fmin(p[i][0] + p[i][2], p[j][0] + p[j][2]) - std::fmax(p[i][0], p[j][0]);
            const double h = std::fmin(p[i][1] + p[i][3], p[j][1] + p[j][3]) - std::fmax(p[i][1], p[j][1]);
            if (w > 1e-4 && h > 1e-4) { *why = "two pieces overlap"; return false; }
        }
    }
    constexpr int kGrid = 301;
    for (int gy = 0; gy < kGrid; ++gy)
        for (int gx = 0; gx < kGrid; ++gx) {
            const double x = clip[0] + (gx + 0.5) * clip[2] / kGrid, y = clip[1] + (gy + 0.5) * clip[3] / kGrid;
            const double r = std::sqrt(((x - cx) / a) * ((x - cx) / a) + ((y - cy) / b) * ((y - cy) / b));
            int hits = 0;
            for (int i = 0; i < n; ++i)
                hits += x >= p[i][0] && x < p[i][0] + p[i][2] && y >= p[i][1] && y < p[i][1] + p[i][3];
            if (hits > 1) { *why = "a point under two pieces"; return false; }
            if (r < inner && hits != 1) { *why = "a point inside the ellipse not covered"; return false; }
            if (r > outer && hits) { *why = "a point outside the ellipse covered"; return false; }
        }
    return true;
}

void round_canvas() {
    float p[mapcanvas::kRoundPieces][4];
    std::string why;
    const float square[4] = {1600, 40, 280, 280};
    int n = mapcanvas::round_pieces(square, p);
    CHECK(n == 25 && near(p[0][2], 280 / std::sqrt(2.0), 1e-3) && near(p[0][0] + p[0][2] / 2, 1740, 1e-3),
          "a 280-unit circle: the inscribed square and 4 caps of 6 strips (25 pieces)");
    CHECK(round_covers(square, n, p, 0.96, 1.04, &why), "the circle: %s", why.c_str());
    const float small[4] = {10, 10, 20, 20};
    n = mapcanvas::round_pieces(small, p);
    CHECK(n == 5 && round_covers(small, n, p, 0.8, 1.2, &why), "a 20-unit circle: 1 strip a cap (5 pieces) %s", why.c_str());
    const float medium[4] = {0, 0, 60, 60};
    n = mapcanvas::round_pieces(medium, p);
    CHECK(n == 1 + 4 * 3 && round_covers(medium, n, p, 0.93, 1.07, &why), "a 60-unit circle: 3 strips a cap %s",
          why.c_str());
    const float wide[4] = {100, 200, 400, 120};
    n = mapcanvas::round_pieces(wide, p);
    CHECK(n == 1 + 2 * 5 + 2 * 6 && round_covers(wide, n, p, 0.96, 1.04, &why),
          "an ellipse in a wide rectangle: 5 strips on the short axis's caps, 6 on the long one's (23 pieces) %s",
          why.c_str());
    const float flat[4] = {0, 500, 400, 8};
    n = mapcanvas::round_pieces(flat, p);
    CHECK(n == 1 + 2 * 1 + 2 * 6 && round_covers(flat, n, p, 0.85, 1.15, &why),
          "a flat ellipse: its 1.2-unit-deep top and bottom caps take one strip each (15 pieces) %s", why.c_str());
    const float big[4] = {200, 100, 600, 600};
    n = mapcanvas::round_pieces(big, p);
    CHECK(n == 25 && round_covers(big, n, p, 0.97, 1.03, &why),
          "a 600-unit circle: 25 pieces, the outline within half a strip (2.4 %% of the radius) %s", why.c_str());
    const float huge[4] = {-1e5f, -1e5f, 4e5f, 4e5f};
    CHECK(mapcanvas::round_pieces(huge, p) == mapcanvas::kRoundPieces, "any size: at most 25 pieces");
    const float none[4] = {0, 0, 0, 10}, bad[4] = {0, 0, NAN, 10};
    CHECK(!mapcanvas::round_pieces(none, p) && !mapcanvas::round_pieces(bad, p), "no pieces for a clip without area");
    bool counted = !mapcanvas::round_count(none) && !mapcanvas::round_count(bad);
    for (float w = 1; w < 400; w += 7)
        for (float h = 1; h < 400; h += 13) {
            const float r[4] = {3, 5, w, h};
            counted = counted && mapcanvas::round_count(r) == mapcanvas::round_pieces(r, p);
        }
    CHECK(counted, "round_count is what round_pieces writes, at every size");
    // neighbouring strips share their edge exactly (no seam between two scissors)
    n = mapcanvas::round_pieces(square, p);
    CHECK(p[1][1] + p[1][3] == p[0][1] && p[3][1] + p[3][3] == p[1][1] && p[2][1] == p[0][1] + p[0][3] &&
              p[13][0] + p[13][2] == p[0][0] && p[14][0] == p[0][0] + p[0][2],
          "the top cap's strips meet each other and the inscribed square exactly; the bottom, left and right caps start "
          "at its edges");

    reset();
    FakeGame g;
    const KilnMapApi* t = map_table();
    KilnHandle h = 0;
    KilnMapCanvasDesc d = desc("Round minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
    d.flags = KILN_MAP_CANVAS_ROUND;
    CHECK(t->canvas_create(9, &d, &h) == KILN_OK, "a round 280 x 280 canvas");
    fake::tick();
    calls.clear();
    drawn.clear();
    frame(g);
    n = mapcanvas::round_pieces(square, p);
    std::vector<std::string> want = {"open kilnMapCanvas1.3"};
    for (int i = 0; i < n; ++i) want.insert(want.end(), {"push", "draw kilnMapCanvas1.3", "pop"});
    want.push_back("close");
    CHECK(calls == want, "one scope; per piece: clip push, MapCanvasDraw, clip pop");
    bool same = drawn.size() == static_cast<size_t>(n);
    for (size_t i = 0; same && i < drawn.size(); ++i)
        same = std::memcmp(drawn[i].clip, p[i], sizeof p[i]) == 0 && drawn[i].rect[0] == drawn[0].rect[0] &&
               drawn[i].rect[1] == drawn[0].rect[1] && near(drawn[i].zoom, 0.28) && drawn[i].guarded &&
               drawn[i].depth == 2;
    CHECK(same, "each piece's clip pushed in turn, the same projection and zoom for all, inside Kiln's guard");
    float after[4];
    std::memcpy(after, nodes["kilnMapCanvas1.3"].data() + 0x114, sizeof after);
    CHECK(std::memcmp(after, kStale, sizeof after) == 0 && g_ui.depth() == 1 && g_ui.list[11] == 1,
          "after: the node's rectangle is the game's again and the clip depth is back");
    KilnMapCanvasInfo i = info(h);
    CHECK(i.state == KILN_MAP_CANVAS_DRAWN && i.draws == 1 && i.flags == KILN_MAP_CANVAS_ROUND &&
              near(i.units_per_metre, 0.28) && near(i.visible.min_x, 1000),
          "info: DRAWN once in the frame, the same scale and visible world as a square canvas");
    // back to a rectangle with an update
    d.flags = 0;
    CHECK(t->canvas_update(h, &d) == KILN_OK, "update to a rectangle");
    calls.clear();
    drawn.clear();
    frame(g);
    CHECK(drawn.size() == 1 && drawn[0].clip[2] == 280, "a rectangle again: one draw");
    d.flags = KILN_MAP_CANVAS_ROUND;
    CHECK(t->canvas_update(h, &d) == KILN_OK, "round again");
    drawn.clear();
    frame(g);
    CHECK(drawn.size() == static_cast<size_t>(n) && g_ui.depth() == 1 && info(h).draws == 3,
          "round again: every piece drawn, the stacks balanced, one more frame counted");
    // a fault in a piece's draw: the pieces stop, its clip is still popped, the scope closed, canvases go off
    fault_at = kDraw;
    calls.clear();
    frame(g);
    fault_at = 0;
    CHECK(count("draw ") == 1 && count("push") == 1 && count("pop") == 1 && count("close") == 1 && g_ui.depth() == 1 &&
              info(h).state == KILN_MAP_CANVAS_OFF,
          "a faulting piece: no further pieces, the clip popped, the scope closed, the canvas OFF");
    t->canvas_destroy(h);
    frame(g);
}

void when_not_drawn() {
    reset();
    FakeGame g;
    const KilnMapApi* t = map_table();
    KilnHandle h = 0, hidden = 0, every = 0, off = 0;
    KilnMapCanvasDesc d = desc("Minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
    t->canvas_create(9, &d, &h);
    KilnMapCanvasDesc dh = desc("Hidden", {1000, 1000, 2000, 2000}, 10, 10, 100, 100, KILN_MAP_CANVAS_HIDDEN);
    t->canvas_create(9, &dh, &hidden);
    KilnMapCanvasDesc de = desc("Everywhere", {1000, 1000, 2000, 2000}, 10, 10, 100, 100, KILN_MAP_CANVAS_ALL_SCREENS);
    t->canvas_create(9, &de, &every);
    KilnMapCanvasDesc doff = desc("Off screen", {1000, 1000, 2000, 2000}, 3000, 10, 100, 100);
    t->canvas_create(9, &doff, &off);
    fake::tick();
    frame(g);
    CHECK(info(hidden).state == KILN_MAP_CANVAS_SKIPPED && info(hidden).why == KILN_MAP_CANVAS_WHY_HIDDEN &&
              info(off).state == KILN_MAP_CANVAS_SKIPPED && info(off).why == KILN_MAP_CANVAS_WHY_OFF_SCREEN &&
              std::string(info(off).reason).find("outside") != std::string::npos && drawn.size() == 2,
          "hidden and off-screen canvases are skipped (with why); the others draw");
    // a HUD screen open (the M map): only ALL_SCREENS draws
    drawn.clear();
    g_hud = ctl::kMap;
    frame(g);
    g_hud = ctl::kInGame;
    CHECK(drawn.size() == 1 && drawn[0].node == "kilnMapCanvas3.3" && info(h).state == KILN_MAP_CANVAS_WAITING &&
              info(h).why == KILN_MAP_CANVAS_WHY_SCREEN,
          "a HUD screen open: only the ALL_SCREENS canvas draws, the plain one WAITING (SCREEN)");
}

void readiness_and_passes() {
    reset();
    FakeGame g;
    const KilnMapApi* t = map_table();
    KilnHandle h = 0;
    KilnMapCanvasDesc d = desc("Minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
    t->canvas_create(9, &d, &h);
    fake::tick();
    g_mc.wire(false);
    frame(g);
    CHECK(calls.empty() && info(h).state == KILN_MAP_CANVAS_WAITING && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY,
          "the map's material block missing (MapCanvasDraw would follow it unchecked): nothing called, WAITING");
    g_mc.wire(true);
    FakeGame::put(g_mc.g, kFrameDraw, uintptr_t{0});
    frame(g);
    CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY, "the frame context's draw pointer missing: same");
    g_mc.wire(true);
    g_mc.lod.offset = 0;
    frame(g);
    CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY,
          "a nonempty LOD table with no storage cannot enter the game draw");
    g_mc.lod.offset = 8;
    fake::unreadable.insert(reinterpret_cast<uintptr_t>(&g_mc.lod.rows[13]));
    frame(g);
    CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY,
          "an unreadable final LOD row waits before opening a scope");
    fake::unreadable.clear();
    calls.clear();
    fake::unreadable.insert(reinterpret_cast<uintptr_t>(g_mc.upd) + kWorld);
    frame(g);
    fake::unreadable.clear();
    CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY, "the world's size unreadable: same");
    FakeGame::put(g_mc.upd, kWorld, 50.0f);
    frame(g);
    CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY, "a world too small to be a world: same");
    g_mc.wire(true);
    for (int slot : {1, 3}) {
        g_mc.material[slot] = 0;
        frame(g);
        CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY,
              "missing terrain or fog binding: no stale or partial draw");
        g_mc.material[slot] = 1;
    }
    FakeGame::put(g_ui.ctx.data(), 0x4698, uint64_t{0});
    frame(g);
    CHECK(g_ui.fatal.empty() && !count("open") && !count("close") && drawn.empty() &&
              info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY,
          "empty window stack: open no scope (%s)", g_ui.fatal.c_str());
    g_passes = {false};
    frame(g);
    g_passes = {true};
    CHECK(g_ui.fatal.empty() && !count("open") && info(h).why == KILN_MAP_CANVAS_WHY_NOT_DRAW_PASS,
          "empty window stack in a layout pass: open no scope (%s)", g_ui.fatal.c_str());
    g_ui.initialize();
    calls.clear();
    // no world played
    fake::client.session = 0;
    frame(g);
    CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_NOT_PLAYING, "no client world: WAITING (NOT_PLAYING)");
    fake::client.session = 3;
    fake::screen.ui_state = 3;
    frame(g);
    fake::screen.ui_state = KILN_UI_STATE_PLAY;
    CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_NOT_PLAYING, "not the play state: NOT_PLAYING");
    // a pass that records no draws: the scope is opened and closed, nothing drawn; the draw pass after it draws
    g_passes = {false, true};
    frame(g);
    g_passes = {true};
    const std::vector<std::string> want = {"open kilnMapCanvas1.3", "close", "open kilnMapCanvas1.3", "push",
                                           "draw kilnMapCanvas1.3", "pop", "close"};
    CHECK(calls == want && info(h).state == KILN_MAP_CANVAS_DRAWN,
          "a non-drawing pass opens and closes the scope only; the drawing pass draws (DRAWN stays)");
    submit_terrain = false;
    frame(g);
    CHECK(info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY && info(h).draws == 1 &&
              g_ui.depth() == 1 && g_ui.list[11] == 1,
          "MapCanvasDraw returning early while streamed resources load is not a successful draw");
    submit_terrain = true;
    // a new session: the canvas lives on, its session follows
    fake::client.session = 4;
    frame(g);
    CHECK(info(h).session == 4 && info(h).draws == 2 && drawn.back().node == "kilnMapCanvas1.4",
          "a new client session draws the same handle on a fresh node");
    fake::client.session = 3;
}

void faults_and_owners() {
    for (uintptr_t at : {kOpen, kPush, kDraw, kPop, kEnd}) {
        reset();
        FakeGame g;
        const KilnMapApi* t = map_table();
        KilnHandle h = 0, h2 = 0;
        KilnMapCanvasDesc d = desc("Minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
        t->canvas_create(9, &d, &h);
        t->canvas_create(9, &d, &h2);
        fake::tick();
        fault_at = at;
        frame(g);
        fault_at = 0;
        float after[4] = {};
        if (nodes.count("kilnMapCanvas1.3")) std::memcpy(after, nodes["kilnMapCanvas1.3"].data() + 0x114, sizeof after);
        const bool restored = at == kOpen || std::memcmp(after, kStale, sizeof after) == 0;
        // UiScopeOpen's own fault: whether it opened is unknown, so Kiln does not close what it may not have opened
        CHECK(g_ui.depth() == 1 && g_ui.list[11] == 1 && count("close") == (at == kOpen ? 0 : 1) && restored &&
                  count("draw kilnMapCanvas2.3") == 0,
              "a fault (%s): the clip is popped, the rectangle restored, the scope closed (unless the open faulted), nothing more drawn",
              at == kOpen ? "UiScopeOpen" : at == kPush ? "ClipPush" : at == kDraw ? "MapCanvasDraw" : at == kPop ? "ClipPop" : "UiFrameEnd");
        KilnMapCanvasInfo i = info(h);
        CHECK(i.state == KILN_MAP_CANVAS_OFF && i.why == KILN_MAP_CANVAS_WHY_FAULTED &&
                  std::find(lay::offs.begin(), lay::offs.end(), "map.canvas") != lay::offs.end() &&
                  info(0).state == KILN_MAP_CANVAS_OFF,
              "the canvas is OFF (FAULTED), the row reported off, the service OFF");
        // since 1.0 the number and the words agree on every canvas: one that never got its turn, and the service
        const KilnMapCanvasInfo other = info(h2), service = info(0);
        CHECK(other.state == KILN_MAP_CANVAS_OFF && other.why == KILN_MAP_CANVAS_WHY_FAULTED &&
                  service.why == KILN_MAP_CANVAS_WHY_FAULTED && std::strstr(other.reason, "faulted") &&
                  !std::strcmp(other.reason, i.reason) && !std::strcmp(service.reason, i.reason),
              "the others say the same: %u \"%s\", service %u", other.why, other.reason, service.why);
        calls.clear();
        frame(g);
        KilnHandle h3 = 0;
        CHECK(calls.empty() && t->canvas_create(9, &d, &h3) == KILN_ERR_UNAVAILABLE,
              "after a fault: nothing more is called, new canvases are refused (until the game restarts)");
    }
    // the owner retires
    reset();
    FakeGame g;
    const KilnMapApi* t = map_table();
    KilnHandle a = 0, b = 0;
    KilnMapCanvasDesc d = desc("Minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
    t->canvas_create(9, &d, &a);
    t->canvas_create(11, &d, &b);
    fake::tick();
    map_owner_retired(9);
    frame(g);
    KilnResult rc;
    info(a, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND && drawn.size() == 1 && drawn[0].node == "kilnMapCanvas2.3",
          "a retired owner's canvases are gone; another owner's draw on");
}

// ---- pan limits ----
void pan_view(FakeGame& g, float cx, float cy, float zoom = 0.5f, float w = 1000, float h = 600) {
    FakeGame::put(g.view, 0x10, zoom);
    FakeGame::put(g.view, 0x38, 10240.0f);
    FakeGame::put(g.view, 0x3c, 10240.0f);
    FakeGame::put(g.view, 0x20, cx);
    FakeGame::put(g.view, 0x24, cy);
    FakeGame::put(g.view, 0x30, cx - 7);  // the drag base (a glide offset of 7, 3 on top of it)
    FakeGame::put(g.view, 0x34, cy - 3);
    FakeGame::put(g.view, 0x188, 0.0f);
    FakeGame::put(g.view, 0x18c, 0.0f);
    FakeGame::put(g.view, 0x1c0, w);
    FakeGame::put(g.view, 0x1c4, h);
}
float at(FakeGame& g, size_t off) {
    float v = 0;
    std::memcpy(&v, g.view + off, sizeof v);
    return v;
}
// the update's merge mid, called from `ret` (the map menu's call, or another view's)
void merge(FakeGame& g, uintptr_t ret) {
    alignas(16) uint8_t stack[0x200] = {};
    FakeGame::put(stack, kPanFrame + 0x40, ret);
    if (KilnMidFn m = ctl::mid_at(kMerge)) {
        KilnRegisters r{};
        r.rsp = reinterpret_cast<uintptr_t>(stack);
        r.rsi = reinterpret_cast<uintptr_t>(g.view);
        m(&r, nullptr);
    }
}
KilnMapPanInfo pan_info(KilnResult* rc = nullptr) {
    KilnMapPanInfo i{};
    i.size = sizeof i;
    const KilnResult r = map_table()->pan_limit ? map_table()->pan_info(&i) : KILN_ERR_UNAVAILABLE;
    if (rc) *rc = r;
    return i;
}

// since 1.0: pan_limit_info
KilnMapPanLimitInfo limit_info(KilnHandle h, KilnResult* rc = nullptr) {
    KilnMapPanLimitInfo i{};
    i.size = sizeof i;
    const KilnResult r = map_table()->pan_limit_info(h, &i);
    if (rc) *rc = r;
    return i;
}

void pan() {
    reset();
    const KilnMapApi* t = map_table();
    KilnHandle a = 0, b = 0, c = 0;
    const KilnMapWorldBounds bad{0, 0, 0, 10};
    CHECK(t->pan_limit(0, &bad, &a) == KILN_ERR_INVALID_ARGUMENT && t->pan_limit(9, &bad, &a) == KILN_ERR_INVALID_ARGUMENT &&
              t->pan_limit(9, nullptr, &a) == KILN_ERR_INVALID_ARGUMENT,
          "pan_limit: owner 0, empty bounds, no bounds: INVALID_ARGUMENT");
    KilnMapPanInfo pi = pan_info();
    CHECK(pi.state == KILN_MAP_PAN_IDLE && pi.limits == 0, "no limit: IDLE");
    fake::client_side = false;
    const KilnMapWorldBounds keep{1000, 1000, 9000, 9000};
    CHECK(t->pan_limit(9, &keep, &a) == KILN_ERR_UNAVAILABLE && pan_info().state == KILN_MAP_PAN_OFF,
          "a server: UNAVAILABLE, info OFF");
    fake::client_side = true;
    CHECK(t->pan_limit(9, &keep, &a) == KILN_OK && a != 0 && pan_info().state == KILN_MAP_PAN_ACTIVE &&
              pan_info().bounds.min_x == 1000,
          "a limit: ACTIVE with its bounds");
    const KilnMapWorldBounds east{6000, 0, 10240, 10240}, west{0, 0, 2000, 10240};
    CHECK(t->pan_limit(10, &east, &b) == KILN_OK && pan_info().bounds.min_x == 6000 && pan_info().bounds.max_x == 9000 &&
              pan_info().limits == 2,
          "a second owner's limit: the intersection");
    // since 1.0: each limit reads back by its handle (pan_limit_info): its owner and its own bounds, not the intersection
    KilnResult rc = KILN_ERR_INTERNAL;
    KilnMapPanLimitInfo li = limit_info(a, &rc);
    CHECK(rc == KILN_OK && li.size == sizeof li && li.owner == 9 && li.bounds.min_x == 1000 && li.bounds.max_x == 9000 &&
              li.bounds.min_z == 1000 && li.bounds.max_z == 9000,
          "pan_limit_info: a limit's owner and its own bounds");
    li = limit_info(b, &rc);
    CHECK(rc == KILN_OK && li.owner == 10 && li.bounds.min_x == 6000 && li.bounds.max_x == 10240,
          "pan_limit_info: the other owner's limit");
    struct Wide {  // a newer caller's longer record: its size and its tail stay
        KilnMapPanLimitInfo info;
        uint64_t tail;
    } wide{};
    wide.info.size = sizeof wide;
    wide.tail = 0xFEED;
    CHECK(t->pan_limit_info(a, &wide.info) == KILN_OK && wide.info.size == sizeof wide && wide.tail == 0xFEED &&
              wide.info.owner == 9,
          "pan_limit_info: a longer record keeps its size and tail");
    KilnMapPanLimitInfo short_rec{};
    short_rec.size = sizeof short_rec - 1;
    CHECK(t->pan_limit_info(a, &short_rec) == KILN_ERR_INVALID_ARGUMENT && short_rec.owner == 0 &&
              t->pan_limit_info(a, nullptr) == KILN_ERR_INVALID_ARGUMENT && limit_info(0, &rc).owner == 0 &&
              rc == KILN_ERR_INVALID_ARGUMENT,
          "pan_limit_info: a short or missing record, handle 0: INVALID_ARGUMENT, nothing written");
    limit_info(a + b + 100, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND, "pan_limit_info: an unknown handle: NOT_FOUND");
    {
        const auto alive = env().owner_alive;
        env().owner_alive = [](KilnOwner o) { return o != 10; };
        limit_info(b, &rc);
        CHECK(rc == KILN_ERR_NOT_FOUND && limit_info(a).owner == 9, "pan_limit_info: a retiring owner's limit is gone at once");
        env().owner_alive = alive;
    }
    CHECK(t->pan_limit(11, &west, &c) == KILN_ERR_BUFFER_TOO_SMALL && c == 0 && pan_info().limits == 2,
          "a limit that does not meet the others is refused, nothing changes");
    CHECK(ctl::mid_at(kMerge) == nullptr, "nothing patched before kiln.ui's tick");
    fake::tick();
    CHECK(ctl::mid_at(kMerge) != nullptr, "the view update's mid goes in at the tick");

    FakeGame g;
    // another view (the skill tree) through the same update: untouched
    pan_view(g, 500, 10240 - 500);
    merge(g, kSkillRet);
    CHECK(at(g, 0x20) == 500 && at(g, 0x24) == 10240 - 500 && pan_info().frames == 0,
          "another view's update (another return address) is left alone");
    // the map menu's: a drag far west and south is stopped at the intersection (6000..9000 x 1000..9000)
    merge(g, kMenuRet);
    CHECK(near(at(g, 0x20), 7000) && near(at(g, 0x24), 10240 - 1600) && near(at(g, 0x30), 7000 - 7) &&
              near(at(g, 0x34), 10240 - 1600 - 3) && pan_info().frames == 1 && pan_info().moves == 1,
          "the map's view stops at the bounds' edges; the drag base moves with the centre");
    merge(g, kMenuRet);
    CHECK(near(at(g, 0x20), 7000) && pan_info().frames == 2 && pan_info().moves == 1, "inside: no move");
    // zoomed out: wider than the bounds east-west, centred there
    pan_view(g, 5000, 5240, 0.1f);
    merge(g, kMenuRet);
    CHECK(near(at(g, 0x20), 7500) && near(at(g, 0x24), 5240), "a view wider than the bounds shows them centred on that axis");
    // the pivot (a zoom about the cursor): the shown middle is kept, not the raw centre
    pan_view(g, 9500, 5240);
    FakeGame::put(g.view, 0x188, 500.0f);  // middle = 9500 - 500 / 0.5 = 8500: inside, but the right edge at 9500 is not
    merge(g, kMenuRet);
    CHECK(near(at(g, 0x20), 9000), "with a zoom pivot the visible edges are what is kept (middle 8000 = 9000 - 1000)");
    // removing a limit widens; retiring an owner ends its limits
    CHECK(t->pan_limit_remove(b) == KILN_OK && t->pan_limit_remove(b) == KILN_ERR_NOT_FOUND &&
              pan_info().bounds.min_x == 1000,
          "remove: the other limit alone; twice: NOT_FOUND");
    limit_info(b, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND && limit_info(a).owner == 9, "pan_limit_info: a removed limit is gone, the other stays");
    map_owner_retired(9);
    CHECK(pan_info().state == KILN_MAP_PAN_IDLE && pan_info().limits == 0, "the owner retired: no limit, IDLE");
    limit_info(a, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND, "pan_limit_info: a retired owner's limit is gone");
    pan_view(g, 500, 10240 - 500);
    merge(g, kMenuRet);
    CHECK(at(g, 0x20) == 500, "no limit: the map moves freely");
    // a limit lasts for the client world it was set in; one set with no world loaded belongs to the next world entered
    const ClientNow was = fake::client;
    fake::client.local_player = 7;
    fake::client.session = 5;
    CHECK(t->pan_limit(9, &keep, &a) == KILN_OK && pan_info().limits == 1, "a limit set in world 5");
    CHECK(limit_info(a).owner == 9 && limit_info(a).flags == 0, "pan_limit_info: world 5's limit acts in world 5");
    live_world = false;
    fake::client.local_player = 0;  // world 5 left: the main menu (kiln.client's session stays 5)
    CHECK(t->pan_limit(10, &east, &b) == KILN_OK && pan_info().limits == 1 && pan_info().bounds.min_x == 6000,
          "leaving world 5 drops its limit before the next menu registration");
    li = limit_info(b);
    limit_info(a, &rc);
    CHECK(li.owner == 10 && (li.flags & KILN_MAP_PAN_LIMIT_NEXT_WORLD) && rc == KILN_ERR_NOT_FOUND,
          "pan_limit_info: one set with no world waits for the next world; world 5's is gone");
    live_world = true;
    fake::client.local_player = 7;
    fake::client.session = 6;
    const KilnMapWorldBounds far{9500, 0, 10240, 10240};  // meets the one set with no world, not world 5's
    CHECK(t->pan_limit(11, &far, &c) == KILN_OK && c != 0, "in world 6 world 5's limit no longer refuses a new one");
    CHECK(t->pan_limit_remove(c) == KILN_OK && pan_info().limits == 1 && pan_info().bounds.min_x == 6000 &&
              pan_info().bounds.max_x == 10240 && t->pan_limit_remove(a) == KILN_ERR_NOT_FOUND,
          "world 6: world 5's limit is gone (NOT_FOUND), the one set with no world is world 6's");
    CHECK(limit_info(b).owner == 10 && limit_info(b).flags == 0, "pan_limit_info: in world 6 it acts");
    pan_view(g, 500, 10240 - 500);
    merge(g, kMenuRet);
    CHECK(near(at(g, 0x20), 7000), "world 6's limit holds the map");
    fake::client.session = 7;
    pan_view(g, 500, 10240 - 500);
    merge(g, kMenuRet);
    CHECK(at(g, 0x20) == 500 && pan_info().state == KILN_MAP_PAN_IDLE && pan_info().limits == 0 &&
              t->pan_limit_remove(b) == KILN_ERR_NOT_FOUND,
          "world 7: world 6's limit is gone at its first map frame, the map moves freely");
    // the read drops a past world's limits itself (before any map frame), as remove does
    CHECK(t->pan_limit(9, &keep, &c) == KILN_OK && limit_info(c).owner == 9, "pan_limit_info: a limit set in world 7");
    fake::client.session = 8;
    limit_info(c, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND && pan_info().limits == 0, "pan_limit_info: world 7's limit in world 8: NOT_FOUND");
    fake::client = was;
    // a write that fails turns limits off
    CHECK(t->pan_limit(9, &keep, &a) == KILN_OK, "a new limit");
    const auto write = env().write;
    env().write = [](uintptr_t, const void*, size_t) { return false; };
    merge(g, kMenuRet);
    env().write = write;
    CHECK(pan_info().state == KILN_MAP_PAN_OFF && std::string(pan_info().reason).find("centre") != std::string::npos &&
              std::find(lay::offs.begin(), lay::offs.end(), "map.pan_bounds") != lay::offs.end() &&
              t->pan_limit(9, &keep, &b) == KILN_ERR_UNAVAILABLE,
          "a failed write: OFF with why, the row reported off, new limits refused");

    reset();
    ctl::unqualified.insert("map.pan_bounds");
    CHECK(t->pan_limit(9, &keep, &a) == KILN_ERR_UNAVAILABLE && pan_info().state == KILN_MAP_PAN_OFF &&
              std::string(pan_info().reason).find("measured on game builds") != std::string::npos,
          "map.pan_bounds not qualified for this build: UNAVAILABLE, OFF with sigdb's reason");
    pi.size = 10;
    CHECK(t->pan_info(&pi) == KILN_ERR_INVALID_ARGUMENT && t->pan_info(nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "pan_info: short or missing struct");
}

void focus_and_glide() {
    for (const uint8_t hud : {ctl::kMap, ctl::kMenu}) {
        reset();
        FakeGame g;
        ctl::zoom_view(g);
        const KilnMapWorldBounds b{1000, 1000, 9000, 9000};
        KilnHandle h = 0;
        CHECK(map_table()->pan_limit(9, &b, &h) == KILN_OK, "limit before opening the map on HUD %u", hud);
        fake::tick();
        ctl::g_ui = ctl::Ui{hud, true, ctl::kTabMap};
        ctl::frame(g);
        const auto s = ctl::state_now();
        uint64_t id = 0;
        CHECK(s.screen == (hud == ctl::kMap ? KILN_MAP_SCREEN_STANDALONE : KILN_MAP_SCREEN_MENU_TAB) &&
                  ctl::center(&id, 10000, 10000, -1, s.generation) == KILN_OK,
              "CenterOn accepted in the current map generation on HUD %u", hud);
        ctl::frame(g);
        CHECK(ctl::focuses.size() == 1 && ctl::ended.size() == 1 && ctl::ended[0].r.status == KILN_MAP_DONE,
              "the game gets a single focus request on HUD %u", hud);
        if (ctl::focuses.empty()) continue;
        // The fake focus records the game's target. Simulate the next update reaching it, then two
        // frames of outward inertia. No extra CenterOn requests should be issued by the clamp.
        pan_view(g, ctl::focuses[0].x, ctl::focuses[0].y);
        for (float extra : {0.f, 12.f, 4.f}) {
            FakeGame::put(g.view, 0x20, at(g, 0x20) + extra);
            FakeGame::put(g.view, 0x24, at(g, 0x24) - extra);
            merge(g, kMenuRet);
            CHECK(near(at(g, 0x20), 8000) && near(at(g, 0x24), 10240 - 8400) && ctl::focuses.size() == 1,
                  "post-focus view and glide stay at the north-east edge on HUD %u", hud);
        }
        CHECK(map_table()->pan_limit_remove(h) == KILN_OK, "release after focus");
    }
}

void reserved_fields() {
    reset();
    const auto* t = map_table();
    KilnHandle h = 0, bad = 0;
    auto d = desc("Good", {0, 0, 100, 100}, 20, 20, 50, 50);
    t->canvas_create(9, &d, &h);
    for (auto* word_at : {&d.reserved}) {
        auto& word = *word_at;
        word = 1;
        d.clip_x = 88;
        CHECK(t->canvas_create(9, &d, &bad) == KILN_ERR_INVALID_ARGUMENT && !bad &&
                  t->canvas_update(h, &d) == KILN_ERR_INVALID_ARGUMENT && info(h).clip_x == 20,
              "reserved desc words must be zero on both create and update");
        word = 0;
    }
    CHECK(pan_info().reserved == 0, "pan info clears its reserved field");
}

// Turned canvases (desc.rotation): the arithmetic, one turned draw, and a build that cannot turn.
void turned() {
    CHECK(mapcanvas::bearing_of(-90) == 270 && mapcanvas::bearing_of(450) == 90 && mapcanvas::bearing_of(360) == 0 &&
              mapcanvas::bearing_of(std::nanf("")) == 0,
          "a bearing is kept in [0, 360)");
    const float square[4] = {100, 100, 200, 200};  // centre (200, 200)
    const auto east = mapcanvas::turn_of(90, square);
    float x = 300, y = 200;  // due east of the centre
    mapcanvas::turn_point(east, &x, &y);
    CHECK(near(x, 200) && near(y, 100), "bearing 90: what lies east of the centre shows at the top");
    float quad[4] = {290, 190, 20, 20};  // a quad centred due east
    mapcanvas::turn_quad(east, quad);
    CHECK(near(quad[0], 190) && near(quad[1], 90) && quad[2] == 20 && quad[3] == 20,
          "a quad's centre turns about the canvas's centre; its size stays (the game turns it about its own centre)");
    const float window[4] = {150, 150, 100, 100};
    float wide[4];
    mapcanvas::turned_window(mapcanvas::turn_of(45, square), square, window, wide);
    const float reach = 100 * std::sqrt(2.0f);
    CHECK(near(wide[0], 200 - reach) && near(wide[1], 200 - reach) && near(wide[2], 2 * reach) && near(wide[3], 2 * reach),
          "the window covers what the turned canvas shows");
    const KilnMapWorldBounds seen = mapcanvas::turned_world(east, {0, 0, 200, 100});
    CHECK(near(seen.min_x, 50) && near(seen.max_x, 150) && near(seen.min_z, -50) && near(seen.max_z, 150),
          "turned a quarter, the visible world's width and depth change places");

    reset();
    FakeGame g;
    const KilnMapApi* t = map_table();
    KilnHandle h = 0;
    KilnMapCanvasDesc d = desc("Minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
    d.rotation = std::nanf("");
    CHECK(t->canvas_create(9, &d, &h) == KILN_ERR_INVALID_ARGUMENT, "a rotation that is not finite is refused");
    // a mod whose canvas stays north up (a full turn is north up too) puts nothing into the game's image drawing
    d.rotation = 360;
    CHECK(t->canvas_create(9, &d, &h) == KILN_OK, "a canvas that is not turned");
    fake::tick();
    drawn.clear();
    frame(g);
    fake::tick();
    CHECK(drawn.size() == 1 && ctl::mid_at(kSubmitted) && !ctl::mid_at(kTurn) && !ctl::mid_at(kEdges),
          "canvases draw, and the turn's two mids stay out");
    CHECK((info(0).flags & KILN_MAP_CANVAS_CAN_ROTATE) != 0, "info(0): this build can turn a canvas, before one is");
    // the first turn: its mids go in at the next UI tick, and until then the canvas waits instead of drawing north up
    d.rotation = 90;
    CHECK(t->canvas_update(h, &d) == KILN_OK, "a turned canvas");
    drawn.clear();
    frame(g);
    CHECK(drawn.empty() && info(h).state == KILN_MAP_CANVAS_WAITING && info(h).why == KILN_MAP_CANVAS_WHY_NO_FRAME,
          "one frame's wait for the mids");
    fake::tick();
    CHECK(ctl::mid_at(kTurn) && ctl::mid_at(kEdges) && fake::hooks_outside_tick == 0, "both mids went in at the UI tick");
    fake::tick();
    CHECK(std::count_if(fake::mids.begin(), fake::mids.end(), [](const auto& m) { return m.target == kTurn; }) == 1, "once");
    frame(g);
    CHECK(drawn.size() == 1 && near(drawn[0].angle, -3.14159265 / 2), "the quad turns by -bearing");
    if (drawn.size() == 1) {
        float want[4];
        std::memcpy(want, drawn[0].rect, sizeof want);
        const float clip[4] = {1600, 40, 280, 280};
        mapcanvas::turn_quad(mapcanvas::turn_of(90, clip), want);
        CHECK(near(drawn[0].quad[0], want[0], 1e-2) && near(drawn[0].quad[1], want[1], 1e-2) &&
                  drawn[0].quad[2] == drawn[0].rect[2],
              "the quad's rectangle is moved so it turns about the canvas's centre");
        CHECK(drawn[0].art == 0, "the frame art is left out of a turned draw");
        CHECK(drawn[0].window[0] <= 0 && drawn[0].window[2] >= 1920, "the window kept what it had (the canvas is inside it)");
    }
    float root_after[4];
    std::memcpy(root_after, g_ui.root + 0x114, sizeof root_after);
    CHECK(std::memcmp(root_after, g_ui.parent, sizeof root_after) == 0, "the window's rectangle is the game's again");
    CHECK(info(h).state == KILN_MAP_CANVAS_DRAWN, "drawn");

    // a canvas at the screen's corner: the window is widened for its draw
    d = desc("Corner", {1000, 1000, 2000, 2000}, 1700, 0, 280, 280);
    d.rotation = 45;
    CHECK(t->canvas_update(h, &d) == KILN_OK, "moved past the corner");
    drawn.clear();
    frame(g);
    CHECK(drawn.size() == 1 && drawn[0].window[1] < 0 && drawn[0].window[2] > 1920,
          "the game culls tiles against a window that holds the turned view");
    std::memcpy(root_after, g_ui.root + 0x114, sizeof root_after);
    CHECK(std::memcmp(root_after, g_ui.parent, sizeof root_after) == 0, "and it is put back");

    // the mids outside Kiln's own draw change nothing (the game's map, any other image)
    if (auto mid = ctl::mid_at(kEdges)) {
        KilnRegisters r{};
        r.rax = 0x1234;
        mid(&r, nullptr);
        CHECK(r.rax == 0x1234, "outside a turned canvas's draw the frame art is the game's");
    }
    d.rotation = 0;
    CHECK(t->canvas_update(h, &d) == KILN_OK, "north up again");
    drawn.clear();
    frame(g);
    CHECK(drawn.size() == 1 && drawn[0].angle == 0 && drawn[0].art == 0x1234 &&
              std::memcmp(drawn[0].quad, drawn[0].rect, sizeof drawn[0].quad) == 0 &&
              std::memcmp(drawn[0].window, g_ui.parent, sizeof drawn[0].window) == 0,
          "a canvas that is not turned is drawn as before");

    // a round minimap that turns (kiln#329): every piece the same turn and the same quad, only its clip differs, and the
    // window's rectangle is the game's again after all of them
    reset();
    d = desc("Round minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
    d.flags = KILN_MAP_CANVAS_ROUND;
    d.rotation = 30;
    CHECK(t->canvas_create(9, &d, &h) == KILN_OK, "a round canvas, turned");
    fake::tick();
    drawn.clear();
    frame(g);
    float pieces[mapcanvas::kRoundPieces][4];
    const float round_clip[4] = {1600, 40, 280, 280};
    const int n = mapcanvas::round_pieces(round_clip, pieces);
    bool all = drawn.size() == static_cast<size_t>(n);
    for (size_t i = 0; all && i < drawn.size(); ++i)
        all = near(drawn[i].angle, -3.14159265 / 6) && std::memcmp(drawn[i].clip, pieces[i], sizeof pieces[i]) == 0 &&
              std::memcmp(drawn[i].quad, drawn[0].quad, sizeof drawn[i].quad) == 0 &&
              std::memcmp(drawn[i].window, drawn[0].window, sizeof drawn[i].window) == 0 && drawn[i].art == 0;
    CHECK(all, "every piece of the circle turned alike, about the circle's centre (%d of %d drawn)", static_cast<int>(drawn.size()), n);
    std::memcpy(root_after, g_ui.root + 0x114, sizeof root_after);
    CHECK(std::memcmp(root_after, g_ui.parent, sizeof root_after) == 0 && g_ui.depth() == 1, "and everything is put back");

    // a turn mid the game's code refuses: only turning is off
    reset();
    fake::refused_mid = kEdges;
    CHECK(t->canvas_create(9, &d, &h) == KILN_OK, "a turned canvas whose mid is refused");
    fake::tick();
    drawn.clear();
    frame(g);
    CHECK(drawn.empty() && info(h).why == KILN_MAP_CANVAS_WHY_NO_ROTATION && !(info(0).flags & KILN_MAP_CANVAS_CAN_ROTATE),
          "it says that canvases cannot be turned here");
    fake::refused_mid = 0;

    reset();
    fake::rows.erase("map.canvas_rotation");
    d = desc("Minimap", {1000, 1000, 2000, 2000}, 1600, 40, 280, 280);
    d.rotation = 90;
    KilnHandle h2 = 0;
    KilnMapCanvasDesc north = desc("North", {1000, 1000, 2000, 2000}, 20, 20, 100, 100);
    CHECK(t->canvas_create(9, &d, &h) == KILN_OK && t->canvas_create(9, &north, &h2) == KILN_OK, "two canvases");
    fake::tick();
    drawn.clear();
    frame(g);
    const KilnMapCanvasInfo off = info(h);
    CHECK(off.state == KILN_MAP_CANVAS_SKIPPED && off.why == KILN_MAP_CANVAS_WHY_NO_ROTATION &&
              std::string(off.reason).find("rotation") != std::string::npos && info(h2).state == KILN_MAP_CANVAS_DRAWN &&
              drawn.size() == 1 && !(info(0).flags & KILN_MAP_CANVAS_CAN_ROTATE),
          "a build that cannot turn: the turned canvas is not drawn and says why; the others draw");
}

void owner_race() {
    reset();
    KilnHandle h = 0;
    auto d = desc("Retiring", {0, 0, 100, 100}, 20, 20, 50, 50);
    const auto alive = env().owner_alive;
    static int checks;
    env().owner_alive = [](KilnOwner) { return ++checks == 1; };
    checks = 0;
    CHECK(map_table()->canvas_create(9, &d, &h) == KILN_ERR_REVOKED && !info().canvases,
          "owner retired between initial validation and canvas publication");
    checks = 0;
    CHECK(map_table()->pan_limit(9, &d.world, &h) == KILN_ERR_REVOKED && !pan_info().limits,
          "owner retired between initial validation and pan publication");
    env().owner_alive = alive;
}

void canvas_off_race() {
    reset();
    KilnHandle h = 0;
    auto d = desc("Late", {0, 0, 100, 100}, 20, 20, 50, 50);
    const auto alive = env().owner_alive;
    static bool once;
    once = false;
    env().owner_alive = [](KilnOwner) {
        if (!once) canvas_set_off("draw failed between validation and publication");
        once = true;
        return true;
    };
    CHECK(map_table()->canvas_create(9, &d, &h) == KILN_ERR_UNAVAILABLE && !info().canvases,
          "a canvas cannot be published after the draw path is disabled");
    env().owner_alive = alive;
}

void shared_install_gate() {
    for (const auto site : {kClose, kSubmitted, kGrid, kMerge}) {
        reset();
        fake::refused_mid = site;
        info();
        fake::tick();
        fake::refused_mid = 0;
        const std::string row = site != kMerge ? "map.canvas" : "map.pan_bounds";
        CHECK((site != kMerge ? info().state == KILN_MAP_CANVAS_OFF : pan_info().state == KILN_MAP_PAN_OFF) &&
                  std::find(lay::offs.begin(), lay::offs.end(), row) != lay::offs.end(),
              "failed mid installation lowers the matching service and capability");
    }
    for (bool missing_tick : {false, true}) {
        reset();
        const auto* t = map_table();
        KilnHandle h = 0;
        auto d = desc("Unavailable", {0, 0, 100, 100}, 20, 20, 50, 50);
        if (missing_tick) fake::tick_available = false;
        else fake::rows.erase("map.view");
        CHECK(info().state == KILN_MAP_CANVAS_OFF && info().reason[0] &&
                  t->canvas_create(9, &d, &h) == KILN_ERR_UNAVAILABLE && !h,
              "a missing shared map dependency refuses canvases with a reason (tick missing: %d)", missing_tick);
        CHECK(pan_info().state == KILN_MAP_PAN_OFF && pan_info().reason[0] &&
                  t->pan_limit(9, &d.world, &h) == KILN_ERR_UNAVAILABLE && !h,
              "a missing shared map dependency refuses pan limits with a reason (tick missing: %d)", missing_tick);
        fake::tick_available = true;
        fake::rows.insert("map.view");
        CHECK(t->canvas_create(9, &d, &h) == KILN_OK && t->pan_limit(9, &d.world, &h) == KILN_OK,
              "a later use retries the shared map dependency");
    }
}

void pan_changed_during_read() {
    for (bool change_world : {false, true}) {
        reset();
        FakeGame g;
        const KilnMapWorldBounds b{1000, 1000, 9000, 9000};
        static KilnHandle h;
        map_table()->pan_limit(9, &b, &h);
        fake::tick();
        pan_view(g, 500, 500);
        static auto read = env().read;
        static uintptr_t drag;
        static bool leave;
        drag = reinterpret_cast<uintptr_t>(g.view + 0x30);
        leave = change_world;
        env().read = [](void* dst, uintptr_t src, size_t n) {
            const bool ok = read(dst, src, n);
            if (src == drag) {
                if (leave) ++fake::client.session;
                else map_table()->pan_limit_remove(h);
            }
            return ok;
        };
        merge(g, kMenuRet);
        env().read = read;
        CHECK(at(g, 0x20) == 500 && at(g, 0x24) == 500 && at(g, 0x30) == 493 && !pan_info().moves,
              "a limit retired before the view was sampled cannot write (world switch %d)", change_world);
    }
}

void pan_rollback() {
    reset();
    FakeGame g;
    const KilnMapWorldBounds b{1000, 1000, 9000, 9000};
    KilnHandle h = 0;
    map_table()->pan_limit(9, &b, &h);
    fake::tick();
    pan_view(g, 500, 500);
    const auto write = env().write;
    static uintptr_t refuse;
    refuse = reinterpret_cast<uintptr_t>(g.view + 0x30);
    env().write = [](uintptr_t dst, const void* src, size_t n) {
        if (dst == refuse) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    };
    merge(g, kMenuRet);
    env().write = write;
    CHECK(at(g, 0x20) == 500 && at(g, 0x24) == 500 && at(g, 0x30) == 493 && at(g, 0x34) == 497 &&
              pan_info().state == KILN_MAP_PAN_OFF, "a failed drag-base write rolls back the centre and disables the limit");
}

void world_publication() {
    reset();
    static KilnSessionInfo s{};
    s.lifecycle = 1;
    s.state = KILN_SESSION_HOST;  // the server can be live before or after its client
    env().map_world = [](uint64_t* session, bool* live) { return map_world_sample(s.lifecycle, session, live); };
    const auto* t = map_table();
    const KilnMapWorldBounds b{0, 0, 2000, 10240};
    KilnHandle h = 0;
    CHECK(t->pan_limit(9, &b, &h) == KILN_OK, "a pending menu limit before the world's first tick");
    s.sessions[KILN_WORLD_CLIENT] = 1;  // begin_world increments this before g_idle.publish installs the world
    KilnWorldEvent event{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_SERVER, 1, 0x700};
    map_world_event(&event, nullptr);
    CHECK(pan_info().limits == 1 && !canvas_session(), "a worker read during publication preserves the pending limit");
    event.kind = KILN_WORLD_CLIENT;
    s.worlds[KILN_WORLD_CLIENT] = event.world;
    map_world_event(&event, nullptr);
    CHECK(pan_info().limits == 1 && canvas_session() == 1, "the published client inherits the menu limit");
    event.event = KILN_WORLD_STOPPING;
    map_world_event(&event, nullptr);  // tick clears its pointer after STOPPING
    CHECK(!pan_info().limits && !canvas_session(), "a worker read during client STOPPING cannot keep a live world");
    CHECK(t->pan_limit(9, &b, &h) == KILN_OK, "a registration after client STOPPING belongs to the next world");
    s.worlds[KILN_WORLD_CLIENT] = 0;
    CHECK(pan_info().limits == 1, "clearing the departing world's pointer leaves the new limit alone");
    map_world_event(&event, nullptr);
    event.event = KILN_WORLD_STARTED;
    event.session = 2;
    map_world_event(&event, nullptr);
    event.event = KILN_WORLD_STOPPING;
    event.session = 1;
    map_world_event(&event, nullptr);
    CHECK(pan_info().limits == 1 && canvas_session() == 2, "late client stops cannot end a newer session");
    s.lifecycle = 0;
    CHECK(pan_info().state == KILN_MAP_PAN_OFF, "no world destruction events means no pan service");
    install();
}

void pan_world_lifetime() {
    reset();
    FakeGame g;
    const auto* t = map_table();
    KilnHandle a = 0, b = 0;
    const KilnMapWorldBounds west{0, 0, 2000, 10240}, east{6000, 0, 10240, 10240};
    fake::client = ClientNow{0, 0, 0};
    CHECK(t->pan_limit(9, &west, &a) == KILN_OK, "registered in the startup menu");
    fake::tick();
    fake::client = ClientNow{7, 1, 100};
    frame(g);  // host A never opens the map or asks about the limits
    fake::client.local_player = 0;
    live_world = false;
    CHECK(t->pan_limit(9, &east, &b) == KILN_OK && pan_info().limits == 1,
          "after leaving host A without using the map, its limit cannot refuse a new menu limit");
    live_world = true;
    fake::client = ClientNow{7, 2, 200};
    pan_view(g, 500, 500);
    merge(g, kMenuRet);
    CHECK(near(at(g, 0x20), 7000) && t->pan_limit_remove(a) == KILN_ERR_NOT_FOUND,
          "joined client adopted only its own limit");
    live_world = false;
    fake::client = ClientNow{0, 2, 200};
    pan_view(g, 500, 500);
    merge(g, kMenuRet);
    CHECK(at(g, 0x20) == 500 && !pan_info().limits, "a menu update never writes to a departed world");
    CHECK(t->pan_limit(9, &west, &a) == KILN_OK, "registered before host B");
    live_world = true;
    fake::client = ClientNow{7, 4, 400};  // no map API calls during host B at all
    CHECK(!pan_info().limits && t->pan_limit_remove(a) == KILN_ERR_NOT_FOUND,
          "host A re-entry cannot adopt host B's unused limit");
    fake::client.local_player = 0;
    CHECK(t->pan_limit(9, &west, &a) == KILN_OK, "the client world can precede its local player");
    fake::client.session++;
    CHECK(!pan_info().limits, "a limit set before the player appeared still belongs to that world");
    fake::have_client = false;
    auto d = desc("No session", west, 0, 0, 200, 200);
    CHECK(t->canvas_create(9, &d, &b) == KILN_ERR_UNAVAILABLE && info().state == KILN_MAP_CANVAS_OFF &&
              std::strstr(info().reason, "session"), "a missing lifecycle cannot grant a retained canvas");
    CHECK(t->pan_limit(9, &east, &b) == KILN_ERR_UNAVAILABLE && pan_info().state == KILN_MAP_PAN_OFF,
          "an unknown world is not the startup menu");
    fake::have_client = true;
}

void mid_frame_switch() {
    reset();
    FakeGame g;
    auto d = desc("World", {0, 0, 100, 100}, 20, 20, 50, 50);
    KilnHandle first = 0, second = 0;
    map_table()->canvas_create(9, &d, &first);
    map_table()->canvas_create(10, &d, &second);
    fake::tick();
    env().call_map_canvas = [](uintptr_t fn, uintptr_t a, uintptr_t b, uintptr_t c) {
        bool ok = fake_call(fn, a, b, c);
        if (fn == kEnd) ++fake::client.session;
        return ok;
    };
    frame(g);
    install();
    CHECK(count("open") == 1 && drawn.size() == 1 && info(second).state == KILN_MAP_CANVAS_WAITING,
          "a world switch during the first draw cancels later scopes from the old frame");
    drawn.clear();
    frame(g);
    CHECK(drawn.size() == 2 && info(first).session == 4 && info(second).session == 4,
          "both retained canvases draw in the replacement world");
}

void skipped_hud() {
    reset();
    FakeGame g;
    KilnHandle h = 0;
    auto d = desc("Every", {0, 0, 100, 100}, 20, 20, 50, 50, KILN_MAP_CANVAS_ALL_SCREENS);
    map_table()->canvas_create(9, &d, &h);
    fake::tick();
    frame(g);
    for (uint8_t hud : {0, 0x33, 0x34, 0x35}) {
        g_hud = hud;
        calls.clear();
        frame(g);
        CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_SCREEN, "ALL_SCREENS excludes HUD state %u", hud);
    }
    g_hud = ctl::kInGame;
    FakeGame::put(g_mc.upd, 0xb0, uint32_t{0x1000});
    calls.clear();
    frame(g);
    CHECK(calls.empty() && info(h).why == KILN_MAP_CANVAS_WHY_SCREEN, "a suppressed HUD stays blank even on InGame");
    FakeGame::put(g_mc.upd, 0xb0, uint32_t{0});
    frame(g);
    g_passes.clear();  // PlayStateUi returns before the close mid, e.g. NoUi
    frame(g);
    CHECK(info(h).state == KILN_MAP_CANVAS_WAITING && info(h).reason[0] && info().state == KILN_MAP_CANVAS_WAITING,
          "no play HUD close this UI frame: previous draw no longer ready");
    g_passes = {true};
    frame(g);
    fake::client.local_player = 0;
    live_world = false;
    CHECK(info(h).why == KILN_MAP_CANVAS_WHY_NOT_PLAYING, "leaving a client world invalidates readiness even before a UI frame");
    calls.clear();
    frame(g);
    CHECK(calls.empty(), "a retained session counter alone cannot authorize a draw");
    live_world = true;
    fake::client = ClientNow{7, 4, 200};
    CHECK(info(h).state == KILN_MAP_CANVAS_WAITING, "still waiting before the new world's first draw");
    frame(g);
    CHECK(info(h).state == KILN_MAP_CANVAS_DRAWN && info(h).session == 4, "same canvas draws in the new world");
    g_passes = {true, false};
    frame(g);
    CHECK(info(h).state == KILN_MAP_CANVAS_DRAWN, "a later layout pass in the same frame keeps its drawing pass");
    g_passes = {false};
    frame(g);
    CHECK(info(h).why == KILN_MAP_CANVAS_WHY_NOT_DRAW_PASS, "an entire layout-only frame cannot claim a draw");
    g_passes = {true};
}

void caller_state() {
    for (bool fail : {false, true}) {
        reset();
        FakeGame g;
        KilnHandle h = 0;
        auto d = desc("State", {0, 0, 10240, 10240}, 20, 20, 50, 50);
        map_table()->canvas_create(9, &d, &h);
        fake::tick();
        if (fail) fault_at = kDraw;
        g_ui.leave_layer = fail;
        frame(g);
        CHECK(g_ui.current[4] == 21 && g_ui.current[10] == 23 && g_ui.current[13] == 24 &&
                  g_ui.current[14] == 25 && g_ui.current[1] == 1 && g_ui.current[0] == 0x42 &&
                  count("layer pop") == int(fail) && g_ui.depth() == 1,
              "restore the caller's layer, shader, texture and bindings while preserving command order (fault %d)", fail);
    }
}

void actual_submission() {
    reset();
    FakeGame g;
    KilnHandle h = 0;
    auto d = desc("Terrain", {0, 0, 10240, 10240}, 20, 20, 50, 50);
    map_table()->canvas_create(9, &d, &h);
    fake::tick();
    for (int slot : {0, 2}) {
        auto shader = g_mc.material[slot];
        g_mc.material[slot] = 0;
        frame(g);
        CHECK(drawn.empty() && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY,
              "zero terrain or fog shader cannot submit");
        g_mc.material[slot] = shader;
        drawn.clear();
    }
    for (int slot : {0, 1}) {
        auto renderer = g_ui.list[slot];
        g_ui.list[slot] = 0;
        frame(g);
        CHECK(drawn.empty() && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY,
              "no renderer or frame allocator means no draw");
        g_ui.list[slot] = renderer;
        drawn.clear();
    }
    frame(g);
    const auto before = info(h).draws;
    for (int mode = 0; mode < 4; ++mode) {
        g_ui.skip_command = mode == 0;
        g_ui.wrong_scissor = mode == 1;
        g_ui.unbound = mode == 2;
        g_ui.binding_failed = mode == 3;
        frame(g);
        CHECK(info(h).draws == before && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY,
              "a quad return without a bound command on this scissor is not terrain (mode %d)", mode);
    }
}

void detail_extent() {
    reset();
    FakeGame g;
    KilnHandle h = 0;
    auto d = desc("Detail", {0, 0, 10240, 10240}, 20, 20, 50, 50);
    map_table()->canvas_create(9, &d, &h);
    fake::tick();
    for (uint32_t n : {3u, 192u}) {
        g_mc.lod.count = n;
        const auto before = calls.size();
        fake::unreadable.insert(reinterpret_cast<uintptr_t>(&g_mc.lod.rows[7 * (n / 2)]));
        frame(g);
        fake::unreadable.clear();
        CHECK(calls.size() == before && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY,
              "readable endpoints cannot qualify an unreadable interior detail row (%u rows)", n);
        frame(g);
        CHECK(info(h).state == KILN_MAP_CANVAS_DRAWN, "a complete detail span draws (%u rows)", n);
    }
    g_mc.lod.count = 1;
    g_mc.lod.offset = 0;
    frame(g);
    CHECK(info(h).state == KILN_MAP_CANVAS_DRAWN, "fewer than two levels never dereference the detail array");
    g_mc.lod.count = UINT32_MAX;
    g_mc.lod.offset = 8;
    frame(g);
    CHECK(info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY, "a count outside the relative span cannot draw");
    g_mc.lod.count = 2;
    g_mc.lod.offset = -4;
    frame(g);
    CHECK(info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY, "the detail array cannot include its own header");
    struct { float rows[14]; int32_t offset; uint32_t count; } negative{{}, -56, 2};
    FakeGame::put(g_mc.g, kFrameDraw, reinterpret_cast<uintptr_t>(&negative.offset) - 8);
    frame(g);
    CHECK(info(h).state == KILN_MAP_CANVAS_DRAWN, "a complete backward relative array draws");
    g_mc.wire();
}

void nested_frame() {
    reset();
    FakeGame g;
    KilnHandle h = 0;
    auto d = desc("Nested", {0, 0, 100, 100}, 20, 20, 50, 50);
    map_table()->canvas_create(9, &d, &h);
    fake::tick();
    nested_hud = true;
    frame(g);
    nested_hud = false;
    CHECK(calls.empty() && info(h).state == KILN_MAP_CANVAS_WAITING,
          "an inner HUD close must not use the outer UI system or publish a draw");
    frame(g);
    CHECK(drawn.size() == 1 && info(h).state == KILN_MAP_CANVAS_DRAWN, "the next outer frame still draws");
}

void clip_transforms() {
    reset();
    FakeGame g;
    KilnHandle h = 0;
    auto d = desc("Transform", {0, 0, 100, 100}, 20, 20, 50, 50);
    map_table()->canvas_create(9, &d, &h);
    fake::tick();
    auto* ctx = g_ui.ctx.data();
    uint16_t top = 0;
    float transform[4] = {0, 0, 1, 0};
    FakeGame::put(ctx, 0x4210, uint64_t{1});
    FakeGame::put(ctx, 0x4218, uint64_t{1});
    FakeGame::put(ctx, 0x21e8, uint64_t{1});
    FakeGame::put(ctx, 0x21f0, uint64_t{1});
    frame(g);
    CHECK(!count("push"), "a nonempty transform stack needs a readable top index before ClipPush");
    FakeGame::put(ctx, 0x4208, reinterpret_cast<uintptr_t>(&top));
    frame(g);
    CHECK(!count("push"), "a transform index needs a transform table before ClipPush");
    FakeGame::put(ctx, 0x21e0, reinterpret_cast<uintptr_t>(transform));
    top = 1;
    frame(g);
    CHECK(!count("push"), "the transform index must be inside the table");
    top = 0;
    fake::unreadable.insert(reinterpret_cast<uintptr_t>(transform + 2));
    frame(g);
    fake::unreadable.clear();
    CHECK(!count("push"), "an unreadable transform cannot be passed to ClipPush");
    FakeGame::put(ctx, 0x21f0, uint64_t{0});
    frame(g);
    CHECK(!count("push"), "a transform count must fit its allocation");
    FakeGame::put(ctx, 0x21f0, uint64_t{1});
    FakeGame::put(ctx, 0x4210, uint64_t{2});
    frame(g);
    CHECK(!count("push"), "the transform stack cannot extend past its allocation");
    FakeGame::put(ctx, 0x4210, uint64_t{1});
    frame(g);
    CHECK(count("push") == 1 && info(h).state == KILN_MAP_CANVAS_DRAWN,
          "a complete transform qualifies the scope again");
    const auto call = env().call_map_canvas;
    env().call_map_canvas = [](uintptr_t fn, uintptr_t a, uintptr_t b, uintptr_t c) {
        const bool ok = fake_call(fn, a, b, c);
        if (fn == kDraw) FakeGame::put(g_ui.ctx.data(), 0x21e0, uintptr_t{0});
        return ok;
    };
    frame(g);
    env().call_map_canvas = call;
    CHECK(count("push") == 2 && count("pop") == 1 && info(h).state == KILN_MAP_CANVAS_OFF,
          "ClipPop also needs the transform to survive the draw");
}

void tile_grid() {
    reset();
    FakeGame g;
    KilnHandle h = 0;
    auto d = desc("Grid", {0, 0, 10240, 10240}, 20, 20, 50, 50);
    map_table()->canvas_create(9, &d, &h);
    fake::tick();
    for (auto [w, depth] : {std::pair{11u, 10u}, {0u, 1u}, {1u, 0u}, {65536u, 65536u}, {10u, 10u}}) {
        g_ui.grid[0] = w;
        g_ui.grid[1] = depth;
        if (w == 10) fake::unreadable.insert(reinterpret_cast<uintptr_t>(g_ui.grid + 1));
        frame(g);
        fake::unreadable.clear();
        CHECK(info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY && g_ui.grid_released && g_ui.depth() == 1,
              "an oversized, empty or unreadable tile grid takes the normal cleanup path (%u x %u)", w, depth);
    }
    g_ui.grid[0] = 20;
    g_ui.grid[1] = 5;
    frame(g);
    CHECK(info(h).state == KILN_MAP_CANVAS_DRAWN && info(h).draws == 1,
          "the measured tile capacity is a cell count, independent of aspect");
    KilnRegisters other{};
    other.rflags = 0x202;
    g_ui.grid[0] = 21;
    other.r12 = reinterpret_cast<uintptr_t>(g_ui.grid);
    if (auto mid = ctl::mid_at(kGrid)) mid(&other, nullptr);
    CHECK(other.rflags == 0x202, "the game's own map keeps its original flags");
}

void scissor_entries() {
    for (int mode = 0; mode < 4; ++mode) {
        reset();
        FakeGame g;
        KilnHandle h = 0;
        auto d = desc("Clip", {0, 0, 100, 100}, 20, 20, 50, 50);
        map_table()->canvas_create(9, &d, &h);
        fake::tick();
        if (mode == 0) g_ui.no_rect = true;  // the game can push its fallback index after allocation fails
        if (mode == 1) g_ui.wrong_index = true;
        if (mode == 2) g_ui.game_rects = 65536;  // the index is only 16 bits
        if (mode == 3) g_ui.clipped_out = true;
        frame(g);
        CHECK(drawn.empty() && info(h).state != KILN_MAP_CANVAS_DRAWN && info(h).reason[0] &&
                  g_ui.depth() == 1 && g_ui.list[11] == 1 && count("pop") == count("push"),
              "a missing, wrong, wrapped or empty scissor cannot draw (mode %d)", mode);
    }
}

void retired_scissor_storage() {
    for (bool after_draw : {false, true}) {
        reset();
        FakeGame g;
        KilnHandle h = 0;
        auto d = desc("Storage", {0, 0, 100, 100}, 20, 20, 50, 50);
        map_table()->canvas_create(9, &d, &h);
        fake::tick();
        static uintptr_t lose_at;
        lose_at = after_draw ? kDraw : kPush;
        const auto call = env().call_map_canvas;
        env().call_map_canvas = [](uintptr_t fn, uintptr_t a, uintptr_t b, uintptr_t c) {
            const bool ok = fake_call(fn, a, b, c);
            if (fn == lose_at) g_ui.list[10] = 0;  // depth still looks right, storage is gone
            return ok;
        };
        frame(g);
        env().call_map_canvas = call;
        CHECK(count("push") == 1 && !count("pop") && count("close") == 1 &&
                  info(h).state == KILN_MAP_CANVAS_OFF && drawn.size() == size_t(after_draw),
              "do not invoke ClipPop's unchecked read after losing the parent index (after draw %d)", after_draw);
    }
}

// The frame's draw limit (0.2.0-dev.33.27). The game's renderer holds 1,024 clip rectangles a frame and does not grow
// the list (map-canvas.json). ClipPush adds one and so does each of MapCanvasDraw's parts, and none is taken back before
// the next frame: a map draw costs up to 5, so a rectangle canvas 5 and a 280-unit round one (25 pieces) 125. Kiln
// leaves 128 of the list for what the game draws after the canvases.
constexpr uint64_t kListRects = 1024, kForGame = 128, kRoundCost = 125, kRectCost = 5;
constexpr uint32_t kHeldFrames = 300;  // how long the game's recent use of the list counts against the canvases

struct Limit {
    bool fresh = (reset(), true);  // before the game's fake is made
    FakeGame g;
    std::vector<KilnHandle> h;
    Limit() {
        g_ui.rect_capacity = kListRects;
        g_hud = ctl::kInGame;
        fake::logs.clear();
    }
    void add(KilnOwner owner, bool round, uint32_t flags = 0, float x = 20) {
        KilnHandle handle = 0;
        auto d = desc("Canvas", {0, 0, 100, 100}, x, 20, 280, 280, flags | (round ? KILN_MAP_CANVAS_ROUND : 0));
        CHECK(map_table()->canvas_create(owner, &d, &handle) == KILN_OK, "canvas %zu", h.size());
        h.push_back(handle);
        fake::tick();
    }
    // the next UI frame, the game's own UI having `used` rectangles in the list when the canvases' turn comes
    void next(uint64_t used) {
        calls.clear();
        drawn.clear();
        pushes.clear();
        g_ui.game_rects = used;
        frame(g);
    }
    // ... with `room` rectangles left for the canvases
    void room(uint64_t room) { next(kListRects - kForGame - room); }
    // the pieces each canvas drew, in creation order ("25 25 0")
    std::string pieces() const {
        std::string out;
        for (KilnHandle handle : h) {
            const std::string node = "kilnMapCanvas" + std::to_string(handle) + ".3";
            int n = 0;
            for (const auto& d : drawn) n += d.node == node;
            out += (out.empty() ? "" : " ") + std::to_string(n);
        }
        return out;
    }
    bool limited(size_t i) const {
        const KilnMapCanvasInfo c = info(h[i]);
        return c.state == KILN_MAP_CANVAS_WAITING && c.why == KILN_MAP_CANVAS_WHY_DRAW_LIMIT &&
               std::strstr(c.reason, "draw limit") != nullptr;
    }
    // the draw limit too, but the canvas was picked to fit whole and the list ran out part way through it
    bool cut(size_t i) const {
        const KilnMapCanvasInfo c = info(h[i]);
        return c.state == KILN_MAP_CANVAS_WAITING && c.why == KILN_MAP_CANVAS_WHY_DRAW_LIMIT && !c.draws &&
               std::strstr(c.reason, "stopped part way") && !std::strstr(c.reason, "draw limit");
    }
    bool shown(size_t i) const {
        const KilnMapCanvasInfo c = info(h[i]);
        return c.state == KILN_MAP_CANVAS_DRAWN && c.why == KILN_MAP_CANVAS_WHY_NONE && !c.reason[0];
    }
    uint64_t left() const { return g_ui.rect_capacity - g_ui.rectangles; }
    static int said() {
        int n = 0;
        for (const auto& l : fake::logs) n += l.find("draw limit") != std::string::npos;
        return n;
    }
};

void draw_limit() {
    {   // kiln#387 (comment 7950399592): eight round canvases of one owner and room for seven. The 8th answers
        // DRAW_LIMIT, a different answer from a map that is not ready, and draws nothing
        Limit t;
        for (int i = 0; i < 8; ++i) t.add(9, true);
        t.room(7 * kRoundCost);
        CHECK(t.pieces() == "25 25 25 25 25 25 25 0" && g_ui.fatal.empty() && count("open ") == 7, "seven whole, the 8th not: %s",
              t.pieces().c_str());
        const KilnMapCanvasInfo c = info(t.h[7]);
        CHECK(c.state == KILN_MAP_CANVAS_WAITING && c.why == KILN_MAP_CANVAS_WHY_DRAW_LIMIT && c.draws == 0 &&
                  std::strstr(c.reason, "draw limit") != nullptr,
              "the 8th: state %u why %u \"%s\"", c.state, c.why, c.reason);
        for (int i = 0; i < 7; ++i) CHECK(t.shown(i), "canvas %d is drawn", i);
    }
    {   // the player's case: round canvases past the limit. The last one that would only partly fit draws nothing.
        Limit t;
        for (int i = 0; i < 8; ++i) t.add(9, true);
        t.next(64);  // room 832: six of 125
        CHECK(t.pieces() == "25 25 25 25 25 25 0 0" && g_ui.fatal.empty(), "six whole canvases, none in part: %s %s",
              t.pieces().c_str(), g_ui.fatal.c_str());
        CHECK(count("open ") == 6 && count("push") == 150 && count("pop") == 150 && g_ui.depth() == 1 &&
                  g_ui.list[11] == 1,
              "a canvas left out opens no scope and pushes nothing");
        CHECK(t.shown(5) && t.limited(6) && t.limited(7) && info(t.h[6]).draws == 0 && info().draws == 6,
              "the drawn ones are DRAWN, the others say the frame's draw limit (\"%s\")", info(t.h[6]).reason);
        CHECK(t.left() >= kForGame, "the game keeps %llu rectangles", static_cast<unsigned long long>(t.left()));
        CHECK(info().state == KILN_MAP_CANVAS_DRAWN, "canvas 0: drawing");
        bool same = true;
        for (int i = 0; i < 20; ++i) t.next(64), same = same && t.pieces() == "25 25 25 25 25 25 0 0";
        CHECK(same, "the same canvases are left out every frame");
        CHECK(Limit::said() == 1, "one kiln.log line, not one a frame (%d)", Limit::said());
    }
    {   // exactly at the limit, and one rectangle past it
        Limit t;
        for (int i = 0; i < 2; ++i) t.add(9, true);
        t.room(2 * kRoundCost);
        CHECK(t.pieces() == "25 25" && t.shown(1) && t.left() >= kForGame && Limit::said() == 0,
              "room for exactly both: both, nothing logged (%s)", t.pieces().c_str());
        t.room(2 * kRoundCost - 1);
        CHECK(t.pieces() == "25 0" && t.limited(1), "one rectangle short: the second is left out whole (%s)",
              t.pieces().c_str());
    }
    {
        Limit t;
        for (int i = 0; i < 4; ++i) t.add(9, false);
        t.room(3 * kRectCost);
        CHECK(t.pieces() == "1 1 1 0" && t.limited(3) && t.left() >= kForGame, "three rectangles fit, the fourth not (%s)",
              t.pieces().c_str());
    }
    {   // the game's share: a canvas that fits the list but not beside the game's later UI is not drawn
        Limit t;
        t.add(9, false);
        t.next(kListRects - kForGame - kRectCost + 1);
        CHECK(t.pieces() == "0" && t.limited(0) && t.left() >= kForGame + kRectCost - 1,
              "%llu free is not enough for a canvas: the game's %llu stay",
              static_cast<unsigned long long>(t.left()), static_cast<unsigned long long>(kForGame));
        CHECK(info().state == KILN_MAP_CANVAS_WAITING, "canvas 0: nothing drawn");
        Limit u;
        u.add(9, false);
        u.next(kListRects);
        CHECK(u.pieces() == "0" && u.limited(0) && g_ui.fatal.empty(), "a full list: nothing pushed");
    }
    {   // rectangles and round ones mixed: each is asked in turn, and a smaller one after a big one still fits
        Limit t;
        t.add(9, false), t.add(9, true), t.add(9, false), t.add(9, false), t.add(9, false);
        t.room(3 * kRectCost + kRoundCost);
        CHECK(t.pieces() == "1 25 1 1 0" && t.limited(4) && t.left() >= kForGame, "mixed: %s", t.pieces().c_str());
        Limit u;
        u.add(9, true), u.add(9, false), u.add(9, false);
        u.room(2 * kRectCost);
        CHECK(u.pieces() == "0 1 1" && u.limited(0), "the big one is passed over, the small ones after it draw (%s)",
              u.pieces().c_str());
    }
    {   // two mods: a mod's many canvases do not push out another mod's only one, made last
        Limit t;
        for (int i = 0; i < 8; ++i) t.add(9, true);
        t.add(10, true);
        t.next(64);
        CHECK(t.pieces() == "25 25 25 25 25 0 0 0 25" && t.shown(8) && t.limited(5), "each mod's first, then each mod's second: %s",
              t.pieces().c_str());
        CHECK(drawn.size() == 150 && drawn.front().node == "kilnMapCanvas" + std::to_string(t.h[0]) + ".3" &&
                  drawn.back().node == "kilnMapCanvas" + std::to_string(t.h[8]) + ".3",
              "drawn in creation order, as before (what overlaps what is unchanged)");
    }
    {   // canvases that are not drawn anyway take no room; a freed canvas's room is used at once
        Limit t;
        t.add(9, true, KILN_MAP_CANVAS_HIDDEN);
        t.add(9, true, 0, 5000);  // outside the UI canvas
        for (int i = 0; i < 7; ++i) t.add(9, true);
        t.next(64);
        CHECK(t.pieces() == "0 0 25 25 25 25 25 25 0" && t.limited(8) && info(t.h[0]).why == KILN_MAP_CANVAS_WHY_HIDDEN &&
                  info(t.h[1]).why == KILN_MAP_CANVAS_WHY_OFF_SCREEN,
              "hidden and off-screen ones take none: %s", t.pieces().c_str());
        CHECK(map_table()->canvas_destroy(t.h[2]) == KILN_OK, "destroy a drawn one");
        t.next(64);
        CHECK(t.pieces() == "0 0 0 25 25 25 25 25 25" && t.shown(8), "the next one draws in the next frame: %s",
              t.pieces().c_str());
    }
    {   // a canvas at the edge of the room does not blink when the game's own use of the list moves
        Limit t;
        for (int i = 0; i < 7; ++i) t.add(9, true);
        t.next(64);
        CHECK(t.pieces() == "25 25 25 25 25 25 0", "six");
        t.next(200);  // a HUD line more: room 696
        CHECK(t.pieces() == "25 25 25 25 25 0 0" && t.limited(5), "the game needs more: taken at once (%s)",
              t.pieces().c_str());
        bool held = true;
        for (uint32_t i = 1; i < kHeldFrames; ++i)
            t.next(i % 2 ? 64 : 80), held = held && t.pieces() == "25 25 25 25 25 0 0";
        CHECK(held, "a use that comes and goes does not bring it back and forth (%s)", t.pieces().c_str());
        t.next(64);
        CHECK(t.pieces() == "25 25 25 25 25 25 0", "after %u quiet frames it is back (%s)", kHeldFrames,
              t.pieces().c_str());
        // one high frame ages out to what the HUD really used since, not to the dip the last frame happens to be
        Limit d;
        for (int i = 0; i < 7; ++i) d.add(9, true);
        d.next(400);
        CHECK(d.pieces() == "25 25 25 0 0 0 0", "one high frame: three (%s)", d.pieces().c_str());
        for (uint32_t i = 1; i <= kHeldFrames; ++i) d.next(i % 2 ? 200 : 64);  // the last one is a dip
        bool steady = d.pieces() == "25 25 25 25 25 0 0";
        for (uint32_t i = 1; i <= 2 * kHeldFrames; ++i)
            d.next(i % 2 ? 200 : 64), steady = steady && d.pieces() == "25 25 25 25 25 0 0";
        CHECK(steady, "then five in every frame, no blink at the dips (%s)", d.pieces().c_str());
        // another HUD screen is another use of the list: nothing is held over from a menu that closed
        Limit u;
        for (int i = 0; i < 7; ++i) u.add(9, true, KILN_MAP_CANVAS_ALL_SCREENS);
        u.next(64);
        g_hud = ctl::kMenu;
        u.next(200);
        CHECK(u.pieces() == "25 25 25 25 25 0 0", "with the menu open: five (%s)", u.pieces().c_str());
        g_hud = ctl::kInGame;
        u.next(64);
        CHECK(u.pieces() == "25 25 25 25 25 25 0", "closed: six again at once (%s)", u.pieces().c_str());
    }
    {   // a usual HUD: three round maps of three mods draw as before, also beside a menu's 500 rectangles
        Limit t;
        for (KilnOwner owner : {9, 10, 11}) t.add(owner, true, KILN_MAP_CANVAS_ALL_SCREENS);
        t.next(64);
        const auto plain = pushes;
        CHECK(t.pieces() == "25 25 25" && plain.size() == 75 && Limit::said() == 0, "three maps whole: %s",
              t.pieces().c_str());
        g_hud = ctl::kMenu;
        t.next(kListRects - kForGame - 3 * kRoundCost);
        CHECK(t.pieces() == "25 25 25" && pushes == plain, "the same pieces in the same order beside a full menu: %s",
              t.pieces().c_str());
        g_hud = ctl::kInGame;
    }
    {   // a canvas that is resized: it takes the room of its size now, in place of its old one, and keeps its turn
        Limit t;
        for (KilnOwner owner : {9, 10}) t.add(owner, true);
        t.room(kRoundCost + 25);
        CHECK(t.pieces() == "25 0", "the first fits: %s", t.pieces().c_str());
        auto small = desc("Canvas", {0, 0, 100, 100}, 20, 20, 20, 20, KILN_MAP_CANVAS_ROUND);  // 5 pieces, 25 rectangles
        CHECK(map_table()->canvas_update(t.h[1], &small) == KILN_OK, "the second gets smaller");
        t.room(kRoundCost + 25);
        CHECK(t.pieces() == "25 5" && t.shown(1), "it fits beside the first at once, and its reason is gone: %s",
              t.pieces().c_str());
        auto big = desc("Canvas", {0, 0, 100, 100}, 20, 20, 280, 280, KILN_MAP_CANVAS_ROUND);
        CHECK(map_table()->canvas_update(t.h[1], &big) == KILN_OK, "and bigger again");
        bool same = true;
        for (int i = 0; i < 20; ++i) t.room(kRoundCost + 25), same = same && t.pieces() == "25 0" && t.limited(1);
        CHECK(same, "the first keeps its place every frame: %s", t.pieces().c_str());
    }
    {   // the world ends between two canvases: that is the reason of the ones after it, not the limit
        Limit t;
        for (int i = 0; i < 7; ++i) t.add(9, true);
        end_world_after = 25;
        t.next(64);
        end_world_after = 0;
        const KilnMapCanvasInfo c = info(t.h[6]);
        CHECK(drawn.size() == 25 && c.why == KILN_MAP_CANVAS_WHY_NO_FRAME && !std::strstr(c.reason, "draw limit") &&
                  c.reason[0],
              "%zu draws, then: %u \"%s\"", drawn.size(), c.why, c.reason);
    }
    {   // a later pass that records no draws keeps the frame's answer, also when nothing fitted
        Limit t;
        for (int i = 0; i < 7; ++i) t.add(9, true);
        g_passes = {true, false};
        t.next(64);
        CHECK(t.shown(0) && t.limited(6), "after a layout pass: %u \"%s\"", info(t.h[6]).why, info(t.h[6]).reason);
        t.next(kListRects);
        CHECK(t.limited(0) && t.limited(6) && info().state == KILN_MAP_CANVAS_WAITING, "nothing fitted: %u \"%s\"",
              info(t.h[0]).why, info(t.h[0]).reason);
        g_passes = {true};
    }
    {   // a map draw that takes more than measured: the canvas runs out part way, and does not call itself drawn
        Limit t;
        t.add(9, true);
        g_ui.parts = 10;
        t.room(kRoundCost);
        const auto lines = [] {
            int n = 0;
            for (const auto& l : fake::logs) n += l.find("stopped part way") != std::string::npos;
            return n;
        };
        CHECK(drawn.size() == 23 && t.cut(0) && g_ui.fatal.empty() && g_ui.depth() == 1 && g_ui.list[11] == 1,
              "stopped where the list ran out, and said (%zu pieces) %s \"%s\"", drawn.size(), g_ui.fatal.c_str(),
              info(t.h[0]).reason);
        t.room(kRoundCost);
        CHECK(t.cut(0) && lines() == 1 && Limit::said() == 0, "one kiln.log line for it (%d)", lines());
    }
    {   // ... and the canvas after it finds the list full: the draw limit for it, not the world map
        Limit t;
        t.add(9, true);
        t.add(9, false);
        g_ui.parts = 10;
        t.room(150);  // both fit by the count of five a draw; the first takes 275 of the 278 left
        CHECK(t.pieces() == "25 0" && t.shown(0) && t.limited(1), "%s, then \"%s\"", t.pieces().c_str(),
              info(t.h[1]).reason);
    }
    {   // ... and the one after it, which finds the list full before its first piece, is not "map not ready" either
        Limit t;
        t.add(9, true);
        t.add(9, false);
        g_ui.parts = 10;
        t.room(kRoundCost + kRectCost + 6);  // with the game's share: 24 pieces of 11 to the last rectangle
        CHECK(t.cut(0) && t.limited(1) && t.pieces().ends_with(" 0") && g_ui.fatal.empty() && g_ui.depth() == 1 &&
                  g_ui.list[11] == 1,
              "the next canvas: %s, why %u", t.pieces().c_str(), info(t.h[1]).why);
    }
    reset();
}

// ClipPush stores into three game slices without testing their storage (clips 0x11f2ad7, scissor rectangles
// 0x11f35de, scissor indices 0x11f3643), and a full clip or index slice without a change function is the game's fatal
// error, whose 0x8a75f0 never returns (r4-append-sites.log). Push only when every append has storage or can grow,
// including MapCanvasDraw's own parts above Kiln's clip (0xd20ab0 -> 0xd21440, round 5): one more clip and index at a
// time and four more rectangles.
void append_storage() {
    const char* what[] = {"full clips without growth", "full indices without growth", "rectangles without storage",
                          "clips above capacity", "an unmapped clip slot", "an unmapped index slot",
                          "rectangles above capacity", "an unmapped rectangle slot",
                          "clips with room for Kiln's push only", "indices with room for Kiln's push only",
                          "an unmapped clip slot for the map draw's part", "an unmapped index slot for its part",
                          "rectangles one short of the map draw's parts",
                          "an unmapped rectangle slot for its last part",
                          "a full rectangle list with a grow function (the game's does not grow)"};
    for (int mode = 0; mode < 15; ++mode) {
        reset();
        FakeGame g;
        KilnHandle h = 0;
        auto d = desc("Append", {0, 0, 100, 100}, 20, 20, 50, 50);
        map_table()->canvas_create(9, &d, &h);
        fake::tick();
        uint8_t* ctx = g_ui.ctx.data();
        if (mode == 0) FakeGame::put(ctx, kDepth + 8, uint64_t{1});
        if (mode == 1) g_ui.list[12] = 1;
        if (mode == 2) g_ui.rect_data = 0;
        if (mode == 3) FakeGame::put(ctx, kDepth + 8, uint64_t{0}), FakeGame::put(ctx, kDepth + 16, kChange);
        if (mode == 4) fake::unreadable = {reinterpret_cast<uintptr_t>(g_ui.child) + 4};
        if (mode == 5) fake::unreadable = {reinterpret_cast<uintptr_t>(&g_ui.indices[1])};
        if (mode == 6) g_ui.rect_capacity = 0, g_ui.rect_change = kChange;
        if (mode == 7) fake::unreadable = {reinterpret_cast<uintptr_t>(&g_ui.rect_store[1]) + 8};
        if (mode == 8) FakeGame::put(ctx, kDepth + 8, uint64_t{2});
        if (mode == 9) g_ui.list[12] = 2;
        if (mode == 10) fake::unreadable = {reinterpret_cast<uintptr_t>(g_ui.nested) + 4};
        if (mode == 11) fake::unreadable = {reinterpret_cast<uintptr_t>(&g_ui.indices[2])};
        if (mode == 12) g_ui.rect_capacity = g_ui.rectangles + 4;
        if (mode == 13) fake::unreadable = {reinterpret_cast<uintptr_t>(&g_ui.rect_store[5]) + 8};
        if (mode == 14) g_ui.rect_capacity = 1;
        frame(g);
        fake::unreadable.clear();
        // too little room in the rectangle list (12, 14) is the frame's draw limit; a list Kiln cannot use is not
        const uint32_t why = mode == 12 || mode == 14 ? KILN_MAP_CANVAS_WHY_DRAW_LIMIT : KILN_MAP_CANVAS_WHY_MAP_NOT_READY;
        CHECK(g_ui.fatal.empty() && !count("push") && drawn.empty() && info(h).state == KILN_MAP_CANVAS_WAITING &&
                  info(h).why == why && g_ui.depth() == 1 && g_ui.list[11] == 1,
              "no ClipPush into %s (%u, %s)", what[mode], info(h).why, g_ui.fatal.c_str());
    }
    // A full clip or index slice with a change function grows, and the canvas draws. So does a fixed one with room for
    // exactly Kiln's and the map draw's own appends, and a rectangle list with that room and the game's share.
    for (int which : {0, 1, 3, 4}) {
        reset();
        FakeGame g;
        KilnHandle h = 0;
        auto d = desc("Grow", {0, 0, 100, 100}, 20, 20, 50, 50);
        map_table()->canvas_create(9, &d, &h);
        fake::tick();
        if (which == 0) FakeGame::put(g_ui.ctx.data(), kDepth + 8, uint64_t{1}), FakeGame::put(g_ui.ctx.data(), kDepth + 16, kChange);
        if (which == 1) g_ui.list[12] = 1, g_ui.list[13] = kChange;
        if (which == 3) g_ui.rect_capacity = g_ui.rectangles + 5 + 128;
        if (which == 4) {
            FakeGame::put(g_ui.ctx.data(), kDepth + 8, uint64_t{2});
            FakeGame::put(g_ui.ctx.data(), kDepth + 16, kChange);
            g_ui.list[12] = 2, g_ui.list[13] = kChange;
        }
        frame(g);
        CHECK(g_ui.fatal.empty() && drawn.size() == 1 && info(h).state == KILN_MAP_CANVAS_DRAWN && count("pop") == 1 &&
                  g_ui.depth() == 1 && g_ui.list[11] == 1,
              "a full slice with a change function still grows and draws (slice %d: %s)", which, g_ui.fatal.c_str());
    }
}

// MapCanvasDraw pushes one sub-layer at a time onto the context's 16-bit layer slice (0x11f3750 -> 0x9405a0): a full
// slice without a change function is the same fatal error, and the store has no test (round 5). Draw only when the
// next entry has storage or the slice can grow; ClipPush and ClipPop stay balanced.
void sub_layer_storage() {
    const char* what[] = {"a full layer slice without growth", "an unmapped layer slot", "no layer storage"};
    for (int mode = 0; mode < 4; ++mode) {
        reset();
        FakeGame g;
        KilnHandle h = 0;
        auto d = desc("Layers", {0, 0, 100, 100}, 20, 20, 50, 50);
        map_table()->canvas_create(9, &d, &h);
        fake::tick();
        uint8_t* ctx = g_ui.ctx.data();
        FakeGame::put(ctx, 0x20, uint64_t{1});
        g_ui.layers[0] = 0x41;
        if (mode == 0) FakeGame::put(ctx, 0x28, uint64_t{1});
        if (mode == 1) fake::unreadable = {reinterpret_cast<uintptr_t>(&g_ui.layers[1])};
        if (mode == 2) FakeGame::put(ctx, 0x18, uintptr_t{0});
        if (mode == 3) FakeGame::put(ctx, 0x28, uint64_t{1}), FakeGame::put(ctx, 0x30, kChange);
        frame(g);
        fake::unreadable.clear();
        if (mode < 3) {
            CHECK(g_ui.fatal.empty() && count("push") == 1 && count("pop") == 1 && drawn.empty() &&
                      info(h).state == KILN_MAP_CANVAS_WAITING && info(h).why == KILN_MAP_CANVAS_WHY_MAP_NOT_READY &&
                      g_ui.depth() == 1 && g_ui.current[0] == 0x42,
                  "no MapCanvasDraw onto %s (%s)", what[mode], g_ui.fatal.c_str());
        } else {
            uint64_t n = 0;
            std::memcpy(&n, ctx + 0x20, sizeof n);
            CHECK(g_ui.fatal.empty() && drawn.size() == 1 && info(h).state == KILN_MAP_CANVAS_DRAWN && n == 1 &&
                      g_ui.current[0] == 0x42,
                  "a full layer slice with a change function still grows and draws (%s)", g_ui.fatal.c_str());
        }
    }
}

// After ClipPop the game's common update reads the clip now on top from the clip slice's current storage (0x12085c5).
void prior_clip_storage() {
    reset();
    FakeGame g;
    KilnHandle h = 0;
    auto d = desc("Prior", {0, 0, 100, 100}, 20, 20, 50, 50);
    map_table()->canvas_create(9, &d, &h);
    fake::tick();
    const auto call = env().call_map_canvas;
    env().call_map_canvas = [](uintptr_t fn, uintptr_t a, uintptr_t b, uintptr_t c) {
        const bool ok = fake_call(fn, a, b, c);
        if (fn == kDraw) FakeGame::put(g_ui.ctx.data(), kDepth - 8, uintptr_t{0});  // depths intact, storage gone
        return ok;
    };
    frame(g);
    env().call_map_canvas = call;
    CHECK(g_ui.fatal.empty() && count("push") == 1 && !count("pop") && count("close") == 1 &&
              info(h).state == KILN_MAP_CANVAS_OFF,
          "do not call ClipPop when the clip its common update reads is gone (%s)", g_ui.fatal.c_str());
}

// A base near the top of the address space plus an index wraps to a low address before the guarded read. Such a
// base is never a game pointer: refuse it rather than read what the wrapped address holds.
bool g_wrapped = false;
bool (*g_read_before)(void*, uintptr_t, size_t) = nullptr;
void watch_wraps(bool on) {
    if (!on) {
        env().read = g_read_before;
        return;
    }
    g_wrapped = false;
    g_read_before = env().read;
    env().read = [](void* dst, uintptr_t src, size_t n) {
        if (src < 0x10000 || n > UINTPTR_MAX - src) {
            g_wrapped = true;
            return false;
        }
        if (src >= (uintptr_t{1} << 47)) return false;  // not a user address: unreadable on the client too
        return g_read_before(dst, src, n);
    };
}
void address_wrap() {
    const char* what[] = {"the window stack", "the parent clip", "the pushed clip", "the stranded sub-layer"};
    for (int mode = 0; mode < 4; ++mode) {
        reset();
        FakeGame g;
        KilnHandle h = 0;
        auto d = desc("Wrap", {0, 0, 100, 100}, 20, 20, 50, 50);
        map_table()->canvas_create(9, &d, &h);
        fake::tick();
        uint8_t* ctx = g_ui.ctx.data();
        static int s_mode;
        s_mode = mode;
        if (mode == 0) {
            FakeGame::put(ctx, 0x4698, uint64_t{2});
            FakeGame::put(ctx, 0x4690, uintptr_t{0x10} - 24);  // + (2 - 1) * 24 wraps to 0x10
        }
        if (mode == 1) {
            FakeGame::put(ctx, kDepth, int64_t{3});
            FakeGame::put(ctx, kDepth + 8, uint64_t{3});
            FakeGame::put(ctx, kDepth - 8, uintptr_t{0x10} - 32);  // + (3 - 1) * 16 wraps to 0x10
        }
        if (mode == 3) {
            FakeGame::put(ctx, 0x20, uint64_t{1});
            g_ui.layers[0] = 0x41;
            g_ui.leave_layer = true;
        }
        const auto call = env().call_map_canvas;
        env().call_map_canvas = [](uintptr_t fn, uintptr_t a, uintptr_t b, uintptr_t c) {
            const bool ok = fake_call(fn, a, b, c);
            if (s_mode == 2 && fn == kPush)  // the clip slice moved: + 1 * 16 wraps to 0x8
                FakeGame::put(g_ui.ctx.data(), kDepth - 8, uintptr_t{0x8} - 16);
            if (s_mode == 3 && fn == kDraw)  // the sub-layer entries: + 1 * 2 wraps to 1
                FakeGame::put(g_ui.ctx.data(), 0x18, UINTPTR_MAX);
            return ok;
        };
        watch_wraps(true);
        frame(g);
        watch_wraps(false);
        env().call_map_canvas = call;
        CHECK(!g_wrapped && drawn.empty() == (mode < 3) && info(h).state != KILN_MAP_CANVAS_DRAWN,
              "no guarded read through a wrapped address (%s)", what[mode]);
    }
}

void clip_failures() {
    reset();
    FakeGame g;
    KilnHandle h = 0;
    auto d = desc("Clip", {0, 0, 100, 100}, 20, 20, 50, 50);
    map_table()->canvas_create(9, &d, &h);
    fake::tick();
    FakeGame::put(g_ui.ctx.data(), kDepth, int64_t{0});
    frame(g);
    CHECK(!count("push") && drawn.empty() && info(h).state != KILN_MAP_CANVAS_DRAWN,
          "ClipPush(intersect) requires an existing parent clip");
    FakeGame::put(g_ui.ctx.data(), kDepth, int64_t{1});
    g_ui.list[11] = 0;
    frame(g);
    CHECK(!count("push") && drawn.empty(), "ClipPop requires a parent scissor index");
    g_ui.list[11] = 1;
    g_ui.indices[0] = 1;
    frame(g);
    CHECK(!count("push") && drawn.empty(), "the parent's scissor must name an existing rectangle");
    g_ui.indices[0] = 0;
    g_ui.partial = true;
    frame(g);
    CHECK(count("push") == 1 && !count("pop") && drawn.empty() && info(h).state == KILN_MAP_CANVAS_OFF,
          "a partial push never draws or pops the caller's scissor");
    reset();
    map_table()->canvas_create(9, &d, &h);
    fake::tick();
    const auto write = env().write;
    env().write = [](uintptr_t dst, const void* src, size_t n) {
        if (n == sizeof kStale && !std::memcmp(src, kStale, n)) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    };
    frame(g);
    env().write = write;
    CHECK(info(h).state == KILN_MAP_CANVAS_OFF && count("close") == 1, "failed rectangle restore cannot publish DRAWN");
}

void run() {
    install();
    arithmetic();
    table_and_plan();
    draws();
    round_canvas();
    when_not_drawn();
    readiness_and_passes();
    faults_and_owners();
    pan();
    focus_and_glide();
    caller_state();
    actual_submission();
    tile_grid();
    clip_transforms();
    nested_frame();
    detail_extent();
    scissor_entries();
    draw_limit();
    clip_failures();
    retired_scissor_storage();
    append_storage();
    sub_layer_storage();
    prior_clip_storage();
    address_wrap();
    mid_frame_switch();
    skipped_hud();
    world_publication();
    pan_world_lifetime();
    pan_changed_during_read();
    pan_rollback();
    canvas_off_race();
    shared_install_gate();
    owner_race();
    reserved_fields();
    turned();
    reset();
}
}  // namespace cnv
