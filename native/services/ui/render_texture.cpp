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
// A mod's own pictures (1.0, #440): texture_set_pixels and texture_set_png decode, copy and make the mip chain on the
// caller's thread without g_rt_mu, which the present thread takes every frame. The overlay's frames then copy the bytes
// into a staging buffer (stage_locked, a few MiB a frame: a 4096x4096 picture with mipmaps is 85), record the copy into
// the one of the texture's two RGBA8 images no frame in flight samples (record_upload), and show it (frame_end). A new
// image is made only when the levels differ or a capture was there: the record it replaces is held, and shows, until then.
// The staging buffer goes a second after its last use, the bytes in the computer's memory at once (read-back keeps the
// picture, not its chain).
// Credit: the snapshot this serves (a picture of the frame taken while something hides it, shown on a plane in the world)
// follows GreeneyeDS' Town Portals (MIT, town-portals-enshrouded); see docs/kiln/services/render-textures.md.
#include "render_texture_vk.h"
#include "photo.h"
#include "camera_photo.h"
#include "gpu_frames.h"
#include "frame_stages.h"
#include "scene_picture.h"

#include <atomic>
#include <condition_variable>
#include <cstdio>
#include <cstring>
#include <initializer_list>
#include <mutex>
#include <new>
#include <string>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "../../core/src/owners_internal.h"  // kiln.internal.owners: the id of the mod a warning is about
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
    uint64_t photo{}; // private candidate, including a separate readback buffer
    bool world = false;
    bool whole_view = false;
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
    uintptr_t copy_graph{}, copy_graphics{};
    uint64_t copy_frame{};        // camera candidate, including after cancellation
    uint32_t copy_unanswered = 0;  // retired: overlay frames submitted in a row while photo_clock could not answer
    VkDescriptorPool pool = VK_NULL_HANDLE;  // the device's world pool the slots' sets came from
    // the record this one replaced: its picture shows (and reads back) until this one has a picture of its own, and it
    // is the texture's record again when that never comes (a world capture refused or stopped before its first copy, a
    // frame that never ran)
    Gpu* held = nullptr;
    // ---- a mod's own pictures (1.0, #440): two RGBA8 images taking turns, so an upload never writes the image an
    // overlay frame in flight samples; the second is made at the first swap (2048x1024 with mipmaps: 11 MB, then 21) ----
    bool pixels = false;
    uint32_t mip_levels = 0;        // of both images
    struct PixSlot {
        VkImage image = VK_NULL_HANDLE;
        VkDeviceMemory memory = VK_NULL_HANDLE;
        uint64_t ext = 0;           // its overlay external texture (registered once shown)
        uint64_t guard = 0;         // the overlay frame that recorded the last copy into it
        bool written = false;       // a picture in it was shown at least once
    } pix[2];
    int pix_shown = -1;             // the slot the overlay samples
    int pix_writing = -1;           // the slot the frame under way copies into
};

// The host-visible buffer a texture's pictures go through on their way to the GPU.
struct Staging {
    VkDevice device = VK_NULL_HANDLE;
    Fns* fn = nullptr;
    VkBuffer buffer = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    void* mapped = nullptr;
    bool coherent = true;
    size_t size = 0;            // bytes it takes
    uint64_t bytes = 0;         // of memory (g_bytes)
    uint64_t set = 0;           // the picture in it (PixelSet::id)
    size_t filled = 0;          // its bytes copied in so far
    uint64_t serial = 0;        // the last overlay frame that copies out of it
    uint64_t used_ms = 0;
};
constexpr size_t kStageBytes = 8u << 20;      // copied into staging buffers a frame, all textures: a millisecond or two
constexpr uint64_t kStagingKeepMs = 1000;     // a staging buffer not used for this long goes
// A retired camera copy whose frame clock cannot answer for its graph and device counts as done after this many overlay
// frames submitted in a row (about two seconds at 60 frames a second): a graph the game let go of has none in flight.
constexpr uint32_t kCopyUnanswered = 120;

// The device's world copy objects (made on the present thread when a world capture is first asked for).
struct WorldDev {
    VkDevice device = VK_NULL_HANDLE;
    VkDescriptorSetLayout dsl = VK_NULL_HANDLE;
    VkPipelineLayout layout = VK_NULL_HANDLE;
    VkPipeline pipeline = VK_NULL_HANDLE;
    VkDescriptorPool pool = VK_NULL_HANDLE;
    VkSampler sampler = VK_NULL_HANDLE;
    VkPipeline depth = VK_NULL_HANDLE;  // the same layout, for a kept picture's depth
    // The kept game pictures' sets: one a copy, free again once the GPU finished the game frame it went into.
    struct Set {
        VkDescriptorSet set = VK_NULL_HANDLE;
        uint64_t frame = 0;
    };
    std::vector<Set> kept;
    bool ok = false, tried = false;
};
struct WorldPush {
    float window[4];
    uint32_t size[2];
    uint32_t pad[2];
};
// kiln-game-value: not a game value: Kiln's own shader push constants
static_assert(sizeof(WorldPush) == 32, "scene_capture.comp's push constants");
constexpr uint32_t kWorldSets = 2 * kui::img::kMaxImages + 128;  // two slots a texture (every image record one), some retired

std::mutex g_rt_mu;
std::condition_variable g_readers_done;  // a texture_read let go of its buffer (with g_rt_mu)
krtex::Core g_core;
krtex::Backend g_backend;
std::unordered_map<VkDevice, Fns*> g_fns;
std::vector<Gpu*> g_retired;
std::unordered_map<KilnHandle, Staging> g_staging;  // by texture
std::unordered_set<KilnOwner> g_gone_owners;  // retired owners: they cannot make textures again
std::atomic<uint64_t> g_bytes{0};
std::atomic<bool> g_has_retired{false} /* or staging buffers */, g_cap_dirty{true};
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

kui::photo::Lease g_photo;
kui::photo::Attempt g_camera;
bool g_changing{}, g_cleanup{};
uint64_t g_request{}, g_epoch{};

