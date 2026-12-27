// SPDX-License-Identifier: MIT
// Real-Windows (and Wine) safety test for the memory checks changed in Part 1b outside types.cpp and world/region_win.cpp:
//   - kiln.ui.values map_readable_span (kiln::guard::readable_span, core/src/guard.cpp)
//   - kiln-emf write_memory (api_hooks.cpp + seh.cpp, PrivateRuns + VirtualQuery + SEH)
//   - kiln-set res::write (plugins/set/src/game.cpp, VirtualProtect per page + SEH)
// Each is checked on: valid pages (including the remembered-run fast path for EMF), an unmapped (MEM_FREE) page, a
// PAGE_GUARD page (refused, guard kept, second call still refused, plus spanning a readable page into a guard page),
// and an address in the middle of a freed 16-page region (after warming/remembering it).
#include <windows.h>

#include <cstdio>
#include <cstdint>
#include <cstring>
#include <string>

#include "crash.h"
#include "emf_internal.h"
#include "game.h"
#include "guard.h"
#include "private_pages.h"

namespace kiln::crash {
int filter(EXCEPTION_POINTERS*, Capture*, unsigned long*) { return EXCEPTION_EXECUTE_HANDLER; }
void report(const Capture&, const char*, const void*) {}
}  // namespace kiln::crash

namespace kemf {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Mod* caller_mod(const void*) { return nullptr; }
void refuse(const Mod*, const char*, const char*, bool) {}
void logf(int, const char*, ...) {}
void mod_logf(const Mod*, int, const char*, ...) {}
std::string to_utf8(const std::wstring&) { return {}; }
void mark_status_dirty() {}
}  // namespace kemf

