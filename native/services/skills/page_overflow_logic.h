// SPDX-License-Identifier: MIT
// kiln.skills page overflow (kiln#274), the pure part: lets the client SKILLS page draw, hover, learn, unlearn and link
// every node of the tree, past the 256-node, 512-link, 32-root, 8-neighbour and 256-visited arrays inside the page's UI
// state block (SkillTreePageState), without patching game bytes or changing the block's size. Plain C++20 over
// canvas::Mem and GameOps (the game's own page functions), so tests/test_page_overflow.cpp runs it on the host against
// an emulation of those functions. page_overflow.cpp is the game side; symbols, constants and the measured builds are in
// sigdb client.d/skills-page.json (tests/page_overflow_sigdb_test.py).
//
// How the page works (client 27093864; the same code on every qualified build): skills/TreePage keeps one state block per
// page. On its first frame skills/TreePageInit copies the nodes of G38UiPlayData::records into `entries` (256 at most:
// the rest are dropped, which is kiln#274), the roots into `roots` (32), the links into `links` (512) and each entry's
// neighbours (8). Every frame the page projects `entries`, runs skills/TreePageUpdate (reachability over `links`), takes
// r13 = &entries[active], scans `entries` for the highest-cost learnable node (the HUD badge), walks the roots in
// respec mode (skills/TreePageRootWalk, an int3 at 256 visited nodes), draws `entries` (skills/TreePageDrawNodes: per
// entry the hover check, then skills/TreePageDrawNode, which hovers, selects and draws), draws `links`
// (skills/TreePageDrawLink) and hands r13 to the hover, learn and tooltip code. The HUD badge check runs Init, Update and
// skills/TreePageBestNode on a second block of the same layout.
//
// What Kiln does when a tree does not fit (any array would drop something): the game's Init runs as always, then Kiln
// keeps the whole tree in a sidecar keyed by the block (Sidecar) and serves the hooked functions from it:
//   Update      projects every node, computes reachability over every link, and leaves the block a few proxy slots:
//               entries[0] = the active node (so the page's r13 points at it), entries[1] = the best node (so the page's
//               own badge scan sees the true maximum), one root and one link (so the page calls RootWalk and DrawLink
//               once each).
//   RootWalk    walks every root over the full adjacency into a visited set with no limit (no int3).
//   CanUnlearn  answers from the full adjacency and that set.
//   DrawNodes   runs the game's DrawNodes over one slot whose hover check fails; its one DrawNode call draws every node
//               (the DrawNode hook fans out, each node the game's own widget in the game's UI scope) and makes each
//               node's hover check as the game's loop would; then the game's loop gets a second slot whose check passes
//               exactly when one of the nodes passed, so the game's own epilogue writes the hover offset, the hover timer,
//               the hover sound and the selection as for that node.
//   DrawLink    draws every link through two scratch slots at the top of `entries`.
//   BestNode    answers from all nodes (the HUD badge) through the last slot of `entries`.
// Another DLL may put its own tree into the page from a hook on skills/TreePageUpdate. Update calls the chain
// every frame. On a served block it passes zero links (the game's Update then returns immediately). A block with
// another DLL's records goes to the game's functions until Init restores the game tree.
// After DrawNodes, until the next Update, the block holds a few slots again: r13's node, the picked, selected, hovered
// and nearest nodes (one copy each), with active / selected / hovered / nearest pointing at them, so the hover, learn
// and tooltip code (and anything else of the game's between two frames) sees the page as the game would, and every index
// it writes back names a slot. Trees that fit never get a sidecar: every hook passes straight through to the game.
#pragma once

#include <algorithm>
#include <atomic>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <functional>
#include <limits>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "canvas_logic.h"
#include "services/kiln_skills_canvas.h"

namespace kiln::skills::page_overflow {

using canvas::Mem;
using canvas::at;

// kiln-game-value: not a game value: Kiln's own upper bound on the nodes a sidecar keeps (the tree builder's limit)
inline constexpr uint32_t kMaxPageNodes = KILN_SKILLS_CANVAS_MAX_NODES;
// kiln-game-value: not a game value: Kiln's own upper bound on the links a sidecar keeps
inline constexpr uint32_t kMaxPageLinks = 16384u;
// kiln-game-value: not a game value: Kiln's own upper bound on the records map's capacity it walks
inline constexpr uint64_t kMaxMapCap = 1ull << 16;
// kiln-game-value: not a game value: Kiln's own upper bound on a page entry's size
inline constexpr int64_t kMaxEntrySize = 512;
// kiln-game-value: not a game value: updates after which the sidecar of a block no update reaches any more is dropped
inline constexpr uint64_t kIdleUpdates = 4096;
// kiln-game-value: kiln.types keen::SkillNodeType.ActiveSkill (docs/re/progression.md; tree.h's kActive): has its icon
inline constexpr uint8_t kSkillWithIcon = 2;

// Every offset and cap comes from sigdb client.d/skills-page.json (captured from the page's instructions per build).
struct PageLayout {
    int64_t state_size = -1;
    int64_t entries = -1, entry_size = -1, node_count = -1, node_cap = -1;
    int64_t roots = -1, root_count = -1, root_cap = -1;
    int64_t links = -1, link_count = -1, link_cap = -1;
    int64_t visited = -1, visited_count = -1;
    int64_t ui_records = -1;
    int64_t canvas = -1, canvas_zoom = -1, canvas_centre = -1, canvas_size = -1;
    int64_t min_dist = -1, nearest = -1, hovered = -1, active = -1, selected = -1;
    int64_t none_index = -1;
    int64_t entry_screen_pos = -1, entry_visible = -1, entry_dist = -1, entry_hovered = -1;
    int64_t entry_unlock_time = -1, entry_reachable = -1, entry_neighbor_count = -1, entry_record = -1;
    int64_t neighbor_cap = -1;
    int64_t map_bits = -1, map_cap = -1, map_values = -1;
    int64_t links_ptr = -1, links_count = -1, link_from = -1, link_to = -1, link_stride = -1;
    int64_t rec_size = -1, rec_type = -1, rec_pos = -1, rec_cost = -1;
    int64_t rec_max_level = -1, rec_level = -1, rec_unlocked = -1;
    int64_t app_input = -1, gamepad_flag = -1;

    bool ok() const {
        auto in = [](int64_t v, int64_t lo, int64_t hi) { return v >= lo && v <= hi; };
        // kiln-game-value: not a game value: Kiln's sanity bounds on captured offsets and sizes
        const int64_t kStateMax = 1 << 18, kField = 1 << 12;
        if (!in(state_size, 64, kStateMax)) return false;
        // the proxy slots need eight inline entries (five slots between frames, three scratch slots at the top), and the
        // scratch slots' indices fit DrawLink's 16-bit pairs
        if (!in(entry_size, 16, kMaxEntrySize) || !in(node_cap, 8, 0xffff) || !in(link_cap, 1, kStateMax) ||
            !in(root_cap, 1, kField) || !in(neighbor_cap, 1, kField) || !in(none_index, 1, 0xffffffffll) ||
            none_index < static_cast<int64_t>(kMaxPageNodes))
            return false;
        const bool state_hdr = in(entries, 0, state_size - 8 * entry_size) && in(node_count, 0, state_size - 2) &&
                               in(roots, 0, state_size - 8) && in(root_count, 0, state_size - 1) &&
                               in(links, 0, state_size - 4) && in(link_count, 0, state_size - 2) &&
                               in(visited, 0, state_size - 4) && in(visited_count, 0, state_size - 2) &&
                               in(ui_records, 0, state_size - 8) && in(canvas, 0, state_size - 8) &&
                               in(min_dist, 0, state_size - 4) && in(nearest, 0, state_size - 8) &&
                               in(hovered, 0, state_size - 8) && in(active, 0, state_size - 8) &&
                               in(selected, 0, state_size - 8);
        const bool entry_ok = in(entry_screen_pos, 4, entry_size - 8) && in(entry_visible, 4, entry_size - 1) &&
                              in(entry_dist, 4, entry_size - 4) && in(entry_hovered, 4, entry_size - 1) &&
                              in(entry_unlock_time, 4, entry_size - 8) && in(entry_reachable, 4, entry_size - 2) &&
                              in(entry_neighbor_count, 4, entry_size - 1) && in(entry_record, 4, entry_size - 8);
        const bool rec_ok = in(rec_size, 16, kField) && in(rec_type, 4, rec_size - 1) && in(rec_pos, 4, rec_size - 8) &&
                            in(rec_cost, 4, rec_size - 2) && in(rec_max_level, 4, rec_size - 1) &&
                            in(rec_level, 4, rec_size - 1) && in(rec_unlocked, 4, rec_size - 1);
        const bool map_ok = in(map_bits, 0, kField) && in(map_cap, 0, kField) && in(map_values, 0, kField) &&
                            in(links_ptr, 0, kField) && in(links_count, 0, kField) && in(link_stride, 8, kField) &&
                            in(link_from, 0, link_stride - 4) && in(link_to, 0, link_stride - 4);
        const bool canvas_ok = in(canvas_zoom, 0, kField) && in(canvas_centre, 0, kField - 8) &&
                               in(canvas_size, 0, kField - 8) && in(app_input, 0, kField) && in(gamepad_flag, 0, kField);
        return state_hdr && entry_ok && rec_ok && map_ok && canvas_ok && entries + node_cap * entry_size <= state_size;
    }
};

struct Link {
    uint32_t from = 0, to = 0;  // sidecar indices
};

// A reload can reuse both arrays and their counts. Compare the actual slots, ids, root types and link endpoints.
// Positions, costs and learned levels are live fields read each frame and do not change the topology.
struct RecordsSig {
    struct NodeSlot {
        uintptr_t rec;
        uint32_t id;
        uint8_t type;
        bool operator==(const NodeSlot&) const = default;
    };
    uintptr_t ui_records = 0;
    std::vector<NodeSlot> nodes;
    std::vector<std::pair<uint32_t, uint32_t>> links;

