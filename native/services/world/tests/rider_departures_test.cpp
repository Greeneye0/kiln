// SPDX-License-Identifier: MIT
// A step of the server world as far as a seated rider's teleport goes: the mods' Pre, the game's teleports, its seats.
#include "../rider_departures.h"

#include <cstdio>
#include <functional>
#include <thread>
#include <vector>

namespace departures = kw::departures;

namespace {
constexpr KilnEntity Nobody = ~KilnEntity{0};
int checks = 0, failed = 0;

void check(bool value, const char* what) {
    ++checks;
    if (!value) ++failed, std::printf("FAILED: %s\n", what);
}

struct Rider {
    KilnEntity id;
    KilnEntity seat = 0;  // the parent in the seat's component; 0: no seat
    bool teleport = false;
    uint8_t applied = 0;
    float target = 0, at = 0;
};

struct World {
    std::vector<Rider> riders;
    static inline World* current = nullptr;
    // The engine's lookup, as the teleport program does it: where the components are now.
    static departures::Seat find(const departures::Rider& it) {
        for (Rider& r : current->riders)
            if (r.id == it.rider && r.teleport && r.seat) return {&r.applied, &r.seat};
        return {};
    }
    float creature = 5;
    KilnEntity creature_id = 900;

    void publish() {
        current = this;
        std::vector<departures::Rider> called;
        for (Rider& r : riders)
            if (r.teleport && !r.applied && r.seat) called.push_back({r.id, r.seat, false});
        departures::publish(called, &find);
    }

    // The game's teleport program for some of the riders. `waits`: it still searches for ground at the target.
    void teleports(size_t from, size_t to, bool waits = false) {
        departures::Waiting waited;
        departures::waiting(waited);
        for (size_t i = from; i < to; ++i) {
            Rider& r = riders[i];
            if (!r.teleport || r.applied || waits) continue;
            r.at = r.target;
            r.applied = 1;
        }
        departures::let_go(waited, Nobody);
    }
    // Its seat programs, later in the same step: a parent they don't find leaves the rider alone.
    void seats() {
        for (Rider& r : riders)
            if (r.seat == creature_id) r.at = creature;
    }
    void step(const std::function<void()>& mods = {}, bool waits = false) {
        publish();
        if (mods) mods();
        teleports(0, riders.size(), waits);
        seats();
    }
};

void one_rider() {
    World w{{{16, 900}}};
    w.step();
    check(w.riders[0].at == 5 && departures::gone().empty(), "the rider is carried");

    Rider& r = w.riders[0];
    r.teleport = true, r.target = 700;
    w.step({}, true);
    check(r.at == 5 && r.seat == 900 && departures::gone().empty(), "a teleport that waits: still carried");
    w.step();
    check(r.at == 700 && r.seat == Nobody, "applied: the rider is at the target after the step, not back on the seat");
    check(departures::gone() == std::vector<KilnEntity>{16}, "and the next Pre is told");
    w.creature = 6;
    departures::publish({}, nullptr);
    check(departures::gone().empty(), "once");
    w.seats();
    check(r.at == 700, "the creature flies on alone");
}

// A mod's Pre that runs after Kiln's (loaded or reloaded while somebody sits) cancels as well as one before it.
void cancelled_after_the_list() {
    World w{{{16, 900}}};
    Rider& r = w.riders[0];
    r.teleport = true, r.target = 700;
    w.step([&] { r.applied = 1; });
    check(r.at == 5 && r.seat == 900 && departures::gone().empty(), "a cancelled teleport: the rider keeps the seat");
}

void several() {
    World w{{{16, 900}, {17, 900}, {18, 900}}};
    w.riders[0].teleport = w.riders[2].teleport = true;
    w.riders[0].target = w.riders[2].target = 700;
    // The seat went to another creature in the meantime, or the component isn't the one that was listed.
    w.step([&] { w.riders[2].seat = 901; });
    check(w.riders[0].at == 700 && w.riders[1].at == 5 && w.riders[1].seat == 900, "only the teleported rider leaves");
    check(w.riders[2].seat == 901 && departures::gone() == std::vector<KilnEntity>{16}, "another seat is left alone");
}

// A Pre after Kiln's moves the components in memory (somebody joined or left), or takes one away.
void moved_in_memory() {
    World w{{{16, 900}, {17, 900}}};
    w.riders[0].teleport = w.riders[1].teleport = true;
    w.riders[0].target = w.riders[1].target = 700;
    std::vector<Rider> old;
    w.step([&] {
        std::vector<Rider> moved{{30, 900}, w.riders[1], w.riders[0]};
        old.swap(w.riders);
        w.riders = moved;
        w.riders[1].teleport = false;
    });
    check(w.riders[2].at == 700 && w.riders[2].seat == Nobody, "the rider is found where they are now");
    check(w.riders[0].seat == 900 && w.riders[1].seat == 900 && old[0].seat == 900 && old[1].seat == 900,
          "nobody else's memory is written");
    check(departures::gone() == std::vector<KilnEntity>{16}, "and only they have left");
    departures::publish({}, nullptr);
}

void more_than_fit() {
    World w;
    for (KilnEntity i = 0; i < departures::Max + 3; ++i) w.riders.push_back({100 + i, 900, true, 0, 700});
    w.step();
    check(departures::gone().size() == departures::Max, "a full list");
    check(w.riders[departures::Max].at == 5, "one who doesn't fit stays seated");
    departures::publish({}, nullptr);
}

// The game may split its teleports over several jobs.
void jobs() {
    for (int round = 0; round < 200; ++round) {
        World w;
        for (KilnEntity i = 0; i < 8; ++i) w.riders.push_back({100 + i, 900, i != 3, 0, 700});
        w.publish();
        std::thread other([&] { w.teleports(4, 8); });
        w.teleports(0, 4);
        other.join();
        w.seats();
        bool right = departures::gone().size() == 7;
        for (const Rider& r : w.riders) right &= r.at == (r.id == 103 ? 5 : 700) && r.seat == (r.id == 103 ? 900 : Nobody);
        if (!right) return check(false, "teleports split over two jobs");
    }
    check(true, "");
    departures::publish({}, nullptr);
}
}  // namespace

int main() {
    one_rider();
    cancelled_after_the_list();
    several();
    moved_in_memory();
    more_than_fit();
    jobs();
    std::printf("%d rider departures checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
