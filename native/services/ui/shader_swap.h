// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json; DESIGN 8.1 G15)
// kiln.ui: swapping a game shader module for a patched copy, and back (taken out of mesh_glow_shader.cpp, kiln#325, so the held-weapon
// glow and transparent materials' surface patch share it). A patch brings its candidate test and its patcher; this does the rest of
// the safety model fog_shader.cpp (kiln#203) started:
//  - kiln/state/<off>: shaders whose patched copy the driver refused (or crashed on) stay as the game made them, one record a line;
//  - kiln/state/<trying>: the crash marker around a pipeline compile with a patched module, moved to <off> at the next start;
//  - each (device, module) handle of a patched copy is remembered until the game destroys it or the device goes, so a handle the
//    driver hands out again never matches;
//  - a refused or crashed compile is made again with the game's own modules in the same call.
// Records: "<size>-<hash>-<patched hash> v<version>" when the patched copy depends on more than the game's shader (Config.record_result:
// another set of hooks is tried again), else "<size>-<hash> v<version>". Hashes are FNV-1a 64 of the SPIR-V bytes. A patch that makes
// both kinds of copy (Config.result_version) sets Entry::key.result for the ones that carry more: those are recorded in the
// first form, with result_version, the rest in the second.
// Everything here runs on the game's threads inside its Vulkan calls: one mutex per patch, no waits on another thread.
#pragma once
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <list>
#include <memory>
#include <optional>
#include <type_traits>
#include <mutex>
#include <string>
#include <system_error>
#include <utility>
#include <vector>

#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>

#include "ui.h"

