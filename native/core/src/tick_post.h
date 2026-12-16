// SPDX-License-Identifier: MIT
// Pure, portable lazy Post / WaitWorldJobs gating state machine for tick.cpp (kiln.internal.tick.post v1).
// Host tests drive PostGates and the step demand evaluation directly under ASan/UBSan and TSan.
#pragma once

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <unordered_map>
#include <vector>

#include "tick_post_internal.h"

namespace kiln::tick {

struct PostGate {
    KilnTickPostWantFn want = nullptr;
    void* user = nullptr;
};

// Thread-safe map of server-world KILN_TICK_POST handle -> demand gate.
// Hot server ticks only read the atomic `version()` and use their own tick-thread snapshot vector (zero locks).
class PostGates {
public:
    // Attach or clear a demand gate for a server-world KILN_TICK_POST handle.
    // `handle_tag_mask` rejects non-server tick handles (tick::kHandleTag).
    KilnResult set(KilnHandle handle, KilnTickPostWantFn want, void* user, KilnHandle handle_tag_mask) {
        if (handle == 0 || (handle & handle_tag_mask) != 0) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        if (!want) {
            if (gates_.erase(handle) != 0) version_.fetch_add(1, std::memory_order_acq_rel);
        } else {
            gates_[handle] = PostGate{want, user};
            version_.fetch_add(1, std::memory_order_acq_rel);
        }
        return KILN_OK;
    }

    void erase(KilnHandle handle) {
        std::lock_guard lock(mu_);
        if (gates_.erase(handle) != 0) version_.fetch_add(1, std::memory_order_acq_rel);
    }

    // Race-free cleanup: remove any gate whose handle was allocated before `watermark` and is absent from `live_subs`.
    // Handles are monotonic and never reused, so brand-new handles registered concurrently (>= watermark) are preserved,
    // while handles subscribed/gated/unsubscribed between two server steps are still pruned without leaking.
    template <class SubPtr>
    void prune_before(KilnHandle watermark, const std::vector<SubPtr>& live_subs) {
        std::lock_guard lock(mu_);
        bool changed = false;
        for (auto it = gates_.begin(); it != gates_.end();) {
            if (it->first < watermark) {
                bool kept = false;
                for (const auto& s : live_subs) {
                    if (s->handle == it->first) {
                        kept = true;
                        break;
                    }
                }
                if (!kept) {
                    it = gates_.erase(it);
                    changed = true;
                    continue;
                }
            }
            ++it;
        }
        if (changed) version_.fetch_add(1, std::memory_order_acq_rel);
    }

    uint64_t version() const noexcept { return version_.load(std::memory_order_acquire); }

    // Build a snapshot parallel to `subs` and return the gate version observed under the same lock, so callers cannot
    // stamp a stale snapshot with a newer concurrent version. Unregistered handles get want == nullptr (unconditional).
    template <class SubPtr>
    uint64_t snapshot(const std::vector<SubPtr>& subs, std::vector<PostGate>& out_gates,
                      bool* has_unconditional) const {
        std::lock_guard lock(mu_);
        out_gates.resize(subs.size());
        bool uncond = false;
        for (size_t i = 0; i < subs.size(); ++i) {
            const auto it = gates_.find(subs[i]->handle);
            if (it != gates_.end() && it->second.want) {
                out_gates[i] = it->second;
            } else {
                out_gates[i] = PostGate{};
                uncond = true;
            }
        }
        if (has_unconditional) *has_unconditional = uncond;
        return version_.load(std::memory_order_acquire);
    }

    size_t size() const {
        std::lock_guard lock(mu_);
        return gates_.size();
    }

private:
    mutable std::mutex mu_;
    std::unordered_map<KilnHandle, PostGate> gates_;
    std::atomic<uint64_t> version_{1};
};

// Evaluates whether the server step must call WaitWorldJobs and run Post.
//   subs        : server-world KILN_TICK_POST subscribers
//   gates       : parallel to `subs` (want == nullptr means unconditional)
//   window_end  : window_clock::wants_end()
//   pre_wanted  : parallel to `subs`; cleared and set to 1 for any gated sub that returned non-zero here
//   call_want   : bool(KilnTickPostWantFn fn, const KilnTickInfo* info, void* user, uint32_t* out_want)
//                 returns false on SEH/fault (triggers on_fault(i) and treats as not wanted)
//   on_fault    : void(size_t index) called when call_want returns false
template <class SubPtr, class CallWantFn, class OnFaultFn>
inline bool evaluate_post_need(const std::vector<SubPtr>& subs, const std::vector<PostGate>& gates, bool window_end,
                               const KilnTickInfo& info, std::vector<uint8_t>& pre_wanted, CallWantFn&& call_want,
                               OnFaultFn&& on_fault) {
    if (pre_wanted.size() != subs.size()) pre_wanted.assign(subs.size(), 0);
    else std::fill(pre_wanted.begin(), pre_wanted.end(), uint8_t{0});

    if (window_end) return true;
    const bool have_gates = gates.size() == subs.size();
    // Fast pass: any live unconditional subscriber immediately requires WaitWorldJobs (avoids calling gated
    // predicates before WaitWorldJobs when an unconditional subscriber will wake it anyway).
    for (size_t i = 0; i < subs.size(); ++i) {
        if (!subs[i]->live.load(std::memory_order_acquire)) continue;
        if (!have_gates || !gates[i].want) return true;
    }
    // Every live subscriber is gated: ask each predicate until one wants Post.
    for (size_t i = 0; i < subs.size(); ++i) {
        if (!subs[i]->live.load(std::memory_order_acquire)) continue;
        uint32_t want = 0;
        if (!call_want(gates[i].want, &info, gates[i].user, &want)) {
            on_fault(i);
            continue;
        }
        if (want != 0) {
            pre_wanted[i] = 1;
            return true;
        }
    }
    return false;
}

// Decides whether Post subscriber `i` should execute after WaitWorldJobs has already completed.
// Unconditional subscribers always run (if live). Gated subscribers run if they already returned non-zero in
// evaluate_post_need OR return non-zero now (catching state flips from jobs that finished during WaitWorldJobs,
// or subscribers past the early-exit index in evaluate_post_need).
template <class SubPtr, class CallWantFn, class OnFaultFn>
inline bool should_run_post_sub(size_t i, const SubPtr& sub, const std::vector<PostGate>& gates,
                                const std::vector<uint8_t>& pre_wanted, const KilnTickInfo& info,
                                CallWantFn&& call_want, OnFaultFn&& on_fault) {
    if (!sub->live.load(std::memory_order_acquire)) return false;
    if (i >= gates.size() || !gates[i].want) return true;  // unconditional
    if (i < pre_wanted.size() && pre_wanted[i]) return true;
    uint32_t want = 0;
    if (!call_want(gates[i].want, &info, gates[i].user, &want)) {
        on_fault(i);
        return false;
    }
    return want != 0;
}

}  // namespace kiln::tick
