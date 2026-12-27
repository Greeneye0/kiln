// SPDX-License-Identifier: MIT
// #108 on the host: the actual program code (add_program, retry_waiting, refresh_programs, check_programs_ready) and
// the server world's start/stop (on_world) across world changes, against a fake ImpactRegistry. A world change keeps
// Kiln's programs and loses the game's registry, which may come back at the same address with fresh content (the
// report: 00000300BBD4C6D0 both times) or at another one; a stop may also never be seen (no world.lifecycle hook).
// After each change ApplyBuff's and RemoveBuff's programs (as EnsureBuffProgram asks: Info, then Register), a mod's
// program and kiln.assets' program must be in the live registry, and registering any of them again must not fail.
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>

#include "../../owner_retire.h"
#include "../program_grow.h"
#include "../program_ref.h"
#include "../program_room.h"
#include <unordered_set>
#include <vector>

#include "engine.h"
#include "kiln_api.h"
#include "services/kiln_abilities.h"
#include "services/kiln_assets.h"
#include "verify.h"
#include "natives_core.h"
using namespace kab;

static int g_failed = 0, g_passed = 0;
#define CHECK(c)                                                         \
    do {                                                                 \
        if (c) ++g_passed;                                               \
        else {                                                           \
            ++g_failed;                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);     \
        }                                                                \
    } while (0)

// ---- the log: refusals are what the report saw ----
std::mutex g_log_mu;
std::vector<std::string> g_warnings, g_infos;
static void logv(bool warn, const char* fmt, va_list ap) {
    char b[512];
    std::vsnprintf(b, sizeof b, fmt, ap);
    std::lock_guard l(g_log_mu);
    (warn ? g_warnings : g_infos).emplace_back(b);
    if (std::getenv("PROGRAMS_TEST_LOG")) std::printf("%s %s\n", warn ? "[W]" : "[I]", b);
}
void logw(const char* fmt, ...) { va_list ap; va_start(ap, fmt); logv(true, fmt, ap); va_end(ap); }
void logi(const char* fmt, ...) { va_list ap; va_start(ap, fmt); logv(false, fmt, ap); va_end(ap); }
static size_t infos_with(const char* s) {
    std::lock_guard l(g_log_mu);
    size_t n = 0;
    for (auto& i : g_infos) n += i.find(s) != std::string::npos;
    return n;
}
static size_t warnings_with(const char* s) {
    std::lock_guard l(g_log_mu);
    size_t n = 0;
    for (auto& w : g_warnings) n += w.find(s) != std::string::npos;
    return n;
}

// ---- Windows memory (kept reachable: Kiln never frees a program copy) ----
#define MEM_COMMIT 0x1000
#define MEM_RESERVE 0x2000
#define MEM_RELEASE 0x8000
#define PAGE_READWRITE 0x04
std::mutex g_alloc_mu;
std::vector<void*>* g_allocs = new std::vector<void*>;  // never destroyed: the copies stay reachable at exit
void* VirtualAlloc(void*, size_t n, int, int) {
    void* p = std::calloc(1, n);
    std::lock_guard l(g_alloc_mu);
    g_allocs->push_back(p);
    return p;
}
int VirtualFree(void* p, size_t, int) {
    std::lock_guard l(g_alloc_mu);
    for (auto& a : *g_allocs)
        if (a == p) a = nullptr;
    std::free(p);
    return 1;
}

// ---- the fake ImpactRegistry (the game's map: id -> program) ----
struct FakeReg {
    std::unordered_map<uint32_t, const void*> map;
    uint32_t count = 0;
    bool writable = true;
    uint64_t cap = 2048;  // the game's slots; Kiln keeps one empty (since 0.2.0-dev.33.40)
    void fresh();  // what the game fills while a world loads: its own programs only
};
std::mutex g_reg_mu;  // the fake's own (a real registry is only touched on the tick thread)
const uint8_t kVanillaBlob[64] = {};
constexpr uint32_t kVanillaA = 0x0badf00du, kVanillaB = 0x0badf11du;
void FakeReg::fresh() {
    std::lock_guard l(g_reg_mu);
    map.clear();
    map[kVanillaA] = kVanillaBlob;
    map[kVanillaB] = kVanillaBlob;
    count = static_cast<uint32_t>(map.size());
}
size_t g_lookups = 0;
namespace kab {
Engine E;
bool read_bytes(const void* p, void* out, size_t n) {
    std::memcpy(out, p, n);
    return true;
}
const uint8_t* get_program(uintptr_t reg, uint32_t id) {
    if (!reg) return nullptr;
    auto* r = reinterpret_cast<FakeReg*>(reg);
    std::lock_guard l(g_reg_mu);
    ++g_lookups;
    auto it = r->map.find(id);
    return it == r->map.end() ? nullptr : static_cast<const uint8_t*>(it->second);
}
bool program_map(uintptr_t reg, MapView* m) {
    if (!reg) return false;
    m->count = &reinterpret_cast<FakeReg*>(reg)->count;
    m->cap = reinterpret_cast<FakeReg*>(reg)->cap;
    return true;
}
bool program_map_insert(uintptr_t reg, uint32_t id, const void* program, bool* existed) {
    auto* r = reinterpret_cast<FakeReg*>(reg);
    std::lock_guard l(g_reg_mu);
    *existed = r->map.count(id) != 0;
    if (!r->writable || (!*existed && r->count + 1 >= r->cap)) return false;
    if (!*existed) r->map[id] = program;
    r->count = static_cast<uint32_t>(r->map.size());
    return true;
}
}  // namespace kab

// since 0.2.0-dev.33.40: the game's map made longer (program_grow_test.cpp has the real one)
int g_grows = 0, g_frees = 0;
const char* g_grow_fails = nullptr;
namespace kab {
bool program_grow(uintptr_t reg, uint64_t need, ReplacedPrograms* old, ProgramGrowth* g, std::string* why) {
    ++g_grows;
    if (g_grow_fails) return *why = g_grow_fails, false;
    auto* r = reinterpret_cast<FakeReg*>(reg);
    const uint64_t from = r->cap;
    while (r->cap / 2 < r->count + need) r->cap *= 2;
    old->reg = reg, old->bytes = from;
    *g = {from, r->cap, r->count};
    return true;
}
bool program_free_replaced(ReplacedPrograms&, std::string*) { return ++g_frees > 0; }
}  // namespace kab
static std::string g_mod_of_7 = "code-mod";
std::string owner_mod(KilnOwner owner);

