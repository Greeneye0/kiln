// SPDX-License-Identifier: MIT
// The effect program list made longer (program_grow.cpp) on the host: an ImpactRegistry with the game's memory layout, a create
// and a destroy that do what the game's do (docs/re/gamedata.md "Perk room"), and engine.cpp's own insert and getProgram's
// find on the result. No game here.
#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <setjmp.h>
#include <signal.h>
#include <sys/mman.h>
#include <unistd.h>
#include <set>
#include <string>
#include <vector>

#include "../engine.h"
#include "game_functions/abilities.g.h"
#include "game_functions/combat.g.h"
#include "game_functions/gamedata.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
// Stand in for Windows SEH when exercising the real writes to a read-only page below.
// Only these leaf blocks run with a signal handler installed. They have no objects to unwind.
static sigjmp_buf fault;
#undef __try
#define __try if (sigsetjmp(fault, 1) == 0)
#define __except(x) else
#include "../engine.cpp"
#include "../program_grow.cpp"
using namespace kab;

static int g_failed = 0, g_passed = 0;
#define CHECK(c)                                                     \
    do {                                                             \
        if (c) ++g_passed;                                           \
        else {                                                       \
            ++g_failed;                                              \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
        }                                                            \
    } while (0)

struct Map {  // the engine's HashMap<u32, T*> header
    uintptr_t allocator;
    uint64_t* bits;
    uint64_t cap;
    uintptr_t a_bits, a_keys;
    uint32_t* keys;
    uint64_t keys_bytes;
    uintptr_t a_values;
    uint64_t* values;
    uint64_t values_bytes;
    uint32_t limit, count;
};
static_assert(sizeof(Map) == 0x58);
struct Registry {
    uintptr_t allocator;
    uint8_t other[0x60];
    Map map;
    uint8_t rest[0x30];
};
static_assert(offsetof(Registry, map) == 0x68);

constexpr uintptr_t kAllocator = 0xa110c;
std::set<void*> g_live;  // what the "game's allocator" gave out
int g_creates = 0, g_destroys = 0;
enum { kFine, kNoMemory, kWrongSize, kNotEmpty, kShortValues } g_create = kFine;
bool game_destroy(uintptr_t at) {
    ++g_destroys;
    auto* m = reinterpret_cast<Map*>(at);
    for (void* p : {static_cast<void*>(m->bits), static_cast<void*>(m->keys), static_cast<void*>(m->values)})
        if (p) {
            CHECK(g_live.erase(p) == 1);  // freed once, and only what the allocator gave out
            std::free(p);
        }
    *m = {};
    return true;
}
bool game_create(uintptr_t at, uintptr_t allocator, uint64_t count) {
    ++g_creates;
    if (g_create == kNoMemory) return false;
    auto* m = reinterpret_cast<Map*>(at);
    uint64_t n = 16;
    while (n < count) n *= 2;
    if (g_create == kWrongSize) n *= 2;
    m->cap = n * 2;
    m->bits = static_cast<uint64_t*>(std::calloc((m->cap + 63) / 64, 8));
    m->keys = static_cast<uint32_t*>(std::malloc(m->cap * 4));
    m->values = static_cast<uint64_t*>(std::malloc(m->cap * 8));
    if (g_create == kNotEmpty) m->bits[0] = 1, m->count = 1;
    for (void* p : {static_cast<void*>(m->bits), static_cast<void*>(m->keys), static_cast<void*>(m->values)}) g_live.insert(p);
    m->allocator = m->a_bits = m->a_keys = m->a_values = allocator;
    m->keys_bytes = m->cap * 4, m->values_bytes = m->cap * 8, m->limit = static_cast<uint32_t>(n);
    if (g_create == kShortValues) m->values_bytes -= 8;
    return true;
}
const void* find(const Registry& r, uint32_t id) {  // getProgram (server 0x9a4ed0 on 27410843), step for step
    const Map& m = r.map;
    if (!m.count) return nullptr;
    for (uint64_t i = id & (m.cap - 1); (m.bits[i >> 6] >> (i & 63)) & 1; i = i + 1 < m.cap ? i + 1 : 0)
        if (m.keys[i] == id) return reinterpret_cast<const void*>(m.values[i]);
    return nullptr;
}
const void* blob_of(uint32_t id) { return reinterpret_cast<const void*>(0x100000ull + id * 16ull); }
uint32_t id_of(uint32_t i) { return i % 7 == 0 ? 2047u + 2048u * i : i * 0x9e3779b1u | 1u; }  // some collide at the table's end

