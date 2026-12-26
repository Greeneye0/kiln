// SPDX-License-Identifier: MIT
#version 450
#extension GL_EXT_samplerless_texture_functions : require

// The only descriptor is a graph-owned RGBA8_UNORM image. Decode a mod's sRGB
// pixels before filtering. Premultiply each sample to avoid dark transparent edges.
layout(set = 0, binding = 0) uniform texture2D picture;
layout(location = 0) in vec2 st;
layout(location = 1) in vec4 colour;
layout(location = 0) out vec4 result;

vec4 samplePixel(ivec2 pos, ivec2 edge) {
    vec4 pixel = texelFetch(picture, clamp(pos, ivec2(0), edge), 0);
    vec3 linear = mix(pow((pixel.rgb + 0.055) / 1.055, vec3(2.4)),
                      pixel.rgb / 12.92, lessThanEqual(pixel.rgb, vec3(0.04045)));
    return vec4(linear * pixel.a, pixel.a);
}
void main() {
    ivec2 size = textureSize(picture, 0);
    vec2 p = clamp(st, 0.0, 1.0) * vec2(size) - 0.5;
    ivec2 i = ivec2(floor(p));
    ivec2 edge = size - 1;
    vec2 t = fract(p);
    vec4 a = mix(samplePixel(i, edge), samplePixel(i + ivec2(1, 0), edge), t.x);
    vec4 b = mix(samplePixel(i + ivec2(0, 1), edge), samplePixel(i + 1, edge), t.x);
    result = mix(a, b, t.y) * vec4(colour.rgb * colour.a, colour.a);
}
