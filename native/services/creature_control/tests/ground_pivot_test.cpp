// SPDX-License-Identifier: MIT
// Turning about a pivot (ground_pivot.cpp) in a small world that does the game's steps in the game's order: walk, turn,
// collide, then work out how far the body moved.
#include <array>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <map>
#include <string>
#include <string_view>
#include <vector>

#include "ground_pivot.h"
#include "internal.h"

#define CHECK(x) \
    do { \
        if (!(x)) { \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); \
            std::exit(1); \
        } \
    } while (0)

namespace kcc {
KilnOwner g_owner = 77;
Layout g_layout{};
bool stopping = false;
int warnings = 0;
void logf(int32_t level, const char*, ...) { warnings += level == KILN_LOG_WARN; }
bool world_stopping(uint64_t) { return stopping; }
}  // namespace kcc

namespace {
using namespace kcc;
constexpr double kPi = 3.14159265358979323846, kUnit = 4294967296.0;
constexpr int32_t kTurn = 5, kMove = 9;

struct Body {
    double x = 0, z = 0, heading = 0;      // where the engine has it
    double walk_x = 0, walk_z = 0;         // metres in a step
    double turn = 0;                       // radians in a step
    std::function<void(Body&, double from_x, double from_z)> collide;
    std::array<uint8_t, 56> transform{}, last{};
    std::array<uint8_t, 24> vector{};
    std::array<uint8_t, 16> network{};
};

struct Wrap {
    int32_t program, stage;
    KilnWrapStageFn fn;
    void* user;
    KilnHandle handle;
    bool active;
};

struct World {
    KilnWorldApi api{};
    KilnTickInfo tick{};
    std::map<KilnEntity, Body> bodies;
    std::vector<Wrap> wraps;
    std::vector<std::string> marked;
    KilnHandle next = 100;
    bool has_turning = true, has_moved = true, writes_vector = true, refuse_moved = false;
    KilnResult mark = KILN_OK;
    uint32_t disabled = 0;
    int unwraps = 0;
    int32_t running = 0;
    uint64_t epoch = 1;
} *g = nullptr;

template <size_t N>
void put(std::array<uint8_t, N>& to, size_t at, const auto& value) {
    static_assert(sizeof value <= N);
    std::memcpy(to.data() + at, &value, sizeof value);
}
template <class T, size_t N>
T get(const std::array<uint8_t, N>& from, size_t at) {
    T value;
    std::memcpy(&value, from.data() + at, sizeof value);
    return value;
}

void write_transform(std::array<uint8_t, 56>& to, const Body& b) {
    const int64_t at[] = {std::llround(b.x * kUnit), 0, std::llround(b.z * kUnit)};
    const float q[] = {0, static_cast<float>(std::sin(b.heading / 2)), 0, static_cast<float>(std::cos(b.heading / 2))};
    put(to, 0, at);
    put(to, 24, q);
}
void read_place(Body& b) {
    b.x = static_cast<double>(get<int64_t>(b.transform, 0)) / kUnit;
    b.z = static_cast<double>(get<int64_t>(b.transform, 16)) / kUnit;
}

int32_t KILN_CALL find(uint32_t kind, KilnStr name) {
    CHECK(kind == KILN_WORLD_SERVER);
    const std::string_view n(name.ptr, name.len);
    if (n == "actor_rotation") return g->has_turning ? kTurn : -1;
    if (n == "movement_vector") return g->has_moved ? kMove : -1;
    return -1;
}
int32_t KILN_CALL list(uint32_t, int32_t index, int32_t which, KilnStr* names, uint32_t capacity) {
    std::vector<KilnStr> all;
    if (index == kTurn && which == KILN_GAME_LIST_WRITE) all = {{"Actor", 5}, {"CurrentTransform", 16}};
    if (index == kMove && which == KILN_GAME_LIST_READ) all = {{"CurrentTransform", 16}, {"LastTransform", 13}};
    if (index == kMove && which == KILN_GAME_LIST_WRITE) {
        if (g->writes_vector) all.push_back({"MovementVector", 14});
        all.push_back({"NetworkMovementVelocity", 23});
    }
    for (size_t i = 0; i < all.size() && i < capacity; ++i) names[i] = all[i];
    return static_cast<int32_t>(all.size());
}
KilnResult KILN_CALL wrap(KilnOwner owner, uint32_t kind, int32_t index, int32_t stage, int32_t, KilnWrapStageFn fn, void* user,
                          KilnHandle* out) {
    CHECK(owner == g_owner && kind == KILN_WORLD_SERVER && fn && (index == kTurn || index == kMove));
    if (index == kMove && g->refuse_moved) return KILN_ERR_UNAVAILABLE;
    g->wraps.push_back({index, stage, fn, user, *out = g->next++, false});
    return KILN_OK;
}
KilnResult KILN_CALL unwrap(KilnHandle handle) {
    CHECK(std::erase_if(g->wraps, [&](const Wrap& w) { return w.handle == handle; }) == 1);
    ++g->unwraps;
    return KILN_OK;
}
KilnResult KILN_CALL info(KilnHandle handle, KilnGameWrapInfo* out) {
    for (const Wrap& w : g->wraps) {
        if (w.handle != handle) continue;
        out->state = w.active ? KILN_WRAP_ACTIVE : KILN_WRAP_PENDING;
        out->disabled = g->disabled, out->gone = 0, out->detail[0] = 0;
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL iterate(KilnGameSlice*, KilnSliceEntityFn each, void* user) {
    uint32_t row = 0;
    for (auto& [id, body] : g->bodies) {
        uint64_t iter[2]{id, 0};
        if (each(iter, row++, id, user)) break;
    }
    return KILN_OK;
}
void* KILN_CALL slot(KilnGameSlice*, const uint64_t* iter, int32_t which, int32_t i, uint32_t* size, uint8_t* writable) {
    Body& b = g->bodies.at(static_cast<KilnEntity>(iter[0]));
    *writable = which == KILN_GAME_LIST_WRITE;
    if ((g->running == kTurn && which == KILN_GAME_LIST_WRITE && i == 1) || (g->running == kMove && which == KILN_GAME_LIST_READ && i == 0))
        return *size = 56, b.transform.data();
    if (g->running == kMove && which == KILN_GAME_LIST_READ && i == 1) return *size = 72, b.last.data();
    CHECK(g->running == kMove && which == KILN_GAME_LIST_WRITE);
    if (i == 0) return *size = 24, b.vector.data();
    CHECK(i == 1);
    return *size = 16, b.network.data();
}
KilnResult KILN_CALL mark(KilnGameSlice*, const uint64_t* iter, int32_t which, int32_t i) {
    CHECK(which == KILN_GAME_LIST_WRITE);
    if (g->mark == KILN_OK) g->marked.push_back(std::to_string(iter[0]) + ":" + std::to_string(g->running) + ":" + std::to_string(i));
    return g->mark;
}

void stages(int32_t program, int32_t stage) {
    std::vector<uint32_t> ids;
    for (const auto& [id, body] : g->bodies) ids.insert(ids.end(), {static_cast<uint32_t>(id), 0, 0, 0});
    KilnGameSlice slice{};
    slice.size = sizeof slice;
    slice.world_kind = KILN_WORLD_SERVER;
    slice.count = static_cast<uint32_t>(g->bodies.size());
    slice.entity_ids = ids.data();
    slice.entity_stride = 16;
    slice.step = g->tick.step;
    slice.stage = stage;
    g->running = program;
    for (const Wrap& w : std::vector<Wrap>(g->wraps))
        if (w.active && w.program == program && w.stage == stage) w.fn(&slice, w.user);
}

struct Harness : World {
    Harness() {
        g = this;
        stopping = false;
        warnings = 0;
        api.header = {sizeof api, KILN_WORLD_VERSION};
        api.game_program_find = &::find;
        api.game_program_list = &::list;
        api.game_program_wrap = &::wrap;
        api.game_program_unwrap = &::unwrap;
        api.game_wrap_info = &::info;
        api.game_slice_iterate = &::iterate;
        api.game_slice_slot = &::slot;
        api.game_slice_mark = &::mark;
        tick.clock_delta = 2;
        ground_pivot_init(&api, true);
        ground_pivot_pre(epoch, &tick);
    }
    ~Harness() {
        ground_pivot_reset_for_test();
        g = nullptr;
    }

    // One step of the server world; the orders come from the drive program at the end of the step before.
    void run() {
        ++tick.step;
        for (Wrap& w : wraps) w.active = true;
        ground_pivot_pre(epoch, &tick);
        marked.clear();
        for (auto& [id, b] : bodies) {
            write_transform(b.last, b);
            b.x += b.walk_x, b.z += b.walk_z;
            write_transform(b.transform, b);
        }
        stages(kTurn, KILN_WRAP_BEFORE);
        for (auto& [id, b] : bodies) {
            b.heading += b.turn;
            const float q[] = {0, static_cast<float>(std::sin(b.heading / 2)), 0, static_cast<float>(std::cos(b.heading / 2))};
            put(b.transform, 24, q);
        }
        stages(kTurn, KILN_WRAP_AFTER);
        for (auto& [id, b] : bodies) {
            Body before;
            before.transform = b.last;
            read_place(before);
            read_place(b);
            if (b.collide) b.collide(b, before.x, before.z);
            write_transform(b.transform, b);
            const float moved[] = {static_cast<float>(b.x - before.x), 0, static_cast<float>(b.z - before.z)};
            const float velocity[] = {moved[0] * 30, 0, moved[2] * 30};
            const float speed = std::hypot(velocity[0], velocity[2]);
            put(b.vector, 0, velocity);
            put(b.vector, 12, moved);
            const float direction[] = {speed > 0 ? velocity[0] / speed : 0, 0, speed > 0 ? velocity[2] / speed : 0};
            put(b.network, 0, speed);
            put(b.network, 4, direction);
        }
        stages(kMove, KILN_WRAP_AFTER);
    }
};

float speed_of(const Body& b) { return get<float>(b.network, 0); }
float moved_x(const Body& b) { return get<float>(b.vector, 12); }
float moved_z(const Body& b) { return get<float>(b.vector, 20); }
bool near(double a, double b, double by = 1e-4) { return std::abs(a - b) <= by; }

// A point `along` metres from the middle.
std::array<double, 2> point(const Body& b, double along) {
    return {b.x + along * std::sin(b.heading), b.z + along * std::cos(b.heading)};
}

void test_nobody_asked() {
    Harness h;
    h.bodies[4].turn = 0.05;
    for (int i = 0; i < 5; ++i) h.run();
    CHECK(h.wraps.empty() && h.marked.empty() && h.bodies[4].x == 0 && h.bodies[4].z == 0);
}

void test_turns_about_its_haunches() {
    Harness h;
    Body& horse = h.bodies[4];
    Body& other = h.bodies[5];  // turns beside it without a pivot
    horse.x = 120.25, horse.z = -48.5, horse.heading = 0.3, horse.turn = other.turn = kPi / 60;
    const auto haunches = point(horse, -0.8);
    CHECK(ground_pivot_ready() && h.wraps.size() == 3);
    for (int i = 0; i < 60; ++i) {  // half a turn
        ground_pivot_order(4, -0.8f);
        h.run();
        const auto now = point(horse, -0.8);
        CHECK(near(now[0], haunches[0], 1e-3) && near(now[1], haunches[1], 1e-3));
        // Turning on the spot isn't walking, for the animation, the sounds and the other players alike.
        CHECK(speed_of(horse) == 0 && moved_x(horse) == 0 && moved_z(horse) == 0);
        CHECK(get<float>(horse.network, 4) == 0 && get<float>(horse.network, 12) == 0);
        CHECK(h.marked == (std::vector<std::string>{"4:5:1", "4:9:0", "4:9:1"}));
    }
    CHECK(near(horse.heading, 0.3 + kPi) && other.x == 0 && other.z == 0);
    CHECK(std::hypot(horse.x - 120.25, horse.z + 48.5) > 1.59);  // the middle went around: twice 0.8 m
    CHECK(h.wraps.size() == 3 && warnings == 0);
}

void test_in_front_of_the_body() {
    Harness h;
    Body& body = h.bodies[4];
    body.turn = -0.04;
    const auto head = point(body, 1.5);
    CHECK(ground_pivot_ready());
    for (int i = 0; i < 20; ++i) {
        ground_pivot_order(4, 1.5f);
        h.run();
    }
    const auto now = point(body, 1.5);
    CHECK(near(now[0], head[0], 1e-3) && near(now[1], head[1], 1e-3) && body.x > 0.5);
}

void test_an_order_holds_for_one_step() {
    Harness h;
    Body& body = h.bodies[4];
    body.turn = 0.05;
    CHECK(ground_pivot_ready());
    ground_pivot_order(4, -1);
    h.run();
    const double x = body.x, z = body.z;
    CHECK(x != 0 && !h.marked.empty());
    h.run();
    CHECK(body.x == x && body.z == z && h.marked.empty());
    ground_pivot_order(4, 0);  // the middle: as the game turns it
    h.run();
    CHECK(body.x == x && h.marked.empty());
}

void test_standing_still_writes_nothing() {
    Harness h;
    h.bodies[4].x = 3;
    CHECK(ground_pivot_ready());
    ground_pivot_order(4, -1);
    h.run();
    CHECK(h.marked.empty() && h.bodies[4].x == 3);
}

void test_walking_stays_walking() {
    Harness h;
    Body& body = h.bodies[4];
    body.turn = 0.05, body.walk_x = 0.1;
    CHECK(ground_pivot_ready());
    ground_pivot_order(4, -1);
    h.run();
    CHECK(near(moved_x(body), 0.1) && near(moved_z(body), 0) && near(speed_of(body), 3, 1e-2));
    CHECK(near(get<float>(body.network, 4), 1) && near(get<float>(body.vector, 0), 3, 1e-2));
}

// A walk that takes back just what the turn moved: the body stays where it is, and still walks.
void test_walking_against_the_turn() {
    Harness h;
    Body& against = h.bodies[4];
    against.turn = 0.1;
    against.walk_x = -(std::sin(0.1) * 1.0), against.walk_z = -(std::cos(0.1) - 1);
    CHECK(ground_pivot_ready());
    ground_pivot_order(4, -1);
    h.run();
    CHECK(near(against.x, 0) && near(against.z, 0));
    CHECK(near(moved_x(against), against.walk_x) && near(moved_z(against), against.walk_z));
    CHECK(near(speed_of(against), std::hypot(against.walk_x, against.walk_z) * 30, 1e-2));
}

void test_a_wall_stops_the_move() {
    // All of it, then half of it: what the wall took is no walk backwards.
    for (const double left : {0.0, 0.5}) {
        Harness h;
        Body& body = h.bodies[4];
        body.turn = 0.1;
        body.collide = [left](Body& b, double from_x, double from_z) {
            b.x = from_x + (b.x - from_x) * left, b.z = from_z + (b.z - from_z) * left;
        };
        CHECK(ground_pivot_ready());
        ground_pivot_order(4, -1);
        h.run();
        CHECK(near(body.x, std::sin(0.1) * left) && speed_of(body) == 0 && moved_x(body) == 0 && moved_z(body) == 0);
    }
}

// Along a wall in x: the turn's push to the side is gone, the rest slides on.
void test_a_wall_beside_the_body() {
    for (const double walk : {0.0, 0.1}) {
        Harness h;
        Body& body = h.bodies[4];
        body.heading = 0.6, body.turn = 0.1, body.walk_x = walk;
        body.collide = [](Body& b, double, double from_z) { b.z = from_z; };
        CHECK(ground_pivot_ready());
        ground_pivot_order(4, -1);
        h.run();
        CHECK(body.x > walk + 0.05 && body.z == 0);
        CHECK(near(moved_x(body), walk) && moved_z(body) == 0 && near(speed_of(body), walk * 30, 1e-2));  // a slide is no walk
    }
}

void test_a_new_world() {
    Harness h;
    Body& body = h.bodies[4];
    body.turn = 0.05;
    CHECK(ground_pivot_ready());
    ground_pivot_order(4, -1);
    h.epoch = 0;  // the world stopped
    h.run();
    CHECK(h.wraps.empty() && h.unwraps == 3 && body.x == 0 && !ground_pivot_ready());
    h.epoch = 2;
    h.run();
    CHECK(h.wraps.empty() && body.x == 0);  // an order of the old world, and nothing asked for in the new one
    CHECK(ground_pivot_ready() && h.wraps.size() == 3);
    ground_pivot_order(4, -1);
    h.run();
    CHECK(body.x != 0);
    ground_pivot_order(4, -1);
    const double x = body.x;
    stopping = true;
    h.run();
    CHECK(body.x == x);
}

void test_not_on_this_build() {
    {
        Harness h;
        h.has_moved = false;  // not in this world yet
        CHECK(!ground_pivot_ready() && h.wraps.empty() && warnings == 0);
        h.has_moved = true;
        CHECK(ground_pivot_ready());
    }
    {
        Harness h;
        h.writes_vector = false;
        CHECK(!ground_pivot_ready() && h.wraps.empty() && warnings == 1);
        CHECK(!ground_pivot_ready() && warnings == 1);  // said once for each world
    }
    {
        Harness h;
        h.refuse_moved = true;  // no half: without the second stage the turn would look like walking
        CHECK(!ground_pivot_ready() && h.wraps.empty() && h.unwraps == 2 && warnings == 1);
    }
    {
        Harness h;
        CHECK(ground_pivot_ready());
        h.disabled = KILN_WRAP_FAULT;
        CHECK(!ground_pivot_ready() && h.wraps.empty() && warnings == 1);
        ground_pivot_order(4, -1);
        h.bodies[4].turn = 0.1;
        h.run();
        CHECK(h.bodies[4].x == 0);
    }
    Harness h;
    ground_pivot_reset_for_test();
    ground_pivot_init(&h.api, false);  // the layout guard
    ground_pivot_pre(1, &h.tick);
    CHECK(!ground_pivot_ready() && h.wraps.empty());
}

// kiln: a pivot so far that one step's move can't be held by a position (finite, so taken with a warning) moves nothing:
// the body turns about its feet, as the game turns it, and its place is never wrapped around
void test_a_pivot_past_any_place() {
    Harness h;
    Body& body = h.bodies[4];
    body.x = 10, body.z = -20, body.turn = 0.05;
    CHECK(ground_pivot_ready());
    ground_pivot_order(4, 1e12f);
    h.run();
    CHECK(body.x == 10 && body.z == -20 && h.marked.empty());
    ground_pivot_order(4, -1e12f);
    h.run();
    CHECK(body.x == 10 && body.z == -20);
    ground_pivot_order(4, -1);  // a near one still moves it
    h.run();
    CHECK(body.x != 10);
    body.x = 1.5e9, body.z = 0, body.heading = 0;
    ground_pivot_order(4, -1);
    h.run();
    CHECK(body.x > 1.5e9);  // still inside signed 32.32
    body.x = 1.5e9, body.z = 0, body.heading = 0;
    ground_pivot_order(4, 4.5e10f);  // the destination fits but the displacement does not
    h.run();
    CHECK(body.x == 1.5e9 && body.z == 0);
}

void test_a_body_that_cannot_be_marked() {
    Harness h;
    Body& body = h.bodies[4];
    body.turn = 0.1;
    CHECK(ground_pivot_ready());
    h.mark = KILN_ERR_INVALID_ARGUMENT;
    for (int i = 0; i < 3; ++i) {
        ground_pivot_order(4, -1);
        h.run();
    }
    CHECK(body.x == 0 && warnings == 1);
    h.mark = KILN_ERR_UNAVAILABLE;  // no change tracker on this slot: written as the engine writes it
    ground_pivot_order(4, -1);
    h.run();
    CHECK(body.x != 0 && speed_of(body) == 0);
}

}  // namespace

int main() {
    test_nobody_asked();
    test_turns_about_its_haunches();
    test_in_front_of_the_body();
    test_an_order_holds_for_one_step();
    test_standing_still_writes_nothing();
    test_walking_stays_walking();
    test_walking_against_the_turn();
    test_a_wall_stops_the_move();
    test_a_wall_beside_the_body();
    test_a_new_world();
    test_not_on_this_build();
    test_a_body_that_cannot_be_marked();
    test_a_pivot_past_any_place();
    std::puts("ground pivot: a body turns about a point along itself, and only then");
}
