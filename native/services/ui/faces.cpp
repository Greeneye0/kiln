// SPDX-License-Identifier: MIT
// kiln.render v7's world faces (0.2.0-dev.32.16). The core (faces_core.h) keeps the batches, the limits and the frame
// plan; this file owns their Vulkan side on the overlay's device and draws them in the overlay's render pass, before
// ImGui's draw lists (vk.cpp draw()): one instanced draw per batch (six vertices a face, the faces in a host-visible
// buffer written once per faces_set), alpha blended, no depth attachment. A batch tested against the scene depth reads
// Kiln's copy of the game's depth (an R32 float storage image of the game's render size) in its fragment shader.
// The depth copies: faces_depth.cpp's command in the game's command buffer calls copy_depth on the game's render thread,
// which records a compute copy of the game's depth into the oldest of three images (never the one the overlay reads). The
// overlay takes the newest copy recorded before this present began, from the last two frames (a frame's copy is submitted
// with that frame, before its present); none: the frame has no depth and each batch's depth mode decides.
// Locks: vk.cpp's g_mu (draw, device going) -> g_gpu_mu (GPU objects, the frame's draws) -> g_ring_mu (the depth images and
// the copy sets; also the game's render thread in copy_depth, held briefly) and g_mu here (the records; any thread).
// Rings on the scene (KILN_RENDER_FACES_RINGS, 0.2.0-dev.33.27) are batches with other records and a pipeline of their own
// (rings.vert / rings.frag), made at the first ring drawn: where it cannot be made, only rings stay away.
// Nothing of the game is read, called or hooked here (faces_depth.cpp holds the game's side).
// Credit: world faces tested against the scene's depth follow GreeneyeDS' Town Portals (MIT, town-portals-enshrouded),
// whose portal planes first did it for an Enshrouded mod; see docs/kiln/render.md "World faces".
#include "faces.h"

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "shaders/faces_spv.h"
#include "shaders/overlay_spv.h"
#include "shaders/rings_spv.h"
#include "ui.h"
#include "vk_external.h"
#include "vk_work_gate.h"

namespace {

using kfaces::copy_text;

// ---- the records (any thread, g_mu) --------------------------------------------------------------------------------

std::mutex g_mu;
kfaces::Core g_core;
kfaces::Backend g_backend;
std::unordered_set<KilnOwner> g_gone;  // retired owners: they cannot make batches again
char g_depth_why[128] = "no overlay frame has drawn faces yet";
const KilnCapsApi* g_caps = nullptr;
std::mutex g_cap_mu;
std::atomic<bool> g_cap_dirty{true};
std::atomic<uint64_t> g_drew_frames{0}, g_depth_copies{0};
std::atomic<uint32_t> g_last_drawn{0}, g_depth_w{0}, g_depth_h{0};
std::atomic<bool> g_last_depth{false};
constexpr char kRow[] = "ui.world_faces", kDepthRow[] = "ui.world_faces.depth";

// The overlay's drawing state for creations, refusals and the rows (cheap; any thread).
void refresh_overlay_locked() {
    char why[160] = "";
    const uint32_t state = kui::vk::overlay_vk_state(&why);
    if (state != g_backend.overlay || std::strcmp(why, g_backend.overlay_why) != 0) g_cap_dirty.store(true, std::memory_order_relaxed);
    g_backend.overlay = state;
    copy_text(g_backend.overlay_why, sizeof g_backend.overlay_why, why);
}
// The overlay draws frames for drawable batches; true: one wants the scene depth (the caller installs the tap, unlocked).
bool sync_locked() {
    kui::g_faces_demand.store(g_core.demand(), std::memory_order_relaxed);
    const bool depth = g_core.wants_depth();
    kui::faces_depth::wanted(depth);  // the tap works only while one does (no copy each frame for nobody)
    return depth;
}
void want_depth(bool wants) {
    if (wants) kui::faces_depth::want();
}

// The client world now (0: none), from kiln-core's session record.
uint32_t client_session() {
    const KilnApi* api = kui::g_api;
    if (!api || api->size < offsetof(KilnApi, session) + sizeof(api->session) || !api->session) return 0;
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (api->session(&s) != KILN_OK || !s.worlds[KILN_WORLD_CLIENT]) return 0;
    return s.sessions[KILN_WORLD_CLIENT];
}

// ui.world_faces (the service's row), and ui.world_faces.depth only when the service turned it off although sigdb has it
// (the layout check, a hook, a fault, the overlay off): the core reports the sigdb feature itself.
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
    const kfaces::CapRow row = kfaces::capability_row(b);
    g_caps->report(kui::g_owner, KilnStr{kRow, sizeof kRow - 1}, row.state, row.reason, KilnStr{row.text, std::strlen(row.text)});
    const kfaces::CapRow depth = kfaces::depth_row(b, ds);
    if (b.client && ds.feature && depth.state == KILN_CAP_UNAVAILABLE)
        g_caps->report(kui::g_owner, KilnStr{kDepthRow, sizeof kDepthRow - 1}, depth.state, depth.reason,
                       KilnStr{depth.text, std::strlen(depth.text)});
}
void on_overlay_changed() {
    g_cap_dirty.store(false, std::memory_order_relaxed);
    report_rows();
}

// Not `owner_retiring`: in namespace kui that name is ui.h's, which knows nothing of world faces.
void KILN_CALL faces_owner_retiring(KilnOwner owner, void*) {
    std::lock_guard lk(g_mu);
    g_gone.insert(owner);
    g_core.owner_retired(owner);
    sync_locked();
}
void KILN_CALL world_event(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_CLIENT) return;
    std::lock_guard lk(g_mu);
    g_core.world(e->session, e->event == KILN_WORLD_STARTED);
    sync_locked();
}

// ---- the GPU side (present thread, g_gpu_mu; copy_depth on the game's render thread, g_ring_mu) ---------------------

template <typename T>
T device_fn(PFN_vkGetDeviceProcAddr gdpa, VkDevice device, const char* name) {
    return reinterpret_cast<T>(gdpa(device, name));
}

#define KF_FNS(X)                                                                                                       \
    X(vkCreateImage) X(vkDestroyImage) X(vkGetImageMemoryRequirements) X(vkAllocateMemory) X(vkFreeMemory)              \
    X(vkBindImageMemory) X(vkCreateImageView) X(vkDestroyImageView) X(vkCreateBuffer) X(vkDestroyBuffer)                \
    X(vkGetBufferMemoryRequirements) X(vkBindBufferMemory) X(vkMapMemory) X(vkUnmapMemory) X(vkFlushMappedMemoryRanges) \
    X(vkCreateShaderModule) X(vkDestroyShaderModule) X(vkCreateDescriptorSetLayout) X(vkDestroyDescriptorSetLayout)     \
    X(vkCreatePipelineLayout) X(vkDestroyPipelineLayout) X(vkCreateGraphicsPipelines) X(vkCreateComputePipelines)       \
    X(vkDestroyPipeline) X(vkCreateDescriptorPool) X(vkDestroyDescriptorPool) X(vkAllocateDescriptorSets)               \
    X(vkFreeDescriptorSets) X(vkUpdateDescriptorSets) X(vkCreateSampler) X(vkDestroySampler) X(vkCmdPipelineBarrier)    \
    X(vkCmdClearColorImage) X(vkCmdBindPipeline) X(vkCmdBindDescriptorSets) X(vkCmdPushConstants) X(vkCmdDispatch)     \
    X(vkCmdBindVertexBuffers) X(vkCmdDraw) X(vkCmdSetViewport) X(vkCmdSetScissor)

