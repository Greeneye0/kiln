// SPDX-License-Identifier: MIT
// gate: binder inventoryState (kiln.gather and kiln.items.received: which reward an inventory transaction or a loose item came from)
// The note a gathering place leaves for the received rows (received.cpp): "this transaction carries reward 17" and "this
// loose item is what reward 17 put on the ground". Header-only: the received tests link without gather.cpp.
#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <list>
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
inline std::atomic<uint64_t> g_epoch{0};  // invalidates notes on every job thread together
inline uint64_t next_reward() { return g_last_reward.fetch_add(1, std::memory_order_relaxed) + 1; }

// ---- a transaction on this thread ----
// Set right before the items go into `tx`. Commit or rollback on the same thread retires the note.
// Also require the same source entity, step and world when reading it.
struct TxNote {
    const void* tx = nullptr;
    uint32_t from = 0;
    uint64_t step = 0;
    Mark mark;
    uint64_t epoch = 0;
};
inline thread_local TxNote t_tx;
constexpr uint32_t kAnySource = 0xFFFFFFFFu;  // the transaction names no source entity to compare

inline void note_tx(const void* tx, uint32_t from, uint64_t step, uint64_t reward, uint32_t source) {
    t_tx = {tx, from, step, {reward, source, false}, g_epoch.load(std::memory_order_acquire)};
}
// The note for a commit, taken once.
inline Mark take_tx(const void* tx, uint32_t from, uint64_t step) {
    const TxNote n = t_tx;
    if (!n.tx || n.tx != tx) return {};
    t_tx = {};
    return (n.from == kAnySource || n.from == from) && n.step == step && n.epoch == g_epoch.load(std::memory_order_acquire)
               ? n.mark : Mark{};
}

// ---- loose items ----
// Consume a mark on the first committed pickup. Despawns without a pickup have no receipt, so keep a bounded
// oldest-first list too. Removing a pickup frees space immediately, even on a long-running server.
class Ground {
public:
    static constexpr size_t kRoom = 16384;
    void add(uint32_t entity, uint64_t reward, uint32_t source) {
        if (!entity || !reward) return;
        std::lock_guard lock(mu_);
        if (reward <= cleared_through_) return;  // a spawn raced world stop or the last listener leaving
        if (auto it = by_entity_.find(entity); it != by_entity_.end()) {
            order_.splice(order_.end(), order_, it->second.place);
            it->second.mark = {reward, source, true};
            return;
        }
        if (by_entity_.size() >= kRoom) {
            by_entity_.erase(order_.front());
            order_.pop_front();
        }
        const auto place = order_.insert(order_.end(), entity);
        by_entity_.emplace(entity, Entry{{reward, source, true}, place});
    }
    Mark find(uint32_t entity) {
        if (!entity) return {};
        std::lock_guard lock(mu_);
        const auto it = by_entity_.find(entity);
        return it == by_entity_.end() ? Mark{} : it->second.mark;
    }
    Mark take(uint32_t entity) {
        if (!entity) return {};
        std::lock_guard lock(mu_);
        const auto it = by_entity_.find(entity);
        if (it == by_entity_.end()) return {};
        const Mark mark = it->second.mark;
        order_.erase(it->second.place);
        by_entity_.erase(it);
        return mark;
    }
    void clear(uint64_t through = 0) {
        std::lock_guard lock(mu_);
        by_entity_.clear();
        order_.clear();
        cleared_through_ = through;
    }
    size_t size() {
        std::lock_guard lock(mu_);
        return by_entity_.size();
    }

private:
    struct Entry {
        Mark mark;
        std::list<uint32_t>::iterator place;
    };
    std::mutex mu_;
    std::unordered_map<uint32_t, Entry> by_entity_;
    std::list<uint32_t> order_;
    uint64_t cleared_through_ = 0;
};
inline Ground& ground() {
    static Ground g;
    return g;
}
inline void forget_marks() {
    g_epoch.fetch_add(1, std::memory_order_acq_rel);
    ground().clear(g_last_reward.load(std::memory_order_acquire));
}
inline void marking(bool enabled) {
    if (g_marking.exchange(enabled, std::memory_order_acq_rel) && !enabled) forget_marks();
}

}  // namespace kitems::gather
