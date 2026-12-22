// SPDX-License-Identifier: MIT
// Host test of the G-buffer shader swap (mesh_glow_shader.cpp: the held-weapon glow, kiln#325, and the character
// overlay linked into it) over a fake driver and a temporary kiln/state folder (fog_host/windows.h stands in for Windows calls). Each case runs in its own forked child
// process because the hooks hold process-wide state.
#include <sys/wait.h>
#include <unistd.h>

#include <bit>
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

#include "../mesh_glow_shader.cpp"
#include "mesh_glow_fixture.h"
#include "overlay_fixture.h"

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
int g_json_glow = -1;  // kiln.json "ui": {"meshGlowPatch": ...}: -1 absent, 0 false, 1 true
int chat_env_switch(const char* name) {
    char env[8]{};
    const DWORD n = GetEnvironmentVariableA(name, env, sizeof env);
    return n != 1 ? -1 : env[0] == '1' ? 1 : env[0] == '0' ? 0 : -1;
}
int g_json_overlay = -1;  // kiln.json "ui": {"overlayPatch": ...}
bool chat_kiln_json_option(const char* key, bool fallback) {
    if (std::string(key) == "meshGlowPatch" && g_json_glow >= 0) return g_json_glow == 1;
    if (std::string(key) == "overlayPatch" && g_json_overlay >= 0) return g_json_overlay == 1;
    return fallback;
}
int g_vk_installs = 0;
bool vk_install() {
    ++g_vk_installs;
    return true;
}
uint64_t g_vk_presents = 0;
uint64_t vk_presents() { return g_vk_presents; }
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

using mesh_glow_fixture::build_gbuffer_spv;
using mesh_glow_fixture::inst;
using mesh_glow_fixture::pack4;

std::vector<uint32_t> build_other_spv() {
    // Non-candidate minimal SPIR-V module (vertex shader).
    return {0x07230203u, 0x00010500u, 0u, 8u, 0u, inst(2, 17), 1, inst(3, 14), 0, 1,
            inst(6, 15), 0, 2, pack4('m', 'a', 'i', 'n'), 0u, 0u};
}

std::string key_record(const std::vector<uint32_t>& w) {
    char b[80];
    std::snprintf(b, sizeof b, "%zu-%016llx v%u", w.size() * 4,
                  static_cast<unsigned long long>(fnv64(w.data(), w.size() * 4)), mesh_glow::kPatchVersion);
    return b;
}