    bool operator==(const RecordsSig& o) const = default;
};

inline constexpr uint64_t kNoIdx = ~uint64_t{0};

// The whole tree of one page block, in page order (records map slots, ascending: the first 256 are the nodes the game's
// Init keeps, in the same order).
struct Sidecar {
    uint64_t generation = 0;  // fixed when published, even if clear() drops the map's reference mid-draw
    RecordsSig sig;
    int64_t entry_size = 0;
    std::vector<uint8_t> entry_bytes;  // one page entry (the game's layout) per node: what DrawNode reads and writes
    std::vector<uint32_t> node_ids;
    std::vector<uintptr_t> node_recs;
    std::vector<std::pair<uint32_t, uint32_t>> by_id;  // (id, index), sorted by id
    std::vector<uint32_t> roots;
    std::vector<Link> links;
    std::vector<uint32_t> adj_off, adj;  // neighbours of node i: adj[adj_off[i] .. adj_off[i + 1])
    std::vector<uint8_t> visited;        // the respec walk's nodes, by index: no limit

    // The page's picks (node indices; kNoIdx: none) as of this frame's update.
    uint64_t active_idx = kNoIdx, hovered_idx = kNoIdx, selected_idx = kNoIdx, nearest_idx = kNoIdx;
    float min_dist = std::numeric_limits<float>::max();
    // What the block's active / hovered / selected index: the game's own entries (Inline: its Init filled the block,
    // in page order), this frame's proxies (Frame: an update ran, its DrawNodes has not finished; the picks are in the
    // fields above), or the slots DrawNodes left (Slots: `slots` holds the node of each).
    enum class Space : uint8_t { Inline, Frame, Slots } space = Space::Inline;
    std::vector<uint64_t> slots;
    uint32_t slot0_id = 0;  // the node whose copy entries[0] holds as the page's r13 (its unlock time syncs back)
    uint64_t last_update = 0;

