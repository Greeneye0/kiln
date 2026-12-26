// SPDX-License-Identifier: MIT
// kiln.render's model colours (kiln_render.h model_colors_*, 0.2.0-dev.33.28): the part with no Windows and no game
// calls, host-tested (tests/model_colors_test.cpp). What each owner set on an entity, which of them shows, the easing
// and the beat, the two words of the instance data they multiply, and the table the upload tap reads.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <cstring>
#include <cmath>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <vector>

#include "services/kiln_render.h"

namespace kui::mcolor {

// What an instance is multiplied by: three bytes of glow and three of tint, R in the low byte. All 255: as the game
// draws it.
constexpr uint32_t kWhite = 0xFFFFFFu;

struct Dyes {
    std::array<uint32_t, 3> rgb{};
    bool present = false;
    bool operator==(const Dyes&) const = default;
};

struct Packed {
    uint32_t glow = kWhite;
    uint32_t tint = kWhite;
    Dyes dyes{};
    bool as_drawn() const { return glow == kWhite && tint == kWhite && !dyes.present; }
    bool operator==(const Packed&) const = default;
};

inline uint32_t scale_byte(uint32_t a, uint32_t b) { return (a * b + 127u) / 255u; }

// The instance data's tint word is RGBA8 (alpha: ambient occlusion, kept). Its glow word holds the emissive factor in
// bits 8..31; bits 0..7 are other people's.
inline void apply(const Packed& p, uint32_t& tint_word, uint32_t& glow_word) {
    tint_word = scale_byte(tint_word & 0xFFu, p.tint & 0xFFu) | (scale_byte((tint_word >> 8) & 0xFFu, (p.tint >> 8) & 0xFFu) << 8) |
                (scale_byte((tint_word >> 16) & 0xFFu, (p.tint >> 16) & 0xFFu) << 16) | (tint_word & 0xFF000000u);
    glow_word = (glow_word & 0xFFu) | (scale_byte((glow_word >> 8) & 0xFFu, p.glow & 0xFFu) << 8) |
                (scale_byte((glow_word >> 16) & 0xFFu, (p.glow >> 8) & 0xFFu) << 16) |
                (scale_byte(glow_word >> 24, (p.glow >> 16) & 0xFFu) << 24);
}

// The upload scratch record belongs to one instance. Leave the upper bytes for overlays.
inline void apply_dyes(const Dyes& dyes, uint8_t* words) {
    if (dyes.present)
        for (size_t i = 0; i < dyes.rgb.size(); ++i)
            std::memcpy(words + i * sizeof(uint32_t), &dyes.rgb[i], 3);
}

struct Levels {
    Dyes dyes{};
    float v[6] = {1.f, 1.f, 1.f, 1.f, 1.f, 1.f};  // glow r g b, tint r g b
};

inline Packed pack(const Levels& l) {
    const auto byte = [](float x) { return static_cast<uint32_t>(std::clamp(x, 0.f, 1.f) * 255.f + 0.5f); };
    return Packed{byte(l.v[0]) | (byte(l.v[1]) << 8) | (byte(l.v[2]) << 16), byte(l.v[3]) | (byte(l.v[4]) << 8) | (byte(l.v[5]) << 16), l.dyes};
}

inline bool valid(const KilnRenderModelColors* c) {
    if (!c || c->size < sizeof(KilnRenderModelColors) || !c->entity || c->flags > 1) return false;
    if (c->flags && c->size < sizeof(KilnRenderModelDyes)) return false;
    for (int i = 0; i < 3; ++i)
        if (!(c->glow[i] >= 0.f && c->glow[i] <= 1.f) || !(c->tint[i] >= 0.f && c->tint[i] <= 1.f)) return false;
    if (!c->pulse_ms) return true;
    return c->pulse_ms >= 50 && c->pulse_ms <= 65535 && c->pulse_phase_ms < c->pulse_ms && c->pulse_low >= 0.f &&
           c->pulse_low <= 1.f;
}

// One owner's wish for one entity.
struct Want {
    Levels to;
    float low = 1.f;       // the beat's bottom
    uint32_t beat_ms = 0;  // 0: steady
    uint64_t beat_at = 0;  // a moment at the top of a beat
    int32_t priority = 0;
    uint64_t order = 0;  // the later call wins at the same priority

