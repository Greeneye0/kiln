// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces (0.2.0-dev.33.x; scene_surface.cpp): a render texture's picture on a surface in the world,
// tested against Kiln's copy of the game's scene depth (the copy world faces read: reverse Z, finite planes, render size;
// the same test as faces.frag). A covered fragment is not drawn; the sky (0) covers nothing. Compiled by gen_scene.sh
// into scene_spv.h (KILN_HDR_OUTPUT: the HDR overlay's variant, sRGB texels mapped to its output like ImGui's).
#version 450
#ifdef KILN_HDR_OUTPUT
#extension GL_GOOGLE_include_directive : require
#include "overlay_color.glsl"
layout(constant_id = 0) const uint output_mode = 1;
#endif
layout(set = 0, binding = 0, r32f) uniform readonly image2D scene;
// the overlay's external texture set (ImGui_ImplVulkan_AddTexture: ImGui's texture layout, a SAMPLED_IMAGE) and Kiln's
// own sampler (linear, clamped to the edge; a mod's picture with mipmaps: with its levels, 1.0)
layout(set = 1, binding = 0) uniform texture2D tex;
layout(set = 2, binding = 0) uniform sampler smp;
layout(push_constant) uniform P {
    vec4 c[4];
    vec4 uv;
    vec4 tint;
    vec4 depth;
    vec2 scale;
    uint flags;
    uint pad;
} p;
layout(location = 0) in vec2 v_uv;
layout(location = 1) in float v_dist;
layout(location = 0) out vec4 o;
void main() {
    // before any discard: the level it reads comes from the fragments beside it, which are not there after one
    vec4 c = texture(sampler2D(tex, smp), v_uv) * p.tint;
    if ((p.flags & 1u) != 0u) {
        ivec2 size = imageSize(scene);
        ivec2 t = clamp(ivec2(floor(gl_FragCoord.xy * p.scale)), ivec2(0), size - 1);
        float d = imageLoad(scene, t).r;
        if (d > 0.0) {
            float n = min(p.depth.x, p.depth.y), f = max(p.depth.x, p.depth.y);
            float z = n * f / (n + d * (f - n));
            if (v_dist > z + p.depth.z + p.depth.w * v_dist) discard;
        }
    }
    if (c.a <= 0.0) discard;
#ifdef KILN_HDR_OUTPUT
    if ((p.flags & 2u) == 0u) c.rgb = overlay_output(c.rgb, output_mode);
#endif
    o = c;
}
