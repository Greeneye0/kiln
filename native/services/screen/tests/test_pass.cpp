// SPDX-License-Identifier: MIT
// kiln.screen's pass (pass.cpp) over a fake Vulkan driver, no GPU: which images it draws on. kiln.ui hands it the swapchain's image list with
// each frame (pre_overlay_list.h); a frame generation mod's vulkan-1.dll answered the pass's own vkGetSwapchainImagesKHR with other images
// for the same swapchain, and the pass turned itself off (KR-JPQD).
#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>

#include <chrono>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <thread>
#include <type_traits>
#include <vector>

#include "../ui/pre_overlay_list.h"
#include "pass.h"

namespace {

int checks = 0, failures = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (!ok) {
        ++failures;
        std::printf("FAIL: %s\n", what);
    }
}

// ---- the fake driver ----------------------------------------------------------------------------------------------------------------

uintptr_t next_handle = 0x1000;
template <class H>
H handle(uintptr_t v) {
    return reinterpret_cast<H>(v);
}
uintptr_t swapchain_first = 0x500000;  // what vkGetSwapchainImagesKHR answers: images swapchain_first + i
uint32_t swapchain_count = 3;
uint32_t own_questions = 0;
std::map<uintptr_t, uintptr_t> view_image;
std::map<uintptr_t, uint32_t> live;  // what was made and not destroyed, by handle
uintptr_t copied_from = 0;           // the image the last recorded frame copied the game's picture from
std::vector<std::string> log_lines;

VKAPI_ATTR VkResult VKAPI_CALL get_images(VkDevice, VkSwapchainKHR, uint32_t* n, VkImage* out) {
    *n = swapchain_count;
    if (!out) return VK_SUCCESS;
    ++own_questions;
    for (uint32_t i = 0; i < swapchain_count; ++i) out[i] = handle<VkImage>(swapchain_first + i);
    return VK_SUCCESS;
}

// every "create X": a new handle; every "destroy X": it goes
template <class H, class Info>
VKAPI_ATTR VkResult VKAPI_CALL make(VkDevice, const Info*, const VkAllocationCallbacks*, H* out) {
    *out = handle<H>(++next_handle);
    live[next_handle] = 1;
    return VK_SUCCESS;
}
template <class H>
VKAPI_ATTR void VKAPI_CALL drop(VkDevice, H h, const VkAllocationCallbacks*) {
    if (h) live.erase(reinterpret_cast<uintptr_t>(h));
}
VKAPI_ATTR VkResult VKAPI_CALL make_view(VkDevice d, const VkImageViewCreateInfo* info, const VkAllocationCallbacks* a, VkImageView* out) {
    make<VkImageView>(d, info, a, out);
    view_image[reinterpret_cast<uintptr_t>(*out)] = reinterpret_cast<uintptr_t>(info->image);
    return VK_SUCCESS;
}
VKAPI_ATTR void VKAPI_CALL reqs_image(VkDevice, VkImage, VkMemoryRequirements* r) { *r = {4096, 256, 1}; }
VKAPI_ATTR void VKAPI_CALL reqs_buffer(VkDevice, VkBuffer, VkMemoryRequirements* r) { *r = {4096, 256, 1}; }
VKAPI_ATTR VkResult VKAPI_CALL bind_image(VkDevice, VkImage, VkDeviceMemory, VkDeviceSize) { return VK_SUCCESS; }
VKAPI_ATTR VkResult VKAPI_CALL bind_buffer(VkDevice, VkBuffer, VkDeviceMemory, VkDeviceSize) { return VK_SUCCESS; }
unsigned char mapped[1 << 20];
VKAPI_ATTR VkResult VKAPI_CALL map_memory(VkDevice, VkDeviceMemory, VkDeviceSize, VkDeviceSize, VkMemoryMapFlags, void** out) {
    *out = mapped;
    return VK_SUCCESS;
}
VKAPI_ATTR VkResult VKAPI_CALL alloc_commands(VkDevice, const VkCommandBufferAllocateInfo* info, VkCommandBuffer* out) {
    for (uint32_t i = 0; i < info->commandBufferCount; ++i) out[i] = handle<VkCommandBuffer>(++next_handle);
    return VK_SUCCESS;
}
VKAPI_ATTR void VKAPI_CALL free_commands(VkDevice, VkCommandPool, uint32_t, const VkCommandBuffer*) {}
VKAPI_ATTR VkResult VKAPI_CALL begin_commands(VkCommandBuffer, const VkCommandBufferBeginInfo*) { return VK_SUCCESS; }
VKAPI_ATTR VkResult VKAPI_CALL end_commands(VkCommandBuffer) { return VK_SUCCESS; }
VKAPI_ATTR VkResult VKAPI_CALL reset_commands(VkCommandBuffer, VkCommandBufferResetFlags) { return VK_SUCCESS; }
VKAPI_ATTR void VKAPI_CALL begin_pass(VkCommandBuffer, const VkRenderPassBeginInfo*, VkSubpassContents) {}
VKAPI_ATTR void VKAPI_CALL end_pass(VkCommandBuffer) {}
VKAPI_ATTR void VKAPI_CALL bind_pipeline(VkCommandBuffer, VkPipelineBindPoint, VkPipeline) {}
VKAPI_ATTR void VKAPI_CALL bind_sets(VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint32_t, uint32_t, const VkDescriptorSet*, uint32_t,
                                     const uint32_t*) {}