    uint32_t node_count() const { return static_cast<uint32_t>(node_ids.size()); }
    uint8_t* entry_ptr(uint64_t i) { return entry_bytes.data() + static_cast<size_t>(i) * static_cast<size_t>(entry_size); }
    const uint8_t* entry_ptr(uint64_t i) const {
        return entry_bytes.data() + static_cast<size_t>(i) * static_cast<size_t>(entry_size);
    }
    uint32_t id_at(uint64_t idx) const { return idx < node_ids.size() ? node_ids[static_cast<size_t>(idx)] : 0u; }
    uint64_t index_of(uint32_t id) const {
        auto it = std::lower_bound(by_id.begin(), by_id.end(), std::make_pair(id, uint32_t{0}));
        return it != by_id.end() && it->first == id ? it->second : kNoIdx;
    }
    bool valid(uint64_t idx) const { return idx < node_ids.size(); }
};

// A fresh page entry as the game's Init writes one (TreePageInit: id, FLT_MAX distance, the word 0xff00 at reachable,
// the record), with an unlock-animation time.
inline void init_entry(uint8_t* dst, uint32_t id, uintptr_t rec, int64_t unlock_time, const PageLayout& L) {
    std::memset(dst, 0, static_cast<size_t>(L.entry_size));
    std::memcpy(dst, &id, sizeof id);
    const float inf = std::numeric_limits<float>::max();
    std::memcpy(dst + L.entry_dist, &inf, sizeof inf);
    // kiln-game-value: sigdb @skills/TreePageInit.layout (mov word [entry+entry_reachable], 0xff00)
    const uint16_t reach_init = 0xff00u;
    std::memcpy(dst + L.entry_reachable, &reach_init, sizeof reach_init);
    std::memcpy(dst + L.entry_unlock_time, &unlock_time, sizeof unlock_time);
    std::memcpy(dst + L.entry_record, &rec, sizeof rec);
}

// Keep the first kMaxPageNodes occupied slots and the first kMaxPageLinks link records in page order.
// Reuse the update's buffers on the UI thread. A snapshot can run independently with its own buffers.
inline bool read_records_sig(Mem& m, uintptr_t ui_records, const PageLayout& L, RecordsSig& s) {
    if (!ui_records) return false;
    s.ui_records = ui_records;
    s.nodes.clear();
    s.links.clear();
    uintptr_t bits = 0, values = 0, links = 0;
    uint64_t cap = 0, count = 0;
    if (!m.rd(at(ui_records, L.map_bits), &bits) || !m.rd(at(ui_records, L.map_cap), &cap) ||
        !m.rd(at(ui_records, L.map_values), &values) || !m.rd(at(ui_records, L.links_ptr), &links) ||
        !m.rd(at(ui_records, L.links_count), &count) || cap > kMaxMapCap || (cap && (!bits || !values)) ||
        (count && !links))
        return false;
    for (uint64_t base = 0; base < cap && s.nodes.size() < kMaxPageNodes; base += 64) {
        uint64_t w = 0;
        if (!m.rd(bits + (base / 64) * sizeof w, &w)) return false;
        if (cap - base < 64) w &= (uint64_t{1} << (cap - base)) - 1;
        while (w && s.nodes.size() < kMaxPageNodes) {
            const uint64_t slot = base + std::countr_zero(w);
            w &= w - 1;
            const uintptr_t rec = values + static_cast<uintptr_t>(slot * static_cast<uint64_t>(L.rec_size));
            uint32_t id = 0;
            uint8_t type = 0;
            if (!m.rd(rec, &id) || !m.rd(at(rec, L.rec_type), &type)) return false;
            s.nodes.push_back({rec, id, type});
        }
    }
    const uint64_t n = std::min<uint64_t>(count, kMaxPageLinks);
    s.links.reserve(static_cast<size_t>(n));
    for (uint64_t i = 0; i < n; ++i) {
        const uintptr_t lp = links + static_cast<uintptr_t>(i * static_cast<uint64_t>(L.link_stride));
        uint32_t from = 0, to = 0;
        if (!m.rd(at(lp, L.link_from), &from) || !m.rd(at(lp, L.link_to), &to)) return false;
        s.links.emplace_back(from, to);
    }
    return true;
}

// Build from the same records we compared. True if the game would drop any nodes, roots, links or neighbours.
inline bool inspect_and_build(const RecordsSig& sig, const PageLayout& L, const Sidecar* prev, Sidecar* out) {
    Sidecar sc;
    sc.entry_size = L.entry_size;
    sc.node_ids.reserve(sig.nodes.size());
    sc.node_recs.reserve(sig.nodes.size());
    sc.by_id.reserve(sig.nodes.size());
    for (const auto& node : sig.nodes) {
        const uint32_t idx = sc.node_count();
        sc.node_ids.push_back(node.id);
        sc.node_recs.push_back(node.rec);
        sc.by_id.emplace_back(node.id, idx);
        if (node.type == 0) sc.roots.push_back(idx);
    }
    std::sort(sc.by_id.begin(), sc.by_id.end());
    sc.entry_bytes.resize(sc.node_ids.size() * static_cast<size_t>(L.entry_size));
    for (uint32_t i = 0; i < sc.node_count(); ++i) {
        int64_t anim = 0;
        if (prev) {
            const uint64_t p = prev->index_of(sc.node_ids[i]);
            if (p != kNoIdx) std::memcpy(&anim, prev->entry_ptr(p) + L.entry_unlock_time, sizeof anim);
        }
        init_entry(sc.entry_ptr(i), sc.node_ids[i], sc.node_recs[i], anim, L);
    }

    // Draw every valid link in record order, including repeated links.
    sc.links.reserve(sig.links.size());
    std::vector<uint64_t> pairs;  // each link's two nodes, (lower index << 32) | higher index
    pairs.reserve(sig.links.size());
    for (const auto& [from_id, to_id] : sig.links) {
        const uint64_t a = sc.index_of(from_id), b = sc.index_of(to_id);
        if (a == kNoIdx || b == kNoIdx || a == b) continue;
        sc.links.push_back(Link{static_cast<uint32_t>(a), static_cast<uint32_t>(b)});
        pairs.push_back(std::min(a, b) << 32 | std::max(a, b));
    }
    // the adjacency lists a neighbour once, as the game's Init does (it skips one the entry lists already), so a link
    // listed twice (either way) neither counts twice against the neighbour cap nor walks twice
    std::sort(pairs.begin(), pairs.end());
    pairs.erase(std::unique(pairs.begin(), pairs.end()), pairs.end());
    sc.adj_off.assign(sc.node_ids.size() + 1, 0);
    for (const uint64_t p : pairs) {
        ++sc.adj_off[static_cast<size_t>(p >> 32) + 1];
        ++sc.adj_off[static_cast<size_t>(p & 0xffffffffull) + 1];
    }
    for (size_t i = 1; i < sc.adj_off.size(); ++i) sc.adj_off[i] += sc.adj_off[i - 1];
    sc.adj.resize(sc.adj_off.back());
    std::vector<uint32_t> fill(sc.adj_off.begin(), sc.adj_off.end() - 1);
    for (const uint64_t p : pairs) {
        const uint32_t a = static_cast<uint32_t>(p >> 32), b = static_cast<uint32_t>(p & 0xffffffffull);
        sc.adj[fill[a]++] = b;
        sc.adj[fill[b]++] = a;
    }
    uint32_t max_deg = 0;
    for (uint32_t i = 0; i < sc.node_count(); ++i) max_deg = std::max(max_deg, sc.adj_off[i + 1] - sc.adj_off[i]);
    sc.visited.assign(sc.node_ids.size(), 0);

    if (sc.node_ids.size() <= static_cast<size_t>(L.node_cap) && sc.links.size() <= static_cast<size_t>(L.link_cap) &&
        sc.roots.size() <= static_cast<size_t>(L.root_cap) && max_deg <= static_cast<uint64_t>(L.neighbor_cap))
        return false;
    sc.sig = sig;
    *out = std::move(sc);
    return true;
}

// The nodes the page's active / hovered / selected point at, by id (0: none), so a rebuilt or a new sidecar can take
// them over in its own order.
struct Picks {
    uint32_t active = 0, hovered = 0, selected = 0;
};

// Reads the block's three indices through `id_at` (an index -> id of the order they are in).
template <class IdAt>
inline bool read_picks(Mem& m, uintptr_t state, const PageLayout& L, IdAt&& id_at, Picks* out) {
    uint64_t a = 0, h = 0, s = 0;
    if (!m.rd(at(state, L.active), &a) || !m.rd(at(state, L.hovered), &h) || !m.rd(at(state, L.selected), &s))
        return false;
    const uint64_t none = static_cast<uint64_t>(L.none_index);
    out->active = a == none ? 0 : id_at(a);
    out->hovered = h == none ? 0 : id_at(h);
    out->selected = s == none ? 0 : id_at(s);
    return true;
}

// The id of the game's own inline entry `idx` (0 past the block's node count): for a block the game filled.
inline uint32_t inline_id(Mem& m, uintptr_t state, const PageLayout& L, uint64_t idx) {
    uint16_t count = 0;
    uint32_t id = 0;
    if (!m.rd(at(state, L.node_count), &count) || idx >= count) return 0;
    return m.rd(at(state, L.entries + static_cast<int64_t>(idx) * L.entry_size), &id) ? id : 0;
}

// The page's picks of a served block as ids: from the block between frames (through its slots, or in page order after
// the game's Init), from the sidecar while the block holds this frame's proxies.
inline bool current_picks(Mem& m, uintptr_t state, const PageLayout& L, const Sidecar& sc, Picks* out) {
    switch (sc.space) {
        case Sidecar::Space::Frame:
            *out = Picks{sc.id_at(sc.active_idx), sc.id_at(sc.hovered_idx), sc.id_at(sc.selected_idx)};
            return true;
        case Sidecar::Space::Slots:
            return read_picks(m, state, L, [&](uint64_t i) { return i < sc.slots.size() ? sc.id_at(sc.slots[i]) : 0u; }, out);
        case Sidecar::Space::Inline:
            break;
    }
    return read_picks(m, state, L, [&](uint64_t i) { return sc.id_at(i); }, out);
}

inline void adopt_picks(Sidecar& sc, const Picks& p) {
    sc.active_idx = p.active ? sc.index_of(p.active) : kNoIdx;
    sc.hovered_idx = p.hovered ? sc.index_of(p.hovered) : kNoIdx;
    sc.selected_idx = p.selected ? sc.index_of(p.selected) : kNoIdx;
}

// Points the block's indices at the picked nodes among the game's own entries (after its Init refilled the block).
inline bool adopt_picks_inline(Mem& m, uintptr_t state, const PageLayout& L, const Picks& p) {
    uint16_t count = 0;
    if (!m.rd(at(state, L.node_count), &count)) return false;
    const uint64_t none = static_cast<uint64_t>(L.none_index);
    uint64_t a = none, h = none, s = none;
    for (uint16_t i = 0; i < count; ++i) {
        uint32_t id = 0;
        if (!m.rd(at(state, L.entries + static_cast<int64_t>(i) * L.entry_size), &id)) return false;
        if (id && id == p.active) a = i;
        if (id && id == p.hovered) h = i;
        if (id && id == p.selected) s = i;
    }
    return m.wr(at(state, L.active), a) && m.wr(at(state, L.hovered), h) && m.wr(at(state, L.selected), s);
}

// The highest-cost node the badge counts, over all nodes, as skills/TreePageBestNode and the page's own scan pick it:
// reachable, or (a root or learned) with levels left; the first of equal costs wins. kNoIdx: none.
inline uint64_t find_best_node(Mem& m, const Sidecar& sc, const PageLayout& L, bool* fault) {
    *fault = false;
    uint64_t best = kNoIdx;
    uint16_t best_cost = 0;
    for (uint32_t i = 0; i < sc.node_count(); ++i) {
        const uintptr_t rec = sc.node_recs[i];
        uint8_t type = 0, unlocked = 0, max_level = 0, level = 0;
        uint16_t cost = 0;
        if (!m.rd(at(rec, L.rec_type), &type) || !m.rd(at(rec, L.rec_unlocked), &unlocked) ||
            !m.rd(at(rec, L.rec_max_level), &max_level) || !m.rd(at(rec, L.rec_level), &level) ||
            !m.rd(at(rec, L.rec_cost), &cost)) {
            *fault = true;
            return kNoIdx;
        }
        bool cand = sc.entry_ptr(i)[L.entry_reachable] != 0;
        if (type == 0 || unlocked != 0) cand = cand || level != max_level;
        if (!cand) continue;
        if (best == kNoIdx || cost > best_cost) {
            best = i;
            best_cost = cost;
        }
    }
    return best;
}

// Before the proxy slots change: the unlock time the game's learn code wrote into last frame's r13 copy goes back to its
// node (the game writes it after DrawNodes).
inline bool sync_slot0(Mem& m, uintptr_t state, Sidecar& sc, const PageLayout& L) {
    const uint32_t id = sc.slot0_id;
    sc.slot0_id = 0;
    if (!id) return true;
    uint32_t in_slot = 0;
    int64_t anim = 0;
    if (!m.rd(at(state, L.entries), &in_slot) || !m.rd(at(state, L.entries + L.entry_unlock_time), &anim)) return false;
    const uint64_t idx = sc.index_of(id);
    if (in_slot == id && idx != kNoIdx) std::memcpy(sc.entry_ptr(idx) + L.entry_unlock_time, &anim, sizeof anim);
    return true;
}

// The page's view as its projection loop reads it from the canvas block (TreePage 0xcd3ea0): zoom, size and centre.
struct View {
    float zoom = 0.0f, size[2] = {}, centre[2] = {};
};

// False: no canvas (the HUD badge's block has none) or it cannot be read.
inline bool read_view(Mem& m, uintptr_t canvas_ptr, const PageLayout& L, View* v) {
    return canvas_ptr && m.rd(at(canvas_ptr, L.canvas_zoom), &v->zoom) &&
           m.read(v->size, at(canvas_ptr, L.canvas_size), sizeof v->size) &&
           m.read(v->centre, at(canvas_ptr, L.canvas_centre), sizeof v->centre);
}

// One node as the page's projection loop places it: screen = (pos / size) * (size * zoom), and its distance from the
// view's centre (the same operations in the same order, so the same bits).
inline void project(const View& v, const float pos[2], float screen[2], float* dist) {
    screen[0] = (pos[0] / v.size[0]) * (v.size[0] * v.zoom);
    screen[1] = (pos[1] / v.size[1]) * (v.size[1] * v.zoom);
    const float dx = v.centre[0] - pos[0], dy = v.centre[1] - pos[1];
    *dist = std::sqrt(dy * dy + dx * dx);
}

// The page's projection over the block's own entries, for a block the game's Init refilled inside the Update hook: the
// page projected the block before its Update, so without this the refilled nodes would draw at the view's origin for a
// frame. Screen positions, distances, the nearest node and the smallest distance as the page's loop leaves them; nothing
// for a block with no view. False: a read or a write failed.
inline bool project_inline(Mem& m, uintptr_t state, const PageLayout& L) {
    uintptr_t canvas_ptr = 0;
    if (!m.rd(at(state, L.canvas), &canvas_ptr)) return false;
    View view;
    if (!read_view(m, canvas_ptr, L, &view)) return true;
    uint16_t count = 0;
    if (!m.rd(at(state, L.node_count), &count)) return false;
    float min_dist = std::numeric_limits<float>::max();
    for (uint16_t i = 0; i < count; ++i) {
        const uintptr_t e = at(state, L.entries + static_cast<int64_t>(i) * L.entry_size);
        uintptr_t rec = 0;
        float pos[2] = {}, screen[2] = {}, d = 0.0f;
        if (!m.rd(at(e, L.entry_record), &rec) || !rec || !m.read(pos, at(rec, L.rec_pos), sizeof pos)) return false;
        project(view, pos, screen, &d);
        if (!m.write(at(e, L.entry_screen_pos), screen, sizeof screen) || !m.wr(at(e, L.entry_dist), d)) return false;
        if (min_dist > d) {
            min_dist = d;
            if (!m.wr(at(state, L.nearest), static_cast<uint64_t>(i))) return false;
        }
    }
    return m.wr(at(state, L.min_dist), min_dist);
}

// kiln#323: fallback policy for client SKILLS page consistency. When the TreeConnected hook is unavailable,
// shadow-to-native bridges stay one-way (native -> shadow only): the SKILLS page does not mark a native node
// reachable from an unlocked shadow node so it never offers an Unlock button the server will refuse.
struct BridgePolicy {
    std::function<bool()> shadow_to_native_blocked;
    std::function<bool(uint32_t)> is_shadow;

