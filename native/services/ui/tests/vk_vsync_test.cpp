// SPDX-License-Identifier: MIT
// Share the real backend and fake allocations with the OOM regression, not a second renderer model.
#define main vk_oom_regression_main
#include "vk_oom_test.cpp"
#undef main
#include "imgui_internal.h"
#include <atomic>
#include <memory>
#include <unordered_map>
#include <utility>
#include "../vk_present.h"
#include "../faces.h"
#include "../render_texture_vk.h"
#include "../overlay_guard.h"

namespace mesh {
using namespace kui;
struct Buffer {
    VkBuffer buffer = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    void* mapped = nullptr;
    VkDeviceSize capacity = 0;
    bool coherent = true;
    std::weak_ptr<const kfaces::FaceData> data;
    uint64_t last = 0;
};
struct Push { float values[25]{}; };
struct FrameDraw { VkPipeline pipe; VkBuffer buffer; uint32_t count; VkDescriptorSet set; Push push; };
using Retired = faces_output::Retired;
struct Gpu : faces_output::Gpu {
    struct Fns {
#define FN(n) PFN_##n n = &Noop<PFN_##n>::call;
        FN(vkCreateBuffer) FN(vkGetBufferMemoryRequirements) FN(vkAllocateMemory) FN(vkBindBufferMemory)
        FN(vkMapMemory) FN(vkFlushMappedMemoryRanges) FN(vkCmdBindPipeline) FN(vkCmdSetViewport) FN(vkCmdSetScissor)
        FN(vkCmdBindDescriptorSets) FN(vkCmdPushConstants) FN(vkCmdBindVertexBuffers) FN(vkCmdDraw) FN(vkCreateGraphicsPipelines)
#undef FN
        VkPhysicalDeviceMemoryProperties memory{};
        uint32_t memory_type(uint32_t, uint32_t) { return 1; }
    } fn;
    std::unordered_map<uint64_t, Buffer> buffers;
    std::vector<Buffer> spare;
};
Gpu gpu, *g_gpu = &gpu;
std::mutex g_gpu_mu;
struct { std::vector<FrameDraw> draws; } g_frame;
std::atomic<uint64_t> g_drew_frames{0};
void destroy_buffer(Gpu* g, Buffer& b) {
    destroy(g->device, b.buffer, nullptr); destroy(g->device, b.memory, nullptr); b = {};
}
VkShaderModule make_module(Gpu* g, const uint32_t* code, size_t bytes) { return faces_output::make_module(g, code, bytes); }
#include "faces_pipeline_under_test.inc"
#include "faces_buffer_under_test.inc"
#include "faces_record_under_test.inc"
kfaces::Core core;
KilnHandle batch = 0;
VkBuffer cached_buffer = VK_NULL_HANDLE;
uint32_t draws = 0;
void initialize() {
    gpu = {};
    gpu.device = info().Device;
    gpu.fn.memory.memoryTypes[1].propertyFlags = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    gpu.fn.vkCreateBuffer = &create<VkBuffer, VkBufferCreateInfo>;
    gpu.fn.vkGetBufferMemoryRequirements = &requirements<VkBuffer>;
    gpu.fn.vkAllocateMemory = memory; gpu.fn.vkBindBufferMemory = bind_buffer; gpu.fn.vkMapMemory = map;
    gpu.fn.vkCreateGraphicsPipelines = pipelines;
    gpu.fn.vkCmdDraw = +[](VkCommandBuffer, uint32_t vertices, uint32_t instances, uint32_t, uint32_t) {
        check(vertices == 6 && instances == 1, "production world-face record draws the held mesh"); ++draws;
    };
    core = {};
    kfaces::Options o;
    o.depth_mode = KILN_RENDER_DEPTH_PLAIN;
    KilnRenderFace face{}; face.corner[2] = 10; face.edge_u[0] = face.edge_v[1] = 1; face.rgba = 0xFFFFFFFF;
    check(core.create(99, 1, o, &face, 1, 1, kfaces::Backend{}, &batch) == KILN_OK, "production CreateFaces core accepts long-lived batch");
    cached_buffer = VK_NULL_HANDLE; draws = 0;
}
bool prepare(const kui::faces::Frame& f) {
    kfaces::FrameIn in; in.camera = true; in.width = 1920; in.height = 1080;
    in.cam = krender::Camera{{0, 0, 0}, {0, 0, 0, 1}, krender::fov_radians(60.f), .1f};
    const auto plan = core.plan(in);
    check(plan.draws.size() == 1 && plan.draws[0].handle == batch, "mod-held face handle survives swapchain recreation");
    if (plan.draws.empty()) return false;
    Buffer* buffer = buffer_locked(&gpu, plan.draws[0].data, 1, f.serial);
    if (!cached_buffer) cached_buffer = buffer->buffer;
    check(buffer->buffer == cached_buffer, "production face GPU buffer is reused across recreation");
    const VkPipeline pipe = pipeline_locked(&gpu, f.pass, f.presents, f.output_mode, false);
    g_frame.draws = {{pipe, buffer->buffer, 1, VK_NULL_HANDLE, {}}};
    return true;
}
void cleanup() {
    for (auto& [id, b] : gpu.buffers) destroy_buffer(&gpu, b);
    for (auto& p : gpu.pipes) destroy(gpu.device, p.second, nullptr);
    for (auto& p : gpu.retired) destroy(gpu.device, p.pipeline, nullptr);
    destroy(gpu.device, gpu.frag_hdr, nullptr);
    gpu = {};
}
} // namespace mesh
namespace kui::faces {
bool due() { return true; }
bool prepare(const Frame& f) { return mesh::prepare(f); }
bool samples_depth() { return false; }
void record(VkCommandBuffer cb, VkRenderPass pass, VkExtent2D size) { mesh::record(cb, pass, size); }
void after_present() {}
}
namespace kui::rtex {
KilnResult KILN_CALL texture_photo(KilnOwner, KilnHandle, const KilnRenderCapture*, KilnRenderPhoto*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL camera_photo(KilnOwner, KilnHandle, const KilnCameraPhotoRequest*, KilnCameraPhoto*) { return KILN_ERR_UNAVAILABLE; }
void frame_begin(const Frame&) {}
bool due() { return false; }
bool record(const Frame&) { return false; }
void after_present() {}
}
namespace kui::scene {  // scene surfaces (0.2.0-dev.33.3): none in this harness (draw and hk_present call them)
bool due() { return false; }
bool plan(const kui::faces::Frame&) { return false; }
bool prepare(const kui::faces::Frame&) { return false; }
bool samples_depth() { return false; }
bool probes_due() { return false; }
bool record_probes(const kui::faces::Frame&) { return false; }
void record(VkCommandBuffer, VkRenderPass, VkExtent2D) {}
void device_gone(VkDevice) {}
void after_present() {}
}

namespace bridge {
using namespace kui;
using HWND = void*;
using HMODULE = void*;
using LPCWSTR = const wchar_t*;
struct VkWin32SurfaceCreateInfoKHR;
using PFN_vkCreateWin32SurfaceKHR = VkResult (VKAPI_PTR*)(VkInstance, const VkWin32SurfaceCreateInfoKHR*, const VkAllocationCallbacks*, VkSurfaceKHR*);
constexpr int GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 1, GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 2, MAX_PATH = 260;
bool GetModuleHandleExW(int, LPCWSTR, HMODULE*) { return false; }
void GetModuleFileNameW(HMODULE, wchar_t*, int) {}
void* GetProcAddress(HMODULE, const char*) { return nullptr; }
uint64_t GetTickCount64() { return 1; }
uint32_t GetDpiForWindow(HWND) { return 96; }
uint64_t now_ms() { return 1; }
uint32_t swap_logs = 0, recovery_warnings = 0, destroy_warnings = 0, suboptimal_logs = 0, pause_logs = 0, guard_drawn_calls = 0;
void logf(int, const char* fmt, ...) {
    if (std::strstr(fmt, "couldn't restore the game's present")) ++recovery_warnings;
    if (std::strstr(fmt, "final wait for swapchain")) ++destroy_warnings;
    if (std::strstr(fmt, "ui: recreating swapchain") || std::strstr(fmt, "ui: swapchain %ux%u")) ++swap_logs;
    if (std::strstr(fmt, "overlay continues drawing")) ++suboptimal_logs;
    if (std::strstr(fmt, "overlay skips it until recreation")) ++pause_logs;
}
const char* vk_name(VkResult) { return "fake result"; }
struct Real {
#define REAL(n, t) std::atomic<PFN_##t> n{nullptr};
    REAL(gipa, vkGetInstanceProcAddr) REAL(gdpa, vkGetDeviceProcAddr) REAL(create_instance, vkCreateInstance)
    REAL(destroy_instance, vkDestroyInstance)
    REAL(create_device, vkCreateDevice) REAL(destroy_device, vkDestroyDevice) REAL(get_queue, vkGetDeviceQueue)
    REAL(get_queue2, vkGetDeviceQueue2) REAL(create_swapchain, vkCreateSwapchainKHR) REAL(destroy_swapchain, vkDestroySwapchainKHR)
    REAL(present, vkQueuePresentKHR) REAL(create_surface, vkCreateWin32SurfaceKHR)
    REAL(create_shader_module, vkCreateShaderModule) REAL(destroy_shader_module, vkDestroyShaderModule)
    REAL(create_compute_pipelines, vkCreateComputePipelines) REAL(create_graphics_pipelines, vkCreateGraphicsPipelines)
#undef REAL
} R;
#include "vsync_types_under_test.inc"
bool device_fns_ok(const Device&) { return true; }
std::mutex g_mu;
vkext::Registry g_ext;
std::atomic<bool> g_failed{false}, g_drawing{false};
std::atomic<uint32_t> g_overlay_vk{0};
std::atomic<VkDevice> g_overlay_device{VK_NULL_HANDLE}, g_swap_device{VK_NULL_HANDLE};
std::atomic<HMODULE> g_vulkan{nullptr};
std::atomic<HWND> g_hwnd{reinterpret_cast<HWND>(1)};
std::atomic<uint64_t> g_presents{0}, g_frames{0}, g_swapchain_count{0}, g_last_draw_ms{0}, g_overlay_changes{0};
std::atomic<uint32_t> g_swap_count{0}, g_width{0}, g_height{0}, g_format{0}, g_colorspace{0}, g_pre_demand{0};
std::atomic<float> g_dpi{1};
std::atomic<double> g_frame_ms{0};
VkInstance g_instance{};
std::map<VkDevice, Device*> g_devices;
std::map<VkSwapchainKHR, Swap> g_swaps;
std::vector<Swap> g_retired_swaps;
std::map<VkSurfaceKHR, HWND> g_surfaces;
Device* g_dev = nullptr;
uint64_t g_frame_serial = 0;
bool g_frame_covered = false, g_logged_draw = false;
uint32_t g_fault_code = 0;
void* g_fault_addr = nullptr;
uint32_t wait_calls = 0, upload_wait_calls = 0, idle_calls = 0, present_calls = 0, overlay_submits = 0, fence_status_polls = 0, timeout_call = 1;
uint64_t max_timeout = 0;
bool timeout_wait = false, hold_async_upload_fence = false, result_only = false, window_visible = true, defer_present_waits = false;
bool custom_results = false, leave_presults_untouched = false;
VkResult next_present = VK_SUCCESS, next_present_first = VK_SUCCESS, next_present_second = VK_SUCCESS, create_result = VK_SUCCESS;
std::map<VkSemaphore, bool> signalled;
size_t live_signals = 0;
std::vector<VkSemaphore> last_present_waits;
std::vector<VkDescriptorSet> sampled_descriptors;
VkSwapchainKHR next_swap = VK_NULL_HANDLE, stalled_swap = VK_NULL_HANDLE;
VkFence stalled_fence = VK_NULL_HANDLE, lost_submit_fence = VK_NULL_HANDLE;
VkSemaphore promised_signal = VK_NULL_HANDLE; // submitted signal; the GPU hasn't executed it yet
std::map<VkFence, bool> submitted_fences;
std::map<VkFence, bool> upload_fences;
bool any_upload_fence() {
    return std::any_of(upload_fences.begin(), upload_fences.end(), [](const auto& kv) { return kv.second; });
}
std::map<VkSemaphore, bool> restore_pending; // queued signal, not necessarily executed when the hook returns
bool in_destroy = false, pre_only = false, reject_recovery = false;
VkResult draw_error = VK_SUCCESS;
unsigned recoveries = 0;
uintptr_t next_swap_id = 101;
uint32_t create_calls = 0;
VkImageUsageFlags extra_usage = 0;
ImTextureData cached_image;
ImTextureID cached_id = ImTextureID_Invalid;
uint32_t window_frames = 0;
ImGui_ImplVulkan_Functions driver;
bool fail(int, const char*, const char*, ...) { g_failed = true; g_ext.stop_polling(); return false; }
void check_vk(VkResult r) { if (r < 0) { g_failed = true; vkmem::stop_on_error(r); } }
bool overlay_budget(uint64_t, uint32_t) { return true; }
void overlay_state(uint32_t state, VkDevice d, const char*) { g_overlay_vk = state; g_overlay_device = d; }
void overlay_guard_stage(overlay_guard::Stage) {}
void overlay_guard_first_draw() {}
void overlay_guard_drawn() { ++guard_drawn_calls; }
void overlay_guard_tools(bool*, bool*) {}
void input_attach(HWND) {}
void input_capture_changed() {}
void input_xinput_game_ready(const char*) {}  // vk.cpp at the first swapchain (greeneye-pad-freeze)
bool wheel_active() { return false; }
void wheel_cancel_undrawable() {}
void announce_failure() {}
void tell_overlay() {}
void graphics_after_present() {}
void fog_shader_after_present() {}
bool compute_patches_on() { return false; }
namespace subsurface {  // subsurface_shader.cpp: off
bool hooks() { return false; }
void after_present() {}
void forget_device(VkDevice) {}
}  // namespace subsurface
void mesh_glow_shader_after_present() {}
bool mesh_glow_shader_on() { return false; }
bool mesh_glow_swap_on() { return false; }
bool surface_shader_on() { return false; }
void surface_shader_after_present() {}
void set_error(const char*) {}
bool imgui_ready() { return ImGui::GetCurrentContext(); }
bool imgui_create(HWND, float) { return true; }
bool want_draw() { return !pre_only; }
void refresh_display_scale(const Swap&) {}
VkImageUsageFlags supported_extra_usage(VkDevice, VkSurfaceKHR) { return extra_usage; }
void adopt_device(VkDevice) {}
void notify_gone(VkDevice, VkSwapchainKHR) {}
namespace dpi { float scale_of(uint32_t, float) { return 1; } }
struct DeviceOps final : vkext::Ops {
    Device& d;
    explicit DeviceOps(Device& x) : d(x) {}
    VkDevice device() const override { return d.device; }
    bool create_view(const VkImageViewCreateInfo&, VkImageView*) override { return false; }
    void destroy_view(VkImageView) override {}
    uint64_t add_texture(VkImageView, VkImageLayout) override { return 0; }
    void remove_texture(uint64_t) override {}
};
vk_present::QueueUse present_queue(Device&, VkQueue, uint32_t* family) { *family = 0; return vk_present::QueueUse::drawable; }
bool run_pre_overlay(VkQueue, const VkPresentInfoKHR* p, VkSemaphore* sem) {
    if (!g_pre_demand) return false;
    for (uint32_t i = 0; i < p->waitSemaphoreCount; ++i) signalled[p->pWaitSemaphores[i]] = false;
    *sem = reinterpret_cast<VkSemaphore>(uintptr_t{9}); signalled[*sem] = true; return true;
}
bool build_frame(float width, float height, float) {
    ImGuiIO& io = ImGui::GetIO(); io.DisplaySize = {width, height}; io.DeltaTime = 1.f / 60;
    ImGui_ImplVulkan_NewFrame(); ImGui::NewFrame();
    if (window_visible) {
        ImGui::SetNextWindowPos({20, 20}); ImGui::SetNextWindowSize({160, 120});
        ImGui::Begin("persistent mod window", nullptr, ImGuiWindowFlags_NoSavedSettings);
        ImGui::TextUnformatted("mod frame handler"); ImGui::Image(cached_image.GetTexRef(), {16, 16});
        ImGui::End(); ++window_frames;
    }
    ImGui::Render();
    return true;
}
#include "vsync_upload_under_test.inc"
#include "vsync_loader_under_test.inc"
#include "vsync_resources_under_test.inc"
#include "vsync_backend_under_test.inc"
#include "vsync_draw_under_test.inc"
#include "vsync_hooks_under_test.inc"
bool guarded_draw(VkQueue q, const VkPresentInfoKHR* p, VkSemaphore* wait, uint64_t t, bool covered, bool*) {
    std::lock_guard lk(g_mu); g_frame_serial = 0; g_frame_covered = covered;
    bool drew = false;
    try { drew = draw(q, p, wait, t); } catch (VkResult) {}
    g_ext.end_frame(false); g_drawing = false; return drew;
}
void guarded_collect_external() {}
#include "vsync_result_under_test.inc"
#include "vsync_present_under_test.inc"
VkResult VKAPI_CALL hk_create_device(VkPhysicalDevice, const VkDeviceCreateInfo*, const VkAllocationCallbacks*, VkDevice*) { return VK_SUCCESS; }
void VKAPI_CALL hk_destroy_device(VkDevice, const VkAllocationCallbacks*) {}
void VKAPI_CALL hk_get_queue(VkDevice, uint32_t, uint32_t, VkQueue*) {}
void VKAPI_CALL hk_get_queue2(VkDevice, const VkDeviceQueueInfo2*, VkQueue*) {}
VkResult VKAPI_CALL hk_create_surface(VkInstance, const VkWin32SurfaceCreateInfoKHR*, const VkAllocationCallbacks*, VkSurfaceKHR*) { return VK_SUCCESS; }
VkResult VKAPI_CALL hk_create_instance(const VkInstanceCreateInfo*, const VkAllocationCallbacks*, VkInstance*) { return VK_SUCCESS; }
void VKAPI_CALL hk_destroy_instance(VkInstance, const VkAllocationCallbacks*) {}
VkResult VKAPI_CALL hk_create_shader_module(VkDevice, const VkShaderModuleCreateInfo*, const VkAllocationCallbacks*, VkShaderModule*) { return VK_SUCCESS; }
void VKAPI_CALL hk_destroy_shader_module(VkDevice, VkShaderModule, const VkAllocationCallbacks*) {}
VkResult VKAPI_CALL hk_create_compute_pipelines(VkDevice, VkPipelineCache, uint32_t, const VkComputePipelineCreateInfo*, const VkAllocationCallbacks*, VkPipeline*) { return VK_SUCCESS; }
VkResult VKAPI_CALL hk_create_graphics_pipelines(VkDevice, VkPipelineCache, uint32_t, const VkGraphicsPipelineCreateInfo*, const VkAllocationCallbacks*, VkPipeline*) { return VK_SUCCESS; }
#include "vsync_dispatch_under_test.inc"

VkResult VKAPI_CALL wait(VkDevice, uint32_t count, const VkFence* fences, VkBool32, uint64_t timeout) {
    ++wait_calls;
    max_timeout = std::max(max_timeout, timeout);
    check(timeout <= (in_destroy ? 10000000000ull : 100000000ull), "every wait has the deadline for its path");
    for (uint32_t i = 0; i < count; ++i) {
        check(submitted_fences[fences[i]], "never wait on an unsubmitted or already completed fence");
        if (upload_fences[fences[i]]) {
            ++upload_wait_calls;
            check(in_destroy, "async upload never calls vkWaitForFences during present");
        }
    }
    if (lost_submit_fence && std::find(fences, fences + count, lost_submit_fence) != fences + count) {
        lost_submit_fence = VK_NULL_HANDLE; return VK_ERROR_DEVICE_LOST;
    }
    if (stalled_fence && std::find(fences, fences + count, stalled_fence) != fences + count) {
        if (timeout <= 100000000ull) return VK_TIMEOUT;
        stalled_fence = VK_NULL_HANDLE; // completes on the longer destroy wait (also lets the base's infinite wait terminate)
    }
    if (timeout_wait && wait_calls == timeout_call) return VK_TIMEOUT;
    for (uint32_t i = 0; i < count; ++i) {
        submitted_fences[fences[i]] = false;
        upload_fences[fences[i]] = false;
    }
    return VK_SUCCESS; // eventual completion lets broken base finish instead of hanging the test
}
VkResult VKAPI_CALL fence_status_driver(VkDevice, VkFence fence) {
    ++fence_status_polls;
    if (!upload_fences[fence]) return VK_SUCCESS;
    if (hold_async_upload_fence) return VK_NOT_READY;
    upload_fences[fence] = false;
    submitted_fences[fence] = false;
    return VK_SUCCESS;
}
VkResult VKAPI_CALL idle_driver(VkQueue) {
    ++idle_calls;
    upload_fences.clear();
    return VK_SUCCESS;
}
VkResult VKAPI_CALL submit_driver(VkQueue q, uint32_t count, const VkSubmitInfo* infos, VkFence fence) {
    for (uint32_t j = 0; j < count; ++j) {
        const auto& i = infos[j];
        const bool recovery = !i.commandBufferCount && i.waitSemaphoreCount;
        if (recovery) {
            ++recoveries;
            check(q == info().Queue && i.waitSemaphoreCount == 1 && i.pWaitDstStageMask && !fence, "recovery is one unfenced empty submit on the presenting queue");
            if (reject_recovery) return VK_ERROR_OUT_OF_HOST_MEMORY;
        }
        if (draw_error != VK_SUCCESS && i.commandBufferCount && fence && i.signalSemaphoreCount) {
            if (draw_error == VK_ERROR_DEVICE_LOST) { submitted_fences[fence] = true; lost_submit_fence = fence; }
            return draw_error;
        }
        if (fence) submitted_fences[fence] = true;
        if (i.commandBufferCount && !i.signalSemaphoreCount) {
            check(fence != VK_NULL_HANDLE, "async texture upload always submits with a slot fence");
            upload_fences[fence] = true;
        }
        for (uint32_t n = 0; n < i.waitSemaphoreCount; ++n) {
            check(signalled[i.pWaitSemaphores[n]] || i.pWaitSemaphores[n] == promised_signal, "a wait references a submitted signal");
            if (i.pWaitSemaphores[n] == promised_signal) promised_signal = VK_NULL_HANDLE;
            signalled[i.pWaitSemaphores[n]] = false;
        }
        for (uint32_t n = 0; n < i.signalSemaphoreCount; ++n) {
            check(!signalled[i.pSignalSemaphores[n]] && !restore_pending[i.pSignalSemaphores[n]], "never re-signal an unconsumed retired present semaphore");
            if (stalled_swap && i.commandBufferCount && fence) { stalled_fence = fence; promised_signal = i.pSignalSemaphores[n]; }
            else if (recovery) restore_pending[i.pSignalSemaphores[n]] = true;
            else signalled[i.pSignalSemaphores[n]] = true;
            if (!recovery) ++overlay_submits;
        }
    }
    return VK_SUCCESS;
}
VkResult VKAPI_CALL present_driver(VkQueue, const VkPresentInfoKHR* p) {
    ++present_calls; last_present_waits.assign(p->pWaitSemaphores, p->pWaitSemaphores + p->waitSemaphoreCount);
    if (next_present == VK_ERROR_OUT_OF_DEVICE_MEMORY || next_present == VK_ERROR_OUT_OF_HOST_MEMORY) return next_present; // no wait enqueued; image still acquired
    for (auto sem : last_present_waits) {
        check(signalled[sem] || restore_pending[sem], "present wait references an available or already submitted signal");
        restore_pending[sem] = false;
        // OUT_OF_DATE still enqueues this wait. Defer its execution until orderly device teardown in these cases;
        // an overlay submit fence (earlier than present) can already be signalled in the meantime.
        if (next_present >= 0 &&
            (!defer_present_waits || sem == reinterpret_cast<VkSemaphore>(uintptr_t{7})))
            signalled[sem] = false;
    }
    if (p->pResults && !leave_presults_untouched) {
        p->pResults[0] = custom_results ? next_present_first : next_present;
        if (p->swapchainCount == 2) p->pResults[1] = next_present_second;
    }
    return next_present; // aggregate agrees with the worst per-swapchain result
}
VkResult VKAPI_CALL images(VkDevice, VkSwapchainKHR sc, uint32_t* n, VkImage* out) {
    *n = 3;
    if (out) for (uint32_t i = 0; i < 3; ++i) out[i] = reinterpret_cast<VkImage>(reinterpret_cast<uintptr_t>(sc) * 10 + i);
    return VK_SUCCESS;
}
VkResult VKAPI_CALL command_buffers(VkDevice, const VkCommandBufferAllocateInfo* a, VkCommandBuffer* out) {
    for (uint32_t i = 0; i < a->commandBufferCount; ++i) out[i] = handle<VkCommandBuffer>();
    return VK_SUCCESS;
}
void VKAPI_CALL free_buffers(VkDevice d, VkCommandPool, uint32_t n, const VkCommandBuffer* buffers) {
    for (uint32_t i = 0; i < n; ++i) destroy(d, buffers[i], nullptr);
}
void VKAPI_CALL destroy_semaphore(VkDevice d, VkSemaphore sem, const VkAllocationCallbacks* a) {
    check(!signalled[sem], "swapchain recreation never destroys a semaphore with an unconsumed present wait");
    --live_signals;
    destroy(d, sem, a);
}
VkResult VKAPI_CALL create_swap(VkDevice, const VkSwapchainCreateInfoKHR*, const VkAllocationCallbacks*, VkSwapchainKHR* out) {
    ++create_calls;
    if (create_result == VK_SUCCESS) *out = next_swap;
    return create_result;
}
void VKAPI_CALL destroy_swap(VkDevice, VkSwapchainKHR sc, const VkAllocationCallbacks*) {
    check(!stalled_fence || sc != stalled_swap, "driver must not destroy an image still used by the overlay draw (VUID-01282)");
}
PFN_vkVoidFunction VKAPI_CALL gdpa(VkDevice, const char* name) {
#define RETURN(n, f) if (std::strcmp(name, #n) == 0) return reinterpret_cast<PFN_vkVoidFunction>(f);
    RETURN(vkQueueWaitIdle, idle_driver) RETURN(vkQueueSubmit, submit_driver) RETURN(vkWaitForFences, wait) RETURN(vkGetFenceStatus, fence_status_driver)
    RETURN(vkCreateSwapchainKHR, create_swap) RETURN(vkDestroySwapchainKHR, destroy_swap) RETURN(vkQueuePresentKHR, present_driver)
#define BACKEND(n) RETURN(n, driver.pfn_##n)
    IMGUI_VULKAN_FUNC_MAP(BACKEND)
#undef BACKEND
#undef RETURN
    return nullptr;
}
PFN_vkVoidFunction VKAPI_CALL gipa(VkInstance, const char* name) {
    if (std::strcmp(name, "vkGetDeviceProcAddr") == 0) return reinterpret_cast<PFN_vkVoidFunction>(gdpa);
    return gdpa(info().Device, name);
}
void game_destroy(Device& d, VkSwapchainKHR sc) {
    in_destroy = true; hk_destroy_swapchain(d.device, sc, nullptr); in_destroy = false;
}
void initialize(Device& d) {
    submitted_fences.clear(); upload_fences.clear(); fence_in_flight.clear(); restore_pending.clear(); recoveries = 0; promised_signal = VK_NULL_HANDLE;
    hold_async_upload_fence = false; upload_in_flight = false; fence_status_polls = 0;
    ImGui::CreateContext(); functions(); driver = ImGuiImplVulkanFuncs; reset(0);
    driver.pfn_vkGetBufferMemoryRequirements = +[](VkDevice, VkBuffer, VkMemoryRequirements* r) { *r = {4 * 1024 * 1024, 64, 3}; };
    driver.pfn_vkDestroyFence = +[](VkDevice dev, VkFence f, const VkAllocationCallbacks* a) {
        check(!f || !upload_fences[f], "never destroy an in-flight upload fence");
        upload_fences.erase(f);
        destroy<VkFence>(dev, f, a);
    };
    driver.pfn_vkAllocateDescriptorSets = +[](VkDevice, const VkDescriptorSetAllocateInfo*, VkDescriptorSet* out) {
        *out = reinterpret_cast<VkDescriptorSet>(++next_handle); return VK_SUCCESS; // pool-owned, distinct atlas/image IDs
    };
    driver.pfn_vkCmdBindDescriptorSets = +[](VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint32_t,
                                           uint32_t count, const VkDescriptorSet* sets, uint32_t, const uint32_t*) {
        sampled_descriptors.insert(sampled_descriptors.end(), sets, sets + count);
    };
    ImGui::GetIO().IniFilename = nullptr;
    g_failed = false; g_ext.forget_device(nullptr, d.device, "test reset");
    g_dev = &d; d.device = info().Device; d.instance = info().Instance; d.physical = info().PhysicalDevice; d.gdpa = gdpa;
#define INIT(n) d.fn.n = &Noop<PFN_##n>::call;
    INIT(vkGetSwapchainImagesKHR) INIT(vkCreateImageView) INIT(vkDestroyImageView) INIT(vkCreateRenderPass)
    INIT(vkDestroyRenderPass) INIT(vkCreateFramebuffer) INIT(vkDestroyFramebuffer) INIT(vkCreateCommandPool)
    INIT(vkDestroyCommandPool) INIT(vkAllocateCommandBuffers) INIT(vkFreeCommandBuffers) INIT(vkBeginCommandBuffer)
    INIT(vkEndCommandBuffer) INIT(vkResetCommandBuffer) INIT(vkCmdBeginRenderPass) INIT(vkCmdEndRenderPass)
    INIT(vkQueueSubmit) INIT(vkCreateFence) INIT(vkDestroyFence) INIT(vkWaitForFences) INIT(vkResetFences)
    INIT(vkCreateSemaphore) INIT(vkDestroySemaphore) INIT(vkDeviceWaitIdle) INIT(vkGetFenceStatus) INIT(vkCmdPipelineBarrier)
#undef INIT
#define CREATE(n, h, i) d.fn.n = &create<h, i>;
    CREATE(vkCreateImageView, VkImageView, VkImageViewCreateInfo) CREATE(vkCreateRenderPass, VkRenderPass, VkRenderPassCreateInfo)
    CREATE(vkCreateFramebuffer, VkFramebuffer, VkFramebufferCreateInfo) CREATE(vkCreateCommandPool, VkCommandPool, VkCommandPoolCreateInfo)
    CREATE(vkCreateFence, VkFence, VkFenceCreateInfo)
    d.fn.vkCreateSemaphore = +[](VkDevice dev, const VkSemaphoreCreateInfo* ci, const VkAllocationCallbacks* a, VkSemaphore* sem) {
        const VkResult r = create(dev, ci, a, sem);
        if (r == VK_SUCCESS) ++live_signals;
        return r;
    };
#undef CREATE
    d.fn.vkDestroyImageView = destroy<VkImageView>; d.fn.vkDestroyRenderPass = destroy<VkRenderPass>;
    d.fn.vkDestroyFramebuffer = destroy<VkFramebuffer>; d.fn.vkDestroyCommandPool = destroy<VkCommandPool>;
    d.fn.vkDestroyFence = destroy<VkFence>; d.fn.vkDestroySemaphore = destroy_semaphore;
    d.fn.vkGetSwapchainImagesKHR = images; d.fn.vkAllocateCommandBuffers = command_buffers; d.fn.vkFreeCommandBuffers = free_buffers;
    d.fn.vkQueueSubmit = submit_driver; d.fn.vkWaitForFences = wait; d.fn.vkGetFenceStatus = fence_status_driver;
    g_devices[d.device] = &d;
    R.gdpa = gdpa; R.gipa = gipa; R.create_swapchain = create_swap; R.destroy_swapchain = destroy_swap; R.present = present_driver;
    auto device_resolver = reinterpret_cast<PFN_vkGetDeviceProcAddr>(hk_gipa(d.instance, "vkGetDeviceProcAddr"));
    check(device_resolver == hk_gdpa, "instance dispatch hands out the wrapped device resolver");
    check(device_resolver(d.device, "vkCreateSwapchainKHR") == reinterpret_cast<PFN_vkVoidFunction>(hk_create_swapchain), "instance-to-device dispatch intercepts recreates");
    check(hk_gipa(d.instance, "vkCreateSwapchainKHR") == reinterpret_cast<PFN_vkVoidFunction>(hk_create_swapchain), "direct instance dispatch intercepts recreates");
    check(ImGui_ImplVulkan_LoadFunctions(VK_API_VERSION_1_0, imgui_loader), "production ImGui loader loads fake device functions");
    cached_image.Create(ImTextureFormat_RGBA32, 16, 16); cached_image.SetStatus(ImTextureStatus_WantCreate);
    ImGui::RegisterUserTexture(&cached_image);
    cached_id = ImTextureID_Invalid; window_frames = present_calls = overlay_submits = idle_calls = wait_calls = upload_wait_calls = 0;
    timeout_call = 1; max_timeout = 0; window_visible = true; result_only = false; defer_present_waits = false;
    pre_only = false; custom_results = false; leave_presults_untouched = false;
    next_present_first = VK_SUCCESS; next_present_second = VK_SUCCESS; create_result = VK_SUCCESS;
    suboptimal_logs = 0; pause_logs = 0; guard_drawn_calls = 0;
    mesh::initialize();
}
VkSwapchainKHR recreate(Device& d, VkSwapchainKHR old, bool hooked = true, bool shared = false) {
    VkSwapchainCreateInfoKHR ci{VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR};
    ci.oldSwapchain = old; ci.presentMode = old ? VK_PRESENT_MODE_IMMEDIATE_KHR : VK_PRESENT_MODE_FIFO_KHR;
    if (shared) ci.presentMode = VK_PRESENT_MODE_SHARED_DEMAND_REFRESH_KHR;
    ci.imageFormat = VK_FORMAT_R8G8B8A8_UNORM; ci.imageExtent = {1920, 1080}; ci.minImageCount = 3;
    ci.imageUsage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
    next_swap = reinterpret_cast<VkSwapchainKHR>(next_swap_id++);
    VkSwapchainKHR out{};
    if (hooked) {
        auto create = reinterpret_cast<PFN_vkCreateSwapchainKHR>(hk_gdpa(d.device, "vkCreateSwapchainKHR"));
        check(create == hk_create_swapchain, "Windows device dispatch returns Kiln's recreate hook");
        create(d.device, &ci, nullptr, &out);
    } else create_swap(d.device, &ci, nullptr, &out);
    return out;
}
void present(VkSwapchainKHR swap, uint32_t index = 0) {
    VkSemaphore game = reinterpret_cast<VkSemaphore>(uintptr_t{7}); signalled[game] = true;
    VkPresentInfoKHR p{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR}; p.swapchainCount = 1; p.pSwapchains = &swap; p.pImageIndices = &index;
    p.waitSemaphoreCount = 1; p.pWaitSemaphores = &game;
    VkResult per_swapchain = VK_SUCCESS; if (result_only) p.pResults = &per_swapchain;
    auto hooked = reinterpret_cast<PFN_vkQueuePresentKHR>(hk_gdpa(info().Device, "vkQueuePresentKHR"));
    check(hooked == hk_present, "Windows device dispatch returns Kiln's present hook");
    const auto frames_before = window_frames, submits_before = overlay_submits; sampled_descriptors.clear();
    hooked(info().Queue, &p);
    if (window_frames > frames_before && overlay_submits > submits_before)
        check(std::find(sampled_descriptors.begin(), sampled_descriptors.end(), reinterpret_cast<VkDescriptorSet>(cached_image.TexID)) != sampled_descriptors.end(),
              "the real ImGui mod window binds its long-lived cached image descriptor");
    if (cached_id == ImTextureID_Invalid && cached_image.TexID != ImTextureID_Invalid) cached_id = cached_image.TexID;
    check(cached_id == ImTextureID_Invalid || cached_image.TexID == cached_id, "cached LoadImage descriptor remains valid without mod reload");
}
template<class D> void free_retained_semaphores(D& d) {
    if constexpr (requires { d.retired_semaphores; })
        for (auto sem : d.retired_semaphores) { signalled[sem] = false; destroy_semaphore(d.device, sem, nullptr); }
    if constexpr (requires { d.retired_signals; })
        for (const auto& signal : d.retired_signals) destroy_semaphore(d.device, signal.sem, nullptr);
    if constexpr (requires { d.upload_wait; }) if (d.upload_wait) destroy(d.device, d.upload_wait, nullptr);
}
void cleanup(Device& d) {
    timeout_wait = false; hold_async_upload_fence = false;
    in_destroy = true;
    ImGui_ImplVulkan_DestroyTexture(&cached_image); ImGui::UnregisterUserTexture(&cached_image); cached_image.DestroyPixels();
    if (d.imgui_vk) ImGui_ImplVulkan_Shutdown();
    in_destroy = false;
    check(!any_upload_fence(), "teardown drains all in-flight upload fences before freeing slots");
    upload_fences.clear(); fence_in_flight.clear(); upload_in_flight = false; signalled.clear();
    for (auto& [key, swap] : g_swaps) destroy_swap_resources(d, swap, true);
    for (auto& swap : g_retired_swaps) destroy_swap_resources(d, swap, true);
    free_retained_semaphores(d);
    g_swaps.clear(); g_retired_swaps.clear(); g_devices.clear();
    mesh::cleanup();
    if (d.imgui_pass) destroy(d.device, d.imgui_pass, nullptr);
    if (d.pool) destroy(d.device, d.pool, nullptr);
    ImGui::DestroyContext(); g_dev = nullptr; failed = false;
    check(live.empty(), "recreate regression frees every owned GPU object at orderly game device teardown"); live.clear();
}
void additional_scenarios() {
    {
        Device d; initialize(d); next_present = VK_SUCCESS; hold_async_upload_fence = true;
        auto swap = recreate(d, VK_NULL_HANDLE);
        present(swap);
        check(!g_failed && any_upload_fence(), "async upload keeps running without disabling the overlay while fence is unsignalled");
        check(idle_calls == 0 && upload_wait_calls == 0, "async upload never calls vkQueueWaitIdle or vkWaitForFences during present");
        present(swap); present(swap);
        const auto in_flight_live = live.size();
        check(!g_failed && any_upload_fence() && fence_status_polls > 0 && present_calls == 3 && overlay_submits == 3,
              "backgrounded slow upload fence across frames keeps overlay alive and polls fence status");
        hold_async_upload_fence = false;
        present(swap);
        check(!g_failed && !any_upload_fence() && live.size() < in_flight_live && present_calls == 4 && overlay_submits == 4,
              "slow upload retires staging resources cleanly once its fence signals");
        check(idle_calls == 0 && upload_wait_calls == 0, "full slow-then-signalled upload lifecycle never blocks on idle or upload wait");
        cleanup(d);
    }
    {
        Device d; initialize(d); next_present = VK_SUCCESS; timeout_wait = false;
        auto swap = recreate(d, VK_NULL_HANDLE);
        for (uint32_t i = 0; i < 12; ++i) present(swap, i % 3);
        const auto steady = live.size();
        for (uint32_t i = 0; i < 600; ++i) { window_visible = i % 2; present(swap, i % 3); }
        check(live.size() == steady && overlay_submits == 612 && mesh::draws == 612,
              "600 menu/window toggles do not leak a fence, upload, mesh, semaphore or draw buffer");
        check(idle_calls == 0 && !g_failed, "normal repeated mod drawing never uses queue idle or disables the overlay");
        timeout_wait = true; timeout_call = wait_calls + 1; const auto submitted = overlay_submits;
        present(swap);
        check(!g_failed && overlay_submits == submitted && present_calls == 613,
              "a frame-fence timeout skips only that overlay frame and still presents");
        timeout_wait = false; present(swap);
        check(overlay_submits == submitted + 1, "a later completed frame resumes the overlay after a bounded frame wait");
        cleanup(d);
    }
    {
        Device d; initialize(d); next_present = VK_ERROR_OUT_OF_DATE_KHR; next_present_second = VK_SUBOPTIMAL_KHR; timeout_wait = false;
        VkSwapchainKHR swaps[] = {recreate(d, VK_NULL_HANDLE), recreate(d, VK_NULL_HANDLE)};
        const uint32_t indices[] = {0, 0}; VkResult results[2]{};
        VkPresentInfoKHR p{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
        p.swapchainCount = 2; p.pSwapchains = swaps; p.pImageIndices = indices; p.pResults = results;
        hk_present(info().Queue, &p);
        check(!g_swaps.at(swaps[0]).drawable && g_swaps.at(swaps[1]).drawable,
              "one OUT_OF_DATE surface does not disable a SUBOPTIMAL sibling in the same present");
        cleanup(d);
    }
    {
        Device d; initialize(d); next_present = VK_SUBOPTIMAL_KHR; next_present_second = VK_SUCCESS; timeout_wait = false;
        VkSwapchainKHR swaps[] = {recreate(d, VK_NULL_HANDLE), recreate(d, VK_NULL_HANDLE)};
        const uint32_t indices[] = {0, 0}; VkResult results[2]{};
        VkPresentInfoKHR p{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
        p.swapchainCount = 2; p.pSwapchains = swaps; p.pImageIndices = indices; p.pResults = results;
        hk_present(info().Queue, &p);
        check(g_swaps.at(swaps[0]).drawable && g_swaps.at(swaps[1]).drawable && suboptimal_logs == 1,
              "aggregate VK_SUBOPTIMAL_KHR keeps both SUBOPTIMAL and SUCCESS siblings drawable");
        cleanup(d);
    }
    {
        Device d; initialize(d); custom_results = true;
        next_present = VK_SUBOPTIMAL_KHR; next_present_first = VK_SUCCESS; next_present_second = VK_SUBOPTIMAL_KHR;
        VkSwapchainKHR swaps[] = {recreate(d, VK_NULL_HANDLE), recreate(d, VK_NULL_HANDLE)};
        const uint32_t indices[] = {0, 0}; VkResult results[2]{};
        VkPresentInfoKHR p{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
        p.swapchainCount = 2; p.pSwapchains = swaps; p.pImageIndices = indices; p.pResults = results;
        hk_present(info().Queue, &p);
        check(g_swaps.at(swaps[0]).drawable && g_swaps.at(swaps[1]).drawable && suboptimal_logs == 1 && guard_drawn_calls == 1,
              "mixed {VK_SUCCESS, VK_SUBOPTIMAL_KHR} logs suboptimal only for the second swapchain");
        next_present_first = VK_SUBOPTIMAL_KHR; next_present_second = VK_SUCCESS;
        hk_present(info().Queue, &p);
        check(g_swaps.at(swaps[0]).drawable && g_swaps.at(swaps[1]).drawable && suboptimal_logs == 2 && guard_drawn_calls == 2,
              "first swapchain still logs suboptimal once when it later becomes suboptimal");
        cleanup(d);
    }
    {
        Device d; initialize(d); custom_results = true;
        next_present = VK_ERROR_OUT_OF_DATE_KHR; next_present_first = VK_ERROR_OUT_OF_DATE_KHR; next_present_second = VK_SUCCESS;
        VkSwapchainKHR swaps[] = {recreate(d, VK_NULL_HANDLE), recreate(d, VK_NULL_HANDLE)};
        const uint32_t indices[] = {0, 0}; VkResult results[2]{};
        VkPresentInfoKHR p{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
        p.swapchainCount = 2; p.pSwapchains = swaps; p.pImageIndices = indices; p.pResults = results;
        hk_present(info().Queue, &p);
        check(!g_swaps.at(swaps[0]).drawable && g_swaps.at(swaps[1]).drawable && !recoveries && !guard_drawn_calls,
              "mixed {OUT_OF_DATE, VK_SUCCESS} pauses only the failing swapchain and does not restore waits");
        cleanup(d);
    }
    {
        Device d; initialize(d); custom_results = true;
        next_present = VK_ERROR_OUT_OF_DATE_KHR; next_present_first = VK_SUBOPTIMAL_KHR; next_present_second = VK_ERROR_OUT_OF_DATE_KHR;
        VkSwapchainKHR swaps[] = {recreate(d, VK_NULL_HANDLE), recreate(d, VK_NULL_HANDLE)};
        const uint32_t indices[] = {0, 0}; VkResult results[2]{};
        VkPresentInfoKHR p{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
        p.swapchainCount = 2; p.pSwapchains = swaps; p.pImageIndices = indices; p.pResults = results;
        hk_present(info().Queue, &p);
        check(g_swaps.at(swaps[0]).drawable && !g_swaps.at(swaps[1]).drawable && suboptimal_logs == 1 && !recoveries && !guard_drawn_calls,
              "mixed {SUBOPTIMAL, OUT_OF_DATE} keeps the suboptimal drawn swapchain active and pauses only the failing sibling");
        cleanup(d);
    }
    for (VkResult dev_err : {VK_ERROR_OUT_OF_HOST_MEMORY, VK_ERROR_OUT_OF_DEVICE_MEMORY, VK_ERROR_DEVICE_LOST, VK_ERROR_UNKNOWN}) {
        Device d; initialize(d); next_present = dev_err; leave_presults_untouched = true;
        VkSwapchainKHR swaps[] = {recreate(d, VK_NULL_HANDLE), recreate(d, VK_NULL_HANDLE)};
        const uint32_t indices[] = {0, 0};
        VkResult stale_results[2] = {VK_SUCCESS, VK_SUCCESS};
        VkSemaphore game = reinterpret_cast<VkSemaphore>(uintptr_t{7}); signalled[game] = true;
        VkPresentInfoKHR p{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
        p.swapchainCount = 2; p.pSwapchains = swaps; p.pImageIndices = indices;
        p.waitSemaphoreCount = 1; p.pWaitSemaphores = &game; p.pResults = stale_results;
        hk_present(info().Queue, &p);
        const bool expect_oom = (dev_err == VK_ERROR_OUT_OF_HOST_MEMORY || dev_err == VK_ERROR_OUT_OF_DEVICE_MEMORY);
        check(!g_swaps.at(swaps[0]).drawable && !g_swaps.at(swaps[1]).drawable,
              "device-wide or unlisted present errors ignore uninitialized pResults and pause all swapchains");
        check(recoveries == (expect_oom ? 1u : 0u) && !guard_drawn_calls,
              "only OOM restores present waits when pResults is ignored");
        cleanup(d);
    }
    for (bool per_swapchain : {false, true}) {
        Device d; initialize(d); next_present = static_cast<VkResult>(1000999000); result_only = per_swapchain;
        auto sc = recreate(d, VK_NULL_HANDLE);
        present(sc, 0); present(sc, 1);
        check(g_swaps.at(sc).drawable && overlay_submits == 2 && guard_drawn_calls == 2 && suboptimal_logs == 0 && pause_logs == 0,
              "unknown positive VkResult > 0 keeps drawing without suboptimal/pause warning");
        cleanup(d);
    }
    {
        Device d; initialize(d); custom_results = true;
        next_present = static_cast<VkResult>(1000999000);
        next_present_first = VK_SUBOPTIMAL_KHR;
        next_present_second = static_cast<VkResult>(1000999000);
        VkSwapchainKHR swaps[] = {recreate(d, VK_NULL_HANDLE), recreate(d, VK_NULL_HANDLE)};
        const uint32_t indices[] = {0, 0}; VkResult results[2]{};
        VkPresentInfoKHR p{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
        p.swapchainCount = 2; p.pSwapchains = swaps; p.pImageIndices = indices; p.pResults = results;
        hk_present(info().Queue, &p);
        check(g_swaps.at(swaps[0]).drawable && g_swaps.at(swaps[1]).drawable &&
                  suboptimal_logs == 1 && pause_logs == 0 && guard_drawn_calls == 1,
              "multi-swapchain positive unknown VkResult uses pResults safely");
        cleanup(d);
    }
    {
        Device d; initialize(d); next_present = VK_SUCCESS; timeout_wait = false;
        auto swap = recreate(d, VK_NULL_HANDLE, true, true);
        present(swap); present(swap); // shared-present images need not be reacquired
        check(overlay_submits == 0, "do not assume a shared-present image was reacquired before reusing its semaphore");
        cleanup(d);
    }
    for (bool retire_first : {false, true}) {
        Device d; initialize(d); timeout_wait = false; next_present = VK_ERROR_OUT_OF_DEVICE_MEMORY;
        stalled_swap = recreate(d, VK_NULL_HANDLE);
        present(stalled_swap); // game rendering complete; Kiln alone still has GPU work using the image
        check(stalled_fence && present_calls == 1, "driver rejected the present after the overlay submit");
        check(restore_pending[reinterpret_cast<VkSemaphore>(uintptr_t{7})], "non-enqueued OOM queues a signal for the original game wait without waiting for GPU completion");
        // There is no pending WSI operation to wait for. The game abandons its acquired image.
        if (retire_first) {
            recreate(d, stalled_swap);
            check(g_failed && stalled_fence && max_timeout <= 100000000ull, "recreate keeps the submitted fence after 100 ms");
        }
        game_destroy(d, stalled_swap);
        check(!stalled_fence && max_timeout >= 1000000000ull, "actual destroy waits for even an already retired image draw");
        stalled_fence = VK_NULL_HANDLE; stalled_swap = VK_NULL_HANDLE;
        cleanup(d);
    }
    for (bool early : {false, true}) for (bool reject : {false, true}) {
        Device d; initialize(d); auto sc = recreate(d, VK_NULL_HANDLE); uint32_t index = 0;
        const VkSemaphore waits[] = {reinterpret_cast<VkSemaphore>(uintptr_t{7}), reinterpret_cast<VkSemaphore>(uintptr_t{8})};
        for (auto sem : waits) signalled[sem] = true;
        VkPresentInfoKHR p{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR}; p.pSwapchains = &sc; p.swapchainCount = 1; p.pImageIndices = &index;
        p.pWaitSemaphores = waits; p.waitSemaphoreCount = 2;
        g_pre_demand = 1; pre_only = early; reject_recovery = reject; next_present = VK_ERROR_OUT_OF_HOST_MEMORY;
        check(hk_present(info().Queue, &p) == next_present && recoveries == 1, "one recovery attempt preserves the actual present error");
        g_pre_demand = 0; pre_only = reject_recovery = false;
        if (!reject) { next_present = VK_SUCCESS; hk_present(info().Queue, &p); } // retry without re-signalling either game semaphore
        cleanup(d);
    }
    check(recovery_warnings == 1, "failed semaphore restoration is logged once and not retried");
    for (auto result : {VK_ERROR_SURFACE_LOST_KHR, VK_ERROR_FULL_SCREEN_EXCLUSIVE_MODE_LOST_EXT,
                        VK_ERROR_PRESENT_TIMING_QUEUE_FULL_EXT, VK_ERROR_DEVICE_LOST}) {
        Device d; initialize(d); next_present = result; auto sc = recreate(d, VK_NULL_HANDLE); present(sc);
        check(!recoveries, "never enqueue a second semaphore wait after an enqueued error or device loss"); cleanup(d);
    }
    for (auto error : {VK_ERROR_OUT_OF_DEVICE_MEMORY, VK_ERROR_DEVICE_LOST}) {
        Device d; initialize(d); next_present = VK_SUCCESS; auto sc = recreate(d, VK_NULL_HANDLE);
        present(sc); draw_error = error; present(sc); draw_error = VK_SUCCESS;
        const auto calls = wait_calls; game_destroy(d, sc);
        if (error == VK_ERROR_OUT_OF_DEVICE_MEMORY)
            check(g_failed && calls == wait_calls, "destroy skips a previously used fence whose last submit failed after reset");
        else check(!lost_submit_fence && wait_calls == calls + 1, "device-lost submit counts as pending for object lifetime until waited");
        lost_submit_fence = VK_NULL_HANDLE;
        cleanup(d);
    }
    for (bool reacquire : {true, false}) {
        Device d; initialize(d); next_present = VK_SUCCESS; timeout_wait = false;
        auto swap = recreate(d, VK_NULL_HANDLE);
        size_t peak = 0;
        for (unsigned i = 0; i < 180; ++i) {
            // Without a second acquire no frame fence proves the prior generation is off screen.
            defer_present_waits = true;
            present(swap);
            if (reacquire) {
                // The successor image's acquire completed. This queue's preceding presents on this
                // surface consumed their waits. Its next present wait may still be outstanding.
                for (auto& [sem, pending] : signalled) pending = false;
                present(swap);
            }
            peak = std::max(peak, live_signals);
            auto old = swap; swap = recreate(d, old); game_destroy(d, old);
        }
        check(peak <= (reacquire ? 4u : 128u), "retired presentation resources are bounded across 180 actual recreates");
        if (reacquire) check(!g_failed && overlay_submits == 360, "ordinary recreation keeps drawing cached mod resources indefinitely");
        else check(present_calls == 180, "an unproven resize storm never stops game presentation");
        cleanup(d);
    }
    for (VkResult result : {VK_ERROR_OUT_OF_DATE_KHR, VK_SUBOPTIMAL_KHR}) {
        Device d; initialize(d); next_present = result; timeout_wait = false;
        defer_present_waits = (result == VK_SUBOPTIMAL_KHR);
        auto swap = recreate(d, VK_NULL_HANDLE); present(swap);
        // Do not wait for another acquire/present to consume the old semaphore before destroying the old swapchain.
        game_destroy(d, swap);
        next_present = VK_SUCCESS; defer_present_waits = false;
        auto fresh = recreate(d, VK_NULL_HANDLE); present(fresh);
        check(!g_failed && mesh::draws == 2, "destroy immediately after OUT_OF_DATE or SUBOPTIMAL retains semaphores and the mod's mesh");
        cleanup(d);
    }
    {
        Device d; initialize(d); next_present = VK_SUCCESS; timeout_wait = false;
        auto swap = recreate(d, VK_NULL_HANDLE); present(swap); const auto submitted = overlay_submits;
        extra_usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT; create_calls = 0;
        create_result = VK_ERROR_INITIALIZATION_FAILED;
        check(!recreate(d, swap), "driver can reject an oldSwapchain replacement");
        check(create_calls == 1, "never retry a failed create with an already retired oldSwapchain");
        extra_usage = 0;
        present(swap, 1); // another image acquired before retirement
        check(overlay_submits == submitted && !g_swaps.at(swap).drawable,
              "oldSwapchain is retired even when creation of its replacement fails");
        cleanup(d);
    }
    {
        Device d; initialize(d); next_present = VK_SUCCESS; timeout_wait = false;
        auto swap = recreate(d, VK_NULL_HANDLE); present(swap);
        check(!ensure_pool(d, 1) && g_failed, "queue-family change fails open rather than waiting for device idle inside present");
        present(swap); check(present_calls == 2, "presentation continues after the overlay declines queue-family migration");
        cleanup(d);
    }
}
void scenarios() {
    for (bool bypass : {false, true}) for (bool pending : {false, true}) {
        Device d; initialize(d); next_present = VK_SUCCESS; timeout_wait = false;
        defer_present_waits = !bypass && !pending;
        auto old = recreate(d, VK_NULL_HANDLE); present(old);
        check(window_frames == 1 && mesh::draws == 1 && overlay_submits == 1 && cached_id != ImTextureID_Invalid,
              "a real mod window, uploaded cached image and production faces drew before recreation");
        wait_calls = 0; timeout_wait = pending;
        const auto logs = swap_logs;
        auto replacement = recreate(d, old, !bypass);
        if (!bypass) check(swap_logs == logs + 1, "one swapchain diagnostic per hooked recreate");
        if (bypass) {
            const auto warnings = destroy_warnings;
            game_destroy(d, old);
            if (pending) check(destroy_warnings == warnings + 1 && max_timeout == 5000000000ull && !g_retired_swaps.empty(),
                               "final timeout is reported once and overlay resources remain quarantined");
        }
        check(wait_calls <= 1, "recreate/destroy gives up after one bounded fence wait");
        if (pending) check(g_failed, "pending old overlay frame disables drawing instead of freezing recreation");
        timeout_wait = false; present(replacement);
        check(present_calls == 2, "presentation continues with a different present mode or a missed create");
        if (!bypass && !pending) check(window_frames == 2 && mesh::draws == 2, "cached mod window/image/face resources draw through a normal recreation");
        if (bypass || pending) check(last_present_waits == std::vector<VkSemaphore>{reinterpret_cast<VkSemaphore>(uintptr_t{7})}, "undrawable replacement presents using the game's original semaphore");
        cleanup(d);
    }
    for (VkResult result : {VK_ERROR_OUT_OF_DATE_KHR, VK_ERROR_SURFACE_LOST_KHR, VK_ERROR_DEVICE_LOST})
        for (bool per_swapchain : {false, true}) {
            if (result == VK_ERROR_DEVICE_LOST && per_swapchain) continue;
            Device d; initialize(d); timeout_wait = false; next_present = result; result_only = per_swapchain;
            auto old = recreate(d, VK_NULL_HANDLE); present(old);
            check(!g_swaps.at(old).drawable && guard_drawn_calls == 0, "OUT_OF_DATE/SURFACE_LOST/DEVICE_LOST pauses drawing on the target until recreation");
            // Do not fake reacquisition of this image: a real acquire would certify its prior present wait completed.
            next_present = VK_SUCCESS; wait_calls = 0;
            auto replacement = recreate(d, old); present(replacement);
            check(window_frames == 2 && mesh::draws == 2 && present_calls == 2 && guard_drawn_calls == 1,
                  "fresh swapchain resumes the held mod window/image/faces after present error and recreation");
            cleanup(d);
        }
    // kiln#216: Wine/Proton (winevulkan) may return VK_SUBOPTIMAL_KHR indefinitely without recreating the swapchain,
    // including during startup before any overlay frame wants to draw. Presentation still succeeded and released image
    // ownership on each reacquire, so the overlay must keep drawing without waiting for swapchain recreation.
    for (bool per_swapchain : {false, true}) {
        Device d; initialize(d); timeout_wait = false; next_present = VK_SUBOPTIMAL_KHR; result_only = per_swapchain;
        auto sc = recreate(d, VK_NULL_HANDLE);
        pre_only = true;
        present(sc, 0); // first suboptimal present happens while nothing wants to draw (startup splash)
        check(g_swaps.at(sc).drawable && guard_drawn_calls == 0, "VK_SUBOPTIMAL_KHR before first draw does not disable the swapchain");
        pre_only = false;
        for (uint32_t f = 0; f < 30; ++f) present(sc, f % 3);
        check(!g_failed && g_swaps.at(sc).drawable && window_frames == 30 && mesh::draws == 30 && overlay_submits == 30 && guard_drawn_calls == 30,
              "sustained VK_SUBOPTIMAL_KHR continues drawing cached mod window/image/faces without swapchain recreation");
        check(suboptimal_logs == 1, "VK_SUBOPTIMAL_KHR is logged at most once per swapchain");
        // Recreation after sustained VK_SUBOPTIMAL_KHR still works cleanly when the user or game later recreates.
        next_present = VK_SUCCESS;
        auto replacement = recreate(d, sc); present(replacement, 0);
        check(!g_failed && window_frames == 31 && mesh::draws == 31 && present_calls == 32 && guard_drawn_calls == 31,
              "recreation after sustained VK_SUBOPTIMAL_KHR continues drawing cleanly");
        cleanup(d);
    }
}
void dispatch_spec_checks() {
    auto saved_gipa = R.gipa.load();
    auto saved_gdpa = R.gdpa.load();
    auto saved_ci = R.create_instance.load();
    auto saved_di = R.destroy_instance.load();
    auto saved_present = R.present.load();

    // Null underlying resolvers must not crash.
    R.gipa = nullptr; R.gdpa = nullptr;
    check(hk_gipa(info().Instance, "vkGetInstanceProcAddr") == nullptr, "hk_gipa handles null underlying R.gipa");
    check(hk_gdpa(info().Device, "vkQueuePresentKHR") == nullptr, "hk_gdpa handles null underlying R.gdpa");

    static auto dummy_fn = +[]() {};
    static auto fake_enum_inst = +[](uint32_t*) -> VkResult { return VK_SUCCESS; };
    static auto fake_di = +[](VkInstance, const VkAllocationCallbacks*) {};
    // Non-compliant underlying resolvers returning non-null for every name to verify Kiln's spec guards.
    R.gipa = +[](VkInstance, const char* name) -> PFN_vkVoidFunction {
        if (!name) return nullptr;
        if (std::strcmp(name, "vkEnumerateInstanceVersion") == 0)
            return reinterpret_cast<PFN_vkVoidFunction>(fake_enum_inst);
        if (std::strcmp(name, "vkDestroyInstance") == 0)
            return reinterpret_cast<PFN_vkVoidFunction>(fake_di);
        return reinterpret_cast<PFN_vkVoidFunction>(dummy_fn);
    };
    R.gdpa = +[](VkDevice, const char* name) -> PFN_vkVoidFunction {
        return name ? reinterpret_cast<PFN_vkVoidFunction>(dummy_fn) : nullptr;
    };
    R.create_instance = nullptr;
    R.destroy_instance = nullptr;
    R.present = nullptr;

    check(hk_gipa(info().Instance, nullptr) == nullptr, "hk_gipa handles null name");
    check(hk_gdpa(info().Device, nullptr) == nullptr, "hk_gdpa handles null name");
    check(hk_gdpa(VK_NULL_HANDLE, "vkQueuePresentKHR") == nullptr, "hk_gdpa handles null device");

    check(hk_gipa(VK_NULL_HANDLE, "vkGetInstanceProcAddr") == reinterpret_cast<PFN_vkVoidFunction>(hk_gipa),
          "vkGetInstanceProcAddr(NULL, vkGetInstanceProcAddr) returns wrapped gipa");
    check(hk_gipa(VK_NULL_HANDLE, "vkCreateInstance") == reinterpret_cast<PFN_vkVoidFunction>(hk_create_instance),
          "vkGetInstanceProcAddr(NULL, vkCreateInstance) returns wrapped create_instance");
    check(hk_gipa(VK_NULL_HANDLE, "vkEnumerateInstanceVersion") == reinterpret_cast<PFN_vkVoidFunction>(fake_enum_inst),
          "vkGetInstanceProcAddr(NULL, vkEnumerateInstanceVersion) passes through global command");
    check(hk_gipa(VK_NULL_HANDLE, "vkDestroyInstance") == nullptr,
          "vkGetInstanceProcAddr(NULL, vkDestroyInstance) returns NULL");
    check(hk_gipa(VK_NULL_HANDLE, "vkGetDeviceProcAddr") == nullptr,
          "vkGetInstanceProcAddr(NULL, vkGetDeviceProcAddr) returns NULL");
    check(hk_gipa(VK_NULL_HANDLE, "vkCreateDevice") == nullptr,
          "vkGetInstanceProcAddr(NULL, vkCreateDevice) returns NULL");
    check(hk_gipa(VK_NULL_HANDLE, "vkQueuePresentKHR") == nullptr && R.present.load() == nullptr,
          "vkGetInstanceProcAddr(NULL, vkQueuePresentKHR) returns NULL without populating R.present");

    check(hk_gipa(info().Instance, "vkDestroyInstance") == reinterpret_cast<PFN_vkVoidFunction>(hk_destroy_instance),
          "vkGetInstanceProcAddr(inst, vkDestroyInstance) returns wrapped destroy_instance");
    check(R.destroy_instance.load() == fake_di,
          "vkGetInstanceProcAddr(inst, vkDestroyInstance) records real destroy_instance");

    check(hk_gdpa(info().Device, "vkDestroyInstance") == nullptr,
          "vkGetDeviceProcAddr(dev, vkDestroyInstance) returns NULL per Vulkan spec");
    check(hk_gdpa(info().Device, "vkCreateInstance") == nullptr,
          "vkGetDeviceProcAddr(dev, vkCreateInstance) returns NULL per Vulkan spec");
    check(hk_gdpa(info().Device, "vkGetInstanceProcAddr") == nullptr,
          "vkGetDeviceProcAddr(dev, vkGetInstanceProcAddr) returns NULL per Vulkan spec");
    check(hk_gdpa(info().Device, "vkCreateDevice") == nullptr,
          "vkGetDeviceProcAddr(dev, vkCreateDevice) returns NULL per Vulkan spec");
    check(hk_gdpa(info().Device, "vkCreateWin32SurfaceKHR") == nullptr,
          "vkGetDeviceProcAddr(dev, vkCreateWin32SurfaceKHR) returns NULL per Vulkan spec");
    check(hk_gdpa(info().Device, "vkGetDeviceProcAddr") == reinterpret_cast<PFN_vkVoidFunction>(hk_gdpa),
          "vkGetDeviceProcAddr(dev, vkGetDeviceProcAddr) returns wrapped gdpa");

    R.gipa = saved_gipa; R.gdpa = saved_gdpa;
    R.create_instance = saved_ci; R.destroy_instance = saved_di; R.present = saved_present;
}
} // namespace bridge
int main() {
    bridge::scenarios(); bridge::additional_scenarios(); bridge::dispatch_spec_checks();
    std::printf("vk_vsync: %d checks, %d failures\n", checks, errors);
    return errors ? 1 : 0;
}
