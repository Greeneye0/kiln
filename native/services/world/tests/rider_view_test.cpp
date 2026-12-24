// SPDX-License-Identifier: MIT
// How a rider's way is drawn (rider_view.h): frames at 120 a second against a server that sends 30 places a second and is late.
#include <cstdio>
#include <functional>
#include <thread>
#include <vector>

#include "../rider_view.h"

namespace {

using namespace kw::rider_view;

int checks = 0, failures = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (ok) return;
    ++failures;
    std::fprintf(stderr, "FAIL: %s\n", what);
}

constexpr uint32_t kRider = 7, kHorse = 4096;
constexpr double kFrame = 1.0 / 120;

Pose at(double x, double y = 0, double z = 0) { return {{float(x), float(y), float(z)}, {0, 0, 0, 1}}; }
Pose turned_by(Pose p, double degrees) {
    const double half = degrees * 3.14159265358979323846 / 360;
    p.turn[1] = float(std::sin(half));
    p.turn[3] = float(std::cos(half));
    return p;
}

// What a screen shows: the drawn place, or the sent one when nothing is drawn.
struct Screen {
    Book book;
    double now = 100;
    Pose shown{};
    double longest = 0, shortest = 1e9;
    bool any = false;

    Pose frame(const Pose& sent, uint32_t parent = kHorse) {
        now += kFrame;
        Pose out = sent;
        book.draw(kRider, parent, sent, now, &out);
        if (any) {
            longest = std::max(longest, apart(shown, out));
            shortest = std::min(shortest, apart(shown, out));
        }
        any = true;
        return shown = out;
    }
    void watch() { longest = 0, shortest = 1e9; }
};

// The server's place on a way from 0 to 1 m in half a second, 30 times a second and 80 ms late.
Pose server(double since) {
    const double late = std::floor(std::max(0.0, since - 0.08) * 30) / 30;
    return at(std::min(1.0, late * 2));
}

void a_way_is_even_and_ends_exactly() {
    Screen s;
    s.frame(at(0));
    check(s.book.glide(kRider, kHorse, at(1), 0.5, s.now), "a way is taken");
    const double start = s.now;
    double sent_longest = 0;
    Pose last = at(0);
    for (int i = 0; i < 58; ++i) {
        const Pose sent = server(s.now + kFrame - start);
        sent_longest = std::max(sent_longest, apart(last, sent));
        last = sent;
        s.frame(sent);
        if (i == 0) s.watch();  // the first frame is where they stood
    }
    check(sent_longest > 0.06, "the server's own steps are 6 cm and more");
    check(s.longest < 0.019 && s.shortest > 0.014, "each frame goes on by 1 m / 0.5 s / 120");
    while (s.now - start < 0.75) s.frame(server(s.now + kFrame - start));
    check(apart(s.shown, at(1)) == 0 && s.longest < 0.019, "at the end the rider is exactly there");
    check(s.book.count() == 0, "and the book is empty: the game draws them again");
    const auto done = s.book.take(s.now);
    check(done.size() == 1 && done[0].arrived && done[0].rider == kRider && done[0].body == kHorse && done[0].frames > 60 &&
              done[0].step < 0.019 && done[0].sent_step > 0.06, "the log knows both steps");
}

void a_curve_of_pieces_has_no_gap() {
    // Every 100 ms the mod aims 150 ms ahead: a circle of 1 m radius, once around in 3 s.
    const auto circle = [](double t) { return at(std::cos(t * 2.0944), 0, std::sin(t * 2.0944)); };
    Screen s;
    s.frame(circle(0));
    const double start = s.now;
    double worst = 0;
    for (int i = 0; i < 360; ++i) {
        const double t = s.now - start;
        if (i % 12 == 0) s.book.glide(kRider, kHorse, circle(t + 0.15), 0.15, s.now);
        s.frame(circle(std::max(0.0, std::floor((t - 0.08) * 30) / 30)));
        if (i == 0) s.watch();
        if (i > 24) worst = std::max(worst, apart(s.shown, circle(s.now - start)));
    }
    check(s.longest < 0.022 && s.shortest > 0.005, "piece on piece without a stop or a jump");
    check(worst < 0.03, "and on the curve, not behind it");
    check(s.book.count() == 1 && s.book.take(s.now).empty(), "one way for the log, not thirty");
}

