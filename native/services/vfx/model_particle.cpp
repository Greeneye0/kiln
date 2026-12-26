// SPDX-License-Identifier: MIT
// gate: binder vfx (model particles: the learned model table, read through kiln.internal.model_ref and kiln.gamedata on a world's post tick, and at start from the installed mods' files; its file is Kiln's own <data>/vfx/cache/model-particles.json)
// kiln.vfx's model particles (api-appearance D): the learned model table, its file and its post-tick learner. The decisions and the
// file format are in model_particle_core.h (host-tested); this file holds the state, the paths and the KilnApi calls.
#include "model_particle.h"

#include <windows.h>

#include <atomic>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <vector>

#include "../assets/cooktrust.h"
#include "core.h"
#include "model_missing.h"
#include "model_particle_core.h"
#include "services/kiln_caps.h"

namespace kvx::mp {
namespace {

namespace fs = std::filesystem;

std::mutex g_mutex;
std::mutex g_write_mutex;          // serializes atomic temp-file writes across world threads
std::atomic<const KilnApi*> g_mp_api{nullptr};
std::atomic<const KilnModelRefApi*> g_refs{nullptr};
std::atomic<uint64_t> g_write_seq{0};
uint64_t g_written_seq = 0;        // guarded by g_write_mutex
Header g_header;
Table g_carried;                   // the last starts' answers (the file as this start read it)
Said g_carried_said;               // what the mods' files named when each was learned
Table g_learned;                   // what this session resolved (starts as the carried table; written when it differs from the file)
Said g_learned_said;
Table g_used;                      // what this start's cook drew for each key it asked
std::set<kvb::Guid> g_missing;     // the models that were not there when the game's resources started
Reader g_reader;
std::shared_ptr<const Installed> g_installed;  // the mods' files, read at the first key asked
std::optional<ka::CookTrust> g_trust;          // under g_read_mutex: kiln.assets' rule for cooked files, read with them
std::mutex g_read_mutex;                       // one reader of the files; never taken while g_mutex is held
Queue g_queue;                     // the keys cooks asked for, and those still to resolve in this resolver generation
bool g_dirty = false;
WriteRetry g_write_retry;
KilnHandle g_tick = 0;             // the server world's post tick (a host)
KilnHandle g_client_tick = 0;      // the client world's post tick (a host, and a joined client, which has no server world)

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

// Atomically, under a name of this process's own (as boot.cpp's carry-over index). Caller holds g_write_mutex.
bool write_file(const fs::path& file, const std::string& text) {
    std::error_code ec;
    fs::create_directories(file.parent_path(), ec);
    const fs::path tmp = file.parent_path() / to_path("model-particles." + std::to_string(GetCurrentProcessId()) + ".tmp");
    {
        std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
        if (!f) return false;
        f.write(text.data(), static_cast<std::streamsize>(text.size()));
        f.flush();
        f.close();
        if (!f) {
            fs::remove(tmp, ec);
            return false;
        }
    }
    if (!MoveFileExW(tmp.c_str(), file.c_str(), MOVEFILE_REPLACE_EXISTING)) {
        fs::remove(tmp, ec);
        return false;
    }
    return true;
}

constexpr size_t kMaxModelBytes = size_t{1} << 20;  // kiln.internal.model_ref's bound on a RenderModel

const KilnModelRefApi* model_refs(const KilnApi* api) {
    if (const KilnModelRefApi* r = g_refs.load(std::memory_order_acquire)) return r;
    const auto* found = static_cast<const KilnModelRefApi*>(
        api->service(KilnStr{KILN_MODEL_REF_SERVICE, sizeof(KILN_MODEL_REF_SERVICE) - 1}, KILN_MODEL_REF_VERSION));
    if (!found || found->header.size < sizeof(KilnModelRefApi) || !found->generation || !found->resolve || !found->describe) return nullptr;
    g_refs.store(found, std::memory_order_release);
    return found;
}

bool read_bounded(const fs::path& p, size_t max, std::vector<uint8_t>* out) {
    std::error_code ec;
    const auto size = fs::file_size(p, ec);
    if (ec || size > max) return false;
    std::ifstream f(p, std::ios::binary);
    if (!f) return false;
    out->resize(static_cast<size_t>(size));
    f.read(reinterpret_cast<char*>(out->data()), static_cast<std::streamsize>(out->size()));
    return static_cast<bool>(f);
}

std::shared_ptr<const Installed> installed(const KilnApi* api) {
    std::lock_guard read(g_read_mutex);
    Reader reader;
    {
        std::lock_guard lock(g_mutex);
        if (g_installed) return g_installed;
        reader = g_reader;
    }
    auto in = std::make_shared<Installed>();
    g_trust.reset();
    try {
        if (reader) *in = reader();
        if (!in->models.empty()) {
            char kiln[1024], state[1024];
            size_t nk = 0, ns = 0;
            if (api->path(KILN_PATH_KILN, kiln, sizeof kiln, &nk) == KILN_OK && nk < sizeof kiln &&
                api->path(KILN_PATH_STATE, state, sizeof state, &ns) == KILN_OK && ns < sizeof state) {
                const fs::path st = to_path(std::string(state, ns));
                const auto linked = [](const fs::path& p) {
                    const DWORD a = GetFileAttributesW(p.c_str());
                    return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_REPARSE_POINT);
                };
                g_trust = ka::load_cook_trust(to_path(std::string(kiln, nk)), st, true, linked(st) || linked(st / L"cook-receipts"));
            }
        }
    } catch (...) {
        *in = Installed{};
        KV_W("vfx: the mods' files could not be read for their models: a mod's own model draws once a world has learned it");
    }
    std::lock_guard lock(g_mutex);
    g_installed = in;
    return in;
}

// What the installed cooked file of model `g` says at this start. An empty answer: no mod ships it, kiln.assets will not load
// it (a missing file or blob, the cook rule), or its bytes can't be judged. A game model is never seen here: the game has not
// loaded its resources yet.
Answer see(const KilnApi* api, const Installed& in, const kvb::Guid& g) {
    const auto it = in.models.find(g);
    if (it == in.models.end()) return {};
    try {
        const KilnModelRefApi* refs = model_refs(api);
        std::vector<uint8_t> bytes;
        if (!refs || !read_bounded(to_path(it->second.file), kMaxModelBytes, &bytes)) return {};
        std::error_code ec;
        for (const std::string& b : it->second.blobs)
            if (!fs::is_regular_file(to_path(b), ec)) return {};
        {
            std::lock_guard read(g_read_mutex);
            if (g_trust && g_trust->policy == ka::CookedPolicy::Local) {  // "local": only what this PC cooked is loaded
                if (!ka::cooked_trusted(*g_trust, bytes.data(), bytes.size())) return {};
                std::vector<uint8_t> blob;
                for (const std::string& b : it->second.blobs)
                    if (!read_bounded(to_path(b), size_t{256} << 20, &blob) || !ka::cooked_trusted(*g_trust, blob.data(), blob.size())) return {};
            }
        }
        KilnModelDescriptor d{};
        d.size = sizeof d;
        const KilnResult rc = refs->describe(bytes.data(), bytes.size(), &d);
        return seen(rc, d, g);
    } catch (...) {
        return {};
    }
}

constexpr size_t kPerTick = 16;  // resolves per tick: a cache hit is cheap, a miss reads kiln.gamedata and the model's bytes
// With every key answered, the learner only watches for a new resolver generation (a new world session or content applying
// again), and generation() reads kiln.content's status under its store lock: twice a second is enough, not on every step of
// both worlds.
constexpr uint64_t kIdlePollMs = 500;
uint64_t g_last_poll = 0;

bool has_world_ticks(const KilnApi* api) {
    return api->size >= offsetof(KilnApi, subscribe_world_tick) + sizeof api->subscribe_world_tick && api->on_world_thread &&
           api->subscribe_world_tick;
}

// The post tick of the server world (user null) or the client world (user non-null). kiln.gamedata answers on the thread of the
// world kiln.content serves: a joined client's client world, a host's own one of its two. A key the other world's thread asks
// for comes back as Decision::Elsewhere and waits in the queue for the tick that can answer it.
void KILN_CALL learn_tick(const KilnTickInfo*, void* user) {
    const KilnApi* api = g_mp_api.load(std::memory_order_acquire);
    if (!api) return;
    const uint32_t kind = user ? KILN_WORLD_CLIENT : KILN_WORLD_SERVER;
    if (has_world_ticks(api) ? !api->on_world_thread(kind) : (api->on_tick_thread && !api->on_tick_thread())) return;

    const KilnModelRefApi* refs = g_refs.load(std::memory_order_acquire);
    bool poll_gen = false;
    bool flush_only = false;
    {
        std::lock_guard lock(g_mutex);
        if (g_queue.wanted.empty()) return;
        const uint64_t now = GetTickCount64();
        if (g_queue.pending.empty()) {
            if (g_dirty && g_queue.in_flight == 0 && g_write_retry.ready(now)) {
                flush_only = true;
            } else {
                if (g_last_poll != 0 && now - g_last_poll < kIdlePollMs) return;
                g_last_poll = now;
                poll_gen = true;
            }
        } else {
            poll_gen = true;
        }
    }

    // Service lookup and generation() stay outside g_mutex: model_ref takes kiln.content's lock.
    if (!refs && poll_gen) refs = model_refs(api);
    uint64_t gen = 0;
    bool have_gen = false;
    if (refs && poll_gen) {
        gen = refs->generation();
        have_gen = true;
    }

    std::vector<std::string> todo;
    uint64_t take_epoch = 0;
    {
        std::lock_guard lock(g_mutex);
        if (have_gen) todo = g_queue.take(gen, kPerTick, &take_epoch);
        if (todo.empty() && !flush_only) {
            const uint64_t now = GetTickCount64();
            if (!g_dirty || g_queue.in_flight != 0 || !g_write_retry.ready(now)) return;
        }
    }

    // Resolved outside the lock: model_ref takes its own, and a cook asking model_of meanwhile must not wait on it.
    std::vector<std::pair<std::string, Answer>> learned;
    std::vector<std::string> back;
    if (!todo.empty() && refs)
        resolve_batch(todo, [refs](const KilnModelRef* ref, KilnModelDescriptor* d) { return refs->resolve(ref, d); }, &learned, &back);
    // NotYet: tried again at the next resolver generation (a world becoming ready is one)
    std::string text;
    uint64_t write_seq = 0;
    {
        std::lock_guard lock(g_mutex);
        if (!todo.empty()) g_queue.finish(todo.size(), back, take_epoch);
        if (todo.empty() || take_epoch == g_queue.epoch) {
            for (auto& [key, a] : learned) {
                // what the files named is learned with the answer: a later start keeps the answer while they name the same
                const std::optional<kvb::Guid> says = g_installed ? g_installed->named(key) : std::nullopt;
                const auto was = g_learned.find(key);
                const bool moved = said_of(g_learned_said, key) != says;
                a.late = a.known && g_missing.count(a.model) != 0;
                if (was != g_learned.end() && was->second == a && !moved) continue;
                const auto used = g_used.find(key);
                const bool news = used == g_used.end() || !(used->second == a);
                if (news && a.known) KV_I("vfx: model %s learned (%s): its particles draw it from the next start", key.c_str(), kvb::guid_text(a.model).c_str());
                else if (news && used != g_used.end() && used->second.known)
                    KV_W("vfx: model %s: %s: its particles use the fallback sprite from the next start", key.c_str(), a.why.c_str());
                else if (news) KV_W("vfx: model %s: %s: its particles keep the fallback sprite", key.c_str(), a.why.c_str());
                if (says) g_learned_said[key] = *says;
                else g_learned_said.erase(key);
                g_learned[key] = std::move(a);
                g_dirty = true;
                g_write_retry.arm_new_change();
            }
        }
        const uint64_t now = GetTickCount64();
        if (!g_write_retry.ready(now)) return;
        if (!due(g_queue, g_header, &g_dirty)) return;
        try {  // nothing may leave a tick: a throw there removes it (and the lock is ours)
            text = to_json(g_header, bounded(g_learned, g_queue.wanted, g_learned_said), g_learned_said);
            write_seq = g_write_seq.fetch_add(1, std::memory_order_acq_rel) + 1;
        } catch (...) {
            return;  // out of memory: the table of the last start stays
        }
    }
    fs::path file;
    try {
        file = table_file(api);
    } catch (...) {
        return;
    }
    if (!file.empty()) {
        bool ok = false;
        bool skipped = false;
        try {
            std::lock_guard wlock(g_write_mutex);
            if (write_seq <= g_written_seq || write_seq < g_write_seq.load(std::memory_order_acquire)) {
                skipped = true;
            } else {
                ok = write_file(file, text);
                if (ok) g_written_seq = write_seq;
            }
        } catch (...) {
            ok = false;
        }
        if (skipped) return;
        std::lock_guard lock(g_mutex);
        if (ok) {
            g_write_retry.reset();
        } else {
            bool warn = false;
            if (g_write_retry.on_failure(GetTickCount64(), &warn) && write_seq == g_write_seq.load(std::memory_order_acquire)) g_dirty = true;
            if (warn) KV_W("vfx: the learned model table could not be written: model particles keep their models of the last start");
        }
    }
}

// The rows (sigdb/capabilities/vfx.json). Motion is the same module as the particles, so it follows them. A play's own model (a
// per-play binding) is not built: no per-recipient source of a live model is qualified, so it has no API and no row.
constexpr char kRowModels[] = "vfx.model_particles", kRowMotion[] = "vfx.model_particle_motion";

void report(const KilnApi* api, KilnOwner owner, const char* row, bool on, uint32_t reason, const std::string& text) {
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    caps->report(owner, KilnStr{row, std::strlen(row)}, on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE, on ? KILN_CAP_REASON_NONE : reason,
                 KilnStr{text.data(), text.size()});
}

void report_rows(const KilnApi* api, KilnOwner owner) {
    const kvb::ModuleInfo m = kvb::starter_module(kvb::Module::Model);
    const std::string bad = kvb::check_module(m.data, m.size);
    // A dedicated server builds model particles (without models) and relays their plays; each game client draws them.
    const std::string on = api->side() == KILN_SIDE_CLIENT
                               ? "kiln.vfx model particles: a mod's own model draws from the first start; any other one draws a fallback sprite until the start after a world learned it"
                               : "kiln.vfx model particles (0.2.0-dev.33.3): a dedicated server builds them and relays their plays (vfx.relay); each game client draws them";
    const std::string off = "Kiln's model particle module failed its check (" + bad + "): model particles draw nothing this session";
    report(api, owner, kRowModels, bad.empty(), KILN_CAP_REASON_FAULTED, bad.empty() ? on : off);
    report(api, owner, kRowMotion, bad.empty(), KILN_CAP_REASON_FAULTED, bad.empty() ? "kiln.vfx model particles (0.2.0-dev.33.3): spinAxis and orbit" : off);
}

}  // namespace

