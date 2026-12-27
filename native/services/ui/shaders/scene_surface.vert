// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces (0.2.0-dev.33.x; scene_surface.cpp): one textured four-cornered surface in the world per
// draw, six vertices (two triangles). The corners come in clip space, computed on the CPU from the frame's camera like
// world faces' (faces_core.h to_clip: clip z = distance - near, so only the near plane clips; w = the distance).
// Compiled by gen_scene.sh into scene_spv.h.
#version 450
layout(push_constant) uniform P {
    vec4 c[4];    // clip-space corners: top left, top right, bottom left, bottom right
    vec4 uv;      // texture coordinates: corner (0..1) * uv.xy + uv.zw
    vec4 tint;    // multiplies the texel (alpha included)
    vec4 depth;   // the game's two planes, bias (m), bias share of the distance
    vec2 scale;   // depth copy size / swapchain size
    uint flags;   // 1: test against the scene depth, 2: the texels are in the output's own encoding (no conversion)
    uint jitter;  // packed sub-pixel render jitter (kfaces::pack_jitter)
} p;
layout(location = 0) out vec2 v_uv;
layout(location = 1) out float v_dist;
void main() {
    const int k[6] = int[6](0, 1, 2, 2, 1, 3);
    const vec2 q[4] = vec2[4](vec2(0.0, 0.0), vec2(1.0, 0.0), vec2(0.0, 1.0), vec2(1.0, 1.0));
    int i = k[gl_VertexIndex];
    gl_Position = p.c[i];
    v_uv = q[i] * p.uv.xy + p.uv.zw;
    v_dist = p.c[i].w;
}