// ---- Fake Vulkan driver ----
struct Driver {
    struct ModuleCall { std::vector<uint32_t> code; VkShaderModule handle; VkResult result; };
    struct PipeCall { std::vector<VkShaderModule> modules; std::string marker; VkResult result; };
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

VkResult fake_create_pipelines(VkDevice, VkPipelineCache, uint32_t count, const VkGraphicsPipelineCreateInfo* infos,
                               const VkAllocationCallbacks*, VkPipeline* out) {
    const size_t call = D.pipelines.size();
    std::vector<VkShaderModule> mods;
    for (uint32_t i = 0; i < count; ++i)
        for (uint32_t s = 0; s < infos[i].stageCount; ++s) mods.push_back(infos[i].pStages[s].module);
    const std::string marker = text_of(g_state / "mesh-glow-patch.trying");
    const VkResult r = D.pipeline_result(call, count, out);
    D.pipelines.push_back({mods, marker, r});
    return r;
}

void fake_destroy_module(VkDevice, VkShaderModule m, const VkAllocationCallbacks*) { D.destroyed_modules.push_back(m); }
void fake_destroy_pipeline(VkDevice, VkPipeline p, const VkAllocationCallbacks*) { D.destroyed_pipelines.push_back(p); }

PFN_vkVoidFunction fake_gdpa(VkDevice, const char* name) {
    if (!std::strcmp(name, "vkDestroyShaderModule")) return reinterpret_cast<PFN_vkVoidFunction>(&fake_destroy_module);
    if (!std::strcmp(name, "vkDestroyPipeline")) return reinterpret_cast<PFN_vkVoidFunction>(&fake_destroy_pipeline);
    return nullptr;
}

const MeshGlowReal kReal = {&fake_create_module, &fake_create_pipelines, &fake_gdpa};

VkShaderModuleCreateInfo info_of(const std::vector<uint32_t>& w) {
    VkShaderModuleCreateInfo i{};
    i.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
    i.codeSize = w.size() * 4;
    i.pCode = w.data();
    return i;
}

VkResult create_module_via_hook(const std::vector<uint32_t>& code, VkShaderModule* out_mod) {
    const VkShaderModuleCreateInfo info = info_of(code);
    VkResult r = VK_SUCCESS;
    if (mesh_glow_swap_on() && mesh_glow_create_shader_module(kReal, kDev, &info, nullptr, out_mod, &r)) return r;
    r = fake_create_module(kDev, &info, nullptr, out_mod);
    if (r == VK_SUCCESS && out_mod && *out_mod != VK_NULL_HANDLE && mesh_glow_swap_on())
        mesh_glow_destroy_shader_module(kDev, *out_mod);
    return r;
}

VkResult create_pipe_via_hook(const std::vector<VkShaderModule>& mods, std::vector<VkPipeline>& out_pipes) {
    std::vector<VkPipelineShaderStageCreateInfo> stages(mods.size());
    std::vector<VkGraphicsPipelineCreateInfo> cis(mods.size());
    for (size_t i = 0; i < mods.size(); ++i) {
        stages[i] = {};
        stages[i].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
        stages[i].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
        stages[i].module = mods[i];
        cis[i] = {};
        cis[i].sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO;
        cis[i].stageCount = 1;
        cis[i].pStages = &stages[i];
    }
    return mesh_glow_create_graphics_pipelines(kReal, kDev, VK_NULL_HANDLE, static_cast<uint32_t>(cis.size()),
                                               cis.data(), nullptr, out_pipes.data());
}

// ---- Cases ----
void case_switches() {
    const auto w = build_gbuffer_spv();
    setenv("KILN_MESH_GLOW_PATCH", "0", 1);
    mesh_glow_shader_start();
    EXPECT(!mesh_glow_shader_on());
    EXPECT(logged("off (KILN_MESH_GLOW_PATCH=0)") == 1);
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.size() == 1 && D.modules[0].code == w);
    setenv("KILN_MESH_GLOW_PATCH", "1", 1);
    g_json_glow = 0;
    mesh_glow_shader_start();
    EXPECT(mesh_glow_shader_on());
    unsetenv("KILN_MESH_GLOW_PATCH");
    mesh_glow_shader_start();
    EXPECT(!mesh_glow_shader_on() && logged("off (kiln.json ui.meshGlowPatch)") == 1);
    g_json_glow = -1;
    mesh_glow_shader_start();
    EXPECT(mesh_glow_shader_on());
    g_overlay_mode = OverlayMode::drawing_off;
    g_overlay_reason = "KILN_UI_OVERLAY=0";
    mesh_glow_shader_start();
    EXPECT(!mesh_glow_shader_on() && logged("Kiln's overlay hooks are off: KILN_UI_OVERLAY=0") == 1);
}

void case_patched() {
    mesh_glow_shader_start();
    const auto w = build_gbuffer_spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    EXPECT(D.modules.size() == 1 && D.modules[0].code != w);
    std::vector<uint32_t> expected;
    mesh_glow::Info info;
    EXPECT(mesh_glow::patch(w.data(), w.size(), &expected, &info) == mesh_glow::Verdict::patched && D.modules[0].code == expected);
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS);
    EXPECT(D.pipelines.size() == 1 && D.pipelines[0].marker == key_record(w) + "\n");
    EXPECT(!fs::exists(g_state / "mesh-glow-patch.trying"));
    EXPECT(!fs::exists(g_state / "mesh-glow-patch.off"));
    EXPECT(mesh_glow_shaders_patched() == 1);
    uint32_t o3 = 0, o4 = 0;
    EXPECT(mesh_glow_shader_offsets(&o3, &o4) && o3 == 40 && o4 == 44);
    EXPECT(!mesh_glow_shader_watch_missed());
    // Non-candidate passes straight through with no marker
    const auto other = build_other_spv();
    VkShaderModule mo = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(other, &mo) == VK_SUCCESS && D.modules.back().code == other);
    EXPECT(create_pipe_via_hook({mo}, pipes) == VK_SUCCESS && D.pipelines.back().marker == "(none)");
}

