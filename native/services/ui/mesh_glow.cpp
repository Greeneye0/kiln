// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json; DESIGN 8.1 G15)
// kiln.render held-weapon mesh glow (0.2.0-dev.33.10, kiln#325):
//   1. Client Pre tracks active glow targets and lazily installs:
//      - checked mid-hook render.instanceUpload.tap_upload (outline/InstanceUpload, render thread)
//      - After stage on local_visual_equipment_hide (reads DespawnLink.parentEntityId into lock-free LinkTable)
//      - After stage on slot_attachment (reads SlotAttachment.attachmentSlot; records HandR/HandL in HandSlotTable)
//      - After stage on dynamic_render_model (world thread, holds RenderScene: resolves HandR/HandL held weapons via
//        1-2 hop DespawnLink walk, publishes (Renderer*, index) -> PackedGlow lock-free to UploadTable, calls
//        outlineMarkDirty(renderer, inst, 2) on change/clear).
//   2. On upload, tap_upload reads UploadTable lock-free and writes the 23 unused bits into stack RenderInstanceData
//      at the exact member 3 / member 4 byte offsets verified by mesh_glow_shader on the live patched G-buffer SPIR-V.
//      Character overlays (overlay.cpp) share the tap: with the overlay linked into the shaders it also writes the
//      instance's reference into the tint words' top bytes (overlay_core.h write_instance).
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "game_functions/render.g.h"
#include "kiln_game_enum.hpp"
#include "mesh_glow.h"
#include "mesh_glow_core.h"
#include "model_colors.h"
#include "overlay.h"
#include "overlay_core.h"
#include "services/kiln_caps.h"
#include "services/kiln_render.h"
#include "services/kiln_world.h"
#include "ui.h"

namespace kui::mglow {
namespace {

enum Phase : int { kOff = 0, kIdle = 1, kActive = 2, kFailed = 3 };

// kiln-game-value: not a game value: renderer MarkDirty flag bit 2 (re-pack and upload RenderInstanceData), captured from outline/SetGroups
constexpr uint8_t kDirtyUploadFlag = 2;

std::atomic<int> g_phase{kOff};
bool g_sigdb_ok = false;
int64_t g_renderer_off = 0;

std::mutex g_mu;
GlowBook g_book;
std::string g_detail;
// Snapshot of effective targets published atomically for the world-thread stage (read lock-free).
using TargetMap = std::unordered_map<KilnEntity, GlowSpec>;
std::atomic<std::shared_ptr<const TargetMap>> g_targets{std::make_shared<TargetMap>()};
std::atomic<uint32_t> g_target_count{0};
std::atomic<bool> g_want_hooks{false};

// Client ECS layouts resolved by name from kiln.types (main thread, before stages run).
const KilnWorldApi* g_world = nullptr;
bool g_types_ready = false;
std::atomic<uint32_t> g_parent_at{0};
std::atomic<uint32_t> g_slot_at{0};
std::atomic<uint32_t> g_model_handle_at{0};
std::atomic<uint8_t> g_hand_r{0xFF};
std::atomic<uint8_t> g_hand_l{0xFF};

// Program wrap handles & slot indices (main thread writes before wrapping).
KilnHandle g_wrap_vis = 0, g_wrap_slot = 0, g_wrap_dyn = 0;
std::atomic<bool> g_staged{false};
std::atomic<int32_t> g_vis_link_slot{-1};
std::atomic<int32_t> g_att_slot{-1};
std::atomic<int32_t> g_dyn_scene_slot{-1};
std::atomic<int32_t> g_dyn_model_slot{-1};
uint32_t g_wrap_tries = 0;

// Mid-hook subscription on render.instanceUpload.tap_upload (heap-allocated so static dtors never touch kiln-core).
kiln::gate::functions::Subscription& upload_sub() {
    static auto* s = new kiln::gate::functions::Subscription;
    return *s;
}
std::atomic<bool> g_tap_installed{false};
std::mutex g_tap_mu;  // the tap's installation (ensure_upload_tap)
uint32_t g_tap_tries = 0;
std::string g_tap_failed;

// Lock-free cross-thread tables.
LinkTable<kLinkCap> g_links;
HandSlotTable<kHandCap> g_hands;
UploadTable<kUploadCap> g_uploads;

// World-thread-only state inside dynamic_render_model.
AppliedTracker g_applied;
std::vector<DirtyMark> g_dyn_marks;
std::vector<UploadEntry> g_dyn_uploads;
uint64_t g_dyn_last_step = ~uint64_t{0};
uint64_t g_dyn_session = 0;
std::atomic<uint64_t> g_cur_session{0};
std::atomic<uint32_t> g_applied_count{0};
std::atomic<uint64_t> g_upload_hits{0};
std::atomic<uint64_t> g_mark_calls{0};
std::atomic<bool> g_stage_fault{false};
uint64_t g_pre_session = 0;
uint64_t g_pre_count = 0;
bool g_watch_cap_down = false;

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

const KilnGateFunctionsApi* gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service)
        return kiln::gate::functions::bind_from(g_api);
    return nullptr;
}

