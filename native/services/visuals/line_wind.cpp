// SPDX-License-Identifier: MIT
// gate: binder visuals (the breeze on swinging lines: AFTER the game's update of a model's lines, the game's own setter gives a marked line its air speed)
// gate: raw-function visuals.chainWindQueued and visuals.chainWindDirect are called by address: they run for each line of each frame on the threads of the game's pose job, where the game itself calls their twins for gravity
// The game's side of line_wind_core.h, client only. The game's per-model update of its swinging lines (visuals.chainUpdate, on the pose job's
// threads, before the lines are simulated) works out the breeze and drops it; the setter for a line's air speed has no caller. After the update Kiln
// makes that call for the lines a mod gave a wind.
//
// Nothing is hooked, asked or said before kiln.assets has seen a model with such a line. From then on the hook stays until the game closes: a mod's
// model may be drawn long after the mod was unloaded or reloaded. What the hook reads is set once before it goes in.
#include "line_wind.h"

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <utility>

#include "../assets/kiln_assets_internal.h"
#include "game_functions/visuals.g.h"
#include "line_wind_core.h"

namespace gf = kiln::gate::functions;

namespace klw {
namespace {

constexpr char kCap[] = "visuals.line_wind";

using QueuedFn = void (*)(void* queue, uint32_t id, const float* air);
using DirectFn = void (*)(void* pool, uint32_t index, const float* air);

struct Game {
    Layout at;
    Breeze breeze;
    QueuedFn queued = nullptr;
    DirectFn direct = nullptr;
};

const KilnApi* g_api = nullptr;
const KilnCapsApi* g_caps = nullptr;
const KilnAssetsInternalApi* g_assets = nullptr;
KilnOwner g_owner = 0;
// For as long as the process runs: a thread of the game may still be in the hook while static objects are destroyed.
Game& g_game = *new Game();

struct State {
    const char* off = "not started";  // fixed before the assets listener goes in
    std::atomic<bool> told{false};
    std::atomic<bool> stopped{false};
    std::mutex mu;  // only for handing over the subscription, never held across a call out
    gf::Subscription hook;
};
State& g_state = *new State();

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

void logf(int level, const char* fmt, ...) {
    char buf[384];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0 && g_api && g_api->log)
        g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n) < sizeof buf ? static_cast<size_t>(n) : sizeof buf - 1});
}

void report(uint32_t state, uint32_t reason, const char* text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(kCap), state, reason, ks(text));
}

