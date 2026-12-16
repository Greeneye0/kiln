// SPDX-License-Identifier: MIT
// Handler-exclusive hook accounting. Clock::now() is __rdtsc in production, a deterministic clock in the host test.
// Counters belong to (target, owner), shared by that owner's links, and live for the process. Each thread claims a
// dedicated cache-line-padded single-writer slot (zero LOCK instructions on the hot path), with adaptive 1-in-32
// RDTSC sampling for hot micro-handlers (< 2000 ticks after 64 exact warmup calls, reverting to 1-in-1 on any sampled
// call >= 2000 ticks), and exact timing for every call for a while after a slow step (force_exact).
#pragma once
#include <algorithm>
#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <string>
#include <utility>
#include <vector>

namespace kiln::hooks::timing {

struct Counts {
    uint64_t ticks = 0, calls = 0;
};

namespace detail {

inline constexpr size_t kDirectSlots = 64;

struct ThreadSlotPool {
    std::atomic<uint64_t> mask{0};
    std::atomic<size_t> high_water{0};

    size_t acquire() noexcept {
        uint64_t cur = mask.load(std::memory_order_acquire);
        while (cur != ~uint64_t{0}) {
            const unsigned bit = static_cast<unsigned>(std::countr_zero(~cur));
            const uint64_t next = cur | (uint64_t{1} << bit);
            if (mask.compare_exchange_weak(cur, next, std::memory_order_acq_rel, std::memory_order_acquire)) {
                size_t hw = high_water.load(std::memory_order_relaxed);
                const size_t need = static_cast<size_t>(bit) + 1;
                while (hw < need &&
                       !high_water.compare_exchange_weak(hw, need, std::memory_order_release,
                                                         std::memory_order_relaxed)) {
                }
                return bit;
            }
        }
        return kDirectSlots;  // overflow slot
    }

    void release(size_t idx) noexcept {
        if (idx < kDirectSlots) {
            mask.fetch_and(~(uint64_t{1} << idx), std::memory_order_release);
        }
    }
};

inline ThreadSlotPool& slot_pool() noexcept {
    // Process lifetime: thread_local destructors on detached threads may still release slots during exit.
    static auto* pool = new ThreadSlotPool();
    return *pool;
}

#if defined(_MSC_VER)
__declspec(noinline)
#elif defined(__GNUC__) || defined(__clang__)
__attribute__((noinline))
#endif
inline size_t acquire_thread_slot_cold(size_t& cached_ref) noexcept {
    struct Releaser {
        size_t* cached;
        size_t idx;
        Releaser(size_t* c, size_t i) noexcept : cached(c), idx(i) {}
        ~Releaser() {
            // Route any post-teardown hook calls on this exiting thread to the safe atomic overflow slot.
            *cached = kDirectSlots;
            slot_pool().release(idx);
        }
    };
    const size_t idx = slot_pool().acquire();
    static thread_local Releaser releaser(&cached_ref, idx);
    cached_ref = idx;
    return idx;
}

// Steps left in the exact-timing window (force_exact / step_done below); 0: sampling allowed.
inline std::atomic<uint32_t> g_exact_steps{0};
// Number of running (non-paused) Scope<Clock> timers on this thread across all hook dispatchers.
inline thread_local uint32_t t_active_scopes = 0;

inline size_t thread_slot() noexcept {
    // Trivially constant-initialized TLS: avoids per-call C++ TLS guard overhead on the hot path.
    static thread_local size_t cached = ~size_t{0};
    if (cached == ~size_t{0}) [[unlikely]] {
        return acquire_thread_slot_cold(cached);
    }
    return cached;
}

}  // namespace detail

// After a slow step every timed call is measured for the next `steps` steps (tick.cpp arms it): 1-in-32 sampling books
// an unsampled call at its handler's usual time, so a stall that recurs is attributed exactly from the next step on.
// Arming only ever extends the window.
inline void force_exact(uint32_t steps) noexcept {
    uint32_t cur = detail::g_exact_steps.load(std::memory_order_relaxed);
    while (cur < steps &&
           !detail::g_exact_steps.compare_exchange_weak(cur, steps, std::memory_order_relaxed, std::memory_order_relaxed)) {
    }
}
// One step ended without being slow: the window shrinks by one.
inline void step_done() noexcept {
    uint32_t cur = detail::g_exact_steps.load(std::memory_order_relaxed);
    while (cur != 0 && !detail::g_exact_steps.compare_exchange_weak(cur, cur - 1, std::memory_order_relaxed,
                                                                    std::memory_order_relaxed)) {
    }
}
inline bool exact_forced() noexcept { return detail::g_exact_steps.load(std::memory_order_relaxed) != 0; }
inline bool scope_running() noexcept { return detail::t_active_scopes != 0; }
inline constexpr uint32_t kExactStepsAfterSlow = 64;

// Per-thread single-writer counter: threads 0..63 own a dedicated cache line each and update ticks/calls with plain
// relaxed load+add+store (zero LOCK instructions, TSan-clean). Threads beyond 64 concurrent use the atomic overflow
// slot. Adaptive 1-in-32 sampling engages per (thread, counter) after 64 consecutive fast (< 2000 tick) calls and
// reverts immediately to 1-in-1 exact timing on any sampled call of 2000 ticks or more (its time is booked once, never
// carried forward as the estimate of the next 31 calls). read() walks only the slots this counter has written.
struct Counter {
    static constexpr size_t kDirectSlots = detail::kDirectSlots;
    static constexpr size_t kShards = kDirectSlots;  // kept for tests that exercise overflow beyond direct slots
    static constexpr uint32_t kWarmupCalls = 64;
    static constexpr uint64_t kSampleMask = 31;  // 1-in-32 sampling
    static constexpr uint64_t kFastTicks = 2000;

