// SPDX-License-Identifier: MIT
// kiln.render v6's render textures (0.2.0-dev.32.14), the pure core: records and their owners, the limits and refusals,
// the capture schedule with its per-frame and per-second budget, the end of textures (release, owner, world, device),
// the capability row, and read-back pixels to 8-bit sRGB RGBA. No Vulkan call, no game memory and no OS call: the glue
// (render_texture.cpp) drives it from the overlay's frame (vk.cpp) and the C table, the host test
// (tests/render_texture_test.cpp) with a fake GPU record. Every function expects the caller's lock (one Core per process).
// The idea of a picture taken from the game's presented frame and shown on a plane in the world follows GreeneyeDS' Town
// Portals (MIT, town-portals-enshrouded): its snapshots and its tile renderer. No code or game value of it is used here.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <array>
#include <deque>
#include <memory>
#include <unordered_map>
#include <utility>
#include <vector>
#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>
#include "services/kiln_caps.h"
#include "services/kiln_render.h"

namespace krtex {

inline constexpr uint32_t kMaxSide = 4096;
inline constexpr uint32_t kOwnerTextures = 16, kTotalTextures = 64;
inline constexpr uint64_t kOwnerBytes = 256ull << 20, kTotalBytes = 512ull << 20;
inline uint32_t bytes_per_pixel(uint32_t format);
inline constexpr uint32_t kFrameCaptures = 4;
inline constexpr uint64_t kFramePixels = 3840ull * 2160;         // destination pixels per overlay frame
inline constexpr uint64_t kSecondPixels = 30ull * 1920 * 1080;   // destination pixels per second, all textures
inline constexpr uint32_t kMinIntervalMs = 16, kMaxIntervalMs = 3600000;
inline constexpr size_t kEndedKept = 256;  // ended records an owner keeps answering until texture_clear (oldest go)

inline constexpr uint32_t kKnownCaptureFlags =
    KILN_RENDER_CAPTURE_REPEAT | KILN_RENDER_CAPTURE_READBACK | KILN_RENDER_CAPTURE_STOP | KILN_RENDER_CAPTURE_WORLD;
// A world capture's pixels (0.2.0-dev.33.x): Kiln's own format, whatever the swapchain: 8-bit RGBA holding sRGB-encoded
// values (drawn like any SDR kiln.ui image, read back unchanged). Two images take turns, each 4 bytes a pixel.
inline constexpr uint32_t kWorldFormat = VK_FORMAT_R8G8B8A8_UNORM;
inline constexpr uint32_t kWorldColorspace = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
inline constexpr uint64_t kWorldWaitMs = 2000;  // kiln-game-value: not a game value: Kiln's wait for a world picture before it refuses
// Pixel upload (1.0, #440): a mod's own pixels (SetPixels/SetPng). The same 8-bit sRGB RGBA a world capture uses
// (sRGB-encoded values in UNORM, drawn like any SDR kiln.ui image), so an upload and a world capture share a
// texture's format rules; an SDR/HDR switch keeps them, as it keeps a world capture's picture.
inline constexpr uint32_t kPixelFormat = VK_FORMAT_R8G8B8A8_UNORM;
inline constexpr uint32_t kPixelColorspace = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
// Which tested numbers an owner is past when a texture, a capture or an upload is asked for. Since 1.0 they warn (the
// glue logs one line a mod, naming the mod and them) and never refuse. kiln.ui's image table (960), a side over kMaxSide
// and the memory of the graphics card and the computer still do.
inline constexpr uint32_t kOverOwnerCount = 1, kOverTotalCount = 2, kOverOwnerBytes = 4, kOverTotalBytes = 8;
inline constexpr uint32_t kKnownSetFlags = KILN_RENDER_TEXTURE_SET_MIPMAPS | KILN_RENDER_TEXTURE_SET_READBACK;

// ---- a picture a mod sets (1.0, #440): its mip chain, made on the caller's thread and outside every lock ----
// sRGB-encoded byte to linear light (the chain averages in linear light: averaging the encoded values directly makes
// far pictures too dark).
inline float decode_srgb(uint8_t v) {
    const float c = v / 255.0f;
    return c <= 0.04045f ? c / 12.92f : std::pow((c + 0.055f) / 1.055f, 2.4f);
}
// Linear light to an sRGB-encoded byte.
inline uint8_t encode_srgb(float linear) {
    const float v = std::clamp(linear, 0.0f, 1.0f);
    const float e = v <= 0.0031308f ? v * 12.92f : 1.055f * std::pow(v, 1.0f / 2.4f) - 0.055f;
    return static_cast<uint8_t>(std::lround(std::clamp(e, 0.0f, 1.0f) * 255.0f));
}
// Both ways as tables: a 4096x4096 picture's chain takes 100 million conversions, a second and more with std::pow.
class SrgbTables {
    static constexpr uint32_t kSteps = 4096;
    std::array<float, 256> linear_{}, from_{};  // from_[v]: the least linear value encode_srgb rounds to v
    std::array<uint8_t, kSteps + 1> start_{};   // the byte of i / kSteps: at most two steps under any value of its interval

public:
    SrgbTables() {
        for (uint32_t v = 0; v < 256; ++v) {
            linear_[v] = decode_srgb(static_cast<uint8_t>(v));
            const float e = (static_cast<float>(v) - 0.5f) / 255.0f;
            from_[v] = !v ? 0.0f : e <= 0.04045f ? e / 12.92f : std::pow((e + 0.055f) / 1.055f, 2.4f);
        }
        uint32_t v = 0;
        for (uint32_t i = 0; i <= kSteps; ++i) {
            while (v < 255 && from_[v + 1] <= static_cast<float>(i) / kSteps) ++v;
            start_[i] = static_cast<uint8_t>(v);
        }
    }
    float linear(uint8_t v) const { return linear_[v]; }
    uint8_t byte(float linear) const {
        const float x = std::clamp(linear, 0.0f, 1.0f);
        uint32_t v = start_[static_cast<uint32_t>(x * kSteps)];
        while (v < 255 && from_[v + 1] <= x) ++v;
        return static_cast<uint8_t>(v);
    }
};
inline const SrgbTables& srgb() {
    static const SrgbTables tables;
    return tables;
}
// The mip chain's level count: 1 for a 1x1, else floor(log2(max(w, h))) + 1 (each level halves, minimum 1 a side).
inline uint32_t mip_levels_of(uint32_t w, uint32_t h) {
    uint32_t n = 1, m = std::max(w, h);
    while (m > 1) {
        m >>= 1;
        ++n;
    }
    return n;
}
// Level `level` of a w x h chain's bytes: max(1, w >> level) x max(1, h >> level) x 4.
inline size_t mip_level_size(uint32_t w, uint32_t h, uint32_t level) {
    const uint32_t lw = std::max(1u, w >> level), lh = std::max(1u, h >> level);
    return size_t(lw) * lh * 4;
}
// The bytes of the first `levels` levels of a w x h chain.
inline size_t mip_chain_bytes(uint32_t w, uint32_t h, uint32_t levels) {
    size_t n = 0;
    for (uint32_t l = 0; l < levels; ++l) n += mip_level_size(w, h, l);
    return n;
}
inline size_t mip_chain_bytes(uint32_t w, uint32_t h) { return mip_chain_bytes(w, h, mip_levels_of(w, h)); }
// What texel i of a side of `dst` covers on the side of `src` texels above it (dst = max(1, src / 2)): two texels, or
// three with an odd side, each by the share it is covered. So no level drops a row or a column, and none shifts.
struct MipSpan {
    uint32_t at = 0, n = 0;
    float share[3] = {};
};
inline MipSpan mip_span(uint32_t i, uint32_t src, uint32_t dst) {
    if (src == 1) return {0, 1, {1.0f, 0, 0}};
    if (src == dst * 2) return {i * 2, 2, {0.5f, 0.5f, 0}};
    const float all = static_cast<float>(src);  // 2 * dst + 1
    return {i * 2, 3, {static_cast<float>(dst - i) / all, static_cast<float>(dst) / all, static_cast<float>(i + 1) / all}};
}
// The next mip level (dw x dh) of an sw x sh RGBA8 sRGB picture: the average in linear light, weighted by alpha, so a
// cut-out's transparent texels pull nothing into its edge; alpha averages as it is. Where every texel is transparent the
// colour is their plain average: the filter that draws the level blends it into the edge beside it, and black there would
// give the dark edge back. dst holds dw * dh * 4 bytes.
inline void mip_half(const uint8_t* src, uint32_t sw, uint32_t sh, uint32_t dw, uint32_t dh, uint8_t* dst) {
    const SrgbTables& t = srgb();
    for (uint32_t y = 0; y < dh; ++y) {
        const MipSpan sy = mip_span(y, sh, dh);
        for (uint32_t x = 0; x < dw; ++x) {
            const MipSpan sx = mip_span(x, sw, dw);
            float weighted[3] = {}, plain[3] = {}, alpha = 0;
            for (uint32_t j = 0; j < sy.n; ++j)
                for (uint32_t i = 0; i < sx.n; ++i) {
                    const uint8_t* p = src + (size_t(sy.at + j) * sw + sx.at + i) * 4;
                    const float share = sy.share[j] * sx.share[i], a = share * static_cast<float>(p[3]);
                    for (int c = 0; c < 3; ++c) {
                        const float v = t.linear(p[c]);
                        weighted[c] += v * a;
                        plain[c] += v * share;
                    }
                    alpha += a;
                }
            uint8_t* q = dst + (size_t(y) * dw + x) * 4;
            for (int c = 0; c < 3; ++c) q[c] = t.byte(alpha > 0 ? weighted[c] / alpha : plain[c]);
            q[3] = static_cast<uint8_t>(std::lround(std::clamp(alpha, 0.0f, 255.0f)));
        }
    }
}

// One picture a mod set. The bytes are shared: texture_read copies them without the lock, whatever ends meanwhile.
struct PixelSet {
    using Bytes = std::shared_ptr<std::vector<uint8_t>>;
    Bytes base;              // level 0: width * height * 4
    Bytes rest;              // the levels after it, one after the other (null: no mipmaps)
    uint32_t levels = 0;     // 0: no picture
    bool readback = false;   // base stays for texture_read while the picture shows
    uint64_t counted = 0;    // against the tested numbers: the image, and the copy read-back keeps
    uint64_t id = 0;         // which set it is (the glue's staging buffer holds the bytes of one)
    explicit operator bool() const { return levels != 0; }
    size_t bytes() const { return (base ? base->size() : 0) + (rest ? rest->size() : 0); }
};
// The set of a w x h picture (rgba: exactly w * h * 4 bytes). Takes long for a big one: never call it with the lock held.
inline PixelSet make_pixel_set(std::vector<uint8_t>&& rgba, uint32_t w, uint32_t h, uint32_t flags) {
    PixelSet s;
    s.readback = (flags & KILN_RENDER_TEXTURE_SET_READBACK) != 0;
    s.levels = (flags & KILN_RENDER_TEXTURE_SET_MIPMAPS) ? mip_levels_of(w, h) : 1;
    s.base = std::make_shared<std::vector<uint8_t>>(std::move(rgba));
    if (s.levels > 1) {
        s.rest = std::make_shared<std::vector<uint8_t>>(mip_chain_bytes(w, h, s.levels) - mip_level_size(w, h, 0));
        const uint8_t* from = s.base->data();
        uint8_t* to = s.rest->data();
        for (uint32_t l = 1; l < s.levels; ++l) {
            mip_half(from, std::max(1u, w >> (l - 1)), std::max(1u, h >> (l - 1)), std::max(1u, w >> l), std::max(1u, h >> l), to);
            from = to;
            to += mip_level_size(w, h, l);
        }
    }
    s.counted = s.bytes() + (s.readback ? s.base->size() : 0);
    return s;
}
// A PNG's size from its header alone; false: not a PNG's start.
inline bool png_size(const uint8_t* png, size_t n, uint32_t* w, uint32_t* h) {
    static constexpr uint8_t kHead[8] = {0x89, 'P', 'N', 'G', '\r', '\n', 0x1a, '\n'};
    if (!png || n < 24 || std::memcmp(png, kHead, 8) != 0 || std::memcmp(png + 12, "IHDR", 4) != 0) return false;
    const auto be = [&](size_t at) { return uint32_t{png[at]} << 24 | uint32_t{png[at + 1]} << 16 | uint32_t{png[at + 2]} << 8 | png[at + 3]; };
    *w = be(16);
    *h = be(20);
    return true;
}

// Copies text into out, cut at cap - 1 bytes (always NUL-terminated).
inline void copy_text(char* out, size_t cap, const char* text) {
    const size_t n = text ? strnlen(text, cap - 1) : 0;
    if (n) std::memcpy(out, text, n);
    out[n] = 0;
}
inline void say(char (&out)[128], const char* text) { copy_text(out, sizeof out, text); }

// What the overlay knows now (the glue fills it at each frame and when the overlay's state changes).
struct Backend {
    bool client = true;         // a game client process (kiln.ui answers for this process)
    uint32_t overlay = 0;       // kui::vk::overlay_vk_state: 0 not drawing yet, 1 drawing with Vulkan, 2 off
    char overlay_why[160] = "";
    bool swapchain = false;     // a drawable swapchain of the game window was seen
    bool readable = true;       // it was created with TRANSFER_SRC usage
    bool blittable = true;      // its format can be blitted from, and to an image of the same format
    uint32_t format = 0, colorspace = 0;
    // world captures (0.2.0-dev.33.x): the pre-HUD source (the scene tap on the game's upscaler pass, faces_depth.cpp)
    bool world = false;         // sigdb's feature render.capture_world, its layout check and the tap's links are fine
    char world_why[128] = "no world capture was asked for yet";  // why not, when !world
};

// Why a world capture cannot be asked for here now (the overlay first, then the source); OK: it can.
inline uint32_t world_refusal(const Backend& b, char (&why)[128]) {
    if (!b.client) {
        say(why, "render textures exist only in a game client");
        return KILN_RENDER_TEXTURE_NO_BACKEND;
    }
    if (b.overlay == 2) {
        std::snprintf(why, sizeof why, "Kiln's overlay does not draw in this session: %.78s",
                      *b.overlay_why ? b.overlay_why : "its drawing is off");
        return KILN_RENDER_TEXTURE_OVERLAY_OFF;
    }
    if (!b.world) {
        std::snprintf(why, sizeof why, "no picture of the world before the HUD: %.86s", b.world_why);
        return KILN_RENDER_TEXTURE_NO_WORLD_SOURCE;
    }
    why[0] = 0;
    return KILN_RENDER_TEXTURE_OK;
}

// Why a pixel upload cannot be asked for here now (1.0). It needs the overlay only. The game's picture is never copied
// for it, so an unreadable or unblittable swapchain (UNREADABLE, FORMAT) does not stop it, as it stops
// a capture of the presented picture. OK: it can.
inline uint32_t upload_refusal(const Backend& b, char (&why)[128]) {
    if (!b.client) {
        say(why, "render textures exist only in a game client");
        return KILN_RENDER_TEXTURE_NO_BACKEND;
    }
    if (b.overlay == 2) {
        std::snprintf(why, sizeof why, "Kiln's overlay does not draw in this session: %.78s",
                      *b.overlay_why ? b.overlay_why : "its drawing is off");
        return KILN_RENDER_TEXTURE_OVERLAY_OFF;
    }
    why[0] = 0;
    return KILN_RENDER_TEXTURE_OK;
}

// Why a texture or a capture cannot be made here now; KILN_RENDER_TEXTURE_OK: it can (or waits for the overlay).
inline uint32_t backend_refusal(const Backend& b, char (&why)[128]) {
    why[0] = 0;
    if (!b.client) {
        say(why, "render textures exist only in a game client");
        return KILN_RENDER_TEXTURE_NO_BACKEND;
    }
    if (b.overlay == 2) {
        std::snprintf(why, sizeof why, "Kiln's overlay does not draw in this session: %.78s",
                      *b.overlay_why ? b.overlay_why : "its drawing is off");
        return KILN_RENDER_TEXTURE_OVERLAY_OFF;
    }
    if (b.swapchain && !b.readable) {
        say(why, "the game's swapchain cannot be copied from (made without TRANSFER_SRC usage: the surface does not offer it)");
        return KILN_RENDER_TEXTURE_UNREADABLE;
    }
    if (b.swapchain && !b.blittable) {
        std::snprintf(why, sizeof why, "the game's picture format (VkFormat %u) cannot be blitted on this GPU", b.format);
        return KILN_RENDER_TEXTURE_FORMAT;
    }
    return KILN_RENDER_TEXTURE_OK;
}

struct CapRow {
    uint32_t state = KILN_CAP_UNAVAILABLE, reason = KILN_CAP_REASON_SERVICE_MISSING;
    char text[192] = "";
};
// ui.render_texture: side, the overlay's drawing, the swapchain's usage and format, in that order.
inline CapRow capability_row(const Backend& b) {
    CapRow r;
    char why[128];
    switch (backend_refusal(b, why)) {
        case KILN_RENDER_TEXTURE_OK:
            if (b.overlay != 1) {
                r.state = KILN_CAP_PENDING;
                r.reason = KILN_CAP_REASON_SESSION;
                std::snprintf(r.text, sizeof r.text, "waiting for Kiln's overlay to start drawing with Vulkan on the game's device");
            } else {
                r.state = KILN_CAP_AVAILABLE;
                r.reason = KILN_CAP_REASON_NONE;
            }
            return r;
        case KILN_RENDER_TEXTURE_NO_BACKEND: r.reason = KILN_CAP_REASON_WRONG_SIDE; break;
        default: r.reason = KILN_CAP_REASON_FAULTED; break;
    }
    r.state = KILN_CAP_UNAVAILABLE;
    std::snprintf(r.text, sizeof r.text, "%s", why);
    return r;
}
// ui.render_texture_upload (1.0): side and the overlay's drawing only. An upload never reads the game's picture, so
// the swapchain's usage and format do not enter this row (upload_refusal). Reported beside ui.render_texture.
inline CapRow upload_capability_row(const Backend& b) {
    CapRow r;
    char why[128];
    switch (upload_refusal(b, why)) {
        case KILN_RENDER_TEXTURE_OK:
            if (b.overlay != 1) {
                r.state = KILN_CAP_PENDING;
                r.reason = KILN_CAP_REASON_SESSION;
                std::snprintf(r.text, sizeof r.text, "waiting for Kiln's overlay to start drawing with Vulkan on the game's device");
            } else {
                r.state = KILN_CAP_AVAILABLE;
                r.reason = KILN_CAP_REASON_NONE;
            }
            return r;
        case KILN_RENDER_TEXTURE_NO_BACKEND: r.reason = KILN_CAP_REASON_WRONG_SIDE; break;
        default: r.reason = KILN_CAP_REASON_FAULTED; break;
    }
    r.state = KILN_CAP_UNAVAILABLE;
    std::snprintf(r.text, sizeof r.text, "%s", why);
    return r;
}

struct Texture {
    KilnRenderPhoto photo{};
    std::shared_ptr<KilnCameraPhoto> camera;
    bool borrowed() const { return photo.state == KILN_PHOTO_SETTLING || photo.state == KILN_PHOTO_RECORDED; }
    KilnHandle handle = 0, image = 0;  // image: its kiln.ui image record (the draws' handle)
    KilnOwner owner = 0;
    uint32_t session = 0;              // the client world it was made in (0: none)
    uint32_t width = 0, height = 0;
    uint32_t state = KILN_RENDER_TEXTURE_WAITING, reason = KILN_RENDER_TEXTURE_OK, refusal = KILN_RENDER_TEXTURE_OK;
    uint32_t requested_format = 0;     // the swapchain when a capture was requested
    bool second_image = false;         // repeated uploads with the same mip count keep two images
    bool capture_buffer = false;       // read-back buffer retained by the current capture record
    // the capture asked for
    bool pending = false, repeat = false, want_pixels = false;
    bool world = false;                // it is a world capture (KILN_RENDER_CAPTURE_WORLD)
    float x0 = 0, y0 = 0, x1 = 1, y1 = 1;
    uint32_t interval_ms = 0;
    uint64_t due_ms = 0, queued_ms = 0;
    uint64_t view = 0;                 // a second view draws its pictures (1.0; 0: none): no schedule and no budget, one
                                       // a drawing of that view, until another request replaces it
    // what the last captures left
    uint32_t format = 0, colorspace = 0;
    bool covered = false;
    uint64_t captures = 0, frame = 0;
    uint64_t recorded = 0;             // the overlay frame that recorded a capture not confirmed yet (frame_end)
    bool recorded_pixels = false, recorded_covered = false;
    uint32_t recorded_format = 0, recorded_colorspace = 0;
    uint64_t recorded_frame = 0;
    uint64_t pixels_serial = 0;        // the confirmed frame whose read-back the buffer holds (ready once done)
    bool last_world = false;           // the last completed capture was a world capture
    // a world capture copied by the game's frame (the scene tap) and not published yet: the copy was recorded while
    // the game built the frame after present `world_presents` (kiln.ui's present count then)
    bool world_pending = false;
    uint64_t world_presents = 0;
    bool world_pixels = false;
    // ---- the pictures a mod set (1.0, #440), one after the other: the newest waits in `queued`, the glue brings the
    // one before it to the GPU in `taken`, and `shown` is what the texture draws (none: a capture's picture, or nothing).
    // What a mod asks (texture_read, texture_reads) answers for `shown` only.
    PixelSet queued, taken, shown;
    bool staged = false;               // all of taken's bytes are in the glue's staging buffer: plan() may record it
    uint64_t set_recorded = 0;         // the overlay frame that recorded taken's copy (0: none, or that frame is over)
    void* gpu = nullptr;               // the glue's GPU record: null until the first capture made it
    uint64_t ended = 0;                // order of ending (0: live)
    char detail[128] = "";
    bool live() const { return state == KILN_RENDER_TEXTURE_WAITING || state == KILN_RENDER_TEXTURE_READY; }
    bool set_waits() const { return queued || taken; }
    // Steady size of the newest request, or the picture still held after a stop or refusal. MemoryBytes
    // reports actual allocations including alignment, staging and old pictures still in flight.
    uint64_t counted_all() const {
        if (!live()) return 0;
        const uint64_t pixels = uint64_t{width} * height;
        const auto capture = [&](bool scene, uint32_t fmt, bool read) {
            const bool same = !shown && last_world == scene && (scene || format == fmt);
            const auto bytes = scene ? 4u : bytes_per_pixel(fmt);
            return pixels * (bytes ? bytes : 8u) * ((scene ? 2u : 1u) + (read || (same && capture_buffer)));
        };
        if (pending) return capture(world, requested_format, want_pixels);
        if (queued || taken) {
            const auto& next = queued ? queued : taken;
            const bool pair = shown.levels == next.levels || (queued && taken.levels == next.levels);
            return next.counted + (pair ? mip_chain_bytes(width, height, next.levels) : 0);
        }
        if (recorded) return capture(false, recorded_format, recorded_pixels);
        if (world_pending) return capture(true, kWorldFormat, world_pixels);
        if (shown) return shown.counted + (second_image ? mip_chain_bytes(width, height, shown.levels) : 0);
        return captures ? capture(last_world, format, capture_buffer) : 0;
    }
};

// One capture or pixel upload to record this frame (upload: the glue copies Texture::taken from its staging buffer
// instead of blitting the game's picture).
struct Job {
    KilnHandle handle = 0;
    uint32_t width = 0, height = 0;
    float x0 = 0, y0 = 0, x1 = 1, y1 = 1;
    bool pixels = false;
    bool world = false;
    bool upload = false;
};
// A world capture published (frame_end): the glue shows the image the copy wrote from now on.
struct Published {
    KilnHandle handle = 0;
    void* gpu = nullptr;
};

// The sampling window of a world copy: the asked part (x0..y1 in 0..1 of the game's render size) of a colour texture of
// tex_w x tex_h whose used part is render_w x render_h (the render size; dynamic resolution may use less than the
// texture). False: nothing to sample (no size, the render size past the texture's).
inline bool world_window(float x0, float y0, float x1, float y1, uint32_t render_w, uint32_t render_h, uint32_t tex_w,
                         uint32_t tex_h, float (&uv)[4]) {
    if (!render_w || !render_h || !tex_w || !tex_h || render_w > tex_w || render_h > tex_h) return false;
    if (!(x1 > x0) || !(y1 > y0)) return false;
    const float sx = static_cast<float>(render_w) / static_cast<float>(tex_w), sy = static_cast<float>(render_h) / static_cast<float>(tex_h);
    uv[0] = std::clamp(x0, 0.0f, 1.0f) * sx;
    uv[1] = std::clamp(y0, 0.0f, 1.0f) * sy;
    uv[2] = std::clamp(x1, 0.0f, 1.0f) * sx;
    uv[3] = std::clamp(y1, 0.0f, 1.0f) * sy;
    return uv[2] > uv[0] && uv[3] > uv[1];
}
// The scene colour formats a world copy reads: linear float colour (R16G16B16A16_SFLOAT on every build measured). A
// depth, integer or packed-UNORM picture is not the linear scene colour the copy encodes: refused, never guessed.
inline bool world_source_format(uint32_t format) {
    switch (format) {
        case VK_FORMAT_R16G16B16A16_SFLOAT: case VK_FORMAT_R32G32B32A32_SFLOAT: case VK_FORMAT_B10G11R11_UFLOAT_PACK32:
            return true;
        default:
            return false;
    }
}
// What the glue frees once nothing in flight uses it: a GPU record, and the kiln.ui image record to free (now).
struct Retired {
    void* gpu = nullptr;
    KilnHandle image = 0;
    KilnHandle texture = 0;
};

// The source rectangle of a capture in pixels of a w x h picture (x0 < x1, y0 < y1, inside it); false: empty.
inline bool source_rect(float x0, float y0, float x1, float y1, uint32_t w, uint32_t h, int32_t (&out)[4]) {
    const auto px = [](float v, uint32_t n) { return static_cast<int32_t>(std::lround(std::clamp(v, 0.0f, 1.0f) * static_cast<float>(n))); };
    out[0] = px(x0, w);
    out[1] = px(y0, h);
    out[2] = px(x1, w);
    out[3] = px(y1, h);
    return out[2] > out[0] && out[3] > out[1];
}

class Core {
    std::unordered_map<KilnHandle, Texture> t_;
    // Scratch under the caller's lock. Reuse capacity across pass recording and execution.
    std::vector<Texture*> due_;
    std::vector<Job> world_jobs_;
    std::unordered_map<KilnHandle, KilnHandle> by_image_;
    std::deque<std::pair<uint64_t, uint64_t>> window_;  // (ms, destination pixels) of the captures of the last second
    uint64_t ended_seq_ = 0, set_seq_ = 0, captures_ = 0, deferred_ = 0;

