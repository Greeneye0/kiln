// SPDX-License-Identifier: MIT
// A rider who goes with a slot of the mount (rider_seat.h): where the slot is, what that does to the rider, and how a seat
// changes, is told again and is forgotten.
#include <cstdio>
#include <thread>
#include <vector>

#include "../rider_seat.h"

namespace {

using namespace kw::rider_view;
using kw::client_attachment_slots::SlotComponentLayout;
using kw::client_attachment_slots::WorldTransformData;

int checks = 0, failures = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (ok) return;
    ++failures;
    std::fprintf(stderr, "FAIL: %s\n", what);
}

constexpr uint32_t kRider = 7, kHorse = 4096, kSaddle = 16;
constexpr double kDegree = 3.14159265358979323846 / 180;

Pose pose(double x, double y, double z, double ax = 0, double ay = 0, double az = 1, double degrees = 0) {
    const double s = std::sin(degrees * kDegree / 2), n = std::sqrt(ax * ax + ay * ay + az * az);
    return {{float(x), float(y), float(z)},
            {float(ax / n * s), float(ay / n * s), float(az / n * s), float(std::cos(degrees * kDegree / 2))}};
}
bool close(const Pose& a, const Pose& b, double metres = 1e-4, double degrees = 0.05) {
    return apart(a, b) <= metres && turned(a, b) <= degrees;
}

SlotComponentLayout game_layout() {
    SlotComponentLayout l{};
    l.render_transform_size = 176, l.rt_copy_size = 52, l.rt_quat_offset = 24, l.rt_scale_offset = 40;
    l.anim_slot_size = 1760, l.local_slots_offset = 32, l.slot_stride = 48, l.slot_count = 36;
    for (uint32_t i = 0; i < 3; ++i) l.rt_pos_offset[i] = i * 8, l.origin_offset[i] = 8 + i * 8;
    l.valid = true;
    return l;
}

// The component as update_animation_graph_slots_2 writes it: every column of a slot is R(body) * scale(body) * the joint's.
struct Body {
    SlotComponentLayout layout = game_layout();
    WorldTransformData at{};
    std::vector<uint8_t> slots = std::vector<uint8_t>(1760, 0xA5);

    explicit Body(const Pose& turn, float scale) {
        at.position[0] = int64_t{4000} << 32, at.position[1] = int64_t{200} << 32, at.position[2] = -(int64_t{1234} << 32) + 77;
        for (int i = 0; i < 4; ++i) at.orientation[i] = turn.turn[i];
        for (float& s : at.scale) s = scale;
        const uint64_t none = 0;
        std::memcpy(slots.data(), &none, sizeof none);
        std::memcpy(slots.data() + 8, at.position, sizeof at.position);
    }
    void joint(uint32_t slot, const Pose& on_body, float joint_scale = 1) {
        uint64_t mask = 0;
        std::memcpy(&mask, slots.data(), sizeof mask);
        mask |= uint64_t{1} << slot;
        std::memcpy(slots.data(), &mask, sizeof mask);
        for (int col = 0; col < 4; ++col) {
            double v[3] = {on_body.at[0], on_body.at[1], on_body.at[2]}, world[3];
            if (col < 3) {
                const double axis[3] = {col == 0 ? joint_scale : 0.0, col == 1 ? joint_scale : 0.0, col == 2 ? joint_scale : 0.0};
                rotate(on_body.turn, axis, v);
            }
            for (double& x : v) x *= at.scale[0];
            rotate(at.orientation, v, world);
            const float out[3] = {float(world[0]), float(world[1]), float(world[2])};
            std::memcpy(slots.data() + 32 + slot * 48 + static_cast<size_t>(col) * 12, out, sizeof out);
        }
    }
    bool place(uint32_t slot, Pose* out) const { return slot_place(slots.data(), 1760, layout, at, slot, out); }
};

void sums() {
    const Pose a = pose(1, 2, 3, 0, 1, 0, 90), b = pose(0.5, -1, 0.25, 1, 0.2, -0.3, 40), c = pose(-2, 0, 1, 0, 0, 1, 170);
    check(close(compose(a, pose(0, 0, 1)), pose(2, 2, 3, 0, 1, 0, 90)), "a quarter turn about y takes z to x, as the game turns");
    check(close(compose(compose(a, b), c), compose(a, compose(b, c))), "the sums can be grouped as one likes");
    check(close(compose(a, inverse(a)), kRoot) && close(compose(inverse(b), b), kRoot), "there and back is nowhere");
}