namespace {

int g_checks = 0, g_failures = 0;
void check(bool ok, const char* what) {
    ++g_checks;
    if (!ok) {
        ++g_failures;
        std::printf("FAIL %s\n", what);
        std::fflush(stdout);
    }
}

bool is_guard(const void* p) {
    MEMORY_BASIC_INFORMATION mbi{};
    return VirtualQuery(p, &mbi, sizeof mbi) && (mbi.Protect & PAGE_GUARD) != 0;
}

bool is_free(const void* p) {
    MEMORY_BASIC_INFORMATION mbi{};
    return VirtualQuery(p, &mbi, sizeof mbi) && mbi.State == MEM_FREE;
}

DWORD page_protect(const void* p) {
    MEMORY_BASIC_INFORMATION mbi{};
    return VirtualQuery(p, &mbi, sizeof mbi) ? mbi.Protect : 0;
}

void test_ui_values_map_readable_span(size_t page) {
    auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 3 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    check(m != nullptr, "ui_values: alloc 3 pages");
    if (!m) return;
    const auto base = reinterpret_cast<uintptr_t>(m);
    DWORD old = 0;
    m[0] = m[page] = 1;
    check(kiln::guard::readable_span(base, 2 * page) && kiln::guard::readable_span(base, 2 * page),
          "ui_values: one readable region, including a repeat check");
    VirtualProtect(m + page, page, PAGE_READONLY, &old);
    VirtualProtect(m + 2 * page, page, PAGE_NOACCESS, &old);
    check(!kiln::guard::readable_span(base, 2 * page), "ui_values: two different readable regions still refused");
    VirtualProtect(m + page, page, PAGE_EXECUTE, &old);
    check(!kiln::guard::readable_span(base + page, 1), "ui_values: execute-only refused");
    VirtualProtect(m + page, page, PAGE_READONLY, &old);
    check(!kiln::guard::readable_span(base + page, 2 * page), "ui_values: span reaching NOACCESS refused");
    check(!kiln::guard::readable_span(0, 16) && !kiln::guard::readable_span(UINTPTR_MAX - 4, 8), "ui_values: null and overflow refused");

    // Guard page: refused, guard kept, second call still refused; spanning RW into guard also refused with guard kept.
    VirtualProtect(m + page, page, PAGE_READWRITE | PAGE_GUARD, &old);
    check(!kiln::guard::readable_span(base + page + 64, 16) && is_guard(m + page), "ui_values: guard page refused, guard stays");
    check(!kiln::guard::readable_span(base + page + 64, 16) && is_guard(m + page), "ui_values: guard page second call still refused");
    check(!kiln::guard::readable_span(base + page - 8, 16) && is_guard(m + page), "ui_values: span into guard page refused, guard stays");
    VirtualFree(m, 0, MEM_RELEASE);

    // Unmapped (MEM_FREE) page.
    auto* unmapped = static_cast<uint8_t*>(VirtualAlloc(nullptr, page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    const auto u = reinterpret_cast<uintptr_t>(unmapped);
    VirtualFree(unmapped, 0, MEM_RELEASE);
    check(is_free(unmapped) && !kiln::guard::readable_span(u, 16), "ui_values: unmapped page refused");

    // Address in the middle of a freed 16-page region.
    auto* freed = static_cast<uint8_t*>(VirtualAlloc(nullptr, 16 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    const auto mid = reinterpret_cast<uintptr_t>(freed + 8 * page);
    check(kiln::guard::readable_span(mid, 64), "ui_values: middle of 16-page block readable before free");
    VirtualFree(freed, 0, MEM_RELEASE);
    check(!kiln::guard::readable_span(mid, 64), "ui_values: middle of freed region refused");
}

void test_emf_write_memory(size_t page) {
    EmfApi api{};
    kemf::fill_hooks(&api);
    check(api.write_memory != nullptr, "emf: fill_hooks wired write_memory");
    if (!api.write_memory) return;

    const uint64_t val1 = 0x1122334455667788ull, val2 = 0x99aabbccddeeff00ull;
    // 16-page private RW region: touch all pages, write twice so PrivateRuns remembers and serves the second write.
    auto* block = static_cast<uint8_t*>(VirtualAlloc(nullptr, 16 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    check(block != nullptr, "emf: alloc 16 pages");
    if (!block) return;
    for (size_t i = 0; i < 16; ++i) block[i * page] = 1;
    uint8_t* mid = block + 8 * page;
    kiln::pages::PrivateRuns runs;
    const auto start = reinterpret_cast<uintptr_t>(block);
    runs.remember(start, start + 8 * page);
    runs.remember(start + 8 * page, start + 16 * page);
    check(!runs.read_write_now(start, start + 16 * page), "a span crossing two runs falls back");
    std::printf("resident private RW fast path: %s\n", runs.read_write_now(start, start + page) ? "yes" : "fallback");
    check(api.write_memory(mid, &val1, sizeof val1) && std::memcmp(mid, &val1, sizeof val1) == 0, "emf: first write warms PrivateRuns");
    check(api.write_memory(mid, &val2, sizeof val2) && std::memcmp(mid, &val2, sizeof val2) == 0, "emf: second write on remembered run");
    check(VirtualFree(block + 9 * page, page, MEM_DECOMMIT) &&
              VirtualAlloc(block + 9 * page, page, MEM_COMMIT, PAGE_READWRITE) &&
              api.write_memory(block + 9 * page, &val1, sizeof val1),
          "emf: an untouched committed page still writable through fallback");

    // Private read-only page inside the remembered block: PrivateRuns rejects it, VirtualQuery unlocks & restores RO.
    DWORD old = 0;
    VirtualProtect(block + 4 * page, page, PAGE_READONLY, &old);
    check(api.write_memory(block + 4 * page, &val1, sizeof val1) &&
              std::memcmp(block + 4 * page, &val1, sizeof val1) == 0 &&
              (page_protect(block + 4 * page) & 0xff) == PAGE_READONLY,
          "emf: private read-only page unlocked, written, restored");

    // Guard page inside the remembered block: refused, guard kept, second call still refused; spanning RW + guard too.
    VirtualProtect(block + 6 * page, page, PAGE_READWRITE | PAGE_GUARD, &old);
    check(!api.write_memory(block + 6 * page + 32, &val1, sizeof val1) && is_guard(block + 6 * page),
          "emf: guard page inside remembered run refused, guard stays");
    check(!api.write_memory(block + 6 * page + 32, &val1, sizeof val1) && is_guard(block + 6 * page),
          "emf: guard page second write still refused");
    check(!api.write_memory(block + 6 * page - 4, &val1, sizeof val1) && is_guard(block + 6 * page),
          "emf: write spanning RW into guard refused, guard stays");
    check(!api.write_memory(mid, block + 6 * page, sizeof val1) && is_guard(block + 6 * page),
          "emf: a guard on the source also stays");

    // Reuse the exact range with a dirtied copy-on-write section. Its working-set page
    // may now be RW and unshared, while its allocation is still MEM_MAPPED.
    HANDLE copy = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, static_cast<DWORD>(16 * page), nullptr);
    VirtualFree(block, 0, MEM_RELEASE);
    check(!api.write_memory(mid, &val1, sizeof val1), "emf: middle of freed remembered region refused");
    auto* replacement = static_cast<uint8_t*>(MapViewOfFileEx(copy, FILE_MAP_COPY, 0, 0, 16 * page, block));
    check(replacement == block, "emf: reoccupied the remembered allocation");
    if (replacement) {
        replacement[8 * page] = 19;
        check(!api.write_memory(mid, &val1, sizeof val1) && replacement[8 * page] == 19,
              "emf: stale run does not admit a modified copy-on-write view");
        UnmapViewOfFile(replacement);
    }
    CloseHandle(copy);

    // Simulate the stale thread-local bounds after an image loads at a former heap address.
    static volatile uint64_t data = 0;
    data = val1;
    kiln::pages::PrivateRuns stale;
    const auto address = reinterpret_cast<uintptr_t>(&data);
    stale.remember(address, address + sizeof data);
    check(!stale.read_write_now(address, address + sizeof data), "a dirty image data page is not private memory");

    // Unmapped (MEM_FREE) page never remembered.
    auto* unmapped = static_cast<uint8_t*>(VirtualAlloc(nullptr, page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    VirtualFree(unmapped, 0, MEM_RELEASE);
    check(is_free(unmapped) && !api.write_memory(unmapped, &val1, sizeof val1), "emf: unmapped page refused");

    // Mapped file view and executable image page and overflow.
    HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, static_cast<DWORD>(page), nullptr);
    auto* view = static_cast<uint8_t*>(MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, page));
    if (view) {
        view[0] = 1;
        check(!api.write_memory(view, &val1, sizeof val1), "emf: mapped view refused");
        UnmapViewOfFile(view);
    }
    CloseHandle(mapping);
    check(!api.write_memory(reinterpret_cast<void*>(&test_emf_write_memory), &val1, sizeof val1), "emf: image code page refused");
    check(!api.write_memory(reinterpret_cast<void*>(UINTPTR_MAX - 4), &val1, sizeof val1), "emf: overflowing range refused");
}

void test_set_res_write(size_t page) {
    const uint64_t val1 = 0xabcdef0123456789ull, val2 = 0x0102030405060708ull;
    auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    check(m != nullptr, "set: alloc 4 pages");
    if (!m) return;
    DWORD old = 0;
    uint32_t prot = 0;
    check(res::write(m, &val1, sizeof val1, prot) && std::memcmp(m, &val1, sizeof val1) == 0 && prot == PAGE_READWRITE,
          "set: RW write succeeds");

    VirtualProtect(m + page, page, PAGE_READONLY, &old);
    check(res::write(m + page, &val2, sizeof val2, prot) && std::memcmp(m + page, &val2, sizeof val2) == 0 &&
              prot == PAGE_READONLY && (page_protect(m + page) & 0xff) == PAGE_READONLY,
          "set: RO write succeeds and restores PAGE_READONLY");

    VirtualProtect(m + 2 * page, page, PAGE_READWRITE | PAGE_GUARD, &old);
    check(!res::write(m + 2 * page + 64, &val1, sizeof val1, prot) && is_guard(m + 2 * page),
          "set: guard page refused, guard stays");
    check(!res::write(m + 2 * page + 64, &val1, sizeof val1, prot) && is_guard(m + 2 * page),
          "set: guard page second call still refused");
    check(!res::write(m + 2 * page - 4, &val1, sizeof val1, prot) && is_guard(m + 2 * page) &&
              (page_protect(m + page) & 0xff) == PAGE_READONLY,
          "set: write spanning RO into guard refused, both protections restored");
    check(!res::write(m, m + 2 * page, sizeof val1, prot) && is_guard(m + 2 * page),
          "set: a guard on the source also stays");

    VirtualProtect(m + 3 * page, page, PAGE_NOACCESS, &old);
    check(!res::write(m + 3 * page, &val1, sizeof val1, prot) && (page_protect(m + 3 * page) & 0xff) == PAGE_NOACCESS,
          "set: no-access page refused and kept no-access");
    VirtualFree(m, 0, MEM_RELEASE);

    // Unmapped (MEM_FREE) page.
    auto* unmapped = static_cast<uint8_t*>(VirtualAlloc(nullptr, page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    VirtualFree(unmapped, 0, MEM_RELEASE);
    check(is_free(unmapped) && !res::write(unmapped, &val1, sizeof val1, prot), "set: unmapped page refused");

    // Address in the middle of a freed 16-page region.
    auto* freed = static_cast<uint8_t*>(VirtualAlloc(nullptr, 16 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    uint8_t* mid = freed + 8 * page;
    check(res::write(mid, &val1, sizeof val1, prot) && std::memcmp(mid, &val1, sizeof val1) == 0,
          "set: middle of 16-page block writable before free");
    VirtualFree(freed, 0, MEM_RELEASE);
    check(!res::write(mid, &val2, sizeof val2, prot), "set: middle of freed region refused");
    check(!res::write(reinterpret_cast<void*>(UINTPTR_MAX - 4), &val1, sizeof val1, prot), "set: overflowing range refused");
}

}  // namespace

int main() {
    SYSTEM_INFO si{};
    GetSystemInfo(&si);
    const size_t page = si.dwPageSize;
    test_ui_values_map_readable_span(page);
    test_emf_write_memory(page);
    test_set_res_write(page);
    std::printf("part1b_guards_win: %d checks, %d failures\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