    uint64_t owner_bytes(KilnOwner o) const {
        uint64_t n = 0;
        for (const auto& [h, t] : t_)
            if (t.owner == o && t.live()) n += t.counted_all();
        return n;
    }
    uint64_t total_bytes() const {
        uint64_t n = 0;
        for (const auto& [h, t] : t_)
            if (t.live()) n += t.counted_all();
        return n;
    }
    uint32_t live_count(KilnOwner o, bool all) const {
        uint32_t n = 0;
        for (const auto& [h, t] : t_)
            if (t.live() && (all || t.owner == o)) ++n;
        return n;
    }
    // The set on its way to the GPU is given up (the glue's staging buffer is free for the next one).
    static void drop_taken(Texture& t) {
        t.taken = {};
        t.staged = false;
        t.set_recorded = 0;
    }
    // Ends a live texture (terminal state, reason, words); its GPU record and image go to `out`.
    void end_locked(Texture& t, uint32_t state, uint32_t reason, const char* why, std::vector<Retired>& out) {
        if (!t.live() && t.state != KILN_RENDER_TEXTURE_UNAVAILABLE) return;
        t.state = state;
        t.reason = reason;
        say(t.detail, why);
        t.pending = t.repeat = t.want_pixels = false;
        t.world_pending = false;
        t.view = 0;
        drop_taken(t);
        t.queued = t.shown = {};
        if (t.camera) t.camera->picture = {};
        t.ended = ++ended_seq_;
        if (t.gpu || t.image) out.push_back({t.gpu, t.image, t.handle});
        if (t.image) by_image_.erase(t.image);
        t.gpu = nullptr;
        t.image = 0;
        trim_ended(t.owner);
    }
    void trim_ended(KilnOwner owner) {
        size_t n = 0;
        uint64_t oldest = UINT64_MAX;
        KilnHandle drop = 0;
        for (const auto& [h, t] : t_)
            if (t.owner == owner && t.ended) {
                ++n;
                if (t.ended < oldest) oldest = t.ended, drop = h;
            }
        if (n > kEndedKept && drop) t_.erase(drop);
    }
    uint64_t window_pixels(uint64_t now) {
        while (!window_.empty() && now - window_.front().first >= 1000) window_.pop_front();
        uint64_t n = 0;
        for (const auto& [ms, px] : window_) n += px;
        return n;
    }

public:
    // A texture for `owner` (0: Kiln's own). Refusals still make a record (FAILED or UNAVAILABLE with its reason and words), so the caller
    // always gets a handle it can ask. make_image(width, height) makes its kiln.ui image record (0: none, kiln.ui is full).
    // Since 1.0 the four count and memory limits are tested numbers, not refusals: `over` (optional) gets the kOver*
    // bits this texture puts the owner past and the texture is made anyway (the glue logs one line a mod naming them).
    // What still fails: kiln.ui's image table (960) and, at the size check above, a side over kMaxSide.
    template <typename MakeImage>
    KilnResult create(KilnHandle handle, KilnOwner owner, uint32_t w, uint32_t h, uint32_t session, const Backend& b,
                      MakeImage&& make_image, uint32_t* over = nullptr) {
        if (over) *over = 0;
        if (!handle || w < 1 || h < 1 || w > kMaxSide || h > kMaxSide) return KILN_ERR_INVALID_ARGUMENT;
        Texture t;
        t.handle = handle;
        t.owner = owner;
        t.session = session;
        t.width = w;
        t.height = h;
        // a picture that cannot be copied (UNREADABLE, FORMAT) is said at once, as before 1.0; the texture is made all the
        // same: a mod's own pixels and the world's picture do not need it
        const uint32_t refusal = backend_refusal(b, t.detail);
        t.reason = refusal;
        const auto fail = [&](uint32_t reason, const char* why) {
            t.state = KILN_RENDER_TEXTURE_FAILED;
            t.reason = reason;
            say(t.detail, why);
            t.ended = ++ended_seq_;
        };
        if (refusal == KILN_RENDER_TEXTURE_NO_BACKEND || refusal == KILN_RENDER_TEXTURE_OVERLAY_OFF) {
            t.state = KILN_RENDER_TEXTURE_UNAVAILABLE;
            t.ended = ++ended_seq_;
        } else {
            if (over) {
                if (live_count(owner, false) + 1 > kOwnerTextures) *over |= kOverOwnerCount;
                if (live_count(owner, true) + 1 > kTotalTextures) *over |= kOverTotalCount;
            }
            if (!(t.image = make_image(w, h))) {
                fail(KILN_RENDER_TEXTURE_IMAGE_LIMIT, "kiln.ui holds 960 overlay images already: free some first");
            } else {
                by_image_[t.image] = handle;
            }
        }
        t_[handle] = t;
        if (t.ended) trim_ended(owner);
        return KILN_OK;
    }