void a_turn_takes_the_short_way() {
    Screen s;
    s.frame(turned_by(at(0), 10));
    Pose to = turned_by(at(0), 90);
    for (float& v : to.turn) v = -v;  // the same orientation, the other sign
    s.book.glide(kRider, kHorse, to, 1, s.now);
    double last = 0, steepest = 0;
    for (int i = 0; i < 119; ++i) {
        const double a = turned(s.frame(turned_by(at(0), 10)), turned_by(at(0), 10));
        steepest = std::max(steepest, a - last);
        last = a;
    }
    check(steepest < 1.0 && last > 77 && last < 80.1, "80 degrees in even steps");
}

void nobody_told_nothing_drawn() {
    Screen s;
    check(s.book.count() == 0, "an empty book is seen without the lock");
    Pose out = at(9);
    check(!s.book.draw(kRider, kHorse, at(1), s.now, &out) && out.at[0] == 9, "a rider without a way stays the game's");
    s.book.glide(kRider + 1, kHorse + 1, at(1), 1, s.now);
    check(!s.book.draw(kRider, kHorse, at(0), s.now, &out), "also while another one is on their way");
    check(!s.book.draw(kRider + 1, kHorse, at(0), s.now, &out), "and on another mount than the way was meant for");
}

void a_jump_is_a_way_without_time() {
    Screen s;
    s.frame(at(0));
    s.book.glide(kRider, kHorse, at(1), 1, s.now);
    for (int i = 0; i < 60; ++i) s.frame(at(0));
    s.book.glide(kRider, kHorse, at(5), 0, s.now);
    check(apart(s.frame(at(0.3)), at(5)) == 0, "at once there, though the server's place is still to come");
    for (int i = 0; i < 10; ++i) s.frame(at(0.4));
    check(apart(s.frame(at(5)), at(5)) == 0 && s.book.count() == 0, "until it has");
}

void a_move_the_server_gave_up_ends_at_the_server() {
    Screen s;
    s.frame(at(0));
    s.book.glide(kRider, kHorse, at(1), 0.25, s.now);
    s.watch();
    for (int i = 0; i < 30 + 50; ++i) s.frame(at(0));
    check(apart(s.shown, at(1)) == 0, "first held at the end of the way");
    for (int i = 0; i < 100; ++i) s.frame(at(0));
    check(apart(s.shown, at(0)) == 0 && s.book.count() == 0, "then taken to where the server has the rider");
    check(s.longest < 0.13, "without a jump");
    const auto done = s.book.take(s.now);
    check(done.size() == 1 && !done[0].arrived, "the log says it didn't get to the end");
}

void who_is_gone_is_forgotten() {
    Screen s;
    s.frame(at(0));
    s.book.glide(kRider, kHorse, at(1), 5, s.now);
    for (int i = 0; i < 10; ++i) s.frame(at(0));
    s.now += 1.5;
    Pose out{};
    check(!s.book.draw(kRider, kHorse, at(0.5), s.now, &out) && s.book.count() == 0, "not drawn for a while: the way is over");

    s.book.glide(kRider, kHorse, at(1), 0.1, s.now);  // told, but never drawn here
    check(s.book.count() == 1, "a way waits for its first frame");
    s.now += 1.2;
    check(s.book.take(s.now).size() == 1 && s.book.count() == 0, "but not for ever");  // the one drawn above

    s.book.glide(kRider, kHorse, at(1), 5, s.now);
    s.frame(at(0));
    s.book.glide(kRider, kHorse + 1, at(2), 5, s.now);
    check(s.book.count() == 1 && !s.book.draw(kRider, kHorse, at(0), s.now, &out), "on another mount the old way is over");
    s.book.clear();
    check(s.book.count() == 0 && s.book.take(s.now).empty(), "a new world starts empty");

    // A way told so late that it is over: the rider is not thrown forward.
    s.book.glide(kRider, kHorse, at(1), 0, s.now);
    s.now += 0.7;
    check(!s.book.draw(kRider, kHorse, at(0), s.now, &out) && s.book.count() == 0, "too late to draw");
}

