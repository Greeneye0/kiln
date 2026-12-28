// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// kiln.render v2's outlines (native/core/abi/services/kiln_render.h "Outlines"): an entity's model drawn with the game's
// own highlight. The logic is outline_core.h (host-tested); this file is the glue to the game:
//  - sigdb client.d/outline.json (feature ui.world_outline): the renderer's SetGroups and Instance, the RenderScene ->
//    renderer offset, the instance's group byte, the palette's two conversions of Group1 and of Group2;
//  - on the first request (main thread, the client world's Pre): checked mid hooks right after those four calls, one per
//    step, which hand the renderer Kiln's colour for its groups; then an After stage on the client world's
//    dynamic_render_model (kiln.world game_program_wrap), removed again when nothing is left to show or give back;
//  - each client Pre: ends (world, owner, expiry, despawn), the entities' model handles (kiln.world's verified ECS reads
//    of keen::ecs::ModelComponent, kept between steps by outline_core's ModelCache), the plan and the palette words;
//  - the stage (the world's thread, inside dynamic_render_model, which holds the RenderScene): outline_core's apply with
//    the game's Instance and SetGroups, once per client step (and, with mods first, again in each slice that holds an
//    outlined entity).
//  - (kiln.render v5, 0.2.0-dev.32.13) the shapes of through-walls requests: in the same stage, the model instance of each
//    entity a THROUGH_WALLS request names (sigdb feature ui.world_outline.mesh: the instance's resource, its model and
//    its pose, as GreeneyeDS' Quick Deposit and Find read them) with kiln.types' layouts of keen::RenderModel and
//    keen::WorldTransform; outline_core.h read_shape. Kiln.Ui decodes and draws them (UiMeshSilhouette.cs). Not for an
//    entity whose THROUGH_WALLS requests all have KILN_RENDER_OUTLINE_NO_SHAPES (v9, 0.2.0-dev.32.28: Kiln.Ui's Box
//    silhouette draws no model): nothing of its instance is read.
//  - (1.0) more colours at once: while the outlines want more than two (colour, pulse) pairs, checked taps replace the
//    converted float4 of Group3 and Group4 (leaving the calls and resource untouched for GreeneyeDS' tools).
//    An observer on SetGroups notes which groups other tools set
//    (OtherTools). Both go again some seconds after two pairs are enough.
//  - (1.0) another tool that redirected a conversion call of Group1 or Group2 lights models with that group: while such a
//    redirect is there, the observer runs from Kiln's first outline on, and a group with one of the tool's models in it is
//    the tool's (usable_slots). Without a redirect: no observer, only a look at the four calls every kLookSteps steps.
//  - (1.0) living copies (KILN_RENDER_OUTLINE_COPY): the stage makes, binds and removes them (outline_core's Copies); a
//    before-hook on render.instanceStage, there only while copies are, places them with this frame's camera.
// RE: docs/re/client-render.md "Highlight groups (outlines)". The approach follows GreeneyeDS' Quick Deposit and Find
// (MIT, CREDITS.md); Kiln adds nothing at a fixed offset: every address and offset comes from sigdb for this build.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <bit>
#include <cstdio>
#include <cmath>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "game_functions/render.g.h"
#include "kiln_game_enum.hpp"  // kiln.types by name: the model's and the pose's layouts (shapes, v5)
#include "kiln_hook.hpp"       // kiln::hooks_v2 for OwnedMem read_owned
#include "outline_core.h"
#include "outline_mem.h"
#include "services/kiln_caps.h"
#include "services/kiln_render.h"
#include "services/kiln_world.h"
#include "ui.h"

namespace {
using namespace kui;

// ---- what sigdb found for this build (plugin main) ----
struct Span {
    const void* data;
    uint64_t count;
};
int64_t g_group_off = 0, g_renderer_off = 0;
const char* const kSiteNames[4] = {"outline/Palette0.Group1Linear", "outline/Palette0.Group2Linear",
                                   "outline/Palette1.Group1Linear", "outline/Palette1.Group2Linear"};
bool g_resolved = false;
// mesh shapes (v5): sigdb's three constants (plugin main), kiln.types' layouts (at the first use, kiln.types loads later)
kout::ShapeLayout g_shape_layout;
bool g_shape_sigdb = false;
std::atomic<int> g_shape_phase{0};  // 0 not resolved yet, 1 ready, 2 off (g_shape_detail says why)
const KilnHooksApi* g_read_hooks = nullptr;  // kiln.hooks, for the shape reads (set with g_shape_phase 1)
const KilnGateApi* g_read_gate = nullptr;    // kiln.gate, whether a refused read was the frame budget (may be null)
std::atomic<bool> g_shape_budget{false};     // a step's shape reads were cut short by the frame budget (main logs it once)
bool g_shape_budget_logged = false;          // main thread
std::mutex g_shape_mu;              // resolving, g_shape_detail
std::string g_shape_detail = "the game's model instances are not found on this build (feature ui.world_outline.mesh off)";
struct Heads {
    uint64_t session = 0;
    std::unordered_map<KilnEntity, kout::HeadCache> entries;  // the world's thread only
};
// Main can retire the old world's/last owner's heads without touching a map in use by the stage.
std::atomic<std::shared_ptr<Heads>> g_heads{std::make_shared<Heads>()};
std::atomic<bool> g_shape_fault{false};
bool g_was_live = false;  // main thread
std::atomic<uint64_t> g_head_reads{0};

// ---- state ----
enum Phase : int { kIdle = 0, kHooking = 1, kReady = 2, kFailed = 3 };
std::atomic<int> g_phase{kIdle};
std::mutex g_detail_mu;
std::string g_detail;  // why off or failed
kout::Book g_book;
std::atomic<int> g_setting{kout::kGameFirst};
std::atomic<uint64_t> g_slots[kout::kSlots] = {};  // the palette words of groups 4 to 7 (outline_core slot_word)
struct OutlineSubs {
    kiln::gate::functions::Subscription palette[4];
    kiln::gate::functions::Subscription entries[4], groups;  // 1.0: groups 6 and 7 (g_wide)
    kiln::gate::functions::Subscription place;                // 1.0: render.instanceStage, while there are copies
};
OutlineSubs& outline_subs() {
    static auto* s = new OutlineSubs;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
const KilnGateFunctionsApi* outline_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return kiln::gate::functions::bind_from(g_api);
    }
    return nullptr;
}
int g_hooks_in = 0, g_hook_tries = 0;  // main thread

// ---- 1.0: groups 6 and 7 (more than two colours at once) ----
enum Wide : int { kNarrow = 0, kWidening = 1, kWatching = 2, kWide = 3, kWideOff = 4 };
constexpr int kWatchSteps = 3;          // the setter is watched this long before Kiln takes a group of it
constexpr int kWideIdleSteps = 300;     // Kiln's own groups are enough for this many steps: the hooks go again
constexpr int kLookSteps = 30;          // how often Kiln looks whether a tool redirected the calls of its own two groups
bool g_wide_sigdb = false;
uintptr_t g_convert = 0, g_colour_calls[kout::kSlots][2] = {};  // resolved once: each group's call in the two functions
std::atomic<int> g_wide{kNarrow};       // main thread writes
int g_wide_tries = 0, g_wide_idle = 0;  // main thread
// main thread: a tool redirected a call of Kiln's own two groups (look_at_calls), and which of 6 and 7 it or another did
bool g_looked = false, g_shared = false;
uint8_t g_given = 0;
int g_watch_tries = 0, g_watch_steps = 0, g_watch_rc = 0;  // the observer on SetGroups: steps since it is in
bool g_watch_off = false;
std::atomic<uint32_t> g_taken{0};       // of the four groups, how many another tool has now
kout::OtherTools g_tools;
std::mutex g_wide_mu;
std::string g_wide_detail;              // why there are only two colours
thread_local const Span* t_own_groups = nullptr;  // only this call, not a nested tool call

