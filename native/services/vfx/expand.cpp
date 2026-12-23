// SPDX-License-Identifier: MIT
// gate: binder vfx (kiln.vfx raises the VFX resource table's size through kiln.hooks; expand.h)
// gate: raw-function the three VFX table-size sites in VfxSystemCreate (instruction immediates, not functions to call)
#include "expand.h"

#include <algorithm>

namespace kvx::expansion {
namespace {

bool holds(Code& code, uintptr_t at, uint32_t value) {
    uint32_t found = 0;
    return code.read(at, &found, sizeof found) && found == value;
}

// Puts one value back and looks: kiln.hooks' unpatch does not report a failure of the write underneath. Bytes that are
// neither the stock value nor the larger one are another module's: they stay.
bool undo_one(Code& code, const Site& site, uintptr_t at, KilnHandle& handle) {
    if (handle) {
        try {
            if (code.unpatch(handle)) handle = 0;
        } catch (...) {
            // the bytes still need their verified restoration if the service's bookkeeping failed
        }
    }
    if (holds(code, at, site.original)) return true;
    if (!holds(code, at, site.replacement)) return false;
    try {
        code.write(at, &site.original, sizeof site.original);
    } catch (...) {
    }
    return holds(code, at, site.original);
}

// The sites up to and including `count` - 1, newest first; stops at the first that does not come back (restore above).
bool undo_from(Code& code, size_t count, const std::array<uintptr_t, kSiteCount>& at, Handles& handles) {
    for (size_t i = count; i-- > 0;)
        if (!undo_one(code, kSites[i], at[i], handles[i])) return false;
    return true;
}

// The address of a site's immediate; 0: it does not resolve.
uintptr_t address_of(Code& code, const Site& site) {
    uintptr_t symbol = 0;
    return code.symbol(site.symbol, &symbol) && symbol ? symbol + site.offset : 0;
}

// The address of each site's immediate; the name of the first that does not resolve.
const char* resolve(Code& code, std::array<uintptr_t, kSiteCount>& at) {
    for (size_t i = 0; i < kSiteCount; ++i)
        if (!(at[i] = address_of(code, kSites[i]))) return kSites[i].name;
    return nullptr;
}

}  // namespace

Result apply(Code& code, bool already_started, Handles& handles) {
    if (already_started) return {Status::late};
    int64_t stride = 0;
    if (!code.constant("caps/vfx.table_stride", &stride) || stride != kRecordBytes) return {Status::differs, "record size"};
    std::array<uintptr_t, kSiteCount> at{};
    if (const char* missing = resolve(code, at)) return {Status::differs, missing};
    for (size_t i = 0; i < kSiteCount; ++i) {
        const Site& site = kSites[i];
        int64_t stock = 0;
        if (!code.constant(site.stock, &stock) || stock != static_cast<int64_t>(site.original) || !holds(code, at[i], site.original))
            return {Status::differs, site.name};
    }
    for (size_t i = 0; i < kSiteCount; ++i) {
        const Site& site = kSites[i];
        handles[i] = 0;
        bool written = false;
        try {
            written = code.patch(at[i], &site.replacement, sizeof site.replacement, &handles[i]) && holds(code, at[i], site.replacement);
        } catch (...) {
            // the service writes before it can allocate its record: the bytes may have changed without a handle
        }
        if (written) continue;
        return {undo_from(code, i + 1, at, handles) ? Status::write : Status::restore, site.name};
    }
    return {Status::installed};
}

bool restore(Code& code, Handles& handles) {
    std::array<uintptr_t, kSiteCount> at{};
    if (resolve(code, at)) return false;
    return undo_from(code, kSiteCount, at, handles);
}

bool read_fields(Code& code, Fields* out) {
    int64_t map = 0, limit_relative = 0, map_slots = 0;
    Fields f;
    if (!code.constant("caps/vfx.map", &map) || !code.constant("caps/vfx.map_limit_relative", &limit_relative) ||
        !code.constant("vfx/map.cap", &map_slots) || !code.constant("caps/vfx.table_capacity_offset", &f.record_capacity) ||
        !code.constant("caps/vfx.pending_count", &f.pending_bits) || !code.constant("caps/vfx.table", &f.records) ||
        !code.constant("caps/vfx.alias", &f.alias))
        return false;
    f.count_limit = map + limit_relative;
    f.map_slots = map_slots;
    for (const int64_t offset : {f.count_limit, f.record_capacity, f.pending_bits, f.map_slots, f.records, f.alias})
        if (offset <= 0 || offset > 0x100000) return false;
    *out = f;
    return true;
}

Table read_table(Code& code, uintptr_t sys, const Fields& f) {
    Table t;
    const auto field = [&](int64_t offset, void* out, size_t n) { return code.read(sys + static_cast<uintptr_t>(offset), out, n); };
    if (!sys || !field(f.count_limit, &t.count_limit, sizeof t.count_limit) ||
        !field(f.record_capacity, &t.record_capacity, sizeof t.record_capacity) ||
        !field(f.pending_bits, &t.pending_bits, sizeof t.pending_bits) || !field(f.map_slots, &t.map_slots, sizeof t.map_slots) ||
        !field(f.records, &t.records, sizeof t.records) || !field(f.alias, &t.alias, sizeof t.alias))
        return Table{};
    return t;
}

uint32_t live_limit(const Table& t) {
    if (!t.records || !t.alias || t.records != t.alias || !t.count_limit || !t.record_capacity || !t.pending_bits || t.map_slots < 2)
        return kStockResources;
    const uint64_t smallest = std::min({uint64_t{t.count_limit}, t.record_capacity, t.pending_bits, t.map_slots - 1});
    return static_cast<uint32_t>(std::min<uint64_t>(smallest, kExpandedResources));
}

uint32_t code_records(Code& code) {
    std::array<uintptr_t, kSiteCount> at{};
    uint32_t bytes = 0, loop = 0;
    if (resolve(code, at) || !code.read(at[kRecordBytesSite], &bytes, sizeof bytes) || !code.read(at[kInitLoopSite], &loop, sizeof loop))
        return 0;
    return std::min(bytes / kRecordBytes, loop);
}

uint32_t code_places(Code& code) {
    std::array<uintptr_t, kSiteCount> at{};
    if (resolve(code, at)) return 0;
    uint32_t smallest = UINT32_MAX;
    for (size_t i = 0; i < kSiteCount; ++i) {
        uint32_t value = 0;
        if (!code.read(at[i], &value, sizeof value)) return 0;
        smallest = std::min(smallest, i == kRecordBytesSite ? value / kRecordBytes : value);
    }
    return smallest;
}

bool code_changed(Code& code) {
    for (const Site& site : kSites) {
        const uintptr_t at = address_of(code, site);
        uint32_t value = 0;
        if (at && code.read(at, &value, sizeof value) && value != site.original) return true;
    }
    return false;
}

}  // namespace kvx::expansion
