// SPDX-License-Identifier: MIT
// Red-first host regression suite for kiln#214: async multi-buffered ImGui Vulkan texture uploads.
// Exercises production imgui_impl_vulkan.cpp + vk.cpp slices over a strict fake Vulkan driver.
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <mutex>
#include <set>
#include <type_traits>
#include <unordered_map>
#include <vector>

#include "../imgui_vulkan_memory.h"
#include "../vk_memory_budget.h"
#include "../vk_external.h"
#include "../vk_swap_resources.h"
#include "../vk_present.h"
#include "../overlay_color.h"
#include "../overlay_guard.h"
#include "../image_budget.h"
#include "../pre_overlay_list.h"
#include "services/kiln_render.h"
#include "../../../third_party/imgui/backends/imgui_impl_vulkan.cpp"
#include "imgui_internal.h"

namespace kui::upscale::reentry {
inline bool inside() { return false; }
}
namespace kui::stages {
unsigned losses{};
void invalidate(uint32_t why) { if (why == KILN_RENDER_STAGES_DEVICE) ++losses; }
}
namespace kui {
void upscale_device_destroy(VkDevice) {}
}

namespace kui::faces {
struct Frame {
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    PFN_vkGetInstanceProcAddr gipa = nullptr;
    PFN_vkGetDeviceProcAddr gdpa = nullptr;
    VkCommandBuffer commands = VK_NULL_HANDLE;
    VkRenderPass pass = VK_NULL_HANDLE;
    VkExtent2D extent{};
    uint32_t output_mode = 0;
    uint64_t serial = 0;
    uint64_t presents = 0;
};
bool due() { return false; }
bool prepare(const Frame&) { return false; }
bool samples_depth() { return false; }
void record(VkCommandBuffer, VkRenderPass, VkExtent2D) {}
void device_gone(VkDevice) {}
void after_present() {}
} // namespace kui::faces

namespace kui::rtex {
KilnResult KILN_CALL texture_photo(KilnOwner, KilnHandle, const KilnRenderCapture*, KilnRenderPhoto*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL camera_photo(KilnOwner, KilnHandle, const KilnCameraPhotoRequest*, KilnCameraPhoto*) { return KILN_ERR_UNAVAILABLE; }
struct Frame {
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    PFN_vkGetInstanceProcAddr gipa = nullptr;
    PFN_vkGetDeviceProcAddr gdpa = nullptr;
    VkCommandBuffer commands = VK_NULL_HANDLE;
    VkImage image = VK_NULL_HANDLE;
    VkFormat format = VK_FORMAT_UNDEFINED;
    VkColorSpaceKHR colorspace = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
    VkExtent2D extent{};
    VkImageUsageFlags usage = 0;
    uint64_t serial = 0;
    uint64_t presents = 0;
    bool covered = false;
};
void frame_begin(const Frame&) {}
bool due() { return false; }
bool record(const Frame&) { return false; }
void device_gone(VkDevice) {}
void after_present() {}
} // namespace kui::rtex

namespace kui::scene {  // scene surfaces (0.2.0-dev.33.3): none in this harness (draw, hk_present, hk_destroy_device call them)
bool due() { return false; }
bool probes_due() { return false; }
bool record_probes(const kui::faces::Frame&) { return false; }
void probes_submitted(uint64_t, bool) {}
bool plan(const kui::faces::Frame&) { return false; }
bool prepare(const kui::faces::Frame&) { return false; }
bool samples_depth() { return false; }
void record(VkCommandBuffer, VkRenderPass, VkExtent2D) {}
void device_gone(VkDevice) {}
void after_present() {}
} // namespace kui::scene

namespace {

int g_checks = 0;
int g_errors = 0;

void check(bool ok, const char* why) {
    ++g_checks;
    if (!ok) {
        ++g_errors;
        std::fprintf(stderr, "FAIL: %s\n", why);
    }
}

template <class F>
void set_get_fence_status(F& funcs, PFN_vkGetFenceStatus fn) {
    if constexpr (requires { funcs.pfn_vkGetFenceStatus; }) funcs.pfn_vkGetFenceStatus = fn;
}

template <class F>
struct Noop;
template <class R, class... A>
struct Noop<R(VKAPI_PTR*)(A...)> {
    static R VKAPI_PTR call(A...) {
        if constexpr (!std::is_void_v<R>) return static_cast<R>(VK_SUCCESS);
    }
};

// ---- Strict Fake Vulkan Driver ----
enum class FenceMode {
    AutoSignal,        // signals immediately when polled or waited
    HoldAll,           // stays VK_NOT_READY / VK_TIMEOUT until manually signalled
    SignalOnDrainWait, // stays VK_NOT_READY on poll, signals on >= 5s vkWaitForFences
    WedgedForever,     // stays VK_NOT_READY on poll and VK_TIMEOUT even on 5s vkWaitForFences
};

struct DriverState {
    uintptr_t next_handle = 100;
    std::set<uintptr_t> live;
    std::set<uintptr_t> live_buffers;
    std::set<uintptr_t> live_memories;
    std::set<uintptr_t> live_images;
    std::set<uintptr_t> live_image_views;
    std::set<uintptr_t> live_pools;
    std::set<uintptr_t> live_fences;
    std::set<uintptr_t> live_descriptor_sets;

    // Resource bindings & command recording tracking
    std::unordered_map<uintptr_t, uintptr_t> buffer_memory;
    std::unordered_map<uintptr_t, VkDeviceSize> buffer_sizes;
    std::unordered_map<uintptr_t, uintptr_t> image_memory;
    std::unordered_map<uintptr_t, uintptr_t> view_image;
    std::unordered_map<uintptr_t, uintptr_t> set_image;
    std::unordered_map<uintptr_t, uintptr_t> pool_of_cb;
    std::unordered_map<uintptr_t, std::vector<unsigned char>> mapped_mem;

    struct CbRecord {
        std::vector<uintptr_t> buffers;
        std::vector<uintptr_t> images;
        struct Barrier {
            uintptr_t image = 0;
            VkImageLayout old_layout = VK_IMAGE_LAYOUT_UNDEFINED;
            VkImageLayout new_layout = VK_IMAGE_LAYOUT_UNDEFINED;
            VkPipelineStageFlags src_stage = 0, dst_stage = 0;
            VkAccessFlags src_access = 0, dst_access = 0;
        };
        std::vector<Barrier> barriers;
        std::vector<uintptr_t> sampled;  // images whose descriptor sets the command buffer binds for drawing
    };
    std::unordered_map<uintptr_t, CbRecord> cb_records;

    // In-flight fence tracking
    struct Flight {
        VkCommandPool pool = VK_NULL_HANDLE;
        std::vector<uintptr_t> buffers;
        std::vector<uintptr_t> memories;
        std::vector<uintptr_t> images;
        bool signalled = false;
        bool wedged = false;
        bool is_upload = false;
        VkQueue queue = VK_NULL_HANDLE;
    };
    std::unordered_map<uintptr_t, Flight> flights;
    std::unordered_map<uintptr_t, bool> pool_unbounded_inflight;
    std::unordered_map<uintptr_t, VkImageLayout> gpu_image_layout;
    std::unordered_map<uintptr_t, bool> fence_signalled_state;

    // Queue semaphore tracking for present path
    std::map<VkSemaphore, bool> sem_signalled;
    std::vector<VkDescriptorSet> bound_sets;
    uint32_t draw_calls = 0;

    // Telemetry & fault injection
    FenceMode fence_mode = FenceMode::AutoSignal;
    uint32_t idle_calls = 0;
    uint32_t wait_calls = 0;
    uint32_t last_wait_count = 0;
    uint32_t war_barriers = 0;
    uint32_t raw_barriers = 0;
    uint32_t present_wait_calls = 0;
    uint32_t poll_calls = 0;
    uint32_t upload_submits = 0;
    uint32_t overlay_submits = 0;
    uint32_t present_calls = 0;
    uint64_t max_wait_timeout = 0;
    bool in_present_call = false;
    bool in_drain_call = false;
    bool allow_wedged_leak = false;

    int oom_after_allocs = 0;
    int alloc_count = 0;
    bool fail_triggered = false;
    uint32_t calls_after_failure = 0;
    const char* fail_call_name = nullptr;
    VkResult fail_result = VK_ERROR_OUT_OF_DEVICE_MEMORY;
    std::vector<VkFence> submit_order;

