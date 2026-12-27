// SPDX-License-Identifier: MIT
// Host test of the steered glider's math (glide_steer_math.h): native/services/rules/test-glide-math.sh builds and runs it.
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <vector>

#include "glide_steer_math.h"

using namespace kiln_glide;

namespace {

int g_fail = 0, g_pass = 0;

void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    (ok ? g_pass : g_fail)++;
}

constexpr float kD = 3.14159265358979f / 180.0f;
constexpr float kNaN = std::numeric_limits<float>::quiet_NaN();
constexpr float kInf = std::numeric_limits<float>::infinity();
bool near(float a, float b, float eps = 1e-5f) { return std::fabs(a - b) <= eps; }

// actor_rotation's glider pitch step as disassembled (server 0x8163b-0x818ed, docs/re/rules.md 7): the target by input
// mode, clamped to 5..80 degrees nose down (+ = nose down), then at most the max step toward it; a non-positive rate
// gives a step away from the target (or none), as the game computes it.
float game_step(float pitch, float z, uint8_t mode, float rate_deg, float dt, bool impulse_up = false) {
    const float max_step = rate_deg * kD * dt;
    float target = pitch;
    if (mode == 0) target = pitch + rate_deg * kD * z * dt;
    else if (mode == 1) target = z * 90.0f * kD;
    target = impulse_up ? 5.0f * kD : (target < 5.0f * kD ? 5.0f * kD : std::min(80.0f * kD, target));
    const float diff = target - pitch;
    if (!(std::fabs(diff) > max_step)) return diff;
    if (diff == 0.0f) return 0.0f;
    return diff < 0.0f ? -max_step : max_step;
}

// One step of the game with Kiln's rule at the hook (the game adds xmm6 to the pitch afterwards).
float fly(float pitch, float z, float rate, float dt, float limit = 85.0f, uint8_t mode = 0) {
    const float g = game_step(pitch, z, mode, rate, dt);
    return pitch + steer_step(g, pitch, rate * kD * dt, z, mode, limit);
}

Params creative() {
    Params p;
    p.thrust = 15, p.max_speed = 35, p.lift = 0, p.coast = 8, p.climb = 15, p.hold_altitude = true;
    return p;
}

// A step along a glider pitched `deg` up (negative: nose down), the game's velocity `game` along the nose, v0 `start`.
Step along(float deg, float start, float game, bool sprint, float dt = 1.0f / 60.0f) {
    Step s;
    const float c = std::cos(deg * kD), sn = std::sin(deg * kD);
    s.heading[0] = 0, s.heading[1] = sn, s.heading[2] = c;
    for (int i = 0; i < 3; ++i) s.v0[i] = s.heading[i] * start, s.v[i] = s.heading[i] * game;
    s.boost = sprint;
    s.dt = dt;
    return s;
}

float dot_f(const float* v, const Step& s) { return v[0] * s.heading[0] + v[1] * s.heading[1] + v[2] * s.heading[2]; }

// ---- Kiln 0.2.0-dev.32.15's boost steps, before the boost strength: verbatim but for their names. The strength-1
// checks compare today's steer_boost and plane_step with these bit for bit.
bool steer_boost_3215(const Step& s, const Params& p, float out[3]) {
    out[0] = s.v[0], out[1] = s.v[1], out[2] = s.v[2];
    if (!finite3(s.v0) || !finite3(s.v) || !finite3(s.heading) || !(s.dt > 0.0f) || !std::isfinite(s.dt)) return false;
    const float hl = len3(s.heading);
    if (!(hl > 0.5f && hl < 2.0f)) return false;
    const float F[3] = {s.heading[0] / hl, s.heading[1] / hl, s.heading[2] / hl};
    const float dt = std::min(s.dt, kMaxStep);
    const float a0 = s.v0[0] * F[0] + s.v0[1] * F[1] + s.v0[2] * F[2];
    const float ag = s.v[0] * F[0] + s.v[1] * F[1] + s.v[2] * F[2];
    const float cap = std::isfinite(p.max_speed) ? std::clamp(p.max_speed, 0.0f, kSpeedLimit) : 0.0f;
    const float top = std::min(kSpeedLimit, std::max(cap, kDiveFactor * cap));
    float want = ag;
    if (p.coast > 0.0f && std::isfinite(p.coast) && a0 > ag) want = std::max(want, std::min(a0 - p.coast * dt, top));
    if (s.boost && p.thrust > 0.0f && std::isfinite(p.thrust) && cap > 0.0f)
        want = std::max(want, std::min(std::max(a0, ag) + p.thrust * dt, cap));
    if (!(want > ag)) return false;
    const float add = want - ag;
    float v[3] = {s.v[0] + add * F[0], s.v[1] + add * F[1], s.v[2] + add * F[2]};
    if (s.boost) v[1] = std::min(v[1], std::max(std::isfinite(p.climb) ? std::max(p.climb, 0.0f) : 0.0f, s.v[1]));
    if (!finite3(v)) return false;
    out[0] = v[0], out[1] = v[1], out[2] = v[2];
    return true;
}

