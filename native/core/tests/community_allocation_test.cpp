// SPDX-License-Identifier: MIT
// Release-mode synthetic P03. The unmodified v1 path above 64 handlers is
// deliberately retained as the positive allocation control in the same binary.
#include "services/game_functions_core.h"
#include "services/community_site.h"
#include "services/hooks_timing.h"

#include <cstdio>
#include <cstdlib>
#include <new>

namespace {
thread_local bool measuring = false;
thread_local unsigned allocations = 0;
void note() { if (measuring) ++allocations; }
void require(bool ok, const char* why) {
    if (!ok) { std::fprintf(stderr, "P03 failure: %s\n", why); std::abort(); }
}
}

extern "C" {
void* __real_malloc(size_t);
void* __real_calloc(size_t, size_t);
void* __real_realloc(void*, size_t);
void* __real_aligned_alloc(size_t, size_t);
int __real_posix_memalign(void**, size_t, size_t);
void* __wrap_malloc(size_t n) { note(); return __real_malloc(n); }
void* __wrap_calloc(size_t n, size_t s) { note(); return __real_calloc(n, s); }
void* __wrap_realloc(void* p, size_t n) { note(); return __real_realloc(p, n); }
void* __wrap_aligned_alloc(size_t a, size_t n) { note(); return __real_aligned_alloc(a, n); }
int __wrap_posix_memalign(void** p, size_t a, size_t n) { note(); return __real_posix_memalign(p, a, n); }
}

void* operator new(size_t n) {
    note();
    if (auto* p = __real_malloc(n ? n : 1)) return p;
    throw std::bad_alloc();
}
void* operator new[](size_t n) { return ::operator new(n); }
void* operator new(size_t n, std::align_val_t align) {
    note();
    void* p = nullptr;
    if (__real_posix_memalign(&p, static_cast<size_t>(align), n ? n : 1) == 0) return p;
    throw std::bad_alloc();
}
void* operator new[](size_t n, std::align_val_t align) { return ::operator new(n, align); }
void operator delete(void* p) noexcept { std::free(p); }
void operator delete[](void* p) noexcept { std::free(p); }
void operator delete(void* p, size_t) noexcept { std::free(p); }
void operator delete[](void* p, size_t) noexcept { std::free(p); }
void operator delete(void* p, std::align_val_t) noexcept { std::free(p); }
void operator delete[](void* p, std::align_val_t) noexcept { std::free(p); }
void operator delete(void* p, size_t, std::align_val_t) noexcept { std::free(p); }
void operator delete[](void* p, size_t, std::align_val_t) noexcept { std::free(p); }

