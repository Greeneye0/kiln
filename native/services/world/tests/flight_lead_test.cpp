// SPDX-License-Identifier: MIT
// flight_lead.h: how far a flying mount leans ahead of the server on its rider's screen. A made-up server flies like a mod that
// eases its turns and its nose, in 30 steps a second; its answers arrive a ping late and are drawn 67 ms behind, as the game
// does. The wrap in the frame: flight_lead_wrap_test.cpp.
#include <cstdio>
#include <deque>
#include <functional>
#include <limits>
#include <vector>
#include <random>

#include "../flight_lead.h"

using namespace kw::flight_lead;

namespace {

int g_checks = 0, g_failures = 0;
void check(bool ok, const char* what, double got = 0, double wanted = 0) {
    ++g_checks;
    if (ok) return;
    ++g_failures;
    std::fprintf(stderr, "FAIL: %s (got %g, wanted %g)\n", what, got, wanted);
}

Turn standing(double heading, double nose, double bank) {
    return mul(about({0, 1, 0}, heading), mul(about({1, 0, 0}, -nose), about({0, 0, 1}, -bank)));
}
Pose pose_at(const Vec& at, const Turn& q) {
    Pose p{};
    const double v[3] = {at.x, at.y, at.z};
    for (int i = 0; i < 3; ++i) p.at[i] = static_cast<int64_t>(std::llround(v[i] * kMetre));
    put(q, p.turn);
    return p;
}
Vec point(const Pose& p, const Vec& on) {
    Turn q;
    check(turn_of(p.turn, &q), "a drawn pose has a sound quaternion");
    const Vec v = rotate(q, on);
    return {double(p.at[0]) / kMetre + v.x, double(p.at[1]) / kMetre + v.y, double(p.at[2]) / kMetre + v.z};
}
Attitude of(const Pose& p) {
    Turn q;
    check(turn_of(p.turn, &q), "a drawn pose has a sound quaternion");
    return attitude(q);
}
double apart(const Vec& a, const Vec& b) { return std::sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y) + (a.z - b.z) * (a.z - b.z)); }
bool same(const Pose& a, const Pose& b) { return std::memcmp(&a, &b, sizeof a) == 0; }

Hint horse() {
    Hint h;
    h.bank = 15, h.nose = 8;
    h.most_bank = 45, h.most_climb = 30, h.most_dive = 40;
    h.view_for_full_bank = 35;
    h.answer = 0.6f;
    h.pivot[1] = 1.5f;
    h.ease = 0.3f;
    return h;
}

// What the rider does at a time: the stick, how far beside the heading they look (or where to, in the world), how far up.
struct Wish {
    double side = 0, yaw = 0, pitch = 0;
    bool world_yaw = false;
};
using Script = std::function<Wish(double)>;

// 98 degrees a second in full bank, each change of it eased over about 0.6 s; the nose after the view.
struct Server {
    double heading = 0, rate = 0, nose = 0;
    Vec at{0, 100, 0};
    bool stuck = false;  // against a wall: it doesn't lean whatever is asked
    void step(const Input& in, double dt) {
        const double off = std::clamp(2.8 * wrapped(in.yaw - heading), -98.0, 98.0);
        const double asked = stuck ? 0 : in.side * 98 + (1 - std::abs(in.side)) * off;
        rate += (asked - rate) * (1 - std::exp(-dt / 0.22));
        nose += (std::clamp(stuck ? 0 : in.pitch, -40.0, 30.0) - nose) * (1 - std::exp(-dt / 0.2));
        heading = wrapped(heading + rate * dt);
        const Vec f = rotate(standing(heading, nose, 0), {0, 0, 1});
        at = {at.x + f.x * 15 * dt, at.y + f.y * 15 * dt, at.z + f.z * 15 * dt};
    }
    double bank() const { return rate / 98 * 45; }
    Pose pose() const { return pose_at(at, standing(heading, nose, bank())); }
};

struct Frame {
    double t = 0;
    Pose sent{}, drawn{};
    Added added;
    double ideal_bank = 0, ideal_nose = 0, asked_bank = 0;
};

