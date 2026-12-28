// SPDX-License-Identifier: MIT
// A mod's PNG as the picture of a tile in the game's creator (kiln.character_editor supply_png): decoded, cut to the tile's
// shape around its middle, scaled and made opaque. Nothing is kept on disk and nothing runs before a page is open.
#pragma once

#include <cstddef>
#include <cstdint>
#include <vector>

namespace kiln::chareditor {

inline constexpr uint32_t kMaxPictureEdge = 1024;           // what docs/kiln/modding/cosmetics.md allows
inline constexpr size_t kMaxPictureBytes = 16u << 20;

// width * height * 4 bytes in `out`. False: not a PNG that can be read, or over the limits (told by its header, before
// anything is made for it).
bool tile_picture(const void* png, size_t len, uint32_t width, uint32_t height, std::vector<uint8_t>& out);

}  // namespace kiln::chareditor
