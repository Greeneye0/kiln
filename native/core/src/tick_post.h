// SPDX-License-Identifier: MIT
// Pure server-world Post gate registry and step evaluation (no Windows / game dependencies, so host tests drive it
// directly under ASan/UBSan and TSan).
#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <unordered_map>
#include <vector>

#include "tick_post_internal.h"

namespace kiln::tick {

struct PostGate {
    KilnPostWantFn fn = nullptr;
    void* user = nullptr;
};

// Thread-safe map of server-world KILN_TICK_POST subscription handles to optional lazy Post predicates.
class PostGates {
public:
    uint64_t version() const noexcept { return version_.load(std::memory_order_acquire); }

    void set(KilnHandle handle, KilnPostWantFn fn, void* user) {
        std::lock_guard lock(mu_);
        if (fn) {
            gates_[handle] = PostGate{fn, user};
        } else {
            gates_.erase(handle);
        }
        version_.fetch_add(1, std::memory_order_acq_rel);
    }

    bool erase(KilnHandle handle) {
        std::lock_guard lock(mu_);
        if (gates_.erase(handle) == 0) return false;
        version_.fetch_add(1, std::memory_order_acq_rel);
        return true;
    }

    // Fills *out 1:1 with `subs` (elements exposing `->handle`). Returns the version observed UNDER mu_,
    // ensuring the caller's cached version strictly matches the snapshot contents (no missed concurrent updates).
    template <class SubPtr>
    uint64_t snapshot(const std::vector<SubPtr>& subs, std::vector<PostGate>* out) const {
        std::lock_guard lock(mu_);
        out->resize(subs.size());
        for (size_t i = 0; i < subs.size(); ++i) {
            const auto it = gates_.find(subs[i]->handle);
            (*out)[i] = it == gates_.end() ? PostGate{} : it->second;
        }
        return version_.load(std::memory_order_relaxed);
    }

    // Erases entries for dead/revoked handles strictly less than `before_handle` that are absent from `live_subs`.
    // Handles >= `before_handle` may have been allocated concurrently after the caller's subscriber snapshot and are
    // preserved untouched.
    template <class SubPtr>
    size_t prune_before(KilnHandle before_handle, const std::vector<SubPtr>& live_subs) {
        std::lock_guard lock(mu_);
        if (gates_.empty()) return 0;
        size_t removed = 0;
        for (auto it = gates_.begin(); it != gates_.end();) {
            if (it->first < before_handle && !contains_handle(live_subs, it->first)) {
                it = gates_.erase(it);
                ++removed;
            } else {
                ++it;
            }
        }
        if (removed != 0) version_.fetch_add(1, std::memory_order_acq_rel);
        return removed;
    }

    size_t size() const {
        std::lock_guard lock(mu_);
        return gates_.size();
    }

private:
    template <class SubPtr>
    static bool contains_handle(const std::vector<SubPtr>& subs, KilnHandle h) noexcept {
        for (const auto& s : subs) {
            if (s->handle == h) return true;
        }
        return false;
    }

    mutable std::mutex mu_;
    std::unordered_map<KilnHandle, PostGate> gates_;
    std::atomic<uint64_t> version_{1};
};

// Evaluates every subscriber in `subs` against its parallel gate in `gates`, populating `want_out` (1 = run Post,
// 0 = skip). Returns true if at least one live subscriber wants Post on this step.
//   call_gate(fn, user, &want, &code): runs `fn(user)` under a fault guard, returning false on fault.
//   on_fault(sub, code): disables and removes the faulting subscriber and its gate.
template <class SubPtr, class CallGateFn, class OnFaultFn>
bool evaluate_post_gates(const std::vector<SubPtr>& subs, const std::vector<PostGate>& gates,
                         std::vector<uint8_t>* want_out, CallGateFn&& call_gate, OnFaultFn&& on_fault) {
    want_out->assign(subs.size(), 0u);
    bool any = false;
    const bool has_gates = gates.size() == subs.size();
    for (size_t i = 0; i < subs.size(); ++i) {
        const auto& s = subs[i];
        if (!s->live.load(std::memory_order_acquire)) continue;
        const PostGate g = has_gates ? gates[i] : PostGate{};
        if (!g.fn) {
            (*want_out)[i] = 1u;
            any = true;
            continue;
        }
        uint32_t want = 0;
        unsigned long code = 0;
        if (!call_gate(g.fn, g.user, &want, &code)) {
            on_fault(s, code);
            continue;
        }
        if (want != 0) {
            (*want_out)[i] = 1u;
            any = true;
        }
    }
    return any;
}

}  // namespace kiln::tick
