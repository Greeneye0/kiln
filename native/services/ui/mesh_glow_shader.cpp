// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json; DESIGN 8.1 G15)
// kiln.ui: the Vulkan hooks on the game's model G-buffer fragment shaders (mesh_glow_patch.h, overlay_patch.h): one
// swap for the held-weapon glow (kiln#325) and the whole-character overlay.
//
// What a shader becomes:
//  - the glow copy (mesh_glow::patch), while the glow is on. Without a mod that uses overlays this is all there is: the
//    same module and the same record as before overlays existed.
//  - with the overlay linked in (overlay_patch::link, over the glow copy, or over the game's own with the glow off),
//    when an installed mod uses overlays. That is decided at the game's first G-buffer shader and holds for the
//    session: later is too late for the shaders already made.
//
// The same 4-layer safety model as fog_shader.cpp (kiln#203):
//  1) The matchers (mesh_glow::patch, overlay_patch::link) refuse any module they do not fully understand. A refused
//     overlay leaves the glow copy; a refused glow leaves the game's shader.
//  2) Driver refusal at vkCreateShaderModule or vkCreateGraphicsPipelines falls back to the game's original module in
//     the same call and records that copy in kiln/state/mesh-glow-patch.off. A refused copy with the overlay is
//     recorded as itself, so the next start uses the glow copy.
//  3) Crash marker kiln/state/mesh-glow-patch.trying catches a driver crash during graphics pipeline compilation and
//     places that copy on mesh-glow-patch.off at the next launch.
//  4) kiln.json "ui": {"meshGlowPatch": false} or KILN_MESH_GLOW_PATCH=0 turns the glow off; "overlayPatch" or
//     KILN_OVERLAY_PATCH turns overlays off (false, 0) or on with no mod asking (true, 1).
// A shader that goes without the overlay, for whatever reason, turns overlays off for the session: a character drawn by
// several of them would otherwise carry an overlay on some parts only.
//
// A mod that asks too late (its first call comes while the game runs, and Kiln could not see it before: native code, or a
// type named through reflection) leaves kiln/state/character-overlays.wanted, which counts as asking at the next start.
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <filesystem>
#include <iterator>
#include <mutex>
#include <string>
#include <vector>

#include "mesh_glow_patch.h"
#include "mesh_glow_shader.h"
#include "overlay_patch.h"
#include "shader_swap.h"
#include "subsurface_shader.h"
#include "subsurface_mark.h"
#include "shaders/model_overlay_spv.h"
#include "ui.h"

