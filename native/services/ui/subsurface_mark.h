// SPDX-License-Identifier: MIT
// kiln.ui: light under the skin, the mark: the game's model G-buffer fragment shaders write Kiln's marker bit and data
// word (vfx/cook/subsurface.h, mark()) for a material that carries Kiln's flag bit. Any other pixel's six targets are bit
// for bit the game's.
//
// The mark changes the values that go into the third and fourth target before the shader's six stores in a row; the
// stores stay where and as they are (1.0's overlay links itself in front of them). It runs over the game's own shader or
// over its glow copy (mesh_glow_patch.h): one combined copy per module, glow first, then the mark.
//
// Matched by shape, refused when unknown, as subsurface_lighting.h. Host tests: tests/subsurface_mark_test.cpp.
#pragma once
#include <cstddef>
#include <cstdint>
#include <vector>

#include "subsurface_lighting.h"

namespace kui::subsurface {

constexpr uint32_t kMarkVersion = 1;

// Fast filter, as lighting_candidate: fs_main with six outputs and material and instance arrays of stride 244 and 128.
bool mark_candidate(const uint32_t* words, size_t count);

// Writes `out` only for Verdict::patched. `info` may be null.
Verdict patch_mark(const uint32_t* words, size_t count, std::vector<uint32_t>* out, Info* info = nullptr);

}  // namespace kui::subsurface
