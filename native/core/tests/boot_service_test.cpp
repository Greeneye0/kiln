// SPDX-License-Identifier: MIT
// Host tests of kiln.boot (src/services/boot_service.cpp, abi/services/kiln_boot.h): the deferred-mode decision from
// the mods' manifests, staging, and the commit protocol with seven fake collectors (BOOT-PREPARE-ATOMIC with a failure
// injected at each collector, the per-mod drop of coordinator ruling 7, contract breaks, warnings), the hold path
// through a fake OS-exit adapter (never the test runner's own exit), the buffer rules, and the offline game-data view
// (read_resource, boot_gamedata.h) over snapshots the test writes itself.
// Run by test-boot-service.sh (ASan/UBSan): test-boot-service.sh [scratch dir]. Prints one line per case and
// "BOOT SERVICE TESTS <n> PASS <m> FAIL"; exits 1 when anything failed.
#include "kiln_mod_files.hpp"
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <map>
#include <stdexcept>
#include <string>
#include <vector>

#include <windows.h>  // tests/stubs/windows.h
struct EXCEPTION_POINTERS;
#ifndef _WIN32
#define __try try
#define __except(x) catch (...)
#endif
[[noreturn]] inline void ExitProcess(unsigned int) { std::abort(); }  // the adapter is replaced before any call
inline void* GetCurrentProcess() { return nullptr; }
inline int TerminateProcess(void*, unsigned int) { std::abort(); }  // the late adapter is replaced too

#include "../src/services/service.cpp"
#include "../src/services/boot_service.cpp"

// Exercise the resource-patch document validator too; unused game paths are discarded by the host linker.
#ifndef _WIN32
#define __fastcall
#endif
#include "../../services/content/gamedata_bootpatch.cpp"

namespace fs = std::filesystem;
using nlohmann::json;

// ---- stubs ----
namespace {
std::vector<std::string> t_log;
std::map<KilnOwner, std::string> t_owners;
std::set<KilnOwner> t_host_owners;
std::vector<KilnOwner> t_revoked;
KilnOwner t_next_owner = 100;
kiln::Config t_config;
kiln::ImageInfo t_image;
kiln::Paths t_paths;
uintptr_t t_worlds[KILN_WORLD_KINDS]{};
uint32_t t_sessions[KILN_WORLD_KINDS]{};  // tick::session's worlds per kind since boot
kiln::profile::State t_profile;
uint32_t t_dropins = 1u << KILN_PROFILE_KIND_KILN;

// The capability registry, reduced: per name the reports of each owner, the worst shown (kiln_caps.h).
std::map<std::string, std::map<KilnOwner, KilnCapRow>> t_caps;
std::map<std::string, std::string> t_texts;  // storage for the shown row's text
KilnResult KILN_CALL fake_report(KilnOwner owner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) {
    static std::map<std::string, std::string> keep;
    const std::string n(name.ptr, name.len), key = n + "#" + std::to_string(owner);
    keep[key] = std::string(text.ptr ? text.ptr : "", text.len);
    KilnCapRow row{};
    row.size = sizeof row;
    row.state = state;
    row.reason = reason;
    row.text = KilnStr{keep[key].data(), keep[key].size()};
    t_caps[n][owner] = row;
    return KILN_OK;
}
KilnResult KILN_CALL fake_find(KilnStr name, KilnCapRow* out) {
    const auto it = t_caps.find(std::string(name.ptr, name.len));
    if (it == t_caps.end() || it->second.empty()) return KILN_ERR_NOT_FOUND;
    const KilnCapRow* w = nullptr;
    auto rank = [](uint32_t s) { return s == KILN_CAP_UNAVAILABLE ? 0 : s == KILN_CAP_PENDING ? 1 : 2; };
    for (const auto& [o, r] : it->second)
        if (!w || rank(r.state) < rank(w->state)) w = &r;
    *out = *w;
    return KILN_OK;
}
KilnCapsApi t_caps_table = [] {
    KilnCapsApi t{};
    t.header = {sizeof(KilnCapsApi), 1};
    t.report = &fake_report;
    t.find = &fake_find;
    return t;
}();
const KilnCapRow* shown(const std::string& name) {
    static KilnCapRow r;
    r.size = sizeof r;
    return fake_find(KilnStr{name.data(), name.size()}, &r) == KILN_OK ? &r : nullptr;
}
}  // namespace

namespace kiln {
const Config& config() { return t_config; }
const ImageInfo& image() { return t_image; }
const Paths& paths() { return t_paths; }
double now_ms() { return 0; }
std::string to_utf8(std::wstring_view w) { return std::string(w.begin(), w.end()); }
std::wstring to_wide(std::string_view s) { return std::wstring(s.begin(), s.end()); }
bool read_file(const std::filesystem::path& file, std::string* out) {
    std::ifstream in(file, std::ios::binary);
    if (!in) return false;
    out->assign(std::istreambuf_iterator<char>(in), {});
    return true;
}
std::string jsonc_to_json(std::string_view text) { return std::string(text); }  // the fixtures are plain JSON
namespace log {
void writef(int, const char*, const char* fmt, ...) {
    char b[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    t_log.emplace_back(b);
}
}  // namespace log
namespace reg {
KilnOwner owner_create(std::string_view id) {
    t_owners[t_next_owner] = std::string(id);
    return t_next_owner++;
}
void owner_revoke(KilnOwner owner) {
    t_owners.erase(owner);
    t_host_owners.erase(owner);
    t_revoked.push_back(owner);
}
bool owner_managed_host(KilnOwner owner) { return t_host_owners.contains(owner); }
std::string owner_name(KilnOwner owner) {
    const auto it = t_owners.find(owner);
    return it == t_owners.end() ? "(revoked)" : it->second;
}
}  // namespace reg
namespace worldinfo {
uintptr_t world(uint32_t kind) { return kind < KILN_WORLD_KINDS ? t_worlds[kind] : 0; }
}
namespace tick {
KilnResult session(KilnSessionInfo* out) {
    for (uint32_t k = 0; k < KILN_WORLD_KINDS; ++k) out->sessions[k] = t_sessions[k];
    return KILN_OK;
}
}
namespace profile {
const State& state() { return t_profile; }
bool dropins(uint32_t kind) { return (t_dropins & (1u << kind)) != 0; }
}  // namespace profile
namespace crash {
int filter(EXCEPTION_POINTERS*, Capture*, unsigned long*) { return 1; }
void report(const Capture&, const char*, const void*) {}
}  // namespace crash
namespace caps {
const KilnCapsApi* table() { return &t_caps_table; }
}  // namespace caps
}  // namespace kiln

// ---- the checks ----
namespace {
int t_pass = 0, t_fail = 0;
std::string t_case;
#define CHECK(x) check((x), #x, __LINE__)
void check(bool ok, const char* what, int line) {
    if (ok) {
        ++t_pass;
        return;
    }
    ++t_fail;
    std::printf("FAIL %s: %s (line %d)\n", t_case.c_str(), what, line);
}

const KilnBootApiV1& B = kiln::boot_svc::kTable;
KilnStr ks(const std::string& s) { return KilnStr{s.data(), s.size()}; }

// The OS-exit adapter: records the code and returns (production never returns from ExitProcess).
std::vector<uint32_t> t_exits;
void fake_exit(uint32_t code) { t_exits.push_back(code); }
std::vector<uint32_t> t_late_exits;  // the stop after the entry point ends the process another way (no detach code)
void fake_exit_late(uint32_t code) { t_late_exits.push_back(code); }
std::vector<std::string> t_held;  // write_state's last lines
void fake_write_state(void*, const std::string& last) { t_held.push_back(last); }
std::vector<std::string> t_events;  // "prepare:<c>", "destroy:<c>:<round>", the stop's steps
std::vector<std::string> t_stops;  // the stop writer's (last line, why), and the order of the stop's steps
void fake_stop_state(void*, const std::string& last, const std::string& why, uint32_t) {
    t_stops.push_back(last + " | " + why);
    t_events.push_back("stop-state");
}
void KILN_CALL fake_before_exit(void* user) {
    ++*static_cast<int*>(user);
    t_events.push_back("before-exit");
}

// ---- seven fake collectors ----
enum class Do { Ok, Refuse, RefuseNobody, Error, OkNoPlan, Throw, Warn, OkWithError, StopStart };
struct Fake {
    int index = 0;
    Do act = Do::Ok;
    int act_round = 0;     // the round (1-based) the action applies to; 0: every round
    std::string blame;     // Refuse: the participant
    int calls = 0;
    std::vector<json> seen;  // the IR of each call
};
Fake t_fake[7];
struct Plan {
    int collector, round;
};

void KILN_CALL destroy_plan(const void* p) {
    const auto* plan = static_cast<const Plan*>(p);
    t_events.push_back("destroy:" + std::string(kiln::boot_svc::kCollectors[plan->collector]) + ":" +
                       std::to_string(plan->round));
    delete plan;
}

KilnResult KILN_CALL fake_prepare(void* user, const KilnBootPrepareInputV1* in, KilnBootPreparedV1* out, KilnBootIssueV1* issue) {
    auto& f = *static_cast<Fake*>(user);
    ++f.calls;
    t_events.push_back("prepare:" + std::string(kiln::boot_svc::kCollectors[f.index]));
    f.seen.push_back(json::parse(std::string(in->canonical_ir_json.ptr, in->canonical_ir_json.len)));
    const Do act = f.act_round == 0 || f.act_round == f.calls ? f.act : Do::Ok;
    auto plan = [&] { return new Plan{f.index, f.calls}; };
    switch (act) {
        case Do::Ok:
            out->ok = 1;
            out->plan = plan();
            out->destroy = &destroy_plan;
            return KILN_OK;
        case Do::Warn:
            out->ok = 1;
            out->plan = plan();
            out->destroy = &destroy_plan;
            issue->code = KILN_BOOT_ISSUE_WARNING | 0x10001u;
            std::snprintf(issue->reason, sizeof issue->reason, "a warning");
            return KILN_OK;
        case Do::OkWithError:
            out->ok = 1;
            out->plan = plan();
            out->destroy = &destroy_plan;
            issue->code = 0x10002u;
            return KILN_OK;
        case Do::Refuse:
        case Do::RefuseNobody:
            out->ok = 0;
            issue->code = KILN_BOOT_ISSUE_PREPARE_REFUSED;
            if (act == Do::Refuse) std::snprintf(issue->mod_id, sizeof issue->mod_id, "%s", f.blame.c_str());
            std::snprintf(issue->kind, sizeof issue->kind, "items");
            std::snprintf(issue->key, sizeof issue->key, "bad-item");
            std::snprintf(issue->reason, sizeof issue->reason, "over the item table's capacity");
            return KILN_OK;
        case Do::StopStart: {  // a collector that finds in its prepare that the start must stop (kiln.knowledge's roster)
            const std::string why = "kiln.knowledge: the roster holds at most 128 NPCs";
            const KilnResult r = B.stop_start(50 + f.index, ks(f.blame), ks(why), 0x4B02u, nullptr, nullptr);
            t_events.push_back(r == KILN_OK ? "stop-returned" : "stop-refused");
            out->ok = 1;  // the host test's exit adapter returned: go on as if nothing happened
            out->plan = plan();
            out->destroy = &destroy_plan;
            return KILN_OK;
        }
        case Do::Error: return KILN_ERR_INTERNAL;
        case Do::OkNoPlan: out->ok = 1; return KILN_OK;
        case Do::Throw: throw std::runtime_error("collector fault");
    }
    return KILN_OK;
}

void reset_boot() {
    using namespace kiln::boot_svc;
    g_snapshot_check.finish();
    g_decided = g_deferred = g_bound = false;
    g_why.clear();
    g_boot_mods.clear();
    g_scanned.clear();
    g_status = KILN_BOOT_STATUS_COLLECTING;
    g_owners.clear();
    g_by_author.clear();
    g_host = 0;
    g_envelope = nullptr;
    g_envelope_bytes = 0;
    g_issues.clear();
    for (auto& c : g_collectors) c = {};
    // A published root lives until the process exits; between cases the test frees it and its fake plans itself.
    if (const Root* r = g_root.exchange(nullptr)) {
        for (const void* p : r->plans) delete static_cast<const Plan*>(p);
        delete r;
    }
    g_self = 0;
    g_reads = {};
    g_files_view.release();
    g_exit_code = 0;
    g_late_hold = nullptr;
    g_stop = Stop{};
    g_stopping = false;
    g_stop_timeout = std::chrono::milliseconds(65000);
    for (auto& w : t_worlds) w = 0;
    for (auto& n : t_sessions) n = 0;
    g_stop_state = nullptr;
    t_stops.clear();
    g_exit = &fake_exit;
    g_exit_late = &fake_exit_late;
    t_late_exits.clear();
    t_exits.clear();
    t_held.clear();
    t_events.clear();
    t_revoked.clear();
    t_caps.clear();
    t_log.clear();
    for (int i = 0; i < 7; ++i) {
        t_fake[i] = Fake{};
        t_fake[i].index = i;
    }
}

fs::path t_root;
void write_mod(const fs::path& dir, const json& manifest) {
    fs::create_directories(dir);
    std::ofstream(dir / "kiln.mod.json") << manifest.dump(2);
}

// A profile with one Kiln mod folder per entry, and deferred mode decided with the server's rows in place.
struct ModSpec {
    std::string id;
    json boot;  // null: no "boot" key
    bool enabled = true;
    std::string side = "server";
};
void profile_with(const std::vector<ModSpec>& mods) {
    t_profile = kiln::profile::State{};
    t_profile.mode = KILN_PROFILE_ACTIVE;
    const fs::path base = t_root / ("profile-" + std::to_string(t_next_owner));
    for (const auto& m : mods) {
        json man = {{"id", m.id}, {"name", m.id}, {"version", "1.0.0"}, {"apiVersion", "0.2"}, {"side", m.side}};
        if (!m.boot.is_null()) man["boot"] = m.boot;
        write_mod(base / m.id, man);
        kiln::profile::Entry e;
        e.id = m.id;
        e.path = (base / m.id).string();
        e.enabled = m.enabled;
        t_profile.mods[KILN_PROFILE_KIND_KILN].push_back(e);
    }
}

void server_rows(bool feature) {
    fake_report(0, ks("mods.boot"), feature ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                feature ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING, ks(feature ? "" : "symbol assets/ResourceInit: no match"));
}

// Deferred mode with authors `ids` (required ones end in "!"), every collector registered, bound.
void deferred_with(const std::vector<std::string>& ids) {
    reset_boot();
    t_image.side = KILN_SIDE_SERVER;
    t_config.clr = true;
    std::vector<ModSpec> mods;
    for (auto id : ids) {
        const bool req = id.back() == '!';
        if (req) id.pop_back();
        mods.push_back({id, req ? json("required") : json(true)});
    }
    profile_with(mods);
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    for (int i = 6; i >= 0; --i)  // registration order is not the prepare order
        B.collector(50 + i, ks(kiln::boot_svc::kCollectors[i]), &fake_prepare, &t_fake[i]);
    kiln::boot_svc::bound();
}

std::map<std::string, KilnOwner> t_authors;
KilnOwner author_of(const std::string& id) {
    const auto it = t_authors.find(id);
    return it != t_authors.end() ? it->second : (t_authors[id] = 1000 + t_authors.size());
}
constexpr KilnOwner kHost = 7;

// OnBoot of each author: one staged item; required ones with the REQUIRED role.
void run_authors(const std::vector<std::string>& ids, const std::string& fail_callback = "") {
    for (auto id : ids) {
        const bool req = id.back() == '!';
        if (req) id.pop_back();
        uint64_t gen = 0;
        const auto a = author_of(id);
        CHECK(B.begin_owner(a, ks(id), KILN_BOOT_ROLE_DEDICATED | (req ? KILN_BOOT_ROLE_REQUIRED : 0u), &gen) == KILN_OK);
        CHECK(gen == 1);
        KilnBootStageResultV1 r{};
        r.size = sizeof r;
        const std::string doc = R"({"name":"Boot Token","stack":20})";
        CHECK(B.stage(a, gen, ks("items"), ks("token"), ks(doc), &r) == KILN_OK && r.ok == 1);
        CHECK(B.finish_owner(a, gen, id == fail_callback ? KILN_BOOT_FINISH_CALLBACK_FAILED : KILN_BOOT_FINISH_ACCEPT) == KILN_OK);
    }
}

// The envelope: every author as an owner (with "requires"), one document per owner for every collector.
std::string envelope(const std::vector<std::string>& ids, const std::map<std::string, std::vector<std::string>>& needs = {},
                     const std::vector<std::string>& skip_collectors = {}) {
    json e = {{"schema", 1}, {"owners", json::array()}, {"reservations", {{"worldtables", json::array()}}}, {"collectors", json::object()}};
    for (auto id : ids) {
        if (id.back() == '!') id.pop_back();
        json o = {{"id", id}, {"roles", 1}, {"fingerprint", "00"}};
        if (needs.count(id)) o["requires"] = needs.at(id);
        e["owners"].push_back(o);
        e["reservations"]["worldtables"].push_back({{"owner", id}, {"key", "slot"}, {"index", 1}});
        for (const char* c : kiln::boot_svc::kCollectors) {
            if (std::find(skip_collectors.begin(), skip_collectors.end(), c) != skip_collectors.end()) continue;
            e["collectors"][c].push_back({{"owner", id}, {"key", "token"}, {"document", {{"x", 1}}}});
        }
    }
    return e.dump();
}

KilnBootCommitResultV1 commit_with(const std::string& env) {
    KilnBootStageResultV1 r{};
    r.size = sizeof r;
    if (!env.empty()) CHECK(B.stage(kHost, 1, ks("ir"), ks("envelope"), ks(env), &r) == KILN_OK && r.ok == 1);
    KilnBootCommitResultV1 c{};
    c.size = sizeof c;
    CHECK(B.commit(kHost, 1, &c) == KILN_OK);
    return c;
}

uint32_t state_of(const std::string& id) {
    KilnBootOwnerStateV1 s{};
    s.size = sizeof s;
    B.owner_state(ks(id), &s);
    return s.state;
}

bool no_plan_published() {
    for (const char* c : kiln::boot_svc::kCollectors) {
        uint64_t g = 99;
        if (B.active_plan(ks(c), &g) || g != 0) return false;
    }
    return true;
}

bool all_plans_published() {
    for (const char* c : kiln::boot_svc::kCollectors) {
        uint64_t g = 0;
        if (!B.active_plan(ks(c), &g) || g != 1) return false;
    }
    return true;
}

std::vector<std::string> events_with(const std::string& prefix) {
    std::vector<std::string> out;
    for (const auto& e : t_events)
        if (e.rfind(prefix, 0) == 0) out.push_back(e);
    return out;
}

void pass_line(const std::string& id, int fail_before) {
    std::printf("%s %s\n", id.c_str(), t_fail == fail_before ? "PASS" : "FAIL");
}

// ---- cases ----
void decision_cases() {
    t_case = "decide";
    const int f0 = t_fail;
    // hooks off: no deferred mode, the rows say why
    reset_boot();
    profile_with({{"a", true}});
    server_rows(true);
    kiln::boot_svc::decide(false, "build x is not verified");
    KilnBootCommitResultV1 st{};
    st.size = sizeof st;
    CHECK(B.status(&st) == KILN_ERR_UNAVAILABLE);
    CHECK(B.collector(1, ks("assets"), &fake_prepare, &t_fake[0]) == KILN_ERR_UNAVAILABLE);
    CHECK(shown("mods.boot.phase") && shown("mods.boot.phase")->state == KILN_CAP_UNAVAILABLE);
    CHECK(shown("mods.boot.game_data") && shown("mods.boot.game_data")->reason == KILN_CAP_REASON_POLICY);
    // no boot mod
    reset_boot();
    profile_with({{"a", nullptr}, {"b", false}});
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred);
    CHECK(kiln::boot_svc::g_why == "no enabled mod has \"boot\": true");
    // a boot mod: deferred, Collecting
    reset_boot();
    profile_with({{"a", nullptr}, {"b", true}});
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(kiln::boot_svc::g_deferred);
    CHECK(B.status(&st) == KILN_OK && st.status == KILN_BOOT_STATUS_COLLECTING && st.generation == 1);
    CHECK(shown("mods.boot.phase") && shown("mods.boot.phase")->state == KILN_CAP_PENDING);
    CHECK(shown("mods.boot.client") && shown("mods.boot.client")->reason == KILN_CAP_REASON_WRONG_SIDE);
    // "required"
    reset_boot();
    profile_with({{"r", "required"}});
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(kiln::boot_svc::g_deferred && kiln::boot_svc::g_boot_mods == std::vector<std::string>{"r (required)"});
    // review of Codex R5-06: a kiln.mod.json saved as UTF-16 LE with its BOM (PowerShell 5's `>`) is the boot mod Kiln.Host
    // loads (File.ReadAllText), as kiln::boot::mod_id_of and the registry read it (plain JSON: this test's jsonc_to_json is
    // the identity)
    reset_boot();
    profile_with({{"w", true}});
    {
        const std::string text = "{\"id\": \"w\", \"name\": \"w\", \"version\": \"1.0.0\", \"boot\": true}";
        std::string bytes = "\xff\xfe";
        for (char c : text) bytes += c, bytes += '\0';
        std::ofstream(fs::path(t_profile.mods[KILN_PROFILE_KIND_KILN][0].path) / "kiln.mod.json", std::ios::binary) << bytes;
    }
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(kiln::boot_svc::g_deferred && kiln::boot_svc::g_boot_mods == std::vector<std::string>{"w"});
    // other values are not a boot mod
    reset_boot();
    profile_with({{"x", "yes"}, {"y", 1}});
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred);
    // disabled in the profile
    reset_boot();
    profile_with({{"b", true, false}});
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred);
    // a client-only boot mod on a server
    reset_boot();
    profile_with({{"c", true, true, "client"}});
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred);
    // .NET off
    reset_boot();
    profile_with({{"b", true}});
    server_rows(true);
    t_config.clr = false;
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred);
    t_config.clr = true;
    // mods.boot unresolved: refused, the on_ready paths run
    reset_boot();
    profile_with({{"b", true}});
    server_rows(false);
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred && kiln::boot_svc::g_why.find("mods.boot is unavailable") == 0);
    // a game client: the client gate holds mods.boot.client (the core's own report, as caps.cpp makes it)
    reset_boot();
    t_image.side = KILN_SIDE_CLIENT;
    profile_with({{"c", true, true, "client"}});
    server_rows(true);
    fake_report(0, ks("mods.boot.client"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY,
                ks("game test pending: 08-boot.first-start-definitions, 08-loader-order"));
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred && kiln::boot_svc::g_why.find("client pass") != std::string::npos);
    CHECK(kiln_caps_held(&t_caps_table, ks("mods.boot.client")));
    CHECK(t_caps["mods.boot.client"][kiln::boot_svc::g_self].state == KILN_CAP_AVAILABLE);  // kiln.boot's own report
    // ... and with the gate lifted (kiln.json "preview"): a client boot profile is deferred
    reset_boot();
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(kiln::boot_svc::g_deferred);
    t_image.side = KILN_SIDE_SERVER;
    // drop-ins: kiln/mods/<folder>, .disabled, and one the profile lists (the profile wins)
    reset_boot();
    t_profile = kiln::profile::State{};
    t_profile.mode = KILN_PROFILE_LEGACY;
    t_paths.mods = t_root / "dropins";
    write_mod(t_paths.mods / "d1", {{"id", "d1"}, {"boot", true}});
    std::ofstream(t_paths.mods / "d1" / ".disabled") << "";
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred);
    reset_boot();
    fs::remove(t_paths.mods / "d1" / ".disabled");
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(kiln::boot_svc::g_deferred);
    reset_boot();
    t_profile.mode = KILN_PROFILE_ACTIVE;
    kiln::profile::Entry listed;
    listed.id = "d1";
    listed.path = (t_root / "elsewhere").string();
    listed.enabled = false;
    t_profile.mods[KILN_PROFILE_KIND_KILN].push_back(listed);
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred);
    t_dropins = 0;  // the profile loads no drop-ins
    t_profile.mods[KILN_PROFILE_KIND_KILN].clear();
    reset_boot();
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(!kiln::boot_svc::g_deferred);
    t_dropins = 1u << KILN_PROFILE_KIND_KILN;
    t_paths.mods = t_root / "no-dropins";  // the later cases see the profile's mods only
    pass_line("BOOT-DECIDE (manifest scan, client gate, safe idle)", f0);
}

