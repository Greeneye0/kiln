// SPDX-License-Identifier: MIT
// kiln.camera's COLLISION_CLOSER: a follow camera that never stands in rock. Pure maths on the voxel field, for every frame.
//
//   1. The point the camera turns around has to be free itself, and on the target's side of every wall. With rock in
//      between (a roof right over the rider) the last free place on the way from the target to it is used, and the whole
//      camera moves with it. The same when it is free but the way from there is over at once (a low ceiling, seen from
//      above): then the nearest place with room for `least_metres`. It goes back only as far as that costs the camera no
//      room behind it.
//   2. A ball goes from there toward the place the camera should be at. Where it touches, the camera stops: it keeps its
//      direction and comes closer.
//   3. Coming closer takes `in_ms`, but a camera that would stand in rock meanwhile is out of it in the same frame.
//      Going back takes `out_ms`, starts and ends softly, and never goes past what is free.
//   4. Nearer than `least_metres` only when the place at that distance is in rock too: a pole or a thin wall right behind
//      the rider then stays between the two, a narrow tunnel does not.
//
// The state is a distance (how many metres nearer than asked), not a place: a target that moves, a view that turns and a
// profile whose distance changes go on as they are, only shorter. One that asks for less than before is not brought nearer
// for that: the camera stays as far out as it was.
#ifndef KILN_CAMERA_CLOSER_H
#define KILN_CAMERA_CLOSER_H

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <memory>

#include "cam_math.h"
#include "services/kiln_camera.h"
#include "voxel_field.h"

