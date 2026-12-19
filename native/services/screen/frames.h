// SPDX-License-Identifier: MIT
// kiln.screen's frames in flight (pass.cpp), the part without Vulkan: which of a swapchain image's frame slots a present records into. No
// Windows, no GPU, so a host test runs it (tests/test_frames.cpp).
//
// A frame slot is what one present records and submits: a command buffer and its fence, the effects' parameters, a timestamp pair and the
// backdrop's exposure read back (chain.cpp). Each swapchain image has kSlotsPerImage of them: image i's are i, i + images, i + 2 * images...
// The swapchain's semaphore that the present waits on stays one per image.
//
// Why more than one: with one slot per image (0.2.0-dev.33.18 and earlier), a present whose image's last frame was still on the GPU waited at most 2 ms
// and then left the frame alone. Such a frame shows the game's own picture: with the backdrop behind Kiln's menu that is the sharp, undimmed
// world for one frame, between blurred ones, a flicker of the whole screen (Mercelin, RTX 5070 Ti, 3 images, FIFO). It happens whenever the
// game queues as many frames ahead of the GPU as the swapchain has images, or the driver hands an image back out of order. With a second
// slot that frame records into the other one, and nothing waits: kiln.ui's overlay waits for its own last frame on an image (up to 100 ms)
// before it draws, which keeps the GPU within one swapchain of frames while Kiln's menu is open, so a second slot is always free then. Only
// with both slots on the GPU (over two swapchains of frames behind, with no overlay) is a frame still left alone after 2 ms.
#pragma once
#include <cstdint>

namespace kscreen {

constexpr uint32_t kSlotsPerImage = 2;
constexpr uint32_t kNoSlot = UINT32_MAX;

// The frame slots of a swapchain of `images` images.
constexpr uint32_t slot_count(uint32_t images) { return images * kSlotsPerImage; }
// Image `image`'s k-th slot.
constexpr uint32_t slot_of(uint32_t image, uint32_t k, uint32_t images) { return image + k * images; }

// The image's slots still marked in flight, oldest submission first (submitted[s]: when slot s was last submitted, growing): the order their
// fences are looked at, so that what those frames measured comes back in the order they were drawn. Writes them to out (room for
// kSlotsPerImage), returns how many.
inline uint32_t busy_slots(uint32_t image, uint32_t images, const uint8_t* in_flight, const uint64_t* submitted, uint32_t* out) {
    uint32_t n = 0;
    for (uint32_t k = 0; k < kSlotsPerImage; ++k) {
        const uint32_t s = slot_of(image, k, images);
        if (!in_flight[s]) continue;
        uint32_t at = n++;
        while (at > 0 && submitted[out[at - 1]] > submitted[s]) {
            out[at] = out[at - 1];
            --at;
        }
        out[at] = s;
    }
    return n;
}

// The slot a frame of `image` records into: the first of its slots not in flight (its own, image, first), kNoSlot when all are.
inline uint32_t free_slot(uint32_t image, uint32_t images, const uint8_t* in_flight) {
    for (uint32_t k = 0; k < kSlotsPerImage; ++k) {
        const uint32_t s = slot_of(image, k, images);
        if (!in_flight[s]) return s;
    }
    return kNoSlot;
}

}  // namespace kscreen
