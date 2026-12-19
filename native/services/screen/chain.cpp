// SPDX-License-Identifier: MIT
// gate: binder localScreen (the backdrop is drawn into the game's present by kiln.screen's pass, the binder of the client-owned kind
// localScreen; its requests are Kiln.Ui's, not a Gate action)
#include "chain.h"

#include <algorithm>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <vector>

#if defined(__clang__)
#pragma clang diagnostic ignored "-Wc23-extensions"
#endif

namespace kscreen {
namespace {

// Committed, built by shaders/build.sh: building Kiln needs no shader compiler.
alignas(4) const unsigned char kVertex[] = {
#embed "shaders/build/screen_vs.spv"
};
alignas(4) const unsigned char kFragment[] = {
#embed "shaders/build/backdrop_fs.spv"
};

constexpr VkFormat kLevelFormat = VK_FORMAT_R16G16B16A16_SFLOAT;  // colour attachment, sampled and filtered on every Vulkan device
constexpr uint32_t kTimes = 31;                                    // frames the GPU time is the median of
// backdrop.hlsl's transfer for scRGB (pass.cpp's 0 on an R16G16B16A16_SFLOAT swapchain, whose 1.0 is 80 cd/m2): read with SDR white at
// 203 cd/m2 as HDR10 is, so that the soft clip and the vignette's colour mean the same light in both
constexpr uint32_t kTransferScrgb = 3;

// shaders/backdrop.hlsl's Push, 80 bytes
struct Push {
    float resolution[2];
    float source[2];
    float level_scale;
    uint32_t stage;
    uint32_t transfer;
    float weight;
    float gain[4];
    float vignette[4];
    float shape[4];
};
static_assert(sizeof(Push) == 80);

enum Stage : uint32_t { First = 0, Halve = 1, BlurX = 2, BlurY = 3, Up = 4, Dim = 5, Measure = 6 };

// the measure step's grid, read back per frame slot of the pass: kExposureGrid^2 RGBA16F texels
constexpr VkDeviceSize kMeasureBytes = kExposureGrid * kExposureGrid * 4 * sizeof(uint16_t);

// How a pipeline writes: over what is there, over the swapchain image by the fade's weight (the step's alpha), or into the kept eighth by
// the smoothing's factor (a blend constant, so that the shader's steps stay as they are).
enum class Blend { Over, Fade, Keep };

#define KCHAIN_DEVICE_FNS(X)                                                                                                         \
    X(vkCreateImage) X(vkDestroyImage) X(vkGetImageMemoryRequirements) X(vkAllocateMemory) X(vkFreeMemory) X(vkBindImageMemory)     \
    X(vkCreateImageView) X(vkDestroyImageView) X(vkCreateRenderPass) X(vkDestroyRenderPass) X(vkCreateFramebuffer)                  \
    X(vkDestroyFramebuffer) X(vkCreateShaderModule) X(vkDestroyShaderModule) X(vkCreateDescriptorSetLayout)                         \
    X(vkDestroyDescriptorSetLayout) X(vkCreatePipelineLayout) X(vkDestroyPipelineLayout) X(vkCreateGraphicsPipelines)               \
    X(vkDestroyPipeline) X(vkCreateDescriptorPool) X(vkDestroyDescriptorPool) X(vkAllocateDescriptorSets)                           \
    X(vkUpdateDescriptorSets) X(vkCreateSampler) X(vkDestroySampler) X(vkCreateQueryPool) X(vkDestroyQueryPool)                     \
    X(vkGetQueryPoolResults) X(vkCmdBeginRenderPass) X(vkCmdEndRenderPass) X(vkCmdBindPipeline) X(vkCmdBindDescriptorSets)          \
    X(vkCmdSetViewport) X(vkCmdSetScissor) X(vkCmdDraw) X(vkCmdPushConstants) X(vkCmdResetQueryPool) X(vkCmdWriteTimestamp)          \
    X(vkCmdSetBlendConstants) X(vkCreateBuffer) X(vkDestroyBuffer) X(vkGetBufferMemoryRequirements) X(vkBindBufferMemory)             \
    X(vkMapMemory) X(vkCmdCopyImageToBuffer) X(vkCmdPipelineBarrier)

struct Fns {
#define KCHAIN_FN(n) PFN_##n n = nullptr;
    KCHAIN_DEVICE_FNS(KCHAIN_FN)
#undef KCHAIN_FN
};

struct Level {
    VkExtent2D extent{};
    VkImage image = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    VkImageView view = VK_NULL_HANDLE;
    VkFramebuffer framebuffer = VK_NULL_HANDLE;
    VkDescriptorSet set = VK_NULL_HANDLE;  // reads this level
};

VkExtent2D half(VkExtent2D e) { return {std::max(1u, (e.width + 1) / 2), std::max(1u, (e.height + 1) / 2)}; }

}  // namespace

struct Chain::Impl {
    LogFn log_fn;
    mutable std::mutex reason_mu;
    std::string reason;

