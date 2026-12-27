// SPDX-License-Identifier: MIT
// The exact production copy_depth body, extracted by vk_oom_test.sh; only its driver/state are fakes.
// This exercises the game's executor route, which does not go through vkQueuePresentKHR.
#include <atomic>
#include <cstdio>
#include <mutex>
#include <thread>
#include <vulkan/vulkan.h>
#include "../faces_core.h"
#include "../vk_work_gate.h"

namespace {
int checks = 0, errors = 0, driver_calls = 0;
void check(bool ok, const char* why) {
    ++checks;
    if (!ok) { ++errors; std::fprintf(stderr, "FAIL: %s\n", why); }
}
template<class T> T handle(uintptr_t value) { return reinterpret_cast<T>(value); }
template<class F> struct Fake;
template<class... A> struct Fake<void (VKAPI_PTR*)(A...)> {
    static void VKAPI_CALL call(A...) { ++driver_calls; }
};
}
namespace kui {
uint64_t vk_presents() { return 1; }
namespace faces {
constexpr int kSlots = 2, kCopySets = 2;
struct Slot {
    struct { VkImage image; VkImageView view; } img;
    uint64_t presents = 0;
    uint32_t seq = 0;
    float near_plane = 0, far_plane = 0;
    float jitter_x = 0, jitter_y = 0;
};
struct Gpu {
    VkDevice device = handle<VkDevice>(1);
    uint32_t ring_w = 128, ring_h = 128, copy_next = 0;
    int reading = -1;
    Slot ring[kSlots]{};
    VkDescriptorSet copy_sets[kCopySets]{};
    VkSampler sampler = handle<VkSampler>(2);
    VkPipeline copy_pipe = handle<VkPipeline>(3);
    VkPipelineLayout copy_pl = handle<VkPipelineLayout>(4);
    struct Functions {
        PFN_vkUpdateDescriptorSets vkUpdateDescriptorSets = &Fake<PFN_vkUpdateDescriptorSets>::call;
        PFN_vkCmdBindPipeline vkCmdBindPipeline = &Fake<PFN_vkCmdBindPipeline>::call;
        PFN_vkCmdBindDescriptorSets vkCmdBindDescriptorSets = &Fake<PFN_vkCmdBindDescriptorSets>::call;
        PFN_vkCmdPushConstants vkCmdPushConstants = &Fake<PFN_vkCmdPushConstants>::call;
        PFN_vkCmdDispatch vkCmdDispatch = &Fake<PFN_vkCmdDispatch>::call;
    } fn;
};
struct CopyPush { uint32_t extent[2]; };
std::atomic<uint64_t> g_want_size{0}, g_depth_copies{0};
std::atomic<uint32_t> g_depth_w{0}, g_depth_h{0};
std::mutex g_ring_mu;
Gpu* g_gpu = nullptr;
void image_barrier(Gpu::Functions&, VkCommandBuffer, VkImage, VkImageLayout, VkImageLayout,
                   VkPipelineStageFlags, VkAccessFlags, VkPipelineStageFlags, VkAccessFlags) { ++driver_calls; }
#include "faces_copy_under_test.inc"
} // namespace faces
} // namespace kui

int main() {
    using namespace kui::faces;
    Gpu gpu;
    gpu.ring[0].img = {handle<VkImage>(5), handle<VkImageView>(6)};
    g_gpu = &gpu;
    kfaces::DepthFrame frame{}; frame.render_w = frame.render_h = 128; frame.jitter_x = -0.25f; frame.jitter_y = 0.125f;
    const auto commands = handle<VkCommandBuffer>(7);
    const auto view = handle<VkImageView>(8);
    check(copy_depth(commands, view, frame, 1) && driver_calls == 7, "normal world-face depth copy still records");
    check(gpu.ring[0].jitter_x == -0.25f && gpu.ring[0].jitter_y == 0.125f, "depth copy stores frame jitter on the slot");
    kui::vkwork::gate.stop();
    check(!copy_depth(commands, view, frame, 2) && driver_calls == 7,
          "overlay failure stops depth-copy descriptor updates and GPU recording on the game's executor thread");
    check(g_depth_copies.load() == 1, "stopped depth copy does not count as recorded");

    kui::vkwork::Gate gate;
    std::atomic<bool> entered{false}, stopped{false};
    std::thread stopper;
    {
        auto work = gate.enter();
        check(static_cast<bool>(work), "CPU recording lease starts allowed");
        stopper = std::thread([&] { entered.store(true); gate.stop(); stopped.store(true); });
        while (!entered.load()) std::this_thread::yield();
        check(!stopped.load(), "stop cannot finish while another thread is still recording");
    }
    stopper.join();
    check(stopped.load() && gate.stopped() && !gate.enter(), "stop finishes after CPU recording leaves and blocks new work");
    std::printf("faces_copy_stop: %d checks, %d failures\n", checks, errors);
    return errors ? 1 : 0;
}
