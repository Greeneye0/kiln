// SPDX-License-Identifier: MIT
// kiln.render's rings on the scene (faces.cpp, KILN_RENDER_FACES_RINGS, 0.2.0-dev.33.27): one instance per ring, six
// vertices: a square that covers the ring's ball on the screen, or the whole screen from inside (or close to) the ball.
// rings.frag finds the line. Push constants and vertex input as faces.vert's. Compiled by gen_rings.sh into rings_spv.h.
#version 450
layout(location = 0) in vec3 center;  // relative to the batch's origin
layout(location = 1) in vec3 shape;   // radius (m), line width (pixels), fill (0..1)
layout(location = 3) in uint rgba;    // 0xRRGGBBAA
layout(push_constant) uniform P {
    vec4 r0, r1, r2;  // world -> camera rows (xyz); w: the batch's origin minus the camera (x, y, z)
    vec4 proj;        // 1 / (tan(fov/2) * aspect), 1 / tan(fov/2), near
    vec4 depth;       // the game's two planes
    vec2 scale;       // depth copy size / swapchain size
    uint flags;
    float px;         // metres a pixel of the overlay covers at 1 m
    uint jitter;      // packed sub-pixel render jitter (kfaces::pack_jitter)
} p;
layout(location = 0) flat out vec4 v_color;
layout(location = 1) flat out vec3 v_center;  // camera space
layout(location = 2) flat out vec3 v_shape;
void main() {
    const vec2 k[6] = vec2[6](vec2(-1, -1), vec2(1, -1), vec2(-1, 1), vec2(-1, 1), vec2(1, -1), vec2(1, 1));
    vec2 q = k[gl_VertexIndex];
    vec3 w = vec3(p.r0.w, p.r1.w, p.r2.w) + center;
    vec3 c = vec3(dot(p.r0.xyz, w), dot(p.r1.xyz, w), dot(p.r2.xyz, w));
    v_color = vec4(float((rgba >> 24) & 255u), float((rgba >> 16) & 255u), float((rgba >> 8) & 255u), float(rgba & 255u)) / 255.0;
    v_center = c;
    v_shape = shape;
    float dist = length(c);
    float r = shape.x + (0.5 * shape.y + 2.0) * p.px * (dist + shape.x);  // the ball with the line's outer half
    if ((rgba & 255u) == 0u || (shape.y <= 0.0 && shape.z <= 0.0) || c.z <= -r) {
        gl_Position = vec4(0.0, 0.0, -1.0, 1.0);  // nothing to see, or all of it behind the eye: outside the clip volume
        return;
    }
    if (dist <= 1.2 * r) {
        gl_Position = vec4(q, 0.0, 1.0);
        return;
    }
    // the ball's outline is a cone from the eye: where it cuts the plane through the centre that faces the eye
    vec3 n = c / dist;
    vec3 x = normalize(cross(abs(n.y) < 0.9 ? vec3(0, 1, 0) : vec3(1, 0, 0), n));
    vec3 y = cross(n, x);
    vec3 at = c + dist * r / sqrt(dist * dist - r * r) * (q.x * x + q.y * y);
    gl_Position = vec4(at.x * p.proj.x, -at.y * p.proj.y, at.z - p.proj.z, at.z);
}