// ---- 1.0: living copies ----
bool g_copy_sigdb = false;
int64_t g_inst_binding = 0, g_model_guid = 0;
uint64_t g_model_radius = 0;            // keen::RenderModel.wholeModelRadius (kiln.types)
std::atomic<int> g_copy_phase{0};       // 0 not resolved yet, 1 ready, 2 off (g_copy_detail says why)
std::mutex g_copy_detail_mu;
std::string g_copy_detail = "the game's functions for a second model instance are not found on this build (feature ui.world_outline.copies off)";
std::mutex g_copy_mu;                   // g_copies, g_moves, g_jumps
kout::Copies g_copies;
kout::CopyMoves g_moves, g_jumps;
std::atomic<uint32_t> g_copy_live{0};
std::atomic<bool> g_copy_fault{false};
int g_place_tries = 0, g_place_idle = 0;  // main thread
uint32_t g_health_hash = 0;
struct HealthSnapshot {
    uint32_t health, health_max;  // verified against keen::ecs::NetworkHealth before use
};
std::once_flag g_start_once;
std::mutex g_pre_mu;
KilnHandle g_pre_sub = 0;
const KilnWorldApi* g_world = nullptr;
uint32_t g_model_hash = 0;
// the stage (main thread decides; the world's thread runs it)
KilnHandle g_wrap = 0;
std::atomic<bool> g_wrapped{false};
std::atomic<int32_t> g_scene_slot{-1};
uint32_t g_wrap_tries = 0;
// The stage needs only the RenderScene. dynamic_render_model has no slice in a world where no body has one of its five
// components, so the two programs that run over bodies every step give it then (docs/re/models.md section 10).
struct Spare {
    const char* program;
    int32_t when;
    std::atomic<int32_t> scene{-1};
    KilnHandle wrap = 0;  // as g_wrap
};
Spare g_spares[2] = {{"move_model", KILN_WRAP_AFTER}, {"pose_model_2", KILN_WRAP_BEFORE}};
std::mutex g_plan_mu;
std::shared_ptr<const kout::Plan> g_plan;
std::mutex g_res_mu;
uint64_t g_res_gen = 0;
std::vector<uint8_t> g_res;
bool g_res_new = false;
std::atomic<uint64_t> g_sets{0}, g_steps{0}, g_last_step{~uint64_t{0}};
std::atomic<uint32_t> g_applied_count{0};
std::atomic<bool> g_stage_fault{false};
kout::Applied g_applied;  // the world's thread only
std::atomic<uint64_t> g_off_thread{0};  // slices the stage left because they ran off the world's thread
void unwrap_spares() {
    for (Spare& s : g_spares) {
        if (s.wrap) g_world->game_program_unwrap(s.wrap);
        s.wrap = 0;
    }
}
// the client world's entities (main thread)
struct Seen {
    KilnObjectRef ref{};
    bool open = false;
};
std::unordered_map<KilnEntity, Seen> g_seen;
kout::ModelCache g_models;
uint64_t g_session = 0, g_pre = 0;
// kiln.world's client-world reads this Pre: one answered UNAVAILABLE / one worked. UNAVAILABLE is also what a world
// that is not there yet (or no longer) answers, so outlines fail only after every read answered it for kReadsOffMs.
bool g_read_unavailable = false, g_read_ok = false;
uint64_t g_unavailable_since = 0;
constexpr uint64_t kReadsOffMs = 10000;
constexpr uint64_t kEpoch = 1;
bool g_logged_off_thread = false;

void set_detail(const std::string& s) {
    std::lock_guard lk(g_detail_mu);
    g_detail = s;
}

bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }
KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

// The mechanism stopped. The next client Pre handles retirement on the world thread.
void fail(const std::string& why) {
    if (g_phase.exchange(kFailed) == kFailed) return;
    set_detail(why);
    logf(KILN_LOG_ERROR, "render: outlines are off: %s", why.c_str());
    for (auto& w : g_slots) w.store(0);
    g_book.end_all(KILN_RENDER_OUTLINE_FAILED);
    if (g_wrap && g_world) {  // fail() runs on the main thread or in a caller's thread, never inside the stage
        g_world->game_program_unwrap(g_wrap);
        g_wrap = 0;
        g_wrapped.store(false);
    }
    unwrap_spares();  // also when check_stage has let go of a stopped g_wrap
    if (const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), 1)))
        caps->report(g_owner, ks("ui.world_outline"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, KilnStr{why.data(), why.size()});
}

