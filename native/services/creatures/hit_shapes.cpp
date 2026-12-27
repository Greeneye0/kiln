// SPDX-License-Identifier: MIT
// gate: binder creatureState (joint-attached creature hit shapes: reads skeleton joint transforms via kiln::gate::functions anim/ExportJoints and drives child collider entities in kiln.world ECS program kiln_hit_shapes)
// Joint-attached creature hit shapes (since mod API 0.2.80):
//  - Reads arbitrary skeleton joint model-space transforms on the server via anim/ExportJoints After hook
//    without consuming any of the 36 AttachmentSlots.
//  - Drives child hit-shape collider entities via ECS program `kiln_hit_shapes` (CurrentTransform, LastTransform,
//    ServerToggleState, Faction) so hit shapes follow animation, creature scale (initial and runtime scale changes
//    via 1-tick ServerToggleState rebuild pulse), teleports, faction/taming changes, and runtime on/off toggles.
//  - Publishes `kiln.internal.hit_shapes` for `kiln.combat` to apply per-shape DamageFactor and report
//    HitShapeName + HitShapeDamageFactor on EntityHurtEvent, EntityKnockbackEvent, and EntityDamagedEvent.
#include "hit_shapes.h"

#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <shared_mutex>
#include <thread>
#include <unordered_map>
#include <vector>

#include "../owner_retire.h"
#include "../world/kiln_world_slots_internal.h"
#include "anim_time.h"
#include "game_functions/creatures.g.h"
#include "hit_shapes_math.h"
#include "internal.h"
#include "services/kiln_hit_shapes_internal.h"
#include "services/kiln_world.h"

