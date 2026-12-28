// SPDX-License-Identifier: MIT
// kiln.render's render textures as the overlay runs them: render_texture.cpp itself over a fake Vulkan driver, the real
// external texture registry (vk_external.h) and vk.cpp's frame order. Pictures a mod sets (1.0, #440) beside captures and
// world captures. Linux host only: no game, GPU or Wine.
//
// The fake driver runs a frame's commands when its fence signals and checks what a validation layer would: image layouts
// per mip level, a copy's size and offset, objects destroyed while a frame in flight uses them, an image written while an
// earlier frame still samples it, sets past a descriptor pool's size, memory left behind.
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <functional>
#include <future>
#include <map>
#include <memory>
#include <new>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "../render_texture.cpp"
namespace kui::photo {
bool links{}, fail{}, absent{};
uint64_t delay{};
int walks{};
bool connect() { return links = !fail; }
const Hooks* sink{};
bool hiding{};
bool connect_camera(const Hooks& h, bool hide) { sink = &h; hiding = hide; return connect(); }
void disconnect() { links = false; delay = 0; }
void schedule(uint64_t d) { delay = d; }
bool no_equipment(uint32_t session) { ++walks; return session == 42 && absent; }
}
namespace kui::gpu_frames {
uint64_t submitted = 9999;
bool answers = true;  // false: the clock is off, or the game let go of the graph it reads
bool photo_clock(uintptr_t graph, uintptr_t graphics, uint64_t& value) {
    value = submitted;
    return answers && graph == 12 && graphics == 14;
}
uint64_t next = 1, completed = 0;  // the game's own frames, for the kept pictures
KilnResult KILN_CALL query(KilnRenderGpuFrames* out) {
    out->available = answers;
    out->next = next;
    out->completed = completed;
    return KILN_OK;
}
}
namespace witness {
kphoto::Withdraw stop{};
uint64_t id{}, selection{}, frame{};
uint32_t player = 7;
bool verdict = true, lost{}, busy{};
bool refuse_image{};
int probes{};
KilnClientApi client{};
const kphoto::Api api{
    {sizeof(kphoto::Api), 1},
    [](kphoto::Pin& p, kphoto::Withdraw signal) {
        ++probes;
        if (id || p.session != 42 || p.player != 7 || p.lease != 8 || p.revision != 9) return false;
        stop = signal; id = p.id; p.plan = 5; p.after = selection; p.remaining_ms = 5000;
        return true;
    },
    [](const kphoto::Pin& p, bool publish) {
        if (p.id != id || (publish && lost)) return kphoto::Hold::gone;
        if (busy) return kphoto::Hold::busy;
        if (publish) id = 0;
        return kphoto::Hold::held;
    },
    [](uint64_t i) { if (id == i) id = 0; },
    [](const kphoto::Pin& p, uintptr_t renderer, kphoto::Draw& d) {
        d.selection = ++selection;
        d.frame = ++frame;
        return id == p.id && renderer == 13;
    },
    [](const kphoto::Pin& p, uintptr_t renderer, const kphoto::Draw& d) {
        return verdict && id == p.id && renderer == 13 && d.selection == selection && d.frame == frame;
    }};
}
#include "../../../core/src/owners_internal.h"

static std::atomic<int> checks{0}, failures{0};
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL line %d: %s\n", __LINE__, #x); } } while (0)

// ---- the big blocks of memory the code under test asks for: where, and what happens without them ----
namespace heap {
std::atomic<size_t> big{SIZE_MAX};       // what counts as big (SIZE_MAX: not watched)
std::atomic<bool> refuse{false};         // big blocks: std::bad_alloc
std::atomic<int> under_lock{0};          // big blocks asked for while the render texture lock was held
std::atomic<int64_t> live{0};            // bytes of the big blocks alive
constexpr size_t kHead = 16;
void watch(size_t bytes) { big = bytes, refuse = false, under_lock = 0; }
void off() { big = SIZE_MAX, refuse = false; }
}  // namespace heap

void* operator new(size_t n) {
    const bool watched = n >= heap::big.load(std::memory_order_relaxed);
    if (watched) {
        // another thread asks for the lock, as the game's present thread does every frame
        bool free = false;
        std::thread([&] {
            if (g_rt_mu.try_lock()) free = true, g_rt_mu.unlock();
        }).join();
        if (!free) ++heap::under_lock;
        if (heap::refuse) throw std::bad_alloc();
    }
    auto* p = static_cast<uint8_t*>(std::malloc(n + heap::kHead));
    if (!p) throw std::bad_alloc();
    const uint64_t counted = watched ? n : 0;
    std::memcpy(p, &counted, sizeof counted);
    if (counted) heap::live += static_cast<int64_t>(counted);
    return p + heap::kHead;
}
void operator delete(void* p) noexcept {
    if (!p) return;
    auto* head = static_cast<uint8_t*>(p) - heap::kHead;
    uint64_t counted;
    std::memcpy(&counted, head, sizeof counted);
    if (counted) heap::live -= static_cast<int64_t>(counted);
    std::free(head);
}
void operator delete(void* p, size_t) noexcept { operator delete(p); }

// ---- the fake driver ----
namespace gpu {
template <class T> T handle(uint64_t v) { return reinterpret_cast<T>(v); }
template <class T> uint64_t id(T h) { return reinterpret_cast<uint64_t>(h); }

// The driver's own memory: malloc, so it never counts as the code's.
template <class T> struct Raw {
    using value_type = T;
    Raw() = default;
    template <class U> Raw(const Raw<U>&) {}
    T* allocate(size_t n) { return static_cast<T*>(std::malloc(n * sizeof(T))); }
    void deallocate(T* p, size_t) { std::free(p); }
    template <class U> bool operator==(const Raw<U>&) const { return true; }
};
struct Memory { uint8_t* host = nullptr; uint8_t* device = nullptr; size_t size = 0; uint32_t type = 0; bool mapped = false; };
struct Level { VkImageLayout layout = VK_IMAGE_LAYOUT_UNDEFINED; std::vector<uint32_t, Raw<uint32_t>> px; };
struct Image { uint32_t w = 0, h = 0; VkFormat format{}; uint64_t memory = 0; std::vector<Level> levels; int in_flight = 0, sampled = 0; };
struct Buffer { size_t size = 0; uint64_t memory = 0; int in_flight = 0; };
struct View { uint64_t image = 0; VkImageViewCreateInfo info{}; };
struct Pool { uint32_t max = 0; std::set<uint64_t> sets; };
struct Commands {
    std::vector<std::function<void()>> run;
    std::vector<uint64_t> images, buffers, samples;
    unsigned dispatches{};
};
struct Flight { uint64_t fence = 0; Commands work; };

std::map<uint64_t, Memory> memories;
std::map<uint64_t, Image> images;
std::map<uint64_t, Buffer> buffers;
std::map<uint64_t, View> views;
std::map<uint64_t, Pool> pools;
std::map<uint64_t, uint64_t> set_image;  // a world copy's set: the image it writes
std::set<uint64_t> others;               // samplers, layouts, pipelines, modules
std::set<uint64_t> signalled;
std::deque<Flight> flights;
uint64_t next = 0x1000;
int fail_memory = 0;       // the nth allocation from now fails (1: the next)
bool no_memory = false;    // every allocation fails
bool coherent = true;      // the host-visible memory is coherent
bool lacks_rgba8 = false;  // the GPU cannot sample RGBA8 pictures
size_t biggest_copy = 0;
uint32_t world_color = 0xff00ffffu, swap_color = 0xff112233u;
constexpr uint32_t kSmall = 1u << 20;  // pictures up to this many pixels keep their content

size_t device_bytes() {
    size_t n = 0;
    for (const auto& [h, m] : memories) n += m.size;
    return n;
}
size_t host_visible_bytes() {
    size_t n = 0;
    for (const auto& [h, m] : memories)
        if (m.type == 1) n += m.size;
    return n;
}
size_t objects() { return memories.size() + images.size() + buffers.size() + views.size() + pools.size() + others.size(); }

VkResult VKAPI_CALL CreateImage(VkDevice, const VkImageCreateInfo* ci, const VkAllocationCallbacks*, VkImage* out) {
    Image i;
    i.w = ci->extent.width, i.h = ci->extent.height, i.format = ci->format;
    i.levels.resize(ci->mipLevels);
    images[++next] = std::move(i);
    *out = handle<VkImage>(next);
    return VK_SUCCESS;
}
void VKAPI_CALL DestroyImage(VkDevice, VkImage i, const VkAllocationCallbacks*) {
    if (!i) return;
    CHECK(images.count(id(i)) && !images[id(i)].in_flight);  // never while a frame in flight uses it
    for (const auto& [h, v] : views) CHECK(v.image != id(i));
    images.erase(id(i));
}
size_t image_bytes(const Image& i) {
    size_t n = 0;
    for (uint32_t l = 0; l < i.levels.size(); ++l) n += size_t{std::max(1u, i.w >> l)} * std::max(1u, i.h >> l) * 4;
    return n;
}
void VKAPI_CALL GetImageMemoryRequirements(VkDevice, VkImage i, VkMemoryRequirements* r) { *r = {image_bytes(images[id(i)]), 256, 3}; }
VkResult VKAPI_CALL AllocateMemory(VkDevice, const VkMemoryAllocateInfo* ai, const VkAllocationCallbacks*, VkDeviceMemory* out) {
    if (no_memory || (fail_memory && --fail_memory == 0)) return VK_ERROR_OUT_OF_DEVICE_MEMORY;
    Memory m;
    m.size = ai->allocationSize, m.type = ai->memoryTypeIndex;
    if (m.type == 1) {
        m.host = static_cast<uint8_t*>(std::calloc(1, m.size));
        m.device = coherent ? m.host : static_cast<uint8_t*>(std::calloc(1, m.size));
    }
    memories[++next] = m;
    *out = handle<VkDeviceMemory>(next);
    return VK_SUCCESS;
}
void VKAPI_CALL FreeMemory(VkDevice, VkDeviceMemory m, const VkAllocationCallbacks*) {
    if (!m) return;
    Memory& x = memories[id(m)];
    for (const auto& [h, i] : images) CHECK(i.memory != id(m) || !i.in_flight);
    if (x.device != x.host) std::free(x.device);
    std::free(x.host);
    memories.erase(id(m));
}
VkResult VKAPI_CALL BindImageMemory(VkDevice, VkImage i, VkDeviceMemory m, VkDeviceSize) { images[id(i)].memory = id(m); return VK_SUCCESS; }
VkResult VKAPI_CALL CreateBuffer(VkDevice, const VkBufferCreateInfo* bi, const VkAllocationCallbacks*, VkBuffer* out) {
    buffers[++next] = {bi->size, 0, 0};
    *out = handle<VkBuffer>(next);
    return VK_SUCCESS;
}
void VKAPI_CALL DestroyBuffer(VkDevice, VkBuffer b, const VkAllocationCallbacks*) {
    if (!b) return;
    CHECK(buffers.count(id(b)) && !buffers[id(b)].in_flight);
    buffers.erase(id(b));
}
void VKAPI_CALL GetBufferMemoryRequirements(VkDevice, VkBuffer b, VkMemoryRequirements* r) { *r = {buffers[id(b)].size, 64, 2}; }
VkResult VKAPI_CALL BindBufferMemory(VkDevice, VkBuffer b, VkDeviceMemory m, VkDeviceSize) { buffers[id(b)].memory = id(m); return VK_SUCCESS; }
VkResult VKAPI_CALL MapMemory(VkDevice, VkDeviceMemory m, VkDeviceSize, VkDeviceSize, VkMemoryMapFlags, void** out) {
    memories[id(m)].mapped = true;
    *out = memories[id(m)].host;
    return VK_SUCCESS;
}
void VKAPI_CALL UnmapMemory(VkDevice, VkDeviceMemory m) { memories[id(m)].mapped = false; }
VkResult VKAPI_CALL FlushMappedMemoryRanges(VkDevice, uint32_t n, const VkMappedMemoryRange* r) {
    for (uint32_t i = 0; i < n; ++i) {
        Memory& m = memories[id(r[i].memory)];
        if (m.device != m.host) std::memcpy(m.device, m.host, m.size);
    }
    return VK_SUCCESS;
}
VkResult VKAPI_CALL InvalidateMappedMemoryRanges(VkDevice, uint32_t n, const VkMappedMemoryRange* r) {
    for (uint32_t i = 0; i < n; ++i) {
        Memory& m = memories[id(r[i].memory)];
        if (m.device != m.host) std::memcpy(m.host, m.device, m.size);
    }
    return VK_SUCCESS;
}
Commands& of(VkCommandBuffer cb) { return *reinterpret_cast<Commands*>(cb); }
void VKAPI_CALL CmdPipelineBarrier(VkCommandBuffer cb, VkPipelineStageFlags, VkPipelineStageFlags, VkDependencyFlags, uint32_t,
                                   const VkMemoryBarrier*, uint32_t, const VkBufferMemoryBarrier*, uint32_t n, const VkImageMemoryBarrier* b) {
    for (uint32_t i = 0; i < n; ++i) {
        const VkImageMemoryBarrier x = b[i];
        if (!images.count(id(x.image))) continue;  // the swapchain's
        of(cb).images.push_back(id(x.image));
        // an image an earlier frame still samples is never written: its picture shows there
        if (x.newLayout == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL && images[id(x.image)].format == VK_FORMAT_R8G8B8A8_UNORM)
            CHECK(!images[id(x.image)].sampled && std::count(of(cb).samples.begin(), of(cb).samples.end(), id(x.image)) == 0);
        of(cb).run.push_back([x] {
            Image& im = images[id(x.image)];
            CHECK(x.subresourceRange.baseMipLevel == 0 && x.subresourceRange.levelCount == im.levels.size());
            for (Level& l : im.levels) {
                CHECK(x.oldLayout == VK_IMAGE_LAYOUT_UNDEFINED || x.oldLayout == l.layout);
                if (x.oldLayout == VK_IMAGE_LAYOUT_UNDEFINED) l.px.clear();
                l.layout = x.newLayout;
            }
        });
    }
}
void fill(Image& im, uint32_t color) {
    CHECK(!im.levels.empty());
    im.levels[0].px.assign(im.w * im.h <= kSmall ? size_t{im.w} * im.h : 1, color);
}
void VKAPI_CALL CmdBlitImage(VkCommandBuffer cb, VkImage, VkImageLayout, VkImage dst, VkImageLayout layout, uint32_t, const VkImageBlit*, VkFilter) {
    of(cb).images.push_back(id(dst));
    of(cb).run.push_back([dst, layout, color = swap_color] {
        CHECK(images.count(id(dst)));
        CHECK(images[id(dst)].levels[0].layout == layout);
        fill(images[id(dst)], color);
    });
}
void VKAPI_CALL CmdCopyImageToBuffer(VkCommandBuffer cb, VkImage src, VkImageLayout layout, VkBuffer dst, uint32_t, const VkBufferImageCopy*) {
    of(cb).images.push_back(id(src));
    of(cb).buffers.push_back(id(dst));
    of(cb).run.push_back([=] {
        Image& im = images[id(src)];
        CHECK(im.levels[0].layout == layout);
        Memory& m = memories[buffers[id(dst)].memory];
        if (im.w * im.h <= kSmall) std::memcpy(m.device, im.levels[0].px.data(), std::min(m.size, im.levels[0].px.size() * 4));
    });
}
void VKAPI_CALL CmdCopyBufferToImage(VkCommandBuffer cb, VkBuffer src, VkImage dst, VkImageLayout layout, uint32_t n, const VkBufferImageCopy* c) {
    of(cb).images.push_back(id(dst));
    of(cb).buffers.push_back(id(src));
    for (uint32_t i = 0; i < n; ++i)
        of(cb).run.push_back([=, r = c[i]] {
            Image& im = images[id(dst)];
            const uint32_t l = r.imageSubresource.mipLevel;
            CHECK(l < im.levels.size() && im.levels[l].layout == layout);
            const uint32_t w = std::max(1u, im.w >> l), h = std::max(1u, im.h >> l);
            CHECK(r.imageExtent.width == w && r.imageExtent.height == h && r.imageExtent.depth == 1);
            CHECK(!r.bufferRowLength && !r.bufferImageHeight && r.bufferOffset % 4 == 0);
            const size_t bytes = size_t{w} * h * 4;
            CHECK(r.bufferOffset + bytes <= buffers[id(src)].size);
            biggest_copy = std::max(biggest_copy, bytes);
            const Memory& m = memories[buffers[id(src)].memory];
            im.levels[l].px.assign(w * h <= kSmall ? size_t{w} * h : 1, 0);
            std::memcpy(im.levels[l].px.data(), m.device + r.bufferOffset, im.levels[l].px.size() * 4);
        });
}
VkResult VKAPI_CALL CreateImageView(VkDevice, const VkImageViewCreateInfo* vi, const VkAllocationCallbacks*, VkImageView* out) {
    CHECK(images.count(id(vi->image)) && vi->subresourceRange.levelCount == images[id(vi->image)].levels.size());
    views[++next] = {id(vi->image), *vi};
    *out = handle<VkImageView>(next);
    return VK_SUCCESS;
}
void VKAPI_CALL DestroyImageView(VkDevice, VkImageView v, const VkAllocationCallbacks*) { if (v) CHECK(views.erase(id(v)) == 1); }
#define OTHER(name, Info, T)                                                                                       \
    VkResult VKAPI_CALL Create##name(VkDevice, const Info*, const VkAllocationCallbacks*, T* out) {                \
        others.insert(++next);                                                                                     \
        *out = handle<T>(next);                                                                                    \
        return VK_SUCCESS;                                                                                         \
    }                                                                                                              \
    void VKAPI_CALL Destroy##name(VkDevice, T h, const VkAllocationCallbacks*) { if (h) CHECK(others.erase(id(h)) == 1); }
