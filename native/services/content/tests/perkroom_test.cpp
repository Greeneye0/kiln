// SPDX-License-Identifier: MIT
// kiln.content gamedata, host test: the perk room (docs/re/gamedata.md "Perk room", 0.2.0-dev.33).
// Compiles the real gamedata_clones.cpp over made-up PerkRegistry id maps: the game's create (an emulation of
// gamedata/PerkMapCreate, server 0x96f670 on Patch #2: 2 x next_pow2(max(16, n)) slots, half of them usable) and its
// find (PerkRegistryFind, server 0x951020: the count first, then linear probing that stops at the first free slot).
// Covers: the game's own room (372 perks: 1,024 slots, room for 140 more), growth at a quiet point that keeps every game
// entry findable, 600 and 5,000 clones past the old cap of 512, the load factor after every growth, the old table kept
// whole, a clone outside a quiet point waiting for the world's next step, a build that cannot grow (plain reason, map
// untouched), the allocator / create / copy / ceiling refusals, server and client parity with placeholders and a
// client-only perk, the client world stopping, and the status block. Also the follow-ups of 0.2.0-dev.33.4: the table a
// growth replaced is freed by the game's own destroy (an emulation) at a later Pre of its world and never before, never
// when the registry still reads it or its allocators are not the registry's, and is left to the world when the world stops;
// a perk that waited for a quiet point registers at the next Pre, not the 25th step; a perk that registers loses the reason
// of its earlier refusal. Paths this test does not take are discarded at link time (perkroom_test.sh).
#include <windows.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cctype>
#include <cstdio>
#include <cstring>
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
// One arena for the made-up registries and every table the made-up create hands out: the made-up destroy poisons the arrays
// it frees (a reader of a freed table reads 0xdd), and the arena is not a leak.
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
    if (std::getenv("PERKROOM_LOG")) std::fprintf(stderr, "log: %s\n", b);
}
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
Engine E{};
const KilnAssetsApi* assets_api() { return nullptr; }
namespace gd {
GRegistry perks;
GRegistry& greg(uint32_t) { return perks; }
const char* section_name(uint32_t) { return "perks"; }
const TType* type_named(const std::string&) { return nullptr; }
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
// The engine's HashMap create (gamedata/PerkMapCreate): destroy (a zeroed header has nothing to free), n = max(16, count)
// rounded up to a power of two, 2n slots, the bits cleared, keys and values allocated through the allocator and not
// cleared, the limit n (halfLimit = 1), the count 0.
uint32_t g_creates = 0;
uintptr_t g_create_allocator = 0;
bool g_create_fails = false, g_create_ignores_count = false;
bool game_create(uintptr_t header, uintptr_t allocator, uint64_t count) {
    ++g_creates;
    g_create_allocator = allocator;
    if (g_create_fails) return false;
    uint64_t n = 16;
    while (n < count && !g_create_ignores_count) n <<= 1;
    const uint64_t cap = 2 * n;
    auto* bits = reinterpret_cast<uint64_t*>(arena((cap + 63) / 64 * 8));
    auto* keys = reinterpret_cast<uint32_t*>(arena(cap * 4));
    auto* values = reinterpret_cast<uint64_t*>(arena(cap * 8));
    std::memset(keys, 0xcd, cap * 4);  // what the allocator had there
    std::memset(values, 0xcd, cap * 8);
    auto* h = reinterpret_cast<uint8_t*>(header);
    auto put = [&](size_t off, auto v) { std::memcpy(h + off, &v, sizeof v); };
    std::memset(h, 0, 0x58);
    put(0x00, allocator);
    put(0x08, reinterpret_cast<uintptr_t>(bits));
    put(0x10, cap);
    put(0x18, allocator);
    put(0x20, allocator);
    put(0x28, reinterpret_cast<uintptr_t>(keys));
    put(0x30, cap * 4);
    put(0x38, allocator);
    put(0x40, reinterpret_cast<uintptr_t>(values));
    put(0x48, cap * 8);
    put(0x50, static_cast<uint32_t>(n));
    put(0x54, uint32_t{0});
    return true;
}

// The engine's HashMap destroy (gamedata/PerkMapDestroy, server 0x93a630): the bits, keys and values it frees, then the
// header zeroed. The made-up one poisons what it frees: a table that is read after it reads 0xdd.
struct Freed {
    uintptr_t bits = 0, keys = 0, values = 0, allocator = 0;
    uint64_t cap = 0;
};
uint32_t g_destroys = 0;
bool g_destroy_fails = false;
std::vector<Freed> g_freed;
bool game_destroy(uintptr_t header) {
    ++g_destroys;
    if (g_destroy_fails) return false;
    auto* h = reinterpret_cast<uint8_t*>(header);
    auto get = [&](size_t off) {
        uint64_t v = 0;
        std::memcpy(&v, h + off, 8);
        return v;
    };
    Freed f;
    f.bits = get(0x08), f.cap = get(0x10), f.allocator = get(0x18), f.keys = get(0x28), f.values = get(0x40);
    if (f.bits) std::memset(reinterpret_cast<void*>(f.bits), 0xdd, (f.cap + 63) / 64 * 8);
    if (f.keys) std::memset(reinterpret_cast<void*>(f.keys), 0xdd, f.cap * 4);
    if (f.values) std::memset(reinterpret_cast<void*>(f.values), 0xdd, f.cap * 8);
    g_freed.push_back(f);
    std::memset(h, 0, 0x58);
    return true;
}

// PerkRegistryFind: the count first (0: nothing), then key & (cap - 1) and the next slot while its bit is set. 0: not found.
uint64_t game_find(uintptr_t map, uint32_t key) {
    uint32_t count = 0;
    uint64_t cap = 0;
    uintptr_t b = 0, k = 0, v = 0;
    std::memcpy(&count, reinterpret_cast<void*>(map + 0x54), 4);
    if (!count) return 0;
    std::memcpy(&cap, reinterpret_cast<void*>(map + 0x10), 8);
    std::memcpy(&b, reinterpret_cast<void*>(map + 0x08), 8);
    std::memcpy(&k, reinterpret_cast<void*>(map + 0x28), 8);
    std::memcpy(&v, reinterpret_cast<void*>(map + 0x40), 8);
    const auto* bits = reinterpret_cast<const uint64_t*>(b);
    const auto* keys = reinterpret_cast<const uint32_t*>(k);
    const auto* values = reinterpret_cast<const uint64_t*>(v);
    for (uint64_t i = key & (cap - 1), n = 0; n < cap && ((bits[i >> 6] >> (i & 63)) & 1); ++n, i = (i + 1) & (cap - 1))
        if (keys[i] == key) return values[i];
    return 0;
}

struct Shape {
    uint64_t cap = 0;
    uint32_t count = 0, limit = 0;
    uintptr_t bits = 0, keys = 0, values = 0;
};
Shape shape(uintptr_t map) {
    Shape s;
    std::memcpy(&s.cap, reinterpret_cast<void*>(map + 0x10), 8);
    std::memcpy(&s.count, reinterpret_cast<void*>(map + 0x54), 4);
    std::memcpy(&s.limit, reinterpret_cast<void*>(map + 0x50), 4);
    std::memcpy(&s.bits, reinterpret_cast<void*>(map + 0x08), 8);
    std::memcpy(&s.keys, reinterpret_cast<void*>(map + 0x28), 8);
    std::memcpy(&s.values, reinterpret_cast<void*>(map + 0x40), 8);
    return s;
}
bool same_shape(const Shape& a, const Shape& b) {
    return a.cap == b.cap && a.count == b.count && a.limit == b.limit && a.bits == b.bits && a.keys == b.keys && a.values == b.values;
}
uint32_t bits_set(const Shape& s) {
    uint32_t n = 0;
    for (uint64_t i = 0; i < s.cap; ++i) n += (reinterpret_cast<const uint64_t*>(s.bits)[i >> 6] >> (i & 63)) & 1;
    return n;
}

// ---- the made-up process: Kiln's API, the gate's resolution of gamedata.perkMapCreate --------------------------------
constexpr uintptr_t kServer = 0x51000, kClient = 0xc1000;
constexpr uint32_t kGamePerks = 372;  // Patch #2, server and client (lab logs)
bool g_feature = true, g_resolved = true, g_hosted = true, g_free_feature = true, g_free_resolved = true;
int64_t g_limit_at = 0x50;
KilnApi g_fake{};
KilnGateFunctionsApi g_gate{};
std::vector<std::pair<uint32_t, uint64_t>> g_game;  // the game's own perks: FNV-1a(GUID) -> Perk*

void make_process() {
    g_fake = KilnApi{};
    g_fake.size = sizeof(KilnApi);
    g_fake.world = [](uint32_t kind) -> uintptr_t { return kind == KILN_WORLD_CLIENT ? kClient : g_hosted ? kServer : 0; };
    g_fake.on_world_thread = [](uint32_t) -> bool { return true; };
    g_fake.feature = [](KilnStr s) -> bool {
        const std::string n(s.ptr, s.len);
        return (g_feature && n == "gamedata.perk_map_layout") || (g_free_feature && n == "gamedata.perk_map_free");
    };
    g_fake.constant = [](KilnStr s, int64_t* out) -> KilnResult {
        const std::string n(s.ptr, s.len);
        if (n == "gamedata/perkreg.map") *out = 0x90;
        else if (n == "gamedata/perkmap.bits") *out = 0x08;
        else if (n == "gamedata/perkmap.keys") *out = 0x28;
        else if (n == "gamedata/perkmap.values") *out = 0x40;
        else if (n == "gamedata/perkmap.limit") *out = g_limit_at;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    kc::g_api = &g_fake;
    g_gate = KilnGateFunctionsApi{};
    g_gate.header.size = sizeof g_gate;
    g_gate.header.version = KILN_GATE_FUNCTIONS_VERSION;
    g_gate.state = [](uint32_t id) -> uint32_t {
        if (g_resolved && id == kiln::gate::functions::gamedata::perkMapCreate::kStableId) return KILN_GF_STATE_RESOLVED;
        if (g_free_resolved && id == kiln::gate::functions::gamedata::perkMapDestroy::kStableId) return KILN_GF_STATE_RESOLVED;
        return 0u;
    };
    kiln::gate::functions::bind(&g_gate);
    g_perk_map_create = &game_create;
    g_perk_map_destroy = &game_destroy;
}

void guid_of(const char* tag, uint32_t i, uint8_t out[16]) {
    const uint8_t base[16] = {0x70, 0x65, 0x72, 0x6b};
    char salt[64];
    std::snprintf(salt, sizeof salt, "%s-%u", tag, i);
    derive_guid(base, salt, out);
}

std::set<uint32_t> g_keys;  // every key handed out: the fixture keeps ids unique (a clash is another test's subject)
uint32_t fresh_key(const char* tag, uint32_t& i, uint8_t g[16]) {
    for (;; ++i) {
        guid_of(tag, i, g);
        const uint32_t key = kc::fnv1a(g, 16);
        if (key && g_keys.insert(key).second) return key;
    }
}

// Every test starts from a new process: the game's perks in the registry, no clone, no world, growth checked again.
void reset() {
    g_arena_used = 0;
    g_defs.clear();
    g_perk_maps.clear();
    g_perk_rooms.clear();
    g_perk_old.clear();
    g_perk_old_n.store(0);
    g_perk_wait.store(0);
    g_perk_grow = -1;
    g_perk_grow_off.clear();
    g_perk_grow_detail.clear();
    g_perk_free = -1;
    g_perk_free_off.clear();
    g_perkreg_map = 0;
    g_creates = 0;
    g_create_allocator = 0;
    g_create_fails = g_create_ignores_count = false;
    g_destroys = 0;
    g_destroy_fails = false;
    g_freed.clear();
    kc::g_test_active_world = 0;
    kc::g_test_active_kind = KILN_WORLD_SERVER;
    g_feature = g_resolved = g_hosted = g_free_feature = g_free_resolved = true;
    g_limit_at = 0x50;
    g_logs.clear();
    g_keys.clear();
    g_game.clear();
    perks = GRegistry{};
    perks.available = true;
    uint32_t salt = 0;
    for (uint32_t i = 0; i < kGamePerks; ++i, ++salt) {
        GEntry e;
        const uint32_t key = fresh_key("game", salt, e.guid);
        e.id = key;
        e.name = "perk_" + std::to_string(i);
        e.addr = 0x7a0000000000ull + uint64_t{i} * 0x200;
        g_game.emplace_back(key, e.addr);
        perks.entries.push_back(std::move(e));
    }
}

struct World {
    uintptr_t id = 0, map = 0, allocator = 0;
    uint8_t* reg = nullptr;
};
// A world's PerkRegistry as its loader leaves it: the allocator at +0, the id map at +0x90 made by the create with the
// list's perk count, the game's perks put in by the loader's own probe.
World make_world(uintptr_t id) {
    World w;
    w.id = id;
    w.reg = arena(0x100);
    w.allocator = reinterpret_cast<uintptr_t>(arena(16));
    std::memcpy(w.reg, &w.allocator, 8);
    w.map = reinterpret_cast<uintptr_t>(w.reg) + 0x90;
    game_create(w.map, w.allocator, kGamePerks);
    std::string err;
    for (const auto& [key, value] : g_game)
        if (!map_put(w.map, key, value, "perk registry", &err)) throw std::runtime_error("the game's own perks do not fit: " + err);
    g_perk_maps.push_back(IdMap{id, w.map});  // as perk_map_of finds it (the scan is the sequence tests' subject)
    g_creates = 0;
    return w;
}

uint32_t g_salt = 0;
Def& add_def(const char* tag, bool placeholder = false) {
    Def d;
    d.section = KILN_GD_PERKS;
    fresh_key(tag, g_salt, d.guid);
    d.name = std::string(tag) + "." + std::to_string(g_salt++);
    d.data = 0x5a0000000000ull + uint64_t{g_salt} * 0x100;
    d.placeholder = placeholder;
    g_defs.push_back(std::move(d));
    return g_defs.back();
}

// Every game perk and every clone registered in `w` is found with its value by the game's own find.
bool all_found(const World& w, std::string* why) {
    for (const auto& [key, value] : g_game)
        if (game_find(w.map, key) != value) {
            *why = "game perk " + std::to_string(key) + " lost";
            return false;
        }
    for (const Def& d : g_defs)
        if (d.worlds.count(w.id) && game_find(w.map, kc::fnv1a(d.guid, 16)) != d.data) {
            *why = "clone " + d.name + " lost";
            return false;
        }
    return true;
}
bool load_factor_holds(const World& w) {
    const Shape s = shape(w.map);
    return s.cap && (s.cap & (s.cap - 1)) == 0 && s.limit == s.cap / 2 && s.count <= s.limit && bits_set(s) == s.count;
}
size_t count_in(uintptr_t world) {
    return static_cast<size_t>(std::count_if(g_defs.begin(), g_defs.end(), [&](const Def& d) { return d.worlds.count(world) != 0; }));
}
// ensure_perk leaves the state of a perk that registers to register_perk ("registered" once its fields are applied): a perk
// that waited still says "waiting" here, and is registered when it is in the world
size_t count_state(const char* state) {
    return static_cast<size_t>(std::count_if(g_defs.begin(), g_defs.end(), [&](const Def& d) { return d.state == state; }));
}

// ---- the tests ---------------------------------------------------------------------------------------------------
// The room the game makes: 372 perks, 1,024 slots, half usable: 140 for every mod together.
void test_game_room() {
    reset();
    const World s = make_world(kServer);
    const Shape g = shape(s.map);
    check(g.cap == 1024 && g.limit == 512 && g.count == kGamePerks, "372 game perks: 1,024 slots, limit 512 (cap " + std::to_string(g.cap) + ")");
    std::string why;
    check(all_found(s, &why), "the made-up loader's entries are found by the game's find: " + why);
}

// 600 mod perks on the server: 140 fit, the rest wait outside a quiet point, then all register at the world's Pre with one
// growth; every game entry and clone is found, the load factor holds, the old table stays whole and allocated.
void test_grow_600() {
    reset();
    const World s = make_world(kServer);
    g_defs.reserve(700);
    for (int i = 0; i < 600; ++i) add_def("level-scaler-debug.health");
    const Shape before = shape(s.map);
    for (Def& d : g_defs) ensure_perk(d, s.id);  // a mod's Define off the world's Pre (a managed tick, a sync)
    check(count_state("waiting") == 460, "outside a quiet point 140 register and 460 wait (" + std::to_string(count_state("waiting")) + " wait)");
    check(count_state("error") == 0, "and none is refused");
    const Def& first_wait = g_defs[140];
    check(first_wait.problem ==
              "the game's perk list is full (512 of 512: 372 of the game's own, the rest added by mods and kept for mods that are gone): "
              "it grows at the world's next step",
          "a waiting perk says why in plain words: " + first_wait.problem);
    const Shape full = shape(s.map);
    check(full.cap == before.cap && full.keys == before.keys && full.count == 512, "the map does not change outside a quiet point");
    check(g_creates == 0, "no create outside a quiet point");
    {
        const QuietPoint quiet(s.id);  // Kiln's Pre of the server world
        for (Def& d : g_defs)
            if (d.state == "waiting") ensure_perk(d, s.id);
    }
    check(count_in(s.id) == 600 && count_state("error") == 0, "at the world's Pre every waiting perk registers");
    const Shape after = shape(s.map);
    check(g_creates == 1 && g_create_allocator == s.allocator, "one create, with the registry's own allocator");
    check(after.cap == 2048 && after.limit == 1024 && after.count == kGamePerks + 600,
          "one growth for the batch: 2,048 slots, 972 perks (cap " + std::to_string(after.cap) + ", count " + std::to_string(after.count) + ")");
    check(load_factor_holds(s), "the load factor holds (count <= limit = cap / 2, the bits agree)");
    std::string why;
    check(all_found(s, &why), "every game perk and all 600 clones are found by the game's find: " + why);
    check(after.keys != before.keys && bits_set(before) == 512, "the old table stays allocated and whole (512 entries)");
    bool old_ok = true;
    for (const auto& [key, value] : g_game) {
        const auto* bits = reinterpret_cast<const uint64_t*>(before.bits);
        const auto* keys = reinterpret_cast<const uint32_t*>(before.keys);
        const auto* values = reinterpret_cast<const uint64_t*>(before.values);
        bool found = false;
        for (uint64_t i = key & (before.cap - 1), n = 0; n < before.cap && ((bits[i >> 6] >> (i & 63)) & 1); ++n, i = (i + 1) & (before.cap - 1))
            if (keys[i] == key) {
                found = values[i] == value;
                break;
            }
        old_ok = old_ok && found;
    }
    check(old_ok, "a reader that kept the old arrays still finds every game perk in them");
    check(logged("the server world's perk list grew from 1024 to 2048 slots: room for 1024 perks, 512 now (372 of the game's own)"),
          "the growth is logged in plain words");
    check(logged("the server world now holds more perks than the game's own room (512): Kiln clients from 0.2.0-dev.33.3"),
          "the server says once that clients which cannot grow their list are refused");
    check(g_defs[0].room_note.empty() && g_defs.back().room_note.find("past the game's own perk room (512 perks): a player whose Kiln cannot") == 0,
          "a perk past the game's own room says so in its definition's warnings: " + g_defs.back().room_note);
    const PerkRoom* room = nullptr;
    for (const PerkRoom& r : g_perk_rooms)
        if (r.world == s.id) room = &r;
    check(room && room->game_cap == 1024 && room->grows == 1 && room->kept_bytes == 1024 * 12 + 128, "the room record: game slots, grows, kept bytes");
}

// 5,000 clones defined one at a time in a quiet point: each growth doubles (1,024 -> 16,384 slots); every entry stays found.
void test_grow_5000() {
    reset();
    const World s = make_world(kServer);
    g_defs.reserve(5100);
    const QuietPoint quiet(s.id);
    std::vector<uint64_t> caps;
    bool always = true;
    for (int i = 0; i < 5000; ++i) {
        Def& d = add_def("many");
        if (!ensure_perk(d, s.id)) {
            check(false, "clone " + std::to_string(i) + " refused: " + d.problem);
            return;
        }
        const Shape now = shape(s.map);
        if (caps.empty() || caps.back() != now.cap) caps.push_back(now.cap);
        always = always && now.count <= now.limit && now.limit == now.cap / 2;
    }
    check(always, "the load factor holds after every one of 5,000 inserts");
    check(caps == std::vector<uint64_t>{1024, 2048, 4096, 8192, 16384}, "the map doubles each time it is full: 1,024 to 16,384 slots");
    check(g_creates == 4 && shape(s.map).count == kGamePerks + 5000, "four growths, 5,372 perks");
    check(load_factor_holds(s), "the bits agree with the count at the end");
    std::string why;
    check(all_found(s, &why), "every game perk and all 5,000 clones are found by the game's find: " + why);
    check(g_perk_rooms.size() == 1 && g_perk_rooms[0].kept_bytes == (1024 + 2048 + 4096 + 8192) * 12 + (1024 + 2048 + 4096 + 8192) / 8,
          "every old table is counted as kept");
}

// A build where Kiln cannot grow the map: the perk past the room is refused with the plain reason, the map is untouched.
void test_cannot_grow() {
    struct Case {
        const char* what;
        bool feature, resolved;
        int64_t limit_at;
        const char* why;
    };
    const Case cases[] = {
        {"the feature is off", false, true, 0x50, "yet (Kiln has not checked how this build keeps it)"},
        {"the create is not resolved", true, false, 0x50, "yet (Kiln has not checked how this build keeps it)"},
        {"the limit is not where Kiln reads it", true, true, 0x4c, "(the game keeps it differently from what Kiln knows)"},
    };
    for (const Case& c : cases) {
        reset();
        g_feature = c.feature, g_resolved = c.resolved, g_limit_at = c.limit_at;
        const World s = make_world(kServer);
        for (int i = 0; i < 150; ++i) add_def("nogrow");
        const Shape before = shape(s.map);
        {
            const QuietPoint quiet(s.id);
            for (Def& d : g_defs) ensure_perk(d, s.id);
        }
        check(count_state("error") == 10 && count_state("waiting") == 0, std::string(c.what) + ": 140 register, 10 are refused");
        check(g_defs.back().problem == std::string("the game's perk list is full (512 of 512: 372 of the game's own, the rest added by mods and "
                                                   "kept for mods that are gone); Kiln cannot make the game's perk list bigger on this game build ") + c.why,
              std::string(c.what) + ": the refusal names the cause in plain words: " + g_defs.back().problem);
        const Shape after = shape(s.map);
        check(after.cap == before.cap && after.keys == before.keys && after.count == 512 && g_creates == 0, std::string(c.what) + ": the map is untouched");
        check(logged("gamedata: perk " + g_defs.back().name + " in the server world: the game's perk list is full"), std::string(c.what) + ": a warning is logged");
        {
            const std::string line = "gamedata: perk " + g_defs.back().name + " in the server world:";
            auto warnings = [&] { return std::count_if(g_logs.begin(), g_logs.end(), [&](const std::string& l) { return l.find(line) != std::string::npos; }); };
            const auto once = warnings();
            const QuietPoint quiet(s.id);
            ensure_perk(g_defs.back(), s.id);
            ensure_perk(g_defs.back(), s.id);
            check(once == 1 && warnings() == 1 && g_defs.back().state == "error", std::string(c.what) + ": tried again for the same reason, no new warning");
        }
        const gjson st = clones_status()["perkRoom"];
        check(st["canGrow"] == false && st.value("why", "").find("Kiln cannot make the game's perk list bigger") == 0 &&
                  st.value("detail", "").find(c.limit_at == 0x50 ? "gamedata.perk_map_layout" : "gamedata/perkmap.*") != std::string::npos,
              std::string(c.what) + ": the status says it cannot grow, why in plain words and which sigdb names: " + st.dump());
        const std::string refusal = g_defs.back().problem;
        check(refusal.find("gamedata.") == std::string::npos && refusal.find("sigdb") == std::string::npos,
              std::string(c.what) + ": a player's refusal names no sigdb feature or constant: " + refusal);
    }
}

// The refusals of a growth that cannot be done safely; the live map stays as it was each time.
void test_refusals() {
    auto past_room = [](const World& s, const char* tag) -> Def& {
        for (int i = 0; i < 140; ++i) add_def(tag);
        for (Def& d : g_defs) ensure_perk(d, s.id);
        return add_def(tag);
    };
    {
        reset();
        World s = make_world(kServer);
        const uintptr_t other = 0x1234;
        std::memcpy(s.reg, &other, 8);  // the registry's allocator is not the map's
        Def& d = past_room(s, "alloc");
        const Shape before = shape(s.map);
        const QuietPoint quiet(s.id);
        check(!ensure_perk(d, s.id) && d.state == "error" && d.problem.find("the map's allocator is not its registry's") != std::string::npos,
              "a map whose allocator is not its registry's is not grown: " + d.problem);
        check(same_shape(shape(s.map), before) && g_creates == 0, "and is untouched");
    }
    {
        reset();
        const World s = make_world(kServer);
        Def& d = past_room(s, "nomem");
        g_create_fails = true;
        const Shape before = shape(s.map);
        const QuietPoint quiet(s.id);
        check(!ensure_perk(d, s.id) && d.problem.find("the game could not allocate a bigger one (2048 slots)") != std::string::npos,
              "a create that fails is a plain refusal: " + d.problem);
        check(same_shape(shape(s.map), before), "and the map is untouched");
    }
    {
        reset();
        const World s = make_world(kServer);
        Def& d = past_room(s, "small");
        g_create_ignores_count = true;
        const Shape before = shape(s.map);
        const QuietPoint quiet(s.id);
        check(!ensure_perk(d, s.id) && d.problem.find("the bigger copy did not check out") != std::string::npos,
              "a table of the wrong size is never swapped in: " + d.problem);
        check(same_shape(shape(s.map), before), "and the map is untouched");
    }
    {
        reset();
        const World s = make_world(kServer);
        std::string err;
        bool wait = false;
        const Shape before = shape(s.map);
        const QuietPoint quiet(s.id);
        check(!perk_map_room(s.id, s.map, uint64_t{1} << 23, &err, &wait) && !wait &&
                  err.find("it cannot grow past 8388608 perks") != std::string::npos,
              "the ceiling is a plain refusal: " + err);
        check(same_shape(shape(s.map), before) && g_creates == 0, "and the map is untouched");
        check(perk_map_room(s.id, s.map, 140, &err, &wait) && g_creates == 0, "room that is there needs no growth");
    }
    {
        reset();
        const World s = make_world(kServer);
        const World c = make_world(kClient);
        Def& d = past_room(s, "other");
        const QuietPoint quiet(c.id);  // the client world's Pre does not make the server's map grow
        check(!ensure_perk(d, s.id) && d.state == "waiting" && g_creates == 0, "a quiet point is one world's: another world's perk waits");
    }
}

// Server and client in one process (a hosted game), each world with its own PerkRegistry and the same 372 game perks. The
// server has 600 mod perks and the 67 placeholders its world record keeps; the client has those (the content sync) and a
// client-only perk set of 10. Before 0.2.0-dev.33 the client ran out first (its map holds the union). Now both grow to the
// same room, placeholders take no mod's room, and nothing is refused on either side.
void test_parity_and_status() {
    reset();
    const World s = make_world(kServer);
    const World c = make_world(kClient);
    g_defs.reserve(800);
    for (int i = 0; i < 67; ++i) add_def("missing", true);
    for (int i = 0; i < 600; ++i) add_def("level-scaler-debug.health");
    for (int i = 0; i < 10; ++i) add_def("client-only");
    {
        const QuietPoint quiet(s.id);
        for (Def& d : g_defs)
            if (d.name.rfind("client-only", 0) != 0) ensure_perk(d, s.id);
    }
    {
        const QuietPoint quiet(c.id);  // on_client_pre's quiet point (the hosted client world's Pre)
        for (Def& d : g_defs) ensure_perk(d, c.id);
    }
    check(count_state("error") == 0 && count_state("waiting") == 0 && count_in(s.id) == 667 && count_in(c.id) == 677,
          "no perk is refused or waits on either side");
    const Shape ss = shape(s.map), cs = shape(c.map);
    check(ss.count == kGamePerks + 667 && cs.count == kGamePerks + 677, "the server holds 1,039 perks, the client 1,049");
    check(ss.cap == cs.cap && ss.cap == 4096, "both sides have the same room (4,096 slots): the client's extra perks do not make it run out first");
    const size_t mods_in = static_cast<size_t>(std::count_if(g_defs.begin(), g_defs.end(), [&](const Def& d) {
        return d.name.rfind("level-scaler", 0) == 0 && d.worlds.count(s.id) && d.worlds.count(c.id);
    }));
    check(mods_in == 600, "all 600 mod perks registered after the 67 placeholders: placeholders take no mod's room");
    std::string why;
    check(all_found(s, &why) && all_found(c, &why), "every entry is found on both sides: " + why);
    check(load_factor_holds(s) && load_factor_holds(c), "the load factor holds on both sides");

    const gjson st = clones_status()["perkRoom"];
    check(st["canGrow"] == true && !st.contains("why"), "the status says the list can grow");
    check(st["worlds"].size() == 2, "the status lists both worlds");
    for (const gjson& w : st["worlds"]) {
        const bool server = w["world"] == "server";
        check(w["slots"] == 4096 && w["room"] == 2048 && w["used"] == (server ? 1039 : 1049) && w["gameSlots"] == 1024 && w["grows"] == 1 &&
                  w["keptBytes"] == 1024 * 12 + 128,
              "the status of the " + w["world"].get<std::string>() + " world: " + w.dump());
    }

    // The client world stops (the host leaves to the menu): its map, its room record and its registrations go; the server's stay.
    const KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, c.id};
    on_client_world(&stop, nullptr);
    check(g_perk_maps.size() == 1 && g_perk_maps[0].world == s.id && g_perk_rooms.size() == 1 && g_perk_rooms[0].world == s.id,
          "a stopped client world's map and room record are forgotten");
    check(std::none_of(g_defs.begin(), g_defs.end(), [&](const Def& d) { return d.worlds.count(c.id); }) &&
              std::all_of(g_defs.begin(), g_defs.end(), [&](const Def& d) { return d.name.rfind("client-only", 0) == 0 || d.worlds.count(s.id); }),
          "its registrations go, the server's stay");
    // a new client world at the same address: a new registry, its own room from the game's 1,024 slots
    const World c2 = make_world(kClient);
    {
        const QuietPoint quiet(c2.id);
        for (Def& d : g_defs) ensure_perk(d, c2.id);
    }
    check(count_state("error") == 0 && shape(c2.map).count == kGamePerks + 677 && shape(c2.map).cap == 4096, "the next client world grows its own map");
    std::string why2;
    check(all_found(c2, &why2) && all_found(s, &why2), "and every entry is found in both: " + why2);
}

// A joined client (no server world in the process): its world's Pre is content's pre() for the client world.
void test_joined_client() {
    reset();
    g_hosted = false;
    const World c = make_world(kClient);
    for (int i = 0; i < 600; ++i) add_def("joined");
    for (Def& d : g_defs) ensure_perk(d, c.id);  // the content sync applies the server's list off the world's Pre
    check(count_state("error") == 0 && count_state("waiting") == 460, "a joined client never refuses for room: the rest wait for the Pre");
    {
        const QuietPoint quiet(c.id);
        for (Def& d : g_defs)
            if (d.state == "waiting") ensure_perk(d, c.id);
    }
    check(count_in(c.id) == 600 && shape(c.map).count == kGamePerks + 600, "and register at the client world's Pre");
    check(logged("the client world's perk list grew from 1024 to 2048 slots"), "the client's growth is logged with its world");
    check(!logged("now holds more perks than the game's own room") &&
              std::all_of(g_defs.begin(), g_defs.end(), [](const Def& d) { return d.room_note.empty(); }),
          "a client's own growth is no warning for its definitions");
}

// ---- 0.2.0-dev.33.4: the replaced table is freed, a waiting perk registers at the next Pre, a stale reason goes ---------------

// 600 perks past the room in one Pre of the world: the growth. Returns the table the map had before.
Shape grow_in_pre(const World& s, const char* tag, int perks = 600) {
    const Shape before = shape(s.map);
    for (int i = 0; i < perks; ++i) add_def(tag);
    const QuietPoint pre(s.id);
    for (Def& d : g_defs)
        if (!d.worlds.count(s.id)) ensure_perk(d, s.id);
    return before;
}
// Every byte of the n at `p` is what the made-up destroy leaves behind.
bool poisoned(uintptr_t p, size_t n) {
    const auto* b = reinterpret_cast<const uint8_t*>(p);
    return std::all_of(b, b + n, [](uint8_t x) { return x == 0xdd; });
}
uint64_t perk_room_field(uintptr_t world, uint64_t PerkRoom::*field) {
    for (const PerkRoom& r : g_perk_rooms)
        if (r.world == world) return r.*field;
    return ~0ull;
}

// The table a growth replaced is freed by the game's own destroy (an emulation) at a later Pre of the same world, never in
// the Pre of the growth, outside a Pre, in another world's Pre or in a nested one.
void test_free_old_table() {
    reset();
    const World s = make_world(kServer);
    const World other = make_world(kClient);
    g_defs.reserve(700);
    const uint64_t old_bytes = 1024 * 12 + 128;
    Shape before;
    {
        before = shape(s.map);
        for (int i = 0; i < 600; ++i) add_def("freed");
        const QuietPoint pre(s.id);
        for (Def& d : g_defs) ensure_perk(d, s.id);
        check(g_creates == 1 && g_perk_old.size() == 1 && g_perk_old_n.load() == 1 && g_destroys == 0,
              "the growth keeps a copy of the old header for the game's destroy and frees nothing yet");
        const PerkOld& p = g_perk_old[0];
        MapView c;
        const bool readable = map_view(reinterpret_cast<uintptr_t>(p.header.data()), &c);
        check(readable && c.cap == 1024 && c.bits == reinterpret_cast<uint64_t*>(before.bits) && c.keys == reinterpret_cast<uint32_t*>(before.keys) &&
                  c.values == reinterpret_cast<uint64_t*>(before.values) && p.world == s.id && p.bytes == old_bytes,
              "the copy is the old table's header: its arrays and its size");
        perk_old_free();
        check(g_destroys == 0, "the Pre of the growth itself does not free the table it replaced");
        check(tick_plan(4).free_old && !tick_plan(4).full, "the next Pre has a table to free (one load), not the full pass");
    }
    perk_old_free();
    check(g_destroys == 0, "outside any Pre nothing is freed");
    {
        const QuietPoint pre(other.id);
        perk_old_free();
        check(g_destroys == 0, "another world's Pre does not free it");
    }
    {
        const QuietPoint outer(other.id);
        const QuietPoint inner(s.id);
        perk_old_free();
        check(g_destroys == 0, "a Pre nested inside another one is not the world's own quiet point");
    }
    const Shape live = shape(s.map);
    {
        const QuietPoint pre(s.id);
        perk_old_free();
    }
    check(g_destroys == 1 && g_freed.size() == 1, "the world's next Pre frees it: one destroy");
    check(g_freed.size() == 1 && g_freed[0].bits == before.bits && g_freed[0].keys == before.keys && g_freed[0].values == before.values &&
              g_freed[0].cap == 1024 && g_freed[0].allocator == s.allocator,
          "the destroy is given the old arrays and the registry's allocator, nothing else");
    check(poisoned(before.keys, 1024 * 4) && poisoned(before.values, 1024 * 8) && poisoned(before.bits, 1024 / 8),
          "the old arrays are freed (the emulation poisons them)");
    check(same_shape(shape(s.map), live) && load_factor_holds(s), "the live map is not touched: the same arrays, the same count");
    std::string why;
    check(all_found(s, &why), "every game perk and all 600 clones are still found by the game's find: " + why);
    check(g_perk_old.empty() && g_perk_old_n.load() == 0 && !tick_plan(5).free_old, "nothing is left to free, and the Pre's check says so");
    check(perk_room_field(s.id, &PerkRoom::kept_bytes) == 0 && perk_room_field(s.id, &PerkRoom::freed_bytes) == old_bytes,
          "the room record: nothing kept, 12,416 bytes freed");
    check(logged("the server world's replaced perk table (12416 bytes) is freed by the game's own destroy") &&
              logged("(the old table, 12416 bytes, is freed by the game's own destroy at the world's next step)"),
          "kiln.log says that the table was kept for a step and then freed");
    const gjson st = clones_status()["perkRoom"];
    check(st["canFree"] == true && !st.contains("freeWhy") && st["worlds"].size() == 2, "the status says the tables are freed: " + st.dump());
    for (const gjson& w : st["worlds"])
        if (w["world"] == "server") check(w["keptBytes"] == 0 && w["freedBytes"] == old_bytes, "the server world's kept and freed bytes: " + w.dump());
    for (int i = 0; i < 3; ++i) {
        const QuietPoint pre(s.id);
        perk_old_free();
    }
    check(g_destroys == 1, "later Pres free nothing more");
}

// Four growths on the way to 16,384 slots: each replaced table is freed once, each by its own header's arrays.
void test_free_old_tables_in_order() {
    reset();
    const World s = make_world(kServer);
    g_defs.reserve(5100);
    {
        const QuietPoint pre(s.id);
        for (int i = 0; i < 5000; ++i) ensure_perk(add_def("many"), s.id);
    }
    check(g_perk_old.size() == 4 && g_destroys == 0, "four growths keep four old headers: nothing is freed in their own Pre");
    {
        const QuietPoint pre(s.id);
        perk_old_free();
    }
    uint64_t bytes = 0;
    for (const uint64_t cap : {1024u, 2048u, 4096u, 8192u}) bytes += cap * 12 + cap / 8;
    check(g_destroys == 4 && g_perk_old.empty() && perk_room_field(s.id, &PerkRoom::kept_bytes) == 0 &&
              perk_room_field(s.id, &PerkRoom::freed_bytes) == bytes,
          "the next Pre frees all four");
    bool tables = g_freed.size() == 4;
    for (size_t i = 0; tables && i < 4; ++i) tables = g_freed[i].cap == (1024u << i);
    check(tables, "each destroy got its own table, 1,024 to 8,192 slots");
    std::string why;
    check(all_found(s, &why) && load_factor_holds(s) && shape(s.map).cap == 16384, "the live 16,384-slot map is whole: " + why);
}

// Where the table is not freed: it stays allocated, as before, and the log says why.
void test_free_refused() {
    const uint64_t kept = 1024 * 12 + 128;
    auto only_kept = [&](const World& s) { return perk_room_field(s.id, &PerkRoom::kept_bytes) == kept && perk_room_field(s.id, &PerkRoom::freed_bytes) == 0; };
    {
        reset();
        g_free_feature = false;
        const World s = make_world(kServer);
        const Shape before = grow_in_pre(s, "nofeat");
        {
            const QuietPoint pre(s.id);
            perk_old_free();
        }
        std::string why;
        check(g_perk_old.empty() && g_destroys == 0 && only_kept(s) && all_found(s, &why), "without sigdb's gamedata.perk_map_free the old table is kept: " + why);
        check(!poisoned(before.keys, 1024 * 4) && !poisoned(before.values, 1024 * 8) && bits_set(before) == 512, "and is whole");
        check(logged("(the old table, 12416 bytes, stays allocated)"), "the growth line says it stays allocated");
        const gjson st = clones_status()["perkRoom"];
        check(st["canGrow"] == true && st["canFree"] == false && st.value("freeWhy", "").find("gamedata.perk_map_free") != std::string::npos,
              "the status says it cannot free and which name is missing: " + st.dump());
    }
    {
        reset();
        g_free_resolved = false;
        const World s = make_world(kServer);
        grow_in_pre(s, "nogate");
        const QuietPoint pre(s.id);
        perk_old_free();
        check(g_perk_old.empty() && g_destroys == 0 && only_kept(s), "without the resolved destroy the old table is kept");
    }
    {
        reset();
        const World s = make_world(kServer);
        const uintptr_t other = 0x1234;
        std::memcpy(s.reg + 0x90 + 0x20, &other, 8);  // the keys' allocator is not the registry's
        grow_in_pre(s, "alloc");
        check(g_perk_old.empty() && g_creates == 1, "a table whose allocators are not the registry's is grown but not scheduled for a free");
        const QuietPoint pre(s.id);
        perk_old_free();
        check(g_destroys == 0 && only_kept(s), "and is never freed");
    }
    {
        reset();
        g_destroy_fails = true;
        const World s = make_world(kServer);
        grow_in_pre(s, "fails");
        {
            const QuietPoint pre(s.id);
            perk_old_free();
        }
        check(g_destroys == 1 && g_perk_old.empty() && only_kept(s), "a destroy that fails is not tried again and the table is counted as kept");
        check(logged("the server world's replaced perk table (12416 bytes) stays allocated: the game's destroy failed"), "the log says why");
        std::string why;
        check(all_found(s, &why), "and the live map is whole: " + why);
    }
    {
        reset();
        const World s = make_world(kServer);
        const Shape before = grow_in_pre(s, "reads");
        const uintptr_t k = before.keys;
        std::memcpy(s.reg + 0x90 + 0x28, &k, 8);  // the registry's map points into the replaced table again
        {
            const QuietPoint pre(s.id);
            perk_old_free();
        }
        check(g_destroys == 0 && g_perk_old.empty() && only_kept(s), "a map that still reads the replaced table never has it freed");
        check(logged("stays allocated: the registry's map still reads the table"), "the log says why");
    }
}

// A world that stops takes its replaced tables with it: its allocator goes with the world, so Kiln frees nothing of it.
void test_free_dropped_with_world() {
    reset();
    const World s = make_world(kServer);
    const World c = make_world(kClient);
    grow_in_pre(s, "srv");
    for (int i = 0; i < 600; ++i) add_def("cli");
    {
        const QuietPoint pre(c.id);
        for (Def& d : g_defs)
            if (d.name.rfind("cli", 0) == 0) ensure_perk(d, c.id);
    }
    check(g_perk_old.size() == 2 && g_perk_old_n.load() == 2, "a growth in each world: two tables wait");
    const KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, c.id};
    on_client_world(&stop, nullptr);
    check(g_perk_old.size() == 1 && g_perk_old[0].world == s.id && g_perk_old_n.load() == 1, "the client world stopping drops its table, not the server's");
    {
        const QuietPoint pre(c.id);
        perk_old_free();
    }
    check(g_destroys == 0, "a new client world at the same address frees nothing of the old one");
    {
        const QuietPoint pre(s.id);
        perk_old_free();
    }
    check(g_destroys == 1 && g_freed[0].cap == 1024, "the server world's table is freed at its next Pre");
}

