// SPDX-License-Identifier: MIT
// gate: binder playerAnimation (the player's animation graph and the game's type layouts as kiln.playeranim reads
// them: the view kind playerAnimation, schema/registry/playerAnimation.json; the merged graph is an asset layer, G12;
// DESIGN 8.1 G15)
// kiln.playeranim (native/core/abi/services/kiln_playeranim.h): every enabled mod's player states merged into the player's
// animation graph once, when the game's resource service comes up, and served through kiln.assets as an override for the
// life of the process. The merge is merge.cpp (portable, compared with the Python reference by tests/run.sh); this file
// reads the mods, the game's type layouts (the table kiln.types found, records read from the image) and resources (kiln.assets),
// puts the result, logs it, and answers the lookup.
//
// The Gate (lane G15): kiln.playeranim is the binder of the view kind playerAnimation (schema/registry/playerAnimation.json:
// its state and how many mods' states the graph took, read on any thread); the merged graph itself is an asset (lane G12).
//
// The graph is put once and never again: an override of the player's graph put while a player's graph instance is live
// kills the game. What it names stays too: a merged state's clip is a game clip or one a mod's assets.json serves, which
// kiln.assets registers at boot under an owner of its own per mod folder that nothing revokes (a mod's unload reverts only
// what its code registered, and code runs after this merge, so the merge never sees such a clip).
#include "kiln_boot_collector.hpp"
#include "kiln_mod_files.hpp"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <vector>

#include "../../core/src/gate_schema.g.h"
#include "../../core/src/services/boot_author_internal.h"
#include "../../core/src/services/client_gate.h"
#include "../types/scan.h"
#include "kiln_api.h"
#include "merge.h"
#include "numbers.h"
#include "playback.h"
#include "services/kiln_assets.h"
#include "services/kiln_boot.h"
#include "services/kiln_caps.h"
#include "services/kiln_playeranim.h"
#include "services/kiln_profile.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"
#include "villager.h"

namespace kpa {
namespace {

namespace fs = std::filesystem;
using ojson = nlohmann::ordered_json;
using Clock = std::chrono::steady_clock;

constexpr const char* kZeroHash = "0000000000000000";

const KilnApi* g_api = nullptr;
KilnOwner g_self = 0;
const KilnAssetsApi* g_assets = nullptr;
const KilnTypesApi* g_types = nullptr;

std::atomic<int32_t> g_state{KILN_PA_OFF};
std::mutex g_mu;  // everything below

struct Config {
    bool enabled = true;
    std::string test_missing_field;  // lab only: the merge takes this field name as missing from the game's types
    bool villager = true;            // the villager graph's merge (villager combat), with "enabled"
    std::string test_villager_missing_field;  // lab only: the same for the villager merge
};
Config g_cfg;
std::string g_off_reason;
uint32_t g_off_code = KILN_CAP_REASON_FAULTED;  // the row's reason when off: policy, service-missing or faulted
std::string g_row_text;                        // the row's text when merged or untouched
const KilnCapsApi* g_caps = nullptr;           // kiln.caps (in-core, there from kiln_plugin_main on); null on an older core

// What the mods say.
std::vector<std::string> g_folders;            // every enabled mod folder, in the load order
std::vector<ModStates> g_mods;                 // the definitions read
std::map<std::string, std::string> g_dir_of;   // mod id -> folder, for the mods with definitions
std::vector<std::string> g_errors;             // definition files that could not be read
bool g_started = false;
struct ActorSequenceDefinition {
    uint64_t generation;
    Guid state;
    uint32_t duration;
    bool timed;  // begins at a moment of the server's clock: the state's clip counts from the number start_id gives
};
std::map<std::pair<std::string, std::string>, ActorSequenceDefinition> g_actor_sequences;
std::map<std::pair<std::string, std::string>, std::pair<uint64_t, ojson>> g_boot_poses;
std::vector<uint32_t> g_creature_timed;  // the states of the served ones that are timed

// What came of it.
ojson g_report;
std::vector<State> g_states;  // by mod id, then name
std::string g_hash = kZeroHash;
const char* g_hash_kept = kZeroHash;
struct Times {
    double types = 0, facts = 0, merge = 0, put = 0, total = 0;
    MergeTimes split;
};
Times g_times;
std::vector<KilnPaState> g_kept;  // the states as the lookup gives them; their strings are never freed
std::vector<std::string> g_changes;  // mods with states that went or changed after the boot merge

// The villager graph's merge (villager.h): its own state, row and status; decided when the resource service comes up.
constexpr const char* kVillagerRow = "anim.villager_states";
constexpr const char* kBodyRow = "villagers.combat.body";  // kiln.content's patches collector: this start's villager combat bodies
std::atomic<int32_t> g_vstate{KILN_PA_WAITING};
std::string g_voff_reason, g_vrow_text;
uint32_t g_voff_code = KILN_CAP_REASON_FAULTED;
ojson g_vreport;
std::string g_vhash = kZeroHash;
const char* g_vhash_kept = kZeroHash;
std::vector<uint32_t> g_ventered;  // sorted: the merged villager graph's state-input ids (villager_enters)
double g_vms = 0, g_vput = 0;

// The game's graph, for the lookup (decoded on the first question).
Bytes g_game_raw;
std::unique_ptr<GameStates> g_game;
std::string g_game_why;  // why the game's graph cannot be read (permanent: a decode that failed)

// The game's type layouts: kiln.types' table, records read from the image as the host tests read them.
ktypes::Image g_im;
std::vector<ktypes::Range> g_readable;
std::unique_ptr<TypeDb> g_db;

// ---- small helpers ---------------------------------------------------------------------------------------------------

const char* keep(const std::string& s) {  // strings a caller keeps: never freed
    auto* p = new char[s.size() + 1];
    std::memcpy(p, s.c_str(), s.size() + 1);
    return p;
}
KilnStr keep_str(const std::string& s) { return KilnStr{keep(s), s.size()}; }

void logf(int level, const char* fmt, ...) {
    char buf[4096];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    if (n <= 0 || !g_api) return;
    g_api->log(g_self, level, KilnStr{buf, static_cast<size_t>(n < static_cast<int>(sizeof(buf)) ? n : sizeof(buf) - 1)});
}
#define PA_I(...) logf(KILN_LOG_INFO, __VA_ARGS__)
#define PA_W(...) logf(KILN_LOG_WARN, __VA_ARGS__)
#define PA_E(...) logf(KILN_LOG_ERROR, __VA_ARGS__)

fs::path to_path(const std::string& utf8) { return fs::path(std::u8string(reinterpret_cast<const char8_t*>(utf8.data()), utf8.size())); }
std::string to_utf8(const fs::path& p) {
    const std::u8string s = p.u8string();
    return std::string(reinterpret_cast<const char*>(s.data()), s.size());
}
std::string api_path(int32_t kind) {
    char buf[1024];
    size_t n = 0;
    if (g_api->path(kind, buf, sizeof buf, &n) != KILN_OK || n >= sizeof buf) return "";
    return std::string(buf, n);
}
bool read_file(const fs::path& p, std::string* out) {
    std::ifstream f(p, std::ios::binary);
    if (!f) return false;
    out->assign(std::istreambuf_iterator<char>(f), {});
    return true;
}
double ms_between(Clock::time_point a, Clock::time_point b) { return std::chrono::duration<double, std::milli>(b - a).count(); }

bool write_atomic(const fs::path& path, const std::string& text) {
    std::error_code ec;
    fs::create_directories(path.parent_path(), ec);
    const fs::path tmp = fs::path(path).concat(L".tmp");
    {
        std::ofstream f(tmp, std::ios::binary);
        if (!f) return false;
        f.write(text.data(), static_cast<std::streamsize>(text.size()));
        if (!f) return false;
    }
    if (!MoveFileExW(tmp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING)) {
        fs::remove(tmp, ec);
        return false;
    }
    return true;
}

// The host index takes precedence. With ordinary folders follow BootPhase.EnabledCandidates:
// a listed id, even a disabled one, wins over a drop-in of the same id.
std::vector<std::string> mod_folders() {
    std::vector<std::string> out;
    if (kiln::mod_files::read_strings(g_api, out)) return out;
    const auto* prof = static_cast<const KilnProfileApi*>(g_api->service(KilnStr{"kiln.profile", 12}, 1));
    std::set<std::string> listed;
    bool scan_dropins = true;
    if (prof && prof->header.size >= sizeof(KilnProfileApi)) {
        const auto mode = prof->mode();
        if (mode == KILN_PROFILE_NO_MODS || mode == KILN_PROFILE_INVALID) return out;
        const uint32_t n = prof->count(KILN_PROFILE_KIND_KILN);
        for (uint32_t i = 0; i < n; ++i) {
            KilnProfileMod m{};
            m.size = sizeof m;
            if (prof->get(KILN_PROFILE_KIND_KILN, i, &m) != KILN_OK) continue;
            if (m.id.len) listed.emplace(m.id.ptr, m.id.len);
            if (!m.enabled) continue;
            const std::string dir(m.path.ptr, m.path.len);
            const auto id = kiln::boot::mod_id_of(to_path(dir));
            if (id.empty() || id == std::string_view(m.id.ptr, m.id.len)) out.push_back(dir);
        }
        scan_dropins = (prof->dropins() & (1u << KILN_PROFILE_KIND_KILN)) != 0;
    }
    if (scan_dropins) {
        std::error_code ec;
        std::vector<std::string> found;
        for (auto it = fs::directory_iterator(to_path(api_path(KILN_PATH_MODS)), ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
            std::error_code e2;
            if (!it->is_directory(e2) || fs::exists(it->path() / L".disabled", e2)) continue;
            if (!listed.empty() && listed.contains(kiln::boot::mod_id_of(it->path()))) continue;
            found.push_back(to_utf8(it->path()));
        }
        std::sort(found.begin(), found.end());
        for (std::string& f : found)
            if (std::find(out.begin(), out.end(), f) == out.end()) out.push_back(std::move(f));
    }
    return out;
}

// Read as Kiln.Host reads it (UTF-16 and UTF-32 byte order marks too). What that reader refuses goes to the portable reader as it is,
// for its error text; that one reads as the cooks do and takes a few such files (NaN, bytes that are not UTF-8).
ManifestFields mod_manifest(const std::string& text, const std::string& where) {
    const auto doc = kiln::manifest_json::parse(text);
    return read_manifest_text(doc.is_object() ? doc.dump() : text, where);
}

// assets.json as kiln.assets parses it (assets.cpp load_manifest): comments anywhere, a UTF-8 BOM, no trailing commas. The
// portable reader takes whole-line comments only, and a file it cannot read would hide its one-sided and conflicting clips.
std::string assets_manifest(std::string text) {
    const auto doc = ojson::parse(text, nullptr, false, true);
    return doc.is_discarded() ? std::move(text) : doc.dump();
}

// ---- the game's image and type layouts ---------------------------------------------------------------------------------

bool live_readable(uint64_t va, uint64_t n) {
    auto it = std::upper_bound(g_readable.begin(), g_readable.end(), va, [](uint64_t a, const ktypes::Range& r) { return a < r.lo; });
    return it != g_readable.begin() && std::prev(it)->has(va, n);
}

// The exe as mapped: its committed, readable pages (a record pointing elsewhere reads as no record, never a fault).
bool live_image(std::string* why) {
    const auto base = reinterpret_cast<uint64_t>(GetModuleHandleW(nullptr));
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + static_cast<uint64_t>(dos->e_lfanew));
    const uint64_t size = nt->OptionalHeader.SizeOfImage;
    g_readable.clear();
    constexpr DWORD kRead = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    for (uint64_t at = base; at < base + size;) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (!VirtualQuery(reinterpret_cast<const void*>(at), &mbi, sizeof mbi)) break;
        const uint64_t end = std::min(base + size, reinterpret_cast<uint64_t>(mbi.BaseAddress) + mbi.RegionSize);
        if (end <= at) break;
        if (mbi.State == MEM_COMMIT && (mbi.Protect & kRead) && !(mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS))) {
            if (!g_readable.empty() && g_readable.back().hi == at) g_readable.back().hi = end;
            else g_readable.push_back({at, end});
        }
        at = end;
    }
    g_im.mem = reinterpret_cast<const uint8_t*>(base);
    g_im.base = base;
    g_im.all = {base, base + size};
    g_im.readable = &live_readable;
    const IMAGE_SECTION_HEADER* sec = IMAGE_FIRST_SECTION(nt);
    for (unsigned i = 0; i < nt->FileHeader.NumberOfSections; ++i, ++sec) {
        const ktypes::Range r{base + sec->VirtualAddress, base + sec->VirtualAddress + sec->Misc.VirtualSize};
        if (!std::memcmp(sec->Name, ".text\0\0\0", 8)) g_im.text = r;
        if (!std::memcmp(sec->Name, ".rdata\0\0", 8)) g_im.rdata = r;
    }
    if (!g_im.valid()) {
        *why = "the game's exe has no readable .text and .rdata";
        return false;
    }
    return true;
}