void where_a_slot_is() {
    const Pose joint = pose(0.1, 1.6, -0.2, 0.4, 1, -0.7, 130);
    for (const Pose& turn : {kRoot, pose(0, 0, 0, 0, 1, 0, 200), pose(0, 0, 0, 1, 1, 0.3, 65), pose(0, 0, 0, 0, 0, 1, 180)}) {
        Body body(turn, 1);
        body.joint(kSaddle, joint);
        Pose got{};
        check(body.place(kSaddle, &got) && close(got, joint), "a slot's place doesn't depend on how the body stands");
        check(!body.place(17, &got) && !body.place(36, &got) && !body.place(64, &got), "a slot the body hasn't is none");
        body.at.position[2] += 1;
        check(!body.place(kSaddle, &got), "slots of another moment than the transform are none");
    }
    Body big(pose(0, 0, 0, 0, 1, 0, 33), 1.5f);
    big.joint(kSaddle, joint, 1.2f);
    Pose far = joint, got{};
    for (float& v : far.at) v *= 1.5f;
    check(big.place(kSaddle, &got) && close(got, far), "on a scaled body the slot is further out, and its turn is a turn");
    for (int turn = 0; turn < 360; turn += 15)  // every branch of matrix to quaternion
        for (int axis = 0; axis < 3; ++axis) {
            const Pose any = pose(0, 1, 0, axis == 0, axis == 1, axis == 2, turn);
            Body body(pose(0, 0, 0, 0.2, 1, 0, 77), 1);
            body.joint(3, any);
            check(body.place(3, &got) && close(got, any), "every turn comes back");
        }
    Body odd(kRoot, 1);
    odd.joint(kSaddle, joint);
    float axis[3];
    std::memcpy(axis, odd.slots.data() + 32 + kSaddle * 48, sizeof axis);
    for (float& v : axis) v = -v;
    std::memcpy(odd.slots.data() + 32 + kSaddle * 48, axis, sizeof axis);
    check(!odd.place(kSaddle, &got), "a mirrored joint has no turn");
    std::memset(odd.slots.data() + 32 + kSaddle * 48, 0, 48);
    check(!odd.place(kSaddle, &got), "nor has a flat one");
    const float nan = std::nanf("");
    std::memcpy(odd.slots.data() + 32 + kSaddle * 48, &nan, sizeof nan);
    check(!odd.place(kSaddle, &got), "nor one that is no number");
}

// The horse of the request: its back is 1.6 m up and leans 18 degrees about the root.
const Pose kRest = pose(0, 1.6, 0, 1, 0, 0, -90);  // a joint's axes point anywhere
const Pose kSeat = pose(0, 1.9, 0.1);
Pose leaning(double degrees) { return compose(pose(0, 0, 0, 0, 0, 1, degrees), kRest); }

struct Screen {
    Seats seats;
    double now = 100;
    Pose shown{};
    bool drawn = false;
    // The rider at `at` with the mount at rest, the slot where `place` says (null: not readable), the server's offset `sent`.
    Pose frame(const Pose* place, const Pose& sent, double seconds = 1.0 / 60, const Pose* at = nullptr, uint32_t parent = kHorse) {
        now += seconds;
        uint32_t slot = 0;
        Pose base{};
        shown = sent;
        drawn = seats.asks(kRider, parent, sent, now, &slot, &base) && seats.draw(kRider, slot, at ? *at : base, sent, place, now, &shown);
        return shown;
    }
};

void a_rider_goes_with_the_back() {
    Screen s;
    check(s.seats.count() == 0 && close(s.frame(nullptr, kSeat), kSeat) && !s.drawn, "nobody told: as the server sends");
    check(s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now) && s.seats.count() == 1, "a seat on a slot");
    check(close(s.frame(&kRest, kSeat), kSeat) && s.drawn, "a mount at rest: the rider is where the mod put them");
    const Pose lean = leaning(18);
    const Pose with = compose(pose(0, 0, 0, 0, 0, 1, 18), kSeat);
    check(close(s.frame(&lean, kSeat), with), "the back leans: the rider leans with it about the same point");
    check(apart(with, kSeat) > 0.55, "that are the 60 cm of the request");
    check(close(s.frame(&lean, kSeat, 0.01, nullptr, kHorse + 1), kSeat) && !s.drawn, "on another body: not this seat");

    // Without a place at rest the offset is one in the slot's own axes.
    Screen own;
    own.seats.set(kRider, kHorse, kSaddle, kRoot, pose(0, 0, 0.3), 0, own.now);
    check(close(own.frame(&kRest, kSeat), compose(kRest, pose(0, 0, 0.3))), "no rest: in the slot's own frame");
}