namespace kcr {

namespace {

namespace gf = kiln::gate::functions;
namespace hs = kcr::hit_shapes;

struct ExportDesc {
    float* out_mats;          // +0x00: count * 16 floats (column-major 4x4)
    uint64_t out_count;       // +0x08
    const uint16_t* indices;  // +0x10
    uint64_t index_count;     // +0x18
    uint8_t uniform_scale;    // +0x20
    uint8_t pad[7];
};
static_assert(sizeof(ExportDesc) == 40 && offsetof(ExportDesc, uniform_scale) == 0x20);  // kiln-game-value: sigdb @anim/GraphEval.exportSlots validates this 40-byte ExportDesc layout across all pinned builds

struct alignas(16) Mat4x4 {
    float v[16];
};
static_assert(sizeof(Mat4x4) == 64 && alignof(Mat4x4) == 16);  // kiln-game-value: not a game value: host SIMD alignment for 4x4 float scratch buffer

struct SigLayout {
    bool resolved = false;
    int64_t instance_slots = -1;
    int64_t instance_pose = -1;
    int64_t pose_joint_count = -1;
    int64_t sys_generations = -1;
    int64_t sys_instances = -1;
    int64_t instance_stride = -1;
};

SigLayout g_sig;
const KilnWorldApi* g_world = nullptr;
KilnHandle g_prog = 0;
bool g_prog_registered = false;
std::atomic<uintptr_t> g_last_world{0};

std::atomic<int32_t> g_slot_cur_tf{-1};
std::atomic<int32_t> g_slot_last_tf{-1};
std::atomic<int32_t> g_slot_toggle{-1};
std::atomic<int32_t> g_slot_faction{-1};
uint32_t g_hash_cur_tf = 0;
uint32_t g_hash_anim_graph = 0;
uint32_t g_hash_faction = 0;

hs::Registry g_reg;
hs::PoseIndex g_pose_index;
std::atomic<uint64_t> g_exports{0};
std::atomic<uint64_t> g_pose_step{0};
std::atomic<bool> g_hook_installed{false};
std::atomic<bool> g_warned_rest_fallback{false};
std::atomic<bool> g_logged_pose_resolve{false};
std::atomic<bool> g_logged_first_export{false};
std::atomic<bool> g_unloading{false};
std::atomic<uint32_t> g_export_inflight{0};

gf::Subscription g_export_sub;
KilnHandle g_world_sub = 0;

thread_local bool t_in_custom_export = false;
thread_local std::vector<uint16_t> t_joints;
thread_local std::vector<Mat4x4> t_mats;

bool cst(const char* name, int64_t* out) {
    return g_api && g_api->constant && g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}

bool feat(const char* name) {
    return g_api && g_api->feature && g_api->feature(KilnStr{name, std::strlen(name)});
}

void clear_all_state() {
    g_slot_cur_tf.store(-1, std::memory_order_release);
    g_slot_last_tf.store(-1, std::memory_order_release);
    g_slot_toggle.store(-1, std::memory_order_release);
    g_slot_faction.store(-1, std::memory_order_release);
    g_reg.clear();
    g_pose_index.clear();
    g_logged_pose_resolve.store(false, std::memory_order_relaxed);
    g_logged_first_export.store(false, std::memory_order_relaxed);
}

void KILN_CALL on_world_event(const KilnWorldEvent* ev, void*) {
    if (!ev || ev->kind != KILN_WORLD_SERVER) return;
    if (ev->event == KILN_WORLD_STOPPING || ev->event == KILN_WORLD_STARTED) {
        g_last_world.store(0, std::memory_order_release);
        clear_all_state();
    }
}

bool parent_is_dead(KilnEntity parent) {
    if (L.actor_state < 0) return false;
    uint32_t n = 0;
    auto* a = static_cast<uint8_t*>(component(parent, H::Actor, &n));
    if (!a || static_cast<uint32_t>(L.actor_state) + 8u > n) return false;
    uint64_t st = 0;
    return seh_read(a + L.actor_state, &st, sizeof st) && (((st >> L.dead_bit) & 1u) != 0);
}

// SEH-safe resolution of ServerAnimationGraphComponent2.animationGraphHandle -> AnimationGraphInstance + pose_offset.
uintptr_t resolve_pose_ptr(uintptr_t anim_sys, uint32_t handle) {
    if (!g_sig.resolved) return 0;
    const auto read = [](uintptr_t at, void* out, size_t n) { return seh_read(reinterpret_cast<const void*>(at), out, n); };
    const uintptr_t instance = anim_time::instance_of(read, anim_sys, handle, static_cast<uint32_t>(g_sig.sys_generations),
                                                      static_cast<uint32_t>(g_sig.sys_instances),
                                                      static_cast<uint32_t>(g_sig.instance_stride));
    return instance ? instance + static_cast<uintptr_t>(g_sig.instance_pose) : 0;
}

void on_export_joints_after(gf::creatures::exportJoints::AfterEvent& ev) {
    if (t_in_custom_export || g_unloading.load(std::memory_order_acquire) || !g_pose_index.any_tracked()) return;
    if (!g_sig.resolved || !ev.pose || !ev.desc || ev.unwinding()) return;

    struct InflightGuard {
        InflightGuard() { g_export_inflight.fetch_add(1, std::memory_order_acq_rel); }
        ~InflightGuard() { g_export_inflight.fetch_sub(1, std::memory_order_acq_rel); }
    } inflight;
    if (g_unloading.load(std::memory_order_acquire)) return;

    const uintptr_t pose_addr = reinterpret_cast<uintptr_t>(ev.pose);
    KilnEntity parent = 0;
    uintptr_t anim_sys = 0;
    uint32_t handle = 0;
    t_joints.clear();
    // Lock-free Bloom filter inside PoseIndex::lookup skips players, villagers, ordinary mobs and client skeletons.
    if (!g_pose_index.lookup(pose_addr, &parent, &anim_sys, &handle, t_joints)) return;
    if (!parent || !anim_sys || !handle || t_joints.empty()) return;

    // Re-verify the AnimationGraphInstance generation handle under SEH so a recycled slot mid-step
    // cannot export another entity's skeleton onto the old creature.
    if (resolve_pose_ptr(anim_sys, handle) != pose_addr) return;

    // anim/ExportJoints does not bounds-check joint indices; verify against Pose.joint_count under SEH first.
    uint64_t pose_joint_count = 0;
    if (!seh_read(reinterpret_cast<const uint8_t*>(ev.pose) + g_sig.pose_joint_count,
                  &pose_joint_count, sizeof pose_joint_count) ||
        !hs::validate_pose_joint_indices(t_joints.data(), t_joints.size(), pose_joint_count)) {
        return;
    }

    t_mats.resize(t_joints.size());
    ExportDesc custom{};
    custom.out_mats = t_mats[0].v;
    custom.out_count = t_joints.size();
    custom.indices = t_joints.data();
    custom.index_count = t_joints.size();
    custom.uniform_scale = 1;

    struct ExportGuard {
        ~ExportGuard() { t_in_custom_export = false; }
    };
    t_in_custom_export = true;
    ExportGuard guard;
    const auto res = gf::creatures::exportJoints::call_unhooked(g_owner, ev.pose, &custom);
    if (!res.ok()) return;

    if (g_reg.update_pose_mats(parent, t_mats[0].v, t_joints.size(), g_pose_step.load(std::memory_order_relaxed))) {
        const uint64_t n = g_exports.fetch_add(1, std::memory_order_relaxed) + 1;
        if (!g_logged_first_export.load(std::memory_order_relaxed) &&
            !g_logged_first_export.exchange(true, std::memory_order_relaxed)) {
            KC_I("hit_shapes: live anim/ExportJoints active (parent=%u joints=%zu pose_joints=%llu exports=%llu)",
                 parent, t_joints.size(), static_cast<unsigned long long>(pose_joint_count),
                 static_cast<unsigned long long>(n));
        }
    }
}

void ensure_export_hook() {
    if (g_hook_installed.load(std::memory_order_acquire)) return;
    if (!g_sig.resolved || !gf::creatures::exportJoints::is_resolved()) return;
    auto sub = gf::creatures::exportJoints::after<&on_export_joints_after>(g_owner, 0, 0, "creatures.hit_shapes/exportJoints");
    if (sub) {
        g_export_sub = std::move(sub);
        g_hook_installed.store(true, std::memory_order_release);
        KC_I("hit_shapes: anim/ExportJoints hook installed");
    } else {
        KC_W("hit_shapes: failed to install anim/ExportJoints hook (status %d)", sub.status());
    }
}

void refresh_program_slots() {
    if (!g_world || !g_prog) return;
    g_slot_cur_tf.store(g_world->program_slot(g_prog, KILN_SLOT_OTHER_WRITE, kstr("CurrentTransform")), std::memory_order_release);
    g_slot_last_tf.store(g_world->program_slot(g_prog, KILN_SLOT_OTHER_WRITE, kstr("LastTransform")), std::memory_order_release);
    g_slot_toggle.store(g_world->program_slot(g_prog, KILN_SLOT_OTHER_WRITE, kstr("ServerToggleState")), std::memory_order_release);
    g_slot_faction.store(g_world->program_slot(g_prog, KILN_SLOT_OTHER_WRITE, kstr("Faction")), std::memory_order_release);
}

void KILN_CALL hit_shapes_program_each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void*) {
    if (!g_world || !ctx || !iter) return;
    if (!g_pose_index.any_tracked()) return;
    const int32_t slot_cur_tf = g_slot_cur_tf.load(std::memory_order_acquire);
    const int32_t slot_last_tf = g_slot_last_tf.load(std::memory_order_acquire);
    const int32_t slot_toggle = g_slot_toggle.load(std::memory_order_acquire);
    const int32_t slot_faction = g_slot_faction.load(std::memory_order_acquire);
    if (slot_cur_tf < 0 || slot_last_tf < 0 || slot_toggle < 0) return;
    const uintptr_t w = world();
    if (!w || !g_hash_cur_tf) return;

    g_reg.for_each_mut([&](hs::TrackedCreature& c) -> bool {
        void* parent_tf_ptr = nullptr;
        uint32_t parent_tf_sz = 0;
        uint8_t parent_tf_buf[56]{};
        hs::WorldTransformRaw parent_tf{};
        if (!seh_component(w, g_hash_cur_tf, c.parent, &parent_tf_ptr, &parent_tf_sz) || !parent_tf_ptr ||
            parent_tf_sz < 52 || !seh_read(parent_tf_ptr, parent_tf_buf, 52) ||
            !hs::read_world_transform_bytes(parent_tf_buf, 52, &parent_tf)) {
            return true;  // parent may be gone; Pre cleanup handles authoritative despawn removal
        }

        const bool teleported = c.has_last_parent_pos && hs::parent_teleported(c.last_parent_pos, parent_tf.pos);
        std::memcpy(c.last_parent_pos, parent_tf.pos, sizeof c.last_parent_pos);
        c.has_last_parent_pos = true;

        uint8_t parent_faction = 0;
        bool has_parent_faction = false;
        if (g_hash_faction && slot_faction >= 0) {
            void* fac_ptr = nullptr;
            uint32_t fac_sz = 0;
            if (seh_component(w, g_hash_faction, c.parent, &fac_ptr, &fac_sz) && fac_ptr && fac_sz >= 1 &&
                seh_read(fac_ptr, &parent_faction, 1)) {
                has_parent_faction = true;
            }
        }

        const float live_scale = parent_tf.scale[0];
        for (auto& part : c.parts) {
            const hs::JointPose& jp = (c.has_live_pose && part.unique_slot < c.live_poses.size())
                                          ? c.live_poses[part.unique_slot]
                                          : part.rest;

            hs::WorldTransformRaw child_tf{};
            hs::compose_child_transform(parent_tf, jp.pos, jp.rot, &child_tf);

            const bool first_sync = (part.built_scale == 0.0f);
            float next_built = part.built_scale;
            const bool want_active = hs::next_toggle_state(part.enabled, part.active, live_scale, &next_built);
            const bool activating = (!part.active && want_active);
            // A part that is off has no collider that could sweep, so a teleport is nothing special for it.
            const bool settles = first_sync || activating || (part.enabled && (part.snap_last || teleported));

            void* now_ptr = nullptr;
            uint32_t now_sz = 0;
            uint8_t now[hs::kTransformBytes]{};
            const bool known = !settles && seh_component(w, g_hash_cur_tf, part.entity, &now_ptr, &now_sz) && now_ptr &&
                               now_sz >= sizeof now && seh_read(now_ptr, now, sizeof now);
            if (hs::must_write_transform(known ? now : nullptr, child_tf, !part.enabled, settles)) {
                uint32_t cur_sz = 0;
                if (auto* cur_dst = static_cast<uint8_t*>(g_world->write_other(ctx, iter[slot_cur_tf], part.entity, &cur_sz))) {
                    hs::write_world_transform_bytes(cur_dst, cur_sz, child_tf);
                } else {
                    part.active = false;
                    continue;  // child entity gone or not yet spawned
                }
            }

            // Snap LastTransform on the SAME step as spawn, re-enable/activation, or parent teleport so Jolt
            // sweeps never streak across stale positions.
            if (settles) {
                uint32_t last_sz = 0;
                if (auto* last_dst = static_cast<uint8_t*>(g_world->write_other(ctx, iter[slot_last_tf], part.entity, &last_sz))) {
                    hs::write_world_transform_bytes(last_dst, last_sz, child_tf);
                }
                part.snap_last = false;
            }

            if (first_sync || want_active != part.active) {
                uint32_t tog_sz = 0;
                if (auto* tog = static_cast<uint8_t*>(g_world->write_other(ctx, iter[slot_toggle], part.entity, &tog_sz));
                    tog && tog_sz >= 1) {
                    tog[0] = want_active ? 1u : 0u;
                    part.active = want_active;
                    part.built_scale = next_built;
                }
            } else {
                part.built_scale = next_built;
            }

            if (has_parent_faction && (!part.has_synced_faction || part.synced_faction != parent_faction)) {
                uint32_t fsz = 0;
                if (auto* fdst = static_cast<uint8_t*>(g_world->write_other(ctx, iter[slot_faction], part.entity, &fsz));
                    fdst && fsz >= 1) {
                    fdst[0] = parent_faction;
                    part.synced_faction = parent_faction;
                    part.has_synced_faction = true;
                }
            }
        }
        return true;
    });
}

uint8_t KILN_CALL internal_lookup_part(KilnEntity part_entity, KilnHitShapeHitInfo* out) {
    if (!g_pose_index.any_tracked()) {
        if (out && out->size >= sizeof(KilnHitShapeHitInfo)) out->found = 0;
        return 0;
    }
    return g_reg.lookup_part(part_entity, out) ? 1u : 0u;
}

uint8_t KILN_CALL internal_any_active(void) {
    return g_pose_index.any_tracked() ? 1u : 0u;
}

uint8_t KILN_CALL internal_can_run(void) {
    if (!g_prog_registered || !g_world || !g_prog) return 0;
    KilnWorldProgramInfo info{};
    info.size = sizeof info;
    const KilnResult rc = g_world->program_info(g_prog, &info);
    return hs::program_can_run(true, rc, info.state) ? 1u : 0u;
}

const KilnHitShapesInternalApi kInternalTable = {
    {sizeof(KilnHitShapesInternalApi), KILN_HIT_SHAPES_INTERNAL_VERSION},
    &internal_lookup_part,
    &internal_any_active,
    &internal_can_run,
};

bool runtime_available() {
    if (!g_prog_registered || !g_world || !g_prog) return false;
    KilnWorldProgramInfo info{};
    info.size = sizeof info;
    if (g_world->program_info(g_prog, &info) != KILN_OK || info.state != KILN_PROGRAM_ACTIVE) return false;
    if (!g_sig.resolved || !gf::creatures::exportJoints::is_resolved()) return false;
    // Query kiln.world directly (any-thread safe) so world-slot layouts resolved after tick 1 are seen immediately.
    return g_world->program_slot(g_prog, KILN_SLOT_OTHER_WRITE, kstr("CurrentTransform")) >= 0 &&
           g_world->program_slot(g_prog, KILN_SLOT_OTHER_WRITE, kstr("LastTransform")) >= 0 &&
           g_world->program_slot(g_prog, KILN_SLOT_OTHER_WRITE, kstr("ServerToggleState")) >= 0;
}

void sync_world_state(uintptr_t w) {
    if (w == g_last_world.load(std::memory_order_acquire)) return;
    g_last_world.store(w, std::memory_order_release);
    clear_all_state();
    if (w) refresh_program_slots();
}

}  // namespace

