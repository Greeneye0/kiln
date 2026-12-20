// SPDX-License-Identifier: MIT
// kiln.screen's backdrop on the GPU (kiln_screen.h "the backdrop"): the blur chain and the dim, recorded into the pass's command buffer after
// the frame's copy (and after the effects, when some play). pass.cpp owns it and builds it on a thread of its own the first time a backdrop is
// asked for; until then frames go on without it. No Windows here: tests/screengpu.cpp runs it headless, under the validation layers.
//
// Blur: the copy -> 1/2 (decoded, soft-clipped) -> 1/4 -> 1/8 -> Gaussian across -> Gaussian down + the look + the swapchain's encoding
// -> 1/4 -> 1/2 -> the swapchain image (blended by the fade's weight while it fades). Levels are RGBA16F; two images at 1/8, one at 1/4
// and one at 1/2, each reused on the way up. Dim: one full-size step from the copy. shaders/backdrop.hlsl has the steps.
// Exposure levelling of the blur (exposure.h): after the last halving the eighth is measured into a 16x16 grid, copied to a host buffer per
// frame slot of the pass (frames.h) and read when that slot's fence has signalled (collect); the look's gain carries the adapted level. A
// failure to build it leaves the blur unlevelled (gain 1).
//
// Smoothing (since 0.2.0-dev.32.11): a third image at 1/8 keeps last frames' result of "Gaussian down + the look": each frame's is blended
// into it by 1 - exp(-dt / 0.6 s) (fixed-function blending with a blend constant, the shader's steps unchanged; backdrop.h's Settle), and
// the way up reads it, so lightning or a flicker behind the menu drifts in slowly. Written over at a new showing, after new images (a
// resize, a device that went away, a release while idle) and after a frame drawn without the blur. Only the backdrop's own images change:
// the game's frame and the screen effects are as before.
#pragma once
#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>

#include <atomic>
#include <cstdint>
#include <memory>
#include <string>
#include <vector>

#include "backdrop.h"
#include "exposure.h"

namespace kscreen {

using LogFn = void (*)(int level, const char* text);

// What the pass hands over from its own objects when the chain is built for a swapchain.
struct ChainTarget {
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    PFN_vkGetInstanceProcAddr gipa = nullptr;
    PFN_vkGetDeviceProcAddr gdpa = nullptr;
    uint32_t queue_family = 0;
    VkFormat format = VK_FORMAT_UNDEFINED;
    VkExtent2D extent{};
    int transfer = 0;                         // pass.cpp's transfer_for
    uint32_t slots = 0;                       // the pass's frame slots (frames.h): one timestamp pair and one exposure read back each
    VkImageView copy_view = VK_NULL_HANDLE;   // the frame's copy, SHADER_READ_ONLY_OPTIMAL when the chain reads it
    VkRenderPass render_pass = VK_NULL_HANDLE;  // the pass's own on the swapchain image (DONT_CARE, TRANSFER_SRC -> PRESENT_SRC)
    std::vector<VkImageView> views;           // the swapchain images' views: the chain's own framebuffers for its blended step
};

class Chain {
public:
    explicit Chain(LogFn log);
    ~Chain();

    // The builder's thread. Builds what is missing for this target: the device's objects once (and the pipelines on the swapchain's format
    // again when it changes), then the swapchain's (descriptor sets, the levels). False: no backdrop at all here (reason()). True with
    // blur() false: only DIM (reason() says why the blur cannot run).
    bool build(const ChainTarget& t);
    bool dim() const { return dim_.load(std::memory_order_acquire); }
    bool blur() const { return blur_.load(std::memory_order_acquire); }
    std::string reason() const;

    // The render thread. Records the backdrop into cb, the command buffer of the pass's frame slot `slot` (frames.h): swapchain image `image` is
    // in TRANSFER_SRC_OPTIMAL holding the picture to calm, the copy in SHADER_READ_ONLY_OPTIMAL holding the same; it leaves the image in
    // PRESENT_SRC_KHR. target: the pass's framebuffer of that image (its render pass's). mode: BLUR or DIM, as it is to be drawn.
    void record(VkCommandBuffer cb, uint32_t slot, uint32_t image, VkFramebuffer target, uint32_t mode, const BackdropFrame& f);
    // Timestamps around a frame's whole command buffer, one pair per frame slot. collect: after that slot's last frame is done (its times,
    // and its exposure measurement).
    void stamp_begin(VkCommandBuffer cb, uint32_t slot);
    void stamp_end(VkCommandBuffer cb, uint32_t slot);
    void collect(uint32_t slot);
    ExposureStatus exposure() const;
    // The exposure levelling on or off (kiln/config/screen.json "backdropExposure"), from any thread; it applies from the next frame. Off:
    // no measure step, gain 1.
    void set_exposure(bool on);
    // Median GPU time of the last frames with a backdrop (ms), 0 = none measured; how many were measured since forget_times.
    float gpu_ms() const;
    uint32_t measured() const;
    // True once a whole window of frames (31) was measured since forget_times: *least is the fastest of them (ms), what this GPU needs at
    // the least, whatever its clocks did.
    bool window(float* least) const;
    void forget_times();
    // The smoothing's time constant in seconds (0: off, every frame its own blur), from any thread; it applies from the next frame.
    void set_smoothing(float seconds);
    float smoothing() const;

    // What only this swapchain needs (the levels, the sets, the timestamps): before the frame's copy goes. Keeps the device's objects.
    void destroy_swapchain();
    void destroy_device();

private:
    struct Impl;
    std::unique_ptr<Impl> d_;
    std::atomic<bool> dim_{false}, blur_{false};
};

}  // namespace kscreen
