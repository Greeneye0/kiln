// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces (0.2.0-dev.33.x; scene_surface.cpp): a render texture's picture on a surface in the world,
// tested against Kiln's copy of the game's scene depth (the copy world faces read: reverse Z, finite planes, render size,
// with the frame's sub-pixel jitter compensated and a 4x4 soft-end box filter over per-texel extrapolated depths; the same
// test as faces.frag). A covered fragment fades smoothly across a 1-2 render-texel edge band; fully covered is discarded;
// the sky (0) covers nothing. Compiled by gen_scene.sh into scene_spv.h (KILN_HDR_OUTPUT: the HDR overlay's variant).
#version 450
#ifdef KILN_HDR_OUTPUT
#extension GL_GOOGLE_include_directive : require
#include "overlay_color.glsl"
layout(constant_id = 0) const uint output_mode = 1;
#endif
layout(set = 0, binding = 0) uniform sampler2D scene;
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
    uint jitter;
} p;
layout(location = 0) in vec2 v_uv;
layout(location = 1) in float v_dist;
layout(location = 0) out vec4 o;

vec4 cov4(vec4 d, vec4 du_x, vec4 du_y, float inv_z, vec2 g_tex, float n, float fa) {
    // A grazing plane can change by more than 2x inside one gather. Bound extrapolation at the scene
    // planes, keeping the centre depth in range even when the overlay extends past the far plane.
    vec4 inv_zt = clamp(vec4(inv_z) + g_tex.x * du_x + g_tex.y * du_y, min(inv_z, 1.0 / fa), max(inv_z, 1.0 / n));
    vec4 zt = 1.0 / inv_zt;
    vec4 zs = (n * fa) / (n + max(d, vec4(0.0)) * (fa - n));
    return vec4(greaterThan(d, vec4(0.0))) * vec4(greaterThan(zt, zs + p.depth.z + p.depth.w * zt));
}

float scene_coverage(float inv_z, vec2 grad_inv_z) {
    vec2 size = vec2(textureSize(scene, 0));
    vec2 inv_size = 1.0 / size;
    vec2 jit = 0.5 * unpackSnorm2x16(p.jitter);
    vec2 v = gl_FragCoord.xy * p.scale + jit;
    vec2 b = floor(v - 0.5);
    vec2 f = v - 0.5 - b;
    vec2 g_tex = grad_inv_z / p.scale;
    float n = min(p.depth.x, p.depth.y), fa = max(p.depth.x, p.depth.y);
    vec4 d00 = textureGather(scene, b * inv_size, 0);
    vec4 d10 = textureGather(scene, (b + vec2(2.0, 0.0)) * inv_size, 0);
    vec4 d01 = textureGather(scene, (b + vec2(0.0, 2.0)) * inv_size, 0);
    vec4 d11 = textureGather(scene, (b + vec2(2.0, 2.0)) * inv_size, 0);
    vec4 tx_lo = clamp(vec4(b.x - 1.0, b.x, b.x, b.x - 1.0), 0.0, size.x - 1.0) + 0.5 - v.x;
    vec4 tx_hi = clamp(vec4(b.x + 1.0, b.x + 2.0, b.x + 2.0, b.x + 1.0), 0.0, size.x - 1.0) + 0.5 - v.x;
    vec4 ty_lo = clamp(vec4(b.y, b.y, b.y - 1.0, b.y - 1.0), 0.0, size.y - 1.0) + 0.5 - v.y;
    vec4 ty_hi = clamp(vec4(b.y + 2.0, b.y + 2.0, b.y + 1.0, b.y + 1.0), 0.0, size.y - 1.0) + 0.5 - v.y;
    vec4 h00 = cov4(d00, tx_lo, ty_lo, inv_z, g_tex, n, fa);
    vec4 h10 = cov4(d10, tx_hi, ty_lo, inv_z, g_tex, n, fa);
    vec4 h01 = cov4(d01, tx_lo, ty_hi, inv_z, g_tex, n, fa);
    vec4 h11 = cov4(d11, tx_hi, ty_hi, inv_z, g_tex, n, fa);
    float total = dot(h00 + h10 + h01 + h11, vec4(1.0));
    if (total <= 0.0) return 0.0;
    if (total >= 16.0) return 1.0;
    float r0 = ((1.0 - f.x) * h00.w + f.x * h10.z) + (h00.z + h10.w);
    float r1 = ((1.0 - f.x) * h00.x + f.x * h10.y) + (h00.y + h10.x);
    float r2 = ((1.0 - f.x) * h01.w + f.x * h11.z) + (h01.z + h11.w);
    float r3 = ((1.0 - f.x) * h01.x + f.x * h11.y) + (h01.y + h11.x);
    return clamp((((1.0 - f.y) * r0 + f.y * r3) + (r1 + r2)) * (1.0 / 9.0), 0.0, 1.0);
}

void main() {
    // before any discard: mipmap choice and inverse-depth plane gradients need the 2x2 quad intact
    vec4 c = texture(sampler2D(tex, smp), v_uv) * p.tint;
    float inv_z = gl_FragCoord.w;
    vec2 grad_inv_z = vec2(dFdx(inv_z), dFdy(inv_z));
    if ((p.flags & 1u) != 0u && inv_z > 0.0) {
        c.a *= 1.0 - scene_coverage(inv_z, grad_inv_z);
    }
    if (c.a <= 0.0) discard;
#ifdef KILN_HDR_OUTPUT
    if ((p.flags & 2u) == 0u) c.rgb = overlay_output(c.rgb, output_mode);
#endif
    o = c;
}