struct Flight {
    double ping = 0.1, fps = 60, seconds = 8;
    Hint hint = horse();
    Script wish;
    std::function<bool(double)> on = [](double) { return true; };
    std::function<bool(double)> stuck = [](double) { return false; };
    double told_delay = -1;  // what the client believes an answer takes; -1: the truth
};

constexpr double kStep = 1.0 / 30, kBehind = 2 * kStep;

Pose blend(const Pose& a, const Pose& b, double t) {
    Turn x, y;
    (void)turn_of(a.turn, &x), (void)turn_of(b.turn, &y);
    const double sign = x.x * y.x + x.y * y.y + x.z * y.z + x.w * y.w < 0 ? -1 : 1;
    Pose p{};
    for (int i = 0; i < 3; ++i) p.at[i] = a.at[i] + static_cast<int64_t>(double(b.at[i] - a.at[i]) * t);
    put({x.x + (sign * y.x - x.x) * t, x.y + (sign * y.y - x.y) * t, x.z + (sign * y.z - x.z) * t, x.w + (sign * y.w - x.w) * t}, p.turn);
    return p;
}

std::vector<Frame> fly(const Flight& f) {
    std::vector<Frame> frames;
    std::deque<std::pair<double, Input>> up;     // when it reaches the server
    std::deque<std::pair<double, Pose>> down;    // when it reaches the client
    Server server, ideal;
    Input heard;
    heard.known = true;
    Lead lead;
    lead.hint(f.hint);
    double stepped = 0;
    Pose sent = server.pose();
    down.push_back({-1, sent});
    const int count = static_cast<int>(f.seconds * f.fps);
    for (int i = 0; i < count; ++i) {
        const double t = i / f.fps;
        const Wish w = f.wish(t);
        // The rider sees their camera at once, and looks beside the heading that is on the screen.
        Input in;
        in.known = true;
        in.side = w.side;
        in.pitch = w.pitch;
        in.yaw = w.world_yaw ? w.yaw : wrapped(of(sent).heading + w.yaw);
        up.push_back({t + f.ping / 2, in});
        while (stepped + kStep <= t) {
            stepped += kStep;
            while (!up.empty() && up.front().first <= stepped) heard = up.front().second, up.pop_front();
            server.stuck = f.stuck(stepped);
            server.step(heard, kStep);
            down.push_back({stepped + f.ping / 2, server.pose()});
        }
        Input now = in;
        if (!w.world_yaw) now.yaw = wrapped(ideal.heading + w.yaw);
        ideal.stuck = f.stuck(t);
        ideal.step(now, 1 / f.fps);
        const double shown = t - kBehind;
        while (down.size() > 1 && down[1].first <= shown) down.pop_front();
        sent = down.size() > 1 ? blend(down[0].second, down[1].second, clamp01((shown - down[0].first) / kStep)) : down[0].second;
        Frame frame;
        frame.t = t;
        frame.sent = sent;
        // A view held to the heading is held to the one of this frame: one behind it asks for a little of the other side.
        if (!w.world_yaw) in.yaw = wrapped(of(sent).heading + w.yaw);
        const double truth = f.ping + kBehind + kStep / 2;
        frame.added = lead.draw(sent, in, f.on(t), f.told_delay < 0 ? truth : f.told_delay, t, &frame.drawn);
        frame.ideal_bank = ideal.bank(), frame.ideal_nose = ideal.nose;
        frame.asked_bank = w.side * 45;
        frames.push_back(frame);
    }
    return frames;
}

double first_past(const std::vector<Frame>& frames, double from, double bank, bool led) {
    for (const Frame& f : frames)
        if (f.t >= from && std::abs(of(led ? f.drawn : f.sent).bank) >= bank) return f.t - from;
    return 1e9;
}
double off_ideal(const std::vector<Frame>& frames, bool led) {
    double sum = 0;
    for (const Frame& f : frames) sum += std::abs(of(led ? f.drawn : f.sent).bank - f.ideal_bank);
    return sum / double(frames.size());
}

