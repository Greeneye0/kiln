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
#include <utility>
#include <vector>

#include "mesh_glow_patch.h"
#include "mesh_glow_shader.h"
#include "ui.h"

namespace kui {

std::atomic<bool> g_mesh_glow_watch{false};

namespace {

constexpr size_t kCacheMax = 32;  // distinct G-buffer fragment shaders (build has 4 distinct, 12 total pipeline refs)
constexpr size_t kLiveModulesMax = 64;
constexpr uint32_t kPresentsWatched = 600;

std::atomic<bool> g_on{false};
std::atomic<uint32_t> g_presents{0}, g_candidates{0}, g_patched{0};
std::atomic<uint32_t> g_live_count{0};
// Verified byte offsets of RenderInstanceData members 3 and 4, published once a patched shader succeeds.
std::atomic<uint32_t> g_m3_off{UINT32_MAX}, g_m4_off{UINT32_MAX};

// ---- guarded game memory reads (no C++ objects in __try frames) ----
__declspec(noinline) bool seh_candidate(const uint32_t* words, size_t count) {
    __try {
        return mesh_glow::candidate(words, count);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_copy(void* to, const void* from, size_t bytes) {
    __try {
        std::memcpy(to, from, bytes);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ---- shader identity ----
struct Key {
    uint64_t size = 0, hash = 0;
    bool operator==(const Key& other) const { return size == other.size && hash == other.hash; }
};

uint64_t fnv64(const void* data, size_t bytes) {
    uint64_t h = 0xcbf29ce484222325ull;
    for (size_t i = 0; i < bytes; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 0x100000001b3ull;
    return h;
}

std::string record_of(const Key& key) {
    char b[80];
    std::snprintf(b, sizeof b, "%llu-%016llx v%u", static_cast<unsigned long long>(key.size),
                  static_cast<unsigned long long>(key.hash), mesh_glow::kPatchVersion);
    return b;
}

bool parse_record(const std::string& line, Key* key, unsigned* version) {
    unsigned long long size = 0, hash = 0;
    unsigned v = 0;
    if (std::sscanf(line.c_str(), "%llu-%llx v%u", &size, &hash, &v) != 3) return false;
    *key = Key{size, hash};
    *version = v;
    return true;
}

struct Entry {
    Key key;
    std::vector<uint32_t> original;
    std::vector<uint32_t> patched;
    uint32_t m3_off = UINT32_MAX;
    uint32_t m4_off = UINT32_MAX;
    std::atomic<bool> usable{false};
    std::atomic<bool> told{false};
};

struct LiveModule {
    VkDevice device = VK_NULL_HANDLE;
    VkShaderModule module = VK_NULL_HANDLE;
    Entry* entry = nullptr;
};

std::mutex g_mu;
std::vector<std::unique_ptr<Entry>> g_cache;  // never shrinks: Entry* remains valid for process lifetime
std::vector<LiveModule> g_live_modules;
std::vector<Key> g_off;
std::vector<Key> g_trying_keys;
std::filesystem::path g_off_path, g_trying_path;
uint32_t g_cached_m3_off = UINT32_MAX, g_cached_m4_off = UINT32_MAX;
bool g_said_cache_full = false, g_said_marker = false;
std::string g_off_reason;

void say(int level, const char* fmt, ...) {
    char b[400];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    logf(level, "ui: mesh glow patch: %s", b);
}

std::filesystem::path state_file(const char* name) {
    char b[4096];
    size_t n = 0;
    if (!g_api || g_api->path(KILN_PATH_STATE, b, sizeof b, &n) != KILN_OK || n == 0 || n >= sizeof b) return {};
    try {
        return std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(b), n)) / name;
    } catch (...) {
        return {};
    }
}

std::string read_text(const std::filesystem::path& file) {
    if (file.empty()) return {};
    try {
        std::ifstream in(file, std::ios::binary);
        return in ? std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>()) : std::string();
    } catch (...) {
        return {};
    }
}

bool write_text(const std::filesystem::path& file, const std::string& text, bool append) {
    if (file.empty()) return false;
    try {
        std::ofstream out(file, std::ios::binary | (append ? std::ios::app : std::ios::trunc));
        out.write(text.data(), static_cast<std::streamsize>(text.size()));
        out.flush();
        return bool(out);
    } catch (...) {
        return false;
    }
}

void remove_file(const std::filesystem::path& file) {
    if (file.empty()) return;
    std::error_code ec;
    std::filesystem::remove(file, ec);
}

bool is_off_locked(const Key& key) {
    for (const Key& k : g_off)
        if (k == key) return true;
    return false;
}

void add_off(const Key& key) {
    std::lock_guard<std::mutex> lk(g_mu);
    if (!is_off_locked(key)) {
        g_off.push_back(key);
        write_text(g_off_path, record_of(key) + "\n", true);
    }
    for (auto& e : g_cache)
        if (e->key == key) e->usable.store(false, std::memory_order_release);
}

bool write_trying_locked() {
    if (g_trying_keys.empty()) {
        remove_file(g_trying_path);
        return true;
    }
    std::string text;
    std::vector<Key> uniq;
    for (const Key& k : g_trying_keys) {
        bool dup = false;
        for (const Key& u : uniq)
            if (u == k) dup = true;
        if (!dup) {
            uniq.push_back(k);
            text += record_of(k);
            text += '\n';
        }
    }
    return write_text(g_trying_path, text, false);
}

bool marker_begin(const std::vector<Key>& keys) {
    if (keys.empty()) return false;
    std::lock_guard<std::mutex> lk(g_mu);
    const size_t prev = g_trying_keys.size();
    g_trying_keys.insert(g_trying_keys.end(), keys.begin(), keys.end());
    if (!write_trying_locked()) {
        g_trying_keys.resize(prev);
        if (g_trying_keys.empty()) remove_file(g_trying_path);
        return false;
    }
    return true;
}

void marker_end(const std::vector<Key>& keys) {
    std::lock_guard<std::mutex> lk(g_mu);
    for (const Key& k : keys) {
        for (auto it = g_trying_keys.begin(); it != g_trying_keys.end(); ++it) {
            if (*it == k) {
                g_trying_keys.erase(it);
                break;
            }
        }
    }
    write_trying_locked();
}

void forget_live_module(VkDevice device, VkShaderModule mod) {
    if (mod == VK_NULL_HANDLE || g_live_count.load(std::memory_order_acquire) == 0) return;
    std::lock_guard<std::mutex> lk(g_mu);
    std::erase_if(g_live_modules, [&](const LiveModule& lm) { return lm.device == device && lm.module == mod; });
    g_live_count.store(static_cast<uint32_t>(g_live_modules.size()), std::memory_order_release);
}

void remember_live_module(VkDevice device, VkShaderModule mod, Entry* entry) {
    if (mod == VK_NULL_HANDLE || !entry) return;
    std::lock_guard<std::mutex> lk(g_mu);
    for (auto& lm : g_live_modules) {
        if (lm.device == device && lm.module == mod) {
            lm.entry = entry;
            return;
        }
    }
    if (g_live_modules.size() >= kLiveModulesMax) g_live_modules.erase(g_live_modules.begin());
    g_live_modules.push_back({device, mod, entry});
    g_live_count.store(static_cast<uint32_t>(g_live_modules.size()), std::memory_order_release);
}

Entry* find_live_module(VkDevice device, VkShaderModule mod) {
    if (mod == VK_NULL_HANDLE) return nullptr;
    std::lock_guard<std::mutex> lk(g_mu);
    for (const auto& lm : g_live_modules) {
        if (lm.device == device && lm.module == mod) return lm.entry;
    }
    return nullptr;
}

Entry* entry_for(const VkShaderModuleCreateInfo* info) noexcept {
    try {
        if (!g_on.load(std::memory_order_acquire) || !info || !info->pCode || info->codeSize < 20 || (info->codeSize & 3))
            return nullptr;
        const size_t words = info->codeSize / 4;
        if (!seh_candidate(info->pCode, words)) return nullptr;
        std::vector<uint32_t> code(words);
        if (!seh_copy(code.data(), info->pCode, info->codeSize)) return nullptr;
        g_candidates.fetch_add(1, std::memory_order_relaxed);
        const Key key{info->codeSize, fnv64(code.data(), info->codeSize)};
        std::lock_guard<std::mutex> lk(g_mu);
        for (auto& e : g_cache)
            if (e->key == key && e->original == code) return e.get();
        if (g_cache.size() >= kCacheMax) {
            if (!g_said_cache_full) {
                g_said_cache_full = true;
                say(KILN_LOG_WARN, "more than %zu G-buffer shader candidates: the others stay as the game made them", kCacheMax);
            }
            return nullptr;
        }
        auto e = std::make_unique<Entry>();
        e->key = key;
        e->original = std::move(code);
        if (is_off_locked(key)) {
            say(KILN_LOG_WARN,
                "a G-buffer shader (%llu B) was left as the game made it: it is on kiln/state/mesh-glow-patch.off (delete the file to try again)",
                static_cast<unsigned long long>(key.size));
        } else {
            mesh_glow::Info found;
            const auto verdict = mesh_glow::patch(e->original.data(), e->original.size(), &e->patched, &found);
            if (verdict == mesh_glow::Verdict::patched) {
                if (g_cached_m3_off != UINT32_MAX &&
                    (found.member3_offset != g_cached_m3_off || found.member4_offset != g_cached_m4_off)) {
                    say(KILN_LOG_WARN,
                        "a G-buffer shader (%llu B) had mismatched RenderInstanceData offsets (+%u/+%u vs +%u/+%u): left as the game made it",
                        static_cast<unsigned long long>(key.size), found.member3_offset, found.member4_offset,
                        g_cached_m3_off, g_cached_m4_off);
                } else {
                    g_cached_m3_off = found.member3_offset;
                    g_cached_m4_off = found.member4_offset;
                    e->m3_off = found.member3_offset;
                    e->m4_off = found.member4_offset;
                    e->usable.store(true, std::memory_order_release);
                }
            } else if (verdict != mesh_glow::Verdict::no_site && verdict != mesh_glow::Verdict::not_candidate) {
                // Billboard_GBuffer_GpuCulling2_Instanced has no highlight block (no_site); only warn on real mismatches.
                say(KILN_LOG_WARN, "a G-buffer shader (%llu B) was left as the game made it: %s",
                    static_cast<unsigned long long>(key.size), found.why);
            }
        }
        g_cache.push_back(std::move(e));
        return g_cache.back().get();
    } catch (...) {
        return nullptr;
    }
}

void told_patched(Entry& e) {
    // Publish verified RenderInstanceData member 3 and member 4 byte offsets (must agree across all patched variants).
    uint32_t expected3 = UINT32_MAX;
    g_m3_off.compare_exchange_strong(expected3, e.m3_off, std::memory_order_acq_rel);
    uint32_t expected4 = UINT32_MAX;
    g_m4_off.compare_exchange_strong(expected4, e.m4_off, std::memory_order_acq_rel);
    g_patched.fetch_add(1, std::memory_order_release);
    g_mesh_glow_watch.store(false, std::memory_order_relaxed);
    if (e.told.exchange(true)) return;
    say(KILN_LOG_INFO, "patched Model_GBuffer fragment shader (%llu B, RenderInstanceData +%u/+%u): held-weapon glow enabled",
        static_cast<unsigned long long>(e.key.size), e.m3_off, e.m4_off);
}

void told_refused(const Entry& e, VkResult why) {
    say(KILN_LOG_WARN,
        "the driver refused the patched G-buffer shader (%d): the game's own is used, and stays so for this shader",
        static_cast<int>(why));
    add_off(e.key);
}

bool remake_graphics_with_game_modules(const MeshGlowReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                       const VkGraphicsPipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                                       VkPipeline* pipelines, bool made,
                                       const std::vector<std::pair<VkShaderModule, Entry*>>& matched, VkResult* result) {
    if (!real.gdpa || !real.create_shader_module || !real.create_graphics_pipelines) return false;
    const auto destroy_pipeline = reinterpret_cast<PFN_vkDestroyPipeline>(real.gdpa(device, "vkDestroyPipeline"));
    const auto destroy_module = reinterpret_cast<PFN_vkDestroyShaderModule>(real.gdpa(device, "vkDestroyShaderModule"));
    if (!destroy_pipeline || !destroy_module) return false;

    std::vector<VkGraphicsPipelineCreateInfo> copy_infos;
    std::vector<std::vector<VkPipelineShaderStageCreateInfo>> copy_stages;
    std::vector<std::pair<VkShaderModule, VkShaderModule>> replacements;  // patched -> fresh original
    try {
        copy_infos.assign(infos, infos + count);
        copy_stages.resize(count);
        for (const auto& [patched_mod, entry] : matched) {
            bool dup = false;
            for (const auto& [k, _] : replacements)
                if (k == patched_mod) dup = true;
            if (dup) continue;
            VkShaderModule own = VK_NULL_HANDLE;
            VkShaderModuleCreateInfo create{};
            create.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
            create.codeSize = entry->original.size() * 4;
            create.pCode = entry->original.data();
            if (real.create_shader_module(device, &create, allocator, &own) != VK_SUCCESS) {
                for (const auto& [_, m] : replacements) destroy_module(device, m, allocator);
                return false;
            }
            replacements.emplace_back(patched_mod, own);
        }
        for (uint32_t i = 0; i < count; ++i) {
            if (!copy_infos[i].pStages || copy_infos[i].stageCount == 0) continue;
            copy_stages[i].assign(copy_infos[i].pStages, copy_infos[i].pStages + copy_infos[i].stageCount);
            for (auto& st : copy_stages[i]) {
                for (const auto& [patched_mod, own] : replacements) {
                    if (st.module == patched_mod) {
                        st.module = own;
                        break;
                    }
                }
            }
            copy_infos[i].pStages = copy_stages[i].data();
        }
    } catch (...) {
        for (const auto& [_, m] : replacements) destroy_module(device, m, allocator);
        return false;
    }

    for (uint32_t i = 0; i < count; ++i) {
        if (made && pipelines[i] != VK_NULL_HANDLE) destroy_pipeline(device, pipelines[i], allocator);
        pipelines[i] = VK_NULL_HANDLE;
    }
    *result = real.create_graphics_pipelines(device, cache, count, copy_infos.data(), allocator, pipelines);
    for (const auto& [_, m] : replacements) destroy_module(device, m, allocator);
    return true;
}

}  // namespace

void mesh_glow_shader_start() {
    const int forced = chat_env_switch("KILN_MESH_GLOW_PATCH");
    const bool wanted = forced >= 0 ? forced == 1 : chat_kiln_json_option("meshGlowPatch", true);
    g_off_path = state_file("mesh-glow-patch.off");
    g_trying_path = state_file("mesh-glow-patch.trying");
    std::error_code ec;
    if (!g_trying_path.empty() && std::filesystem::exists(g_trying_path, ec)) {
        const std::string trying = read_text(g_trying_path);
        bool any_known = false;
        std::string append_lines;
        for (size_t at = 0; at < trying.size();) {
            size_t end = trying.find('\n', at);
            if (end == std::string::npos) end = trying.size();
            const std::string line = trying.substr(at, end - at);
            Key key;
            unsigned version = 0;
            if (parse_record(line, &key, &version)) {
                any_known = true;
                append_lines += line;
                if (!append_lines.empty() && append_lines.back() == '\r') append_lines.pop_back();
                append_lines += '\n';
            }
            at = end + 1;
        }
        if (any_known) write_text(g_off_path, append_lines, true);
        remove_file(g_trying_path);
        if (any_known)
            say(KILN_LOG_WARN,
                "the game ended while its patched G-buffer shader was being compiled last time: that shader stays as the game made it (delete kiln/state/mesh-glow-patch.off to try again)");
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
            if (parse_record(off.substr(at, end - at), &key, &version) && version == mesh_glow::kPatchVersion &&
                !is_off_locked(key))
                g_off.push_back(key);
            at = end + 1;
        }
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
        say(KILN_LOG_INFO, "on (kiln.json \"ui\": {\"meshGlowPatch\": false} or KILN_MESH_GLOW_PATCH=0 turns it off)");
    } else if (!wanted) {
        say(KILN_LOG_INFO, "off (%s)", forced == 0 ? "KILN_MESH_GLOW_PATCH=0" : "kiln.json ui.meshGlowPatch");
    } else {
        say(KILN_LOG_INFO, "off (Kiln's overlay hooks are off: %s)", g_overlay_reason.c_str());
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
    if (g_patched.load(std::memory_order_relaxed) == 0 && g_candidates.load(std::memory_order_relaxed) == 0)
        say(KILN_LOG_WARN, "no Model_GBuffer fragment shader was found on this game build: held-weapon glow has no effect");
}

bool mesh_glow_create_shader_module(const MeshGlowReal& real, VkDevice device, const VkShaderModuleCreateInfo* info,
                                    const VkAllocationCallbacks* allocator, VkShaderModule* module, VkResult* out_result) {
    Entry* const entry = entry_for(info);
    if (!entry || !entry->usable.load(std::memory_order_acquire) || !module) return false;
    VkShaderModuleCreateInfo patched = *info;
    patched.codeSize = entry->patched.size() * 4;
    patched.pCode = entry->patched.data();
    const VkResult r = real.create_shader_module(device, &patched, allocator, module);
    if (r == VK_SUCCESS) {
        remember_live_module(device, *module, entry);
        *out_result = r;
        return true;
    }
    if (r == VK_ERROR_DEVICE_LOST) {
        *out_result = r;
        return true;
    }
    told_refused(*entry, r);
    *out_result = real.create_shader_module(device, info, allocator, module);
    if (*out_result == VK_SUCCESS && *module != VK_NULL_HANDLE) forget_live_module(device, *module);
    return true;
}

void mesh_glow_destroy_shader_module(VkDevice device, VkShaderModule module) {
    forget_live_module(device, module);
}

void mesh_glow_device_gone(VkDevice device) {
    if (device == VK_NULL_HANDLE || g_live_count.load(std::memory_order_acquire) == 0) return;
    std::lock_guard<std::mutex> lk(g_mu);
    std::erase_if(g_live_modules, [&](const LiveModule& lm) { return lm.device == device; });
    g_live_count.store(static_cast<uint32_t>(g_live_modules.size()), std::memory_order_release);
}

VkResult mesh_glow_create_graphics_pipelines(const MeshGlowReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                           const VkGraphicsPipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                                           VkPipeline* pipelines) {
    if (!g_on.load(std::memory_order_acquire) || g_live_count.load(std::memory_order_acquire) == 0 || !infos || count == 0 ||
        !pipelines) {
        return real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);
    }

    std::vector<std::pair<VkShaderModule, Entry*>> matched;
    std::vector<Key> batch_keys;
    for (uint32_t i = 0; i < count; ++i) {
        if (!infos[i].pStages) continue;
        for (uint32_t s = 0; s < infos[i].stageCount; ++s) {
            const VkShaderModule m = infos[i].pStages[s].module;
            if (Entry* e = find_live_module(device, m)) {
                matched.emplace_back(m, e);
                bool dup = false;
                for (const Key& k : batch_keys)
                    if (k == e->key) dup = true;
                if (!dup) batch_keys.push_back(e->key);
            }
        }
    }
    if (matched.empty()) return real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);