// ---- what the extracted code uses from the rest of abilities.cpp ----
std::mutex g_mu, g_ev_mu;
std::atomic<uint64_t> g_step{1}, c_refused{0};
std::atomic<uintptr_t> g_system{0}, g_prog_registry{0}, g_native_registry{0};
std::atomic<bool> g_programs_added{false};
bool g_have_programs = true, g_have_natives = false;
uintptr_t g_cap_registry = 0, g_setup_world = 0, g_setup_registry = 0;
// since 0.2.0-dev.32.37: one Kiln native (argc 1) that a routed program calls; every other hash is unknown
constexpr uint32_t kTestNative = 0x4b11e001u;
int argc_of(uint32_t h) { return h == kTestNative ? 1 : -1; }
TypedArgs typed_of(uint32_t) { return {}; }
std::string guid_text(const uint8_t* b) {
    char s[40];
    std::snprintf(s, sizeof s, "%02x%02x%02x%02x-...", b[3], b[2], b[1], b[0]);
    return s;
}
void selftest_programs(uintptr_t) {}
void log_native_usage(const char*) {}  // check_programs_ready's line (since 0.2.0-dev.32.37)
void check_attachments(uintptr_t) {}
const KilnAssetsApi* g_assets = nullptr;
// on_world's
std::vector<KilnAbilityEvent> g_events, g_batch;
std::atomic<uint32_t> g_inflight{0}, g_ecs_state{0}, g_ecs_reason{0};
std::atomic<void*> g_ecs{nullptr};
// the routers' part of the slots (router_slot, ensure_routers, route_program; on_world's registered_in)
enum : uint32_t { SLOT_FREE = 0, SLOT_ROUTER = 7 };
struct Slot {
    std::atomic<uint32_t> kind{SLOT_FREE};
    uint32_t hash = 0, argc = 0;
    std::atomic<NativeFn> original{nullptr};
    char name[96]{};
    KilnOwner owner = 0;
    uintptr_t registered_in = 0;
};
constexpr int kThunkSlots = 4;
Slot g_slots[kThunkSlots];
int g_router_slot[kMaxNativeArgc + 1];
RouteTable g_routes;
std::unordered_map<uint32_t, uint32_t> g_vanilla_argc;
std::unordered_map<uint32_t, int> g_slot_of;
int alloc_thunk_slot() {
    for (int i = 0; i < kThunkSlots; ++i)
        if (g_slots[i].kind.load() == SLOT_FREE) return i;
    return -1;
}
bool registry_room(uintptr_t) { return true; }
bool registry_keys(uintptr_t, uint32_t*, uint64_t*) { return false; }
bool register_slot_in(int s, uintptr_t r) {
    g_slots[s].registered_in = r;
    return true;
}
std::unordered_set<uint32_t> g_held;
std::unordered_map<uint32_t, uint64_t> g_canceled;
std::unordered_map<uint32_t, int> g_impact_ovr, g_entity_ovr;
struct Tracked { uint32_t program, self; };
std::unordered_map<uint32_t, Tracked> g_tracked;
struct Call { int state = 0; };
std::unordered_map<uint64_t, Call> g_calls;
std::unordered_map<uint64_t, uint64_t> g_call_key;
constexpr int64_t kRetireWaitNs = 2'000'000;
int64_t now_ns() { return 0; }
void SwitchToThread() { std::this_thread::yield(); }
void holds_clear() {}
void tags_world_stopped() {}  // kiln#339 (events_test checks when on_world calls it)
void recount_pending() {}

// kiln.assets' reference of a program a mod registers (abilities.cpp declare_program_ref, INT3): what the retry tells it
// (review of INT3a: a program asked before the world stayed "pending" in registry.json for the whole session)
std::mutex g_ref_mu;
std::vector<std::pair<KilnOwner, std::string>> g_refs;  // (owner, state), in order
void declare_program_ref(KilnOwner owner, const void*, size_t, const std::string& state) {
    std::lock_guard l(g_ref_mu);
    g_refs.emplace_back(owner, state);
}
static size_t refs_with(KilnOwner owner, const std::string& state) {
    std::lock_guard l(g_ref_mu);
    size_t n = 0;
    for (auto& [o, st] : g_refs) n += o == owner && st == state;
    return n;
}

bool on_tick() { return true; }
#include "programs_under_test.h"
std::string owner_mod(KilnOwner owner) { return owner == 7 ? g_mod_of_7 : std::string(); }

