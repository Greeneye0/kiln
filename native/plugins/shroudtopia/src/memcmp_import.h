// SPDX-License-Identifier: MIT
#pragma once
#include "../../compat/mod_import.h"

namespace kshroud::original {
template<class Read, class Write>
size_t patch_memcmp(uint8_t* image, size_t size, uintptr_t shim, Read copy, Write write) {
    return kcompat::mod_import(image, size, "memcmp", shim, copy, write);
}
} // namespace kshroud::original
