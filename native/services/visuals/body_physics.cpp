// SPDX-License-Identifier: MIT
// gate: binder visuals (kiln.internal.body_physics: server collider shape builder, server/client step & movement collider config, and local client 3C camera profile hooks)
// kiln.internal.body_physics v1 (char-1b2-body; native/core/abi/services/kiln_body_physics.h):
//  - Colliders (visuals.body_colliders, server & hosted server world): BEFORE subscription on visuals.bodyShapeBuilder
//    (body/ShapeBuilder). On server worlds only (dedicated server, or hosted server world identified via BEFORE/AFTER
//    wraps on KILN_WORLD_SERVER's collider and move_colliders), replaces the 32-byte pose pointer with a thread-local
//    copy whose scale (+0x0c) is multiplied by BodyShape.Colliders, updates record+scale, and flips shapes[0]'s cached
//    template hash when shape_count > 0 and the scale changed so Jolt shapes rebuild cleanly. CurrentTransform.scale is
//    never written, so vanilla clients never see the size (owner decision D1). A record of the game's collider mirror
//    (its flags hold body/collider.mirror_flag) takes the source record's scale, already multiplied here, so it is never
//    multiplied again, only rebuilt when that scale changed (kbody_phys::plan_collider).
//  - Step & movement collider (visuals.body_step, server & client prediction): BEFORE subscription on
//    rules.resolveActorCollider (rules/ResolveActorCollider). Replaces arg5 ({Locomotion*, MovementColliderConfig*})
//    with a thread-local 2-pointer array pointing at a per-call scaled copy of keen::ecs::MovementColliderConfig
//    (width/height by Colliders, maxStepHeightVoxels/Props by Step); never writes the shared array or template.
//  - Camera (visuals.body_camera, client only): AFTER subscription on visuals.cameraEvaluateProfile
//    (body/CameraEvaluateProfile). Scales the evaluated 3C camera profile's pivot world Y, local offset XYZ, and boom
//    arm distance by the local player's BodyShape.Camera factor before state blending and camera collision.
// All three hooks are lazily armed only while a row requires them (the camera: the local player's own row), and disarmed
// when none do (after pending collider resets complete).
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "body_physics.h"
#include "body_physics_core.h"
#include "game_functions/rules.g.h"
#include "game_functions/visuals.g.h"
#include "game_functions/world.g.h"
#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_body_physics.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