void case_destroy_and_handle_reuse() {
    mesh_glow_shader_start();
    const auto w = build_gbuffer_spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && m != VK_NULL_HANDLE);
    // Game destroys module m; driver later recycles the exact same handle value for an unrelated shader!
    mesh_glow_destroy_shader_module(kDev, m);
    D.forced_next_handle = m;
    const auto other = build_other_spv();
    VkShaderModule reused = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(other, &reused) == VK_SUCCESS && reused == m);
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({reused}, pipes) == VK_SUCCESS);
    EXPECT(D.pipelines.size() == 1 && D.pipelines[0].marker == "(none)");
    EXPECT(mesh_glow_shaders_patched() == 0);
}

void case_device_gone() {
    mesh_glow_shader_start();
    const auto w = build_gbuffer_spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    mesh_glow_device_gone(kDev);
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS);
    EXPECT(D.pipelines.size() == 1 && D.pipelines[0].marker == "(none)");
    EXPECT(mesh_glow_shaders_patched() == 0);
}

void case_module_refused() {
    mesh_glow_shader_start();
    const auto w = build_gbuffer_spv();
    D.module_result = [&](const std::vector<uint32_t>& code) { return code == w ? VK_SUCCESS : VK_ERROR_INITIALIZATION_FAILED; };
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    EXPECT(D.modules.size() == 2 && D.modules[0].result == VK_ERROR_INITIALIZATION_FAILED && D.modules[1].code == w);
    EXPECT(text_of(g_state / "mesh-glow-patch.off") == key_record(w) + "\n");
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS && D.pipelines[0].marker == "(none)");
    // Next create goes directly to original
    D.modules.clear();
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS && D.modules.size() == 1 && D.modules[0].code == w);
}

void case_device_lost_and_compile_required() {
    mesh_glow_shader_start();
    const auto w1 = build_gbuffer_spv(40, 44, 1);
    D.module_result = [](const std::vector<uint32_t>&) { return VK_ERROR_DEVICE_LOST; };
    VkShaderModule m1 = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w1, &m1) == VK_ERROR_DEVICE_LOST);
    EXPECT(D.modules.size() == 1 && !fs::exists(g_state / "mesh-glow-patch.off"));

    D.module_result = [](const std::vector<uint32_t>&) { return VK_SUCCESS; };
    const auto w2 = build_gbuffer_spv(40, 44, 2);
    VkShaderModule m2 = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w2, &m2) == VK_SUCCESS);
    // VK_PIPELINE_COMPILE_REQUIRED (> 0) must NOT blacklist, retry, or claim patched!
    D.pipeline_result = [](size_t, uint32_t count, VkPipeline* out) {
        for (uint32_t i = 0; i < count; ++i) out[i] = VK_NULL_HANDLE;
        return VK_PIPELINE_COMPILE_REQUIRED;
    };
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m2}, pipes) == VK_PIPELINE_COMPILE_REQUIRED);
    EXPECT(D.pipelines.size() == 1 && !fs::exists(g_state / "mesh-glow-patch.off"));
    EXPECT(mesh_glow_shaders_patched() == 0);
}

void case_pipeline_refused_zero_init() {
    mesh_glow_shader_start();
    const auto w = build_gbuffer_spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    const VkPipeline partial = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0x7777));
    D.pipeline_result = [&](size_t call, uint32_t count, VkPipeline* out) {
        if (call == 0) {
            // Driver writes slot 0 only and fails early; slot 1 was pre-filled with garbage by caller!
            out[0] = partial;
            return VK_ERROR_INITIALIZATION_FAILED;
        }
        for (uint32_t i = 0; i < count; ++i)
            out[i] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0xA000 + i));
        return VK_SUCCESS;
    };
    const VkPipeline garbage = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0xDEADBEEFull));
    std::vector<VkPipeline> pipes = {garbage, garbage};
    EXPECT(create_pipe_via_hook({m, m}, pipes) == VK_SUCCESS);
    // Only the real partial pipeline was destroyed (never 0xDEADBEEF!), and temporary original module was destroyed!
    EXPECT(D.destroyed_pipelines.size() == 1 && D.destroyed_pipelines[0] == partial);
    EXPECT(D.destroyed_modules.size() == 1 && D.destroyed_modules[0] == D.modules[1].handle);
    EXPECT(D.modules[1].code == w);
    EXPECT(pipes[0] == reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0xA000)));
    EXPECT(pipes[1] == reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0xA001)));
    EXPECT(text_of(g_state / "mesh-glow-patch.off") == key_record(w) + "\n");
    EXPECT(logged("the driver refused the patched G-buffer shader") == 1);  // deduplicated across batch!
    EXPECT(!fs::exists(g_state / "mesh-glow-patch.trying"));
}

