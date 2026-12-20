// SPDX-License-Identifier: MIT
#pragma once

#include "kiln_api.h"
#include "rider_identity.h"

#include <array>
#include <atomic>
#include <cstdint>

namespace kw::recover {

// Placement attempts run for five seconds of the game's 60 Hz simulation clock from the first exit request.
// A repeated request cannot extend the deadline.
inline constexpr uint32_t DeadlineClocks = 300;
// A displacement accepted before the deadline may still settle or fail within this extra second.
inline constexpr uint32_t SettleGraceClocks = 60;
// A voluntary exit (the player gets off) keeps fall protection for the drop from the mount: until the rider verifies
// standing, or once it is off the mount until two seconds after the exit.
inline constexpr uint32_t VoluntaryLandingClocks = 120;

struct Key {
    KilnEntity child;
    uint32_t generation;
    uint64_t world;
    uint64_t player_session;

    bool operator==(const Key&) const = default;
};

// An offset update may not transfer protection to a different parent, component kind or point.
struct Seat {
    Key parent{};
    uint32_t target{}, flags{}, point{};
    bool operator==(const Seat&) const = default;
};

enum class Live : uint32_t { Unknown, Same, Replaced, Dead, WorldEnded };
// Nearby: a fresh same-world candidate around the rider. Escape: straight above whatever blocked the last
// destination (or the rider's own position before any move). EngineDestination: the stock spawn pad.
enum class Destination : uint32_t { Nearby, Escape, EngineDestination };
// The candidate order for one exit: nearby, escape above the blocker, the engine destination, then a fresh nearby
// search around wherever the rider is now. Each rung accepts at most one displacement.
inline constexpr std::array<Destination, 4> Ladder{Destination::Nearby, Destination::Escape,
                                                   Destination::EngineDestination, Destination::Nearby};
inline constexpr uint32_t MaxMoves = static_cast<uint32_t>(Ladder.size());

// A provider's answer to one placement request. Refused: no usable candidate on this route now, take the next
// rung. Pending: a bounded search or budget wait, ask again on a later tick. Accepted: exactly one guarded
// displacement was submitted.
enum class Place : uint32_t { Refused, Pending, Accepted };

// Every way a recovery ends. Standing: native verified standing at a Kiln-checked destination (or, after a voluntary
// exit, where the rider got off); protection is released. Ended: the exact player died, left, was replaced or the world
// stopped, or a voluntary exit's landing window passed; protection is released and the next life or session never
// inherits anything. LateStanding: placement was exhausted but the rider later verified
// standing where it was; released, reported as a recovery failure. Stranded: placement is exhausted or the deadline
// passed while the exact rider lives and is not standing; Kiln never moves it again, keeps only fall protection
// (ordinary damage applies) until LateStanding or Ended, and holds new mortal admissions while any rider remains
// Stranded (or permanently if a provider/protection fault occurred).
enum class Outcome : uint32_t { None, Standing, Ended, LateStanding, Stranded };

// Owns the protection token from successful attachment admission through a terminal outcome. A placement backend
// revalidates inside place() and carries the exact key, realm and proof to the actual displacement, then verifies
// natively that the body stands without overlap (settled) or reports the failure (placement_refused). Only a forced
// exit is placed: a voluntary exit (the player gets off) needs nothing but the exact rider, is never moved, never
// strands and never holds new carry. No mod callback owns or services these slots.
class Recovery {
    enum class Phase { Riding, Detaching, Seeking, Settling, Stranded, Terminal };

    struct Slot {
        Key rider{};
        KilnHandle token = 0;
        KilnHandle relation = 0;
        KilnHandle protection = 0;
        Phase phase = Phase::Riding;
        uint32_t since = 0;
        uint32_t rung = 0;
        uint32_t moves = 0;
        bool detached = false;
        bool voluntary = false;
        Seat seat{};
        rider_identity::AdmittedRider admitted{};  // bound at begin; every later live() asks its own source
    };

    struct Finished {
        KilnHandle token = 0;
        Outcome outcome = Outcome::None;
        uint32_t moves = 0;
    };

    std::array<Slot, 16> slots_{};
    static_assert(std::atomic<KilnHandle>::is_always_lock_free);
    std::array<std::atomic<KilnHandle>, 16> writable_{};
    std::array<Finished, 32> finished_{};
    uint32_t next_finished_ = 0;
    KilnHandle next_ = 0;
    bool faulted_ = false;  // latched system fault (provider_lost or lost fall protection while recovering)

    static bool terminal(Live live) {
        return live == Live::Replaced || live == Live::WorldEnded || live == Live::Dead;
    }

    bool has_stranded() const {
        for (const auto& slot : slots_)
            if (slot.token && slot.phase == Phase::Stranded) return true;
        return false;
    }

