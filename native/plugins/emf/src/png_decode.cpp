// SPDX-License-Identifier: MIT
// kiln-emf's PNG decoder (png_decode.h): stb_image, compiled here for PNGs only, as kiln.ui compiles it (style.cpp).
#include "png_decode.h"

#include <climits>
#include <cstring>
#include <cstdlib>

// stb grows IDAT and inflated scanlines by doubling. A valid 64 MiB input fits even after rounding up,
// and malformed chunk lengths or deflate streams cannot ask for unbounded scratch space.
static void* png_realloc(void* p, size_t bytes) {
    return bytes <= (128u << 20) ? std::realloc(p, bytes) : nullptr;
}
#define STBI_MALLOC(sz) std::malloc(sz)
#define STBI_REALLOC(p, sz) png_realloc(p, sz)
#define STBI_FREE(p) std::free(p)
#define STBI_NO_FAILURE_STRINGS  // stb writes unknown PNG chunk names to a shared static buffer otherwise

#define STB_IMAGE_STATIC
#define STB_IMAGE_IMPLEMENTATION
#define STBI_ONLY_PNG
#define STBI_NO_STDIO
#define STBI_NO_LINEAR
#define STBI_NO_HDR
#if defined(__clang__)
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wunused-function"
#elif defined(__GNUC__)
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wunused-function"
#elif defined(_MSC_VER)
#pragma warning(push)
#pragma warning(disable : 4505)  // unreferenced function with internal linkage (STB_IMAGE_STATIC)
#endif
#include "stb/stb_image.h"
#if defined(__clang__)
#pragma clang diagnostic pop
#elif defined(__GNUC__)
#pragma GCC diagnostic pop
#elif defined(_MSC_VER)
#pragma warning(pop)
#endif

namespace kemf {

bool png_rgba(const uint8_t* data, size_t n, uint32_t max_side, std::vector<uint8_t>* rgba, uint32_t* w, uint32_t* h) {
    rgba->clear();
    *w = *h = 0;
    if (!data || n < 8 || n > static_cast<size_t>(INT_MAX)) return false;
    int x = 0, y = 0, channels = 0;
    if (!stbi_info_from_memory(data, static_cast<int>(n), &x, &y, &channels) || x <= 0 || y <= 0 ||
        static_cast<uint32_t>(x) > max_side || static_cast<uint32_t>(y) > max_side)
        return false;
    stbi_uc* px = stbi_load_from_memory(data, static_cast<int>(n), &x, &y, &channels, 4);
    if (!px) return false;
    if (x <= 0 || y <= 0 || static_cast<uint32_t>(x) > max_side || static_cast<uint32_t>(y) > max_side) {
        stbi_image_free(px);
        return false;
    }
    try {
        rgba->assign(px, px + static_cast<size_t>(x) * static_cast<size_t>(y) * 4);
    } catch (...) {
        stbi_image_free(px);
        rgba->clear();
        return false;
    }
    stbi_image_free(px);
    *w = static_cast<uint32_t>(x);
    *h = static_cast<uint32_t>(y);
    return true;
}

}  // namespace kemf