// ---- programs (tools/impact's layout; the verifier is the real one) ----
static std::vector<uint8_t> program(const char* tag, uint32_t marker = 0) {
    uint8_t guid[16] = {};
    std::memcpy(guid, tag, std::min<size_t>(16, std::strlen(tag)));
    const size_t codeOff = 64, shutOff = codeOff + 8, layOff = shutOff + 4;
    std::vector<uint8_t> b(layOff + 24 + 4);
    const uint32_t id = fnv1a(guid, 16);
    std::memcpy(b.data(), &id, 4);
    std::memcpy(b.data() + 4, guid, 16);
    const uint16_t stack = 256;
    std::memcpy(b.data() + 0x14, &stack, 2);
    auto arr = [&](size_t field, size_t target, uint32_t count) {
        const int32_t off = count ? static_cast<int32_t>(target - field) : 0;
        std::memcpy(b.data() + field, &off, 4);
        std::memcpy(b.data() + field + 4, &count, 4);
    };
    const uint32_t halt = 30;  // code and shutdown: HALT (marker changes the data, not the code)
    arr(0x18, codeOff, 1);
    arr(0x20, shutOff, 1);
    arr(0x28, layOff, 1);
    arr(0x30, layOff + 24, 4);
    std::memcpy(b.data() + codeOff, &halt, 4);
    std::memcpy(b.data() + shutOff, &halt, 4);
    ImpactVariable v{};
    v.type = 0x737c8f86u;
    v.size = 4;
    std::memcpy(b.data() + layOff, &v, 24);
    std::memcpy(b.data() + layOff + 24, &marker, 4);  // the variable's initial value
    return b;
}
static uint32_t id_of(const std::vector<uint8_t>& b) { return fnv1a(b.data() + 4, 16); }
// since 0.2.0-dev.32.37: a program whose code calls the Kiln native kTestNative at site 0x55 (ICONST $0, ECALL, POP, HALT)
static std::vector<uint8_t> calling(const char* tag) {
    auto b = program(tag);
    const uint32_t code[] = {11, 0xFFFF0000u, 19, 0x55, kTestNative, 27, 30};
    const size_t at = b.size();
    b.resize(at + sizeof code);
    std::memcpy(b.data() + at, code, sizeof code);
    const int32_t off = static_cast<int32_t>(at - 0x18);
    const uint32_t count = 7;
    std::memcpy(b.data() + 0x18, &off, 4);
    std::memcpy(b.data() + 0x1c, &count, 4);
    return b;
}
// The registry's copy of a routed program: its ECALL goes to kiln.Route1 at a site Kiln numbered; the rest as given.
static bool live_routed(const std::vector<uint8_t>& b) {
    const uint8_t* p = get_program(g_prog_registry.load(), id_of(b));
    if (!p) return false;
    const size_t code = b.size() - 7 * 4;
    uint32_t w[7];
    std::memcpy(w, p + code, sizeof w);
    const Route* r = g_routes.at(w[3]);
    return std::memcmp(p, b.data(), code) == 0 && w[2] == 19 && w[4] == router_hash(1) && r && r->hash == kTestNative &&
           r->site == 0x55;
}

const auto kBuff = program("kiln.applyBuff"), kRemove = program("kiln.removeBuff"), kMod = program("mod.Program"),
           kAsset = program("assets.Program");

// kiln.assets: one ImpactProgram resource (a mod's assets.json, mode "new")
KilnResult KILN_CALL fake_list(uint32_t type, KilnAssetKey* out, size_t cap, size_t* n) {
    *n = type == kTypeImpactProgram ? 1 : 0;
    if (*n && out && cap) {
        *out = KilnAssetKey{};
        std::memcpy(out->guid, kAsset.data() + 4, 16);
        out->type = type;
    }
    return KILN_OK;
}
KilnResult KILN_CALL fake_read(const KilnAssetKey*, void* buf, size_t cap, size_t* len) {
    *len = kAsset.size();
    if (!buf || cap < kAsset.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, kAsset.data(), kAsset.size());
    return KILN_OK;
}