double turned(const Pose& a, const Pose& b) {
    Turn x, y;
    return turn_of(a.turn, &x) && turn_of(b.turn, &y) ? degrees_between(x, y) : 1e9;
}
// The lead moves a mount by at most this many degrees a second on top of what the server does: 15 degrees in about 0.1 s.
constexpr double kFastest = 240;

// What holds in every flight whatever the rider does.
void rules(const std::vector<Frame>& frames, const Hint& h, const char* name) {
    for (size_t i = 0; i < frames.size(); ++i) {
        const Frame& f = frames[i];
        const Attitude sent = of(f.sent), drawn = of(f.drawn);
        check(std::abs(f.added.bank) <= h.bank + 1e-6, name, f.added.bank, h.bank);
        check(std::abs(f.added.nose) <= h.nose + 1e-6, name, f.added.nose, h.nose);
        check(std::abs(f.added.turn) <= h.turn + 1e-6, name, f.added.turn, h.turn);
        check(std::abs(drawn.bank) <= std::max<double>(h.most_bank, std::abs(sent.bank)) + 0.05, "never past the greatest bank", drawn.bank, h.most_bank);
        check(drawn.nose <= std::max<double>(h.most_climb, sent.nose) + 0.05, "never past the greatest climb", drawn.nose, h.most_climb);
        check(drawn.nose >= std::min<double>(-h.most_dive, sent.nose) - 0.05, "never past the greatest dive", drawn.nose, -h.most_dive);
        const Vec pivot{h.pivot[0], h.pivot[1], h.pivot[2]};
        check(apart(point(f.sent, pivot), point(f.drawn, pivot)) < 0.001, "the pivot stays where the server has it");
        if (i) {
            const double dt = f.t - frames[i - 1].t;
            const double most = turned(frames[i - 1].sent, f.sent) + kFastest * dt + 0.05, step = turned(frames[i - 1].drawn, f.drawn);
            check(step <= most, "no jump between two frames", step, most);
        }
    }
}

void a_key_for_a_turn() {
    for (const double fps : {30.0, 60.0, 144.0}) {
        for (const double ping : {0.0, 0.05, 0.15, 0.3}) {
            Flight f;
            f.fps = fps, f.ping = ping, f.seconds = 9;
            f.wish = [](double t) { return Wish{t > 1 && t < 5 ? 1.0 : 0, 0, 0}; };
            const auto frames = fly(f);
            rules(frames, f.hint, "a key for a turn");
            const double without_it = first_past(frames, 1, 5, false), with_it = first_past(frames, 1, 5, true);
            check(with_it < without_it - 0.4 * ping + 1e-6, "the lean begins sooner", with_it, without_it);
            check(with_it < 0.26, "and soon after the key, whatever the ping", with_it, 0.26);
            check(off_ideal(frames, true) < (ping > 0.1 ? 0.65 : 1.3) * off_ideal(frames, false), "it is drawn nearer to a flight without a ping",
                  off_ideal(frames, true), off_ideal(frames, false));
            double lowest = 0, lowest_led = 0;
            for (const Frame& fr : frames) {
                if (fr.t > 3.2 && fr.t < 5) check(std::abs(fr.added.bank) < 0.5, "nothing is added in a long turn", fr.added.bank);
                if (fr.t > 8) check(same(fr.sent, fr.drawn), "flying straight on it is the game's own pose");
                lowest = std::min(lowest, of(fr.sent).bank), lowest_led = std::min(lowest_led, of(fr.drawn).bank);
            }
            // The server itself swings a little to the other side with a long ping: it hears an old view.
            check(lowest_led > lowest - 0.3, "letting go doesn't swing it further to the other side than the server does",
                  lowest_led, lowest);
            std::printf("%3.0f frames, ping %3.0f ms: 5 degrees of bank after %3.0f ms, without the lead after %3.0f ms; off by %.1f instead of %.1f degrees\n",
                        fps, ping * 1000, with_it * 1000, without_it * 1000, off_ideal(frames, true), off_ideal(frames, false));
        }
    }
}

