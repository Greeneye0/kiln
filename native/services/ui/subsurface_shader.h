// SPDX-License-Identifier: MIT
// The two patches share one decision and one crash guard. The model copy belongs to mesh_glow_shader.cpp.
#pragma once
#include "fog_shader.h"

namespace kui::subsurface {

// The first valid shader creation decides for the session, before either candidate filter reads code.
bool wanted();
enum class Part { lighting, mark };
struct Shader {
    Part part;
    size_t bytes;
    uint64_t hash;
};
// A Wine export can have a trampoline even when enabling its hook failed.
void incomplete_hooks();
bool can_retry(Part part, VkDevice device, PFN_vkGetDeviceProcAddr gdpa, bool pipeline);
void refused(Part part, const char* why);
void driver_refused(Shader shader, VkResult result);
void patched();

// Only compile when the marker is on disk. Overlapping driver calls keep it until the last returns.
class Attempt {
    bool active_;
public:
    explicit Attempt(Shader shader);
    ~Attempt();
    Attempt(const Attempt&) = delete;
    Attempt& operator=(const Attempt&) = delete;
    explicit operator bool() const { return active_; }
};

// True if handled, false to continue to fog or the driver.
bool create_module(const FogReal& real, VkDevice device, const VkShaderModuleCreateInfo* info,
                   const VkAllocationCallbacks* allocator, VkShaderModule* module, VkResult* result);
bool create_compute(const FogReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                    const VkComputePipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                    VkPipeline* pipelines, VkResult* result);
void forget(VkDevice device, VkShaderModule module);
void forget_device(VkDevice device);
extern std::atomic<bool> watch;
void present();
inline void after_present() {
    if (watch.load(std::memory_order_relaxed)) present();
}

}  // namespace kui::subsurface
