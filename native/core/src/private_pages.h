// SPDX-License-Identifier: MIT
// Page-level memory checks that never walk a large uniform region. VirtualQuery says how far a region of equal pages
// reaches and walks every page of it to tell: milliseconds in the game's large heap (0.55 ms idle / 3.7 ms with active
// reader threads in 343 MB on win1; 15.4 ms in 4 GB), too dear for checks made per edit, per resource or per step.
//
// Two O(1) primitives (Windows 10+):
//  - query_region(): QueryVirtualMemoryInformation(MemoryRegionInfo) queries the VAD directly (~0.2 us, no PTE walk)
//    for AllocationBase, RegionSize, and Private vs MappedImage/MappedDataFile. Falls back to unsupported where absent
//    (older OS, Wine without it, or host test stubs).
//  - query_pages_prot(): QueryWorkingSetEx asks about only the pages given (~0.3 us for 1 page, ~0.9 us for 16). If a
//    committed readable page was trimmed out of the working set (Valid == 0), touch_readable_page() soft-faults one
//    byte under SEH (restoring PAGE_GUARD if a guard page faults) and re-queries once.
//
// PrivateRuns keeps small per-thread remembered runs for the fallback path when query_region() is unavailable and for
// callers that only ask read_write_now().
#pragma once
#include <windows.h>
#include <psapi.h>

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>