    Slot* find(KilnHandle token) {
        if (token) for (auto& slot : slots_) if (slot.token == token) return &slot;
        return nullptr;
    }
    const Slot* find(KilnHandle token) const {
        if (token) for (const auto& slot : slots_) if (slot.token == token) return &slot;
        return nullptr;
    }

    std::atomic<KilnHandle>& writable(Slot& slot) { return writable_[&slot - slots_.data()]; }

    void revoke(Slot& slot) { writable(slot).store(0, std::memory_order_release); }

    void start_detaching(Slot& slot, uint32_t clock) {
        revoke(slot);
        slot.phase = Phase::Detaching;
        slot.since = clock;
    }

    // Placement is over for good: the provider drops its search and any same-destination resubmission and refuses a
    // move still in flight, so nothing displaces the rider after this and standing_here() judges it where it is.
    // A placement exhaustion holds new mortal carry only while a rider remains Stranded; once every stranded rider
    // resolves (LateStanding or Ended), admission resumes unless a system fault (provider or protection loss) latched.
    template <typename Game>
    void strand(Slot& slot, Game& game, bool system_fault = false) {
        slot.phase = Phase::Stranded;
        if (system_fault) faulted_ = true;
        game.abandon(slot.rider);
    }

    template <typename Game>
    void finish(Slot& slot, Game& game, Outcome outcome) {
        const auto protection = slot.protection;
        finished_[next_finished_++ % finished_.size()] = {slot.token, outcome, slot.moves};
        revoke(slot);
        game.forget(slot.rider);
        slot = {};
        if (protection) game.release(protection);
    }

public:
    bool empty() const {
        for (const auto& slot : slots_) if (slot.token) return false;
        return true;
    }

    // The rider entity a token recovers (0 when the token is not held), for kiln.log lines.
    uint32_t rider_of(KilnHandle token) const {
        const auto* slot = find(token);
        return slot ? slot->rider.child : 0;
    }

    bool faulted() const { return faulted_ || has_stranded(); }

    // Lab drill only (never reachable on a player's server): clear the admission seal a deliberate stranded
    // fixture left, and only while no recovery is active.
    bool reset_fault_for_lab() {
        if (!empty()) return false;
        faulted_ = false;
        return true;
    }

    // The current or final outcome of a recovery token. None while placement is still running.
    Outcome outcome(KilnHandle token) const {
        if (const auto* slot = find(token)) return slot->phase == Phase::Stranded ? Outcome::Stranded : Outcome::None;
        for (const auto& done : finished_) if (token && done.token == token) return done.outcome;
        return Outcome::None;
    }

    // The recovery token held for an exact rider key now, 0 when none (a lab fixture follows a real ride's exit with it).
    KilnHandle token_of(const Key& rider) const {
        for (const auto& slot : slots_)
            if (slot.token && slot.rider == rider) return slot.token;
        return 0;
    }

    uint32_t moves(KilnHandle token) const {
        if (const auto* slot = find(token)) return slot->moves;
        for (const auto& done : finished_) if (token && done.token == token) return done.moves;
        return 0;
    }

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
        for (auto& slot : slots_)
            if (slot.token) finished_[next_finished_++ % finished_.size()] = {slot.token, Outcome::Ended, slot.moves};
        slots_ = {};
    }

    template <typename Game>
    KilnHandle begin(const Key& rider, KilnHandle relation, Game& game, Seat seat = {}) {
        if (faulted() || !rider.child || !rider.world || !rider.player_session || !relation || next_ == UINT64_MAX)
            return 0;
        Slot* free = nullptr;
        for (auto& slot : slots_) {
            if (slot.token && ((slot.rider.child == rider.child && slot.rider.world == rider.world) ||
                               slot.relation == relation)) return 0;
            if (!slot.token && !free) free = &slot;
        }
        // live() admits the rider (binding its identity source) and acquire() pins that identity to the fall hold.
        rider_identity::AdmittedRider admitted{};
        if (!free || game.live(rider, admitted) != Live::Same || !admitted.bound() || !game.qualified(rider)) return 0;
        const auto protection = game.acquire(rider, admitted);
        if (!protection) return 0;
        *free = Slot{rider, ++next_, relation, protection};
        free->seat = seat;
        free->admitted = admitted;
        writable(*free).store(free->token, std::memory_order_release);
        return free->token;
    }

    template <typename Game>
    bool valid(KilnHandle token, Game& game) {
        auto* slot = find(token);
        if (!slot || !worker_valid(token)) return false;
        const auto live = game.live(slot->rider, slot->admitted);
        if (live == Live::Same && game.qualified(slot->rider) && game.protected_now(slot->protection)) return true;
        if (terminal(live)) finish(*slot, game, Outcome::Ended);
        else revoke(*slot);
        return false;
    }

    bool owns(KilnHandle token, const Key& rider, const Seat& seat) const {
        const auto* slot = find(token);
        return slot && slot->rider == rider && slot->seat == seat;
    }