// The type layouts: the table kiln.types found at boot (no second scan), each record read as the host tests read the exe.
// kiln.types missing turns the merge off: there is no other, untested way to the types.
bool build_types(std::string* why, uint32_t* code = nullptr) {
    if (g_db) return true;
    if (code) *code = KILN_CAP_REASON_FAULTED;
    if (!g_types || g_types->header.size < offsetof(KilnTypesApi, type_at) + sizeof(void*) ||
        !g_types->type_count || !g_types->type_at) {
        *why = "kiln.types isn't there, so the game's type layouts are unknown";
        if (code) *code = KILN_CAP_REASON_SERVICE_MISSING;
        return false;
    }
    const uint32_t n = g_types->type_count();
    if (n == 0) {
        *why = "kiln.types found no type table on this game build";
        return false;
    }
    std::vector<uint64_t> entries(n);
    for (uint32_t i = 0; i < n; ++i) entries[i] = reinterpret_cast<uint64_t>(g_types->type_at(i));
    if (!live_image(why)) return false;
    auto db = std::make_unique<TypeDb>();
    if (!TypeDb::from_table(g_im, entries, db.get(), why)) return false;
    g_db = std::move(db);
    return true;
}

// ---- resources through kiln.assets --------------------------------------------------------------------------------------

KilnAssetKey key_of(const Guid& g, uint32_t type) {
    KilnAssetKey k{};
    std::memcpy(k.guid, g.b.data(), 16);
    k.type = type;
    k.part = 0;
    return k;
}
// An override if any, else the game's own. false: there is none (or the resource service is not up).
bool read_resource(const Guid& g, uint32_t type, Bytes* out) {
    const KilnAssetKey k = key_of(g, type);
    size_t n = 0;
    KilnResult rc = g_assets->resource_read(&k, nullptr, 0, &n);
    if (rc == KILN_OK) {
        out->clear();
        return true;
    }
    if (rc != KILN_ERR_BUFFER_TOO_SMALL) return false;
    out->resize(n);
    rc = g_assets->resource_read(&k, out->data(), out->size(), &n);
    return rc == KILN_OK && n == out->size();
}
bool has_resource(const Guid& g, uint32_t type) {
    const KilnAssetKey k = key_of(g, type);
    size_t n = 0;
    const KilnResult rc = g_assets->resource_read(&k, nullptr, 0, &n);
    return rc == KILN_OK || rc == KILN_ERR_BUFFER_TOO_SMALL;
}
Guid player_graph_guid() {
    Guid g;
    Guid::parse(kPlayerGraph, &g);
    return g;
}
Guid villager_graph_guid() {
    Guid g;
    Guid::parse(kVillagerGraph, &g);
    return g;
}

// ---- status ---------------------------------------------------------------------------------------------------------------

const char* state_name(int32_t s) {
    switch (s) {
        case KILN_PA_WAITING: return "waiting";
        case KILN_PA_UNTOUCHED: return "untouched";
        case KILN_PA_MERGED: return "merged";
        default: return "off";
    }
}

// The row of capability anim.player_states, from the service's state: the one place that turns the state into the row.
// It is a static row (a manifest may require it), so it is never pending: while the service waits, nothing is decided and
// nothing is reported; the merge decides it before the mods load.
struct CapabilityRow {
    bool decided = false;
    uint32_t state = KILN_CAP_UNAVAILABLE, reason = KILN_CAP_REASON_FAULTED;
    std::string text;
};
CapabilityRow capability_row() {
    switch (g_state.load()) {
        case KILN_PA_MERGED:
        case KILN_PA_UNTOUCHED: return {true, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, g_row_text};
        case KILN_PA_WAITING: return {false, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SESSION, "not decided yet: the game's resource service isn't up"};
        default: return {true, KILN_CAP_UNAVAILABLE, g_off_code, g_off_reason.empty() ? std::string("off") : g_off_reason};
    }
}
const char* reason_name(uint32_t r) {
    switch (r) {
        case KILN_CAP_REASON_NONE: return "none";
        case KILN_CAP_REASON_SERVICE_MISSING: return "service-missing";
        case KILN_CAP_REASON_POLICY: return "policy";
        case KILN_CAP_REASON_SESSION: return "session";
        default: return "faulted";
    }
}
// Beside each place the state is decided (kiln_plugin_main, on_ready, publish): the row to kiln.caps, once decided.
bool g_row_reported = false, g_vrow_reported = false;
void report_row() {
    g_row_reported = false;
    const CapabilityRow row = capability_row();
    if (!row.decided || !g_caps || !g_caps->report) return;
    const char* name = "anim.player_states";
    const KilnResult rc = g_caps->report(g_self, KilnStr{name, std::strlen(name)}, row.state, row.reason, KilnStr{row.text.c_str(), row.text.size()});
    g_row_reported = rc == KILN_OK;
    if (!g_row_reported) PA_W("playeranim: kiln.caps refused the row %s (%d)", name, rc);
}

// The row of anim.villager_states, from the villager merge's state (as capability_row for the player's).
CapabilityRow villager_row() {
    switch (g_vstate.load()) {
        case KILN_PA_MERGED:
        case KILN_PA_UNTOUCHED: return {true, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, g_vrow_text};
        case KILN_PA_WAITING: return {false, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SESSION, "not decided yet: the game's resource service isn't up"};
        default: return {true, KILN_CAP_UNAVAILABLE, g_voff_code, g_voff_reason.empty() ? std::string("off") : g_voff_reason};
    }
}
void report_villager_row() {
    g_vrow_reported = false;
    const CapabilityRow row = villager_row();
    if (!row.decided || !g_caps || !g_caps->report) return;
    const KilnResult rc = g_caps->report(g_self, KilnStr{kVillagerRow, std::strlen(kVillagerRow)}, row.state, row.reason, KilnStr{row.text.c_str(), row.text.size()});
    g_vrow_reported = rc == KILN_OK;
    if (!g_vrow_reported) PA_W("playeranim: kiln.caps refused the row %s (%d)", kVillagerRow, rc);
}
ojson villager_status() {
    ojson v = ojson::object();
    v["state"] = state_name(g_vstate.load());
    if (!g_voff_reason.empty()) v["reason"] = g_voff_reason;
    v["hash"] = g_vhash;
    const CapabilityRow cap = villager_row();
    v["capability"] = {{"name", kVillagerRow},
                       {"state", !cap.decided ? "pending" : cap.state == KILN_CAP_AVAILABLE ? "available" : "unavailable"},
                       {"reason", reason_name(cap.reason)},
                       {"text", cap.text},
                       {"reported", cap.decided && g_vrow_reported}};
    v["merge"] = g_vreport.is_object() ? g_vreport : ojson(nullptr);
    v["entered"] = g_ventered.size();
    v["ms"] = {{"merge", g_vms}, {"put", g_vput}};
    return v;
}

