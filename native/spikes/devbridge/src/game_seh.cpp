// SPDX-License-Identifier: MIT
// See game_seh.h.
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <cstring>

#include "game_seh.h"

namespace kiln::devbridge::game {

bool seh_read(uintptr_t address, void* out, size_t n) {
    if (!address || !out) return false;
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(address), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_post_character(uintptr_t fn, void* ui, uint16_t slot, bool* queued) {
    __try {
        *queued = reinterpret_cast<bool (*)(void*, uint32_t, uint16_t)>(fn)(ui, 0u, slot);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_post_slot(uintptr_t fn, void* ui, uint16_t slot, bool* queued) {
    __try {
        *queued = reinterpret_cast<bool (*)(void*, uint16_t)>(fn)(ui, slot);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_post_area(uintptr_t fn, void* ui, uint8_t area, bool* queued) {
    __try {
        *queued = reinterpret_cast<bool (*)(void*, uint8_t)>(fn)(ui, area);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_post_start(uintptr_t fn, void* ui, bool* queued) {
    __try {
        *queued = reinterpret_cast<bool (*)(void*)>(fn)(ui);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

}  // namespace kiln::devbridge::game