    // The swapchain's image list, one answer a question that takes the images (the last one from then on): first handle and count. A frame
    // generation mod's vulkan-1.dll answered two such questions about one swapchain with different lists (KR-JPQD).
    std::vector<std::pair<uintptr_t, uint32_t>> swap_answers{{0x500000, 3}};
    uint32_t swap_asked = 0;
};

DriverState g_drv;

void note_driver_call() {
    if (g_drv.fail_triggered) ++g_drv.calls_after_failure;
}

VkResult maybe_alloc_fail() {
    note_driver_call();
    if (g_drv.oom_after_allocs > 0 && ++g_drv.alloc_count == g_drv.oom_after_allocs) {
        g_drv.fail_triggered = true;
        return g_drv.fail_result;
    }
    return VK_SUCCESS;
}

VkResult maybe_named_fail(const char* name) {
    note_driver_call();
    if (g_drv.fail_call_name && std::strcmp(g_drv.fail_call_name, name) == 0) {
        g_drv.fail_triggered = true;
        return g_drv.fail_result;
    }
    return VK_SUCCESS;
}

template <class H>
H make_handle(std::set<uintptr_t>* typed = nullptr) {
    const uintptr_t id = ++g_drv.next_handle;
    g_drv.live.insert(id);
    if (typed) typed->insert(id);
    return reinterpret_cast<H>(id);
}

bool is_buffer_in_flight(uintptr_t buf) {
    for (const auto& [f, fl] : g_drv.flights) {
        if (fl.signalled) continue;
        if (std::find(fl.buffers.begin(), fl.buffers.end(), buf) != fl.buffers.end()) return true;
    }
    return false;
}

bool is_memory_in_flight(uintptr_t mem) {
    for (const auto& [f, fl] : g_drv.flights) {
        if (fl.signalled) continue;
        if (std::find(fl.memories.begin(), fl.memories.end(), mem) != fl.memories.end()) return true;
    }
    return false;
}

bool is_image_in_flight(uintptr_t img) {
    for (const auto& [f, fl] : g_drv.flights) {
        if (fl.signalled) continue;
        if (std::find(fl.images.begin(), fl.images.end(), img) != fl.images.end()) return true;
    }
    return false;
}

bool is_pool_in_flight(uintptr_t pool) {
    if (g_drv.pool_unbounded_inflight[pool]) return true;
    for (const auto& [f, fl] : g_drv.flights) {
        if (!fl.signalled && reinterpret_cast<uintptr_t>(fl.pool) == pool) return true;
    }
    return false;
}

void signal_flight(VkFence fence) {
    const uintptr_t fid = reinterpret_cast<uintptr_t>(fence);
    g_drv.fence_signalled_state[fid] = true;
    auto it = g_drv.flights.find(fid);
    if (it != g_drv.flights.end()) {
        it->second.signalled = true;
        g_drv.flights.erase(it);
    }
}

void signal_all_non_wedged() {
    std::vector<VkFence> to_signal;
    for (const auto& [fid, fl] : g_drv.flights) {
        if (!fl.wedged) to_signal.push_back(reinterpret_cast<VkFence>(fid));
    }
    for (VkFence f : to_signal) signal_flight(f);
}

void signal_oldest_upload() {
    for (VkFence f : g_drv.submit_order) {
        const uintptr_t fid = reinterpret_cast<uintptr_t>(f);
        auto it = g_drv.flights.find(fid);
        if (it != g_drv.flights.end() && !it->second.signalled && !it->second.wedged) {
            signal_flight(f);
            return;
        }
    }
}

size_t in_flight_upload_count() {
    size_t n = 0;
    for (const auto& [fid, fl] : g_drv.flights) {
        if (!fl.signalled && !fl.buffers.empty()) ++n;
    }
    return n;
}

// ---- Driver Vulkan Entry Points ----
void VKAPI_CALL drv_phys_props(VkPhysicalDevice, VkPhysicalDeviceProperties* p) {
    note_driver_call();
    *p = {};
    p->limits.nonCoherentAtomSize = 64;
}
void VKAPI_CALL drv_mem_props(VkPhysicalDevice, VkPhysicalDeviceMemoryProperties* p) {
    note_driver_call();
    *p = {};
    p->memoryTypeCount = 2;
    p->memoryTypes[0].propertyFlags = VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT;
    p->memoryTypes[1].propertyFlags = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT;
    p->memoryTypes[1].heapIndex = 1;
}
template <class H>
void VKAPI_CALL drv_reqs(VkDevice, H h, VkMemoryRequirements* r) {
    note_driver_call();
    VkDeviceSize sz = 4096;
    if constexpr (std::is_same_v<H, VkBuffer>) {
        if (auto it = g_drv.buffer_sizes.find(reinterpret_cast<uintptr_t>(h)); it != g_drv.buffer_sizes.end())
            sz = std::max<VkDeviceSize>(4096, it->second);
    }
    *r = {sz, 64, 3};
}
VkResult VKAPI_CALL drv_create_buffer(VkDevice, const VkBufferCreateInfo* ci, const VkAllocationCallbacks*, VkBuffer* out) {
    const VkResult r = maybe_alloc_fail();
    if (r == VK_SUCCESS) {
        *out = make_handle<VkBuffer>(&g_drv.live_buffers);
        g_drv.buffer_sizes[reinterpret_cast<uintptr_t>(*out)] = ci ? ci->size : 4096;
    } else {
        *out = VK_NULL_HANDLE;
    }
    return r;
}
void VKAPI_CALL drv_destroy_buffer(VkDevice, VkBuffer buf, const VkAllocationCallbacks*) {
    if (!buf) return;
    const uintptr_t id = reinterpret_cast<uintptr_t>(buf);
    check(!is_buffer_in_flight(id), "never destroy a staging/vertex buffer while its upload fence is unsignalled");
    check(g_drv.live.erase(id) == 1, "destroyed buffer was live");
    g_drv.live_buffers.erase(id);
    g_drv.buffer_memory.erase(id);
    g_drv.buffer_sizes.erase(id);
}
VkResult VKAPI_CALL drv_alloc_mem(VkDevice, const VkMemoryAllocateInfo* ai, const VkAllocationCallbacks*, VkDeviceMemory* out) {
    const VkResult r = maybe_alloc_fail();
    if (r == VK_SUCCESS) {
        *out = make_handle<VkDeviceMemory>(&g_drv.live_memories);
        g_drv.mapped_mem[reinterpret_cast<uintptr_t>(*out)].assign(ai->allocationSize, 0);
    } else {
        *out = VK_NULL_HANDLE;
    }
    return r;
}
void VKAPI_CALL drv_free_mem(VkDevice, VkDeviceMemory mem, const VkAllocationCallbacks*) {
    if (!mem) return;
    const uintptr_t id = reinterpret_cast<uintptr_t>(mem);
    check(!is_memory_in_flight(id), "never free upload/image memory while its fence is unsignalled");
    check(g_drv.live.erase(id) == 1, "freed device memory was live");
    g_drv.live_memories.erase(id);
    g_drv.mapped_mem.erase(id);
}
VkResult VKAPI_CALL drv_bind_buffer(VkDevice, VkBuffer b, VkDeviceMemory m, VkDeviceSize) {
    const VkResult r = maybe_named_fail("bind_buffer");
    if (r == VK_SUCCESS) g_drv.buffer_memory[reinterpret_cast<uintptr_t>(b)] = reinterpret_cast<uintptr_t>(m);
    return r;
}
VkResult VKAPI_CALL drv_bind_image(VkDevice, VkImage img, VkDeviceMemory m, VkDeviceSize) {
    const VkResult r = maybe_named_fail("bind_image");
    if (r == VK_SUCCESS) g_drv.image_memory[reinterpret_cast<uintptr_t>(img)] = reinterpret_cast<uintptr_t>(m);
    return r;
}
VkResult VKAPI_CALL drv_map(VkDevice, VkDeviceMemory m, VkDeviceSize, VkDeviceSize, VkMemoryMapFlags, void** out) {
    const VkResult r = maybe_alloc_fail();
    if (r == VK_SUCCESS) *out = g_drv.mapped_mem.at(reinterpret_cast<uintptr_t>(m)).data();
    else *out = nullptr;
    return r;
}
void VKAPI_CALL drv_unmap(VkDevice, VkDeviceMemory) { note_driver_call(); }
VkResult VKAPI_CALL drv_flush(VkDevice, uint32_t, const VkMappedMemoryRange*) { return maybe_named_fail("flush"); }

VkResult VKAPI_CALL drv_create_image(VkDevice, const VkImageCreateInfo* ci, const VkAllocationCallbacks*, VkImage* out) {
    const VkResult r = maybe_alloc_fail();
    if (r == VK_SUCCESS) {
        *out = make_handle<VkImage>(&g_drv.live_images);
        g_drv.gpu_image_layout[reinterpret_cast<uintptr_t>(*out)] = ci->initialLayout;
    } else {
        *out = VK_NULL_HANDLE;
    }
    return r;
}
void VKAPI_CALL drv_destroy_image(VkDevice, VkImage img, const VkAllocationCallbacks*) {
    if (!img) return;
    const uintptr_t id = reinterpret_cast<uintptr_t>(img);
    check(!is_image_in_flight(id), "never destroy a texture image while an upload to it is in flight");
    check(g_drv.live.erase(id) == 1, "destroyed image was live");
    g_drv.live_images.erase(id);
    g_drv.image_memory.erase(id);
    g_drv.gpu_image_layout.erase(id);
}
VkResult VKAPI_CALL drv_create_image_view(VkDevice, const VkImageViewCreateInfo* ci, const VkAllocationCallbacks*, VkImageView* out) {
    const VkResult r = maybe_alloc_fail();
    if (r == VK_SUCCESS) {
        *out = make_handle<VkImageView>(&g_drv.live_image_views);
        g_drv.view_image[reinterpret_cast<uintptr_t>(*out)] = reinterpret_cast<uintptr_t>(ci->image);
    } else {
        *out = VK_NULL_HANDLE;
    }
    return r;
}
void VKAPI_CALL drv_destroy_image_view(VkDevice, VkImageView iv, const VkAllocationCallbacks*) {
    if (!iv) return;
    const uintptr_t id = reinterpret_cast<uintptr_t>(iv);
    const auto vit = g_drv.view_image.find(id);
    if (vit != g_drv.view_image.end()) {
        check(!is_image_in_flight(vit->second), "never destroy a texture image view while an upload to its image is in flight");
        g_drv.view_image.erase(vit);
    }
    check(g_drv.live.erase(id) == 1, "destroyed image view was live");
    g_drv.live_image_views.erase(id);
}
VkResult VKAPI_CALL drv_create_desc_pool(VkDevice, const VkDescriptorPoolCreateInfo*, const VkAllocationCallbacks*, VkDescriptorPool* out) {
    const VkResult r = maybe_alloc_fail();
    *out = r == VK_SUCCESS ? make_handle<VkDescriptorPool>() : VK_NULL_HANDLE;
    return r;
}
void VKAPI_CALL drv_destroy_desc_pool(VkDevice, VkDescriptorPool p, const VkAllocationCallbacks*) {
    if (!p) return;
    check(g_drv.live.erase(reinterpret_cast<uintptr_t>(p)) == 1, "destroyed descriptor pool was live");
    g_drv.live_descriptor_sets.clear();
}
VkResult VKAPI_CALL drv_alloc_desc_sets(VkDevice, const VkDescriptorSetAllocateInfo*, VkDescriptorSet* out) {
    const VkResult r = maybe_alloc_fail();
    if (r == VK_SUCCESS) {
        *out = reinterpret_cast<VkDescriptorSet>(++g_drv.next_handle);
        g_drv.live_descriptor_sets.insert(reinterpret_cast<uintptr_t>(*out));
    } else {
        *out = VK_NULL_HANDLE;
    }
    return r;
}
VkResult VKAPI_CALL drv_free_desc_sets(VkDevice, VkDescriptorPool, uint32_t n, const VkDescriptorSet* sets) {
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t id = reinterpret_cast<uintptr_t>(sets[i]);
        g_drv.live_descriptor_sets.erase(id);
        g_drv.set_image.erase(id);
    }
    return VK_SUCCESS;
}
void VKAPI_CALL drv_update_desc_sets(VkDevice, uint32_t count, const VkWriteDescriptorSet* writes, uint32_t, const VkCopyDescriptorSet*) {
    note_driver_call();
    for (uint32_t i = 0; i < count; ++i) {
        if (writes[i].descriptorType == VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE && writes[i].pImageInfo) {
            const uintptr_t view_id = reinterpret_cast<uintptr_t>(writes[i].pImageInfo[0].imageView);
            const auto it = g_drv.view_image.find(view_id);
            if (it != g_drv.view_image.end())
                g_drv.set_image[reinterpret_cast<uintptr_t>(writes[i].dstSet)] = it->second;
        }
    }
}

template <class H, class I>
VkResult VKAPI_CALL drv_create_generic(VkDevice, const I*, const VkAllocationCallbacks*, H* out) {
    const VkResult r = maybe_alloc_fail();
    *out = r == VK_SUCCESS ? make_handle<H>() : VK_NULL_HANDLE;
    return r;
}
template <class H>
void VKAPI_CALL drv_destroy_generic(VkDevice, H h, const VkAllocationCallbacks*) {
    if (!h) return;
    check(g_drv.live.erase(reinterpret_cast<uintptr_t>(h)) == 1, "destroyed generic Vulkan handle was live");
}
VkResult VKAPI_CALL drv_create_pipelines(VkDevice d, VkPipelineCache, uint32_t, const VkGraphicsPipelineCreateInfo* i, const VkAllocationCallbacks* a, VkPipeline* out) {
    const VkResult r = drv_create_generic(d, i, a, out);
    if (r != VK_SUCCESS) *out = VK_NULL_HANDLE;
    return r;
}
VkResult VKAPI_CALL drv_create_cmd_pool(VkDevice, const VkCommandPoolCreateInfo*, const VkAllocationCallbacks*, VkCommandPool* out) {
    const VkResult r = maybe_alloc_fail();
    *out = r == VK_SUCCESS ? make_handle<VkCommandPool>(&g_drv.live_pools) : VK_NULL_HANDLE;
    return r;
}
void VKAPI_CALL drv_destroy_cmd_pool(VkDevice, VkCommandPool pool, const VkAllocationCallbacks*) {
    if (!pool) return;
    const uintptr_t id = reinterpret_cast<uintptr_t>(pool);
    check(!is_pool_in_flight(id), "never destroy a command pool while a command buffer from it is still in flight");
    check(g_drv.live.erase(id) == 1, "destroyed command pool was live");
    g_drv.live_pools.erase(id);
}
VkResult VKAPI_CALL drv_reset_cmd_pool(VkDevice, VkCommandPool pool, VkCommandPoolResetFlags) {
    const VkResult r = maybe_named_fail("reset_pool");
    const uintptr_t id = reinterpret_cast<uintptr_t>(pool);
    check(!is_pool_in_flight(id), "VUID-vkResetCommandPool-commandPool-00040: never reset command pool while its fence is unsignalled");
    return r;
}
VkResult VKAPI_CALL drv_alloc_cmd_bufs(VkDevice, const VkCommandBufferAllocateInfo* ai, VkCommandBuffer* out) {
    const VkResult r = maybe_alloc_fail();
    if (r == VK_SUCCESS) {
        for (uint32_t i = 0; i < ai->commandBufferCount; ++i) {
            out[i] = make_handle<VkCommandBuffer>();
            g_drv.pool_of_cb[reinterpret_cast<uintptr_t>(out[i])] = reinterpret_cast<uintptr_t>(ai->commandPool);
        }
    } else {
        for (uint32_t i = 0; i < ai->commandBufferCount; ++i) out[i] = VK_NULL_HANDLE;
    }
    return r;
}
void VKAPI_CALL drv_free_cmd_bufs(VkDevice, VkCommandPool, uint32_t n, const VkCommandBuffer* cbs) {
    note_driver_call();
    for (uint32_t i = 0; i < n; ++i) {
        if (!cbs[i]) continue;
        const uintptr_t id = reinterpret_cast<uintptr_t>(cbs[i]);
        check(g_drv.live.erase(id) == 1, "freed command buffer was live");
        g_drv.pool_of_cb.erase(id);
        g_drv.cb_records.erase(id);
    }
}
VkResult VKAPI_CALL drv_begin_cb(VkCommandBuffer cb, const VkCommandBufferBeginInfo*) {
    const VkResult r = maybe_named_fail("begin");
    if (r == VK_SUCCESS) g_drv.cb_records[reinterpret_cast<uintptr_t>(cb)] = {};
    return r;
}
VkResult VKAPI_CALL drv_reset_cb(VkCommandBuffer cb, VkCommandBufferResetFlags) {
    note_driver_call();
    g_drv.cb_records[reinterpret_cast<uintptr_t>(cb)] = {};
    return VK_SUCCESS;
}
VkResult VKAPI_CALL drv_end_cb(VkCommandBuffer) { return maybe_named_fail("end"); }

void VKAPI_CALL drv_cmd_barrier(VkCommandBuffer cb, VkPipelineStageFlags src_stage, VkPipelineStageFlags dst_stage, VkDependencyFlags,
                                uint32_t, const VkMemoryBarrier*, uint32_t, const VkBufferMemoryBarrier*,
                                uint32_t img_count, const VkImageMemoryBarrier* img_barriers) {
    note_driver_call();
    auto& rec = g_drv.cb_records[reinterpret_cast<uintptr_t>(cb)];
    for (uint32_t i = 0; i < img_count; ++i) {
        rec.barriers.push_back({reinterpret_cast<uintptr_t>(img_barriers[i].image), img_barriers[i].oldLayout,
                                img_barriers[i].newLayout, src_stage, dst_stage, img_barriers[i].srcAccessMask,
                                img_barriers[i].dstAccessMask});
    }
}
void VKAPI_CALL drv_cmd_copy_buf_to_img(VkCommandBuffer cb, VkBuffer src, VkImage dst, VkImageLayout layout, uint32_t, const VkBufferImageCopy*) {
    note_driver_call();
    check(layout == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, "copy destination image must be in TRANSFER_DST_OPTIMAL layout");
    auto& rec = g_drv.cb_records[reinterpret_cast<uintptr_t>(cb)];
    rec.buffers.push_back(reinterpret_cast<uintptr_t>(src));
    rec.images.push_back(reinterpret_cast<uintptr_t>(dst));
}
void VKAPI_CALL drv_cmd_bind_desc_sets(VkCommandBuffer cb, VkPipelineBindPoint, VkPipelineLayout, uint32_t first,
                                      uint32_t count, const VkDescriptorSet* sets, uint32_t, const uint32_t*) {
    note_driver_call();
    if (first == 0) {
        for (uint32_t i = 0; i < count; ++i) {
            check(sets[i] != VK_NULL_HANDLE, "never bind a VK_NULL_HANDLE texture descriptor set in vkCmdBindDescriptorSets");
            g_drv.bound_sets.push_back(sets[i]);
            if (auto it = g_drv.set_image.find(reinterpret_cast<uintptr_t>(sets[i])); it != g_drv.set_image.end())
                g_drv.cb_records[reinterpret_cast<uintptr_t>(cb)].sampled.push_back(it->second);
        }
    }
}
void VKAPI_CALL drv_cmd_draw_indexed(VkCommandBuffer, uint32_t, uint32_t, uint32_t, int32_t, uint32_t) {
    note_driver_call();
    ++g_drv.draw_calls;
    check(!g_drv.bound_sets.empty() && g_drv.bound_sets.back() != VK_NULL_HANDLE,
          "draw call always has a valid non-null descriptor set bound");
    if (!g_drv.bound_sets.empty()) {
        const uintptr_t set_id = reinterpret_cast<uintptr_t>(g_drv.bound_sets.back());
        const auto sit = g_drv.set_image.find(set_id);
        if (sit != g_drv.set_image.end()) {
            const auto lit = g_drv.gpu_image_layout.find(sit->second);
            check(lit != g_drv.gpu_image_layout.end() && lit->second == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                  "drawn texture image is already transitioned to SHADER_READ_ONLY_OPTIMAL before draw executes on queue");
        }
    }
}

VkResult VKAPI_CALL drv_create_fence(VkDevice, const VkFenceCreateInfo* ci, const VkAllocationCallbacks*, VkFence* out) {
    const VkResult r = maybe_alloc_fail();
    if (r == VK_SUCCESS) {
        *out = make_handle<VkFence>(&g_drv.live_fences);
        g_drv.fence_signalled_state[reinterpret_cast<uintptr_t>(*out)] = (ci && (ci->flags & VK_FENCE_CREATE_SIGNALED_BIT) != 0);
    } else {
        *out = VK_NULL_HANDLE;
    }
    return r;
}
void VKAPI_CALL drv_destroy_fence(VkDevice, VkFence fence, const VkAllocationCallbacks*) {
    if (!fence) return;
    const uintptr_t id = reinterpret_cast<uintptr_t>(fence);
    const auto it = g_drv.flights.find(id);
    check(it == g_drv.flights.end() || it->second.signalled, "never destroy a fence that is still in flight");
    check(g_drv.live.erase(id) == 1, "destroyed fence was live");
    g_drv.live_fences.erase(id);
    g_drv.fence_signalled_state.erase(id);
}
VkResult VKAPI_CALL drv_reset_fences(VkDevice, uint32_t count, const VkFence* fences) {
    const VkResult r = maybe_named_fail("reset_fence");
    if (r != VK_SUCCESS) return r;
    for (uint32_t i = 0; i < count; ++i) {
        const uintptr_t fid = reinterpret_cast<uintptr_t>(fences[i]);
        const auto it = g_drv.flights.find(fid);
        check(it == g_drv.flights.end() || it->second.signalled, "never reset a fence while its submission is in flight");
        g_drv.fence_signalled_state[fid] = false;
    }
    return VK_SUCCESS;
}
VkResult VKAPI_CALL drv_get_fence_status(VkDevice, VkFence fence) {
    ++g_drv.poll_calls;
    const VkResult r = maybe_named_fail("get_fence_status");
    if (r != VK_SUCCESS) return r;
    const uintptr_t fid = reinterpret_cast<uintptr_t>(fence);
    if (g_drv.fence_signalled_state[fid]) return VK_SUCCESS;
    auto it = g_drv.flights.find(fid);
    if (it == g_drv.flights.end()) return VK_NOT_READY;
    if (it->second.wedged) return VK_NOT_READY;
    if (g_drv.fence_mode == FenceMode::AutoSignal) {
        signal_flight(fence);
        return VK_SUCCESS;
    }
    return VK_NOT_READY;
}
VkResult VKAPI_CALL drv_wait_for_fences(VkDevice, uint32_t count, const VkFence* fences, VkBool32 wait_all, uint64_t timeout) {
    ++g_drv.wait_calls;
    g_drv.last_wait_count = count;
    if (g_drv.in_present_call) ++g_drv.present_wait_calls;
    g_drv.max_wait_timeout = std::max(g_drv.max_wait_timeout, timeout);
    const VkResult named = maybe_named_fail("wait_fences");
    if (named != VK_SUCCESS) return named;

    bool any_timeout = false;
    for (uint32_t i = 0; i < count; ++i) {
        const uintptr_t fid = reinterpret_cast<uintptr_t>(fences[i]);
        auto it = g_drv.flights.find(fid);
        if (it == g_drv.flights.end()) {
            check(g_drv.fence_signalled_state[fid], "never wait on an unsubmitted unsignalled fence");
            continue;
        }
        if (it->second.is_upload) {
            if (it->second.wedged || g_drv.fence_mode == FenceMode::WedgedForever) {
                any_timeout = true;
                continue;
            }
            if (g_drv.fence_mode == FenceMode::HoldAll && timeout < 5000000000ull) {
                any_timeout = true;
                continue;
            }
            if (g_drv.fence_mode == FenceMode::SignalOnDrainWait && timeout < 5000000000ull) {
                any_timeout = true;
                continue;
            }
        }
        signal_flight(fences[i]);
    }
    (void)wait_all;
    if (any_timeout) return VK_TIMEOUT;
    return VK_SUCCESS;
}
VkResult VKAPI_CALL drv_queue_wait_idle(VkQueue) {
    ++g_drv.idle_calls;
    const VkResult r = maybe_named_fail("idle");
    if (r == VK_SUCCESS) signal_all_non_wedged();
    return r;
}
VkResult VKAPI_CALL drv_device_wait_idle(VkDevice) {
    note_driver_call();
    signal_all_non_wedged();
    return VK_SUCCESS;
}
// An unsignalled upload on another queue than `queue` that writes `image`: pipeline barriers order one queue only.
bool upload_in_flight_elsewhere(uintptr_t image, VkQueue queue) {
    for (const auto& [fid, fl] : g_drv.flights)
        if (!fl.signalled && fl.is_upload && fl.queue != queue &&
            std::find(fl.images.begin(), fl.images.end(), image) != fl.images.end())
            return true;
    return false;
}

VkResult VKAPI_CALL drv_queue_submit(VkQueue queue, uint32_t count, const VkSubmitInfo* infos, VkFence fence) {
    const VkResult r = maybe_named_fail("submit");
    if (r != VK_SUCCESS) return r;
    for (uint32_t i = 0; i < count; ++i) {
        const auto& si = infos[i];
        for (uint32_t w = 0; w < si.waitSemaphoreCount; ++w) {
            check(g_drv.sem_signalled[si.pWaitSemaphores[w]], "submit waits on a signalled semaphore");
            g_drv.sem_signalled[si.pWaitSemaphores[w]] = false;
        }
        for (uint32_t s = 0; s < si.signalSemaphoreCount; ++s) {
            g_drv.sem_signalled[si.pSignalSemaphores[s]] = true;
        }
        const bool is_overlay_frame = si.signalSemaphoreCount > 0;
        if (is_overlay_frame) ++g_drv.overlay_submits;
        else if (si.commandBufferCount > 0) ++g_drv.upload_submits;

        DriverState::Flight fl;
        fl.queue = queue;
        fl.is_upload = !is_overlay_frame && si.commandBufferCount > 0;
        if (fl.is_upload && g_drv.fence_mode == FenceMode::WedgedForever) fl.wedged = true;
        for (uint32_t c = 0; c < si.commandBufferCount; ++c) {
            const uintptr_t cbid = reinterpret_cast<uintptr_t>(si.pCommandBuffers[c]);
            const auto pit = g_drv.pool_of_cb.find(cbid);
            if (pit != g_drv.pool_of_cb.end()) fl.pool = reinterpret_cast<VkCommandPool>(pit->second);
            const auto rec_it = g_drv.cb_records.find(cbid);
            if (rec_it != g_drv.cb_records.end()) {
                for (uintptr_t img : rec_it->second.sampled)
                    check(!upload_in_flight_elsewhere(img, queue),
                          "an overlay frame never samples a texture whose upload is still in flight on another queue");
                if (fl.is_upload)
                    for (uintptr_t img : rec_it->second.images)
                        check(!upload_in_flight_elsewhere(img, queue),
                              "a texture upload never overlaps an unfinished upload to the same image on another queue");
                for (const auto& b : rec_it->second.barriers) {
                    if (b.old_layout == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL && b.new_layout == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL) {
                        // write-after-read: earlier frames on this queue may still sample the texture in their fragment shaders
                        ++g_drv.war_barriers;
                        check((b.src_stage & VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT) != 0,
                              "a texture update's barrier waits for earlier fragment-shader reads before the copy (WAR)");
                        check((b.dst_stage & VK_PIPELINE_STAGE_TRANSFER_BIT) != 0 && (b.dst_access & VK_ACCESS_TRANSFER_WRITE_BIT) != 0,
                              "a texture update's barrier makes the image ready for the transfer write");
                    }
                    if (b.old_layout == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL && b.new_layout == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL) {
                        // read-after-write: the overlay frame submitted after this upload samples the texture
                        ++g_drv.raw_barriers;
                        check((b.src_stage & VK_PIPELINE_STAGE_TRANSFER_BIT) != 0 && (b.src_access & VK_ACCESS_TRANSFER_WRITE_BIT) != 0 &&
                                  (b.dst_stage & VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT) != 0 && (b.dst_access & VK_ACCESS_SHADER_READ_BIT) != 0,
                              "an upload's copy is made visible to later fragment-shader reads on the queue (RAW)");
                    }
                    const auto cur = g_drv.gpu_image_layout.find(b.image);
                    if (cur != g_drv.gpu_image_layout.end()) {
                        if (b.old_layout != VK_IMAGE_LAYOUT_UNDEFINED) {
                            check(cur->second == b.old_layout,
                                  "image barrier oldLayout matches the image's prior queue-ordered layout");
                        }
                        cur->second = b.new_layout;
                    }
                }
                for (uintptr_t buf : rec_it->second.buffers) {
                    fl.buffers.push_back(buf);
                    if (auto mit = g_drv.buffer_memory.find(buf); mit != g_drv.buffer_memory.end())
                        fl.memories.push_back(mit->second);
                }
                for (uintptr_t img : rec_it->second.images) {
                    fl.images.push_back(img);
                }
            }
        }
        if (fence != VK_NULL_HANDLE) {
            const uintptr_t fid = reinterpret_cast<uintptr_t>(fence);
            check(!g_drv.fence_signalled_state[fid], "vkQueueSubmit receives an unsignalled fence");
            g_drv.flights[fid] = std::move(fl);
            if (!is_overlay_frame && si.commandBufferCount > 0) g_drv.submit_order.push_back(fence);
        } else if (fl.pool && si.commandBufferCount > 0) {
            g_drv.pool_unbounded_inflight[reinterpret_cast<uintptr_t>(fl.pool)] = true;
        }
    }
    return VK_SUCCESS;
}

VkResult VKAPI_CALL drv_present(VkQueue, const VkPresentInfoKHR* p) {
    ++g_drv.present_calls;
    for (uint32_t i = 0; i < p->waitSemaphoreCount; ++i) {
        check(g_drv.sem_signalled[p->pWaitSemaphores[i]], "present waits on a signalled semaphore");
        g_drv.sem_signalled[p->pWaitSemaphores[i]] = false;
    }
    return VK_SUCCESS;
}

VkResult VKAPI_CALL drv_get_swapchain_images(VkDevice, VkSwapchainKHR, uint32_t* n, VkImage* out) {
    const auto [first, count] = g_drv.swap_answers[std::min<size_t>(g_drv.swap_asked, g_drv.swap_answers.size() - 1)];
    *n = count;
    if (!out) return VK_SUCCESS;
    for (uint32_t i = 0; i < count; ++i) out[i] = reinterpret_cast<VkImage>(first + i);
    ++g_drv.swap_asked;
    return VK_SUCCESS;
}
VkResult VKAPI_CALL drv_create_swapchain(VkDevice, const VkSwapchainCreateInfoKHR*, const VkAllocationCallbacks*, VkSwapchainKHR* out) {
    *out = reinterpret_cast<VkSwapchainKHR>(uintptr_t{0x500});
    return VK_SUCCESS;
}
void VKAPI_CALL drv_destroy_swapchain(VkDevice, VkSwapchainKHR, const VkAllocationCallbacks*) {}

} // namespace

