// SPDX-License-Identifier: MIT
#pragma once

#include "kiln_api.h"

#include <array>
#include <cstdint>

namespace kw::recover {

// Two seconds on the game's 60 Hz simulation clock. A repeated request cannot extend the deadline.
inline constexpr uint32_t DeadlineClocks = 120;

struct Key {
    KilnEntity child;
    uint32_t generation;
    uint64_t world;
    uint64_t player_session;

    bool operator==(const Key&) const = default;
};

enum class Live : uint32_t { Unknown, Same, Replaced, Dead, WorldEnded };
enum class Destination : uint32_t { Nearby, EngineDestination };

// Owns the protection token from successful attachment admission through a terminal result. A placement
// backend must revalidate inside place() and carry the exact key, realm and verified proof to the actual
// displacement. can_place() is only the voluntary exit's look ahead. terminal() may return true only
// after a qualified terminal handoff happened. No mod callback owns or services these slots.
class Recovery {
    enum class Phase { Riding, Detaching, Seeking, Settling, Terminal };

    struct Slot {
        Key rider{};
        KilnHandle token = 0;
        KilnHandle relation = 0;
        KilnHandle protection = 0;
        Phase phase = Phase::Riding;
        uint32_t since = 0;
        bool detached = false;
    };

    std::array<Slot, 16> slots_{};
    KilnHandle next_ = 0;
    bool faulted_ = false;

    Slot* find(KilnHandle token) {
        if (token) for (auto& slot : slots_) if (slot.token == token) return &slot;
        return nullptr;
    }

    template <typename Game>
    static void finish(Slot& slot, Game& game) {
        const auto protection = slot.protection;
        slot = {};
        game.release(protection);
    }

public:
    bool empty() const {
        for (const auto& slot : slots_) if (slot.token) return false;
        return true;
    }

    bool faulted() const { return faulted_; }

    template <typename Game>
    KilnHandle begin(const Key& rider, KilnHandle relation, Game& game) {
        if (faulted_ || !rider.child || !rider.world || !rider.player_session || !relation || next_ == UINT64_MAX)
            return 0;
        Slot* free = nullptr;
        for (auto& slot : slots_) {
            if (slot.token && ((slot.rider.child == rider.child && slot.rider.world == rider.world) ||
                               slot.relation == relation)) return 0;
            if (!slot.token && !free) free = &slot;
        }
        if (!free || game.live(rider) != Live::Same || !game.qualified(rider)) return 0;
        const auto protection = game.acquire(rider);
        if (!protection) return 0;
        *free = Slot{rider, ++next_, relation, protection};
        return free->token;
    }

    template <typename Game>
    bool valid(KilnHandle token, Game& game) {
        const auto* slot = find(token);
        return slot && slot->phase == Phase::Riding && game.live(slot->rider) == Live::Same &&
            game.qualified(slot->rider) && game.protected_now(slot->protection);
    }

    bool owns(KilnHandle token, const Key& rider) {
        const auto* slot = find(token);
        return slot && slot->rider == rider;
    }

    template <typename Game>
    bool prepare(KilnHandle token, bool forced, uint32_t clock, Game& game) {
        auto* slot = find(token);
        if (!slot) return false;
        if (slot->phase != Phase::Riding) return true;
        if (!forced && (game.live(slot->rider) != Live::Same || !game.protected_now(slot->protection) ||
            (!game.can_place(slot->rider, Destination::Nearby, clock) &&
             !game.can_place(slot->rider, Destination::EngineDestination, clock))))
            return false;
        slot->phase = Phase::Detaching;
        slot->since = clock;
        return true;
    }

    void detached(KilnHandle token) {
        auto* slot = find(token);
        if (!slot || slot->phase == Phase::Riding) return;
        slot->detached = true;
        if (slot->phase == Phase::Detaching) slot->phase = Phase::Seeking;
    }

    template <typename Game>
    void tick(uint32_t clock, Game& game) {
        for (auto& slot : slots_) {
            if (!slot.token) continue;
            const auto live = game.live(slot.rider);
            if (live == Live::Replaced || live == Live::WorldEnded ||
                (live == Live::Dead && slot.phase != Phase::Riding && slot.phase != Phase::Detaching)) {
                finish(slot, game);
                continue;
            }
            if (slot.phase == Phase::Riding) continue;
            if (live != Live::Same) {
                if (clock - slot.since >= DeadlineClocks) faulted_ = true;
                continue;
            }
            if (slot.detached && game.settled(slot.rider)) {
                finish(slot, game);
                continue;
            }
            if (slot.phase == Phase::Terminal || clock - slot.since >= DeadlineClocks ||
                !game.protected_now(slot.protection)) {
                slot.phase = Phase::Terminal;
                if (game.terminal(slot.rider, slot.detached)) finish(slot, game);
                else faulted_ = true; // retain protection; a violated backend guarantee seals new admissions
                continue;
            }
            if (slot.phase == Phase::Seeking &&
                (game.place(slot.rider, Destination::Nearby, clock) ||
                 game.place(slot.rider, Destination::EngineDestination, clock)))
                slot.phase = Phase::Settling;
        }
    }
};

} // namespace kw::recover
