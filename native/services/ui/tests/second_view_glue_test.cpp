// SPDX-License-Identifier: MIT
// second_view.cpp itself over a stand-in of the game's renderer: the real links, the game's own order of calls in a frame, real
// bytes behind every address. It holds what the pure tests cannot see: that the player's drawing gets its own input and its own
// scale back, that a second view goes before the player's, and that nothing is left in the game when the mod is done.
// No game, no graphics card.
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <string_view>
#include <vector>

#include <windows.h>

// The clock of the processor and the one behind the views' waits, both the test's.
union LARGE_INTEGER { int64_t QuadPart; };
static int64_t g_ticks = 1;
static uint64_t g_ms = 1000;
inline int QueryPerformanceCounter(LARGE_INTEGER* t) { return t->QuadPart = g_ticks, 1; }
inline int QueryPerformanceFrequency(LARGE_INTEGER* t) { return t->QuadPart = 1'000'000, 1; }
inline uint64_t test_ms() { return g_ms; }
#define GetTickCount64 test_ms

#include "../second_view.cpp"

#undef GetTickCount64

namespace {
unsigned checks = 0, failed = 0;
void check(bool good, const char* what, int line) {
    ++checks;
    if (!good && ++failed <= 90) std::printf("FAIL %d: %s\n", line, what);
}
#define CHECK(c) check(static_cast<bool>(c), #c, __LINE__)

using namespace kui;
using namespace kui::wview;
namespace gfn = kiln::gate::functions;
namespace gr = kiln::gate::functions::render;

// ---- the stand-in's memory ----
// kiln-game-value: not a game value: the stand-in's own places, the shape sigdb records for client 27410447
const std::map<std::string, int64_t, std::less<>> kPlaces{
    {"views/view_asked.parts", 4}, {"second/asked.quality", 0x40}, {"second/view.quality", 0x10}, {"views/view.scene", 0xa0},
    {"stages/scene.view", 0xa8}, {"second/state.full", 0xb8}, {"second/state.sizes", 0xa8}, {"second/state.parity", 0x850},
    {"second/state.scale", 0xc4}, {"second/state.scale_step", 0xc8}, {"second/state.mesher", 0x978}, {"views/scene.root", 0x18},
    {"views/scene.tree", 0xa80}, {"second/scene.state", 0x40}, {"second/scene.light", 0x54},
    {"second/mesher.ready", 0xc42c}, {"region/source", 0x3c8}, {"region/other", 0x3d0}, {"second/tree.total", 0x110},
    {"second/tree.free", 0x10398}, {"second/tree.factor", 0x10494}, {"second/input.camera", 0x38}, {"second/input.focus", 0x298},
    {"second/focus.own", 0x18}, {"second/input.weather", 0x326}, {"second/input.glass", 0x285}, {"second/source.ready", 0x14},
    {"region/origin", 0x30}, {"second/source.grid", 0x40},
    {"visuals/inst.transform", 0x38}, {"visuals/inst.model", 0x108}, {"visuals/inst.unanimated", 0x13c},
    {"body/instance.blend_entries", 0x14c}, {"body/instance.blend_count", 0x19c},
    {"outline/inst.binding", 0x130}, {"anim/pose.count", 12}, {"anim/pose.start", 8}, {"anim/scene.entry_pose", 8},
};

struct Block {
    std::vector<uint64_t> words;
    explicit Block(size_t bytes) : words((bytes + 7) / 8) {}
    uintptr_t at(uint32_t offset = 0) { return uintptr_t(words.data()) + offset; }
    template <class T> void set(uint32_t offset, const T& v) { std::memcpy(reinterpret_cast<void*>(at(offset)), &v, sizeof v); }
    template <class T> T get(uint32_t offset) { T v; std::memcpy(&v, reinterpret_cast<void*>(at(offset)), sizeof v); return v; }
};
struct World3 {  // one view with everything of its own
    Block view{0x100}, scene{0xb00}, state{0x980}, mesher{0xc500}, tree{0x104a0}, source{0x200};
    bool joined = false;
};

struct Engine {
    Block root{0x100}, tasks{0x40}, pool{0x100}, input{0x400}, description{0x40};
    std::map<uintptr_t, std::unique_ptr<World3>> views;
    World3* player = nullptr;
    std::string trace;                       // t/T step, d/D draw, c create, j join, x/X destroy: small letters are a second view's
    uint64_t number = 10, completed = 8;
    uint32_t requests = 0, updates = 0, lights = 0;
    uint32_t used[2]{};                      // what the second view was drawn at
    float players_scale = 0;
    float lens_x = 0, lens_y = 0;
    kphoto::View eye{};                      // the camera the second view got
    uint8_t cut = 0;
    int64_t told = 0;
    std::vector<uint64_t> pristine;          // the player's input, as its caller made it
    bool scene_ready = true, draws_second = true, refuses_create = false, share_mesher = false;
    uint32_t fault = 0, faults = 0, calls = 0, workers = 0, polls = 0;
    bool fill_during_step = false, dispose_during_step = false;
    bool alias_during_step = false, no_tree = false, return_player = false;
    uintptr_t mesher_seen = 1;
};
Engine* g = nullptr;

// ---- the reserve and the memory, the real ones over the stand-in ----
struct RoomHost final : Host {
    bool read(void* out, uintptr_t at, size_t n) override { return at > 0xffff && (std::memcpy(out, reinterpret_cast<const void*>(at), n), true); }
    bool write(uintptr_t at, const void* from, size_t n) override { return at > 0xffff && (std::memcpy(reinterpret_cast<void*>(at), from, n), true); }
    bool preflight(Layout& l, const char**) override {
        l.root_tasks = 0x08, l.queues_made = 0x10, l.queues_used = 0x14;
        l.root_scenes = 0x20, l.scenes_made = 0, l.scenes_live = 8, l.root_limit = 0x40, l.root_counted = 0x44;
        l.view_parts = 4, l.view_scene = 0xa0, l.scene_root = 0x18;
        return true;
    }
    bool attach(Link) override { return true; }
    void detach(Link) override {}
    bool conflict = false;
    bool device_conflict(uintptr_t, const char** why) override { return conflict && (*why = "the card that hung", true); }
    void log(int, const char*) override {}
};
RoomHost g_room;
uint32_t g_memory_links = 0;
unsigned content_queries = 0, table_reads = 0;
uintptr_t fail_read_once, slow_read_once;
int64_t us;
struct PoolHost final : MemoryHost {
    bool read(void* out, uintptr_t at, size_t n) override { return at > 0xffff && (std::memcpy(out, reinterpret_cast<const void*>(at), n), true); }
    bool layout(MemoryLayout& l) override { return l = {0x10, 0x18, 0x70, 0xb8, 0xa80, 0xf0, 0xf4, 1}, true; }
    uint64_t available = 8ull << 30;
    unsigned reads = 0;
    uint64_t left() override { return ++reads, available; }
    bool attach(MemoryLink) override { return ++g_memory_links, true; }
    void detach(MemoryLink) override { --g_memory_links; }
    void log(int, const char*) override {}
};
PoolHost g_pool;
constexpr char kPoolName[] = "Game_Render";
void* take_pages(size_t n) {
    void* p = std::aligned_alloc(TreeMemory::kAligned, (n + TreeMemory::kAligned - 1) & ~(TreeMemory::kAligned - 1));
    return p ? std::memset(p, 0, n) : nullptr;
}
TreeMemory g_trees(&take_pages, [](void* p) { std::free(p); });

// ---- what the rest of kiln.ui tells the glue ----
struct Kept { uint32_t w, h; };
std::set<uint64_t> g_fed;
bool g_texture_there = true, g_identifies = true, g_target_ready = true;
KilnOwner g_mod = 5;
uint32_t g_leases = 0, g_posed = 0, g_scopes = 0, g_logged = 0;
std::string g_last_line;
}  // namespace

