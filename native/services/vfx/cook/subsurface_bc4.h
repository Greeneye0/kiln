// SPDX-License-Identifier: MIT
// A mask and a thickness share one BC4 channel. At a sharp edge a plain 0..255 palette
// would round 32 (full strength, thick) to 36 and let light through.
#pragma once
#include <algorithm>
#include <cstdint>
#include <cstdlib>
#include <cstring>

#include "bc7enc/rgbcx.h"
#include "subsurface.h"

namespace kvb {

inline void encode_subsurface_bc4(uint8_t* out, const uint8_t* rgba) {
    constexpr int full = static_cast<int>(255 * subsurface::kMapFull + 0.5f);
    int lo = 255, hi = 0, inside_lo = full, inside_hi = full;
    for (int i = 0; i < 16; ++i) {
        const int x = rgba[i * 4];
        lo = std::min(x, lo);
        hi = std::max(x, hi);
        if (x != 0) inside_lo = std::min(x, inside_lo);
        if (x != 255) inside_hi = std::max(x, inside_hi);
    }
    // On one side only, full (if present) is already an endpoint.
    if (hi <= full || lo >= full) return rgbcx::encode_bc4(out, rgba, 4);

    // Mixed block. BC4's six-step mode gives two extra exact values, 0 and 255.
    // The mask occupies 32 codes, thinness about seven times as many. Compare
    // errors in those two units and never collapse a 90% mask into full strength.
    constexpr int thick_end = static_cast<int>(255 * subsurface::kMapThin);
    constexpr int partial = (full * 9 + 5) / 10;
    int best = 16 * 255 * 255 * 49 + 1;
    const auto try_range = [&](int a, int b) {
        int palette[8] = {a, b, 0, 0, 0, 0, 0, 255};
        for (int j = 1; j <= 4; ++j) palette[j + 1] = ((5 - j) * a + j * b + 2) / 5;
        int error = 0;
        uint64_t indices = 0;
        for (int i = 0; i < 16; ++i) {
            const int x = rgba[i * 4];
            int nearest = -1;
            for (int j = 0; j < 8; ++j) {
                const int q = palette[j];
                if (x <= full && q > thick_end) continue;
                if (x >= thick_end + 2 && q < thick_end + 2) continue;
                if (x == full && q < full) continue;
                if (nearest < 0 || std::abs(q - x) < std::abs(palette[nearest] - x)) nearest = j;
            }
            if (nearest < 0 || (x <= partial && palette[nearest] >= full)) return;
            const int delta = (palette[nearest] - x) * (x < full ? 7 : 1);
            error += delta * delta;
            indices |= static_cast<uint64_t>(nearest) << (3 * i);
        }
        if (error >= best) return;
        best = error;
        out[0] = static_cast<uint8_t>(a);
        out[1] = static_cast<uint8_t>(b);
        std::memcpy(out + 2, &indices, 6);
    };
    try_range(inside_lo, full);
    if (best == 0) return;
    if (inside_hi != full) {
        try_range(full, inside_hi);
        try_range(inside_lo, inside_hi);
    }
    // Where both edges cross, give partial and full their own neighbouring
    // entries. 29..59 yields 29,35,41,... and 26..71 yields 26,35,44,...
    // 35 is still full and thick, even with interpolation rounded up.
    try_range(partial, partial + 5 * (thick_end - partial));
    try_range(partial - 3, partial - 3 + 5 * (thick_end - partial + 3));
}

}  // namespace kvb
