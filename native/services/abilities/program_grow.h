// SPDX-License-Identifier: MIT
// kiln.abilities: a world's effect program list (the ImpactRegistry's id map) made bigger, since 0.2.0-dev.33.40
// (docs/re/abilities.md "Program room"; the same way as kiln.gamedata's perk and sequence rooms, docs/re/gamedata.md).
#pragma once
#include <cstdint>
#include <string>

#include "kiln_api.h"

namespace kab {

constexpr uint64_t kProgramMapMaxSlots = 1ull << 24;

// A table a growth replaced: a copy of its header, taken before the swap, which the game's own destroy frees it through.
struct ReplacedPrograms {
    uintptr_t reg = 0;
    uint64_t pre = 0;    // the Pre the growth ran in: freed in a later one
    uint64_t bytes = 0;
    uint64_t header[11] = {};
};
struct ProgramGrowth {
    uint64_t from = 0, to = 0;  // slots
    uint32_t programs = 0;
};

// Whether this game build lets Kiln grow the list (sigdb abilities.program_map_layout and the perk map's two functions,
// whose code is this map's). Once, at start. false: *why for the player, *detail for kiln.log.
bool program_grow_ready(const KilnApi* api, std::string* why, std::string* detail);
// A bigger list for `need` more programs. Only in Kiln's Pre of the registry's world: no program of the world runs then.
// Every program is copied by the game's own probe and checked before the new table goes in. false: *why, nothing changed.
bool program_grow(uintptr_t registry, uint64_t need, ReplacedPrograms* old, ProgramGrowth* grown, std::string* why);
// Frees a replaced table, in a later Pre of the same world. false: *why, and it stays allocated.
bool program_free_replaced(ReplacedPrograms& old, std::string* why);

// The game's create and destroy on a header of Kiln's; tests replace them (no game there).
extern bool (*program_map_create)(uintptr_t header, uintptr_t allocator, uint64_t count);
extern bool (*program_map_destroy)(uintptr_t header);
void program_grow_test_map(int64_t map);  // tests: the map's place, which program_grow_ready reads from sigdb

}  // namespace kab
