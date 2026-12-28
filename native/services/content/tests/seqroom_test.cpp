// SPDX-License-Identifier: MIT
// kiln.content gamedata, host test: the sequence room (docs/re/gamedata.md "Sequence room", 0.2.0-dev.33.29).
// Compiles the real gamedata_clones.cpp over made-up ActionSequenceRegistry id maps that do what the game's code does: its
// create (2 x next_pow2(max(16, n)) slots, half of them usable), its own insert (which grows the map at the limit with the
// map's own allocator and frees the old arrays), its destroy and its find (the same functions as the perk map's, so the
// emulations are perkroom_test.cpp's). Covers: the game's own room (2,170 sequences: 8,192 slots, 1,926 left); mods that
// fit, which change nothing; one more than fits, which waits for the world's next step and grows there; thousands at once;
// the game's insert on the header Kiln leaves; an id another sequence holds in the grown map; player animations; server and
// client worlds, a client world stopping and the next one in its place; the old table freed a step later and never after its
// world; the player's switch; and every doubt (an unresolved build, a map that is not where or how the game makes it, a
// create or a copy that fails), each leaving the game's map as it was. Paths this test does not take are discarded at link
// time (seqroom_test.sh).
#include <windows.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <set>
#include <unordered_set>
#include "../gamedata.h"
#include "services/kiln_capacity_util.hpp"  // libstdc++'s fstream has its own __try: parsed before the macro below
#undef __try
#define __try if (true)
#define __except(x) else if (false)
inline long long _InterlockedOr64(volatile long long* p, long long v) { auto old = *p; *p = old | v; return old; }
inline long long _InterlockedExchange64(volatile long long* p, long long v) { auto old = *p; *p = v; return old; }
#include "../gamedata_clones.cpp"

#include <cstdarg>
#include <stdexcept>
#include <string>

namespace {
// One arena for the made-up registries, resources and tables: the made-up destroy poisons what it frees (a reader of a
// freed table reads 0xdd), and the arena is not a leak.
alignas(64) uint8_t g_arena[96u << 20];
size_t g_arena_used = 0;
uint8_t* arena(size_t n) {
    const size_t at = (g_arena_used + 63) & ~size_t(63);
    if (at + n > sizeof g_arena) throw std::runtime_error("test arena full");
    g_arena_used = at + n;
    std::memset(g_arena + at, 0, n);
    return g_arena + at;
}
std::vector<std::string> g_logs;
}  // namespace