struct Fns {
#define KF_FIELD(n) PFN_##n n = nullptr;
    KF_FNS(KF_FIELD)
#undef KF_FIELD
    VkPhysicalDeviceMemoryProperties memory{};
    uint32_t memory_type(uint32_t bits, VkMemoryPropertyFlags want) const {
        for (uint32_t i = 0; i < memory.memoryTypeCount; ++i)
            if ((bits & (1u << i)) && (memory.memoryTypes[i].propertyFlags & want) == want) return i;
        return UINT32_MAX;
    }
};

// An R32 float storage image (a depth copy, or the stand-in a frame without depth binds) and the faces' set for it.
struct Image {
    VkImage image = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    VkImageView view = VK_NULL_HANDLE;
    VkDescriptorSet read = VK_NULL_HANDLE;  // binding 0 of the faces' pipeline: this image, GENERAL
    uint32_t width = 0, height = 0;
};
// A depth copy: its image and the frame it holds.
struct Slot {
    Image img;
    uint32_t seq = 0;       // the tap's frame (0: never copied)
    uint64_t presents = 0;  // kiln.ui's present count when the game's executor recorded the copy
    float near_plane = 0, far_plane = 0;
    float jitter_x = 0, jitter_y = 0;
};
constexpr uint32_t kSlots = 3, kCopySets = 8;
// A batch's faces on the GPU: written once (a FaceData never changes), kept while a batch holds that FaceData.
struct Buffer {
    VkBuffer buffer = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    void* mapped = nullptr;
    VkDeviceSize capacity = 0;
    bool coherent = true;
    std::weak_ptr<const kfaces::FaceData> data;
    uint64_t last = 0;  // the overlay frame that last drew from it
};
constexpr size_t kSpareBuffers = 8;
// Objects that go once no frame uses them: after `after` presents (a game frame's copy into a depth image is submitted
// within two presents of its recording), then once the overlay frame `marker` (drawn after that) completed.
struct Retired {
    Image img;
    VkPipeline pipeline = VK_NULL_HANDLE;
    uint64_t after = 0, marker = 0;
};

struct Push {
    float r0[4], r1[4], r2[4];  // world -> camera rows; w: the batch's origin minus the camera
    float proj[4];              // sx, sy, near, occluded alpha
    float depth[4];             // the game's planes, bias, bias share of the distance
    float scale[2];             // depth copy size / swapchain size
    uint32_t flags;             // 1: tested, 2: cull back faces
    float px;                   // rings: metres a pixel of the overlay covers at 1 m
    uint32_t jitter;            // packed sub-pixel render jitter (kfaces::pack_jitter)
};
static_assert(sizeof(Push) == 100, "faces.vert / faces.frag push constants are 100 bytes");  // kiln-game-value: not a game value: Kiln's own shader push constants
struct CopyPush {
    uint32_t size[2];
};

struct Gpu {
    VkDevice device = VK_NULL_HANDLE;
    Fns fn;
    VkDescriptorSetLayout draw_dsl = VK_NULL_HANDLE, copy_dsl = VK_NULL_HANDLE;
    VkPipelineLayout draw_pl = VK_NULL_HANDLE, copy_pl = VK_NULL_HANDLE;
    VkShaderModule vert = VK_NULL_HANDLE, frag = VK_NULL_HANDLE, comp = VK_NULL_HANDLE, frag_hdr = VK_NULL_HANDLE;
    VkShaderModule ring_vert = VK_NULL_HANDLE, ring_frag = VK_NULL_HANDLE, ring_frag_hdr = VK_NULL_HANDLE;  // at the first ring
    uint32_t ring_fails = 0;  // tries to make a pipeline for rings that failed since one was made
    uint64_t ring_next = 0;   // the present from which another is tried
    VkPipeline copy_pipe = VK_NULL_HANDLE;
    std::vector<std::pair<std::pair<VkRenderPass, uint32_t>, VkPipeline>> pipes;  // per pass + output mode, kRingPipe for rings' (newest last)
    VkDescriptorPool pool = VK_NULL_HANDLE;
    VkSampler sampler = VK_NULL_HANDLE;
    Image dummy;
    // g_ring_mu: the depth copies and the copy sets
    Slot ring[kSlots];
    uint32_t ring_w = 0, ring_h = 0;
    int reading = -1;  // the slot the latest overlay frame reads (copies skip it)
    VkDescriptorSet copy_sets[kCopySets] = {};
    uint32_t copy_next = 0;
    // g_gpu_mu
    std::unordered_map<uint64_t, Buffer> buffers;  // by FaceData id
    std::vector<Buffer> spare;
    std::vector<Retired> retired;
};

std::mutex g_gpu_mu, g_ring_mu;
Gpu* g_gpu = nullptr;            // g_gpu_mu to change it, g_ring_mu too (copy_depth reads it under g_ring_mu)
std::vector<Gpu*> g_old;         // made on a device the overlay no longer draws with: they go with that device
VkDevice g_broken = VK_NULL_HANDLE;  // a device whose objects could not be made (once per device)
std::atomic<uint64_t> g_want_size{0};  // the latest tap frame's render size (w << 32 | h): the ring follows it
std::atomic<bool> g_has_retired{false};

// This frame's draws (present thread, g_gpu_mu): prepare() fills, record() draws.
struct FrameDraw {
    VkPipeline pipe = VK_NULL_HANDLE;
    VkBuffer buffer = VK_NULL_HANDLE;
    uint32_t count = 0;
    VkDescriptorSet set = VK_NULL_HANDLE;
    Push push{};
};
struct FrameState {
    std::vector<FrameDraw> draws;
    bool depth = false;  // a draw reads the depth copy
} g_frame;
krender::Camera g_last_cam{};
uint32_t g_cam_misses = 3;