namespace kui::shader_swap {

// The driver's functions (vk.cpp's originals, or the next patch's layer).
struct Real {
    PFN_vkCreateShaderModule create_shader_module = nullptr;
    PFN_vkCreateGraphicsPipelines create_graphics_pipelines = nullptr;
    PFN_vkGetDeviceProcAddr gdpa = nullptr;
};

inline uint64_t fnv64(const void* data, size_t bytes) {
    uint64_t h = 0xcbf29ce484222325ull;
    for (size_t i = 0; i < bytes; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 0x100000001b3ull;
    return h;
}

// The game's shader code is the game's memory: copied under a guard (no C++ objects in __try frames).
__declspec(noinline) inline bool seh_copy(void* to, const void* from, size_t bytes) {
    __try {
        std::memcpy(to, from, bytes);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

inline std::filesystem::path state_file(const char* name) {
    char b[4096];
    size_t n = 0;
    if (!g_api || g_api->path(KILN_PATH_STATE, b, sizeof b, &n) != KILN_OK || n == 0 || n >= sizeof b) return {};
    try {
        return std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(b), n)) / name;
    } catch (...) {
        return {};
    }
}

inline std::string read_text(const std::filesystem::path& file) {
    if (file.empty()) return {};
    try {
        std::ifstream in(file, std::ios::binary);
        return in ? std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>()) : std::string();
    } catch (...) {
        return {};
    }
}

inline bool write_text(const std::filesystem::path& file, const std::string& text, bool append) {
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

inline void remove_file(const std::filesystem::path& file) {
    if (file.empty()) return;
    std::error_code ec;
    std::filesystem::remove(file, ec);
}

struct Key {
    uint64_t size = 0, hash = 0, result = 0;  // result: the patched copy's hash (Config.record_result), else 0
    bool operator==(const Key& other) const { return size == other.size && hash == other.hash && result == other.result; }
};

// A candidate the patch looked at (kept for the process: an Entry* stays valid).
struct Entry {
    Key key;
    // Optional second variant with its own crash guard. Its unmodified parent is the first retry.
    std::unique_ptr<Entry> extra;
    Entry* base = nullptr;
    bool allowed() const { return usable.load() && (!base || base->patched.empty() || base->usable.load()); }
    std::vector<uint32_t> original;
    std::vector<uint32_t> patched;
    std::atomic<bool> usable{false};
    std::atomic<bool> told{false};
    uint32_t facts[2] = {UINT32_MAX, UINT32_MAX};  // what the patcher found, the patch's own (mesh glow: RenderInstanceData offsets)
};

enum class Verdict {
    skip,     // not now: nothing is kept, the next module with this code is asked again
    leave,    // the game's shader stays (kept, not usable)
    patched,  // Entry::patched holds the copy to hand the driver
};

struct Config {
    const char* name;         // the log lines' "ui: <name>: "
    const char* what;         // the shader, in log lines ("G-buffer shader")
    const char* off_file;     // in kiln/state
    const char* trying_file;  // in kiln/state
    uint32_t version;         // a record of another version is not read
    bool record_result;       // the record names the patched copy's hash
    size_t miss_cache_max;    // past this cache size, don't keep more unrelated candidates
    uint32_t result_version = 0;  // without record_result: the version of records of entries whose patcher set Key.result
};

class Swap {
public:
    explicit Swap(const Config& c) : c_(c) {}

    void say(int level, const char* fmt, ...) const {
        char b[600];
        va_list ap;
        va_start(ap, fmt);
        std::vsnprintf(b, sizeof b, fmt, ap);
        va_end(ap);
        logf(level, "ui: %s: %s", c_.name, b);
    }

    uint32_t version_of(const Key& key) const { return !c_.record_result && key.result ? c_.result_version : c_.version; }

    std::string record_of(const Key& key) const {
        char b[96];
        if (c_.record_result || key.result)
            std::snprintf(b, sizeof b, "%llu-%016llx-%016llx v%u", static_cast<unsigned long long>(key.size),
                          static_cast<unsigned long long>(key.hash), static_cast<unsigned long long>(key.result), version_of(key));
        else
            std::snprintf(b, sizeof b, "%llu-%016llx v%u", static_cast<unsigned long long>(key.size),
                          static_cast<unsigned long long>(key.hash), c_.version);
        return b;
    }

    bool parse_record(const std::string& line, Key* key, unsigned* version) const {
        unsigned long long size = 0, hash = 0, result = 0;
        unsigned v = 0;
        const bool three = (c_.record_result || c_.result_version) &&
                           std::sscanf(line.c_str(), "%llu-%llx-%llx v%u", &size, &hash, &result, &v) == 4;
        if (!three) {
            result = 0;
            if (c_.record_result || std::sscanf(line.c_str(), "%llu-%llx v%u", &size, &hash, &v) != 3) return false;
        }
        *key = Key{size, hash, result};
        *version = v;
        return true;
    }

    // At the patch's start: a crash marker the last start left goes on the off list, then the off list of this version is read.
    // True when the last start ended while a patched pipeline was being compiled.
    bool load_files() {
        const std::filesystem::path off_path = state_file(c_.off_file), trying_path = state_file(c_.trying_file);
        bool crashed = false;
        std::error_code ec;
        if (!trying_path.empty() && std::filesystem::exists(trying_path, ec)) {
            const std::string trying = read_text(trying_path);
            std::string append_lines;
            for (size_t at = 0; at < trying.size();) {
                size_t end = trying.find('\n', at);
                if (end == std::string::npos) end = trying.size();
                std::string line = trying.substr(at, end - at);
                if (!line.empty() && line.back() == '\r') line.pop_back();
                Key key;
                unsigned version = 0;
                if (parse_record(line, &key, &version)) {
                    crashed = true;
                    append_lines += line;
                    append_lines += '\n';
                }
                at = end + 1;
            }
            if (crashed) write_text(off_path, append_lines, true);
            remove_file(trying_path);
        }
        std::lock_guard<std::mutex> lk(mu_);
        off_path_ = off_path;
        trying_path_ = trying_path;
        off_.clear();
        const std::string off = read_text(off_path_);
        for (size_t at = 0; at < off.size();) {
            size_t end = off.find('\n', at);
            if (end == std::string::npos) end = off.size();
            Key key;
            unsigned version = 0;
            if (parse_record(off.substr(at, end - at), &key, &version) && version == version_of(key) && !is_off_locked(key))
                off_.push_back(key);
            at = end + 1;
        }
        return crashed;
    }

    // Inside a patcher only (it runs under this patch's lock): whether the copy that key names is on the off list.
    bool off_locked(const Key& key) const { return is_off_locked(key); }

    struct Got {
        Entry* entry = nullptr;
        bool fresh = false;       // looked at in this call (not from the cache)
        bool off_listed = false;  // the patched copy is on the off list: the game's shader stays
    };

    // A copy of the module's code when `candidate` (run on the game's memory, under a guard) says it may be one, and what `patch`
    // made of it (run once per distinct code, under this patch's lock: Verdict patch(Entry&)).
    template <class Candidate, class Patcher>
    Got entry_for(const VkShaderModuleCreateInfo* info, Candidate&& candidate, Patcher&& patch) noexcept {
        Got got;
        try {
            if (!info || !info->pCode || info->codeSize < 20 || (info->codeSize & 3)) return got;
            const size_t words = info->codeSize / 4;
            if (!candidate(info->pCode, words)) return got;
            std::vector<uint32_t> code(words);
            if (!seh_copy(code.data(), info->pCode, info->codeSize)) return got;
            candidates_.fetch_add(1, std::memory_order_relaxed);
            const Key key{info->codeSize, fnv64(code.data(), info->codeSize), 0};
            std::lock_guard<std::mutex> lk(mu_);
            for (auto& e : cache_)
                if (e->key.size == key.size && e->key.hash == key.hash && e->original == code) {
                    got.entry = e.get();
                    return got;
                }
            auto e = std::make_unique<Entry>();
            e->key = key;
            e->original = std::move(code);
            if (!c_.record_result && is_off_locked(e->key)) {
                got.off_listed = true;
            } else {
                const Verdict v = patch(*e);
                if (v == Verdict::skip || (v == Verdict::leave && !e->extra && cache_.size() >= c_.miss_cache_max)) return got;
                if (v == Verdict::patched) {
                    if (c_.record_result) e->key.result = fnv64(e->patched.data(), e->patched.size() * 4);
                    got.off_listed = is_off_locked(e->key);
                    e->usable.store(!got.off_listed, std::memory_order_release);
                }
            }
            if (got.off_listed)
                say(KILN_LOG_WARN, "a %s (%llu B) was left as the game made it: it is on kiln/state/%s (delete the file to try again)",
                    c_.what, static_cast<unsigned long long>(key.size), c_.off_file);
            cache_.push_back(std::move(e));
            got.entry = cache_.back().get();
            got.fresh = true;
        } catch (...) {
            got = Got{};
        }
        return got;
    }

    // Tracks a successful patched module. False if we couldn't reserve a node before creation.
    template <class Create>
    bool create_tracked(VkDevice device, const VkShaderModuleCreateInfo* info, VkShaderModule* module, Entry* entry,
                        VkResult* result, Create&& create) {
        // Reserve the tracking node before asking the driver. A patched handle must never outlive its marker and fallback tracking.
        std::list<LiveModule> pending;
        try {
            pending.push_back({device, VK_NULL_HANDLE, entry});
        } catch (...) {
            return false;  // the caller creates the original
        }
        VkShaderModuleCreateInfo patched = *info;
        patched.codeSize = entry->patched.size() * 4;
        patched.pCode = entry->patched.data();
        const VkResult r = create(&patched);
        if (r == VK_SUCCESS) {
            if (*module != VK_NULL_HANDLE) {
                pending.front().module = *module;
                std::lock_guard<std::mutex> lk(mu_);
                std::erase_if(live_, [&](const LiveModule& lm) { return lm.device == device && lm.module == *module; });
                live_.splice(live_.end(), pending);
                live_count_.store(live_.size(), std::memory_order_release);
            }

        }
        *result = r;
        return true;
    }

    // Hands the driver the entry's patched copy. True: handled (*out_result is the driver's). When the driver refuses it, refused(entry,
    // result) runs, the shader goes on the off list and the game's own is made in the same call.
    template <class Refused>
    bool create_shader_module(const Real& real, VkDevice device, const VkShaderModuleCreateInfo* info, const VkAllocationCallbacks* allocator,
                              VkShaderModule* module, VkResult* out_result, Entry* entry, Refused&& refused) {
        if (!entry || !entry->usable.load(std::memory_order_acquire) || !module) return false;
        VkResult r;
        if (!create_tracked(device, info, module, entry, &r, [&](const auto* patched) {
                return real.create_shader_module(device, patched, allocator, module);
            })) return false;
        if (r == VK_SUCCESS || r == VK_ERROR_DEVICE_LOST) {
            *out_result = r;
            return true;
        }
        refused(*entry, r);
        add_off(entry->key);
        *out_result = real.create_shader_module(device, info, allocator, module);
        if (*out_result == VK_SUCCESS && *module != VK_NULL_HANDLE) forget_live_module(device, *module);
        return true;
    }

    void forget_live_module(VkDevice device, VkShaderModule mod) {
        if (mod == VK_NULL_HANDLE || live_count_.load(std::memory_order_acquire) == 0) return;
        std::lock_guard<std::mutex> lk(mu_);
        std::erase_if(live_, [&](const LiveModule& lm) { return lm.device == device && lm.module == mod; });
        live_count_.store(live_.size(), std::memory_order_release);
    }

    void device_gone(VkDevice device) {
        if (device == VK_NULL_HANDLE || live_count_.load(std::memory_order_acquire) == 0) return;
        std::lock_guard<std::mutex> lk(mu_);
        std::erase_if(live_, [&](const LiveModule& lm) { return lm.device == device; });
        live_count_.store(live_.size(), std::memory_order_release);
    }

    // The game's vkCreateGraphicsPipelines through this patch: a batch with a patched module compiles inside the crash marker; on a
    // refusal the batch is made again with the game's modules. runs(entry) for each patched stage of a made batch; refused(entry,
    // result) once per shader the driver refused; marker_failed() once per process when the marker can't be written (the game's
    // modules then, for this start's batches).
    template <class Runs, class Refused, class MarkerFailed, class Extra = std::nullptr_t>
    VkResult create_graphics_pipelines(const Real& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                       const VkGraphicsPipelineCreateInfo* infos, const VkAllocationCallbacks* allocator, VkPipeline* pipelines,
                                       Runs&& runs, Refused&& refused, MarkerFailed&& marker_failed, Extra extra = nullptr) {
        if (live_count_.load(std::memory_order_acquire) == 0 || !infos || count == 0 || !pipelines)
            return real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);

        Attempt attempt(pipelines);
        std::vector<Match> matched, originals;
        std::vector<Key> batch_keys;
        try {
            for (uint32_t i = 0; i < count; ++i) {
                if (!infos[i].pStages) continue;
                for (uint32_t s = 0; s < infos[i].stageCount; ++s) {
                    const VkShaderModule m = infos[i].pStages[s].module;
                    if (Entry* e = find_live_module(device, m)) matched.push_back({m, e, i});
                }
            }
            originals.reserve(matched.size());
            batch_keys.reserve(matched.size());
        } catch (...) {
            for (uint32_t i = 0; i < count; ++i) pipelines[i] = VK_NULL_HANDLE;
            return VK_ERROR_OUT_OF_HOST_MEMORY;
        }
        if (matched.empty()) {
            attempt.submitted = true;
            return real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines);
        }

        // Try the optional outer patch in isolation. A refusal must not disable the base patch.
        if constexpr (!std::is_same_v<Extra, std::nullptr_t>) {
            if (std::any_of(matched.begin(), matched.end(), [](const Match& m) { return m.entry->base; })) {
                std::fill_n(pipelines, count, VK_NULL_HANDLE);
                const auto result = extra.try_batch(matched);
                if (result && (*result >= VK_SUCCESS || *result == VK_ERROR_DEVICE_LOST)) {
                    attempt.submitted = true;
                    return *result;
                }
                std::erase_if(matched, [](const Match& m) { return !m.entry->base; });
                return remake_with_game_modules(real, device, cache, count, infos, allocator, pipelines, result.has_value(),
                                                matched, attempt.submitted, &extra);
            }
        }

        // Preserve batch order and basePipelineIndex. Each retry replaces only refused variants, including
        // handles created before a refusal. Keep a crash marker for every variant still being patched.
        for (uint32_t i = 0; i < count; ++i) pipelines[i] = VK_NULL_HANDLE;
        bool made = false;
        for (;;) {
            batch_keys.clear();
            for (const auto& m : matched) {
                if (std::find(batch_keys.begin(), batch_keys.end(), m.entry->key) != batch_keys.end()) continue;
                if (m.entry->usable.load(std::memory_order_acquire)) batch_keys.push_back(m.entry->key);
            }
            std::erase_if(matched, [&](const Match& m) {
                if (std::find(batch_keys.begin(), batch_keys.end(), m.entry->key) != batch_keys.end()) return false;
                originals.push_back(m);
                return true;
            });
            bool& submitted = attempt.submitted;
            submitted = false;
            if (!matched.empty() && !marker_begin(batch_keys)) {
                // No marker means no patched stages may be sent to the driver.
                bool first = false;
                {
                    std::lock_guard<std::mutex> lk(mu_);
                    first = !said_marker_;
                    said_marker_ = true;
                }
                if (first) {
                    say(KILN_LOG_WARN, "kiln/state/%s cannot be written: the game's own %s is used for this start", c_.trying_file, c_.what);
                    marker_failed();
                }
                originals.insert(originals.end(), matched.begin(), matched.end());
                return remake_with_game_modules(real, device, cache, count, infos, allocator, pipelines, made, originals, submitted);
            }

            submitted = originals.empty();
            const VkResult r = originals.empty()
                ? real.create_graphics_pipelines(device, cache, count, infos, allocator, pipelines)
                : remake_with_game_modules(real, device, cache, count, infos, allocator, pipelines, made, originals, submitted);
            if (!matched.empty()) marker_end(batch_keys);
            if (!submitted || r == VK_ERROR_DEVICE_LOST) return r;
            made = true;

            // An early return leaves the unattempted tail null too. Never blacklist those variants.
            // Positive compile-required results can include successful pipelines too.
            bool failed = false;
            if (r < VK_SUCCESS) {
                const uint32_t attempted = attempted_count(count, infos, pipelines);
                for (const auto& m : matched) {
                    if (m.pipeline >= attempted || pipelines[m.pipeline] != VK_NULL_HANDLE) continue;
                    failed = true;
                    if (m.entry->usable.exchange(false, std::memory_order_acq_rel)) {
                        refused(*m.entry, r);
                        add_off(m.entry->key);
                    }
                }
            }
            if (failed) continue;
            for (const auto& m : matched)
                if (pipelines[m.pipeline] != VK_NULL_HANDLE) runs(*m.entry);
            return r;
        }
    }

