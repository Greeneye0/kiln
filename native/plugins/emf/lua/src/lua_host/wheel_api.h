// SPDX-License-Identifier: MIT
// Private kiln.emf.wheel v1 between the bundled Lua host and kiln-emf: a wheel whose entries have entries of their own,
// shown as outer rings (kiln.ui's wheel_open_tree, kiln#407). No addition to EmfApi: upstream EMF's table and EmfWheel
// stay as they are. kiln-emf hands the table to lua.dll's export kiln_emf_wheel_v1 before emf_mod_load, so a script
// knows at its first line whether it has it. On EMF's own core, or a Kiln without it, the table is absent.
#pragma once
#include <atomic>
#include <cstdint>

#include "emf/emf_api.h"

namespace emf::lua {
struct WheelTreeApi {
    uint32_t size, version;  // sizeof(WheelTreeApi), 1
    // How many rings a wheel can have: 3, or 1 when the overlay has no wheel with sub-entries (an older kiln.ui). Also 3
    // where no wheel opens at all (a dedicated server, the overlay off): entries are the same on both sides, and `open`
    // is refused there as wheel_open is.
    uint32_t (*rings)();
    // EmfApi::wheel_open with one more argument: parents[i] is the index in wheel->items of entry i's parent, -1 for an
    // entry of the first ring; a parent comes before its children. wheel->count may be 1..kWheelTreeMaxItems. The
    // callback's choice is the index of the picked entry (always one without children), -1 = cancelled. Refused with
    // false (logged) as wheel_open is, and for a bad parent or a fourth ring.
    bool (*open)(const EmfWheel* wheel, const int32_t* parents);
};
// kiln-game-value: not a game value: the private kiln.emf.wheel v1 table shared by kiln-emf and lua.dll.
static_assert(sizeof(WheelTreeApi) == 24);
constexpr uint32_t kWheelTreeMaxItems = 256;

inline std::atomic<const WheelTreeApi*> g_wheel_tree{nullptr};
// The table, when it is whole and of this version.
inline const WheelTreeApi* wheel_tree() {
    const WheelTreeApi* t = g_wheel_tree.load(std::memory_order_acquire);
    return t && t->size >= sizeof(WheelTreeApi) && t->version == 1 && t->rings && t->open ? t : nullptr;
}
}  // namespace emf::lua
