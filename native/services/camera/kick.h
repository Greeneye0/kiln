// SPDX-License-Identifier: MIT
// kiln.camera's kicks (KilnCameraKick): short pushes of the view that are over by themselves. A kick belongs to a lease, not
// to one of its requests: an update leaves it running, and it changes neither the lease nor its clock. Its place at a time
// comes from when it began, so a frame that is late, or not drawn, changes nothing. Pure maths.
#ifndef KILN_CAMERA_KICK_H
#define KILN_CAMERA_KICK_H

#include <cmath>
#include <cstdint>

#include "cam_math.h"
#include "services/kiln_camera.h"

namespace kcam {

struct Kick {
    KilnCameraLease lease = 0;
    int64_t start_ns = 0, rise_ns = 0, fall_ns = 0;
    Vec3 metres;  // the camera's axes

    bool over(int64_t now) const { return now - start_ns >= rise_ns + fall_ns; }
    // How much of it is in the view at `now`: up softly, and softly back.
    double part(int64_t now) const {
        const int64_t t = now - start_ns;
        if (t < 0 || over(now)) return 0;
        return t < rise_ns ? smoothstep(static_cast<double>(t) / rise_ns) : 1 - smoothstep(static_cast<double>(t - rise_ns) / fall_ns);
    }
};

// Finite, not beyond the world, and some time to be seen in.
inline bool valid_kick(const KilnCameraKick* k) {
    if (!k || k->size < sizeof(KilnCameraKick)) return false;
    for (float v : k->metres)
        if (!std::isfinite(v) || std::fabs(v) > kMaxWorldMetres) return false;
    const uint64_t all = static_cast<uint64_t>(k->rise_ms) + k->fall_ms;
    return all >= 1 && all <= KILN_CAMERA_MAX_DURATION_MS;
}

struct Kicks {
    uint32_t n = 0;
    Kick at[KILN_CAMERA_MAX_KICKS];

    // Forgets the kicks of every lease but these two (0: none): those have no view any more.
    void only(KilnCameraLease a, KilnCameraLease b) {
        uint32_t left = 0;
        for (uint32_t i = 0; i < n; ++i)
            if (at[i].lease == a || at[i].lease == b) at[left++] = at[i];
        n = left;
    }
    // False: too many run already.
    bool add(KilnCameraLease lease, const KilnCameraKick& k, int64_t now) {
        uint32_t left = 0;
        for (uint32_t i = 0; i < n; ++i)
            if (!at[i].over(now)) at[left++] = at[i];
        n = left;
        if (n == KILN_CAMERA_MAX_KICKS) return false;
        at[n++] = Kick{lease, now, static_cast<int64_t>(k.rise_ms) * 1'000'000, static_cast<int64_t>(k.fall_ms) * 1'000'000, {k.metres[0], k.metres[1], k.metres[2]}};
        return true;
    }
    // What a lease's kicks add at `now`. `running`: one of them is not over yet.
    Vec3 offset(KilnCameraLease lease, int64_t now, bool* running) const {
        Vec3 sum;
        *running = false;
        for (uint32_t i = 0; i < n; ++i) {
            if (at[i].lease != lease || at[i].over(now)) continue;
            *running = true;
            sum = sum + at[i].metres * at[i].part(now);
        }
        return sum;
    }
};

}  // namespace kcam
#endif
