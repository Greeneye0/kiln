// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json; DESIGN 8.1 G15)
// kiln.ui: transparent materials' hooks in the game's Grid pass (Kiln 1.0; docs/kiln/modding/materials.md, docs/re/shaders.md 3).
//
// kiln.vfx links this start's transparent materials' hooks into one surface module at boot and grafts it into a fragment shader
// on request (kiln.internal.vfx.surface: cook/spvlink.cpp graft_grid_surface, which keeps every instruction of the game's shader
// and selects the hook's colour only for a record whose tag is Kiln's). kiln.ui hands kiln.vfx a copy of each fragment shader
// that may be the Grid pass's, hands the driver what comes back, and tells kiln.vfx how it went (the row vfx.surface_transparent).
// Wherever the hooks do not run, a transparent material draws the game's grid in its tint (the owner's fallback, 2026-12-20).
//
// The safety model of fog_shader.cpp (kiln#203) and mesh_glow_shader.cpp (kiln#325), with mesh glow's module swap (shader_swap.h):
//  1) kiln.vfx's structural graft refuses any shader it does not fully understand (the game's shader stays as it is).
//  2) Driver refusal at vkCreateShaderModule or vkCreateGraphicsPipelines falls back to the game's shader in the same call and
//     records the grafted shader in kiln/state/surface-patch.off.
//  3) Crash marker kiln/state/surface-patch.trying catches a driver crash while it compiles a pipeline with the grafted shader
//     and puts that shader on surface-patch.off at the next start.
//  4) kiln.json "ui": {"surfacePatch": false} or KILN_SURFACE_PATCH=0 turns it off completely.
// Unlike mesh glow's, a record names the grafted result as well ("<size>-<game shader hash>-<grafted hash> v1"): the result depends on
// this start's mods, so another set of hooks is tried again.
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

#include "../vfx/kiln_vfx_surface_internal.h"
#include "services/kiln_caps.h"
#include "shader_swap.h"
#include "surface_shader.h"
#include "ui.h"