void load(const KilnApi* api, KilnOwner owner, Reader reader) {
    report_rows(api, owner);
    std::lock_guard lock(g_mutex);
    g_mp_api.store(api, std::memory_order_release);
    g_header = Header{};
    g_carried.clear();
    g_carried_said.clear();
    g_learned.clear();
    g_learned_said.clear();
    g_used.clear();
    g_missing.clear();
    g_reader = std::move(reader);
    g_installed.reset();
    g_queue.reset();
    g_dirty = false;
    g_last_poll = 0;
    g_write_retry.reset();
    if (api->side() != KILN_SIDE_CLIENT) return;  // a dedicated server draws no model: its cook has no model_of, so no table to read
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
        if (ec) why = "it could not be read";
        else if (size > kMaxFileBytes) why = "larger than its limit";
        std::string text;
        if (why.empty()) {
            std::ifstream f(file, std::ios::binary);
            text.resize(static_cast<size_t>(size));
            f.read(text.data(), static_cast<std::streamsize>(size));
            text.resize(static_cast<size_t>(f.gcount()));
            from_json(text, g_header, &g_carried, &why, &g_carried_said);
        }
    } catch (...) {
        g_carried.clear();
        g_carried_said.clear();
        why = "it could not be read";
    }
    if (!why.empty()) KV_I("vfx: the learned model table is not used (%s): model particles use their fallback sprites", why.c_str());
    else if (!g_carried.empty()) KV_D("vfx: %zu learned model(s) carried from the last start", g_carried.size());
    g_learned = g_carried;
    g_learned_said = g_carried_said;
}

