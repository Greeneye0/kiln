// SPDX-License-Identifier: MIT
// Each function holds no C++ objects with destructors, as __try requires. A caught fault also writes a crash report
// (crash.cpp) before the caller disables the consumer.
#include "guard.h"

#include <intrin.h>

#include <cstdint>

#include "crash.h"

namespace kiln::guard {

namespace {
// A fault on a guard page takes the guard away: put it back, so a wrong pointer into a stack guard leaves it intact.
int memory_fault(const EXCEPTION_POINTERS* e) noexcept {
    const EXCEPTION_RECORD& r = *e->ExceptionRecord;
    if (r.ExceptionCode == STATUS_GUARD_PAGE_VIOLATION && r.NumberParameters >= 2) {
        auto* at = reinterpret_cast<void*>(r.ExceptionInformation[1]);
        MEMORY_BASIC_INFORMATION mbi{};
        DWORD old = 0;
        if (VirtualQuery(at, &mbi, sizeof mbi)) VirtualProtect(at, 1, mbi.Protect | PAGE_GUARD, &old);
    }
    return EXCEPTION_EXECUTE_HANDLER;
}
}  // namespace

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
    } __except (memory_fault(GetExceptionInformation())) {
        return false;
    }
}

bool readable_span(uintptr_t start, size_t bytes) {
    if (!start || !bytes || start > UINTPTR_MAX - bytes) return false;
    constexpr uintptr_t kPage = 0x1000;  // kiln-game-value: not a game value: the OS page size
    uint8_t byte = 0;
    for (uintptr_t at = start; at < start + bytes; at = (at | (kPage - 1)) + 1)
        if (!copy(&byte, at, 1)) return false;
    return true;
}

}  // namespace kiln::guard

