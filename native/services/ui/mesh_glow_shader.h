// SPDX-License-Identifier: MIT
// kiln.ui: the held-weapon mesh glow's Vulkan hooks (mesh_glow_shader.cpp; kiln#325).
// vk.cpp hands the game these functions alongside the fog shader patch for vkCreateShaderModule and
// vkCreateGraphicsPipelines (proc-address wrappers on Windows, inline hooks on winevulkan exports on Wine),
// and calls mesh_glow_shader_after_present once per present.
#pragma once
#include <atomic>
#include <cstdint>

#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>

namespace kui {

struct MeshGlowReal {
    PFN_vkCreateShaderModule create_shader_module = nullptr;
    PFN_vkCreateGraphicsPipelines create_graphics_pipelines = nullptr;
    PFN_vkGetDeviceProcAddr gdpa = nullptr;
};

// Returns true when `info` was handled as a G-buffer fragment shader candidate (`*out_result` holds the driver result);
// false when the module is not a mesh-glow candidate (caller proceeds to fog_create_shader_module / driver).
bool mesh_glow_create_shader_module(const MeshGlowReal& real, VkDevice device, const VkShaderModuleCreateInfo* info,
                                    const VkAllocationCallbacks* allocator, VkShaderModule* module, VkResult* out_result);

VkResult mesh_glow_create_graphics_pipelines(const MeshGlowReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                           const VkGraphicsPipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                                           VkPipeline* pipelines);

// Removes a destroyed (or reassigned) shader module handle so a driver-reused VkShaderModule handle never matches an
// older patched G-buffer entry.
void mesh_glow_destroy_shader_module(VkDevice device, VkShaderModule module);
void mesh_glow_device_gone(VkDevice device);

extern std::atomic<bool> g_mesh_glow_watch;
void mesh_glow_shader_present();
inline void mesh_glow_shader_after_present() {
    if (g_mesh_glow_watch.load(std::memory_order_relaxed)) mesh_glow_shader_present();
}

}  // namespace kui
