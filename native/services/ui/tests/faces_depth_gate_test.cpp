// SPDX-License-Identifier: MIT
// faces_depth.cpp's two links over a real GameFunctionsCore, with fake game memory and fake game calls.
// What it checks:
//  - The depth command written in PassRecord's link is taken and cancelled in CmdExecute's; the game's own commands
//    still run.
//  - The CmdExecute gate (cmd_window.h).
//  - The executor link's idle drop and its re-subscribe before the next write.
//  - A world stop between a record and its execute (S1 of the 1B review).
//  - A stream the game never executes.
//  - A retiring owner, and a failed write.
//  - Two threads changing the link at once (N1).
//  - World captures (0.2.0-dev.33.x): the colour is declared with its own kind and use and copied at Kiln's command,
//    after the game's commands before the upscaler pass and before those after it (the HUD's); depth and colour share
//    one command; a frame without an upscaler pass or with a colour the copy does not read refuses the capture; the
//    feature's layout check; a fault in the copy stops the tap and turns world captures off.
// Host only (ASan/UBSan): the guarded reads are plain reads here (stubs/windows.h). PassRecord and CmdExecute are driven
// with invoke_for_test (the subscribers without the game's code). CmdExecute's fake stands in for the game's executor.
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <map>
#include <set>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#include "services/game_functions_core.h"

#include "../faces_depth.cpp"
#include "gf_lookup_count.h"

// ---- kiln-ui's globals and faces.cpp's side, as faces_depth.cpp uses them ----
namespace fdt {
int g_error_logs = 0;
std::vector<uint32_t> g_copies;  // the seq of each depth copy recorded (faces.cpp copy_depth)
kfaces::DepthFrame g_last_frame{};
// render_texture.cpp's side (defined after the game below)
bool g_want_world = false;
bool g_world_faults = false;
struct WorldCall {
    size_t ran_before = 0;  // the game's commands run when the copy was recorded
    kui::rtex::WorldSource src;
};
std::vector<WorldCall> g_world;
std::vector<std::string> g_no_source;
struct SourceState {
    int calls = 0;
    bool feature = false, ok = false;
    std::string why;
} g_source;
}  // namespace fdt
namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
void logf(int level, const char*, ...) {
    if (level == KILN_LOG_ERROR) ++fdt::g_error_logs;
}
namespace faces {
bool copy_depth(VkCommandBuffer, VkImageView view, const kfaces::DepthFrame& frame, uint32_t seq) {
    if (reinterpret_cast<uintptr_t>(view) != 0xD00D) return false;
    fdt::g_copies.push_back(seq);
    fdt::g_last_frame = frame;
    return true;
}
void depth_changed() {}
}  // namespace faces
}  // namespace kui

namespace fdt {

namespace gf = kiln::gate::functions;

int g_fail = 0, g_checks = 0;
void check(bool ok, const char* what) {
    ++g_checks;
    if (!ok) {
        ++g_fail;
        std::printf("FAIL %s\n", what);
    }
}

constexpr KilnOwner kOwner = 77;

// ---- the gf core's host side ----
struct HookLog {
    std::map<std::string, uintptr_t> symbols;
    std::set<std::string> features;
    std::set<KilnOwner> dead;  // owners kiln-core has marked retiring (their links not yet removed)
    KilnHandle next = 500;
};
kiln::gate::GameFunctionsEnv make_env(HookLog* log) {
    kiln::gate::GameFunctionsEnv e{};
    e.side = KILN_SIDE_CLIENT;
    e.image_base = 0x140000000ull;
    e.image_size = 0x10000000ull;
    e.ctx = log;
    e.resolve_symbol = [](void* ctx, std::string_view name, uintptr_t* out) -> bool {
        auto* l = static_cast<HookLog*>(ctx);
        const auto it = l->symbols.find(std::string(name));
        if (it == l->symbols.end()) return false;
        *out = it->second;
        return true;
    };
    e.feature_on = [](void* ctx, std::string_view cap) -> bool {
        return static_cast<HookLog*>(ctx)->features.count(std::string(cap)) != 0;
    };
    e.owner_alive = [](void* ctx, KilnOwner o) -> bool { return o == 0 || static_cast<HookLog*>(ctx)->dead.count(o) == 0; };
    e.owner_name = [](void*, KilnOwner o) -> std::string { return "owner:" + std::to_string(o); };
    e.owner_is_advanced_mod = [](void*, KilnOwner) -> bool { return false; };
    e.install_entry_hook = [](void* ctx, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*,
                              KilnHandle* out) -> KilnResult {
        if (out) *out = static_cast<HookLog*>(ctx)->next++;
        return KILN_OK;
    };
    e.install_tap_hook = [](void* ctx, uint32_t, uint32_t, uintptr_t, bool, KilnMidFn, void*, KilnHandle* out) -> KilnResult {
        if (out) *out = static_cast<HookLog*>(ctx)->next++;
        return KILN_OK;
    };
    e.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user, volatile const bool*) -> bool {
        fn(call, user);
        return true;
    };
    return e;
}

