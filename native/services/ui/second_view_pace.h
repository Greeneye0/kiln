// SPDX-License-Identifier: MIT
// kiln.ui: how often and how large a second view of the world is drawn, and when its terrain is there (since 1.0). Pure; host
// test tests/second_view_test.cpp. The terrain's waiting times after Town Portals 2.0.14, Copyright (c) 2026 GreeneyeDS.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <utility>

#include "second_view_lens.h"

namespace kui::wview {

// The next drawing, `step` game frames after this one. The game renews its shadow maps in turn, by the frame's number: with
// three or more of them an even step meets the same ones each time and leaves the others old. Every fourth drawing of such a
// step comes one frame later.
inline uint32_t after(uint32_t step, uint32_t shadow_maps, uint64_t drawings) {
    return step + (step > 1 && !(step & 1) && shadow_maps >= 3 && drawings % 4 == 3);
}

// Size first, then the rate, then a picture that stands still. Fed with the game's own time stamps; a time that is not
// known changes nothing.
class Pace {
public:
    static constexpr uint32_t kSamples = 6;      // drawings looked at together
    static constexpr uint32_t kStep = 64;        // the drawn width goes in these steps, pixels
    static constexpr uint32_t kStill = 60;       // game frames between two drawings of a still picture
    static constexpr uint32_t kSlowest = 9;      // the last rate before that
    static constexpr float kOver = 1.10f, kUnder = 0.70f, kFits = 0.95f;
    static constexpr uint32_t kPatience = 3;

    // What the mod asks for. Another size or wish starts from there; the budget alone does not.
    void ask(uint32_t width, uint32_t height, float scale, uint32_t every, float budget_ms, bool fixed) {
        const bool same = width == width_ && height == height_ && scale == most_ && every == asked_ && fixed == fixed_;
        width_ = width, height_ = height, most_ = scale, asked_ = every, budget_ = budget_ms, fixed_ = fixed;
        // the smallest part: as many pixels as 256 x 256, in the picture's shape
        const float least = float(kSmallest) / std::sqrt(float(width) * float(height));
        least_ = std::min(most_, least);
        if (same) return;
        columns_ = columns(most_);
        every_ = asked_;
        reset();
    }
    float scale() const { return columns_ == columns(most_) ? most_ : std::max(least_, float(columns_) / float(width_)); }
    uint32_t every() const { return every_; }
    bool still() const { return every_ >= kStill && asked_ < kStill; }
    float drawing_ms() const { return known_; }  // negative: unknown

    // One drawing's time on the graphics card and the time the player's frame has left (negative: not known, or the card
    // has none to spare). Both in milliseconds. True: size or rate changed.
    bool sample(float drawing_ms, float free_ms) {
        if (!(drawing_ms >= 0) || !std::isfinite(drawing_ms)) return false;
        known_ = known_ < 0 ? drawing_ms : known_ + (drawing_ms - known_) * 0.25f;
        if (fixed_) return false;
        sum_ += drawing_ms;
        worst_free_ = free_ms > 0 ? std::min(worst_free_, free_ms) : worst_free_;
        frees_ += free_ms > 0;
        if (++count_ < kSamples) return false;
        const float mean = sum_ / float(count_);
        // Its share of every frame, and, where the screen sets the pace, never more in one frame than that frame has left.
        float allowed = budget_ * float(every_);
        if (frees_ == count_) allowed = std::min(allowed, std::max(budget_, worst_free_ * 0.8f));
        sum_ = 0, count_ = 0, frees_ = 0, worst_free_ = 1e9f;
        if (mean > allowed * kOver) {
            good_ = 0;
            return less(mean, allowed);
        }
        if (std::exchange(grew_, false)) patience_ = kPatience;  // the last step up was right
        // three times in a row, and after a step up that was wrong twice as long each time
        good_ = mean < allowed * kUnder ? good_ + 1 : 0;
        return good_ >= patience_ && more(mean, allowed);
    }

private:
    uint32_t width_ = 0, height_ = 0, asked_ = 0, every_ = 0, columns_ = 0, count_ = 0, frees_ = 0, good_ = 0, patience_ = kPatience;
    float most_ = 0, least_ = 0, budget_ = 0, sum_ = 0, worst_free_ = 1e9f, known_ = -1;
    bool fixed_ = false, grew_ = false;

