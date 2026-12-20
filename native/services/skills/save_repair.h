// SPDX-License-Identifier: MIT
// kiln.skills (kiln#236): the login guard's repair of a joining character's UnlockedSkillNodes against the tree the worlds load:
// a save made under other edits of the game's tree (a node hidden, a link taken away, a maxLevel lowered, or a mod with such edits
// removed) passes the game's join check instead of losing the whole tree. Pure: no game calls, host-tested
// (tests/tree_edit_test.cpp; tools/kfc/tests/test_skilltree_edits.py on the game's own resource).
//
// The game's join check (player_skilltree, once per spawn) resets the whole tree for free when any rule fails. These are its
// rules as read on server 27094742 (docs/re/abilities.md "Expanding the skill tree"; dev32/out/skilltree-236/re):
//  - SkillUiRebuild (0x93eef0): a node with levels (maxLevel > 0) sets its mask bit only at a level byte >= 0x20 (level 1+); a
//    node without levels sets it whatever its level byte. An id the tree does not know fails it (the strip before this).
//  - LevelsValid (0x981600): every set bit of a node with levels needs 1 <= level <= maxLevel.
//  - TreeConnected (0x9815b0, walk 0x93f880): a depth-first walk from the type-Root nodes over each visited node's
//    outgoingLinks then incomingLinks (direction ignored), stepping only into nodes whose bit is set; every set bit must be
//    reached. A root's own bit is not set by seeding it.
// The repair keeps everything those rules accept and changes only what they would reject: a level above the node's maxLevel is
// cut to it, and an unlocked node the walk does not reach is taken out (its points come back: points are derived, never stored).
#pragma once
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "tree.h"