    struct alignas(64) Slot {
        std::atomic<uint64_t> ticks{0};
        std::atomic<uint64_t> calls{0};
        std::atomic<uint64_t> max_ticks{0};
        uint64_t est_ticks = 0;    // writer-only: last sampled duration
        uint32_t fast_streak = 0;  // writer-only: consecutive < kFastTicks calls
        bool sampled = false;      // writer-only: 1-in-32 sampling active

        void record_measured(uint64_t elapsed) noexcept {
            const uint64_t c = calls.load(std::memory_order_relaxed) + 1;
            calls.store(c, std::memory_order_relaxed);
            ticks.store(ticks.load(std::memory_order_relaxed) + elapsed, std::memory_order_relaxed);
            if (elapsed > max_ticks.load(std::memory_order_relaxed)) {
                max_ticks.store(elapsed, std::memory_order_relaxed);
            }
            if (sampled) {
                if (elapsed >= kFastTicks) [[unlikely]] {  // not a micro-handler now (or a stall): exact again
                    sampled = false;
                    est_ticks = 0;
                    fast_streak = 0;
                } else {
                    est_ticks = elapsed;
                }
            } else {
                if (elapsed < kFastTicks) {
                    if (++fast_streak >= kWarmupCalls) {
                        sampled = true;
                        est_ticks = elapsed;
                    }
                } else {
                    fast_streak = 0;
                }
            }
        }
    };

    struct alignas(64) Overflow {
        std::atomic<uint64_t> ticks{0};
        std::atomic<uint64_t> calls{0};
        std::atomic<uint64_t> max_ticks{0};
    };

    Slot slots[kDirectSlots];
    Overflow overflow;
    // Bit i: slots[i] has been written (set once, on its first call). read() and max_ticks() walk only these: the slot
    // pool's high water is process-wide, but most counters only ever see one or two threads.
    alignas(64) std::atomic<uint64_t> touched{0};

    // The measured path for direct slot `tid` (< kDirectSlots).
    void record(size_t tid, uint64_t elapsed) noexcept {
        Slot& s = slots[tid];
        if (s.calls.load(std::memory_order_relaxed) == 0) [[unlikely]] {
            touched.fetch_or(uint64_t{1} << tid, std::memory_order_release);
        }
        s.record_measured(elapsed);
    }

    void add_overflow(uint64_t elapsed) noexcept {
        overflow.ticks.fetch_add(elapsed, std::memory_order_relaxed);
        overflow.calls.fetch_add(1, std::memory_order_relaxed);
        uint64_t cur = overflow.max_ticks.load(std::memory_order_relaxed);
        while (elapsed > cur &&
               !overflow.max_ticks.compare_exchange_weak(cur, elapsed, std::memory_order_relaxed)) {
        }
    }

    void add(uint64_t elapsed) noexcept {
        const size_t tid = detail::thread_slot();
        if (tid < kDirectSlots) {
            record(tid, elapsed);
        } else {
            add_overflow(elapsed);
        }
    }

