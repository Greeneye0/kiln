// SPDX-License-Identifier: MIT
// kiln.ui: transparent materials' hooks in the game's Grid pass (surface_shader.cpp; Kiln 1.0, docs/kiln/modding/materials.md).
// vk.cpp hands the game these functions with the fog and mesh glow shader patches for vkCreateShaderModule,
// vkDestroyShaderModule and vkCreateGraphicsPipelines (proc-address wrappers on Windows, inline hooks on winevulkan's exports
// on Wine), and calls surface_shader_after_present once per present. The graft itself is kiln.vfx's
// (kiln.internal.vfx.surface, native/services/vfx/kiln_vfx_surface_internal.h): kiln.ui hands it a copy of the game's
// shader and the driver what comes back.
#pragma once
#include <atomic>
#include <cstdint>

#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>

namespace kui {

struct SurfaceReal {
    PFN_vkCreateShaderModule create_shader_module = nullptr;
    PFN_vkCreateGraphicsPipelines create_graphics_pipelines = nullptr;  // the next layer (mesh glow's, then the driver)
    PFN_vkGetDeviceProcAddr gdpa = nullptr;
};

// The switch (kiln.json "ui": {"surfacePatch": false}, KILN_SURFACE_PATCH=0) and the state files, read at the first call;
// no table of kiln.vfx is resolved here (that waits for the first candidate shader).
bool surface_shader_on();
// Report a startup switch even when no Vulkan hooks will be installed. Called after services have registered.
void surface_shader_ready();

// True when `info` was the game's Grid fragment shader and kiln.ui handed the driver the grafted one (`*out_result` holds
// the driver's result); false otherwise (the caller goes on to the fog patch or the driver).
bool surface_create_shader_module(const SurfaceReal& real, VkDevice device, const VkShaderModuleCreateInfo* info,
                                  const VkAllocationCallbacks* allocator, VkShaderModule* module, VkResult* out_result);

VkResult surface_create_graphics_pipelines(const SurfaceReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                           const VkGraphicsPipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                                           VkPipeline* pipelines);

// A destroyed (or reassigned) shader module handle: a handle the driver hands out again never matches an older grafted one.
void surface_destroy_shader_module(VkDevice device, VkShaderModule module);
void surface_device_gone(VkDevice device);

extern std::atomic<bool> g_surface_watch;
void surface_shader_present();
inline void surface_shader_after_present() {
    if (g_surface_watch.load(std::memory_order_relaxed)) surface_shader_present();
}

}  // namespace kui
