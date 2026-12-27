// SPDX-License-Identifier: MIT
// gate: binder raw (shared page classification for guarded reads and writes, using only Win32 allocation metadata)
// Whether a range of heap memory is private, read-write memory now, asked about its own pages. VirtualQuery says how far
// a region of equal pages reaches and walks every page of it to tell: milliseconds in the game's large heap (0.55 ms in
// 344 MB, 5.3 ms in 2.5 GB; services/raw_read_path.h), too dear for a check made per step or per call.
// Remembered bounds are only hints. QueryWorkingSetEx tells the protection but a dirty copy-on-write page in an image
// or mapping can also be RW and unshared. MemoryRegionInfo checks the allocation that owns the range now, even if a
// different thread released and reused it. "No" means "ask VirtualQuery", not "refused". One object per thread.
#pragma once
#include <windows.h>
#include <psapi.h>

#include <algorithm>
#include <array>
#include <bit>
#include <cstddef>
#include <cstdint>

namespace kiln::pages {

#ifdef _WIN32
// Resolve outside the engine's write gate. Older systems and some Wine versions lack this query.
inline const auto query_region = std::bit_cast<decltype(&QueryVirtualMemoryInformation)>(
    GetProcAddress(GetModuleHandleW(L"kernelbase.dll"), "QueryVirtualMemoryInformation"));
#endif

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
#ifdef _WIN32
        WIN32_MEMORY_REGION_INFORMATION region{};
        if (!query_region || !query_region(GetCurrentProcess(), reinterpret_cast<const void*>(lo), MemoryRegionInfo,
                                           &region, sizeof region, nullptr) || !region.Private) return false;
        const auto base = reinterpret_cast<std::uintptr_t>(region.AllocationBase);
        if (lo < base || hi - base > region.RegionSize) return false;
#else
        return false;  // host conformance tests have only a VirtualQuery stand-in
#endif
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

// Live VAD check for [lo, hi): returns the exclusive end of the single MEM_PRIVATE allocation covering [lo, hi), or 0
// when the query is absent, the range is free/non-private (image or file mapping), or it straddles two allocations.
// 0 means "fall back to VirtualQuery", never "refused".
inline std::uintptr_t private_allocation_end(std::uintptr_t lo, std::uintptr_t hi) noexcept {
    if (!lo || hi <= lo) return 0;
#ifdef _WIN32
    WIN32_MEMORY_REGION_INFORMATION region{};
    if (!query_region || !query_region(GetCurrentProcess(), reinterpret_cast<const void*>(lo), MemoryRegionInfo,
                                       &region, sizeof region, nullptr))
        return 0;
    if (!region.Private || region.MappedDataFile || region.MappedImage || region.MappedPageFile ||
        region.MappedPhysical || region.RegionSize == 0)
        return 0;
    const auto base = reinterpret_cast<std::uintptr_t>(region.AllocationBase);
    if (lo < base || region.RegionSize > UINTPTR_MAX - base || hi > base + region.RegionSize) return 0;
    return base + region.RegionSize;
#else
    return 0;
#endif
}

// Live working-set protection query for `count` contiguous pages (1..32) starting at page-aligned `first_page`.
// Never touches any page (so never consumes PAGE_GUARD). Returns false when any page is outside the working set
// (cold/trimmed, guard, no-access, uncommitted) or QueryWorkingSetEx is unavailable: false means "fall back to
// VirtualQuery", never "refused".
inline bool resident_pages_prot(std::uintptr_t first_page, std::size_t count, DWORD* out_prot,
                                bool* out_shared = nullptr) noexcept {
    if (!first_page || count == 0 || count > 32) return false;
    constexpr std::uintptr_t kPage = 0x1000;  // kiln-game-value: not a game value: the OS page size
    std::array<PSAPI_WORKING_SET_EX_INFORMATION, 32> pages{};
    for (std::size_t i = 0; i < count; ++i)
        pages[i] = {reinterpret_cast<void*>(first_page + i * kPage), {}};
    if (!QueryWorkingSetEx(GetCurrentProcess(), pages.data(), static_cast<DWORD>(count * sizeof pages[0]))) return false;
    for (std::size_t i = 0; i < count; ++i) {
        const auto& now = pages[i].VirtualAttributes;
        if (!now.Valid || now.Win32Protection == 0) return false;
        if (out_prot) out_prot[i] = static_cast<DWORD>(now.Win32Protection);
        if (out_shared) out_shared[i] = now.Shared != 0;
    }
    return true;
}

}  // namespace kiln::pages