void set_detail(const std::string& s) {
    std::lock_guard lk(g_mu);
    g_detail = s;
}

void report_cap(bool ok, const std::string& why) {
    if (const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), 1))) {
        if (ok)
            caps->report(g_owner, ks("ui.mesh_glow"), KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, KilnStr{"", 0});
        else
            caps->report(g_owner, ks("ui.mesh_glow"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                         KilnStr{why.data(), why.size()});
    }
}

void publish_targets_locked() {
    auto snap = std::make_shared<TargetMap>(g_book.effective());
    const uint32_t n = static_cast<uint32_t>(snap->size());
    g_targets.store(std::move(snap), std::memory_order_release);
    g_target_count.store(n, std::memory_order_release);
    if (n == 0) g_uploads.clear();
}

void fail(const std::string& why) {
    if (g_phase.exchange(kFailed) == kFailed) return;
    set_detail(why);
    g_uploads.clear();
    g_staged.store(false, std::memory_order_release);
    if (g_world) {
        for (KilnHandle h : {g_wrap_vis, g_wrap_slot, g_wrap_dyn})
            if (h) g_world->game_program_unwrap(h);
    }
    g_wrap_vis = g_wrap_slot = g_wrap_dyn = 0;
    logf(KILN_LOG_WARN, "render: held-weapon mesh glow is off: %s", why.c_str());
    report_cap(false, why);
}