Result plane_step_3215(const Step& input, const Params& p, float out[3]) {
    Step s = input;
    if (!finite3(s.v0) || !finite3(s.v) || !finite3(s.heading) || !(s.dt > 0.0f) || !std::isfinite(s.dt))
        return game_glide(s, p, out);
    s.dt = std::min(s.dt, kMaxStep);
    if (!s.boost && !(p.coast > 0.0f)) return game_glide(s, p, out);
    float hx = s.heading[0], hz = s.heading[2];
    float hl = std::sqrt(hx * hx + hz * hz);
    if (hl < 1e-3f) hx = s.view[0], hz = s.view[2], hl = std::sqrt(hx * hx + hz * hz);
    if (hl < 1e-3f || !std::isfinite(hl)) hx = s.v0[0], hz = s.v0[2], hl = std::sqrt(hx * hx + hz * hz);
    if (hl < 1e-3f || !std::isfinite(hl)) hx = 0.0f, hz = 1.0f, hl = 1.0f;
    hx /= hl, hz /= hl;
    const float sp = s.has_stick ? stick_pitch(s, 0.0f) : path_pitch(s);
    const float s0 = len3(s.v0), sg = std::sqrt(s.v[0] * s.v[0] + s.v[2] * s.v[2]);
    const float cap = std::max(0.0f, p.max_speed);
    const float dive_top = std::min(kSpeedLimit, std::max(cap, kDiveFactor * cap));
    const float settle = sp < 0.0f ? sg + (dive_top - sg) * -sp : sg;
    float a = -kGravity * sp;
    if (s.boost) a += std::max(0.0f, p.thrust);
    else if (s0 > settle) a -= p.coast;
    float speed = s0 + a * s.dt;
    if (s.boost) speed = std::min(speed, std::max(s0, cap));
    speed = std::min(speed, dive_top);
    if (!(speed > sg)) return game_glide(s, p, out);
    const float final_pitch = s.has_stick ? stick_pitch(s, p.lift, speed) : sp;
    const float c = std::sqrt(std::max(0.0f, 1.0f - final_pitch * final_pitch));
    out[0] = hx * c * speed;
    out[1] = final_pitch * speed;
    out[2] = hz * c * speed;
    if (!s.has_stick && s.boost && p.lift > 0.0f) out[1] += p.lift * s.dt;
    out[1] = std::min(out[1], std::max(0.0f, p.climb));
    if (!finite3(out)) return game_glide(s, p, out);
    const float limit = s.boost ? std::min(dive_top, std::max(s0, cap)) : dive_top;
    const float final_speed = len3(out);
    if (!std::isfinite(final_speed)) return game_glide(s, p, out);
    if (final_speed > limit) {
        const float scale = limit / final_speed;
        for (int i = 0; i < 3; ++i) out[i] *= scale;
    }
    return Result::Plane;
}

bool same3(const float* a, const float* b) { return std::memcmp(a, b, 3 * sizeof(float)) == 0; }

// Kiln.Rules' boost strength (GlideBoostRule.Strengthened): every acceleration and speed x s, the accelerations held at
// 100 m/s² and the speeds at 120 m/s first, then at x50 those.
Params strengthened(Params p, float s) {
    p.thrust = std::min(std::min(p.thrust, 100.0f) * s, 5000.0f);
    p.lift = std::min(std::min(p.lift, 100.0f) * s, 5000.0f);
    p.coast = std::min(std::min(p.coast, 100.0f) * s, 5000.0f);
    p.max_speed = std::min(std::min(p.max_speed, kSpeedLimit) * s, kBoostSpeedLimit);
    p.climb = std::min(std::min(p.climb, kSpeedLimit) * s, kBoostSpeedLimit);
    return p;
}

// The game's glide step, roughly (docs/re/rules.md 7: its thrust along the nose, quadratic drag, gravity): enough to
// fly the boost for many steps; both sides of a comparison use the same.
void game_glide_step(const float* v0, const float* nose, float dt, float out[3]) {
    for (int i = 0; i < 3; ++i) out[i] = v0[i] + nose[i] * 4.0f * dt;
    out[1] -= 9.81f * 0.3f * dt;
    const float n = len3(out), k = 1.0f - std::min(1.0f, n * 0.012f * dt);
    for (int i = 0; i < 3; ++i) out[i] *= k;
}

}  // namespace

