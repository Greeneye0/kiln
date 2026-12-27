// SPDX-License-Identifier: MIT
// gate: binder event (kiln.abilities: event:ImpactStarting through the Gate's event writer; the Impact VM's engine access is the binder's)
// kiln.abilities: the effect program list made bigger (program_grow.h). Every access of game memory is guarded, and no C++
// object with a destructor lives in a __try frame.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstring>

#include "engine.h"
#include "game_functions/gamedata.g.h"
#include "program_grow.h"
#include "services/kiln_caps.h"

namespace kab {
namespace gf = kiln::gate::functions;
namespace {

// The engine's HashMap<u32, T*> header, from the create and the destroy sigdb verifies on this map (the values are checked
// against its constants in program_grow_ready): +0x00 the allocator, then the bits, the slots, the arrays' three allocators,
// the arrays with their sizes, the limit and the count.
constexpr uintptr_t kBits = 0x08, kCap = 0x10, kAllocBits = 0x18, kAllocKeys = 0x20, kKeys = 0x28, kAllocValues = 0x38,  // kiln-game-value: sigdb @abilities/ProgramMapDestroy.body
                    kValues = 0x40, kLimit = 0x50, kCount = 0x54, kHeader = 0x58;  // kiln-game-value: sigdb @abilities/ProgramMapDestroy.body
static_assert(sizeof(ReplacedPrograms::header) == kHeader);
int64_t g_map = 0;  // abilities/progreg.map: the map's place in the ImpactRegistry

bool call_create(uintptr_t header, uintptr_t allocator, uint64_t count) {
    const auto r = gf::gamedata::perkMapCreate::call(E.owner, reinterpret_cast<void*>(header), reinterpret_cast<void*>(allocator), count, 1);
    return r.ok() && r.value != 0;
}
bool call_destroy(uintptr_t header) { return gf::gamedata::perkMapDestroy::call(E.owner, reinterpret_cast<void*>(header)).ok(); }

struct Table {
    uint64_t* bits;
    uint32_t* keys;
    uint64_t* values;
    uint64_t cap, keys_bytes, values_bytes;
    uint32_t count, limit;
    uintptr_t allocator, a_bits, a_keys, a_values;
};
bool table_at(uintptr_t at, Table* t) {
    uint8_t h[kHeader];
    if (!read_bytes(reinterpret_cast<const void*>(at), h, sizeof h)) return false;
    const auto get = [&](uintptr_t o, auto* v) { std::memcpy(v, h + o, sizeof *v); };
    get(0, &t->allocator), get(kBits, &t->bits), get(kCap, &t->cap), get(kAllocBits, &t->a_bits), get(kAllocKeys, &t->a_keys);
    get(kKeys, &t->keys), get(kAllocValues, &t->a_values), get(kValues, &t->values), get(kLimit, &t->limit), get(kCount, &t->count);
    get(kKeys + sizeof(t->keys), &t->keys_bytes), get(kValues + sizeof(t->values), &t->values_bytes);
    return t->cap && !(t->cap & (t->cap - 1)) && t->cap <= kProgramMapMaxSlots && t->bits && t->keys && t->values && t->count <= t->cap;
}
bool game_table(const Table& t, uintptr_t a) {
    return a && t.allocator == a && t.a_bits == a && t.a_keys == a && t.a_values == a && t.limit == t.cap / 2 &&
           t.keys_bytes == t.cap * sizeof(*t.keys) && t.values_bytes == t.cap * sizeof(*t.values);
}

// Every program of `old` into the empty `n` by the game's probe (id & (slots - 1), then the next slot while it is taken).
bool copy_all(const Table& old, const Table& n, uint32_t* copied) {
    __try {
        uint32_t c = 0;
        for (uint64_t i = 0; i < old.cap; ++i) {
            if (!((old.bits[i >> 6] >> (i & 63)) & 1)) continue;
            const uint32_t key = old.keys[i];
            uint64_t j = key & (n.cap - 1), probes = 0;
            for (; (n.bits[j >> 6] >> (j & 63)) & 1; j = j + 1 < n.cap ? j + 1 : 0)
                if (++probes >= n.cap) return false;
            n.values[j] = old.values[i];
            n.keys[j] = key;
            n.bits[j >> 6] |= 1ull << (j & 63);
            ++c;
        }
        *copied = c;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// Every program of `old` is found in `n` as getProgram looks for it (it stops at the first free slot).
bool finds_all(const Table& old, const Table& n) {
    __try {
        for (uint64_t i = 0; i < old.cap; ++i) {
            if (!((old.bits[i >> 6] >> (i & 63)) & 1)) continue;
            const uint32_t key = old.keys[i];
            bool found = false;
            uint64_t j = key & (n.cap - 1);
            for (uint64_t probes = 0; probes < n.cap && ((n.bits[j >> 6] >> (j & 63)) & 1); ++probes, j = j + 1 < n.cap ? j + 1 : 0)
                if (n.keys[j] == key) {
                    found = n.values[j] == old.values[i];
                    break;
                }
            if (!found) return false;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// The header can cross a page boundary. Check both ends before allocating or clearing the live count.
// No other thread may change the registry during this Pre.
bool writable_header(uintptr_t map) {
    __try {
        auto* first = reinterpret_cast<volatile uint64_t*>(map);
        auto* last = reinterpret_cast<volatile uint32_t*>(map + kCount);
        *first = *first;
        *last = *last;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The new header into the registry, the count 0 first (getProgram then finds nothing) and last; the slots after the arrays, so
// a stray reader never indexes the small arrays with the big mask. The quiet point is what keeps readers out.
bool swap_in(uintptr_t map, const uint8_t* header, uint32_t count) {
    __try {
        auto* live = reinterpret_cast<volatile uint32_t*>(map + kCount);
        *live = 0;
        std::atomic_thread_fence(std::memory_order_seq_cst);
        for (uintptr_t o = 0; o < kLimit; o += 8)
            if (o != kCap) {
                uint64_t v = 0;
                std::memcpy(&v, header + o, 8);
                *reinterpret_cast<volatile uint64_t*>(map + o) = v;
            }
        std::atomic_thread_fence(std::memory_order_seq_cst);
        uint64_t cap = 0;
        uint32_t limit = 0;
        std::memcpy(&cap, header + kCap, 8);
        std::memcpy(&limit, header + kLimit, 4);
        *reinterpret_cast<volatile uint64_t*>(map + kCap) = cap;
        *reinterpret_cast<volatile uint32_t*>(map + kLimit) = limit;
        std::atomic_thread_fence(std::memory_order_seq_cst);
        *live = count;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

}  // namespace

bool (*program_map_create)(uintptr_t header, uintptr_t allocator, uint64_t count) = &call_create;
bool (*program_map_destroy)(uintptr_t header) = &call_destroy;

bool program_grow_ready(const KilnApi* api, std::string* why, std::string* detail, uint32_t* reason) {
    g_map = 0;
    KilnBuildInfo build{};
    build.size = sizeof build;
    if (!api->build_info || api->build_info(&build) != KILN_OK || !build.verified || !build.hooks_enabled) {
        *reason = KILN_CAP_REASON_POLICY;
        *why = "making the list longer needs a verified game build with hooks enabled";
        return false;
    }
    *reason = KILN_CAP_REASON_SYMBOL_MISSING;
    const auto feature = [&](const char* n) { return api->feature(KilnStr{n, std::strlen(n)}); };
    const auto constant = [&](const char* n) {
        int64_t v = -1;
        return api->constant(KilnStr{n, std::strlen(n)}, &v) == KILN_OK ? v : -1;
    };
    if (!feature("abilities.programs") || !feature("abilities.program_map_layout") || !feature("gamedata.perk_map_layout") ||
        !feature("gamedata.perk_map_free") || !gf::gamedata::perkMapCreate::is_resolved() || !gf::gamedata::perkMapDestroy::is_resolved()) {
        *why = "Kiln has not checked yet how this game build keeps it";
        *detail = "sigdb feature abilities.program_map_layout, gamedata.perk_map_layout or gamedata.perk_map_free, or a game function of theirs not resolved";
        return false;
    }
    const int64_t map = constant("abilities/progreg.map");
    if (map <= 0 || map % 8 || constant("gamedata/perkmap.bits") != int64_t{kBits} || constant("gamedata/perkmap.keys") != int64_t{kKeys} ||
        constant("gamedata/perkmap.values") != int64_t{kValues} || constant("gamedata/perkmap.limit") != int64_t{kLimit} ||
        E.prog_bits != map + int64_t{kBits} || E.prog_cap != map + int64_t{kCap} || E.prog_keys != map + int64_t{kKeys} ||
        E.prog_values != map + int64_t{kValues} || E.prog_count != map + int64_t{kCount}) {
        *why = "this game build keeps it differently from what Kiln knows";
        *detail = "abilities/progreg.map, abilities/programs.* and gamedata/perkmap.* disagree on the map's header";
        return false;
    }
    g_map = map;
    *reason = KILN_CAP_REASON_NONE;
    return true;
}

bool program_grow(uintptr_t registry, uint64_t need, ReplacedPrograms* old, ProgramGrowth* grown, std::string* why) {
    const uintptr_t map = registry + static_cast<uintptr_t>(g_map);
    const auto refuse = [&](const char* text) { return *why = text, false; };
    uintptr_t allocator = 0;
    Table t{};
    if (!registry || g_map <= 0 || !read_bytes(reinterpret_cast<const void*>(registry), &allocator, 8) || !table_at(map, &t))
        return refuse("it can't be read");
    if (!game_table(t, allocator)) return refuse("it is not as the game makes it (another mod loader?)");
    const uint64_t want = std::max<uint64_t>(uint64_t{t.count} + need, t.cap);  // the game's load: half the slots
    uint64_t limit = 16;
    while (limit < want) limit <<= 1;
    if (limit * 2 > kProgramMapMaxSlots) return refuse("it is at the most Kiln makes of it");
    ReplacedPrograms was;  // the old header, whole, before anything is written
    was.reg = registry, was.bytes = t.cap * 12 + t.cap / 8;
    if (!read_bytes(reinterpret_cast<const void*>(map), was.header, kHeader)) return refuse("it can't be read");
    if (!writable_header(map)) return refuse("its header cannot be written");
    alignas(8) uint64_t fresh[kHeader / 8] = {};
    const uintptr_t header = reinterpret_cast<uintptr_t>(fresh);
    if (!program_map_create(header, allocator, limit)) return refuse("the game could not allocate a longer one");
    Table n{};
    uint32_t copied = 0;
    if (!table_at(header, &n) || n.cap != limit * 2 || n.count != 0 || n.limit != limit || !game_table(n, allocator) ||
        !copy_all(t, n, &copied) || copied != t.count || !finds_all(t, n)) {
        program_map_destroy(header);  // never seen by the game
        return refuse("the longer copy did not check out");
    }
    if (!swap_in(map, reinterpret_cast<const uint8_t*>(fresh), copied)) return refuse("writing the longer one faulted");
    *old = was;
    *grown = {t.cap, n.cap, copied};
    return true;
}

bool program_free_replaced(ReplacedPrograms& old, std::string* why) {
    const auto refuse = [&](const char* text) { return *why = text, false; };
    uintptr_t allocator = 0;
    Table live{}, was{};
    if (!read_bytes(reinterpret_cast<const void*>(old.reg), &allocator, 8) || !table_at(old.reg + static_cast<uintptr_t>(g_map), &live) ||
        !table_at(reinterpret_cast<uintptr_t>(old.header), &was))
        return refuse("a list can't be read");
    if (live.bits == was.bits || live.keys == was.keys || live.values == was.values || live.cap <= was.cap)
        return refuse("the registry still reads it");
    if (!game_table(was, allocator) || !game_table(live, allocator)) return refuse("a list no longer matches the registry");
    return program_map_destroy(reinterpret_cast<uintptr_t>(old.header)) || refuse("the game's destroy failed");
}

}  // namespace kab
