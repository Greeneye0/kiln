// SPDX-License-Identifier: MIT
// The named caller owns Visit for the lifetime of one synchronous player view.
// Only the values in Draw and recording identities may survive that invocation.
#pragma once
#include "frame_stages.h"
#include "../camera/level_view.h"
#include <cmath>

namespace kui::photo {
struct Visit {
    stages::Frame frame{};
    kphoto::Draw draw{};
    void* result{};
    uint64_t id{}, nonce{};
    bool inside{}, projected{}, returned{}, failed{};
    bool complete() const {
        return !failed && returned && projected && frame.photo_passes == 1;
    }
    bool same(void* r, void* s, void* c, void* i, void* t) const {
        return r == result && s == frame.scene && c == frame.context && i == frame.input && t == frame.target;
    }
};
inline thread_local Visit* visiting{};
struct Hooks {
    bool (*enter)(Visit&);
    void (*returned)(const Visit&);
    void (*ready)(uint64_t, uintptr_t);
};
bool connect_camera(const Hooks&, bool hide);

// kiln-game-value: sigdb qualified/render.primary_frame measures the scene projection descriptor and view copy.
using Perspective = kcam::level::Perspective;
// The colour belongs to this projection when it has its shape. Under upscaling the render size is rounded to whole pixels
// (1707 x 960 for 16:9), so a pixel either way is the same shape.
inline bool same_shape(float aspect, uint32_t w, uint32_t h) {
    return w && h && std::fabs(aspect * float(h) - float(w)) <= 1.f + aspect;
}
inline bool perspective(const Perspective& p, const kphoto::Draw& draw, const float (&m)[16], float& pass_near) {
    const auto& v = draw.view;
    kcam::level::Projection cut{};
    if (kcam::level::project(p, v, draw.cut, cut)) {
        pass_near = cut.near_value;
        return kcam::level::matches(cut, m);
    }
    if (p.kind || p.turn || p.reverse != 1 || !(p.aspect > 0) || !std::isfinite(p.aspect) ||
        p.near_plane != v.near_plane || p.far_plane != v.far_plane || p.fov != v.fov ||
        !(v.near_plane > 0 && v.near_plane < v.far_plane && v.fov > 0 && v.fov < 3.141593f)) return false;
    const float y = 1.f / std::tan(v.fov / 2);
    const float z = v.far_plane / (v.far_plane - v.near_plane);
    const float expected[16] = {y / p.aspect,0,0,0, 0,y,0,0, 0,0,1-z,1, 0,0,v.near_plane*z,0};
    for (unsigned i = 0; i != 16; ++i)
        if (!(std::fabs(m[i] - expected[i]) <= 1e-5f * std::max(1.f, std::fabs(expected[i])))) return false;
    return true;
}
} // namespace kui::photo
