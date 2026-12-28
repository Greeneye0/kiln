// SPDX-License-Identifier: MIT
// The breeze on swinging lines without the game (line_wind_core.h, ../line_wind_format.h): the reader of the cook's mark against broken bytes, the
// breeze as a function of time and place, which lines of a made-up render instance get it through which setter, and what it does to a line in the
// game's own step, rebuilt from client 27410447 (Solver below says which parts are exact). `bench` prints what it costs a frame.
#include "line_wind_core.h"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <limits>
#include <memory>
#include <string>
#include <vector>

using namespace klw;

static int failures = 0;
#define CHECK(c)                                                    \
    do {                                                            \
        if (!(c)) {                                                 \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, #c); \
            ++failures;                                             \
        }                                                           \
    } while (0)
#define CHECK_IN(v, lo, hi)                                                                                                            \
    do {                                                                                                                               \
        const double got = (v);                                                                                                        \
        if (!(got >= (lo) && got <= (hi))) {                                                                                           \
            std::printf("FAIL %s:%d %s = %g, not in %g .. %g\n", __FILE__, __LINE__, #v, got, static_cast<double>(lo), static_cast<double>(hi)); \
            ++failures;                                                                                                                \
        }                                                                                                                              \
    } while (0)

namespace {

constexpr double kDegree = 57.29577951308232;
constexpr int64_t kSecond = 1'000'000'000;
// the game's own direction on client 27410447: (-sin 1 deg, 0, cos 1 deg)
const float kTo[3] = {-0.0174524064f, 0.f, 0.999847695f};

Breeze breeze() {
    Breeze b;
    CHECK(b.set(kTo[0], kTo[1], kTo[2]));
    return b;
}
double speed(const Air& a) { return std::sqrt(static_cast<double>(a.x) * a.x + static_cast<double>(a.y) * a.y + static_cast<double>(a.z) * a.z); }

// ---- the mark ----

template <class T>
void put(std::vector<uint8_t>& b, size_t at, T v) {
    if (b.size() < at + sizeof v) b.resize(at + sizeof v);
    std::memcpy(b.data() + at, &v, sizeof v);
}

// An encoded RenderModel with its chains2 behind each other; marks[i]: line i has a wind.
std::vector<uint8_t> model(const std::vector<bool>& marks) {
    std::vector<uint8_t> b(0x140);
    const size_t data = 0x100, lines = 0x140;
    put<int32_t>(b, 0xe0, static_cast<int32_t>(data - 0xe0));
    put<int32_t>(b, data + 8, static_cast<int32_t>(lines - (data + 8)));
    put<uint32_t>(b, data + 12, static_cast<uint32_t>(marks.size()));
    b.resize(lines + marks.size() * 140);
    for (size_t i = 0; i < marks.size(); ++i) {
        b[lines + i * 140] = 1;  // propagateRotation
        if (marks[i]) std::memcpy(b.data() + lines + i * 140 + 1, "KW1", 3);
    }
    return b;
}

// In a buffer of exactly its size: AddressSanitizer sees every byte read past it.
size_t count_exact(const std::vector<uint8_t>& b, size_t n) {
    const std::unique_ptr<uint8_t[]> copy(new uint8_t[n]);
    std::memcpy(copy.get(), b.data(), n);
    return kiln::line_wind::count(copy.get(), n);
}

void test_the_mark_is_found_and_broken_models_have_none() {
    CHECK(kiln::line_wind::count(nullptr, 0) == 0);
    CHECK(count_exact(model({}), model({}).size()) == 0);
    const auto plain = model({false, false}), some = model({false, true, true});
    CHECK(count_exact(plain, plain.size()) == 0);
    CHECK(count_exact(some, some.size()) == 2);
    auto broken = some;
    put<int32_t>(broken, 0xe0, -0xe8);  // chain starts before the file, but its lines field looks like a valid list
    put<int32_t>(broken, 0, 0x140);
    put<uint32_t>(broken, 4, 3);
    CHECK(count_exact(broken, broken.size()) == 0);
    for (size_t n = 0; n < some.size(); ++n) CHECK(count_exact(some, n) == 0);  // a line that isn't whole: no list at all
    const int32_t far[] = {std::numeric_limits<int32_t>::min(), -0x1000, -0xe1, -1, 1, 0x7fff, std::numeric_limits<int32_t>::max()};
    for (const size_t at : {size_t{0xe0}, size_t{0x108}, size_t{0x10c}})
        for (const int32_t v : far) {
            auto b = some;
            put(b, at, v);
            (void)count_exact(b, b.size());
        }
    uint32_t seed = 1;
    for (int round = 0; round < 20000; ++round) {
        auto b = some;
        for (int k = 0; k < 3; ++k) {
            seed = seed * 1664525u + 1013904223u;
            b[0xe0 + (seed >> 8) % (b.size() - 0xe0)] = static_cast<uint8_t>(seed >> 24);
        }
        (void)count_exact(b, b.size());
    }
}

// ---- the breeze ----

void test_a_direction_that_is_none_gives_no_wind() {
    const float nan = std::numeric_limits<float>::quiet_NaN(), inf = std::numeric_limits<float>::infinity();
    Breeze b;
    CHECK(!b.set(0, 0, 0) && !b.set(nan, 0, 1) && !b.set(inf, 0, 0) && !b.set(0, 0, 1e-9f) && !b.set(3, 0, 3));
    CHECK(b.set(0, 0, 1));
}

void test_the_breeze_is_the_cloths() {
    const Breeze b = breeze();
    const int64_t place[3] = {};
    double low = 1e9, high = 0, sum = 0;
    int n = 0;
    for (int64_t t = 0; t < 600 * kSecond; t += 20'000'000, ++n) {
        const Air a = b.at(b.here(t, place), 0);
        const double v = speed(a);
        low = std::min(low, v), high = std::max(high, v), sum += v;
        CHECK(std::abs(a.x / v - kTo[0]) < 1e-4 && a.y == 0 && std::abs(a.z / v - kTo[2]) < 1e-4);
    }
    CHECK_IN(low, 1.499, 1.9);   // 4 - 2.5
    CHECK_IN(high, 6.2, 6.501);  // 4 + 2.5
    CHECK_IN(sum / n, 3.9, 4.1);
}

void test_it_depends_on_the_time_alone() {
    const Breeze b = breeze();
    const int64_t place[3] = {int64_t{100} << 32, int64_t{20} << 32, int64_t{-300} * (int64_t{1} << 32)};
    // the same moment is the same air, whatever was asked before
    const Air a = b.at(b.here(3 * kSecond, place), 5);
    (void)b.at(b.here(3000 * kSecond, place), 5);
    const Air again = b.at(b.here(3 * kSecond, place), 5);
    CHECK(std::memcmp(&a, &again, sizeof a) == 0);
    // no jumps: the strongest change of the three waves together is 2.5 x 2 pi x (1/5.87 + 1/2.33 + 1/0.94) / 3 = 8.7 m/s in a second
    for (int64_t t = 0; t < 60 * kSecond; t += kSecond / 144)
        CHECK(std::abs(speed(b.at(b.here(t + kSecond / 144, place), 5)) - speed(b.at(b.here(t, place), 5))) < 8.8 / 144 + 1e-3);
    // clocks and places at the end of their range
    const int64_t most = std::numeric_limits<int64_t>::max(), least = std::numeric_limits<int64_t>::min();
    for (const int64_t t : {most, least, int64_t{0}, int64_t{-1}})
        for (const int64_t p : {most, least, int64_t{0}}) {
            const int64_t far[3] = {p, p, p};
            for (size_t i = 0; i < 200; ++i) CHECK_IN(speed(b.at(b.here(t, far), i)), 1.49, 6.51);
        }
}

void test_neighbours_are_not_in_step() {
    const Breeze b = breeze();
    const int64_t here[3] = {}, down[3] = {0, 0, int64_t{2} << 32}, across[3] = {int64_t{2} << 32, 0, 0};
    auto apart = [&](const int64_t* p, size_t i, const int64_t* q, size_t j) {  // the mean difference over a minute, m/s
        double sum = 0;
        int n = 0;
        for (int64_t t = 0; t < 60 * kSecond; t += 50'000'000, ++n) sum += std::abs(speed(b.at(b.here(t, p), i)) - speed(b.at(b.here(t, q), j)));
        return sum / n;
    };
    for (size_t i = 0; i + 1 < 30; ++i) CHECK(apart(here, i, here, i + 1) > 0.4);
    CHECK(apart(here, 0, down, 0) > 0.4 && apart(here, 0, across, 0) > 0.4);
}

// ---- which lines get it ----

struct Pool {
    uint64_t room = 512;
    uint8_t* blocks = reinterpret_cast<uint8_t*>(this);  // only bench dereferences the blocks
};
struct Queue {
    Pool* pool;
    uint16_t slot[0x840] = {};
};

// A render instance, its model's data and the render system, with the offsets put where no game has them.
struct Scene {
    Layout at{.model_chain = 0x20, .chain_lines = 8, .line_bytes = 140, .inst_lines = 0x10, .inst_count = 0x18, .record_bytes = 0x90, .inst_place = 0x20,
              .ctx_time = 0x8, .ctx_queue = 0x10, .ctx_pool = 0x18,
              .queue_pool = offsetof(Queue, pool), .queue_room = 0x840, .queue_slots = offsetof(Queue, slot),
              .pool_room = offsetof(Pool, room), .pool_blocks = offsetof(Pool, blocks)};
    std::vector<uint8_t> model, inst, ctx, records;
    Pool pool;
    Queue queue{&pool};
    struct Call {
        bool queued;
        uint32_t id;
        float v[3];
    };
    std::vector<Call> calls;

    Scene(const std::vector<bool>& marks, const std::vector<uint32_t>& ids, bool queued) {
        const size_t data = 0x40, lines = 0x60;
        put<int32_t>(model, at.model_chain, static_cast<int32_t>(data - at.model_chain));
        put<int32_t>(model, data + 8, static_cast<int32_t>(lines - (data + 8)));
        put<uint32_t>(model, data + 12, static_cast<uint32_t>(marks.size()));
        model.resize(lines + marks.size() * 140);
        for (size_t i = 0; i < marks.size(); ++i)
            if (marks[i]) std::memcpy(model.data() + lines + i * 140 + 1, "KW1", 3);
        for (size_t i = 0; i < ids.size(); ++i) put<uint32_t>(records, i * at.record_bytes, ids[i]);
        put<const uint8_t*>(inst, at.inst_lines, records.data());
        put<uint64_t>(inst, at.inst_count, ids.size());
        put<int64_t>(inst, at.inst_place + 16, int64_t{7} << 32);
        put<int64_t>(ctx, at.ctx_time, 5 * kSecond);
        put<void*>(ctx, at.ctx_queue, queued ? &queue : nullptr);
        put<void*>(ctx, at.ctx_pool, &pool);
    }
    uint32_t run(const Breeze& b, const void* no_inst = nullptr) {
        calls.clear();
        return blow(
            at, b, ctx.data(), no_inst ? nullptr : inst.data(), model.data(),
            [&](void* q, uint32_t id, const float* v) { CHECK(q == &queue); calls.push_back({true, id, {v[0], v[1], v[2]}}); },
            [&](void* p, uint32_t i, const float* v) { CHECK(p == &pool); calls.push_back({false, i, {v[0], v[1], v[2]}}); });
    }
};

void test_only_marked_lines_get_the_wind() {
    const Breeze b = breeze();
    Scene none({false, false, false}, {1, 2, 3}, true);
    std::memcpy(none.model.data() + 0x61, "KW2", 3);
    put<void*>(none.ctx, none.at.ctx_queue, none.model.data() + none.model.size());  // must not follow it without KW1
    CHECK(none.run(b) == 0 && none.calls.empty());

    Scene world({true, false, true, true}, {0x30001, 0x30002, 0, 0x30004}, true);  // the queue had no room for the third
    CHECK(world.run(b) == 2);
    CHECK(world.calls.size() == 2 && world.calls[0].queued && world.calls[0].id == 0x30001 && world.calls[1].id == 0x30004);
    CHECK_IN(world.calls[0].v[2], 1.49, 6.51);
    CHECK(world.calls[0].v[2] != world.calls[1].v[2]);
    const int64_t place[3] = {0, 0, int64_t{7} << 32};
    const Air want = b.at(b.here(5 * kSecond, place), 3);
    CHECK(world.calls[1].v[0] == want.x && world.calls[1].v[1] == want.y && world.calls[1].v[2] == want.z);

    // the pool's index is the id's low half and one less; a full pool gave 0xffff or, past its 32nd line, an id with an empty low half
    Scene figure({true, true, true}, {0x10001, 0x10000, 0x10020}, false);
    CHECK(figure.run(b) == 2);
    CHECK(figure.calls.size() == 2 && !figure.calls[0].queued && figure.calls[0].id == 0 && figure.calls[1].id == 0x1f);
}

void test_what_is_not_there_is_left_alone() {
    const Breeze b = breeze();
    Scene s({true, true}, {1, 2}, true);
    CHECK(s.run(b, &s) == 0);
    CHECK(blow(s.at, b, nullptr, s.inst.data(), s.model.data(), [](void*, uint32_t, const float*) {}, [](void*, uint32_t, const float*) {}) == 0);
    CHECK(blow(s.at, b, s.ctx.data(), s.inst.data(), nullptr, [](void*, uint32_t, const float*) {}, [](void*, uint32_t, const float*) {}) == 0);
    put<uint64_t>(s.inst, s.at.inst_count, 1000);  // more records than the model has lines
    CHECK(s.run(b) == 2);
    put<uint64_t>(s.inst, s.at.inst_count, 1);  // and fewer
    CHECK(s.run(b) == 1);
    put<uint64_t>(s.inst, s.at.inst_count, 0);
    CHECK(s.run(b) == 0);
    put<int32_t>(s.model, s.at.model_chain, INT32_MAX);  // no records, so the game's update didn't follow this either
    CHECK(s.run(b) == 0);
    put<int32_t>(s.model, s.at.model_chain, 0x20);
    put<uint64_t>(s.inst, s.at.inst_count, 2);
    put<const uint8_t*>(s.inst, s.at.inst_lines, nullptr);
    CHECK(s.run(b) == 0);
    put<const uint8_t*>(s.inst, s.at.inst_lines, s.records.data());
    put<void*>(s.ctx, s.at.ctx_queue, nullptr);
    put<void*>(s.ctx, s.at.ctx_pool, nullptr);
    CHECK(s.run(b) == 0);
    put<void*>(s.ctx, s.at.ctx_queue, &s.queue);
    put<int32_t>(s.model, 0x40 + 8, 0);
    CHECK(s.run(b) == 0);
    put<int32_t>(s.model, s.at.model_chain, 0);
    CHECK(s.run(b) == 0);
}

void test_only_slots_in_the_current_scene_are_written() {
    const Breeze b = breeze();
    Scene figure({true, true, true, true}, {32, 33, 0xffff, 0x10000}, false);
    figure.pool.room = 32;
    CHECK(figure.run(b) == 1 && figure.calls[0].id == 31);
    figure.pool.blocks = nullptr;
    CHECK(figure.run(b) == 0);

    Scene world(std::vector<bool>(7, true), {0x10000, 0x1083f, 0x10840, 0x1ffff, 1, 2, 0}, true);
    world.queue.slot[0x83f] = 511;
    world.queue.slot[1] = 512;
    world.queue.slot[2] = 0xffff;
    CHECK(world.run(b) == 2 && world.calls[0].id == 0x10000 && world.calls[1].id == 0x1083f);
    world.queue.pool = nullptr;
    CHECK(world.run(b) == 0);

    Scene bad({true}, {1}, false);
    put<uint64_t>(bad.inst, bad.at.inst_count, UINT64_MAX);
    CHECK(bad.run(b) == 0);
    put<uint64_t>(bad.inst, bad.at.inst_count, 1);
    put<uint32_t>(bad.model, 0x40 + 12, UINT32_MAX);
    CHECK(bad.run(b) == 0);
    put<uint32_t>(bad.model, 0x40 + 12, 1);
    put<int32_t>(bad.model, 0x40 + 8, -0x49);
    CHECK(bad.run(b) == 0);
    put<int32_t>(bad.model, bad.at.model_chain, -0x21);
    CHECK(bad.run(b) == 0);

    std::vector<uint32_t> ids(256);
    for (size_t i = 0; i < ids.size(); ++i) ids[i] = i + 1;
    Scene full(std::vector<bool>(256, true), ids, false);
    full.pool.room = 256;
    CHECK(full.run(b) == 256 && full.calls.back().id == 255);
}

// ---- what it does to a line ----

// One line in the game's step (client 27410447, solver 0x197e0), hanging down in a frame that doesn't turn or move.
// Exact: three substeps of a third of the frame (at most 33 ms), each joint's inverse mass, the air mixed into its motion, the 1.5 m cap, damping,
// gravity, and the order: motion, then distances, spheres and angle limits, after the substeps the reach.
// Simplified: distances and the angle limit are solved by plain projection (the game's are springs of the cook's stiffness that end up close to it), the
// bend stiffness is left out (it only holds a line stiller), a sphere pushes straight out.
struct Solver {
    int n = 5;
    double link = 0.1, inverse_mass = 1, damping = 0.01, gravity = 9.81, wind = 0;
    double angle_limit = 180 / kDegree, reach = 3;
    double sphere[4] = {0, 0, 0, 0};  // place and radius
    double p[8][3] = {}, before[8][3] = {};

    void hang() {
        for (int i = 0; i < n; ++i) p[i][0] = p[i][2] = before[i][0] = before[i][2] = 0, p[i][1] = before[i][1] = -link * i;
    }
    // chains.py _tune
    double drag() const { return std::min(std::min(wind * WIND_PER_SECOND, 1e6) / inverse_mass, 3.4028234663852886e38); }

    void step(double dt, const Air& air) {
        const double h = std::min(dt, 0.033) / 3, a[3] = {air.x, air.y, air.z};
        for (int sub = 0; sub < 3; ++sub) {
            for (int i = 1; i < n; ++i) {
                const double w = inverse_mass * (n > 2 ? 1 + 0.35 * (i - 1) / (n - 2) : 1), k = std::min(1.0, w * drag() * h);
                double d[3], len = 0;
                for (int c = 0; c < 3; ++c) d[c] = p[i][c] - before[i][c], d[c] += k * (a[c] * h - d[c]), len += d[c] * d[c];
                len = std::sqrt(len);
                const double scale = (len > 1.5 ? 1.5 / len : 1) * std::clamp(1 - damping * h, 0.0, 1.0);
                for (int c = 0; c < 3; ++c) before[i][c] = p[i][c], p[i][c] += d[c] * scale - (c == 1 ? gravity * h * h : 0);
            }
            for (int round = 0; round < 30; ++round) {
                for (int i = 1; i < n; ++i) {
                    keep_length(i);
                    if (sphere[3] > 0) push_out(i);
                    keep_angle(i);
                }
            }
        }
        for (int i = 1; i < n; ++i) {
            double d[3] = {p[i][0], p[i][1] + link * i, p[i][2]};
            const double len = std::sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]);
            if (len > reach)
                for (int c = 0; c < 3; ++c) p[i][c] += d[c] * (reach / len - 1);
        }
    }
    void keep_length(int i) {
        double d[3], len = 0;
        for (int c = 0; c < 3; ++c) d[c] = p[i][c] - p[i - 1][c], len += d[c] * d[c];
        len = std::max(std::sqrt(len), 1e-9);
        const double up = i > 1 ? 0.5 : 0, down = 1 - up, off = len - link;
        for (int c = 0; c < 3; ++c) p[i - 1][c] += d[c] / len * off * up, p[i][c] -= d[c] / len * off * down;
    }
    void push_out(int i) {
        double d[3], len = 0;
        for (int c = 0; c < 3; ++c) d[c] = p[i][c] - sphere[c], len += d[c] * d[c];
        len = std::max(std::sqrt(len), 1e-9);
        if (len < sphere[3])
            for (int c = 0; c < 3; ++c) p[i][c] = sphere[c] + d[c] / len * sphere[3];
    }
    // the angle between a link and the one above it, the first one's to straight down
    void keep_angle(int i) {
        double u[3] = {0, -1, 0}, d[3], dl = 0, ul = 1;
        if (i > 1) {
            ul = 0;
            for (int c = 0; c < 3; ++c) u[c] = p[i - 1][c] - p[i - 2][c], ul += u[c] * u[c];
        }
        for (int c = 0; c < 3; ++c) d[c] = p[i][c] - p[i - 1][c], dl += d[c] * d[c];
        ul = std::max(std::sqrt(ul), 1e-9), dl = std::max(std::sqrt(dl), 1e-9);
        double cosine = 0, side[3], sl = 0;
        for (int c = 0; c < 3; ++c) u[c] /= ul, d[c] /= dl, cosine += u[c] * d[c];
        if (cosine >= std::cos(angle_limit) - 1e-12) return;
        for (int c = 0; c < 3; ++c) side[c] = d[c] - u[c] * cosine, sl += side[c] * side[c];
        sl = std::max(std::sqrt(sl), 1e-9);
        for (int c = 0; c < 3; ++c) p[i][c] = p[i - 1][c] + dl * (u[c] * std::cos(angle_limit) + side[c] / sl * std::sin(angle_limit));
    }
    // how far the line leans down the wind, root to tip, in degrees
    double lean() const { return std::atan2(p[n - 1][2] * kTo[2] + p[n - 1][0] * kTo[0], -p[n - 1][1]) * kDegree; }
    double longest() const {
        double most = 0;
        for (int i = 1; i < n; ++i) {
            double len = 0;
            for (int c = 0; c < 3; ++c) len += (p[i][c] - p[i - 1][c]) * (p[i][c] - p[i - 1][c]);
            most = std::max(most, std::sqrt(len) / link);
        }
        return most;
    }
    bool finite() const {
        for (int i = 0; i < n; ++i)
            for (int c = 0; c < 3; ++c)
                if (!std::isfinite(p[i][c]) || std::abs(p[i][c]) > 10) return false;
        return true;
    }
};

