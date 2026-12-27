// SPDX-License-Identifier: MIT
// gate: binder creatureState (the journal's lists of roster NPCs: a boot-time hook for behaviour, no mod value, D7)
// kiln.knowledge's journal lists (the allocator is summon_room_core.h's; the model and its host test
// native/services/quests/tests/directory_room_test.cpp; signatures sigdb/symbols/client.d/quests-directory-room.json; the
// game's code docs/re/npc-roster.md "The journal's lists").
//
// The journal's NPC Directory page lists one tab's NPCs on its stack, with room for 64 entries and no allocator: every
// unlocked roster entry with a summon tool that belongs to the tab, placed or not. The journal's document browser builds a
// second list of the same type (the crafters). The game's own NPCs always fit. A mod's roster NPCs can push a list past
// 64, and the game then stops with "No allocator set in BaseDynamicArray". A game client where a mod adds roster NPCs hooks
// the game's one function that changes those lists' capacity (quests/NpcDirectoryListGrow, before the game runs it): a
// list that is about to leave its inline room and has no allocator gets Kiln's, and the game grows it, copies it and
// releases it itself. No count is limited.
//
// Nothing is hooked on a server (the journal is a client screen), on a client where no mod adds a roster NPC, or on a game
// build where the function did not resolve (the feature quests.npc_directory_room): there the game behaves as it always
// did, and Kiln says so in the log.
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>

#include "game_functions/quests.g.h"
#include "knowledge_internal.h"
#include "summon_room_core.h"

namespace kiln::knowledge {
namespace {

namespace gf = kiln::gate::functions;
namespace sr = kiln::summonroom;

sr::Layout g_layout;
sr::Allocator g_alloc;  // lives as long as the module: a list holds it until the page is drawn; set up by directory_room_main
bool g_ready = false;   // the feature and every constant resolved and agree
std::string g_why;      // why not
std::mutex g_mu;
bool g_installed = false, g_failed = false;

std::atomic<bool> g_said_gave{false}, g_said_foreign{false}, g_said_unreadable{false};

bool cst(const char* name, int64_t* out) { return g_api->constant(kstr(name), out) == KILN_OK; }

// Guarded access to the game's list header (SEH inside copy_guarded; a fault is the list not being readable).
bool guarded_read(uintptr_t addr, void* dst, size_t n, void*) { return copy_guarded(dst, reinterpret_cast<const void*>(addr), n); }
bool guarded_write(uintptr_t addr, const void* src, size_t n, void*) { return copy_guarded(reinterpret_cast<void*>(addr), src, n); }

// The journal's own thread (the UI frame) runs the game's function; the hook runs on it, before the game's code.
void on_grow_before(gf::quests::npcDirectoryListGrow::BeforeEvent& ev) {
    sr::MemoryOps ops;
    ops.read = &guarded_read;
    ops.write = &guarded_write;
    switch (sr::before_grow(ops, g_layout, reinterpret_cast<uintptr_t>(ev.list), ev.newCapacity, &g_alloc)) {
        case sr::Grow::Gave:
            if (!g_said_gave.exchange(true))
                KI("directory room: a list of NPCs in the journal needs room for %llu entries (the game gives 64 and no allocator): "
                   "Kiln's allocator is given to it and the game grows it; no count is limited",
                   static_cast<unsigned long long>(ev.newCapacity));
            break;
        case sr::Grow::Foreign:
            if (!g_said_foreign.exchange(true))
                KW("directory room: a list of NPCs in the journal holds heap storage but has no allocator: left to the game");
            break;
        case sr::Grow::Unreadable:
            if (!g_said_unreadable.exchange(true))
                KW("directory room: a list of NPCs in the journal could not be read or written: left to the game");
            break;
        case sr::Grow::Refused:
        case sr::Grow::Untouched:
            break;
    }
}

}  // namespace

// ============================================================================================= the service ======

void directory_room_main() {
    if (g_api->side() != KILN_SIDE_CLIENT) {
        g_why = "a server has no journal screen";
        return;
    }
    if (!g_api->feature(kstr("quests.npc_directory_room"))) {
        g_why = "the journal's list grow did not resolve on this game build (feature quests.npc_directory_room)";
        return;
    }
    int64_t cap = -1, alloc = -1, room = -1, room8 = -1, buf = -1, alloc_slot = -1, free_slot = -1;
    if (!cst("quests/npcdirlist.cap", &cap) || !cst("quests/npcdirlist.alloc", &alloc) || !cst("quests/npcdirlist.room", &room) ||
        !cst("quests/npcdirlist.room8", &room8) || !cst("quests/npcdirlist.buf", &buf) ||
        !cst("quests/npcdirlist.alloc_slot", &alloc_slot) || !cst("quests/npcdirlist.free_slot", &free_slot) ||
        !gf::quests::npcDirectoryListGrow::is_resolved()) {
        g_why = "a symbol or constant of feature quests.npc_directory_room is missing";
        return;
    }
    g_layout = sr::Layout{cap, alloc, room};
    // the layout the allocator word and the inline room were written for: {data, count, capacity, grow, allocator, inline entries}
    if (!g_layout.valid() || room8 != room || buf != alloc + 8) {
        g_why = "the journal's list layout is not the one Kiln was written for on this build";
        return;
    }
    // the engine allocator's allocate and free slots, where this build's grow and release call them
    if (!sr::init(g_alloc, sr::Slots{alloc_slot, free_slot})) {
        g_why = "the engine allocator's slots on this build are not ones Kiln's allocator table holds";
        return;
    }
    if (!gf::bound()) {
        g_why = "kiln.gate.functions is unavailable";
        return;
    }
    g_ready = true;
}

// A mod added roster NPCs (the boot build's roster, roster_built): they can fill the journal's lists past 64, so the hook
// goes in now, before any world and before the first frame of the journal.
void directory_room_wanted() {
    std::lock_guard lock(g_mu);
    if (g_installed || g_failed) return;
    if (!g_ready) {
        if (g_api->side() == KILN_SIDE_CLIENT)
            KW("directory room: a mod's roster NPCs can stop the game when the journal's NPC Directory lists more than 64 on one "
               "tab, and this game build cannot be made to hold them: %s",
               g_why.c_str());
        return;
    }
    gf::Subscription sub;
    for (int attempt = 0; attempt < 3 && !g_installed; ++attempt) {
        sub = gf::quests::npcDirectoryListGrow::before(g_owner, &on_grow_before, 0, KILN_GF_SUB_CHECKED, "quests/NpcDirectoryListGrow");
        if (sub.ok()) {
            g_installed = true;
        } else {
            Sleep(5);
        }
    }
    if (!g_installed) {
        g_failed = true;
        KW("directory room: the journal's lists could not be made to grow (the checked installation was refused): more than 64 "
           "roster NPCs on one tab of the NPC Directory can stop the game");
        return;
    }
    (void)sub.detach();
    KI("directory room: installed (quests/NpcDirectoryListGrow): the journal's lists of NPCs grow past 64 through Kiln's allocator");
}

}  // namespace kiln::knowledge
