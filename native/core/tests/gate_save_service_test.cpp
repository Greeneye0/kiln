// SPDX-License-Identifier: MIT
// Host test of kiln.internal.gate.records v1 (src/services/gate_save_service.cpp, gate_save_abi.h; G1b): the C table
// Kiln.Saves gets through kiln.saves' gate_records_table. Kiln.Saves' callbacks answer the engine through it; a staging
// larger than the caller's buffer is asked again (STAGE_AGAIN) without staging twice; without the Gate core every loaded
// bundle is written back unchanged; malformed arguments are refused. The log and the service registrar are stubs.
// Run by test-gate-save.sh (ASan/UBSan).
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <optional>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"
#include "../src/services/gate_save.cpp"
#include "../src/services/gate_save_service.cpp"

namespace kiln {
namespace log {
std::vector<std::string> g_lines;
void writef(int, const char*, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_lines.push_back(buf);
}
}  // namespace log
namespace svc {
Registrar::Registrar(Service*) {}
}  // namespace svc
// the Gate core's seams (gate_host.h), absent: no core here (table() null), so the service keeps the null core or a test's
namespace gate {
const KilnGateApi* table() { return nullptr; }
int g_session_ends = 0;
void session_ending(uint32_t world_kind) { g_session_ends += world_kind == KILN_WORLD_SERVER; }
void for_each_record(uint32_t, bool, const std::function<void(const Record&)>&) {}
KilnResult persist_key(uint32_t, const KilnGateKey&, std::string*) { return KILN_ERR_UNAVAILABLE; }
KilnResult match_key(uint32_t, std::string_view, KilnGateKey*) { return KILN_ERR_UNAVAILABLE; }
int32_t key_alive(uint32_t, const KilnGateKey&) { return 0; }
uint32_t field_by_name(std::string_view, std::string_view) { return 0; }
uint32_t field_by_lock_id(std::string_view, uint32_t) { return 0; }
uint32_t field_flags(uint32_t) { return 0; }
ModState mod_state(std::string_view) { return ModState::Absent; }
std::optional<ModState> hosted_state(std::string_view) { return std::nullopt; }  // G5b
KilnResult restore(const Record&, std::string*) { return KILN_ERR_UNAVAILABLE; }
KilnResult remove_absent(const Record&) { return KILN_ERR_UNAVAILABLE; }
void report_unmatched(std::string_view, std::string_view, std::string_view, std::string_view) {}
AwayFn g_away = nullptr;  // review of G8p
void set_away(AwayFn fn) { g_away = fn; }
RecordKeyFn g_record_keys = nullptr;
void set_record_keys(RecordKeyFn fn) { g_record_keys = fn; }
std::vector<std::pair<KilnGateKey, KilnGateKey>> g_rekeys;
KilnResult rekey(uint32_t w, const KilnGateKey& from, const KilnGateKey& to) {
    if (w != KILN_WORLD_SERVER) return KILN_ERR_INVALID_ARGUMENT;
    g_rekeys.emplace_back(from, to);
    return KILN_OK;
}
}  // namespace gate
}  // namespace kiln

namespace {
using json = nlohmann::json;
using namespace kiln::gate_save;
int g_fail = 0, g_pass = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    ok ? ++g_pass : ++g_fail;
}

struct MiniCore final : Core {
    std::vector<LiveRecord> live;
    int adopted = 0;
    std::vector<std::string> registries() override { return {"worldState", "petState"}; }
    bool fields(const std::string& r, FieldTable& t) override {
        if (r == "worldState") {
            t.registry = r;
            t.schema = "0.1.0";
            t.fields = {{2, "timeScale", 2}};
            return true;
        }
        if (r == "petState") {
            t.registry = r;
            t.schema = "0.1.0";
            t.fields = {{11, "taming.heldRefunds", 6, true}};
            return true;
        }
        return false;
    }
    void records(const std::string& r, std::vector<LiveRecord>& out) override {
        if (r == "worldState") out = live;
        else out.clear();
    }
    OwnerState owner_state(const std::string&) override { return OwnerState::Unknown; }
    Applied adopt(const std::string&, const Record&, const Key&, std::string&) override {
        ++adopted;
        return Applied::Adopted;
    }
    Applied remove(const std::string&, const Record&, const Key&, std::string&, std::string&) override { return Applied::Kept; }
};