const int64_t kOrigin[3] = {};

void test_a_line_without_wind_moves_as_before() {
    // the cook writes a drag of 0 for it: not one bit differs, whatever the air is
    Solver still, asked;
    still.hang(), asked.hang();
    for (Solver* s : {&still, &asked}) s->p[4][2] += 0.05;  // it swings
    for (int f = 0; f < 600; ++f) {
        still.step(1.0 / 60, {});
        asked.step(1.0 / 60, {-0.1f, 0, 6.5f});
        CHECK(std::memcmp(still.p, asked.p, sizeof still.p) == 0);
    }
}

struct Swing {
    double low = 1e9, high = -1e9, mean = 0;
};
Swing swing(Solver s, const Breeze& b, double fps, double seconds) {
    s.hang();
    Swing out;
    int n = 0;
    for (int f = 0; f < fps * seconds; ++f) {
        const auto t = static_cast<int64_t>(f / fps * 1e9);
        s.step(1 / fps, b.at(b.here(t, kOrigin), 0));
        CHECK(s.finite());
        if (t < 10 * kSecond) continue;  // it has settled
        out.low = std::min(out.low, s.lean()), out.high = std::max(out.high, s.lean()), out.mean += s.lean(), ++n;
    }
    out.mean /= n;
    return out;
}

