// SPDX-License-Identifier: MIT
// Light under the skin (subsurface scattering): the bits one material, two of the game's shaders and Kiln agree on.
//
//   the cook (material.cpp)  writes the material's flag bit and its parameter word into keen::PbrRfxRenderMaterial
//   the model shaders        (services/ui/subsurface_mark.h) turn them into a marked pixel: bit 128 of the picture
//                            buffer's marker byte and a data word where the glow of a pixel that does not glow is 0
//   the lighting shader      (services/ui/subsurface_lighting.h) reads both back
//
// Everything here is Kiln's own layout. The functions are the reference the two shader patches are tested against.
// Plain C++20, header only: no windows.h, no Vulkan, no game memory.
#pragma once
#include <algorithm>
#include <bit>
#include <cmath>
#include <cstdint>

namespace kvb::subsurface {

// ---- what the author says ----------------------------------------------------------------------------------------
struct Params {
    float color[3] = {1.0f, 0.4314f, 0.2510f};  // how far red, green and blue travel, as a part of `radius` (#ff6e40)
    float radius = 6.0f;                        // millimetres
    float strength = 1.0f;                      // 0: the game's own light, 1: all of it
};
constexpr float kRadiusMin = 0.5f, kRadiusMax = 64.0f;  // what the parameter word can hold

// ---- the material block (keen::PbrRfxRenderMaterial, 244 B) -----------------------------------------------------
// The flag word at +0xf0: the game's shaders read bits 0..14 only.
constexpr uint32_t kMaterialFlag = 0x80000000u;
// heightBlendingRange[0]: always 1.0 in the game's materials and read by none of its shaders (only [1] is).
constexpr uint32_t kMaterialWordOffset = 0x8c;
// The parameter word. The shader loads it as a float, so it has to be an ordinary one (no NaN, no denormal): bits
// 25..30 are fixed and keep the exponent between 124 and 127.
//   0..4 red, 5..9 green, 10..14 blue, 15..19 strength (each 0..31 for 0..1), 20..24 radius, 31 "has a map"
constexpr uint32_t kWordFixed = 0x3E000000u;
constexpr uint32_t kWordFixedMask = 0x7E000000u;
constexpr uint32_t kWordHasMap = 0x80000000u;
constexpr uint32_t kPayloadMask = 0x01FFFFFFu;  // the 25 bits that go into the picture buffer
constexpr uint32_t kStrengthShift = 15, kStrengthMask = 31u, kRadiusShift = 20;

inline uint32_t unit5(float x) { return static_cast<uint32_t>(std::clamp(std::isfinite(x) ? x : 0.0f, 0.0f, 1.0f) * 31.0f + 0.5f); }
inline uint32_t radius_code(float mm) {
    const float x = std::clamp(std::isfinite(mm) ? mm : kRadiusMin, kRadiusMin, kRadiusMax);
    return static_cast<uint32_t>(std::log2(x / kRadiusMin) * (31.0f / 7.0f) + 0.5f);
}
inline float radius_mm(uint32_t code) { return kRadiusMin * std::exp2(static_cast<float>(code & 31u) * (7.0f / 31.0f)); }

inline uint32_t material_word(const Params& p, bool has_map) {
    return unit5(p.color[0]) | unit5(p.color[1]) << 5 | unit5(p.color[2]) << 10 | unit5(p.strength) << kStrengthShift |
           radius_code(p.radius) << kRadiusShift | kWordFixed | (has_map ? kWordHasMap : 0u);
}

// ---- the map (one BC4 channel in the game's own translucencyMap slot) -------------------------------------------
// v < 1/8: how much of the effect this spot has (v * 8). From kMapThin on: how thin the spot is.
// The material's translucencyStrength is kMapStrength then, so the game's own shader ends at a translucency of 0.
constexpr float kMapStrength = 1.0f / 1024.0f;
constexpr float kMapFull = 0.125f, kMapThin = 0.14f;
inline float map_value(float mask, float thin) {
    mask = std::clamp(mask, 0.0f, 1.0f), thin = std::clamp(thin, 0.0f, 1.0f);
    if (mask < 1.0f) return mask * kMapFull;
    return thin <= 0.0f ? kMapFull : kMapThin + thin * (1.0f - kMapThin);
}

// ---- the picture buffer ------------------------------------------------------------------------------------------
// The marker byte (third target, w). The game's shaders use 1, 2, 4, 8, 16, 32 and 64; nothing writes or reads 128.
constexpr uint32_t kPixelMark = 128u;
// Pixels the game lights by rules of their own (2: brushed surfaces, whose fourth target holds a direction; 32: the
// game's old translucency) are never marked, nor is a pixel that glows: they keep the game's light.
constexpr uint32_t kPixelKeepsGameLight = 2u | 32u;

// The data word: the 25 payload bits laid out as an RGB9E5 colour no encoder makes (the top bit of each mantissa is 0
// and the exponent 1 or 2). A lighting shader without the patch reads it as a glow of at most 6.1e-5.
inline uint32_t pixel_word(uint32_t payload) {
    return (payload & 0xFFu) | (payload & 0xFF00u) << 1 | (payload & 0xFF0000u) << 2 | (1u + (payload >> 24 & 1u)) << 27;
}
inline uint32_t pixel_payload(uint32_t word) {
    return (word & 0xFFu) | (word >> 1 & 0xFF00u) | (word >> 2 & 0xFF0000u) | (((word >> 27) - 1u) & 1u) << 24;
}
// Another surface lies over the skin with this coverage (0..1): the word with that much less strength.
// The same in GLSL (the strength's lowest bit is bit 16 of the word, the other four are bits 18..21), for a pixel with kPixelMark:
//   uint s = (word >> 16 & 1u) | (word >> 17 & 30u);
//   s = uint(float(s) * (1.0 - clamp(coverage, 0.0, 1.0)) + 0.5);
//   word = (word & ~0x3D0000u) | (s & 1u) << 16 | (s & 30u) << 17;
inline uint32_t cover_word(uint32_t word, float coverage) {
    const uint32_t p = pixel_payload(word), s = p >> kStrengthShift & kStrengthMask;
    const uint32_t left = static_cast<uint32_t>(static_cast<float>(s) * (1.0f - std::clamp(coverage, 0.0f, 1.0f)) + 0.5f);
    return pixel_word((p & ~(kStrengthMask << kStrengthShift)) | left << kStrengthShift);
}

struct Pixel {
    bool marked = false;
    uint32_t w = 0, z = 0, word = 0;  // the marker byte, the translucency byte and the fourth target
};
// What a patched model shader writes. `flags` and `word_bits`: the material's two words; `t`: the translucency the game
// computed (strength times map) before it becomes a byte; `game`: what the game's shader would write.
inline Pixel mark(uint32_t flags, uint32_t word_bits, float t, const Pixel& game) {
    Pixel out = game;
    if (!(flags & kMaterialFlag) || game.word != 0 || (game.w & kPixelKeepsGameLight)) return out;
    const bool map = (word_bits & kWordHasMap) != 0;
    const float v = t * (1.0f / kMapStrength);
    const float part = map ? std::clamp(v * (1.0f / kMapFull), 0.0f, 1.0f) : 1.0f;
    const uint32_t s = static_cast<uint32_t>(static_cast<float>(word_bits >> kStrengthShift & kStrengthMask) * part + 0.5f);
    if (s == 0) return out;
    out.marked = true;
    out.w = game.w | kPixelMark;
    if (map) out.z = static_cast<uint32_t>(std::clamp((v - kMapThin) * (1.0f / (1.0f - kMapThin)), 0.0f, 1.0f) * 255.0f + 0.5f);
    out.word = pixel_word((word_bits & kPayloadMask & ~(kStrengthMask << kStrengthShift)) | s << kStrengthShift);
    return out;
}

// What the lighting reads from a marked pixel.
struct Skin {
    float color[3] = {}, reach[3] = {};  // reach: colour times radius, millimetres
    float strength = 0, thin = 0;
};
inline Skin read(uint32_t word, uint32_t z) {
    const uint32_t p = pixel_payload(word);
    const float mm = radius_mm(p >> kRadiusShift);
    Skin s;
    for (int c = 0; c < 3; ++c) {
        s.color[c] = std::max(static_cast<float>(p >> (5 * c) & 31u) / 31.0f, 1.0f / 31.0f);
        s.reach[c] = s.color[c] * mm;
    }
    s.strength = static_cast<float>(p >> kStrengthShift & kStrengthMask) / 31.0f;
    s.thin = static_cast<float>(z & 255u) / 255.0f;
    return s;
}

}  // namespace kvb::subsurface
