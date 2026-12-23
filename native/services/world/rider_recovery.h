// SPDX-License-Identifier: MIT
#pragma once

#include "attachment_safety.h"
#include "kiln_api.h"
#include "rider_identity.h"

#include <array>
#include <atomic>
#include <cstdint>

namespace kw::recover {

// Placement attempts run for five seconds of the game's 60 Hz simulation clock from the first exit request.
// A repeated request cannot extend the deadline.
inline constexpr uint32_t DeadlineClocks = 300;
// A rider who is off the mount with no move coming (it got off, it was forced off in the air, or a forced exit found
// no spot in time) keeps the Falling hold for the drop: its fall record is reset, so the drop does no damage, and its
// velocity is the game's (zeroed once, as it gets off). The hold ends when it verifies standing, or when the game
// itself has had it on the ground, in water or holding on to something for GroundedClocks (no Kiln check of that
// ground). FallClocks is the longest hold, for a rider whose fall the game never reports over; it frees the slot. No
// real fall may outlast it: the game's top fall speed is 20 m/s and the world is 2560 m high, so a fall through all of it
// takes 128 seconds, and the hold lasts 150.
// All this is for a rider who leaves a creature in the air and for an exit a mod chose. A ride that ends on the ground
// as in 0.2.0-dev.33.27 (Slot::as_before) ends as it did there: the velocity stays held, so the rider floats down slowly
// (about 0.4 m/s in the lab) until they stand, the game has them on the ground for GroundedClocks, their protection is
// lost, or LandingClocks have passed: a seat-height drop, not a cliff.
inline constexpr uint32_t GroundedClocks = 15;
inline constexpr uint32_t LandingClocks = 300;
inline constexpr uint32_t FallClocks = 150 * 60;
// Forced off in the air, or SafeFall there: how many steps the one look at the rider's own body box may go without an
// answer. A step whose one query went to somebody else, or ran out of its budget (Busy), is no look and doesn't count,
// for at most LookWaits steps: as many as there can be other riders to look at.
inline constexpr uint32_t LookSteps = 5;
inline constexpr uint32_t MaxRiders = 16;  // one slot a rider, for everyone Kiln protects at once
inline constexpr uint32_t LookWaits = MaxRiders - 1;
// What that look found. Stuck: something is inside the rider's body box (neither the rider, nor the creature it left,
// nor another rider who left it too).
enum class Body : uint32_t { Clear, Stuck, Unknown, Busy };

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
// exit, where the rider got off or came down); protection is released. Ended: the exact player died, left, was replaced
// or the world stopped; protection is released and the next life or session never inherits anything. LateStanding: after
// a forced exit that left it where it was (in the air, or no spot in time), the rider verified standing. Released also
// covers sustained ground contact or water, the longest hold passing, LetGo and a handoff to another ride. Only a handoff
// keeps the same protection token. Stranded is reserved to keep the numbering stable: since 0.2.0-dev.33.21 an
// unsuccessful search releases the rider in place and has no effect on admission.
enum class Outcome : uint32_t { None, Standing, Ended, LateStanding, Stranded, Released };

// Owns the protection token from successful attachment admission through a terminal outcome. A placement backend
// revalidates inside place() and carries the exact key, realm and proof to the actual displacement, then verifies
// natively that the body stands without overlap (settled) or reports the failure (placement_refused). Only a forced
// exit is placed, and only within the deadline: without a spot by then the rider is released where it is, like a
// normal dismount. A forced exit from a creature in the air is not placed at all, unless something is inside the
// rider's body box. A voluntary exit (the player gets off) needs nothing but the exact rider and is never moved, except
// by SafeFall from a creature in the air: the game checks only the mount's collider against the world, so the rider can
// be inside a deck the body stopped under, and that exit takes the forced end's look first. No rider is ever held, and
// nothing holds new rides except a system fault, and that only until every rider is off.
// No mod callback owns or services these slots.
class Recovery {
    enum class Phase { Riding, Detaching, Looking, Seeking, Settling, Falling };