int main() {
    const float dt = 1.0f / 60.0f, rate = 85.0f, max = rate * kD * dt;  // T1's pitchAngleSpeed, 60 steps a second

    // ---- the step rule ----
    check(near(steer_step(game_step(5 * kD, -1, 0, rate, dt), 5 * kD, max, -1, 0, 85), -max),
          "S full: from the game's 5-degree floor the nose rises at the game's own max step");
    check(near(steer_step(game_step(5 * kD, -0.5f, 0, rate, dt), 5 * kD, max, -0.5f, 0, 85), -0.5f * max),
          "S half: an analog stick raises the nose at half the max step");
    check(near(steer_step(game_step(-30 * kD, -1, 0, rate, dt), -30 * kD, max, -1, 0, 85), -max),
          "S keeps raising a nose already above level (the game would level it out)");
    check(near(-84.5f * kD + steer_step(game_step(-84.5f * kD, -1, 0, rate, dt), -84.5f * kD, max, -1, 0, 85), -85 * kD),
          "the clamp: S stops exactly at the limit (85 degrees up)");
    check(near(steer_step(game_step(-85 * kD, -1, 0, rate, dt), -85 * kD, max, -1, 0, 85), 0),
          "at the limit S holds");
    check(near(-84.5f * kD + steer_step(game_step(-84.5f * kD, -1, 0, rate, dt), -84.5f * kD, max, -1, 0, 120), -85 * kD),
          "a limit over 85 degrees is held to 85: never across vertical");
    check(near(-40 * kD + steer_step(game_step(-40 * kD, -1, 0, rate, dt), -40 * kD, max, -1, 0, 30), -40 * kD + max),
          "a nose above a lowered limit comes back toward it at the max step");
    check(near(steer_step(game_step(-30 * kD, 0, 0, rate, dt), -30 * kD, max, 0, 0, 85), 0) &&
              game_step(-30 * kD, 0, 0, rate, dt) > 0,
          "centred above 5 degrees: the game's levelling step is dropped, the climb holds");
    check(near(steer_step(game_step(3 * kD, 0, 0, rate, dt), 3 * kD, max, 0, 0, 85), 0),
          "centred just above the game's floor: no levelling either");
    check(steer_step(game_step(30 * kD, 0, 0, rate, dt), 30 * kD, max, 0, 0, 85) == game_step(30 * kD, 0, 0, rate, dt),
          "centred below 5 degrees: the game's step stands");
    {
        const float g = game_step(30 * kD, 0, 0, rate, dt, true);  // the Impulse points up: the game targets 5 degrees
        check(g < 0 && steer_step(g, 30 * kD, max, 0, 0, 85) == g, "centred: the game's nose-up step (an impulse) stands");
    }
    check(steer_step(game_step(-30 * kD, 0.05f, 0, rate, dt), -30 * kD, max, 0.05f, 0, 85) == 0.0f,
          "a stick within 0.1 of centre is centred (analog drift does not level a climb)");
    check(steer_step(game_step(-30 * kD, 1, 0, rate, dt), -30 * kD, max, 1, 0, 85) == game_step(-30 * kD, 1, 0, rate, dt),
          "W: the game's step (back through level into the dive)");
    check(steer_step(game_step(40 * kD, 1, 0, rate, dt), 40 * kD, max, 1, 0, 85) == game_step(40 * kD, 1, 0, rate, dt),
          "W in a dive: the game's step");
    // an analog stick pushed forward from a climb: the game aims at 5 degrees down, far away, and would always take its
    // full max step; Kiln bounds it by the stick's share, as S is
    check(game_step(-60 * kD, 0.11f, 0, rate, dt) == max &&
              near(steer_step(game_step(-60 * kD, 0.11f, 0, rate, dt), -60 * kD, max, 0.11f, 0, 85), 0.11f * max),
          "W 0.11 from a 60-degree climb: 0.11 of the max step, not the game's full step");
    check(near(steer_step(game_step(-60 * kD, 0.5f, 0, rate, dt), -60 * kD, max, 0.5f, 0, 85), 0.5f * max),
          "W half from a climb: half the max step");
    check(near(steer_step(game_step(-60 * kD, 0.11f, 0, rate, dt), -60 * kD, max, 0.11f, 0, 85),
               -steer_step(game_step(-60 * kD, -0.11f, 0, rate, dt), -60 * kD, max, -0.11f, 0, 85)),
          "from a climb W and S move the nose at the same rate for the same stick");
    check(steer_step(game_step(-60 * kD, 1, 0, rate, dt), -60 * kD, max, 1, 0, 85) == game_step(-60 * kD, 1, 0, rate, dt) &&
              steer_step(game_step(-60 * kD, 1.5f, 0, rate, dt), -60 * kD, max, 1.5f, 0, 85) == game_step(-60 * kD, 1.5f, 0, rate, dt),
          "W full (a keyboard) from a climb: exactly the game's step");
    check(steer_step(game_step(40 * kD, 0.5f, 0, rate, dt), 40 * kD, max, 0.5f, 0, 85) == game_step(40 * kD, 0.5f, 0, rate, dt),
          "W half in a dive: the game's step (already in proportion there)");
    check(near(steer_step(game_step(4.9f * kD, 0.5f, 0, rate, dt), 4.9f * kD, max, 0.5f, 0, 85),
               steer_step(game_step(5.1f * kD, 0.5f, 0, rate, dt), 5.1f * kD, max, 0.5f, 0, 85)),
          "W half across the game's 5 degrees: the same rate on both sides");
    check(steer_step(game_step(20 * kD, -1, 1, rate, dt), 20 * kD, max, -1, 1, 85) == game_step(20 * kD, -1, 1, rate, dt),
          "input mode 1 (pitch to an angle): the game's step");
    check(steer_step(0.01f, 20 * kD, max, -1, 2, 85) == 0.01f, "an unknown input mode: the game's step");
    {
        // the glide wrap takes its steering form (no plane path, no sink-0 hold) exactly where the pitch is steered
        bool agree = steers_mode(0);
        for (int m = 0; m < 256; ++m) {
            const auto mode = static_cast<uint8_t>(m);
            const float g = game_step(5 * kD, -1, mode, rate, dt);
            agree = agree && (m == 0 || !steers_mode(mode)) && ((steer_step(g, 5 * kD, max, -1, mode, 85) != g) == steers_mode(mode));
        }
        check(agree, "steers_mode (the glide wrap's steering form): input mode 0 only, exactly the modes steer_step steers");
    }
    check(steer_step(0.0f, -30 * kD, 0.0f, -1, 0, 85) == 0.0f, "max step 0 (another mod holds the rate at 0): the game's step");
    check(steer_step(-0.02f, -30 * kD, -0.02f, -1, 0, 85) == -0.02f && steer_step(0.02f, -30 * kD, -0.02f, 1, 0, 85) == 0.02f,
          "a negative max step (SF Unlimited Flight owns the rate): the game's step");
    check(steer_step(0.01f, kNaN, max, -1, 0, 85) == 0.01f && steer_step(0.01f, 0, kNaN, -1, 0, 85) == 0.01f &&
              steer_step(0.01f, 0, max, kNaN, 0, 85) == 0.01f && steer_step(0.01f, 0, kInf, -1, 0, 85) == 0.01f &&
              steer_step(0.01f, 0, max, -1, 0, kNaN) == 0.01f && std::isnan(steer_step(kNaN, 0, max, -1, 0, 85)),
          "a non-finite value anywhere: the game's step untouched");
    check(near(0 + steer_step(game_step(0, -1, 0, rate, dt), 0, max, -1, 0, 0), 0) &&
              near(5 * kD + steer_step(game_step(5 * kD, -1, 0, rate, dt), 5 * kD, max, -1, 0, -10), 5 * kD - max),
          "limit 0: S rises to level and no further (a negative limit counts as 0)");

    // ---- runs at 30, 60 and 90 steps a second ----
    for (const float hz : {30.0f, 60.0f, 90.0f}) {
        const float h = 1.0f / hz;
        float p = 30 * kD, top = p;
        bool monotonic = true;
        int to_limit = -1;
        for (int i = 0; i < int(3 * hz); ++i) {  // 3 s of S from a 30-degree dive
            const float n = fly(p, -1, rate, h);
            monotonic = monotonic && n <= p + 1e-7f;
            p = n;
            top = std::min(top, p);
            if (to_limit < 0 && near(p, -85 * kD, 1e-4f)) to_limit = i + 1;
        }
        char what[160];
        std::snprintf(what, sizeof what, "%.0f Hz: S climbs steadily to the limit in %.2f s and never past it (top %.3f degrees)", hz,
                      to_limit / hz, top / kD);
        check(monotonic && top >= -85 * kD - 1e-5f && to_limit > 0 && std::fabs(to_limit / hz - 115.0f / rate) < 2.0f / hz, what);
        const float held = p;
        for (int i = 0; i < int(2 * hz); ++i) p = fly(p, 0, rate, h);
        std::snprintf(what, sizeof what, "%.0f Hz: centred for 2 s holds the climb (%.3f -> %.3f degrees)", hz, held / kD, p / kD);
        check(p == held, what);
        for (int i = 0; i < int(3 * hz); ++i) p = fly(p, 1, rate, h);
        std::snprintf(what, sizeof what, "%.0f Hz: W for 3 s goes back through level into the game's dive (%.3f degrees)", hz, p / kD);
        check(near(p, 80 * kD, 1e-4f), what);
        float q = 5 * kD;
        for (int i = 0; i < int(4 * hz); ++i) q = fly(q, -0.5f, rate, h);
        std::snprintf(what, sizeof what, "%.0f Hz: half S also stops at the limit (%.3f degrees)", hz, q / kD);
        check(q >= -85 * kD - 1e-5f && near(q, -85 * kD, 1e-4f), what);
    }

    // ---- an analog W from a climb, at 30, 60 and 90 steps a second ----
    for (const float hz : {30.0f, 60.0f, 90.0f}) {
        const float h = 1.0f / hz;
        float p = -60 * kD;
        bool monotonic = true;
        for (int i = 0; i < int(hz); ++i) {  // 1 s of W at half stick
            const float n = fly(p, 0.5f, rate, h);
            monotonic = monotonic && n >= p;
            p = n;
        }
        char what[160];
        std::snprintf(what, sizeof what, "%.0f Hz: W half for 1 s from 60 degrees up lowers the nose at half the rate (%.2f degrees)", hz,
                      p / kD);
        check(monotonic && near(p, (-60 + 0.5f * rate) * kD, 1e-3f), what);
    }

    // ---- GlideBoost while steering ----
    const Params p = creative();
    {
        Step s = along(20, 15, 14.9f, true);
        float out[3];
        const bool r = steer_boost(s, p, out);
        check(r && near(dot_f(out, s), 15 + 15 * dt, 1e-4f),
              "sprint: the speed along the nose rises by Thrust x dt from where the step started");
        const float side = out[0];
        check(side == 0 && near(out[1] / out[2], s.heading[1] / s.heading[2], 1e-5f), "the speed-up is along the glider's nose only");
    }
    {
        // the game's drag at speed: each step it takes 2% of the along-nose speed; sprint still reaches and holds the cap
        float v = 15;
        for (int i = 0; i < 240; ++i) {
            Step s = along(0, v, v * 0.98f, true);
            float out[3];
            steer_boost(s, p, out);
            v = dot_f(out, s);
        }
        check(near(v, 35, 1e-3f), "sprint sets the along-nose speed: it reaches and holds MaxSpeed against the game's quadratic drag");
    }
    {
        Step s = along(-40, 50, 48, true);
        float out[3];
        steer_boost(s, p, out);
        check(near(dot_f(out, s), 50 - 8 * dt, 1e-4f), "above MaxSpeed (a dive) sprint slows at most by Coast, never adds");
        s.boost = false;
        steer_boost(s, p, out);
        check(near(dot_f(out, s), 50 - 8 * dt, 1e-4f), "after letting go the glider slows at most by Coast");
        Params q = p;
        q.coast = 0;
        check(!steer_boost(s, q, out) && out[2] == s.v[2] && out[1] == s.v[1], "Coast 0: the game's drag stands");
    }
    {
        Step s = along(-60, 200, 199, false);
        float out[3];
        steer_boost(s, p, out);
        check(!steer_boost(s, p, out) && out[1] == s.v[1], "no speed is held above 2 x MaxSpeed (a long dive)");
        Step t = along(-60, 80, 60, false);
        steer_boost(t, p, out);
        check(near(dot_f(out, t), 70, 1e-4f), "a dive's coast is held at 2 x MaxSpeed at most");
    }
    {
        Step s = along(10, 20, 21, false);
        float out[3];
        check(!steer_boost(s, p, out) && out[2] == s.v[2], "the game faster than the start: the game's velocity stands");
    }
    {
        Step s = along(60, 17.5f, 17.2f, true);  // the game's own climb 14.9 m/s, sprint would make it 15.4
        float out[3];
        steer_boost(s, p, out);
        check(near(out[1], 15, 1e-4f), "sprint with the nose 60 degrees up: the climb rate is held to Climb");
        // a sustained sprint climb with the game's drag (2% a step) and gravity between steps settles at Climb
        float v0[3] = {0, 15 * 0.866f, 15 * 0.5f}, top = 0;
        for (int i = 0; i < 600; ++i) {
            Step c = along(60, 0, 0, true);
            for (int k = 0; k < 3; ++k) c.v0[k] = v0[k], c.v[k] = v0[k] * 0.98f;
            steer_boost(c, p, out);
            if (i > 300) top = std::max(top, out[1]);
            for (int k = 0; k < 3; ++k) v0[k] = out[k];
            v0[1] -= 9.81f * dt;
        }
        check(top <= 15.0f + 1e-4f && top > 14.0f, "a sustained sprint climb settles at Climb, not a runaway");
        Step t = along(60, 34, 33, true);
        t.v[1] = 20;  // the game's own climb is faster than Climb
        steer_boost(t, p, out);
        check(near(out[1], 20, 1e-4f), "Climb never cuts the game's own climb");
        Step u = along(60, 34, 33, false);
        steer_boost(u, p, out);
        check(out[1] > 15, "Climb applies while boosting only (a coasting zoom climb keeps its speed)");
    }
    {
        Step s = along(20, 15, 14.9f, true);
        Params q = p;
        q.lift = 50;
        float a[3], b[3];
        steer_boost(s, p, a);
        steer_boost(s, q, b);
        check(a[0] == b[0] && a[1] == b[1] && a[2] == b[2], "Lift is ignored while steering");
    }
    {
        Step s = along(20, 15, 14.9f, true);
        s.v0[1] = kNaN;
        float out[3];
        check(!steer_boost(s, p, out) && out[2] == s.v[2], "a non-finite start: the game's velocity");
        s = along(20, 15, 14.9f, true);
        s.heading[0] = kInf;
        check(!steer_boost(s, p, out), "a non-finite heading: the game's velocity");
        s = along(20, 15, 14.9f, true);
        s.dt = 0;
        check(!steer_boost(s, p, out), "no step time: the game's velocity");
        s = along(20, 15, 14.9f, false);
        Params none;
        check(!steer_boost(s, none, out), "no thrust and no coast: the game's velocity");
    }

    // ---- the boost strength (since 0.2.0-dev.32.17): strength 1 is today's boost, bit for bit ----
    {
        std::vector<Params> rules = {creative()};
        for (float thrust : {0.0f, 15.0f, 100.0f})
            for (float max_speed : {0.0f, 35.0f, 60.0f, 119.5f, 120.0f})
                for (float coast : {0.0f, 8.0f, 100.0f})
                    for (float climb : {0.0f, 15.0f, 120.0f}) {
                        Params q;
                        q.thrust = thrust, q.max_speed = max_speed, q.coast = coast, q.climb = climb;
                        q.lift = max_speed == 60.0f ? 10.0f : max_speed == 120.0f ? 100.0f : 0.0f;
                        q.hold_altitude = coast == 8.0f;
                        rules.push_back(q);
                    }
        long steps = 0, rules_differ = 0, steer_differ = 0, plane_differ = 0;
        for (const Params& q : rules) {
            const Params q1 = strengthened(q, 1.0f);
            if (q1.thrust != q.thrust || q1.max_speed != q.max_speed || q1.lift != q.lift || q1.coast != q.coast || q1.climb != q.climb)
                ++rules_differ;
            for (float deg = -80; deg <= 80; deg += 20)
                for (float start : {0.0f, 1e-4f, 11.0f, 35.0f, 70.0f, 120.0f, 240.0f})
                    for (float game : {0.0f, 10.5f, 35.0f, 119.0f})
                        for (float dt : {1.0f / 60.0f, 1.0f / 23.0f, 0.25f, 0.5f})
                            for (int sprint = 0; sprint < 2; ++sprint) {
                                Step s = along(deg, start, game, sprint != 0, dt);
                                s.v[1] -= 0.7f;  // the game's sink: off the nose
                                float a[3], b[3];
                                const bool ra = steer_boost(s, q1, a), rb = steer_boost_3215(s, q, b);
                                if (ra != rb || !same3(a, b)) ++steer_differ;
                                for (int stick = -2; stick <= 2; ++stick) {
                                    Step t = s;
                                    t.has_stick = stick != 2;
                                    t.stick[1] = stick * 0.5f;
                                    t.view[0] = 0.3f, t.view[1] = std::sin(deg * kD * 0.5f), t.view[2] = 0.9f;
                                    const Result pa = plane_step(t, q1, a), pb = plane_step_3215(t, q, b);
                                    if (pa != pb || !same3(a, b)) ++plane_differ;
                                    ++steps;
                                }
                            }
        }
        std::printf("     strength 1: %ld boost steps compared\n", steps);
        check(rules_differ == 0, "strength 1 leaves every boost value the rules allow as it is");
        check(steer_differ == 0, "strength 1: steer_boost is 32.15's, bit for bit, for every boost the rules allow");
        check(plane_differ == 0, "strength 1: plane_step is 32.15's, bit for bit, for every boost the rules allow");
    }
    {
        // a long steered flight at strength 1 follows 32.15's exactly, step by step
        const Params q = creative();
        float va[3] = {0, 0, 11}, vb[3] = {0, 0, 11};
        bool same = true;
        for (int i = 0; i < 1200 && same; ++i) {
            const float deg = i < 600 ? 10.0f : -30.0f;
            const float nose[3] = {0, std::sin(deg * kD), std::cos(deg * kD)};
            const bool sprint = (i / 150) % 2 == 0;
            Step sa, sb;
            std::memcpy(sa.v0, va, sizeof va), std::memcpy(sb.v0, vb, sizeof vb);
            game_glide_step(va, nose, 1.0f / 60.0f, sa.v), game_glide_step(vb, nose, 1.0f / 60.0f, sb.v);
            std::memcpy(sa.heading, nose, sizeof nose), std::memcpy(sb.heading, nose, sizeof nose);
            sa.dt = sb.dt = 1.0f / 60.0f, sa.boost = sb.boost = sprint;
            steer_boost(sa, strengthened(q, 1.0f), va);
            steer_boost_3215(sb, q, vb);
            same = same3(va, vb);
        }
        check(same, "strength 1: a 20 s steered flight (sprint on and off, climb and dive) is 32.15's, step by step");
    }

    // ---- large strengths: finite and bounded ----
    {
        std::vector<Params> big;
        for (float k : {2.0f, 10.0f, 50.0f}) big.push_back(strengthened(creative(), k));
        Params most;  // every value at its native bound
        most.thrust = 5000, most.max_speed = kBoostSpeedLimit, most.lift = 5000, most.coast = 5000, most.climb = kBoostSpeedLimit;
        big.push_back(most);
        bool finite = true, steer_bounded = true, plane_bounded = true, along_capped = true;
        long steps = 0;
        for (const Params& q : big) {
            const float top = dive_limit(q.max_speed);
            for (float deg = -85; deg <= 85; deg += 17)
                for (float start : {0.0f, 11.0f, 120.0f, 875.0f, 1749.0f, 1750.0f, 2500.0f})
                    for (float game : {0.0f, 11.0f, 300.0f, 1750.0f, 3000.0f})
                        for (float dt : {1e-4f, 1.0f / 60.0f, 1.0f / 23.0f, 0.25f, 4.0f})
                            for (int sprint = 0; sprint < 2; ++sprint) {
                                Step s = along(deg, start, game, sprint != 0, dt);
                                s.v[0] += 40.0f;  // across the nose
                                float out[3];
                                steer_boost(s, q, out);
                                finite = finite && finite3(out);
                                const float vv = len3(s.v);
                                steer_bounded = steer_bounded && len3(out) <= std::sqrt(vv * vv + top * top) * 1.0001f;
                                along_capped = along_capped && dot_f(out, s) <= std::max(dot_f(s.v, s), top) * 1.0001f + 1e-3f;
                                for (int stick = -1; stick <= 1; ++stick) {
                                    Step t = s;
                                    t.has_stick = true, t.stick[1] = static_cast<float>(stick);
                                    const Result r = plane_step(t, q, out);
                                    finite = finite && finite3(out);
                                    plane_bounded = plane_bounded &&
                                        (r == Result::Plane ? len3(out) <= kBoostSpeedLimit * 1.0001f : len3(out) <= vv * 1.0001f + 1e-3f);
                                    ++steps;
                                }
                            }
        }
        std::printf("     strengths 2-50: %ld boost steps\n", steps);
        check(finite, "strengths up to 50 and every value at its bound: every velocity is finite");
        check(along_capped, "steered: Kiln never takes the speed along the nose past the boost's top (or the game's own)");
        check(steer_bounded, "steered: the velocity stays within the game's plus the boost's top");
        check(plane_bounded, "plane path: no path speed over 1750 m/s; the game's glide otherwise");
    }
    {
        // x50 Creative's boost, held for 10 s then let go for 10 s, steered and as a plane: up to 1750 m/s and back down
        const Params q = strengthened(creative(), 50.0f);
        check(q.thrust == 750 && q.max_speed == 1750 && q.coast == 400 && q.climb == 750, "x50: 750 m/s², 1750 m/s, coast 400 m/s², climb 750 m/s");
        float v[3] = {0, 0, 11}, w[3] = {0, 0, 11};
        float steer_top = 0, plane_top = 0, steer_end = 0, plane_end = 0;
        bool finite = true;
        for (int i = 0; i < 1200; ++i) {
            const bool sprint = i < 600;
            const float nose[3] = {0, std::sin(-5 * kD), std::cos(-5 * kD)};
            Step s;
            std::memcpy(s.v0, v, sizeof v);
            game_glide_step(v, nose, 1.0f / 60.0f, s.v);
            std::memcpy(s.heading, nose, sizeof nose);
            s.dt = 1.0f / 60.0f, s.boost = sprint;
            steer_boost(s, q, v);
            Step t;
            std::memcpy(t.v0, w, sizeof w);
            game_glide_step(w, nose, 1.0f / 60.0f, t.v);
            std::memcpy(t.heading, nose, sizeof nose);
            t.dt = 1.0f / 60.0f, t.boost = sprint, t.has_stick = true;
            Params h = q;
            h.hold_altitude = true;
            plane_step(t, h, w);
            finite = finite && finite3(v) && finite3(w);
            steer_top = std::max(steer_top, len3(v)), plane_top = std::max(plane_top, len3(w));
            if (i == 599) {
                std::printf("     x50 after 10 s of sprint: steered %.1f m/s, plane %.1f m/s\n", len3(v), len3(w));
                check(len3(v) > 1700 && len3(w) > 1700, "x50: 10 s of sprint reach about 1750 m/s");
            }
        }
        steer_end = len3(v), plane_end = len3(w);
        std::printf("     x50 top: steered %.1f m/s, plane %.1f m/s; 10 s after letting go: %.1f, %.1f m/s\n", steer_top, plane_top,
                    steer_end, plane_end);
        check(finite && steer_top <= 1750.01f && plane_top <= 1750.01f, "x50: never faster than 1750 m/s, always finite");
        check(steer_end < 60 && plane_end < 60, "x50: letting go coasts back to a plain glide within 10 s");
    }
    {
        // the pull-up factor (GlideSteerRule.PullUpFactor): only the step that raises the nose, never past the limit
        const float rate = 70 * kD, dt = 1.0f / 60.0f, max = rate * dt;
        const float g = game_step(5 * kD, -1, 0, rate, dt);
        check(near(steer_step(g, 5 * kD, max, -1, 0, 85, 2), -2 * max), "pull-up x2: S raises the nose twice as fast");
        check(near(steer_step(g, 5 * kD, max, -0.5f, 0, 85, 2), -max), "pull-up x2: half a stick is half of it");
        check(near(-84.5f * kD + steer_step(game_step(-84.5f * kD, -1, 0, rate, dt), -84.5f * kD, max, -1, 0, 85, 10), -85 * kD),
              "pull-up x10: never past the limit");
        bool same = true;
        for (const float z : {0.0f, 1.0f, 0.5f, -0.05f})
            for (const float pitch : {-40 * kD, 5 * kD, 30 * kD}) {
                const float base = game_step(pitch, z, 0, rate, dt);
                if (steer_step(base, pitch, max, z, 0, 85, 5) != steer_step(base, pitch, max, z, 0, 85)) same = false;
            }
        check(same, "pull-up: a centred stick and a dive are as before");
        for (const float bad : {NAN, INFINITY, -INFINITY})
            if (steer_step(g, 5 * kD, max, -1, 0, 85, bad) != steer_step(g, 5 * kD, max, -1, 0, 85)) same = false;
        check(same, "pull-up: what is no number is the game's rate");
        bool held = true;
        for (const float pitch : {-40 * kD, 5 * kD, 30 * kD})
            for (const float z : {-1.0f, -0.5f})
                if (steer_step(game_step(pitch, z, 0, rate, dt), pitch, max, z, 0, 85, 0) != 0.0f) held = false;
        check(held, "pull-up 0: S neither raises the nose nor lets it sink");
        check(near(steer_step(game_step(-50 * kD, -1, 0, rate, dt), -50 * kD, max, -1, 0, 30, 0), max),
              "pull-up 0: a nose above a lowered limit still comes back to it");
        check(near(steer_step(g, 5 * kD, max, -1, 0, 85, -1), max) && near(steer_step(g, 5 * kD, max, -0.5f, 0, 85, -2), max),
              "pull-up below 0: S lowers the nose, by the stick's share");
        check(near(79.5f * kD + steer_step(game_step(79.5f * kD, -1, 0, rate, dt), 79.5f * kD, max, -1, 0, 85, -1e30f), 80 * kD) &&
                  steer_step(game_step(82 * kD, -1, 0, rate, dt), 82 * kD, max, -1, 0, 85, -1) == 0.0f,
              "pull-up below 0: never past the game's own lowest pitch");
        check(steer_step(g, 5 * kD, max, -1, 1, 85, 3) == g, "pull-up: another input mode keeps the game's step");
    }
    {
        // GlideTurn uses Air Time's TurnMultiplier range, not the boost's dead zone.
        check(!glide_back_held(0.0f, 0) && !glide_back_held(1.0f, 0) && !glide_back_held(-0.24f, 0),
              "glide_back_held: centred, forward, and -0.24 (at threshold) are off");
        check(glide_back_held(std::nextafter(-0.24f, -1.0f), 0) && glide_back_held(-1.01f, 0) &&
                  !glide_back_held(std::nextafter(-1.01f, -2.0f), 0),
              "glide_back_held: the Back range starts at -1.01 and ends just before -0.24");
        check(!glide_back_held(-1.0f, 1) && !glide_back_held(-1.0f, 2),
              "glide_back_held: target pitch and unknown input modes are off");
        check(!glide_back_held(kNaN, 0) && !glide_back_held(-kInf, 0) && !glide_back_held(kInf, 0),
              "glide_back_held: non-finite stick is off");
        float out = 0.0f;
        check(!glide_turn_factor(false, 2.0f, false, 3.0f, -1.0f, 0, &out), "turn factor: neither set -> unchanged");
        check(glide_turn_factor(true, 2.0f, false, 0.0f, 0.0f, 0, &out) && out == 2.0f,
              "turn factor: plain Factor alone");
        check(glide_turn_factor(true, 2.0f, false, 0.0f, -1.0f, 0, &out) && out == 2.0f,
              "turn factor: Back held with FactorWhileBack unset -> Factor counts");
        check(!glide_turn_factor(false, 0.0f, true, 3.0f, -0.24f, 0, &out),
              "turn factor: FactorWhileBack alone at -0.24 -> unchanged");
        check(glide_turn_factor(false, 0.0f, true, 3.0f, -0.25f, 0, &out) && out == 3.0f,
              "turn factor: FactorWhileBack alone at -0.25 -> back factor");
        check(glide_turn_factor(true, 2.0f, true, 4.0f, 0.0f, 0, &out) && out == 2.0f,
              "turn factor: both set, Back released -> Factor");
        check(glide_turn_factor(true, 2.0f, true, 4.0f, -1.0f, 0, &out) && out == 4.0f,
              "turn factor: both set, Back held -> FactorWhileBack replaces Factor");
        check(!glide_turn_factor(true, 2.0f, true, 1.0f, -1.0f, 0, &out),
              "turn factor: FactorWhileBack 1 overrides Factor 2 to game rate");
        check(glide_turn_factor(true, 2.0f, true, 0.0f, -1.0f, 0, &out) && out == 0.0f,
              "turn factor: FactorWhileBack 0 stops turning while Back is held");
        check(glide_turn_factor(true, 2.0f, true, 4.0f, -1.0f, 1, &out) && out == 2.0f,
              "turn factor: mode 1 ignores FactorWhileBack and keeps plain Factor");
        check(!glide_turn_factor(false, 0.0f, true, 4.0f, -1.0f, 1, &out),
              "turn factor: mode 1 with FactorWhileBack alone -> unchanged");
    }
    std::printf("glide steer math: %d PASS, %d FAIL\n", g_pass, g_fail);
    return g_fail ? EXIT_FAILURE : EXIT_SUCCESS;
}