void from_one_side_to_the_other() {
    for (const double ping : {0.0, 0.05, 0.15, 0.3}) {
        Flight f;
        f.ping = ping, f.seconds = 10;
        f.wish = [](double t) { return Wish{std::fmod(t, 3.0) < 1.5 ? 1.0 : -1.0, 0, 0}; };
        const auto frames = fly(f);
        rules(frames, f.hint, "from one side to the other");
        check(off_ideal(frames, true) < 0.85 * off_ideal(frames, false), "nearer to a flight without a ping", off_ideal(frames, true),
              off_ideal(frames, false));
        // Keys hammered faster than it can lean
        f.wish = [](double t) { return Wish{std::fmod(t, 0.3) < 0.15 ? 1.0 : -1.0, 0, 0}; };
        rules(fly(f), f.hint, "hammered keys");
    }
}

void with_the_view() {
    for (const double ping : {0.0, 0.05, 0.15, 0.3}) {
        // Look 60 degrees to the right and 25 up, in 0.3 s
        Flight f;
        f.ping = ping, f.seconds = 8;
        f.wish = [](double t) {
            const double s = clamp01((t - 1) / 0.3);
            return Wish{0, 60 * s, 25 * s, true};
        };
        const auto frames = fly(f);
        rules(frames, f.hint, "with the view");
        check(first_past(frames, 1, 5, true) < first_past(frames, 1, 5, false) - 0.4 * ping, "a turn by the view begins sooner");
        double up = 0;
        for (const Frame& fr : frames) {
            up = std::max(up, fr.added.nose);
            check(of(fr.drawn).nose < 26, "the nose doesn't go past the view", of(fr.drawn).nose, 25);
            if (fr.t > 6.5) check(std::abs(fr.added.bank) < 0.5 && std::abs(fr.added.nose) < 0.2, "at rest nothing is added", fr.added.bank);
        }
        check(up > (ping > 0.1 ? 5 : 2), "the nose goes ahead", up);
        // Mouse shake of half a degree isn't seen
        f.wish = [](double t) { return Wish{0, 0.5 * std::sin(t * 40), 0.5 * std::cos(t * 33), true}; };
        for (const Frame& fr : fly(f)) check(std::abs(fr.added.bank) < 1 && std::abs(fr.added.nose) < 1, "a shaking hand", fr.added.bank, 1);
    }
}

void same_at_every_frame_rate() {
    double most[3], sum[3];
    int n = 0;
    for (const double fps : {30.0, 60.0, 144.0}) {
        Flight f;
        f.fps = fps, f.ping = 0.1, f.seconds = 6;
        f.wish = [](double t) { return Wish{t > 1 && t < 3 ? 1.0 : 0, 0, 0}; };
        most[n] = sum[n] = 0;
        for (const Frame& fr : fly(f)) most[n] = std::max(most[n], fr.added.bank), sum[n] += std::abs(fr.added.bank) / fps;
        ++n;
    }
    check(std::abs(most[0] - most[2]) < 1.5 && std::abs(most[1] - most[2]) < 1, "as far ahead at 30, 60 and 144 frames", most[0], most[2]);
    check(std::abs(sum[0] - sum[2]) < 0.12 * sum[2] && std::abs(sum[1] - sum[2]) < 0.08 * sum[2], "for as long", sum[0], sum[2]);
}

void against_a_wall() {
    for (const double ping : {0.0, 0.05, 0.15, 0.3}) {
        Flight f;
        f.ping = ping, f.seconds = 6;
        f.wish = [](double t) { return Wish{t > 1 ? 1.0 : 0, 0, t > 1 ? 25.0 : 0}; };
        f.stuck = [](double) { return true; };
        const auto frames = fly(f);
        rules(frames, f.hint, "against a wall");
        for (const Frame& fr : frames)
            if (fr.t > 1 + ping + 0.1 + 0.6 + 0.25)
                check(std::abs(fr.added.bank) < 1 && std::abs(fr.added.nose) < 1, "a body that is held doesn't lean longer than one answer", fr.added.bank);
    }
}

