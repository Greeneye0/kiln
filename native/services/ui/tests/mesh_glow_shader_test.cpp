// SPDX-License-Identifier: MIT
// Host test of the held-weapon mesh glow's Vulkan hooks (mesh_glow_shader.cpp, kiln#325) over a fake driver and a
// temporary kiln/state folder (fog_host/windows.h stands in for Windows calls). Each case runs in its own forked child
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
bool chat_kiln_json_option(const char* key, bool fallback) {
    return std::string(key) == "meshGlowPatch" && g_json_glow >= 0 ? g_json_glow == 1 : fallback;
}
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
constexpr uint32_t pack4(char a, char b, char c, char d) {
    return uint32_t(uint8_t(a)) | uint32_t(uint8_t(b)) << 8 | uint32_t(uint8_t(c)) << 16 | uint32_t(uint8_t(d)) << 24;
}
uint32_t fbits(float v) { return std::bit_cast<uint32_t>(v); }

// Minimal valid G-buffer candidate SPIR-V with configurable member3/4 offsets and optional extra constant to vary key hash.
std::vector<uint32_t> build_gbuffer_spv(uint32_t m3_off = 40, uint32_t m4_off = 44, uint32_t salt = 0) {
    enum : uint32_t {
        id_glsl = 1, id_main = 2, id_void = 3, id_fn_t = 4, id_bool = 5, id_u32 = 6, id_i32 = 7, id_f32 = 8,
        id_v3f = 9, id_v4f = 10, id_inst_st = 11, id_inst_copy_st = 12, id_inst_rarr = 13, id_inst_buf_st = 14,
        id_ptr_sb_buf = 15, id_ptr_sb_inst = 16, id_var_insts = 17, id_ubo_st = 18, id_ptr_ubo = 19,
        id_ptr_ubo_f32 = 20, id_var_ubo = 21, id_ptr_out_v4 = 22, id_out3 = 23, id_out5 = 24, id_ptr_in_v3 = 25,
        id_in_view = 26, id_in_norm = 27, id_cu0 = 28, id_cu8 = 29, id_cu255 = 30, id_ci0 = 31, id_ci1 = 32,
        id_cf0 = 33, id_cf1 = 34, id_cv3_0 = 35, id_cv3_1 = 36, id_lbl_entry = 37, id_v_view = 38, id_v_norm = 39,
        id_ac_inst = 40, id_ld_inst = 41, id_cp_inst = 42, id_m3 = 43, id_m4 = 44, id_m4_shr8 = 45, id_ac_exp = 46,
        id_exp = 47, id_exp_mix = 48, id_hl_idx = 49, id_has_hl = 50, id_lbl_hl_then = 51, id_lbl_hl_merge = 52,
        id_vdir = 53, id_neg_v = 54, id_ndotv = 55, id_ac_hli = 56, id_hli = 57, id_hl_scaled = 58, id_hl_emis = 59,
        id_em_phi = 60, id_em_v4 = 61, id_salt = 62, id_bound = 63
    };
    std::vector<uint32_t> w;
    auto push = [&](std::initializer_list<uint32_t> xs) { w.insert(w.end(), xs); };
    push({0x07230203u, 0x00010500u, 0u, id_bound, 0u});
    push({inst(2, 17), 1});
    push({inst(6, 11), id_glsl, pack4('G', 'L', 'S', 'L'), pack4('.', 's', 't', 'd'), pack4('.', '4', '5', '0'), 0u});
    push({inst(3, 14), 0, 1});
    push({inst(11, 15), 4, id_main, pack4('f', 's', '_', 'm'), pack4('a', 'i', 'n', 0),
          id_out3, id_out5, id_in_view, id_in_norm, id_var_insts, id_var_ubo});
    push({inst(3, 16), id_main, 7});
    push({inst(4, 71), id_out3, 30, 3});
    push({inst(4, 71), id_out5, 30, 5});
    push({inst(4, 71), id_in_view, 30, 0});
    push({inst(4, 71), id_in_norm, 30, 1});
    push({inst(5, 72), id_inst_st, 0, 35, 0});
    push({inst(5, 72), id_inst_st, 1, 35, 32});
    push({inst(5, 72), id_inst_st, 2, 35, 36});
    push({inst(5, 72), id_inst_st, 3, 35, m3_off});
    push({inst(5, 72), id_inst_st, 4, 35, m4_off});
    push({inst(4, 71), id_inst_rarr, 6, 128});
    push({inst(5, 72), id_inst_buf_st, 0, 35, 0});
    push({inst(3, 71), id_inst_buf_st, 2});
    push({inst(4, 71), id_var_insts, 34, 0});
    push({inst(4, 71), id_var_insts, 33, 0});
    push({inst(5, 72), id_ubo_st, 0, 35, 0});
    push({inst(5, 72), id_ubo_st, 1, 35, 4});
    push({inst(3, 71), id_ubo_st, 2});
    push({inst(4, 71), id_var_ubo, 34, 0});
    push({inst(4, 71), id_var_ubo, 33, 1});
    push({inst(2, 19), id_void});
    push({inst(3, 33), id_fn_t, id_void});
    push({inst(2, 20), id_bool});
    push({inst(4, 21), id_u32, 32, 0});
    push({inst(4, 21), id_i32, 32, 1});
    push({inst(3, 22), id_f32, 32});
    push({inst(4, 23), id_v3f, id_f32, 3});
    push({inst(4, 23), id_v4f, id_f32, 4});
    push({inst(7, 30), id_inst_st, id_u32, id_u32, id_u32, id_u32, id_u32});
    push({inst(7, 30), id_inst_copy_st, id_u32, id_u32, id_u32, id_u32, id_u32});
    push({inst(3, 29), id_inst_rarr, id_inst_st});
    push({inst(3, 30), id_inst_buf_st, id_inst_rarr});
    push({inst(4, 32), id_ptr_sb_buf, 12, id_inst_buf_st});
    push({inst(4, 32), id_ptr_sb_inst, 12, id_inst_st});
    push({inst(4, 59), id_ptr_sb_buf, id_var_insts, 12});
    push({inst(4, 30), id_ubo_st, id_f32, id_f32});
    push({inst(4, 32), id_ptr_ubo, 2, id_ubo_st});
    push({inst(4, 32), id_ptr_ubo_f32, 2, id_f32});
    push({inst(4, 59), id_ptr_ubo, id_var_ubo, 2});
    push({inst(4, 32), id_ptr_out_v4, 3, id_v4f});
    push({inst(4, 59), id_ptr_out_v4, id_out3, 3});
    push({inst(4, 59), id_ptr_out_v4, id_out5, 3});
    push({inst(4, 32), id_ptr_in_v3, 1, id_v3f});
    push({inst(4, 59), id_ptr_in_v3, id_in_view, 1});
    push({inst(4, 59), id_ptr_in_v3, id_in_norm, 1});
    push({inst(4, 43), id_u32, id_cu0, 0u});
    push({inst(4, 43), id_u32, id_cu8, 8u});
    push({inst(4, 43), id_u32, id_cu255, 255u});
    push({inst(4, 43), id_i32, id_ci0, 0u});
    push({inst(4, 43), id_i32, id_ci1, 1u});
    push({inst(4, 43), id_f32, id_cf0, fbits(0.0f)});
    push({inst(4, 43), id_f32, id_cf1, fbits(1.0f)});
    push({inst(6, 44), id_v3f, id_cv3_0, id_cf0, id_cf0, id_cf0});
    push({inst(6, 44), id_v3f, id_cv3_1, id_cf1, id_cf1, id_cf1});
    if (salt) push({inst(4, 43), id_u32, id_salt, salt});
    push({inst(5, 54), id_void, id_main, 0, id_fn_t});
    push({inst(2, 248), id_lbl_entry});
    push({inst(4, 61), id_v3f, id_v_view, id_in_view});
    push({inst(4, 61), id_v3f, id_v_norm, id_in_norm});
    push({inst(6, 65), id_ptr_sb_inst, id_ac_inst, id_var_insts, id_ci0, id_cu0});
    push({inst(4, 61), id_inst_st, id_ld_inst, id_ac_inst});
    push({inst(4, 400), id_inst_copy_st, id_cp_inst, id_ld_inst});
    push({inst(5, 81), id_u32, id_m3, id_cp_inst, 3});
    push({inst(5, 81), id_u32, id_m4, id_cp_inst, 4});
    push({inst(5, 194), id_u32, id_m4_shr8, id_m4, id_cu8});
    push({inst(5, 65), id_ptr_ubo_f32, id_ac_exp, id_var_ubo, id_ci0});
    push({inst(4, 61), id_f32, id_exp, id_ac_exp});
    push({inst(8, 12), id_f32, id_exp_mix, id_glsl, 46, id_cf1, id_exp, id_cf0});
    push({inst(5, 199), id_u32, id_hl_idx, id_m3, id_cu255});
    push({inst(5, 171), id_bool, id_has_hl, id_hl_idx, id_cu0});
    push({inst(3, 247), id_lbl_hl_merge, 0});
    push({inst(4, 250), id_has_hl, id_lbl_hl_then, id_lbl_hl_merge});
    push({inst(2, 248), id_lbl_hl_then});
    push({inst(6, 12), id_v3f, id_vdir, id_glsl, 69, id_v_view});
    push({inst(4, 127), id_v3f, id_neg_v, id_vdir});
    push({inst(5, 148), id_f32, id_ndotv, id_v_norm, id_neg_v});
    push({inst(5, 65), id_ptr_ubo_f32, id_ac_hli, id_var_ubo, id_ci1});
    push({inst(4, 61), id_f32, id_hli, id_ac_hli});
    push({inst(5, 142), id_v3f, id_hl_scaled, id_cv3_1, id_hli});
    push({inst(5, 129), id_v3f, id_hl_emis, id_cv3_0, id_hl_scaled});
    push({inst(2, 249), id_lbl_hl_merge});
    push({inst(2, 248), id_lbl_hl_merge});
    push({inst(7, 245), id_v3f, id_em_phi, id_cv3_0, id_lbl_entry, id_hl_emis, id_lbl_hl_then});
    push({inst(5, 80), id_v4f, id_em_v4, id_em_phi, id_cf1});
    push({inst(3, 62), id_out3, id_em_v4});
    push({inst(3, 62), id_out5, id_em_v4});
    push({inst(1, 253)});
    push({inst(1, 56)});
    return w;
}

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
    if (mesh_glow_shader_on() && mesh_glow_create_shader_module(kReal, kDev, &info, nullptr, out_mod, &r)) return r;
    r = fake_create_module(kDev, &info, nullptr, out_mod);
    if (r == VK_SUCCESS && out_mod && *out_mod != VK_NULL_HANDLE && mesh_glow_shader_on())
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
    };
    unsigned bad = 0;
    for (const Case& c : cases) bad += !run_case(c, work);
    std::printf("mesh_glow_shader_test: %zu cases, %u failed\n", sizeof cases / sizeof cases[0], bad);
    return bad ? 1 : 0;
}
