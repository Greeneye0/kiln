// SPDX-License-Identifier: MIT
// Host-only stand-in for core/src/private_pages.h in the conformance binaries: QueryWorkingSetEx knows nothing here, so
// api_hooks.cpp asks VirtualQuery (windows.h beside this file) every time.
#pragma once
#include "windows.h"

struct PSAPI_WORKING_SET_EX_INFORMATION {
    void *VirtualAddress;
    struct {
        unsigned Valid : 1, Shared : 1, Win32Protection : 11;
    } VirtualAttributes;
};
inline void *GetCurrentProcess() { return nullptr; }
inline BOOL QueryWorkingSetEx(void *, void *, DWORD) { return 0; }
