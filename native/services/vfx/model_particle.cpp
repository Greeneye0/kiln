// SPDX-License-Identifier: MIT
// kiln.vfx's model particles (api-appearance D): the learned model table, its file and its post-tick learner. The decisions and the
// file format are in model_particle_core.h (host-tested); this file holds the state, the paths and the KilnApi calls.
#include "model_particle.h"

#include <windows.h>

#include <atomic>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <set>
#include <vector>

#include "core.h"
#include "model_particle_core.h"
#include "services/kiln_caps.h"

namespace kvx::mp {
namespace {

namespace fs = std::filesystem;

std::mutex g_mutex;
const KilnApi* g_mp_api = nullptr;
Header g_header;
Table g_carried;                   // what the boot cook answers from (the file as this start read it)
Table g_learned;                   // what this session resolved (starts as the carried table; written when it differs from the file)
std::set<std::string> g_wanted;    // every key a cook asked for
std::set<std::string> g_pending;   // keys to resolve in this resolver generation
uint64_t g_generation = ~0ull;
bool g_dirty = false;
KilnHandle g_tick = 0;
const KilnModelRefApi* g_refs = nullptr;

fs::path to_path(const std::string& utf8) { return fs::path(std::u8string(reinterpret_cast<const char8_t*>(utf8.data()), utf8.size())); }

fs::path table_file(const KilnApi* api) {
    char buf[1024];
    size_t n = 0;
    if (api->path(KILN_PATH_DATA, buf, sizeof buf, &n) != KILN_OK || n == 0 || n >= sizeof buf) return {};
    return to_path(std::string(buf, n)) / L"vfx" / L"cache" / L"model-particles.json";
}

Header header_of(const KilnApi* api) {
    Header h;
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    if (api->build_info(&bi) == KILN_OK && bi.exe_sha256[0]) {
        h.game = std::string(bi.exe_sha256, strnlen(bi.exe_sha256, sizeof bi.exe_sha256));
        h.side = bi.side == KILN_SIDE_CLIENT ? "client" : "server";
    }
    return h;
}

// Atomically, under a name of this process's own (as boot.cpp's carry-over index).
void write_file(const fs::path& file, const std::string& text) {
    std::error_code ec;
    fs::create_directories(file.parent_path(), ec);
    const fs::path tmp = file.parent_path() / to_path("model-particles." + std::to_string(GetCurrentProcessId()) + ".tmp");
    {
        std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
        f.write(text.data(), static_cast<std::streamsize>(text.size()));
        if (!f) {
            f.close();
            fs::remove(tmp, ec);
            return;
        }
    }
    if (!MoveFileExW(tmp.c_str(), file.c_str(), MOVEFILE_REPLACE_EXISTING)) fs::remove(tmp, ec);
}

constexpr size_t kPerTick = 16;  // resolves per tick: a cache hit is cheap, a miss reads kiln.gamedata and the model's bytes

void KILN_CALL learn_tick(const KilnTickInfo*, void*) {
    const KilnApi* api = g_mp_api;
    if (!api || (api->on_tick_thread && !api->on_tick_thread())) return;
    std::vector<std::string> todo;
    {
        std::lock_guard lock(g_mutex);
        if (g_wanted.empty()) return;
        if (!g_refs)
            g_refs = static_cast<const KilnModelRefApi*>(api->service(KilnStr{KILN_MODEL_REF_SERVICE, sizeof(KILN_MODEL_REF_SERVICE) - 1}, KILN_MODEL_REF_VERSION));
        if (!g_refs || g_refs->header.size < sizeof(KilnModelRefApi)) {
            g_refs = nullptr;
            return;
        }
        const uint64_t gen = g_refs->generation();
        if (gen != g_generation) {
            g_generation = gen;
            g_pending = g_wanted;
        }
        for (auto it = g_pending.begin(); it != g_pending.end() && todo.size() < kPerTick;) {
            todo.push_back(*it);
            it = g_pending.erase(it);
        }
        if (todo.empty() && !g_dirty) return;
    }
    // Resolved outside the lock: model_ref takes its own, and a cook asking model_of meanwhile must not wait on it.
    std::vector<std::pair<std::string, Answer>> learned;
    for (const std::string& key : todo) {
        KilnModelRef ref;
        if (!ref_of(key, &ref)) continue;
        KilnModelDescriptor d{};
        d.size = sizeof d;
        const KilnResult rc = g_refs->resolve(&ref, &d);
        Answer a;
        if (decide(rc, d, &a) != Decision::NotYet) learned.emplace_back(key, std::move(a));
        // NotYet: tried again at the next resolver generation (a world becoming ready is one)
    }
    std::string text;
    fs::path file;
    {
        std::lock_guard lock(g_mutex);
        for (auto& [key, a] : learned) {
            const auto was = g_learned.find(key);
            if (was != g_learned.end() && was->second == a) continue;
            const auto boot = g_carried.find(key);
            const bool news = boot == g_carried.end() || !(boot->second == a);
            if (news && a.known) KV_I("vfx: model %s learned (%s): its particles draw it from the next start", key.c_str(), kvb::guid_text(a.model).c_str());
            else if (news) KV_W("vfx: model %s: %s: its particles draw nothing", key.c_str(), a.why.c_str());
            g_learned[key] = std::move(a);
            g_dirty = true;
        }
        if (!g_pending.empty() || !g_dirty || g_header.game.empty()) return;
        g_dirty = false;
        text = to_json(g_header, g_learned);
        file = table_file(api);
    }
    if (!file.empty()) {
        try {
            write_file(file, text);
        } catch (...) {
            KV_I("vfx: the learned model table could not be written: model particles keep their models of the last start");
        }
    }
}

// The rows (sigdb/capabilities/vfx.json). Motion is the same module as the particles, so it follows them. The binding (a play's own
// model, VfxParams.WithModel) is held: no per-recipient source of a live model is qualified (api-appearance REPORT).
constexpr char kRowModels[] = "vfx.model_particles", kRowMotion[] = "vfx.model_particle_motion", kRowBinding[] = "vfx.model_particle_binding";

void report(const KilnApi* api, KilnOwner owner, const char* row, bool on, uint32_t reason, const std::string& text) {
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    caps->report(owner, KilnStr{row, std::strlen(row)}, on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE, on ? KILN_CAP_REASON_NONE : reason,
                 KilnStr{text.data(), text.size()});
}

void report_rows(const KilnApi* api, KilnOwner owner) {
    const kvb::ModuleInfo m = kvb::starter_module(kvb::Module::Model);
    const std::string bad = kvb::check_module(m.data, m.size);
    const std::string on = "kiln.vfx model particles (0.2.0-dev.33): a model learned while a world ran draws; one named for the first time draws from the next start";
    const std::string off = "Kiln's model particle module failed its check (" + bad + "): model particles draw nothing this session";
    report(api, owner, kRowModels, bad.empty(), KILN_CAP_REASON_FAULTED, bad.empty() ? on : off);
    report(api, owner, kRowMotion, bad.empty(), KILN_CAP_REASON_FAULTED, bad.empty() ? "kiln.vfx model particles (0.2.0-dev.33): spinAxis and orbit" : off);
    report(api, owner, kRowBinding, false, KILN_CAP_REASON_POLICY,
           "held: a play's own model (VfxParams.WithModel, usePlaybackModel) needs a qualified per-viewer source of a live model; the block's model draws");
}

}  // namespace

void load(const KilnApi* api, KilnOwner owner) {
    report_rows(api, owner);
    std::lock_guard lock(g_mutex);
    g_mp_api = api;
    g_carried.clear();
    g_header = header_of(api);
    const fs::path file = table_file(api);
    std::string why;
    try {
        std::error_code ec;
        if (file.empty() || g_header.game.empty() || !fs::exists(file, ec)) {
            g_learned = g_carried;
            return;
        }
        const auto size = fs::file_size(file, ec);
        if (ec || size > kMaxFileBytes) why = "larger than its limit";
        std::string text;
        if (why.empty()) {
            std::ifstream f(file, std::ios::binary);
            text.resize(static_cast<size_t>(size));
            f.read(text.data(), static_cast<std::streamsize>(size));
            text.resize(static_cast<size_t>(f.gcount()));
            from_json(text, g_header, &g_carried, &why);
        }
    } catch (...) {
        g_carried.clear();
        why = "it could not be read";
    }
    if (!why.empty()) KV_I("vfx: the learned model table is not used (%s): model particles draw from the next start", why.c_str());
    else if (!g_carried.empty()) KV_D("vfx: %zu learned model(s) carried from the last start", g_carried.size());
    g_learned = g_carried;
}

kvb::CookOptions::ModelAnswer model_of(const std::string& key, kvb::Guid* model, std::string* why) {
    std::lock_guard lock(g_mutex);
    KilnModelRef ref;
    if (ref_of(key, &ref) && g_wanted.size() < kMaxKeys && g_wanted.insert(key).second) g_pending.insert(key);
    return answer_of(g_carried, key, model, why);
}

void start(const KilnApi* api, KilnOwner owner) {
    std::lock_guard lock(g_mutex);
    g_mp_api = api;
    if (g_tick || g_wanted.empty()) return;  // no model particle: nothing to learn (a later cook_code that names one calls start again)
    if (api->subscribe_tick(owner, KILN_TICK_POST, &learn_tick, nullptr, &g_tick) != KILN_OK) {
        g_tick = 0;
        KV_W("vfx: model particles can't learn their models this session (no tick): they draw what the last start learned");
    }
}

}  // namespace kvx::mp
