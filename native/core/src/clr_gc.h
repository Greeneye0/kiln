// SPDX-License-Identifier: MIT
#pragma once
#include <windows.h>

#include <cwchar>

namespace kiln::clr {

// The GC reserves the address space for its whole heap when it starts (Kiln.Host.runtimeconfig.json's
// System.GC.RegionRange: 16 GB), and .NET does not start where that is refused: under a virtual memory limit
// (ulimit -v, systemd LimitAS=) on a server under Wine. The game takes its own address space after this, from what is
// left: a range is taken only where 16 GB stay free beside it. Else a smaller one goes into DOTNET_GCRegionRange, down to
// the 2.5 GB that 0.2.0-dev.33.28 reserved, so a server that started then still does, with the same room for the game.
// An admin's own value stays. Call it right before .NET starts. Returns the range it set, 0 when it set none.
inline unsigned long long fit_gc_region_range() {
    constexpr unsigned long long kGb = 1ull << 30;
    if (GetEnvironmentVariableW(L"DOTNET_GCRegionRange", nullptr, 0)) return 0;
    constexpr unsigned long long kForTheGame = 16 * kGb;
    unsigned long long fit = 5 * kGb / 2;
    for (const unsigned long long range : {16 * kGb, 8 * kGb, 4 * kGb}) {
        void* both = VirtualAlloc(nullptr, range + kForTheGame, MEM_RESERVE, PAGE_NOACCESS);
        if (!both) continue;
        VirtualFree(both, 0, MEM_RELEASE);
        if (range == 16 * kGb) return 0;  // the runtimeconfig's own
        fit = range;
        break;
    }
    wchar_t hex[24];
    std::swprintf(hex, 24, L"0x%llx", fit);  // .NET reads these variables as hexadecimal
    SetEnvironmentVariableW(L"DOTNET_GCRegionRange", hex);
    return fit;
}

}  // namespace kiln::clr