// A perk that waited for a quiet point is tried at the next Pre (one load tells the Pre there is one), not at the 25th step.
void test_waiting_retry() {
    reset();
    g_hosted = false;
    const World c = make_world(kClient);
    g_defs.reserve(3000);
    // what register_perk does after it built the resource: put the perk in the map, then it is registered
    static constexpr auto reg = [](Def& d, uintptr_t world) {
        if (ensure_perk(d, world)) d.state = "registered";
    };
    check(!tick_plan(4).retry && !tick_plan(4).full && !tick_plan(4).free_old, "a Pre with nothing waiting does nothing");
    check(tick_plan(3).full && tick_plan(28).full && !tick_plan(4).full, "the full pass stays on every 25th step");
    for (int i = 0; i < 600; ++i) add_def("joined");
    for (Def& d : g_defs) ensure_perk(d, c.id);  // the content sync applies the server's list between Pres
    check(count_state("waiting") == 460 && tick_plan(4).retry && !tick_plan(4).full, "460 wait, and the very next Pre knows (step 4, not the 25th)");
    {
        const QuietPoint pre(c.id);
        retry_waiting_perks(c.id, +reg);
    }
    check(count_in(c.id) == 600 && count_state("waiting") == 0 && count_state("error") == 0, "they register at that Pre");
    check(shape(c.map).count == kGamePerks + 600 && shape(c.map).cap == 2048, "with one growth");
    check(!tick_plan(5).retry, "and the next Pre has nothing to retry");
    // a perk that cannot register at the Pre it is tried in is not tried again by every Pre after it
    for (int i = 0; i < 2000; ++i) add_def("later");
    for (Def& d : g_defs)
        if (!d.worlds.count(c.id)) ensure_perk(d, c.id);
    check(count_state("waiting") > 0 && tick_plan(6).retry, "2,000 more wait");
    {
        const QuietPoint pre(0x7777);  // not their world's Pre (a world that changed): they cannot register
        retry_waiting_perks(c.id, +reg);
    }
    check(count_state("waiting") > 0 && !tick_plan(7).retry, "a perk that waits again waits for the full pass: every Pre does not retry it");
    {
        const QuietPoint pre(c.id);
        retry_waiting_perks(c.id, +reg);  // what the 25th step's full pass does for every waiting perk
    }
    check(count_state("waiting") == 0 && count_in(c.id) == 2600, "and the full pass in the world's Pre registers them");
    std::string why;
    check(all_found(c, &why) && load_factor_holds(c), "every perk is found: " + why);
}

