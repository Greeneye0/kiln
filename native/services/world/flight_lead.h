// SPDX-License-Identifier: MIT
// How a flying mount leans for its own rider before the server's answer is there (kiln-world, client world only).
//
// What the rider steers goes to the server and comes back: the creature is drawn leaning late by the ping, the server's step
// and the game's own smoothing of what it receives. The place and the flight stay the server's. Only the drawn attitude runs
// ahead: right after render_transform (flight_lead.cpp) the creature is turned a little further, about a point of its body.
//
// How far: a small model of the lean, made from the rider's own stick and view, is worked out for now and kept for as long as
// an answer takes. What it did since then is what the server's answer will still bring, and only that is added:
//
//   added = model(now) - model(now - delay)
//
// So it is nothing in a long turn, whatever the model gets wrong, and gone one answer after the keys changed when the server
// doesn't follow at all. Then it is held back: never further than the mod allows (ahead), never past the greatest lean and
// climb of the flight, never past what the rider asks for, and every change of it is eased. The mod's own numbers too: they may
// change in the middle of a bank.
//
// Pure maths, any thread; the caller gives the time in seconds.
#pragma once
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>

namespace kw::flight_lead {

constexpr double kDegree = 3.14159265358979323846 / 180;
constexpr double kMetre = 4294967296.0;  // the game's WorldPosition: 32.32 fixed point

// A WorldTransform without its scale, as the game keeps it: position, then the quaternion x, y, z, w.
struct Pose {
    int64_t at[3];
    float turn[4];
};
static_assert(sizeof(Pose) == 40);  // kiln-game-value: not a game value: Kiln's own; flight_lead.cpp read_fields checks the game's row by name

// What the server says of a flight (Kiln.Gameplay's RiderLead message). Degrees, seconds, metres.
struct Hint {
    float bank = 0, nose = 0, turn = 0;                       // how far ahead at most (all 0: off)
    float most_bank = 0, most_climb = 0, most_dive = 0;       // the flight's own greatest
    float view_for_full_bank = 0;                             // the view this far beside the heading asks for all of the bank
    float answer = 0;                                         // how long the flight takes to lean, once it was told
    float pivot[3] = {0, 0, 0};                               // turned about this point, on the body as it is drawn
    float ease = 0;                                           // how long a change of these numbers takes to show
};
static_assert(sizeof(Hint) == 48);  // kiln-game-value: not a game value: Kiln's own message to its client

constexpr float kMaxPivotMetres = 2147483648.0f;  // signed 32.32 fixed-point world width (±2^31 m)

inline bool sound(const Hint& h) {
    const auto non_neg = [](float v) { return std::isfinite(v) && v >= 0.f; };
    const auto valid_pivot = [](float v) { return std::isfinite(v) && std::abs(v) < kMaxPivotMetres; };
    return non_neg(h.bank) && non_neg(h.nose) && non_neg(h.turn) && non_neg(h.most_bank) && non_neg(h.most_climb) &&
           non_neg(h.most_dive) && std::isfinite(h.view_for_full_bank) && h.view_for_full_bank > 0.f && non_neg(h.answer) &&
           valid_pivot(h.pivot[0]) && valid_pivot(h.pivot[1]) && valid_pivot(h.pivot[2]) && non_neg(h.ease);
}
inline bool outside_tested(const Hint& h) {
    return h.bank > 90.f || h.nose > 90.f || h.turn > 90.f || h.most_bank > 180.f || h.most_climb > 90.f || h.most_dive > 90.f ||
           h.view_for_full_bank < 0.1f || h.view_for_full_bank > 180.f || h.answer > 5.f ||
           std::abs(h.pivot[0]) > 100.f || std::abs(h.pivot[1]) > 100.f || std::abs(h.pivot[2]) > 100.f ||
           h.ease > 10.f;  // under 0.1 s it is 0.1 s (kLeastEase), as the API says
}
inline bool asks(const Hint& h) { return h.bank > 0 || h.nose > 0 || h.turn > 0; }

// ---- turns ----

struct Turn {
    double x = 0, y = 0, z = 0, w = 1;
};
struct Vec {
    double x = 0, y = 0, z = 0;
};

// First b, then a.
inline Turn mul(const Turn& a, const Turn& b) {
    return {a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y, a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w, a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z};
}
inline Turn back(const Turn& q) { return {-q.x, -q.y, -q.z, q.w}; }
inline Vec rotate(const Turn& q, const Vec& v) {
    const double tx = 2 * (q.y * v.z - q.z * v.y), ty = 2 * (q.z * v.x - q.x * v.z), tz = 2 * (q.x * v.y - q.y * v.x);
    return {v.x + q.w * tx + (q.y * tz - q.z * ty), v.y + q.w * ty + (q.z * tx - q.x * tz), v.z + q.w * tz + (q.x * ty - q.y * tx)};
}
inline Turn about(const Vec& axis, double degrees) {
    const double half = degrees * kDegree / 2, s = std::sin(half);
    return {axis.x * s, axis.y * s, axis.z * s, std::cos(half)};
}
// The quaternion of a pose, made exactly one long. False: it isn't one.
inline bool turn_of(const float q[4], Turn* out) {
    const double norm = double(q[0]) * q[0] + double(q[1]) * q[1] + double(q[2]) * q[2] + double(q[3]) * q[3];
    if (!std::isfinite(norm) || std::abs(norm - 1) > 0.02) return false;
    const double n = 1 / std::sqrt(norm);
    *out = {q[0] * n, q[1] * n, q[2] * n, q[3] * n};
    return true;
}
inline void put(const Turn& q, float out[4]) {
    const double n = 1 / std::sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
    out[0] = float(q.x * n), out[1] = float(q.y * n), out[2] = float(q.z * n), out[3] = float(q.w * n);
}
inline double degrees_between(const Turn& a, const Turn& b) {
    return 2 * std::acos(std::min(1.0, std::abs(a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w))) / kDegree;
}
inline double wrapped(double degrees) { return std::remainder(degrees, 360.0); }

// How something stands in the air (x east, y up, z north; its own z is ahead, x to the right), in degrees.
struct Attitude {
    double heading = 0;  // to the right from north
    double nose = 0;     // up
    double bank = 0;     // over to the right
    double level = 0;    // how long its forward is seen from above: at 0 a heading and a bank say nothing
    Vec right{1, 0, 0};  // level, to the right of its heading
};
inline Attitude attitude(const Turn& q) {
    Attitude a;
    const Vec f = rotate(q, {0, 0, 1}), r = rotate(q, {1, 0, 0});
    a.level = std::sqrt(f.x * f.x + f.z * f.z);
    a.nose = std::asin(std::clamp(f.y, -1.0, 1.0)) / kDegree;
    if (a.level < 1e-6) return a;
    a.heading = std::atan2(f.x, f.z) / kDegree;
    a.right = {f.z / a.level, 0, -f.x / a.level};
    const Vec up{f.y * a.right.z, f.z * a.right.x - f.x * a.right.z, -f.y * a.right.x};  // f x right
    a.bank = std::atan2(-(r.x * up.x + r.y * up.y + r.z * up.z), r.x * a.right.x + r.z * a.right.z) / kDegree;
    return a;
}

// Degrees added to an attitude.
struct Added {
    double bank = 0, nose = 0, turn = 0;
};
inline Turn leaned(const Turn& q, const Attitude& a, const Added& by) {
    return mul(about({0, 1, 0}, by.turn), mul(about(a.right, -by.nose), mul(q, about({0, 0, 1}, -by.bank))));
}

// ---- easing ----

// One exact step of a critically damped spring toward `to`: 95 % of the way in `seconds`, starts and ends softly.
struct Eased {
    double now = 0, speed = 0;
    void go(double to, double dt, double seconds, double fastest = 1e9) {
        const double before = now;
        if (!(seconds > 0)) {
            now = to, speed = 0;
            return;
        }
        const double w = 4.744 / seconds, off = now - to, b = speed + w * off, e = std::exp(-w * dt);
        now = to + (off + b * dt) * e;
        speed = (b - w * (off + b * dt)) * e;
        if (std::abs(now - before) > fastest * dt) {
            const double way = std::copysign(1.0, now - before);
            now = before + way * fastest * dt;
            speed = way * std::min(fastest, w * std::abs(to - now));  // no faster than it can stop: it never swings past `to`
        }
    }
    void set(double to) { now = to, speed = 0; }
};

inline double clamp01(double v) { return std::clamp(v, 0.0, 1.0); }
// As much of `change` as leads toward what is still missing.
inline double toward(double change, double missing) {
    if (!(change * missing > 0)) return 0;
    return std::copysign(std::min(std::abs(change), std::abs(missing)), change);
}
// `added` on top of `drawn` never leads past -least..most. It never pulls back what the server itself draws further out.
inline double within(double added, double drawn, double least, double most) {
    if (added > 0) return std::min(added, std::max(0.0, most - drawn));
    return std::max(added, std::min(0.0, -least - drawn));
}

// ---- the rider's own input ----

struct Input {
    bool known = false;
    double side = 0;    // the stick: -1 left, 1 right
    double yaw = 0;     // where the view goes, degrees
    double pitch = 0;   // how far up
};

// `stick` and the view's quaternion as the game's ClientPlayerInput has them: the record the server gets too.
inline Input input_of(const float stick[2], const float view[4]) {
    Input in;
    Turn q;
    if (!std::isfinite(stick[0]) || !std::isfinite(stick[1]) || !turn_of(view, &q)) return in;
    const Vec f = rotate(q, {0, 0, 1});
    if (f.x * f.x + f.z * f.z < 1e-6) return in;
    constexpr double kStill = 0.1;  // a stick that rests is seldom exactly 0
    in.side = std::abs(stick[0]) <= kStill ? 0 : std::clamp(double(stick[0]), -1.0, 1.0);
    in.yaw = std::atan2(f.x, f.z) / kDegree;
    in.pitch = std::asin(std::clamp(f.y, -1.0, 1.0)) / kDegree;
    in.known = true;
    return in;
}

// ---- the lead of one mount ----

// What one lead looked like on this screen, for the log.
struct Seen {
    uint32_t frames = 0;
    double seconds = 0, bank = 0, nose = 0, turn = 0;  // the most it added, degrees
    double step = 0;                                    // the most it changed from one frame to the next, degrees
    double delay = 0;                                   // the last one, seconds
};

class Lead {
public:
    static constexpr double kLongestDelay = 0.6;   // no history is kept beyond that
    static constexpr double kLeastEase = 0.1;      // a mod may ask for less: a change is never a jump
    static constexpr double kSoft = 0.06;          // the last easing over everything
    static constexpr double kFastest = 220;        // degrees a second: what is added never changes faster
    static constexpr double kGone = 0.5;           // seconds without a row: what comes then under this number may be another creature
    static constexpr double kLeapMetres = 8, kLeapSpeed = 250;    // a place further away than anything flies
    static constexpr double kFlipDegrees = 60, kFlipSpeed = 1500;  // a turn no barrel roll makes

