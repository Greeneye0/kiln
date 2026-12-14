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
// changes these lists' capacity: its 7 callers are the push's grow callback and the six lists' release) leaves the
// inline room of a list that has no allocator, the list gets one: Kiln's `Allocator` below, an object with the engine's
// allocator interface (vtable slot 1 allocates, slot 2 frees; the game's own grow and release call exactly those). The
// game then grows the list itself (it allocates the new buffer, copies the entries, frees the old one when it was
// not the inline room) and releases it with the list at the end of the frame. Nothing is limited here: a list holds as
// many entries as the roster has.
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

// The engine's allocator interface as the grow and release of these lists call it (docs/re/npc-roster.md): the object's
// first word is a vtable; slot 1 is `void* allocate(this, size, align, mode, flag)` (mode 0: the caller stops the game
// on a null; mode 4: null is allowed; flag: the caller's byte), slot 2 `void release(this, ptr, 0)`. Slot 0 is the
// engine's destructor slot, never called on these.
struct Allocator;
using AllocateFn = void* (*)(Allocator*, size_t size, size_t align, uint64_t mode, uint64_t flag);
using ReleaseFn = void (*)(Allocator*, void* ptr, uint64_t zero);
using DestroyFn = void (*)(Allocator*);

// What the memory comes from (the host tests count it; the service uses the default).
struct Backing {
    void* (*get)(size_t size, size_t align, void* user) = nullptr;
    void (*put)(void* p, size_t align, void* user) = nullptr;
    void* user = nullptr;
};

struct Allocator {
    const void* const* vtable;  // must stay the first member: the game reads [object] as the vtable
    Backing backing;
    std::atomic<uint64_t> allocated{0}, released{0}, refused{0}, bytes{0};
};

namespace detail {
inline void* default_get(size_t size, size_t align, void*) { return ::operator new(size, std::align_val_t{align}, std::nothrow); }
inline void default_put(void* p, size_t align, void*) { ::operator delete(p, std::align_val_t{align}); }
inline constexpr size_t kAlign = 16;  // what the list's grow asks for (r8d = 0x10); a stricter ask is refused

inline void* allocate_slot(Allocator* self, size_t size, size_t align, uint64_t, uint64_t) {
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
inline void release_slot(Allocator* self, void* p, uint64_t) {
    if (!self || !p) return;
    const Backing& b = self->backing;
    if (b.put) b.put(p, kAlign, b.user);
    else default_put(p, kAlign, nullptr);
    self->released.fetch_add(1, std::memory_order_relaxed);
}
inline void destroy_slot(Allocator*) {}  // slot 0: the allocator is never destroyed through the game

// The three slots, in the game's order (destroy, allocate, release).
inline const void* const* vtable() noexcept {
    static const void* const table[3] = {reinterpret_cast<const void*>(&destroy_slot), reinterpret_cast<const void*>(&allocate_slot),
                                         reinterpret_cast<const void*>(&release_slot)};
    return table;
}
}  // namespace detail

inline void init(Allocator& a, Backing b = {}) noexcept {
    a.vtable = detail::vtable();
    a.backing = b;
    a.allocated = 0;
    a.released = 0;
    a.refused = 0;
    a.bytes = 0;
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
