// SPDX-License-Identifier: MIT
// Host test of transparent materials' Vulkan hooks (surface_shader.cpp) over a fake driver, a fake kiln.internal.vfx.surface table
// and a temporary kiln/state folder (fog_host/windows.h stands in for Windows calls). The graft itself is kiln.vfx's and has its own
// tests (tools/vfxcook/tests/test_surface.py); here the fake table answers as kiln.vfx would. Each case runs in its own forked child
// process because the hooks hold process-wide state (the switch is read once).
#include <sys/wait.h>
#include <unistd.h>

#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <iterator>
#include <string>
#include <vector>

#include "../surface_shader.cpp"
#include "../mesh_glow_shader.h"
#include "mesh_glow_fixture.h"

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
std::vector<std::string> g_log;
void logf(int, const char* fmt, ...) {
    char b[2048];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    g_log.push_back(b);
}
int g_json_surface = -1;  // kiln.json "ui": {"surfacePatch": ...}: -1 absent, 0 false, 1 true
int chat_env_switch(const char* name) {
    char env[8]{};
    const DWORD n = GetEnvironmentVariableA(name, env, sizeof env);
    return n != 1 ? -1 : env[0] == '1' ? 1 : env[0] == '0' ? 0 : -1;
}
bool chat_kiln_json_option(const char* key, bool fallback) {
    return std::string(key) == "surfacePatch" && g_json_surface >= 0 ? g_json_surface == 1 : fallback;
}
bool vk_install() { return true; }  // the swap asks for it when overlays are wanted with the glow off
uint64_t vk_presents() { return 0; }
}  // namespace kui

