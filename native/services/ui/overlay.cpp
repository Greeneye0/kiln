// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json; DESIGN 8.1 G15)
// kiln.render whole-character overlays (kiln_render.h overlay_*):
//   1. overlay_set keeps each owner's layers (overlay_core.h Book) and gives a character's merged list to the GPU store
//      (overlay_store.h), which answers with a reference (table slot, row) once a bound table image holds it.
//   2. Stages on the client world find the instances drawn for a character (overlay_core.h Tracker):
//        after render_equipment_models_ag2: RenderEquipment.modelHandles (players and humanoid NPCs);
//        after dynamic_render_model: the entity's own ModelComponent.modelHandle (creatures), and what is attached to
//        a character one or two DespawnLink hops up (local_visual_equipment_hide, slot_attachment): weapons, shields,
//        hats. A character neither stage draws is read by its ModelComponent in the client world's Pre.
//   3. The upload tap (mesh_glow.cpp, shared with the glow) writes the reference into the instance record. A changed
//      reference marks the instance for upload; a fade changes only the table.
// Everything is installed with the first layers. A fault turns overlays off for the session (one log line).
// The shaders carry overlays only when a mod uses them: Kiln.Host says so for managed mods before the game makes them
// (kiln.internal.ui.overlay); a native mod's first call counts the same way, if it comes that early.
#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <initializer_list>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "game_functions/render.g.h"
#include "kiln_game_enum.hpp"
#include "mesh_glow.h"
#include "overlay.h"
#include "overlay_core.h"
#include "overlay_store.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"
#include "ui.h"

namespace kui::overlay {
namespace {

enum Phase : int { kOff = 0, kIdle = 1, kActive = 2, kFailed = 3 };

// kiln-game-value: not a game value: renderer MarkDirty flag bit 2 (re-pack and upload RenderInstanceData), as mesh_glow.cpp
constexpr uint8_t kDirtyUploadFlag = 2;
// kiln-game-value: not a game value: the reload epoch Kiln gives its own entity reads (as outline.cpp)
constexpr uint64_t kEpoch = 1;

using Targets = std::unordered_set<KilnEntity>;

std::atomic<int> g_phase{kOff};
int64_t g_renderer_off = 0;

std::mutex g_mu;  // g_book, g_detail, g_seen, g_static
ovl::Book g_book;
std::string g_detail;
Targets g_seen;  // characters a stage drew last step (published by the world thread)
std::vector<std::pair<KilnEntity, uint32_t>> g_static;  // the others' own model handles (read by the Pre)
std::atomic<std::shared_ptr<const Targets>> g_targets{std::make_shared<Targets>()};
std::atomic<uint32_t> g_target_count{0};
std::atomic<bool> g_want_hooks{false};

// Client ECS layouts, by name from kiln.types (the Pre, before the stages run).
std::atomic<const KilnWorldApi*> g_world{nullptr};
bool g_types_ready = false;
std::atomic<uint32_t> g_equip_at{0}, g_equip_count{0};
std::atomic<uint32_t> g_parent_at{0};
std::atomic<uint32_t> g_model_at{0};
uint32_t g_model_hash = 0;

KilnHandle g_wrap_equip = 0, g_wrap_vis = 0, g_wrap_slot = 0, g_wrap_dyn = 0;
std::atomic<bool> g_staged{false};
std::atomic<int32_t> g_equip_slot{-1}, g_equip_scene{-1};
std::atomic<int32_t> g_vis_link_slot{-1};
std::atomic<int32_t> g_dyn_scene{-1}, g_dyn_model{-1};
uint32_t g_wrap_tries = 0;

// Lock-free cross-thread tables: what is attached to what, and what the tap reads.
// kiln-game-value: not a game value: Kiln's own table sizes (every attached item of the loaded world, not only hands)
constexpr uint32_t kAttachedCap = 4096;
mglow::LinkTable<kAttachedCap> g_links;
mglow::HandSlotTable<kAttachedCap> g_attached;  // entities with a SlotAttachment, whatever the slot
ovl::RefTable g_refs;
std::atomic<uintptr_t> g_renderer{0};  // the renderer the references are for

// World thread only.
ovl::Tracker g_tracker(g_refs);
std::vector<mglow::DirtyMark> g_marks;
std::unordered_map<KilnEntity, uint32_t> g_step_refs;  // this step's reference of each character asked for
uint64_t g_step = ~uint64_t{0};
uint64_t g_world_session = 0;
bool g_drawing = false;  // the shaders draw overlays this step (overlay_shader_offsets)

std::atomic<uint32_t> g_applied_count{0};
std::atomic<uint64_t> g_upload_count{0};
std::atomic<bool> g_stage_fault{false};
std::atomic<uint64_t> g_pre_session{0};  // the client world the last Pre was for
uint64_t g_pre_count = 0;
std::mutex g_row_mu;  // the row as reported, and the refusals logged; taken after g_mu, never around it
std::string g_row_why;
int g_row = -1;  // the capability row as last reported: 1 available, 0 not
std::set<std::pair<KilnOwner, std::string>> g_refused;  // one log line per owner and reason

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

const KilnWorldApi* world() {
    if (const auto* w = g_world.load(std::memory_order_acquire)) return w;
    const auto* w = static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), 4));
    // ecs_snapshot and game_world_session are past everything else used here
    if (!w || w->header.size < offsetof(KilnWorldApi, ecs_snapshot) + sizeof(void*) ||
        w->header.size < offsetof(KilnWorldApi, game_world_session) + sizeof(void*))
        return nullptr;
    g_world.store(w, std::memory_order_release);
    return w;
}

