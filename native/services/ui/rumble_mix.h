// SPDX-License-Identifier: MIT
// kiln.ui.input's rumble (kiln_ui_input.h rumble_play .., kiln#251): the effects mods and Kiln play on the controllers'
// two motors, and what each controller's motors run at. Plain C++20 without Windows calls (tests/rumble_mix_test.cpp);
// rumble.cpp holds the lock, the clock, the timer and the XInputSetState calls.
//
// An effect: a controller (0..3, resolved before it gets here), both motors' strengths (0..1), a start and an end
// (end 0: until stopped), optionally fading linearly to 0 by its end. A controller's motors run at the strongest
// effect's value, each motor on its own (two effects never add up past what one asks). An effect is gone at its end,
// at stop, or when its owner's effects are stopped.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace kui::rumble {

inline constexpr uint32_t kControllers = 4;
inline constexpr uint32_t kFade = 1;  // KILN_UI_RUMBLE_FADE

// 0..1, anything not a number refused before (play's caller)
inline float clamp01(float v) { return v < 0.f ? 0.f : v > 1.f ? 1.f : v; }

// XInput's motor speed, 0..65535
inline uint16_t speed(float v) { return static_cast<uint16_t>(std::lround(clamp01(v) * 65535.f)); }

struct Motors {
    float low = 0.f, high = 0.f;
    bool operator==(const Motors&) const = default;
};

struct Effect {
    uint64_t handle = 0;
    uint64_t owner = 0;
    uint32_t controller = 0;
    uint32_t flags = 0;
    float low = 0.f, high = 0.f;
    uint64_t start_ms = 0;
    uint64_t end_ms = 0;  // 0: until stopped

    // the strengths at `now` (a fade's share left), before its end
    Motors at(uint64_t now) const {
        if (!(flags & kFade) || end_ms <= start_ms) return {low, high};
        if (now >= end_ms) return {};
        const float left = static_cast<float>(end_ms - now) / static_cast<float>(end_ms - start_ms);
        return {low * left, high * left};
    }
    bool over(uint64_t now) const { return end_ms != 0 && now >= end_ms; }
};

class Mix {
    std::vector<Effect> effects_;
    uint64_t next_ = 0;

public:
    // A new effect; its handle (never 0, never reused in a Mix's life).
    uint64_t play(uint64_t owner, uint32_t controller, float low, float high, uint64_t now, uint32_t duration_ms, uint32_t flags) {
        Effect e;
        e.handle = ++next_;
        e.owner = owner;
        e.controller = controller < kControllers ? controller : 0;
        e.flags = flags;
        e.low = clamp01(low);
        e.high = clamp01(high);
        e.start_ms = now;
        e.end_ms = duration_ms ? now + duration_ms : 0;
        effects_.push_back(e);
        return e.handle;
    }

    // The effect's controller when it was playing (and is now stopped), else -1.
    int stop(uint64_t handle) {
        for (auto it = effects_.begin(); it != effects_.end(); ++it)
            if (it->handle == handle) {
                const int c = static_cast<int>(it->controller);
                effects_.erase(it);
                return c;
            }
        return -1;
    }

    // Stops every effect of `owner` (0: everyone's); how many.
    size_t stop_owner(uint64_t owner) {
        const size_t before = effects_.size();
        std::erase_if(effects_, [&](const Effect& e) { return owner == 0 || e.owner == owner; });
        return before - effects_.size();
    }

    // Drops the effects that ended by `now`.
    void expire(uint64_t now) {
        std::erase_if(effects_, [&](const Effect& e) { return e.over(now); });
    }

    bool playing(uint64_t handle, uint64_t now) const {
        for (const auto& e : effects_)
            if (e.handle == handle) return !e.over(now);
        return false;
    }

    // Controller c's motors at `now`: each the strongest of its live effects.
    Motors motors(uint32_t c, uint64_t now) const {
        Motors m;
        for (const auto& e : effects_) {
            if (e.controller != c || e.over(now)) continue;
            const Motors v = e.at(now);
            m.low = std::max(m.low, v.low);
            m.high = std::max(m.high, v.high);
        }
        return m;
    }

    uint32_t count(uint32_t c, uint64_t now) const {
        uint32_t n = 0;
        for (const auto& e : effects_) n += e.controller == c && !e.over(now) ? 1u : 0u;
        return n;
    }

    size_t size() const { return effects_.size(); }

    // When the motors next change on their own: the nearest end, or `now + step` while a fade runs (its motors fall every
    // step). 0: nothing will (no effect, or only effects until stopped).
    uint64_t next_change(uint64_t now, uint32_t step_ms) const {
        uint64_t at = 0;
        auto take = [&](uint64_t t) { at = at == 0 ? t : std::min(at, t); };
        for (const auto& e : effects_) {
            if (e.end_ms == 0) continue;
            if (e.end_ms <= now) {
                take(now);
                continue;
            }
            take(e.end_ms);
            if (e.flags & kFade) take(now + step_ms);
        }
        return at;
    }
};

// What was last sent to each controller, so that only a change is sent (XInputSetState is a device write). A failed send
// is sent again at the next change.
class Sent {
    uint64_t generation_[kControllers]{};  // a hotplug can retire a slot during a device write
    Motors last_[kControllers]{};
    bool valid_[kControllers]{};  // the last send succeeded
    bool tried_[kControllers]{};  // a send was made
    bool stop_due_[kControllers]{};  // a change notification can follow a write to an already live replacement

public:
    // true: `m` must be sent to controller c
    bool differs(uint32_t c, Motors m) const {
        if (c >= kControllers) return false;
        if (stop_due_[c]) return true;
        if (!tried_[c]) return speed(m.low) || speed(m.high);  // nothing sent yet: 0 is what the pad runs at
        // the last send failed: try again, unless 0 was what failed and is still asked (an unplugged pad, nothing to stop)
        if (!valid_[c]) return speed(m.low) || speed(m.high) || speed(last_[c].low) || speed(last_[c].high);
        return speed(last_[c].low) != speed(m.low) || speed(last_[c].high) != speed(m.high);
    }
    uint64_t generation(uint32_t c) const { return c < kControllers ? generation_[c] : 0; }
    void complete(uint32_t c, uint64_t generation, Motors m, bool ok) {
        if (c >= kControllers) return;
        if (generation == generation_[c]) sent(c, m, ok);
        else if (speed(m.low) || speed(m.high)) stop_due_[c] = true;
    }
    void sent(uint32_t c, Motors m, bool ok) {
        if (c >= kControllers) return;
        // A failed write cannot confirm that a previously started motor stopped.
        // Keep that obligation across subsequent errors, including a failed zero.
        stop_due_[c] = !ok && (stop_due_[c] || (valid_[c] && (speed(last_[c].low) || speed(last_[c].high))));
        last_[c] = m;
        valid_[c] = ok;
        tried_[c] = true;
    }
    // Slot changes are announced after routing changes. A pass may already have written to the new
    // controller, so the next pass must reconcile even a zero mix if a nonzero write was possible.
    void forget(uint32_t c) {
        if (c >= kControllers) return;
        if (speed(last_[c].low) || speed(last_[c].high)) stop_due_[c] = true;
        ++generation_[c];
        last_[c] = {};
        valid_[c] = false;
        tried_[c] = false;
    }
    Motors last(uint32_t c) const { return c < kControllers ? last_[c] : Motors{}; }
    bool any_running() const {
        for (uint32_t c = 0; c < kControllers; ++c)
            if (stop_due_[c] || (valid_[c] && (speed(last_[c].low) || speed(last_[c].high)))) return true;
        return false;
    }
};

}  // namespace kui::rumble