void case_multiline_crash_marker() {
    const auto w1 = build_gbuffer_spv(40, 44, 10);
    const auto w2 = build_gbuffer_spv(40, 44, 20);
    std::ofstream(g_state / "mesh-glow-patch.trying") << key_record(w1) << "\n" << key_record(w2) << "\n";
    mesh_glow_shader_start();
    EXPECT(!fs::exists(g_state / "mesh-glow-patch.trying"));
    const std::string off = text_of(g_state / "mesh-glow-patch.off");
    EXPECT(off.find(key_record(w1)) != std::string::npos && off.find(key_record(w2)) != std::string::npos);
    VkShaderModule m1 = VK_NULL_HANDLE, m2 = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w1, &m1) == VK_SUCCESS && D.modules[0].code == w1);
    EXPECT(create_module_via_hook(w2, &m2) == VK_SUCCESS && D.modules[1].code == w2);
}

void case_marker_not_writable() {
    g_state = g_state / "no" / "such" / "folder";
    mesh_glow_shader_start();
    const auto w = build_gbuffer_spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    const VkPipeline sentinel = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0xBAD0BAD0));
    std::vector<VkPipeline> pipes = {sentinel};
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS);
    EXPECT(D.destroyed_pipelines.empty());  // caller's pre-existing array was never destroyed
    EXPECT(D.modules.size() == 2 && D.modules[1].code == w);
    EXPECT(D.pipelines.size() == 1 && D.pipelines[0].modules[0] == D.modules[1].handle);
    EXPECT(logged("mesh-glow-patch.trying cannot be written") == 1);
}

void case_offset_mismatch() {
    mesh_glow_shader_start();
    const auto w1 = build_gbuffer_spv(40, 44, 1);
    const auto w2 = build_gbuffer_spv(48, 52, 2);
    VkShaderModule m1 = VK_NULL_HANDLE, m2 = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w1, &m1) == VK_SUCCESS && D.modules[0].code != w1);
    EXPECT(create_module_via_hook(w2, &m2) == VK_SUCCESS && D.modules[1].code == w2);  // refused!
    EXPECT(logged("mismatched RenderInstanceData offsets") == 1);
}

void case_watch_600_and_late_recovery() {
    mesh_glow_shader_start();
    for (int i = 0; i < 599; ++i) mesh_glow_shader_after_present();
    EXPECT(!mesh_glow_shader_watch_missed() && logged("no Model_GBuffer") == 0);
    mesh_glow_shader_after_present();
    EXPECT(mesh_glow_shader_watch_missed() && logged("no Model_GBuffer") == 1);
    uint32_t o3 = 0, o4 = 0;
    EXPECT(!mesh_glow_shader_offsets(&o3, &o4));
    // Late compile still recovers cleanly and publishes verified offsets!
    const auto w = build_gbuffer_spv();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    EXPECT(!mesh_glow_shader_offsets(&o3, &o4));  // still uncompiled until pipeline succeeds
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS);
    EXPECT(!mesh_glow_shader_watch_missed() && mesh_glow_shaders_patched() == 1);
    EXPECT(mesh_glow_shader_offsets(&o3, &o4) && o3 == 40 && o4 == 44);
}

// ---- The character overlay in the same swap ----
constexpr const char* kWantedFile = "character-overlays.wanted";  // in kiln/state
using Words = std::vector<uint32_t>;

// A shader both matchers take (it has the bindless table and the instance data), one per salt.
Words overlay_shader(uint32_t salt = 0) {
    overlay_fixture::Opts o;
    o.salt = salt;
    return overlay_fixture::build(o);
}

