// SPDX-License-Identifier: MIT
// Kiln's surface module with link points, for transparent materials (cook/spvlink.cpp, "transparent surfaces"). Shipped as
// build/surface/kiln_surface_linkable.spv, never served on its own; its own folder, as it is no particle module and the binding checks read
// build/*.spv as those. The cook copies kiln_surface_hook once per distinct mod hook and links each hook into its copy, and it writes the
// bodies of kiln_surface_case and kiln_surface_call: a switch over the start's tags, one case per transparent material, holding the
// material's whole Grid record, its tint and its constants. build.sh marks those four functions DontInline so they stay apart.
//
// kiln_surface_dispatch is what goes into the game's Grid fragment shader (docs/re/shaders.md 3): it takes the ten words of the pixel's
// Grid record, and draws only when they are exactly a record Kiln's cook wrote. Any other record (the building grid's own) misses, and the
// game's shader draws it as it always has. cs_main is a test entry for the harnesses.
#include "kiln_surface.hlsl"

// A link point: the cook makes one copy per hook.
float4 kiln_surface_hook(KilnSurface s) { return float4(0.0f, 0.0f, 0.0f, 0.0f); }

// Written by the cook: for a tag, the record it wrote for that material and the material's tint and constants. false: no such tag.
bool kiln_surface_case(uint tag, out uint4 r0, out uint4 r1, out uint2 r2, inout KilnSurface s)
{
    r0 = uint4(0u, 0u, 0u, 0u);
    r1 = r0;
    r2 = uint2(0u, 0u);
    return tag == 0xffffffffu;
}

// Written by the cook: for a tag, its material's hook.
float4 kiln_surface_call(uint tag, KilnSurface s) { return kiln_surface_hook(s); }

// What a hook returned, made safe to blend: nothing for a non-finite value (an integer test: a driver may drop isnan), alpha 0..1,
// RGB 0..65504, then premultiplied, as the game's Grid shader writes it.
float4 kiln_surface_finish(float4 c)
{
    uint4 b = asuint(c);
    if (any((b & 0x7f800000u) == 0x7f800000u)) return float4(0.0f, 0.0f, 0.0f, 0.0f);
    float a = saturate(c.a);
    return float4(clamp(c.rgb, 0.0f, 65504.0f) * a, a);
}

// The ten words of a Grid record (GridRfxRenderMaterial: axisSize, lineSize, color0, color1), world X/Z and its footprint.
// true: the record is one of Kiln's, and color holds its premultiplied colour.
bool kiln_surface_dispatch(uint4 w0, uint4 w1, uint2 w2, float2 worldXZ, float2 footprint, out float4 color)
{
    color = float4(0.0f, 0.0f, 0.0f, 0.0f);
    uint tag = (w0.x & 0xffu) | ((w0.y & 0xffu) << 8);
    KilnSurface s = (KilnSurface)0;
    s.worldXZ = worldXZ;
    s.footprint = footprint;
    uint4 e0 = uint4(0u, 0u, 0u, 0u), e1 = e0;
    uint2 e2 = uint2(0u, 0u);
    if (!kiln_surface_case(tag, e0, e1, e2, s)) return false;
    if (any(e0 != w0) || any(e1 != w1) || any(e2 != w2)) return false;
    color = kiln_surface_finish(kiln_surface_call(tag, s));
    return true;
}

// The test entry: one probe of 24 words per invocation. In: [0..9] a record, [10..11] world X/Z, [12..13] footprint.
// Out: [16..19] the colour, [20] 1 when Kiln drew it, 0 when it missed.
[[vk::binding(0, 0)]] RWByteAddressBuffer kiln_surface_probes;

[numthreads(1, 1, 1)]
void cs_main(uint3 id : SV_DispatchThreadID)
{
    uint at = id.x * 96u;
    uint4 w0 = kiln_surface_probes.Load4(at);
    uint4 w1 = kiln_surface_probes.Load4(at + 16u);
    uint2 w2 = kiln_surface_probes.Load2(at + 32u);
    float2 xz = asfloat(kiln_surface_probes.Load2(at + 40u));
    float2 fw = asfloat(kiln_surface_probes.Load2(at + 48u));
    float4 color;
    bool hit = kiln_surface_dispatch(w0, w1, w2, xz, fw, color);
    kiln_surface_probes.Store4(at + 64u, asuint(color));
    kiln_surface_probes.Store(at + 80u, hit ? 1u : 0u);
}
