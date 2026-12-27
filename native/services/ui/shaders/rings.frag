// SPDX-License-Identifier: MIT
// kiln.render's rings on the scene (faces.cpp, KILN_RENDER_FACES_RINGS, 0.2.0-dev.33.27): each pixel's place in the world
// from Kiln's copy of the game's scene depth (reverse Z, finite planes, render size, jitter-compensated; faces_core.h
// linear_depth), and the line where that place lies `radius` from the ring's centre. On smooth surfaces bilinear depth
// at u + J keeps the line crisp and steady; at depth discontinuities each of the 4x4 texels rebuilds its unjittered
// position and is weighted with the same 4x4 soft-end box kernel as faces.frag. Compiled by gen_rings.sh into rings_spv.h.
#version 450
#ifdef KILN_HDR_OUTPUT
#extension GL_GOOGLE_include_directive : require
#include "overlay_color.glsl"
layout(constant_id = 0) const uint output_mode = 1;
#endif
layout(set = 0, binding = 0) uniform sampler2D scene;
layout(push_constant) uniform P {
    vec4 r0, r1, r2;
    vec4 proj;   // 1 / (tan(fov/2) * aspect), 1 / tan(fov/2)
    vec4 depth;  // the game's two planes
    vec2 scale;  // depth copy size / swapchain size
    uint flags;
    float px;    // metres a pixel of the overlay covers at 1 m
    uint jitter; // packed sub-pixel render jitter (kfaces::pack_jitter)
} p;
layout(location = 0) flat in vec4 v_color;
layout(location = 1) flat in vec3 v_center;  // camera space
layout(location = 2) flat in vec3 v_shape;   // radius (m), line width (pixels), fill (0..1)
layout(location = 0) out vec4 o;

vec2 fsize;
float near_plane, far_plane;
const float kMost = 25.0;  // texels' widths the distance to the centre may change by from one texel to the next

// Camera space, for an unjittered place in render texels and its raw depth.
vec3 place(vec2 u, float d) {
    float z = near_plane * far_plane / (near_plane + d * (far_plane - near_plane));
    vec2 ndc = 2.0 * u / fsize - 1.0;
    return vec3(ndc.x / p.proj.x, -ndc.y / p.proj.y, 1.0) * z;
}
float away(vec2 u, float d) { return distance(place(u, d), v_center); }

void emit_out(float a) {
    if (a <= 0.0) discard;
    o = vec4(v_color.rgb, a);
#ifdef KILN_HDR_OUTPUT
    o.rgb = overlay_output(o.rgb, output_mode);
#endif
}

// Same-surface finite difference along one axis inside the 4x4 neighborhood: .x = raw depth delta per texel,
// .y = clamped distance-to-centre delta per texel.
vec2 edge_axis(float da, float d, float db, vec2 ua, vec2 ub, float here, float unit) {
    bool ok_a = da > 0.0 && max(da, d) <= 1.15 * min(da, d);
    bool ok_b = db > 0.0 && max(db, d) <= 1.15 * min(db, d);
    if (!ok_a && !ok_b) return vec2(0.0);
    bool forward = !ok_a || (ok_b && abs(db - d) <= abs(da - d));
    float side = forward ? db - d : d - da;
    float there = forward ? away(ub, db) - here : here - away(ua, da);
    bool even = ok_a && ok_b && abs(da + db - 2.0 * d) <= 0.5 * max(abs(da - d), abs(db - d));
    float most = (even ? kMost : 6.0) * unit;
    return vec2(side, clamp(there, -most, most));
}