    uint32_t candidates() const { return candidates_.load(std::memory_order_acquire); }

private:
    // The Grid and glow layers nest via Vulkan's callback signature, which has no submission
    // status. If the inner layer fails preparing stock modules, its error and null handles
    // are not a driver verdict on the outer patch. Reentrant calls have their own outputs.
    struct Attempt {
        inline static thread_local Attempt* current = nullptr;
        Attempt* const parent = current;
        VkPipeline* const outputs;
        bool submitted = false;

        explicit Attempt(VkPipeline* out) : outputs(out) { current = this; }
        ~Attempt() {
            current = parent;
            if (parent && parent->outputs == outputs) parent->submitted = submitted;
        }
    };

    static bool early_return(const VkGraphicsPipelineCreateInfo& info) {
        for (auto* p = static_cast<const VkBaseInStructure*>(info.pNext); p; p = p->pNext) {
            if (p->sType == VK_STRUCTURE_TYPE_PIPELINE_CREATE_FLAGS_2_CREATE_INFO)
                return (reinterpret_cast<const VkPipelineCreateFlags2CreateInfo*>(p)->flags & VK_PIPELINE_CREATE_2_EARLY_RETURN_ON_FAILURE_BIT) != 0;
        }
        return (info.flags & VK_PIPELINE_CREATE_EARLY_RETURN_ON_FAILURE_BIT) != 0;
    }

public:
    // The driver also leaves nulls for the tail skipped after an early failure.
    static uint32_t attempted_count(uint32_t count, const VkGraphicsPipelineCreateInfo* infos, const VkPipeline* pipelines) {
        for (uint32_t i = 0; i + 1 < count; ++i)
            if (!pipelines[i] && early_return(infos[i])) return i + 1;
        return count;
    }