OTHER(ShaderModule, VkShaderModuleCreateInfo, VkShaderModule)
OTHER(DescriptorSetLayout, VkDescriptorSetLayoutCreateInfo, VkDescriptorSetLayout)
OTHER(PipelineLayout, VkPipelineLayoutCreateInfo, VkPipelineLayout)
OTHER(Sampler, VkSamplerCreateInfo, VkSampler)
#undef OTHER
VkResult VKAPI_CALL CreateComputePipelines(VkDevice, VkPipelineCache, uint32_t, const VkComputePipelineCreateInfo*, const VkAllocationCallbacks*, VkPipeline* out) {
    others.insert(++next);
    *out = handle<VkPipeline>(next);
    return VK_SUCCESS;
}
void VKAPI_CALL DestroyPipeline(VkDevice, VkPipeline p, const VkAllocationCallbacks*) { if (p) others.erase(id(p)); }
VkResult VKAPI_CALL CreateDescriptorPool(VkDevice, const VkDescriptorPoolCreateInfo* ci, const VkAllocationCallbacks*, VkDescriptorPool* out) {
    pools[++next].max = ci->maxSets;
    *out = handle<VkDescriptorPool>(next);
    return VK_SUCCESS;
}
void VKAPI_CALL DestroyDescriptorPool(VkDevice, VkDescriptorPool p, const VkAllocationCallbacks*) { pools.erase(id(p)); }
int fail_set = 0;
VkResult VKAPI_CALL AllocateDescriptorSets(VkDevice, const VkDescriptorSetAllocateInfo* ai, VkDescriptorSet* out) {
    if (fail_set && --fail_set == 0) return VK_ERROR_OUT_OF_POOL_MEMORY;
    Pool& p = pools[id(ai->descriptorPool)];
    if (p.sets.size() >= p.max) return VK_ERROR_OUT_OF_POOL_MEMORY;
    p.sets.insert(++next);
    *out = handle<VkDescriptorSet>(next);
    return VK_SUCCESS;
}
VkResult VKAPI_CALL FreeDescriptorSets(VkDevice, VkDescriptorPool p, uint32_t, const VkDescriptorSet* s) {
    CHECK(pools[id(p)].sets.erase(id(*s)) == 1);
    set_image.erase(id(*s));
    return VK_SUCCESS;
}
void VKAPI_CALL UpdateDescriptorSets(VkDevice, uint32_t n, const VkWriteDescriptorSet* w, uint32_t, const VkCopyDescriptorSet*) {
    for (uint32_t i = 0; i < n; ++i)
        if (w[i].descriptorType == VK_DESCRIPTOR_TYPE_STORAGE_IMAGE) set_image[id(w[i].dstSet)] = views[id(w[i].pImageInfo->imageView)].image;
}
uint64_t bound = 0;
void VKAPI_CALL CmdBindPipeline(VkCommandBuffer, VkPipelineBindPoint, VkPipeline) {}
void VKAPI_CALL CmdBindDescriptorSets(VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint32_t, uint32_t, const VkDescriptorSet* s, uint32_t, const uint32_t*) { bound = id(*s); }
void VKAPI_CALL CmdPushConstants(VkCommandBuffer, VkPipelineLayout, VkShaderStageFlags, uint32_t, uint32_t, const void*) {}
void VKAPI_CALL CmdDispatch(VkCommandBuffer cb, uint32_t, uint32_t, uint32_t) {
    ++of(cb).dispatches;
    const uint64_t image = set_image[bound];
    of(cb).images.push_back(image);
    CHECK(!images[image].sampled);
    of(cb).run.push_back([image, color = world_color] { fill(images[image], color); });
}
void VKAPI_CALL FormatProperties(VkPhysicalDevice, VkFormat f, VkFormatProperties* p) {
    *p = {};
    p->optimalTilingFeatures = f == VK_FORMAT_R8G8B8A8_UNORM && lacks_rgba8 ? 0 : ~0u;
}
void VKAPI_CALL MemoryProperties(VkPhysicalDevice, VkPhysicalDeviceMemoryProperties* p) {
    *p = {};
    p->memoryTypeCount = 2;
    p->memoryTypes[0].propertyFlags = VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT;
    p->memoryTypes[1].propertyFlags = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | (coherent ? unsigned{VK_MEMORY_PROPERTY_HOST_COHERENT_BIT} : 0u);
}
PFN_vkVoidFunction VKAPI_CALL device_proc(VkDevice, const char* name) {
#define FN(n) if (!std::strcmp(name, "vk" #n)) return reinterpret_cast<PFN_vkVoidFunction>(&n);
    FN(CreateImage) FN(DestroyImage) FN(GetImageMemoryRequirements) FN(AllocateMemory) FN(FreeMemory) FN(BindImageMemory)
    FN(CreateBuffer) FN(DestroyBuffer) FN(GetBufferMemoryRequirements) FN(BindBufferMemory) FN(MapMemory) FN(UnmapMemory)
    FN(InvalidateMappedMemoryRanges) FN(FlushMappedMemoryRanges) FN(CmdPipelineBarrier) FN(CmdBlitImage)
    FN(CmdCopyImageToBuffer) FN(CmdCopyBufferToImage) FN(CreateImageView) FN(DestroyImageView) FN(CreateShaderModule)
    FN(DestroyShaderModule) FN(CreateDescriptorSetLayout) FN(DestroyDescriptorSetLayout) FN(CreatePipelineLayout)
    FN(DestroyPipelineLayout) FN(CreateComputePipelines) FN(DestroyPipeline) FN(CreateDescriptorPool) FN(DestroyDescriptorPool)
    FN(AllocateDescriptorSets) FN(FreeDescriptorSets) FN(UpdateDescriptorSets) FN(CreateSampler) FN(DestroySampler)
    FN(CmdBindPipeline) FN(CmdBindDescriptorSets) FN(CmdPushConstants) FN(CmdDispatch)
#undef FN
    return nullptr;
}
PFN_vkVoidFunction VKAPI_CALL instance_proc(VkInstance, const char* name) {
    if (!std::strcmp(name, "vkGetPhysicalDeviceFormatProperties")) return reinterpret_cast<PFN_vkVoidFunction>(&FormatProperties);
    if (!std::strcmp(name, "vkGetPhysicalDeviceMemoryProperties")) return reinterpret_cast<PFN_vkVoidFunction>(&MemoryProperties);
    return nullptr;
}
std::mutex fence_mu;
VkResult VKAPI_CALL fence_status(VkDevice, VkFence f) {
    std::lock_guard lk(fence_mu);
    return signalled.count(id(f)) ? VK_SUCCESS : VK_NOT_READY;
}
void submit(Commands&& c, uint64_t fence) {
    for (uint64_t i : c.images) ++images[i].in_flight;
    for (uint64_t i : c.samples) ++images[i].in_flight, ++images[i].sampled;
    for (uint64_t b : c.buffers) ++buffers[b].in_flight;
    flights.push_back({fence, std::move(c)});
}
// The GPU finishes its oldest `n` submissions.
void finish(size_t n = SIZE_MAX) {
    while (n-- && !flights.empty()) {
        Flight f = std::move(flights.front());
        flights.pop_front();
        for (auto& run : f.work.run) run();
        for (uint64_t i : f.work.images) --images[i].in_flight;
        for (uint64_t i : f.work.samples) --images[i].in_flight, --images[i].sampled;
        for (uint64_t b : f.work.buffers) --buffers[b].in_flight;
        std::lock_guard lk(fence_mu);
        if (f.fence) signalled.insert(f.fence);
    }
}
}  // namespace gpu