// A world capture waits for its images (made at the next overlay frame) or a retired world record waits for a frame after
// its copy: the overlay draws a frame now.
bool world_needs_frame_locked() {
    bool need = false;
    g_core.each_live([&](krtex::Texture& t) {
        const auto* g = static_cast<const Gpu*>(t.gpu);
        if (t.pending && t.world && (!g || !g->world || (t.borrowed() && g->photo != t.photo.generation))) need = true;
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
    g_has_retired.store(!g_retired.empty() || !g_staging.empty(), std::memory_order_relaxed);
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
// A pixel record's copies have finished on the GPU, one of the frame under way included (its slot's guard).
bool pixel_copies_done(const Gpu* g) {
    for (const auto& sl : g->pix)
        if (sl.guard && !kui::vk::use_done(sl.guard)) return false;
    return true;
}
// The record has a picture of its own to draw.
bool shows(const Gpu* g) {
    return g->world ? g->shown >= 0 : g->pixels ? g->pix_shown >= 0 : g->layout == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
}
// The record whose picture a texture shows now: the one its record holds until it has a picture itself. Every reader of
// what shows (draws, surfaces, read-back) goes through this.
Gpu* showing(void* gpu) {
    auto* g = static_cast<Gpu*>(gpu);
    while (g && g->held && !shows(g)) g = g->held;
    return g;
}
// The external texture of the picture it shows (0: none).
uint64_t shown_ext(const Gpu* g) {
    if (!shows(g)) return 0;
    return g->world ? g->slots[g->shown].ext : g->pixels ? g->pix[g->pix_shown].ext : g->ext;
}
void destroy_staging(Staging& s) {
    if (s.mapped) s.fn->vkUnmapMemory(s.device, s.memory);
    if (s.buffer) s.fn->vkDestroyBuffer(s.device, s.buffer, nullptr);
    if (s.memory) s.fn->vkFreeMemory(s.device, s.memory, nullptr);
    g_bytes.fetch_sub(s.bytes, std::memory_order_relaxed);
    s = {};
}
void retired_locked(const std::vector<krtex::Retired>& ended) {
    for (const auto& r : ended) {
        retire_locked(static_cast<Gpu*>(r.gpu));
        if (r.image) kui::image_free(r.image);
        if (r.texture) kui::scene_pictures::drop(r.texture);
    }
}
void collect_locked() {
    std::erase_if(g_retired, [](Gpu* g) {
        if (g->readers || !kui::vk::use_done(g->last) || !externals_gone(g) || !world_copies_done(g) || !pixel_copies_done(g))
            return false;
        destroy(g);
        return true;
    });
    // staging buffers: at once when their texture ended, else a second after the last picture went through (a slideshow
    // that swaps faster goes on with the same one)
    const uint64_t now = g_staging.empty() ? 0 : now_ms();
    std::erase_if(g_staging, [&](auto& kv) {
        Staging& s = kv.second;
        const krtex::Texture* t = g_core.find(kv.first);
        if (t && t->live() && (t->set_waits() || now - s.used_ms < kStagingKeepMs)) return false;
        if (s.serial && !kui::vk::use_done(s.serial)) return false;
        destroy_staging(s);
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

// ---- a mod's own pictures (1.0, #440; present thread, g_rt_mu) ----

// Memory for `req` of the first of the wanted kinds the device has (any at all, last), bound by the caller.
bool allocate(Fns* fn, VkDevice device, const VkMemoryRequirements& req, std::initializer_list<VkMemoryPropertyFlags> kinds,
              VkDeviceMemory* out, uint32_t* type) {
    *type = UINT32_MAX;
    for (VkMemoryPropertyFlags kind : kinds)
        if (*type == UINT32_MAX) *type = fn->memory_type(req.memoryTypeBits, kind);
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    ai.allocationSize = req.size;
    ai.memoryTypeIndex = *type;
    if (*type != UINT32_MAX && fn->vkAllocateMemory(device, &ai, nullptr, out) == VK_SUCCESS) return true;
    *out = VK_NULL_HANDLE;
    return false;
}

// One of a pixel record's two images, with the whole mip chain (read-back is the copy the core keeps: no TRANSFER_SRC).
bool make_pixel_slot(Gpu* g, int slot) {
    VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ci.imageType = VK_IMAGE_TYPE_2D;
    ci.format = g->format;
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
    uint32_t type = 0;
    if (!allocate(g->fn, g->device, req, {VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, 0}, &sl.memory, &type) ||
        g->fn->vkBindImageMemory(g->device, sl.image, sl.memory, 0) != VK_SUCCESS) {
        g->fn->vkDestroyImage(g->device, sl.image, nullptr);
        if (sl.memory) g->fn->vkFreeMemory(g->device, sl.memory, nullptr);
        sl.image = VK_NULL_HANDLE;
        sl.memory = VK_NULL_HANDLE;
        return false;
    }
    g->bytes += req.size;
    g_bytes.fetch_add(req.size, std::memory_order_relaxed);
    return true;
}

// The record of a mod's own pictures, with its first image. Its format and colour space are the pictures' own, whatever
// the swapchain: a switch between SDR and HDR keeps them, as it keeps a world capture's.
Gpu* make_pixel_gpu(Fns* fn, VkDevice device, uint32_t w, uint32_t h, uint32_t mip_levels) {
    auto* g = new Gpu;
    g->device = device, g->fn = fn, g->pixels = true, g->width = w, g->height = h, g->mip_levels = mip_levels;
    g->format = static_cast<VkFormat>(krtex::kPixelFormat);
    g->colorspace = static_cast<VkColorSpaceKHR>(krtex::kPixelColorspace);
    if (make_pixel_slot(g, 0)) return g;
    destroy(g);
    return nullptr;
}

// A staging buffer of `size` bytes, mapped. False: nothing was made.
bool make_staging(Fns* fn, VkDevice device, size_t size, Staging* out) {
    Staging s;
    s.fn = fn, s.device = device, s.size = size;
    VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bi.size = size;
    bi.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
    bi.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    if (fn->vkCreateBuffer(device, &bi, nullptr, &s.buffer) != VK_SUCCESS) return false;
    VkMemoryRequirements req{};
    fn->vkGetBufferMemoryRequirements(device, s.buffer, &req);
    // written once, front to back, and never read by the CPU: plain coherent memory before cached
    constexpr VkMemoryPropertyFlags visible = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT, coherent = VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    uint32_t type = 0;
    if (!allocate(fn, device, req, {visible | coherent, visible}, &s.memory, &type) ||
        fn->vkBindBufferMemory(device, s.buffer, s.memory, 0) != VK_SUCCESS ||
        fn->vkMapMemory(device, s.memory, 0, VK_WHOLE_SIZE, 0, &s.mapped) != VK_SUCCESS) {
        s.mapped = nullptr;
        destroy_staging(s);
        return false;
    }
    s.coherent = (fn->memory.memoryTypes[type].propertyFlags & coherent) != 0;
    s.bytes = req.size;
    g_bytes.fetch_add(s.bytes, std::memory_order_relaxed);
    *out = s;
    return true;
}

// A pixel texture's external registration: the view keeps the pixels' own alpha (a mod's picture may be a cut-out; a
// swapchain's alpha is whatever the game left there, which is why register_image_locked forces it to 1) and covers
// the whole mip chain: the surface's sampler reads the levels, and the image view needs the level count too.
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
        if (w->depth) fn->vkDestroyPipeline(w->device, w->depth, nullptr);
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
    if (ok) {  // a kept picture works without its depth, so a failure here only leaves that out
        sm.codeSize = sizeof kui::scene::kSceneDepthSpv;
        sm.pCode = kui::scene::kSceneDepthSpv;
        module = VK_NULL_HANDLE;
        if (fn->vkCreateShaderModule(device, &sm, nullptr, &module) == VK_SUCCESS) {
            VkComputePipelineCreateInfo ci{VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO};
            ci.stage = {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_COMPUTE_BIT, module, "main", nullptr};
            ci.layout = w->layout;
            if (fn->vkCreateComputePipelines(device, VK_NULL_HANDLE, 1, &ci, nullptr, &w->depth) != VK_SUCCESS) w->depth = VK_NULL_HANDLE;
            fn->vkDestroyShaderModule(device, module, nullptr);
        }
    }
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
// The images a record draws from, and those of the one it holds, are registered again when the overlay dropped them (a new
// swapchain, its drawing's device).
void register_again_locked(Gpu* g) {
    const auto dropped = [](uint64_t& ext) {
        const auto st = ext ? kui::vk::external_state(ext) : kui::vkext::State::unknown;
        if (st != kui::vkext::State::dropped && st != kui::vkext::State::unknown) return false;
        if (ext) kui::vk::release_external(ext);
        return true;
    };
    if (g->pixels) {
        for (int i = 0; i < 2; ++i)
            if (g->pix[i].written && dropped(g->pix[i].ext)) g->pix[i].ext = register_pixel_locked(g, i);
    } else if (g->world) {
        for (auto& sl : g->slots)
            if (sl.written && dropped(sl.ext)) sl.ext = register_image_locked(g, sl.image);
    } else if (shows(g) && dropped(g->ext)) {
        g->ext = register_locked(g);
    }
    if (g->held) register_again_locked(g->held);
}
// A world capture refused or stopped before its first copy: the record it was to replace is the texture's again.
Gpu* settled_locked(krtex::Texture& t) {
    auto* g = static_cast<Gpu*>(t.gpu);
    if (g && g->world && g->held && g->shown < 0 && !t.pending && !t.world_pending) {
        t.gpu = std::exchange(g->held, nullptr);
        retire_locked(g);
    }
    return static_cast<Gpu*>(t.gpu);
}

// `levels`: the image's mip levels the barrier covers (1 for the captures' single-level images; a pixel texture's
// whole chain, 1.0: every level the copy writes and the sampler reads must be transitioned)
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
    // ui.render_texture_upload (1.0) beside it: a mod's own picture needs the overlay only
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

// One owner may be installing, using or removing the local hide. The texture lock
// serializes admissions, cancellation and publication. No link changes under it.
struct PhotoExit {
    bool detach{};
    ~PhotoExit() {
        if (!detach) return;
        kui::photo::disconnect();
        std::lock_guard lock(g_rt_mu);
        g_changing = false;
    }
    void end(uint32_t state, uint32_t reason = 0, const char* detail = "") {
        if (!g_photo.handle) return;
        kui::photo::workers.clear();
        kui::photo::deadline_id.store(0);
        if (g_camera.api) g_camera.api->release(g_photo.id);
        const auto now = now_ms();
        if (auto* t = g_core.find(g_photo.handle)) {
            t->photo.elapsed_ms = uint32_t(now - g_photo.start);
            t->photo.state = state;
            if (g_camera.api && t->camera) {
                if (state == KILN_PHOTO_READY) t->camera->picture = g_camera.stamp(*t);
                kui::photo::progress(*t->camera, t->photo, g_camera.waiting);
                if (reason) kui::photo::explain(*t->camera, reason, detail);
            }
            if (state != KILN_PHOTO_READY) {
                t->pending = t->world_pending = false;
                // Discard only this request's candidate. Even a readback in flight
                // must never overwrite the previous picture's pixel buffer.
                auto* g = static_cast<Gpu*>(t->gpu);
                if (g && g->photo == g_photo.id) {
                    t->gpu = std::exchange(g->held, nullptr);
                    retire_locked(g);
                }
            }
        }
        g_core.each_live([&](krtex::Texture& t) {
            if (t.pending && t.world && t.due_ms < now) t.due_ms = now;
        });
        g_photo = {};
        g_camera = {};
        detach = g_changing = true;
        sync_demand_locked();
    }
    bool valid(uint64_t now) {
        if (g_photo.expired(now)) end(KILN_PHOTO_TIMEOUT);
        else if (g_camera.api && (!g_camera.valid(now) || kui::owner_gone(g_camera.pin.owner)))
            end(KILN_PHOTO_CANCELLED, KILN_CAMERA_PHOTO_REVISION, "The camera, revision or local player changed or expired.");
        else return true;
        return false;
    }
    void conflict() {
        end(KILN_PHOTO_CANCELLED, KILN_CAMERA_PHOTO_DRAW, "The selected camera, primary view and completed frame did not agree.");
    }
};

// Not `owner_retiring`: in namespace kui that name is ui.h's, which knows nothing of render textures.
void KILN_CALL texture_owner_retiring(KilnOwner owner, void*) {
    PhotoExit exit;
    std::lock_guard lk(g_rt_mu);
    if (auto* t = g_core.find(g_photo.handle); t && t->owner == owner) exit.end(KILN_PHOTO_CANCELLED);
    g_gone_owners.insert(owner);
    std::vector<krtex::Retired> ended;
    g_core.end_owner(owner, KILN_RENDER_TEXTURE_OWNER, true, ended);
    retired_locked(ended);
    sync_demand_locked();
}
void KILN_CALL world_event(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_CLIENT) return;
    PhotoExit exit;
    std::lock_guard lk(g_rt_mu);
    if (e->event != KILN_WORLD_STARTED || e->session != g_photo.session) {
        ++g_epoch;
        exit.end(KILN_PHOTO_CANCELLED);
    }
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
    PhotoExit exit;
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
    if (!g_core.size() && g_retired.empty() && g_staging.empty()) return;
    g_core.picture(g_backend.format, g_backend.colorspace);
    g_core.picture_works(g_backend);
    std::vector<krtex::Retired> ended;
    // textures of a device the game no longer draws with end; dropped textures (a new swapchain) register again
    g_core.end_gpu([&](void* g) { return static_cast<Gpu*>(g)->device != f.device; }, "the game draws with another Vulkan device now", ended);
    if (g_photo.handle) {
        auto* t = g_core.find(g_photo.handle);
        if (!t || !t->live() || !fn) exit.end(KILN_PHOTO_UNAVAILABLE);
        else exit.valid(now_ms());
    }
    std::vector<KilnHandle> world_failed;
    g_core.each_live([&](krtex::Texture& t) {
        auto* g = static_cast<Gpu*>(t.gpu);
        // a world capture waits: its two images, the copy pipeline and the read-back buffer are made here (never on the
        // game's render thread); the record it had is held (still shown) until the first copy is published
        const bool candidate = t.borrowed() && (!g || g->photo != t.photo.generation);
        if (t.pending && t.world && fn && (candidate || !g || !g->world || (t.want_pixels && !g->mapped))) {
            WorldDev* wd = world_dev_locked(fn, f.device);
            if (!wd) {
                world_failed.push_back(t.handle);
                return;
            }
            if (candidate) {
                Gpu* fresh = make_world_gpu(fn, wd, f.device, t.width, t.height);
                if (!fresh || (t.want_pixels && !make_buffer(fresh))) {
                    retire_locked(fresh);
                    t.refusal = KILN_RENDER_TEXTURE_GPU_MEMORY;
                    krtex::say(t.detail, "The graphics card could not make a photo.");
                    exit.end(KILN_PHOTO_UNAVAILABLE);
                    return;
                }
                fresh->photo = t.photo.generation;
                fresh->held = g;
                t.gpu = g = fresh;
            } else if (!g || !g->world) {
                Gpu* old = g;
                t.gpu = g = make_world_gpu(fn, wd, f.device, t.width, t.height);
                if (g && old && shows(showing(old))) g->held = old;
                else retire_locked(old);
            }
            if (!g || (t.want_pixels && !g->mapped && !g->readers && !make_buffer(g))) {
                g_core.job_failed(t.handle, KILN_RENDER_TEXTURE_GPU_MEMORY,
                                  !g ? "the texture's world images or their memory could not be made"
                                     : "the texture's read-back buffer could not be made", ended);
                return;
            }
        }
        if (Gpu* now = settled_locked(t)) register_again_locked(now);
    });
    if (!world_failed.empty()) {
        for (KilnHandle h : world_failed)
            if (krtex::Texture* t = g_core.find(h)) {
                t->pending = t->repeat = false;
                t->refusal = KILN_RENDER_TEXTURE_NO_WORLD_SOURCE;
                krtex::say(t->detail, "no picture of the world before the HUD: the copy's compute pipeline could not be made on this GPU");
            }
    }
    if (g_photo.handle && !g_core.find(g_photo.handle)->pending && !g_core.find(g_photo.handle)->world_pending)
        exit.end(KILN_PHOTO_NO_SOURCE);
    if (!g_photo.handle) g_core.world_stale(now_ms(), krtex::kWorldWaitMs, "the game drew no upscaler pass for 2 seconds (no world on screen)");
    retired_locked(ended);
    collect_locked();
    sync_demand_locked();
}

// Copies the pictures mods set into staging buffers, longest waiting first and kStageBytes a frame: a big one takes a few
// frames, and no frame of the game waits long for it. A picture that is all in is recorded as soon as plan() says so.
void stage_locked(const Frame& f, Fns* fn, uint64_t now) {
    constexpr VkFormatFeatureFlags need = VK_FORMAT_FEATURE_TRANSFER_DST_BIT | VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT;
    size_t room = kStageBytes;
    for (const KilnHandle h : g_core.to_stage()) {
        krtex::PixelSet* set = g_core.take(h);
        if (!set) continue;
        if (!fn || (fn->features_of(static_cast<VkFormat>(krtex::kPixelFormat)) & need) != need) {
            g_core.set_failed(h, KILN_RENDER_TEXTURE_FORMAT,
                              fn ? "this GPU does not draw 8-bit RGBA pictures" : "the Vulkan functions a picture needs are missing on the game's device");
            continue;
        }
        const size_t bytes = set->bytes();
        auto it = g_staging.find(h);
        if (it != g_staging.end() && it->second.set != set->id) {
            // the buffer holds the picture before this one: free once no frame in flight copies out of it
            if (it->second.serial && !kui::vk::use_done(it->second.serial)) continue;
            if (it->second.device != f.device || it->second.size < bytes) {
                destroy_staging(it->second);
                it = g_staging.erase(it), it = g_staging.end();
            }
        }
        if (it == g_staging.end()) {
            Staging made;
            if (!make_staging(fn, f.device, bytes, &made)) {
                g_core.set_failed(h, KILN_RENDER_TEXTURE_GPU_MEMORY, "no memory left for the buffer that brings the picture to the graphics card");
                continue;
            }
            it = g_staging.emplace(h, made).first;
        }
        Staging& s = it->second;
        if (s.set != set->id) s.set = set->id, s.filled = 0;
        s.used_ms = now;
        const auto copy = [&](const std::vector<uint8_t>& from, size_t at) {  // `from` goes to `at` of the buffer
            if (s.filled < at || s.filled >= at + from.size()) return;
            const size_t n = std::min(room, at + from.size() - s.filled);
            std::memcpy(static_cast<uint8_t*>(s.mapped) + s.filled, from.data() + (s.filled - at), n);
            s.filled += n;
            room -= n;
        };
        copy(*set->base, 0);
        if (set->rest) copy(*set->rest, set->base->size());
        if (s.filled < bytes) return;  // this frame's share is used up: the rest at the next ones
        if (!s.coherent) {
            VkMappedMemoryRange range{VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE};
            range.memory = s.memory;
            range.size = VK_WHOLE_SIZE;
            fn->vkFlushMappedMemoryRanges(s.device, 1, &range);
        }
        g_core.set_staged(h);
    }
}

// Records the copy of a texture's staged picture into the image it does not show; frame_end shows it. False: a frame in
// flight still uses that image (a later frame records it), or the picture was refused (the one that shows stays).
bool record_upload(const Frame& f, const krtex::Job& job, krtex::Texture* t, Fns* fn, uint64_t now) {
    const auto st = g_staging.find(job.handle);
    if (!fn || st == g_staging.end() || st->second.set != t->taken.id || st->second.device != f.device) {
        g_core.set_failed(job.handle, KILN_RENDER_TEXTURE_DEVICE, "the game draws with another Vulkan device now: set the picture again");
        return false;
    }
    Gpu* g = settled_locked(*t);
    Gpu* made = nullptr;
    if (!g || !g->pixels || g->mip_levels != t->taken.levels) {  // the first one, after a capture, or with other levels
        g = made = make_pixel_gpu(fn, f.device, job.width, job.height, t->taken.levels);
        if (!g) {
            g_core.set_failed(job.handle, KILN_RENDER_TEXTURE_GPU_MEMORY, "the graphics card has no memory left for the picture");
            return false;
        }
    }
    const int w = g->pix_shown == 0 ? 1 : 0;
    auto& sl = g->pix[w];
    if ((sl.guard && !kui::vk::use_done(sl.guard)) || (sl.ext && !kui::vk::external_idle(sl.ext))) return false;
    if (!sl.image && !make_pixel_slot(g, w)) {
        g_core.set_failed(job.handle, KILN_RENDER_TEXTURE_GPU_MEMORY,
                          "the graphics card has no memory left for the texture's second picture (the first one shows until it is in)");
        return false;
    }
    VkCommandBuffer cb = f.commands;
    // earlier readers of this image (overlay draws, scene surfaces: earlier on the queue, all done: checked above)
    // -> this copy writes it (old contents discarded); every level is copied and sampled, so every level changes layout
    image_barrier(fn, cb, sl.image, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                  VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT, 0, VK_PIPELINE_STAGE_TRANSFER_BIT,
                  VK_ACCESS_TRANSFER_WRITE_BIT, g->mip_levels);
    VkDeviceSize off = 0;
    for (uint32_t l = 0; l < g->mip_levels; ++l) {
        VkBufferImageCopy c{};  // rows without gaps: 4 bytes a texel
        c.bufferOffset = off;
        c.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, l, 0, 1};
        c.imageExtent = {std::max(1u, g->width >> l), std::max(1u, g->height >> l), 1};
        fn->vkCmdCopyBufferToImage(cb, st->second.buffer, sl.image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &c);
        off += krtex::mip_level_size(g->width, g->height, l);
    }
    image_barrier(fn, cb, sl.image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                  VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                  VK_ACCESS_SHADER_READ_BIT, g->mip_levels);
    g->pix_writing = w;
    sl.guard = st->second.serial = f.serial;
    st->second.used_ms = now;
    if (made) {
        made->held = static_cast<Gpu*>(t->gpu);
        t->gpu = made;
    }
    g_core.set_recorded(job.handle, f.serial, now);
    return true;
}

bool record(const Frame& f) {
    std::lock_guard lk(g_rt_mu);
    const uint64_t now = now_ms();
    Fns* fn = fns_locked(f);
    std::vector<krtex::Retired> ended;
    const VkFormatFeatureFlags features = fn ? fn->features_of(f.format) : 0;
    stage_locked(f, fn, now);
    const std::vector<krtex::Job> jobs = g_core.plan(now, g_photo.handle);
    bool swap_ready = false, any = false;
    const VkFilter filter = (features & VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT) ? VK_FILTER_LINEAR : VK_FILTER_NEAREST;
    for (const krtex::Job& job : jobs) {
        krtex::Texture* t = g_core.find(job.handle);
        if (!t) continue;
        if (job.upload) {
            if (record_upload(f, job, t, fn, now)) any = true;
            continue;
        }
        char why[128];
        const uint32_t refusal = krtex::backend_refusal(g_backend, why);
        if (refusal != KILN_RENDER_TEXTURE_OK || !fn) {
            g_core.job_failed(job.handle, refusal ? refusal : static_cast<uint32_t>(KILN_RENDER_TEXTURE_FORMAT),
                              refusal ? why : "the Vulkan functions captures need are missing on the game's device", ended);
            continue;
        }
        int32_t src[4];
        if (!krtex::source_rect(job.x0, job.y0, job.x1, job.y1, f.extent.width, f.extent.height, src)) {
            g_core.job_failed(job.handle, KILN_RENDER_TEXTURE_FORMAT, "the part of the picture asked for is empty at this size", ended);
            continue;
        }
        auto* g = static_cast<Gpu*>(t->gpu);
        // a new picture format, or a record of the world's or a mod's pictures: a new image; the record before it is held,
        // and shows, until this frame ran (frame_end)
        Gpu* before = nullptr;
        if (g && (g->world || g->pixels || g->format != f.format || g->colorspace != f.colorspace)) {
            if (g->world) t->world_pending = false;  // its unpublished world copy is abandoned: no frame shows that record
            before = std::exchange(g, nullptr);
        }
        if (!g) {
            g = make_gpu(fn, f.device, job.width, job.height, f.format, f.colorspace);
            if (!g) {
                g_core.job_failed(job.handle, KILN_RENDER_TEXTURE_GPU_MEMORY, "the texture's GPU image or its memory could not be made", ended);
                continue;
            }
            g->held = before;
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
    PhotoExit exit;
    std::lock_guard lk(g_rt_mu);
    if (g_photo.handle) exit.valid(now_ms());
    auto claim = [&](krtex::Texture& t) {
        if (!g_camera.api || t.handle != g_photo.handle) return true;
        auto& e = g_camera.exposure;
        if (!e.joined()) return false;
        auto* g = static_cast<Gpu*>(t.gpu);
        uint64_t through{};
        if (!serial || !g || !g->world || g->writing < 0 || g->photo != g_photo.id ||
            g->copy_presents != t.world_presents || t.owner != g_camera.pin.owner || t.session != g_camera.pin.session ||
            !gpu_frames::photo_clock(g_camera.graph, g_camera.device, through)) {
            exit.conflict();
            return false;
        }
        if (through < e.number) return false;
        // Register the private slot and reserve room to retire the old
        // picture before handing over the irreversible publication claim.
        auto& slot = g->slots[g->writing];
        size_t held = 1;
        for (auto* old = g->held; old; old = old->held) ++held;
        try { g_retired.reserve(g_retired.size() + held); }
        catch (...) { return false; }
        if (!slot.ext) slot.ext = register_image_locked(g, slot.image);
        if (!slot.ext) {
            exit.end(KILN_PHOTO_UNAVAILABLE, KILN_CAMERA_PHOTO_UNAVAILABLE, "The overlay could not register the new picture.");
            return false;
        }
        if (!exit.valid(now_ms())) return false;
        const auto hold = g_camera.api->valid(g_camera.pin, true);
        if (hold == kphoto::Hold::gone)
            exit.end(KILN_PHOTO_CANCELLED, KILN_CAMERA_PHOTO_REVISION, "The camera was withdrawn before publication.");
        return hold == kphoto::Hold::held;  // busy: the picture is done, the next overlay frame asks again
    };
    // world copies recorded in the game's frames before this present: published (this frame waited for that present)
    for (const krtex::Published& p : g_core.world_publish(serial, g_frame_presents, submitted, claim)) {
        auto* g = static_cast<Gpu*>(p.gpu);
        if (!g || !g->world || g->writing < 0) continue;
        auto& sl = g->slots[g->writing];
        sl.guard = serial;
        sl.written = true;
        g->shown = g->writing;
        g->writing = -1;
        g->copy_graph = 0;
        g->last = serial;
        if (g->held) retire_locked(std::exchange(g->held, nullptr));  // the presented picture it showed until now
        if (!sl.ext) sl.ext = register_image_locked(g, sl.image);
        const krtex::Texture* t = g_core.find(p.handle);
        if (t && t->pixels_serial == serial) g->buffer_write = serial;
        if (p.handle == g_photo.handle) exit.end(KILN_PHOTO_READY);
    }
    // retired world records whose copy was in flight: this submitted frame came after it (done: the copy is too)
    if (submitted)
        for (Gpu* g : g_retired) {
            if (!g->world || g->writing < 0 || g->copy_guard || g->copy_presents >= g_frame_presents) continue;
            // A cancelled camera copy has the same submit dependency as a displayed one. While the clock cannot answer for
            // the recorded graph and device (switched off, or the game let go of that graph), the overlay's own submitted
            // frames count: a graph the game let go of has no frame left in flight after kCopyUnanswered of them.
            uint64_t through{};
            if (g->copy_graph) {
                if (!gpu_frames::photo_clock(g->copy_graph, g->copy_graphics, through)) {
                    if (++g->copy_unanswered < kCopyUnanswered) continue;
                } else {
                    g->copy_unanswered = 0;
                    if (through < g->copy_frame) continue;
                }
            }
            g->copy_guard = serial;
        }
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
        if (submitted) {
            g->layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            if (g->held) retire_locked(std::exchange(g->held, nullptr));  // the picture it showed until now
        } else if (g->buffer_write == serial) g->buffer_write = g->buffer_before;  // the copy never ran: the older pixels stay
    });
    // a mod's own pictures recorded in this frame (1.0): they show from now on. Not submitted: the core has them recorded
    // again, and a record made for one goes (the one it held is the texture's again)
    for (const KilnHandle h : g_core.set_publish(serial, g_frame_presents, submitted, now_ms())) {
        const krtex::Texture* t = g_core.find(h);
        auto* g = t ? static_cast<Gpu*>(t->gpu) : nullptr;
        if (!g || !g->pixels || g->pix_writing < 0) continue;
        g->pix_shown = std::exchange(g->pix_writing, -1);
        auto& sl = g->pix[g->pix_shown];
        sl.written = true;
        if (!sl.ext) sl.ext = register_pixel_locked(g, g->pix_shown);
        if (g->held) retire_locked(std::exchange(g->held, nullptr));  // the picture it showed until now
    }
    if (!submitted)
        g_core.each_live([&](krtex::Texture& t) {
            auto* g = static_cast<Gpu*>(t.gpu);
            if (!g || !g->pixels || g->pix_writing < 0) return;
            g->pix_writing = -1;
            if (g->pix_shown >= 0) return;
            t.gpu = std::exchange(g->held, nullptr);
            retire_locked(g);
        });
    g_core.frame_end(serial, submitted, now_ms());
    sync_demand_locked();
}

void device_gone(VkDevice device) {
    PhotoExit exit;
    std::unique_lock lk(g_rt_mu);
    ++g_epoch;
    exit.end(KILN_PHOTO_CANCELLED);
    std::vector<krtex::Retired> ended;
    g_core.end_gpu([&](void* g) { return static_cast<Gpu*>(g)->device == device; }, "the game's Vulkan device went away", ended);
    // staging buffers on it; a first picture that was already in one is gone with it
    std::erase_if(g_staging, [&](auto& kv) {
        if (kv.second.device != device) return false;
        if (const krtex::Texture* t = g_core.find(kv.first); t && t->staged)
            g_core.end(kv.first, KILN_RENDER_TEXTURE_DEVICE, "the game's Vulkan device went away", ended);
        destroy_staging(kv.second);
        return true;
    });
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
    const Gpu* g = showing(t->gpu);
    const uint64_t ext = shown_ext(g);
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
    const bool retiring = hooks && hooks->header.size >= offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(void*) &&
        hooks->subscribe_owner_retiring && hooks->subscribe_owner_retiring(owner, &texture_owner_retiring, nullptr, &h) == KILN_OK;
    const bool worlds = api->size >= offsetof(KilnApi, subscribe_world) + sizeof(void*) && api->subscribe_world &&
        api->subscribe_world(owner, &world_event, nullptr, &h) == KILN_OK;
    { std::lock_guard lk(g_rt_mu); g_cleanup = retiring && worlds; }
    // the swapchains the game makes from now on can be read (kiln.screen asks the same; the surface decides: vk.cpp)
    kui::vk_add_swapchain_usage(VK_IMAGE_USAGE_TRANSFER_SRC_BIT);
    kui::vk::set_overlay_listener(&on_overlay_changed);
    report_capability();
}

// The count and memory limits are tested numbers since 1.0 (#440): one log line a mod names it and them, once, and the
// texture, capture or picture is made anyway. Called without g_rt_mu: the owner's id is the core's to say, under its lock.
void warn_budget(KilnOwner owner, uint32_t over) {
    if (!over) return;
    static std::mutex mu;
    static std::unordered_set<KilnOwner> warned;
    {
        std::lock_guard lk(mu);
        if (!warned.insert(owner).second) return;
    }
    char id[128] = "";
    if (kui::g_api && kui::g_api->service && owner) {
        const auto* owners = static_cast<const KilnOwnersInternalApi*>(
            kui::g_api->service(KilnStr{KILN_OWNERS_INTERNAL_SERVICE, sizeof(KILN_OWNERS_INTERNAL_SERVICE) - 1}, 2));
        if (owners && owners->header.size >= offsetof(KilnOwnersInternalApi, owner_id) + sizeof(void*) && owners->owner_id &&
            owners->owner_id(owner, id, sizeof id, nullptr) != KILN_OK)
            id[0] = 0;
    }
    if (!id[0]) std::snprintf(id, sizeof id, "%s", owner ? "a mod" : "Kiln");
    std::string what;
    const auto add = [&](uint32_t bit, const char* words) {
        if (over & bit) what += (what.empty() ? "" : ", ") + std::string(words);
    };
    add(krtex::kOverOwnerCount, "more than 16 live textures");
    add(krtex::kOverTotalCount, "more than 64 with the other mods'");
    add(krtex::kOverOwnerBytes, "more than 256 MiB");
    add(krtex::kOverTotalBytes, "more than 512 MiB with the other mods'");
    kui::logf(KILN_LOG_WARN, "render textures: %s is past what was tested (%s). They keep working; each takes graphics memory, so "
                             "dispose the ones that no longer show", id, what.c_str());
}

KilnResult KILN_CALL create(KilnOwner owner, uint32_t width, uint32_t height, KilnHandle* out) {
    if (out) *out = 0;
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (width < 1 || height < 1 || width > krtex::kMaxSide || height > krtex::kMaxSide) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t session = client_session();
    uint32_t over = 0;
    KilnResult rc;
    {
        std::lock_guard lk(g_rt_mu);
        if (g_gone_owners.count(owner)) return KILN_ERR_REVOKED;
        refresh_overlay_locked();
        const KilnHandle handle = kui::next_handle();
        rc = g_core.create(handle, owner, width, height, session, g_backend,
                           [&](uint32_t w, uint32_t h) { return kui::image_create_texture(owner, w, h); }, &over);
        if (rc == KILN_OK) *out = handle;
        sync_demand_locked();
    }
    warn_budget(owner, over);
    return rc;
}
KilnResult KILN_CALL capture(KilnHandle texture, const KilnRenderCapture* request) {
    KilnResult rc;
    KilnOwner owner = 0;
    uint32_t over = 0;
    {
        std::lock_guard lk(g_rt_mu);
        refresh_overlay_locked();
        rc = g_core.capture(texture, request, now_ms(), g_backend, &over);
        if (const krtex::Texture* t = g_core.find(texture)) owner = t->owner;
        sync_demand_locked();
    }
    warn_budget(owner, over);
    // a world capture: the scene tap's links go in once (outside g_rt_mu: the tap may report back into world_source)
    if (rc == KILN_OK && request && (request->flags & KILN_RENDER_CAPTURE_WORLD) && !(request->flags & KILN_RENDER_CAPTURE_STOP))
        kui::faces_depth::want();
    return rc;
}
KilnResult KILN_CALL info(KilnHandle texture, KilnRenderTextureInfo* out) {
    std::lock_guard lk(g_rt_mu);
    return g_core.info(texture, out, [](const krtex::Texture& t) {
        const Gpu* g = showing(t.gpu);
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
    Gpu* g = showing(t->gpu);
    // a mod's own picture (1.0): the copy the core keeps, its alpha included; shared, so it is copied without g_rt_mu
    if (t->live() && t->shown.readback) {
        const krtex::PixelSet::Bytes kept = t->shown.base;
        lk.unlock();
        if (bytes) *bytes = kept->size();
        if (!rgba || capacity < kept->size()) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(rgba, kept->data(), kept->size());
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
    PhotoExit exit;
    std::lock_guard lk(g_rt_mu);
    if (texture && g_photo.handle == texture) exit.end(KILN_PHOTO_CANCELLED);
    std::vector<krtex::Retired> ended;
    const KilnResult rc = g_core.release(texture, ended);
    retired_locked(ended);
    sync_demand_locked();
    return rc;
}
KilnResult KILN_CALL clear(KilnOwner owner) {
    PhotoExit exit;
    std::lock_guard lk(g_rt_mu);
    if (auto* t = g_core.find(g_photo.handle); t && t->owner == owner) exit.end(KILN_PHOTO_CANCELLED);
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

// ---- a mod's own pictures (1.0, #440) ----

namespace {
// texture_set_pixels and texture_set_png: load(w, h, &rgba) fills in the pixels of the texture's size. It and the mip
// chain run here, on the caller's thread and without g_rt_mu: a big picture takes a part of a second, and the present
// thread wants the lock every frame. What ends meanwhile answers as it would have before.
template <typename Load>
KilnResult set_picture(KilnHandle texture, uint32_t flags, Load&& load) {
    uint32_t w = 0, h = 0, over = 0;
    KilnOwner owner = 0;
    try {
        {
            std::lock_guard lk(g_rt_mu);
            refresh_overlay_locked();
            if (const KilnResult rc = g_core.can_set(texture, flags, g_backend, &w, &h); rc != KILN_OK) return rc;
        }
        std::vector<uint8_t> rgba;
        if (const KilnResult rc = load(w, h, &rgba); rc != KILN_OK) return rc;
        krtex::PixelSet set = krtex::make_pixel_set(std::move(rgba), w, h, flags);
        std::lock_guard lk(g_rt_mu);  // released before `set`, which then holds the picture this one replaced
        const KilnResult rc = g_core.set_pixels(texture, std::move(set), now_ms(), g_backend, &over);
        if (const krtex::Texture* t = g_core.find(texture)) owner = t->owner;
        sync_demand_locked();
        if (rc != KILN_OK) return rc;
    } catch (const std::bad_alloc&) {
        std::lock_guard lk(g_rt_mu);
        g_core.refuse(texture, KILN_RENDER_TEXTURE_MEMORY_LIMIT, "this computer has no memory left for the picture");
        return KILN_ERR_UNAVAILABLE;
    }
    warn_budget(owner, over);
    return KILN_OK;
}
KilnResult refused_png(KilnHandle texture, const char* why) {
    std::lock_guard lk(g_rt_mu);
    g_core.detail(texture, why);
    return KILN_ERR_INVALID_ARGUMENT;
}
}  // namespace

KilnResult KILN_CALL set_pixels(KilnHandle texture, const void* rgba, size_t size, uint32_t flags) {
    if (!rgba) return KILN_ERR_INVALID_ARGUMENT;
    return set_picture(texture, flags, [&](uint32_t w, uint32_t h, std::vector<uint8_t>* out) {
        if (size != size_t{w} * h * 4) return KILN_ERR_INVALID_ARGUMENT;
        out->assign(static_cast<const uint8_t*>(rgba), static_cast<const uint8_t*>(rgba) + size);
        return KILN_OK;
    });
}

KilnResult KILN_CALL set_png(KilnHandle texture, const void* png, size_t size, uint32_t flags) {
    if (!png) return KILN_ERR_INVALID_ARGUMENT;
    return set_picture(texture, flags, [&](uint32_t w, uint32_t h, std::vector<uint8_t>* out) {
        // the header's size first: a small file can claim a huge picture, and nothing is unpacked for one that does not fit
        uint32_t pw = 0, ph = 0;
        if (!krtex::png_size(static_cast<const uint8_t*>(png), size, &pw, &ph)) return refused_png(texture, "these bytes are not a PNG");
        if (pw != w || ph != h) {
            char why[128];
            std::snprintf(why, sizeof why, "the PNG is %ux%u, the texture is %ux%u", pw, ph, w, h);
            return refused_png(texture, why);
        }
        if (!kui::image_decode_png(png, size, out, &pw, &ph) || out->size() != size_t{w} * h * 4)
            return refused_png(texture, "the PNG could not be read: damaged, larger than 64 MiB, or no memory left for it");
        return static_cast<KilnResult>(KILN_OK);
    });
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
    if (out->content != KILN_RENDER_TEXTURE_CONTENT_EMPTY) out->mip_levels = t->shown ? t->shown.levels : 1;
    // on the GPU: the record, one it holds until the next picture is in, the staging buffer; in the computer's memory:
    // the copy read-back keeps, and pictures still on their way
    if (!t->live()) return KILN_OK;
    for (const auto* g = static_cast<const Gpu*>(t->gpu); g; g = g->held) out->memory_bytes += g->bytes;
    if (const auto it = g_staging.find(texture); it != g_staging.end()) out->memory_bytes += it->second.bytes;
    out->memory_bytes += t->queued.bytes() + t->taken.bytes() + t->shown.bytes();
    return KILN_OK;
}

void stop_photo() {
    PhotoExit exit;
    std::lock_guard lk(g_rt_mu);
    ++g_epoch;
    exit.end(KILN_PHOTO_CANCELLED);
}
void expire_photo(uint64_t id) {
    PhotoExit exit;
    std::lock_guard lk(g_rt_mu);
    if (!id || g_photo.id != id) return;
    const auto now = now_ms();
    if (!exit.valid(now)) return;
    auto remaining = photo::limit - (now - g_photo.start);
    if (g_camera.api) remaining = std::min(remaining, g_camera.pin.remaining_ms - (now - g_camera.admission));
    photo::schedule(remaining);
}

static void withdrawn(uint64_t id) {
    if (photo::deadline_id.load() != id) return;
    photo::generation.compare_exchange_strong(id, 0);
    photo::schedule(1);
}
static bool enter_camera(photo::Visit&);
static void returned_camera(const photo::Visit&);
static void ready_camera(uint64_t, uintptr_t);
static const photo::Hooks camera_hooks{&enter_camera, &returned_camera, &ready_camera};

static KilnResult start_photo(KilnOwner owner, KilnHandle texture, const KilnRenderCapture* request,
                              KilnRenderPhoto* out, const KilnCameraPhotoRequest* pin, KilnCameraPhoto* info) {
    if (!out || out->size < sizeof *out || !owner || (request &&
            (request->size < sizeof *request || request->reserved ||
             (request->flags & ~(KILN_RENDER_CAPTURE_READBACK | KILN_RENDER_CAPTURE_STOP))))) return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    out->size = sizeof *out;
    out->state = KILN_PHOTO_UNAVAILABLE;
    PhotoExit exit;
    photo::Attempt attempt{};
    std::shared_ptr<KilnCameraPhoto> saved;
    struct Reservation {
        photo::Attempt& attempt;
        ~Reservation() { if (attempt.api) attempt.api->release(attempt.pin.id); }
    } reservation{attempt};
    uint64_t epoch{};
    uint32_t session{};
    {
        std::lock_guard lk(g_rt_mu);
        auto* t = g_core.find(texture);
        if (!t || t->owner != owner) return KILN_ERR_NOT_FOUND;
        if (info && t->camera) info->picture = t->camera->picture;
        if (!request || (request->flags & KILN_RENDER_CAPTURE_STOP)) {
            if (info) {
                if (texture == g_photo.handle && g_camera.api) {
                    if (pin && pin->generation == g_photo.id) exit.end(KILN_PHOTO_CANCELLED);
                    else if (exit.valid(now_ms())) {
                        t->photo.elapsed_ms = uint32_t(now_ms() - g_photo.start);
                        photo::progress(*t->camera, t->photo, g_camera.waiting);
                    }
                }
                if (t->camera) *info = *t->camera;
                else out->state = KILN_PHOTO_IDLE;
                return KILN_OK;
            }
            if (texture == g_photo.handle) {
                if (request) exit.end(KILN_PHOTO_CANCELLED);
                else if (g_photo.expired(now_ms())) exit.end(KILN_PHOTO_TIMEOUT);
                else t->photo.elapsed_ms = uint32_t(now_ms() - g_photo.start);
            }
            *out = t->photo;
            out->size = sizeof *out;
            return KILN_OK;
        }
        if (!t->live() || !g_cleanup || !t->session || !g_backend.world || !g_backend.client ||
            g_request == UINT64_MAX || vkwork::gate.stopped()) return KILN_OK;
        if (g_changing || g_photo.handle || t->pending || t->recorded || t->world_pending || t->set_waits()) {
            out->state = KILN_PHOTO_BUSY;
            return KILN_OK;
        }
        session = t->session;
        epoch = g_epoch;
        if (pin) {
            attempt.admission = now_ms();
            attempt.hide = pin->hide_local != 0;
            attempt.pin = {++g_request, owner, pin->lease, pin->revision, pin->session, pin->player};
        }
        g_changing = true;
    }
    exit.detach = true;
    if (session != client_session()) return KILN_OK;
    if (pin) {
        if (!g_api->service || owner_gone(owner)) return KILN_OK;
        auto* link = static_cast<const kphoto::Api*>(g_api->service({kphoto::service, sizeof kphoto::service - 1}, 1));
        attempt.client = static_cast<const KilnClientApi*>(g_api->service({KILN_CLIENT_SERVICE, sizeof KILN_CLIENT_SERVICE - 1}, KILN_CLIENT_VERSION));
        if (!link || link->header.size < sizeof *link || !link->reserve || !link->valid || !link->release ||
            !link->selected || !link->captured || !attempt.client ||
            attempt.client->header.size < offsetof(KilnClientApi, state) + sizeof(void*) || !attempt.client->state) return KILN_OK;
        if (session != pin->session || !attempt.actor(true) || !link->reserve(attempt.pin, &withdrawn)) {
            photo::explain(*info, KILN_CAMERA_PHOTO_REVISION, "Use your applied local VisualOnly camera lease and its current revision.");
            return KILN_OK;
        }
        attempt.api = link;
        try { saved = std::make_shared<KilnCameraPhoto>(); }
        catch (...) { return KILN_ERR_INTERNAL; }
        if (!photo::connect_camera(camera_hooks, attempt.hide)) return KILN_OK;
    } else if (!photo::connect()) return KILN_OK;
    faces_depth::want();
    const bool same = session == client_session();
    uint32_t over{};
    {
        std::lock_guard lk(g_rt_mu);
        auto* t = g_core.find(texture);
        if (!same || !t || !t->live() || t->owner != owner || t->session != session || epoch != g_epoch ||
            !g_backend.world || vkwork::gate.stopped()) return KILN_OK;
        if (t->pending || t->recorded || t->world_pending || t->set_waits()) {
            out->state = KILN_PHOTO_BUSY;
            return KILN_OK;
        }
        refresh_overlay_locked();
        KilnRenderCapture r = *request;
        r.flags |= KILN_RENDER_CAPTURE_WORLD;
        const uint64_t now = now_ms();
        if (pin && (!attempt.valid(now) || now - attempt.admission >= photo::limit || owner_gone(owner))) {
            photo::explain(*info, KILN_CAMERA_PHOTO_REVISION, "The camera changed during setup.");
            return KILN_OK;
        }
        const auto rc = g_core.capture(texture, &r, now, g_backend, &over);
        if (rc != KILN_OK) return rc;
        g_photo = {texture, pin ? attempt.pin.id : ++g_request, pin ? attempt.admission : now};
        g_photo.session = session;
        out->state = KILN_PHOTO_SETTLING;
        out->generation = g_photo.id;
        t->photo = *out;
        g_changing = exit.detach = false;
        if (pin) {
            g_camera = attempt;
            attempt.api = nullptr;
            photo::progress(*info, *out, g_camera.waiting);
            *saved = *info;
            t->camera = std::move(saved);
        }
        photo::deadline_id.store(g_photo.id);
        photo::workers.publish(g_photo.id, g_photo.start);
        photo::schedule((pin ? std::min(photo::limit, g_camera.pin.remaining_ms) : photo::limit) - (now - g_photo.start));
        if (pin && !exit.valid(now_ms())) {
            *info = *t->camera;
            return KILN_OK;
        }
        sync_demand_locked();
    }
    warn_budget(owner, over);
    return KILN_OK;
}

KilnResult KILN_CALL texture_photo(KilnOwner owner, KilnHandle texture, const KilnRenderCapture* request, KilnRenderPhoto* out) {
    return start_photo(owner, texture, request, out, nullptr, nullptr);
}

KilnResult KILN_CALL camera_photo(KilnOwner owner, KilnHandle texture, const KilnCameraPhotoRequest* request, KilnCameraPhoto* out) {
    if (!out || out->size < sizeof *out || (request && (request->size < sizeof *request || request->hide_local > 1 ||
        ((request->capture.flags & KILN_RENDER_CAPTURE_STOP) ? !request->generation : request->generation != 0))))
        return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    out->size = sizeof *out;
    out->progress.size = sizeof out->progress;
    if (request) {
        out->lease = request->lease;
        out->revision = request->revision;
        out->player = request->player;
        out->session = request->session;
    }
    const auto rc = start_photo(owner, texture, request ? &request->capture : nullptr, &out->progress, request, out);
    if (!out->reason && (out->progress.state == KILN_PHOTO_BUSY || out->progress.state == KILN_PHOTO_UNAVAILABLE))
        photo::progress(*out, out->progress, "");
    out->picture.size = sizeof out->picture;
    return rc;
}

// A signal from the camera can withdraw the request while the game is inside
// any of these callbacks. Each step checks the same request and draw nonce.
static bool enter_camera(photo::Visit& v) {
    PhotoExit exit;
    std::lock_guard lock(g_rt_mu);
    auto& c = g_camera;
    if (!c.api || v.id != g_photo.id || c.exposure.copied || !exit.valid(now_ms())) return false;
    auto& e = c.exposure;
    if (!c.identify(v.frame) || c.nonce == UINT64_MAX || (e.nonce && v.frame.number <= e.number)) {
        exit.conflict();
        return false;
    }
    if (!c.api->selected(c.pin, v.frame.client, v.draw)) {
        // Admission may have happened between selection and the named call.
        if (e.nonce || v.draw.selection) exit.conflict();
        return false;
    }
    if (e.nonce && (e.draw.selection >= v.draw.selection || e.draw.frame >= v.draw.frame)) {
        exit.conflict();
        return false;
    }
    if (!e.captured || e.number + 1 != v.frame.number || e.draw.selection + 1 != v.draw.selection ||
        e.draw.frame + 1 != v.draw.frame || e.draw.view.near_plane != v.draw.view.near_plane ||
        e.draw.view.far_plane != v.draw.view.far_plane) {
        auto* t = g_core.find(g_photo.handle);
        t->photo.frames = t->photo.ready_ms = 0;
    }
    const auto last = e.source;
    e = {};
    e.source = last; // dimensions for continuity only, ineligible until offered
    e.draw = v.draw;
    e.number = v.frame.number;
    v.nonce = e.nonce = ++c.nonce;
    c.waiting = "Waiting for the scene projection and pre-HUD colour.";
    return true;
}

bool camera_source(photo::Visit& v, WorldSource& src) {
    const auto at = now_ms();
    bool hide{}, walk{}, absent{};
    photo::Evidence before{};
    {
        std::lock_guard lock(g_rt_mu);
        if (!g_camera.api || v.id != g_photo.id || !v.nonce || v.nonce != g_camera.nonce) return false;
        hide = g_camera.hide;
        if (hide) {
            before = photo::workers.sample();
            if (v.frame.area_ready && before.seen && !before.armed && at >= before.first &&
                at - before.first >= photo::fresh && photo::Evidence::recent(at, before.body)) {
                walk = !g_photo.asked || at - g_photo.asked >= photo::ask;
                absent = g_photo.absent;
            }
        }
    }
    if (walk) absent = photo::no_equipment(v.frame.session);
    PhotoExit exit;
    std::lock_guard lock(g_rt_mu);
    auto& c = g_camera;
    auto& e = c.exposure;
    const auto now = now_ms();
    if (!c.api || v.id != g_photo.id || v.nonce != e.nonce || !exit.valid(now)) return false;
    if (e.offered || !v.inside || !v.projected || v.failed || v.frame.photo_passes != 1 ||
        src.photo != v.id || src.frame != e.number || !src.view ||
        !photo::same_shape(v.draw.aspect, src.render_w, src.render_h)) {
        exit.conflict();
        return false;
    }
    if (walk) {
        g_photo.asked = at;
        g_photo.absent = absent;
    }
    auto* t = g_core.find(g_photo.handle);
    e.progress = t->photo;
    e.tentative = g_photo;
    if (!v.frame.area_ready || src.render_w != e.source.render_w || src.render_h != e.source.render_h ||
        src.tex_w != e.source.tex_w || src.tex_h != e.source.tex_h || src.format != e.source.format)
        e.progress.frames = e.progress.ready_ms = 0;
    e.draw.aspect = v.draw.aspect;
    e.offered = true;
    src.nonce = e.nonce;
    e.source = src;
    const auto evidence = hide ? photo::workers.sample() : photo::Evidence{};
    e.eligible = v.frame.area_ready && e.tentative.sample(e.progress, now, src.frame, evidence,
        absent && !evidence.armed && evidence.breaks == before.breaks && photo::Evidence::recent(now, at), hide);
    c.waiting = "Waiting for the primary view to finish.";
    return e.eligible;
}

static void returned_camera(const photo::Visit& v) {
    PhotoExit exit;
    std::lock_guard lock(g_rt_mu);
    auto& c = g_camera;
    auto& e = c.exposure;
    if (!c.api || v.id != g_photo.id || !v.nonce || e.nonce != v.nonce || !exit.valid(now_ms())) return;
    if (!v.complete() || !e.offered || e.returned || !c.identify(v.frame)) {
        if (!v.frame.photo_passes || !e.offered) exit.end(KILN_PHOTO_NO_SOURCE);
        else exit.conflict();
        return;
    }
    e.returned = true;
    c.waiting = "Waiting for the camera snapshot of the completed view.";
}

static void join_camera() {
    if (g_camera.exposure.joined()) {
        photo::workers.clear();
        g_camera.waiting = "Waiting for the captured frame and overlay submission.";
    }
}

static void ready_camera(uint64_t id, uintptr_t renderer) {
    PhotoExit exit;
    std::lock_guard lock(g_rt_mu);
    auto& c = g_camera;
    auto& e = c.exposure;
    if (!c.api || id != g_photo.id || !e.nonce || e.captured || !exit.valid(now_ms())) return;
    if (!e.returned || c.renderer != renderer || !c.api->captured(c.pin, renderer, e.draw)) {
        exit.conflict();
        return;
    }
    e.captured = true;
    g_photo = e.tentative;
    auto* t = g_core.find(g_photo.handle);
    t->photo = e.progress;
    if (e.copied) {
        t->photo.state = KILN_PHOTO_RECORDED;
        t->photo.frame = e.number;
    }
    c.waiting = e.eligible ? "Waiting for the colour copy to execute." :
        (e.progress.frames ? "Waiting for 24 complete frames and 400 ms." : "Waiting for the area and requested visibility.");
    join_camera();
}

// The stage wrapper and inner witness matched this exact primary and AA input.
// Absence requires a successful query after half a second, never just silence.
bool photo_pass(uint64_t id, uint32_t session, uint64_t frame, bool area_ready) {
    const auto e = photo::workers.sample();
    const auto at = now_ms();
    bool absent = area_ready && e.seen && !e.armed && at >= e.first && at - e.first >= photo::fresh &&
                  photo::Evidence::recent(at, e.body);
    bool walk = absent;
    if (absent) {
        std::lock_guard lk(g_rt_mu);
        if (id && g_photo.id == id && g_photo.asked && at - g_photo.asked < photo::ask) {
            walk = false;
            absent = g_photo.absent;
        }
    }
    if (walk) absent = photo::no_equipment(session);  // no lock: it reads the client's entities
    PhotoExit exit;
    std::lock_guard lk(g_rt_mu);
    if (!id || g_photo.id != id || g_camera.api) return false;
    if (walk) {
        g_photo.asked = at;
        g_photo.absent = absent;
    }
    auto* t = g_core.find(g_photo.handle);
    const auto now = now_ms();
    if (session != g_photo.session || !t || !t->live()) {
        exit.end(KILN_PHOTO_CANCELLED);
        return false;
    }
    if (g_photo.expired(now)) {
        exit.end(KILN_PHOTO_TIMEOUT);
        return false;
    }
    const auto current = photo::workers.sample();
    if (!area_ready) {
        t->photo.frames = t->photo.ready_ms = 0;
        return false;
    }
    return t->pending && g_photo.sample(t->photo, now, frame, current,
        absent && current.breaks == e.breaks && !current.armed && photo::Evidence::recent(now, at));
}

// ---- world captures: the scene tap ----

bool world_wanted() {
    const uint64_t due = g_world_due.load(std::memory_order_relaxed);
    if (due == UINT64_MAX || now_ms() < due) return false;
    const uint64_t id = photo::active();
    return !id || (stages::current && stages::current->photo == id);
}

void world_no_source(const char* why, uint64_t id) {
    PhotoExit exit;
    std::lock_guard lk(g_rt_mu);
    if (id != g_photo.id) return;
    if (id) {
        exit.end(KILN_PHOTO_NO_SOURCE);
        return;
    }
    g_core.world_no_source(why);
    sync_demand_locked();
}

void world_source(bool feature, bool ok, const char* why) {
    PhotoExit exit;
    {
        std::lock_guard lk(g_rt_mu);
        g_world_feature = feature;
        g_backend.world = feature && ok;
        krtex::say(g_backend.world_why, !feature ? "sigdb feature render.capture_world is off on this game build" : (why ? why : ""));
        if (!g_backend.world) exit.end(KILN_PHOTO_NO_SOURCE);
        if (!g_backend.world) g_core.world_no_source(g_backend.world_why);
        sync_demand_locked();
    }
    report_world_row(feature, ok, why);
}

bool texture_size(KilnOwner owner, KilnHandle texture, uint32_t* width, uint32_t* height) {
    std::lock_guard lk(g_rt_mu);
    const krtex::Texture* t = g_core.find(texture);
    if (!t || !t->live() || t->owner != owner) return false;
    *width = t->width;
    *height = t->height;
    return true;
}
uint32_t due_pictures(uint64_t view, DuePicture (&out)[kpicture::kWritesAPass]) {
    static_assert(kpicture::kWritesAPass == krtex::kFrameCaptures);
    std::lock_guard lk(g_rt_mu);
    uint32_t n = 0;
    for (const krtex::Job& job : g_core.peek_world(now_ms(), view)) {
        // The copy's own objects are made at an overlay frame. Until then there is nothing a command could record.
        const auto* t = g_core.find(job.handle);
        const auto* g = t ? static_cast<const Gpu*>(t->gpu) : nullptr;
        if (!g || !g->world) continue;
        out[n++] = {job.handle, {job.x0, job.y0, job.x1, job.y1}};
    }
    return n;
}

namespace {
// A single capture waits this long at most for the pass that can fill the game's image of the same texture.
constexpr uint64_t kKeptWaitMs = 500;

VkDescriptorSet take_kept_locked(Fns* fn, WorldDev* wd, uint64_t frame, uint64_t completed) {
    auto it = std::find_if(wd->kept.begin(), wd->kept.end(), [&](const WorldDev::Set& s) { return s.frame <= completed; });
    if (it == wd->kept.end()) {
        WorldDev::Set made;
        VkDescriptorSetAllocateInfo da{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        da.descriptorPool = wd->pool;
        da.descriptorSetCount = 1;
        da.pSetLayouts = &wd->dsl;
        wd->kept.reserve(wd->kept.size() + 1);
        if (fn->vkAllocateDescriptorSets(wd->device, &da, &made.set) != VK_SUCCESS) return VK_NULL_HANDLE;
        wd->kept.push_back(made);
        it = wd->kept.end() - 1;
    }
    it->frame = frame;
    return it->set;
}
// The tracker moved the destination to GENERAL and moves it on before the next pass samples it.
void copy_kept_locked(Fns* fn, WorldDev* wd, VkCommandBuffer cb, VkPipeline pipeline, VkImageView from, VkImageView to,
                      const WorldPush& push, VkDescriptorSet set) {
    const VkDescriptorImageInfo in{wd->sampler, from, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
    const VkDescriptorImageInfo out{VK_NULL_HANDLE, to, VK_IMAGE_LAYOUT_GENERAL};
    VkWriteDescriptorSet wr[2] = {{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET}, {VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET}};
    wr[0].dstSet = wr[1].dstSet = set;
    wr[0].descriptorCount = wr[1].descriptorCount = 1;
    wr[0].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    wr[0].pImageInfo = &in;
    wr[1].dstBinding = 1;
    wr[1].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
    wr[1].pImageInfo = &out;
    fn->vkUpdateDescriptorSets(wd->device, 2, wr, 0, nullptr);
    fn->vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    fn->vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_COMPUTE, wd->layout, 0, 1, &set, 0, nullptr);
    fn->vkCmdPushConstants(cb, wd->layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof push, &push);
    fn->vkCmdDispatch(cb, (push.size[0] + 7) / 8, (push.size[1] + 7) / 8, 1);
}
// The kept pictures of this command: colour and depth, or neither. `done` gets the textures filled.
uint32_t record_kept_locked(VkCommandBuffer cb, const WorldSource& src, const PictureWrites& writes,
                            const std::vector<krtex::Job>& jobs, KilnHandle (&done)[kpicture::kWritesAPass]) {
    if (!writes.count || src.photo) return 0;
    KilnRenderGpuFrames clock{};
    clock.size = sizeof clock;
    if (gpu_frames::query(&clock) != KILN_OK || !clock.available || writes.frame <= clock.completed ||
        writes.frame > clock.next) return 0;
    uint32_t n = 0;
    for (uint32_t i = 0; i < writes.count; ++i) {
        const auto& w = writes.items[i];
        if (!src.second && std::none_of(jobs.begin(), jobs.end(), [&](const auto& j) { return j.handle == w.texture; }))
            continue;  // the capture was deferred or replaced after declaration
        const krtex::Texture* t = g_core.find(w.texture);
        if (!t || !t->live() || !t->pending || !t->world || t->view != src.second ||
            t->x0 != w.window[0] || t->y0 != w.window[1] || t->x1 != w.window[2] || t->y1 != w.window[3] ||
            !kui::scene_pictures::pending(w.texture, w.serial)) continue;
        const auto* g = static_cast<const Gpu*>(t->gpu);
        const auto wit = g && g->world ? g_world_devs.find(g->device) : g_world_devs.end();
        WorldDev* wd = wit != g_world_devs.end() && wit->second->ok ? wit->second : nullptr;
        if (!wd || !w.color || (w.depth && (!writes.depth || !wd->depth))) continue;
        WorldPush color{}, depth{};
        if (!krtex::world_window(w.window[0], w.window[1], w.window[2], w.window[3], src.render_w, src.render_h, src.tex_w,
                                 src.tex_h, color.window) ||
            (w.depth && !krtex::world_window(w.window[0], w.window[1], w.window[2], w.window[3], src.render_w, src.render_h,
                                             writes.depth_w, writes.depth_h, depth.window))) continue;
        color.size[0] = depth.size[0] = w.width;
        color.size[1] = depth.size[1] = w.height;
        // Reserve both before appending either dispatch. The second allocation may fail or move wd->kept.
        const auto rgb = take_kept_locked(g->fn, wd, writes.frame, clock.completed);
        if (!rgb) continue;
        if (w.depth) {
            const auto z = take_kept_locked(g->fn, wd, writes.frame, clock.completed);
            if (!z) continue;
            copy_kept_locked(g->fn, wd, cb, wd->depth, writes.depth, w.depth, depth, z);
        }
        copy_kept_locked(g->fn, wd, cb, wd->pipeline, src.view, w.color, color, rgb);
        kui::scene_pictures::executed(w.serial);
        done[n++] = w.texture;
    }
    return n;
}
}  // namespace

KilnResult feed(KilnOwner owner, KilnHandle texture, uint64_t view) {
    KilnResult rc;
    {
        std::lock_guard lk(g_rt_mu);
        const krtex::Texture* t = g_core.find(texture);
        if (!t || t->owner != owner) return KILN_ERR_NOT_FOUND;
        refresh_overlay_locked();
        rc = g_core.feed(texture, view, now_ms(), g_backend);
        sync_demand_locked();
    }
    if (rc == KILN_OK) kui::faces_depth::want();
    return rc;
}
void unfeed(uint64_t view) {
    std::lock_guard lk(g_rt_mu);
    g_core.unfeed(view);
    sync_demand_locked();
}
bool fed(uint64_t view) {
    std::lock_guard lk(g_rt_mu);
    return g_core.fed(view);
}
bool view_wanted(uint64_t view) {
    std::lock_guard lk(g_rt_mu);
    return g_core.view_wanted(view);
}
void view_no_source(uint64_t view, const char* why) {
    std::lock_guard lk(g_rt_mu);
    g_core.view_no_source(view, why);
}

uint32_t record_world(VkCommandBuffer cb, const WorldSource& src, const PictureWrites& writes) {
    if (!cb || !src.view) return 0;
    PhotoExit exit;
    // the overlay's failure (vk.cpp fail) waits for this CPU recording to leave and stops the next one, as faces.cpp
    // copy_depth: no descriptor update or command of Kiln's goes into the game's frame after the overlay failed
    auto work = kui::vkwork::gate.enter();
    if (!work) return 0;
    std::lock_guard lk(g_rt_mu);
    const uint64_t now = now_ms();
    if (src.photo != g_photo.id) return 0; // a delayed ordinary or cancelled photo command
    if (src.photo) {
        auto* t = g_core.find(g_photo.handle);
        if (!exit.valid(now)) return 0;
        if (!t || !t->pending || !t->gpu || static_cast<Gpu*>(t->gpu)->photo != src.photo) return 0;
        if (g_camera.api) {
            const auto& e = g_camera.exposure;
            if (!src.nonce || e.copied || src != e.source || !e.evidence(g_camera.hide, now)) return 0;
        } else if (!g_photo.valid(t->photo, now, photo::workers.sample(), src.frame)) return 0;
    }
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
    KilnHandle kept[kpicture::kWritesAPass]{};
    const auto& jobs = g_core.plan_world(now, g_photo.handle, src.second);
    uint32_t n = record_kept_locked(cb, src, writes, jobs, kept);
    for (const krtex::Job& job : jobs) {
        krtex::Texture* t = g_core.find(job.handle);
        if (t && !t->repeat && !src.photo && now - std::min(now, t->due_ms) < kKeptWaitMs &&
            std::find(std::begin(kept), std::end(kept), job.handle) == std::end(kept) &&
            kui::scene_pictures::expects(job.handle)) continue;  // the only capture must fill the game's image as well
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
        g->whole_view = job.x0 == 0 && job.y0 == 0 && job.x1 == 1 && job.y1 == 1;
        g->copy_presents = presents;
        g->copy_guard = 0;
        g->copy_unanswered = 0;
        if (src.photo) {
            t->photo.state = KILN_PHOTO_RECORDED;
            t->photo.frame = src.frame;
            if (g_camera.api) {
                g->copy_graph = g_camera.graph;
                g->copy_graphics = g_camera.device;
                g->copy_frame = src.frame;
                g_camera.exposure.copied = true;
                join_camera();
            }
        }
        g_core.world_recorded(job.handle, presents, now, job.pixels);
        ++n;
    }
    retired_locked(ended);
    sync_demand_locked();
    return n;
}

// ---- scene surfaces ----

// A small grid in picture space. Project before looking up each point, so oblique pictures
// don't include the bright sky in a corner of their screen-space bounding box.
static int brightness(const uint8_t* image, uint32_t width, uint32_t height, const float clip[4][4]) {
    const auto& srgb = krtex::srgb();
    float sum = 0;
    unsigned count = 0;
    for (int y = 0; y < 8; ++y) {
        for (int x = 0; x < 8; ++x) {
            const float u = (x + 0.5f) / 8, v = (y + 0.5f) / 8;
            const auto at = [&](int k) {
                return clip[0][k] + u * (clip[1][k] - clip[0][k]) + v * (clip[2][k] - clip[0][k]);
            };
            const float w = at(3);
            if (!(w > 0 && at(2) >= 0)) continue;
            const float px = (at(0) / w * 0.5f + 0.5f) * width;
            const float py = (at(1) / w * 0.5f + 0.5f) * height;
            if (!(px >= 0 && px < width && py >= 0 && py < height)) continue;
            const auto* rgb = image + 4 * (size_t(py) * width + size_t(px));
            sum += 0.2126f * srgb.linear(rgb[0]) + 0.7152f * srgb.linear(rgb[1]) + 0.0722f * srgb.linear(rgb[2]);
            ++count;
        }
    }
    return count ? srgb.byte(sum / count) : -1;
}

void surface_light(KilnHandle texture, uint64_t presents, const float clip[4][4], SurfaceMeter& meter) {
    std::lock_guard lk(g_rt_mu);
    const auto* t = g_core.find(texture);
    const auto* g = t && t->live() ? static_cast<const Gpu*>(t->gpu) : nullptr;
    if (!g || !g->world || !g->whole_view || !g->mapped) {
        meter = {};
        return;
    }
    if (g->writing >= 0) {
        if (!t->world_pixels || g->copy_presents + 1 != presents) {
            meter = {};
            return;
        }
        meter.frame = presents;
        std::memcpy(meter.clip, clip, sizeof meter.clip);
        return;  // continue using the previous reading until this copy is safe to read
    }
    if (!t->last_world || !t->pixels_serial) {
        meter = {};
        return;
    }
    if (!meter.frame || t->frame != meter.frame || g->buffer_write != t->pixels_serial ||
        !kui::vk::use_done(t->pixels_serial)) return;
    if (!g->coherent) {
        if (g->readers) return;
        VkMappedMemoryRange range{VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE};
        range.memory = g->buffer_memory;
        range.size = VK_WHOLE_SIZE;
        if (g->fn->vkInvalidateMappedMemoryRanges(g->device, 1, &range) != VK_SUCCESS) return;
    }
    meter.brightness = brightness(static_cast<const uint8_t*>(g->mapped), g->width, g->height, meter.clip);
    meter.frame = 0;
}

bool surface_source(KilnHandle texture, SurfaceSource* out) {
    if (!out) return false;
    std::lock_guard lk(g_rt_mu);
    krtex::Texture* t = g_core.find(texture);
    if (!t || t->state != KILN_RENDER_TEXTURE_READY || !t->gpu) return false;
    const Gpu* g = showing(t->gpu);
    const uint64_t ext = shown_ext(g);
    uint64_t tex_id = 0;
    if (!ext || !kui::vk::external_sample(ext, &tex_id)) return false;  // marks this overlay frame's use
    out->tex_id = tex_id;
    out->format = g->format;
    out->colorspace = g->colorspace;
    out->width = g->width;
    out->height = g->height;
    out->mip_levels = g->pixels ? g->mip_levels : 1;
    return true;
}

}  // namespace kui::rtex
