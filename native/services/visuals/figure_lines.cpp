// SPDX-License-Identifier: MIT
// gate: binder visuals (one byte in each of seven functions of the game's store of swinging lines, and one byte of the
// settings of the figure's scene, changed through kiln.internal.hooks v2 patch_code and read under SEH)
// gate: raw-function reads the sigdb addresses of the eight bytes (models/Chain*Guard, models/FigureLineBlocks) and hooks
// models/Chain2Init to count lines without a place; nothing of the game is called
//
// The game side of figure_lines_core.h: the sigdb names, the code tables, the capability row and the log. Every change is
// one byte of an instruction, so a thread that runs the code meanwhile runs the old one or the new one, both whole.
//
// The bytes stay changed until the process ends. Put back while the figure wears a line without a place, the game would
// write past its pool as it takes the line out, and it takes them all out when it closes.
//
// The hook is there for one line in kiln.log: models/Chain2Init runs once for each drawn model with lines, when the model
// appears. It goes in only when a mod (or Kiln for one) has registered a file: the game's own figure stays below 32.
#include "figure_lines.h"

#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>

#include "../../core/src/hooks_protect_internal.h"
#include "../assets/kiln_assets_internal.h"
#include "figure_lines_core.h"
#include "kiln_hook.hpp"
#include "seh.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"

namespace kfl {
namespace {

constexpr char kRow[] = "visuals.figure_lines";

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnHooksInternalApi* g_writer = nullptr;
const KilnHooksApi* g_hooks = nullptr;
Patcher& g_patcher = *new Patcher;
Offsets g_off;
bool g_on = false;  // the guards are in

using InitFn = uint8_t(__fastcall*)(void* scene, void* model);
void* g_init_orig = nullptr;
KilnHandle g_init_hook = 0;
std::atomic<bool> g_said{false};

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

void logf(int level, const char* fmt, ...) {
    char buf[640];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n) < sizeof buf ? static_cast<size_t>(n) : sizeof buf - 1});
}

void lower(uint32_t reason, const std::string& why) {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (caps && caps->report) caps->report(g_owner, ks(kRow), KILN_CAP_UNAVAILABLE, reason, KilnStr{why.data(), why.size()});
    logf(KILN_LOG_WARN, "visuals: the figure in the inventory keeps the game's room for swinging lines (32): %s", why.c_str());
}

struct GameCode final : Code {
    bool live(uintptr_t at, uint8_t* out, size_t n) override { return kvis::seh::copy_in(at, out, n); }
    bool original(uintptr_t at, uint8_t* out, size_t n) override {
        return g_hooks && g_hooks->header.size >= offsetof(KilnHooksApi, read_original) + sizeof g_hooks->read_original &&
               g_hooks->read_original && g_hooks->read_original(at, out, n) == KILN_OK;
    }
    bool patch(uintptr_t at, uint8_t value, KilnHandle* out) override {
        return g_writer->patch_code(g_owner, at, &value, 1, out) == KILN_OK;
    }
    bool unpatch(KilnHandle h) override { return g_writer->unpatch_code(h) == KILN_OK; }
};

bool find(Site* s) { return g_api->symbol(ks(s->name), &s->at) == KILN_OK && s->at; }

