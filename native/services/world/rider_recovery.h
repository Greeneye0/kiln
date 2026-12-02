// SPDX-License-Identifier: MIT
#pragma once

#include "kiln_api.h"

#include <array>
#include <atomic>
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
        bool nearby_accepted = false;
        bool alternate_accepted = false;
    };

    std::array<Slot, 16> slots_{};
    static_assert(std::atomic<KilnHandle>::is_always_lock_free);
    std::array<std::atomic<KilnHandle>, 16> writable_{};
    KilnHandle next_ = 0;
    bool faulted_ = false;

    Slot* find(KilnHandle token) {
        if (token) for (auto& slot : slots_) if (slot.token == token) return &slot;
        return nullptr;
    }

    std::atomic<KilnHandle>& writable(Slot& slot) { return writable_[&slot - slots_.data()]; }

    void revoke(Slot& slot) { writable(slot).store(0, std::memory_order_release); }

    void start_detaching(Slot& slot, uint32_t clock) {
        revoke(slot);
        slot.phase = Phase::Detaching;
        slot.since = clock;
    }

    template <typename Game>
    void finish(Slot& slot, Game& game) {
        const auto protection = slot.protection;
        revoke(slot);
        slot = {};
        game.release(protection);
    }

public:
    bool empty() const {
        for (const auto& slot : slots_) if (slot.token) return false;
        return true;
    }

    bool faulted() const { return faulted_; }

    // Work inside the stock scheduling edge must not call the placement or protection services.
    // Full entity-generation and session checks still run in the native attachment write path.
    bool worker_valid(KilnHandle token) const {
        if (token) for (const auto& slot : writable_) if (slot.load(std::memory_order_acquire) == token) return true;
        return false;
    }

    // World STOPPING runs after world jobs drain. L06 clears protection for the whole world independently.
    // Keep the serial so an old completion cannot address the next world's rider.
    void world_stopped() {
        for (auto& slot : writable_) slot.store(0, std::memory_order_release);
        slots_ = {};
    }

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
        writable(*free).store(free->token, std::memory_order_release);
        return free->token;
    }

    template <typename Game>
    bool valid(KilnHandle token, Game& game) {
        auto* slot = find(token);
        if (!slot || !worker_valid(token)) return false;
        if (game.live(slot->rider) == Live::Same && game.qualified(slot->rider) && game.protected_now(slot->protection))
            return true;
        revoke(*slot);
        return false;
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
        start_detaching(*slot, clock);
        return true;
    }

    // The provider may fail before attachment receives its forced end or confirms removal. Seal the worker permits
    // immediately and record a deadline while retaining the core fall tokens. Provider restoration cannot reopen them.
    bool provider_lost(uint32_t clock) {
        if (empty()) return false;
        const bool first = !faulted_;
        faulted_ = true;
        for (auto& slot : slots_) {
            if (slot.token && slot.phase == Phase::Riding) start_detaching(slot, clock);
        }
        return first;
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
            if (slot.phase == Phase::Riding) {
                if (live != Live::Same || !game.qualified(slot.rider) || !game.protected_now(slot.protection)) revoke(slot);
                continue;
            }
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
            if (slot.phase == Phase::Settling && game.placement_refused(slot.rider))
                slot.phase = Phase::Seeking;
            if (slot.phase != Phase::Seeking) continue;
            if (!slot.nearby_accepted && game.place(slot.rider, Destination::Nearby, clock, slot.protection)) {
                slot.nearby_accepted = true;
                slot.phase = Phase::Settling;
            } else if (!slot.alternate_accepted &&
                       game.place(slot.rider, Destination::EngineDestination, clock, slot.protection)) {
                slot.alternate_accepted = true;
                slot.phase = Phase::Settling;
            }
        }
    }
};

} // namespace kw::recover
