// SPDX-License-Identifier: MIT
// The game's summoning menu on the host (b335, requiredfield's crash): a model of the game's three lists of villagers, built
// from the disassembly of client 27234833 (enshrouded.exe 598f0973; docs/re/npc-roster.md "The summoning menu"), and
// summon_room_core.h's allocator for them. No game memory, no Wine.
//
// The model, function by function (RVAs on 27234833):
//  - Frame: the menu's frame function makes 3 lists on its stack (0xc4d283): data = inline room, count 0, capacity 16,
//    grow callback 0xb36280, allocator 0. Another 3 for its second mode, the same.
//  - FillLists 0xd38470: for each of the roster's NpcResources (136 bytes) with a summon tool (itemId at +0x24) that the
//    directory says is unlocked: no workshop (+0x1c == 0) -> the villagers' list, a workshop and +8 set -> the assistants',
//    else the traders'. Each entry is pushed with Push.
//  - Push 0xd85fd0: count + 1 within the capacity, else the list's grow callback with -(count + 1), else the game stops.
//  - Policy 0xb36280: the capacity doubles from max(capacity, 1) until it holds the request, then ChangeCapacity.
//  - ChangeCapacity 0xda0a60 (the 72-byte, 16-inline instance; reached from the policy and the frame's six releases; its
//    eighth reference, the reserve helper 0xd98be0, has no caller): stays inline up to 16; past it takes the list's
//    allocator (word at +0x20, bit 0 = may grow), asks it for room through the helper 0x88d110 (`call [vtbl+8]`), copies,
//    frees the old buffer through 0x8a2e70 (`jmp [vtbl+0x10]`) when that was not the inline room; no allocator: "No
//    allocator set in BaseDynamicArray" and the game stops.
//  - The frame ends with ChangeCapacity(list, 0) on each list.
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <set>
#include <stdexcept>
#include <string>
#include <vector>

#include "../summon_room_core.h"

using namespace kiln::summonroom;

static int g_failures = 0;
#define CHECK(c)                                                                     \
    do {                                                                             \
        if (!(c)) {                                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);                \
            ++g_failures;                                                            \
        }                                                                            \
    } while (0)