// ---- guarded memory helpers (no C++ objects inside __try) ----
__declspec(noinline) bool seh_read_ptr(uintptr_t addr, uintptr_t* out) {
    __try {
        *out = *reinterpret_cast<const uintptr_t*>(addr);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_inject(uint8_t* data, uint32_t off3, uint32_t off4, PackedGlow glow, uint32_t ref, bool linked) {
    __try {
        kui::ovl::write_instance(data, off3, off4, kui::overlay_patch::kTintOffset, glow, ref, linked);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_instance(uintptr_t renderer, uint32_t handle, void** out) {
    const auto res = kiln::gate::functions::render::outlineInstance::call(g_owner, reinterpret_cast<void*>(renderer),
                                                                          handle, true);
    if (!res.ok()) return false;
    *out = res.value;
    return true;
}

bool call_mark_dirty(uintptr_t renderer, void* inst) {
    const auto res = kiln::gate::functions::render::outlineMarkDirty::call(g_owner, reinterpret_cast<void*>(renderer),
                                                                           inst, kDirtyUploadFlag);
    return res.ok();
}

// ---- Render thread mid-hook: RenderInstanceData packer upload tap ----
void on_instance_upload(const kiln::gate::functions::render::instanceUpload::tap_upload::Event& ev) {
    const bool coloured = !kui::mcolor::instances_empty();
    const bool marked = !g_uploads.empty_fast() || !kui::overlay::instances_empty();
    if (!coloured && !marked) return;
    if (!ev.renderer || !ev.instanceData) return;
    // model colours first: they write fields of the game's own, and need no patched shader
    if (coloured)
        kui::mcolor::on_upload(reinterpret_cast<uintptr_t>(ev.renderer), ev.index, static_cast<uint8_t*>(ev.instanceData));
    if (!marked) return;
    uint32_t off3 = 0, off4 = 0;
    const bool linked = overlay_shader_linked(&off3, &off4);
    if (!linked && !mesh_glow_shader_offsets(&off3, &off4)) return;
    const auto renderer = reinterpret_cast<uintptr_t>(ev.renderer);
    const PackedGlow glow = g_uploads.lookup(renderer, ev.index);
    const uint32_t ref = linked ? kui::overlay::instance_ref(renderer, ev.index) : 0;
    if (!glow.active() && !ref) return;
    if (!seh_inject(static_cast<uint8_t*>(ev.instanceData), off3, off4, glow, ref, linked)) return;
    if (glow.active()) g_upload_hits.fetch_add(1, std::memory_order_relaxed);
    if (ref) kui::overlay::count_upload();
}

// ---- Client ECS stages ----
uint32_t KILN_CALL vis_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto* slice = static_cast<KilnGameSlice*>(user);
    uint32_t sz = 0;
    uint8_t wr = 0;
    const auto* link = static_cast<const uint8_t*>(
        g_world->game_slice_slot(slice, iter, KILN_GAME_LIST_READ, g_vis_link_slot.load(std::memory_order_relaxed), &sz, &wr));
    const uint32_t at = g_parent_at.load(std::memory_order_relaxed);
    if (link && at + 4 <= sz) {
        uint32_t parent = 0;
        std::memcpy(&parent, link + at, 4);
        if (parent) g_links.put(e, parent, slice->step);
    }
    return 0;
}

void KILN_CALL stage_vis(KilnGameSlice* slice, void*) {
    if (g_target_count.load(std::memory_order_relaxed) == 0 || !slice || slice->world_kind != KILN_WORLD_CLIENT ||
        !slice->count)
        return;
    g_world->game_slice_iterate(slice, &vis_one, slice);
}

uint32_t KILN_CALL slot_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto* slice = static_cast<KilnGameSlice*>(user);
    uint32_t sz = 0;
    uint8_t wr = 0;
    const auto* att = static_cast<const uint8_t*>(
        g_world->game_slice_slot(slice, iter, KILN_GAME_LIST_WRITE, g_att_slot.load(std::memory_order_relaxed), &sz, &wr));
    const uint32_t at = g_slot_at.load(std::memory_order_relaxed);
    if (att && at < sz) {
        const uint8_t slot = att[at];
        if (slot == g_hand_r.load(std::memory_order_relaxed) || slot == g_hand_l.load(std::memory_order_relaxed))
            g_hands.mark(e, slice->step);
        else if (g_hands.has_any())
            g_hands.unmark(e);
    }
    return 0;
}

void KILN_CALL stage_slot(KilnGameSlice* slice, void*) {
    if (g_target_count.load(std::memory_order_relaxed) == 0 || !slice || slice->world_kind != KILN_WORLD_CLIENT ||
        !slice->count)
        return;
    g_world->game_slice_iterate(slice, &slot_one, slice);
}

struct DynCtx {
    KilnGameSlice* slice;
    uintptr_t renderer;
    const TargetMap* targets;
    uint64_t now_ms;
    std::vector<DirtyMark>* marks;
    bool upload_dirty;
};

uint32_t KILN_CALL dyn_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto* c = static_cast<DynCtx*>(user);
    if (!c->renderer) {
        uint32_t ssz = 0;
        uint8_t swr = 0;
        const void* scene = g_world->game_slice_slot(c->slice, iter, KILN_GAME_LIST_SYS_WRITE,
                                                     g_dyn_scene_slot.load(std::memory_order_relaxed), &ssz, &swr);
        if (!scene) return 1;
        uintptr_t r = 0;
        if (!seh_read_ptr(reinterpret_cast<uintptr_t>(scene) + static_cast<uintptr_t>(g_renderer_off), &r)) {
            g_stage_fault.store(true, std::memory_order_release);
            return 1;
        }
        if (!r) return 1;  // transient null renderer during world startup/teardown (matches outline.cpp)
        c->renderer = r;
    }

    if (c->targets->empty()) return 1;  // only needed renderer for sweep; no live targets to observe
    if (!g_hands.is_hand(e, c->slice->step, kFreshSteps)) return 0;

    const KilnEntity owner = resolve_glow_owner(g_links, e, c->slice->step, kFreshSteps,
                                                [&](uint32_t id) { return c->targets->find(id) != c->targets->end(); });
    if (!owner) return 0;

    uint32_t msz = 0;
    uint8_t mwr = 0;
    const auto* mc = static_cast<const uint8_t*>(
        g_world->game_slice_slot(c->slice, iter, KILN_GAME_LIST_WRITE, g_dyn_model_slot.load(std::memory_order_relaxed), &msz, &mwr));
    const uint32_t hat = g_model_handle_at.load(std::memory_order_relaxed);
    if (!mc || hat + 4 > msz) return 0;
    uint32_t handle = 0;
    std::memcpy(&handle, mc + hat, 4);

    const auto tit = c->targets->find(owner);
    if (tit == c->targets->end()) return 0;
    const PackedGlow packed = tit->second.pack(c->now_ms);
    if (g_applied.observe_weapon(e, owner, c->renderer, handle, packed, c->slice->step, *c->marks))
        c->upload_dirty = true;
    return 0;
}

void KILN_CALL stage_dyn(KilnGameSlice* slice, void*) {
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count || g_phase.load(std::memory_order_acquire) != kActive)
        return;
    if (!slice->thread_is_world) return;  // dynamic_render_model is pinned to the world thread

    // Query live client world session directly so we NEVER call outlineInstance on a dangling Renderer* from an older
    // world if a slice runs before on_client_pre (same guard as outline.cpp).
    const uint64_t sess = g_world->game_world_session(KILN_WORLD_CLIENT);
    if (sess != g_dyn_session) {
        g_dyn_session = sess;
        g_dyn_last_step = ~uint64_t{0};
        g_applied.clear();
        g_uploads.clear();
        g_applied_count.store(0, std::memory_order_relaxed);
    }
    if (sess != g_cur_session.load(std::memory_order_acquire)) return;

    // Wait until at least one Model_GBuffer shader is patched and its verified member offsets are published; otherwise
    // on_instance_upload skips injection while g_applied would cache the weapon and suppress future MarkDirty calls.
    uint32_t off3 = 0, off4 = 0;
    if (!mesh_glow_shader_offsets(&off3, &off4)) return;

    // Lock-free fast exit before touching std::atomic<std::shared_ptr<...>> when no glows are active or applied.
    if (g_target_count.load(std::memory_order_acquire) == 0 && g_applied.count() == 0) return;

    const auto targets = g_targets.load(std::memory_order_acquire);
    if (targets->empty() && g_applied.count() == 0) return;

    g_dyn_marks.clear();
    DynCtx ctx{slice, 0, targets.get(), GetTickCount64(), &g_dyn_marks, false};
    if (slice->step != g_dyn_last_step) {
        g_dyn_last_step = slice->step;
        bool probe_fault = false;
        if (g_applied.count() > 0 &&
            g_applied.prune_dead([&](uintptr_t renderer, uint32_t handle) -> bool {
                if (probe_fault) return true;
                void* inst = nullptr;
                if (!call_instance(renderer, handle, &inst)) {
                    probe_fault = true;
                    return true;
                }
                return inst != nullptr;
            })) {
            ctx.upload_dirty = true;
        }
        if (probe_fault) {
            g_stage_fault.store(true, std::memory_order_release);
            return;
        }
        if (g_applied.sweep(slice->step, [&](KilnEntity owner) { return targets->find(owner) != targets->end(); }, g_dyn_marks))
            ctx.upload_dirty = true;
    }

    if (!targets->empty()) {
        g_world->game_slice_iterate(slice, &dyn_one, &ctx);
    }

    if (ctx.upload_dirty) {
        g_applied.build_uploads(g_dyn_uploads);
        g_uploads.publish(g_dyn_uploads.data(), static_cast<uint32_t>(g_dyn_uploads.size()));
        g_applied_count.store(g_applied.count(), std::memory_order_relaxed);
    }

    // Mark dirty AFTER publishing the new UploadTable so the render thread immediately sees the updated glow/clear bits!
    for (const DirtyMark& dm : g_dyn_marks) {
        void* inst = nullptr;
        if (!call_instance(dm.renderer, dm.handle, &inst)) {
            g_stage_fault.store(true, std::memory_order_release);
            break;
        }
        if (inst) {
            if (!call_mark_dirty(dm.renderer, inst)) {
                g_stage_fault.store(true, std::memory_order_release);
                break;
            }
            g_mark_calls.fetch_add(1, std::memory_order_relaxed);
        }
    }
}

