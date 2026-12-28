// SPDX-License-Identifier: MIT
// kiln.render v6's render textures (render_texture.cpp, 0.2.0-dev.32.14): the overlay frame's calls (vk.cpp).
#pragma once
#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>
#include "render_texture.h"
#include "scene_picture_core.h"

namespace kui::photo { struct Visit; }
namespace kui::rtex {

// The overlay's frame as vk.cpp records it (the present thread, g_mu held).
struct Frame {
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    PFN_vkGetInstanceProcAddr gipa = nullptr;  // the real ones
    PFN_vkGetDeviceProcAddr gdpa = nullptr;
    VkCommandBuffer commands = VK_NULL_HANDLE;  // begun, before the overlay's render pass
    VkImage image = VK_NULL_HANDLE;             // the swapchain image presented, in PRESENT_SRC_KHR
    VkFormat format = VK_FORMAT_UNDEFINED;
    VkColorSpaceKHR colorspace = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
    VkExtent2D extent{};
    VkImageUsageFlags usage = 0;
    uint64_t serial = 0;  // the overlay frame's serial (vk_external.h begin_frame)
    uint64_t presents = 0;
    bool covered = false;  // a pre-overlay subscriber (kiln.screen) drew over the picture this frame
};

// Each overlay frame on the present thread (g_mu held), before the external textures are prepared (f.commands not set
// yet): what the picture allows (capability, refusals), textures of another device end, dropped ones register again.
void frame_begin(const Frame& f);
// Records this frame's due captures into f.commands, before the overlay's render pass; true when it recorded any (the
// submit then waits for the game's semaphores at TRANSFER too, and the swapchain image is back in PRESENT_SRC_KHR).
bool record(const Frame& f);
// The overlay frame `serial` was submitted (or not: nothing recorded in it ran).
void frame_end(uint64_t serial, bool submitted);
// The device goes away (vk.cpp hk_destroy_device, idle, g_mu held): every texture on it ends, its images are destroyed.
void device_gone(VkDevice device);

// ---- world captures (0.2.0-dev.33.x): the scene tap (faces_depth.cpp) on the game's render thread ----
// The colour the game's upscaler pass reads this frame: its view (SHADER_READ_ONLY_OPTIMAL as declared), the render
// size (the used part) and the texture's size and format.
struct WorldSource {
    VkImageView view = VK_NULL_HANDLE;
    uint32_t render_w = 0, render_h = 0, tex_w = 0, tex_h = 0, format = 0;
    uint64_t photo = 0, frame = 0; // carried through the executor, never inferred from its thread
    uint64_t nonce = 0;
    uint64_t second = 0;  // the second view that drew it (0: the player's own)
    bool operator==(const WorldSource&) const = default;
};
// The kept game pictures one pass writes at Kiln's command (scene_picture.h): their images' views as the game resolved
// them after their use was declared, and the pass's depth when one of them takes it.
struct PictureWrites {
    struct Item {
        uint64_t serial = 0;
        KilnHandle texture = 0;
        VkImageView color = VK_NULL_HANDLE, depth = VK_NULL_HANDLE;
        uint32_t width = 0, height = 0;  // the used part
        float window[4]{};               // the part of the view it holds
    } items[kpicture::kWritesAPass];
    uint32_t count = 0;
    uint64_t frame = 0;                  // the game frame whose command buffer they go into
    VkImageView depth = VK_NULL_HANDLE;  // the source, with the colour's render size
    uint32_t depth_w = 0, depth_h = 0;   // its texture's size
};
// The world captures due in the pass being recorded, for the kept pictures: nothing is planned or spent.
struct DuePicture {
    KilnHandle texture = 0;
    float window[4]{};
};
// The size of a live texture of this owner. Any thread.
bool texture_size(KilnOwner owner, KilnHandle texture, uint32_t* width, uint32_t* height);
uint32_t due_pictures(uint64_t view, DuePicture (&out)[kpicture::kWritesAPass]);
// A second view feeds a render texture (part of Kiln: the caller owns the view). Its pictures come from that view's own
// passes only, one a drawing and never on a schedule. A later capture or set of pixels ends it, like any other request.
KilnResult feed(KilnOwner owner, KilnHandle texture, uint64_t view);
bool fed(uint64_t view);        // a texture still takes this view's pictures: without one the view need not be drawn
void unfeed(uint64_t view);
bool view_wanted(uint64_t view);
void view_no_source(uint64_t view, const char* why);
bool camera_source(photo::Visit&, WorldSource&);
// A live texture waits for a world capture (lock-free): the tap reads the colour only then.
bool world_wanted();
bool photo_pass(uint64_t id, uint32_t session, uint64_t frame, bool area_ready = true);
// Records this frame's due world copies into the game's command buffer `cb` (inside its executor, at Kiln's command):
// the number recorded. A copy goes into the texture's image no overlay frame in flight samples; none free: next frame.
// `writes`: the kept game pictures this command fills first, from the same colour.
uint32_t record_world(VkCommandBuffer cb, const WorldSource& src, const PictureWrites& writes = {});
// This game frame has no picture of the world before the HUD (no upscaler pass, a colour the copy does not read):
// waiting world captures are refused with NO_WORLD_SOURCE and `why`.
void world_no_source(const char* why, uint64_t photo = 0);
// The tap's state: `feature` sigdb's render.capture_world resolved; `ok` its layout check, links and run are fine
// (false: world captures are refused with `why`, and the row says so when the feature resolved). Any thread.
void world_source(bool feature, bool ok, const char* why);

// ---- scene surfaces (scene_surface.cpp, the overlay's frame on the present thread) ----
struct SurfaceSource {
    uint64_t tex_id = 0;  // the overlay's external texture set of the picture shown (ImGui's texture layout: binding 0,
                          // a SAMPLED_IMAGE, FRAGMENT; SHADER_READ_ONLY_OPTIMAL): the reader brings its own sampler
    VkFormat format = VK_FORMAT_UNDEFINED;
    VkColorSpaceKHR colorspace = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
    uint32_t width = 0, height = 0;
    uint32_t mip_levels = 1;  // the picture's mip levels (1: a capture or a set without mipmaps; a mod's own pixels
                              // carry their chain, 1.0: the sampler reads it with a real maxLod)
};
// A READY render texture's picture by its handle (texture_create's), its use marked in this overlay frame (its images stay
// until that frame completed). False: nothing to draw (not a render texture, not ready, no picture yet).
bool surface_source(KilnHandle texture, SurfaceSource* out);

}  // namespace kui::rtex
