// SPDX-License-Identifier: MIT
// 33.24: kiln.gamedata reads the game's resources only while the game has them. The config vocabulary's 2 s refresh
// (gamedata_walk.cpp configs_build) ran 17 ms into a server's exit, from kiln.content's exit step (the live registry
// report's map key facts), after the game had freed its resources: kiln.assets' list call faulted (caught,
// KILN_GF_ERR_FAULTED). The real lifecycle (gamedata_api.cpp gd_world_ready / gd_world_reset), the real resource reads
// (gamedata_res.cpp) and the real vocabulary (gamedata_walk.cpp) over a fake kiln.assets that counts the game calls:
// none after a world stopped, none after the exit began, the refresh resumes when a new world starts; an unreadable list
// is no empty one (the vocabulary keeps its names). No game, no Wine.
#include <windows.h>
#include <array>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <thread>
#include "../gamedata.h"

// Only the diagnostic VirtualQuery in gd_world_ready uses Windows here; the fake has no template resources.
struct MEMORY_BASIC_INFORMATION {
    void* BaseAddress = nullptr;
    void* AllocationBase = nullptr;
    size_t RegionSize = 0;
    unsigned long Protect = 0, Type = 0;
};
constexpr unsigned long MEM_PRIVATE = 0x20000, MEM_IMAGE = 0x1000000;
inline size_t VirtualQuery(const void*, MEMORY_BASIC_INFORMATION*, size_t) { return 0; }
#include "../gamedata_api.cpp"