uint64_t client_session() {
    const KilnWorldApi* w = world();
    return w ? w->game_world_session(KILN_WORLD_CLIENT) : 0;
}

void report_row_locked(bool ok, const std::string& why, uint32_t reason = KILN_CAP_REASON_FAULTED) {
    if (g_row == static_cast<int>(ok) && g_row_why == why) return;
    g_row = static_cast<int>(ok);
    g_row_why = why;
    if (const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), 1)))
        caps->report(g_owner, ks("ui.model_overlay"), ok ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                     ok ? static_cast<uint32_t>(KILN_CAP_REASON_NONE) : reason, KilnStr{why.data(), why.size()});
}

void report_row(bool ok, const std::string& why, uint32_t reason = KILN_CAP_REASON_FAULTED) {
    std::lock_guard lk(g_row_mu);
    report_row_locked(ok, why, reason);
}

bool compute_available(std::string* why, uint32_t* reason = nullptr) {
    const auto no = [&](const std::string& text, uint32_t r) {
        if (why) *why = text;
        if (reason) *reason = r;
        return false;
    };
    const int phase = g_phase.load(std::memory_order_acquire);
    if (phase == kOff) return no("character overlays are the game client's, and are not set up here", KILN_CAP_REASON_WRONG_SIDE);
    if (phase == kFailed) {
        std::lock_guard lk(g_mu);
        return no(g_detail, KILN_CAP_REASON_FAULTED);
    }
    const ovstore::Status store = overlay_store::core().status();
    if (!store.available) return no(store.why, KILN_CAP_REASON_FAULTED);
    std::string shader;
    bool choice = false;
    if (!overlay_shader_on(&shader, &choice)) return no(shader, choice ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_FAULTED);
    if (why) why->clear();
    if (reason) *reason = KILN_CAP_REASON_NONE;
    return true;
}

// A mod asked for something overlays can't do here: the capability row says why, and the log does once per owner.
KilnResult refuse(KilnOwner owner, const std::string& why, uint32_t reason) {
    std::lock_guard lk(g_row_mu);
    report_row_locked(false, why, reason);
    if (g_refused.emplace(owner, why).second)
        logf(KILN_LOG_WARN, "render: character overlays refused (owner %llu): %s", static_cast<unsigned long long>(owner),
             why.c_str());
    return KILN_ERR_UNAVAILABLE;
}

// Whether a mod may set something now. A call is itself a use of overlays: it counts while the shaders are not made.
bool usable(std::string* why, uint32_t* reason) {
    const int phase = g_phase.load(std::memory_order_acquire);
    if (phase == kIdle || phase == kActive) overlay_shader_demand();
    return compute_available(why, reason);
}

void publish_targets_locked() {
    auto snap = std::make_shared<Targets>();
    for (const KilnEntity e : g_book.entities()) snap->insert(e);
    const uint32_t n = static_cast<uint32_t>(snap->size());
    g_targets.store(std::move(snap), std::memory_order_release);
    g_target_count.store(n, std::memory_order_release);
}

// The store draws what the book now holds for these characters.
void apply_locked(const std::vector<KilnEntity>& changed) {
    for (const KilnEntity e : changed) overlay_store::core().set(e, g_book.merged(e));
}

