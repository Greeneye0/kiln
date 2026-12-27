// SPDX-License-Identifier: MIT
// Run the real batch and Windows protection calls. Force a page change at the unlock
// boundary in this executable alone, never in the benchmark or the service.
#include <windows.h>
#include <cstdio>
#include <cstdint>

namespace {
enum class Change { BeforeUnlock, AfterUnlock, LateGuard };
Change change;
uint8_t* middle;
size_t page_bytes;
bool injected;

BOOL WINAPI protect(void* at, SIZE_T bytes, DWORD protection, DWORD* old) {
    if (protection != PAGE_READWRITE || at != middle - page_bytes || bytes != 3 * page_bytes || injected)
        return VirtualProtect(at, bytes, protection, old);
    if (change == Change::BeforeUnlock) injected = VirtualFree(middle, page_bytes, MEM_DECOMMIT);
    const auto ok = VirtualProtect(at, bytes, protection, old);
    if (ok && change == Change::AfterUnlock) injected = VirtualFree(middle, page_bytes, MEM_DECOMMIT);
    if (ok && change == Change::LateGuard) {
        DWORD prev = 0;
        injected = VirtualProtect(middle, page_bytes, PAGE_READWRITE | PAGE_GUARD, &prev);
    }
    return ok;
}
}  // namespace

#define VirtualProtect protect
#include "../game.cpp"
#undef VirtualProtect

namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
void logf(int, const char*, ...) {}
PhaseTimer::PhaseTimer(Phase p) : p_(p), outer_(PH_COUNT), t0_(0) {}
PhaseTimer::~PhaseTimer() = default;
}  // namespace kc

int main() {
    SYSTEM_INFO info{};
    GetSystemInfo(&info);
    const size_t page = page_bytes = info.dwPageSize;
    int failures = 0;
    for (auto kind : {Change::BeforeUnlock, Change::AfterUnlock, Change::LateGuard}) {
        auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 5 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        if (!m) return 2;
        std::memset(m, 0, 5 * page);
        DWORD old = 0;
        if (!VirtualProtect(m, 5 * page, PAGE_READONLY, &old)) return 2;
        middle = m + page;
        change = kind;
        injected = false;
        std::vector<kc::Write> writes;
        for (int i : {0, 1, 2, 4}) writes.push_back({reinterpret_cast<uintptr_t>(m + i * page), 1, {42}});
        const auto s0 = kc::write_stats();
        uintptr_t failed = 0;
        const size_t done = kc::write_batch(writes, &failed);
        const auto s = kc::write_stats();
        auto protection = [&](size_t i) {
            MEMORY_BASIC_INFORMATION mbi{};
            return VirtualQuery(m + i * page, &mbi, sizeof mbi) ? mbi.Protect : 0;
        };
        const bool before = kind == Change::BeforeUnlock;
        const bool ok = injected && done == (before ? 1u : 3u) && failed == writes[before ? 0 : 1].addr &&
                        s.unprotected - s0.unprotected == done && s.direct == s0.direct && s.refused == s0.refused &&
                        s.protect_calls - s0.protect_calls == (before ? 1u : 2u) &&
                        protection(0) == PAGE_READONLY && protection(2) == PAGE_READONLY && protection(4) == PAGE_READONLY &&
                        (kind != Change::LateGuard || protection(1) == (PAGE_READONLY | PAGE_GUARD)) &&
                        m[0] == (before ? 0 : 42) && m[2 * page] == m[0] && m[4 * page] == 42;
        std::printf("%s %s: injected=%d done=%zu first=%lld pairs=%llu protections=%lx/%lx/%lx\n",
                    ok ? "PASS" : "FAIL", before ? "unlock failure" : kind == Change::LateGuard ? "late guard" : "copy fault",
                    injected, done, static_cast<long long>(failed - writes[0].addr), s.protect_calls - s0.protect_calls,
                    protection(0), protection(1), protection(2));
        if (!ok) ++failures;
        VirtualFree(m, 0, MEM_RELEASE);
    }
    return failures ? 1 : 0;
}