namespace {
namespace fs = std::filesystem;
using namespace kui;

fs::path g_state;
int g_failed = 0;
#define EXPECT(cond)                                                              \
    do {                                                                          \
        if (!(cond)) {                                                            \
            ++g_failed;                                                           \
            std::printf("  FAIL line %d: %s\n", __LINE__, #cond);                 \
        }                                                                         \
    } while (0)

KilnResult KILN_CALL fake_path(int32_t kind, char* buffer, size_t capacity, size_t* out_len) {
    if (kind != KILN_PATH_STATE) return KILN_ERR_NOT_FOUND;
    const std::string s = g_state.string();
    *out_len = s.size();
    if (!buffer || capacity < s.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buffer, s.data(), s.size());
    return KILN_OK;
}

std::string text_of(const fs::path& p) {
    std::ifstream in(p, std::ios::binary);
    return in ? std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>()) : std::string("(none)");
}

unsigned logged(const std::string& part) {
    unsigned n = 0;
    for (const auto& line : g_log) n += line.find(part) != std::string::npos;
    return n;
}

constexpr uint32_t inst(uint32_t wc, uint32_t op) { return (wc << 16) | op; }

// The head the candidate test reads: a Fragment entry point and a 40-byte record array (or not), then a function.
std::vector<uint32_t> spv(bool fragment = true, uint32_t stride = 40, uint32_t salt = 0) {
    std::vector<uint32_t> w = {0x07230203u, 0x00010500u, 0u, 16u, 0u};
    w.insert(w.end(), {inst(2, 17), 1});                                     // OpCapability Shader
    w.insert(w.end(), {inst(3, 14), 0, 1});                                  // OpMemoryModel Logical GLSL450
    w.insert(w.end(), {inst(5, 15), fragment ? 4u : 0u, 2, 0x6e69616du, 0});  // OpEntryPoint Fragment|Vertex %2 "main"
    w.insert(w.end(), {inst(4, 71), 5, 6, stride});                          // OpDecorate %5 ArrayStride <stride>
    w.insert(w.end(), {inst(4, 43), 6, 7, salt});                            // OpConstant (varies the hash)
    w.insert(w.end(), {inst(5, 54), 3, 2, 0, 4});                            // OpFunction
    w.insert(w.end(), {inst(2, 248), 8, inst(1, 253), inst(1, 56)});         // OpLabel, OpReturn, OpFunctionEnd
    return w;
}
constexpr uint32_t kGraftMark = 0x4b494c4eu;  // what the fake graft appends ("KILN")
std::vector<uint32_t> grafted_of(const std::vector<uint32_t>& w, uint32_t hooks = 1) {
    std::vector<uint32_t> g = w;
    g.push_back(kGraftMark);
    g.push_back(hooks);
    return g;
}
bool is_grafted(const std::vector<uint32_t>& w) { return w.size() >= 2 && w[w.size() - 2] == kGraftMark; }

// ---- Fake kiln.internal.vfx.surface ----
struct Vfx {
    uint64_t bytes = 4096;     // the module's size; 0: none this start
    uint32_t hooks = 1;        // which hooks the module holds (changes the grafted result)
    KilnResult verdict = KILN_OK;
    std::string why = "fine";
    uint32_t version = KILN_VFX_SURFACE_INTERNAL_VERSION;
    bool too_small_once = false;
    std::vector<uint32_t> not_grid_salts;
    unsigned grafts = 0, statuses = 0;
    struct Report { uint32_t state, reason; std::string why; };
    std::vector<Report> reports;
} V;

KilnResult KILN_CALL v_status(KilnVfxSurfaceStatus* out) {
    ++V.statuses;
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    out->cases = V.bytes ? 2 : 0;
    out->hooks = V.bytes ? 1 : 0;
    out->bytes = V.bytes;
    return KILN_OK;
}
KilnResult KILN_CALL v_graft(const uint32_t* fs, size_t words, uint32_t* out, size_t cap, size_t* out_words, char* why, size_t why_cap) {
    ++V.grafts;
    *out_words = 0;
    std::snprintf(why, why_cap, "%s", V.why.c_str());
    const std::vector<uint32_t> in(fs, fs + words);
    for (uint32_t s : V.not_grid_salts)
        if (in.size() > 22 && in[22] == s) return KILN_ERR_NOT_FOUND;  // spv()'s salt word
    if (!V.bytes) return KILN_ERR_UNAVAILABLE;
    if (V.verdict != KILN_OK) return V.verdict;
    const std::vector<uint32_t> g = grafted_of(in, V.hooks);
    *out_words = g.size();
    if (V.too_small_once) {
        V.too_small_once = false;
        *out_words = cap + 7;  // says it needs more than it does: the caller asks again with that room
        return KILN_ERR_BUFFER_TOO_SMALL;
    }
    if (!out || cap < g.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(out, g.data(), g.size() * 4);
    return KILN_OK;
}
void KILN_CALL v_report(uint32_t state, uint32_t reason, const char* why) { V.reports.push_back({state, reason, why ? why : ""}); }
KilnVfxSurfaceInternalApi g_table = {{sizeof(KilnVfxSurfaceInternalApi), KILN_VFX_SURFACE_INTERNAL_VERSION}, &v_status, &v_graft, &v_report};
bool g_vfx_present = true;

const void* KILN_CALL fake_service(KilnStr name, uint32_t min_version) {
    if (!g_vfx_present || std::string(name.ptr, name.len) != KILN_VFX_SURFACE_INTERNAL_SERVICE) return nullptr;
    g_table.header.version = V.version;
    return min_version <= V.version ? &g_table : nullptr;
}

unsigned reported(uint32_t state, uint32_t reason = UINT32_MAX, const std::string& part = {}) {
    unsigned n = 0;
    for (const auto& r : V.reports)
        n += r.state == state && (reason == UINT32_MAX || r.reason == reason) && r.why.find(part) != std::string::npos;
    return n;
}

std::string key_record(const std::vector<uint32_t>& original, const std::vector<uint32_t>& grafted) {
    char b[96];
    std::snprintf(b, sizeof b, "%zu-%016llx-%016llx v%u", original.size() * 4,
                  static_cast<unsigned long long>(fnv64(original.data(), original.size() * 4)),
                  static_cast<unsigned long long>(fnv64(grafted.data(), grafted.size() * 4)), kGraftVersion);
    return b;
}

// ---- Fake Vulkan driver ----
struct Driver {
    struct ModuleCall { std::vector<uint32_t> code; VkShaderModule handle; VkResult result; };
    struct PipeCall { std::vector<VkShaderModule> modules; std::string marker, glow_marker; VkResult result; };
    std::vector<ModuleCall> modules;
    std::vector<PipeCall> pipelines;
    std::vector<VkShaderModule> destroyed_modules;
    std::vector<VkPipeline> destroyed_pipelines;
    std::function<VkResult(const std::vector<uint32_t>&)> module_result = [](const std::vector<uint32_t>&) { return VK_SUCCESS; };
    std::function<VkResult(size_t call, uint32_t count, VkPipeline* out)> pipeline_result =
        [](size_t call, uint32_t count, VkPipeline* out) {
            for (uint32_t i = 0; i < count; ++i)
                out[i] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x9000 + call * 16 + i));
            return VK_SUCCESS;
        };
    uint64_t next = 0x1000;
    VkShaderModule forced_next_handle = VK_NULL_HANDLE;
} D;

const VkDevice kDev = reinterpret_cast<VkDevice>(static_cast<uintptr_t>(0xD000));
const VkDevice kDev2 = reinterpret_cast<VkDevice>(static_cast<uintptr_t>(0xE000));
VkShaderModule mk_mod(uint64_t v) { return reinterpret_cast<VkShaderModule>(static_cast<uintptr_t>(v)); }