void fail(const std::string& why) {
    if (g_phase.exchange(kFailed) == kFailed) return;
    {
        std::lock_guard lk(g_mu);
        g_detail = why;
    }
    g_renderer.store(0, std::memory_order_release);  // the tap writes no reference from here on
    {
        std::lock_guard lk(g_mu);
        for (const KilnEntity e : g_book.entities()) overlay_store::core().set(e, {});  // nothing left to draw
    }
    g_staged.store(false, std::memory_order_release);
    if (const KilnWorldApi* w = g_world.load(std::memory_order_acquire)) {
        for (KilnHandle h : {g_wrap_equip, g_wrap_vis, g_wrap_slot, g_wrap_dyn})
            if (h) w->game_program_unwrap(h);
    }
    g_wrap_equip = g_wrap_vis = g_wrap_slot = g_wrap_dyn = 0;
    logf(KILN_LOG_WARN, "render: character overlays are off: %s", why.c_str());
    report_row(false, why);
}

// ---- guarded game memory (no C++ objects with destructors inside __try) ----
__declspec(noinline) bool seh_copy(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_instance(uintptr_t renderer, uint32_t handle, void** out) {
    const auto res = kiln::gate::functions::render::outlineInstance::call(g_owner, reinterpret_cast<void*>(renderer), handle, true);
    if (!res.ok()) return false;
    *out = res.value;
    return true;
}

// ---- the world thread's step ----
uint32_t ref_of(KilnEntity character) {
    if (!g_drawing) return 0;
    const auto [it, fresh] = g_step_refs.try_emplace(character, 0u);
    if (fresh) {
        uint32_t slot = 0, row = 0;
        if (overlay_store::core().ref(character, &slot, &row)) it->second = ovl::make_ref(slot, row);
    }
    return it->second;
}

// What a slice needs before it marks: this world's renderer, and once a step what died, moved or went.
void begin_step(uint64_t step, uint64_t session, uintptr_t renderer, const Targets& targets) {
    if (session != g_world_session || renderer != g_renderer.load(std::memory_order_relaxed)) {
        g_world_session = session;
        g_tracker.clear();
        g_step = ~uint64_t{0};
        g_renderer.store(renderer, std::memory_order_release);
    }
    if (step == g_step) return;
    g_step = step;
    g_step_refs.clear();
    // Not before a shader carries the overlay: until then the tap writes no reference, and the instance would count as
    // marked. A refused shader turns overlays off: every instance is unmarked.
    g_drawing = overlay_shader_offsets(nullptr, nullptr);
    bool fault = false;
    g_tracker.prune_dead([&](uintptr_t r, uint32_t handle) {
        void* inst = nullptr;
        if (fault || !call_instance(r, handle, &inst)) return fault = true, true;
        return inst != nullptr;
    });
    if (fault) g_stage_fault.store(true, std::memory_order_release);
    g_tracker.refresh(
        step, [&](KilnEntity c) { return targets.count(c) != 0; }, [](KilnEntity c) { return ref_of(c); }, g_marks);
    std::lock_guard lk(g_mu);
    g_seen.clear();
    g_tracker.drawn_by_stages(g_seen);
}

// After the table holds the new references: the renderer re-packs what changed (and the tap sees it).
void send_marks() {
    g_applied_count.store(g_tracker.count(), std::memory_order_relaxed);
    for (const mglow::DirtyMark& m : g_marks) {
        void* inst = nullptr;
        if (!call_instance(m.renderer, m.handle, &inst) ||
            (inst && !kiln::gate::functions::render::outlineMarkDirty::call(g_owner, reinterpret_cast<void*>(m.renderer), inst,
                                                                            kDirtyUploadFlag)
                          .ok())) {
            g_stage_fault.store(true, std::memory_order_release);
            break;
        }
    }
    g_marks.clear();
}

struct SliceCtx {
    KilnGameSlice* slice;
    const KilnWorldApi* world;
    const Targets* targets;
    uint64_t session;
    int32_t scene_slot;
    uintptr_t renderer;
};

// The slice's renderer (its RenderScene), and the step begun. False: none yet.
bool slice_renderer(SliceCtx& c, uint64_t* iter) {
    if (c.renderer) return true;
    uint32_t size = 0;
    uint8_t writable = 0;
    const void* scene = c.world->game_slice_slot(c.slice, iter, KILN_GAME_LIST_SYS_WRITE, c.scene_slot, &size, &writable);
    if (!scene) return false;
    uintptr_t r = 0;
    if (!seh_copy(&r, static_cast<const uint8_t*>(scene) + g_renderer_off, sizeof r)) {
        g_stage_fault.store(true, std::memory_order_release);
        return false;
    }
    if (!r) return false;  // no renderer while a world starts or ends
    c.renderer = r;
    begin_step(c.slice->step, c.session, r, *c.targets);
    return true;
}

uint32_t handle_of(uint32_t raw) { return raw == ~0u ? 0u : raw; }

uint32_t KILN_CALL equip_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto& c = *static_cast<SliceCtx*>(user);
    if (!slice_renderer(c, iter)) return 1;
    if (c.targets->empty()) return 1;  // only the renderer was wanted, for what goes
    if (!c.targets->count(e)) return 0;
    uint32_t size = 0;
    uint8_t writable = 0;
    const auto* equip = static_cast<const uint8_t*>(c.world->game_slice_slot(
        c.slice, iter, KILN_GAME_LIST_WRITE, g_equip_slot.load(std::memory_order_relaxed), &size, &writable));
    const uint32_t at = g_equip_at.load(std::memory_order_relaxed), n = g_equip_count.load(std::memory_order_relaxed);
    if (!equip || at + size_t{n} * 4 > size) return 0;
    for (uint32_t k = 0; k < n; ++k) {
        uint32_t handle = 0;
        std::memcpy(&handle, equip + at + size_t{k} * 4, 4);
        g_tracker.observe(e, k, e, c.renderer, handle_of(handle), ref_of(e), c.slice->step, g_marks);
    }
    return 0;
}

