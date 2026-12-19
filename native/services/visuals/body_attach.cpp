// SPDX-License-Identifier: MIT
// gate: binder visuals (held items on an unevenly scaled body: the item's own RenderTransform orientation and scale right after the game's slot split, client world only)
// kiln.visuals held items on an unevenly scaled body (body-width-attach; docs/re/character-editor-body.md 3.8):
//  - The link: an observe tap (visuals.slotAttachment.slotWorld, attach/SlotWorldTap) on the success branch of the
//    client's slot attachment step, right after speed/SlotToWorld split the slot's matrix into the item's orientation
//    and scale. When the matrix is sheared (its holder is drawn with unequal scale axes: World.SetTransformScale with
//    unequal axes, a BodyShape with Width != Height, a rider on such a mount), the orientation becomes the matrix's
//    y-first orthonormal basis and the scale its uniform part (body_attach_core.h). The position (the hand bone's, exact
//    in the game) and every similar slot stay the game's, byte for byte.
//  - The scan: the client program kiln_visuals_body_attach_scan reads the drawn scale of every holder
//    (AnimationGraphSlotComponent + RenderTransform) every kScanIdle client steps and iterates nothing between. The link
//    is made when a scan finds a holder drawn unevenly and taken away after kCleanScans clean scans in a row. Before the
//    first link no Kiln code runs in the attachment step; the gate's patch stays after it (no subscriber: it returns).
// Client presentation only: the server, the save, the network and the game's own slot matrices stay as they are.
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "body_attach.h"
#include "body_attach_core.h"
#include "game_functions/visuals.g.h"
#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