// ---- guarded memory reads (nothing with a destructor in these frames); game calls go through kiln.gate.functions ----
bool call_instance(uintptr_t renderer, uint32_t handle, uint8_t** out) {
    const auto res = kiln::gate::functions::render::outlineInstance::call(g_owner, reinterpret_cast<void*>(renderer), handle, true);
    if (!res.ok()) return false;
    *out = static_cast<uint8_t*>(res.value);
    return true;
}
bool seh_byte(const uint8_t* p, uint8_t* out) {
    __try {
        *out = *p;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_ptr(uintptr_t p, uintptr_t* out) {
    __try {
        *out = *reinterpret_cast<const uintptr_t*>(p);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool call_set_groups(uintptr_t renderer, const Span* h, const Span* g) {
    const auto* previous = t_own_groups;
    t_own_groups = h;
    const bool ok = kiln::gate::functions::render::outlineSetGroups::call(g_owner, reinterpret_cast<void*>(renderer), h, g).ok();
    t_own_groups = previous;
    return ok;
}
bool seh_copy(void* to, uintptr_t from, size_t n) {
    __try {
        std::memcpy(to, reinterpret_cast<const void*>(from), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// kiln.types' layouts for the shapes, once kiln.types is here (any thread). True when shapes can be read.
bool shapes_ready() {
    const int phase = g_shape_phase.load();
    if (phase) return phase == 1;
    std::lock_guard lk(g_shape_mu);
    if (g_shape_phase.load()) return g_shape_phase.load() == 1;
    if (!g_shape_sigdb) {
        g_shape_phase.store(2);
        return false;
    }
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) {  // kiln.types loads after some services: asked again at the next use
        g_shape_detail = "kiln.types is not loaded (yet)";
        return false;
    }
    const KilnHooksApi* hooks = kiln::hooks_v2(g_api);
    if (!kout::OwnedMem::usable(hooks)) {  // the shapes' reads are core's checked read (outline_mem.h)
        g_shape_detail = "kiln.hooks has no read_owned (an older kiln-core)";
        logf(KILN_LOG_WARN, "render: mesh silhouettes are off: %s", g_shape_detail.c_str());
        g_shape_phase.store(2);
        return false;
    }
    g_read_hooks = hooks;
    g_read_gate = static_cast<const KilnGateApi*>(g_api->service(ks(KILN_GATE_SERVICE), KILN_GATE_VERSION));
    using kiln::game_enum::field;
    kout::ShapeLayout& l = g_shape_layout;
    uint64_t off = 0, pos = 0, rot = 0, scl = 0;
    uint32_t sz = 0;
    const char* missing = nullptr;
    auto need = [&](bool ok, const char* what) {
        if (!ok && !missing) missing = what;
    };
    l.model_size = kiln::game_enum::type_size(t, "keen::RenderModel");
    l.mesh_size = kiln::game_enum::type_size(t, "keen::RenderModelMesh");
    l.lod_size = kiln::game_enum::type_size(t, "keen::RenderModelLod");
    l.pose_size = kiln::game_enum::type_size(t, "keen::WorldTransform");
    need(l.model_size && l.mesh_size && l.lod_size && l.pose_size, "keen::RenderModel, RenderModelMesh, RenderModelLod or WorldTransform");
    need(field(t, "keen::RenderModel", "meshes", &l.meshes, &sz), "keen::RenderModel.meshes");
    need(field(t, "keen::RenderModel", "lods", &l.lods, &sz), "keen::RenderModel.lods");
    need(field(t, "keen::WorldTransform", "position", &pos, &sz), "keen::WorldTransform.position");
    need(field(t, "keen::WorldTransform", "orientation", &rot, &sz), "keen::WorldTransform.orientation");
    need(field(t, "keen::WorldTransform", "scale", &scl, &sz), "keen::WorldTransform.scale");
    const char* const xyz[3] = {"x", "y", "z"};
    const char* const xyzw[4] = {"x", "y", "z", "w"};
    for (int k = 0; k < 3; ++k) {
        need(field(t, "keen::WorldPosition", xyz[k], &off, &sz), "keen::WorldPosition.x/y/z");
        l.pos[k] = pos <= kout::kMaxHead && off <= kout::kMaxHead ? pos + off : UINT64_MAX;
        need(field(t, "keen::float3", xyz[k], &off, &sz), "keen::float3.x/y/z");
        l.scl[k] = scl <= kout::kMaxHead && off <= kout::kMaxHead ? scl + off : UINT64_MAX;
    }
    for (int k = 0; k < 4; ++k) {
        need(field(t, "keen::Quaternion", xyzw[k], &off, &sz), "keen::Quaternion.x/y/z/w");
        l.rot[k] = rot <= kout::kMaxHead && off <= kout::kMaxHead ? rot + off : UINT64_MAX;
    }
    if (missing || !l.ok()) {
        g_shape_detail = std::string("kiln.types has no usable ") + (missing ? missing : "model or pose layout") + " on this build";
        logf(KILN_LOG_WARN, "render: mesh silhouettes are off: %s", g_shape_detail.c_str());
        g_shape_phase.store(2);
        return false;
    }
    g_shape_detail.clear();
    g_shape_phase.store(1);
    return true;
}

// The stage's shape reads (the world's thread, first slice of a step): every shown through-walls target's instance, except
// the ones whose requests all carry KILN_RENDER_OUTLINE_NO_SHAPES (Kiln.Ui's Box silhouette needs no model).
void read_shapes(uintptr_t renderer, const kout::Plan& plan, const std::vector<uint8_t>& res, uint64_t step) {
    if (g_shape_phase.load() != 1) return;
    auto heads = g_heads.load();
    if (heads->session != plan.session) {
        heads->entries.clear();
        heads->session = plan.session;
    }
    std::unordered_map<KilnEntity, kout::Shape> shapes;
    kout::OwnedMem mem(g_read_hooks, g_owner);
    for (size_t i = 0; i < plan.targets.size() && i < res.size(); ++i) {
        const kout::Target& t = plan.targets[i];
        if (!kout::reads_shape(t, res[i])) continue;  // not shown, or every request on it has NO_SHAPES (the Box skip): no read
        uint8_t* inst = nullptr;
        if (shapes.size() >= kout::kMaxShapes) break;
        bool faulted = !call_instance(renderer, t.model, &inst);
        if (!faulted && !inst) continue;
        kout::Shape sh;
        bool copied = false;
        if (!faulted) kout::read_shape(mem, g_shape_layout, reinterpret_cast<uintptr_t>(inst), heads->entries[t.entity], sh, &copied, &faulted);
        if (faulted && kout::budget_spent(g_read_gate, g_owner, KILN_WORLD_CLIENT)) {
            // kiln.ui's frame-read budget, made strict by the operator, is spent: not the memory's fault. This step keeps
            // what it read and the last step's shapes of the rest; shapes stay on (review-outline-read)
            g_shape_budget.store(true, std::memory_order_relaxed);
            g_book.set_shapes(std::move(shapes), true);
            return;
        }
        if (faulted) {
            g_shape_phase.store(2);  // outline_shape answers OFF immediately; main publishes the reason next Pre
            g_shape_fault.store(true);
            g_heads.store(std::make_shared<Heads>());
            g_book.set_shapes({});
            return;
        }
        if (copied) g_head_reads.fetch_add(1, std::memory_order_relaxed);
        sh.step = static_cast<uint32_t>(step);
        shapes.emplace(t.entity, std::move(sh));
    }
    std::erase_if(heads->entries, [&](const auto& kv) { return !shapes.count(kv.first); });
    g_book.set_shapes(std::move(shapes));
}

struct GameIo final : kout::RendererIo {
    uintptr_t renderer;
    bool faulted = false;
    explicit GameIo(uintptr_t r) : renderer(r) {}
    int group(uint32_t model) override {
        if (!model || faulted) return -1;
        uint8_t* inst = nullptr;
        uint8_t g = 0;
        if (!call_instance(renderer, model, &inst)) return faulted = true, -1;
        if (!inst) return -1;  // destroyed (hidden, streamed out, remade): the handle's generation no longer matches
        if (!seh_byte(inst + g_group_off, &g)) return faulted = true, -1;
        return g;
    }
    void set(const uint32_t* models, const uint8_t* groups, size_t n) override {
        if (faulted) return;
        const Span h{models, n}, g{groups, n};
        if (!call_set_groups(renderer, &h, &g)) faulted = true;
    }
    void foreign(uint32_t model, uint8_t group) override { g_tools.seen(&model, &group, 1); }
    bool other_tool(uint32_t model) override { return g_tools.holds(model); }
};

// ---- 1.0: living copies: the game's side ----
struct GameCopyIo final : kout::CopyIo {
    uintptr_t renderer;
    bool faulted = false;
    explicit GameCopyIo(uintptr_t r) : renderer(r) {}
    bool failed() const override { return faulted; }
    uintptr_t instance(uint32_t handle) override {
        uint8_t* inst = nullptr;
        if (!handle || faulted) return 0;
        if (!call_instance(renderer, handle, &inst)) return faulted = true, 0;
        return reinterpret_cast<uintptr_t>(inst);
    }
    // Plain guarded reads of a live instance (the renderer just checked the handle's generation)
    bool source(uintptr_t inst, kout::CopySource& out) override {
        uintptr_t model = 0;
        if (!seh_copy(&out.resource, inst + g_shape_layout.inst_resource, sizeof out.resource) || !out.resource ||
            !seh_copy(&out.binding, inst + g_inst_binding, sizeof out.binding) ||
            !seh_copy(out.pose.data(), inst + g_shape_layout.inst_pose, out.pose.size()) ||
            !seh_copy(out.guid, out.resource + g_model_guid, sizeof out.guid) ||
            !seh_copy(&model, out.resource + g_shape_layout.res_model, sizeof model) || !model) return false;  // not loaded yet
        return seh_copy(&out.radius, model + g_model_radius, sizeof out.radius) && std::isfinite(out.radius);
    }
    uint32_t create(const uint8_t guid[16], const kout::CopyPose& pose) override {
        if (faulted) return 0;
        uint8_t id[16];
        kout::CopyPose at = pose;
        std::memcpy(id, guid, sizeof id);
        const auto res = kiln::gate::functions::render::createInstance::call(g_owner, reinterpret_cast<void*>(renderer), id, at.data());
        if (!res.ok()) return faulted = true, 0;
        return res.value;
    }
    void remove(const uint32_t* handles, size_t n) override {
        if (faulted) return;
        Span h{handles, n};
        if (!kiln::gate::functions::render::removeInstances::call(g_owner, reinterpret_cast<void*>(renderer), &h).ok()) faulted = true;
    }
    void bind(uint32_t handle, uint32_t binding) override {
        if (faulted) return;
        const Span h{&handle, 1};
        if (!kiln::gate::functions::render::instanceBind::call(g_owner, reinterpret_cast<void*>(renderer), &h, binding).ok()) faulted = true;
    }
    void group(uint32_t handle, uint8_t group) override {
        if (faulted) return;
        const Span h{&handle, 1}, g{&group, 1};
        if (!call_set_groups(renderer, &h, &g)) faulted = true;
    }
};

void copies_off(const char* why) {
    {
        std::lock_guard lk(g_copy_detail_mu);
        g_copy_detail = why;
    }
    g_copy_phase.store(2);
    logf(KILN_LOG_WARN, "render: living outline copies are off: %s", why);
}

// What copies need beside sigdb, once kiln.types is here (any thread). True when copies can be made.
bool copies_ready() {
    const int phase = g_copy_phase.load();
    if (phase) return phase == 1;
    if (!g_copy_sigdb) return g_copy_phase.store(2), false;
    if (!shapes_ready()) {  // the pose's layout and the way to the model are the shapes'
        if (g_shape_phase.load() == 2) copies_off("the model instances' layout is not known on this build (feature ui.world_outline.mesh)");
        return false;
    }
    std::lock_guard lk(g_shape_mu);
    if (g_copy_phase.load()) return g_copy_phase.load() == 1;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    uint32_t size = 0;
    uint64_t health = 0, most = 0;
    constexpr uint32_t word = sizeof(uint32_t);
    if (!t || kiln::game_enum::type_size(t, "keen::ecs::NetworkHealth") != sizeof(HealthSnapshot) ||
        !kiln::game_enum::field(t, "keen::ecs::NetworkHealth", "health", &health, &size) ||
        health != offsetof(HealthSnapshot, health) || size != word ||
        !kiln::game_enum::field(t, "keen::ecs::NetworkHealth", "healthMax", &most, &size) ||
        most != offsetof(HealthSnapshot, health_max) || size != word) {
        copies_off("kiln.types has no usable keen::ecs::NetworkHealth on this build (a copy must go when its creature dies)");
        return false;
    }
    if (!kiln::game_enum::field(t, "keen::RenderModel", "wholeModelRadius", &g_model_radius, &size) || size != sizeof(float) ||
        g_model_radius > kout::kMaxHead || g_shape_layout.pose_size != kout::kPoseBytes) {
        copies_off("kiln.types has no usable keen::RenderModel.wholeModelRadius or keen::WorldTransform on this build");
        return false;
    }
    {
        std::lock_guard dk(g_copy_detail_mu);
        g_copy_detail.clear();
    }
    g_copy_phase.store(1);
    return true;
}

// The stage's copies (the world's thread, first slice of a step), after apply().
void step_copies(uintptr_t renderer, const kout::Plan& plan, const std::vector<uint8_t>& res) {
    const bool wanted = std::any_of(plan.targets.begin(), plan.targets.end(), [](const kout::Target& t) { return t.copy; });
    if ((!wanted || g_copy_phase.load() != 1) && !g_copy_live.load()) return;
    // Only this world thread creates or retires instances. Take the batch away from the render hook
    // while the setter may run other observers. No lock spans a call to them.
    kout::Copies batch;
    {
        std::lock_guard lk(g_copy_mu);
        std::swap(batch, g_copies);
    }
    std::unordered_map<KilnEntity, uint32_t> states;
    GameCopyIo io(renderer);
    const bool retiring = g_copy_phase.load() != 1;
    if (retiring) {
        if (batch.renderer() == renderer && batch.session() == plan.session) batch.drop(io);
        else batch.forget();
        // A second refusal must not start an endless per-frame retry loop. Retain the batch
        // for the final generation-checked attempt at world stop.
        if (io.failed()) logf(KILN_LOG_WARN, "render: outline copy removal refused, deferring cleanup to world stop");
    } else {
        batch.step(io, g_shape_layout, renderer, plan, res, states);
        if (io.faulted) {
            g_copy_phase.store(2);
            g_copy_fault.store(true);
            states.clear();
        }
    }
    {
        std::lock_guard lk(g_copy_mu);
        std::swap(batch, g_copies);
        g_copy_live.store(retiring ? 0 : static_cast<uint32_t>(g_copies.size()));
    }
    g_book.set_copies(std::move(states));
}

// The world thread, while this renderer still belongs to the session that created the instances.
void release_models(bool intact) {
    kout::Copies batch;
    {
        std::lock_guard lk(g_copy_mu);
        std::swap(batch, g_copies);
        g_copy_live.store(0);
    }
    if (intact && batch.size() && batch.session() == g_session) {
        GameCopyIo io(batch.renderer());
        batch.drop(io);
    }
    if (intact && g_applied.session == g_session && !g_applied.groups.empty()) {
        GameIo io(g_applied.renderer);
        kout::Plan empty;
        empty.session = g_session;
        std::vector<uint8_t> ignored;
        kout::apply(io, g_applied.renderer, empty, g_applied, ignored, nullptr, true);
    }
    g_applied = {};
    g_applied_count.store(0);
    g_book.set_copies({});
}

// gate: raw-function render/outlineInstance is called at its registered address: its call() belongs to the world's stage,
// and this lookup runs inside the frame's render
uintptr_t seh_instance(uintptr_t fn, uintptr_t renderer, uint32_t handle, bool* faulted) {
    __try {
        return reinterpret_cast<uintptr_t>(reinterpret_cast<void* (*)(void*, uint32_t, bool)>(fn)(reinterpret_cast<void*>(renderer), handle, true));
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *faulted = true;
        return 0;
    }
}

// Right before the renderer packs the frame's instances: the camera of this very frame is selected, every creature stands
// where this frame shows it. The Gate keeps outlineInstance's calls to the world's stage, so the function is called at its
// address here (a lookup in the renderer's table; it changes nothing).
void place_copies(kiln::gate::functions::render::instanceStage::BeforeEvent& ev) {
    namespace gf = kiln::gate::functions;
    if (!g_copy_live.load(std::memory_order_relaxed) || g_copy_phase.load() != 1) return;
    std::unique_lock lk(g_copy_mu, std::try_to_lock);
    if (!lk.owns_lock() || !g_copies.size() || reinterpret_cast<uintptr_t>(ev.scene) != g_copies.renderer()) return;
    const uintptr_t fn = gf::render::outlineInstance::address(outline_gf_api());
    if (!fn) {
        g_copy_phase.store(2);
        g_copy_fault.store(true);
        return;
    }
    double eye[3] = {}, forward[3] = {}, distance = 0;
    const bool camera = render_frame_camera(eye, forward, &distance);
    bool faulted = false;
    g_copies.place(
        g_shape_layout, camera ? eye : nullptr, forward, kout::copy_nearest(distance),
        [&](uint32_t handle) { return faulted ? uintptr_t{0} : seh_instance(fn, g_copies.renderer(), handle, &faulted); },
        [](uintptr_t inst, uintptr_t resource, uint32_t binding, kout::CopyPose& pose) {
            uintptr_t model = 0;
            uint32_t animation = 0;
            return seh_copy(&model, inst + g_shape_layout.inst_resource, sizeof model) && model == resource &&
                   seh_copy(&animation, inst + g_inst_binding, sizeof animation) && animation == binding &&
                   seh_copy(pose.data(), inst + g_shape_layout.inst_pose, pose.size());
        }, g_moves, g_jumps);
    for (const auto* m : {&g_moves, &g_jumps}) {
        if (!m->n || faulted) continue;
        const Span h{m->handles.data(), m->n}, p{m->poses.data(), m->n};
        if (!gf::render::instanceTransform::call(g_owner, ev.scene, &h, &p, m == &g_jumps).ok()) faulted = true;
    }
    if (faulted) {
        // Keep ownership until the world thread can give the instances back.
        g_copy_phase.store(2);
        g_copy_fault.store(true);
    }
}

// ---- 1.0: the groups other tools set, as the renderer's setter gets them ----
constexpr size_t kSeenAtOnce = 64;
size_t seh_groups(const Span* h, const Span* g, uint64_t from, uint32_t* models, uint8_t* groups) {
    __try {
        const uint64_t n = h->count < g->count ? h->count : g->count;
        size_t k = 0;
        for (; k < kSeenAtOnce && from + k < n; ++k) {
            models[k] = static_cast<const uint32_t*>(h->data)[from + k];
            groups[k] = static_cast<const uint8_t*>(g->data)[from + k];
        }
        return k;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}
void on_set_groups(const kiln::gate::functions::render::outlineSetGroups::Event& ev) {
    if (t_own_groups == ev.handles || !ev.handles || !ev.groups) return;
    uint32_t models[kSeenAtOnce];
    uint8_t groups[kSeenAtOnce];
    for (uint64_t at = 0;;) {
        const size_t n = seh_groups(static_cast<const Span*>(ev.handles), static_cast<const Span*>(ev.groups), at, models, groups);
        g_tools.seen(models, groups, n);
        if (n < kSeenAtOnce) return;
        at += n;
    }
}

// Where the game converts each group's colour, and the conversion itself.
void resolve_calls() {
    if (g_api->symbol(ks("outline/ColorConvert"), &g_convert) != KILN_OK) g_convert = 0;
    for (size_t slot = 0; slot < kout::kSlots; ++slot)
        for (int pass = 0; pass < 2; ++pass) {
            char name[64];
            std::snprintf(name, sizeof name, "outline/Palette%d.Group1.Group%zuColourCall", pass, slot + 1);
            if (g_api->symbol(ks(name), &g_colour_calls[slot][pass]) != KILN_OK) g_colour_calls[slot][pass] = 0;
        }
}
// Another tool gives this slot's colour itself, whether it lights a model now or not: it redirected one of the slot's
// conversion calls (Quick Deposit those of Group3, The Worst Map Mod those of Group1 and Group2), or it sits on the
// conversion itself and answers Group4 there (as Find does). Where the calls are not known: Kiln's own two groups are
// not redirected, the other two are.
bool redirected(int slot) {
    if (!g_convert) return slot >= 2;
    for (const uintptr_t at : g_colour_calls[slot]) {
        uint8_t code[5] = {};
        if (!at && slot < 2) continue;
        if (!at || !seh_copy(code, at, sizeof code)) return true;
        int32_t rel = 0;
        std::memcpy(&rel, code + 1, sizeof rel);
        if (code[0] != 0xE8 || at + 5 + static_cast<intptr_t>(rel) != g_convert) return true;
    }
    uint8_t head[2] = {};
    return slot == 3 && (!seh_copy(head, g_convert, sizeof head) || head[0] == 0xE9 || (head[0] == 0xFF && head[1] == 0x25));
}
uint8_t redirected_wide() { return (redirected(2) ? 4 : 0) | (redirected(3) ? 8 : 0); }

// ---- the palette taps (render thread): xmm3 holds the colour the conversion returned ----
// No resource writes, even when the game changes palettes or another tool loads mid-frame. Groups 6 and 7 are left to a tool
// that redirected their call. Groups 4 and 5 are shared with one: its colour stays while a model of its own is in the group.
template <int Slot, typename EventT>
void on_linear(EventT& ev) {
    const uint64_t w = g_slots[Slot].load(std::memory_order_relaxed);
    if (!(w & kout::kSlotOn) || !(g_tools.free_slots() & (1u << Slot)) || (Slot >= 2 && redirected(Slot))) return;
    const auto colour = kout::palette_linear(kout::palette_value(w, 0, GetTickCount64()));
    std::memcpy(&ev.linear, colour.data(), sizeof colour);
}

// main thread. Kiln hooks the place after the calls, so what it reads here is the game's or another tool's.
void look_at_calls() {
    if (g_looked && g_pre % kLookSteps) return;
    g_looked = true;
    g_shared = redirected(0) || redirected(1);
    g_given = g_shared && g_wide_sigdb ? redirected_wide() : 0;
}
// The observer on the renderer's setter, one try per step.
void install_watch() {
    auto sub = kiln::gate::functions::render::outlineSetGroups::observe(outline_gf_api(), g_owner, &on_set_groups, 0,
                                                                        KILN_GF_SUB_CHECKED, "outline/SetGroups");
    if (sub) {
        outline_subs().groups = std::move(sub);
        g_watch_tries = 0;
        g_watch_steps = 1;
        return;
    }
    g_watch_rc = static_cast<int>(sub.status());
    if (++g_watch_tries < 20) return;
    g_watch_off = true;
    if (g_shared)
        logf(KILN_LOG_WARN, "render: outlines: another tool colours the game's highlight too, and Kiln cannot see which models it "
                            "lights (rc %d): those may show the colour of a Kiln outline", g_watch_rc);
}
void drop_watch() {
    outline_subs().groups.reset();
    g_tools.clear();
    g_watch_steps = 0;
}

void narrow() {  // main thread: Kiln's own groups are enough, or all there can be
    for (auto& e : outline_subs().entries) e.reset();
    if (!g_shared) drop_watch();
    g_taken.store(0);
}
void wide_off(const std::string& why) {
    {
        std::lock_guard lk(g_wide_mu);
        g_wide_detail = why;
    }
    g_wide.store(kWideOff);
    narrow();
    logf(KILN_LOG_WARN, "render: outlines keep to two colours at once: %s", why.c_str());
    if (const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), 1)))
        caps->report(g_owner, ks("ui.world_outline.colors"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, KilnStr{why.data(), why.size()});
}

uint32_t count(uint8_t slots) { return static_cast<uint32_t>(std::popcount(static_cast<uint8_t>(slots & kout::kAllSlots))); }

// The client Pre: the groups Kiln may use in this step's plan. wanted: the pairs the last plan was asked for.
uint8_t usable_slots(uint32_t wanted) {
    namespace gf = kiln::gate::functions;
    auto& subs = outline_subs();
    const int state = g_wide.load();
    const uint8_t free = g_tools.free_slots();
    if (subs.groups) ++g_watch_steps;
    else if (g_shared && !g_watch_off) install_watch();
    // the tool is gone, and so are its models
    if (subs.groups && !g_shared && (state == kNarrow || state == kWideOff) && free == kout::kAllSlots) drop_watch();
    const uint8_t own = kout::kOwnSlots & free;  // without a tool in them: both
    if (state != kWide) g_taken.store(count(static_cast<uint8_t>(~free) | g_given));
    if (state == kWideOff) return own;
    const bool enough = wanted <= count(own);
    if (!enough) g_wide_idle = 0;
    else if (state != kNarrow && ++g_wide_idle > kWideIdleSteps) {
        if (g_wide_idle > kWideIdleSteps + kWatchSteps) {
            narrow();
            g_wide.store(kNarrow);
        }
        return own;
    }
    if (state == kNarrow) {
        if (enough) return own;
        if (!g_wide_sigdb) {
            g_wide.store(kWideOff);  // outline_init wrote the reason
            return own;
        }
        g_wide_tries = 0;
        g_wide.store(kWidening);
    }
    if (g_wide.load() == kWidening) {  // one checked hook per step, as install_step; the setter last
        const KilnGateFunctionsApi* api = outline_gf_api();
        int i = 0;
        while (i < 4 && subs.entries[i]) ++i;
        gf::Subscription sub;
        if (i == 0) sub = gf::render::outlinePalette0::tap_group3::modify(
            api, g_owner, [](auto& ev) { on_linear<2>(ev); }, 0, KILN_GF_SUB_CHECKED, "outline/Palette0.Group3");
        else if (i == 1) sub = gf::render::outlinePalette0::tap_group4::modify(
            api, g_owner, [](auto& ev) { on_linear<3>(ev); }, 0, KILN_GF_SUB_CHECKED, "outline/Palette0.Group4");
        else if (i == 2) sub = gf::render::outlinePalette1::tap_group3::modify(
            api, g_owner, [](auto& ev) { on_linear<2>(ev); }, 0, KILN_GF_SUB_CHECKED, "outline/Palette1.Group3");
        else if (i == 3) sub = gf::render::outlinePalette1::tap_group4::modify(
            api, g_owner, [](auto& ev) { on_linear<3>(ev); }, 0, KILN_GF_SUB_CHECKED, "outline/Palette1.Group4");
        const auto refused = [](int rc) {
            wide_off("a hook in the game's highlight palette could not be installed (rc " + std::to_string(rc) + ")");
        };
        if (i < 4) {
            if (sub) g_wide_tries = 0, subs.entries[i] = std::move(sub);
            else if (++g_wide_tries >= 20) refused(static_cast<int>(sub.status()));
            return own;
        }
        if (!subs.groups && !g_watch_off) install_watch();
        if (g_watch_off) refused(g_watch_rc);
        if (!subs.groups) return own;
        g_wide.store(kWatching);
        logf(KILN_LOG_INFO, "render: outlines: more colours are wanted than Kiln's own two groups can show; it also uses the highlight groups other tools leave free");
    }
    if (g_watch_steps <= kWatchSteps) return own;
    g_wide.store(kWide);
    const uint8_t usable = g_tools.free_slots() & static_cast<uint8_t>(~redirected_wide());
    g_taken.store(static_cast<uint32_t>(kout::kSlots) - count(usable));
    return usable;
}

// ---- the stage (the world's thread) ----
struct Grab {
    KilnGameSlice* slice;
    void* scene;
    int32_t slot;  // of RenderScene in this program's lists
};
uint32_t KILN_CALL grab_scene(uint64_t* iter, uint32_t, KilnEntity, void* user) {
    auto* g = static_cast<Grab*>(user);
    uint32_t size = 0;
    uint8_t writable = 0;
    g->scene = g_world->game_slice_slot(g->slice, iter, KILN_GAME_LIST_SYS_WRITE, g->slot, &size, &writable);
    return 1;  // the first entity is enough: the RenderScene is the program's singleton
}

void KILN_CALL stage(KilnGameSlice* slice, void* user) {  // user: the Spare, or null on dynamic_render_model
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count || g_phase.load() != kReady) return;
    const auto* spare = static_cast<const Spare*>(user);
    // a spare only stands in for a step the drawing program's stage didn't run in
    if (spare && g_last_step.load(std::memory_order_relaxed) == slice->step) return;
    // g_applied is the world thread's alone. dynamic_render_model is PINNED (descriptor flag 0x400: its slices run one
    // after another on the client world's thread, docs/re/world.md), so this holds on 26430625; a build that ran its
    // slices on the workers gets no outlines (Pre logs it) instead of two slices in g_applied at once.
    if (!slice->thread_is_world) {
        if (!spare) g_off_thread.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    std::shared_ptr<const kout::Plan> plan;
    {
        std::lock_guard lk(g_plan_mu);
        plan = g_plan;
    }
    // Without a target too while a tool holds a group: tick() finds out when it lets go.
    if (!plan || (plan->targets.empty() && g_applied_count.load() == 0 && g_copy_live.load() == 0 &&
                  g_tools.free_slots() == kout::kAllSlots)) return;
    // the plan's models are the client world's of its session: never applied in another world's renderer (one at the
    // old address included) should a step ever run before its Pre published a new plan
    if (plan->session != g_world->game_world_session(KILN_WORLD_CLIENT)) return;
    const bool first = g_last_step.load(std::memory_order_relaxed) != slice->step;
    if (!first && plan->setting != kout::kModsFirst) return;
    std::vector<size_t> which;
    if (!first) {  // mods first: the outlined entities of this slice, after the game set their groups in it
        kout::slice_targets(*plan, slice->entity_ids, slice->count, slice->entity_stride, which);
        if (which.empty()) return;
    }
    Grab g{slice, nullptr, spare ? spare->scene.load() : g_scene_slot.load()};
    if (g_world->game_slice_iterate(slice, &grab_scene, &g) != KILN_OK || !g.scene) return;  // the next slice tries
    uintptr_t renderer = 0;
    if (!seh_ptr(reinterpret_cast<uintptr_t>(g.scene) + g_renderer_off, &renderer)) {
        g_stage_fault.store(true);
        return;
    }
    if (!renderer) return;
    GameIo io(renderer);
    if (first) g_tools.tick([&](uint32_t model) { return io.group(model); });  // nothing to do unless a tool's models are known
    std::vector<uint8_t> res;
    const uint64_t sets = kout::apply(io, renderer, *plan, g_applied, res, first ? nullptr : &which, first);
    if (io.faulted) {
        g_stage_fault.store(true);
        return;
    }
    g_applied_count.store(static_cast<uint32_t>(g_applied.groups.size()));
    g_sets.fetch_add(sets, std::memory_order_relaxed);
    if (first) {
        read_shapes(renderer, *plan, res, slice->step);  // v5: the shapes of the shown through-walls targets
        step_copies(renderer, *plan, res);               // 1.0: the living copies
        g_last_step.store(slice->step, std::memory_order_relaxed);
        g_steps.fetch_add(1, std::memory_order_relaxed);
        std::lock_guard lk(g_res_mu);
        g_res_gen = plan->generation;
        g_res = std::move(res);
        g_res_new = true;
    }
}

// ---- the client world's Pre (main thread) ----
void KILN_CALL noop(void*) {}

// Hooks one place in the palette per step (each a checked install: every other thread stopped and checked), then the stage.
void install_step() {
    if (g_hooks_in < 4) {
        namespace gf = kiln::gate::functions;
        const KilnGateFunctionsApi* gf_api = outline_gf_api();
        const int i = g_hooks_in;
        gf::Subscription sub;
        switch (i) {
            case 0:
                sub = gf::render::outlinePalette0::tap_group1Linear::modify(
                    gf_api, g_owner, [](auto& ev) { on_linear<0>(ev); }, 0, KILN_GF_SUB_CHECKED, kSiteNames[0]);
                break;
            case 1:
                sub = gf::render::outlinePalette0::tap_group2Linear::modify(
                    gf_api, g_owner, [](auto& ev) { on_linear<1>(ev); }, 0, KILN_GF_SUB_CHECKED, kSiteNames[1]);
                break;
            case 2:
                sub = gf::render::outlinePalette1::tap_group1Linear::modify(
                    gf_api, g_owner, [](auto& ev) { on_linear<0>(ev); }, 0, KILN_GF_SUB_CHECKED, kSiteNames[2]);
                break;
            case 3:
                sub = gf::render::outlinePalette1::tap_group2Linear::modify(
                    gf_api, g_owner, [](auto& ev) { on_linear<1>(ev); }, 0, KILN_GF_SUB_CHECKED, kSiteNames[3]);
                break;
        }
        if (sub) {
            outline_subs().palette[i] = std::move(sub);
            ++g_hooks_in;
            g_hook_tries = 0;
            if (g_hooks_in == 4) logf(KILN_LOG_INFO, "render: outlines: the palette of Kiln's highlight groups is hooked (4 checked mid hooks)");
        } else if (++g_hook_tries >= 20) {  // a thread inside the 5 bytes (the render thread converting) refuses one try
            fail(std::string("the palette hook ") + kSiteNames[i] + " could not be installed (rc " +
                 std::to_string(static_cast<int>(sub.status())) + ")");
        }
        return;
    }
    // beside a tool that lights groups 4 and 5 nothing shows before Kiln has seen for a moment what it lights
    if (g_shared && !g_watch_off && g_watch_steps <= kWatchSteps) return;
    g_phase.store(kReady);
}

// As far as this build lets them in; without them the stage still runs wherever the drawing program does.
void wrap_spares() {
    for (Spare& s : g_spares) {
        const int32_t idx = g_world->game_program_find(KILN_WORLD_CLIENT, ks(s.program));
        if (s.wrap || idx < 0) continue;
        KilnStr names[16];
        const int32_t n = g_world->game_program_list(KILN_WORLD_CLIENT, idx, KILN_GAME_LIST_SYS_WRITE, names, 16);
        for (int32_t i = 0; i < n && i < 16; ++i)
            if (names[i].len == 11 && std::memcmp(names[i].ptr, "RenderScene", 11) == 0) s.scene.store(i);
        if (s.scene.load() < 0) continue;
        if (g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, idx, s.when, 0, &stage, &s, &s.wrap) != KILN_OK) s.wrap = 0;
    }
}

bool wrap_stage() {
    const int32_t idx = g_world->game_program_find(KILN_WORLD_CLIENT, ks("dynamic_render_model"));
    if (idx < 0) return false;  // the client world's directory is not read yet
    KilnStr names[16];
    int32_t scene = -1;
    const int32_t n = g_world->game_program_list(KILN_WORLD_CLIENT, idx, KILN_GAME_LIST_SYS_WRITE, names, 16);
    for (int32_t i = 0; i < n && i < 16; ++i)
        if (names[i].len == 11 && std::memcmp(names[i].ptr, "RenderScene", 11) == 0) scene = i;
    bool model = false;
    const int32_t m = g_world->game_program_list(KILN_WORLD_CLIENT, idx, KILN_GAME_LIST_WRITE, names, 16);
    for (int32_t i = 0; i < m && i < 16; ++i)
        if (names[i].len == 14 && std::memcmp(names[i].ptr, "ModelComponent", 14) == 0) model = true;
    if (scene < 0 || !model) {
        fail("the client world's dynamic_render_model no longer writes RenderScene and ModelComponent on this build");
        return false;
    }
    g_scene_slot.store(scene);
    KilnHandle h = 0;
    const KilnResult rc = g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, idx, KILN_WRAP_AFTER, 0, &stage, nullptr, &h);
    if (rc == KILN_ERR_UNAVAILABLE) {
        fail("kiln.world cannot wrap the client world's programs here (systems.wraps.client off, or native SET is loaded)");
        return false;
    }
    if (rc != KILN_OK) {
        if (++g_wrap_tries >= 5) fail("kiln.world refused the stage on dynamic_render_model (" + std::to_string(rc) + ")");
        return false;
    }
    g_wrap = h;
    g_wrapped.store(true);
    g_wrap_tries = 0;
    wrap_spares();
    return true;
}

void unwrap_stage() {
    if (!g_wrap) return;
    g_world->game_program_unwrap(g_wrap);
    g_wrap = 0;
    g_wrapped.store(false);
    unwrap_spares();
}

void check_stage() {
    if (!g_wrap) return;
    KilnGameWrapInfo w{};
    w.size = sizeof w;
    if (g_world->game_wrap_info(g_wrap, &w) != KILN_OK) return;
    if (w.state == KILN_WRAP_REFUSED || w.state == KILN_WRAP_REMOVED || w.disabled != KILN_WRAP_OK) {
        g_wrap = 0;
        g_wrapped.store(false);
        fail(std::string("the stage on dynamic_render_model stopped: ") + (w.detail[0] ? w.detail : "refused or disabled"));
    }
}

// The entity's model handle now, or 0. Ends its requests when it left the client world.
uint32_t model_of(KilnEntity e) {
    Seen& s = g_seen[e];
    if (s.open) {
        KilnObjectInfo info{};
        info.size = sizeof info;
        const KilnResult v = g_world->entity_validate(g_owner, &s.ref, &info);
        if (v == KILN_OK) g_read_ok = true;
        else if (v == KILN_ERR_UNAVAILABLE) g_read_unavailable = true;
        if (v != KILN_OK) {
            const bool alive = (info.flags & KILN_OBJECT_ALIVE) != 0;
            if (info.status == KILN_ECS_ABSENT || (info.status == KILN_ECS_STALE && !alive && info.session == s.ref.session)) {
                g_book.end_entity(e, KILN_RENDER_OUTLINE_DESPAWNED);  // gone, or its id names a new entity now
                g_seen.erase(e);
                return 0;
            }
            s.open = false;  // a layout change (a component added or removed) or a read that failed: open it again
        }
    }
    if (!s.open) {
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        const KilnResult rc = g_world->entity_open(g_owner, kEpoch, KILN_WORLD_CLIENT, 0, e, &ref);
        if (rc == KILN_ERR_UNAVAILABLE) g_read_unavailable = true;
        if (rc != KILN_OK) return 0;  // not here (yet): not streamed to this client, or no client world
        g_read_ok = true;
        s.ref = ref;
        s.open = true;
    }
    uint32_t model = 0, need = 0;
    const KilnResult rc = g_world->ecs_snapshot(g_owner, &s.ref, g_model_hash, &model, sizeof model, &need);
    if (rc == KILN_ERR_UNAVAILABLE) g_read_unavailable = true;
    else if (rc == KILN_OK || rc == KILN_ERR_NOT_FOUND) g_read_ok = true;
    return rc == KILN_OK && need == 4 ? model : 0;  // NOT_FOUND: no ModelComponent (a voxel model, an effect)
}

// 0.2.0-dev.30.5: the positions of the entities of through-walls requests, each client step: the first WorldTransform of
// keen::ecs::RenderTransform (176 bytes; three 32.32 fixed-point metres first), as kiln.markers' client anchors read it
// (native/services/markers/world_read.h). Another size: not read (the layout moved; no silhouette rather than a wrong one).
constexpr uint32_t kRenderTransformBytes = 176;
uint32_t g_transform_hash = 0;
void read_positions() {
    const std::vector<KilnEntity> wall = g_book.wall_entities();
    g_book.keep_positions(wall);
    for (KilnEntity e : wall) {
        double p[3] = {};
        bool ok = false;
        auto it = g_seen.find(e);
        if (it == g_seen.end() || !it->second.open) {
            model_of(e);  // opens it (and ends its requests when it left the client world)
            it = g_seen.find(e);
        }
        if (g_transform_hash && it != g_seen.end() && it->second.open) {
            uint8_t buf[kRenderTransformBytes];
            uint32_t need = 0;
            if (g_world->ecs_snapshot(g_owner, &it->second.ref, g_transform_hash, buf, sizeof buf, &need) == KILN_OK &&
                need == kRenderTransformBytes) {
                int64_t fixed[3];
                std::memcpy(fixed, buf, sizeof fixed);
                for (int k = 0; k < 3; ++k) p[k] = static_cast<double>(fixed[k]) * (1.0 / 4294967296.0);
                ok = true;
            }
        }
        g_book.set_position(e, ok, p, static_cast<uint32_t>(g_pre));
    }
}

// 1.0: which creatures with a copy have died (health 0 of a maximum above 0 on this client): their copies go, a corpse's
// ragdoll or its removal never meets one. A creature without NetworkHealth cannot die.
void read_deaths(std::unordered_map<KilnEntity, uint32_t>& models, std::vector<KilnEntity>& unknown) {
    if (!g_health_hash || g_copy_phase.load() == 2) return;
    std::vector<KilnEntity> dead;
    for (KilnEntity e : g_book.copy_entities()) {
        // A still-valid renderer handle can stop being this entity's model between cache refreshes.
        auto m = models.find(e);
        if (m == models.end() || !m->second) continue;
        m->second = model_of(e);
        const auto it = g_seen.find(e);
        HealthSnapshot health{};
        uint32_t need = 0;
        if (it == g_seen.end() || !it->second.open) continue;
        const auto rc = g_world->ecs_snapshot(g_owner, &it->second.ref, g_health_hash, &health, sizeof health, &need);
        if (rc == KILN_ERR_NOT_FOUND) continue;  // no NetworkHealth component
        if (rc != KILN_OK || need != sizeof health) unknown.push_back(e);
        else if (health.health == 0 && health.health_max > 0) dead.push_back(e);
    }
    g_book.set_dead(std::move(dead));
}

// 1.0: the hook that places the copies is there while a copy is wanted or stands.
void keep_place_hook(bool wanted) {
    auto& sub = outline_subs().place;
    if (wanted) {
        g_place_idle = 0;
        if (sub || g_copy_phase.load() != 1) return;
        sub = kiln::gate::functions::render::instanceStage::before(outline_gf_api(), g_owner, &place_copies, 0, KILN_GF_SUB_CHECKED, "outline/copies");
        if (sub) g_place_tries = 0;
        else if (++g_place_tries >= 20) copies_off("the hook before the renderer packs its instances could not be installed");
    } else if (sub && ++g_place_idle > kWideIdleSteps) {
        sub.reset();
    }
}

// Called on the client thread after the last restore. The next add re-arms Pre, including
// one racing this unsubscribe. Remove only our subscriptions, never another mod's shared hooks.
void sleep_outlines() {
    unwrap_stage();
    auto& subs = outline_subs();
    subs.place.reset();
    for (auto& w : g_slots) w.store(0);
    for (auto& p : subs.palette) p.reset();
    g_looked = g_shared = g_watch_off = false;
    g_given = 0;
    g_watch_tries = g_wide_idle = 0;
    narrow();
    if (g_wide.load() != kWideOff) g_wide.store(kNarrow);
    g_hooks_in = g_hook_tries = 0;
    if (g_phase.load() != kFailed) g_phase.store(kHooking);
    {
        std::lock_guard lk(g_plan_mu);
        g_plan.reset();
    }
    g_seen.clear();
    g_models.clear();
    g_unavailable_since = 0;
    std::lock_guard lk(g_pre_mu);
    if (!g_book.live() && g_pre_sub) {
        g_api->unsubscribe(g_pre_sub);
        g_pre_sub = 0;
    }
}

void KILN_CALL on_outline_world(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_CLIENT || e->event != KILN_WORLD_STOPPING) return;
    g_book.end_all(KILN_RENDER_OUTLINE_WORLD);
    // kiln.world may already have advanced its generation in its own STOPPING handler.
    // The intact renderer is the one from our last Pre. Never compare two different session counters.
    release_models(true);
    g_session = 0;
    g_book.set_shapes({});
    g_book.set_dead({});
    g_heads.store(std::make_shared<Heads>());
    sleep_outlines();
}

void KILN_CALL on_client_pre(const KilnTickInfo*, void*) {
    if (g_phase.load() == kFailed) {
        release_models(g_world->game_world_session(KILN_WORLD_CLIENT) == g_session);
        sleep_outlines();
        return;
    }
    ++g_pre;
    const uint64_t session = g_world->game_world_session(KILN_WORLD_CLIENT);
    if (session != g_session) {
        if (g_session) {
            g_book.end_all(KILN_RENDER_OUTLINE_WORLD);
            release_models(false);  // the previous renderer is no longer safe
        }
        g_book.set_shapes({});  // the old world's shapes (the stage reads the new world's)
        g_heads.store(std::make_shared<Heads>());
        g_seen.clear();
        g_models.clear();
        g_tools.clear();  // the old renderer's models
        g_unavailable_since = 0;
        g_session = session;
    }
    if (!g_logged_off_thread && g_off_thread.load(std::memory_order_relaxed)) {
        g_logged_off_thread = true;
        logf(KILN_LOG_WARN, "render: outlines: dynamic_render_model ran off the client world's thread on this build; "
                            "the stage leaves those slices (no outlines there)");
    }
    g_book.expire(GetTickCount64());
    if (g_pre % 60 == 0)  // a mod's owner that was revoked (the mod unloaded without clearing)
        for (KilnOwner o : g_book.owners())
            if (g_api->post_world(o, KILN_WORLD_CLIENT, &noop, nullptr) == KILN_ERR_REVOKED) g_book.end_owner(o, KILN_RENDER_OUTLINE_OWNER);
    if (g_shape_budget.exchange(false, std::memory_order_relaxed) && !g_shape_budget_logged) {
        g_shape_budget_logged = true;
        logf(KILN_LOG_INFO, "render: mesh silhouettes: kiln.ui's frame-read budget (kiln.json gate.frameBudget, strict) ran out "
                            "in a step; the outlines it could not read keep their last shape (shown once)");
    }
    if (g_shape_fault.exchange(false)) {
        const std::string why = "mesh silhouettes stopped after an invalid or faulting model-instance read";
        { std::lock_guard lk(g_shape_mu); g_shape_detail = why; }
        logf(KILN_LOG_WARN, "render: %s; normal outlines and their boxes remain on", why.c_str());
        if (const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), 1)))
            caps->report(g_owner, ks("ui.world_outline.mesh"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, KilnStr{why.data(), why.size()});
    }
    if (g_copy_fault.exchange(false)) {
        const std::string why = "the game's renderer faulted while Kiln made or moved a copy of a model";
        copies_off(why.c_str());
        if (const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), 1)))
            caps->report(g_owner, ks("ui.world_outline.copies"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, KilnStr{why.data(), why.size()});
    }
    if (g_stage_fault.exchange(false)) {
        {
            std::lock_guard lk(g_copy_mu);  // the renderer is not touched again
            g_copies.forget();
            g_copy_live.store(0);
        }
        fail("the game's renderer faulted under the stage (SetGroups, Instance or the RenderScene)");
        return;
    }
    {
        std::lock_guard lk(g_res_mu);
        if (g_res_new) {
            g_book.results(g_res_gen, g_res);
            // a planned handle that named no instance (the model was destroyed or remade): read it again first
            std::shared_ptr<const kout::Plan> last;
            {
                std::lock_guard pk(g_plan_mu);
                last = g_plan;
            }
            if (last && last->generation == g_res_gen)
                for (size_t i = 0; i < g_res.size() && i < last->targets.size(); ++i)
                    if (g_res[i] == kout::kNoModel) g_models.stale(last->targets[i].entity, last->targets[i].model);
            g_res_new = false;
        }
    }
    const bool live = g_book.live() > 0;
    if (!live && g_was_live) {
        g_heads.store(std::make_shared<Heads>());
        g_book.set_shapes({});
        g_book.set_dead({});
    }
    g_was_live = live;
    if (!live && !g_applied_count.load() && !g_copy_live.load()) {
        sleep_outlines();
        return;
    }
    const bool enabled = g_setting.load() != kout::kOff;
    if (live && enabled) look_at_calls();
    if (live && enabled && g_phase.load() == kHooking) install_step();
    if (g_phase.load() == kFailed) return;
    std::unordered_map<KilnEntity, uint32_t> models;
    std::vector<KilnEntity> unknown_health;
    g_read_unavailable = g_read_ok = false;
    if (live && enabled) {
        g_models.update(g_book.entities(), g_pre, &model_of, models);
        read_positions();
        read_deaths(models, unknown_health);
    } else {
        g_models.clear();
        g_seen.clear();
    }
    if (g_read_ok) {
        g_unavailable_since = 0;
    } else if (g_read_unavailable) {  // every read this step answered UNAVAILABLE
        const uint64_t now = GetTickCount64();
        if (!g_unavailable_since) g_unavailable_since = now;
        else if (now - g_unavailable_since >= kReadsOffMs) {
            fail("kiln.world cannot read the client world's entities on this build (no exact engine profile for it)");
            return;
        }
    }
    kout::Book::Slot slots[kout::kSlots];
    const uint8_t usable = usable_slots(live && enabled ? g_book.colors().wanted : 0);
    auto plan = std::make_shared<kout::Plan>(
        g_book.plan(models, static_cast<kout::Setting>(g_setting.load()), slots, session, usable));
    for (auto& t : plan->targets)
        if (t.copy && std::binary_search(unknown_health.begin(), unknown_health.end(), t.entity)) t.copy = false;
    const bool copying = std::any_of(plan->targets.begin(), plan->targets.end(), [](const kout::Target& t) { return t.copy; }) && copies_ready();
    for (size_t s = 0; s < kout::kSlots; ++s) g_slots[s].store(slots[s].used ? kout::slot_word(slots[s].rgba, slots[s].pulse) : 0);
    {
        std::lock_guard lk(g_plan_mu);
        g_plan = std::move(plan);
    }
    if (g_phase.load() != kReady) return;
    keep_place_hook(copying || g_copy_live.load() > 0);
    const bool needed = live || g_applied_count.load() > 0 || g_copy_live.load() > 0;
    if (needed && !g_wrap) wrap_stage();
    else if (!needed && g_wrap) unwrap_stage();
    if (g_wrap && g_pre % 30 == 0) check_stage();
}