VkResult fake_create_module(VkDevice, const VkShaderModuleCreateInfo* info, const VkAllocationCallbacks*, VkShaderModule* out) {
    std::vector<uint32_t> code(info->codeSize / 4);
    std::memcpy(code.data(), info->pCode, info->codeSize);
    const VkResult r = D.module_result(code);
    if (r == VK_SUCCESS) {
        if (D.forced_next_handle != VK_NULL_HANDLE) {
            *out = D.forced_next_handle;
            D.forced_next_handle = VK_NULL_HANDLE;
        } else {
            *out = mk_mod(D.next += 16);
        }
    } else {
        *out = VK_NULL_HANDLE;
    }
    D.modules.push_back({code, *out, r});
    return r;
}

VkResult VKAPI_CALL fake_create_pipelines(VkDevice, VkPipelineCache, uint32_t count, const VkGraphicsPipelineCreateInfo* infos,
                                          const VkAllocationCallbacks*, VkPipeline* out) {
    const size_t call = D.pipelines.size();
    std::vector<VkShaderModule> mods;
    for (uint32_t i = 0; i < count; ++i)
        for (uint32_t s = 0; s < infos[i].stageCount; ++s) mods.push_back(infos[i].pStages[s].module);
    const std::string marker = text_of(g_state / "surface-patch.trying");
    const VkResult r = D.pipeline_result(call, count, out);
    D.pipelines.push_back({mods, marker, text_of(g_state / "mesh-glow-patch.trying"), r});
    return r;
}

void fake_destroy_module(VkDevice, VkShaderModule m, const VkAllocationCallbacks*) { D.destroyed_modules.push_back(m); }
void fake_destroy_pipeline(VkDevice, VkPipeline p, const VkAllocationCallbacks*) { D.destroyed_pipelines.push_back(p); }

PFN_vkVoidFunction fake_gdpa(VkDevice, const char* name) {
    if (!std::strcmp(name, "vkDestroyShaderModule")) return reinterpret_cast<PFN_vkVoidFunction>(&fake_destroy_module);
    if (!std::strcmp(name, "vkDestroyPipeline")) return reinterpret_cast<PFN_vkVoidFunction>(&fake_destroy_pipeline);
    return nullptr;
}

// vk.cpp nests the two graphics layers. Only the mixed case enables mesh glow.
const MeshGlowReal kGlow = {&fake_create_module, &fake_create_pipelines, &fake_gdpa};
VkResult VKAPI_CALL glow_layer(VkDevice dev, VkPipelineCache cache, uint32_t count, const VkGraphicsPipelineCreateInfo* infos,
                               const VkAllocationCallbacks* allocator, VkPipeline* out) {
    return mesh_glow_create_graphics_pipelines(kGlow, dev, cache, count, infos, allocator, out);
}
const SurfaceReal kReal = {&fake_create_module, &glow_layer, &fake_gdpa};

VkShaderModuleCreateInfo info_of(const std::vector<uint32_t>& w) {
    VkShaderModuleCreateInfo i{};
    i.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
    i.codeSize = w.size() * 4;
    i.pCode = w.data();
    return i;
}

// As vk.cpp's hk_create_shader_module, without fog.
VkResult create_module_via_hook(const std::vector<uint32_t>& code, VkShaderModule* out_mod, VkDevice dev = kDev) {
    const VkShaderModuleCreateInfo info = info_of(code);
    VkResult r = VK_SUCCESS;
    if (mesh_glow_swap_on() && mesh_glow_create_shader_module(kGlow, dev, &info, nullptr, out_mod, &r)) return r;
    if (surface_shader_on() && surface_create_shader_module(kReal, dev, &info, nullptr, out_mod, &r)) return r;
    r = fake_create_module(dev, &info, nullptr, out_mod);
    if (r == VK_SUCCESS && out_mod && *out_mod != VK_NULL_HANDLE && surface_shader_on()) surface_destroy_shader_module(dev, *out_mod);
    return r;
}

VkResult create_pipe_via_hook(const std::vector<VkShaderModule>& mods, std::vector<VkPipeline>& out_pipes, VkDevice dev = kDev,
                              VkPipelineCreateFlags first_flags = 0, const void* first_next = nullptr) {
    std::vector<VkPipelineShaderStageCreateInfo> stages(mods.size());
    std::vector<VkGraphicsPipelineCreateInfo> cis(mods.size());
    for (size_t i = 0; i < mods.size(); ++i) {
        stages[i] = {};
        stages[i].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
        stages[i].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
        stages[i].module = mods[i];
        cis[i] = {};
        cis[i].sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO;
        if (!i) {
            cis[i].flags = first_flags;
            cis[i].pNext = first_next;
        }
        cis[i].stageCount = 1;
        cis[i].pStages = &stages[i];
    }
    return surface_create_graphics_pipelines(kReal, dev, VK_NULL_HANDLE, static_cast<uint32_t>(cis.size()), cis.data(), nullptr,
                                             out_pipes.data());
}