void switched_in_flight() {
    for (const double fps : {30.0, 60.0, 144.0}) {
        Flight f;
        f.fps = fps, f.ping = 0.2, f.seconds = 9;
        f.wish = [](double t) { return Wish{std::fmod(t, 1.2) < 0.6 ? 1.0 : -1.0, 0, 0}; };
        f.on = [](double t) { return t < 3 || t > 6; };
        const auto frames = fly(f);
        rules(frames, f.hint, "switched in flight");
        double again = 0;
        for (const Frame& fr : frames) {
            if (fr.t > 3.9 && fr.t < 6) check(same(fr.sent, fr.drawn), "off: the game's own pose, to the bit");
            if (fr.t > 6.5) again = std::max(again, std::abs(fr.added.bank));
        }
        check(again > 5, "and on again", again);
    }
    // The hint's own numbers may change at any time, also to 0
    Lead lead;
    Hint h = horse();
    const Pose level = pose_at({0, 100, 0}, standing(20, 0, 0));
    Input in;
    in.known = true, in.side = 1, in.yaw = 20;
    Pose out{};
    double before = 0, top = 0;
    for (int i = 0; i < 200; ++i) {
        in.side = i < 5 ? 0 : 1;
        if (i == 25) h.bank = 0, h.nose = 0;
        lead.hint(h);
        const Added a = lead.draw(level, in, asks(h), 0.4, i / 60.0, &out);
        top = std::max(top, a.bank);
        check(std::abs(a.bank - before) < 3.8, "a hint of 0 is eased", a.bank, before);
        before = a.bank;
    }
    check(top > 3, "it was on", top);
    check(lead.rests() && same(out, level), "and then it rests");
}

void the_flights_own_numbers_change() {
    // Banked by 30 with the lead on top of it; then each number that holds the lead back or places it is changed at once.
    const Pose banked = pose_at({0, 100, 0}, standing(20, 10, 30));
    const auto change = [&](const char* what, const std::function<void(Hint&)>& to) {
        for (const double fps : {30.0, 60.0, 144.0}) {
            Lead lead;
            Hint h = horse();
            h.most_bank = 60, h.most_climb = 40;
            Input in;
            in.known = true, in.yaw = 20;
            Pose out{}, before{};
            double led = 0;
            for (int i = 0; i < int(2 * fps); ++i) {
                const double t = i / fps;
                in.side = t < 0.5 ? 0 : 1, in.pitch = t < 0.5 ? 0 : 40;
                if (t >= 0.8) to(h);
                lead.hint(h);
                const Added a = lead.draw(banked, in, true, 0.6, t, &out);
                if (t < 0.8) led = std::max(led, a.bank);
                if (i) {
                    check(turned(before, out) <= kFastest / fps + 0.05, what, turned(before, out), kFastest / fps);
                    const double moved = apart(point(before, {}), point(out, {}));
                    check(moved <= 10 / fps + 0.001, what, moved, 10 / fps);  // metres a second
                }
                before = out;
            }
            check(led > 8, "it leaned before the change", led, 8);
        }
    };
    change("a smaller greatest bank is no jump", [](Hint& h) { h.most_bank = 31; });
    change("a smaller greatest climb is no jump", [](Hint& h) { h.most_climb = 11; });
    change("another pivot is no jump", [](Hint& h) { h.pivot[1] = 6; });
}