void off_and_on_again_starts_anew() {
    // Let go in the middle of a long way and back on the same mount half a second later: the old way is over.
    Screen s;
    s.frame(at(0));
    s.book.glide(kRider, kHorse, at(1), 5, s.now);
    for (int i = 0; i < 60; ++i) {
        s.frame(at(0));
        (void)s.book.take(s.now);
    }
    check(s.book.count() == 1, "steps with a frame each don't end a way");
    for (int i = 0; i < 60; ++i) (void)s.book.take(s.now += kFrame);  // off the mount: the program doesn't see them
    check(s.book.count() == 0 && apart(s.frame(at(0)), at(0)) == 0, "back in the saddle, drawn in the saddle");

    // One long frame, and a new way right after it.
    s.book.glide(kRider, kHorse, at(1), 5, s.now);
    s.frame(at(0));
    s.now += 1.5;
    check(s.book.glide(kRider, kHorse, at(2), 1, s.now), "a new way after a long frame");
    s.frame(at(0));
    for (int i = 0; i < 60; ++i) s.frame(at(0));
    check(std::abs(s.shown.at[0] - 1) < 0.05, "is drawn");

    // Told, never drawn here, and the ride is long over.
    s.book.glide(kRider + 1, kHorse, at(1), 1e9, s.now);
    s.now += 1.2;
    (void)s.book.take(s.now);
    Pose out{};
    check(!s.book.draw(kRider + 1, kHorse, at(0), s.now, &out), "a way nobody saw begin doesn't wait for ever");
}

void nonsense_is_refused() {
    Book book;
    Pose bad = at(0);
    bad.at[1] = NAN;
    check(!book.glide(kRider, kHorse, bad, 1, 0), "NaN");
    bad = at(2e6);
    check(book.glide(kRider, kHorse, bad, 1, 0), "far finite offset below 2^31 is allowed (W12)");
    bad = at(2147483648.0);
    check(!book.glide(kRider, kHorse, bad, 1, 0), "fixed-point world width 2^31 is still refused");
    bad = at(0);
    bad.turn[3] = 0;
    check(!book.glide(kRider, kHorse, bad, 1, 0), "no orientation");
    check(!book.glide(kRider, kHorse, at(0), -1, 0) && !book.glide(kRider, kHorse, at(0), INFINITY, 0), "no time");
    check(!book.glide(0, kHorse, at(0), 1, 0) && !book.glide(kRider, 0, at(0), 1, 0), "nobody");
    for (uint32_t i = 1; i <= Book::kRows; ++i) check(book.glide(i, kHorse, at(0), 1, 0), "a full book");
    check(!book.glide(1000, kHorse, at(0), 1, 0) && book.glide(5, kHorse, at(1), 1, 0), "takes no more, but goes on");
    check(book.glide(1000, kHorse, at(0), 1, 3), "until some are forgotten");
}

void threads() {
    Book book;
    std::atomic<bool> stop{false};
    std::vector<std::thread> all;
    for (uint32_t t = 0; t < 4; ++t)
        all.emplace_back([&, t] {
            for (int i = 0; i < 4000; ++i) {
                Pose out{};
                if (book.count()) book.draw(1 + (t * 8 + i % 8), kHorse, at(0), i * 0.001, &out);
            }
        });
    std::thread told([&] {
        for (int i = 0; !stop.load() && i < 100000; ++i) {
            book.glide(1 + i % 32, kHorse, at(i % 3), 0.05, i * 0.0001);
            if (i % 50 == 0) (void)book.take(i * 0.0001);
        }
    });
    for (auto& t : all) t.join();
    stop = true;
    told.join();
    check(book.count() <= 32, "the count is right after many threads");
    book.clear();
    check(book.count() == 0, "and empty");
}

}  // namespace

int main() {
    a_way_is_even_and_ends_exactly();
    a_curve_of_pieces_has_no_gap();
    a_turn_takes_the_short_way();
    nobody_told_nothing_drawn();
    a_jump_is_a_way_without_time();
    a_move_the_server_gave_up_ends_at_the_server();
    who_is_gone_is_forgotten();
    off_and_on_again_starts_anew();
    nonsense_is_refused();
    threads();
    std::printf("rider_view_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
