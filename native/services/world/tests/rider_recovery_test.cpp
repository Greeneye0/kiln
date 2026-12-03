// SPDX-License-Identifier: MIT
#include "../rider_recovery.h"

#include <cassert>
#include <iostream>
#include <thread>
#include <vector>

using namespace kw::recover;

struct Game {
    Live state = Live::Same;
    bool qualification = true;
    bool qualified_alternate = true;
    bool protection_ok = true;
    // Per-route place() answers. Accepted counts a displacement.
    Place nearby = Place::Accepted, escape = Place::Accepted, engine = Place::Accepted;
    bool landed = false;   // settled(): verified standing at the last accepted destination
    bool refused = false;  // placement_refused(): the last accepted move failed its native verification
    bool here = false;     // standing_here(): verified standing where the rider is now
    // The provider holds a same-destination resubmission (a transient final-revalidation refusal) or a move still in
    // flight: its standing_here() answers false until it drops them, and a move in flight could still land.
    bool placing = false;
    int releases = 0, here_calls = 0, abandoned = 0;
    std::vector<Destination> moves;

    bool qualified(const Key&) const { return qualification && qualified_alternate; }
    KilnHandle acquire(const Key&) const { return protection_ok ? 9 : 0; }
    bool protected_now(KilnHandle token) const { return token == 9 && protection_ok; }
    Live live(const Key&) const { return state; }
    Place answer(Destination route) const {
        return route == Destination::Nearby ? nearby : route == Destination::Escape ? escape : engine;
    }
    bool can_place(const Key&, Destination route, uint32_t) const { return answer(route) == Place::Accepted; }
    Place place(const Key&, Destination route, uint32_t, KilnHandle protection) {
        assert(protection == 9);
        const auto result = answer(route);
        if (result == Place::Accepted) {
            moves.push_back(route);
            refused = landed = false;
        }
        return result;
    }
    bool settled(const Key&) const { return landed; }
    bool placement_refused(const Key&) const { return refused; }
    bool standing_here(const Key&) { ++here_calls; return here && !placing; }
    // The core stopped placing this rider (Stranded): the provider drops its search and resubmission and refuses any
    // move still in flight.
    void abandon(const Key& key) { assert(key == rider_key); ++abandoned; placing = false; }
    // Every finish drops the provider's per-rider state before the protection goes.
    void release(KilnHandle token) { assert(token == 9); ++releases; assert(forgotten == releases); }
    void forget(const Key& key) { assert(key == rider_key); ++forgotten; }
    static constexpr Key rider_key{1, 3, 11, 12};
    int forgotten = 0;
};

static constexpr Key rider{1, 3, 11, 12};

static KilnHandle forced(Recovery& service, Game& game, uint32_t clock) {
    const auto token = service.begin(rider, 1, game);
    assert(token);
    assert(service.prepare(token, true, clock, game));
    service.detached(token);
    return token;
}

