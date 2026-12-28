// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's one registry of grown TLSF heaps: the Solid and Fog VoxelStores, the water heaps and the heaps of animated bodies)
// voxel_store_dynamic.cpp owns the registry, the one dispatch vtable every grown heap gets, and the
// TlsfAllocator::destroy hooks that release Kiln's pools. A kind that is not a VoxelStore (the water heap since
// 0.2.0-dev.33.17, water_store_dynamic.cpp) attaches its heap here and answers the vtable's alloc and free for its own
// slots. Windows build only (kiln-build.dll); the host tests drive the header-only engine (voxel_store_dynamic.h).
#pragma once

#include <cstddef>
#include <cstdint>

#include "voxel_store_dynamic.h"

namespace kb {

// The TlsfAllocator offsets and the destroy hooks, once (plugin main, before any world loads; later calls answer the
// first's result). False: no heap can grow in this process; *why says why (each caller logs it in its own line).
bool store_growth_install(const char** why = nullptr) noexcept;
// The resolved offsets (the TlsfAllocator part is valid once store_growth_install answered true).
const vstore_dyn::Offsets& store_growth_offsets() noexcept;

enum class StoreAttach : uint8_t {
    Attached = 0,
    Tracked = 1,         // this allocator is already in the registry
    BadState = 2,        // unreadable, an unexpected primary size, no control, or already Kiln's vtable
    BadVtable = 3,       // its vtable is not the 5-slot TlsfAllocator one in the game's image
    VtableMismatch = 4,  // another TlsfAllocator vtable than the first grown heap's
    Full = 5,            // kMaxTrackedInstances heaps are open
    WriteFailed = 6,     // the vtable write faulted
};

// Gives the TlsfAllocator at `alloc` (held by `owner`: its VoxelStore or water handle) the shared dispatch vtable as a
// grown heap of `kind`. expected_primary: its stock size (the attach is refused for any other). Any thread.
StoreAttach store_growth_attach(void* alloc, void* owner, vstore_dyn::StoreKind kind, vstore_dyn::StoreSide side,
                                uint64_t expected_primary) noexcept;

// The pinned slot of a grown heap (nullptr: not one, or it is closing). The pin keeps it alive until it goes.
vstore_dyn::InstanceSlot* store_growth_pin(void* alloc, vstore_dyn::SlotPin& pin) noexcept;
// Every slot, for a walk (pin each with SlotPin::acquire on its alloc_ptr before reading it), and a slot's index.
vstore_dyn::InstanceSlot& store_growth_slot(size_t index) noexcept;
size_t store_growth_index(const vstore_dyn::InstanceSlot& st) noexcept;

// The OS headroom guard's figures, at most max_age_ms old.
vstore_dyn::OsMemBudget store_growth_os_budget(uint64_t max_age_ms) noexcept;
void store_growth_yield() noexcept;

// The Windows side of the engine's Ops: GlobalMemoryStatusEx, VirtualAlloc/VirtualFree, tlsf_add_pool and tlsf_free
// through the gate functions.
struct StoreOps {
    vstore_dyn::OsMemBudget query_os_budget() noexcept;
    void* virtual_alloc(uint64_t bytes) noexcept;
    void virtual_free(void* base) noexcept;
    void* tlsf_add_pool(void* control, void* mem, uint64_t bytes) noexcept;
    bool tlsf_free(void* control, void* ptr) noexcept;
    void (*yield_thread)() noexcept = &store_growth_yield;
};

// ---- water_store_dynamic.cpp: the Water kind behind the shared vtable ----
void* water_store_alloc(vstore_dyn::InstanceSlot& st, void* self, size_t size, size_t align, uint8_t flags,
                        uint8_t tag) noexcept;
void water_store_free(vstore_dyn::InstanceSlot& st, void* self, void* ptr, uint8_t tag) noexcept;
// Under the registry lock, as the slot is released: takes the slot's notes (calls the game answered itself).
uint32_t water_store_closing(size_t index) noexcept;
// After it, outside the lock: the kiln.log line.
void water_store_closed(const vstore_dyn::DestroyOutcome& out, uint32_t game_answers) noexcept;

// ---- body_store.cpp: the Bodies kind, the same four ----
struct BodyStoreNotes {
    uint8_t world = 0;     // kb::bodies::World
    uint32_t refused = 0;  // calls that got no memory
};
void* body_store_alloc(vstore_dyn::InstanceSlot& st, void* self, size_t size, size_t align, uint8_t flags,
                       uint8_t tag) noexcept;
void body_store_free(vstore_dyn::InstanceSlot& st, void* self, void* ptr, uint8_t tag) noexcept;
BodyStoreNotes body_store_closing(size_t index) noexcept;
void body_store_closed(const vstore_dyn::DestroyOutcome& out, const BodyStoreNotes& notes) noexcept;

}  // namespace kb