namespace kui {
KilnOwner g_owner = 1;
const KilnApi* g_api = nullptr;
void logf(int level, const char* format, ...) {
    char text[512];
    va_list ap;
    va_start(ap, format);
    std::vsnprintf(text, sizeof text, format, ap);
    va_end(ap);
    if (level == KILN_LOG_ERROR || level == KILN_LOG_WARN) ++g_logged, g_last_line = text;
}
namespace wview {
Ledger& scenes() { static Ledger l; return l; }
Reserve& reserve() { static Reserve r(g_room, scenes()); return r; }
SceneMemory& memory() { static SceneMemory m(g_pool, g_trees); return m; }
bool copy(void* out, const void* from, size_t n) {
    if (uintptr_t(from) == slow_read_once) { slow_read_once = 0; us += 301; }
    if (uintptr_t(from) == fail_read_once) { fail_read_once = 0; return false; }
    if (g->player && uintptr_t(from) == g->player->scene.at(0x1b0)) ++table_reads;
    return std::memcpy(out, from, n), true;
}
KilnResult KILN_CALL query(KilnRenderViews* out) { return reserve().read(*out), KILN_OK; }
}  // namespace wview
namespace stages {
bool identify(Frame& f) {
    CHECK(uintptr_t(f.scene) == g->player->view.at());
    f.graph = 0x7000, f.state = g->player->state.at(), f.number = g->number, f.completed = g->completed;
    return g_identifies;
}
void pose(const Frame& f) { ++g_posed; CHECK(f.kind == Kind::secondary); }
}  // namespace stages
namespace scene_pictures {
Lease keep_target(KilnOwner, uint32_t, uint32_t, const char**) {
    ++g_leases;
    return Lease(new uint64_t(1), [](const uint64_t* p) { --g_leases; delete p; });
}
bool target(const Lease& lease, uintptr_t graph, uint64_t, ktarget::Target* out, const char**) {
    CHECK(lease && graph == 0x7000);
    out->color = {0x7000, 5};
    return g_target_ready;
}
}  // namespace scene_pictures
namespace rtex {
bool texture_size(KilnOwner, KilnHandle t, uint32_t* w, uint32_t* h) { return *w = 1024, *h = 768, t == 70 && g_texture_there; }
KilnResult feed(KilnOwner, KilnHandle, uint64_t view) { return g_texture_there ? (g_fed.insert(view), KILN_OK) : KILN_ERR_NOT_FOUND; }
bool fed(uint64_t view) { return g_texture_there && g_fed.count(view); }
bool view_wanted(uint64_t view) { return fed(view); }
void unfeed(uint64_t view) { g_fed.erase(view); }
}  // namespace rtex
namespace gpu_frames {
KilnResult KILN_CALL query(KilnRenderGpuFrames* out) { return out->available = 1, out->next = g->number + 1, out->completed = g->completed, KILN_OK; }
}  // namespace gpu_frames
namespace work_time {
kwork::Core core;
Own::Own(Part part, uint64_t frame) : part_(part), frame_(frame) {}
Own::~Own() {}
Drawing::Drawing(uint64_t view, const stages::Frame&, const void*) : view_(view) { ++g_scopes; }
Drawing::~Drawing() {}
KilnResult KILN_CALL read(KilnHandle, KilnRenderWork* out) { return out->state = 0, KILN_OK; }
}  // namespace work_time
}  // namespace kui