    void hint(const Hint& h) { hint_ = h; }
    const Hint& hint() const { return hint_; }

    // One frame. `sent`: where the game draws the mount. `on`: the hint counts now; if not, what is left is eased out.
    // `delay`: seconds an answer takes. The answer is what is added; *out is where the mount is drawn.
    // A row the game didn't write anew still has the pose drawn last: the lead never goes on top of itself.
    Added draw(const Pose& row, const Input& in, bool on, double delay, double now, Pose* out) {
        const Pose sent = begun_ && std::memcmp(&row, &drawn_, sizeof row) == 0 ? sent_ : row;
        *out = sent;
        Turn q;
        if (!turn_of(sent.turn, &q)) {
            forget();
            sent_ = drawn_ = sent;
            return {};
        }
        const Attitude a = attitude(q);
        const double dt = begun_ ? std::max(0.0, now - at_) : 0;
        if (begun_ && (dt > kGone || leapt(sent, q, dt))) forget();
        on = on && in.known;

        const double level = clamp01((a.level - 0.1) / 0.3);  // near the vertical a bank and a heading mean nothing
        if (begun_ && dt > 0) {
            const double share = 1 - std::exp(-dt / 0.1);
            rate_ += (wrapped(a.heading - heading_) / dt * std::min(level, level_) - rate_) * share;
            delay_ += (std::clamp(delay, 0.0, kLongestDelay) - delay_) * (1 - std::exp(-dt / 0.5));
        } else if (!begun_) {
            delay_ = std::clamp(delay, 0.0, kLongestDelay);
        }
        heading_ = a.heading, level_ = level;

        // What the rider asks the flight for. The server's heading has turned on for one answer by now. That only ever takes
        // away from what the view asks: a turn that ends slows down on the way, and must not be led over to the other side.
        if (in.known) {
            double off = wrapped(in.yaw - a.heading);
            if (off * rate_ > 0) off = std::copysign(std::max(0.0, std::abs(off) - std::abs(rate_ * delay_)), off);
            const double view = std::clamp(off / std::max(1e-6, double(hint_.view_for_full_bank)), -1.0, 1.0);
            asked_bank_ = (in.side + (1 - std::abs(in.side)) * view) * hint_.most_bank;
            asked_nose_ = std::clamp(in.pitch, -double(hint_.most_dive), double(hint_.most_climb));
        }
        const double ease = std::max(kLeastEase, double(hint_.ease));
        const double limits[6] = {hint_.most_bank, hint_.most_climb, hint_.most_dive, hint_.pivot[0], hint_.pivot[1], hint_.pivot[2]};
        if (!begun_) {
            bank_.set(asked_bank_), nose_.set(asked_nose_);
            reach_[0].set(asked_bank_), reach_[1].set(asked_nose_);
            for (size_t i = 0; i < 6; ++i) limits_[i].set(limits[i]);
        }
        for (size_t i = 0; i < 6; ++i) limits_[i].go(limits[i], dt, ease);
        reach_[0].go(asked_bank_, dt, kLeastEase, kFastest);
        reach_[1].go(asked_nose_, dt, kLeastEase, kFastest);
        bank_.go(asked_bank_, dt, hint_.answer);
        nose_.go(asked_nose_, dt, hint_.answer);
        keep(now);
        const Past then = past(now, now - delay_);

        most_ahead_[0].go(on ? hint_.bank : 0, dt, ease);
        most_ahead_[1].go(on ? hint_.nose : 0, dt, ease);
        most_ahead_[2].go(on ? hint_.turn : 0, dt, ease);

        const double banks = toward(bank_.now - then.bank, asked_bank_ - a.bank);
        const double noses = toward(nose_.now - then.nose, asked_nose_ - a.nose);
        const double turns = hint_.most_bank > 0 ? std::clamp(2 * banks / hint_.most_bank, -1.0, 1.0) : 0;
        const auto held = [](double v, double most) { return std::clamp(v, -std::max(0.0, most), std::max(0.0, most)); };
        soft_[0].go(held(banks, most_ahead_[0].now), dt, kSoft, kFastest);
        soft_[1].go(held(noses, most_ahead_[1].now), dt, kSoft, kFastest);
        soft_[2].go(turns * std::max(0.0, most_ahead_[2].now), dt, kSoft, kFastest);

        // On its side past anything the flight does (a barrel roll) nothing is added, wherever the mod's switch is.
        const double upright = level * clamp01((130 - std::abs(a.bank)) / 30);
        // The easing trails: when the server's lean ends, what is left of it must not carry the mount over to the other side.
        const double led_bank = toward(soft_[0].now, reach_[0].now - a.bank), led_nose = toward(soft_[1].now, reach_[1].now - a.nose);
        Added by;
        by.bank = within(led_bank, a.bank, limits_[0].now, limits_[0].now) * upright;
        by.nose = within(led_nose, a.nose, limits_[2].now, limits_[1].now) * upright;
        by.turn = soft_[2].now * upright;
        begun_ = true;
        at_ = std::max(at_, now);
        sent_ = sent;
        turn_ = q;
        // Nobody sees a hundredth of a degree: the game's own pose, to the bit.
        if (std::abs(by.bank) < kNothing && std::abs(by.nose) < kNothing && std::abs(by.turn) < kNothing) {
            by = {};
        } else {
            const Turn led = leaned(q, a, by);
            const Vec pivot{limits_[3].now, limits_[4].now, limits_[5].now};
            const Vec was = rotate(q, pivot), is = rotate(led, pivot);
            const double moved[3] = {was.x - is.x, was.y - is.y, was.z - is.z};
            for (int i = 0; i < 3; ++i) out->at[i] = sent.at[i] + static_cast<int64_t>(std::llround(moved[i] * kMetre));
            put(led, out->turn);
        }
        drawn_ = *out;
        note(by, now);
        return by;
    }

