// SPDX-License-Identifier: MIT
// Host unit test (ASan/UBSan + TSan) for the template room (gamedata_template_room.h, 0.2.0-dev.33.29): the real Manager over a
// made-up world that keeps the game's layout and code path (read in server 27410843 and client 27410447,
// docs/re/gamedata.md "Templates"): the storage constructor, the GUID map's slot finder that cannot grow, RegisterTemplateInfo,
// the table's SetCapacity with the allocator that is not there, DestroyTemplateStorage and the savegame's number-to-GUID read.
// A game fault (reading address 0, freeing through the null allocator) throws here. Covers: the threshold, the switch and
// 16,384 templates, a full table with and without the guard, a re-registration into a full table, every write of the switch
// failing, tables and maps that are not as the game made them, the setting off, no memory, teardown with and without the
// put-back, a put-back that cannot be written, two worlds at once, a reused block, and two threads building worlds.
#define __except(x) catch (...)
#include "../gamedata_template_room.h"

#include <atomic>
#include <cstdio>
#include <cstring>
#include <functional>
#include <memory>
#include <mutex>
#include <utility>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

namespace {

namespace tr = kc::gd::template_room;
using kc::gd::span_arena::MemoryOps;
using kc::gd::span_arena::SlabAllocator;

int g_failed = 0;
#define check(cond, what)                                                        \
    do {                                                                         \
        if (!(cond)) ++g_failed, std::printf("FAILED %s:%d: %s\n", __FILE__, __LINE__, what); \
    } while (0)

// The values sigdb gives on every supported build (the study's appendix C).
constexpr int64_t kInlineCap = 13000, kRecord = 0xa8, kTmplArray = 0x280, kMapAt = 0x745810;
constexpr uint64_t kSlots = 32768;

tr::Layout layout() {
    tr::Layout l;
    l.tmpl_array = kTmplArray, l.map = kMapAt, l.count = 8, l.cap = 16, l.grow = 24, l.alloc = 32, l.inline_buf = 40;
    l.slots = 0x10, l.limit = 0x50, l.map_count = 0x54, l.slots_abs = kMapAt + 0x10, l.count_abs = kMapAt + 0x54;
    l.inline_cap = kInlineCap, l.record = kRecord;
    return l;
}

struct GameFault : std::runtime_error {
    using std::runtime_error::runtime_error;
};

tr::Guid guid(uint32_t n) {
    tr::Guid g{};
    const uint32_t h = n * 2654435761u;  // spread over the slots as random GUIDs are
    std::memcpy(g.data(), &h, 4);
    std::memcpy(g.data() + 4, &n, 4);
    return g;
}

// ---- the made-up game ------------------------------------------------------------------------------------------------------
struct World {
    struct Table {
        uint8_t* data;
        uint64_t count, cap;
        uintptr_t grow;
        uint64_t alloc;
    };
    struct Map {
        uint64_t alloc;
        uint64_t* bits;
        uint64_t slots;
        uint8_t pad0[0x10];
        tr::Guid* keys;  // +0x28
        uint8_t pad1[0x10];
        uint8_t** values;  // +0x40
        uint8_t pad2[0x8];
        uint32_t limit, count;  // +0x50, +0x54
    };
    static_assert(offsetof(Map, slots) == 0x10 && offsetof(Map, keys) == 0x28 && offsetof(Map, values) == 0x40);
    static_assert(offsetof(Map, limit) == 0x50 && offsetof(Map, count) == 0x54 && offsetof(Table, alloc) == 0x20);

    std::vector<uint64_t> raw;  // the storage, 8-byte aligned
    std::vector<uint64_t> bits;
    std::vector<tr::Guid> keys;
    std::vector<uint8_t*> values;

    World() : raw((kMapAt + sizeof(Map)) / 8 + 1), bits(kSlots / 64), keys(kSlots), values(kSlots) { create(); }

    uintptr_t storage() { return reinterpret_cast<uintptr_t>(raw.data()); }
    uintptr_t table_at() { return storage() + kTmplArray; }
    Table* table() { return reinterpret_cast<Table*>(table_at()); }
    Map* map() { return reinterpret_cast<Map*>(storage() + kMapAt); }
    uint8_t* inline_block() { return reinterpret_cast<uint8_t*>(table_at() + 40); }

