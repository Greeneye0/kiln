// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces (0.2.0-dev.33.3). The core (scene_surface_core.h) keeps the records and each frame's plan;
// this file draws them in the overlay's render pass, first (under world faces and every ImGui draw list): six vertices
// a surface, no vertex buffer, alpha blended, no depth attachment. The texture is a render texture's picture through
// the overlay's external texture set (render_texture.cpp surface_source, which marks its use in this frame like an ImGui
// draw, so its images stay until the frame completed): ImGui's texture layout, a SAMPLED_IMAGE, sampled with Kiln's own
// sampler at set 2 (selected by mip count). A surface tested against the scene depth reads the copy world faces read (faces.cpp
// surface_depth: the newest copy recorded before this present began, from the last two frames), with faces.frag's test,
// and projects with render.cpp's rendered-frame camera (camera/VisualFrameReady, stamped with vk_presents() so it matches
// the same frame as the depth copy; falling back to ClientPlayerInput.camera). Nothing of the game is read, called or
// hooked here; the depth tap is faces_depth.cpp's.
// Locks: vk.cpp's g_mu (draw, device going) -> g_gpu_mu here (GPU objects, the frame's draws) -> faces.cpp's g_gpu_mu,
// render_texture.cpp's g_rt_mu; g_mu here (the records; any thread) -> render.cpp's g_mu (the overlay's demand).
#include "scene_surface.h"

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "overlay_color.h"
#include "render_texture_vk.h"
#include "scene_surface_core.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "shaders/scene_spv.h"
#include "ui.h"
#include "vk_external.h"

namespace {

using kfaces::copy_text;

// ---- the records (any thread, g_mu) --------------------------------------------------------------------------------

std::mutex g_mu;
ksurf::Core g_core;
kfaces::Backend g_backend;
std::unordered_set<KilnOwner> g_gone;  // retired owners: they cannot make surfaces again
const KilnCapsApi* g_caps = nullptr;
std::mutex g_cap_mu;
std::atomic<bool> g_cap_dirty{true};
std::atomic<uint32_t> g_shown{0};  // live surfaces without HIDDEN: the overlay plans a frame for them
struct Probe {
    KilnOwner owner;
    ksurf::Desc rectangle;
    KilnRenderProbe result{};
    uint64_t started = kui::now_ms();
    bool queued() const { return result.state == KILN_RENDER_PROBE_PENDING && !result.frame; }
};
std::map<KilnHandle, Probe> g_probes;
std::atomic<bool> g_queued{false}, g_copying{false};
std::atomic<uint32_t> g_last_drawn{0};
std::atomic<bool> g_last_depth{false};
std::atomic<uint64_t> g_drew_frames{0};
constexpr char kPassRow[] = "render.surface_pass", kDepthRow[] = "render.surface_depth";

void refresh_overlay_locked() {
    char why[160] = "";
    const uint32_t state = kui::vk::overlay_vk_state(&why);
    if (state != g_backend.overlay || std::strcmp(why, g_backend.overlay_why) != 0) g_cap_dirty.store(true, std::memory_order_relaxed);
    g_backend.overlay = state;
    copy_text(g_backend.overlay_why, sizeof g_backend.overlay_why, why);
}
// The overlay draws for shown surfaces; true: one tests against the scene depth (the caller installs the tap, unlocked).
bool sync_locked() {
    const uint32_t shown = g_core.shown_count();
    g_shown.store(shown, std::memory_order_relaxed);
    const bool queued = std::any_of(g_probes.begin(), g_probes.end(), [](const auto& p) { return p.second.queued(); });
    g_queued.store(queued, std::memory_order_release);
    kui::render_surface_demand(shown + queued);
    const bool depth = queued || g_core.depth_wanted();
    kui::faces_depth::surfaces_wanted(depth);  // the tap copies the depth only while a surface or a batch wants it
    return depth;
}
void want_depth(bool wants) {
    if (wants) kui::faces_depth::want();
}

// The client world now (0: none), from kiln-core's session record (as world faces).
uint32_t client_session() {
    const KilnApi* api = kui::g_api;
    if (!api || api->size < offsetof(KilnApi, session) + sizeof(api->session) || !api->session) return 0;
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (api->session(&s) != KILN_OK || !s.worlds[KILN_WORLD_CLIENT]) return 0;
    return s.sessions[KILN_WORLD_CLIENT];
}

// render.surface_pass and render.surface_depth (service rows of kiln.ui).
struct RowKey {
    uint32_t overlay = 0;
    bool feature = false, layout = false, failed = false, faulted = false;
    bool operator==(const RowKey&) const = default;
};
RowKey g_reported{};
bool g_reported_any = false;
void report_rows() {
    std::lock_guard cap(g_cap_mu);
    if (!g_caps || !g_caps->report) return;
    const kfaces::DepthState ds = kui::faces_depth::state();
    kfaces::Backend b;
    {
        std::lock_guard lk(g_mu);
        refresh_overlay_locked();
        b = g_backend;
    }
    const auto report = g_caps->report;
    const kfaces::CapRow pass = ksurf::pass_row(b);
    report(kui::g_owner, KilnStr{kPassRow, sizeof kPassRow - 1}, pass.state, pass.reason, KilnStr{pass.text, std::strlen(pass.text)});
    const kfaces::CapRow depth = ksurf::depth_row(b, ds);
    report(kui::g_owner, KilnStr{kDepthRow, sizeof kDepthRow - 1}, depth.state, depth.reason, KilnStr{depth.text, std::strlen(depth.text)});
    g_reported = RowKey{b.overlay, ds.feature, ds.layout_ok, ds.hook_failed, ds.faulted};
    g_reported_any = true;
}
// The depth tap's state changed since the rows were reported (checked now and then after a present).
bool rows_stale() {
    const kfaces::DepthState ds = kui::faces_depth::state();
    const uint32_t overlay = kui::vk::overlay_vk_state();
    std::lock_guard cap(g_cap_mu);
    return !g_reported_any || !(g_reported == RowKey{overlay, ds.feature, ds.layout_ok, ds.hook_failed, ds.faulted});
}
void on_overlay_changed() {
    if (kui::vk::overlay_vk_state() == 2) {
        std::lock_guard lk(g_mu);
        for (auto& [h, p] : g_probes)
            if (p.result.state == KILN_RENDER_PROBE_PENDING) p.result = ksurf::unknown("the overlay stopped drawing");
        sync_locked();
    }
    g_cap_dirty.store(false, std::memory_order_relaxed);
    report_rows();
}

// Not `owner_retiring`: in namespace kui that name is ui.h's, which knows nothing of scene surfaces.
void KILN_CALL surface_owner_retiring(KilnOwner owner, void*) {
    std::lock_guard lk(g_mu);
    g_gone.insert(owner);
    g_core.owner_retired(owner);
    std::erase_if(g_probes, [owner](const auto& p) { return p.second.owner == owner; });
    sync_locked();
}
void KILN_CALL world_event(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_CLIENT) return;
    std::lock_guard lk(g_mu);
    g_core.world(e->session, e->event == KILN_WORLD_STARTED);
    g_probes.clear();
    sync_locked();
}

