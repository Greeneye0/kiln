// SPDX-License-Identifier: MIT
// kiln.camera: what a follow camera makes of its target's own movement (KilnCameraMotion, KilnCameraTilt): it falls back,
// opens and trembles with the speed, the point it turns around runs ahead along the flight, and the picture leans into a
// turn. Pure maths, for every frame.
//
// The speed is measured where the camera is computed: from the places the client draws the target at, so it is that of any
// target (a creature a server moves, a player, a physics body) and needs nothing from the server. Those places come in
// unequal steps (the network's, the frames'); the velocity is what is left of them after kVelocitySeconds, and everything
// made of it has the profile's own ease on top.
//
// The turn is that of the heading alone (the target's forward, seen from above). A roll leaves the forward where it is and
// so never leans the picture; in a loop the forward goes through the vertical, where a heading says nothing: there it counts
// less and less (kSteep), and a heading that is somewhere else in the next frame (kTurnedAway, kTurnSpeed) did not turn there.
//
// A target that is put somewhere else did not fly there. A place that is further away than the flight so far explains
// (kLeapMetres) and faster than anything flies (kLeapSpeed), or the first one of its kind, moves the camera along and
// changes no speed: the view does not swing.
#ifndef KILN_CAMERA_MOTION_H
#define KILN_CAMERA_MOTION_H

#include <algorithm>
#include <cmath>
#include <cstdint>

#include "cam_math.h"
#include "ease.h"
#include "sampler.h"
#include "services/kiln_camera.h"

