// SPDX-License-Identifier: MIT
// kiln.ui: the pure half of whole-character overlays on model instances (overlay.cpp): whose layers a character has, which
// instances are drawn for it, the per-instance reference the upload tap reads, and the bytes the tap writes.
// No windows.h, no game memory, no Vulkan: host tests (tests/overlay_core_test.cpp).
#pragma once
#include <atomic>
#include <cstdint>
#include <cstring>
#include <map>
#include <memory>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "mesh_glow_core.h"
#include "overlay_patch.h"
#include "overlay_store_core.h"

namespace kui::ovl {

// ---- the reference an instance carries --------------------------------------------------------------------------------
// 0: none. Otherwise the table page's bindless slot and the character's row in it.
constexpr uint32_t kRefValid = 0x80000000u;
constexpr uint32_t make_ref(uint32_t slot, uint32_t row) { return kRefValid | ((slot & 0x7FFFu) << 8) | (row & 0xFFu); }
constexpr uint32_t ref_slot(uint32_t ref) { return (ref >> 8) & 0x7FFFu; }
constexpr uint32_t ref_row(uint32_t ref) { return ref & 0xFFu; }

// What the upload tap writes into one instance record, on the render thread.
//  - Without the overlay linked into the shaders this is the glow alone, as before overlays existed.
//  - With it: a reference goes into the top bytes of the three tint words, behind the tag (any glow bit). A character
//    with layers and no glow gets the tag alone: intensity 0, which the glow's block reads as off. A glow without layers
//    zeroes the three bytes, since its bits tag the instance too and the game may have values of its own there.
inline void write_instance(uint8_t* data, uint32_t member3_at, uint32_t member4_at, uint32_t tint_at, mglow::PackedGlow glow,
                           uint32_t ref, bool linked) {
    if (!glow.active() && !(linked && ref)) return;
    uint32_t m3 = 0, m4 = 0;
    std::memcpy(&m3, data + member3_at, 4);
    std::memcpy(&m4, data + member4_at, 4);
    glow.apply_to_words(m3, m4);
    if (linked && ref && !glow.active()) {
        m3 = (m3 & ~mesh_glow::kMember3GlowMask) | (1u << mesh_glow::kMember3GlowShift);
        m4 &= ~mesh_glow::kMember4GlowMask;
    }
    std::memcpy(data + member3_at, &m3, 4);
    std::memcpy(data + member4_at, &m4, 4);
    if (!linked) return;
    uint32_t tint[3];
    std::memcpy(tint, data + tint_at, sizeof tint);
    for (uint32_t& word : tint) word &= (1u << overlay_patch::kRefShift) - 1u;
    if (ref) {
        const uint32_t slot = ref_slot(ref);
        tint[0] |= (slot & 0xFFu) << overlay_patch::kRefShift;
        tint[1] |= ((slot >> 8) << overlay_patch::kRefShift) | overlay_patch::kRefHasOverlay;
        tint[2] |= ref_row(ref) << overlay_patch::kRefShift;
    }
    std::memcpy(data + tint_at, tint, sizeof tint);
}

// The renderer's instance index -> its reference. One writer (the world thread), any reader (the render thread), no scan
// and no cap: pages are made when an index in them is first marked and never move.
class RefTable {
public:
    static constexpr uint32_t kPageSize = 1024, kPages = 16384;  // a model handle's index is 24 bits

    void set(uint32_t index, uint32_t ref) {
        const uint32_t p = index / kPageSize;
        if (p >= kPages) return;
        Page* page = dir_[p].load(std::memory_order_relaxed);
        if (!page) {
            if (!ref) return;
            owned_.push_back(std::make_unique<Page>());
            page = owned_.back().get();
            dir_[p].store(page, std::memory_order_release);
        }
        std::atomic<uint32_t>& slot = page->ref[index % kPageSize];
        const uint32_t old = slot.load(std::memory_order_relaxed);
        if (old == ref) return;
        slot.store(ref, std::memory_order_release);
        if (!old) used_.fetch_add(1, std::memory_order_release);
        else if (!ref) used_.fetch_sub(1, std::memory_order_release);
    }

    uint32_t get(uint32_t index) const noexcept {
        const uint32_t p = index / kPageSize;
        if (p >= kPages) return 0;
        const Page* page = dir_[p].load(std::memory_order_acquire);
        return page ? page->ref[index % kPageSize].load(std::memory_order_acquire) : 0;
    }