namespace {

constexpr size_t kEntry = 72;  // the lists' entries
constexpr size_t kRoom = 16;   // inline entries
struct List {
    uint8_t* data;
    uint64_t count;
    uint64_t cap;
    bool (*grow)(List*, int64_t, uint8_t);
    uint64_t alloc;
    uint8_t inline_buf[kRoom * kEntry];
};
static_assert(offsetof(List, count) == 8 && offsetof(List, cap) == 0x10 && offsetof(List, grow) == 0x18 &&
                  offsetof(List, alloc) == 0x20 && offsetof(List, inline_buf) == 0x28,
              "the game's list header");

struct Fatal : std::runtime_error {
    using std::runtime_error::runtime_error;
};

// ---- the game's allocator calls: through the object's vtable, as 0x88d110 (slot +8) and 0x8a2e70 (slot +0x10) do
constexpr Slots kGameSlots{8, 0x10};  // what sigdb captures on every client build (quests/npcsumlist.alloc_slot, .free_slot)
void* game_allocate(uint64_t word, size_t size) {
    auto* obj = reinterpret_cast<Allocator*>(word & ~uint64_t{1});
    auto* vt = *reinterpret_cast<void* const* const*>(obj);
    auto fn = reinterpret_cast<AllocateFn>(const_cast<void*>(vt[kGameSlots.alloc / 8]));
    void* p = fn(obj, size, 0x10, 0, 0);
    if (!p) throw Fatal("out of memory");
    return p;
}
void game_release(uint64_t word, void* p) {
    auto* obj = reinterpret_cast<Allocator*>(word & ~uint64_t{1});
    if (!obj) throw Fatal("free through a null allocator");
    auto* vt = *reinterpret_cast<void* const* const*>(obj);
    auto fn = reinterpret_cast<ReleaseFn>(const_cast<void*>(vt[kGameSlots.release / 8]));
    fn(obj, p, 0);
}

// The hook (kiln.hooks' "before" subscription on ChangeCapacity), set by a test; null = the game as shipped.
struct Hook {
    const Layout* layout = nullptr;
    Allocator* alloc = nullptr;
    MemoryOps ops;
    uint32_t gave = 0, calls = 0;
};
Hook* g_hook = nullptr;

bool change_capacity(List* L, int64_t new_cap_s, uint8_t can_fail) {
    const uint64_t new_cap = static_cast<uint64_t>(new_cap_s);
    if (g_hook) {
        ++g_hook->calls;
        if (before_grow(g_hook->ops, *g_hook->layout, reinterpret_cast<uintptr_t>(L), new_cap, g_hook->alloc) == Grow::Gave)
            ++g_hook->gave;
    }
    const uint64_t old_cap = L->cap;
    if (new_cap == old_cap) return true;
    uint64_t threshold = 16;
    if (old_cap != 0 && (L->alloc & 1) == 0) threshold = old_cap;
    const uint64_t keep = std::min<uint64_t>(new_cap, L->count);
    uint8_t* old = L->data;
    if (old_cap <= 16 && new_cap <= threshold) {
        L->count = keep;
        L->cap = new_cap;
        L->data = new_cap ? L->inline_buf : nullptr;
        return true;
    }
    uint8_t* fresh = nullptr;
    if (new_cap == 0) {
        fresh = nullptr;
    } else if (new_cap <= threshold) {
        fresh = L->inline_buf;
    } else {
        if ((L->alloc & ~uint64_t{1}) == 0) {
            if (!can_fail) throw Fatal("No allocator set in BaseDynamicArray");
            return false;
        }
        if ((L->alloc & 1) == 0) {
            if (!can_fail) throw Fatal("allocator cannot grow");
            return false;
        }
        fresh = static_cast<uint8_t*>(game_allocate(L->alloc, new_cap * kEntry));
    }
    if (fresh && old && keep) std::memmove(fresh, old, keep * kEntry);
    if (old && old_cap > 16) game_release(L->alloc, old);
    L->data = fresh;
    L->count = keep;
    L->cap = new_cap;
    return true;
}

bool policy(List* L, int64_t request, uint8_t can_fail) {
    if (request >= 0) return change_capacity(L, request, can_fail);
    const uint64_t need = static_cast<uint64_t>(-request);
    uint64_t cap = std::max<uint64_t>(L->cap, 1);
    while (cap < need) cap += cap;
    if (cap <= L->cap) return true;
    return change_capacity(L, static_cast<int64_t>(cap), can_fail);
}

uint8_t* push(List* L, const uint8_t* entry) {
    const uint64_t need = L->count + 1;
    if (need > L->cap) {
        if (!L->grow) throw Fatal("no grow callback");
        if (!L->grow(L, -static_cast<int64_t>(need), 0)) return nullptr;
    }
    uint8_t* at = L->data + L->count * kEntry;
    std::memcpy(at, entry, kEntry);
    ++L->count;
    return at;
}

void init_list(List& L) {
    L.data = L.inline_buf;
    L.count = 0;
    L.cap = kRoom;
    L.grow = &policy;
    L.alloc = 0;
}

struct Npc {
    uint32_t id;
    uint32_t workshop;   // +0x1c
    bool assistant;      // +8
    uint32_t item;       // +0x24
    bool unlocked;       // the directory's entry
};

struct Frame {
    List traders, assistants, villagers;
};

// FillLists (0xd38470), unlocked_only = 1 as the menu calls it
void fill(const std::vector<Npc>& roster, Frame& f) {
    for (const Npc& n : roster) {
        if (!n.unlocked) continue;
        if (!n.item) continue;
        uint8_t entry[kEntry] = {};
        std::memcpy(entry + 8, &n.item, 4);
        std::memcpy(entry + 16, &n.id, 4);
        List& to = n.workshop == 0 ? f.villagers : (n.assistant ? f.assistants : f.traders);
        push(&to, entry);
    }
}

uint32_t entry_id(const List& L, size_t i) {
    uint32_t id;
    std::memcpy(&id, L.data + i * kEntry + 16, 4);
    return id;
}

// ---- the host's memory ops and the backing store the host counts (every block it hands out, freed once)
bool host_read(uintptr_t a, void* d, size_t n, void* u) {
    if (u && *static_cast<bool*>(u)) return false;
    std::memcpy(d, reinterpret_cast<const void*>(a), n);
    return true;
}
bool host_write(uintptr_t a, const void* s, size_t n, void* u) {
    if (u && *static_cast<bool*>(u)) return false;
    std::memcpy(reinterpret_cast<void*>(a), s, n);
    return true;
}

struct Store {
    std::set<void*> live;
    size_t doubles = 0, strays = 0;
    static void* get(size_t size, size_t align, void* u) {
        auto* s = static_cast<Store*>(u);
        void* p = ::operator new(size, std::align_val_t{align});
        s->live.insert(p);
        return p;
    }
    static void put(void* p, size_t align, void* u) {
        auto* s = static_cast<Store*>(u);
        if (s->live.erase(p) != 1) {
            ++s->strays;  // freed twice or not ours
            return;
        }
        ::operator delete(p, std::align_val_t{align});
    }
};

// ---- the roster of the game's 35 summon tools and the mod's clones
std::vector<Npc> make_roster(size_t clones, bool all_unlocked, size_t vanilla_villagers_unlocked = 10) {
    std::vector<Npc> r;
    uint32_t next = 0x1000;
    // the game's: 18 crafters, assistants and traders (8 assistants + 10 traders), 17 without a workshop (10 villagers, 6 test, 1
    // deprecated: 10 usable)
    for (int i = 0; i < 10; ++i) r.push_back({next++, 0x500u + i, false, 0x9000u + static_cast<uint32_t>(r.size()), true});
    for (int i = 0; i < 8; ++i) r.push_back({next++, 0x600u + i, true, 0x9000u + static_cast<uint32_t>(r.size()), true});
    for (int i = 0; i < 17; ++i)
        r.push_back({next++, 0, false, 0x9000u + static_cast<uint32_t>(r.size()),
                     all_unlocked || static_cast<size_t>(i) < vanilla_villagers_unlocked});
    for (size_t i = 0; i < clones; ++i) r.push_back({next++, 0, false, 0x9000u + static_cast<uint32_t>(r.size()), true});
    return r;
}

struct Result {
    bool fatal = false;
    std::string why;
    size_t villagers = 0, assistants = 0, traders = 0;
    bool contents_ok = false;
    uint64_t allocated = 0, released = 0;
    size_t strays = 0, live = 0;
    uint32_t gave = 0;
};

// One frame of the menu: three lists, the fill, the check of what the menu would draw, the release.
Result run_frame(const std::vector<Npc>& roster, bool fixed, Allocator* alloc, Store* store, bool* fail_io = nullptr) {
    Result r;
    Layout layout{0x10, 0x20, 16};
    Hook hook;
    hook.layout = &layout;
    hook.alloc = alloc;
    hook.ops = MemoryOps{&host_read, &host_write, fail_io};
    g_hook = fixed ? &hook : nullptr;
    Frame f;
    init_list(f.traders);
    init_list(f.assistants);
    init_list(f.villagers);
    try {
        fill(roster, f);
        r.villagers = f.villagers.count;
        r.assistants = f.assistants.count;
        r.traders = f.traders.count;
        // the menu draws every entry in the order of the roster: each list holds its NPCs' ids in order
        std::vector<uint32_t> want_v, want_a, want_t;
        for (const Npc& n : roster) {
            if (!n.unlocked || !n.item) continue;
            (n.workshop == 0 ? want_v : (n.assistant ? want_a : want_t)).push_back(n.id);
        }
        r.contents_ok = want_v.size() == f.villagers.count && want_a.size() == f.assistants.count && want_t.size() == f.traders.count;
        for (size_t i = 0; r.contents_ok && i < want_v.size(); ++i) r.contents_ok = entry_id(f.villagers, i) == want_v[i];
        for (size_t i = 0; r.contents_ok && i < want_a.size(); ++i) r.contents_ok = entry_id(f.assistants, i) == want_a[i];
        for (size_t i = 0; r.contents_ok && i < want_t.size(); ++i) r.contents_ok = entry_id(f.traders, i) == want_t[i];
        change_capacity(&f.traders, 0, 0);
        change_capacity(&f.assistants, 0, 0);
        change_capacity(&f.villagers, 0, 0);
    } catch (const Fatal& e) {
        r.fatal = true;
        r.why = e.what();
    }
    r.gave = hook.gave;
    g_hook = nullptr;
    if (alloc) {
        r.allocated = alloc->allocated.load();
        r.released = alloc->released.load();
    }
    if (store) {
        r.strays = store->strays;
        r.live = store->live.size();
        // a frame that stopped leaves the game's heap block where it was: the game is gone; free it for the test
        for (void* p : std::set<void*>(store->live)) Store::put(p, 16, store);
    }
    return r;
}

struct Case {
    const char* name;
    size_t clones;
    bool all_unlocked;
};

void test_layout() {
    CHECK((Layout{0x10, 0x20, 16}).valid());
    CHECK(!(Layout{0x10, 0x28, 16}).valid());
    CHECK(!(Layout{0x18, 0x28, 16}).valid());
    CHECK(!(Layout{0x10, 0x20, 0}).valid());
    CHECK(!(Layout{}).valid());
}

// the report: one clone works, 31 do not; counts between and past, with no limit of Kiln's
void test_lists() {
    const Case cases[] = {
        {"1 clone (the report: the screen opens)", 1, false},
        {"2 clones", 2, false},
        {"6 clones: exactly the room (16)", 6, false},
        {"7 clones: one past the room (17)", 7, false},
        {"31 clones (the report): 41 villagers", 31, false},
        {"72 clones: 82 villagers", 72, false},
        {"200 clones: past what the roster holds today", 200, false},
        {"31 clones and the whole roster of 66, all unlocked: 48 without a workshop", 31, true},
        {"93 clones: the roster of 128 (the second page's fixture)", 93, true},
        {"1000 clones: no count limit", 1000, true},
    };
    for (const Case& c : cases) {
        const std::vector<Npc> roster = make_roster(c.clones, c.all_unlocked);
        const size_t villagers = static_cast<size_t>(std::count_if(roster.begin(), roster.end(), [](const Npc& n) {
            return n.unlocked && n.item && n.workshop == 0;
        }));
        // the game as shipped: a list past 16 entries stops it
        {
            Result base = run_frame(roster, false, nullptr, nullptr);
            if (villagers > kRoom) {
                CHECK(base.fatal);
                CHECK(base.why == "No allocator set in BaseDynamicArray");
            } else {
                CHECK(!base.fatal);  // 1 works
                CHECK(base.contents_ok);
            }
        }
        // with Kiln's allocator
        Store store;
        Allocator a;
        CHECK(init(a, kGameSlots, Backing{&Store::get, &Store::put, &store}));
        for (int frame = 0; frame < 3; ++frame) {  // the menu runs every frame
            Result r = run_frame(roster, true, &a, &store);
            if (r.fatal) std::printf("  case %s: fatal: %s\n", c.name, r.why.c_str());
            CHECK(!r.fatal);
            CHECK(r.villagers == villagers);
            CHECK(r.contents_ok);
            CHECK(r.strays == 0);
            CHECK(r.live == 0);                 // everything the lists took went back with the lists
            CHECK(a.released.load() == a.allocated.load());
            if (villagers <= kRoom) {
                CHECK(a.allocated.load() == 0 && r.gave == 0);  // inline room: Kiln's allocator is never asked
            } else {
                // a list that grows: one block per doubling past the room (16 -> 32 -> ...), the last freed with the list
                size_t blocks = 0;
                for (size_t cap = 32; ; cap *= 2) {
                    ++blocks;
                    if (cap >= villagers) break;
                }
                CHECK(a.allocated.load() == blocks * static_cast<uint64_t>(frame + 1));
                CHECK(r.gave >= 1);
            }
        }
    }
}

// the other lists of the same frame stay as they are: assistants and traders within 16 never ask
void test_other_lists_unaffected() {
    Store store;
    Allocator a;
    CHECK(init(a, kGameSlots, Backing{&Store::get, &Store::put, &store}));
    const std::vector<Npc> roster = make_roster(31, false);
    Result r = run_frame(roster, true, &a, &store);
    CHECK(!r.fatal);
    CHECK(r.assistants == 8 && r.traders == 10 && r.villagers == 41);
    CHECK(a.allocated.load() == 2);  // 32 and 64 for the villagers' list only
}

// the mod's workshop NPC (a trader or assistant) past 16 in its own list
void test_workshop_lists() {
    std::vector<Npc> roster = make_roster(0, false);
    uint32_t next = 0x5000;
    for (int i = 0; i < 25; ++i) roster.push_back({next++, 0x700u + i, i % 2 == 0, 0xA000u + static_cast<uint32_t>(i), true});
    {
        Result base = run_frame(roster, false, nullptr, nullptr);
        CHECK(base.fatal && base.why == "No allocator set in BaseDynamicArray");
    }
    Store store;
    Allocator a;
    CHECK(init(a, kGameSlots, Backing{&Store::get, &Store::put, &store}));
    Result r = run_frame(roster, true, &a, &store);
    CHECK(!r.fatal && r.contents_ok && r.strays == 0 && r.live == 0);
    CHECK(r.assistants == 8 + 13 && r.traders == 10 + 12);
}

// before_grow's own rules, on a list of the game's layout
void test_before_grow_rules() {
    Layout L{0x10, 0x20, 16};
    Store store;
    Allocator a;
    CHECK(init(a, kGameSlots, Backing{&Store::get, &Store::put, &store}));
    bool io_fail = false;
    MemoryOps ops{&host_read, &host_write, &io_fail};
    List list;
    init_list(list);
    const uintptr_t at = reinterpret_cast<uintptr_t>(&list);

    CHECK(before_grow(ops, L, at, 16, &a) == Grow::Untouched && list.alloc == 0);  // inline room: nothing
    CHECK(before_grow(ops, L, at, 0, &a) == Grow::Untouched && list.alloc == 0);   // the release at the frame's end
    CHECK(before_grow(ops, L, at, 17, &a) == Grow::Gave);
    CHECK(list.alloc == (reinterpret_cast<uint64_t>(&a) | 1));
    CHECK(before_grow(ops, L, at, 33, &a) == Grow::Untouched);                      // once is enough

    // the game's own allocator: left alone
    init_list(list);
    list.alloc = 0x1230 | 1;
    CHECK(before_grow(ops, L, at, 40, &a) == Grow::Untouched && list.alloc == (0x1230 | 1));
    // a list with a flag word but no allocator pointer gets one
    init_list(list);
    list.alloc = 1;
    CHECK(before_grow(ops, L, at, 17, &a) == Grow::Gave);

    // heap storage with no allocator: not Kiln's to free
    init_list(list);
    list.cap = 64;
    CHECK(before_grow(ops, L, at, 128, &a) == Grow::Foreign && list.alloc == 0);

    // an unreadable or unwritable header, no list, a misaligned one
    init_list(list);
    io_fail = true;
    CHECK(before_grow(ops, L, at, 17, &a) == Grow::Unreadable);
    io_fail = false;
    CHECK(before_grow(ops, L, 0, 17, &a) == Grow::Unreadable);
    CHECK(before_grow(ops, L, at + 4, 17, &a) == Grow::Unreadable);
    CHECK(list.alloc == 0);

    // a layout Kiln did not measure, no memory ops, no allocator: refused, nothing written
    CHECK(before_grow(ops, Layout{0x10, 0x28, 16}, at, 17, &a) == Grow::Refused);
    CHECK(before_grow(MemoryOps{}, L, at, 17, &a) == Grow::Refused);
    CHECK(before_grow(ops, L, at, 17, nullptr) == Grow::Refused);
    CHECK(list.alloc == 0);
}

// the allocator object by itself: what the game's slots get
void test_allocator_slots() {
    Store store;
    Allocator a;
    CHECK(init(a, kGameSlots, Backing{&Store::get, &Store::put, &store}));
    auto* vt = *reinterpret_cast<void* const* const*>(&a);
    auto alloc_fn = reinterpret_cast<AllocateFn>(const_cast<void*>(vt[1]));
    auto free_fn = reinterpret_cast<ReleaseFn>(const_cast<void*>(vt[2]));
    void* p = alloc_fn(&a, 72 * 32, 0x10, 0, 0);
    CHECK(p && (reinterpret_cast<uintptr_t>(p) & 15) == 0);
    std::memset(p, 0xAB, 72 * 32);  // the memory is the caller's to write (ASan checks the size)
    free_fn(&a, p, 0);
    CHECK(a.allocated.load() == 1 && a.released.load() == 1 && store.live.empty() && store.strays == 0);
    CHECK(alloc_fn(&a, 0, 0x10, 0, 0) == nullptr);      // nothing to allocate
    CHECK(alloc_fn(&a, 64, 64, 4, 0) == nullptr);       // a stricter alignment than the lists ask for
    CHECK(alloc_fn(&a, 64, 24, 4, 0) == nullptr);       // not a power of two
    CHECK(a.refused.load() == 3);
    free_fn(&a, nullptr, 0);                            // a null free is nothing
    CHECK(a.released.load() == 1);
    // the interface's other slots never read past Kiln's table: slot 0 (the destructor) does nothing, the queries (3, 4)
    // and the room past them answer as the interface base's default does (zero the caller's struct, return it)
    reinterpret_cast<DestroyFn>(const_cast<void*>(vt[0]))(&a, 1);
    for (size_t i = 3; i < kSlots; ++i) {
        uint8_t out[16];
        std::memset(out, 0xCD, sizeof out);
        CHECK(reinterpret_cast<QueryFn>(const_cast<void*>(vt[i]))(&a, out) == out && out[0] == 0);
    }
    CHECK(a.allocated.load() == 1 && a.released.load() == 1);
    // the default memory (no backing given)
    Allocator d;
    CHECK(init(d, kGameSlots));
    void* q = reinterpret_cast<AllocateFn>(const_cast<void*>((*reinterpret_cast<void* const* const*>(&d))[1]))(&d, 1152, 0x10, 0, 0);
    CHECK(q && (reinterpret_cast<uintptr_t>(q) & 15) == 0);
    reinterpret_cast<ReleaseFn>(const_cast<void*>((*reinterpret_cast<void* const* const*>(&d))[2]))(&d, q, 0);
    CHECK(d.allocated.load() == 1 && d.released.load() == 1);
}

// the slots come from sigdb: a build whose helpers call other slots gets Kiln's functions there; slots Kiln's table cannot
// hold leave the allocator without a table, and before_grow then gives no list anything
void test_slots_from_sigdb() {
    CHECK(kGameSlots.valid());
    CHECK((Slots{0x18, 0x20}).valid());
    CHECK(!(Slots{}).valid());
    CHECK(!(Slots{0, 0x10}).valid());                                     // slot 0 is the destructor
    CHECK(!(Slots{8, 8}).valid());                                        // one slot for both
    CHECK(!(Slots{8, 0x14}).valid());                                     // not a slot boundary
    CHECK(!(Slots{8, static_cast<int64_t>(kSlots * sizeof(void*))}).valid());  // past Kiln's table
    CHECK(!(Slots{-8, 0x10}).valid());

    Store store;
    Allocator a;
    CHECK(init(a, Slots{0x18, 0x20}, Backing{&Store::get, &Store::put, &store}));
    auto* vt = *reinterpret_cast<void* const* const*>(&a);
    void* p = reinterpret_cast<AllocateFn>(const_cast<void*>(vt[3]))(&a, 144, 0x10, 0, 0);
    CHECK(p != nullptr);
    reinterpret_cast<ReleaseFn>(const_cast<void*>(vt[4]))(&a, p, 0);
    CHECK(a.allocated.load() == 1 && a.released.load() == 1 && store.live.empty());
    uint8_t out = 0xCD;
    CHECK(reinterpret_cast<QueryFn>(const_cast<void*>(vt[1]))(&a, &out) == &out && out == 0);  // not the build's allocate

    Allocator bad;
    CHECK(!init(bad, Slots{8, 8}, Backing{&Store::get, &Store::put, &store}));
    CHECK(bad.vtable == nullptr);
    bool io_fail = false;
    MemoryOps ops{&host_read, &host_write, &io_fail};
    List list;
    init_list(list);
    CHECK(before_grow(ops, Layout{0x10, 0x20, 16}, reinterpret_cast<uintptr_t>(&list), 17, &bad) == Grow::Refused && list.alloc == 0);
    // the game as shipped stops at the 17th entry of that list, as before
    bool stopped = false;
    try {
        for (int i = 0; i < 17; ++i) {
            uint8_t e[kEntry] = {};
            push(&list, e);
        }
    } catch (const Fatal& f) {
        stopped = std::string(f.what()) == "No allocator set in BaseDynamicArray";
    }
    CHECK(stopped && list.count == 16);
}

}  // namespace

int main() {
    test_layout();
    test_lists();
    test_other_lists_unaffected();
    test_workshop_lists();
    test_before_grow_rules();
    test_allocator_slots();
    test_slots_from_sigdb();
    if (g_failures) {
        std::printf("summon_room_test: %d FAILED\n", g_failures);
        return 1;
    }
    std::printf("summon_room_test: all passed\n");
    return 0;
}
