// SPDX-License-Identifier: MIT
// Production shader hosts over synthetic rewriters and a driver that records the exact order of copies and retries.
#include <windows.h>
#include <sys/wait.h>
#include <unistd.h>

#include <atomic>
#include <latch>
#include <cassert>
#include <cstdarg>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <thread>
#include <vector>

#include "../../vfx/kiln_vfx_subsurface_internal.h"
#include "../mesh_glow_patch.h"
#include "../mesh_glow_shader.h"
#include "../subsurface_mark.h"
#include "../subsurface_shader.h"
#include "../ui.h"

namespace fs = std::filesystem;
using namespace kui;
namespace skin = kui::subsurface;
namespace {
enum Code : uint32_t { other = 1, light, model, glow, mark, combined, lit };
fs::path root;
std::atomic<unsigned> asks{}, scans{}, glow_scans{}, mark_writes{}, light_writes{}, lines{}, last{}, paths{};
uint32_t demand = 1;
bool json_on = true, glow_on = true, reject_glow = false, reject_mark = false, reject_light = false;
std::string reason;
std::mutex messages;
std::latch all_modules(7), all_pipelines(7);
bool threaded = false;
thread_local std::vector<uint32_t> modules, pipes, destroyed;
thread_local std::vector<uint32_t> deny_modules, deny_pipes;
thread_local VkResult refusal = VK_ERROR_UNKNOWN;
thread_local unsigned sequence = 0, partial = 0;
const auto device = reinterpret_cast<VkDevice>(0xabcd);
const char* const marker = "subsurface-patch.trying";
const char* const disabled = "subsurface-patch.off";

std::string text(const char* file) {
    std::ifstream in(root / file);
    return std::string(std::istreambuf_iterator<char>(in), {});
}
uint32_t KILN_CALL wanted_count() { ++asks; return demand; }
void KILN_CALL outcome(uint32_t state, uint32_t, const char* why) {
    std::lock_guard lock(messages);
    if (state > last) {
        last = state;
        reason = why;
    }
}
KilnVfxSubsurfaceInternalApi table{{sizeof(table), KILN_VFX_SUBSURFACE_INTERNAL_VERSION}, wanted_count, outcome};
const void* KILN_CALL service(KilnStr key, uint32_t v) {
    assert(std::string(key.ptr, key.len) == KILN_VFX_SUBSURFACE_INTERNAL_SERVICE && v == 1);
    return &table;
}
KilnResult KILN_CALL path(int32_t k, char* dst, size_t cap, size_t* n) {
    ++paths;
    assert(k == KILN_PATH_STATE);
    *n = root.string().size();
    assert(*n < cap);
    std::memcpy(dst, root.string().data(), *n);
    return KILN_OK;
}

bool denied(const std::vector<uint32_t>& list, uint32_t code) {
    return std::find(list.begin(), list.end(), code) != list.end();
}
uint32_t tag(VkShaderModule module) { return reinterpret_cast<uintptr_t>(module) & 255; }
VkResult module(VkDevice, const VkShaderModuleCreateInfo* info, const VkAllocationCallbacks*, VkShaderModule* out) {
    const uint32_t code = info->pCode[info->codeSize / 4 - 1];
    modules.push_back(code);
    if (code == lit || code == combined || code == mark) {
        if (threaded) all_modules.arrive_and_wait();
        assert(fs::exists(root / marker));
    }
    if (denied(deny_modules, code)) return refusal;
    *out = reinterpret_cast<VkShaderModule>((static_cast<uintptr_t>(++sequence) << 8) | code);
    return VK_SUCCESS;
}
VkResult pipeline(uint32_t count, VkShaderModule m, VkPipeline* out) {
    const uint32_t code = tag(m);
    pipes.push_back(code);
    if (code == lit || code == combined || code == mark) {
        if (threaded) all_pipelines.arrive_and_wait();
        assert(fs::exists(root / marker));
        assert(!fs::exists(root / "mesh-glow-patch.trying"));
    } else if (code == glow && !threaded) assert(fs::exists(root / "mesh-glow-patch.trying"));
    if (denied(deny_pipes, code)) {
        for (uint32_t i = 0; i < count; ++i) assert(!out[i]);
        if (refusal == VK_ERROR_UNKNOWN) out[0] = reinterpret_cast<VkPipeline>(0xd00d);
        return refusal;
    }
    for (uint32_t i = 0; i < count; ++i) out[i] = reinterpret_cast<VkPipeline>(static_cast<uintptr_t>(i + 1));
    return VK_SUCCESS;
}
VkResult compute(VkDevice, VkPipelineCache, uint32_t n, const VkComputePipelineCreateInfo* infos,
                 const VkAllocationCallbacks*, VkPipeline* out) {
    if (n == 2) assert(tag(infos[1].stage.module) == other);
    return pipeline(n, infos[0].stage.module, out);
}
VkResult graphics(VkDevice, VkPipelineCache, uint32_t n, const VkGraphicsPipelineCreateInfo* infos,
                  const VkAllocationCallbacks*, VkPipeline* out) {
    if (n == 2 && (infos[0].flags & VK_PIPELINE_CREATE_EARLY_RETURN_ON_FAILURE_BIT)) {
        assert(tag(infos[0].pStages[0].module) == other);
        assert(!out[0] && !out[1]);
        return VK_ERROR_UNKNOWN;  // only the unrelated first pipeline was attempted
    }
    if (n == 2) assert(infos[1].pStages[0].module == infos[0].pStages[0].module);
    return pipeline(n, infos[0].pStages[0].module, out);
}
void destroy_module(VkDevice, VkShaderModule m, const VkAllocationCallbacks*) { destroyed.push_back(tag(m)); }
void destroy_pipeline(VkDevice, VkPipeline p, const VkAllocationCallbacks*) {
    assert(p == reinterpret_cast<VkPipeline>(0xd00d));
    ++partial;
}
PFN_vkVoidFunction proc(VkDevice, const char* name) {
    if (!std::strcmp(name, "vkDestroyPipeline")) return reinterpret_cast<PFN_vkVoidFunction>(destroy_pipeline);
    if (!std::strcmp(name, "vkDestroyShaderModule")) return reinterpret_cast<PFN_vkVoidFunction>(destroy_module);
    return nullptr;
}
const FogReal lighting{module, compute, proc};
const MeshGlowReal models{module, graphics, proc};

void start(bool ready = true) {
    mesh_glow_shader_start();
    skin::start();
    paths = 0;  // glow has its own state files
    if (ready) skin::ready();
}
VkShaderModule make(Code code, VkResult expected = VK_SUCCESS) {
    const uint32_t w[]{0, 0, 0, 0, code};
    VkShaderModuleCreateInfo info{};
    info.codeSize = sizeof w;
    info.pCode = w;
    VkShaderModule m{};
    VkResult r = VK_SUCCESS;
    if (!mesh_glow_create_shader_module(models, device, &info, nullptr, &m, &r) &&
        !skin::create_module(lighting, device, &info, nullptr, &m, &r))
        r = module(device, &info, nullptr, &m);
    assert(r == expected);
    return m;
}
void build(VkShaderModule m, bool model_shader, VkResult expected = VK_SUCCESS) {
    VkPipeline out[]{reinterpret_cast<VkPipeline>(0xbad), reinterpret_cast<VkPipeline>(0xbad)};
    VkResult r = VK_SUCCESS;
    if (model_shader) {
        VkPipelineShaderStageCreateInfo stage{};
        stage.module = m;
        VkGraphicsPipelineCreateInfo infos[2]{};
        for (auto& i : infos) i.stageCount = 1, i.pStages = &stage;
        r = mesh_glow_create_graphics_pipelines(models, device, {}, 2, infos, nullptr, out);
        assert(stage.module == m);
    } else {
        VkComputePipelineCreateInfo infos[2]{};
        infos[0].stage.module = m;
        infos[1].stage.module = reinterpret_cast<VkShaderModule>(static_cast<uintptr_t>(other));
        if (!skin::create_compute(lighting, device, {}, 2, infos, nullptr, out, &r))
            r = compute(device, {}, 2, infos, nullptr, out);
        assert(infos[0].stage.module == m);
    }
    assert(r == expected);
    if (r == VK_SUCCESS) assert(out[0] && out[1]);
}
void concurrent() {
    start();
    threaded = true;
    std::vector<std::thread> threads;
    for (unsigned i = 0; i < 7; ++i) threads.emplace_back([i] {
        sequence = 100 * i;
        bool model_shader = (i % 2) != 0;
        const auto m = make(model_shader ? model : light);
        assert(tag(m) == (model_shader ? combined : lit));
        build(m, model_shader);
        mesh_glow_destroy_shader_module(device, m);
        skin::forget(device, m);
    });
    for (auto& t : threads) t.join();
    assert(asks == 1 && light_writes == 1 && mark_writes == 1 && lines == 1 && last == KILN_VFX_SUBSURFACE_RUNS);
    assert(!fs::exists(root / marker));
}

struct Case { const char* name; void (*run)(); };
const Case cases[]{
    {"no-demand", [] {
        demand = 0;
        std::ofstream(root / marker) << "mark 20-0001 v" << skin::kMarkVersion << "\n";
        start();
        assert(!asks);
        assert(tag(make(light)) == light);
        demand = 1;  // a late definition waits for another start
        auto m = make(model);
        assert(tag(m) == glow);
        build(m, true);
        assert(mesh_glow_shaders_patched() == 2 && !scans && asks == 1 && !paths);
        assert(fs::exists(root / marker) && !fs::exists(root / disabled));
    }},
    {"nothing-read", [] {
        glow_on = false;
        demand = 0;
        start();
        VkShaderModuleCreateInfo info{};
        info.pCode = reinterpret_cast<const uint32_t*>(1);
        info.codeSize = 1024;
        VkShaderModule m{};
        VkResult r{};
        for (int i = 0; i < 100; ++i) {
            assert(!mesh_glow_create_shader_module(models, device, &info, nullptr, &m, &r));
            assert(!skin::create_module(lighting, device, &info, nullptr, &m, &r));
        }
        assert(!scans && !glow_scans && !paths && asks == 1 && lines == 1 && fs::is_empty(root));
    }},
    {"overlay-off", [] {
        g_overlay_mode = OverlayMode::drawing_off;
        start();
        assert(tag(make(model)) == model && tag(make(light)) == light);
        assert(!asks && !paths && !scans && !glow_scans && reason.find("overlay") != std::string::npos);
    }},
    {"json-off", [] {
        json_on = false;
        start();
        assert(tag(make(model)) == glow && tag(make(light)) == light);
        assert(!asks && !scans && !paths && reason.find("ui.subsurface") != std::string::npos);
    }},
    {"env-off", [] {
        setenv("KILN_SUBSURFACE", "0", 1);
        start();
        assert(tag(make(model)) == glow && tag(make(light)) == light && !asks && !paths && !scans);
    }},
    {"env-on", [] {
        setenv("KILN_SUBSURFACE", "1", 1);
        json_on = false;
        start();
        assert(tag(make(light)) == lit && asks == 1);
    }},
    {"old-table", [] {
        table.header.size--;
        start();
        assert(tag(make(model)) == glow && tag(make(light)) == light && !asks && !scans);
    }},
    {"early", [] {
        start(false);
        assert(tag(make(light)) == light);
        skin::ready();
        assert(tag(make(model)) == glow && !asks && !scans && last == KILN_VFX_SUBSURFACE_OFF);
    }},
    {"success", [] {
        start();
        assert(tag(make(other)) == other && !mark_writes && !light_writes);
        auto m = make(model);
        assert(tag(m) == combined && !mesh_glow_shader_offsets(nullptr, nullptr));
        build(m, true);
        assert(mesh_glow_shader_offsets(nullptr, nullptr) && last == KILN_VFX_SUBSURFACE_PATCHED);
        auto l = make(light);
        assert(last == KILN_VFX_SUBSURFACE_PATCHED);
        std::thread worker([l] { build(l, false); });
        worker.join();
        assert(last == KILN_VFX_SUBSURFACE_RUNS && lines == 1);
        auto second = make(light);
        build(second, false);
        assert(lines == 1 && light_writes == 1 && asks == 1);
        skin::forget(device, l);
        VkComputePipelineCreateInfo c{};
        c.stage.module = l;
        VkResult r{};
        VkPipeline out{};
        assert(!skin::create_compute(lighting, device, {}, 1, &c, nullptr, &out, &r));
        skin::forget_device(device);
        c.stage.module = second;
        assert(!skin::create_compute(lighting, device, {}, 1, &c, nullptr, &out, &r));
    }},
    {"miss", [] {
        start();
        make(other);
        for (int i = 0; i < 900; ++i) skin::after_present();
        assert(!skin::watch.load() && last == 0 && lines == 1);
    }},
    {"late-pipeline", [] {
        start();
        const auto l = make(light);
        for (int i = 0; i < 601; ++i) skin::after_present();
        build(l, false);
        assert(last == KILN_VFX_SUBSURFACE_RUNS);
    }},
    {"unreadable-record", [] {
        fs::create_directory(root / disabled);
        start();
        assert(tag(make(model)) == glow && tag(make(light)) == light && !scans);
        assert(last == KILN_VFX_SUBSURFACE_OFF && lines == 1);
    }},
    {"crash-record-not-transferred", [] {
        std::ofstream(root / marker) << "mark 20-0001 v" << skin::kMarkVersion << "\n";
        fs::create_directory(root / disabled);
        start();
        assert(tag(make(model)) == glow && tag(make(light)) == light && !scans);
        assert(fs::exists(root / marker) && reason.find(".trying") != std::string::npos);
    }},
    {"matcher-light", [] {
        reject_light = true;
        start();
        assert(tag(make(light)) == light && tag(make(light)) == light);
        assert(last == KILN_VFX_SUBSURFACE_OFF && lines == 1 && light_writes == 1 && fs::is_empty(root));
    }},
    {"matcher-mark", [] {
        reject_mark = true;
        start();
        auto m = make(model);
        assert(tag(m) == glow && reason.find("mark") != std::string::npos);
        build(m, true);
        assert(mesh_glow_shader_offsets(nullptr, nullptr) && fs::is_empty(root));
    }},
    {"glow-off", [] {
        glow_on = false;
        start();
        auto m = make(model);
        assert(tag(m) == mark && !glow_scans);
        build(m, true);
        assert(!mesh_glow_shaders_patched() && !mesh_glow_shader_offsets(nullptr, nullptr));
    }},
    {"glow-refused", [] {
        reject_glow = true;
        start();
        auto m = make(model);
        assert(tag(m) == mark);
        build(m, true);
        assert(!mesh_glow_shaders_patched() && !mesh_glow_shader_offsets(nullptr, nullptr));
    }},
    {"light-module", [] {
        deny_modules = {lit};
        start();
        assert(tag(make(light)) == light && tag(make(light)) == light);
        assert((modules == std::vector<uint32_t>{lit, light, light}));
        assert(text(disabled).starts_with("lighting ") && lines == 1);
    }},
    {"light-pipeline", [] {
        deny_pipes = {lit};
        start();
        auto l = make(light);
        skin::forget(device, VK_NULL_HANDLE);  // a null vkDestroyShaderModule must leave l live
        build(l, false);
        build(l, false);
        assert((pipes == std::vector<uint32_t>{lit, light, light}));
        assert((destroyed == std::vector<uint32_t>{light, light}) && partial == 1);
        assert(text(disabled).starts_with("lighting ") && last == KILN_VFX_SUBSURFACE_OFF);
    }},
    {"mark-module", [] {
        deny_modules = {combined};
        start();
        auto m = make(model);
        assert((modules == std::vector<uint32_t>{combined, glow}));
        build(m, true);
        assert(mesh_glow_shader_offsets(nullptr, nullptr));
        assert(text(disabled).starts_with("mark ") && !fs::exists(root / "mesh-glow-patch.off"));
    }},
    {"both-modules", [] {
        deny_modules = {combined, glow};
        start();
        assert(tag(make(model)) == model);
        assert((modules == std::vector<uint32_t>{combined, glow, model}));
        assert(text(disabled).starts_with("mark ") && fs::exists(root / "mesh-glow-patch.off"));
    }},
    {"mark-pipeline", [] {
        deny_pipes = {combined};
        start();
        const auto m = make(model);
        build(m, true);
        assert((pipes == std::vector<uint32_t>{combined, glow}) && partial == 1);
        assert((destroyed == std::vector<uint32_t>{glow}));
        assert(mesh_glow_shader_offsets(nullptr, nullptr) && !fs::exists(root / "mesh-glow-patch.off"));
        build(m, true);
        assert(pipes.back() == glow && tag(make(model)) == glow);
    }},
    {"unattempted-mark", [] {
        start();
        VkPipelineShaderStageCreateInfo stages[2]{};
        stages[0].module = make(other);
        stages[1].module = make(model);
        assert(tag(stages[1].module) == combined);
        VkGraphicsPipelineCreateInfo infos[2]{};
        infos[0].flags = VK_PIPELINE_CREATE_EARLY_RETURN_ON_FAILURE_BIT;
        for (unsigned i = 0; i < 2; ++i) infos[i].stageCount = 1, infos[i].pStages = &stages[i];
        VkPipeline out[2]{};
        assert(mesh_glow_create_graphics_pipelines(models, device, {}, 2, infos, nullptr, out) == VK_ERROR_UNKNOWN);
        assert(!fs::exists(root / disabled) && !fs::exists(root / "mesh-glow-patch.off"));
        build(stages[1].module, true);
        assert(pipes.back() == combined);
    }},
    {"both-pipelines", [] {
        deny_pipes = {combined, glow};
        start();
        build(make(model), true);
        assert((pipes == std::vector<uint32_t>{combined, glow, model}) && partial == 2);
        assert((destroyed == std::vector<uint32_t>{model, glow}) && !mesh_glow_shaders_patched());
        assert(text(disabled).starts_with("mark ") && fs::exists(root / "mesh-glow-patch.off"));
    }},
    {"fallback-module-refused", [] {
        deny_pipes = {combined};
        deny_modules = {glow};
        start();
        build(make(model), true);
        assert((pipes == std::vector<uint32_t>{combined, model}) && partial == 1);
        assert((modules == std::vector<uint32_t>{combined, glow, model}));
        assert(text(disabled).starts_with("mark ") && fs::exists(root / "mesh-glow-patch.off"));
    }},
    {"mark-only-pipeline", [] {
        glow_on = false;
        deny_pipes = {mark};
        start();
        build(make(model), true);
        assert((pipes == std::vector<uint32_t>{mark, model}) && partial == 1 && !mesh_glow_shaders_patched());
    }},
    {"lost", [] {
        refusal = VK_ERROR_DEVICE_LOST;
        deny_modules = {combined, lit};
        start();
        make(model, refusal);
        make(light, refusal);
        deny_modules.clear();
        deny_pipes = {combined, lit};
        build(make(model), true, refusal);
        build(make(light), false, refusal);
        assert(modules.size() == 4 && pipes.size() == 2 && fs::is_empty(root));
    }},
    {"compile-required", [] {
        refusal = VK_PIPELINE_COMPILE_REQUIRED;
        deny_pipes = {combined, lit};
        start();
        auto l = make(light), m = make(model);
        build(m, true, refusal);
        build(l, false, refusal);
        assert(!mesh_glow_shaders_patched() && last == KILN_VFX_SUBSURFACE_PATCHED);
        deny_pipes.clear();
        build(m, true);
        build(l, false);
        assert(last == KILN_VFX_SUBSURFACE_RUNS && mesh_glow_shaders_patched() && fs::is_empty(root));
    }},
    {"missing-retry-functions", [] {
        start();
        VkShaderModuleCreateInfo info{};
        uint32_t words[]{0, 0, 0, 0, light};
        info.codeSize = sizeof words;
        info.pCode = words;
        VkShaderModule m{};
        VkResult r{};
        FogReal no_compute = lighting;
        no_compute.create_compute_pipelines = nullptr;
        assert(!skin::create_module(no_compute, device, &info, nullptr, &m, &r));
        words[4] = model;
        MeshGlowReal no_cleanup = models;
        no_cleanup.gdpa = nullptr;
        assert(mesh_glow_create_shader_module(no_cleanup, device, &info, nullptr, &m, &r));
        assert(tag(m) == glow && modules.size() == 1 && fs::is_empty(root));
        assert(last == KILN_VFX_SUBSURFACE_OFF);
    }},
    {"incomplete-hooks", [] {
        start();
        skin::incomplete_hooks();
        assert(tag(make(model)) == glow && tag(make(light)) == light);
        assert(lines == 1 && fs::is_empty(root) && last == KILN_VFX_SUBSURFACE_OFF);
    }},
    {"unwritable", [] {
        start();
        fs::create_directory(root / marker);
        assert(tag(make(light)) == light && tag(make(model)) == glow && lines == 1);
        assert(last == KILN_VFX_SUBSURFACE_OFF && !fs::exists(root / disabled));
    }},
    {"guard-lost", [] {
        start();
        auto l = make(light), m = make(model);
        fs::create_directory(root / marker);
        build(m, true);
        build(l, false);
        assert((pipes == std::vector<uint32_t>{glow, light}) && lines == 1);
    }},
    {"crashed", [] {
        start();
        const auto child = fork();
        assert(child >= 0);
        if (!child) {
            if (!skin::wanted()) _exit(1);
            skin::Attempt crash({skin::Part::mark, 20, 45});
            _exit(crash ? 0 : 1);
        }
        int status = 0;
        assert(waitpid(child, &status, 0) == child && status == 0);
        assert(text(marker).starts_with("mark "));
        assert(tag(make(light)) == light && tag(make(model)) == glow && !scans);
        assert(text(disabled).starts_with("mark ") && lines == 1 && !fs::exists(root / marker));
    }},
    {"current-light-blocks-both", [] {
        std::ofstream(root / disabled) << "bad\nlighting 128-aabb v" << skin::kLightingVersion << "\n";
        start();
        assert(tag(make(model)) == glow && tag(make(light)) == light && !scans && lines == 1);
    }},
    {"new-version", [] {
        std::ofstream(root / disabled) << "mark 128-aabb v" << skin::kMarkVersion + 1 << "\n";
        std::ofstream(root / marker) << "lighting 32-4 v" << skin::kLightingVersion + 1 << "\n";
        start();
        assert(tag(make(model)) == combined && tag(make(light)) == lit);
    }},
    {"concurrent", concurrent},
};
}  // namespace