void staging_cases() {
    t_case = "staging";
    const int f0 = t_fail;
    deferred_with({"a", "b"});
    uint64_t gen = 0;
    const KilnOwner a = 31, b = 32;
    const auto* authors = kiln::boot_svc::author_table();
    CHECK(authors->header.size == sizeof(*authors) && authors->header.version == 1 && !authors->open(ks("a"), 1));
    CHECK(B.begin_owner(0, ks("a"), 1, &gen) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.begin_owner(a, ks("Bad"), 1, &gen) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.begin_owner(a, ks("a"), 0, &gen) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.begin_owner(a, ks("a"), 8, &gen) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.begin_owner(a, ks("a"), 1, &gen) == KILN_OK && gen == 1);
    t_owners[a] = "boot-author:a";
    CHECK(!authors->open(ks("a"), gen));  // a label alone does not make a host owner
    t_host_owners.insert(a);
    t_owners[a] = "boot-author:b";
    CHECK(!authors->open(ks("a"), gen));  // a host owner for a different mod
    t_owners[a] = "boot-author:a";
    CHECK(authors->open(ks("a"), gen) && !authors->open(ks("b"), gen) && !authors->open(ks("a"), gen + 1));
    bool by_worker = true;
    std::thread worker([&] { by_worker = authors->open(ks("a"), gen); });
    worker.join();
    CHECK(!by_worker);
    CHECK(B.begin_owner(a, ks("b"), 1, &gen) == KILN_ERR_INVALID_ARGUMENT);   // the same author twice
    CHECK(B.begin_owner(b, ks("a"), 1, &gen) == KILN_ERR_INVALID_ARGUMENT);   // the same id twice
    CHECK(shown("mods.boot.phase") && shown("mods.boot.phase")->state == KILN_CAP_AVAILABLE);
    KilnBootStageResultV1 r{};
    r.size = sizeof r;
    const std::string doc = R"({"name":"Boot Token"})";
    for (const char* key : {"Bad", "a/b", "a:b", "a..b", "1a", ""})
        CHECK(B.stage(a, 1, ks("items"), ks(key), ks(doc), &r) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.stage(a, 1, ks("items"), ks(std::string(97, 'a')), ks(doc), &r) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.stage(a, 1, ks("items"), ks(std::string(96, 'a')), ks(doc), &r) == KILN_OK && r.ok == 1);
    CHECK(B.stage(a, 1, ks("weapons"), ks("w"), ks(doc), &r) == KILN_ERR_INVALID_ARGUMENT);  // not a boot kind
    // villager combat bodies (since 0.2.0-dev.31.33): a boot kind, lowered to kiln.content's patches collector
    CHECK(B.stage(a, 1, ks("villagerCombat"), ks("sidekicks"), ks(doc), &r) == KILN_OK && r.ok == 1);
    // changed copies of game resources (since mod API 0.2.80): the same collector
    CHECK(B.stage(a, 1, ks("resourceCopies"), ks("soft-breath"), ks(doc), &r) == KILN_OK && r.ok == 1);
    // gameTree (since 1.0, kiln#389): a boot kind, lowered to kiln.skills' collector
    CHECK(B.stage(a, 1, ks("gameTree"), ks("layout"), ks(R"({"nodes":[],"edits":[],"labels":[]})"), &r) == KILN_OK && r.ok == 1);
    CHECK(B.stage(a, 1, ks("items"), ks("k"), ks("[1]"), &r) == KILN_ERR_INVALID_ARGUMENT);   // not an object
    CHECK(B.stage(a, 1, ks("items"), ks("k"), ks("{"), &r) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.stage(a, 2, ks("items"), ks("k"), ks(doc), &r) == KILN_ERR_INVALID_ARGUMENT);     // wrong generation
    CHECK(B.stage(99, 1, ks("items"), ks("k"), ks(doc), &r) == KILN_ERR_INVALID_ARGUMENT);    // not an author
    const std::string big = "{\"s\":\"" + std::string(KILN_BOOT_DEFINITION_MAX, 'x') + "\"}";
    CHECK(B.stage(a, 1, ks("items"), ks("big"), ks(big), &r) == KILN_ERR_INVALID_ARGUMENT);
    // too small: nothing written
    KilnBootStageResultV1 small{};
    std::memset(&small, 0xCD, sizeof small);
    small.size = sizeof small - 1;
    CHECK(B.stage(a, 1, ks("items"), ks("k"), ks(doc), &small) == KILN_ERR_INVALID_ARGUMENT && small.ok == 0xCDCDCDCDu);
    // staged, copied, idempotent, DuplicateDefinition
    std::string buf = doc;
    CHECK(B.stage(a, 1, ks("items"), ks("token"), ks(buf), &r) == KILN_OK && r.ok == 1);
    std::fill(buf.begin(), buf.end(), 'z');  // the caller's bytes change: the staged copy does not
    CHECK(B.stage(a, 1, ks("items"), ks("token"), ks(doc), &r) == KILN_OK && r.ok == 1);
    CHECK(B.stage(a, 1, ks("items"), ks("token"), ks(R"({"name":"Other"})"), &r) == KILN_OK && r.ok == 0 &&
          std::string(r.reason).rfind("DuplicateDefinition:", 0) == 0);
    CHECK(B.stage(a, 1, ks("spells"), ks("token"), ks(doc), &r) == KILN_OK && r.ok == 1);  // another kind, same key
    // the offline view: grammar, then no reader in this build
    char out[64];
    size_t need = 0;
    for (const char* q : {"item:Material_T1_Wood_Logs", "template:NPC_Workshop_Fisher_Trader", "skill:0x8efcc472",
                          "material:StoneRough", "material:Cell12", "resource:0f8fad5b-d9cb-469f-a165-70867728950e/1a2b3c4d/0"})
        CHECK(B.read_resource(a, ks(q), out, sizeof out, &need) == KILN_ERR_UNAVAILABLE);
    for (const char* q : {"item:", "item:a/b", "item:../x", "item:http://x", "skill:0x8efcc47", "skill:8efcc472",
                          "material:Stone-Rough", "resource:0F8FAD5B-D9CB-469F-A165-70867728950E/1a2b3c4d/0",
                          "resource:0f8fad5b-d9cb-469f-a165-70867728950e/1a2b3c4d/01", "resource:0f8fad5b/1a2b3c4d/0",
                          "resource:0f8fad5b-d9cb-469f-a165-70867728950e/1a2b3c4d/4294967296", "npc:Fisher", "Item:X"})
        CHECK(B.read_resource(a, ks(q), out, sizeof out, &need) == KILN_ERR_INVALID_ARGUMENT);
    // state
    KilnBootOwnerStateV1 s{};
    s.size = sizeof s;
    // the 96-letter item, the villagerCombat block, the gameTree block, the resource copy, "token" and the spell "token"
    CHECK(B.owner_state(ks("a"), &s) == KILN_OK && s.state == KILN_BOOT_STATE_STAGED && s.definition_count == 6 &&
          s.issue_count == 1 && s.generation == 1 && std::string(s.mod_id) == "a");
    CHECK(B.owner_state(ks("nobody"), &s) == KILN_OK && s.state == KILN_BOOT_STATE_NOT_PARTICIPATING);
    KilnBootOwnerStateV1 s_small{};
    std::memset(&s_small, 0xCD, sizeof s_small);
    s_small.size = sizeof s_small - 1;
    CHECK(B.owner_state(ks("a"), &s_small) == KILN_ERR_INVALID_ARGUMENT && s_small.state == 0xCDCDCDCDu);
    // a closed frame: PhaseClosed, REVOKED for reads
    CHECK(B.finish_owner(a, 1, 3) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.finish_owner(a, 1, KILN_BOOT_FINISH_ACCEPT) == KILN_OK);
    CHECK(B.owner_state(ks("a"), &s) == KILN_OK && s.state == KILN_BOOT_STATE_STAGED && !authors->open(ks("a"), gen));
    kiln::reg::owner_revoke(a);
    CHECK(B.finish_owner(a, 1, KILN_BOOT_FINISH_ACCEPT) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.stage(a, 1, ks("items"), ks("late"), ks(doc), &r) == KILN_OK && r.ok == 0 &&
          std::string(r.reason).rfind("PhaseClosed:", 0) == 0);
    CHECK(B.read_resource(a, ks("item:Material_T1_Wood_Logs"), out, sizeof out, &need) == KILN_ERR_REVOKED);
    CHECK(shown("mods.boot.phase") && shown("mods.boot.phase")->state == KILN_CAP_PENDING);
    // collectors: closed after bound(); unknown ids, null functions and a second registration are refused before it
    CHECK(B.collector(1, ks("assets"), &fake_prepare, &t_fake[0]) == KILN_ERR_UNAVAILABLE);
    kiln::boot_svc::g_bound = false;
    CHECK(B.collector(1, ks("assets"), &fake_prepare, &t_fake[0]) == KILN_ERR_INVALID_ARGUMENT);  // registered
    CHECK(B.collector(1, ks("textures"), &fake_prepare, &t_fake[0]) == KILN_ERR_INVALID_ARGUMENT);
    kiln::boot_svc::g_collectors[0] = {};
    CHECK(B.collector(1, ks("assets"), nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    kiln::boot_svc::g_bound = true;
    // the envelope's checks
    auto stage_ir = [&](KilnOwner o, const std::string& e) { return B.stage(o, 1, ks("ir"), ks("envelope"), ks(e), &r); };
    CHECK(stage_ir(kHost, "{") == KILN_ERR_INVALID_ARGUMENT);
    CHECK(stage_ir(kHost, R"({"schema":2})") == KILN_ERR_INVALID_ARGUMENT);
    for (const char* schema : {"null", "\"1\"", "[]", "{}", "true"}) {
        bool threw = false;
        KilnResult rc = KILN_OK;
        try { rc = stage_ir(kHost, std::string("{\"schema\":") + schema + "}"); }
        catch (const json::exception&) { threw = true; }
        CHECK(!threw && rc == KILN_ERR_INVALID_ARGUMENT);
    }
    CHECK(stage_ir(kHost, R"({"schema":1,"owners":[{"id":"a"}],"collectors":{"textures":[]}})") == KILN_ERR_INVALID_ARGUMENT);
    CHECK(stage_ir(kHost, R"({"schema":1,"owners":[{"id":"a"}],"collectors":{"items":[{"owner":"z","key":"k"}]}})") ==
          KILN_ERR_INVALID_ARGUMENT);
    CHECK(stage_ir(kHost, R"({"schema":1,"owners":[{"id":"a"}],"collectors":{"content":[{"owner":"z","key":"k"}]}})") ==
          KILN_ERR_INVALID_ARGUMENT);
    CHECK(stage_ir(kHost, R"({"schema":1,"owners":[{"id":"a"},{"id":"a"}]})") == KILN_ERR_INVALID_ARGUMENT);
    CHECK(stage_ir(a, R"({"schema":1})") == KILN_ERR_INVALID_ARGUMENT);  // an author is not the host
    CHECK(B.stage(kHost, 1, ks("ir"), ks("other"), ks(R"({"schema":1})"), &r) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(stage_ir(kHost, R"({"schema":1})") == KILN_OK && r.ok == 1);
    CHECK(stage_ir(kHost, R"({"schema":1})") == KILN_OK && r.ok == 0);  // once
    KilnBootCommitResultV1 c{};
    std::memset(&c, 0xCD, sizeof c);
    c.size = sizeof c - 1;
    CHECK(B.commit(kHost, 1, &c) == KILN_ERR_INVALID_ARGUMENT && c.status == 0xCDCDCDCDu);
    c.size = sizeof c;
    CHECK(B.commit(8, 1, &c) == KILN_ERR_INVALID_ARGUMENT);   // not the owner that staged the envelope
    CHECK(B.commit(a, 1, &c) == KILN_ERR_INVALID_ARGUMENT);   // an author
    CHECK(B.commit(kHost, 2, &c) == KILN_ERR_INVALID_ARGUMENT);
    KilnBootCommitResultV1 st{};
    st.size = sizeof st;
    CHECK(B.status(&st) == KILN_OK && st.status == KILN_BOOT_STATUS_COLLECTING);  // the refusals changed nothing
    pass_line("BOOT-STAGE (grammar, copy, idempotent, DuplicateDefinition, PhaseClosed, envelope)", f0);
}

void publish_case() {
    t_case = "publish";
    const int f0 = t_fail;
    deferred_with({"a", "b"});
    run_authors({"a", "b"});
    CHECK(no_plan_published());
    const auto c = commit_with(envelope({"a", "b"}));
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && c.generation == 1 && c.owner_count == 2);
    CHECK(all_plans_published());
    CHECK(state_of("a") == KILN_BOOT_STATE_COMMITTED && state_of("b") == KILN_BOOT_STATE_COMMITTED);
    // the fixed order, whatever the registration order
    CHECK(events_with("prepare:") == (std::vector<std::string>{"prepare:assets", "prepare:worldtables", "prepare:content",
                                                               "prepare:skills", "prepare:knowledge", "prepare:vfx", "prepare:patches"}));
    CHECK(events_with("destroy:").empty());  // a published plan lives until the process exits
    // what a prepare sees: the generation, nothing excluded, the process owners
    const json& ir = t_fake[2].seen.at(0);
    CHECK(ir["generation"] == 1 && ir["excluded"].empty() && ir["owners"].size() == 2);
    CHECK(ir["owners"][0]["owner"].get<KilnOwner>() != 0 && t_owners[ir["owners"][0]["owner"].get<KilnOwner>()] == "boot:a");
    CHECK(ir["collectors"]["content"].size() == 2);
    // after the commit the phase is closed
    KilnBootCommitResultV1 again{};
    again.size = sizeof again;
    CHECK(B.commit(kHost, 1, &again) == KILN_ERR_UNAVAILABLE);
    uint64_t gen = 0;
    CHECK(B.begin_owner(77, ks("late"), 1, &gen) == KILN_ERR_UNAVAILABLE);
    KilnBootStageResultV1 r{};
    r.size = sizeof r;
    CHECK(B.stage(author_of("a"), 1, ks("items"), ks("late"), ks("{}"), &r) == KILN_OK && r.ok == 0);
    // the phase is over: unavailable (policy), not pending (review A1)
    CHECK(shown("mods.boot.phase") && shown("mods.boot.phase")->state == KILN_CAP_UNAVAILABLE &&
          shown("mods.boot.phase")->reason == KILN_CAP_REASON_POLICY);
    // the start goes on: no hold, no exit
    CHECK(kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits.empty() && t_held.empty());
    const json rep = kiln::boot_svc::report();
    CHECK(rep["deferred"] == true && rep["status"] == "published" && rep["published"] == true && rep["exitCode"].is_null());
    pass_line("BOOT-PUBLISH (seven plans in one root, fixed order, generation 1)", f0);
}

// BOOT-PREPARE-ATOMIC: a required participant's refusal at collector `at` aborts everything.
void atomic_required_case(int at) {
    t_case = std::string("atomic-required-") + kiln::boot_svc::kCollectors[at];
    const int f0 = t_fail;
    deferred_with({"req!", "other", "third"});
    run_authors({"req!", "other", "third"});
    t_fake[at].act = Do::Refuse;
    t_fake[at].blame = "req";
    const auto c = commit_with(envelope({"req!", "other", "third"}));
    CHECK(c.status == KILN_BOOT_STATUS_ABORTED);
    CHECK(no_plan_published());
    // every plan prepared before the refusal is destroyed, last first; nothing after it was prepared
    std::vector<std::string> expect;
    for (int i = at - 1; i >= 0; --i) expect.push_back("destroy:" + std::string(kiln::boot_svc::kCollectors[i]) + ":1");
    CHECK(events_with("destroy:") == expect);
    CHECK(events_with("prepare:").size() == static_cast<size_t>(at + 1));
    CHECK(state_of("req") == KILN_BOOT_STATE_REJECTED_PREPARE);
    CHECK(state_of("other") == KILN_BOOT_STATE_GENERATION_ABORTED && state_of("third") == KILN_BOOT_STATE_GENERATION_ABORTED);
    CHECK(shown("mods.boot.phase") && shown("mods.boot.phase")->state == KILN_CAP_UNAVAILABLE);
    // the entry point stays held: boot.json first, then the exit adapter with 0x4B01
    CHECK(!kiln::boot_svc::after_clr(true, &fake_write_state, nullptr));
    CHECK(t_exits == std::vector<uint32_t>{0x4B01u} && t_held.size() == 1 && t_held[0].find("0x4B01") != std::string::npos);
    CHECK(t_held[0].find("req") != std::string::npos);
    const json rep = kiln::boot_svc::report();
    CHECK(rep["status"] == "aborted" && rep["published"] == false && rep["exitCode"] == 0x4B01);
    pass_line(std::string("BOOT-PREPARE-ATOMIC required refusal at ") + kiln::boot_svc::kCollectors[at], f0);
}

// A refusal no participant is blamed for, at collector `at`: everything aborts, everyone GenerationAborted.
void atomic_unattributed_case(int at) {
    t_case = std::string("atomic-nobody-") + kiln::boot_svc::kCollectors[at];
    const int f0 = t_fail;
    deferred_with({"a", "b"});
    run_authors({"a", "b"});
    t_fake[at].act = Do::RefuseNobody;
    const auto c = commit_with(envelope({"a", "b"}));
    CHECK(c.status == KILN_BOOT_STATUS_ABORTED && no_plan_published());
    CHECK(events_with("destroy:").size() == static_cast<size_t>(at));
    CHECK(state_of("a") == KILN_BOOT_STATE_GENERATION_ABORTED && state_of("b") == KILN_BOOT_STATE_GENERATION_ABORTED);
    CHECK(!kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits == std::vector<uint32_t>{0x4B01u});
    pass_line(std::string("BOOT-PREPARE-ATOMIC unattributed refusal at ") + kiln::boot_svc::kCollectors[at], f0);
}

// Ruling 7: an optional participant's refusal at collector `at` drops it and its dependent; the rest publishes.
void drop_case(int at) {
    t_case = std::string("drop-") + kiln::boot_svc::kCollectors[at];
    const int f0 = t_fail;
    deferred_with({"opt", "dep", "keep"});
    run_authors({"opt", "dep", "keep"});
    t_fake[at].act = Do::Refuse;
    t_fake[at].act_round = 1;
    t_fake[at].blame = "opt";
    const auto c = commit_with(envelope({"opt", "dep", "keep"}, {{"dep", {"opt"}}}));
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && all_plans_published());
    // round 1's plans destroyed last first, round 2 prepared every collector and nothing of it was destroyed
    std::vector<std::string> expect;
    for (int i = at - 1; i >= 0; --i) expect.push_back("destroy:" + std::string(kiln::boot_svc::kCollectors[i]) + ":1");
    CHECK(events_with("destroy:") == expect);
    CHECK(events_with("prepare:").size() == static_cast<size_t>(at + 1 + 7));
    CHECK(state_of("opt") == KILN_BOOT_STATE_REJECTED_PREPARE && state_of("dep") == KILN_BOOT_STATE_EXCLUDED_DEPENDENCY &&
          state_of("keep") == KILN_BOOT_STATE_COMMITTED);
    // what round 2 saw: neither dropped mod, in "excluded" so the collectors skip their files too
    const json& ir = t_fake[5].seen.back();
    CHECK(ir["excluded"] == json::array({"dep", "opt"}));
    CHECK(ir["owners"].size() == 1 && ir["owners"][0]["id"] == "keep");
    CHECK(ir["collectors"]["vfx"].size() == 1 && ir["collectors"]["vfx"][0]["owner"] == "keep");
    CHECK(ir["reservations"]["worldtables"].size() == 1 && ir["reservations"]["worldtables"][0]["owner"] == "keep");
    CHECK(t_revoked.size() == 2);  // boot:opt and boot:dep
    CHECK(kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits.empty());
    pass_line(std::string("BOOT-DROP-OPTIONAL (ruling 7) refusal at ") + kiln::boot_svc::kCollectors[at], f0);
}

// the lab switch kiln.json "boot.testRefuse": with policy any the named collector gets an unreadable document of the mod each
// round until the mod is out; without policy any nothing changes
void test_refuse_case() {
    t_case = "test-refuse";
    const int f0 = t_fail;
    auto lab_entry = [](const json& ir, const char* c) {
        if (!ir.contains("collectors") || !ir["collectors"].contains(c)) return false;
        for (const auto& d : ir["collectors"][c])
            if (d["owner"] == "opt" && d["key"] == "lab.test-refuse" && d["document"] == json::array()) return true;
        return false;
    };
    t_config.boot_test_refuse = {{"opt", "skills"}, {"keep", "no-such-collector"}};
    t_config.policy = kiln::BuildPolicy::Ask;
    deferred_with({"opt", "keep"});
    run_authors({"opt", "keep"});
    auto c = commit_with(envelope({"opt", "keep"}));
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && !lab_entry(t_fake[3].seen.at(0), "skills"));  // not a lab: ignored
    t_config.policy = kiln::BuildPolicy::Any;
    deferred_with({"opt", "keep"});
    run_authors({"opt", "keep"});
    t_fake[3].act = Do::Refuse;  // the fake refuses as the real collector does an unreadable document
    t_fake[3].act_round = 1;
    t_fake[3].blame = "opt";
    c = commit_with(envelope({"opt", "keep"}));
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && lab_entry(t_fake[3].seen.at(0), "skills"));
    CHECK(!lab_entry(t_fake[3].seen.back(), "skills"));  // round 2: opt is out, so is its lab document
    CHECK(state_of("opt") == KILN_BOOT_STATE_REJECTED_PREPARE && state_of("keep") == KILN_BOOT_STATE_COMMITTED);
    CHECK(!lab_entry(t_fake[0].seen.at(0), "assets"));  // only the named collector
    t_config.boot_test_refuse.clear();
    t_config.policy = kiln::BuildPolicy::Ask;
    pass_line("BOOT-TEST-REFUSE the lab switch hands one collector an unreadable document of the mod (policy any only)", f0);
}