// The three ranges are what the guide says of a wind of 1 (docs/kiln/modding/models.md, "Wind on a chain"): another WIND_PER_SECOND in
// tools/modelcook/cook/chains.py needs others, and the lines printed here are the guide's new table.
void test_wind_1_moves_a_standing_line_a_little() {
    const Breeze b = breeze();
    for (const int joints : {2, 5, 8}) {
        Solver s;
        s.n = joints, s.wind = 1;
        const Swing at = swing(s, b, 60, 70);
        std::printf("  wind 1, %d joints: %.1f to %.1f degrees, %.1f in the middle\n", joints, at.low, at.high, at.mean);
        CHECK_IN(at.mean, 8, 16);
        CHECK_IN(at.low, -4, 10);
        CHECK_IN(at.high, 14, 32);
    }
    // more wind, more lean: the table in docs/kiln/modding/models.md, "Wind on a chain"
    double before = 0;
    for (const double wind : {0.3, 0.5, 1.0, 2.0, 3.0, 5.0, 10.0}) {
        Solver s;
        s.wind = wind;
        const Swing at = swing(s, b, 60, 70);
        std::printf("  wind %g, 5 joints: %.1f to %.1f degrees, %.1f in the middle\n", wind, at.low, at.high, at.mean);
        CHECK(at.mean > before && at.mean < 90);
        before = at.mean;
    }
    // a heavy line leans as far as a light one
    Solver light, heavy;
    light.wind = heavy.wind = 1, light.inverse_mass = 1000, heavy.inverse_mass = 0.01;
    CHECK(std::abs(swing(light, b, 60, 40).mean - swing(heavy, b, 60, 40).mean) < 0.01);
}

