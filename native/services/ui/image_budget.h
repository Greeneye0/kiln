// SPDX-License-Identifier: MIT
// kiln.ui: how many overlay images can exist, and how many are uploaded per frame (style.cpp's image registry, vk.cpp's
// descriptor pool). Pure: the host test (tests/image_budget_test.cpp) checks the numbers and the rules, and Kiln.Ui's tests
// read kMaxImages from this file (its item icon cache must stay well under it).
//
// Each image is one texture with one descriptor set from ImGui's Vulkan backend pool. A set the pool cannot give is
// VK_NULL_HANDLE: the old backend marked that texture uploaded and could bind a null set (a crash on some drivers).
// Kiln now stops the backend immediately on any allocation error. The pool remains sized above every image, the atlas
// keeps a reserve, an image
// is drawn only once its set exists (state Ready), and new uploads (a vkQueueSubmit each in the backend's async upload
// ring, never waited for inside present) are spread over frames.
#pragma once
#include <cstddef>
#include <cstdint>

namespace kui::img {

// vk.cpp passes the overlay's existing submission markers to style_frame_begin
// under its draw lock. Renderers without asynchronous draws leave both at zero.
struct FrameProgress {
    uint64_t serial = 0;
    uint64_t completed = 0;  // every submission through this serial is done
};
inline FrameProgress overlay_frame;

constexpr uint32_t kReserved = 64;    // ImGui's own textures: the fonts' atlas and its re-creations
constexpr uint32_t kMaxImages = 960;  // Kiln's images at once (freed ones until destroyed)
// The sets of render textures (render_texture.cpp): each texture is one of the images above, and most take two sets (one
// picture shows, the next one comes in). More are refused (vk_external.h: that texture draws nothing until one is free):
// the pool itself never runs out, which would turn the overlay off for the session.
constexpr uint32_t kTextureSets = 2 * kMaxImages;
constexpr uint32_t kDescriptorPoolSize = kMaxImages + kTextureSets + kReserved;  // ImGui_ImplVulkan_InitInfo's (vk.cpp)
// External textures (vk_external.h: images Kiln samples but does not own, kiln.preview's targets since 0.2.0-dev.32.2) at
// once, released ones until their sets are freed: their descriptor sets come out of kReserved, never out of kMaxImages.
constexpr uint32_t kExternalTextures = 16;
static_assert(kExternalTextures * 2 <= kReserved);  // the fonts' atlas keeps at least half of the reserve
constexpr uint32_t kUploadsPerFrame = 8;        // new textures a frame creates; the rest wait for the next frames


// image_state (kiln_ui.h)
enum State : int32_t {
    kUnknown = 0,  // no such image (never loaded, or freed)
    kWaiting = 1,  // loaded, its texture not uploaded yet (a frame or a few)
    kReady = 2,    // uploaded with its descriptor set: drawn
    kFailed = 3,   // uploaded without a descriptor set (the pool was full): never drawn; free it
};

// Whether one more image may be loaded while `live` images exist and `dying` freed ones still hold their texture.
constexpr bool can_add(size_t live, size_t dying) { return live + dying < kMaxImages; }

// An image's state from its texture: none created yet, the backend's status OK or not, and whether it got a descriptor set.
constexpr State state_of(bool failed, bool created, bool uploaded, bool has_set) {
    if (failed) return kFailed;
    if (!created || !uploaded) return kWaiting;
    return has_set ? kReady : kFailed;
}

// One frame's uploads: calls create(x) for the first kUploadsPerFrame elements of [first, last) that wait(x); returns how
// many it created. The others wait for the next frames.
template <class It, class Waits, class Create>
size_t upload_some(It first, It last, Waits waits, Create create) {
    size_t n = 0;
    for (; first != last && n < kUploadsPerFrame; ++first)
        if (waits(*first)) {
            create(*first);
            ++n;
        }
    return n;
}

}  // namespace kui::img
