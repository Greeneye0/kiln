// SPDX-License-Identifier: MIT
#pragma once

#include "services/kiln_playerstate.h"
#include "services/kiln_players.h"

#include <array>
#include <cmath>

namespace kiln::playerstate {

struct InputValues {
    uint32_t fields = 0, held = 0;
    std::array<float, 2> move{};
    std::array<float, 4> rotation{};
};

class InputHistory {
public:
    static constexpr uint32_t MaxAgeTicks = 8;  // game input clock at 60 Hz
    static constexpr uint32_t Buttons = KILN_PLAYER_INPUT_JUMP | KILN_PLAYER_INPUT_SPRINT | KILN_PLAYER_INPUT_SNEAK |
                                        KILN_PLAYER_INPUT_SECONDARY_BUTTON;

    void clear() { slots_ = {}; }

    // Read-only during movement jobs. InputApply has finished, the next writer runs only after the
    // world's job barrier. Do not keep reusing the last packet's clock on steps with held input.
    uint32_t movement_clock(uint32_t entity, uint32_t connection, uint64_t step, uint32_t clock) const {
        if (!entity || entity > slots_.size() || !connection) return clock;
        const auto& slot = slots_[entity - 1];
        return slot.session.connection == connection && slot.sample.sample_step == step &&
                       slot.sample.source == KILN_PLAYER_INPUT_REPLICATED && clock - slot.packet_clock <= MaxAgeTicks
                   ? slot.packet_clock : clock;
    }

    void observe(const KilnPlayerInputSession& session, uint32_t source, uint64_t step, uint32_t clock, uint32_t packet_clock,
                 const InputValues& values) {
        if (!valid(session) || !step || clock - packet_clock > MaxAgeTicks) return;
        Slot& slot = slots_[session.entity - 1];
        if (!same(slot.session, session) || slot.sample.source != source) {
            slot = {};
            slot.session = session;
        }
        if (slot.sample.sample_step) {
            // The game can fall back to a late packet. Never apply a duplicate or go backwards (including across wrap).
            if (step <= slot.sample.sample_step) return;
            const uint32_t advance = packet_clock - slot.packet_clock;
            if (source == KILN_PLAYER_INPUT_REPLICATED && (!advance || advance >= 0x80000000u)) return;
        }

        const bool continuous = fresh(slot, step, clock);
        KilnPlayerInputSample sample = make_sample(values);
        const uint32_t available = sample.fields & Buttons;
        const uint32_t down = values.held & available;
        const uint32_t previous = continuous ? slot.sample.held : 0;
        const uint32_t armed = continuous ? slot.armed : 0;

        // On join, after a stale gap, and after any missing field, require an observed release before acting on a hold.
        slot.armed = (armed | (~down & available)) & available;
        sample.held = down & slot.armed;
        sample.pressed = sample.held & ~previous;
        sample.released = previous & ~down & available;
        sample.sample_step = step;
        sample.source = source;
        slot.sample = sample;
        slot.packet_clock = packet_clock;
    }

    KilnPlayerInputSample read(const KilnPlayerInputSession& session, uint64_t step, uint32_t clock) const {
        KilnPlayerInputSample sample{};
        sample.size = sizeof sample;
        sample.read_step = step;
        sample.status = KILN_PLAYER_INPUT_STALE;
        if (!valid(session)) return sample;
        const Slot& slot = slots_[session.entity - 1];
        if (!same(slot.session, session)) return sample;
        sample.source = slot.sample.source;
        sample.sample_step = slot.sample.sample_step;
        if (!fresh(slot, step, clock)) return sample;
        sample = slot.sample;
        sample.read_step = step;
        if (step - slot.sample.sample_step > 1) sample.pressed = sample.released = 0;
        return sample;
    }

private:
    struct Slot {
        KilnPlayerInputSession session{};
        KilnPlayerInputSample sample{};
        uint32_t packet_clock = 0, armed = 0;
    };
    std::array<Slot, KILN_PLAYERS_MAX_SLOTS> slots_{};

    static bool valid(const KilnPlayerInputSession& session) {
        return session.entity > 0 && session.entity <= KILN_PLAYERS_MAX_SLOTS && session.world_session && session.connection;
    }
    static bool same(const KilnPlayerInputSession& a, const KilnPlayerInputSession& b) {
        return a.entity == b.entity && a.world_session == b.world_session && a.joined_step == b.joined_step &&
               a.connection == b.connection && a.peer == b.peer;
    }
    static bool fresh(const Slot& slot, uint64_t step, uint32_t clock) {
        if (!slot.sample.sample_step || step < slot.sample.sample_step) return false;
        const uint64_t age = step - slot.sample.sample_step;
        // The lab writer and observer use the same server step. Under load the game clock can jump between those
        // steps, so judge its continuity by producer steps. Real packets have their own clock and expire against it.
        if (slot.sample.source == KILN_PLAYER_INPUT_SYNTHETIC) return age <= 1;
        return age <= MaxAgeTicks && clock - slot.packet_clock <= MaxAgeTicks;
    }

    static KilnPlayerInputSample make_sample(const InputValues& values) {
        KilnPlayerInputSample sample{};
        sample.size = sizeof sample;
        sample.fields = values.fields & Buttons;
        if ((values.fields & KILN_PLAYER_INPUT_MOVE) && std::isfinite(values.move[0]) && std::isfinite(values.move[1])) {
            const double magnitude = std::hypot(static_cast<double>(values.move[0]), static_cast<double>(values.move[1]));
            const double scale = magnitude > 1.0 ? magnitude : 1.0;
            sample.move[0] = static_cast<float>(values.move[0] / scale);
            sample.move[1] = static_cast<float>(values.move[1] / scale);
            sample.fields |= KILN_PLAYER_INPUT_MOVE;
        }
        if (values.fields & KILN_PLAYER_INPUT_LOOK) {
            const auto [x, y, z, w] = values.rotation;
            const float length2 = x * x + y * y + z * z + w * w;
            if (length2 >= 0.25f && length2 <= 4.0f) {
                const float scale = 2.0f / length2;
                sample.look[0] = (x * z + y * w) * scale;
                sample.look[1] = (y * z - x * w) * scale;
                sample.look[2] = 1.0f - (x * x + y * y) * scale;
                sample.fields |= KILN_PLAYER_INPUT_LOOK;
            }
        }
        sample.status = sample.fields ? KILN_PLAYER_INPUT_FRESH : KILN_PLAYER_INPUT_UNAVAILABLE;
        return sample;
    }
};

}  // namespace kiln::playerstate