namespace kui {

std::atomic<bool> g_mesh_glow_watch{false};

namespace {

using shader_swap::Entry;
using shader_swap::fnv64;

constexpr uint32_t kPresentsWatched = 600;
constexpr char kWantedFile[] = "character-overlays.wanted";  // in kiln/state: a mod asked too late last time

// kiln/state/mesh-glow-patch.off and .trying, the patched modules and the pipeline fallback (shader_swap.h). A glow copy
// depends only on the game's shader: "<size>-<hash> v<kPatchVersion>". A copy with the overlay also names itself:
// "<size>-<hash>-<copy's hash> v<kLinkVersion>".
shader_swap::Swap g_swap({
    "mesh glow patch",
    "G-buffer shader",
    "mesh-glow-patch.off",
    "mesh-glow-patch.trying",
    mesh_glow::kPatchVersion,
    false,
    32,  // cache misses for G-buffer candidates
    overlay_patch::kLinkVersion,
});

std::atomic<bool> g_on{false};    // the hooks do something: the glow, or overlays
std::atomic<bool> g_glow{false};  // the glow's half
std::atomic<uint32_t> g_presents{0}, g_patched{0}, g_linked{0};  // pipelines made with the glow, with the overlay
std::atomic<bool> g_overlay_demand{false};  // a mod uses overlays
std::atomic<bool> g_overlay_remembered{false};  // one asked too late last time (kWantedFile)
// Verified byte offsets of RenderInstanceData members 3 and 4, published once a patched shader succeeds.
std::atomic<uint32_t> g_m3_off{UINT32_MAX}, g_m4_off{UINT32_MAX};

std::mutex g_mu;  // below; taken inside g_swap's lock by the patcher, never around it
uint32_t g_cached_m3_off = UINT32_MAX, g_cached_m4_off = UINT32_MAX;  // under g_swap's lock (the patcher runs there)
std::string g_off_reason;
int g_overlay_switch = -1;  // KILN_OVERLAY_PATCH or kiln.json ui.overlayPatch: 1, 0, or -1 (on when a mod uses overlays)
bool g_overlay_decided = false, g_overlay_link = false;  // at the first G-buffer shader
std::string g_overlay_off;  // why overlays can't be drawn this session ("" while they can)

constexpr const char* kRestart = "restart the game: no mod used overlays when it started";

bool overlay_asked() { return g_overlay_demand.load(std::memory_order_acquire) || g_overlay_remembered.load(std::memory_order_acquire); }

// ---- guarded game memory reads (no C++ objects in __try frames) ----
__declspec(noinline) bool seh_candidate(const uint32_t* words, size_t count) {
    __try {
        return mesh_glow::candidate(words, count);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_mark(const uint32_t* words, size_t count) {
    __try {
        return subsurface::mark_candidate(words, count);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Overlays are off for the session, for this reason (the first one stands, and is the one log line).
void overlay_off(const std::string& why) {
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (!g_overlay_off.empty()) return;
        g_overlay_off = why;
    }
    g_swap.say(KILN_LOG_WARN, "character overlays are off: %s", why.c_str());
}

// Whether this shader gets the overlay linked in: decided once, at the first one.
bool link_wanted() {
    std::lock_guard<std::mutex> lk(g_mu);
    if (!g_overlay_decided) {
        g_overlay_decided = true;
        g_overlay_link = g_overlay_switch == 1 || (g_overlay_switch < 0 && overlay_asked());
    }
    return g_overlay_link && g_overlay_off.empty();
}

// A shader stays without the overlay although a mod uses overlays: they are off for every shader.
void overlay_left_out(const std::string& why) {
    if (link_wanted()) overlay_off(why);
}

// The copy with the overlay in it, into e.patched with its record's hash. False: the overlay is off (and why).
bool link_overlay(Entry& e, const std::vector<uint32_t>& base) {
    std::vector<uint32_t> linked;
    overlay_patch::Info info;
    if (overlay_patch::link(base.data(), base.size(), overlay_patch::kBlockSpv, std::size(overlay_patch::kBlockSpv), &linked,
                            &info) != overlay_patch::Verdict::linked) {
        overlay_off(std::string("this game version's character shader can't carry it (") + info.why + ")");
        return false;
    }
    shader_swap::Key key = e.key;
    key.result = fnv64(linked.data(), linked.size() * 4);
    if (g_swap.off_locked(key)) {
        overlay_off("the graphics driver refused the shader before (delete kiln/state/mesh-glow-patch.off to try again)");
        return false;
    }
    e.key = key;
    e.patched = std::move(linked);
    return true;
}

// Runs once per distinct candidate, under g_swap's lock.
shader_swap::Verdict patch_glow(Entry& e) {
    mesh_glow::Info found;
    std::vector<uint32_t> glow;
    const auto verdict = mesh_glow::patch(e.original.data(), e.original.size(), &glow, &found);
    if (verdict == mesh_glow::Verdict::patched) {
        if (g_cached_m3_off != UINT32_MAX && (found.member3_offset != g_cached_m3_off || found.member4_offset != g_cached_m4_off)) {
            g_swap.say(KILN_LOG_WARN,
                       "a G-buffer shader (%llu B) had mismatched RenderInstanceData offsets (+%u/+%u vs +%u/+%u): left as the game made it",
                       static_cast<unsigned long long>(e.key.size), found.member3_offset, found.member4_offset, g_cached_m3_off,
                       g_cached_m4_off);
            overlay_left_out("this game version's character shaders can't carry it (they lay out their instance data differently)");
            return shader_swap::Verdict::leave;
        }
        g_cached_m3_off = found.member3_offset;
        g_cached_m4_off = found.member4_offset;
        e.facts[0] = found.member3_offset;
        e.facts[1] = found.member4_offset;
        const bool glow_on = g_glow.load(std::memory_order_acquire);
        if (!glow_on) return shader_swap::Verdict::leave;
        e.patched = std::move(glow);
        return shader_swap::Verdict::patched;
    }
    if (verdict != mesh_glow::Verdict::no_site && verdict != mesh_glow::Verdict::not_candidate) {
        // Billboard_GBuffer_GpuCulling2_Instanced has no highlight block (no_site); only warn on real mismatches.
        g_swap.say(KILN_LOG_WARN, "a G-buffer shader (%llu B) was left as the game made it: %s", static_cast<unsigned long long>(e.key.size),
                   found.why);
        overlay_left_out(std::string("one of this game version's character shaders can't carry it (") + found.why + ")");
    }
    return shader_swap::Verdict::leave;
}

// Keep both copies. The overlay must see the marked word, while the retry must have no trace of the mark.
shader_swap::Verdict patch_entry(Entry& e, bool glow, bool mark, subsurface::Info& found, bool& refused) {
    using V = shader_swap::Verdict;
    auto result = glow ? patch_glow(e) : V::leave;
    const auto& base = result == V::patched ? e.patched : e.original;
    if (mark) {
        try {
            auto m = std::make_unique<Entry>();
            m->key = e.key;
            m->base = &e;
            const auto verdict = subsurface::patch_mark(base.data(), base.size(), &m->patched, &found);
            if (verdict == subsurface::Verdict::patched && !m->patched.empty()) {
                m->usable = true;
                e.extra = std::move(m);
            } else {
                refused = verdict != subsurface::Verdict::not_candidate;
            }
        } catch (...) {
            refused = true;
        }
    }
    if (e.facts[0] != UINT32_MAX && link_wanted()) {
        if (link_overlay(e, base)) {
            result = V::patched;
            if (e.extra && !link_overlay(*e.extra, e.extra->patched)) e.extra.reset();
        }
    }
    return result;
}

Entry* entry_for(const VkShaderModuleCreateInfo* info) noexcept {
    bool glow = false, mark = false, refused = false;
    subsurface::Info found;
    const auto got = g_swap.entry_for(info, [&](const uint32_t* w, size_t n) {
        mark = subsurface::wanted() && seh_mark(w, n);
        glow = g_on.load(std::memory_order_acquire) && seh_candidate(w, n);
        return mark || glow;
    }, [&](Entry& e) { return patch_entry(e, glow, mark, found, refused); });
    // Capability subscribers can query the glow or start another shader build immediately.
    if (refused) subsurface::refused(subsurface::Part::mark, found.why);
    // an off list from before overlays: the shader stays the game's own
    if (got.fresh && got.off_listed)
        overlay_left_out("the graphics driver refused the glow in one of the shaders before (delete kiln/state/mesh-glow-patch.off "
                         "to try again)");
    return got.entry;
}

void told_patched(Entry& e) {
    const bool glow = g_glow.load(std::memory_order_acquire), overlay = e.key.result != 0;
    // Publish verified RenderInstanceData member 3 and member 4 byte offsets (must agree across all patched variants).
    uint32_t expected3 = UINT32_MAX;
    g_m3_off.compare_exchange_strong(expected3, e.facts[0], std::memory_order_acq_rel);
    uint32_t expected4 = UINT32_MAX;
    g_m4_off.compare_exchange_strong(expected4, e.facts[1], std::memory_order_acq_rel);
    // The overlay's first: once either count is up, the upload tap writes the glow, and with the overlay in the shaders it
    // has to clear the bytes the overlay reads.
    if (overlay) g_linked.fetch_add(1, std::memory_order_release);
    if (glow) g_patched.fetch_add(1, std::memory_order_release);
    g_mesh_glow_watch.store(false, std::memory_order_relaxed);
    if (e.told.exchange(true)) return;
    g_swap.say(KILN_LOG_INFO, "patched Model_GBuffer fragment shader (%llu B, RenderInstanceData +%u/+%u): %s enabled",
               static_cast<unsigned long long>(e.key.size), e.facts[0], e.facts[1],
               glow && overlay ? "held-weapon glow and character overlays" : overlay ? "character overlays" : "held-weapon glow");
}

void told_refused(const Entry& e, VkResult why) {
    if (!e.key.result) {
        g_swap.say(KILN_LOG_WARN, "the driver refused the patched G-buffer shader (%d): the game's own is used, and stays so for this shader",
                   static_cast<int>(why));
        return;
    }
    g_swap.say(KILN_LOG_WARN,
               "the driver refused the patched G-buffer shader with the character overlay (%d): the game's own is used now, and the "
               "shader goes without the overlay from the next start",
               static_cast<int>(why));
    overlay_off("the graphics driver refused the shader (delete kiln/state/mesh-glow-patch.off to try again)");
}

shader_swap::Real swap_real(const MeshGlowReal& real) { return {real.create_shader_module, real.create_graphics_pipelines, real.gdpa}; }

subsurface::Shader mark_shader(const Entry& e) { return {subsurface::Part::mark, static_cast<size_t>(e.key.size), e.key.hash}; }

void mark_refused(Entry& e, VkResult why) {
    if (e.usable.exchange(false)) subsurface::driver_refused(mark_shader(e), why);
}

struct MarkBatch {
    const MeshGlowReal& real;
    VkDevice device;
    VkPipelineCache cache;
    uint32_t count;
    const VkGraphicsPipelineCreateInfo* infos;
    const VkAllocationCallbacks* allocator;
    VkPipeline* pipelines;

    std::optional<VkResult> try_batch(const std::vector<shader_swap::Swap::Match>& matched) const {
        Entry* mark = nullptr;
        for (const auto& m : matched) {
            if (!m.entry->allowed()) return {};
            if (m.entry->base) mark = m.entry;
        }
        VkResult r;
        {
            subsurface::Attempt guard(mark_shader(*mark));
            if (!guard) return {};
            r = real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);
        }
        const uint32_t attempted = r < VK_SUCCESS ? shader_swap::Swap::attempted_count(count, infos, pipelines) : count;
        for (const auto& m : matched) {
            if (m.pipeline >= attempted) continue;
            Entry* base = m.entry->base;
            if (pipelines[m.pipeline] && r >= VK_SUCCESS) {
                if (!base || base->usable.load()) told_patched(base ? *base : *m.entry);
            } else if (base && r < VK_SUCCESS && r != VK_ERROR_DEVICE_LOST && !pipelines[m.pipeline]) {
                mark_refused(*m.entry, r);
            }
        }
        return r;
    }

    VkResult make_base(Entry* base, const VkShaderModuleCreateInfo* info, VkShaderModule* module) const {
        VkResult r;
        if (g_swap.create_shader_module(swap_real(real), device, info, allocator, module, &r, base, &told_refused)) return r;
        return real.create_shader_module(device, info, allocator, module);
    }

    VkResult retry(const VkGraphicsPipelineCreateInfo* copy) const {
        return mesh_glow_create_graphics_pipelines(real, device, cache, count, copy, allocator, pipelines);
    }
};

// kiln.json "ui": {"overlayPatch": ...} as it is written: 1, 0, or -1 when it says neither.
int overlay_switch() {
    const int forced = chat_env_switch("KILN_OVERLAY_PATCH");
    if (forced >= 0) return forced;
    const bool a = chat_kiln_json_option("overlayPatch", true);
    return a == chat_kiln_json_option("overlayPatch", false) ? static_cast<int>(a) : -1;
}

}  // namespace

void mesh_glow_shader_start() {
    const int forced = chat_env_switch("KILN_MESH_GLOW_PATCH");
    const bool wanted = forced >= 0 ? forced == 1 : chat_kiln_json_option("meshGlowPatch", true);
    const int overlays = overlay_switch();
    const auto wanted_file = shader_swap::state_file(kWantedFile);
    g_overlay_remembered.store(!shader_swap::read_text(wanted_file).empty(), std::memory_order_release);
    shader_swap::remove_file(wanted_file);  // for this start only: a mod that still asks late leaves it again
    if (g_swap.load_files())
        g_swap.say(KILN_LOG_WARN,
                   "the game ended while its patched G-buffer shader was being compiled last time: that copy is not used again (delete kiln/state/mesh-glow-patch.off to try again)");
    {
        std::lock_guard<std::mutex> lk(g_mu);
        g_off_reason.clear();
        g_overlay_off.clear();
        g_overlay_switch = overlays;
        g_overlay_decided = g_overlay_link = false;
        if (!wanted)
            g_off_reason = forced == 0 ? "disabled by KILN_MESH_GLOW_PATCH=0" : "disabled by kiln.json ui.meshGlowPatch";
        else if (!overlay_drawing_on())
            g_off_reason = "Kiln's overlay Vulkan hooks are off (" + g_overlay_reason + ")";
        if (!overlay_drawing_on())
            g_overlay_off = "Kiln's overlay Vulkan hooks are off (" + g_overlay_reason + ")";
        else if (overlays == 0)
            g_overlay_off = chat_env_switch("KILN_OVERLAY_PATCH") == 0 ? "disabled by KILN_OVERLAY_PATCH=0"
                                                                       : "disabled by kiln.json ui.overlayPatch";
    }
    const bool glow = wanted && overlay_drawing_on();
    const bool on = glow || (overlay_drawing_on() && (overlays == 1 || (overlays < 0 && overlay_asked())));
    g_glow.store(glow, std::memory_order_release);
    g_on.store(on, std::memory_order_release);
    g_mesh_glow_watch.store(on, std::memory_order_relaxed);
    if (glow) {
        g_swap.say(KILN_LOG_INFO, "on (kiln.json \"ui\": {\"meshGlowPatch\": false} or KILN_MESH_GLOW_PATCH=0 turns it off)");
    } else if (!wanted) {
        g_swap.say(KILN_LOG_INFO, "off (%s)", forced == 0 ? "KILN_MESH_GLOW_PATCH=0" : "kiln.json ui.meshGlowPatch");
    } else {
        g_swap.say(KILN_LOG_INFO, "off (Kiln's overlay hooks are off: %s)", g_overlay_reason.c_str());
    }
}

void overlay_shader_demand() {
    if (g_overlay_demand.exchange(true, std::memory_order_acq_rel)) return;
    bool asked_late = false, late = false, install = false;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (!g_overlay_off.empty()) return;
        // With the hooks off nothing saw the game's shaders: once it has drawn a frame they are made.
        if (!g_overlay_decided && !g_on.load(std::memory_order_acquire) && vk_presents()) g_overlay_decided = true;
        asked_late = g_overlay_decided;
        late = g_overlay_decided && !g_overlay_link;
        install = !late && !g_on.load(std::memory_order_acquire);
    }
    // Kiln did not see this mod before the game made its shaders, and may not the next time either.
    if (asked_late) shader_swap::write_text(shader_swap::state_file(kWantedFile), "a mod used character overlays\n", false);
    if (late) {
        g_swap.say(KILN_LOG_WARN, "a mod uses character overlays: %s", kRestart);
        return;
    }
    g_swap.say(KILN_LOG_INFO, "a mod uses character overlays: they go into the game's G-buffer shaders");
    if (install) {  // the glow is off, so the hooks were not wanted until now
        g_on.store(true, std::memory_order_release);
        g_mesh_glow_watch.store(true, std::memory_order_relaxed);
        vk_install();
    }
}

bool overlay_shader_on(std::string* why, bool* choice) {
    const auto off = [&](const std::string& text) {
        if (why) *why = text;
        return false;
    };
    if (choice) *choice = false;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (!g_overlay_off.empty()) {
            if (choice) *choice = g_overlay_switch == 0;  // switched off, not refused
            return off(g_overlay_off);
        }
        const bool wanted = g_overlay_switch == 1 || overlay_asked();
        if (choice) *choice = !wanted || (g_overlay_decided && !g_overlay_link);
        if (!wanted) return off("no installed mod uses character overlays");
        if (g_overlay_decided && !g_overlay_link) return off(kRestart);
        if (choice) *choice = false;
    }
    if (!g_mesh_glow_watch.load(std::memory_order_relaxed) && !g_linked.load(std::memory_order_acquire) &&
        g_presents.load(std::memory_order_relaxed) >= kPresentsWatched)
        return off("no Model_GBuffer fragment shader was patched on this game build");
    if (why) why->clear();
    return true;
}

bool overlay_shader_offsets(uint32_t* member3_off, uint32_t* member4_off) {
    const uint32_t o3 = g_m3_off.load(std::memory_order_acquire);
    const uint32_t o4 = g_m4_off.load(std::memory_order_acquire);
    if (o3 == UINT32_MAX || o4 == UINT32_MAX || !g_linked.load(std::memory_order_acquire) || !overlay_shader_on(nullptr))
        return false;
    if (member3_off) *member3_off = o3;
    if (member4_off) *member4_off = o4;
    return true;
}

bool overlay_shader_linked(uint32_t* member3_off, uint32_t* member4_off) {
    const uint32_t o3 = g_m3_off.load(std::memory_order_acquire);
    const uint32_t o4 = g_m4_off.load(std::memory_order_acquire);
    if (o3 == UINT32_MAX || o4 == UINT32_MAX || !g_linked.load(std::memory_order_acquire)) return false;
    if (member3_off) *member3_off = o3;
    if (member4_off) *member4_off = o4;
    return true;
}

bool mesh_glow_swap_on() { return g_on.load(std::memory_order_acquire); }

bool mesh_glow_shader_on() { return g_glow.load(std::memory_order_acquire); }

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
    if (g_patched.load(std::memory_order_relaxed) == 0 && g_linked.load(std::memory_order_relaxed) == 0 && g_swap.candidates() == 0)
        g_swap.say(KILN_LOG_WARN, "no Model_GBuffer fragment shader was found on this game build: %s",
                   g_glow.load(std::memory_order_acquire) ? "held-weapon glow has no effect" : "character overlays have no effect");
}