    // texture_capture: validates, then queues (replacing a waiting or repeating request, and a mod's own picture still
    // on its way: the later request wins) or refuses with a reason. `over` (optional) gets the kOver* bits the memory of
    // the read-back asked for puts the owner past (a warning since 1.0, never a refusal).
    KilnResult capture(KilnHandle handle, const KilnRenderCapture* r, uint64_t now, const Backend& b, uint32_t* over = nullptr) {
        if (over) *over = 0;
        if (!r || r->size < sizeof(KilnRenderCapture) || (r->flags & ~kKnownCaptureFlags) || r->reserved) return KILN_ERR_INVALID_ARGUMENT;
        auto it = t_.find(handle);
        if (it == t_.end()) return KILN_ERR_NOT_FOUND;
        Texture& t = it->second;
        if (t.borrowed()) {
            t.refusal = KILN_RENDER_TEXTURE_PHOTO_BUSY;
            return KILN_ERR_UNAVAILABLE;
        }
        if (r->flags & KILN_RENDER_CAPTURE_STOP) {
            t.pending = t.repeat = false;
            t.view = 0;
            t.refusal = KILN_RENDER_TEXTURE_OK;
            return KILN_OK;
        }
        float x0 = r->x0, y0 = r->y0, x1 = r->x1, y1 = r->y1;
        if (x0 == 0 && y0 == 0 && x1 == 0 && y1 == 0) x1 = y1 = 1;
        const auto unit = [](float v) { return std::isfinite(v) && v >= 0 && v <= 1; };
        if (!unit(x0) || !unit(y0) || !unit(x1) || !unit(y1) || x1 <= x0 || y1 <= y0) return KILN_ERR_INVALID_ARGUMENT;
        const bool repeat = (r->flags & KILN_RENDER_CAPTURE_REPEAT) != 0;
        if (repeat && (r->interval_ms < kMinIntervalMs || r->interval_ms > kMaxIntervalMs)) return KILN_ERR_INVALID_ARGUMENT;
        const bool world = (r->flags & KILN_RENDER_CAPTURE_WORLD) != 0;
        char why[128];
        // a world capture does not read the swapchain: only the overlay (which publishes and draws it) and the source count
        uint32_t refusal = !t.live() ? (t.reason ? t.reason : static_cast<uint32_t>(KILN_RENDER_TEXTURE_RELEASED))
                           : world   ? world_refusal(b, why)
                                     : backend_refusal(b, why);
        t.refusal = refusal;
        if (refusal != KILN_RENDER_TEXTURE_OK) {
            if (t.live()) say(t.detail, why);
            return KILN_ERR_UNAVAILABLE;
        }
        t.pending = true;
        t.view = 0;
        t.queued = {};
        if (!t.set_recorded) drop_taken(t);  // one recorded in the frame under way shows until this capture is in
        t.repeat = repeat;
        t.world = world;
        t.want_pixels = (r->flags & KILN_RENDER_CAPTURE_READBACK) != 0;
        t.requested_format = b.format;
        if (over) {
            if (owner_bytes(t.owner) > kOwnerBytes) *over |= kOverOwnerBytes;
            if (total_bytes() > kTotalBytes) *over |= kOverTotalBytes;
        }
        t.x0 = x0, t.y0 = y0, t.x1 = x1, t.y1 = y1;
        t.interval_ms = repeat ? r->interval_ms : 0;
        t.due_ms = t.queued_ms = now;
        if (t.reason == KILN_RENDER_TEXTURE_OK) t.detail[0] = 0;
        return KILN_OK;
    }