void test_the_frame_rate_does_not_matter() {
    const Breeze b = breeze();
    for (const double wind : {1.0, 3.0, 10.0}) {
        Solver slow, fast;
        slow.wind = fast.wind = wind;
        slow.hang(), fast.hang();
        double most = 0;
        // 30 and 150 pictures a second: every fifth of the one is a picture of the other
        for (int f = 0; f < 30 * 60; ++f) {
            for (int k = 0; k < 5; ++k) fast.step(1.0 / 150, b.at(b.here((f * int64_t{5} + k) * kSecond / 150, kOrigin), 0));
            slow.step(1.0 / 30, b.at(b.here(f * kSecond / 30, kOrigin), 0));
            if (f > 300) most = std::max(most, std::abs(slow.lean() - fast.lean()));
        }
        std::printf("  wind %g: at most %.1f degrees between 30 and 150 pictures a second\n", wind, most);
        CHECK(most < 6);
        const Swing a = swing(slow, b, 30, 70), c = swing(fast, b, 144, 70);
        CHECK(std::abs(a.mean - c.mean) < 1.5 && std::abs(a.high - c.high) < 4 && std::abs(a.low - c.low) < 4);
    }
}

void test_no_factor_throws_a_line() {
    const Breeze b = breeze();
    const double sizes[] = {0.001, 1, 10, 1000, 1e9, 3e38, std::numeric_limits<float>::max()};
    for (const int joints : {2, 8})
        for (const double wind : sizes)
            for (const double inverse_mass : {0.01, 1.0, 1000.0}) {
                Solver s;
                s.n = joints, s.wind = wind, s.inverse_mass = inverse_mass;
                CHECK(std::isfinite(static_cast<float>(s.drag())) && std::isfinite(static_cast<float>(s.drag() * s.inverse_mass)));
                s.hang();
                for (int f = 0; f < 1200; ++f) {
                    // a pause, a frame of no length, one of a second, a skip of an hour
                    const double dt = f % 200 == 100 ? 0 : f % 200 == 150 ? 1 : 1.0 / 60;
                    const int64_t t = f * kSecond / 60 + (f > 600 ? 3600 * kSecond : 0);
                    s.step(dt, b.at(b.here(t, kOrigin), 0));
                    CHECK(s.finite() && s.longest() < 1.05);
                }
                CHECK_IN(s.lean(), -5, 95);
            }
}

