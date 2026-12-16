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

// kiln#323: shadow nodes and their undirected links to native nodes and other shadow nodes, for combined connectivity
// (login repair, TreeConnected, shadow unlearn). Dead/hidden native ids not in `native` are filtered out.
struct ShadowNodeLinks {
    uint32_t id = 0;
    bool root = false;                     // linked directly to a native root, or virtual root (src == 0, is_root)
    std::vector<uint32_t> native_links;    // native node ids present in Graph
    std::vector<uint32_t> shadow_links;    // shadow node ids present in ShadowGraph (undirected)
};

struct ShadowGraph {
    std::vector<ShadowNodeLinks> nodes;
    std::unordered_map<uint32_t, size_t> at;                         // shadow id -> nodes index
    std::unordered_map<uint32_t, std::vector<uint32_t>> from_native; // native id -> adjacent shadow ids
    std::vector<uint32_t> root_shadows;                              // shadow ids with root == true
};

inline ShadowGraph make_shadow_graph(const Graph& native, const std::vector<ShadowNode>& shadow) {
    ShadowGraph sg;
    sg.nodes.reserve(shadow.size());
    for (const ShadowNode& s : shadow) {
        if (!s.id || sg.at.count(s.id)) continue;
        sg.at.emplace(s.id, sg.nodes.size());
        sg.nodes.push_back(ShadowNodeLinks{s.id, false, {}, {}});
    }
    auto add_unique = [](std::vector<uint32_t>& v, uint32_t x) {
        if (std::find(v.begin(), v.end(), x) == v.end()) v.push_back(x);
    };
    for (const ShadowNode& s : shadow) {
        auto self = sg.at.find(s.id);
        if (self == sg.at.end()) continue;
        const size_t si = self->second;
        for (const auto& [src, is_root] : s.from) {
            if (auto sit = sg.at.find(src); sit != sg.at.end()) {
                if (src != s.id) {
                    add_unique(sg.nodes[si].shadow_links, src);
                    add_unique(sg.nodes[sit->second].shadow_links, s.id);
                }
            } else if (auto nit = native.at.find(src); nit != native.at.end()) {
                if (is_root || native.nodes[nit->second].type == kRoot) sg.nodes[si].root = true;
                add_unique(sg.nodes[si].native_links, src);
                add_unique(sg.from_native[src], s.id);
            } else if (is_root && src == 0) {
                sg.nodes[si].root = true;  // virtual root fallback when every game root was hidden
            }
        }
        for (uint32_t dst : s.to) {
            if (auto sit = sg.at.find(dst); sit != sg.at.end()) {
                if (dst != s.id) {
                    add_unique(sg.nodes[si].shadow_links, dst);
                    add_unique(sg.nodes[sit->second].shadow_links, s.id);
                }
            } else if (auto nit = native.at.find(dst); nit != native.at.end()) {
                if (native.nodes[nit->second].type == kRoot) sg.nodes[si].root = true;
                add_unique(sg.nodes[si].native_links, dst);
                add_unique(sg.from_native[dst], s.id);
            }
        }
    }
    for (const ShadowNodeLinks& n : sg.nodes)
        if (n.root) sg.root_shadows.push_back(n.id);
    return sg;
}

namespace detail {

inline bool bit_set(const uint8_t masks[32], size_t idx) {
    return idx < 256 && ((masks[idx >> 3] >> (idx & 7)) & 1u) != 0;
}

inline bool any_unknown_mask_bit(const uint8_t masks[32], size_t known_count) {
    for (size_t i = known_count; i < 256; ++i)
        if (bit_set(masks, i)) return true;
    return false;
}

template <class NativeUnlocked, class ShadowUnlocked>
inline void walk_combined(const Graph& g, const ShadowGraph* sg, NativeUnlocked&& native_unlocked,
                          ShadowUnlocked&& shadow_unlocked, std::unordered_set<uint32_t>& reached_native,
                          std::unordered_set<uint32_t>& reached_shadow) {
    // Roots are seeded on the stack without entering reached_native, matching the game's walk:
    // a root's own bit/slot is reached only if an unlocked neighbour visits it.
    std::vector<uint32_t> native_stack(g.roots.begin(), g.roots.end());
    std::vector<uint32_t> shadow_stack;
    if (sg) {
        for (uint32_t sid : sg->root_shadows)
            if (shadow_unlocked(sid) && reached_shadow.insert(sid).second) shadow_stack.push_back(sid);
    }
    while (!native_stack.empty() || !shadow_stack.empty()) {
        while (!native_stack.empty()) {
            const uint32_t cur = native_stack.back();
            native_stack.pop_back();
            if (auto it = g.at.find(cur); it != g.at.end()) {
                for (uint32_t nb : g.nodes[it->second].links)
                    if (native_unlocked(nb) && reached_native.insert(nb).second) native_stack.push_back(nb);
            }
            if (sg) {
                if (auto sit = sg->from_native.find(cur); sit != sg->from_native.end()) {
                    for (uint32_t snb : sit->second)
                        if (shadow_unlocked(snb) && reached_shadow.insert(snb).second) shadow_stack.push_back(snb);
                }
            }
        }
        while (!shadow_stack.empty()) {
            const uint32_t cur = shadow_stack.back();
            shadow_stack.pop_back();
            auto it = sg->at.find(cur);
            if (it == sg->at.end()) continue;
            for (uint32_t snb : sg->nodes[it->second].shadow_links)
                if (shadow_unlocked(snb) && reached_shadow.insert(snb).second) shadow_stack.push_back(snb);
            for (uint32_t nnb : sg->nodes[it->second].native_links)
                if (native_unlocked(nnb) && reached_native.insert(nnb).second) native_stack.push_back(nnb);
        }
    }
}

}  // namespace detail