// ---- kiln-core's API for start(): sigdb's constants and the feature ----
std::map<std::string, int64_t> g_consts = {
    {"upscale/client.in.depth", 0x20},       {"upscale/client.in.render", 0x70},      {"upscale/client.in.near", 0x90},
    {"upscale/client.in.far", 0x94},         {"upscale/client.fsr.input_kind", 7},    {"upscale/client.fsr.input_use", 0x8490},
    {"upscale/client.flush.mask_lo", 0xffffffffll}, {"upscale/client.flush.mask_hi", 7}, {"upscale/client.chunk.write", 0x08},
    {"upscale/client.chunk.end", 0x10},      {"upscale/client.chunk.count", 0x18},    {"upscale/client.cmd.type_at", 2},
    {"upscale/client.cmd.last", 0x30},       {"upscale/client.ctx.writer", 0x10},     {"upscale/client.writer.chunk", 0x28},
    {"upscale/client.tex.view", 0x38},       {"upscale/client.tex.width", 0x10},      {"upscale/client.tex.height", 0x14},
    {"upscale/client.tex.format", 0x21},     {"upscale/client.in.color", 0x10},       {"upscale/client.fsr.color_kind", 7},
    {"upscale/client.fsr.color_use", 0x8490}};
std::set<std::string> g_features = {"ui.world_faces.depth", "render.capture_world"};
KilnResult KILN_CALL fake_constant(KilnStr n, int64_t* out) {
    const auto it = g_consts.find(std::string(n.ptr, n.len));
    if (it == g_consts.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
bool KILN_CALL fake_feature(KilnStr n) { return g_features.count(std::string(n.ptr, n.len)) != 0; }

// ---- the game's memory: the pass context, its writer, the command chunks, the upscaler inputs, the depth texture ----
template <class T>
void put(uint8_t* b, size_t off, T v) {
    std::memcpy(b + off, &v, sizeof v);
}
template <class T>
T get(const uint8_t* b, size_t off) {
    T v{};
    std::memcpy(&v, b + off, sizeof v);
    return v;
}
struct Chunk {
    alignas(16) uint8_t head[0x40]{};  // next +0, write +8, end +0x10, count +0x18
    alignas(16) uint8_t data[0x200]{};
};
struct Game {
    alignas(16) uint8_t ctx[0x40]{};
    alignas(16) uint8_t writer[0x40]{};  // allocator +0, current chunk +0x28
    std::deque<Chunk> chunks;            // stable addresses
    alignas(16) uint8_t state[8]{};
    alignas(16) uint8_t input[0x100]{};
    alignas(16) uint8_t tex[0x80]{};
    alignas(16) uint8_t color[0x80]{};  // the colour input's texture (its handle starts 0xC0)
    alignas(16) uint8_t allocator[8]{};
    bool alloc_fails = false;
    uint32_t declares = 0, flushes = 0;
    std::vector<std::pair<uint8_t, uint8_t>> declared;  // (the handle's first byte, the kind) of each DeclareUse
    std::vector<uint64_t> declared_use;
    uint64_t flush_mask = 0;
    std::vector<uint8_t> game_ran;  // the types of the commands the game's executor ran
};
Game g_game;

Chunk* new_chunk(size_t room) {
    Chunk& c = g_game.chunks.emplace_back();
    put<uint8_t*>(c.head, 0x08, c.data);
    put<uint8_t*>(c.head, 0x10, c.data + room);
    return &c;
}
// A frame's command list: a fresh chunk as the writer's current one (room: how many bytes fit).
Chunk* begin_frame(size_t room = sizeof(Chunk::data)) {
    Chunk* c = new_chunk(room);
    put<uint8_t*>(g_game.writer, 0x28, c->head);
    return c;
}
// One of the game's own commands (16 bytes, its type at +2) into the writer's current chunk.
void game_cmd(uint8_t type) {
    uint8_t* chunk = get<uint8_t*>(g_game.writer, 0x28);
    uint8_t* wp = get<uint8_t*>(chunk, 0x08);
    uint8_t cmd[16]{};
    put<uint16_t>(cmd, 0, 16);
    cmd[2] = type;
    std::memcpy(wp, cmd, sizeof cmd);
    put<uint8_t*>(chunk, 0x08, wp + sizeof cmd);
    put<uint64_t>(chunk, 0x18, get<uint64_t>(chunk, 0x18) + 1);
}
const KilnGateFunctionsApi* g_gf = nullptr;
// kiln.gate.functions for depth_gf_api()'s fallback (bind_from); the table is bound throughout, so it is never asked
const void* KILN_CALL fake_service(KilnStr n, uint32_t) {
    if (std::string_view(n.ptr, n.len) != KILN_GATE_FUNCTIONS_SERVICE) return nullptr;
    kiln_test::note_gf_lookup();
    return g_gf;
}
// PassRecord on the game's render thread: the game's command before the upscaler pass, the pass (Kiln's link runs
// after it), the game's command after it.
Chunk* record_frame() {
    Chunk* first = begin_frame();
    game_cmd(0x05);
    gf::render::passRecord::invoke_for_test(g_gf, g_game.ctx, g_game.state, g_game.input);
    game_cmd(0x06);
    return first;
}
// The game's executor over one frame's chunks (following each chunk's next pointer).
void execute(Chunk* first) {
    for (uint8_t* chunk = first->head; chunk; chunk = get<uint8_t*>(chunk, 0)) {
        Chunk* c = nullptr;
        for (auto& k : g_game.chunks)
            if (k.head == chunk) c = &k;
        uint8_t* end = get<uint8_t*>(chunk, 0x08);
        for (uint8_t* cmd = c->data; cmd < end; cmd += get<uint16_t>(cmd, 0))
            gf::render::cmdExecute::invoke_for_test(g_gf, g_game.state, nullptr, reinterpret_cast<void*>(0xCB), cmd);
    }
}
uint32_t kiln_cmds(Chunk* first) {
    uint32_t n = 0;
    for (uint8_t* chunk = first->head; chunk; chunk = get<uint8_t*>(chunk, 0)) {
        Chunk* c = nullptr;
        for (auto& k : g_game.chunks)
            if (k.head == chunk) c = &k;
        uint8_t* end = get<uint8_t*>(chunk, 0x08);
        for (uint8_t* cmd = c->data; cmd < end; cmd += get<uint16_t>(cmd, 0)) n += cmd[2] == kfaces::kTapType;
    }
    return n;
}
uint32_t subs(uint32_t stable_id) {
    KilnGameFuncInfo info{};
    info.size = sizeof info;
    return g_gf->info(stable_id, &info) == KILN_OK ? info.subscriber_count : 999;
}
uint32_t exec_subs() { return subs(gf::render::cmdExecute::kStableId); }
size_t ran(uint8_t type) {
    size_t n = 0;
    for (uint8_t t : g_game.game_ran) n += t == type;
    return n;
}

void setup_game() {
    put<uint8_t*>(g_game.ctx, 0x10, g_game.writer);
    put<void*>(g_game.writer, 0, g_game.allocator);
    g_game.state[0] = 1;  // FSR 3
    for (int i = 0; i < 16; ++i) g_game.input[0x20 + i] = static_cast<uint8_t>(0xA0 + i);
    put<uint32_t>(g_game.input, 0x70, 1280);
    put<uint32_t>(g_game.input, 0x74, 720);
    put<float>(g_game.input, 0x90, 0.1f);
    put<float>(g_game.input, 0x94, 1000.0f);
    put<uint64_t>(g_game.tex, 0x38, 0xD00D);
    put<uint32_t>(g_game.tex, 0x10, 1920);
    put<uint32_t>(g_game.tex, 0x14, 1080);
    g_game.tex[0x21] = static_cast<uint8_t>(VK_FORMAT_R32_SFLOAT);
    for (int i = 0; i < 16; ++i) g_game.input[0x10 + i] = static_cast<uint8_t>(0xC0 + i);
    put<uint64_t>(g_game.color, 0x38, 0xC010);
    put<uint32_t>(g_game.color, 0x10, 1920);
    put<uint32_t>(g_game.color, 0x14, 1080);
    g_game.color[0x21] = static_cast<uint8_t>(VK_FORMAT_R16G16B16A16_SFLOAT);
}

// World captures on the tap (after case 9 the tap is stopped: these run on a fresh start of the same links).
void world_cases() {
    // a fresh session of the tap: the links stay in (want() installed them once); start() checks the layout again
    g_on.store(true);
    {
        std::lock_guard lk(g_mu);
        g_state.faulted = false;
    }
    kui::faces_depth::wanted(false);
    kui::faces_depth::surfaces_wanted(false);
    for (uint64_t i = 0; i <= kui::CmdWindow::kWindow; ++i) record_frame();

    // W1. Only a world capture due: one command; the colour declared (handle 0xC0) with the FSR branch's kind and use;
    //     no depth declared or copied; the copy recorded at Kiln's command: after the game's command before the pass
    //     (0x05) and before the one after it (0x06, the HUD's place).
    g_want_world = true;
    g_game.declared.clear();
    g_game.declared_use.clear();
    g_game.game_ran.clear();
    g_copies.clear();
    g_world.clear();
    Chunk* w1 = record_frame();
    check(kiln_cmds(w1) == 1 && g_game.declared.size() == 1 && g_game.declared[0].first == 0xC0 && g_game.declared[0].second == 7 &&
              g_game.declared_use[0] == 0x8490,
          "world only: one command, the colour declared with its kind and use, the depth not declared");
    execute(w1);
    check(g_world.size() == 1 && g_copies.empty() && ran(kfaces::kTapType) == 0, "world only: one world copy, no depth copy, the command cancelled");
    check(g_world.size() == 1 && g_world[0].ran_before == 1 && ran(0x06) == 1,
          "world only: the copy is recorded after the game's earlier command and before the HUD's (pass order)");
    check(g_world.size() == 1 && reinterpret_cast<uintptr_t>(g_world[0].src.view) == 0xC010 && g_world[0].src.render_w == 1280 &&
              g_world[0].src.render_h == 720 && g_world[0].src.tex_w == 1920 && g_world[0].src.tex_h == 1080 &&
              g_world[0].src.format == VK_FORMAT_R16G16B16A16_SFLOAT,
          "world only: the colour's view, render size, size and format reach the copy");

    // The primary photo tag travels through the command, never through executor TLS.
    Chunk* picture{};
    {
        kui::stages::Borrow scope(kui::stages::Kind::photo);
        scope.frame.photo = 56;
        scope.frame.session = 19;
        scope.frame.number = 38;
        scope.frame.area_ready = true;
        check(!kiln_cmds(record_frame()), "no photo without the original recorder witness");
        kui::stages::photo_pass = {&scope.frame, g_game.ctx, g_game.state, g_game.input};
        picture = record_frame();
        kui::stages::photo_pass = {};
    }
    g_world.clear();
    execute(picture);
    check(g_world.size() == 1 && g_world[0].src.photo == 56 && g_world[0].src.frame == 38,
          "photo carries generation and frame after leaving its primary view");
    // The same ring slot now names unrelated colour. A delayed executor
    // must consume the old command without recording the replacement.
    Chunk* replacement{};
    for (uint32_t i = 0; i < kRecords; ++i) replacement = record_frame();
    g_world.clear();
    execute(picture);
    check(g_world.empty() && !ran(kfaces::kTapType), "overwritten photo command cannot spend the replacement slot");
    execute(replacement);
    check(g_world.size() == 1 && !g_world[0].src.photo, "the replacement's own command still works");
    {
        kui::photo::Visit visit{};
        visit.frame.kind = kui::stages::Kind::photo;
        visit.frame.photo = 87;
        visit.frame.number = 311;
        visit.nonce = 99;
        visit.projected = visit.inside = true;
        kui::stages::Scope scope(&visit.frame);
        kui::photo::visiting = &visit;
        auto& pass = kui::stages::photo_pass;
        pass = {&visit.frame, g_game.ctx, g_game.state, g_game.input};
        check(!kiln_cmds(record_frame()) && visit.failed, "a different AA input cannot be copied");
        visit.failed = false;
        std::memcpy(&pass.colour, g_game.input + 0x10, sizeof pass.colour);
        picture = record_frame();
        pass = {};
        kui::photo::visiting = nullptr;
    }
    g_world.clear();
    execute(picture);
    check(g_world.size() == 1 && g_world[0].src.photo == 87 && g_world[0].src.frame == 311 && g_world[0].src.nonce == 99,
          "the exact colour command retains the draw nonce after its scope exits");

    // W2. Depth and colour in the same frame: both declared, one command, both copies.
    kui::faces_depth::wanted(true);
    g_game.declared.clear();
    g_world.clear();
    g_copies.clear();
    Chunk* w2 = record_frame();
    check(kiln_cmds(w2) == 1 && g_game.declared.size() == 2 && g_game.declared[0].first == 0xA0 && g_game.declared[1].first == 0xC0,
          "depth and world: both inputs declared, one command");
    execute(w2);
    check(g_copies.size() == 1 && g_world.size() == 1, "depth and world: both copies at the one command");

    // W3. A scene surface wants the depth (no batch): the depth part runs.
    kui::faces_depth::wanted(false);
    kui::faces_depth::surfaces_wanted(true);
    g_want_world = false;
    g_copies.clear();
    Chunk* w3 = record_frame();
    execute(w3);
    check(kiln_cmds(w3) == 1 && g_copies.size() == 1 && g_world.size() == 1, "surfaces want depth: the depth copy runs, no world copy");
    kui::faces_depth::surfaces_wanted(false);

    // W4. No upscaler pass: the waiting world capture is refused (no fallback), no command.
    g_want_world = true;
    g_no_source.clear();
    g_game.state[0] = 0;
    Chunk* w4 = record_frame();
    check(kiln_cmds(w4) == 0 && g_no_source.size() == 1, "no upscaler pass: the world capture is refused, no command");
    g_game.state[0] = 1;

    // W5. A colour in a format the copy does not read: refused; the depth part of the same frame still runs.
    g_game.color[0x21] = static_cast<uint8_t>(VK_FORMAT_R8G8B8A8_UNORM);
    kui::faces_depth::wanted(true);
    g_no_source.clear();
    g_game.declared.clear();
    Chunk* w5 = record_frame();
    check(g_no_source.size() == 1 && kiln_cmds(w5) == 1 && g_game.declared.size() == 1 && g_game.declared[0].first == 0xA0,
          "an unread colour format: the world capture is refused, the depth still declared and copied");
    execute(w5);
    g_game.color[0x21] = static_cast<uint8_t>(VK_FORMAT_R16G16B16A16_SFLOAT);
    // a render size larger than the colour texture
    put<uint32_t>(g_game.input, 0x70, 4000);
    g_no_source.clear();
    kui::faces_depth::wanted(false);
    Chunk* w5b = record_frame();
    check(g_no_source.size() == 1 && kiln_cmds(w5b) == 0, "a render size past the colour texture: refused, no command");
    put<uint32_t>(g_game.input, 0x70, 1280);

    // W6. A fault in the world copy stops the tap for the session and turns world captures off (the row says why).
    g_world_faults = true;
    const int calls = g_source.calls;
    Chunk* w6 = record_frame();
    execute(w6);
    check(kui::faces_depth::state().faulted && !g_on.load() && g_source.calls == calls + 1 && !g_source.ok,
          "a fault in the world copy stops the tap and turns world captures off");
    g_world_faults = false;
    g_want_world = false;
    for (uint64_t i = 0; i <= kui::CmdWindow::kWindow; ++i) record_frame();
}

void run() {
    HookLog log;
    log.symbols = {{"upscale/client.PassRecord", 0x14011c020ull},   {"upscale/client.CmdExecute", 0x14101f9e0ull},
                   {"upscale/client.DeclareUse", 0x14004edd0ull},   {"upscale/client.FlushBarriers", 0x140049940ull},
                   {"upscale/client.CmdChunkAlloc", 0x140fe8b40ull}, {"upscale/client.ResolveHandle", 0x141056d40ull}};
    log.features = {"ui.world_faces.depth"};
    kiln::gate::GameFunctionsCore core(make_env(&log));
    g_gf = core.table();
    gf::bind(g_gf);
    KilnApi api{};
    api.size = sizeof api;
    api.constant = &fake_constant;
    api.feature = &fake_feature;
    api.service = &fake_service;
    kui::g_api = &api;
    kui::g_owner = kOwner;
    setup_game();

    // the game's calls Kiln makes, and the game's executor (CmdExecute's original)
    auto declare = gf::render::passDeclareUse::set_fake(g_gf, [](void*, const void* handle, uint8_t kind, const void* use) {
        ++g_game.declares;
        g_game.declared.push_back({*static_cast<const uint8_t*>(handle), kind});
        g_game.declared_use.push_back(*static_cast<const uint64_t*>(use));
    });
    auto flush = gf::render::passFlushBarriers::set_fake(g_gf, [](void*, uint64_t mask) {
        ++g_game.flushes;
        g_game.flush_mask = mask;
    });
    auto alloc = gf::render::cmdChunkAlloc::set_fake(g_gf, [](void*) -> void* {
        return g_game.alloc_fails ? nullptr : static_cast<void*>(new_chunk(sizeof(Chunk::data))->head);
    });
    auto resolve = gf::render::resolveHandle::set_fake(g_gf, [](const void* handle) -> void* {
        return *static_cast<const uint8_t*>(handle) == 0xC0 ? g_game.color : g_game.tex;
    });
    auto executor = gf::render::cmdExecute::set_fake(g_gf, [](void*, void*, void*, const void* cmd) {
        g_game.game_ran.push_back(static_cast<const uint8_t*>(cmd)[2]);
    });
    check(declare.ok() && flush.ok() && alloc.ok() && resolve.ok() && executor.ok(), "the game's calls are faked");

    // the colour's layout check: an offset overlapping the depth's handle turns world captures off, not world faces
    g_consts["upscale/client.in.color"] = 0x18;
    kui::faces_depth::start(&api, kOwner);
    check(kui::faces_depth::state().feature && kui::faces_depth::state().layout_ok && g_depth_ok.load() && !g_world_ok.load() &&
              g_source.calls == 1 && g_source.feature && !g_source.ok && !g_source.why.empty(),
          "start: a colour offset over the depth's handle turns world captures off (the row says why), world faces stay");
    g_consts["upscale/client.in.color"] = 0x10;
    g_features.erase("render.capture_world");
    kui::faces_depth::start(&api, kOwner);
    check(g_depth_ok.load() && !g_world_ok.load() && g_source.calls == 2 && !g_source.feature,
          "start: without render.capture_world, world captures are off as a missing feature");
    g_features.insert("render.capture_world");
    kui::faces_depth::start(&api, kOwner);
    check(kui::faces_depth::state().feature && kui::faces_depth::state().layout_ok, "start: the feature and the layout check");
    check(g_world_ok.load() && g_source.calls == 3 && g_source.feature && g_source.ok, "start: world captures' source is ready");
    kui::faces_depth::want();
    check(!kui::faces_depth::state().hook_failed && exec_subs() == 1 && subs(gf::render::passRecord::kStableId) == 1,
          "want: CmdExecute's and PassRecord's links are in");

    // 1. Nobody wants depth yet: the first recorded pass drops the executor's link (no command was ever written).
    kui::faces_depth::wanted(false);
    Chunk* f0 = record_frame();
    check(exec_subs() == 0 && kiln_cmds(f0) == 0, "not wanted: no command, and the executor's link goes");
    execute(f0);
    check(ran(0x05) == 1 && ran(0x06) == 1, "the game's commands run on the game's executor");

    // 2. Wanted: the link is subscribed again before the write; the command is taken and cancelled; the game's run.
    kui::faces_depth::wanted(true);
    g_game.game_ran.clear();
    Chunk* f1 = record_frame();
    check(exec_subs() == 1 && kiln_cmds(f1) == 1, "wanted: the link is back and one depth command is written");
    check(g_game.declares == 1 && g_game.flushes == 1 && g_game.flush_mask == 0x7ffffffffull,
          "the depth is declared and the barriers flushed with the DLSS branch's mask");
    check(g_window.open(), "the gate is open once a command is written");
    execute(f1);
    check(g_copies.size() == 1 && ran(0x05) == 1 && ran(0x06) == 1 && ran(kfaces::kTapType) == 0,
          "the executor's link took the command (one copy) and cancelled it; the game's commands ran");
    check(g_last_frame.jitter_x == 0.0f && g_last_frame.jitter_y == 0.0f,
          "jitter defaults to (0, 0) when input valid byte is 0");

    // 2b. Jitter propagation: carried when valid byte is set and |J| <= 0.5; cleared when valid == 0 or out of range.
    put<float>(g_game.input, 0x00, -0.25f);
    put<float>(g_game.input, 0x04, 0.1667f);
    g_game.input[0x08] = 0;
    execute(record_frame());
    check(g_last_frame.jitter_x == 0.0f && g_last_frame.jitter_y == 0.0f,
          "nonzero jitter bytes with valid == 0 are ignored (uninitialized in game when jitter skipped)");
    g_game.input[0x08] = 2;
    execute(record_frame());
    check(g_last_frame.jitter_x == 0.0f && g_last_frame.jitter_y == 0.0f,
          "an unknown presence tag cannot turn stale bytes into a jitter");
    g_game.input[0x08] = 1;
    execute(record_frame());
    check(std::fabs(g_last_frame.jitter_x - (-0.25f)) < 1e-6f && std::fabs(g_last_frame.jitter_y - 0.1667f) < 1e-6f,
          "valid jitter in [-0.5, 0.5] reaches copy_depth");
    put<float>(g_game.input, 0x00, 0.75f);
    execute(record_frame());
    check(g_last_frame.jitter_x == 0.0f && g_last_frame.jitter_y == 0.0f,
          "out-of-range jitter (|J| > 0.5) falls back to (0, 0)");
    put<float>(g_game.input, 0x00, 0.0f);
    put<float>(g_game.input, 0x04, 0.0f);
    g_game.input[0x08] = 0;

    // 3. S1: the client world stops between the record and the execute, with two frames in flight. faces.cpp's
    //    world_event only says nobody wants depth now (there is no pending count to reset any more).
    g_copies.clear();
    g_game.game_ran.clear();
    g_game.input[0x08] = 1;
    put<float>(g_game.input, 0x00, -0.25f);
    put<float>(g_game.input, 0x04, 0.125f);
    Chunk* f2 = record_frame();
    put<float>(g_game.input, 0x00, 0.375f);
    put<float>(g_game.input, 0x04, -0.5f);
    put<uint32_t>(g_game.input, 0x70, 960);
    Chunk* f3 = record_frame();
    put<uint32_t>(g_game.input, 0x70, 1280);
    g_game.input[0x08] = 0;
    kui::faces_depth::wanted(false);  // the world stopped: the batches went
    Chunk* f4 = record_frame();       // the next pass records nothing of Kiln's
    check(kiln_cmds(f2) == 1 && kiln_cmds(f3) == 1 && kiln_cmds(f4) == 0 && exec_subs() == 1,
          "world stop: two commands in flight, the link stays while the window is open");
    execute(f2);
    check(g_last_frame.render_w == 1280 && g_last_frame.jitter_x == -0.25f && g_last_frame.jitter_y == 0.125f,
          "the older command kept its own render size and jitter");
    execute(f3);
    check(g_last_frame.render_w == 960 && g_last_frame.jitter_x == 0.375f && g_last_frame.jitter_y == -0.5f,
          "the resized command kept its own jitter after the input was reused");
    execute(f4);
    check(g_copies.size() == 2 && ran(kfaces::kTapType) == 0,
          "world stop between record and execute: both in-flight commands are still taken (S1)");

    // 4. Idle: the link goes only once the last command's window has closed.
    for (uint64_t i = 0; i + 1 < kui::CmdWindow::kWindow; ++i) record_frame();
    check(exec_subs() == 1 && g_window.open(), "idle: the link stays for the whole window");
    record_frame();
    check(exec_subs() == 0 && !g_window.open(), "idle: the link goes the pass the window closes");
    g_game.game_ran.clear();
    Chunk* f5 = record_frame();
    execute(f5);
    check(ran(0x05) == 1 && ran(0x06) == 1, "idle: the game's commands run on the game's executor alone");

    // 5. A command the game never executes (a frame it drops) keeps nothing open, and the next one is not missed.
    kui::faces_depth::wanted(true);
    Chunk* lost = record_frame();
    check(kiln_cmds(lost) == 1, "a command is written for a frame the game will drop");
    kui::faces_depth::wanted(false);
    for (uint64_t i = 0; i <= kui::CmdWindow::kWindow; ++i) record_frame();
    check(exec_subs() == 0 && !g_window.open(), "a never-executed command does not hold the gate or the link");
    kui::faces_depth::wanted(true);
    g_copies.clear();
    Chunk* f6 = record_frame();
    execute(f6);
    check(exec_subs() == 1 && g_copies.size() == 1, "the next command after it is taken");

    // 6. The gate closed with the link still in (depth wanted, but no upscaler pass for longer than the window): a stale
    //    Kiln command is left to the game (its executor ignores the type), its type is not even read by Kiln's link.
    g_game.state[0] = 0;  // the game's anti-aliasing does not upscale
    for (uint64_t i = 0; i <= kui::CmdWindow::kWindow; ++i) record_frame();
    check(exec_subs() == 1 && !g_window.open(), "wanted but no upscaler pass: the link stays, the gate closes");
    g_copies.clear();
    g_game.game_ran.clear();
    execute(f6);  // replay an old frame's depth command
    check(g_copies.empty() && ran(kfaces::kTapType) == 1, "a closed gate passes every command to the game");
    g_game.state[0] = 1;

    // 7. A retiring owner (kiln-core marked it, its links not yet removed): no command, no fault, no ERROR in the log.
    kui::faces_depth::wanted(false);
    for (uint64_t i = 0; i <= kui::CmdWindow::kWindow; ++i) record_frame();
    check(exec_subs() == 0, "idle again: the link is out");
    log.dead.insert(kOwner);
    const int errors = g_error_logs;
    check(ensure_exec() == KILN_ERR_REVOKED && exec_subs() == 0, "re-subscribing for a retiring owner: KILN_ERR_REVOKED");
    kui::faces_depth::wanted(true);
    Chunk* f7 = record_frame();
    check(kiln_cmds(f7) == 0 && !kui::faces_depth::state().faulted && g_error_logs == errors,
          "retiring owner: no command, the tap is not stopped, nothing logged as an error (N1)");
    log.dead.erase(kOwner);

    // 8. N1: two threads change the executor's link at once (ensure and the idle drop). The link stays one
    //    Subscription: never two links in, and the hint matches it.
    {
        std::atomic<bool> stop_flag{false};
        std::thread marker([&] {
            for (int i = 0; i < 2000; ++i) {
                g_window.emitting();
                (void)ensure_exec();
            }
            stop_flag.store(true);
        });
        std::thread dropper([&] {
            while (!stop_flag.load()) {
                for (uint64_t k = 0; k <= kui::CmdWindow::kWindow; ++k) g_window.recorded();
                drop_idle_exec();
            }
        });
        marker.join();
        dropper.join();
        const bool live = depth_subs().exec.ok();
        check(live == g_exec_live.load() && exec_subs() == (live ? 1u : 0u),
              "two threads: one link at most, and g_exec_live matches it (N1)");
    }

    // 9. A write that fails (the chunk is full and no new one comes): the tap stops for the session, no command is left
    //    for the executor; the link goes once the window closes.
    kui::faces_depth::wanted(true);
    begin_frame(16);  // room for less than a command
    g_game.alloc_fails = true;
    gf::render::passRecord::invoke_for_test(g_gf, g_game.ctx, g_game.state, g_game.input);
    check(kui::faces_depth::state().faulted, "a failed write stops the tap");
    g_game.alloc_fails = false;
    for (uint64_t i = 0; i <= kui::CmdWindow::kWindow; ++i) record_frame();
    check(exec_subs() == 0, "after the stop, the link goes once the window closes");

    world_cases();

    // 1B review test 6: every depth_gf_api() call (want, ensure_exec) took gf::bound(), none looked the service up
    check(kiln_test::gf_lookups() == 0, "depth_gf_api() never looks kiln.gate.functions up while a table is bound");

    depth_subs().exec.reset();
    depth_subs().record.reset();
    gf::bind(nullptr);
}

}  // namespace fdt

// ---- render_texture.cpp's side of the tap (world captures) ----
namespace kui::rtex {
bool world_wanted() { return fdt::g_want_world; }
uint32_t record_world(VkCommandBuffer, const WorldSource& src) {
    if (fdt::g_world_faults) {
        // the stub's SEH guard is a plain call: stand in for a caught fault with the guard's -1 path
        throw 1;
    }
    fdt::g_world.push_back({fdt::g_game.game_ran.size(), src});
    return 1;
}
bool camera_source(photo::Visit& visit, WorldSource& src) {
    src.nonce = visit.nonce;
    return true;
}
bool photo_pass(uint64_t id, uint32_t session, uint64_t frame, bool ready) {
    return id == 56 && session == 19 && frame == 38 && ready;
}
void world_no_source(const char* why, uint64_t) { fdt::g_no_source.push_back(why ? why : ""); }
void world_source(bool feature, bool ok, const char* why) {
    ++fdt::g_source.calls;
    fdt::g_source.feature = feature;
    fdt::g_source.ok = ok;
    fdt::g_source.why = why ? why : "";
}
}  // namespace kui::rtex

int main() {
    fdt::run();
    std::printf("faces_depth gate: %d checks, %d failed\n", fdt::g_checks, fdt::g_fail);
    return fdt::g_fail ? 1 : 0;
}