void destroy_image(Gpu* g, Image& i) {
    if (i.read && g->pool) g->fn.vkFreeDescriptorSets(g->device, g->pool, 1, &i.read);
    if (i.view) g->fn.vkDestroyImageView(g->device, i.view, nullptr);
    if (i.image) g->fn.vkDestroyImage(g->device, i.image, nullptr);
    if (i.memory) g->fn.vkFreeMemory(g->device, i.memory, nullptr);
    i = Image{};
}
void destroy_buffer(Gpu* g, Buffer& b) {
    if (b.mapped) g->fn.vkUnmapMemory(g->device, b.memory);
    if (b.buffer) g->fn.vkDestroyBuffer(g->device, b.buffer, nullptr);
    if (b.memory) g->fn.vkFreeMemory(g->device, b.memory, nullptr);
    b = Buffer{};
}
// Everything made on g's device (the device is idle, or nothing of it was ever submitted).
void destroy_gpu(Gpu* g) {
    if (!g) return;
    auto& f = g->fn;
    if (f.vkDestroyImage) {
        for (auto& [id, b] : g->buffers) destroy_buffer(g, b);
        for (auto& b : g->spare) destroy_buffer(g, b);
        for (auto& r : g->retired) {
            destroy_image(g, r.img);
            if (r.pipeline) f.vkDestroyPipeline(g->device, r.pipeline, nullptr);
        }
        for (auto& s : g->ring) destroy_image(g, s.img);
        destroy_image(g, g->dummy);
        for (auto& [pass, p] : g->pipes) f.vkDestroyPipeline(g->device, p, nullptr);
        if (g->copy_pipe) f.vkDestroyPipeline(g->device, g->copy_pipe, nullptr);
        if (g->vert) f.vkDestroyShaderModule(g->device, g->vert, nullptr);
        if (g->frag) f.vkDestroyShaderModule(g->device, g->frag, nullptr);
        if (g->frag_hdr) f.vkDestroyShaderModule(g->device, g->frag_hdr, nullptr);
        if (g->comp) f.vkDestroyShaderModule(g->device, g->comp, nullptr);
        for (VkShaderModule m : {g->ring_vert, g->ring_frag, g->ring_frag_hdr})
            if (m) f.vkDestroyShaderModule(g->device, m, nullptr);
        if (g->draw_pl) f.vkDestroyPipelineLayout(g->device, g->draw_pl, nullptr);
        if (g->copy_pl) f.vkDestroyPipelineLayout(g->device, g->copy_pl, nullptr);
        if (g->draw_dsl) f.vkDestroyDescriptorSetLayout(g->device, g->draw_dsl, nullptr);
        if (g->copy_dsl) f.vkDestroyDescriptorSetLayout(g->device, g->copy_dsl, nullptr);
        if (g->pool) f.vkDestroyDescriptorPool(g->device, g->pool, nullptr);  // frees the sets left
        if (g->sampler) f.vkDestroySampler(g->device, g->sampler, nullptr);
    }
    delete g;
}