// kiln.assets with many programs of mods (since 0.2.0-dev.33.40, the full list), and how often their bytes are read
std::vector<std::vector<uint8_t>> g_many;
size_t g_many_reads = 0, g_name_asks = 0;
bool g_list_throws = false;
KilnResult KILN_CALL many_list(uint32_t type, KilnAssetKey* out, size_t cap, size_t* n) {
    if (g_list_throws) throw 123;
    *n = type == kTypeImpactProgram ? g_many.size() : 0;
    for (size_t i = 0; i < *n && out && i < cap; ++i) {
        out[i] = KilnAssetKey{};
        std::memcpy(out[i].guid, g_many[i].data() + 4, 16);
        out[i].type = type;
    }
    return KILN_OK;
}
KilnResult KILN_CALL many_read(const KilnAssetKey* k, void* buf, size_t cap, size_t* len) {
    ++g_many_reads;
    for (const auto& b : g_many)
        if (std::memcmp(b.data() + 4, k->guid, 16) == 0) {
            *len = b.size();
            if (!buf || cap < b.size()) return KILN_ERR_BUFFER_TOO_SMALL;
            std::memcpy(buf, b.data(), b.size());
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}
// the first 40 are "big-mod"'s, the next 10 "small-mod"'s, the rest nobody's kiln.assets knows
KilnResult KILN_CALL many_names(char* out, size_t cap, size_t* n) {
    ++g_name_asks;
    std::string j = "{\"entries\":[{\"id\":\"game:impactProgram/00000000-0000-0000-0000-000000000000\"}";
    for (size_t i = 0; i < std::min<size_t>(50, g_many.size()); ++i)
        j += ",{\"id\":\"" + std::string(i < 40 ? "big-mod" : "small-mod") + ":impactProgram/" + program_guid_text(g_many[i].data() + 4) + "\"}";
    j += "]}";
    *n = j.size();
    if (!out || cap < j.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(out, j.data(), j.size());
    return KILN_OK;
}
static std::vector<uint8_t> numbered(const char* tag, size_t i) { return program((tag + std::to_string(i)).c_str()); }

// What Kiln.Abilities' EnsureBuffProgram / EnsureRemoveProgram do: Programs.Info (the live registry), then
// Programs.RegisterCore when it has nothing (OK + an error text = waiting).
static KilnResult ensure(const std::vector<uint8_t>& blob, std::string* why = nullptr) {
    if (get_program(g_prog_registry.load(), id_of(blob))) return KILN_OK;
    std::string err;
    bool waiting = false;
    uint32_t id = 0;
    const KilnResult rc = add_program(blob.data(), blob.size(), 0, "ApplyBuff", &id, err, &waiting);
    if (why) *why = err;
    if (rc == KILN_OK && waiting) return KILN_ERR_UNAVAILABLE;
    return rc;
}
static KilnResult mod_register(const std::vector<uint8_t>& blob, bool* waiting) {
    std::string err;
    uint32_t id = 0;
    return add_program(blob.data(), blob.size(), 7, "a mod (program_register)", &id, err, waiting);
}

uint32_t g_session = 0;
// The server world's lifecycle as kiln.abilities sees it: STARTED, world_setup's part (the registry, readiness reset),
// the game filling its registry, and the Pre that finds it ready (check_programs_ready: refresh_programs).
static void start_world(FakeReg& reg, uintptr_t world, bool fill = true) {
    KilnWorldEvent ev{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_SERVER, ++g_session, world};
    on_world(&ev, nullptr);
    reg.fresh();
    g_prog_registry.store(reinterpret_cast<uintptr_t>(&reg));
    g_setup_world = world;
    g_programs_ready.store(false);
    g_last_count = 0;
    if (fill) check_programs_ready();
}
static void stop_world(uintptr_t world) {
    KilnWorldEvent ev{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_SERVER, g_session, world};
    on_world(&ev, nullptr);
}
static bool live(const std::vector<uint8_t>& b) {
    const uint8_t* p = get_program(g_prog_registry.load(), id_of(b));
    return p && std::memcmp(p, b.data(), b.size()) == 0;
}
static size_t kiln_programs() {
    std::lock_guard l(g_mu);
    return g_programs.size();
}

// After a world change: every program back, ApplyBuff/RemoveBuff/a mod's registration again succeed, nothing refused.
static void after_change(const char* what) {
    const size_t refused = warnings_with("refused");
    CHECK(g_programs_ready.load());
    CHECK(live(kBuff) && live(kRemove) && live(kMod) && live(kAsset));  // refresh_programs put them back
    CHECK(ensure(kBuff) == KILN_OK && ensure(kRemove) == KILN_OK);
    bool waiting = true;
    CHECK(mod_register(kMod, &waiting) == KILN_OK && !waiting);  // a mod that registers at every world start
    std::string err;
    uint32_t id = 0;
    CHECK(add_program(kBuff.data(), kBuff.size(), 0, "again", &id, err, &waiting) == KILN_OK && !waiting && err.empty());
    CHECK(kiln_programs() == 4);
    CHECK(warnings_with("refused") == refused && warnings_with("registered already") == 0);
    std::printf("programs_test: %s: the four programs are in the registry, registering again succeeds\n", what);
}

int main() {
    for (int& r : g_router_slot) r = -1;
    KilnAssetsApi assets{};
    assets.resource_list = &fake_list;
    assets.resource_read = &fake_read;
    g_assets = &assets;
    g_vanilla_programs = {kVanillaA, kVanillaB};
    for (auto* b : {&kBuff, &kRemove, &kMod, &kAsset}) {
        const VerifyResult r = verify_program(b->data(), b->size(), [](uint32_t) { return -1; });
        CHECK(r.ok && r.unknown_natives.empty());
        if (!r.ok) std::printf("verifier: %s\n", r.error.c_str());
    }

    static FakeReg first, other;
    // World A: kiln.assets' program goes in at readiness; ApplyBuff, RemoveBuff and a mod register theirs.
    start_world(first, 0xA000);
    CHECK(live(kAsset));
    CHECK(ensure(kBuff) == KILN_OK && ensure(kRemove) == KILN_OK);
    bool waiting = true;
    CHECK(mod_register(kMod, &waiting) == KILN_OK && !waiting);
    CHECK(live(kBuff) && live(kRemove) && live(kMod) && kiln_programs() == 4);
    // the same bytes in the same world: a no-op; other bytes under a live GUID: refused
    {
        const auto changed = program("mod.Program", 5);
        CHECK(id_of(changed) == id_of(kMod));
        CHECK(mod_register(kMod, &waiting) == KILN_OK && !waiting);
        CHECK(mod_register(changed, &waiting) == KILN_ERR_INVALID_ARGUMENT && live(kMod));
    }
    // a game program's GUID stays refused
    {
        const auto vanilla = program("game.Program");
        {
            std::lock_guard l(g_reg_mu);
            first.map[id_of(vanilla)] = kVanillaBlob;
            first.count = static_cast<uint32_t>(first.map.size());
        }
        std::string err;
        uint32_t id = 0;
        CHECK(add_program(vanilla.data(), vanilla.size(), 0, "a mod", &id, err, &waiting) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(err.find("program the game has") != std::string::npos);
    }

    // The report: World B's registry at World A's address, with fresh content.
    stop_world(0xA000);
    {
        std::lock_guard l(g_mu);
        for (auto& p : g_programs) CHECK(p.inserted_in == 0);  // the stop forgets where they were
    }
    CHECK(g_prog_registry.load() == 0);
    start_world(first, 0xB000);
    after_change("world B, same registry address");

    // World C at another address.
    stop_world(0xB000);
    start_world(other, 0xC000);
    CHECK(get_program(reinterpret_cast<uintptr_t>(&first), id_of(kBuff)) != nullptr);  // (the old map is not touched)
    after_change("world C, another registry address");

    // World D at C's address with no stop seen (a build without the world.lifecycle hook): STARTED forgets C.
    g_setup_registry = 0x5e7;
    g_slots[0].registered_in = 0x5e7;
    start_world(other, 0xD000, false);
    CHECK(g_setup_registry == 0 && g_slots[0].registered_in == 0);  // natives go into the new registry again
    CHECK(!g_programs_ready.load());
    // before the game has loaded its registry ApplyBuff says "not loaded yet" (waiting) and queues one entry, however often
    std::string why;
    CHECK(ensure(kBuff, &why) == KILN_ERR_UNAVAILABLE && ensure(kBuff) == KILN_ERR_UNAVAILABLE);
    {
        std::lock_guard l(g_mu);
        size_t n = 0;
        for (auto& w : g_waiting) n += w.bytes.size() >= 20 && std::memcmp(w.bytes.data() + 4, kBuff.data() + 4, 16) == 0;
        CHECK(n == 1);
    }
    check_programs_ready();
    {
        std::lock_guard l(g_mu);
        CHECK(g_waiting.empty());
    }
    after_change("world D, same address, no stop seen");

    // The old bug's state by hand: inserted_in names this registry, the registry has lost them (no stop, no start).
    {
        {
            std::lock_guard l(g_mu);
            for (auto& p : g_programs) p.inserted_in = g_prog_registry.load();
        }
        other.fresh();
        CHECK(!live(kBuff));
        CHECK(ensure(kBuff) == KILN_OK && live(kBuff));  // Info finds nothing: Register puts it back, no throw
        CHECK(!live(kRemove));
        uint32_t added = 0;
        added = refresh_programs();
        CHECK(added == 0);  // kiln.assets' program was put back by the first loop, not registered anew
        CHECK(live(kRemove) && live(kMod) && live(kAsset));
        CHECK(warnings_with("registered already") == 0);
        std::printf("programs_test: a stale inserted_in is not trusted (ensure and refresh both put the programs back)\n");
    }

    // A new world, and the mod brings other bytes under its GUID: they go in (no instance runs the old copy).
    stop_world(0xD000);
    start_world(first, 0xE000);
    {
        const auto changed = program("mod.Program", 9);
        CHECK(live(kMod));  // refresh put the old bytes back first
        CHECK(mod_register(changed, &waiting) == KILN_ERR_INVALID_ARGUMENT);  // live now: refused as in any world
        stop_world(0xE000);
        start_world(other, 0xF000, false);
        CHECK(mod_register(kMod, &waiting) == KILN_OK && waiting);  // the registry is loading: it waits
        const size_t replaced = warnings_with("replaces the one from");
        CHECK(mod_register(changed, &waiting) == KILN_OK && waiting);  // other bytes queued under the GUID: the latest
        CHECK(warnings_with("replaces the one from") == replaced + 1);  // ... and the log says the first was replaced
        CHECK(mod_register(changed, &waiting) == KILN_OK && waiting);  // the same bytes again: one entry, nothing said
        CHECK(warnings_with("replaces the one from") == replaced + 1);
        const size_t told = refs_with(7, "registered");
        check_programs_ready();  // the queued new bytes go in first, then the other programs come back
        CHECK(live(changed) && live(kBuff) && live(kRemove) && live(kAsset));
        // the retry that registered the mod's program tells its reference (review of INT3a); Kiln's own programs have none
        CHECK(refs_with(7, "registered") == told + 1);
        CHECK(refs_with(0, "registered") == 0);
        CHECK(warnings_with("registered already") == 0);
        stop_world(0xF000);
        start_world(first, 0x10000, false);
        {
            std::lock_guard l(g_mu);
            for (auto& p : g_programs) CHECK(get_program(g_prog_registry.load(), p.id) == nullptr);
        }
        g_programs_ready.store(true);  // ready, but no refresh yet: the mod's registration comes first
        CHECK(mod_register(kMod, &waiting) == KILN_OK && !waiting && live(kMod));  // back to the first bytes
        CHECK(kiln_programs() == 4);
    }

    // Threads: the world stops on another thread (the destroying thread) while the tick thread registers and refreshes.
    {
        stop_world(0x10000);
        start_world(other, 0x11000);
        std::atomic<bool> go{true}, ticking{false};
        std::thread destroyer([&] {
            // the stops start once the tick thread is in its loop: they race it, and it has run (a loaded runner under TSan
            // could otherwise run all 200 before its first call: calls == 0)
            while (!ticking.load()) std::this_thread::yield();
            for (int i = 0; i < 200; ++i) {
                KilnWorldEvent ev{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_SERVER, g_session, 0x11000};
                on_world(&ev, nullptr);
                std::lock_guard l(g_mu);
                for (auto& p : g_programs) (void)p.inserted_in;
            }
            go.store(false);
        });
        int calls = 0;
        while (go.load()) {
            g_prog_registry.store(reinterpret_cast<uintptr_t>(&other));
            g_programs_ready.store(true);
            (void)ensure(kBuff);
            (void)refresh_programs();
            ++calls;
            ticking.store(true);
        }
        destroyer.join();
        CHECK(calls > 0);
        start_world(first, 0x12000);
        after_change("after a stop raced the tick thread");
    }

    // since 0.2.0-dev.32.37 (native-pool): a program that calls a Kiln native goes in routed (its ECALL to kiln.Route1 at
    // a site Kiln numbered); the same bytes again change nothing (Kiln compares the bytes as given, not its routed
    // copy); a new world gets the routed copy back; a program that calls a router itself is refused
    // (review) a program that waits for a native it calls makes no router yet: no key of the game's registry for a
    // program that may never go in; it is routed when it goes in
    {
        auto waits = calling("mod.Waits");
        const uint32_t unknown = 0x0badf00du;
        std::memcpy(waits.data() + waits.size() - 3 * 4, &unknown, 4);  // the ECALL's hash: a native nobody registered
        bool w = false;
        CHECK(mod_register(waits, &w) == KILN_OK && w);
        CHECK(g_router_slot[1] == -1 && g_routes.size() == 0);
        std::lock_guard lock(g_mu);
        g_waiting.clear();
    }
    {
        const auto routed = calling("mod.Routed");
        const VerifyResult r = verify_program(routed.data(), routed.size(), [](uint32_t h) { return argc_of(h); });
        CHECK(r.ok && r.unknown_natives.empty());
        bool w = true;
        g_selftest_on = true;  // a lab with kiln/data/kiln.abilities/selftest: the routed copy is checked as it goes in
        CHECK(mod_register(routed, &w) == KILN_OK && !w && live_routed(routed) && !live(routed));
        g_selftest_on = false;
        CHECK(infos_with("routed copy passes the verifier (max stack depth 1, 1 as given)") == 1 &&
              warnings_with("routed copy FAILS") == 0);
        // (review) the verifier accepts Kiln's routed copy as it accepted the program, with the same stack depth (the lab
        // selftest's argc: a router's from its hash)
        {
            const uint8_t* copy = get_program(g_prog_registry.load(), id_of(routed));
            const VerifyResult rv = verify_program(copy, routed.size(), [](uint32_t h) {
                const int ra = router_argc(h);
                return ra >= 0 ? ra : argc_of(h);
            });
            CHECK(rv.ok && rv.unknown_natives.empty() && rv.max_depth == r.max_depth && rv.error.empty());
        }
        const uint8_t* copy = get_program(g_prog_registry.load(), id_of(routed));
        const uint32_t routes = g_routes.size();
        CHECK(routes == 1 && g_router_slot[1] >= 0 && g_slots[g_router_slot[1]].kind.load() == SLOT_ROUTER);
        CHECK(mod_register(routed, &w) == KILN_OK && !w && get_program(g_prog_registry.load(), id_of(routed)) == copy);
        CHECK(kiln_programs() == 5 && g_routes.size() == routes);
        stop_world(0x12000);
        start_world(other, 0x13000);
        CHECK(live_routed(routed) && get_program(g_prog_registry.load(), id_of(routed)) == copy);  // put back as routed
        CHECK(mod_register(routed, &w) == KILN_OK && !w && g_routes.size() == routes && kiln_programs() == 5);
        // the routed copy itself (a program that calls kiln.Route1 by its hash) is refused, not left waiting
        std::vector<uint8_t> direct(copy, copy + routed.size());
        std::memcpy(direct.data() + 4, "mod.Direct\0\0\0\0\0\0", 16);
        const uint32_t did = fnv1a(direct.data() + 4, 16);
        std::memcpy(direct.data(), &did, 4);
        std::string err;
        uint32_t id = 0;
        CHECK(add_program(direct.data(), direct.size(), 7, "a mod", &id, err, &w) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(err.find("kiln.Route1") != std::string::npos && kiln_programs() == 5);
        std::printf("programs_test: a program calling a Kiln native goes in routed, again and across worlds; one calling a "
                    "router is refused\n");
    }

    // INT3 (G12's seam): a mod's registered program is an asset reference of its own, <mod>:impactProgram/code/<guid>
    {
        const uint8_t g[16] = {0x44, 0x33, 0x22, 0x11, 0x66, 0x55, 0x88, 0x77, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff, 0x00};
        const std::string j = kab::program_ref_json("my-mod", g, "registered");
        CHECK(j == "{\"id\":\"my-mod:impactProgram/code/11223344-5566-7788-99aa-bbccddeeff00\",\"kind\":\"impactProgram\","
                   "\"mod\":\"my-mod\",\"label\":\"my-mod: Impact program 11223344-5566-7788-99aa-bbccddeeff00\","
                   "\"source\":\"code\",\"state\":\"registered\"}");
        CHECK(kab::program_ref_json("my-mod", g, "pending: waiting \"x\"").find("\"state\":\"pending: waiting \\\"x\\\"\"") != std::string::npos);
        CHECK(kab::program_ref_json("", g, "registered").empty() && kab::program_ref_json("Not A Mod", g, "registered").empty());
    }
    // review of INT3a: the reference's state follows the program: one asked before the world waits for the game's
    // ImpactRegistry ("pending"), and the retry that registers it (the world's registry is there) says "registered", or
    // "refused: <why>" (the state was the first try's for the whole session)
    {
        CHECK(kab::program_ref_state(true, true, false, "") == "pending: waiting for the game to load its ImpactRegistry");
        CHECK(kab::program_ref_state(true, true, true, "") == "pending: waiting for natives that are not registered or declared yet");
        CHECK(kab::program_ref_state(true, false, true, "") == "registered");
        CHECK(kab::program_ref_state(false, false, true, "the GUID is in the registry already") == "refused: the GUID is in the registry already");
        CHECK(kab::program_ref_state(false, false, true, "") == "refused: the program was refused");
        CHECK(std::string(kab::program_wait_reason(false)) == "waiting for the game to load its ImpactRegistry");
    }

    // since 0.2.0-dev.33.40: more programs than the list has places. A mod asks for a refresh every few steps: the bytes are
    // read once in a world, and kiln.log gets one line for all, with the numbers and the mods that hold most of the list.
    {
        stop_world(g_setup_world);
        {
            std::lock_guard l(g_mu);
            g_programs.clear();
            g_program_at.clear();
            g_waiting.clear();
        }
        for (size_t i = 0; i < 80; ++i) g_many.push_back(numbered("many.", i));
        KilnAssetsApi many{};
        many.header.size = sizeof many;
        many.resource_list = &many_list;
        many.resource_read = &many_read;
        many.registry_json = &many_names;
        g_assets = &many;
        static FakeReg small, roomy;
        small.cap = 64;  // 63 programs fit: the game's two and 61 of mods
        g_step.store(1000);
        const size_t warned = g_warnings.size();
        start_world(small, 0x1000);
        report_left();
        CHECK(small.map.size() == 63 && g_left.size() == 19 && kiln_programs() == 61);
        const size_t reads = g_many_reads;
        const size_t lookups = g_lookups;
        CHECK(reads == 160);  // size and bytes, once each
        for (int i = 0; i < 40; ++i) {
            g_step.fetch_add(3);
            CHECK(refresh_programs() == 0);
            report_left();
        }
        CHECK(g_many_reads == reads && g_name_asks == 2);
        // Each known entry is checked from the live map and again by the assets scan. No probes for missing ids.
        CHECK(g_lookups - lookups == 40 * 61 * 2);
        CHECK(g_warnings.size() == warned + 1);
        const std::string line = g_warnings.back();
        for (const char* part : {"the game's list of effect programs is full: 63 of 63 places used", "19 program(s) of mods left out",
                                 "big-mod 40", "small-mod 10", "Left out: a mod 19", "The next world tries them again"})
            CHECK(line.find(part) != std::string::npos);

        // a mod that registers its own program: an error it can read, quickly the second time, and the number changes: one more line
        const auto extra = program("mod.Extra");
        std::string err;
        uint32_t id = 0;
        bool w = true;
        for (int i = 0; i < 20; ++i) {
            CHECK(add_program(extra.data(), extra.size(), 7, "a mod (program_register)", &id, err, &w) == KILN_ERR_INTERNAL && !w);
            CHECK(err.find("list of effect programs") != std::string::npos && id == id_of(extra));
            g_step.fetch_add(20);
            report_left();
        }
        CHECK(g_warnings.size() == warned + 2 && g_warnings.back().find("20 program(s) of mods left out") != std::string::npos &&
              g_warnings.back().find("code-mod 1") != std::string::npos);

        // The same GUID on a reload can name a different program. Never hide a verifier error behind an old refusal.
        auto broken = extra;
        broken.resize(sizeof(ProgramHeader));
        CHECK(mod_register(broken, &w) == KILN_ERR_INVALID_ARGUMENT);
        // the next world, as small, at the same address: the ones Kiln has come back, the same number is left out, one line
        stop_world(0x1000);
        CHECK(g_left.empty() && g_left_n.load() == 0);
        start_world(small, 0x2000);
        for (int i = 0; i < 20; ++i) (void)refresh_programs(), report_left(), g_step.fetch_add(20);
        CHECK(small.map.size() == 63 && g_warnings.size() == warned + 3 && warnings_with("could not be re-inserted") == 0);

        // a world whose own programs leave less room: programs Kiln had put in an earlier world do not fit, one line again
        stop_world(0x2000);
        static FakeReg tight;
        tight.cap = 32;
        start_world(tight, 0x3000);
        for (int i = 0; i < 20; ++i) (void)refresh_programs(), report_left(), g_step.fetch_add(20);
        CHECK(tight.map.size() == 31 && g_left.size() == 51 && g_warnings.size() == warned + 4);

        // a program that waited for the world and has no place: no line of its own, its reference says why, the next world has it
        const auto late = program("mod.Late");
        stop_world(0x3000);
        CHECK(mod_register(late, &w) == KILN_OK && w);
        start_world(tight, 0x4000);
        (void)refresh_programs(), report_left();
        const bool fits = live(late);  // first in the queue: it goes in before the others
        CHECK(fits && g_warnings.size() == warned + 5);
        stop_world(0x4000);
        roomy.cap = 2048;
        start_world(roomy, 0x5000);
        report_left();
        CHECK(roomy.map.size() == 2 + 80 + 1 && g_left.empty() && g_warnings.size() == warned + 5);
        for (const auto& b : g_many) CHECK(live(b));

        // the queue's program has no place either, in a world whose list is full without Kiln
        stop_world(0x5000);
        static FakeReg full;
        full.cap = 3;
        const auto last = program("mod.Last");
        CHECK(mod_register(last, &w) == KILN_OK && w);
        const size_t refused = warnings_with("refused");
        start_world(full, 0x6000);
        report_left();
        CHECK(!live(last) && warnings_with("refused") == refused && refs_with(7, std::string("refused: ") + kListFull) == 1);
        stop_world(0x6000);
        start_world(roomy, 0x7000);
        CHECK(live(last) && refs_with(7, "registered") >= 1);

        // the list can grow: in the world's own Pre it is made long enough for everything at once, and all programs are in
        stop_world(0x7000);
        g_room_ready = true;
        g_grows = g_frees = 0;
        const size_t before = g_warnings.size();
        static FakeReg grows;
        grows.cap = 64;
        start_world(grows, 0x8000, false);
        programs_pre();
        CHECK(g_grows == 1 && g_frees == 0 && grows.cap == 256 && grows.map.size() == 2 + 80 + 2 && g_left.empty());
        for (const auto& b : g_many) CHECK(live(b));
        CHECK(live(last) && live(late) && g_warnings.size() == before && infos_with("grew from 64 to 256 slots") == 1);
        programs_pre();
        CHECK(g_frees == 1 && g_replaced.empty());  // the old table goes a step later
        for (int i = 0; i < 20; ++i) (void)refresh_programs(), programs_pre();
        CHECK(g_grows == 1 && g_frees == 1);

        // a list that has room never grows, and a program added outside Pre goes in at once, as always
        CHECK(mod_register(program("mod.Now"), &w) == KILN_OK && !w && g_grows == 1);

        // outside Pre a full list does not change: the program waits and is in after the next Pre
        while (grows.count + 1 < grows.cap) {
            CHECK(mod_register(numbered("fill.", grows.count), &w) == KILN_OK);
            CHECK(!w);
        }
        const auto outside = program("mod.Outside"), outside2 = program("mod.Outside2");
        CHECK(mod_register(outside, &w) == KILN_OK && w && !live(outside) && g_grows == 1 && g_room_due.load());
        CHECK(mod_register(outside2, &w) == KILN_OK && w);
        g_many.push_back(numbered("many.", 80));
        CHECK(refresh_programs() == 0 && g_grows == 1 && !live(outside));  // a mod's refresh: the same
        programs_pre();
        CHECK(g_grows == 2 && live(outside) && live(outside2) && live(g_many.back()) && g_left.empty() && g_warnings.size() == before);
        CHECK(refs_with(7, "registered") >= 3 && !g_room_due.load());

        // the next world gets them all with one growth of its own; a table not freed yet is forgotten with its world
        CHECK(g_replaced.size() == 1);
        stop_world(0x8000);
        CHECK(g_replaced.empty());
        static FakeReg next;
        next.cap = 64;
        start_world(next, 0x9000, false);
        const int grown = g_grows;
        programs_pre();
        CHECK(g_grows == grown + 1 && live(outside) && live(outside2) && live(last) && next.cap == 1024 && g_left.empty());

        // it can't grow (another loader's map, no memory): filled to the last place, one line that says why, one try
        stop_world(0x9000);
        g_grow_fails = "the game could not allocate a longer one";
        static FakeReg stuck;
        stuck.cap = 64;
        start_world(stuck, 0xA100, false);
        for (int i = 0; i < 20; ++i) programs_pre(), (void)refresh_programs(), g_step.fetch_add(20);
        CHECK(g_grows == grown + 2 && stuck.map.size() == 63 && g_warnings.size() == before + 1);
        CHECK(g_warnings.back().find("Kiln can't make the list longer: the game could not allocate a longer one.") != std::string::npos);
        // switched off: the same, and nothing is tried
        stop_world(0xA100);
        g_room_ready = false, g_room_off = "\"expandedRoom\" is false in kiln/config/content.json";
        start_world(stuck, 0xA200, false);
        for (int i = 0; i < 3; ++i) programs_pre();
        CHECK(g_grows == grown + 2 && g_warnings.size() == before + 2 && g_warnings.back().find("expandedRoom") != std::string::npos);
        // the game itself made its list longer: what was left out goes in at the next Pre
        stuck.cap = 2048;
        programs_pre();
        programs_pre();
        CHECK(g_left.empty() && live(outside) && live(g_many.back()));
        // On a live reload the asset that triggered growth may change or disappear before the next Pre.
        stop_world(0xA200);
        g_programs.clear();
        g_program_at.clear();
        g_grow_fails = nullptr;
        g_room_ready = true;
        g_many = {program("first")};
        static FakeReg reload;
        reload.cap = 4;
        g_lookups = 0;
        start_world(reload, 0xA300, false);
        programs_pre();
        CHECK(g_lookups == 2);  // 33.39: the asset scan and add_program, without a third lookup to size a future map
        const auto old = program("reloaded"), changed = program("reloaded", 42);
        g_many.push_back(old);
        CHECK(refresh_programs() == 0 && g_room_due.load());
        g_many.back() = changed;
        programs_pre();
        CHECK(live(changed) && !live(old));
        // Even if the old header is readable, a different registry must never free it.
        const int freed = g_frees;
        g_prog_registry.store(reinterpret_cast<uintptr_t>(&roomy));
        programs_pre();
        CHECK(g_frees == freed && g_replaced.empty());
        g_prog_registry.store(reinterpret_cast<uintptr_t>(&reload));
        while (reload.count + 1 < reload.cap) CHECK(mod_register(numbered("reload.", reload.count), &w) == KILN_OK && !w);
        const auto removed = program("removed");
        g_many.push_back(removed);
        CHECK(refresh_programs() == 0 && g_room_due.load());
        g_many.pop_back();
        const int prior = g_grows;
        programs_pre();
        CHECK(!live(removed) && g_grows == prior);

        // A code registration waits for growth once, even across repeated refreshes before that Pre.
        while (reload.count + 1 < reload.cap) CHECK(mod_register(numbered("again.", reload.count), &w) == KILN_OK && !w);
        const auto queued = program("queued");
        CHECK(mod_register(queued, &w) == KILN_OK && w);
        const size_t allocated = g_allocs->size();
        for (int i = 0; i < 20; ++i) (void)refresh_programs();
        CHECK(g_allocs->size() == allocated);
        programs_pre();
        CHECK(live(queued));

        // A program that never went in cannot outlive its mod and take the reloaded mod's GUID next world.
        stop_world(0xA300);
        g_room_ready = false;
        const auto gone = program("reload.owner");
        const auto updated = program("reload.owner", 7);
        CHECK(add_program(gone.data(), gone.size(), 91, kProgramRegisterSource, &id, err, &w) == KILN_OK && w);
        start_world(full, 0xA400);
        CHECK(!live(gone) && !g_left_bytes.empty());
        kiln::retire::mark(91);
        stop_world(0xA400);
        start_world(roomy, 0xA500);
        CHECK(!live(gone));
        CHECK(mod_register(updated, &w) == KILN_OK && !w && live(updated));
        // A newer registration waiting for natives wins over a previous version left out for lack of room.
        stop_world(0xA500);
        g_programs.clear();
        g_program_at.clear();
        g_many.clear();
        const auto earlier = program("queued.old");
        auto newer = calling("queued.old");
        const uint32_t unknown = 0x0badf00du;
        std::memcpy(newer.data() + newer.size() - 3 * 4, &unknown, 4);
        CHECK(mod_register(earlier, &w) == KILN_OK && w);
        start_world(full, 0xA600);
        CHECK(!live(earlier) && g_left_bytes.size() == 1);
        CHECK(mod_register(newer, &w) == KILN_OK && w);
        stop_world(0xA600);
        CHECK(g_waiting.size() == 1 && g_waiting[0].bytes == newer);
        start_world(roomy, 0xA700);
        CHECK(!live(earlier) && g_waiting.size() == 1);
        stop_world(0xA700);
        g_waiting.clear();
        g_programs.clear();
        g_program_at.clear();

        // A readable count does not guarantee the arrays are writable. Do not retry the entire list every step.
        g_many = {program("unwritable")};
        static FakeReg blocked;
        blocked.writable = false;
        const size_t before_reads = g_many_reads, before_warn = g_warnings.size();
        start_world(blocked, 0xA800);
        for (int i = 0; i < 12; ++i) programs_pre();
        CHECK(!g_room_due.load() && g_many_reads == before_reads + 2);
        CHECK(g_warnings.size() == before_warn + 1 && g_warnings.back().find("can't be written") != std::string::npos);
        blocked.writable = true;
        blocked.map.erase(kVanillaB);
        --blocked.count;
        programs_pre();
        programs_pre();
        CHECK(live(g_many.front()));
        // No work on an ordinary step, and even an interrupted Pre must leave growth off outside Pre.
        const uint64_t seq = g_pre_seq;
        programs_pre();
        CHECK(g_pre_seq == seq);
        stop_world(0xA800);
        g_room_ready = true;
        start_world(full, 0xA900, false);
        g_list_throws = true;
        try { programs_pre(); CHECK(false); } catch (int e) { CHECK(e == 123); }
        g_list_throws = false;
        CHECK(!g_in_pre);
        const int growths = g_grows;
        const auto deferred = program("deferred");
        char message[256]{};
        CHECK(t_program_register(7, deferred.data(), deferred.size(), &id, message, sizeof message) == KILN_OK &&
              std::string(message) == kProgramWaitRoom && g_grows == growths);
        // Another program can wait for a native at the same time. Each registration must explain its own wait.
        CHECK(t_program_register(8, newer.data(), newer.size(), &id, message, sizeof message) == KILN_OK &&
              std::string(message) == program_wait_reason(true));
        CHECK(refs_with(8, std::string("pending: ") + program_wait_reason(true)) == 1);
        programs_pre();
        CHECK(live(program("deferred")));
        g_assets = &assets;
        std::printf("programs_test: a full list is said once, read once and tried again in the next world\n");
    }

    // the lines Kiln Doctor reads (crates/kiln-manage/src/doctor/program_room.rs) are full_list_lines.txt's
    {
        std::ifstream file(std::filesystem::path(__FILE__).parent_path() / "full_list_lines.txt");
        std::string first, second;
        CHECK(std::getline(file, first) && std::getline(file, second));
        CHECK(first == full_line({2047, 2047, {{"gamma", 75}, {"alpha", 900}, {"beta", 500}}, {{"gamma", 12}, {"beta", 300}},
                                  "\"expandedRoom\" is false in kiln/config/content.json"}));
        CHECK(second == full_line({2047, 2047, {}, {{"beta", 1}}, ""}));
    }

    std::printf("programs_test: %d passed, %d failed\n", g_passed, g_failed);
    return g_failed ? 1 : 0;
}
