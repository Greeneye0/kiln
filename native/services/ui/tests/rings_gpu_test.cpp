// SPDX-License-Identifier: MIT
// Rings on the scene (KILN_RENDER_FACES_RINGS, 0.2.0-dev.33.27) on a real Vulkan device, headless: faces.cpp's own pipeline,
// push constants and shaders (rings_gpu_test.sh cuts them out) draw over the depth of a made-up scene (a floor, a slope, a
// wall, a box, the sky), encoded as the game's and at half the overlay's size, as with an upscaler. The scene is known, so
// each pixel's distance to the ring's centre is too: the pixels on the line must be coloured, those off it not.
// Also draws world faces and scene_surface.cpp's two-triangle pictures with their own pipelines and checks the edges.
// With "cost" as the second argument it measures full-screen faces and rings (RINGS_GPU selects the chip).
// Exit 0: passed; 1: failed; 77: no Vulkan device here.
#include "../faces.h"
#include "../scene_surface_core.h"

#include <dlfcn.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <type_traits>
#include <unordered_map>
#include <vector>

#include "../shaders/faces_spv.h"
#include "../shaders/overlay_spv.h"
#include "../shaders/rings_spv.h"
#include "../shaders/scene_spv.h"

namespace kui {
void logf(int, const char* f, ...) {
    va_list a;
    va_start(a, f);
    std::vprintf(f, a);
    va_end(a);
    std::puts("");
}
}  // namespace kui

