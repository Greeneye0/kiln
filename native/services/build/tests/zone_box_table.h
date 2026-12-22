// SPDX-License-Identifier: MIT
// kiln.gameplay's own zone table (zones.cpp, built into the test), with what each box question took.
#pragma once
#include <cstdint>

#include "../../gameplay/include/kiln_zone_box.h"

namespace zt {

constexpr KilnEntity kOwner = 1, kVisitor = 2;
constexpr uint64_t kOwnerSteam = 76561198000000001ull, kVisitorSteam = 76561198000000002ull;

// the last question asked through table(): its box, and what it took
extern long calls;                  // questions since reset_calls
extern uint32_t looked, pieces;     // zones looked at; pieces of the box examined
extern uint32_t tests;              // zones tested against those pieces (what zones.cpp's bound counts)
extern bool found;                  // `at` is a point of the box where zone_check refuses
extern KilnVec3 asked_lo, asked_hi, at;
void reset_calls();

const KilnZoneBoxApi* table();
uint32_t zone_at(KilnEntity player, KilnVec3 p, uint32_t action);  // zone_denies, one action: 0 = allowed there
uint32_t add(const KilnGameplayZone& zone);                       // the zone's id, 0 when refused
void clear();                                                     // removes every zone

}  // namespace zt