uint32_t KILN_CALL dyn_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto& c = *static_cast<SliceCtx*>(user);
    if (!slice_renderer(c, iter)) return 1;
    if (c.targets->empty()) return 1;  // only the renderer was wanted, for what goes
    const auto is_target = [&](uint32_t id) { return c.targets->count(id) != 0; };
    KilnEntity character = 0;
    if (is_target(e))
        character = e;
    else if (g_attached.is_hand(e, c.slice->step, mglow::kFreshSteps))
        character = mglow::resolve_glow_owner(g_links, e, c.slice->step, mglow::kFreshSteps, is_target);
    if (!character) return 0;
    uint32_t size = 0;
    uint8_t writable = 0;
    const auto* model = static_cast<const uint8_t*>(c.world->game_slice_slot(
        c.slice, iter, KILN_GAME_LIST_WRITE, g_dyn_model.load(std::memory_order_relaxed), &size, &writable));
    const uint32_t at = g_model_at.load(std::memory_order_relaxed);
    if (!model || at + 4 > size) return 0;
    uint32_t handle = 0;
    std::memcpy(&handle, model + at, 4);
    g_tracker.observe(e, ovl::kOwnModel, character, c.renderer, handle_of(handle), ref_of(character), c.slice->step, g_marks);
    return 0;
}

// The two marking stages: on the world thread, which holds the RenderScene.
void run_marking_stage(KilnGameSlice* slice, int32_t scene_slot, KilnSliceEntityFn each, bool own_models) {
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count || g_phase.load(std::memory_order_acquire) != kActive ||
        !slice->thread_is_world)
        return;
    if (g_target_count.load(std::memory_order_acquire) == 0 && g_applied_count.load(std::memory_order_relaxed) == 0) return;
    const KilnWorldApi* w = g_world.load(std::memory_order_acquire);
    // A new world's stage can run before its first Pre, which is what drops the old world's characters: their entity ids
    // may be this world's too (the glow's guard, mesh_glow.cpp).
    const uint64_t session = w->game_world_session(KILN_WORLD_CLIENT);
    if (session != g_pre_session.load(std::memory_order_acquire)) return;
    const auto targets = g_targets.load(std::memory_order_acquire);
    SliceCtx c{slice, w, targets.get(), session, scene_slot, 0};
    if (targets->empty() && g_tracker.count() == 0) return;
    w->game_slice_iterate(slice, each, &c);
    if (!c.renderer) return;
    if (own_models) {
        // characters no stage draws: the model the Pre read
        std::vector<std::pair<KilnEntity, uint32_t>> others;
        {
            std::lock_guard lk(g_mu);
            others = g_static;
        }
        for (const auto& [e, handle] : others)
            if (targets->count(e))
                g_tracker.observe(e, ovl::kOwnModel, e, c.renderer, handle_of(handle), ref_of(e), slice->step, g_marks, true);
    }
    send_marks();
}