    Counts read() const noexcept {
        Counts c;
        for (uint64_t m = touched.load(std::memory_order_acquire); m != 0; m &= m - 1) {
            const Slot& s = slots[std::countr_zero(m)];
            c.ticks += s.ticks.load(std::memory_order_relaxed);
            c.calls += s.calls.load(std::memory_order_relaxed);
        }
        c.ticks += overflow.ticks.load(std::memory_order_relaxed);
        c.calls += overflow.calls.load(std::memory_order_relaxed);
        return c;
    }

    uint64_t max_ticks() const noexcept {
        uint64_t mx = overflow.max_ticks.load(std::memory_order_relaxed);
        for (uint64_t m = touched.load(std::memory_order_acquire); m != 0; m &= m - 1) {
            const uint64_t v = slots[std::countr_zero(m)].max_ticks.load(std::memory_order_relaxed);
            if (v > mx) mx = v;
        }
        return mx;
    }
};

#if defined(_MSC_VER)
#define KILN_TIMING_NOINLINE __declspec(noinline)
#elif defined(__GNUC__) || defined(__clang__)
#define KILN_TIMING_NOINLINE __attribute__((noinline))
#else
#define KILN_TIMING_NOINLINE
#endif

// A handler's scope, not its dispatcher's scope (setup, forwarding and fault logging are outside it). Nested
// handlers pause the parent using the same two timestamps, so none of their time is counted twice. A null counter
// (used for multiplexed links whose subscribers carry their own timers) or an unsampled call skips Clock::now().
template <class Clock>
class Scope {
    static inline thread_local Scope* current_ = nullptr;
    Counter* counter_ = nullptr;  // null on no-op / unsampled fast path; all other members initialized only when measured
    Scope* parent_;
    size_t tid_;  // direct slot, or Counter::kDirectSlots for the overflow slot
    uint64_t start_;
    uint64_t elapsed_;
    bool running_;
    bool resume_parent_;

    void pause(uint64_t now) noexcept {
        if (running_) {
            elapsed_ += now - start_;
            running_ = false;
            --detail::t_active_scopes;
        }
    }
    void resume(uint64_t now) noexcept {
        if (!running_) {
            start_ = now;
            running_ = true;
            ++detail::t_active_scopes;
        }
    }

    KILN_TIMING_NOINLINE void enter_measured(Counter* counter, size_t tid, Scope* parent, bool parent_running) noexcept {
        counter_ = counter;
        parent_ = parent;
        tid_ = tid;
        elapsed_ = 0;
        start_ = Clock::now();
        running_ = true;
        resume_parent_ = parent_running;
        if (parent_running) parent_->pause(start_);
        ++detail::t_active_scopes;
        current_ = this;
    }

    KILN_TIMING_NOINLINE void exit_measured() noexcept {
        const uint64_t end = Clock::now();
        pause(end);
        if (tid_ < Counter::kDirectSlots) [[likely]] {
            counter_->record(tid_, elapsed_);
        } else {
            counter_->add_overflow(elapsed_);
        }
        current_ = parent_;
        if (resume_parent_) parent_->resume(end);
    }

    template <class>
    friend class Pause;

public:
    explicit Scope(Counter* counter) noexcept {
        if (!counter) {
            return;
        }
        const size_t tid = detail::thread_slot();
        Scope* const parent = current_;
        const bool parent_running = parent != nullptr && parent->running_;
        if (tid < Counter::kDirectSlots) [[likely]] {
            Counter::Slot& s = counter->slots[tid];
            if (!parent_running && s.sampled && !exact_forced()) [[likely]] {
                const uint64_t c = s.calls.load(std::memory_order_relaxed);
                if ((c & Counter::kSampleMask) != 0) [[likely]] {
                    s.calls.store(c + 1, std::memory_order_relaxed);
                    s.ticks.store(s.ticks.load(std::memory_order_relaxed) + s.est_ticks, std::memory_order_relaxed);
                    return;  // counter_ stays nullptr: ~Scope() is a single branch
                }
            }
        }
        enter_measured(counter, tid, parent, parent_running);
    }

    explicit Scope(Counter& counter) noexcept : Scope(&counter) {}

    ~Scope() noexcept {
        if (counter_) [[unlikely]] {
            exit_measured();
        }
    }