std::string status_text() {
    ojson o = ojson::object();
    o["state"] = state_name(g_state.load());
    if (!g_off_reason.empty()) o["reason"] = g_off_reason;
    o["hash"] = g_hash;
    const CapabilityRow cap = capability_row();
    o["capability"] = {{"name", "anim.player_states"},
                       {"state", !cap.decided ? "pending" : cap.state == KILN_CAP_AVAILABLE ? "available" : "unavailable"},
                       {"reason", reason_name(cap.reason)},
                       {"text", cap.text},
                       {"reported", cap.decided && g_row_reported}};
    // the merge's lines, with the status the lookup gives (unavailable: taken by the merge being off)
    ojson states = g_report.contains("states") ? g_report["states"] : ojson::array();
    for (size_t i = 0; i < states.size() && i < g_kept.size(); ++i)
        states[i]["status"] = g_kept[i].status == KILN_PA_LIVE ? "live" : g_kept[i].status == KILN_PA_UNAVAILABLE ? "unavailable" : "refused";
    o["states"] = std::move(states);
    o["errors"] = g_errors;
    o["machines"] = g_report.contains("machines") ? g_report["machines"] : ojson::array();
    o["bytes"] = g_report.contains("bytes") ? g_report["bytes"] : ojson({{"before", nullptr}, {"after", nullptr}});
    o["ms"] = {{"total", g_times.total}, {"types", g_times.types}, {"clipFacts", g_times.facts}, {"merge", g_times.merge}, {"put", g_times.put},
               {"read", g_times.split.read}, {"accept", g_times.split.accept}, {"build", g_times.split.build}, {"validate", g_times.split.validate},
               {"encode", g_times.split.encode}};
    o["changed"] = g_changes;
    const numbers::Status n = numbers::status();
    o["poseNumbers"] = {{"state", n.state}, {"numbers", n.numbers}, {"players", n.held}, {"creatures", n.creatures}, {"dropped", n.dropped}};
    if (!n.reason.empty()) o["poseNumbers"]["reason"] = n.reason;
    o["villager"] = villager_status();
    return o.dump(1, ' ', false, ojson::error_handler_t::replace);
}
void write_status() {
    if (!write_atomic(to_path(api_path(KILN_PATH_DATA)) / L"playeranim" / L"status.json", status_text())) PA_W("playeranim: can't write status.json");
}

// The lookup's view of the states, with strings that stay.
void keep_states() {
    g_kept.clear();
    for (const State& st : g_states) {
        KilnPaState s{};
        s.size = sizeof s;
        const bool live = st.status && *st.status == "live";
        s.status = live ? KILN_PA_LIVE : st.merge_unavailable ? KILN_PA_UNAVAILABLE : KILN_PA_REFUSED;
        s.kind = st.pose ? KILN_PA_KIND_POSE : st.kind && *st.kind == "overlay" ? KILN_PA_KIND_OVERLAY : KILN_PA_KIND_STATE;
        s.id = st.id;
        Guid g;
        if (Guid::parse(st.guid, &g)) std::memcpy(s.guid, g.b.data(), 16);
        s.mod = keep_str(st.mod);
        s.name = keep_str(st.name);
        s.like = keep_str(st.like ? *st.like : "");
        s.machine = keep_str(st.machine ? *st.machine : "");
        s.reason = keep_str(live || !st.reason ? std::string() : *st.reason);
        g_kept.push_back(s);
    }
}

// Turns the result off after the merge (kiln.assets refused the graph): every state the merge took is unavailable.
void take_back(const std::string& why) {
    g_off_reason = why;
    g_off_code = KILN_CAP_REASON_FAULTED;
    for (State& st : g_states)
        if (st.status && *st.status == "live") st.mark_unavailable(why);
    g_report["graph"] = "off";
    g_report["reason"] = why;
    g_report["graphHash"] = kZeroHash;
    ojson states = ojson::array();
    for (const State& st : g_states) states.push_back(st.entry());
    g_report["states"] = std::move(states);
}

// INT3 (G12's seam): every mod's player state is an asset registry reference of its own, <mod>:animation/<state>, served in the
// player's merged graph (game:animation/<graph>, which lists them in usedBy): kiln_assets.h ref_declare under kiln.playeranim's
// owner. An older kiln.assets: nothing to tell.
void declare_state_refs() {
    if (!g_assets || g_assets->header.size < offsetof(KilnAssetsApi, ref_remove) + sizeof(void*) || !g_assets->ref_declare) return;
    size_t refused = 0;
    for (const State& st : g_states) {
        if (st.mod.empty() || st.name.empty()) continue;
        std::string name;
        for (const char c : st.name) {  // a reference's name: lower case letters, digits, _ . -
            const char l = c >= 'A' && c <= 'Z' ? static_cast<char>(c - 'A' + 'a') : c;
            name += (l >= 'a' && l <= 'z') || (l >= '0' && l <= '9') || l == '_' || l == '.' || l == '-' ? l : '_';
        }
        const bool live = st.status && *st.status == "live";
        ojson j = ojson::object();
        j["id"] = st.mod + ":animation/" + name;
        j["kind"] = "animation";
        j["asset"] = std::string("game:animation/") + kPlayerGraph;
        j["mod"] = st.mod;
        j["label"] = st.mod + ": player state " + st.name;
        j["source"] = st.from_boot ? "code" : std::string("file:assets/") + kFileName;
        j["state"] = live ? std::string("registered") : "refused: " + (st.reason ? *st.reason : std::string("not merged"));
        const std::string text = j.dump(-1, ' ', false, ojson::error_handler_t::replace);
        if (g_assets->ref_declare(g_self, KilnStr{text.data(), text.size()}) != KILN_OK) ++refused;
    }
    if (refused) PA_W("playeranim: the asset registry did not take %zu player state reference(s)", refused);
}

// The numbers the live poses of the served graph read (numbers.h), none when it is the game's own, and the starts of creatures' sequences.
std::vector<uint32_t> g_spare;
void use_numbers() {
    numbers::Ids ids;
    if (g_state.load() == KILN_PA_MERGED) {
        for (const State& st : g_states)
            if (st.status && *st.status == "live") {
                for (const auto& [name, id] : st.numbers()) ids.own.push_back(id);
                if (st.timed) ids.own.push_back(start_id(st.id)), ids.timed.push_back({start_id(st.id), progress_id(st.id)});
            }
        ids.spare = g_spare;
    }
    for (const uint32_t state : g_creature_timed) ids.creature.push_back(start_id(state)), ids.timed.push_back({start_id(state), progress_id(state)});
    const auto sorted = [](auto& list) {
        std::sort(list.begin(), list.end());
        list.erase(std::unique(list.begin(), list.end()), list.end());
    };
    sorted(ids.own), sorted(ids.creature), sorted(ids.timed);
    numbers::use(std::move(ids));
}

// Sets the state from the report, logs one line (and one per refused state), writes the status.
void publish() {
    const std::string graph = g_report.value("graph", "off");
    if (graph == "merged") g_state.store(KILN_PA_MERGED);
    else if (graph == "untouched") g_state.store(KILN_PA_UNTOUCHED);
    else g_state.store(KILN_PA_OFF);
    if (graph == "off" && g_off_reason.empty()) g_off_reason = g_report["reason"].is_string() ? g_report["reason"].get<std::string>() : "off";
    g_hash = g_report.value("graphHash", std::string(kZeroHash));
    g_hash_kept = keep(g_hash);
    keep_states();
    for (const std::string& e : g_errors) PA_W("playeranim: %s", e.c_str());
    size_t live = 0, refused = 0, unavailable = 0;
    std::set<std::string> mods_live;
    for (const State& st : g_states) {
        if (st.status && *st.status == "live") {
            ++live;
            mods_live.insert(st.mod);
        } else if (st.merge_unavailable) {
            ++unavailable;
        } else {
            ++refused;
            PA_W("playeranim: %s", st.reason ? st.reason->c_str() : "refused");
        }
    }
    if (graph == "merged")
        g_row_text = std::to_string(live) + " player state(s) of " + std::to_string(mods_live.size()) + " mod(s) are in the player's graph";
    else if (graph == "untouched")
        g_row_text = "every player state was refused (" + std::to_string(refused) + "): the game's player graph is served; the refusals are in kiln.log";
    report_row();
    if (graph == "merged") {
        const ojson& b = g_report["bytes"];
        PA_I("playeranim: %zu state(s) of %zu mod(s) merged into the player's graph: %zu machine(s), %llu -> %llu bytes, %.0f ms (types %.1f, clip facts %.1f, merge %.1f, put "
             "%.1f), hash %s%s",
             live, mods_live.size(), g_report["machines"].size(), b["before"].get<unsigned long long>(), b["after"].get<unsigned long long>(), g_times.total,
             g_times.types, g_times.facts, g_times.merge, g_times.put, g_hash.c_str(), refused ? (", " + std::to_string(refused) + " refused").c_str() : "");
    } else if (graph == "untouched") {
        PA_I("playeranim: no player state could be merged (%zu refused): the game's graph is untouched", refused);
    } else {
        PA_E("playeranim: off: %s: the game's graph is untouched, %zu state(s) unavailable", g_off_reason.c_str(), unavailable);
    }
    declare_state_refs();
    use_numbers();
    write_status();
}

void go_off(const std::string& why, uint32_t code = KILN_CAP_REASON_FAULTED) {
    g_off_reason = why;
    g_off_code = code;
    g_report = ojson::object();
    g_report["graph"] = "off";
    g_report["reason"] = why;
    g_report["graphHash"] = kZeroHash;
    g_states.clear();
    for (const ModStates& m : g_mods)
        for (State st : m.states) {
            if (!st.status) st.mark_unavailable(why);
            g_states.push_back(std::move(st));
        }
    std::stable_sort(g_states.begin(), g_states.end(), [](const State& a, const State& b) { return a.mod != b.mod ? a.mod < b.mod : a.name < b.name; });
    ojson states = ojson::array();
    for (const State& st : g_states) states.push_back(st.entry());
    g_report["states"] = std::move(states);
}

// ---- the villager graph's merge (villager.h), once ------------------------------------------------------------------------