namespace kiln::pages {

constexpr std::uintptr_t kPage = 0x1000;  // kiln-game-value: not a game value: the OS page size

struct RegionInfo {
    std::uintptr_t base = 0;
    std::size_t size = 0;
    bool is_private = false;
};

enum class RegionStatus : std::uint8_t { ok, free_or_invalid, unsupported };
enum class PageProtStatus : std::uint8_t { ok, invalid, unsupported };

namespace detail {

#ifdef _WIN32
// Matches Win32 WIN32_MEMORY_REGION_INFORMATION (memoryapi.h, Windows 10 1607+): 32 bytes on x64.
struct Win32RegionInfoRaw {
    void* allocation_base;
    ULONG allocation_protect;
    ULONG flags;  // bit 0: Private, bit 1: MappedDataFile, bit 2: MappedImage, bit 3: MappedPageFile, bit 4: MappedPhysical
    SIZE_T region_size;
    SIZE_T commit_size;
};
static_assert(sizeof(Win32RegionInfoRaw) == 32 || sizeof(void*) != 8);

using QueryVmInfoFn = BOOL(WINAPI*)(HANDLE, const void*, ULONG, void*, SIZE_T, PSIZE_T);

inline QueryVmInfoFn query_vm_info_fn() noexcept {
    static const QueryVmInfoFn fn = []() -> QueryVmInfoFn {
        HMODULE kb = GetModuleHandleW(L"kernelbase.dll");
        const auto p = kb ? reinterpret_cast<QueryVmInfoFn>(GetProcAddress(kb, "QueryVirtualMemoryInformation")) : nullptr;
        if (!p) return nullptr;
        // Self-probe once on our own code address (always a committed MEM_IMAGE allocation) to confirm the OS or Wine
        // genuinely implements MemoryRegionInfo and does not report image pages as private.
        Win32RegionInfoRaw probe{};
        SIZE_T ret = 0;
        if (!p(GetCurrentProcess(), reinterpret_cast<const void*>(&query_vm_info_fn), 0, &probe, sizeof probe, &ret) ||
            ret < sizeof probe || probe.region_size == 0 || (probe.flags & 1u) != 0)
            return nullptr;
        return p;
    }();
    return fn;
}

inline int guard_preserving_filter(const EXCEPTION_POINTERS* e) noexcept {
    const EXCEPTION_RECORD& r = *e->ExceptionRecord;
    if (r.ExceptionCode == STATUS_GUARD_PAGE_VIOLATION && r.NumberParameters >= 2) {
        auto* at = reinterpret_cast<void*>(r.ExceptionInformation[1]);
        MEMORY_BASIC_INFORMATION mbi{};
        DWORD old = 0;
        if (VirtualQuery(at, &mbi, sizeof mbi)) VirtualProtect(at, 1, mbi.Protect | PAGE_GUARD, &old);
    }
    return EXCEPTION_EXECUTE_HANDLER;
}

// Reads one byte at `addr` under SEH to bring a trimmed/demand-zero committed readable page into the working set.
// Any guard page that faults gets PAGE_GUARD restored immediately in the exception filter.
// noinline keeps the SEH frame separate from callers that hold C++ objects with destructors (/EHa).
__declspec(noinline) inline bool touch_one_byte_seh(std::uintptr_t addr) noexcept {
    if (!addr) return false;
    __try {
        volatile const unsigned char b = *reinterpret_cast<const volatile unsigned char*>(addr);
        (void)b;
        return true;
    } __except (guard_preserving_filter(GetExceptionInformation())) {
        return false;
    }
}
#endif

inline bool is_readable_protect(DWORD protect) noexcept {
    if (protect & (PAGE_GUARD | PAGE_NOACCESS)) return false;
    const DWORD p = protect & 0xff;
    return p == PAGE_READONLY || p == PAGE_READWRITE || p == PAGE_WRITECOPY || p == PAGE_EXECUTE_READ ||
           p == PAGE_EXECUTE_READWRITE || p == PAGE_EXECUTE_WRITECOPY;
}

}  // namespace detail

// O(1) VAD query for the allocation holding `addr` (no page-table walk).
inline RegionStatus query_region(std::uintptr_t addr, RegionInfo* out) noexcept {
    *out = {};
#ifdef _WIN32
    const auto fn = detail::query_vm_info_fn();
    if (!fn) return RegionStatus::unsupported;
    if (!addr) return RegionStatus::free_or_invalid;
    detail::Win32RegionInfoRaw raw{};
    SIZE_T ret = 0;
    // MemoryRegionInfo == 0 in WIN32_MEMORY_INFORMATION_CLASS.
    if (fn(GetCurrentProcess(), reinterpret_cast<const void*>(addr), 0, &raw, sizeof raw, &ret)) {
        if (ret < sizeof raw || raw.region_size == 0) return RegionStatus::unsupported;
        out->base = reinterpret_cast<std::uintptr_t>(raw.allocation_base);
        out->size = static_cast<std::size_t>(raw.region_size);
        constexpr ULONG kNonPrivate = 0x1Eu;  // MappedDataFile | MappedImage | MappedPageFile | MappedPhysical
        out->is_private = (raw.flags & 1u) != 0 && (raw.flags & kNonPrivate) == 0;
        return RegionStatus::ok;
    }
    const DWORD err = GetLastError();
    if (err == ERROR_CALL_NOT_IMPLEMENTED || err == ERROR_INVALID_FUNCTION || err == ERROR_NOT_SUPPORTED)
        return RegionStatus::unsupported;
    return RegionStatus::free_or_invalid;
#else
    (void)addr;
    return RegionStatus::unsupported;
#endif
}

// Queries live Win32 protection and Shared flag for `count` contiguous pages (1..32) starting at page-aligned
// `first_page`. If `allow_touch` is true and any page reports Valid == 0 (e.g. trimmed to standby), touches one byte
// under SEH (preserving PAGE_GUARD) and re-queries once.
// Returns:
//   - ok: all pages are committed and resident; out_prot / out_shared populated.
//   - invalid: a page is unmapped, uncommitted, guard, no-access, or not resident (when allow_touch == false).
//   - unsupported: QueryWorkingSetEx failed or returned no attributes after a successful read (e.g. Wine or host stubs).
inline PageProtStatus query_pages_prot(std::uintptr_t first_page, std::size_t count, DWORD* out_prot, bool* out_shared,
                                       bool allow_touch = true) noexcept {
    if (!first_page || count == 0 || count > 32) return PageProtStatus::invalid;
    std::array<PSAPI_WORKING_SET_EX_INFORMATION, 32> pages{};
    for (std::size_t i = 0; i < count; ++i)
        pages[i] = {reinterpret_cast<void*>(first_page + i * kPage), {}};
    if (!QueryWorkingSetEx(GetCurrentProcess(), pages.data(), static_cast<DWORD>(count * sizeof pages[0])))
        return PageProtStatus::unsupported;
    bool need_retry = false;
    for (std::size_t i = 0; i < count; ++i) {
        if (pages[i].VirtualAttributes.Valid) continue;
#ifdef _WIN32
        if (!allow_touch) return PageProtStatus::invalid;
        if (!detail::touch_one_byte_seh(first_page + i * kPage)) return PageProtStatus::invalid;
        need_retry = true;
#else
        (void)allow_touch;
        return PageProtStatus::unsupported;
#endif
    }
    if (need_retry) {
        for (std::size_t i = 0; i < count; ++i)
            pages[i] = {reinterpret_cast<void*>(first_page + i * kPage), {}};
        if (!QueryWorkingSetEx(GetCurrentProcess(), pages.data(), static_cast<DWORD>(count * sizeof pages[0])))
            return PageProtStatus::unsupported;
    }
    for (std::size_t i = 0; i < count; ++i) {
        const auto& now = pages[i].VirtualAttributes;
        if (!now.Valid || now.Win32Protection == 0)
            return allow_touch ? PageProtStatus::unsupported : PageProtStatus::invalid;
        if (out_prot) out_prot[i] = static_cast<DWORD>(now.Win32Protection);
        if (out_shared) out_shared[i] = now.Shared != 0;
    }
    return PageProtStatus::ok;
}

// Every page of [address, address + size) is committed and readable (no PAGE_GUARD, no PAGE_NOACCESS), without
// VirtualQuery walking a large uniform region. Falls back to VirtualQuery only when QueryWorkingSetEx is unsupported.
inline bool committed_readable_now(std::uintptr_t address, std::size_t size) noexcept {
    if (!size) return true;
    if (!address || size > UINTPTR_MAX - address) return false;
    const std::uintptr_t end = address + size;
    const std::uintptr_t first = address & ~(kPage - 1);
    const std::uintptr_t last_page = (end - 1) & ~(kPage - 1);
    const std::size_t total_pages = (last_page - first) / kPage + 1;
    std::array<DWORD, 32> prots{};
    for (std::size_t done = 0; done < total_pages;) {
        const std::size_t n = (std::min)(total_pages - done, prots.size());
        const std::uintptr_t batch_base = first + done * kPage;
        const PageProtStatus ps = query_pages_prot(batch_base, n, prots.data(), nullptr, /*allow_touch=*/true);
        if (ps == PageProtStatus::invalid) return false;
        if (ps == PageProtStatus::unsupported) {
            std::uintptr_t cursor = batch_base < address ? address : batch_base;
            while (cursor < end) {
                MEMORY_BASIC_INFORMATION info{};
                if (!VirtualQuery(reinterpret_cast<const void*>(cursor), &info, sizeof info)) return false;
                if (info.State != MEM_COMMIT || !detail::is_readable_protect(info.Protect)) return false;
                const auto region = reinterpret_cast<std::uintptr_t>(info.BaseAddress);
                if (info.RegionSize > UINTPTR_MAX - region) return false;
                const std::uintptr_t region_end = region + info.RegionSize;
                if (cursor < region || cursor >= region_end) return false;
                cursor = region_end < end ? region_end : end;
            }
            return true;
        }
        for (std::size_t i = 0; i < n; ++i)
            if (!detail::is_readable_protect(prots[i])) return false;
        done += n;
    }
    return true;
}

class PrivateRuns {
public:
    // VirtualQuery found [lo, hi) committed, private: its end is the region's, lo the page or allocation base.
    void remember(std::uintptr_t lo, std::uintptr_t hi) noexcept {
        if (hi <= lo) return;
        for (Run& r : runs_)
            if (r.hi && r.lo <= hi && lo <= r.hi) {
                r.lo = (std::min)(r.lo, lo);
                r.hi = (std::max)(r.hi, hi);
                return;
            }
        runs_[next_++ % runs_.size()] = {lo, hi};
    }

