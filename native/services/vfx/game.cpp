// SPDX-License-Identifier: MIT
// gate: binder vfx (the game layer of VFX plays: per-call, owned, client-local, D4 and D12; its client Gate kind is G15's)
// kiln.vfx, the game layer: constants from sigdb/symbols/client.d/vfx.json, three kiln.gate.functions subscriptions and calls
// into the VFX system and the EcsFxController (docs/re/vfx.md section 4, client 26430625 RVAs in brackets).
//  - VfxCreateInstance [0x197de0] (guard): VfxResolve aborts on a GUID the system did not register. Every VFX of the game reaches
//    it through RenderCreateVfx, so an unknown GUID stops here with handle 0, the path an empty instance pool takes.
//  - FxStart [0x2a1b50] (guard): the FxController retries a start whose create returned 0 every frame for ever, holding a pool
//    slot that sounds and VFX share. An empty GUID finishes the entry instead (the game's own code path), so the guard empties
//    an unknown one here. VfxCreateInstance is still needed for the callers that skip the FxController [0x2421d0, 0x122e010].
//  - FxUpdate [0x2a28c0, the update of client_update_fx_controller] (capture): the FxController, the game's time and the place
//    to run the queue, with the same access rights as the game's own FX calls.
// The guard reads the system's map like VfxResolve does. If that layout does not check out, or a read faults, the guard turns
// off and the game runs as vanilla; kiln.vfx then plays nothing, because it can't tell a safe GUID from an unsafe one.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>

#include "game.h"
#include "data_store_hook.h"
#include "resource_read.h"
#include "texture_pool_hook.h"
#include "game_functions/vfx.g.h"
#include "game_functions/render.g.h"
#include "services/kiln_hooks.h"
#include "services/kiln_world.h"
#include <mutex>
#include "game_functions/world.g.h"

