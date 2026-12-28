// SPDX-License-Identifier: MIT
// gate: binder localRender (client lighting only, schema/registry/localRender.json)
// The game's lighting compute shader and the crash guard it shares with the model shaders.
// No mod request means no candidate scan, no copy and no file access. Shader creation runs on seven threads.
#include <windows.h>

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "../vfx/kiln_vfx_subsurface_internal.h"
#include "subsurface_mark.h"
#include "subsurface_shader.h"
#include "ui.h"

namespace kui::subsurface {

std::atomic<bool> watch{false};

namespace {
enum class Gate { off, waiting, on };
std::atomic<Gate> gate{Gate::off};
std::atomic<bool> incomplete{false};
std::atomic<const KilnVfxSubsurfaceInternalApi*> service{nullptr};
std::atomic<uint32_t> status{0}, presents{0};
std::mutex decision;
const char* disabled = nullptr;
bool early = false;

void report(uint32_t state, const char* why, uint32_t reason = KILN_CAP_REASON_FAULTED) {
    auto old = status.load();
    do {
        if (state <= old) return;
    } while (!status.compare_exchange_weak(old, state));
    if (state != KILN_VFX_SUBSURFACE_PATCHED) {
        watch.store(false);
        logf(state == KILN_VFX_SUBSURFACE_OFF && reason == KILN_CAP_REASON_FAULTED ? KILN_LOG_WARN : KILN_LOG_INFO,
             "ui: light under the skin: %s", why);
    }
    if (const auto* api = service.load()) api->report(state, reason, why);
}
void off(const char* why, uint32_t reason = KILN_CAP_REASON_FAULTED) {
    report(KILN_VFX_SUBSURFACE_OFF, why, reason);
}

std::mutex files;
std::filesystem::path trying_path, off_path;
unsigned users = 0;

const char* name(Part part) { return part == Part::lighting ? "lighting" : "mark"; }
uint32_t version(Part part) { return part == Part::lighting ? kLightingVersion : kMarkVersion; }
std::string record(Shader shader) {
    char b[96];
    std::snprintf(b, sizeof b, "%s %zu-%016llx v%u\n", name(shader.part), shader.bytes,
                  static_cast<unsigned long long>(shader.hash), version(shader.part));
    return b;
}
bool current(const std::string& line) {
    char role[16]{};
    unsigned long long size, hash;
    unsigned v;
    if (std::sscanf(line.c_str(), "%15s %llu-%llx v%u", role, &size, &hash, &v) != 4) return false;
    for (Part p : {Part::lighting, Part::mark})
        if (!std::strcmp(role, name(p)) && v == version(p)) return true;
    return false;
}
bool write(const std::filesystem::path& path, const std::string& text, bool append) {
    try {
        std::ofstream out(path, std::ios::binary | (append ? std::ios::app : std::ios::trunc));
        out << text;
        out.close();
        return bool(out);
    } catch (...) {
        return false;
    }
}
void remove_marker() {
    std::error_code ec;
    std::filesystem::remove(trying_path, ec);
}

// A record for either half turns both off, even when the game starts with a different shader variant.
const char* previous_failure() {
    char dir[4096];
    size_t n = 0;
    if (!g_api->path || g_api->path(KILN_PATH_STATE, dir, sizeof dir, &n) != KILN_OK || !n || n >= sizeof dir)
        return "Kiln's state folder is unavailable. The game keeps its own light.";
    const std::filesystem::path root(std::u8string(reinterpret_cast<const char8_t*>(dir), n));
    trying_path = root / "subsurface-patch.trying";
    off_path = root / "subsurface-patch.off";
    std::string line, found;
    if (std::filesystem::exists(trying_path)) {
        std::ifstream in(trying_path);
        while (std::getline(in, line))
            if (current(line)) found += line + "\n";
        if (!in.eof() || in.bad()) return "Kiln cannot read kiln/state/subsurface-patch.trying. The game keeps its own light.";
    }
    if (!found.empty()) {
        if (!write(off_path, found, true))
            return "The game closed while compiling a shader. Kiln could not save the refusal. The record stays in kiln/state/subsurface-patch.trying.";
        remove_marker();
        return "The game closed while compiling a shader last time. Delete kiln/state/subsurface-patch.off to try again.";
    }
    if (!std::filesystem::exists(off_path)) return nullptr;
    std::ifstream in(off_path);
    while (std::getline(in, line))
        if (current(line)) return "The driver refused a shader before. Delete kiln/state/subsurface-patch.off to try again.";
    if (!in.eof() || in.bad()) return "Kiln cannot read kiln/state/subsurface-patch.off. The game keeps its own light.";
    return nullptr;
}

__declspec(noinline) bool candidate(const uint32_t* code, size_t words) {
    __try {
        return lighting_candidate(code, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
__declspec(noinline) bool copy_code(void* dst, const void* src, size_t bytes) {
    __try {
        std::memcpy(dst, src, bytes);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct Entry {
    Shader shader{};
    std::vector<uint32_t> original, changed;
    std::atomic<bool> usable{false};
};
struct Live {
    VkDevice device;
    VkShaderModule module;
    Entry* entry;
};
std::mutex modules;
std::vector<std::unique_ptr<Entry>> entries;  // bounded and never removed
std::vector<Live> live;
std::atomic<unsigned> live_count{0};

Entry* lookup(const VkShaderModuleCreateInfo& info) {
    const size_t words = info.codeSize / 4;
    if (!candidate(info.pCode, words)) return nullptr;
    std::vector<uint32_t> code(words);
    if (!copy_code(code.data(), info.pCode, info.codeSize)) return nullptr;
    uint64_t hash = 0xcbf29ce484222325ull;
    for (size_t i = 0; i < info.codeSize; ++i)
        hash = (hash ^ reinterpret_cast<const uint8_t*>(code.data())[i]) * 0x100000001b3ull;
    std::unique_lock lock(modules);
    for (auto& e : entries)
        if (e->shader.hash == hash && e->original == code) return e.get();
    if (entries.size() >= 16) return nullptr;
    auto e = std::make_unique<Entry>();
    e->shader = {Part::lighting, info.codeSize, hash};
    e->original = std::move(code);
    Info found;
    const auto verdict = patch_lighting(e->original.data(), words, &e->changed, &found);
    e->usable = verdict == Verdict::patched && !e->changed.empty();
    Entry* result = e.get();
    entries.push_back(std::move(e));
    lock.unlock();
    if (verdict != Verdict::not_candidate && verdict != Verdict::patched) refused(Part::lighting, found.why);
    return result;
}

void fail(Entry& e, VkResult result) {
    if (e.usable.exchange(false)) driver_refused(e.shader, result);
}
}  // namespace

void start() {
    const int env = chat_env_switch("KILN_SUBSURFACE");
    if (!overlay_drawing_on()) disabled = "Kiln's overlay Vulkan hooks are off.";
    else if (env == 0) disabled = "Switched off by KILN_SUBSURFACE=0.";
    else if (env < 0 && !chat_kiln_json_option("subsurface", true)) disabled = "Switched off in kiln.json (ui.subsurface).";
    if (!disabled) gate.store(Gate::waiting);
}

bool hooks() { return gate.load() != Gate::off; }

// All plugin mains have run. Do not ask for materials here: kiln.vfx's on_ready may follow ours.
void ready() {
    const auto* api = static_cast<const KilnVfxSubsurfaceInternalApi*>(
        g_api->service(KilnStr{KILN_VFX_SUBSURFACE_INTERNAL_SERVICE, sizeof(KILN_VFX_SUBSURFACE_INTERNAL_SERVICE) - 1},
                       KILN_VFX_SUBSURFACE_INTERNAL_VERSION));
    if (!api || api->header.version != KILN_VFX_SUBSURFACE_INTERNAL_VERSION || api->header.size < sizeof(*api) ||
        !api->wanted || !api->report) {
        gate.store(Gate::off);
        return;
    }
    std::unique_lock lock(decision);
    service.store(api);
    const bool missed = early;
    watch.store(!disabled && !missed);
    lock.unlock();
    if (disabled) off(disabled, KILN_CAP_REASON_POLICY);
    else if (missed) off("Shader creation began before Kiln's materials were ready. The game keeps its own light.");
}

bool wanted() {
    Gate value = gate.load();
    if (value != Gate::waiting) return value == Gate::on;
    std::unique_lock lock(decision);
    if (gate.load() != Gate::waiting) return gate.load() == Gate::on;
    const auto* api = service.load();
    if (!api) {
        early = true;
        gate.store(Gate::off);
        return false;
    }
    const bool requested = api->wanted() != 0;
    const char* why = nullptr;
    if (requested) {
        try {
            why = previous_failure();
        } catch (...) {
            why = "Kiln could not check the shader crash record. The game keeps its own light.";
        }
    }
    gate.store(requested && !why ? Gate::on : Gate::off);
    lock.unlock();
    if (why) off(why);
    else if (!requested) off("No material asked for it when shader creation began.", KILN_CAP_REASON_POLICY);
    return requested && !why;
}

void present() {
    // The menu may stay up while the game is still compiling. Leave the row
    // waiting so a later pipeline can report its actual result.
    if (presents.fetch_add(1) + 1 == 600 && wanted() && watch.exchange(false))
        logf(KILN_LOG_INFO, "ui: light under the skin: No matching lighting pipeline has been made yet.");
}

void incomplete_hooks() { incomplete.store(true); }

bool can_retry(Part part, VkDevice device, PFN_vkGetDeviceProcAddr gdpa, bool pipeline) {
    if (!incomplete.load() && pipeline && gdpa && gdpa(device, "vkDestroyShaderModule") && gdpa(device, "vkDestroyPipeline"))
        return true;
    refused(part, "the Vulkan functions needed to retry with the game's shader are unavailable");
    return false;
}

void refused(Part part, const char* why) {
    char b[320];
    std::snprintf(b, sizeof b, "The %s shader was left unchanged (%s).", name(part), *why ? why : "the shader was not recognized");
    off(b);
}
void driver_refused(Shader shader, VkResult result) {
    bool saved;
    {
        std::lock_guard lock(files);
        saved = write(off_path, record(shader), true);
    }
    char b[320];
    std::snprintf(b, sizeof b, "The driver refused the %s shader (%d). %s", name(shader.part), static_cast<int>(result),
                  saved ? "Delete kiln/state/subsurface-patch.off to try again." : "Kiln could not save the refusal.");
    off(b);
}
void patched() { report(KILN_VFX_SUBSURFACE_PATCHED, "", KILN_CAP_REASON_NONE); }

Attempt::Attempt(Shader shader) : active_(false) {
    {
        std::lock_guard lock(files);
        if (write(trying_path, record(shader), users != 0)) {
            ++users;
            active_ = true;
        }
    }
    if (!active_) off("Kiln cannot write kiln/state/subsurface-patch.trying. The game keeps its own light.");
}
Attempt::~Attempt() {
    if (!active_) return;
    std::lock_guard lock(files);
    if (--users == 0) remove_marker();
}

static void discard(VkDevice device, VkShaderModule module) {
    if (!live_count.load()) return;
    std::lock_guard lock(modules);
    std::erase_if(live, [&](const Live& item) { return item.device == device && (!module || item.module == module); });
    live_count.store(static_cast<unsigned>(live.size()));
}

void forget(VkDevice device, VkShaderModule module) {
    if (module) discard(device, module);
}
void forget_device(VkDevice device) { discard(device, VK_NULL_HANDLE); }

bool create_module(const FogReal& real, VkDevice device, const VkShaderModuleCreateInfo* info,
                   const VkAllocationCallbacks* allocator, VkShaderModule* module, VkResult* result) {
    if (!module || !info || !info->pCode || info->codeSize < 20 || (info->codeSize & 3) || !wanted()) return false;
    Entry* e;
    try {
        e = lookup(*info);
    } catch (...) {
        refused(Part::lighting, "could not prepare a copy");
        return false;
    }
    if (!e || !e->usable.load() || !can_retry(Part::lighting, device, real.gdpa, real.create_compute_pipelines != nullptr))
        return false;
    VkShaderModuleCreateInfo copy = *info;
    copy.pCode = e->changed.data();
    copy.codeSize = e->changed.size() * 4;
    {
        Attempt attempt(e->shader);
        if (!attempt) return false;
        *result = real.create_shader_module(device, &copy, allocator, module);
    }
    if (*result == VK_SUCCESS) {
        forget(device, *module);
        {
            std::lock_guard lock(modules);
            live.push_back({device, *module, e});
            live_count.store(static_cast<unsigned>(live.size()));
        }
        patched();
    } else if (*result != VK_ERROR_DEVICE_LOST) {
        fail(*e, *result);
        *result = real.create_shader_module(device, info, allocator, module);
        if (*result == VK_SUCCESS) forget(device, *module);
    }
    return true;
}

bool create_compute(const FogReal& real, VkDevice device, VkPipelineCache cache, uint32_t count,
                    const VkComputePipelineCreateInfo* infos, const VkAllocationCallbacks* allocator,
                    VkPipeline* pipelines, VkResult* result) {
    if (!live_count.load() || !infos || !count || !pipelines) return false;
    // The game creates one compute pipeline at a time. Preserve the other stages of a batch on retry.
    std::vector<Live> matched;
    {
        std::lock_guard lock(modules);
        for (const auto& item : live)
            if (item.device == device && std::any_of(infos, infos + count, [&](const auto& c) { return c.stage.module == item.module; }))
                matched.push_back(item);
    }
    if (matched.empty()) return false;
    bool made = false;
    *result = VK_ERROR_INITIALIZATION_FAILED;
    if (std::all_of(matched.begin(), matched.end(), [](auto& m) { return m.entry->usable.load(); })) {
        {
            Attempt attempt(matched.front().entry->shader);
            if (attempt) {
                made = true;
                std::fill_n(pipelines, count, VK_NULL_HANDLE);
                *result = real.create_compute_pipelines(device, cache, count, infos, allocator, pipelines);
            }
        }
        if (made) {
            if (*result == VK_SUCCESS) report(KILN_VFX_SUBSURFACE_RUNS, "The game made its lighting pipeline.", KILN_CAP_REASON_NONE);
            if (*result >= VK_SUCCESS || *result == VK_ERROR_DEVICE_LOST) return true;
            for (auto& item : matched) fail(*item.entry, *result);
        }
    }
    if (!made) std::fill_n(pipelines, count, VK_NULL_HANDLE);
    if (!real.gdpa) return true;
    const auto destroy_module = reinterpret_cast<PFN_vkDestroyShaderModule>(real.gdpa(device, "vkDestroyShaderModule"));
    const auto destroy_pipeline = reinterpret_cast<PFN_vkDestroyPipeline>(real.gdpa(device, "vkDestroyPipeline"));
    if (!destroy_module || !destroy_pipeline) return true;
    std::vector<VkComputePipelineCreateInfo> copy(infos, infos + count);
    std::vector<VkShaderModule> originals;
    originals.reserve(matched.size());
    for (const auto& item : matched) {
        VkShaderModuleCreateInfo create{};
        create.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
        create.codeSize = item.entry->original.size() * 4;
        create.pCode = item.entry->original.data();
        VkShaderModule own = VK_NULL_HANDLE;
        const VkResult retry = real.create_shader_module(device, &create, allocator, &own);
        if (retry != VK_SUCCESS) {
            for (auto m : originals) destroy_module(device, m, allocator);
            *result = retry;
            return true;
        }
        originals.push_back(own);
        for (auto& c : copy)
            if (c.stage.module == item.module) c.stage.module = own;
    }
    for (uint32_t i = 0; i < count; ++i) {
        if (pipelines[i]) destroy_pipeline(device, pipelines[i], allocator);
        pipelines[i] = VK_NULL_HANDLE;
    }
    *result = real.create_compute_pipelines(device, cache, count, copy.data(), allocator, pipelines);
    for (auto m : originals) destroy_module(device, m, allocator);
    return true;
}

}  // namespace kui::subsurface
