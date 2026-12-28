// SPDX-License-Identifier: MIT
// kiln.render v7's world faces (0.2.0-dev.32.16): faces.cpp (batches, the overlay's draw, the GPU objects) and
// faces_depth.cpp (the depth tap on the game's upscaler pass). The pure parts are faces_core.h.
#pragma once
#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>

#include <cstdint>

#include "faces_core.h"
#include "services/kiln_render.h"

namespace kui {
bool render_camera(krender::Camera* out);  // render.cpp: the camera kiln.render's drawing projects with (fresh: true)
}

namespace kui::faces {

// kiln.render v7's table (render.cpp).
KilnResult KILN_CALL create(KilnOwner owner, const KilnRenderFaceBatch* batch, const KilnRenderFace* faces, uint32_t count, KilnHandle* out);
KilnResult KILN_CALL set(KilnHandle batch, const KilnRenderFace* faces, uint32_t count);
KilnResult KILN_CALL options(KilnHandle batch, const KilnRenderFaceBatch* options);
KilnResult KILN_CALL info(KilnHandle batch, KilnRenderFaceInfo* out);
KilnResult KILN_CALL release(KilnHandle batch);
KilnResult KILN_CALL clear(KilnOwner owner);
KilnResult KILN_CALL status(KilnRenderFacesStatus* out);

void ready(const KilnApi* api, KilnOwner owner);  // on_ready: owner retirement, the client world, sigdb, the rows

// ---- vk.cpp: the overlay's frame (present thread, its lock held) ----
struct Frame {
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    PFN_vkGetInstanceProcAddr gipa = nullptr;  // the real ones
    PFN_vkGetDeviceProcAddr gdpa = nullptr;
    VkCommandBuffer commands = VK_NULL_HANDLE;  // begun, before the overlay's render pass
    VkRenderPass pass = VK_NULL_HANDLE;         // the overlay's render pass (one colour attachment)
    VkExtent2D extent{};
    uint32_t output_mode = 0; // overlay_color.h: original SDR / HDR10 PQ / linear scRGB
    uint64_t serial = 0;    // the overlay frame's serial (vk_external.h begin_frame): what use_done answers for
    uint64_t presents = 0;  // kiln.ui's present count (KilnRenderFaceInfo.frame)
};
bool due();                    // batches draw at each frame (ui.h want_draw reads g_faces_demand the same way)
bool prepare(const Frame& f);  // the plan, the uploads, a barrier for the depth copy; true: there are draws
bool samples_depth();          // the prepared frame reads Kiln's depth copy (the submit waits at FRAGMENT_SHADER too)
void record(VkCommandBuffer cb, VkRenderPass pass, VkExtent2D extent);  // inside the overlay's render pass, before ImGui
void after_present();          // retired GPU objects whose frames completed go; the rows when they changed
void device_gone(VkDevice device);  // vk.cpp hk_destroy_device (idle): every GPU object on it goes

// ---- scene_surface.cpp: the scene depth for scene surfaces' test (present thread, vk.cpp's lock held) ----
struct SurfaceDepth {
    VkImage image = VK_NULL_HANDLE;  // transfer source for a requested surface reading
    uint64_t presents = 0;
    VkDescriptorSet set = VK_NULL_HANDLE;  // the copy's set (binding 0: R32 float combined image sampler, FRAGMENT, GENERAL)
    float near_plane = 0, far_plane = 0;   // the game's planes for that frame
    float w = 0, h = 0;                    // the copy's size (the game's render size)
    float jitter_x = 0, jitter_y = 0;      // the frame's validated sub-pixel render jitter (render pixels in [-0.5, +0.5])
};
// This overlay frame's copy of the scene depth: the one faces' draws read (picked the same way, kept until this frame
// completed). False: no copy from the last two frames, or no Vulkan objects on the game's device.
bool surface_depth(const Frame& f, SurfaceDepth* out);

// ---- faces_depth.cpp -> faces.cpp: the game's render thread, inside its command executor ----
// Records the copy of the game's depth (view, SHADER_READ_ONLY_OPTIMAL, R32 float) into Kiln's next depth image, in the
// game's command buffer. False: nothing recorded (no device yet, another device, an image could not be made).
bool copy_depth(VkCommandBuffer cb, VkImageView game_view, const kfaces::DepthFrame& frame, uint32_t seq);
// The tap's state changed (layout checked, hooks in, a fault): the depth row is reported again.
void depth_changed();

}  // namespace kui::faces

namespace kui::faces_depth {
void start(const KilnApi* api, KilnOwner owner);  // ready: reads sigdb's names and checks them (nothing is installed)
void want();                                      // a batch wants depth: installs the links once (any thread)
void wanted(bool on);                             // whether a drawable batch wants depth now: the tap idles without one
void surfaces_wanted(bool on);                    // whether a scene surface tests against the depth now (scene_surface.cpp)
kfaces::DepthState state();
// Why the latest frame had no depth tap ("" when it had one): the upscaler off, a frame skipped, the tap faulted.
void last_skip(char (&out)[128]);
// The game images a mesh can show can be written on this build (sigdb render.scene_picture and its layout).
bool pictures_ok();
}  // namespace kui::faces_depth