// ---- what vk.cpp, style.cpp and ui.cpp answer ----
namespace host {
std::atomic<uint64_t> ms{1000}, presents{1}, handles{0x100};
std::mutex log_mu;
std::vector<std::string> log;
std::set<KilnHandle> images;
std::mutex images_mu;
int decoded = 0;
std::function<void()> in_decode;
uint32_t overlay = 1;
kui::vkext::Registry reg;
std::map<uint64_t, uint32_t> output_mode;
bool pool_ran_dry = false;  // vk.cpp's check_vk: the overlay is off for the session then

struct Ops final : kui::vkext::Ops {
    VkDevice dev;
    explicit Ops(VkDevice d) : dev(d) {}
    static inline std::map<uint64_t, uint64_t> sets;  // set -> view
    VkDevice device() const override { return dev; }
    bool create_view(const VkImageViewCreateInfo& info, VkImageView* out) override { return gpu::CreateImageView(dev, &info, nullptr, out) == VK_SUCCESS; }
    void destroy_view(VkImageView v) override { gpu::DestroyImageView(dev, v, nullptr); }
    uint64_t add_texture(VkImageView view, VkImageLayout) override {
        // the pool also holds one set for each of kiln.ui's other images and ImGui's own: only the textures are here
        if (sets.size() >= kui::img::kDescriptorPoolSize) {
            pool_ran_dry = true;
            return 0;
        }
        sets[++gpu::next] = gpu::id(view);
        return gpu::next;
    }
    void remove_texture(uint64_t set) override { CHECK(sets.erase(set) == 1); output_mode.erase(set); }
};
std::string log_text() {
    std::lock_guard lk(log_mu);
    std::string s;
    for (const auto& l : log) s += l + "\n";
    return s;
}
size_t log_lines(const char* with) {
    std::lock_guard lk(log_mu);
    size_t n = 0;
    for (const auto& l : log) n += l.find(with) != std::string::npos;
    return n;
}
}  // namespace host

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
void logf(int, const char* fmt, ...) {
    char line[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(line, sizeof line, fmt, ap);
    va_end(ap);
    std::lock_guard lk(host::log_mu);
    host::log.push_back(line);
}
uint64_t now_ms() { return host::ms; }
KilnHandle next_handle() { return ++host::handles; }
KilnHandle image_create_texture(KilnOwner, uint32_t, uint32_t) {
    std::lock_guard lk(host::images_mu);
    if (host::images.size() >= img::kMaxImages) return 0;
    const KilnHandle h = next_handle();
    host::images.insert(h);
    return h;
}
void image_free(KilnHandle h) {
    std::lock_guard lk(host::images_mu);
    CHECK(host::images.erase(h) == 1);
}
// A PNG here is its real header and then one RGBA colour the whole picture has.
bool image_decode_png(const void* png, size_t len, std::vector<uint8_t>* rgba, uint32_t* w, uint32_t* h) {
    ++host::decoded;
    if (host::in_decode) host::in_decode();
    const auto* p = static_cast<const uint8_t*>(png);
    if (len < 37) return false;
    const auto be = [&](size_t at) { return uint32_t{p[at]} << 24 | uint32_t{p[at + 1]} << 16 | uint32_t{p[at + 2]} << 8 | p[at + 3]; };
    *w = be(16), *h = be(20);
    rgba->resize(size_t{*w} * *h * 4);
    for (size_t i = 0; i < rgba->size(); ++i) (*rgba)[i] = p[33 + i % 4];
    return true;
}
uint64_t vk_presents() { return host::presents; }
void vk_add_swapchain_usage(uint32_t) {}
namespace faces_depth { void want() {} }
// scene_picture.cpp: its own rules over images the fake driver knows, as the game would make them
namespace scene_pictures {
struct GameImages final : kpicture::Engine {
    std::map<uint64_t, VkImageView> views;  // by the image's number in the game's graph
    int depths = 0;
    kpicture::Call allocate(uint64_t graph, uint32_t w, uint32_t h, bool depth, kpicture::Ref* out) override {
        VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
        ci.extent = {w, h, 1};
        ci.format = depth ? VK_FORMAT_R32_SFLOAT : VK_FORMAT_R8G8B8A8_UNORM;
        ci.mipLevels = 1;
        VkImage image{};
        gpu::CreateImage({}, &ci, nullptr, &image);
        VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vi.image = image;
        vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        gpu::CreateImageView({}, &vi, nullptr, &views[gpu::id(image)]);
        *out = {graph, gpu::id(image)};
        depths += depth;
        return kpicture::Call::ok;
    }
    kpicture::Call release(uint64_t, kpicture::Ref* ref) override {
        gpu::DestroyImageView({}, views[ref->id], nullptr);
        views.erase(ref->id);
        gpu::DestroyImage({}, gpu::handle<VkImage>(ref->id), nullptr);  // checks that no frame in flight uses it
        return kpicture::Call::ok;
    }
};
GameImages images;
kpicture::Core core(images);
void drop(KilnHandle t) { core.drop(t); }
bool pending(KilnHandle t, uint64_t serial) { return core.pending(t, serial); }
void executed(uint64_t serial) { core.executed(serial); }
bool expects(KilnHandle t) { return core.expects(t); }
}  // namespace scene_pictures
void KILN_CALL owner_retiring(KilnOwner, void*) {}  // owner_retire.cpp's own observer: it knows nothing of render textures
namespace vk {
ExternalTexture register_external_image(VkImage image, const VkImageViewCreateInfo& view, VkFormat format, VkExtent2D extent,
                                        VkImageLayout expected, VkDevice device, bool counted) {
    if (std::exchange(witness::refuse_image, false)) return 0;
    vkext::Desc d;
    d.device = device, d.image = image, d.view_info = view, d.format = format, d.extent = extent, d.layout = expected, d.counted = counted;
    return host::reg.add(d);
}
void release_external(ExternalTexture id) { host::reg.release(id); }
bool use_done(uint64_t marker) { return host::reg.done(marker); }
bool external_idle(ExternalTexture id) { return host::reg.idle(id); }
bool external_gone(ExternalTexture id) { return host::reg.gone(id); }
vkext::State external_state(ExternalTexture id, char (*why)[112]) { return host::reg.state(id, why); }
bool external_sample(ExternalTexture id, uint64_t* tex) { return host::reg.sample(id, tex); }
uint32_t overlay_vk_state(char (*why)[160]) {
    if (why) std::snprintf(*why, sizeof *why, "%s", host::overlay == 2 ? "switched off" : "");
    return host::overlay;
}
void set_overlay_listener(void (*)()) {}
}  // namespace vk
}  // namespace kui
void ImGui_ImplVulkan_KilnSetTextureOutputMode(VkDescriptorSet set, uint32_t mode) { host::output_mode[gpu::id(set)] = mode; }

// ---- kiln-core's services ready() and the warning use ----
namespace api {
void(KILN_CALL* retiring)(KilnOwner, void*) = nullptr;  // what ready() subscribed to a mod's unload
KilnResult KILN_CALL subscribe_retiring(KilnOwner, void(KILN_CALL* fn)(KilnOwner, void*), void*, KilnHandle* out) {
    retiring = fn;
    *out = 1;
    return KILN_OK;
}
KilnHooksApi hooks{};
KilnResult KILN_CALL owner_id(KilnOwner owner, char* buf, size_t cap, size_t*) {
    CHECK(g_rt_mu.try_lock());  // asked outside the lock: the owners' own lock is taken in there
    g_rt_mu.unlock();
    std::snprintf(buf, cap, "mod:picture-wall-%u", static_cast<unsigned>(owner));
    return KILN_OK;
}
KilnOwnersInternalApi owners{};
const void* KILN_CALL service(KilnStr name, uint32_t) {
    const std::string_view asked(name.ptr, name.len);
    if (asked == KILN_OWNERS_INTERNAL_SERVICE) return &owners;
    return asked == KILN_HOOKS_SERVICE ? &hooks : nullptr;
}
KilnApi table{};
void start() {
    owners.header.size = sizeof owners;
    owners.owner_id = &owner_id;
    hooks.header.size = sizeof hooks;
    hooks.header.version = 2;
    hooks.subscribe_owner_retiring = &subscribe_retiring;
    table.size = offsetof(KilnApi, service) + sizeof(void*);
    table.service = &service;
    kui::rtex::ready(&table, 1);
}
}  // namespace api

// ---- the overlay's frames ----
namespace rt = kui::rtex;
constexpr KilnOwner kMod = 7, kOther = 8;
constexpr uint32_t kNothing = 0;

struct Overlay {
    VkDevice device = gpu::handle<VkDevice>(0xD1);
    VkFormat format = VK_FORMAT_B8G8R8A8_UNORM;
    VkColorSpaceKHR space = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
    VkImageUsageFlags usage = ~0u;
    gpu::Commands game;       // what the game's frame recorded (world copies)
    size_t behind = 0;        // frames the GPU is behind (0: each frame is finished before the next)
    uint64_t fence = 0x9000;
    std::vector<uint32_t> seen;     // a frame's sampled pictures: their first pixel (kNothing: nothing drawn)
    std::vector<uint32_t> alpha;    // their view's alpha swizzle