void presents(unsigned n) {
    for (unsigned i = 0; i < n; ++i) surface_shader_after_present();
}

// ---- Cases ----
void case_switch_env() {
    setenv("KILN_SURFACE_PATCH", "0", 1);
    EXPECT(!surface_shader_on());
    EXPECT(logged("off (KILN_SURFACE_PATCH=0)") == 1);
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.size() == 1 && D.modules[0].code == w);
    EXPECT(V.grafts == 0 && V.statuses == 0);
    // the switch is told to kiln.vfx once, from a present (never while a library loads)
    presents(3);
    EXPECT(V.reports.size() == 1 && reported(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_POLICY, "KILN_SURFACE_PATCH=0") == 1);
}

void case_switch_json() {
    g_json_surface = 0;
    EXPECT(!surface_shader_on() && logged("off (kiln.json ui.surfacePatch)") == 1);
    presents(2);
    EXPECT(reported(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_POLICY, "kiln.json ui.surfacePatch") == 1);
}

void case_switch_env_over_json() {
    g_json_surface = 0;
    setenv("KILN_SURFACE_PATCH", "1", 1);
    EXPECT(surface_shader_on() && logged("on (kiln.json") == 1);
}

void case_switch_overlay() {
    g_overlay_mode = OverlayMode::drawing_off;
    g_overlay_reason = "KILN_UI_OVERLAY=0";
    EXPECT(!surface_shader_on() && logged("Kiln's overlay hooks are off: KILN_UI_OVERLAY=0") == 1);
    // A present before kiln.vfx registers cannot consume the only notification. ui.cpp's on_ready runs even without a present.
    g_vfx_present = false;
    surface_shader_after_present();
    g_vfx_present = true;
    surface_shader_ready();
    EXPECT(reported(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_POLICY, "KILN_UI_OVERLAY=0") == 1);
}

void case_grafted_runs() {
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    EXPECT(D.modules.size() == 1 && D.modules[0].code == grafted_of(w));
    EXPECT(V.grafts == 1 && reported(KILN_VFX_SURFACE_GRAFTED) == 1);
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS);
    EXPECT(D.pipelines.size() == 1 && D.pipelines[0].marker == key_record(w, grafted_of(w)) + "\n");
    EXPECT(!fs::exists(g_state / "surface-patch.trying") && !fs::exists(g_state / "surface-patch.off"));
    EXPECT(reported(KILN_VFX_SURFACE_RUNS) == 1 && logged("runs the transparent materials' hooks") == 1);
    // the same shader again (another pipeline's copy): no second graft, no second GRAFTED
    VkShaderModule m2 = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m2) == VK_SUCCESS && is_grafted(D.modules.back().code) && V.grafts == 1);
    EXPECT(reported(KILN_VFX_SURFACE_GRAFTED) == 1);
    // a shader that is no candidate goes straight through: no copy, no table, no marker
    const unsigned statuses = V.statuses;
    for (const auto& other : {spv(false), spv(true, 32)}) {
        VkShaderModule mo = VK_NULL_HANDLE;
        EXPECT(create_module_via_hook(other, &mo) == VK_SUCCESS && D.modules.back().code == other);
        EXPECT(create_pipe_via_hook({mo}, pipes) == VK_SUCCESS && D.pipelines.back().marker == "(none)");
    }
    EXPECT(V.statuses == statuses && V.grafts == 1);
}

void case_not_grid_asked_once() {
    V.not_grid_salts = {9};
    const auto w = spv(true, 40, 9);
    for (int i = 0; i < 3; ++i) {
        VkShaderModule m = VK_NULL_HANDLE;
        EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.back().code == w);
    }
    EXPECT(V.grafts == 1 && V.reports.empty());
}

void case_many_modules() {
    VkShaderModule m = VK_NULL_HANDLE;
    for (uint32_t salt = 1; salt <= 65; ++salt) {
        V.not_grid_salts.push_back(salt);
        EXPECT(create_module_via_hook(spv(true, 40, salt), &m) == VK_SUCCESS && !is_grafted(D.modules.back().code));
    }
    EXPECT(create_module_via_hook(spv(), &m) == VK_SUCCESS && is_grafted(D.modules.back().code));
}