    // Nothing is left to ease out: the mount is drawn as the game has it, and stays so while the hint is off.
    bool rests() const {
        for (const Eased& e : most_ahead_)
            if (std::abs(e.now) >= kNothing) return false;
        return last_.bank == 0 && last_.nose == 0 && last_.turn == 0;
    }
    double delay() const { return delay_; }
    const Added& added() const { return last_; }
    const Pose& sent() const { return sent_; }
    const Pose& drawn() const { return drawn_; }
    const Seen& seen() const { return seen_; }

private:
    static constexpr double kNothing = 0.01;
    struct Past {
        double at = 0, bank = 0, nose = 0;
    };
    static constexpr size_t kPasts = 160;        // kLongestDelay in steps of kApart, and some more
    static constexpr double kApart = 0.005;

    // Put somewhere else, it didn't fly there: nothing of before counts.
    bool leapt(const Pose& sent, const Turn& q, double dt) const {
        double away = 0;
        for (int i = 0; i < 3; ++i) {
            const double d = (double(sent.at[i]) - double(sent_.at[i])) / kMetre;
            away += d * d;
        }
        away = std::sqrt(away);
        const double flip = degrees_between(turn_, q);
        return (away > kLeapMetres && away > kLeapSpeed * dt) || (flip > kFlipDegrees && flip > kFlipSpeed * dt);
    }