// ---- Main thread setup & Client Pre ----
int32_t slot_of(int32_t program, int32_t list, const char* name) {
    KilnStr names[32];
    const int32_t n = g_world->game_program_list(KILN_WORLD_CLIENT, program, list, names, 32);
    const size_t len = std::strlen(name);
    for (int32_t i = 0; i < n && i < 32; ++i)
        if (names[i].len == len && std::memcmp(names[i].ptr, name, len) == 0) return i;
    return -1;
}

bool ensure_types() {
    if (g_types_ready) return true;
    if (!g_world) {
        const auto* w = static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), 4));
        if (!w || w->header.size < offsetof(KilnWorldApi, game_slice_slot) + sizeof(void*)) {
            fail("kiln.world is missing or lacks client-world program wraps");
            return false;
        }
        g_world = w;
    }
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return false;

    uint64_t parent_off = 0, slot_off = 0, model_off = 0;
    uint32_t psz = 0, ssz = 0, msz = 0;
    const bool ok_parent = kiln::game_enum::field(t, "keen::ecs::DespawnLink", "parentEntityId", &parent_off, &psz) && psz == sizeof(uint32_t);
    const bool ok_slot =
        (kiln::game_enum::field(t, "keen::ecs::SlotAttachment", "attachmentSlot", &slot_off, &ssz) ||
         kiln::game_enum::field(t, "keen::ecs::SlotAttachmentBase", "attachmentSlot", &slot_off, &ssz)) &&
        ssz == sizeof(uint8_t);
    const bool ok_model = kiln::game_enum::field(t, "keen::ecs::ModelComponent", "modelHandle", &model_off, &msz) && msz == sizeof(uint32_t);
    const int64_t hand_r = kiln::game_enum::value(t, "keen::AttachmentSlot", "HandR");
    const int64_t hand_l = kiln::game_enum::value(t, "keen::AttachmentSlot", "HandL");
    if (!ok_parent || !ok_slot || !ok_model || hand_r < 0 || hand_r > 255 || hand_l < 0 || hand_l > 255) {
        fail("kiln.types lacks DespawnLink.parentEntityId, SlotAttachment.attachmentSlot, ModelComponent.modelHandle, or AttachmentSlot.HandR/HandL");
        return false;
    }
    g_parent_at.store(static_cast<uint32_t>(parent_off), std::memory_order_release);
    g_slot_at.store(static_cast<uint32_t>(slot_off), std::memory_order_release);
    g_model_handle_at.store(static_cast<uint32_t>(model_off), std::memory_order_release);
    g_hand_r.store(static_cast<uint8_t>(hand_r), std::memory_order_release);
    g_hand_l.store(static_cast<uint8_t>(hand_l), std::memory_order_release);
    g_types_ready = true;
    return true;
}