    struct Match {
        VkShaderModule module;
        Entry* entry;
        uint32_t pipeline;
    };
private:
    struct LiveModule {
        VkDevice device = VK_NULL_HANDLE;
        VkShaderModule module = VK_NULL_HANDLE;
        Entry* entry = nullptr;
    };

    bool is_off_locked(const Key& key) const {
        for (const Key& k : off_)
            if (k == key) return true;
        return false;
    }

    void add_off(const Key& key) {
        std::lock_guard<std::mutex> lk(mu_);
        if (!is_off_locked(key)) {
            off_.push_back(key);
            write_text(off_path_, record_of(key) + "\n", true);
        }
        for (auto& e : cache_)
            if (e->key == key) e->usable.store(false, std::memory_order_release);
    }

    bool write_trying_locked() {
        if (trying_.empty()) {
            remove_file(trying_path_);
            return true;
        }
        std::string text;
        std::vector<Key> uniq;
        for (const Key& k : trying_) {
            bool dup = false;
            for (const Key& u : uniq)
                if (u == k) dup = true;
            if (!dup) {
                uniq.push_back(k);
                text += record_of(k);
                text += '\n';
            }
        }
        return write_text(trying_path_, text, false);
    }

    bool marker_begin(const std::vector<Key>& keys) {
        if (keys.empty()) return false;
        try {
            std::lock_guard<std::mutex> lk(mu_);
            const size_t prev = trying_.size();
            trying_.insert(trying_.end(), keys.begin(), keys.end());
            if (!write_trying_locked()) {
                trying_.resize(prev);
                if (trying_.empty()) remove_file(trying_path_);
                return false;
            }
            return true;
        } catch (...) {
            return false;
        }
    }

