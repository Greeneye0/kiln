// SPDX-License-Identifier: MIT
// gate: binder inventoryState (kiln.gather and kiln.items.received: which reward an inventory transaction or a loose item came from)
// The note a gathering place leaves for the received rows (received.cpp): "this transaction carries reward 17" and "this
// loose item is what reward 17 put on the ground". Header-only: the received tests link without gather.cpp.
#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <unordered_map>

namespace kitems::gather {

struct Mark {
    uint64_t reward = 0;   // 0: none
    uint32_t source = 0;   // KILN_GATHER_*
    bool ground = false;   // it lay on the ground first
};

// Somebody reads the marks (a v5 received listener): the places note their rewards.
inline std::atomic<bool> g_marking{false};
// The rewards can be marked on this game build (gather.cpp).
inline std::atomic<bool> g_marks_work{false};
// gather.cpp's: puts the hooks in for the marks. Null in a test without it.
inline std::atomic<void (*)()> g_want{nullptr};
inline std::atomic<uint64_t> g_last_reward{0};
inline uint64_t next_reward() { return g_last_reward.fetch_add(1, std::memory_order_relaxed) + 1; }

// ---- a transaction on this thread ----
// Set right before the items go into `tx`; the commit follows in the same function on the same thread. A transaction that
// is rolled back leaves its note behind, and another one can stand at the same stack address later: so the note only
// counts for the same source entity in the same step.
struct TxNote {
    const void* tx = nullptr;
    uint32_t from = 0;
    uint64_t step = 0;
    Mark mark;
};
inline thread_local TxNote t_tx;
constexpr uint32_t kAnySource = 0xFFFFFFFFu;  // the transaction names no source entity to compare

inline void note_tx(const void* tx, uint32_t from, uint64_t step, uint64_t reward, uint32_t source) {
    t_tx = {tx, from, step, {reward, source, false}};
}
// The note for a commit, taken once.
inline Mark take_tx(const void* tx, uint32_t from, uint64_t step) {
    const TxNote n = t_tx;
    if (!n.tx || n.tx != tx) return {};
    t_tx = {};
    return (n.from == kAnySource || n.from == from) && n.step == step ? n.mark : Mark{};
}

// ---- loose items ----
// By entity id: the game's id counter only grows in a session, so an id names one loose item. The oldest go first.
class Ground {
public:
    static constexpr size_t kRoom = 8192;
    void add(uint32_t entity, uint64_t reward, uint32_t source) {
        if (!entity || !reward) return;
        std::lock_guard lock(mu_);
        if (order_[next_]) by_entity_.erase(order_[next_]);
        for (size_t i = 0; by_entity_.count(entity) && i < kRoom; ++i)
            if (order_[i] == entity) order_[i] = 0;
        order_[next_] = entity;
        next_ = (next_ + 1) % kRoom;
        by_entity_[entity] = {reward, source, true};
    }
    Mark find(uint32_t entity) {
        if (!entity) return {};
        std::lock_guard lock(mu_);
        const auto it = by_entity_.find(entity);
        return it == by_entity_.end() ? Mark{} : it->second;
    }
    void clear() {
        std::lock_guard lock(mu_);
        by_entity_.clear();
        for (auto& e : order_) e = 0;
        next_ = 0;
    }
    size_t size() {
        std::lock_guard lock(mu_);
        return by_entity_.size();
    }

private:
    std::mutex mu_;
    std::unordered_map<uint32_t, Mark> by_entity_;
    uint32_t order_[kRoom] = {};
    size_t next_ = 0;
};
inline Ground& ground() {
    static Ground g;
    return g;
}

}  // namespace kitems::gather