namespace kcam {

// The places of a ball that are asked: its middle, its surface along the axes and the diagonals, and for a large one a
// lattice inside, close enough together that half a metre of rock cannot sit between them (up to 0.9 m; a larger ball is
// asked at as many places, further apart).
class BallPoints {
public:
    void set(double radius) {
        if (radius == radius_) return;
        radius_ = radius;
        n_ = 0;
        at_[n_++] = {0, 0, 0};
        if (!(radius > 0)) return;
        const int k = radius <= 0.3 ? 1 : radius <= 0.6 ? 2 : 3;
        const double s = radius / k;
        for (int x = -k; x <= k; ++x)
            for (int y = -k; y <= k; ++y)
                for (int z = -k; z <= k; ++z)
                    if ((x || y || z) && x * x + y * y + z * z <= k * k) at_[n_++] = {x * s, y * s, z * s};
        const double d = radius / std::sqrt(3.0);
        for (int i = 0; i < 8; ++i) at_[n_++] = {i & 1 ? d : -d, i & 2 ? d : -d, i & 4 ? d : -d};
    }
    double radius() const { return radius_; }
    // The ball at p touches rock.
    bool touches(VoxelField* w, const Vec3& p) const {
        for (uint32_t i = 0; i < n_; ++i)
            if (w->solid(p + at_[i]) >= 0.5) return true;
        return false;
    }

private:
    double radius_ = -1;
    uint32_t n_ = 0;
    Vec3 at_[1 + 123 + 8];
};

// How far the ball gets from `from` (free) along the unit vector `dir`, at most `length`.
inline double free_length(VoxelField* w, const BallPoints& ball, const Vec3& from, const Vec3& dir, double length) {
    const double step = std::max(std::clamp(ball.radius() * 0.5, 0.1, 0.25), length / 256);
    double clear = 0;
    while (clear < length) {
        const double next = std::min(clear + step, length);
        if (ball.touches(w, from + dir * next)) {
            double lo = clear, hi = next;
            for (int i = 0; i < 7; ++i) {
                const double mid = (lo + hi) / 2;
                (ball.touches(w, from + dir * mid) ? hi : lo) = mid;
            }
            return lo;
        }
        clear = next;
    }
    return length;
}

// The turning point: how far the ball gets from the target toward `pivot`, all the way as a rule. So it is never in rock and
// never on the other side of a wall or a roof. The target stands on its ground, so the way begins at the first free place
// on that line; none: the nearest one straight above the target (up to 2 m). False: the target is inside rock all over.
inline bool free_pivot(VoxelField* w, const BallPoints& ball, const Vec3& pivot, const Vec3& target, Vec3* out) {
    *out = pivot;
    const Vec3 way = pivot - target;
    const double length = kcam::length(way), step = std::max(0.1, length / 64);
    const Vec3 dir = length > 1e-6 ? way * (1 / length) : Vec3{0, 1, 0};
    for (double d = 0; d < length + step; d += step) {
        const double at = std::min(d, length);
        if (ball.touches(w, target + dir * at)) continue;
        const double left = length - at, room = free_length(w, ball, target + dir * at, dir, left);
        if (room < left) *out = target + dir * (at + room);
        return true;
    }
    for (double d = step; d <= 2; d += step) {
        if (ball.touches(w, target + Vec3{0, d, 0})) continue;
        double lo = d - step, hi = d;  // lo in rock, hi free
        for (int i = 0; i < 6; ++i) {
            const double mid = (lo + hi) / 2;
            (ball.touches(w, target + Vec3{0, mid, 0}) ? lo : hi) = mid;
        }
        *out = target + Vec3{0, hi, 0};
        return true;
    }
    return false;
}

// What a Closer camera keeps from one frame to the next.
struct CloserState {
    uint32_t entity = 0;       // the target it was held for (0: nothing kept)
    int64_t ns = 0;            // when
    double held = 0;           // metres nearer than asked
    double held_speed = 0;     //   and how fast that changes on the way back (m/s)
    double reached = 0;        // metres from the turning point to the camera
    Vec3 shift;                // how far the turning point is moved out of rock
    Vec3 shift_speed;
    Vec3 arm;                  // the turning point as the profile asks for it, from the target's position
};

// The share of a way that is left after dt when it is done (95 %) in `seconds`.
inline double left_after(double dt, double seconds) { return seconds > 0 ? std::exp(-3.0 * dt / seconds) : 0.0; }

// One exact step of a critically damped spring: x goes to 0, 95 % of it in `seconds`, and starts and ends softly.
inline void settle(double* x, double* speed, double dt, double seconds) {
    if (!(seconds > 0)) {
        *x = *speed = 0;
        return;
    }
    const double w = 4.744 / seconds, b = *speed + w * *x, e = std::exp(-w * dt);
    const double next = (*x + b * dt) * e;
    *speed = (b - w * (*x + b * dt)) * e;
    *x = next;
}

struct CloserLimits {
    double in_s = 0, out_s = 0, least = 0;
};
inline CloserLimits limits_of(const KilnCameraCloser& c) { return {c.in_ms / 1000.0, c.out_ms / 1000.0, c.least_metres}; }

// Room behind the turning point: from `start` (free) along `arm` the ball gets `least` far, or can stand there at least.
// Else the nearest place on the line to the target from where it does; none: `start` stays (a wall behind the target).
inline void make_room(VoxelField* w, const BallPoints& ball, double least, const Vec3& arm, const Vec3& target, Vec3* start) {
    const double full = length(arm), reach = std::min(least, full);
    if (!(reach > 1e-6)) return;
    const Vec3 dir = arm * (1 / full);
    const auto room = [&](const Vec3& from) { return free_length(w, ball, from, dir, reach) >= reach; };
    if (!ball.touches(w, *start + dir * reach) || room(*start)) return;
    const Vec3 back = target - *start, from = *start;
    const double way = length(back), step = std::max(0.1, way / 64);
    if (!(way > 1e-6)) return;
    for (double d = step; d <= way; d += step) {
        const Vec3 at = from + back * (d / way);
        if (ball.touches(w, at)) return;  // never through rock
        if (!room(at)) continue;
        double lo = d - step, hi = d;  // lo without room, hi with it
        for (int i = 0; i < 5; ++i) {
            const double mid = (lo + hi) / 2;
            (room(from + back * (mid / way)) ? hi : lo) = mid;
        }
        *start = from + back * (hi / way);
        return;
    }
}

// The turning point may go from `pivot` + `now` to `pivot` + `next` on its way back: it is free there, and the way behind it
// gets shorter no faster than a view from above or below makes it (a ceiling that is met flat would take metres at once).
inline bool costs_no_room(VoxelField* w, const BallPoints& ball, const Vec3& pivot, const Vec3& now, const Vec3& next, const Vec3& arm) {
    if (ball.touches(w, pivot + next)) return false;
    const double full = length(arm);
    if (!(full > 1e-6)) return true;
    const Vec3 dir = arm * (1 / full);
    const double least = free_length(w, ball, pivot + now, dir, full) - (0.005 + 6 * length(next - now));
    return least <= 0 || free_length(w, ball, pivot + next, dir, full) >= least;
}

// 1. The turning point out of rock: how far the camera is moved with it, softly. `start` is the free place the ball goes
// from: the turning point as it is moved now, or on the way in, for the few frames that takes, the place it goes to.
// `arm`: from the turning point to the camera; null: a view that is on its way out, whose turning point does not go back.
// False: the target is inside rock all over (there is nothing to stay clear of; the camera goes where it was asked).
inline bool clear_pivot(VoxelField* w, const BallPoints& ball, const CloserLimits& c, const Vec3& pivot, const Vec3& target, const Vec3* arm, double dt,
                        bool fresh, CloserState* s, Vec3* start) {
    const bool found = free_pivot(w, ball, pivot, target, start);
    if (found && arm) make_room(w, ball, c.least, *arm, target, start);
    const Vec3 want = found ? *start - pivot : Vec3{};
    Vec3 next = s->shift, speed = s->shift_speed;
    const auto back = [&] {
        Vec3 d = next - want;
        settle(&d.x, &speed.x, dt, c.out_s), settle(&d.y, &speed.y, dt, c.out_s), settle(&d.z, &speed.z, dt, c.out_s);
        next = want + d;
    };
    if (fresh || length(s->shift - want) < 0.0005) {
        next = want, speed = {};
    } else if (!found) {
        back();
    } else if (length(want) > length(s->shift) || ball.touches(w, pivot + s->shift)) {
        next = want + (s->shift - want) * left_after(dt, c.in_s), speed = {};
    } else {
        if (arm) back();
        if (!arm || !costs_no_room(w, ball, pivot, s->shift, next, *arm)) next = s->shift, speed = {};
        *start = pivot + next;
    }
    s->shift = next, s->shift_speed = speed;
    return found;
}

// 2 to 4. The camera on the way from `start` (free) to `asked`: where it may be now. `opens`: a blend from a view that was not
// held clear from here (the game's own, which goes nearer to a wall than the ball, or stands behind a post) began less than
// `in_ms` ago. It starts at that view and comes closer from there; only out of rock itself it is in the same frame.
inline Vec3 clear_view(VoxelField* w, const BallPoints& ball, const CloserLimits& c, const Vec3& start, const Vec3& asked, double dt, bool fresh, bool opens,
                       CloserState* s) {
    const Vec3 way = asked - start;
    const double full = length(way);
    if (!(full > 1e-6)) {
        s->held = s->held_speed = s->reached = 0;
        return asked;
    }
    const Vec3 dir = way * (1 / full);
    const double free = free_length(w, ball, start, dir, full), least = std::min(c.least, full);
    const double clear = free < least && !ball.touches(w, start + dir * least) ? least : free;
    const double need = full - clear;
    double held = std::min(s->held, std::max(0.0, full - s->reached));
    if (fresh) {
        held = opens ? 0 : need, s->held_speed = 0;
    } else if (held < need) {
        held = need + (held - need) * left_after(dt, c.in_s), s->held_speed = 0;
        const Vec3 at = start + dir * (full - held);
        if (opens ? w->solid(at) >= 0.5 : ball.touches(w, at)) held = need;  // it would stand in rock: out of it now
    } else {
        double over = held - need;
        settle(&over, &s->held_speed, dt, c.out_s);
        held = need + std::max(over, 0.0);
        // on the way out to least_metres, behind something thin: it waits in front of that instead of going through
        if (clear > free && full - held > free && ball.touches(w, start + dir * (full - held))) held = full - free, s->held_speed = 0;
    }
    if (held < 0.0005) held = 0;
    s->held = held, s->reached = full - held;
    return start + dir * (full - held);
}

// The render path's Closer camera: the field, the ball and what the last frame that was shown left behind.
class CloserCamera {
public:
    // One frame of one request.
    struct Frame {
        bool on = false;     // this request stays clear of rock
        bool clear = false;  //   and there is a free place to start from
        bool fresh = false;  // nothing kept: no way in or out to go on with
        double dt = 0;
        CloserLimits limits;
        Vec3 pivot, start;
        CloserState state;
    };