    bool blocked() const { return shadow_to_native_blocked && is_shadow && shadow_to_native_blocked(); }
};

// Recomputes inline entry_reachable on a block the game's own page serves (<= 256 nodes) when shadow-to-native
// bridges are blocked, keeping the SKILLS page consistent with the server's Reachable.
inline bool filter_inline_reachable(Mem& m, uintptr_t state, const PageLayout& L, const BridgePolicy& policy) {
    uint16_t nc = 0, lc = 0;
    if (!m.rd(at(state, L.node_count), &nc) || !m.rd(at(state, L.link_count), &lc)) return false;
    if (nc > L.node_cap || lc > L.link_cap) return false;
    std::vector<uint32_t> ids(nc, 0);
    std::vector<uintptr_t> recs(nc, 0);
    const uint8_t zero = 0, one = 1;
    for (uint16_t i = 0; i < nc; ++i) {
        const uintptr_t e = at(state, L.entries + static_cast<int64_t>(i) * L.entry_size);
        if (!m.rd(e, &ids[i]) || !m.rd(at(e, L.entry_record), &recs[i]) || !m.wr(at(e, L.entry_reachable), zero))
            return false;
    }
    for (uint16_t i = 0; i < lc; ++i) {
        uint16_t pair[2] = {};
        if (!m.read(pair, at(state, L.links + static_cast<int64_t>(i) * static_cast<int64_t>(sizeof pair)), sizeof pair))
            return false;
        if (pair[0] >= nc || pair[1] >= nc || !recs[pair[0]] || !recs[pair[1]]) continue;
        uint8_t ta = 0, ua = 0, tb = 0, ub = 0;
        if (!m.rd(at(recs[pair[0]], L.rec_type), &ta) || !m.rd(at(recs[pair[0]], L.rec_unlocked), &ua) ||
            !m.rd(at(recs[pair[1]], L.rec_type), &tb) || !m.rd(at(recs[pair[1]], L.rec_unlocked), &ub))
            return false;
        const bool a_on = ta == 0 || ua != 0, b_on = tb == 0 || ub != 0;
        const bool a_shadow = policy.is_shadow(ids[pair[0]]);
        const bool b_shadow = policy.is_shadow(ids[pair[1]]);
        if (a_on && tb != 0 && ub == 0 && !(a_shadow && !b_shadow)) {
            const uintptr_t eb = at(state, L.entries + static_cast<int64_t>(pair[1]) * L.entry_size);
            if (!m.wr(at(eb, L.entry_reachable), one)) return false;
        }
        if (b_on && ta != 0 && ua == 0 && !(b_shadow && !a_shadow)) {
            const uintptr_t ea = at(state, L.entries + static_cast<int64_t>(pair[0]) * L.entry_size);
            if (!m.wr(at(ea, L.entry_reachable), one)) return false;
        }
    }
    return true;
}

// Inline respec walk (<= 256 nodes) when shadow-to-native bridges are blocked: matches the game's
// TreePageRootWalk (appending reached ids to state.visited[0..visited_count)) without crossing
// shadow -> native links, so respec matches the server's native-only TreeConnected.
inline bool root_walk_inline(Mem& m, uintptr_t state, uintptr_t entry, uint32_t skip_id, const PageLayout& L,
                             const BridgePolicy& policy) {
    if (!entry) return true;
    const uintptr_t base = at(state, L.entries);
    if (entry < base) return false;
    const uintptr_t delta = entry - base;
    if (delta % static_cast<uintptr_t>(L.entry_size) != 0) return false;
    const uint64_t start_idx = delta / static_cast<uintptr_t>(L.entry_size);
    uint16_t nc = 0, lc = 0, vc = 0;
    if (!m.rd(at(state, L.node_count), &nc) || !m.rd(at(state, L.link_count), &lc) ||
        !m.rd(at(state, L.visited_count), &vc))
        return false;
    if (nc > L.node_cap || lc > L.link_cap || vc > L.node_cap || start_idx >= nc) return false;
    std::vector<uint32_t> ids(nc, 0);
    std::vector<uintptr_t> recs(nc, 0);
    std::vector<uint8_t> shadow(nc, 0);
    for (uint16_t i = 0; i < nc; ++i) {
        const uintptr_t e = at(state, L.entries + static_cast<int64_t>(i) * L.entry_size);
        if (!m.rd(e, &ids[i]) || !m.rd(at(e, L.entry_record), &recs[i])) return false;
        shadow[i] = policy.is_shadow(ids[i]) ? 1 : 0;
    }
    std::vector<std::vector<uint16_t>> adj(nc);
    for (uint16_t i = 0; i < lc; ++i) {
        uint16_t pair[2] = {};
        if (!m.read(pair, at(state, L.links + static_cast<int64_t>(i) * static_cast<int64_t>(sizeof pair)), sizeof pair))
            return false;
        if (pair[0] >= nc || pair[1] >= nc || pair[0] == pair[1]) continue;
        if (!(shadow[pair[0]] && !shadow[pair[1]])) adj[pair[0]].push_back(pair[1]);
        if (!(shadow[pair[1]] && !shadow[pair[0]])) adj[pair[1]].push_back(pair[0]);
    }
    std::unordered_set<uint32_t> seen;
    seen.reserve(static_cast<size_t>(vc) + nc);
    for (uint16_t i = 0; i < vc; ++i) {
        uint32_t vid = 0;
        if (!m.rd(at(state, L.visited + static_cast<int64_t>(i) * 4), &vid)) return false;
        seen.insert(vid);
    }
    std::vector<uint16_t> stack;
    stack.push_back(static_cast<uint16_t>(start_idx));
    while (!stack.empty()) {
        const uint16_t idx = stack.back();
        stack.pop_back();
        const uint32_t id = ids[idx];
        if (skip_id != 0 && id == skip_id) continue;
        if (!recs[idx]) continue;
        uint8_t type = 0, unlocked = 0;
        if (!m.rd(at(recs[idx], L.rec_type), &type) || !m.rd(at(recs[idx], L.rec_unlocked), &unlocked)) return false;
        if (type != 0 && unlocked == 0) continue;
        if (!seen.insert(id).second) continue;
        if (vc < L.node_cap) {
            if (!m.wr(at(state, L.visited + static_cast<int64_t>(vc) * 4), id)) return false;
            ++vc;
        }
        for (size_t k = adj[idx].size(); k > 0; --k) stack.push_back(adj[idx][k - 1]);
    }
    return m.wr(at(state, L.visited_count), vc);
}

// The game can move its records while a page is open (TreeUi inserts through the map's grow path). A pointer
// into the previous list still belongs to this page. Compare addresses only, never read the old allocation.
inline bool holds_foreign_tree(Mem& m, uintptr_t state, uintptr_t ui_records, const PageLayout& L,
                               const RecordsSig* previous, bool* foreign, bool* missing = nullptr) {
    *foreign = false;
    uint16_t count = 0;
    uintptr_t values = 0;
    uint64_t cap = 0;
    if (!m.rd(at(state, L.node_count), &count) || !m.rd(at(ui_records, L.map_values), &values) ||
        !m.rd(at(ui_records, L.map_cap), &cap) || cap > kMaxMapCap)
        return false;
    const uintptr_t end = values + static_cast<uintptr_t>(cap * static_cast<uint64_t>(L.rec_size));
    for (int64_t i = 0; i < std::min<int64_t>(count, L.node_cap); ++i) {
        uintptr_t rec = 0;
        if (!m.rd(at(state, L.entries + i * L.entry_size + L.entry_record), &rec)) return false;
        if (!rec) {
            if (missing) *missing = true;
            continue;
        }
        if (rec >= values && rec < end) continue;
        if (previous) {
            const auto& nodes = previous->nodes;
            const auto it = std::lower_bound(nodes.begin(), nodes.end(), rec,
                                             [](const auto& slot, uintptr_t addr) { return slot.rec < addr; });
            if (it != nodes.end() && it->rec == rec) continue;
        }
        *foreign = true;
        break;
    }
    return true;
}

// Right after the game's Init a served block lists the first nodes of the records only. What runs under Kiln's Update
// hook may borrow the skills' icons, so for that call the block lists the skills first, then the others.
inline bool list_skills_first(Mem& m, uintptr_t state, const Sidecar& sc, const PageLayout& L) {
    int64_t n = 0;
    for (const bool skills : {true, false}) {
        for (uint32_t i = 0; i < sc.node_count() && n < L.node_cap; ++i) {
            if ((sc.sig.nodes[i].type == kSkillWithIcon) != skills) continue;
            if (!m.write(at(state, L.entries + n * L.entry_size), sc.entry_ptr(i), static_cast<size_t>(L.entry_size)))
                return false;
            ++n;
        }
    }
    return m.wr(at(state, L.node_count), static_cast<uint16_t>(n));
}

// The page's per-frame work over every node, then the proxy slots (Update's place in the frame: after the page's own
// projection loop, before r13, the badge scan, the respec walk and the draws). The sidecar's picks are this frame's.
inline bool update_sidecar(Mem& m, uintptr_t state, Sidecar& sc, const PageLayout& L,
                           const BridgePolicy& policy = {}) {
    uintptr_t canvas_ptr = 0;
    if (!m.rd(at(state, L.canvas), &canvas_ptr)) return false;
    const uint64_t none = static_cast<uint64_t>(L.none_index);
    // sc.visited stays as the last respec walk left it: the page skips its walk (and its badge scan) on a frame its UI
    // does not take input (0xcd3f97), and then draws the respec marks from the last walk's list
    // the page's projection loop clears reachable before Update, the game's Init before the badge check
    for (uint32_t i = 0; i < sc.node_count(); ++i) sc.entry_ptr(i)[L.entry_reachable] = 0;

    // The page's projection (TreePage, before Update) of every node, the nearest one (kept from the last frame when no
    // distance is below FLT_MAX, as the game keeps it). The HUD badge's block has no view: it skips this part.
    View view;
    if (read_view(m, canvas_ptr, L, &view)) {
        sc.min_dist = std::numeric_limits<float>::max();
        for (uint32_t i = 0; i < sc.node_count(); ++i) {
            float pos[2] = {}, screen[2] = {}, d = 0.0f;
            if (!m.read(pos, at(sc.node_recs[i], L.rec_pos), sizeof pos)) return false;
            project(view, pos, screen, &d);
            uint8_t* e = sc.entry_ptr(i);
            std::memcpy(e + L.entry_screen_pos, screen, sizeof screen);
            std::memcpy(e + L.entry_dist, &d, sizeof d);
            if (sc.min_dist > d) {
                sc.min_dist = d;
                sc.nearest_idx = i;
            }
        }
        if (!m.wr(at(state, L.min_dist), sc.min_dist)) return false;
    }

    // TreePageUpdate over every link: a locked non-root node next to a root or a learned node is reachable.
    // kiln#323: when TreeConnected is unavailable, do not propagate reachability from a shadow node to a native node.
    const bool block_s2n = policy.blocked();
    for (const Link& lk : sc.links) {
        uint8_t ta = 0, ua = 0, tb = 0, ub = 0;
        if (!m.rd(at(sc.node_recs[lk.from], L.rec_type), &ta) || !m.rd(at(sc.node_recs[lk.from], L.rec_unlocked), &ua) ||
            !m.rd(at(sc.node_recs[lk.to], L.rec_type), &tb) || !m.rd(at(sc.node_recs[lk.to], L.rec_unlocked), &ub))
            return false;
        const bool a_on = ta == 0 || ua != 0, b_on = tb == 0 || ub != 0;
        const bool a_shadow = block_s2n && policy.is_shadow(sc.node_ids[lk.from]);
        const bool b_shadow = block_s2n && policy.is_shadow(sc.node_ids[lk.to]);
        if (a_on && tb != 0 && ub == 0 && !(a_shadow && !b_shadow)) sc.entry_ptr(lk.to)[L.entry_reachable] = 1;
        if (b_on && ta != 0 && ua == 0 && !(b_shadow && !a_shadow)) sc.entry_ptr(lk.from)[L.entry_reachable] = 1;
    }

    bool best_fault = false;
    const uint64_t best = find_best_node(m, sc, L, &best_fault);
    if (best_fault) return false;

    // The proxy slots: entries[0] = the active node (the page's r13), entries[1] = the best node when it is another one
    // (the page's badge scan over these two finds the true maximum), one root and one link.
    const size_t es = static_cast<size_t>(L.entry_size);
    uint16_t proxy_nodes = 0;
    uint64_t proxy_active = none;
    sc.slot0_id = 0;
    if (sc.valid(sc.active_idx)) {
        if (!m.write(at(state, L.entries), sc.entry_ptr(sc.active_idx), es)) return false;
        proxy_active = 0;
        proxy_nodes = 1;
        sc.slot0_id = sc.id_at(sc.active_idx);
        if (sc.valid(best) && best != sc.active_idx) {
            if (!m.write(at(state, L.entries + L.entry_size), sc.entry_ptr(best), es)) return false;
            proxy_nodes = 2;
        }
    } else if (sc.valid(best)) {
        if (!m.write(at(state, L.entries), sc.entry_ptr(best), es)) return false;
        proxy_nodes = 1;
    }
    const uint8_t rcount = sc.roots.empty() ? 0 : 1;
    if (rcount && !m.wr(at(state, L.roots), at(state, L.entries))) return false;
    const uint16_t lcount = sc.links.empty() ? 0 : 1;
    if (lcount) {
        const uint16_t pair[2] = {0, 0};
        if (!m.write(at(state, L.links), pair, sizeof pair)) return false;
    }
    sc.space = Sidecar::Space::Frame;
    return m.wr(at(state, L.active), proxy_active) && m.wr(at(state, L.hovered), none) &&
           m.wr(at(state, L.selected), none) && m.wr(at(state, L.nearest), none) &&
           m.wr(at(state, L.node_count), proxy_nodes) && m.wr(at(state, L.root_count), rcount) &&
           m.wr(at(state, L.link_count), lcount);
}

// TreePageRootWalk over every root and the full adjacency: a node is visited when a root reaches it through roots and
// learned nodes without passing `skip_id` (the node the respec page may unlearn). No visited limit.
inline bool root_walk_sidecar(Mem& m, Sidecar& sc, uint32_t skip_id, const PageLayout& L,
                              const BridgePolicy& policy = {}) {
    std::fill(sc.visited.begin(), sc.visited.end(), uint8_t{0});
    const bool block_s2n = policy.blocked();
    std::vector<uint32_t> stack(sc.roots.rbegin(), sc.roots.rend());
    while (!stack.empty()) {
        const uint32_t idx = stack.back();
        stack.pop_back();
        if (sc.visited[idx]) continue;
        if (skip_id != 0 && sc.node_ids[idx] == skip_id) continue;
        uint8_t type = 0, unlocked = 0;
        if (!m.rd(at(sc.node_recs[idx], L.rec_type), &type) || !m.rd(at(sc.node_recs[idx], L.rec_unlocked), &unlocked))
            return false;
        if (type != 0 && unlocked == 0) continue;
        sc.visited[idx] = 1;
        const bool cur_shadow = block_s2n && policy.is_shadow(sc.node_ids[idx]);
        for (uint32_t k = sc.adj_off[idx + 1]; k > sc.adj_off[idx]; --k) {
            const uint32_t nb = sc.adj[k - 1];
            if (cur_shadow && !policy.is_shadow(sc.node_ids[nb])) continue;
            stack.push_back(nb);
        }
    }
    return true;
}

// TreePageCanUnlearn for the node `entry_ptr` holds a copy of: a node with more than one level can always give one back;
// else it must be a root or learned, and every learned or root neighbour must stay reachable without it (the walk's set).
inline bool can_unlearn_sidecar(Mem& m, const Sidecar& sc, uintptr_t entry_ptr, const PageLayout& L, bool* result) {
    *result = false;
    if (!entry_ptr) return true;
    uint32_t id = 0;
    uintptr_t rec = 0;
    if (!m.rd(entry_ptr, &id) || !m.rd(at(entry_ptr, L.entry_record), &rec)) return false;
    if (!rec) return true;
    uint8_t max_level = 0, level = 0, type = 0, unlocked = 0;
    if (!m.rd(at(rec, L.rec_max_level), &max_level) || !m.rd(at(rec, L.rec_level), &level) ||
        !m.rd(at(rec, L.rec_type), &type) || !m.rd(at(rec, L.rec_unlocked), &unlocked))
        return false;
    if (max_level > 0 && level > 1) {
        *result = true;
        return true;
    }
    bool ok = type == 0 || unlocked != 0;
    const uint64_t idx = sc.index_of(id);
    if (idx != kNoIdx) {
        for (uint32_t k = sc.adj_off[idx]; k < sc.adj_off[idx + 1]; ++k) {
            const uint32_t nb = sc.adj[k];
            uint8_t nb_type = 0, nb_unlocked = 0;
            if (!m.rd(at(sc.node_recs[nb], L.rec_type), &nb_type) ||
                !m.rd(at(sc.node_recs[nb], L.rec_unlocked), &nb_unlocked))
                return false;
            if (nb_type != 0 && nb_unlocked == 0) continue;
            if (!sc.visited[nb]) ok = false;
        }
    }
    *result = ok;
    return true;
}

// One call of the game's DrawNodes on a served block.
struct DrawNodesSession {
    uintptr_t state = 0;
    uint64_t old_active = kNoIdx;  // the node r13 points at this frame
    uint64_t pick = kNoIdx;        // the node the game's loop picks (its hover check passed last)
    uint64_t hovered_in = kNoIdx, selected_in = kNoIdx;
    uint64_t hovered_out = kNoIdx, selected_out = kNoIdx;  // what the node draws left
    uint16_t node_count_in = 0;
    bool allow = false, gamepad = false;
    float radius = 0.0f;
    bool drew = false, in_fanout = false;
};

// Before the game's DrawNodes: one slot (entries[0], r13's copy) whose hover check fails, so the game's loop goes
// straight to its DrawNode call, which the hook turns into the fanout.
inline bool draw_nodes_prepare(Mem& m, uintptr_t state, Sidecar& sc, const PageLayout& L, bool allow_hover,
                               bool is_gamepad, float hover_radius, DrawNodesSession* sess) {
    *sess = DrawNodesSession{};
    sess->state = state;
    sess->old_active = sc.active_idx;
    sess->hovered_in = sc.hovered_idx;
    sess->selected_in = sc.selected_idx;
    sess->allow = allow_hover;
    sess->gamepad = is_gamepad;
    sess->radius = hover_radius;
    if (!m.rd(at(state, L.node_count), &sess->node_count_in)) return false;
    const uint64_t none = static_cast<uint64_t>(L.none_index);
    return m.wr(at(state, L.nearest), none) && m.wr(at(state, L.selected), none) && m.wr(at(state, L.hovered), none) &&
           m.wr(at(state, L.node_count), uint16_t{1});
}

// Inside the game's DrawNodes (its DrawNode call for slot 0): every node, in page order, gets the game loop's hover
// check (gamepad: the nearest node within the hover radius; mouse: the selected node, else the hovered one; only while
// hovering is allowed, never a root) and then `call_one(state, entry, index)` (the game's DrawNode on the sidecar's entry
// with the true index, so hover and click write true indices). Meanwhile the block shows what DrawNode and the respec
// check read: the real hovered / selected, entries[0] = r13's node as the active one, and in respec mode a one-id visited
// list that says whether the node being drawn is in the walk's set (or is r13's node itself, which the game skips by
// pointer). Then slot 1 is set up for the game loop's next check: a copy of the picked node with the block's indices
// on it (the check passes), or none (it fails), and `active` such that the game's epilogue sees the change it would.
template <class CallOne>
inline bool draw_one_node_fanout(Mem& m, uintptr_t state, Sidecar& sc, const PageLayout& L, DrawNodesSession& sess,
                                 CallOne&& call_one) {
    sess.drew = true;
    sess.in_fanout = true;
    struct Done {
        DrawNodesSession& s;
        ~Done() { s.in_fanout = false; }
    } done{sess};
    const uint64_t none = static_cast<uint64_t>(L.none_index);
    auto or_none = [&](uint64_t i) { return sc.valid(i) ? i : none; };
    uint32_t mode = 0;
    if (!m.rd(state, &mode)) return false;
    if (!m.wr(at(state, L.active), sc.valid(sess.old_active) ? uint64_t{0} : none) ||
        !m.wr(at(state, L.hovered), or_none(sess.hovered_in)) || !m.wr(at(state, L.selected), or_none(sess.selected_in)) ||
        !m.wr(at(state, L.nearest), or_none(sc.nearest_idx)))
        return false;
    uint64_t pick = kNoIdx;
    for (uint32_t i = 0; i < sc.node_count(); ++i) {
        uint8_t* e = sc.entry_ptr(i);
        uint64_t hov = none, sel = none;
        if (!m.rd(at(state, L.hovered), &hov) || !m.rd(at(state, L.selected), &sel)) return false;
        bool check = false;
        if (sess.gamepad) {
            float dist = 0.0f;
            std::memcpy(&dist, e + L.entry_dist, sizeof dist);
            check = i == sc.nearest_idx && sess.radius > dist;
        } else {
            check = sel != none ? i == sel : i == hov;
        }
        uint8_t type = 0;
        if (check && sess.allow && !m.rd(at(sc.node_recs[i], L.rec_type), &type)) return false;
        const bool picked = check && sess.allow && type != 0;
        if (picked) pick = i;
        e[L.entry_hovered] = picked ? 1 : 0;
        // kiln-game-value: sigdb skills/TreePageDrawNodeVisual (cmp dword [state], 1: the respec page)
        if (mode == 1) {
            const bool in_set = i == sess.old_active || sc.visited[i] != 0;
            if ((in_set && !m.wr(at(state, L.visited), sc.node_ids[i])) ||
                !m.wr(at(state, L.visited_count), static_cast<uint16_t>(in_set ? 1 : 0)))
                return false;
        }
        if (!call_one(state, e, static_cast<uint64_t>(i))) return false;
    }
    sess.pick = pick;
    if (!m.rd(at(state, L.hovered), &sess.hovered_out) || !m.rd(at(state, L.selected), &sess.selected_out)) return false;
    // slot 1 for the game loop's next hover check; the epilogue then compares `active` with that check's pick (1 or none)
    uint64_t check1 = none, epilogue_active = none;
    if (sc.valid(pick)) {
        if (!m.write(at(state, L.entries + L.entry_size), sc.entry_ptr(pick), static_cast<size_t>(L.entry_size)))
            return false;
        check1 = 1;
        epilogue_active = pick == sess.old_active ? uint64_t{1} : uint64_t{0};
    } else {
        epilogue_active = sc.valid(sess.old_active) ? uint64_t{0} : none;
    }
    return m.wr(at(state, L.nearest), check1) && m.wr(at(state, L.selected), check1) &&
           m.wr(at(state, L.hovered), check1) && m.wr(at(state, L.active), epilogue_active) &&
           m.wr(at(state, L.node_count), uint16_t{2});
}

// After the game's DrawNodes: the frame's picks (active = the pick, hovered as the nodes left it, selected as they left
// it unless nothing is picked: the game's epilogue clears it then), and the block's slots for the rest of the frame and
// until the next update: entries[0] = r13's node (with what DrawNode wrote into it this frame, for the hover, learn and
// tooltip code), then the picked, selected, hovered and nearest nodes, one slot each, the indices pointing at them. In
// respec mode the visited list is left empty: the walk skipped r13's node, so the tooltip's respec check of it is made
// (against the picked node) as the game makes it.
inline bool draw_nodes_finish(Mem& m, uintptr_t state, Sidecar& sc, const PageLayout& L, const DrawNodesSession& sess) {
    const uint64_t none = static_cast<uint64_t>(L.none_index);
    if (sess.drew) {
        sc.active_idx = sess.pick;
        sc.hovered_idx = sc.valid(sess.hovered_out) ? sess.hovered_out : kNoIdx;
        sc.selected_idx = sc.valid(sess.pick) && sc.valid(sess.selected_out) ? sess.selected_out : kNoIdx;
        if (!m.wr(at(state, L.visited_count), uint16_t{0})) return false;
    }  // else DrawNodes left early (the page hidden): the game changes nothing
    sc.slots.clear();
    if (sc.valid(sess.old_active)) sc.slots.push_back(sess.old_active);
    auto slot_of = [&](uint64_t idx) -> uint64_t {
        if (!sc.valid(idx)) return none;
        for (size_t k = 0; k < sc.slots.size(); ++k)
            if (sc.slots[k] == idx) return k;
        sc.slots.push_back(idx);
        return sc.slots.size() - 1;
    };
    const uint64_t a = slot_of(sc.active_idx), sel = slot_of(sc.selected_idx), hov = slot_of(sc.hovered_idx),
                   nst = slot_of(sc.nearest_idx);  // not "near": a macro of windows.h
    for (size_t k = 0; k < sc.slots.size(); ++k)
        if (!m.write(at(state, L.entries + static_cast<int64_t>(k) * L.entry_size), sc.entry_ptr(sc.slots[k]),
                     static_cast<size_t>(L.entry_size)))
            return false;
    sc.space = Sidecar::Space::Slots;
    return m.wr(at(state, L.active), a) && m.wr(at(state, L.selected), sel) && m.wr(at(state, L.hovered), hov) &&
           m.wr(at(state, L.nearest), nst) && m.wr(at(state, L.node_count), static_cast<uint16_t>(sc.slots.size()));
}

// Every link through the game's DrawLink (`call_link(pair)`), its two ends copied into the scratch slots node_cap - 3 and
// node_cap - 2 (never a slot DrawNodes left); links whose ends are both off screen are skipped as the game's DrawLink
// skips them.
template <class CallLink>
inline bool draw_links_fanout(Mem& m, uintptr_t state, const Sidecar& sc, const PageLayout& L, CallLink&& call_link) {
    const uint16_t pair[2] = {static_cast<uint16_t>(L.node_cap - 3), static_cast<uint16_t>(L.node_cap - 2)};
    const uintptr_t slot1 = at(state, L.entries + pair[0] * L.entry_size), slot2 = at(state, L.entries + pair[1] * L.entry_size);
    const size_t es = static_cast<size_t>(L.entry_size);
    for (const Link& lk : sc.links) {
        const uint8_t* ea = sc.entry_ptr(lk.from);
        const uint8_t* eb = sc.entry_ptr(lk.to);
        if (ea[L.entry_visible] == 0 && eb[L.entry_visible] == 0) continue;
        if (!m.write(slot1, ea, es) || !m.write(slot2, eb, es)) return false;
        if (!call_link(pair)) return false;
    }
    return true;
}

// TreePageBestNode over all nodes: the best node copied into the scratch slot node_cap - 1, its address (0: none).
inline bool best_node_sidecar(Mem& m, uintptr_t state, const Sidecar& sc, const PageLayout& L, uintptr_t* out_entry) {
    *out_entry = 0;
    bool fault = false;
    const uint64_t best = find_best_node(m, sc, L, &fault);
    if (fault) return false;
    if (!sc.valid(best)) return true;
    const uintptr_t dst = at(state, L.entries + (L.node_cap - 1) * L.entry_size);
    if (!m.write(dst, sc.entry_ptr(best), static_cast<size_t>(L.entry_size))) return false;
    *out_entry = dst;
    return true;
}

// Every node of the sidecar for SkillTreeCanvas.Nodes (kiln.skills.canvas), in page order, as canvas read_page reads one.
inline bool export_canvas_nodes(Mem& m, const Sidecar& sc, const PageLayout& L, std::vector<KilnSkillsCanvasNode>* out) {
    out->clear();
    const uint32_t n = sc.node_count() < KILN_SKILLS_CANVAS_MAX_NODES ? sc.node_count() : KILN_SKILLS_CANVAS_MAX_NODES;
    out->reserve(n);
    for (uint32_t i = 0; i < n; ++i) {
        KilnSkillsCanvasNode node{};
        uint8_t type = 0;
        float pos[2] = {};
        const uintptr_t rec = sc.node_recs[i];
        if (!m.rd(rec, &node.id) || !m.rd(at(rec, L.rec_type), &type) || !m.read(pos, at(rec, L.rec_pos), sizeof pos))
            return false;
        if (!std::isfinite(pos[0]) || !std::isfinite(pos[1])) continue;
        node.type = type;
        node.x = pos[0];
        node.y = pos[1];
        out->push_back(node);
    }
    return true;
}

// The game's own page functions (the originals behind the hooks) and the two values the hover check reads.
struct GameOps {
    virtual ~GameOps() = default;
    virtual void init(uintptr_t state, uintptr_t ui_records) = 0;
    virtual void update(uintptr_t state) = 0;
    virtual void root_walk(uintptr_t state, uintptr_t entry, uint32_t skip_id, uint16_t depth) = 0;
    virtual uint8_t can_unlearn(uintptr_t state, uintptr_t entry) = 0;
    virtual void draw_nodes(uintptr_t state, void* hover_offset, uint8_t allow_hover) = 0;
    virtual void draw_node(uintptr_t state, uintptr_t entry, uint64_t index) = 0;
    virtual void draw_link(void* frame, uintptr_t state, const uint16_t* pair) = 0;
    virtual uintptr_t best_node(uintptr_t state) = 0;
    // UiApp's gamepad flag (TreePageIsGamepad) and the page's hover radius (skills/TreePageHoverRadius). False: unreadable.
    virtual bool hover_input(bool* is_gamepad, float* radius) = 0;
};

// The hooks' logic, one per process. on_* run on the game's UI thread (every page function does); clear(), served() and
// snapshot() from any thread. A fault (a read or write that failed) turns serving off for good and reports
// `on_fault(what)`; every block that was served gets the game's own Init again at its next update (the 256-node page).
class Pager {
public:
    Pager(Mem& m, GameOps& ops, const PageLayout& layout, std::function<void(const char*)> on_fault,
          BridgePolicy policy = {})
        : m_(m), ops_(ops), L_(layout), on_fault_(std::move(on_fault)), policy_(std::move(policy)) {}

