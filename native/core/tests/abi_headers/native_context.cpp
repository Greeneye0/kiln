// SPDX-License-Identifier: MIT
// Build the actual sample with the current SDK, then supply only the 33.x prefix.
#include <cstdio>
#include <cstring>
#include "kiln_native.h"
#ifndef _WIN32
#define __declspec(x)
#endif
#include "../../../samples/native-mod/mod.cpp"

int main() {
    static unsigned logs;
    KilnApi api{};
    api.log = [](KilnOwner, int32_t, KilnStr) { ++logs; };
    KilnNativeContext full{};
    full.api = &api;
    full.abi_version = KILN_NATIVE_ABI_VERSION;
    full.id = full.version = full.config_dir = {"sample", 6};
    full.size = 128;
    alignas(KilnNativeContext) unsigned char prefix[128];
    std::memcpy(prefix, &full, sizeof prefix);
    const auto* old = reinterpret_cast<const KilnNativeContext*>(prefix);
    const int result = kiln_native_init(old);
    if (result != KILN_NATIVE_INIT_OK || logs != 1 || KILN_NATIVE_CONTEXT_HAS(old, generation)) {
        std::fprintf(stderr, "FAIL native sample on a 128-byte context: init=%d logs=%u\n", result, logs);
        return 1;
    }
    full.size = 127;
    if (kiln_native_init(&full) != KILN_NATIVE_INIT_UNSUPPORTED || logs != 1) return 1;
    if (kiln_native_init(nullptr) != KILN_NATIVE_INIT_UNSUPPORTED) return 1;
    full.size = sizeof full;
    full.abi_version = 0;
    if (kiln_native_init(&full) != KILN_NATIVE_INIT_UNSUPPORTED) return 1;
    full.abi_version = KILN_NATIVE_ABI_VERSION;
    full.api = nullptr;
    if (kiln_native_init(&full) != KILN_NATIVE_INIT_UNSUPPORTED) return 1;
    full.api = &api;
    if (kiln_native_init(&full) != KILN_NATIVE_INIT_OK || logs != 2) return 1;
    std::puts("native sample context: 128, short and extended passed");
}