void case_live_handles() {
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(spv(), &m) == VK_SUCCESS && is_grafted(D.modules.back().code));
    for (int i = 0; i < 65; ++i) {
        VkShaderModule another = VK_NULL_HANDLE;
        EXPECT(create_module_via_hook(spv(), &another) == VK_SUCCESS);
    }
    std::vector<VkPipeline> pipes(1);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS && D.pipelines.back().marker != "(none)");
}

void case_no_module_this_start() {
    V.bytes = 0;
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.back().code == w);
    EXPECT(V.grafts == 0 && V.reports.empty());
    // no kiln.vfx at all: the same
    g_vfx_present = false;
    const auto w2 = spv(true, 40, 2);
    EXPECT(create_module_via_hook(w2, &m) == VK_SUCCESS && D.modules.back().code == w2 && V.reports.empty());
}

void case_table_version() {
    V.version = 2;
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.back().code == w);
    EXPECT(create_module_via_hook(spv(true, 40, 3), &m) == VK_SUCCESS);
    EXPECT(V.grafts == 0 && logged("another version (v2") == 1);
}

void case_graft_refused() {
    V.verdict = KILN_ERR_INVALID_ARGUMENT;
    V.why = "the Grid shader stores its colour twice";
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.back().code == w);
    EXPECT(reported(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED, "stores its colour twice") == 1);
    EXPECT(logged("stays as the game made it: the Grid shader stores its colour twice") == 1);
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.back().code == w && V.grafts == 1);  // asked once
    EXPECT(!fs::exists(g_state / "surface-patch.off"));  // the graft's refusal is not the driver's: tried again next start
    presents(kPresentsWatched);
    EXPECT(logged("no Grid shader yet") == 0);  // the game did make one and the row has the refusal
}

void case_buffer_grows() {
    V.too_small_once = true;
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.back().code == grafted_of(w));
    EXPECT(V.grafts == 2);
}

void case_module_refused() {
    D.module_result = [](const std::vector<uint32_t>& code) { return is_grafted(code) ? VK_ERROR_INVALID_SHADER_NV : VK_SUCCESS; };
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && m != VK_NULL_HANDLE);
    EXPECT(D.modules.size() == 2 && is_grafted(D.modules[0].code) && D.modules[1].code == w);
    EXPECT(text_of(g_state / "surface-patch.off") == key_record(w, grafted_of(w)) + "\n");
    EXPECT(reported(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED, "driver refused") == 1);
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS && D.pipelines.back().marker == "(none)");
    // the same shader later this start: the game's, without asking the driver for the grafted one again
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.back().code == w && D.modules.size() == 3);
}

void case_pipeline_refused() {
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && is_grafted(D.modules.back().code));
    D.pipeline_result = [](size_t call, uint32_t count, VkPipeline* out) {
        if (call == 0) {
            out[0] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x7777));  // made, then the second one fails
            return VK_ERROR_UNKNOWN;
        }
        for (uint32_t i = 0; i < count; ++i) out[i] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x9100 + i));
        return VK_SUCCESS;
    };
    std::vector<VkPipeline> pipes(2, reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0xBAD)));
    EXPECT(create_pipe_via_hook({m, m}, pipes) == VK_SUCCESS);
    EXPECT(D.pipelines.size() == 2 && D.pipelines[0].marker != "(none)" && D.pipelines[1].marker == "(none)");
    EXPECT(D.pipelines[1].modules.size() == 2 && D.pipelines[1].modules[0] != m && D.pipelines[1].modules[0] == D.pipelines[1].modules[1]);
    EXPECT(D.modules.back().code == w);  // the fallback's own copy of the game's shader
    EXPECT(D.destroyed_pipelines.size() == 1 && D.destroyed_pipelines[0] == reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x7777)));
    EXPECT(D.destroyed_modules.size() == 1 && D.destroyed_modules[0] == D.pipelines[1].modules[0]);
    EXPECT(pipes[0] == reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x9100)));
    EXPECT(text_of(g_state / "surface-patch.off") == key_record(w, grafted_of(w)) + "\n");
    EXPECT(reported(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED) == 1 && reported(KILN_VFX_SURFACE_RUNS) == 0);
}

void case_device_lost_and_compile_required() {
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    for (VkResult r : {VK_ERROR_DEVICE_LOST, VK_PIPELINE_COMPILE_REQUIRED}) {
        D.pipeline_result = [r](size_t, uint32_t, VkPipeline*) { return r; };
        std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
        EXPECT(create_pipe_via_hook({m}, pipes) == r);
    }
    EXPECT(!fs::exists(g_state / "surface-patch.off") && reported(KILN_VFX_SURFACE_OFF) == 0);
}