bool make_image(Gpu* g, uint32_t w, uint32_t h, Image* out) {
    auto& f = g->fn;
    Image i;
    i.width = w, i.height = h;
    VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ci.imageType = VK_IMAGE_TYPE_2D;
    ci.format = VK_FORMAT_R32_SFLOAT;
    ci.extent = {w, h, 1};
    ci.mipLevels = 1;
    ci.arrayLayers = 1;
    ci.samples = VK_SAMPLE_COUNT_1_BIT;
    ci.tiling = VK_IMAGE_TILING_OPTIMAL;
    ci.usage = VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT |
               VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
    ci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ci.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    bool ok = f.vkCreateImage(g->device, &ci, nullptr, &i.image) == VK_SUCCESS;
    if (!ok) i.image = VK_NULL_HANDLE;
    VkMemoryRequirements req{};
    uint32_t type = UINT32_MAX;
    if (ok) {
        f.vkGetImageMemoryRequirements(g->device, i.image, &req);
        type = f.memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (type == UINT32_MAX) type = f.memory_type(req.memoryTypeBits, 0);
    }
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    ai.allocationSize = req.size;
    ai.memoryTypeIndex = type;
    ok = ok && type != UINT32_MAX && f.vkAllocateMemory(g->device, &ai, nullptr, &i.memory) == VK_SUCCESS;
    if (!ok) i.memory = VK_NULL_HANDLE;
    ok = ok && f.vkBindImageMemory(g->device, i.image, i.memory, 0) == VK_SUCCESS;
    VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    vi.image = i.image;
    vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vi.format = VK_FORMAT_R32_SFLOAT;
    vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    ok = ok && f.vkCreateImageView(g->device, &vi, nullptr, &i.view) == VK_SUCCESS;
    if (!ok) i.view = VK_NULL_HANDLE;
    VkDescriptorSetAllocateInfo si{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
    si.descriptorPool = g->pool;
    si.descriptorSetCount = 1;
    si.pSetLayouts = &g->draw_dsl;
    ok = ok && f.vkAllocateDescriptorSets(g->device, &si, &i.read) == VK_SUCCESS;
    if (!ok) i.read = VK_NULL_HANDLE;
    if (ok) {
        VkDescriptorImageInfo ii{g->sampler, i.view, VK_IMAGE_LAYOUT_GENERAL};
        VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
        w.dstSet = i.read;
        w.dstBinding = 0;
        w.descriptorCount = 1;
        w.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
        w.pImageInfo = &ii;
        f.vkUpdateDescriptorSets(g->device, 1, &w, 0, nullptr);
    }
    if (!ok) {
        destroy_image(g, i);
        return false;
    }
    *out = i;
    return true;
}

VkShaderModule make_module(Gpu* g, const uint32_t* code, size_t bytes) {
    VkShaderModuleCreateInfo ci{VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO};
    ci.codeSize = bytes;
    ci.pCode = code;
    VkShaderModule m = VK_NULL_HANDLE;
    return g->fn.vkCreateShaderModule(g->device, &ci, nullptr, &m) == VK_SUCCESS ? m : VK_NULL_HANDLE;
}

// The device's objects (all but the per-pass pipelines and the depth copies). Null: a Vulkan function or object missing.
Gpu* make_gpu(const kui::faces::Frame& f, const char** why) {
    auto* g = new Gpu;
    g->device = f.device;
    auto& fn = g->fn;
#define KF_LOAD(n) fn.n = device_fn<PFN_##n>(f.gdpa, f.device, #n);
    KF_FNS(KF_LOAD)
#undef KF_LOAD
    bool ok = true;
#define KF_HAVE(n) ok = ok && fn.n != nullptr;
    KF_FNS(KF_HAVE)
#undef KF_HAVE
    const auto memory_properties = f.gipa && f.instance ? reinterpret_cast<PFN_vkGetPhysicalDeviceMemoryProperties>(
                                                              f.gipa(f.instance, "vkGetPhysicalDeviceMemoryProperties"))
                                                        : nullptr;
    if (memory_properties && f.physical) memory_properties(f.physical, &fn.memory);
    if (!ok || !fn.memory.memoryTypeCount) {
        *why = "a Vulkan function world faces need is missing on the game's device";
        g->fn = Fns{};  // nothing was made: destroy_gpu only frees the record
        destroy_gpu(g);
        return nullptr;
    }
    *why = "a Vulkan object world faces need could not be made";
    VkSamplerCreateInfo sc{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    sc.magFilter = sc.minFilter = VK_FILTER_NEAREST;
    sc.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
    sc.addressModeU = sc.addressModeV = sc.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sc.maxLod = 0.0f;
    ok = fn.vkCreateSampler(g->device, &sc, nullptr, &g->sampler) == VK_SUCCESS;
    if (!ok) g->sampler = VK_NULL_HANDLE;

    VkDescriptorSetLayoutBinding draw_b{0, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, nullptr};
    VkDescriptorSetLayoutCreateInfo dl{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    dl.bindingCount = 1;
    dl.pBindings = &draw_b;
    ok = ok && fn.vkCreateDescriptorSetLayout(g->device, &dl, nullptr, &g->draw_dsl) == VK_SUCCESS;
    if (!ok) g->draw_dsl = VK_NULL_HANDLE;
    const VkDescriptorSetLayoutBinding copy_b[2] = {
        {0, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {1, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
    };
    dl.bindingCount = 2;
    dl.pBindings = copy_b;
    ok = ok && fn.vkCreateDescriptorSetLayout(g->device, &dl, nullptr, &g->copy_dsl) == VK_SUCCESS;
    if (!ok) g->copy_dsl = VK_NULL_HANDLE;

    const VkPushConstantRange draw_push{VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(Push)};
    VkPipelineLayoutCreateInfo pl{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    pl.setLayoutCount = 1;
    pl.pSetLayouts = &g->draw_dsl;
    pl.pushConstantRangeCount = 1;
    pl.pPushConstantRanges = &draw_push;
    ok = ok && fn.vkCreatePipelineLayout(g->device, &pl, nullptr, &g->draw_pl) == VK_SUCCESS;
    if (!ok) g->draw_pl = VK_NULL_HANDLE;
    const VkPushConstantRange copy_push{VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(CopyPush)};
    pl.pSetLayouts = &g->copy_dsl;
    pl.pPushConstantRanges = &copy_push;
    ok = ok && fn.vkCreatePipelineLayout(g->device, &pl, nullptr, &g->copy_pl) == VK_SUCCESS;
    if (!ok) g->copy_pl = VK_NULL_HANDLE;

    if (ok) {
        g->vert = make_module(g, kui::faces::kFacesVertSpv, sizeof kui::faces::kFacesVertSpv);
        g->frag = make_module(g, kui::faces::kFacesFragSpv, sizeof kui::faces::kFacesFragSpv);
        g->comp = make_module(g, kui::faces::kFacesDepthSpv, sizeof kui::faces::kFacesDepthSpv);
        ok = g->vert && g->frag && g->comp;
    }
    if (ok) {
        VkComputePipelineCreateInfo cp{VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO};
        cp.stage = {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_COMPUTE_BIT, g->comp, "main", nullptr};
        cp.layout = g->copy_pl;
        ok = fn.vkCreateComputePipelines(g->device, VK_NULL_HANDLE, 1, &cp, nullptr, &g->copy_pipe) == VK_SUCCESS;
        if (!ok) g->copy_pipe = VK_NULL_HANDLE;
    }
    // sets: the copies' (8), the stand-in's, three depth copies and three more while a new size replaces them
    const VkDescriptorPoolSize sizes[2] = {{VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, kCopySets},
                                           {VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, kCopySets + 16}};
    VkDescriptorPoolCreateInfo dp{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
    dp.flags = VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT;
    dp.maxSets = 24;
    dp.poolSizeCount = 2;
    dp.pPoolSizes = sizes;
    ok = ok && fn.vkCreateDescriptorPool(g->device, &dp, nullptr, &g->pool) == VK_SUCCESS;
    if (!ok) g->pool = VK_NULL_HANDLE;
    if (ok) {
        VkDescriptorSetLayout layouts[kCopySets];
        std::fill(std::begin(layouts), std::end(layouts), g->copy_dsl);
        VkDescriptorSetAllocateInfo si{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        si.descriptorPool = g->pool;
        si.descriptorSetCount = kCopySets;
        si.pSetLayouts = layouts;
        ok = fn.vkAllocateDescriptorSets(g->device, &si, g->copy_sets) == VK_SUCCESS;
        if (!ok) std::fill(std::begin(g->copy_sets), std::end(g->copy_sets), VK_NULL_HANDLE);
    }
    ok = ok && make_image(g, 1, 1, &g->dummy);
    if (!ok) {
        destroy_gpu(g);
        return nullptr;
    }
    *why = "";
    return g;
}

constexpr uint32_t kRingPipe = 0x100;  // kiln-game-value: not a game value: Kiln's own pipeline key bit (beside the output mode: rings.vert / rings.frag)
constexpr uint32_t kRingTries = 3;     // so many failed tries in a row: the log says it, and the next ones wait
constexpr uint64_t kRingWait = 600;    // presents between two tries then (a try each frame could make the game stutter)

VkPipeline made_pipeline(const Gpu* g, VkRenderPass pass, uint32_t key_mode) {
    for (const auto& [p, pipe] : g->pipes)
        if (p == std::make_pair(pass, key_mode)) return pipe;
    return VK_NULL_HANDLE;
}

// Per overlay pass + output transfer (a color-space change may keep the same pass); old pipelines retire as before.
// Rings: the same vertex input, layout and blending with their own shaders, whose modules are made here.
VkPipeline pipeline_locked(Gpu* g, VkRenderPass pass, uint64_t presents, uint32_t output_mode, bool rings) {
    const auto key = std::make_pair(pass, output_mode | (rings ? kRingPipe : 0));
    if (const VkPipeline made = made_pipeline(g, key.first, key.second)) return made;
    VkShaderModule vert = g->vert, frag = g->frag;
    if (rings) {
        VkShaderModule& own = output_mode ? g->ring_frag_hdr : g->ring_frag;
        if (!g->ring_vert) g->ring_vert = make_module(g, kui::faces::kRingsVertSpv, sizeof kui::faces::kRingsVertSpv);
        if (!g->ring_vert) return VK_NULL_HANDLE;
        if (!own) own = output_mode ? make_module(g, kui::faces::kRingsHdrFragSpv, sizeof kui::faces::kRingsHdrFragSpv)
                                    : make_module(g, kui::faces::kRingsFragSpv, sizeof kui::faces::kRingsFragSpv);
        if (!own) return VK_NULL_HANDLE;
        vert = g->ring_vert, frag = own;
    } else if (output_mode) {
        if (!g->frag_hdr) g->frag_hdr = make_module(g, kui::color::kFacesHdrFragSpv, sizeof kui::color::kFacesHdrFragSpv);
        if (!g->frag_hdr) return VK_NULL_HANDLE;
        frag = g->frag_hdr;
    }
    const VkSpecializationMapEntry entry{0, 0, sizeof output_mode};
    const VkSpecializationInfo spec{1, &entry, sizeof output_mode, &output_mode};
    const VkPipelineShaderStageCreateInfo stages[2] = {
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_VERTEX_BIT, vert, "main", nullptr},
        {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_FRAGMENT_BIT, frag, "main",
         output_mode ? &spec : nullptr},
    };
    const VkVertexInputBindingDescription binding{0, sizeof(KilnRenderFace), VK_VERTEX_INPUT_RATE_INSTANCE};
    const VkVertexInputAttributeDescription attrs[4] = {
        {0, 0, VK_FORMAT_R32G32B32_SFLOAT, offsetof(KilnRenderFace, corner)},
        {1, 0, VK_FORMAT_R32G32B32_SFLOAT, offsetof(KilnRenderFace, edge_u)},
        {2, 0, VK_FORMAT_R32G32B32_SFLOAT, offsetof(KilnRenderFace, edge_v)},
        {3, 0, VK_FORMAT_R32_UINT, offsetof(KilnRenderFace, rgba)},
    };
    VkPipelineVertexInputStateCreateInfo vi{VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    vi.vertexBindingDescriptionCount = 1;
    vi.pVertexBindingDescriptions = &binding;
    vi.vertexAttributeDescriptionCount = 4;
    vi.pVertexAttributeDescriptions = attrs;
    VkPipelineInputAssemblyStateCreateInfo ia{VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO};
    ia.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    VkPipelineViewportStateCreateInfo vp{VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO};
    vp.viewportCount = 1;
    vp.scissorCount = 1;
    VkPipelineRasterizationStateCreateInfo rs{VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
    rs.polygonMode = VK_POLYGON_MODE_FILL;
    rs.cullMode = VK_CULL_MODE_NONE;  // back faces are culled in the vertex shader (CULL_BACK), by the face's own normal
    rs.frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE;
    rs.lineWidth = 1.0f;
    VkPipelineMultisampleStateCreateInfo ms{VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO};
    ms.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;
    VkPipelineColorBlendAttachmentState blend{};
    blend.blendEnable = VK_TRUE;  // as ImGui's backend blends (the overlay's colours)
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
    ci.layout = g->draw_pl;
    ci.renderPass = pass;
    ci.subpass = 0;
    VkPipeline pipe = VK_NULL_HANDLE;
    if (g->fn.vkCreateGraphicsPipelines(g->device, VK_NULL_HANDLE, 1, &ci, nullptr, &pipe) != VK_SUCCESS) return VK_NULL_HANDLE;
    if (g->pipes.size() >= 4) {  // an older pass's pipeline goes once the frames that drew with it completed
        Retired r;
        r.pipeline = g->pipes.front().second;
        r.after = presents;
        g->retired.push_back(r);
        g->pipes.erase(g->pipes.begin());
    }
    g->pipes.emplace_back(key, pipe);
    return pipe;
}

// The rings' pipeline, or null where it cannot be made now: the faces go on without it. One made before (another output
// mode, another pass) is used whatever failed since, and a shortage of memory that passes ends the failure.
VkPipeline ring_pipeline_locked(Gpu* g, VkRenderPass pass, uint64_t presents, uint32_t output_mode) {
    if (presents < g->ring_next) return made_pipeline(g, pass, output_mode | kRingPipe);
    const VkPipeline pipe = pipeline_locked(g, pass, presents, output_mode, true);
    if (pipe) {
        g->ring_fails = 0;
        return pipe;
    }
    if (++g->ring_fails == kRingTries)
        kui::logf(KILN_LOG_WARN, "render: world faces: the rings' shaders or pipeline could not be made on the game's device: no rings are drawn (tried again now and then)");
    if (g->ring_fails >= kRingTries) g->ring_next = presents + kRingWait;
    return VK_NULL_HANDLE;
}

// A batch's faces in a host-visible buffer (written once; a spare one of a fitting size is used again).
Buffer* buffer_locked(Gpu* g, const std::shared_ptr<const kfaces::FaceData>& data, uint32_t count, uint64_t serial) {
    if (auto it = g->buffers.find(data->id); it != g->buffers.end()) {
        it->second.last = serial;
        return &it->second;
    }
    auto& f = g->fn;
    const VkDeviceSize need = VkDeviceSize{sizeof(KilnRenderFace)} * data->faces.size();
    if (!need || count == 0) return nullptr;
    Buffer b;
    auto fit = g->spare.end();
    for (auto it = g->spare.begin(); it != g->spare.end(); ++it)
        if (it->capacity >= need && it->capacity <= need * 4 && (fit == g->spare.end() || it->capacity < fit->capacity)) fit = it;
    if (fit != g->spare.end()) {
        b = *fit;
        g->spare.erase(fit);
    } else {
        VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
        bi.size = need;
        bi.usage = VK_BUFFER_USAGE_VERTEX_BUFFER_BIT;
        bi.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        if (f.vkCreateBuffer(g->device, &bi, nullptr, &b.buffer) != VK_SUCCESS) return nullptr;
        VkMemoryRequirements req{};
        f.vkGetBufferMemoryRequirements(g->device, b.buffer, &req);
        constexpr VkMemoryPropertyFlags visible = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT, coherent = VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
        uint32_t type = f.memory_type(req.memoryTypeBits, visible | coherent | VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (type == UINT32_MAX) type = f.memory_type(req.memoryTypeBits, visible | coherent);
        if (type == UINT32_MAX) type = f.memory_type(req.memoryTypeBits, visible);
        VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        ai.allocationSize = req.size;
        ai.memoryTypeIndex = type;
        if (type == UINT32_MAX || f.vkAllocateMemory(g->device, &ai, nullptr, &b.memory) != VK_SUCCESS) {
            b.memory = VK_NULL_HANDLE;
            destroy_buffer(g, b);
            return nullptr;
        }
        if (f.vkBindBufferMemory(g->device, b.buffer, b.memory, 0) != VK_SUCCESS ||
            f.vkMapMemory(g->device, b.memory, 0, VK_WHOLE_SIZE, 0, &b.mapped) != VK_SUCCESS) {
            b.mapped = nullptr;
            destroy_buffer(g, b);
            return nullptr;
        }
        b.capacity = need;
        b.coherent = (f.memory.memoryTypes[type].propertyFlags & coherent) != 0;
    }
    std::memcpy(b.mapped, data->faces.data(), static_cast<size_t>(need));
    if (!b.coherent) {
        VkMappedMemoryRange range{VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE};
        range.memory = b.memory;
        range.size = VK_WHOLE_SIZE;
        f.vkFlushMappedMemoryRanges(g->device, 1, &range);
    }
    b.data = data;
    b.last = serial;
    return &(g->buffers[data->id] = b);
}

// Buffers whose faces no batch holds and retired objects go once no frame in flight uses them.
void collect_locked(Gpu* g) {
    for (auto it = g->buffers.begin(); it != g->buffers.end();) {
        if (!it->second.data.expired() || !kui::vk::use_done(it->second.last)) {
            ++it;
            continue;
        }
        Buffer b = it->second;
        b.data.reset();
        if (g->spare.size() < kSpareBuffers) g->spare.push_back(b);
        else destroy_buffer(g, b);
        it = g->buffers.erase(it);
    }
    std::erase_if(g->retired, [&](Retired& r) {
        if (!r.marker || !kui::vk::use_done(r.marker)) return false;
        destroy_image(g, r.img);
        if (r.pipeline) g->fn.vkDestroyPipeline(g->device, r.pipeline, nullptr);
        return true;
    });
    g_has_retired.store(!g->retired.empty() || !g->buffers.empty(), std::memory_order_relaxed);
}

// The depth copies follow the game's render size (the tap says it): new images, the old ones retired.
void follow_size_locked(Gpu* g, uint64_t presents) {
    const uint64_t want = g_want_size.load(std::memory_order_relaxed);
    const uint32_t w = static_cast<uint32_t>(want >> 32), h = static_cast<uint32_t>(want & 0xFFFFFFFFu);
    {
        std::lock_guard rl(g_ring_mu);
        if (!w || !h || (g->ring_w == w && g->ring_h == h)) return;
    }
    Slot fresh[kSlots];
    for (auto& s : fresh) {
        if (make_image(g, w, h, &s.img)) continue;
        for (auto& t : fresh) destroy_image(g, t.img);
        static uint32_t said = 0;
        if (said++ < 4) kui::logf(KILN_LOG_WARN, "render: world faces: the %ux%u depth images could not be made: faces draw without the scene depth", w, h);
        return;
    }
    std::lock_guard rl(g_ring_mu);
    for (uint32_t i = 0; i < kSlots; ++i) {
        if (g->ring[i].img.image) {
            Retired r;
            r.img = g->ring[i].img;
            r.after = presents + 3;
            g->retired.push_back(r);
        }
        g->ring[i] = fresh[i];
    }
    g->ring_w = w, g->ring_h = h;
    g->reading = -1;
    g_has_retired.store(true, std::memory_order_relaxed);
}

// The depth copy this frame reads: the newest recorded before this present began, from the last two frames.
struct Pick {
    bool ok = false;
    VkImage image = VK_NULL_HANDLE;
    uint64_t presents = 0;
    VkDescriptorSet set = VK_NULL_HANDLE;
    float near_plane = 0, far_plane = 0, w = 0, h = 0;
    float jitter_x = 0, jitter_y = 0;
};
Pick pick_locked(Gpu* g, uint64_t presents) {
    std::lock_guard rl(g_ring_mu);
    int best = -1;
    for (int i = 0; i < static_cast<int>(kSlots); ++i) {
        const Slot& s = g->ring[i];
        if (!s.seq || s.presents >= presents || s.presents + 2 < presents) continue;
        if (best < 0 || s.presents > g->ring[best].presents ||
            (s.presents == g->ring[best].presents && static_cast<int32_t>(s.seq - g->ring[best].seq) > 0))
            best = i;
    }
    g->reading = best;
    Pick p;
    if (best < 0) return p;
    const Slot& s = g->ring[best];
    p.ok = true;
    p.set = s.img.read;
    p.image = s.img.image;
    p.presents = s.presents;
    p.near_plane = s.near_plane, p.far_plane = s.far_plane;
    p.w = static_cast<float>(s.img.width), p.h = static_cast<float>(s.img.height);
    p.jitter_x = s.jitter_x, p.jitter_y = s.jitter_y;
    return p;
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

Push push_of(const krender::Camera& cam, const kui::faces::Frame& f, const kfaces::Draw& d, const Pick& pick) {
    const kfaces::View v = kfaces::view_of(cam, static_cast<float>(f.extent.width), static_cast<float>(f.extent.height), d.opt.origin);
    Push p{};
    float* rows[3] = {p.r0, p.r1, p.r2};
    for (int i = 0; i < 3; ++i) {
        for (int j = 0; j < 3; ++j) rows[i][j] = v.row[i][j];
        rows[i][3] = v.rel[i];
    }
    p.proj[0] = v.sx, p.proj[1] = v.sy, p.proj[2] = v.near_plane, p.proj[3] = d.opt.occluded_alpha;
    p.depth[0] = pick.near_plane, p.depth[1] = pick.far_plane, p.depth[2] = d.opt.depth_bias, p.depth[3] = d.opt.depth_bias_rel;
    p.scale[0] = f.extent.width ? pick.w / static_cast<float>(f.extent.width) : 1.0f;
    p.scale[1] = f.extent.height ? pick.h / static_cast<float>(f.extent.height) : 1.0f;
    p.px = f.extent.height ? 2.0f / (v.sy * static_cast<float>(f.extent.height)) : 0.0f;
    p.flags = (d.test ? 1u : 0u) | ((d.opt.flags & KILN_RENDER_FACES_CULL_BACK) ? 2u : 0u);
    p.jitter = d.test ? kfaces::pack_jitter(pick.jitter_x, pick.jitter_y) : 0u;
    return p;
}

// The overlay's device's objects (made at its first frame with faces); null: they could not be made on it.
Gpu* gpu_locked(const kui::faces::Frame& f) {
    if (g_gpu && g_gpu->device == f.device) return g_gpu;
    if (g_broken == f.device) return nullptr;
    if (!f.device || !f.gdpa) return nullptr;
    const char* why = "";
    Gpu* g = make_gpu(f, &why);
    if (!g) {
        g_broken = f.device;
        kui::logf(KILN_LOG_ERROR, "render: world faces: %s: no faces are drawn on this device", why);
        return nullptr;
    }
    std::lock_guard rl(g_ring_mu);
    if (g_gpu) g_old.push_back(g_gpu);  // the game draws with another device now: the old one's objects go with it
    g_gpu = g;
    return g;
}

}  // namespace

namespace kui {
std::atomic<uint32_t> g_faces_demand{0};
}

namespace kui::faces {

// ---- kiln.render v7 (any thread) ----

KilnResult KILN_CALL create(KilnOwner owner, const KilnRenderFaceBatch* batch, const KilnRenderFace* faces, uint32_t count, KilnHandle* out) {
    if (out) *out = 0;
    if (!out || !batch) return KILN_ERR_INVALID_ARGUMENT;
    kfaces::Options o;
    if (const KilnResult rc = kfaces::read_options(batch, &o); rc != KILN_OK) return rc;
    if (!kfaces::valid_records(faces, count, o.rings())) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t session = client_session();
    KilnResult rc;
    bool depth;
    {
        std::lock_guard lk(g_mu);
        if (g_gone.count(owner)) return KILN_ERR_REVOKED;
        refresh_overlay_locked();
        rc = g_core.create(kui::next_handle(), owner, o, faces, count, session, g_backend, out);
        depth = sync_locked();
    }
    want_depth(depth);
    return rc;
}
KilnResult KILN_CALL set(KilnHandle batch, const KilnRenderFace* faces, uint32_t count) {
    KilnResult rc;
    bool depth;
    {
        std::lock_guard lk(g_mu);
        rc = g_core.set_faces(batch, faces, count);
        depth = sync_locked();
    }
    want_depth(depth);
    return rc;
}
KilnResult KILN_CALL options(KilnHandle batch, const KilnRenderFaceBatch* opts) {
    kfaces::Options o;
    if (!opts) return KILN_ERR_INVALID_ARGUMENT;
    if (const KilnResult rc = kfaces::read_options(opts, &o); rc != KILN_OK) return rc;
    KilnResult rc;
    bool depth;
    {
        std::lock_guard lk(g_mu);
        rc = g_core.set_options(batch, o);
        depth = sync_locked();
    }
    want_depth(depth);
    return rc;
}
KilnResult KILN_CALL info(KilnHandle batch, KilnRenderFaceInfo* out) {
    std::lock_guard lk(g_mu);
    return g_core.info(batch, out);
}
KilnResult KILN_CALL release(KilnHandle batch) {
    std::lock_guard lk(g_mu);
    const KilnResult rc = g_core.release(batch);
    sync_locked();
    return rc;
}
KilnResult KILN_CALL clear(KilnOwner owner) {
    std::lock_guard lk(g_mu);
    g_core.clear(owner);
    sync_locked();
    return KILN_OK;
}
KilnResult KILN_CALL status(KilnRenderFacesStatus* out) {
    if (!out || out->size < sizeof(KilnRenderFacesStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const kfaces::DepthState ds = kui::faces_depth::state();
    char skip[128];
    kui::faces_depth::last_skip(skip);
    std::lock_guard lk(g_mu);
    refresh_overlay_locked();
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    const kfaces::CapRow row = kfaces::capability_row(g_backend), depth = kfaces::depth_row(g_backend, ds);
    out->available = row.state == KILN_CAP_AVAILABLE;
    out->depth = depth.state == KILN_CAP_AVAILABLE;
    out->depth_live = g_last_depth.load(std::memory_order_relaxed);
    const kfaces::Counts c = g_core.counts();
    out->batches = c.batches;
    out->faces = static_cast<uint32_t>(c.faces);
    out->drawn = g_last_drawn.load(std::memory_order_relaxed);
    out->budget = kfaces::kFrameFaces;
    out->depth_width = g_depth_w.load(std::memory_order_relaxed);
    out->depth_height = g_depth_h.load(std::memory_order_relaxed);
    out->depth_frames = g_depth_copies.load(std::memory_order_relaxed);
    out->frames = g_drew_frames.load(std::memory_order_relaxed);
    if (!out->available) copy_text(out->detail, sizeof out->detail, row.text);
    if (!out->depth) copy_text(out->depth_detail, sizeof out->depth_detail, depth.text);
    else if (!out->depth_live) copy_text(out->depth_detail, sizeof out->depth_detail, *skip ? skip : g_depth_why);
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
        hooks->subscribe_owner_retiring(owner, &faces_owner_retiring, nullptr, &h);
    if (api->size >= offsetof(KilnApi, subscribe_world) + sizeof(api->subscribe_world) && api->subscribe_world)
        api->subscribe_world(owner, &world_event, nullptr, &h);
    bool client;
    {
        std::lock_guard lk(g_mu);
        client = g_backend.client;
    }
    if (client) kui::faces_depth::start(api, owner);  // reads sigdb's names and checks them; nothing is hooked yet
    kui::vk::set_overlay_listener(&on_overlay_changed);
    report_rows();
}

// ---- the overlay's frame (present thread, vk.cpp's g_mu held) ----

bool due() { return kui::g_faces_demand.load(std::memory_order_relaxed) > 0; }

bool prepare(const Frame& f) {
    // the camera: the latest one, or the one before for up to two frames the camera's lock was busy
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
    g_frame.draws.clear();
    g_frame.depth = false;
    Gpu* g = gpu_locked(f);
    Pick pick;
    if (g) {
        follow_size_locked(g, f.presents);
        pick = pick_locked(g, f.presents);
    }
    kfaces::FrameIn in;
    in.camera = camera;
    in.cam = cam;
    in.width = static_cast<float>(f.extent.width);
    in.height = static_cast<float>(f.extent.height);
    in.depth = pick.ok;
    kfaces::Plan plan;
    {
        std::lock_guard lk(g_mu);
        plan = g_core.plan(in);
    }
    std::vector<KilnHandle> failed;
    uint32_t drawn = 0;
    // one pipeline for the frame's faces and one for its rings, each made (or missed) once
    const auto any = [&](bool rings) {
        return g && std::any_of(plan.draws.begin(), plan.draws.end(), [&](const kfaces::Draw& d) { return d.opt.rings() == rings; });
    };
    const VkPipeline face_pipe = any(false) ? pipeline_locked(g, f.pass, f.presents, f.output_mode, false) : VK_NULL_HANDLE;
    const VkPipeline ring_pipe = any(true) ? ring_pipeline_locked(g, f.pass, f.presents, f.output_mode) : VK_NULL_HANDLE;
    for (const kfaces::Draw& d : plan.draws) {
        const VkPipeline pipe = d.opt.rings() ? ring_pipe : face_pipe;
        Buffer* b = pipe ? buffer_locked(g, d.data, d.count, f.serial) : nullptr;
        if (!b) {
            failed.push_back(d.handle);
            continue;
        }
        FrameDraw fd;
        fd.pipe = pipe;
        fd.buffer = b->buffer;
        fd.count = d.count;
        fd.set = d.test ? pick.set : g->dummy.read;
        fd.push = push_of(cam, f, d, pick);
        g_frame.draws.push_back(fd);
        g_frame.depth = g_frame.depth || d.test;
        drawn += d.count;
    }
    if (g) {
        for (Retired& r : g->retired)  // retired objects past their presents: they go once this frame completed
            if (!r.marker && f.presents >= r.after) r.marker = f.serial;
        if (!g_frame.draws.empty()) {
            // the stand-in (sampled by untested draws' sets): GENERAL and cleared, each frame (a 1x1 image)
            image_barrier(g->fn, f.commands, g->dummy.image, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL,
                          VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT);
            const VkClearColorValue zero{};
            const VkImageSubresourceRange all{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            g->fn.vkCmdClearColorImage(f.commands, g->dummy.image, VK_IMAGE_LAYOUT_GENERAL, &zero, 1, &all);
            // the game's copy (earlier on the queue, or behind the present's semaphores, whose wait covers the fragment
            // stage then: vk.cpp) and the stand-in's clear -> the faces' fragment shader reads
            VkMemoryBarrier mb{VK_STRUCTURE_TYPE_MEMORY_BARRIER};
            mb.srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT;
            mb.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
            g->fn.vkCmdPipelineBarrier(f.commands, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 1, &mb,
                                       0, nullptr, 0, nullptr);
        }
        collect_locked(g);
    }
    char no_depth[128] = "";
    if (!pick.ok) {
        char skip[128];
        kui::faces_depth::last_skip(skip);
        kfaces::no_depth_why(g != nullptr, kui::faces_depth::state(), skip, no_depth);
    }
    {
        std::lock_guard lk(g_mu);
        g_core.drawn(plan, f.presents, failed, no_depth);
        copy_text(g_depth_why, sizeof g_depth_why, no_depth);
    }
    g_last_drawn.store(drawn, std::memory_order_relaxed);
    g_last_depth.store(pick.ok, std::memory_order_relaxed);
    static bool logged = false;
    if (!g_frame.draws.empty() && !logged) {
        logged = true;
        kui::logf(KILN_LOG_INFO, "render: world faces: first faces drawn (%u faces in %zu batches, the scene depth %s)", drawn,
                  g_frame.draws.size(), pick.ok ? "in" : "not in yet");
    }
    return !g_frame.draws.empty();
}

bool samples_depth() {
    std::lock_guard gl(g_gpu_mu);
    return g_frame.depth;
}

bool surface_depth(const Frame& f, SurfaceDepth* out) {
    std::lock_guard gl(g_gpu_mu);
    Gpu* g = gpu_locked(f);
    if (!g || !out) return false;
    follow_size_locked(g, f.presents);
    const Pick pick = pick_locked(g, f.presents);  // the same pick as prepare's in this frame (copies of it are not eligible)
    for (Retired& r : g->retired)  // as prepare: retired objects past their presents go once this frame completed
        if (!r.marker && f.presents >= r.after) r.marker = f.serial;
    if (!pick.ok) return false;
    out->set = pick.set;
    out->image = pick.image;
    out->presents = pick.presents;
    out->near_plane = pick.near_plane, out->far_plane = pick.far_plane;
    out->w = pick.w, out->h = pick.h;
    out->jitter_x = pick.jitter_x, out->jitter_y = pick.jitter_y;
    return true;
}

void record(VkCommandBuffer cb, VkRenderPass, VkExtent2D extent) {
    std::lock_guard gl(g_gpu_mu);
    Gpu* g = g_gpu;
    if (!g || g_frame.draws.empty()) return;
    auto& f = g->fn;
    const VkViewport vp{0.0f, 0.0f, static_cast<float>(extent.width), static_cast<float>(extent.height), 0.0f, 1.0f};
    const VkRect2D sc{{0, 0}, extent};
    f.vkCmdSetViewport(cb, 0, 1, &vp);
    f.vkCmdSetScissor(cb, 0, 1, &sc);
    VkPipeline bound = VK_NULL_HANDLE;
    for (const FrameDraw& d : g_frame.draws) {
        if (d.pipe != bound) f.vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, bound = d.pipe);
        f.vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, g->draw_pl, 0, 1, &d.set, 0, nullptr);
        f.vkCmdPushConstants(cb, g->draw_pl, VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(Push), &d.push);
        const VkDeviceSize offset = 0;
        f.vkCmdBindVertexBuffers(cb, 0, 1, &d.buffer, &offset);
        f.vkCmdDraw(cb, 6, d.count, 0, 0);
    }
    g_drew_frames.fetch_add(1, std::memory_order_relaxed);
}

void after_present() {
    if (g_has_retired.load(std::memory_order_relaxed)) {
        std::lock_guard gl(g_gpu_mu);
        if (g_gpu) collect_locked(g_gpu);
    }
    if (g_cap_dirty.exchange(false, std::memory_order_acq_rel)) report_rows();
}

void device_gone(VkDevice device) {
    std::lock_guard gl(g_gpu_mu);
    Gpu* gone = nullptr;
    {
        std::lock_guard rl(g_ring_mu);
        if (g_gpu && g_gpu->device == device) {
            gone = g_gpu;
            g_gpu = nullptr;
            g_frame = FrameState{};
        }
    }
    destroy_gpu(gone);  // the device is idle: what was made on it goes now
    std::erase_if(g_old, [&](Gpu* g) {
        if (g->device != device) return false;
        destroy_gpu(g);
        return true;
    });
    if (g_broken == device) g_broken = VK_NULL_HANDLE;
    g_has_retired.store(false, std::memory_order_relaxed);
}

// ---- the game's render thread, inside its command executor (faces_depth.cpp) ----

bool copy_depth(VkCommandBuffer cb, VkImageView game_view, const kfaces::DepthFrame& frame, uint32_t seq) {
    auto work = vkwork::gate.enter(); // this entry runs independently of the present hook's failure checks
    if (!work) return false;
    g_want_size.store((uint64_t{frame.render_w} << 32) | frame.render_h, std::memory_order_relaxed);
    std::lock_guard rl(g_ring_mu);
    Gpu* g = g_gpu;
    if (!g || !cb || !game_view) return false;
    if (g->ring_w != frame.render_w || g->ring_h != frame.render_h) return false;  // made at the next overlay frame
    // the oldest copy, never the one the overlay reads now
    int slot = -1;
    for (int i = 0; i < static_cast<int>(kSlots); ++i) {
        if (i == g->reading || !g->ring[i].img.image) continue;
        if (slot < 0 || g->ring[i].presents < g->ring[slot].presents ||
            (g->ring[i].presents == g->ring[slot].presents && static_cast<int32_t>(g->ring[i].seq - g->ring[slot].seq) < 0))
            slot = i;
    }
    if (slot < 0) return false;
    Slot& s = g->ring[slot];
    auto& f = g->fn;
    const VkDescriptorSet set = g->copy_sets[g->copy_next++ % kCopySets];
    const VkDescriptorImageInfo src{g->sampler, game_view, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
    const VkDescriptorImageInfo dst{VK_NULL_HANDLE, s.img.view, VK_IMAGE_LAYOUT_GENERAL};
    VkWriteDescriptorSet w[2] = {{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET}, {VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET}};
    w[0].dstSet = w[1].dstSet = set;
    w[0].dstBinding = 0;
    w[0].descriptorCount = 1;
    w[0].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    w[0].pImageInfo = &src;
    w[1].dstBinding = 1;
    w[1].descriptorCount = 1;
    w[1].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
    w[1].pImageInfo = &dst;
    f.vkUpdateDescriptorSets(g->device, 2, w, 0, nullptr);
    // earlier reads of the slot (the overlay's faces, earlier on the queue) -> this copy writes it (contents discarded)
    image_barrier(f, cb, s.img.image, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL,
                  VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT, 0,
                  VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_SHADER_WRITE_BIT);
    f.vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_COMPUTE, g->copy_pipe);
    f.vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_COMPUTE, g->copy_pl, 0, 1, &set, 0, nullptr);
    const CopyPush push{{frame.render_w, frame.render_h}};
    f.vkCmdPushConstants(cb, g->copy_pl, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof push, &push);
    f.vkCmdDispatch(cb, (frame.render_w + 7) / 8, (frame.render_h + 7) / 8, 1);
    // this copy -> the overlay's fragment shader (a later submission on the queue)
    image_barrier(f, cb, s.img.image, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_GENERAL, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                  VK_ACCESS_SHADER_WRITE_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT);
    s.seq = seq;
    s.presents = kui::vk_presents();
    s.near_plane = frame.near_plane;
    s.far_plane = frame.far_plane;
    s.jitter_x = frame.jitter_x;
    s.jitter_y = frame.jitter_y;
    g_depth_copies.fetch_add(1, std::memory_order_relaxed);
    g_depth_w.store(frame.render_w, std::memory_order_relaxed);
    g_depth_h.store(frame.render_h, std::memory_order_relaxed);
    return true;
}

void depth_changed() { g_cap_dirty.store(true, std::memory_order_relaxed); }

}  // namespace kui::faces