    // The storage constructor and world create: the table over its inline block, the map with 13,000 as its limit and no
    // allocator (halfLimit 0: it cannot grow).
    void create() {
        std::fill(raw.begin(), raw.end(), 0);
        std::fill(bits.begin(), bits.end(), 0);
        *table() = {inline_block(), 0, kInlineCap, 0x140060b020ull, 0};
        Map* m = map();
        m->bits = bits.data(), m->slots = kSlots, m->keys = keys.data(), m->values = values.data();
        m->limit = kInlineCap, m->count = 0, m->alloc = 0;
    }

    // The GUID map's slot finder: the existing slot, or a free one while count < limit; else grow, which fails without an
    // allocator: the slot count, "no place".
    uint64_t slot_of(const tr::Guid& g) {
        Map* m = map();
        uint32_t h;
        std::memcpy(&h, g.data(), 4);
        uint64_t i = h & (m->slots - 1);
        while ((m->bits[i >> 6] >> (i & 63)) & 1) {
            if (m->keys[i] == g) return i;
            i = (i + 1) & (m->slots - 1);
        }
        return m->count < m->limit ? i : m->slots;
    }

    // SetCapacity(table, n), as the game's: the inline fast path, else move and free through the allocator that is not there.
    bool set_capacity(uint64_t n) {
        Table* t = table();
        const uint64_t old = t->cap;
        if (n == old) return true;
        const uint64_t bound = old && !(t->alloc & 1) ? old : uint64_t{kInlineCap};
        if (old <= uint64_t{kInlineCap} && n <= bound) {
            t->count = std::min(t->count, n), t->cap = n, t->data = n ? inline_block() : nullptr;
            return true;
        }
        if (n) return false;  // needs an allocator to grow: none
        if (t->data && old > uint64_t{kInlineCap}) throw GameFault("freed the table through a null allocator");
        t->data = nullptr, t->count = 0, t->cap = 0;
        return true;
    }

    // RegisterTemplateInfo(holder, data, &guid, false): the entry, or the existing one.
    uint8_t* register_template(const tr::Guid& g) {
        const uint64_t s = slot_of(g);
        Map* m = map();
        if (s >= m->slots) throw GameFault("read address 0: the GUID map has no place");
        if ((m->bits[s >> 6] >> (s & 63)) & 1) return m->values[s];
        m->bits[s >> 6] |= 1ull << (s & 63);
        ++m->count;
        m->keys[s] = g;
        Table* t = table();
        if (t->count + 1 > t->cap && !set_capacity(t->count + 1)) {
            m->values[s] = nullptr;
            throw GameFault("read address 0: the table cannot grow");
        }
        uint8_t* e = t->data + t->count * kRecord;
        std::memset(e, 0, kRecord);
        std::memcpy(e, g.data(), 16);
        const uint16_t number = static_cast<uint16_t>(t->count + 1);
        std::memcpy(e + 0x98, &number, 2);
        ++t->count;
        m->values[s] = e;
        return e;
    }

    // The savegame's reader: number (index + 1) -> GUID through the live data pointer.
    tr::Guid guid_of_number(uint16_t n) {
        tr::Guid g{};
        std::memcpy(g.data(), table()->data + static_cast<size_t>(n - 1) * kRecord, 16);
        return g;
    }

    // DestroyTemplateStorage(table): the map first, then SetCapacity(table, 0), then grow and allocator zeroed.
    void destroy() {
        map()->count = 0;
        std::fill(bits.begin(), bits.end(), 0);
        set_capacity(0);
        table()->grow = 0, table()->alloc = 0;
    }
};

// ---- the two hooks, as gamedata_template_room.cpp answers them --------------------------------------------------------------
struct Rig {
    struct Fail {
        uintptr_t at = 0;     // a write to this address fails ..
        int skip = 0;         // .. after this many that succeed
        bool lands = false;   // .. but its word lands all the same
        int times = 1 << 30;  // how often
    } fail;
    size_t writes = 0, allocs = 0;
    bool no_memory = false;
    std::vector<void*> blocks;
    std::unique_ptr<tr::Manager> m;

