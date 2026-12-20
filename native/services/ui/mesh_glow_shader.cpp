// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json; DESIGN 8.1 G15)
// kiln.ui: the held-weapon mesh glow's Vulkan hooks (kiln#325; mesh_glow_patch.h is the SPIR-V matcher/rewriter).
//
// Follows the same 4-layer safety model as fog_shader.cpp (kiln#203):
//  1) Structural matcher (mesh_glow::patch) refuses any module it does not fully understand (leaving it untouched).
//  2) Driver refusal at vkCreateShaderModule or vkCreateGraphicsPipelines falls back to the game's original module in
//     the same call and records the shader in kiln/state/mesh-glow-patch.off.
//  3) Crash marker kiln/state/mesh-glow-patch.trying catches a driver crash during graphics pipeline compilation and
//     places that shader on mesh-glow-patch.off at the next launch.
//  4) kiln.json "ui": {"meshGlowPatch": false} or KILN_MESH_GLOW_PATCH=0 turns it off completely.
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <filesystem>
#include <mutex>
#include <string>

#include "mesh_glow_patch.h"
#include "mesh_glow_shader.h"
#include "shader_swap.h"
#include "ui.h"

namespace kui {

std::atomic<bool> g_mesh_glow_watch{false};

namespace {

using shader_swap::Entry;
using shader_swap::fnv64;

constexpr uint32_t kPresentsWatched = 600;

// kiln/state/mesh-glow-patch.off and .trying, the patched modules and the pipeline fallback (shader_swap.h). Records are
// "<size>-<hash> v<kPatchVersion>": the patched copy depends only on the game's shader.
shader_swap::Swap g_swap({
    "mesh glow patch",
    "G-buffer shader",
    "mesh-glow-patch.off",
    "mesh-glow-patch.trying",
    mesh_glow::kPatchVersion,
    false,
    32,  // distinct G-buffer fragment shaders (build has 4 distinct, 12 total pipeline refs)
    64,
});

std::atomic<bool> g_on{false};
std::atomic<uint32_t> g_presents{0}, g_patched{0};
// Verified byte offsets of RenderInstanceData members 3 and 4, published once a patched shader succeeds.
std::atomic<uint32_t> g_m3_off{UINT32_MAX}, g_m4_off{UINT32_MAX};

std::mutex g_mu;  // g_off_reason
uint32_t g_cached_m3_off = UINT32_MAX, g_cached_m4_off = UINT32_MAX;  // under g_swap's lock (the patcher runs there)
std::string g_off_reason;

// ---- guarded game memory reads (no C++ objects in __try frames) ----
__declspec(noinline) bool seh_candidate(const uint32_t* words, size_t count) {
    __try {
        return mesh_glow::candidate(words, count);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Runs once per distinct candidate, under g_swap's lock.
shader_swap::Verdict patch_entry(Entry& e) {
    mesh_glow::Info found;
    const auto verdict = mesh_glow::patch(e.original.data(), e.original.size(), &e.patched, &found);
    if (verdict == mesh_glow::Verdict::patched) {
        if (g_cached_m3_off != UINT32_MAX && (found.member3_offset != g_cached_m3_off || found.member4_offset != g_cached_m4_off)) {
            g_swap.say(KILN_LOG_WARN,
                       "a G-buffer shader (%llu B) had mismatched RenderInstanceData offsets (+%u/+%u vs +%u/+%u): left as the game made it",
                       static_cast<unsigned long long>(e.key.size), found.member3_offset, found.member4_offset, g_cached_m3_off,
                       g_cached_m4_off);
            return shader_swap::Verdict::leave;
        }
        g_cached_m3_off = found.member3_offset;
        g_cached_m4_off = found.member4_offset;
        e.facts[0] = found.member3_offset;
        e.facts[1] = found.member4_offset;
        return shader_swap::Verdict::patched;
    }
    if (verdict != mesh_glow::Verdict::no_site && verdict != mesh_glow::Verdict::not_candidate) {
        // Billboard_GBuffer_GpuCulling2_Instanced has no highlight block (no_site); only warn on real mismatches.
        g_swap.say(KILN_LOG_WARN, "a G-buffer shader (%llu B) was left as the game made it: %s", static_cast<unsigned long long>(e.key.size),
                   found.why);
    }
    return shader_swap::Verdict::leave;
}

Entry* entry_for(const VkShaderModuleCreateInfo* info) noexcept {
    if (!g_on.load(std::memory_order_acquire)) return nullptr;
    return g_swap.entry_for(info, &seh_candidate, &patch_entry).entry;
}

void told_patched(Entry& e) {
    // Publish verified RenderInstanceData member 3 and member 4 byte offsets (must agree across all patched variants).
    uint32_t expected3 = UINT32_MAX;
    g_m3_off.compare_exchange_strong(expected3, e.facts[0], std::memory_order_acq_rel);
    uint32_t expected4 = UINT32_MAX;
    g_m4_off.compare_exchange_strong(expected4, e.facts[1], std::memory_order_acq_rel);
    g_patched.fetch_add(1, std::memory_order_release);
    g_mesh_glow_watch.store(false, std::memory_order_relaxed);
    if (e.told.exchange(true)) return;
    g_swap.say(KILN_LOG_INFO, "patched Model_GBuffer fragment shader (%llu B, RenderInstanceData +%u/+%u): held-weapon glow enabled",
               static_cast<unsigned long long>(e.key.size), e.facts[0], e.facts[1]);
}

void told_refused(const Entry&, VkResult why) {
    g_swap.say(KILN_LOG_WARN, "the driver refused the patched G-buffer shader (%d): the game's own is used, and stays so for this shader",
               static_cast<int>(why));
}

shader_swap::Real swap_real(const MeshGlowReal& real) { return {real.create_shader_module, real.create_graphics_pipelines, real.gdpa}; }

}  // namespace

void mesh_glow_shader_start() {
    const int forced = chat_env_switch("KILN_MESH_GLOW_PATCH");
    const bool wanted = forced >= 0 ? forced == 1 : chat_kiln_json_option("meshGlowPatch", true);
    if (g_swap.load_files())
        g_swap.say(KILN_LOG_WARN,
                   "the game ended while its patched G-buffer shader was being compiled last time: that shader stays as the game made it (delete kiln/state/mesh-glow-patch.off to try again)");
    {
        std::lock_guard<std::mutex> lk(g_mu);
        g_off_reason.clear();
        if (!wanted)
            g_off_reason = forced == 0 ? "disabled by KILN_MESH_GLOW_PATCH=0" : "disabled by kiln.json ui.meshGlowPatch";
        else if (!overlay_drawing_on())
            g_off_reason = "Kiln's overlay Vulkan hooks are off (" + g_overlay_reason + ")";
    }
    const bool on = wanted && overlay_drawing_on();
    g_on.store(on, std::memory_order_release);
    g_mesh_glow_watch.store(on, std::memory_order_relaxed);
    if (on) {
        g_swap.say(KILN_LOG_INFO, "on (kiln.json \"ui\": {\"meshGlowPatch\": false} or KILN_MESH_GLOW_PATCH=0 turns it off)");
    } else if (!wanted) {
        g_swap.say(KILN_LOG_INFO, "off (%s)", forced == 0 ? "KILN_MESH_GLOW_PATCH=0" : "kiln.json ui.meshGlowPatch");
    } else {
        g_swap.say(KILN_LOG_INFO, "off (Kiln's overlay hooks are off: %s)", g_overlay_reason.c_str());
    }
}

bool mesh_glow_shader_on() { return g_on.load(std::memory_order_acquire); }

uint32_t mesh_glow_shaders_patched() { return g_patched.load(std::memory_order_acquire); }

bool mesh_glow_shader_offsets(uint32_t* member3_off, uint32_t* member4_off) {
    const uint32_t o3 = g_m3_off.load(std::memory_order_acquire);
    const uint32_t o4 = g_m4_off.load(std::memory_order_acquire);
    if (o3 == UINT32_MAX || o4 == UINT32_MAX || g_patched.load(std::memory_order_acquire) == 0) return false;
    if (member3_off) *member3_off = o3;
    if (member4_off) *member4_off = o4;
    return true;
}

bool mesh_glow_shader_watch_missed() {
    return !g_mesh_glow_watch.load(std::memory_order_relaxed) && g_patched.load(std::memory_order_acquire) == 0;
}

std::string mesh_glow_shader_off_reason() {
    std::lock_guard<std::mutex> lk(g_mu);
    return g_off_reason;
}

void mesh_glow_shader_present() {
    if (g_presents.fetch_add(1, std::memory_order_relaxed) + 1 < kPresentsWatched) return;
    if (!g_mesh_glow_watch.exchange(false, std::memory_order_relaxed)) return;
    if (g_patched.load(std::memory_order_relaxed) == 0 && g_swap.candidates() == 0)
        g_swap.say(KILN_LOG_WARN, "no Model_GBuffer fragment shader was found on this game build: held-weapon glow has no effect");
}

bool mesh_glow_create_shader_module(const MeshGlowReal& real, VkDevice device, const VkShaderModuleCreateInfo* info,
                                    const VkAllocationCallbacks* allocator, VkShaderModule* module, VkResult* out_result) {
    return g_swap.create_shader_module(swap_real(real), device, info, allocator, module, out_result, entry_for(info), &told_refused);
}

void mesh_glow_destroy_shader_module(VkDevice device, VkShaderModule module) { g_swap.forget_live_module(device, module); }

void mesh_glow_device_gone(VkDevice device) { g_swap.device_gone(device); }

VkResult mesh_glow_create_graphics_pipelines(const MeshGlowReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                           const VkGraphicsPipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                                           VkPipeline* pipelines) {
    if (!g_on.load(std::memory_order_acquire))
        return real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);
    return g_swap.create_graphics_pipelines(swap_real(real), device, cache, count, infos, allocator, pipelines, &told_patched, &told_refused,
                                            [] {});
}

}  // namespace kui
