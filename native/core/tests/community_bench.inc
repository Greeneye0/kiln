// SPDX-License-Identifier: MIT
// Opt-in paired workloads for gate_functions_bench.cpp. Also compiled against
// the unmodified control tree. Linux host only, no installed service or patch.
#include <array>
#include <barrier>
#include <cstdlib>
#include <memory>
#include <pthread.h>
#include <stdexcept>
#if defined(KILN_BENCH_CANDIDATE)
#include "services/community_site.h"
#endif

namespace {
thread_local uint64_t mutex_calls = 0;
struct Counts {
    uint64_t original = 0;
    uint64_t notified = 0;
    uint64_t sum = 0;
};
thread_local Counts visits;
}

extern "C" int __real_pthread_mutex_lock(pthread_mutex_t*);
extern "C" int __wrap_pthread_mutex_lock(pthread_mutex_t* mutex) {
    ++mutex_calls;
    return __real_pthread_mutex_lock(mutex);
}

namespace {
using Timer = std::chrono::steady_clock;
struct Cost {
    double ns;
    uint64_t locks;
};
FILE* records = nullptr;

void require_measure(bool condition, const char* reason) {
    if (!condition) {
        std::fprintf(stderr, "Benchmark control failed: %s\n", reason);
        std::abort();
    }
}

void write_cost(const char* name, const char* sites, unsigned threads, unsigned links, unsigned owners,
                unsigned worker, unsigned iterations, Cost cost) {
    std::fprintf(records, "%s\t%s\t%u\t%u\t%u\t%u\t%u\t%.9f\t%llu\t-\t-\t-\t-\t-\n",
        name, sites, threads, links, owners, worker, iterations, cost.ns,
        static_cast<unsigned long long>(cost.locks));
}

__attribute__((noinline)) void measure_original(void*, uint32_t value) {
    ++visits.original;
    visits.sum += value;
}

__attribute__((noinline)) int32_t measure_notify(void*, uint32_t value) {
    ++visits.notified;
    visits.sum += value;
    return 1;
}

template<class Work>
Cost time_calls(unsigned iterations, Work work) {
    visits = {};
    const auto locks = mutex_calls;
    const auto start = Timer::now();
    uint64_t total = 0;
    for (unsigned i = 1; i <= iterations; ++i) total += work(i);
    const auto end = Timer::now();
    const auto delta = mutex_calls - locks;
    g_sink.fetch_add(total + visits.sum, std::memory_order_relaxed);
    return {std::chrono::duration<double, std::nano>(end - start).count() / iterations, delta};
}

template<class Work>
void compare_sites(const char* name, unsigned links, unsigned owners, bool original, Work work, bool forced = false) {
    const unsigned iterations = links >= 32 ? 6000 : links >= 8 ? 16000 : 64000;
    for (auto threads : {1u, 2u, 4u, 8u, 16u}) {
        if (forced && threads != 1) continue;
        for (bool own : {false, true}) {
            if (forced && own) continue;
            std::barrier ready(static_cast<std::ptrdiff_t>(threads));
            std::vector<Cost> costs(threads);
            std::vector<std::thread> workers;
            for (unsigned worker = 0; worker < threads; ++worker) {
                workers.emplace_back([&, worker] {
                    const auto site = own ? worker : 0;
                    auto run = [&](unsigned i) { return work(site, i); };
                    time_calls(1024, run); // TLS, cache and reader registration
                    ready.arrive_and_wait();
                    auto cost = time_calls(iterations, run);
                    require_measure(cost.locks == (forced ? iterations : 0), "normal or forced mutex count");
                    if (original) {
                        require_measure(visits.original == iterations, "original reach");
                        require_measure(visits.notified == iterations * links, "listener reach");
                        require_measure(visits.sum == (links + 1ull) * iterations * (iterations + 1) / 2,
                                        "input changed");
                    }
                    costs[worker] = cost;
                });
            }
            for (auto& worker : workers) worker.join();
            for (unsigned w = 0; w < threads; ++w)
                write_cost(name, own ? "distinct" : "shared", threads, links, owners, w, iterations, costs[w]);
        }
    }
}

void existing_before() {
    const auto cat = make_funcs();
    auto env = make_env(&g_plain_slot, false);
    wire_owner_registry(env);
    GameFunctionsCore core(env, cat.funcs.data(), cat.funcs.size());
    for (uint32_t i = 0; i < 2 * kFuncs; ++i) {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = cat.funcs[i].stable_id;
        d.phase = KILN_GF_PHASE_BEFORE;
        KilnHandle h{};
        require_measure(core.subscribe(0, &d, &before_noop, nullptr, &h) == KILN_OK && g_plain_slot.tramps[i].fn,
                        "built-in before");
        if (i >= kFuncs) require_measure(core.unsubscribe(h) == KILN_OK, "unsubscribe");
    }
    for (unsigned links : {0u, 1u}) {
        compare_sites("before", links, links, false, [links](unsigned site, unsigned value) {
            const auto& tr = g_plain_slot.tramps[site + (links ? 0 : kFuncs)];
            KilnCallFrame frame{};
            frame.gpr[0] = value;
            if (tr.fn(&frame, tr.user) == KILN_TYPED_CONTINUE) frame.rax = frame.gpr[0] + frame.gpr[1];
            require_measure(frame.rax == value + links, "before result");
            return frame.rax;
        });
    }
}

void builtin_observers(unsigned links, unsigned owners) {
    auto cat = make_funcs();
    for (uint32_t i = 0; i < kFuncs; ++i)
        cat.funcs[i] = FuncDesc{cat.ids[i].c_str(), "Observation", "", "", i + 1, KILN_GF_SIDE_SERVER,
            KILN_GF_THREAD_SERVER_TICK, KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_OBSERVE,
            1, 0, KILN_SIG_VOID, 0, false, nullptr, 0};
    GameFunctionsEnv env{};
    env.owner_access = [](void*, KilnOwner owner) { return OwnerAccess{owner != 0, true}; };
    env.call_original_frame = [](void* ctx, KilnCallFrame* frame) -> KilnResult {
        measure_original(ctx, static_cast<uint32_t>(frame->gpr[0]));
        return KILN_OK;
    };
    env.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user, volatile const bool*) {
        try { fn(call, user); return true; }
        catch (...) { return false; }
    };
    GameFunctionsCore core(env, cat.funcs.data(), kFuncs);
    for (unsigned i = 0; i < kFuncs; ++i) {
        KilnGameFuncSubDesc spec{};
        spec.size = sizeof(spec);
        spec.func_id = i + 1;
        spec.flags = KILN_GF_SUB_ADVANCED_MOD | KILN_GF_SUB_CHECKED;
        spec.phase = KILN_GF_PHASE_OBSERVE;
        auto notify = [](KilnGameFuncCall* call, void* user) {
            if (measure_notify(user, static_cast<uint32_t>(call->frame->gpr[0])) != 1)
                throw std::runtime_error("listener failed");
        };
        for (unsigned j = 0; j < links; ++j) {
            KilnHandle handle{};
            require_measure(core.subscribe(1 + j % owners, &spec, notify, nullptr, &handle) == KILN_OK, "v1 owner");
        }
    }
    compare_sites("observe", links, owners, true, [&](unsigned site, unsigned value) {
        KilnCallFrame frame{};
        frame.gpr[0] = value;
        auto rc = core.dispatch_entry(site, &frame, 0);
        require_measure(rc == KILN_OK, "v1 dispatch");
        return rc;
    });
}