    static bool read(uintptr_t at, void* out, size_t n, void*) {
        std::memcpy(out, reinterpret_cast<const void*>(at), n);
        return true;
    }
    static bool write(uintptr_t at, const void* src, size_t n, void* user) {
        Rig& r = *static_cast<Rig*>(user);
        if (n != 8 || at % 8) return false;
        if (at == r.fail.at && r.fail.skip-- <= 0 && r.fail.times > 0) {
            --r.fail.times;
            if (r.fail.lands) std::memcpy(reinterpret_cast<void*>(at), src, n);
            return false;
        }
        ++r.writes;
        std::memcpy(reinterpret_cast<void*>(at), src, n);
        return true;
    }
    static void* alloc(size_t bytes, size_t, void* user) {
        Rig& r = *static_cast<Rig*>(user);
        if (r.no_memory) return nullptr;
        ++r.allocs;
        void* p = std::malloc(bytes);
        std::memset(p, 0xcc, bytes);  // the manager zeroes it
        r.blocks.push_back(p);
        return p;
    }
    static void no_free(void*, size_t, size_t, void*) {}

    explicit Rig(const tr::Layout& l = layout()) {
        m = std::make_unique<tr::Manager>(l, MemoryOps{&read, &write, this}, SlabAllocator{&alloc, &no_free, this});
    }
    ~Rig() {
        for (void* p : blocks) std::free(p);
    }