// <game>/kiln/kiln.json's text ("" when it cannot be read): the player's "ui": {"outlines": ...}.
std::string kiln_json_text() {
    char b[2048];
    size_t n = 0;
    if (g_api->path(KILN_PATH_KILN, b, sizeof b, &n) != KILN_OK || n >= sizeof b) return {};
    try {
        const std::string dir(b, n);
        std::ifstream in(std::filesystem::path(std::u8string(dir.begin(), dir.end())) / "kiln.json", std::ios::binary);
        return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    } catch (...) {
        return {};
    }
}

// The first request resolves kiln.world and subscribes to world end. Any thread.
void start() {
    std::call_once(g_start_once, [] {
        const auto* w = static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), 4));
        if (!w || w->header.size < offsetof(KilnWorldApi, ecs_snapshot) + sizeof(void*)) {
            fail("kiln.world is missing or older than 0.2.0-dev.29 (game programs, wraps and ECS reads)");
            return;
        }
        if (!(w->capabilities() & KILN_WORLD_CAP_ECS_READ)) {
            fail("kiln.world cannot read the client world's entities on this build (ECS reads off)");
            return;
        }
        g_world = w;
        g_model_hash = w->component_hash(ks("ModelComponent"));
        g_transform_hash = w->component_hash(ks("RenderTransform"));
        g_health_hash = w->component_hash(ks("NetworkHealth"));
        static const char* const kSettings[] = {"game-first", "mods-first", "off"};
        KilnHandle world = 0;
        if (g_api->subscribe_world(g_owner, &on_outline_world, nullptr, &world) != KILN_OK ||
            !feat("world.lifecycle") || !g_health_hash)
            copies_off("the client world end or health read is unavailable");  // must retire copies before destruction
        shapes_ready();  // kiln.types' layouts for through-walls shapes (v5); off with a reason when missing
        g_phase.store(kHooking);
        logf(KILN_LOG_INFO, "render: outlines: first request; hooks go in at the next client steps (kiln.json ui.outlines: %s)",
             kSettings[g_setting.load()]);
    });
}

}  // namespace