void main() {
    fsize = vec2(textureSize(scene, 0));
    vec2 inv_size = 1.0 / fsize;
    near_plane = min(p.depth.x, p.depth.y);
    far_plane = max(p.depth.x, p.depth.y);
    vec2 jit = 0.5 * unpackSnorm2x16(p.jitter);
    vec2 u = gl_FragCoord.xy * p.scale;  // unjittered place in texels of the depth
    vec2 v = u + jit;
    vec2 b = floor(v - 0.5);
    vec2 f = v - 0.5 - b;
    vec4 d00 = textureGather(scene, b * inv_size, 0);
    vec4 d10 = textureGather(scene, (b + vec2(2.0, 0.0)) * inv_size, 0);
    vec4 d01 = textureGather(scene, (b + vec2(0.0, 2.0)) * inv_size, 0);
    vec4 d11 = textureGather(scene, (b + vec2(2.0, 2.0)) * inv_size, 0);
    vec4 lo4 = min(min(d00, d10), min(d01, d11));
    vec4 hi4 = max(max(d00, d10), max(d01, d11));
    float d_min = min(min(lo4.x, lo4.y), min(lo4.z, lo4.w));
    float d_max = max(max(hi4.x, hi4.y), max(hi4.z, hi4.w));
    if (!(d_max > 0.0)) discard;  // all 16 texels are sky

    float radius = v_shape.x, width = v_shape.y;
    float reach = 0.5 * width + 1.0 + 1.5 / min(p.scale.x, p.scale.y);

    // Smooth surface across the 4x4: bilinear raw depth at v = u + J reconstructs the exact unjittered plane at u.
    // Even a small jump between two surfaces can put the interpolated point on a nonexistent ring.
    // On a plane, raw depth changes at a constant rate along each row and column. Check the four
    // middle texels against their neighbours, allowing small curvature and rounding.
    vec4 mid = vec4(d00.y, d10.x, d01.z, d11.w);
    vec4 sides = vec4(d00.x, d10.y, d01.w, d11.z);
    vec4 ends = vec4(d00.z, d10.w, d01.y, d11.x);
    vec4 bend = max(abs(sides + mid.yxwz - 2.0 * mid), abs(ends + mid.zwxy - 2.0 * mid));
    if (d_min > 0.0 && d_max <= 1.15 * d_min && all(lessThanEqual(bend, vec4(0.001 * d_max)))) {
        float d_u = mix(mix(d00.y, d10.x, f.x), mix(d01.z, d11.w, f.x), f.y);
        vec3 at = place(u, d_u);
        float here = distance(at, v_center);
        float pixel = at.z * p.px;
        if (abs(here - radius) > reach * 1.4143 * kMost * pixel) {
            emit_out(here < radius ? v_color.a * v_shape.z : 0.0);
            return;
        }
        vec2 c0 = clamp(b, vec2(0.0), fsize - 1.0);
        vec2 c1 = clamp(b + 1.0, vec2(0.0), fsize - 1.0);
        float a00 = away(c0 + 0.5 - jit, d00.y);
        float a10 = away(vec2(c1.x, c0.y) + 0.5 - jit, d10.x);
        float a01 = away(vec2(c0.x, c1.y) + 0.5 - jit, d01.z);
        float a11 = away(c1 + 0.5 - jit, d11.w);
        float mx = kMost * pixel / p.scale.x, my = kMost * pixel / p.scale.y;
        float dx = clamp(mix(a10 - a00, a11 - a01, f.y), -mx, mx);
        float dy = clamp(mix(a01 - a00, a11 - a10, f.x), -my, my);
        float slope = max(length(vec2(dx, dy) * p.scale), 0.4 * pixel);
        float line = clamp(0.5 * width + 0.5 - abs(here - radius) / slope, 0.0, 1.0) * min(width, 1.0);
        float inside = clamp(0.5 + (radius - here) / slope, 0.0, 1.0);
        emit_out(v_color.a * max(line, v_shape.z * inside));
        return;
    }

    // Depth discontinuity in the 4x4: evaluate each texel on its own surface (rebuilt at t + 0.5 - J) and weigh with
    // the separable 4x4 soft-end box kernel.
    float D[16];
    D[0] = d00.w; D[1] = d00.z; D[2] = d10.w; D[3] = d10.z;
    D[4] = d00.x; D[5] = d00.y; D[6] = d10.x; D[7] = d10.y;
    D[8] = d01.w; D[9] = d01.z; D[10] = d11.w; D[11] = d11.z;
    D[12] = d01.x; D[13] = d01.y; D[14] = d11.x; D[15] = d11.y;

    float row_sum[4];
    for (int iy = 0; iy < 4; ++iy) {
        float h[4];
        float ty_clamped = clamp(b.y + float(iy) - 1.0, 0.0, fsize.y - 1.0);
        float ty_m = clamp(b.y + float(iy) - 2.0, 0.0, fsize.y - 1.0);
        float ty_p = clamp(b.y + float(iy), 0.0, fsize.y - 1.0);
        for (int ix = 0; ix < 4; ++ix) {
            float dt = D[iy * 4 + ix];
            if (!(dt > 0.0)) {
                h[ix] = 0.0;
                continue;
            }
            float tx_clamped = clamp(b.x + float(ix) - 1.0, 0.0, fsize.x - 1.0);
            vec2 ut = vec2(tx_clamped, ty_clamped) + 0.5 - jit;
            vec3 at_t = place(ut, dt);
            float here_t = distance(at_t, v_center);
            float pixel_t = at_t.z * p.px;
            if (abs(here_t - radius) > reach * 1.4143 * kMost * pixel_t) {
                h[ix] = here_t < radius ? v_shape.z : 0.0;
                continue;
            }
            float tx_m = clamp(b.x + float(ix) - 2.0, 0.0, fsize.x - 1.0);
            float tx_p = clamp(b.x + float(ix), 0.0, fsize.x - 1.0);
            float dl = ix > 0 && tx_m != tx_clamped ? D[iy * 4 + ix - 1] : 0.0;
            float dr = ix < 3 && tx_p != tx_clamped ? D[iy * 4 + ix + 1] : 0.0;
            float du_n = iy > 0 && ty_m != ty_clamped ? D[(iy - 1) * 4 + ix] : 0.0;
            float dd_n = iy < 3 && ty_p != ty_clamped ? D[(iy + 1) * 4 + ix] : 0.0;
            vec2 gx = edge_axis(dl, dt, dr, vec2(tx_m, ty_clamped) + 0.5 - jit, vec2(tx_p, ty_clamped) + 0.5 - jit,
                                here_t, pixel_t / p.scale.x);
            vec2 gy = edge_axis(du_n, dt, dd_n, vec2(tx_clamped, ty_m) + 0.5 - jit, vec2(tx_clamped, ty_p) + 0.5 - jit,
                                here_t, pixel_t / p.scale.y);
            vec2 off = u - ut;
            float d_at_u = clamp(dt + gx.x * off.x + gy.x * off.y, dt * 0.5, dt * 2.0);
            float here_u = away(u, d_at_u);
            float slope_t = max(length(vec2(gx.y, gy.y) * p.scale), 0.4 * pixel_t);
            float line_t = clamp(0.5 * width + 0.5 - abs(here_u - radius) / slope_t, 0.0, 1.0) * min(width, 1.0);
            float inside_t = clamp(0.5 + (radius - here_u) / slope_t, 0.0, 1.0);
            h[ix] = max(line_t, v_shape.z * inside_t);
        }
        row_sum[iy] = ((1.0 - f.x) * h[0] + f.x * h[3]) + (h[1] + h[2]);
    }
    float share = clamp((((1.0 - f.y) * row_sum[0] + f.y * row_sum[3]) + (row_sum[1] + row_sum[2])) * (1.0 / 9.0), 0.0, 1.0);
    emit_out(v_color.a * share);
}
