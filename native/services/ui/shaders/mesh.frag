// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS, scene depth and motion conventions.
#version 450
#extension GL_EXT_samplerless_texture_functions : require

// The only descriptor is a graph-owned RGBA8_UNORM image. Decode a mod's sRGB
// pixels before filtering. Premultiply each sample to avoid dark transparent edges.
layout(set = 0, binding = 0) uniform texture2D picture;
#if defined(TEST_DEPTH) || defined(MOTION)
layout(set = 0, binding = 1) uniform texture2D scene;
#endif
layout(location = 0) in vec2 st;
layout(location = 1) in vec4 colour;
#ifdef MOTION
layout(location = 0) out vec2 velocity;
#elif !defined(WRITE_DEPTH)
layout(location = 0) out vec4 result;
#endif

vec4 samplePixel(ivec2 pos, ivec2 edge) {
    vec4 pixel = texelFetch(picture, clamp(pos, ivec2(0), edge), 0);
    vec3 linear = mix(pow((pixel.rgb + 0.055) / 1.055, vec3(2.4)),
                      pixel.rgb / 12.92, lessThanEqual(pixel.rgb, vec3(0.04045)));
    return vec4(linear * pixel.a, pixel.a);
}
void main() {
#if defined(TEST_DEPTH) || defined(MOTION)
    // Both attachments have the same extent and projection, including temporal jitter.
    ivec2 viewport = textureSize(scene, 0);
    ivec2 xy = ivec2(gl_FragCoord.xy);
    if (any(greaterThanEqual(xy, viewport)) || any(lessThan(xy, ivec2(0)))) discard;
    float z = texelFetch(scene, xy, 0).r;
    if (!(gl_FragCoord.z >= z)) discard;
#endif
    ivec2 size = textureSize(picture, 0);
    vec2 p = clamp(st, 0.0, 1.0) * vec2(size) - 0.5;
    ivec2 i = ivec2(floor(p));
    ivec2 edge = size - 1;
    vec2 t = fract(p);
    vec4 a = mix(samplePixel(i, edge), samplePixel(i + ivec2(1, 0), edge), t.x);
    vec4 b = mix(samplePixel(i + ivec2(0, 1), edge), samplePixel(i + 1, edge), t.x);
    vec4 texel = mix(a, b, t.y);
#if defined(WRITE_DEPTH) || defined(MOTION)
    // Only opaque coverage may hide later scene geometry or change motion history.
    if (texel.a * colour.a < 0.999) discard;
#endif
#ifdef MOTION
    // The first three components carry the previous clip x, y and w, with the
    // current jitter added back. Interpolate in homogeneous space before dividing.
    if (!(colour.z > 0.00001)) discard;
    vec2 here = gl_FragCoord.xy / vec2(viewport);
    velocity = clamp(colour.xy / colour.z * vec2(0.5, -0.5) + 0.5 - here, -1.0, 1.0);
#elif !defined(WRITE_DEPTH)
    result = texel * vec4(colour.rgb * colour.a, colour.a);
#endif
}
