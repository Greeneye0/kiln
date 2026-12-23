// SPDX-License-Identifier: MIT
// kiln.camera's soft ways: exact steps, so that a view moves the same at any frame rate and a long frame overshoots nothing.
#ifndef KILN_CAMERA_EASE_H
#define KILN_CAMERA_EASE_H

#include <cmath>

#include "cam_math.h"

namespace kcam {

// The share of a way that is left after dt when it is done (95 %) in `seconds`: starts at once, ends softly.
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

// The same toward `to`, which may be another one in every frame.
inline void ease_to(double* x, double* speed, double to, double dt, double seconds) {
    double off = *x - to;
    settle(&off, speed, dt, seconds);
    *x = to + off;
}
inline void ease_to(Vec3* v, Vec3* speed, const Vec3& to, double dt, double seconds) {
    ease_to(&v->x, &speed->x, to.x, dt, seconds), ease_to(&v->y, &speed->y, to.y, dt, seconds), ease_to(&v->z, &speed->z, to.z, dt, seconds);
}

}  // namespace kcam
#endif