bool cst(const char* name, uint32_t* out) {
    int64_t v = -1;
    if (!g_api->constant || g_api->constant(ks(name), &v) != KILN_OK || v < 0 || v > INT32_MAX) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

bool find_layout(Layout* l) {
    return cst("models/data.chain", &l->model_chain) && cst("models/chain.lines", &l->chain_lines) && cst("models/chain.line_bytes", &l->line_bytes) &&
           cst("models/inst.lines", &l->inst_lines) && cst("models/inst.line_count", &l->inst_count) &&
           cst("models/inst.line_record_bytes", &l->record_bytes) && cst("visuals/inst.transform", &l->inst_place) &&
           cst("models/render.time", &l->ctx_time) && cst("models/render.line_queue", &l->ctx_queue) && cst("models/render.line_pool", &l->ctx_pool) &&
           cst("models/line_queue.pool", &l->queue_pool) && cst("models/line_queue.room", &l->queue_room) &&
           cst("models/line_queue.slots", &l->queue_slots) && cst("models/pool.room", &l->pool_room) && cst("models/pool.blocks", &l->pool_blocks) &&
           l->queue_room && l->queue_room <= UINT16_MAX && l->record_bytes >= sizeof(uint32_t) &&
           l->line_bytes >= kiln::line_wind::kMarkAt + sizeof kiln::line_wind::kMark;
}

// The Gate catches a fault in here, switches the hook off and says so through on_fault().
void on_update(gf::visuals::chainUpdate::AfterEvent& e) {
    if (e.cancelled() || e.unwinding()) return;
    blow(g_game.at, g_game.breeze, e.render, e.instance, e.model, g_game.queued, g_game.direct);
}

void KILN_CALL on_fault(KilnHandle, void*) {
    if (g_state.stopped) return;
    logf(KILN_LOG_WARN, "visuals: the wind on swinging lines faulted and is off until the game starts again: they hang as if they had none");
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the hook on the game's update of swinging lines faulted");
}

// Exit can race either call. If it wins, the local subscription comes back out after dropping the lock.
const char* put_in() {
    float to[3] = {};
    if (!gf::visuals::breezeDirection::call_unhooked(g_owner, to).ok() || !g_game.breeze.set(to[0], to[1], to[2]))
        return "the game's breeze has no direction";
    if (g_state.stopped) return nullptr;
    auto hook = gf::visuals::chainUpdate::after<&on_update>(g_owner, 0, 0, kCap, [](KilnHandle h) { on_fault(h, nullptr); });
    if (!hook) return "the Gate refused the hook on the game's update of swinging lines";
    const std::lock_guard lock(g_state.mu);
    if (!g_state.stopped) g_state.hook = std::move(hook);
    return nullptr;
}

// kiln.assets, once: a mod registered a model with a line that has a wind. Any thread, none of its locks held.
void KILN_CALL on_windy_model(void*) {
    if (g_state.told.exchange(true) || g_state.stopped) return;
    const char* off = g_state.off;
    if (!off) {
        off = put_in();
        if (g_state.stopped) return;
        if (off) report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, off);
    }
    if (off) logf(KILN_LOG_WARN, "visuals: a mod's model asks for wind on its swinging lines, and there is none here: %s. They hang as if they had none", off);
    else logf(KILN_LOG_INFO, "visuals: wind on the swinging lines of mods' models");
}

}  // namespace

void wind_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

void wind_ready(const KilnCapsApi* caps) {
    g_caps = caps;
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER)
        return report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only");
    uint32_t reason = KILN_CAP_REASON_NONE;
    const char* off = nullptr;
    if (caps && kiln_caps_held(caps, ks(kCap))) {
        reason = KILN_CAP_REASON_POLICY, off = "held by the client gate";
    } else if (!g_api->feature || !g_api->feature(ks(kCap)) || !gf::visuals::chainUpdate::is_resolved() || !gf::visuals::chainWindQueued::is_resolved() ||
               !gf::visuals::chainWindDirect::is_resolved() || !gf::visuals::breezeDirection::is_resolved() || !find_layout(&g_game.at)) {
        reason = KILN_CAP_REASON_SYMBOL_MISSING, off = "Kiln does not know this game build's swinging lines";
    } else {
        g_game.queued = reinterpret_cast<QueuedFn>(gf::visuals::chainWindQueued::address());
        g_game.direct = reinterpret_cast<DirectFn>(gf::visuals::chainWindDirect::address());
        if (!g_game.queued || !g_game.direct)
            reason = KILN_CAP_REASON_SYMBOL_MISSING, off = "a swinging line wind setter is missing";
    }
    g_assets = static_cast<const KilnAssetsInternalApi*>(g_api->service(ks(KILN_ASSETS_INTERNAL_SERVICE), KILN_ASSETS_INTERNAL_VERSION));
    if (g_assets && (g_assets->header.size < offsetof(KilnAssetsInternalApi, on_windy_model) + sizeof(void*) || !g_assets->on_windy_model)) g_assets = nullptr;
    if (!off && !g_assets) reason = KILN_CAP_REASON_SERVICE_MISSING, off = "kiln.assets is missing";
    g_state.off = off;
    report(off ? KILN_CAP_UNAVAILABLE : KILN_CAP_AVAILABLE, reason, off ? off : "");
    if (g_assets) g_assets->on_windy_model(&on_windy_model, nullptr);  // now, when there is one already
}

void wind_unload() {
    if (g_state.stopped.exchange(true)) return;
    if (g_assets) g_assets->on_windy_model(nullptr, nullptr);
    g_assets = nullptr;
    gf::Subscription hook;
    const std::lock_guard lock(g_state.mu);
    hook = std::move(g_state.hook);
}

}  // namespace klw