    void enable() { enabled_.store(true, std::memory_order_release); }
    bool serving() const { return enabled_.load(std::memory_order_acquire) && !faulted_.load(std::memory_order_acquire); }
    bool faulted() const { return faulted_.load(std::memory_order_acquire); }
    const PageLayout& layout() const { return L_; }

    // Drops every sidecar (a world ends: the records they point at go with it). Blocks still open get the game's Init
    // again at their next update.
    void clear() {
        std::lock_guard lock(mu_);
        ++generation_;
        for (const auto& kv : map_) reinit_.insert(kv.first);
        map_.clear();
    }

    size_t served() const {
        std::lock_guard lock(mu_);
        return map_.size();
    }

    // The page can still hold last frame's proxy slots when a reload changes the records. Tell the
    // canvas to wait for Update in that case, instead of exporting the proxies as an entire tree.
    bool snapshot(uintptr_t state, std::vector<KilnSkillsCanvasNode>* out, bool* pending = nullptr) {
        if (pending) *pending = false;
        if (!out || !state) return false;
        std::shared_ptr<Sidecar> sc;
        {
            std::lock_guard lock(mu_);
            if (reinit_.contains(state)) {
                if (pending) *pending = true;
                return false;
            }
            auto it = map_.find(state);
            if (it == map_.end()) return false;
            sc = it->second;
        }
        uintptr_t records = 0;
        // Snapshot callers can be off the UI thread. Reuse their bounded buffers independently of Update.
        thread_local RecordsSig sig;
        const bool ok = serving() && m_.rd(at(state, L_.ui_records), &records) && records == sc->sig.ui_records &&
                        read_records_sig(m_, records, L_, sig) && sig == sc->sig &&
                        export_canvas_nodes(m_, *sc, L_, out) && find(state) == sc;
        if (pending) *pending = !ok;
        return ok;
    }

