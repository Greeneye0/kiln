// SPDX-License-Identifier: MIT
// kiln.render's rings on the scene (faces.cpp, KILN_RENDER_FACES_RINGS, 0.2.0-dev.33.27): each pixel's place in the world
// from Kiln's copy of the game's scene depth (reverse Z, finite planes, render size; faces_core.h linear_depth), and the
// line where that place lies `radius` from the ring's centre. The line keeps its width in pixels: the distance is divided
// by how fast it changes from pixel to pixel along the surface. Compiled by gen_rings.sh into rings_spv.h.
#version 450
#ifdef KILN_HDR_OUTPUT
#extension GL_GOOGLE_include_directive : require
#include "overlay_color.glsl"
layout(constant_id = 0) const uint output_mode = 1;
#endif
layout(set = 0, binding = 0, r32f) uniform readonly image2D scene;
layout(push_constant) uniform P {
    vec4 r0, r1, r2;
    vec4 proj;   // 1 / (tan(fov/2) * aspect), 1 / tan(fov/2)
    vec4 depth;  // the game's two planes
    vec2 scale;  // depth copy size / swapchain size
    uint flags;
    float px;    // metres a pixel of the overlay covers at 1 m
} p;
layout(location = 0) flat in vec4 v_color;
layout(location = 1) flat in vec3 v_center;  // camera space
layout(location = 2) flat in vec3 v_shape;   // radius (m), line width (pixels), fill (0..1)
layout(location = 0) out vec4 o;

ivec2 size;
float near_plane, far_plane;
const float kMost = 25.0;  // texels' widths the distance to the centre may change by from one texel to the next

// The raw depth of a texel; 0 (as the sky) outside the picture.
float raw(ivec2 t) {
    return any(lessThan(t, ivec2(0))) || any(greaterThanEqual(t, size)) ? 0.0 : imageLoad(scene, t).r;
}
// Camera space, for a place in texels and its raw depth.
vec3 place(vec2 u, float d) {
    float z = near_plane * far_plane / (near_plane + d * (far_plane - near_plane));
    vec2 ndc = 2.0 * u / vec2(size) - 1.0;
    return vec3(ndc.x / p.proj.x, -ndc.y / p.proj.y, 1.0) * z;
}
float away(vec2 u, float d) { return distance(place(u, d), v_center); }

// Along one axis from texel t: how the raw depth (x) and the distance to the centre (y) change per texel, from the
// neighbour on the same surface (the raw depth is even along a flat surface, so the nearer value is). A change that is
// not even belongs to an edge or a blade of grass: it is kept small, or the line would smear there, but wide enough that
// a ring in grass still reads as one.
vec2 change(ivec2 t, ivec2 e, float d, float here, float unit) {
    float a = raw(t - e), b = raw(t + e);
    if (a <= 0.0 && b <= 0.0) return vec2(0.0);
    bool forward = a <= 0.0 || (b > 0.0 && abs(b - d) <= abs(a - d));
    float side = forward ? b - d : d - a;
    float there = forward ? away(vec2(t + e) + 0.5, b) - here : here - away(vec2(t - e) + 0.5, a);
    bool even = a > 0.0 && b > 0.0 && abs(a + b - 2.0 * d) <= 0.5 * max(abs(a - d), abs(b - d));
    float most = (even ? kMost : 6.0) * unit;
    return vec2(even ? side : 0.0, clamp(there, -most, most));
}

void main() {
    size = imageSize(scene);
    near_plane = min(p.depth.x, p.depth.y);
    far_plane = max(p.depth.x, p.depth.y);
    vec2 u = gl_FragCoord.xy * p.scale;  // in texels of the depth
    ivec2 t = clamp(ivec2(floor(u)), ivec2(0), size - 1);
    float d = raw(t);
    if (!(d > 0.0)) discard;  // the sky
    float radius = v_shape.x, width = v_shape.y;
    vec3 at = place(vec2(t) + 0.5, d);
    float here = distance(at, v_center);
    float pixel = at.z * p.px;  // metres a pixel covers there, facing the eye
    float reach = 0.5 * width + 1.0 + 1.5 / min(p.scale.x, p.scale.y);
    // Most pixels of a big ball are nowhere near its line, however steep their surface is (`slope` below is at most this):
    // they are done here, without a look at their neighbours.
    if (abs(here - radius) > reach * 1.4143 * kMost * pixel) {
        float all = here < radius ? v_color.a * v_shape.z : 0.0;
        if (all <= 0.0) discard;
        o = vec4(v_color.rgb, all);
#ifdef KILN_HDR_OUTPUT
        o.rgb = overlay_output(o.rgb, output_mode);
#endif
        return;
    }
    vec2 dx = change(t, ivec2(1, 0), d, here, pixel / p.scale.x);
    vec2 dy = change(t, ivec2(0, 1), d, here, pixel / p.scale.y);
    // metres per pixel towards the line; where the surface only touches the ball it would go to 0 and the line spread
    float slope = max(length(vec2(dx.y, dy.y) * p.scale), 0.4 * pixel);
    if (here > radius + reach * slope) discard;
    if (abs(here - radius) <= reach * slope) {
        // near the line: the depth between the texels (even on a flat surface), or along this texel's own surface at an edge
        vec2 v = u - 0.5;
        ivec2 b = ivec2(floor(v));
        vec2 k = v - vec2(b);
        vec4 q = vec4(raw(b), raw(b + ivec2(1, 0)), raw(b + ivec2(0, 1)), raw(b + ivec2(1, 1)));
        float lo = min(min(q.x, q.y), min(q.z, q.w)), hi = max(max(q.x, q.y), max(q.z, q.w));
        vec2 off = u - (vec2(t) + 0.5);
        float fine = lo > 0.0 && hi <= 1.15 * lo ? mix(mix(q.x, q.y, k.x), mix(q.z, q.w, k.x), k.y) : d + dx.x * off.x + dy.x * off.y;
        if (fine > 0.0) here = away(u, fine);
    }
    float line = clamp(0.5 * width + 0.5 - abs(here - radius) / slope, 0.0, 1.0) * min(width, 1.0);
    float inside = clamp(0.5 + (radius - here) / slope, 0.0, 1.0);
    float a = v_color.a * max(line, v_shape.z * inside);
    if (a <= 0.0) discard;
    o = vec4(v_color.rgb, a);
#ifdef KILN_HDR_OUTPUT
    o.rgb = overlay_output(o.rgb, output_mode);
#endif
}