namespace kc {
uintptr_t g_test_active_world = 0;
uint32_t g_test_active_kind = KILN_WORLD_SERVER;
uintptr_t active_world() { return g_test_active_world; }
uint32_t active_kind() { return g_test_active_kind; }
uint64_t store_failed_flush_revision() { return 0; }
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
StoreMutex g_store;
StoreMutex& store_mutex() { return g_store; }
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<void*>(p), n);
    return true;
}
uint32_t fnv1a(const void* p, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; i++) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u;
    return h;
}
std::string lower(std::string s) {  // as code_frontend.cpp's
    for (char& c : s) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c - 'A' + 'a' : c);
    return s;
}
std::string guid_text(const uint8_t* g) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-...", g[3], g[2], g[1], g[0]);
    return b;
}
std::string owner_label(KilnOwner) { return "mod test"; }
void logf(int, const char* fmt, ...) {
    char b[2048];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    g_logs.emplace_back(b);
    if (std::getenv("SEQROOM_LOG")) std::fprintf(stderr, "log: %s\n", b);
}
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
Engine E{};
const KilnAssetsApi* assets_api() { return nullptr; }
namespace gd {
GRegistry sequences, other;
GRegistry& greg(uint32_t section) { return section == KILN_GD_SEQUENCES ? sequences : other; }
const char* section_name(uint32_t) { return "sequences"; }
const TType* type_named(const std::string&) { return nullptr; }  // a resource's GUID is then read at its start
uintptr_t res_data(const uint8_t*, uint32_t, uint64_t*) { return 0; }
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc::gd;
using kc::gjson;
int checks = 0, failures = 0;
void check(bool yes, const std::string& what) {
    ++checks;
    if (!yes) {
        ++failures;
        std::printf("FAIL %s\n", what.c_str());
    }
}
bool logged(const std::string& part) {
    return std::any_of(g_logs.begin(), g_logs.end(), [&](const std::string& l) { return l.find(part) != std::string::npos; });
}

// ---- the game ----------------------------------------------------------------------------------------------------
template <class T>
T get(uintptr_t at) {
    T v{};
    std::memcpy(&v, reinterpret_cast<const void*>(at), sizeof v);
    return v;
}
template <class T>
void set(uintptr_t at, T v) {
    std::memcpy(reinterpret_cast<void*>(at), &v, sizeof v);
}

// The engine's HashMap create: n = max(16, count) rounded up to a power of two, 2n slots, the bits cleared, keys and values
// allocated through the allocator and not cleared, the limit n, the count 0.
uint32_t g_creates = 0;
bool g_create_fails = false, g_create_ignores_count = false;
bool game_create(uintptr_t header, uintptr_t allocator, uint64_t count) {
    ++g_creates;
    if (g_create_fails) return false;
    uint64_t n = 16;
    while (n < count && !g_create_ignores_count) n <<= 1;
    const uint64_t cap = 2 * n;
    auto* bits = arena((cap + 63) / 64 * 8);
    auto* keys = arena(cap * 4);
    auto* values = arena(cap * 8);
    std::memset(keys, 0xcd, cap * 4);  // what the allocator had there
    std::memset(values, 0xcd, cap * 8);
    std::memset(reinterpret_cast<void*>(header), 0, 0x58);
    set(header + 0x00, allocator);
    set(header + 0x08, reinterpret_cast<uintptr_t>(bits));
    set(header + 0x10, cap);
    set(header + 0x18, allocator);
    set(header + 0x20, allocator);
    set(header + 0x28, reinterpret_cast<uintptr_t>(keys));
    set(header + 0x30, cap * 4);
    set(header + 0x38, allocator);
    set(header + 0x40, reinterpret_cast<uintptr_t>(values));
    set(header + 0x48, cap * 8);
    set(header + 0x50, static_cast<uint32_t>(n));
    set(header + 0x54, uint32_t{0});
    return true;
}

// The engine's HashMap destroy: the arrays are freed through the allocators the header names (a null one would crash the
// game), then the header is zeroed.
struct Freed {
    uintptr_t bits = 0, keys = 0, values = 0, a_bits = 0, a_keys = 0, a_values = 0;
    uint64_t cap = 0;
};
uint32_t g_destroys = 0;
std::vector<Freed> g_freed;
bool game_destroy(uintptr_t header) {
    ++g_destroys;
    Freed f;
    f.bits = get<uintptr_t>(header + 0x08), f.cap = get<uint64_t>(header + 0x10), f.keys = get<uintptr_t>(header + 0x28);
    f.values = get<uintptr_t>(header + 0x40);
    f.a_bits = get<uintptr_t>(header + 0x18), f.a_keys = get<uintptr_t>(header + 0x20), f.a_values = get<uintptr_t>(header + 0x38);
    if (f.bits) std::memset(reinterpret_cast<void*>(f.bits), 0xdd, (f.cap + 63) / 64 * 8);
    if (f.keys) std::memset(reinterpret_cast<void*>(f.keys), 0xdd, f.cap * 4);
    if (f.values) std::memset(reinterpret_cast<void*>(f.values), 0xdd, f.cap * 8);
    g_freed.push_back(f);
    std::memset(reinterpret_cast<void*>(header), 0, 0x58);
    return true;
}

bool slot_taken(uintptr_t map, uint64_t i) {
    return (get<uint64_t>(get<uintptr_t>(map + 0x08) + (i >> 6) * 8) >> (i & 63)) & 1;
}
// The registry's find: the count first (0: nothing), then key & (cap - 1) and the next slot while it is taken. 0: not found.
uint64_t game_find(uintptr_t map, uint32_t key) {
    if (!get<uint32_t>(map + 0x54)) return 0;
    const uint64_t cap = get<uint64_t>(map + 0x10);
    const uintptr_t keys = get<uintptr_t>(map + 0x28), values = get<uintptr_t>(map + 0x40);
    for (uint64_t i = key & (cap - 1), n = 0; n < cap && slot_taken(map, i); ++n, i = (i + 1) & (cap - 1))
        if (get<uint32_t>(keys + i * 4) == key) return get<uint64_t>(values + i * 8);
    return 0;
}
void place(uintptr_t map, uint32_t key, uint64_t value) {  // the probe the game's insert and grow share
    const uint64_t cap = get<uint64_t>(map + 0x10);
    uint64_t i = key & (cap - 1);
    while (slot_taken(map, i)) i = (i + 1) & (cap - 1);
    set(get<uintptr_t>(map + 0x40) + i * 8, value);
    set(get<uintptr_t>(map + 0x28) + i * 4, key);
    const uintptr_t word = get<uintptr_t>(map + 0x08) + (i >> 6) * 8;
    set(word, get<uint64_t>(word) | (1ull << (i & 63)));
    set(map + 0x54, get<uint32_t>(map + 0x54) + 1);
}
// The game's own insert: at the limit it makes a table of twice the limit with the map's own allocator, puts every entry
// in it, frees the old arrays and only then inserts.
bool game_insert(uintptr_t map, uint32_t key, uint64_t value) {
    const uint32_t limit = get<uint32_t>(map + 0x50);
    if (get<uint32_t>(map + 0x54) >= limit) {
        const uintptr_t allocator = get<uintptr_t>(map);
        if (!allocator) return false;
        const uintptr_t bigger = reinterpret_cast<uintptr_t>(arena(0x58));
        if (!game_create(bigger, allocator, uint64_t{limit} * 2)) return false;
        const uint64_t cap = get<uint64_t>(map + 0x10);
        const uintptr_t keys = get<uintptr_t>(map + 0x28), values = get<uintptr_t>(map + 0x40);
        for (uint64_t i = 0; i < cap; ++i)
            if (slot_taken(map, i)) place(bigger, get<uint32_t>(keys + i * 4), get<uint64_t>(values + i * 8));
        game_destroy(map);
        std::memcpy(reinterpret_cast<void*>(map), reinterpret_cast<void*>(bigger), 0x58);
    }
    place(map, key, value);
    return true;
}

struct Shape {
    uint64_t cap = 0;
    uint32_t count = 0, limit = 0;
    uintptr_t bits = 0, keys = 0, values = 0;
};
Shape shape(uintptr_t map) {
    return Shape{get<uint64_t>(map + 0x10), get<uint32_t>(map + 0x54), get<uint32_t>(map + 0x50),
                 get<uintptr_t>(map + 0x08), get<uintptr_t>(map + 0x28), get<uintptr_t>(map + 0x40)};
}
bool same_arrays(const Shape& a, const Shape& b) { return a.cap == b.cap && a.bits == b.bits && a.keys == b.keys && a.values == b.values; }

// ---- the made-up process: Kiln's API, the gate's resolution of the two map functions, the capability rows ---------------
constexpr uintptr_t kServer = 0x51000, kClient = 0xc1000;
constexpr uint32_t kGameSeqs = 2170;                     // Patch #2
constexpr uint32_t kRoom = 4096 - kGameSeqs;             // 1,926: the limit of 8,192 slots less the game's own
constexpr int64_t kMapAt = 0x40;                         // gamedata/seqreg.map here
bool g_perk_feature = true, g_feature = true, g_offset_known = true, g_held = false;
std::map<uintptr_t, uintptr_t> g_registries;             // world -> its ActionSequenceRegistry
KilnApi g_fake{};
KilnGateFunctionsApi g_gate{};
KilnCapsApi g_caps{};
struct CapRow {
    uint32_t state = 0, reason = 0;
    std::string text;
};
std::map<std::string, CapRow> g_rows;
std::vector<std::pair<uint32_t, uint64_t>> g_game;       // the game's own sequences: id -> resource

void make_process() {
    g_caps.header.size = sizeof g_caps;
    g_caps.header.version = KILN_CAPS_VERSION;
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        g_rows[std::string(name.ptr, name.len)] = CapRow{state, reason, std::string(text.ptr, text.len)};
        return KILN_OK;
    };
    g_caps.find = [](KilnStr name, KilnCapRow* out) -> KilnResult {  // what the client gate reports for a held name
        static constexpr char kText[] = KILN_CAP_GATE_TEXT "a-check";
        if (!g_held || std::string(name.ptr, name.len) != "gamedata.sequence_room") return KILN_ERR_NOT_FOUND;
        out->state = KILN_CAP_UNAVAILABLE, out->reason = KILN_CAP_REASON_POLICY, out->text = KilnStr{kText, sizeof kText - 1};
        return KILN_OK;
    };
    g_fake = KilnApi{};
    g_fake.size = sizeof(KilnApi);
    g_fake.world = [](uint32_t kind) -> uintptr_t {
        const uintptr_t w = kind == KILN_WORLD_CLIENT ? kClient : kServer;
        return g_registries.count(w) ? w : 0;
    };
    g_fake.on_world_thread = [](uint32_t) -> bool { return true; };
    g_fake.singleton = [](uintptr_t world, KilnStr name) -> uintptr_t {
        const auto it = g_registries.find(world);
        return std::string(name.ptr, name.len) == "ActionSequenceRegistry" && it != g_registries.end() ? it->second : 0;
    };
    g_fake.service = [](KilnStr name, uint32_t) -> const void* {
        return std::string(name.ptr, name.len) == KILN_CAPS_SERVICE ? &g_caps : nullptr;
    };
    g_fake.feature = [](KilnStr s) -> bool {
        const std::string n(s.ptr, s.len);
        return (g_perk_feature && (n == "gamedata.perk_map_layout" || n == "gamedata.perk_map_free")) ||
               (g_feature && n == "gamedata.sequence_map_layout");
    };
    g_fake.constant = [](KilnStr s, int64_t* out) -> KilnResult {
        const std::string n(s.ptr, s.len);
        if (n == "gamedata/perkreg.map") *out = 0x90;
        else if (n == "gamedata/perkmap.bits") *out = 0x08;
        else if (n == "gamedata/perkmap.keys") *out = 0x28;
        else if (n == "gamedata/perkmap.values") *out = 0x40;
        else if (n == "gamedata/perkmap.limit") *out = 0x50;
        else if (n == "gamedata/seqreg.map" && g_offset_known) *out = kMapAt;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    kc::g_api = &g_fake;
    g_gate = KilnGateFunctionsApi{};
    g_gate.header.size = sizeof g_gate;
    g_gate.header.version = KILN_GATE_FUNCTIONS_VERSION;
    g_gate.state = [](uint32_t id) -> uint32_t {
        return id == kiln::gate::functions::gamedata::perkMapCreate::kStableId ||
                       id == kiln::gate::functions::gamedata::perkMapDestroy::kStableId
                   ? KILN_GF_STATE_RESOLVED
                   : 0u;
    };
    kiln::gate::functions::bind(&g_gate);
    g_perk_map_create = &game_create;
    g_perk_map_destroy = &game_destroy;
}

uint32_t g_salt = 0;
std::set<uint32_t> g_keys;  // ids are kept unique (a clash is made on purpose where it is the subject)
// A sequence resource as the registry's map points at it: its GUID at the start.
uint64_t resource(const char* tag, uint8_t g[16]) {
    const uint8_t base[16] = {0x73, 0x65, 0x71};
    for (;; ++g_salt) {
        char salt[64];
        std::snprintf(salt, sizeof salt, "%s-%u", tag, g_salt);
        derive_guid(base, salt, g);
        const uint32_t key = kc::fnv1a(g, 16);
        if (key && g_keys.insert(key).second) break;
    }
    ++g_salt;
    uint8_t* r = arena(16);
    std::memcpy(r, g, 16);
    return reinterpret_cast<uint64_t>(r);
}

// Every test starts from a new process: the game's sequences, no clone, no world, the build checked again.
void reset() {
    g_arena_used = 0;
    g_defs.clear();
    g_defs.reserve(16384);  // the tests hold references
    g_animation_sequences.clear();
    g_seq_maps.clear();
    g_perk_maps.clear();
    g_perk_rooms.clear();
    g_perk_old.clear();
    g_perk_old_n.store(0);
    g_seq_rooms.clear();
    g_seq_old.clear();
    g_seq_old_n.store(0);
    g_seq_wait.store(0);
    g_perk_grow = g_perk_free = g_seq_grow = g_seq_free = -1;
    g_perk_grow_off.clear();
    g_perk_grow_detail.clear();
    g_perk_free_off.clear();
    g_seq_grow_off.clear();
    g_seq_grow_detail.clear();
    g_seq_free_off.clear();
    g_seq_room_on.store(true);
    g_creates = g_destroys = 0;
    g_create_fails = g_create_ignores_count = false;
    g_freed.clear();
    g_registries.clear();
    g_rows.clear();
    g_perk_feature = g_feature = g_offset_known = true;
    g_held = false;
    g_logs.clear();
    g_keys.clear();
    g_game.clear();
    sequences = GRegistry{};
    sequences.available = true;
    for (uint32_t i = 0; i < kGameSeqs; ++i) {
        GEntry e;
        const uint64_t r = resource("game", e.guid);
        e.id = kc::fnv1a(e.guid, 16);
        e.name = "seq_" + std::to_string(i);
        e.sub = 0;  // the game's own sequences, as build_sections lists them
        g_game.emplace_back(e.id, r);
        sequences.entries.push_back(std::move(e));
    }
}

struct World {
    uintptr_t id = 0, map = 0, allocator = 0;
    uint8_t* reg = nullptr;
};
// A world's ActionSequenceRegistry as its loader leaves it: the allocator at +0, the id map made by the create with the
// game's sequence count, the game's sequences put in by the loader's own insert.
World make_world(uintptr_t id) {
    World w;
    w.id = id;
    w.reg = arena(0x100);
    w.allocator = reinterpret_cast<uintptr_t>(arena(16));
    std::memcpy(w.reg, &w.allocator, 8);
    w.map = reinterpret_cast<uintptr_t>(w.reg) + kMapAt;
    game_create(w.map, w.allocator, kGameSeqs);
    for (const auto& [key, value] : g_game) game_insert(w.map, key, value);
    g_registries[id] = reinterpret_cast<uintptr_t>(w.reg);
    std::erase_if(g_seq_maps, [&](const IdMap& m) { return m.world == id; });
    g_seq_maps.push_back(IdMap{id, w.map});  // as seq_map_of finds it (the scan is seqworld_test's subject)
    g_creates = 0;
    return w;
}

Def& add_def(const char* tag) {
    Def d;
    d.section = KILN_GD_SEQUENCES;
    d.data = resource(tag, d.guid);
    d.name = std::string(tag) + "." + std::to_string(g_salt);
    d.base = "seq_0";
    g_defs.push_back(std::move(d));
    return g_defs.back();
}
void add_defs(const char* tag, uint32_t n) {
    for (uint32_t i = 0; i < n; ++i) add_def(tag);
}
// what register_sequence does around the map: put it in, then it is registered and an earlier reason is gone
void reg(Def& d, uintptr_t world) {
    if (ensure_seq(d, world)) d.state = "registered", d.problem.clear();
}
void register_all(uintptr_t world) {
    for (Def& d : g_defs) reg(d, world);
}
// Kiln's Pre of the world, as clones_tick runs it.
void pre(uintptr_t world) {
    const QuietPoint quiet(world);
    const TickPlan plan = tick_plan(4);
    if (plan.free_old) perk_old_free(), seq_old_free();
    if (plan.retry) retry_waiting_sequences(world, +[](Def& d, uintptr_t w) { reg(d, w); });
}

// Every game sequence and every clone registered in `w` is found with its resource by the game's own find.
bool all_found(const World& w, std::string* why) {
    for (const auto& [key, value] : g_game)
        if (game_find(w.map, key) != value) {
            *why = "game sequence " + std::to_string(key) + " lost";
            return false;
        }
    for (const Def& d : g_defs)
        if (d.worlds.count(w.id) && game_find(w.map, kc::fnv1a(d.guid, 16)) != d.data) {
            *why = "clone " + d.name + " lost";
            return false;
        }
    return true;
}
size_t count_in(uintptr_t world) {
    return static_cast<size_t>(std::count_if(g_defs.begin(), g_defs.end(), [&](const Def& d) { return d.worlds.count(world) != 0; }));
}
size_t count_state(const char* state) {
    return static_cast<size_t>(std::count_if(g_defs.begin(), g_defs.end(), [&](const Def& d) { return d.state == state; }));
}

// ---- the tests ---------------------------------------------------------------------------------------------------
// The room the game makes, and mods that fit in it: the map is the game's own to the last one, nothing is said or made.
void test_mods_that_fit() {
    reset();
    const World s = make_world(kServer);
    const Shape g = shape(s.map);
    check(g.cap == 8192 && g.limit == 4096 && g.count == kGameSeqs, "2,170 game sequences: 8,192 slots, limit 4,096");
    add_defs("fits", kRoom);
    register_all(s.id);  // outside any quiet point: a fitting sequence never waits
    const Shape full = shape(s.map);
    std::string why;
    check(count_in(s.id) == kRoom && count_state("waiting") == 0 && count_state("error") == 0 && all_found(s, &why),
          "1,926 mod sequences register at once: " + why);
    check(same_arrays(full, g) && full.limit == g.limit && full.count == 4096 && g_creates == 0 && g_destroys == 0,
          "exactly full: the game's own table, nothing made or freed");
    check(!logged("list grew") && !logged("more action sequences than the game's own room") && !tick_plan(4).retry && !tick_plan(4).free_old,
          "and nothing about the list is said or left to do");
    const SequenceRoom room = clones_sequence_room(s.id);
    check(room.grows_to == 8388608 && !room.grown, "the room says it can grow and has not");
    check(g_rows["gamedata.sequence_room"].state == KILN_CAP_AVAILABLE && g_rows["gamedata.sequence_room"].reason == KILN_CAP_REASON_NONE,
          "the capability row is on: " + g_rows["gamedata.sequence_room"].text);
}

// The first one that does not fit waits for the world's next step and grows the list there; the old table is freed a step
// after that, by the game's own destroy, through the registry's allocator.
void test_one_more() {
    reset();
    const World s = make_world(kServer);
    add_defs("fits", kRoom);
    register_all(s.id);
    const Shape before = shape(s.map);
    Def& d = add_def("over");
    check(!ensure_seq(d, s.id) && d.state == "waiting", "the 1,927th waits, it is not refused: " + d.state + " " + d.problem);
    check(d.problem.find("the game's action sequence list is full (4096 of 4096: 2170 of the game's own, the rest added by mods): "
                         "it grows at the world's next step") != std::string::npos,
          "and says why in plain words: " + d.problem);
    check(d.sequence_failures.empty(), "a wait is no failure: none of its tries is spent");
    check(!attach_sequence(d, s.id) && d.state == "waiting", "attaching it now reports not yet");
    check(same_arrays(shape(s.map), before) && shape(s.map).count == 4096 && g_creates == 0, "the map does not change outside a quiet point");
    check(tick_plan(4).retry && !tick_plan(4).full, "the very next step knows (not the 25th)");
    {
        const QuietPoint quiet(s.id);
        retry_waiting_sequences(s.id, +[](Def& x, uintptr_t w) { reg(x, w); });
        check(d.worlds.count(s.id) && d.state == "registered" && d.problem.empty(), "it registers at that step: " + d.problem);
        seq_old_free();
        check(g_destroys == 0 && g_seq_old.size() == 1, "the step of the growth does not free the table it replaced");
    }
    const Shape after = shape(s.map);
    check(g_creates == 1 && after.cap == 16384 && after.limit == 8192 && after.count == 4097,
          "one growth: 16,384 slots, 4,097 sequences (cap " + std::to_string(after.cap) + ")");
    std::string why;
    check(all_found(s, &why), "every game sequence and every mod's is found by the game's find: " + why);
    check(attach_sequence(d, s.id), "attaching it now succeeds");
    check(logged("the server world's action sequence list grew from 8192 to 16384 slots: room for 8192 action sequences, 4096 now (2170 of the game's own)"),
          "the growth is logged");
    check(logged("the server world now holds more action sequences than the game's own room (4096): Kiln clients from 0.2.0-dev.33.29"),
          "the server says once what a client that cannot grow gets");
    check(tick_plan(5).free_old, "the next step has a table to free");
    pre(s.id);
    check(g_destroys == 1 && g_freed.size() == 1 && g_freed[0].keys == before.keys && g_freed[0].values == before.values &&
              g_freed[0].bits == before.bits && g_freed[0].cap == 8192 && g_freed[0].a_keys == s.allocator &&
              g_freed[0].a_values == s.allocator && g_freed[0].a_bits == s.allocator,
          "which frees the old arrays through the registry's allocator");
    check(same_arrays(shape(s.map), after) && all_found(s, &why) && !tick_plan(6).free_old && g_seq_old.empty(),
          "the live map is untouched: " + why);
    check(clones_sequence_room(s.id).grown, "the room says the list has grown");
    const gjson st = clones_status()["sequenceRoom"];
    check(st["canGrow"] == true && st["canFree"] == true && st["worlds"].size() == 1 && st["worlds"][0]["slots"] == 16384 &&
              st["worlds"][0]["gameSlots"] == 8192 && st["worlds"][0]["keptBytes"] == 0,
          "the status block: " + st.dump());

    // the world goes: the game's destroy on the registry's map frees the bigger arrays with the registry's allocator, as
    // it would the game's own
    g_freed.clear();
    game_destroy(s.map);
    check(g_freed.size() == 1 && g_freed[0].keys == after.keys && g_freed[0].cap == 16384 && g_freed[0].a_keys == s.allocator &&
              g_freed[0].a_values == s.allocator && g_freed[0].a_bits == s.allocator,
          "at teardown the game's own code frees Kiln's bigger table");
}

// Thousands at once are one growth, and the game's own insert works on the header Kiln leaves, its own growth included.
void test_batch_and_game_insert() {
    reset();
    const World s = make_world(kServer);
    add_defs("many", 8000);
    register_all(s.id);
    check(count_in(s.id) == kRoom && count_state("waiting") == 8000 - kRoom, "1,926 fit, the rest wait");
    pre(s.id);
    std::string why;
    check(count_in(s.id) == 8000 && count_state("error") == 0 && all_found(s, &why), "all 8,000 register: " + why);
    check(g_creates == 1 && shape(s.map).cap == 32768 && shape(s.map).count == kGameSeqs + 8000, "with one growth to 32,768 slots");
    pre(s.id);  // the old table
    std::vector<std::pair<uint32_t, uint64_t>> more;
    for (uint32_t i = 0; i < 8000; ++i) {
        uint8_t g[16];
        const uint64_t r = resource("insert", g);
        more.emplace_back(kc::fnv1a(g, 16), r);
    }
    bool inserted = true;
    for (const auto& [key, value] : more) inserted = inserted && game_insert(s.map, key, value);
    bool found = inserted;
    for (const auto& [key, value] : more) found = found && game_find(s.map, key) == value;
    check(found && shape(s.map).cap == 65536 && all_found(s, &why),
          "the game's own insert goes on from Kiln's header, and grows it itself at its limit: " + why);
    Def& d = add_def("after");
    check(ensure_seq(d, s.id) && all_found(s, &why), "and Kiln adds to the game's bigger table in turn: " + why);
}

// An id the grown map holds under another GUID is refused, the other one kept.
void test_second_holder_in_grown_map() {
    reset();
    const World s = make_world(kServer);
    add_defs("fill", kRoom + 1);
    register_all(s.id);
    pre(s.id);
    check(shape(s.map).cap == 16384, "grown");
    Def& d = add_def("clash");
    uint8_t other_guid[16];
    const uint64_t other = resource("holder", other_guid);
    const uint32_t key = kc::fnv1a(d.guid, 16);
    check(game_insert(s.map, key, other), "another sequence sits under the same id");
    {
        const QuietPoint quiet(s.id);
        check(!ensure_seq(d, s.id) && d.state == "error" && d.problem.find("the id 0x") != std::string::npos &&
                  d.problem.find("is already sequence") != std::string::npos,
              "the second holder is refused, both named: " + d.problem);
    }
    check(game_find(s.map, key) == other, "and the first one is kept");
}

// Server and client worlds of one process each grow their own list at their own step; a client world that stops takes only
// its own; the next one in its place starts from the game's table again.
void test_two_worlds() {
    reset();
    const World s = make_world(kServer);
    const World c = make_world(kClient);
    add_defs("both", kRoom + 1);
    register_all(s.id);
    register_all(c.id);
    check(count_in(s.id) == kRoom && count_in(c.id) == kRoom && count_state("waiting") == 1, "each world is full at 1,926");
    {
        const QuietPoint quiet(s.id);
        register_all(c.id);  // the server's step is not the client's quiet point
        register_all(s.id);
    }
    check(count_in(s.id) == kRoom + 1 && count_in(c.id) == kRoom && shape(s.map).cap == 16384 && shape(c.map).cap == 8192,
          "a quiet point is one world's: the server's list grew, the client's waits");
    Def& last = g_defs.back();
    {
        const QuietPoint quiet(c.id);
        register_all(c.id);
    }
    check(last.worlds.count(s.id) && last.worlds.count(c.id) && shape(c.map).cap == 16384, "the client's grows at its own step");
    std::string why;
    check(all_found(s, &why) && all_found(c, &why), "everything is found on both sides: " + why);
    check(g_seq_old.size() == 2, "a table of each waits for its free");

    const KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, c.id};
    on_client_world(&stop, nullptr);
    g_registries.erase(c.id);
    check(g_seq_old.size() == 1 && g_seq_old[0].world == s.id && g_seq_old_n.load() == 1 && g_seq_rooms.size() == 1 &&
              g_seq_rooms[0].world == s.id && count_in(c.id) == 0 && count_in(s.id) == kRoom + 1,
          "the client world stopping drops its own, never its table through Kiln");
    const World c2 = make_world(kClient);  // a new registry under the same world id
    check(shape(c2.map).cap == 8192, "the next client world starts from the game's table");
    {
        const QuietPoint quiet(c2.id);
        seq_old_free();
        check(g_destroys == 0, "and frees nothing of the old one");
        register_all(c2.id);
    }
    check(count_in(c2.id) == kRoom + 1 && shape(c2.map).cap == 16384 && all_found(c2, &why), "and grows its own: " + why);
}

