// SPDX-License-Identifier: MIT
// The game's removed-id set, and Deshrouded's order of operations (MIT, Copyright (c) 2026 Greeneye0).
#pragma once
#include <cstddef>
#include <cstdint>

namespace kq::shroud {
constexpr uint32_t kKinds = 256;  // one byte in the game
struct Change {
    uint32_t id;
    bool cleared;
};
struct Layout {
    size_t count, capacity, occupied, keys;
};

// Same probe as the game's setter. Stop at an empty slot, including after wrapping around the end.
// A bad read is unknown, never an instruction to insert or erase something.
template<class Read>
int contains(Layout l, uintptr_t mapping, uint32_t id, Read read) {
    uint32_t count;
    if (!mapping || !read(mapping + l.count, &count, sizeof count)) return -1;
    if (!count) return 0;
    uintptr_t occupied, keys;
    uint64_t cap;
    if (!read(mapping + l.capacity, &cap, sizeof cap) || cap < count || (cap & (cap - 1)) ||
        !read(mapping + l.occupied, &occupied, sizeof occupied) || !occupied ||
        !read(mapping + l.keys, &keys, sizeof keys) || !keys || count > kKinds) return -1;
    uint64_t at = id & (cap - 1);
    for (uint32_t i = 0; i <= count; ++i, at = (at + 1) & (cap - 1)) {
        uint64_t word;
        uint32_t key;
        if (!read(occupied + (at >> 6) * sizeof word, &word, sizeof word)) return -1;
        if (!(word & (uint64_t{1} << (at & 63)))) return 0;
        if (!read(keys + at * sizeof key, &key, sizeof key)) return -1;
        if (key == id) return 1;
    }
    return -1;
}

// Let the game's update derive levels and cleared bits from the effective set. Restore the source
// immediately, including when it was the game that cleared a held patch. A subsequent unwrapped
// update sees the setter's change counter and recomputes from the game alone.
template<class Get, class Set, class Next>
void apply(const Change* changes, uint32_t count, Get get, Set set, Next next) {
    Change undo[kKinds];
    uint32_t n = 0;
    for (uint32_t i = 0; i < count; ++i) {
        const auto c = changes[i];
        const int before = get(c.id);
        if (before >= 0 && before != c.cleared && set(c.id, c.cleared)) undo[n++] = {c.id, !c.cleared};
    }
    next();
    while (n) {
        const auto c = undo[--n];
        set(c.id, c.cleared);
    }
}
}  // namespace kq::shroud