namespace kui {

std::atomic<bool> g_surface_watch{true};

namespace {

using shader_swap::Entry;
using shader_swap::fnv64;

constexpr uint32_t kGraftVersion = 1;       // what a record of surface-patch.off was written for (this file's handling)
constexpr uint32_t kPresentsWatched = 600;  // when the "no Grid shader yet" line is written (it changes nothing)

shader_swap::Swap g_swap({
    "surface patch",
    "Grid shader",
    "surface-patch.off",
    "surface-patch.trying",
    kGraftVersion,
    true,
    64,  // cache misses for unrelated shaders with a 40-byte record array
});

std::once_flag g_start_once;
std::atomic<bool> g_on{false};
std::atomic<uint32_t> g_presents{0}, g_grafted{0}, g_runs{0};

std::mutex g_mu;  // the lines below
bool g_said_table = false, g_told_policy = false;
std::string g_off_reason;  // why the switch is off (empty: on)

// A fragment shader that may be the Grid pass's: a SPIR-V module with a Fragment entry point and a buffer of 40-byte records
// (RenderMaterialResource's Grid record). Reads only the module's head (up to its first function); kiln.vfx decides.
bool candidate(const uint32_t* w, size_t count) {
    if (count < 5 || w[0] != 0x07230203u) return false;
    bool fragment = false, stride40 = false;
    for (size_t i = 5; i < count;) {
        const uint32_t op = w[i] & 0xffffu, wc = w[i] >> 16;
        if (wc == 0 || i + wc > count) return false;
        if (op == 54) break;                                                          // OpFunction: the head is over
        if (op == 15 && wc >= 3 && w[i + 1] == 4) fragment = true;                    // OpEntryPoint Fragment
        if (op == 71 && wc == 4 && w[i + 2] == 6 && w[i + 3] == 40) stride40 = true;  // OpDecorate ArrayStride 40
        i += wc;
    }
    return fragment && stride40;
}

// ---- guarded game memory reads (no C++ objects in __try frames) ----
__declspec(noinline) bool seh_candidate(const uint32_t* words, size_t count) {
    __try {
        return candidate(words, count);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// kiln.internal.vfx.surface v1 exactly, or none: without it the game's shader stays as it is.
const KilnVfxSurfaceInternalApi* vfx_table() {
    if (!g_api || !g_api->service) return nullptr;
    const auto* t = static_cast<const KilnVfxSurfaceInternalApi*>(
        g_api->service(KilnStr{KILN_VFX_SURFACE_INTERNAL_SERVICE, sizeof(KILN_VFX_SURFACE_INTERNAL_SERVICE) - 1},
                       KILN_VFX_SURFACE_INTERNAL_VERSION));
    if (t && t->header.version == KILN_VFX_SURFACE_INTERNAL_VERSION && t->header.size >= sizeof(KilnVfxSurfaceInternalApi) &&
        t->status && t->graft && t->report)
        return t;
    if (t) {
        bool say_it = false;
        {
            std::lock_guard<std::mutex> lk(g_mu);
            say_it = !g_said_table;
            g_said_table = true;
        }
        if (say_it)
            g_swap.say(KILN_LOG_WARN, "kiln.vfx's surface table is another version (v%u, %u B): the game's Grid shader stays as it is",
                       t->header.version, t->header.size);
    }
    return nullptr;
}

void tell_vfx(uint32_t state, uint32_t reason, const std::string& why) {
    // A matched shader (even one the graft refused) ends the "no Grid shader yet" watch.
    g_surface_watch.store(false, std::memory_order_relaxed);
    try {
        if (const KilnVfxSurfaceInternalApi* t = vfx_table()) t->report(state, reason, why.c_str());
    } catch (...) {
    }
}

// What kiln.vfx makes of one candidate (under g_swap's lock, once per distinct code). refused: the Grid shader kiln.vfx would not
// graft, and why.
shader_swap::Verdict graft_entry(Entry& e, std::string* refused) {
    const KilnVfxSurfaceInternalApi* t = vfx_table();
    if (!t) return shader_swap::Verdict::skip;
    KilnVfxSurfaceStatus st{};
    st.size = sizeof st;
    if (t->status(&st) != KILN_OK || st.bytes == 0) return shader_swap::Verdict::skip;  // no transparent material with a hook this start
    // The grafted shader holds the game's and the module's code: room for both, then exactly what kiln.vfx says it needs.
    std::vector<uint32_t> grafted(e.original.size() + static_cast<size_t>(st.bytes / 4) + 1024);
    char why[512]{};
    size_t got = 0;
    KilnResult rc = t->graft(e.original.data(), e.original.size(), grafted.data(), grafted.size(), &got, why, sizeof why);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL && got > grafted.size()) {
        grafted.resize(got);
        rc = t->graft(e.original.data(), e.original.size(), grafted.data(), grafted.size(), &got, why, sizeof why);
    }
    if (rc == KILN_ERR_NOT_FOUND) return shader_swap::Verdict::leave;  // another shader: kept, never asked again
    if (rc == KILN_ERR_UNAVAILABLE) return shader_swap::Verdict::skip;
    if (rc != KILN_OK || got == 0 || got > grafted.size()) {
        *refused = why[0] ? std::string(why) : "kiln.vfx could not graft it (" + std::to_string(static_cast<int>(rc)) + ")";
        return shader_swap::Verdict::leave;
    }
    grafted.resize(got);
    e.patched = std::move(grafted);
    return shader_swap::Verdict::patched;
}

Entry* entry_for(const VkShaderModuleCreateInfo* info) noexcept {
    if (!g_on.load(std::memory_order_acquire)) return nullptr;
    std::string refused;
    const auto got = g_swap.entry_for(info, &seh_candidate, [&refused](Entry& e) { return graft_entry(e, &refused); });
    if (!refused.empty()) {
        g_swap.say(KILN_LOG_WARN,
                   "the game's Grid shader (%llu B) stays as the game made it: %s; transparent materials draw the game's grid in their tints",
                   static_cast<unsigned long long>(info->codeSize), refused.c_str());
        tell_vfx(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED, "kiln.vfx refused the game's Grid shader: " + refused);
    } else if (got.fresh && got.off_listed) {
        tell_vfx(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED,
                 "the game's Grid shader with these hooks failed in the driver before (kiln/state/surface-patch.off)");
    }
    return got.entry;
}

void told_runs(Entry& e) {
    g_runs.fetch_add(1, std::memory_order_release);
    if (e.told.exchange(true)) return;
    g_swap.say(KILN_LOG_INFO, "the game's Grid shader (%llu B) runs the transparent materials' hooks (%zu B grafted)",
               static_cast<unsigned long long>(e.key.size), e.patched.size() * 4);
    tell_vfx(KILN_VFX_SURFACE_RUNS, KILN_CAP_REASON_NONE, "");
}

void told_refused(const Entry&, VkResult why) {
    g_swap.say(KILN_LOG_WARN,
               "the driver refused the grafted Grid shader (%d): the game's own is used, and stays so for these hooks; transparent "
               "materials draw the game's grid in their tints",
               static_cast<int>(why));
    tell_vfx(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED,
             "the driver refused the grafted Grid shader (VkResult " + std::to_string(static_cast<int>(why)) + ")");
}

void told_marker_failed() {
    tell_vfx(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED, "kiln/state/surface-patch.trying cannot be written");
}

shader_swap::Real swap_real(const SurfaceReal& real) { return {real.create_shader_module, real.create_graphics_pipelines, real.gdpa}; }

// The switch and the state files (surface_shader_on's first call; any thread, possibly while a library loads: files and the
// environment only, no table of another service).
void start() noexcept {
    try {
        const int forced = chat_env_switch("KILN_SURFACE_PATCH");
        const bool wanted = forced >= 0 ? forced == 1 : chat_kiln_json_option("surfacePatch", true);
        if (g_swap.load_files())
            g_swap.say(KILN_LOG_WARN,
                       "the game ended while a pipeline with the grafted Grid shader was being compiled last time: the game's shader stays "
                       "for those hooks (delete kiln/state/surface-patch.off to try again)");
        {
            std::lock_guard<std::mutex> lk(g_mu);
            g_off_reason.clear();
            if (!wanted)
                g_off_reason = forced == 0 ? "turned off by KILN_SURFACE_PATCH=0" : "turned off by kiln.json ui.surfacePatch";
            else if (!overlay_drawing_on())
                g_off_reason = "off because Kiln's overlay Vulkan hooks are off (" + g_overlay_reason + ")";
        }
        const bool on = wanted && overlay_drawing_on();
        g_on.store(on, std::memory_order_release);
        if (on) g_swap.say(KILN_LOG_INFO, "on (kiln.json \"ui\": {\"surfacePatch\": false} or KILN_SURFACE_PATCH=0 turns it off)");
        else if (!wanted) g_swap.say(KILN_LOG_INFO, "off (%s)", forced == 0 ? "KILN_SURFACE_PATCH=0" : "kiln.json ui.surfacePatch");
        else g_swap.say(KILN_LOG_INFO, "off (Kiln's overlay hooks are off: %s)", g_overlay_reason.c_str());
    } catch (...) {
        g_on.store(false, std::memory_order_release);
    }
}

}  // namespace

bool surface_shader_on() {
    std::call_once(g_start_once, &start);
    return g_on.load(std::memory_order_acquire);
}

// No present hook exists in drawing_off mode. Don't consume the notification if a present preceded service registration.
void surface_shader_ready() {
    if (surface_shader_on()) return;
    const auto* t = vfx_table();
    if (!t) return;
    std::string why;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (g_told_policy) return;
        g_told_policy = true;
        why = g_off_reason;
    }
    g_surface_watch.store(false, std::memory_order_relaxed);
    const bool fault = why.empty();
    why = fault ? "kiln.ui could not start its surface patch" : "kiln.ui's surface patch is " + why;
    t->report(KILN_VFX_SURFACE_OFF, fault ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_POLICY, why.c_str());
}

void surface_shader_present() {
    if (!surface_shader_on()) return surface_shader_ready();
    if (g_presents.fetch_add(1, std::memory_order_relaxed) + 1 < kPresentsWatched) return;
    if (!g_surface_watch.exchange(false, std::memory_order_relaxed)) return;
    if (g_grafted.load(std::memory_order_relaxed) == 0) {
        KilnVfxSurfaceStatus st{};
        st.size = sizeof st;
        const KilnVfxSurfaceInternalApi* t = vfx_table();
        if (t && t->status(&st) == KILN_OK && st.bytes)
            g_swap.say(KILN_LOG_WARN, "the game has made no Grid shader yet: the transparent materials' hooks wait for it");
    }
}

bool surface_create_shader_module(const SurfaceReal& real, VkDevice device, const VkShaderModuleCreateInfo* info,
                                  const VkAllocationCallbacks* allocator, VkShaderModule* module, VkResult* out_result) {
    Entry* const entry = entry_for(info);
    if (!g_swap.create_shader_module(swap_real(real), device, info, allocator, module, out_result, entry, &told_refused)) return false;
    // the grafted copy went to the driver (a refusal took the entry off: the game's own was made then)
    if (*out_result == VK_SUCCESS && entry->usable.load(std::memory_order_acquire) &&
        g_grafted.fetch_add(1, std::memory_order_acq_rel) == 0 && g_runs.load(std::memory_order_acquire) == 0)
        tell_vfx(KILN_VFX_SURFACE_GRAFTED, KILN_CAP_REASON_NONE, "");
    return true;
}

void surface_destroy_shader_module(VkDevice device, VkShaderModule module) { g_swap.forget_live_module(device, module); }

void surface_device_gone(VkDevice device) { g_swap.device_gone(device); }

VkResult surface_create_graphics_pipelines(const SurfaceReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                           const VkGraphicsPipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                                           VkPipeline* pipelines) {
    if (!g_on.load(std::memory_order_acquire))
        return real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);
    return g_swap.create_graphics_pipelines(swap_real(real), device, cache, count, infos, allocator, pipelines, &told_runs, &told_refused,
                                            &told_marker_failed);
}

}  // namespace kui
