// SPDX-License-Identifier: MIT
// kiln.npcai: from how much of its sight a foe sees one player or creature. What mods set (Settings, tick thread) and
// what the hook reads (Published, any thread). Nothing of Windows or the game in it.
//
// The hook runs once for each foe and each candidate near it, on the game's job threads. It takes no lock, allocates
// nothing and counts no reference: one atomic load while nothing is set, else a probe of a small open-addressed table
// of 64-bit atomics, an entity and its factor in one, so a reader never sees a half-written pair.
#pragma once
#include <algorithm>
#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <limits>
#include <map>
#include <memory>
#include <utility>
#include <vector>

namespace npcai_sight {

class Published {
public:
    // Any thread: what counts for this entity, 1 without a setting.
    float factor(uint32_t entity) const {
        const Table* table = live_.load(std::memory_order_acquire);
        if (!table || !entity) return 1.0f;
        for (uint32_t i = hash(entity) & table->mask, n = 0; n <= table->mask; i = (i + 1) & table->mask, ++n) {
            const uint64_t slot = table->slots[i].load(std::memory_order_acquire);
            if (!slot) return 1.0f;
            if (static_cast<uint32_t>(slot >> 32) == entity) return std::bit_cast<float>(static_cast<uint32_t>(slot));
        }
        return 1.0f;
    }

    // Any thread: the entity is being destroyed; whoever gets its id next is seen as the game says. The caller marks its
    // Life dead first. Both sides (this and step) store, then load what the other stored, seq_cst: one of them sees it.
    void forget(uint32_t entity) {
        const Table* table = live_.load(std::memory_order_seq_cst);
        if (!table || !entity) return;
        for (uint32_t i = hash(entity) & table->mask, n = 0; n <= table->mask; i = (i + 1) & table->mask, ++n) {
            uint64_t slot = table->slots[i].load(std::memory_order_acquire);
            if (!slot) return;
            if (static_cast<uint32_t>(slot >> 32) != entity) continue;
            // the slot stays taken, so what was put behind it is still found
            table->slots[i].compare_exchange_strong(slot, pack(entity, 1.0f), std::memory_order_acq_rel);
            return;
        }
    }

    // Tick thread. Each entity once, no entity 0. An empty list: nothing is read any more.
    void publish(const std::vector<std::pair<uint32_t, float>>& factors) {
        const Table* now = live_.load(std::memory_order_relaxed);
        if (factors.empty()) {
            live_.store(nullptr, std::memory_order_release);
            return;
        }
        Table* next = spare(factors.size(), now);
        for (uint32_t i = 0; i <= next->mask; ++i) next->slots[i].store(0, std::memory_order_relaxed);
        for (const auto& [entity, factor] : factors) {
            uint32_t i = hash(entity) & next->mask;
            while (next->slots[i].load(std::memory_order_relaxed)) i = (i + 1) & next->mask;
            next->slots[i].store(pack(entity, factor), std::memory_order_release);
        }
        live_.store(next, std::memory_order_seq_cst);
    }

    bool any() const { return live_.load(std::memory_order_acquire) != nullptr; }

private:
    struct Table {
        explicit Table(size_t size) : mask(static_cast<uint32_t>(size - 1)), slots(std::make_unique<std::atomic<uint64_t>[]>(size)) {}
        uint32_t mask;
        std::unique_ptr<std::atomic<uint64_t>[]> slots;
    };

    static uint64_t pack(uint32_t entity, float factor) { return uint64_t{entity} << 32 | std::bit_cast<uint32_t>(factor); }
    static uint32_t hash(uint32_t entity) {
        const uint32_t x = entity * 0x9e3779b1u;
        return x ^ x >> 15;
    }

    // A table that isn't the live one and stays at most half full. Tables are kept, never freed: a reader that comes late
    // still reads whole slots, of this step or the next. Each new one is twice the last, so there are only a few.
    Table* spare(size_t entries, const Table* live) {
        const size_t need = std::bit_ceil(std::max<size_t>(16, entries * 2));
        for (const auto& table : tables_)
            if (table.get() != live && table->mask + size_t{1} >= need) return table.get();
        tables_.push_back(std::make_unique<Table>(need));
        return tables_.back().get();
    }

    std::atomic<const Table*> live_{nullptr};
    std::vector<std::unique_ptr<Table>> tables_;
};

// What counts for one entity: all owners' factors multiplied, as the game does with sneaking, night and water, so each
// owner's share stays true of whatever else counts. `until`: when the first of them runs out; 0: none does.
struct Total {
    float factor = 1.0f;
    uint64_t until = 0;
};

// Tick thread. `Life` is the owner's token for "this entity still lives" (a pointer to a record with an atomic `alive`).
template <class Life>
class Settings {
public:
    struct Setting {
        float factor;
        uint64_t until;  // ms; 0: until taken back
        Life life;
        bool counts(uint64_t now) const { return (!until || until > now) && life->alive.load(std::memory_order_acquire); }
    };

    void set(uint32_t entity, uint32_t owner, Setting setting) {
        all_[Key{entity, owner}] = std::move(setting);
        dirty_ = true;
    }
    void take_back(uint32_t entity, uint32_t owner) { dirty_ |= all_.erase(Key{entity, owner}) != 0; }
    void release(uint32_t owner) {
        dirty_ |= std::erase_if(all_, [owner](const auto& one) { return one.first.second == owner; }) != 0;
    }
    void clear() {
        all_.clear();
        dirty_ = false;
    }
    bool empty() const { return all_.empty(); }

    const Setting* mine(uint32_t entity, uint32_t owner, uint64_t now) const {
        const auto it = all_.find(Key{entity, owner});
        return it != all_.end() && it->second.counts(now) ? &it->second : nullptr;
    }

    Total total(uint32_t entity, uint64_t now) const {
        Total out;
        double product = 1;
        for (auto it = all_.lower_bound(Key{entity, 0}); it != all_.end() && it->first.first == entity; ++it) {
            if (!it->second.counts(now)) continue;
            product *= it->second.factor;
            if (it->second.until && (!out.until || it->second.until < out.until)) out.until = it->second.until;
        }
        // never infinite: 0 metres times infinity is no number, and the game takes that as "in sight"
        out.factor = static_cast<float>(std::min<double>(product, std::numeric_limits<float>::max()));
        return out;
    }

    // Once a step: drops what ran out or whose entity is gone, and gives the hook the new factors when something changed.
    template <class Exists>
    void step(uint64_t now, Exists&& exists, Published& published) {
        dirty_ |= std::erase_if(all_, [&](const auto& one) { return !one.second.counts(now) || !exists(one.first.first); }) != 0;
        if (!dirty_) return;
        dirty_ = false;
        factors_.clear();
        for (auto it = all_.begin(); it != all_.end(); it = all_.upper_bound(Key{it->first.first, std::numeric_limits<uint32_t>::max()}))
            factors_.emplace_back(it->first.first, total(it->first.first, now).factor);
        published.publish(factors_);
        // an entity destroyed while the list was made: its destroy looked at the old table
        for (const auto& [key, setting] : all_)
            if (!setting.life->alive.load(std::memory_order_seq_cst)) published.forget(key.first);
    }

private:
    using Key = std::pair<uint32_t, uint32_t>;  // entity, owner
    std::map<Key, Setting> all_;
    std::vector<std::pair<uint32_t, float>> factors_;
    bool dirty_ = false;
};

}  // namespace npcai_sight
