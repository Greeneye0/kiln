// SPDX-License-Identifier: MIT
// KilnCameraMotion's and KilnCameraTilt's maths without a game or a renderer (motion.h): the speed and the turn out of the
// places a target is drawn at, the rows, the lead, the lean, the tremble, and the soft ways; and the kicks (kick.h). render_test.cpp has them inside the render transaction.
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>

#include "../kick.h"
#include "../motion.h"

static int checks;
#define CHECK(x)                                                         \
    do {                                                                 \
        ++checks;                                                        \
        if (!(x)) {                                                      \
            std::fprintf(stderr, "FAIL motion:%d: %s\n", __LINE__, #x);  \
            std::exit(1);                                                \
        }                                                                \
    } while (0)

using namespace kcam;

namespace {

constexpr int64_t kMs = 1'000'000;
bool near(double a, double b, double eps = 1e-9) { return std::fabs(a - b) <= eps; }
bool near(const Vec3& a, const Vec3& b, double eps = 1e-9) { return length(a - b) <= eps; }

KilnCameraMotion air() {
    KilnCameraMotion m{};
    m.speed_row_count = 3, m.speed_ease_ms = 600;
    m.speed_rows[0] = {0, -1, 0, 0}, m.speed_rows[1] = {20, 0, 0, 0}, m.speed_rows[2] = {45, 2.5f, 14, 0};
    m.lead_seconds = 0.12f, m.lead_most_metres = 4, m.lead_ease_ms = 800;
    return m;
}

void test_rows() {
    KilnCameraMotion m = air();
    CHECK(near(row_at(m, 0).metres, -1) && near(row_at(m, 10).metres, -0.5) && near(row_at(m, 20).metres, 0) && near(row_at(m, 20).degrees, 0));
    CHECK(near(row_at(m, 32.5).metres, 1.25, 1e-6) && near(row_at(m, 32.5).degrees, 7, 1e-6));
    CHECK(near(row_at(m, 45).metres, 2.5) && near(row_at(m, 400).degrees, 14));
    m.speed_rows[0].speed = 5;  // below the first row: its values
    CHECK(near(row_at(m, 0).metres, -1));
    m.speed_row_count = 1;
    CHECK(near(row_at(m, 0).metres, -1) && near(row_at(m, 90).metres, -1));
    m.speed_row_count = 0;
    CHECK(row_at(m, 30).metres == 0 && row_at(m, 30).degrees == 0);
    m = air(), m.speed_row_count = KILN_CAMERA_MAX_SPEED_ROWS;
    for (uint32_t i = 0; i < KILN_CAMERA_MAX_SPEED_ROWS; ++i) m.speed_rows[i] = {static_cast<float>(i), static_cast<float>(i * i), 0, 0};
    CHECK(near(row_at(m, 13.5).metres, 182.5, 1e-4) && near(row_at(m, 15).metres, 225) && near(row_at(m, 99).metres, 225));
}

// The velocity after `seconds` of steady flight whose place is new every `step_ms`, seen in frames of `frame_ms`.
Vec3 flown(const Vec3& velocity, double seconds, int frame_ms, int step_ms, MotionState* s, double* least = nullptr) {
    const int64_t begin = s->at_ns;
    const Vec3 from = s->at;
    for (int64_t t = frame_ms; t <= seconds * 1000; t += frame_ms) {
        const int64_t drawn = t / step_ms * step_ms;
        watch(s, from + velocity * (static_cast<double>(drawn) / 1000), {}, begin + t * kMs);
        if (least && t > seconds * 500) *least = std::fmin(*least, length(s->velocity));
    }
    return s->velocity;
}

void test_velocity() {
    const Vec3 dive{12, -36, 24};  // 44.9 m/s, all three directions
    for (int frame : {4, 7, 16, 33}) {
        MotionState s;
        s.at = {5000, 900, 5000}, s.at_ns = 77 * kMs;
        CHECK(near(flown(dive, 1.5, frame, frame, &s), dive, 1e-3) && !s.leapt);
        // 63 % of a change after 0.1 s
        MotionState q;
        q.at_ns = 1;
        flown({0, 0, 20}, 0.1, 4, 4, &q);
        CHECK(near(q.velocity.z, 20 * (1 - std::exp(-1.0)), 0.5));
    }
    // a place that is new in every third frame only (a client that steps more slowly than it draws): little is left of it
    MotionState s;
    s.at_ns = 1;
    double least = 1e9;
    const Vec3 v = flown({0, 0, 45}, 2, 11, 33, &s, &least);
    CHECK(near(v.z, 45, 8) && least > 37);
    // the same copy again (a frame without a new one): nothing changes
    const MotionState before = s;
    watch(&s, {1e6, 0, 0}, {}, s.at_ns);
    CHECK(near(s.velocity, before.velocity, 0) && near(s.at, before.at, 0));
    // a clock that stands or goes back is no speed
    watch(&s, before.at + Vec3{0, 0, 1}, {}, before.at_ns - 5);
    CHECK(near(s.velocity, before.velocity, 0) && std::isfinite(s.velocity.z));
}

void test_leaps() {
    // set down somewhere else while it flies: the speed is still the flight's, and it is right again at once
    for (const Vec3& leap : {Vec3{0, 0, 500}, Vec3{0, 300, 0}, Vec3{-2.5, 0, 0}, Vec3{0, 0, 4}}) {
        MotionState s;
        s.at_ns = 1;
        flown({0, 0, 40}, 1, 16, 16, &s);
        const Vec3 before = s.velocity;
        watch(&s, s.at + Vec3{0, 0, 0.64} + leap, {}, s.at_ns + 16 * kMs);
        CHECK(near(s.velocity, before, 1e-9) && s.leapt);
        for (int i = 0; i < 4; ++i) {
            watch(&s, s.at + Vec3{0, 0, 0.64}, {}, s.at_ns + 16 * kMs);
            CHECK(near(s.velocity, {0, 0, 40}, 0.05) && !s.leapt);
        }
    }
    // many in a row (it is dragged about faster than anything flies): none counts
    MotionState s;
    s.at_ns = 1;
    for (int i = 0; i < 20; ++i) watch(&s, s.at + Vec3{0, 0, 40}, {}, s.at_ns + 16 * kMs);
    CHECK(length(s.velocity) == 0);
    // from a standstill to 160 m/s at once: a frame later than others, but it counts
    for (int i = 0; i < 40; ++i) watch(&s, s.at + Vec3{0, 2.56, 0}, {}, s.at_ns + 16 * kMs);
    CHECK(near(s.velocity, {0, 160, 0}, 1));
    // a long frame (0.2 s) at full speed is no leap
    flown({45, 0, 0}, 1, 16, 16, &(s = MotionState{}));
    watch(&s, s.at + Vec3{9, 0, 0}, {}, s.at_ns + 200 * kMs);
    CHECK(near(s.velocity, {45, 0, 0}, 0.1) && !s.leapt);
}

void test_soft() {
    // A change has arrived after the time that was asked (95 %), starts and ends softly, and is the same at any frame rate.
    const KilnCameraMotion m = air();
    double at_600[3], ahead_800[3];
    int n = 0;
    for (int frame : {2, 10, 50}) {
        MotionState s;
        follow_motion(&s, m, {}, 0, true);
        CHECK(near(s.metres, -1) && s.degrees == 0 && length(s.lead) == 0);
        s.velocity = {0, 0, 45};  // from a hover to full speed at once
        double before = s.metres, first = 0, fastest = 0;
        for (int t = frame; t <= 3000; t += frame) {
            follow_motion(&s, m, {}, frame / 1000.0, false);
            const double d = s.metres - before;
            if (t == frame) first = d;
            fastest = std::fmax(fastest, d);
            CHECK(d > -1e-12 && s.metres <= 2.5 && s.lead.z <= 4 && s.lead.x == 0);
            before = s.metres;
            if (t == 600) at_600[n] = s.metres;
            if (t == 800) ahead_800[n] = s.lead.z;
        }
        if (frame == 2) CHECK(first < fastest / 20);
        CHECK(near(s.metres, 2.5, 1e-5) && near(s.degrees, 14, 1e-4) && near(s.lead, {0, 0, 4}, 1e-4));  // 45 * 0.12 is more than 4
        ++n;
    }
    for (int i = 0; i < 3; ++i) CHECK(near(at_600[i], at_600[0], 1e-9) && near(ahead_800[i], ahead_800[0], 1e-9));
    CHECK(near(at_600[0], 2.5 - 3.5 * 0.05, 0.01) && near(ahead_800[0], 4 * 0.95, 0.01));
    // no time asked: at once. Less than the most: velocity times the seconds. Behind the target with less than nothing.
    KilnCameraMotion now = m;
    now.speed_ease_ms = now.lead_ease_ms = 0;
    MotionState s;
    s.velocity = {0, -20, 0};
    follow_motion(&s, now, {}, 0.016, false);
    CHECK(near(s.metres, 0) && near(s.lead, {0, -2.4, 0}, 1e-6));
    now.lead_seconds = -0.1f;
    follow_motion(&s, now, {}, 0.016, false);
    CHECK(near(s.lead, {0, 2, 0}, 1e-6));
    // nothing asked: nothing, whatever was there before
    follow_motion(&s, KilnCameraMotion{}, {}, 0.016, false);
    CHECK(s.metres == 0 && s.degrees == 0 && length(s.lead) == 0);
}

void test_kept() {
    KilnCameraRequest q{};
    q.motion = air();
    MotionCamera camera;
    int64_t now = 10 * kMs;
    Sample t{};
    t.entity = 5;
    const auto fly = [&](int frames, int frame_ms = 16) {
        MotionState s;
        for (int i = 0; i < frames; ++i) {
            now += frame_ms * kMs;
            t.position[2] += 45 * frame_ms / 1000.0, t.ns = now;
            s = camera.follow(q, t, true, now);
            camera.shown(s);
        }
        return s;
    };
    CHECK(near(fly(200).metres, 2.5, 1e-3));
    // two requests in one frame ask the same and get the same: nothing is kept that was not drawn
    CHECK(near(camera.follow(q, t, true, now).metres, camera.follow(q, t, true, now).metres, 0));
    // a frame that comes late goes on from the last one, however late
    CHECK(near(camera.follow(q, t, true, now + 250 * kMs).metres, 2.5, 1e-2) && near(camera.follow(q, t, true, now + 5000 * kMs).metres, 2.5, 1e-2));
    // the last frame was the game's own view, another target, or one of a later clock: from the beginning
    CHECK(near(camera.follow(q, t, false, now + kMs).metres, -1));
    CHECK(near(camera.follow(q, t, true, now - kMs).metres, -1));
    t.entity = 6;
    CHECK(near(camera.follow(q, t, true, now + kMs).metres, -1));
}

Quat turned(double yaw, double pitch = 0, double roll = 0) {
    const auto about = [](double degrees, int axis) {
        Quat q{0, 0, 0, std::cos(radians(degrees) / 2)};
        (axis == 0 ? q.x : axis == 1 ? q.y : q.z) = std::sin(radians(degrees) / 2);
        return q;
    };
    return mul(about(yaw, 1), mul(about(-pitch, 0), about(roll, 2)));
}

void test_turn() {
    // The heading's turn, degrees a second, positive to the target's own right; whatever it does besides
    const KilnCameraTilt lean{4.0f / 90, 5, 350, 0};
    for (int frame : {5, 16, 40}) {
        MotionState s;
        s.at_ns = 1, look({}, &s.yaw, &s.level);
        double yaw = 0;
        const auto turn = [&](double rate, double seconds, double pitch, double roll) {
            for (double t = 0; t < seconds; t += frame / 1000.0) {
                yaw += rate * frame / 1000;
                watch(&s, {}, turned(yaw, pitch, roll * t), s.at_ns + frame * kMs);
            }
        };
        turn(90, 1, 0, 0);
        CHECK(near(s.turn, 90, 0.1));
        turn(-200, 1.7, 30, 400);  // round and round, through the back, nose up, rolling
        CHECK(near(s.turn, -200, 0.1));
        turn(0, 1, 60, 720);
        CHECK(near(s.turn, 0, 0.1));
        turn(90, 1, 80, 0);  // steep: it counts less
        CHECK(s.turn > 10 && s.turn < 40);
        turn(90, 1, 88, 0);  // all but straight up: not at all
        CHECK(near(s.turn, 0, 0.1));
    }
    // not a turn: round in one step, or faster than anything turns
    MotionState s;
    s.at_ns = 1, look({}, &s.yaw, &s.level);
    watch(&s, {}, turned(100), s.at_ns + 200 * kMs);
    CHECK(s.turn == 0);
    watch(&s, {}, turned(120), s.at_ns + 16 * kMs);
    CHECK(s.turn == 0);
    // and a picture that leans then stays as it is, whether the view goes along with the heading or not
    for (double by : {30.0, 90.0, 120.0, 180.0})
        for (double view : {0.0, by}) {
            MotionState l;
            l.tilt = 4;
            leaned({}, &l);
            CHECK(near(l.lean, 4, 1e-12));
            watch(&l, {}, turned(by), 16 * kMs);
            leaned(turned(view), &l);
            CHECK(near(l.lean, 4, 1e-9) && l.turn == 0);
        }
    // the lean: to the inside, at most the most, arrived (95 %) after the time that was asked, softly
    s.turn = 90;
    double before = 0, first = 0, fastest = 0;
    for (int t = 2; t <= 350; t += 2) {
        follow_motion(&s, {}, lean, 0.002, false);
        const double d = s.tilt - before;
        if (t == 2) first = d;
        fastest = std::fmax(fastest, d), before = s.tilt;
        CHECK(d > 0 && s.tilt < 4);
    }
    CHECK(near(s.tilt, 3.8, 0.02) && first < fastest / 10);
    s.turn = -500;
    for (int i = 0; i < 1000; ++i) follow_motion(&s, {}, lean, 0.002, false);
    CHECK(near(s.tilt, -5, 1e-3));
    // what it does to a picture that looks along the heading, from the side, from the front
    s.tilt = 5, s.yaw = radians(30), s.swung = false;
    const auto edge = [&](double view) { return rotate(leaned(turned(view), &s), {0, 1, 0}); };
    const Vec3 inside = rotate(turned(30), {1, 0, 0});  // the target's right: where it turns to
    for (double view : {30.0, 210.0}) CHECK(near(edge(view), Vec3{0, std::cos(radians(5)), 0} + inside * std::sin(radians(5)), 1e-9));
    CHECK(near(edge(120), {0, 1, 0}, 1e-9));
    CHECK(near(rotate(leaned(turned(77, 33), &s), {0, 0, 1}), rotate(turned(77, 33), {0, 0, 1}), 1e-12));  // the direction stays
    s.tilt = 0;
    const Quat q = turned(77, 33);
    CHECK(leaned(q, &s).x == q.x && leaned(q, &s).w == q.w);
}

void test_tremble() {
    KilnCameraMotion m = air();
    m.speed_rows[2].tremble_metres = 0.1f, m.tremble_hz = 9;
    CHECK(near(row_at(m, 32.5).tremble_metres, 0.05, 1e-6) && row_at(m, 20).tremble_metres == 0 && near(row_at(m, 90).tremble_metres, 0.1, 1e-6));
    MotionState s;
    s.velocity = {0, 0, 45};
    double most = 0;
    for (int i = 0; i < 20000; ++i) {
        follow_motion(&s, m, {}, 0.001, false);
        most = std::fmax(most, length(tremble_offset(s)));
        CHECK(length(tremble_offset(s)) <= s.tremble + 1e-12);
    }
    CHECK(near(s.tremble, 0.1, 1e-6) && most > 0.06);
    s.tremble = 0;
    CHECK(length(tremble_offset(s)) == 0);
}

void test_kicks() {
    KilnCameraKick k{sizeof(KilnCameraKick), {0, -0.3f, 0}, 100, 400};
    CHECK(valid_kick(&k) && !valid_kick(nullptr));
    const auto bad = [&](void (*change)(KilnCameraKick&)) {
        KilnCameraKick b = k;
        change(b);
        return !valid_kick(&b);
    };
    CHECK(bad([](KilnCameraKick& b) { b.size = 0; }) && bad([](KilnCameraKick& b) { b.metres[2] = NAN; }) && bad([](KilnCameraKick& b) { b.metres[0] = INFINITY; }));
    CHECK(bad([](KilnCameraKick& b) { b.metres[0] = 2e6f; }) && bad([](KilnCameraKick& b) { b.rise_ms = b.fall_ms = 0; }));
    CHECK(bad([](KilnCameraKick& b) { b.rise_ms = 0xffffffffu, b.fall_ms = 2; }) && bad([](KilnCameraKick& b) { b.fall_ms = KILN_CAMERA_MAX_DURATION_MS; }));
    Kicks all;
    bool running = false;
    const int64_t t0 = 1000 * kMs;
    CHECK(all.add(7, k, t0));
    CHECK(near(all.offset(7, t0, &running), {}) && running);
    CHECK(near(all.offset(7, t0 + 50 * kMs, &running), {0, -0.15, 0}, 1e-6) && near(all.offset(7, t0 + 100 * kMs, &running), {0, -0.3, 0}, 1e-6));
    CHECK(near(all.offset(7, t0 + 300 * kMs, &running), {0, -0.15, 0}, 1e-6) && running);
    CHECK(near(all.offset(7, t0 + 500 * kMs, &running), {}) && !running);
    CHECK(near(all.offset(8, t0 + 50 * kMs, &running), {}) && !running);  // another lease's
    CHECK(near(all.offset(7, t0 - 1, &running), {}));                     // a clock that went back
    k.rise_ms = 0;
    CHECK(all.add(7, k, t0 + 100 * kMs) && near(all.offset(7, t0 + 100 * kMs, &running), {0, -0.6, 0}, 1e-6));
    k.rise_ms = 100, k.fall_ms = 0;
    CHECK(all.add(8, k, t0) && near(all.offset(8, t0 + 99 * kMs, &running), {0, -0.3, 0}, 1e-3) && near(all.offset(8, t0 + 100 * kMs, &running), {}));
    // full, and room again when they are over
    while (all.n < KILN_CAMERA_MAX_KICKS) CHECK(all.add(9, k, t0));
    CHECK(!all.add(9, k, t0 + 50 * kMs) && all.n == KILN_CAMERA_MAX_KICKS);
    CHECK(all.add(9, k, t0 + 200 * kMs) && all.n == 3);
}

}  // namespace

int main() {
    test_turn();
    test_tremble();
    test_kicks();
    test_rows();
    test_velocity();
    test_leaps();
    test_soft();
    test_kept();
    std::printf("camera motion: PASS (%d checks)\n", checks);
    return 0;
}