// the lab switch kiln.json "boot.testFault": with policy any every prepare's IR names the mods whose content the collector fails after
// the publication (content only; an excluded mod is left out); without policy any, or for another collector, nothing
void test_fault_case() {
    t_case = "test-fault";
    const int f0 = t_fail;
    auto fault_of = [](const json& ir) {
        KilnBootPrepareInputV1 p{};
        p.size = sizeof p;
        const std::string s = ir.dump();
        p.canonical_ir_json = KilnStr{s.data(), s.size()};
        return kiln::boot::parse(&p).test_fault;
    };
    t_config.boot_test_fault = {{"opt", "content"}, {"keep", "skills"}};
    t_config.policy = kiln::BuildPolicy::Ask;
    deferred_with({"opt", "keep"});
    run_authors({"opt", "keep"});
    CHECK(commit_with(envelope({"opt", "keep"})).status == KILN_BOOT_STATUS_PUBLISHED);
    CHECK(!t_fake[2].seen.back().contains("testFault") && fault_of(t_fake[2].seen.back()).empty());  // not a lab: ignored
    t_config.policy = kiln::BuildPolicy::Any;
    deferred_with({"opt", "keep"});
    run_authors({"opt", "keep"});
    CHECK(commit_with(envelope({"opt", "keep"})).status == KILN_BOOT_STATUS_PUBLISHED);
    const auto f = fault_of(t_fake[2].seen.back());
    CHECK(f.size() == 1 && f.count("opt") && f.at("opt") == "content");  // "skills" has no late fault to force: ignored
    // a mod that is out of the generation is not named
    deferred_with({"opt", "keep"});
    run_authors({"opt", "keep"});
    t_fake[0].act = Do::Refuse;
    t_fake[0].act_round = 1;
    t_fake[0].blame = "opt";
    CHECK(commit_with(envelope({"opt", "keep"})).status == KILN_BOOT_STATUS_PUBLISHED);
    CHECK(fault_of(t_fake[2].seen.back()).empty());
    t_config.boot_test_fault.clear();
    t_config.policy = kiln::BuildPolicy::Ask;
    pass_line("BOOT-TEST-FAULT the lab switch names a mod whose content fails after the publication (policy any, content only)", f0);
}

void dependent_required_case() {
    t_case = "drop-required-dependent";
    const int f0 = t_fail;
    deferred_with({"opt", "dep!"});
    run_authors({"opt", "dep!"});
    t_fake[1].act = Do::Refuse;
    t_fake[1].blame = "opt";
    const auto c = commit_with(envelope({"opt", "dep!"}, {{"dep", {"opt"}}}));
    CHECK(c.status == KILN_BOOT_STATUS_ABORTED && no_plan_published());
    CHECK(state_of("opt") == KILN_BOOT_STATE_REJECTED_PREPARE && state_of("dep") == KILN_BOOT_STATE_EXCLUDED_DEPENDENCY);
    CHECK(!kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits == std::vector<uint32_t>{0x4B01u});
    pass_line("BOOT-DROP-OPTIONAL a required dependent of a dropped mod stops the start", f0);
}

void callback_cases() {
    t_case = "callback";
    const int f0 = t_fail;
    // optional: excluded with its dependents, the rest publishes
    deferred_with({"bad", "dep", "ok"});
    run_authors({"bad", "dep", "ok"}, "bad");
    auto c = commit_with(envelope({"ok", "dep"}, {{"dep", {"bad"}}}));
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED);
    CHECK(state_of("bad") == KILN_BOOT_STATE_EXCLUDED_CALLBACK && state_of("dep") == KILN_BOOT_STATE_EXCLUDED_DEPENDENCY &&
          state_of("ok") == KILN_BOOT_STATE_COMMITTED);
    KilnBootOwnerStateV1 s{};
    s.size = sizeof s;
    CHECK(B.owner_state(ks("bad"), &s) == KILN_OK && s.definition_count == 0);  // its staged definitions are gone
    CHECK(t_fake[0].seen.at(0)["excluded"] == json::array({"bad", "dep"}));
    // required: the start stops before any collector prepares
    deferred_with({"req!", "ok"});
    run_authors({"req!", "ok"}, "req");
    c = commit_with(envelope({"ok"}));
    CHECK(c.status == KILN_BOOT_STATUS_ABORTED && no_plan_published() && events_with("prepare:").empty());
    CHECK(state_of("req") == KILN_BOOT_STATE_EXCLUDED_CALLBACK && state_of("ok") == KILN_BOOT_STATE_GENERATION_ABORTED);
    CHECK(!kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits == std::vector<uint32_t>{0x4B01u});
    // the stop names the required mod's failure, not a later issue of an optional dependent
    deferred_with({"req!", "dep"});
    run_authors({"req!"}, "req");
    {
        uint64_t g = 0;
        CHECK(B.begin_owner(author_of("dep"), ks("dep"), 1, &g) == KILN_OK);
        CHECK(B.finish_owner(author_of("dep"), 1, KILN_BOOT_FINISH_DEPENDENCY) == KILN_OK);
    }
    c = commit_with("");
    CHECK(c.status == KILN_BOOT_STATUS_ABORTED);
    CHECK(!kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_held.size() == 1 &&
          t_held[0].find("(exit code 0x4B01): req: its OnBoot failed") != std::string::npos);
    // a frame still open at the commit counts as failed
    deferred_with({"open", "ok"});
    uint64_t gen = 0;
    CHECK(B.begin_owner(author_of("open"), ks("open"), 1, &gen) == KILN_OK);
    run_authors({"ok"});
    c = commit_with("");
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && state_of("open") == KILN_BOOT_STATE_EXCLUDED_CALLBACK);
    pass_line("BOOT-CALLBACK-EXCLUDED (native side: optional, required, open frame)", f0);

    // the host's reason for a failing frame goes into the CallbackFailed issue
    t_case = "callback-refusal";
    const int f1 = t_fail;
    deferred_with({"low", "ok"});
    KilnBootStageResultV1 r{};
    r.size = sizeof r;
    CHECK(B.stage(kHost, 1, ks("ir"), ks("refusal"), ks(R"({"reason":"x"})"), &r) == KILN_ERR_INVALID_ARGUMENT);  // not an author
    CHECK(B.begin_owner(author_of("low"), ks("low"), 1, &gen) == KILN_OK);
    CHECK(B.stage(author_of("low"), 1, ks("ir"), ks("refusal"), ks(R"({"why":"x"})"), &r) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.stage(author_of("low"), 1, ks("ir"), ks("refusal"), ks(R"({"reason":""})"), &r) == KILN_ERR_INVALID_ARGUMENT);
    const std::string why = "its boot definitions do not lower: talents/cold-talent: needs \"clients\": \"mod\"";
    CHECK(B.stage(author_of("low"), 1, ks("ir"), ks("refusal"), ks(json{{"reason", "first"}}.dump()), &r) == KILN_OK && r.ok == 1);
    CHECK(B.stage(author_of("low"), 1, ks("ir"), ks("refusal"), ks(json{{"reason", why}}.dump()), &r) == KILN_OK && r.ok == 1);
    CHECK(B.finish_owner(author_of("low"), 1, KILN_BOOT_FINISH_CALLBACK_FAILED) == KILN_OK);
    CHECK(B.stage(author_of("low"), 1, ks("ir"), ks("refusal"), ks(R"({"reason":"late"})"), &r) == KILN_OK && r.ok == 0 &&
          std::string(r.reason).rfind("PhaseClosed", 0) == 0);
    run_authors({"ok"});
    c = commit_with(envelope({"ok"}));
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && state_of("low") == KILN_BOOT_STATE_EXCLUDED_CALLBACK);
    uint32_t need = 0;
    CHECK(B.issues(1, nullptr, 0, sizeof(KilnBootIssueV1), &need) == KILN_ERR_BUFFER_TOO_SMALL && need >= 1);
    std::vector<KilnBootIssueV1> all(need);
    for (auto& i : all) i.size = sizeof i;
    CHECK(B.issues(1, all.data(), need, sizeof(KilnBootIssueV1), &need) == KILN_OK);
    const auto it = std::find_if(all.begin(), all.end(), [](const KilnBootIssueV1& i) { return std::string(i.mod_id) == "low"; });
    CHECK(it != all.end() && it->code == KILN_BOOT_ISSUE_CALLBACK_FAILED &&
          std::string(it->reason) == why + "; none of its definitions or files are in");
    pass_line("BOOT-CALLBACK-REASON the host's reason for a failing frame is the CallbackFailed issue's", f1);
}

void contract_cases() {
    const struct {
        Do act;
        const char* name;
        size_t destroyed;
    } cases[] = {{Do::Error, "a non-OK result", 2}, {Do::OkNoPlan, "ok without a plan", 2}, {Do::Throw, "a fault", 2},
                 {Do::OkWithError, "ok with an error code", 3}};
    for (const auto& k : cases) {
        t_case = std::string("contract-") + k.name;
        const int f0 = t_fail;
        deferred_with({"a"});
        run_authors({"a"});
        t_fake[2].act = k.act;
        const auto c = commit_with(envelope({"a"}));
        CHECK(c.status == KILN_BOOT_STATUS_ABORTED && no_plan_published());
        CHECK(events_with("destroy:").size() == k.destroyed);  // with an error code the collector's own plan goes too
        CHECK(state_of("a") == KILN_BOOT_STATE_GENERATION_ABORTED);
        CHECK(!kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits == std::vector<uint32_t>{0x4B01u});
        pass_line(std::string("BOOT-PREPARE-ATOMIC collector contract: ") + k.name, f0);
    }
}

void warning_case() {
    t_case = "warning";
    const int f0 = t_fail;
    deferred_with({"a"});
    run_authors({"a"});
    t_fake[3].act = Do::Warn;
    const auto c = commit_with(envelope({"a"}));
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && all_plans_published() && events_with("destroy:").empty());
    uint32_t need = 0;
    CHECK(B.issues(1, nullptr, 0, sizeof(KilnBootIssueV1), &need) == KILN_ERR_BUFFER_TOO_SMALL && need == 1);
    KilnBootIssueV1 is{};
    CHECK(B.issues(1, &is, 1, sizeof is, &need) == KILN_OK && (is.code & KILN_BOOT_ISSUE_WARNING) && is.size == sizeof is);
    CHECK(state_of("a") == KILN_BOOT_STATE_COMMITTED);
    CHECK(kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits.empty());
    pass_line("BOOT-WARNING (bit 31) does not abort", f0);
}

void missing_collector_cases() {
    t_case = "missing-collector";
    const int f0 = t_fail;
    // vfx does not register: mods.boot unavailable; an optional mod with vfx documents is dropped
    reset_boot();
    t_image.side = KILN_SIDE_SERVER;
    profile_with({{"a", true}, {"b", true}});
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    for (int i = 0; i < 7; ++i)
        if (i != 5) B.collector(50 + i, ks(kiln::boot_svc::kCollectors[i]), &fake_prepare, &t_fake[i]);  // all but vfx
    kiln::boot_svc::bound();
    CHECK(shown("mods.boot") && shown("mods.boot")->state == KILN_CAP_UNAVAILABLE &&
          shown("mods.boot")->reason == KILN_CAP_REASON_SERVICE_MISSING);
    run_authors({"a", "b"});
    json e = json::parse(envelope({"a", "b"}, {}, {"vfx"}));
    e["collectors"]["vfx"] = json::array({{{"owner", "b"}, {"key", "glow"}, {"document", json::object()}}});
    auto c = commit_with(e.dump());
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && state_of("b") == KILN_BOOT_STATE_REJECTED_PREPARE &&
          state_of("a") == KILN_BOOT_STATE_COMMITTED);
    uint64_t g = 7;
    CHECK(B.active_plan(ks("vfx"), &g) == nullptr && g == 0 && B.active_plan(ks("assets"), &g) && g == 1);
    CHECK(events_with("prepare:").size() == 6);  // dropped before anything prepared
    // the same for a required mod: the start stops
    reset_boot();
    profile_with({{"a", true}, {"b", "required"}});
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    for (int i = 0; i < 7; ++i)
        if (i != 5) B.collector(50 + i, ks(kiln::boot_svc::kCollectors[i]), &fake_prepare, &t_fake[i]);  // all but vfx
    kiln::boot_svc::bound();
    run_authors({"a", "b!"});
    c = commit_with(e.dump());
    CHECK(c.status == KILN_BOOT_STATUS_ABORTED && no_plan_published());
    CHECK(!kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits == std::vector<uint32_t>{0x4B01u});
    pass_line("BOOT-COLLECTOR-MISSING (mods.boot off, owner dropped or start stopped)", f0);
}