    // A second view feeds the texture from now on (its owner drives the drawing): the newest request, like a capture.
    KilnResult feed(KilnHandle handle, uint64_t view, uint64_t now, const Backend& b) {
        Texture* t = find(handle);
        if (!t) return KILN_ERR_NOT_FOUND;
        if (!view) return KILN_ERR_INVALID_ARGUMENT;
        KilnRenderCapture r{};
        r.size = sizeof r;
        r.flags = KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_REPEAT;
        r.interval_ms = kMinIntervalMs;
        if (const KilnResult rc = capture(handle, &r, now, b); rc != KILN_OK) return rc;
        t->view = view;
        return KILN_OK;
    }
    void unfeed(uint64_t view) {
        for (auto& [h, t] : t_)
            if (view && t.view == view) t.pending = t.repeat = false, t.view = 0;
    }
    bool fed(uint64_t view) const {
        for (const auto& [h, t] : t_)
            if (view && t.live() && t.view == view) return true;
        return false;
    }
    // A pass of `view` has a texture to fill now.
    bool view_wanted(uint64_t view) const {
        for (const auto& [h, t] : t_)
            if (view && t.live() && t.view == view && t.pending) return true;
        return false;
    }
    // This drawing of the view left nothing to copy. The view stays bound: its next drawing tries again.
    void view_no_source(uint64_t view, const char* why) {
        for (auto& [h, t] : t_)
            if (view && t.live() && t.view == view)
                std::snprintf(t.detail, sizeof t.detail, "no picture from the second view: %.90s", why ? why : "");
    }