// ---- Bridge hosting vk.cpp production slices ----
namespace bridge {
using namespace kui;
using HWND = void*;
using HMODULE = void*;
using LPCWSTR = const wchar_t*;
struct VkWin32SurfaceCreateInfoKHR;
using PFN_vkCreateWin32SurfaceKHR = VkResult(VKAPI_PTR*)(VkInstance, const VkWin32SurfaceCreateInfoKHR*, const VkAllocationCallbacks*, VkSurfaceKHR*);
constexpr int GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 1, GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 2, MAX_PATH = 260;
bool GetModuleHandleExW(int, LPCWSTR, HMODULE*) { return false; }
void GetModuleFileNameW(HMODULE, wchar_t*, int) {}
void* GetProcAddress(HMODULE, const char*) { return nullptr; }
uint64_t GetTickCount64() { return 1; }
uint32_t GetDpiForWindow(HWND) { return 96; }
uint64_t now_ms() { return 1; }
uint32_t drain_timeout_warnings = 0;
void logf(int, const char* fmt, ...) {
    if (std::strstr(fmt, "upload drain at device teardown")) ++drain_timeout_warnings;
}
const char* vk_name(VkResult) { return "fake result"; }

struct Real {
#define REAL(n, t) std::atomic<PFN_##t> n{nullptr};
    REAL(gipa, vkGetInstanceProcAddr) REAL(gdpa, vkGetDeviceProcAddr) REAL(create_instance, vkCreateInstance)
    REAL(destroy_instance, vkDestroyInstance)
    REAL(create_device, vkCreateDevice) REAL(destroy_device, vkDestroyDevice) REAL(get_queue, vkGetDeviceQueue)
    REAL(get_queue2, vkGetDeviceQueue2) REAL(create_swapchain, vkCreateSwapchainKHR) REAL(destroy_swapchain, vkDestroySwapchainKHR)
    REAL(present, vkQueuePresentKHR) REAL(create_surface, vkCreateWin32SurfaceKHR)
    REAL(create_shader_module, vkCreateShaderModule) REAL(destroy_shader_module, vkDestroyShaderModule)
    REAL(create_compute_pipelines, vkCreateComputePipelines) REAL(create_graphics_pipelines, vkCreateGraphicsPipelines)
#undef REAL
} R;

#include "upload_types_under_test.inc"

bool device_fns_ok(const Device&) { return true; }
std::mutex g_mu;
vkext::Registry g_ext;
std::atomic<bool> g_failed{false}, g_drawing{false}, g_has_device{false};
std::atomic<uint32_t> g_overlay_vk{0};
std::atomic<VkDevice> g_overlay_device{VK_NULL_HANDLE}, g_swap_device{VK_NULL_HANDLE};
std::atomic<HMODULE> g_vulkan{nullptr};
std::atomic<HWND> g_hwnd{reinterpret_cast<HWND>(1)};
std::atomic<uint64_t> g_presents{0}, g_frames{0}, g_swapchain_count{0}, g_last_draw_ms{0}, g_overlay_changes{0};
std::atomic<uint32_t> g_swap_count{0}, g_width{0}, g_height{0}, g_format{0}, g_colorspace{0}, g_pre_demand{0};
std::atomic<float> g_dpi{1};
std::atomic<double> g_frame_ms{0};
VkInstance g_instance = reinterpret_cast<VkInstance>(uintptr_t{1});
std::map<VkDevice, std::map<VkQueue, uint32_t>> g_unseen_queues;
std::map<VkDevice, Device*> g_devices;
std::map<VkSwapchainKHR, Swap> g_swaps;
std::vector<Swap> g_retired_swaps;
std::map<VkSurfaceKHR, HWND> g_surfaces;
Device* g_dev = nullptr;
uint64_t g_frame_serial = 0;
bool g_frame_covered = false, g_logged_draw = false;
uint32_t g_fault_code = 0;
void* g_fault_addr = nullptr;

bool fail(int, const char*, const char*, ...) { g_failed = true; g_ext.stop_polling(); return false; }
void check_vk(VkResult r) { if (r < 0) { g_failed = true; vkmem::stop_on_error(r); } }
bool overlay_budget(uint64_t, uint32_t) { return true; }
void overlay_state(uint32_t state, VkDevice d, const char*) { g_overlay_vk = state; g_overlay_device = d; }
void overlay_guard_stage(overlay_guard::Stage) {}
void overlay_guard_first_draw() {}
void overlay_guard_drawn() {}
void overlay_guard_tools(bool*, bool*) {}
void input_attach(HWND) {}
void input_capture_changed() {}
void input_xinput_game_ready(const char*) {}  // vk.cpp at the first swapchain (greeneye-pad-freeze)
bool wheel_active() { return false; }
void wheel_cancel_undrawable() {}
void announce_failure() {}
void tell_overlay() {}
void graphics_after_present() {}
void fog_shader_after_present() {}
bool compute_patches_on() { return false; }
namespace subsurface {  // subsurface_shader.cpp: off
bool hooks() { return false; }
void after_present() {}
void forget_device(VkDevice) {}
}  // namespace subsurface
void mesh_glow_shader_after_present() {}
bool mesh_glow_shader_on() { return false; }
bool mesh_glow_swap_on() { return false; }
void mesh_glow_device_gone(VkDevice) {}
bool surface_shader_on() { return false; }
void surface_shader_after_present() {}
void surface_device_gone(VkDevice) {}
void set_error(const char*) {}
bool imgui_ready() { return ImGui::GetCurrentContext() != nullptr; }
bool imgui_create(HWND, float) { return true; }
bool g_want_draw = true;
bool want_draw() { return g_want_draw; }
void refresh_display_scale(const Swap&) {}
VkImageUsageFlags supported_extra_usage(VkDevice, VkSurfaceKHR) { return 0; }
void adopt_device(VkDevice) {}
void notify_gone(VkDevice, VkSwapchainKHR) {}
namespace dpi { float scale_of(uint32_t, float) { return 1; } }

struct DeviceOps final : vkext::Ops {
    Device& d;
    explicit DeviceOps(Device& x) : d(x) {}
    VkDevice device() const override { return d.device; }
    bool create_view(const VkImageViewCreateInfo&, VkImageView*) override { return false; }
    void destroy_view(VkImageView) override {}
    uint64_t add_texture(VkImageView, VkImageLayout) override { return 0; }
    void remove_texture(uint64_t) override {}
};
vk_present::QueueUse present_queue(Device&, VkQueue, uint32_t* family) { *family = 0; return vk_present::QueueUse::drawable; }
// vk.cpp's pre-overlay subscribers, without the owner ledger and the fault guard (SEH)
struct PreOverlaySub {
    KilnHandle handle;
    KilnOwner owner;
    KilnUiPreOverlayFn fn;
    KilnUiSwapchainGoneFn gone;
    void* user;
};
std::vector<PreOverlaySub> g_pre_overlay;
bool drop_retired_pre_overlay(size_t) { return false; }
bool guarded_pre_overlay_fn(KilnUiPreOverlayFn fn, const KilnUiPreOverlay* p, void** out, void* user, bool*) { return fn(p, out, user); }
std::vector<ImTextureData*> g_frame_textures;
bool g_draw_text = true;
bool g_draw_extra_glyphs = false;

bool build_frame(float width, float height, float) {
    ImGuiIO& io = ImGui::GetIO();
    io.DisplaySize = {width, height};
    io.DeltaTime = 1.0f / 60.0f;
    ImGui_ImplVulkan_NewFrame();
    ImGui::NewFrame();
    ImGui::SetNextWindowPos({10, 10});
    ImGui::SetNextWindowSize({220, 140});
    ImGui::Begin("upload test window", nullptr, ImGuiWindowFlags_NoSavedSettings);
    if (g_draw_text) ImGui::TextUnformatted("note: tp.pos (3738.7, 843.5, 1431.0)");
    if (g_draw_extra_glyphs) ImGui::TextUnformatted("extra glyphs: @#$%&*[]{}<>~?!");
    for (ImTextureData* t : g_frame_textures)
        if (t && t->Status != ImTextureStatus_WantDestroy && t->Status != ImTextureStatus_Destroyed)
            ImGui::Image(t->GetTexRef(), {16, 16});
    ImGui::End();
    ImGui::Render();
    return true;
}

#include "upload_wait_under_test.inc"
#include "upload_loader_under_test.inc"
#include "upload_resources_under_test.inc"
#include "upload_backend_under_test.inc"
#include "upload_draw_under_test.inc"
#include "upload_destroy_device_under_test.inc"
#include "upload_hooks_under_test.inc"
#include "upload_pre_overlay_under_test.inc"

bool guarded_draw(VkQueue q, const VkPresentInfoKHR* p, VkSemaphore* wait, uint64_t t, bool covered, bool*) {
    std::lock_guard lk(g_mu);
    g_frame_serial = 0;
    g_frame_covered = covered;
    bool drew = false;
    try { drew = draw(q, p, wait, t); } catch (VkResult) {}
    g_ext.end_frame(false);
    g_drawing = false;
    return drew;
}
void guarded_collect_external() {}
#include "upload_result_under_test.inc"
#include "upload_present_under_test.inc"

VkResult VKAPI_CALL hk_create_device(VkPhysicalDevice, const VkDeviceCreateInfo*, const VkAllocationCallbacks*, VkDevice*) { return VK_SUCCESS; }
void VKAPI_CALL hk_get_queue(VkDevice, uint32_t, uint32_t, VkQueue*) {}
void VKAPI_CALL hk_get_queue2(VkDevice, const VkDeviceQueueInfo2*, VkQueue*) {}
VkResult VKAPI_CALL hk_create_surface(VkInstance, const VkWin32SurfaceCreateInfoKHR*, const VkAllocationCallbacks*, VkSurfaceKHR*) { return VK_SUCCESS; }
VkResult VKAPI_CALL hk_create_instance(const VkInstanceCreateInfo*, const VkAllocationCallbacks*, VkInstance*) { return VK_SUCCESS; }
void VKAPI_CALL hk_destroy_instance(VkInstance, const VkAllocationCallbacks*) {}
VkResult VKAPI_CALL hk_create_shader_module(VkDevice, const VkShaderModuleCreateInfo*, const VkAllocationCallbacks*, VkShaderModule*) { return VK_SUCCESS; }
void VKAPI_CALL hk_destroy_shader_module(VkDevice, VkShaderModule, const VkAllocationCallbacks*) {}
VkResult VKAPI_CALL hk_create_compute_pipelines(VkDevice, VkPipelineCache, uint32_t, const VkComputePipelineCreateInfo*, const VkAllocationCallbacks*, VkPipeline*) { return VK_SUCCESS; }
VkResult VKAPI_CALL hk_create_graphics_pipelines(VkDevice, VkPipelineCache, uint32_t, const VkGraphicsPipelineCreateInfo*, const VkAllocationCallbacks*, VkPipeline*) { return VK_SUCCESS; }
#include "upload_dispatch_under_test.inc"

ImGui_ImplVulkan_Functions g_driver_funcs;

PFN_vkVoidFunction VKAPI_CALL gdpa(VkDevice, const char* name) {
#define RET(n, f) if (std::strcmp(name, #n) == 0) return reinterpret_cast<PFN_vkVoidFunction>(f);
    RET(vkQueueWaitIdle, drv_queue_wait_idle)
    RET(vkQueueSubmit, drv_queue_submit)
    RET(vkWaitForFences, drv_wait_for_fences)
    RET(vkGetFenceStatus, drv_get_fence_status)
    RET(vkCreateSwapchainKHR, drv_create_swapchain)
    RET(vkDestroySwapchainKHR, drv_destroy_swapchain)
    RET(vkQueuePresentKHR, drv_present)
#define BACKEND(n) RET(n, g_driver_funcs.pfn_##n)
    IMGUI_VULKAN_FUNC_MAP(BACKEND)
#undef BACKEND
#undef RET
    return nullptr;
}
PFN_vkVoidFunction VKAPI_CALL gipa(VkInstance, const char* name) {
    if (std::strcmp(name, "vkGetDeviceProcAddr") == 0) return reinterpret_cast<PFN_vkVoidFunction>(gdpa);
    return gdpa(reinterpret_cast<VkDevice>(uintptr_t{3}), name);
}

void init_driver_table() {
#define FAKE(n) g_driver_funcs.pfn_##n = &Noop<PFN_##n>::call;
    IMGUI_VULKAN_FUNC_MAP(FAKE)
#undef FAKE
    g_driver_funcs.pfn_vkGetPhysicalDeviceProperties = drv_phys_props;
    g_driver_funcs.pfn_vkGetPhysicalDeviceMemoryProperties = drv_mem_props;
    g_driver_funcs.pfn_vkGetBufferMemoryRequirements = drv_reqs<VkBuffer>;
    g_driver_funcs.pfn_vkGetImageMemoryRequirements = drv_reqs<VkImage>;
    g_driver_funcs.pfn_vkCreateBuffer = drv_create_buffer;
    g_driver_funcs.pfn_vkDestroyBuffer = drv_destroy_buffer;
    g_driver_funcs.pfn_vkAllocateMemory = drv_alloc_mem;
    g_driver_funcs.pfn_vkFreeMemory = drv_free_mem;
    g_driver_funcs.pfn_vkBindBufferMemory = drv_bind_buffer;
    g_driver_funcs.pfn_vkBindImageMemory = drv_bind_image;
    g_driver_funcs.pfn_vkMapMemory = drv_map;
    g_driver_funcs.pfn_vkUnmapMemory = drv_unmap;
    g_driver_funcs.pfn_vkFlushMappedMemoryRanges = drv_flush;
    g_driver_funcs.pfn_vkCreateImage = drv_create_image;
    g_driver_funcs.pfn_vkDestroyImage = drv_destroy_image;
    g_driver_funcs.pfn_vkCreateImageView = drv_create_image_view;
    g_driver_funcs.pfn_vkDestroyImageView = drv_destroy_image_view;
    g_driver_funcs.pfn_vkCreateDescriptorPool = drv_create_desc_pool;
    g_driver_funcs.pfn_vkDestroyDescriptorPool = drv_destroy_desc_pool;
    g_driver_funcs.pfn_vkAllocateDescriptorSets = drv_alloc_desc_sets;
    g_driver_funcs.pfn_vkFreeDescriptorSets = drv_free_desc_sets;
    g_driver_funcs.pfn_vkUpdateDescriptorSets = drv_update_desc_sets;
    g_driver_funcs.pfn_vkCreateDescriptorSetLayout = drv_create_generic<VkDescriptorSetLayout, VkDescriptorSetLayoutCreateInfo>;
    g_driver_funcs.pfn_vkDestroyDescriptorSetLayout = drv_destroy_generic<VkDescriptorSetLayout>;
    g_driver_funcs.pfn_vkCreateSampler = drv_create_generic<VkSampler, VkSamplerCreateInfo>;
    g_driver_funcs.pfn_vkDestroySampler = drv_destroy_generic<VkSampler>;
    g_driver_funcs.pfn_vkCreatePipelineLayout = drv_create_generic<VkPipelineLayout, VkPipelineLayoutCreateInfo>;
    g_driver_funcs.pfn_vkDestroyPipelineLayout = drv_destroy_generic<VkPipelineLayout>;
    g_driver_funcs.pfn_vkCreateShaderModule = drv_create_generic<VkShaderModule, VkShaderModuleCreateInfo>;
    g_driver_funcs.pfn_vkDestroyShaderModule = drv_destroy_generic<VkShaderModule>;
    g_driver_funcs.pfn_vkCreateGraphicsPipelines = drv_create_pipelines;
    g_driver_funcs.pfn_vkDestroyPipeline = drv_destroy_generic<VkPipeline>;
    g_driver_funcs.pfn_vkCreateCommandPool = drv_create_cmd_pool;
    g_driver_funcs.pfn_vkDestroyCommandPool = drv_destroy_cmd_pool;
    g_driver_funcs.pfn_vkResetCommandPool = drv_reset_cmd_pool;
    g_driver_funcs.pfn_vkAllocateCommandBuffers = drv_alloc_cmd_bufs;
    g_driver_funcs.pfn_vkFreeCommandBuffers = drv_free_cmd_bufs;
    g_driver_funcs.pfn_vkBeginCommandBuffer = drv_begin_cb;
    g_driver_funcs.pfn_vkEndCommandBuffer = drv_end_cb;
    g_driver_funcs.pfn_vkCmdPipelineBarrier = drv_cmd_barrier;
    g_driver_funcs.pfn_vkCmdCopyBufferToImage = drv_cmd_copy_buf_to_img;
    g_driver_funcs.pfn_vkCmdBindDescriptorSets = drv_cmd_bind_desc_sets;
    g_driver_funcs.pfn_vkCmdDrawIndexed = drv_cmd_draw_indexed;
    g_driver_funcs.pfn_vkCreateFence = drv_create_fence;
    g_driver_funcs.pfn_vkDestroyFence = drv_destroy_fence;
    g_driver_funcs.pfn_vkResetFences = drv_reset_fences;
    g_driver_funcs.pfn_vkWaitForFences = drv_wait_for_fences;
    g_driver_funcs.pfn_vkQueueSubmit = drv_queue_submit;
    g_driver_funcs.pfn_vkQueueWaitIdle = drv_queue_wait_idle;
    g_driver_funcs.pfn_vkDeviceWaitIdle = drv_device_wait_idle;
    set_get_fence_status(g_driver_funcs, drv_get_fence_status);
}

struct TestSession {
    VkDevice dev = reinterpret_cast<VkDevice>(uintptr_t{3});
    VkQueue queue = reinterpret_cast<VkQueue>(uintptr_t{4});
    VkSwapchainKHR swap = VK_NULL_HANDLE;