void KILN_CALL stage_equip(KilnGameSlice* slice, void*) {
    run_marking_stage(slice, g_equip_scene.load(std::memory_order_relaxed), &equip_one, false);
}

void KILN_CALL stage_dyn(KilnGameSlice* slice, void*) {
    run_marking_stage(slice, g_dyn_scene.load(std::memory_order_relaxed), &dyn_one, true);
}

// ---- the two stages that note what is attached to what (any thread) ----
uint32_t KILN_CALL vis_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto* slice = static_cast<KilnGameSlice*>(user);
    uint32_t size = 0;
    uint8_t writable = 0;
    const auto* link = static_cast<const uint8_t*>(g_world.load(std::memory_order_acquire)->game_slice_slot(
        slice, iter, KILN_GAME_LIST_READ, g_vis_link_slot.load(std::memory_order_relaxed), &size, &writable));
    const uint32_t at = g_parent_at.load(std::memory_order_relaxed);
    if (link && at + 4 <= size) {
        uint32_t parent = 0;
        std::memcpy(&parent, link + at, 4);
        if (parent) g_links.put(e, parent, slice->step);
    }
    return 0;
}

uint32_t KILN_CALL slot_one(uint64_t*, uint32_t, KilnEntity e, void* user) {
    g_attached.mark(e, static_cast<KilnGameSlice*>(user)->step);  // it has a SlotAttachment: that is what counts
    return 0;
}

bool noting(const KilnGameSlice* slice) {
    return g_target_count.load(std::memory_order_relaxed) != 0 && slice && slice->world_kind == KILN_WORLD_CLIENT && slice->count;
}

void KILN_CALL stage_vis(KilnGameSlice* slice, void*) {
    if (noting(slice)) g_world.load(std::memory_order_acquire)->game_slice_iterate(slice, &vis_one, slice);
}

void KILN_CALL stage_slot(KilnGameSlice* slice, void*) {
    if (noting(slice)) g_world.load(std::memory_order_acquire)->game_slice_iterate(slice, &slot_one, slice);
}

// ---- setup and the client world's Pre ----
bool ensure_types() {
    if (g_types_ready) return true;
    if (!world()) {
        fail("kiln.world is missing or lacks client-world program wraps");
        return false;
    }
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return false;
    uint64_t equip = 0, parent = 0, model = 0;
    uint32_t equip_size = 0, parent_size = 0, model_size = 0;
    if (!kiln::game_enum::field(t, "keen::ecs::RenderEquipment", "modelHandles", &equip, &equip_size) || !equip_size ||
        equip_size % sizeof(uint32_t) != 0 ||
        !kiln::game_enum::field(t, "keen::ecs::DespawnLink", "parentEntityId", &parent, &parent_size) ||
        parent_size != sizeof(uint32_t) ||
        !kiln::game_enum::field(t, "keen::ecs::ModelComponent", "modelHandle", &model, &model_size) ||
        model_size != sizeof(uint32_t)) {
        fail("kiln.types lacks RenderEquipment.modelHandles, DespawnLink.parentEntityId or ModelComponent.modelHandle");
        return false;
    }
    g_equip_at.store(static_cast<uint32_t>(equip), std::memory_order_release);
    g_equip_count.store(equip_size / sizeof(uint32_t), std::memory_order_release);
    g_parent_at.store(static_cast<uint32_t>(parent), std::memory_order_release);
    g_model_at.store(static_cast<uint32_t>(model), std::memory_order_release);
    g_model_hash = world()->component_hash(ks("ModelComponent"));
    g_types_ready = true;
    return true;
}

int32_t slot_of(int32_t program, int32_t list, const char* name) {
    KilnStr names[32];
    const int32_t n = world()->game_program_list(KILN_WORLD_CLIENT, program, list, names, 32);
    const size_t len = std::strlen(name);
    for (int32_t i = 0; i < n && i < 32; ++i)
        if (names[i].len == len && std::memcmp(names[i].ptr, name, len) == 0) return i;
    return -1;
}

struct Want {
    int32_t list;
    const char* component;
    std::atomic<int32_t>* slot;
};