namespace kiln::skills::repair {

struct Graph {
    std::vector<RepairNode> nodes;
    std::unordered_map<uint32_t, size_t> at;  // id -> nodes index
    std::vector<uint32_t> roots;              // type Root, in tree order (the game's root list)
};

inline Graph make_graph(std::vector<RepairNode> nodes) {
    Graph g;
    g.nodes = std::move(nodes);
    for (size_t i = 0; i < g.nodes.size(); ++i) {
        g.at.emplace(g.nodes[i].id, i);
        if (g.nodes[i].type == kRoot) g.roots.push_back(g.nodes[i].id);
    }
    return g;
}

// kiln#323: undirected adjacency of the tree's shadow nodes and their bridges to non-root native nodes.
struct ShadowGraphNode {
    bool has_root = false;             // incoming/outgoing link to a native root, a mod's root (kiln#355) or the rootless entry marker
    bool root = false;                 // kiln#355: this node is a mod's root (never taken; its walk seeds and bridges like a learned node)
    std::vector<uint32_t> shadow_adj;  // adjacent shadow node ids (undirected, deduped; never a mod's root: its neighbours have has_root)
    std::vector<uint32_t> native_adj;  // adjacent non-root native node ids (deduped)
};

struct ShadowGraph {
    std::unordered_map<uint32_t, ShadowGraphNode> nodes;
    std::unordered_map<uint32_t, std::vector<uint32_t>> native_to_shadow;  // non-root native id -> adjacent shadow ids
    // kiln#355: a mod's root is linked with a game node (a bridge from a node that counts as learned for every player): the
    // connectivity checks must walk the combined graph even for a player with no shadow node taken
    bool root_bridges = false;
};

inline ShadowGraph make_shadow_graph(const std::vector<ShadowNode>& shadow_nodes, const Graph* native = nullptr) {
    ShadowGraph sg;
    for (const ShadowNode& s : shadow_nodes) sg.nodes.emplace(s.id, ShadowGraphNode{}).first->second.root = s.root;
    auto is_mod_root = [&](uint32_t id) {
        auto it = sg.nodes.find(id);
        return it != sg.nodes.end() && it->second.root;
    };
    auto is_native_root = [&](uint32_t id) {
        if (!native) return false;
        auto it = native->at.find(id);
        return it != native->at.end() && native->nodes[it->second].type == kRoot;
    };
    auto add_unique = [](std::vector<uint32_t>& v, uint32_t x) {
        if (std::find(v.begin(), v.end(), x) == v.end()) v.push_back(x);
    };
    for (const ShadowNode& s : shadow_nodes) {
        auto link_end = [&](uint32_t other, bool known_root) {
            if (s.root) {
                // kiln#355: a mod's root. Its shadow neighbours record it as their root (their own lists hold the same link); a game
                // node linked with it is a bridge whose shadow end is always learned
                if (other == s.id || other == 0 || sg.nodes.count(other) || is_native_root(other)) return;
                if (!native || native->at.count(other)) {
                    add_unique(sg.nodes[s.id].native_adj, other);
                    add_unique(sg.native_to_shadow[other], s.id);
                    sg.root_bridges = true;
                }
                return;
            }
            if (known_root || is_native_root(other) || is_mod_root(other)) {
                sg.nodes[s.id].has_root = true;
                return;
            }
            if (other == s.id || other == 0) return;
            if (sg.nodes.count(other)) {
                add_unique(sg.nodes[s.id].shadow_adj, other);
                add_unique(sg.nodes[other].shadow_adj, s.id);
            } else if (!native || native->at.count(other)) {
                add_unique(sg.nodes[s.id].native_adj, other);
                add_unique(sg.native_to_shadow[other], s.id);
            }
        };
        for (const auto& [src, root] : s.from) link_end(src, root);
        for (uint32_t dst : s.to) link_end(dst, false);
    }
    return sg;
}

// Walks from all native roots, all mods' roots (kiln#355) and all unlocked root-linked shadow nodes over:
//  - native <-> native links (g)
//  - native -> shadow bridge links (sg, always allowed: kiln#286)
//  - shadow <-> shadow links (sg)
//  - shadow -> native bridge links (sg, only when bridges_enabled is true: kiln#323); a mod's root is such a shadow end, always
//    learned
// Native roots themselves are never placed in reached_native (matching the game's TreeConnected walk); a mod's root is in
// reached_shadow, but it is never taken (shadow_unlocked is false for it), so no check asks for it.
template <class IsNativeUnlocked, class IsShadowUnlocked>
inline void walk_combined(const Graph& g, const ShadowGraph* sg, bool bridges_enabled, IsNativeUnlocked&& native_unlocked,
                          IsShadowUnlocked&& shadow_unlocked, std::unordered_set<uint32_t>& reached_native,
                          std::unordered_set<uint32_t>& reached_shadow) {
    struct Step {
        uint32_t id;
        bool shadow;
    };
    std::vector<Step> stack;
    stack.reserve(g.roots.size() + (sg ? sg->nodes.size() : 0));
    for (uint32_t root : g.roots) stack.push_back({root, false});
    if (sg) {
        for (const auto& [sid, info] : sg->nodes) {
            if ((info.root || (info.has_root && shadow_unlocked(sid))) && reached_shadow.insert(sid).second) stack.push_back({sid, true});
        }
    }
    while (!stack.empty()) {
        const Step cur = stack.back();
        stack.pop_back();
        if (!cur.shadow) {
            auto it = g.at.find(cur.id);
            if (it != g.at.end()) {
                for (uint32_t nb : g.nodes[it->second].links) {
                    auto nit = g.at.find(nb);
                    if (nit == g.at.end() || g.nodes[nit->second].type == kRoot) continue;
                    if (native_unlocked(nb) && reached_native.insert(nb).second) stack.push_back({nb, false});
                }
            }
            if (sg) {
                auto sit = sg->native_to_shadow.find(cur.id);
                if (sit != sg->native_to_shadow.end()) {
                    for (uint32_t sid : sit->second) {
                        if (shadow_unlocked(sid) && reached_shadow.insert(sid).second) stack.push_back({sid, true});
                    }
                }
            }
        } else if (sg) {
            auto sit = sg->nodes.find(cur.id);
            if (sit == sg->nodes.end()) continue;
            for (uint32_t snb : sit->second.shadow_adj) {
                if (shadow_unlocked(snb) && reached_shadow.insert(snb).second) stack.push_back({snb, true});
            }
            if (bridges_enabled) {
                for (uint32_t nnb : sit->second.native_adj) {
                    auto nit = g.at.find(nnb);
                    if (nit == g.at.end() || g.nodes[nit->second].type == kRoot) continue;
                    if (native_unlocked(nnb) && reached_native.insert(nnb).second) stack.push_back({nnb, false});
                }
            }
        }
    }
}

struct Plan {
    std::vector<int> strip;                       // slots to clear: unlocked nodes the game's walk would not reach
    std::vector<std::pair<int, uint8_t>> levels;  // slot -> its new level byte: a level above the node's maxLevel, cut to it
    bool empty() const { return strip.empty() && levels.empty(); }
};

// kiln#323: login repair over the combined native + shadow graph. When bridges_enabled is false (or sg is null, or
// shadow_unlocked answers false for every shadow node), this reduces exactly to the game's native-only walk.
template <class IsShadowUnlocked>
inline Plan plan_combined(const Graph& g, const ShadowGraph* sg, bool bridges_enabled, IsShadowUnlocked&& shadow_unlocked,
                          const uint32_t* ids, const uint8_t* level_bytes, int slots) {
    Plan p;
    std::unordered_map<uint32_t, int> slot_of;  // first slot of an id
    std::vector<uint8_t> lv(level_bytes, level_bytes + slots);
    for (int i = 0; i < slots; ++i) {
        if (!ids[i]) continue;
        auto it = g.at.find(ids[i]);
        if (it == g.at.end()) continue;
        slot_of.emplace(ids[i], i);
        const RepairNode& n = g.nodes[it->second];
        if (n.max_level > 0 && (lv[i] >> 5) > n.max_level) {
            lv[i] = static_cast<uint8_t>((n.max_level << 5) | (lv[i] & 0x1f));
            p.levels.emplace_back(i, lv[i]);
        }
    }
    auto unlocked = [&](uint32_t id) {
        auto s = slot_of.find(id);
        if (s == slot_of.end()) return false;
        const RepairNode& n = g.nodes[g.at.at(id)];
        return n.max_level == 0 || lv[s->second] >= 0x20;
    };
    std::unordered_set<uint32_t> reached_native, reached_shadow;
    walk_combined(g, sg, bridges_enabled, unlocked, shadow_unlocked, reached_native, reached_shadow);
    for (auto& [id, slot] : slot_of)
        if (unlocked(id) && !reached_native.count(id)) p.strip.push_back(slot);
    std::sort(p.strip.begin(), p.strip.end());
    // a slot taken out needs no level of its own
    std::erase_if(p.levels, [&](const std::pair<int, uint8_t>& l) { return std::binary_search(p.strip.begin(), p.strip.end(), l.first); });
    return p;
}

// ids / level bytes: the list's `slots` entries (id 0 = a free slot). Ids the graph does not know are left alone (the login
// guard's strip takes out unknown ids before this; a shadow node's id is moved into the shadow table).
inline Plan plan(const Graph& g, const uint32_t* ids, const uint8_t* level_bytes, int slots) {
    return plan_combined(g, nullptr, false, [](uint32_t) { return false; }, ids, level_bytes, slots);
}

// True when the character's native list currently has at least one unreached node that could be kept if carried shadow data
// unlocked one or more shadow nodes of this tree (so the login guard should wait briefly for gameShadow before repairing).
template <class IsShadowUnlocked>
inline bool could_shadow_bridge_any(const Graph& g, const ShadowGraph* sg, bool bridges_enabled, IsShadowUnlocked&& cur_shadow,
                                    const uint32_t* ids, const uint8_t* level_bytes, int slots) {
    if (!bridges_enabled || !sg || sg->native_to_shadow.empty()) return false;
    const Plan cur = plan_combined(g, sg, true, cur_shadow, ids, level_bytes, slots);
    if (cur.strip.empty()) return false;
    const Plan best = plan_combined(g, sg, true, [](uint32_t) { return true; }, ids, level_bytes, slots);
    return best.strip.size() < cur.strip.size();
}

// Combined connectivity check matching the game's TreeConnected(ui, tree) on PlayerSkillsUi masks[4] plus the shadow table.
// check_shadow_nodes: true during unlearn (no shadow node may be left stranded either), false inside LoginCheck (an orphaned
// shadow entry in carried data must never make the game wipe the character's valid native tree).
template <class IsShadowUnlocked>
inline bool masks_connected(const Graph& g, const ShadowGraph* sg, bool bridges_enabled, const uint64_t ui_masks[4],
                            IsShadowUnlocked&& shadow_unlocked, bool check_shadow_nodes) {
    auto native_unlocked = [&](uint32_t id) {
        auto it = g.at.find(id);
        if (it == g.at.end()) return false;
        const uint32_t idx = g.nodes[it->second].index;
        return idx < 256 && ((ui_masks[idx >> 6] >> (idx & 63)) & 1ull) != 0;
    };
    std::unordered_set<uint32_t> reached_native, reached_shadow;
    walk_combined(g, sg, bridges_enabled, native_unlocked, shadow_unlocked, reached_native, reached_shadow);
    uint64_t reached_masks[4] = {};
    for (uint32_t id : reached_native) {
        const uint32_t idx = g.nodes[g.at.at(id)].index;
        if (idx < 256) reached_masks[idx >> 6] |= (uint64_t{1} << (idx & 63));
    }
    if (std::memcmp(reached_masks, ui_masks, sizeof reached_masks) != 0) return false;
    if (check_shadow_nodes && sg) {
        for (const auto& [sid, _] : sg->nodes) {
            if (shadow_unlocked(sid) && !reached_shadow.count(sid)) return false;
        }
    }
    return true;
}

// Combined connectivity check against an UnlockedSkillNodes slot list (used inside NodeSet when unlearning a shadow node).
template <class IsShadowUnlocked>
inline bool list_connected(const Graph& g, const ShadowGraph* sg, bool bridges_enabled, const uint32_t* ids,
                           const uint8_t* level_bytes, int slots, IsShadowUnlocked&& shadow_unlocked, bool check_shadow_nodes) {
    std::unordered_map<uint32_t, int> slot_of;
    for (int i = 0; i < slots; ++i) {
        if (!ids[i]) continue;
        if (!g.at.count(ids[i])) continue;
        slot_of.emplace(ids[i], i);
    }
    auto native_unlocked = [&](uint32_t id) {
        auto s = slot_of.find(id);
        if (s == slot_of.end()) return false;
        const RepairNode& n = g.nodes[g.at.at(id)];
        return n.max_level == 0 || level_bytes[s->second] >= 0x20;
    };
    std::unordered_set<uint32_t> reached_native, reached_shadow;
    walk_combined(g, sg, bridges_enabled, native_unlocked, shadow_unlocked, reached_native, reached_shadow);
    for (const auto& [id, slot] : slot_of) {
        if (native_unlocked(id) && !reached_native.count(id)) return false;
    }
    if (check_shadow_nodes && sg) {
        for (const auto& [sid, _] : sg->nodes) {
            if (shadow_unlocked(sid) && !reached_shadow.count(sid)) return false;
        }
    }
    return true;
}

}  // namespace kiln::skills::repair