namespace {
// ---- the game's own functions ----
struct LinkIn { void* fn; void* original; std::string name; };
std::map<KilnHandle, LinkIn> g_links;
KilnHandle g_serial = 100;
std::set<std::string> g_refused;
template <class Fn> Fn through(const char* name, Fn original) {
    for (auto& [h, l] : g_links)
        if (l.name == name) return reinterpret_cast<Fn>(l.fn);
    return original;
}
bool second(const void* view) { return uintptr_t(view) != g->player->view.at(); }

World3* make_view(uintptr_t root) {
    auto w = std::make_unique<World3>();
    w->view.set(0xa0, w->scene.at());
    w->view.set(0xa8, w->state.at());
    w->scene.set(0, w->view.at());
    w->scene.set(0x40, w->state.at());
    w->state.set(0, w->view.at());
    w->state.set(8, w->scene.at());
    w->scene.set(0x18, root);
    w->state.set(0x978, w->mesher.at());
    w->state.set(0xb8, std::array<uint32_t, 2>{1024, 768});
    w->mesher.set(0x3c8, w->source.at());
    w->mesher.set<uint8_t>(0xc42c, 1);
    w->tree.set<uint32_t>(0x110, 1000);
    w->tree.set<uint32_t>(0x10398, 500);
    w->tree.set<float>(0x10494, 16);
    w->source.set<uint32_t>(0x14, 1);
    for (uint32_t i = 0; i != kLevels; ++i) w->source.set(0x40 + i * kGridStep, Grid{{32, 32}, {64, 64}});
    auto* p = w.get();
    g->views[p->view.at()] = std::move(w);
    return p;
}
void* game_create(void* result, void* root, void* description) {
    auto* out = static_cast<uint8_t*>(result);
    if (g->player) {
        g->trace += 'c';
        if (g->refuses_create) return out[0] = 3, result;
        if (g->return_player) {
            const uintptr_t view = g->player->view.at();
            std::memcpy(out + 8, &view, sizeof view);
            return out[0] = 0, result;
        }
        ViewQuality q;
        std::memcpy(&q, static_cast<uint8_t*>(description) + 0x40, sizeof q);
        CHECK(q.width == 1024 && q.height == 768 && q.shadow_maps == 3 && q.shadow_size == 512 && !(q.features & (bits::kBounced | bits::kWorldDistance)));
    }
    World3* w = make_view(uintptr_t(root));
    if (g->player) {
        if (g->share_mesher) w->state.set(0x978, g->player->mesher.at());
        // its own terrain comes from the memory made for it
        const auto tree = g->no_tree ? nullptr : memory().tree_create(nullptr, nullptr, [&](void* allocator, void*) { return CHECK(allocator), reinterpret_cast<void*>(w->tree.at()); });
        w->scene.set(0xa80, uintptr_t(tree));
    } else {
        w->scene.set(0xa80, w->tree.at());
    }
    out[0] = 0;
    const uintptr_t view = w->view.at();
    std::memcpy(out + 8, &view, sizeof view);
    return result;
}
void game_bind(void* scene, const void* description) {
    CHECK(*static_cast<const uint64_t*>(description) == 0x1234);
    for (auto& [at, w] : g->views)
        if (w->scene.at() == uintptr_t(scene) && w.get() != g->player) g->trace += 'j', w->joined = true;
}
void game_destroy(void** view) {
    const uintptr_t at = uintptr_t(*view);
    CHECK(g->views.count(at));
    g->trace += second(*view) ? 'x' : 'X';
    CHECK(second(*view) || g->views.size() == 1);  // every second view went before the player's
    g->views.erase(at);
}
// The reserve's own links are the innermost (view_room.cpp): a second view's run before them, while the world is still known.
void kept_destroy(void** view) { reserve().view_destroy(view, &game_destroy); }
void kept_bind(void* scene, const void* description) { reserve().scene_bind(scene, description, &game_bind); }
void game_tick(void* view, const void* description) {
    int64_t elapsed;
    std::memcpy(&elapsed, description, sizeof elapsed);
    World3& w = *g->views.at(uintptr_t(view));
    if (second(view)) g->trace += 't', g->told += elapsed;
    else g->trace += 'T', CHECK(elapsed == 16'000'000);
    // The real tick advances the clock *before* checking SceneReady (11989c, 1198b4).
    w.scene.set(0xb0, w.scene.get<int64_t>(0xb0) + elapsed);
    if (second(view) && g->fill_during_step) g->root.set<uint32_t>(0x44, 8);
    if (second(view) && g->dispose_during_step) g_texture_there = false;
    if (second(view) && g->alias_during_step) w.state.set(0x978, g->player->mesher.at());
}
void game_scale(void* state, float scale) {
    const auto at = uintptr_t(state);
    uint32_t full[2], parity;
    std::memcpy(full, reinterpret_cast<void*>(at + 0xb8), 8);
    std::memcpy(&parity, reinterpret_cast<void*>(at + 0x850), 4);
    const uint32_t size[2]{uint32_t(full[0] * scale), uint32_t(full[1] * scale)};
    std::memcpy(reinterpret_cast<void*>(at + 0xa8 + parity * 8), size, 8);
    if (at == g->player->state.at()) g->players_scale = scale;
    else std::memcpy(g->used, size, 8);
}
void game_matrix(void* matrix, const void* description) {
    LensAsked d;
    std::memcpy(&d, description, sizeof d);
    const float up = 1 / std::tan(d.fov / 2);
    const float m[16]{up / d.aspect, 0, 0, 0, 0, up, 0, 0, 0, 0, 0, 1, 0, 0, d.near_plane, 0};
    std::memcpy(matrix, m, sizeof m);
}
void* game_view(void* result, void* view, void* context, void* input, void* target) {
    World3& w = *g->views.at(uintptr_t(view));
    CHECK(uintptr_t(input) == g->input.at() && context == reinterpret_cast<void*>(0x8000));
    kphoto::View eye;
    std::memcpy(static_cast<void*>(&eye), reinterpret_cast<void*>(uintptr_t(input) + 0x38), offsetof(kphoto::View, kind) + 1);
    const uint32_t parity = w.state.get<uint32_t>(0x850) ^ 1;
    w.state.set(0x850, parity);
    through("render.renderScale", &game_scale)(reinterpret_cast<void*>(w.state.at()), 0.75f);
    uint32_t flags = 1;
    if (second(view)) {
        g->trace += 'd';
        g->eye = eye;
        g->cut = g->input.get<uint8_t>(0);
        g->mesher_seen = w.state.get<uintptr_t>(0x978);
        CHECK(stages::view_kind() == stages::Kind::secondary);
        CHECK(!g->input.get<uint8_t>(0x298 + 0x18) && !g->input.get<uint8_t>(0x326) && !g->input.get<uint8_t>(0x285));
        // The character preview's target, 40 bytes including the complete graph reference.
        const uint64_t expected[]{0x7000, 5, 0, uint64_t{7} << 32, 0x400};
        CHECK(std::memcmp(target, expected, sizeof expected) == 0);
        std::memset(result, 0, 0x38);
        flags = g->draws_second ? 0x7ff : 0;
    } else {
        g->trace += 'D';
        CHECK(g->input.words == g->pristine);  // the player's picture is drawn from its caller's own bytes
        CHECK(stages::view_kind() == stages::Kind::unknown);
    }
    // two matrices with the drawing's lens and one of the game's own business
    const LensAsked own{0, 1024.f / 768.f, eye.near_plane, eye.far_plane, eye.fov}, other{0, 1, 1, 100, 1.5f};
    float a[16], b[16], c[16], stock[16];
    game_matrix(stock, &own);
    through("render.sceneDraw#sceneProjection", &game_matrix)(a, &own);
    through("render.viewSetup#cameraProjection", &game_matrix)(b, &own);
    through("render.sceneDraw#sceneProjection", &game_matrix)(c, &other);
    float plain[16];
    game_matrix(plain, &other);
    CHECK(!std::memcmp(c, plain, sizeof c));
    CHECK(!std::memcmp(a, b, sizeof a));
    if (second(view)) g->lens_x = a[8] - stock[8], g->lens_y = a[9] - stock[9];
    else CHECK(!std::memcmp(a, stock, sizeof a));
    std::memcpy(result, &flags, sizeof flags);
    return result;
}

// ---- Kiln's own hooks, over those ----
const std::map<uint32_t, std::string> kNames{
    {gr::sceneTick::kStableId, "render.sceneTick"}, {gr::view::kStableId, "render.view"}, {gr::viewDestroy::kStableId, "render.viewDestroy"},
    {gr::sceneBind::kStableId, "render.sceneBind"}, {gr::renderScale::kStableId, "render.renderScale"},
};
void* original(std::string_view name) {
    if (name == "render.sceneTick") return reinterpret_cast<void*>(&game_tick);
    if (name == "render.view") return reinterpret_cast<void*>(&game_view);
    if (name == "render.viewDestroy") return reinterpret_cast<void*>(&kept_destroy);
    if (name == "render.sceneBind") return reinterpret_cast<void*>(&kept_bind);
    if (name == "render.renderScale") return reinterpret_cast<void*>(&game_scale);
    return reinterpret_cast<void*>(&game_matrix);
}
KilnResult put_in(std::string name, void* fn, void** next, KilnHandle* out) {
    if (g_refused.count(name)) return KILN_ERR_UNAVAILABLE;
    // An earlier wrapper can still be reading the first continuation while a mod puts the link back.
    static std::map<std::string, void**> first;
    auto [entry, added] = first.emplace(name, next);
    CHECK(added || next != entry->second);
    for (auto& [h, l] : g_links) CHECK(l.name != name);
    *next = original(name);
    *out = ++g_serial;
    g_links[*out] = {fn, *next, name};
    return KILN_OK;
}
template <class T> T arg(const KilnCallFrame* f, int i) { return i == 0 ? gfn::detail::read_arg<T, 0>(f) : i == 1 ? gfn::detail::read_arg<T, 1>(f) : i == 2 ? gfn::detail::read_arg<T, 2>(f) : gfn::detail::read_arg<T, 3>(f); }
KilnResult KILN_CALL gate_call(KilnOwner, uint32_t id, KilnCallFrame* f) {
    using P = void*;
    ++g->calls;
    if (id == g->fault) return ++g->faults, KILN_GF_ERR_FAULTED;
    if (id == gr::viewCreate::kStableId) gfn::detail::write_ret(f, game_create(arg<P>(f, 0), arg<P>(f, 1), arg<P>(f, 2)));
    else if (id == gr::viewDestroy::kStableId) {
        auto** view = static_cast<void**>(arg<P>(f, 0));
        CHECK(second(*view));
        if (second(*view)) through("render.viewDestroy", &kept_destroy)(view);
    }
    else if (id == gr::sceneBind::kStableId) through("render.sceneBind", &kept_bind)(arg<P>(f, 0), arg<P>(f, 1));
    else if (id == gr::sceneTick::kStableId) {
        through("render.sceneTick", &game_tick)(arg<P>(f, 0), arg<P>(f, 1));
    }
    else if (id == gr::sceneReady::kStableId) gfn::detail::write_ret(f, uint8_t(g->scene_ready));
    else if (id == gr::viewQuiet::kStableId) {
        CHECK(second(arg<P>(f, 0)) && g->views.count(uintptr_t(arg<P>(f, 0))) && !arg<uint64_t>(f, 1));
        ++g->polls;
        gfn::detail::write_ret(f, uint8_t(!g->workers));
    }
    else if (id == gr::sceneEnvironment::kStableId) {
        ++g->lights;
        std::memcpy(static_cast<uint8_t*>(arg<P>(f, 0)) + 0x58, arg<P>(f, 1), 16);
    }
    else if (id == gr::viewUpdate::kStableId) {
        ++g->updates;
        std::memcpy(static_cast<uint8_t*>(arg<P>(f, 0)) + 0x10, arg<P>(f, 1), sizeof(ViewQuality));
        CHECK(arg<uint32_t>(f, 2) == 1);
    }
    else if (id == gr::terrainRequest::kStableId) ++g->requests;
    else CHECK(!"a call the stand-in does not know");
    return KILN_OK;
}

// ---- a run ----
void open_world() {
    alignas(16) uint8_t answer[32]{}, asked[kCreateBytes]{}, bind[kBindBytes]{};
    const uint32_t every = kPlayersView;
    std::memcpy(asked + 4, &every, 4);
    const uint64_t mark = 0x1234;
    std::memcpy(bind, &mark, 8);
    reserve().view_create(answer, reinterpret_cast<void*>(g->root.at()), asked, &game_create);
    uintptr_t view;
    std::memcpy(&view, answer + 8, 8);
    g->player = g->views.at(view).get();
    g->player->scene.set(0x58, std::array<uint8_t, 16>{9, 9, 9});
    through("render.sceneBind", &kept_bind)(reinterpret_cast<void*>(g->player->scene.at()), bind);
}
void close_world() {
    void* view = reinterpret_cast<void*>(g->player->view.at());
    through("render.viewDestroy", &kept_destroy)(&view);
    g->player = nullptr;
}
std::string frame(unsigned n = 1) {
    g->trace.clear();
    for (; n; --n) {
        ++g->number, g->completed = g->number - 2;
        g_ms += 16, g_ticks += 16'000;
        g->description.set<int64_t>(0, 16'000'000);
        void* view = reinterpret_cast<void*>(g->player->view.at());
        through("render.sceneTick", &game_tick)(view, reinterpret_cast<void*>(g->description.at()));
        CHECK(g->description.get<int64_t>(0) == 16'000'000);
        g->pristine = g->input.words;
        alignas(16) uint8_t answer[0x40]{};
        uint64_t target[8]{1};
        through("render.view", &game_view)(answer, view, reinterpret_cast<void*>(0x8000), reinterpret_cast<void*>(g->input.at()), target);
        CHECK(g->players_scale == 0.75f && g->input.words == g->pristine);
    }
    return g->trace;
}
KilnRenderView asked(double x = 100) {
    KilnRenderView v{};
    v.size = sizeof v;
    v.texture = 70;
    v.position[0] = x, v.position[1] = 50, v.position[2] = 200;
    v.rotation[3] = 1;
    v.fov = 1;
    v.features = KILN_RENDER_VIEW_SHADOWS | KILN_RENDER_VIEW_FOG | KILN_RENDER_VIEW_OCCLUSION | KILN_RENDER_VIEW_GRASS;
    v.shadow_maps = 3, v.shadow_size = 512, v.occlusion_scale = 0.5f;
    v.detail[0] = 16, v.detail[1] = 64, v.detail[2] = 96;
    return v;
}
KilnRenderViewState state(KilnHandle h) {
    KilnRenderViewState s{};
    s.size = sizeof s;
    CHECK(view_read(g_mod, h, &s) == KILN_OK);
    return s;
}
KilnHandle set(const KilnRenderView& v, KilnHandle h = 0) {
    KilnHandle out = 0;
    CHECK(view_set(g_mod, h, &v, &out) == KILN_OK && out);
    return out;
}
unsigned live(KilnHandle h, unsigned most = 4000) {
    unsigned n = 0;
    for (; n != most && state(h).state != KILN_RENDER_VIEW_LIVE; ++n) frame();
    CHECK(state(h).state == KILN_RENDER_VIEW_LIVE);
    if (state(h).state != KILN_RENDER_VIEW_LIVE) std::printf("  state %u, reason %u: %s\n", state(h).state, state(h).reason, state(h).detail);
    return n;
}
void nothing_left() {
    for (const auto& s : g_game.slots) CHECK(!s.content.objects && !s.content.plants && !s.content.actors);
    CHECK(g_links.empty() && !g_memory_links && !g_leases && g_fed.empty() && !memory().held() && !scenes().counts().views());
    CHECK(g->views.size() == (g->player ? 1u : 0u));
}

#include "second_view_content_fixture.h"
#include "second_view_actor_fixture.h"

// Real view lifetime, with the checked stores and typed renderer calls from the content fixtures.
enum class Exit { close, retire, world, lost_and_quit, content_fault };
void populated(Exit how) {
    using namespace furniture;
    auto v = asked(1);
    v.position[1] = v.position[2] = 0;
    auto h = set(v);
    live(h);
    Models a, b;
    own = &b;
    Rig src(a), dst(b);
    target = &dst;
    Block body(128), skeleton(64);
    model(body, 77);
    skeleton.set(0, Guid{8, skeleton.at()});
    expected_x = 1;
    src.add(0, skeleton.at(), 0, 2, body.at(), 1);
    a.add(5, body.at(), 2);
    for (auto& slot : g_game.slots) if (slot.view) {
        slot.content.calls = {furniture::create, furniture::remove, furniture::move, flag, mark, nullptr, nullptr,
                              new_group, furniture::bind, submit, furniture::destroy};
        b.host = g->views.at(slot.view)->scene.at();
        a.host = g->player->scene.at();
        for (auto* table : {&a, &b}) {
            for (unsigned at : {0x1b0, 0x1b8, 0x1c8, 0x1d0, 0x208, 0x210, 0x3c0, 0x3c8, 0x3e8, 0x3f8, 0x8c0, 0x8c8})
                CHECK(g_mem.put(table->host + at, table->scene.get<uint64_t>(at)));
        }
    }
    frame(6);
    CHECK(std::popcount(b.live) == 3 && state(h).content.actors.shown == 1 && state(h).content.objects.shown == 1);
    const auto count = removed, groups = destroyed;
    if (how == Exit::content_fault) {
        // The host stub maps the Windows fault boundary to a C++ catch.
        const auto logs = g_logged;
        for (auto& slot : g_game.slots) if (slot.view)
            slot.content.calls.pose = [](void*, Id, const Span*) { ++g->faults; throw 1; };
        frame(6);
        CHECK(g->faults == 1 && g_logged == logs + 1 && g_last_line.find("second view content") != std::string::npos);
        CHECK(state(h).state == KILN_RENDER_VIEW_ENDED && g_links.empty() && g_fed.empty());
        for (const auto& s : g_game.slots) CHECK(!s.content.objects && !s.content.plants && !s.content.actors);
        CHECK(removed == count && destroyed == groups && memory().held() == 1);
        return;
    }
    if (how == Exit::close || how == Exit::retire) {
        if (how == Exit::close) CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
        else views_retire(g_mod++);
        frame(6);
        // The player's table outlives these stack fixtures.
        g->player->scene.set(0x1b0, uintptr_t{});
    } else {
        if (how == Exit::lost_and_quit) {
            vkwork::gate.stop();
            frame(4);
            CHECK(state(h).reason == KILN_RENDER_VIEWS_LOST && removed == count);
            views_shutdown();
        }
        close_world();
        if (how == Exit::world) {
            CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
            open_world();
        }
    }
    CHECK(!b.live && removed == count + 3 && destroyed == groups + 1 && std::popcount(a.live) == 3);
    nothing_left();
}

void nobody_asks() {
    CHECK(frame(10) == "TDTDTDTDTDTDTDTDTDTD" && g_links.empty() && !g_scopes && !g->requests);
    CHECK(!content_queries && !table_reads);
    KilnHandle h = 0;
    const auto v = asked();
    views_ready(false);
    CHECK(view_set(g_mod, 0, &v, &h) == KILN_ERR_UNAVAILABLE && !h && g_links.empty());
    views_ready(true);
    auto other = v;
    other.texture = 71;
    CHECK(view_set(g_mod, 0, &other, &h) == KILN_ERR_NOT_FOUND && g_links.empty());
    // one link refused: none stays, and the mod reads why
    g_refused = {"render.view"};
    h = set(v);
    CHECK(g_links.empty() && state(h).reason == KILN_RENDER_VIEWS_UNSUPPORTED && state(h).detail[0]);
    CHECK(frame(5) == "TDTDTDTDTD");
    CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
    g_refused.clear();
    CHECK(!content_queries && !table_reads);
}

void a_life() {
    auto original = asked();
    original.size = offsetof(KilnRenderView, content);
    original.content.omit = UINT32_MAX;  // not in this caller's record
    const KilnHandle h = set(original);
    CHECK(g_links.size() == 7);
    const std::string first = frame();
    CHECK(first == "TcD");  // made after the player's step, nothing of it drawn yet
    CHECK(state(h).state == KILN_RENDER_VIEW_MAKING && g_leases == 1 && g_memory_links == 2 && scenes().counts().active == 1);
    live(h);
    CHECK(!table_reads);  // no model work while the terrain settles
    frame(3);  // its texture gets the first drawing after the terrain stood still
    CHECK(g->lights == 1 && g_fed.count(h) && g_posed && g_scopes == g_posed);
    // the finer walls wait for the tree, and the mesher is back after each of those drawings
    for (auto& [at, w] : g->views) CHECK(w->state.get<uintptr_t>(0x978) == w->mesher.at());

    // One game frame in three: stepped and drawn in the same frame, before the player's; in the others nothing at all.
    const uint32_t asks = g->requests, drawn = g_posed;
    g->told = 0;
    const std::string nine = frame(9);
    CHECK(nine.find("TtdD") != std::string::npos && std::count(nine.begin(), nine.end(), 't') == 3 && std::count(nine.begin(), nine.end(), 'd') == 3);
    CHECK(content_queries > 0 && table_reads > 0);
    CHECK(state(h).content.frame && state(h).content.objects.reasons == KILN_RENDER_VIEW_INVALID);
    KilnRenderViewState old{};
    old.size = offsetof(KilnRenderViewState, content);
    old.content.frame = UINT64_MAX;
    CHECK(view_read(g_mod, h, &old) == KILN_OK && old.content.frame == UINT64_MAX);
    CHECK(std::any_of(g_game.slots.begin(), g_game.slots.end(), [](const auto& s) { return bool(s.content.objects); }));
    CHECK(g_posed == drawn + 3 && g->told == 9 * 16'000'000 && g->requests > asks);
    CHECK(g->mesher_seen > 1);
    const auto s = state(h);
    CHECK(s.used_width == g->used[0] && s.used_height == g->used[1] && s.used_width == 1024 && s.scale == 1);
    CHECK(g->eye.position[0] == fixed(100) && g->eye.position[2] == fixed(200) && std::fabs(g->eye.fov - 1) < 1e-3f && !g->cut);
    CHECK(s.near_plane == g->eye.near_plane && s.far_plane == g->eye.far_plane && !g->lens_x && !g->lens_y);

    auto switched = asked();
    switched.content = {KILN_RENDER_VIEW_NO_OBJECTS | KILN_RENDER_VIEW_NO_ACTORS, 300, 101, 30, 175, 135};
    set(switched, h);
    const auto off = table_reads;
    frame(6);
    CHECK(table_reads == off && state(h).content.actors.reasons == KILN_RENDER_VIEW_DISABLED);
    CHECK(state(h).content.objects.reasons == KILN_RENDER_VIEW_DISABLED && state(h).content.plants.reasons == KILN_RENDER_VIEW_DISABLED);
    // Half the size: the player's own scale stays what the game chose (frame() looks).
    auto v = asked();
    v.flags = KILN_RENDER_VIEW_FIXED;
    v.scale = 0.5f;
    set(v, h);
    frame(6);
    CHECK(state(h).used_width == 512 && state(h).used_height == 384 && !g->updates);
    // Other settings: changed while it lives, with a cut in the next drawing, no new scene.
    v.shadow_maps = 4, v.shadow_size = 1024;
    v.position[0] = 108.5;
    set(v, h);
    frame(12);
    CHECK(g->updates == 1 && state(h).made == 1 && state(h).state == KILN_RENDER_VIEW_LIVE && g->eye.position[0] == fixed(108.5));
    // Hidden: nothing, for as long as it lasts.
    v.flags |= KILN_RENDER_VIEW_HIDDEN;
    set(v, h);
    frame(2);
    const auto reads = table_reads;
    CHECK(frame(60).find_first_of("tdcjx") == std::string::npos);
    CHECK(table_reads == reads);
    v.flags &= ~uint32_t(KILN_RENDER_VIEW_HIDDEN);
    set(v, h);
    CHECK(frame(6).find("td") != std::string::npos);

    // Its end: at once for the mod, for the game once the card is past the last drawing.
    CHECK(view_read(g_mod, h, nullptr) == KILN_OK && view_read(g_mod, h, nullptr) == KILN_ERR_NOT_FOUND);
    const std::string end = frame(6);
    CHECK(std::count(end.begin(), end.end(), 'x') == 1 && end.find_first_of("td") == std::string::npos);
    nothing_left();
    const auto reads_after_close = table_reads;
    CHECK(frame(3) == "TDTDTD");
    CHECK(table_reads == reads_after_close);
}

void an_opening() {
    auto v = asked();
    v.flags = KILN_RENDER_VIEW_CORNERS;
    // An opening 4 m wide and 3 m high, 5 m before the eye and off to one side of it.
    const double c[4][3]{{99, 49, 205}, {103, 49, 205}, {103, 52, 205}, {99, 52, 205}};
    std::memcpy(v.corners, c, sizeof c);
    const KilnHandle h = set(v);
    live(h);
    const uint32_t before = g_logged;
    frame(6);
    CHECK(g->lens_x != 0 && g->lens_y != 0 && g_logged == before);  // both matrices got it, so nothing is said
    CHECK(state(h).shift[0] != 0);
    // The world ends while it is live: it goes before the player's view, and comes back with the next world.
    g->trace.clear();
    close_world();
    CHECK(g->trace == "xX" && g->views.empty() && !g_memory_links && !g_leases);
    CHECK(state(h).state == KILN_RENDER_VIEW_WAITING && state(h).reason == KILN_RENDER_VIEWS_NO_WORLD && g_links.size() == 7);
    open_world();
    live(h);
    CHECK(state(h).made == 2);
    views_retire(g_mod++);  // the next one is another mod: owners are never used again
    frame(6);
    nothing_left();
}

void what_goes_wrong() {
    // Its texture ended (with the last world, or by the mod) before there is a scene: none is made for a picture nobody can see.
    KilnHandle h = set(asked());
    g_texture_there = false;
    CHECK(frame(200).find('c') == std::string::npos && state(h).reason == KILN_RENDER_VIEWS_TEXTURE && !scenes().counts().views());
    CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
    g_texture_there = true;
    // The game does not make it: what was taken for it goes back in the same step, and the reason is there.
    g->refuses_create = true;
    h = set(asked());
    CHECK(frame() == "TcD" && state(h).reason == KILN_RENDER_VIEWS_FAILED && !g_leases && !g_memory_links && !scenes().counts().views());
    g->refuses_create = false;
    live(h);
    // No image for it in this frame, or a frame that is not the player's: stepped, not drawn, the player's as always.
    g_target_ready = false;
    CHECK(frame(9).find('d') == std::string::npos);
    g_target_ready = true, g_identifies = false;
    CHECK(frame(9).find('d') == std::string::npos);
    g_identifies = true;
    CHECK(frame(9).find('d') != std::string::npos);
    // The card that hung, with the upscaler the player chose since: neither stepped nor drawn.
    g_room.conflict = true;
    CHECK(frame(9).find_first_of("td") == std::string::npos && state(h).reason == KILN_RENDER_VIEWS_DEVICE);
    g_room.conflict = false;
    // A clock that moved does not say the scene was ready.
    g->scene_ready = false;
    CHECK(frame(9).find('d') == std::string::npos);
    g->scene_ready = true;
    g->fill_during_step = true;
    CHECK(frame(3).find('d') == std::string::npos && state(h).reason == KILN_RENDER_VIEWS_LIMIT);
    g->fill_during_step = false;
    g->root.set<uint32_t>(0x44, 0);
    CHECK(frame(6).find('d') != std::string::npos);
    // Its texture goes between the step and the drawing. Its scene must drain too.
    g->dispose_during_step = true;
    CHECK(frame(9).find('d') == std::string::npos && !scenes().counts().views() && !g_leases && !g_memory_links);
    g->dispose_during_step = false;
    g_texture_there = true;
    CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
    frame(6);
    nothing_left();
    // A view that shares the player's mesher is neither stepped nor drawn.
    const auto requests = g->requests;
    g->share_mesher = true;
    h = set(asked());
    CHECK(frame(200).find_first_of("jtd") == std::string::npos && state(h).reason == KILN_RENDER_VIEWS_LAYOUT);
    CHECK(g->requests == requests);
    g->share_mesher = false;
    CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
    frame(6);
    nothing_left();
}

void before_drawing() {
    // A worker may still be busy on a view rejected just after creation.
    g->workers = 2;
    g->no_tree = true;
    auto h = set(asked());
    CHECK(frame(150).find_first_of("xjtd") == std::string::npos && memory().held() == 1);
    CHECK(state(h).reason == KILN_RENDER_VIEWS_FAILED);
    g->no_tree = false;
    g->workers = 0;
    CHECK(frame(3).find('x') != std::string::npos);
    live(h);
    // The step can change the parts that drawing would write through.
    g->alias_during_step = true;
    CHECK(frame(3).find('d') == std::string::npos);
    g->alias_during_step = false;
    CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
    frame(6);
    nothing_left();
    // The player's view is never ours to destroy, even in a bad answer from creation.
    g->return_player = true;
    h = set(asked());
    CHECK(frame() == "TcD" && state(h).reason == KILN_RENDER_VIEWS_LAYOUT);
    g->return_player = false;
    CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
    frame(6);
    nothing_left();
}

void worker_and_memory() {
    auto v = asked();
    auto h = set(v);
    live(h);
    frame(6);
    auto before = state(h);
    const uint32_t updates = g->updates;
    const unsigned reads = g_pool.reads;
    g_pool.available = kKeepFree + 1024;
    v.shadow_size = 4096;
    set(v, h);
    frame(12);
    CHECK(g_pool.reads == reads + 1 && g->updates == updates);
    CHECK(state(h).reason == KILN_RENDER_VIEWS_MEMORY && state(h).detail[0] && state(h).drawn == before.drawn);
    CHECK(g_fed.count(h) && g_leases == 1 && memory().held() == 1);
    g_pool.available = 8ull << 30;
    frame(80);
    CHECK(g->updates == updates + 1 && state(h).reason == KILN_RENDER_VIEWS_OK && state(h).drawn > before.drawn);
    const unsigned after = g_pool.reads;
    g_pool.available = 0;
    set(asked(), h);
    frame(10);
    CHECK(g_pool.reads == after && g->updates == updates + 2);
    g_pool.available = 8ull << 30;
    CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
    for (uint32_t bit : {1u, 2u, 4u, 8u}) {
        g->workers = bit;
        const auto polls = g->polls;
        CHECK(frame(42).find('x') == std::string::npos && g->polls > polls && memory().held() == 1);
    }
    g->workers = 0;
    CHECK(frame(2).find('x') != std::string::npos);
    nothing_left();
}

void texture_gone_while_hidden() {
    auto v = asked();
    v.flags |= KILN_RENDER_VIEW_HIDDEN;
    const auto h = set(v);
    frame(20);
    g_texture_there = false;
    frame(12);
    CHECK(!memory().held() && g_links.empty() && !scenes().counts().views());
    CHECK(state(h).state == KILN_RENDER_VIEW_ENDED && state(h).reason == KILN_RENDER_VIEWS_TEXTURE);
    g_texture_there = true;
    CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
    frame(5);
    nothing_left();
}

// Each test starts a fresh process. A caught exception can leave any of the renderer's locks held.
void fault_once(std::string_view name) {
    const std::map<std::string_view, uint32_t> ids{
        {"viewQuiet", gr::viewQuiet::kStableId},
        {"viewCreate", gr::viewCreate::kStableId}, {"sceneBind", gr::sceneBind::kStableId}, {"sceneTick", gr::sceneTick::kStableId},
        {"sceneReady", gr::sceneReady::kStableId}, {"sceneEnvironment", gr::sceneEnvironment::kStableId},
        {"viewUpdate", gr::viewUpdate::kStableId}, {"terrainRequest", gr::terrainRequest::kStableId}, {"viewDestroy", gr::viewDestroy::kStableId},
    };
    auto v = asked();
    auto h = set(v);
    const bool closing = name == "viewDestroy" || name == "viewQuiet";
    if (closing || name == "viewUpdate") {
        live(h);
        if (closing) CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
        else v.shadow_maps = 4, set(v, h);
    }
    const auto logs = g_logged;
    g->fault = ids.at(name);
    for (int j = 0; !g->faults && j != 40; ++j) frame();
    CHECK(g->faults == 1 && g_logged == logs + 1 && g_last_line.find(name) != std::string::npos);
    for (const auto& s : g_game.slots) CHECK(!s.content.objects && !s.content.plants && !s.content.actors);
    CHECK(g_links.empty() && g_fed.empty() && memory().held() == 1 && scenes().counts().views() == 1);
    const auto calls = g->calls;
    g->fault = 0;
    g_ms += 100000;
    CHECK(frame(6).find_first_of("cjtdx") == std::string::npos);
    if (!closing) {
        CHECK(state(h).state == KILN_RENDER_VIEW_ENDED && state(h).reason == KILN_RENDER_VIEWS_FAILED);
        CHECK(std::string_view(state(h).detail).find(name) != std::string_view::npos);
        CHECK(view_read(g_mod, h, nullptr) == KILN_OK);
    }
    views().world_ends();
    h = set(asked());
    frame(6);
    CHECK(state(h).state == KILN_RENDER_VIEW_ENDED && state(h).reason == KILN_RENDER_VIEWS_FAILED);
    CHECK(g->calls == calls && g_logged == logs + 1 && g_links.empty() && memory().held() == 1 && scenes().counts().views() == 1);
}
}  // namespace

