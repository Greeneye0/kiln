// SPDX-License-Identifier: MIT
// Private DLL protocol between kiln.quests and kiln.content before any world starts.
// Not a mod API and not a registered service table; no shared ABI table grows.
#pragma once
#include <string>
#include "kiln_api.h"

namespace kc::bootpack {
inline constexpr const char* kExport = "kc_nc_boot_pack_v1";
enum Operation : uint32_t { Begin = 1, Define = 2, Text = 3, Finish = 4, Abort = 5, NpcBlocks = 6 };
using Call = KilnResult(KILN_CALL*)(uint32_t operation, KilnOwner owner, uint32_t kind, const char* json, size_t length,
                                  char* report, size_t capacity, size_t* written);

// The knowledge collector runs before patches, synchronously, on each attempt. It replaces the entire
// index, including an empty one. Patches consumes it once. No pointers into an unpublished plan cross DLLs.
inline thread_local std::string npc_blocks;

// Apply an approved clone-only edit to the compiler's private base snapshot. Borrowed reply until the next call
// on this thread, KILN_ERR_NOT_FOUND if this clone keeps its source (including any inherited combat body).
inline constexpr const char* kCombatExport = "kc_npc_combat_v1";
using Combat = KilnResult(KILN_CALL*)(KilnStr block, const uint8_t* base, const uint8_t* data, size_t length,
                                    const uint8_t** result, size_t* size, KilnStr* error);
}  // namespace kc::bootpack