// S10: a collector reports that published content could not be applied. An optional mod: recorded, the start goes on.
// A required mod: the late hold writes the state and the process ends with the boot exit code.
void activation_fault_cases() {
    t_case = "activation-fault";
    const int f0 = t_fail;
    deferred_with({"opt", "req!"});
    // before anything is published there is nothing to fault
    CHECK(B.activation_fault(56, ks("opt"), ks("resourcePatches"), ks("xp"), ks("too early")) == KILN_ERR_UNAVAILABLE);
    run_authors({"opt", "req!"});
    const auto c = commit_with(envelope({"opt", "req!"}));
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED);
    CHECK(kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits.empty());
    kiln::boot_svc::late_hold(&fake_write_state, nullptr);
    // who may report, and about whom
    CHECK(B.activation_fault(999, ks("opt"), ks("resourcePatches"), ks("xp"), ks("x")) == KILN_ERR_INVALID_ARGUMENT);  // not a collector
    CHECK(B.activation_fault(0, ks("opt"), ks("resourcePatches"), ks("xp"), ks("x")) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.activation_fault(56, ks("nobody"), ks("resourcePatches"), ks("xp"), ks("x")) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.activation_fault(56, ks("opt"), ks("resourcePatches"), ks("xp"), ks("")) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(state_of("opt") == KILN_BOOT_STATE_COMMITTED && t_exits.empty());
    // an optional mod: an issue, its state, the phase status; no exit, and the plans stay published
    CHECK(B.activation_fault(56, ks("opt"), ks("resourcePatches"), ks("xp"), ks("the resource is not in this game build")) == KILN_OK);
    CHECK(state_of("opt") == KILN_BOOT_STATE_ACTIVATION_FAULT && state_of("req") == KILN_BOOT_STATE_COMMITTED);
    KilnBootCommitResultV1 st{};
    st.size = sizeof st;
    CHECK(B.status(&st) == KILN_OK && st.status == KILN_BOOT_STATUS_ACTIVATION_FAULT);
    CHECK(t_exits.empty() && t_held.empty());
    uint64_t g = 0;
    CHECK(B.active_plan(ks("assets"), &g) != nullptr && g == 1);
    json rep = kiln::boot_svc::report();
    bool named = false;
    for (const auto& i : rep["issues"])
        named |= i["code"] == "ActivationFault" && i["mod"] == "opt" && i["kind"] == "resourcePatches" && i["key"] == "xp" && i["phase"] == "activation";
    CHECK(named && rep["exitCode"].is_null());
    // a required mod: the state files are written, then the exit, once
    CHECK(B.activation_fault(56, ks("req"), ks("resourcePatches"), ks("cap"), ks("index 99 is past the array's 20 entries")) == KILN_OK);
    CHECK(t_late_exits == std::vector<uint32_t>{0x4B01u} && t_exits.empty() && t_held.size() == 1);  // never ExitProcess here
    CHECK(t_held.size() == 1 && t_held[0].find("req") != std::string::npos && t_held[0].find("index 99") != std::string::npos);
    CHECK(state_of("req") == KILN_BOOT_STATE_ACTIVATION_FAULT);
    rep = kiln::boot_svc::report();
    CHECK(rep["exitCode"] == 0x4B01);
    pass_line("BOOT-ACTIVATION-FAULT (optional: recorded, start goes on; required: late hold and exit 0x4B01)", f0);

    t_case = "activation-fault-required-dependent";
    const int f1 = t_fail;
    deferred_with({"opt", "middle", "need!", "keep"});
    run_authors({"opt", "middle", "need!", "keep"});
    const auto ir = envelope({"opt", "middle", "need!", "keep"}, {{"middle", {"opt"}}, {"need", {"middle"}}});
    CHECK(commit_with(ir).status == KILN_BOOT_STATUS_PUBLISHED);
    kiln::boot_svc::late_hold(&fake_write_state, nullptr);
    CHECK(B.activation_fault(56, ks("opt"), ks("resourcePatches"), ks("xp"), ks("MissingResource")) == KILN_OK);
    CHECK(state_of("middle") == KILN_BOOT_STATE_ACTIVATION_FAULT);
    CHECK(state_of("need") == KILN_BOOT_STATE_ACTIVATION_FAULT);
    CHECK(state_of("keep") == KILN_BOOT_STATE_COMMITTED);
    CHECK(t_late_exits == std::vector<uint32_t>{0x4B01u} && t_held.size() == 1);
    pass_line("BOOT-ACTIVATION-FAULT required transitive dependent stops the start", f1);
}

// kiln.boot stop_start (0.2.0-dev.29): a service stops the start the same way with a boot generation or without one,
// inside a collector's prepare or after the publication: one issue per mod, the stop line, the launcher's files, the
// caller's last word, then the late exit with the caller's code (never 0x4B01 for it, never "the start goes on").
void stop_start_safety_cases() {
    using namespace kiln::boot_svc;
    CHECK(sizeof(KilnBootApiV1) == 104);
    CHECK(offsetof(KilnBootApiV1, stop_start) == 96);
    t_case = "stop-start-live-world";
    reset_boot();
    for (uint32_t kind = 0; kind < KILN_WORLD_KINDS; ++kind) {
        t_worlds[kind] = 0x1000;
        CHECK(B.stop_start(5, ks("a"), ks("must preserve unsaved play"), 0x4B02u, nullptr, nullptr) == KILN_ERR_UNAVAILABLE);
        CHECK(!g_stopping && t_late_exits.empty() && g_issues.empty());
        t_worlds[kind] = 0;
    }
    // review round 3: once a world has run in this process (none present now: a client back at its main menu), the
    // start phase is over: refused too
    for (uint32_t kind = 0; kind < KILN_WORLD_KINDS; ++kind) {
        t_sessions[kind] = 1;
        CHECK(B.stop_start(5, ks("a"), ks("the start phase is over"), 0x4B02u, nullptr, nullptr) == KILN_ERR_UNAVAILABLE);
        CHECK(!g_stopping && t_late_exits.empty() && g_issues.empty());
        t_sessions[kind] = 0;
    }
    reset_boot();
    t_case = "stop-start-callback-fault";
    bool escaped = false;
    try {
        B.stop_start(5, ks("a"), ks("callback fault must not cancel stop"), 0x4B02u,
                     [](void*) { throw std::runtime_error("callback failed"); }, nullptr);
    } catch (...) { escaped = true; }
    CHECK(!escaped);
    CHECK(t_late_exits == std::vector<uint32_t>{0x4B02u});
    reset_boot();
    t_case = "stop-start-two-callers";
    std::atomic<bool> writing{false}, second_done{false};
    struct Race { std::atomic<bool>* writing; std::atomic<bool>* second_done; } race{&writing, &second_done};
    stop_writer([](void* user, const std::string&, const std::string&, uint32_t) {
        auto& r = *static_cast<Race*>(user);
        *r.writing = true;
        while (!r.second_done->load()) std::this_thread::yield();
    }, &race);
    KilnResult loser = KILN_OK;
    std::thread second([&] {
        while (!writing.load()) std::this_thread::yield();
        loser = B.stop_start(6, ks("b"), ks("second caller"), 0x4B03u, nullptr, nullptr);
        second_done = true;
    });
    CHECK(B.stop_start(5, ks("a"), ks("first caller"), 0x4B02u,
                      [](void* user) { *static_cast<KilnResult*>(user) = B.stop_start(5, ks("a"), ks("reentrant"), 0x4B04u, nullptr, nullptr); },
                      &loser) == KILN_OK);
    second.join();
    CHECK(loser == KILN_ERR_UNAVAILABLE);
    CHECK(t_late_exits == std::vector<uint32_t>{0x4B02u});
    reset_boot();
    t_case = "stop-start-callback-block";
    g_stop_timeout = std::chrono::milliseconds(10);
    static std::atomic<bool> timed_out{false};
    timed_out = false;
    g_exit_late = [](uint32_t) { timed_out = true; };
    CHECK(B.stop_start(5, ks("a"), ks("blocked callback must not cancel stop"), 0x4B02u,
                      [](void*) { while (!timed_out.load()) std::this_thread::yield(); }, nullptr) == KILN_OK);
    CHECK(timed_out);
    reset_boot();
    t_case = "stop-start-writer-fault";
    stop_writer([](void*, const std::string&, const std::string&, uint32_t) { throw std::runtime_error("disk"); }, nullptr);
    CHECK(B.stop_start(5, ks("a"), ks("disk failed"), 0x4B02u, nullptr, nullptr) == KILN_OK);
    CHECK(t_late_exits == std::vector<uint32_t>{0x4B02u});
}

void stop_start_cases() {
    using namespace kiln::boot_svc;
    t_case = "stop-start-plain";
    const int f0 = t_fail;
    reset_boot();
    t_image.side = KILN_SIDE_SERVER;
    profile_with({});
    kiln::boot_svc::decide(true, "");  // no boot mod: no deferred generation
    stop_writer(&fake_stop_state, nullptr);
    int said = 0;
    // nothing happens for a bad call
    CHECK(B.stop_start(0, ks("a"), ks("why"), 0x4B02u, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.stop_start(5, ks("a"), ks(""), 0x4B02u, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.stop_start(5, ks("a"), ks("why"), 0, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t_late_exits.empty() && t_stops.empty() && g_issues.empty());
    CHECK(B.stop_start(5, ks("roster-cap-test, other"), ks("kiln.knowledge: too many NPCs. Do not restart"), 0x4B02u, &fake_before_exit,
                       &said) == KILN_OK);
    CHECK(t_late_exits == std::vector<uint32_t>{0x4B02u} && t_exits.empty());  // the caller's code, the late way, once
    CHECK(said == 1 && t_events == (std::vector<std::string>{"stop-state", "before-exit"}));  // the files before the message
    CHECK(t_stops.size() == 1 && t_stops[0].find("boot: the start stops (exit code 0x4B02): kiln.knowledge: too many NPCs") == 0 &&
          t_stops[0].find("| kiln.knowledge: too many NPCs. Do not restart") != std::string::npos);
    json rep = report();
    CHECK(rep["exitCode"] == 0x4B02 && rep["status"].is_null() && rep["stop"]["code"] == 0x4B02 &&
          rep["stop"]["mods"] == json::array({"roster-cap-test", "other"}) && rep["stop"]["reason"] == "kiln.knowledge: too many NPCs. Do not restart");
    int stopped = 0;
    for (const auto& i : rep["issues"]) stopped += i["code"] == "StartStopped" && i["phase"] == "stop";
    CHECK(stopped == 2);
    // a second stop while the first ends the process: refused, nothing more
    CHECK(B.stop_start(5, ks(""), ks("again"), 0x4B03u, nullptr, nullptr) == KILN_ERR_UNAVAILABLE && t_late_exits.size() == 1);
    pass_line("BOOT-STOP-START without a boot generation (issues, stop line, files, then the message, exit 0x4B02 once)", f0);

    t_case = "stop-start-prepare";
    const int f1 = t_fail;
    deferred_with({"opt", "req!"});
    stop_writer(&fake_stop_state, nullptr);
    run_authors({"opt", "req!"});
    t_fake[4].act = Do::StopStart;  // the knowledge collector
    t_fake[4].blame = "opt";
    commit_with(envelope({"opt", "req!"}));
    // during PREPARING (activation_fault answers UNAVAILABLE there): the stop happens all the same
    CHECK(t_late_exits == std::vector<uint32_t>{0x4B02u} && t_exits.empty() && t_stops.size() == 1);
    CHECK(std::find(t_events.begin(), t_events.end(), "stop-returned") != t_events.end());
    rep = report();
    CHECK(rep["stop"]["code"] == 0x4B02 && rep["stop"]["mods"] == json::array({"opt"}) && rep["exitCode"] == 0x4B02);
    pass_line("BOOT-STOP-START inside a collector's prepare (a not required mod: still stopped, 0x4B02)", f1);

    t_case = "stop-start-published";
    const int f2 = t_fail;
    deferred_with({"opt", "req!"});
    stop_writer(&fake_stop_state, nullptr);
    run_authors({"opt", "req!"});
    CHECK(commit_with(envelope({"opt", "req!"})).status == KILN_BOOT_STATUS_PUBLISHED);
    CHECK(kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits.empty());
    late_hold(&fake_write_state, nullptr);
    for (const char* who : {"req", "opt"}) {  // a required mod and one that is not: the same stop, the same code
        g_stopping = false;
        g_exit_code = 0;
        t_late_exits.clear();
        t_stops.clear();
        t_held.clear();
        CHECK(B.stop_start(5, ks(who), ks("kiln.knowledge: too many NPCs"), 0x4B02u, nullptr, nullptr) == KILN_OK);
        CHECK(t_late_exits == std::vector<uint32_t>{0x4B02u} && t_stops.size() == 1 && t_held.empty());  // never 0x4B01
    }
    bool gone_on = false;
    for (const auto& l : t_log) gone_on |= l.find("the start goes on without it") != std::string::npos;
    CHECK(!gone_on);
    pass_line("BOOT-STOP-START after the publication (required and not: exit 0x4B02, never 'the start goes on')", f2);
}

// A boot mod that ran no OnBoot and is in no envelope (blocks files only) takes part all the same: a collector can refuse
// it by name (dropped, not an abort), the collectors get its process owner, and "required" holds for it.
void files_only_cases() {
    t_case = "files-only";
    const int f0 = t_fail;
    deferred_with({"data", "need!"});
    t_fake[6].act = Do::Refuse;  // the patches collector refuses "data" in the first round
    t_fake[6].act_round = 1;
    t_fake[6].blame = "data";
    const auto c = commit_with("");  // no author ran, no envelope
    CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && c.owner_count == 2);
    CHECK(state_of("data") == KILN_BOOT_STATE_REJECTED_PREPARE && state_of("need") == KILN_BOOT_STATE_COMMITTED);
    const json& ir = t_fake[0].seen.back();
    CHECK(ir["excluded"] == json::array({"data"}));
    CHECK(ir["owners"].size() == 1 && ir["owners"][0]["id"] == "need" && ir["owners"][0]["filesOnly"] == true &&
          ir["owners"][0]["owner"].is_number_unsigned() && ir["owners"][0]["owner"] != 0);
    CHECK(kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits.empty());
    kiln::boot_svc::late_hold(&fake_write_state, nullptr);
    CHECK(B.activation_fault(56, ks("need"), ks("resourcePatches"), ks("xp"), ks("no such resource")) == KILN_OK);
    CHECK(t_late_exits == std::vector<uint32_t>{0x4B01u} && t_held.size() == 1);  // required by its manifest alone
    pass_line("BOOT-FILES-ONLY (a boot mod of files takes part: dropped by name, owner given, required holds)", f0);
}

// ---- strict prepare for required participants (08 fix round, item 1) ----
// A collector shaped as the real ones (kiln_boot_collector.hpp): it reads each participant's entries (a document whose "bad" key
// says how it is broken: "file", "entry" or "load") and, through kiln::boot::entry_error, refuses a required participant at
// its first bad entry and skips the entry of an optional one (today's behaviour), keeping the rest.
std::map<std::string, std::vector<std::string>> t_kept;  // participant -> entry keys the strict fake kept (last prepare)
std::vector<kiln::boot::Input> t_strict_seen;
KilnResult KILN_CALL strict_prepare(void* user, const KilnBootPrepareInputV1* in, KilnBootPreparedV1* out, KilnBootIssueV1* issue) {
    auto& f = *static_cast<Fake*>(user);
    ++f.calls;
    t_events.push_back("prepare:" + std::string(kiln::boot_svc::kCollectors[f.index]));
    const kiln::boot::Input input = kiln::boot::parse(in);
    t_strict_seen.push_back(input);
    t_kept.clear();
    const char* coll = kiln::boot_svc::kCollectors[f.index];
    try {
        for (const auto& d : input.docs(coll)) {
            const std::string bad = d.document.is_object() ? d.document.value("bad", std::string()) : std::string();
            const std::string file = std::string(coll) + "/" + d.key + ".json";
            if (bad == "file" && kiln::boot::entry_error(input, d.owner, coll, file, file + ": not valid JSON")) continue;
            if (bad == "entry" && kiln::boot::entry_error(input, d.owner, coll, file, file + ": entries[1]: a bad GUID")) continue;
            if (bad == "load" && kiln::boot::entry_error(input, d.owner, coll, file, file + ": cannot be read (access denied)")) continue;
            t_kept[d.owner].push_back(d.key);
        }
    } catch (const kiln::boot::Refusal& r) {
        t_kept.clear();  // what was read before the refusal goes with it (the collector's own rollback)
        return kiln::boot::refuse(out, issue, r.mod, r.kind, r.key, r.what());
    }
    return kiln::boot::prepared(out, new Plan{f.index, f.calls}, &destroy_plan);
}

std::string strict_envelope(const std::vector<std::string>& ids, const char* coll, const std::string& bad_of, const std::string& bad) {
    json e = {{"schema", 1}, {"owners", json::array()}, {"collectors", json::object()}};
    for (auto id : ids) {
        if (id.back() == '!') id.pop_back();
        e["owners"].push_back({{"id", id}, {"roles", 1}, {"fingerprint", "00"}});
        e["collectors"][coll].push_back({{"owner", id}, {"key", "good"}, {"document", {{"x", 1}}}});
        if (id == bad_of) e["collectors"][coll].push_back({{"owner", id}, {"key", "broken"}, {"document", {{"bad", bad}}}});
    }
    return e.dump();
}

void strict_cases() {
    // the IR each prepare sees marks the required participants: authors by their role, files-only ones by their manifest
    {
        t_case = "strict-flag";
        const int f0 = t_fail;
        deferred_with({"req!", "opt", "data!"});  // "data" runs no OnBoot and is not in the envelope: files only, required
        run_authors({"req!", "opt"});
        const auto c = commit_with(envelope({"req!", "opt"}));
        CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED);
        const json& ir = t_fake[0].seen.back();
        std::map<std::string, json> req;
        for (const auto& o : ir["owners"]) req[o["id"].get<std::string>()] = o.value("required", json());
        CHECK(req["req"] == true && req["opt"] == false && req["data"] == true);
        const kiln::boot::Input in = [&] {
            const std::string s = ir.dump();
            KilnBootPrepareInputV1 p{};
            p.size = sizeof p;
            p.canonical_ir_json = KilnStr{s.data(), s.size()};
            return kiln::boot::parse(&p);
        }();
        CHECK(in.strict("req") && in.strict("data") && !in.strict("opt") && !in.strict("nobody"));
        // an optional participant's entry error is not thrown: the collector logs and skips it
        CHECK(kiln::boot::entry_error(in, "opt", "assets", "assets/assets.json", "why") == true);
        bool threw = false;
        try {
            kiln::boot::entry_error(in, "req", "assets", "assets/assets.json", "assets/assets.json: entries[2]: bad guid");
        } catch (const kiln::boot::Refusal& r) {
            threw = r.mod == "req" && r.kind == "assets" && r.key == "assets/assets.json" && std::string(r.what()).find("entries[2]") != std::string::npos;
        }
        CHECK(threw);
        // a participant named in the envelope that runs no OnBoot: "required" comes from its manifest
        deferred_with({"req!", "named!"});
        run_authors({"req!"});
        CHECK(commit_with(envelope({"req!", "named!"})).status == KILN_BOOT_STATUS_PUBLISHED);
        bool named = false;
        for (const auto& o : t_fake[0].seen.back()["owners"]) named |= o["id"] == "named" && o.value("required", false);
        CHECK(named);
        pass_line("BOOT-STRICT-FLAG required participants are marked in every prepare's IR (authors, envelope-only, files-only)", f0);
    }
    // per collector and per shape of bad entry: required stops the start naming the entry, optional publishes without it
    for (int at = 0; at < 7; ++at)
        for (const char* bad : {"file", "entry", "load"}) {
            const char* coll = kiln::boot_svc::kCollectors[at];
            t_case = std::string("strict-") + coll + "-" + bad;
            int f0 = t_fail;
            deferred_with({"req!", "keep"});
            t_fake[at] = Fake{};
            t_fake[at].index = at;
            kiln::boot_svc::g_collectors[at] = {true, static_cast<KilnOwner>(50 + at), &strict_prepare, &t_fake[at]};  // the real-shaped collector in this slot
            run_authors({"req!", "keep"});
            auto c = commit_with(strict_envelope({"req!", "keep"}, coll, "req", bad));
            CHECK(c.status == KILN_BOOT_STATUS_ABORTED && no_plan_published());
            CHECK(state_of("req") == KILN_BOOT_STATE_REJECTED_PREPARE && state_of("keep") == KILN_BOOT_STATE_GENERATION_ABORTED);
            CHECK(t_kept.empty());  // the refusing prepare rolled back what it had read
            std::vector<std::string> expect;  // every collector that prepared before it is destroyed, last first
            for (int i = at - 1; i >= 0; --i) expect.push_back("destroy:" + std::string(kiln::boot_svc::kCollectors[i]) + ":1");
            CHECK(events_with("destroy:") == expect);
            CHECK(!kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits == std::vector<uint32_t>{0x4B01u});
            const std::string file = std::string(coll) + "/broken.json";
            CHECK(t_held.size() == 1 && t_held[0].find("req: " + std::string(coll) + " " + file + ": collector " + coll + ": " + file) !=
                                            std::string::npos);
            CHECK(t_held.size() == 1 && t_held[0].find(std::string(bad) == "file" ? "not valid JSON" : std::string(bad) == "entry" ? "entries[1]" : "cannot be read") !=
                                            std::string::npos);
            if (t_fail != f0 && !t_held.empty()) std::printf("  stop line: %s\n", t_held[0].c_str());
            pass_line(std::string("BOOT-STRICT-REQUIRED ") + coll + " " + bad + ": the start stops naming the entry, nothing published", f0);

            t_case = std::string("lenient-") + coll + "-" + bad;
            f0 = t_fail;
            deferred_with({"opt", "keep"});
            kiln::boot_svc::g_collectors[at] = {true, static_cast<KilnOwner>(50 + at), &strict_prepare, &t_fake[at]};
            t_fake[at] = Fake{};
            t_fake[at].index = at;
            run_authors({"opt", "keep"});
            c = commit_with(strict_envelope({"opt", "keep"}, coll, "opt", bad));
            CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED && all_plans_published());
            CHECK(state_of("opt") == KILN_BOOT_STATE_COMMITTED && state_of("keep") == KILN_BOOT_STATE_COMMITTED);
            CHECK(t_kept["opt"] == std::vector<std::string>{"good"} && t_kept["keep"] == std::vector<std::string>{"good"});
            CHECK(kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits.empty());
            pass_line(std::string("BOOT-STRICT-OPTIONAL ") + coll + " " + bad + ": the entry is skipped, the rest published", f0);
        }
}