namespace kvx {

namespace gf = kiln::gate::functions;

namespace {

const KilnApi* g_api = nullptr;

struct Layout {
    int64_t map_count = -1, map_cap = -1, map_bits = -1, map_keys = -1, map_vals = -1, sys_table = -1, slot_resource = -1, scene_sys = -1;
    ResLayout res;
    int64_t table_capacity = -1;
    int64_t render_holder = -1, holder_scene = -1, fxc_render = -1, fxc_world = -1, fxc_pool = -1;
    int64_t fx_guid = -1, fx_vfx_handle = -1, fx_has_end = -1, fx_end_time = -1, fx_has_finish = -1, fx_finish_time = -1;
    int64_t reg_map = -1, reg_limit = -1, init_state = -1;  // the resource budget's reads (sigdb client.d/vfx.json)
    // Vfx.Usage's reads (feature vfx.usage): the FxController's pool, the scene's instances, the graphics card's simulations
    int64_t pool_live = -1, pool_chunks = -1, pool_chunk = -1, inst_cap = -1, inst_live = -1, sim = -1,
            sim_cap = -1, sim_live = -1;
    // the watch's reads of the effects' data store (feature vfx.data_use, data_store.h)
    int64_t data_store = -1, idle_count = -1, pending = -1, pending_bits = -1;
    int64_t pending_count = -1;  // where the bitset's own bit count sits; pending_bits is the game's stock number
} L;
// Why the registry cannot be read on this build (nullptr: it can). Set once, in real_game.
const char* g_reg_missing = "kiln.vfx's signatures are not resolved";

struct ParamSpan {
    const void* data;
    size_t size;
};

bool g_can_move = false;      // false: vfx.move or vfx.setTransform is off on this build
bool g_can_count = false;     // false: vfx.usage is off on this build
bool g_data_use = false;      // false: vfx.data_use is off on this build
bool g_has_transform = false; // false: world.getEntityTransform is unresolved
KilnOwner g_owner = 0;

std::atomic<bool> g_guard_on{false};    // hooked and not found wrong

// kiln/config/vfx.json "trace": for a few seconds after each of Kiln's plays, every VFX instance the game creates is logged with its GUID,
// whether it got a parameter block, and where it was created from. For finding what else draws next to a mod's effect.
std::atomic<uint64_t> g_trace_ms{0}, g_trace_until{0};
std::atomic<int> g_trace_lines{0};
thread_local bool t_kiln_play = false;
constexpr int kTraceLines = 400;
std::atomic<bool> g_play_on{false};     // the FxController path is hooked and nothing faulted
std::atomic<bool> g_map_checked{false};
std::atomic<uintptr_t> g_sys{0};        // the last VFX system seen

bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }

// ---- SEH helpers (no C++ objects with destructors in these frames) ----
bool seh_read(uintptr_t a, void* out, size_t n) {
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(a), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_find(const MapView* v, const uint8_t* guid, int* out) {
    __try {
        *out = map_find(*v, guid);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_valid(const MapView* v, bool* out) {
    __try {
        *out = map_valid(*v);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// A VFX's place in the system's table, and the VFX at a place (a walk of the map).
bool seh_index_of(const MapView* v, const uint8_t* guid, uint32_t* index) {
    __try {
        const int64_t slot = map_slot(*v, guid);
        if (slot < 0 || !v->values) return false;
        *index = v->values[slot];
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_guid_of(const MapView* v, uint32_t index, uint8_t* out) {
    __try {
        if (!v->bits || !v->keys || !v->values || !v->capacity || v->capacity > (1u << 24)) return false;
        for (uint64_t i = 0; i < v->capacity; ++i)
            if (((v->bits[i >> 6] >> (i & 63)) & 1) && v->values[i] == index) {
                std::memcpy(out, &v->keys[i * 2], 16);
                return true;
            }
        return false;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool read_table(uintptr_t sys, ResourceTable* out);
// VfxResolve's walk from a map slot to the VfxResource: values[slot] -> table[value * 0xc0] -> +slot.resource.
bool seh_lengths(uintptr_t sys, const MapView* v, const uint8_t* guid, VfxLengths* out) {
    __try {
        uintptr_t ptr = 0;
        if (L.slot_resource < 0 || L.slot_resource > 0xc0 - sizeof(uintptr_t) ||
            !resource_pointer(*v, guid, 216, 0xc0, static_cast<uint32_t>(L.slot_resource),
                [sys](ResourceTable* t){return read_table(sys, t);}, &seh_read, &ptr)) return false;
        const uint8_t* res = reinterpret_cast<const uint8_t*>(ptr);
        read_lengths(res, L.res, out);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool read_table(uintptr_t sys, ResourceTable* out) {
    return L.sys_table >= 0 && L.table_capacity >= 0 &&
        seh_read(sys + L.sys_table, &out->records, sizeof out->records) &&
        seh_read(sys + L.table_capacity, &out->capacity, sizeof out->capacity);
}
bool seh_resource(uintptr_t sys, const MapView* v, const uint8_t* guid, void* out, size_t n) {
    __try {
        if (L.slot_resource < 0 || L.slot_resource > 0xc0 - sizeof(uintptr_t)) return false;
        return resource_copy(*v, guid, out, n, 0xc0, static_cast<uint32_t>(L.slot_resource),
            [sys](ResourceTable* t) { return read_table(sys, t); }, &seh_read);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_params(uintptr_t sys, const MapView* v, const uint8_t* guid, VfxParamLayout* out) {
    __try {
        uintptr_t ptr = 0;
        if (L.slot_resource < 0 || L.slot_resource > 0xc0 - sizeof(uintptr_t) ||
            !resource_pointer(*v, guid, 216, 0xc0, static_cast<uint32_t>(L.slot_resource),
                [sys](ResourceTable* t){return read_table(sys, t);}, &seh_read, &ptr)) return false;
        const uint8_t* res = reinterpret_cast<const uint8_t*>(ptr);
        read_params(res, L.res, out);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_finish_now(uint8_t* entry, int64_t now) {  // what the game writes when an effect has died: the next update destroys it
    __try {
        *reinterpret_cast<int64_t*>(entry + L.fx_finish_time) = now;
        entry[L.fx_has_finish] = 1;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ---- the game's objects ----
bool read_view(uintptr_t sys, MapView* v) {
    uint32_t count = 0;
    uint64_t cap = 0;
    uintptr_t bits = 0, keys = 0, vals = 0;
    if (!sys || !seh_read(sys + L.map_count, &count, sizeof count) || !seh_read(sys + L.map_cap, &cap, sizeof cap) ||
        !seh_read(sys + L.map_bits, &bits, sizeof bits) || !seh_read(sys + L.map_keys, &keys, sizeof keys))
        return false;
    if (L.map_vals >= 0) seh_read(sys + L.map_vals, &vals, sizeof vals);
    v->count = count;
    v->capacity = cap;
    v->bits = reinterpret_cast<const uint64_t*>(bits);
    v->keys = reinterpret_cast<const uint64_t*>(keys);
    v->values = reinterpret_cast<const uint32_t*>(vals);
    return true;
}

bool render_of(uintptr_t fxc, uintptr_t* render) { return fxc && seh_read(fxc + L.fxc_render, render, sizeof *render) && *render; }

// FxController -> renderer -> VFX scene. 0 with vfx disabled (--disable-vfx) or on a read fault.
uintptr_t scene_of(uintptr_t fxc) {
    uintptr_t render = 0, holder = 0, scene = 0;
    if (!render_of(fxc, &render) || !seh_read(render + L.render_holder, &holder, sizeof holder) || !holder ||
        !seh_read(holder + L.holder_scene, &scene, sizeof scene))
        return 0;
    return scene;
}

uintptr_t sys_of_scene(uintptr_t scene) {
    uintptr_t sys = 0;
    if (!scene || !seh_read(scene + L.scene_sys, &sys, sizeof sys)) return 0;
    if (sys) g_sys.store(sys, std::memory_order_relaxed);
    return sys;
}

void guard_off(const char* why) {
    if (g_guard_on.exchange(false)) {
        g_play_on.store(false);
        KV_E("vfx: %s: the guard is off and kiln.vfx plays nothing for this session; the game runs as vanilla", why);
    }
}

// The first look at a filled map: does the layout hold what the signatures promised? Called once the world runs, when the
// enumeration has finished, so the count can't be moving.
void check_map(uintptr_t sys) {
    if (g_map_checked.load(std::memory_order_relaxed)) return;
    MapView v;
    if (!read_view(sys, &v)) {
        guard_off("the VFX system could not be read");
        g_map_checked.store(true);
        return;
    }
    if (!v.count) return;
    g_map_checked.store(true);
    bool ok = false;
    if (!seh_valid(&v, &ok) || !ok) guard_off("the VFX system's map does not read as expected (a game update?)");
}

// 1 known, 0 unknown, -1 not ready. -2: the read faulted, so the guard is off.
int guard_lookup(uintptr_t sys, const uint8_t* guid) {
    MapView v;
    int r = -1;
    if (!read_view(sys, &v) || !seh_find(&v, guid, &r)) {
        guard_off("reading the VFX system's map faulted");
        return -2;
    }
    return r;
}

// ---- hooks ----
void trace_create(const uint8_t* guid, const void* params) {
    if (g_trace_lines.fetch_add(1, std::memory_order_relaxed) >= kTraceLines) return;
    uint8_t g[16] = {}, block[0x44] = {};
    seh_read(reinterpret_cast<uintptr_t>(guid), g, 16);
    const bool has_block = params && seh_read(reinterpret_cast<uintptr_t>(params), block, sizeof block) && block[0x40] != 0;
    char text[40], data[33] = "";
    guid_text(g, text);
    if (has_block)
        for (int i = 0; i < 16; ++i) std::snprintf(data + i * 2, 3, "%02x", block[i]);
    void* frames[8] = {};
    const USHORT n = RtlCaptureStackBackTrace(1, 8, frames, nullptr);
    const uintptr_t exe = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    char from[160] = "";
    size_t at = 0;
    for (USHORT i = 0; i < n && at + 16 < sizeof from; ++i) {
        const uintptr_t a = reinterpret_cast<uintptr_t>(frames[i]);
        const bool in_exe = a > exe && a - exe < 0x10000000;  // the game's image; anything else is printed whole
        at += std::snprintf(from + at, sizeof from - at, "%s%s%llx", i ? " " : "", in_exe ? "+" : "",
                            static_cast<unsigned long long>(in_exe ? a - exe : a));
    }
    const uint64_t late = GetTickCount64() + g_trace_ms.load(std::memory_order_relaxed) - g_trace_until.load(std::memory_order_relaxed);
    KV_I("vfx: trace: %s created %s, %s%s, %llu ms after Kiln's last play, from %s", t_kiln_play ? "Kiln" : "the game", text,
         has_block ? "parameter block " : "the VFX's own defaults", data, static_cast<unsigned long long>(late), from);
}

void on_create_before(gf::vfx::createInstance::BeforeEvent& ev) {
    const auto* guid = static_cast<const uint8_t*>(ev.guid);
    if (g_trace_ms.load(std::memory_order_relaxed) && GetTickCount64() < g_trace_until.load(std::memory_order_relaxed))
        trace_create(guid, ev.params);
    if (g_guard_on.load(std::memory_order_relaxed)) {
        const uintptr_t sys = sys_of_scene(static_cast<uintptr_t>(ev.scene));
        const int r = sys ? guard_lookup(sys, guid) : -2;
        if (r == 0 || r == -1 || core_build_refuses(guid)) {  // -1: the system has no entries yet, and VfxResolve would abort just the same
            uint8_t g[16] = {};
            seh_read(reinterpret_cast<uintptr_t>(guid), g, 16);
            guard_refused(g, "VfxCreateInstance");
            if (ev.out) *static_cast<uint32_t*>(ev.out) = 0;
            ev.cancel(ev.out);
        }
    }
}

void on_fx_start_before(gf::vfx::fxStart::BeforeEvent& ev) {
    auto* entry = static_cast<uint8_t*>(ev.entry);
    if (g_guard_on.load(std::memory_order_relaxed) && entry && entry[0] == 1) {
        uint8_t* guid = entry + L.fx_guid;
        if (!zero16(guid)) {
            const uintptr_t sys = sys_of_scene(scene_of(static_cast<uintptr_t>(ev.fxController)));
            // not ready (-1): leave it; the create above refuses it and the FxController asks again next frame
            if (sys && (guard_lookup(sys, guid) == 0 || core_build_refuses(guid))) {
                guard_refused(guid, "FxStart");
                std::memset(guid, 0, 16);  // the game finishes an entry with an empty GUID at once
            }
        }
    }
}

void on_fx_update_before(gf::vfx::fxUpdate::BeforeEvent& ev) {
    const uintptr_t fxc = static_cast<uintptr_t>(ev.fxController);
    if (fxc) {
        const uintptr_t sys = sys_of_scene(scene_of(fxc));
        if (sys) check_map(sys);
        core_update(reinterpret_cast<void*>(fxc), ev.now);
    }
}

// ---- the Game interface ----
// The renderer owns the current scene. Never keep a resource pointer across a table lookup.
// Only the actual renderer callback (or the final world teardown) can write the pair.
const KilnHooksApi* g_distance_hooks = nullptr;
void KILN_CALL retire_distances(KilnOwner owner, void*) { core_culling_retire(owner); }
void before_instance_stage(gf::render::instanceStage::BeforeEvent& ev) {
    if (ev.scene) core_culling_frame(ev.scene);
}

uintptr_t seh_distance(uintptr_t sys, const MapView* v, const uint8_t* id, KilnVfxDistance* value) {
    __try {
        uintptr_t ptr = 0;
        if (L.slot_resource < 0 || L.slot_resource > 0xc0 - sizeof(uintptr_t) ||
            !resource_pointer(*v, id, sizeof *value, 0xc0, static_cast<uint32_t>(L.slot_resource),
                [sys](ResourceTable* t) { return read_table(sys, t); }, &seh_read, &ptr) ||
            !seh_read(ptr, value, sizeof *value)) return 0;
        return ptr;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

class RealGame final : public Game {
public:
    bool can_play() const override { return g_play_on.load(std::memory_order_relaxed); }
    bool has_guard() const override { return g_guard_on.load(std::memory_order_relaxed); }
    bool is_sim() const override { return false; }

    MapView map(void* fxc) override {
        MapView v;
        uintptr_t sys = fxc ? sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc))) : 0;
        if (!sys && !fxc) sys = g_sys.load(std::memory_order_relaxed);
        if (sys) read_view(sys, &v);
        return v;
    }

    int is_registered(void* fxc, const uint8_t guid[16]) override {
        uintptr_t sys = fxc ? sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc))) : 0;
        if (!sys && !fxc) sys = g_sys.load(std::memory_order_relaxed);
        if (!sys) return -1;
        const int r = guard_lookup(sys, guid);
        return r == -2 ? -1 : r;
    }

    bool vfx_lengths(void* fxc, const uint8_t guid[16], VfxLengths* out) override {
        const uintptr_t sys = sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc)));
        MapView v;
        return sys && L.sys_table >= 0 && read_view(sys, &v) && seh_lengths(sys, &v, guid, out);
    }

    bool vfx_params(void* fxc, const uint8_t guid[16], VfxParamLayout* out) override {
        const uintptr_t sys = sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc)));
        MapView v;
        return sys && L.sys_table >= 0 && read_view(sys, &v) && seh_params(sys, &v, guid, out);
    }

    bool read_resource(void* fxc, const uint8_t guid[16], void* out, size_t n) override {
        uintptr_t sys = fxc ? sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc))) : 0;
        if (!sys && !fxc) sys = g_sys.load(std::memory_order_relaxed);
        MapView v;
        return sys && L.sys_table >= 0 && read_view(sys, &v) && seh_resource(sys, &v, guid, out, n);
    }

    bool enable_culling() override {
        static std::mutex install;
        static bool installed = false;
        std::lock_guard lock(install);
        if (installed) return true;
        if (!g_distance_hooks || bytes_missing() || L.holder_scene < 0 || L.scene_sys < 0) return false;
        auto stage = gf::render::instanceStage::before(g_owner, &before_instance_stage, 0, 0, "vfx/draw distance");
        if (!stage) return false;
        stage.detach();
        installed = true;
        return true;
    }

    uintptr_t culling_slot(void* renderer, const uint8_t* id, KilnVfxDistance* value) override {
        uintptr_t sys = g_sys.load(std::memory_order_relaxed);
        if (renderer) {
            uintptr_t scene = 0;
            if (!seh_read(reinterpret_cast<uintptr_t>(renderer) + L.holder_scene, &scene, sizeof scene)) return 0;
            sys = sys_of_scene(scene);
        }
        MapView view;
        return sys && !bytes_missing() && read_view(sys, &view) ? seh_distance(sys, &view, id, value) : 0;
    }
    bool write_culling(uintptr_t where, const KilnVfxDistance& value) override {
        // The service holds one physical write for the whole stack. A withdrawing mod must not
        // revert a newer mod's hold, or try to write into an unloaded resource.
        return g_distance_hooks && g_distance_hooks->write_owned(g_owner, where, &value, sizeof value) == KILN_OK;
    }

    struct PlayGuard {
        bool prev;
        PlayGuard() noexcept : prev(t_kiln_play) { t_kiln_play = true; }
        ~PlayGuard() noexcept { t_kiln_play = prev; }
        PlayGuard(const PlayGuard&) = delete;
        PlayGuard& operator=(const PlayGuard&) = delete;
    };

    uint32_t play_at(const Frame& f, const uint8_t guid[16], const WorldTransform& t, const FxParams& p, const FxTiming& d) override {
        trace_window();
        PlayGuard guard;
        const auto r = gf::vfx::fxPlayAt::call(g_owner, reinterpret_cast<uint64_t>(f.fxc), f.now,
                                               const_cast<uint8_t*>(guid), const_cast<WorldTransform*>(&t),
                                               const_cast<FxParams*>(&p), const_cast<FxTiming*>(&d));
        if (!r.ok()) {
            fault("FxPlayAt");
            return 0;
        }
        return r.value;
    }

    uint32_t play_on(const Frame& f, const uint8_t guid[16], const FxAttach& a, const FxParams& p, const FxTiming& d) override {
        trace_window();
        PlayGuard guard;
        const auto r = gf::vfx::fxPlayAttached::call(g_owner, reinterpret_cast<uint64_t>(f.fxc), f.now,
                                                     const_cast<uint8_t*>(guid), const_cast<FxAttach*>(&a),
                                                     const_cast<FxParams*>(&p), const_cast<FxTiming*>(&d));
        if (!r.ok()) {
            fault("FxPlayAttached");
            return 0;
        }
        return r.value;
    }

    void stop(const Frame& f, uint32_t fx, bool immediate) override {
        const uintptr_t fxc = reinterpret_cast<uintptr_t>(f.fxc);
        uint8_t* entry = nullptr;
        if (immediate) {
            const auto lr = gf::vfx::fxLookup::call(g_owner, static_cast<uint64_t>(fxc + L.fxc_pool), fx);
            if (!lr.ok()) fault("FxLookup");
            else entry = static_cast<uint8_t*>(lr.value);
        }
        uint32_t h = fx;
        FxTiming fade{};
        if (!gf::vfx::fxStop::call(g_owner, static_cast<uint64_t>(fxc), &h, f.now, &fade).ok()) fault("FxStop");
        if (entry && !seh_finish_now(entry, f.now)) fault("writing the FX entry");
    }

    bool lookup(const Frame& f, uint32_t fx, uint32_t* instance) override {
        const auto r = gf::vfx::fxLookup::call(g_owner, reinterpret_cast<uint64_t>(f.fxc) + static_cast<uint64_t>(L.fxc_pool), fx);
        if (!r.ok()) {
            fault("FxLookup");
            return false;
        }
        auto* entry = static_cast<uint8_t*>(r.value);
        if (!entry) return false;
        uint32_t inst = 0;
        if (!seh_read(reinterpret_cast<uintptr_t>(entry) + L.fx_vfx_handle, &inst, sizeof inst)) {
            fault("reading the FX entry");
            return false;
        }
        *instance = inst;
        return true;
    }

    void set_param(const Frame& f, uint32_t instance, uint32_t hash, uint32_t type, const void* data, size_t size) override {
        const uintptr_t scene = scene_of(reinterpret_cast<uintptr_t>(f.fxc));
        ParamSpan s{data, size};
        if (scene && !gf::vfx::setParameter::call(g_owner, static_cast<uint64_t>(scene), instance, hash, type, &s).ok())
            fault("VfxSetParameter");
    }

    bool can_move() const override { return g_can_move && g_play_on.load(std::memory_order_relaxed); }

    void set_transform(const Frame& f, uint32_t instance, const WorldTransform& t) override {
        if (!g_can_move || !instance) return;
        const uintptr_t scene = scene_of(reinterpret_cast<uintptr_t>(f.fxc));
        if (scene && !gf::vfx::setTransform::call(g_owner, static_cast<uint64_t>(scene), instance,
                                                  const_cast<WorldTransform*>(&t)).ok())
            fault("VfxSetTransform");
    }

    bool entity_position(const Frame& f, uint32_t entity, KilnVec3* out) override {
        uintptr_t world = 0;
        if (!g_has_transform || !entity || !seh_read(reinterpret_cast<uintptr_t>(f.fxc) + L.fxc_world, &world, sizeof world) || !world)
            return false;
        const auto r = gf::world::getEntityTransform::call(g_owner, reinterpret_cast<void*>(world), entity);
        if (!r.ok() || !r.value) return false;
        int64_t p[3];
        if (!seh_read(reinterpret_cast<uintptr_t>(r.value), p, sizeof p)) return false;
        out->x = fixed_to_m(p[0]);
        out->y = fixed_to_m(p[1]);
        out->z = fixed_to_m(p[2]);
        return std::fabs(out->x) < 1e6 && std::fabs(out->y) < 1e6 && std::fabs(out->z) < 1e6;
    }

    // kiln.world's any-thread read: UNAVAILABLE where no server world runs, NOT_FOUND where it has no such entity.
    bool server_has(uint32_t entity) override {
        const auto* w = static_cast<const KilnWorldApi*>(
            g_api->service(KilnStr{KILN_WORLD_SERVICE, sizeof(KILN_WORLD_SERVICE) - 1}, KILN_WORLD_VERSION));
        if (!w || w->header.size < offsetof(KilnWorldApi, entity_open) + sizeof w->entity_open || !w->entity_open) return false;
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        return w->entity_open(g_owner, 1, KILN_WORLD_SERVER, 0, entity, &ref) == KILN_OK;
    }

    uint32_t create_direct(const Frame& f, const uint8_t guid[16]) override {
        uintptr_t render = 0;
        if (!render_of(reinterpret_cast<uintptr_t>(f.fxc), &render)) return 0;
        FxParams p{};
        WorldTransform t{};
        t.rot[3] = 1.f;
        t.scale[0] = t.scale[1] = t.scale[2] = 1.f;
        const auto r = gf::vfx::renderCreateVfx::call(g_owner, static_cast<uint64_t>(render),
                                                      const_cast<uint8_t*>(guid), &p, &t);
        if (!r.ok()) {
            fault("RenderCreateVfx");
            return 0;
        }
        return r.value;
    }

    bool may_hold() const override { return texpool::hold_textures(); }

    int64_t data_bytes(void* fxc, const uint8_t guid[16]) override {
        uint8_t head[datastore::kResourceHead];
        return read_resource(fxc, guid, head, sizeof head) ? int64_t{datastore::data_bytes(head, sizeof head)} : -1;
    }

    uint32_t hold_limit() const override { return datastore::hold_limit(); }

    // Plain reads of the store's allocator, the count of idle effects and the pending bits: never a game call, and none at all
    // while no mod brings effects.
    bool data_use(void* fxc, datastore::Use* out) override {
        if (!g_data_use) return false;
        datastore::Plan plan = datastore::current_plan();
        if (plan.need.mods.empty()) return false;
        const uintptr_t sys = sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc)));
        const auto reader = [](uintptr_t at, void* to, size_t n) { return seh_read(at, to, n); };
        datastore::Use use;
        if (!datastore::read_use(reader, sys, {L.data_store, L.idle_count, L.pending, L.pending_count, L.pending_bits}, &use)) return false;
        use.mods = std::move(plan.need.mods);
        *out = std::move(use);
        return true;
    }

    uint32_t data_missing(void* fxc, uint32_t index) override {
        const uintptr_t sys = sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc)));
        ResourceTable table{};
        uint32_t block = 0;
        uintptr_t resource = 0;
        uint8_t head[datastore::kResourceHead];
        if (!sys || L.slot_resource < 0 || !read_table(sys, &table) || !table.records || index >= table.capacity ||
            table.capacity > kMaxResourceRecords)
            return 0;
        const uintptr_t record = table.records + uint64_t{index} * 0xc0;
        if (!seh_read(record + datastore::kRecordBlock, &block, sizeof block) || block ||
            !seh_read(record + L.slot_resource, &resource, sizeof resource) || !resource || !seh_read(resource, head, sizeof head))
            return 0;
        return datastore::data_bytes(head, sizeof head);
    }

    int64_t data_index(void* fxc, const uint8_t guid[16]) override {
        const uintptr_t sys = sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc)));
        MapView v;
        uint32_t index = 0;
        return sys && read_view(sys, &v) && seh_index_of(&v, guid, &index) ? int64_t{index} : -1;
    }

    bool data_guid(void* fxc, uint32_t index, uint8_t out[16]) override {
        const uintptr_t sys = sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc)));
        MapView v;
        return sys && read_view(sys, &v) && seh_guid_of(&v, index, out);
    }

    void preload(const Frame& f, const uint8_t guid[16]) override {
        const uintptr_t sys = sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(f.fxc)));
        if (sys && !gf::vfx::resolve::call(g_owner, static_cast<uint64_t>(sys), const_cast<uint8_t*>(guid)).ok())
            fault("VfxResolve");
    }

    // The map's count and slots as the guard reads them, the count limit beside the count, the system's state byte: plain reads
    // under SEH, never a game call (VfxResolve would acquire). Only while the guard holds: its map check is what says the layout
    // is the expected one.
    bool registry(void* fxc, Registry* out) override {
        if (g_reg_missing || !g_guard_on.load(std::memory_order_relaxed)) return false;
        uintptr_t sys = fxc ? sys_of_scene(scene_of(reinterpret_cast<uintptr_t>(fxc))) : 0;

        MapView v;
        uint32_t limit = 0;
        uint8_t state = 0;
        if (!sys || !read_view(sys, &v) || !seh_read(sys + L.reg_map + L.reg_limit, &limit, sizeof limit) ||
            !seh_read(sys + L.init_state, &state, sizeof state))
            return false;
        if (!v.capacity || (v.capacity & (v.capacity - 1)) || v.capacity > (1u << 24) ||
            !limit || limit > v.capacity || v.count > v.capacity) return false;
        out->count = v.count;
        out->slots = v.capacity;
        out->limit = limit;
        out->init_state = state;
        return true;
    }

    const char* registry_missing() const override { return g_reg_missing; }

    bool usage(void* fxc, PoolUse* out, bool warn_on_miss) override {
        if (!g_can_count || !fxc) return false;
        const uintptr_t pool = reinterpret_cast<uintptr_t>(fxc) + L.fxc_pool;
        const uintptr_t scene = scene_of(reinterpret_cast<uintptr_t>(fxc));
        PoolRead r;
        const bool read =
            scene && seh_read(pool + L.pool_live, &r.live, sizeof r.live) && seh_read(pool + L.pool_chunks, &r.chunks, sizeof r.chunks) &&
            seh_read(pool + L.pool_chunk, &r.chunk, sizeof r.chunk) && seh_read(scene + L.inst_cap, &r.inst_cap, sizeof r.inst_cap) &&
            seh_read(scene + L.inst_live, &r.inst, sizeof r.inst) &&
            seh_read(scene + L.sim + L.sim_cap, &r.sim_cap, sizeof r.sim_cap) &&
            seh_read(scene + L.sim + L.sim_live, &r.sim, sizeof r.sim);
        if (read && pool_use(r, out)) return true;
        // said only when it stays so: a world that is still loading may miss a few updates
        if (warn_on_miss) {
            if (!read)
                KV_W("vfx: the game's effect pools could not be read (scene 0x%llx): Vfx.Usage answers nothing", static_cast<unsigned long long>(scene));
            else
                KV_W("vfx: the game's effect pools do not look as expected (effects %llu of %llu x %llu, instances %u of %llu, simulating %u of "
                     "%llu): Vfx.Usage answers nothing",
                     static_cast<unsigned long long>(r.live), static_cast<unsigned long long>(r.chunks), static_cast<unsigned long long>(r.chunk),
                     r.inst, static_cast<unsigned long long>(r.inst_cap), r.sim, static_cast<unsigned long long>(r.sim_cap));
        }
        return false;
    }

    const char* bytes_missing() const override {
        if (L.sys_table < 0 || L.slot_resource < 0 || L.map_vals < 0 || L.table_capacity < 0)
            return "the constants vfx/sys.vfx_table, vfx/vfx_slot.resource vfx/map.vals and caps/vfx.table_capacity_offset did not resolve on this game build";
        return nullptr;
    }