namespace kbp {
namespace {

namespace gf = kiln::gate::functions;

constexpr char kCollidersRow[] = "visuals.body_colliders";
constexpr char kStepRow[] = "visuals.body_step";
constexpr char kCameraRow[] = "visuals.body_camera";
// kiln-game-value: not a game value: Win64 null-guard page floor
constexpr uintptr_t kMinUserAddr = 0x10000;
// kiln-game-value: not a game value: server ticks to keep a reset-pending collider entity armed (live entities rebuild
// on tick 1; despawned entities drop after this many ticks so the hook disarms)
constexpr uint32_t kResetKeepTicks = 20u;
// kiln-game-value: not a game value: server ticks between hosted server collider wrap health checks
constexpr uint64_t kCheckEvery = 30u;
// kiln-game-value: not a game value: per-thread ring depth for MovementColliderConfig copies (power of 2)
constexpr uint32_t kMoveRingDepth = 4u;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;
const KilnWorldApi* g_world = nullptr;
const KilnClientApi* g_client = nullptr;
std::atomic<bool> g_started{false};
bool g_is_dedicated_server = false;

// Heap-allocated for process lifetime so static destruction never races hooked game worker threads.
kbody_phys::Table& g_server_table = *new kbody_phys::Table();
kbody_phys::Owners& g_server_owners = *new kbody_phys::Owners(g_server_table, /*track_collider_resets=*/true);
kbody_phys::Table& g_client_table = *new kbody_phys::Table();
kbody_phys::Owners& g_client_owners = *new kbody_phys::Owners(g_client_table, /*track_collider_resets=*/false);

// Resolved layouts (written before their *_ok atomic is set with release ordering).
kbody_phys::ColliderLayout g_collider_layout;
std::atomic<bool> g_collider_layout_ok{false};
kbody_phys::MoveColliderLayout g_move_layout;
std::atomic<bool> g_move_layout_ok{false};
kbody_phys::CameraProfileLayout g_camera_layout;
std::atomic<bool> g_camera_layout_ok{false};

// Hosted client: distinguish KILN_WORLD_SERVER's ColliderWorld* from KILN_WORLD_CLIENT's collider_client.
thread_local int t_server_collider_depth = 0;
std::atomic<uintptr_t> g_server_collider_world{0};

struct ServerWrap {
    const char* program;
    KilnHandle before = 0;
    KilnHandle after = 0;
    bool off = false;
    uint32_t tries = 0;
};
ServerWrap g_wrap_collider{"collider"}, g_wrap_move_colliders{"move_colliders"};

// Local player's active Camera factor (refreshed on client Pre and set_shapes(CLIENT)).
std::atomic<float> g_local_camera_factor{1.f};

// Fault flags (set by SEH guard or kiln.gate.functions on_disabled).
std::atomic<bool> g_colliders_faulted{false};
std::atomic<bool> g_step_faulted{false};
std::atomic<bool> g_camera_faulted{false};

struct HookState {
    std::mutex mu;
    bool ready = false;
    bool can_colliders = false;
    bool can_step = false;
    bool can_camera = false;
    bool move_layout_tried = false;
    bool colliders_reported_fault = false;
    bool step_reported_fault = false;
    bool camera_reported_fault = false;
    gf::Subscription sub_collider;
    gf::Subscription sub_step;
    gf::Subscription sub_camera;
};
HookState& g_hooks = *new HookState();

KilnHandle g_server_pre_sub = 0;
KilnHandle g_client_pre_sub = 0;
KilnHandle g_world_sub = 0;
uint64_t g_server_session = 0;
uint64_t g_server_pre_ticks = 0;

struct MoveSlot {
    void* slots[2]{};
    alignas(16) uint8_t cfg[kbody_phys::kMoveCfgMax]{};
};
thread_local float t_collider_pose[8]{};
thread_local MoveSlot t_move_ring[kMoveRingDepth]{};
thread_local uint32_t t_move_idx = 0;

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

void logf(int level, const char* fmt, ...) {
    if (!g_api || !g_api->log) return;
    char buf[384];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0)
        g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n) < sizeof buf ? static_cast<size_t>(n) : sizeof buf - 1});
}

void report(const char* row, uint32_t state, uint32_t reason, const std::string& text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(row), state, reason, KilnStr{text.data(), text.size()});
}

bool held(const char* row) { return g_caps && kiln_caps_held(g_caps, ks(row)); }

bool feat(const char* name) { return g_api && g_api->feature && g_api->feature(ks(name)); }