// False: not this time (the client world's directory is not read yet), or overlays have failed.
bool wrap_one(const char* program, KilnWrapStageFn fn, KilnHandle* out, std::initializer_list<Want> wants) {
    if (*out) return true;
    const KilnWorldApi* w = world();
    const int32_t p = w->game_program_find(KILN_WORLD_CLIENT, ks(program));
    if (p < 0) return false;
    for (const Want& want : wants) {
        const int32_t s = slot_of(p, want.list, want.component);
        if (s < 0) {
            fail(std::string(program) + " no longer has " + want.component + " on this game build");
            return false;
        }
        want.slot->store(s, std::memory_order_release);
    }
    const KilnResult rc = w->game_program_wrap(g_owner, KILN_WORLD_CLIENT, p, KILN_WRAP_AFTER, 0, fn, nullptr, out);
    if (rc == KILN_ERR_UNAVAILABLE) {
        fail("kiln.world cannot wrap client programs here (systems.wraps.client off)");
        return false;
    }
    if (rc != KILN_OK) {
        if (++g_wrap_tries >= 5) fail(std::string("kiln.world refused the wrap on ") + program + " (" + std::to_string(rc) + ")");
        return false;
    }
    g_wrap_tries = 0;
    return true;
}

std::atomic<int32_t> g_slot_unused{-1};

bool ensure_stages() {
    if (g_staged.load(std::memory_order_acquire)) return true;
    if (!wrap_one("render_equipment_models_ag2", &stage_equip, &g_wrap_equip,
                  {{KILN_GAME_LIST_WRITE, "RenderEquipment", &g_equip_slot},
                   {KILN_GAME_LIST_SYS_WRITE, "RenderScene", &g_equip_scene}}))
        return false;
    if (!wrap_one("local_visual_equipment_hide", &stage_vis, &g_wrap_vis,
                  {{KILN_GAME_LIST_READ, "DespawnLink", &g_vis_link_slot}}))
        return false;
    if (!wrap_one("slot_attachment", &stage_slot, &g_wrap_slot, {{KILN_GAME_LIST_WRITE, "SlotAttachment", &g_slot_unused}}))
        return false;
    if (!wrap_one("dynamic_render_model", &stage_dyn, &g_wrap_dyn,
                  {{KILN_GAME_LIST_SYS_WRITE, "RenderScene", &g_dyn_scene},
                   {KILN_GAME_LIST_WRITE, "ModelComponent", &g_dyn_model}}))
        return false;
    g_staged.store(true, std::memory_order_release);
    return true;
}

void check_wraps() {
    const KilnWorldApi* w = world();
    for (const auto& [h, name] : {std::pair{g_wrap_equip, "render_equipment_models_ag2"},
                                  std::pair{g_wrap_vis, "local_visual_equipment_hide"}, std::pair{g_wrap_slot, "slot_attachment"},
                                  std::pair{g_wrap_dyn, "dynamic_render_model"}}) {
        KilnGameWrapInfo info{};
        info.size = sizeof info;
        if (h && w->game_wrap_info(h, &info) == KILN_OK &&
            (info.state == KILN_WRAP_REFUSED || info.state == KILN_WRAP_REMOVED || info.disabled != KILN_WRAP_OK)) {
            fail(std::string("the stage on ") + name + " stopped: " + (info.detail[0] ? info.detail : "refused or disabled"));
            return;
        }
    }
}

// The own model handle of each character no stage drew, for the stage to mark.
void read_static_models() {
    std::vector<KilnEntity> wanted;
    {
        std::lock_guard lk(g_mu);
        for (const KilnEntity e : g_book.entities())
            if (!g_seen.count(e)) wanted.push_back(e);
    }
    std::vector<std::pair<KilnEntity, uint32_t>> found;
    const KilnWorldApi* w = world();
    const uint32_t at = g_model_at.load(std::memory_order_relaxed);
    static std::vector<uint8_t> bytes(256);  // the whole component; grown to what the game says it needs
    for (const KilnEntity e : wanted) {
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        if (w->entity_open(g_owner, kEpoch, KILN_WORLD_CLIENT, 0, e, &ref) != KILN_OK) continue;
        uint32_t need = 0;
        KilnResult rc = w->ecs_snapshot(g_owner, &ref, g_model_hash, bytes.data(), static_cast<uint32_t>(bytes.size()), &need);
        if (rc == KILN_ERR_BUFFER_TOO_SMALL && need > bytes.size()) {
            bytes.resize(need);
            rc = w->ecs_snapshot(g_owner, &ref, g_model_hash, bytes.data(), static_cast<uint32_t>(bytes.size()), &need);
        }
        if (rc != KILN_OK || need > bytes.size() || at + 4 > need) continue;
        uint32_t model = 0;
        std::memcpy(&model, bytes.data() + at, 4);
        if (model) found.emplace_back(e, model);
    }
    std::lock_guard lk(g_mu);
    g_static = std::move(found);
}

