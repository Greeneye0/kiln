// SPDX-License-Identifier: MIT
// gate: binder visuals (body shapes: client-world RenderTransform scale and UiOffsets copies, the ground under their feet)
// gate: raw-function hooks anim/FeetPlanes and anim/PawPlanes via kiln.hooks raw_detour (no gameFunctions id)
// kiln.visuals body shapes (char-1b-body; native/core/abi/services/kiln_visuals.h body_shapes):
//  - Drawn size: an After stage on the client world's render_transform_with_teleport (players), render_transform
//    (everything else) and render_transform_init (spawn frame, char-1b2-body) sets the entity's RenderTransform scale to
//    the one scale the game draws it at times the shape's height, the same on all three axes. The game draws a model at
//    one scale (its GPU instance carries a single float) while the animation graph's slot matrices take all three axes,
//    so only a uniform scale keeps the drawn body, held items and worn equipment together (docs/re/character-editor-body.md
//    3.1, 3.6; bug-body-scale-3319). A width other than the height is not part of this scale: body proportions draw it
//    as the thickness of the bones (bone_layer.cpp; Kiln.Visuals makes the rows). The stages are made when the first row
//    comes and iterate only while there are rows.
//  - Labels: the client program kiln_visuals_body_labels writes each scaled entity's own UiOffsets copy (no game
//    program writes it, docs/re 3.5): the nameplate, health bar and prompt offsets times the labels factor, and the
//    game's values again when the factor returns to 1.
//  - Feet: two links around the functions that bring the ground into the character's space for the foot solvers, so a
//    body at another height stands on it as it does at the game's own size (body_feet_core.h). In only while there are
//    rows and the size is drawn.
// Client presentation only: the game's CurrentTransform, colliders, step height, camera, saves and network stay as
// they are. A vanilla client, a dedicated server and the server world never see any of it.
#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "body_feet_core.h"
#include "body_scale.h"
#include "body_scale_core.h"
#include "bone_layer.h"
#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "services/kiln_types.h"
#include "services/kiln_visuals.h"
#include "services/kiln_world.h"

namespace kbs {
namespace {

constexpr char kScaleRow[] = "visuals.body_scale";
constexpr char kLabelRow[] = "visuals.body_labels";
constexpr char kFeetRow[] = "visuals.body_feet";
constexpr char kLabelProgram[] = "kiln_visuals_body_labels";
// kiln-game-value: not a game value: client steps between label passes while anything is scaled (entities that come
// into view get their labels then), and between wrap checks
constexpr uint64_t kLabelEvery = 20, kCheckEvery = 30;
// kiln-game-value: not a game value: the qwords of the label program's iterator (ctx + one six-qword write record)
constexpr uint32_t kIterQwords = 16;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;
const KilnWorldApi* g_world = nullptr;  // set once in body_ready, before the Pre and the label program exist

// Heap-allocated for the process: the stages read them on game workers, never after static destruction.
kbody::Table& g_table = *new kbody::Table();
kbody::Owners& g_owners = *new kbody::Owners(g_table);

struct Stage {
    const char* program;
    KilnHandle handle = 0;
    std::atomic<int32_t> cur_slot{-1}, rt_slot{-1};  // READ CurrentTransform, WRITE RenderTransform in its descriptor
    bool off = false;                                // main thread: this program is not as Kiln knows it (said once)
    uint32_t tries = 0;
};
Stage g_players{"render_transform_with_teleport"}, g_others{"render_transform"}, g_init{"render_transform_init"};

// kiln.types' layouts (Pre, main thread; the stages read the atomics)
std::atomic<uint32_t> g_cur_scale{0}, g_rt_scale{0};  // the scale float3 inside CurrentTransform / RenderTransform
std::atomic<bool> g_scale_ok{false};
kbody::LabelLayout g_labels_layout;  // written once in the Pre before g_labels_ok
std::atomic<bool> g_labels_ok{false};

enum Phase : int { kOff = 0, kWaiting = 1, kOn = 2, kFailed = 3 };
std::atomic<int> g_scale_phase{kOff}, g_label_phase{kOff};
bool g_layouts_tried = false;
uint64_t g_session = 0, g_pre = 0;
KilnHandle g_pre_sub = 0;

// The label program: its handle, its write slot and the passes the Pre plans.
KilnHandle g_label_prog = 0;
std::atomic<int32_t> g_label_slot{-1};
std::mutex g_memo_mu;
kbody::LabelMemos& g_memos = *new kbody::LabelMemos();
kbody::PassPlan g_plan;                    // Pre only
std::atomic<uint64_t> g_pass{0};           // the pass this step runs (0: none)
std::atomic<uint64_t> g_pass_ran{0};       // the last pass an update ran in
std::atomic<uint64_t> g_label_writes{0};
bool g_said_scale = false, g_said_labels = false;
std::atomic<bool> g_said_width{false};  // a width that can't be drawn here (said once)

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

void logf(int level, const char* fmt, ...) {
    if (!g_api || !g_api->log) return;
    char buf[384];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n) < sizeof buf ? static_cast<size_t>(n) : sizeof buf - 1});
}