Words glow_of(const Words& w) {
    Words out;
    mesh_glow::Info info;
    EXPECT(mesh_glow::patch(w.data(), w.size(), &out, &info) == mesh_glow::Verdict::patched);
    return out;
}

Words linked_of(const Words& base) {
    Words out;
    overlay_patch::Info info;
    EXPECT(overlay_patch::link(base.data(), base.size(), overlay_patch::kBlockSpv, std::size(overlay_patch::kBlockSpv), &out,
                               &info) == overlay_patch::Verdict::linked);
    return out;
}

std::string linked_record(const Words& game, const Words& copy) {
    char b[112];
    std::snprintf(b, sizeof b, "%zu-%016llx-%016llx v%u", game.size() * 4,
                  static_cast<unsigned long long>(fnv64(game.data(), game.size() * 4)),
                  static_cast<unsigned long long>(fnv64(copy.data(), copy.size() * 4)), overlay_patch::kLinkVersion);
    return b;
}

// Creates the module and its pipeline; answers what the driver got for it.
Words handed(const Words& w, VkShaderModule* mod = nullptr) {
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    const Words code = D.modules.back().code;
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS);
    if (mod) *mod = m;
    return code;
}

std::string overlay_why() {
    std::string why;
    return overlay_shader_on(&why) ? std::string() : why;
}

// No mod uses overlays: the module and the record are what they were before overlays existed.
void case_overlay_unused_is_the_glow_alone() {
    mesh_glow_shader_start();
    const auto w = overlay_shader();
    EXPECT(handed(w) == glow_of(w));
    EXPECT(D.pipelines.back().marker == key_record(w) + "\n");
    EXPECT(overlay_why() == "no installed mod uses character overlays");
    uint32_t o3 = 0, o4 = 0;
    EXPECT(!overlay_shader_offsets(&o3, &o4) && mesh_glow_shader_offsets(&o3, &o4));
    EXPECT(logged("held-weapon glow enabled") == 1 && logged("overlay") == 0);
}

// The same with a record of a copy with the overlay on the off list (from when a mod used overlays).
void case_overlay_unused_ignores_overlay_records() {
    const auto w = overlay_shader();
    std::ofstream(g_state / "mesh-glow-patch.off") << linked_record(w, linked_of(glow_of(w))) << "\n";
    mesh_glow_shader_start();
    EXPECT(handed(w) == glow_of(w) && logged("left as the game made it") == 0);
}

void case_overlay_linked() {
    mesh_glow_shader_start();
    overlay_shader_demand();
    overlay_shader_demand();
    const auto w = overlay_shader();
    const auto copy = linked_of(glow_of(w));
    EXPECT(handed(w) == copy);
    EXPECT(D.pipelines.back().marker == linked_record(w, copy) + "\n");
    EXPECT(mesh_glow_shader_on() && mesh_glow_shaders_patched() == 1 && overlay_why().empty());
    uint32_t o3 = 0, o4 = 0;
    EXPECT(overlay_shader_offsets(&o3, &o4) && o3 == 40 && o4 == 44);
    EXPECT(logged("held-weapon glow and character overlays enabled") == 1);
    EXPECT(logged("they go into the game's G-buffer shaders") == 1 && g_vk_installs == 0);
}

// A shader the linker refuses keeps the glow; overlays go off once, for every shader after it.
void case_overlay_matcher_refused() {
    mesh_glow_shader_start();
    overlay_shader_demand();
    const auto w = build_gbuffer_spv();  // the glow takes it; it has no bindless table for the overlay
    EXPECT(handed(w) == glow_of(w));
    EXPECT(D.pipelines.back().marker == key_record(w) + "\n");
    EXPECT(overlay_why().find("can't carry it (") != std::string::npos);
    const auto other = overlay_shader(1);
    EXPECT(handed(other) == glow_of(other));  // it could carry it: overlays are off for the session
    EXPECT(logged("character overlays are off") == 1 && mesh_glow_shaders_patched() == 2);
    uint32_t o3 = 0, o4 = 0;
    EXPECT(!overlay_shader_offsets(&o3, &o4) && mesh_glow_shader_offsets(&o3, &o4));
}