void a_row_that_was_gone() {
    // The number of a creature that is gone may name another one a moment later: what was left isn't put on that one.
    Lead lead;
    lead.hint(horse());
    Input in;
    in.known = true;
    const Pose level = pose_at({0, 100, 0}, standing(0, 0, 0));
    Pose out{};
    for (int i = 0; i < 40; ++i) in.side = i < 10 ? 0 : 1, lead.draw(level, in, true, 0.5, i / 60.0, &out);
    check(!same(out, level), "it leans");
    lead.draw(level, in, false, 0.5, 40 / 60.0 + 0.6, &out);
    check(same(out, level) && lead.rests(), "after a while without a row it begins with nothing");

    // A row that is no pose: nothing is remembered of it
    for (int i = 0; i < 40; ++i) in.side = i < 10 ? 0 : 1, lead.draw(level, in, true, 0.5, 5 + i / 60.0, &out);
    check(!same(lead.sent(), lead.drawn()), "it leans again");
    Pose broken = level;
    broken.turn[3] = 3;
    lead.draw(broken, in, true, 0.5, 5 + 41 / 60.0, &out);
    check(same(lead.sent(), broken) && same(lead.drawn(), broken), "nobody who hangs on it is turned by the lean of before");
}

void put_somewhere_else() {
    Lead lead;
    lead.hint(horse());
    Input in;
    in.known = true, in.yaw = 0;
    Pose out{};
    double t = 0;
    const auto run = [&](const Pose& p, int frames) {
        for (int i = 0; i < frames; ++i, t += 1 / 60.0) lead.draw(p, in, true, 0.3, t, &out);
    };
    const Pose here = pose_at({0, 100, 0}, standing(0, 0, 0)), there = pose_at({500, 80, 3}, standing(170, 0, 0));
    run(here, 30);
    in.side = 1;
    run(here, 12);
    check(!same(out, here), "it leans ahead before a teleport");
    run(there, 1);
    check(same(out, there), "a teleport: at once the game's own pose");
    // A flip on the spot that nothing flies
    in.side = 0, in.yaw = 170;
    run(there, 60);
    in.side = -1;
    run(there, 12);
    check(!same(out, there), "it leans ahead again");
    const Pose flipped = pose_at({500, 80, 3}, standing(-10, 0, 0));
    run(flipped, 1);
    check(same(out, flipped), "turned round in one frame: the game's own pose");
}

void a_barrel_roll() {
    // The mod rolls it once round in 1 s while the rider holds the key, with the lead left on.
    for (const double fps : {30.0, 60.0, 144.0}) {
        Lead lead;
        lead.hint(horse());
        Input in;
        in.known = true;
        Pose before{}, before_led{};
        for (int i = 0; i < int(5 * fps); ++i) {
            const double t = i / fps;
            in.side = t > 0.9 ? 1 : 0;
            const Pose p = pose_at({0, 100, 15 * t}, standing(0, 0, 360 * clamp01(t - 1)));
            Pose out{};
            const Added a = lead.draw(p, in, true, 0.25, t, &out);
            const double shown = std::abs(of(p).bank);
            if (shown > 131) check(same(out, p), "on its back nothing is added", a.bank);
            if (i) check(turned(before_led, out) <= turned(before, p) + kFastest / fps + 0.05, "no jump on the way round", turned(before_led, out));
            before = p, before_led = out;
        }
    }
    // Straight up and over: a loop
    Lead lead;
    lead.hint(horse());
    Input in;
    in.known = true, in.pitch = 30, in.side = 1;
    Added last;
    for (int i = 0; i < 300; ++i) {
        const double t = i / 60.0;
        const Pose p = pose_at({0, 100, 0}, standing(30, 180 * std::max(0.0, t - 1), 0));
        Pose out{};
        const Added a = lead.draw(p, in, true, 0.25, t, &out);
        check(std::isfinite(a.bank) && std::isfinite(a.nose) && std::abs(a.bank - last.bank) < 6 && std::abs(a.nose - last.nose) < 6,
              "no jump over the top", a.bank, last.bank);
        last = a;
    }
}

