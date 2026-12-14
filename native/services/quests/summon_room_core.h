// SPDX-License-Identifier: MIT
// gate: binder creatureState (the NPC roster's summoning menu: portable core of the lists' allocator, no mod value, D7)
// The game's summoning menu (HudScreen NpcSummonerMenu, the Summoning Staff's screen) lists the roster's villagers whose
// summon tool the player may use. Each frame its function builds six lists on its stack (the NPC roster of each of its
// three kinds, twice): `BaseDynamicArray<Entry72>` with inline room for 16 entries and NO allocator. The game's own
// roster (35 NPCs) always fits: at most 17 of them have no workshop. A mod's roster NPCs with a summon tool do not: the
// 17th entry of a list asks the list's grow function for room, and a list that has no allocator stops the game
// ("No allocator set in BaseDynamicArray", then a deliberate fault). docs/re/npc-roster.md "The summoning menu".
//
// The fix is Kiln's, never a count: before the game's grow function (quests/NpcSummonListGrow, the one function that
// changes these lists' capacity: the push's grow callback and the six lists' release reach it; its eighth reference, a
// reserve helper, has no caller) leaves the inline room of a list that has no allocator, the list gets one: Kiln's
// `Allocator` below, an object with the engine's allocator interface (the game's own grow and release call its allocate
// and free slots, at the offsets sigdb captures from the two engine helpers they go through). The game then grows the
// list itself (it allocates the new buffer, copies the entries, frees the old one when it was not the inline room) and
// releases it with the list at the end of the frame. Nothing is limited here: a list holds as many entries as the roster
// has.
//
// What this does not do: a list that has an allocator of its own is left alone (the game's own way), and so is a list
// whose capacity is already past its inline room with no allocator (storage the game did not make through an allocator:
// Kiln would free it with the wrong one).
#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <new>

