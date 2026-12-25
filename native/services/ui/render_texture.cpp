// SPDX-License-Identifier: MIT
// kiln.render v6's render textures and frame capture (0.2.0-dev.32.14). The core (render_texture_core.h) keeps the records,
// limits and schedule; this file owns their Vulkan images on the overlay's device and records each frame's captures into
// the overlay's own command buffer (vk.cpp draw(), before its render pass): the swapchain image presented goes to
// TRANSFER_SRC, a blit stretches the asked part of it into the texture's image, an optional copy puts the pixels in a
// host-visible buffer, and both images go back (texture: SHADER_READ_ONLY for kiln.ui's image draws; swapchain:
// PRESENT_SRC for the overlay's render pass). The submit waits for the game's semaphores at TRANSFER as well (vk.cpp).
// Nothing of the game is read, called or hooked: only Kiln's present hook and Vulkan on the game's device.
// Drawing: a texture's kiln.ui image record (style.cpp, no pixels of its own) samples it through the overlay's external
// textures (vk_external.h, uncounted: the image record is its budget) once a capture of the picture format in use is in.
// Locks: vk.cpp's g_mu (draw, device going) -> g_rt_mu -> style.cpp's g_img_mu (image records) and the external
// registry's leaf lock. style.cpp's draws let go of g_img_mu before texture_sample takes g_rt_mu. texture_read converts
// the pixels without g_rt_mu (a large or HDR picture takes long, and the present thread takes g_rt_mu every frame): the
// buffer's readers count keeps it alive and keeps new copies out of it meanwhile.
// World captures (0.2.0-dev.33.x, KILN_RENDER_CAPTURE_WORLD): the picture before the game's HUD comes from the scene
// colour its upscaler pass reads, through the scene tap (faces_depth.cpp: links on the game's upscaler pass and render
// command executor). The tap calls record_world on the game's render thread inside its executor, with the game's
// command buffer: a compute pass (shaders/scene_capture.comp) samples the colour into the one of the texture's two RGBA8
// images no overlay frame in flight samples. The overlay frame of a later present publishes it (frame_end): that frame
// waited for the game's present, so the copy ran before it. All Vulkan objects are made on the present thread (frame_begin);
// the render thread only updates the copy's descriptor set and records commands, under g_rt_mu.
// Scene surfaces (scene_surface.cpp) sample a texture through surface_source: the overlay's external texture set of the
// image shown, its use marked in the overlay's external registry like an ImGui draw's, so its retirement waits for that
// frame too.
// Credit: the snapshot this serves (a picture of the frame taken while something hides it, shown on a plane in the world)
// follows GreeneyeDS' Town Portals (MIT, town-portals-enshrouded); see docs/kiln/services/render-textures.md.
#include "render_texture_vk.h"

#include <atomic>
#include <condition_variable>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "render_texture_core.h"
#include "overlay_color.h"
#include "shaders/scene_spv.h"
#include "backends/imgui_impl_vulkan.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "faces.h"
#include "ui.h"
#include "vk_external.h"
#include "vk_work_gate.h"

namespace {

using kui::now_ms;

template <typename T>
T device_fn(PFN_vkGetDeviceProcAddr gdpa, VkDevice device, const char* name) {
    return reinterpret_cast<T>(gdpa(device, name));
}
template <typename T>
T instance_fn(PFN_vkGetInstanceProcAddr gipa, VkInstance instance, const char* name) {
    return reinterpret_cast<T>(gipa(instance, name));
}

// The Vulkan calls render textures make on one device (loaded once from the game device's real vkGetDeviceProcAddr).
#define KRT_FNS(X)                                                                                                        \
    X(vkCreateImage) X(vkDestroyImage) X(vkGetImageMemoryRequirements) X(vkAllocateMemory) X(vkFreeMemory)               \
    X(vkBindImageMemory) X(vkCreateBuffer) X(vkDestroyBuffer) X(vkGetBufferMemoryRequirements) X(vkBindBufferMemory)     \
    X(vkMapMemory) X(vkUnmapMemory) X(vkInvalidateMappedMemoryRanges) X(vkFlushMappedMemoryRanges) X(vkCmdPipelineBarrier) X(vkCmdBlitImage) \
    X(vkCmdCopyImageToBuffer) X(vkCmdCopyBufferToImage) X(vkCreateImageView) X(vkDestroyImageView) X(vkCreateShaderModule) X(vkDestroyShaderModule) \
    X(vkCreateDescriptorSetLayout) X(vkDestroyDescriptorSetLayout) X(vkCreatePipelineLayout) X(vkDestroyPipelineLayout)  \
    X(vkCreateComputePipelines) X(vkDestroyPipeline) X(vkCreateDescriptorPool) X(vkDestroyDescriptorPool)                \
    X(vkAllocateDescriptorSets) X(vkFreeDescriptorSets) X(vkUpdateDescriptorSets) X(vkCreateSampler) X(vkDestroySampler) \
    X(vkCmdBindPipeline) X(vkCmdBindDescriptorSets) X(vkCmdPushConstants) X(vkCmdDispatch)
struct Fns {
#define KRT_FN(n) PFN_##n n = nullptr;
    KRT_FNS(KRT_FN)
#undef KRT_FN
    PFN_vkGetPhysicalDeviceFormatProperties format_properties = nullptr;
    VkPhysicalDeviceMemoryProperties memory{};
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    std::unordered_map<uint32_t, VkFormatFeatureFlags> features;  // optimal-tiling features per format
    bool ok = false;