bool ensure_tap() {
    std::string why;
    if (kui::mglow::ensure_upload_tap(&why)) return true;
    if (!why.empty()) fail(why);
    return false;
}

bool wrap_one(const char* name, KilnWrapStageFn fn, KilnHandle* out) {
    if (*out) return true;
    const int32_t idx = g_world->game_program_find(KILN_WORLD_CLIENT, ks(name));
    if (idx < 0) return false;
    const KilnResult rc = g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, idx, KILN_WRAP_AFTER, 0, fn, nullptr, out);
    if (rc == KILN_ERR_UNAVAILABLE) {
        fail("kiln.world cannot wrap client programs here (systems.wraps.client off)");
        return false;
    }
    if (rc != KILN_OK) {
        if (++g_wrap_tries >= 5) fail(std::string("kiln.world refused the wrap on ") + name + " (" + std::to_string(rc) + ")");
        return false;
    }
    g_wrap_tries = 0;
    return true;
}

bool ensure_stages() {
    if (g_staged.load(std::memory_order_acquire)) return true;
    if (!g_wrap_vis) {
        const int32_t p = g_world->game_program_find(KILN_WORLD_CLIENT, ks("local_visual_equipment_hide"));
        if (p < 0) return false;
        const int32_t s = slot_of(p, KILN_GAME_LIST_READ, "DespawnLink");
        if (s < 0) {
            fail("local_visual_equipment_hide no longer reads DespawnLink on this build");
            return false;
        }
        g_vis_link_slot.store(s, std::memory_order_release);
        if (!wrap_one("local_visual_equipment_hide", &stage_vis, &g_wrap_vis)) return false;
    }
    if (!g_wrap_slot) {
        const int32_t p = g_world->game_program_find(KILN_WORLD_CLIENT, ks("slot_attachment"));
        if (p < 0) return false;
        const int32_t s = slot_of(p, KILN_GAME_LIST_WRITE, "SlotAttachment");
        if (s < 0) {
            fail("slot_attachment no longer writes SlotAttachment on this build");
            return false;
        }
        g_att_slot.store(s, std::memory_order_release);
        if (!wrap_one("slot_attachment", &stage_slot, &g_wrap_slot)) return false;
    }
    if (!g_wrap_dyn) {
        const int32_t p = g_world->game_program_find(KILN_WORLD_CLIENT, ks("dynamic_render_model"));
        if (p < 0) return false;
        const int32_t sc = slot_of(p, KILN_GAME_LIST_SYS_WRITE, "RenderScene");
        const int32_t mc = slot_of(p, KILN_GAME_LIST_WRITE, "ModelComponent");
        if (sc < 0 || mc < 0) {
            fail("dynamic_render_model no longer exposes RenderScene or ModelComponent on this build");
            return false;
        }
        g_dyn_scene_slot.store(sc, std::memory_order_release);
        g_dyn_model_slot.store(mc, std::memory_order_release);
        if (!wrap_one("dynamic_render_model", &stage_dyn, &g_wrap_dyn)) return false;
    }
    g_staged.store(true, std::memory_order_release);
    return true;
}