    void on_init(uintptr_t state, uintptr_t ui_records) {
        const auto generation = generation_.load();
        // Init rebuilds the arrays but keeps the indices. An old tab's active index would target a different
        // skill in the game's learn/unlearn code. The other hook can call Init above us or during Update.
        if (state && serving() && inline_[state].foreign) empty_page(state);
        ops_.init(state, ui_records);  // always: the block is the game's own until Kiln knows the tree does not fit
        if (!state) return;
        {
            std::lock_guard lock(mu_);
            reinit_.erase(state);
        }
        if (!serving() || !ui_records) return drop(state);
        if (interrupted(state, generation)) return;
        const bool read = read_records_sig(m_, ui_records, L_, scratch_);
        if (interrupted(state, generation)) return;
        if (!read) {
            drop(state);
            return fail("reading the skill tree's records");
        }
        drop_idle(state);
        auto& page = inline_[state];
        page.last_update = tick_;
        if (scratch_ == page.fit) return drop(state);
        // The HUD does Init, Update, BestNode every time it checks the badge. Keep the unchanged graph
        // and its buffers, but reset all per-page state just as a new Init would.
        if (auto cached = find(state); cached && cached->sig == scratch_) {
            for (uint32_t i = 0; i < cached->node_count(); ++i)
                init_entry(cached->entry_ptr(i), cached->node_ids[i], cached->node_recs[i], 0, L_);
            std::fill(cached->visited.begin(), cached->visited.end(), uint8_t{0});
            cached->active_idx = cached->hovered_idx = cached->selected_idx = cached->nearest_idx = kNoIdx;
            cached->min_dist = std::numeric_limits<float>::max();
            cached->space = Sidecar::Space::Inline;
            cached->slots.clear();
            cached->slot0_id = 0;
            cached->last_update = tick_;
            return;
        }
        auto sc = std::make_shared<Sidecar>();
        if (!inspect_and_build(scratch_, L_, nullptr, sc.get())) {
            page.fit = scratch_;
            return drop(state);
        }
        sc->last_update = tick_;
        if (!store(state, std::move(sc), generation)) empty_page(state);
    }