void hit_shapes_resolve() {
    g_unloading.store(false, std::memory_order_release);
    g_sig = {};
    if (feat("creatures.hit_shapes") && gf::creatures::exportJoints::is_resolved() &&
        cst("anim/instance.slots", &g_sig.instance_slots) &&
        cst("anim/instance.pose", &g_sig.instance_pose) &&
        cst("anim/pose.joint_count", &g_sig.pose_joint_count) &&
        cst("anim/sys.generations", &g_sig.sys_generations) &&
        cst("anim/sys.instances", &g_sig.sys_instances) &&
        cst("anim/instance.stride", &g_sig.instance_stride) &&
        g_sig.instance_stride > 0 && g_sig.instance_pose >= 0 &&
        g_sig.instance_slots >= 0 && g_sig.pose_joint_count >= 0) {
        g_sig.resolved = true;
    } else {
        KC_W("hit_shapes: anim/ExportJoints or pose layout not resolved on this build; joint-attached hit shapes are off");
    }
}

void hit_shapes_publish_internal(const KilnApi* api, KilnOwner owner) {
    if (!api || !api->register_service) return;
    (void)api->register_service(owner, kstr(KILN_HIT_SHAPES_INTERNAL_SERVICE), &kInternalTable);
}

void hit_shapes_init(const void* world_api) {
    g_world = static_cast<const KilnWorldApi*>(world_api);
    if (!g_world || g_world->header.size < offsetof(KilnWorldApi, capabilities) + sizeof(g_world->capabilities) ||
        !g_world->capabilities || !(g_world->capabilities() & KILN_WORLD_CAP_WRITE_OTHER) ||
        !g_world->register_program || !g_world->program_slot || !g_world->program_info ||
        !g_world->write_other || !g_world->component || !g_world->component_hash) {
        g_world = nullptr;
        return;
    }
    g_hash_cur_tf = g_world->component_hash(kstr("CurrentTransform"));
    g_hash_anim_graph = g_world->component_hash(kstr("ServerAnimationGraphComponent2"));
    g_hash_faction = g_world->component_hash(kstr("Faction"));

    static const KilnStr kWrites[] = {
        {"CurrentTransform", 16},
        {"LastTransform", 13},
        {"ServerToggleState", 17},
        {"Faction", 7},
    };
    KilnProgramDesc d{};
    d.size = sizeof d;
    const bool world_slots = (g_world->capabilities() & KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X) != 0;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY | (world_slots ? KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X : 0u);
    d.name = kstr("kiln_hit_shapes");
    d.each = &hit_shapes_program_each;
    d.other_write = KilnNames{kWrites, 4, 0};

    if (g_world->register_program(g_owner, &d, &g_prog) != KILN_OK || !g_prog) {
        KC_W("hit_shapes: kiln.world refused program kiln_hit_shapes");
        g_prog = 0;
        return;
    }
    g_prog_registered = true;
    if (g_api && g_api->size >= offsetof(KilnApi, subscribe_world) + sizeof(g_api->subscribe_world) &&
        g_api->subscribe_world && !g_world_sub) {
        (void)g_api->subscribe_world(g_owner, &on_world_event, nullptr, &g_world_sub);
    }
    refresh_program_slots();
    KC_I("hit_shapes: program kiln_hit_shapes registered (sigdb %s)", g_sig.resolved ? "on" : "off");
}

