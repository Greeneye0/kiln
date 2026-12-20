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

#define XXH_INLINE_ALL
#include "../../third_party/xxhash/xxhash.h"
#undef XXH_INLINE_ALL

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
    uint64_t digest = 0;           // validate a reload before displacing another picture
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

// Session-local pixel identity, as for the item storage witness. No digest is saved or supplied by a caller.
inline uint64_t digest(const uint8_t* p, size_t n) { return XXH3_64bits(p, n); }

}  // namespace kui::imgreg

namespace kui {
// style.cpp. Any thread unless said.
// image_load_rgba for an image its owner can refill: wake is told when it is drawn or asked about while parked (or after
// its upload got no descriptor set). 0: refused (as image_load_rgba).
KilnHandle image_load_rgba_reloadable(KilnOwner owner, const uint8_t* rgba, uint32_t w, uint32_t h, imgreg::Wake wake);
// Non-mutating worker probes. Recheck actual eligibility at admission / retirement.
bool image_room();
bool image_has_idle(KilnOwner owner);
// Parks an idle reloadable image of `owner` (unused for kIdleMs and kIdleFrames, failed first then least recently used).
// Returns its handle (0: none idle). Like a freed image, its texture retires after outstanding draws complete.
// It draws nothing until refilled.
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