void not_committed_cases() {
    // Required content must stop the start even when the boot pipeline cannot be enabled.
    for (int off = 0; off < 4; ++off) {
        t_case = "required-boot-unavailable-" + std::to_string(off);
        const int f0 = t_fail;
        reset_boot();
        t_image.side = off == 3 ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER;
        t_config.clr = off != 1;
        profile_with({{"need", "required"}});
        server_rows(off != 2);
        if (off == 3)
            fake_report(0, ks("mods.boot.client"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY,
                        ks("game test pending: 08-boot.first-start-definitions"));
        kiln::boot_svc::decide(off != 0, "unverified build");
        CHECK(!kiln::boot_svc::g_deferred);
        CHECK(!kiln::boot_svc::after_clr(false, &fake_write_state, nullptr));
        CHECK(t_exits == std::vector<uint32_t>{0x4B01u} && t_held.size() == 1);
        CHECK(state_of("need") == KILN_BOOT_STATE_GENERATION_ABORTED);
        const auto rep = kiln::boot_svc::report();
        CHECK(rep["status"] == "aborted" && rep["exitCode"] == 0x4B01u);
        CHECK(!t_held.empty() && t_held.front().find("need") != std::string::npos);
        pass_line("BOOT-REQUIRED-UNAVAILABLE " + std::to_string(off), f0);
    }
    t_image.side = KILN_SIDE_SERVER;
    t_config.clr = true;
    for (const bool clr : {true, false}) {
        t_case = clr ? "not-committed" : "clr-down";
        const int f0 = t_fail;
        deferred_with({"a"});
        if (clr) run_authors({"a"});
        CHECK(!kiln::boot_svc::after_clr(clr, &fake_write_state, nullptr));
        CHECK(t_exits == std::vector<uint32_t>{0x4B01u} && no_plan_published());
        KilnBootCommitResultV1 st{};
        st.size = sizeof st;
        CHECK(B.status(&st) == KILN_OK && st.status == KILN_BOOT_STATUS_ABORTED);
        if (clr) CHECK(state_of("a") == KILN_BOOT_STATE_GENERATION_ABORTED);
        const json rep = kiln::boot_svc::report();
        bool named = false;
        for (const auto& i : rep["issues"]) named |= i["code"] == "NotCommitted";
        CHECK(named);
        pass_line(clr ? "BOOT-HOLD Kiln.Host never committed: exit 0x4B01" : "BOOT-HOLD .NET did not start: exit 0x4B01", f0);
    }
    // no deferred mode: after_clr lets the start go on whatever happened
    t_case = "not-deferred";
    const int f0 = t_fail;
    reset_boot();
    profile_with({{"a", nullptr}});
    server_rows(true);
    kiln::boot_svc::decide(true, "");
    CHECK(kiln::boot_svc::after_clr(false, &fake_write_state, nullptr) && t_exits.empty());
    pass_line("BOOT-NO-BOOT-PROFILE takes no hold path", f0);
}

void buffer_cases() {
    t_case = "buffers";
    const int f0 = t_fail;
    deferred_with({"a", "b"});
    run_authors({"a", "b"}, "a");  // one issue
    KilnBootStageResultV1 r{};
    r.size = sizeof r;
    CHECK(B.stage(author_of("b"), 1, ks("items"), ks("x"), ks("{}"), &r) == KILN_OK);  // closed: no issue
    uint32_t need = 0;
    CHECK(B.issues(1, nullptr, 0, sizeof(KilnBootIssueV1), &need) == KILN_ERR_BUFFER_TOO_SMALL && need == 1);
    CHECK(B.issues(1, nullptr, 0, sizeof(KilnBootIssueV1) - 1, &need) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.issues(1, nullptr, 0, sizeof(KilnBootIssueV1), nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.issues(2, nullptr, 0, sizeof(KilnBootIssueV1), &need) == KILN_OK && need == 0);  // another generation
    // two records needed, room for one: nothing written
    {
        KilnBootStageResultV1 r2{};
        r2.size = sizeof r2;
        uint64_t gen = 0;
        B.begin_owner(55, ks("c"), 1, &gen);
        B.stage(55, 1, ks("items"), ks("k"), ks(R"({"a":1})"), &r2);
        B.stage(55, 1, ks("items"), ks("k"), ks(R"({"a":2})"), &r2);  // DuplicateDefinition: a second issue
    }
    std::vector<uint8_t> buf(sizeof(KilnBootIssueV1) * 2 + 64, 0xCD);
    CHECK(B.issues(1, reinterpret_cast<KilnBootIssueV1*>(buf.data()), 1, sizeof(KilnBootIssueV1), &need) ==
              KILN_ERR_BUFFER_TOO_SMALL && need == 2);
    CHECK(std::all_of(buf.begin(), buf.end(), [](uint8_t b) { return b == 0xCD; }));
    // a larger stride: records `stride` apart, each with the v1 size, the gap untouched
    const uint32_t stride = sizeof(KilnBootIssueV1) + 32;
    std::vector<uint8_t> wide(stride * 2, 0xCD);
    CHECK(B.issues(1, reinterpret_cast<KilnBootIssueV1*>(wide.data()), 2, stride, &need) == KILN_OK && need == 2);
    KilnBootIssueV1 first{}, second{};
    std::memcpy(&first, wide.data(), sizeof first);
    std::memcpy(&second, wide.data() + stride, sizeof second);
    CHECK(first.size == sizeof first && first.code == KILN_BOOT_ISSUE_CALLBACK_FAILED && std::string(first.mod_id) == "a");
    CHECK(second.code == KILN_BOOT_ISSUE_DUPLICATE_DEFINITION && std::string(second.key) == "k");
    CHECK(std::all_of(wide.begin() + sizeof first, wide.begin() + stride, [](uint8_t b) { return b == 0xCD; }));
    // status and commit with too-small results write nothing
    KilnBootCommitResultV1 st{};
    std::memset(&st, 0xCD, sizeof st);
    st.size = 8;
    CHECK(B.status(&st) == KILN_ERR_INVALID_ARGUMENT && st.status == 0xCDCDCDCDu && st.generation == 0xCDCDCDCDCDCDCDCDull);
    pass_line("BOOT-BUFFERS too-small outputs write nothing", f0);
}

// ---- the offline game-data view over a boot snapshot (docs/kiln/modding/boot-gamedata.md) ----
// The test writes its own snapshot: invented names and values, nothing of the game's.
const std::string kSha = [] { std::string s; for (int i = 0; i < 32; ++i) s += "ab"; return s; }();
const std::string kVersion = "1287369|^/game38/test|2026-01-01T00:00:00Z";
const std::string kGuidItem = "0f8fad5b-d9cb-469f-a165-70867728950e", kGuidTemplate = "11111111-2222-4333-8444-555555555555",
                  kGuidRows = "99999999-8888-4777-8666-555555555555";

struct Snap {
    fs::path game, dir;
    std::string key;
    std::map<std::string, json> index;        // kind -> entries
    std::map<std::string, std::string> data;  // kind -> bytes
};

void write_text(const fs::path& f, const std::string& text) {
    fs::create_directories(f.parent_path());
    std::ofstream(f, std::ios::binary) << text;
}

std::string kfc_bytes(const std::string& magic, const std::string& version, uint32_t rel = 0x30) {
    std::string b(0x10 + rel, '\0');
    std::memcpy(b.data(), magic.data(), 4);
    const uint32_t len = static_cast<uint32_t>(version.size());
    std::memcpy(b.data() + 0x10, &rel, 4);
    std::memcpy(b.data() + 0x14, &len, 4);
    return b + version;
}

void add(Snap& s, const std::string& kind, const std::string& name, const std::string& value, const std::string& guid,
         const std::string& type, int part) {
    s.index[kind][name] = json::array({s.data[kind].size(), value.size(), guid, type, part});
    s.data[kind] += value;
}

// A game folder with an exe name, a .kfc and a finished snapshot of its key; the globals point at it.
Snap make_snapshot(const std::string& name) {
    Snap s;
    s.game = t_root / name;
    fs::remove_all(s.game);
    t_paths.exe = s.game / "enshrouded_server.exe";
    t_paths.data = s.game / "kiln" / "data";
    t_image.sha256 = kSha;
    write_text(s.game / "enshrouded_server.kfc", kfc_bytes("KFC4", kVersion));
    s.key = kiln::boot_gd::key_of(kSha, kVersion);
    s.dir = t_paths.data / "boot-gamedata" / s.key;
    for (const char* k : kiln::boot_gd::kKinds) s.index[k] = json::object(), s.data[k] = "";
    add(s, "items", "Test_Item_Logs", R"({"name":"Test_Item_Logs","stackSize":50,"tags":["wood","fuel"]})", kGuidItem, "1a2b3c4d", 0);
    add(s, "items", "Test.Item-2", R"(  {"name":"second"})", "0f8fad5b-d9cb-469f-a165-70867728950f", "1a2b3c4d", 3);
    add(s, "templates", "Test_Template_Trader", R"({"template":"trader","health":120.5})", kGuidTemplate, "0000beef", 0);
    add(s, "skills", "0x8efcc472", R"({"hash":2398930034,"cost":2})", kGuidRows, "00c0ffee", 0);
    add(s, "materials", "StoneRough", R"({"name":"StoneRough","hardness":3})", kGuidRows, "0000f00d", 1);
    add(s, "materials", "Cell12", R"({"hardness":1})", kGuidRows, "0000f00d", 1);
    return s;
}

void flush(const Snap& s, int format = 1, const std::string& key = "") {
    for (const char* k : kiln::boot_gd::kKinds) {
        write_text(s.dir / (std::string(k) + ".index.json"), json{{"format", 1}, {"kind", k}, {"entries", s.index.at(k)}}.dump());
        write_text(s.dir / (std::string(k) + ".data"), s.data.at(k));
    }
    write_text(s.dir / "index.json",
               json{{"format", format}, {"key", key.empty() ? s.key : key}, {"side", "server"}, {"exeSha256", kSha}, {"kfcVersion", kVersion},
                    {"counts", json::object()}, {"skipped", json::array({json{{"kind", "items"}, {"name", "Test_Item_Logs"}, {"reason", "duplicate name"}}})}}
                   .dump());
}

// index.json with the producer's checksums of the eight files (since the 08b review); `drop` leaves one name out
void add_checksums(const Snap& s, const std::string& drop = "") {
    json idx = json::parse(std::ifstream(s.dir / "index.json"));
    json sums = json::object();
    for (const char* k : kiln::boot_gd::kKinds)
        for (const char* ext : {".index.json", ".data"}) {
            const std::string name = std::string(k) + ext;
            if (name != drop) sums[name] = kiln::boot_gd::file_sha256(s.dir / name);
        }
    idx["checksums"] = sums;
    write_text(s.dir / "index.json", idx.dump());
}

// decide() with this folder, one author "a" with an open frame.
KilnOwner open_author() {
    deferred_with({"a", "b"});
    uint64_t gen = 0;
    const KilnOwner a = 41;
    B.begin_owner(a, ks("a"), 1, &gen);
    return a;
}

bool row_is(uint32_t state, const std::string& part) {
    const KilnCapRow* r = shown("mods.boot.game_data");
    return r && r->state == state && std::string(r->text.ptr, r->text.len).find(part) != std::string::npos;
}

// read_resource into a buffer of exactly the size it asks for: the result, or "" with *rc.
std::string read_all(KilnOwner a, const std::string& q, KilnResult* rc) {
    size_t need = 0;
    char none = 0x5A;
    *rc = B.read_resource(a, ks(q), &none, 1, &need);
    if (*rc != KILN_ERR_BUFFER_TOO_SMALL || none != 0x5A) return "";
    std::string out(need, '\x5A');
    size_t again = 777;
    *rc = B.read_resource(a, ks(q), out.data(), out.size(), &again);
    if (*rc != KILN_OK || again != 777 || out.back() != 0) return "";  // OK leaves *required alone; the NUL is the last byte
    out.pop_back();
    return out;
}

// resources.index.json + resources.data (kiln-bootsnap 2): `types` as the producer writes it, `data` the values
void write_resource_list(const Snap& s, const json& types, const std::string& data) {
    write_text(s.dir / "resources.index.json", json{{"format", 1}, {"kind", "resources"}, {"types", types}}.dump());
    write_text(s.dir / "resources.data", data);
}

void add_resource_checksums(const Snap& s) {
    json idx = json::parse(std::ifstream(s.dir / "index.json"));
    for (const char* name : {"resources.index.json", "resources.data"})
        if (fs::exists(s.dir / name)) idx["checksums"][name] = kiln::boot_gd::file_sha256(s.dir / name);
    write_text(s.dir / "index.json", idx.dump());
}

std::string hash_hex(const std::string& type) {
    char b[9];
    std::snprintf(b, sizeof b, "%08x", kiln::boot_gd::fnv1a32(type));
    return b;
}

void resource_list_cases() {
    t_case = "gamedata-resources";
    int f0 = t_fail;
    const auto saved_exe = t_paths.exe, saved_data = t_paths.data;
    const std::string saved_sha = t_image.sha256;
    KilnResult rc = KILN_OK;
    char buf[512];
    size_t need = 0;
    // the hash: FNV-1a 32 of the name's bytes, as tools/bootsnap kinds.fnv1a32
    CHECK(kiln::boot_gd::fnv1a32("") == 0x811C9DC5u && kiln::boot_gd::fnv1a32("a") == 0xe40c292cu);
    CHECK(kiln::boot_gd::type_name_ok("keen::SceneResource") && kiln::boot_gd::type_name_ok("keen::anim_graph::runtime_graph::AnimationGraphResource2_0"));
    CHECK(!kiln::boot_gd::type_name_ok("SceneResource") && !kiln::boot_gd::type_name_ok("keen::a/b") && !kiln::boot_gd::type_name_ok("keen::a-b") &&
          !kiln::boot_gd::type_name_ok("keen::" + std::string(155, 'x')) && kiln::boot_gd::type_name_ok("keen::" + std::string(154, 'x')));
    const std::string scene = hash_hex("keen::SceneResource"), item_t = hash_hex("keen::ItemInfo"), hidden = hash_hex("keen::Hidden");
    const std::string g1 = "a0000000-0000-4000-8000-000000000001", g2 = "a0000000-0000-4000-8000-000000000002",
                      g3 = "a0000000-0000-4000-8000-000000000003";
    const std::string v1 = R"({"name":"scene one","chunks":3})", v2 = R"({"sky":"none"})", vd = R"({"name":"duplicate"})";
    const std::string data = v1 + v2 + vd;
    const json types = {
        {"keen::SceneResource", {{"hash", scene}, {"entries", json::array({
            json::array({g2, 0, "", v1.size(), v2.size()}), json::array({g1, 1, "", 0, v1.size()}), json::array({g3, 0, "", -1, 0})})}}},
        {"keen::ItemInfo", {{"hash", item_t}, {"entries", json::array({
            json::array({kGuidItem, 0, "Zed_Item", -1, 0}), json::array({g3, 0, "Alpha", v1.size() + v2.size(), vd.size()}),
            json::array({g2, 0, "Zed_Item", -1, 0})})}}},
        {"0x" + hidden, {{"hash", hidden}, {"entries", json::array({json::array({g1, 0, "", -1, 0})})}}},
        {"keen::Empty", {{"hash", hash_hex("keen::Empty")}, {"entries", json::array()}}},
    };
    Snap s = make_snapshot("gd-reslist");
    add(s, "items", "Zed_Item", R"({"name":"Zed_Item"})", kGuidItem, item_t, 0);
    flush(s);
    write_resource_list(s, types, data);
    add_checksums(s);
    add_resource_checksums(s);
    KilnOwner a = open_author();
    CHECK(row_is(KILN_CAP_AVAILABLE, s.key));
    {
        // names:resources/<type>: the names (an unnamed resource by its GUID), every resource sorted by (name, GUID, part)
        const json sc = json::parse(read_all(a, "names:resources/keen::SceneResource", &rc), nullptr, false);
        CHECK(rc == KILN_OK && sc.value("resourceId", "") == "00000000-0000-0000-0000-000000000000" && sc.value("typeHash", "") == scene &&
              sc.value("part", -1) == 0);
        CHECK(sc["value"]["names"] == json::array({g1, g2, g3}));
        CHECK(sc["value"]["resources"] == json::parse(R"([{"resourceId":")" + g1 + R"(","part":1,"name":""},{"resourceId":")" + g2 +
                                                      R"(","part":0,"name":""},{"resourceId":")" + g3 + R"(","part":0,"name":""}])"));
        const json it = json::parse(read_all(a, "names:resources/keen::ItemInfo", &rc), nullptr, false);
        CHECK(rc == KILN_OK && it["value"]["names"] == json::array({"Alpha", "Zed_Item"}));  // distinct
        CHECK(it["value"]["resources"].size() == 3 && it["value"]["resources"][1]["resourceId"] == kGuidItem && it["value"]["resources"][2]["resourceId"] == g2);
        // a type the producer's reflection lacked: found by the name's hash
        const json hid = json::parse(read_all(a, "names:resources/keen::Hidden", &rc), nullptr, false);
        CHECK(rc == KILN_OK && hid.value("typeHash", "") == hidden && hid["value"]["names"] == json::array({g1}));
        // resource: for any type, by the hash or by the qualified name
        const json r1 = json::parse(read_all(a, "resource:" + g1 + "/" + scene + "/1", &rc), nullptr, false);
        CHECK(rc == KILN_OK && r1.value("resourceId", "") == g1 && r1.value("typeHash", "") == scene && r1.value("part", -1) == 1 &&
              r1["value"] == json::parse(v1));
        CHECK(json::parse(read_all(a, "resource:" + g1 + "/keen::SceneResource/1", &rc), nullptr, false) == r1 && rc == KILN_OK);
        CHECK(json::parse(read_all(a, "resource:" + g2 + "/keen::SceneResource/0", &rc), nullptr, false)["value"] == json::parse(v2));
        // an item: from items.data as before, by the hash or the name; a duplicate one from resources.data
        const json byname = json::parse(read_all(a, "item:Zed_Item", &rc), nullptr, false);
        CHECK(rc == KILN_OK && json::parse(read_all(a, "resource:" + kGuidItem + "/keen::ItemInfo/0", &rc), nullptr, false) == byname);
        CHECK(json::parse(read_all(a, "resource:" + g3 + "/keen::ItemInfo/0", &rc), nullptr, false)["value"] == json::parse(vd));
    }
    for (const std::string& q : std::vector<std::string>{"names:resources/keen::NoSuch", "names:resources/keen::Empty", "resource:" + g1 + "/keen::SceneResource/0",
                                                          "resource:" + g1 + "/keen::NoSuch/1", "resource:" + kGuidRows + "/00c0ffee/0"}) {
        need = 99;
        CHECK(B.read_resource(a, ks(q), buf, sizeof buf, &need) == KILN_ERR_NOT_FOUND && need == 99);
    }
    // listed without a value (not stored: a skipped line): unavailable
    CHECK(B.read_resource(a, ks("resource:" + g3 + "/keen::SceneResource/0"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
    for (const std::string& q : std::vector<std::string>{"names:resources/", "names:resources/SceneResource", "names:resources/keen::a-b",
                                                          "names:resources/keen::" + std::string(155, 'x'), "names:resource/keen::SceneResource",
                                                          "resource:" + g1 + "/SceneResource/1", "resource:" + g1 + "/keen::Scene.Resource/1",
                                                          "resource:" + g1 + "/keen::SceneResource/x"})
        CHECK(B.read_resource(a, ks(q), buf, sizeof buf, &need) == KILN_ERR_INVALID_ARGUMENT);
    pass_line("BOOT-GAMEDATA-RESOURCES names:resources/<type> lists every resource of a type; resource: reads any type by hash or qualified name", f0);

    // the reader directly: the result maximum and the budget count the list's value bytes
    f0 = t_fail;
    {
        kiln::boot_gd::Reader r;
        std::string why, out;
        size_t req = 0, vb = 0;
        CHECK(r.open(t_paths.data / "boot-gamedata", kSha, t_paths.exe.parent_path() / "enshrouded_server.kfc", &why));
        CHECK(r.read("names:resources/keen::SceneResource", 1 << 20, 1 << 20, 1 << 20, &out, &req, &vb, &why) == KILN_OK && vb > 0 &&
              out.size() == vb + out.find("\"value\":") + 9);
        CHECK(r.read("names:resources/keen::SceneResource", 1 << 20, vb + 40, 1 << 20, &out, &req, &vb, &why) == KILN_ERR_UNAVAILABLE &&
              why.find("larger than one result") != std::string::npos);
        CHECK(r.read("names:resources/keen::SceneResource", 1 << 20, 1 << 20, 10, &out, &req, &vb, &why) == KILN_ERR_UNAVAILABLE &&
              why.find("budget") != std::string::npos);
        // let go after the generation (review nit): a later read loads the list again, the same
        r.release_resource_list();
        CHECK(r.read("names:resources/keen::SceneResource", 1 << 20, 1 << 20, 1 << 20, &out, &req, &vb, &why) == KILN_OK && vb > 0);
        // an older snapshot (no checksums, no list): other keys serve, names:resources says what to run
        flush(s);
        fs::remove(s.dir / "resources.index.json");
        fs::remove(s.dir / "resources.data");
        CHECK(r.open(t_paths.data / "boot-gamedata", kSha, t_paths.exe.parent_path() / "enshrouded_server.kfc", &why));
        CHECK(r.read("names:resources/keen::SceneResource", 1 << 20, 1 << 20, 1 << 20, &out, &req, &vb, &why) == KILN_ERR_UNAVAILABLE &&
              why.find("predates the resource list") != std::string::npos && why.find("--force") != std::string::npos);
        CHECK(r.read("resource:" + g1 + "/keen::SceneResource/1", 1 << 20, 1 << 20, 1 << 20, &out, &req, &vb, &why) == KILN_ERR_UNAVAILABLE &&
              why.find("predates the resource list") != std::string::npos);
        CHECK(r.read("item:Zed_Item", 1 << 20, 1 << 20, 1 << 20, &out, &req, &vb, &why) == KILN_OK);
        // an item or template that is not there is known without the list: not found (review)
        char th[9];
        std::snprintf(th, sizeof th, "%08x", kiln::boot_gd::fnv1a32("keen::ecs::TemplateResource"));
        CHECK(r.read("resource:00000000-0000-0000-0000-0000000000ff/keen::ecs::TemplateResource/0", 1 << 20, 1 << 20, 1 << 20, &out, &req, &vb, &why) ==
              KILN_ERR_NOT_FOUND);
        CHECK(r.read("resource:00000000-0000-0000-0000-0000000000ff/" + std::string(th) + "/0", 1 << 20, 1 << 20, 1 << 20, &out, &req, &vb, &why) ==
              KILN_ERR_NOT_FOUND);
        CHECK(r.read("resource:00000000-0000-0000-0000-0000000000ff/keen::ItemInfo/0", 1 << 20, 1 << 20, 1 << 20, &out, &req, &vb, &why) ==
              KILN_ERR_NOT_FOUND);
        // with checksums of the eight, none of the list: the same
        add_checksums(s);
        a = open_author();
        CHECK(row_is(KILN_CAP_AVAILABLE, s.key));
        CHECK(B.read_resource(a, ks("names:resources/keen::SceneResource"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
        CHECK(json::parse(read_all(a, "item:Zed_Item", &rc), nullptr, false)["value"]["name"] == "Zed_Item" && rc == KILN_OK);
    }
    pass_line("BOOT-GAMEDATA-RESOURCES-OLD a snapshot without the resource list serves every other key; the list's answers respect the result max and budget", f0);

    // listed but missing, or a checksum that does not match: the snapshot is damaged
    f0 = t_fail;
    {
        flush(s);
        write_resource_list(s, types, data);
        add_checksums(s);
        add_resource_checksums(s);
        fs::remove(s.dir / "resources.data");
        a = open_author();
        CHECK(row_is(KILN_CAP_UNAVAILABLE, "damaged: index.json lists resources.data, which is missing"));
        write_resource_list(s, types, data + " ");
        a = open_author();
        CHECK(row_is(KILN_CAP_UNAVAILABLE, "damaged: resources.data does not match its checksum"));
        CHECK(B.read_resource(a, ks("item:Zed_Item"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
        // an entry pointing outside resources.data is refused, never read out of range
        json bad = types;
        bad["keen::SceneResource"]["entries"][0][3] = 1000;
        write_resource_list(s, bad, data);
        add_resource_checksums(s);
        a = open_author();
        CHECK(row_is(KILN_CAP_AVAILABLE, s.key));
        CHECK(B.read_resource(a, ks("resource:" + g2 + "/keen::SceneResource/0"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
        // a list that is not format 1 breaks names:resources (and says so each time), not the other keys
        write_text(s.dir / "resources.index.json", R"({"format":1,"kind":"resources","types":{"keen::X":{"hash":"zz","entries":[]}}})");
        add_resource_checksums(s);
        a = open_author();
        CHECK(B.read_resource(a, ks("names:resources/keen::X"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
        CHECK(B.read_resource(a, ks("names:resources/keen::X"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
        CHECK(json::parse(read_all(a, "item:Zed_Item", &rc), nullptr, false)["value"]["name"] == "Zed_Item" && rc == KILN_OK);
    }
    pass_line("BOOT-GAMEDATA-RESOURCES-DAMAGED a listed list file that is missing or does not match makes the snapshot not ready", f0);
    t_paths.exe = saved_exe, t_paths.data = saved_data;
    t_image.sha256 = saved_sha;
}

void gamedata_cases() {
    t_case = "gamedata";
    int f0 = t_fail;
    const auto saved_exe = t_paths.exe, saved_data = t_paths.data;
    const std::string saved_sha = t_image.sha256;
    KilnResult rc = KILN_OK;
    char buf[512];
    size_t need = 0;

    // the key: SHA-256 against known digests (computed with another implementation)
    {
        const auto d = kiln::boot_gd::sha256("abc");
        CHECK(d[0] == 0xba && d[1] == 0x78 && d[31] == 0xad);
        CHECK(kiln::boot_gd::key_of(kSha, kVersion) == "850a133514bf750c14e4997cf509ce50");
        CHECK(kiln::boot_gd::key_of(kSha, kVersion + "x") != kiln::boot_gd::key_of(kSha, kVersion));
        const std::string block(200, 'q');  // more than one block, and a length that pads into a second one
        CHECK(kiln::boot_gd::sha256(block) != kiln::boot_gd::sha256(block.substr(1)));
    }
    pass_line("BOOT-GAMEDATA-KEY the key is SHA-256 over the exe hash, a newline and the kfc version", f0);

    // the files' checksums: the streaming hash, a snapshot that matches, one damaged byte, an incomplete checksum list,
    // and an older snapshot without checksums (read as before)
    f0 = t_fail;
    {
        kiln::boot_gd::Sha256 h;
        const std::string a7(7, 'a');
        for (int i = 0; i < 1000000 / 7; ++i) h.update(a7);
        h.update(std::string(1000000 % 7, 'a'));
        CHECK(kiln::boot_gd::hex_of(h.final()) == "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0");  // FIPS 180-2
        CHECK(kiln::boot_gd::hex_of(kiln::boot_gd::sha256("")) == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        CHECK(kiln::boot_gd::hex_of(kiln::boot_gd::Sha256().update(nullptr, 0).final()) ==
              "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        CHECK(kiln::boot_gd::hex_of(kiln::boot_gd::sha256("abc")) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        // FIPS 180-4 56-byte (crosses the 55/56 padding boundary) and 112-byte vectors
        CHECK(kiln::boot_gd::hex_of(kiln::boot_gd::sha256("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq")) ==
              "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1");
        CHECK(kiln::boot_gd::hex_of(kiln::boot_gd::sha256(
                  "abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu")) ==
              "cf5b16a778af8380036ce59e7b0492370b249b11e8f07a51afac45037afee9d1");
    }
    {
        // the processor's SHA instructions and the portable form give the same state, for any number of blocks at any address,
        // and every length around the 55/56/63/64 padding boundaries gives the same hash in portable form and when split into pieces
        namespace sb = kiln::sha256_blocks;
        std::vector<uint8_t> data(64 * 40 + 16);
        uint32_t seed = 33;
        for (auto& b : data) seed = seed * 1664525u + 1013904223u, b = static_cast<uint8_t>(seed >> 16);
#if defined(KILN_SHA256_X86)
        const bool here = sb::has_x86();
        std::printf("  sha256: this processor %s SHA instructions\n", here ? "has" : "has no");
        for (size_t blocks = 0; here && blocks <= 40; ++blocks)
            for (size_t at = 0; at < 16; at += 5) {
                uint32_t a[8] = {1, 2, 3, 4, 5, 6, 7, 0x89abcdef}, b[8] = {1, 2, 3, 4, 5, 6, 7, 0x89abcdef};
                sb::portable(a, data.data() + at, blocks);
                sb::x86(b, data.data() + at, blocks);
                CHECK(std::memcmp(a, b, sizeof a) == 0);
            }
#endif
        auto portable_hex = [](const uint8_t* p, size_t n) {
            std::vector<uint8_t> pad(p, p + n);
            pad.push_back(0x80);
            while (pad.size() % 64 != 56) pad.push_back(0);
            const uint64_t bits = static_cast<uint64_t>(n) * 8;
            for (int i = 0; i < 8; ++i) pad.push_back(static_cast<uint8_t>(bits >> (56 - i * 8)));
            uint32_t st[8] = {0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19};
            sb::portable(st, pad.data(), pad.size() / 64);
            std::array<uint8_t, 32> out{};
            for (int i = 0; i < 8; ++i)
                for (int j = 0; j < 4; ++j) out[static_cast<size_t>(i * 4 + j)] = static_cast<uint8_t>(st[i] >> (24 - j * 8));
            return kiln::boot_gd::hex_of(out);
        };
        for (size_t len = 0; len <= 135; ++len) {
            const size_t at = len % 15;
            const std::string_view slice(reinterpret_cast<const char*>(data.data() + at), len);
            const std::string ref = portable_hex(data.data() + at, len);
            CHECK(kiln::boot_gd::hex_of(kiln::boot_gd::sha256(slice)) == ref);
            for (size_t cut : {0u, 1u, 55u, 56u, 63u, 64u}) {
                if (cut > len) continue;
                kiln::boot_gd::Sha256 h;
                h.update(slice.substr(0, cut)).update(slice.substr(cut));
                CHECK(kiln::boot_gd::hex_of(h.final()) == ref);
            }
        }
        const std::string_view text(reinterpret_cast<const char*>(data.data()), data.size());
        const std::string whole = kiln::boot_gd::hex_of(kiln::boot_gd::sha256(text));
        CHECK(whole == portable_hex(data.data(), data.size()));
        for (size_t piece : {1u, 7u, 55u, 56u, 63u, 64u, 65u, 128u, 1000u}) {
            kiln::boot_gd::Sha256 h;
            for (size_t i = 0; i < text.size(); i += piece) h.update(text.substr(i, piece));
            CHECK(kiln::boot_gd::hex_of(h.final()) == whole);
        }
    }
    {
        Snap c = make_snapshot("gd-sums");
        flush(c);
        add_checksums(c);
        KilnOwner ca = open_author();
        CHECK(row_is(KILN_CAP_AVAILABLE, c.key));
        const json item = json::parse(read_all(ca, "item:Test_Item_Logs", &rc), nullptr, false);
        CHECK(rc == KILN_OK && item["value"].value("stackSize", 0) == 50);
        // one byte of items.data changed (50 -> 57), the marker as it was: not ready, nothing served
        std::string bytes = c.data.at("items");
        bytes.replace(bytes.find("\"stackSize\":50"), 14, "\"stackSize\":57");
        write_text(c.dir / "items.data", bytes);
        ca = open_author();
        CHECK(row_is(KILN_CAP_UNAVAILABLE, "damaged: items.data does not match its checksum"));
        need = 99;
        CHECK(B.read_resource(ca, ks("item:Test_Item_Logs"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE && need == 99);
        CHECK(B.read_resource(ca, ks("template:Test_Template_Trader"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
        // a checksum list that leaves a file out is damaged too
        flush(c);
        add_checksums(c, "skills.data");
        ca = open_author();
        CHECK(row_is(KILN_CAP_UNAVAILABLE, "damaged: index.json has no valid checksum of skills.data"));
        // an older snapshot without checksums: read as before
        flush(c);
        ca = open_author();
        CHECK(row_is(KILN_CAP_AVAILABLE, c.key));
        CHECK(json::parse(read_all(ca, "item:Test_Item_Logs", &rc), nullptr, false)["value"].value("stackSize", 0) == 50 && rc == KILN_OK);

        // Background check lifecycle: between decide() and bound() a checksummed snapshot is PENDING (never transiently AVAILABLE
        // while still unchecked), a read attempted before bound() still verifies and refuses a damaged snapshot, and bound()
        // publishes AVAILABLE or UNAVAILABLE.
        flush(c);
        add_checksums(c);
        reset_boot();
        t_image.side = KILN_SIDE_SERVER;
        t_config.clr = true;
        profile_with({{"a", json(true)}});
        server_rows(true);
        kiln::boot_svc::decide(true, "");
        CHECK(row_is(KILN_CAP_PENDING, "checking"));
        kiln::boot_svc::bound();
        CHECK(row_is(KILN_CAP_AVAILABLE, c.key));

        // Damaged checksummed snapshot: PENDING before bound(), a read before bound() cannot see unchecked bytes, and bound() flips to UNAVAILABLE.
        bytes = c.data.at("items");
        bytes.replace(bytes.find("\"stackSize\":50"), 14, "\"stackSize\":59");
        write_text(c.dir / "items.data", bytes);
        reset_boot();
        t_image.side = KILN_SIDE_SERVER;
        t_config.clr = true;
        profile_with({{"a", json(true)}});
        server_rows(true);
        kiln::boot_svc::decide(true, "");
        CHECK(row_is(KILN_CAP_PENDING, "checking"));
        {
            uint64_t gen = 0;
            CHECK(B.begin_owner(49, ks("a"), 1, &gen) == KILN_OK);
            need = 99;
            CHECK(B.read_resource(49, ks("item:Test_Item_Logs"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE && need == 99);
        }
        kiln::boot_svc::bound();
        CHECK(row_is(KILN_CAP_UNAVAILABLE, "damaged: items.data does not match its checksum"));

        // Repeated decide() while a check may still be running finishes cleanly without racing open().
        flush(c);
        add_checksums(c);
        reset_boot();
        t_image.side = KILN_SIDE_SERVER;
        t_config.clr = true;
        profile_with({{"a", json(true)}});
        server_rows(true);
        kiln::boot_svc::decide(true, "");
        kiln::boot_svc::decide(true, "");
        kiln::boot_svc::bound();
        CHECK(row_is(KILN_CAP_AVAILABLE, c.key));

        // Snapshot without checksums stays AVAILABLE right after decide() (no background check needed).
        flush(c);
        reset_boot();
        t_image.side = KILN_SIDE_SERVER;
        t_config.clr = true;
        profile_with({{"a", json(true)}});
        server_rows(true);
        kiln::boot_svc::decide(true, "");
        CHECK(row_is(KILN_CAP_AVAILABLE, c.key));
        kiln::boot_svc::bound();
        CHECK(row_is(KILN_CAP_AVAILABLE, c.key));

        // Commit without bound() still finishes a running snapshot check and publishes its final state.
        flush(c);
        add_checksums(c);
        reset_boot();
        t_image.side = KILN_SIDE_SERVER;
        t_config.clr = true;
        profile_with({{"a", json(true)}});
        server_rows(true);
        kiln::boot_svc::decide(true, "");
        CHECK(row_is(KILN_CAP_PENDING, "checking"));
        for (int i = 0; i < 7; ++i)
            B.collector(50 + i, ks(kiln::boot_svc::kCollectors[i]), &fake_prepare, &t_fake[i]);
        const auto cr = commit_with(envelope({}));
        CHECK(cr.status == KILN_BOOT_STATUS_PUBLISHED);
        CHECK(row_is(KILN_CAP_AVAILABLE, c.key));
    }
    pass_line("BOOT-GAMEDATA-CHECKSUMS a file that does not match index.json's checksum makes the snapshot not ready; no checksums: read as before", f0);

    // a matching snapshot: the row, and each query form found and not found
    f0 = t_fail;
    Snap s = make_snapshot("gd-match");
    // names:templates/<component>: a template with the component, and one whose component's data nests a variant of that type
    add(s, "templates", "Test_Template_Zone", R"({"name":"zone","components":[{"$type":"Health","points":5},{"$type":"PickupItemZone","radius":2},null]})",
        "6f9619ff-8b86-d011-b42d-00c04fc964ff", "0000beef", 0);
    add(s, "templates", "Test_Template_Zz_Nested", R"({"name":"nested","components":[{"$type":"Spawner","spawn":{"$type":"PickupItemZone"}}]})",
        "6f9619ff-8b86-d011-b42d-00c04fc964fe", "0000beef", 0);
    flush(s);
    KilnOwner a = open_author();
    CHECK(row_is(KILN_CAP_AVAILABLE, s.key));
    {
        const json item = json::parse(read_all(a, "item:Test_Item_Logs", &rc), nullptr, false);
        CHECK(rc == KILN_OK && item.is_object() && item.size() == 4);
        CHECK(item.value("resourceId", "") == kGuidItem && item.value("typeHash", "") == "1a2b3c4d" && item.value("part", -1) == 0);
        CHECK(item.contains("value") && item["value"] == json::parse(R"({"name":"Test_Item_Logs","stackSize":50,"tags":["wood","fuel"]})"));
        const json second = json::parse(read_all(a, "item:Test.Item-2", &rc), nullptr, false);
        CHECK(rc == KILN_OK && second.value("part", -1) == 3 && second["value"].value("name", "") == "second");
        const json tpl = json::parse(read_all(a, "template:Test_Template_Trader", &rc), nullptr, false);
        CHECK(rc == KILN_OK && tpl.value("resourceId", "") == kGuidTemplate && tpl["value"].value("health", 0.0) == 120.5);
        const json skill = json::parse(read_all(a, "skill:0x8EFCC472", &rc), nullptr, false);  // the digits are lower-cased
        CHECK(rc == KILN_OK && skill.value("typeHash", "") == "00c0ffee" && skill["value"].value("cost", 0) == 2);
        const json mat = json::parse(read_all(a, "material:StoneRough", &rc), nullptr, false);
        CHECK(rc == KILN_OK && mat.value("part", -1) == 1 && mat["value"].value("hardness", 0) == 3);
        const json cell = json::parse(read_all(a, "material:Cell12", &rc), nullptr, false);
        CHECK(rc == KILN_OK && cell["value"].value("hardness", 0) == 1);
        // resource: over the item and template indexes, the type hash in either case
        const json by_item = json::parse(read_all(a, "resource:" + kGuidItem + "/1A2B3C4D/0", &rc), nullptr, false);
        CHECK(rc == KILN_OK && by_item == item);
        const json by_tpl = json::parse(read_all(a, "resource:" + kGuidTemplate + "/0000beef/0", &rc), nullptr, false);
        CHECK(rc == KILN_OK && by_tpl == tpl);
        // names:<kind>: what one kind's index holds, sorted
        const json item_names = json::parse(read_all(a, "names:items", &rc), nullptr, false);
        CHECK(rc == KILN_OK && item_names["value"]["names"] == json::parse(R"(["Test.Item-2","Test_Item_Logs"])"));
        const json tpl_names = json::parse(read_all(a, "names:templates", &rc), nullptr, false);
        CHECK(rc == KILN_OK && tpl_names["value"]["names"].is_array() && tpl_names["value"]["names"].size() >= 1 &&
              tpl_names["value"]["names"][0] == "Test_Template_Trader");
        // names:templates/<component>: only templates whose record has that component type
        const json none = json::parse(read_all(a, "names:templates/NoSuchComponent", &rc), nullptr, false);
        CHECK(rc == KILN_OK && none["value"]["names"].is_array() && none["value"]["names"].empty());
        // the template's own components only: a variant nested in a component's data is not one
        const json zone = json::parse(read_all(a, "names:templates/PickupItemZone", &rc), nullptr, false);
        CHECK(rc == KILN_OK && zone["value"]["names"] == json::parse(R"(["Test_Template_Zone"])"));
        const json zone_again = json::parse(read_all(a, "names:templates/PickupItemZone", &rc), nullptr, false);
        CHECK(rc == KILN_OK && zone_again == zone);  // answered from memory
        const json spawner = json::parse(read_all(a, "names:templates/Spawner", &rc), nullptr, false);
        CHECK(rc == KILN_OK && spawner["value"]["names"] == json::parse(R"(["Test_Template_Zz_Nested"])"));
        // the type's name exactly: a prefix of it is another type
        const json prefix = json::parse(read_all(a, "names:templates/PickupItem", &rc), nullptr, false);
        CHECK(rc == KILN_OK && prefix["value"]["names"].empty());
    }
    for (const std::string& q : std::vector<std::string>{"item:Test_Item_Missing", "item:test_item_logs", "template:Test_Item_Logs", "skill:0x00000001",
                                "material:Cell13", "material:Test_Item_Logs"}) {
        need = 99;
        CHECK(B.read_resource(a, ks(q), buf, sizeof buf, &need) == KILN_ERR_NOT_FOUND && need == 99);
    }
    // outside the grammar: refused before any index is touched, also with a snapshot
    // a resource that is no item or template, in a snapshot without the resource list (kiln-bootsnap 1): unavailable
    for (const std::string& q : std::vector<std::string>{"resource:" + kGuidRows + "/00c0ffee/0", "resource:" + kGuidItem + "/1a2b3c4d/1",
                                                          "resource:" + kGuidItem + "/1a2b3c4e/0"})
        CHECK(B.read_resource(a, ks(q), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
    CHECK(B.read_resource(a, ks("names:resources/keen::SceneResource"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
    for (const char* q : {"item:", "item:../index", "item:a/b", "skill:8efcc472", "npc:Fisher", "items:Test_Item_Logs", "names:", "names:npcs", "names:items/Health", "names:templates/", "names:templates/a-b",
                          "resource:" "0F8FAD5B-D9CB-469F-A165-70867728950E/1a2b3c4d/0", "index.json", ""})
        CHECK(B.read_resource(a, ks(q), buf, sizeof buf, &need) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.read_resource(a, ks("item:Test_Item_Logs"), buf, sizeof buf, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.read_resource(a, ks("item:Test_Item_Logs"), nullptr, 64, &need) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(B.read_resource(999, ks("item:Test_Item_Logs"), buf, sizeof buf, &need) == KILN_ERR_INVALID_ARGUMENT);
    pass_line("BOOT-GAMEDATA-QUERIES the five query forms, found and not found, over a matching snapshot", f0);

    // BUFFER_TOO_SMALL sets *required and writes nothing; one byte less than required is still too small; then success
    f0 = t_fail;
    {
        std::memset(buf, 0x5A, sizeof buf);
        need = 0;
        CHECK(B.read_resource(a, ks("material:Cell12"), buf, 8, &need) == KILN_ERR_BUFFER_TOO_SMALL && need > 8);
        CHECK(std::all_of(buf, buf + sizeof buf, [](char c) { return c == 0x5A; }));
        const size_t want = need;
        need = 0;
        CHECK(B.read_resource(a, ks("material:Cell12"), buf, want - 1, &need) == KILN_ERR_BUFFER_TOO_SMALL && need == want);
        CHECK(std::all_of(buf, buf + sizeof buf, [](char c) { return c == 0x5A; }));
        CHECK(B.read_resource(a, ks("material:Cell12"), nullptr, 0, &need) == KILN_ERR_BUFFER_TOO_SMALL && need == want);
        need = 5;
        CHECK(B.read_resource(a, ks("material:Cell12"), buf, want, &need) == KILN_OK && need == 5);
        CHECK(std::strlen(buf) == want - 1 && buf[want] == 0x5A);
        CHECK(std::string(buf) == R"({"resourceId":")" + kGuidRows + R"(","typeHash":"0000f00d","part":1,"value":{"hardness":1}})");
    }
    pass_line("BOOT-GAMEDATA-BUFFER too small sets required and writes nothing, then the exact size succeeds", f0);

    // a closed frame reads nothing; an author that never began is not an author
    f0 = t_fail;
    CHECK(B.finish_owner(a, 1, KILN_BOOT_FINISH_ACCEPT) == KILN_OK);
    CHECK(B.read_resource(a, ks("item:Test_Item_Logs"), buf, sizeof buf, &need) == KILN_ERR_REVOKED);
    pass_line("BOOT-GAMEDATA-FRAME a closed frame is refused with a snapshot too", f0);

    // no snapshot, for each test of the contract: the row says which, and nothing is read
    f0 = t_fail;
    auto refused = [&](const std::string& why) {
        const KilnOwner o = open_author();
        need = 99;
        const bool off = B.read_resource(o, ks("item:Test_Item_Logs"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE && need == 99;
        return off && row_is(KILN_CAP_UNAVAILABLE, "kiln boot-snapshot --game <dir>") && row_is(KILN_CAP_UNAVAILABLE, why);
    };
    s = make_snapshot("gd-none");  // no directory at all
    CHECK(refused("no snapshot directory " + s.key));
    s = make_snapshot("gd-otherkey");  // a finished snapshot of another build beside it: never opened
    {
        Snap other = s;
        other.key = kiln::boot_gd::key_of(kSha, kVersion + "-other");
        other.dir = t_paths.data / "boot-gamedata" / other.key;
        flush(other);
        CHECK(refused("no snapshot directory " + s.key));
    }
    s = make_snapshot("gd-wrongkey");  // the right directory name, an index.json of another key
    flush(s, 1, kiln::boot_gd::key_of(kSha, kVersion + "-other"));
    CHECK(refused("names another key"));
    s = make_snapshot("gd-noindex");
    flush(s);
    fs::remove(s.dir / "index.json");
    CHECK(refused("no index.json"));
    for (const char* missing : {"items.data", "templates.index.json", "skills.data", "materials.index.json"}) {
        s = make_snapshot("gd-missing");
        flush(s);
        fs::remove(s.dir / missing);
        CHECK(refused(std::string("has no ") + missing));
    }
    s = make_snapshot("gd-format2");
    flush(s, 2);
    CHECK(refused("format is not 1"));
    s = make_snapshot("gd-badjson");
    flush(s);
    write_text(s.dir / "index.json", "[1]");
    CHECK(refused("not a JSON object"));
    // the kfc: short, not KFC4, a version string outside the 64 KiB read, no file; and an unknown exe hash
    s = make_snapshot("gd-kfc-short");
    flush(s);
    write_text(s.game / "enshrouded_server.kfc", "KFC4\x01\x02");
    CHECK(refused("shorter than its header"));
    s = make_snapshot("gd-kfc-magic");
    flush(s);
    write_text(s.game / "enshrouded_server.kfc", kfc_bytes("KFC3", kVersion));
    CHECK(refused("does not start with KFC4"));
    s = make_snapshot("gd-kfc-far");
    flush(s);
    write_text(s.game / "enshrouded_server.kfc", kfc_bytes("KFC4", kVersion, 70000));
    CHECK(refused("outside its first 64 KiB"));
    {
        std::string cut = kfc_bytes("KFC4", kVersion);
        cut.pop_back();  // the string's last byte is not in the file
        write_text(s.game / "enshrouded_server.kfc", cut);
        CHECK(refused("outside its first 64 KiB"));
    }
    s = make_snapshot("gd-kfc-none");
    flush(s);
    fs::remove(s.game / "enshrouded_server.kfc");
    CHECK(refused("could not be opened"));
    s = make_snapshot("gd-nosha");
    flush(s);
    t_image.sha256.clear();
    CHECK(refused("SHA-256 is not known"));
    // safe idle: the row is the policy's, and no snapshot is looked for
    s = make_snapshot("gd-idle");
    flush(s);
    reset_boot();
    kiln::boot_svc::decide(false, "the build is not verified");
    CHECK(shown("mods.boot.game_data")->reason == KILN_CAP_REASON_POLICY && row_is(KILN_CAP_UNAVAILABLE, "safe idle"));
    pass_line("BOOT-GAMEDATA-NO-SNAPSHOT every failed test of the contract leaves the row off with its reason", f0);

    // broken entries and indexes: refused as unavailable, never read out of range, and the other kinds still answer
    f0 = t_fail;
    s = make_snapshot("gd-broken");
    add(s, "items", "Past_End", R"({"x":1})", kGuidItem, "1a2b3c4d", 7);
    s.index["items"]["Past_End"][0] = s.data["items"].size() - 3;          // the last 3 bytes exist, 4 more do not
    add(s, "items", "Far_Offset", R"({"x":2})", kGuidItem, "1a2b3c4d", 8);
    s.index["items"]["Far_Offset"][0] = 1ull << 40;
    add(s, "items", "Not_Json", R"({"x":)", kGuidItem, "1a2b3c4d", 9);
    add(s, "items", "Not_Object", R"([1,2,3])", kGuidItem, "1a2b3c4d", 10);
    add(s, "items", "Two_Values", R"({"x":1}{"y":2})", kGuidItem, "1a2b3c4d", 11);
    s.index["skills"]["0x00000002"] = json::array({0, 4, kGuidRows, "00c0ffee"});  // four members: the skills index is broken
    flush(s);
    a = open_author();
    CHECK(row_is(KILN_CAP_AVAILABLE, s.key));
    for (const char* q : {"item:Past_End", "item:Far_Offset", "item:Not_Json", "item:Not_Object", "item:Two_Values", "skill:0x8efcc472",
                          "skill:0x00000002"}) {
        std::memset(buf, 0x5A, sizeof buf);
        need = 99;
        CHECK(B.read_resource(a, ks(q), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE && need == 99 && buf[0] == 0x5A);
    }
    read_all(a, "item:Test_Item_Logs", &rc);
    CHECK(rc == KILN_OK);
    read_all(a, "material:StoneRough", &rc);
    CHECK(rc == KILN_OK);
    for (const json& bad : {json::array({0, 4, "0F8FAD5B-D9CB-469F-A165-70867728950E", "1a2b3c4d", 0}), json::array({0, 4, kGuidItem, "1A2B3C4D", 0}),
                           json::array({-1, 4, kGuidItem, "1a2b3c4d", 0}), json::array({0, 0, kGuidItem, "1a2b3c4d", 0}),
                           json::array({0, 9007199254740992ull, kGuidItem, "1a2b3c4d", 0}), json::array({0, 4, kGuidItem, "1a2b3c4d", 2147483648ull}),
                           json("0,4"), json::array({0.5, 4, kGuidItem, "1a2b3c4d", 0})}) {
        s = make_snapshot("gd-badentry");
        s.index["templates"]["Bad"] = bad;
        flush(s);
        a = open_author();
        CHECK(B.read_resource(a, ks("template:Test_Template_Trader"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
        CHECK(B.read_resource(a, ks("resource:" + kGuidItem + "/1a2b3c4d/0"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);  // needs both indexes
        CHECK(B.read_resource(a, ks("item:Test_Item_Logs"), buf, sizeof buf, &need) == KILN_OK);
    }
    for (const std::string& text : {std::string("{"), std::string(R"({"format":2,"kind":"items","entries":{}})"),
                                   std::string(R"({"format":1,"kind":"templates","entries":{}})"), std::string(R"({"format":1,"kind":"items","entries":[]})")}) {
        s = make_snapshot("gd-badindex");
        flush(s);
        write_text(s.dir / "items.index.json", text);
        a = open_author();
        CHECK(B.read_resource(a, ks("item:Test_Item_Logs"), buf, sizeof buf, &need) == KILN_ERR_UNAVAILABLE);
    }
    pass_line("BOOT-GAMEDATA-BROKEN an entry outside its data file or no JSON object, and a broken index, are refused", f0);

    // the limits: one result of at most 4 MiB, 16 MiB of values per author, and a too-small answer costs nothing
    f0 = t_fail;
    s = make_snapshot("gd-limits");
    const std::string head = R"({"resourceId":")" + kGuidItem + R"(","typeHash":"1a2b3c4d","part":0,"value":)";
    auto sized = [](size_t bytes) { return R"({"s":")" + std::string(bytes - 8, 'x') + R"("})"; };  // one JSON object of `bytes` bytes
    const size_t most = KILN_BOOT_RESULT_MAX - head.size() - 2;  // with '}' and the NUL the result is exactly 4 MiB
    add(s, "items", "At_Limit", sized(most), kGuidItem, "1a2b3c4d", 0);
    add(s, "items", "Over_Limit", sized(most + 1), kGuidItem, "1a2b3c4d", 0);
    add(s, "items", "Half_Mib", sized(512u << 10), kGuidItem, "1a2b3c4d", 0);
    flush(s);
    a = open_author();
    {
        const KilnOwner b = 42;
        uint64_t gen = 0;
        CHECK(B.begin_owner(b, ks("b"), 1, &gen) == KILN_OK);
        std::vector<char> big(KILN_BOOT_RESULT_MAX + 16, 0x5A);
        need = 0;
        CHECK(B.read_resource(a, ks("item:At_Limit"), big.data(), KILN_BOOT_RESULT_MAX - 1, &need) == KILN_ERR_BUFFER_TOO_SMALL &&
              need == KILN_BOOT_RESULT_MAX);
        CHECK(B.read_resource(a, ks("item:Over_Limit"), big.data(), big.size(), &need) == KILN_ERR_UNAVAILABLE && big[0] == 0x5A);
        // three results at the limit, then half-MiB values until the 16 MiB are spent: what no longer fits is refused,
        // a value that still fits is not, and too-small answers in between cost nothing
        for (int i = 0; i < 3; ++i) {
            CHECK(B.read_resource(a, ks("item:At_Limit"), big.data(), big.size(), &need) == KILN_OK);
            CHECK(std::strlen(big.data()) == KILN_BOOT_RESULT_MAX - 1);
        }
        for (int i = 0; i < 4; ++i) CHECK(B.read_resource(a, ks("item:Half_Mib"), big.data(), 16, &need) == KILN_ERR_BUFFER_TOO_SMALL);
        const uint64_t left = KILN_BOOT_AUTHOR_READ_MAX - 3ull * most;
        int halves = 0;
        while (B.read_resource(a, ks("item:Half_Mib"), big.data(), big.size(), &need) == KILN_OK && halves < 100) ++halves;
        CHECK(halves == static_cast<int>(left / (512u << 10)) && halves == 8);
        CHECK(left - 8ull * (512u << 10) < (512u << 10) && left - 8ull * (512u << 10) > 100);
        need = 99;
        CHECK(B.read_resource(a, ks("item:Half_Mib"), big.data(), big.size(), &need) == KILN_ERR_UNAVAILABLE && need == 99);
        CHECK(B.read_resource(a, ks("item:At_Limit"), big.data(), big.size(), &need) == KILN_ERR_UNAVAILABLE);
        CHECK(B.read_resource(a, ks("item:Half_Mib"), big.data(), 16, &need) == KILN_ERR_UNAVAILABLE);  // not "too small": it will never fit
        CHECK(B.read_resource(a, ks("material:Cell12"), big.data(), big.size(), &need) == KILN_OK);    // 14 bytes still fit
        CHECK(B.read_resource(a, ks("item:Test_Item_Missing"), big.data(), big.size(), &need) == KILN_ERR_NOT_FOUND);
        // the budget is each author's own
        CHECK(B.read_resource(b, ks("item:At_Limit"), big.data(), big.size(), &need) == KILN_OK);
    }
    pass_line("BOOT-GAMEDATA-LIMITS a result at 4 MiB, one byte over, and the 16 MiB of one author", f0);

    // a name the producer skipped as a duplicate is stored once: found once, by name and by resource
    f0 = t_fail;
    s = make_snapshot("gd-duplicate");
    flush(s);
    a = open_author();
    {
        const std::string by_name = read_all(a, "item:Test_Item_Logs", &rc);
        CHECK(rc == KILN_OK && by_name.find("\"value\":{\"name\":\"Test_Item_Logs\"") != std::string::npos);
        CHECK(by_name.find("\"resourceId\"", by_name.find("\"resourceId\"") + 1) == std::string::npos);
        CHECK(read_all(a, "resource:" + kGuidItem + "/1a2b3c4d/0", &rc) == by_name && rc == KILN_OK);
    }
    // nothing was written or removed under boot-gamedata by any of this
    {
        size_t files = 0;
        for (const auto& e : fs::recursive_directory_iterator(t_paths.data / "boot-gamedata")) files += e.is_regular_file() ? 1 : 0;
        CHECK(files == 9);
    }
    pass_line("BOOT-GAMEDATA-DUPLICATE a skipped duplicate is found once, and the reader leaves the folder as it was", f0);

    t_paths.exe = saved_exe;
    t_paths.data = saved_data;
    t_image.sha256 = saved_sha;
}
}  // namespace

// The patches collector reads blocks files as Kiln.Blocks and worldtables do (kiln_blocks_json.hpp): comments and trailing commas.
std::vector<fs::path> t_patch_mods;
std::vector<std::filesystem::path> kc::mod_folder_list() { return t_patch_mods; }
void kc::logf(int, const char*, ...) {}  // gamedata_bootpatch.cpp's gearRules warnings (content.h)
// kiln.base_rules' table (gamedata_bootpatch.cpp, baserules.hpp) is a global ASan keeps: what its state call reaches, never
// called here
const KilnApi* kc::g_api = nullptr;
uint32_t kc::fnv1a(const void*, size_t) { return 0; }
const kc::gd::TType* kc::gd::type_named(const std::string&) { return nullptr; }
const kc::gd::TType* kc::gd::TType::resolved() const { return this; }
bool kc::gd::resolve(Root, Node, const std::string&, std::vector<Resolved>*, std::string* err, bool*) { return *err = "no types here", false; }
bool kc::gd::leaf_of(const TType*, Field*) { return false; }
kc::gjson kc::gd::leaf_json(const Field&, const uint8_t*, bool) { return nullptr; }

kiln::boot::Input input_of(const json& owners) {
    const std::string s = json{{"schema", 1}, {"owners", owners}, {"excluded", json::array()}}.dump();
    KilnBootPrepareInputV1 p{};
    p.size = sizeof p;
    p.canonical_ir_json = KilnStr{s.data(), s.size()};
    return kiln::boot::parse(&p);
}

void patch_jsonc_cases() {
    t_case = "patch-jsonc";
    const int f0 = t_fail;
    namespace bj = kiln::blocks_json;
    CHECK(bj::parse_relaxed("{\"a\": [1, 2,], // two\n \"b\": {\"c\": 3,},}") == json::parse(R"({"a":[1,2],"b":{"c":3}})"));
    CHECK(bj::parse_relaxed("/* x, */ {\"s\": \"a,]\",}") == json::parse(R"({"s":"a,]"})"));  // a comma inside a string stays
    CHECK(bj::parse_relaxed("[,]").is_discarded() && bj::parse_relaxed("{\"a\": 1,,}").is_discarded());
    CHECK(bj::parse_relaxed("{ /* unclosed").is_discarded() && bj::parse_relaxed("{ not json").is_discarded());
    CHECK(bj::parse_relaxed(std::string(65, '[') + std::string(65, ']')).is_discarded());
    // mods with a patches file in JSONC (comments, trailing commas): required and optional both read it
    const fs::path root = t_root / "patch-jsonc";
    const std::string jsonc = "{\n \"format\": 1, // the file\n \"resourcePatches\": {\n  \"xp\": {\"resource\": \"82706b40-61b1-4b8f-8b23-dcec6971bda1\", "
                              "\"type\": \"keen::BalancingTable\", \"set\": {\"experienceNeedPerLevel[2]\": 2600,},},\n },\n}\n";
    auto mod = [&](const std::string& id, const std::string& text) {
        write_mod(root / id, {{"id", id}, {"boot", "required"}});
        fs::create_directories(root / id / "blocks");
        std::ofstream(root / id / "blocks" / "p.json") << text;
        return root / id;
    };
    t_patch_mods = {mod("req-comma", jsonc), mod("opt-comma", jsonc)};
    const auto in = input_of(json::array({{{"id", "req-comma"}, {"required", true}}, {{"id", "opt-comma"}, {"required", false}}}));
    std::vector<kiln::boot::Doc> docs;
    bool threw = false;
    try {
        docs = kc::file_docs(&in);
    } catch (const kiln::boot::Refusal&) {
        threw = true;
    }
    CHECK(!threw && docs.size() == 2);
    for (const auto& d : docs) CHECK(d.key == "xp" && d.document["set"]["experienceNeedPerLevel[2]"] == 2600);
    // a file that is not JSON even so: an optional mod's is skipped (another reader says it), a required mod is refused naming it
    t_patch_mods = {mod("opt-broken", "{ \"resourcePatches\": { not json")};
    const auto opt = input_of(json::array({{{"id", "opt-broken"}, {"required", false}}}));
    threw = false;
    try {
        docs = kc::file_docs(&opt);
    } catch (const kiln::boot::Refusal&) {
        threw = true;
    }
    CHECK(!threw && docs.empty());
    t_patch_mods = {mod("req-broken", "{ \"resourcePatches\": { not json")};
    const auto req = input_of(json::array({{{"id", "req-broken"}, {"required", true}}}));
    std::string refused;
    try {
        kc::file_docs(&req);
    } catch (const kiln::boot::Refusal& r) {
        refused = r.mod + " " + r.key + ": " + r.what();
    }
    CHECK(refused.rfind("req-broken blocks/p.json: ", 0) == 0 && refused.find("not valid JSON") != std::string::npos);
    t_patch_mods.clear();
    pass_line("BOOT-PATCH-JSONC resource patches read blocks files with comments and trailing commas (required and optional)", f0);
}

// LateFaults: what a collector finds after the entry point is reported once per required mod
void late_faults_cases() {
    t_case = "late-faults";
    const int f0 = t_fail;
    kiln::boot::LateFaults late;
    CHECK(!late.take("req"));
    late.reset({"req", "other"});
    CHECK(late.take("req") && !late.take("req") && !late.take("opt") && late.take("other"));
    late.reset({"req"});
    CHECK(late.take("req"));
    late.reset();
    CHECK(!late.take("req"));
    pass_line("BOOT-LATE-FAULTS each required mod's late fault is reported once, optional mods never", f0);
}

void patch_value_cases() {
    t_case = "patch-values";
    const int f0 = t_fail;
    kc::Field f{};
    f.vt = KILN_CV_INT;
    f.bytes = 4;
    std::string why;
    CHECK(!kc::check_value(f, json{{"min", 10}, {"max", 5}}, &why));
    CHECK(!kc::check_value(f, json{{"set", json::object()}}, &why));
    CHECK(kc::check_value(f, json{{"min", 5}, {"max", 10}}, &why));
    f.enum_kind = KILN_CONTENT_FLAGS;
    for (const auto& value : {json::array({-1}), json::array({64}), json::array({1.5}), json::array({nullptr})})
        CHECK(!kc::check_value(f, value, &why));
    CHECK(kc::check_value(f, json::array({0, 63, "Flag"}), &why));
    pass_line("BOOT-PATCH-VALUES rejects reversed bounds and invalid flag shifts", f0);
}

// An unavailable staged-VFX row is informational: ordinary/required boot mods still publish.
void vfx_row_cases() {
    t_case = "vfx-row";
    const int f0 = t_fail;
    for (const auto side : {KILN_SIDE_CLIENT, KILN_SIDE_SERVER}) {
        for (const bool required : {false, true}) {
            reset_boot();
            t_image.side = side;
            t_config.clr = true;
            profile_with({{"a", required ? json("required") : json(true), true, "both"}});
            server_rows(true);
            kiln::boot_svc::decide(true, "");
            CHECK(shown("mods.boot.vfx") && shown("mods.boot.vfx")->state == KILN_CAP_UNAVAILABLE);
            CHECK(shown("mods.boot.vfx")->reason == (side == KILN_SIDE_CLIENT ?
                  KILN_CAP_REASON_RESERVED : KILN_CAP_REASON_WRONG_SIDE));
            CHECK(std::string(shown("mods.boot.vfx")->text.ptr, shown("mods.boot.vfx")->text.len) ==
                  (side == KILN_SIDE_CLIENT ?
                   "not in this version: a client builds VFX and material files at start; staging them into a boot generation is not built" :
                   "a dedicated server renders no VFX: its vfx collector prepares an empty plan"));
            CHECK(kiln::boot_svc::g_deferred);
            for (int i = 0; i < 7; ++i)
                B.collector(50 + i, ks(kiln::boot_svc::kCollectors[i]), &fake_prepare, &t_fake[i]);
            kiln::boot_svc::bound();
            run_authors({required ? "a!" : "a"});
            const auto c = commit_with(envelope({required ? "a!" : "a"}));
            CHECK(c.status == KILN_BOOT_STATUS_PUBLISHED);
            CHECK(kiln::boot_svc::after_clr(true, &fake_write_state, nullptr) && t_exits.empty() && t_held.empty());
        }
    }
    pass_line("BOOT-VFX-ROW unavailable staged VFX does not refuse optional/required client/server boot", f0);
}

static void package_scan_case() {
    t_case = "package-scan";
    const int f0 = t_fail;
    reset_boot();
    profile_with({});
    const auto previous_state = t_paths.state;
    t_paths.state = t_root / "package-state";
    fs::create_directories(t_paths.state);
    const auto cache = t_root / "data" / "packedboot" / ".kiln-content" / "hash";
    write_mod(cache, {{"id", "packedboot"}, {"version", "1.0.0"}, {"side", "server"}, {"boot", true}});
    std::ofstream(kiln::mod_files::index_path(t_paths.state)) << json({{"format", 1}, {"pid", kiln::mod_files::process_id()},
        {"mods", {{{"id", "packedboot"}, {"source", (t_root / "packedboot.kiln").string()}, {"directory", cache.string()}}}}}).dump();
    const auto found = kiln::boot_svc::scan(KILN_SIDE_SERVER);
    CHECK(found.size() == 1 && found[0].id == "packedboot");
    fs::remove_all(t_paths.state);
    t_paths.state = previous_state;
    pass_line("PKG-BOOT-SCAN package manifests participate in the ordinary boot decision", f0);
}

// ---- the game's own files (boot_files_eml.h), kiln-eml's reader faked by its C table ----
struct FakeFiles {
    std::map<std::string, std::string> results;  // query -> the result; any other query is not found
    std::string unavailable;                     // why a query of resource: is unavailable
    int opens = 0, closes = 0, queries = 0;
    bool refuse_open = false;
    std::string game, stem, reply;
} t_files;

void* fake_files_open(const char* game, const char* stem, char* message, size_t capacity) {
    ++t_files.opens;
    t_files.game = game;
    t_files.stem = stem;
    std::snprintf(message, capacity, "%s",
                  t_files.refuse_open ? "enshrouded_server.exe's type list could not be read: a new build" : "the installed files");
    return t_files.refuse_open ? nullptr : &t_files;
}
int32_t fake_files_query(void*, const char* query, size_t n, const char** reply, size_t* reply_bytes, size_t* value_bytes) {
    ++t_files.queries;
    if (std::string_view(query, n).starts_with("resource:")) {
        *reply = t_files.unavailable.data();
        *reply_bytes = t_files.unavailable.size();
        return 2;
    }
    const auto it = t_files.results.find(std::string(query, n));
    t_files.reply = it == t_files.results.end() ? "not in the game's files" : it->second;
    *reply = t_files.reply.data();
    *reply_bytes = t_files.reply.size();
    *value_bytes = it == t_files.results.end() ? 0 : it->second.size() - (it->second.find("\"value\":") + 8) - 1;
    return it == t_files.results.end() ? 1 : 0;
}
uint64_t fake_files_held(void*) { return 3u << 20; }
void fake_files_close(void*) { ++t_files.closes; }
const KilnEmlBootFilesV1 kFakeFiles{sizeof(KilnEmlBootFilesV1), 1, &fake_files_open, &fake_files_query, &fake_files_held, &fake_files_close};
const KilnEmlBootFilesV1* fake_files() { return &kFakeFiles; }
const KilnEmlBootFilesV1* no_files() { return nullptr; }

std::string result_of(const std::string& value) {
    return R"({"resourceId":")" + kGuidItem + R"(","typeHash":"1a2b3c4d","part":0,"value":)" + value + "}";
}

bool logged(const std::string& part) {
    for (const auto& line : t_log)
        if (line.find(part) != std::string::npos) return true;
    return false;
}
size_t times_logged(const std::string& part) {
    size_t n = 0;
    for (const auto& line : t_log) n += line.find(part) != std::string::npos;
    return n;
}

void game_files_cases() {
    const auto saved_exe = t_paths.exe, saved_data = t_paths.data;
    const std::string saved_sha = t_image.sha256;
    const int f0 = t_fail;
    const std::string item = result_of(R"({"debugName":"From_Files"})");
    KilnResult rc = KILN_OK;
    auto commit = [] {
        KilnBootCommitResultV1 c{};
        c.size = sizeof c;
        B.commit(kHost, 1, &c);
    };
    kiln::boot_svc::use_files_reader(&fake_files);

    t_case = "game-files";
    {  // no snapshot: the game's own files, opened by the first read and closed with the generation
        const Snap s = make_snapshot("gf-none");  // the .kfc is there; no snapshot is written
        t_files = {};
        t_files.results["item:From_Files"] = item;
        const KilnOwner a = open_author();
        CHECK(row_is(KILN_CAP_AVAILABLE, "reads the game's own files"));
        CHECK(t_files.opens == 0 && t_files.queries == 0);  // nothing until a mod asks
        CHECK(read_all(a, "item:From_Files", &rc) == item && rc == KILN_OK);
        CHECK(t_files.opens == 1 && t_files.queries == 1);  // the size asked and the copy are one decode
        CHECK(t_files.game == s.game.string() && t_files.stem == "enshrouded_server");
        CHECK(read_all(a, "item:Nope", &rc).empty() && rc == KILN_ERR_NOT_FOUND);
        CHECK(logged("boot: reading the game's data from its own files: the installed files"));
        commit();
        CHECK(t_files.closes == 1);
        CHECK(times_logged("boot: OnBoot's game data came from the game's own files (the installed files; 3 MiB held): 1 read(s) answered, "
                           "1 not found or unavailable") == 1);
    }
    {  // the snapshot is the first choice: the files are not opened
        const Snap s = make_snapshot("gf-snapshot");
        flush(s);
        t_files = {};
        const KilnOwner a = open_author();
        CHECK(row_is(KILN_CAP_AVAILABLE, s.key));
        CHECK(json::parse(read_all(a, "item:Test_Item_Logs", &rc), nullptr, false)["value"]["stackSize"] == 50 && rc == KILN_OK);
        commit();
        CHECK(t_files.opens == 0 && logged("boot: OnBoot's game data came from the boot snapshot " + s.key + ": 1 read(s) answered"));
    }
    {  // a damaged snapshot gives way to the files
        const Snap s = make_snapshot("gf-damaged");
        flush(s);
        add_checksums(s);
        write_text(s.dir / "items.data", s.data.at("items") + " ");
        t_files = {};
        t_files.results["item:From_Files"] = item;
        const KilnOwner a = open_author();
        CHECK(row_is(KILN_CAP_AVAILABLE, "items.data does not match its checksum"));
        CHECK(read_all(a, "item:From_Files", &rc) == item && rc == KILN_OK);
        CHECK(logged("OnBoot reads the game's own files instead"));
        commit();
        CHECK(logged("boot: OnBoot's game data came from the game's own files"));
    }
    {  // the files cannot be read: said once, with what the mod gets
        make_snapshot("gf-refused");
        t_files = {};
        t_files.refuse_open = true;
        const KilnOwner a = open_author();
        CHECK(read_all(a, "item:From_Files", &rc).empty() && rc == KILN_ERR_UNAVAILABLE);
        CHECK(read_all(a, "names:items", &rc).empty() && rc == KILN_ERR_UNAVAILABLE);
        CHECK(t_files.opens == 1 && t_files.queries == 0);
        CHECK(times_logged("could not be read: enshrouded_server.exe's type list could not be read: a new build") == 1);
        CHECK(logged("every OnBoot read of the game's data in this start answers Unavailable"));
        CHECK(!logged("game data item:From_Files"));
        commit();
        CHECK(logged("came from the game's own files, which could not be read: 0 read(s) answered, 2 not found or unavailable"));
    }
    {  // a result over the limit, as the snapshot reader refuses it
        make_snapshot("gf-limit");
        t_files = {};
        t_files.results["item:Huge"] = result_of("{\"x\":\"" + std::string(KILN_BOOT_RESULT_MAX, 'a') + "\"}");
        t_files.results["names:items"] = result_of("{\"x\":\"" + std::string(KILN_BOOT_RESULT_MAX, 'a') + "\"}");
        const KilnOwner a = open_author();
        CHECK(read_all(a, "item:Huge", &rc).empty() && rc == KILN_ERR_UNAVAILABLE);
        CHECK(read_all(a, "names:items", &rc).empty() && rc == KILN_ERR_UNAVAILABLE);
        CHECK(logged("game data item:Huge: the record is larger than one result may be"));
        CHECK(logged("game data names:items: the list of names is larger than one result may be"));
        commit();
    }
    {  // a long wait is said while it lasts; thousands of reads for one reason do not fill the log
        make_snapshot("gf-slow");
        t_files = {};
        t_files.results["item:From_Files"] = item;
        t_files.unavailable = "enshrouded_server.kfc_resources changed while it was read";
        const KilnOwner a = open_author();
        CHECK(read_all(a, "item:From_Files", &rc) == item && !logged("so far"));
        kiln::boot_svc::g_reads.ms = kiln::boot_svc::g_reads.say_at = 10000;  // as if it had taken the ten seconds
        CHECK(read_all(a, "item:From_Files", &rc) == item && read_all(a, "item:From_Files", &rc) == item);
        CHECK(times_logged("boot: OnBoot's reads of the game's data took 10 s so far (1 read(s), the last one of ") == 1);
        CHECK(times_logged("so far") == 1 && kiln::boot_svc::g_reads.say_at == 20000);  // the next one at twice the time
        const std::string query = "resource:" + std::string(kGuidItem) + "/1a2b3c4d/0";
        for (int i = 0; i < 30; ++i) CHECK(read_all(a, query, &rc).empty() && rc == KILN_ERR_UNAVAILABLE);
        CHECK(times_logged("changed while it was read") == 20 && times_logged("(more such reads are only counted)") == 1);
        const KilnOwner b = 42;  // another mod's first one is still said
        uint64_t gen = 0;
        B.begin_owner(b, ks("b"), 1, &gen);
        CHECK(read_all(b, query, &rc).empty() && times_logged("boot: b: game data resource:") == 1);
        commit();
        CHECK(logged("3 read(s) answered, 31 not found or unavailable"));
    }
    {  // no reader (kiln-eml not loaded), or no .kfc: unavailable as before, with both reasons
        make_snapshot("gf-noreader");
        kiln::boot_svc::use_files_reader(&no_files);
        open_author();
        CHECK(row_is(KILN_CAP_UNAVAILABLE, "kiln boot-snapshot") && row_is(KILN_CAP_UNAVAILABLE, "kiln-eml.dll is not loaded"));
        kiln::boot_svc::use_files_reader(&fake_files);
        const Snap s = make_snapshot("gf-nokfc");
        fs::remove(s.game / "enshrouded_server.kfc");
        open_author();
        CHECK(row_is(KILN_CAP_UNAVAILABLE, "no .kfc beside the executable"));
    }
    kiln::boot_svc::use_files_reader(nullptr);
    reset_boot();
    t_paths.exe = saved_exe, t_paths.data = saved_data;
    t_image.sha256 = saved_sha;
    pass_line("BOOT-GAME-FILES (no snapshot: the game's own files; the snapshot first; a damaged one replaced; failures said)", f0);
}

int main(int argc, char** argv) {
    t_root = fs::path(argc > 1 ? argv[1] : ".") / "boot-service-test";
    fs::remove_all(t_root);
    fs::create_directories(t_root);
    t_paths.mods = t_root / "no-dropins";
    vfx_row_cases();
    decision_cases();
    package_scan_case();
    patch_value_cases();
    staging_cases();
    publish_case();
    for (int i = 0; i < 7; ++i) atomic_required_case(i);
    for (int i = 0; i < 7; ++i) atomic_unattributed_case(i);
    for (int i = 0; i < 7; ++i) drop_case(i);
    test_refuse_case();
    test_fault_case();
    dependent_required_case();
    callback_cases();
    contract_cases();
    warning_case();
    missing_collector_cases();
    activation_fault_cases();
    stop_start_safety_cases();
    stop_start_cases();
    files_only_cases();
    strict_cases();
    patch_jsonc_cases();
    late_faults_cases();
    not_committed_cases();
    buffer_cases();
    gamedata_cases();
    resource_list_cases();
    game_files_cases();
    reset_boot();
    fs::remove_all(t_root);
    std::printf("BOOT SERVICE TESTS %d PASS %d FAIL\n", t_pass, t_fail);
    return t_fail ? 1 : 0;
}