// ---- the GPU side (present thread, g_gpu_mu) -----------------------------------------------------------------------

template <typename T>
T device_fn(PFN_vkGetDeviceProcAddr gdpa, VkDevice device, const char* name) {
    return reinterpret_cast<T>(gdpa(device, name));
}

#define KS_FNS(X)                                                                                                       \
    X(vkCreateImage) X(vkDestroyImage) X(vkGetImageMemoryRequirements) X(vkAllocateMemory) X(vkFreeMemory)              \
    X(vkBindImageMemory) X(vkCreateImageView) X(vkDestroyImageView) X(vkCreateShaderModule) X(vkDestroyShaderModule)    \
    X(vkCreateDescriptorSetLayout) X(vkDestroyDescriptorSetLayout) X(vkCreatePipelineLayout) X(vkDestroyPipelineLayout) \
    X(vkCreateGraphicsPipelines) X(vkDestroyPipeline) X(vkCreateDescriptorPool) X(vkDestroyDescriptorPool)              \
    X(vkAllocateDescriptorSets) X(vkUpdateDescriptorSets) X(vkCmdPipelineBarrier) X(vkCmdClearColorImage)              \
    X(vkCmdBindPipeline) X(vkCmdBindDescriptorSets) X(vkCmdPushConstants) X(vkCmdDraw) X(vkCmdSetViewport)             \
    X(vkCmdSetScissor) X(vkCreateSampler) X(vkDestroySampler)

struct Fns {
    PFN_vkCreateBuffer vkCreateBuffer{};
    PFN_vkDestroyBuffer vkDestroyBuffer{};
    PFN_vkGetBufferMemoryRequirements vkGetBufferMemoryRequirements{};
    PFN_vkBindBufferMemory vkBindBufferMemory{};
    PFN_vkMapMemory vkMapMemory{};
    PFN_vkUnmapMemory vkUnmapMemory{};
    PFN_vkCmdCopyImageToBuffer vkCmdCopyImageToBuffer{};
#define KS_FIELD(n) PFN_##n n = nullptr;
    KS_FNS(KS_FIELD)
#undef KS_FIELD
    VkPhysicalDeviceMemoryProperties memory{};
    uint32_t memory_type(uint32_t bits, VkMemoryPropertyFlags want) const {
        for (uint32_t i = 0; i < memory.memoryTypeCount; ++i)
            if ((bits & (1u << i)) && (memory.memoryTypes[i].propertyFlags & want) == want) return i;
        return UINT32_MAX;
    }
};

struct Push {
    float c[4][4];   // clip-space corners: top left, top right, bottom left, bottom right
    float uv[4];     // scale x, y, offset x, y
    float tint[4];   // RGBA multiplier
    float depth[4];  // the game's planes, bias, bias share of the distance
    float scale[2];  // depth copy size / swapchain size
    uint32_t flags, jitter;  // 1: tested, 2: the texels are in the output's own encoding; jitter: kfaces::pack_jitter
};
static_assert(sizeof(Push) == 128, "scene_surface.vert / .frag push constants are 128 bytes");  // kiln-game-value: not a game value: Kiln's own shader push constants

struct ProbeCopy {
    KilnHandle handle{};
    uint64_t serial{};
    VkBuffer buffer{};
    VkDeviceMemory memory{};
    void* mapped{};
    bool resolved = false, submitted = false;
    float near_z{}, far_z{};
    ksurf::Patch patch{};
};
struct Gpu {
    std::vector<ProbeCopy> copies;
    VkDevice device = VK_NULL_HANDLE;
    Fns fn;
    // set 0: as faces.cpp's draw_dsl (R32 float combined image sampler, FRAGMENT): faces' depth copy sets bind to it; set 1: as
    // ImGui's texture layout (SAMPLED_IMAGE, FRAGMENT): the overlay's external sets bind to it; set 2: Kiln's sampler
    // (a SAMPLER, FRAGMENT; mutable since 1.0 so the mip chains' samplers bind to the same layout), the device's one
    // set for every draw unless the picture carries a mip chain (1.0: a mod's own pixels)
    VkDescriptorSetLayout depth_dsl = VK_NULL_HANDLE, tex_dsl = VK_NULL_HANDLE, smp_dsl = VK_NULL_HANDLE;
    VkSampler sampler = VK_NULL_HANDLE;
    VkDescriptorSet smp_set = VK_NULL_HANDLE;
    // the mip chains' samplers and their sets, by level count (1.0): linear filtering with a real maxLod (the device's
    // sampler above has maxLod 0 for the captures' single-level pictures); a 4096 picture has 13 levels
    struct MipS {
        VkSampler sampler = VK_NULL_HANDLE;
        VkDescriptorSet set = VK_NULL_HANDLE;
    };
    std::unordered_map<uint32_t, MipS> mips;
    VkPipelineLayout layout = VK_NULL_HANDLE;
    VkShaderModule vert = VK_NULL_HANDLE, frag = VK_NULL_HANDLE, frag_hdr = VK_NULL_HANDLE;
    std::vector<std::pair<std::pair<VkRenderPass, uint32_t>, VkPipeline>> pipes;  // per pass + output mode (newest last)
    std::vector<std::pair<VkPipeline, uint64_t>> retired;                         // a pipeline, the frame that may still use it
    VkDescriptorPool pool = VK_NULL_HANDLE;
    // the stand-in an untested draw binds at set 0 (1x1, cleared each frame that draws)
    VkImage dummy = VK_NULL_HANDLE;
    VkDeviceMemory dummy_memory = VK_NULL_HANDLE;
    VkImageView dummy_view = VK_NULL_HANDLE;
    VkDescriptorSet dummy_set = VK_NULL_HANDLE;
};

std::mutex g_gpu_mu;
Gpu* g_gpu = nullptr;
VkDevice g_broken = VK_NULL_HANDLE;  // a device whose objects could not be made (once per device)
std::atomic<bool> g_has_retired{false};

struct FrameDraw {
    VkDescriptorSet tex = VK_NULL_HANDLE;
    VkDescriptorSet smp = VK_NULL_HANDLE;  // the sampler set: the mip chain's (1.0), or null for the device's
    uint32_t mips = 1;                     // the picture's mip levels (prepare resolves smp from it)
    bool test = false;
    Push push{};
};
struct FrameState {
    ksurf::Plan plan;
    std::vector<std::pair<KilnHandle, uint32_t>> failed;
    std::vector<FrameDraw> draws;
    VkDescriptorSet depth = VK_NULL_HANDLE;
    VkPipeline pipe = VK_NULL_HANDLE;
    uint64_t presents = 0;
    bool reads_depth = false;  // a draw reads the depth copy
    bool had_depth = false;    // the frame had the scene depth
} g_frame;
krender::Camera g_last_cam{};
uint32_t g_cam_misses = 3;