    void forget() {
        begun_ = false;
        rate_ = 0;
        count_ = 0;
        for (Eased& e : most_ahead_) e.set(0);
        for (Eased& e : soft_) e.set(0);
        last_ = {};
    }

    void keep(double now) {
        if (count_ && now - pasts_[(next_ + kPasts - 1) % kPasts].at < kApart) return;
        pasts_[next_] = {now, bank_.now, nose_.now};
        next_ = (next_ + 1) % kPasts;
        count_ = std::min(count_ + 1, kPasts);
    }

    // The model as it was then; before the first frame, as it was in that one.
    Past past(double now, double then) const {
        Past after{now, bank_.now, nose_.now};
        for (size_t i = 1; i <= count_; ++i) {
            const Past& p = pasts_[(next_ + kPasts - i) % kPasts];
            if (p.at <= then) {
                const double t = after.at > p.at ? clamp01((then - p.at) / (after.at - p.at)) : 1;
                return {then, p.bank + (after.bank - p.bank) * t, p.nose + (after.nose - p.nose) * t};
            }
            after = p;
        }
        return after;
    }

    void note(const Added& by, double now) {
        if (seen_.frames++) {
            seen_.step = std::max({seen_.step, std::abs(by.bank - last_.bank), std::abs(by.nose - last_.nose), std::abs(by.turn - last_.turn)});
        } else {
            first_ = now;
        }
        seen_.seconds = now - first_;
        seen_.bank = std::max(seen_.bank, std::abs(by.bank));
        seen_.nose = std::max(seen_.nose, std::abs(by.nose));
        seen_.turn = std::max(seen_.turn, std::abs(by.turn));
        seen_.delay = delay_;
        last_ = by;
    }

