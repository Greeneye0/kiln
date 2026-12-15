// SPDX-License-Identifier: MIT
// Linux-only process-local environment. The catalog, dispatcher and private
// bridge are production code. No executable, hook library or game resources.
#pragma once
#include "services/library_observations.h"
#include <atomic>

namespace library_catalog_fixture {
using namespace kiln::gate;
using namespace kiln::gate::library_observations;
inline thread_local bool server_tick = true;

struct Host {
    std::atomic<bool> enabled{true}, alive{true}, resolved{true};
    bool accept = true, success = true, checked = false;
    unsigned installs = 0;
    std::atomic<unsigned> originals{0}, faults{0};
    KilnTypedFn invoke = nullptr;
    void* callback = nullptr;
    GameFunctionsCore core;
    Bridge bridge;

    // Core construction performs its first catalog resolution.
    explicit Host(uint32_t side = KILN_SIDE_SERVER, bool present = true) : resolved(present), core(environment(side)),
        bridge(core, [](KilnOwner owner) { return owner != 999; }, [] { return server_tick; }) {}
    GameFunctionsEnv environment(uint32_t side) {
        GameFunctionsEnv env{};
        env.ctx = this;
        env.side = side;
        env.resolve_symbol = [](void* p, std::string_view symbol, uintptr_t* cell) {
            if (symbol != "weather/SampleAt" || !static_cast<Host*>(p)->resolved) return false;
            *cell = reinterpret_cast<uintptr_t>(p); // opaque identity only, never executed
            return true;
        };
        env.owner_alive = [](void* p, KilnOwner) { return static_cast<Host*>(p)->alive.load(); };
        env.feature_on = [](void* p, std::string_view key) {
            return key == "weather.sample" && static_cast<Host*>(p)->enabled;
        };
        env.on_thread = [](void*, uint32_t kind) { return server_tick && kind == KILN_GF_THREAD_SERVER_TICK; };
        env.install_entry_hook = [](void* p, uint32_t, uintptr_t cell, uint32_t stack, uint32_t,
                                    bool verified, KilnTypedFn next, void* data, KilnHandle* out) -> KilnResult {
            auto& test = *static_cast<Host*>(p);
            if (cell != reinterpret_cast<uintptr_t>(p) || !test.accept || stack) return KILN_ERR_UNAVAILABLE;
            test.checked = verified;
            test.invoke = next;
            test.callback = data;
            *out = ++test.installs;
            return KILN_OK;
        };
        env.call_original_frame = [](void* p, KilnCallFrame*) -> KilnResult {
            auto& test = *static_cast<Host*>(p);
            ++test.originals;
            return test.success ? KILN_OK : KILN_ERR_UNAVAILABLE;
        };
        env.report_fault = [](void* p, const GameFunctionFault&) { ++static_cast<Host*>(p)->faults; };
        return env;
    }
    void dispatch(int64_t timestamp) {
        KilnCallFrame frame{};
        frame.gpr[3] = std::bit_cast<uint64_t>(timestamp);
        if (!invoke || invoke(&frame, callback) == KILN_TYPED_CONTINUE) ++originals;
    }
};
}  // namespace library_catalog_fixture