void check_wrap(KilnHandle h, const char* name) {
    if (!h || !g_world) return;
    KilnGameWrapInfo w{};
    w.size = sizeof w;
    if (g_world->game_wrap_info(h, &w) != KILN_OK) return;
    if (w.state == KILN_WRAP_REFUSED || w.state == KILN_WRAP_REMOVED || w.disabled != KILN_WRAP_OK)
        fail(std::string("the stage on ") + name + " stopped: " + (w.detail[0] ? w.detail : "refused or disabled"));
}

void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    if (!tick) return;
    const int phase = g_phase.load(std::memory_order_acquire);
    if (phase == kOff || phase == kFailed) return;
    if (g_stage_fault.load(std::memory_order_acquire)) {
        fail("a client render stage faulted while reading or marking a weapon instance");
        return;
    }
    if (mesh_glow_shader_watch_missed()) {
        if (!g_watch_cap_down) {
            g_watch_cap_down = true;
            g_uploads.clear();
            report_cap(false, "no Model_GBuffer fragment shader was patched on this game build");
        }
        return;
    }
    if (g_watch_cap_down) {
        g_watch_cap_down = false;
        report_cap(true, "");
    }
    if (!g_want_hooks.load(std::memory_order_acquire)) return;
    if (!ensure_types()) return;

    const uint64_t session = g_world->game_world_session(KILN_WORLD_CLIENT);
    g_cur_session.store(session, std::memory_order_release);
    if (session != g_pre_session) {
        g_pre_session = session;
        g_links.clear();
        g_hands.clear();
        g_uploads.clear();
    }
    g_links.purge(tick->step, kKeepSteps);
    g_hands.purge(tick->step, kKeepSteps);

    if (!ensure_tap()) return;
    if (!ensure_stages()) return;
    if (phase == kIdle) {
        g_phase.store(kActive, std::memory_order_release);
        logf(KILN_LOG_INFO, "render: held-weapon mesh glow hooks active");
    }
    if (++g_pre_count % 30 == 0) {
        check_wrap(g_wrap_vis, "local_visual_equipment_hide");
        check_wrap(g_wrap_slot, "slot_attachment");
        check_wrap(g_wrap_dyn, "dynamic_render_model");
    }
}

bool compute_available(std::string* why_out = nullptr) {
    const int ph = g_phase.load(std::memory_order_acquire);
    if (ph == kFailed) {
        if (why_out) {
            std::lock_guard lk(g_mu);
            *why_out = g_detail;
        }
        return false;
    }
    if (!g_sigdb_ok) {
        if (why_out) *why_out = "sigdb feature ui.mesh_glow is not resolved on this game build";
        return false;
    }
    if (!mesh_glow_shader_on()) {
        if (why_out) *why_out = mesh_glow_shader_off_reason();
        return false;
    }
    if (mesh_glow_shader_watch_missed()) {
        if (why_out) *why_out = "no Model_GBuffer fragment shader was patched on this game build";
        return false;
    }
    if (why_out) why_out->clear();
    return true;
}

}  // namespace

bool upload_tap_installed() { return g_tap_installed.load(std::memory_order_acquire); }