bool cst(const char* name, uint32_t* out) {
    int64_t v = -1;
    if (!g_api || !g_api->constant || g_api->constant(ks(name), &v) != KILN_OK || v < 0) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

// ---- SEH-guarded raw memory helpers (no C++ objects with destructors inside) ----

int guarded_read_u32(const void* base, uint32_t off, uint32_t* out) noexcept {
    __try {
        std::memcpy(out, static_cast<const uint8_t*>(base) + off, sizeof(*out));
        return 1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

int guarded_plan_collider(void* record, const void* pose, const kbody_phys::ColliderLayout* layout,
                          kbody_phys::Factors f, uint8_t entry_flags, float out_pose[8], bool* out_rebuilt) noexcept {
    __try {
        return kbody_phys::plan_collider(static_cast<uint8_t*>(record), static_cast<const float*>(pose), *layout, f,
                                         entry_flags, out_pose, out_rebuilt)
                   ? 1
                   : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

int guarded_prepare_move(void* arg5, const kbody_phys::MoveColliderLayout* layout, kbody_phys::Factors f,
                         MoveSlot* dst) noexcept {
    __try {
        void* const* orig_slots = static_cast<void* const*>(arg5);
        void* orig_loco = orig_slots[0];
        const void* orig_cfg = orig_slots[1];
        if (!orig_cfg || reinterpret_cast<uintptr_t>(orig_cfg) < kMinUserAddr) return 0;
        if (!kbody_phys::scale_move_collider(static_cast<const uint8_t*>(orig_cfg), dst->cfg, *layout, f)) return 0;
        dst->slots[0] = orig_loco;
        dst->slots[1] = dst->cfg;
        return 1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

int guarded_scale_camera(void* out_profile, const kbody_phys::CameraProfileLayout* layout, float factor) noexcept {
    __try {
        return kbody_phys::scale_camera_profile(static_cast<uint8_t*>(out_profile), *layout, factor) ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

uint32_t current_entity_of(void* ctx) noexcept {
    if (!ctx || reinterpret_cast<uintptr_t>(ctx) < kMinUserAddr) return 0;
    uint32_t id = 0;
    const auto r = gf::world::currentEntityId::call(g_owner, ctx, &id);
    if (!r.ok()) return 0;
    if (id == 0 && r.value && reinterpret_cast<uintptr_t>(r.value) >= kMinUserAddr) {
        uint32_t from_ptr = 0;
        if (guarded_read_u32(r.value, 0, &from_ptr) == 1) id = from_ptr;
    }
    return id;
}

// ---- hosted server collider world marker wraps ----

void KILN_CALL stage_srv_collider_before(KilnGameSlice* slice, void*) {
    if (slice && slice->world_kind == KILN_WORLD_SERVER) ++t_server_collider_depth;
}

void KILN_CALL stage_srv_collider_after(KilnGameSlice* slice, void*) {
    if (slice && slice->world_kind == KILN_WORLD_SERVER && t_server_collider_depth > 0) --t_server_collider_depth;
}

void unwrap_server_collider_stages() {
    if (!g_world) return;
    for (ServerWrap* w : {&g_wrap_collider, &g_wrap_move_colliders}) {
        if (w->before) (void)g_world->game_program_unwrap(w->before);
        if (w->after) (void)g_world->game_program_unwrap(w->after);
        w->before = 0;
        w->after = 0;
    }
}

bool wrap_one_server_stage(ServerWrap& w) {
    if (w.before && w.after) return true;
    if (w.off || !g_world) return false;
    const int32_t idx = g_world->game_program_find(KILN_WORLD_SERVER, ks(w.program));
    if (idx < 0) return false;
    if (!w.before) {
        const KilnResult rc = g_world->game_program_wrap(g_owner, KILN_WORLD_SERVER, idx, KILN_WRAP_BEFORE, 0,
                                                         &stage_srv_collider_before, nullptr, &w.before);
        if (rc == KILN_ERR_UNAVAILABLE) {
            w.off = true;
            g_colliders_faulted.store(true, std::memory_order_release);
            return false;
        }
        if (rc != KILN_OK) {
            w.before = 0;
            if (++w.tries >= 5) g_colliders_faulted.store(true, std::memory_order_release);
            return false;
        }
    }
    if (!w.after) {
        const KilnResult rc = g_world->game_program_wrap(g_owner, KILN_WORLD_SERVER, idx, KILN_WRAP_AFTER, 0,
                                                         &stage_srv_collider_after, nullptr, &w.after);
        if (rc == KILN_ERR_UNAVAILABLE) {
            (void)g_world->game_program_unwrap(w.before);
            w.before = 0;
            w.off = true;
            g_colliders_faulted.store(true, std::memory_order_release);
            return false;
        }
        if (rc != KILN_OK) {
            (void)g_world->game_program_unwrap(w.before);
            w.before = 0;
            w.after = 0;
            if (++w.tries >= 5) g_colliders_faulted.store(true, std::memory_order_release);
            return false;
        }
    }
    w.tries = 0;
    return true;
}

void check_server_stage(const ServerWrap& w) {
    if (!g_world) return;
    for (KilnHandle h : {w.before, w.after}) {
        if (!h) continue;
        KilnGameWrapInfo info{};
        info.size = sizeof info;
        if (g_world->game_wrap_info(h, &info) != KILN_OK) continue;
        if (info.state == KILN_WRAP_REFUSED || info.state == KILN_WRAP_REMOVED || info.disabled != KILN_WRAP_OK) {
            g_colliders_faulted.store(true, std::memory_order_release);
            return;
        }
    }
}

// ---- hot hook callbacks (worker threads) ----

void on_shape_builder_before(gf::visuals::bodyShapeBuilder::BeforeEvent& ev) {
    if (!g_collider_layout_ok.load(std::memory_order_acquire) || g_colliders_faulted.load(std::memory_order_relaxed))
        return;
    if (!ev.record || !ev.pose || reinterpret_cast<uintptr_t>(ev.record) < kMinUserAddr ||
        reinterpret_cast<uintptr_t>(ev.pose) < kMinUserAddr)
        return;
    if (!g_is_dedicated_server) {
        const uintptr_t w = reinterpret_cast<uintptr_t>(ev.world);
        const uintptr_t sw = g_server_collider_world.load(std::memory_order_acquire);
        if (t_server_collider_depth > 0) {
            // every worker runs this: write the shared line only when the server world is new
            if (w >= kMinUserAddr && w != sw) g_server_collider_world.store(w, std::memory_order_release);
        } else if (!sw || w != sw) {
            return;
        }
    }
    uint32_t entity = 0;
    if (guarded_read_u32(ev.record, g_collider_layout.entity_id, &entity) < 0) {
        g_colliders_faulted.store(true, std::memory_order_release);
        return;
    }
    if (!g_server_table.may_hold(entity)) return;
    kbody_phys::Factors f;
    uint8_t flags = 0;
    if (!g_server_table.find_collider(entity, &f, &flags)) return;
    if (f.colliders == 1.f && !(flags & kbody_phys::kEntryResetPending)) return;

    bool rebuilt = false;
    const int rc = guarded_plan_collider(ev.record, ev.pose, &g_collider_layout, f, flags, t_collider_pose, &rebuilt);
    if (rc < 0) {
        g_colliders_faulted.store(true, std::memory_order_release);
        return;
    }
    if (rc > 0) ev.pose = t_collider_pose;
}

void on_resolve_actor_before(gf::rules::resolveActorCollider::BeforeEvent& ev) {
    if (!g_move_layout_ok.load(std::memory_order_acquire) || g_step_faulted.load(std::memory_order_relaxed)) return;
    if (!ev.ctx || !ev.arg5 || reinterpret_cast<uintptr_t>(ev.arg5) < kMinUserAddr) return;
    if (g_server_table.move_count() == 0 && g_client_table.move_count() == 0) return;

    const uint32_t entity = current_entity_of(ev.ctx);
    if (!entity) return;

    kbody_phys::Factors f;
    bool hit = false;
    if (g_server_table.may_hold(entity)) hit = g_server_table.find(entity, &f);
    if (!hit && g_client_table.may_hold(entity)) hit = g_client_table.find(entity, &f);
    if (!hit || (f.colliders == 1.f && f.step == 1.f)) return;

    MoveSlot& slot = t_move_ring[t_move_idx++ & (kMoveRingDepth - 1)];
    const int rc = guarded_prepare_move(ev.arg5, &g_move_layout, f, &slot);
    if (rc < 0) {
        g_step_faulted.store(true, std::memory_order_release);
        return;
    }
    if (rc > 0) ev.arg5 = slot.slots;
}

void on_camera_eval_after(gf::visuals::cameraEvaluateProfile::AfterEvent& ev) {
    if (ev.unwinding() || ev.cancelled()) return;
    if (!g_camera_layout_ok.load(std::memory_order_acquire) || g_camera_faulted.load(std::memory_order_relaxed)) return;
    if (!ev.outProfile || reinterpret_cast<uintptr_t>(ev.outProfile) < kMinUserAddr) return;
    const float factor = g_local_camera_factor.load(std::memory_order_acquire);
    if (!kbody_phys::valid(factor) || factor == 1.f) return;
    if (guarded_scale_camera(ev.outProfile, &g_camera_layout, factor) < 0)
        g_camera_faulted.store(true, std::memory_order_release);
}

// ---- reflection & hook synchronization ----

void refresh_local_camera() {
    if (!g_client || !g_client->state) {
        g_local_camera_factor.store(1.f, std::memory_order_release);
        return;
    }
    KilnClientState st{};
    st.size = sizeof st;
    if (g_client->state(&st) != KILN_OK || !(st.flags & KILN_CLIENT_LOCAL_PLAYER) || !st.local_player) {
        g_local_camera_factor.store(1.f, std::memory_order_release);
        return;
    }
    kbody_phys::Factors f;
    const float cam = g_client_table.find(st.local_player, &f) ? f.camera : 1.f;
    g_local_camera_factor.store(cam, std::memory_order_release);
}

void try_resolve_move_layout_locked() {
    if (g_hooks.move_layout_tried || !g_hooks.can_step) return;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return;  // kiln.types may load after on_ready; retry on next Pre or set_shapes
    g_hooks.move_layout_tried = true;
    const uint32_t size = kiln::game_enum::type_size(t, "keen::ecs::MovementColliderConfig");
    uint64_t ow = 0, oh = 0, osv = 0, osp = 0;
    uint32_t sw = 0, sh = 0, ssv = 0, ssp = 0;
    kbody_phys::MoveColliderLayout layout;
    // kiln-game-value: kiln.types keen::ecs::MovementColliderConfig.width / .height (each must reflect as a 4-byte float)
    const bool ok = kiln::game_enum::field(t, "keen::ecs::MovementColliderConfig", "width", &ow, &sw) && sw == 4 &&
                    kiln::game_enum::field(t, "keen::ecs::MovementColliderConfig", "height", &oh, &sh) && sh == 4 &&
                    kiln::game_enum::field(t, "keen::ecs::MovementColliderConfig", "maxStepHeightVoxels", &osv, &ssv) &&
                    ssv == 4 &&
                    kiln::game_enum::field(t, "keen::ecs::MovementColliderConfig", "maxStepHeightProps", &osp, &ssp) &&
                    ssp == 4 &&
                    kbody_phys::move_collider_layout(size, static_cast<uint32_t>(ow), static_cast<uint32_t>(oh),
                                                     static_cast<uint32_t>(osv), static_cast<uint32_t>(osp), &layout);
    if (ok) {
        g_move_layout = layout;
        g_move_layout_ok.store(true, std::memory_order_release);
    } else {
        g_hooks.can_step = false;
        g_hooks.step_reported_fault = true;
        const std::string why =
            "keen::ecs::MovementColliderConfig reflection (width, height, maxStepHeightVoxels, maxStepHeightProps) "
            "is missing or does not match on this build";
        logf(KILN_LOG_WARN, "visuals: body step height disabled: %s", why.c_str());
        report(kStepRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
    }
}

void sync_hooks() {
    std::lock_guard lk(g_hooks.mu);
    if (!g_hooks.ready) return;
    try_resolve_move_layout_locked();

    // 1. Colliders (body/ShapeBuilder)
    if (g_colliders_faulted.load(std::memory_order_acquire)) {
        g_hooks.sub_collider.reset();
        g_hooks.can_colliders = false;
        if (!g_hooks.colliders_reported_fault) {
            g_hooks.colliders_reported_fault = true;
            logf(KILN_LOG_WARN, "visuals: body collider hook faulted and was disabled for this session");
            report(kCollidersRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                   "collider shape hook or hosted server program wrap faulted");
        }
    } else if (g_hooks.can_colliders) {
        const bool want = g_server_table.collider_count() > 0;
        if (want && !g_hooks.sub_collider) {
            g_hooks.sub_collider = gf::visuals::bodyShapeBuilder::before(
                g_owner, &on_shape_builder_before, 0, 0, "visuals.body_colliders",
                [](KilnHandle) { g_colliders_faulted.store(true, std::memory_order_release); });
            if (!g_hooks.sub_collider) {
                g_colliders_faulted.store(true, std::memory_order_release);
                g_hooks.can_colliders = false;
                if (!g_hooks.colliders_reported_fault) {
                    g_hooks.colliders_reported_fault = true;
                    logf(KILN_LOG_WARN, "visuals: could not subscribe to visuals.bodyShapeBuilder (rc=%d)",
                         static_cast<int>(g_hooks.sub_collider.status()));
                    report(kCollidersRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                           "kiln.gate.functions refused visuals.bodyShapeBuilder subscription");
                }
            }
        } else if (!want && g_hooks.sub_collider) {
            g_hooks.sub_collider.reset();
        }
    }

    // 2. Step height & movement collider (rules/ResolveActorCollider)
    if (g_step_faulted.load(std::memory_order_acquire)) {
        g_hooks.sub_step.reset();
        g_hooks.can_step = false;
        if (!g_hooks.step_reported_fault) {
            g_hooks.step_reported_fault = true;
            logf(KILN_LOG_WARN, "visuals: body step/movement collider hook faulted and was disabled for this session");
            report(kStepRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                   "rules.resolveActorCollider hook faulted");
        }
    } else if (g_hooks.can_step && g_move_layout_ok.load(std::memory_order_acquire)) {
        const bool want = g_server_table.move_count() > 0 || g_client_table.move_count() > 0;
        if (want && !g_hooks.sub_step) {
            g_hooks.sub_step = gf::rules::resolveActorCollider::before(
                g_owner, &on_resolve_actor_before, 0, 0, "visuals.body_step",
                [](KilnHandle) { g_step_faulted.store(true, std::memory_order_release); });
            if (!g_hooks.sub_step) {
                g_step_faulted.store(true, std::memory_order_release);
                g_hooks.can_step = false;
                if (!g_hooks.step_reported_fault) {
                    g_hooks.step_reported_fault = true;
                    logf(KILN_LOG_WARN, "visuals: could not subscribe to rules.resolveActorCollider (rc=%d)",
                         static_cast<int>(g_hooks.sub_step.status()));
                    report(kStepRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                           "kiln.gate.functions refused rules.resolveActorCollider subscription");
                }
            }
        } else if (!want && g_hooks.sub_step) {
            g_hooks.sub_step.reset();
        }
    }

    // 3. Camera (body/CameraEvaluateProfile, client only)
    if (g_camera_faulted.load(std::memory_order_acquire)) {
        g_hooks.sub_camera.reset();
        g_hooks.can_camera = false;
        if (!g_hooks.camera_reported_fault) {
            g_hooks.camera_reported_fault = true;
            logf(KILN_LOG_WARN, "visuals: body camera hook faulted and was disabled for this session");
            report(kCameraRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                   "visuals.cameraEvaluateProfile hook faulted");
        }
    } else if (g_hooks.can_camera) {
        // only the local player's row moves the camera: another player's Camera factor arms nothing
        const float local = g_local_camera_factor.load(std::memory_order_acquire);
        const bool want = kbody_phys::valid(local) && local != 1.f;
        if (want && !g_hooks.sub_camera) {
            g_hooks.sub_camera = gf::visuals::cameraEvaluateProfile::after(
                g_owner, &on_camera_eval_after, 0, 0, "visuals.body_camera",
                [](KilnHandle) { g_camera_faulted.store(true, std::memory_order_release); });
            if (!g_hooks.sub_camera) {
                g_camera_faulted.store(true, std::memory_order_release);
                g_hooks.can_camera = false;
                if (!g_hooks.camera_reported_fault) {
                    g_hooks.camera_reported_fault = true;
                    logf(KILN_LOG_WARN, "visuals: could not subscribe to visuals.cameraEvaluateProfile (rc=%d)",
                         static_cast<int>(g_hooks.sub_camera.status()));
                    report(kCameraRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                           "kiln.gate.functions refused visuals.cameraEvaluateProfile subscription");
                }
            }
        } else if (!want && g_hooks.sub_camera) {
            g_hooks.sub_camera.reset();
        }
    }
}

// A host may join a remote world next, with no further server Pre tick to age pending resets.
// The old records go with the server world. Forget its marker and rows on the destroying thread.
// Leave hook changes to sync_hooks on the next tick or publication.
void KILN_CALL on_world_event(const KilnWorldEvent* event, void*) {
    if (!event || event->kind != KILN_WORLD_SERVER || event->event != KILN_WORLD_STOPPING) return;
    g_server_collider_world.store(0, std::memory_order_release);
    g_server_owners.clear_all();
}

// ---- world Pre tick listeners ----

void KILN_CALL on_server_pre(const KilnTickInfo* tick, void*) {
    if (!tick) return;
    ++g_server_pre_ticks;
    if (g_world && g_world->header.size >= offsetof(KilnWorldApi, game_world_session) + sizeof(void*) &&
        g_world->game_world_session) {
        const uint64_t session = g_world->game_world_session(KILN_WORLD_SERVER);
        if (session != g_server_session) {
            g_server_session = session;
            g_server_collider_world.store(0, std::memory_order_release);
            g_server_owners.clear_resets();
        }
    }
    g_server_owners.prune_resets(kResetKeepTicks);

    // On a hosted client, install KILN_WORLD_SERVER's collider/move_colliders marker wraps lazily when needed.
    if (!g_is_dedicated_server && g_server_table.collider_count() > 0 &&
        !g_colliders_faulted.load(std::memory_order_relaxed)) {
        (void)wrap_one_server_stage(g_wrap_collider);
        (void)wrap_one_server_stage(g_wrap_move_colliders);
    }
    if (!g_is_dedicated_server && g_server_pre_ticks % kCheckEvery == 0) {
        check_server_stage(g_wrap_collider);
        check_server_stage(g_wrap_move_colliders);
    }
    sync_hooks();
}

void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    if (!tick) return;
    refresh_local_camera();
    sync_hooks();
}

// ---- KilnBodyPhysicsApi table implementation ----

KilnResult KILN_CALL api_set_shapes(KilnOwner owner, uint32_t scope, const KilnBodyPhysicsShape* rows, uint32_t count,
                                    uint32_t row_size, uint32_t flags) {
    if (!g_started.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (scope != KILN_BODY_PHYSICS_SERVER && scope != KILN_BODY_PHYSICS_CLIENT) return KILN_ERR_INVALID_ARGUMENT;
    const KilnResult rc = (scope == KILN_BODY_PHYSICS_SERVER)
                              ? g_server_owners.apply(owner, rows, count, row_size, flags)
                              : g_client_owners.apply(owner, rows, count, row_size, flags);
    if (rc == KILN_OK) {
        if (scope == KILN_BODY_PHYSICS_CLIENT) refresh_local_camera();
        sync_hooks();
    }
    return rc;
}

KilnResult KILN_CALL api_clear_owner(KilnOwner owner) {
    if (!g_started.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    g_server_owners.clear_owner(owner);
    g_client_owners.clear_owner(owner);
    refresh_local_camera();
    sync_hooks();
    return KILN_OK;
}

const KilnBodyPhysicsApi kPhysicsTable = {
    {sizeof(KilnBodyPhysicsApi), KILN_BODY_PHYSICS_VERSION},
    &api_set_shapes,
    &api_clear_owner,
};

}  // namespace

void physics_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    g_started.store(true, std::memory_order_release);
}

KilnResult physics_register(const KilnApi* api, KilnOwner owner) {
    if (!api || !api->register_service) return KILN_ERR_UNAVAILABLE;
    return api->register_service(owner, KilnStr{KILN_BODY_PHYSICS_SERVICE, sizeof(KILN_BODY_PHYSICS_SERVICE) - 1},
                                 &kPhysicsTable);
}

void physics_ready(const KilnCapsApi* caps, const KilnWorldApi* world) {
    g_caps = caps;
    g_world = world;
    g_is_dedicated_server =
        g_api && g_api->size >= offsetof(KilnApi, side) + sizeof(g_api->side) && g_api->side &&
        g_api->side() == KILN_SIDE_SERVER;
    if (g_api && g_api->service) {
        const auto* cli =
            static_cast<const KilnClientApi*>(g_api->service(ks(KILN_CLIENT_SERVICE), KILN_CLIENT_VERSION));
        if (cli && cli->header.size >= offsetof(KilnClientApi, state) + sizeof(void*)) g_client = cli;
    }

    // 1. visuals.body_colliders (server and hosted client)
    bool can_colliders = false;
    if (held(kCollidersRow)) {
        report(kCollidersRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the gate");
    } else if (!feat("visuals.body_colliders") || !gf::visuals::bodyShapeBuilder::is_resolved()) {
        report(kCollidersRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "sigdb feature visuals.body_colliders (body/ShapeBuilder) is off on this build");
    } else {
        uint32_t off_entity = 0, off_sc = 0, off_th = 0, off_scale = 0, off_flags = 0, mirror_bit = 0;
        const bool consts_ok = cst("body/collider.entity_id", &off_entity) &&
                               cst("body/collider.shape_count", &off_sc) &&
                               cst("body/collider.template_hash", &off_th) && cst("body/collider.scale", &off_scale) &&
                               cst("body/collider.flags", &off_flags) && cst("body/collider.mirror_flag", &mirror_bit) &&
                               kbody_phys::collider_layout(off_entity, off_sc, off_th, off_scale, off_flags, mirror_bit,
                                                           &g_collider_layout);
        const bool hosted_wraps_ok =
            g_is_dedicated_server ||
            (world && world->header.size >= offsetof(KilnWorldApi, game_program_wrap) + sizeof(void*) &&
             world->game_program_find && world->game_program_wrap && world->game_program_unwrap);
        if (!consts_ok) {
            report(kCollidersRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "collider record constants (entity_id, shape_count, template_hash, scale, flags, mirror_flag) are missing");
        } else if (!hosted_wraps_ok) {
            report(kCollidersRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
                   "kiln.world server program wraps are required on hosted clients to separate server colliders");
        } else {
            g_collider_layout_ok.store(true, std::memory_order_release);
            can_colliders = true;
            report(kCollidersRow, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
            logf(KILN_LOG_INFO, "visuals: body colliders ready at 0x%llx (lazy subscribe)",
                 static_cast<unsigned long long>(gf::visuals::bodyShapeBuilder::address()));
        }
    }

    // 2. visuals.body_step (server and client prediction)
    bool can_step = false;
    if (held(kStepRow)) {
        report(kStepRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the gate");
    } else if (!gf::rules::resolveActorCollider::is_resolved() || !gf::world::currentEntityId::is_resolved()) {
        report(kStepRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "need rules/ResolveActorCollider and world/CurrentEntityId");
    } else {
        can_step = true;
        report(kStepRow, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
        logf(KILN_LOG_INFO, "visuals: body step/movement collider ready at 0x%llx (lazy subscribe)",
             static_cast<unsigned long long>(gf::rules::resolveActorCollider::address()));
    }

    // 3. visuals.body_camera (client only)
    bool can_camera = false;
    if (g_is_dedicated_server) {
        report(kCameraRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client camera only");
    } else if (held(kCameraRow)) {
        report(kCameraRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
    } else if (!g_client) {
        report(kCameraRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
               "kiln.client is missing (required to identify the local player)");
    } else if (!feat("visuals.body_camera") || !gf::visuals::cameraEvaluateProfile::is_resolved()) {
        report(kCameraRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "sigdb feature visuals.body_camera (body/CameraEvaluateProfile) is off on this build");
    } else {
        uint32_t py = 0, lxy = 0, lz = 0, dist = 0;
        if (!cst("body/camera.pivot_y", &py) || !cst("body/camera.local_xy", &lxy) ||
            !cst("body/camera.local_z", &lz) || !cst("body/camera.distance", &dist) ||
            !kbody_phys::camera_profile_layout(py, lxy, lz, dist, &g_camera_layout)) {
            report(kCameraRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "camera profile constants (pivot_y, local_xy, local_z, distance) are missing");
        } else {
            g_camera_layout_ok.store(true, std::memory_order_release);
            can_camera = true;
            report(kCameraRow, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
            logf(KILN_LOG_INFO, "visuals: body camera ready at 0x%llx (lazy subscribe)",
                 static_cast<unsigned long long>(gf::visuals::cameraEvaluateProfile::address()));
        }
    }

    if (g_api && g_api->subscribe_world_tick) {
        if (can_colliders || can_step) {
            if (g_api->subscribe_world)
                (void)g_api->subscribe_world(g_owner, &on_world_event, nullptr, &g_world_sub);
            (void)g_api->subscribe_world_tick(g_owner, KILN_WORLD_SERVER, KILN_TICK_PRE, &on_server_pre, nullptr,
                                              &g_server_pre_sub);
        }
        if (!g_is_dedicated_server && (can_camera || can_step)) {
            (void)g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr,
                                              &g_client_pre_sub);
        }
    }

    {
        std::lock_guard lk(g_hooks.mu);
        g_hooks.can_colliders = can_colliders;
        g_hooks.can_step = can_step;
        g_hooks.can_camera = can_camera;
        g_hooks.ready = true;
        try_resolve_move_layout_locked();
    }
    refresh_local_camera();
    sync_hooks();
}

void physics_unload() {
    g_started.store(false, std::memory_order_release);
    g_collider_layout_ok.store(false, std::memory_order_release);
    g_move_layout_ok.store(false, std::memory_order_release);
    g_camera_layout_ok.store(false, std::memory_order_release);
    g_local_camera_factor.store(1.f, std::memory_order_release);
    g_server_collider_world.store(0, std::memory_order_release);
    {
        std::lock_guard lk(g_hooks.mu);
        g_hooks.ready = false;
        g_hooks.sub_collider.reset();
        g_hooks.sub_step.reset();
        g_hooks.sub_camera.reset();
    }
    unwrap_server_collider_stages();
    if (g_api && g_api->unsubscribe) {
        if (g_world_sub) (void)g_api->unsubscribe(g_world_sub);
        if (g_server_pre_sub) (void)g_api->unsubscribe(g_server_pre_sub);
        if (g_client_pre_sub) (void)g_api->unsubscribe(g_client_pre_sub);
    }
    g_world_sub = 0;
    g_server_pre_sub = 0;
    g_client_pre_sub = 0;
    g_server_owners.clear_all();
    g_client_owners.clear_all();
}

void physics_retire(KilnOwner owner) {
    if (!owner) return;
    g_server_owners.clear_owner(owner);
    g_client_owners.clear_owner(owner);
    refresh_local_camera();
    sync_hooks();
}

}  // namespace kbp
