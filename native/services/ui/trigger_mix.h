// SPDX-License-Identifier: MIT
// Adaptive trigger effects of a wired DualSense (kiln#401): encodes them for the controller, and selects the effect that
// each trigger plays. No Windows calls, so that tests/trigger_mix_test.cpp runs on any host.
//
// A trigger plays its newest effect. When that effect ends or is stopped, the newest of the remaining effects plays.
//
// The controller divides the travel of a trigger into 10 zones, from 0 (released) to 9 (fully pulled), and has 8 strengths.
// The byte layouts come from Nielk1's TriggerEffectGenerator.
#pragma once
#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <vector>

#include "../../core/abi/services/kiln_ui_input.h"

namespace kui::trigger {

inline constexpr uint32_t kZones = 10, kStrengths = 8, kMaxHz = 255;

enum class Side : uint32_t { L2 = 0, R2 = 1 };

// The bytes of one trigger in the output report: the mode, then its parameters.
using Bytes = std::array<uint8_t, 11>;

// The effects of both triggers of a controller, indexed by Side. nullopt: no effect.
using Triggers = std::array<std::optional<Bytes>, 2>;

inline bool any(const Triggers& t) { return t[0] || t[1]; }

// kiln-game-value: not a game value: DualSense USB adaptive trigger effect modes (TriggerEffectGenerator)
inline constexpr uint8_t kModeOff = 0x05, kModeResistance = 0x21, kModeWeapon = 0x25, kModeVibration = 0x26;

inline constexpr Bytes off() { return {kModeOff}; }

// Encodes an effect with the same strength in every zone from `start` on. Bytes 1 and 2 have one bit for each active zone.
// Bytes 3 to 6 have 3 bits for each zone: its strength minus 1, or 0 if the zone is not active.
inline Bytes from_zone(uint8_t mode, uint32_t start, uint32_t strength) {
    uint32_t zones = 0, strengths = 0;
    for (uint32_t z = start; z < kZones; ++z) {
        zones |= 1u << z;
        strengths |= (strength - 1) << (3 * z);
    }
    Bytes b{mode, static_cast<uint8_t>(zones), static_cast<uint8_t>(zones >> 8)};
    for (uint32_t i = 0; i < 4; ++i) b[3 + i] = static_cast<uint8_t>(strengths >> (8 * i));
    return b;
}

inline bool strength_ok(uint32_t strength) { return strength >= 1 && strength <= kStrengths; }

// `resistance`, `weapon` and `vibration` return nullopt when a value is outside its range.

// Pushes back from zone `start` on.
inline std::optional<Bytes> resistance(uint32_t start, uint32_t strength) {
    if (start >= kZones || !strength_ok(strength)) return std::nullopt;
    return from_zone(kModeResistance, start, strength);
}

// Two distinct bits specify the start and end. The usual range is 2..8, but all ten zones fit.
inline std::optional<Bytes> weapon(uint32_t start, uint32_t end, uint32_t strength) {
    if (end <= start || end >= kZones || !strength_ok(strength)) return std::nullopt;
    const uint32_t zones = (1u << start) | (1u << end);
    return Bytes{kModeWeapon, static_cast<uint8_t>(zones), static_cast<uint8_t>(zones >> 8), static_cast<uint8_t>(strength - 1)};
}

// Vibrates from zone `start` on, at `hz` (1 to 255).
inline std::optional<Bytes> vibration(uint32_t start, uint32_t strength, uint32_t hz) {
    if (start >= kZones || !strength_ok(strength) || hz < 1 || hz > kMaxHz) return std::nullopt;
    Bytes b = from_zone(kModeVibration, start, strength);
    b[9] = static_cast<uint8_t>(hz);
    return b;
}

struct Effect {
    uint64_t handle = 0;
    uint64_t owner = 0;
    KilnUiTrigger request{};
    Bytes bytes{};
    uint64_t end_ms = 0;  // 0: until stopped
    uint32_t world = 0;

    bool ended(uint64_t now) const { return end_ms != 0 && now >= end_ms; }
};

// The effects of all mods. Not thread-safe: the caller must hold a lock.
class Mix {
public:
    // Adds an effect and returns its handle, which is never 0 and never reused. `duration_ms` 0: plays until stopped.
    uint64_t play(uint64_t owner, const KilnUiTrigger& request, const Bytes& bytes, uint64_t now, uint32_t world) {
        const auto duration = request.duration_ms;
        effects_.push_back({++last_handle_, owner, request, bytes, duration ? now + duration : 0, world});
        return last_handle_;
    }

