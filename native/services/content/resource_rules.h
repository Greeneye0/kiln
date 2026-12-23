// SPDX-License-Identifier: MIT
// kiln.content: field edits of a resource composed with the data rules (resource_rules.cpp; the table kiln.internal.resource_rules,
// include/kiln_resource_rules.h). The hooks content.cpp calls, and what the host test reads.
#pragma once
#include <cstdint>
#include <string>
#include <vector>

#include "content.h"
#include "include/kiln_resource_rules.h"

namespace kc::rr {

const KilnResourceRulesApi* table();  // published with kiln.content (content.cpp, kiln_plugin_main)

// The world's registries are listed (gd_world_ready: build_sections), before the data rules go on: every edited resource takes the
// block served now as the one the rules are on (its home; edits in place are laid there again if the game has it elsewhere), and edits
// put from now on lie over the rules.
void world_begin();
// world_reset, under store_mutex(), before store_reset: every edit counts as made before the next world. Edits in place stay in their
// block, which store_reset takes the rules out of (revert false: world_end does). A resource served as a copy goes in place where the
// block under it allows that, else it is served without rules and with all its edits, so the next world applies each rule once; one
// whose edits are all gone loses its override. revert: store_reset puts the slots' original bytes back (as world_reset passes it), so
// a block of ours the rules wrote into all world is served on, not put anew.
void world_end(bool revert);
// world_reset, after store_reset: a dedicated server runs one world, so its blocks get the game's bytes back now. (On a client the edits
// mods still hold stay in the blocks, so the next world's registries read them from the start.)
void world_over();
// The process exits (content.cpp registry_exit_step): the game frees its resources, so nothing is written into them any more.
void exit_begins();

struct Stats {
    uint64_t follows = 0;     // flushes the follower ran for (none while nothing is followed)
    uint64_t composed = 0;    // compositions after a rule changed
    uint64_t in_place = 0;    // of those, written into the served block
    uint64_t puts = 0;        // puts to kiln.assets (edits, compositions, world ends)
    uint64_t walks = 0;       // edits in place: records whose lists were looked up (once each, for an edit in a list)
    size_t records = 0;       // edited resources
    size_t edits_in_place = 0;  // of those, the ones whose edits lie in the block the game reads
    bool following = false;   // the store calls the follower after each flush
};
Stats stats();
void reset_for_tests();

}  // namespace kc::rr