VKAPI_ATTR void VKAPI_CALL viewport(VkCommandBuffer, uint32_t, uint32_t, const VkViewport*) {}
VKAPI_ATTR void VKAPI_CALL scissor(VkCommandBuffer, uint32_t, uint32_t, const VkRect2D*) {}
VKAPI_ATTR void VKAPI_CALL draw(VkCommandBuffer, uint32_t, uint32_t, uint32_t, uint32_t) {}
VKAPI_ATTR void VKAPI_CALL barrier(VkCommandBuffer, VkPipelineStageFlags, VkPipelineStageFlags, VkDependencyFlags, uint32_t, const VkMemoryBarrier*,
                                   uint32_t, const VkBufferMemoryBarrier*, uint32_t, const VkImageMemoryBarrier*) {}
VKAPI_ATTR void VKAPI_CALL copy_image(VkCommandBuffer, VkImage from, VkImageLayout, VkImage, VkImageLayout, uint32_t, const VkImageCopy*) {
    copied_from = reinterpret_cast<uintptr_t>(from);
}
VKAPI_ATTR VkResult VKAPI_CALL submit(VkQueue, uint32_t, const VkSubmitInfo*, VkFence) { return VK_SUCCESS; }
VKAPI_ATTR VkResult VKAPI_CALL wait_fences(VkDevice, uint32_t, const VkFence*, VkBool32, uint64_t) { return VK_SUCCESS; }
VKAPI_ATTR VkResult VKAPI_CALL fence_status(VkDevice, VkFence) { return VK_SUCCESS; }
VKAPI_ATTR VkResult VKAPI_CALL reset_fences(VkDevice, uint32_t, const VkFence*) { return VK_SUCCESS; }
VKAPI_ATTR VkResult VKAPI_CALL pipelines(VkDevice, VkPipelineCache, uint32_t n, const VkGraphicsPipelineCreateInfo*, const VkAllocationCallbacks*,
                                         VkPipeline* out) {
    for (uint32_t i = 0; i < n; ++i) {
        out[i] = handle<VkPipeline>(++next_handle);
        live[next_handle] = 1;
    }
    return VK_SUCCESS;
}
VKAPI_ATTR VkResult VKAPI_CALL alloc_sets(VkDevice, const VkDescriptorSetAllocateInfo* info, VkDescriptorSet* out) {
    for (uint32_t i = 0; i < info->descriptorSetCount; ++i) out[i] = handle<VkDescriptorSet>(++next_handle);
    return VK_SUCCESS;
}
VKAPI_ATTR void VKAPI_CALL update_sets(VkDevice, uint32_t, const VkWriteDescriptorSet*, uint32_t, const VkCopyDescriptorSet*) {}

VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL gdpa(VkDevice, const char* name) {
    const std::string_view n = name;
#define FN(vk, f) \
    if (n == #vk) return reinterpret_cast<PFN_vkVoidFunction>(static_cast<PFN_##vk>(f));
    FN(vkGetSwapchainImagesKHR, get_images)
    FN(vkCreateImageView, make_view)
    FN(vkDestroyImageView, drop<VkImageView>)
    FN(vkCreateImage, (make<VkImage, VkImageCreateInfo>))
    FN(vkDestroyImage, drop<VkImage>)
    FN(vkGetImageMemoryRequirements, reqs_image)
    FN(vkAllocateMemory, (make<VkDeviceMemory, VkMemoryAllocateInfo>))
    FN(vkFreeMemory, drop<VkDeviceMemory>)
    FN(vkBindImageMemory, bind_image)
    FN(vkCreateBuffer, (make<VkBuffer, VkBufferCreateInfo>))
    FN(vkDestroyBuffer, drop<VkBuffer>)
    FN(vkGetBufferMemoryRequirements, reqs_buffer)
    FN(vkBindBufferMemory, bind_buffer)
    FN(vkMapMemory, map_memory)
    FN(vkCreateRenderPass, (make<VkRenderPass, VkRenderPassCreateInfo>))
    FN(vkDestroyRenderPass, drop<VkRenderPass>)
    FN(vkCreateFramebuffer, (make<VkFramebuffer, VkFramebufferCreateInfo>))
    FN(vkDestroyFramebuffer, drop<VkFramebuffer>)
    FN(vkCreateCommandPool, (make<VkCommandPool, VkCommandPoolCreateInfo>))
    FN(vkDestroyCommandPool, drop<VkCommandPool>)
    FN(vkAllocateCommandBuffers, alloc_commands)
    FN(vkFreeCommandBuffers, free_commands)
    FN(vkBeginCommandBuffer, begin_commands)
    FN(vkEndCommandBuffer, end_commands)
    FN(vkResetCommandBuffer, reset_commands)
    FN(vkCmdBeginRenderPass, begin_pass)
    FN(vkCmdEndRenderPass, end_pass)
    FN(vkCmdBindPipeline, bind_pipeline)
    FN(vkCmdBindDescriptorSets, bind_sets)
    FN(vkCmdSetViewport, viewport)
    FN(vkCmdSetScissor, scissor)
    FN(vkCmdDraw, draw)
    FN(vkCmdPipelineBarrier, barrier)
    FN(vkCmdCopyImage, copy_image)
    FN(vkQueueSubmit, submit)
    FN(vkCreateFence, (make<VkFence, VkFenceCreateInfo>))
    FN(vkDestroyFence, drop<VkFence>)
    FN(vkWaitForFences, wait_fences)
    FN(vkGetFenceStatus, fence_status)
    FN(vkResetFences, reset_fences)
    FN(vkCreateSemaphore, (make<VkSemaphore, VkSemaphoreCreateInfo>))
    FN(vkDestroySemaphore, drop<VkSemaphore>)
    FN(vkCreateShaderModule, (make<VkShaderModule, VkShaderModuleCreateInfo>))
    FN(vkDestroyShaderModule, drop<VkShaderModule>)
    FN(vkCreateDescriptorSetLayout, (make<VkDescriptorSetLayout, VkDescriptorSetLayoutCreateInfo>))
    FN(vkDestroyDescriptorSetLayout, drop<VkDescriptorSetLayout>)
    FN(vkCreatePipelineLayout, (make<VkPipelineLayout, VkPipelineLayoutCreateInfo>))
    FN(vkDestroyPipelineLayout, drop<VkPipelineLayout>)
    FN(vkCreateGraphicsPipelines, pipelines)
    FN(vkDestroyPipeline, drop<VkPipeline>)
    FN(vkCreateDescriptorPool, (make<VkDescriptorPool, VkDescriptorPoolCreateInfo>))
    FN(vkDestroyDescriptorPool, drop<VkDescriptorPool>)
    FN(vkAllocateDescriptorSets, alloc_sets)
    FN(vkUpdateDescriptorSets, update_sets)
#undef FN
    return nullptr;
}

VKAPI_ATTR void VKAPI_CALL memory_properties(VkPhysicalDevice, VkPhysicalDeviceMemoryProperties* p) {
    *p = {};
    p->memoryTypeCount = 1;
    p->memoryTypes[0].propertyFlags =
        VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT | VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
}
VKAPI_ATTR void VKAPI_CALL family_properties(VkPhysicalDevice, uint32_t* n, VkQueueFamilyProperties* out) {
    *n = 1;
    if (out) {
        out[0] = {};
        out[0].queueFlags = VK_QUEUE_GRAPHICS_BIT;
        out[0].queueCount = 1;
    }
}
VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL gipa(VkInstance, const char* name) {
    if (std::strcmp(name, "vkGetPhysicalDeviceMemoryProperties") == 0) return reinterpret_cast<PFN_vkVoidFunction>(&memory_properties);
    if (std::strcmp(name, "vkGetPhysicalDeviceQueueFamilyProperties") == 0) return reinterpret_cast<PFN_vkVoidFunction>(&family_properties);
    return nullptr;
}

// ---- a present, as screen.cpp hands it to the pass ----------------------------------------------------------------------------------

struct Frame {
    std::vector<void*> images;
    KilnUiPreOverlayList list{};
    void* wait[1] = {handle<void*>(7)};

    Frame(uintptr_t first, uint32_t count, uint32_t index, bool with_list = true) {
        for (uint32_t i = 0; i < count; ++i) images.push_back(handle<void*>(first + i));
        KilnUiPreOverlay& p = list.frame;
        p.size = with_list ? sizeof list : sizeof p;
        p.image_index = index;
        p.instance = handle<void*>(1);
        p.physical_device = handle<void*>(2);
        p.device = handle<void*>(3);
        p.get_instance_proc_addr = reinterpret_cast<void*>(&gipa);
        p.get_device_proc_addr = reinterpret_cast<void*>(&gdpa);
        p.queue = handle<void*>(4);
        p.swapchain = handle<void*>(0xabc);
        p.image = images[index];
        p.wait_semaphores = wait;
        p.wait_count = 1;
        p.queue_family = 0;
        p.format = VK_FORMAT_B8G8R8A8_UNORM;
        p.color_space = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
        p.width = 640;
        p.height = 360;
        p.usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
        list.images = images.data();
        list.image_count = count;
    }
};

// Presents the frame until the pass draws it (its pipeline and objects are built on a thread of their own) or gives up.
bool drawn(kscreen::Pass& pass, Frame& f) {
    for (int tries = 0; tries < 2000 && !pass.off(); ++tries) {
        if (pass.prepare(f.list.frame)) {
            kscreen::GpuFrame gpu{};
            gpu.count = 1;
            kscreen::BackdropFrame bd;
            void* signal = nullptr;
            copied_from = 0;
            if (pass.present(f.list.frame, gpu, bd, &signal)) return signal != nullptr;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    return false;
}

void on_log(int, const char* text) { log_lines.emplace_back(text); }

uint32_t logged(const char* part) {
    uint32_t n = 0;
    for (const auto& l : log_lines) n += l.find(part) != std::string::npos;
    return n;
}

void start(uintptr_t own_first) {
    swapchain_first = own_first;
    swapchain_count = 3;
    own_questions = 0;
    log_lines.clear();
}

// KR-JPQD: the pass's own question answers other images than kiln.ui's list. The pass draws on kiln.ui's, as the overlay does.
void the_pass_draws_on_the_given_list() {
    start(0x900000);
    kscreen::Pass pass(on_log);
    Frame f(0x500000, 3, 1);
    check(drawn(pass, f), "the pass draws the frame");
    check(copied_from == 0x500001, "on the image kiln.ui listed for it");
    check(!pass.off(), "and it stays on");
    check(logged("answers vkGetSwapchainImagesKHR with other images") == 1, "the log says that the swapchain answered twice differently");
    Frame next(0x500000, 3, 2);
    check(drawn(pass, next) && copied_from == 0x500002, "the next image too");
    pass.gone(handle<void*>(3), nullptr);
    check(live.empty(), "everything it made is destroyed");
}

// The list changes under the same swapchain: built again once; a second change turns the pass off.
void a_changed_list_is_built_for_once() {
    start(0x500000);
    kscreen::Pass pass(on_log);
    Frame a(0x500000, 3, 1);
    check(drawn(pass, a) && copied_from == 0x500001, "the first list");
    Frame b(0x600000, 4, 3);
    swapchain_first = 0x600000;
    swapchain_count = 4;
    check(drawn(pass, b), "a changed list: the pass draws again");
    check(copied_from == 0x600003, "on the new images");
    check(!pass.off(), "the first change turns nothing off");
    check(logged("the swapchain's image list changed") == 1, "and it is logged");
    Frame c(0x700000, 4, 0);
    swapchain_first = 0x700000;
    check(!drawn(pass, c) && pass.off(), "a second change on the same swapchain turns the pass off");
    check(logged("present of an image the swapchain did not list") == 1, "with the reason");
    pass.gone(handle<void*>(3), nullptr);
    check(live.empty(), "everything it made is destroyed");
}

// A swapchain that went (and its handle used again) has its one rebuild again.
void a_new_swapchain_starts_over() {
    start(0x500000);
    kscreen::Pass pass(on_log);
    Frame a(0x500000, 3, 0);
    check(drawn(pass, a), "drawn");
    Frame b(0x600000, 3, 0);
    check(drawn(pass, b) && !pass.off(), "rebuilt for a changed list");
    pass.gone(handle<void*>(3), handle<void*>(0xabc));
    Frame c(0x700000, 3, 0);
    check(drawn(pass, c) && copied_from == 0x700000, "a new swapchain under the old handle is built");
    Frame d(0x800000, 3, 0);
    check(drawn(pass, d) && !pass.off() && copied_from == 0x800000, "and may change once itself");
    pass.gone(handle<void*>(3), nullptr);
}

// A kiln.ui that gives no list (the public struct alone): the pass asks the swapchain itself, as before.
void without_a_list_the_pass_asks() {
    start(0x500000);
    kscreen::Pass pass(on_log);
    Frame f(0x500000, 3, 2, false);
    check(drawn(pass, f) && copied_from == 0x500002, "drawn on the swapchain's own answer");
    check(own_questions >= 1, "it asked");
    pass.gone(handle<void*>(3), nullptr);
}

}  // namespace

int main() {
    the_pass_draws_on_the_given_list();
    a_changed_list_is_built_for_once();
    a_new_swapchain_starts_over();
    without_a_list_the_pass_asks();
    std::printf("screen pass: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