    void drop(std::uintptr_t addr) noexcept {
        for (Run& r : runs_)
            if (r.hi && addr >= r.lo && addr < r.hi) r = {};
    }

    void clear() noexcept {
        runs_ = {};
        next_ = 0;
    }

    // Returns the remembered range's end (> hi) if [lo, hi) lies inside one remembered private run, else 0.
    std::uintptr_t find_end(std::uintptr_t lo, std::uintptr_t hi) const noexcept {
        if (hi <= lo) return 0;
        for (const Run& r : runs_)
            if (r.hi && lo >= r.lo && hi <= r.hi) return r.hi;
        return 0;
    }

    // Every page of [lo, hi) lies in one remembered run (or live private VAD) and is, now, in the working set,
    // read-write and not shared (or confirmed private by query_region).
    bool read_write_now(std::uintptr_t lo, std::uintptr_t hi) const noexcept {
        if (hi <= lo) return false;
        RegionInfo ri{};
        const RegionStatus rs = query_region(lo, &ri);
        bool live_private = false;
        if (rs == RegionStatus::ok) {
            if (!ri.is_private || hi > ri.base + ri.size) return false;
            live_private = true;
        } else if (rs == RegionStatus::free_or_invalid) {
            return false;
        } else if (!find_end(lo, hi)) {
            return false;
        }
        std::array<PSAPI_WORKING_SET_EX_INFORMATION, 32> pages{};
        for (std::uintptr_t at = lo & ~(kPage - 1); at < hi;) {
            DWORD n = 0;
            for (; n < pages.size() && at < hi; ++n, at += kPage) pages[n] = {reinterpret_cast<void*>(at), {}};
            if (!QueryWorkingSetEx(GetCurrentProcess(), pages.data(), n * static_cast<DWORD>(sizeof pages[0]))) return false;
            for (DWORD i = 0; i < n; ++i) {
                const auto& now = pages[i].VirtualAttributes;
                if (!now.Valid || now.Win32Protection != PAGE_READWRITE || (!live_private && now.Shared)) return false;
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