void villager_off(const std::string& why, uint32_t code = KILN_CAP_REASON_FAULTED) {
    g_vstate.store(KILN_PA_OFF);
    g_voff_reason = why;
    g_voff_code = code;
    g_vhash = kZeroHash;
    g_ventered.clear();
}

// In a start with villager combat bodies (kiln.content's row villagers.combat.body, decided in the boot generation's prepare,
// before the game's entry point): the game's own villager and player graphs, merged and put once, pinned. Without bodies nothing
// is read and nothing is put. Runs before the player merge, so it reads the game's own player graph, never a merged one.
void villager_locked() {
    if (!g_cfg.villager) return villager_off("off by kiln/config/playeranim.json (\"villager\": false)", KILN_CAP_REASON_POLICY);
    KilnCapRow body{};
    body.size = sizeof body;
    const bool bodies = g_caps && g_caps->header.size >= offsetof(KilnCapsApi, find) + sizeof(void*) &&
                        g_caps->find && g_caps->find(KilnStr{kBodyRow, std::strlen(kBodyRow)}, &body) == KILN_OK && body.state == KILN_CAP_AVAILABLE;
    if (!bodies) {
        g_vstate.store(KILN_PA_UNTOUCHED);
        g_vrow_text = "no villager combat bodies in this start: the merge was not run; the game's villager graph is served";
        return;
    }
    const Clock::time_point t0 = Clock::now();
    std::string why;
    uint32_t code = KILN_CAP_REASON_FAULTED;
    if (!build_types(&why, &code)) return villager_off(why, code);
    Bytes v, p;
    const bool hv = read_resource(villager_graph_guid(), fnv1a(kGraphType), &v);
    const bool hp = read_resource(player_graph_guid(), fnv1a(kGraphType), &p);
    if (hp && g_game_raw.empty()) g_game_raw = p;  // the game's own player graph: the lookup's, too
    VillagerMergeResult r = merge_villager(hv ? &v : nullptr, hp ? &p : nullptr, *g_db, g_cfg.test_villager_missing_field);
    const Clock::time_point t1 = Clock::now();
    g_vms = ms_between(t0, t1);
    g_vreport = std::move(r.report);
    if (!r.graph) return villager_off(g_vreport.value("reason", std::string("the villager merge is off")));
    const KilnAssetKey k = key_of(villager_graph_guid(), fnv1a(kGraphType));
    const KilnResult rc = g_assets->resource_put(g_self, &k, r.graph->data(), r.graph->size(), KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN);
    g_vput = ms_between(t1, Clock::now());
    if (rc != KILN_OK) {
        g_vreport["graph"] = "off";
        return villager_off("kiln.assets refused the merged villager graph (resource_put " + std::to_string(rc) + ")");
    }
    g_vstate.store(KILN_PA_MERGED);
    g_vhash = g_vreport.value("graphHash", std::string(kZeroHash));
    g_ventered = std::move(r.entered);
    g_vrow_text = "the player's melee, block, hit, stun and die machines and the tools' harvest swing are in the villager graph (" +
                  std::to_string(g_vreport["styles"].size()) + " styles), hash " + g_vhash;
}

void villager_publish() {
    g_vhash_kept = keep(g_vhash);
    report_villager_row();
    const int32_t s = g_vstate.load();
    if (s == KILN_PA_MERGED) {
        const ojson& b = g_vreport["bytes"];
        PA_I("playeranim: villager graph: %zu node(s) of the player's combat machines and harvest swing nested under %s (%zu entry ids), %llu -> %llu bytes, %.0f ms (merge %.1f, "
             "put %.1f), hash %s",
             g_vreport["nodesAdded"].get<size_t>(), g_vreport["machine"].get<std::string>().c_str(), g_vreport["entryIds"].get<size_t>(),
             b["before"].get<unsigned long long>(), b["after"].get<unsigned long long>(), g_vms + g_vput, g_vms, g_vput, g_vhash.c_str());
    } else if (s == KILN_PA_UNTOUCHED) {
        PA_I("playeranim: villager graph: no villager combat bodies in this start: the game's villager graph is untouched");
    } else if (s == KILN_PA_OFF) {
        PA_E("playeranim: villager graph: off: %s: the game's villager graph is untouched, villagers fight with no moves of their own", g_voff_reason.c_str());
    }
}

// ---- the merge, once ------------------------------------------------------------------------------------------------------

constexpr uint32_t kPoseDuration = 216'000;

bool serve_stop_sequence() {
    Guid stop;
    Guid::parse(derive("kiln", "state", "actor-animation/stop"), &stop);
    return playback::register_sequence(*g_db, stop, {}, 6, "kiln.animation-stop");
}

bool serve_pose_sequence(const State& state) {
    Guid id, target;
    if (!Guid::parse(derive(state.mod, "state", "player-pose/" + state.name), &id) ||
        !Guid::parse(state.guid, &target)) return false;
    return playback::register_sequence(*g_db, id, target, kPoseDuration, state.mod + "." + state.name, /*allow_actions=*/true);
}

// Files predate kiln.boot and also belong to mods without OnBoot. A participating author's files
// wait for the same commit as its code. Code additionally requires its exact nonzero generation.
bool boot_includes(const std::string& mod, std::optional<uint64_t> generation = std::nullopt) {
    const auto* boot = static_cast<const KilnBootApiV1*>(g_api->service({KILN_BOOT_SERVICE, sizeof(KILN_BOOT_SERVICE) - 1}, KILN_BOOT_VERSION));
    if (!boot || boot->header.size < offsetof(KilnBootApiV1, owner_state) + sizeof(boot->owner_state) || !boot->owner_state)
        return !generation;
    KilnBootOwnerStateV1 status{};
    status.size = sizeof status;
    if (boot->owner_state({mod.data(), mod.size()}, &status) != KILN_OK) return false;
    if (!generation && status.state == KILN_BOOT_STATE_NOT_PARTICIPATING) return true;
    return status.state == KILN_BOOT_STATE_COMMITTED && (!generation || (*generation && status.generation == *generation));
}

void merge_locked() {
    const Clock::time_point t0 = Clock::now();
    std::string why;
    uint32_t code = KILN_CAP_REASON_FAULTED;
    if (!build_types(&why, &code)) return go_off(why, code);
    const Clock::time_point t1 = Clock::now();
    g_times.types = ms_between(t0, t1);
    std::vector<ClipFactsProvider::Mod> fm;
    for (const std::string& dir : g_folders) {
        ClipFactsProvider::Mod m;
        m.assets_dir = to_utf8(to_path(dir) / L"assets");
        m.has_json = read_file(to_path(m.assets_dir) / L"assets.json", &m.assets_json);
        if (!m.has_json || !boot_includes(kiln::boot::mod_id_of(to_path(dir)))) continue;
        m.assets_json = assets_manifest(std::move(m.assets_json));
        fm.push_back(std::move(m));
    }
    ClipFactsProvider::Game game;
    game.read = [](const Guid& g, uint32_t type, Bytes* out) { return read_resource(g, type, out); };
    game.has = [](const Guid& g, uint32_t type) { return has_resource(g, type); };
    ClipFactsProvider provider(*g_db, fm, [](const std::string& path, Bytes* out) {
        std::string s;
        if (!read_file(to_path(path), &s)) return false;
        out->assign(s.begin(), s.end());
        return true;
    }, game);
    for (const std::string& w : provider.warnings) PA_W("playeranim: %s: skipped for clip facts", w.c_str());
    // A manifest can veto a one-sided or conflicting clip. It cannot prove that kiln.assets
    // accepted the entry. Compare its header and companions with the effective resources at
    // readiness, using the same cached reader with no file overrides.
    ClipFactsProvider effective(*g_db, {}, {}, game);
    double facts_ms = 0;
    const ClipFactsFn facts = [&](const std::string& guid) {
        const Clock::time_point a = Clock::now();
        std::optional<ClipFacts> f = provider(guid);
        if (f && !fm.empty()) {
            try {
                if (effective(guid) != f) f.reset();
            } catch (const PyError& e) {
                if (e.type != "MergeOff" && e.type != "error") throw;
                f.reset();  // unreadable mod clip, just like a short header on disk
            }
        }
        facts_ms += ms_between(a, Clock::now());
        return f;
    };
    GraphSource src;
    src.read = [] {
        GraphRead r;
        if (read_resource(player_graph_guid(), fnv1a(kGraphType), &r.bytes)) {
            r.kind = GraphRead::Ok;
            g_game_raw = r.bytes;
        } else {
            r.kind = GraphRead::Error;
            r.error = std::string("kiln.assets has no ") + kGraphType + " " + kPlayerGraph;
        }
        return r;
    };
    MergeHooks hooks;
    hooks.missing_field = g_cfg.test_missing_field;
    MergeResult res = merge(src, *g_db, g_mods, facts, &hooks);
    std::set<std::pair<std::string, std::string>> refused_poses;
    std::optional<bool> stop;
    for (const State& state : res.states) {
        if (!state.pose || state.status != "live") continue;
        if (!stop.has_value()) stop = serve_stop_sequence();
        if (!*stop || !serve_pose_sequence(state)) refused_poses.emplace(state.mod, state.name);
    }
    if (!refused_poses.empty()) {
        // The network graph signature covers only usable poses. Preserve the rest of the graph if a pose's
        // generated sequence could not be published on this side.
        auto definitions = g_mods;
        for (ModStates& mod : definitions)
            for (State& state : mod.states)
                if (refused_poses.contains({state.mod, state.name}))
                    state.refuse("its boot animation sequence could not be served");
        res = merge(src, *g_db, definitions, facts, &hooks);
    }
    const Clock::time_point t2 = Clock::now();
    g_times.facts = facts_ms;
    g_times.merge = ms_between(t1, t2) - facts_ms;
    g_times.split = res.times;
    g_report = std::move(res.report);
    g_states = std::move(res.states);
    g_spare = std::move(res.spare_floats);
    for (const State& st : g_states)
        for (const std::string& w : st.warnings) PA_W("playeranim: mod %s, state %s: %s", st.mod.c_str(), st.name.c_str(), w.c_str());
    if (res.graph && std::any_of(g_states.begin(), g_states.end(), [](const State& st) { return st.timed && st.status == "live"; }) && !numbers::can_count(&why)) {
        res.graph = without_clock(*res.graph, *g_db, g_states);
        PA_W("playeranim: poses on the server's clock play by themselves here, from the moment they come: %s", why.c_str());
    }
    if (res.graph) {
        const KilnAssetKey k = key_of(player_graph_guid(), fnv1a(kGraphType));
        const KilnResult rc = g_assets->resource_put(g_self, &k, res.graph->data(), res.graph->size(), KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN);
        if (rc != KILN_OK) take_back("kiln.assets refused the merged graph (resource_put " + std::to_string(rc) + ")");
    }
    g_times.put = ms_between(t2, Clock::now());
    g_times.total = ms_between(t0, Clock::now());
}