    VkFormatFeatureFlags features_of(VkFormat format) {
        auto it = features.find(static_cast<uint32_t>(format));
        if (it != features.end()) return it->second;
        VkFormatProperties p{};
        if (format_properties) format_properties(physical, format, &p);
        features[static_cast<uint32_t>(format)] = p.optimalTilingFeatures;
        return p.optimalTilingFeatures;
    }
    uint32_t memory_type(uint32_t bits, VkMemoryPropertyFlags want) const {
        for (uint32_t i = 0; i < memory.memoryTypeCount; ++i)
            if ((bits & (1u << i)) && (memory.memoryTypes[i].propertyFlags & want) == want) return i;
        return UINT32_MAX;
    }
};

// A texture's GPU side: its image (the swapchain's format) and, once read-back was asked, a mapped buffer.
struct Gpu {
    VkDevice device = VK_NULL_HANDLE;
    Fns* fn = nullptr;
    VkImage image = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    VkFormat format = VK_FORMAT_UNDEFINED;
    VkColorSpaceKHR colorspace = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
    uint32_t width = 0, height = 0;
    VkImageLayout layout = VK_IMAGE_LAYOUT_UNDEFINED;  // as the last submitted frame left it
    uint64_t recorded = 0;                             // a frame recorded a capture into it, not ended yet
    VkBuffer buffer = VK_NULL_HANDLE;
    VkDeviceMemory buffer_memory = VK_NULL_HANDLE;
    void* mapped = nullptr;
    bool coherent = true;
    VkDeviceSize buffer_bytes = 0;
    uint64_t buffer_write = 0;  // the frame that last copied pixels into the buffer
    uint64_t buffer_before = 0; // the one before it (back when that frame is not submitted)
    uint32_t readers = 0;       // texture_read calls converting the buffer now (g_rt_mu released): never freed or written
    uint64_t ext = 0;           // its overlay external texture (0: not registered)
    uint64_t last = 0;          // the last overlay frame that wrote it (destroyed once that frame is done)
    uint64_t bytes = 0;
    // ---- a world texture (0.2.0-dev.33.x): two RGBA8 images taking turns, written by the game's frame ----
    bool world = false;
    struct Slot {
        VkImage image = VK_NULL_HANDLE;
        VkDeviceMemory memory = VK_NULL_HANDLE;
        VkImageView view = VK_NULL_HANDLE;  // storage, the copy's (the overlay samples it through its external set)
        VkDescriptorSet set = VK_NULL_HANDLE;  // the copy's set: the game's colour and this image
        uint64_t ext = 0;      // its overlay external texture (registered once written)
        uint64_t guard = 0;    // the overlay frame that published its last copy (that copy ran before it)
        bool written = false;  // a copy into it was published at least once
    } slots[2];
    int shown = -1;            // the slot the overlay samples (published)
    int writing = -1;          // the slot a copy recorded in the game's frame went into, not published yet
    uint64_t copy_presents = 0;   // kiln.ui's present count when that copy was recorded
    uint64_t copy_guard = 0;      // retired with a copy in flight: the overlay frame after it (done: the copy is too)
    VkDescriptorPool pool = VK_NULL_HANDLE;  // the device's world pool the slots' sets came from
    // the presented-picture record a world record replaced: its picture shows (and reads back) until the first world copy
    // is published, and comes back as the texture's record when the world capture is refused or stopped before one
    Gpu* held = nullptr;
    // ---- a pixel texture's upload (1.0, #440): its RGBA8 image(s) with the mod's own pixels. Two slots take turns
    // like a world texture's, so an upload never writes the image an overlay frame in flight samples; the second image
    // is made at the first swap only (a 2048x1024 picture is about 11 MB, or 21 MB once it has been swapped). ----
    bool pixels = false;            // it holds a mod's pixels (SetPixels/SetPng): alpha kept, mip chain
    uint32_t mip_levels = 0;        // the images' mip levels (0: no pixel image made yet)
    struct PixSlot {
        VkImage image = VK_NULL_HANDLE;
        VkDeviceMemory memory = VK_NULL_HANDLE;
        uint64_t ext = 0;           // its overlay external texture (registered once written: alpha kept, the level count)
        uint64_t guard = 0;         // the overlay frame that last wrote it (done: no frame samples it now)
        bool written = false;       // an upload into it was published at least once
    } pix[2];
    int pix_shown = -1;             // the slot the overlay samples (published)
    int pix_writing = -1;           // the slot an upload went into, not published yet
    uint64_t pix_record_serial = 0; // the overlay frame that recorded the in-flight upload (the staging's in-flight check)
    uint64_t pix_copy_guard = 0;    // a retired record's in-flight upload: the frame that recorded it (world's copy_guard's
                                    // role — the slots' own guards may hold older, completed serials from a reused slot)
    // the host-visible staging buffer the upload's bytes (the mip chain) go through; resized to the newest chain
    VkBuffer staging = VK_NULL_HANDLE;
    VkDeviceMemory staging_memory = VK_NULL_HANDLE;
    void* staging_mapped = nullptr;
    bool staging_coherent = true;
    VkDeviceSize staging_bytes = 0;
};

// The device's world copy objects (made on the present thread when a world capture is first asked for).
struct WorldDev {
    VkDevice device = VK_NULL_HANDLE;
    VkDescriptorSetLayout dsl = VK_NULL_HANDLE;
    VkPipelineLayout layout = VK_NULL_HANDLE;
    VkPipeline pipeline = VK_NULL_HANDLE;
    VkDescriptorPool pool = VK_NULL_HANDLE;
    VkSampler sampler = VK_NULL_HANDLE;
    bool ok = false, tried = false;
};
struct WorldPush {
    float window[4];
    uint32_t size[2];
    uint32_t pad[2];
};
// kiln-game-value: not a game value: Kiln's own shader push constants
static_assert(sizeof(WorldPush) == 32, "scene_capture.comp's push constants");
constexpr uint32_t kWorldSets = 2 * krtex::kTotalTextures + 8;  // two slots a texture (64 live), a few retired

std::mutex g_rt_mu;
std::condition_variable g_readers_done;  // a texture_read let go of its buffer (with g_rt_mu)
krtex::Core g_core;
krtex::Backend g_backend;
std::unordered_map<VkDevice, Fns*> g_fns;
std::vector<Gpu*> g_retired;
std::unordered_set<KilnOwner> g_gone_owners;  // retired owners: they cannot make textures again
std::atomic<uint64_t> g_bytes{0};
std::atomic<bool> g_has_retired{false}, g_cap_dirty{true};
// ui.cpp's, set before ready(). A pair of its own here would stay empty: inside namespace kui the names mean these.
using kui::g_api;
using kui::g_owner;
const KilnCapsApi* g_caps = nullptr;
std::mutex g_cap_mu;
constexpr char kRow[] = "ui.render_texture", kWorldRow[] = "render.capture_world",
              kUploadRow[] = "ui.render_texture_upload";
std::unordered_map<VkDevice, WorldDev*> g_world_devs;
std::atomic<uint64_t> g_world_due{UINT64_MAX};  // when the next world capture is due (ms): the scene tap runs from then (lock-free)
uint64_t g_frame_presents = 0;            // kiln.ui's present count at this overlay frame's frame_begin (present thread)
std::thread::id g_present_thread;         // the thread that ran the last overlay frame
bool g_world_cross_logged = false;
bool g_world_row_off = false;             // the service turned render.capture_world off (reported once)

// A world capture waits for its images (made at the next overlay frame) or a retired world record waits for a frame after
// its copy: the overlay draws a frame now.
bool world_needs_frame_locked() {
    bool need = false;
    g_core.each_live([&](krtex::Texture& t) {
        const auto* g = static_cast<const Gpu*>(t.gpu);
        if (t.pending && t.world && (!g || !g->world)) need = true;
    });
    for (const Gpu* g : g_retired)
        if (g->world && g->writing >= 0 && !g->copy_guard) need = true;
    return need;
}
// A world copy waits for a submitted overlay frame: its publication (frame_end, after a later present), or the guard of
// a retired record's copy in flight (its images go only after it). vk.cpp submits an overlay frame only when something
// was recorded into it, so due() asks for one and record() says it must go even when it draws nothing else (no Kiln
// window, no presented capture, face or surface): an empty command buffer that waits for the game's present.
bool world_submit_locked() {
    if (g_core.world_unpublished()) return true;
    bool need = false;
    g_core.each_live([&](krtex::Texture& t) {
        const auto* g = static_cast<const Gpu*>(t.gpu);
        if (g && g->world && g->writing >= 0 && !t.world_pending) need = true;  // a stopped copy: its slot's guard
    });
    for (const Gpu* g : g_retired)
        if (g->world && g->writing >= 0 && !g->copy_guard) need = true;
    return need;
}
void sync_demand_locked() {
    kui::g_texture_due_ms.store(world_needs_frame_locked() || world_submit_locked() ? 0 : g_core.next_due(), std::memory_order_relaxed);
    g_has_retired.store(!g_retired.empty(), std::memory_order_relaxed);
    g_world_due.store(g_core.world_due(), std::memory_order_relaxed);
}
// The overlay's drawing state for creations and refusals (cheap; any thread).
void refresh_overlay_locked() {
    char why[160] = "";
    const uint32_t state = kui::vk::overlay_vk_state(&why);
    if (state != g_backend.overlay || std::strcmp(why, g_backend.overlay_why) != 0) g_cap_dirty.store(true, std::memory_order_relaxed);
    g_backend.overlay = state;
    std::snprintf(g_backend.overlay_why, sizeof g_backend.overlay_why, "%s", why);
}

void destroy(Gpu* g) {
    if (!g) return;
    if (g->fn && g->device) {
        for (auto& sl : g->slots) {
            if (sl.set && g->pool) g->fn->vkFreeDescriptorSets(g->device, g->pool, 1, &sl.set);
            if (sl.view) g->fn->vkDestroyImageView(g->device, sl.view, nullptr);
            if (sl.image) g->fn->vkDestroyImage(g->device, sl.image, nullptr);
            if (sl.memory) g->fn->vkFreeMemory(g->device, sl.memory, nullptr);
        }
        for (auto& sl : g->pix) {
            if (sl.image) g->fn->vkDestroyImage(g->device, sl.image, nullptr);
            if (sl.memory) g->fn->vkFreeMemory(g->device, sl.memory, nullptr);
        }
        if (g->staging_mapped) g->fn->vkUnmapMemory(g->device, g->staging_memory);
        if (g->staging) g->fn->vkDestroyBuffer(g->device, g->staging, nullptr);
        if (g->staging_memory) g->fn->vkFreeMemory(g->device, g->staging_memory, nullptr);
        if (g->mapped) g->fn->vkUnmapMemory(g->device, g->buffer_memory);
        if (g->buffer) g->fn->vkDestroyBuffer(g->device, g->buffer, nullptr);
        if (g->buffer_memory) g->fn->vkFreeMemory(g->device, g->buffer_memory, nullptr);
        if (g->image) g->fn->vkDestroyImage(g->device, g->image, nullptr);
        if (g->memory) g->fn->vkFreeMemory(g->device, g->memory, nullptr);
    }
    g_bytes.fetch_sub(g->bytes, std::memory_order_relaxed);
    delete g;
}
// Stops drawing it now; its Vulkan objects go once the frames that used it completed (collect_locked).
void retire_locked(Gpu* g) {
    if (!g) return;
    if (g->held) retire_locked(std::exchange(g->held, nullptr));
    if (g->ext) kui::vk::release_external(g->ext);
    for (auto& sl : g->slots)
        if (sl.ext) kui::vk::release_external(sl.ext);
    for (auto& sl : g->pix)
        if (sl.ext) kui::vk::release_external(sl.ext);
    // An upload recorded but not published when the record retires: its copy runs in the frame that recorded it; the
    // images go once that frame is done. A dedicated guard: the writing slot's own guard may hold an older, completed
    // serial from a reused slot (the 3rd upload to a texture), which must not hide the in-flight one.
    if (g->pixels && g->pix_writing >= 0) g->pix_copy_guard = g->pix_record_serial;
    g_retired.push_back(g);
}
// Every external texture of it is released and gone (none registered counts as gone).
bool externals_gone(const Gpu* g) {
    if (g->ext && !kui::vk::external_gone(g->ext)) return false;
    for (const auto& sl : g->slots)
        if (sl.ext && !kui::vk::external_gone(sl.ext)) return false;
    for (const auto& sl : g->pix)
        if (sl.ext && !kui::vk::external_gone(sl.ext)) return false;
    return true;
}
// A world record's copies have finished on the GPU: every published one (its guard frame done) and one still in flight
// (a frame after it, done).
bool world_copies_done(const Gpu* g) {
    if (!g->world) return true;
    for (const auto& sl : g->slots)
        if (sl.guard && !kui::vk::use_done(sl.guard)) return false;
    if (g->writing >= 0) return g->copy_guard && kui::vk::use_done(g->copy_guard);
    return true;
}
// A pixel record's uploads have finished on the GPU: every published one (its guard frame done), one still in flight
// (the frame that recorded it, done — retire_locked guards it) and a retired record's in-flight upload (pix_copy_guard).
bool pixel_copies_done(const Gpu* g) {
    if (!g->pixels) return true;
    for (const auto& sl : g->pix)
        if (sl.guard && !kui::vk::use_done(sl.guard)) return false;
    return !g->pix_copy_guard || kui::vk::use_done(g->pix_copy_guard);
}
void retired_locked(const std::vector<krtex::Retired>& ended) {
    for (const auto& r : ended) {
        retire_locked(static_cast<Gpu*>(r.gpu));
        if (r.image) kui::image_free(r.image);
    }
}
void collect_locked() {
    std::erase_if(g_retired, [](Gpu* g) {
        if (g->readers || !kui::vk::use_done(g->last) || !externals_gone(g) || !world_copies_done(g) || !pixel_copies_done(g))
            return false;
        destroy(g);
        return true;
    });
}

Fns* fns_locked(const kui::rtex::Frame& f) {
    auto it = g_fns.find(f.device);
    if (it != g_fns.end()) return it->second->ok ? it->second : nullptr;
    auto* fn = new Fns;
    g_fns[f.device] = fn;
    if (!f.gdpa || !f.gipa || !f.instance || !f.physical) return nullptr;
#define KRT_FN(n) fn->n = device_fn<PFN_##n>(f.gdpa, f.device, #n);
    KRT_FNS(KRT_FN)
#undef KRT_FN
    fn->format_properties =
        instance_fn<PFN_vkGetPhysicalDeviceFormatProperties>(f.gipa, f.instance, "vkGetPhysicalDeviceFormatProperties");
    const auto memory_properties =
        instance_fn<PFN_vkGetPhysicalDeviceMemoryProperties>(f.gipa, f.instance, "vkGetPhysicalDeviceMemoryProperties");
    fn->physical = f.physical;
    if (memory_properties) memory_properties(f.physical, &fn->memory);
    bool ok = fn->format_properties && memory_properties && fn->memory.memoryTypeCount;
#define KRT_FN(n) ok = ok && fn->n != nullptr;
    KRT_FNS(KRT_FN)
#undef KRT_FN
    fn->ok = ok;
    if (!ok) kui::logf(KILN_LOG_WARN, "render textures: a Vulkan function they need is missing on the game's device: no captures");
    return ok ? fn : nullptr;
}

Gpu* make_gpu(Fns* fn, VkDevice device, uint32_t w, uint32_t h, VkFormat format, VkColorSpaceKHR colorspace) {
    auto* g = new Gpu;
    g->device = device, g->fn = fn, g->format = format, g->colorspace = colorspace, g->width = w, g->height = h;
    VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ci.imageType = VK_IMAGE_TYPE_2D;
    ci.format = format;
    ci.extent = {w, h, 1};
    ci.mipLevels = 1;
    ci.arrayLayers = 1;
    ci.samples = VK_SAMPLE_COUNT_1_BIT;
    ci.tiling = VK_IMAGE_TILING_OPTIMAL;
    ci.usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
    ci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ci.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    VkMemoryRequirements req{};
    uint32_t type = UINT32_MAX;
    if (fn->vkCreateImage(device, &ci, nullptr, &g->image) != VK_SUCCESS) g->image = VK_NULL_HANDLE;
    if (g->image) {
        fn->vkGetImageMemoryRequirements(device, g->image, &req);
        type = fn->memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (type == UINT32_MAX) type = fn->memory_type(req.memoryTypeBits, 0);
    }
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    ai.allocationSize = req.size;
    ai.memoryTypeIndex = type;
    if (!g->image || type == UINT32_MAX || fn->vkAllocateMemory(device, &ai, nullptr, &g->memory) != VK_SUCCESS ||
        fn->vkBindImageMemory(device, g->image, g->memory, 0) != VK_SUCCESS) {
        destroy(g);
        return nullptr;
    }
    g->bytes = req.size;
    g_bytes.fetch_add(g->bytes, std::memory_order_relaxed);
    return g;
}

// ---- pixel uploads (1.0, #440): a texture's own RGBA8 image(s) with the mod's pixels (present thread, g_rt_mu) ----

// One slot's image: RGBA8 with the whole mip chain (TRANSFER_DST + SAMPLED; the read-back is the CPU copy the core
// keeps, so no TRANSFER_SRC). The second slot's image is made at the first swap only (make_pixel_slot from record).
bool make_pixel_slot(Gpu* g, int slot) {
    VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ci.imageType = VK_IMAGE_TYPE_2D;
    ci.format = static_cast<VkFormat>(krtex::kPixelFormat);
    ci.extent = {g->width, g->height, 1};
    ci.mipLevels = g->mip_levels;
    ci.arrayLayers = 1;
    ci.samples = VK_SAMPLE_COUNT_1_BIT;
    ci.tiling = VK_IMAGE_TILING_OPTIMAL;
    ci.usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
    ci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ci.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    auto& sl = g->pix[slot];
    if (g->fn->vkCreateImage(g->device, &ci, nullptr, &sl.image) != VK_SUCCESS) {
        sl.image = VK_NULL_HANDLE;
        return false;
    }
    VkMemoryRequirements req{};
    g->fn->vkGetImageMemoryRequirements(g->device, sl.image, &req);
    uint32_t type = g->fn->memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (type == UINT32_MAX) type = g->fn->memory_type(req.memoryTypeBits, 0);
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    ai.allocationSize = req.size;
    ai.memoryTypeIndex = type;
    if (type == UINT32_MAX || g->fn->vkAllocateMemory(g->device, &ai, nullptr, &sl.memory) != VK_SUCCESS ||
        g->fn->vkBindImageMemory(g->device, sl.image, sl.memory, 0) != VK_SUCCESS) {
        if (sl.image) g->fn->vkDestroyImage(g->device, sl.image, nullptr);
        if (sl.memory) g->fn->vkFreeMemory(g->device, sl.memory, nullptr);
        sl.image = VK_NULL_HANDLE;
        sl.memory = VK_NULL_HANDLE;
        return false;
    }
    g->bytes += req.size;
    g_bytes.fetch_add(req.size, std::memory_order_relaxed);
    return true;
}

// The host-visible staging buffer the upload's bytes (the mip chain) go through; resized to the newest chain.
bool ensure_staging(Gpu* g, VkDeviceSize bytes) {
    if (g->staging_mapped && g->staging_bytes >= bytes) return true;
    Fns* fn = g->fn;
    if (g->staging_mapped) {
        fn->vkUnmapMemory(g->device, g->staging_memory);
        fn->vkDestroyBuffer(g->device, g->staging, nullptr);
        fn->vkFreeMemory(g->device, g->staging_memory, nullptr);
        g->staging = VK_NULL_HANDLE;
        g->staging_memory = VK_NULL_HANDLE;
        g->staging_mapped = nullptr;
        g->bytes -= g->staging_bytes;
        g_bytes.fetch_sub(g->staging_bytes, std::memory_order_relaxed);
        g->staging_bytes = 0;
    }
    VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bi.size = bytes;
    bi.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
    bi.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    if (!bytes || fn->vkCreateBuffer(g->device, &bi, nullptr, &g->staging) != VK_SUCCESS) {
        g->staging = VK_NULL_HANDLE;
        return false;
    }
    VkMemoryRequirements req{};
    fn->vkGetBufferMemoryRequirements(g->device, g->staging, &req);
    constexpr VkMemoryPropertyFlags visible = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT, coherent = VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                                    cached = VK_MEMORY_PROPERTY_HOST_CACHED_BIT;
    uint32_t type = fn->memory_type(req.memoryTypeBits, visible | coherent | cached);
    if (type == UINT32_MAX) type = fn->memory_type(req.memoryTypeBits, visible | coherent);
    if (type == UINT32_MAX) type = fn->memory_type(req.memoryTypeBits, visible);
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    ai.allocationSize = req.size;
    ai.memoryTypeIndex = type;
    if (type == UINT32_MAX || fn->vkAllocateMemory(g->device, &ai, nullptr, &g->staging_memory) != VK_SUCCESS ||
        fn->vkBindBufferMemory(g->device, g->staging, g->staging_memory, 0) != VK_SUCCESS ||
        fn->vkMapMemory(g->device, g->staging_memory, 0, VK_WHOLE_SIZE, 0, &g->staging_mapped) != VK_SUCCESS) {
        if (g->staging_mapped) fn->vkUnmapMemory(g->device, g->staging_memory);
        if (g->staging) fn->vkDestroyBuffer(g->device, g->staging, nullptr);
        if (g->staging_memory) fn->vkFreeMemory(g->device, g->staging_memory, nullptr);
        g->staging = VK_NULL_HANDLE;
        g->staging_memory = VK_NULL_HANDLE;
        g->staging_mapped = nullptr;
        return false;
    }
    g->staging_coherent = (fn->memory.memoryTypes[type].propertyFlags & coherent) != 0;
    g->staging_bytes = req.size;  // what was added below: the implementation's size, not the requested one (no drift on resize)
    g->bytes += req.size;
    g_bytes.fetch_add(req.size, std::memory_order_relaxed);
    return true;
}

// A pixel texture's GPU record: its first image with the mip chain (the record's format and colourspace are the
// upload's own, whatever the swapchain: an SDR/HDR switch keeps them, as it keeps a world capture's picture).
Gpu* make_pixel_gpu(Fns* fn, VkDevice device, uint32_t w, uint32_t h, uint32_t mip_levels) {
    constexpr VkFormatFeatureFlags need = VK_FORMAT_FEATURE_TRANSFER_DST_BIT | VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT;
    if ((fn->features_of(static_cast<VkFormat>(krtex::kPixelFormat)) & need) != need) return nullptr;
    auto* g = new Gpu;
    g->device = device;
    g->fn = fn;
    g->pixels = true;
    g->width = w;
    g->height = h;
    g->mip_levels = mip_levels;
    g->format = static_cast<VkFormat>(krtex::kPixelFormat);
    g->colorspace = static_cast<VkColorSpaceKHR>(krtex::kPixelColorspace);
    g->layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;  // as the first upload leaves it
    if (!make_pixel_slot(g, 0)) {
        destroy(g);
        return nullptr;
    }
    return g;
}

// A pixel texture's external registration: the view keeps the pixels' own alpha (a mod's picture may be a cut-out; a
// swapchain's alpha is whatever the game left there, which is why register_image_locked forces it to 1) and covers
// the whole mip chain — the surface's sampler reads the levels, and the image view needs the level count too.
uint64_t register_pixel_locked(const Gpu* g, int slot) {
    VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    vi.image = g->pix[slot].image;
    vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vi.format = static_cast<VkFormat>(krtex::kPixelFormat);
    vi.components = {VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY,
                     VK_COMPONENT_SWIZZLE_IDENTITY};
    vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, g->mip_levels, 0, 1};
    return kui::vk::register_external_image(g->pix[slot].image, vi, static_cast<VkFormat>(krtex::kPixelFormat),
                                            VkExtent2D{g->width, g->height}, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, g->device,
                                            false);
}