#if defined(KILN_BENCH_CANDIDATE)
using Site = kiln::gate::CommunitySite;
void dynamic_observers(unsigned links, unsigned owners) {
    std::array<std::unique_ptr<Site>, kFuncs> sites;
    for (auto& site : sites) {
        site = std::make_unique<Site>(nullptr, measure_original, nullptr);
        for (unsigned j = 0; j < links; ++j)
            require_measure(site->stage(1 + j % owners, 0, {nullptr, measure_notify, nullptr, nullptr}), "observer");
        require_measure(site->publish() == 2, "generation");
    }
    compare_sites("observe", links, owners, true, [&](unsigned site, unsigned value) {
        auto generation = sites[site]->dispatch(value);
        require_measure(generation == 2, "observer generation");
        return generation;
    });
    if (links == 8 && owners == 2)
        compare_sites("pinned-observe", links, owners, true, [&](unsigned site, unsigned value) {
            return sites[site]->dispatch(value, true);
        }, true);
}

#include "community_costs.inc"
#endif

#if defined(KILN_BENCH_ACTION_CONTROLS)
#include "community_action_controls.inc"
#endif

int measure_libraries() {
    const auto* path = std::getenv("KILN_MEASURE_OUT");
    const auto* arm = std::getenv("KILN_MEASURE_ARM");
    if (!path || !arm || !(records = std::fopen(path, "wx"))) return 2;
    const bool dynamic = std::string_view(arm) == "dynamic";
#if defined(KILN_BENCH_CALLERS)
    caller_width(dynamic);
    return std::fclose(records) == 0 ? 0 : 3;
#endif
#if defined(KILN_BENCH_ACTION_CONTROLS)
    if (std::getenv("KILN_MEASURE_ACTIONS")) {
#if defined(KILN_BENCH_CANDIDATE)
        if (dynamic) action_costs();
        else
#endif
            existing_action_costs();
        return std::fclose(records) == 0 ? 0 : 3;
    }
#endif
    if (!dynamic) existing_before();
    for (auto [links, owners] : {std::pair{0u, 0u}, {1u, 1u}, {8u, 1u}, {8u, 2u},
                                 {8u, 4u}, {8u, 8u}, {32u, 1u}}) {
#if defined(KILN_BENCH_CANDIDATE)
        if (dynamic) dynamic_observers(links, owners);
        else
#endif
            builtin_observers(links, owners);
    }
#if defined(KILN_BENCH_CANDIDATE)
    if (dynamic) action_costs();
#endif
    return std::fclose(records) == 0 ? 0 : 3;
}
} // namespace