    void on_update(uintptr_t state) {
        const auto generation = generation_.load();
        ++tick_;
        if (state && !reinit_if_dropped(state, generation)) return;
        if (!serving() || !state) return ops_.update(state);
        uintptr_t records = 0;
        const bool have_records = m_.rd(at(state, L_.ui_records), &records);
        if (interrupted(state, generation)) return;
        if (!have_records) return fail_update(state, "reading the page's records pointer");
        auto sc = find(state);
        if (!records) {
            if (!sc) return ops_.update(state);
            return defer_page(state);
        }
        auto& page = inline_[state];
        page.last_update = tick_;
        bool foreign = false, missing = false;
        const auto& previous = sc ? sc->sig : page.fit;
        const bool listed = holds_foreign_tree(m_, state, records, L_, &previous, &foreign, &missing);
        if (interrupted(state, generation)) return;
        if (!listed) return fail_update(state, "reading the page's nodes");
        if (foreign) return finish_update(state, nullptr, generation);  // a hook above us already installed its tree
        auto& sig = scratch_;
        const bool read = read_records_sig(m_, records, L_, sig);
        if (interrupted(state, generation)) return;
        if (!read) return fail_update(state, "reading the skill tree's records");
        if (!sc && !missing && sig == page.fit) return finish_update(state, nullptr, generation);
        if (!sc || sc->sig != sig) {
            // Rebuild before calling down. Neither the game nor another hook may follow last frame's records.
            Picks picks{};
            const bool picked = sc ? current_picks(m_, state, L_, *sc, &picks)
                                   : read_picks(m_, state, L_, [&](uint64_t i) { return inline_id(m_, state, L_, i); }, &picks);
            if (interrupted(state, generation)) return;
            if (!picked) return fail_update(state, "reading the page's picks");
            auto rebuilt = std::make_shared<Sidecar>();
            if (!inspect_and_build(sig, L_, sc.get(), rebuilt.get())) {  // the game can serve it
                page.fit = sig;
                if (interrupted(state, generation)) return;
                drop(state);
                ops_.init(state, records);
                if (!project_inline(m_, state, L_)) return fail_update(state, "projecting the page's nodes");
                if (!adopt_picks_inline(m_, state, L_, picks)) return fail_update(state, "restoring the page's picks");
                return finish_update(state, nullptr, generation);
            }
            adopt_picks(*rebuilt, picks);
            if (sc) rebuilt->slot0_id = sc->slot0_id;
            sc = std::move(rebuilt);
            if (!store(state, sc, generation)) return empty_page(state);
        } else if (sc->space != Sidecar::Space::Frame) {
            // between frames the block holds the page's picks (DrawNodes, the tooltip and the focus code write them)
            Picks picks{};
            if (!current_picks(m_, state, L_, *sc, &picks)) return fail_update(state, "reading the page's picks");
            adopt_picks(*sc, picks);
        }
        if (!sync_slot0(m_, state, *sc, L_)) return fail_update(state, "reading the page's unlock time");
        finish_update(state, sc.get(), generation);
    }

    void on_root_walk(uintptr_t state, uintptr_t entry, uint32_t skip_id, uint16_t depth) {
        std::shared_ptr<Sidecar> sc;
        if (!ready(state, sc)) return;
        if (!sc) {
            if (serving() && state && policy_.blocked()) {
                if (depth != 0) return;
                const auto generation = generation_.load();
                const bool walked = root_walk_inline(m_, state, entry, skip_id, L_, policy_);
                if (!interrupted(state, generation) && !walked) fail("walking the skill tree's roots");
                return;
            }
            return ops_.root_walk(state, entry, skip_id, depth);
        }
        if (depth != 0) return;  // the game's own walk never runs on a served block, so nothing recurses here
        const bool walked = root_walk_sidecar(m_, *sc, skip_id, L_, policy_);
        if (!interrupted(state, sc->generation) && !walked) fail("walking the skill tree's roots");
    }

    uint8_t on_can_unlearn(uintptr_t state, uintptr_t entry) {
        std::shared_ptr<Sidecar> sc;
        if (!ready(state, sc)) return 0;
        if (!sc) return ops_.can_unlearn(state, entry);
        bool res = false;
        const bool checked = can_unlearn_sidecar(m_, *sc, entry, L_, &res);
        if (interrupted(state, sc->generation)) return 0;
        if (!checked) {
            fail("checking whether a node can be unlearned");
            return 0;
        }
        return res ? 1 : 0;
    }

    void on_draw_nodes(uintptr_t state, void* hover_offset, uint8_t allow_hover) {
        std::shared_ptr<Sidecar> sc;
        if (!ready(state, sc)) return;
        if (!sc || draw_.active || sc->space != Sidecar::Space::Frame) return ops_.draw_nodes(state, hover_offset, allow_hover);
        bool gamepad = false;
        float radius = 0.0f;
        DrawNodesSession sess{};
        const bool input = ops_.hover_input(&gamepad, &radius);
        if (interrupted(state, sc->generation)) return;
        if (!input) {
            fail("reading the gamepad state and the hover radius");
            return empty_page(state);
        }
        const bool prepared = draw_nodes_prepare(m_, state, *sc, L_, allow_hover != 0, gamepad, radius, &sess);
        if (interrupted(state, sc->generation)) return;
        if (!prepared) {
            fail("preparing the node draw");
            return empty_page(state);
        }
        draw_.active = true;
        draw_.sess = sess;
        draw_.sc = sc;
        ops_.draw_nodes(state, hover_offset, allow_hover);
        const DrawNodesSession done = draw_.sess;
        draw_.active = false;
        draw_.sc.reset();
        if (interrupted(state, sc->generation) || !serving()) return;
        const bool finished = draw_nodes_finish(m_, state, *sc, L_, done);
        if (!interrupted(state, sc->generation) && !finished) fail("restoring the node draw");
    }