namespace kui {

// Plugin main: what sigdb found. Nothing is hooked here.
bool outline_init() {
    g_setting.store(kout::parse_setting(kiln_json_text()));
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = outline_gf_api();
    const bool ok = feat("ui.world_outline") && gf::render::outlineSetGroups::is_resolved(gf_api) &&
                    gf::render::outlineInstance::is_resolved(gf_api) &&
                    gf::render::outlinePalette0::tap_group1Linear::is_resolved(gf_api) &&
                    gf::render::outlinePalette0::tap_group2Linear::is_resolved(gf_api) &&
                    gf::render::outlinePalette1::tap_group1Linear::is_resolved(gf_api) &&
                    gf::render::outlinePalette1::tap_group2Linear::is_resolved(gf_api) &&
                    cst("outline/inst.group", &g_group_off) && cst("outline/scene.renderer", &g_renderer_off);
    if (!ok) {
        set_detail("the game's highlight is not found on this build (feature ui.world_outline off)");
        logf(KILN_LOG_INFO, "render: outlines are off on this build (feature ui.world_outline)");
        return false;
    }
    g_resolved = true;
    // v5 (0.2.0-dev.32.13): where an instance keeps its model and pose (GreeneyeDS' Quick Deposit and Find, MIT)
    g_shape_sigdb = feat("ui.world_outline.mesh") && cst("outline/inst.resource", &g_shape_layout.inst_resource) &&
                    cst("outline/res.model", &g_shape_layout.res_model) && cst("outline/inst.pose", &g_shape_layout.inst_pose);
    if (!g_shape_sigdb) logf(KILN_LOG_INFO, "render: mesh silhouettes are off on this build (feature ui.world_outline.mesh)");
    // 1.0: two more colours, and the living copies
    int64_t third = 0, fourth = 0;
    g_wide_sigdb = feat("ui.world_outline.colors") &&
                   gf::render::outlinePalette0::tap_group3::is_resolved(gf_api) &&
                   gf::render::outlinePalette0::tap_group4::is_resolved(gf_api) &&
                   gf::render::outlinePalette1::tap_group3::is_resolved(gf_api) &&
                   gf::render::outlinePalette1::tap_group4::is_resolved(gf_api) &&
                   cst("outline/pal.group3", &third) && cst("outline/pal.group4", &fourth) && third > 0 && fourth - third == 4;
    resolve_calls();
    if (!g_wide_sigdb) {
        g_wide_detail = "the other two highlight colours are not found on this build (feature ui.world_outline.colors off)";
        logf(KILN_LOG_INFO, "render: outlines keep to two colours at once on this build (feature ui.world_outline.colors)");
    }
    g_copy_sigdb = g_shape_sigdb && feat("ui.world_outline.copies") && gf::render::createInstance::is_resolved(gf_api) &&
                   gf::render::removeInstances::is_resolved(gf_api) && gf::render::instanceBind::is_resolved(gf_api) &&
                   gf::render::instanceTransform::is_resolved(gf_api) && gf::render::instanceStage::is_resolved(gf_api) &&
                   cst("outline/inst.binding", &g_inst_binding) && cst("visuals/model.guid", &g_model_guid) && g_inst_binding > 0 &&
                   g_model_guid > 0;
    if (!g_copy_sigdb) logf(KILN_LOG_INFO, "render: living outline copies are off on this build (feature ui.world_outline.copies)");
    return true;
}

KilnResult KILN_CALL outline_add(KilnOwner owner, KilnEntity entity, const KilnRenderOutline* o, KilnHandle* out) {
    if (out) *out = 0;
    if (!owner || !entity || !o || o->size < sizeof(KilnRenderOutline) || !out || !(o->rgba & 0xFF) ||
        (o->flags & ~kout::kKnownFlags) || o->reserved ||
        ((o->flags & KILN_RENDER_OUTLINE_COPY) && !(o->flags & KILN_RENDER_OUTLINE_THROUGH_WALLS)))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!g_resolved || g_api->side() != KILN_SIDE_CLIENT) return KILN_ERR_UNAVAILABLE;
    start();
    if (g_phase.load() == kFailed) return KILN_ERR_UNAVAILABLE;
    if (owner_gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retire.cpp)
    const KilnHandle h = next_handle();
    const KilnResult rc = g_book.add(owner, entity, *o, GetTickCount64(), h);
    if (rc != KILN_OK) return rc;
    bool subscribed;
    {
        std::lock_guard lk(g_pre_mu);
        subscribed = g_pre_sub ||
            g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &g_pre_sub) == KILN_OK;
    }
    if (!subscribed) fail("the client world's tick could not be subscribed");
    if (owner_gone(owner)) {  // revoked while it was added: the observer's outline_clear may have run before the add
        g_book.remove(h);
        return KILN_ERR_REVOKED;
    }
    if (g_phase.load() == kFailed) {  // the mechanism failed while this was added: it would wait for nothing
        g_book.end_all(KILN_RENDER_OUTLINE_FAILED);
        return KILN_ERR_UNAVAILABLE;
    }
    *out = h;
    return KILN_OK;
}