    struct Slot {
        Key rider{};
        KilnHandle token = 0;
        KilnHandle relation = 0;
        KilnHandle protection = 0;
        Phase phase = Phase::Riding;
        uint32_t since = 0;
        uint32_t falling_since = 0;  // Falling after a forced exit: when the rider was released where it is
        uint32_t ground_since = 0;   // when the game last started reporting the rider on the ground
        bool on_ground = false;
        uint32_t rung = 0;
        uint32_t moves = 0;
        bool detached = false;
        bool voluntary = false;
        bool airborne = false;  // the creature was in the air when the ride's end was asked for, or a teleport ended it
        bool let_go = false;    // the exit asked for no protection
        bool safe_fall = false;  // the exit was SafeFall
        bool freed = false;     // the velocity is the game's again
        bool outage = false;    // fall protection was out in a step of the fall
        uint32_t looks = 0;     // Looking: steps without an answer
        uint32_t waits = 0;     // Looking: steps whose query went to somebody else

        // The creature stood on the ground and the end is one that 0.2.0-dev.33.27 had.
        bool as_before() const { return !airborne && !let_go && !safe_fall; }
        Seat seat{};
        rider_identity::AdmittedRider admitted{};  // bound at begin; every later live() asks its own source
    };

    struct Finished {
        KilnHandle token = 0;
        Outcome outcome = Outcome::None;
        uint32_t moves = 0;
    };

    std::array<Slot, MaxRiders> slots_{};
    static_assert(std::atomic<KilnHandle>::is_always_lock_free);
    std::array<std::atomic<KilnHandle>, MaxRiders> writable_{};
    // The riders in Kiln's care (in_care), by slot; 0: none. Written on the tick thread, read by the jobs of a step.
    std::array<std::atomic<KilnEntity>, MaxRiders> care_{};
    std::array<Finished, 32> finished_{};
    uint32_t next_finished_ = 0;
    KilnHandle next_ = 0;
    // A system fault (provider_lost, or fall protection lost during a recovery) holds new rides until every rider is off.
    bool faulted_ = false;

    static bool terminal(Live live) {
        return live == Live::Replaced || live == Live::WorldEnded || live == Live::Dead;
    }

    // Kiln may move this rider: a forced exit, or SafeFall from a creature in the air.
    static bool placeable(const Slot& slot) { return !slot.voluntary || (slot.safe_fall && slot.airborne); }

    Slot* find(KilnHandle token) {
        if (token) for (auto& slot : slots_) if (slot.token == token) return &slot;
        return nullptr;
    }
    const Slot* find(KilnHandle token) const {
        if (token) for (const auto& slot : slots_) if (slot.token == token) return &slot;
        return nullptr;
    }

    std::atomic<KilnHandle>& writable(Slot& slot) { return writable_[&slot - slots_.data()]; }

    // Kiln still sees to where this rider ends up: on the seat, and off it until the search for a spot is over (the
    // rider stands, or is released where it is). A rider who isn't placed gets LandingClocks to come down.
    static bool cared_for(const Slot& slot, uint32_t clock) {
        if (!slot.token) return false;
        if (!slot.detached || slot.phase != Phase::Falling) return true;
        return !placeable(slot) && clock - slot.since < LandingClocks;
    }

    void care(const Slot& slot, bool on) {
        care_[&slot - slots_.data()].store(on ? slot.rider.child : 0, std::memory_order_release);
    }

    void revoke(Slot& slot) { writable(slot).store(0, std::memory_order_release); }

    void start_detaching(Slot& slot, uint32_t clock) {
        revoke(slot);
        slot.phase = Phase::Detaching;
        slot.since = clock;
    }

    template <typename Game>
    static bool left_in_air(const Slot& slot, Game& game) {
        return slot.seat.parent.child && game.in_air(slot.seat.parent);
    }

    // The look at a rider's own body box. The others who sat on the same creature are named with it: in a forced end
    // they all leave in the same step, seat beside seat, and none of them is something this rider is stuck in.
    template <typename Game>
    Body look(const Slot& slot, Game& game) const {
        std::array<Key, MaxRiders> others{};
        uint32_t count = 0;
        for (const auto& other : slots_)
            if (&other != &slot && other.token && other.seat.parent.child && other.seat.parent == slot.seat.parent)
                others[count++] = other.rider;
        return game.look(slot.rider, slot.seat.parent, others.data(), count);
    }