void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    if (!tick) return;
    const int phase = g_phase.load(std::memory_order_acquire);
    if (phase == kOff || phase == kFailed) return;
    if (g_stage_fault.load(std::memory_order_acquire)) {
        fail("a client render stage faulted while reading or marking a model instance");
        return;
    }
    if (!g_want_hooks.load(std::memory_order_acquire)) return;
    std::string why;
    uint32_t reason = KILN_CAP_REASON_NONE;
    const bool ok = compute_available(&why, &reason);
    report_row(ok, why, reason);
    if (!ensure_types()) return;
    const uint64_t session = client_session();
    if (session != g_pre_session.load(std::memory_order_relaxed)) {
        g_links.clear();
        g_attached.clear();
        g_renderer.store(0, std::memory_order_release);  // the old world's references name nothing in this one
        std::lock_guard lk(g_mu);
        std::vector<KilnEntity> gone;
        g_book.keep_session(session, gone);  // entity ids of another world mean nothing here
        apply_locked(gone);
        publish_targets_locked();
        g_seen.clear();
        g_static.clear();
        g_pre_session.store(session, std::memory_order_release);  // the stages mark from here on
    }
    g_links.purge(tick->step, mglow::kKeepSteps);
    g_attached.purge(tick->step, mglow::kKeepSteps);

    std::string tap;
    if (!mglow::ensure_upload_tap(&tap)) {
        if (!tap.empty()) fail(tap);
        return;
    }
    if (!ensure_stages()) return;
    read_static_models();
    if (phase == kIdle) {
        g_phase.store(kActive, std::memory_order_release);
        logf(KILN_LOG_INFO, "render: character overlay hooks active");
    }
    if (++g_pre_count % 30 == 0) check_wraps();
}

bool unit(float v) { return std::isfinite(v) && v >= 0.0f && v <= 1.0f; }

float linear(uint32_t channel) {
    const float c = static_cast<float>(channel) / 255.0f;
    return c <= 0.04045f ? c / 12.92f : std::pow((c + 0.055f) / 1.055f, 2.4f);
}

bool valid(const KilnRenderOverlayLayer& l) {
    return (l.flags & ~uint32_t{KILN_RENDER_OVERLAY_FADE}) == 0 && l.reserved == 0 && (l.rgb & 0xFF000000u) == 0 && unit(l.opacity) &&
           unit(l.cover) && std::isfinite(l.roughness) && l.roughness <= 1.0f && std::isfinite(l.tile) && l.tile > 0.0f &&
           unit(l.softness) && unit(l.from) && unit(l.to);
}

ovstore::Layer to_store(const KilnRenderOverlayLayer& l) {
    ovstore::Layer out;
    out.image = l.image;
    out.rgb[0] = linear((l.rgb >> 16) & 0xFFu);
    out.rgb[1] = linear((l.rgb >> 8) & 0xFFu);
    out.rgb[2] = linear(l.rgb & 0xFFu);
    out.from = l.from;
    out.to = l.to;
    out.start_ms = l.start_ms;
    out.fade_ms = l.fade_ms;
    out.opacity = l.opacity;
    out.cover = l.cover;
    out.roughness = l.roughness;
    out.tile = l.tile;
    out.softness = l.softness;
    out.spread = (l.flags & KILN_RENDER_OVERLAY_FADE) == 0;
    return out;
}

}  // namespace

bool init() {
    if (g_api->side() != KILN_SIDE_CLIENT) return false;
    // the store says itself whether it can draw (overlay_store::ready, later); the marking needs the renderer's place
    KilnHandle h = 0;
    const char* broken = nullptr;
    if (g_api->constant(ks("outline/scene.renderer"), &g_renderer_off) != KILN_OK)
        broken = "Kiln does not know where the renderer is on this game build";
    else if (g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h) != KILN_OK)
        broken = "could not subscribe to the client world tick";
    if (broken) {
        {
            std::lock_guard lk(g_mu);
            g_detail = broken;
        }
        g_phase.store(kFailed, std::memory_order_release);  // said in the row and the log when a mod first asks
        return false;
    }
    g_phase.store(kIdle, std::memory_order_release);
    return true;
}