int g_persist = 0, g_match = 0;
KilnResult KILN_CALL c_persist(void*, KilnStr, const KilnGateKey* live, char* buf, size_t cap, size_t* len) {
    ++g_persist;
    if (live->kind != KILN_GATE_KEY_WORLD) return KILN_ERR_NOT_FOUND;
    *len = 5;
    if (cap < 5) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, "world", 5);
    return KILN_OK;
}
uint32_t KILN_CALL c_match(void*, KilnStr, KilnStr key, KilnGateKey* live) {
    ++g_match;
    if (std::string(key.ptr, key.len) == "i:5f1c09aa31d2e0b4") {
        *live = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ITEM, 9500, (2ull << 60) | 3};
        return KILN_GATE_RECORDS_MATCHED;
    }
    if (std::string(key.ptr, key.len) == "i:00000000000000aa") return KILN_GATE_RECORDS_AWAY;
    if (std::string(key.ptr, key.len).rfind("pet:", 0) == 0) {
        live->kind = KILN_GATE_KEY_PET;
        live->a = 1;
        return KILN_GATE_RECORDS_MATCHED;
    }
    if (std::string(key.ptr, key.len) != "world") return KILN_GATE_RECORDS_UNMATCHED;
    live->kind = KILN_GATE_KEY_WORLD;
    return KILN_GATE_RECORDS_MATCHED;
}
int32_t KILN_CALL c_away(void*, KilnStr registry, const KilnGateKey* key) {
    return std::string(registry.ptr, registry.len) == "itemState" && key->a == 9120 ? KILN_GATE_KEY_AWAY : KILN_GATE_KEY_GONE;
}
uint32_t KILN_CALL c_owner(void*, KilnStr mod) {
    return std::string(mod.ptr, mod.len) == "my-mod" ? KILN_GATE_RECORDS_OWNER_LOADED : KILN_GATE_RECORDS_OWNER_UNKNOWN;
}

std::string pairs(const std::vector<std::pair<std::string, std::string>>& v) {
    json a = json::array();
    for (const auto& [s, t] : v) a.push_back(json::array({s, t}));
    return a.dump();
}
KilnStr S(const std::string& s) { return KilnStr{s.data(), s.size()}; }
}  // namespace

