// SPDX-License-Identifier: MIT
// gate: binder vfx (kiln.vfx raises the VFX resource table's size through kiln.hooks and reads it back; expand.h)
// gate: raw-function mid hook on caps/VfxInitResources reads the table the game just built, only where it is not the stock one; nothing is called
#include "expand_runtime.h"

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>

#include "../../core/src/hooks_protect_internal.h"
#include "core.h"  // KV_I / KV_W
#include "expand.h"
#include "kiln_hook.hpp"
#include "services/kiln_assets.h"
#include "services/kiln_assets_vfx.h"
#include "services/kiln_caps.h"

namespace kvx::expansion {
namespace {

constexpr char kRow[] = "vfx.expanded_room", kFeature[] = "caps.vfx.expansion_sites",
               kQualified[] = "qualified/caps.vfx.expansion_sites", kInit[] = "caps/VfxInitResources";

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

template <class T>
const T* service(const KilnApi* api, const char* name, uint32_t version, size_t size) {
    const auto* t = static_cast<const T*>(api->service(ks(name), version));
    return t && t->header.size >= size ? t : nullptr;
}

std::mutex g_mu;  // everything below, but the atomics
Start g_start;
bool g_started = false, g_written = false, g_registered = false;
bool g_told = false;     // kiln.assets says when the game's resources start
bool g_reading = false;  // the read at VfxInitResources is installed
uintptr_t g_init = 0;    // VfxInitResources; 0: the table cannot be read on this game build
Handles g_handles{};
Fields g_fields{};
std::string g_off;  // why this process cannot have the larger table; empty: it can
uint32_t g_off_reason = 0;
uint32_t g_live = 0, g_game = 0;  // the last live reading and the game's own VFX; 0: not known
kiln::MidHook2 g_hook;
std::atomic<bool> g_resources{false};  // the game's resources are starting: from then on nothing is written or undone
std::atomic<uintptr_t> g_read{0};      // the VFX system at state 0 whose table was read
std::atomic<const KilnHooksApi*> g_hooks{nullptr};
std::atomic<uintptr_t> g_state_offset{0};

// The game's code and memory through kiln.hooks. The writes go through kiln.internal.hooks patch_code where it is there, so
// kiln.hooks records them as Kiln's own change.
class HookCode final : public Code {
public:
    explicit HookCode(const Start& s)
        : api_(s.api), owner_(s.owner), hooks_(kiln::hooks_v2(s.api)),
          own_(service<KilnHooksInternalApi>(s.api, KILN_HOOKS_INTERNAL_SERVICE, 2,
                                             offsetof(KilnHooksInternalApi, unpatch_code) + sizeof(void*))) {
        if (own_ && (!own_->patch_code || !own_->unpatch_code)) own_ = nullptr;
    }
    bool symbol(const char* name, uintptr_t* out) override { return api_->symbol(ks(name), out) == KILN_OK && *out; }
    bool constant(const char* name, int64_t* out) override { return api_->constant(ks(name), out) == KILN_OK; }
    bool read(uintptr_t at, void* out, size_t n) override { return hooks_ && hooks_->read(at, out, n) == KILN_OK; }
    bool patch(uintptr_t at, const void* bytes, size_t n, KilnHandle* out) override {
        if (own_) return own_->patch_code(owner_, at, bytes, n, out) == KILN_OK;
        return hooks_ && hooks_->patch(owner_, at, bytes, n, out) == KILN_OK;
    }
    bool unpatch(KilnHandle h) override {
        if (own_) return own_->unpatch_code(h) == KILN_OK;
        return hooks_ && hooks_->unpatch(h) == KILN_OK;
    }
    bool write(uintptr_t at, const void* bytes, size_t n) override { return hooks_ && hooks_->write(at, bytes, n) == KILN_OK; }

private:
    const KilnApi* api_;
    KilnOwner owner_;
    const KilnHooksApi* hooks_;
    const KilnHooksInternalApi* own_;
};

void report_row_locked() {
    const auto* caps = service<KilnCapsApi>(g_start.api, KILN_CAPS_SERVICE, 1, offsetof(KilnCapsApi, report) + sizeof(void*));
    if (!caps || !caps->report) return;
    const uint32_t now = g_live ? g_live : g_written ? kExpandedResources : kStockResources;
    const uint32_t next = g_off.empty() ? kExpandedResources : kStockResources;
    std::string text = g_off.empty() ? std::string() : g_off + ": ";
    text += "this start's effect table holds " + std::to_string(now) + ", the next start can hold " + std::to_string(next);
    caps->report(g_start.owner, ks(kRow), g_off.empty() ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 g_off.empty() ? static_cast<uint32_t>(KILN_CAP_REASON_NONE) : g_off_reason, KilnStr{text.data(), text.size()});
}

// The first reason stays.
void off_locked(uint32_t reason, std::string why) {
    if (!g_off.empty()) return;
    g_off = std::move(why);
    g_off_reason = reason;
    KV_I("vfx: the larger effect table is off: %s", g_off.c_str());  // the counts follow with the table's reading
}

void log_read_locked(uint32_t limit) {
    const uint32_t mods = limit > g_game ? limit - g_game : 0;
    if (!g_game)
        KV_I("vfx: the game's effect table holds %u%s", limit, g_written ? " (2048 without Kiln)" : "");
    else if (!g_off.empty())
        KV_I("vfx: the larger effect table is off: %s; room for %u mod effects", g_off.c_str(), mods);
    else if (g_written)
        KV_I("vfx: the game's effect table holds %u (2048 without Kiln): %u the game's, %u for mods", limit, g_game, mods);
    else
        KV_I("vfx: the game's effect table holds %u: %u the game's, %u for mods (Kiln makes it 4096 when mods need more)", limit, g_game,
             mods);
}

// The read of the table the game is about to fill, once. It stays in for the process: a renderer made again has a table of its own, and
// kiln.hooks leaves the jump in the game's code also when the hook is taken out. false: it cannot be installed, and `off` says why.
bool install_read_locked();

// One renderer's table, at state 0: before the game lists a single VFX into it.
void read_live(uintptr_t sys) {
    Start s;
    uint32_t limit = 0;
    bool failed = false;
    {
        std::lock_guard lock(g_mu);
        s = g_start;
        HookCode code(s);
        limit = live_limit(read_table(code, sys, g_fields));
        if (limit > kStockResources) limit = std::max(kStockResources, std::min(limit, code_records(code)));
        // For tests: a smaller table than the game has, never a larger one.
        if (const char* env = std::getenv("KILN_VFX_TEST_LIVE_LIMIT"))
            if (const unsigned long n = std::strtoul(env, nullptr, 10); n && n < limit) limit = static_cast<uint32_t>(n);
        g_live = limit;
        failed = g_written && limit < kExpandedResources;
        if (failed)
            off_locked(KILN_CAP_REASON_FAULTED, "Kiln wrote a table of 4096, but the game's holds " + std::to_string(limit));
        log_read_locked(limit);
        report_row_locked();
    }
    if (const auto* assets = service<KilnAssetsVfxApi>(s.api, KILN_ASSETS_VFX_SERVICE, 1,
                                                        offsetof(KilnAssetsVfxApi, set_live_capacity) + sizeof(void*));
        assets && assets->set_live_capacity)
        assets->set_live_capacity(s.owner, limit);
    if (s.table_read) s.table_read(limit, failed);
}

// The entry of VfxInitResources, which the game calls every frame with the VFX system in rcx: state 0 is a system whose
// table is built and still empty. Every other state returns at once. A state that cannot be read counts as 0: the reading
// then answers the stock number, and what does not fit it is left out with a line instead of in silence.
void on_init(KilnRegisters& r) {
    g_resources.store(true, std::memory_order_relaxed);
    const KilnHooksApi* hooks = g_hooks.load(std::memory_order_acquire);
    const uintptr_t offset = g_state_offset.load(std::memory_order_relaxed);
    const uintptr_t sys = r.rcx;
    if (!hooks || !offset || !sys) return;
    uint8_t state = 0;
    if (hooks->read(sys + offset, &state, sizeof state) != KILN_OK) state = 0;
    if (state != 0) {  // this system is past its listing: a later one at the same address is read again
        uintptr_t was = sys;
        if (g_read.load(std::memory_order_relaxed) == sys) g_read.compare_exchange_strong(was, 0);
        return;
    }
    if (g_read.exchange(sys) == sys) return;
    read_live(sys);
}

bool install_read_locked() {
    if (g_reading) return true;
    if (!g_init) return false;
    if (!g_hook.install<KilnRegisters>(g_start.api, g_start.owner, g_init, &on_init, "vfx/InitResources")) {
        KV_W("vfx: could not hook VfxInitResources: %s", g_hook.error());
        off_locked(KILN_CAP_REASON_FAULTED, "the read of the game's VFX table could not be installed");
        return false;
    }
    return g_reading = true;
}

// The game's resources start, once, on the game's thread and before the game makes its VFX system. Nothing is written from now on. The
// table is the game's own unless Kiln wrote it (then its read is in) or its code was changed by somebody else, maybe only after start().
void KILN_CALL on_resources(void*) {
    std::lock_guard lock(g_mu);
    if (g_resources.exchange(true)) return;
    HookCode code(g_start);
    if (!g_reading && code_changed(code)) {
        install_read_locked();
        report_row_locked();
    }
    if (!g_reading) log_read_locked(kStockResources);  // else the read says it
}
uint32_t KILN_CALL on_room(void*, uint32_t need) { return room_for(need); }

// Has kiln.assets call on_resources; again and again until its service is there. Without g_mu: it answers at once when they started.
bool watch_resources() {
    const KilnApi* api = nullptr;
    {
        std::lock_guard lock(g_mu);
        if (!g_started || g_told) return g_told;
        api = g_start.api;
    }
    const auto* assets = service<KilnAssetsApi>(api, KILN_ASSETS_SERVICE, 1, offsetof(KilnAssetsApi, when_resources_ready) + sizeof(void*));
    if (!assets || !assets->when_resources_ready || assets->when_resources_ready(&on_resources, nullptr) != KILN_OK) return false;
    std::lock_guard lock(g_mu);
    return g_told = true;
}

uint32_t room_for_locked(uint32_t need) {
    if (!g_started || !g_off.empty()) return kStockResources;
    if (g_written) return kExpandedResources;
    if (need <= kStockResources) return kStockResources;
    const bool late = g_resources.load();
    if (!late && !g_told) {
        KV_W("vfx: %u effects are wanted, but kiln.assets cannot say when the game's resources start: the table stays at 2048", need);
        return kStockResources;
    }
    // The read first: a larger table nobody looks at is not written.
    if (!late && !install_read_locked()) {
        report_row_locked();
        return kStockResources;
    }
    HookCode code(g_start);
    const Result r = apply(code, late, g_handles);
    switch (r.status) {
        case Status::installed:
            g_written = true;
            KV_I("vfx: the mods of this start need room for %u effects in all: the game's table is made for 4096", need);
            report_row_locked();
            return kExpandedResources;
        case Status::late:  // only this start: the next one can write it
            KV_W("vfx: %u effects are wanted after the game's resources started: the table stays at 2048 until the next start", need);
            return kStockResources;
        case Status::differs:
            off_locked(KILN_CAP_REASON_FAULTED, std::string("the game's ") + r.what + " is not the stock value (changed by another loader?)");
            break;
        case Status::write:
            off_locked(KILN_CAP_REASON_FAULTED, std::string("the game's ") + r.what + " could not be written");
            break;
        case Status::restore:
            off_locked(KILN_CAP_REASON_FAULTED, std::string("the game's ") + r.what + " could not be written, and not all of it undone");
            break;
    }
    report_row_locked();
    return kStockResources;
}

}  // namespace

void start(const Start& s) {
    {
        std::lock_guard lock(g_mu);
        if (g_started || !s.api) return;
        g_start = s;
        g_started = true;
        const auto* caps = service<KilnCapsApi>(s.api, KILN_CAPS_SERVICE, 1, offsetof(KilnCapsApi, report) + sizeof(void*));
        if (!s.enabled)
            off_locked(KILN_CAP_REASON_POLICY, "\"expandedRoom\" is false in kiln/config/vfx.json");
        else if (caps && kiln_caps_held(caps, ks(kRow)))
            off_locked(KILN_CAP_REASON_POLICY, "held by the client gate");
        else if (!s.api->feature(ks(kFeature)))
            off_locked(KILN_CAP_REASON_SYMBOL_MISSING,
                       "the places of the VFX table did not resolve on this game build (sigdb client.d/vfx.json)");
        else if (!s.api->feature(ks(kQualified)))
            off_locked(KILN_CAP_REASON_POLICY, "the larger table is not checked on this game build yet");
        else if (!s.guard_on || !s.guard_on())
            off_locked(KILN_CAP_REASON_FAULTED, "the VFX guard is off");

        // Where the table can be read on this build. The read goes in with the larger table, and here only for a table that is not the
        // game's own (another loader's table is a fact, also when nothing is enlarged).
        HookCode code(s);
        uintptr_t init = 0;
        int64_t state = 0;
        if (!code.symbol(kInit, &init) || !read_fields(code, &g_fields) || !code.constant("caps/vfx.init_state", &state) || state <= 0 ||
            state > 0x100000) {
            off_locked(KILN_CAP_REASON_SYMBOL_MISSING, "the game's VFX table cannot be read on this game build (sigdb client.d/vfx.json)");
        } else {
            g_hooks.store(kiln::hooks_v2(s.api), std::memory_order_release);
            g_state_offset.store(static_cast<uintptr_t>(state), std::memory_order_relaxed);
            g_init = init;
            if (code_changed(code)) install_read_locked();
        }
        report_row_locked();
    }
    register_room_request();
}

bool register_room_request() {
    watch_resources();
    std::lock_guard lock(g_mu);
    if (!g_started) return false;
    if (g_registered) return true;
    const auto* assets = service<KilnAssetsVfxApi>(g_start.api, KILN_ASSETS_VFX_SERVICE, 1,
                                                   offsetof(KilnAssetsVfxApi, set_room_request) + sizeof(void*));
    g_registered = assets && assets->set_room_request && assets->set_room_request(g_start.owner, &on_room, nullptr) == KILN_OK;
    return g_registered;
}

uint32_t room_for(uint32_t need) {
    watch_resources();
    uint32_t room = 0;
    void (*table_read)(uint32_t, bool) = nullptr;
    {
        std::lock_guard lock(g_mu);
        const bool possible = g_off.empty();
        room = room_for_locked(need);
        if (possible && !g_off.empty()) table_read = g_start.table_read;  // asked for after the build, too: the budget counts on it
    }
    if (table_read) table_read(0, true);
    return room;
}

uint32_t growable() {
    std::lock_guard lock(g_mu);
    return g_started && g_off.empty() ? kExpandedResources : 0;
}

uint32_t places() {
    std::lock_guard lock(g_mu);
    if (!g_started) return kStockResources;
    HookCode code(g_start);
    if (const uint32_t made = code_places(code)) return std::clamp(made, kStockResources, kExpandedResources);
    return g_written ? kExpandedResources : kStockResources;
}

void note_game(uint32_t game_vfx) {
    std::lock_guard lock(g_mu);
    g_game = game_vfx;
}

#ifdef KILN_VFX_EXPAND_TEST
void reset_for_test() {
    std::lock_guard lock(g_mu);
    g_start = {};
    g_started = g_written = g_registered = g_told = g_reading = false;
    g_init = 0;
    g_handles = {};
    g_fields = {};
    g_off.clear();
    g_off_reason = g_live = g_game = 0;
    g_hook = {};
    g_resources = false;
    g_read = 0;
    g_hooks = nullptr;
    g_state_offset = 0;
}
#endif

}  // namespace kvx::expansion