void no_input_and_bad_numbers() {
    Lead lead;
    lead.hint(horse());
    const Pose level = pose_at({0, 100, 0}, standing(0, 0, 0));
    Input in;
    Pose out{};
    for (int i = 0; i < 60; ++i) {
        lead.draw(level, in, true, 0.3, i / 60.0, &out);
        check(same(out, level), "without the rider's input nothing is added");
    }
    in.known = true, in.side = 1;
    for (int i = 60; i < 75; ++i) lead.draw(level, in, true, 0.3, i / 60.0, &out);
    check(!same(out, level), "with it there is");
    in.known = false;
    Added before = lead.added();
    for (int i = 75; i < 200; ++i) {
        const Added a = lead.draw(level, in, true, 0.3, i / 60.0, &out);
        check(std::abs(a.bank - before.bank) < 3.8, "input that stops is eased out", a.bank, before.bank);
        before = a;
    }
    check(same(out, level) && lead.rests(), "to nothing");

    Pose broken = level;
    broken.turn[0] = std::numeric_limits<float>::quiet_NaN();
    lead.draw(broken, in, true, 0.3, 4, &out);
    check(same(out, broken), "a pose that is none stays as it is");
    broken = level;
    broken.turn[3] = 3;
    lead.draw(broken, in, true, 0.3, 4.1, &out);
    check(same(out, broken), "also one that isn't a rotation");

    check(sound(horse()), "the horse's hint is sound");
    for (int i = 0; i < 12; ++i)
        for (const float v : {std::numeric_limits<float>::quiet_NaN(), std::numeric_limits<float>::infinity()}) {
            Hint h = horse();
            float all[12];
            std::memcpy(all, &h, sizeof all);
            all[i] = v;
            std::memcpy(&h, all, sizeof h);
            check(!sound(h), "a hint with a non-finite number is refused", i);
        }
    for (int i = 0; i < 12; ++i) {
        if (i >= 8 && i <= 10) continue;  // pivot may be negative
        Hint h = horse();
        float all[12];
        std::memcpy(all, &h, sizeof all);
        all[i] = -1.0f;
        std::memcpy(&h, all, sizeof h);
        check(!sound(h), "a negative non-pivot hint field is refused", i);
    }
    {
        Hint zero_view = horse();
        zero_view.view_for_full_bank = 0;
        check(!sound(zero_view), "view_for_full_bank <= 0 is refused");
        Hint huge_pivot = horse();
        huge_pivot.pivot[0] = 2147483648.0f;
        check(!sound(huge_pivot), "pivot at fixed-point width 2^31 is refused");
        // Guesses beyond tested bounds are allowed (U06).
        Hint wide = horse();
        wide.bank = 120;
        wide.nose = 120;
        wide.turn = 120;
        wide.most_bank = 200;
        wide.most_climb = 120;
        wide.most_dive = 120;
        wide.view_for_full_bank = 0.05f;
        wide.answer = 10;
        wide.pivot[1] = 200;
        wide.ease = 20;
        check(sound(wide), "wide finite hints are allowed (U06)");
    }
    const float stick[2] = {0.05f, 1}, bad[2] = {std::numeric_limits<float>::quiet_NaN(), 0};
    float view[4];
    put(standing(80, 20, 0), view);
    const Input read = input_of(stick, view);
    check(read.known && read.side == 0 && std::abs(read.yaw - 80) < 0.01 && std::abs(read.pitch - 20) < 0.01, "the view as the game has it", read.yaw, 80);
    check(!input_of(bad, view).known, "a stick that is no number");
    const float none[4] = {0, 0, 0, 0};
    check(!input_of(stick, none).known, "a view that is none");
}

void a_row_the_game_left() {
    Lead a, b;
    a.hint(horse()), b.hint(horse());
    Input in;
    in.known = true;
    const Pose level = pose_at({0, 100, 0}, standing(10, 0, 0));
    in.yaw = 10;
    Pose row = level, out{};
    double top = 0;
    for (int i = 0; i < 120; ++i) {
        in.side = i > 10 ? 1 : 0;
        const Added x = a.draw(level, in, true, 0.3, i / 60.0, &out);
        const Added y = b.draw(row, in, true, 0.3, i / 60.0, &row);  // drawn on what was drawn
        check(x.bank == y.bank && same(out, row), "the lead never goes on top of itself", y.bank, x.bank);
        top = std::max(top, y.bank);
    }
    check(top > 5, "it leaned", top);
}