void report(const char* row, uint32_t state, uint32_t reason, const std::string& text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(row), state, reason, KilnStr{text.data(), text.size()});
}

bool held(const char* row) { return g_caps && kiln_caps_held(g_caps, ks(row)); }

void fail_scale(const std::string& why) {
    if (g_scale_phase.exchange(kFailed) == kFailed) return;
    for (Stage* s : {&g_players, &g_others, &g_init}) {
        if (s->handle && g_world) (void)g_world->game_program_unwrap(s->handle);
        s->handle = 0;
    }
    logf(KILN_LOG_WARN, "visuals: body shapes are drawn at the game's size here: %s", why.c_str());
    report(kScaleRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

void fail_labels(const std::string& why) {
    if (g_label_phase.exchange(kFailed) == kFailed) return;
    g_labels_ok.store(false);
    logf(KILN_LOG_WARN, "visuals: body shapes leave nameplates and prompts where the game puts them here: %s", why.c_str());
    report(kLabelRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

// ---- the drawn size: After stages on the render transform programs (client world slices: its thread or workers) ----
struct ScaleRun {
    KilnGameSlice* slice;
    const Stage* stage;
};

uint32_t KILN_CALL scale_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    kbody::Factors f;
    // may_hold first: most drawn entities are props and creatures while most shapes are players'
    if (!g_table.may_hold(e) || !g_table.find(e, &f) || kbody::unit_drawn(f)) return 0;
    auto* run = static_cast<ScaleRun*>(user);
    uint32_t csize = 0, rsize = 0;
    uint8_t cw = 0, rw = 0;
    const auto* cur = static_cast<const uint8_t*>(
        g_world->game_slice_slot(run->slice, iter, KILN_GAME_LIST_READ, run->stage->cur_slot.load(), &csize, &cw));
    auto* rt = static_cast<uint8_t*>(
        g_world->game_slice_slot(run->slice, iter, KILN_GAME_LIST_WRITE, run->stage->rt_slot.load(), &rsize, &rw));
    const uint32_t ca = g_cur_scale.load(), ra = g_rt_scale.load();
    if (!cur || !rt || !rw || ca + 12 > csize || ra + 12 > rsize) return 0;
    float c[3], out[3];
    std::memcpy(c, cur + ca, sizeof c);
    kbody::drawn_scale(c, f, out);
    std::memcpy(rt + ra, out, sizeof out);  // the client world's own copy: never saved or sent
    return 0;
}

void KILN_CALL stage_scale(KilnGameSlice* slice, void* user) {
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count || !g_table.live() ||
        !g_scale_ok.load(std::memory_order_relaxed))
        return;
    ScaleRun run{slice, static_cast<const Stage*>(user)};
    if (run.stage->cur_slot.load() < 0 || run.stage->rt_slot.load() < 0) return;
    g_world->game_slice_iterate(slice, &scale_one, &run);
}

// ---- the feet: links around the game's "ground into the character's space" (the pose workers, every solver at work) ----
using PlanesFn = void(KILN_CALL*)(void* const* eval, void* node, const void* settings, uint8_t* ground, const void* run);
struct FeetLink {
    const char *symbol, *label;
    PlanesFn hook;
    uintptr_t target = 0;
    void* orig = nullptr;  // written by the first link before it is in; a later one keeps it
    KilnHandle handle = 0;
};
void KILN_CALL hk_feet_planes(void* const* eval, void* node, const void* settings, uint8_t* ground, const void* run);
void KILN_CALL hk_paw_planes(void* const* eval, void* node, const void* settings, uint8_t* ground, const void* run);
FeetLink g_feet{"anim/FeetPlanes", "visuals/FeetPlanes", &hk_feet_planes};
FeetLink g_paws{"anim/PawPlanes", "visuals/PawPlanes", &hk_paw_planes};
kbody::FeetLayout g_feet_layout;  // written once before a link can be in
const KilnHooksApi* g_hooks = nullptr;
bool g_feet_ok = false, g_feet_said = false;  // main thread
std::string g_feet_why;                       // why not, said when a shape is first drawn

void KILN_CALL hk_feet_planes(void* const* eval, void* node, const void* settings, uint8_t* ground, const void* run) {
    const auto orig = reinterpret_cast<PlanesFn>(g_feet.orig);
    const float factor = kbody::feet_factor(g_table, g_feet_layout, eval[0]);
    if (factor == 1.f) return orig(eval, node, settings, ground, run);
    kbody::with_level_feet(factor, g_feet_layout, ground, [&] { orig(eval, node, settings, ground, run); });
}

void KILN_CALL hk_paw_planes(void* const* eval, void* node, const void* settings, uint8_t* ground, const void* run) {
    const auto orig = reinterpret_cast<PlanesFn>(g_paws.orig);
    const float factor = kbody::feet_factor(g_table, g_feet_layout, eval[0]);
    if (factor == 1.f) return orig(eval, node, settings, ground, run);
    kbody::with_level_paws(factor, g_feet_layout, settings, ground, [&] { orig(eval, node, settings, ground, run); });
}

// What is missing for the links, or nothing.
std::string resolve_feet() {
    const auto cst = [](const char* name, uint32_t* out) {
        int64_t v = -1;
        if (!g_api->constant || g_api->constant(ks(name), &v) != KILN_OK || v < 0 || v > UINT32_MAX) return false;
        *out = static_cast<uint32_t>(v);
        return true;
    };
    kbody::FeetLayout& l = g_feet_layout;
    if (!g_api->feature || !g_api->feature(ks(kFeetRow)) || !g_api->symbol ||
        g_api->symbol(ks(g_feet.symbol), &g_feet.target) != KILN_OK || !g_feet.target ||
        g_api->symbol(ks(g_paws.symbol), &g_paws.target) != KILN_OK || !g_paws.target ||
        !cst("anim/instance.kind", &l.kind) || !cst("anim/instance.entity", &l.entity) ||
        !cst("anim/instance.client_kind", &l.client_kind) || !cst("anim/feet.ground", &l.ground) ||
        !cst("anim/feet.left", &l.left) || !cst("anim/feet.right", &l.right) || !cst("anim/paws.ground", &l.paw_ground) ||
        !cst("anim/paws.list", &l.paws) || !cst("anim/paws.stride", &l.paw_stride) ||
        !cst("anim/paws.normal", &l.paw_normal) || !cst("anim/paws.count", &l.paw_count))
        return "sigdb feature visuals.body_feet is off on this build";
    g_hooks = kiln::hooks_v2(g_api);
    if (!g_hooks || !g_hooks->raw_detour || !g_hooks->revoke) return "kiln.hooks v2 is unavailable";
    return {};
}

void unlink_feet() {
    for (FeetLink* f : {&g_feet, &g_paws}) {
        if (f->handle) (void)g_hooks->revoke(f->handle);
        f->handle = 0;
    }
}

// Main thread. The links are in while a shape is drawn; without them the size is drawn all the same.
void arm_feet(bool want) {
    if (!want) return unlink_feet();
    for (FeetLink* f : {&g_feet, &g_paws}) {
        if (!g_feet_ok) break;
        if (f->handle) continue;
        KilnHookOrder order{};
        order.size = sizeof order;
        order.label = ks(f->label);
        void* again = nullptr;
        const KilnResult rc = g_hooks->raw_detour(g_owner, f->target, &order, reinterpret_cast<void*>(f->hook),
                                                  f->orig ? &again : &f->orig, &f->handle);
        if (rc == KILN_OK) continue;
        f->handle = 0;
        g_feet_ok = false;
        g_feet_why = std::string(f->symbol) + " could not be linked (rc=" + std::to_string(static_cast<int>(rc)) + ")";
        unlink_feet();
        report(kFeetRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, g_feet_why);
    }
    if (g_feet_ok || g_feet_said || g_feet_why.empty()) return;
    g_feet_said = true;
    logf(KILN_LOG_WARN, "visuals: the feet of a body with a shape may stand a little off the ground here: %s", g_feet_why.c_str());
}

// ---- labels: the client program (client world workers) ----
void KILN_CALL labels_update(KilnProgramCtx* ctx, void*) {
    const uint64_t pass = g_pass.load();
    const int32_t slot = g_label_slot.load();
    if (!pass || slot < 0 || !g_labels_ok.load()) return;  // no iteration at all (allowed in raw mode)
    alignas(16) uint64_t iter[kIterQwords] = {};
    if (g_world->iter_begin(ctx, iter, sizeof iter) != KILN_OK) return;
    const kbody::LabelLayout& l = g_labels_layout;
    uint64_t wrote = 0;
    {
        std::lock_guard lock(g_memo_mu);
        while (g_world->iter_next(ctx, iter, sizeof iter)) {
            auto* data = reinterpret_cast<uint8_t*>(iter[slot]);
            if (!data) continue;
            const KilnEntity e = g_world->current_entity(ctx);
            kbody::Factors f;
            const float factor = g_table.find(e, &f) ? f.labels : 1.f;
            if (g_memos.visit(e, data, l, factor, pass) != kbody::LabelDone::None) ++wrote;
        }
    }
    g_pass_ran.store(pass);
    if (wrote) g_label_writes.fetch_add(wrote, std::memory_order_relaxed);
}

// ---- the client world's Pre (main thread) ----
int32_t slot_of(int32_t program, int32_t list, const char* name) {
    KilnStr names[32];
    const int32_t n = g_world->game_program_list(KILN_WORLD_CLIENT, program, list, names, 32);
    const size_t len = std::strlen(name);
    for (int32_t i = 0; i < n && i < 32; ++i)
        if (names[i].len == len && std::memcmp(names[i].ptr, name, len) == 0) return i;
    return -1;
}

// kiln.types' layouts, once kiln.types is there. Each half fails on its own.
void resolve_layouts() {
    if (g_layouts_tried) return;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return;  // kiln.types loads after some services: asked again next step
    g_layouts_tried = true;
    uint64_t ct = 0, rt = 0, sc = 0;
    uint32_t cts = 0, rts = 0, scs = 0;
    // kiln-game-value: kiln.types keen::WorldTransform.scale (must reflect as a 12-byte float3)
    const bool scale = kiln::game_enum::field(t, "keen::ecs::CurrentTransform", "transform", &ct, &cts) &&
                       kiln::game_enum::field(t, "keen::ecs::RenderTransform", "transform", &rt, &rts) &&
                       kiln::game_enum::field(t, "keen::WorldTransform", "scale", &sc, &scs) && scs == 12 &&
                       sc + scs <= cts && sc + scs <= rts;
    if (scale) {
        g_cur_scale.store(static_cast<uint32_t>(ct + sc));
        g_rt_scale.store(static_cast<uint32_t>(rt + sc));
        g_scale_ok.store(true);
    } else if (g_scale_phase.load() != kOff) {
        fail_scale("the game's reflection does not have CurrentTransform.transform, RenderTransform.transform and "
                   "WorldTransform.scale (float3) as Kiln knows them on this build");
    }
    uint64_t hb = 0, ip = 0, lo = 0, wo = 0;
    uint32_t hbs = 0, ips = 0, los = 0, wos = 0;
    const uint32_t size = kiln::game_enum::type_size(t, "keen::ecs::UiOffsets");
    kbody::LabelLayout layout;
    // kiln-game-value: kiln.types keen::ecs::Offset.localOffset / .worldOffset (each must reflect as a 12-byte float3)
    bool labels = kiln::game_enum::field(t, "keen::ecs::UiOffsets", "healthBarOffset", &hb, &hbs) &&
                  kiln::game_enum::field(t, "keen::ecs::UiOffsets", "interactionPromptOffset", &ip, &ips) &&
                  kiln::game_enum::field(t, "keen::ecs::Offset", "localOffset", &lo, &los) &&
                  kiln::game_enum::field(t, "keen::ecs::Offset", "worldOffset", &wo, &wos) && los == 12 && wos == 12 &&
                  lo + 12 <= hbs && wo + 12 <= hbs && lo + 12 <= ips && wo + 12 <= ips;
    if (labels) {
        const uint32_t vec[4] = {static_cast<uint32_t>(hb + lo), static_cast<uint32_t>(hb + wo),
                                 static_cast<uint32_t>(ip + lo), static_cast<uint32_t>(ip + wo)};
        labels = kbody::label_layout(size, vec, &layout);
    }
    if (labels) {
        g_labels_layout = layout;
        g_labels_ok.store(true);
    } else if (g_label_phase.load() != kOff) {
        fail_labels("the game's reflection does not have UiOffsets (healthBarOffset, interactionPromptOffset) and "
                    "Offset (localOffset, worldOffset) as Kiln knows them on this build");
    }
}

// Wraps one render transform program once its client directory is there. False while it is not (asked again).
bool wrap(Stage& s) {
    if (s.handle) return true;
    if (s.off) return false;
    const int32_t idx = g_world->game_program_find(KILN_WORLD_CLIENT, ks(s.program));
    if (idx < 0) return false;  // the client world's directory is not read yet
    const int32_t c = slot_of(idx, KILN_GAME_LIST_READ, "CurrentTransform");
    const int32_t r = slot_of(idx, KILN_GAME_LIST_WRITE, "RenderTransform");
    if (c < 0 || r < 0) {
        s.off = true;
        logf(KILN_LOG_INFO, "visuals: %s no longer reads CurrentTransform and writes RenderTransform on this build: "
                            "body shapes of the entities it draws keep the game's size", s.program);
        return false;
    }
    s.cur_slot.store(c);
    s.rt_slot.store(r);
    const KilnResult rc =
        g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, idx, KILN_WRAP_AFTER, 0, &stage_scale, &s, &s.handle);
    if (rc == KILN_ERR_UNAVAILABLE) {
        s.handle = 0;
        fail_scale("kiln.world cannot wrap the client world's programs here (systems.wraps.client off, or native SET is "
                   "loaded)");
        return false;
    }
    if (rc != KILN_OK) {
        s.handle = 0;
        if (++s.tries >= 5) fail_scale(std::string("kiln.world refused the stage on ") + s.program + " (" +
                                       std::to_string(static_cast<int>(rc)) + ")");
        return false;
    }
    s.tries = 0;
    return true;
}

void check_stage(const Stage& s) {
    if (!s.handle) return;
    KilnGameWrapInfo w{};
    w.size = sizeof w;
    if (g_world->game_wrap_info(s.handle, &w) != KILN_OK) return;
    if (w.state == KILN_WRAP_REFUSED || w.state == KILN_WRAP_REMOVED || w.disabled != KILN_WRAP_OK)
        fail_scale(std::string("the stage on ") + s.program + " stopped: " + (w.detail[0] ? w.detail : "refused or disabled"));
}

void check_label_program() {
    if (!g_label_prog || g_label_phase.load() == kFailed) return;
    int32_t state = 0;
    KilnStr why{};
    if (g_world->program_world_state(g_label_prog, KILN_WORLD_CLIENT, &state, &why) != KILN_OK) return;
    if (state == KILN_PROGRAM_REFUSED || state == KILN_PROGRAM_FAULTED)
        fail_labels(std::string("the label program ") + (state == KILN_PROGRAM_FAULTED ? "faulted" : "was refused") +
                    (why.len ? ": " + std::string(why.ptr, why.len) : std::string()));
}

void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    if (!tick) return;
    ++g_pre;
    resolve_layouts();
    const uint64_t session = g_world->game_world_session(KILN_WORLD_CLIENT);
    if (session != g_session) {  // another world: its entities are new (the stages follow by program name)
        g_session = session;
        std::lock_guard lock(g_memo_mu);
        g_memos.clear();
        g_plan.reset();
        g_pass.store(0);
    }
    // The drawn size: stages from the first row on, idle (no iteration) while there are none.
    if (g_scale_phase.load() == kWaiting && g_scale_ok.load() && g_table.live()) {
        const bool a = wrap(g_players), b = wrap(g_others), c = wrap(g_init);
        if (g_scale_phase.load() == kWaiting && (a || b || c)) {
            g_scale_phase.store(kOn);
            if (!g_said_scale) {
                g_said_scale = true;
                logf(KILN_LOG_INFO, "visuals: body shapes drawn here (%u entities)", g_table.live());
            }
        }
    } else if (g_scale_phase.load() == kOn) {
        (void)wrap(g_players);  // the others, if their directory came later
        (void)wrap(g_others);
        (void)wrap(g_init);
    }
    arm_feet(g_scale_phase.load() == kOn && g_table.live());
    // Labels: a pass when the table changed, and now and then while anything is scaled.
    if (g_label_phase.load() == kWaiting || g_label_phase.load() == kOn) {
        const uint64_t done = g_plan.pending();
        const bool ran = done && g_pass_ran.load() == done;
        if (ran) {
            std::lock_guard lock(g_memo_mu);
            g_memos.prune(done);
        }
        size_t memos = 0;
        {
            std::lock_guard lock(g_memo_mu);
            memos = g_memos.size();
        }
        const uint64_t pass =
            g_labels_ok.load() ? g_plan.next(tick->step, g_table.version(), g_table.live() || memos, ran, kLabelEvery) : 0;
        g_pass.store(pass);
        if (!g_said_labels && g_label_writes.load(std::memory_order_relaxed)) {
            g_said_labels = true;
            g_label_phase.store(kOn);
            logf(KILN_LOG_INFO, "visuals: body shapes move nameplates and prompts here");
        }
    }
    if (g_pre % kCheckEvery == 0) {
        check_stage(g_players);
        check_stage(g_others);
        check_stage(g_init);
        check_label_program();
    }
}

}  // namespace