    const KilnUiTrigger* get(uint64_t handle, uint64_t now) const {
        for (const auto& e : effects_)
            if (e.handle == handle && !e.ended(now)) return &e.request;
        return nullptr;
    }

    // False: the handle has no effect, or the effect was already removed.
    bool stop(uint64_t handle) {
        return std::erase_if(effects_, [&](const Effect& e) { return e.handle == handle; }) != 0;
    }

    // Stops the effects of `owner`, or all effects if `owner` is 0. Returns the number of stopped effects.
    size_t stop_owner(uint64_t owner) {
        return std::erase_if(effects_, [&](const Effect& e) { return owner == 0 || e.owner == owner; });
    }

    // A mod may already have started effects in the new world before the first UI tick there.
    size_t end_world(uint32_t world) {
        return std::erase_if(effects_, [&](const Effect& e) { return e.world != world; });
    }

    // Removes the effects that ended.
    void expire(uint64_t now) {
        std::erase_if(effects_, [&](const Effect& e) { return e.ended(now); });
    }

    // The newest effect on this trigger that has not ended. nullopt: the trigger must be released.
    std::optional<Bytes> effect(uint32_t controller, Side side, uint64_t now) const {
        for (auto e = effects_.rbegin(); e != effects_.rend(); ++e)
            if (e->request.controller == controller && e->request.trigger == static_cast<uint32_t>(side) && !e->ended(now)) return e->bytes;
        return std::nullopt;
    }

    Triggers triggers(uint32_t controller, uint64_t now) const {
        return {effect(controller, Side::L2, now), effect(controller, Side::R2, now)};
    }

    // The number of effects on both triggers of a controller, including those that wait behind a newer one.
    uint32_t count(uint32_t controller, uint64_t now) const {
        return static_cast<uint32_t>(std::count_if(effects_.begin(), effects_.end(),
                                                   [&](const Effect& e) { return e.request.controller == controller && !e.ended(now); }));
    }

    // The nearest end time of an effect. 0: all effects play until stopped. Call expire() first: an ended effect still counts.
    uint64_t next_end() const {
        uint64_t at = 0;
        for (const Effect& e : effects_)
            if (e.end_ms && (!at || e.end_ms < at)) at = e.end_ms;
        return at;
    }

private:
    std::vector<Effect> effects_;  // oldest first
    uint64_t last_handle_ = 0;
};

// Remembers what each controller's triggers were last told to play, so that only a change is sent. After a failed send,
// differs() stays true. The controller of a slot can change during a send, so a send is matched by the slot's generation,
// which goes up at each change of controller.
class Sent {
public:
    // `controller` must be 0 to 3 in every function here.

    // True: send `t`.
    bool differs(uint32_t controller, const Triggers& t) const {
        return !slots_[controller].sure || slots_[controller].last != t;
    }
    uint64_t generation(uint32_t controller) const { return slots_[controller].generation; }
    // Records the result of a send. `generation` is the slot's generation from before the send.
    void complete(uint32_t controller, uint64_t generation, const Triggers& t, bool ok) {
        Slot& s = slots_[controller];
        if (generation == s.generation) {
            if (!ok && s.sure && !any(s.last) && !any(t)) return;  // a motor failure alone
            s.last = t;
            s.sure = ok;
        } else if (any(t)) {
            s.sure = false;  // the effects may have reached the new controller
        }
    }
    // Call this when the controller of a slot changed or was connected again.
    void forget(uint32_t controller) {
        Slot& s = slots_[controller];
        ++s.generation;
        if (any(s.last)) s.sure = false;
        s.last = {};
    }
    // The effects that the triggers play. Empty also when that is not known, because the last send failed.
    Triggers playing(uint32_t controller) const { return slots_[controller].sure ? slots_[controller].last : Triggers{}; }
    bool needs_retry() const {
        return std::any_of(slots_.begin(), slots_.end(), [](const Slot& s) { return !s.sure; });
    }
    // True while a trigger of any controller may play an effect.
    bool any_playing() const {
        return std::any_of(slots_.begin(), slots_.end(), [](const Slot& s) { return !s.sure || any(s.last); });
    }

private:
    struct Slot {
        uint64_t generation = 0;
        Triggers last{};
        bool sure = true;  // false: the triggers may play something other than `last`
    };
    std::array<Slot, 4> slots_{};
};

}  // namespace kui::trigger