void hit_shapes_pre() {
    g_pose_step.store(g_step, std::memory_order_relaxed);
    const uintptr_t w = world();
    sync_world_state(w);
    if (!w || !g_pose_index.any_tracked()) return;
    if (g_slot_cur_tf.load(std::memory_order_acquire) < 0 ||
        g_slot_last_tf.load(std::memory_order_acquire) < 0 ||
        g_slot_toggle.load(std::memory_order_acquire) < 0 ||
        g_slot_faction.load(std::memory_order_acquire) < 0) {
        refresh_program_slots();
    }

    const uint64_t world_epoch = g_pose_index.epoch();

    // Prune despawned, template-recycled, or dead parent creatures AND any gone/recycled child parts.
    g_reg.prune(
        [&](const hs::TrackedCreature& c) -> bool {
            uintptr_t ti = 0;
            if (!seh_record_template(w, c.parent, &ti) || !ti || (c.template_info && ti != c.template_info)) return false;
            if (parent_is_dead(c.parent)) return false;
            return true;
        },
        [&](const hs::TrackedPart& p) -> bool {
            uintptr_t ti = 0;
            if (!seh_record_template(w, p.entity, &ti) || !ti) return false;
            if (p.template_info && ti != p.template_info) return false;
            return true;
        });
    const uint32_t alive = static_cast<uint32_t>(g_reg.creature_count());

    // Rebuild AnimationGraphInstance pose_ptr -> parent lookup for tracked creatures only.
    std::unordered_map<uintptr_t, hs::PoseTarget> next_map;
    if (alive > 0 && g_sig.resolved && g_hash_anim_graph) {
        const uintptr_t anim_sys = g_api->singleton(w, kstr("AnimationGraphSystem"));
        const auto reqs = g_reg.snapshot_requests();
        uint32_t sample_parent = 0, sample_handle = 0;
        uintptr_t sample_pose = 0;
        if (anim_sys) {
            next_map.reserve(reqs.size());
            for (const auto& r : reqs) {
                uint32_t comp_sz = 0;
                const void* comp = component(r.parent, g_hash_anim_graph, &comp_sz);
                uint32_t handle = 0;
                if (!comp || comp_sz < 4 || !seh_read(comp, &handle, 4) || !handle) continue;
                const uintptr_t pose = resolve_pose_ptr(anim_sys, handle);
                if (!sample_parent) sample_parent = r.parent, sample_handle = handle, sample_pose = pose;
                if (pose) next_map.emplace(pose, hs::PoseTarget{r.parent, anim_sys, handle, r.joints});
            }
        }
        if (!next_map.empty() && !g_logged_pose_resolve.exchange(true, std::memory_order_relaxed)) {
            KC_I("hit_shapes: resolved pose map (anim_sys=0x%llx tracked=%zu mapped=%zu sample parent=%u handle=0x%08x pose=0x%llx)",
                 static_cast<unsigned long long>(anim_sys), reqs.size(), next_map.size(),
                 sample_parent, sample_handle, static_cast<unsigned long long>(sample_pose));
        }
    }
    g_pose_index.rebuild(world_epoch, std::move(next_map), alive);
}