void what_hangs_on_it() {
    const Pose sent = pose_at({1000.25, 90, -2000.5}, standing(130, 10, 20));
    Turn q;
    (void)turn_of(sent.turn, &q);
    Pose drawn = sent;
    put(leaned(q, attitude(q), {12, -5, 3}), drawn.turn);
    drawn.at[0] += int64_t(0.3 * kMetre), drawn.at[1] -= int64_t(0.1 * kMetre);
    const Vec seat{0.1, 1.6, 0.2};
    const Turn turned = about({0, 1, 0}, 15);
    Turn d;
    (void)turn_of(drawn.turn, &d);
    const Pose rider = pose_at(point(drawn, seat), mul(d, turned)), wanted = pose_at(point(sent, seat), mul(q, turned));
    const Pose got = without(rider, drawn, sent);
    check(apart(point(got, {}), point(wanted, {})) < 0.001, "the rider's place without the lead", apart(point(got, {}), point(wanted, {})));
    Turn g, w;
    (void)turn_of(got.turn, &g), (void)turn_of(wanted.turn, &w);
    check(degrees_between(g, w) < 0.1, "and their rotation", degrees_between(g, w));

    // Attitude and lean are each other's opposite
    for (double heading = -170; heading < 180; heading += 35)
        for (double nose = -60; nose <= 60; nose += 20)
            for (double bank = -80; bank <= 80; bank += 20) {
                const Attitude a = attitude(standing(heading, nose, bank));
                check(std::abs(wrapped(a.heading - heading)) < 1e-6 && std::abs(a.nose - nose) < 1e-6 && std::abs(a.bank - bank) < 1e-6,
                      "an attitude is read as it was made", a.bank, bank);
                const Attitude b = attitude(leaned(standing(heading, nose, bank), a, {7, 5, 2}));
                check(std::abs(wrapped(b.heading - heading - 2)) < 1e-6 && std::abs(b.nose - nose - 5) < 1e-6 && std::abs(b.bank - bank - 7) < 1e-6,
                      "a lean adds what it says", b.bank, bank + 7);
            }
}

void anything_at_all() {
    std::mt19937 rng(7);
    std::uniform_real_distribution<double> u(-1, 1);
    for (int run = 0; run < 60; ++run) {
        Lead lead;
        Hint h = horse();
        h.turn = 5;
        double t = 0, heading = 0, nose = 0, bank = 0;
        for (int i = 0; i < 600; ++i) {
            t += 0.02 + 0.019 * u(rng);
            if (i % 40 == 0) h.bank = float(15 + 15 * u(rng)), h.nose = float(8 + 8 * u(rng)), h.answer = float(0.5 + 0.5 * u(rng));
            lead.hint(h);
            heading += 3 * u(rng), nose = std::clamp(nose + 3 * u(rng), -89.0, 89.0), bank += 4 * u(rng);
            Input in;
            in.known = u(rng) > -0.9, in.side = u(rng), in.yaw = 180 * u(rng), in.pitch = 89 * u(rng);
            const Pose p = pose_at({t, 0, 0}, standing(heading, nose, bank));
            Pose out{};
            const Added a = lead.draw(p, in, u(rng) > -0.8, 0.3 + 0.4 * u(rng), t, &out);
            Turn q;
            check(turn_of(out.turn, &q) && std::isfinite(a.bank + a.nose + a.turn), "always a sound pose");
            check(std::abs(a.bank) <= 30.001 && std::abs(a.nose) <= 16.001 && std::abs(a.turn) <= 5.001, "never further than told", a.bank);
        }
    }
}

}  // namespace

int main() {
    a_key_for_a_turn();
    from_one_side_to_the_other();
    with_the_view();
    same_at_every_frame_rate();
    against_a_wall();
    switched_in_flight();
    the_flights_own_numbers_change();
    a_row_that_was_gone();
    put_somewhere_else();
    a_barrel_roll();
    no_input_and_bad_numbers();
    a_row_the_game_left();
    what_hangs_on_it();
    anything_at_all();
    std::printf("flight_lead: %d checks, %d failed\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
