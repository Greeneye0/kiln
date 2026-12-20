// SPDX-License-Identifier: MIT
// The surface kit for mods: what a transparent material's hook sees, and pure helpers. No buffer, no binding, no texture: a hook module
// built from this file and kiln_surface_main.hlsl can't read anything but the values Kiln hands it. Guide: docs/kiln/modding/materials.md.
//
//   #include "kiln_surface.hlsl"
//   float4 ripples(KilnSurface s)
//   {
//       float r = 0.5f + 0.5f * sin(length(s.worldXZ) * s.c0.x);
//       return float4(s.tint, r * kiln_fade(6.2832f / s.c0.x, s.footprint));
//   }
//   #define KILN_SURFACE ripples
//   #include "kiln_surface_main.hlsl"
//
// KILN_SURFACE(KilnSurface s) returns one pixel of the surface: straight (not premultiplied) linear RGB and alpha. Kiln's code runs around
// it: Kiln fills KilnSurface, and checks what comes back (a non-finite colour draws nothing, alpha is kept to 0..1 and RGB to 0..65504)
// before it premultiplies once. Kiln's cook verifies the hook module and links it into Kiln's own surface module: every loop gets an
// iteration cap and every array index is clamped. No derivatives (ddx, fwidth), discard, textures or buffers: footprint stands in for fwidth.
#ifndef KILN_SURFACE_HLSL
#define KILN_SURFACE_HLSL
#include "kiln_vfx_params.h"   // KILN_SURFACE_ABI
#include "kiln_math.hlsl"

// ---- what a hook sees -----------------------------------------------------------------------------------------------------------
// One pixel of the surface. The game's grid shader hands over nothing of the position but world X and Z: a vertical face shows the
// same X/Z along its height.
struct KilnSurface
{
    float2 worldXZ;    // the pixel's world X and Z, metres
    float2 footprint;  // how far worldXZ moves across one pixel (Kiln's fwidth), for anti-aliased lines and fading detail in the distance
    float3 tint;       // the material's "tint", linear RGB
    float4 c0;         // the material's "shaderConstants"[0..3]; 0 past the end of the list
    float4 c1;         // [4..7]
    float4 c2;         // [8..11]
    float4 c3;         // [12..15]
};

// ---- helpers --------------------------------------------------------------------------------------------------------------------
// shaderConstants[i], 0..15 (others read 0).
float kiln_constant(KilnSurface s, uint i)
{
    float4 v = i < 4u ? s.c0 : i < 8u ? s.c1 : i < 12u ? s.c2 : s.c3;
    return i < 16u ? v[i & 3u] : 0.0f;
}
// Coverage 0..1 of lines `width` metres wide every `spacing` metres along one axis, smoothed over `footprint` (that axis of s.footprint).
float kiln_line(float x, float spacing, float width, float footprint)
{
    float d = abs(frac(x / spacing + 0.5f) - 0.5f) * spacing;
    return saturate((0.5f * width - d) / max(footprint, 1e-6f) + 0.5f);
}
// A grid of such lines in X and Z.
float kiln_grid(KilnSurface s, float spacing, float width)
{
    return max(kiln_line(s.worldXZ.x, spacing, width, s.footprint.x), kiln_line(s.worldXZ.y, spacing, width, s.footprint.y));
}
// 1 for detail of `size` metres seen up close, towards 0 where a pixel covers it: multiply a pattern by it to keep it from shimmering.
float kiln_fade(float size, float2 footprint)
{
    return saturate(2.0f - 4.0f * max(footprint.x, footprint.y) / max(size, 1e-6f));
}
// Value noise in -1..1, smooth, pure arithmetic (no texture), over world X/Z.
float kiln_hash2(float2 p)
{
    p = frac(p * float2(0.3183099f, 0.3678794f) + 0.1f);
    p *= 17.0f;
    return frac(p.x * p.y * (p.x + p.y)) * 2.0f - 1.0f;
}
float kiln_noise2(float2 p)
{
    float2 i = floor(p);
    float2 f = p - i;
    float2 u = f * f * (3.0f - 2.0f * f);
    return lerp(lerp(kiln_hash2(i), kiln_hash2(i + float2(1, 0)), u.x), lerp(kiln_hash2(i + float2(0, 1)), kiln_hash2(i + float2(1, 1)), u.x), u.y);
}
// An sRGB colour (as a colour picker shows it) in the linear RGB a hook returns.
float3 kiln_srgb(float3 c) { return float3(kSrgbToLinear(c.r), kSrgbToLinear(c.g), kSrgbToLinear(c.b)); }

#endif