namespace kcam {

constexpr double kVelocitySeconds = 0.1;              // the time a change of the target's speed needs to show (63 % of it)
constexpr double kLeapMetres = 2, kLeapSpeed = 250;   // m/s: five times a full dive
constexpr double kSteep = 0.1, kLevel = 0.4;          // the forward's level part: below the first a heading says nothing, above
                                                      // the second (66 degrees up or down) everything
constexpr double kTurnedAway = 90, kTurnSpeed = 1000; // degrees in one step, degrees a second
constexpr double kTrembleSecond = 1.618033988749895;  // the second wave's speed: never in step with the first again

struct MotionState {
    uint32_t entity = 0;  // the target (0: nothing kept)
    int64_t ns = 0;       // the frame
    int64_t at_ns = 0;    // when the target was at `at`, turned like `rotation`
    Vec3 at;
    Quat rotation;
    Vec3 velocity;        // m/s, smoothed
    bool leapt = false;   // the last place was one too far
    double yaw = 0;       // the heading, radians, and
    double level = 0;     //   how long the forward is seen from above (0: straight up or down)
    double turn = 0;      // degrees a second, smoothed
    double metres = 0, metres_speed = 0;    // BY SPEED: distance added now
    double degrees = 0, degrees_speed = 0;  //   and view added
    Vec3 lead, lead_speed;                  // LEAD: how far the turning point is ahead
    double tilt = 0, tilt_speed = 0;        // TILT: how far the picture leans (degrees, the turn's sign)
    double lean = 0;                        //   what of it the last picture showed (leaned())
    double rest = 0, rest_speed = 0;        //   and what is left of a lean the heading turned away from at once
    bool swung = false;                     //   it did that in this frame
    double tremble = 0, tremble_speed = 0;  // the tremble's size (metres)
    double phase = 0;                       //   and how far its waves are (radians)
};

inline void look(const Quat& target, double* yaw, double* level) {
    const Vec3 f = rotate(target, {0, 0, 1});
    *level = std::sqrt(f.x * f.x + f.z * f.z);
    if (*level > 1e-9) *yaw = std::atan2(f.x, f.z);
}

// The target's next place, and how it stands there. What counts is how `local` moves, the point of the target its profile
// turns around (offset_local): a body that rolls about its middle swings its feet round, and flies straight all the same.
inline void watch(MotionState* s, const Vec3& at, const Quat& rotation, int64_t at_ns, const Vec3& local = {}) {
    s->swung = false;
    if (at_ns == s->at_ns) return;  // the same copy again
    const double dt = static_cast<double>(at_ns - s->at_ns) / 1e9;
    const Vec3 moved = at + rotate(rotation, local) - (s->at + rotate(s->rotation, local));
    const double yaw = s->yaw, level = s->level;
    look(rotation, &s->yaw, &s->level);
    s->at = at, s->rotation = rotation, s->at_ns = at_ns;
    if (!(dt > 0)) return;
    const double turned = std::remainder(s->yaw - yaw, 2 * kPi) * (180 / kPi);
    s->swung = std::fabs(turned) > kTurnedAway || std::fabs(turned) > kTurnSpeed * dt;
    if (length(moved - s->velocity * dt) > kLeapMetres && (length(moved) > kLeapSpeed * dt || !s->leapt)) {
        s->leapt = true;
        return;
    }
    s->leapt = false;
    const double share = 1 - std::exp(-dt / kVelocitySeconds);
    s->velocity = s->velocity + (moved * (1 / dt) - s->velocity) * share;
    if (s->swung) return;
    const double counts = clamp01((std::min(level, s->level) - kSteep) / (kLevel - kSteep));
    s->turn += (turned / dt * counts - s->turn) * share;
}

// The rows at `speed`: straight lines between them, the first one below them and the last one above.
inline KilnCameraSpeedRow row_at(const KilnCameraMotion& m, double speed) {
    KilnCameraSpeedRow out{};
    const uint32_t n = std::min(m.speed_row_count, KILN_CAMERA_MAX_SPEED_ROWS);
    if (!n) return out;
    uint32_t i = 0;
    while (i < n && speed >= static_cast<double>(m.speed_rows[i].speed)) ++i;
    if (!i || i == n) return m.speed_rows[i ? n - 1 : 0];
    const KilnCameraSpeedRow &a = m.speed_rows[i - 1], &b = m.speed_rows[i];
    const double t = (speed - a.speed) / (static_cast<double>(b.speed) - a.speed);
    out.speed = static_cast<float>(speed);
    out.metres = static_cast<float>(a.metres + (b.metres - static_cast<double>(a.metres)) * t);
    out.degrees = static_cast<float>(a.degrees + (b.degrees - static_cast<double>(a.degrees)) * t);
    out.tremble_metres = static_cast<float>(a.tremble_metres + (b.tremble_metres - static_cast<double>(a.tremble_metres)) * t);
    return out;
}

inline Vec3 at_most(const Vec3& v, double metres) {
    const double l = length(v);
    return l > metres ? v * (metres / l) : v;
}

// What the camera adds in this frame. `fresh`: nothing is known of the target yet (its speed and its turn count as 0).
inline void follow_motion(MotionState* s, const KilnCameraMotion& m, const KilnCameraTilt& t, double dt, bool fresh) {
    const KilnCameraSpeedRow row = row_at(m, length(s->velocity));
    const Vec3 lead = at_most(s->velocity * static_cast<double>(m.lead_seconds), m.lead_most_metres);
    const double most = t.most_degrees, tilt = std::clamp(s->turn * t.degrees_per_turn_rate, -most, most);
    if (fresh) {
        s->metres = row.metres, s->degrees = row.degrees, s->tremble = row.tremble_metres, s->lead = lead, s->tilt = tilt;
        s->metres_speed = s->degrees_speed = s->tremble_speed = s->tilt_speed = 0, s->lead_speed = {};
        return;
    }
    const double by = m.speed_ease_ms / 1000.0, ahead = m.lead_ease_ms / 1000.0;
    ease_to(&s->metres, &s->metres_speed, row.metres, dt, by);
    ease_to(&s->degrees, &s->degrees_speed, row.degrees, dt, by);
    ease_to(&s->tremble, &s->tremble_speed, row.tremble_metres, dt, by);
    ease_to(&s->lead, &s->lead_speed, lead, dt, ahead);
    ease_to(&s->tilt, &s->tilt_speed, tilt, dt, t.ease_ms / 1000.0);
    settle(&s->rest, &s->rest_speed, dt, t.ease_ms / 1000.0);
    if (!(most > 0)) s->swung = false;  // no lean to keep
    s->phase += 2 * kPi * m.tremble_hz * dt;
}

// The tremble in the camera's axes: two waves on each axis that never meet the same way twice. Never longer than its size.
inline Vec3 tremble_offset(const MotionState& s) {
    const double a = std::max(0.0, s.tremble) / std::sqrt(3.0);
    const auto wave = [&](double p) { return a * (0.6 * std::sin(s.phase + p) + 0.4 * std::sin(s.phase * kTrembleSecond + 2.4 * p)); };
    return {wave(0), wave(2.1), wave(4.2)};
}

// The picture at `q` leaned by the tilt: the camera's upper edge goes to the inside of the turn. The view's direction stays.
inline Quat leaned(const Quat& q, MotionState* s) {
    // seen along the heading all of it, from the side nothing, from the front the other way round
    const Vec3 right = rotate(q, {1, 0, 0});
    const double now = s->tilt * (right.x * std::cos(s->yaw) - right.z * std::sin(s->yaw));
    // a heading that is another one at once (over the top of a loop, set down): the picture stays, and goes on softly
    if (s->swung) s->rest = s->lean - now, s->rest_speed = 0;
    s->lean = now + s->rest;
    if (s->lean == 0) return q;
    const double half = -s->lean * (kPi / 360);
    return normalize(mul(q, Quat{0, 0, std::sin(half), std::cos(half)}));
}

// The render path's: what the last frame that was shown left behind.
class MotionCamera {
public:
    // One frame of one request, for its target's copy `t`. `last_shown`: the last frame drew a camera of ours.
    MotionState follow(const KilnCameraRequest& q, const Sample& t, bool last_shown, int64_t now) const {
        const bool kept = last_shown && last_.entity == t.entity && now >= last_.ns;  // however long that frame took
        MotionState s = kept ? last_ : MotionState{};
        const Vec3 at{t.position[0], t.position[1], t.position[2]};
        const Quat rotation{t.rotation[0], t.rotation[1], t.rotation[2], t.rotation[3]};
        const float* local = q.profile.offset_local;
        if (!kept) s.entity = t.entity, s.at = at, s.rotation = rotation, s.at_ns = t.ns, look(rotation, &s.yaw, &s.level);
        const double dt = kept ? static_cast<double>(now - s.ns) / 1e9 : 0;
        s.ns = now;
        if (kept) watch(&s, at, rotation, t.ns, {local[0], local[1], local[2]});
        follow_motion(&s, q.motion, q.tilt, dt, !kept);
        return s;
    }
    // The frame that was drawn (what the next one goes on from).
    void shown(const MotionState& s) { last_ = s; }

private:
    MotionState last_;
};

}  // namespace kcam
#endif