void case_overlay_module_refused() {
    mesh_glow_shader_start();
    overlay_shader_demand();
    const auto w = overlay_shader();
    const auto copy = linked_of(glow_of(w));
    D.module_result = [&](const Words& code) { return code == copy ? VK_ERROR_INITIALIZATION_FAILED : VK_SUCCESS; };
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    EXPECT(D.modules.size() == 2 && D.modules[1].code == w);  // the game's own now
    EXPECT(text_of(g_state / "mesh-glow-patch.off") == linked_record(w, copy) + "\n");
    EXPECT(overlay_why().find("refused the shader") != std::string::npos);
    const auto other = overlay_shader(1);
    EXPECT(handed(other) == glow_of(other));
    EXPECT(logged("with the character overlay") == 1);
}

void case_overlay_pipeline_refused() {
    mesh_glow_shader_start();
    overlay_shader_demand();
    const auto w = overlay_shader();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    D.pipeline_result = [](size_t call, uint32_t count, VkPipeline* out) {
        for (uint32_t i = 0; i < count; ++i)
            out[i] = call ? reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(0xA000 + i)) : VK_NULL_HANDLE;
        return call ? VK_SUCCESS : VK_ERROR_INITIALIZATION_FAILED;
    };
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS && pipes[0] != VK_NULL_HANDLE);
    EXPECT(D.modules.back().code == w);
    EXPECT(text_of(g_state / "mesh-glow-patch.off") == linked_record(w, linked_of(glow_of(w))) + "\n");
    EXPECT(overlay_why().find("refused the shader") != std::string::npos);
}

// The start after a refusal or a crash: the glow copy, and the row says why.
void case_overlay_refused_before() {
    const auto w = overlay_shader(), w2 = overlay_shader(2);
    std::ofstream(g_state / "mesh-glow-patch.off") << linked_record(w, linked_of(glow_of(w))) << "\n";
    mesh_glow_shader_start();
    overlay_shader_demand();
    EXPECT(handed(w) == glow_of(w));
    EXPECT(D.pipelines.back().marker == key_record(w) + "\n");
    EXPECT(overlay_why().find("refused the shader before") != std::string::npos);
    EXPECT(handed(w2) == glow_of(w2));
}

void case_overlay_crash_marker() {
    const auto w = overlay_shader();
    const std::string record = linked_record(w, linked_of(glow_of(w)));
    std::ofstream(g_state / "mesh-glow-patch.trying") << record << "\n";
    mesh_glow_shader_start();
    EXPECT(text_of(g_state / "mesh-glow-patch.off") == record + "\n" && !fs::exists(g_state / "mesh-glow-patch.trying"));
    overlay_shader_demand();
    EXPECT(handed(w) == glow_of(w));
}

// A record from before overlays (the glow copy was refused): the shader stays the game's, overlay or not.
void case_overlay_old_glow_record() {
    const auto w = overlay_shader();
    std::ofstream(g_state / "mesh-glow-patch.off") << key_record(w) << "\n";
    mesh_glow_shader_start();
    overlay_shader_demand();
    EXPECT(handed(w) == w);
    // a character drawn by this one and by others would carry the overlay on some parts only
    EXPECT(overlay_why().find("refused the glow") != std::string::npos);
    const auto other = overlay_shader(1);
    EXPECT(handed(other) == glow_of(other));
}

// The same for a shader the glow patch leaves alone for good.
void case_overlay_shader_left_alone() {
    mesh_glow_shader_start();
    overlay_shader_demand();
    const auto a = overlay_shader();
    EXPECT(handed(a) == linked_of(glow_of(a)) && overlay_why().empty());
    const auto odd = build_gbuffer_spv(48, 52, 2);  // another layout of the instance data than the first shader's
    EXPECT(handed(odd) == odd);
    EXPECT(overlay_why().find("can't carry it") != std::string::npos);
    const auto b = overlay_shader(1);
    EXPECT(handed(b) == glow_of(b));
    EXPECT(logged("character overlays are off") == 1);
}