namespace kba {
namespace {

namespace gf = kiln::gate::functions;
namespace slot_attach = gf::visuals::slotAttachment;

constexpr char kRow[] = "visuals.body_attach";
constexpr char kScanProgram[] = "kiln_visuals_body_attach_scan";
// kiln-game-value: not a game value: Win64 null-guard page floor
constexpr uintptr_t kMinUserAddr = 0x10000;
// kiln-game-value: not a game value: the qwords of the scan program's iterator (ctx + two read slots, with room)
constexpr uint32_t kIterQwords = 16;
// kiln-game-value: not a game value: client steps between health checks of the scan program
constexpr uint64_t kCheckEvery = 30;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;
const KilnWorldApi* g_world = nullptr;

// Layouts (the Pre writes them once, before g_layout_ok with release; the link and the scan read them after acquire).
uint32_t g_matrix_local = 0;    // attach/compute.matrix_local: the slot matrix in the step's frame, rsp-relative
uint32_t g_orient = 0, g_scale = 0;  // keen::WorldTransform.orientation / .scale
uint32_t g_rt_scale = 0;             // RenderTransform.transform + WorldTransform.scale
std::atomic<bool> g_layout_ok{false};
bool g_layout_tried = false;

// The scan program and its passes (the Pre sets g_pass; the program's slices add to g_found and set g_ran).
KilnHandle g_scan_prog = 0;
std::atomic<int32_t> g_scan_rt{-1};
std::atomic<uint64_t> g_pass{0}, g_ran{0};
std::atomic<uint32_t> g_found{0};
kattach::Scan g_scan;  // Pre only
uint64_t g_session = 0, g_pre = 0;
KilnHandle g_pre_sub = 0;

std::atomic<bool> g_faulted{false};
std::atomic<uint64_t> g_fixed{0};
std::mutex g_mu;  // the link: Pre and unload
gf::Subscription g_link;
bool g_can = false, g_said_fault = false, g_said_on = false, g_failed = false;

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

void report(uint32_t state, uint32_t reason, const std::string& text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(kRow), state, reason, KilnStr{text.data(), text.size()});
}

bool feat(const char* name) { return g_api && g_api->feature && g_api->feature(ks(name)); }

bool cst(const char* name, uint32_t* out) {
    int64_t v = -1;
    if (!g_api || !g_api->constant || g_api->constant(ks(name), &v) != KILN_OK || v < 0) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

// Off for the session (main thread): stop scanning, say why once. The Pre unlinks next (sync_link_locked).
void fail(const std::string& why) {
    if (g_failed) return;
    g_failed = true;
    g_pass.store(0);
    logf(KILN_LOG_WARN, "visuals: held items of unevenly scaled bodies stay where the game puts them here: %s", why.c_str());
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

// ---- the link (client world job workers) ----
int guarded_fix(void* transform, const void* stack) noexcept {
    __try {
        auto* wt = static_cast<uint8_t*>(transform);
        const auto* m = reinterpret_cast<const float*>(static_cast<const uint8_t*>(stack) + g_matrix_local);
        return kattach::fix_slot_world(wt, m, g_orient, g_scale) ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

void on_slot_world(const slot_attach::tap_slotWorld::Event& ev) {
    if (!g_layout_ok.load(std::memory_order_acquire) || g_faulted.load(std::memory_order_relaxed)) return;
    if (reinterpret_cast<uintptr_t>(ev.transform) < kMinUserAddr || reinterpret_cast<uintptr_t>(ev.stack) < kMinUserAddr)
        return;
    const int r = guarded_fix(ev.transform, ev.stack);
    if (r > 0) g_fixed.fetch_add(1, std::memory_order_relaxed);
    if (r < 0) g_faulted.store(true, std::memory_order_release);
}

void on_link_disabled(KilnHandle) { g_faulted.store(true, std::memory_order_release); }

// ---- the scan (client world workers, once per slice) ----
int guarded_uneven(const void* rt) noexcept {
    __try {
        float s[3];
        std::memcpy(s, static_cast<const uint8_t*>(rt) + g_rt_scale, sizeof s);
        return kattach::uneven(s) ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

void KILN_CALL scan_update(KilnProgramCtx* ctx, void*) {
    const uint64_t pass = g_pass.load(std::memory_order_acquire);
    const int32_t slot = g_scan_rt.load(std::memory_order_relaxed);
    if (!pass || slot < 0 || !g_layout_ok.load(std::memory_order_acquire)) return;  // no iteration at all (raw mode)
    alignas(16) uint64_t iter[kIterQwords] = {};
    if (g_world->iter_begin(ctx, iter, sizeof iter) != KILN_OK) return;
    uint32_t found = 0;
    bool bad = false;
    while (g_world->iter_next(ctx, iter, sizeof iter)) {  // to the end: stopping early is fatal in the engine
        const void* rt = reinterpret_cast<const void*>(iter[slot]);
        if (bad || !rt || reinterpret_cast<uintptr_t>(rt) < kMinUserAddr) continue;
        const int r = guarded_uneven(rt);
        if (r > 0) ++found;
        if (r < 0) bad = true;
    }
    if (bad) g_faulted.store(true, std::memory_order_release);
    if (found) g_found.fetch_add(found, std::memory_order_relaxed);
    g_ran.store(pass, std::memory_order_release);
}

// ---- the client world's Pre (main thread) ----
void resolve_layouts() {
    if (g_layout_tried) return;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return;  // kiln.types loads after some services: asked again next step
    g_layout_tried = true;
    // kiln-game-value: not a game value: the bytes Kiln writes (a float4 quaternion, a float3 scale), held to kiln.types
    constexpr uint32_t kQuatBytes = 16, kScaleBytes = 12;
    uint64_t ori = 0, sc = 0, rt = 0;
    uint32_t oris = 0, scs = 0, rts = 0;
    const uint32_t wt_size = kiln::game_enum::type_size(t, "keen::WorldTransform");
    const uint32_t rt_size = kiln::game_enum::type_size(t, "keen::ecs::RenderTransform");
    const bool ok = kiln::game_enum::field(t, "keen::WorldTransform", "orientation", &ori, &oris) &&
                    kiln::game_enum::field(t, "keen::WorldTransform", "scale", &sc, &scs) &&
                    kiln::game_enum::field(t, "keen::ecs::RenderTransform", "transform", &rt, &rts) &&
                    oris == kQuatBytes && scs == kScaleBytes && rts == wt_size && wt_size &&
                    ori + kQuatBytes <= wt_size && sc + kScaleBytes <= wt_size && rt + wt_size <= rt_size;
    if (!ok) {
        fail("the game's reflection does not have WorldTransform (orientation, scale) and RenderTransform.transform as "
             "Kiln knows them on this build");
        return;
    }
    g_orient = static_cast<uint32_t>(ori);
    g_scale = static_cast<uint32_t>(sc);
    g_rt_scale = static_cast<uint32_t>(rt + sc);
    g_layout_ok.store(true, std::memory_order_release);
}

void check_scan_program() {
    int32_t state = 0;
    KilnStr why{};
    if (!g_scan_prog || g_world->program_world_state(g_scan_prog, KILN_WORLD_CLIENT, &state, &why) != KILN_OK) return;
    if (state == KILN_PROGRAM_REFUSED || state == KILN_PROGRAM_FAULTED)
        fail(std::string("the holder scan ") + (state == KILN_PROGRAM_FAULTED ? "faulted" : "was refused") +
             (why.len ? ": " + std::string(why.ptr, why.len) : std::string()));
}

// Caller holds g_mu.
void sync_link_locked(bool want) {
    if (g_faulted.load(std::memory_order_acquire) && !g_said_fault) {
        g_said_fault = true;
        fail("the link after the slot split or the holder scan faulted");
    }
    want = want && !g_failed && g_can && g_layout_ok.load(std::memory_order_acquire);
    if (want == static_cast<bool>(g_link)) return;
    if (!want) {
        g_link.reset();
        return;
    }
    g_link = slot_attach::tap_slotWorld::observe<&on_slot_world>(g_owner, 0, 0, kRow, &on_link_disabled);
    if (!g_link) {
        fail("kiln.gate.functions refused the link (rc=" + std::to_string(g_link.status()) + ")");
        g_link.reset();
        return;
    }
    if (!g_said_on) {
        g_said_on = true;
        logf(KILN_LOG_INFO, "visuals: a holder is drawn with unequal scale axes: held items follow its hands (link at 0x%llx)",
             static_cast<unsigned long long>(slot_attach::tap_slotWorld::address()));
    }
}

void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    if (!tick) return;
    if (!g_failed) {
        ++g_pre;
        resolve_layouts();
        const uint64_t session = g_world->game_world_session(KILN_WORLD_CLIENT);
        if (session != g_session) {  // another client world: its holders are new
            g_session = session;
            g_scan.reset();
            g_pass.store(0);
            g_ran.store(0);
            g_found.store(0);
        }
        if (g_pre % kCheckEvery == 0) check_scan_program();
    }
    if (!g_failed) {
        const uint64_t pass = g_scan.next(tick->step, g_ran.load(std::memory_order_acquire), g_found.load());
        if (pass != g_pass.load()) {
            g_found.store(0);  // a new pass counts from zero (no slice runs now: the Pre is before the world's programs)
            g_pass.store(pass, std::memory_order_release);
        }
    }
    std::lock_guard lk(g_mu);
    sync_link_locked(g_scan.want);  // unlinks once failed
}

}  // namespace

void attach_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

void attach_ready(const KilnCapsApi* caps, const KilnWorldApi* world) {
    g_caps = caps;
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only");
        return;
    }
    if (g_caps && kiln_caps_held(g_caps, ks(kRow))) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
        return;
    }
    if (!feat("visuals.body_attach") || !slot_attach::tap_slotWorld::is_resolved() ||
        !cst("attach/compute.matrix_local", &g_matrix_local)) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "sigdb feature visuals.body_attach (attach/SlotWorldTap, attach/compute.matrix_local) is off on this build");
        return;
    }
    if (!world || world->header.size < offsetof(KilnWorldApi, game_world_session) + sizeof(void*) ||
        world->header.size < offsetof(KilnWorldApi, unbind_program_world) + sizeof(void*)) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
               "kiln.world is missing or older than the client-world programs");
        return;
    }
    g_world = world;
    // The scan: registered now, it joins the next client world (one that runs already does not get it).
    const KilnStr read[] = {{"AnimationGraphSlotComponent", 27}, {"RenderTransform", 15}};
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.name = ks(kScanProgram);
    d.update = &scan_update;
    d.read = KilnNames{read, 2, 0};
    const KilnResult rc = world->register_program_world(g_owner, KILN_WORLD_CLIENT, &d, &g_scan_prog);
    const int32_t slot = rc == KILN_OK ? world->program_slot(g_scan_prog, KILN_SLOT_READ, read[1]) : -1;
    if (rc != KILN_OK || slot < 0) {
        g_scan_prog = 0;
        report(KILN_CAP_UNAVAILABLE, rc == KILN_ERR_UNAVAILABLE ? KILN_CAP_REASON_SERVICE_MISSING : KILN_CAP_REASON_FAULTED,
               rc == KILN_ERR_UNAVAILABLE ? "world.programs.client is not available here"
                                          : "kiln.world refused the holder scan (" + std::to_string(static_cast<int>(rc)) + ")");
        return;
    }
    g_scan_rt.store(slot);
    if (g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &g_pre_sub) !=
        KILN_OK) {
        (void)world->unbind_program_world(g_scan_prog);
        g_scan_prog = 0;
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "the client world's tick could not be subscribed");
        return;
    }
    {
        std::lock_guard lk(g_mu);
        g_can = true;
    }
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    logf(KILN_LOG_INFO, "visuals: held items on unevenly scaled bodies ready (link at 0x%llx, made while a holder is "
                        "drawn with unequal axes)",
         static_cast<unsigned long long>(slot_attach::tap_slotWorld::address()));
}

void attach_unload() {
    g_layout_ok.store(false, std::memory_order_release);
    g_pass.store(0);
    {
        std::lock_guard lk(g_mu);
        g_can = false;
        g_link.reset();
    }
    if (g_world && g_scan_prog) (void)g_world->unbind_program_world(g_scan_prog);
    g_scan_prog = 0;
    if (g_pre_sub && g_api && g_api->unsubscribe) (void)g_api->unsubscribe(g_pre_sub);
    g_pre_sub = 0;
}

}  // namespace kba