void body_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

void body_ready(const KilnCapsApi* caps, const KilnWorldApi* world) {
    g_caps = caps;
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER) {
        report(kScaleRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only");
        report(kLabelRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only");
        report(kFeetRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only");
        return;
    }
    const bool scale_held = held(kScaleRow), labels_held = held(kLabelRow);
    if (scale_held) report(kScaleRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
    if (labels_held) report(kLabelRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
    if (scale_held && labels_held) return;
    const char* missing = nullptr;
    if (!world || world->header.size < offsetof(KilnWorldApi, game_world_session) + sizeof(void*) ||
        world->header.size < offsetof(KilnWorldApi, unbind_program_world) + sizeof(void*))
        missing = "kiln.world is missing or older than the client-world programs and wraps";
    if (missing) {
        if (!scale_held) report(kScaleRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, missing);
        if (!labels_held) report(kLabelRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, missing);
        return;
    }
    g_world = world;
    if (g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &g_pre_sub) !=
        KILN_OK) {
        const std::string why = "the client world's tick could not be subscribed";
        if (!scale_held) report(kScaleRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, why);
        if (!labels_held) report(kLabelRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, why);
        return;
    }
    if (!scale_held) {
        g_scale_phase.store(kWaiting);
        report(kScaleRow, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        const bool feet_held = held(kFeetRow);
        g_feet_why = feet_held ? "visuals.body_feet is held by the client gate" : resolve_feet();
        g_feet_ok = g_feet_why.empty();
        report(kFeetRow, g_feet_ok ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
               g_feet_ok ? KILN_CAP_REASON_NONE : feet_held ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_SYMBOL_MISSING, g_feet_why);
    }
    if (!labels_held) {
        // Registered now: a client program joins the next client world (one that runs already does not get it).
        const KilnStr write[] = {{"UiOffsets", 9}};
        KilnProgramDesc d{};
        d.size = sizeof d;
        d.name = ks(kLabelProgram);
        d.update = &labels_update;
        d.write = KilnNames{write, 1, 0};
        const KilnResult rc = world->register_program_world(g_owner, KILN_WORLD_CLIENT, &d, &g_label_prog);
        const int32_t slot = rc == KILN_OK ? world->program_slot(g_label_prog, KILN_SLOT_WRITE, ks("UiOffsets")) : -1;
        if (rc != KILN_OK || slot < 0) {
            const std::string why = rc == KILN_ERR_UNAVAILABLE
                                        ? "world.programs.client is not available here"
                                        : "kiln.world refused the label program (" + std::to_string(static_cast<int>(rc)) + ")";
            g_label_prog = 0;
            report(kLabelRow, KILN_CAP_UNAVAILABLE, rc == KILN_ERR_UNAVAILABLE ? KILN_CAP_REASON_SERVICE_MISSING
                                                                                : KILN_CAP_REASON_FAULTED, why);
            g_label_phase.store(kFailed);
        } else {
            g_label_slot.store(slot);
            g_label_phase.store(kWaiting);
            report(kLabelRow, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        }
    }
}

void body_unload() {
    unlink_feet();
    g_scale_ok.store(false);
    g_labels_ok.store(false);
    g_pass.store(0);
    if (g_world) {
        for (Stage* s : {&g_players, &g_others, &g_init}) {
            if (s->handle) (void)g_world->game_program_unwrap(s->handle);
            s->handle = 0;
        }
        if (g_label_prog) (void)g_world->unbind_program_world(g_label_prog);
    }
    g_label_prog = 0;
    if (g_pre_sub && g_api && g_api->unsubscribe) (void)g_api->unsubscribe(g_pre_sub);
    g_pre_sub = 0;
    g_owners.clear_all();
}

void body_retire(KilnOwner owner) { g_owners.clear_owner(owner); }

KilnResult KILN_CALL body_shapes(KilnOwner owner, const KilnVisualsBodyShape* rows, uint32_t count, uint32_t row_size,
                                 uint32_t flags) {
    if (!g_api) return KILN_ERR_UNAVAILABLE;
    const KilnResult rc = g_owners.apply(owner, rows, count, row_size, flags);
    if (rc != KILN_OK || kbl::layer_draws_sizes() || g_said_width.load(std::memory_order_relaxed) || g_scale_phase.load() == kOff)
        return rc;
    for (uint32_t i = 0; i < count; ++i) {
        KilnVisualsBodyShape r;
        std::memcpy(&r, reinterpret_cast<const uint8_t*>(rows) + static_cast<size_t>(i) * row_size, sizeof r);
        if (!kbody::width_differs(kbody::Factors{r.height, r.width, r.labels}) || g_said_width.exchange(true)) continue;
        logf(KILN_LOG_INFO, "visuals: BodyShape.Width (%.6g) is saved and sent but not drawn here (visuals.body_proportions "
                            "is off). The body, gear and held items use Height (%.6g) on all axes.",
             static_cast<double>(r.width), static_cast<double>(r.height));
        break;
    }
    return rc;
}

}  // namespace kbs