    uint32_t render_w = 1280, render_h = 720;  // the world's render size (rounded under upscaling)
    rt::WorldSource world_source() const {
        rt::WorldSource s;
        s.view = gpu::handle<VkImageView>(0xABC);
        s.render_w = render_w, s.render_h = render_h, s.tex_w = 1920, s.tex_h = 1080, s.format = VK_FORMAT_R16G16B16A16_SFLOAT;
        return s;
    }
    // One present. `draw`: the textures the frame draws. `submit`: false: the frame is given up after it was recorded.
    // `during`: runs after the frame was recorded and before it ends (another thread's call landing there).
    void frame(const std::vector<KilnHandle>& draw = {}, bool submit = true, const std::function<void()>& during = {}) {
        if (rt::world_wanted()) rt::record_world(reinterpret_cast<VkCommandBuffer>(&game), world_source());
        if (!game.run.empty()) gpu::submit(std::exchange(game, {}), 0);
        rt::Frame f;
        f.instance = gpu::handle<VkInstance>(1), f.physical = gpu::handle<VkPhysicalDevice>(2), f.device = device;
        f.gipa = &gpu::instance_proc, f.gdpa = &gpu::device_proc;
        f.image = gpu::handle<VkImage>(0x5), f.format = format, f.colorspace = space, f.extent = {1920, 1080}, f.usage = usage;
        f.presents = ++host::presents;
        rt::frame_begin(f);
        host::Ops ops(device);
        host::reg.collect(ops);
        host::reg.prepare(ops);
        f.serial = host::reg.begin_frame(device);
        gpu::Commands cb;
        std::vector<uint64_t> looked;
        alpha.clear();
        for (KilnHandle t : draw) {
            KilnHandle image = 0;
            uint64_t set = 0;
            rt::image(t, &image);
            if (!image || !rt::texture_sample(image, &set)) {
                looked.push_back(0);
                alpha.push_back(0);
                continue;
            }
            const gpu::View& v = gpu::views[host::Ops::sets[set]];
            looked.push_back(v.image);
            alpha.push_back(static_cast<uint32_t>(v.info.components.a));
            cb.samples.push_back(v.image);
        }
        f.commands = reinterpret_cast<VkCommandBuffer>(&cb);
        const bool any = rt::due() && rt::record(f);
        if (during) during();
        const bool sent = submit && (any || !cb.samples.empty());
        if (sent) {
            // the render pass after the copies: what the drawn textures look like
            seen.assign(looked.size(), kNothing);
            cb.run.push_back([this, looked] {
                for (size_t i = 0; i < looked.size(); ++i) {
                    if (!looked[i]) continue;
                    gpu::Image& im = gpu::images[looked[i]];
                    for (const gpu::Level& l : im.levels) CHECK(l.layout == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
                    if (i < seen.size()) seen[i] = im.levels[0].px.empty() ? 0xdeadbeefu : im.levels[0].px[0];
                }
            });
            host::reg.submitted(device, gpu::handle<VkFence>(++fence), &gpu::fence_status);
            gpu::submit(std::move(cb), fence);
        } else {
            seen.assign(looked.size(), kNothing);
        }
        host::reg.end_frame(false);
        rt::frame_end(f.serial, sent);
        while (gpu::flights.size() > behind) gpu::finish(1);
        rt::after_present();
        host::ms += 16;
    }
    void frames(int n, const std::vector<KilnHandle>& draw = {}) {
        for (int i = 0; i < n; ++i) frame(draw);
    }
    // The picture a texture shows now (its first pixel).
    uint32_t look(KilnHandle t) {
        frame({t});
        gpu::finish();
        return seen.empty() ? kNothing : seen[0];
    }
    // The game's device goes, in vk.cpp's order: it is idle, the overlay lets go of its views, then render textures end.
    void device_goes() {
        gpu::finish();
        host::Ops ops(device);
        host::reg.forget_device(&ops, device, "gone");
        rt::device_gone(device);
    }
    // Everything ended and gone: nothing on the device is left behind.
    void close() {
        rt::clear(kMod);
        rt::clear(kOther);
        frames(4);
        gpu::finish();
        host::ms += 5000;
        frames(4);
        device_goes();
        CHECK(gpu::objects() == 0);
        CHECK(host::images.empty());
        CHECK(g_bytes.load() == 0);
        gpu::flights.clear();
        gpu::signalled.clear();
    }
};

static KilnHandle make(uint32_t w, uint32_t h, KilnOwner owner = kMod) {
    KilnHandle t = 0;
    CHECK(rt::create(owner, w, h, &t) == KILN_OK && t);
    return t;
}
static std::vector<uint8_t> solid(uint32_t w, uint32_t h, uint32_t color) {
    std::vector<uint8_t> px(size_t{w} * h * 4);
    for (size_t i = 0; i < px.size(); i += 4) std::memcpy(px.data() + i, &color, 4);
    return px;
}
static KilnResult set(KilnHandle t, uint32_t w, uint32_t h, uint32_t color, uint32_t flags = 0) {
    const auto px = solid(w, h, color);
    return rt::set_pixels(t, px.data(), px.size(), flags);
}
static std::vector<uint8_t> png(uint32_t w, uint32_t h, uint32_t color) {
    std::vector<uint8_t> p(37, 0);
    const uint8_t head[16] = {0x89, 'P', 'N', 'G', '\r', '\n', 0x1a, '\n', 0, 0, 0, 13, 'I', 'H', 'D', 'R'};
    std::memcpy(p.data(), head, 16);
    for (int i = 0; i < 4; ++i) p[16 + i] = static_cast<uint8_t>(w >> (24 - 8 * i)), p[20 + i] = static_cast<uint8_t>(h >> (24 - 8 * i));
    p[24] = 8, p[25] = 6;
    std::memcpy(p.data() + 33, &color, 4);
    return p;
}
static KilnRenderTextureInfo info(KilnHandle t) {
    KilnRenderTextureInfo i{};
    i.size = sizeof i;
    CHECK(rt::info(t, &i) == KILN_OK);
    return i;
}
static KilnRenderTextureReads holds(KilnHandle t) {
    KilnRenderTextureReads r{};
    r.size = sizeof r;
    CHECK(rt::reads(t, &r) == KILN_OK);
    return r;
}
static uint64_t status_bytes() {
    KilnRenderTextureStatus s{};
    s.size = sizeof s;
    CHECK(rt::status(&s) == KILN_OK);
    return s.bytes;
}
static KilnResult ask(KilnHandle t, uint32_t flags = 0, uint32_t interval = 0) {
    KilnRenderCapture c{};
    c.size = sizeof c;
    c.flags = flags;
    c.interval_ms = interval;
    return rt::capture(t, &c);
}
constexpr uint32_t kRed = 0xff0000ffu, kGreen = 0xff00ff00u, kBlue = 0xffff0000u, kGlass = 0x40336699u;
constexpr uint32_t kMips = KILN_RENDER_TEXTURE_SET_MIPMAPS, kKeep = KILN_RENDER_TEXTURE_SET_READBACK;

// A set shows, with its alpha and its whole mip chain, at sizes whose sides are odd too.
static void shows() {
    Overlay o;
    const KilnHandle t = make(5, 3);
    CHECK(o.look(t) == kNothing && holds(t).content == KILN_RENDER_TEXTURE_CONTENT_EMPTY && holds(t).mip_levels == 0);
    CHECK(set(t, 5, 3, kGlass, kMips) == KILN_OK);
    CHECK(info(t).flags & KILN_RENDER_TEXTURE_PENDING);
    o.frames(2);
    CHECK(o.look(t) == kGlass);
    CHECK(o.alpha[0] == VK_COMPONENT_SWIZZLE_IDENTITY);  // a mod's alpha counts
    CHECK(info(t).state == KILN_RENDER_TEXTURE_READY && !(info(t).flags & KILN_RENDER_TEXTURE_PENDING));
    CHECK(holds(t).content == KILN_RENDER_TEXTURE_CONTENT_PIXELS && holds(t).mip_levels == 3);
    CHECK(gpu::images.size() == 1);
    for (const auto& [h, im] : gpu::images) {
        CHECK(im.levels.size() == 3);
        for (const auto& l : im.levels)
            for (uint32_t px : l.px) CHECK(px == kGlass);  // every texel of every level, no row or column missed
    }
    // a capture on the same texture: opaque; then pixels again: the alpha is the mod's
    CHECK(ask(t) == KILN_OK);
    o.frames(2);
    CHECK(o.look(t) == gpu::swap_color && o.alpha[0] == VK_COMPONENT_SWIZZLE_ONE);
    CHECK(holds(t).content == KILN_RENDER_TEXTURE_CONTENT_PICTURE && holds(t).mip_levels == 1);
    CHECK(set(t, 5, 3, kGlass) == KILN_OK);
    o.frames(2);
    CHECK(o.look(t) == kGlass && o.alpha[0] == VK_COMPONENT_SWIZZLE_IDENTITY && holds(t).mip_levels == 1);
    // the texture always drew something from its first picture on
    for (uint32_t color : {kRed, kGreen, kBlue}) {
        CHECK(set(t, 5, 3, color, color == kGreen ? kMips : 0u) == KILN_OK);
        for (int i = 0; i < 4; ++i) CHECK(o.look(t) != kNothing);
        CHECK(o.look(t) == color);
    }
    o.close();
}

// The game's picture switches between SDR and HDR: a mod's picture stays and keeps its own colours.
static void hdr_switch() {
    Overlay o;
    const KilnHandle t = make(8, 8), c = make(8, 8);
    CHECK(set(t, 8, 8, kRed) == KILN_OK && ask(c) == KILN_OK);
    o.frames(3);
    CHECK(o.look(t) == kRed && o.look(c) == gpu::swap_color);
    o.format = VK_FORMAT_A2B10G10R10_UNORM_PACK32, o.space = VK_COLOR_SPACE_HDR10_ST2084_EXT;
    host::reg.drop_all("a new swapchain");
    CHECK(o.look(t) == kRed && info(t).state == KILN_RENDER_TEXTURE_READY);
    CHECK(o.look(c) == kNothing && info(c).reason == KILN_RENDER_TEXTURE_PICTURE_CHANGED);
    for (const auto& [set, mode] : host::output_mode) CHECK(mode == 0);  // SDR pixels: the overlay converts them
    CHECK(set(t, 8, 8, kGreen) == KILN_OK && ask(c) == KILN_OK);
    o.frames(3);
    CHECK(o.look(t) == kGreen && o.look(c) == gpu::swap_color);
    o.close();
}

// Two pictures take turns while the GPU is frames behind: no image a running frame samples is written (the driver
// checks), and the newest picture shows in the end.
static void swaps_with_frames_in_flight() {
    Overlay o;
    const KilnHandle t = make(16, 16);
    CHECK(set(t, 16, 16, 1 | 0xff000000u, kMips) == KILN_OK);
    o.frames(2);
    o.behind = 3;
    uint32_t last = 0;
    for (uint32_t i = 2; i < 40; ++i) {
        CHECK(set(t, 16, 16, last = i | 0xff000000u, kMips) == KILN_OK);
        o.frame({t});
        if (i > 6) CHECK(o.seen.empty() || o.seen[0] != 0xdeadbeefu);
    }
    o.frames(8, {t});
    o.behind = 0;
    CHECK(o.look(t) == last);
    o.close();
}

// The graphics card has no memory left: the set is refused, the picture that shows stays, and it works again later.
static void gpu_memory() {
    Overlay o;
    const KilnHandle t = make(16, 16);
    gpu::no_memory = true;
    CHECK(set(t, 16, 16, kRed) == KILN_OK);
    o.frames(2);
    CHECK(info(t).state == KILN_RENDER_TEXTURE_WAITING && info(t).refusal == KILN_RENDER_TEXTURE_GPU_MEMORY && info(t).detail[0]);
    CHECK(!(info(t).flags & KILN_RENDER_TEXTURE_PENDING));
    gpu::no_memory = false;
    CHECK(set(t, 16, 16, kRed, kMips) == KILN_OK && info(t).refusal == KILN_RENDER_TEXTURE_OK);
    o.frames(2);
    CHECK(o.look(t) == kRed);
    host::ms += 5000;
    o.frames(2);
    // every allocation the next pictures need, one after the other: the second image, the staging buffer, other levels
    for (uint32_t flags : {kMips, 0u})
        for (int n = 1; n <= 3; ++n) {
            gpu::fail_memory = n;
            CHECK(set(t, 16, 16, kGreen, flags) == KILN_OK);
            o.frames(3);
            const bool failed = gpu::fail_memory == 0;
            gpu::fail_memory = 0;
            const uint32_t now = o.look(t);
            CHECK(now == (failed ? kRed : kGreen));
            CHECK(info(t).state == KILN_RENDER_TEXTURE_READY && holds(t).content == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
            CHECK(info(t).refusal == (failed ? KILN_RENDER_TEXTURE_GPU_MEMORY : KILN_RENDER_TEXTURE_OK));
            CHECK(set(t, 16, 16, kRed, kMips) == KILN_OK);
            o.frames(3);
            CHECK(o.look(t) == kRed);
            host::ms += 5000;
            o.frames(2);
        }
    // a graphics card that cannot sample the pictures at all says so (the picture's format, not its memory)
    gpu::lacks_rgba8 = true;
    o.device_goes();  // asked once a device
    const KilnHandle u = make(4, 4);
    CHECK(set(u, 4, 4, kRed) == KILN_OK);
    o.frames(2);
    CHECK(info(u).refusal == KILN_RENDER_TEXTURE_FORMAT);
    gpu::lacks_rgba8 = false;
    o.close();
}

// The computer has no memory left: an answer, never an exception through the C table; the picture that shows stays.
static void computer_memory() {
    Overlay o;
    const KilnHandle t = make(64, 64);
    CHECK(set(t, 64, 64, kRed, kMips) == KILN_OK);
    o.frames(3);
    const auto px = solid(64, 64, kGreen);
    const auto file = png(64, 64, kGreen);
    heap::watch(4096);
    heap::refuse = true;
    KilnResult a = KILN_OK, b = KILN_OK;
    bool threw = false;
    try {
        a = rt::set_pixels(t, px.data(), px.size(), kMips);
        b = rt::set_png(t, file.data(), file.size(), kMips);
    } catch (const std::bad_alloc&) {
        threw = true;
    }
    if (threw && !g_rt_mu.try_lock()) std::printf("the lock is still held\n");
    else if (threw) g_rt_mu.unlock();
    heap::off();
    CHECK(!threw && a == KILN_ERR_UNAVAILABLE && b == KILN_ERR_UNAVAILABLE);
    CHECK(info(t).refusal == KILN_RENDER_TEXTURE_MEMORY_LIMIT && info(t).detail[0]);
    CHECK(o.look(t) == kRed);
    CHECK(rt::set_pixels(t, px.data(), px.size(), kMips) == KILN_OK && info(t).refusal == KILN_RENDER_TEXTURE_OK);
    o.frames(3);
    CHECK(o.look(t) == kGreen);
    o.close();
}

// Decoding, the copy and the mipmaps: never under the lock the game's present thread takes every frame.
static void big_work_outside_the_lock() {
    Overlay o;
    const KilnHandle t = make(256, 256);
    const auto px = solid(256, 256, kGreen);
    const auto file = png(256, 256, kBlue);
    heap::watch(16384);
    CHECK(rt::set_pixels(t, px.data(), px.size(), kMips | kKeep) == KILN_OK);
    CHECK(heap::under_lock == 0);
    heap::watch(16384);
    CHECK(rt::set_png(t, file.data(), file.size(), kMips) == KILN_OK);
    CHECK(heap::under_lock == 0);
    heap::watch(16384);
    o.frames(3);
    CHECK(heap::under_lock == 0);  // nor does the present thread make big blocks
    heap::off();
    CHECK(o.look(t) == kBlue);
    o.close();
}

// What a picture costs once it shows: its image, and the copy read-back asked for. The way there costs nothing for long.
static void memory_goes_again() {
    Overlay o;
    const KilnHandle t = make(64, 64), k = make(64, 64);
    const size_t base = 64 * 64 * 4, chain = krtex::mip_chain_bytes(64, 64);
    heap::watch(4096);
    CHECK(set(t, 64, 64, kRed, kMips) == KILN_OK && set(k, 64, 64, kGreen, kMips | kKeep) == KILN_OK);
    CHECK(holds(t).memory_bytes >= chain);  // the picture on its way counts too
    o.frames(3);
    CHECK(o.look(t) == kRed && o.look(k) == kGreen);
    CHECK(heap::live.load() == static_cast<int64_t>(base));  // only the copy read-back asked for
    host::ms += 2000;
    o.frames(2);
    CHECK(gpu::host_visible_bytes() == 0);  // the staging buffers went
    CHECK(holds(t).memory_bytes == chain && holds(k).memory_bytes == chain + base);
    CHECK(status_bytes() == gpu::device_bytes() && gpu::device_bytes() == 2 * chain);
    heap::off();
    o.close();
}

// While a new picture waits, everything a mod asks answers for the picture that shows.
static void answers_for_the_picture_that_shows() {
    Overlay o;
    const KilnHandle t = make(16, 16);
    std::vector<uint8_t> out(16 * 16 * 4);
    size_t n = 0;
    CHECK(rt::read(t, out.data(), out.size(), &n) == KILN_ERR_UNAVAILABLE);
    CHECK(set(t, 16, 16, kRed, kMips | kKeep) == KILN_OK);
    CHECK(rt::read(t, out.data(), out.size(), &n) == KILN_ERR_UNAVAILABLE);
    o.frames(2);
    const auto reads = [&](uint32_t color) {
        std::memset(out.data(), 0, out.size());
        return (info(t).flags & KILN_RENDER_TEXTURE_PIXELS) && rt::read(t, out.data(), out.size(), &n) == KILN_OK && n == out.size() &&
               std::memcmp(out.data(), solid(16, 16, color).data(), n) == 0;
    };
    CHECK(reads(kRed) && holds(t).mip_levels == 5);
    CHECK(rt::read(t, out.data(), 8, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == out.size());
    CHECK(set(t, 16, 16, kGreen, kKeep) == KILN_OK);
    CHECK(reads(kRed) && holds(t).mip_levels == 5);
    // replaced by a capture before it was drawn: it never showed, so nobody reads it
    CHECK(ask(t) == KILN_OK);
    CHECK(reads(kRed) && holds(t).mip_levels == 5);
    CHECK(ask(t, KILN_RENDER_CAPTURE_STOP) == KILN_OK);
    o.frames(3);
    CHECK(reads(kRed) && holds(t).mip_levels == 5 && o.look(t) == kRed);
    CHECK(set(t, 16, 16, kBlue) == KILN_OK);
    CHECK(reads(kRed));
    o.frames(3);
    CHECK(!(info(t).flags & KILN_RENDER_TEXTURE_PIXELS) && rt::read(t, out.data(), out.size(), &n) == KILN_ERR_UNAVAILABLE);
    CHECK(holds(t).mip_levels == 1 && o.look(t) == kBlue);
    o.close();
}

// A call from another thread lands while the overlay's frame is on its way: the later request wins, whatever happened to
// the frame.
static void the_later_request_wins() {
    for (bool submitted : {true, false}) {
        Overlay o;
        const KilnHandle t = make(8, 8);
        CHECK(set(t, 8, 8, kRed) == KILN_OK);
        o.frames(2);
        // a set while a capture's frame ends
        CHECK(ask(t) == KILN_OK);
        o.frame({}, submitted, [&] { CHECK(set(t, 8, 8, kGreen) == KILN_OK); });
        o.frames(4);
        CHECK(o.look(t) == kGreen && holds(t).content == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
        // a capture while a set's frame ends
        CHECK(set(t, 8, 8, kBlue) == KILN_OK);
        o.frame({}, submitted, [&] { CHECK(ask(t) == KILN_OK); });
        o.frames(4);
        CHECK(o.look(t) == gpu::swap_color && holds(t).content == KILN_RENDER_TEXTURE_CONTENT_PICTURE);
        // a set while a set's frame ends
        CHECK(set(t, 8, 8, kBlue) == KILN_OK);
        o.frame({}, submitted, [&] { CHECK(set(t, 8, 8, kRed) == KILN_OK); });
        o.frames(4);
        CHECK(o.look(t) == kRed);
        // a set after a repeating capture ends the repeat
        CHECK(ask(t, KILN_RENDER_CAPTURE_REPEAT, 16) == KILN_OK);
        o.frames(3);
        o.frame({}, submitted, [&] { CHECK(set(t, 8, 8, kGreen) == KILN_OK); });
        o.frames(6);
        CHECK(o.look(t) == kGreen && !(info(t).flags & KILN_RENDER_TEXTURE_REPEATING));
        o.close();
    }
}

// A frame that never reached the GPU: the picture that shows goes on showing, the new one comes with the next frame.
static void frames_that_never_ran() {
    Overlay o;
    const KilnHandle t = make(8, 8);
    CHECK(set(t, 8, 8, kRed, kMips) == KILN_OK);
    o.frame({}, false);
    CHECK(info(t).state == KILN_RENDER_TEXTURE_WAITING && (info(t).flags & KILN_RENDER_TEXTURE_PENDING));
    o.frames(2);
    CHECK(o.look(t) == kRed);
    CHECK(set(t, 8, 8, kGreen) == KILN_OK);  // other levels: another image
    o.frame({t}, false);
    CHECK(holds(t).mip_levels == 4 && (info(t).flags & KILN_RENDER_TEXTURE_PENDING));
    o.frames(3);
    CHECK(o.look(t) == kGreen);
    // a capture of the picture replaces it only once it ran
    CHECK(ask(t) == KILN_OK);
    o.frame({t}, false);
    gpu::fail_memory = 0;
    CHECK(holds(t).content == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
    CHECK(o.look(t) != kNothing);
    o.frames(2);
    CHECK(o.look(t) == gpu::swap_color);
    o.close();
}

// Pictures share the captures' room: at most 62,208,000 pixels a second, four a frame.
static void budget_a_second() {
    Overlay o;
    std::vector<KilnHandle> t;
    for (int i = 0; i < 9; ++i) t.push_back(make(4096, 2048));
    for (KilnHandle h : t) CHECK(set(h, 4096, 2048, kRed) == KILN_OK);
    for (int i = 0; i < 50; ++i) o.frame();  // 0.8 s
    int shown = 0;
    for (KilnHandle h : t) shown += info(h).state == KILN_RENDER_TEXTURE_READY;
    CHECK(shown == 7);  // 7 x 8,388,608
    for (int i = 0; i < 40; ++i) o.frame();
    for (KilnHandle h : t) CHECK(info(h).state == KILN_RENDER_TEXTURE_READY);
    o.close();
}

// The largest picture goes through, and another mod's captures go on meanwhile.
static void a_huge_picture_beside_captures() {
    Overlay o;
    const KilnHandle big = make(4096, 4096), small = make(64, 64, kOther);
    CHECK(ask(small, KILN_RENDER_CAPTURE_REPEAT, 16) == KILN_OK);
    o.frames(2);
    const uint64_t before = info(small).captures;
    CHECK(set(big, 4096, 4096, kRed, kMips) == KILN_OK);
    int at = 0;
    for (int i = 1; i <= 40; ++i) {
        o.frame();
        if (!at && info(big).state == KILN_RENDER_TEXTURE_READY) at = i;
    }
    CHECK(at > 0 && at <= 20);
    CHECK(info(small).captures >= before + 37);  // the frame that takes the big picture, and one to spare
    CHECK(holds(big).mip_levels == 13 && o.look(big) == kRed);
    o.close();
}

// A set that takes the place of one still waiting keeps its place in the row.
static void a_newer_set_keeps_its_place() {
    Overlay o;
    std::vector<KilnHandle> t;
    for (int i = 0; i < 6; ++i) {
        t.push_back(make(8, 8));
        CHECK(set(t.back(), 8, 8, kRed) == KILN_OK);
        ++host::ms;
    }
    CHECK(set(t[0], 8, 8, kGreen) == KILN_OK);
    o.frame();
    CHECK(info(t[0]).state == KILN_RENDER_TEXTURE_READY && info(t[5]).state == KILN_RENDER_TEXTURE_WAITING);
    KilnRenderTextureStatus s{};
    s.size = sizeof s;
    CHECK(rt::status(&s) == KILN_OK && s.live == 6 && s.pending == 2);
    o.frames(2);
    CHECK(o.look(t[0]) == kGreen);
    o.close();
}

// Textures that end at every point of a picture's way: nothing in flight is destroyed, nothing stays behind.
static void ends_anywhere() {
    for (int point = 0; point < 6; ++point) {
        Overlay o;
        o.behind = 2;
        const KilnHandle t = make(32, 32);
        CHECK(set(t, 32, 32, kRed, kMips | kKeep) == KILN_OK);
        if (point == 0) CHECK(rt::release(t) == KILN_OK);
        if (point >= 1) o.frame({}, true, [&] { if (point == 1) rt::release(t); });
        if (point >= 2) o.frame({t});
        if (point == 2) CHECK(rt::release(t) == KILN_OK);
        if (point >= 3) {
            CHECK(set(t, 32, 32, kGreen, point == 5 ? 0u : kMips) == KILN_OK);
            o.frame({t}, true, [&] { if (point >= 4) rt::release(t); });
            CHECK(rt::release(t) == KILN_OK);
        }
        CHECK(info(t).state == KILN_RENDER_TEXTURE_ENDED && holds(t).memory_bytes == 0 && holds(t).mip_levels == 0);
        CHECK(set(t, 32, 32, kRed) == KILN_ERR_UNAVAILABLE && info(t).refusal == KILN_RENDER_TEXTURE_RELEASED);
        o.close();
    }
    // the device goes away with everything on it, a picture still on its way
    Overlay o;
    const KilnHandle a = make(32, 32), b = make(4096, 1024);
    CHECK(set(a, 32, 32, kRed) == KILN_OK && set(b, 4096, 1024, kRed, kMips) == KILN_OK);
    o.frames(1);
    o.device_goes();
    CHECK(info(a).state == KILN_RENDER_TEXTURE_ENDED && info(a).reason == KILN_RENDER_TEXTURE_DEVICE);
    host::Ops ops(o.device);
    host::reg.forget_device(&ops, o.device, "gone");
    CHECK(gpu::objects() == 0);
    o.close();
}

// A mod unloads while its worker is inside a set: the set answers, nothing comes back to life.
static void owner_unloads_during_a_set() {
    Overlay o;
    const KilnHandle t = make(64, 64, 9);
    const auto file = png(64, 64, kRed);
    host::in_decode = [&] {
        // from another thread, as the unload runs: it must not wait for the decoding
        auto gone = std::async(std::launch::async, [] { api::retiring(9, nullptr); });
        CHECK(gone.wait_for(std::chrono::seconds(20)) == std::future_status::ready);
    };
    CHECK(rt::set_png(t, file.data(), file.size(), kMips) == KILN_ERR_NOT_FOUND);
    host::in_decode = {};
    KilnHandle again = 0;
    CHECK(rt::create(9, 8, 8, &again) == KILN_ERR_REVOKED && !again);
    CHECK(set(t, 64, 64, kRed) == KILN_ERR_NOT_FOUND);
    o.close();
}

static void photos() {
    namespace p = kui::photo;
    Overlay o;
    g_backend.world = true;
    api::table.size = sizeof api::table;
    api::table.session = [](KilnSessionInfo* s) -> KilnResult {
        s->worlds[KILN_WORLD_CLIENT] = 1;
        s->sessions[KILN_WORLD_CLIENT] = 42;
        return KILN_OK;
    };
    api::table.subscribe_world = [](KilnOwner, KilnWorldEventFn, void*, KilnHandle*) -> KilnResult { return KILN_OK; };
    kui::g_api = &api::table;
    rt::ready(kui::g_api, 1);
    const auto t = make(8, 8), other = make(8, 8, kOther);
    auto pixels = [&](uint32_t color) {
        std::vector<uint8_t> bytes(8 * 8 * 4);
        size_t n{};
        return rt::read(t, bytes.data(), bytes.size(), &n) == KILN_OK && n == bytes.size() &&
               !std::memcmp(bytes.data(), solid(8, 8, color).data(), n);
    };
    CHECK(set(t, 8, 8, kRed, kKeep) == KILN_OK);
    o.frames(2);
    CHECK(o.look(t) == kRed && pixels(kRed) && !p::links && !p::active());
    KilnRenderCapture req{}, stop{};
    req.size = stop.size = sizeof req;
    req.flags = KILN_RENDER_CAPTURE_READBACK;
    stop.flags = KILN_RENDER_CAPTURE_STOP;
    auto photo = [&](const KilnRenderCapture* r = nullptr) {
        KilnRenderPhoto s{};
        s.size = sizeof s;
        CHECK(rt::texture_photo(kMod, t, r, &s) == KILN_OK);
        return s;
    };
    KilnRenderPhoto s{};
    CHECK(rt::texture_photo(kMod, t, &req, &s) == KILN_ERR_INVALID_ARGUMENT);
    s.size = sizeof s;
    CHECK(rt::texture_photo(kOther, t, &req, &s) == KILN_ERR_NOT_FOUND);
    const auto idle_request = g_request;
    const auto idle_walks = p::walks;
    auto idle = [&] {
        CHECK(!p::links && !p::active() && !p::delay && !g_photo.handle && !g_changing);
        CHECK(o.game.run.empty());
    };
    CHECK(photo().state == KILN_PHOTO_IDLE);
    idle();
    p::fail = true;
    CHECK(photo(&req).state == KILN_PHOTO_UNAVAILABLE && !p::links && !p::active());
    idle();
    CHECK(g_request == idle_request && p::walks == idle_walks);
    p::fail = false;
    auto id = photo(&req).generation;
    CHECK(id && p::active() == id && p::links && p::delay == 3000);
    CHECK(rt::texture_photo(kOther, other, &req, &s) == KILN_OK && s.state == KILN_PHOTO_BUSY);
    CHECK(ask(t) == KILN_ERR_UNAVAILABLE && set(t, 8, 8, kGreen) == KILN_ERR_UNAVAILABLE);
    CHECK(ask(other, KILN_RENDER_CAPTURE_WORLD) == KILN_OK);
    o.frames(2);
    auto body = [&] { CHECK(p::workers.observe(id, false, host::ms)); };
    auto equipped = [&] { body(); CHECK(p::workers.observe(id, true, host::ms)); };
    auto pass = [&](uint64_t frame) { return rt::photo_pass(id, 42, frame); };
    body();
    host::ms += 499;
    p::absent = true;
    CHECK(!pass(1) && !photo().unequipped);
    ++host::ms;
    CHECK(!pass(2) && photo().unequipped && photo().frames == 1);
    ++host::ms;
    CHECK(!pass(3) && !photo().frames);
    p::absent = false;
    body();
    host::ms += 500;
    CHECK(!pass(4) && !photo().frames);
    CHECK(photo(&stop).state == KILN_PHOTO_CANCELLED && !p::active() && !p::links);
    idle();
    // a player without equipment: the entities are walked ten times a second at most, not in every frame, and the
    // photo still becomes ready; a weapon drawn between two walks counts at once
    id = photo(&req).generation;
    body();
    host::ms += 500;
    body();
    p::absent = true;
    p::walks = 0;
    bool taken = false;
    for (int n = 1; n <= 60 && !taken; ++n) {
        host::ms += 10;
        body();
        taken = pass(n);
    }
    CHECK(taken && photo().unequipped && photo().ready_ms >= 400 && p::walks >= 4 && p::walks <= 6);
    host::ms += 10;
    const int walks = p::walks;
    equipped();
    CHECK(pass(61) && !photo().unequipped && photo().equipment && p::walks == walks);  // hidden from its first moment on
    p::absent = false;
    CHECK(photo(&stop).state == KILN_PHOTO_CANCELLED);
    auto old = id;
    id = photo(&req).generation;
    CHECK(id > old && !p::workers.observe(old, true, host::ms));
    rt::expire_photo(old);
    o.frame();
    equipped();
    for (int n = 1; n <= 23; ++n) CHECK(!pass(n));
    CHECK(!pass(23) && photo().frames == 23);
    host::ms += 399;
    CHECK(!pass(24) && photo().ready_ms == 399);
    ++host::ms;
    CHECK(pass(25) && photo().ready_ms == 400);
    auto src = o.world_source();
    src.frame = 25;
    auto copy = [&] { return rt::record_world(reinterpret_cast<VkCommandBuffer>(&o.game), src); };
    CHECK(!copy());
    src.photo = old;
    CHECK(!copy());
    src.photo = id;
    // The first command was queued while ready. The area then went away and a
    // second run qualified within the same request. Only that run can be copied.
    CHECK(!rt::photo_pass(id, 42, 26, false));
    CHECK(!copy());
    equipped();
    CHECK(!pass(27));
    host::ms += 400;
    for (int n = 28; n < 50; ++n) CHECK(!pass(n));
    CHECK(pass(50));
    CHECK(!copy() && o.game.run.empty() && photo().state == KILN_PHOTO_SETTLING);
    src.frame = 49;
    CHECK(!copy()); // in this run, but before both settling conditions held
    src.frame = 51;
    CHECK(!copy()); // no such pass yet
    src.frame = 50;
    CHECK(pass(51)); // a delayed executor is fine within one continuous run
    CHECK(copy() == 1 && !copy() && photo().state == KILN_PHOTO_RECORDED);
    CHECK(!info(other).captures);
    o.frame({}, false);
    CHECK(photo().state == KILN_PHOTO_RECORDED);
    CHECK(pixels(kRed) && holds(t).content == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
    o.frame();
    CHECK(photo().state == KILN_PHOTO_READY && photo().frame == 50 && photo().frames == 25);
    CHECK(!p::links && !p::active() && o.look(t) == gpu::world_color);
    o.frames(2);
    CHECK(pixels(gpu::world_color) && holds(t).content == KILN_RENDER_TEXTURE_CONTENT_WORLD);
    CHECK(info(other).captures == 1 && info(t).captures == 1);
    id = photo(&req).generation;
    auto at = host::ms.load();
    CHECK(ask(other) == KILN_OK);
    o.frames(2);
    CHECK(info(other).captures == 1);
    equipped();
    CHECK(!pass(1));
    host::ms += 501;
    equipped();
    CHECK(!pass(2) && photo().frames == 1);
    CHECK(!rt::photo_pass(id, 42, 3, false) && !photo().frames);
    host::ms = at + 2999;
    rt::expire_photo(id);
    CHECK(p::active() && p::delay == 1);
    ++host::ms;
    rt::expire_photo(id);
    CHECK(photo().state == KILN_PHOTO_TIMEOUT && !p::active() && !p::links);
    CHECK(o.look(t) == gpu::world_color && info(other).captures == 2);
    id = photo(&req).generation;
    gpu::fail_memory = 1;
    o.frame();
    CHECK(!gpu::fail_memory && photo().state == KILN_PHOTO_UNAVAILABLE && !p::active());
    CHECK(o.look(t) == gpu::world_color && info(t).captures == 1);
    id = photo(&req).generation;
    o.frame();
    equipped();
    CHECK(!pass(1));
    host::ms += 400;
    for (int n = 2; n <= 23; ++n) CHECK(!pass(n));
    CHECK(pass(24));
    src.photo = id;
    src.frame = 24;
    const auto shown = std::exchange(gpu::world_color, kBlue);
    CHECK(copy() == 1);
    CHECK(photo(&stop).state == KILN_PHOTO_CANCELLED && !p::active());
    o.frames(3);
    CHECK(shown != kBlue && o.look(t) == shown && pixels(shown) && info(t).captures == 1);
    gpu::world_color = shown;
    id = photo(&req).generation;
    rt::world_no_source("lost source", id);
    CHECK(photo().state == KILN_PHOTO_NO_SOURCE && !p::active());
    id = photo(&req).generation;
    CHECK(!rt::photo_pass(id, 43, 1) && !p::active());
    KilnCameraPhotoRequest request{};
    request.size = sizeof request;
    request.capture = req;
    request.lease = 8; request.revision = 9; request.session = 42; request.player = 7;
    auto reading = [&](const KilnCameraPhotoRequest* r = nullptr) {
        KilnCameraPhoto out{};
        out.size = sizeof out;
        CHECK(rt::camera_photo(kMod, t, r, &out) == KILN_OK);
        return out;
    };
    CHECK(!reading().progress.generation && !witness::probes && !p::links && !p::delay);
    CHECK(reading(&request).progress.state == KILN_PHOTO_UNAVAILABLE && !p::links && !p::delay);
    witness::client.header.size = sizeof(KilnClientApi);
    witness::client.state = [](KilnClientState* state) -> KilnResult {
        state->client_session = 42; state->local_player = witness::player; state->generation = 1;
        return KILN_OK;
    };
    const auto service = api::table.service;
    api::table.service = [](KilnStr n, uint32_t) -> const void* {
        std::string name(n.ptr, n.len);
        if (name == KILN_CLIENT_SERVICE) return &witness::client;
        if (name == kphoto::service) return &witness::api;
        return nullptr;
    };
    auto cancel_request = request;
    cancel_request.capture.flags = KILN_RENDER_CAPTURE_STOP;
    --request.revision;
    CHECK(reading(&request).reason == KILN_CAMERA_PHOTO_REVISION && !p::links && !p::delay);
    ++request.revision;
    p::fail = true;
    CHECK(reading(&request).progress.state == KILN_PHOTO_UNAVAILABLE && !witness::id && !p::links);
    p::fail = false;
    KilnCameraPhoto short_output{};
    CHECK(rt::camera_photo(kMod, t, &request, &short_output) == KILN_ERR_INVALID_ARGUMENT);
    short_output.size = sizeof short_output;
    CHECK(rt::camera_photo(kOther, t, &request, &short_output) == KILN_ERR_NOT_FOUND);
    const auto walked = p::walks;
    uint64_t recording = 200;
    float aspect = 1280.f / 720;  // the camera's projection
    auto begin = [&] {
        auto now = reading(&request);
        id = now.progress.generation;
        CHECK(id && now.progress.state == KILN_PHOTO_SETTLING && p::active() == id && p::hiding == bool(request.hide_local) && p::delay);
        o.frame();
    };
    auto expose = [&](bool early = false, bool fail = false) {
        for (unsigned i = 0; i != 25; ++i) {
            if (i == 23) host::ms += 399;
            if (i == 24) ++host::ms;
            if (request.hide_local) {
                CHECK(p::workers.observe(id, false, host::ms));
                CHECK(p::workers.observe(id, true, host::ms));
            }
            p::Visit visit{};
            visit.id = visit.frame.photo = id;
            visit.frame.client = 13; visit.frame.device = 14; visit.frame.graph = 12; visit.frame.epoch = 3;
            visit.frame.session = 42; visit.frame.area_ready = true; visit.frame.number = ++recording;
            visit.draw.view.position[0] = INT64_C(3) << 32;
            visit.draw.view.rotation[3] = 1;
            visit.draw.view.fov = 1; visit.draw.view.near_plane = .25f; visit.draw.view.far_plane = 100;
            CHECK(p::sink->enter(visit));
            visit.draw.aspect = aspect;
            visit.frame.photo_passes = 1;
            visit.projected = visit.inside = true;
            src = o.world_source(); src.frame = recording; src.photo = id;
            CHECK(rt::camera_source(visit, src) == (i == 24));
            if (i == 24) {
                ++src.nonce; CHECK(!copy()); --src.nonce;
                ++src.render_w; CHECK(!copy()); --src.render_w;
                if (early) CHECK(copy() == 1 && !copy());
            }
            visit.inside = false;
            visit.returned = true;
            p::sink->returned(visit);
            if (i == 24 && fail) witness::verdict = false;
            p::sink->ready(id, 13);
            witness::verdict = true;
            if (i == 23) CHECK(reading().progress.frames == 24 && reading().progress.ready_ms == 399);
        }
    };
    begin();
    expose();
    CHECK(!reading().picture.frame && copy() == 1 && !p::active());
    o.frame({}, false);
    CHECK(!reading().picture.frame && pixels(shown));
    kui::gpu_frames::submitted = recording - 1;
    o.frame();
    CHECK(!reading().picture.frame && pixels(shown));
    kui::gpu_frames::submitted = recording;
    o.frames(3);
    auto good = reading();
    CHECK(good.progress.state == KILN_PHOTO_READY && good.picture.frame == witness::frame &&
          good.picture.frame != recording && good.picture.lease == 8 && good.picture.revision == 9 &&
          good.picture.position[0] == 3 && !good.picture.hide_local && pixels(shown) && !witness::id && !p::links);
    kui::gpu_frames::submitted = 9999;
    gpu::world_color = kBlue;
    for (int failure = 0; failure < 5; ++failure) {
        begin();
        cancel_request.generation = good.progress.generation;
        CHECK(reading(&cancel_request).progress.state == KILN_PHOTO_SETTLING);
        expose(true, failure == 0);
        if (failure == 1) witness::lost = true;
        if (failure == 2) {
            kui::gpu_frames::submitted = recording - 1;
            cancel_request.generation = id;
            CHECK(reading(&cancel_request).progress.state == KILN_PHOTO_CANCELLED);
            o.frames(3);
            auto waits = [&] {
                return std::any_of(g_retired.begin(), g_retired.end(), [&](const Gpu* g) {
                    return g->photo == id && g->writing >= 0 && !g->copy_guard;
                });
            };
            CHECK(waits());
            // The clock cannot answer for that graph any more: after 120 overlay frames in a row the copy counts as
            // done. An answer in between starts the count again.
            kui::gpu_frames::answers = false;
            o.frames(119);
            CHECK(waits());
            kui::gpu_frames::answers = true;
            o.frame();
            kui::gpu_frames::answers = false;
            o.frames(119);
            CHECK(waits());
            o.frame();
            CHECK(!waits());
            kui::gpu_frames::answers = true;
            kui::gpu_frames::submitted = 9999;
        }
        if (failure == 3) ++witness::player;
        if (failure == 4) witness::refuse_image = true;
        o.frames(3);
        witness::lost = false; witness::player = 7;
        auto retained = reading();
        CHECK(retained.reason && retained.progress.state != KILN_PHOTO_READY && !p::links && !witness::id);
        CHECK(retained.picture.frame == good.picture.frame && pixels(shown) && o.look(t) == shown);
    }
    // The camera's lock is taken at every look, up to the publication: no refusal, the picture comes once it is free.
    begin();
    witness::busy = true;
    expose(true);
    o.frames(3);
    CHECK(reading().progress.state == KILN_PHOTO_RECORDED && !reading().reason && pixels(shown) && witness::id == id);
    witness::busy = false;
    o.frames(3);
    CHECK(reading().progress.state == KILN_PHOTO_READY && reading().picture.frame == witness::frame && pixels(kBlue));
    // A scaled render size is rounded to whole pixels. Another shape is another picture.
    CHECK(p::same_shape(16.f / 9, 1707, 960) && p::same_shape(16.f / 9, 1485, 835) && p::same_shape(21.5f / 9, 2293, 960));
    CHECK(!p::same_shape(16.f / 9, 1440, 1080) && !p::same_shape(16.f / 9, 1920, 1200) && !p::same_shape(16.f / 9, 1920, 0));
    // The same through camera_source: a 16:9 camera over a world rendered at 1707 x 960 gets its picture.
    o.render_w = 1707, o.render_h = 960;
    aspect = 16.f / 9;
    begin();
    expose(true);
    o.frames(3);
    CHECK(reading().progress.state == KILN_PHOTO_READY && reading().picture.frame == witness::frame && pixels(kBlue));
    o.render_w = 1280, o.render_h = 720;
    aspect = 1280.f / 720;
    begin();
    witness::id = 0; witness::stop(id);
    CHECK(!p::active() && p::delay == 1);
    rt::expire_photo(id);
    CHECK(!p::links && reading().reason == KILN_CAMERA_PHOTO_REVISION && p::walks == walked);
    begin();
    expose(true);
    o.frames(3);
    CHECK(reading().picture.frame == witness::frame && pixels(kBlue));
    begin();
    auto missing = p::delay;
    host::ms += missing;
    rt::expire_photo(id);
    CHECK(reading().reason == KILN_CAMERA_PHOTO_TIMEOUT && std::strstr(reading().detail, "primary view"));
    CHECK(reading().picture.frame == witness::frame && pixels(kBlue));
    CHECK(set(t, 8, 8, kRed, kKeep) == KILN_OK);
    CHECK(reading().picture.frame == witness::frame);
    o.frames(3);
    CHECK(!reading().picture.frame && pixels(kRed));
    begin();
    expose(true);
    o.frames(3);
    CHECK(reading().picture.frame == witness::frame && pixels(kBlue));
    CHECK(ask(t, KILN_RENDER_CAPTURE_WORLD) == KILN_OK);
    CHECK(reading().picture.frame == witness::frame);
    o.frames(3);
    CHECK(!reading().picture.frame);
    request.hide_local = 1;
    begin();
    expose(true);
    CHECK(!p::active() && p::links);
    o.frames(3);
    auto landscape = reading();
    CHECK(landscape.progress.state == KILN_PHOTO_READY && landscape.picture.hide_local &&
          landscape.progress.body && landscape.progress.equipment && p::walks == walked);
    request.hide_local = 0;
    begin();
    CHECK(!reading().progress.frames && reading().picture.frame == landscape.picture.frame);
    expose();
    CHECK(copy() == 1);
    o.frames(3);
    auto portrait = reading();
    CHECK(portrait.progress.state == KILN_PHOTO_READY && !portrait.picture.hide_local &&
          !portrait.progress.body && !portrait.progress.equipment && !portrait.progress.unequipped && p::walks == walked);
    gpu::world_color = shown;
    api::table.service = service;
    id = photo(&req).generation;
    CHECK(id && rt::release(t) == KILN_OK && !p::active() && !p::links);
    CHECK(rt::texture_photo(kOther, other, &req, &s) == KILN_OK && p::active());
    rt::world_source(true, false, "tap lost");
    CHECK(!p::active() && !p::links);
    g_backend.world = true;
    auto retire = make(8, 8, 1234);
    CHECK(rt::texture_photo(1234, retire, &req, &s) == KILN_OK && p::active());
    api::retiring(1234, nullptr);
    CHECK(!p::active() && !p::links);
    CHECK(rt::texture_photo(kOther, other, &req, &s) == KILN_OK && p::active());
    KilnWorldEvent event{};
    event.kind = KILN_WORLD_CLIENT;
    event.session = 42;
    event.event = KILN_WORLD_STARTED;
    world_event(&event, nullptr);
    CHECK(p::active());
    event.event = KILN_WORLD_STOPPING;
    world_event(&event, nullptr);
    CHECK(!p::active() && !p::links);
    auto next = make(8, 8);
    CHECK(rt::texture_photo(kMod, next, &req, &s) == KILN_OK && p::active());
    o.device_goes();
    CHECK(!p::active() && !p::links);
    o.close();
    kui::g_api = nullptr;
    g_backend.world = false;
}

// World captures beside a mod's own pixels.
static void world_captures() {
    Overlay o;
    g_backend.world = true;
    const KilnHandle t = make(16, 16);
    CHECK(set(t, 16, 16, kGlass, kMips) == KILN_OK);
    o.frames(2);
    CHECK(o.look(t) == kGlass);
    // the pixels show until the world's picture is in, across a new swapchain too
    CHECK(ask(t, KILN_RENDER_CAPTURE_WORLD) == KILN_OK);
    o.frame({t});  // its images are made; the game has not drawn yet
    CHECK(o.seen[0] == kGlass);
    host::reg.drop_all("a new swapchain");
    for (int i = 0; i < 4; ++i) CHECK(o.look(t) != kNothing);
    CHECK(o.look(t) == gpu::world_color && o.alpha[0] == VK_COMPONENT_SWIZZLE_ONE);
    CHECK(holds(t).content == KILN_RENDER_TEXTURE_CONTENT_WORLD && holds(t).mip_levels == 1);
    // Only a complete, readable pre-HUD capture of this area can light a picture.
    rt::SurfaceMeter meter{};
    float clip[4][4] = {{-1,-1,1,1}, {1,-1,1,1}, {-1,1,1,1}, {1,1,1,1}};
    auto sample = [&] { rt::surface_light(t, host::presents, clip, meter); };
    sample();
    CHECK(meter.brightness == -1);
    const auto prev = gpu::world_color;
    gpu::world_color = 0xff808080;
    CHECK(ask(t, KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_READBACK) == KILN_OK);
    for (int i = 0; i < 8 && !meter.frame; ++i) o.frame({t}, true, sample);
    CHECK(meter.frame && meter.brightness == -1);
    for (auto& p : clip) p[0] += 4;  // still sample where the picture was at capture
    for (int i = 0; i < 8; ++i) o.frame({t}, true, sample);
    CHECK(meter.brightness == 128);
    gpu::world_color = prev;
    // and back, always with a picture
    CHECK(set(t, 16, 16, kRed) == KILN_OK);
    for (int i = 0; i < 3; ++i) CHECK(o.look(t) != kNothing);
    CHECK(o.look(t) == kRed && holds(t).content == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
    sample();
    CHECK(meter.brightness == -1);
    // a set while the world's copy is in flight: the set is the later one
    CHECK(ask(t, KILN_RENDER_CAPTURE_WORLD) == KILN_OK);
    o.frame();
    o.frame({}, true, [&] { CHECK(set(t, 16, 16, kGreen) == KILN_OK); });
    o.frames(5);
    CHECK(o.look(t) == kGreen && holds(t).content == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
    // a world capture that is refused before its first copy: the pixels are the picture still
    CHECK(ask(t, KILN_RENDER_CAPTURE_WORLD) == KILN_OK);
    o.frame();
    rt::world_no_source("no upscaler");
    o.frames(2);
    CHECK(o.look(t) == kGreen && info(t).refusal == KILN_RENDER_TEXTURE_NO_WORLD_SOURCE);
    o.close();
    g_backend.world = false;
}

// More textures than were ever tested: they work, one line a mod says so, and no pool runs out.
static void many_textures() {
    Overlay o;
    g_backend.world = true;
    host::log.clear();
    std::vector<KilnHandle> world, pixels;
    for (int i = 0; i < 100; ++i) {
        world.push_back(make(4, 4, 21));
        CHECK(ask(world.back(), KILN_RENDER_CAPTURE_WORLD) == KILN_OK);
    }
    for (int i = 0; i < 90; ++i) o.frame();
    for (KilnHandle t : world) CHECK(info(t).state == KILN_RENDER_TEXTURE_READY);
    CHECK(host::log_lines("tested") == 1 && host::log_lines("16") == 1);
    for (int i = 0; i < 700; ++i) pixels.push_back(make(4, 4, 22));  // a mod no other test has warned about
    for (uint32_t color : {kRed, kGreen}) {  // the second picture: both of a texture's images exist
        for (KilnHandle t : pixels) CHECK(set(t, 4, 4, color) == KILN_OK);
        for (int i = 0; i < 200; ++i) o.frame();
    }
    CHECK(!host::pool_ran_dry);
    int right = 0;
    o.frame(pixels);
    for (uint32_t c : o.seen) right += c == kGreen;
    CHECK(right == 700);
    CHECK(host::log_lines("tested") == 2);
    rt::clear(21), rt::clear(22);
    o.close();
    g_backend.world = false;
}

// The line that warns names the mod, for captures too.
static void the_warning_names_the_mod() {
    kui::g_api = &api::table;
    host::log.clear();
    Overlay o;
    o.frame();
    for (uint32_t i = 0; i < krtex::kOwnerBytes / (128ull << 20); ++i)
        CHECK(ask(make(4096, 4096, 31), KILN_RENDER_CAPTURE_READBACK) == KILN_OK);
    const KilnHandle a = make(1, 1, 31);
    CHECK(host::log_lines("tested") == 0);
    CHECK(ask(a, KILN_RENDER_CAPTURE_READBACK) == KILN_OK);
    const std::string line = std::to_string(krtex::kOwnerBytes >> 20) + " MiB";
    CHECK(host::log_lines("mod:picture-wall-31") == 1 && host::log_lines(line.c_str()) == 1);
    for (int i = 0; i < 20; ++i) make(4, 4, 32);
    CHECK(host::log_lines("mod:picture-wall-32") == 1 && host::log_lines("16 live textures") == 1);
    rt::clear(31);
    rt::clear(32);
    kui::g_api = nullptr;
    o.close();
}

// A PNG of another size, or one that claims a huge size, is refused before it is unpacked, and says both sizes.
static void png_sizes() {
    Overlay o;
    const KilnHandle t = make(16, 8);
    const auto huge = png(16000, 16000, kRed), good = png(16, 8, kRed);
    host::decoded = 0;
    CHECK(rt::set_png(t, huge.data(), huge.size(), 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(host::decoded == 0);
    CHECK(std::strstr(info(t).detail, "16000x16000") && std::strstr(info(t).detail, "16x8"));
    CHECK(rt::set_png(t, good.data(), 20, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(rt::set_png(t, good.data(), good.size(), 0x100) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(rt::set_png(12345, good.data(), good.size(), 0) == KILN_ERR_NOT_FOUND);
    CHECK(rt::set_png(t, good.data(), good.size(), 0) == KILN_OK);
    o.frames(2);
    CHECK(o.look(t) == kRed);
    o.close();
}

// A game picture that cannot be copied from: captures say so as before, a mod's own pictures work.
static void unreadable_swapchain() {
    Overlay o;
    o.usage = 0;
    const KilnHandle warm = make(4, 4);
    o.frames(2);  // the overlay has seen the swapchain
    const KilnHandle t = make(8, 8);
    CHECK(info(t).state == KILN_RENDER_TEXTURE_WAITING && info(t).reason == KILN_RENDER_TEXTURE_UNREADABLE);
    CHECK(std::strstr(info(t).detail, "cannot be copied from"));
    CHECK(ask(t) == KILN_ERR_UNAVAILABLE && info(t).refusal == KILN_RENDER_TEXTURE_UNREADABLE);
    CHECK(set(t, 8, 8, kRed) == KILN_OK);
    o.frames(2);
    CHECK(o.look(t) == kRed && info(t).reason == KILN_RENDER_TEXTURE_OK && !info(t).detail[0]);
    // the next swapchain can be copied: a texture that waits says so
    const KilnHandle u = make(8, 8);
    o.usage = ~0u;
    o.frames(1);
    CHECK(info(u).reason == KILN_RENDER_TEXTURE_OK && !info(u).detail[0] && ask(u) == KILN_OK);
    CHECK(rt::release(warm) == KILN_OK);
    o.close();
}

// Memory the GPU does not see without a flush.
static void not_coherent() {
    Overlay o;
    gpu::coherent = false;
    const KilnHandle t = make(32, 32);
    CHECK(set(t, 32, 32, kGreen, kMips) == KILN_OK);
    o.frames(2);
    CHECK(o.look(t) == kGreen);
    o.close();
    gpu::coherent = true;
}

// Mods' threads and the present thread at once (ThreadSanitizer runs this too).
static void threads() {
    Overlay o;
    o.behind = 2;
    std::atomic<bool> stop{false};
    std::vector<std::thread> workers;
    for (int w = 0; w < 3; ++w)
        workers.emplace_back([&, w] {
            const KilnOwner owner = 40 + w;
            std::vector<uint8_t> out(32 * 32 * 4);
            for (uint32_t n = 0; !stop; ++n) {
                KilnHandle t = 0;
                rt::create(owner, 32, 32, &t);
                for (uint32_t i = 0; i < 6 && !stop; ++i) {
                    set(t, 32, 32, 0xff000000u | (n * 7 + i), (n + i) % 2 ? kMips | kKeep : kKeep);
                    if (i == 3 && w == 1) ask(t, KILN_RENDER_CAPTURE_READBACK);
                    KilnRenderTextureInfo in{};
                    in.size = sizeof in;
                    rt::info(t, &in);
                    KilnRenderTextureReads r{};
                    r.size = sizeof r;
                    rt::reads(t, &r);
                    size_t bytes = 0;
                    rt::read(t, out.data(), out.size(), &bytes);
                }
                if (n % 3 == 0) rt::clear(owner);
                else rt::release(t);
            }
            rt::clear(owner);
        });
    const KilnHandle mine = make(32, 32);
    for (uint32_t i = 0; i < 400; ++i) {
        if (i % 5 == 0) set(mine, 32, 32, 0xff000000u | i, kMips);
        o.frame({mine});
    }
    stop = true;
    for (auto& w : workers) w.join();
    o.behind = 0;
    CHECK(set(mine, 32, 32, kBlue) == KILN_OK);
    o.frames(6);
    CHECK(o.look(mine) == kBlue);
    o.close();
}

// Kept game pictures and second views on the executor's side: what faces_depth.cpp hands over is copied into the game's
// images first, from the same colour, and only what was copied counts as a picture.
namespace kept {
namespace sp = kui::scene_pictures;
namespace gf = kui::gpu_frames;
constexpr uint64_t kGraph = 0x77;
// A frame of the game up to its passes: the pump.
void next_frame() {
    ++gf::next;
    sp::core.pump(kGraph, gf::next, gf::completed, 4);
}
// One upscaler pass of `view`: its due pictures begun and declared, then Kiln's command run. The number of copies.
uint32_t pass(Overlay& o, uint64_t view = 0, bool with_pictures = true, uint32_t w = 1280, uint32_t h = 720, bool depth = true,
              const std::function<void()>& before_command = {}) {
    auto src = o.world_source();
    src.second = view, src.render_w = w, src.render_h = h;
    rt::PictureWrites writes;
    rt::DuePicture due[kpicture::kWritesAPass];
    const uint32_t n = with_pictures ? rt::due_pictures(view, due) : 0;
    for (uint32_t i = 0; i < n; ++i) {
        kpicture::Description what;
        what.view = view, what.frame = gf::next, what.width = w, what.height = h, what.depth = depth;
        kpicture::Write out;
        if (!sp::core.begin(due[i].texture, kGraph, what, &out)) continue;
        auto& item = writes.items[writes.count++];
        item = {out.serial, out.texture, sp::images.views[out.color.id], out.depth ? sp::images.views[out.depth.id] : VkImageView{},
                out.width, out.height, {0, 0, 1, 1}};
        if (item.depth) writes.depth = gpu::handle<VkImageView>(0xDEF), writes.depth_w = 1920, writes.depth_h = 1080;
    }
    writes.frame = gf::next;
    if (before_command) before_command();
    return rt::record_world(reinterpret_cast<VkCommandBuffer>(&o.game), src, writes);
}
gpu::Image& image_of(VkImageView view) { return gpu::images.at(gpu::views.at(gpu::id(view)).image); }
uint32_t first_pixel(uint64_t ref) {
    const auto found = sp::images.views.find(ref);
    if (found == sp::images.views.end()) return kNothing;
    const auto& px = image_of(found->second).levels[0].px;
    return px.empty() ? kNothing : px[0];
}
void game_images_are_general() {  // what the game's barrier before Kiln's command does
    for (const auto& [ref, view] : sp::images.views) image_of(view).levels[0].layout = VK_IMAGE_LAYOUT_GENERAL;
}
}  // namespace kept

static void failed_kept_pair() {
    using namespace kept;
    Overlay o;
    const bool world = std::exchange(g_backend.world, true);
    const KilnHandle t = make(64, 64);
    CHECK(rt::feed(kMod, t, 5) == KILN_OK);
    o.frame();
    CHECK(sp::core.bind(kMod, t, 64, 64, true));
    next_frame();
    next_frame();
    game_images_are_general();
    o.game = {};
    gpu::fail_set = 2;
    CHECK(pass(o, 5) == 1 && !gpu::fail_set);
    CHECK(o.game.dispatches == 1);  // only the ordinary copy, never half of a kept pair
    o.frames(2);
    gpu::finish();
    gf::completed = gf::next;
    next_frame();
    CHECK(!sp::core.counts().made);
    game_images_are_general();
    o.game = {};
    CHECK(pass(o, 5, true, 1280, 720, true, [] { sp::core.invalidate(); }) == 1);
    CHECK(o.game.dispatches == 1);  // an old command cannot write images after invalidation
    o.frames(2);
    gpu::finish();
    gf::completed = gf::next;
    CHECK(rt::release(t) == KILN_OK);
    sp::core.close(kGraph);
    o.close();
    g_backend.world = world;
}

static void kept_pictures() {
    using namespace kept;
    Overlay o;
    const bool world = std::exchange(g_backend.world, true);
    const KilnHandle t = make(640, 360), plain = make(64, 64);
    CHECK(ask(t, KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_REPEAT, 16) == KILN_OK);
    rt::DuePicture due[kpicture::kWritesAPass];
    CHECK(!rt::due_pictures(0, due));  // its objects come with the next overlay frame
    o.frame();
    host::ms += 20;
    CHECK(rt::due_pictures(0, due) == 1 && due[0].texture == t && due[0].window[2] == 1);
    // Nobody shows it in the game's frame: the ordinary copy alone, no image of the game's.
    const size_t before = gpu::objects();
    next_frame();
    CHECK(pass(o) == 1 && gpu::objects() == before && sp::core.counts().made == 0);
    o.frames(2);
    const auto lease = sp::core.bind(kMod, t, 640, 360, true);
    next_frame();
    next_frame();
    CHECK(sp::images.views.size() == 2 && sp::images.depths == 1);
    game_images_are_general();
    host::ms += 20;
    gpu::world_color = kGreen;
    CHECK(pass(o) == 2);  // the game's image and the overlay's
    o.frame();
    gpu::finish();
    gf::completed = gf::next;
    next_frame();
    kpicture::Shown shown;
    CHECK(sp::core.sample(lease, kGraph, gf::next, &shown, nullptr) && shown.picture.depth && shown.picture.frame == gf::next - 1);
    CHECK(first_pixel(shown.color.id) == kGreen && first_pixel(shown.depth.id) == kGreen);
    CHECK(info(t).captures >= 1);
    // The release comes after the pass was recorded and before the command runs: nothing is written, nothing shown.
    const KilnHandle gone = make(64, 64);
    CHECK(ask(gone, KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_REPEAT, 16) == KILN_OK);
    o.frame();
    const auto short_lease = sp::core.bind(kMod, gone, 64, 64, false);
    next_frame();
    game_images_are_general();
    host::ms += 20;
    pass(o, 0, true, 1280, 720, true, [&] { rt::release(gone); });
    CHECK(!sp::core.sample(short_lease, kGraph, gf::next, &shown, nullptr));
    CHECK(sp::core.counts().entries == 1 && sp::core.counts().dying == 1);
    o.frame();
    gpu::finish();
    gf::completed = gf::next;
    next_frame();
    CHECK(!sp::core.counts().dying);
    // Many frames: the descriptor sets go round, their number does not grow with the frames.
    size_t sets = 0;
    for (int i = 0; i < 200; ++i) {
        host::ms += 20;
        next_frame();
        CHECK(pass(o) >= 1);
        o.frame();
        gf::completed = gf::next - 3;
        if (i == 20) for (const auto& [h, p] : gpu::pools) sets += p.sets.size();
    }
    size_t later = 0;
    for (const auto& [h, p] : gpu::pools) later += p.sets.size();
    CHECK(later == sets);
    // The game lets go of its clock: no copy may reuse a set it cannot date, the overlay's copy goes on.
    gf::answers = false;
    host::ms += 20;
    const auto made = sp::core.counts().made;
    CHECK(pass(o) == 1);
    gf::answers = true;
    gf::completed = gf::next;
    next_frame();
    CHECK(sp::core.counts().made <= made);  // begun, never run: no picture
    o.frames(2);
    CHECK(rt::release(t) == KILN_OK && !sp::core.leased());
    // A single capture waits for the pass that fills the game's image as well, at most half a second.
    CHECK(ask(plain, KILN_RENDER_CAPTURE_WORLD) == KILN_OK);
    o.frame();
    const auto one = sp::core.bind(kMod, plain, 64, 64, false);
    host::ms += 20;
    CHECK(!pass(o, 0, true));
    next_frame();
    game_images_are_general();
    CHECK(pass(o, 0, true) == 2);
    o.frame();
    gpu::finish();
    gf::completed = gf::next;
    next_frame();
    CHECK(sp::core.sample(one, kGraph, gf::next, &shown, nullptr) && shown.picture.width == 64);
    CHECK(ask(plain, KILN_RENDER_CAPTURE_WORLD) == KILN_OK);
    o.game = {};
    CHECK(!pass(o, 0, false));
    host::ms += 501;
    CHECK(pass(o, 0, false) == 1);  // no such pass came: the overlay's copy alone
    o.frames(2);
    // The game closes its graph: its images go, the texture lives on.
    gpu::finish();
    sp::core.close(kGraph);
    CHECK(sp::images.views.empty());
    CHECK(rt::release(plain) == KILN_OK);
    sp::core.pump(kGraph, gf::next, gf::next);
    CHECK(!sp::core.busy());
    o.close();
    g_backend.world = world;
}

static void second_views() {
    using namespace kept;
    Overlay o;
    const bool world = std::exchange(g_backend.world, true);
    const KilnHandle own = make(64, 64), other = make(64, 64);
    const auto want = [&](KilnHandle t) { return o.look(t); };
    CHECK(rt::feed(kOther, other, 5) == KILN_ERR_NOT_FOUND && rt::feed(kMod, other, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(rt::feed(kMod, other, 5) == KILN_OK && rt::fed(5) && rt::view_wanted(5) && !rt::fed(6));
    CHECK(!rt::world_wanted());  // the player's own passes hear nothing of it
    CHECK(ask(own, KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_REPEAT, 16) == KILN_OK && rt::world_wanted());
    o.frame();
    host::ms += 20;
    o.game = {};
    // Both views in one frame, in both orders: each texture takes its own view's colour.
    for (int first = 0; first < 2; ++first) {
        const auto draw = [&](uint64_t view, uint32_t color) {
            gpu::world_color = color;
            CHECK(pass(o, view, false, view ? 320 : 1280, view ? 180 : 720) == 1);
        };
        if (first) draw(5, kBlue), draw(0, kRed);
        else draw(0, kRed), draw(5, kBlue);
        CHECK(!pass(o, 6, false));
        o.frames(2);
        gpu::world_color = kGreen;
        host::ms += 20;
    }
    CHECK(want(other) == kBlue);
    // The view rests for minutes: its texture keeps the picture, waits for nothing and refuses nothing.
    host::ms += 120000;
    o.frames(5);
    CHECK(want(other) == kBlue && info(other).refusal == KILN_RENDER_TEXTURE_OK && rt::fed(5));
    // A drawing without a picture says why; the next one is copied.
    rt::view_no_source(5, "nothing");
    CHECK(std::strstr(info(other).detail, "second view") && rt::fed(5));
    gpu::world_color = kRed;
    CHECK(pass(o, 5, false) == 1);
    o.frames(2);
    CHECK(want(other) == kRed);
    // The newest request wins: a capture, pixels, a stop and the view's own end.
    CHECK(set(other, 64, 64, kGlass) == KILN_OK && !rt::fed(5));
    CHECK(rt::feed(kMod, other, 5) == KILN_OK && ask(other, KILN_RENDER_CAPTURE_STOP) == KILN_OK && !rt::fed(5));
    CHECK(rt::feed(kMod, other, 5) == KILN_OK && ask(other, KILN_RENDER_CAPTURE_WORLD) == KILN_OK && !rt::fed(5));
    CHECK(rt::feed(kMod, other, 5) == KILN_OK);
    rt::unfeed(5);
    CHECK(!rt::fed(5) && !rt::view_wanted(5));
    CHECK(rt::feed(kMod, other, 5) == KILN_OK && rt::release(other) == KILN_OK && !rt::fed(5));
    o.frames(2);
    o.close();
    g_backend.world = world;
}

int main(int argc, char** argv) {
    const std::string only = argc > 1 ? argv[1] : "";
    api::start();
    CHECK(api::retiring);
#define RUN(f) do { if (only.empty() || only == #f) { const int before = failures; f(); if (failures != before) std::printf("  in %s\n", #f); } } while (0)
    RUN(shows);
    RUN(hdr_switch);
    RUN(swaps_with_frames_in_flight);
    RUN(gpu_memory);
    RUN(computer_memory);
    RUN(big_work_outside_the_lock);
    RUN(memory_goes_again);
    RUN(answers_for_the_picture_that_shows);
    RUN(the_later_request_wins);
    RUN(frames_that_never_ran);
    RUN(budget_a_second);
    RUN(a_huge_picture_beside_captures);
    RUN(a_newer_set_keeps_its_place);
    RUN(ends_anywhere);
    RUN(owner_unloads_during_a_set);
    RUN(world_captures);
    RUN(kept_pictures);
    RUN(failed_kept_pair);
    RUN(second_views);
    RUN(photos);
    RUN(many_textures);
    RUN(the_warning_names_the_mod);
    RUN(png_sizes);
    RUN(unreadable_swapchain);
    RUN(not_coherent);
    RUN(threads);
    std::printf("render texture glue (fake driver): %d checks, %d failures\n", checks.load(), failures.load());
    return failures ? 1 : 0;
}