bool offset(const char* name, uint32_t* out) {
    int64_t v = 0;
    if (g_api->constant(ks(name), &v) != KILN_OK || v <= 0 || v > INT32_MAX) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

uint8_t __fastcall on_lines_made(void* scene, void* model) {
    const uint8_t rc = reinterpret_cast<InitFn>(g_init_orig)(scene, model);
    if (g_said.load(std::memory_order_relaxed)) return rc;
    const auto out = left_out(&kvis::seh::copy_in, g_off, reinterpret_cast<uintptr_t>(scene), reinterpret_cast<uintptr_t>(model));
    if (out && !g_said.exchange(true))
        logf(KILN_LOG_WARN,
             "visuals: the figure in the inventory, at the barber or in character creation wants at least %llu swinging lines (hair, "
             "tails, ribbons) and has room for %llu. The ones without room hang still there; in the world they swing",
             static_cast<unsigned long long>(out->wanted), static_cast<unsigned long long>(out->room));
    return rc;
}

// On the game's thread, before it has read anything: every mod's files are registered by now.
void KILN_CALL on_files_known(void*) {
    if (g_init_hook) return;
    const auto* inside =
        static_cast<const KilnAssetsInternalApi*>(g_api->service(ks(KILN_ASSETS_INTERNAL_SERVICE), KILN_ASSETS_INTERNAL_VERSION));
    if (!inside || !inside->registry_generation || inside->registry_generation() <= 1) return;  // 1: nothing was registered
    uintptr_t target = 0;
    const KilnHooksApi* hooks = kiln::hooks_v2(g_api);
    if (!hooks || g_api->symbol(ks("models/Chain2Init"), &target) != KILN_OK || !target) return;
    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = ks("models/Chain2Init");
    if (hooks->raw_detour(g_owner, target, &order, reinterpret_cast<void*>(&on_lines_made), &g_init_orig, &g_init_hook) != KILN_OK)
        logf(KILN_LOG_INFO, "visuals: the log will not say when the figure in the inventory has more swinging lines than room");
}

}  // namespace

void lines_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (api->side() != KILN_SIDE_CLIENT || !api->feature(ks(kRow))) return;  // the resolver's row says why
    if (!api->feature(ks("qualified/visuals.figure_lines")))
        return lower(KILN_CAP_REASON_SYMBOL_MISSING, "this game version was not measured yet, so nothing is changed");
    auto guards = kGuards;
    Site room = kRoom;
    for (Site& s : guards)
        if (!find(&s)) return lower(KILN_CAP_REASON_SYMBOL_MISSING, std::string(s.name) + " is missing");
    if (!find(&room)) return lower(KILN_CAP_REASON_SYMBOL_MISSING, std::string(room.name) + " is missing");
    if (!offset("models/inst.lines", &g_off.records) || !offset("models/inst.line_count", &g_off.count) ||
        !offset("models/inst.line_record_bytes", &g_off.record_bytes) || !offset("models/render.line_queue", &g_off.queue) ||
        !offset("models/render.line_pool", &g_off.pool) || !offset("models/pool.free", &g_off.free) ||
        !offset("models/pool.room", &g_off.room))
        return lower(KILN_CAP_REASON_SYMBOL_MISSING, "a layout number is missing");
    const auto* writer = static_cast<const KilnHooksInternalApi*>(api->service(ks(KILN_HOOKS_INTERNAL_SERVICE), 2));
    if (!writer || writer->header.size < offsetof(KilnHooksInternalApi, unpatch_code) + sizeof writer->unpatch_code ||
        !writer->patch_code || !writer->unpatch_code)
        return lower(KILN_CAP_REASON_SERVICE_MISSING, "kiln.hooks cannot change the game's code here");
    g_writer = writer;
    g_hooks = static_cast<const KilnHooksApi*>(api->service(ks(KILN_HOOKS_SERVICE), 2));
    GameCode code;
    const Outcome o = g_patcher.apply(code, guards, room);
    g_on = o.result == Result::Applied || o.result == Result::Guarded;
    switch (o.result) {
        case Result::Applied:
            logf(KILN_LOG_INFO, "visuals: the figure in the inventory, at the barber and in character creation has room for 256 "
                                "swinging lines (the game's own: 32)");
            return;
        case Result::Guarded:
            return lower(o.others ? KILN_CAP_REASON_CONFLICT : KILN_CAP_REASON_FAULTED, o.why + ". Lines past the room are left out safely");
        case Result::Conflict: return lower(KILN_CAP_REASON_CONFLICT, o.why);
        case Result::Refused: return lower(KILN_CAP_REASON_SYMBOL_MISSING, o.why);
        case Result::Failed: return lower(KILN_CAP_REASON_FAULTED, o.why);
    }
}

void lines_ready() {
    if (!g_on) return;
    const auto* assets = static_cast<const KilnAssetsApi*>(g_api->service(ks(KILN_ASSETS_SERVICE), KILN_ASSETS_VERSION));
    if (assets && assets->header.size >= offsetof(KilnAssetsApi, when_resources_ready) + sizeof assets->when_resources_ready &&
        assets->when_resources_ready)
        (void)assets->when_resources_ready(&on_files_known, nullptr);
}

}  // namespace kfl