    bool empty() const noexcept { return used_.load(std::memory_order_relaxed) == 0; }

    void clear() {
        for (auto& page : owned_)
            for (auto& r : page->ref) r.store(0, std::memory_order_release);
        used_.store(0, std::memory_order_release);
    }

private:
    struct Page {
        std::atomic<uint32_t> ref[kPageSize] = {};
    };
    std::atomic<Page*> dir_[kPages] = {};
    std::vector<std::unique_ptr<Page>> owned_;  // the writer's
    std::atomic<uint32_t> used_{0};
};

// ---- whose layers a character has -------------------------------------------------------------------------------------
// Guarded by the caller. Each entry remembers the client world it was set in: entity ids of another one mean nothing.
class Book {
public:
    // Replaces this owner's layers on a character; empty takes them off. True if anything changed.
    bool set(KilnOwner owner, KilnEntity entity, uint64_t session, std::vector<ovstore::Layer> layers) {
        if (layers.empty()) return erase(owner, entity);
        by_entity_[entity][owner] = Entry{session, std::move(layers)};
        return true;
    }

    // Every entity this owner had layers on, now without them, appended to `changed`.
    void clear_owner(KilnOwner owner, std::vector<KilnEntity>& changed) {
        drop_if([&](KilnOwner o, const Entry&) { return o == owner; }, changed);
    }

    // What was set in another client world.
    void keep_session(uint64_t session, std::vector<KilnEntity>& changed) {
        drop_if([&](KilnOwner, const Entry& e) { return e.session != session; }, changed);
    }

    // Every owner's layers on a character, bottom first: owners by id, each owner's in its own order.
    std::vector<ovstore::Layer> merged(KilnEntity entity) const {
        std::vector<ovstore::Layer> out;
        const auto it = by_entity_.find(entity);
        if (it == by_entity_.end()) return out;
        for (const auto& [_, e] : it->second) out.insert(out.end(), e.layers.begin(), e.layers.end());
        return out;
    }

    std::vector<KilnEntity> entities() const {
        std::vector<KilnEntity> out;
        out.reserve(by_entity_.size());
        for (const auto& [e, _] : by_entity_) out.push_back(e);
        return out;
    }

    size_t size() const { return by_entity_.size(); }

private:
    struct Entry {
        uint64_t session = 0;
        std::vector<ovstore::Layer> layers;
    };

    bool erase(KilnOwner owner, KilnEntity entity) {
        const auto it = by_entity_.find(entity);
        if (it == by_entity_.end() || !it->second.erase(owner)) return false;
        if (it->second.empty()) by_entity_.erase(it);
        return true;
    }

    template <typename Pred>
    void drop_if(Pred&& pred, std::vector<KilnEntity>& changed) {
        for (auto it = by_entity_.begin(); it != by_entity_.end();) {
            const size_t n = std::erase_if(it->second, [&](const auto& kv) { return pred(kv.first, kv.second); });
            if (n) changed.push_back(it->first);
            it = it->second.empty() ? by_entity_.erase(it) : std::next(it);
        }
    }

    std::map<KilnEntity, std::map<KilnOwner, Entry>> by_entity_;
};

// ---- the instances drawn for those characters -------------------------------------------------------------------------
// World thread only. An entity is drawn as the models of its equipment slots, or as its own model (which for an attached
// item or a hat carries its wearer's reference).
constexpr uint32_t kOwnModel = 0xFFFFFFFFu;

class Tracker {
public:
    explicit Tracker(RefTable& table) : table_(table) {}

    uint32_t count() const { return static_cast<uint32_t>(applied_.size()); }
    bool has_character(KilnEntity character) const {
        const auto it = per_character_.find(character);
        return it != per_character_.end() && it->second != 0;
    }

    // The characters whose own body a stage drew; the others are read another way (observe's `fallback`).
    void drawn_by_stages(std::unordered_set<KilnEntity>& out) const {
        for (const auto& [key, a] : applied_)
            if (!a.fallback && key.first == a.character) out.insert(a.character);
    }