namespace kiln::summonroom {

// The list header, measured from the game's grow function (sigdb quests.npc_summon_room): {data +0, count +8, capacity
// +cap, grow callback +cap+8, allocator +alloc, inline entries +alloc+8}. The allocator word is the allocator's address
// with bit 0 set when the array may grow through it (the game's own grow reads it so).
struct Layout {
    int64_t cap = 0;     // quests/npcsumlist.cap
    int64_t alloc = 0;   // quests/npcsumlist.alloc
    int64_t room = 0;    // quests/npcsumlist.room: entries held inline; a capacity past it is heap storage
    bool valid() const noexcept {
        // kiln-game-value: sigdb quests/npcsumlist.cap, quests/npcsumlist.alloc (Kiln's expectation, checked here: the grow callback sits
        // 8 after the capacity and the allocator 8 after it, the layout the allocator word's use was written for)
        return cap == 0x10 && alloc == cap + 0x10 && room >= 1 && room <= 4096;
    }
};

// Guarded memory access (SEH on Windows in the service; injectable in the host tests).
struct MemoryOps {
    bool (*read)(uintptr_t addr, void* dst, size_t n, void* user) = nullptr;
    bool (*write)(uintptr_t addr, const void* src, size_t n, void* user) = nullptr;
    void* user = nullptr;
};

// The engine's allocator interface (docs/re/npc-roster.md "The summoning menu"; client 27234833: the interface's base
// table 0x1401380 and the TLSF allocator's 0x14013a8): five slots. 0 the deleting destructor (this, flags); 1 allocate
// (this, size, align, mode, flag) -> pointer (mode and flag are bytes: mode 0 means the caller stops the game on a null,
// 4 that a null is allowed); 2 free (this, pointer, flag byte); 3 and 4 small queries that fill the caller's struct
// (this, out) -> out, whose base default zeroes its first byte. The lists' grow and release call only allocate and free,
// through two engine helpers (27234833 0x88d110: `call [vtbl + alloc]`, 0x8a2e70: `jmp [vtbl + free]`) whose offsets
// sigdb captures (quests/npcsumlist.alloc_slot, quests/npcsumlist.free_slot). Kiln's table has kSlots entries: allocate
// and free where this build's helpers call them, a destructor that does nothing in slot 0, and the base's default query
// in every other slot, so no slot of the interface reads past Kiln's table.
struct Allocator;
using AllocateFn = void* (*)(Allocator*, size_t size, size_t align, uint8_t mode, uint8_t flag);
using ReleaseFn = void (*)(Allocator*, void* ptr, uint8_t flag);
using DestroyFn = void (*)(Allocator*, uint32_t flags);
using QueryFn = void* (*)(Allocator*, void* out);
inline constexpr size_t kSlots = 8;  // Kiln's table: the interface's five slots and room past them

// Where the build's helpers find allocate and free: byte offsets into the table (sigdb).
struct Slots {
    int64_t alloc = 0;    // quests/npcsumlist.alloc_slot
    int64_t release = 0;  // quests/npcsumlist.free_slot
    bool valid() const noexcept {
        const auto word = static_cast<int64_t>(sizeof(void*));
        const auto end = static_cast<int64_t>(kSlots) * word;
        const auto ok = [&](int64_t o) { return o >= word && o < end && o % word == 0; };  // never slot 0, the destructor
        return ok(alloc) && ok(release) && alloc != release;
    }
};

// What the memory comes from (the host tests count it; the service uses the default).
struct Backing {
    void* (*get)(size_t size, size_t align, void* user) = nullptr;
    void (*put)(void* p, size_t align, void* user) = nullptr;
    void* user = nullptr;
};

// One object for the whole process: a list holds its address until the list is released, and the game frees what it
// allocated through it, so it must live as long as the module (the service's is a static).
struct alignas(16) Allocator {
    const void* const* vtable = nullptr;  // must stay the first member: the game reads [object] as the table; null = not set up
    Backing backing;
    std::atomic<uint64_t> allocated{0}, released{0}, refused{0}, bytes{0};
    const void* table[kSlots] = {};  // the table `vtable` points at, filled by init()
};

namespace detail {
inline void* default_get(size_t size, size_t align, void*) { return ::operator new(size, std::align_val_t{align}, std::nothrow); }
inline void default_put(void* p, size_t align, void*) { ::operator delete(p, std::align_val_t{align}); }
inline constexpr size_t kAlign = 16;  // what the list's grow asks for (r8d = 0x10); a stricter ask is refused

inline void* allocate_slot(Allocator* self, size_t size, size_t align, uint8_t, uint8_t) {
    if (!self || size == 0 || align > kAlign || (align & (align - 1)) != 0) {
        if (self) self->refused.fetch_add(1, std::memory_order_relaxed);
        return nullptr;
    }
    const Backing& b = self->backing;
    void* p = b.get ? b.get(size, kAlign, b.user) : default_get(size, kAlign, nullptr);
    if (!p) {
        self->refused.fetch_add(1, std::memory_order_relaxed);
        return nullptr;
    }
    self->allocated.fetch_add(1, std::memory_order_relaxed);
    self->bytes.fetch_add(size, std::memory_order_relaxed);
    return p;
}
inline void release_slot(Allocator* self, void* p, uint8_t) {
    if (!self || !p) return;
    const Backing& b = self->backing;
    if (b.put) b.put(p, kAlign, b.user);
    else default_put(p, kAlign, nullptr);
    self->released.fetch_add(1, std::memory_order_relaxed);
}
inline void destroy_slot(Allocator*, uint32_t) {}  // slot 0: the allocator is never destroyed through the game
inline void* query_slot(Allocator*, void* out) {   // the interface base's default for its queries
    if (out) *static_cast<uint8_t*>(out) = 0;
    return out;
}
}  // namespace detail

// Sets the allocator up for this build's slots. false (and no table: before_grow refuses it) when the slots are not two
// distinct slots of Kiln's table past the destructor.
inline bool init(Allocator& a, Slots s, Backing b = {}) noexcept {
    a.vtable = nullptr;
    a.backing = b;
    a.allocated = 0;
    a.released = 0;
    a.refused = 0;
    a.bytes = 0;
    for (const void*& f : a.table) f = reinterpret_cast<const void*>(&detail::query_slot);
    a.table[0] = reinterpret_cast<const void*>(&detail::destroy_slot);
    if (!s.valid()) return false;
    const auto word = static_cast<int64_t>(sizeof(void*));
    a.table[s.alloc / word] = reinterpret_cast<const void*>(&detail::allocate_slot);
    a.table[s.release / word] = reinterpret_cast<const void*>(&detail::release_slot);
    a.vtable = a.table;
    return true;
}

// What before_grow did for a list.
enum class Grow : uint8_t {
    Untouched,   // the list stays inside its inline room, or the game's own allocator holds it
    Gave,        // the list got Kiln's allocator
    Unreadable,  // the list's header could not be read or written: left to the game
    Foreign,     // heap storage with no allocator (not made through one): left to the game
    Refused,     // the layout is not one Kiln measured, or no allocator was given: left to the game
};

// Called before the game's grow function runs on `list` for `new_cap` entries (new_cap 0 is the release at the end of
// the frame). Gives a list that is about to leave its inline room and has no allocator Kiln's. Idempotent: a list that
// has an allocator word (Kiln's from an earlier grow, or the game's) is not touched again.
inline Grow before_grow(const MemoryOps& m, const Layout& L, uintptr_t list, uint64_t new_cap, Allocator* a) noexcept {
    if (!L.valid() || !m.read || !m.write || !a || !a->vtable) return Grow::Refused;
    if (!list || (list & 7) != 0) return Grow::Unreadable;
    if (new_cap <= static_cast<uint64_t>(L.room)) return Grow::Untouched;  // stays inline (or is released): nothing to give
    uint64_t word = 0, cap = 0;
    if (!m.read(list + static_cast<uint64_t>(L.alloc), &word, sizeof word, m.user) ||
        !m.read(list + static_cast<uint64_t>(L.cap), &cap, sizeof cap, m.user))
        return Grow::Unreadable;
    if ((word & ~uint64_t{1}) != 0) return Grow::Untouched;  // an allocator is there already
    if (cap > static_cast<uint64_t>(L.room)) return Grow::Foreign;
    const uint64_t mine = reinterpret_cast<uint64_t>(a) | 1;
    if (!m.write(list + static_cast<uint64_t>(L.alloc), &mine, sizeof mine, m.user)) return Grow::Unreadable;
    return Grow::Gave;
}

}  // namespace kiln::summonroom