    // If any matched entry was already put on the off list since module creation, build directly with original modules.
    bool all_usable = true;
    for (const auto& [_, e] : matched) {
        if (!e->usable.load(std::memory_order_acquire)) all_usable = false;
    }
    if (!all_usable) {
        VkResult fallback = VK_SUCCESS;
        if (remake_graphics_with_game_modules(real, device, cache, count, infos, allocator, pipelines, false, matched, &fallback))
            return fallback;
        return real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);
    }

    if (!marker_begin(batch_keys)) {
        // No crash marker, so no patched compile: the shader stays as the game made it for this start (fog_shader.cpp).
        bool say_it = false;
        {
            std::lock_guard<std::mutex> lk(g_mu);
            say_it = !g_said_marker;
            g_said_marker = true;
        }
        if (say_it)
            say(KILN_LOG_WARN,
                "kiln/state/mesh-glow-patch.trying cannot be written: the game's own G-buffer shader is used for this start");
        VkResult fallback = VK_SUCCESS;
        if (remake_graphics_with_game_modules(real, device, cache, count, infos, allocator, pipelines, false, matched, &fallback))
            return fallback;
        return real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);
    }

    // Zero output slots first so an early driver error can never leave uninitialized handles for fallback destroy.
    for (uint32_t i = 0; i < count; ++i) pipelines[i] = VK_NULL_HANDLE;
    const VkResult r = real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);
    marker_end(batch_keys);
    if (r == VK_SUCCESS) {
        for (const auto& [_, e] : matched) told_patched(*e);
        return r;
    }
    // Positive status (e.g. VK_PIPELINE_COMPILE_REQUIRED) or device loss is NOT a shader refusal.
    if (r > VK_SUCCESS || r == VK_ERROR_DEVICE_LOST) return r;

    for (const auto& [_, e] : matched) {
        if (e->usable.exchange(false, std::memory_order_acq_rel)) told_refused(*e, r);
    }
    VkResult fallback = r;
    if (remake_graphics_with_game_modules(real, device, cache, count, infos, allocator, pipelines, true, matched, &fallback))
        return fallback;
    return r;
}

}  // namespace kui