int main() {
    const KilnGateRecordsApi* t = table();
    check(t->header.version == KILN_GATE_RECORDS_VERSION && t->layout_size == sizeof(KilnGateRecordsApi) &&
              t->header.size == sizeof(KilnGateRecordsApi),
          "table: kiln.internal.gate.records v1 with its layout size");
    KilnGateRecordsHost bad{};
    bad.size = 8;
    check(t->set_host(&bad) == KILN_ERR_INVALID_ARGUMENT, "set_host: a short host is refused");
    KilnGateRecordsHost old{offsetof(KilnGateRecordsHost, key_away), 0, nullptr, &c_persist, &c_match, &c_owner, &c_away};
    check(t->set_host(&old) == KILN_OK && !kiln::gate::g_away, "set_host: a host from before key_away is taken, without it");
    KilnGateRecordsHost host{sizeof(KilnGateRecordsHost), 0, nullptr, &c_persist, &c_match, &c_owner, &c_away};
    check(t->set_host(&host) == KILN_OK, "set_host: Kiln.Saves' callbacks are taken");
    const KilnGateKey sword{sizeof(KilnGateKey), KILN_GATE_KEY_ITEM, 9120, (2ull << 60) | 7}, axe{sizeof(KilnGateKey), KILN_GATE_KEY_ITEM, 9121, 1};
    check(kiln::gate::g_away && kiln::gate::g_away("itemState", sword) == KILN_GATE_KEY_AWAY &&
              kiln::gate::g_away("itemState", axe) == KILN_GATE_KEY_GONE,
          "set_host: the core asks Kiln.Saves about item keys their binder says name nothing now (key_away)");
    const KilnGateKey back{sizeof(KilnGateKey), KILN_GATE_KEY_ITEM, 9500, (2ull << 60) | 3};
    check(t->rekey && t->rekey(&sword, &back) == KILN_OK && kiln::gate::g_rekeys.size() == 1 && kiln::gate::g_rekeys[0].second.a == 9500 &&
              t->rekey(nullptr, &back) == KILN_ERR_INVALID_ARGUMENT,
          "rekey: an item back as another entity reaches the core's server world");
    KilnGateKey rk{};
    std::string why;
    check(kiln::gate::g_record_keys && kiln::gate::g_record_keys("itemState", "i:5f1c09aa31d2e0b4", &rk, &why) && rk.a == 9500 &&
              !kiln::gate::g_record_keys("itemState", "i:00000000000000aa", &rk, &why) && why.rfind("gate:stale_key", 0) == 0,
          "set_host: an item by its record resolves through Kiln.Saves' match (a waiting one: stale_key)");
    check(t->session_end && t->session_end() == KILN_OK && kiln::gate::g_session_ends == 1,
          "session_end: a server stop reaches the core's server world (before the mods unload)");

    // without the Gate core: every loaded bundle comes back unchanged
    Bundle b;
    b.registry = "worldState";
    Record r;
    r.key = "world";
    r.field = 2;
    r.name = "timeScale";
    r.owner = "my-mod";
    r.kind = Kind::Hold;
    r.hold = kHoldPin;
    r.lo.type = kCvFloat;
    r.lo.f = 4;
    b.records.push_back(r);
    const std::string text = encode(b);
    const std::string loaded = pairs({{"worldState", text}, {"creatureState", "{\"format\":9}"}});
    check(t->load(S(loaded), 3011) == KILN_OK, "load (no core): taken");
    size_t len = 0;
    check(t->stage(3012, 0, nullptr, 0, &len) == KILN_ERR_BUFFER_TOO_SMALL && len > 0, "stage: a buffer too small says how much");
    std::string buf(len, '\0');
    const int persists = g_persist;
    check(t->stage(3012, KILN_GATE_RECORDS_STAGE_AGAIN, buf.data(), buf.size(), &len) == KILN_OK && g_persist == persists,
          "stage: STAGE_AGAIN returns the last staging without staging again");
    const json staged = json::parse(buf.substr(0, len));
    bool ws = false, cs = false;
    for (const auto& p : staged) {
        const Bundle back = decode(p[1].get<std::string>()).bundle;
        ws |= p[0] == "worldState" && back.records.size() == 1 && back.records[0].parked == "unknown_registry";
        cs |= p[0] == "creatureState" && p[1] == "{\"format\":9}";
    }
    check(ws && cs, "no core: the records ride along parked, a newer bundle unchanged (nothing lost on a build without the Gate)");

    // with a core: the callbacks decide
    MiniCore core;
    set_core(&core);
    check(t->load(S(pairs({{"worldState", text}})), 3011) == KILN_OK && core.adopted == 1 && g_match > 0,
          "load: Kiln.Saves matched the key and the loaded mod's hold was re-armed");
    LiveRecord lr;
    lr.field = 2;
    lr.name = "timeScale";
    lr.key = Key{KILN_GATE_KEY_WORLD, 0, 0};
    lr.owner = "my-mod";
    lr.kind = Kind::Hold;
    lr.hold = kHoldPin;
    lr.lo = r.lo;
    core.live = {lr};
    std::string out(64 * 1024, '\0');
    check(t->stage(3013, 0, out.data(), out.size(), &len) == KILN_OK && g_persist > persists, "stage: Kiln.Saves persisted the key");
    const json s2 = json::parse(out.substr(0, len));
    check(s2.size() == 1 && s2[0][0] == "worldState" && decode(s2[0][1].get<std::string>()).bundle.records[0].key == "world" &&
              decode(s2[0][1].get<std::string>()).bundle.schema == "0.1.0",
          "stage: the live hold is in the bundle with Kiln.Saves' key and the schema version");
    check(t->report_json(out.data(), out.size(), &len) == KILN_OK && json::parse(out.substr(0, len))["adopted"].size() == 1,
          "report_json: what the load did");
    check(t->load(S("{\"not\":\"a list\"}"), 1) == KILN_ERR_INVALID_ARGUMENT && t->load(S("[[1,2]]"), 1) == KILN_ERR_INVALID_ARGUMENT,
          "load: malformed bundle lists are refused");
    check(t->pump() == KILN_OK && t->close() == KILN_OK, "pump and close");

    // one plain log line at load naming the missing mod(s) whose saved values wait (not one per record)
    {
        Bundle p;
        p.registry = "petState";
        Record r1, r2, r3;
        r1.key = "pet:1", r1.field = 11, r1.name = "taming.heldRefunds", r1.owner = "hold-taming", r1.kind = Kind::Once,
        r1.removal = kRemovalKeep, r1.base.list = "[]", r1.last.list = R"([{"item":"0x1"}])";
        r2 = r1, r2.key = "pet:2";
        p.records = {r1, r2};
        kiln::log::g_lines.clear();
        check(t->load(S(pairs({{"petState", encode(p)}})), 3020) == KILN_OK, "log: load with 2 waiting records of 1 missing mod");
        int hits = 0;
        for (const std::string& line : kiln::log::g_lines)
            hits += line == "gate: mod hold-taming is not installed; its saved values wait for it";
        check(hits == 1, "log: exactly one plain line for 1 missing mod with 2 waiting records");
        check(t->pump() == KILN_OK && t->pump() == KILN_OK, "log: pumps after load");
        int after_pumps = 0;
        for (const std::string& line : kiln::log::g_lines)
            after_pumps += line.find("wait for") != std::string::npos;
        check(after_pumps == 1, "log: pumps do not repeat the missing-mod line");

        r3 = r1, r3.key = "pet:3", r3.owner = "alpha-tame";
        p.records = {r1, r2, r3};
        kiln::log::g_lines.clear();
        check(t->load(S(pairs({{"petState", encode(p)}})), 3021) == KILN_OK, "log: load with 2 missing mods");
        int multi = 0;
        for (const std::string& line : kiln::log::g_lines)
            multi += line == "gate: mods alpha-tame, hold-taming are not installed; their saved values wait for them";
        check(multi == 1, "log: exactly one plain line naming both missing mods");
        check(t->close() == KILN_OK, "log: close");
    }

    check(t->stage(1, 0, nullptr, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT, "stage: no length pointer is refused");
    set_core(nullptr);
    t->set_host(nullptr);
    check(!kiln::gate::g_away && !kiln::gate::g_record_keys, "set_host(null): the core asks no one any more");
    std::printf("gate_save_service_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail == 0 ? 0 : 1;
}