void a_seat_begins_and_ends_softly() {
    Screen s;
    const Pose lean = leaning(18), with = compose(pose(0, 0, 0, 0, 0, 1, 18), kSeat);
    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0.3, s.now);
    double longest = 0;
    Pose last = kSeat;
    const auto run = [&](int frames, const Pose& sent) {
        for (int i = 0; i < frames; ++i) {
            const Pose p = s.frame(&lean, sent);
            longest = std::max(longest, apart(last, p));
            last = p;
        }
    };
    run(9, kSeat);
    check(apart(last, kSeat) > 0.2 && apart(last, with) > 0.2, "half the time, about half the way");
    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now);  // told again in the middle
    run(10, with);
    check(close(last, with) && longest < 0.05, "in even steps, and told again nothing begins anew");

    s.seats.set(kRider, kHorse, Seats::kNone, kRoot, kSeat, 0.3, s.now);
    run(19, with);
    check(close(last, kSeat) && s.drawn, "off the slot: back to the root's place in the same way");
    run(1, kSeat);
    check(!s.drawn && s.seats.count() == 0 && longest < 0.05, "and once the server has them there nothing is drawn any more");

    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now);
    run(1, with);
    s.seats.set(kRider, kHorse, Seats::kNone, kRoot, kSeat, 0, s.now);
    s.frame(&lean, with, 0.4);
    check(s.drawn && close(s.shown, kSeat), "the rider waits for the server");
    s.frame(&lean, with, 0.2);
    check(!s.drawn, "but not for ever");

    // Turned round in the middle of a change: on from where the rider is.
    Screen t;
    t.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 1, t.now);
    for (int i = 0; i < 30; ++i) t.frame(&lean, kSeat);
    const Pose half = t.shown;
    t.seats.set(kRider, kHorse, Seats::kNone, kRoot, kSeat, 1, t.now);
    check(apart(half, kSeat) > 0.2 && apart(t.frame(&lean, kSeat), half) < 0.02, "a change in the middle of a change has no jump");
}

void a_slot_that_is_gone_for_a_moment() {
    Screen s;
    const Pose lean = leaning(18);
    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now);
    s.frame(nullptr, kSeat);
    check(!s.drawn, "never read: as the server sends");
    const Pose with = s.frame(&lean, kSeat);
    s.frame(nullptr, kSeat, 0.1);
    check(s.drawn && close(s.shown, with), "for a moment the rider stays as they were");
    s.frame(nullptr, kSeat, 0.2);
    check(!s.drawn, "then as the server sends");
    s.frame(&lean, kSeat);
    check(s.drawn && close(s.shown, with), "and with the slot again");
    s.seats.set(kRider, kHorse, Seats::kOver, kRoot, kSeat, 0, s.now);
    const auto sat = [&] { s.now += 1; return s.seats.take(s.now); }();
    check(sat.size() == 1 && sat[0].frames == 3 && sat[0].blind == 3 && sat[0].slot == kSaddle && sat[0].beside > 0.55,
          "the log hears of it");
}