KilnResult KILN_CALL outline_info(KilnHandle h, KilnRenderOutlineInfo* out) {
    // a caller built before 0.2.0-dev.30.5 passes the 24-byte record (through merged): answered without the position
    constexpr uint32_t kOld = offsetof(KilnRenderOutlineInfo, position_ok);
    if (!out || out->size < kOld) return KILN_ERR_INVALID_ARGUMENT;
    KilnRenderOutlineInfo full{};
    full.size = sizeof full;
    const KilnResult rc = g_book.info(h, &full);
    const uint32_t n = out->size >= sizeof full ? static_cast<uint32_t>(sizeof full) : kOld;
    std::memcpy(out, &full, n);
    out->size = n;
    return rc;
}

KilnResult KILN_CALL outline_remove(KilnHandle h) { return g_book.remove(h); }

KilnResult KILN_CALL outline_clear(KilnOwner owner) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    g_book.clear(owner);
    return KILN_OK;
}

KilnResult KILN_CALL outline_shape(KilnHandle h, KilnRenderOutlineShape* out, void* head, uint32_t cap) {
    if (!out || out->size < sizeof(KilnRenderOutlineShape)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->state = KILN_RENDER_SHAPE_NONE;
    const bool off = !g_resolved || g_phase.load() == kFailed || !shapes_ready();
    return g_book.shape(h, out, head, cap, off);
}

KilnResult KILN_CALL outline_shape_status(KilnRenderShapeStatus* out) {
    if (!out || out->size < sizeof(KilnRenderShapeStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    std::string why;
    if (!g_resolved) why = "the game's highlight is not found on this build (feature ui.world_outline off)";
    else if (g_phase.load() == kFailed) why = "outlines failed (outline_status says why)";
    else if (!shapes_ready()) {
        std::lock_guard lk(g_shape_mu);
        why = g_shape_detail.empty() ? "not ready" : g_shape_detail;
    }
    out->available = why.empty() ? 1 : 0;
    out->shapes = static_cast<uint32_t>(g_book.shape_count());
    out->reads = g_head_reads.load();
    std::strncpy(out->detail, why.c_str(), sizeof out->detail - 1);
    return KILN_OK;
}

KilnResult KILN_CALL outline_set_color(KilnHandle h, uint32_t rgba, uint32_t pulse) {
    if (!(rgba & 0xFF) || pulse > 1) return KILN_ERR_INVALID_ARGUMENT;
    return g_book.set_color(h, rgba, pulse != 0);
}

KilnResult KILN_CALL outline_color(KilnHandle h, KilnRenderOutlineColor* out) {
    if (!out || out->size < sizeof(KilnRenderOutlineColor)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    return g_book.color(h, out);
}

KilnResult KILN_CALL outline_colors(KilnRenderOutlineColors* out) {
    if (!out || out->size < sizeof(KilnRenderOutlineColors)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    const auto c = g_book.colors();
    const int wide = g_wide.load();
    out->used = c.used;
    out->wanted = c.wanted;
    out->taken = g_taken.load();
    if (!g_resolved || g_phase.load() == kFailed || g_setting.load() == kout::kOff) {
        std::strncpy(out->detail, "outlines are off (outline_status says why)", sizeof out->detail - 1);
        return KILN_OK;
    }
    // Not looked at yet: the four this build can show, less what a tool beside Kiln's own two holds. Another tool that holds
    // one of the other two is counted once Kiln needs them.
    out->room = g_wide_sigdb && wide != kWideOff && wide != kWide ? static_cast<uint32_t>(kout::kSlots) - out->taken : c.room;
    if (!g_wide_sigdb || wide == kWideOff) {
        std::lock_guard lk(g_wide_mu);
        std::strncpy(out->detail, g_wide_detail.c_str(), sizeof out->detail - 1);
    }
    return KILN_OK;
}

KilnResult KILN_CALL outline_copy(KilnHandle h, KilnRenderOutlineCopy* out) {
    if (!out || out->size < sizeof(KilnRenderOutlineCopy)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->copies = g_copy_live.load();
    out->max_copies = static_cast<uint32_t>(kout::kMaxCopies);
    const bool off = !g_resolved || g_phase.load() == kFailed || !copies_ready();
    if (off) {
        std::lock_guard lk(g_copy_detail_mu);
        std::strncpy(out->detail, g_copy_detail.empty() ? "outlines are off, or the game's types are not read yet" : g_copy_detail.c_str(),
                     sizeof out->detail - 1);
    }
    if (!h) return KILN_OK;
    const KilnResult rc = g_book.copy_state(h, &out->state);
    if (rc == KILN_OK && off && out->state != KILN_RENDER_COPY_NONE) out->state = KILN_RENDER_COPY_OFF;
    return rc;
}

KilnResult KILN_CALL outline_status(KilnRenderOutlineStatus* out) {
    if (!out || out->size < sizeof(KilnRenderOutlineStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->available = g_resolved && g_phase.load() != kFailed ? 1 : 0;
    out->installed = g_phase.load() == kReady ? 1 : 0;
    out->staged = g_wrapped.load() ? 1 : 0;
    out->setting = static_cast<uint8_t>(g_setting.load());
    const auto c = g_book.counts();
    out->requests = c.requests;
    out->entities = c.entities;
    out->shown = c.shown;
    out->game = c.game;
    out->no_model = c.no_model;
    out->sets = g_sets.load();
    out->steps = g_steps.load();
    std::lock_guard lk(g_detail_mu);
    std::strncpy(out->detail, g_detail.c_str(), sizeof out->detail - 1);
    return KILN_OK;
}

}  // namespace kui
