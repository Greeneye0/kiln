// SPDX-License-Identifier: MIT
// Inspect the protection without consuming a stack guard. Do not infer a refusal from
// a working-set miss. Even committed, readable memory can be cold or trimmed.
#pragma once
#include <windows.h>
#ifdef _WIN32
#include <psapi.h>
#endif
#include <cstdint>

namespace kiln::pages {

// Returns the number of bytes from at covered by this answer, or zero for a hole.
// A caller still needs SEH around the access itself.
inline size_t protection_at(uintptr_t at, DWORD& protection) noexcept {
    const auto p = reinterpret_cast<void*>(at);
#ifdef _WIN32
    PSAPI_WORKING_SET_EX_INFORMATION page{p, {}};
    if (QueryWorkingSetEx(GetCurrentProcess(), &page, sizeof page) && page.VirtualAttributes.Valid &&
        page.VirtualAttributes.Win32Protection) {
        constexpr uintptr_t kPage = 0x1000;  // kiln-game-value: not a game value: the OS page size
        protection = page.VirtualAttributes.Win32Protection;
        return kPage - (at & (kPage - 1));
    }
#endif
    MEMORY_BASIC_INFORMATION region{};
    if (!VirtualQuery(p, &region, sizeof region) || region.State != MEM_COMMIT) return 0;
    const auto base = reinterpret_cast<uintptr_t>(region.BaseAddress);
    if (at < base || at - base >= region.RegionSize) return 0;
    protection = region.Protect;
    return region.RegionSize - (at - base);
}

}  // namespace kiln::pages
