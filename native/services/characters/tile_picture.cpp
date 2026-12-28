// SPDX-License-Identifier: MIT
#include "tile_picture.h"

#include <cstdlib>

// The PNG decoder can grow the inflated scanline buffer independently of the
// dimensions. Allow a doubling of the file budget for any one scratch buffer.
namespace {
constexpr size_t kMaxScratch = 2 * kiln::chareditor::kMaxPictureBytes;
void* picture_alloc(size_t n) { return n <= kMaxScratch ? std::malloc(n) : nullptr; }
void* picture_resize(void* p, size_t n) { return n <= kMaxScratch ? std::realloc(p, n) : nullptr; }
}  // namespace

#define STBI_MALLOC picture_alloc
#define STBI_REALLOC picture_resize
#define STBI_FREE std::free
#define STBI_MAX_DIMENSIONS kiln::chareditor::kMaxPictureEdge
#define STB_IMAGE_IMPLEMENTATION
#define STBI_ONLY_PNG
#define STBI_NO_STDIO
#include "stb/stb_image.h"

#include <algorithm>
#include <cmath>
#include <memory>

namespace kiln::chareditor {
namespace {

constexpr uint32_t kGround = 0x18;  // kiln-game-value: not a game value: the dark Kiln puts behind see-through parts

struct Span {
    uint32_t from = 0, to = 0;
};

// The source rows (or columns) each one of the tile's covers: at least one.
std::vector<Span> spans(double start, double step, uint32_t count, uint32_t all) {
    std::vector<Span> v(count);
    for (uint32_t i = 0; i < count; ++i) {
        const double from = start + i * step;
        const auto a = std::min(static_cast<uint32_t>(std::max(from, 0.0)), all - 1);
        v[i] = {a, std::clamp(static_cast<uint32_t>(std::lround(from + step)), a + 1, all)};
    }
    return v;
}

}  // namespace

bool tile_picture(const void* png, size_t len, uint32_t width, uint32_t height, std::vector<uint8_t>& out) {
    if (!png || len < 8 || len > kMaxPictureBytes || !width || !height || width > kMaxPictureEdge || height > kMaxPictureEdge) return false;
    const auto* bytes = static_cast<const stbi_uc*>(png);
    int w = 0, h = 0, n = 0;
    const auto fits = [&] { return w > 0 && h > 0 && w <= static_cast<int>(kMaxPictureEdge) && h <= static_cast<int>(kMaxPictureEdge); };
    if (!stbi_info_from_memory(bytes, static_cast<int>(len), &w, &h, &n) || !fits()) return false;
    struct Free {
        void operator()(stbi_uc* p) const { stbi_image_free(p); }
    };
    const std::unique_ptr<stbi_uc, Free> px(stbi_load_from_memory(bytes, static_cast<int>(len), &w, &h, &n, 4));
    if (!px || !fits()) return false;

    const double cut_w = std::min<double>(w, h * static_cast<double>(width) / height), cut_h = cut_w * height / width;
    const auto xs = spans((w - cut_w) / 2, cut_w / width, width, static_cast<uint32_t>(w));
    const auto ys = spans((h - cut_h) / 2, cut_h / height, height, static_cast<uint32_t>(h));
    out.resize(static_cast<size_t>(width) * height * 4);
    uint8_t* to = out.data();
    for (const Span& y : ys)
        for (const Span& x : xs) {
            uint64_t sum[3]{};
            for (uint32_t v = y.from; v < y.to; ++v) {
                const stbi_uc* p = px.get() + (static_cast<size_t>(v) * static_cast<size_t>(w) + x.from) * 4;
                for (uint32_t u = x.from; u < x.to; ++u, p += 4)
                    for (int c = 0; c < 3; ++c) sum[c] += p[c] * p[3] + (255u - p[3]) * kGround;
            }
            const uint64_t all = static_cast<uint64_t>(y.to - y.from) * (x.to - x.from) * 255;
            for (int c = 0; c < 3; ++c) *to++ = static_cast<uint8_t>((sum[c] + all / 2) / all);
            *to++ = 255;
        }
    return true;
}

}  // namespace kiln::chareditor
