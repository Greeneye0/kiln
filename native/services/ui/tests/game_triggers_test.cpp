// SPDX-License-Identifier: MIT
// game_triggers.h (kiln#401): the game's trigger effect requests as a list of changes. Run by dualsense_test.sh.
#include <cstdio>
#include <iterator>

#include "../game_triggers.h"

static int checks = 0, fails = 0;
#define CHECK(x) \
    do { \
        ++checks; \
        if (!(x)) ++fails, std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); \
    } while (0)

using kui::trigger::GameRequests;

namespace {
constexpr uint32_t kOn = 1;
using Changes = GameRequests::Change[GameRequests::kKept + 8];

// The game as measured: 60 steps a second, one request in each, and a frame after each step.
struct Game {
    GameRequests requests;
    uint64_t now = 1000, steps = 0;
    void step(uint32_t effect) {
        now += 16;
        ++steps;
        requests.request(effect, kOn, now);
        requests.frame(steps, now);
    }
    void step_without_request() {
        now += 16;
        requests.frame(++steps, now);
    }
    void frame_without_step(uint64_t ms) {
        now += ms;
        requests.frame(steps, now);
    }
    uint64_t newest() const {
        GameRequests::Change c[GameRequests::kKept];
        const size_t n = requests.read(0, c, std::size(c));
        return n ? c[n - 1].seq : 0;
    }
};

// The first request is a change even without an effect, because it gives the setting.
void first_request_and_changes() {
    Changes c;
    Game g;
    CHECK(g.requests.read(0, c, std::size(c)) == 0);
    g.step(0);
    CHECK(g.requests.read(0, c, std::size(c)) == 1 && c[0].seq == 1 && c[0].effect == 0 && c[0].setting == kOn && !c[0].gap);
    for (int i = 0; i < 100; ++i) g.step(0);
    CHECK(g.newest() == 1);
    // the shortest effect in the game's data lasts 67 ms: its start and its end are both recorded
    for (int i = 0; i < 4; ++i) g.step(7);
    g.step(0);
    CHECK(g.requests.read(1, c, std::size(c)) == 2 && c[0].effect == 7 && c[1].effect == 0 && c[1].time_ms - c[0].time_ms == 64);
    // the player's setting alone is a change too
    g.requests.request(0, 0, g.now);
    CHECK(g.requests.read(3, c, std::size(c)) == 1 && c[0].effect == 0 && c[0].setting == 0);
}

// Two changes between two frames are both kept.
void changes_between_frames() {
    Changes c;
    Game g;
    g.step(0);
    g.requests.request(3, kOn, g.now), g.requests.request(4, kOn, g.now);
    CHECK(g.requests.read(1, c, std::size(c)) == 2 && c[0].effect == 3 && c[1].effect == 4);
    CHECK(g.requests.read(1, c, 1) == 1 && c[0].effect == 3);
}

// The pause menu, the title and a loading world: no steps.
void no_steps() {
    Changes c;
    Game g;
    g.step(5);
    // frames that are faster than the steps, and a slow one, end nothing
    for (int i = 0; i < 20; ++i) g.frame_without_step(4);
    CHECK(g.newest() == 1);
    g.step(5);
    g.frame_without_step(GameRequests::kPausedMs - 1);
    CHECK(g.newest() == 1);
    g.frame_without_step(1);
    CHECK(g.requests.read(1, c, std::size(c)) == 1 && c[0].effect == 0 && c[0].setting == kOn);
    for (int i = 0; i < 100; ++i) g.frame_without_step(16);
    CHECK(g.newest() == 2);
    g.step(5);  // the game continues with the same effect
    CHECK(g.requests.read(2, c, std::size(c)) == 1 && c[0].effect == 5);
}

// Without a step count, the requests alone show that the game runs.
void no_step_count() {
    Changes c;
    Game g;
    for (int i = 0; i < 100; ++i) {
        g.now += 16;
        g.requests.request(5, kOn, g.now);
        g.requests.frame(0, g.now);
    }
    CHECK(g.newest() == 1);
    g.frame_without_step(GameRequests::kPausedMs);
    CHECK(g.requests.read(1, c, std::size(c)) == 1 && c[0].effect == 0);
}

// Steps without a request: no player or no settings.
void steps_without_request() {
    Changes c;
    Game g;
    g.step(5);
    g.step_without_request();
    CHECK(g.newest() == 1);
    g.step_without_request();
    CHECK(g.requests.read(1, c, std::size(c)) == 1 && c[0].effect == 0);
}

// A slow reader gets the newest changes, and the first one is marked as a gap.
void slow_reader() {
    Changes c;
    Game g;
    for (uint32_t i = 0; i < GameRequests::kKept + 10; ++i) g.step(1 + i % 2);
    const size_t n = g.requests.read(2, c, std::size(c));
    CHECK(n == GameRequests::kKept && c[0].gap && !c[1].gap && c[0].seq == 11 && c[n - 1].seq == GameRequests::kKept + 10);
    CHECK(g.requests.read(10, c, std::size(c)) == GameRequests::kKept && !c[0].gap);
    CHECK(g.requests.read(g.newest(), c, std::size(c)) == 0);
    CHECK(g.requests.read(g.newest() + 5, c, std::size(c)) == 0);
    CHECK(g.requests.read(UINT64_MAX, c, std::size(c)) == 0);
    g.requests.world(1, g.now);
    g.requests.world(2, g.now);
    CHECK(g.requests.read(0, c, std::size(c)) == 1 && c[0].gap && !c[0].effect);
    g.step(1);
    CHECK(g.requests.read(0, c, std::size(c)) == 2 && !c[0].effect && c[1].effect == 1);
}

// The last listener leaves during an effect: a later listener must not find that effect as the newest change.
void last_listener_leaves() {
    Changes c;
    Game g;
    g.step(5);
    g.requests.stop(g.now);
    CHECK(g.requests.read(1, c, std::size(c)) == 1 && c[0].effect == 0 && c[0].setting == kOn);
    g.requests.stop(g.now);
    g.frame_without_step(1000);
    CHECK(g.newest() == 2);
    // then the first request is a change even without an effect, and the numbers continue
    g.step(0);
    CHECK(g.requests.read(2, c, std::size(c)) == 1 && c[0].seq == 3 && c[0].effect == 0);
    g.step(5);
    CHECK(g.newest() == 4);
}
}  // namespace

int main() {
    first_request_and_changes();
    changes_between_frames();
    no_steps();
    no_step_count();
    steps_without_request();
    slow_reader();
    last_listener_leaves();
    std::printf("game_triggers: %d checks, %d failed\n", checks, fails);
    return fails != 0;
}