    VkDevice device = VK_NULL_HANDLE;
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    Fns fn;
    PFN_vkGetPhysicalDeviceMemoryProperties get_memory = nullptr;
    PFN_vkGetPhysicalDeviceFormatProperties get_format = nullptr;
    // the device's
    VkShaderModule vs = VK_NULL_HANDLE, fs = VK_NULL_HANDLE;
    VkSampler sampler = VK_NULL_HANDLE;
    VkDescriptorSetLayout set_layout = VK_NULL_HANDLE;
    VkPipelineLayout layout = VK_NULL_HANDLE;
    VkRenderPass level_pass = VK_NULL_HANDLE;
    VkPipeline level_pipeline = VK_NULL_HANDLE;
    bool blur_device_failed = false;
    VkRenderPass measure_pass = VK_NULL_HANDLE;    // the exposure's grid: written, then copied out (TRANSFER_SRC)
    VkPipeline measure_pipeline = VK_NULL_HANDLE;
    bool measure_device_failed = false;
    Exposure exposure;                             // the adapted level: kept while the device is (a new swapchain is the same scene)
    // the smoothing's (since 0.2.0-dev.32.11): the kept eighth with LOAD, kept readable between frames, and the step that blends into it
    VkRenderPass keep_pass = VK_NULL_HANDLE;
    VkPipeline keep_pipeline = VK_NULL_HANDLE;
    bool keep_device_failed = false;
    // the swapchain format's
    VkFormat format = VK_FORMAT_UNDEFINED;
    VkRenderPass load_pass = VK_NULL_HANDLE;    // the swapchain image with LOAD, for the fades
    VkPipeline out_pipeline = VK_NULL_HANDLE;   // to the swapchain image: dim, or the last step up at full weight
    VkPipeline out_blend = VK_NULL_HANDLE;      // the last step up while it fades, blended by weight
    VkRenderPass made_for = VK_NULL_HANDLE;     // the pass's render pass the two above were made with
    // the swapchain's
    VkExtent2D extent{};
    int transfer = 0;
    VkDescriptorPool pool = VK_NULL_HANDLE;
    VkDescriptorSet copy_set = VK_NULL_HANDLE;
    Level l1, l2, l3a, l3b;
    bool levels = false;
    // the exposure's measure step and its read back: one region of kMeasureBytes per frame slot of the pass (frames.h)
    Level grid;
    VkBuffer readback = VK_NULL_HANDLE;
    VkDeviceMemory readback_memory = VK_NULL_HANDLE;
    const uint16_t* readback_map = nullptr;
    uint32_t readback_slots = 0;
    std::vector<uint8_t> measuring;   // a slot's frame was measured and not read yet
    std::vector<double> measured_at;  // that frame's compose time
    std::atomic<bool> exposure_on{false};       // built for this swapchain
    std::atomic<bool> exposure_wanted{true};    // kiln/config/screen.json "backdropExposure"
    std::atomic<float> used_gain{1.0f};
    uint32_t seeds_seen = 0;                    // Exposure::seeds at the last blurred frame: a new seeding writes the kept eighth over
    // the smoothing: last frames' blurred eighth (BlurY's values, the look and the encoding in them), blended into by settle's factor; no
    // image: every frame is its own blur (its own reason logged)
    Level kept;
    Settle settle;
    std::atomic<float> smooth_seconds{kBackdropSmoothSeconds};
    std::vector<VkFramebuffer> load_framebuffers;  // each swapchain image with load_pass: a render pass is used with framebuffers made for it
    VkQueryPool queries = VK_NULL_HANDLE;
    uint32_t slots = 0;
    std::vector<uint8_t> stamped;
    double tick_ns = 0;
    uint64_t valid_mask = ~0ull;
    // GPU times, ms
    mutable std::mutex times_mu;
    float times[kTimes]{};
    uint32_t times_n = 0, times_at = 0, measured = 0;

    explicit Impl(LogFn l) : log_fn(l) {}

    void logf(int level, const char* fmt, ...) {
        char text[512];
        va_list ap;
        va_start(ap, fmt);
        std::vsnprintf(text, sizeof text, fmt, ap);
        va_end(ap);
        if (log_fn) log_fn(level, text);
    }

    void set_reason(const char* fmt, ...) {
        char text[256];
        va_list ap;
        va_start(ap, fmt);
        std::vsnprintf(text, sizeof text, fmt, ap);
        va_end(ap);
        std::lock_guard<std::mutex> lk(reason_mu);
        reason = text;
    }

    uint32_t memory_type(uint32_t bits, VkMemoryPropertyFlags want) {
        VkPhysicalDeviceMemoryProperties m{};
        get_memory(physical, &m);
        for (uint32_t i = 0; i < m.memoryTypeCount; ++i)
            if ((bits & (1u << i)) && (m.memoryTypes[i].propertyFlags & want) == want) return i;
        return UINT32_MAX;
    }

    bool load(const ChainTarget& t) {
        if (device == t.device && fn.vkCreateImage) return true;
        device = t.device;
        physical = t.physical;
        if (!t.gdpa || !t.gipa) return false;
        bool ok = true;
#define KCHAIN_FN(n)                                            \
    fn.n = reinterpret_cast<PFN_##n>(t.gdpa(device, #n));       \
    if (!fn.n) ok = false;
        KCHAIN_DEVICE_FNS(KCHAIN_FN)
#undef KCHAIN_FN
        get_memory = reinterpret_cast<PFN_vkGetPhysicalDeviceMemoryProperties>(t.gipa(t.instance, "vkGetPhysicalDeviceMemoryProperties"));
        get_format = reinterpret_cast<PFN_vkGetPhysicalDeviceFormatProperties>(t.gipa(t.instance, "vkGetPhysicalDeviceFormatProperties"));
        auto props = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties>(t.gipa(t.instance, "vkGetPhysicalDeviceProperties"));
        auto families = reinterpret_cast<PFN_vkGetPhysicalDeviceQueueFamilyProperties>(t.gipa(t.instance, "vkGetPhysicalDeviceQueueFamilyProperties"));
        if (!get_memory || !props || !families) return false;
        VkPhysicalDeviceProperties p{};
        props(physical, &p);
        uint32_t n = 0;
        families(physical, &n, nullptr);
        std::vector<VkQueueFamilyProperties> f(n);
        families(physical, &n, f.data());
        // no timestamps on this queue: the GPU time is not measured (0)
        const uint32_t bits = t.queue_family < n ? f[t.queue_family].timestampValidBits : 0;
        tick_ns = bits && p.limits.timestampPeriod > 0 ? p.limits.timestampPeriod : 0;
        valid_mask = bits >= 64 ? ~0ull : (bits ? (1ull << bits) - 1 : 0);
        return ok;
    }