// A perk that was refused and registers later has no reason left (the status showed an old reason next to "registered").
void test_stale_problem() {
    reset();
    g_defs.reserve(1500);
    g_feature = false;  // this game build cannot grow the list yet
    const World s = make_world(kServer);
    for (int i = 0; i < 150; ++i) add_def("stale");
    {
        const QuietPoint pre(s.id);
        for (Def& d : g_defs) ensure_perk(d, s.id);
    }
    Def& d = g_defs.back();
    check(d.state == "error" && !d.problem.empty() && count_state("error") == 10, "10 perks are refused with a reason");
    g_feature = true;
    g_perk_grow = -1, g_perk_grow_off.clear(), g_perk_grow_detail.clear(), g_perk_free = -1, g_perk_free_off.clear();  // a build that can (decided again)
    {
        const QuietPoint pre(s.id);
        for (Def& x : g_defs)
            if (!x.worlds.count(s.id)) ensure_perk(x, s.id);
    }
    check(d.worlds.count(s.id) == 1 && d.problem.empty(), "the perk registers later and its earlier reason is gone: " + d.problem);
    check(std::all_of(g_defs.begin(), g_defs.end(), [](const Def& x) { return x.problem.empty(); }), "no perk keeps the text of an earlier refusal");
    // a perk that waited and then registered
    Def& w = add_def("wait");
    for (int i = 0; i < 1100; ++i) add_def("wait");
    for (Def& x : g_defs)
        if (!x.worlds.count(s.id)) ensure_perk(x, s.id);
    check(g_defs.back().state == "waiting" && !g_defs.back().problem.empty(), "a perk outside a quiet point waits with its reason");
    {
        const QuietPoint pre(s.id);
        for (Def& x : g_defs)
            if (x.state == "waiting") ensure_perk(x, s.id);
    }
    check(g_defs.back().worlds.count(s.id) == 1 && g_defs.back().problem.empty() && w.problem.empty(), "and has none once it is registered");
}
}  // namespace

int main() {
    try {
        make_process();
        test_game_room();
        test_grow_600();
        test_grow_5000();
        test_cannot_grow();
        test_refusals();
        test_parity_and_status();
        test_joined_client();
        test_free_old_table();
        test_free_old_tables_in_order();
        test_free_refused();
        test_free_dropped_with_world();
        test_waiting_retry();
        test_stale_problem();
    } catch (const std::exception& e) {
        std::printf("FAIL threw: %s\n", e.what());
        ++failures;
    }
    std::printf("perkroom-test: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