// Player animations are in no definition list: they wait and register the same way.
void test_animations() {
    reset();
    const World s = make_world(kServer);
    add_defs("fill", kRoom);
    register_all(s.id);
    for (int i = 0; i < 3; ++i) {
        Def a;
        a.data = resource("anim", a.guid);
        a.name = kc::guid_text(a.guid);
        g_animation_sequences[kc::fnv1a(a.guid, 16)] = std::move(a);
    }
    register_animation_sequences(s.id);
    check(std::all_of(g_animation_sequences.begin(), g_animation_sequences.end(), [&](const auto& a) { return !a.second.worlds.count(s.id); }) &&
              tick_plan(4).retry && g_creates == 0,
          "animations that do not fit wait");
    pre(s.id);
    bool all = g_creates == 1;
    for (const auto& [id, a] : g_animation_sequences) all = all && a.worlds.count(s.id) && game_find(s.map, id) == a.data;
    check(all && !tick_plan(5).retry, "and register at the next step");
}

// Every doubt leaves the game's list as it is, with one plain reason; it is not tried again and again.
void test_doubts() {
    struct Case {
        const char* what;
        const char* why;
        void (*spoil)(World&);
    };
    const Case cases[] = {
        {"the feature did not resolve", "action sequence list bigger on this game build yet", [](World&) { g_feature = false; }},
        {"the map's offset is not known", "action sequence list bigger on this game build yet", [](World&) { g_offset_known = false; }},
        {"the perk list's functions are not checked here", "action sequence list bigger on this game build yet", [](World&) { g_perk_feature = false; }},
        {"the row is held on this build", "held until it is seen working there", [](World&) { g_held = true; }},
        {"the map is not where the registry keeps it", "the list is not where this game build keeps it",
         [](World& w) { g_registries[w.id] += 8; std::memcpy(reinterpret_cast<uint8_t*>(g_registries[w.id]), &w.allocator, 8); }},
        {"the limit is not the create's", "the list is not as the game makes it", [](World& w) { set(w.map + 0x50, uint32_t{5000}); }},
        {"the keys have another allocator", "the list is not as the game makes it", [](World& w) { set(w.map + 0x20, uintptr_t{0x1234}); }},
        {"the registry has another allocator", "the map's allocator is not its registry's", [](World& w) { set(w.map - kMapAt, uintptr_t{0x1234}); }},
        {"the game cannot make a bigger one", "the game could not allocate a bigger one (16384 slots)", [](World&) { g_create_fails = true; }},
        {"the bigger one is not what was asked", "the bigger copy did not check out", [](World&) { g_create_ignores_count = true; }},
    };
    for (const Case& c : cases) {
        reset();
        World s = make_world(kServer);
        c.spoil(s);
        add_defs("doubt", kRoom + 5);
        const Shape before = shape(s.map);
        {
            const QuietPoint quiet(s.id);
            register_all(s.id);
        }
        const std::string what = c.what;
        check(count_in(s.id) == kRoom && count_state("waiting") == 0, what + ": the 1,926 that fit register, the rest do not wait for nothing");
        const Def& d = g_defs.back();
        check(d.state == "error" && d.problem.find("the game's action sequence list is full (4096 of 4096") != std::string::npos &&
                  d.problem.find(c.why) != std::string::npos,
              what + ": refused with the reason: " + d.problem);
        const Shape after = shape(s.map);
        std::string why;
        check(same_arrays(after, before) && after.count == 4096 && g_destroys == 0 && g_seq_old.empty() && all_found(s, &why),
              what + ": the game's map is as it was: " + why);
        check(g_creates <= 1, what + ": the game is asked for a table once at most, not once per sequence");
        check(std::count_if(g_logs.begin(), g_logs.end(), [&](const std::string& l) { return l.find(d.name + " in server world") != std::string::npos; }) == 1,
              what + ": one line for that sequence");
        check(clones_sequence_room(s.id).grows_to == 0, what + ": the room no longer says it grows");
    }
}