void hit_shapes_release_owner(KilnOwner owner) {
    if (!owner) return;
    const auto removed = g_reg.unbind_owner(owner);
    if (removed.empty()) return;
    g_pose_index.erase_parents(removed, static_cast<uint32_t>(g_reg.creature_count()));
}

void hit_shapes_unload() {
    g_unloading.store(true, std::memory_order_release);
    g_last_world.store(0, std::memory_order_release);
    clear_all_state();
    if (g_world_sub && g_api && g_api->unsubscribe) {
        (void)g_api->unsubscribe(g_world_sub);
        g_world_sub = 0;
    }
    g_export_sub.reset();
    g_hook_installed.store(false, std::memory_order_release);
    // GameFunctionsCore::unsubscribe uses non-blocking EBR; wait briefly for any in-flight hook callback to finish.
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(50);
    while (g_export_inflight.load(std::memory_order_acquire) != 0 &&
           std::chrono::steady_clock::now() < deadline) {
        std::this_thread::yield();
    }
}

KilnResult KILN_CALL hit_shapes_bind_api(KilnOwner owner, KilnEntity parent, const KilnHitShapePartDesc* parts, uint32_t count) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    const uintptr_t w = world();
    if (!w) return KILN_ERR_UNAVAILABLE;
    sync_world_state(w);
    if (!parent || !parts || count == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (!runtime_available()) return KILN_ERR_UNAVAILABLE;
    uintptr_t ti = 0;
    if (!seh_record_template(w, parent, &ti) || !ti || parent_is_dead(parent)) return KILN_ERR_NOT_FOUND;

    std::vector<uintptr_t> part_templates(count, 0);
    for (uint32_t i = 0; i < count; ++i) {
        if (parts[i].size < sizeof(KilnHitShapePartDesc) || !parts[i].part_entity || parts[i].part_entity == parent)
            return KILN_ERR_INVALID_ARGUMENT;
        uintptr_t pti = 0;
        if (!seh_record_template(w, parts[i].part_entity, &pti) || !pti) return KILN_ERR_NOT_FOUND;
        part_templates[i] = pti;
    }

    refresh_program_slots();
    if (g_slot_cur_tf.load(std::memory_order_acquire) < 0 ||
        g_slot_last_tf.load(std::memory_order_acquire) < 0 ||
        g_slot_toggle.load(std::memory_order_acquire) < 0) {
        return KILN_ERR_UNAVAILABLE;
    }
    ensure_export_hook();
    if (!g_hook_installed.load(std::memory_order_acquire)) {
        // Parent root Combat colliders were stripped at boot: keep binding with rest-pose transforms rather than
        // failing Bind and leaving the creature unhittable.
        if (!g_warned_rest_fallback.exchange(true, std::memory_order_relaxed)) {
            KC_W("hit_shapes: anim/ExportJoints hook could not install; driving child shapes from rest poses so creatures stay hittable");
        }
    }
    if (!g_reg.bind(owner, parent, ti, parts, count, part_templates.data())) return KILN_ERR_INVALID_ARGUMENT;
    g_pose_index.erase_parent(parent, static_cast<uint32_t>(g_reg.creature_count()));  // rebuilt on next Pre
    return KILN_OK;
}

