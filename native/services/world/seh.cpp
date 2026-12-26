// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: the Gate's frame back-end and frame kind; component reads, tracked writes, CAS, programs and wraps are its engine side: gate_frame.h)
// Structured-exception guards around calls into consumer callbacks and raw memory reads/writes. Cataloged game
// function invocations are SEH-guarded inside kiln.gate.functions. Each frame holds no C++ object with a destructor,
// as __try requires.
#include <windows.h>

#include "wraps.h"

namespace kw {

bool seh_each(KilnProgramEachFn fn, KilnProgramCtx* ctx, uint64_t* iter, KilnEntity e, void* user,
              unsigned long* code) {
    __try {
        fn(ctx, iter, e, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_update(KilnProgramUpdateFn fn, KilnProgramCtx* ctx, void* user, unsigned long* code) {
    __try {
        fn(ctx, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_teleport_cb(KilnTeleportFn fn, const KilnTeleportResult* r, void* user, unsigned long* code) {
    __try {
        fn(r, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Kiln's own code that reads game memory raw (a client world's name maps, its program table's count and entries, since
// 0.2.0-dev.29): a fault there ends the call and is reported. Objects of fn's own frames are not destroyed on a fault
// (a leak on a path that switches the feature off).
bool seh_call(void (*fn)(void*), void* ctx, unsigned long* code) {
    __try {
        fn(ctx);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

namespace {
DWORD capture_seh_fault(EXCEPTION_POINTERS* ep, SehFault* out) {
    if (out) {
        *out = SehFault{};
        if (ep && ep->ExceptionRecord) {
            const auto* rec = ep->ExceptionRecord;
            out->code = rec->ExceptionCode;
            out->rip = reinterpret_cast<uintptr_t>(rec->ExceptionAddress);
            if ((rec->ExceptionCode == EXCEPTION_ACCESS_VIOLATION ||
                 rec->ExceptionCode == EXCEPTION_IN_PAGE_ERROR) &&
                rec->NumberParameters >= 2) {
                out->has_access = true;
                out->access_kind = static_cast<uint32_t>(rec->ExceptionInformation[0]);
                out->access_addr = static_cast<uintptr_t>(rec->ExceptionInformation[1]);
            }
        }
    }
    return EXCEPTION_EXECUTE_HANDLER;
}
}  // namespace

bool seh_call_detail(void (*fn)(void*), void* ctx, SehFault* fault) {
    __try {
        fn(ctx);
        return true;
    } __except (capture_seh_fault(GetExceptionInformation(), fault)) {
        return false;
    }
}

bool seh_read_u64(uintptr_t address, uint64_t* out) {
    __try {
        *out = *reinterpret_cast<const volatile uint64_t*>(address);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_copy(void* out, const void* source, size_t size) {
    __try { std::memcpy(out,source,size); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

// ---- program wraps (wraps.cpp) ----
bool seh_wrap_stage(KilnWrapStageFn f, KilnGameSlice* slice, void* user, unsigned long* code) {
    __try {
        f(slice, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_cas_ptr(uintptr_t address, uintptr_t expected, uintptr_t desired, uintptr_t* seen) {
    __try {
        *seen = static_cast<uintptr_t>(InterlockedCompareExchange64(reinterpret_cast<volatile LONG64*>(address),
                                                                    static_cast<LONG64>(desired), static_cast<LONG64>(expected)));
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ---- tracked writes (writes.cpp) ----
bool seh_write_change(KilnWorldChangeFn f, uint32_t entity, void* data, uint32_t size, void* user, bool* accepted,
                      unsigned long* code) {
    __try {
        *accepted = f(entity, data, size, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        *accepted = false;
        return false;
    }
}

bool seh_write_cb(KilnWorldWriteFn f, const KilnWorldWriteResult* result, void* user, unsigned long* code) {
    __try {
        f(result, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

}  // namespace kw
