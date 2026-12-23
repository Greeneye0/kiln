// SPDX-License-Identifier: MIT
// The swapchain's image list kiln.ui works with, handed to Kiln's own pre-overlay subscriber (kiln.screen) with the frame, past the end of
// KilnUiPreOverlay (frame.size covers this whole struct). The two must draw on the same images: a frame generation mod's vulkan-1.dll answered
// vkGetSwapchainImagesKHR for one swapchain with one list to kiln.ui and another to kiln.screen (KR-JPQD), and the pass turned itself off.
// Kiln's two services only: not part of the kiln.ui ABI, which a subscriber reads as before.
#pragma once
#include <cstdint>

#include "services/kiln_ui.h"

inline constexpr uint32_t kKilnUiPreOverlayListMagic = 0x4B4C5354u;

struct KilnUiPreOverlayList {
    KilnUiPreOverlay frame;
    void* const* images;   // VkImage[image_count]; frame.image is images[frame.image_index]
    uint32_t image_count;
    uint32_t magic;        // kKilnUiPreOverlayListMagic: distinguishes this private extension from future public fields
};