namespace kui {
const KilnApi* g_api = nullptr;
bool vk_install() { return true; }
uint64_t vk_presents() { return 0; }
void logf(int, const char* fmt, ...) {
    if (std::strstr(fmt, "light under the skin")) ++lines;
}
bool chat_kiln_json_option(const char* key, bool fallback) {
    if (!std::strcmp(key, "meshGlowPatch")) return glow_on;
    if (!std::strcmp(key, "subsurface")) return json_on;
    return fallback;
}
int chat_env_switch(const char* name) {
    const auto* env = std::getenv(name);
    return !env ? -1 : std::strcmp(env, "1") == 0 ? 1 : std::strcmp(env, "0") == 0 ? 0 : -1;
}
namespace mesh_glow {
bool candidate(const uint32_t* w, size_t n) { ++glow_scans; return w[n - 1] == model; }
Verdict patch(const uint32_t* w, size_t n, std::vector<uint32_t>* out, Info* info) {
    if (reject_glow) return Verdict::refused;
    info->member3_offset = 40;
    info->member4_offset = 44;
    out->assign(w, w + n);
    out->push_back(glow);
    return Verdict::patched;
}
}  // namespace mesh_glow
namespace subsurface {
bool lighting_candidate(const uint32_t* w, size_t n) { ++scans; return w[n - 1] == light; }
bool mark_candidate(const uint32_t* w, size_t n) { ++scans; return w[n - 1] == model; }
Verdict patch_lighting(const uint32_t* w, size_t n, std::vector<uint32_t>* out, Info*) {
    ++light_writes;
    if (reject_light) return Verdict::refused;
    out->assign(w, w + n);
    out->push_back(lit);
    return Verdict::patched;
}
Verdict patch_mark(const uint32_t* w, size_t n, std::vector<uint32_t>* out, Info*) {
    ++mark_writes;
    if (reject_mark) return Verdict::refused;
    out->assign(w, w + n);
    out->push_back(w[n - 1] == glow ? combined : mark);
    return Verdict::patched;
}
}  // namespace subsurface
}  // namespace kui

int main(int argc, char** argv) {
    assert(argc >= 2);
    KilnApi api{};
    api.path = path;
    api.service = service;
    g_api = &api;
    unsetenv("KILN_MESH_GLOW_PATCH");
    unsetenv("KILN_SUBSURFACE");
    if (argc == 3) {  // TSan: threads directly, without a fork
        root = fs::path(argv[1]) / "tsan";
        fs::remove_all(root);
        fs::create_directories(root);
        concurrent();
        return 0;
    }
    unsigned failures = 0;
    for (const auto& test : cases) {
        root = fs::path(argv[1]) / test.name;
        fs::remove_all(root);
        fs::create_directories(root);
        const auto child = fork();
        assert(child >= 0);
        if (!child) {
            test.run();
            _exit(0);
        }
        int status = 0;
        if (waitpid(child, &status, 0) != child || status) {
            std::fprintf(stderr, "FAILED: %s\n", test.name);
            ++failures;
        }
    }
    std::printf("subsurface shader: %zu cases, %u failed\n", std::size(cases), failures);
    return failures ? 1 : 0;
}
