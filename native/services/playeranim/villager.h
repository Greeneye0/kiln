// SPDX-License-Identifier: MIT
// kiln.playeranim, portable part: the player's melee, block, hit, stun and die machines and harvest states nested under the villager
// graph 402df515's Main (villager combat, docs/re/villager-combat.md §4.2), the port of tools/animcook/anicook/villagergraph.py. It is
// compared with the Python byte for byte and report for report (tests/run.sh), so it follows the Python step for step: the rules are
// numbered in villagergraph.py's docstring. Fails closed: a merge that cannot be proven gives no graph and the reason. No Windows, no
// game, no Kiln API: tests/ runs it on the host.
#pragma once
#include <cstdint>
#include <functional>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

#include "blob.h"
#include "nlohmann/json.hpp"
#include "typedb.h"

namespace kpa {

constexpr const char* kVillagerGraph = "402df515-5965-4b01-a17b-17d482a91af4";  // the resource the villager merge reads and serves

// VillagerFightStyle, in its order (Kiln.Creatures): the style's key (camelCase, as blocks write it) and its state in the player's
// melee machine SM_Melee_Attack_FullBody.
struct VillagerStyle {
    const char* key;
    const char* state;
};
extern const VillagerStyle kVillagerStyles[5];

struct VillagerMergeResult {
    std::optional<Bytes> legacy;    // 33.x merge from these same inputs before any ranged additions
    std::optional<Bytes> graph;     // the merged villager graph, only when report["graph"] is "merged"
    nlohmann::ordered_json report;  // villagergraph's report, field for field
    std::vector<uint32_t> entered;  // merged: every state-input id the merged graph compares, sorted, once each (entry_ids())
    double ms = 0;                  // the whole merge
};

// villagergraph.merge. `villager`, `player`: the game's two graphs (null: not there). `missing_field`: a lab switch, a field name the
// merge takes as missing from every type (as kiln.playeranim's own merge has it).
VillagerMergeResult merge_villager(const Bytes* villager, const Bytes* player, const TypeDb& types, const std::string& missing_field = std::string());

// The state-input ids an animation graph compares (usedInputIds), sorted, once each. Throws when the bytes are not such a graph
// with these types.
std::vector<uint32_t> graph_entered_ids(const Bytes& graph, const TypeDb& types);

// Private resources precede their owner graph in publication order. A failed
// conversion leaves the original crafter graph untouched.
struct CrafterResource {
    Guid id;
    uint32_t type;
    Bytes bytes;
};
struct CrafterMerge {
    std::vector<CrafterResource> assets;
    Bytes graph;
};
using ResourceReader = std::function<bool(const Guid&, uint32_t, Bytes*)>;
CrafterMerge merge_crafter(const Bytes& combat, const Bytes& original, const Guid& hierarchy,
                           const TypeDb& types, const ResourceReader& read);

// Rule 3: FNV-1a-32 of "kiln.villager.<role>".
uint32_t villager_node_id(std::string_view role);

}  // namespace kpa
