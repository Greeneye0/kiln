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
// block served now as the one the rules are on (its home), and edits put from now on lie over the rules.
void world_begin();
// world_reset, under store_mutex(), before store_reset: every edited resource is served without rules and with all its edits, so the
// next world applies each rule once; a resource whose edits are all gone loses its override.
void world_end();

// A copy of a resource's bytes that refers to nothing outside them: each list (text, optional, variant) of `type_hash` that lies
// outside [0, bytes->size()) is read where it lies (relative to `address`, where the bytes are served) and put behind them, its
// offset corrected, without what data rules wrote in it (store_pristine). false + *why (it names the list): one could not be read,
// or address is 0. Managed/Kiln.Api's ResourceCopy does the same in C#, with the values the lists have.
bool self_contained(std::vector<uint8_t>* bytes, uintptr_t address, uint32_t type_hash, std::string* why);

struct Stats {
    uint64_t follows = 0;     // flushes the follower ran for (none while nothing is followed)
    uint64_t composed = 0;    // compositions after a rule changed
    uint64_t in_place = 0;    // of those, written into the served block
    uint64_t puts = 0;        // puts to kiln.assets (edits, compositions, world ends)
    size_t records = 0;       // edited resources
    bool following = false;   // the store calls the follower after each flush
};
Stats stats();
void reset_for_tests();

}  // namespace kc::rr
