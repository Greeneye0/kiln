// SPDX-License-Identifier: MIT
// tile_picture.cpp: a mod's PNG as a tile's picture. The shape is cut around the middle, see-through parts get a ground, and a
// file that lies about itself costs nothing. "speed" prints what a full tab of pictures takes.
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <vector>

#include "../tile_picture.h"
#include "stb/stb_image.h"

using kiln::chareditor::tile_picture;
using Bytes = std::vector<uint8_t>;

#define CHECK(x) do { if (!(x)) { std::printf("%s:%d: CHECK(%s)\n", __FILE__, __LINE__, #x); std::exit(1); } } while (0)

namespace {

void be32(Bytes& v, uint32_t x) {
    for (int s = 24; s >= 0; s -= 8) v.push_back(static_cast<uint8_t>(x >> s));
}
void chunk(Bytes& png, const char* type, const Bytes& data) {
    be32(png, static_cast<uint32_t>(data.size()));
    png.insert(png.end(), type, type + 4);
    png.insert(png.end(), data.begin(), data.end());
    be32(png, 0);  // the decoder doesn't look at the sum
}
// RGBA, unpacked zlib blocks.
Bytes png_of(uint32_t w, uint32_t h, const std::function<void(uint32_t, uint32_t, uint8_t*)>& pixel, uint32_t claim_w = 0, uint32_t claim_h = 0) {
    Bytes rows;
    for (uint32_t y = 0; y < h; ++y) {
        rows.push_back(0);
        for (uint32_t x = 0; x < w; ++x) {
            uint8_t p[4]{};
            pixel(x, y, p);
            rows.insert(rows.end(), p, p + 4);
        }
    }
    Bytes z{0x78, 0x01};
    for (size_t at = 0; at < rows.size();) {
        const size_t n = std::min<size_t>(rows.size() - at, 65535);
        z.push_back(at + n == rows.size());
        for (const size_t v : {n, ~n}) z.insert(z.end(), {static_cast<uint8_t>(v), static_cast<uint8_t>(v >> 8)});
        z.insert(z.end(), rows.begin() + static_cast<std::ptrdiff_t>(at), rows.begin() + static_cast<std::ptrdiff_t>(at + n));
        at += n;
    }
    be32(z, 0);
    Bytes png{0x89, 'P', 'N', 'G', '\r', '\n', 0x1a, '\n'}, head;
    be32(head, claim_w ? claim_w : w);
    be32(head, claim_h ? claim_h : h);
    head.insert(head.end(), {8, 6, 0, 0, 0});
    chunk(png, "IHDR", head);
    chunk(png, "IDAT", z);
    chunk(png, "IEND", {});
    return png;
}

// Red all over, green where a 2:3 cut around the middle lies.
void cut(uint32_t w, uint32_t h) {
    const double cw = std::min<double>(w, h * 2 / 3.0), ch = cw * 1.5;
    const Bytes png = png_of(w, h, [&](uint32_t x, uint32_t y, uint8_t* p) {
        const bool in = std::fabs(x + 0.5 - w / 2.0) <= cw / 2 && std::fabs(y + 0.5 - h / 2.0) <= ch / 2;
        p[0] = in ? 0 : 255, p[1] = in ? 255 : 0, p[3] = 255;
    });
    Bytes out;
    CHECK(tile_picture(png.data(), png.size(), 256, 384, out) && out.size() == 256u * 384 * 4);
    for (uint32_t y = 8; y < 376; y += 23)
        for (uint32_t x = 8; x < 248; x += 16) {
            const uint8_t* p = &out[(y * 256 + x) * 4];
            CHECK(p[0] == 0 && p[1] == 255 && p[2] == 0 && p[3] == 255);
        }
}

void bad() {
    const auto grey = [](uint32_t, uint32_t, uint8_t* p) { std::memset(p, 90, 4); };
    Bytes out{1, 2, 3};
    const Bytes good = png_of(20, 30, grey);
    CHECK(!tile_picture(nullptr, 100, 256, 384, out) && !tile_picture(good.data(), 7, 256, 384, out));
    CHECK(!tile_picture(good.data(), good.size(), 0, 384, out) && !tile_picture(good.data(), good.size(), 256, 4096, out));
    const Bytes text(500, 'x');
    CHECK(!tile_picture(text.data(), text.size(), 256, 384, out));
    for (const auto& [w, h] : {std::pair{1025u, 30u}, {30u, 1025u}, {60000u, 60000u}}) {
        const Bytes claims = png_of(20, 30, grey, w, h);
        CHECK(!tile_picture(claims.data(), claims.size(), 256, 384, out));
    }
    CHECK(out.size() == 3);
    // An ordinary one-byte zlib stream. The PNG decoder must bound its
    // scratch allocations too, independently of the input and image sizes.
    const char one[] = "\x78\x01\x01\x01\x00\xfe\xffx\x00\x79\x00\x79";
    int length = 0;
    char* plain = stbi_zlib_decode_malloc_guesssize(one, sizeof(one) - 1, 16, &length);
    CHECK(plain && length == 1 && *plain == 'x');
    stbi_image_free(plain);
    CHECK(!stbi_zlib_decode_malloc_guesssize(one, sizeof(one) - 1, (32 << 20) + 1, &length));
    // Cut off anywhere: refused or read, never past its end.
    for (size_t n = 0; n < good.size(); n += 7) {
        const Bytes part(good.begin(), good.begin() + static_cast<std::ptrdiff_t>(n));
        tile_picture(part.data(), part.size(), 16, 24, out);
    }
}

void see_through() {
    Bytes out;
    Bytes png = png_of(2, 3, [](uint32_t, uint32_t, uint8_t* p) { p[0] = 200; });
    CHECK(tile_picture(png.data(), png.size(), 256, 384, out));
    CHECK(out[0] == 0x18 && out[1] == 0x18 && out[2] == 0x18 && out[3] == 255);
    // Two pixels in one: their middle.
    png = png_of(4, 6, [](uint32_t x, uint32_t, uint8_t* p) { p[0] = x % 2 ? 100 : 200, p[3] = 255; });
    CHECK(tile_picture(png.data(), png.size(), 2, 3, out) && out.size() == 24 && out[0] == 150 && out[1] == 0);
}

void speed() {
    for (const auto& [w, h] : {std::pair{512u, 768u}, {1024u, 1024u}}) {
        const Bytes png = png_of(w, h, [](uint32_t x, uint32_t y, uint8_t* p) {
            p[0] = static_cast<uint8_t>(x * 7 + y), p[1] = static_cast<uint8_t>(x ^ y), p[2] = static_cast<uint8_t>(y * 3), p[3] = 255;
        });
        Bytes out;
        const auto t = std::chrono::steady_clock::now();
        for (int i = 0; i < 39; ++i) CHECK(tile_picture(png.data(), png.size(), 256, 384, out));
        std::printf("39 pictures of %ux%u: %.1f ms\n", w, h, std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t).count());
    }
}

}  // namespace

int main(int argc, char** argv) {
    if (argc > 1 && !std::strcmp(argv[1], "speed")) return speed(), 0;
    for (const auto& [w, h] : {std::pair{300u, 100u}, {100u, 300u}, {512u, 768u}, {1024u, 1024u}, {1u, 1u}}) cut(w, h);
    bad();
    see_through();
    std::puts("tile_picture ok");
}