    Scope(const Scope&) = delete;
    Scope& operator=(const Scope&) = delete;
};

// call_original/continuation is not handler code. Nested handlers still account for themselves while their parent
// is paused. When no outer timer is running (e.g. multiplexed link or unsampled fast path), Pause skips Clock::now().
template <class Clock>
class Pause {
    Scope<Clock>* handler_;

public:
    Pause() noexcept : handler_(Scope<Clock>::current_) {
        if (handler_ && handler_->running_) {
            handler_->pause(Clock::now());
        } else {
            handler_ = nullptr;
        }
    }
    ~Pause() noexcept {
        if (handler_) handler_->resume(Clock::now());
    }
    Pause(const Pause&) = delete;
    Pause& operator=(const Pause&) = delete;
};

using Snapshot = std::vector<Counts>;
// Only grows when a new (target, owner) account is published. Fast steps copy numeric counters only.
template <class Read>
void snapshot(Snapshot& out, size_t count, Read&& read) {
    out.resize(count);
    for (size_t i = 0; i < count; ++i) out[i] = read(i);
}

struct ModMs {
    std::string id;
    double ms = 0;
};
struct SlowHook {
    std::string hook;
    double handler_ms = 0;
    uint64_t calls = 0;
    std::vector<ModMs> mods;
};
struct WindowHooks {
    double total_ms = 0;
    uint64_t calls = 0;
    std::vector<SlowHook> top;
    bool empty() const { return top.empty(); }
};
struct Identity {
    uint32_t target = 0;  // stable target slot, not a link or a symbol that two different sites might share
    std::string hook, mod;
};
inline constexpr float kSlowStepMs = 25;
inline constexpr size_t kTopHooks = 5;
inline constexpr size_t kWindowTopHooks = 8;

// Aggregates counter deltas since `before` into per-target totals and mod splits, returning total handler time,
// total calls, and the top `limit` targets sorted by handler_ms descending. Accounts/identities must outlive
// revoked links, to retain a mod's time on its last step/window.
template <class Read, class Describe>
WindowHooks window_hooks(const Snapshot& before, size_t count, Read&& read, Describe&& describe,
                         double ms_per_tick, size_t limit = kWindowTopHooks) {
    WindowHooks out;
    if (!(ms_per_tick > 0) || limit == 0) return out;
    struct Target {
        uint32_t slot;
        SlowHook hook;
    };
    std::vector<Target> targets;
    for (size_t i = 0; i < count; ++i) {
        const Counts now = read(i), start = i < before.size() ? before[i] : Counts{};
        const Counts delta{now.ticks - start.ticks, now.calls - start.calls};
        if (!delta.ticks && !delta.calls) continue;
        const Identity id = describe(i);
        const double ms = static_cast<double>(delta.ticks) * ms_per_tick;
        out.total_ms += ms;
        out.calls += delta.calls;
        auto target = std::find_if(targets.begin(), targets.end(), [&](const Target& x) { return x.slot == id.target; });
        if (target == targets.end()) {
            targets.push_back({id.target, SlowHook{id.hook, 0, 0, {}}});
            target = targets.end() - 1;
        }
        SlowHook& hook = target->hook;
        hook.handler_ms += ms;
        hook.calls += delta.calls;
        auto mod = std::find_if(hook.mods.begin(), hook.mods.end(), [&](const ModMs& x) { return x.id == id.mod; });
        if (mod == hook.mods.end()) hook.mods.push_back({id.mod, ms});
        else mod->ms += ms;
    }
    std::stable_sort(targets.begin(), targets.end(), [](const Target& a, const Target& b) {
        return a.hook.handler_ms > b.hook.handler_ms;
    });
    out.top.reserve(std::min(targets.size(), limit));
    for (size_t i = 0; i < std::min(targets.size(), limit); ++i) out.top.push_back(std::move(targets[i].hook));
    return out;
}

// Only slow steps (> kSlowStepMs) read deltas, resolve names and sort. The reader may include accounts published
// since the start: their baseline is zero.
template <class Read, class Describe>
std::vector<SlowHook> slow_hooks(float step_ms, const Snapshot& before, size_t count, Read&& read,
                                 Describe&& describe, double ms_per_tick) {
    if (!(step_ms > kSlowStepMs)) return {};
    return window_hooks(before, count, std::forward<Read>(read), std::forward<Describe>(describe), ms_per_tick,
                        kTopHooks)
        .top;
}

}  // namespace kiln::hooks::timing
