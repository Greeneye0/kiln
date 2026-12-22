#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host pilot test for items.equipItem, ui.dispatchCommand, and ui.commandLoop migrated onto kiln.gate.functions
# (ASan+UBSan, no Wine, no game). Compiles real client_items.cpp, setexec.cpp, setsnap.cpp, engine.cpp, and
# game_functions_core.cpp directly. Output: $KILN_OUT/items-host-tests.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/items-host-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}

cat > "$out/items_pilot_host.h" <<'EOF'
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>

using HMODULE = void*;
using SIZE_T = size_t;
using ULONG_PTR = uintptr_t;

struct IMAGE_DOS_HEADER {
    uint16_t e_magic;
    uint8_t pad[58];
    int32_t e_lfanew;
};
struct IMAGE_OPTIONAL_HEADER64 {
    uint8_t pad[56];
    uint32_t SizeOfImage;
};
struct IMAGE_NT_HEADERS64 {
    uint32_t Signature;
    uint8_t file_header[20];
    IMAGE_OPTIONAL_HEADER64 OptionalHeader;
};

constexpr uint16_t IMAGE_DOS_SIGNATURE = 0x5A4Du;
constexpr uint32_t IMAGE_NT_SIGNATURE = 0x00004550u;
constexpr uint32_t MEM_COMMIT = 0x1000u;
constexpr uint32_t MEM_RESERVE = 0x2000u;
constexpr uint32_t PAGE_READWRITE = 0x04u;

inline uint64_t g_pilot_tick_ms = 1000;
inline void* g_pilot_module_base = nullptr;
inline thread_local unsigned long g_pilot_exc_code = 0;

inline uint64_t GetTickCount64() { return g_pilot_tick_ms; }
inline HMODULE GetModuleHandleW(const wchar_t*) { return g_pilot_module_base; }
inline unsigned long GetExceptionCode() { return g_pilot_exc_code; }
inline void* VirtualAlloc(void*, SIZE_T sz, unsigned long, unsigned long) { return std::calloc(1, sz); }
inline void VirtualFree(void* p, SIZE_T, unsigned long) { std::free(p); }

#define EXCEPTION_EXECUTE_HANDLER 1
#define __fastcall
#define __try try
#define __except(...) catch (...)
#define __finally catch (...)
EOF

echo "== game_functions_equip_pilot_test (ASan + UBSan)"
"$cxx" -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-unused-parameter -Wno-unused-function -Wno-missing-field-initializers -Wno-format-truncation \
    -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -include "$out/items_pilot_host.h" \
    -I"$here/../../content/tests/host" \
    -I"$here/.." \
    -I"$here/../../../core/abi" \
    -I"$here/../../../core/src" \
    -I"$here/../../../third_party" \
    "$here/game_functions_equip_pilot_test.cpp" \
    "$here/../client_items.cpp" \
    "$here/../storage_ammo.cpp" \
    "$here/../setexec.cpp" \
    "$here/../setsnap.cpp" \
    "$here/../engine.cpp" \
    "$here/received_tag_stub.cpp" \
    "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/game_functions_equip_pilot_test"
"$out/game_functions_equip_pilot_test"