kvb::CookOptions::ModelAnswer model_of(const std::string& key, kvb::Guid* model, std::string* why) {
    const KilnApi* api = g_mp_api.load(std::memory_order_acquire);
    std::optional<Answer> at_start;  // this start's answer: worked out once a key and kept (a later cook asks again)
    std::optional<Answer> carried;
    std::optional<kvb::Guid> said;
    {
        std::lock_guard lock(g_mutex);
        if (const auto it = g_used.find(key); it != g_used.end()) at_start = it->second;
        if (const auto it = g_carried.find(key); it != g_carried.end()) carried = it->second;
        said = said_of(g_carried_said, key);
    }
    if (!at_start && api) {
        // Outside the lock: the first key reads the mods' files, and a model's cooked bytes are read from disk.
        const auto in = installed(api);
        at_start = start_answer(carried ? &*carried : nullptr, said, in->named(key),
                                [&](const kvb::Guid& g) { return see(api, *in, g); });
        if (at_start->known && !(carried && *carried == *at_start))
            KV_I("vfx: model %s: taken from its mod's files (%s): its particles draw it now", key.c_str(), kvb::guid_text(at_start->model).c_str());
        else if (const auto says = in->named(key); says && !at_start->known && at_start->why.empty())
            KV_D("vfx: model %s: its mod's files name %s, which can't be looked at here (not shipped, not loadable or not read by this build's layout)",
                 key.c_str(), kvb::guid_text(*says).c_str());
        std::lock_guard lock(g_mutex);
        g_used[key] = *at_start;
    }
    std::lock_guard lock(g_mutex);
    return ask_start(g_queue, key, at_start.value_or(Answer{}), model, why);
}

