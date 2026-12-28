// SPDX-License-Identifier: MIT
// kiln.ui: one count of the renderer's scenes for everything of Kiln's that needs one (since 1.0). Pure: no game memory, no
// windows.h; host test tests/view_reserve_test.cpp.
//
// The game makes its scenes once, at start, as one fixed set. Two are its own: the world the player sees and the character in
// the inventory. What Kiln had raised that set by belonged to the character previews alone. A second view of the world takes
// one of the same scenes, so both are counted here and no scene is promised twice. The game's own two are never handed out.
#pragma once
#include <algorithm>
#include <array>
#include <cstdint>
#include <mutex>

namespace kui::wview {

inline constexpr uint32_t kStockScenes = 2;  // the world the player sees and the inventory's character
inline constexpr uint32_t kMostScenes = 64;  // the claims counted here; the previews' promotion asks for 32 at most

enum class Use : uint8_t { free, preview, pending, active, retiring };

class Ledger {
public:
    using Ticket = uint64_t;  // 0: none; never used twice, so a ticket of an earlier renderer does nothing
    struct Counts {
        uint32_t scenes = 0;  // what the renderer was made with, the game's own two included
        uint32_t extra = 0;   // of these, for Kiln
        uint32_t previews = 0, pending = 0, active = 0, retiring = 0;
        uint32_t views() const { return pending + active + retiring; }
        uint32_t free() const { return extra > previews + views() ? extra - previews - views() : 0; }
    };

    // A renderer is made with this many scenes. `previews`: how many the character previews may hold (their own rule);
    // `views`: how many second views were reserved. Every claim on the renderer before it is over.
    void opened(uint32_t scenes, uint32_t previews, uint32_t views) {
        std::lock_guard lock(mu_);
        scenes_ = scenes;
        extra_ = scenes > kStockScenes ? std::min(scenes - kStockScenes, kMostScenes) : 0;
        previews_ = previews;
        views_ = views;
        slots_ = {};
    }
    // The caller's description is an upper bound until the renderer reports the actual pool size.
    void constrain(uint32_t made) {
        std::lock_guard lock(mu_);
        scenes_ = std::min(scenes_, made);
        extra_ = scenes_ > kStockScenes ? std::min(scenes_ - kStockScenes, kMostScenes) : 0;
    }
    // 0: no scene left for one more. Nothing else changes.
    Ticket preview() { return take(Use::preview); }
    Ticket view() { return take(Use::pending); }
    // A view's way: pending (being made), then active, then retiring (the game may still draw it), then give(). A view that
    // could not be made goes back from pending with give(). false: the ticket is not in that state (or of an earlier renderer).
    bool commit(Ticket t) { return move(t, Use::pending, Use::active); }
    bool retire(Ticket t) { return move(t, Use::active, Use::retiring); }
    bool give(Ticket t) {
        std::lock_guard lock(mu_);
        Slot* s = find(t);
        if (!s || s->use == Use::active) return false;  // an active view retires first
        *s = {};
        return true;
    }
    Counts counts() const {
        std::lock_guard lock(mu_);
        return count();
    }

private:
    struct Slot {
        Ticket ticket = 0;
        Use use = Use::free;
    };
    mutable std::mutex mu_;
    std::array<Slot, kMostScenes> slots_{};
    uint32_t scenes_ = 0, extra_ = 0, previews_ = 0, views_ = 0;
    Ticket serial_ = 0;

    Slot* find(Ticket t) {
        if (!t) return nullptr;
        for (Slot& s : slots_)
            if (s.ticket == t) return &s;
        return nullptr;
    }
    Counts count() const {
        Counts c{scenes_, extra_, 0, 0, 0, 0};
        for (const Slot& s : slots_) {
            c.previews += s.use == Use::preview;
            c.pending += s.use == Use::pending;
            c.active += s.use == Use::active;
            c.retiring += s.use == Use::retiring;
        }
        return c;
    }
    Ticket take(Use use) {
        std::lock_guard lock(mu_);
        const Counts c = count();
        if (!c.free() || (use == Use::preview ? c.previews >= previews_ : c.views() >= views_)) return 0;
        for (Slot& s : slots_)
            if (s.use == Use::free) return s = {++serial_, use}, s.ticket;
        return 0;
    }
    bool move(Ticket t, Use from, Use to) {
        std::lock_guard lock(mu_);
        Slot* s = find(t);
        if (!s || s->use != from) return false;
        s->use = to;
        return true;
    }
};

}  // namespace kui::wview