// ---- the sigdb Kiln asks ----
bool g_verified = true;
KilnResult KILN_CALL build_info(KilnBuildInfo* build) {
    build->hooks_enabled = 1;
    build->verified = g_verified;
    return KILN_OK;
}
std::set<std::string> g_missing;
std::map<std::string, int64_t> g_constants;
bool KILN_CALL feature(KilnStr n) { return !g_missing.count(std::string(n.ptr, n.len)); }
KilnResult KILN_CALL constant(KilnStr n, int64_t* v) {
    const auto it = g_constants.find(std::string(n.ptr, n.len));
    if (it == g_constants.end()) return KILN_ERR_NOT_FOUND;
    *v = it->second;
    return KILN_OK;
}

struct World {
    Registry r{};
    std::map<uint32_t, const void*> want;
    explicit World(uint32_t game) {
        r.allocator = kAllocator;
        game_create(reinterpret_cast<uintptr_t>(&r.map), kAllocator, game);
        for (uint32_t i = 0; i < game; ++i) CHECK(put(i));
        g_creates = 0;
    }
    ~World() { game_destroy(reinterpret_cast<uintptr_t>(&r.map)); }
    uintptr_t reg() { return reinterpret_cast<uintptr_t>(&r); }
    bool put(uint32_t i) {
        bool existed = false;
        if (!program_map_insert(reg(), id_of(i), blob_of(id_of(i)), &existed) || existed) return false;
        want[id_of(i)] = blob_of(id_of(i));
        return true;
    }
    bool whole() {
        if (r.map.count != want.size() || find(r, 0x12345678) != nullptr) return false;
        for (const auto& [id, b] : want)
            if (find(r, id) != b) return false;
        return true;
    }
};