    // The velocity goes back to the game once, as soon as the rider is off and no move is coming. After an end as in
    // 0.2.0-dev.33.27 it stays held until the hold ends.
    template <typename Game>
    void free_velocity(Slot& slot, Game& game) {
        if (slot.freed || !slot.detached || slot.as_before()) return;
        slot.freed = true;
        game.set_falling(slot.protection, true);
    }

    // No placement, or placement is over: in the air, no spot in time, an identity Kiln cannot confirm, or lost
    // protection. The provider drops its search and any same-destination resubmission and refuses a move still in
    // flight, so nothing displaces the rider after this. The rider is released where it is, like a normal dismount,
    // with the Falling hold for the drop (land).
    template <typename Game>
    void release_here(Slot& slot, Game& game, uint32_t clock) {
        slot.phase = Phase::Falling;
        slot.falling_since = clock;
        game.abandon(slot.rider);
        free_velocity(slot, game);
    }

    // A rider off the mount with no move coming (it got off, or was released where it is): the Falling hold covers the
    // drop until it verifies standing, until the game has had it on the ground for GroundedClocks, or until the longest
    // hold has passed. A delayed removal confirmation must not extend it.
    template <typename Game>
    void land(Slot& slot, Game& game, Live live, uint32_t clock) {
        // An outage disarms the fall book for that step: of the roster, or of what the book reads. The hold stays and
        // protects the fall again from the next good step on. Losing protection is still a system fault, told once. An
        // end as in 0.2.0-dev.33.27 is over with its protection, and its checks aren't told of a creature.
        const bool before = slot.as_before();
        const bool lost = live == Live::Same && (before || !slot.outage) && !game.protected_now(slot.protection);
        if (lost) faulted_ = slot.outage = true;
        const bool here = live == Live::Same && slot.detached && !(before && lost);
        const Key left = before ? Key{} : slot.seat.parent;
        if (here) free_velocity(slot, game);
        if (here && game.standing_here(slot.rider, left, slot.airborne)) {
            finish(slot, game, slot.voluntary ? Outcome::Standing : Outcome::LateStanding);
            return;
        }
        // The drop is over once the game itself keeps the rider on the ground for a moment.
        if (here && game.on_ground(slot.rider, left, slot.airborne)) {
            if (!slot.on_ground) slot.ground_since = clock;
            slot.on_ground = true;
        } else {
            slot.on_ground = false;
        }
        const uint32_t from = slot.voluntary ? slot.since : slot.falling_since;
        if ((before && lost) || (slot.on_ground && clock - slot.ground_since >= GroundedClocks) ||
            clock - from >= (before ? LandingClocks : FallClocks))
            finish(slot, game, Outcome::Released);
    }

    template <typename Game>
    void finish(Slot& slot, Game& game, Outcome outcome) {
        const auto protection = slot.protection;
        finished_[next_finished_++ % finished_.size()] = {slot.token, outcome, slot.moves};
        revoke(slot);
        care(slot, false);
        game.forget(slot.rider);
        slot = {};
        if (protection) game.release(protection);
    }