KilnResult KILN_CALL image_create(KilnOwner owner, const void* png, size_t size, uint64_t* out) {
    if (!out || !png) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (owner_gone(owner)) return KILN_ERR_REVOKED;
    std::string why;
    if (uint32_t reason = 0; !usable(&why, &reason)) return refuse(owner, why, reason);
    const KilnResult rc = overlay_store::core().image_create(owner, png, size, out);
    if (rc == KILN_OK && owner_gone(owner)) {  // retired while it decoded: its cleanup may have run already
        overlay_store::core().image_destroy(owner, *out);
        *out = 0;
        return KILN_ERR_REVOKED;
    }
    return rc;
}

KilnResult KILN_CALL image_destroy(KilnOwner owner, uint64_t image) {
    return overlay_store::core().image_destroy(owner, image);
}

KilnResult KILN_CALL set(KilnOwner owner, KilnEntity entity, const KilnRenderOverlayLayer* layers, uint32_t count) {
    if (!entity || (count && !layers)) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<ovstore::Layer> list;
    if (count) {
        // the caller's record size is the array's stride
        const uint32_t stride = layers->size;
        if (stride < sizeof(KilnRenderOverlayLayer)) return KILN_ERR_INVALID_ARGUMENT;
        list.reserve(count);
        for (uint32_t k = 0; k < count; ++k) {
            KilnRenderOverlayLayer l;
            const auto* at = reinterpret_cast<const uint8_t*>(layers) + size_t{k} * stride;
            std::memcpy(&l, at, sizeof l);
            if (l.size != stride || !valid(l)) return KILN_ERR_INVALID_ARGUMENT;
            list.push_back(to_store(l));
        }
        if (owner_gone(owner)) return KILN_ERR_REVOKED;
        std::string why;
        if (uint32_t reason = 0; !usable(&why, &reason)) return refuse(owner, why, reason);
    }
    const uint64_t session = client_session();
    std::lock_guard lk(g_mu);
    if (count) {
        if (owner_gone(owner)) return KILN_ERR_REVOKED;
        for (const auto& l : list)
            if (l.image && !overlay_store::core().owns(owner, l.image)) return KILN_ERR_NOT_FOUND;
    }
    if (g_book.set(owner, entity, session, std::move(list))) {
        apply_locked({entity});
        publish_targets_locked();
    }
    if (count) g_want_hooks.store(true, std::memory_order_release);
    return KILN_OK;
}

KilnResult KILN_CALL clear_owner(KilnOwner owner) {
    std::lock_guard lk(g_mu);
    std::vector<KilnEntity> changed;
    g_book.clear_owner(owner, changed);
    if (!changed.empty()) {
        apply_locked(changed);
        publish_targets_locked();
    }
    overlay_store::core().owner_retired(owner);
    return KILN_OK;
}

KilnResult KILN_CALL status(KilnRenderOverlayStatus* out) {
    if (!out || out->size < sizeof(KilnRenderOverlayStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    std::string why;
    out->available = compute_available(&why, &out->reason) ? 1 : 0;
    out->shader_on = overlay_shader_on(nullptr) ? 1 : 0;
    out->tap_installed = mglow::upload_tap_installed() ? 1 : 0;
    out->staged = g_staged.load(std::memory_order_acquire) ? 1 : 0;
    out->characters = g_target_count.load(std::memory_order_acquire);
    out->applied = g_applied_count.load(std::memory_order_acquire);
    const ovstore::Status store = overlay_store::core().status();
    out->images = store.images;
    out->pages = store.pages;
    out->uploads = g_upload_count.load(std::memory_order_relaxed);
    if (!why.empty()) std::snprintf(out->detail, sizeof out->detail, "%s", why.c_str());
    return KILN_OK;
}

bool instances_empty() noexcept { return g_refs.empty(); }

uint32_t instance_ref(uintptr_t renderer, uint32_t index) noexcept {
    return renderer == g_renderer.load(std::memory_order_acquire) ? g_refs.get(index) : 0;
}

void count_upload() noexcept { g_upload_count.fetch_add(1, std::memory_order_relaxed); }

}  // namespace kui::overlay
