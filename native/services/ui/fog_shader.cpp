// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// kiln.ui: shared Vulkan hooks for the fog and voxel compute patches (fog_patch.h, brick_patch.h, docs/kiln/render.md).
//
// The game makes each compute shader on one of its Task-Shader threads with three calls in a row: vkCreateShaderModule,
// vkCreateComputePipelines (its pipeline cache, no retry that matters) and vkDestroyShaderModule (docs/re/shaders.md
// section 5). Kiln's Vulkan hooks (vk.cpp) see both creates:
//  - fog_create_shader_module: a module that looks like the fog volume's populate pass (fog::candidate, the game's memory
//    read under a fault guard) is copied, patched (fog::patch) and handed to the driver in place of the game's code. The
//    result is cached by (size, hash) with a byte compare, so the same module is patched once.
//  - fog_create_compute_pipelines: the pipeline that uses the patched module is made with a marker file around it
//    (kiln/state/fog-patch.trying). A driver error there makes the pipeline again from the game's own module in the same call.
// Four layers keep a bad patch from costing the player anything: the matcher refuses what it does not fully understand (the
// module stays the game's own); an error from the driver at the module or the pipeline falls back at once and the shader is
// remembered in kiln/state/fog-patch.off (keyed by size, hash and patch version); a start that ended while the marker existed
// adds those shaders to the same list at the next start. The fog switch controls only the light loop.
// A shader stays on the list until Kiln's patch version changes or the player deletes the file.
//
// Default on. It rides kiln.ui's overlay install: with the overlay's Vulkan hooks off (kiln.json ui.overlay "off",
// KILN_UI_OVERLAY=0, Streamline or OptiScaler frame generation, the overlay crash guard) nothing is hooked here and the game's
// fog is what it is today.
#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <memory>
#include <mutex>
#include <string>
#include <system_error>
#include <vector>

#include "../camera/photo_link.h"
#include "brick_patch.h"
#include "fog_patch.h"
#include "fog_shader.h"
#include "shader_swap.h"
#include "ui.h"