    VkRenderPass make_pass(VkFormat f, VkAttachmentLoadOp load, VkImageLayout initial, VkImageLayout final_layout, bool level) {
        VkAttachmentDescription a{};
        a.format = f;
        a.samples = VK_SAMPLE_COUNT_1_BIT;
        a.loadOp = load;
        a.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
        a.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
        a.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
        a.initialLayout = initial;
        a.finalLayout = final_layout;
        VkAttachmentReference ref{0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
        VkSubpassDescription sub{};
        sub.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
        sub.colorAttachmentCount = 1;
        sub.pColorAttachments = &ref;
        VkSubpassDependency deps[2]{};
        deps[0].srcSubpass = VK_SUBPASS_EXTERNAL;
        deps[0].dstSubpass = 0;
        deps[1].srcSubpass = 0;
        deps[1].dstSubpass = VK_SUBPASS_EXTERNAL;
        if (level) {
            // a level is read by the step after the one that writes it, then written again on the way up
            deps[0].srcStageMask = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            deps[0].srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            deps[0].dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            // read too: the smoothing's kept eighth is loaded and blended into (last frame's write and its read on the way up come
            // first). The same for every level: the kept eighth is written with the levels' own pass too, and render passes used with one
            // framebuffer must have the same dependencies
            deps[0].dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            deps[1].srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            deps[1].srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            deps[1].dstStageMask = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT;
            deps[1].dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        } else {
            // the swapchain image after the copy (and the effects): blended over, so read too
            deps[0].srcStageMask = VK_PIPELINE_STAGE_TRANSFER_BIT | VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            deps[0].srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            deps[0].dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            deps[0].dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            deps[1].srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            deps[1].srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            deps[1].dstStageMask = VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT;
        }
        VkRenderPassCreateInfo rp{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO};
        rp.attachmentCount = 1;
        rp.pAttachments = &a;
        rp.subpassCount = 1;
        rp.pSubpasses = &sub;
        rp.dependencyCount = 2;
        rp.pDependencies = deps;
        VkRenderPass out = VK_NULL_HANDLE;
        const VkResult r = fn.vkCreateRenderPass(device, &rp, nullptr, &out);
        if (r != VK_SUCCESS) {
            set_reason("could not create a render pass (VkResult %d)", static_cast<int>(r));
            return VK_NULL_HANDLE;
        }
        return out;
    }

    // The exposure's grid: RGBA16F like the levels, written by the measure step and left for the copy to the host buffer.
    VkRenderPass make_measure_pass() {
        VkAttachmentDescription a{};
        a.format = kLevelFormat;
        a.samples = VK_SAMPLE_COUNT_1_BIT;
        a.loadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
        a.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
        a.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
        a.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
        a.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        a.finalLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        VkAttachmentReference ref{0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
        VkSubpassDescription sub{};
        sub.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
        sub.colorAttachmentCount = 1;
        sub.pColorAttachments = &ref;
        VkSubpassDependency deps[2]{};
        // the last frame's copy out of it and its write before this one's write
        deps[0].srcSubpass = VK_SUBPASS_EXTERNAL;
        deps[0].dstSubpass = 0;
        deps[0].srcStageMask = VK_PIPELINE_STAGE_TRANSFER_BIT | VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
        deps[0].srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        deps[0].dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
        deps[0].dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        // this write before the copy
        deps[1].srcSubpass = 0;
        deps[1].dstSubpass = VK_SUBPASS_EXTERNAL;
        deps[1].srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
        deps[1].srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        deps[1].dstStageMask = VK_PIPELINE_STAGE_TRANSFER_BIT;
        deps[1].dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
        VkRenderPassCreateInfo rp{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO};
        rp.attachmentCount = 1;
        rp.pAttachments = &a;
        rp.subpassCount = 1;
        rp.pSubpasses = &sub;
        rp.dependencyCount = 2;
        rp.pDependencies = deps;
        VkRenderPass out = VK_NULL_HANDLE;
        const VkResult r = fn.vkCreateRenderPass(device, &rp, nullptr, &out);
        if (r != VK_SUCCESS) {
            set_reason("could not create a render pass (VkResult %d)", static_cast<int>(r));
            return VK_NULL_HANDLE;
        }
        return out;
    }

    VkPipeline make_pipeline(VkRenderPass rp, Blend blend) {
        VkPipelineShaderStageCreateInfo stages[2]{};
        stages[0].sType = stages[1].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
        stages[0].stage = VK_SHADER_STAGE_VERTEX_BIT;
        stages[0].module = vs;
        stages[0].pName = "vs_main";
        stages[1].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
        stages[1].module = fs;
        stages[1].pName = "ps_main";
        VkPipelineVertexInputStateCreateInfo vertex{VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
        VkPipelineInputAssemblyStateCreateInfo assembly{VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO};
        assembly.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
        VkPipelineViewportStateCreateInfo viewport{VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO};
        viewport.viewportCount = 1;
        viewport.scissorCount = 1;
        VkPipelineRasterizationStateCreateInfo raster{VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
        raster.polygonMode = VK_POLYGON_MODE_FILL;
        raster.cullMode = VK_CULL_MODE_NONE;
        raster.lineWidth = 1.0f;
        VkPipelineMultisampleStateCreateInfo multisample{VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO};
        multisample.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;
        VkPipelineColorBlendAttachmentState b{};
        b.colorWriteMask = VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT | VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT;
        if (blend == Blend::Fade) {
            // the calmed picture over the game's by the fade's weight; the image's alpha stays the game's
            b.blendEnable = VK_TRUE;
            b.srcColorBlendFactor = VK_BLEND_FACTOR_SRC_ALPHA;
            b.dstColorBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
            b.colorBlendOp = VK_BLEND_OP_ADD;
            b.srcAlphaBlendFactor = VK_BLEND_FACTOR_ZERO;
            b.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
            b.alphaBlendOp = VK_BLEND_OP_ADD;
        } else if (blend == Blend::Keep) {
            // this frame's eighth into the kept one by the smoothing's factor (the blend constant's alpha): kept + (new - kept) * k
            b.blendEnable = VK_TRUE;
            b.srcColorBlendFactor = b.srcAlphaBlendFactor = VK_BLEND_FACTOR_CONSTANT_ALPHA;
            b.dstColorBlendFactor = b.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_CONSTANT_ALPHA;
            b.colorBlendOp = b.alphaBlendOp = VK_BLEND_OP_ADD;
        }
        VkPipelineColorBlendStateCreateInfo colour{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO};
        colour.attachmentCount = 1;
        colour.pAttachments = &b;
        const VkDynamicState dynamics[] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR, VK_DYNAMIC_STATE_BLEND_CONSTANTS};
        VkPipelineDynamicStateCreateInfo dynamic{VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO};
        dynamic.dynamicStateCount = blend == Blend::Keep ? 3 : 2;
        dynamic.pDynamicStates = dynamics;
        VkGraphicsPipelineCreateInfo gp{VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO};
        gp.stageCount = 2;
        gp.pStages = stages;
        gp.pVertexInputState = &vertex;
        gp.pInputAssemblyState = &assembly;
        gp.pViewportState = &viewport;
        gp.pRasterizationState = &raster;
        gp.pMultisampleState = &multisample;
        gp.pColorBlendState = &colour;
        gp.pDynamicState = &dynamic;
        gp.layout = layout;
        gp.renderPass = rp;
        VkPipeline out = VK_NULL_HANDLE;
        const VkResult r = fn.vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &gp, nullptr, &out);
        if (r != VK_SUCCESS) {
            set_reason("could not create a pipeline (VkResult %d)", static_cast<int>(r));
            return VK_NULL_HANDLE;
        }
        return out;
    }

    // The shaders, the sampler and the layouts: what the dim needs whatever the format.
    bool build_device() {
        if (layout) return true;
        VkResult r;
        VkShaderModuleCreateInfo ci{VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO};
        ci.codeSize = sizeof kVertex;
        ci.pCode = reinterpret_cast<const uint32_t*>(kVertex);
        if ((r = fn.vkCreateShaderModule(device, &ci, nullptr, &vs)) != VK_SUCCESS) return no("a shader module", r);
        ci.codeSize = sizeof kFragment;
        ci.pCode = reinterpret_cast<const uint32_t*>(kFragment);
        if ((r = fn.vkCreateShaderModule(device, &ci, nullptr, &fs)) != VK_SUCCESS) return no("a shader module", r);
        VkSamplerCreateInfo si{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
        si.magFilter = si.minFilter = VK_FILTER_LINEAR;
        si.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
        si.addressModeU = si.addressModeV = si.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        si.maxLod = 0;
        if ((r = fn.vkCreateSampler(device, &si, nullptr, &sampler)) != VK_SUCCESS) return no("a sampler", r);
        VkDescriptorSetLayoutBinding b[2]{};
        b[0].binding = 0;
        b[0].descriptorType = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;
        b[0].descriptorCount = 1;
        b[0].stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;
        b[1].binding = 1;
        b[1].descriptorType = VK_DESCRIPTOR_TYPE_SAMPLER;
        b[1].descriptorCount = 1;
        b[1].stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;
        b[1].pImmutableSamplers = &sampler;
        VkDescriptorSetLayoutCreateInfo di{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
        di.bindingCount = 2;
        di.pBindings = b;
        if ((r = fn.vkCreateDescriptorSetLayout(device, &di, nullptr, &set_layout)) != VK_SUCCESS) return no("a descriptor layout", r);
        VkPushConstantRange range{VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(Push)};
        VkPipelineLayoutCreateInfo li{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
        li.setLayoutCount = 1;
        li.pSetLayouts = &set_layout;
        li.pushConstantRangeCount = 1;
        li.pPushConstantRanges = &range;
        if ((r = fn.vkCreatePipelineLayout(device, &li, nullptr, &layout)) != VK_SUCCESS) return no("a pipeline layout", r);
        return true;
    }

    // The blur's own render pass and pipeline on the levels. A failure here leaves the dim.
    bool build_blur_device() {
        if (level_pipeline) return true;
        if (blur_device_failed) return false;
        level_pass = make_pass(kLevelFormat, VK_ATTACHMENT_LOAD_OP_DONT_CARE, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, true);
        if (level_pass) level_pipeline = make_pipeline(level_pass, Blend::Over);
        blur_device_failed = !level_pipeline;
        return level_pipeline != VK_NULL_HANDLE;
    }

    // The exposure's render pass and pipeline. A failure here leaves the blur unlevelled.
    bool build_measure_device() {
        if (measure_pipeline) return true;
        if (measure_device_failed) return false;
        measure_pass = make_measure_pass();
        if (measure_pass) measure_pipeline = make_pipeline(measure_pass, Blend::Over);
        measure_device_failed = !measure_pipeline;
        return measure_pipeline != VK_NULL_HANDLE;
    }

    // The smoothing's render pass and pipeline (the kept eighth's first frame is written with the levels' own). A failure here leaves the blur
    // without smoothing; why goes into *why.
    bool build_keep_device(std::string* why) {
        if (keep_pipeline) return true;
        if (keep_device_failed) {
            *why = "it could not be built on this device";
            return false;
        }
        const std::string before = reason_text();
        keep_pass = make_pass(kLevelFormat, VK_ATTACHMENT_LOAD_OP_LOAD, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                              true);
        if (keep_pass) keep_pipeline = make_pipeline(keep_pass, Blend::Keep);
        keep_device_failed = !keep_pipeline;
        if (keep_device_failed) {
            *why = reason_text();
            set_reason("%s", before.c_str());  // the blur runs: its reason stays what it was
        }
        return keep_pipeline != VK_NULL_HANDLE;
    }

    std::string reason_text() const {
        std::lock_guard<std::mutex> lk(reason_mu);
        return reason;
    }

    bool build_format(const ChainTarget& t) {
        if (out_pipeline && format == t.format && made_for == t.render_pass) return true;
        destroy_format();
        format = t.format;
        made_for = t.render_pass;
        // the pass's own render pass for the dim and the last step up at full weight (compatible with its framebuffers), LOAD for the fades
        out_pipeline = make_pipeline(t.render_pass, Blend::Over);
        if (!out_pipeline) return false;
        // the fades blend over the swapchain image: a format the device cannot blend into (no mandatory support for A2R10G10B10)
        // shows the blur at full weight from its first frame instead
        VkFormatProperties fp{};
        if (get_format) get_format(physical, t.format, &fp);
        if (get_format && !(fp.optimalTilingFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BLEND_BIT)) {
            logf(KILN_LOG_INFO, "screen: the swapchain's format %d cannot be blended into here: the blur shows without its fade", static_cast<int>(t.format));
            return true;
        }
        load_pass = make_pass(t.format, VK_ATTACHMENT_LOAD_OP_LOAD, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_LAYOUT_PRESENT_SRC_KHR, false);
        if (!load_pass) return false;
        out_blend = make_pipeline(load_pass, Blend::Fade);
        return out_blend != VK_NULL_HANDLE;
    }

    bool no(const char* what, VkResult r) {
        set_reason("could not create %s (VkResult %d)", what, static_cast<int>(r));
        return false;
    }

    void write_set(VkDescriptorSet set, VkImageView view) {
        VkDescriptorImageInfo im{VK_NULL_HANDLE, view, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
        VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
        w.dstSet = set;
        w.dstBinding = 0;
        w.descriptorCount = 1;
        w.descriptorType = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;
        w.pImageInfo = &im;
        fn.vkUpdateDescriptorSets(device, 1, &w, 0, nullptr);
    }

    bool build_swapchain(const ChainTarget& t) {
        extent = t.extent;
        transfer = t.transfer == 0 && t.format == VK_FORMAT_R16G16B16A16_SFLOAT ? static_cast<int>(kTransferScrgb) : t.transfer;
        VkResult r;
        // six sets: the copy, then each level and the kept eighth
        VkDescriptorPoolSize sizes[2] = {{VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 6}, {VK_DESCRIPTOR_TYPE_SAMPLER, 6}};
        VkDescriptorPoolCreateInfo dp{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
        dp.maxSets = 6;
        dp.poolSizeCount = 2;
        dp.pPoolSizes = sizes;
        if ((r = fn.vkCreateDescriptorPool(device, &dp, nullptr, &pool)) != VK_SUCCESS) return no("a descriptor pool", r);
        VkDescriptorSetLayout layouts[6] = {set_layout, set_layout, set_layout, set_layout, set_layout, set_layout};
        VkDescriptorSet sets[6]{};
        VkDescriptorSetAllocateInfo sa{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        sa.descriptorPool = pool;
        sa.descriptorSetCount = 6;
        sa.pSetLayouts = layouts;
        if ((r = fn.vkAllocateDescriptorSets(device, &sa, sets)) != VK_SUCCESS) return no("descriptor sets", r);
        copy_set = sets[0];
        l1.set = sets[1];
        l2.set = sets[2];
        l3a.set = sets[3];
        l3b.set = sets[4];
        kept.set = sets[5];
        write_set(copy_set, t.copy_view);
        load_framebuffers.assign(load_pass ? t.views.size() : 0, VK_NULL_HANDLE);  // none where the format cannot blend: no fades
        for (size_t i = 0; i < load_framebuffers.size(); ++i) {
            VkFramebufferCreateInfo fi{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
            fi.renderPass = load_pass;
            fi.attachmentCount = 1;
            fi.pAttachments = &t.views[i];
            fi.width = extent.width;
            fi.height = extent.height;
            fi.layers = 1;
            if ((r = fn.vkCreateFramebuffer(device, &fi, nullptr, &load_framebuffers[i])) != VK_SUCCESS) return no("a framebuffer", r);
        }
        // the timestamps: a pair per frame slot of the pass (none where the queue has no timestamps)
        if (tick_ns > 0 && t.slots > 0) {
            VkQueryPoolCreateInfo qi{VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO};
            qi.queryType = VK_QUERY_TYPE_TIMESTAMP;
            qi.queryCount = 2 * t.slots;
            if (fn.vkCreateQueryPool(device, &qi, nullptr, &queries) == VK_SUCCESS) {
                slots = t.slots;
                stamped.assign(slots, 0);
            } else {
                queries = VK_NULL_HANDLE;
            }
        }
        return true;
    }

    bool make_level(Level& l, VkExtent2D e, VkRenderPass rp = VK_NULL_HANDLE, VkImageUsageFlags usage = VK_IMAGE_USAGE_SAMPLED_BIT) {
        if (!rp) rp = level_pass;
        l.extent = e;
        VkResult r;
        VkImageCreateInfo ii{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
        ii.imageType = VK_IMAGE_TYPE_2D;
        ii.format = kLevelFormat;
        ii.extent = {e.width, e.height, 1};
        ii.mipLevels = 1;
        ii.arrayLayers = 1;
        ii.samples = VK_SAMPLE_COUNT_1_BIT;
        ii.tiling = VK_IMAGE_TILING_OPTIMAL;
        ii.usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | usage;
        ii.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        if ((r = fn.vkCreateImage(device, &ii, nullptr, &l.image)) != VK_SUCCESS) return no("an image for the blur", r);
        VkMemoryRequirements req{};
        fn.vkGetImageMemoryRequirements(device, l.image, &req);
        VkMemoryAllocateInfo mi{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        mi.allocationSize = req.size;
        mi.memoryTypeIndex = memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (mi.memoryTypeIndex == UINT32_MAX) mi.memoryTypeIndex = memory_type(req.memoryTypeBits, 0);
        if ((r = fn.vkAllocateMemory(device, &mi, nullptr, &l.memory)) != VK_SUCCESS) return no("memory for the blur", r);
        if ((r = fn.vkBindImageMemory(device, l.image, l.memory, 0)) != VK_SUCCESS) return no("memory for the blur", r);
        VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vi.image = l.image;
        vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vi.format = kLevelFormat;
        vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        if ((r = fn.vkCreateImageView(device, &vi, nullptr, &l.view)) != VK_SUCCESS) return no("a view for the blur", r);
        VkFramebufferCreateInfo fi{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
        fi.renderPass = rp;
        fi.attachmentCount = 1;
        fi.pAttachments = &l.view;
        fi.width = e.width;
        fi.height = e.height;
        fi.layers = 1;
        if ((r = fn.vkCreateFramebuffer(device, &fi, nullptr, &l.framebuffer)) != VK_SUCCESS) return no("a framebuffer for the blur", r);
        if (l.set) write_set(l.set, l.view);
        return true;
    }

    // The exposure's grid and the host buffer it is copied to, one region per frame slot of the pass.
    bool build_measure(uint32_t slots) {
        if (!slots) {
            set_reason("no frame slots");
            return false;
        }
        if (!make_level(grid, {kExposureGrid, kExposureGrid}, measure_pass, VK_IMAGE_USAGE_TRANSFER_SRC_BIT)) return false;
        VkResult r;
        VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
        bi.size = kMeasureBytes * slots;
        bi.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
        bi.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        if ((r = fn.vkCreateBuffer(device, &bi, nullptr, &readback)) != VK_SUCCESS) return no("a buffer for the exposure", r);
        VkMemoryRequirements req{};
        fn.vkGetBufferMemoryRequirements(device, readback, &req);
        VkMemoryAllocateInfo mi{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        mi.allocationSize = req.size;
        // every device has a host-visible, coherent type: no flush or invalidate
        mi.memoryTypeIndex = memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
        if (mi.memoryTypeIndex == UINT32_MAX) return no("memory for the exposure", VK_ERROR_FEATURE_NOT_PRESENT);
        if ((r = fn.vkAllocateMemory(device, &mi, nullptr, &readback_memory)) != VK_SUCCESS) return no("memory for the exposure", r);
        if ((r = fn.vkBindBufferMemory(device, readback, readback_memory, 0)) != VK_SUCCESS) return no("memory for the exposure", r);
        void* map = nullptr;
        if ((r = fn.vkMapMemory(device, readback_memory, 0, VK_WHOLE_SIZE, 0, &map)) != VK_SUCCESS) return no("a mapping for the exposure", r);
        readback_map = static_cast<const uint16_t*>(map);
        readback_slots = slots;
        measuring.assign(slots, 0);
        measured_at.assign(slots, 0.0);
        return true;
    }

    void destroy_measure() {
        exposure_on.store(false, std::memory_order_release);
        destroy_level(grid);
        if (readback) fn.vkDestroyBuffer(device, readback, nullptr);
        if (readback_memory) fn.vkFreeMemory(device, readback_memory, nullptr);  // unmaps
        readback = VK_NULL_HANDLE;
        readback_memory = VK_NULL_HANDLE;
        readback_map = nullptr;
        readback_slots = 0;
        measuring.clear();
        measured_at.clear();
    }

    // After slot's fence: its frame's measurement into the adapted level.
    void collect_measure(uint32_t slot) {
        if (slot >= readback_slots || !measuring[slot]) return;
        measuring[slot] = 0;
        float v = 0;
        if (reduce_measure(readback_map + slot * (kMeasureBytes / sizeof(uint16_t)), kExposureGrid * kExposureGrid, &v))
            exposure.measured(measured_at[slot], v);
    }

    // The measure step on the eighth (l3a, read as the next step's input), then the grid's copy to slot's region for the host.
    void record_measure(VkCommandBuffer cb, uint32_t slot, Push& push, double now) {
        step(cb, measure_pass, grid.framebuffer, grid.extent, measure_pipeline, l3a.set, push, Measure, l3a.extent, 8);
        VkBufferImageCopy region{};
        region.bufferOffset = kMeasureBytes * slot;
        region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
        region.imageExtent = {kExposureGrid, kExposureGrid, 1};
        fn.vkCmdCopyImageToBuffer(cb, grid.image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &region);
        VkBufferMemoryBarrier b{VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER};
        b.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        b.dstAccessMask = VK_ACCESS_HOST_READ_BIT;
        b.srcQueueFamilyIndex = b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        b.buffer = readback;
        b.offset = region.bufferOffset;
        b.size = kMeasureBytes;
        fn.vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 0, nullptr, 1, &b, 0, nullptr);
        measuring[slot] = 1;
        measured_at[slot] = now;
    }

    bool build_levels() {
        l1.extent = half(extent);
        if (!make_level(l1, half(extent))) return false;
        if (!make_level(l2, half(l1.extent))) return false;
        if (!make_level(l3a, half(l2.extent))) return false;
        return make_level(l3b, l3a.extent);
    }

    // The kept eighth, after the levels. False: no smoothing (why in *why); the blur goes on without it.
    bool build_kept(std::string* why) {
        settle.reset();  // a new image holds nothing yet: its first frame is written over
        if (!build_keep_device(why)) return false;
        const std::string before = reason_text();
        if (make_level(kept, l3a.extent)) return true;
        *why = reason_text();
        set_reason("%s", before.c_str());
        destroy_level(kept);
        return false;
    }

    void destroy_level(Level& l) {
        if (l.framebuffer) fn.vkDestroyFramebuffer(device, l.framebuffer, nullptr);
        if (l.view) fn.vkDestroyImageView(device, l.view, nullptr);
        if (l.image) fn.vkDestroyImage(device, l.image, nullptr);
        if (l.memory) fn.vkFreeMemory(device, l.memory, nullptr);
        l = Level{};
    }

    void destroy_swapchain() {
        if (!device) return;
        destroy_measure();
        destroy_level(l1);
        destroy_level(l2);
        destroy_level(l3a);
        destroy_level(l3b);
        destroy_level(kept);
        settle.reset();
        levels = false;
        for (auto f : load_framebuffers)
            if (f) fn.vkDestroyFramebuffer(device, f, nullptr);
        load_framebuffers.clear();
        if (pool) fn.vkDestroyDescriptorPool(device, pool, nullptr);
        pool = VK_NULL_HANDLE;
        copy_set = VK_NULL_HANDLE;
        if (queries) fn.vkDestroyQueryPool(device, queries, nullptr);
        queries = VK_NULL_HANDLE;
        slots = 0;
        stamped.clear();
    }

    void destroy_format() {
        if (!device) return;
        if (out_pipeline) fn.vkDestroyPipeline(device, out_pipeline, nullptr);
        if (out_blend) fn.vkDestroyPipeline(device, out_blend, nullptr);
        if (load_pass) fn.vkDestroyRenderPass(device, load_pass, nullptr);
        out_pipeline = out_blend = VK_NULL_HANDLE;
        load_pass = VK_NULL_HANDLE;
        made_for = VK_NULL_HANDLE;
        format = VK_FORMAT_UNDEFINED;
    }

    void destroy_device() {
        if (!device) return;
        destroy_swapchain();
        destroy_format();
        if (level_pipeline) fn.vkDestroyPipeline(device, level_pipeline, nullptr);
        if (level_pass) fn.vkDestroyRenderPass(device, level_pass, nullptr);
        if (measure_pipeline) fn.vkDestroyPipeline(device, measure_pipeline, nullptr);
        if (measure_pass) fn.vkDestroyRenderPass(device, measure_pass, nullptr);
        measure_pipeline = VK_NULL_HANDLE;
        measure_pass = VK_NULL_HANDLE;
        measure_device_failed = false;
        exposure.reset();
        if (keep_pipeline) fn.vkDestroyPipeline(device, keep_pipeline, nullptr);
        if (keep_pass) fn.vkDestroyRenderPass(device, keep_pass, nullptr);
        keep_pipeline = VK_NULL_HANDLE;
        keep_pass = VK_NULL_HANDLE;
        keep_device_failed = false;
        if (layout) fn.vkDestroyPipelineLayout(device, layout, nullptr);
        if (set_layout) fn.vkDestroyDescriptorSetLayout(device, set_layout, nullptr);
        if (sampler) fn.vkDestroySampler(device, sampler, nullptr);
        if (vs) fn.vkDestroyShaderModule(device, vs, nullptr);
        if (fs) fn.vkDestroyShaderModule(device, fs, nullptr);
        level_pipeline = VK_NULL_HANDLE;
        level_pass = VK_NULL_HANDLE;
        layout = VK_NULL_HANDLE;
        set_layout = VK_NULL_HANDLE;
        sampler = VK_NULL_HANDLE;
        vs = fs = VK_NULL_HANDLE;
        blur_device_failed = false;
        device = VK_NULL_HANDLE;
        fn = Fns{};
    }

    void step(VkCommandBuffer cb, VkRenderPass rp, VkFramebuffer fb, VkExtent2D to, VkPipeline pipe, VkDescriptorSet set, Push& push,
              uint32_t stage, VkExtent2D from, float level_scale, float keep = -1) {
        VkRenderPassBeginInfo bi{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
        bi.renderPass = rp;
        bi.framebuffer = fb;
        bi.renderArea.extent = to;
        fn.vkCmdBeginRenderPass(cb, &bi, VK_SUBPASS_CONTENTS_INLINE);
        fn.vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, pipe);
        fn.vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &set, 0, nullptr);
        VkViewport viewport{0, 0, static_cast<float>(to.width), static_cast<float>(to.height), 0, 1};
        VkRect2D scissor{{0, 0}, to};
        fn.vkCmdSetViewport(cb, 0, 1, &viewport);
        fn.vkCmdSetScissor(cb, 0, 1, &scissor);
        if (keep >= 0) {
            const float constants[4] = {0, 0, 0, keep};
            fn.vkCmdSetBlendConstants(cb, constants);
        }
        push.stage = stage;
        push.source[0] = static_cast<float>(from.width);
        push.source[1] = static_cast<float>(from.height);
        push.level_scale = level_scale;
        fn.vkCmdPushConstants(cb, layout, VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof push, &push);
        fn.vkCmdDraw(cb, 3, 1, 0, 0);
        fn.vkCmdEndRenderPass(cb);
    }
};

Chain::Chain(LogFn log) : d_(std::make_unique<Impl>(log)) {}
Chain::~Chain() = default;

bool Chain::build(const ChainTarget& t) {
    Impl& d = *d_;
    dim_.store(false, std::memory_order_release);
    blur_.store(false, std::memory_order_release);
    if (d.device && d.device != t.device) d.destroy_device();
    if (!d.load(t)) {
        d.set_reason("the Vulkan functions it needs are not there");
        return false;
    }
    const auto t0 = std::chrono::steady_clock::now();
    d.destroy_swapchain();
    if (!d.build_device() || !d.build_format(t) || !d.build_swapchain(t)) return false;
    {
        std::lock_guard<std::mutex> lk(d.reason_mu);
        d.reason.clear();
    }
    dim_.store(true, std::memory_order_release);
    // the blur's levels: without them the backdrop is the dim alone
    if (!d.build_blur_device() || !d.build_levels()) {
        for (Level* l : {&d.l1, &d.l2, &d.l3a, &d.l3b, &d.kept}) d.destroy_level(*l);
        const std::string why = reason();
        d.set_reason("the blur cannot run (%s): the backdrop is dimmed only", why.c_str());
        d.logf(KILN_LOG_WARN, "screen: %s", reason().c_str());
        return true;
    }
    d.levels = true;
    blur_.store(true, std::memory_order_release);
    // the exposure levelling: without it the blur shows unlevelled (gain 1)
    if (d.build_measure_device() && d.build_measure(t.slots)) {
        d.exposure_on.store(true, std::memory_order_release);
    } else {
        d.destroy_measure();
        d.logf(KILN_LOG_WARN, "screen: the backdrop's exposure levelling cannot run (%s): the blur shows unlevelled", reason().c_str());
        std::lock_guard<std::mutex> lk(d.reason_mu);
        d.reason.clear();
    }
    // the smoothing's kept eighth: without it every frame is its own blur, as before 0.2.0-dev.32.11
    std::string why;
    if (!d.build_kept(&why)) d.logf(KILN_LOG_WARN, "screen: the backdrop's smoothing cannot run (%s): each frame is blurred on its own", why.c_str());
    d.logf(KILN_LOG_INFO, "screen: backdrop built for %ux%u in %.1f ms (blur levels %ux%u, %ux%u, %ux%u%s)", t.extent.width, t.extent.height,
           std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count(), d.l1.extent.width, d.l1.extent.height,
           d.l2.extent.width, d.l2.extent.height, d.l3a.extent.width, d.l3a.extent.height, d.exposure_on.load() ? ", exposure levelled" : "");
    return true;
}

std::string Chain::reason() const {
    std::lock_guard<std::mutex> lk(d_->reason_mu);
    return d_->reason;
}

void Chain::record(VkCommandBuffer cb, uint32_t slot, uint32_t image, VkFramebuffer target, uint32_t mode, const BackdropFrame& f) {
    Impl& d = *d_;
    Push push{};
    push.resolution[0] = static_cast<float>(d.extent.width);
    push.resolution[1] = static_cast<float>(d.extent.height);
    push.transfer = static_cast<uint32_t>(d.transfer);
    push.weight = std::clamp(f.weight, 0.0f, 1.0f);
    std::memcpy(push.gain, f.look.gain, sizeof push.gain);
    std::memcpy(push.vignette, f.look.vignette, sizeof push.vignette);
    std::memcpy(push.shape, f.look.shape, sizeof push.shape);
    if (mode != KILN_SCREEN_BACKDROP_BLUR || !d.levels) {
        d.settle.reset();  // the kept eighth misses this frame: the next blur starts from its own
        d.step(cb, d.made_for, target, d.extent, d.out_pipeline, d.copy_set, push, Dim, d.extent, 1);
        return;
    }
    // the exposure levelling: the adapted gain multiplies the look's (linear, before the vignette's colour), so it carries into BlurY
    const bool measure = d.exposure_on.load(std::memory_order_acquire) && d.exposure_wanted.load(std::memory_order_relaxed) && slot < d.readback_slots;
    const float level = measure ? d.exposure.gain() : 1.0f;
    // seeded since the last blurred frame (the first measurement, or one after the backdrop was away): the smoothing starts again from this
    // frame, so the kept eighth holds the levelled picture at once instead of drifting from the unlevelled one
    const uint32_t seeds = d.exposure.seeds();
    if (seeds != d.seeds_seen) {
        d.seeds_seen = seeds;
        d.settle.reset();
    }
    for (int i = 0; i < 3; ++i) push.gain[i] *= level;
    d.used_gain.store(level, std::memory_order_relaxed);
    const VkExtent2D e1 = d.l1.extent, e2 = d.l2.extent, e3 = d.l3a.extent;
    d.step(cb, d.level_pass, d.l1.framebuffer, e1, d.level_pipeline, d.copy_set, push, First, d.extent, 2);
    d.step(cb, d.level_pass, d.l2.framebuffer, e2, d.level_pipeline, d.l1.set, push, Halve, e1, 4);
    d.step(cb, d.level_pass, d.l3a.framebuffer, e3, d.level_pipeline, d.l2.set, push, Halve, e2, 8);
    if (measure) d.record_measure(cb, slot, push, f.now);
    d.step(cb, d.level_pass, d.l3b.framebuffer, e3, d.level_pipeline, d.l3a.set, push, BlurX, e3, 8);
    VkDescriptorSet eighth = d.l3a.set;
    if (d.kept.image) {
        // the smoothing: this frame's eighth into the kept one, k = 1 - exp(-dt / seconds); written over (k 1) when nothing is kept yet, for
        // a new showing, or with the smoothing off. The way up reads the kept one.
        const float k = d.settle.next(f.now, f.run, d.smooth_seconds.load(std::memory_order_relaxed));
        if (k >= 1.0f) d.step(cb, d.level_pass, d.kept.framebuffer, e3, d.level_pipeline, d.l3b.set, push, BlurY, e3, 8);
        else d.step(cb, d.keep_pass, d.kept.framebuffer, e3, d.keep_pipeline, d.l3b.set, push, BlurY, e3, 8, std::max(0.0f, k));
        eighth = d.kept.set;
    } else {
        d.step(cb, d.level_pass, d.l3a.framebuffer, e3, d.level_pipeline, d.l3b.set, push, BlurY, e3, 8);
    }
    d.step(cb, d.level_pass, d.l2.framebuffer, e2, d.level_pipeline, eighth, push, Up, e3, 4);
    d.step(cb, d.level_pass, d.l1.framebuffer, e1, d.level_pipeline, d.l2.set, push, Up, e2, 2);
    // full weight: written over the picture; while it fades: blended over it by the weight (no framebuffers: the format cannot blend)
    const bool full = push.weight >= 1.0f || image >= d.load_framebuffers.size() || !d.out_blend;
    if (full) push.weight = 1.0f;  // the step's alpha: an opaque write
    d.step(cb, full ? d.made_for : d.load_pass, full ? target : d.load_framebuffers[image], d.extent, full ? d.out_pipeline : d.out_blend, d.l1.set, push,
           Up, e1, 1);
}

void Chain::stamp_begin(VkCommandBuffer cb, uint32_t slot) {
    Impl& d = *d_;
    if (!d.queries || slot >= d.slots) return;
    d.fn.vkCmdResetQueryPool(cb, d.queries, 2 * slot, 2);
    d.fn.vkCmdWriteTimestamp(cb, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, d.queries, 2 * slot);
}

void Chain::stamp_end(VkCommandBuffer cb, uint32_t slot) {
    Impl& d = *d_;
    if (!d.queries || slot >= d.slots) return;
    d.fn.vkCmdWriteTimestamp(cb, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, d.queries, 2 * slot + 1);
    d.stamped[slot] = 1;
}

void Chain::collect(uint32_t slot) {
    Impl& d = *d_;
    d.collect_measure(slot);
    if (!d.queries || slot >= d.slots || !d.stamped[slot]) return;
    d.stamped[slot] = 0;
    uint64_t t[2] = {0, 0};
    // the slot's fence has signalled: the results are there, no wait
    if (d.fn.vkGetQueryPoolResults(d.device, d.queries, 2 * slot, 2, sizeof t, t, sizeof(uint64_t), VK_QUERY_RESULT_64_BIT) != VK_SUCCESS) return;
    const uint64_t ticks = ((t[1] & d.valid_mask) - (t[0] & d.valid_mask)) & d.valid_mask;
    const float ms = static_cast<float>(static_cast<double>(ticks) * d.tick_ns / 1e6);
    std::lock_guard<std::mutex> lk(d.times_mu);
    d.times[d.times_at] = ms;
    d.times_at = (d.times_at + 1) % kTimes;
    d.times_n = std::min(d.times_n + 1, kTimes);
    ++d.measured;
}

void Chain::set_exposure(bool on) { d_->exposure_wanted.store(on, std::memory_order_relaxed); }

ExposureStatus Chain::exposure() const {
    const Impl& d = *d_;
    ExposureStatus s;
    s.on = d.exposure_on.load(std::memory_order_acquire) && d.exposure_wanted.load(std::memory_order_relaxed);
    s.seeded = d.exposure.seeded();
    s.gain = s.on ? d.exposure.gain() : 1.0f;
    s.used = d.used_gain.load(std::memory_order_relaxed);
    s.adapted = d.exposure.adapted();
    s.measured = d.exposure.last_measured();
    s.measurements = d.exposure.measurements();
    return s;
}

float Chain::gpu_ms() const {
    std::lock_guard<std::mutex> lk(d_->times_mu);
    if (!d_->times_n) return 0;
    float v[kTimes];
    std::copy(d_->times, d_->times + d_->times_n, v);
    std::nth_element(v, v + d_->times_n / 2, v + d_->times_n);
    return v[d_->times_n / 2];
}

bool Chain::window(float* least) const {
    std::lock_guard<std::mutex> lk(d_->times_mu);
    if (d_->times_n < kTimes) return false;
    *least = *std::min_element(d_->times, d_->times + kTimes);
    return true;
}

uint32_t Chain::measured() const {
    std::lock_guard<std::mutex> lk(d_->times_mu);
    return d_->measured;
}

void Chain::forget_times() {
    std::lock_guard<std::mutex> lk(d_->times_mu);
    d_->times_n = d_->times_at = d_->measured = 0;
}

void Chain::set_smoothing(float seconds) { d_->smooth_seconds.store(sanitize_smooth_seconds(seconds), std::memory_order_relaxed); }

float Chain::smoothing() const { return d_->smooth_seconds.load(std::memory_order_relaxed); }

void Chain::destroy_swapchain() {
    dim_.store(false, std::memory_order_release);
    blur_.store(false, std::memory_order_release);
    d_->destroy_swapchain();
}

void Chain::destroy_device() {
    dim_.store(false, std::memory_order_release);
    blur_.store(false, std::memory_order_release);
    d_->destroy_device();
}

}  // namespace kscreen