KilnResult KILN_CALL hit_shapes_unbind_api(KilnEntity parent) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    if (!parent) return KILN_ERR_INVALID_ARGUMENT;
    const bool removed = g_reg.unbind(parent);
    if (removed) g_pose_index.erase_parent(parent, static_cast<uint32_t>(g_reg.creature_count()));
    return removed ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL hit_shapes_set_enabled_api(KilnEntity parent, KilnStr name, uint8_t enabled, uint32_t* out_matched) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    if (!parent || !name.ptr || !name.len) return KILN_ERR_INVALID_ARGUMENT;
    return g_reg.set_enabled(parent, sv(name), enabled != 0, out_matched) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL hit_shapes_get_api(KilnEntity parent, KilnHitShapePartState* out, uint32_t capacity, uint32_t* out_count) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    if (!parent || !out_count || (capacity > 0 && !out)) return KILN_ERR_INVALID_ARGUMENT;
    return g_reg.get(parent, out, capacity, out_count) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL hit_shapes_status_api(KilnHitShapesStatus* out) {
    if (!out || out->size < sizeof(KilnHitShapesStatus)) return KILN_ERR_INVALID_ARGUMENT;
    KilnHitShapesStatus s{};
    s.size = sizeof s;
    s.available = runtime_available() ? 1 : 0;
    s.hook_installed = g_hook_installed.load(std::memory_order_acquire) ? 1 : 0;
    g_reg.stats(&s.creatures, &s.parts);
    s.exports = g_exports.load(std::memory_order_relaxed);
    const uint32_t keep = out->size;
    std::memcpy(out, &s, std::min<size_t>(keep, sizeof s));
    out->size = keep;
    return KILN_OK;
}

}  // namespace kcr
