// SPDX-License-Identifier: MIT
// kiln.ui: light under the skin, in the game's own lighting shader (renderer.gpc DeferredLighting, both variants).
//
// The rewriter for one compute shader. A pixel without Kiln's mark (vfx/cook/subsurface.h, kPixelMark) leaves the
// patched shader bit for bit as it leaves the game's: every value the game computes goes through a select or a phi whose
// unmarked side is the game's own value, and nothing the game computes is moved or reordered.
//
// Matches by resource layout and data flow, independent of instruction offsets, ids and hashes. An unknown shape is refused and `out` is
// left alone, so the caller keeps the game's shader.
//
// Plain C++20: no windows.h, no Vulkan, no game memory. Host tests: tests/subsurface_lighting_test.cpp.
#pragma once
#include <cstddef>
#include <cstdint>
#include <vector>

namespace kui::subsurface {

// Bumped when the block or the rewriter changes what the driver is handed (subsurface_shader.cpp records it).
constexpr uint32_t kLightingVersion = 1;

enum class Verdict : uint8_t { patched, not_candidate, refused, malformed };

struct Info {
    Verdict verdict = Verdict::not_candidate;
    char why[160] = "";
};

// Fast filter over the part before the first OpFunction: no allocation, never reads past words[count - 1].
bool lighting_candidate(const uint32_t* words, size_t count);

// Writes `out` only for Verdict::patched. `info` may be null.
Verdict patch_lighting(const uint32_t* words, size_t count, std::vector<uint32_t>* out, Info* info = nullptr);

}  // namespace kui::subsurface