void case_crash_marker_then_other_hooks() {
    const auto w = spv();
    // last start ended while compiling with hooks 1 (CRLF and a line of another kind are tolerated)
    {
        std::ofstream t(g_state / "surface-patch.trying", std::ios::binary);
        t << key_record(w, grafted_of(w, 1)) << "\r\nnot a record\n";
    }
    EXPECT(surface_shader_on());
    EXPECT(!fs::exists(g_state / "surface-patch.trying"));
    EXPECT(text_of(g_state / "surface-patch.off") == key_record(w, grafted_of(w, 1)) + "\n");
    EXPECT(logged("the game ended while a pipeline with the grafted Grid shader") == 1);
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.back().code == w);
    EXPECT(reported(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED, "surface-patch.off") == 1);
}

void case_other_hooks_tried_again() {
    const auto w = spv();
    {
        std::ofstream o(g_state / "surface-patch.off", std::ios::binary);
        o << key_record(w, grafted_of(w, 1)) << "\n";
    }
    V.hooks = 2;  // the mods changed since: another grafted shader
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.back().code == grafted_of(w, 2));
    EXPECT(reported(KILN_VFX_SURFACE_OFF) == 0);
}

void case_marker_not_writable() {
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && is_grafted(D.modules.back().code));
    fs::create_directories(g_state / "surface-patch.trying");  // a folder where the marker goes: it can't be written
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS);
    EXPECT(D.pipelines.size() == 1 && D.pipelines[0].modules[0] != m && D.modules.back().code == w);
    EXPECT(logged("surface-patch.trying cannot be written") == 1);
    EXPECT(reported(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED, "cannot be written") == 1);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS && logged("surface-patch.trying cannot be written") == 1);
    EXPECT(!fs::exists(g_state / "surface-patch.off"));
}

void case_handle_reuse_and_device_gone() {
    const auto w = spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && m != VK_NULL_HANDLE);
    surface_destroy_shader_module(kDev, m);
    D.forced_next_handle = m;  // the driver hands the same handle to another shader
    VkShaderModule reused = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(spv(false), &reused) == VK_SUCCESS && reused == m);
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({reused}, pipes) == VK_SUCCESS && D.pipelines.back().marker == "(none)");
    // the module is known per device: another device's handle of the same value is not it, and a gone device forgets its own
    VkShaderModule m2 = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m2, kDev2) == VK_SUCCESS);
    EXPECT(create_pipe_via_hook({m2}, pipes, kDev) == VK_SUCCESS && D.pipelines.back().marker == "(none)");
    surface_device_gone(kDev2);
    EXPECT(create_pipe_via_hook({m2}, pipes, kDev2) == VK_SUCCESS && D.pipelines.back().marker == "(none)");
}

void case_fallback_device_lost() {
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(spv(), &m) == VK_SUCCESS && is_grafted(D.modules.back().code));
    fs::create_directories(g_state / "surface-patch.trying");
    D.module_result = [](const std::vector<uint32_t>&) { return VK_ERROR_DEVICE_LOST; };
    std::vector<VkPipeline> pipes(1, reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0xBAD)));
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_ERROR_DEVICE_LOST);
    EXPECT(D.pipelines.empty() && !pipes[0]); // no unmarked retry on the lost device
}

void case_partial_other_failure() {
    VkShaderModule m = VK_NULL_HANDLE, other = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(spv(), &m) == VK_SUCCESS);
    EXPECT(create_module_via_hook(spv(false), &other) == VK_SUCCESS);
    D.pipeline_result = [](size_t, uint32_t, VkPipeline* out) {
        out[0] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x7777));
        return VK_ERROR_UNKNOWN;  // only the unrelated second pipeline failed
    };
    std::vector<VkPipeline> pipes(2);
    EXPECT(create_pipe_via_hook({m, other}, pipes) == VK_ERROR_UNKNOWN);
    EXPECT(D.pipelines.size() == 1 && D.destroyed_pipelines.empty() && pipes[0] && !pipes[1]);
    EXPECT(!fs::exists(g_state / "surface-patch.off") && !reported(KILN_VFX_SURFACE_OFF));
    EXPECT(reported(KILN_VFX_SURFACE_RUNS) == 1);
}