void actor_resources() {
    std::string why;
    if (!build_types(&why)) return;
    playback::load_layouts(*g_db);
    numbers::load(*g_db);
    if (g_actor_sequences.empty()) return;
    if (!serve_stop_sequence()) {
        PA_W("playeranim: failed to serve the animation-only stop sequence");
        return;
    }
    for (const auto& [key, def] : g_actor_sequences) {
        const auto& [mod, name] = key;
        if (!boot_includes(mod, def.generation)) continue;
        Guid id;
        Guid::parse(derive(mod, "state", "actor-animation/" + name), &id);
        if (!playback::register_sequence(*g_db, id, def.state, def.duration, mod + "." + name))
            PA_W("playeranim: %s/%s: animation sequence could not be served", mod.c_str(), name.c_str());
        else {
            PA_I("playeranim: %s/%s: animation-only sequence %s%s", mod.c_str(), name.c_str(), id.text().c_str(), def.timed ? ", on the server's clock" : "");
            if (def.timed) g_creature_timed.push_back(fnv_guid(def.state));
        }
    }
}

void merge_boot_poses() {
    if (g_boot_poses.empty()) return;
    std::map<std::string, std::pair<std::string, ManifestFields>> manifests;
    for (const auto& folder : g_folders) {
        std::string text;
        if (!read_file(to_path(folder) / L"kiln.mod.json", &text)) continue;
        try {
            auto fields = mod_manifest(text, folder);
            if (fields.id) {
                const auto mod = *fields.id;
                manifests.emplace(mod, std::pair{folder, std::move(fields)});
            }
        } catch (const DefinitionError&) { }
    }
    std::map<std::string, size_t> file_counts;
    for (const ModStates& input : g_mods) ++file_counts[input.mod];
    std::map<std::string, size_t> boot_slots;
    for (const auto& [key, definition] : g_boot_poses) {
        const auto& [mod, name] = key;
        const auto manifest = manifests.find(mod);
        if (manifest == manifests.end() || !boot_includes(mod, definition.first)) continue;
        // PlayerAnimStates.DefinePose stages {"kind": "pose", ...}; PlayerAnimStates.Define a state, which has no "kind".
        const bool pose = definition.second.contains("kind");
        const char* what = pose ? "pose" : "state";
        // Preserve the file's definition if the mod declares the same state in two places.
        bool in_file = false;
        for (const ModStates& input : g_mods)
            if (input.mod == mod && std::any_of(input.states.begin(), input.states.end(),
                [&](const State& state) { return state.name == name; })) in_file = true;
        if (in_file) {
            PA_W("playeranim: %s/%s: OnBoot %s shadowed by player-states.json", mod.c_str(), name.c_str(), what);
            continue;
        }
        const auto& [folder, fields] = manifest->second;
        const ojson doc = {{"format", 1}, {"states", {{name, definition.second}}}};
        ModStates loaded;
        try {
            loaded = load_bytes(doc.dump(), mod, fields.side, fields.clients, pose ? "OnBoot player pose" : "OnBoot player state");
        } catch (const DefinitionError& e) {
            PA_W("playeranim: %s/%s: OnBoot %s rejected: %s", mod.c_str(), name.c_str(), what, e.what());
            continue;
        }
        for (State& st : loaded.states) st.from_boot = true;
        if (file_counts[mod] > 1) {
            const auto [slot, inserted] = boot_slots.emplace(mod, g_mods.size());
            if (inserted) g_mods.push_back(std::move(loaded));
            else
                for (State& st : loaded.states) g_mods[slot->second].states.push_back(std::move(st));
        } else {
            auto existing = std::find_if(g_mods.begin(), g_mods.end(),
                [&](const ModStates& input) { return input.mod == mod; });
            if (existing != g_mods.end()) {
                for (State& st : loaded.states) existing->states.push_back(std::move(st));
            } else {
                g_mods.push_back(std::move(loaded));
            }
        }
        g_dir_of[mod] = folder;
        g_state.store(KILN_PA_WAITING);
    }
}

void watch_mods();
void subscribe_ticks();

// No player state is merged: what creatures' sequences on the server's clock need still runs.
void only_creatures() {
    if (g_creature_timed.empty()) return;
    use_numbers();
    subscribe_ticks();
}

void KILN_CALL on_resources_ready(void*) {
    std::lock_guard lock(g_mu);
    if (g_started) return;
    g_started = true;
    try {
        actor_resources();
        merge_boot_poses();
    } catch (const std::exception& e) {
        PA_W("playeranim: boot animation setup failed: %s", e.what());
    }
    try {
        villager_locked();
    } catch (const std::exception& e) {
        villager_off(std::string("the villager merge failed: ") + e.what());
    } catch (...) {
        villager_off("the villager merge faulted");
    }
    villager_publish();
    if (g_state.load() != KILN_PA_WAITING) {  // neither files nor boot poses requested a player merge
        only_creatures();
        write_status();
        return;
    }
    try {
        // on_ready read the files before the host ran any author. Exclusion also applies when
        // construction failed, so a mod may have a file but no staged declaration at all.
        std::erase_if(g_mods, [](const ModStates& input) {
            if (boot_includes(input.mod)) return false;
            g_dir_of.erase(input.mod);
            PA_I("playeranim: %s is outside the committed boot generation, skipping its player states", input.mod.c_str());
            return true;
        });
        if (g_mods.empty()) {
            g_state.store(KILN_PA_UNTOUCHED);
            g_row_text = "no player states in this boot generation";
            report_row();
            only_creatures();
            write_status();
            return;
        }
        watch_mods();  // merge_boot_poses has now added the OnBoot-only authors
        merge_locked();
    } catch (const std::exception& e) {
        go_off(std::string("the merge failed: ") + e.what());
    } catch (...) {
        go_off("the merge faulted");
    }
    publish();
}

// ---- mods that go or change after the merge ---------------------------------------------------------------------------

// kiln/state/mods.json (Kiln.Host rewrites it after every load, unload and reload): a mod with player states that goes,
// comes back or is reloaded gets one line (states.h: mods_changes). Its states stay in the graph until the next start. Looked
// at from a tick at most once a second; never touches the graph.
std::mutex g_watch_mu;                 // the look below; one tick thread at a time
std::atomic<int64_t> g_next_look{0};   // steady clock, ms
std::set<std::string> g_watched;       // mods with player states (set at resource readiness, then read only)
fs::path g_mods_file;
fs::file_time_type g_mods_time{};
fs::file_time_type g_watch_since{};  // a mods.json written before this is the last session's (Wine reuses pids)
ModsLook g_mods_last;

void look_at_mods() {
    const int64_t now = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now().time_since_epoch()).count();
    int64_t due = g_next_look.load();
    if (now < due || !g_next_look.compare_exchange_strong(due, now + 1000)) return;
    std::unique_lock look(g_watch_mu, std::try_to_lock);
    if (!look) return;
    std::error_code ec;
    const fs::file_time_type t = fs::last_write_time(g_mods_file, ec);
    if (ec || t == g_mods_time) return;
    g_mods_time = t;
    if (t < g_watch_since) return;  // the last session's file: not a look (its pid may be this one's under Wine)
    std::string text;
    if (!read_file(g_mods_file, &text)) return;
    ModsLook seen = read_mods_state(text, GetCurrentProcessId());
    if (!seen.ok) return;  // broken, or another process's: wait for the next write
    const std::vector<std::string> lines = mods_changes(g_mods_last, seen, g_watched);
    g_mods_last = std::move(seen);
    if (lines.empty()) return;
    std::lock_guard lock(g_mu);
    for (const std::string& line : lines) {
        PA_I("playeranim: %s", line.c_str());
        g_changes.push_back(line);
    }
    write_status();
}
void KILN_CALL on_tick(const KilnTickInfo*, void*) {
    numbers::server_pre();
    look_at_mods();
}
void KILN_CALL on_client_tick(const KilnTickInfo* tick, void*) {
    numbers::client_pre(tick);
    look_at_mods();
}
void KILN_CALL on_prediction_tick(const KilnTickInfo* tick, void*) { numbers::prediction_pre(tick); }

void watch_mods() {
    g_mods_file = to_path(api_path(KILN_PATH_STATE)) / L"mods.json";
    for (const auto& [id, dir] : g_dir_of) g_watched.insert(id);
    subscribe_ticks();
}

// The server world's ticks, and on a client its own world's (a joined client has no server world).
void subscribe_ticks() {
    KilnHandle h = 0;
    if (g_api->subscribe_tick(g_self, KILN_TICK_PRE, &on_tick, nullptr, &h) != KILN_OK) PA_W("playeranim: no server tick: mods that go or change are not reported");
    if (g_api->side() != KILN_SIDE_CLIENT || g_api->size < offsetof(KilnApi, subscribe_world_tick) + sizeof(void*)) return;
    if (g_api->subscribe_world_tick(g_self, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_tick, nullptr, &h) != KILN_OK)
        PA_W("playeranim: no client world tick: mods that go or change are not reported on this client");
    g_api->subscribe_world_tick(g_self, KILN_WORLD_PREDICTION, KILN_TICK_PRE, &on_prediction_tick, nullptr, &h);  // without it the client world's clock is used
}