namespace {
using namespace kiln::gate;
struct Counts {
    unsigned before{}, original{}, after{}, stop{};
    void reset(unsigned n, bool cancel) { *this = {}; stop = cancel ? n : 0; }
};
template<class F>
void run(const char* name, Counts& count, unsigned n, bool positive, F dispatch) {
    constexpr unsigned iterations = 128;
    for (bool cancel : {false, true}) {
        auto step = [&] {
            count.reset(n, cancel);
            dispatch();
            require(count.before == n && count.after == 1 && count.original == unsigned(!cancel), "callback reach");
        };
        for (unsigned i = 0; i < 20; ++i) step();
        allocations = 0;
        measuring = true;
        for (unsigned i = 0; i < iterations; ++i) step();
        measuring = false;
        std::printf("%s n=%u cancel=%d iterations=%u allocations=%u\n", name, n, cancel, iterations, allocations);
        std::fflush(stdout);
        if (positive) require(allocations >= iterations, "missed v1 control above 64");
        else require(allocations == 0, "unexpected steady-state allocation");
    }
}

void legacy(unsigned n) {
    Counts count;
    static constexpr functions_schema::FuncDesc descriptor{
        "fixture.control", "", "", "", 1, KILN_GF_SIDE_SERVER, KILN_GF_THREAD_SERVER_TICK,
        KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL,
        2, 0, KILN_SIG_U32, 4, false, nullptr, 0};
    GameFunctionsEnv env{};
    env.ctx = &count;
    env.owner_access = [](void*, KilnOwner) { return OwnerAccess{true, true}; };
    env.call_original_frame = [](void* ctx, KilnCallFrame*) -> KilnResult {
        ++static_cast<Counts*>(ctx)->original;
        return KILN_OK;
    };
    GameFunctionsCore core(env, &descriptor, 1);
    KilnGameFuncSubDesc spec{};
    spec.size = sizeof(spec);
    spec.func_id = 1;
    spec.flags = KILN_GF_SUB_CHECKED | KILN_GF_SUB_ADVANCED_MOD;
    spec.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle ticket{};
    for (unsigned i = 0; i < n; ++i) {
        auto before = [](KilnGameFuncCall* call, void* user) {
            auto& c = *static_cast<Counts*>(user);
            if (++c.before == c.stop) call->flags |= KILN_GF_CALL_CANCELLED;
        };
        require(core.subscribe(1 + i % 2, &spec, before, &count, &ticket) == KILN_OK, "control before");
    }
    spec.phase = KILN_GF_PHASE_AFTER;
    auto after = [](KilnGameFuncCall*, void* user) { ++static_cast<Counts*>(user)->after; };
    require(core.subscribe(1, &spec, after, &count, &ticket) == KILN_OK, "control after");
    run("legacy", count, n, n > 64, [&] {
        KilnCallFrame frame{};
        require(core.dispatch_entry(0, &frame, 0) == KILN_OK, "legacy dispatch");
    });
}

void community(unsigned n) {
    Counts counts;
    CommunitySite site(&counts, [](void* ctx, CommunitySite::Input) -> uint32_t {
        ++static_cast<Counts*>(ctx)->original;
        return 19;
    }, nullptr, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_CANCEL | KILN_GF_MODE_AFTER);
    CommunitySite::Lease gate{&counts, [](void*) noexcept { return true; }, [](void*) noexcept {}, nullptr};
    auto ticket = site.stage_call(7, gate);
    require(ticket != 0, "call right");
    auto before = [](void* ctx, CommunitySite::Edit* edit) -> int32_t {
        auto& c = *static_cast<Counts*>(ctx);
        if (++c.before == c.stop) { edit->cancel = 1; edit->value = 42; }
        return 1;
    };
    auto after = [](void* ctx, const CommunitySite::Outcome* outcome) -> int32_t {
        auto& c = *static_cast<Counts*>(ctx);
        ++c.after;
        require(outcome->value == (c.stop ? 42u : 19u), "published return");
        require(bool(outcome->flags & KILN_GF_CALL_CANCELLED) == bool(c.stop), "published cancellation");
        return 1;
    };
    CommunitySite::Handler handler{gate, nullptr, before, nullptr, KILN_GF_MODE_BEFORE | KILN_GF_MODE_CANCEL};
    for (unsigned i = 0; i < n; ++i)
        require(site.stage_handler(1 + (i % 2), 0, handler) != 0, "both aliases");
    if (n == CommunitySite::before_limit)
        require(!site.stage_handler(3, 0, handler), "explicit contributed capacity refusal");
    require(site.stage_handler(1, 0, {gate, nullptr, nullptr, after, KILN_GF_MODE_AFTER}) != 0, "after");
    site.publish();
    for (bool fallback : {false, true}) {
        run(fallback ? "community-fallback" : "community", counts, n, false, [&] {
            auto result = site.call(7, ticket, {12, 7}, fallback);
            require(result.status == (counts.stop ? CommunitySite::Status::Cancelled : CommunitySite::Status::Ok),
                    "community status");
        });
    }
}

constexpr unsigned warmups = 20, calls = 1024;
template<class F>
void allocation_free(const char* name, bool pinned, F dispatch) {
    for (unsigned i = 0; i < warmups; ++i) dispatch();
    allocations = 0;
    measuring = true;
    for (unsigned i = 0; i < calls; ++i) dispatch();
    measuring = false;
    std::printf("%s pinned=%d iterations=%u allocations=%u\n", name, pinned, calls, allocations);
    require(allocations == 0, "steady-state callback allocation");
}

void extra_modes(bool timed) {
    using Site = CommunitySite;
    using Status = Site::Status;
    struct Probe {
        unsigned seen{}, lookups{};
        kiln::hooks::timing::Counter account;
        static kiln::hooks::timing::Counter* lookup(void* raw, std::string_view, std::string_view) noexcept {
            auto& probe = *static_cast<Probe*>(raw);
            ++probe.lookups;
            return &probe.account;
        }
    } probe;
    auto& seen = probe.seen;
    const auto lookup = timed ? Probe::lookup : nullptr;
    Site observation(&probe, [](void* ctx, uint32_t) { ++static_cast<Probe*>(ctx)->seen; }, nullptr, lookup);
    auto notify = [](void* ctx, uint32_t) -> int32_t { ++*static_cast<unsigned*>(ctx); return 1; };
    for (unsigned i = 0; i < 32; ++i)
        require(observation.stage(1 + i % 8, 0, {&seen, notify, nullptr, nullptr}) != 0, "observe alias");
    observation.publish();
    Site site(&probe, [](void* ctx, Site::Input input) {
        ++static_cast<Probe*>(ctx)->seen;
        return input.item + input.amount;
    }, nullptr, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_OVERRIDE |
                Site::edit_arguments | Site::observe_amount | Site::edit_amount, lookup);
    Site::Lease gate{&seen, [](void*) noexcept { return true; }, [](void*) noexcept {}, nullptr};
    const auto caller = site.stage_call(7, gate);
    require(caller && site.publish(), "bind direct");
    for (bool pin : {false, true}) {
        allocation_free(timed ? "timed-observations" : "observations", pin, [&] {
            seen = 0;
            observation.dispatch(42, pin);
            require(seen == 33, "32 observers and one original");
        });
        allocation_free(timed ? "timed-bound" : "bound", pin, [&] {
            seen = 0;
            auto value = site.call(7, caller, {12, 7}, pin);
            require(value.status == Status::Ok && value.value == 19 && seen == 1, "direct result");
        });
    }
    auto before = [](void* ctx, Site::Edit* edit) -> int32_t {
        ++*static_cast<unsigned*>(ctx);
        ++edit->input.amount;
        return 1;
    };
    auto cleanup = [](void* ctx, const Site::Outcome* out) -> int32_t {
        ++*static_cast<unsigned*>(ctx);
        return out->value == 25;
    };
    require(site.stage_pair(8, 0, {gate, nullptr, before, nullptr, KILN_GF_MODE_BEFORE | Site::edit_arguments},
                            {gate, nullptr, nullptr, cleanup, KILN_GF_MODE_AFTER}), "paired action");
    auto replace = [](void* ctx, Site::Input, KilnHandle original, uint32_t* value) -> int32_t {
        auto target = static_cast<Site*>(ctx)->original(9, original);
        *value = target.value + 5;
        return target.status == Status::Ok;
    };
    auto replacement = gate;
    replacement.context = &site;
    require(site.stage_handler(9, 0, {replacement, nullptr, nullptr, nullptr, KILN_GF_MODE_OVERRIDE, replace}), "override");
    auto visit = [](void* ctx, Site::Input, uint32_t* amount) -> int32_t {
        ++*static_cast<unsigned*>(ctx);
        if (amount) ++*amount;
        return 1;
    };
    require(site.stage_tap(8, 0, gate, visit, false, nullptr) &&
            site.stage_tap(9, 0, gate, visit, true, nullptr) && site.publish(), "taps");
    for (bool pin : {false, true}) {
        allocation_free(timed ? "timed-edit-pair-override-original" : "edit-pair-override-original", pin, [&] {
            seen = 0;
            auto value = site.call(7, caller, {12, 7}, pin);
            require(value.status == Status::Ok && value.value == 25 && seen == 3, "paired override result");
        });
        allocation_free(timed ? "timed-tap-edit-observe" : "tap-edit-observe", pin, [&] {
            seen = 0;
            auto value = site.sample({12, 7}, pin);
            require(value.status == Status::Ok && value.value == 8 && seen == 2, "tap result");
        });
    }
    // One lookup per registered observer, pair half, override and tap. Both
    // capture modes account for every reached link, including the warmups.
    const unsigned subscriptions = timed ? 32 + 2 + 1 + 2 : 0;
    require(probe.lookups == subscriptions, "no account lookup during dispatch");
    require(probe.account.read().calls == subscriptions * 2 * (warmups + calls), "accounted callback count");
}
}

int main() {
    for (auto n : {63u, 64u, 65u, 256u, 257u}) legacy(n);
    for (auto n : {63u, 64u, 65u, CommunitySite::before_limit}) community(n);
    for (bool timed : {false, true}) extra_modes(timed);
}