bool ensure_upload_tap(std::string* why) {
    why->clear();
    if (g_tap_installed.load(std::memory_order_acquire)) return true;
    std::lock_guard lk(g_tap_mu);
    if (g_tap_installed.load(std::memory_order_acquire)) return true;
    if (!g_tap_failed.empty()) {
        *why = g_tap_failed;
        return false;
    }
    const KilnGateFunctionsApi* gf = gf_api();
    namespace rgf = kiln::gate::functions::render;
    if (!gf || !rgf::instanceUpload::tap_upload::is_resolved(gf) || !rgf::outlineInstance::is_resolved(gf) ||
        !rgf::outlineMarkDirty::is_resolved(gf)) {
        *why = g_tap_failed = "kiln.gate.functions lacks render.instanceUpload / outlineInstance / outlineMarkDirty on this build";
        return false;
    }
    auto sub = rgf::instanceUpload::tap_upload::observe<&on_instance_upload>(
        gf, g_owner, /*priority=*/0, KILN_GF_SUB_CHECKED | KILN_GF_SUB_NO_CALLER, "ui/mesh_glow.InstanceUpload");
    if (!sub) {
        // A thread inside the 5 bytes (the render thread uploading) refuses one checked install try (matches outline.cpp).
        if (++g_tap_tries >= 20)
            *why = g_tap_failed =
                "installing the RenderInstanceData upload tap failed (" + std::to_string(static_cast<int>(sub.status())) + ")";
        return false;
    }
    g_tap_tries = 0;
    upload_sub() = std::move(sub);
    g_tap_installed.store(true, std::memory_order_release);
    return true;
}

bool init() {
    if (g_api->side() != KILN_SIDE_CLIENT) return false;
    const bool feat_ok = g_api->feature(ks("ui.mesh_glow"));
    const bool off_ok = g_api->constant(ks("outline/scene.renderer"), &g_renderer_off) == KILN_OK;
    g_sigdb_ok = feat_ok && off_ok;
    if (!g_sigdb_ok) {
        set_detail("sigdb feature ui.mesh_glow is not resolved on this game build");
        report_cap(false, "sigdb feature ui.mesh_glow is not resolved on this game build");
        return false;
    }
    if (!mesh_glow_shader_on()) {
        const std::string why = mesh_glow_shader_off_reason();
        set_detail(why);
        report_cap(false, why);
        return false;
    }
    KilnHandle h = 0;
    if (g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h) != KILN_OK) {
        fail("could not subscribe to the client world tick");
        return false;
    }
    g_phase.store(kIdle, std::memory_order_release);
    report_cap(true, "");
    return true;
}

KilnResult KILN_CALL set(KilnOwner owner, const KilnRenderGlow* glow) {
    if (!validate_glow(glow)) return KILN_ERR_INVALID_ARGUMENT;
    if (!compute_available()) return KILN_ERR_UNAVAILABLE;
    if (owner_gone(owner)) return KILN_ERR_REVOKED;
    {
        std::lock_guard lk(g_mu);
        if (owner_gone(owner)) return KILN_ERR_REVOKED;
        g_book.set(owner, *glow);
        publish_targets_locked();
    }
    g_want_hooks.store(true, std::memory_order_release);
    return KILN_OK;
}

KilnResult KILN_CALL clear(KilnOwner owner, KilnEntity entity) {
    if (entity == 0) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    if (g_book.clear(owner, entity)) publish_targets_locked();
    return KILN_OK;
}

KilnResult KILN_CALL clear_owner(KilnOwner owner) {
    std::lock_guard lk(g_mu);
    if (g_book.clear_owner(owner)) publish_targets_locked();
    return KILN_OK;
}

KilnResult KILN_CALL status(KilnRenderGlowStatus* out) {
    if (!out || out->size < sizeof(KilnRenderGlowStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    std::string why;
    const bool avail = compute_available(&why);
    out->available = avail ? 1 : 0;
    out->shader_on = mesh_glow_shader_on() ? 1 : 0;
    out->tap_installed = g_tap_installed.load(std::memory_order_acquire) ? 1 : 0;
    out->staged = g_staged.load(std::memory_order_acquire) ? 1 : 0;
    out->shaders_patched = mesh_glow_shaders_patched();
    out->targets = g_target_count.load(std::memory_order_acquire);
    out->applied = g_applied_count.load(std::memory_order_acquire);
    out->uploads = g_upload_hits.load(std::memory_order_relaxed);
    out->marks = g_mark_calls.load(std::memory_order_relaxed);
    if (!why.empty()) std::snprintf(out->detail, sizeof out->detail, "%s", why.c_str());
    return KILN_OK;
}

}  // namespace kui::mglow