void free_probe(Gpu* g, ProbeCopy& copy) {
    if (copy.mapped) g->fn.vkUnmapMemory(g->device, copy.memory);
    if (copy.buffer) g->fn.vkDestroyBuffer(g->device, copy.buffer, nullptr);
    if (copy.memory) g->fn.vkFreeMemory(g->device, copy.memory, nullptr);
}

void destroy_gpu(Gpu* g) {
    if (!g) return;
    auto& f = g->fn;
    if (f.vkDestroyImage) {
        for (auto& copy : g->copies) free_probe(g, copy);
        for (auto& [k, p] : g->pipes) f.vkDestroyPipeline(g->device, p, nullptr);
        for (auto& [p, serial] : g->retired) f.vkDestroyPipeline(g->device, p, nullptr);
        if (g->dummy_view) f.vkDestroyImageView(g->device, g->dummy_view, nullptr);
        if (g->dummy) f.vkDestroyImage(g->device, g->dummy, nullptr);
        if (g->dummy_memory) f.vkFreeMemory(g->device, g->dummy_memory, nullptr);
        if (g->vert) f.vkDestroyShaderModule(g->device, g->vert, nullptr);
        if (g->frag) f.vkDestroyShaderModule(g->device, g->frag, nullptr);
        if (g->frag_hdr) f.vkDestroyShaderModule(g->device, g->frag_hdr, nullptr);
        if (g->layout) f.vkDestroyPipelineLayout(g->device, g->layout, nullptr);
        if (g->depth_dsl) f.vkDestroyDescriptorSetLayout(g->device, g->depth_dsl, nullptr);
        if (g->tex_dsl) f.vkDestroyDescriptorSetLayout(g->device, g->tex_dsl, nullptr);
        if (g->smp_dsl) f.vkDestroyDescriptorSetLayout(g->device, g->smp_dsl, nullptr);
        for (auto& [levels, m] : g->mips)  // the mip chains' samplers (1.0); their sets go with the pool
            if (m.sampler) f.vkDestroySampler(g->device, m.sampler, nullptr);
        if (g->pool) f.vkDestroyDescriptorPool(g->device, g->pool, nullptr);  // frees the stand-in's, the sampler's and the mip chains' sets
        if (g->sampler) f.vkDestroySampler(g->device, g->sampler, nullptr);
    }
    delete g;
}

VkShaderModule make_module(Gpu* g, const uint32_t* code, size_t bytes) {
    VkShaderModuleCreateInfo ci{VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO};
    ci.codeSize = bytes;
    ci.pCode = code;
    VkShaderModule m = VK_NULL_HANDLE;
    return g->fn.vkCreateShaderModule(g->device, &ci, nullptr, &m) == VK_SUCCESS ? m : VK_NULL_HANDLE;
}

