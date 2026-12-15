// SPDX-License-Identifier: MIT
// Private kiln.emf.libraries v1 between the bundled Lua host and Kiln.Api. No addition to EmfApi.
// All buffers are borrowed for the duration of one call. No managed or Lua callback crosses this table.
#pragma once
#include <cstdint>

namespace emf::lua {
struct LibraryText {
    const char* ptr;
    uintptr_t size;
};

struct LibraryRequest {
    uint64_t ticket;
    uint32_t caller_size;
    uint32_t payload_size;
};

struct LibraryApi {
    uint32_t size, version;
    void* self;
    void (*reset)(void*, uint32_t world);
    uint64_t (*epoch)(void*, uint32_t world);
    uint64_t (*offer)(void*, uint32_t world, uint64_t epoch, LibraryText name, uint32_t major, uint32_t hook);
    void (*retire)(void*, uint64_t endpoint);
    // Returns one request as caller UTF-8 followed by a JSON value, or zero when empty.
    int32_t (*take)(void*, uint64_t endpoint, LibraryRequest*, char* bytes, uint32_t capacity);
    int32_t (*reply)(void*, uint64_t endpoint, uint64_t ticket, LibraryText json, int32_t failed);
    int32_t (*publish)(void*, uint64_t endpoint, LibraryText json);
};
// kiln-game-value: not a game value: the kiln.emf.libraries v1 ABI shared with EmfLua.Table and EmfLua.Request.
static_assert(sizeof(LibraryApi) == 72 && sizeof(LibraryRequest) == 16);
}  // namespace emf::lua
