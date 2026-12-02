// SPDX-License-Identifier: MIT
#include "../rider_recovery.h"

#include <cassert>
#include <iostream>
#include <thread>

using namespace kw::recover;

struct Game {
    Live state = Live::Same;
    bool qualification = true;
    bool qualified_alternate = true;
    bool protection_ok = true;
    bool primary = true;
    bool alternate = true;
    bool terminal_done = false;
    bool landed = false;
    bool refused = false;
    int moves = 0, terminal_calls = 0, releases = 0;
    Destination route = Destination::Nearby;

    bool qualified(const Key&) const { return qualification && qualified_alternate; }
    KilnHandle acquire(const Key&) const { return protection_ok ? 9 : 0; }
    bool protected_now(KilnHandle token) const { return token == 9 && protection_ok; }
    Live live(const Key&) const { return state; }
    bool can_place(const Key&, Destination place, uint32_t) const {
        return place == Destination::Nearby ? primary : alternate;
    }
    bool place(const Key& key, Destination place, uint32_t clock, KilnHandle protection) {
        assert(protection == 9);
        if (!can_place(key, place, clock)) return false;
        ++moves;
        route = place;
        return true;
    }
    bool settled(const Key&) const { return landed; }
    bool placement_refused(const Key&) const { return refused; }
    bool terminal(const Key&, bool) { ++terminal_calls; return terminal_done; }
    void release(KilnHandle token) { assert(token == 9); ++releases; }
};

static constexpr Key rider{1, 3, 11, 12};

int main() {
    {
        Recovery service;
        Game game;
        game.qualification = false;
        assert(service.begin(rider, 1, game) == 0);
        game.qualification = true;
        game.qualified_alternate = false;
        assert(service.begin(rider, 1, game) == 0);
        assert(game.moves == 0 && game.releases == 0);
    }
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(token && service.valid(token, game));
        std::thread([&] { assert(service.worker_valid(token)); }).join();
        assert(service.begin(rider, 2, game) == 0);
        game.primary = game.alternate = false;
        assert(!service.prepare(token, false, 100, game));
        assert(service.valid(token, game));
        game.primary = true;
        assert(service.prepare(token, false, 101, game));
        assert(!service.valid(token, game));
        std::thread([&] { assert(!service.worker_valid(token)); }).join();
        service.tick(102, game);
        assert(game.moves == 0); // do not displace an attached rider
        game.primary = false;
        game.alternate = true;
        service.detached(token);
        service.tick(103, game);
        assert(game.moves == 1 && game.route == Destination::EngineDestination && game.releases == 0);
        game.landed = true;
        service.tick(104, game);
        assert(game.releases == 1);
        service.detached(token);
        service.tick(105, game);
        assert(game.moves == 1 && game.releases == 1);
    }
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, true, 100, game));
        service.detached(token);
        service.tick(101, game);
        assert(game.moves == 1 && game.route == Destination::Nearby);
        service.tick(102, game);
        assert(game.moves == 1 && game.releases == 0); // the accepted native move still has no result
        game.refused = true;
        service.tick(104, game);
        assert(game.moves == 2 && game.route == Destination::EngineDestination && game.releases == 0);
        service.tick(107, game); // a second refusal exhausts the candidate routes
        service.tick(100 + DeadlineClocks - 1, game);
        assert(game.moves == 2 && game.terminal_calls == 0 && game.releases == 0);
        game.terminal_done = true;
        service.tick(100 + DeadlineClocks, game);
        assert(game.terminal_calls == 1 && game.releases == 1);
    }
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        game.protection_ok = false;
        service.tick(100, game);
        std::thread([&] { assert(!service.worker_valid(token)); }).join();
        game.protection_ok = true;
        service.tick(101, game);
        assert(!service.worker_valid(token));
        service.world_stopped();
        assert(service.empty());
        assert(!service.worker_valid(token));
        auto next = rider;
        ++next.world;
        const auto newer = service.begin(next, 2, game);
        assert(newer && newer != token && service.worker_valid(newer));
        service.detached(token);
        assert(service.worker_valid(newer));
        game.state = Live::Unknown;
        service.tick(102, game);
        std::thread([&] { assert(!service.worker_valid(newer)); }).join();
    }
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 2, game);
        assert(token);
        game.primary = game.alternate = false;
        const uint32_t start = UINT32_MAX - 5;
        assert(service.prepare(token, true, start, game));
        assert(!service.valid(token, game));
        service.detached(token);
        assert(service.prepare(token, true, start + 2, game));
        service.tick(start + DeadlineClocks - 1, game);
        assert(game.terminal_calls == 0 && game.releases == 0);
        game.terminal_done = true;
        service.tick(start + DeadlineClocks, game);
        assert(game.terminal_calls == 1 && game.releases == 1);
    }
    {
        Recovery service;
        Game game;
        assert(!service.provider_lost(80) && !service.faulted());
        const auto token = service.begin(rider, 1, game);
        assert(token && service.worker_valid(token));
        assert(service.provider_lost(100) && service.faulted());
        std::thread([&] { assert(!service.worker_valid(token)); }).join();
        assert(!service.provider_lost(120) && game.releases == 0);
        game.state = Live::Unknown;
        assert(service.prepare(token, true, 130, game));
        service.detached(token);
        game.state = Live::Same;
        game.primary = game.alternate = false;
        service.tick(100 + DeadlineClocks - 1, game);
        assert(game.terminal_calls == 0 && game.moves == 0 && game.releases == 0);
        game.terminal_done = true;
        service.tick(100 + DeadlineClocks, game);
        assert(game.terminal_calls == 1 && game.releases == 1 && service.empty());
    }
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, true, 100, game));
        game.state = Live::Unknown;
        service.tick(100 + DeadlineClocks, game);
        assert(service.faulted() && game.moves == 0 && game.releases == 0 && game.terminal_calls == 0);
        auto other = rider;
        ++other.child;
        game.state = Live::Same;
        assert(service.begin(other, 2, game) == 0);
        service.tick(100 + DeadlineClocks + 1, game);
        assert(game.terminal_calls == 1 && game.releases == 0);
        game.terminal_done = true;
        service.tick(100 + DeadlineClocks + 2, game);
        assert(game.terminal_calls == 2 && game.releases == 1 && service.empty());
    }
    for (auto end : {Live::Replaced, Live::Dead, Live::WorldEnded}) {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        service.prepare(token, true, 100, game);
        service.detached(token);
        game.state = end;
        service.tick(101, game);
        assert(game.releases == 1 && game.moves == 0);
        game.state = Live::Same;
        const auto new_token = service.begin(rider, 2, game);
        assert(new_token && new_token != token);
        service.detached(token);
        service.tick(102, game);
        assert(service.valid(new_token, game) && game.moves == 0 && game.releases == 1);
    }
    std::cout << "rider recovery: PASS\n";
}