void case_mixed_variants() {
    unsetenv("KILN_MESH_GLOW_PATCH");
    mesh_glow_shader_start();
    const auto good = spv(), bad = spv(true, 40, 1), glow = mesh_glow_fixture::build_gbuffer_spv();
    VkShaderModule a{}, b{}, g{};
    EXPECT(create_module_via_hook(good, &a) == VK_SUCCESS && is_grafted(D.modules.back().code));
    EXPECT(create_module_via_hook(bad, &b) == VK_SUCCESS && is_grafted(D.modules.back().code));
    EXPECT(create_module_via_hook(glow, &g) == VK_SUCCESS && D.modules.back().code != glow);
    D.pipeline_result = [](size_t call, uint32_t count, VkPipeline* out) {
        for (uint32_t i = 0; i < count; ++i)
            if (call || i != 2) out[i] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x7100 + i));
        return call ? VK_SUCCESS : VK_ERROR_UNKNOWN;
    };
    std::vector<VkPipeline> pipes(3);
    // The initial refusal and subsequent use of the same live handles both keep the other variants.
    for (int n = 0; n < 2; ++n) {
        EXPECT(create_pipe_via_hook({a, g, b}, pipes) == VK_SUCCESS);
        const auto& last = D.pipelines.back();
        EXPECT(last.modules[0] == a && last.modules[1] == g && last.modules[2] != b);
        EXPECT(last.marker == key_record(good, grafted_of(good)) + "\n" && last.glow_marker != "(none)");
        EXPECT(D.modules.back().code == bad && D.destroyed_modules.back() == last.modules[2]);
    }
    EXPECT(D.pipelines.size() == 3 && D.destroyed_pipelines.size() == 2 && D.destroyed_modules.size() == 2);
    EXPECT(text_of(g_state / "surface-patch.off") == key_record(bad, grafted_of(bad)) + "\n");
    EXPECT(reported(KILN_VFX_SURFACE_RUNS) == 1 && reported(KILN_VFX_SURFACE_OFF) == 1);
    EXPECT(mesh_glow_shaders_patched() && !fs::exists(g_state / "mesh-glow-patch.off"));
    EXPECT(!fs::exists(g_state / "surface-patch.trying") && !fs::exists(g_state / "mesh-glow-patch.trying"));
}

void case_early_return_skips_glow() {
    mesh_glow_shader_start();
    VkShaderModule glow{}, grid{};
    const auto w = spv();
    EXPECT(create_module_via_hook(mesh_glow_fixture::build_gbuffer_spv(), &glow) == VK_SUCCESS);
    EXPECT(create_module_via_hook(w, &grid) == VK_SUCCESS);
    D.pipeline_result = [](size_t call, uint32_t, VkPipeline* out) {
        if (!call) return VK_ERROR_UNKNOWN; // Grid failed, driver never attempted glow
        out[0] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x7800));
        out[1] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x7810));
        return VK_SUCCESS;
    };
    std::vector<VkPipeline> pipes(2);
    EXPECT(create_pipe_via_hook({grid, glow}, pipes, kDev, VK_PIPELINE_CREATE_EARLY_RETURN_ON_FAILURE_BIT) == VK_SUCCESS);
    EXPECT(D.pipelines.size() == 2 && D.pipelines.back().modules[0] != grid && D.pipelines.back().modules[1] == glow);
    EXPECT(mesh_glow_shaders_patched() && !fs::exists(g_state / "mesh-glow-patch.off"));
}

void case_early_return_skips_both() {
    mesh_glow_shader_start();
    VkShaderModule other{}, grid{}, glow{};
    EXPECT(create_module_via_hook(spv(false), &other) == VK_SUCCESS);
    EXPECT(create_module_via_hook(spv(), &grid) == VK_SUCCESS);
    EXPECT(create_module_via_hook(mesh_glow_fixture::build_gbuffer_spv(), &glow) == VK_SUCCESS);
    D.pipeline_result = [](size_t, uint32_t, VkPipeline*) { return VK_ERROR_UNKNOWN; };
    const VkPipelineCreateFlags2CreateInfo flags{VK_STRUCTURE_TYPE_PIPELINE_CREATE_FLAGS_2_CREATE_INFO, nullptr,
                                                 VK_PIPELINE_CREATE_2_EARLY_RETURN_ON_FAILURE_BIT};
    std::vector<VkPipeline> pipes(3);
    EXPECT(create_pipe_via_hook({other, grid, glow}, pipes, kDev, 0, &flags) == VK_ERROR_UNKNOWN);
    EXPECT(D.pipelines.size() == 1 && !reported(KILN_VFX_SURFACE_OFF) && !reported(KILN_VFX_SURFACE_RUNS));
    EXPECT(!fs::exists(g_state / "surface-patch.off") && !fs::exists(g_state / "mesh-glow-patch.off"));
}