namespace {
constexpr uint32_t kProgramHash = 0x5150a001, kVariableHash = 0x5150a002;
constexpr uint32_t kManaCost = 0xaf236ece;  // a C++-read config id (gamedata_walk.cpp kBuiltin)
constexpr uintptr_t kWorld = 0xa100, kNextWorld = 0xa200;
KilnApi api{};
KilnAssetsApi assets{};
kc::gd::TType program, variable, u32;
unsigned list_calls = 0, data_calls = 0;
size_t programs_listed = 3;
bool list_unreadable = false;
int checks = 0;

void check(bool yes, const char* what) {
    ++checks;
    if (!yes) throw std::runtime_error(what);
}
KilnResult KILN_CALL resource_list(uint32_t type, KilnAssetKey* out, size_t cap, size_t* n) {
    ++list_calls;
    *n = 0;
    if (list_unreadable) return KILN_ERR_UNAVAILABLE;  // what kiln.assets answers when the game's list call faults
    if (type != kProgramHash) return KILN_OK;
    *n = programs_listed;
    if (cap < programs_listed) return programs_listed ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    for (size_t i = 0; i < programs_listed; ++i) {
        out[i] = KilnAssetKey{};
        out[i].guid[0] = static_cast<uint8_t>(i + 1);
        out[i].type = type;
    }
    return KILN_OK;
}
KilnResult KILN_CALL resource_data(const KilnAssetKey*, const void**, size_t*) {
    ++data_calls;
    return KILN_ERR_NOT_FOUND;  // the programs' bytes are not needed: only whether the game is asked
}
unsigned game_calls() { return list_calls + data_calls; }
void forget_calls() { list_calls = data_calls = 0; }
// the vocabulary looks again only 2 s after its last look (gamedata_walk.cpp configs_build)
void past_refresh_interval() { std::this_thread::sleep_for(std::chrono::milliseconds(2100)); }
// what the live registry report asks at the exit (registry_live.cpp map_key_facts): may it build, so may it refresh
int declared() { return kc::gd::config_declared(kManaCost, true); }

void types() {
    u32 = {};
    u32.name = u32.brief = "uint32", u32.kind = kc::gd::K_U32, u32.size = 4;
    program = {};
    program.name = "keen::ImpactProgram", program.brief = "ImpactProgram", program.hash = kProgramHash, program.kind = kc::gd::K_STRUCT;
    program.fields = {{"dataLayout", reinterpret_cast<uintptr_t>(&u32), 0}};
    variable = {};
    variable.name = "keen::ImpactVariable", variable.brief = "ImpactVariable", variable.hash = kVariableHash;
    variable.kind = kc::gd::K_STRUCT, variable.size = 16;
    variable.fields = {{"configId", reinterpret_cast<uintptr_t>(&u32), 0},
                       {"dbgName", reinterpret_cast<uintptr_t>(&u32), 4},
                       {"type", reinterpret_cast<uintptr_t>(&u32), 12}};
}

void fixture() {
    types();
    api.on_world_thread = [](uint32_t) -> bool { return true; };
    api.singleton = [](uintptr_t, KilnStr) -> uintptr_t { return 0; };
    api.constant = [](KilnStr, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    assets = {};
    assets.header.size = sizeof assets;
    assets.resource_data = resource_data;
    assets.resource_list = resource_list;
    kc::g_api = &api;
    programs_listed = 3;
    list_unreadable = false;
}

// A server's first start: something asked for the vocabulary before the game had listed its programs, less than 2 s before
// the data packs were applied. A rule that names a config by its name was refused ("unknown config") until the next start.
void programs_that_come_late_are_read_at_once() {
    programs_listed = 0;
    kc::gd_world_ready(kWorld, KILN_WORLD_SERVER);
    check(declared() == 2, "no programs yet: the vocabulary says it has not seen them");
    programs_listed = 3;
    check(declared() == 1, "the programs are read at the next ask, not 2 s later");
    forget_calls();
    check(declared() == 1 && game_calls() == 0, "once read, the next look is 2 s away again");
}

// A world runs: the vocabulary is read from the game's programs and refreshed every 2 s at most (the baseline: the
// refresh does ask the game while a world runs).
void world_runs_and_refreshes() {
    kc::gd_world_ready(kWorld, KILN_WORLD_SERVER);
    check(kc::gd::res_ready(), "a ready world's resources can be read");
    check(declared() == 1, "ManaCost is a C++-read config once the programs are read");
    forget_calls();
    past_refresh_interval();
    check(declared() == 1, "still declared after a refresh");
    check(list_calls >= 1, "while the world runs, the refresh asks the game for its programs");
}

// world-stopped: the game may free its resources (a host going back to the menu, the game closing its worlds before its
// exit); the refresh and every other read leave the game alone until the next world is ready.
void no_refresh_after_world_stopped() {
    kc::gd_world_reset();
    check(!kc::gd::res_ready(), "a stopped world's resources are not readable");
    forget_calls();
    past_refresh_interval();
    check(declared() == 1, "the vocabulary keeps what it read while the world ran");
    const uint8_t guid[16] = {1};
    std::vector<std::array<uint8_t, 16>> keys;
    check(!kc::gd::res_list(kProgramHash, &keys) && keys.empty(), "no list after the world stopped");
    check(kc::gd::res_data(guid, kProgramHash) == 0, "no data after the world stopped");
    check(game_calls() == 0, "no game call after the world stopped (the refresh is gated)");
}

// a new world: the refresh resumes
void refresh_resumes_in_a_new_world() {
    kc::gd_world_reset();
    past_refresh_interval();
    check(declared() == 1, "gated refresh in the menu");
    programs_listed = 5;  // the next world serves more programs (a mod's tools/impact program): the vocabulary sees them
    kc::gd_world_ready(kNextWorld, KILN_WORLD_SERVER);
    check(kc::gd::res_ready(), "the next world's resources can be read");
    forget_calls();
    past_refresh_interval();
    check(declared() == 1, "declared in the next world");
    check(list_calls >= 1, "the refresh asks the game again in the next world");
    // the vocabulary is rebuilt from the next world's programs (5 now, 3 before): each one's data is read once
    check(data_calls == 5, "the next world's refresh reads each of its 5 programs");
}

// exit-begun: kiln.content's exit step (on_unload) closes the reads for good, a world running or not
void no_refresh_after_exit_begun() {
    kc::gd_world_ready(kWorld, KILN_WORLD_SERVER);
    kc::gd::res_exit_begins();
    check(!kc::gd::res_ready(), "no resource reads once the exit began");
    forget_calls();
    past_refresh_interval();
    check(declared() == 1, "the exit's report still gets the vocabulary's facts");
    const uint8_t guid[16] = {1};
    std::vector<std::array<uint8_t, 16>> keys;
    check(!kc::gd::res_list(kProgramHash, &keys) && kc::gd::res_data(guid, kProgramHash) == 0, "no list, no data at the exit");
    check(game_calls() == 0, "no game call after the exit began (the refresh is gated)");
    kc::gd_world_ready(kNextWorld, KILN_WORLD_SERVER);  // a world the exit raced with: still closed
    check(!kc::gd::res_ready(), "a world after the exit began does not open the reads again");
}

// An unreadable list (kiln.assets KILN_ERR_UNAVAILABLE: the game's list call faulted) is no empty one: the refresh used to
// take it for "0 impact programs" and rebuild the vocabulary from nothing.
void unreadable_list_keeps_the_vocabulary() {
    kc::gd_world_ready(kWorld, KILN_WORLD_SERVER);
    past_refresh_interval();
    check(declared() == 1, "declared while the programs read");
    list_unreadable = true;
    std::vector<std::array<uint8_t, 16>> keys;
    check(!kc::gd::res_list(kProgramHash, &keys), "an unreadable list is reported as unreadable");
    past_refresh_interval();
    check(declared() == 1, "the vocabulary keeps its names when the list cannot be read (not 2: 'programs unread')");
}
}  // namespace

namespace kc {
const KilnApi* g_api = nullptr;
void logf(int, const char*, ...) {}
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
StoreMutex& store_mutex() { static StoreMutex mu; return mu; }
PhaseTimer::PhaseTimer(Phase) {}
PhaseTimer::~PhaseTimer() {}
uint32_t active_kind() { return KILN_WORLD_SERVER; }
const KilnAssetsApi* assets_api() { return &assets; }
Registry& reg(uint32_t) { static Registry r; return r; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
bool rd(uintptr_t, void*, size_t) { return false; }
std::string read_blob_string(uintptr_t) { return {}; }
uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
std::string lower(std::string s) {
    for (char& c : s) if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
    return s;
}
bool guid_parse(const std::string&, uint8_t[16]) { return false; }
std::string guid_text(const uint8_t*) { return "00000000-0000-0000-0000-000000000000"; }
void boot_late_check() {}
bool codefront::settle_read(const char*, const std::string&, uint32_t, uint32_t) { return false; }
namespace gd {
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    return nullptr;
}
const TType* type_hash(uint32_t) { return nullptr; }
const TType* type_named(const std::string& name) {
    if (name == "keen::ImpactProgram") return &program;
    if (name == "keen::ImpactVariable") return &variable;
    return nullptr;
}
void ext_world_reset() {}
void changes_world_reset() {}
void clones_world_reset() {}
bool creature_room_boot() { return false; }
void creature_room_tick(uint64_t) {}
void creature_room_reset() {}
void creature_budget(uint32_t, KilnCapacityInfo*) {}
void clones_world_ready(uintptr_t, uint32_t) {}
uint32_t changed_entries(uint32_t, std::vector<uint32_t>*) { return 0; }
bool entry_modified(uint32_t, uint32_t) { return false; }
std::string externals_json() { return "[]"; }
std::string waiting_json() { return "[]"; }
gjson clones_status() { return gjson::object(); }
}  // namespace gd
}  // namespace kc

int main() {
    // in order: one process, as in the game (the vocabulary and the exit are process-wide)
    const struct { const char* name; void (*run)(); } tests[] = {
        {"programs that come late are read at once", programs_that_come_late_are_read_at_once},
        {"a running world's refresh asks the game", world_runs_and_refreshes},
        {"no refresh or read after the world stopped", no_refresh_after_world_stopped},
        {"the refresh resumes when a new world starts", refresh_resumes_in_a_new_world},
        {"an unreadable list keeps the vocabulary", unreadable_list_keeps_the_vocabulary},
        {"no refresh or read after the exit began", no_refresh_after_exit_begun},
    };
    int failed = 0;
    for (const auto& t : tests) {
        try {
            fixture();
            t.run();
            std::printf("ok   %s\n", t.name);
        } catch (const std::exception& e) {
            std::printf("FAIL %s: %s\n", t.name, e.what());
            ++failed;
        }
    }
    std::printf("gamedata-res-lifecycle-test: %d check(s), %zu test(s), %d failed\n", checks, std::size(tests), failed);
    return failed ? 1 : 0;
}