    void setup(FenceMode mode = FenceMode::AutoSignal) {
        g_drv = DriverState{};
        g_drv.fence_mode = mode;
        g_failed = false;
        g_drawing = false;
        g_want_draw = true;
        g_frame_textures.clear();
        g_draw_text = true;
        g_draw_extra_glyphs = false;
        drain_timeout_warnings = 0;
        g_ext.forget_device(nullptr, dev, "test reset");
        g_swaps.clear();
        g_retired_swaps.clear();
        g_devices.clear();

        init_driver_table();
        ImGui::CreateContext();
        ImGui::GetIO().IniFilename = nullptr;
        ImGui::GetIO().Fonts->AddFontDefault();

        auto* d = new Device();
        d->instance = g_instance;
        d->physical = reinterpret_cast<VkPhysicalDevice>(uintptr_t{2});
        d->device = dev;
        d->gdpa = gdpa;
        d->fn.vkGetSwapchainImagesKHR = drv_get_swapchain_images;
        d->fn.vkCreateImageView = drv_create_image_view;
        d->fn.vkDestroyImageView = drv_destroy_image_view;
        d->fn.vkCreateRenderPass = drv_create_generic<VkRenderPass, VkRenderPassCreateInfo>;
        d->fn.vkDestroyRenderPass = drv_destroy_generic<VkRenderPass>;
        d->fn.vkCreateFramebuffer = drv_create_generic<VkFramebuffer, VkFramebufferCreateInfo>;
        d->fn.vkDestroyFramebuffer = drv_destroy_generic<VkFramebuffer>;
        d->fn.vkCreateCommandPool = drv_create_cmd_pool;
        d->fn.vkDestroyCommandPool = drv_destroy_cmd_pool;
        d->fn.vkAllocateCommandBuffers = drv_alloc_cmd_bufs;
        d->fn.vkFreeCommandBuffers = drv_free_cmd_bufs;
        d->fn.vkBeginCommandBuffer = drv_begin_cb;
        d->fn.vkEndCommandBuffer = drv_end_cb;
        d->fn.vkResetCommandBuffer = drv_reset_cb;
        d->fn.vkCmdBeginRenderPass = &Noop<PFN_vkCmdBeginRenderPass>::call;
        d->fn.vkCmdEndRenderPass = &Noop<PFN_vkCmdEndRenderPass>::call;
        d->fn.vkQueueSubmit = drv_queue_submit;
        d->fn.vkCreateFence = drv_create_fence;
        d->fn.vkDestroyFence = drv_destroy_fence;
        d->fn.vkWaitForFences = drv_wait_for_fences;
        d->fn.vkResetFences = drv_reset_fences;
        d->fn.vkCreateSemaphore = drv_create_generic<VkSemaphore, VkSemaphoreCreateInfo>;
        d->fn.vkDestroySemaphore = drv_destroy_generic<VkSemaphore>;
        d->fn.vkDeviceWaitIdle = drv_device_wait_idle;
        d->fn.vkGetFenceStatus = drv_get_fence_status;
        d->fn.vkCmdPipelineBarrier = drv_cmd_barrier;
        g_devices[dev] = d;
        g_dev = d;

        R.gdpa = gdpa;
        R.gipa = gipa;
        R.create_swapchain = drv_create_swapchain;
        R.destroy_swapchain = drv_destroy_swapchain;
        R.present = drv_present;
        R.destroy_device = +[](VkDevice, const VkAllocationCallbacks*) {};

        check(ImGui_ImplVulkan_LoadFunctions(VK_API_VERSION_1_0, imgui_loader), "imgui_loader loads Vulkan fns");

        VkSwapchainCreateInfoKHR sci{VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR};
        sci.presentMode = VK_PRESENT_MODE_FIFO_KHR;
        sci.imageFormat = VK_FORMAT_R8G8B8A8_UNORM;
        sci.imageExtent = {1280, 720};
        sci.minImageCount = 3;
        sci.imageUsage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
        hk_create_swapchain(dev, &sci, nullptr, &swap);
    }

