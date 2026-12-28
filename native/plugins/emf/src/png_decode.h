// SPDX-License-Identifier: MIT
// kiln-emf's own PNG decoder (kiln#498): stb_image (native/third_party/stb, PNG only), so that a picture's pixels go to
// kiln.ui's image_load_rgba. A 0 from kiln.ui then means "no room" (or no memory), never "not a PNG", and a broken file is
// named before any other picture is let go to make room for it.
#pragma once

#include <cstddef>
#include <cstdint>
#include <vector>

namespace kemf {

// The RGBA pixels of a PNG (8 bits a channel). False when it cannot be decoded, or when it is wider or higher than
// max_side (checked before decoding).
bool png_rgba(const uint8_t* data, size_t n, uint32_t max_side, std::vector<uint8_t>* rgba, uint32_t* w, uint32_t* h);

}  // namespace kemf
