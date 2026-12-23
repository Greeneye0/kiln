// SPDX-License-Identifier: MIT
// kiln.camera: what a follow camera makes of its target's own movement (KilnCameraMotion): it falls back and opens with the
// speed, and the point it turns around runs ahead along the flight. Pure maths, for every frame.
//
// The speed is measured where the camera is computed: from the places the client draws the target at, so it is that of any
// target (a creature a server moves, a player, a physics body) and needs nothing from the server. Those places come in
// unequal steps (the network's, the frames'); the velocity is what is left of them after kVelocitySeconds, and everything
// made of it has the profile's own ease on top.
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

struct MotionState {
    uint32_t entity = 0;  // the target (0: nothing kept)
    int64_t ns = 0;       // the frame
    int64_t at_ns = 0;    // when the target was at `at`, turned like `rotation`
    Vec3 at;
    Quat rotation;
    Vec3 velocity;        // m/s, smoothed
    bool leapt = false;   // the last place was one too far
    double metres = 0, metres_speed = 0;    // BY SPEED: distance added now
    double degrees = 0, degrees_speed = 0;  //   and view added
    Vec3 lead, lead_speed;                  // LEAD: how far the turning point is ahead
};

// The target's next place, and how it stands there. What counts is how `local` moves, the point of the target its profile
// turns around (offset_local): a body that rolls about its middle swings its feet round, and flies straight all the same.
inline void watch(MotionState* s, const Vec3& at, const Quat& rotation, int64_t at_ns, const Vec3& local = {}) {
    if (at_ns == s->at_ns) return;  // the same copy again
    const double dt = static_cast<double>(at_ns - s->at_ns) / 1e9;
    const Vec3 moved = at + rotate(rotation, local) - (s->at + rotate(s->rotation, local));
    s->at = at, s->rotation = rotation, s->at_ns = at_ns;
    if (!(dt > 0)) return;
    if (length(moved - s->velocity * dt) > kLeapMetres && (length(moved) > kLeapSpeed * dt || !s->leapt)) {
        s->leapt = true;
        return;
    }
    s->leapt = false;
    s->velocity = s->velocity + (moved * (1 / dt) - s->velocity) * (1 - std::exp(-dt / kVelocitySeconds));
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
    return out;
}

inline Vec3 at_most(const Vec3& v, double metres) {
    const double l = length(v);
    return l > metres ? v * (metres / l) : v;
}

// What the camera adds in this frame. `fresh`: nothing is known of the target yet (its speed counts as 0).
inline void follow_motion(MotionState* s, const KilnCameraMotion& m, double dt, bool fresh) {
    const KilnCameraSpeedRow row = row_at(m, length(s->velocity));
    const Vec3 lead = at_most(s->velocity * static_cast<double>(m.lead_seconds), m.lead_most_metres);
    if (fresh) {
        s->metres = row.metres, s->degrees = row.degrees, s->lead = lead;
        s->metres_speed = s->degrees_speed = 0, s->lead_speed = {};
        return;
    }
    const double by = m.speed_ease_ms / 1000.0, ahead = m.lead_ease_ms / 1000.0;
    ease_to(&s->metres, &s->metres_speed, row.metres, dt, by);
    ease_to(&s->degrees, &s->degrees_speed, row.degrees, dt, by);
    ease_to(&s->lead, &s->lead_speed, lead, dt, ahead);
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
        if (!kept) s.entity = t.entity, s.at = at, s.rotation = rotation, s.at_ns = t.ns;
        const double dt = kept ? static_cast<double>(now - s.ns) / 1e9 : 0;
        s.ns = now;
        if (kept) watch(&s, at, rotation, t.ns, {local[0], local[1], local[2]});
        follow_motion(&s, q.motion, dt, !kept);
        return s;
    }
    // The frame that was drawn (what the next one goes on from).
    void shown(const MotionState& s) { last_ = s; }

private:
    MotionState last_;
};

}  // namespace kcam
#endif