private:
    static void trace_window() {
        if (const uint64_t ms = g_trace_ms.load(std::memory_order_relaxed)) g_trace_until.store(GetTickCount64() + ms, std::memory_order_relaxed);
    }
    static void fault(const char* what) {
        g_play_on.store(false);
        KV_E("vfx: %s faulted: kiln.vfx plays nothing more this session (the guard stays on)", what);
    }
};

RealGame g_real;

}  // namespace

void real_game_trace(double seconds) {
    const uint64_t ms = seconds > 0 ? static_cast<uint64_t>(std::min(seconds, 60.0) * 1000) : 0;
    g_trace_ms.store(ms);
    if (ms) KV_I("vfx: trace on (kiln/config/vfx.json): every VFX the game creates within %.1f s of a play from Kiln is logged, %d lines at most", ms / 1000.0, kTraceLines);
}

Game* real_game(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    const auto* hooks = static_cast<const KilnHooksApi*>(api->service(
        KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 2));
    KilnHandle observer = 0;
    if (hooks && hooks->header.size >= offsetof(KilnHooksApi, write_owned) + sizeof(void*) &&
        hooks->write_owned && hooks->subscribe_owner_retiring &&
        hooks->subscribe_owner_retiring(owner, &retire_distances, nullptr, &observer) == KILN_OK)
        g_distance_hooks = hooks;
    gf::bind_from(api);
    if (!feat("vfx.guard")) {
        KV_W("vfx: the guard's signatures did not resolve on this game build (sigdb client.d/vfx.json): kiln.vfx is off, mods play nothing");
        return nullptr;
    }
    if (!gf::vfx::createInstance::is_resolved() || !gf::vfx::resolve::is_resolved() || !cst("vfx/scene.sys", &L.scene_sys) ||
        !cst("vfx/map.count", &L.map_count) || !cst("vfx/map.cap", &L.map_cap) || !cst("vfx/map.bits", &L.map_bits) ||
        !cst("vfx/map.keys", &L.map_keys)) {
        KV_W("vfx: a guard symbol is missing although vfx.guard is on: kiln.vfx is off, mods play nothing");
        return nullptr;
    }
    if (!cst("caps/vfx.table_capacity_offset", &L.table_capacity) || L.table_capacity <= 0 || L.table_capacity > 0x100000)
        L.table_capacity = -1;
    // the resource budget's reads (package 17a S2): the count limit the game enforces is the u32 right before the map's count
    // (find-slot compares [map+0x54] with [map+0x50]), and VfxInitResources' state byte. A layout that says otherwise is not read.
    int64_t reg_map = -1, reg_limit = -1, init_state = -1;
    if (!cst("caps/vfx.map", &reg_map))
        g_reg_missing = "constant caps/vfx.map did not resolve on this game build (sigdb client.d/vfx.json)";
    else if (!cst("caps/vfx.map_limit_relative", &reg_limit))
        g_reg_missing = "constant caps/vfx.map_limit_relative did not resolve on this game build (sigdb client.d/vfx.json)";
    else if (!cst("caps/vfx.init_state", &init_state))
        g_reg_missing = "constant caps/vfx.init_state did not resolve on this game build (sigdb client.d/vfx.json)";
    else if (reg_map + reg_limit + 4 != L.map_count || reg_map <= 0 || reg_limit <= 0 || init_state <= 0)
        g_reg_missing = "the VFX map's count limit (caps/vfx.map + caps/vfx.map_limit_relative) is not next to its count (vfx/map.count) on "
                        "this game build";
    else {
        L.reg_map = reg_map, L.reg_limit = reg_limit, L.init_state = init_state;
        g_reg_missing = nullptr;
    }
    if (g_reg_missing) KV_W("vfx: the resource budget cannot read the game's VFX table: %s", g_reg_missing);
    auto create_sub = gf::vfx::createInstance::before(owner, &on_create_before, 0, 0, "vfx/CreateInstance");
    if (!create_sub) {
        KV_W("vfx: could not hook VfxCreateInstance: kiln.vfx is off, mods play nothing");
        return nullptr;
    }
    create_sub.detach();
    g_guard_on.store(true);

    const bool play = feat("vfx.play") && gf::vfx::fxStart::is_resolved() && gf::vfx::fxUpdate::is_resolved() &&
                      gf::vfx::fxPlayAt::is_resolved() && gf::vfx::fxPlayAttached::is_resolved() &&
                      gf::vfx::fxStop::is_resolved() && gf::vfx::fxLookup::is_resolved() &&
                      gf::vfx::setParameter::is_resolved() && gf::vfx::renderCreateVfx::is_resolved() &&
                      cst("vfx/render.holder", &L.render_holder) && cst("vfx/holder.scene", &L.holder_scene) &&
                      cst("vfx/fxc.render", &L.fxc_render) && cst("vfx/fxc.world", &L.fxc_world) && cst("vfx/fxc.pool", &L.fxc_pool) &&
                      cst("vfx/fx.guid", &L.fx_guid) && cst("vfx/fx.vfx_handle", &L.fx_vfx_handle) && cst("vfx/fx.has_end", &L.fx_has_end) &&
                      cst("vfx/fx.end_time", &L.fx_end_time) && cst("vfx/fx.has_finish", &L.fx_has_finish) &&
                      cst("vfx/fx.finish_time", &L.fx_finish_time) && cst("vfx/map.vals", &L.map_vals) &&
                      cst("vfx/sys.vfx_table", &L.sys_table) && cst("vfx/vfx_slot.resource", &L.slot_resource) &&
                      cst("vfx/res.kill_time", &L.res.kill) && cst("vfx/res.params", &L.res.params) &&
                      cst("vfx/res.defaults", &L.res.defaults);
    if (!play) {
        KV_W("vfx: feature vfx.play is off on this game build (sigdb client.d/vfx.json): the guard runs, mods play nothing");
        return &g_real;
    }
    // moving a live instance has its own feature: without it only Vfx.Move is off (capability vfx.move)
    g_can_move = feat("vfx.move") && gf::vfx::setTransform::is_resolved();
    if (!g_can_move) KV_W("vfx: feature vfx.move is off on this game build (sigdb client.d/vfx.json): effects play, Vfx.Move answers Unavailable");
    g_can_count = feat("vfx.usage") && cst("vfx/pool.live", &L.pool_live) &&
                  cst("vfx/pool.chunks", &L.pool_chunks) && cst("vfx/pool.chunk_capacity", &L.pool_chunk) &&
                  cst("vfx/scene.instance_capacity", &L.inst_cap) && cst("vfx/scene.instance_live", &L.inst_live) &&
                  cst("vfx/scene.sim", &L.sim) && cst("vfx/sim.capacity", &L.sim_cap) && cst("vfx/sim.live", &L.sim_live);
    if (!g_can_count) KV_W("vfx: feature vfx.usage is off on this game build (sigdb client.d/vfx.json): Vfx.Usage answers nothing");
    // without it the store still grows; only the lines "ready", "in use" and "not ready" are missing (data_store_hook.cpp says so)
    g_data_use = feat("vfx.data_use") && cst("vfx/sys.data_store", &L.data_store) && cst("vfx/sys.idle_count", &L.idle_count) &&
                 cst("caps/vfx.pending", &L.pending) && cst("caps/vfx.pending_bits", &L.pending_bits) && L.pending_bits > 0;
    if (!cst("caps/vfx.pending_count", &L.pending_count) || L.pending_count > 0x100000) L.pending_count = -1;  // then the stock number
    g_has_transform = gf::world::getEntityTransform::is_resolved();
    if (!g_has_transform) KV_W("vfx: GetEntityTransform missing: effects on an entity won't start");
    auto start_sub = gf::vfx::fxStart::before(owner, &on_fx_start_before, 0, 0, "vfx/FxStart");
    auto update_sub = gf::vfx::fxUpdate::before(owner, &on_fx_update_before, 0, 0, "vfx/FxUpdate");
    if (!start_sub || !update_sub) {
        KV_W("vfx: could not hook the FxController: the guard runs, mods play nothing");
        return &g_real;
    }
    start_sub.detach();
    update_sub.detach();
    g_play_on.store(true);
    return &g_real;
}

}  // namespace kvx
