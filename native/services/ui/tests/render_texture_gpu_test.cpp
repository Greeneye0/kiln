// SPDX-License-Identifier: MIT
// The actual texture upload, image registry, surface pipeline and shaders on a Vulkan device. Only the
// overlay host, camera and clock are stand-ins. Each frame finishes before the next (the glue suite
// separately exercises overlapping submissions). Check the colour drawn, not the CPU's read-back copy.
#include <vulkan/vulkan.h>
#include <cstdarg>
#include <cstdlib>
#include "../render_texture.cpp"
namespace kui::photo { void disconnect() {} }
namespace kui::gpu_frames {
bool photo_clock(uintptr_t, uintptr_t, uint64_t&) { return false; }
KilnResult KILN_CALL query(KilnRenderGpuFrames*) { std::abort(); }
}
// No game graph or picture lease in this overlay test.
namespace kui::scene_pictures {
void drop(KilnHandle) {}
bool expects(KilnHandle) { return false; }
bool pending(KilnHandle, uint64_t) { std::abort(); }
void executed(uint64_t) { std::abort(); }
}
#include "../scene_surface.h"

#define REQUIRE(x) do { if (!(x)) { std::fprintf(stderr, "FAIL line %d: %s\n", __LINE__, #x); std::exit(1); } } while (0)
#define OK(x) REQUIRE((x) == VK_SUCCESS)
#include "mesh_gpu_test.h"

namespace rt = kui::rtex;
namespace scene = kui::scene;
namespace host {
kui::vkext::Registry reg;
uint64_t ms = 1, presents = 0, handles = 0;
std::atomic<int> validation{0};
int warnings = 0;
VkImage depth{};
bool wants_depth = false;
VKAPI_ATTR VkBool32 VKAPI_CALL message(VkDebugUtilsMessageSeverityFlagBitsEXT, VkDebugUtilsMessageTypeFlagsEXT,
                                       const VkDebugUtilsMessengerCallbackDataEXT* data, void*) {
    std::fprintf(stderr, "validation: %s\n", data->pMessage);
    ++validation;
    return VK_FALSE;
}

struct Ops final : kui::vkext::Ops {
    VkDevice dev{};
    VkDescriptorSetLayout layout{};
    VkDescriptorPool pool{};
    VkDevice device() const override { return dev; }
    bool create_view(const VkImageViewCreateInfo& info, VkImageView* out) override {
        return vkCreateImageView(dev, &info, nullptr, out) == VK_SUCCESS;
    }
    void destroy_view(VkImageView v) override { vkDestroyImageView(dev, v, nullptr); }
    uint64_t add_texture(VkImageView view, VkImageLayout use) override {
        VkDescriptorSetAllocateInfo a{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO, nullptr, pool, 1, &layout};
        VkDescriptorSet set{};
        OK(vkAllocateDescriptorSets(dev, &a, &set));
        const VkDescriptorImageInfo image{VK_NULL_HANDLE, view, use};
        VkWriteDescriptorSet write{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, nullptr, set, 0, 0, 1,
                                   VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, &image};
        vkUpdateDescriptorSets(dev, 1, &write, 0, nullptr);
        return reinterpret_cast<uint64_t>(set);
    }
    void remove_texture(uint64_t id) override {
        auto set = reinterpret_cast<VkDescriptorSet>(id);
        OK(vkFreeDescriptorSets(dev, pool, 1, &set));
    }
};
}  // namespace host

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
void logf(int, const char* fmt, ...) {
    va_list args;
    va_start(args, fmt);
    std::vprintf(fmt, args);
    std::puts("");
    va_end(args);
    if (std::strstr(fmt, "past what was tested")) ++host::warnings;
}
uint64_t now_ms() { return host::ms; }
uint64_t vk_presents() { return host::presents; }
KilnHandle next_handle() { return ++host::handles; }
KilnHandle image_create_texture(KilnOwner, uint32_t, uint32_t) { return next_handle(); }
void image_free(KilnHandle) {}
void render_surface_demand(uint32_t) {}
bool render_camera(krender::Camera* out) {
    *out = {};
    out->rot[3] = 1;
    out->fov_y = krender::fov_radians(90);
    out->near_plane = 0.05f;
    return true;
}
namespace faces_depth {
void want() {}
void surfaces_wanted(bool on) { host::wants_depth = on; }
kfaces::DepthState state() { return {}; }
}
namespace faces {
bool surface_depth(const Frame& f, SurfaceDepth* out) {
    if (!host::depth) return false;
    out->image = host::depth;
    out->presents = f.presents - 1;
    out->near_plane = 0.1f, out->far_plane = 100.f;
    out->w = out->h = 64;
    return true;
}
}
namespace vk {
ExternalTexture register_external_image(VkImage image, const VkImageViewCreateInfo& view, VkFormat format, VkExtent2D extent,
                                        VkImageLayout expected, VkDevice device, bool counted) {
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
uint32_t overlay_vk_state(char (*)[160]) { return 1; }
}
}  // namespace kui
void ImGui_ImplVulkan_KilnSetTextureOutputMode(VkDescriptorSet, uint32_t) {}

