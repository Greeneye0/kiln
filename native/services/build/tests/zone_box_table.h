// SPDX-License-Identifier: MIT
// A KilnGameplayApi over kiln.gameplay's own zone table (zones.cpp, built into the test), with its calls counted.
#pragma once
#include <cstdint>

#include "services/kiln_gameplay.h"

namespace zt {

constexpr KilnEntity kOwner = 1, kVisitor = 2;
constexpr uint64_t kOwnerSteam = 76561198000000001ull, kVisitorSteam = 76561198000000002ull;

extern long points, spheres;  // zone_denies and zone_denies_sphere calls since reset_calls
void reset_calls();

// The table; with `sphere` false, an older kiln.gameplay's: its header ends before zone_denies_sphere.
const KilnGameplayApi* table(bool sphere = true);
uint32_t add(const KilnGameplayZone& zone);  // the zone's id, 0 when refused
void clear();                                // removes every zone

}  // namespace zt