void case_overlay_marker_not_writable() {
    g_state = g_state / "no" / "such" / "folder";
    mesh_glow_shader_start();
    overlay_shader_demand();
    const auto w = overlay_shader();
    VkShaderModule m = VK_NULL_HANDLE;
    EXPECT(create_module_via_hook(w, &m) == VK_SUCCESS);
    std::vector<VkPipeline> pipes(1, VK_NULL_HANDLE);
    EXPECT(create_pipe_via_hook({m}, pipes) == VK_SUCCESS && D.modules.back().code == w);
    EXPECT(overlay_why().find("can't be written") != std::string::npos);
}

void case_overlay_switches() {
    // glow on, overlays unused
    mesh_glow_shader_start();
    const auto a = overlay_shader(10);
    EXPECT(handed(a) == glow_of(a));
    // forced on without any mod
    setenv("KILN_OVERLAY_PATCH", "1", 1);
    mesh_glow_shader_start();
    const auto b = overlay_shader(11);
    EXPECT(handed(b) == linked_of(glow_of(b)) && overlay_why().empty());
    // glow off, overlays on: linked into the game's own shader
    g_json_glow = 0;
    mesh_glow_shader_start();
    const auto c = overlay_shader(12);
    EXPECT(mesh_glow_swap_on() && !mesh_glow_shader_on());
    EXPECT(handed(c) == linked_of(c));
    // both off: nothing is touched
    setenv("KILN_OVERLAY_PATCH", "0", 1);
    mesh_glow_shader_start();
    const auto d = overlay_shader(13);
    EXPECT(!mesh_glow_swap_on() && handed(d) == d && overlay_why() == "disabled by KILN_OVERLAY_PATCH=0");
    overlay_shader_demand();
    EXPECT(!mesh_glow_swap_on() && g_vk_installs == 0);
    // kiln.json false beats a mod that uses overlays
    unsetenv("KILN_OVERLAY_PATCH");
    g_json_glow = -1;
    g_json_overlay = 0;
    mesh_glow_shader_start();
    const auto e = overlay_shader(14);
    EXPECT(handed(e) == glow_of(e) && overlay_why() == "disabled by kiln.json ui.overlayPatch");
    // drawing off: neither
    g_json_overlay = -1;
    g_overlay_mode = OverlayMode::drawing_off;
    g_overlay_reason = "KILN_UI_OVERLAY=0";
    mesh_glow_shader_start();
    EXPECT(!mesh_glow_swap_on() && overlay_why() == "Kiln's overlay Vulkan hooks are off (KILN_UI_OVERLAY=0)");
}

void case_overlay_asked_late() {
    mesh_glow_shader_start();
    const auto w = overlay_shader();
    EXPECT(handed(w) == glow_of(w));
    overlay_shader_demand();
    const auto other = overlay_shader(1);
    EXPECT(handed(other) == glow_of(other));
    EXPECT(overlay_why() == "restart the game: no mod used overlays when it started");
    EXPECT(logged("restart the game") == 1);
    EXPECT(fs::exists(g_state / kWantedFile));  // the restart has to help, whoever asked
}

// The start after that: the mod asks late again (its first call, from native code or through reflection), and by then
// the shaders carry the overlay. Asked again, so the next start has it too.
void case_overlay_remembered() {
    std::ofstream(g_state / kWantedFile) << "1\n";
    mesh_glow_shader_start();
    EXPECT(!fs::exists(g_state / kWantedFile));  // one start, unless something asks again
    const auto w = overlay_shader();
    EXPECT(handed(w) == linked_of(glow_of(w)));
    overlay_shader_demand();
    EXPECT(overlay_why().empty() && logged("restart the game") == 0);
    EXPECT(fs::exists(g_state / kWantedFile));
}

// A mod Kiln finds before the game starts needs no memory of it; nor does a switched-off overlay.
void case_overlay_early_leaves_no_file() {
    mesh_glow_shader_start();
    overlay_shader_demand();
    const auto w = overlay_shader();
    EXPECT(handed(w) == linked_of(glow_of(w)) && !fs::exists(g_state / kWantedFile));
}
void case_overlay_switched_off_forgets() {
    std::ofstream(g_state / kWantedFile) << "1\n";
    setenv("KILN_OVERLAY_PATCH", "0", 1);
    mesh_glow_shader_start();
    const auto w = overlay_shader();
    EXPECT(handed(w) == glow_of(w));
    overlay_shader_demand();
    EXPECT(overlay_why() == "disabled by KILN_OVERLAY_PATCH=0" && !fs::exists(g_state / kWantedFile));
}

