// SPDX-License-Identifier: MIT
// What the hook library does at kiln.gather's places when no memory is free within 2 GB of the game's code (Win64, Wine or
// Windows; no game). Near memory: a 5-byte jump, which covers the first instruction or two and is right at all thirteen
// places (gather_sigdb_test.py reads that in the exes). Without it only a 14-byte jump is left, and at gather/PieceLoot,
// gather/BreakableSpawned and gather/NodeDrops the game itself jumps to a byte inside those fourteen. This shows that such a
// place is refused before a byte of it changes: each of them has a call or a jump in its first fourteen bytes.
#include <windows.h>

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <vector>

#include <safetyhook.hpp>

namespace {
int g_checks = 0, g_failed = 0;
void check(bool ok, const char* what) {
    ++g_checks;
    g_failed += !ok;
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
}

struct Shape {
    const char* name;
    bool jumps;  // a call or a jump in the first fourteen bytes
    std::vector<uint8_t> code;
};
// The instruction shapes at the places, with made-up numbers.
const std::vector<Shape> kShapes = {
    {"a call first (PieceLoot, BreakableCall, RegrowGive)", true,
     {0xE8, 0x40, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x45, 0x10, 0x48, 0x8B, 0x4D, 0x18, 0x48, 0x8B, 0x55, 0x20, 0x90, 0x90, 0x90}},
    {"a compare and a far branch (PlantGive, DigGive, BreakableLoot)", true,
     {0x48, 0x3B, 0xF7, 0x0F, 0x84, 0x40, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x45, 0x10, 0x48, 0x8B, 0x4D, 0x18, 0x90, 0x90, 0x90}},
    {"a branch behind the first five bytes (NodeDrops)", true,
     {0x49, 0x63, 0x07, 0x33, 0xC9, 0x85, 0xC0, 0x75, 0x02, 0x33, 0xC0, 0x48, 0x8B, 0x45, 0x10, 0x90, 0x90, 0x90, 0x90, 0x90}},
    {"a jump behind the first five bytes (BreakableSpawned)", true,
     {0x48, 0x8B, 0x45, 0x10, 0x8B, 0x18, 0xE9, 0x40, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x4D, 0x18, 0x90, 0x90, 0x90, 0x90, 0x90}},
    {"a straight line (NodeItemAmount, NodeTemplateParts, NodeBagGive, LootSpawned)", false,
     {0x89, 0x7C, 0x24, 0x28, 0x89, 0x5C, 0x24, 0x20, 0x48, 0x8B, 0x45, 0x10, 0x48, 0x8B, 0x4D, 0x18, 0x90, 0x90, 0x90, 0x90}},
};

void destination() {}

// The first byte of the jump the library writes at `code`, 0 when it refuses. `kept`: the bytes are the game's again (or still).
uint8_t place(uint8_t* code, const Shape& shape, bool* kept) {
    std::fill_n(code, 64, uint8_t{0x90});
    std::copy(shape.code.begin(), shape.code.end(), code);
    const std::vector<uint8_t> was(code, code + 64);
    uint8_t first = 0;
    {
        // as native/core/src/services/hooks_chain.cpp does it: built disabled, then enabled
        auto hook = safetyhook::InlineHook::create(safetyhook::Allocator::create(), reinterpret_cast<void*>(code),
                                                   reinterpret_cast<void*>(&destination), safetyhook::InlineHook::StartDisabled);
        *kept = std::equal(was.begin(), was.end(), code);
        if (!hook) return 0;
        if (hook->enable()) first = *code;
    }
    *kept = *kept && std::equal(was.begin(), was.end(), code);
    return first;
}

// Takes every free range within `reach` of `at`. Reserved only: no memory is used.
size_t fill_around(uint8_t* at, size_t reach) {
    size_t taken = 0;
    const auto lo = reinterpret_cast<uintptr_t>(at) - reach, hi = reinterpret_cast<uintptr_t>(at) + reach;
    for (uintptr_t p = lo; p < hi;) {
        MEMORY_BASIC_INFORMATION m{};
        if (!VirtualQuery(reinterpret_cast<void*>(p), &m, sizeof m)) break;
        const uintptr_t end = reinterpret_cast<uintptr_t>(m.BaseAddress) + m.RegionSize;
        if (m.State == MEM_FREE) {
            const uintptr_t from = (std::max(p, reinterpret_cast<uintptr_t>(m.BaseAddress)) + 0xFFFF) & ~uintptr_t{0xFFFF};
            const uintptr_t to = std::min(end, hi);
            if (from < to && VirtualAlloc(reinterpret_cast<void*>(from), to - from, MEM_RESERVE, PAGE_NOACCESS)) taken += to - from;
        }
        p = std::max(end, p + 1);
    }
    return taken;
}
}  // namespace

int main() {
    uint8_t* code = nullptr;
    for (uintptr_t base = 0x200000000000; !code && base < 0x700000000000; base += 0x10000000000)
        code = static_cast<uint8_t*>(VirtualAlloc(reinterpret_cast<void*>(base), 0x10000, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE));
    if (!code) {
        std::printf("FAIL no place for the code\n");
        return 1;
    }
    bool kept = false;
    for (const Shape& s : kShapes) {
        std::printf("-- memory near: %s\n", s.name);
        check(place(code, s, &kept) == 0xE9 && kept, "a 5-byte jump, and the bytes come back");
    }
    // the library looks up to 2 GB each way
    const size_t taken = fill_around(code, size_t{0x80000000} + 0x100000);
    check(taken > size_t{0xF0000000}, "nothing is free within 2 GB any more");
    for (const Shape& s : kShapes) {
        std::printf("-- no memory near: %s\n", s.name);
        const uint8_t first = place(code, s, &kept);
        if (s.jumps) check(first == 0 && kept, "refused, and not one byte was written");
        else check(first == 0xFF && kept, "a 14-byte jump, and the bytes come back");
    }
    std::printf("%d checks, %d failed\n", g_checks, g_failed);
    return g_failed ? 1 : 0;
}