    void present_frame(uint32_t img_index = 0) {
        VkSemaphore game_sem = reinterpret_cast<VkSemaphore>(uintptr_t{7});
        g_drv.sem_signalled[game_sem] = true;
        VkPresentInfoKHR pi{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
        pi.swapchainCount = 1;
        pi.pSwapchains = &swap;
        pi.pImageIndices = &img_index;
        pi.waitSemaphoreCount = 1;
        pi.pWaitSemaphores = &game_sem;
        g_drv.in_present_call = true;
        hk_present(queue, &pi);
        g_drv.in_present_call = false;
    }

    void teardown(bool check_clean_live = true) {
        g_drv.in_drain_call = true;
        const unsigned losses = stages::losses;
        const bool active = g_swap_device.load() == dev;
        hk_destroy_device(dev, nullptr);
        check(stages::losses == losses + active, "only loss of the swap device invalidates frame watches");
        g_drv.in_drain_call = false;
        g_swaps.clear();
        g_retired_swaps.clear();
        g_devices.clear();
        g_dev = nullptr;
        ImGui::DestroyContext();
        if (check_clean_live) {
            check(g_drv.live.empty(), "device teardown freed every tracked Vulkan resource without leaks");
        }
        g_drv.live.clear();
        g_drv.flights.clear();
    }
};

// 1. Slow/unsignalled upload fence (>100 ms, ~3 FPS backgrounded GPU) never disables overlay & retires on completion.
void test_slow_background_upload_never_disables() {
    TestSession s;
    s.setup(FenceMode::HoldAll);

    // Frame 1: creates font atlas + renders note text with unsignalled upload fence.
    s.present_frame(0);
    check(!g_failed, "slow unsignalled upload fence never disables the overlay");
    check(g_drv.idle_calls == 0, "upload never calls vkQueueWaitIdle");
    check(g_drv.present_wait_calls == 0, "upload never blocks on vkWaitForFences inside present()");
    check(g_drv.overlay_submits == 1 && g_drv.upload_submits == 1, "first frame submits upload and draws overlay");
    check(in_flight_upload_count() == 1, "staging buffer remains in flight while fence is unsignalled");

    // Frame 2 & 3: still unsignalled (~3 FPS backgrounded), draw new glyphs (WantUpdates).
    g_draw_extra_glyphs = true;
    s.present_frame(1);
    s.present_frame(2);
    check(!g_failed && g_drv.overlay_submits == 3, "overlay continues drawing across multiple slow frames");
    check(g_drv.present_wait_calls == 0 && g_drv.idle_calls == 0, "no blocking waits on slow GPU frames");

    // Later, GPU finishes the slow upload fence -> next frame retires staging buffer cleanly.
    const size_t buffers_before = g_drv.live_buffers.size();
    signal_oldest_upload();
    s.present_frame(0);
    check(g_drv.live_buffers.size() < buffers_before, "staging buffer is freed once its fence signals");
    check(!g_failed, "overlay remains healthy after slow upload completes");

    signal_all_non_wedged();
    s.teardown();
}

// 2. Full upload ring backpressure: defers WantCreate & WantUpdates cleanly, skips deferred WantCreate draw without null descriptor!
void test_ring_backpressure_defers_and_skips_null_draw() {
    TestSession s;
    s.setup(FenceMode::HoldAll);

    // Frame 1: font atlas upload takes slot 0.
    s.present_frame(0);
    check(!g_failed && g_drv.upload_submits == 1, "font atlas consumes slot 0");

    // Queue 24 new user textures (more than any 16-slot ring) + add them to draw list!
    std::vector<ImTextureData> textures(24);
    for (auto& t : textures) {
        t.Create(ImTextureFormat_RGBA32, 8, 8);
        t.SetStatus(ImTextureStatus_WantCreate);
        ImGui::RegisterUserTexture(&t);
        g_frame_textures.push_back(&t);
    }

    s.present_frame(1);
    check(!g_failed, "saturating the upload ring never disables the overlay");
    check(g_drv.present_wait_calls == 0 && g_drv.idle_calls == 0, "ring saturation never blocks or waits");
    check(g_drv.draw_calls > 0, "ready textures still draw while deferred WantCreate draw cmds are skipped");

    size_t uploaded = 0, deferred = 0;
    for (const auto& t : textures) {
        if (t.Status == ImTextureStatus_OK && t.TexID != ImTextureID_Invalid) ++uploaded;
        else if (t.Status == ImTextureStatus_WantCreate && t.TexID == ImTextureID_Invalid && t.BackendUserData == nullptr) ++deferred;
    }
    check(uploaded > 0 && deferred > 0 && uploaded + deferred == textures.size(),
          "ring accepts up to capacity and cleanly defers excess WantCreate textures without setting partial TexID");

    // Verify WantUpdates is also cleanly deferred while ring is full (UpdateRect preserved!).
    ImTextureData* ready_tex = nullptr;
    for (auto& t : textures) if (t.Status == ImTextureStatus_OK) { ready_tex = &t; break; }
    check(ready_tex != nullptr, "at least one texture uploaded before ring filled");
    if (ready_tex) {
        ready_tex->UpdateRect = {1, 2, 3, 4};
        ready_tex->SetStatus(ImTextureStatus_WantUpdates);
        s.present_frame(2);
        check(!g_failed && ready_tex->Status == ImTextureStatus_WantUpdates,
              "WantUpdates is deferred when ring is full");
        check(ready_tex->UpdateRect.x == 1 && ready_tex->UpdateRect.y == 2 &&
              ready_tex->UpdateRect.w == 3 && ready_tex->UpdateRect.h == 4,
              "deferred WantUpdates preserves UpdateRect for next frame");
    }

    // Signal all in-flight fences and pump frames until every deferred texture + update drains.
    for (int round = 0; round < 6; ++round) {
        signal_all_non_wedged();
        s.present_frame(static_cast<uint32_t>(round % 3));
    }
    size_t all_ok = 0;
    for (const auto& t : textures) {
        if (t.Status == ImTextureStatus_OK && t.TexID != ImTextureID_Invalid) ++all_ok;
    }
    check(all_ok == textures.size() && !g_failed,
          "all deferred textures upload and draw cleanly once earlier fences signal");

    g_frame_textures.clear();
    signal_all_non_wedged();
    s.teardown(true);
    for (auto& t : textures) t.DestroyPixels();
}

// 3. Repeated WantUpdates & WantDestroy on a texture with in-flight upload(s) stays safe (no UAF or layout hazard).
void test_in_flight_update_and_destroy_serialization() {
    TestSession s;
    s.setup(FenceMode::HoldAll);

    // Frame 1: font atlas takes slot 0.
    s.present_frame(0);

    ImTextureData tex;
    tex.Create(ImTextureFormat_RGBA32, 16, 16);
    tex.SetStatus(ImTextureStatus_WantCreate);
    ImGui::RegisterUserTexture(&tex);
    g_frame_textures.push_back(&tex);

    // Frame 2: WantCreate -> slot 1 in flight (fence F1 unsignalled).
    s.present_frame(1);
    check(tex.Status == ImTextureStatus_OK && tex.TexID != ImTextureID_Invalid, "texture created asynchronously");
    const size_t inflight_after_create = in_flight_upload_count();
    check(inflight_after_create >= 2, "font + texture create uploads are both in flight");

    // Frame 3: WantUpdates on same texture while create upload F1 is STILL unsignalled!
    tex.UpdateRect = {0, 0, 4, 4};
    tex.SetStatus(ImTextureStatus_WantUpdates);
    s.present_frame(2);
    check(!g_failed && tex.Status == ImTextureStatus_OK, "in-flight texture update serializes cleanly on queue");
    check(in_flight_upload_count() == inflight_after_create + 1, "second upload uses an independent slot");

    // Frame 4..7: Request WantDestroy while both F1 and F2 are STILL unsignalled!
    g_frame_textures.clear();
    tex.DestroyPixels();
    tex.SetStatus(ImTextureStatus_WantDestroy);
    for (int f = 0; f < 4; ++f) {
        tex.UnusedFrames = f + 1;
        s.present_frame(static_cast<uint32_t>(f % 3));
        check(tex.Status == ImTextureStatus_WantDestroy && tex.BackendUserData != nullptr,
              "WantDestroy defers while an upload for this texture is still in flight");
    }

    // Signal F0 (font) and F1 (create), leaving F2 (update) still unsignalled -> must STILL defer!
    signal_oldest_upload(); // F0
    signal_oldest_upload(); // F1
    tex.UnusedFrames = 10;
    s.present_frame(0);
    check(tex.Status == ImTextureStatus_WantDestroy && tex.BackendUserData != nullptr,
          "WantDestroy still defers while the texture's second upload fence is unsignalled");

    // Signal F2 -> next frame destroys texture cleanly!
    signal_oldest_upload();
    s.present_frame(1);
    check(tex.Status == ImTextureStatus_Destroyed && tex.BackendUserData == nullptr && tex.TexID == ImTextureID_Invalid,
          "texture is destroyed immediately once its last in-flight upload fence signals");

    ImGui::UnregisterUserTexture(&tex);
    signal_all_non_wedged();
    s.teardown();
}

// 4. Device/overlay shutdown drains in-flight uploads cleanly (SignalOnDrainWait + Wedged 5 s bounded timeout).
void test_shutdown_drain_and_wedged_timeout() {
    // 4a. Slow upload at shutdown after g_failed skipped vkDeviceWaitIdle drains via 5 s vkWaitForFences and frees all resources.
    {
        TestSession s;
        s.setup(FenceMode::SignalOnDrainWait);
        s.present_frame(0);
        // Complete the swapchain draw fence (simulating prior frame draw finished before a later failure), leaving upload in flight.
        for (auto it = g_drv.flights.begin(); it != g_drv.flights.end();) {
            if (!it->second.is_upload) {
                VkFence f = reinterpret_cast<VkFence>(it->first);
                ++it;
                signal_flight(f);
            } else ++it;
        }
        check(!g_failed && in_flight_upload_count() == 1, "slow upload in flight before teardown");
        g_failed = true; // simulate earlier overlay failure so hk_destroy_device skips vkDeviceWaitIdle and relies on 5 s upload drain
        const uint32_t waits_before = g_drv.wait_calls;
        s.teardown(true);
        check(g_drv.wait_calls == waits_before + 1 && g_drv.max_wait_timeout == 5000000000ull,
              "device teardown drains in-flight upload fences with 5-second deadline");
    }

    // 4b. Wedged GPU: 5 s drain times out once without hanging and NEVER frees still-in-flight upload/image resources.
    {
        TestSession s;
        s.setup(FenceMode::HoldAll);
        // Frame 1: font atlas uploads and finishes cleanly.
        s.present_frame(0);
        signal_all_non_wedged();
        s.present_frame(1); // retires slot 0

        // Frame 3: submit a wedged upload on a user texture.
        ImTextureData tex;
        tex.Create(ImTextureFormat_RGBA32, 16, 16);
        tex.SetStatus(ImTextureStatus_WantCreate);
        ImGui::RegisterUserTexture(&tex);
        g_drv.fence_mode = FenceMode::WedgedForever;
        s.present_frame(2);
        check(in_flight_upload_count() == 1, "wedged upload is in flight");
        const size_t buffers_in_flight = g_drv.live_buffers.size();
        const size_t images_in_flight = g_drv.live_images.size();
        const uint32_t waits_before = g_drv.wait_calls;

        // Teardown with wedged GPU: must bound wait to 5s once, log once, and keep wedged slot/texture handles intact!
        g_frame_textures.clear();
        s.teardown(false);
        check(g_drv.wait_calls == waits_before + 1 && g_drv.max_wait_timeout == 5000000000ull,
              "wedged shutdown drain performs one bounded 5-second vkWaitForFences");
        check(drain_timeout_warnings == 1, "wedged shutdown drain logs timeout warning once");
        check(g_drv.live_buffers.size() >= 1 && g_drv.live_images.size() >= 1,
              "wedged shutdown never frees staging buffers or target images while fence is unsignalled");
        (void)buffers_in_flight;
        (void)images_in_flight;
        tex.DestroyPixels();
    }
}

// 5. OOM on staging allocation or budget refusal cleans up cleanly without leaking or corrupting the ring.
void test_oom_staging_cleanup_and_ring_integrity() {
    // 5a. OOM during WantCreate staging allocation while an earlier upload is in flight.
    {
        TestSession s;
        s.setup(FenceMode::HoldAll);
        s.present_frame(0); // font atlas in flight in slot 0

        ImTextureData tex;
        tex.Create(ImTextureFormat_RGBA32, 16, 16);
        tex.SetStatus(ImTextureStatus_WantCreate);
        ImGui::RegisterUserTexture(&tex);

        // Inject OOM at vkCreateBuffer (or vkAllocateMemory) on the next upload:
        // WantCreate does: 1=CreateImage, 2=AllocMem(image), 3=CreateImageView, 4=AllocDescSet, 5=CreateBuffer(staging), 6=AllocMem(staging), 7=MapMem
        g_drv.alloc_count = 0;
        g_drv.oom_after_allocs = 6; // fail staging vkAllocateMemory!
        s.present_frame(1);
        check(g_failed && g_drv.calls_after_failure == 0, "staging OOM stops cleanly at failure boundary with zero follow-on work");
        check(tex.BackendUserData == nullptr && tex.TexID == ImTextureID_Invalid, "failed WantCreate frees partial texture and leaves TexID invalid");
        check(in_flight_upload_count() == 1, "earlier in-flight slot 0 remains untouched after OOM");

        g_drv.fail_triggered = false;
        g_drv.oom_after_allocs = 0;
        ImGui::UnregisterUserTexture(&tex);
        tex.DestroyPixels();
        signal_all_non_wedged();
        s.teardown(true);
    }

    // 5b. Non-throwing backend check: if CheckVkResultFn does not throw on OOM, ring does not wedge or leak.
    {
        g_drv = DriverState{};
        g_drv.fence_mode = FenceMode::AutoSignal;
        init_driver_table();
        ImGui::CreateContext();
        ImGui::GetIO().IniFilename = nullptr;
        ImGui_ImplVulkan_LoadFunctions(VK_API_VERSION_1_0, [](const char* n, void*) { return gipa(nullptr, n); });
        ImGui_ImplVulkan_InitInfo ii{};
        ii.ApiVersion = VK_API_VERSION_1_0;
        ii.Instance = reinterpret_cast<VkInstance>(uintptr_t{1});
        ii.PhysicalDevice = reinterpret_cast<VkPhysicalDevice>(uintptr_t{2});
        ii.Device = reinterpret_cast<VkDevice>(uintptr_t{3});
        ii.Queue = reinterpret_cast<VkQueue>(uintptr_t{4});
        ii.MinImageCount = ii.ImageCount = 2;
        ii.DescriptorPoolSize = 1024;
        ii.PipelineInfoMain.RenderPass = reinterpret_cast<VkRenderPass>(uintptr_t{5});
        ii.CheckVkResultFn = [](VkResult r) { kui::vkmem::stop_on_error(r); };
        check(ImGui_ImplVulkan_Init(&ii), "standalone backend init succeeds");

        ImTextureData tex1, tex2;
        tex1.Create(ImTextureFormat_RGBA32, 16, 16);
        tex1.SetStatus(ImTextureStatus_WantCreate);
        ImGui_ImplVulkan_UpdateTexture(&tex1);
        check(tex1.Status == ImTextureStatus_OK, "tex1 uploads");

        // Trigger OOM on tex1 WantUpdates staging buffer allocation
        tex1.UpdateRect = {0, 0, 4, 4};
        tex1.SetStatus(ImTextureStatus_WantUpdates);
        g_drv.alloc_count = 0;
        g_drv.oom_after_allocs = 2; // fail staging vkAllocateMemory
        bool caught = false;
        try { ImGui_ImplVulkan_UpdateTexture(&tex1); } catch (VkResult) { caught = true; }
        check(caught && g_drv.calls_after_failure == 0, "WantUpdates staging OOM unwinds cleanly");
        g_drv.fail_triggered = false;
        g_drv.oom_after_allocs = 0;

        // Subsequent upload still has uncorrupted ring slots.
        tex2.Create(ImTextureFormat_RGBA32, 16, 16);
        tex2.SetStatus(ImTextureStatus_WantCreate);
        ImGui_ImplVulkan_UpdateTexture(&tex2);
        check(tex2.Status == ImTextureStatus_OK && tex2.TexID != ImTextureID_Invalid,
              "ring remains usable and uncorrupted after staging OOM");

        ImGui_ImplVulkan_NewFrame();
        ImGui_ImplVulkan_DestroyTexture(&tex1);
        ImGui_ImplVulkan_DestroyTexture(&tex2);
        tex1.DestroyPixels();
        tex2.DestroyPixels();
        ImGui_ImplVulkan_Shutdown();
        ImGui::DestroyContext();
        check(g_drv.live.empty(), "standalone OOM recovery leaves zero leaked resources");
        g_drv.live.clear();
    }
}

// 6. The game presents from another queue of the same family (vk.cpp mixed_queues). Pipeline barriers order work on one
//    queue only: uploads follow the queue the overlay frame is submitted on, and a frame neither samples nor uploads again
//    to a texture whose upload is still unfinished on another queue (the old upload wait finished it on the CPU first).
void test_present_queue_change_orders_uploads() {
    TestSession s;
    s.setup(FenceMode::HoldAll);
    s.present_frame(0);  // the font atlas's create upload stays in flight on the first queue
    check(!g_failed && in_flight_upload_count() == 1, "font atlas upload in flight on the first present queue");
    ImTextureData* atlas = ImGui::GetIO().Fonts->TexData;

    s.queue = reinterpret_cast<VkQueue>(uintptr_t{5});
    g_draw_extra_glyphs = true;  // new glyphs: the atlas wants an update while its create upload is unfinished elsewhere
    ImTextureData tex;
    tex.Create(ImTextureFormat_RGBA32, 16, 16);
    tex.SetStatus(ImTextureStatus_WantCreate);
    ImGui::RegisterUserTexture(&tex);
    g_frame_textures.push_back(&tex);
    const uint32_t frames_before = g_drv.overlay_submits;
    s.present_frame(1);
    check(!g_failed && g_drv.overlay_submits == frames_before + 1, "a present from another queue keeps drawing the overlay");
    check(g_drv.present_wait_calls == 0 && g_drv.idle_calls == 0, "a present queue change never blocks on the earlier upload");
    bool on_second = false;
    for (const auto& [fid, fl] : g_drv.flights)
        if (fl.is_upload && fl.queue == s.queue) on_second = true;
    check(on_second && tex.Status == ImTextureStatus_OK, "new uploads go to the queue the overlay frame is submitted on");
    check(atlas->Status == ImTextureStatus_WantUpdates,
          "an update waits while the texture's earlier upload is unfinished on another queue");

    // the first queue's upload finishes: the atlas update goes to the present queue and the text draws again
    signal_all_non_wedged();
    const uint32_t draws_before = g_drv.draw_calls;
    s.present_frame(2);
    check(!g_failed && atlas->Status == ImTextureStatus_OK, "the deferred update runs once the other queue's upload finished");
    s.present_frame(0);
    check(g_drv.draw_calls > draws_before + 1, "the overlay samples the atlas again once no upload is unfinished elsewhere");
    check(g_drv.war_barriers > 0 && g_drv.raw_barriers > 0, "update and upload barriers were checked against the fragment stage");

    g_frame_textures.clear();
    signal_all_non_wedged();
    s.teardown();
    tex.DestroyPixels();
}

// 7. A wedged GPU with several uploads in flight: teardown waits once for all their fences together, 5 s in all (not
//    5 s per slot), and keeps every unfinished upload's resources.
void test_wedged_drain_is_one_aggregate_wait() {
    TestSession s;
    s.setup(FenceMode::HoldAll);
    s.present_frame(0);
    signal_all_non_wedged();
    s.present_frame(1);  // the atlas upload retired

    g_drv.fence_mode = FenceMode::WedgedForever;
    std::vector<ImTextureData> textures(5);
    for (auto& t : textures) {
        t.Create(ImTextureFormat_RGBA32, 8, 8);
        t.SetStatus(ImTextureStatus_WantCreate);
        ImGui::RegisterUserTexture(&t);
    }
    s.present_frame(2);
    check(!g_failed && in_flight_upload_count() == textures.size(), "five wedged uploads in flight in five ring slots");
    const uint32_t waits_before = g_drv.wait_calls;
    s.teardown(false);
    check(g_drv.wait_calls == waits_before + 1 && g_drv.last_wait_count == textures.size() &&
              g_drv.max_wait_timeout == 5000000000ull,
          "teardown drains every in-flight upload with one 5-second wait for all fences");
    check(drain_timeout_warnings == 1, "the timed-out drain is logged once");
    check(g_drv.live_buffers.size() >= textures.size() && g_drv.live_images.size() >= textures.size(),
          "the timed-out drain keeps every unfinished upload's staging buffer and image");
    for (auto& t : textures) t.DestroyPixels();
}

// What a pre-overlay subscriber (kiln.screen) is handed. It takes no frame, so the game's semaphores stay the overlay's to wait on.
struct Seen {
    int calls = 0;
    uintptr_t image = 0;
    std::vector<uintptr_t> list;  // kiln.ui's own list, past the end of the public struct (pre_overlay_list.h)
} g_seen;

bool KILN_CALL see_frame(const KilnUiPreOverlay* p, void**, void*) {
    ++g_seen.calls;
    g_seen.image = reinterpret_cast<uintptr_t>(p->image);
    g_seen.list.clear();
    if (p->size >= sizeof(KilnUiPreOverlayList)) {
        const auto* l = reinterpret_cast<const KilnUiPreOverlayList*>(p);
        if (l->magic == kKilnUiPreOverlayListMagic && l->images) {
            g_seen.list.resize(l->image_count);
            static_assert(sizeof(uintptr_t) == sizeof(void*));
            std::memcpy(g_seen.list.data(), l->images, l->image_count * sizeof(uintptr_t));
        }
    }
    return false;
}

void watch_frames(bool on) {
    g_seen = Seen{};
    g_pre_overlay.clear();
    if (on) g_pre_overlay.push_back({1, 0, see_frame, nullptr, nullptr});
    g_pre_demand = on ? 1 : 0;
}

uintptr_t view_of(VkSwapchainKHR swap, uint32_t index) {
    const Swap& s = g_swaps[swap];
    return index < s.views.size() ? g_drv.view_image[reinterpret_cast<uintptr_t>(s.views[index])] : 0;
}

// 8. KR-JPQD: one swapchain, two answers. The subscriber's image and the overlay's are the same one, because both use one list.
void test_one_image_list_for_overlay_and_subscriber() {
    TestSession s;
    s.setup();
    g_drv.swap_answers = {{0x500000, 3}, {0x900000, 3}};
    watch_frames(true);
    s.present_frame(1);
    check(g_seen.calls == 1, "the pre-overlay subscriber gets the frame");
    check(g_seen.image == view_of(s.swap, 1), "the subscriber's image is the one the overlay draws on");
    check(g_seen.list.size() == 3 && g_seen.list[1] == g_seen.image, "the subscriber gets the whole list, with the frame's image in it");
    check(g_drv.swap_asked == 1, "the swapchain is asked for its images once for both");
    check(!g_failed, "the overlay stays on");
    s.teardown();
    watch_frames(false);
}

// 9. A presented image past the end of the list: it is read once more, and the overlay's views with it. A second time: off.
void test_image_past_the_list_is_read_once_more() {
    TestSession s;
    s.setup();
    g_drv.swap_answers = {{0x500000, 2}, {0x900000, 3}};
    watch_frames(true);
    s.present_frame(0);
    check(g_seen.calls == 1 && g_seen.list.size() == 2 && view_of(s.swap, 0) == 0x500000, "the first list is used");
    const uint32_t drawn = g_drv.overlay_submits;
    s.present_frame(2);
    check(!g_failed, "an image past the list turns nothing off the first time");
    check(g_seen.calls == 2 && g_seen.image == 0x900002 && g_seen.list.size() == 3, "the subscriber gets the list read again");
    check(view_of(s.swap, 2) == 0x900002, "the overlay's views are made again for that list");
    check(g_drv.overlay_submits == drawn + 1, "and it draws the frame");
    s.present_frame(1);
    check(!g_failed && g_seen.image == 0x900001 && g_drv.swap_asked == 2, "from then on the new list is used, without asking again");
    g_drv.swap_answers.push_back({0xa00000, 5});
    s.present_frame(3);
    check(g_failed, "an image past the list a second time turns the overlay off");
    check(g_seen.calls == 3, "the subscriber gets no frame kiln.ui has no image for");
    signal_all_non_wedged();  // the game waits for its device before it destroys it (Kiln, turned off, waits no more)
    s.teardown();
    watch_frames(false);
}

// 10. Pre-overlay only (overlay not drawing): a second image past the list still turns drawing off instead of leaving
// stale handles running for lower indices.
void test_pre_overlay_only_second_mismatch_turns_off() {
    TestSession s;
    s.setup();
    g_want_draw = false;
    g_drv.swap_answers = {{0x500000, 2}, {0x900000, 3}, {0xa00000, 5}};
    watch_frames(true);
    s.present_frame(0);
    check(g_seen.calls == 1 && g_seen.image == 0x500000 && !g_failed, "initial pre-overlay frame uses first list");
    s.present_frame(2);
    check(g_seen.calls == 2 && g_seen.image == 0x900002 && !g_failed, "first out-of-range index re-reads list once");
    s.present_frame(3);
    check(g_failed, "second out-of-range index turns drawing off even when overlay is not drawing");
    check(g_seen.calls == 2, "subscriber is not called for the out-of-range frame");
    s.present_frame(0);
    check(g_seen.calls == 2, "subscriber does not keep receiving stale handles after turning off");
    s.teardown();
    watch_frames(false);
}

} // namespace bridge

int main() {
    bridge::test_slow_background_upload_never_disables();
    bridge::test_ring_backpressure_defers_and_skips_null_draw();
    bridge::test_in_flight_update_and_destroy_serialization();
    bridge::test_shutdown_drain_and_wedged_timeout();
    bridge::test_oom_staging_cleanup_and_ring_integrity();
    bridge::test_present_queue_change_orders_uploads();
    bridge::test_wedged_drain_is_one_aggregate_wait();
    bridge::test_one_image_list_for_overlay_and_subscriber();
    bridge::test_image_past_the_list_is_read_once_more();
    bridge::test_pre_overlay_only_second_mismatch_turns_off();
    std::printf("vk_upload: %d checks, %d failures\n", g_checks, g_errors);
    return g_errors ? 1 : 0;
}
