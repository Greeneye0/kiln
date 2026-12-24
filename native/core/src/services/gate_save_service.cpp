// SPDX-License-Identifier: MIT
// kiln.internal.gate.records v1 (gate_save_abi.h): the Gate's saved records for Kiln.Saves, around gate_save.h's engine.
// gate: exempt kiln record (Kiln's own save records; no game memory)
#include "gate_save_service.h"

#include <algorithm>
#include <chrono>
#include <cstddef>
#include <cstring>
#include <memory>
#include <mutex>
#include <set>
#include <string>

#include "../log.h"
#include "gate_save_core.h"
#include "kiln_version.h"
#include "nlohmann/json.hpp"
#include "service.h"

namespace kiln::gate_save {
namespace {
using json = nlohmann::json;

// No Gate core on this build (or not attached yet): no registry, so every saved record is parked and written back.
struct NullCore final : Core {
    std::vector<std::string> registries() override { return {}; }
    bool fields(const std::string&, FieldTable&) override { return false; }
    void records(const std::string&, std::vector<LiveRecord>&) override {}
    OwnerState owner_state(const std::string&) override { return OwnerState::Unknown; }
    Applied adopt(const std::string&, const Record&, const Key&, std::string& reason) override {
        reason = "gate:unavailable: no Gate core on this build";
        return Applied::Refused;
    }
    Applied remove(const std::string&, const Record&, const Key&, std::string&, std::string& reason) override {
        reason = "gate:unavailable: no Gate core on this build";
        return Applied::Refused;
    }
};

KilnStr str(const std::string& s) { return KilnStr{s.data(), s.size()}; }

// Kiln.Saves' callbacks behind the Host interface.
struct CHost final : Host {
    KilnGateRecordsHost h{};
    bool set = false;
    bool persist(const std::string& registry, const Key& live, std::string& text) override {
        if (!set || !h.persist) return false;
        const KilnGateKey k{sizeof(KilnGateKey), live.kind, live.a, live.b};
        std::string buf(512, '\0');
        size_t len = 0;
        KilnResult rc = h.persist(h.user, str(registry), &k, buf.data(), buf.size(), &len);
        if (rc == KILN_ERR_BUFFER_TOO_SMALL && len > buf.size() && len <= 64 * 1024) {
            buf.resize(len);
            rc = h.persist(h.user, str(registry), &k, buf.data(), buf.size(), &len);
        }
        if (rc != KILN_OK || len > buf.size() || len == 0) return false;
        text.assign(buf.data(), len);
        return true;
    }
    Match match(const std::string& registry, const std::string& text, Key& live, std::string&) override {
        if (!set || !h.match) return Match::NoMatcher;
        KilnGateKey k{sizeof(KilnGateKey), 0, 0, 0};
        const uint32_t m = h.match(h.user, str(registry), str(text), &k);
        if (m < KILN_GATE_RECORDS_MATCHED || m > KILN_GATE_RECORDS_NO_MATCHER) return Match::NoMatcher;
        live = Key{k.kind, k.a, k.b};
        return static_cast<Match>(m);
    }
    OwnerState owner_state(const std::string& mod) override {
        if (!set || !h.owner_state) return OwnerState::Unknown;
        const uint32_t s = h.owner_state(h.user, str(mod));
        return s <= KILN_GATE_RECORDS_OWNER_ABSENT ? static_cast<OwnerState>(s) : OwnerState::Unknown;
    }
};

std::mutex g_mutex;
NullCore g_null;
Core* g_core = &g_null;
CHost g_host;
std::unique_ptr<Engine> g_engine;
std::string g_last_stage;
bool g_staged = false;
std::set<std::string> g_logged_missing;

void log_missing_owners(const Engine& e) {
    std::vector<std::string> fresh;
    for (const std::string& mod : e.missing_owners())
        if (g_logged_missing.insert(mod).second) fresh.push_back(mod);
    if (fresh.empty()) return;
    std::string mods;
    for (size_t i = 0; i < fresh.size(); ++i) {
        if (i) mods += ", ";
        mods += fresh[i];
    }
    if (fresh.size() == 1) KLOG_I("gate: mod %s is not installed; its saved values wait for it", mods.c_str());
    else KLOG_I("gate: mods %s are not installed; their saved values wait for them", mods.c_str());
}

// The Gate core's adapter, once the core runs (its service is up before any load): attached at the first use, while no
// load has happened, so nothing loaded under the null core is dropped.
Engine& engine() {
    if (!g_engine && g_core == &g_null && gate::table()) {
        static HostCore core;
        g_core = &core;
    }
    if (!g_engine) {
        g_engine = std::make_unique<Engine>(*g_core, g_host);
        g_engine->set_kiln(KILN_VERSION);
    }
    return *g_engine;
}

uint64_t now_ms() {
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}

KilnResult copy_out(const std::string& s, char* buf, size_t cap, size_t* len) {
    if (!len) return KILN_ERR_INVALID_ARGUMENT;
    *len = s.size();
    if (!buf || cap < s.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    if (!s.empty()) std::memcpy(buf, s.data(), s.size());
    return KILN_OK;
}

// review of G8p: the Gate core asks Kiln.Saves about an item key its binder says names nothing now (gate_host.h set_away).
// Inside the core's own calls (this table's pump and stage among them, which hold g_mutex): no lock here; the host is set
// once at Kiln.Saves' start, on the same thread
int32_t away(std::string_view registry, const KilnGateKey& key) {
    if (!g_host.set || !g_host.h.key_away) return KILN_GATE_KEY_GONE;
    return g_host.h.key_away(g_host.h.user, KilnStr{registry.data(), registry.size()}, &key) == KILN_GATE_KEY_AWAY ? KILN_GATE_KEY_AWAY
                                                                                                                : KILN_GATE_KEY_GONE;
}

// ... and resolves an item named by its saved record (i:<record id>, GateKey.ItemRecord) through Kiln.Saves' match: the live
// key of the item that carries the record now (gate_host.h set_record_keys; the same rules: no lock, the world's thread)
bool record_key(std::string_view registry, std::string_view text, KilnGateKey* out, std::string* why) {
    if (!g_host.set || !g_host.h.match) {
        *why = "gate:no_key: Kiln.Saves is not here to look up the record " + std::string(text);
        return false;
    }
    KilnGateKey k{sizeof(KilnGateKey), 0, 0, 0};
    const uint32_t m = g_host.h.match(g_host.h.user, KilnStr{registry.data(), registry.size()}, KilnStr{text.data(), text.size()}, &k);
    if (m == KILN_GATE_RECORDS_MATCHED && k.kind == KILN_GATE_KEY_ITEM) {
        *out = KilnGateKey{sizeof(KilnGateKey), k.kind, k.a, k.b};
        return true;
    }
    const std::string t(text);
    switch (m) {
        case KILN_GATE_RECORDS_WAITING:
        case KILN_GATE_RECORDS_AWAY:
            *why = "gate:stale_key: the item of " + t + " is not here now (its player is not in game, or it was not found again yet)";
            break;
        case KILN_GATE_RECORDS_AMBIGUOUS:
            *why = "gate:no_key: the record " + t + " was set aside: which item it is was not certain";
            break;
        default:
            *why = "gate:no_key: no item carries the record " + t;
            break;
    }
    return false;
}

KilnResult KILN_CALL t_set_host(const KilnGateRecordsHost* host) {
    std::lock_guard lock(g_mutex);
    if (host && host->size < offsetof(KilnGateRecordsHost, key_away)) return KILN_ERR_INVALID_ARGUMENT;
    g_host.set = host != nullptr;
    g_host.h = KilnGateRecordsHost{};
    if (host) std::memcpy(&g_host.h, host, std::min<size_t>(host->size, sizeof(KilnGateRecordsHost)));
    gate::set_away(g_host.set && g_host.h.key_away ? &away : nullptr);
    gate::set_record_keys(g_host.set && g_host.h.match ? &record_key : nullptr);
    return KILN_OK;
}

KilnResult KILN_CALL t_load(KilnStr bundles, uint32_t revision) {
    std::lock_guard lock(g_mutex);
    const json j = json::parse(std::string_view(bundles.ptr ? bundles.ptr : "", bundles.ptr ? bundles.len : 0), nullptr, false);
    if (j.is_discarded() || !j.is_array()) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<std::pair<std::string, std::string>> list;
    for (const json& p : j) {
        if (!p.is_array() || p.size() != 2 || !p[0].is_string() || !p[1].is_string()) return KILN_ERR_INVALID_ARGUMENT;
        list.emplace_back(p[0].get<std::string>(), p[1].get<std::string>());
    }
    Engine& e = engine();
    g_logged_missing.clear();
    e.load(list, revision, now_ms());
    g_staged = false;
    size_t adopted = 0, parked = 0, removed = 0;
    for (const ReportRow& r : e.rows()) {
        if (r.what == "adopted") ++adopted;
        else if (r.what == "parked") ++parked;
        else if (r.key.size()) ++removed;
    }
    if (!list.empty() || e.carried())
        KLOG_I("gate: saved records of generation %u: %zu bundle(s), %zu re-armed or restored, %zu waiting or parked, %zu removed "
               "(their mods are not installed)",
               revision, list.size(), adopted, e.carried(), removed);
    log_missing_owners(e);
    (void)parked;
    return KILN_OK;
}

KilnResult KILN_CALL t_stage(uint32_t revision, uint32_t flags, char* buf, size_t cap, size_t* len) {
    std::lock_guard lock(g_mutex);
    if (!len) return KILN_ERR_INVALID_ARGUMENT;
    if (!(flags & KILN_GATE_RECORDS_STAGE_AGAIN) || !g_staged) {
        json out = json::array();
        Engine& e = engine();
        for (auto& [scope, text] : e.stage(revision, now_ms())) out.push_back(json::array({scope, text}));
        log_missing_owners(e);
        g_last_stage = out.dump();
        g_staged = true;
    }
    return copy_out(g_last_stage, buf, cap, len);
}

KilnResult KILN_CALL t_pump() {
    std::lock_guard lock(g_mutex);
    Engine& e = engine();
    e.pump(now_ms());
    log_missing_owners(e);
    return KILN_OK;
}

KilnResult KILN_CALL t_close() {
    std::lock_guard lock(g_mutex);
    engine().close();
    g_logged_missing.clear();
    g_staged = false;
    g_last_stage.clear();
    return KILN_OK;
}

KilnResult KILN_CALL t_report(char* buf, size_t cap, size_t* len) {
    std::lock_guard lock(g_mutex);
    return copy_out(engine().report_json(), buf, cap, len);
}

KilnResult KILN_CALL t_session_end() {
    std::lock_guard lock(g_mutex);
    gate::session_ending(KILN_WORLD_SERVER);
    return KILN_OK;
}

KilnResult KILN_CALL t_rekey(const KilnGateKey* from, const KilnGateKey* to) {
    if (!from || !to) return KILN_ERR_INVALID_ARGUMENT;
    return gate::rekey(KILN_WORLD_SERVER, *from, *to);  // queued: no lock of this table
}

const KilnGateRecordsApi kTable = {{sizeof(KilnGateRecordsApi), KILN_GATE_RECORDS_VERSION},
                                sizeof(KilnGateRecordsApi),
                                0,
                                &t_set_host,
                                &t_load,
                                &t_stage,
                                &t_pump,
                                &t_close,
                                &t_report,
                                &t_session_end,
                                &t_rekey};
}  // namespace

void set_core(Core* core) {
    std::lock_guard lock(g_mutex);
    g_core = core ? core : &g_null;
    g_engine.reset();
    g_logged_missing.clear();
    g_staged = false;
}

const KilnGateRecordsApi* table() { return &kTable; }

}  // namespace kiln::gate_save

// In-core, Kiln-internal: kiln-saves.dll resolves it through the services' KilnApi (api.cpp's kiln.internal. rule).
KILN_SERVICE(gate_save, KILN_GATE_RECORDS_SERVICE, KILN_GATE_RECORDS_VERSION, &kiln::gate_save::kTable, nullptr);