// ---- the table -------------------------------------------------------------------------------------------------------------

int32_t KILN_CALL t_state() { return g_state.load(); }
KilnStr KILN_CALL t_hash() {
    std::lock_guard lock(g_mu);
    return KilnStr{g_hash_kept, std::strlen(g_hash_kept)};
}

// The game's own graph, decoded once: after the boot merge read it, or now from kiln.assets (none merged: the game's own).
// false: not before the resource service is up, or this build's graph or types cannot be read.
bool ensure_game(std::string* why) {
    if (g_game) return true;
    if (!g_game_why.empty()) {
        *why = g_game_why;
        return false;
    }
    if (!g_assets) {
        *why = "kiln.assets isn't there";
        return false;
    }
    if (!build_types(why)) return false;
    if (g_game_raw.empty() && !read_resource(player_graph_guid(), fnv1a(kGraphType), &g_game_raw)) {
        g_game_raw.clear();
        *why = "the game's resource service isn't up yet";
        return false;
    }
    try {
        g_game = std::make_unique<GameStates>(*g_db, g_game_raw);
    } catch (const PyError& e) {
        g_game_why = "the game's player graph does not decode: " + e.type + ": " + e.text;
        *why = g_game_why;
        return false;
    } catch (...) {
        g_game_why = "the game's player graph does not decode";
        *why = g_game_why;
        return false;
    }
    return true;
}

void fill(const GameState& s, KilnPaGameState* out) {
    out->kind = s.kind == "overlay" ? KILN_PA_KIND_OVERLAY : KILN_PA_KIND_STATE;
    out->id = s.ids.empty() ? 0 : s.ids[0];
    out->id_count = static_cast<uint32_t>(s.ids.size());
    out->machine = KilnStr{s.machine.c_str(), s.machine.size()};  // g_game lives for the process
    out->name = KilnStr{s.name.c_str(), s.name.size()};
}

// The index-th state with that name (under g_mu): KILN_OK, KILN_ERR_NOT_FOUND (none, or index past the end) or
// KILN_ERR_UNAVAILABLE; *matches: how many states have the name.
KilnResult find_game(KilnStr name, uint32_t index, const GameState** out, uint32_t* matches) {
    std::string why;
    if (!ensure_game(&why)) return KILN_ERR_UNAVAILABLE;
    const auto found = g_game->find(std::string_view(name.ptr, name.len));
    if (matches) *matches = static_cast<uint32_t>(found.size());
    if (index >= found.size()) return KILN_ERR_NOT_FOUND;
    *out = found[index];
    return KILN_OK;
}

KilnResult ids_of(const GameState& s, uint32_t* out, size_t capacity, size_t* out_count) {
    if (out_count) *out_count = s.ids.size();
    if (capacity < s.ids.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::copy(s.ids.begin(), s.ids.end(), out);
    return KILN_OK;
}

KilnResult KILN_CALL t_game_state(KilnStr name, KilnPaGameState* out, uint32_t* out_matches) {
    if (!name.ptr || !out || out->size < sizeof(KilnPaGameState)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    const GameState* s = nullptr;
    const KilnResult rc = find_game(name, 0, &s, out_matches);
    if (rc == KILN_OK) fill(*s, out);
    return rc;
}

KilnResult KILN_CALL t_game_state_ids(KilnStr name, uint32_t* out, size_t capacity, size_t* out_count) {
    if (!name.ptr || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    const GameState* s = nullptr;
    const KilnResult rc = find_game(name, 0, &s, nullptr);
    if (rc != KILN_OK) {
        if (out_count) *out_count = 0;
        return rc;
    }
    return ids_of(*s, out, capacity, out_count);
}

KilnResult KILN_CALL t_game_state_at(KilnStr name, uint32_t index, KilnPaGameState* out) {
    if (!name.ptr || !out || out->size < sizeof(KilnPaGameState)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    const GameState* s = nullptr;
    const KilnResult rc = find_game(name, index, &s, nullptr);
    if (rc == KILN_OK) fill(*s, out);
    return rc;
}

KilnResult KILN_CALL t_game_state_ids_at(KilnStr name, uint32_t index, uint32_t* out, size_t capacity, size_t* out_count) {
    if (!name.ptr || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    const GameState* s = nullptr;
    const KilnResult rc = find_game(name, index, &s, nullptr);
    if (rc != KILN_OK) {
        if (out_count) *out_count = 0;
        return rc;
    }
    return ids_of(*s, out, capacity, out_count);
}

KilnResult KILN_CALL t_mod_state(KilnStr mod, KilnStr name, KilnPaState* out) {
    if (!mod.ptr || !name.ptr || !out || out->size < sizeof(KilnPaState)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    const std::string_view m(mod.ptr, mod.len), n(name.ptr, name.len);
    for (const KilnPaState& s : g_kept)
        if (std::string_view(s.mod.ptr, s.mod.len) == m && std::string_view(s.name.ptr, s.name.len) == n) {
            const uint32_t size = out->size;
            *out = s;
            out->size = size;
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

uint32_t KILN_CALL t_state_count() {
    std::lock_guard lock(g_mu);
    return static_cast<uint32_t>(g_kept.size());
}

// ---- the Gate's playerAnimation view kind ----
KilnResult KILN_CALL gate_read(void*, uint32_t field, const KilnGateKey&, KilnContentValue* out) {
    switch (field) {
    case 0: *out = kiln::clientgate::vint(t_state()); return KILN_OK;        // state
    case 1: *out = kiln::clientgate::vint(t_state_count()); return KILN_OK;  // states
    default: return KILN_ERR_INVALID_ARGUMENT;
    }
}
kiln::clientgate::Kind& gate_kind() {
    namespace gs = kiln::gate::schema;
    static kiln::clientgate::Kind k = [] {
        kiln::clientgate::Callbacks cb;
        cb.read = &gate_read;
        return kiln::clientgate::Kind(gs::kPlayerAnimationRegistry, gs::kPlayerAnimationFields, gs::kPlayerAnimationFieldCount, nullptr, 0,
                                      gs::kPlayerAnimationKey, KILN_WORLD_CLIENT, gs::kPlayerAnimationSide, cb,
                                      KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
    }();
    return k;
}

KilnResult KILN_CALL t_state_at(uint32_t index, KilnPaState* out) {
    if (!out || out->size < sizeof(KilnPaState)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    if (index >= g_kept.size()) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size;
    *out = g_kept[index];
    out->size = size;
    return KILN_OK;
}

// What define_json decided before anything is kept. The declaration is staged only once the answer fits.
struct StageAnswer {
    KilnResult rc = KILN_OK;
    std::string reason;          // why it is refused; empty when staged or when it is the same declaration again
    std::function<void()> keep;  // null when there is nothing new to keep
};

StageAnswer refuse_define(KilnResult rc, std::string why) { return {rc, std::move(why), {}}; }

const char* boot_state_text(uint32_t state) {
    switch (state) {
    case KILN_BOOT_STATE_NOT_PARTICIPATING: return "has no OnBoot in this start";
    case KILN_BOOT_STATE_STAGED: return "is staged for commit";
    case KILN_BOOT_STATE_COMMITTED: return "has finished its OnBoot";
    default: return "is out of this start's boot generation";
    }
}

// A boot declaration is checked and copied now; it is used only if its author's generation commits. The author must be in
// its own OnBoot at that generation (kiln.boot's open author), so a stale or foreign generation never takes a name. Runtime
// graph definitions keep the existing refusal. An OnBoot declaration never writes to the running graph or registers a live
// resource. No count limit: the merge refuses a state the graph has no room for (kMaxGlobal), each with its reason.
StageAnswer decide_define(KilnStr json, std::unique_lock<std::mutex>& lock) {
    if (!json.ptr || !json.len) return refuse_define(KILN_ERR_INVALID_ARGUMENT, "define_json takes one JSON object");
    if (g_started)
        return refuse_define(KILN_ERR_UNAVAILABLE, "the player's graph is already merged for this process: a definition from code is "
                                                   "taken only in its mod's OnBoot, before the game's resources come up");
    if (!g_cfg.enabled) return refuse_define(KILN_ERR_UNAVAILABLE, "the player graph merge is off by kiln/config/playeranim.json");
    if (!g_assets) return refuse_define(KILN_ERR_UNAVAILABLE, "kiln.assets is not loaded: this side cannot serve a merged player graph");
    // As in engine/profiles.cpp, reject repeated keys before the JSON object silently replaces them. Stop at the
    // reader's depth bound before copying, comparing or dumping a recursive value. A raw NUL would end parsing early.
    if (std::memchr(json.ptr, 0, json.len)) return refuse_define(KILN_ERR_INVALID_ARGUMENT, "unexpected NUL in define_json");
    ojson doc;
    try {
        std::vector<std::set<std::string>> objects;
        doc = ojson::parse(json.ptr, json.ptr + json.len, [&](int depth, ojson::parse_event_t event, ojson& value) {
            if (depth > kMaxJsonDepth)
                throw DefinitionError("a definition nested deeper than " + std::to_string(kMaxJsonDepth) + " levels");
            if (event == ojson::parse_event_t::object_start) objects.emplace_back();
            else if (event == ojson::parse_event_t::object_end) objects.pop_back();
            else if (event == ojson::parse_event_t::key && !objects.back().insert(value.get<std::string>()).second)
                throw DefinitionError("key " + value.dump() + " given twice");
            return true;
        }, false);
    } catch (const DefinitionError& e) {
        return refuse_define(KILN_ERR_INVALID_ARGUMENT, e.what());
    }
    if (!doc.is_object()) return refuse_define(KILN_ERR_INVALID_ARGUMENT, "define_json takes one JSON object");
    if (!doc.contains("generation"))
        return refuse_define(KILN_ERR_UNAVAILABLE, "a definition from code is taken only in its mod's OnBoot, with the boot generation: "
                                                   "call it from OnBoot (\"boot\": true in kiln.mod.json) or write the state in "
                                                   "assets/player-states.json");
    try {
        const auto mod = doc.at("mod").get<std::string>();
        const auto name = doc.at("name").get<std::string>();
        if (mod.empty() || mod.size() > 64 || mod.find_first_not_of("abcdefghijklmnopqrstuvwxyz0123456789-_.") != std::string::npos)
            return refuse_define(KILN_ERR_INVALID_ARGUMENT, "\"mod\": a Kiln mod id (1 to 64 of a-z, 0-9, '-', '_' and '.')");
        const std::string prefix = "mod " + mod + ", state " + name + ": ";
        if (name.empty() || name.size() > 256 || name.find('/') != std::string::npos || name.find('\0') != std::string::npos)
            return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "a state name has 1 to 64 characters and no '/'");
        if (!doc.at("generation").is_number_unsigned() || !doc.at("generation").get<uint64_t>())
            return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "\"generation\": the OnBoot generation, a whole number above 0");
        const auto generation = doc.at("generation").get<uint64_t>();
        if (doc.contains("playerState") && (doc.contains("pose") || doc.contains("state") || doc.contains("duration")))
            return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "a playerState cannot also declare a pose or actor sequence");

        // Do not nest the animation and boot locks. The host opens and closes frames synchronously on the boot
        // thread, so a successful open check stays valid through the insertion below. Resources can race us.
        const auto* api = g_api;
        lock.unlock();
        const auto* boot = api && api->service ? static_cast<const KilnBootApiV1*>(
            api->service({KILN_BOOT_SERVICE, sizeof(KILN_BOOT_SERVICE) - 1}, KILN_BOOT_VERSION)) : nullptr;
        KilnBootOwnerStateV1 owner{};
        owner.size = sizeof owner;
        if (!boot || boot->header.size < offsetof(KilnBootApiV1, owner_state) + sizeof(boot->owner_state) || !boot->owner_state ||
            boot->owner_state({mod.data(), mod.size()}, &owner) != KILN_OK)
            return refuse_define(KILN_ERR_UNAVAILABLE, prefix + "kiln.boot cannot say whether mod " + mod + " is in its OnBoot on this core");
        if (owner.state != KILN_BOOT_STATE_STAGED || owner.generation != generation)
            return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "generation " + std::to_string(generation) + " is not mod " + mod +
                                                                "'s OnBoot: kiln.boot has generation " + std::to_string(owner.generation) +
                                                                " and the mod " + boot_state_text(owner.state));

        // STAGED lasts through finish_owner(ACCEPT) until commit. Check the actual interval, including its thread.
        // Older cores lack the private view. Keep the original pose and actor forms working there.
        using namespace kiln::boot_svc;
        const auto* authors = static_cast<const AuthorApi*>(api->service({author_service, sizeof(author_service) - 1}, author_version));
        if (!authors ? doc.contains("playerState") :
            (authors->header.size < sizeof(AuthorApi) || authors->header.version != author_version || !authors->open))
            return refuse_define(KILN_ERR_UNAVAILABLE, prefix + "kiln.boot cannot check an open OnBoot on this core");
        if (authors && !authors->open({mod.data(), mod.size()}, generation))
            return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "only this mod's open OnBoot on the boot thread can define it");

        lock.lock();
        if (g_started) return refuse_define(KILN_ERR_UNAVAILABLE, prefix + "the player's graph is already merged for this process");
        const auto key = std::pair{mod, name};
        const auto staged_once = [&](const ojson& definition) -> StageAnswer {
            const auto it = g_boot_poses.find(key);
            if (it == g_boot_poses.end()) return {KILN_OK, {}, [key, generation, definition] { g_boot_poses.emplace(key, std::pair{generation, definition}); }};
            if (it->second.first == generation && it->second.second == definition) return {};
            return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "already declared in this start's OnBoot with another definition");
        };
        // The same, for a definition as player-states.json writes it: checked now by the file's reader.
        const auto read_once = [&](const ojson& definition, const char* what) -> StageAnswer {
            const ojson file = {{"format", kFormat}, {"states", {{name, definition}}}};
            ModStates loaded;
            try {
                loaded = load_bytes(file.dump(-1, ' ', false, ojson::error_handler_t::replace), mod, std::string("both"), std::string("mod"), what);
            } catch (const DefinitionError& e) {
                return refuse_define(KILN_ERR_INVALID_ARGUMENT, e.what());
            }
            if (loaded.states.size() != 1) return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "not one player state");
            if (const State& st = loaded.states[0]; st.status && *st.status == "refused")
                return refuse_define(KILN_ERR_INVALID_ARGUMENT, st.reason ? *st.reason : prefix + "refused by the reader");
            return staged_once(definition);
        };
        if (const auto state = doc.find("playerState"); state != doc.end()) {
            // PlayerAnimStates.Define
            if (state->is_object() && state->contains("kind"))
                return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "\"kind\" is not a player state's key: a pose is declared with "
                                                                         "PlayerAnimStates.DefinePose");
            return read_once(*state, "OnBoot player state");
        }
        if (const auto pose = doc.find("pose"); pose != doc.end()) {
            if (!pose->is_object() || pose->value("kind", "") != "pose")
                return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "\"pose\": an object with \"kind\": \"pose\"");
            const bool more = pose->contains("blend") || pose->contains("loop") || pose->contains("timed");  // DefinePlayerPose
            return more ? read_once(*pose, "OnBoot player pose") : staged_once(*pose);
        }
        if (!doc.contains("state") && !doc.contains("duration"))
            return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "define_json takes \"playerState\", \"pose\", or \"state\" and \"duration\"");
        const auto& ticks = doc.at("duration");
        Guid target;
        if (!ticks.is_number_unsigned() || ticks.get<uint64_t>() < 6 || ticks.get<uint64_t>() > 216'000 ||
            !Guid::parse(doc.at("state").get<std::string>(), &target) || target.zero())
            return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "\"state\": a GUID and \"duration\": 6 to 216000 ticks of 60 Hz");
        const auto duration = static_cast<uint32_t>(ticks.get<uint64_t>());
        const bool timed = doc.value("timed", false);  // ActorAnimations.DefineTimedSequence
        const auto it = g_actor_sequences.find(key);
        if (it == g_actor_sequences.end())
            return {KILN_OK, {}, [key, generation, target, duration, timed] { g_actor_sequences.emplace(key, ActorSequenceDefinition{generation, target, duration, timed}); }};
        if (it->second.generation == generation && it->second.duration == duration && it->second.state == target && it->second.timed == timed) return {};
        return refuse_define(KILN_ERR_INVALID_ARGUMENT, prefix + "already declared in this start's OnBoot with another definition");
    } catch (const ojson::exception&) {
        return refuse_define(KILN_ERR_INVALID_ARGUMENT, "a definition has \"mod\", \"name\" and \"generation\", then \"playerState\", \"pose\", "
                                                        "or \"state\" and \"duration\"");
    }
}