void case_inner_recreation_failure() {
    mesh_glow_shader_start();
    VkShaderModule glow{}, grid{};
    EXPECT(create_module_via_hook(mesh_glow_fixture::build_gbuffer_spv(), &glow) == VK_SUCCESS);
    EXPECT(create_module_via_hook(spv(), &grid) == VK_SUCCESS);
    fs::create_directories(g_state / "mesh-glow-patch.trying");
    D.module_result = [](const std::vector<uint32_t>&) { return VK_ERROR_OUT_OF_HOST_MEMORY; };
    std::vector<VkPipeline> pipes(2);
    EXPECT(create_pipe_via_hook({glow, grid}, pipes) == VK_ERROR_OUT_OF_HOST_MEMORY);
    EXPECT(D.pipelines.empty() && !pipes[0] && !pipes[1]);
    EXPECT(!fs::exists(g_state / "surface-patch.off") && !reported(KILN_VFX_SURFACE_OFF));
    EXPECT(D.modules.size() == 3); // two patches at setup, then one failed attempt to remake glow
}

void case_compile_required_partial_success() {
    VkShaderModule m{};
    EXPECT(create_module_via_hook(spv(), &m) == VK_SUCCESS);
    D.pipeline_result = [](size_t, uint32_t, VkPipeline* out) {
        out[0] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x7777));
        return VK_PIPELINE_COMPILE_REQUIRED;
    };
    std::vector<VkPipeline> pipes(2);
    EXPECT(create_pipe_via_hook({m, m}, pipes) == VK_PIPELINE_COMPILE_REQUIRED);
    EXPECT(D.pipelines.size() == 1 && pipes[0] && !pipes[1]);
    EXPECT(reported(KILN_VFX_SURFACE_RUNS) == 1 && !reported(KILN_VFX_SURFACE_OFF));
}

void case_watch() {
    const auto w = spv();
    presents(kPresentsWatched - 1);
    EXPECT(logged("no Grid shader yet") == 0);
    presents(1);
    EXPECT(logged("no Grid shader yet") == 1 && V.reports.empty());  // a line only: the row stays pending
    presents(kPresentsWatched);
    EXPECT(logged("no Grid shader yet") == 1);
    VkShaderModule m = VK_NULL_HANDLE;  // the game makes it late: grafted all the same
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && is_grafted(D.modules.back().code));
}

struct Case {
    const char* name;
    void (*run)();
};

bool run_case(const Case& c, const fs::path& work) {
    std::fflush(stdout);
    const pid_t pid = fork();
    if (pid == 0) {
        g_state = work / c.name;
        fs::create_directories(g_state);
        static KilnApi api{};
        api.path = &fake_path;
        api.service = &fake_service;
        g_api = &api;
        unsetenv("KILN_SURFACE_PATCH");
        c.run();
        std::fflush(stdout);
        _exit(g_failed ? 1 : 0);
    }
    int status = 0;
    waitpid(pid, &status, 0);
    const bool ok = WIFEXITED(status) && WEXITSTATUS(status) == 0;
    std::printf("%s %s\n", ok ? "ok  " : "FAIL", c.name);
    return ok;
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 2) {
        std::fprintf(stderr, "usage: surface_shader_test WORK_DIR\n");
        return 2;
    }
    const fs::path work = fs::path(argv[1]) / "surface-shader-state";
    fs::remove_all(work);
    const Case cases[] = {
        {"switch_env", case_switch_env},
        {"switch_json", case_switch_json},
        {"switch_env_over_json", case_switch_env_over_json},
        {"switch_overlay", case_switch_overlay},
        {"many_modules", case_many_modules},
        {"live_handles", case_live_handles},
        {"fallback_device_lost", case_fallback_device_lost},
        {"partial_other_failure", case_partial_other_failure},
        {"mixed_variants", case_mixed_variants},
        {"early_return_skips_glow", case_early_return_skips_glow},
        {"early_return_skips_both", case_early_return_skips_both},
        {"inner_recreation_failure", case_inner_recreation_failure},
        {"compile_required_partial_success", case_compile_required_partial_success},
        {"grafted_runs", case_grafted_runs},
        {"not_grid_asked_once", case_not_grid_asked_once},
        {"no_module_this_start", case_no_module_this_start},
        {"table_version", case_table_version},
        {"graft_refused", case_graft_refused},
        {"buffer_grows", case_buffer_grows},
        {"module_refused", case_module_refused},
        {"pipeline_refused", case_pipeline_refused},
        {"device_lost_and_compile_required", case_device_lost_and_compile_required},
        {"crash_marker_then_other_hooks", case_crash_marker_then_other_hooks},
        {"other_hooks_tried_again", case_other_hooks_tried_again},
        {"marker_not_writable", case_marker_not_writable},
        {"handle_reuse_and_device_gone", case_handle_reuse_and_device_gone},
        {"watch", case_watch},
    };
    unsigned bad = 0;
    for (const Case& c : cases) bad += !run_case(c, work);
    std::printf("surface_shader_test: %zu cases, %u failed\n", sizeof cases / sizeof cases[0], bad);
    return bad ? 1 : 0;
}
