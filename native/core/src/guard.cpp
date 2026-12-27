// SPDX-License-Identifier: MIT
// Each function holds no C++ objects with destructors, as __try requires. A caught fault also writes a crash report
// (crash.cpp) before the caller disables the consumer.
#include "guard.h"

#include <intrin.h>

#include <cstdint>

#include "crash.h"
#include "page_fault.h"
#include "private_pages.h"

namespace kiln::guard {

bool tick(KilnTickFn fn, const KilnTickInfo* info, void* user, unsigned long* code) {
    crash::Capture cap{};
    __try {
        fn(info, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, code)) {
        crash::report(cap, "tick subscriber", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool task(KilnTaskFn fn, void* user, unsigned long* code) {
    crash::Capture cap{};
    __try {
        fn(user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, code)) {
        crash::report(cap, "posted task", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool log_line(KilnLogLineFn fn, int32_t level, KilnStr text, void* user, unsigned long* code) {
    crash::Capture cap{};
    __try {
        fn(level, text, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, code)) {
        crash::report(cap, "game-log subscriber", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool plugin_main(KilnPluginMainFn fn, const KilnApi* api, KilnOwner owner, KilnPluginInfo* info, KilnResult* result,
                 unsigned long* code) {
    crash::Capture cap{};
    __try {
        *result = fn(api, owner, info);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, code)) {
        crash::report(cap, "plugin entry point", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool copy(void* dst, uintptr_t src, size_t n) {
    if (!src) return false;
    __try {
        __movsb(static_cast<unsigned char*>(dst), reinterpret_cast<const unsigned char*>(src), n);
        return true;
    } __except (pages::memory_fault(GetExceptionInformation())) {
        return false;
    }
}

bool readable_span(uintptr_t start, size_t bytes) {
    if (!start || !bytes || start > UINTPTR_MAX - bytes) return false;
    // The map requires a single region. Two readable pages may belong to
    // different allocations or have different protections.
    static thread_local pages::PrivateRuns known;
    if (known.read_write_now(start, start + bytes)) return true;
    MEMORY_BASIC_INFORMATION m{};
    constexpr DWORD readable = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY |
                               PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    if (!VirtualQuery(reinterpret_cast<const void*>(start), &m, sizeof m) || m.State != MEM_COMMIT ||
        (m.Protect & PAGE_GUARD) || !(m.Protect & readable)) return false;
    const auto base = reinterpret_cast<uintptr_t>(m.BaseAddress);
    if (base > start || m.RegionSize > UINTPTR_MAX - base || start + bytes > base + m.RegionSize) return false;
    if (m.Type == MEM_PRIVATE && m.Protect == PAGE_READWRITE) known.remember(base, base + m.RegionSize);
    return true;
}

}  // namespace kiln::guard