int main() {
    program_map_create = &game_create, program_map_destroy = &game_destroy;
    KilnApi api{};
    api.feature = &feature, api.constant = &constant, api.build_info = &build_info;
    g_constants = {{"abilities/progreg.map", 0x68}, {"gamedata/perkmap.bits", 8}, {"gamedata/perkmap.keys", 0x28}, {"gamedata/perkmap.values", 0x40}, {"gamedata/perkmap.limit", 0x50}};
    std::string why, detail;
    uint32_t reason = 0;
    // on the host the two game functions are never resolved: the build check says no and names what is missing
    CHECK(!program_grow_ready(&api, &why, &detail, &reason) && !why.empty() && detail.find("abilities.program_map_layout") != std::string::npos);
    ReplacedPrograms old;
    ProgramGrowth g;
    {
        World w(572);
        CHECK(!program_grow(w.reg(), 1, &old, &g, &why) && g_creates == 0 && w.whole());  // no checked place: hands off
    }
    // Matching addresses alone do not verify the build, even if the player allowed hooks on it.
    KilnGateFunctionsApi functions{};
    functions.header.size = sizeof functions;
    functions.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    gf::bind(&functions);
    CHECK(program_grow_ready(&api, &why, &detail, &reason));
    g_verified = false;
    CHECK(!program_grow_ready(&api, &why, &detail, &reason) && reason == KILN_CAP_REASON_POLICY && why.find("verified") != std::string::npos);
    g_verified = true;
    g_missing.insert("abilities.program_map_layout");
    CHECK(!program_grow_ready(&api, &why, &detail, &reason) && reason == KILN_CAP_REASON_SYMBOL_MISSING);
    g_missing.clear();
    CHECK(program_grow_ready(&api, &why, &detail, &reason));
    gf::bind(nullptr);

    // the report: 572 of the game's, 1,911 of mods; the game's table takes 2,047
    {
        World w(572);
        CHECK(w.r.map.cap == 2048 && w.r.map.limit == 1024);
        uint32_t i = 572;
        while (w.put(i)) ++i;
        CHECK(i == 2047 && w.whole());
        const Map was = w.r.map;
        CHECK(program_grow(w.reg(), 436, &old, &g, &why));
        CHECK(g.from == 2048 && g.to == 8192 && g.programs == 2047 && g_creates == 1);
        CHECK(w.r.map.cap == 8192 && w.r.map.limit == 4096 && w.r.map.allocator == kAllocator && w.r.map.a_values == kAllocator &&
              w.r.map.keys_bytes == 8192 * 4 && w.r.map.values_bytes == 8192 * 8 && w.whole());
        // the old table is whole until it is freed (a reader that kept its pointers)
        CHECK(g_live.count(was.bits) && g_live.count(was.keys) && g_live.count(was.values) && old.bytes == 2048 * 12 + 256);
        for (uint32_t n = 0; n < 436; ++n) CHECK(w.put(i++));
        CHECK(w.whole() && w.r.map.count == 2483);
        CHECK(program_free_replaced(old, &why) && !g_live.count(was.bits) && !g_live.count(was.keys) && !g_live.count(was.values));
        CHECK(w.whole());
        // a second growth: 16,384 programs and more
        CHECK(program_grow(w.reg(), 14000, &old, &g, &why) && g.to == 65536 && w.whole());
        while (w.r.map.count < 16484) CHECK(w.put(i++));
        CHECK(w.whole() && program_free_replaced(old, &why));
        // a table the registry still reads is never freed
        ReplacedPrograms live;
        live.reg = w.reg(), std::memcpy(live.header, &w.r.map, sizeof live.header);
        const int destroys = g_destroys;
        CHECK(!program_free_replaced(live, &why) && why.find("still reads") != std::string::npos && g_destroys == destroys);
    }
    CHECK(g_live.empty());  // the world's end frees the grown table as its own

    // whatever is not as the game makes it, or fails, leaves the game's table untouched
    const auto refused = [&](const char* what, const char* says, auto&& change, auto&& undo) {
        World w(572);
        change(w);
        const Map was = w.r.map;
        const size_t live = g_live.size();
        why.clear();
        const bool grew = program_grow(w.reg(), 2000, &old, &g, &why);
        CHECK(!grew);
        if (grew) {
            program_free_replaced(old, &why);
            undo(w);
            return;
        }
        if (why.find(says) == std::string::npos) std::printf("%s: %s\n", what, why.c_str());
        CHECK(why.find(says) != std::string::npos && std::memcmp(&was, &w.r.map, sizeof was) == 0 && g_live.size() == live);
        undo(w);
        CHECK(w.whole());
    };
    const auto nothing = [](World&) {};
    refused("short keys", "another mod loader", [](World& w) { w.r.map.keys_bytes -= 4; }, [](World& w) { w.r.map.keys_bytes += 4; });
    refused("short values", "did not check out", [](World&) { g_create = kShortValues; }, [](World&) { g_create = kFine; });
    refused("another allocator", "another mod loader", [](World& w) { w.r.map.a_keys = 1; }, [](World& w) { w.r.map.a_keys = kAllocator; });
    refused("another limit", "another mod loader", [](World& w) { w.r.map.limit = 2000; }, [](World& w) { w.r.map.limit = 1024; });
    refused("another registry", "another mod loader", [](World& w) { w.r.allocator = 7; }, [](World& w) { w.r.allocator = kAllocator; });
    refused("no memory", "could not allocate", [](World&) { g_create = kNoMemory; }, [](World&) { g_create = kFine; });
    refused("wrong size", "did not check out", [](World&) { g_create = kWrongSize; }, [](World&) { g_create = kFine; });
    refused("not empty", "did not check out", [](World&) { g_create = kNotEmpty; }, [](World&) { g_create = kFine; });
    {
        World w(572);
        CHECK(!program_grow(w.reg(), uint64_t{1} << 23, &old, &g, &why) && why.find("the most Kiln makes") != std::string::npos && w.whole());
        nothing(w);
    }
    CHECK(g_live.empty());
    // A foreign count must not wrap on insertion and hide the whole table.
    {
        World w(572);
        w.r.map.count = UINT32_MAX;
        CHECK(!w.put(713) && w.r.map.count == UINT32_MAX);
        w.r.map.count = 572;
    }
    // A foreign header can span two pages. If the first is read-only, a failed swap must not zero the count
    // on the writable second page. If the count itself is read-only, never publish a pointer the caller will free.
    {
        const size_t page = sysconf(_SC_PAGESIZE);
        auto* mem = static_cast<uint8_t*>(mmap(nullptr, 2 * page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0));
        if (mem == MAP_FAILED) return 1;
        World w(572);
        auto* split = reinterpret_cast<Registry*>(mem + page - offsetof(Registry, map) - 16);
        auto* locked = reinterpret_cast<Registry*>(mem);
        *split = *locked = w.r;
        if (mprotect(mem, page, PROT_READ) != 0) return 1;
        struct sigaction handler{}, saved{};
        handler.sa_handler = [](int) { siglongjmp(fault, 1); };
        sigemptyset(&handler.sa_mask);
        if (sigaction(SIGSEGV, &handler, &saved) != 0) return 1;
        const size_t live = g_live.size();
        CHECK(!program_grow(reinterpret_cast<uintptr_t>(split), 2000, &old, &g, &why));
        CHECK(split->map.count == w.r.map.count);
        CHECK(std::memcmp(&split->map, &w.r.map, sizeof(Map)) == 0 && g_live.size() == live);
        bool existed = false;
        const uint32_t key = id_of(713);
        CHECK(!program_map_insert(reinterpret_cast<uintptr_t>(locked), key, blob_of(key), &existed));
        CHECK(!find(*locked, key) && w.whole());
        if (sigaction(SIGSEGV, &saved, nullptr) != 0) return 1;
        munmap(mem, 2 * page);
    }
    CHECK(g_live.empty());
    std::printf("program_grow_test: %d passed, %d failed\n", g_passed, g_failed);
    return g_failed ? 1 : 0;
}
