// SPDX-License-Identifier: MIT
// A mod's PNG (image.cpp png_decode: manifest icons and textures, t_icon_png, t_tex_png, Gate file overrides): a picture over
// 4096x4096 is refused by its header's size, before the decoder makes anything for it. A 16384x16384 one-colour PNG is about
// 1 MB, and decoding it first costs about 2 GiB inside the game.
#include <cstdint>
#include <cstdio>
#include <string>
#include <vector>

#include "assets.h"

static int g_fail = 0;
static void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    if (!ok) ++g_fail;
}

static uint32_t crc32(const uint8_t* p, size_t n) {
    uint32_t c = 0xFFFFFFFFu;
    for (size_t i = 0; i < n; ++i) {
        c ^= p[i];
        for (int k = 0; k < 8; ++k) c = (c >> 1) ^ (0xEDB88320u & (0u - (c & 1u)));
    }
    return ~c;
}
static void be32(std::vector<uint8_t>& v, uint32_t x) {
    for (int s = 24; s >= 0; s -= 8) v.push_back(static_cast<uint8_t>(x >> s));
}
static void chunk(std::vector<uint8_t>& png, const char* type, const std::vector<uint8_t>& data) {
    be32(png, static_cast<uint32_t>(data.size()));
    const size_t at = png.size();
    png.insert(png.end(), type, type + 4);
    png.insert(png.end(), data.begin(), data.end());
    be32(png, crc32(png.data() + at, png.size() - at));
}
// A grey PNG of w x h whose image data is one empty stored zlib block: the header claims the size, the data holds no row.
static std::vector<uint8_t> claimed_png(uint32_t w, uint32_t h) {
    std::vector<uint8_t> png = {0x89, 'P', 'N', 'G', '\r', '\n', 0x1A, '\n'};
    std::vector<uint8_t> ihdr;
    be32(ihdr, w);
    be32(ihdr, h);
    ihdr.insert(ihdr.end(), {8, 0, 0, 0, 0});  // 8 bits, grey, deflate, no filter method change, no interlace
    chunk(png, "IHDR", ihdr);
    chunk(png, "IDAT", {0x78, 0x01, 0x01, 0x00, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x01});
    chunk(png, "IEND", {});
    return png;
}

int main() {
    for (uint32_t side : {4097u, 16384u}) {
        const std::vector<uint8_t> png = claimed_png(side, side);
        ka::Rgba out;
        std::string why;
        const bool ok = ka::png_decode(png.data(), png.size(), &out, &why);
        const std::string what = "a PNG whose header says " + std::to_string(side) + "x" + std::to_string(side) +
                                 " is refused for its size before it is decoded (" + why + ")";
        check(!ok && why == "PNG larger than 4096x4096", what.c_str());
    }
    {
        const std::vector<uint8_t> png = claimed_png(4096, 1);
        ka::Rgba out;
        std::string why;
        ka::png_decode(png.data(), png.size(), &out, &why);
        check(why != "PNG larger than 4096x4096", "a 4096-wide PNG is not refused for its size");
    }
    std::printf("png-decode: %d failures\n", g_fail);
    return g_fail ? 1 : 0;
}