    // Setup only: where the cells come from. Without it nothing is ever in the way.
    void set_source(VoxelSource* source) { field_ = source ? std::make_unique<VoxelField>(source) : nullptr; }
    bool here() const { return field_ != nullptr; }
    const VoxelField* field() const { return field_.get(); }
    // Once per frame, before turn(). `wanted`: a request of this frame stays clear of rock (otherwise nothing is read).
    void begin(bool wanted, uint32_t epoch, int64_t now) { there_ = wanted && field_ && field_->begin(epoch, now); }

    // The turning point of this frame, and the camera's place as the profile asks for it. The caller moves the camera by
    // state.shift. `last_shown`: the last frame drew a camera of ours. An End has neither of its own any more (both null): it
    // keeps the last turning point.
    Frame turn(const KilnCameraRequest& q, uint32_t entity, const Vec3& target, const Vec3* pivot, const Vec3* camera, bool last_shown, int64_t now) {
        Frame f;
        if (!there_ || q.profile.collision_policy != KILN_CAMERA_COLLISION_CLOSER) return f;
        const bool kept = last_shown && last_.entity == entity && now >= last_.ns;  // however long that frame took
        if (!kept && !pivot) return f;
        f.on = true, f.fresh = !kept;
        if (kept) f.state = last_, f.dt = static_cast<double>(now - last_.ns) / 1e9;
        f.limits = limits_of(q.closer);
        ball_.set(q.closer.ball_metres);
        f.pivot = pivot ? *pivot : target + last_.arm;
        f.state.entity = entity, f.state.ns = now, f.state.arm = f.pivot - target;
        const Vec3 arm = pivot && camera ? *camera - *pivot : Vec3{};
        f.clear = clear_pivot(field_.get(), ball_, f.limits, f.pivot, target, pivot && camera ? &arm : nullptr, f.dt, f.fresh, &f.state, &f.start);
        return f;
    }
    // Where the camera that is asked to be at `asked` may be in this frame; f.state.held says how much nearer that is.
    // `anew`: `asked` starts from the view that was on screen, which was held closer already. `opens`: see clear_view().
    Vec3 keep(Frame* f, const Vec3& asked, bool anew, bool opens = false) {
        if (!f->on) return asked;
        if (anew) f->state.held = f->state.held_speed = 0;
        if (f->clear) {
            // on the way in the turning point is not there yet: the way is measured where it goes to, and the camera is still
            // `rest` beside it, unless that is in rock
            const Vec3 rest = f->pivot + f->state.shift - f->start;
            const Vec3 at = clear_view(field_.get(), ball_, f->limits, f->start, asked - rest, f->dt, f->fresh, opens, &f->state);
            if (length(rest) < 1e-9) return at;
            if (!ball_.touches(field_.get(), at + rest)) return at + rest;
            f->state.shift = f->state.shift - rest;
            return at;
        }
        // inside rock all over: nothing to stay clear of, softly back to the place that was asked for
        const Vec3 way = asked - f->pivot;
        const double full = length(way);
        settle(&f->state.held, &f->state.held_speed, f->dt, f->limits.out_s);
        f->state.held = std::clamp(f->state.held, 0.0, full), f->state.reached = full - f->state.held;
        return full > 1e-6 ? asked - way * (f->state.held / full) : asked;
    }
    // The frame that was drawn (what the next one goes on from).
    void shown(const Frame& f) { last_ = f.on ? f.state : CloserState{}; }

private:
    std::unique_ptr<VoxelField> field_;
    BallPoints ball_;
    CloserState last_;
    bool there_ = false;
};

}  // namespace kcam
#endif