void a_seat_is_told_again_or_forgotten() {
    Screen s;
    const Pose lean = leaning(18);
    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now);
    for (int i = 0; i < 100; ++i) {
        if (i % 20 == 0) s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now);
        s.frame(&lean, kSeat, 0.1);
        if (!s.drawn) break;
    }
    check(s.drawn, "told every two seconds it stays");
    for (int i = 0; i < 51 && s.drawn; ++i) s.frame(&lean, kSeat, 0.1);
    check(!s.drawn && s.seats.count() == 0, "never again: forgotten after five");

    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now);
    s.frame(&lean, kSeat);
    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now + 1);
    s.frame(&lean, kSeat, 1.5);
    check(!s.drawn, "who wasn't drawn for a second has another ride");

    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now);
    s.frame(&lean, kSeat);
    s.seats.set(kRider, kHorse, Seats::kOver, kRoot, kSeat, 0, s.now);
    s.frame(&lean, kSeat, 0.3);
    check(s.drawn, "a ride that is over is drawn until the game lets go");
    s.frame(&lean, kSeat, 0.3);
    check(!s.drawn && s.seats.count() == 0, "but the next one on this mount starts without it");

    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now);
    s.seats.set(kRider, kHorse + 1, kSaddle, kRest, kSeat, 0, s.now);
    check(s.seats.count() == 1, "one seat for a rider");
    s.seats.set(kRider, kHorse + 2, Seats::kNone, kRest, kSeat, 0, s.now);
    check(s.seats.count() == 0, "a seat on the root of another mount ends it");
    const Pose nan = {{std::nanf(""), 0, 0}, {0, 0, 0, 1}}, flat = {{0, 0, 0}, {0, 0, 0, 0}};
    check(!s.seats.set(0, kHorse, kSaddle, kRest, kSeat, 0, s.now) && !s.seats.set(kRider, 0, kSaddle, kRest, kSeat, 0, s.now) &&
          !s.seats.set(kRider, kHorse, 64, kRest, kSeat, 0, s.now) && !s.seats.set(kRider, kHorse, kSaddle, nan, kSeat, 0, s.now) &&
          !s.seats.set(kRider, kHorse, kSaddle, kRest, flat, 0, s.now) && !s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, -1, s.now) &&
          s.seats.count() == 0, "nonsense is no seat");
    for (uint32_t i = 1; i <= Seats::kRows; ++i) s.seats.set(i, kHorse + i, kSaddle, kRest, kSeat, 0, s.now);
    check(s.seats.count() == Seats::kRows && !s.seats.set(999, kHorse, kSaddle, kRest, kSeat, 0, s.now), "a full book takes no more");
    s.seats.take(s.now + 6);
    check(s.seats.count() == 0, "and is empty once nobody tells of them");
}

// A way while on the slot (rider_view.cpp glide): the line is one with the mount at rest, and the lean comes on top.
void a_way_on_a_slot() {
    Screen s;
    Book book;
    const Pose lean = leaning(18), front = pose(0, 1.9, 1.1);
    s.seats.set(kRider, kHorse, kSaddle, kRest, kSeat, 0, s.now);
    Pose from{};
    check(s.seats.base(kRider, kHorse, &from) && close(from, kSeat) && !s.seats.base(kRider, kHorse + 1, &from), "where they sit");
    book.glide(kRider, kHorse, front, 0.5, s.now, &from);
    s.seats.rebase(kRider, kHorse, front);
    double longest = 0;
    Pose last = compose(pose(0, 0, 0, 0, 0, 1, 18), kSeat);
    for (int i = 0; i < 40; ++i) {
        Pose at{};
        const double next = s.now + 1.0 / 60;
        s.seats.base(kRider, kHorse, &at);
        const Pose base = at;
        book.draw(kRider, kHorse, base, next, &at);
        const Pose p = s.frame(&lean, kSeat, 1.0 / 60, &at);
        longest = std::max(longest, apart(last, p));
        last = p;
    }
    check(close(last, compose(pose(0, 0, 0, 0, 0, 1, 18), front)) && book.count() == 0, "there, and still leaning");
    check(longest > 0.03 && longest < 0.037, "in even steps from the first frame on");
}

void from_two_threads() {
    Seats seats;
    std::atomic<bool> stop{false};
    std::thread game([&] {
        double now = 0;
        while (!stop.load()) {
            uint32_t slot = 0;
            Pose at{}, out{};
            now += 0.001;
            if (seats.asks(kRider, kHorse, kSeat, now, &slot, &at)) seats.draw(kRider, slot, at, kSeat, &kRest, now, &out);
        }
    });
    for (int i = 0; i < 20000; ++i) {
        seats.set(kRider, kHorse, i % 3 ? kSaddle : Seats::kNone, kRest, kSeat, 0.01, i * 0.0001);
        if (i % 100 == 0) seats.take(i * 0.0001);
    }
    stop = true;
    game.join();
    seats.clear();
    check(seats.count() == 0, "two threads");
}

}  // namespace

int main() {
    sums();
    where_a_slot_is();
    a_rider_goes_with_the_back();
    a_seat_begins_and_ends_softly();
    a_slot_that_is_gone_for_a_moment();
    a_seat_is_told_again_or_forgotten();
    a_way_on_a_slot();
    from_two_threads();
    std::printf("rider_seat: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
