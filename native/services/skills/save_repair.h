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
//
// kiln#395: a game tree another mod made bigger than 256 nodes. The game has 256 mask bits, one per tree position, so only that mod
// knows whether a character has learned a game node past position 255 ("unseen" here). Kiln never calls a tree disconnected, and
// never takes a node out, for state it can't see: an unseen node counts as learned wherever a "no" would follow from it, and as
// not learned wherever a "yes" would. One exception, after the fact: the join check itself said "not linked" (rescue_plan), and
// the alternative is its reset of the whole tree. A tree of 256 nodes or fewer has no unseen node, and nothing here differs for it.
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

// kiln-game-value: kept: PlayerSkillsUi's mask bits, one per tree index (SkillUiRebuild; docs/re/abilities.md)
inline constexpr uint32_t kMaskBits = 256;

struct Graph {
    std::vector<RepairNode> nodes;
    std::unordered_map<uint32_t, size_t> at;  // id -> nodes index
    std::vector<uint32_t> roots;              // type Root, in tree order (the game's root list)
    bool unseen = false;                      // kiln#395: a node that isn't a root sits past the mask bits
};

inline bool is_unseen(const RepairNode& n) { return n.index >= kMaskBits && n.type != kRoot; }

inline Graph make_graph(std::vector<RepairNode> nodes) {
    Graph g;
    g.nodes = std::move(nodes);
    for (size_t i = 0; i < g.nodes.size(); ++i) {
        g.at.emplace(g.nodes[i].id, i);
        if (g.nodes[i].type == kRoot) g.roots.push_back(g.nodes[i].id);
        g.unseen |= is_unseen(g.nodes[i]);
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
// kiln#395: the list holds ids, so an unseen node in it is known to be learned; one that isn't may still be (the other mod's own
// store). unseen_learned true: it counts as learned, so only what is cut off either way is taken out. False: only what the list
// says counts (could_shadow_bridge_any, rescue_plan, and the login guard's log line about what it left).
template <class IsShadowUnlocked>
inline Plan plan_combined(const Graph& g, const ShadowGraph* sg, bool bridges_enabled, IsShadowUnlocked&& shadow_unlocked,
                          const uint32_t* ids, const uint8_t* level_bytes, int slots, bool unseen_learned = true) {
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
    auto walkable = [&](uint32_t id) { return unlocked(id) || (unseen_learned && is_unseen(g.nodes[g.at.at(id)])); };
    std::unordered_set<uint32_t> reached_native, reached_shadow;
    walk_combined(g, sg, bridges_enabled, walkable, shadow_unlocked, reached_native, reached_shadow);
    for (auto& [id, slot] : slot_of)
        if (unlocked(id) && !reached_native.count(id)) p.strip.push_back(slot);
    std::sort(p.strip.begin(), p.strip.end());
    // a slot taken out needs no level of its own
    std::erase_if(p.levels, [&](const std::pair<int, uint8_t>& l) { return std::binary_search(p.strip.begin(), p.strip.end(), l.first); });
    return p;
}

// ids / level bytes: the list's `slots` entries (id 0 = a free slot). Ids the graph does not know are left alone (the login
// guard's strip takes out unknown ids before this; a shadow node's id is moved into the shadow table).
inline Plan plan(const Graph& g, const uint32_t* ids, const uint8_t* level_bytes, int slots, bool unseen_learned = true) {
    return plan_combined(g, nullptr, false, [](uint32_t) { return false; }, ids, level_bytes, slots, unseen_learned);
}

// kiln#395: the join check itself said "not linked to a root" of a list the login repair passed: a node past position 255 that the
// repair kept a branch for is not learned after all, or another mod's check knows none of Kiln's bridges. What to take out before
// that check is asked again. `listed`: plan_combined with unseen_learned false, so what the list says alone (through Kiln's
// bridges). When that takes out nothing: the game's own walk, without shadow nodes and unseen ones that aren't listed. When neither
// takes a node out: empty, and the "no" stands. A plan that isn't empty takes at least one node out, so asking again ends.
inline Plan rescue_plan(const Graph& g, Plan listed, const uint32_t* ids, const uint8_t* level_bytes, int slots) {
    if (listed.strip.empty()) listed = plan(g, ids, level_bytes, slots, false);
    if (listed.strip.empty()) return {};
    return listed;
}

// kiln#395: how often the check is asked again for one list. Two rounds are the most rescue_plan needs. Another mod that puts a node
// back before every check would keep a player's join waiting for ever, which is worse than the reset: past the limit the "no" stands.
class RescueRounds {
  public:
    static constexpr int kMax = 4;
    static constexpr uint64_t kWindowMs = 10'000;  // rounds come one per step; the list's place in memory is another player's later
    bool next(uintptr_t list, uint64_t now_ms) {
        std::erase_if(rounds_, [&](const auto& e) { return now_ms - e.second.first >= kWindowMs; });
        return ++rounds_.try_emplace(list, now_ms, 0).first->second.second <= kMax;
    }

  private:
    std::unordered_map<uintptr_t, std::pair<uint64_t, int>> rounds_;  // list -> when its first round was, how many
};

// True when the character's native list currently has at least one unreached node that could be kept if carried shadow data
// unlocked one or more shadow nodes of this tree (so the login guard should wait briefly for gameShadow before repairing).
// kiln#395: on what the list says alone. A node that may hang on an unseen one is worth the wait: without the shadow node that
// holds it, the join check itself could say "not connected".
template <class IsShadowUnlocked>
inline bool could_shadow_bridge_any(const Graph& g, const ShadowGraph* sg, bool bridges_enabled, IsShadowUnlocked&& cur_shadow,
                                    const uint32_t* ids, const uint8_t* level_bytes, int slots) {
    if (!bridges_enabled || !sg || sg->native_to_shadow.empty()) return false;
    const Plan cur = plan_combined(g, sg, true, cur_shadow, ids, level_bytes, slots, false);
    if (cur.strip.empty()) return false;
    const Plan best = plan_combined(g, sg, true, [](uint32_t) { return true; }, ids, level_bytes, slots, false);
    return best.strip.size() < cur.strip.size();
}

// Combined connectivity check matching the game's TreeConnected(ui, tree) on PlayerSkillsUi masks[4] plus the shadow table.
// check_shadow_nodes: true during unlearn (no shadow node may be left stranded either), false inside LoginCheck (an orphaned
// shadow entry in carried data must never make the game wipe the character's valid native tree).
// kiln#395: false only for what is cut off whatever the unseen nodes are (they count as learned, and none of them is asked for).
// On a tree with unseen nodes "true" is therefore not the whole answer: unseen_verdict below.
template <class IsShadowUnlocked>
inline bool masks_connected(const Graph& g, const ShadowGraph* sg, bool bridges_enabled, const uint64_t ui_masks[4],
                            IsShadowUnlocked&& shadow_unlocked, bool check_shadow_nodes) {
    auto native_unlocked = [&](uint32_t id) {
        auto it = g.at.find(id);
        if (it == g.at.end()) return false;
        const uint32_t idx = g.nodes[it->second].index;
        return idx >= kMaskBits || ((ui_masks[idx >> 6] >> (idx & 63)) & 1ull) != 0;
    };
    std::unordered_set<uint32_t> reached_native, reached_shadow;
    walk_combined(g, sg, bridges_enabled, native_unlocked, shadow_unlocked, reached_native, reached_shadow);
    uint64_t reached_masks[4] = {};
    for (uint32_t id : reached_native) {
        const uint32_t idx = g.nodes[g.at.at(id)].index;
        if (idx < kMaskBits) reached_masks[idx >> 6] |= (uint64_t{1} << (idx & 63));
    }
    if (std::memcmp(reached_masks, ui_masks, sizeof reached_masks) != 0) return false;
    if (check_shadow_nodes && sg) {
        for (const auto& [sid, _] : sg->nodes) {
            if (shadow_unlocked(sid) && !reached_shadow.count(sid)) return false;
        }
    }
    return true;
}

// kiln#395: what Kiln makes of the connectivity answer of the game (or of the mod that made its tree bigger than 256 nodes) on a
// tree with unseen nodes. That answer knows them, but no shadow node; Kiln knows the shadow nodes, but not them.
enum class Unseen : uint8_t {
    kKeep,    // the answer stands
    kYes,     // a "no" that a learned shadow bridge explains: connected
    kNo,      // a "yes" of an unlearn that leaves a learned shadow node cut off, whatever the unseen nodes are: not connected
    kUnsure,  // a "no" of an unlearn that a bridge may explain, but the unlearned node may have held an unseen one: it stands
};

// `answer`: what the game's check said about `ui_masks`. `join`: the join check, where a "no" resets the whole tree (a "yes" there
// takes nothing from anyone; shadow nodes are not asked for). Else an unlearn, where a "no" only refuses it: `unlearned` is the node
// it took a level of (0: not known).
template <class IsShadowUnlocked>
inline Unseen unseen_verdict(const Graph& g, const ShadowGraph& sg, const uint64_t ui_masks[4], IsShadowUnlocked&& shadow_unlocked,
                             bool answer, bool join, uint32_t unlearned) {
    if (answer && join) return Unseen::kKeep;
    auto node = [&](uint32_t id) -> const RepairNode* {
        auto it = g.at.find(id);
        return it == g.at.end() ? nullptr : &g.nodes[it->second];
    };
    const RepairNode* taken = unlearned ? node(unlearned) : nullptr;
    // learned for sure, and maybe learned: every unseen node but one whose only level was just unlearned
    auto sure = [&](uint32_t id) {
        const RepairNode* n = node(id);
        return n && n->index < kMaskBits && ((ui_masks[n->index >> 6] >> (n->index & 63)) & 1ull) != 0;
    };
    auto maybe = [&](uint32_t id) {
        const RepairNode* n = node(id);
        return sure(id) || (n && is_unseen(*n) && !(n == taken && n->max_level == 0));
    };
    std::unordered_set<uint32_t> may_native, may_shadow;
    walk_combined(g, &sg, true, maybe, shadow_unlocked, may_native, may_shadow);
    if (!join)
        for (const auto& [sid, _] : sg.nodes)
            if (shadow_unlocked(sid) && !may_shadow.count(sid)) return Unseen::kNo;
    if (answer) return Unseen::kKeep;
    for (const RepairNode& n : g.nodes)
        if (sure(n.id) && !may_native.count(n.id)) return Unseen::kKeep;  // cut off either way

    // does a learned bridge reach a game node the game's own walk does not?
    std::unordered_set<uint32_t> sure_native, sure_shadow, alone_may, alone_sure, no_shadow;
    walk_combined(g, &sg, true, sure, shadow_unlocked, sure_native, sure_shadow);
    walk_combined(g, nullptr, false, maybe, shadow_unlocked, alone_may, no_shadow);
    walk_combined(g, nullptr, false, sure, shadow_unlocked, alone_sure, no_shadow);
    if (may_native.size() == alone_may.size() && sure_native.size() == alone_sure.size()) return Unseen::kKeep;
    if (join) return Unseen::kYes;

    // An unlearn cuts something off only next to the node it took: every neighbour that is or may be learned has to hang on what is
    // learned for sure.
    if (sure(unlearned)) return Unseen::kYes;  // it still has a level
    auto held = [&](uint32_t id) {  // a game node next to it
        const RepairNode* n = node(id);
        if (!n || n->type == kRoot || !maybe(id) || sure_native.count(id)) return true;
        if (!is_unseen(*n)) return false;
        for (uint32_t nb : n->links)
            if (const RepairNode* o = node(nb); o && (o->type == kRoot || sure_native.count(nb))) return true;
        auto it = sg.native_to_shadow.find(id);
        return it != sg.native_to_shadow.end() &&
               std::any_of(it->second.begin(), it->second.end(), [&](uint32_t sid) { return sure_shadow.count(sid) != 0; });
    };
    auto shadow_held = [&](uint32_t sid) { return !shadow_unlocked(sid) || sure_shadow.count(sid) != 0; };
    if (taken) {
        auto it = sg.native_to_shadow.find(unlearned);
        const bool ok = std::all_of(taken->links.begin(), taken->links.end(), held) &&
                        (it == sg.native_to_shadow.end() || std::all_of(it->second.begin(), it->second.end(), shadow_held));
        return ok ? Unseen::kYes : Unseen::kUnsure;
    }
    auto it = sg.nodes.find(unlearned);
    if (it == sg.nodes.end()) return Unseen::kUnsure;
    const bool ok = std::all_of(it->second.native_adj.begin(), it->second.native_adj.end(), held) &&
                    std::all_of(it->second.shadow_adj.begin(), it->second.shadow_adj.end(), shadow_held);
    return ok ? Unseen::kYes : Unseen::kUnsure;
}

// Combined connectivity check against an UnlockedSkillNodes slot list (used inside NodeSet when unlearning a shadow node).
// kiln#395: as masks_connected, false only for what is cut off whatever the unseen nodes outside the list are.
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
    auto walkable = [&](uint32_t id) { return native_unlocked(id) || is_unseen(g.nodes[g.at.at(id)]); };
    std::unordered_set<uint32_t> reached_native, reached_shadow;
    walk_combined(g, sg, bridges_enabled, walkable, shadow_unlocked, reached_native, reached_shadow);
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