    // The hook before RegisterTemplateInfo. nullptr: the template was left out.
    uint8_t* add(World& w, const tr::Guid& g, uint64_t need, const std::string& off = {}, tr::Outcome* seen = nullptr) {
        if (w.table()->count == 0) {
            const tr::Outcome o = m->first_template(w.storage(), need, off);
            if (seen) *seen = o;
        }
        if (w.table()->count >= w.table()->cap && m->full_for(w.storage(), g)) return nullptr;
        return w.register_template(g);
    }
    // The wrapper around DestroyTemplateStorage.
    void destroy(World& w) {
        if (m->before_destroy(w.table_at())) w.destroy();
    }
};

// Fills `w` with templates 1..n; returns how many were left out.
size_t fill(Rig& r, World& w, uint32_t n, uint64_t need, const std::string& off = {}) {
    size_t left = 0;
    for (uint32_t i = 1; i <= n; ++i) left += r.add(w, guid(i), need, off) ? 0 : 1;
    return left;
}

bool faults(const std::function<void()>& f) {
    try {
        f();
    } catch (const GameFault&) {
        return true;
    }
    return false;
}

// What the game's own memory looks like: the table header and the map header.
std::vector<uint8_t> snapshot(World& w) {
    std::vector<uint8_t> out(sizeof(World::Table) + sizeof(World::Map));
    std::memcpy(out.data(), w.table(), sizeof(World::Table));
    std::memcpy(out.data() + sizeof(World::Table), w.map(), sizeof(World::Map));
    return out;
}

// ---- the tests ---------------------------------------------------------------------------------------------------------------
void layouts() {
    check(layout().valid(), "the values of every supported build");
    const auto bad = [](auto change) {
        tr::Layout l = layout();
        change(l);
        return !l.valid();
    };
    check(bad([](tr::Layout& l) { l.count = 16; }), "a header that is not five words");
    check(bad([](tr::Layout& l) { l.inline_buf = 48; }), "an inline block somewhere else");
    check(bad([](tr::Layout& l) { l.inline_cap = tr::kPlaces; }), "a game table as large as Kiln's");
    check(bad([](tr::Layout& l) { l.map_count = 0x58; }), "limit and count that are not one word");
    check(bad([](tr::Layout& l) { l.slots_abs += 8; }), "RegisterTemplateInfo reads another map");
    check(bad([](tr::Layout& l) { l.count_abs += 4; }), "RegisterTemplateInfo counts another map");
    check(bad([](tr::Layout& l) { l.map = 0x1000, l.slots_abs = 0x1010, l.count_abs = 0x1054; }), "a map inside the table");
    check(bad([](tr::Layout& l) { l.record = 8; }), "a record smaller than a GUID");
    check(bad([](tr::Layout& l) { l.inline_cap = -1; }), "a value sigdb did not give");

    World w;
    tr::Layout odd = layout();
    odd.map_count = 0x58;
    Rig r(odd);
    const auto before = snapshot(w);
    check(r.m->first_template(w.storage(), 13100, {}).decision == tr::Decision::Refused, "an unknown layout refuses what is needed");
    check(r.m->first_template(w.storage(), 12500, {}).decision == tr::Decision::Game, "... and says nothing when it is not");
    check(snapshot(w) == before && !r.writes && !r.allocs, "... without a write");
}

void threshold() {
    // 32 spare places or more in the game's table: nothing changes, nothing is allocated
    Rig r;
    World a, b;
    const auto before = snapshot(a);
    check(r.m->first_template(a.storage(), kInlineCap - 32, {}).decision == tr::Decision::Game, "exactly 32 places spare");
    check(snapshot(a) == before && !r.writes && !r.allocs, "the game's table is not touched");
    check(r.m->first_template(b.storage(), kInlineCap - 31, {}).decision == tr::Decision::Larger, "31 places spare");
    check(r.writes == 3 && r.allocs == 1, "three words, one block");
    check(b.table()->cap == tr::kPlaces && b.map()->limit == tr::kPlaces && b.map()->count == 0, "the table and the map's limit");
    r.destroy(b);
}

void larger_table() {
    Rig r;
    World w;
    check(fill(r, w, 16384, 16384) == 0, "16,384 templates into the larger table");
    check(r.m->larger(w.storage()) && w.table()->data != w.inline_block(), "they are in Kiln's block");
    check(w.table()->count == 16384 && w.map()->count == 16384, "table and map hold them");
    for (const uint32_t n : {1u, 12455u, 13000u, 13001u, 16384u}) check(w.guid_of_number(static_cast<uint16_t>(n)) == guid(n), "the save's number to GUID");
    check(r.m->holds(w.storage(), guid(13001)) && !r.m->holds(w.storage(), guid(20000)), "what is in the table");
    check(r.add(w, guid(16385), 16385) == nullptr, "one more than the larger table holds is left out");
    check(r.add(w, guid(13001), 16385) != nullptr, "one that is in it is found again");
    check(w.table()->count == 16384, "nothing moved");
    // teardown: without the put-back the game faults, with it the world goes as any other
    check(faults([&] { w.destroy(); }), "RED: teardown without the put-back frees through the null allocator");
    World v;
    fill(r, v, 13100, 13100);
    r.destroy(v);
    check(v.table()->count == 0 && v.table()->cap == 0, "with the put-back the game destroys it");
}

void game_table_full() {
    // RED: the game alone faults on the 13,001st template
    World plain;
    for (uint32_t i = 1; i <= kInlineCap; ++i) plain.register_template(guid(i));
    check(faults([&] { plain.register_template(guid(kInlineCap + 1)); }), "RED: the game reads address 0 at one more than full");
    // the setting off: the game's table, and the hook keeps the game from that
    Rig r;
    World w;
    tr::Outcome o;
    r.add(w, guid(1), 14000, "\"expandedRoom\" is false in kiln/config/content.json", &o);
    check(o.decision == tr::Decision::Refused && o.why.find("expandedRoom") != std::string::npos, "the setting off is the reason");
    for (uint32_t i = 2; i <= kInlineCap; ++i) check(r.add(w, guid(i), 14000) != nullptr, "exactly full: all go in");
    check(!r.writes && !r.allocs && w.table()->data == w.inline_block() && w.map()->limit == kInlineCap, "the game's table as it was");
    check(r.add(w, guid(kInlineCap + 1), 14000) == nullptr, "one more than full is left out");
    check(r.add(w, guid(kInlineCap + 2), 14000) == nullptr, "and the next");
    uint8_t* again = r.add(w, guid(5), 14000);
    check(again && again == w.table()->data + 4 * kRecord, "one that is in a full table is found again");
    check(w.table()->count == kInlineCap && w.map()->count == kInlineCap, "nothing moved");
    r.destroy(w);
    check(w.table()->count == 0, "destroyed as the game's own");
    Rig mine;
    World x;
    x.table()->data = nullptr, x.table()->cap = 7, x.table()->count = 7;
    check(!mine.m->full_for(x.storage(), guid(1)), "a table that is neither the game's nor Kiln's is not judged");
}

void failed_writes() {
    // each of the three writes fails, with and without its word landing: the game's table is as before and works
    for (int which = 0; which < 3; ++which)
        for (const bool lands : {false, true}) {
            Rig r;
            World w;
            const auto before = snapshot(w);
            const uintptr_t at[3] = {w.table_at(), w.storage() + kMapAt + 0x50, w.table_at() + 16};
            r.fail = {at[which], 0, lands, 1};
            const tr::Outcome o = r.m->first_template(w.storage(), 13100, {});
            check(o.decision == tr::Decision::Refused && o.why.find("could not be written") != std::string::npos, "a failed write refuses");
            check(snapshot(w) == before, "a failed write is undone");
            check(r.m->blocks_busy() == 0, "the block is free for the next world");
            // the game registers on: the decision was taken at the first template (here: not taken again)
            check(fill(r, w, kInlineCap + 1, 13100, "failed") == 1, "the game's table takes 13,000 and no more");
            r.destroy(w);
        }
    // the capacity cannot be written and then the data cannot be put back: the block stays with that world, which destroys cleanly
    struct Stuck {
        uintptr_t data_at, cap_at;
        int data_writes = 0;
        std::vector<void*> made{};
        static bool write(uintptr_t at, const void* src, size_t n, void* user) {
            Stuck& s = *static_cast<Stuck*>(user);
            if (at == s.cap_at || (at == s.data_at && s.data_writes++)) return false;  // the capacity never, the data only once
            std::memcpy(reinterpret_cast<void*>(at), src, n);
            return true;
        }
        static bool read(uintptr_t at, void* out, size_t n, void*) { return Rig::read(at, out, n, nullptr); }
        static void* alloc(size_t bytes, size_t, void* user) {
            void* p = std::malloc(bytes);
            static_cast<Stuck*>(user)->made.push_back(p);
            return p;
        }
    };
    World w;
    Stuck stuck{w.table_at(), w.table_at() + 16};
    tr::Manager m(layout(), MemoryOps{&Stuck::read, &Stuck::write, &stuck}, SlabAllocator{&Stuck::alloc, &Rig::no_free, &stuck});
    const tr::Outcome o = m.first_template(w.storage(), 13100, {});
    check(o.decision == tr::Decision::Refused && o.why.find("not all of it undone") != std::string::npos, "said");
    check(m.blocks_busy() == 1, "the block the world still points at stays its");
    check(w.table()->cap == kInlineCap, "the capacity never rose");
    for (uint32_t i = 1; i <= 100; ++i) w.register_template(guid(i));
    check(!faults([&] { w.destroy(); }), "at the game's capacity it destroys without a free");
    for (void* p : stuck.made) std::free(p);
}

void not_as_the_game_made_it() {
    const auto refused = [](const char* what, const std::function<void(World&)>& change) {
        Rig r;
        World w;
        change(w);
        const auto before = snapshot(w);
        const tr::Outcome o = r.m->first_template(w.storage(), 13100, {});
        check(o.decision == tr::Decision::Refused && o.why.find("another loader?") != std::string::npos, what);
        check(snapshot(w) == before && !r.writes && !r.allocs, what);
    };
    refused("data that is not the inline block", [](World& w) { w.table()->data += kRecord; });
    refused("another capacity", [](World& w) { w.table()->cap = 14000; });
    refused("an allocator", [](World& w) { w.table()->alloc = 1; });
    refused("templates already there", [](World& w) { w.table()->count = 3; });
    refused("another map limit", [](World& w) { w.map()->limit = 20000; });
    refused("entries in the map", [](World& w) { w.map()->count = 1; });
    refused("other map slots", [](World& w) { w.map()->slots = 65536; });
    Rig r;
    World w;
    r.no_memory = true;
    const auto before = snapshot(w);
    const tr::Outcome o = r.m->first_template(w.storage(), 13100, {});
    check(o.decision == tr::Decision::Refused && o.why.find("memory") != std::string::npos, "no memory");
    check(snapshot(w) == before && !r.writes, "... without a write");
}

void put_back_fails() {
    Rig r;
    World w;
    fill(r, w, 13100, 13100);
    r.fail = {w.table_at() + 16, 0, false, 1 << 30};
    check(!r.m->before_destroy(w.table_at()), "a capacity that cannot go back: the destructor must not run");
    r.fail = {};
    check(r.m->before_destroy(w.table_at()), "and runs once it can");
    check(!faults([&] { w.destroy(); }), "... cleanly");
    // a write that reports failure although it landed is no failure
    World v;
    fill(r, v, 13100, 13100);
    r.fail = {v.table_at() + 16, 0, true, 1};
    check(r.m->before_destroy(v.table_at()) && !faults([&] { v.destroy(); }), "read back: it is there");
}

void two_worlds_and_reuse() {
    Rig r;
    auto server = std::make_unique<World>(), client = std::make_unique<World>();
    fill(r, *server, 13200, 13200);
    fill(r, *client, 13300, 13300);
    check(r.allocs == 2 && server->table()->data != client->table()->data, "hosting: a block each");
    r.destroy(*client);
    check(server->guid_of_number(13200) == guid(13200) && r.m->larger(server->storage()), "the other world is untouched");
    check(r.m->blocks_busy() == 1, "one block is free again");
    client->create();
    uint8_t* const old_block = server->table()->data;
    fill(r, *client, 13050, 13050);
    check(r.allocs == 2 && client->table()->data != old_block, "the next world reuses the free block");
    check(client->guid_of_number(13050) == guid(13050), "with its own templates");
    bool clean = true;
    for (size_t i = 13050 * kRecord; i < tr::kPlaces * kRecord; ++i) clean = clean && client->table()->data[i] == 0;
    check(clean, "a reused block holds nothing of the world before");
    r.destroy(*client);
    r.destroy(*server);
    check(r.m->blocks_busy() == 0 && r.m->blocks() == 2, "both kept for the next world, none freed");
    // a world that went without its destructor: a new one at its address takes its block over
    World w;
    r.m->first_template(w.storage(), 13100, {});
    w.create();
    check(r.m->first_template(w.storage(), 13100, {}).decision == tr::Decision::Larger && r.m->blocks() == 2 && r.m->blocks_busy() == 1,
          "the same address again");
    r.destroy(w);
    // never more blocks than kMaxBlocks
    Rig many;
    std::vector<std::unique_ptr<World>> worlds;
    for (size_t i = 0; i < tr::kMaxBlocks + 1; ++i) {
        worlds.push_back(std::make_unique<World>());
        const tr::Outcome o = many.m->first_template(worlds.back()->storage(), 13100, {});
        check((o.decision == tr::Decision::Larger) == (i < tr::kMaxBlocks), "blocks are bounded");
    }
}

void two_threads() {
    struct Shared {
        static void* alloc(size_t bytes, size_t, void* user) {
            auto* p = std::malloc(bytes);
            auto& s = *static_cast<std::pair<std::mutex, std::vector<void*>>*>(user);
            std::lock_guard lock(s.first);
            s.second.push_back(p);
            return p;
        }
        static bool write(uintptr_t at, const void* src, size_t n, void*) {
            std::memcpy(reinterpret_cast<void*>(at), src, n);
            return true;
        }
    };
    std::pair<std::mutex, std::vector<void*>> made;
    tr::Manager m(layout(), MemoryOps{&Rig::read, &Shared::write, nullptr}, SlabAllocator{&Shared::alloc, &Rig::no_free, &made});
    std::atomic<int> bad{0};
    const auto run = [&](uint32_t base) {
        World w;
        for (int round = 0; round < 4; ++round) {
            w.create();
            if (m.first_template(w.storage(), 13100, {}).decision != tr::Decision::Larger) ++bad;
            for (uint32_t i = 1; i <= 2000; ++i) w.register_template(guid(base + i));
            if (!m.holds(w.storage(), guid(base + 7)) || m.full_for(w.storage(), guid(base + 9999))) ++bad;
            if (w.guid_of_number(2000) != guid(base + 2000)) ++bad;
            if (!m.before_destroy(w.table_at())) ++bad;
            w.destroy();
        }
    };
    std::thread a(run, 0u), b(run, 100000u);
    a.join();
    b.join();
    check(bad == 0, "two worlds built and torn down side by side");
    check(m.blocks_busy() == 0 && m.blocks() <= 2, "at most a block for each");
    for (void* p : made.second) std::free(p);
}

}  // namespace

int main() {
    layouts();
    threshold();
    larger_table();
    game_table_full();
    failed_writes();
    not_as_the_game_made_it();
    put_back_fails();
    two_worlds_and_reuse();
    two_threads();
    if (g_failed) {
        std::printf("gamedata-template-room-test: %d FAILED\n", g_failed);
        return 1;
    }
    std::printf("gamedata-template-room-test: ok\n");
    return 0;
}
