// SPDX-License-Identifier: MIT
// gate: binder creatureState (the summoning menu's lists of roster villagers: a boot-time hook for behaviour, no mod value, D7)
// kiln.knowledge's summoning menu (b335, requiredfield's crash; the portable part summon_room_core.h; the model and its
// host test native/services/quests/tests/summon_room_test.cpp; signatures sigdb/symbols/client.d/quests-summon-room.json;
// the game's code docs/re/npc-roster.md "The summoning menu").
//
// The game's summoning menu (NpcSummonerMenu, the Summoning Staff's screen) builds six lists of villagers on its stack each
// frame, with room for 16 entries and no allocator. The game's own 35 NPCs always fit. A mod's roster NPCs with a summon
// tool can push a list past 16, and the game then stops with "No allocator set in BaseDynamicArray". A game client where a
// mod adds roster NPCs hooks the game's one function that changes those lists' capacity (quests/NpcSummonListGrow, before
// the game runs it): a list that is about to leave its inline room and has no allocator gets Kiln's allocator (an object
// with the engine's allocator interface), and the game grows it, copies it and releases it itself. No count is limited.
//
// Nothing is hooked on a server (the menu is a client screen), on a client where no mod adds a roster NPC, or on a game
// build where the function did not resolve (the feature quests.npc_summon_room): there the game behaves as it always did.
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
sr::Allocator g_alloc;  // lives as long as the module: a list holds it until the end of its frame; set up by summon_room_main
bool g_ready = false;   // the feature and every constant resolved and agree
std::string g_why;      // why not
std::mutex g_mu;
bool g_installed = false, g_failed = false;

std::atomic<uint64_t> c_calls{0}, c_gave{0}, c_foreign{0}, c_unreadable{0}, c_refused{0};
std::atomic<bool> g_said_gave{false}, g_said_foreign{false}, g_said_unreadable{false};

bool cst(const char* name, int64_t* out) { return g_api->constant(kstr(name), out) == KILN_OK; }

// Guarded access to the game's list header (SEH inside copy_guarded; a fault is the list not being readable).
bool guarded_read(uintptr_t addr, void* dst, size_t n, void*) { return copy_guarded(dst, reinterpret_cast<const void*>(addr), n); }
bool guarded_write(uintptr_t addr, const void* src, size_t n, void*) { return copy_guarded(reinterpret_cast<void*>(addr), src, n); }

// The menu's own thread (the UI frame) runs the game's function; the hook runs on it, before the game's code.
void on_grow_before(gf::quests::npcSummonListGrow::BeforeEvent& ev) {
    c_calls.fetch_add(1, std::memory_order_relaxed);
    sr::MemoryOps ops;
    ops.read = &guarded_read;
    ops.write = &guarded_write;
    switch (sr::before_grow(ops, g_layout, reinterpret_cast<uintptr_t>(ev.list), ev.newCapacity, &g_alloc)) {
        case sr::Grow::Gave:
            c_gave.fetch_add(1, std::memory_order_relaxed);
            if (!g_said_gave.exchange(true))
                KI("summon room: a list of the summoning menu needs room for %llu entries (the game gives 16 and no allocator): Kiln's "
                   "allocator is given to it and the game grows it; no count is limited",
                   static_cast<unsigned long long>(ev.newCapacity));
            break;
        case sr::Grow::Foreign:
            c_foreign.fetch_add(1, std::memory_order_relaxed);
            if (!g_said_foreign.exchange(true))
                KW("summon room: a list of the summoning menu holds heap storage but has no allocator: left to the game");
            break;
        case sr::Grow::Unreadable:
            c_unreadable.fetch_add(1, std::memory_order_relaxed);
            if (!g_said_unreadable.exchange(true))
                KW("summon room: a list of the summoning menu could not be read or written: left to the game");
            break;
        case sr::Grow::Refused:
            c_refused.fetch_add(1, std::memory_order_relaxed);
            break;
        case sr::Grow::Untouched:
            break;
    }
}

}  // namespace

// ============================================================================================= the service ======

void summon_room_main() {
    if (g_api->side() != KILN_SIDE_CLIENT) {
        g_why = "a server has no summoning menu";
        return;
    }
    if (!g_api->feature(kstr("quests.npc_summon_room"))) {
        g_why = "the summoning menu's list grow did not resolve on this game build (feature quests.npc_summon_room)";
        return;
    }
    int64_t cap = -1, alloc = -1, room = -1, room8 = -1, buf = -1, alloc_slot = -1, free_slot = -1;
    if (!cst("quests/npcsumlist.cap", &cap) || !cst("quests/npcsumlist.alloc", &alloc) || !cst("quests/npcsumlist.room", &room) ||
        !cst("quests/npcsumlist.room8", &room8) || !cst("quests/npcsumlist.buf", &buf) ||
        !cst("quests/npcsumlist.alloc_slot", &alloc_slot) || !cst("quests/npcsumlist.free_slot", &free_slot) ||
        !gf::quests::npcSummonListGrow::is_resolved()) {
        g_why = "a symbol or constant of feature quests.npc_summon_room is missing";
        return;
    }
    g_layout = sr::Layout{cap, alloc, room};
    // the layout the allocator word and the inline room were written for: {data, count, capacity, grow, allocator, inline entries}
    if (!g_layout.valid() || room8 != room || buf != alloc + 8) {
        g_why = "the summoning menu's list layout is not the one Kiln was written for on this build";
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

// A mod added roster NPCs (the boot build's roster, roster_built): their summon tools can fill the menu's lists past 16, so
// the hook goes in now, before any world and before the first frame of the menu.
void summon_room_wanted() {
    std::lock_guard lock(g_mu);
    if (g_installed || g_failed) return;
    if (!g_ready) {
        if (g_api->side() == KILN_SIDE_CLIENT)
            KW("summon room: a mod's roster NPCs with a summon tool can stop the game when more than 16 are listed in the summoning "
               "menu, and this game build cannot be made to hold them: %s",
               g_why.c_str());
        return;
    }
    std::string why;
    gf::Subscription sub;
    for (int attempt = 0; attempt < 3 && !g_installed; ++attempt) {
        sub = gf::quests::npcSummonListGrow::before(g_owner, &on_grow_before, 0, KILN_GF_SUB_CHECKED, "quests/NpcSummonListGrow");
        if (sub.ok()) {
            g_installed = true;
        } else {
            why = "the checked installation was refused";
            Sleep(5);
        }
    }
    if (!g_installed) {
        g_failed = true;
        KW("summon room: the summoning menu's lists could not be made to grow (%s): more than 16 roster villagers with a summon tool "
           "listed at once can stop the game",
           why.c_str());
        return;
    }
    (void)sub.detach();
    KI("summon room: installed (quests/NpcSummonListGrow): the summoning menu's lists grow past 16 villagers through Kiln's allocator");
}

}  // namespace kiln::knowledge
