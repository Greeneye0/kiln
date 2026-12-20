// SPDX-License-Identifier: MIT
// kiln.ui's image registry, its private calls for reloadable images (style.cpp has the registry, image_registry_core.h its
// rules; game_art.cpp's pictures are its reloadable images). Nothing here is ABI: KilnUiApi's image_state still answers
// unknown, waiting, ready or failed (image_budget.h), and a parked image answers waiting.
//
// A reloadable image is one whose owner can give the same pixels again: kiln.ui may then release the texture of one that
// was not drawn or asked about for a while (its owner asks, image_park_idle) and keep its handle, size and opaque bounds
// for the session. Drawn or asked about while parked it draws nothing (its place, as an image still uploading) and its
// owner is told (Wake) to refill it with the same pixels (image_refill_rgba checks the size and a digest of them, so a
// handle never shows another picture).
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "kiln_api.h"
#include "image_budget.h"

namespace kui::imgreg {

// An image not drawn or asked about for at least this long and this many overlay frames may be parked by its owner. Kept
// well above a frame or a blink of the UI, so pictures in use stay loaded; parking happens only when the owner needs room.
constexpr uint64_t kIdleMs = 2000;
constexpr uint64_t kIdleFrames = 30;
// A parked (or failed) reloadable image drawn or asked about tells its owner at most this often.
constexpr uint64_t kWakeGapMs = 250;

// Called outside the registry's lock, on the thread that drew or asked (the render thread, or any thread for image_state),
// with the image's handle. It must not block, and must not call back into the registry while its own lock is held.
using Wake = void (*)(KilnHandle image);

enum class Residency : uint8_t {
    unknown = 0,   // no such image (never loaded, or freed)
    resident = 1,  // has its texture, or its pixels wait for their upload
    parking = 2,   // parked: its old texture is still being destroyed (it still costs its slot)
    parked = 3,    // parked: no texture, no pixels, no slot; its record stays
};

enum class Refill : uint8_t {
    ok = 0,           // its pixels wait for their upload again (or its texture was still whole and stays)
    unknown = 1,      // no such image (freed)
    mismatch = 2,     // not the same size or pixels: refused for good (a handle never shows another picture)
    room = 3,         // the overlay's images are full: try again later
    unsupported = 4,  // not a reloadable image
};

// What the registry holds for an image now, without counting as a use (image_peek).
struct Peek {
    Residency residency = Residency::unknown;
    int32_t state = img::kUnknown;  // the published state (image_budget.h)
    bool reloadable = false;
};

// Counts and bytes (image_stats): records kept for the session versus what holds GPU or CPU memory now.
struct Stats {
    size_t live = 0;           // records (every handle not freed)
    size_t parked = 0;         // ... of them parked (metadata only)
    size_t textured = 0;       // ... holding a texture (resident or parking)
    size_t pending = 0;        // ... whose pixels wait for an upload
    size_t dying = 0;          // freed images whose texture the backend has not destroyed yet
    size_t slots = 0;          // what admission counts against img::kMaxImages
    size_t pending_bytes = 0;  // pixels waiting for upload (the registry's copies)
    size_t texture_bytes = 0;  // w * h * 4 of every texture held (the GPU image; ImGui also keeps a CPU copy of a live one)
    size_t record_bytes = 0;   // the records themselves (sizeof each record, without the map's nodes)
    uint64_t parks = 0, refills = 0, wakes = 0, uploads = 0;  // since start
};

// A digest of pixels: a refill must give the same one (64-bit, not a security measure: the owner is kiln.ui itself).
inline uint64_t digest(const uint8_t* p, size_t n) {
    uint64_t h = 0x9E3779B97F4A7C15ull ^ (n * 0xFF51AFD7ED558CCDull);
    size_t i = 0;
    for (; i + 8 <= n; i += 8) {
        uint64_t v;
        std::memcpy(&v, p + i, 8);
        h ^= v * 0xC2B2AE3D27D4EB4Full;
        h = (h << 31) | (h >> 33);
        h *= 0x9E3779B97F4A7C15ull;
    }
    for (; i < n; ++i) h = (h ^ p[i]) * 0x100000001B3ull;
    h ^= h >> 33;
    h *= 0xFF51AFD7ED558CCDull;
    return h ^ (h >> 33);
}

}  // namespace kui::imgreg

namespace kui {
// style.cpp. Any thread unless said.
// image_load_rgba for an image its owner can refill: wake is told when it is drawn or asked about while parked (or after
// its upload got no descriptor set). 0: refused (as image_load_rgba).
KilnHandle image_load_rgba_reloadable(KilnOwner owner, const uint8_t* rgba, uint32_t w, uint32_t h, imgreg::Wake wake);
// Parks the reloadable image of `owner` drawn or asked about longest ago, if it was not for kIdleMs and kIdleFrames and is
// drawable now: its handle (0: none idle). Its texture goes at the next frame (a freed image's way); it draws nothing
// until refilled.
KilnHandle image_park_idle(KilnOwner owner);
// A reloadable image whose upload got no descriptor set (state failed) gives its texture back and is parked, so its owner
// can refill it later under the same handle. False: not such an image.
bool image_park_failed(KilnHandle image);
// The same pixels again for a parked reloadable image (w * h * 4 bytes, copied): uploaded within the per-frame budget.
imgreg::Refill image_refill_rgba(KilnHandle image, const uint8_t* rgba, uint32_t w, uint32_t h);
// What the registry holds for an image, without counting as a use or telling its owner.
imgreg::Peek image_peek(KilnHandle image);
imgreg::Stats image_stats();
}  // namespace kui
