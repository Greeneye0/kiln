// SPDX-License-Identifier: MIT
// Whether a range of heap memory is private, read-write memory now, asked about its own pages. VirtualQuery says how far
// a region of equal pages reaches and walks every page of it to tell: milliseconds in the game's large heap (0.55 ms in
// 344 MB, 5.3 ms in 2.5 GB; services/raw_read_path.h), too dear for a check made per step or per call.
// QueryWorkingSetEx asks about the pages given, whatever lies around them. It does not tell private memory from mapped or
// image memory, so that one answer is remembered, from the caller's own VirtualQuery. A guard, no-access, read-only,
// decommitted, mapped or image page is never answered yes: it is not in the working set, has another protection or is
// shared. "No" means "ask VirtualQuery", not "refused". One object per thread.
#pragma once
#include <windows.h>
#include <psapi.h>

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>

namespace kiln::pages {

class PrivateRuns {
public:
    // VirtualQuery found [lo, hi) committed, private, read-write: its end is the region's, lo the page asked.
    void remember(std::uintptr_t lo, std::uintptr_t hi) noexcept {
        for (Run& r : runs_)
            if (r.hi == hi) return void(r.lo = (std::min)(r.lo, lo));  // the same region, asked at another of its pages
        runs_[next_++ % runs_.size()] = {lo, hi};
    }

    // Every page of [lo, hi) lies in one remembered run and is, now, in the working set, read-write and not shared.
    bool read_write_now(std::uintptr_t lo, std::uintptr_t hi) const noexcept {
        if (hi <= lo || std::none_of(runs_.begin(), runs_.end(), [&](const Run& r) { return lo >= r.lo && hi <= r.hi; }))
            return false;
        constexpr std::uintptr_t kPage = 0x1000;  // kiln-game-value: not a game value: the OS page size
        std::array<PSAPI_WORKING_SET_EX_INFORMATION, 32> pages{};
        for (std::uintptr_t at = lo & ~(kPage - 1); at < hi;) {
            DWORD n = 0;
            for (; n < pages.size() && at < hi; ++n, at += kPage) pages[n] = {reinterpret_cast<void*>(at), {}};
            if (!QueryWorkingSetEx(GetCurrentProcess(), pages.data(), n * static_cast<DWORD>(sizeof pages[0]))) return false;
            for (DWORD i = 0; i < n; ++i) {
                const auto& now = pages[i].VirtualAttributes;
                if (!now.Valid || now.Win32Protection != PAGE_READWRITE || now.Shared) return false;
            }
        }
        return true;
    }

private:
    struct Run { std::uintptr_t lo = 0, hi = 0; };
    std::array<Run, 8> runs_{};
    std::size_t next_ = 0;
};

}  // namespace kiln::pages
