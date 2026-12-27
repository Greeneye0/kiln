// SPDX-License-Identifier: MIT
// kiln.render v7's world faces (faces.cpp): one instance per face, six vertices (two triangles). The batch's view comes
// in push constants (faces_core.h View / to_clip): world -> camera rows, the batch's origin minus the camera, the
// projection. Clip z = distance - near: clipped at the near plane only. Compiled by gen_faces.sh into faces_spv.h.
#version 450
layout(location = 0) in vec3 corner;
layout(location = 1) in vec3 edge_u;
layout(location = 2) in vec3 edge_v;
layout(location = 3) in uint rgba;  // 0xRRGGBBAA
layout(push_constant) uniform P {
    vec4 r0, r1, r2;  // world -> camera rows (xyz); w: the batch's origin minus the camera (x, y, z)
    vec4 proj;        // 1 / (tan(fov/2) * aspect), 1 / tan(fov/2), near, occluded alpha
    vec4 depth;       // the game's two planes, bias (m), bias share of the distance
    vec2 scale;       // depth copy size / swapchain size
    uint flags;       // 1: test against the depth, 2: cull back faces
    uint pad;
    uint jitter;      // packed sub-pixel render jitter (kfaces::pack_jitter)
} p;
layout(location = 0) out vec4 v_color;
layout(location = 1) out float v_dist;
void main() {
    const vec2 k[6] = vec2[6](vec2(0, 0), vec2(1, 0), vec2(0, 1), vec2(0, 1), vec2(1, 0), vec2(1, 1));
    vec3 at = vec3(p.r0.w, p.r1.w, p.r2.w) + corner;  // the face's corner relative to the camera, world axes
    if ((p.flags & 2u) != 0u && dot(cross(edge_u, edge_v), at) >= 0.0) {
        gl_Position = vec4(0.0, 0.0, -1.0, 1.0);  // a back face: every vertex outside the clip volume
        v_color = vec4(0.0);
        v_dist = 0.0;
        return;
    }
    vec3 w = at + k[gl_VertexIndex].x * edge_u + k[gl_VertexIndex].y * edge_v;
    vec3 c = vec3(dot(p.r0.xyz, w), dot(p.r1.xyz, w), dot(p.r2.xyz, w));
    gl_Position = vec4(c.x * p.proj.x, -c.y * p.proj.y, c.z - p.proj.z, c.z);
    v_color = vec4(float((rgba >> 24) & 255u), float((rgba >> 16) & 255u), float((rgba >> 8) & 255u), float(rgba & 255u)) / 255.0;
    v_dist = c.z;
}