// ---- world captures: the device's copy pipeline and a texture's two images (present thread, g_rt_mu) ----

void destroy_world_dev(Fns* fn, WorldDev* w) {
    if (!w) return;
    if (fn && w->device) {
        if (w->pipeline) fn->vkDestroyPipeline(w->device, w->pipeline, nullptr);
        if (w->layout) fn->vkDestroyPipelineLayout(w->device, w->layout, nullptr);
        if (w->dsl) fn->vkDestroyDescriptorSetLayout(w->device, w->dsl, nullptr);
        if (w->pool) fn->vkDestroyDescriptorPool(w->device, w->pool, nullptr);
        if (w->sampler) fn->vkDestroySampler(w->device, w->sampler, nullptr);
    }
    delete w;
}

// The device's world copy objects, made once (a failure stays for the device: world captures there are refused).
WorldDev* world_dev_locked(Fns* fn, VkDevice device) {
    auto it = g_world_devs.find(device);
    if (it != g_world_devs.end()) return it->second->ok ? it->second : nullptr;
    auto* w = new WorldDev;
    w->device = device;
    w->tried = true;
    g_world_devs[device] = w;
    const VkDescriptorSetLayoutBinding b[2] = {
        {0, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {1, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
    };
    VkDescriptorSetLayoutCreateInfo dl{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    dl.bindingCount = 2;
    dl.pBindings = b;
    const VkPushConstantRange pc{VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(WorldPush)};
    VkPipelineLayoutCreateInfo pl{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    const VkDescriptorPoolSize sizes[2] = {{VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, kWorldSets},
                                           {VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, kWorldSets}};
    VkDescriptorPoolCreateInfo dp{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
    dp.flags = VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT;
    dp.maxSets = kWorldSets;
    dp.poolSizeCount = 2;
    dp.pPoolSizes = sizes;
    VkSamplerCreateInfo si{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    si.magFilter = si.minFilter = VK_FILTER_LINEAR;
    si.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
    si.addressModeU = si.addressModeV = si.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    si.maxLod = 0.0f;
    VkShaderModuleCreateInfo sm{VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO};
    sm.codeSize = sizeof kui::scene::kSceneCaptureSpv;
    sm.pCode = kui::scene::kSceneCaptureSpv;
    VkShaderModule module = VK_NULL_HANDLE;
    bool ok = fn->vkCreateDescriptorSetLayout(device, &dl, nullptr, &w->dsl) == VK_SUCCESS;
    if (ok) {
        pl.setLayoutCount = 1;
        pl.pSetLayouts = &w->dsl;
        pl.pushConstantRangeCount = 1;
        pl.pPushConstantRanges = &pc;
        ok = fn->vkCreatePipelineLayout(device, &pl, nullptr, &w->layout) == VK_SUCCESS;
    }
    ok = ok && fn->vkCreateDescriptorPool(device, &dp, nullptr, &w->pool) == VK_SUCCESS;
    ok = ok && fn->vkCreateSampler(device, &si, nullptr, &w->sampler) == VK_SUCCESS;
    ok = ok && fn->vkCreateShaderModule(device, &sm, nullptr, &module) == VK_SUCCESS;
    if (ok) {
        VkComputePipelineCreateInfo ci{VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO};
        ci.stage = {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_COMPUTE_BIT, module, "main", nullptr};
        ci.layout = w->layout;
        ok = fn->vkCreateComputePipelines(device, VK_NULL_HANDLE, 1, &ci, nullptr, &w->pipeline) == VK_SUCCESS;
    }
    if (module) fn->vkDestroyShaderModule(device, module, nullptr);
    w->ok = ok;
    if (!ok) kui::logf(KILN_LOG_WARN, "render textures: the world capture's compute pipeline could not be made on the game's device: no world captures");
    return ok ? w : nullptr;
}

// A world texture's GPU record: two RGBA8 images (storage for the copy, sampled by the overlay), each with its copy set.
Gpu* make_world_gpu(Fns* fn, WorldDev* wd, VkDevice device, uint32_t w, uint32_t h) {
    constexpr VkFormatFeatureFlags need = VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT | VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT;
    if ((fn->features_of(static_cast<VkFormat>(krtex::kWorldFormat)) & need) != need) return nullptr;
    auto* g = new Gpu;
    g->device = device, g->fn = fn, g->world = true, g->width = w, g->height = h, g->pool = wd->pool;
    g->format = static_cast<VkFormat>(krtex::kWorldFormat);
    g->colorspace = static_cast<VkColorSpaceKHR>(krtex::kWorldColorspace);
    for (auto& sl : g->slots) {
        VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
        ci.imageType = VK_IMAGE_TYPE_2D;
        ci.format = g->format;
        ci.extent = {w, h, 1};
        ci.mipLevels = ci.arrayLayers = 1;
        ci.samples = VK_SAMPLE_COUNT_1_BIT;
        ci.tiling = VK_IMAGE_TILING_OPTIMAL;
        ci.usage = VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
        ci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        ci.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        if (fn->vkCreateImage(device, &ci, nullptr, &sl.image) != VK_SUCCESS) {
            sl.image = VK_NULL_HANDLE;
            destroy(g);
            return nullptr;
        }
        VkMemoryRequirements req{};
        fn->vkGetImageMemoryRequirements(device, sl.image, &req);
        uint32_t type = fn->memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (type == UINT32_MAX) type = fn->memory_type(req.memoryTypeBits, 0);
        VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        ai.allocationSize = req.size;
        ai.memoryTypeIndex = type;
        if (type == UINT32_MAX || fn->vkAllocateMemory(device, &ai, nullptr, &sl.memory) != VK_SUCCESS) {
            sl.memory = VK_NULL_HANDLE;
            destroy(g);
            return nullptr;
        }
        g->bytes += req.size;
        g_bytes.fetch_add(req.size, std::memory_order_relaxed);
        VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vi.image = sl.image;
        vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vi.format = g->format;
        vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        VkDescriptorSetAllocateInfo da{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        da.descriptorPool = wd->pool;
        da.descriptorSetCount = 1;
        da.pSetLayouts = &wd->dsl;
        if (fn->vkBindImageMemory(device, sl.image, sl.memory, 0) != VK_SUCCESS ||
            fn->vkCreateImageView(device, &vi, nullptr, &sl.view) != VK_SUCCESS ||
            fn->vkAllocateDescriptorSets(device, &da, &sl.set) != VK_SUCCESS) {
            sl.set = VK_NULL_HANDLE;
            destroy(g);
            return nullptr;
        }
    }
    return g;
}

bool make_buffer(Gpu* g) {
    Fns* fn = g->fn;
    VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bi.size = VkDeviceSize{g->width} * g->height * krtex::bytes_per_pixel(g->format);
    bi.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    bi.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    if (!bi.size || fn->vkCreateBuffer(g->device, &bi, nullptr, &g->buffer) != VK_SUCCESS) {
        g->buffer = VK_NULL_HANDLE;
        return false;
    }
    VkMemoryRequirements req{};
    fn->vkGetBufferMemoryRequirements(g->device, g->buffer, &req);
    constexpr VkMemoryPropertyFlags visible = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT, coherent = VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                                    cached = VK_MEMORY_PROPERTY_HOST_CACHED_BIT;
    uint32_t type = fn->memory_type(req.memoryTypeBits, visible | coherent | cached);
    if (type == UINT32_MAX) type = fn->memory_type(req.memoryTypeBits, visible | coherent);
    if (type == UINT32_MAX) type = fn->memory_type(req.memoryTypeBits, visible);
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    ai.allocationSize = req.size;
    ai.memoryTypeIndex = type;
    if (type == UINT32_MAX || fn->vkAllocateMemory(g->device, &ai, nullptr, &g->buffer_memory) != VK_SUCCESS) {
        g->buffer_memory = VK_NULL_HANDLE;
        return false;
    }
    if (fn->vkBindBufferMemory(g->device, g->buffer, g->buffer_memory, 0) != VK_SUCCESS ||
        fn->vkMapMemory(g->device, g->buffer_memory, 0, VK_WHOLE_SIZE, 0, &g->mapped) != VK_SUCCESS) {
        g->mapped = nullptr;
        return false;
    }
    g->coherent = (fn->memory.memoryTypes[type].propertyFlags & coherent) != 0;
    g->buffer_bytes = bi.size;
    g->bytes += req.size;
    g_bytes.fetch_add(req.size, std::memory_order_relaxed);
    return true;
}

// The overlay samples it as a kiln.ui image: alpha forced to 1 (a swapchain's alpha is whatever the game left there).
uint64_t register_image_locked(const Gpu* g, VkImage image) {
    VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    vi.image = image;
    vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vi.format = g->format;
    vi.components = {VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_ONE};
    vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    return kui::vk::register_external_image(image, vi, g->format, VkExtent2D{g->width, g->height},
                                            VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, g->device, false);
}
uint64_t register_locked(Gpu* g) { return register_image_locked(g, g->image); }

// `levels`: the image's mip levels the barrier covers (1 for the captures' single-level images; a pixel texture's
// whole chain, 1.0 — every level the copy writes and the sampler reads must be transitioned)
void image_barrier(Fns* fn, VkCommandBuffer cb, VkImage image, VkImageLayout from, VkImageLayout to, VkPipelineStageFlags src_stage,
                   VkAccessFlags src_access, VkPipelineStageFlags dst_stage, VkAccessFlags dst_access, uint32_t levels = 1) {
    VkImageMemoryBarrier b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
    b.srcAccessMask = src_access;
    b.dstAccessMask = dst_access;
    b.oldLayout = from;
    b.newLayout = to;
    b.srcQueueFamilyIndex = b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    b.image = image;
    b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, levels, 0, 1};
    fn->vkCmdPipelineBarrier(cb, src_stage, dst_stage, 0, 0, nullptr, 0, nullptr, 1, &b);
}

void report_capability() {
    std::lock_guard cap(g_cap_mu);
    if (!g_caps || !g_caps->report) return;
    krtex::Backend b;
    {
        std::lock_guard lk(g_rt_mu);
        refresh_overlay_locked();
        b = g_backend;
    }
    const krtex::CapRow row = krtex::capability_row(b);
    g_caps->report(g_owner, KilnStr{kRow, sizeof kRow - 1}, row.state, row.reason, KilnStr{row.text, std::strlen(row.text)});
    // ui.render_texture_upload (1.0): an upload needs the overlay only — reported beside ui.render_texture
    const krtex::CapRow up = krtex::upload_capability_row(b);
    g_caps->report(g_owner, KilnStr{kUploadRow, sizeof kUploadRow - 1}, up.state, up.reason, KilnStr{up.text, std::strlen(up.text)});
}
// render.capture_world: the core reports sigdb's feature; this reports it off only where the service turned it off while
// the feature resolved (the tap's layout check, a link, a fault, the compute pipeline), once, as world faces' depth row.
bool g_world_feature = false;
void report_world_row(bool feature, bool ok, const char* why) {
    std::lock_guard cap(g_cap_mu);
    if (!g_caps || !g_caps->report || !feature || ok || g_world_row_off) return;
    g_world_row_off = true;
    char text[192];
    std::snprintf(text, sizeof text, "world captures are off for this session: %.140s", why ? why : "");
    const auto report = g_caps->report;
    report(g_owner, KilnStr{kWorldRow, sizeof kWorldRow - 1}, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, KilnStr{text, std::strlen(text)});
}
void on_overlay_changed() {
    g_cap_dirty.store(false, std::memory_order_relaxed);
    report_capability();
}

// Not `owner_retiring`: in namespace kui that name is ui.h's, which knows nothing of render textures.
void KILN_CALL texture_owner_retiring(KilnOwner owner, void*) {
    std::lock_guard lk(g_rt_mu);
    g_gone_owners.insert(owner);
    std::vector<krtex::Retired> ended;
    g_core.end_owner(owner, KILN_RENDER_TEXTURE_OWNER, true, ended);
    retired_locked(ended);
    sync_demand_locked();
}
void KILN_CALL world_event(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_CLIENT) return;
    std::lock_guard lk(g_rt_mu);
    std::vector<krtex::Retired> ended;
    g_core.world(e->session, e->event == KILN_WORLD_STARTED, ended);
    retired_locked(ended);
    sync_demand_locked();
}

// The client world now (0: none), from kiln-core's session record.
uint32_t client_session() {
    if (!g_api || g_api->size < offsetof(KilnApi, session) + sizeof(g_api->session) || !g_api->session) return 0;
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (g_api->session(&s) != KILN_OK || !s.worlds[KILN_WORLD_CLIENT]) return 0;
    return s.sessions[KILN_WORLD_CLIENT];
}

}  // namespace

namespace kui {
std::atomic<uint64_t> g_texture_due_ms{UINT64_MAX};
}

namespace kui::rtex {

bool due() {
    std::lock_guard lk(g_rt_mu);
    return g_core.any_due(now_ms()) || world_submit_locked();
}

void frame_begin(const Frame& f) {
    std::lock_guard lk(g_rt_mu);
    Fns* fn = fns_locked(f);
    // what this frame's picture allows (the capability follows a change)
    const bool readable = (f.usage & VK_IMAGE_USAGE_TRANSFER_SRC_BIT) != 0;
    constexpr VkFormatFeatureFlags need = VK_FORMAT_FEATURE_BLIT_SRC_BIT | VK_FORMAT_FEATURE_BLIT_DST_BIT | VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT;
    const bool blittable = fn && (fn->features_of(f.format) & need) == need && krtex::bytes_per_pixel(f.format);
    if (!g_backend.swapchain || g_backend.readable != readable || g_backend.blittable != blittable ||
        g_backend.format != static_cast<uint32_t>(f.format))
        g_cap_dirty.store(true, std::memory_order_relaxed);
    g_backend.swapchain = true;
    g_backend.readable = readable;
    g_backend.blittable = blittable;
    g_backend.format = static_cast<uint32_t>(f.format);
    g_backend.colorspace = static_cast<uint32_t>(f.colorspace);
    g_frame_presents = f.presents;
    g_present_thread = std::this_thread::get_id();
    if (!g_core.size() && g_retired.empty()) return;
    g_core.picture(g_backend.format, g_backend.colorspace);
    std::vector<krtex::Retired> ended;
    // textures of a device the game no longer draws with end; dropped textures (a new swapchain) register again
    g_core.end_gpu([&](void* g) { return static_cast<Gpu*>(g)->device != f.device; }, "the game draws with another Vulkan device now", ended);
    const auto reregister = [](const Gpu* g, uint64_t& ext, VkImage image) {
        const auto st = ext ? kui::vk::external_state(ext) : kui::vkext::State::unknown;
        if (st == kui::vkext::State::dropped || st == kui::vkext::State::unknown) {
            if (ext) kui::vk::release_external(ext);
            ext = register_image_locked(g, image);
        }
    };
    std::vector<KilnHandle> world_failed;
    g_core.each_live([&](krtex::Texture& t) {
        auto* g = static_cast<Gpu*>(t.gpu);
        // a world capture waits: its two images, the copy pipeline and the read-back buffer are made here (never on the
        // game's render thread); a presented-picture record it had is held (still shown) until the first copy is published
        if (t.pending && t.world && fn && (!g || !g->world || (t.want_pixels && !g->mapped))) {
            WorldDev* wd = world_dev_locked(fn, f.device);
            if (!wd) {
                world_failed.push_back(t.handle);
                return;
            }
            if (!g || !g->world) {
                Gpu* old = g;
                t.gpu = g = make_world_gpu(fn, wd, f.device, t.width, t.height);
                // a presented picture it holds stays shown until the world copy replacing it is published
                if (g && old && old->layout == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL) g->held = old;
                else retire_locked(old);
            }
            if (!g || (t.want_pixels && !g->mapped && !g->readers && !make_buffer(g))) {
                g_core.job_failed(t.handle, KILN_RENDER_TEXTURE_GPU_MEMORY,
                                  !g ? "the texture's world images or their memory could not be made"
                                     : "the texture's read-back buffer could not be made", ended);
                return;
            }
        }
        if (!g) return;
        if (g->pixels) {
            // a pixel texture's images register again when the overlay dropped them (a new swapchain, a device change)
            for (int i = 0; i < 2; ++i) {
                auto& sl = g->pix[i];
                if (!sl.written) continue;
                const auto st = sl.ext ? kui::vk::external_state(sl.ext) : kui::vkext::State::unknown;
                if (st == kui::vkext::State::dropped || st == kui::vkext::State::unknown) {
                    if (sl.ext) kui::vk::release_external(sl.ext);
                    sl.ext = register_pixel_locked(g, i);
                }
            }
            return;
        }
        if (g->world) {
            // a world capture refused or stopped before its first copy: the presented picture it replaced is the record again
            if (g->held && g->shown < 0 && !t.pending && !t.world_pending) {
                Gpu* held = std::exchange(g->held, nullptr);
                retire_locked(g);
                t.gpu = g = held;
            } else {
                for (auto& sl : g->slots)
                    if (sl.written) reregister(g, sl.ext, sl.image);
                if (g->held) reregister(g->held, g->held->ext, g->held->image);
                return;
            }
        }
        if (g->layout != VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL) return;  // no capture of it ran yet
        reregister(g, g->ext, g->image);
    });
    if (!world_failed.empty()) {
        for (KilnHandle h : world_failed)
            if (krtex::Texture* t = g_core.find(h)) {
                t->pending = t->repeat = false;
                t->refusal = KILN_RENDER_TEXTURE_NO_WORLD_SOURCE;
                krtex::say(t->detail, "no picture of the world before the HUD: the copy's compute pipeline could not be made on this GPU");
            }
    }
    g_core.world_stale(now_ms(), krtex::kWorldWaitMs, "the game drew no upscaler pass for 2 seconds (no world on screen)");
    retired_locked(ended);
    collect_locked();
    sync_demand_locked();
}

// Records one pixel upload (1.0, #440): the mip chain goes through the staging buffer into the slot not shown; the
// frame publishes it (frame_end swaps the slots). False: it waits for a later frame (its slot's last use is not done
// yet) or the job failed (its refusal is on the texture).
bool record_upload(const Frame& f, const krtex::Job& job, krtex::Texture* t, Fns* fn, std::vector<krtex::Retired>& ended) {
    char why[128];
    const uint32_t refusal = krtex::upload_refusal(g_backend, why);
    if (refusal != KILN_RENDER_TEXTURE_OK || !fn) {
        g_core.job_failed(job.handle, refusal ? refusal : KILN_RENDER_TEXTURE_FORMAT,
                          refusal ? why : "the Vulkan functions the uploads need are missing on the game's device", ended);
        return false;
    }
    auto* g = static_cast<Gpu*>(t->gpu);
    // a pixel texture's record: made at the first upload; a capture's record (the swapchain's format) is replaced
    if (g && (!g->pixels || g->width != job.width || g->height != job.height || g->mip_levels != t->mip_levels)) {
        retire_locked(g);
        t->gpu = g = nullptr;
    }
    if (!g) {
        g = make_pixel_gpu(fn, f.device, job.width, job.height, t->mip_levels);
        if (!g) {
            g_core.job_failed(job.handle, KILN_RENDER_TEXTURE_GPU_MEMORY,
                              "the texture's pixel image or its memory could not be made", ended);
            return false;
        }
        t->gpu = g;
    }
    // the slot not shown: its last upload finished and no overlay frame samples it now; the second image is made at
    // the first swap only (a 2048x1024 picture is about 11 MB, or 21 MB once it has been swapped)
    const int w = g->pix_shown == 0 ? 1 : 0;
    auto& sl = g->pix[w];
    if (g->pix_shown >= 0 && !sl.image && !make_pixel_slot(g, w)) {
        g_core.job_failed(job.handle, KILN_RENDER_TEXTURE_GPU_MEMORY,
                          "the texture's second pixel image or its memory could not be made", ended);
        return false;
    }
    if ((sl.guard && !kui::vk::use_done(sl.guard)) || (sl.ext && !kui::vk::external_idle(sl.ext))) return false;
    // the last upload's copy may still reference the staging buffer (a frame in flight: the fence wait covers the
    // current swapchain image only): wait for it before resizing or overwriting the buffer
    if (g->pix_record_serial && !kui::vk::use_done(g->pix_record_serial)) return false;
    if (!ensure_staging(g, t->upload.size())) {
        g_core.job_failed(job.handle, KILN_RENDER_TEXTURE_GPU_MEMORY,
                          "the texture's upload staging buffer could not be made", ended);
        return false;
    }
    std::memcpy(g->staging_mapped, t->upload.data(), t->upload.size());
    if (!g->staging_coherent) {
        // the host wrote it and the device reads it: flush (invalidate is the read-back's direction)
        VkMappedMemoryRange range{VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE};
        range.memory = g->staging_memory;
        range.size = VK_WHOLE_SIZE;
        fn->vkFlushMappedMemoryRanges(g->device, 1, &range);
    }
    VkCommandBuffer cb = f.commands;
    // earlier readers of this image (overlay draws, scene surfaces: earlier on the queue, all done — checked above)
    // -> this copy writes it (old contents discarded); the whole chain is transitioned: every level is copied and sampled
    image_barrier(fn, cb, sl.image, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                  VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT, 0, VK_PIPELINE_STAGE_TRANSFER_BIT,
                  VK_ACCESS_TRANSFER_WRITE_BIT, g->mip_levels);
    size_t off = 0;
    for (uint32_t l = 0; l < g->mip_levels; ++l) {
        const uint32_t lw = std::max(1u, g->width >> l), lh = std::max(1u, g->height >> l);
        VkBufferImageCopy c{};
        c.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, l, 0, 1};  // aspect, this level, layer 0 of 1
        c.imageExtent = {lw, lh, 1};
        c.bufferOffset = static_cast<VkDeviceSize>(off);
        fn->vkCmdCopyBufferToImage(cb, g->staging, sl.image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &c);
        off += krtex::mip_level_size(g->width, g->height, l);
    }
    image_barrier(fn, cb, sl.image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                  VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                  VK_ACCESS_SHADER_READ_BIT, g->mip_levels);
    g->pix_writing = w;
    g->pix_record_serial = f.serial;
    g_core.set_recorded(job.handle, f.serial);
    return true;
}

bool record(const Frame& f) {
    std::lock_guard lk(g_rt_mu);
    const uint64_t now = now_ms();
    Fns* fn = fns_locked(f);
    std::vector<krtex::Retired> ended;
    const VkFormatFeatureFlags features = fn ? fn->features_of(f.format) : 0;
    const std::vector<krtex::Job> jobs = g_core.plan(now);
    bool swap_ready = false, any = false;
    const VkFilter filter = (features & VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT) ? VK_FILTER_LINEAR : VK_FILTER_NEAREST;
    for (const krtex::Job& job : jobs) {
        krtex::Texture* t = g_core.find(job.handle);
        if (!t) continue;
        if (job.upload) {
            if (record_upload(f, job, t, fn, ended)) any = true;
            continue;
        }
        char why[128];
        const uint32_t refusal = krtex::backend_refusal(g_backend, why);
        if (refusal != KILN_RENDER_TEXTURE_OK || !fn) {
            g_core.job_failed(job.handle, refusal ? refusal : KILN_RENDER_TEXTURE_FORMAT,
                              refusal ? why : "the Vulkan functions captures need are missing on the game's device", ended);
            continue;
        }
        int32_t src[4];
        if (!krtex::source_rect(job.x0, job.y0, job.x1, job.y1, f.extent.width, f.extent.height, src)) {
            g_core.job_failed(job.handle, KILN_RENDER_TEXTURE_FORMAT, "the part of the picture asked for is empty at this size", ended);
            continue;
        }
        auto* g = static_cast<Gpu*>(t->gpu);
        // a new picture format (or a world or pixel record): a new image — a capture never blits into a pixel
        // texture's images (they hold no swapchain-format picture; blitting one would write a null image)
        if (g && (g->world || g->pixels || g->format != f.format || g->colorspace != f.colorspace)) {
            if (g->world) t->world_pending = false;  // its unpublished world copy is abandoned: no frame shows that record
            retire_locked(g);
            t->gpu = g = nullptr;
        }
        if (!g) {
            g = make_gpu(fn, f.device, job.width, job.height, f.format, f.colorspace);
            if (!g) {
                g_core.job_failed(job.handle, KILN_RENDER_TEXTURE_GPU_MEMORY, "the texture's GPU image or its memory could not be made", ended);
                continue;
            }
            t->gpu = g;
        }
        if (job.pixels && g->readers) continue;  // a texture_read converts its buffer now: the next frame copies
        if (job.pixels && !g->mapped && !make_buffer(g)) {
            g_core.job_failed(job.handle, KILN_RENDER_TEXTURE_GPU_MEMORY, "the texture's read-back buffer could not be made", ended);
            continue;
        }
        VkCommandBuffer cb = f.commands;
        if (!swap_ready) {
            // the game's frame (whatever wrote it, earlier on this queue or behind the present's semaphores, whose wait
            // covers TRANSFER: vk.cpp) -> blit source
            image_barrier(fn, cb, f.image, VK_IMAGE_LAYOUT_PRESENT_SRC_KHR, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                          VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_ACCESS_MEMORY_WRITE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                          VK_ACCESS_TRANSFER_READ_BIT);
            swap_ready = true;
        }
        // earlier frames sampled or wrote it (same queue, earlier submissions) -> this blit writes it
        image_barrier(fn, cb, g->image, g->layout, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                      VK_PIPELINE_STAGE_TRANSFER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT,
                      VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT);
        VkImageBlit blit{};
        blit.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
        blit.srcOffsets[0] = {src[0], src[1], 0};
        blit.srcOffsets[1] = {src[2], src[3], 1};
        blit.dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
        blit.dstOffsets[1] = {static_cast<int32_t>(g->width), static_cast<int32_t>(g->height), 1};
        fn->vkCmdBlitImage(cb, f.image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, g->image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, filter);
        if (job.pixels) {
            image_barrier(fn, cb, g->image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                          VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_READ_BIT);
            VkBufferImageCopy copy{};
            copy.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
            copy.imageExtent = {g->width, g->height, 1};
            fn->vkCmdCopyImageToBuffer(cb, g->image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, g->buffer, 1, &copy);
            VkBufferMemoryBarrier bb{VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER};
            bb.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            bb.dstAccessMask = VK_ACCESS_HOST_READ_BIT;
            bb.srcQueueFamilyIndex = bb.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            bb.buffer = g->buffer;
            bb.size = VK_WHOLE_SIZE;
            fn->vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 0, nullptr, 1, &bb, 0, nullptr);
            image_barrier(fn, cb, g->image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                          VK_PIPELINE_STAGE_TRANSFER_BIT, 0, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT);
            g->buffer_before = g->buffer_write;
            g->buffer_write = f.serial;
        } else {
            image_barrier(fn, cb, g->image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                          VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                          VK_ACCESS_SHADER_READ_BIT);
        }
        g->recorded = g->last = f.serial;
        if (!g->ext) g->ext = register_locked(g);
        g_core.recorded(job.handle, f.serial, f.presents, now, g_backend.format, g_backend.colorspace, f.covered, job.pixels);
        any = true;
    }
    if (swap_ready)  // back for the overlay's render pass (initial layout PRESENT_SRC) and the present
        image_barrier(fn, f.commands, f.image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_LAYOUT_PRESENT_SRC_KHR,
                      VK_PIPELINE_STAGE_TRANSFER_BIT, 0, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                      VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT);
    retired_locked(ended);
    sync_demand_locked();
    return any || world_submit_locked();
}

void frame_end(uint64_t serial, bool submitted) {
    std::lock_guard lk(g_rt_mu);
    // world copies recorded in the game's frames before this present: published (this frame waited for that present)
    for (const krtex::Published& p : g_core.world_publish(serial, g_frame_presents, submitted)) {
        auto* g = static_cast<Gpu*>(p.gpu);
        if (!g || !g->world || g->writing < 0) continue;
        auto& sl = g->slots[g->writing];
        sl.guard = serial;
        sl.written = true;
        g->shown = g->writing;
        g->writing = -1;
        g->last = serial;
        if (g->held) retire_locked(std::exchange(g->held, nullptr));  // the presented picture it showed until now
        if (!sl.ext) sl.ext = register_image_locked(g, sl.image);
        const krtex::Texture* t = g_core.find(p.handle);
        if (t && t->pixels_serial == serial) g->buffer_write = serial;
    }
    // retired world records whose copy was in flight: this submitted frame came after it (done: the copy is too)
    if (submitted)
        for (Gpu* g : g_retired)
            if (g->world && g->writing >= 0 && !g->copy_guard && g->copy_presents < g_frame_presents) g->copy_guard = serial;
    // a copy whose capture stopped before it was published: never shown; its image is free once this frame is done
    if (submitted)
        g_core.each_live([&](krtex::Texture& t) {
            auto* g = static_cast<Gpu*>(t.gpu);
            if (!g || !g->world || g->writing < 0 || t.world_pending || g->copy_presents >= g_frame_presents) return;
            g->slots[g->writing].guard = serial;
            g->writing = -1;
            if (g->buffer_write == UINT64_MAX) g->buffer_write = g->buffer_before;
        });
    g_core.each_live([&](krtex::Texture& t) {
        auto* g = static_cast<Gpu*>(t.gpu);
        if (!g || g->world || g->recorded != serial) return;
        g->recorded = 0;
        if (submitted) g->layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        else if (g->buffer_write == serial) g->buffer_write = g->buffer_before;  // the copy never ran: the older pixels stay
    });
    // pixel uploads recorded in this overlay frame (1.0): published — the slots swap and the texture shows the mod's
    // pixels from this frame on; not submitted, the core re-queues the upload and the slot goes back to being free
    for (const KilnHandle h : g_core.set_publish(serial, g_frame_presents, submitted, now_ms())) {
        const krtex::Texture* t = g_core.find(h);
        auto* g = t ? static_cast<Gpu*>(t->gpu) : nullptr;
        if (!g || !g->pixels || g->pix_writing < 0) continue;
        const int w = g->pix_writing;
        auto& sl = g->pix[w];
        sl.guard = serial;
        sl.written = true;
        if (!sl.ext) sl.ext = register_pixel_locked(g, w);
        g->pix_shown = w;
        g->pix_writing = -1;
        g->last = serial;
    }
    if (!submitted)
        g_core.each_live([&](krtex::Texture& t) {
            if (auto* g = static_cast<Gpu*>(t.gpu); g && g->pixels) g->pix_writing = -1;
        });
    g_core.frame_end(serial, submitted, now_ms());
    sync_demand_locked();
}

void device_gone(VkDevice device) {
    std::unique_lock lk(g_rt_mu);
    std::vector<krtex::Retired> ended;
    g_core.end_gpu([&](void* g) { return static_cast<Gpu*>(g)->device == device; }, "the game's Vulkan device went away", ended);
    retired_locked(ended);
    // a texture_read converting one of its buffers finishes first (bounded: one picture's conversion)
    g_readers_done.wait(lk, [&] {
        return std::none_of(g_retired.begin(), g_retired.end(), [&](const Gpu* g) { return g->device == device && g->readers; });
    });
    // the device is idle: what was made on it goes now
    std::erase_if(g_retired, [&](Gpu* g) {
        if (g->device != device) return false;
        destroy(g);
        return true;
    });
    if (auto it = g_world_devs.find(device); it != g_world_devs.end()) {
        auto fit = g_fns.find(device);
        destroy_world_dev(fit != g_fns.end() ? fit->second : nullptr, it->second);
        g_world_devs.erase(it);
    }
    if (auto it = g_fns.find(device); it != g_fns.end()) {
        delete it->second;
        g_fns.erase(it);
    }
    sync_demand_locked();
}

void after_present() {
    if (g_has_retired.load(std::memory_order_relaxed)) {
        std::lock_guard lk(g_rt_mu);
        collect_locked();
        sync_demand_locked();
    }
    if (g_cap_dirty.exchange(false, std::memory_order_acq_rel)) report_capability();
}

bool texture_sample(KilnHandle image, uint64_t* tex_id) {
    std::lock_guard lk(g_rt_mu);
    krtex::Texture* t = g_core.by_image(image);
    if (!t || t->state != KILN_RENDER_TEXTURE_READY || !t->gpu) return false;
    auto* g = static_cast<Gpu*>(t->gpu);
    if (g->world && g->shown < 0 && g->held) g = g->held;  // no world copy published yet: the presented picture it holds
    const uint64_t ext = g->world   ? (g->shown >= 0 ? g->slots[g->shown].ext : 0)
                         : g->pixels ? (g->pix_shown >= 0 ? g->pix[g->pix_shown].ext : 0)
                                     : g->ext;
    if (!ext || !kui::vk::external_sample(ext, tex_id)) return false;
    if (tex_id) ImGui_ImplVulkan_KilnSetTextureOutputMode(reinterpret_cast<VkDescriptorSet>(*tex_id),
                                                      kui::color::output_mode(g->format, g->colorspace));
    return true;
}

void ready(const KilnApi* api, KilnOwner owner) {
    if (!api || !api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    {
        std::lock_guard lk(g_rt_mu);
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
        hooks->subscribe_owner_retiring(owner, &texture_owner_retiring, nullptr, &h);
    if (api->size >= offsetof(KilnApi, subscribe_world) + sizeof(api->subscribe_world) && api->subscribe_world)
        api->subscribe_world(owner, &world_event, nullptr, &h);
    // the swapchains the game makes from now on can be read (kiln.screen asks the same; the surface decides: vk.cpp)
    kui::vk_add_swapchain_usage(VK_IMAGE_USAGE_TRANSFER_SRC_BIT);
    kui::vk::set_overlay_listener(&on_overlay_changed);
    report_capability();
}

// The four count and memory limits are tested numbers since 1.0 (issue #440): one log line a mod names them, and the
// texture, capture or upload is made anyway. A mod is warned once.
std::unordered_set<KilnOwner> g_budget_warned;
void warn_budget_locked(KilnOwner owner, uint32_t over) {
    if (!over || !g_budget_warned.insert(owner).second) return;
    char what[224] = "";
    size_t at = 0;
    const auto add = [&](const char* s) {
        const int n = std::snprintf(what + at, sizeof what - at, "%s%s", at ? "; " : "", s);
        if (n > 0 && at + static_cast<size_t>(n) < sizeof what) at += static_cast<size_t>(n);
    };
    if (over & krtex::kOverOwnerCount) add("more than 16 live textures for one mod");
    if (over & krtex::kOverTotalCount) add("more than 64 live textures in all");
    if (over & krtex::kOverOwnerBytes) add("more than 128 MiB for one mod");
    if (over & krtex::kOverTotalBytes) add("more than 512 MiB in all");
    kui::logf(KILN_LOG_WARN, "render textures: a mod is past the tested budget (%s): textures, captures and uploads keep "
                             "working; release some to stay inside it",
              what);
}

KilnResult KILN_CALL create(KilnOwner owner, uint32_t width, uint32_t height, KilnHandle* out) {
    if (out) *out = 0;
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (width < 1 || height < 1 || width > krtex::kMaxSide || height > krtex::kMaxSide) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t session = client_session();
    std::lock_guard lk(g_rt_mu);
    if (g_gone_owners.count(owner)) return KILN_ERR_REVOKED;
    refresh_overlay_locked();
    const KilnHandle handle = kui::next_handle();
    uint32_t over = 0;
    const KilnResult rc = g_core.create(handle, owner, width, height, session, g_backend,
                                        [&](uint32_t w, uint32_t h) { return kui::image_create_texture(owner, w, h); }, &over);
    warn_budget_locked(owner, over);
    if (rc == KILN_OK) *out = handle;
    sync_demand_locked();
    return rc;
}
KilnResult KILN_CALL capture(KilnHandle texture, const KilnRenderCapture* request) {
    KilnResult rc;
    {
        std::lock_guard lk(g_rt_mu);
        refresh_overlay_locked();
        uint32_t over = 0;
        rc = g_core.capture(texture, request, now_ms(), g_backend, &over);
        if (over) {
            if (const krtex::Texture* t = g_core.find(texture)) warn_budget_locked(t->owner, over);
        }
        sync_demand_locked();
    }
    // a world capture: the scene tap's links go in once (outside g_rt_mu: the tap may report back into world_source)
    if (rc == KILN_OK && request && (request->flags & KILN_RENDER_CAPTURE_WORLD) && !(request->flags & KILN_RENDER_CAPTURE_STOP))
        kui::faces_depth::want();
    return rc;
}
KilnResult KILN_CALL info(KilnHandle texture, KilnRenderTextureInfo* out) {
    std::lock_guard lk(g_rt_mu);
    return g_core.info(texture, out, [](const krtex::Texture& t) {
        const auto* g = static_cast<const Gpu*>(t.gpu);
        if (g && g->world && g->shown < 0 && g->held) g = g->held;  // the presented picture it holds (and its pixels)
        return g && g->mapped && g->buffer_write == t.pixels_serial && kui::vk::use_done(t.pixels_serial);
    });
}
KilnResult KILN_CALL image(KilnHandle texture, KilnHandle* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    std::lock_guard lk(g_rt_mu);
    const krtex::Texture* t = g_core.find(texture);
    if (!t) return KILN_ERR_NOT_FOUND;
    *out = t->live() ? t->image : 0;
    return KILN_OK;
}
KilnResult KILN_CALL read(KilnHandle texture, uint8_t* rgba, size_t capacity, size_t* bytes) {
    if (bytes) *bytes = 0;
    std::unique_lock lk(g_rt_mu);
    const krtex::Texture* t = g_core.find(texture);
    if (!t) return KILN_ERR_NOT_FOUND;
    auto* g = static_cast<Gpu*>(t->gpu);
    if (g && g->world && g->shown < 0 && g->held) g = g->held;  // the presented picture it holds (and its pixels)
    // A mod's own pixels (1.0): the copy the core keeps — no GPU round trip, the alpha included
    if (t->live() && t->has_pixels && t->set_readback) {
        const size_t need = size_t{t->width} * t->height * 4;
        if (bytes) *bytes = need;
        if (!rgba || capacity < need) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(rgba, t->upload.data(), need);
        return KILN_OK;
    }
    if (!t->live() || !t->pixels_serial || !g || !g->mapped || g->buffer_write != t->pixels_serial ||
        !kui::vk::use_done(t->pixels_serial) || g->format != t->format)
        return KILN_ERR_UNAVAILABLE;
    const size_t need = size_t{t->width} * t->height * 4;
    if (bytes) *bytes = need;
    if (!rgba || capacity < need) return KILN_ERR_BUFFER_TOO_SMALL;
    // the conversion runs without g_rt_mu: the overlay's frame (present thread) never waits for it. readers keeps the
    // buffer alive (collect_locked, device_gone) and keeps new copies out of it (record) until it is done.
    ++g->readers;
    const Gpu snap = *g;
    lk.unlock();
    if (!snap.coherent) {
        VkMappedMemoryRange range{VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE};
        range.memory = snap.buffer_memory;
        range.size = VK_WHOLE_SIZE;
        snap.fn->vkInvalidateMappedMemoryRanges(snap.device, 1, &range);
    }
    const size_t pitch = size_t{snap.width} * krtex::bytes_per_pixel(snap.format);
    const bool ok = krtex::to_rgba8(snap.format, snap.colorspace, static_cast<const uint8_t*>(snap.mapped), pitch, snap.width,
                                    snap.height, rgba);
    lk.lock();
    if (--g->readers == 0) g_readers_done.notify_all();
    return ok ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL release(KilnHandle texture) {
    std::lock_guard lk(g_rt_mu);
    std::vector<krtex::Retired> ended;
    const KilnResult rc = g_core.release(texture, ended);
    retired_locked(ended);
    sync_demand_locked();
    return rc;
}
KilnResult KILN_CALL clear(KilnOwner owner) {
    std::lock_guard lk(g_rt_mu);
    std::vector<krtex::Retired> ended;
    g_core.end_owner(owner, KILN_RENDER_TEXTURE_RELEASED, true, ended);
    retired_locked(ended);
    sync_demand_locked();
    return KILN_OK;
}
KilnResult KILN_CALL status(KilnRenderTextureStatus* out) {
    std::lock_guard lk(g_rt_mu);
    refresh_overlay_locked();
    return g_core.status(out, g_backend, g_bytes.load(std::memory_order_relaxed));
}

// ---- pixel upload (1.0, #440): the texture's own pixels ----

KilnResult KILN_CALL set_pixels(KilnHandle texture, const void* rgba, size_t size, uint32_t flags) {
    if (!rgba) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_rt_mu);
    refresh_overlay_locked();
    uint32_t over = 0;
    const KilnResult rc =
        g_core.set_pixels(texture, static_cast<const uint8_t*>(rgba), size, flags, now_ms(), g_backend, &over);
    if (over) {
        if (const krtex::Texture* t = g_core.find(texture)) warn_budget_locked(t->owner, over);
    }
    sync_demand_locked();
    return rc;
}

KilnResult KILN_CALL set_png(KilnHandle texture, const void* png, size_t size, uint32_t flags) {
    if (!png) return KILN_ERR_INVALID_ARGUMENT;
    // Decoded here, on the caller's thread (Kiln: decoding and the mipmaps happen there). Managed's IHDR check throws
    // the friendly ArgumentException naming both sizes first; this is the native defence.
    std::vector<uint8_t> rgba;
    uint32_t w = 0, h = 0;
    if (!kui::image_decode_png(png, size, &rgba, &w, &h)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_rt_mu);
    refresh_overlay_locked();
    if (const krtex::Texture* t = g_core.find(texture); t && t->live() && (w != t->width || h != t->height)) {
        // a PNG of another size than the texture's: texture_info's detail names both (the ABI doc promises it)
        char why[128];
        std::snprintf(why, sizeof why, "the PNG is %ux%u, the texture is %ux%u", w, h, t->width, t->height);
        g_core.detail(texture, why);
        return KILN_ERR_INVALID_ARGUMENT;
    }
    uint32_t over = 0;
    const KilnResult rc = g_core.set_pixels(texture, rgba.data(), rgba.size(), flags, now_ms(), g_backend, &over);
    if (over) {
        if (const krtex::Texture* t = g_core.find(texture)) warn_budget_locked(t->owner, over);
    }
    sync_demand_locked();
    return rc;
}

KilnResult KILN_CALL reads(KilnHandle texture, KilnRenderTextureReads* out) {
    if (!out || out->size < sizeof(KilnRenderTextureReads)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_rt_mu);
    const krtex::Texture* t = g_core.find(texture);
    if (!t) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->content = g_core.content_of(texture);
    // 0 while it holds nothing, 1 without mipmaps (a capture's picture has none); the chain's count once pixels are in
    out->mip_levels = t->live() && t->state == KILN_RENDER_TEXTURE_READY ? (t->has_pixels ? t->mip_levels : 1) : 0;
    const auto* g = static_cast<const Gpu*>(t->gpu);
    // what it holds on the GPU (image(s), staging, read-back buffer) and the CPU copy a set's read-back keeps
    out->memory_bytes = (g ? g->bytes : 0) + (t->has_pixels && t->set_readback ? uint64_t{t->width} * t->height * 4 : 0);
    return KILN_OK;
}

// ---- world captures: the scene tap ----

bool world_wanted() {
    const uint64_t due = g_world_due.load(std::memory_order_relaxed);
    return due != UINT64_MAX && now_ms() >= due;
}

void world_no_source(const char* why) {
    std::lock_guard lk(g_rt_mu);
    g_core.world_no_source(why);
    sync_demand_locked();
}

void world_source(bool feature, bool ok, const char* why) {
    {
        std::lock_guard lk(g_rt_mu);
        g_world_feature = feature;
        g_backend.world = feature && ok;
        krtex::say(g_backend.world_why, !feature ? "sigdb feature render.capture_world is off on this game build" : (why ? why : ""));
        if (!g_backend.world) g_core.world_no_source(g_backend.world_why);
        sync_demand_locked();
    }
    report_world_row(feature, ok, why);
}

uint32_t record_world(VkCommandBuffer cb, const WorldSource& src) {
    if (!cb || !src.view) return 0;
    // the overlay's failure (vk.cpp fail) waits for this CPU recording to leave and stops the next one, as faces.cpp
    // copy_depth: no descriptor update or command of Kiln's goes into the game's frame after the overlay failed
    auto work = kui::vkwork::gate.enter();
    if (!work) return 0;
    std::lock_guard lk(g_rt_mu);
    const uint64_t now = now_ms();
    // The copy is published at the overlay frame of the present after it: the game records, submits and presents a
    // frame on one thread (dev.33 frame evidence), so that present's semaphores follow this command buffer's submit.
    // Recorded on another thread than the presents (a game build that records ahead): one present later still.
    const bool cross = g_present_thread != std::thread::id{} && std::this_thread::get_id() != g_present_thread;
    if (cross && !g_world_cross_logged) {
        g_world_cross_logged = true;
        kui::logf(KILN_LOG_INFO, "render textures: the game's frame records on another thread than its presents; world captures show one frame later");
    }
    const uint64_t presents = kui::vk_presents() + (cross ? 1 : 0);
    std::vector<krtex::Retired> ended;
    uint32_t n = 0;
    for (const krtex::Job& job : g_core.plan_world(now)) {
        krtex::Texture* t = g_core.find(job.handle);
        auto* g = t ? static_cast<Gpu*>(t->gpu) : nullptr;
        if (!g || !g->world || g->writing >= 0) continue;  // its images are made at the next overlay frame
        auto wit = g_world_devs.find(g->device);
        WorldDev* wd = wit != g_world_devs.end() && wit->second->ok ? wit->second : nullptr;
        if (!wd) continue;
        if (job.pixels && (!g->mapped || g->readers)) continue;  // the buffer is made next frame / a read converts it now
        // the slot not shown: its last copy finished (published and that frame done) and no overlay frame samples it
        const int w = g->shown == 0 ? 1 : 0;
        auto& sl = g->slots[w];
        if ((sl.guard && !kui::vk::use_done(sl.guard)) || (sl.ext && !kui::vk::external_idle(sl.ext))) continue;
        float uv[4];
        if (!krtex::world_window(job.x0, job.y0, job.x1, job.y1, src.render_w, src.render_h, src.tex_w, src.tex_h, uv)) {
            g_core.job_failed(job.handle, KILN_RENDER_TEXTURE_FORMAT, "the part of the world asked for is empty at this render size", ended);
            continue;
        }
        Fns* fn = g->fn;
        const VkDescriptorImageInfo in{wd->sampler, src.view, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
        const VkDescriptorImageInfo out{VK_NULL_HANDLE, sl.view, VK_IMAGE_LAYOUT_GENERAL};
        VkWriteDescriptorSet wr[2] = {{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET}, {VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET}};
        wr[0].dstSet = wr[1].dstSet = sl.set;
        wr[0].dstBinding = 0;
        wr[0].descriptorCount = 1;
        wr[0].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
        wr[0].pImageInfo = &in;
        wr[1].dstBinding = 1;
        wr[1].descriptorCount = 1;
        wr[1].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
        wr[1].pImageInfo = &out;
        fn->vkUpdateDescriptorSets(g->device, 2, wr, 0, nullptr);
        // earlier readers of this image (overlay draws, scene surfaces, a read-back copy: earlier on the queue, all done:
        // checked above) -> this copy writes it (old contents discarded)
        image_barrier(fn, cb, sl.image, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL,
                      VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT, 0, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                      VK_ACCESS_SHADER_WRITE_BIT);
        fn->vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_COMPUTE, wd->pipeline);
        fn->vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_COMPUTE, wd->layout, 0, 1, &sl.set, 0, nullptr);
        const WorldPush push{{uv[0], uv[1], uv[2], uv[3]}, {g->width, g->height}, {0, 0}};
        fn->vkCmdPushConstants(cb, wd->layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof push, &push);
        fn->vkCmdDispatch(cb, (g->width + 7) / 8, (g->height + 7) / 8, 1);
        if (job.pixels) {
            image_barrier(fn, cb, sl.image, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                          VK_ACCESS_SHADER_WRITE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_READ_BIT);
            VkBufferImageCopy copy{};
            copy.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
            copy.imageExtent = {g->width, g->height, 1};
            fn->vkCmdCopyImageToBuffer(cb, sl.image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, g->buffer, 1, &copy);
            VkBufferMemoryBarrier bb{VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER};
            bb.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            bb.dstAccessMask = VK_ACCESS_HOST_READ_BIT;
            bb.srcQueueFamilyIndex = bb.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            bb.buffer = g->buffer;
            bb.size = VK_WHOLE_SIZE;
            fn->vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 0, nullptr, 1, &bb, 0, nullptr);
            image_barrier(fn, cb, sl.image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                          VK_PIPELINE_STAGE_TRANSFER_BIT, 0, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT);
            g->buffer_before = g->buffer_write;
            g->buffer_write = UINT64_MAX;  // in flight: no read until the frame that publishes it says so
        } else {
            image_barrier(fn, cb, sl.image, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                          VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_SHADER_WRITE_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                          VK_ACCESS_SHADER_READ_BIT);
        }
        g->writing = w;
        g->copy_presents = presents;
        g->copy_guard = 0;
        g_core.world_recorded(job.handle, presents, now, job.pixels);
        ++n;
    }
    retired_locked(ended);
    sync_demand_locked();
    return n;
}

// ---- scene surfaces ----

bool surface_source(KilnHandle texture, SurfaceSource* out) {
    if (!out) return false;
    std::lock_guard lk(g_rt_mu);
    krtex::Texture* t = g_core.find(texture);
    if (!t || t->state != KILN_RENDER_TEXTURE_READY || !t->gpu) return false;
    auto* g = static_cast<Gpu*>(t->gpu);
    if (g->world && g->shown < 0 && g->held) g = g->held;  // no world copy published yet: the presented picture it holds
    uint64_t ext = 0;
    if (g->world) {
        if (g->shown < 0) return false;
        ext = g->slots[g->shown].ext;
    } else if (g->pixels) {
        if (g->pix_shown < 0) return false;  // no upload published yet
        ext = g->pix[g->pix_shown].ext;
    } else {
        if (g->layout != VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL) return false;
        ext = g->ext;
    }
    uint64_t tex_id = 0;
    if (!ext || !kui::vk::external_sample(ext, &tex_id)) return false;  // marks this overlay frame's use
    out->tex_id = tex_id;
    out->format = g->format;
    out->colorspace = g->colorspace;
    out->width = g->width;
    out->height = g->height;
    out->mip_levels = g->pixels ? g->mip_levels : 1;  // the surface's sampler reads the chain (1.0)
    return true;
}

}  // namespace kui::rtex