int main(int argc, char** argv) {
    Engine engine;
    g = &engine;
    // the renderer's own numbers
    engine.root.set(0, engine.pool.at());
    engine.root.set(8, engine.tasks.at());
    engine.tasks.set(0x10, std::array<uint32_t, 2>{48, 29});
    engine.root.set(0x20, std::array<uint64_t, 2>{8, 2});
    engine.root.set(0x40, std::array<uint32_t, 2>{8, 0});
    engine.pool.set(0x10, uintptr_t(kPoolName));
    engine.pool.set<uint64_t>(0x18, sizeof kPoolName - 1);
    kphoto::View eye{};
    eye.rotation[3] = eye.scale[0] = eye.scale[1] = eye.scale[2] = 1;
    eye.near_plane = 0.1f, eye.far_plane = 4000, eye.fov = 0.9f;
    engine.input.set(0x38, eye);
    engine.input.set<uint8_t>(0x298 + 0x18, 1);
    engine.input.set<uint8_t>(0x326, 1);
    engine.input.set<uint8_t>(0x285, 1);

    KilnGateFunctionsApi gate{};
    gate.header.size = sizeof gate;
    gate.address = [](uint32_t id) -> uintptr_t { return id; };
    gate.state = [](uint32_t) { return uint32_t(KILN_GF_STATE_RESOLVED); };
    gate.call = &gate_call;
    gate.unsubscribe = [](KilnHandle h) -> KilnResult { CHECK(g_links.erase(h) == 1); return KILN_OK; };
    gate.wrap = [](KilnOwner, uint32_t id, const KilnHookOrder*, void* fn, void** next, KilnHandle* out) -> KilnResult {
        CHECK(kNames.count(id));
        return put_in(kNames.at(id), fn, next, out);
    };
    gate.wrap_call = [](KilnOwner, KilnStr name, const KilnHookOrder* order, void* fn, void** next, KilnHandle* out) -> KilnResult {
        CHECK(order->priority == INT32_MIN);
        return put_in(std::string(name.ptr, name.len), fn, next, out);
    };
    gfn::bind(&gate);
    KilnApi api{};
    api.feature = [](KilnStr name) {
        if (std::string_view(name.ptr, name.len).starts_with("render.view_")) ++content_queries;
        return true;
    };
    api.constant = [](KilnStr key, int64_t* out) -> KilnResult {
        const auto p = kPlaces.find(std::string_view(key.ptr, key.len));
        CHECK(p != kPlaces.end());
        return p == kPlaces.end() ? KILN_ERR_NOT_FOUND : (*out = p->second, KILN_OK);
    };
    kui::g_api = &api;

    reserve().start(1, true);
    reserve().renderer(0, 0, 4, 8, 0);
    open_world();
    if (argc > 1) {
        views_ready(true);
        if (std::string_view(argv[1]) == "content") populated(Exit::content_fault);
        else fault_once(argv[1]);
        std::printf("fault in %s: %u checks, %u failed\n", argv[1], checks, failed);
        return failed ? 1 : 0;
    }
    nobody_asks();
    a_life();
    furniture::run();
    furniture::actors();
    an_opening();
    what_goes_wrong();
    before_drawing();
    worker_and_memory();
    texture_gone_while_hidden();
    for (auto how : {Exit::close, Exit::retire, Exit::world, Exit::lost_and_quit}) populated(how);
    std::printf("second view over the game's side: %u checks, %u failed\n", checks, failed);
    return failed ? 1 : 0;
}