namespace kui {

std::atomic<uint32_t> g_fog_watch{};

namespace {

constexpr size_t kCacheMax = 48;            // one fog shader, 18 voxel variants, room for already-changed copies
constexpr uint32_t kPresentsWatched = 600;  // presents after which "not found" is said, if no candidate came by
constexpr uint32_t kWatchFog = 1, kTellCamera = 2;

std::atomic<bool> g_on{false}, g_compute{false};
std::atomic<uint32_t> g_presents{0}, g_candidates{0}, g_patched{0};

// A successful pipeline is evidence for a variant actually loaded by the
// game. A failed variant always wins, including against parallel compiles.
enum class Shading { unseen, ready, refused };
std::atomic<Shading> g_shading{Shading::unseen};
void shading(bool ok) {
    Shading was = Shading::unseen;
    if (ok) {
        if (!g_shading.compare_exchange_strong(was, Shading::ready)) return;
    } else if (g_shading.exchange(Shading::refused) != Shading::ready) return;
    g_fog_watch.fetch_or(kTellCamera, std::memory_order_release);
}

// the game shader copy, the hash and the kiln/state files, as the graphics-pipeline patches (shader_swap.h)
using shader_swap::fnv64;
using shader_swap::read_text;
using shader_swap::remove_file;
using shader_swap::seh_copy;
using shader_swap::state_file;
using shader_swap::write_text;

// ---- game memory, guarded (no C++ objects in the __try frames) ----
__declspec(noinline) bool seh_candidate(const uint32_t* words, size_t count, bool* compute) {
    __try {
        return fog::candidate(words, count, compute);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ---- a shader's identity ----
struct Key {
    uint64_t size = 0, hash = 0;  // bytes of SPIR-V; FNV-1a 64 of them
    unsigned version = fog::kPatchVersion;
    bool operator==(const Key&) const = default;
};
// One line of fog-patch.off or fog-patch.trying: "<size>-<hash> v<patch version>"
std::string record_of(const Key& key) {
    char b[80];
    std::snprintf(b, sizeof b, "%llu-%016llx v%u", static_cast<unsigned long long>(key.size), static_cast<unsigned long long>(key.hash),
                  key.version);
    return b;
}
bool parse_record(const std::string& line, Key* key, unsigned* version) {
    unsigned long long size = 0, hash = 0;
    unsigned v = 0;
    if (std::sscanf(line.c_str(), "%llu-%llx v%u", &size, &hash, &v) != 3) return false;
    *key = Key{size, hash, v};
    *version = v;
    return true;
}

struct Entry {
    Key key;
    std::vector<uint32_t> original;  // the game's code, to rebuild its own module from
    std::vector<uint32_t> patched;   // empty unless the patcher said patched
    uint32_t set = UINT32_MAX, binding = UINT32_MAX;  // the lights buffer, for the log
    std::atomic<bool> usable{false};  // the patched code may be used: not on the off list, not refused since
    std::atomic<bool> told{false};    // the "patched" line was logged
    unsigned compiling{};            // g_mu held
    bool already{};                  // both rays were fixed before Vulkan
    bool voxel() const { return key.version == brick::kPatchVersion; }
};

std::mutex g_mu;  // the cache, the off list, the marker's users and the files
std::vector<std::unique_ptr<Entry>> g_cache;  // never shrinks: a pointer to an entry stays valid for the process
std::vector<Key> g_off;                       // this patch version's records
std::filesystem::path g_off_path, g_trying_path;
bool g_said_cache_full = false, g_said_marker = false;

// What the game's thread made last: its module, which the next vkCreateComputePipelines should use if it is the patched one.
struct Last {
    VkShaderModule module = VK_NULL_HANDLE;
    Entry* entry = nullptr;
};
thread_local Last t_last;

void say(int level, const char* fmt, ...) {
    char b[400];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    logf(level, "ui: fog patch: %s", b);
}


bool is_off(const Key& key) {  // g_mu held
    for (const Key& k : g_off)
        if (k == key) return true;
    return false;
}
// The shader is the game's own for the rest of the session and, written down, for the next starts.
void add_off(const Key& key) {
    std::lock_guard<std::mutex> lk(g_mu);
    if (!is_off(key)) {
        g_off.push_back(key);
        write_text(g_off_path, record_of(key) + "\n", true);
    }
    for (auto& e : g_cache)
        if (e->key == key) e->usable.store(false, std::memory_order_release);
}

// Different variants can compile on different Task-Shader threads at once.
// Keep one line per distinct in-flight module, even when fog overlaps voxels.
bool write_marker() noexcept {
    try {
        std::string lines;
        for (auto& e : g_cache) if (e->compiling) lines += record_of(e->key) + "\n";
        if (!lines.empty()) return write_text(g_trying_path, lines, false);
        remove_file(g_trying_path);
        return true;
    } catch (...) { return false; }
}
bool marker_begin(Entry& entry) {
    std::lock_guard<std::mutex> lk(g_mu);
    if (entry.compiling++ || write_marker()) return true;
    --entry.compiling;
    write_marker();
    return false;
}
void marker_end(Entry& entry) {
    std::lock_guard<std::mutex> lk(g_mu);
    if (!--entry.compiling) write_marker();
}

// The entry for a shader module the game is about to make, or null when it is not a fog-volume candidate (the patch is off,
// or the call is not one we can read, or the cache is full). Never throws.
Entry* entry_for(const VkShaderModuleCreateInfo* info) noexcept {
    try {
        if (!compute_patches_on() || !info || !info->pCode || info->codeSize < 20 || (info->codeSize & 3)) return nullptr;
        const size_t words = info->codeSize / 4;
        bool compute = false;
        const bool is_fog = seh_candidate(info->pCode, words, &compute);
        if (is_fog ? !fog_shader_on() : !(compute && brick::in_range(words))) return nullptr;
        std::vector<uint32_t> code(words);
        if (!seh_copy(code.data(), info->pCode, info->codeSize)) return nullptr;
        if (is_fog) g_candidates.fetch_add(1, std::memory_order_relaxed);
        const Key key{info->codeSize, fnv64(code.data(), info->codeSize), is_fog ? fog::kPatchVersion : brick::kPatchVersion};
        std::vector<uint32_t> patched;
        brick::Verdict voxel = brick::Verdict::unrelated;
        if (!is_fog) {
            // Walk unrelated compute shaders outside the shared file/cache lock.
            {
                std::lock_guard<std::mutex> lk(g_mu);
                for (auto& e : g_cache)
                    if (e->key == key && e->original == code) return e.get();
            }
            voxel = brick::patch(code.data(), words, patched);
            if (voxel == brick::Verdict::unrelated) return nullptr;
            if (voxel == brick::Verdict::partial) {
                shading(false);
                return nullptr;
            }
        }
        std::lock_guard<std::mutex> lk(g_mu);
        for (auto& e : g_cache)
            if (e->key == key && e->original == code) return e.get();
        if (g_cache.size() >= kCacheMax) {
            if (!g_said_cache_full) {
                g_said_cache_full = true;
                say(KILN_LOG_WARN, "more than %zu compute patch candidates: the others stay as the game made them", kCacheMax);
            }
            if (!is_fog) shading(false);
            return nullptr;
        }
        auto e = std::make_unique<Entry>();
        e->key = key;
        e->original = std::move(code);
        if (voxel == brick::Verdict::already) {
            e->already = true;
        } else if (is_off(key)) {
            if (!is_fog) shading(false);
            say(KILN_LOG_WARN, "a %s shader (%llu B) was left as the game made it: it is on kiln/state/fog-patch.off (delete the file to try again)",
                is_fog ? "fog-volume" : "voxel", static_cast<unsigned long long>(key.size));
        } else if (!is_fog) {
            e->patched = std::move(patched);
            e->usable.store(true, std::memory_order_release);
        } else {
            fog::Info found;
            if (fog::patch(e->original.data(), e->original.size(), &e->patched, &found) == fog::Verdict::patched) {
                e->set = found.set;
                e->binding = found.binding;
                e->usable.store(true, std::memory_order_release);
            } else {
                say(KILN_LOG_WARN, "a fog-volume shader (%llu B) was left as the game made it: %s", static_cast<unsigned long long>(key.size), found.why);
            }
        }
        g_cache.push_back(std::move(e));
        return g_cache.back().get();
    } catch (...) {
        return nullptr;
    }
}

void told_patched(Entry& e) {
    g_patched.fetch_add(1, std::memory_order_relaxed);
    g_fog_watch.fetch_and(~kWatchFog, std::memory_order_relaxed);
    if (e.told.exchange(true)) return;
    char where[48] = "set and binding unknown";
    if (e.set != UINT32_MAX && e.binding != UINT32_MAX) std::snprintf(where, sizeof where, "set %u binding %u", e.set, e.binding);
    say(KILN_LOG_INFO, "patched the fog volume's light loop (shader %llu B, %s): mod lights' \"fog\" is honoured",
        static_cast<unsigned long long>(e.key.size), where);
}

void told_refused(const Entry& e, VkResult why) {
    if (e.voxel()) shading(false);
    say(KILN_LOG_WARN, "the driver refused the patched %s shader (%d): the game's own is used, and stays so for this shader",
        e.voxel() ? "voxel" : "fog", static_cast<int>(why));
    add_off(e.key);
}

// The pipelines of one create call, made (again) with the game's own module where the patched one was. `made`: an earlier
// call with these infos filled `pipelines` (a failed create sets what it did not make to VK_NULL_HANDLE), and what it made is
// destroyed first; otherwise `pipelines` is the game's uninitialised output and is never read. False: it could not be done
// (nothing was changed, `result` is not set).
bool remake_with_game_module(const FogReal& real, const Last& last, VkDevice device, VkPipelineCache cache, uint32_t count,
                             const VkComputePipelineCreateInfo* infos, const VkAllocationCallbacks* allocator, VkPipeline* pipelines,
                             bool made, VkResult* result) {
    if (!real.gdpa) return false;
    const auto destroy_pipeline = reinterpret_cast<PFN_vkDestroyPipeline>(real.gdpa(device, "vkDestroyPipeline"));
    const auto destroy_module = reinterpret_cast<PFN_vkDestroyShaderModule>(real.gdpa(device, "vkDestroyShaderModule"));
    if (!destroy_pipeline || !destroy_module) return false;
    std::vector<VkComputePipelineCreateInfo> copy;
    try {
        copy.assign(infos, infos + count);
    } catch (...) {
        return false;
    }
    VkShaderModule own = VK_NULL_HANDLE;
    VkShaderModuleCreateInfo create{};
    create.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
    create.codeSize = last.entry->original.size() * 4;
    create.pCode = last.entry->original.data();
    if (real.create_shader_module(device, &create, allocator, &own) != VK_SUCCESS) return false;
    for (VkComputePipelineCreateInfo& c : copy)
        if (c.stage.module == last.module) c.stage.module = own;
    for (uint32_t i = 0; i < count; ++i) {
        if (made && pipelines[i] != VK_NULL_HANDLE) destroy_pipeline(device, pipelines[i], allocator);
        pipelines[i] = VK_NULL_HANDLE;
    }
    *result = real.create_compute_pipelines(device, cache, count, copy.data(), allocator, pipelines);
    destroy_module(device, own, allocator);
    return true;
}

}  // namespace

// ---- start ----
void fog_shader_start() {
    const int forced = chat_env_switch("KILN_FOG_PATCH");
    const bool wanted = forced >= 0 ? forced == 1 : chat_kiln_json_option("fogPatch", true);
    g_off_path = state_file("fog-patch.off");
    g_trying_path = state_file("fog-patch.trying");
    // The game ended while a patched shader was being compiled: that shader goes on the list.
    std::error_code ec;
    if (!g_trying_path.empty() && std::filesystem::exists(g_trying_path, ec)) {
        const std::string trying = read_text(g_trying_path);
        Key key;
        unsigned version = 0;
        std::string records;
        bool voxel = false;
        for (size_t at = 0; at < trying.size();) {
            size_t end = trying.find('\n', at);
            if (end == std::string::npos) end = trying.size();
            if (parse_record(trying.substr(at, end - at), &key, &version)) {
                records += record_of(key) + "\n";
                voxel |= version == brick::kPatchVersion;
            }
            at = end + 1;
        }
        if (!records.empty()) write_text(g_off_path, records, true);
        remove_file(g_trying_path);
        if (!records.empty())
            say(KILN_LOG_WARN, "the game ended while its patched %s shader was being compiled last time: the active shaders stay as the game made them (delete kiln/state/fog-patch.off to try again)",
                voxel ? "voxel" : "fog");
    }
    {
        std::lock_guard<std::mutex> lk(g_mu);
        g_off.clear();
        const std::string off = read_text(g_off_path);
        for (size_t at = 0; at < off.size();) {
            size_t end = off.find('\n', at);
            if (end == std::string::npos) end = off.size();
            Key key;
            unsigned version = 0;
            if (parse_record(off.substr(at, end - at), &key, &version) &&
                (version == fog::kPatchVersion || version == brick::kPatchVersion) && !is_off(key)) g_off.push_back(key);
            at = end + 1;
        }
    }
    const bool on = wanted && overlay_drawing_on();
    g_on.store(on, std::memory_order_release);
    g_compute.store(overlay_drawing_on(), std::memory_order_release);
    g_fog_watch.store(on ? kWatchFog : 0, std::memory_order_relaxed);
    if (on) {
        say(KILN_LOG_INFO, "on (kiln.json \"ui\": {\"fogPatch\": false} or KILN_FOG_PATCH=0 turns it off)");
    } else if (!wanted) {
        say(KILN_LOG_INFO, "off (%s)", forced == 0 ? "KILN_FOG_PATCH=0" : "kiln.json ui.fogPatch");
    } else {
        say(KILN_LOG_INFO, "off (Kiln's overlay hooks are off: %s)", g_overlay_reason.c_str());
    }
}

bool fog_shader_on() { return g_on.load(std::memory_order_acquire); }
bool compute_patches_on() { return g_compute.load(std::memory_order_acquire); }

void fog_shader_present() {
    // After service registration, away from the driver's compile threads.
    // Use the existing present check and stop as soon as we have reported.
    if (g_fog_watch.load(std::memory_order_relaxed) & kTellCamera) {
        g_fog_watch.fetch_and(~kTellCamera, std::memory_order_acquire);
        if (g_api && g_api->service) {
            const auto* api = static_cast<const kphoto::Api*>(g_api->service({kphoto::service, sizeof kphoto::service - 1}, 1));
            if (api && api->header.size >= sizeof(kphoto::Api) && api->brick_status)
                api->brick_status(g_shading.load() == Shading::ready);
        }
    }
    if (!(g_fog_watch.load(std::memory_order_relaxed) & kWatchFog)) return;
    if (g_presents.fetch_add(1, std::memory_order_relaxed) + 1 < kPresentsWatched) return;
    if (!(g_fog_watch.fetch_and(~kWatchFog, std::memory_order_relaxed) & kWatchFog)) return;
    // A candidate that came by has said why it was left alone; "not found" is for a build with no such shader at all.
    if (g_patched.load(std::memory_order_relaxed) == 0 && g_candidates.load(std::memory_order_relaxed) == 0)
        say(KILN_LOG_WARN, "the fog shader's light loop was not found on this game build: mod lights' \"fog\" has no effect (vanilla fog)");
}

// ---- the hooks ----
VkResult fog_create_shader_module(const FogReal& real, VkDevice device, const VkShaderModuleCreateInfo* info,
                                  const VkAllocationCallbacks* allocator, VkShaderModule* module) {
    t_last = Last{};  // the module this thread makes last is the only one its next pipeline can be about
    Entry* const entry = entry_for(info);
    if (entry && entry->already && module) {
        // Another loader supplied the complete fix. Observe the result only.
        const auto r = real.create_shader_module(device, info, allocator, module);
        if (r == VK_SUCCESS) t_last = Last{*module, entry};
        else shading(false);
        return r;
    }
    if (!entry || !entry->usable.load(std::memory_order_acquire) || !module)
        return real.create_shader_module(device, info, allocator, module);
    if (entry->voxel() && !marker_begin(*entry)) {
        shading(false);
        return real.create_shader_module(device, info, allocator, module);
    }
    VkShaderModuleCreateInfo patched = *info;  // pNext and flags as the game made them
    patched.codeSize = entry->patched.size() * 4;
    patched.pCode = entry->patched.data();
    const VkResult r = real.create_shader_module(device, &patched, allocator, module);
    if (entry->voxel()) marker_end(*entry);
    if (r == VK_SUCCESS) {
        t_last = Last{*module, entry};
        if (!entry->voxel()) told_patched(*entry);
        return r;
    }
    if (r == VK_ERROR_DEVICE_LOST) return r;  // not the shader's fault, and nothing would work after it
    told_refused(*entry, r);
    return real.create_shader_module(device, info, allocator, module);
}

VkResult fog_create_compute_pipelines(const FogReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                      const VkComputePipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                                      VkPipeline* pipelines) {
    const Last last = t_last;
    bool ours = false;
    if (last.module != VK_NULL_HANDLE && infos && pipelines)
        for (uint32_t i = 0; i < count && !ours; ++i) ours = infos[i].stage.module == last.module;
    if (!ours) return real.create_compute_pipelines(device, cache, count, infos, allocator, pipelines);
    t_last = Last{};
    Entry& entry = *last.entry;
    if (entry.already) {
        const auto r = real.create_compute_pipelines(device, cache, count, infos, allocator, pipelines);
        shading(r == VK_SUCCESS);
        return r;
    }
    if (!entry.usable.load(std::memory_order_acquire) || !marker_begin(entry)) {
        // No crash marker, so no patched compile: the shader is the game's own for this start.
        bool say_it = false;
        {
            std::lock_guard<std::mutex> lk(g_mu);
            say_it = !g_said_marker;
            g_said_marker = true;
        }
        if (entry.voxel()) shading(false);
        if (say_it) say(KILN_LOG_WARN, "kiln/state/fog-patch.trying cannot be written or a parallel compile failed: using the original shader");
        VkResult own = VK_SUCCESS;
        if (remake_with_game_module(real, last, device, cache, count, infos, allocator, pipelines, false, &own)) return own;
        // The driver could not even make the game's own module again: the module the game holds is the last chance.
        return real.create_compute_pipelines(device, cache, count, infos, allocator, pipelines);
    }
    const VkResult r = real.create_compute_pipelines(device, cache, count, infos, allocator, pipelines);
    marker_end(entry);
    if (entry.voxel()) {
        shading(r == VK_SUCCESS);
        if (r == VK_SUCCESS && !entry.told.exchange(true))
            say(KILN_LOG_INFO, "corrected both neighbour rays of a voxel shader (%llu B)", static_cast<unsigned long long>(entry.key.size));
    }
    if (r >= VK_SUCCESS || r == VK_ERROR_DEVICE_LOST) return r;
    told_refused(*last.entry, r);
    VkResult own = r;
    remake_with_game_module(real, last, device, cache, count, infos, allocator, pipelines, true, &own);
    return own;  // the game's own module's result, or the patched one's error when it could not be tried
}

}  // namespace kui