    // texture_set_pixels and texture_set_png (1.0, #440) in two steps, so the big work between them (decoding, the copy,
    // the mip chain: make_pixel_set) runs without the lock. First whether a set is possible here now, and the texture's
    // size. KILN_ERR_INVALID_ARGUMENT: an unknown flag; KILN_ERR_NOT_FOUND: an unknown handle; KILN_ERR_UNAVAILABLE: not
    // live, or no upload here (reason and detail say why).
    KilnResult can_set(KilnHandle handle, uint32_t flags, const Backend& b, uint32_t* w = nullptr, uint32_t* h = nullptr) {
        if (flags & ~kKnownSetFlags) return KILN_ERR_INVALID_ARGUMENT;
        if (auto* t = find(handle); t && t->borrowed()) {
            t->refusal = KILN_RENDER_TEXTURE_PHOTO_BUSY;
            return KILN_ERR_UNAVAILABLE;
        }
        auto it = t_.find(handle);
        if (it == t_.end()) return KILN_ERR_NOT_FOUND;
        Texture& t = it->second;
        if (!t.live()) {
            t.refusal = t.reason ? t.reason : static_cast<uint32_t>(KILN_RENDER_TEXTURE_RELEASED);
            return KILN_ERR_UNAVAILABLE;
        }
        char why[128];
        t.refusal = upload_refusal(b, why);
        if (t.refusal != KILN_RENDER_TEXTURE_OK) {
            say(t.detail, why);
            return KILN_ERR_UNAVAILABLE;
        }
        if (w) *w = t.width;
        if (h) *h = t.height;
        return KILN_OK;
    }
    // Then the picture (make_pixel_set of the texture's size) is the newest one: it waits for the overlay's frames and
    // takes the place of one still waiting, at that one's place in the row, and of a waiting or repeating capture. The
    // picture that shows stays until this one does. `over` (optional): the kOver* bits its memory puts the owner past.
    KilnResult set_pixels(KilnHandle handle, PixelSet&& set, uint64_t now, const Backend& b, uint32_t* over = nullptr) {
        if (over) *over = 0;
        if (const KilnResult rc = can_set(handle, 0, b); rc != KILN_OK) return rc;
        Texture& t = t_.find(handle)->second;
        if (!set || !set.base || set.base->size() != size_t{t.width} * t.height * 4) return KILN_ERR_INVALID_ARGUMENT;
        const bool in_row = t.queued || (t.taken && !t.set_recorded);
        std::swap(t.queued, set);  // the one it replaces is the caller's now: freeing a big one takes a while too
        t.queued.id = ++set_seq_;
        t.pending = t.repeat = t.want_pixels = false;  // one recorded already is an older picture: it may show until this does
        t.view = 0;
        t.due_ms = now;
        if (!in_row) t.queued_ms = now;
        if (over) {
            if (owner_bytes(t.owner) > kOwnerBytes) *over |= kOverOwnerBytes;
            if (total_bytes() > kTotalBytes) *over |= kOverTotalBytes;
        }
        if (t.reason == KILN_RENDER_TEXTURE_OK) t.detail[0] = 0;
        return KILN_OK;
    }
    // The textures whose newest picture the glue copies into a staging buffer next, longest waiting first. None while
    // kFrameCaptures of them have theirs in one already and wait for plan(): those buffers would only pile up.
    std::vector<KilnHandle> to_stage() const {
        std::vector<const Texture*> row;
        size_t ready = 0;
        for (const auto& [h, t] : t_) {
            if (!t.live()) continue;
            if (t.staged) ++ready;
            else if (t.set_waits()) row.push_back(&t);
        }
        std::sort(row.begin(), row.end(), [](const Texture* a, const Texture* b) {
            return a->queued_ms != b->queued_ms ? a->queued_ms < b->queued_ms : a->handle < b->handle;
        });
        row.resize(std::min(row.size(), ready < kFrameCaptures ? kFrameCaptures - ready : 0));
        std::vector<KilnHandle> out;
        for (const Texture* t : row) out.push_back(t->handle);
        return out;
    }
    // The picture to copy: the one begun (a newer one waits behind it, so a mod that sets one every frame still gets
    // pictures on the screen), else the newest. Null: none.
    PixelSet* take(KilnHandle handle) {
        Texture* t = find(handle);
        if (!t || !t->live() || t->staged) return nullptr;
        if (!t->taken) t->taken = std::exchange(t->queued, {});
        return t->taken ? &t->taken : nullptr;
    }
    // All of its bytes are in the staging buffer: plan() may record it, and only what texture_read needs is kept.
    void set_staged(KilnHandle handle) {
        Texture* t = find(handle);
        if (!t || !t->taken) return;
        t->staged = true;
        t->taken.rest = nullptr;
        if (!t->taken.readback) t->taken.base = nullptr;
    }
    // It cannot be brought to the GPU (FORMAT, GPU_MEMORY): that set is refused, and the picture that shows stays.
    void set_failed(KilnHandle handle, uint32_t reason, const char* why) {
        Texture* t = find(handle);
        if (!t || !t->live()) return;
        drop_taken(*t);
        refuse(handle, reason, why);
    }
    // Words for texture_info's detail (a PNG of another size: both sizes).
    void detail(KilnHandle handle, const char* text) {
        if (Texture* t = find(handle); t && t->live()) say(t->detail, text);
    }
    // A request is refused with this reason and these words; what shows, and what waits, stays.
    void refuse(KilnHandle handle, uint32_t reason, const char* why) {
        Texture* t = find(handle);
        if (!t || !t->live()) return;
        t->refusal = reason;
        say(t->detail, why);
    }
    // The glue recorded the copy into overlay frame `serial`: it takes its share of the second's budget like a capture.
    void set_recorded(KilnHandle handle, uint64_t serial, uint64_t now) {
        Texture* t = find(handle);
        if (!t || !t->live() || !t->taken) return;
        t->set_recorded = serial;
        window_.push_back({now, uint64_t{t->width} * t->height});
    }
    // Overlay frame `serial` is over. Submitted: the pictures recorded in it show from now on (the glue swaps to their
    // images: the handles returned). Not submitted: they are recorded again, unless a capture asked for since replaces them.
    std::vector<KilnHandle> set_publish(uint64_t serial, uint64_t presents, bool submitted, uint64_t now) {
        std::vector<KilnHandle> out;
        for (auto& [h, t] : t_) {
            if (!t.live() || !t.set_recorded || t.set_recorded != serial) continue;
            t.set_recorded = 0;
            if (!submitted) {
                if (t.pending) drop_taken(t);
                else t.due_ms = now;
                continue;
            }
            t.second_image = t.shown.levels == t.taken.levels;
            t.capture_buffer = false;
            t.shown = std::exchange(t.taken, {});
            if (t.camera) t.camera->picture = {};
            t.staged = false;
            t.state = KILN_RENDER_TEXTURE_READY;
            t.reason = KILN_RENDER_TEXTURE_OK;
            t.detail[0] = 0;
            t.format = kPixelFormat;
            t.colorspace = kPixelColorspace;
            t.covered = false;
            t.last_world = false;
            t.pixels_serial = 0;
            t.frame = presents;
            if (t.queued) t.queued_ms = now;  // it stood behind this one: from here on it has a place of its own
            out.push_back(h);
        }
        return out;
    }
    // What the texture shows now (texture_reads' content, 1.0): Empty when it is not live or holds no picture yet,
    // else Pixels (a mod's set), World (a world capture) or Picture (a capture of the presented picture).
    uint32_t content_of(KilnHandle handle) const {
        auto it = t_.find(handle);
        if (it == t_.end()) return KILN_RENDER_TEXTURE_CONTENT_EMPTY;
        const Texture& t = it->second;
        if (!t.live() || t.state != KILN_RENDER_TEXTURE_READY) return KILN_RENDER_TEXTURE_CONTENT_EMPTY;
        if (t.shown) return KILN_RENDER_TEXTURE_CONTENT_PIXELS;
        return t.last_world ? KILN_RENDER_TEXTURE_CONTENT_WORLD : KILN_RENDER_TEXTURE_CONTENT_PICTURE;
    }
    // The captures and pixel uploads to record in this overlay frame: due ones, oldest first, within kFrameCaptures
    // and kFramePixels (the oldest always goes, if the second's budget has room) and kSecondPixels. Uploads wait their
    // turn in the same budget (1.0), once their bytes are in a staging buffer. The second's budget is first come, first
    // served: while the oldest waiting one does not fit it, no younger one goes (else a stream of small repeating
    // captures could keep a larger one waiting for ever); it fits within a second. `now` in ms.
    std::vector<Job> plan(uint64_t now, KilnHandle photo = 0) {
        std::vector<Job> jobs;
        plan_kind(now, false, photo, 0, false, jobs);
        return jobs;
    }
    // The world captures to record in the game's frame now (the scene tap's executor link): the same budget, shared
    // with the overlay's captures and uploads (the second's window), and the per-call limits. A texture whose last
    // world copy is not published yet waits (one copy per texture between two presents: a second upscaler pass in the
    // same game frame copies nothing). An upload is never a world job.
    // `view`: the second view whose pass this is (0: the player's own). Only the textures that view feeds, and those
    // outside the budgets: the view's owner decides how often it is drawn.
    // Both world calls return scratch valid until the next world call under the same lock.
    const std::vector<Job>& plan_world(uint64_t now, KilnHandle photo = 0, uint64_t view = 0) {
        plan_kind(now, true, photo, view, false, world_jobs_);
        return world_jobs_;
    }
    // The textures such a plan would copy, without spending anything of the budgets (kept game pictures are picked
    // while the pass is recorded, before the executor's plan).
    const std::vector<Job>& peek_world(uint64_t now, uint64_t view) {
        plan_kind(now, true, 0, view, true, world_jobs_);
        return world_jobs_;
    }

private:
    void plan_kind(uint64_t now, bool world, KilnHandle photo, uint64_t view, bool peek, std::vector<Job>& jobs) {
        // a world copy on its way shows first: its frame and this one would both change what the texture draws
        const auto upload = [&](const Texture& t) { return !world && t.staged && !t.set_recorded && !t.world_pending; };
        jobs.clear();
        auto& due = due_;
        due.clear();
        // A second view sets its own cadence even if the overlay skipped a present.
        const bool independent = peek && view;
        for (auto& [h, t] : t_) {
            if (!t.live() || (!independent && t.due_ms > now)) continue;
            const bool capture = t.pending && t.world == world && t.view == view && !t.recorded && (independent || !t.world_pending) &&
                                 (!photo || (world && t.handle == photo));
            if (capture || upload(t)) due.push_back(&t);
        }
        std::sort(due.begin(), due.end(), [](const Texture* a, const Texture* b) {
            return a->queued_ms != b->queued_ms ? a->queued_ms < b->queued_ms : a->handle < b->handle;
        });
        uint64_t frame = 0, second = window_pixels(now);
        for (Texture* t : due) {
            const uint64_t px = view ? 0 : uint64_t{t->width} * t->height;
            if (jobs.size() >= kFrameCaptures || second + px > kSecondPixels) break;
            if (!jobs.empty() && frame + px > kFramePixels) continue;  // first in the next frame
            frame += px;
            second += px;
            jobs.push_back({t->handle, t->width, t->height, t->x0, t->y0, t->x1, t->y1, t->want_pixels, world,
                            upload(*t)});
        }
        if (!peek && jobs.size() < due.size()) ++deferred_;
    }

public:
    // The scene tap recorded world job `handle` in the game's frame while kiln.ui's present count was `presents`.
    void world_recorded(KilnHandle handle, uint64_t presents, uint64_t now, bool pixels) {
        auto it = t_.find(handle);
        if (it == t_.end() || !it->second.live() || !it->second.world) return;
        Texture& t = it->second;
        t.world_pending = true;
        t.world_presents = presents;
        t.world_pixels = pixels;
        ++captures_;
        if (t.view) {
            t.due_ms = t.queued_ms = now;
            return;
        }
        window_.push_back({now, uint64_t{t.width} * t.height});
        if (t.repeat) {
            t.due_ms = now + t.interval_ms;
            t.queued_ms = t.due_ms;
        } else {
            t.pending = false;
        }
    }
    // Overlay frame `serial`, drawn at kiln.ui's present count `presents`, is over. Submitted: every world copy recorded
    // before that present is published (that frame waited for the game's present, so the copy ran before it on the GPU,
    // and frames after it sample the new picture; read-back pixels count once `serial` completed). Not submitted: they
    // wait for the next frame.
    template<class Claim>
    std::vector<Published> world_publish(uint64_t serial, uint64_t presents, bool submitted, Claim claim) {
        std::vector<Published> out;
        if (!submitted) return out;
        for (auto& [h, t] : t_) {
            if (!t.world_pending || !t.live() || t.world_presents >= presents) continue;
            if (t.camera) {
                // Allocate before claiming. Everything after a winning claim is
                // committed under the same texture lock, without a retry.
                if (t.borrowed()) out.reserve(t_.size());
                if (!claim(t)) continue;
                t.camera->picture = {};
            }
            t.world_pending = false;
            ++t.captures;
            t.frame = presents;
            t.capture_buffer = t.world_pixels || (t.last_world && t.capture_buffer);
            t.format = kWorldFormat;
            t.colorspace = kWorldColorspace;
            t.covered = false;
            t.last_world = true;
            t.pixels_serial = t.world_pixels ? serial : 0;
            t.state = KILN_RENDER_TEXTURE_READY;
            t.reason = KILN_RENDER_TEXTURE_OK;
            t.detail[0] = 0;
            t.shown = {};  // the mod's own picture before it; a newer one that waits still comes
            out.push_back({h, t.gpu});
        }
        return out;
    }
    std::vector<Published> world_publish(uint64_t serial, uint64_t presents, bool submitted) {
        return world_publish(serial, presents, submitted, [](Texture&) { return true; });
    }
    // World copies recorded but not published (an overlay frame must be drawn to publish them).
    bool world_unpublished() const {
        for (const auto& [h, t] : t_)
            if (t.live() && t.world_pending) return true;
        return false;
    }
    // Live textures waiting for a world capture (the scene tap runs only while one does).
    bool world_wanted() const {
        for (const auto& [h, t] : t_)
            if (t.live() && t.pending && t.world && !t.view) return true;
        return false;
    }
    // When the next world capture is due (ms; UINT64_MAX: none waits): the scene tap writes its command only from then
    // (a capture repeating each second costs the game's frame nothing in between).
    uint64_t world_due() const {
        uint64_t due = UINT64_MAX;
        for (const auto& [h, t] : t_)
            if (t.live() && t.pending && t.world && !t.view && !t.world_pending) due = std::min(due, t.due_ms);
        return due;
    }
    // World captures due for longer than `wait_ms` and never recorded (the game drew no upscaler pass meanwhile: the main
    // menu, a loading screen; or the tap's command never reached the executor) are dropped as world_no_source does. The
    // number dropped.
    uint32_t world_stale(uint64_t now, uint64_t wait_ms, const char* why) {
        uint32_t n = 0;
        for (auto& [h, t] : t_) {
            if (!t.live() || !t.pending || !t.world || t.view || t.world_pending || t.due_ms + wait_ms > now) continue;
            t.pending = t.repeat = false;
            t.refusal = KILN_RENDER_TEXTURE_NO_WORLD_SOURCE;
            std::snprintf(t.detail, sizeof t.detail, "no picture of the world before the HUD: %.86s", why ? why : "");
            ++n;
        }
        return n;
    }
    // The game's frame has no pre-HUD picture (no upscaler pass: anti-aliasing that does not upscale, or a colour the copy
    // does not read): waiting world captures are dropped with NO_WORLD_SOURCE (a repeat too: never a fallback to the
    // presented picture). The mod asks again once the setting changed.
    void world_no_source(const char* why) {
        for (auto& [h, t] : t_) {
            if (!t.live() || !t.pending || !t.world || t.view) continue;
            t.pending = t.repeat = false;
            t.refusal = KILN_RENDER_TEXTURE_NO_WORLD_SOURCE;
            std::snprintf(t.detail, sizeof t.detail, "no picture of the world before the HUD: %.86s", why ? why : "");
        }
    }