int main() {
    // Admission needs qualification and protection; nothing moves or releases on a refusal.
    {
        Recovery service;
        Game game;
        game.qualification = false;
        assert(service.begin(rider, 1, game) == 0);
        game.qualification = true;
        game.qualified_alternate = false;
        assert(service.begin(rider, 1, game) == 0);
        game.qualified_alternate = true;
        game.protection_ok = false;
        assert(service.begin(rider, 1, game) == 0);
        assert(game.moves.empty() && game.releases == 0);
    }
    // Voluntary exit looks ahead; a forced exit revokes at once and never displaces an attached rider.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(token && service.valid(token, game));
        std::thread([&] { assert(service.worker_valid(token)); }).join();
        assert(service.begin(rider, 2, game) == 0);
        game.nearby = game.engine = Place::Refused;
        assert(!service.prepare(token, false, 100, game));
        assert(service.valid(token, game));
        game.nearby = Place::Accepted;
        assert(service.prepare(token, false, 101, game));
        assert(!service.valid(token, game));
        std::thread([&] { assert(!service.worker_valid(token)); }).join();
        service.tick(102, game);
        assert(game.moves.empty());  // still attached
        service.detached(token);
        service.tick(103, game);
        assert(game.moves.size() == 1 && game.moves[0] == Destination::Nearby && game.releases == 0);
        game.landed = true;
        service.tick(104, game);
        assert(game.releases == 1 && service.outcome(token) == Outcome::Standing);
        service.detached(token);
        service.tick(105, game);
        assert(game.moves.size() == 1 && game.releases == 1);
    }
    // The ladder: nearby, escape above the blocker, the engine destination, then a fresh nearby search around where
    // the rider is now. A refused route is
    // skipped in the same tick; a failed native verification takes the next rung.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Refused;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(game.moves.size() == 1 && game.moves[0] == Destination::Escape);
        service.tick(102, game);
        assert(game.moves.size() == 1);  // the accepted move has no result yet
        game.refused = true;
        service.tick(103, game);
        assert(game.moves.size() == 2 && game.moves[1] == Destination::EngineDestination);
        game.refused = true;
        game.nearby = Place::Accepted;  // the fresh search around the rider's new position finds a candidate
        service.tick(104, game);
        assert(game.moves.size() == 3 && game.moves[2] == Destination::Nearby);
        game.refused = true;
        service.tick(105, game);
        // Ladder exhausted: no further displacement, protection kept, new mortal admission sealed.
        assert(game.moves.size() == 3 && game.releases == 0 && service.faulted());
        assert(service.outcome(token) == Outcome::Stranded);
        auto other = rider;
        ++other.child;
        assert(service.begin(other, 2, game) == 0);
        for (uint32_t clock = 106; clock < 100 + DeadlineClocks + SettleGraceClocks + 50; ++clock) service.tick(clock, game);
        assert(game.moves.size() == 3 && game.releases == 0);
        game.here = true;
        service.tick(500, game);
        assert(game.releases == 1 && service.outcome(token) == Outcome::LateStanding && service.empty());
    }
    // A full ladder of failed moves is bounded at MaxMoves accepted displacements.
    {
        Recovery service;
        Game game;
        const auto token = forced(service, game, 100);
        for (uint32_t clock = 101; clock < 130; ++clock) {
            service.tick(clock, game);
            game.refused = true;
        }
        assert(game.moves.size() == MaxMoves);
        assert(game.moves[0] == Destination::Nearby && game.moves[1] == Destination::Escape &&
               game.moves[2] == Destination::EngineDestination && game.moves[3] == Destination::Nearby);
        assert(service.outcome(token) == Outcome::Stranded && game.releases == 0);
    }
    // A pending search keeps its rung and the deadline still ends placement attempts.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        // A repeated forced exit cannot extend the deadline.
        assert(service.prepare(token, true, 150, game));
        for (uint32_t clock = 101; clock < 100 + DeadlineClocks; ++clock) service.tick(clock, game);
        assert(game.moves.empty() && service.outcome(token) == Outcome::None);
        service.tick(100 + DeadlineClocks, game);
        assert(game.moves.empty() && service.outcome(token) == Outcome::Stranded && service.faulted());
        assert(game.releases == 0);
    }
    // An accepted move at the deadline may still settle within the grace; after it the rider is stranded.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        service.tick(100 + DeadlineClocks - 2, game);
        game.nearby = Place::Accepted;
        service.tick(100 + DeadlineClocks - 1, game);
        assert(game.moves.size() == 1);
        service.tick(100 + DeadlineClocks + SettleGraceClocks - 1, game);
        assert(service.outcome(token) == Outcome::None && game.releases == 0);
        game.landed = true;
        service.tick(100 + DeadlineClocks + SettleGraceClocks - 1, game);
        assert(service.outcome(token) == Outcome::Standing && game.releases == 1);
    }
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        game.nearby = Place::Accepted;
        service.tick(100 + DeadlineClocks - 1, game);
        service.tick(100 + DeadlineClocks + SettleGraceClocks, game);
        assert(game.moves.size() == 1 && service.outcome(token) == Outcome::Stranded && game.releases == 0);
    }
    // Still attached at the deadline: no displacement ever, stranded with protection.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, true, 100, game));
        for (uint32_t clock = 101; clock <= 100 + DeadlineClocks + SettleGraceClocks; ++clock) service.tick(clock, game);
        assert(game.moves.empty() && service.outcome(token) == Outcome::Stranded && game.releases == 0);
        assert(game.here_calls == 0);  // an attached rider is not judged standing
        service.detached(token);
        game.here = true;
        service.tick(500, game);
        assert(service.outcome(token) == Outcome::LateStanding && game.releases == 1);
    }
    // Wraparound of the simulation clock.
    {
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        const uint32_t start = UINT32_MAX - 5;
        const auto token = forced(service, game, start);
        service.tick(start + 1, game);
        assert(service.outcome(token) == Outcome::Stranded && game.moves.empty());
    }
    // The exact identity ended: release without a move. A replacement is unaffected and idempotent.
    for (auto end : {Live::Replaced, Live::Dead, Live::WorldEnded}) {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        game.state = end;
        service.tick(102, game);
        assert(game.releases == 1 && game.moves.empty() && service.outcome(token) == Outcome::Ended);
        game.state = Live::Same;
        game.nearby = Place::Accepted;
        const auto next = service.begin(rider, 2, game);
        assert(next && next != token && !service.faulted());
        service.detached(token);
        assert(!service.prepare(token, true, 103, game));
        service.tick(103, game);
        assert(service.valid(next, game) && game.moves.empty() && game.releases == 1);
    }
    // An unknown identity cannot be moved; the deadline seals admissions while protection stays.
    {
        Recovery service;
        Game game;
        const auto token = forced(service, game, 100);
        game.state = Live::Unknown;
        service.tick(100 + DeadlineClocks, game);
        assert(service.faulted() && game.moves.empty() && game.releases == 0);
        game.state = Live::Same;
        game.here = true;
        service.tick(100 + DeadlineClocks + 1, game);
        assert(service.outcome(token) == Outcome::LateStanding && game.releases == 1);
    }
    // Lost protection while recovering ends Kiln's moves and seals admission.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        game.protection_ok = false;
        service.tick(101, game);
        assert(service.faulted() && game.moves.empty() && service.outcome(token) == Outcome::Stranded);
    }
    // Owner unload or provider loss: worker permits close at once; protection is retained.
    {
        Recovery service;
        Game game;
        assert(!service.provider_lost(80) && !service.faulted());
        const auto token = service.begin(rider, 1, game);
        assert(token && service.worker_valid(token));
        assert(service.provider_lost(100) && service.faulted());
        std::thread([&] { assert(!service.worker_valid(token)); }).join();
        assert(!service.provider_lost(120) && game.releases == 0);
        service.detached(token);
        service.tick(101, game);
        assert(game.moves.size() == 1);
        game.landed = true;
        service.tick(102, game);
        assert(game.releases == 1 && service.outcome(token) == Outcome::Standing && service.empty());
    }
    // World stop drops everything; an old token never addresses the next world's rider.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        service.world_stopped();
        assert(service.empty() && !service.worker_valid(token));
        auto next = rider;
        ++next.world;
        const auto newer = service.begin(next, 2, game);
        assert(newer && newer != token && service.worker_valid(newer));
        service.detached(token);
        assert(service.worker_valid(newer));
    }
    // Stranded ends placement for good: the provider is told at once, so a resubmission it still holds (a transient
    // refusal that kept waiting on budget past the grace) or a move in flight can neither land after the deadline nor
    // keep standing_here() false forever. The rider then reaches LateStanding.
    {
        Recovery service;
        Game game;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(game.moves.size() == 1);
        game.placing = true;
        for (uint32_t clock = 102; clock < 100 + DeadlineClocks + SettleGraceClocks; ++clock) service.tick(clock, game);
        assert(service.outcome(token) == Outcome::None && game.abandoned == 0);
        service.tick(100 + DeadlineClocks + SettleGraceClocks, game);
        assert(service.outcome(token) == Outcome::Stranded && game.abandoned == 1 && !game.placing);
        game.here = true;
        service.tick(100 + DeadlineClocks + SettleGraceClocks + 1, game);
        assert(service.outcome(token) == Outcome::LateStanding && game.releases == 1 && game.moves.size() == 1);
    }
    // Every way into Stranded tells the provider: an exhausted ladder, a deadline, lost protection.
    {
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        forced(service, game, 100);
        service.tick(101, game);
        assert(service.faulted() && game.abandoned == 1);
    }
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        forced(service, game, 100);
        game.protection_ok = false;
        service.tick(101, game);
        assert(service.faulted() && game.abandoned == 1);
    }
    // A rider that dies while its removal is still unconfirmed ends there: the next life (the same entity, generation
    // and session after a respawn) inherits no protection, no seal and no move.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, true, 100, game));
        game.state = Live::Dead;
        service.tick(101, game);
        assert(service.outcome(token) == Outcome::Ended && game.releases == 1 && !service.faulted());
        game.state = Live::Same;
        service.detached(token);
        for (uint32_t clock = 102; clock <= 100 + DeadlineClocks + SettleGraceClocks + 10; ++clock) service.tick(clock, game);
        assert(game.moves.empty() && game.releases == 1 && !service.faulted() && service.empty());
    }
    std::cout << "rider recovery: PASS\n";
}