    bool same_look(const Want& o) const {
        return to.dyes == o.to.dyes && std::equal(to.v, to.v + 6, o.to.v) && beat_ms == o.beat_ms && (!beat_ms || low == o.low);
    }
    Levels at(uint64_t now) const {
        Levels l = to;
        if (!beat_ms) return l;
        const double part = static_cast<double>((now - beat_at) % beat_ms) / beat_ms;
        const float share = low + (1.f - low) * static_cast<float>(0.5 + 0.5 * std::cos(part * 6.283185307179586));
        for (int i = 0; i < 3; ++i) l.v[i] *= share;
        return l;
    }
};

// What the owners set, by entity. The shown colours go from what was shown at the last change to the winner's (as the
// game draws it when nobody wants anything), over the changing call's time. Not locked: the caller's.
class Book {
public:
    size_t size() const { return entities_.size(); }

    void set(KilnOwner owner, const KilnRenderModelColors& c, uint64_t now, uint64_t session) {
        Entity& e = entities_[c.entity];
        const Shown before = shown_of(e, now);
        Want w;
        for (int i = 0; i < 3; ++i) {
            w.to.v[i] = c.glow[i];
            w.to.v[3 + i] = c.tint[i];
        }
        if (c.flags && c.size >= sizeof(KilnRenderModelDyes)) {
            w.to.dyes.present = true;
            // colors is the first member of the size-checked Kiln ABI record.
            const auto& extra = reinterpret_cast<const KilnRenderModelDyes&>(c);
            std::copy_n(extra.dyes, w.to.dyes.rgb.size(), w.to.dyes.rgb.begin());
        }
        w.priority = c.priority;
        w.order = ++order_;
        if (c.pulse_ms) {
            w.low = c.pulse_low;
            w.beat_ms = c.pulse_ms;
            w.beat_at = now - c.pulse_phase_ms;
        }
        if (const auto old = e.owners.find(owner); old != e.owners.end() && old->second.same_look(w) && w.beat_ms) {
            // the same beat said again: the clock keeps running unless it is really off (a late message is not)
            const uint64_t off = (w.beat_at % w.beat_ms + w.beat_ms - old->second.beat_at % w.beat_ms) % w.beat_ms;
            if (std::min<uint64_t>(off, w.beat_ms - off) <= kBeatSlackMs) w.beat_at = old->second.beat_at;
        }
        e.owners[owner] = w;
        e.session = session;
        changed(e, before, now, c.fade_ms);
    }

    // The entities something wants drawn otherwise than the game does, in order (for the line that says one doesn't show).
    void coloured(std::vector<KilnEntity>& out) const {
        out.clear();
        for (const auto& [id, e] : entities_) {
            const auto* w = winner(e);
            if (w && (!pack(w->second.to).as_drawn() || (w->second.beat_ms && w->second.low < 1.f))) out.push_back(id);
        }
    }

    bool clear(KilnOwner owner, KilnEntity entity, uint32_t fade_ms, uint64_t now) {
        const auto it = entities_.find(entity);
        if (it == entities_.end()) return false;
        const Shown before = shown_of(it->second, now);
        if (!it->second.owners.erase(owner)) return false;
        changed(it->second, before, now, fade_ms);
        return true;
    }

    bool clear_owner(KilnOwner owner, uint64_t now) {
        bool any = false;
        for (auto& [id, e] : entities_) {
            const Shown before = shown_of(e, now);
            if (!e.owners.erase(owner)) continue;
            changed(e, before, now, 0);
            any = true;
        }
        return any;
    }

    // Entries made in another client world are gone with it; one made before there was a world (0) joins this one.
    void world(uint64_t session) {
        for (auto it = entities_.begin(); it != entities_.end();) {
            if (!it->second.session) it->second.session = session;
            it = it->second.session == session ? std::next(it) : entities_.erase(it);
        }
    }

    // Every entity's colours now. An entity nobody wants anything of, its way back done, is forgotten here.
    void show(uint64_t now, std::unordered_map<KilnEntity, Packed>& out) {
        out.clear();
        for (auto it = entities_.begin(); it != entities_.end();) {
            Entity& e = it->second;
            if (e.owners.empty() && now - e.since >= e.fade_ms) {
                it = entities_.erase(it);
                continue;
            }
            out.emplace(it->first, pack(levels(e, now)));
            ++it;
        }
    }

private:
    // kiln-game-value: not a game value: how far a repeated beat may drift before it is moved (network jitter)
    static constexpr uint64_t kBeatSlackMs = 120;

    struct Entity {
        std::map<KilnOwner, Want> owners;
        Levels from;
        uint64_t since = 0;
        uint32_t fade_ms = 0;
        uint64_t session = 0;
    };
    struct Shown {
        Levels levels;
        KilnOwner owner = 0;
        Want want;
    };

    static const std::pair<const KilnOwner, Want>* winner(const Entity& e) {
        const std::pair<const KilnOwner, Want>* best = nullptr;
        for (const auto& entry : e.owners)
            if (!best || entry.second.priority > best->second.priority ||
                (entry.second.priority == best->second.priority && entry.second.order > best->second.order))
                best = &entry;
        return best;
    }