    // The glue recorded job `handle` into overlay frame `serial` (present count `frame`) from a picture of this format.
    void recorded(KilnHandle handle, uint64_t serial, uint64_t frame, uint64_t now, uint32_t format, uint32_t colorspace,
                  bool covered, bool pixels) {
        auto it = t_.find(handle);
        if (it == t_.end() || !it->second.live()) return;
        Texture& t = it->second;
        t.recorded = serial;
        t.recorded_frame = frame;
        t.recorded_format = format;
        t.recorded_colorspace = colorspace;
        t.recorded_covered = covered;
        t.recorded_pixels = pixels;
        window_.push_back({now, uint64_t{t.width} * t.height});
        ++captures_;
        if (t.repeat) {
            t.due_ms = now + t.interval_ms;
            t.queued_ms = t.due_ms;
        } else {
            t.pending = false;
        }
    }
    // A job the glue could not record: the capture is dropped with this refusal (FORMAT, UNREADABLE), or the texture fails
    // (GPU_MEMORY, ended to `out`).
    void job_failed(KilnHandle handle, uint32_t reason, const char* why, std::vector<Retired>& out) {
        auto it = t_.find(handle);
        if (it == t_.end() || !it->second.live()) return;
        Texture& t = it->second;
        if (reason == KILN_RENDER_TEXTURE_GPU_MEMORY) {
            end_locked(t, KILN_RENDER_TEXTURE_FAILED, reason, why, out);
            return;
        }
        t.pending = t.repeat = false;
        t.refusal = reason;
        say(t.detail, why);
    }
    // Overlay frame `serial` is over: submitted, its captures count (READY from now: later frames on the queue see them);
    // not submitted, they never ran and wait for the next frame.
    void frame_end(uint64_t serial, bool submitted, uint64_t now) {
        for (auto& [h, t] : t_) {
            if (!t.recorded || t.recorded != serial) continue;
            t.recorded = 0;
            if (!t.live()) continue;
            if (!submitted) {
                if (t.set_waits()) continue;  // a mod's own picture set since then is the later request
                if (!t.repeat) t.pending = true;
                t.due_ms = t.queued_ms = now;
                continue;
            }
            ++t.captures;
            if (t.camera) t.camera->picture = {};
            t.capture_buffer = t.recorded_pixels || (!t.last_world && t.recorded_format == t.format &&
                               t.recorded_colorspace == t.colorspace && t.capture_buffer);
            t.last_world = false;
            t.frame = t.recorded_frame;
            t.format = t.recorded_format;
            t.colorspace = t.recorded_colorspace;
            t.covered = t.recorded_covered;
            if (t.recorded_pixels) t.pixels_serial = serial;
            t.state = KILN_RENDER_TEXTURE_READY;
            t.reason = KILN_RENDER_TEXTURE_OK;
            t.detail[0] = 0;
            t.shown = {};  // the mod's own picture before it; a newer one that waits still comes
        }
    }
    // The swapchain's picture is now of this format: READY textures captured in another one stop drawing until captured
    // again. A world capture's picture and a mod's own pixels (1.0) are format-independent and survive the switch.
    void picture(uint32_t format, uint32_t colorspace) {
        for (auto& [h, t] : t_)
            if (t.state == KILN_RENDER_TEXTURE_READY && !t.last_world && !t.shown &&
                (t.format != format || t.colorspace != colorspace)) {
                t.state = KILN_RENDER_TEXTURE_WAITING;
                t.reason = KILN_RENDER_TEXTURE_PICTURE_CHANGED;
                t.pixels_serial = 0;
                say(t.detail, "the game's picture format changed since the capture (SDR and HDR): capture it again");
            }
    }
    // The game's picture can be copied now (a new swapchain): textures that were made while it could not no longer say so.
    void picture_works(const Backend& b) {
        char why[128];
        if (backend_refusal(b, why) != KILN_RENDER_TEXTURE_OK) return;
        for (auto& [h, t] : t_)
            if (t.state == KILN_RENDER_TEXTURE_WAITING && (t.reason == KILN_RENDER_TEXTURE_UNREADABLE || t.reason == KILN_RENDER_TEXTURE_FORMAT)) {
                t.reason = KILN_RENDER_TEXTURE_OK;
                t.detail[0] = 0;
            }
    }