    template <typename Game>
    bool prepare(KilnHandle token, bool forced, uint32_t clock, Game& game) {
        auto* slot = find(token);
        if (!slot) return false;
        // A rider who already chose to get off stays off: a later forced end (the mount dies, the owner unloads) does
        // not start placement for it. A forced end that came first is never downgraded.
        if (slot->phase != Phase::Riding) return true;
        // Getting off is the player's choice: only the exact admitted rider is needed, no ground check.
        if (!forced && !valid(token, game)) return false;
        slot->voluntary = !forced;
        start_detaching(*slot, clock);
        return true;
    }

    // Terminal rider or world loss (rider died/gone/disconnected or world ended): release fall protection and
    // abandon any placement state immediately so a same-session respawn never inherits protection or moves.
    template <typename Game>
    bool end_terminal(KilnHandle token, Game& game) {
        auto* slot = find(token);
        if (!slot) return false;
        finish(*slot, game, Outcome::Ended);
        return true;
    }

    // Retain only unfinished cleanup across a service outage. Never place a later life with the same key.
    template <typename Game>
    bool defer_terminal(KilnHandle token, Game& game) {
        auto* slot = find(token);
        if (!slot) return false;
        revoke(*slot);
        slot->phase = Phase::Terminal;
        if (slot->protection && game.try_release(slot->protection)) slot->protection = 0;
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
            if (slot.phase == Phase::Terminal) {
                finish(slot, game, Outcome::Ended);
                continue;
            }
            const auto live = game.live(slot.rider, slot.admitted);
            // A death ends the recovery even before the attachment confirms the removal: a respawn keeps the entity,
            // generation and session, so a slot kept open would hand the next life its protection and its moves.
            if (terminal(live)) {
                finish(slot, game, Outcome::Ended);
                continue;
            }
            if (slot.phase == Phase::Riding) {
                if (live != Live::Same || !game.qualified(slot.rider) || !game.protected_now(slot.protection)) revoke(slot);
                continue;
            }
            const uint32_t elapsed = clock - slot.since;
            // A voluntary exit (the player got off): no destination search, no move, never stranded. Fall protection
            // covers the drop from the mount until the rider stands or the landing window passes once it is off (at
            // the latest the deadline). Losing protection itself is still the system fault it is for any recovery.
            if (slot.voluntary) {
                const bool protected_now = game.protected_now(slot.protection);
                if (!protected_now) faulted_ = true;
                if (protected_now && live == Live::Same && slot.detached && game.standing_here(slot.rider))
                    finish(slot, game, Outcome::Standing);
                else if (!protected_now || elapsed >= DeadlineClocks ||
                         (slot.detached && elapsed >= VoluntaryLandingClocks))
                    finish(slot, game, Outcome::Ended);
                continue;
            }
            if (live != Live::Same) {
                // An unknown identity is never displaced. Its deadline seals admissions; protection stays.
                // Withdraw even a previously submitted move if we can no longer identify its rider.
                if (slot.phase == Phase::Settling || (elapsed >= DeadlineClocks && slot.phase != Phase::Stranded))
                    strand(slot, game);
                continue;
            }
            if (!game.protected_now(slot.protection)) {
                // Nothing can be moved safely without the rider's fall protection: latch a system fault.
                if (slot.phase != Phase::Stranded) strand(slot, game, true);
                else faulted_ = true;
                if (slot.detached && game.standing_here(slot.rider)) finish(slot, game, Outcome::LateStanding);
                continue;
            }
            if (slot.phase == Phase::Stranded) {
                if (slot.detached && game.standing_here(slot.rider)) finish(slot, game, Outcome::LateStanding);
                continue;
            }
            if (slot.phase == Phase::Settling) {
                if (elapsed >= DeadlineClocks + SettleGraceClocks) {
                    strand(slot, game);
                    continue;
                }
                if (game.settled(slot.rider)) {
                    finish(slot, game, Outcome::Standing);
                    continue;
                }
                if (game.placement_refused(slot.rider)) slot.phase = Phase::Seeking;
                if (slot.phase != Phase::Seeking) continue;
            }
            if (slot.phase == Phase::Detaching || elapsed >= DeadlineClocks) {
                if (elapsed >= DeadlineClocks) strand(slot, game);
                continue;
            }
            while (slot.rung < MaxMoves) {
                const auto result = game.place(slot.rider, Ladder[slot.rung], slot.since, slot.protection);
                if (result == Place::Pending) break;
                ++slot.rung;
                if (result == Place::Accepted) {
                    ++slot.moves;
                    slot.phase = Phase::Settling;
                    break;
                }
            }
            if (slot.phase == Phase::Seeking && slot.rung >= MaxMoves) strand(slot, game);
        }
    }
};

} // namespace kw::recover
