// SPDX-License-Identifier: MIT
// gate: binder frame worldState (kiln.queries: per-frame reads of live state, the Gate's frame views; the game's water writes, since 0.2.0-dev.32.17)
// No frame here holds a C++ object with a destructor, as __try requires.
#include <windows.h>

#include <cstring>

#include "seh.h"

namespace kq {

bool seh_copy(uintptr_t address, void* out, size_t n) {
    if (address < 0x10000) return false;
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(address), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_write(uintptr_t address, const void* in, size_t n) {
    if (address < 0x10000) return false;
    __try {
        std::memcpy(reinterpret_cast<void*>(address), in, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

}  // namespace kq
