// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS, scene depth and motion conventions.
#version 450
#extension GL_EXT_samplerless_texture_functions : require

// The first descriptor is a graph-owned RGBA8_UNORM image. Decode a mod's sRGB
// pixels before filtering. Premultiply each sample to avoid dark transparent edges.
layout(set = 0, binding = 0) uniform texture2D picture;
#if defined(TEST_DEPTH) || defined(MOTION)
layout(set = 0, binding = 1) uniform texture2D scene;
#endif
layout(location = 0) in vec2 st;
layout(location = 1) in vec4 colour;
#ifdef MATERIAL
layout(location = 2) flat in vec4 args;
layout(location = 3) flat in vec4 view; // exposure, projection[10], projection[14], the picture's used size (0: all of it)
#ifndef GROUND
layout(constant_id=0) const uint op0=0;
layout(constant_id=1) const uint op1=0;
layout(constant_id=2) const uint op2=0;
layout(constant_id=3) const uint op3=0;
vec3 applyRGB(vec3 rgb, uint op, float alpha, float gap) {
    if (op==16) return rgb*args.rgb;
    if (op==17) return rgb+alpha*args.rgb;
    if (op==18) return alpha-rgb;
    if (op==19) return vec3(dot(rgb,vec3(.2126,.7152,.0722)));
    if (op==20) return mix(rgb,alpha*args.rgb,clamp(args.a,0,1));
    if (op==21) return rgb.gbr;
    if (op==22) return rgb*clamp(gap*args.w,0,1);
    if (op==23) return rgb/view.x;
    return rgb;
}
#endif
#endif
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
#ifdef MATERIAL
    // A picture of the world may fill only the top left part of its image: 1 + (width-1) + (height-1)*4096.
    if (view.w > 0.0) {
        int used = int(view.w) - 1;
        size = min(size, ivec2(used & 4095, used >> 12) + 1);
    }
#endif
    if (any(isnan(st)) || any(isinf(st))) discard;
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
#elif defined(MATERIAL)
    float gap=0;
#ifdef TEST_DEPTH
    // View-space distance behind the projected triangle, using this camera's reverse-Z.
    gap=view.z/max(1e-8,z-view.y)-view.z/max(1e-8,gl_FragCoord.z-view.y);
#endif
#ifdef GROUND
    // Multiply existing scene radiance. Sky and nearer occluders cannot receive the spill.
    if (!(z>0 && gap>=0 && gap<args.w)) discard;
    vec3 rgb=texel.rgb*colour.rgb*colour.a*args.rgb*(1.0-gap/args.w);
    float alpha=0;
#else
    float alpha=texel.a*clamp(colour.a,0,1);
    vec3 rgb=texel.rgb*colour.rgb*clamp(colour.a,0,1);
    rgb=applyRGB(rgb,op0,alpha,gap);
    rgb=applyRGB(rgb,op1,alpha,gap);
    rgb=applyRGB(rgb,op2,alpha,gap);
    rgb=applyRGB(rgb,op3,alpha,gap)*view.x;
#endif
    if (any(isnan(rgb)) || any(isinf(rgb)) || isnan(alpha)) discard;
    result=vec4(clamp(rgb,0,65504),alpha);
#elif !defined(WRITE_DEPTH)
    result = texel * vec4(colour.rgb * colour.a, colour.a);
#endif
}