// With the glow off nothing looks at the game's shaders, so a mod that asks while the game runs is late too.
void case_overlay_late_with_the_glow_off() {
    setenv("KILN_MESH_GLOW_PATCH", "0", 1);
    mesh_glow_shader_start();
    g_vk_presents = 500;
    overlay_shader_demand();
    EXPECT(!mesh_glow_swap_on() && g_vk_installs == 0);
    EXPECT(overlay_why() == "restart the game: no mod used overlays when it started");
    EXPECT(fs::exists(g_state / kWantedFile));
}

// With the glow switched off the hooks are not wanted until a mod uses overlays.
void case_overlay_with_the_glow_off() {
    setenv("KILN_MESH_GLOW_PATCH", "0", 1);
    mesh_glow_shader_start();
    EXPECT(!mesh_glow_swap_on());
    overlay_shader_demand();
    EXPECT(mesh_glow_swap_on() && !mesh_glow_shader_on() && g_vk_installs == 1);
    const auto w = overlay_shader();
    EXPECT(handed(w) == linked_of(w));
    uint32_t o3 = 0, o4 = 0;
    EXPECT(overlay_shader_offsets(&o3, &o4) && o3 == 40 && o4 == 44);
    EXPECT(!mesh_glow_shader_offsets(&o3, &o4) && mesh_glow_shaders_patched() == 0);
    EXPECT(logged("character overlays enabled") == 1 && logged("glow and character") == 0);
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
        g_api = &api;
        unsetenv("KILN_MESH_GLOW_PATCH");
        unsetenv("KILN_OVERLAY_PATCH");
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
        std::fprintf(stderr, "usage: mesh_glow_shader_test WORK_DIR\n");
        return 2;
    }
    const fs::path work = fs::path(argv[1]) / "mesh-glow-shader-state";
    fs::remove_all(work);
    const Case cases[] = {
        {"switches", case_switches},
        {"patched", case_patched},
        {"destroy_and_handle_reuse", case_destroy_and_handle_reuse},
        {"device_gone", case_device_gone},
        {"module_refused", case_module_refused},
        {"device_lost_and_compile_required", case_device_lost_and_compile_required},
        {"pipeline_refused_zero_init", case_pipeline_refused_zero_init},
        {"multiline_crash_marker", case_multiline_crash_marker},
        {"marker_not_writable", case_marker_not_writable},
        {"offset_mismatch", case_offset_mismatch},
        {"watch_600_and_late_recovery", case_watch_600_and_late_recovery},
        {"overlay_unused_is_the_glow_alone", case_overlay_unused_is_the_glow_alone},
        {"overlay_unused_ignores_overlay_records", case_overlay_unused_ignores_overlay_records},
        {"overlay_linked", case_overlay_linked},
        {"overlay_matcher_refused", case_overlay_matcher_refused},
        {"overlay_module_refused", case_overlay_module_refused},
        {"overlay_pipeline_refused", case_overlay_pipeline_refused},
        {"overlay_refused_before", case_overlay_refused_before},
        {"overlay_crash_marker", case_overlay_crash_marker},
        {"overlay_old_glow_record", case_overlay_old_glow_record},
        {"overlay_shader_left_alone", case_overlay_shader_left_alone},
        {"overlay_marker_not_writable", case_overlay_marker_not_writable},
        {"overlay_remembered", case_overlay_remembered},
        {"overlay_early_leaves_no_file", case_overlay_early_leaves_no_file},
        {"overlay_switched_off_forgets", case_overlay_switched_off_forgets},
        {"overlay_late_with_the_glow_off", case_overlay_late_with_the_glow_off},
        {"overlay_switches", case_overlay_switches},
        {"overlay_asked_late", case_overlay_asked_late},
        {"overlay_with_the_glow_off", case_overlay_with_the_glow_off},
    };
    unsigned bad = 0;
    for (const Case& c : cases) bad += !run_case(c, work);
    std::printf("mesh_glow_shader_test: %zu cases, %u failed\n", sizeof cases / sizeof cases[0], bad);
    return bad ? 1 : 0;
}
