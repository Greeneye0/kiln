// SPDX-License-Identifier: MIT
// Records which adaptive trigger effect the game requests for its player (kiln#401), as a list of changes for
// game_trigger_read. No Windows calls, so that tests/game_triggers_test.cpp runs on any host.
//
// The game requests an effect in each step of the client world, and does not say when it stops. In the pause menu, at the
// title and while a world loads, no steps run. Without a player, steps run without a request. In both cases the effect must
// end here.
#pragma once
#include <array>
#include <cstddef>
#include <cstdint>

namespace kui::trigger {

// Not thread-safe: the caller must hold a lock.
class GameRequests {
public:
    struct Change {
        uint64_t seq = 0;  // rising, never 0
        uint64_t time_ms = 0;
        uint32_t effect = 0;   // the game's number, 0: no effect
        uint32_t setting = 0;  // the player's setting for adaptive triggers, 0: off
        bool gap = false;      // set by read(): changes before this one were lost
    };
    static constexpr size_t kKept = 64;  // about a second, even if the effect changes in every step
    // About 15 steps, the same limit as KILN_GAME_INPUT_FRESH_NS (kiln_client_game_input.h). A shorter pause between two
    // steps can be a slow frame, so it does not end an effect.
    static constexpr uint64_t kPausedMs = 250;

    // The game requested `effect` in this step.
    void request(uint32_t effect, uint32_t setting, uint64_t now) {
        requested_ = true;
        if (known_ && effect == effect_ && setting == setting_) return;
        known_ = true;
        publish(effect, setting, now);
    }

    // Call this once a frame. It ends the effect when the game no longer requests one. `steps` is the number of client world
    // steps since the game started. If the number is not available, pass the same number each time.
    void frame(uint64_t steps, uint64_t now) {
        if (requested_) request_steps_ = steps;
        if (requested_ || steps != steps_) active_ms_ = now;
        requested_ = false;
        steps_ = steps;
        if (effect_ == 0) return;
        // One step without a request proves nothing, because a step can be counted before its request arrives.
        const bool no_request = steps - request_steps_ >= 2;
        const bool paused = now - active_ms_ >= kPausedMs;
        if (no_request || paused) publish(0, setting_, now);
    }

    // The last listener left, and requests are no longer recorded. Ends the effect, so that a later listener does not find an
    // old one. The next request is recorded as a change even if it is the same.
    void stop(uint64_t now) {
        if (effect_ != 0) publish(0, setting_, now);
        known_ = false;
        requested_ = false;
    }

    // A UI tick must not start a held effect from an unread request in a world that has already ended.
    void world(uint32_t generation, uint64_t now) {
        if (have_world_ && generation != world_) {
            stop(now);
            first_ = seq_ ? seq_ : 1;
        }
        world_ = generation;
        have_world_ = true;
    }

    // Copies up to `cap` changes after number `after`, oldest first. Returns the number of copied changes.
    size_t read(uint64_t after, Change* out, size_t cap) const {
        if (after >= seq_) return 0;
        const uint64_t oldest = seq_ >= kKept && seq_ - kKept >= first_ ? seq_ - kKept + 1 : first_;
        const bool gap = after + 1 < oldest;
        size_t n = 0;
        for (uint64_t s = gap ? oldest : after + 1; s <= seq_ && n < cap; ++s) out[n++] = kept_[s % kKept];
        if (n && gap) out[0].gap = true;
        return n;
    }

private:
    void publish(uint32_t effect, uint32_t setting, uint64_t now) {
        effect_ = effect;
        setting_ = setting;
        ++seq_;
        kept_[seq_ % kKept] = {seq_, now, effect, setting, false};
    }

    std::array<Change, kKept> kept_{};  // a ring: change `seq` is at seq % kKept
    uint64_t seq_ = 0;                  // the newest change, 0: none yet
    uint64_t first_ = 1;                // first change kept across a world boundary
    uint32_t world_ = 0;
    bool have_world_ = false;
    bool known_ = false;                // the game made a request since the first listener came
    uint32_t effect_ = 0, setting_ = 0;
    bool requested_ = false;      // the game made a request since the last frame
    uint64_t steps_ = 0;          // `steps` of the last frame
    uint64_t request_steps_ = 0;  // `steps` of the last frame with a request
    uint64_t active_ms_ = 0;      // time of the last frame with a request or a new step
};

}  // namespace kui::trigger