void start(const KilnApi* api, KilnOwner owner) {
    std::lock_guard lock(g_mutex);
    g_mp_api.store(api, std::memory_order_release);
    if (g_queue.wanted.empty()) return;  // no model particle: nothing to learn (a later cook_code that names one calls start again)
    // The server world's tick (a host) and the client world's (a host, and a joined client, which never steps a server world).
    if (!g_tick && api->subscribe_tick(owner, KILN_TICK_POST, &learn_tick, nullptr, &g_tick) != KILN_OK) g_tick = 0;
    static int client_world = 0;  // a non-null user: learn_tick's client-world tick
    if (!g_client_tick && has_world_ticks(api) &&
        api->subscribe_world_tick(owner, KILN_WORLD_CLIENT, KILN_TICK_POST, &learn_tick, &client_world, &g_client_tick) != KILN_OK)
        g_client_tick = 0;
    static bool warned = false;
    if (!g_tick && !g_client_tick && !warned) {
        warned = true;
        KV_W("vfx: model particles can't learn their models this session (no tick): they draw what the last start learned");
    }
}

std::set<kvb::Guid> gone(const std::set<kvb::Guid>& missing) {
    std::lock_guard lock(g_mutex);
    g_missing = missing;
    return gone(&g_used, missing);
}

void forget() {
    unserved();
    std::lock_guard lock(g_mutex);
    g_queue.reset();
    g_learned = g_carried;
    g_learned_said = g_carried_said;
    g_used.clear();
    g_missing.clear();
    g_installed.reset();
    g_dirty = false;
    g_last_poll = 0;
    g_write_retry.reset();
}

}  // namespace kvx::mp