// The answer is {"status": "pending"} once staged (or already the same declaration), else {"status": "refused", "reason"}.
// *out_len is its length. The declaration is kept only when the whole answer fits `report` (or no report is asked for):
// KILN_ERR_BUFFER_TOO_SMALL stages nothing, so the caller's retry with *out_len bytes stages it once.
KilnResult KILN_CALL t_define(KilnStr json, char* report, size_t capacity, size_t* out_len) {
    if (out_len) *out_len = 0;
    try {
        std::unique_lock lock(g_mu);
        StageAnswer answer = decide_define(json, lock);
        const ojson reply = answer.rc == KILN_OK ? ojson{{"status", "pending"}} : ojson{{"status", "refused"}, {"reason", answer.reason}};
        const std::string text = reply.dump(-1, ' ', false, ojson::error_handler_t::replace);
        if (report && capacity < text.size()) {
            if (out_len) *out_len = text.size();
            return KILN_ERR_BUFFER_TOO_SMALL;
        }
        if (answer.rc == KILN_OK && answer.keep) answer.keep();
        if (report) std::memcpy(report, text.data(), text.size());
        if (out_len) *out_len = text.size();
        return answer.rc;
    } catch (const std::exception& e) {
        PA_W("playeranim: define_json failed: %s", e.what());
    } catch (...) {
        PA_W("playeranim: define_json failed");
    }
    return KILN_ERR_INTERNAL;
}
KilnResult KILN_CALL t_prune(KilnStr, KilnStr) { return KILN_ERR_UNAVAILABLE; }

KilnResult KILN_CALL t_status(char* buf, size_t cap, size_t* out_len) {
    std::string text;
    {
        std::lock_guard lock(g_mu);
        text = status_text();
    }
    if (out_len) *out_len = text.size();
    if (!buf || cap < text.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, text.c_str(), text.size() + 1);
    return KILN_OK;
}