void test_unresolved_build_row() {
    reset();
    g_feature = false;
    seq_grow_ready();
    const CapRow row = g_rows["gamedata.sequence_room"];
    check(row.state == KILN_CAP_UNAVAILABLE && row.reason == KILN_CAP_REASON_SYMBOL_MISSING &&
              row.text.find("gamedata.sequence_map_layout") != std::string::npos,
          "the capability row says which name is missing: " + row.text);
    const gjson st = clones_status()["sequenceRoom"];
    check(st["canGrow"] == false && st.value("why", "").find("action sequence list bigger") != std::string::npos,
          "and the status says it cannot grow: " + st.dump());
    check(clones_status()["perkRoom"]["canGrow"] == true, "the perk list is not touched by it");
}

// The player's switch: the game's own list stays, as on a build where it cannot grow.
void test_switch_off() {
    reset();
    const World s = make_world(kServer);
    seq_grow_ready();
    clones_sequence_room_switch(false);
    CapRow row = g_rows["gamedata.sequence_room"];
    check(row.state == KILN_CAP_UNAVAILABLE && row.reason == KILN_CAP_REASON_POLICY && row.text.find("expandedRoom") != std::string::npos,
          "the capability row says the player switched it off: " + row.text);
    const gjson off = clones_status()["sequenceRoom"];
    check(off["canGrow"] == false && off.value("why", "").find("expandedRoom") != std::string::npos, "so does the status: " + off.dump());
    check(clones_status()["perkRoom"]["canGrow"] == true && !clones_status()["perkRoom"].contains("why"), "the perk list has no such switch");
    clones_sequence_room_switch(true);
    check(clones_status()["sequenceRoom"]["canGrow"] == true && !clones_status()["sequenceRoom"].contains("why"), "on again: the status too");
    clones_sequence_room_switch(false);
    add_defs("off", kRoom + 1);
    const Shape before = shape(s.map);
    {
        const QuietPoint quiet(s.id);
        register_all(s.id);
    }
    check(g_defs.back().state == "error" && g_defs.back().problem.find("\"expandedRoom\" is false in kiln/config/content.json") != std::string::npos,
          "the sequence that does not fit is refused with that: " + g_defs.back().problem);
    check(same_arrays(shape(s.map), before) && g_creates == 0 && clones_sequence_room(s.id).grows_to == 0, "and the game's table stays");

    reset();  // the switch told before the build was checked: the row is right when it is
    clones_sequence_room_switch(false);
    seq_grow_ready();
    check(g_rows["gamedata.sequence_room"].reason == KILN_CAP_REASON_POLICY, "the order does not matter");
}
}  // namespace

int main() {
    try {
        make_process();
        test_mods_that_fit();
        test_one_more();
        test_batch_and_game_insert();
        test_second_holder_in_grown_map();
        test_two_worlds();
        test_animations();
        test_doubts();
        test_unresolved_build_row();
        test_switch_off();
    } catch (const std::exception& e) {
        std::printf("FAIL threw: %s\n", e.what());
        ++failures;
    }
    std::printf("seqroom-test: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
