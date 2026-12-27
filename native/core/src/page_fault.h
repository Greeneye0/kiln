// SPDX-License-Identifier: MIT
// gate: binder raw (fault path of guarded copies, restoring the protection Windows cleared on the faulting page)
// SEH filter for leaf loads/stores. A protection change can race a prior check. Windows
// clears PAGE_GUARD before raising the exception, so rearm the faulting page before returning.
#pragma once
#include <windows.h>

namespace kiln::pages {

inline int memory_fault(const EXCEPTION_POINTERS* exception) noexcept {
    const EXCEPTION_RECORD& r = *exception->ExceptionRecord;
    if (r.ExceptionCode == STATUS_GUARD_PAGE_VIOLATION && r.NumberParameters >= 2) {
        auto* at = reinterpret_cast<void*>(r.ExceptionInformation[1]);
        MEMORY_BASIC_INFORMATION mbi{};
        DWORD old = 0;
        if (VirtualQuery(at, &mbi, sizeof mbi) && mbi.State == MEM_COMMIT && !(mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS)))
            VirtualProtect(at, 1, mbi.Protect | PAGE_GUARD, &old);
    }
    return r.ExceptionCode == EXCEPTION_ACCESS_VIOLATION || r.ExceptionCode == EXCEPTION_IN_PAGE_ERROR ||
           r.ExceptionCode == EXCEPTION_DATATYPE_MISALIGNMENT || r.ExceptionCode == STATUS_GUARD_PAGE_VIOLATION
               ? EXCEPTION_EXECUTE_HANDLER
               : EXCEPTION_CONTINUE_SEARCH;
}

}  // namespace kiln::pages
