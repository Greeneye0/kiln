// SPDX-License-Identifier: MIT
#include <algorithm>
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
using DWORD = uint32_t;
constexpr DWORD MEM_COMMIT = 4096, PAGE_EXECUTE_READWRITE = 64, PAGE_GUARD = 256;
struct MEMORY_BASIC_INFORMATION { void* BaseAddress; size_t RegionSize; DWORD State; };
alignas(4096) static uint8_t pages[8192];
static DWORD protection[2] = {32, 4};
static bool refuse = true;
static unsigned queries, copies;
bool VirtualQuery(void* at, MEMORY_BASIC_INFORMATION* info, size_t) {
    ++queries;
    *info = {pages + (static_cast<uint8_t*>(at) - pages) / 4096 * 4096, 4096, MEM_COMMIT};
    return true;
}
bool VirtualProtect(void* at, size_t n, DWORD value, DWORD* old) {
    const auto i = static_cast<uint8_t*>(at) - pages;
    assert(i >= 0 && i < 8192 && n <= 4096 - size_t(i % 4096));
    if (i >= 4096 && refuse) return false;
    *old = protection[i / 4096];
    protection[i / 4096] = value;
    return true;
}
void* GetCurrentProcess() { return nullptr; }
void FlushInstructionCache(void*, void*, size_t) {}
namespace seh {
bool copy(void* to, const void* from, size_t n) {
    ++copies;
    std::memcpy(to, from, n);
    return true;
}
}
#include "poke.inc"
int main() {
    const auto addr = reinterpret_cast<uintptr_t>(pages + 4092);
    const uint8_t bytes[] = {1,2,3,4,5,6,7,8};
    assert(!poke(addr, bytes, 8));
    assert(!copies && !pages[4092] && protection[0] == 32 && protection[1] == 4);
    refuse = false;
    assert(poke(addr, bytes, 8));
    assert(copies == 1 && !std::memcmp(pages + 4092, bytes, 8));
    assert(protection[0] == 32 && protection[1] == 4 && !queries);
    assert(!poke(UINTPTR_MAX - 1, bytes, 8));
    // the old bytes come from the same pass, still without a query
    const uint8_t next[] = {9,9,9,9,9,9,9,9};
    uint8_t before[8] = {};
    assert(poke(addr, next, 8, before));
    assert(copies == 3 && !queries && !std::memcmp(before, bytes, 8) && !std::memcmp(pages + 4092, next, 8));
    // a guard on either page refuses the write before anything reads or writes, and stays
    for (int i = 0; i < 2; ++i) {
        const DWORD was = protection[i];
        protection[i] |= PAGE_GUARD;
        assert(!poke(addr, bytes, 8, before));
        assert(copies == 3 && !queries && protection[i] == (was | PAGE_GUARD) && !std::memcmp(pages + 4092, next, 8));
        protection[i] = was;
        assert(protection[0] == 32 && protection[1] == 4);
    }
    std::puts("write pages: no partial write, no queries, guards kept, old bytes in one pass, both protections restored");
}