bool mesh_glow_create_shader_module(const MeshGlowReal& real, VkDevice device, const VkShaderModuleCreateInfo* info,
                                    const VkAllocationCallbacks* allocator, VkShaderModule* module, VkResult* out_result) {
    Entry* entry = entry_for(info);
    if (!entry || !module) return false;
    if (entry->extra && entry->extra->allowed() &&
        subsurface::can_retry(subsurface::Part::mark, device, real.gdpa, real.create_graphics_pipelines != nullptr)) {
        Entry& m = *entry->extra;
        bool tried = false;
        {
            subsurface::Attempt guard(mark_shader(m));
            if (guard) tried = g_swap.create_tracked(device, info, module, &m, out_result, [&](const auto* copy) {
                return real.create_shader_module(device, copy, allocator, module);
            });
        }
        if (tried) {
            if (*out_result == VK_SUCCESS) {
                subsurface::patched();
                return true;
            }
            if (*out_result == VK_ERROR_DEVICE_LOST) return true;
            mark_refused(m, *out_result);
        }
    }
    return g_swap.create_shader_module(swap_real(real), device, info, allocator, module, out_result, entry, &told_refused);
}

void mesh_glow_destroy_shader_module(VkDevice device, VkShaderModule module) { g_swap.forget_live_module(device, module); }

void mesh_glow_device_gone(VkDevice device) { g_swap.device_gone(device); }

VkResult mesh_glow_create_graphics_pipelines(const MeshGlowReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                           const VkGraphicsPipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                                           VkPipeline* pipelines) {
    return g_swap.create_graphics_pipelines(swap_real(real), device, cache, count, infos, allocator, pipelines, &told_patched, &told_refused,
                                            [] { overlay_left_out("kiln/state/mesh-glow-patch.trying can't be written"); },
                                            MarkBatch{real, device, cache, count, infos, allocator, pipelines});
}

}  // namespace kui
