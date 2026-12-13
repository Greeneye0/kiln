// SPDX-License-Identifier: MIT
// kiln.gameplay.grapple's core (grapple.cpp has the game side): the deciders, how their answers fold, and the type the
// link gives the game's predicate. No game access here; tests/grapple_test.cpp runs it (host, ASan/UBSan and TSan).
//
// The game's predicate (gameplay/GrapplePullCheck, sigdb/symbols/server.d/grapple.json) switches on the anchor's
// hookShotType: type 1 answers true and type 0 false whatever the other inputs, PullTarget (2) asks the player's skills
// (grapple_sigdb_test.py evaluates that table from the instructions of both pinned exes). The link changes nothing but
// that one input, for a PullTarget candidate only.
#pragma once
#include <atomic>
#include <chrono>
#include <cstdint>
#include <memory>
#include <mutex>
#include <thread>
#include <vector>

#include "../owner_retire.h"
#include "services/kiln_grapple.h"

namespace kg::grapple {

inline constexpr uint8_t kPullTarget = 2;    // HookShotType::PullTarget (sigdb/types)
inline constexpr uint8_t kAlwaysAccept = 1;  // HookShotType::PullToggleEntity: the predicate answers true, whatever the facts
inline constexpr uint8_t kAlwaysReject = 0;  // HookShotType::None: the predicate answers false, whatever the facts

// The type the link hands the predicate for `decision`. Any other anchor kind keeps its own type.
constexpr uint8_t input_for(uint8_t type, uint32_t decision) {
    if (type != kPullTarget) return type;
    if (decision == KILN_GRAPPLE_ACCEPT) return kAlwaysAccept;
    if (decision == KILN_GRAPPLE_REJECT) return kAlwaysReject;
    return type;
}

// One decider's answer folded into the running one: the last explicit answer wins; anything else keeps it.
constexpr uint32_t fold(uint32_t running, uint32_t answer) {
    return answer == KILN_GRAPPLE_ACCEPT || answer == KILN_GRAPPLE_REJECT ? answer : running;
}

// What the game's predicate answers after the link, given its own answer.
constexpr bool result_of(bool original, uint32_t decision) {
    return decision == KILN_GRAPPLE_ACCEPT ? true : decision == KILN_GRAPPLE_REJECT ? false : original;
}

// Count admission before checking closure. Either the closer sees that count, or the caller
// sees closed and never enters user code. All snapshots of a handle refer to the same gate.
struct Admission {
    std::atomic<bool> active{true};
    std::atomic<uint32_t> inflight{0};
};

struct Decider {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    KilnGrappleDecideFn fn = nullptr;
    void* user = nullptr;
    std::shared_ptr<Admission> gate = std::make_shared<Admission>();
};

// Writers (set, clear, a revoked owner, a fault) publish a new immutable list under a mutex. Readers (the game's
// workers, any number at once) count themselves in before they load the list and out after the last call, so a writer
// frees an old list only when nobody is inside, and clear can wait a bounded time for calls already inside.
class Registry {
public:
    struct List {
        std::vector<Decider> items;
    };

    Registry() : current_(std::make_unique<List>()) { live_.store(current_.get()); }

    KilnResult add(KilnOwner owner, KilnGrappleDecideFn fn, void* user, KilnHandle* out) {
        if (!owner || !fn) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard<std::mutex> lock(mu_);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        auto next = std::make_unique<List>(*current_);
        next->items.push_back(Decider{next_handle_++, owner, fn, user});
        if (out) *out = next->items.back().handle;
        publish(std::move(next));
        return KILN_OK;
    }

    // Removes one decider: no new call reaches it. Waits up to `wait` for calls inside that handle to return, unless the
    // caller is itself inside a decider (it would wait for itself). KILN_GAMEPLAY_GRAPPLE_ERR_BUSY: removed, but a
    // call was still inside after the wait.
    KilnResult remove(KilnHandle handle, std::chrono::microseconds wait = std::chrono::microseconds(2000)) {
        std::shared_ptr<Admission> gate;
        {
            std::lock_guard<std::mutex> lock(mu_);
            auto next = std::make_unique<List>(*current_);
            const auto before = next->items.size();
            std::erase_if(next->items, [&](const Decider& d) {
                if (d.handle != handle) return false;
                gate = d.gate;
                gate->active.store(false);
                return true;
            });
            if (next->items.size() == before) return KILN_ERR_NOT_FOUND;
            publish(std::move(next));
        }
        if (executing_) {
            // A caller clearing itself may finish. Never wait for a different or nested call here.
            const uint32_t own = executing_ == gate.get() ? 1 : 0;
            return gate->inflight.load() <= own ? KILN_OK : KILN_GAMEPLAY_GRAPPLE_ERR_BUSY;
        }
        const auto until = std::chrono::steady_clock::now() + wait;
        while (gate->inflight.load() != 0) {
            if (std::chrono::steady_clock::now() >= until) return KILN_GAMEPLAY_GRAPPLE_ERR_BUSY;
            std::this_thread::yield();
        }
        return KILN_OK;
    }