struct Plan {
    std::vector<int> strip;                       // slots to clear: unlocked nodes the game's walk would not reach
    std::vector<std::pair<int, uint8_t>> levels;  // slot -> its new level byte: a level above the node's maxLevel, cut to it
    bool empty() const { return strip.empty() && levels.empty(); }
};

// ids / level bytes: the list's `slots` entries (id 0 = a free slot). Ids the graph does not know are left alone (the login
// guard's strip takes out unknown ids before this; a shadow node's id is moved into the shadow table).
// When `sg` and `shadow_unlocked` are both non-null (kiln#323), native nodes reached through unlocked shadow bridges stay.
inline Plan plan(const Graph& g, const uint32_t* ids, const uint8_t* level_bytes, int slots,
                 const ShadowGraph* sg = nullptr, const std::unordered_set<uint32_t>* shadow_unlocked = nullptr) {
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
    const ShadowGraph* active_sg = (sg && shadow_unlocked && !shadow_unlocked->empty()) ? sg : nullptr;
    auto sh_unlocked = [&](uint32_t id) { return active_sg && shadow_unlocked->count(id) != 0; };
    std::unordered_set<uint32_t> reached, reached_shadow;
    detail::walk_combined(g, active_sg, unlocked, sh_unlocked, reached, reached_shadow);
    for (auto& [id, slot] : slot_of)
        if (unlocked(id) && !reached.count(id)) p.strip.push_back(slot);
    std::sort(p.strip.begin(), p.strip.end());
    // a slot taken out needs no level of its own
    std::erase_if(p.levels, [&](const std::pair<int, uint8_t>& l) { return std::binary_search(p.strip.begin(), p.strip.end(), l.first); });
    return p;
}

// kiln#323: combined connectivity for skills/TreeConnected(ui, tree): every set native mask bit in `masks` (up to 256)
// must be reachable from native roots through unlocked native nodes and unlocked shadow nodes.
template <class ShadowUnlocked>
inline bool connected_masks(const Graph& g, const ShadowGraph& sg, const uint8_t masks[32],
                            ShadowUnlocked&& shadow_unlocked) {
    const size_t n = std::min<size_t>(g.nodes.size(), 256);
    if (detail::any_unknown_mask_bit(masks, n)) return false;
    auto native_unlocked = [&](uint32_t id) {
        auto it = g.at.find(id);
        return it != g.at.end() && it->second < n && detail::bit_set(masks, it->second);
    };
    std::unordered_set<uint32_t> reached_native, reached_shadow;
    detail::walk_combined(g, &sg, native_unlocked, shadow_unlocked, reached_native, reached_shadow);
    for (size_t i = 0; i < n; ++i)
        if (detail::bit_set(masks, i) && !reached_native.count(g.nodes[i].id)) return false;
    return true;
}

// kiln#323: full combined connectivity over PlayerSkillsUi masks and a set of taken shadow nodes (shadow_linked):
// every unlocked native node AND every taken shadow node must stay reachable from roots.
inline bool connected_all_masks(const Graph& g, const ShadowGraph& sg, const uint8_t masks[32],
                                const std::unordered_set<uint32_t>& taken_shadow) {
    const size_t n = std::min<size_t>(g.nodes.size(), 256);
    if (detail::any_unknown_mask_bit(masks, n)) return false;
    auto native_unlocked = [&](uint32_t id) {
        auto it = g.at.find(id);
        return it != g.at.end() && it->second < n && detail::bit_set(masks, it->second);
    };
    auto sh_unlocked = [&](uint32_t id) { return taken_shadow.count(id) != 0; };
    std::unordered_set<uint32_t> reached_native, reached_shadow;
    detail::walk_combined(g, &sg, native_unlocked, sh_unlocked, reached_native, reached_shadow);
    for (size_t i = 0; i < n; ++i)
        if (detail::bit_set(masks, i) && !reached_native.count(g.nodes[i].id)) return false;
    for (uint32_t sid : taken_shadow)
        if (!reached_shadow.count(sid)) return false;
    return true;
}

// kiln#323: full combined connectivity over an UnlockedSkillNodes list and a set of taken shadow nodes (NodeSet unlearn):
// every known unlocked native node in the list AND every taken shadow node must stay reachable from roots.
inline bool connected_all_list(const Graph& g, const ShadowGraph& sg, const uint32_t* ids, const uint8_t* level_bytes,
                               int slots, const std::unordered_set<uint32_t>& taken_shadow) {
    std::unordered_map<uint32_t, int> slot_of;
    for (int i = 0; i < slots; ++i) {
        if (!ids[i] || !g.at.count(ids[i])) continue;
        slot_of.emplace(ids[i], i);
    }
    auto native_unlocked = [&](uint32_t id) {
        auto s = slot_of.find(id);
        if (s == slot_of.end()) return false;
        const RepairNode& n = g.nodes[g.at.at(id)];
        return n.max_level == 0 || level_bytes[s->second] >= 0x20;
    };
    auto sh_unlocked = [&](uint32_t id) { return taken_shadow.count(id) != 0; };
    std::unordered_set<uint32_t> reached_native, reached_shadow;
    detail::walk_combined(g, &sg, native_unlocked, sh_unlocked, reached_native, reached_shadow);
    for (const auto& [id, slot] : slot_of)
        if (native_unlocked(id) && !reached_native.count(id)) return false;
    for (uint32_t sid : taken_shadow)
        if (!reached_shadow.count(sid)) return false;
    return true;
}

}  // namespace kiln::skills::repair