void test_the_limits_hold_in_any_wind() {
    const Breeze b = breeze();
    for (const double wind : {1.0, 10.0, 1e6}) {
        Solver angle;
        angle.wind = wind, angle.angle_limit = 5 / kDegree;
        Solver reach;
        reach.wind = wind, reach.reach = 0.03;
        Solver ball;  // right behind the line
        ball.wind = wind, ball.sphere[1] = -0.3, ball.sphere[2] = 0.11, ball.sphere[3] = 0.1;
        angle.hang(), reach.hang(), ball.hang();
        for (int f = 0; f < 1800; ++f) {
            const Air air = b.at(b.here(f * kSecond / 60, kOrigin), 0);
            for (Solver* s : {&angle, &reach, &ball}) s->step(1.0 / 60, air);
            CHECK(angle.lean() < 4 * 5 + 0.5);
            for (int i = 1; i < reach.n; ++i) {
                const double x = reach.p[i][0], y = reach.p[i][1] + reach.link * i, z = reach.p[i][2];
                CHECK(std::sqrt(x * x + y * y + z * z) < 0.03 + 1e-6);
            }
            for (int i = 1; i < ball.n; ++i) {
                const double x = ball.p[i][0], y = ball.p[i][1] + 0.3, z = ball.p[i][2] - 0.11;
                CHECK(std::sqrt(x * x + y * y + z * z) > 0.1 - 0.002);
            }
        }
    }
}