KilnResult KILN_CALL t_pose_info(KilnStr mod, KilnStr name, KilnPaPoseInfo* out) {
    if (!mod.ptr || !name.ptr || !out || out->size < sizeof(KilnPaPoseInfo)) return KILN_ERR_INVALID_ARGUMENT;
    const std::string_view m(mod.ptr, mod.len), n(name.ptr, name.len);
    std::lock_guard lock(g_mu);
    for (const State& st : g_states) {
        if (st.mod != m || st.name != n) continue;
        if (!st.pose || !st.status || *st.status != "live") break;
        KilnPaPoseInfo info{};
        info.size = out->size;
        info.start = st.timed ? start_id(st.id) : 0;
        for (const auto& [number, id] : st.numbers())
            if (info.count < std::size(info.numbers)) info.numbers[info.count++] = id;
        *out = info;
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}

int32_t KILN_CALL t_villager_state() { return g_vstate.load(); }
KilnStr KILN_CALL t_villager_hash() {
    std::lock_guard lock(g_mu);
    return KilnStr{g_vhash_kept, std::strlen(g_vhash_kept)};
}
int32_t KILN_CALL t_villager_enters(uint32_t id) {
    if (g_vstate.load() != KILN_PA_MERGED) return 0;
    std::lock_guard lock(g_mu);
    return std::binary_search(g_ventered.begin(), g_ventered.end(), id) ? 1 : 0;
}

const KilnPlayerAnimApi kTable = {
    {sizeof(KilnPlayerAnimApi), KILN_PLAYERANIM_VERSION},
    &t_state,
    &t_hash,
    &t_game_state,
    &t_game_state_ids,
    &t_mod_state,
    &t_state_count,
    &t_state_at,
    &t_define,
    &t_prune,
    &t_status,
    &t_game_state_at,
    &t_game_state_ids_at,
    &t_villager_state,
    &t_villager_hash,
    &t_villager_enters,
    &playback::capture,
    &playback::locomotion,
    &playback::sequence_asset,
    &playback::sequence_frame,
    &playback::sequence_change,
    &t_pose_info,
    &numbers::pose_numbers,
    &playback::clock_now,
};

// kiln/config/playeranim.json. Missing or broken: the defaults.
Config read_config() {
    Config c;
    const std::string dir = api_path(KILN_PATH_CONFIG);
    if (dir.empty()) return c;
    std::string text;
    const fs::path p = to_path(dir) / L"playeranim.json";
    if (!read_file(p, &text)) return c;
    const nlohmann::json j = nlohmann::json::parse(text, nullptr, false, true);
    if (j.is_discarded() || !j.is_object()) {
        PA_W("playeranim: %s isn't valid JSON: using the defaults", to_utf8(p).c_str());
        return c;
    }
    if (j.contains("enabled") && j["enabled"].is_boolean()) c.enabled = j["enabled"].get<bool>();
    if (j.contains("testMissingField") && j["testMissingField"].is_string()) c.test_missing_field = j["testMissingField"].get<std::string>();
    if (!c.test_missing_field.empty()) PA_W("playeranim: lab switch testMissingField: the merge takes field '%s' as missing", c.test_missing_field.c_str());
    if (j.contains("villager") && j["villager"].is_boolean()) c.villager = j["villager"].get<bool>();
    if (j.contains("testVillagerMissingField") && j["testVillagerMissingField"].is_string()) c.test_villager_missing_field = j["testVillagerMissingField"].get<std::string>();
    if (!c.test_villager_missing_field.empty())
        PA_W("playeranim: lab switch testVillagerMissingField: the villager merge takes field '%s' as missing", c.test_villager_missing_field.c_str());
    return c;
}

// Recover names only for diagnostics; a partially parsed file can never contribute a live definition.
ModStates refused_file(const std::string& text, const std::string& mod, const std::string& why) {
    std::set<std::string> names;
    bool states = false;
    [[maybe_unused]] const auto diagnostic = ojson::parse(text, [&](int depth, ojson::parse_event_t event, ojson& value) {
        if (event == ojson::parse_event_t::key) {
            if (depth == 1) states = value == "states";
            else if (depth == 2 && states) names.insert(value.get<std::string>());
        }
        return true;
    }, false);
    if (names.empty()) names.insert("<file>");  // no trustworthy state name survived; expose the file refusal in All
    ModStates m;
    m.mod = mod;
    for (const std::string& name : names) {
        State st;
        st.mod = mod; st.name = name; st.guid = derive(mod, "state", name); st.id = fnv_guid_text(st.guid);
        st.refuse(why);
        m.states.push_back(std::move(st));
    }
    return m;
}

// After every service's kiln_plugin_main: kiln.assets and kiln.types are registered, the resource service isn't up yet.
void KILN_CALL on_ready(void*) {
    std::unique_lock lock(g_mu);
    g_assets = static_cast<const KilnAssetsApi*>(g_api->service(KilnStr{KILN_ASSETS_SERVICE, sizeof(KILN_ASSETS_SERVICE) - 1}, KILN_ASSETS_VERSION));
    g_types = static_cast<const KilnTypesApi*>(g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, KILN_TYPES_VERSION));
    playback::bind(g_api, g_self, g_assets, g_types);
    numbers::bind(g_api, g_self, static_cast<const KilnWorldApi*>(g_api->service(KilnStr{KILN_WORLD_SERVICE, sizeof(KILN_WORLD_SERVICE) - 1}, KILN_WORLD_VERSION)), g_caps);
    if (!g_assets || g_assets->header.size < offsetof(KilnAssetsApi, when_resources_ready) + sizeof(void*) ||
        !g_assets->when_resources_ready || !g_assets->resource_read || !g_assets->resource_put) {
        g_assets = nullptr;
        go_off("kiln.assets or its resource callbacks are unavailable", KILN_CAP_REASON_SERVICE_MISSING);
        villager_off("kiln.assets or its resource callbacks are unavailable", KILN_CAP_REASON_SERVICE_MISSING);
        villager_publish();
        publish();  // writes status.json for both graphs
        return;
    }
    g_watch_since = fs::file_time_type::clock::now();
    size_t files = 0;
    try {
        for (const std::string& dir : mod_folders()) {
            g_folders.push_back(dir);
            const fs::path base = to_path(dir), file = base / L"assets" / L"player-states.json";
            std::error_code ec;
            if (!fs::exists(file, ec)) continue;
            ++files;
            std::string man, text, mod = to_utf8(base.filename());  // folder identity if the manifest has no readable id
            const bool readable = read_file(file, &text);
            try {
                if (!read_file(base / L"kiln.mod.json", &man))
                    throw DefinitionError(to_utf8(file) + ": no kiln.mod.json above it: player states need the mod's id");
                const ManifestFields mf = mod_manifest(man, to_utf8(base / L"kiln.mod.json"));
                mod = *mf.id;
                if (!readable) throw DefinitionError("mod " + mod + ": " + to_utf8(file) + ": cannot be read");
                g_mods.push_back(load_bytes(text, mod, mf.side, mf.clients, to_utf8(file)));
                g_dir_of[mod] = dir;
            } catch (const DefinitionError& e) {
                g_errors.push_back(e.what());
                g_mods.push_back(refused_file(text, mod, e.what()));
            }
        }
    } catch (const std::exception& e) {
        g_errors.push_back(std::string("reading the mods' player states failed: ") + e.what());
    }
    size_t states = 0;
    for (const ModStates& m : g_mods) states += m.states.size();
    if (states == 0) {
        // No file states. OnBoot poses may still require a player graph merge at resource readiness.
        g_state.store(KILN_PA_UNTOUCHED);
        for (const std::string& e : g_errors) PA_W("playeranim: %s", e.c_str());
        // the log line keeps "no mod defines a player state" (docs/kiln/modding/animations.md, mods/tests/player-anim-test)
        const std::string why = files == 0 ? std::string("no mod defines a player state in a player-states.json")
                                           : std::to_string(files) + " player-states.json file(s), no state in them";
        g_row_text = why + ": the game's player graph is served unless a mod defines a player state or pose in OnBoot";
        report_row();
        PA_I("playeranim: %s: the game's graph is untouched unless a mod defines a player state or pose in OnBoot", why.c_str());
        write_status();
        // the villager graph's merge still waits for the resource service (bodies are decided after this, in the boot generation)
        const auto* assets = g_assets;
        lock.unlock();
        if (assets->when_resources_ready(&on_resources_ready, nullptr) != KILN_OK) {
            lock.lock();
            g_started = true;  // no callback can consume further boot declarations
            villager_off("kiln.assets has no resource service on this build", KILN_CAP_REASON_SERVICE_MISSING);
            villager_publish();
            write_status();
        }
        return;
    }
    g_state.store(KILN_PA_WAITING);
    PA_I("playeranim: %zu player state(s) of %zu mod(s) to merge when the game's resources come up", states, g_mods.size());
    const auto* assets = g_assets;  // the table is process-lived; everything else below is protected again on failure
    lock.unlock();  // assets may call on_resources_ready synchronously, and it takes g_mu itself
    if (assets->when_resources_ready(&on_resources_ready, nullptr) != KILN_OK) {
        lock.lock();
        g_started = true;
        go_off("kiln.assets has no resource service on this build", KILN_CAP_REASON_SERVICE_MISSING);
        villager_off("kiln.assets has no resource service on this build", KILN_CAP_REASON_SERVICE_MISSING);
        villager_publish();
        publish();  // writes status.json for both graphs
    }
}

}  // namespace
}  // namespace kpa

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    using namespace kpa;
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_self = owner;
    info->id = KilnStr{KILN_PLAYERANIM_SERVICE, sizeof(KILN_PLAYERANIM_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    const KilnResult rc = api->register_service(owner, KilnStr{KILN_PLAYERANIM_SERVICE, sizeof(KILN_PLAYERANIM_SERVICE) - 1}, &kTable);
    if (rc != KILN_OK) return rc;
    std::string why;
    if (!gate_kind().attach(static_cast<const KilnGateInternalApi*>(api->service(kiln::clientgate::str(KILN_GATE_INTERNAL_SERVICE), KILN_GATE_INTERNAL_VERSION)),
                            nullptr, owner, &why))
        PA_I("playeranim: not on the Gate (%s)", why.c_str());
    // kiln.caps is in the core and set up before any service DLL loads: here already, so the policy cases report at once
    g_caps = static_cast<const KilnCapsApi*>(api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, KILN_CAPS_VERSION));
    if (g_caps && g_caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*)) g_caps = nullptr;
    g_cfg = read_config();
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    api->build_info(&bi);
    if (!g_cfg.enabled || !bi.hooks_enabled) {
        std::lock_guard lock(g_mu);
        g_off_reason = !g_cfg.enabled ? "off by kiln/config/playeranim.json" : "hooks disabled (safe idle)";
        g_off_code = KILN_CAP_REASON_POLICY;
        g_state.store(KILN_PA_OFF);
        report_row();
        villager_off(g_off_reason, KILN_CAP_REASON_POLICY);
        report_villager_row();
        PA_I("playeranim: %s: the game's graph is untouched", g_off_reason.c_str());
        write_status();
        return KILN_OK;
    }
    info->on_ready = &on_ready;
    return KILN_OK;
}
