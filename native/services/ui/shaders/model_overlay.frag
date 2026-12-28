// SPDX-License-Identifier: MIT
// kiln.ui: the whole-character overlay block (overlay_patch.cpp). Never drawn as a shader of its own: gen_model_overlay.sh
// compiles and inlines it, and the linker splices main() into the end of the game's four model G-buffer fragment shaders.
//   - set 4 binding 0 and set 2 binding 16 become the game's bindless texture array and its wrap sampler;
//   - a load of an input becomes the game's own value: 0 the table's bindless slot, 1 the character's row in it,
//     2 the bind-pose position (metres), 3 the bind-pose normal, 4..6 what the shader was about to write to targets 0..2;
//   - a store to an output becomes what the shader writes to targets 0..2 instead.
// The linker accepts exactly this shape: one function after inlining, no Function variable, no struct, inputs and outputs
// loaded and stored whole.
#version 460
#extension GL_EXT_nonuniform_qualifier : require
#extension GL_EXT_samplerless_texture_functions : require
layout(set = 4, binding = 0) uniform texture2D kBindless[32768];
layout(set = 2, binding = 16) uniform sampler kWrap;
layout(location = 0) flat in uint aSlot;
layout(location = 1) flat in uint aRow;
layout(location = 2) in vec3 aP;
layout(location = 3) in vec3 aN;
layout(location = 4) in vec4 a0;
layout(location = 5) in vec4 a1;
layout(location = 6) flat in uvec4 a2;
layout(location = 7) flat in uint a3;
layout(location = 0) out vec4 c0;
layout(location = 1) out vec4 c1;
layout(location = 2) out uvec4 c2;
layout(location = 3) out uint c3;

// overlay_table.h writes this: in a character's row, texel 0 is {layers, next row} and each layer is 3 texels,
// {texture slot, strength, tiles per metre, softness}, {tint rgb (linear), opacity}, {cover, roughness or -1, spread}.
const int kRowTexels = 32;
const int kMaxLayers = 2560;  // 256 rows of 10: a texel that isn't the table's can't keep the GPU here

void main() {
    vec4 i0 = a0, i1 = a1;
    uvec4 i2 = a2;
    uint slot = aSlot, row = aRow;
    vec3 p = aP, n = aN;
    vec3 alb = i0.rgb;
    float rough = i1.z;
    float metal = float(i2.x);
    float uncovered = 1.0;
    vec3 dx = dFdx(p), dy = dFdy(p);  // before the branches: every layer samples with the same gradients
    vec3 w0 = abs(n), w1 = w0 * w0, w2 = w1 * w1;
    vec3 w = max(w2 / max(w2.x + w2.y + w2.z, 1e-6) - 0.02, 0.0);
    w /= max(w.x + w.y + w.z, 1e-6);
    // Each axis and each side reads its own part of the image: without this the pattern mirrors where two axes meet, and
    // the front equals the back.
    vec2 ox = n.x < 0.0 ? vec2(0.87, 0.44) : vec2(0.37, 0.71);
    vec2 oy = n.y < 0.0 ? vec2(0.13, 0.59) : vec2(0.63, 0.29);
    vec2 oz = n.z < 0.0 ? vec2(0.52, 0.83) : vec2(0.0);
    vec4 head = texelFetch(kBindless[nonuniformEXT(slot)], ivec2(0, int(row)), 0);
    int left = min(int(head.x), kMaxLayers), at = 1, r = int(row);
    int nextRow = int(head.y);
    for (; left > 0; --left) {
        if (at + 3 > kRowTexels) {
            r = nextRow;
            nextRow = int(texelFetch(kBindless[nonuniformEXT(slot)], ivec2(0, r), 0).y);
            at = 1;
        }
        vec4 a = texelFetch(kBindless[nonuniformEXT(slot)], ivec2(at, r), 0);
        vec4 b = texelFetch(kBindless[nonuniformEXT(slot)], ivec2(at + 1, r), 0);
        vec4 c = texelFetch(kBindless[nonuniformEXT(slot)], ivec2(at + 2, r), 0);
        at += 3;
        // The texture differs from pixel to pixel, so the index and the image with its sampler are both marked non-uniform:
        // Vulkan asks for it on what the sample reads, and AMD else reads a whole wave through one pixel's texture.
        uint tex = uint(a.x);
        float k = a.z;
        vec3 tc = vec3(0);
        float ta = 0.0;
        if (w.x > 0.0) {
            vec4 s = textureGrad(nonuniformEXT(sampler2D(kBindless[nonuniformEXT(tex)], kWrap)),
                                 p.zy * k + ox, dx.zy * k, dy.zy * k);
            tc += w.x * s.rgb;
            ta += w.x * s.a;
        }
        if (w.y > 0.0) {
            vec4 s = textureGrad(nonuniformEXT(sampler2D(kBindless[nonuniformEXT(tex)], kWrap)),
                                 p.xz * k + oy, dx.xz * k, dy.xz * k);
            tc += w.y * s.rgb;
            ta += w.y * s.a;
        }
        if (w.z > 0.0) {
            vec4 s = textureGrad(nonuniformEXT(sampler2D(kBindless[nonuniformEXT(tex)], kWrap)),
                                 p.xy * k + oz, dx.xy * k, dy.xy * k);
            tc += w.z * s.rgb;
            ta += w.z * s.a;
        }
        float soft = max(a.w, 1e-3), edge = 1.0 - a.y * (1.0 + soft);
        float spread = clamp((ta - edge) / soft, 0.0, 1.0);
        float cov = mix(ta * a.y, spread * min(ta * 32.0, 1.0), c.z) * b.a;  // a mask alpha of 0 is never covered
        vec3 col = tc * b.rgb;  // the image is R8G8B8A8_srgb, decoded by the sampler; the tint is linear
        alb = mix(alb, mix(alb * col, col, c.x), cov);
        rough = mix(rough, c.y < 0.0 ? rough : c.y, cov);  // below 0: the surface keeps its own
        metal *= 1.0 - cov * c.x;
        uncovered *= 1.0 - clamp(cov * c.x, 0.0, 1.0);
    }
    c0 = vec4(alb, i0.a);
    c1 = vec4(i1.xy, rough, i1.w);
    c2 = uvec4(uint(metal + 0.5), i2.yzw);
    // subsurface::cover_word. Apply all layers before rounding the five strength bits.
    uint word = a3;
    if ((i2.w & 128u) != 0u) {
        uint s = (word >> 16 & 1u) | (word >> 17 & 30u);
        s = uint(float(s) * uncovered + 0.5);
        word = (word & ~0x3D0000u) | (s & 1u) << 16 | (s & 30u) << 17;
    }
    c3 = word;
}