// ---- what it costs ----

// The setters' work: the same writes the game's do.
[[gnu::noinline]] void set_direct(void* pool, uint32_t index, const float* v) {
    uint8_t* b = static_cast<Pool*>(pool)->blocks + (index >> 5) * 0x5100 + (index & 31) * 4;
    std::memcpy(b + 0x4200, v, 4), std::memcpy(b + 0x4700, v + 1, 4), std::memcpy(b + 0x4780, v + 2, 4);
}
[[gnu::noinline]] void set_queued(void* queue, uint32_t id, const float* v) {
    const Queue& q = *static_cast<Queue*>(queue);
    if (id && q.slot[id & 0xffff] != 0xffff) set_direct(q.pool, q.slot[id & 0xffff], v);
}

void bench() {
    const Breeze b = breeze();
    struct Case { size_t players, lines, marked; };
    for (const auto [players, lines, marked] : {Case{1, 256, 0}, Case{1, 1, 1}, Case{1, 256, 256}, Case{1, 30, 30}, Case{16, 30, 30}}) {
        std::vector<uint8_t> blocks(16 * 0x5100);
        Pool pool{512, blocks.data()};
        Queue queue{&pool};
        std::vector<std::unique_ptr<Scene>> scenes;
        for (size_t p = 0; p < players; ++p) {
            std::vector<uint32_t> ids(lines);
            for (size_t i = 0; i < ids.size(); ++i) ids[i] = static_cast<uint32_t>(p * lines + i + 1), queue.slot[ids[i]] = static_cast<uint16_t>(ids[i] - 1);
            scenes.push_back(std::make_unique<Scene>(std::vector<bool>(lines, marked != 0), ids, true));
            put<void*>(scenes.back()->ctx, scenes.back()->at.ctx_queue, &queue);
        }
        std::vector<double> us;
        uint32_t set = 0;
        for (int64_t frame = 0; frame < 20000; ++frame) {
            const auto from = std::chrono::steady_clock::now();
            for (const auto& s : scenes) {
                std::memcpy(s->ctx.data() + s->at.ctx_time, &frame, sizeof frame);
                set += blow(s->at, b, s->ctx.data(), s->inst.data(), s->model.data(), &set_queued, &set_direct);
            }
            us.push_back(std::chrono::duration<double, std::micro>(std::chrono::steady_clock::now() - from).count());
        }
        std::sort(us.begin(), us.end());
        CHECK(set == 20000 * players * marked);
        std::printf("%zu player(s), %zu of %zu marked: %.2f us a frame in the middle, %.2f us at the 99th of 100 (%u lines set)\n", players, marked, lines, us[us.size() / 2],
                    us[us.size() * 99 / 100], set);
    }
}

}  // namespace

int main(int argc, char** argv) {
    if (argc > 1 && std::string(argv[1]) == "bench") return bench(), failures ? 1 : 0;
    test_the_mark_is_found_and_broken_models_have_none();
    test_a_direction_that_is_none_gives_no_wind();
    test_the_breeze_is_the_cloths();
    test_it_depends_on_the_time_alone();
    test_neighbours_are_not_in_step();
    test_only_marked_lines_get_the_wind();
    test_what_is_not_there_is_left_alone();
    test_only_slots_in_the_current_scene_are_written();
    test_a_line_without_wind_moves_as_before();
    test_wind_1_moves_a_standing_line_a_little();
    test_the_frame_rate_does_not_matter();
    test_no_factor_throws_a_line();
    test_the_limits_hold_in_any_wind();
    if (failures) return std::printf("%d failures\n", failures), 1;
    std::puts("line-wind-tests: PASS (13 tests: mark, breeze, setters, a line in the game's step)");
}