    void marker_end(const std::vector<Key>& keys) {
        std::lock_guard<std::mutex> lk(mu_);
        for (const Key& k : keys) {
            for (auto it = trying_.begin(); it != trying_.end(); ++it) {
                if (*it == k) {
                    trying_.erase(it);
                    break;
                }
            }
        }
        write_trying_locked();
    }

    Entry* find_live_module(VkDevice device, VkShaderModule mod) {
        if (mod == VK_NULL_HANDLE) return nullptr;
        std::lock_guard<std::mutex> lk(mu_);
        for (const auto& lm : live_)
            if (lm.device == device && lm.module == mod) return lm.entry;
        return nullptr;
    }

    template <class Extra = std::nullptr_t>
    VkResult remake_with_game_modules(const Real& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                                      const VkGraphicsPipelineCreateInfo* infos, const VkAllocationCallbacks* allocator, VkPipeline* pipelines,
                                      bool made, const std::vector<Match>& matched, bool& submitted, Extra* extra = nullptr) {
        if (!real.gdpa || !real.create_shader_module || !real.create_graphics_pipelines) return VK_ERROR_INITIALIZATION_FAILED;
        const auto destroy_pipeline = reinterpret_cast<PFN_vkDestroyPipeline>(real.gdpa(device, "vkDestroyPipeline"));
        const auto destroy_module = reinterpret_cast<PFN_vkDestroyShaderModule>(real.gdpa(device, "vkDestroyShaderModule"));
        if (!destroy_pipeline || !destroy_module) return VK_ERROR_INITIALIZATION_FAILED;

        const auto cleanup = [&](VkShaderModule m) {
            if constexpr (!std::is_same_v<Extra, std::nullptr_t>) forget_live_module(device, m);
            destroy_module(device, m, allocator);
        };
        std::vector<VkGraphicsPipelineCreateInfo> copy_infos;
        std::vector<std::vector<VkPipelineShaderStageCreateInfo>> copy_stages;
        std::vector<std::pair<VkShaderModule, VkShaderModule>> replacements;  // patched -> fresh original
        try {
            copy_infos.assign(infos, infos + count);
            copy_stages.resize(count);
            replacements.reserve(matched.size());  // no allocation between acquiring a module and recording it
            for (const auto& [patched_mod, entry, index] : matched) {
                bool dup = false;
                for (const auto& [k, _] : replacements)
                    if (k == patched_mod) dup = true;
                if (dup) continue;
                VkShaderModule own = VK_NULL_HANDLE;
                VkShaderModuleCreateInfo create{};
                create.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
                Entry* base = entry->base ? entry->base : entry;
                create.codeSize = base->original.size() * 4;
                create.pCode = base->original.data();
                VkResult created;
                if constexpr (std::is_same_v<Extra, std::nullptr_t>)
                    created = real.create_shader_module(device, &create, allocator, &own);
                else
                    created = extra->make_base(base, &create, &own);
                if (created != VK_SUCCESS) {
                    for (const auto& [_, m] : replacements) cleanup(m);
                    return created;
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
            for (const auto& [_, m] : replacements) cleanup(m);
            return VK_ERROR_OUT_OF_HOST_MEMORY;
        }

        for (uint32_t i = 0; i < count; ++i) {
            if (made && pipelines[i] != VK_NULL_HANDLE) destroy_pipeline(device, pipelines[i], allocator);
            pipelines[i] = VK_NULL_HANDLE;
        }
        submitted = true;
        VkResult result;
        if constexpr (std::is_same_v<Extra, std::nullptr_t>)
            result = real.create_graphics_pipelines(device, cache, count, copy_infos.data(), allocator, pipelines);
        else
            result = extra->retry(copy_infos.data());
        for (const auto& [_, m] : replacements) cleanup(m);
        return result;
    }

    const Config c_;
    mutable std::mutex mu_;
    std::vector<std::unique_ptr<Entry>> cache_;  // never shrinks: an Entry* stays valid for the process
    std::list<LiveModule> live_;
    std::vector<Key> off_, trying_;
    std::filesystem::path off_path_, trying_path_;
    std::atomic<uint32_t> candidates_{0};
    std::atomic<size_t> live_count_{0};
    bool said_marker_ = false;
};

}  // namespace kui::shader_swap