    Texture* find(KilnHandle handle) {
        auto it = t_.find(handle);
        return it == t_.end() ? nullptr : &it->second;
    }
    // The texture a kiln.ui image record belongs to (live ones only).
    Texture* by_image(KilnHandle image) {
        auto it = by_image_.find(image);
        return it == by_image_.end() ? nullptr : find(it->second);
    }

    KilnResult release(KilnHandle handle, std::vector<Retired>& out) {
        auto it = t_.find(handle);
        if (it == t_.end()) return KILN_ERR_NOT_FOUND;
        end_locked(it->second, KILN_RENDER_TEXTURE_ENDED, KILN_RENDER_TEXTURE_RELEASED, "the texture was released", out);
        return KILN_OK;
    }
    // texture_clear (forget: also the owner's ended records) and the owner's retirement.
    void end_owner(KilnOwner owner, uint32_t reason, bool forget, std::vector<Retired>& out) {
        for (auto& [h, t] : t_)
            if (t.owner == owner)
                end_locked(t, KILN_RENDER_TEXTURE_ENDED, reason,
                           reason == KILN_RENDER_TEXTURE_OWNER ? "its mod unloaded" : "the texture was released", out);
        if (forget) std::erase_if(t_, [&](const auto& kv) { return kv.second.owner == owner; });
    }
    // The client world `session` started (started) or stops. Started: textures of another world end, and those made
    // outside a world (session 0: the main menu) join this one. Stopping: this world's textures end.
    void world(uint32_t session, bool started, std::vector<Retired>& out) {
        for (auto& [h, t] : t_) {
            if (!t.live()) continue;
            if (started && !t.session) t.session = session;
            else if (started ? t.session != session : t.session == session)
                end_locked(t, KILN_RENDER_TEXTURE_ENDED, KILN_RENDER_TEXTURE_WORLD,
                           "the client world it was made in ended (left the game, joined another)", out);
        }
    }
    // Ends the live textures whose GPU record `match` names (a device that goes away or is replaced).
    template <typename Match>
    void end_gpu(Match&& match, const char* why, std::vector<Retired>& out) {
        for (auto& [h, t] : t_)
            if (t.live() && t.gpu && match(t.gpu)) end_locked(t, KILN_RENDER_TEXTURE_ENDED, KILN_RENDER_TEXTURE_DEVICE, why, out);
    }