    // One step of one slot.
    template <typename Game>
    void step(Slot& slot, uint32_t clock, Game& game) {
        const auto live = game.live(slot.rider, slot.admitted);
        // A death ends the recovery even before the attachment confirms the removal: a respawn keeps the entity,
        // generation and session, so a slot kept open would hand the next life its protection and its moves.
        if (terminal(live)) {
            finish(slot, game, Outcome::Ended);
            return;
        }
        if (slot.phase == Phase::Riding) {
            if (live != Live::Same || !game.qualified(slot.rider) || !game.protected_now(slot.protection)) revoke(slot);
            return;
        }
        // LetGo: nothing is held once the rider is off.
        if (slot.let_go && slot.detached) {
            finish(slot, game, Outcome::Released);
            return;
        }
        const uint32_t elapsed = clock - slot.since;
        // An exit Kiln does not place (the player got off) or does not place any more: no destination search and no
        // move. The Falling hold covers the drop until the rider stands or the longest hold passes;
        // the game handles the rest, as for any dismount.
        if (!placeable(slot) || slot.phase == Phase::Falling) {
            land(slot, game, live, clock);
            return;
        }
        // Stop even a submitted move at the deadline. The worker checks its proof after this Pre.
        if (elapsed >= DeadlineClocks) {
            release_here(slot, game, clock);
            return;
        }
        if (live != Live::Same) {
            // An unknown identity is never displaced: withdraw even a submitted move and let it land where it is.
            if (slot.phase == Phase::Settling) release_here(slot, game, clock);
            return;
        }
        if (!game.protected_now(slot.protection)) {
            // Nothing can be moved safely without the rider's fall protection: stop placing and latch a system
            // fault (new rides wait until every rider is off).
            release_here(slot, game, clock);
            land(slot, game, live, clock);
            return;
        }
        if (slot.phase == Phase::Looking) {
            // Off in the air: the protected fall at once, unless something is inside the rider's body box (the
            // seat carried it into a wall, a treetop or a deck): then it is placed as on the ground.
            const auto body = look(slot, game);
            if (body != Body::Stuck) {
                const bool give_up = body == Body::Busy ? ++slot.waits > LookWaits : ++slot.looks >= LookSteps;
                if (body == Body::Clear || give_up) release_here(slot, game, clock);
                return;
            }
            slot.phase = Phase::Seeking;
        }
        if (slot.phase == Phase::Settling) {
            if (game.settled(slot.rider)) {
                finish(slot, game, Outcome::Standing);
                return;
            }
            if (game.placement_refused(slot.rider)) slot.phase = Phase::Seeking;
            if (slot.phase != Phase::Seeking) return;
        }
        if (slot.phase == Phase::Detaching) return;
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
        if (slot.phase == Phase::Seeking && slot.rung >= MaxMoves) release_here(slot, game, clock);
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

    bool faulted() const { return faulted_; }

    // Only riders still on a mount count. A detached rider may still have a landing token.
    bool riding() const {
        for (const auto& slot : slots_) if (slot.token && !slot.detached) return true;
        return false;
    }

    bool reopen_when_idle() {
        if (!faulted_ || riding()) return false;
        faulted_ = false;
        return true;
    }

    // Lab drill only (never reachable on a player's server): clear the admission seal a deliberate fault fixture
    // left, and only while no recovery is active.
    bool reset_fault_for_lab() {
        if (!empty()) return false;
        faulted_ = false;
        return true;
    }

    // The current or final outcome of a recovery token. None while placement is still running.
    Outcome outcome(KilnHandle token) const {
        if (find(token)) return Outcome::None;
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

    // The game's own rescue must leave this player alone: it sits on a Kiln seat, or got off and Kiln's rescue is not
    // over yet. Safe on a program's worker. `rider` is an entity of the server world.
    bool in_care(KilnEntity rider) const {
        if (rider) for (const auto& held : care_) if (held.load(std::memory_order_acquire) == rider) return true;
        return false;
    }

    // World STOPPING runs after world jobs drain. L06 clears protection for the whole world independently.
    // Keep the serial so an old completion cannot address the next world's rider.
    void world_stopped() {
        for (auto& slot : writable_) slot.store(0, std::memory_order_release);
        for (auto& held : care_) held.store(0, std::memory_order_release);
        for (auto& slot : slots_)
            if (slot.token) finished_[next_finished_++ % finished_.size()] = {slot.token, Outcome::Ended, slot.moves};
        slots_ = {};
    }

    template <typename Game>
    KilnHandle begin(const Key& rider, KilnHandle relation, Game& game, Seat seat = {}) {
        if (faulted() || !rider.child || !rider.world || !rider.player_session || !relation || next_ == UINT64_MAX)
            return 0;
        Slot* free = nullptr;
        Slot* landing = nullptr;
        for (auto& slot : slots_) {
            if (slot.token && slot.relation == relation) return 0;
            if (slot.token && slot.rider.child == rider.child && slot.rider.world == rider.world) {
                // Reboarding cancels any remaining placement, but never steals an installed relation.
                if (!slot.detached) return 0;
                landing = &slot;
            }
            if (!slot.token && !free) free = &slot;
        }
        // live() admits the rider (binding its identity source) and acquire() pins that identity to the fall hold.
        rider_identity::AdmittedRider admitted{};
        if ((!free && !landing) || game.live(rider, admitted) != Live::Same || !admitted.bound() ||
            !game.qualified(rider)) return 0;
        KilnHandle protection = 0;
        if (landing) {
            // Keep the exact rider's armed fall hold across the handoff. Releasing it before a second
            // acquisition could leave a falling player unprotected if that acquisition failed.
            if (landing->rider != rider || landing->admitted != admitted ||
                !game.protected_now(landing->protection)) return 0;
            protection = landing->protection;
            landing->protection = 0;
            finish(*landing, game, Outcome::Released);  // forget cancels even a move queued for this step
            free = landing;
            game.set_falling(protection, false);  // carried again: the velocity is held
        } else {
            protection = game.acquire(rider, admitted);
            if (!protection) return 0;
        }
        *free = Slot{rider, ++next_, relation, protection};
        free->seat = seat;
        free->admitted = admitted;
        writable(*free).store(free->token, std::memory_order_release);
        care(*free, true);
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
        if (!forced) {
            // The ability to drive or place the rider can disappear during a dismount. Only
            // identity matters here. Losing protection is handled in land(), never by moving them.
            const auto live = game.live(slot->rider, slot->admitted);
            if (live != Live::Same) {
                if (terminal(live)) finish(*slot, game, Outcome::Ended);
                else revoke(*slot);
                return false;
            }
        }
        slot->voluntary = !forced;
        slot->airborne = left_in_air(*slot, game);
        start_detaching(*slot, clock);
        return true;
    }

    // The exit a mod chose (KILN_ATTACH_EXIT_*), or a teleport. Each is the player getting off (prepare, not forced);
    // LET_GO also drops the hold with the detach. An end already under way keeps what it has.
    template <typename Game>
    bool prepare_exit(KilnHandle token, uint32_t exit, uint32_t clock, Game& game) {
        auto* slot = find(token);
        if (!slot) return false;
        const bool starts = slot->phase == Phase::Riding;
        if (!prepare(token, false, clock, game)) return false;
        if (starts) {
            slot->let_go = exit == KILN_ATTACH_EXIT_LET_GO;
            slot->safe_fall = exit == KILN_ATTACH_EXIT_SAFE_FALL;
            // The creature's ground is not where the rider is now: nothing holds them up there.
            if (exit == KILN_ATTACH_EXIT_TELEPORTED) slot->airborne = true;
        }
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

    // Loss of a service ends placement, including queued displacements. Cleanup uses the
    // original process-pinned providers so even a persistent outage cannot freeze the window.
    template <typename Game>
    bool provider_lost(uint32_t clock, Game& game) {
        const bool first = !faulted_ && riding();
        if (first) faulted_ = true;
        for (auto& slot : slots_) {
            if (!slot.token || !placeable(slot) || slot.phase == Phase::Falling) continue;
            if (slot.phase == Phase::Riding) {
                slot.airborne = left_in_air(slot, game);
                start_detaching(slot, clock);
            }
            release_here(slot, game, clock);
        }
        return first;
    }

    void detached(KilnHandle token) {
        auto* slot = find(token);
        if (!slot || slot->phase == Phase::Riding) return;
        slot->detached = true;
        if (slot->phase == Phase::Detaching)
            slot->phase = !placeable(*slot) ? Phase::Falling : slot->airborne ? Phase::Looking : Phase::Seeking;
    }

    // As detached(), and in the same step: a rider who falls gets its velocity back (free_velocity), and LetGo drops the
    // hold.
    template <typename Game>
    void detached(KilnHandle token, Game& game) {
        detached(token);
        auto* slot = find(token);
        if (!slot || !slot->detached) return;
        if (slot->let_go) finish(*slot, game, Outcome::Released);
        else if (slot->phase == Phase::Falling) free_velocity(*slot, game);
    }

    template <typename Game>
    void tick(uint32_t clock, Game& game) {
        // The riders to look at go first: a step has one volume query, and one who is falling can wait for theirs.
        std::array<bool, MaxRiders> looking{};
        for (size_t i = 0; i < slots_.size(); ++i) looking[i] = slots_[i].token && slots_[i].phase == Phase::Looking;
        for (const bool first : {true, false})
            for (size_t i = 0; i < slots_.size(); ++i)
                if (slots_[i].token && looking[i] == first) step(slots_[i], clock, game);
        for (const auto& slot : slots_) care(slot, cared_for(slot, clock));
    }
};

} // namespace kw::recover