    uint32_t columns(float scale) const { return std::max(1u, uint32_t(std::lround(float(width_) * scale))); }
    void reset() {
        count_ = frees_ = good_ = 0, patience_ = kPatience, sum_ = 0, worst_free_ = 1e9f, known_ = -1, grew_ = false;
    }
    bool less(float mean, float allowed) {
        if (grew_) patience_ = std::min(48u, patience_ * 2), grew_ = false;
        const uint32_t least = columns(least_);
        if (columns_ > least) {
            // the time goes with the pixels: the root of what is too much, one step at least and a third at most
            const float part = std::clamp(std::sqrt(allowed / mean), 0.67f, 1.f);
            uint32_t next = uint32_t(float(columns_) * part) / kStep * kStep;
            if (next >= columns_) next = columns_ > kStep ? columns_ - kStep : least;
            columns_ = std::max(next, least);
            return known_ = -1, true;
        }
        if (every_ >= kStill) return false;
        every_ = every_ + 2 > std::max(kSlowest, asked_) ? std::max(kStill, asked_) : (every_ + 2) | 1u;
        return known_ = -1, true;
    }
    // Only a step that should fit: more pixels cost at most as much more as they are.
    bool more(float mean, float allowed) {
        good_ = 0;
        if (every_ > asked_) {
            const uint32_t next = every_ >= kStill ? std::max(kSlowest, asked_) : std::max(asked_, every_ - 2);
            if (mean > budget_ * float(next) * kFits) return false;
            every_ = next;
        } else if (columns_ < columns(most_)) {
            const uint32_t next = std::min(columns(most_), (columns_ / kStep + 1) * kStep);
            const float grows = float(next) / float(columns_);
            if (mean * grows * grows > allowed * kFits) return false;
            columns_ = next;
        } else {
            return false;
        }
        grew_ = true;
        known_ = -1;
        return true;
    }
};

// The game's tree of terrain bricks for one scene, as its own code reads it.
struct Tree3 {
    bool there = false;
    float factor = 0;            // how coarse the tree is now; it works itself down
    uint64_t free = 0, total = 0;
};

// Whether the terrain of a place is there. Bricks that are still coarse when the first meshes are made of them leave walls
// flat for good, so the scene's mesher waits until the tree stands still.
class Settling {
public:
    static constexpr uint64_t kLeast = 2000, kStillFor = 1500, kMost = 90000;  // milliseconds
    static constexpr uint64_t kFullFor = 1000, kAnyway = 6000, kUnfinished = 4000, kCoarse = 20000;
    static constexpr uint32_t kFullDrawings = 20;

    void begin(uint64_t now) { *this = {}, begun_ = moved_ = now; }
    void tree(uint64_t now, const Tree3& t) {
        if (tree_at_) return;
        const uint64_t drift = t.free > last_.free ? t.free - last_.free : last_.free - t.free;
        const bool empty = t.total && t.free >= t.total - t.total / 50;
        if (!t.there || !t.total || std::fabs(t.factor - last_.factor) > 0.02f || drift > t.total / 400 || empty) moved_ = now;
        if (t.there != last_.there || std::fabs(t.factor - last_.factor) > 0.02f || drift > t.total / 400) last_ = t;
        if ((now - begun_ >= kLeast && now - moved_ >= kStillFor) || now - begun_ >= kMost) {
            tree_at_ = std::max<uint64_t>(now, 1);
            timed_out_ = now - moved_ < kStillFor;
        }
    }
    // `full`: the game says of this drawing that nothing it wanted was missing.
    void drew(uint64_t now, bool full) {
        full_ = full ? full_ + 1 : 0;
        if (tree_at_ && !ready_ && full_ && now - tree_at_ >= kFullFor && full_ >= kFullDrawings) ready_ = true;
        if (tree_at_ && !ready_ && now - tree_at_ >= (full_ ? kAnyway : kAnyway + kUnfinished)) ready_ = true;
    }
    bool hold() const { return !tree_at_; }  // the mesher waits
    bool ready() const { return ready_; }
    bool shows(uint64_t now) const { return ready_ || now - begun_ >= kCoarse; }
    bool timed_out() const { return timed_out_; }
    uint64_t waited(uint64_t now) const { return now - begun_; }

private:
    uint64_t begun_ = 0, moved_ = 0, tree_at_ = 0;
    Tree3 last_{};
    uint32_t full_ = 0;
    bool ready_ = false, timed_out_ = false;
};

}  // namespace kui::wview