    // texture_info. pixels(texture): its read-back pixels are readable now (the frame that copied them completed and no
    // newer copy into the same buffer is under way).
    template <typename Pixels>
    KilnResult info(KilnHandle handle, KilnRenderTextureInfo* out, Pixels&& pixels) const {
        if (!out || out->size < sizeof(KilnRenderTextureInfo)) return KILN_ERR_INVALID_ARGUMENT;
        const auto it = t_.find(handle);
        if (it == t_.end()) return KILN_ERR_NOT_FOUND;
        const Texture& t = it->second;
        const uint32_t size = out->size;
        std::memset(out, 0, sizeof *out);
        out->size = size;
        out->state = t.state;
        out->reason = t.reason;
        out->width = t.width;
        out->height = t.height;
        out->format = t.format;
        out->refusal = t.refusal;
        const auto flag = [](bool on, uint32_t bit) { return on ? bit : 0u; };
        out->flags = flag(t.pending || t.set_waits(), KILN_RENDER_TEXTURE_PENDING) | flag(t.repeat, KILN_RENDER_TEXTURE_REPEATING) |
                     flag(t.covered && t.captures, KILN_RENDER_TEXTURE_COVERED) |
                     // a capture's read-back once its frame completed; a mod's own pixels once it showed (the copy is kept)
                     flag((t.live() && t.pixels_serial && pixels(t)) || (t.live() && t.shown.readback),
                          KILN_RENDER_TEXTURE_PIXELS) |
                     flag(t.captures && t.last_world, KILN_RENDER_TEXTURE_WORLD_CAPTURE);  // the picture held, not the request
        out->captures = t.captures;
        out->frame = t.frame;
        std::snprintf(out->detail, sizeof out->detail, "%s", t.detail);
        return KILN_OK;
    }
    KilnResult status(KilnRenderTextureStatus* out, const Backend& b, uint64_t bytes_held) const {
        if (!out || out->size < sizeof(KilnRenderTextureStatus)) return KILN_ERR_INVALID_ARGUMENT;
        const uint32_t size = out->size;
        std::memset(out, 0, sizeof *out);
        out->size = size;
        const CapRow row = capability_row(b);
        out->available = row.state == KILN_CAP_AVAILABLE;
        for (const auto& [h, t] : t_)
            if (t.live()) {
                ++out->live;
                if (t.pending || t.set_waits()) ++out->pending;
            }
        out->bytes = bytes_held;
        out->captures = captures_;
        out->deferred = deferred_;
        copy_text(out->detail, sizeof out->detail, row.text);
        return KILN_OK;
    }
    // A capture or a pixel upload is due now (not recorded yet).
    bool any_due(uint64_t now) const {
        for (const auto& [h, t] : t_)
            if (t.live() && ((t.pending && !t.world && !t.recorded && !t.world_pending && t.due_ms <= now) ||
                             (t.set_waits() && !t.set_recorded && t.due_ms <= now) || t.world_pending))
                return true;
        return false;
    }
    // Ends one live texture for `reason` (RELEASED: release; DEVICE: its picture was on its way on a device that is gone).
    void end(KilnHandle handle, uint32_t reason, const char* why, std::vector<Retired>& out) {
        if (Texture* t = find(handle); t && t->live()) end_locked(*t, KILN_RENDER_TEXTURE_ENDED, reason, why, out);
    }
    template <typename F>
    void each_live(F&& f) {
        for (auto& [h, t] : t_)
            if (t.live()) f(t);
    }
    // When the next capture is due (ms; UINT64_MAX: none waits). The overlay draws a frame at a present from then on.
    // A world capture waiting for the game's frame needs an overlay frame only once it is stale (world_stale refuses it);
    // one copied and not published needs one now.
    uint64_t next_due() const {
        uint64_t due = UINT64_MAX;
        for (const auto& [h, t] : t_) {
            if (!t.live()) continue;
            if (t.world_pending) due = 0;
            else if (t.view) continue;  // its owner draws it: nothing goes stale while the view rests
            else if (t.pending && t.world) due = std::min(due, t.due_ms + kWorldWaitMs);
            else if ((t.pending && !t.recorded) || (t.set_waits() && !t.set_recorded)) due = std::min(due, t.due_ms);
        }
        return due;
    }
    size_t size() const { return t_.size(); }
};

// ---- read-back pixels to 8-bit sRGB RGBA ----
// Bytes a pixel of a swapchain format Kiln copies takes; 0: not one Kiln copies (those swapchains refuse captures).
inline uint32_t bytes_per_pixel(uint32_t format) {
    switch (format) {
        case VK_FORMAT_B8G8R8A8_UNORM: case VK_FORMAT_B8G8R8A8_SRGB: case VK_FORMAT_R8G8B8A8_UNORM: case VK_FORMAT_R8G8B8A8_SRGB:
        case VK_FORMAT_A2B10G10R10_UNORM_PACK32: case VK_FORMAT_A2R10G10B10_UNORM_PACK32:
            return 4;
        case VK_FORMAT_R16G16B16A16_SFLOAT:
            return 8;
        default:
            return 0;
    }
}
// (encode_srgb sits above with the pixel upload helpers: the read-back conversions and mip_half encode with it.)
// SMPTE ST 2084 (PQ) code value 0..1 to cd/m².
inline float pq_to_nits(float e) {
    constexpr float m1 = 2610.0f / 16384.0f, m2 = 2523.0f / 4096.0f * 128.0f, c1 = 3424.0f / 4096.0f,
                    c2 = 2413.0f / 4096.0f * 32.0f, c3 = 2392.0f / 4096.0f * 32.0f;
    const float p = std::pow(std::clamp(e, 0.0f, 1.0f), 1.0f / m2);
    return 10000.0f * std::pow(std::max(p - c1, 0.0f) / (c2 - c3 * p), 1.0f / m1);
}
inline float half_to_float(uint16_t h) {
    const uint32_t sign = (h >> 15) & 1, exp = (h >> 10) & 0x1f, mant = h & 0x3ff;
    float v;
    if (exp == 0) v = std::ldexp(static_cast<float>(mant), -24);
    else if (exp == 31) v = mant ? 0.0f : 65504.0f;  // NaN reads as black, infinity as the largest value
    else v = std::ldexp(static_cast<float>(mant | 0x400), static_cast<int>(exp) - 25);
    return sign ? -v : v;
}
// Graphics white for HDR pictures, as kiln.screen reads them (screen.md): 203 cd/m² is SDR white; scRGB 1.0 is 80 cd/m².
inline constexpr float kSdrWhiteNits = 203.0f, kScRgbNits = 80.0f;

// Converts one row-major picture (pitch bytes per row) of `format` in `colorspace` to RGBA8 sRGB, alpha 255. HDR10 (PQ,
// BT.2020 primaries converted to sRGB's) and scRGB are mapped with SDR white at 203 cd/m² and clipped above it (no tone
// mapping: highlights clip); 10-bit sRGB keeps its encoded values.
inline bool to_rgba8(uint32_t format, uint32_t colorspace, const uint8_t* src, size_t pitch, uint32_t w, uint32_t h, uint8_t* dst) {
    if (!src || !dst || !bytes_per_pixel(format) || pitch < size_t{w} * bytes_per_pixel(format)) return false;
    const bool pq = colorspace == VK_COLOR_SPACE_HDR10_ST2084_EXT;
    for (uint32_t y = 0; y < h; ++y) {
        const uint8_t* row = src + y * pitch;
        uint8_t* o = dst + size_t{y} * w * 4;
        for (uint32_t x = 0; x < w; ++x, o += 4) {
            o[3] = 255;
            switch (format) {
                case VK_FORMAT_B8G8R8A8_UNORM: case VK_FORMAT_B8G8R8A8_SRGB:
                    o[0] = row[x * 4 + 2], o[1] = row[x * 4 + 1], o[2] = row[x * 4 + 0];
                    break;
                case VK_FORMAT_R8G8B8A8_UNORM: case VK_FORMAT_R8G8B8A8_SRGB:
                    o[0] = row[x * 4 + 0], o[1] = row[x * 4 + 1], o[2] = row[x * 4 + 2];
                    break;
                case VK_FORMAT_A2B10G10R10_UNORM_PACK32: case VK_FORMAT_A2R10G10B10_UNORM_PACK32: {
                    uint32_t v;
                    std::memcpy(&v, row + x * 4, 4);
                    float c[3] = {static_cast<float>(v & 0x3ff) / 1023.0f, static_cast<float>((v >> 10) & 0x3ff) / 1023.0f,
                                  static_cast<float>((v >> 20) & 0x3ff) / 1023.0f};
                    if (format == VK_FORMAT_A2R10G10B10_UNORM_PACK32) std::swap(c[0], c[2]);  // bits 0..9 are blue there
                    if (!pq) {
                        for (int i = 0; i < 3; ++i) o[i] = static_cast<uint8_t>(std::lround(c[i] * 255.0f));
                        break;
                    }
                    float l[3];  // linear BT.2020 relative to SDR white, then BT.709 primaries (ITU-R BT.2087)
                    for (int i = 0; i < 3; ++i) l[i] = pq_to_nits(c[i]) / kSdrWhiteNits;
                    o[0] = encode_srgb(1.6605f * l[0] - 0.5876f * l[1] - 0.0728f * l[2]);
                    o[1] = encode_srgb(-0.1246f * l[0] + 1.1329f * l[1] - 0.0083f * l[2]);
                    o[2] = encode_srgb(-0.0182f * l[0] - 0.1006f * l[1] + 1.1187f * l[2]);
                    break;
                }
                case VK_FORMAT_R16G16B16A16_SFLOAT: {
                    uint16_t v[4];
                    std::memcpy(v, row + x * 8, 8);
                    const float scale = colorspace == VK_COLOR_SPACE_EXTENDED_SRGB_LINEAR_EXT ? kScRgbNits / kSdrWhiteNits : 1.0f;
                    for (int i = 0; i < 3; ++i) o[i] = encode_srgb(half_to_float(v[i]) * scale);
                    break;
                }
                default:
                    return false;
            }
        }
    }
    return true;
}

}  // namespace krtex