    // The model drawn for (entity, slot) on behalf of `character`, with that character's reference now (0: not ready).
    // A handle of 0 is nothing drawn there. `fallback`: the handle was read outside the stage that draws it, so it gives
    // way to whatever a stage saw: it replaces no fresh entry of the same key and takes no index from another one.
    void observe(KilnEntity entity, uint32_t slot, KilnEntity character, uintptr_t renderer, uint32_t handle, uint32_t ref,
                 uint64_t step, std::vector<mglow::DirtyMark>& marks, bool fallback = false) {
        const Key key{entity, slot};
        if (fallback) {
            const auto own = applied_.find(key);
            if (own != applied_.end() && !own->second.fallback && step <= own->second.seen_step + 1) return;
        }
        if (!handle || !renderer) return drop(key, marks);
        const uint32_t index = handle & 0x00FFFFFFu;
        if (const auto held = by_index_.find(index); held != by_index_.end() && held->second != key) {
            Applied& other = applied_.at(held->second);
            if (other.handle == handle && other.renderer == renderer && other.character == character) {
                // one instance under two names (an equipment slot and the own model): it stays under the first
                other.seen_step = step;
                other.fallback = other.fallback && fallback;
                apply(other, ref, marks);
                return drop(key, marks);  // what this key drew before
            }
            if (fallback) return drop(key, marks);
            // the index passed to another instance since its last owner was seen: that owner no longer has it
            forget(held->second);
        }
        auto it = applied_.find(key);
        if (it != applied_.end() && (it->second.handle != handle || it->second.renderer != renderer)) {
            drop(key, marks);  // unmarks the old instance if it still lives
            it = applied_.end();
        }
        if (it == applied_.end()) {
            it = applied_.emplace(key, Applied{renderer, handle, index, character, 0, step, fallback}).first;
            by_index_[index] = key;
            ++per_character_[character];
        } else if (it->second.character != character) {
            --per_character_[it->second.character];
            ++per_character_[character];
            it->second.character = character;
        }
        it->second.seen_step = step;
        it->second.fallback = fallback;
        apply(it->second, ref, marks);
    }

    // Once a step: every instance of a character that has no layers left is unmarked and forgotten; the others get the
    // character's current reference. Entries drawn as their own model and not seen for a whole step are dropped too
    // (detached, despawned, out of range); equipment slots stay until the game writes them again or the model dies.
    template <typename IsTarget, typename RefOf>
    void refresh(uint64_t step, IsTarget&& is_target, RefOf&& ref_of, std::vector<mglow::DirtyMark>& marks) {
        std::vector<Key> gone;
        for (auto& [key, a] : applied_) {
            if (!is_target(a.character) || (key.second == kOwnModel && step > a.seen_step + 1)) gone.push_back(key);
            else apply(a, ref_of(a.character), marks);
        }
        for (const Key& key : gone) drop(key, marks);
    }

    // Instances whose model is gone: forgotten without a mark.
    template <typename Alive>
    void prune_dead(Alive&& alive) {
        std::vector<Key> gone;
        for (const auto& [key, a] : applied_)
            if (!alive(a.renderer, a.handle)) gone.push_back(key);
        for (const Key& key : gone) forget(key);
    }

    // Another client world: its instances are not these.
    void clear() {
        applied_.clear();
        by_index_.clear();
        per_character_.clear();
        table_.clear();
    }

private:
    using Key = std::pair<KilnEntity, uint32_t>;
    struct Applied {
        uintptr_t renderer = 0;
        uint32_t handle = 0, index = 0;
        KilnEntity character = 0;
        uint32_t ref = 0;
        uint64_t seen_step = 0;
        bool fallback = false;
    };

    void apply(Applied& a, uint32_t ref, std::vector<mglow::DirtyMark>& marks) {
        if (a.ref == ref) return;
        a.ref = ref;
        table_.set(a.index, ref);
        marks.push_back({a.renderer, a.handle});
    }

    void drop(const Key& key, std::vector<mglow::DirtyMark>& marks) {
        const auto it = applied_.find(key);
        if (it == applied_.end()) return;
        if (it->second.ref) marks.push_back({it->second.renderer, it->second.handle});
        forget(key);
    }

    void forget(const Key& key) {
        const auto it = applied_.find(key);
        if (it == applied_.end()) return;
        const Applied& a = it->second;
        if (a.ref) table_.set(a.index, 0);
        if (const auto held = by_index_.find(a.index); held != by_index_.end() && held->second == key) by_index_.erase(held);
        if (const auto n = per_character_.find(a.character); n != per_character_.end() && --n->second == 0) per_character_.erase(n);
        applied_.erase(it);
    }

    RefTable& table_;
    std::map<Key, Applied> applied_;
    std::unordered_map<uint32_t, Key> by_index_;
    std::unordered_map<KilnEntity, uint32_t> per_character_;
};

}  // namespace kui::ovl
