// SPDX-License-Identifier: MIT
// Private table between the Lua host (lua.dll, export kiln_emf_saves_v1) and kiln-emf.dll, which loads it. No addition
// to EmfApi. The Lua mods' saved data is written on a thread of the Lua host's own (save_writer.h) only when kiln-emf
// starts it, because only then somebody flushes: kiln-emf does so when the server world stops and in its on_unload.
// Any other loader never calls start, and every save is written at once, as before.
#pragma once
#include <cstdint>

namespace emf::lua {
struct SavesApi {
    uint32_t size, version;
    void* self;
    int32_t (*start)(void*);                        // 1: the thread runs
    uint32_t (*flush)(void*, uint32_t timeout_ms);  // waits; how many files are still not on the disk
    uint32_t (*stop)(void*, uint32_t timeout_ms);   // the same, the last time: the process ends
};
}  // namespace emf::lua