    static Levels levels(const Entity& e, uint64_t now) {
        const auto* w = winner(e);
        const Levels to = w ? w->second.at(now) : Levels{};
        if (!e.fade_ms || now - e.since >= e.fade_ms) return to;
        const float k = static_cast<float>(now - e.since) / static_cast<float>(e.fade_ms);
        Levels out;
        out.dyes = to.dyes;
        for (int i = 0; i < 6; ++i) out.v[i] = e.from.v[i] + (to.v[i] - e.from.v[i]) * k;
        return out;
    }

    static Shown shown_of(const Entity& e, uint64_t now) {
        Shown s;
        s.levels = levels(e, now);
        if (const auto* w = winner(e)) {
            s.owner = w->first;
            s.want = w->second;
        }
        return s;
    }

    // A call that changed nothing of what shows leaves a running way alone.
    static void changed(Entity& e, const Shown& before, uint64_t now, uint32_t fade_ms) {
        const auto* w = winner(e);
        if (w && before.owner && w->second.same_look(before.want)) return;
        e.from = before.levels;
        e.since = now;
        e.fade_ms = fade_ms;
    }

    std::map<KilnEntity, Entity> entities_;
    uint64_t order_ = 0;
};

// (model instance index) -> what to multiply. Writers are locked (the world thread's stage; a clear can come from the
// main thread); the render thread reads without a lock. One client world draws with one renderer, held beside it.
class Table {
public:
    static constexpr uint32_t kPageSize = 1024, kPages = 16384;  // a model handle's index is 24 bits

    void set(uint32_t index, const Packed& p) { store(index, p.as_drawn() ? 0 : word(p), p.dyes); }
    void remove(uint32_t index) { store(index, 0); }

    bool empty() const noexcept { return used_.load(std::memory_order_relaxed) == 0; }

    bool get(uint32_t index, Packed* out) const noexcept {
        const uint32_t p = index / kPageSize;
        if (p >= kPages) return false;
        const Page* page = dir_[p].load(std::memory_order_acquire);
        const uint64_t w = page ? page->slot[index % kPageSize].load(std::memory_order_acquire) : 0;
        if (!w) return false;
        out->dyes.present = (w & kHasDyes) != 0;
        if (out->dyes.present) {
            const auto& dyes = page->dyes[index % kPageSize];
            for (size_t i = 0; i < 3; ++i) out->dyes.rgb[i] = dyes[i].load(std::memory_order_acquire);
            // A rewrite invalidates the slot first. Never combine colours from two owners.
            if (page->slot[index % kPageSize].load(std::memory_order_acquire) != w) return false;
        } else out->dyes = {};
        out->glow = static_cast<uint32_t>(w) & kWhite;
        out->tint = static_cast<uint32_t>(w >> 24) & kWhite;
        return true;
    }

    // The upload packed the instance at `index` with its colours (render thread), since it got them.
    void saw(uint32_t index) noexcept {
        const uint32_t p = index / kPageSize;
        if (p >= kPages) return;
        if (Page* page = dir_[p].load(std::memory_order_acquire)) page->seen[index % kPageSize].store(1, std::memory_order_relaxed);
    }
    bool was_seen(uint32_t index) const noexcept {
        const uint32_t p = index / kPageSize;
        const Page* page = p < kPages ? dir_[p].load(std::memory_order_acquire) : nullptr;
        return page && page->seen[index % kPageSize].load(std::memory_order_relaxed) != 0;
    }

    void clear() {
        std::lock_guard lk(write_mu_);
        for (auto& page : owned_)
            for (auto& s : page->slot) s.store(0, std::memory_order_release);
        used_.store(0, std::memory_order_release);
    }

private:
    struct Page {
        std::atomic<uint64_t> slot[kPageSize] = {};
        std::atomic<uint8_t> seen[kPageSize] = {};
        std::atomic<uint32_t> dyes[kPageSize][3] = {};
    };
    static uint64_t word(const Packed& p) { return (uint64_t{1} << 63) | (static_cast<uint64_t>(p.tint) << 24) | p.glow; }

    static constexpr uint64_t kHasDyes = uint64_t{1} << 62;
    uint64_t change_ = 0;

