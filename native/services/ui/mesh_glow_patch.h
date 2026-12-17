// SPDX-License-Identifier: MIT
// kiln.ui: the held-weapon mesh glow's SPIR-V matcher and rewriter (kiln#325).
//
// The game's Model_GBuffer_*GpuCulling2* fragment shaders load each draw's 128-byte keen::RenderInstanceData from a
// StorageBuffer runtime array (ArrayStride 128) and read only bits 0..7 (highlight group) and 24..31 (transparency) of
// member 3 (+40, highlightColorPaletteIndexTransparency), plus bit 0 (vertex/meshlet stage flag) and bits 8..31
// (emissiveFactor RGB) of member 4 (+44, flagsAndEmissiveFactor). That leaves 23 unused zero-initialized bits per
// instance:
//   - member 3 bits  8..23 (16 bits): RGB565 sRGB tint colour (B5 in 8..12, G6 in 13..18, R5 in 19..23; squared -> linear)
//   - member 4 bits  1..7  ( 7 bits): nonlinear HDR intensity (0 = off; 1..127 -> (u/127)^2 * 16.0)
//
// This file structurally matches the unique highlight merge point in Model_GBuffer_*GpuCulling2* fragment shaders (no
// per-build offsets; verifies no instruction reads the 23 reserved bits) and inserts an exposure-compensated Fresnel
// core+rim emissive contribution right after the highlight merge phi:
//     if (glowBits != 0)
//         emissive += rgbLinear * (hdr * (0.35 + 0.65 * (1 - clamp(|dot(N, normalize(V))|, 0, 1))^2) * exposure)
// When glowBits == 0 the branch is skipped and every pixel's output is bit-identical to vanilla.
//
// Plain C++20: no windows.h, no Vulkan, no game memory. mesh_glow_shader.cpp (the Vulkan hooks) calls it on a copy of
// the game's code; host tests (tests/mesh_glow_patch_test.cpp) run it under the sanitizers and validate with spirv-val.
#pragma once
#include <cstddef>
#include <cstdint>
#include <vector>

namespace kui::mesh_glow {

// Bumped when the matcher or inserted SPIR-V changes (keyed in kiln/state/mesh-glow-patch.off).
constexpr uint32_t kPatchVersion = 1;

// RenderInstanceData layout checked structurally in the shader's SPIR-V decorations (never assumed as a raw CPU offset:
// patch() exports the exact member 3 and member 4 byte offsets it verified in the live shader to the CPU upload tap).
// kiln-game-value: kept: structural SPIR-V shape of keen::RenderInstanceData (ArrayStride 128, members 3 and 4) in
//   Model_GBuffer_*GpuCulling2* FS; verified across all 4 G-buffer FS variants on C-27410447; any layout change stops
//   matching cleanly and leaves the game shader untouched.
constexpr uint32_t kInstanceStride = 128;
constexpr uint32_t kMember3Index = 3;
constexpr uint32_t kMember4Index = 4;

// Kiln's own 23-bit glow payload in the unused bits of member 3 (bits 8..23) and member 4 (bits 1..7).
// kiln-game-value: not a game value: Kiln's own bit layout shared by mesh_glow_core.h and the patched fragment shader
constexpr uint32_t kMember3GlowShift = 8;
constexpr uint32_t kMember3GlowMask = 0x00FFFF00u;  // bits 8..23: RGB565 (R5=19..23, G6=13..18, B5=8..12)
constexpr uint32_t kMember4GlowShift = 1;
constexpr uint32_t kMember4GlowBits = 7;
constexpr uint32_t kMember4GlowMax = (1u << kMember4GlowBits) - 1u;  // 127
constexpr uint32_t kMember4GlowMask = kMember4GlowMax << kMember4GlowShift;  // 0x000000FEu (bit 0 untouched!)
constexpr float kMaxHdrIntensity = 16.0f;

enum class Verdict : uint8_t { not_candidate, patched, no_site, ambiguous, reserved_bits, malformed, refused };

struct Info {
    Verdict verdict = Verdict::not_candidate;
    uint32_t sites = 0;
    uint32_t member3_offset = UINT32_MAX;  // verified byte offset of member 3 inside RenderInstanceData (40)
    uint32_t member4_offset = UINT32_MAX;  // verified byte offset of member 4 inside RenderInstanceData (44)
    uint32_t member3_id = 0;
    uint32_t member4_id = 0;
    uint32_t em_phi_id = 0;
    uint32_t exposure_id = 0;
    char why[96] = "";
};

const char* verdict_name(Verdict v);

// Fast preamble-only filter (before the first OpFunction): one Fragment entry point "fs_main", GLSL.std.450 import,
// and an ArrayStride 128 decoration. Zero allocations, never reads past w[n - 1].
bool candidate(const uint32_t* w, size_t n);

// Full structural match and SPIR-V rewrite. `out` is only written on Verdict::patched. `info` may be null.
Verdict patch(const uint32_t* w, size_t n, std::vector<uint32_t>* out, Info* info);

}  // namespace kui::mesh_glow