    // Every decider of `owner` (a revoked owner): removed without a wait.
    size_t remove_owner(KilnOwner owner) {
        kiln::retire::mark(owner);
        std::lock_guard<std::mutex> lock(mu_);
        auto next = std::make_unique<List>(*current_);
        const auto before = next->items.size();
        std::erase_if(next->items, [&](const Decider& d) {
            if (d.owner != owner) return false;
            d.gate->active.store(false);
            return true;
        });
        const size_t gone = before - next->items.size();
        if (gone) publish(std::move(next));
        return gone;
    }

    size_t size() const {
        std::lock_guard<std::mutex> lock(mu_);
        return current_->items.size();
    }

    // Cheap, racy: false when nobody could be asked (the link's fast exit).
    bool any() const { return any_.load(std::memory_order_acquire); }

    // Asks every decider in order. `call(decider, candidate, &answer)` runs one under the caller's fault guard and
    // answers false on a fault. A fault or an ABORT by a composite decider voids this candidate's override.
    // The faulting native decider is removed after leaving the reader section.
    template <class Call>
    uint32_t decide(const KilnGrappleCandidate& candidate, Call&& call, uint32_t* faults = nullptr) {
        if (faults) *faults = 0;
        // Match EntityId.IsPlayer and the managed ABI checks before asking even a raw native decider.
        if (candidate.size < sizeof candidate || !candidate.player || candidate.player > 1023 || !candidate.target ||
            !candidate.anchor || candidate.original > 1 || candidate.flying_enemy > 1) return KILN_GRAPPLE_ORIGINAL;
        inside_.fetch_add(1, std::memory_order_seq_cst);
        const List* list = live_.load(std::memory_order_seq_cst);
        uint32_t running = KILN_GRAPPLE_ORIGINAL;
        KilnHandle faulted = 0;
        for (const Decider& d : list->items) {
            uint32_t answer = KILN_GRAPPLE_ORIGINAL;
            Admission& gate = *d.gate;
            gate.inflight.fetch_add(1);
            if (!gate.active.load()) {
                gate.inflight.fetch_sub(1);
                continue;
            }
            const auto* outer = executing_;
            executing_ = &gate;
            const bool ok = call(d, candidate, &answer);
            executing_ = outer;
            if (!ok) gate.active.store(false);
            gate.inflight.fetch_sub(1);
            if (!ok) {
                faulted = d.handle;
                running = KILN_GRAPPLE_ORIGINAL;
                break;
            }
            if (answer == KILN_GRAPPLE_ABORT) {
                running = KILN_GRAPPLE_ORIGINAL;
                break;
            }
            running = fold(running, answer);
        }
        inside_.fetch_sub(1, std::memory_order_seq_cst);
        if (faulted) {
            (void)remove(faulted, std::chrono::microseconds(0));
            if (faults) *faults = 1;
        }
        return running;
    }

    uint32_t inside() const { return inside_.load(std::memory_order_acquire); }

private:
    // Under mu_. Old lists stay until nobody is inside (a reader counted in before it loaded the pointer).
    void publish(std::unique_ptr<List> next) {
        retired_.push_back(std::move(current_));
        current_ = std::move(next);
        any_.store(!current_->items.empty(), std::memory_order_release);
        live_.store(current_.get(), std::memory_order_seq_cst);
        if (inside_.load(std::memory_order_seq_cst) == 0) retired_.clear();
    }

    mutable std::mutex mu_;
    std::unique_ptr<List> current_;
    std::vector<std::unique_ptr<List>> retired_;
    std::atomic<const List*> live_{nullptr};
    std::atomic<uint32_t> inside_{0};
    std::atomic<bool> any_{false};
    KilnHandle next_handle_ = 1;
    static inline thread_local const Admission* executing_ = nullptr;
};

}  // namespace kg::grapple