bool make_dummy(Gpu* g) {
    auto& f = g->fn;
    VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ci.imageType = VK_IMAGE_TYPE_2D;
    // Untested draws bind the linear picture sampler here. Vulkan guarantees linear filtering for RGBA8,
    // while real R32 depth copies use the nearest sampler in faces.cpp. The stand-in is only cleared and sampled.
    ci.format = VK_FORMAT_R8G8B8A8_UNORM;
    ci.extent = {1, 1, 1};
    ci.mipLevels = 1;
    ci.arrayLayers = 1;
    ci.samples = VK_SAMPLE_COUNT_1_BIT;
    ci.tiling = VK_IMAGE_TILING_OPTIMAL;
    ci.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    ci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ci.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    if (f.vkCreateImage(g->device, &ci, nullptr, &g->dummy) != VK_SUCCESS) {
        g->dummy = VK_NULL_HANDLE;
        return false;
    }
    VkMemoryRequirements req{};
    f.vkGetImageMemoryRequirements(g->device, g->dummy, &req);
    uint32_t type = f.memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (type == UINT32_MAX) type = f.memory_type(req.memoryTypeBits, 0);
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    ai.allocationSize = req.size;
    ai.memoryTypeIndex = type;
    if (type == UINT32_MAX || f.vkAllocateMemory(g->device, &ai, nullptr, &g->dummy_memory) != VK_SUCCESS) {
        g->dummy_memory = VK_NULL_HANDLE;
        return false;
    }
    if (f.vkBindImageMemory(g->device, g->dummy, g->dummy_memory, 0) != VK_SUCCESS) return false;
    VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    vi.image = g->dummy;
    vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vi.format = ci.format;
    vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    if (f.vkCreateImageView(g->device, &vi, nullptr, &g->dummy_view) != VK_SUCCESS) {
        g->dummy_view = VK_NULL_HANDLE;
        return false;
    }
    VkDescriptorSetAllocateInfo si{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
    si.descriptorPool = g->pool;
    si.descriptorSetCount = 1;
    si.pSetLayouts = &g->depth_dsl;
    if (f.vkAllocateDescriptorSets(g->device, &si, &g->dummy_set) != VK_SUCCESS) {
        g->dummy_set = VK_NULL_HANDLE;
        return false;
    }
    VkDescriptorImageInfo ii{g->sampler, g->dummy_view, VK_IMAGE_LAYOUT_GENERAL};
    VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
    w.dstSet = g->dummy_set;
    w.dstBinding = 0;
    w.descriptorCount = 1;
    w.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    w.pImageInfo = &ii;
    f.vkUpdateDescriptorSets(g->device, 1, &w, 0, nullptr);
    return true;
}

// The device's objects (all but the per-pass pipelines). Null: a Vulkan function or object missing.
Gpu* make_gpu(const kui::faces::Frame& f, const char** why) {
    auto* g = new Gpu;
    g->device = f.device;
    auto& fn = g->fn;
#define KS_LOAD(n) fn.n = device_fn<PFN_##n>(f.gdpa, f.device, #n);
    KS_FNS(KS_LOAD)
#undef KS_LOAD
    bool ok = true;
#define KS_HAVE(n) ok = ok && fn.n != nullptr;
    KS_FNS(KS_HAVE)
#undef KS_HAVE
    const auto memory_properties = f.gipa && f.instance ? reinterpret_cast<PFN_vkGetPhysicalDeviceMemoryProperties>(
                                                              f.gipa(f.instance, "vkGetPhysicalDeviceMemoryProperties"))
                                                        : nullptr;
    if (memory_properties && f.physical) memory_properties(f.physical, &fn.memory);
    if (!ok || !fn.memory.memoryTypeCount) {
        *why = "a Vulkan function scene surfaces need is missing on the game's device";
        g->fn = Fns{};  // nothing was made: destroy_gpu only frees the record
        destroy_gpu(g);
        return nullptr;
    }
    *why = "a Vulkan object scene surfaces need could not be made";
    // the texture: linear, clamped to the edge (outside 0..1 the edge texels continue), its one level
    VkSamplerCreateInfo si{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    si.magFilter = si.minFilter = VK_FILTER_LINEAR;
    si.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
    si.addressModeU = si.addressModeV = si.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    si.maxLod = 0.0f;
    ok = fn.vkCreateSampler(g->device, &si, nullptr, &g->sampler) == VK_SUCCESS;
    if (!ok) g->sampler = VK_NULL_HANDLE;
    const VkDescriptorSetLayoutBinding depth_b{0, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, nullptr};
    // as ImGui's DescriptorSetLayoutTexture (imgui_impl_vulkan.cpp): the overlay's external sets are allocated with it
    const VkDescriptorSetLayoutBinding tex_b{0, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_FRAGMENT_BIT, nullptr};
    // mutable since 1.0 (the device's sampler is written into its set below): the mip chains' samplers bind to the
    // same layout, so one pipeline layout serves every draw
    const VkDescriptorSetLayoutBinding smp_b{0, VK_DESCRIPTOR_TYPE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, nullptr};
    VkDescriptorSetLayoutCreateInfo dl{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    dl.bindingCount = 1;
    dl.pBindings = &depth_b;
    ok = ok && fn.vkCreateDescriptorSetLayout(g->device, &dl, nullptr, &g->depth_dsl) == VK_SUCCESS;
    if (!ok) g->depth_dsl = VK_NULL_HANDLE;
    dl.pBindings = &tex_b;
    ok = ok && fn.vkCreateDescriptorSetLayout(g->device, &dl, nullptr, &g->tex_dsl) == VK_SUCCESS;
    if (!ok) g->tex_dsl = VK_NULL_HANDLE;
    dl.pBindings = &smp_b;
    ok = ok && fn.vkCreateDescriptorSetLayout(g->device, &dl, nullptr, &g->smp_dsl) == VK_SUCCESS;
    if (!ok) g->smp_dsl = VK_NULL_HANDLE;
    const VkDescriptorSetLayout sets[3] = {g->depth_dsl, g->tex_dsl, g->smp_dsl};
    const VkPushConstantRange push{VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(Push)};
    VkPipelineLayoutCreateInfo pl{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    pl.setLayoutCount = 3;
    pl.pSetLayouts = sets;
    pl.pushConstantRangeCount = 1;
    pl.pPushConstantRanges = &push;
    ok = ok && fn.vkCreatePipelineLayout(g->device, &pl, nullptr, &g->layout) == VK_SUCCESS;
    if (!ok) g->layout = VK_NULL_HANDLE;
    if (ok) {
        g->vert = make_module(g, kui::scene::kSceneSurfaceVertSpv, sizeof kui::scene::kSceneSurfaceVertSpv);
        g->frag = make_module(g, kui::scene::kSceneSurfaceFragSpv, sizeof kui::scene::kSceneSurfaceFragSpv);
        ok = g->vert && g->frag;
    }
    // the stand-in's set, the device sampler's set and the mip chains' sets (1.0: a 4096 picture has 13 levels)
    const VkDescriptorPoolSize sizes[2] = {{VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1}, {VK_DESCRIPTOR_TYPE_SAMPLER, 15}};
    VkDescriptorPoolCreateInfo dp{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
    dp.maxSets = 16;
    dp.poolSizeCount = 2;
    dp.pPoolSizes = sizes;
    ok = ok && fn.vkCreateDescriptorPool(g->device, &dp, nullptr, &g->pool) == VK_SUCCESS;
    if (!ok) g->pool = VK_NULL_HANDLE;
    ok = ok && make_dummy(g);
    if (ok) {  // the sampler's set: its one binding takes the device's sampler (mutable since 1.0, see smp_b)
        VkDescriptorSetAllocateInfo ai{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        ai.descriptorPool = g->pool;
        ai.descriptorSetCount = 1;
        ai.pSetLayouts = &g->smp_dsl;
        ok = fn.vkAllocateDescriptorSets(g->device, &ai, &g->smp_set) == VK_SUCCESS;
        if (!ok) {
            g->smp_set = VK_NULL_HANDLE;
        } else {
            const VkDescriptorImageInfo info{g->sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED};
            VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
            w.dstSet = g->smp_set;
            w.dstBinding = 0;
            w.descriptorCount = 1;
            w.descriptorType = VK_DESCRIPTOR_TYPE_SAMPLER;
            w.pImageInfo = &info;
            fn.vkUpdateDescriptorSets(g->device, 1, &w, 0, nullptr);
        }
    }
    if (!ok) {
        destroy_gpu(g);
        return nullptr;
    }
    *why = "";
    return g;
}

// The mip chain's sampler and its set (1.0, #440): linear filtering with a real maxLod (the device's sampler has
// maxLod 0 for the captures' single-level pictures), cached by level count. A failure caches an empty entry: the
// draw falls back to the device's sampler (the base level only) instead of retrying every frame.
VkDescriptorSet mip_sampler_set(Gpu* g, uint32_t levels) {
    auto it = g->mips.find(levels);
    if (it != g->mips.end()) return it->second.set;
    Gpu::MipS m;
    VkSamplerCreateInfo si{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    si.magFilter = si.minFilter = VK_FILTER_LINEAR;
    si.mipmapMode = VK_SAMPLER_MIPMAP_MODE_LINEAR;
    si.addressModeU = si.addressModeV = si.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    si.maxLod = static_cast<float>(levels - 1);
    if (g->fn.vkCreateSampler(g->device, &si, nullptr, &m.sampler) == VK_SUCCESS) {
        VkDescriptorSetAllocateInfo ai{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        ai.descriptorPool = g->pool;
        ai.descriptorSetCount = 1;
        ai.pSetLayouts = &g->smp_dsl;
        if (g->fn.vkAllocateDescriptorSets(g->device, &ai, &m.set) == VK_SUCCESS) {
            const VkDescriptorImageInfo info{m.sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED};
            VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
            w.dstSet = m.set;
            w.dstBinding = 0;
            w.descriptorCount = 1;
            w.descriptorType = VK_DESCRIPTOR_TYPE_SAMPLER;
            w.pImageInfo = &info;
            g->fn.vkUpdateDescriptorSets(g->device, 1, &w, 0, nullptr);
        } else {
            g->fn.vkDestroySampler(g->device, m.sampler, nullptr);
            m.sampler = VK_NULL_HANDLE;
        }
    }
    return g->mips.emplace(levels, m).first->second.set;
}

// Per overlay pass + output transfer; an older pass's pipeline goes once the frames that may draw with it completed.
VkPipeline pipeline_locked(Gpu* g, VkRenderPass pass, uint32_t output_mode, uint64_t serial) {
    const auto key = std::make_pair(pass, output_mode);
    for (auto& [p, pipe] : g->pipes)
        if (p == key) return pipe;
    if (output_mode && !g->frag_hdr) {
        g->frag_hdr = make_module(g, kui::scene::kSceneSurfaceFragHdrSpv, sizeof kui::scene::kSceneSurfaceFragHdrSpv);
        if (!g->frag_hdr) return VK_NULL_HANDLE;
    }
    const VkSpecializationMapEntry entry{0, 0, sizeof output_mode};
    const VkSpecializationInfo spec{1, &entry, sizeof output_mode, &output_mode};
    const VkPipelineShaderStageCreateInfo stages[2] = {
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_VERTEX_BIT, g->vert, "main", nullptr},
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_FRAGMENT_BIT,
         output_mode ? g->frag_hdr : g->frag, "main", output_mode ? &spec : nullptr},
    };
    VkPipelineVertexInputStateCreateInfo vi{VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};  // corners in push constants
    VkPipelineInputAssemblyStateCreateInfo ia{VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO};
    ia.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    VkPipelineViewportStateCreateInfo vp{VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO};
    vp.viewportCount = 1;
    vp.scissorCount = 1;
    VkPipelineRasterizationStateCreateInfo rs{VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
    rs.polygonMode = VK_POLYGON_MODE_FILL;
    rs.cullMode = VK_CULL_MODE_NONE;  // both sides show the picture (as a plane in the world seen from behind: mirrored)
    rs.frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE;
    rs.lineWidth = 1.0f;
    VkPipelineMultisampleStateCreateInfo ms{VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO};
    ms.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;
    VkPipelineColorBlendAttachmentState blend{};
    blend.blendEnable = VK_TRUE;  // as world faces and ImGui's backend blend
    blend.srcColorBlendFactor = VK_BLEND_FACTOR_SRC_ALPHA;
    blend.dstColorBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
    blend.colorBlendOp = VK_BLEND_OP_ADD;
    blend.srcAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
    blend.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
    blend.alphaBlendOp = VK_BLEND_OP_ADD;
    blend.colorWriteMask = VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT | VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT;
    VkPipelineColorBlendStateCreateInfo cb{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO};
    cb.attachmentCount = 1;
    cb.pAttachments = &blend;
    const VkDynamicState dyn[2] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR};
    VkPipelineDynamicStateCreateInfo ds{VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO};
    ds.dynamicStateCount = 2;
    ds.pDynamicStates = dyn;
    VkGraphicsPipelineCreateInfo ci{VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO};
    ci.stageCount = 2;
    ci.pStages = stages;
    ci.pVertexInputState = &vi;
    ci.pInputAssemblyState = &ia;
    ci.pViewportState = &vp;
    ci.pRasterizationState = &rs;
    ci.pMultisampleState = &ms;
    ci.pColorBlendState = &cb;
    ci.pDynamicState = &ds;
    ci.layout = g->layout;
    ci.renderPass = pass;
    ci.subpass = 0;
    VkPipeline pipe = VK_NULL_HANDLE;
    if (g->fn.vkCreateGraphicsPipelines(g->device, VK_NULL_HANDLE, 1, &ci, nullptr, &pipe) != VK_SUCCESS) return VK_NULL_HANDLE;
    if (g->pipes.size() >= 4) {  // the oldest goes once this frame (and so every earlier one) completed
        g->retired.push_back({g->pipes.front().second, serial});
        g->pipes.erase(g->pipes.begin());
        g_has_retired.store(true, std::memory_order_relaxed);
    }
    g->pipes.push_back({key, pipe});
    return pipe;
}

void collect_locked(Gpu* g) {
    std::erase_if(g->retired, [&](const std::pair<VkPipeline, uint64_t>& r) {
        if (!kui::vk::use_done(r.second)) return false;
        g->fn.vkDestroyPipeline(g->device, r.first, nullptr);
        return true;
    });
    g_has_retired.store(!g->retired.empty(), std::memory_order_relaxed);
}

Gpu* gpu_locked(const kui::faces::Frame& f) {
    if (g_gpu && g_gpu->device == f.device) return g_gpu;
    if (g_broken == f.device) return nullptr;
    if (!f.device || !f.gdpa) return nullptr;
    const char* why = "";
    Gpu* g = make_gpu(f, &why);
    if (!g) {
        g_broken = f.device;
        kui::logf(KILN_LOG_ERROR, "render: scene surfaces: %s: no surfaces are drawn on this device", why);
        return nullptr;
    }
    // a surface frame on another device: the old device's objects went with it (device_gone), or were never used
    if (g_gpu) destroy_gpu(g_gpu);
    g_gpu = g;
    return g;
}

void image_barrier(const Fns& f, VkCommandBuffer cb, VkImage image, VkImageLayout from, VkImageLayout to, VkPipelineStageFlags src_stage,
                   VkAccessFlags src_access, VkPipelineStageFlags dst_stage, VkAccessFlags dst_access) {
    VkImageMemoryBarrier b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
    b.srcAccessMask = src_access;
    b.dstAccessMask = dst_access;
    b.oldLayout = from;
    b.newLayout = to;
    b.srcQueueFamilyIndex = b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    b.image = image;
    b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    f.vkCmdPipelineBarrier(cb, src_stage, dst_stage, 0, 0, nullptr, 0, nullptr, 1, &b);
}

}  // namespace

namespace kui::scene {

// ---- kiln.render (any thread) ----

KilnResult KILN_CALL create(KilnOwner owner, const KilnRenderSurface* surface, KilnHandle* out) {
    if (out) *out = 0;
    if (!out || !surface) return KILN_ERR_INVALID_ARGUMENT;
    ksurf::Desc d;
    if (const KilnResult rc = ksurf::read_surface(surface, &d); rc != KILN_OK) return rc;
    const uint32_t session = client_session();
    KilnResult rc;
    bool depth, first_rows;
    {
        std::lock_guard lk(g_mu);
        if (g_gone.count(owner)) return KILN_ERR_REVOKED;
        refresh_overlay_locked();
        char why[128];
        const uint32_t refusal = ksurf::refusal(g_backend, why);
        const KilnHandle h = kui::next_handle();
        rc = g_core.create(h, owner, surface, session, refusal, why);
        if (rc == KILN_OK) *out = h;
        depth = sync_locked();
        first_rows = g_cap_dirty.exchange(false, std::memory_order_relaxed);
    }
    want_depth(depth);
    if (first_rows) report_rows();
    return rc;
}
KilnResult KILN_CALL info(KilnHandle surface, KilnRenderSurfaceInfo* out) {
    std::lock_guard lk(g_mu);
    return g_core.info(surface, out);
}
KilnResult KILN_CALL release(KilnHandle surface) {
    std::lock_guard lk(g_mu);
    const KilnResult rc = g_core.release(surface);
    sync_locked();
    return rc;
}
KilnResult KILN_CALL clear(KilnOwner owner) {
    std::lock_guard lk(g_mu);
    std::erase_if(g_probes, [owner](const auto& p) { return p.second.owner == owner; });
    g_core.clear(owner);
    sync_locked();
    return KILN_OK;
}
KilnResult KILN_CALL status(KilnRenderSurfaceStatus* out) {
    if (!out || out->size < sizeof(KilnRenderSurfaceStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const kfaces::DepthState ds = kui::faces_depth::state();
    std::lock_guard lk(g_mu);
    refresh_overlay_locked();
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    const kfaces::CapRow pass = ksurf::pass_row(g_backend), depth = ksurf::depth_row(g_backend, ds);
    out->available = pass.state == KILN_CAP_AVAILABLE;
    out->live = g_core.live_count();
    out->drawn = g_last_drawn.load(std::memory_order_relaxed);
    out->depth = g_last_depth.load(std::memory_order_relaxed);
    out->frames = g_drew_frames.load(std::memory_order_relaxed);
    if (!out->available) copy_text(out->detail, sizeof out->detail, pass.text);
    else if (depth.state != KILN_CAP_AVAILABLE) copy_text(out->detail, sizeof out->detail, depth.text);
    return KILN_OK;
}

void ready(const KilnApi* api, KilnOwner owner) {
    if (!api || !api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    {
        std::lock_guard lk(g_mu);
        g_backend.client = !(api->size >= offsetof(KilnApi, side) + sizeof(api->side) && api->side) || api->side() == KILN_SIDE_CLIENT;
    }
    {
        std::lock_guard cap(g_cap_mu);
        g_caps = caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(caps->report) ? caps : nullptr;
    }
    const auto* hooks = static_cast<const KilnHooksApi*>(api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 2));
    KilnHandle h = 0;
    if (hooks && hooks->header.size >= offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(hooks->subscribe_owner_retiring) &&
        hooks->subscribe_owner_retiring)
        hooks->subscribe_owner_retiring(owner, &surface_owner_retiring, nullptr, &h);
    if (api->size >= offsetof(KilnApi, subscribe_world) + sizeof(api->subscribe_world) && api->subscribe_world)
        api->subscribe_world(owner, &world_event, nullptr, &h);
    kui::vk::set_overlay_listener(&on_overlay_changed);
    report_rows();
}

// ---- the overlay's frame (present thread, vk.cpp's g_mu held) ----

bool due() { return g_shown.load(std::memory_order_relaxed) > 0; }

KilnResult KILN_CALL probe(KilnOwner owner, const KilnRenderSurface* area, KilnHandle* out) {
    if (out) *out = 0;
    if (!out || !area || area->size < sizeof *area) return KILN_ERR_INVALID_ARGUMENT;
    KilnRenderSurface rectangle{};
    rectangle.size = sizeof rectangle;
    std::memcpy(rectangle.center, area->center, sizeof rectangle.center);
    std::memcpy(rectangle.right, area->right, sizeof rectangle.right);
    std::memcpy(rectangle.up, area->up, sizeof rectangle.up);
    rectangle.width = area->width, rectangle.height = area->height;
    rectangle.texture = 1;  // share read_surface's geometry checks without taking a picture
    ksurf::Desc d;
    if (ksurf::read_surface(&rectangle, &d) != KILN_OK) return KILN_ERR_INVALID_ARGUMENT;
    {
        std::lock_guard lk(g_mu);
        if (g_gone.count(owner)) return KILN_ERR_REVOKED;
        refresh_overlay_locked();
        if (!g_backend.client || g_backend.overlay == 2) return KILN_ERR_UNAVAILABLE;
        *out = kui::next_handle();
        g_probes.emplace(*out, Probe{owner, d});
        sync_locked();
    }
    want_depth(true);
    return KILN_OK;
}

KilnResult KILN_CALL probe_read(KilnOwner owner, KilnHandle handle, KilnRenderProbe* out) {
    if (out && out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    auto it = g_probes.find(handle);
    if (it == g_probes.end() || it->second.owner != owner) return KILN_ERR_NOT_FOUND;
    if (!out) {
        g_probes.erase(it);
        sync_locked();
        return KILN_OK;
    }
    auto& p = it->second;
    if (p.queued() && kui::now_ms() - p.started >= 2000) {
        p.result = ksurf::unknown("no frame with scene depth arrived within two seconds");
        sync_locked();
    }
    *out = p.result;
    out->size = sizeof *out;
    return KILN_OK;
}

bool probes_due() { return g_queued.load(std::memory_order_acquire); }

static bool make_probe_buffer(Gpu* g, const kui::faces::Frame& f, ProbeCopy& copy) {
    auto& fn = g->fn;
    if (!fn.vkCmdCopyImageToBuffer) {
#define LOAD_PROBE(n) if (!(fn.n = device_fn<PFN_##n>(f.gdpa, f.device, #n))) return false
        LOAD_PROBE(vkCreateBuffer);
        LOAD_PROBE(vkDestroyBuffer);
        LOAD_PROBE(vkGetBufferMemoryRequirements);
        LOAD_PROBE(vkBindBufferMemory);
        LOAD_PROBE(vkMapMemory);
        LOAD_PROBE(vkUnmapMemory);
        LOAD_PROBE(vkCmdCopyImageToBuffer);
#undef LOAD_PROBE
    }
    VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bi.size = ksurf::kSamples * sizeof(float);
    bi.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    if (fn.vkCreateBuffer(f.device, &bi, nullptr, &copy.buffer) != VK_SUCCESS) {
        copy.buffer = VK_NULL_HANDLE;
        return false;
    }
    VkMemoryRequirements req{};
    fn.vkGetBufferMemoryRequirements(f.device, copy.buffer, &req);
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    ai.allocationSize = req.size;
    ai.memoryTypeIndex = fn.memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    if (ai.memoryTypeIndex == UINT32_MAX || fn.vkAllocateMemory(f.device, &ai, nullptr, &copy.memory) != VK_SUCCESS) {
        copy.memory = VK_NULL_HANDLE;
        return false;
    }
    if (fn.vkBindBufferMemory(f.device, copy.buffer, copy.memory, 0) != VK_SUCCESS ||
        fn.vkMapMemory(f.device, copy.memory, 0, VK_WHOLE_SIZE, 0, &copy.mapped) != VK_SUCCESS) {
        copy.mapped = nullptr;
        return false;
    }
    return true;
}

bool record_probes(const kui::faces::Frame& f) {
    std::lock_guard gl(g_gpu_mu);
    ksurf::FrameIn in;
    in.camera = kui::render_camera(&in.cam);
    in.width = static_cast<float>(f.extent.width), in.height = static_cast<float>(f.extent.height);
    kui::faces::SurfaceDepth sd{};
    // The first call lets faces allocate the ring. Never pair yesterday's depth with a new pose.
    const bool fresh = kui::faces::surface_depth(f, &sd) && sd.image && sd.presents + 1 == f.presents;
    Gpu* g = fresh && in.camera ? gpu_locked(f) : nullptr;
    std::lock_guard lk(g_mu);
    bool copied = false;
    for (auto& [handle, p] : g_probes) {
        if (!p.queued()) continue;
        if (!fresh || !in.camera) {
            if (kui::now_ms() - p.started >= 2000)
                p.result = ksurf::unknown(!in.camera ? "no camera for the picture" : "no current scene depth for the picture");
            continue;
        }
        ProbeCopy copy{};
        if (!ksurf::project_patch(p.rectangle, in, static_cast<uint32_t>(sd.w), static_cast<uint32_t>(sd.h),
                                  sd.jitter_x, sd.jitter_y, &copy.patch)) {
            p.result = ksurf::unknown("the whole picture must be in view");
            continue;
        }
        if (!g || !make_probe_buffer(g, f, copy)) {
            if (g) free_probe(g, copy);
            p.result = ksurf::unknown("could not make the depth read-back buffer");
            continue;
        }
        copy.handle = handle, copy.serial = f.serial;
        copy.near_z = sd.near_plane, copy.far_z = sd.far_plane;
        g->copies.push_back(copy);
        p.result.frame = f.presents;
        VkBufferImageCopy regions[ksurf::kSamples]{};
        for (uint32_t i = 0; i < ksurf::kSamples; ++i) {
            auto& r = regions[i];
            r.bufferOffset = i * sizeof(float);
            r.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
            r.imageOffset = {copy.patch.points[i].u, copy.patch.points[i].v, 0};
            r.imageExtent = {1, 1, 1};
        }
        if (!copied)
            image_barrier(g->fn, f.commands, sd.image, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                          VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_ACCESS_MEMORY_WRITE_BIT,
                          VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_READ_BIT);
        g->fn.vkCmdCopyImageToBuffer(f.commands, sd.image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, copy.buffer, ksurf::kSamples, regions);
        copied = true;
    }
    if (copied) {
        image_barrier(g->fn, f.commands, sd.image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_LAYOUT_GENERAL,
                      VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_READ_BIT,
                      VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT);
        VkMemoryBarrier mb{VK_STRUCTURE_TYPE_MEMORY_BARRIER};
        mb.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        mb.dstAccessMask = VK_ACCESS_HOST_READ_BIT;
        g->fn.vkCmdPipelineBarrier(f.commands, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &mb, 0, nullptr, 0, nullptr);
        g_copying.store(true, std::memory_order_release);
    }
    sync_locked();
    return copied;
}

void probes_submitted(uint64_t serial, bool submitted) {
    if (!g_copying.load(std::memory_order_acquire)) return;
    std::lock_guard gl(g_gpu_mu);
    if (g_gpu)
        for (auto& copy : g_gpu->copies)
            if (copy.serial == serial) {
                copy.submitted = submitted;
                copy.resolved = true;
            }
}

// A release drops the record at once. The allocation stays with its device until the submission completes.
static void collect_probes() {
    std::lock_guard gl(g_gpu_mu);
    if (!g_gpu) return;
    std::erase_if(g_gpu->copies, [](ProbeCopy& copy) {
        // A different present may collect between end_frame and probes_submitted.
        if (!copy.resolved || !kui::vk::use_done(copy.serial)) return false;
        {
            std::lock_guard lk(g_mu);
            auto it = g_probes.find(copy.handle);
            if (it != g_probes.end() && it->second.result.state == KILN_RENDER_PROBE_PENDING) {
                auto& r = it->second.result;
                const uint64_t frame = r.frame;
                r = copy.submitted ? ksurf::fit_patch(copy.patch, copy.near_z, copy.far_z, static_cast<const float*>(copy.mapped))
                                   : ksurf::unknown("the frame was not submitted");
                r.frame = frame;
            }
        }
        free_probe(g_gpu, copy);
        return true;
    });
    g_copying.store(!g_gpu->copies.empty(), std::memory_order_release);
}

bool plan(const kui::faces::Frame& f) {
    // the camera: the latest one, or the one before for up to two frames the camera's lock was busy (as world faces)
    krender::Camera cam{};
    bool camera = kui::render_camera(&cam);
    if (camera) {
        g_last_cam = cam;
        g_cam_misses = 0;
    } else if (++g_cam_misses <= 2) {
        cam = g_last_cam;
        camera = true;
    }
    std::lock_guard gl(g_gpu_mu);
    g_frame = FrameState{};
    g_frame.presents = f.presents;
    bool wants_depth;
    {
        std::lock_guard lk(g_mu);
        wants_depth = g_core.depth_wanted();
    }
    kui::faces::SurfaceDepth sd;
    const bool depth = wants_depth && camera && kui::faces::surface_depth(f, &sd);
    ksurf::FrameIn in;
    in.camera = camera;
    in.cam = cam;
    in.width = static_cast<float>(f.extent.width);
    in.height = static_cast<float>(f.extent.height);
    in.depth = depth;
    {
        std::lock_guard lk(g_mu);
        g_frame.plan = g_core.plan(in);
    }
    g_frame.had_depth = depth;
    g_frame.depth = depth ? sd.set : VK_NULL_HANDLE;
    for (ksurf::Draw& d : g_frame.plan.draws) {
        kui::rtex::SurfaceSource src;
        if (!kui::rtex::surface_source(d.texture, &src) || !src.tex_id) {  // marks the texture's use in this frame
            g_frame.failed.push_back({d.handle, KILN_RENDER_SURFACE_SHOWN_NO_TEXTURE});
            continue;
        }
        if (d.light) {
            kui::rtex::surface_light(d.light, f.presents, d.clip, d.meter);
            d.dim();
        }
        FrameDraw fd;
        fd.tex = reinterpret_cast<VkDescriptorSet>(static_cast<uintptr_t>(src.tex_id));
        fd.mips = src.mip_levels;  // the picture's mip chain (1.0); prepare resolves the sampler set from it
        fd.test = d.test;
        std::memcpy(fd.push.c, d.clip, sizeof fd.push.c);
        std::memcpy(fd.push.uv, d.uv, sizeof fd.push.uv);
        std::memcpy(fd.push.tint, d.tint, sizeof fd.push.tint);
        fd.push.depth[0] = sd.near_plane, fd.push.depth[1] = sd.far_plane, fd.push.depth[2] = d.bias, fd.push.depth[3] = d.bias_rel;
        fd.push.scale[0] = depth && f.extent.width ? sd.w / static_cast<float>(f.extent.width) : 1.0f;
        fd.push.scale[1] = depth && f.extent.height ? sd.h / static_cast<float>(f.extent.height) : 1.0f;
        // a picture already in the output's encoding (an HDR capture of this HDR swapchain) is not converted again
        const uint32_t source_mode = kui::color::output_mode(src.format, src.colorspace);
        const bool native = f.output_mode != 0 && source_mode == f.output_mode;
        fd.push.flags = (d.test ? 1u : 0u) | (native ? 2u : 0u);
        fd.push.jitter = d.test ? kfaces::pack_jitter(sd.jitter_x, sd.jitter_y) : 0u;
        g_frame.reads_depth = g_frame.reads_depth || d.test;
        g_frame.draws.push_back(fd);
    }
    if (g_frame.draws.empty()) {  // nothing to draw: the records say why now (prepare does when there are draws)
        std::lock_guard lk(g_mu);
        g_core.drawn(g_frame.plan, f.presents, g_frame.failed);
        g_last_drawn.store(0, std::memory_order_relaxed);
        g_last_depth.store(depth, std::memory_order_relaxed);
        return false;
    }
    return true;
}

bool prepare(const kui::faces::Frame& f) {
    std::lock_guard gl(g_gpu_mu);
    if (g_frame.draws.empty() || g_frame.presents != f.presents) return false;
    Gpu* g = gpu_locked(f);
    const VkPipeline pipe = g ? pipeline_locked(g, f.pass, f.output_mode, f.serial) : VK_NULL_HANDLE;
    if (!pipe) {
        for (const ksurf::Draw& d : g_frame.plan.draws)
            if (std::none_of(g_frame.failed.begin(), g_frame.failed.end(), [&](const auto& x) { return x.first == d.handle; }))
                g_frame.failed.push_back({d.handle, KILN_RENDER_SURFACE_SHOWN_GPU});
        g_frame.draws.clear();
        std::lock_guard lk(g_mu);
        g_core.drawn(g_frame.plan, f.presents, g_frame.failed);
        g_last_drawn.store(0, std::memory_order_relaxed);
        return false;
    }
    g_frame.pipe = pipe;
    // the mip chains' samplers (1.0): resolved here, where the device's objects are; a null falls back to the device's
    for (FrameDraw& fd : g_frame.draws)
        if (fd.mips > 1) fd.smp = mip_sampler_set(g, fd.mips);
    // the stand-in (bound by untested draws): GENERAL and cleared, each frame (a 1x1 image)
    image_barrier(g->fn, f.commands, g->dummy, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0,
                  VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT);
    const VkClearColorValue zero{};
    const VkImageSubresourceRange all{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    g->fn.vkCmdClearColorImage(f.commands, g->dummy, VK_IMAGE_LAYOUT_GENERAL, &zero, 1, &all);
    // the game's depth copy and the render textures' pictures (earlier on the queue, or behind the present's semaphores,
    // whose wait covers the fragment stage then: vk.cpp), and the stand-in's clear -> the surfaces' fragment shader reads
    VkMemoryBarrier mb{VK_STRUCTURE_TYPE_MEMORY_BARRIER};
    mb.srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT;
    mb.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
    g->fn.vkCmdPipelineBarrier(f.commands, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 1, &mb, 0, nullptr,
                               0, nullptr);
    collect_locked(g);
    {
        std::lock_guard lk(g_mu);
        g_core.drawn(g_frame.plan, f.presents, g_frame.failed);
    }
    g_last_drawn.store(static_cast<uint32_t>(g_frame.draws.size()), std::memory_order_relaxed);
    g_last_depth.store(g_frame.had_depth, std::memory_order_relaxed);
    static bool logged = false;
    if (!logged) {
        logged = true;
        kui::logf(KILN_LOG_INFO, "render: scene surfaces: first surfaces drawn (%zu, the scene depth %s)", g_frame.draws.size(),
                  g_frame.had_depth ? "in" : "not in yet");
    }
    return true;
}

bool samples_depth() {
    std::lock_guard gl(g_gpu_mu);
    return g_frame.pipe && g_frame.reads_depth;
}

void record(VkCommandBuffer cb, VkRenderPass, VkExtent2D extent) {
    std::lock_guard gl(g_gpu_mu);
    Gpu* g = g_gpu;
    if (!g || g_frame.draws.empty() || !g_frame.pipe) return;
    auto& f = g->fn;
    f.vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, g_frame.pipe);
    const VkViewport vp{0.0f, 0.0f, static_cast<float>(extent.width), static_cast<float>(extent.height), 0.0f, 1.0f};
    const VkRect2D sc{{0, 0}, extent};
    f.vkCmdSetViewport(cb, 0, 1, &vp);
    f.vkCmdSetScissor(cb, 0, 1, &sc);
    for (const FrameDraw& d : g_frame.draws) {
        const VkDescriptorSet sets[3] = {d.test && g_frame.depth ? g_frame.depth : g->dummy_set, d.tex,
                                         d.smp ? d.smp : g->smp_set};  // the mip chain's sampler, or the device's (1.0)
        f.vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, g->layout, 0, 3, sets, 0, nullptr);
        f.vkCmdPushConstants(cb, g->layout, VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(Push), &d.push);
        f.vkCmdDraw(cb, 6, 1, 0, 0);
    }
    g_drew_frames.fetch_add(1, std::memory_order_relaxed);
}

void after_present() {
    if (g_copying.load(std::memory_order_acquire)) collect_probes();
    if (g_has_retired.load(std::memory_order_relaxed)) {
        std::lock_guard gl(g_gpu_mu);
        if (g_gpu) collect_locked(g_gpu);
    }
    static uint32_t tick = 0;
    if (g_cap_dirty.exchange(false, std::memory_order_acq_rel) || (++tick % 60 == 0 && rows_stale())) report_rows();
}

void device_gone(VkDevice device) {
    std::lock_guard gl(g_gpu_mu);
    if (g_gpu && g_gpu->device == device) {
        {
            std::lock_guard lk(g_mu);
            for (auto& [h, p] : g_probes)
                if (p.result.state == KILN_RENDER_PROBE_PENDING) p.result = ksurf::unknown("the graphics device went away");
            sync_locked();
        }
        g_copying.store(false, std::memory_order_release);
        destroy_gpu(g_gpu);  // the device is idle: what was made on it goes now
        g_gpu = nullptr;
        g_frame = FrameState{};
    }
    if (g_broken == device) g_broken = VK_NULL_HANDLE;
    g_has_retired.store(false, std::memory_order_relaxed);
}

}  // namespace kui::scene
