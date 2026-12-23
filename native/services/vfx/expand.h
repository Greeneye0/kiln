// SPDX-License-Identifier: MIT
// gate: binder vfx (the sites and stock values of the VFX table size; expand.cpp writes them through kiln.hooks)
// The game's VFX resource table: the five values VfxSystemCreate sizes it with, raised from 2,048 to 4,096 before the game
// runs, and what the table really holds afterwards. Plain code over the Code interface: the game's memory is kiln.hooks'
// (boot wiring, further down), a buffer in the host test. No address of any build is in here: each site is a sigdb symbol
// plus the offset of its immediate, each stock value a sigdb constant (client.d/vfx.json, feature
// caps.vfx.expansion_sites). docs/re/vfx.md 4.3, docs/kiln/services/vfx.md.
#pragma once
#include <array>
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

namespace kvx {

inline constexpr uint32_t kStockResources = 2048;     // the table the game's code makes
inline constexpr uint32_t kExpandedResources = 4096;  // the table Kiln can make it make

namespace expansion {

// kiln-game-value: sigdb caps/vfx.table_stride (apply() writes nothing unless the running build says the same)
inline constexpr uint32_t kRecordBytes = 0xc0;  // one record (sigdb caps/vfx.table_stride)

// One immediate of VfxSystemCreate: a u32 at `symbol` + `offset` that must read `original` (also the sigdb constant `stock`).
struct Site {
    const char* name;  // for messages
    const char* symbol;
    uint32_t offset;
    const char* stock;
    uint32_t original, replacement;
};

// In the order they are written; undone in the reverse order. Do not reorder: a loop or a capacity larger than the record
// memory corrupts the heap, and every partly written state of this order is safe (the record memory is never smaller than the
// loop that fills it or the capacity that empties it; the map limit is raised last).
inline constexpr size_t kSiteCount = 5;
inline constexpr std::array<Site, kSiteCount> kSites{{
    {"record bytes", "caps/VfxTableAllocationSite", 0x01, "caps/vfx.table_bytes", kStockResources * kRecordBytes,
     kExpandedResources * kRecordBytes},
    {"pending bits", "caps/VfxPendingResizeSite", 0x0a, "caps/vfx.pending_bits", kStockResources, kExpandedResources},
    {"init loop", "caps/VfxTableAllocationSite", 0x22, "caps/vfx.table_init_count", kStockResources, kExpandedResources},
    {"record capacity", "caps/VfxTableAllocationSite", 0x2d, "caps/vfx.table_capacity", kStockResources, kExpandedResources},
    {"map request", "caps/VfxMapReserveSite", 0x13, "caps/vfx.map_limit_request", kStockResources, kExpandedResources},
}};
inline constexpr size_t kRecordBytesSite = 0, kInitLoopSite = 2;
using Handles = std::array<KilnHandle, kSiteCount>;

// What the writer and the reader need of the game. Every member answers false for "did not happen".
class Code {
public:
    virtual bool symbol(const char* name, uintptr_t* address) = 0;
    virtual bool constant(const char* name, int64_t* value) = 0;
    virtual bool read(uintptr_t address, void* out, size_t n) = 0;
    virtual bool patch(uintptr_t address, const void* bytes, size_t n, KilnHandle* out) = 0;  // recorded, undone by unpatch
    virtual bool unpatch(KilnHandle handle) = 0;
    virtual bool write(uintptr_t address, const void* bytes, size_t n) = 0;  // the last way back when unpatch did not do it

protected:
    ~Code() = default;
};

enum class Status {
    installed,  // all five read back as the larger values
    late,       // the game's resources are starting: nothing written
    differs,    // a symbol, a constant or a byte is not what this code expects: nothing written
    write,      // a write failed: everything written is undone
    restore,    // a write failed and so did the undoing: the table is partly raised, every state of it safe
};
struct Result {
    Status status = Status::installed;
    const char* what = nullptr;  // the site or value the status is about
};

// Writes the five values, only over the stock ones. `already_started`: the game's resources are starting (rule: never write then).
Result apply(Code& code, bool already_started, Handles& handles);
// Undoes what apply wrote, newest first, and stops at the first value that does not come back (undoing an earlier one past
// it could leave the record memory smaller than what fills it). true: every value reads as the stock one.
bool restore(Code& code, Handles& handles);

// The game's table as VfxSystemCreate left it, and where each field sits in the VFX system (sigdb constants).
struct Table {
    uint32_t count_limit = 0;      // registering one more is fatal
    uint64_t record_capacity = 0;  // the record table's capacity field
    uint64_t pending_bits = 0;     // the pending-activation bitset's bit count
    uint64_t map_slots = 0;        // the GUID map's slots
    uintptr_t records = 0, alias = 0;  // the record table and the copy of the pointer the registry reads through
};
struct Fields {
    int64_t count_limit = 0, record_capacity = 0, pending_bits = 0, map_slots = 0, records = 0, alias = 0;
};
bool read_fields(Code& code, Fields* out);  // false: an offset did not resolve on this build
// A table whose every field could not be read is left as made (both pointers null): live_limit then answers the stock number.
Table read_table(Code& code, uintptr_t sys, const Fields& fields);
// What the game may be given: the smallest of count limit, record capacity, pending bits and map slots less one, at most
// kExpandedResources. kStockResources when a pointer is null, the table and its alias differ, or a field reads as nothing.
uint32_t live_limit(const Table& table);
// The records the constructor's code allocates and initialises, whichever are fewer. The system keeps neither number, so a
// table larger than the stock one is checked against its code too. 0: a site does not resolve or cannot be read.
uint32_t code_records(Code& code);
// The table the constructor's code makes as it reads now, whoever wrote it: the smallest of the five values, the record bytes counted
// in records. 0: a site does not resolve or cannot be read.
uint32_t code_places(Code& code);
// One of the five values reads as something else than the game's own: another loader's, or another exe's. A value that does not
// resolve or cannot be read is no sign of either.
bool code_changed(Code& code);

}  // namespace expansion
}  // namespace kvx
