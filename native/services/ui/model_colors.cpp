// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json; DESIGN 8.1 G15)
// kiln.render model colours (kiln_render.h model_colors_*, 0.2.0-dev.33.28):
//   1. model_colors_set keeps each owner's wish (model_colors_core.h Book). The first one installs what follows.
//   2. A stage after the client world's dynamic_render_model (world thread, which holds the RenderScene) works out what
//      every wanted entity shows this step, finds the instance its own ModelComponent.modelHandle names, puts the
//      colours in the table and marks the instance to be packed again when they changed.
//   3. The upload tap (mesh_glow.cpp, one hook for both) multiplies the tint and the emissive factor in the packed
//      instance record on the stack. The renderer's own instance is not written: take the entry away, mark the
//      instance, and it is packed as the game has it.
// A fault turns it off for the session (one log line).
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "game_functions/render.g.h"
#include "kiln_game_enum.hpp"
#include "mesh_glow.h"
#include "model_colors.h"
#include "model_colors_core.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"
#include "ui.h"

namespace kui::mcolor {
namespace {

enum Phase : int { kOff = 0, kIdle = 1, kActive = 2, kFailed = 3 };

// kiln-game-value: not a game value: renderer MarkDirty flag bit 2 (re-pack and upload RenderInstanceData), as mesh_glow.cpp
constexpr uint8_t kDirtyUploadFlag = 2;
// kiln-game-value: not a game value: the size of the instance record the shader reads (checked before the offsets are used)
constexpr int64_t kInstanceBytes = 128;

std::atomic<int> g_phase{kOff};
int64_t g_renderer_off = 0;
uint32_t g_tint_at = 0, g_glow_at = 0;  // in the instance record; written by init, before any of this runs

std::mutex g_mu;  // g_book, g_detail
Book g_book;
std::string g_detail;
std::atomic<uint32_t> g_targets{0};  // entities in the book
std::atomic<bool> g_want_hooks{false};

std::atomic<const KilnWorldApi*> g_world{nullptr};
bool g_types_ready = false;
std::atomic<uint32_t> g_model_at{0};

KilnHandle g_wrap_dyn = 0;
std::atomic<bool> g_staged{false};
std::atomic<int32_t> g_dyn_scene{-1}, g_dyn_model{-1};
uint32_t g_wrap_tries = 0;

Table g_table;
std::atomic<uintptr_t> g_renderer{0};  // the renderer g_table's indices are for

// World thread only.
Drawn g_drawn(g_table);
std::unordered_map<KilnEntity, Packed> g_now;  // this step's colours
std::vector<std::pair<uintptr_t, uint32_t>> g_marks;
uint64_t g_step = ~uint64_t{0};
uint64_t g_stage_session = 0;

std::atomic<uint32_t> g_applied{0};
std::atomic<uint64_t> g_upload_count{0}, g_mark_count{0};
std::atomic<bool> g_stage_fault{false};
std::atomic<uint64_t> g_pre_session{0};
uint64_t g_pre_count = 0;

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

const KilnWorldApi* world() {
    if (const auto* w = g_world.load(std::memory_order_acquire)) return w;
    const auto* w = static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), 4));
    if (!w || w->header.size < offsetof(KilnWorldApi, game_slice_slot) + sizeof(void*) ||
        w->header.size < offsetof(KilnWorldApi, game_world_session) + sizeof(void*))
        return nullptr;
    g_world.store(w, std::memory_order_release);
    return w;
}

uint64_t client_session() {
    const KilnWorldApi* w = world();
    return w ? w->game_world_session(KILN_WORLD_CLIENT) : 0;
}

void report_cap(bool ok, const std::string& why) {
    if (const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), 1)))
        caps->report(g_owner, ks("ui.model_colors"), ok ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                     ok ? static_cast<uint32_t>(KILN_CAP_REASON_NONE) : static_cast<uint32_t>(KILN_CAP_REASON_FAULTED),
                     KilnStr{why.data(), why.size()});
}