namespace {
int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL line %d: %s\n", __LINE__, #x); } } while (0)

#define VK_FNS(X)                                                                                                             \
    X(vkGetDeviceQueue) X(vkCreateImage) X(vkGetImageMemoryRequirements) X(vkAllocateMemory) X(vkBindImageMemory)             \
    X(vkCreateImageView) X(vkCreateBuffer) X(vkGetBufferMemoryRequirements) X(vkBindBufferMemory) X(vkMapMemory)              \
    X(vkCreateShaderModule) X(vkCreateDescriptorSetLayout) X(vkCreatePipelineLayout) X(vkCreateGraphicsPipelines)             \
    X(vkCreateDescriptorPool) X(vkAllocateDescriptorSets) X(vkUpdateDescriptorSets) X(vkCreateSampler) X(vkCreateRenderPass)  \
    X(vkCreateFramebuffer) X(vkCreateCommandPool) X(vkAllocateCommandBuffers) X(vkBeginCommandBuffer) X(vkEndCommandBuffer)   \
    X(vkCmdPipelineBarrier) X(vkCmdCopyBufferToImage) X(vkCmdCopyImageToBuffer) X(vkCmdBeginRenderPass) X(vkCmdEndRenderPass) \
    X(vkCmdBindPipeline) X(vkCmdBindDescriptorSets) X(vkCmdPushConstants) X(vkCmdBindVertexBuffers) X(vkCmdDraw)              \
    X(vkCmdSetViewport) X(vkCmdSetScissor) X(vkQueueSubmit) X(vkQueueWaitIdle) X(vkResetCommandBuffer) X(vkDestroyDevice)
struct Fns {
#define F(n) PFN_##n n = nullptr;
    VK_FNS(F)
#undef F
};

struct Retired {
    VkPipeline pipeline = VK_NULL_HANDLE;
    uint64_t after = 0;
};
struct Gpu {  // the members of faces.cpp's Gpu that the cut-out code uses
    VkDevice device = VK_NULL_HANDLE;
    Fns fn;
    VkPipelineLayout draw_pl = VK_NULL_HANDLE;
    VkShaderModule vert = VK_NULL_HANDLE, frag = VK_NULL_HANDLE, frag_hdr = VK_NULL_HANDLE;
    VkShaderModule ring_vert = VK_NULL_HANDLE, ring_frag = VK_NULL_HANDLE, ring_frag_hdr = VK_NULL_HANDLE;
    uint32_t ring_fails = 0;
    uint64_t ring_next = 0;
    std::vector<std::pair<std::pair<VkRenderPass, uint32_t>, VkPipeline>> pipes;
    std::vector<Retired> retired;
};
VkShaderModule make_module(Gpu* g, const uint32_t* code, size_t bytes) {
    VkShaderModuleCreateInfo ci{VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO};
    ci.codeSize = bytes;
    ci.pCode = code;
    VkShaderModule m = VK_NULL_HANDLE;
    return g->fn.vkCreateShaderModule(g->device, &ci, nullptr, &m) == VK_SUCCESS ? m : VK_NULL_HANDLE;
}
#include "rings_under_test.inc"
namespace surface {
#include "surface_under_test.inc"
}

// ---- the scene (camera at `eye`, world metres, y up) ----
struct V3 { double x, y, z; };
V3 operator+(V3 a, V3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
V3 operator-(V3 a, V3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
V3 operator*(V3 a, double k) { return {a.x * k, a.y * k, a.z * k}; }
double dot(V3 a, V3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
double length(V3 a) { return std::sqrt(dot(a, a)); }

// Grass on the floor: blades of up to 0.35 m on 4 cm of ground each, about every third; `t` where the ray meets the floor.
double grass(V3 o, V3 d, double t) {
    const double from = std::max(0.1, t - 0.35 / std::max(1e-3, -d.y)), step = 0.02 / length(d);
    for (double k = from; k < t; k += step) {
        const V3 p = o + d * k;
        uint32_t h = static_cast<uint32_t>(static_cast<int>(std::floor(p.x * 25)) * 73856093) ^ static_cast<uint32_t>(static_cast<int>(std::floor(p.z * 25)) * 19349663);
        h = (h ^ (h >> 13)) * 0x5bd1e995u;
        h ^= h >> 15;
        if (h % 3 == 0 && p.y < 0.1 + 0.25 * ((h >> 8) & 255) / 255.0) return k;
    }
    return t;
}
bool g_grass = false;

// How far along the ray the scene is (1e30: the sky).
double hit(V3 o, V3 d) {
    double best = 1e30;
    const auto plane = [&](V3 p, V3 n, auto inside) {
        const double k = dot(d, n);
        if (std::fabs(k) < 1e-12) return;
        const double t = dot(p - o, n) / k;
        if (t > 1e-6 && t < best && inside(o + d * t)) best = t;
    };
    plane({0, 0, 0}, {0, 1, 0}, [](V3 p) { return p.z < 14 && p.x < 4; });                                    // the floor
    if (g_grass && best < 1e29) best = grass(o, d, best);
    plane({4, 0, 0}, {-0.6, 0.8, 0}, [](V3 p) { return p.x >= 4 && p.z < 14; });                              // a slope to the right
    plane({0, 0, 14}, {0, 0, -1}, [](V3 p) { return p.y < 5; });                                              // a wall behind
    for (int s : {-1, 1}) {                                                                                   // a box on the floor
        plane({-4.0 + s, 0, 0}, {double(s), 0, 0}, [](V3 p) { return p.y >= 0 && p.y <= 1.5 && std::fabs(p.z - 9) <= 1; });
        plane({0, 0, 9.0 + s}, {0, 0, double(s)}, [](V3 p) { return p.y >= 0 && p.y <= 1.5 && std::fabs(p.x + 4) <= 1; });
    }
    plane({0, 1.5, 0}, {0, 1, 0}, [](V3 p) { return std::fabs(p.x + 4) <= 1 && std::fabs(p.z - 9) <= 1; });
    return best;
}

constexpr uint32_t W = 1280, H = 720;
constexpr float kNear = 0.05f, kFar = 6000.0f;

struct Case {
    const char* name;
    krender::Camera cam;
    double origin[3];
    KilnRenderRing ring;
    uint32_t dw, dh;  // the depth's size
    // Seen, Grass: too rough to measure per pixel, only that something is drawn; Inside: no line in view, the fill
    // everywhere; Nothing: no pixel
    enum { Measured, Seen, Grass, Inside, Nothing } kind = Measured;
};
krender::Camera look(V3 eye, double yaw, double pitch) {  // degrees; pitch > 0 looks down
    const double y = yaw * M_PI / 360, p = pitch * M_PI / 360;
    // yaw about y, then pitch about x (left-handed, z forward)
    krender::Camera c{};
    c.pos[0] = eye.x, c.pos[1] = eye.y, c.pos[2] = eye.z;
    c.rot[0] = static_cast<float>(std::cos(y) * std::sin(p));
    c.rot[1] = static_cast<float>(std::sin(y) * std::cos(p));
    c.rot[2] = static_cast<float>(-std::sin(y) * std::sin(p));
    c.rot[3] = static_cast<float>(std::cos(y) * std::cos(p));
    c.fov_y = krender::fov_radians(60.0f);
    c.near_plane = 0.1f;
    return c;
}
V3 ray(const krender::Camera& c, double nx, double ny) {  // the pixel's ray with a camera-space depth of 1
    const double t = std::tan(c.fov_y * 0.5), aspect = double(W) / H;
    const double v[3] = {nx * t * aspect, -ny * t, 1};
    double w[3];
    krender::quat_rotate(c.rot, v, w);
    return {w[0], w[1], w[2]};
}
KilnRenderRing ring(float x, float y, float z, float r, float width = 3, float fill = 0) {
    KilnRenderRing k{};
    k.center[0] = x, k.center[1] = y, k.center[2] = z;
    k.radius = r, k.width = width, k.fill = fill;
    k.rgba = 0xFFFFFFFFu;
    return k;
}

void write_ppm(const std::string& path, const std::vector<uint8_t>& rgb) {
    if (FILE* f = std::fopen(path.c_str(), "wb")) {
        std::fprintf(f, "P6\n%u %u\n255\n", W, H);
        std::fwrite(rgb.data(), 1, rgb.size(), f);
        std::fclose(f);
    }
}
}  // namespace

int main(int argc, char** argv) {
    const std::string pictures = argc > 1 ? argv[1] : "";
    void* lib = dlopen("libvulkan.so.1", RTLD_NOW);
    const auto gipa = lib ? reinterpret_cast<PFN_vkGetInstanceProcAddr>(dlsym(lib, "vkGetInstanceProcAddr")) : nullptr;
    if (!gipa) return std::puts("rings_gpu: no Vulkan loader here: skipped"), 77;
    const auto create_instance = reinterpret_cast<PFN_vkCreateInstance>(gipa(nullptr, "vkCreateInstance"));
    VkApplicationInfo app{VK_STRUCTURE_TYPE_APPLICATION_INFO};
    app.apiVersion = VK_API_VERSION_1_1;
    VkInstanceCreateInfo ici{VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    ici.pApplicationInfo = &app;
    VkInstance inst = VK_NULL_HANDLE;
    if (!create_instance || create_instance(&ici, nullptr, &inst) != VK_SUCCESS) return std::puts("rings_gpu: no Vulkan here: skipped"), 77;
#define I(n) const auto n = reinterpret_cast<PFN_##n>(gipa(inst, #n))
    I(vkEnumeratePhysicalDevices); I(vkGetPhysicalDeviceProperties); I(vkGetPhysicalDeviceMemoryProperties); I(vkCreateDevice);
    I(vkGetDeviceProcAddr); I(vkGetPhysicalDeviceQueueFamilyProperties);
    uint32_t n = 0;
    vkEnumeratePhysicalDevices(inst, &n, nullptr);
    std::vector<VkPhysicalDevice> phys(n);
    if (!n || vkEnumeratePhysicalDevices(inst, &n, phys.data()) != VK_SUCCESS) return std::puts("rings_gpu: no graphics chip here: skipped"), 77;
    VkPhysicalDeviceMemoryProperties mem{};
    const char* which = std::getenv("RINGS_GPU");
    const VkPhysicalDevice chip = phys[std::min<size_t>(which ? std::strtoul(which, nullptr, 10) : 0, phys.size() - 1)];
    vkGetPhysicalDeviceMemoryProperties(chip, &mem);
    VkPhysicalDeviceProperties props{};
    vkGetPhysicalDeviceProperties(chip, &props);
    vkGetPhysicalDeviceQueueFamilyProperties(chip, &n, nullptr);
    std::vector<VkQueueFamilyProperties> fams(n);
    vkGetPhysicalDeviceQueueFamilyProperties(chip, &n, fams.data());
    uint32_t family = 0;
    while (family < n && !(fams[family].queueFlags & VK_QUEUE_GRAPHICS_BIT)) ++family;
    if (family == n) return std::puts("rings_gpu: no graphics queue: skipped"), 77;
    std::printf("rings_gpu: on %s (%zu chips here)\n", props.deviceName, phys.size());

    Gpu g;
    const float prio = 1;
    VkDeviceQueueCreateInfo qi{VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO};
    qi.queueFamilyIndex = family, qi.queueCount = 1, qi.pQueuePriorities = &prio;
    VkDeviceCreateInfo dci{VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO};
    dci.queueCreateInfoCount = 1, dci.pQueueCreateInfos = &qi;
    if (vkCreateDevice(chip, &dci, nullptr, &g.device) != VK_SUCCESS) return std::puts("rings_gpu: no device: skipped"), 77;
#define L(n) g.fn.n = reinterpret_cast<PFN_##n>(vkGetDeviceProcAddr(g.device, #n));
    VK_FNS(L)
    auto& f = g.fn;
    VkQueue queue;
    f.vkGetDeviceQueue(g.device, family, 0, &queue);
    const auto type_of = [&](uint32_t bits, VkMemoryPropertyFlags want) {
        for (uint32_t i = 0; i < mem.memoryTypeCount; ++i)
            if ((bits & (1u << i)) && (mem.memoryTypes[i].propertyFlags & want) == want) return i;
        return UINT32_MAX;
    };
    const auto image = [&](uint32_t w, uint32_t h, VkFormat fmt, VkImageUsageFlags usage, VkImageView* view) {
        VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
        ci.imageType = VK_IMAGE_TYPE_2D, ci.format = fmt, ci.extent = {w, h, 1}, ci.mipLevels = ci.arrayLayers = 1;
        ci.samples = VK_SAMPLE_COUNT_1_BIT, ci.usage = usage;
        VkImage im = VK_NULL_HANDLE;
        CHECK(f.vkCreateImage(g.device, &ci, nullptr, &im) == VK_SUCCESS);
        VkMemoryRequirements r{};
        f.vkGetImageMemoryRequirements(g.device, im, &r);
        VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        ai.allocationSize = r.size, ai.memoryTypeIndex = type_of(r.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        VkDeviceMemory m = VK_NULL_HANDLE;
        CHECK(f.vkAllocateMemory(g.device, &ai, nullptr, &m) == VK_SUCCESS && f.vkBindImageMemory(g.device, im, m, 0) == VK_SUCCESS);
        VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vi.image = im, vi.viewType = VK_IMAGE_VIEW_TYPE_2D, vi.format = fmt, vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        CHECK(f.vkCreateImageView(g.device, &vi, nullptr, view) == VK_SUCCESS);
        return im;
    };
    const auto buffer = [&](VkDeviceSize size, VkBufferUsageFlags usage, void** map) {
        VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
        bi.size = size, bi.usage = usage;
        VkBuffer b = VK_NULL_HANDLE;
        CHECK(f.vkCreateBuffer(g.device, &bi, nullptr, &b) == VK_SUCCESS);
        VkMemoryRequirements r{};
        f.vkGetBufferMemoryRequirements(g.device, b, &r);
        VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        ai.allocationSize = r.size;
        ai.memoryTypeIndex = type_of(r.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
        VkDeviceMemory m = VK_NULL_HANDLE;
        CHECK(f.vkAllocateMemory(g.device, &ai, nullptr, &m) == VK_SUCCESS && f.vkBindBufferMemory(g.device, b, m, 0) == VK_SUCCESS &&
              f.vkMapMemory(g.device, m, 0, VK_WHOLE_SIZE, 0, map) == VK_SUCCESS);
        return b;
    };

    // the overlay's pass and the faces' layout, as faces.cpp makes them
    VkAttachmentDescription ad{};
    ad.format = VK_FORMAT_R8G8B8A8_UNORM, ad.samples = VK_SAMPLE_COUNT_1_BIT, ad.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
    ad.finalLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    const VkAttachmentReference ref{0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sp{};
    sp.colorAttachmentCount = 1, sp.pColorAttachments = &ref;
    VkRenderPassCreateInfo rpi{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO};
    rpi.attachmentCount = 1, rpi.pAttachments = &ad, rpi.subpassCount = 1, rpi.pSubpasses = &sp;
    // Make the attachment writes and final layout transition visible to the readback copy.
    const VkSubpassDependency readback{0, VK_SUBPASS_EXTERNAL, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                       VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT, VK_ACCESS_TRANSFER_READ_BIT};
    rpi.dependencyCount = 1, rpi.pDependencies = &readback;
    VkRenderPass pass = VK_NULL_HANDLE;
    CHECK(f.vkCreateRenderPass(g.device, &rpi, nullptr, &pass) == VK_SUCCESS);
    VkSamplerCreateInfo smpci{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    smpci.magFilter = smpci.minFilter = VK_FILTER_NEAREST;
    smpci.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
    smpci.addressModeU = smpci.addressModeV = smpci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    smpci.maxLod = 0.0f;
    VkSampler smp = VK_NULL_HANDLE;
    CHECK(f.vkCreateSampler(g.device, &smpci, nullptr, &smp) == VK_SUCCESS);
    const VkDescriptorSetLayoutBinding sb{0, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, nullptr};
    VkDescriptorSetLayoutCreateInfo dl{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    dl.bindingCount = 1, dl.pBindings = &sb;
    VkDescriptorSetLayout dsl = VK_NULL_HANDLE;
    CHECK(f.vkCreateDescriptorSetLayout(g.device, &dl, nullptr, &dsl) == VK_SUCCESS);
    const VkPushConstantRange pr{VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(Push)};
    VkPipelineLayoutCreateInfo pli{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    pli.setLayoutCount = 1, pli.pSetLayouts = &dsl, pli.pushConstantRangeCount = 1, pli.pPushConstantRanges = &pr;
    CHECK(f.vkCreatePipelineLayout(g.device, &pli, nullptr, &g.draw_pl) == VK_SUCCESS);
    const VkDescriptorPoolSize ps[] = {{VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 64}, {VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1}};
    VkDescriptorPoolCreateInfo dpi{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
    dpi.maxSets = 64, dpi.poolSizeCount = 2, dpi.pPoolSizes = ps;
    VkDescriptorPool dpool = VK_NULL_HANDLE;
    CHECK(f.vkCreateDescriptorPool(g.device, &dpi, nullptr, &dpool) == VK_SUCCESS);
    VkImageView cview = VK_NULL_HANDLE;
    const VkImage color = image(W, H, VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT, &cview);
    VkFramebufferCreateInfo fbi{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
    fbi.renderPass = pass, fbi.attachmentCount = 1, fbi.pAttachments = &cview, fbi.width = W, fbi.height = H, fbi.layers = 1;
    VkFramebuffer fb = VK_NULL_HANDLE;
    CHECK(f.vkCreateFramebuffer(g.device, &fbi, nullptr, &fb) == VK_SUCCESS);
    VkCommandPoolCreateInfo cpi{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    cpi.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT, cpi.queueFamilyIndex = family;
    VkCommandPool cpool = VK_NULL_HANDLE;
    CHECK(f.vkCreateCommandPool(g.device, &cpi, nullptr, &cpool) == VK_SUCCESS);
    VkCommandBufferAllocateInfo cai{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    cai.commandPool = cpool, cai.commandBufferCount = 1;
    VkCommandBuffer cb = VK_NULL_HANDLE;
    CHECK(f.vkAllocateCommandBuffers(g.device, &cai, &cb) == VK_SUCCESS);
    void *depth_map = nullptr, *vertex_map = nullptr, *read_map = nullptr;
    const VkBuffer depth_up = buffer(VkDeviceSize{W} * H * 4, VK_BUFFER_USAGE_TRANSFER_SRC_BIT, &depth_map);
    const VkBuffer vertex = buffer(4096, VK_BUFFER_USAGE_VERTEX_BUFFER_BIT, &vertex_map);
    const VkBuffer read = buffer(VkDeviceSize{W} * H * 4, VK_BUFFER_USAGE_TRANSFER_DST_BIT, &read_map);
    if (failures) return std::puts("rings_gpu: could not set up"), 1;
    for (uint32_t mode : {1u, 2u}) CHECK(ring_pipeline_locked(&g, pass, 1, mode) != VK_NULL_HANDLE);  // the HDR ones make a pipeline too

    const Case cases[] = {
        {"floor", look({0, 3, 0}, 0, 20), {0, 0, 0}, ring(0, 0, 7, 2.5f), W / 2, H / 2},
        {"slope and floor, with a fill", look({1, 4, 0}, 15, 20), {4, 0, 8}, ring(0, 0, 0, 3, 3, 0.25f), W / 2, H / 2},
        {"wall and floor", look({0, 3, 2}, 0, 10), {0, 0, 14}, ring(0, 0.5f, 0, 3), W / 2, H / 2},
        {"over the box", look({-1, 4, 1}, -20, 20), {-4, 1.5, 9}, ring(0.6f, 0, 0, 1.6f), W * 2 / 3, H * 2 / 3},
        {"far, flat to the eye", look({0, 4, -14}, 0, 5), {0, 0, 7}, ring(0, 0, 0, 5), W / 2, H / 2},
        {"from inside the ball", look({0, 2, 6}, 0, 30), {0, 0, 7}, ring(0, 0, 0, 4), W / 2, H / 2},
        {"3 degrees over the ground", look({0, 1.7, -30}, 0, 0), {0, 0, 5}, ring(0, 0, 0, 3.5f), W / 2, H / 2, Case::Seen},
        {"the overlay's own size", look({0, 3, 0}, 0, 20), {0, 0, 0}, ring(0, 0, 7, 2.5f, 1), W, H},
        {"in grass", look({0, 3, 0}, 0, 20), {0, 0, 0}, ring(0, 0, 7, 2.5f), W / 2, H / 2, Case::Grass},
        {"in grass, far", look({0, 6, -14}, 0, 12), {0, 0, 0}, ring(0, 0, 8, 4), W * 2 / 3, H * 2 / 3, Case::Grass},
        {"beside the eye, half behind it", look({0, 3, 0}, 0, 45), {5, 0, -1}, ring(0, 0, 0, 4), W / 2, H / 2},
        {"the eye at the centre", look({0, 3, 0}, 0, 20), {0, 3, 0}, ring(0, 0, 0, 7), W / 2, H / 2},
        {"a ball around everything", look({0, 3, 0}, 0, 20), {0, 0, 0}, ring(0, 0, 0, 500, 3, 0.2f), W / 2, H / 2, Case::Inside},
        {"the largest ball", look({0, 3, 0}, 0, 20), {0, 0, 0}, ring(0, 0, 0, 65536, 256, 1), W / 2, H / 2, Case::Inside},
        {"the smallest ball", look({0, 3, 0}, 0, 20), {0, 3, 0}, ring(0, 0, 0, 1e-30f, 3, 1), W / 2, H / 2, Case::Nothing},
        {"neither line nor fill", look({0, 3, 0}, 0, 20), {0, 0, 0}, ring(0, 0, 7, 2.5f, 0, 0), W / 2, H / 2, Case::Nothing},
        {"a fill without a line", look({1, 4, 0}, 15, 20), {4, 0, 8}, ring(0, 0, 0, 3, 0, 0.5f), W / 2, H / 2, Case::Inside},
        {"behind the eye", look({0, 3, 0}, 0, 0), {0, 0, -6}, ring(0, 0, 0, 3, 3, 1), W / 2, H / 2, Case::Nothing},
    };
    int at = 0;
    for (const Case& c : cases) {
        ++at;
        g_grass = c.kind == Case::Grass;
        // the game's depth: the camera-space distance of each texel's centre, reverse Z
        auto* d = static_cast<float*>(depth_map);
        const V3 eye{c.cam.pos[0], c.cam.pos[1], c.cam.pos[2]};
        for (uint32_t y = 0; y < c.dh; ++y)
            for (uint32_t x = 0; x < c.dw; ++x) {
                const double z = hit(eye, ray(c.cam, 2 * (x + 0.5) / c.dw - 1, 2 * (y + 0.5) / c.dh - 1));
                d[y * c.dw + x] = z > 1e29 ? 0.0f : static_cast<float>((double{kNear} * kFar / z - kNear) / (kFar - kNear));
            }
        VkImageView dview = VK_NULL_HANDLE;
        const VkImage depth = image(c.dw, c.dh, VK_FORMAT_R32_SFLOAT, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, &dview);
        VkDescriptorSetAllocateInfo si{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        si.descriptorPool = dpool, si.descriptorSetCount = 1, si.pSetLayouts = &dsl;
        VkDescriptorSet set = VK_NULL_HANDLE;
        CHECK(f.vkAllocateDescriptorSets(g.device, &si, &set) == VK_SUCCESS);
        const VkDescriptorImageInfo ii{smp, dview, VK_IMAGE_LAYOUT_GENERAL};
        VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
        w.dstSet = set, w.descriptorCount = 1, w.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, w.pImageInfo = &ii;
        f.vkUpdateDescriptorSets(g.device, 1, &w, 0, nullptr);
        std::memcpy(vertex_map, &c.ring, sizeof c.ring);

        // faces.cpp's own push constants and pipeline
        kui::faces::Frame frame;
        frame.extent = {W, H};
        kfaces::Draw draw;
        KilnRenderFaceBatch batch{};
        batch.size = sizeof batch;
        batch.flags = KILN_RENDER_FACES_RINGS;
        std::copy(std::begin(c.origin), std::end(c.origin), batch.origin);
        CHECK(kfaces::read_options(&batch, &draw.opt) == KILN_OK);
        draw.test = true;
        Pick pick;
        pick.ok = true, pick.near_plane = kNear, pick.far_plane = kFar, pick.w = static_cast<float>(c.dw), pick.h = static_cast<float>(c.dh);
        const Push push = push_of(c.cam, frame, draw, pick);
        const VkPipeline pipe = ring_pipeline_locked(&g, pass, 1, 0);
        CHECK(pipe != VK_NULL_HANDLE);
        if (failures) break;

        f.vkResetCommandBuffer(cb, 0);
        VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        f.vkBeginCommandBuffer(cb, &bi);
        VkImageMemoryBarrier ib{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        ib.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT, ib.newLayout = VK_IMAGE_LAYOUT_GENERAL, ib.image = depth;
        ib.srcQueueFamilyIndex = ib.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED, ib.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        f.vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &ib);
        VkBufferImageCopy copy{};
        copy.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, copy.imageExtent = {c.dw, c.dh, 1};
        f.vkCmdCopyBufferToImage(cb, depth_up, depth, VK_IMAGE_LAYOUT_GENERAL, 1, &copy);
        ib.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT, ib.dstAccessMask = VK_ACCESS_SHADER_READ_BIT, ib.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
        f.vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, nullptr, 0, nullptr, 1, &ib);
        const VkClearValue clear{};
        VkRenderPassBeginInfo rb{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
        rb.renderPass = pass, rb.framebuffer = fb, rb.renderArea = {{0, 0}, {W, H}}, rb.clearValueCount = 1, rb.pClearValues = &clear;
        f.vkCmdBeginRenderPass(cb, &rb, VK_SUBPASS_CONTENTS_INLINE);
        const VkViewport vp{0, 0, float(W), float(H), 0, 1};
        const VkRect2D sc{{0, 0}, {W, H}};
        f.vkCmdSetViewport(cb, 0, 1, &vp);
        f.vkCmdSetScissor(cb, 0, 1, &sc);
        f.vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, pipe);
        f.vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, g.draw_pl, 0, 1, &set, 0, nullptr);
        f.vkCmdPushConstants(cb, g.draw_pl, VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof push, &push);
        const VkDeviceSize zero = 0;
        f.vkCmdBindVertexBuffers(cb, 0, 1, &vertex, &zero);
        f.vkCmdDraw(cb, 6, 1, 0, 0);
        f.vkCmdEndRenderPass(cb);
        copy.imageExtent = {W, H, 1};
        f.vkCmdCopyImageToBuffer(cb, color, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, read, 1, &copy);
        f.vkEndCommandBuffer(cb);
        VkSubmitInfo sub{VK_STRUCTURE_TYPE_SUBMIT_INFO};
        sub.commandBufferCount = 1, sub.pCommandBuffers = &cb;
        CHECK(f.vkQueueSubmit(queue, 1, &sub, VK_NULL_HANDLE) == VK_SUCCESS && f.vkQueueWaitIdle(queue) == VK_SUCCESS);

        // Each pixel's true distance to the centre against the line drawn. Two pixels around an edge of the scene (where
        // the depth jumps) are left out: at the render size's resolution the depth does not say which side a pixel is on.
        const V3 centre{c.origin[0] + c.ring.center[0], c.origin[1] + c.ring.center[1], c.origin[2] + c.ring.center[2]};
        std::vector<double> away(size_t{W} * H), far(size_t{W} * H);
        for (uint32_t y = 0; y < H; ++y)
            for (uint32_t x = 0; x < W; ++x) {
                const V3 r = ray(c.cam, 2 * (x + 0.5) / W - 1, 2 * (y + 0.5) / H - 1);
                const double z = far[y * W + x] = hit(eye, r);
                away[y * W + x] = z > 1e29 ? 1e30 : length(eye + r * z - centre);
            }
        const auto* px = static_cast<const uint8_t*>(read_map);
        std::vector<uint8_t> pic(size_t{W} * H * 3);
        int drawn = 0, on = 0, on_missed = 0, off_drawn = 0, in = 0, in_missed = 0, sky_drawn = 0, sky_strong = 0;
        const double half = c.ring.width * 0.5;
        const int border = 2 + static_cast<int>(std::ceil(double(W) / c.dw));
        for (int y = 0; y < int(H); ++y)
            for (int x = 0; x < int(W); ++x) {
                const size_t k = size_t(y) * W + x;
                const int a = px[k * 4 + 3];
                drawn += a > 0;
                // the picture: the distances' bands as the ground, the ring over it
                const uint8_t base = far[k] > 1e29 ? 200 : static_cast<uint8_t>(70 + 50 * (std::fmod(away[k], 1.0) < 0.5) - std::min(40.0, far[k]));
                for (int ch = 0; ch < 3; ++ch) pic[k * 3 + ch] = static_cast<uint8_t>((base * (255 - a) + (ch == 2 ? 90 : 255 - 60 * ch) * a) / 255);
                if (far[k] > 1e29) {
                    sky_drawn += a > 0;
                    sky_strong += a > int(c.ring.fill * 128);
                    continue;
                }
                if (x < border || y < border || x >= int(W) - border || y >= int(H) - border) continue;
                double lo = 1e30, hi = 0;
                for (int dy = -border; dy <= border; ++dy)
                    for (int dx = -border; dx <= border; ++dx) lo = std::min(lo, far[k + dy * int(W) + dx]), hi = std::max(hi, far[k + dy * int(W) + dx]);
                const double gx = (away[k + 1] - away[k - 1]) / 2, gy = (away[k + W] - away[k - W]) / 2, slope = std::hypot(gx, gy);
                const double second = std::fabs(away[k + border] + away[k - border] - 2 * away[k]) + std::fabs(away[k + border * W] + away[k - border * W] - 2 * away[k]);
                if (hi > lo * 1.12 || second > 1.0 * slope) continue;  // an edge or a crease
                const double pixel = far[k] * 2 * std::tan(c.cam.fov_y * 0.5) / H;
                if (slope < 0.4 * pixel) continue;  // the surface only touches the ball
                const double off = std::fabs(away[k] - c.ring.radius) / slope;  // pixels from the line
                if (off < std::max(0.3, half - 0.75)) ++on, on_missed += a < 100;
                else if (off > half + 1.75) {
                    const bool inner = away[k] < c.ring.radius && c.ring.fill > 0;
                    if (inner) ++in, in_missed += std::abs(a - int(c.ring.fill * 255)) > 3;
                    else off_drawn += a > 0;
                }
            }
        std::printf("rings_gpu: %-30s line %5d px (%d missed), off it %d coloured, inside %6d px (%d wrong), sky %d\n", c.name, on, on_missed,
                    off_drawn, in, in_missed, sky_drawn);
        CHECK(c.kind == Case::Nothing ? drawn == 0 : drawn > 200);
        if (c.kind == Case::Inside) CHECK(in > 20000 && in_missed == 0 && off_drawn == 0);
        // the sky's pixels in the 2-render-texel smooth outline band (and strongly painted: at most 1 row)
        const int band_scale = static_cast<int>(std::ceil(2.0 * double(W) / c.dw));
        CHECK(sky_drawn <= (c.kind == Case::Inside ? band_scale * int(W + H) : 20 * band_scale));
        CHECK(sky_strong <= (c.kind == Case::Inside ? int(W + H) : 20));
        if (c.kind == Case::Measured) {
            CHECK(on > 200);
            CHECK(on_missed * 100 <= on);  // at most 1 in 100
            CHECK(off_drawn * 100 <= on);
            CHECK(in_missed * 1000 <= in);
        }
        if (!pictures.empty()) write_ppm(pictures + "/ring" + std::to_string(at) + ".ppm", pic);
    }
    // Jittered edge steadiness and slanted-wall visibility on the real graphics chip (faces.frag + rings.frag).
    if (!failures) {
        g_grass = false;
        g.vert = make_module(&g, kui::faces::kFacesVertSpv, sizeof kui::faces::kFacesVertSpv);
        g.frag = make_module(&g, kui::faces::kFacesFragSpv, sizeof kui::faces::kFacesFragSpv);
        const VkPipeline face_pipe = pipeline_locked(&g, pass, 1, 0, false);
        const VkPipeline ring_pipe = ring_pipeline_locked(&g, pass, 1, 0);
        CHECK(face_pipe != VK_NULL_HANDLE && ring_pipe != VK_NULL_HANDLE);
        const uint32_t jdw = W / 2, jdh = H / 2;
        VkImageView jdview = VK_NULL_HANDLE;
        const VkImage jdepth = image(jdw, jdh, VK_FORMAT_R32_SFLOAT, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, &jdview);
        VkDescriptorSetAllocateInfo jsi{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        jsi.descriptorPool = dpool, jsi.descriptorSetCount = 1, jsi.pSetLayouts = &dsl;
        VkDescriptorSet jset = VK_NULL_HANDLE;
        CHECK(f.vkAllocateDescriptorSets(g.device, &jsi, &jset) == VK_SUCCESS);
        const VkDescriptorImageInfo jii{smp, jdview, VK_IMAGE_LAYOUT_GENERAL};
        VkWriteDescriptorSet jw{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
        jw.dstSet = jset, jw.descriptorCount = 1, jw.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, jw.pImageInfo = &jii;
        f.vkUpdateDescriptorSets(g.device, 1, &jw, 0, nullptr);

        auto halton = [](int i, int base) {
            float fac = 1.0f, r = 0.0f;
            while (i > 0) { fac /= float(base); r += fac * float(i % base); i /= base; }
            return r;
        };
        constexpr int kPhases = 16;
        float jxs[kPhases], jys[kPhases];
        for (int i = 0; i < kPhases; ++i) {
            jxs[i] = halton(i + 1, 2) - 0.5f;
            jys[i] = halton(i + 1, 3) - 0.5f;
        }
        // Use scene_surface.cpp's own sets, pipeline and push layout. Its stand-in doubles as a white picture.
        kui::faces::Frame frame{inst, chip, g.device, gipa, vkGetDeviceProcAddr};
        const char* why = "";
        auto* sg = surface::make_gpu(frame, &why);
        if (!sg) return std::printf("rings_gpu: %s\n", why), 1;
        const VkPipeline scene_pipe = surface::pipeline_locked(sg, pass, 0, 1);
        CHECK(scene_pipe && surface::pipeline_locked(sg, pass, 1, 1) && surface::pipeline_locked(sg, pass, 2, 1));
        // The combined depth set shares a pool with every mip sampler up to a 4096-square picture.
        for (uint32_t levels = 2; levels <= 13; ++levels)
            CHECK(surface::mip_sampler_set(sg, levels) != VK_NULL_HANDLE);
        const VkDescriptorSet mip = surface::mip_sampler_set(sg, 13);
        VkDescriptorSet picture = VK_NULL_HANDLE;
        jsi.pSetLayouts = &sg->tex_dsl;
        CHECK(f.vkAllocateDescriptorSets(g.device, &jsi, &picture) == VK_SUCCESS);
        const VkDescriptorImageInfo white{VK_NULL_HANDLE, sg->dummy_view, VK_IMAGE_LAYOUT_GENERAL};
        jw.dstSet = picture, jw.descriptorType = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, jw.pImageInfo = &white;
        f.vkUpdateDescriptorSets(g.device, 1, &jw, 0, nullptr);
        if (failures) return 1;
        auto draw_and_read = [&](VkPipeline pipe, const auto& push) {
            constexpr bool surface_draw = std::is_same_v<std::decay_t<decltype(push)>, surface::Push>;
            f.vkResetCommandBuffer(cb, 0);
            VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
            f.vkBeginCommandBuffer(cb, &bi);
            VkImageMemoryBarrier ib{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
            ib.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT, ib.newLayout = VK_IMAGE_LAYOUT_GENERAL, ib.image = jdepth;
            ib.srcQueueFamilyIndex = ib.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            ib.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            f.vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &ib);
            VkBufferImageCopy copy{};
            copy.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, copy.imageExtent = {jdw, jdh, 1};
            f.vkCmdCopyBufferToImage(cb, depth_up, jdepth, VK_IMAGE_LAYOUT_GENERAL, 1, &copy);
            ib.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT, ib.dstAccessMask = VK_ACCESS_SHADER_READ_BIT, ib.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
            f.vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, nullptr, 0, nullptr, 1, &ib);
            if constexpr (surface_draw) {
                ib.image = sg->dummy;
                ib.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
                ib.srcAccessMask = 0, ib.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
                f.vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &ib);
                const VkClearColorValue rgba{{1, 1, 1, 1}};
                sg->fn.vkCmdClearColorImage(cb, sg->dummy, VK_IMAGE_LAYOUT_GENERAL, &rgba, 1, &ib.subresourceRange);
                ib.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
                ib.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT, ib.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
                f.vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, nullptr, 0, nullptr, 1, &ib);
            }
            const VkClearValue clear{};
            VkRenderPassBeginInfo rb{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
            rb.renderPass = pass, rb.framebuffer = fb, rb.renderArea = {{0, 0}, {W, H}}, rb.clearValueCount = 1, rb.pClearValues = &clear;
            f.vkCmdBeginRenderPass(cb, &rb, VK_SUBPASS_CONTENTS_INLINE);
            const VkViewport vp{0, 0, float(W), float(H), 0, 1};
            const VkRect2D sc{{0, 0}, {W, H}};
            f.vkCmdSetViewport(cb, 0, 1, &vp);
            f.vkCmdSetScissor(cb, 0, 1, &sc);
            f.vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, pipe);
            if constexpr (surface_draw) {
                const bool tested = (push.flags & 1u) != 0;
                const VkDescriptorSet sets[] = {tested ? jset : sg->dummy_set, picture, tested ? mip : sg->smp_set};
                f.vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, sg->layout, 0, 3, sets, 0, nullptr);
            } else {
                f.vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, g.draw_pl, 0, 1, &jset, 0, nullptr);
                const VkDeviceSize zero = 0;
                f.vkCmdBindVertexBuffers(cb, 0, 1, &vertex, &zero);
            }
            f.vkCmdPushConstants(cb, surface_draw ? sg->layout : g.draw_pl, VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof push, &push);
            f.vkCmdDraw(cb, 6, 1, 0, 0);
            f.vkCmdEndRenderPass(cb);
            copy.imageExtent = {W, H, 1};
            f.vkCmdCopyImageToBuffer(cb, color, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, read, 1, &copy);
            f.vkEndCommandBuffer(cb);
            VkSubmitInfo sub{VK_STRUCTURE_TYPE_SUBMIT_INFO};
            sub.commandBufferCount = 1, sub.pCommandBuffers = &cb;
            CHECK(f.vkQueueSubmit(queue, 1, &sub, VK_NULL_HANDLE) == VK_SUCCESS && f.vkQueueWaitIdle(queue) == VK_SUCCESS);
        };

        // G1. Jittered rotated foreground box (z=4 m) in front of a face on a wall (z=10 m), faces.frag.
        const krender::Camera cam0 = look({0, 0, 0}, 0, 0);
        KilnRenderFace wall_face{};
        wall_face.corner[0] = -8, wall_face.corner[1] = -5, wall_face.corner[2] = 9.9f;
        wall_face.edge_u[0] = 16, wall_face.edge_v[1] = 10;
        wall_face.rgba = 0xFFFFFFFFu;
        std::memcpy(vertex_map, &wall_face, sizeof wall_face);
        const float ca = std::cos(0.45f), sa = std::sin(0.45f);
        const auto in_rot_box = [&](float nx, float ny) {
            const float dx = nx - 0.5f, dy = ny - 0.5f;
            return std::fabs(dx * ca + dy * sa) < 0.16f && std::fabs(-dx * sa + dy * ca) < 0.16f;
        };
        const float d_box = static_cast<float>((double{kNear} * kFar / 4.0 - kNear) / (kFar - kNear));
        const float d_wall = static_cast<float>((double{kNear} * kFar / 10.0 - kNear) / (kFar - kNear));
        auto eval_gpu_faces = [&](float jsign, float* out_worst, double* out_mean, bool* away_ok) {
            const uint32_t rx0 = W / 2 - 220, rx1 = W / 2 + 220, ry0 = H / 2 - 220, ry1 = H / 2 + 220;
            const size_t rw = rx1 - rx0, rh = ry1 - ry0;
            std::vector<std::vector<uint8_t>> alphas(kPhases, std::vector<uint8_t>(rw * rh));
            for (int p = 0; p < kPhases; ++p) {
                auto* dm = static_cast<float*>(depth_map);
                for (uint32_t y = 0; y < jdh; ++y)
                    for (uint32_t x = 0; x < jdw; ++x) {
                        const float nx = (float(x) + 0.5f - jxs[p]) / float(jdw);
                        const float ny = (float(y) + 0.5f - jys[p]) / float(jdh);
                        dm[y * jdw + x] = in_rot_box(nx, ny) ? d_box : d_wall;
                    }
                kui::faces::Frame fr; fr.extent = {W, H};
                kfaces::Draw dr; dr.test = true; dr.opt.depth_bias = 0.02f; dr.opt.depth_bias_rel = 0.001f;
                Pick pk; pk.ok = true; pk.near_plane = kNear; pk.far_plane = kFar; pk.w = float(jdw); pk.h = float(jdh);
                pk.jitter_x = jsign * jxs[p]; pk.jitter_y = jsign * jys[p];
                draw_and_read(face_pipe, push_of(cam0, fr, dr, pk));
                const auto* px = static_cast<const uint8_t*>(read_map);
                for (uint32_t y = ry0; y < ry1; ++y)
                    for (uint32_t x = rx0; x < rx1; ++x)
                        alphas[p][(y - ry0) * rw + (x - rx0)] = px[(size_t(y) * W + x) * 4 + 3];
            }
            float worst = 0.0f; double dsum = 0.0; size_t en = 0; *away_ok = true;
            for (uint32_t y = ry0; y < ry1; ++y)
                for (uint32_t x = rx0; x < rx1; ++x) {
                    const size_t idx = (y - ry0) * rw + (x - rx0);
                    uint8_t lo = 255, hi = 0;
                    for (int p = 0; p < kPhases; ++p) lo = std::min(lo, alphas[p][idx]), hi = std::max(hi, alphas[p][idx]);
                    const float nx = (float(x) + 0.5f) / float(W), ny = (float(y) + 0.5f) / float(H);
                    const float dx = nx - 0.5f, dy = ny - 0.5f;
                    const float sdist = (std::max(std::fabs(dx * ca + dy * sa), std::fabs(-dx * sa + dy * ca)) - 0.16f) * float(jdh);
                    if (sdist < -4.0f) { if (hi != 0) *away_ok = false; }
                    else if (sdist > 4.0f) { if (lo != 255) *away_ok = false; }
                    else if (std::fabs(sdist) <= 2.0f) {
                        worst = std::max(worst, float(hi - lo) / 255.0f);
                        double fd = 0.0;
                        for (int p = 0; p < kPhases; ++p)
                            fd += std::abs(int(alphas[p][idx]) - int(alphas[(p + kPhases - 1) % kPhases][idx])) / 255.0;
                        dsum += fd / kPhases; ++en;
                    }
                }
            *out_worst = worst; *out_mean = en ? dsum / double(en) : 0.0;
        };
        float fw_pos = 0, fw_zero = 0, fw_neg = 0; double fm_pos = 0, fm_zero = 0, fm_neg = 0; bool away_ok = false;
        eval_gpu_faces(+1.0f, &fw_pos, &fm_pos, &away_ok);
        CHECK(away_ok);
        eval_gpu_faces(0.0f, &fw_zero, &fm_zero, &away_ok);
        CHECK(away_ok);
        eval_gpu_faces(-1.0f, &fw_neg, &fm_neg, &away_ok);
        std::printf("rings_gpu: faces edge (+J / 0J / -J): worst %.3f / %.3f / %.3f, mean diff %.4f / %.4f / %.4f\n",
                    fw_pos, fw_zero, fw_neg, fm_pos, fm_zero, fm_neg);
        CHECK(away_ok);
        CHECK(fw_pos <= 0.35f && fm_pos <= 0.055);
        CHECK(fm_pos < fm_zero * 0.65 && fm_neg > fm_zero * 1.40);

        // G2. Picture 2 cm in front of a 78-degree slanted wall on the real GPU: must stay 100% visible (a == 255).
        const double ang = 78.0 * M_PI / 180.0;
        const V3 nrm{std::sin(ang), 0.0, -std::cos(ang)};  // wall normal pointing toward camera/right
        const V3 udir{std::cos(ang), 0.0, std::sin(ang)};  // along wall
        const V3 center{0.0, 0.0, 4.0};
        KilnRenderFace slant_face{};
        const V3 pic_c = center + nrm * 0.02;  // 2 cm in front of the slanted wall along its normal
        const V3 p0 = pic_c - udir * 1.2 - V3{0, 1.0, 0};
        slant_face.corner[0] = float(p0.x), slant_face.corner[1] = float(p0.y), slant_face.corner[2] = float(p0.z);
        slant_face.edge_u[0] = float(udir.x * 2.4), slant_face.edge_u[1] = 0, slant_face.edge_u[2] = float(udir.z * 2.4);
        slant_face.edge_v[0] = 0, slant_face.edge_v[1] = 2.0f, slant_face.edge_v[2] = 0;
        slant_face.rgba = 0xFFFFFFFFu;
        std::memcpy(vertex_map, &slant_face, sizeof slant_face);
        auto* dm = static_cast<float*>(depth_map);
        for (uint32_t y = 0; y < jdh; ++y)
            for (uint32_t x = 0; x < jdw; ++x) {
                const V3 r = ray(cam0, 2.0 * (x + 0.5 - jxs[0]) / jdw - 1.0, 2.0 * (y + 0.5 - jys[0]) / jdh - 1.0);
                const double denom = dot(r, nrm);
                const double t = std::fabs(denom) > 1e-9 ? dot(center, nrm) / denom : 1e30;
                dm[y * jdw + x] = t > 0.1 && t < 1e29 ? static_cast<float>((double{kNear} * kFar / t - kNear) / (kFar - kNear)) : 0.0f;
            }
        kui::faces::Frame fr; fr.extent = {W, H};
        kfaces::Draw dr; dr.test = true; dr.opt.depth_bias = 0.0f; dr.opt.depth_bias_rel = 0.0f;
        Pick pk; pk.ok = true; pk.near_plane = kNear; pk.far_plane = kFar; pk.w = float(jdw); pk.h = float(jdh);
        pk.jitter_x = jxs[0]; pk.jitter_y = jys[0];
        draw_and_read(face_pipe, push_of(cam0, fr, dr, pk));
        const auto* px = static_cast<const uint8_t*>(read_map);
        int slant_full = 0, slant_dim = 0;
        for (uint32_t y = H / 2 - 60; y <= H / 2 + 60; ++y)
            for (uint32_t x = W / 2 - 40; x <= W / 2 + 40; ++x) {
                const uint8_t a = px[(size_t(y) * W + x) * 4 + 3];
                if (a == 255) ++slant_full;
                else if (a > 0) ++slant_dim;
            }
        std::printf("rings_gpu: 78-deg slanted wall 2 cm behind face: full=%d dimmed=%d\n", slant_full, slant_dim);
        CHECK(slant_full > 5000 && slant_dim == 0);

        // The two triangles of a scene picture. Depth has a horizontal step, then a vertical one.
        // Shift by an asymmetric pair. Check the actual profile, not just the frame-to-frame variation.
        surface::Push pic{};
        pic.scale[0] = pic.scale[1] = 0.5f;
        pic.depth[0] = kNear, pic.depth[1] = kFar;
        std::fill_n(pic.tint, 4, 1.0f);
        const auto corner = [&](int i, float x, float y, float z) {
            pic.c[i][0] = (2 * x / jdw - 1) * z;
            pic.c[i][1] = (2 * y / jdh - 1) * z;
            pic.c[i][2] = z - cam0.near_plane;
            pic.c[i][3] = z;
        };
        const auto alpha = [&](int x, int y) { return px[(size_t(y) * W + x) * 4 + 3]; };
        for (int i = 0; i < 4; ++i) corner(i, (i & 1) ? jdw : 0, (i & 2) ? jdh : 0, 8);
        pic.jitter = kfaces::pack_jitter(0.375f, -0.125f);
        for (bool horizontal : {true, false}) {
            for (uint32_t y = 0; y < jdh; ++y)
                for (uint32_t x = 0; x < jdw; ++x)
                    dm[y * jdw + x] = (horizontal ? y < jdh/2 : x < jdw/2) ? d_box : d_wall;
            pic.flags = 1;
            draw_and_read(scene_pipe, pic);
            for (int i = -8; i <= 8; ++i) {
                const float v = (i + 0.5f) * 0.5f + (horizontal ? -0.125f : 0.375f);
                const int expected = std::lround(255 * std::clamp(0.5f + v / 3, 0.0f, 1.0f));
                CHECK(std::abs(alpha(W/2 + (horizontal ? 0 : i), H/2 + (horizontal ? i : 0)) - expected) <= 1);
            }
        }
        const auto raw = [](float inv_z) { return std::max(0.0f, (kNear * kFar * inv_z - kNear) / (kFar - kNear)); };
        // The picture at 8 m is 10 cm behind the wall. Each bias alone can bring it into view.
        // 0.0126 * 8 clears 10 cm, but 0.0126 * 7.9 would fall short.
        std::fill_n(dm, jdw * jdh, raw(1.0f / 7.9f));
        const auto biased_alpha = [&](float metres, float per_metre) {
            pic.depth[2] = metres, pic.depth[3] = per_metre;
            draw_and_read(scene_pipe, pic);
            return alpha(W/2, H/2);
        };
        CHECK(biased_alpha(0.11f, 0) == 255);
        CHECK(biased_alpha(0, 0.0126f) == 255);
        CHECK(biased_alpha(0.05f, 0.007f) == 255);
        CHECK(biased_alpha(0, 0) == 0);

        // A wall across both triangles cuts the picture in half. Check both sides, including the diagonal.
        for (int i = 0; i < 4; ++i) corner(i, (i & 1) ? jdw : 0, (i & 2) ? jdh : 0, (i & 1) ? 12 : 6);
        std::fill_n(dm, jdw * jdh, raw(1.0f / 8));
        draw_and_read(scene_pipe, pic);
        int leaks = 0;
        for (uint32_t y = 0; y < H; ++y)
            for (uint32_t x = 0; x < W; ++x)
                if ((x + 4 < W/2 && alpha(x, y) != 255) || (x >= W/2 + 4 && alpha(x, y) != 0)) ++leaks;
        CHECK(leaks == 0);

        // A grazing plane near its vanishing line can more than double 1/z within one gather.
        // The parallel wall is 5% farther or closer (about 2 cm normal distance). No bias.
        const auto inv = [](float x) { return 0.01f + 0.008f * (x - 320.25f); };
        for (int i = 0; i < 4; ++i) {
            const float x = (i & 1) ? 330.25f : 319.625f;
            corner(i, x, (i & 2) ? 240 : 120, 1 / inv(x));
        }
        pic.jitter = kfaces::pack_jitter(0.375f, 0.125f);
        for (float factor : {0.95f, 1.05f}) {
            for (uint32_t y = 0; y < jdh; ++y)
                for (uint32_t x = 0; x < jdw; ++x) dm[y * jdw + x] = raw(inv(x + 0.125f) * factor);
            draw_and_read(scene_pipe, pic);
            std::printf("rings_gpu: grazing picture wall factor %.2f: alpha %d %d\n", factor, alpha(640, 360), alpha(641, 360));
            CHECK(alpha(640, 360) == (factor < 1 ? 255 : 0));
            CHECK(alpha(641, 360) == (factor < 1 ? 255 : 0));
        }
        // At the near plane and far away, compare every pixel against the untested picture, including
        // its triangle borders. The last case straddles the camera and is clipped before rasterization.
        for (float z : {0.11f, 50.0f, 200.0f, -0.01f}) {
            for (int i = 0; i < 4; ++i) {
                const float w = z > 0 ? z : ((i & 1) ? 0.25f : z);
                corner(i, (i & 1) ? 480 : 160, (i & 2) ? 270 : 90, w);
                if (z < 0) {
                    pic.c[i][0] = (i & 1) ? 0.125f : -0.125f;
                    pic.c[i][1] = (i & 2) ? 0.125f : -0.125f;
                }
            }
            std::fill_n(dm, jdw * jdh, raw(1 / (z > 0 ? z + 0.02f : 1.0f)));
            pic.flags = 0;
            draw_and_read(scene_pipe, pic);
            std::vector<uint8_t> reference(px, px + size_t(W) * H * 4);
            CHECK(alpha(W/2, H/2) == 255);
            pic.flags = 1;
            draw_and_read(scene_pipe, pic);
            CHECK(std::equal(reference.begin(), reference.end(), px));
            if (z > 0) {
                std::fill_n(dm, jdw * jdh, raw(1 / (z - 0.02f)));
                draw_and_read(scene_pipe, pic);
                CHECK(std::all_of(px, px + reference.size(), [](uint8_t b) { return b == 0; }));
            }
        }
        // Behind the eye, even sky cannot make the picture show.
        for (int i = 0; i < 4; ++i) corner(i, (i & 1) ? jdw : 0, (i & 2) ? jdh : 0, -0.001f);
        std::fill_n(dm, jdw * jdh, 0.0f);
        draw_and_read(scene_pipe, pic);
        CHECK(std::all_of(px, px + size_t(W) * H * 4, [](uint8_t b) { return b == 0; }));
        surface::destroy_gpu(sg);

        // A 9 m object in front of a 10 m wall. Neither surface crosses a 9.5 m sphere near
        // screen centre. Interpolating across the step would paint a line in empty space.
        const auto between = ring(0, 0, 0, 9.5f);
        std::memcpy(vertex_map, &between, sizeof between);
        dr.opt.flags = KILN_RENDER_FACES_RINGS;
        pk.jitter_x = 0.25f, pk.jitter_y = -0.25f;
        for (bool horizontal : {true, false}) {
            for (uint32_t y = 0; y < jdh; ++y)
                for (uint32_t x = 0; x < jdw; ++x)
                    dm[y * jdw + x] = (horizontal ? y < jdh/2 : x < jdw/2) ? raw(1.0f / 9) : d_wall;
            draw_and_read(ring_pipe, push_of(cam0, fr, dr, pk));
            int phantom = 0;
            for (int y = H/2 - 20; y < int(H/2) + 20; ++y)
                for (int x = W/2 - 20; x < int(W/2) + 20; ++x) phantom += alpha(x, y) != 0;
            std::printf("rings_gpu: line between two walls (%s): %d stray pixels\n", horizontal ? "horizontal" : "vertical", phantom);
            CHECK(phantom == 0);
        }

        // G3. Jittered foreground box in front of a filled ring on the wall (rings.frag discontinuity filter).
        const KilnRenderRing r0 = ring(0, 0, 10, 4.0f, 3.0f, 1.0f);
        std::memcpy(vertex_map, &r0, sizeof r0);
        auto eval_gpu_rings = [&](float jsign, float* out_worst, double* out_mean) {
            const uint32_t rx0 = W / 2 - 220, rx1 = W / 2 + 220, ry0 = H / 2 - 220, ry1 = H / 2 + 220;
            const size_t rw = rx1 - rx0, rh = ry1 - ry0;
            std::vector<std::vector<uint8_t>> alphas(kPhases, std::vector<uint8_t>(rw * rh));
            for (int p = 0; p < kPhases; ++p) {
                auto* dm2 = static_cast<float*>(depth_map);
                for (uint32_t y = 0; y < jdh; ++y)
                    for (uint32_t x = 0; x < jdw; ++x) {
                        const float nx = (float(x) + 0.5f - jxs[p]) / float(jdw);
                        const float ny = (float(y) + 0.5f - jys[p]) / float(jdh);
                        dm2[y * jdw + x] = in_rot_box(nx, ny) ? d_box : d_wall;
                    }
                kui::faces::Frame fr2; fr2.extent = {W, H};
                kfaces::Draw dr2; dr2.test = true; dr2.opt.flags = KILN_RENDER_FACES_RINGS;
                Pick pk2; pk2.ok = true; pk2.near_plane = kNear; pk2.far_plane = kFar; pk2.w = float(jdw); pk2.h = float(jdh);
                pk2.jitter_x = jsign * jxs[p]; pk2.jitter_y = jsign * jys[p];
                draw_and_read(ring_pipe, push_of(cam0, fr2, dr2, pk2));
                const auto* px2 = static_cast<const uint8_t*>(read_map);
                for (uint32_t y = ry0; y < ry1; ++y)
                    for (uint32_t x = rx0; x < rx1; ++x)
                        alphas[p][(y - ry0) * rw + (x - rx0)] = px2[(size_t(y) * W + x) * 4 + 3];
            }
            float worst = 0.0f; double dsum = 0.0; size_t en = 0;
            for (uint32_t y = ry0; y < ry1; ++y)
                for (uint32_t x = rx0; x < rx1; ++x) {
                    const size_t idx = (y - ry0) * rw + (x - rx0);
                    uint8_t lo = 255, hi = 0;
                    for (int p = 0; p < kPhases; ++p) lo = std::min(lo, alphas[p][idx]), hi = std::max(hi, alphas[p][idx]);
                    const float nx = (float(x) + 0.5f) / float(W), ny = (float(y) + 0.5f) / float(H);
                    const float dx = nx - 0.5f, dy = ny - 0.5f;
                    const float sdist = (std::max(std::fabs(dx * ca + dy * sa), std::fabs(-dx * sa + dy * ca)) - 0.16f) * float(jdh);
                    if (std::fabs(sdist) <= 2.0f) {
                        worst = std::max(worst, float(hi - lo) / 255.0f);
                        double fd = 0.0;
                        for (int p = 0; p < kPhases; ++p)
                            fd += std::abs(int(alphas[p][idx]) - int(alphas[(p + kPhases - 1) % kPhases][idx])) / 255.0;
                        dsum += fd / kPhases; ++en;
                    }
                }
            *out_worst = worst; *out_mean = en ? dsum / double(en) : 0.0;
        };
        float rw_pos = 0, rw_zero = 0, rw_neg = 0; double rm_pos = 0, rm_zero = 0, rm_neg = 0;
        eval_gpu_rings(+1.0f, &rw_pos, &rm_pos);
        eval_gpu_rings(0.0f, &rw_zero, &rm_zero);
        eval_gpu_rings(-1.0f, &rw_neg, &rm_neg);
        std::printf("rings_gpu: rings edge (+J / 0J / -J): worst %.3f / %.3f / %.3f, mean diff %.4f / %.4f / %.4f\n",
                    rw_pos, rw_zero, rw_neg, rm_pos, rm_zero, rm_neg);
        CHECK(rw_pos <= 0.35f && rm_pos <= 0.055);
        CHECK(rm_pos < rm_zero * 0.65 && rm_neg > rm_zero * 1.40);
    }
    if (argc > 2 && !std::strcmp(argv[2], "cost") && !failures) {
        // Rings and faces that each cover the whole picture, a few at a time: the best of some tries, less an empty pass.
        // The camera stands on the floor inside every ball, so each ring looks at every pixel.
        g_grass = false;
        const krender::Camera cam = look({0, 3, 0}, 0, 20);
        const uint32_t dw = W * 2 / 3, dh = H * 2 / 3;
        auto* d = static_cast<float*>(depth_map);
        for (uint32_t y = 0; y < dh; ++y)
            for (uint32_t x = 0; x < dw; ++x) {
                const double z = hit({0, 3, 0}, ray(cam, 2 * (x + 0.5) / dw - 1, 2 * (y + 0.5) / dh - 1));
                d[y * dw + x] = z > 1e29 ? 0.0f : static_cast<float>((double{kNear} * kFar / z - kNear) / (kFar - kNear));
            }
        VkImageView dview = VK_NULL_HANDLE;
        const VkImage depth = image(dw, dh, VK_FORMAT_R32_SFLOAT, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, &dview);
        VkDescriptorSetAllocateInfo si{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        si.descriptorPool = dpool, si.descriptorSetCount = 1, si.pSetLayouts = &dsl;
        VkDescriptorSet set = VK_NULL_HANDLE;
        CHECK(f.vkAllocateDescriptorSets(g.device, &si, &set) == VK_SUCCESS);
        const VkDescriptorImageInfo ii{smp, dview, VK_IMAGE_LAYOUT_GENERAL};
        VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
        w.dstSet = set, w.descriptorCount = 1, w.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, w.pImageInfo = &ii;
        f.vkUpdateDescriptorSets(g.device, 1, &w, 0, nullptr);
        if (!g.vert) g.vert = make_module(&g, kui::faces::kFacesVertSpv, sizeof kui::faces::kFacesVertSpv);
        if (!g.frag) g.frag = make_module(&g, kui::faces::kFacesFragSpv, sizeof kui::faces::kFacesFragSpv);
        constexpr uint32_t kMany = 64;  // 4,096 bytes of records hold 102
        const auto measure = [&](bool rings, uint32_t count, const KilnRenderFace& one) {
            for (uint32_t i = 0; i < count; ++i) std::memcpy(static_cast<char*>(vertex_map) + i * sizeof one, &one, sizeof one);
            kui::faces::Frame frame;
            frame.extent = {W, H};
            kfaces::Draw draw;
            draw.opt.flags = rings ? KILN_RENDER_FACES_RINGS : 0;
            draw.test = true;
            Pick pick;
            pick.ok = true, pick.near_plane = kNear, pick.far_plane = kFar, pick.w = static_cast<float>(dw), pick.h = static_cast<float>(dh);
            const Push push = push_of(cam, frame, draw, pick);
            const VkPipeline pipe = pipeline_locked(&g, pass, 1, 0, rings);
            CHECK(pipe != VK_NULL_HANDLE);
            double best = 1e30;
            for (int go = 0; go < 24; ++go) {
                f.vkResetCommandBuffer(cb, 0);
                VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
                f.vkBeginCommandBuffer(cb, &bi);
                VkImageMemoryBarrier ib{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
                ib.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT, ib.newLayout = VK_IMAGE_LAYOUT_GENERAL, ib.image = depth;
                ib.srcQueueFamilyIndex = ib.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED, ib.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
                f.vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &ib);
                VkBufferImageCopy copy{};
                copy.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, copy.imageExtent = {dw, dh, 1};
                f.vkCmdCopyBufferToImage(cb, depth_up, depth, VK_IMAGE_LAYOUT_GENERAL, 1, &copy);
                ib.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT, ib.dstAccessMask = VK_ACCESS_SHADER_READ_BIT, ib.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
                f.vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, nullptr, 0, nullptr, 1, &ib);
                const VkClearValue clear{};
                VkRenderPassBeginInfo rb{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
                rb.renderPass = pass, rb.framebuffer = fb, rb.renderArea = {{0, 0}, {W, H}}, rb.clearValueCount = 1, rb.pClearValues = &clear;
                f.vkCmdBeginRenderPass(cb, &rb, VK_SUBPASS_CONTENTS_INLINE);
                const VkViewport vp{0, 0, float(W), float(H), 0, 1};
                const VkRect2D sc{{0, 0}, {W, H}};
                f.vkCmdSetViewport(cb, 0, 1, &vp);
                f.vkCmdSetScissor(cb, 0, 1, &sc);
                f.vkCmdBindPipeline(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, pipe);
                f.vkCmdBindDescriptorSets(cb, VK_PIPELINE_BIND_POINT_GRAPHICS, g.draw_pl, 0, 1, &set, 0, nullptr);
                f.vkCmdPushConstants(cb, g.draw_pl, VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof push, &push);
                const VkDeviceSize zero = 0;
                f.vkCmdBindVertexBuffers(cb, 0, 1, &vertex, &zero);
                if (count) f.vkCmdDraw(cb, 6, count, 0, 0);
                f.vkCmdEndRenderPass(cb);
                f.vkEndCommandBuffer(cb);
                VkSubmitInfo sub{VK_STRUCTURE_TYPE_SUBMIT_INFO};
                sub.commandBufferCount = 1, sub.pCommandBuffers = &cb;
                const auto from = std::chrono::steady_clock::now();
                CHECK(f.vkQueueSubmit(queue, 1, &sub, VK_NULL_HANDLE) == VK_SUCCESS && f.vkQueueWaitIdle(queue) == VK_SUCCESS);
                best = std::min(best, std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - from).count());
            }
            return best;
        };
        const auto record = [](const KilnRenderRing& r) {
            KilnRenderFace k;
            std::memcpy(&k, &r, sizeof k);
            return k;
        };
        KilnRenderFace wide{};  // a face over the whole picture, 5 m ahead
        const V3 at = V3{0, 3, 0} + ray(cam, 0, 0) * 5, across = ray(cam, 1, 0) - ray(cam, -1, 0), up = ray(cam, 0, -1) - ray(cam, 0, 1);
        const V3 low = at - across * 5 - up * 5;
        const auto put = [](float (&o)[3], V3 v) { o[0] = float(v.x), o[1] = float(v.y), o[2] = float(v.z); };
        put(wide.corner, low), put(wide.edge_u, across * 10), put(wide.edge_v, up * 10);
        wide.rgba = 0xFFFFFF10u;
        for (int warm = 0; warm < 3; ++warm) measure(false, kMany, wide);  // the chip's clock goes up first
        const double none = measure(true, 0, wide), mpix = W * H / 1e6;
        const struct { const char* name; bool rings; KilnRenderFace one; } kinds[] = {
            {"face over the whole picture", false, wide},
            {"ring of 50 m, line only", true, record(ring(0, 0, 5, 50))},
            {"ring of 50 m, filled", true, record(ring(0, 0, 5, 50, 3, 0.1f))},
            {"ring of 9 m, line in view", true, record(ring(0, 0, 0, 9))},
        };
        for (const auto& k : kinds) {
            const double ms = (measure(k.rings, kMany, k.one) - none) / kMany;
            std::printf("rings_gpu: cost: %-28s %.4f ms at %ux%u, %.4f ms per million pixels: 1,000 at 2560x1440 take %.0f ms\n", k.name, ms, W, H,
                        ms / mpix, ms / mpix * 2.56 * 1.44 * 1000);
        }
    }
    std::printf("rings_gpu: %d checks, %d failed\n", checks, failures);
    return failures != 0;
}