    void on_draw_node(uintptr_t state, uintptr_t entry, uint64_t index) {
        if (!draw_.active || draw_.sess.in_fanout || draw_.sess.state != state) return ops_.draw_node(state, entry, index);
        if (draw_.sess.drew) return;  // slot 1, the game loop's second check: every node was drawn already
        auto sc = draw_.sc;
        const bool ok = draw_one_node_fanout(m_, state, *sc, L_, draw_.sess, [&](uintptr_t st, uint8_t* e, uint64_t i) {
            if (generation_.load() != sc->generation) return false;
            ops_.draw_node(st, reinterpret_cast<uintptr_t>(e), i);
            return generation_.load() == sc->generation;
        });
        if (interrupted(state, sc->generation)) return;
        if (!ok) {
            // The fanout temporarily exposes true indices to DrawNode. The game's epilogue and the rest of
            // this frame only have inline entries. Clear each pick independently before returning to them.
            const uint64_t none = static_cast<uint64_t>(L_.none_index);
            for (auto offset : {L_.active, L_.hovered, L_.selected, L_.nearest})
                (void)m_.wr(at(state, offset), none);
            fail("drawing the page's nodes");
        }
    }

    void on_draw_link(void* frame, uintptr_t state, const uint16_t* pair) {
        std::shared_ptr<Sidecar> sc;
        if (!ready(state, sc)) return;
        if (!sc) return ops_.draw_link(frame, state, pair);
        const bool drawn = draw_links_fanout(m_, state, *sc, L_, [&](const uint16_t* p) {
            if (generation_.load() != sc->generation) return false;
            ops_.draw_link(frame, state, p);
            return generation_.load() == sc->generation;
        });
        if (!interrupted(state, sc->generation) && !drawn) fail("drawing the page's links");
    }

    uintptr_t on_best_node(uintptr_t state) {
        std::shared_ptr<Sidecar> sc;
        if (!ready(state, sc)) return 0;
        if (!sc) return ops_.best_node(state);
        uintptr_t out = 0;
        const bool found = best_node_sidecar(m_, state, *sc, L_, &out);
        if (interrupted(state, sc->generation)) return 0;
        if (!found) {
            fail("finding the highest-cost learnable node");
            return 0;
        }
        return out;
    }

    // Test access: the sidecar of `state` (nullptr when the game's page serves it).
    std::shared_ptr<Sidecar> sidecar(uintptr_t state) const { return find(state); }

private:
    struct Draw {
        bool active = false;
        DrawNodesSession sess;
        std::shared_ptr<Sidecar> sc;
    };

    std::shared_ptr<Sidecar> find(uintptr_t state) const {
        std::lock_guard lock(mu_);
        auto it = map_.find(state);
        return it == map_.end() ? nullptr : it->second;
    }
    // A reset can land between Update and any later page operation. A pending Init then
    // means the block still holds proxies until Init, so even the original game must skip it.
    bool ready(uintptr_t state, std::shared_ptr<Sidecar>& sc) {
        if (!state) return true;
        {
            std::lock_guard lock(mu_);
            auto it = map_.find(state);
            if (it != map_.end() && serving()) {
                sc = it->second;
                return true;
            }
            if (it == map_.end() && !reinit_.contains(state)) return true;
        }
        empty_page(state);
        return false;
    }
    bool store(uintptr_t state, std::shared_ptr<Sidecar> sc, uint64_t generation) {
        std::lock_guard lock(mu_);
        // A world event can arrive while Init or Update is reading the old world's records.
        if (generation != generation_.load()) {
            reinit_.insert(state);
            return false;
        }
        sc->generation = generation;
        map_[state] = std::move(sc);
        return true;
    }
    void drop(uintptr_t state) {
        std::lock_guard lock(mu_);
        map_.erase(state);
    }
    // A new block: the sidecars of blocks no update has reached for a while belong to pages the game has closed (one
    // that comes back gets the game's Init first).
    void drop_idle(uintptr_t keep) {
        std::erase_if(inline_, [&](const auto& kv) { return kv.first != keep && tick_ - kv.second.last_update > kIdleUpdates; });
        std::lock_guard lock(mu_);
        for (auto it = map_.begin(); it != map_.end();) {
            if (it->first != keep && tick_ - it->second->last_update > kIdleUpdates) {
                reinit_.insert(it->first);
                it = map_.erase(it);
            } else {
                ++it;
            }
        }
    }

    void fail(const char* what) {
        if (faulted_.exchange(true)) return;
        clear();
        if (on_fault_) on_fault_(what);
    }
    void fail_update(uintptr_t state, const char* what) {
        fail(what);
        if (reinit_if_dropped(state, generation_.load())) ops_.update(state);
    }

    void defer_page(uintptr_t state) {
        {
            std::lock_guard lock(mu_);
            map_.erase(state);
            reinit_.insert(state);
        }
        empty_page(state);
    }

    // A cached graph does not pass through store(). If a world changes while reading it,
    // do not leave proxy entries for the game's unhooked projection on the next frame.
    bool interrupted(uintptr_t state, uint64_t generation) {
        if (generation == generation_.load()) return false;
        defer_page(state);
        return true;
    }

    // The old proxy entries can point into a world that is gone. Hide them until Init has new records.
    void empty_page(uintptr_t state) {
        (void)m_.wr(at(state, L_.node_count), uint16_t{0});
        (void)m_.wr(at(state, L_.link_count), uint16_t{0});
        (void)m_.wr(at(state, L_.root_count), uint8_t{0});
        (void)m_.wr(at(state, L_.visited_count), uint16_t{0});
        for (auto offset : {L_.active, L_.hovered, L_.selected, L_.nearest})
            (void)m_.wr(at(state, offset), static_cast<uint64_t>(L_.none_index));
    }

    // A block whose sidecar was dropped while it held proxy slots gets the game's Init once, so its entries are the
    // game's own again (and no pick points at a proxy), projected as the page would have this frame. Best effort: this
    // also runs after a fault.
    bool reinit_if_dropped(uintptr_t state, uint64_t generation) {
        {
            std::lock_guard lock(mu_);
            if (!reinit_.contains(state)) return true;
        }
        uintptr_t records = 0;
        if (!m_.rd(at(state, L_.ui_records), &records) || !records || generation != generation_.load()) {
            empty_page(state);
            return false;  // keep the marker until on_init actually refills this block
        }
        on_init(state, records);
        if (interrupted(state, generation)) return false;
        (void)project_inline(m_, state, L_);
        for (auto offset : {L_.active, L_.hovered, L_.selected})
            (void)m_.wr(at(state, offset), static_cast<uint64_t>(L_.none_index));
        return true;
    }

    // Call the chain once with current entries. A served page has no links during the call, so the game's
    // Update returns immediately. Another DLL may replace the lists or call Init under us, changing the sidecar.
    void finish_update(uintptr_t state, const Sidecar* sc, uint64_t generation) {
        if (interrupted(state, generation)) return;
        if (sc) {
            if (sc->space == Sidecar::Space::Inline && !list_skills_first(m_, state, *sc, L_)) {
                if (!interrupted(state, generation)) fail_update(state, "listing the skills for the page's update");
                return;
            }
            if (!m_.wr(at(state, L_.link_count), uint16_t{0})) return fail_update(state, "setting the page's links aside");
        }
        if (interrupted(state, generation)) return;
        ops_.update(state);
        if (interrupted(state, generation)) return;
        uintptr_t records = 0;
        bool foreign = false;
        const bool listed = m_.rd(at(state, L_.ui_records), &records) && records &&
                            holds_foreign_tree(m_, state, records, L_, nullptr, &foreign);
        if (interrupted(state, generation)) return;
        if (!listed) return fail_update(state, "reading the page's nodes");
        const bool returning = std::exchange(inline_[state].foreign, foreign);
        if (foreign) return drop(state);
        const auto after = find(state);
        if (!after) {
            // The page projected the other tab before Update. Init just replaced those entries.
            if (returning) {
                const bool projected = project_inline(m_, state, L_);
                if (interrupted(state, generation)) return;
                if (!projected) return fail_update(state, "projecting the restored page");
            }
            return filter_inline(state, generation);
        }
        after->last_update = tick_;
        const bool updated = update_sidecar(m_, state, *after, L_, policy_);
        if (interrupted(state, generation)) return;
        if (!updated) fail_update(state, "updating the page's nodes");
    }

    // After the game's Update on a block its own page serves.
    void filter_inline(uintptr_t state, uint64_t generation) {
        if (policy_.blocked()) {
            const bool ok = filter_inline_reachable(m_, state, L_, policy_);
            if (interrupted(state, generation)) return;
            if (!ok) fail_update(state, "filtering the page's reachable nodes");
        }
    }

    Mem& m_;
    GameOps& ops_;
    const PageLayout L_;
    std::function<void(const char*)> on_fault_;
    BridgePolicy policy_;
    std::atomic<bool> enabled_{false}, faulted_{false};
    std::atomic<uint64_t> generation_{0};
    mutable std::mutex mu_;
    std::unordered_map<uintptr_t, std::shared_ptr<Sidecar>> map_;
    std::unordered_set<uintptr_t> reinit_;
    // UI thread only
    // Init on the HUD block must not replace the open page's record history.
    struct InlinePage {
        bool foreign = false;
        RecordsSig fit;
        uint64_t last_update = 0;
    };
    std::unordered_map<uintptr_t, InlinePage> inline_;
    RecordsSig scratch_;
    uint64_t tick_ = 0;
    Draw draw_;
};

}  // namespace kiln::skills::page_overflow