void fail(const std::string& why) {
    if (g_phase.exchange(kFailed) == kFailed) return;
    {
        std::lock_guard lk(g_mu);
        g_detail = why;
    }
    g_table.clear();
    g_staged.store(false, std::memory_order_release);
    if (g_wrap_dyn) {
        if (const KilnWorldApi* w = world()) w->game_program_unwrap(g_wrap_dyn);
    }
    g_wrap_dyn = 0;
    logf(KILN_LOG_WARN, "render: model colours are off: %s", why.c_str());
    report_cap(false, why);
}

// ---- guarded memory (no C++ objects inside __try) ----
__declspec(noinline) bool seh_read_ptr(uintptr_t addr, uintptr_t* out) {
    __try {
        *out = *reinterpret_cast<const uintptr_t*>(addr);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_colour(uint8_t* data, const Packed& p) {
    __try {
        uint32_t tint = 0, glow = 0;
        std::memcpy(&tint, data + g_tint_at, 4);
        std::memcpy(&glow, data + g_glow_at, 4);
        apply(p, tint, glow);
        std::memcpy(data + g_tint_at, &tint, 4);
        std::memcpy(data + g_glow_at, &glow, 4);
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

// ---- the marking stage ----
struct Slice {
    KilnGameSlice* slice;
    const KilnWorldApi* world;
    uintptr_t renderer;
};

void mark(uintptr_t renderer, uint32_t handle) { g_marks.emplace_back(renderer, handle); }

uint32_t KILN_CALL dyn_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto& c = *static_cast<Slice*>(user);
    uint32_t size = 0;
    uint8_t writable = 0;
    if (!c.renderer) {
        const void* scene = c.world->game_slice_slot(c.slice, iter, KILN_GAME_LIST_SYS_WRITE,
                                                     g_dyn_scene.load(std::memory_order_relaxed), &size, &writable);
        if (!scene) return 1;
        uintptr_t r = 0;
        if (!seh_read_ptr(reinterpret_cast<uintptr_t>(scene) + static_cast<uintptr_t>(g_renderer_off), &r)) {
            g_stage_fault.store(true, std::memory_order_release);
            return 1;
        }
        if (!r) return 1;  // no renderer yet, or no longer (world start and end)
        c.renderer = r;
        g_renderer.store(r, std::memory_order_release);
    }
    if (g_now.empty()) return 1;
    const auto want = g_now.find(e);
    if (want == g_now.end()) return 0;
    const auto* model = static_cast<const uint8_t*>(c.world->game_slice_slot(
        c.slice, iter, KILN_GAME_LIST_WRITE, g_dyn_model.load(std::memory_order_relaxed), &size, &writable));
    const uint32_t at = g_model_at.load(std::memory_order_relaxed);
    if (!model || at + 4 > size) return 0;
    uint32_t handle = 0;
    std::memcpy(&handle, model + at, 4);
    g_drawn.observe(e, c.renderer, handle == ~0u ? 0u : handle, want->second, mark);
    return 0;
}

// After the table holds the new colours: the renderer packs what changed again, and the tap sees it.
void send_marks() {
    g_applied.store(g_drawn.count(), std::memory_order_relaxed);
    for (const auto& [renderer, handle] : g_marks) {
        void* inst = nullptr;
        if (!call_instance(renderer, handle, &inst) ||
            (inst && !kiln::gate::functions::render::outlineMarkDirty::call(g_owner, reinterpret_cast<void*>(renderer), inst,
                                                                            kDirtyUploadFlag)
                          .ok())) {
            g_stage_fault.store(true, std::memory_order_release);
            break;
        }
        if (inst) g_mark_count.fetch_add(1, std::memory_order_relaxed);
    }
    g_marks.clear();
}

void KILN_CALL stage_dyn(KilnGameSlice* slice, void*) {
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count || !slice->thread_is_world ||
        g_phase.load(std::memory_order_acquire) != kActive)
        return;
    if (g_targets.load(std::memory_order_acquire) == 0 && g_applied.load(std::memory_order_relaxed) == 0) return;
    const KilnWorldApi* w = g_world.load(std::memory_order_acquire);
    // A new world's stage can run before its first Pre, which is what drops the old world's entries (mesh_glow.cpp).
    const uint64_t session = w->game_world_session(KILN_WORLD_CLIENT);
    if (session != g_pre_session.load(std::memory_order_acquire)) return;
    if (session != g_stage_session) {
        g_stage_session = session;
        g_step = ~uint64_t{0};
        g_drawn.clear();
        g_now.clear();
        g_applied.store(0, std::memory_order_relaxed);
    }
    if (slice->step != g_step) {
        g_step = slice->step;
        {
            std::lock_guard lk(g_mu);
            g_book.show(GetTickCount64(), g_now);
            g_targets.store(static_cast<uint32_t>(g_book.size()), std::memory_order_release);
        }
        bool fault = false;
        g_drawn.prune([&](uintptr_t renderer, uint32_t handle) {
            void* inst = nullptr;
            if (!fault && !call_instance(renderer, handle, &inst)) fault = true;
            return fault || inst != nullptr;
        }, mark);  // send_marks skips a handle nothing lives under
        if (fault) {
            g_stage_fault.store(true, std::memory_order_release);
            return;
        }
        g_drawn.keep([](KilnEntity e) { return g_now.count(e) != 0; }, mark);
    }
    if (!g_now.empty()) {
        Slice c{slice, w, 0};
        w->game_slice_iterate(slice, &dyn_one, &c);
    }
    send_marks();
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
    uint64_t model = 0;
    uint32_t model_size = 0;
    if (!kiln::game_enum::field(t, "keen::ecs::ModelComponent", "modelHandle", &model, &model_size) ||
        model_size != sizeof(uint32_t)) {
        fail("kiln.types lacks ModelComponent.modelHandle");
        return false;
    }
    g_model_at.store(static_cast<uint32_t>(model), std::memory_order_release);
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

bool ensure_stage() {
    if (g_staged.load(std::memory_order_acquire)) return true;
    const KilnWorldApi* w = world();
    const int32_t p = w->game_program_find(KILN_WORLD_CLIENT, ks("dynamic_render_model"));
    if (p < 0) return false;  // the client world's directory is not read yet
    const int32_t scene = slot_of(p, KILN_GAME_LIST_SYS_WRITE, "RenderScene");
    const int32_t model = slot_of(p, KILN_GAME_LIST_WRITE, "ModelComponent");
    if (scene < 0 || model < 0) {
        fail("dynamic_render_model no longer exposes RenderScene or ModelComponent on this build");
        return false;
    }
    g_dyn_scene.store(scene, std::memory_order_release);
    g_dyn_model.store(model, std::memory_order_release);
    const KilnResult rc = w->game_program_wrap(g_owner, KILN_WORLD_CLIENT, p, KILN_WRAP_AFTER, 0, &stage_dyn, nullptr, &g_wrap_dyn);
    if (rc == KILN_ERR_UNAVAILABLE) {
        fail("kiln.world cannot wrap client programs here (systems.wraps.client off)");
        return false;
    }
    if (rc != KILN_OK) {
        if (++g_wrap_tries >= 5) fail("kiln.world refused the wrap on dynamic_render_model (" + std::to_string(rc) + ")");
        return false;
    }
    g_wrap_tries = 0;
    g_staged.store(true, std::memory_order_release);
    return true;
}

void check_wrap() {
    const KilnWorldApi* w = world();
    if (!g_wrap_dyn || !w) return;
    KilnGameWrapInfo info{};
    info.size = sizeof info;
    if (w->game_wrap_info(g_wrap_dyn, &info) != KILN_OK) return;
    if (info.state == KILN_WRAP_REFUSED || info.state == KILN_WRAP_REMOVED || info.disabled != KILN_WRAP_OK)
        fail(std::string("the stage on dynamic_render_model stopped: ") + (info.detail[0] ? info.detail : "refused or disabled"));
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
    if (!ensure_types()) return;

    const uint64_t session = client_session();
    if (session != g_pre_session.load(std::memory_order_relaxed)) {
        g_table.clear();
        {
            std::lock_guard lk(g_mu);
            g_book.world(session);
            g_targets.store(static_cast<uint32_t>(g_book.size()), std::memory_order_release);
        }
        g_pre_session.store(session, std::memory_order_release);
    }

    std::string why;
    if (!mglow::ensure_upload_tap(&why)) {
        if (!why.empty()) fail(why);
        return;
    }
    if (!ensure_stage()) return;
    if (phase == kIdle) {
        g_phase.store(kActive, std::memory_order_release);
        logf(KILN_LOG_INFO, "render: model colour hooks active");
    }
    if (++g_pre_count % 30 == 0) check_wrap();
}

bool compute_available(std::string* why) {
    const int phase = g_phase.load(std::memory_order_acquire);
    if (phase == kIdle || phase == kActive) {
        why->clear();
        return true;
    }
    std::lock_guard lk(g_mu);
    *why = g_detail.empty() ? "model colours are off on this client" : g_detail;
    return false;
}

}  // namespace

bool instances_empty() { return g_table.empty(); }

void on_upload(uintptr_t renderer, uint32_t index, uint8_t* data) {
    if (renderer != g_renderer.load(std::memory_order_acquire)) return;
    Packed p;
    if (!g_table.get(index, &p)) return;
    if (seh_colour(data, p)) g_upload_count.fetch_add(1, std::memory_order_relaxed);
}

bool init() {
    if (g_api->side() != KILN_SIDE_CLIENT) return false;
    int64_t data = 0, tint = 0, glow = 0;
    const bool ok = g_api->feature(ks("ui.model_colors")) &&
                    g_api->constant(ks("outline/scene.renderer"), &g_renderer_off) == KILN_OK &&
                    g_api->constant(ks("outline/data.sp"), &data) == KILN_OK &&
                    g_api->constant(ks("outline/data.tint_sp"), &tint) == KILN_OK &&
                    g_api->constant(ks("outline/data.glow_sp"), &glow) == KILN_OK;
    const auto fits = [](int64_t at) { return at >= 0 && at + 4 <= kInstanceBytes && at % 4 == 0; };
    if (!ok || !fits(tint - data) || !fits(glow - data)) {
        {
            std::lock_guard lk(g_mu);
            g_detail = "sigdb feature ui.model_colors is not resolved on this game build";
        }
        report_cap(false, "sigdb feature ui.model_colors is not resolved on this game build");
        return false;
    }
    g_tint_at = static_cast<uint32_t>(tint - data);
    g_glow_at = static_cast<uint32_t>(glow - data);
    KilnHandle h = 0;
    if (g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h) != KILN_OK) {
        fail("could not subscribe to the client world tick");
        return false;
    }
    g_phase.store(kIdle, std::memory_order_release);
    report_cap(true, "");
    return true;
}

KilnResult KILN_CALL set(KilnOwner owner, const KilnRenderModelColors* colors) {
    if (!valid(colors)) return KILN_ERR_INVALID_ARGUMENT;
    std::string why;
    if (!compute_available(&why)) return KILN_ERR_UNAVAILABLE;
    if (owner_gone(owner)) return KILN_ERR_REVOKED;
    const uint64_t session = client_session();
    {
        std::lock_guard lk(g_mu);
        if (owner_gone(owner)) return KILN_ERR_REVOKED;
        g_book.set(owner, *colors, GetTickCount64(), session);
        g_targets.store(static_cast<uint32_t>(g_book.size()), std::memory_order_release);
    }
    g_want_hooks.store(true, std::memory_order_release);
    return KILN_OK;
}

KilnResult KILN_CALL clear(KilnOwner owner, KilnEntity entity, uint32_t fade_ms) {
    if (!entity) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    g_book.clear(owner, entity, fade_ms, GetTickCount64());
    return KILN_OK;
}

KilnResult KILN_CALL clear_owner(KilnOwner owner) {
    std::lock_guard lk(g_mu);
    g_book.clear_owner(owner, GetTickCount64());
    return KILN_OK;
}

KilnResult KILN_CALL status(KilnRenderModelColorsStatus* out) {
    if (!out || out->size < sizeof(KilnRenderModelColorsStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    std::string why;
    out->available = compute_available(&why) ? 1 : 0;
    out->tap_installed = mglow::upload_tap_installed() ? 1 : 0;
    out->staged = g_staged.load(std::memory_order_acquire) ? 1 : 0;
    out->targets = g_targets.load(std::memory_order_acquire);
    out->applied = g_applied.load(std::memory_order_relaxed);
    out->uploads = g_upload_count.load(std::memory_order_relaxed);
    out->marks = g_mark_count.load(std::memory_order_relaxed);
    if (!why.empty()) std::snprintf(out->detail, sizeof out->detail, "%s", why.c_str());
    return KILN_OK;
}

}  // namespace kui::mcolor