    void store(uint32_t index, uint64_t w, const Dyes& dyes = {}) {
        const uint32_t p = index / kPageSize;
        if (p >= kPages) return;
        std::lock_guard lk(write_mu_);
        Page* page = dir_[p].load(std::memory_order_relaxed);
        if (!page) {
            if (!w) return;
            owned_.push_back(std::make_unique<Page>());
            page = owned_.back().get();
            dir_[p].store(page, std::memory_order_release);
        }
        std::atomic<uint64_t>& slot = page->slot[index % kPageSize];
        const uint64_t old = slot.load(std::memory_order_relaxed);
        if (dyes.present) {
            w |= kHasDyes | ((++change_ & 0x3fff) << 48);
            slot.store(0, std::memory_order_release);
            for (size_t i = 0; i < 3; ++i)
                page->dyes[index % kPageSize][i].store(dyes.rgb[i], std::memory_order_release);
        } else if (old == w) return;
        if (!old) page->seen[index % kPageSize].store(0, std::memory_order_relaxed);
        slot.store(w, std::memory_order_release);
        if (!old) used_.fetch_add(1, std::memory_order_release);
        else if (!w) used_.fetch_sub(1, std::memory_order_release);
    }

    std::atomic<Page*> dir_[kPages] = {};
    std::vector<std::unique_ptr<Page>> owned_;  // under write_mu_
    std::mutex write_mu_;
    std::atomic<uint32_t> used_{0};
};

// The model instance each coloured entity is drawn with (world thread only). `mark` is called for every instance whose
// colours changed: the renderer packs it again and the tap sees the new ones.
class Drawn {
public:
    explicit Drawn(Table& table) : table_(table) {}

    // kiln-game-value: not a game value: how many users of a freed place are looked for (it is looked at every step)
    static constexpr uint32_t kNextUsers = 3;

    uint32_t count() const { return static_cast<uint32_t>(by_entity_.size()); }

    // The entity's own model now: handle 0 = none.
    template <typename Mark>
    void observe(KilnEntity e, uintptr_t renderer, uint32_t handle, const Packed& p, Mark&& mark) {
        auto it = by_entity_.find(e);
        if (it != by_entity_.end() && (it->second.handle != handle || it->second.renderer != renderer)) {
            drop(e, mark);  // another instance now: the old one is as the game draws it again, if it still lives
            it = by_entity_.end();
        }
        if (!handle || !renderer) return;
        const uint32_t index = handle & 0x00FFFFFFu;
        if (it == by_entity_.end()) {
            if (p.as_drawn()) return;
            if (const auto held = by_index_.find(index); held != by_index_.end()) by_entity_.erase(held->second);
            it = by_entity_.emplace(e, Instance{renderer, handle, Packed{}}).first;
            by_index_[index] = e;
        }
        if (it->second.packed == p) return;
        it->second.packed = p;
        table_.set(index, p);
        mark(renderer, handle);
        if (p.as_drawn()) {
            by_index_.erase(index);
            by_entity_.erase(it);
        }
    }

    // The entity's colours are on an instance that has been packed with them.
    bool shows(KilnEntity e) const {
        const auto it = by_entity_.find(e);
        return it != by_entity_.end() && table_.was_seen(it->second.handle & 0x00FFFFFFu);
    }

    // Entities no longer wanted are unmarked and forgotten.
    template <typename Wanted, typename Mark>
    void keep(Wanted&& wanted, Mark&& mark) {
        std::vector<KilnEntity> gone;
        for (const auto& [e, i] : by_entity_)
            if (!wanted(e)) gone.push_back(e);
        for (const KilnEntity e : gone) drop(e, mark);
    }

    // Instances whose model is gone: forgotten. Their place may be another model's already, packed with these colours
    // before this step; one that does not move would keep them. `mark` is called with the handles its next users have
    // (the generation is the handle's top byte): the caller marks the one that lives.
    template <typename Alive, typename Mark>
    void prune(Alive&& alive, Mark&& mark) {
        std::vector<KilnEntity> gone;
        for (const auto& [e, i] : by_entity_)
            if (!alive(i.renderer, i.handle)) gone.push_back(e);
        for (const KilnEntity e : gone)
            drop(e, [&](uintptr_t renderer, uint32_t handle) {
                for (uint32_t next = 1; next <= kNextUsers; ++next) mark(renderer, handle + (next << 24));
            });
    }

    void clear() {
        by_entity_.clear();
        by_index_.clear();
        table_.clear();
    }

private:
    struct Instance {
        uintptr_t renderer;
        uint32_t handle;
        Packed packed;
    };

    template <typename Mark>
    void drop(KilnEntity e, Mark&& mark) {
        const auto it = by_entity_.find(e);
        if (it == by_entity_.end()) return;
        const Instance i = it->second;
        const uint32_t index = i.handle & 0x00FFFFFFu;
        by_entity_.erase(it);
        by_index_.erase(index);
        table_.remove(index);
        mark(i.renderer, i.handle);
    }

    Table& table_;
    std::unordered_map<KilnEntity, Instance> by_entity_;
    std::unordered_map<uint32_t, KilnEntity> by_index_;
};

}  // namespace kui::mcolor