int main() {
    VkInstance instance{};
    VkApplicationInfo app{VK_STRUCTURE_TYPE_APPLICATION_INFO};
    app.apiVersion = VK_API_VERSION_1_1;
    const char* layer = "VK_LAYER_KHRONOS_validation";
    const char* ext = VK_EXT_DEBUG_UTILS_EXTENSION_NAME;
    VkInstanceCreateInfo ici{VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, nullptr, 0, &app, 1, &layer, 1, &ext};
    // The host suite is also discovered on CPU runners. Only a physical GPU with validation
    // can establish a tested warning threshold. The pipeline records 77 as a skip.
    const auto created = vkCreateInstance(&ici, nullptr, &instance);
    if (created == VK_ERROR_LAYER_NOT_PRESENT || created == VK_ERROR_EXTENSION_NOT_PRESENT)
        return std::puts("render_texture_gpu: no Vulkan validation layer or debug extension: skipped"), 77;
    if (created == VK_ERROR_INCOMPATIBLE_DRIVER)
        return std::puts("render_texture_gpu: no Vulkan 1.1 driver: skipped"), 77;
    OK(created);
    VkDebugUtilsMessengerCreateInfoEXT debug{VK_STRUCTURE_TYPE_DEBUG_UTILS_MESSENGER_CREATE_INFO_EXT};
    debug.messageSeverity = VK_DEBUG_UTILS_MESSAGE_SEVERITY_WARNING_BIT_EXT | VK_DEBUG_UTILS_MESSAGE_SEVERITY_ERROR_BIT_EXT;
    debug.messageType = VK_DEBUG_UTILS_MESSAGE_TYPE_GENERAL_BIT_EXT | VK_DEBUG_UTILS_MESSAGE_TYPE_VALIDATION_BIT_EXT |
                        VK_DEBUG_UTILS_MESSAGE_TYPE_PERFORMANCE_BIT_EXT;
    debug.pfnUserCallback = host::message;
    VkDebugUtilsMessengerEXT messenger{};
    const auto create = reinterpret_cast<PFN_vkCreateDebugUtilsMessengerEXT>(vkGetInstanceProcAddr(instance, "vkCreateDebugUtilsMessengerEXT"));
    const auto destroy = reinterpret_cast<PFN_vkDestroyDebugUtilsMessengerEXT>(vkGetInstanceProcAddr(instance, "vkDestroyDebugUtilsMessengerEXT"));
    REQUIRE(create && destroy);
    OK(create(instance, &debug, nullptr, &messenger));
    uint32_t n = 0;
    OK(vkEnumeratePhysicalDevices(instance, &n, nullptr));
    std::vector<VkPhysicalDevice> devices(n);
    OK(vkEnumeratePhysicalDevices(instance, &n, devices.data()));
    VkPhysicalDevice chip{};
    for (auto candidate : devices) {
        VkPhysicalDeviceProperties prop{};
        vkGetPhysicalDeviceProperties(candidate, &prop);
        if (prop.deviceType != VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU && prop.deviceType != VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU) continue;
        chip = candidate;
        std::printf("render_texture_gpu: %s, %s\n", prop.deviceName, layer);
        break;
    }
    if (!chip) {
        destroy(instance, messenger, nullptr);
        vkDestroyInstance(instance, nullptr);
        return std::puts("render_texture_gpu: no physical graphics chip here: skipped"), 77;
    }
    vkGetPhysicalDeviceQueueFamilyProperties(chip, &n, nullptr);
    std::vector<VkQueueFamilyProperties> families(n);
    vkGetPhysicalDeviceQueueFamilyProperties(chip, &n, families.data());
    uint32_t family = 0;
    const VkQueueFlags required = VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT;
    while (family < n && (families[family].queueFlags & required) != required) ++family;
    REQUIRE(family < n);
    const float priority = 1;
    VkDeviceQueueCreateInfo qi{VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, nullptr, 0, family, 1, &priority};
    VkDeviceCreateInfo dci{VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, nullptr, 0, 1, &qi};
    host::Ops ops;
    OK(vkCreateDevice(chip, &dci, nullptr, &ops.dev));
    const VkDevice d = ops.dev;
    VkQueue queue{};
    vkGetDeviceQueue(d, family, 0, &queue);
    VkCommandPoolCreateInfo cp{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, nullptr, VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT, family};
    VkCommandPool pool{};
    OK(vkCreateCommandPool(d, &cp, nullptr, &pool));
    VkCommandBufferAllocateInfo ca{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, nullptr, pool, VK_COMMAND_BUFFER_LEVEL_PRIMARY, 1};
    VkCommandBuffer cb{};
    OK(vkAllocateCommandBuffers(d, &ca, &cb));
    VkDescriptorSetLayoutBinding binding{0, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_FRAGMENT_BIT};
    VkDescriptorSetLayoutCreateInfo dl{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, nullptr, 0, 1, &binding};
    OK(vkCreateDescriptorSetLayout(d, &dl, nullptr, &ops.layout));
    VkDescriptorPoolSize ps{VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 64};
    VkDescriptorPoolCreateInfo dp{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, nullptr, VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT, 64, 1, &ps};
    OK(vkCreateDescriptorPool(d, &dp, nullptr, &ops.pool));

    constexpr VkFormat format = VK_FORMAT_R8G8B8A8_UNORM;
    constexpr uint32_t side = 64, size = side * side * 4;
    VkPhysicalDeviceMemoryProperties types{};
    vkGetPhysicalDeviceMemoryProperties(chip, &types);
    const auto allocate_memory = [&](VkMemoryRequirements r, VkMemoryPropertyFlags flags) {
        uint32_t i = 0;
        while (i < types.memoryTypeCount && (!(r.memoryTypeBits & (1u << i)) ||
               (types.memoryTypes[i].propertyFlags & flags) != flags)) ++i;
        REQUIRE(i < types.memoryTypeCount);
        VkMemoryAllocateInfo a{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, nullptr, r.size, i};
        VkDeviceMemory m{};
        OK(vkAllocateMemory(d, &a, nullptr, &m));
        return m;
    };
    mesh_test::draw(d, queue, cb, ops.pool, ops.layout, allocate_memory);
    REQUIRE(!host::validation.load());
    VkImageCreateInfo target{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, nullptr, 0, VK_IMAGE_TYPE_2D, format, {side, side, 1}, 1, 1,
                             VK_SAMPLE_COUNT_1_BIT, VK_IMAGE_TILING_OPTIMAL, VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT};
    VkImage image{};
    OK(vkCreateImage(d, &target, nullptr, &image));
    VkMemoryRequirements req{};
    vkGetImageMemoryRequirements(d, image, &req);
    auto im = allocate_memory(req, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    OK(vkBindImageMemory(d, image, im, 0));
    VkImageViewCreateInfo vi{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO, nullptr, 0, image, VK_IMAGE_VIEW_TYPE_2D, format, {},
                             {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}};
    VkImageView view{};
    OK(vkCreateImageView(d, &vi, nullptr, &view));
    VkAttachmentDescription color{0, format, VK_SAMPLE_COUNT_1_BIT, VK_ATTACHMENT_LOAD_OP_CLEAR, VK_ATTACHMENT_STORE_OP_STORE,
        VK_ATTACHMENT_LOAD_OP_DONT_CARE, VK_ATTACHMENT_STORE_OP_DONT_CARE, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL};
    VkAttachmentReference ref{0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sub{0, VK_PIPELINE_BIND_POINT_GRAPHICS, 0, nullptr, 1, &ref};
    VkSubpassDependency dep{0, VK_SUBPASS_EXTERNAL, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                            VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT, VK_ACCESS_TRANSFER_READ_BIT};
    VkRenderPassCreateInfo pi{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO, nullptr, 0, 1, &color, 1, &sub, 1, &dep};
    VkRenderPass pass{};
    OK(vkCreateRenderPass(d, &pi, nullptr, &pass));
    VkFramebufferCreateInfo fi{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO, nullptr, 0, pass, 1, &view, side, side, 1};
    VkFramebuffer fb{};
    OK(vkCreateFramebuffer(d, &fi, nullptr, &fb));
    VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, nullptr, 0, size, VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    VkBuffer buffer{};
    OK(vkCreateBuffer(d, &bi, nullptr, &buffer));
    vkGetBufferMemoryRequirements(d, buffer, &req);
    auto ram = allocate_memory(req, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    OK(vkBindBufferMemory(d, buffer, ram, 0));
    void* map{};
    OK(vkMapMemory(d, ram, 0, size, 0, &map));
    target.format = VK_FORMAT_R32_SFLOAT;
    target.usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_STORAGE_BIT;
    OK(vkCreateImage(d, &target, nullptr, &host::depth));
    vkGetImageMemoryRequirements(d, host::depth, &req);
    auto dm = allocate_memory(req, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    OK(vkBindImageMemory(d, host::depth, dm, 0));
    const auto frame = [&](bool draw) {
        host::ms += 300;
        rt::Frame f{instance, chip, d, vkGetInstanceProcAddr, vkGetDeviceProcAddr, cb, image, format,
                    VK_COLOR_SPACE_SRGB_NONLINEAR_KHR, {side, side}, VK_IMAGE_USAGE_TRANSFER_SRC_BIT, 0, ++host::presents};
        rt::frame_begin(f);
        host::reg.collect(ops);
        host::reg.prepare(ops);
        f.serial = host::reg.begin_frame(d);
        kui::faces::Frame ff{instance, chip, d, f.gipa, f.gdpa, cb, pass, f.extent, 0, f.serial, f.presents};
        VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        OK(vkBeginCommandBuffer(cb, &begin));
        if (scene::probes_due()) {
            VkImageMemoryBarrier b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
            b.image = host::depth;
            b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            b.srcQueueFamilyIndex = b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            b.newLayout = VK_IMAGE_LAYOUT_GENERAL;
            b.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &b);
            VkClearColorValue wall{};
            wall.float32[0] = 0.1f * (100.f / 1.9f - 1.f) / 99.9f;
            vkCmdClearColorImage(cb, host::depth, VK_IMAGE_LAYOUT_GENERAL, &wall, 1, &b.subresourceRange);
            REQUIRE(scene::record_probes(ff));
        }
        if (rt::due()) rt::record(f);
        if (draw) {
            REQUIRE(scene::plan(ff) && scene::prepare(ff));
            VkClearValue clear{};
            VkRenderPassBeginInfo rp{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO, nullptr, pass, fb, {{0, 0}, f.extent}, 1, &clear};
            vkCmdBeginRenderPass(cb, &rp, VK_SUBPASS_CONTENTS_INLINE);
            scene::record(cb, pass, f.extent);
            vkCmdEndRenderPass(cb);
            VkBufferImageCopy region{};
            region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
            region.imageExtent = {side, side, 1};
            vkCmdCopyImageToBuffer(cb, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffer, 1, &region);
            VkMemoryBarrier mb{VK_STRUCTURE_TYPE_MEMORY_BARRIER, nullptr, VK_ACCESS_TRANSFER_WRITE_BIT, VK_ACCESS_HOST_READ_BIT};
            vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT, 0, 1, &mb, 0, nullptr, 0, nullptr);
        }
        OK(vkEndCommandBuffer(cb));
        VkSubmitInfo submit{VK_STRUCTURE_TYPE_SUBMIT_INFO};
        submit.commandBufferCount = 1, submit.pCommandBuffers = &cb;
        OK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE));
        OK(vkQueueWaitIdle(queue));
        host::reg.end_frame(false);
        rt::frame_end(f.serial, true);
        // An unrelated present can collect after the fence, before the submitting thread reports success.
        scene::after_present();
        scene::probes_submitted(f.serial, true);
        scene::after_present();
        rt::after_present();
    };
    const auto upload = [&](KilnHandle h, uint32_t w, uint32_t colour) {
        std::vector<uint32_t> data(w * w, colour);
        REQUIRE(rt::set_pixels(h, data.data(), data.size() * 4, w > 2 ? KILN_RENDER_TEXTURE_SET_MIPMAPS : 0) == KILN_OK);
        for (int i = 0; i < 8 && rt::due(); ++i) frame(false);
        KilnRenderTextureInfo info{sizeof info};
        REQUIRE(rt::info(h, &info) == KILN_OK && info.state == KILN_RENDER_TEXTURE_READY && !(info.flags & KILN_RENDER_TEXTURE_PENDING));
    };
    const auto verify = [&](KilnHandle h, uint32_t colour) {
        KilnRenderSurface s{sizeof s};
        s.texture = h;
        s.center[2] = 1;
        s.width = s.height = 2;
        s.right[0] = s.up[1] = s.uv[0] = s.uv[1] = 1;
        for (auto& v : s.tint) v = 1;
        s.depth_mode = KILN_RENDER_DEPTH_PLAIN;
        KilnHandle id{};
        REQUIRE(scene::create(1, &s, &id) == KILN_OK);
        frame(true);
        for (uint32_t i = 0; i < side * side; ++i) REQUIRE(static_cast<uint32_t*>(map)[i] == colour);
        REQUIRE(scene::release(id) == KILN_OK);
    };
    // Twelve 2048-square mip chains are sixteen bytes short of 256 MiB. A 2x2 without mips fills the gap.
    std::vector<std::pair<KilnHandle, uint32_t>> pictures;
    for (int owner : {1, 2}) {
        uint64_t bytes = 0;
        for (int i = 0; i < 13; ++i) {
            KilnHandle h{};
            const uint32_t w = i == 12 ? 2 : 2048;
            const uint32_t colour = 0xff008020u + (owner << 16) + i;
            REQUIRE(rt::create(owner, w, w, &h) == KILN_OK);
            upload(h, w, colour);
            pictures.emplace_back(h, colour);
            bytes += g_core.find(h)->counted_all();
        }
        REQUIRE(bytes == 256ull << 20);
    }
    for (const auto& [h, colour] : pictures) verify(h, colour);
    const int at_limit = host::warnings;
    upload(pictures[0].first, 2048, 0xff3715a3);
    verify(pictures[0].first, 0xff3715a3);
    verify(pictures[13].first, pictures[13].second);
    REQUIRE(rt::clear(1) == KILN_OK && rt::clear(2) == KILN_OK);
    REQUIRE(!scene::probes_due() && !host::wants_depth);
    KilnRenderSurface area{sizeof area};
    area.center[2] = 2;
    area.right[0] = area.up[1] = area.width = area.height = 1;
    KilnHandle first{}, second{};
    REQUIRE(scene::probe(1, &area, &first) == KILN_OK && scene::probe(2, &area, &second) == KILN_OK);
    REQUIRE(scene::probes_due() && host::wants_depth);
    KilnRenderProbe result{sizeof result};
    REQUIRE(scene::probe_read(2, first, &result) == KILN_ERR_NOT_FOUND);
    REQUIRE(scene::probe_read(1, first, &result) == KILN_OK && result.state == KILN_RENDER_PROBE_PENDING);
    REQUIRE(scene::probe_read(2, second, nullptr) == KILN_OK);
    frame(false);
    REQUIRE(scene::probe_read(1, first, &result) == KILN_OK && result.state == KILN_RENDER_PROBE_HIT);
    REQUIRE(std::abs(result.bias - 0.1f) < 0.001f && std::abs(result.position[2] - 1.9) < 0.001);
    REQUIRE(scene::probe_read(1, first, nullptr) == KILN_OK && !scene::probes_due() && !host::wants_depth);
    std::puts("surface probe: idle, two owners, cancel, 1.9 m wall, 0.1 m bias, idle again");

    // A second mod's full-view world copy lights a white picture. Feed the real compute pipeline
    // a synthetic linear HDR wall, then check the pixels that the surface shader actually draws.
    g_backend.world = true;
    KilnHandle light{}, white{}, lit{};
    REQUIRE(rt::create(2, 16, 16, &light) == KILN_OK && rt::create(1, 2, 2, &white) == KILN_OK);
    upload(white, 2, 0xffffffff);
    KilnRenderCapture capture{sizeof capture};
    capture.flags = KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_READBACK;
    REQUIRE(rt::capture(light, &capture) == KILN_OK);
    frame(false);  // allocate world images and read-back
    target.format = VK_FORMAT_R16G16B16A16_SFLOAT;
    target.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    VkImage hdr{};
    OK(vkCreateImage(d, &target, nullptr, &hdr));
    vkGetImageMemoryRequirements(d, hdr, &req);
    auto hm = allocate_memory(req, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    OK(vkBindImageMemory(d, hdr, hm, 0));
    vi.image = hdr, vi.format = target.format;
    VkImageView hdr_view{};
    OK(vkCreateImageView(d, &vi, nullptr, &hdr_view));
    VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    OK(vkBeginCommandBuffer(cb, &begin));
    VkImageMemoryBarrier barrier{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
    barrier.image = hdr;
    barrier.subresourceRange = vi.subresourceRange;
    barrier.srcQueueFamilyIndex = barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &barrier);
    VkClearColorValue grey{{0.25f, 0.25f, 0.25f, 1}};
    vkCmdClearColorImage(cb, hdr, barrier.newLayout, &grey, 1, &barrier.subresourceRange);
    barrier.oldLayout = barrier.newLayout;
    barrier.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
    vkCmdPipelineBarrier(cb, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 0, 0, nullptr, 0, nullptr, 1, &barrier);
    REQUIRE(rt::record_world(cb, {hdr_view, side, side, side, side, target.format}) == 1);
    OK(vkEndCommandBuffer(cb));
    VkSubmitInfo game{VK_STRUCTURE_TYPE_SUBMIT_INFO};
    game.commandBufferCount = 1, game.pCommandBuffers = &cb;
    OK(vkQueueSubmit(queue, 1, &game, VK_NULL_HANDLE));
    OK(vkQueueWaitIdle(queue));
    KilnRenderLitSurface picture{area, light};
    auto& s = picture.base;
    s.size = sizeof picture, s.flags = KILN_RENDER_SURFACE_LIGHT, s.texture = white;
    s.width = s.height = 4;
    s.uv[0] = s.uv[1] = 1;
    for (auto& v : s.tint) v = 1;
    s.depth_mode = KILN_RENDER_DEPTH_PLAIN;
    REQUIRE(scene::create(1, &s, &lit) == KILN_OK);
    frame(true);
    frame(true);
    KilnRenderSurfaceInfo reading{sizeof reading};
    REQUIRE(scene::info(lit, &reading) == KILN_OK && reading.reserved == 138);
    for (uint32_t i = 0; i < side * side; ++i) REQUIRE(static_cast<uint32_t*>(map)[i] == 0xff898989);
    REQUIRE(rt::clear(2) == KILN_OK);
    frame(true);
    REQUIRE(scene::info(lit, &reading) == KILN_OK && !reading.reserved && *static_cast<uint32_t*>(map) == 0xffffffff);
    REQUIRE(scene::release(lit) == KILN_OK && rt::clear(1) == KILN_OK);
    vkDestroyImageView(d, hdr_view, nullptr);
    vkDestroyImage(d, hdr, nullptr);
    vkFreeMemory(d, hm, nullptr);
    std::puts("surface light: linear 0.25 wall -> 137/255, white again after the other owner releases");
    host::ms += 2000;
    for (int i = 0; i < 3; ++i) frame(false);
    host::reg.forget_device(&ops, d, "gone");
    rt::device_gone(d);
    scene::device_gone(d);
    vkDestroyImage(d, host::depth, nullptr);
    vkFreeMemory(d, dm, nullptr);
    REQUIRE(!g_bytes.load());
    vkUnmapMemory(d, ram);
    vkDestroyBuffer(d, buffer, nullptr);
    vkFreeMemory(d, ram, nullptr);
    vkDestroyFramebuffer(d, fb, nullptr);
    vkDestroyRenderPass(d, pass, nullptr);
    vkDestroyImageView(d, view, nullptr);
    vkDestroyImage(d, image, nullptr);
    vkFreeMemory(d, im, nullptr);
    vkDestroyDescriptorPool(d, ops.pool, nullptr);
    vkDestroyDescriptorSetLayout(d, ops.layout, nullptr);
    vkDestroyCommandPool(d, pool, nullptr);
    vkDestroyDevice(d, nullptr);
    destroy(instance, messenger, nullptr);
    vkDestroyInstance(instance, nullptr);
    REQUIRE(!host::validation.load());
    std::puts("render_texture_gpu: 2 x 256 MiB, 26 pictures, 28 draws read back, replacement and teardown, validation clean");
    REQUIRE(!at_limit && host::warnings == 1);
    std::puts("render_texture_gpu: warning only beyond 256 MiB a mod and 512 MiB total");
}
