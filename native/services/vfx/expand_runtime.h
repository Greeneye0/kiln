// SPDX-License-Identifier: MIT
// The larger VFX table in a running game: when it is written (kiln.assets' room request, and the start's build), what the
// game's table really holds (read at VfxInitResources, before the game lists its VFX) and what a mod can read about it
// (the capability row vfx.expanded_room, growable()). The writing itself is expand.h. No failure here stops the start.
// An ordinary start hooks and writes nothing: the read at VfxInitResources goes in only before the larger table is written, or where
// the five values in the game's code are not the game's own (another loader, another exe). Else the table is the one of the game's code.
// Portable: game memory is read and written through kiln.hooks, so tests/test_expand_runtime.cpp runs it.
#pragma once
#include <cstdint>

#include "kiln_api.h"

namespace kvx::expansion {

struct Start {
    const KilnApi* api = nullptr;
    KilnOwner owner = 0;
    bool enabled = true;         // "expandedRoom" in kiln/config/vfx.json
    bool (*guard_on)() = nullptr;  // vfx.guard is in place: without it, playing a left-out effect aborts the game
    // The live table was read: it holds `limit` effects. `failed`: fewer than Kiln wrote, so no larger table after all. A `limit` of 0
    // with `failed`: nothing was read, a start that wanted the larger table cannot have it.
    void (*table_read)(uint32_t limit, bool failed) = nullptr;
};

// A game client only, not the simulated game; once per process. Registers the room request with kiln.assets, reports
// vfx.expanded_room, and installs the read of the game's table where its code is not the game's own.
void start(const Start& s);
// False: kiln.assets' VFX service was not there yet (call it again at on_ready). Nothing to do before start().
bool register_room_request();
// The capacity in force for a start that needs `need` VFX in all: 2,048 while that is enough or the larger table cannot be
// had, else 4,096, written the first time it is needed, after its read went in (never once the game's resources are starting).
uint32_t room_for(uint32_t need);
// 4,096 while the larger table is possible on this game and Kiln (what a next start can hold), else 0.
uint32_t growable();
// The places of the table the game's code makes in this start, 2,048 to 4,096: read from the code, so it is right for a table another
// loader made and for a value somebody put back. Where the code cannot be read: 4,096 once Kiln wrote it, else 2,048. Asked while the
// game makes its effect memory (data_store_hook.h), right after the table.
uint32_t places();
// The game's own VFX, for the log line about the table.
void note_game(uint32_t game_vfx);

#ifdef KILN_VFX_EXPAND_TEST
void reset_for_test();
#endif

}  // namespace kvx::expansion