    Hint hint_;
    bool begun_ = false;
    double at_ = 0, first_ = 0;
    Pose sent_{}, drawn_{};  // as the game had it, as it is on the screen
    Turn turn_;
    double heading_ = 0, level_ = 0, rate_ = 0, delay_ = 0;
    double asked_bank_ = 0, asked_nose_ = 0;
    Eased bank_, nose_;       // the model: how the flight will lean
    Eased reach_[2];          // bank, nose: what the rider asks for, without its jumps
    Eased limits_[6];         // the greatest bank, climb and dive, and the pivot
    Eased most_ahead_[3];     // bank, nose, turn: as far as it may go now
    Eased soft_[3];
    std::array<Past, kPasts> pasts_{};
    size_t next_ = 0, count_ = 0;
    Added last_;
    Seen seen_;
};

// A pose that hangs on the drawn mount (`drawn`), as it would be with the mount at `sent`: its rider without the lead.
inline Pose without(const Pose& hangs, const Pose& drawn, const Pose& sent) {
    Turn on, from, to;
    if (!turn_of(hangs.turn, &on) || !turn_of(drawn.turn, &from) || !turn_of(sent.turn, &to)) return hangs;
    const Turn undo = mul(to, back(from));
    const Vec v = rotate(undo, {double(hangs.at[0] - drawn.at[0]) / kMetre, double(hangs.at[1] - drawn.at[1]) / kMetre,
                                double(hangs.at[2] - drawn.at[2]) / kMetre});
    Pose out;
    const double moved[3] = {v.x, v.y, v.z};
    for (int i = 0; i < 3; ++i) out.at[i] = sent.at[i] + static_cast<int64_t>(std::llround(moved[i] * kMetre));
    put(mul(undo, on), out.turn);
    return out;
}

}  // namespace kw::flight_lead
