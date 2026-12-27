// SPDX-License-Identifier: MIT
// kiln#274 page overflow: page_overflow_logic.h's Pager against an emulation of the game's SKILLS page (client 27093864,
// transcribed from the disassembly: skills/TreePage's frame, TreePageInit, TreePageUpdate, TreePageRootWalk,
// TreePageCanUnlearn, TreePageDrawNodes with its epilogue, TreePageDrawNode (its hover, click, visibility and unlock
// animation as a model), TreePageDrawNodeVisual's respec check, TreePageDrawLink and TreePageBestNode, plus the HUD
// badge's Init + Update + BestNode). The emulated page calls its hooked functions through a dispatch, as the game calls
// them through Kiln's hooks; the Pager's GameOps are the emulated originals.
//
//   1. Equivalence: trees within the game's caps, with the Pager's layout told a cap is lower (nodes, links, roots,
//      neighbours), so Kiln serves them: every frame of a scripted session (mouse hover in every direction, clicks,
//      lock, learn and its animation, gamepad, hidden page, hover off, respec walks and unlearn, focus, the HUD badge)
//      draws the same nodes with the same widget ids, hover flags, respec marks and animation, the same links, plays the
//      hover sound and sets the hover timer on the same frames, writes the same hover offset, and leaves the same r13,
//      active, hovered, selected and badge as the game alone.
//   2. kiln#274: a 264-node tree (6 game and 2 Kiln nodes past the cap): the game alone draws 256; with Kiln
//      all 264 draw, link, hover, select, learn (with the animation), take the gamepad, count for the badge and the HUD,
//      and answer the respec check like a brute-force reference; SkillTreeCanvas gets all 264.
//   3. Records that change under an open page (rebuild by id, back to the game's own page when it fits), a tree that
//      grows past the caps after the game's Init, idle and world drops, faults (back to the game's 256-node page).
//
// `--vanilla` runs the Kiln worlds without Kiln (the game as shipped): the kiln#274 checks must fail (tests/canvas_test.sh
// asserts that).
#include <algorithm>
#include <cfloat>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <utility>
#include <vector>

#include "page_overflow_logic.h"

using namespace kiln::skills::page_overflow;

namespace {

int g_checks = 0, g_failed = 0;
bool g_vanilla_only = false;

void check_impl(bool ok, const char* what, int line) {
    ++g_checks;
    if (!ok) {
        ++g_failed;
        if (g_failed <= 60) std::printf("FAIL line %d: %s\n", line, what);
    }
}
#define CHECK(c) check_impl(static_cast<bool>(c), #c, __LINE__)

template <class T>
T get(uintptr_t a) {
    T v;
    std::memcpy(&v, reinterpret_cast<const void*>(a), sizeof v);
    return v;
}
template <class T>
void put(uintptr_t a, T v) {
    std::memcpy(reinterpret_cast<void*>(a), &v, sizeof v);
}

// The emulated client's own layout (client 27093864; what sigdb client.d/skills-page.json captures).
namespace G {
constexpr uintptr_t MODE = 0x00, TOOLTIP = 0x28, CANVAS = 0x40, MINDIST = 0x48, NEAREST = 0x50, HOVERED = 0x58,
                    ACTIVE = 0x60, SELECTED = 0x68, FOCUS = 0x70, HOVERTIME = 0x78;
constexpr uintptr_t ENT = 0x80, ESZ = 0x50, NCOUNT = 0x5080, ROOTS = 0x5088, RCOUNT = 0x5188, LINKS = 0x5190,
                    LCOUNT = 0x5990, VIS = 0x5994, VCOUNT = 0x5d94, UIREC = 0x5e00, STATE_SIZE = 0x5e08;
constexpr uintptr_t E_SCREEN = 0x04, E_CENTER = 0x0c, E_VISIBLE = 0x14, E_DIST = 0x18, E_HOV = 0x1c, E_ANIM = 0x20,
                    E_REACH = 0x28, E_NB = 0x30, E_NBC = 0x40, E_REC = 0x48;
constexpr uintptr_t R_TYPE = 0x04, R_POS = 0x14, R_COST = 0x1c, R_MAXL = 0x40, R_LVL = 0x41, R_UNL = 0x43, R_SIZE = 0x44;
constexpr uintptr_t M_BITS = 0x08, M_CAP = 0x10, M_VALS = 0x40, M_LPTR = 0x58, M_LCNT = 0x60, L_STRIDE = 0x10,
                    L_FROM = 0x04, L_TO = 0x08;
constexpr uintptr_t C_ZOOM = 0x10, C_CENTRE = 0x20, C_SIZE = 0x38;
constexpr uint64_t NONE = 0xffff;
constexpr uint32_t NODE_CAP = 256, ROOT_CAP = 32, LINK_CAP = 512, NB_CAP = 8, VIS_CAP = 256;
constexpr float HOVER_RADIUS = 90.0f;
constexpr uint64_t ANIM_MS = 500;
}  // namespace G

PageLayout client_layout() {
    PageLayout l;
    l.state_size = 0x5e08;
    l.entries = 0x80;
    l.entry_size = 0x50;
    l.node_count = 0x5080;
    l.node_cap = 256;
    l.roots = 0x5088;
    l.root_count = 0x5188;
    l.root_cap = 32;
    l.links = 0x5190;
    l.link_count = 0x5990;
    l.link_cap = 512;
    l.visited = 0x5994;
    l.visited_count = 0x5d94;
    l.ui_records = 0x5e00;
    l.canvas = 0x40;
    l.canvas_zoom = 0x10;
    l.canvas_centre = 0x20;
    l.canvas_size = 0x38;
    l.min_dist = 0x48;
    l.nearest = 0x50;
    l.hovered = 0x58;
    l.active = 0x60;
    l.selected = 0x68;
    l.none_index = 0xffff;
    l.entry_screen_pos = 0x04;
    l.entry_visible = 0x14;
    l.entry_dist = 0x18;
    l.entry_hovered = 0x1c;
    l.entry_unlock_time = 0x20;
    l.entry_reachable = 0x28;
    l.entry_neighbor_count = 0x40;
    l.entry_record = 0x48;
    l.neighbor_cap = 8;
    l.map_bits = 0x08;
    l.map_cap = 0x10;
    l.map_values = 0x40;
    l.links_ptr = 0x58;
    l.links_count = 0x60;
    l.link_from = 0x04;
    l.link_to = 0x08;
    l.link_stride = 0x10;
    l.rec_size = 0x44;
    l.rec_type = 0x04;
    l.rec_pos = 0x14;
    l.rec_cost = 0x1c;
    l.rec_max_level = 0x40;
    l.rec_level = 0x41;
    l.rec_unlocked = 0x43;
    l.app_input = 0x10;
    l.gamepad_flag = 0x01;
    return l;
}

// Host memory with bounds (the arena) and fault injection, as the Pager sees game memory.
struct Arena {
    explicit Arena(size_t n) : buf(n, 0) {}
    std::vector<uint8_t> buf;
    size_t used = 64;
    uintptr_t alloc(size_t n) {
        used = (used + 63) & ~size_t{63};
        const uintptr_t p = reinterpret_cast<uintptr_t>(buf.data()) + used;
        used += n;
        if (used > buf.size()) {
            std::printf("arena full\n");
            std::abort();
        }
        return p;
    }
    bool has(uintptr_t p, size_t n) const {
        const uintptr_t b = reinterpret_cast<uintptr_t>(buf.data());
        return p >= b && n <= buf.size() && p - b <= buf.size() - n;
    }
};

struct HostMem final : Mem {
    Arena* a = nullptr;
    uintptr_t bad_read = 0, bad_write = 0;  // an access that covers this address fails
    Pager* clear_on_read = nullptr;
    uintptr_t clear_at = 0;
    bool read(void* dst, uintptr_t src, size_t n) override {
        if (clear_on_read && (!clear_at || src == clear_at)) std::exchange(clear_on_read, nullptr)->clear();
        if (!a->has(src, n) || (bad_read && bad_read >= src && bad_read < src + n)) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    }
    bool write(uintptr_t dst, const void* src, size_t n) override {
        if (!a->has(dst, n) || (bad_write && bad_write >= dst && bad_write < dst + n)) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    }
};

struct Node {
    uint32_t id = 0, slot = 0;
    uint8_t type = 1;
    float x = 0, y = 0;
    uint16_t cost = 1;
    uint8_t max_level = 1, level = 0, unlocked = 0;
};

struct Tree {
    std::vector<Node> nodes;                          // page order (slots ascending)
    std::vector<std::pair<uint32_t, uint32_t>> links;  // ids
    uint32_t map_cap = 0;
};

struct Rng {
    uint64_t s;
    uint32_t next() {
        s ^= s << 13;
        s ^= s >> 7;
        s ^= s << 17;
        return static_cast<uint32_t>(s >> 11);
    }
    uint32_t below(uint32_t n) { return next() % n; }
};

// A connected tree: `roots` roots spread over the page order, every other node linked to an earlier one, `extra` more
// links, no node past `max_deg` neighbours, some nodes learned outward from the roots.
Tree make_tree(uint32_t n, uint32_t roots, uint32_t extra, uint64_t seed, uint32_t max_deg = 8,
               uint32_t first_id = 1000) {
    Tree t;
    Rng r{seed * 0x9E3779B97F4A7C15ull + 7};
    uint32_t slot = 0;
    for (uint32_t i = 0; i < n; ++i) {
        Node nd;
        nd.id = first_id + i * 3 + (i % 2);
        slot += 1 + (r.below(4) == 0 ? r.below(3) : 0);
        nd.slot = slot;
        nd.type = (roots && i % std::max(1u, n / roots) == 0 && i / std::max(1u, n / roots) < roots) ? 0 : 1;
        nd.x = static_cast<float>(i % 16) * 120.0f + static_cast<float>(r.below(20));
        nd.y = static_cast<float>(i / 16) * 120.0f + static_cast<float>(r.below(20));
        nd.cost = static_cast<uint16_t>(1 + r.below(5));
        nd.max_level = static_cast<uint8_t>(1 + r.below(3));
        t.nodes.push_back(nd);
    }
    t.nodes[0].type = 0;
    t.map_cap = slot + 64;
    std::vector<uint32_t> deg(n, 0);
    std::set<std::pair<uint32_t, uint32_t>> have;
    std::vector<std::pair<uint32_t, uint32_t>> idx_links;
    auto link = [&](uint32_t a, uint32_t b) {
        if (a == b || have.count({std::min(a, b), std::max(a, b)}) || deg[a] >= max_deg || deg[b] >= max_deg) return false;
        have.insert({std::min(a, b), std::max(a, b)});
        ++deg[a];
        ++deg[b];
        idx_links.emplace_back(a, b);
        return true;
    };
    for (uint32_t i = 1; i < n; ++i) {
        if (t.nodes[i].type == 0) continue;
        for (int tries = 0; tries < 64; ++tries) {
            const uint32_t j = i > 6 ? i - 1 - r.below(std::min(i, 12u)) : r.below(i);
            if (deg[j] + 1 < max_deg && link(j, i)) break;
        }
    }
    for (uint32_t k = 0, tries = 0; k < extra && tries < extra * 20; ++tries)
        if (link(r.below(n), r.below(n))) ++k;
    // learned outward from the roots
    std::vector<std::vector<uint32_t>> adj(n);
    for (auto [a, b] : idx_links) {
        adj[a].push_back(b);
        adj[b].push_back(a);
    }
    for (int pass = 0; pass < 3; ++pass)
        for (uint32_t i = 0; i < n; ++i) {
            Node& nd = t.nodes[i];
            if (nd.type == 0 || nd.unlocked) continue;
            bool next_to = false;
            for (uint32_t j : adj[i]) next_to = next_to || t.nodes[j].type == 0 || t.nodes[j].unlocked;
            if (next_to && r.below(3) == 0) {
                nd.unlocked = 1;
                nd.level = static_cast<uint8_t>(1 + r.below(nd.max_level));
            }
        }
    for (auto [a, b] : idx_links) t.links.emplace_back(t.nodes[a].id, t.nodes[b].id);
    return t;
}

struct Input {
    uint32_t mouse = 0;  // the node id under the mouse
    bool click = false, gamepad = false, learn = false, unlearn = false, lock = false, hidden = false, respec = false;
    bool inactive = false;  // the page's UI takes no input this frame (0xa54650 false): no badge scan, no respec walk
    uint8_t allow = 1;
    uint32_t focus = 0;  // a focus request when the page opens
    bool move = false;
    float cx = 0, cy = 0, view_half = 600.0f;
};

struct Drawn {
    uint32_t widget = 0, id = 0;
    uint8_t hovered = 0, visible = 0;
    int orphan = 0;  // DrawNodeVisual's respec check: 0 not made, 1 CanUnlearn false, 2 true
    bool anim = false;
    float sx = 0.0f, sy = 0.0f;  // the entry's screen position DrawNode draws it at (the page's projection)
    bool operator==(const Drawn&) const = default;
};

struct Frame {
    std::vector<Drawn> nodes;
    std::vector<std::pair<uint32_t, uint32_t>> links;
    bool timer = false, sound = false;
    float off[2] = {-12345.0f, -12345.0f};
    uint32_t r13 = 0, active = 0, hovered = 0, selected = 0, tip = 0;
    int tip_orphan = 0;
    uint16_t badge = 0xffff;
    bool int3 = false;
    uint32_t learned = 0, unlearned = 0;
};

struct World;

struct Ops final : GameOps {
    World* w = nullptr;
    bool clear_after_node = false, clear_after_link = false;
    void init(uintptr_t state, uintptr_t records) override;
    void update(uintptr_t state) override;
    void root_walk(uintptr_t state, uintptr_t entry, uint32_t skip_id, uint16_t depth) override;
    uint8_t can_unlearn(uintptr_t state, uintptr_t entry) override;
    void draw_nodes(uintptr_t state, void* hover_offset, uint8_t allow_hover) override;
    void draw_node(uintptr_t state, uintptr_t entry, uint64_t index) override;
    void draw_link(void* frame, uintptr_t state, const uint16_t* pair) override;
    uintptr_t best_node(uintptr_t state) override;
    bool hover_input(bool* is_gamepad, float* radius) override;
};

struct World {
    Arena arena{4u << 20};
    HostMem mem;
    Tree tree;
    uintptr_t records = 0, bits = 0, values = 0, links = 0, canvas = 0, page = 0, hud = 0;
    uint32_t links_room = 0;
    Input in;
    uint64_t now = 1000;
    Frame* log = nullptr;
    bool int3 = false, page_new = true;
    Ops ops;
    std::unique_ptr<Pager> pager;
    std::vector<std::string> faults;
    // another DLL's hook on skills/TreePageUpdate (empty: none): under Kiln's (it hooked first: Kiln's original runs
    // it), or over it
    std::function<void(uintptr_t)> hook_under, hook_over;

    World(const Tree& t, const PageLayout* kiln, bool enabled = true, BridgePolicy policy = {}) : tree(t) {
        mem.a = &arena;
        records = arena.alloc(0x80);
        const size_t nwords = (t.map_cap + 63) / 64;
        bits = arena.alloc(8 * nwords);
        values = arena.alloc(G::R_SIZE * t.map_cap);
        links_room = static_cast<uint32_t>(t.links.size()) + 256;
        links = arena.alloc(G::L_STRIDE * links_room);
        put<uintptr_t>(records + G::M_BITS, bits);
        put<uint64_t>(records + G::M_CAP, t.map_cap);
        put<uintptr_t>(records + G::M_VALS, values);
        put<uintptr_t>(records + G::M_LPTR, links);
        put<uint64_t>(records + G::M_LCNT, 0);
        for (const Node& nd : t.nodes) write_node(nd);
        for (auto [a, b] : t.links) add_link(a, b);
        canvas = arena.alloc(0x200);
        put<float>(canvas + G::C_ZOOM, 1.25f);
        put<float>(canvas + G::C_CENTRE, 700.0f);
        put<float>(canvas + G::C_CENTRE + 4, 500.0f);
        put<float>(canvas + G::C_SIZE, 4000.0f);
        put<float>(canvas + G::C_SIZE + 4, 3000.0f);
        page = arena.alloc(G::STATE_SIZE);
        hud = arena.alloc(G::STATE_SIZE);
        ops.w = this;
        if (kiln && !g_vanilla_only) {
            pager = std::make_unique<Pager>(mem, ops, *kiln, [this](const char* what) { faults.emplace_back(what); },
                                            std::move(policy));
            if (enabled) pager->enable();
        }
    }

    // ---- the records map ----
    uintptr_t rec_at(uint32_t slot) const { return values + slot * G::R_SIZE; }
    void write_node(const Node& nd) {
        const uintptr_t w = bits + (nd.slot / 64) * 8;
        put<uint64_t>(w, get<uint64_t>(w) | (uint64_t{1} << (nd.slot % 64)));
        const uintptr_t rec = rec_at(nd.slot);
        std::memset(reinterpret_cast<void*>(rec), 0, G::R_SIZE);
        put<uint32_t>(rec, nd.id);
        put<uint8_t>(rec + G::R_TYPE, nd.type);
        put<float>(rec + G::R_POS, nd.x);
        put<float>(rec + G::R_POS + 4, nd.y);
        put<uint16_t>(rec + G::R_COST, nd.cost);
        put<uint8_t>(rec + G::R_MAXL, nd.max_level);
        put<uint8_t>(rec + G::R_LVL, nd.level);
        put<uint8_t>(rec + G::R_UNL, nd.unlocked);
    }
    void remove_node(uint32_t id) {
        for (const Node& nd : tree.nodes)
            if (nd.id == id) {
                const uintptr_t w = bits + (nd.slot / 64) * 8;
                put<uint64_t>(w, get<uint64_t>(w) & ~(uint64_t{1} << (nd.slot % 64)));
            }
    }
    void add_link(uint32_t a, uint32_t b) {
        const uint64_t n = get<uint64_t>(records + G::M_LCNT);
        if (n >= links_room) std::abort();
        put<uint32_t>(links + n * G::L_STRIDE + G::L_FROM, a);
        put<uint32_t>(links + n * G::L_STRIDE + G::L_TO, b);
        put<uint64_t>(records + G::M_LCNT, n + 1);
    }
    uintptr_t rec_of(uint32_t id) const {
        for (const Node& nd : tree.nodes)
            if (nd.id == id) return rec_at(nd.slot);
        return 0;
    }
    // node ids in page order (the occupied slots, ascending)
    std::vector<uint32_t> order() const {
        std::vector<uint32_t> out;
        const uint64_t cap = get<uint64_t>(records + G::M_CAP);
        for (uint64_t s = 0; s < cap; ++s)
            if (get<uint64_t>(bits + (s / 64) * 8) >> (s % 64) & 1) out.push_back(get<uint32_t>(rec_at(static_cast<uint32_t>(s))));
        return out;
    }
    uint32_t id_of(uint64_t idx) const {
        const auto o = order();
        return idx < o.size() ? o[idx] : 0;
    }

    // ---- dispatch: the hooked functions' entries ----
    void d_init(uintptr_t s, uintptr_t r) { pager ? pager->on_init(s, r) : g_init(s, r); }
    void d_update(uintptr_t s) {
        if (hook_over) hook_over(s);
        pager ? pager->on_update(s) : under_update(s);
    }
    void under_update(uintptr_t s) {  // what Kiln's hook calls
        if (hook_under) hook_under(s);
        g_update(s);
    }
    void d_root_walk(uintptr_t s, uintptr_t e, uint32_t skip, uint16_t depth) {
        pager ? pager->on_root_walk(s, e, skip, depth) : g_root_walk(s, e, skip, depth);
    }
    uint8_t d_can_unlearn(uintptr_t s, uintptr_t e) { return pager ? pager->on_can_unlearn(s, e) : g_can_unlearn(s, e); }
    void d_draw_nodes(uintptr_t s, float* off, uint8_t allow) {
        pager ? pager->on_draw_nodes(s, off, allow) : g_draw_nodes(s, off, allow);
    }
    void d_draw_node(uintptr_t s, uintptr_t e, uint64_t i) { pager ? pager->on_draw_node(s, e, i) : g_draw_node(s, e, i); }
    void d_draw_link(void* f, uintptr_t s, const uint16_t* p) { pager ? pager->on_draw_link(f, s, p) : g_draw_link(f, s, p); }
    uintptr_t d_best_node(uintptr_t s) { return pager ? pager->on_best_node(s) : g_best_node(s); }

    // ---- the game's functions ----
    static uintptr_t entry(uintptr_t s, uint64_t i) { return s + G::ENT + i * G::ESZ; }
    static uintptr_t rec(uintptr_t e) { return get<uintptr_t>(e + G::E_REC); }
    static bool on(uintptr_t r) { return get<uint8_t>(r + G::R_TYPE) == 0 || get<uint8_t>(r + G::R_UNL) != 0; }

    // TreePageInit (0xd6ded0)
    void g_init(uintptr_t s, uintptr_t recs) {
        put<uintptr_t>(s + G::UIREC, recs);
        const uintptr_t b = get<uintptr_t>(recs + G::M_BITS), v = get<uintptr_t>(recs + G::M_VALS);
        const uint64_t cap = get<uint64_t>(recs + G::M_CAP);
        uint16_t n = 0;
        uint8_t nr = 0;
        for (uint64_t slot = 0; slot < cap && n < G::NODE_CAP; ++slot) {
            if (!(get<uint64_t>(b + (slot / 64) * 8) >> (slot % 64) & 1)) continue;
            const uintptr_t r = v + slot * G::R_SIZE, e = entry(s, n);
            std::memset(reinterpret_cast<void*>(e), 0, G::ESZ);
            put<uint32_t>(e, get<uint32_t>(r));
            put<float>(e + G::E_DIST, FLT_MAX);
            put<uint16_t>(e + G::E_REACH, 0xff00);
            put<uintptr_t>(e + G::E_REC, r);
            if (get<uint8_t>(r + G::R_TYPE) == 0 && nr < G::ROOT_CAP) put<uintptr_t>(s + G::ROOTS + 8 * nr++, e);
            ++n;
        }
        put<uint16_t>(s + G::NCOUNT, n);
        put<uint8_t>(s + G::RCOUNT, nr);
        const uintptr_t lp = get<uintptr_t>(recs + G::M_LPTR);
        const uint64_t lc = get<uint64_t>(recs + G::M_LCNT);
        uint16_t nl = 0;
        auto find = [&](uint32_t id) -> int {
            for (uint16_t i = 0; i < n; ++i)
                if (get<uint32_t>(entry(s, i)) == id) return i;
            return -1;
        };
        // a neighbour the entry lists already is skipped (0xd6e140, 0xd6e1a7), a full list takes no more (0xd6e169)
        auto add_nb = [&](int a, int b) {
            const uintptr_t e = entry(s, static_cast<uint64_t>(a));
            const uint8_t c = get<uint8_t>(e + G::E_NBC);
            for (uint8_t k = 0; k < c; ++k)
                if (get<uint16_t>(e + G::E_NB + 2 * k) == static_cast<uint16_t>(b)) return;
            if (c >= G::NB_CAP) return;
            put<uint16_t>(e + G::E_NB + 2 * c, static_cast<uint16_t>(b));
            put<uint8_t>(e + G::E_NBC, static_cast<uint8_t>(c + 1));
        };
        for (uint64_t i = 0; i < lc; ++i) {
            const int a = find(get<uint32_t>(lp + i * G::L_STRIDE + G::L_FROM));
            const int b = find(get<uint32_t>(lp + i * G::L_STRIDE + G::L_TO));
            if (a < 0 || b < 0 || a == b) continue;
            // a full links array skips the whole link, its neighbours too (0xd6e0df: je to the loop's end)
            if (nl >= G::LINK_CAP) continue;
            put<uint16_t>(s + G::LINKS + 4 * nl, static_cast<uint16_t>(a));
            put<uint16_t>(s + G::LINKS + 4 * nl + 2, static_cast<uint16_t>(b));
            ++nl;
            add_nb(a, b);
            add_nb(b, a);
        }
        put<uint16_t>(s + G::LCOUNT, nl);
    }

    // TreePageUpdate (0xdbc090)
    void g_update(uintptr_t s) {
        for (uint16_t i = 0; i < get<uint16_t>(s + G::LCOUNT); ++i) {
            const uintptr_t ea = entry(s, get<uint16_t>(s + G::LINKS + 4 * i)), eb = entry(s, get<uint16_t>(s + G::LINKS + 4 * i + 2));
            const uintptr_t ra = rec(ea), rb = rec(eb);
            if (on(ra) && get<uint8_t>(rb + G::R_TYPE) != 0 && get<uint8_t>(rb + G::R_UNL) == 0) put<uint8_t>(eb + G::E_REACH, 1);
            if (on(rb) && get<uint8_t>(ra + G::R_TYPE) != 0 && get<uint8_t>(ra + G::R_UNL) == 0) put<uint8_t>(ea + G::E_REACH, 1);
        }
    }

    // TreePageRootWalk (0xb3ea00); its int3 at 256 visited nodes is recorded instead
    void g_root_walk(uintptr_t s, uintptr_t e, uint32_t skip, uint16_t depth) {
        const uint32_t id = get<uint32_t>(e);
        if (skip && id == skip) return;
        if (!on(rec(e))) return;
        const uint16_t vc = get<uint16_t>(s + G::VCOUNT);
        for (uint16_t k = 0; k < vc; ++k)
            if (get<uint32_t>(s + G::VIS + 4 * k) == id) return;
        if (vc == G::VIS_CAP) {
            int3 = true;
            return;
        }
        put<uint32_t>(s + G::VIS + 4 * vc, id);
        put<uint16_t>(s + G::VCOUNT, static_cast<uint16_t>(vc + 1));
        for (uint8_t k = 0; k < get<uint8_t>(e + G::E_NBC); ++k) {
            const uint16_t nb = get<uint16_t>(e + G::E_NB + 2 * k);
            if (nb >= get<uint16_t>(s + G::NCOUNT)) continue;
            d_root_walk(s, entry(s, nb), skip, static_cast<uint16_t>(depth + 1));
        }
    }

    // TreePageCanUnlearn (0xb34d00)
    uint8_t g_can_unlearn(uintptr_t s, uintptr_t e) {
        const uintptr_t r = rec(e);
        if (get<uint8_t>(r + G::R_MAXL) > 0 && get<uint8_t>(r + G::R_LVL) > 1) return 1;
        uint8_t ok = get<uint8_t>(r + G::R_TYPE) != 0 ? get<uint8_t>(r + G::R_UNL) : 1;
        for (uint8_t k = 0; k < get<uint8_t>(e + G::E_NBC); ++k) {
            const uint16_t nb = get<uint16_t>(e + G::E_NB + 2 * k);
            if (nb >= get<uint16_t>(s + G::NCOUNT)) continue;
            const uintptr_t en = entry(s, nb);
            if (!on(rec(en))) continue;
            bool found = false;
            for (uint16_t j = 0; j < get<uint16_t>(s + G::VCOUNT); ++j) found = found || get<uint32_t>(s + G::VIS + 4 * j) == get<uint32_t>(en);
            ok = static_cast<uint8_t>(ok & (found ? 1 : 0));
        }
        return ok;
    }

    // TreePageDrawNodes (0xcce6a0), with its epilogue
    void g_draw_nodes(uintptr_t s, void* off_p, uint8_t allow) {
        if (in.hidden) return;  // its early exit: no loop, no epilogue
        auto* off = static_cast<float*>(off_p);
        uint64_t r15 = G::NONE;
        for (uint64_t i = 0; i < get<uint16_t>(s + G::NCOUNT); ++i) {
            const uintptr_t e = entry(s, i);
            const bool near = G::HOVER_RADIUS > get<float>(e + G::E_DIST);
            bool cond;
            if (in.gamepad) {
                cond = i == get<uint64_t>(s + G::NEAREST) && near;
            } else {
                const uint64_t sel = get<uint64_t>(s + G::SELECTED);
                cond = sel != G::NONE ? i == sel : i == get<uint64_t>(s + G::HOVERED);
            }
            if (cond && allow && get<uint8_t>(rec(e) + G::R_TYPE) != 0) {
                r15 = i;
                put<uint8_t>(e + G::E_HOV, 1);
                const uintptr_t c = get<uintptr_t>(s + G::CANVAS);
                const float zoom = get<float>(c + G::C_ZOOM);
                off[0] = get<float>(e + G::E_SCREEN) -
                         (get<float>(c + G::C_CENTRE) / get<float>(c + G::C_SIZE)) * (get<float>(c + G::C_SIZE) * zoom);
                off[1] = get<float>(e + G::E_SCREEN + 4) -
                         (get<float>(c + G::C_CENTRE + 4) / get<float>(c + G::C_SIZE + 4)) * (get<float>(c + G::C_SIZE + 4) * zoom);
            } else {
                put<uint8_t>(e + G::E_HOV, 0);
            }
            d_draw_node(s, e, i);
        }
        if (get<uint64_t>(s + G::ACTIVE) != r15) {
            put<uint64_t>(s + G::HOVERTIME, now);
            if (log) log->timer = true;
            if (r15 != G::NONE) {
                if (log) log->sound = true;
                put<uint64_t>(s + G::ACTIVE, r15);
                return;
            }
        }
        put<uint64_t>(s + G::ACTIVE, r15);
        if (r15 == G::NONE) put<uint64_t>(s + G::SELECTED, G::NONE);
    }

    // TreePageDrawNodeVisual's (0xd21e20) respec check
    int draw_node_visual(uintptr_t e, uintptr_t s) {
        if (get<uint32_t>(s + G::MODE) != 1) return 0;
        const uintptr_t r = rec(e);
        if (get<uint8_t>(r + G::R_TYPE) == 0 || get<uint8_t>(r + G::R_UNL) == 0) return 0;
        const uint64_t a = get<uint64_t>(s + G::ACTIVE);
        if (a >= get<uint16_t>(s + G::NCOUNT)) return 0;
        const uintptr_t rbx = entry(s, a);
        if (e == rbx) return 0;
        const uint32_t id = get<uint32_t>(e);
        for (uint16_t j = 0; j < get<uint16_t>(s + G::VCOUNT); ++j)
            if (get<uint32_t>(s + G::VIS + 4 * j) == id) return 0;
        return d_can_unlearn(s, rbx) ? 2 : 1;
    }

    // TreePageDrawNode (0xccd920), as a model: widget id index + 1; the mouse hovers and clicks non-root nodes; on screen
    // within the view; the unlock animation ends after 500 ms
    void g_draw_node(uintptr_t s, uintptr_t e, uint64_t idx) {
        const uint32_t id = get<uint32_t>(e);
        const uintptr_t r = rec(e);
        const uintptr_t c = get<uintptr_t>(s + G::CANVAS);
        Drawn d;
        d.widget = static_cast<uint32_t>(idx + 1);
        d.id = id;
        d.hovered = get<uint8_t>(e + G::E_HOV);
        d.sx = get<float>(e + G::E_SCREEN);
        d.sy = get<float>(e + G::E_SCREEN + 4);
        const float dx = std::fabs(get<float>(r + G::R_POS) - get<float>(c + G::C_CENTRE));
        const float dy = std::fabs(get<float>(r + G::R_POS + 4) - get<float>(c + G::C_CENTRE + 4));
        d.visible = dx <= in.view_half && dy <= in.view_half ? 1 : 0;
        put<uint8_t>(e + G::E_VISIBLE, d.visible);
        put<float>(e + G::E_CENTER, get<float>(e + G::E_SCREEN));
        put<float>(e + G::E_CENTER + 4, get<float>(e + G::E_SCREEN + 4));
        if (get<uint8_t>(r + G::R_TYPE) != 0) {
            if (!in.gamepad && in.mouse == id) {
                put<uint64_t>(s + G::HOVERED, idx);
                if (in.click) put<uint64_t>(s + G::SELECTED, idx);
            } else if (get<uint64_t>(s + G::HOVERED) == idx) {
                put<uint64_t>(s + G::HOVERED, G::NONE);
            }
        }
        d.orphan = draw_node_visual(e, s);
        const int64_t t = get<int64_t>(e + G::E_ANIM);
        if (t && now - static_cast<uint64_t>(t) > G::ANIM_MS) put<int64_t>(e + G::E_ANIM, 0);
        d.anim = get<int64_t>(e + G::E_ANIM) != 0;
        if (log) log->nodes.push_back(d);
    }

    // TreePageDrawLink (0xd22a70)
    void g_draw_link(void*, uintptr_t s, const uint16_t* pair) {
        const uintptr_t ea = entry(s, pair[0]), eb = entry(s, pair[1]);
        if (!get<uint8_t>(ea + G::E_VISIBLE) && !get<uint8_t>(eb + G::E_VISIBLE)) return;
        if (log) log->links.emplace_back(get<uint32_t>(ea), get<uint32_t>(eb));
    }

    // TreePageBestNode (0xd56bc0); the page's own scan (0xcd3fa4) is the same
    uintptr_t g_best_node(uintptr_t s) {
        uintptr_t best = 0;
        for (uint64_t i = 0; i < get<uint16_t>(s + G::NCOUNT); ++i) {
            const uintptr_t e = entry(s, i), r = rec(e);
            bool cand = get<uint8_t>(e + G::E_REACH) != 0;
            if (on(r)) cand = cand || get<uint8_t>(r + G::R_LVL) != get<uint8_t>(r + G::R_MAXL);
            if (!cand) continue;
            if (!best || get<uint16_t>(r + G::R_COST) > get<uint16_t>(rec(best) + G::R_COST)) best = e;
        }
        return best;
    }

    // skills/TreePage (0xcd3600): one frame of the page
    Frame frame() {
        Frame f;
        log = &f;
        int3 = false;
        now += 16;
        const uintptr_t s = page;
        if (page_new) {
            put<uint64_t>(s + 0x2c, 0);
            put<uint64_t>(s + 0x34, 0);
            put<uint32_t>(s + G::FOCUS, 0);
            put<uint64_t>(s + G::MODE, 0);
            put<uint16_t>(s + G::TOOLTIP, 0x100);
            put<uint64_t>(s + G::HOVERED, G::NONE);
            put<uint64_t>(s + G::ACTIVE, G::NONE);
            put<uint64_t>(s + G::SELECTED, G::NONE);
            put<uint16_t>(s + G::NCOUNT, 0);
            put<uint8_t>(s + G::RCOUNT, 0);
            put<uint16_t>(s + G::LCOUNT, 0);
            put<uint16_t>(s + G::VCOUNT, 0);
            put<uintptr_t>(s + G::CANVAS, canvas);
            d_init(s, records);
            if (in.focus)
                for (uint16_t i = 0; i < get<uint16_t>(s + G::NCOUNT); ++i)
                    if (get<uint32_t>(entry(s, i)) == in.focus) {
                        put<uint32_t>(s + G::FOCUS, in.focus);
                        put<float>(canvas + G::C_CENTRE, get<float>(rec(entry(s, i)) + G::R_POS));
                        put<float>(canvas + G::C_CENTRE + 4, get<float>(rec(entry(s, i)) + G::R_POS + 4));
                        break;
                    }
            page_new = false;
        }
        put<uint32_t>(s + G::MODE, in.respec ? 1 : 0);
        if (in.move) {
            put<float>(canvas + G::C_CENTRE, in.cx);
            put<float>(canvas + G::C_CENTRE + 4, in.cy);
        }
        // projection (0xcd3e7a)
        put<float>(s + G::MINDIST, FLT_MAX);
        for (uint64_t i = 0; i < get<uint16_t>(s + G::NCOUNT); ++i) {
            const uintptr_t e = entry(s, i), r = rec(e), c = canvas;
            const float px = get<float>(r + G::R_POS), py = get<float>(r + G::R_POS + 4);
            const float zoom = get<float>(c + G::C_ZOOM), sx = get<float>(c + G::C_SIZE), sy = get<float>(c + G::C_SIZE + 4);
            put<float>(e + G::E_SCREEN, (sx * zoom) * (px / sx));
            put<float>(e + G::E_SCREEN + 4, (py / sy) * (sy * zoom));
            const float dx = get<float>(c + G::C_CENTRE) - px, dy = get<float>(c + G::C_CENTRE + 4) - py;
            const float d = std::sqrt(dy * dy + dx * dx);
            put<float>(e + G::E_DIST, d);
            if (get<float>(s + G::MINDIST) > d) {
                put<uint64_t>(s + G::NEAREST, i);
                put<float>(s + G::MINDIST, d);
            }
            put<uint8_t>(e + G::E_REACH, 0);
        }
        put<uint8_t>(s + 0x29, 0);
        d_update(s);
        const uint64_t a = get<uint64_t>(s + G::ACTIVE);
        const uintptr_t r13 = a != G::NONE && a < get<uint16_t>(s + G::NCOUNT) ? entry(s, a) : 0;
        f.r13 = r13 ? get<uint32_t>(r13) : 0;
        // the badge scan and the respec walk, only while the page's UI takes input (0xcd3f97: 0xa54650 false skips both)
        uintptr_t best = 0;
        for (uint64_t i = 0; !in.inactive && i < get<uint16_t>(s + G::NCOUNT); ++i) {
            const uintptr_t e = entry(s, i), r = rec(e);
            bool cand = get<uint8_t>(e + G::E_REACH) != 0;
            if (on(r)) cand = cand || get<uint8_t>(r + G::R_LVL) != get<uint8_t>(r + G::R_MAXL);
            if (cand && (!best || get<uint16_t>(r + G::R_COST) > get<uint16_t>(rec(best) + G::R_COST))) best = e;
        }
        f.badge = best ? get<uint16_t>(rec(best) + G::R_COST) : 0xffff;
        if (!in.inactive && get<uint32_t>(s + G::MODE) == 1) {
            put<uint16_t>(s + G::VCOUNT, 0);
            const uint32_t skip = r13 ? get<uint32_t>(r13) : 0;
            for (uint8_t i = 0; i < get<uint8_t>(s + G::RCOUNT); ++i) d_root_walk(s, get<uintptr_t>(s + G::ROOTS + 8 * i), skip, 0);
        }
        d_draw_nodes(s, f.off, in.allow);
        for (uint16_t i = 0; i < get<uint16_t>(s + G::LCOUNT); ++i)
            d_draw_link(nullptr, s, reinterpret_cast<const uint16_t*>(s + G::LINKS + 4 * i));
        // learn / unlearn (Helper_d68f80 and 0xcd0990 as a model)
        if (r13) {
            const uintptr_t r = rec(r13);
            if (!in.respec && in.learn && get<uint8_t>(r13 + G::E_REACH) && get<uint8_t>(r + G::R_UNL) == 0) {
                put<uint8_t>(r + G::R_UNL, 1);
                put<uint8_t>(r + G::R_LVL, 1);
                put<int64_t>(r13 + G::E_ANIM, static_cast<int64_t>(now));
                f.learned = get<uint32_t>(r13);
            }
            if (in.respec && in.unlearn && get<uint8_t>(r + G::R_TYPE) != 0 && get<uint8_t>(r + G::R_UNL) &&
                d_can_unlearn(s, r13)) {
                put<uint8_t>(r + G::R_UNL, 0);
                put<uint8_t>(r + G::R_LVL, 0);
                f.unlearned = get<uint32_t>(r13);
            }
            // the tooltip (DrawTooltip: DrawNodeVisual(r13, state, 0), its lock copies active into selected)
            f.tip = get<uint32_t>(r13);
            f.tip_orphan = draw_node_visual(r13, s);
            if (in.lock) put<uint64_t>(s + G::SELECTED, get<uint64_t>(s + G::ACTIVE));
        }
        f.active = pick_id(get<uint64_t>(s + G::ACTIVE));
        f.hovered = pick_id(get<uint64_t>(s + G::HOVERED));
        f.selected = pick_id(get<uint64_t>(s + G::SELECTED));
        f.int3 = int3;
        log = nullptr;
        in.click = in.learn = in.unlearn = in.lock = false;
        in.focus = 0;
        return f;
    }
    // the node a block index names, as the game reads it: the id in that entry
    uint32_t pick_id(uint64_t idx) const {
        return idx == G::NONE || idx >= get<uint16_t>(page + G::NCOUNT) ? 0 : get<uint32_t>(entry(page, idx));
    }

    // the HUD badge (0xbf3957): Init + Update + BestNode on its own block
    uint16_t hud_badge() {
        put<uintptr_t>(hud + G::CANVAS, 0);
        d_init(hud, records);
        d_update(hud);
        const uintptr_t e = d_best_node(hud);
        return e ? get<uint16_t>(rec(e) + G::R_COST) : 0xffff;
    }
};

void Ops::init(uintptr_t s, uintptr_t r) { w->g_init(s, r); }
void Ops::update(uintptr_t s) { w->under_update(s); }
void Ops::root_walk(uintptr_t s, uintptr_t e, uint32_t skip, uint16_t depth) { w->g_root_walk(s, e, skip, depth); }
uint8_t Ops::can_unlearn(uintptr_t s, uintptr_t e) { return w->g_can_unlearn(s, e); }
void Ops::draw_nodes(uintptr_t s, void* off, uint8_t allow) { w->g_draw_nodes(s, off, allow); }
void Ops::draw_node(uintptr_t s, uintptr_t e, uint64_t i) {
    w->g_draw_node(s, e, i);
    if (std::exchange(clear_after_node, false)) w->pager->clear();
}
void Ops::draw_link(void* f, uintptr_t s, const uint16_t* p) {
    w->g_draw_link(f, s, p);
    if (std::exchange(clear_after_link, false)) w->pager->clear();
}
uintptr_t Ops::best_node(uintptr_t s) { return w->g_best_node(s); }
bool Ops::hover_input(bool* g, float* r) {
    *g = w->in.gamepad;
    *r = G::HOVER_RADIUS;
    return true;
}

// ---- frame comparison ----

struct Diff {
    int frames = 0, tip_moves = 0, shown = 0;
};

bool bits_eq(float a, float b) { return std::memcmp(&a, &b, sizeof a) == 0; }

void compare(const Frame& v, const Frame& k, const char* tag, int n, bool respec, Diff* d) {
    ++d->frames;
    const bool nodes = v.nodes == k.nodes, links = v.links == k.links;
    const bool picks = v.r13 == k.r13 && v.active == k.active && v.hovered == k.hovered && v.selected == k.selected &&
                       v.tip == k.tip;
    const bool events = v.timer == k.timer && v.sound == k.sound && bits_eq(v.off[0], k.off[0]) && bits_eq(v.off[1], k.off[1]);
    const bool rest = v.badge == k.badge && v.int3 == k.int3 && v.learned == k.learned && v.unlearned == k.unlearned;
    // on the frame the hover moves from one node to another, the game's tooltip makes its respec check of the old node
    // against the new one (through the block's active): the same with Kiln
    const bool tip = v.tip_orphan == k.tip_orphan;
    if (respec && v.r13 && v.active && v.r13 != v.active && v.tip_orphan) ++d->tip_moves;
    const bool ok = nodes && links && picks && events && rest && tip;
    check_impl(ok, tag, n);
    if (!ok && d->shown++ < 4) {
        std::printf("  %s frame %d: nodes %d links %d picks %d events %d rest %d tip %d\n", tag, n, nodes, links, picks,
                    events, rest, tip);
        std::printf("    game: r13 %u active %u hovered %u selected %u tip %u/%d timer %d sound %d off %g,%g badge %u drawn %zu\n",
                    v.r13, v.active, v.hovered, v.selected, v.tip, v.tip_orphan, v.timer, v.sound, v.off[0], v.off[1],
                    v.badge, v.nodes.size());
        std::printf("    kiln: r13 %u active %u hovered %u selected %u tip %u/%d timer %d sound %d off %g,%g badge %u drawn %zu\n",
                    k.r13, k.active, k.hovered, k.selected, k.tip, k.tip_orphan, k.timer, k.sound, k.off[0], k.off[1],
                    k.badge, k.nodes.size());
        for (size_t i = 0; i < std::min(v.nodes.size(), k.nodes.size()); ++i)
            if (!(v.nodes[i] == k.nodes[i])) {
                const Drawn &a = v.nodes[i], &b = k.nodes[i];
                std::printf("    node %zu: game w%u id%u h%u v%u o%d a%d s%g,%g / kiln w%u id%u h%u v%u o%d a%d s%g,%g\n", i,
                            a.widget, a.id, a.hovered, a.visible, a.orphan, a.anim, a.sx, a.sy, b.widget, b.id, b.hovered,
                            b.visible, b.orphan, b.anim, b.sx, b.sy);
                break;
            }
    }
}

// Every drawn node at the screen position the page's projection gives its record this frame.
bool drawn_where_projected(World& w, const Frame& f) {
    const float zoom = get<float>(w.canvas + G::C_ZOOM), sx = get<float>(w.canvas + G::C_SIZE),
                sy = get<float>(w.canvas + G::C_SIZE + 4);
    for (const Drawn& d : f.nodes) {
        const uintptr_t r = w.rec_of(d.id);
        const float px = get<float>(r + G::R_POS), py = get<float>(r + G::R_POS + 4);
        if (!(d.sx == (sx * zoom) * (px / sx) && d.sy == (py / sy) * (sy * zoom))) return false;
    }
    return !f.nodes.empty();
}

// A locked non-root node next to a root or a learned one (page index), from `from` on; -1 none.
int reachable_locked(World& w, size_t from = 0) {
    const auto o = w.order();
    for (size_t i = from; i < o.size(); ++i) {
        const uintptr_t r = w.rec_of(o[i]);
        if (get<uint8_t>(r + G::R_TYPE) == 0 || get<uint8_t>(r + G::R_UNL)) continue;
        for (auto [a, b] : w.tree.links) {
            const uint32_t other = a == o[i] ? b : b == o[i] ? a : 0;
            if (other && World::on(w.rec_of(other))) return static_cast<int>(i);
        }
    }
    return -1;
}

// The game's CanUnlearn over the whole tree, by brute force: more than one level, or (a root or learned and) every
// learned or root neighbour still reachable from the roots through learned nodes without it.
bool reference_can_unlearn(World& w, uint32_t id) {
    const uintptr_t r = w.rec_of(id);
    if (get<uint8_t>(r + G::R_MAXL) > 0 && get<uint8_t>(r + G::R_LVL) > 1) return true;
    std::map<uint32_t, std::vector<uint32_t>> adj;
    for (auto [a, b] : w.tree.links) {
        adj[a].push_back(b);
        adj[b].push_back(a);
    }
    std::set<uint32_t> seen;
    std::vector<uint32_t> stack;
    for (uint32_t n : w.order())
        if (get<uint8_t>(w.rec_of(n) + G::R_TYPE) == 0) stack.push_back(n);
    while (!stack.empty()) {
        const uint32_t n = stack.back();
        stack.pop_back();
        if (n == id || seen.count(n) || !World::on(w.rec_of(n))) continue;
        seen.insert(n);
        for (uint32_t m : adj[n]) stack.push_back(m);
    }
    bool ok = World::on(r);
    for (uint32_t nb : adj[id])
        if (World::on(w.rec_of(nb)) && !seen.count(nb)) ok = false;
    return ok;
}

// The learned non-root nodes the roots no longer reach through learned nodes without `id`.
int cut_size(World& w, uint32_t id) {
    std::map<uint32_t, std::vector<uint32_t>> adj;
    for (auto [a, b] : w.tree.links) {
        adj[a].push_back(b);
        adj[b].push_back(a);
    }
    std::set<uint32_t> seen;
    std::vector<uint32_t> stack;
    for (uint32_t n : w.order())
        if (get<uint8_t>(w.rec_of(n) + G::R_TYPE) == 0) stack.push_back(n);
    while (!stack.empty()) {
        const uint32_t n = stack.back();
        stack.pop_back();
        if (n == id || seen.count(n) || !World::on(w.rec_of(n))) continue;
        seen.insert(n);
        for (uint32_t m : adj[n]) stack.push_back(m);
    }
    int cut = 0;
    for (uint32_t n : w.order())
        cut += n != id && World::on(w.rec_of(n)) && get<uint8_t>(w.rec_of(n) + G::R_TYPE) != 0 && !seen.count(n);
    return cut;
}

// ---- 1. equivalence ----

void drive(World& v, World& k, const char* tag) {
    Diff d;
    int n = 0;
    auto both = [&](auto&& set) {
        set(v.in);
        set(k.in);
    };
    auto run = [&](int frames) {
        for (int i = 0; i < frames; ++i) {
            const bool respec = v.in.respec;
            const Frame fv = v.frame(), fk = k.frame();
            compare(fv, fk, tag, ++n, respec, &d);
        }
    };
    auto hud = [&] {
        const uint16_t a = v.hud_badge(), b = k.hud_badge();
        check_impl(a == b, tag, -n);
    };
    auto unselect = [&] {  // nothing may hover for a frame: the game's epilogue clears the selection
        both([&](Input& in) { in.allow = 0; });
        run(1);
        both([&](Input& in) { in.allow = 1; });
    };
    const auto o = v.order();
    const uint32_t N = static_cast<uint32_t>(o.size());
    run(3);
    hud();
    // the mouse over nodes in every direction, one frame each, then slower
    for (uint32_t i = 0; i < N; i += 1) {
        both([&](Input& in) { in.mouse = o[(i * 37) % N]; });
        run(1);
    }
    for (uint32_t i : {40u, 10u, 90u, 91u, 3u}) {
        both([&](Input& in) { in.mouse = o[i % N]; });
        run(3);
    }
    // click, move away, click a lower node while one is selected, lock
    both([&](Input& in) { in.mouse = o[90 % N], in.click = true; });
    run(2);
    both([&](Input& in) { in.mouse = o[5 % N]; });
    run(2);
    both([&](Input& in) { in.mouse = o[20 % N], in.click = true; });
    run(3);
    both([&](Input& in) { in.mouse = 0; });
    run(2);
    both([&](Input& in) { in.mouse = o[60 % N]; });
    run(3);
    both([&](Input& in) { in.lock = true; });
    run(2);
    both([&](Input& in) { in.mouse = 0; });
    run(3);
    unselect();
    // learn a reachable node and let its animation run out
    for (int round = 0; round < 3; ++round) {
        const int t = reachable_locked(v, static_cast<size_t>(round * 30));
        if (t < 0) break;
        both([&](Input& in) { in.mouse = o[static_cast<size_t>(t)]; });
        run(2);
        both([&](Input& in) { in.learn = true; });
        run(1);
        hud();
        run(36);
    }
    // a hidden page, hovering off
    both([&](Input& in) { in.hidden = true, in.mouse = o[70 % N]; });
    run(2);
    both([&](Input& in) { in.hidden = false; });
    run(2);
    both([&](Input& in) { in.allow = 0; });
    run(2);
    both([&](Input& in) { in.allow = 1; });
    run(2);
    // the gamepad: the view's centre near nodes, and far from all
    both([&](Input& in) { in.gamepad = true, in.mouse = 0, in.move = true; });
    for (uint32_t i : {30u, 31u, 100u, 7u, 0u}) {
        const uintptr_t r = v.rec_of(o[i % N]);
        both([&](Input& in) { in.cx = get<float>(r + G::R_POS) + 20.0f, in.cy = get<float>(r + G::R_POS + 4) - 15.0f; });
        run(2);
    }
    {
        const int t = reachable_locked(v);
        if (t >= 0) {
            const uintptr_t r = v.rec_of(o[static_cast<size_t>(t)]);
            both([&](Input& in) { in.cx = get<float>(r + G::R_POS), in.cy = get<float>(r + G::R_POS + 4); });
            run(2);
            both([&](Input& in) { in.learn = true; });
            run(2);
        }
    }
    both([&](Input& in) { in.cx = -5000.0f, in.cy = -5000.0f; });
    run(2);
    both([&](Input& in) { in.gamepad = false, in.move = false, in.cx = 700.0f, in.cy = 500.0f, in.move = true; });
    run(1);
    both([&](Input& in) { in.move = false; });
    unselect();
    // respec: hover learned nodes, unlearn, lock
    both([&](Input& in) { in.respec = true; });
    run(2);
    std::vector<uint32_t> learned;
    for (uint32_t id : o)
        if (get<uint8_t>(v.rec_of(id) + G::R_TYPE) != 0 && get<uint8_t>(v.rec_of(id) + G::R_UNL)) learned.push_back(id);
    for (size_t i = 0; i < learned.size(); i += std::max<size_t>(1, learned.size() / 12)) {
        both([&](Input& in) { in.mouse = learned[i]; });
        run(2);
        both([&](Input& in) { in.unlearn = true; });
        run(1);
    }
    // frames whose UI takes no input: no walk, the respec marks are the last walk's
    if (!learned.empty()) {
        both([&](Input& in) { in.mouse = learned[learned.size() / 2]; });
        run(3);
        both([&](Input& in) { in.inactive = true; });
        run(3);
        both([&](Input& in) { in.inactive = false; });
        run(1);
    }
    both([&](Input& in) { in.lock = true; });
    run(2);
    both([&](Input& in) { in.mouse = 0; });
    run(2);
    hud();
    both([&](Input& in) { in.respec = false; });
    // the page opens again, focused on a node
    v.page_new = k.page_new = true;
    both([&](Input& in) { in.focus = o[50 % N]; });
    run(3);
    hud();
    CHECK(v.int3 == false && k.int3 == false);
    std::printf("  %s: %d frames the same, %d of them with the tooltip's respec check on a hover move\n", tag, d.frames, d.tip_moves);
    if (std::strcmp(tag, "client caps") != 0) CHECK(d.tip_moves > 0);
}

void test_equivalence() {
    std::puts("== equivalence: the game's page alone vs Kiln serving a tree the game holds (caps lowered for Kiln)");
    Tree t = make_tree(150, 3, 60, 11);
    // one link the records list ten times, either way: the game draws each, lists the neighbour once and still fits
    for (int i = 0; i < 9; ++i)
        t.links.push_back(i % 2 ? t.links[0] : std::make_pair(t.links[0].second, t.links[0].first));
    struct Variant {
        const char* tag;
        std::function<void(PageLayout&)> lower;
    };
    const Variant variants[] = {
        {"node cap 100", [](PageLayout& l) { l.node_cap = 100; }},
        {"link cap 64", [](PageLayout& l) { l.link_cap = 64; }},
        {"root cap 1", [](PageLayout& l) { l.root_cap = 1; }},
        {"neighbour cap 2", [](PageLayout& l) { l.neighbor_cap = 2; }},
    };
    for (const Variant& var : variants) {
        PageLayout l = client_layout();
        var.lower(l);
        CHECK(l.ok());
        World v(t, nullptr), k(t, &l);
        drive(v, k, var.tag);
        if (!g_vanilla_only) {
            CHECK(k.pager->served() >= 1 && k.pager->sidecar(k.page) != nullptr);
            CHECK(k.faults.empty() && !k.pager->faulted());
        }
    }
    {  // the client's own caps: nothing to serve, every hook passes through
        PageLayout l = client_layout();
        World v(t, nullptr), k(t, &l);
        drive(v, k, "client caps");
        if (!g_vanilla_only) CHECK(k.pager->served() == 0 && k.faults.empty());
    }
}

// ---- 2. kiln#274 ----

Tree tree_264() {
    Tree t = make_tree(264, 6, 70, 274, 8, 1);
    // Put two mod nodes among the eight missing entries, including the one used for the learn check.
    for (uint32_t i = 0; i < 21; ++i) {
        Node& node = t.nodes[i < 19 ? i : (i == 19 ? 260 : 263)];
        for (auto& [a, b] : t.links) {
            if (a == node.id) a = 0x10001 + i;
            if (b == node.id) b = 0x10001 + i;
        }
        node.id = 0x10001 + i;
    }
    return t;
}

void test_274() {
    std::puts("== kiln#274: 264 nodes (21 Kiln + 243 game, both kinds past the page's 256)");
    const PageLayout l = client_layout();
    Tree t = tree_264();
    // the dropped nodes: [260] reachable and locked with the highest cost (the badge), [258] for the gamepad
    const uint32_t far = t.nodes[260].id, pad = t.nodes[258].id;
    t.nodes[260].type = 1;
    t.nodes[260].unlocked = 0;
    t.nodes[260].level = 0;
    t.nodes[260].cost = 99;
    t.nodes[200].type = 0;  // a root next to it
    t.links.emplace_back(t.nodes[200].id, far);
    // [263] hangs off [260] alone: unlearning [260] would cut it off (the respec check)
    const uint32_t leaf = t.nodes[263].id;
    t.links.erase(std::remove_if(t.links.begin(), t.links.end(), [&](auto& lk) { return lk.first == leaf || lk.second == leaf; }),
                  t.links.end());
    t.links.emplace_back(far, leaf);
    World v(t, nullptr), k(t, &l);
    const auto o = k.order();
    CHECK(o.size() == 264);
    std::set<uint32_t> dropped(o.begin() + 256, o.end());
    CHECK(std::count_if(dropped.begin(), dropped.end(), [](uint32_t id) { return id > 0x10000; }) == 2);
    for (World* w : {&v, &k}) w->in.view_half = 1e9f;

    const Frame fv = v.frame(), fk = k.frame();
    // the game alone: 256 nodes, none of the last 8, no link to them
    CHECK(fv.nodes.size() == 256);
    bool none_dropped = true;
    for (const Drawn& d : fv.nodes) none_dropped = none_dropped && !dropped.count(d.id);
    CHECK(none_dropped);
    // with Kiln: all 264, widgets 1..264 in page order, every link
    CHECK(fk.nodes.size() == 264);
    bool in_order = fk.nodes.size() == o.size();
    for (size_t i = 0; in_order && i < o.size(); ++i) in_order = fk.nodes[i].id == o[i] && fk.nodes[i].widget == i + 1;
    CHECK(in_order);
    size_t want_links = 0, to_dropped = 0;
    for (auto [a, b] : t.links) {
        ++want_links;
        to_dropped += dropped.count(a) || dropped.count(b);
    }
    CHECK(fk.links.size() == want_links);
    CHECK(fv.links.size() == want_links - to_dropped && to_dropped > 0);
    std::set<std::pair<uint32_t, uint32_t>> drawn_k(fk.links.begin(), fk.links.end());
    CHECK(drawn_k.size() == want_links);
    CHECK(fk.links == t.links);
    // the badge counts the dropped node (cost 99), on the page and in the HUD
    CHECK(fk.badge == 99 && fv.badge != 99);
    CHECK(k.hud_badge() == 99 && v.hud_badge() != 99);

    // hover, tooltip and learn on a dropped node
    // (a hover reaches the block's hovered in one frame, active in the next, r13 and the tooltip in the third)
    for (World* w : {&v, &k}) w->in.mouse = far;
    for (int i = 0; i < 2; ++i) {
        v.frame();
        k.frame();
    }
    const Frame hv = v.frame(), hk = k.frame();
    CHECK(hk.active == far && hk.r13 == far && hk.tip == far);
    CHECK(hv.active != far);
    for (World* w : {&v, &k}) w->in.learn = true;
    const Frame lk = k.frame();
    v.frame();
    CHECK(lk.learned == far && get<uint8_t>(k.rec_of(far) + G::R_UNL) == 1);
    CHECK(get<uint8_t>(v.rec_of(far) + G::R_UNL) == 0);
    const Frame ak = k.frame();
    bool anim = false;
    for (const Drawn& d : ak.nodes)
        if (d.id == far) anim = d.anim && d.hovered;
    CHECK(anim);
    for (int i = 0; i < 40; ++i) k.frame();
    const Frame ek = k.frame();
    for (const Drawn& d : ek.nodes)
        if (d.id == far) CHECK(!d.anim);
    // click selects a dropped node
    const uint32_t sel = o[262];
    if (get<uint8_t>(k.rec_of(sel) + G::R_TYPE) != 0) {
        k.in.mouse = sel;
        k.in.click = true;
        k.frame();
        k.in.mouse = 0;
        const Frame sk = k.frame();
        CHECK(sk.selected == sel && sk.active == sel);
    }
    // the gamepad takes a dropped node
    k.in.mouse = 0;
    k.in.gamepad = true;
    k.in.move = true;
    k.in.cx = get<float>(k.rec_of(pad) + G::R_POS) + 10.0f;
    k.in.cy = get<float>(k.rec_of(pad) + G::R_POS + 4);
    k.frame();
    const Frame gk = k.frame();
    if (get<uint8_t>(k.rec_of(pad) + G::R_TYPE) != 0) CHECK(gk.active == pad && gk.sound == false);
    k.in.gamepad = false;
    k.in.move = false;
    k.in.allow = 0;  // nothing hovers for a frame: the game's epilogue clears the selection
    k.frame();
    k.in.allow = 1;

    // SkillTreeCanvas.Nodes: all 264 in page order
    std::vector<KilnSkillsCanvasNode> nodes;
    CHECK(k.pager && k.pager->snapshot(k.page, &nodes) && nodes.size() == 264);
    bool same = nodes.size() == o.size();
    for (size_t i = 0; same && i < nodes.size(); ++i)
        same = nodes[i].id == o[i] && nodes[i].x == get<float>(k.rec_of(o[i]) + G::R_POS);
    CHECK(same);
    CHECK(k.pager && !k.pager->snapshot(k.arena.alloc(G::STATE_SIZE), &nodes));

    // respec with every node learned: no int3, and every respec mark and unlearn answer as the whole tree says
    for (uint32_t id : o) {
        put<uint8_t>(k.rec_of(id) + G::R_UNL, 1);
        put<uint8_t>(k.rec_of(id) + G::R_LVL, 1);
        put<uint8_t>(v.rec_of(id) + G::R_UNL, 1);
        put<uint8_t>(v.rec_of(id) + G::R_LVL, 1);
    }
    for (World* w : {&v, &k}) w->in.respec = true;
    // picks: the dropped node others hang off, a dropped leaf, and the first nodes of the page others hang off
    std::vector<uint32_t> picks = {far, o[263], o[257]};
    for (size_t i = 0, cuts = 0; i < 256 && cuts < 3; ++i)
        if (get<uint8_t>(k.rec_of(o[i]) + G::R_TYPE) != 0 && cut_size(k, o[i]) > 0) {
            picks.push_back(o[i]);
            ++cuts;
        }
    CHECK(cut_size(k, far) >= 1 && picks.size() >= 4);
    int marks = 0, marks_ok = 0, answers = 0, answers_ok = 0;
    for (uint32_t pick : picks) {
        if (get<uint8_t>(k.rec_of(pick) + G::R_TYPE) == 0) continue;
        k.in.mouse = pick;
        k.frame();
        k.frame();
        const Frame rk = k.frame();
        CHECK(rk.active == pick && rk.r13 == pick && !rk.int3);
        const bool can = reference_can_unlearn(k, pick);
        int here = 0, here_ok = 0;
        for (const Drawn& d : rk.nodes) {
            if (d.orphan == 0) continue;
            ++here;
            here_ok += d.orphan == (can ? 2 : 1);
        }
        CHECK(here == cut_size(k, pick));
        marks += here;
        marks_ok += here_ok;
        if (here != here_ok) std::printf("  respec %u: %d marks, %d as the whole tree says (can %d)\n", pick, here, here_ok, can);
        ++answers;
        answers_ok += (rk.tip_orphan == 0);  // the tooltip's own node is skipped by pointer, as in the game
        // unlearn answers as the whole tree says
        k.in.unlearn = true;
        const Frame uk = k.frame();
        CHECK((uk.unlearned == pick) == can);
        if (uk.unlearned == pick) {
            put<uint8_t>(k.rec_of(pick) + G::R_UNL, 1);
            put<uint8_t>(k.rec_of(pick) + G::R_LVL, 1);
        }
    }
    std::printf("  respec: %d marks over %d picks\n", marks, answers);
    CHECK(marks > 0 && marks == marks_ok);
    CHECK(answers > 0 && answers == answers_ok);
    // the game alone with 256 learned nodes walks them all without its int3 (it cannot hold more)
    v.in.mouse = o[100];
    v.frame();
    CHECK(!v.frame().int3);
    if (k.pager) CHECK(k.faults.empty() && k.pager->served() >= 1);
}

// ---- 3. records that change, faults, drops ----

void test_changes() {
    std::puts("== records that change under an open page, a tree that grows, idle and world drops, faults");
    if (g_vanilla_only) return;
    const PageLayout l = client_layout();
    {  // Before world notifications are available the hooks pass through, even on an overflow tree.
        World k(tree_264(), &l, false);
        k.in.view_half = 1e9f;
        CHECK(k.frame().nodes.size() == 256 && k.pager->served() == 0);
        k.pager->enable();
        CHECK(k.frame().nodes.size() == 264 && k.pager->served() == 1);
    }
    for (bool cleared : {false, true}) {  // A world can drop its records before opening a different, smaller tree.
        World k(tree_264(), &l);
        k.in.view_half = 1e9f;
        k.frame();
        const auto ids = k.order();
        if (cleared) k.pager->clear();
        put<uintptr_t>(k.page + G::UIREC, 0);
        k.d_update(k.page);
        CHECK(!get<uint16_t>(k.page + G::NCOUNT) && !get<uint16_t>(k.page + G::LCOUNT));
        for (size_t i = 200; i < ids.size(); ++i) k.remove_node(ids[i]);
        put<uintptr_t>(k.page + G::UIREC, k.records);
        CHECK(k.frame().nodes.size() == 200 && !k.pager->faulted());
    }
    {  // The HUD initializes its own block repeatedly, even with exactly the same tree.
        World k(tree_264(), &l);
        const auto badge = k.hud_badge();
        const auto prior = k.pager->sidecar(k.hud);
        CHECK(prior && k.hud_badge() == badge && prior == k.pager->sidecar(k.hud));
        put<uint32_t>(k.rec_of(k.order().back()), 0x20000);
        k.hud_badge();
        CHECK(prior != k.pager->sidecar(k.hud));
    }
    // A world or idle drop must reconsider all four caps, including a ninth neighbour or a 33rd root.
    for (bool many_roots : {false, true}) {
        Tree t = make_tree(100, many_roots ? 33 : 1, 0, 53);
        if (!many_roots) {
            t.links.clear();
            for (size_t i = 1; i <= 9; ++i) t.links.emplace_back(t.nodes.front().id, t.nodes[i].id);
        }
        World k(t, &l);
        k.frame();
        CHECK(k.pager->served() == 1);
        k.pager->clear();
        k.frame();
        CHECK(k.pager->served() == 1 && !k.pager->faulted());
    }
    {  // An in-place edit can leave every pointer and count unchanged.
        Tree t = tree_264();
        World k(t, &l);
        k.in.view_half = 1e9f;
        k.frame();
        const auto before = k.order();
        const uint32_t old = before.back(), replacement = 0x20000;
        put<uint32_t>(k.rec_of(old), replacement);
        put<uint32_t>(k.links + G::L_FROM, before.front());
        put<uint32_t>(k.links + G::L_TO, replacement);
        const Frame f = k.frame();
        CHECK(f.nodes.back().id == replacement);
        CHECK(f.links.front() == std::make_pair(before.front(), replacement));
        // A link alone changes in place, with the nodes unchanged.
        put<uint32_t>(k.links + G::L_FROM, before[1]);
        CHECK(k.frame().links.front() == std::make_pair(before[1], replacement));
    }
    {  // An inline tree grows a 33rd root without allocating or changing its node count.
        Tree t = make_tree(100, 32, 0, 53);
        World k(t, &l);
        k.frame();
        CHECK(k.pager->served() == 0);
        put<uint8_t>(k.rec_at(t.nodes.back().slot) + G::R_TYPE, 0);
        k.frame();
        CHECK(k.pager->served() == 1 && !k.pager->faulted());
    }
    {  // rebuild by id, then back to the game's own page when it fits
        Tree t = tree_264();
        World k(t, &l);
        k.in.view_half = 1e9f;
        const auto o = k.order();
        const uint32_t x = o[230];
        k.in.mouse = x;
        k.frame();
        k.frame();
        CHECK(k.frame().active == x);
        // one more node in a free slot, linked to x
        Node extra;
        extra.id = 0x20000;
        extra.slot = t.nodes.back().slot + 5;
        extra.x = 50;
        extra.y = 50;
        k.write_node(extra);
        k.tree.nodes.push_back(extra);
        k.add_link(x, extra.id);
        k.tree.links.emplace_back(x, extra.id);
        const Frame r1 = k.frame();
        CHECK(r1.nodes.size() == 265 && r1.active == x && r1.r13 == x);
        CHECK(std::count(r1.links.begin(), r1.links.end(), std::make_pair(x, extra.id)) == 1);
        // shrink to 200: the game's own page, still on x
        for (size_t i = 200; i < o.size(); ++i)
            if (o[i] != x) k.remove_node(o[i]);
        k.remove_node(extra.id);
        const Frame r2 = k.frame();
        CHECK(r2.nodes.size() == 201 && k.pager->served() == 0);
        CHECK(drawn_where_projected(k, r2));  // the game's Init refilled the block in Update: projected all the same
        CHECK(r2.active == x || r2.hovered == x);
        CHECK(k.frame().active == x);
        CHECK(k.faults.empty());
    }
    {  // a tree that fits at Init and grows past the caps while the page is open
        Tree t = tree_264();
        World k(t, &l);
        k.in.view_half = 1e9f;
        const auto all = k.order();
        for (size_t i = 200; i < all.size(); ++i) k.remove_node(all[i]);
        const uint32_t x = all[150];
        k.in.mouse = x;
        k.frame();
        const Frame g0 = k.frame();
        CHECK(g0.nodes.size() == 200 && g0.active == x && k.pager->served() == 0);
        for (size_t i = 200; i < all.size(); ++i)
            for (const Node& nd : t.nodes)
                if (nd.id == all[i]) k.write_node(nd);
        const Frame g1 = k.frame();
        CHECK(g1.nodes.size() == 264 && g1.active == x && k.pager->served() == 1);
    }
    // The map can grow into another allocation between Init and Update. Keep the old storage readable
    // for the game's earlier projection, but never show it to the Update chain or use it as a foreign tree.
    for (size_t n : {220u, 264u}) {
        const Tree t = tree_264();
        World k(t, &l);
        k.in.view_half = 1e9f;
        for (size_t i = 200; i < t.nodes.size(); ++i) k.remove_node(t.nodes[i].id);
        k.in.mouse = t.nodes[150].id;
        k.frame();
        CHECK(k.frame().active == k.in.mouse);
        k.values = k.arena.alloc(G::R_SIZE * t.map_cap);
        put<uintptr_t>(k.records + G::M_VALS, k.values);
        for (size_t i = 0; i < n; ++i) k.write_node(t.nodes[i]);
        k.hud_badge();  // the HUD sees the new map before the open page
        bool stale = false;
        k.hook_under = [&](uintptr_t s) {
            for (uint16_t i = 0; i < get<uint16_t>(s + G::NCOUNT); ++i)
                stale |= World::rec(World::entry(s, i)) < k.values;
        };
        const Frame f = k.frame();
        CHECK(!stale && f.nodes.size() == n && f.r13 == k.in.mouse && drawn_where_projected(k, f));
        CHECK(k.frame().nodes.size() == n && !k.pager->faulted());
    }
    {  // Even on the first update, the icon list must come from the current allocation.
        World k(tree_264(), &l);
        k.d_init(k.page, k.records);
        k.mem.bad_read = k.values + k.tree.nodes.front().slot * G::R_SIZE + G::R_TYPE;
        k.values = k.arena.alloc(G::R_SIZE * k.tree.map_cap);
        put<uintptr_t>(k.records + G::M_VALS, k.values);
        for (const auto& nd : k.tree.nodes) k.write_node(nd);
        k.hook_under = [&](uintptr_t s) {
            CHECK(World::rec(World::entry(s, 0)) >= k.values && !get<uint16_t>(s + G::LCOUNT));
        };
        k.d_update(k.page);
        CHECK(k.pager->served() == 1 && !k.pager->faulted());
    }
    {  // An empty slot is never evidence that a DLL owns the tree.
        World k(tree_264(), &l);
        k.d_init(k.page, k.records);
        put<uintptr_t>(World::entry(k.page, 255) + G::E_REC, 0);
        k.hook_under = [&](uintptr_t s) {
            CHECK(!get<uint16_t>(s + G::LCOUNT));
            put<uint16_t>(s + G::LCOUNT, 0);  // keep the emulated game from dereferencing null on failure
        };
        k.d_update(k.page);
        CHECK(k.pager->served() == 1 && !k.pager->faulted());
    }
    {  // A shrink returns the page to the game. The chain sees the rebuilt block once, with its links.
        World k(tree_264(), &l);
        k.frame();
        for (size_t i = 256; i < k.tree.nodes.size(); ++i) k.remove_node(k.tree.nodes[i].id);
        std::vector<uint16_t> seen;
        k.hook_under = [&](uintptr_t s) { seen.push_back(get<uint16_t>(s + G::LCOUNT)); };
        k.in.respec = true;
        const Frame f = k.frame();
        CHECK(f.nodes.size() == 256 && !f.int3 && seen.size() == 1 && seen.front() == get<uint16_t>(k.page + G::LCOUNT));
    }
    for (uint32_t n : {4096u, 4097u}) {
        Tree t = make_tree(n, 3, 0, 274);
        World k(t, &l);
        k.in.view_half = 1e9f;
        const uint32_t last = t.nodes[4095].id;
        k.in.mouse = last;
        CHECK(k.frame().nodes.size() == 4096);
        k.frame();
        CHECK(k.frame().active == last && !k.pager->faulted());
        std::vector<KilnSkillsCanvasNode> nodes;
        CHECK(k.pager->snapshot(k.page, &nodes) && nodes.size() == 4096 && nodes.back().id == last);
    }
    {  // more links than Kiln keeps: the first kMaxPageLinks are served (as the first kMaxPageNodes nodes), no fault
        Tree t = make_tree(300, 3, 40, 21);
        const auto base_links = t.links;
        while (t.links.size() < kMaxPageLinks + 10) t.links.push_back(base_links[t.links.size() % base_links.size()]);
        World k(t, &l);
        k.in.view_half = 1e9f;
        k.frame();
        const Frame f = k.frame();
        CHECK(!k.pager->faulted() && k.faults.empty() && k.pager->served() == 1);
        CHECK(f.nodes.size() == 300 && f.links.size() == kMaxPageLinks);
    }
    {  // an idle sidecar is dropped when a new block comes; the page comes back through the game's Init
        Tree t = tree_264();
        World k(t, &l);
        k.in.view_half = 1e9f;
        k.frame();
        for (uint64_t i = 0; i < kIdleUpdates + 8; ++i) k.d_update(k.hud);
        k.hud_badge();
        CHECK(k.pager->sidecar(k.page) == nullptr);
        CHECK(k.frame().nodes.size() == 264 && k.pager->sidecar(k.page) != nullptr);
        // a world that ends drops every sidecar; the open page rebuilds
        k.pager->clear();
        CHECK(k.pager->served() == 0);
        CHECK(k.frame().nodes.size() == 264 && k.pager->served() >= 1 && k.faults.empty());
        // the canvas snapshot follows the records: a changed map is not reported until the page reads it again
        std::vector<KilnSkillsCanvasNode> nodes;
        CHECK(k.pager->snapshot(k.page, &nodes) && nodes.size() == 264);
        k.remove_node(k.order()[10]);
        bool pending = false;
        CHECK(!k.pager->snapshot(k.page, &nodes, &pending) && pending);
        k.frame();
        CHECK(k.pager->snapshot(k.page, &nodes, &pending) && !pending && nodes.size() == 263);
        k.pager->clear();
        CHECK(!k.pager->snapshot(k.page, &nodes, &pending) && pending);
        CHECK(!k.pager->snapshot(k.arena.alloc(G::STATE_SIZE), &nodes, &pending) && !pending);
    }
    {  // Deliver a world event between looking up a page and publishing its snapshot or replacement.
        World k(tree_264(), &l);
        k.in.view_half = 1e9f;
        k.frame();
        std::vector<KilnSkillsCanvasNode> nodes;
        bool pending = false;
        k.mem.clear_on_read = k.pager.get();
        CHECK(!k.pager->snapshot(k.page, &nodes, &pending) && pending);
        CHECK(k.frame().nodes.size() == 264);
        k.mem.clear_on_read = k.pager.get();
        k.d_init(k.hud, k.records);
        CHECK(k.pager->served() == 0);
        CHECK(k.frame().nodes.size() == 264 && !k.pager->faulted());
    }
    {  // A clear while re-reading an unchanged graph must not leave last world's proxies in the page.
        World k(tree_264(), &l);
        k.frame();
        k.mem.clear_at = k.bits;
        k.mem.clear_on_read = k.pager.get();
        k.d_update(k.page);
        CHECK(k.pager->served() == 0 && !k.pager->faulted());
        CHECK(!get<uint16_t>(k.page + G::NCOUNT) && !get<uint16_t>(k.page + G::LCOUNT));
        // The next update needs an Init. A second change during that lookup invalidates its records too.
        k.mem.clear_at = k.page + G::UIREC;
        k.mem.clear_on_read = k.pager.get();
        k.d_update(k.page);
        CHECK(k.pager->served() == 0 && !get<uint16_t>(k.page + G::NCOUNT));
        k.in.view_half = 1e9f;
        CHECK(k.frame().nodes.size() == 264 && !k.pager->faulted());
    }
    {  // A client reset between Update and DrawNodes must not give the game's loop the proxy slots.
        World k(tree_264(), &l);
        k.in.view_half = 1e9f;
        k.frame();
        k.d_update(k.page);
        k.pager->clear();
        Frame f;
        k.log = &f;
        k.d_draw_nodes(k.page, f.off, 1);
        k.log = nullptr;
        CHECK(f.nodes.empty() && !get<uint16_t>(k.page + G::NCOUNT));
        CHECK(k.frame().nodes.size() == 264 && !k.pager->faulted());
    }
    for (bool nodes : {true, false}) {
        World k(tree_264(), &l);
        k.in.view_half = 1e9f;
        const auto full = k.frame();
        k.ops.clear_after_node = nodes;
        k.ops.clear_after_link = !nodes;
        const auto f = k.frame();
        CHECK(nodes ? (f.nodes.size() == 1 && f.links.empty()) : f.links.size() == 1);
        CHECK(!get<uint16_t>(k.page + G::NCOUNT) && !get<uint16_t>(k.page + G::LCOUNT));
        const auto fresh = k.frame();
        CHECK(!k.pager->faulted() && fresh.nodes.size() == 264 && fresh.links == full.links);
    }
    // faults: a read that fails in Update, a write that fails while the nodes draw; back to the game's 256-node page
    for (int which = 0; which < 3; ++which) {
        Tree t = tree_264();
        World k(t, &l);
        World v(t, nullptr);
        for (World* w : {&k, &v}) w->in.view_half = 1e9f, w->in.respec = which == 1;
        if (which == 1) k.in.mouse = k.order()[263];
        k.frame();
        v.frame();
        if (which == 0) k.mem.bad_read = k.bits;                         // the records' bitset
        if (which == 1) k.mem.bad_write = k.page + G::VCOUNT;            // the respec list while nodes draw
        if (which == 2) k.mem.bad_read = k.rec_of(k.order()[263]) + G::R_POS;  // a record's position in Update
        const Frame f1 = k.frame(), g1 = v.frame();
        CHECK(k.pager->faulted() && k.faults.size() == 1 && !k.pager->serving() && k.pager->served() == 0);
        // The rest of this very frame must not see a sidecar index in the game's 256-slot page.
        if (which == 1) {
            for (auto offset : {G::HOVERED, G::SELECTED, G::ACTIVE, G::NEAREST}) {
                const auto pick = get<uint64_t>(k.page + offset);
                CHECK(pick == G::NONE || pick < 256);
            }
        }
        // a fault in Update hands the block to the game's Init in the same frame: the game's page, drawn where it is
        if (which != 1) CHECK(f1.nodes.size() == 256 && f1.nodes == g1.nodes && drawn_where_projected(k, f1));
        k.mem.bad_read = k.mem.bad_write = 0;
        const Frame f2 = k.frame(), g2 = v.frame();
        CHECK(f2.nodes.size() == 256 && f2.nodes == g2.nodes && f2.links == g2.links && drawn_where_projected(k, f2));
        std::vector<KilnSkillsCanvasNode> nodes;
        CHECK(!k.pager->snapshot(k.page, &nodes));
    }
}

void test_bridge_policy() {
    if (g_vanilla_only) return;
    std::puts("== kiln#323: client SKILLS page bridge policy (inline and sidecar)");
    const PageLayout l = client_layout();

    // Build either an inline tree (<= 256 nodes) or a sidecar tree (> 256 nodes) containing:
    //   Root -> Guardian -> EvasionAttack (native)
    //   Root -> sb_start -> spellblade (shadow) -> EvasionAttack
    auto make_bridge_tree = [](bool sidecar_size) {
        Tree t;
        t.map_cap = sidecar_size ? 512 : 64;
        const uint32_t kRoot = 0x100u, kGuardian = 0x101u, kEvasion = 0x102u;
        const uint32_t kSbStart = 0x201u, kSpellblade = 0x202u;
        auto add = [&](uint32_t id, uint32_t slot, uint8_t type, uint16_t cost, bool unlocked, float x, float y) {
            Node nd;
            nd.id = id;
            nd.slot = slot;
            nd.type = type;
            nd.cost = cost;
            nd.unlocked = unlocked ? 1 : 0;
            nd.level = unlocked ? 1 : 0;
            nd.x = x;
            nd.y = y;
            t.nodes.push_back(nd);
        };
        add(kRoot, 0, 0, 0, false, 100.0f, 100.0f);
        add(kGuardian, 1, 1, 2, false, 200.0f, 100.0f);
        add(kEvasion, 2, 1, 4, false, 300.0f, 100.0f);
        add(kSbStart, 3, 1, 1, false, 100.0f, 250.0f);
        add(kSpellblade, 4, 1, 2, false, 250.0f, 250.0f);
        t.links = {{kRoot, kGuardian}, {kGuardian, kEvasion}, {kRoot, kSbStart}, {kSbStart, kSpellblade},
                   {kSpellblade, kEvasion}};
        if (sidecar_size) {
            for (uint32_t i = 5; i < 264; ++i) {
                add(0x300u + i, i, 1, 1, false, 600.0f + static_cast<float>(i % 20) * 30.0f,
                    100.0f + static_cast<float>(i / 20) * 30.0f);
                t.links.emplace_back(i == 5 ? kGuardian : 0x300u + i - 1, 0x300u + i);
            }
        }
        return t;
    };

    constexpr uint32_t kGuardian = 0x101u, kEvasion = 0x102u, kSbStart = 0x201u, kSpellblade = 0x202u;
    auto is_shadow = [](uint32_t id) { return id == kSbStart || id == kSpellblade; };

    for (bool sidecar_size : {false, true}) {
        bool blocked = false;
        BridgePolicy policy{[&blocked]() { return blocked; }, is_shadow};
        Tree t = make_bridge_tree(sidecar_size);
        World k(t, &l, true, policy);
        k.in.view_half = 1e9f;

        auto set_unlocked = [&](uint32_t id, bool on) {
            const uintptr_t r = k.rec_of(id);
            put<uint8_t>(r + G::R_UNL, on ? 1 : 0);
            put<uint8_t>(r + G::R_LVL, on ? 1 : 0);
        };
        auto hover = [&](uint32_t id) {
            k.in.mouse = id;
            k.frame();
            k.frame();
        };

        // Case 1: Bridges enabled (!blocked) -> learning sb_start + spellblade makes EvasionAttack learnable!
        blocked = false;
        set_unlocked(kSbStart, true);
        set_unlocked(kSpellblade, true);
        hover(kEvasion);
        CHECK(k.pager->served() == (sidecar_size ? 1u : 0u));
        k.in.learn = true;
        CHECK(k.frame().learned == kEvasion);

        // Respec with bridges enabled (!blocked): spellblade cannot be unlearned while EvasionAttack has no Guardian
        // path; once Guardian is learned, Guardian can be unlearned via spellblade, and spellblade can be unlearned
        // once Guardian provides an alternate native path (both inline <= 256 and sidecar > 256).
        k.in.respec = true;
        hover(kSpellblade);
        k.in.unlearn = true;
        CHECK(k.frame().unlearned == 0);  // EvasionAttack hangs solely on spellblade!
        set_unlocked(kGuardian, true);
        hover(kGuardian);
        k.in.unlearn = true;
        CHECK(k.frame().unlearned == kGuardian);  // EvasionAttack stays anchored via spellblade!
        set_unlocked(kGuardian, true);
        hover(kSpellblade);
        k.in.unlearn = true;
        CHECK(k.frame().unlearned == kSpellblade);  // Guardian provides alternate native path!
        k.in.respec = false;

        // Case 2: Fallback (TreeConnected unavailable -> blocked == true):
        // With only sb_start + spellblade learned, EvasionAttack is NOT learnable (no broken Unlock button!).
        blocked = true;
        set_unlocked(kGuardian, false);
        set_unlocked(kEvasion, false);
        set_unlocked(kSbStart, true);
        set_unlocked(kSpellblade, true);
        hover(kEvasion);
        k.in.learn = true;
        CHECK(k.frame().learned == 0);  // shadow -> native blocked on BOTH inline and sidecar!

        // A native node adjacent to BOTH a learned vanilla node (Guardian) AND a learned shadow node (spellblade)
        // MUST remain learnable when blocked == true (filter_inline_reachable / update_sidecar must never hide it!).
        set_unlocked(kGuardian, true);
        hover(kEvasion);
        k.in.learn = true;
        CHECK(k.frame().learned == kEvasion);

        // Native -> shadow (#286) STILL works when blocked == true!
        set_unlocked(kSbStart, false);
        set_unlocked(kSpellblade, false);
        set_unlocked(kGuardian, true);
        set_unlocked(kEvasion, true);
        hover(kSpellblade);
        k.in.learn = true;
        CHECK(k.frame().learned == kSpellblade);

        // Respec with blocked == true (BOTH inline <= 256 and sidecar > 256): neither root_walk_inline nor
        // root_walk_sidecar walks shadow -> native, so Guardian cannot be unlearned even if sb_start + spellblade are unlocked.
        set_unlocked(kSbStart, true);
        set_unlocked(kSpellblade, true);
        k.in.respec = true;
        hover(kGuardian);
        k.in.unlearn = true;
        CHECK(k.frame().unlearned == 0);
        k.in.respec = false;
        CHECK(!k.pager->faulted() && k.faults.empty());
    }

    // Reversed {shadow, root} link order (LinkDef {"from": "shadow", "to": "root"}) stays reachable and unlearnable
    // under both blocked == false and blocked == true, on inline and sidecar trees.
    for (bool sidecar_size : {false, true}) {
        bool blocked = true;
        BridgePolicy policy{[&blocked]() { return blocked; }, is_shadow};
        Tree t = make_bridge_tree(sidecar_size);
        for (auto& lk : t.links)
            if (lk.first == 0x100u && lk.second == kSbStart) std::swap(lk.first, lk.second);
        World k(t, &l, true, policy);
        k.in.view_half = 1e9f;
        k.in.mouse = kSbStart;
        k.frame();
        k.frame();
        k.in.learn = true;
        CHECK(k.frame().learned == kSbStart);  // root -> shadow still works when stored as {shadow, root}
        CHECK(!k.pager->faulted() && k.faults.empty());
    }

    // Concurrent world clear() during inline filter_inline_reachable / root_walk_inline defers cleanly without faulting Pager.
    {
        bool blocked = true;
        BridgePolicy policy{[&blocked]() { return blocked; }, is_shadow};
        Tree t = make_bridge_tree(/*sidecar_size=*/false);
        World k(t, &l, true, policy);
        k.in.view_half = 1e9f;
        put<uint8_t>(k.rec_of(kGuardian) + G::R_UNL, 1);
        put<uint8_t>(k.rec_of(kGuardian) + G::R_LVL, 1);
        k.frame();  // prime inline page

        // 1. Interrupted during filter_inline_reachable
        k.mem.clear_at = k.rec_of(kGuardian) + G::R_UNL;
        k.mem.clear_on_read = k.pager.get();
        k.mem.bad_read = k.rec_of(kGuardian) + G::R_UNL;
        k.d_update(k.page);
        CHECK(!k.pager->faulted() && k.faults.empty());
        k.mem.bad_read = 0;
        k.mem.clear_at = 0;
        k.frame();  // recovers cleanly

        // 2. Interrupted during root_walk_inline
        k.in.respec = true;
        k.frame();
        k.mem.clear_at = k.rec_of(kGuardian) + G::R_UNL;
        k.mem.clear_on_read = k.pager.get();
        k.mem.bad_read = k.rec_of(kGuardian) + G::R_UNL;
        k.d_root_walk(k.page, get<uintptr_t>(k.page + G::ROOTS), 0, 0);
        CHECK(!k.pager->faulted() && k.faults.empty());
        k.mem.bad_read = 0;
        k.mem.clear_at = 0;
        k.in.respec = false;
        k.frame();
        CHECK(!k.pager->faulted() && k.faults.empty());
    }

    // Fault inside filter_inline_reachable cleanly faults Pager and falls back to ops_.update on the same frame.
    {
        bool blocked = true;
        BridgePolicy policy{[&blocked]() { return blocked; }, is_shadow};
        Tree t = make_bridge_tree(/*sidecar_size=*/false);
        World k(t, &l, true, policy);
        k.in.view_half = 1e9f;
        put<uint8_t>(k.rec_of(kGuardian) + G::R_UNL, 1);
        put<uint8_t>(k.rec_of(kGuardian) + G::R_LVL, 1);
        k.frame();  // prime inline page
        k.mem.bad_write = k.page + G::ENT + G::E_REACH;
        k.frame();
        CHECK(k.pager->faulted() && k.faults.size() == 1);
        k.mem.bad_write = 0;
        k.in.mouse = kEvasion;
        k.frame();
        k.frame();
        k.in.learn = true;
        CHECK(k.frame().learned == kEvasion);
    }
}

// ---- 4. another DLL's tree in the page ----

// A client addon's behaviour on the page (public source, mod/client/src/skilltree.rs frame_hook, 0.9.0):
// its hook on skills/TreePageUpdate. While a mod's tab is open it puts that tree's lists into the block, with nodes in
// its own memory; when the tab closes it rebuilds the game's lists with the page's builder; it learns the looks of the
// game's nodes (the icons its mods' trees borrow) from what the block lists, until it has seen a skill, and again each
// time it puts a tree in.
struct Addon {
    World& w;
    static constexpr uint32_t kNodes = 7;
    uintptr_t nodes = 0;  // its runtime nodes
    const std::pair<uint16_t, uint16_t> links[6] = {{0, 1}, {1, 2}, {2, 3}, {0, 4}, {4, 5}, {5, 6}};
    bool tab = false, catalog = false;
    uintptr_t installed = 0;
    std::set<uint32_t> looks;
    int calls = 0;

    static uint32_t id(uint32_t i) { return 0x7a000001u + i * 0x1010u; }

    explicit Addon(World& world) : w(world) {
        nodes = w.arena.alloc(G::R_SIZE * kNodes);
        for (uint32_t i = 0; i < kNodes; ++i) {
            const uintptr_t r = nodes + i * G::R_SIZE;
            put<uint32_t>(r, id(i));
            put<uint8_t>(r + G::R_TYPE, i ? 1 : 0);
            put<float>(r + G::R_POS, 300.0f + 110.0f * static_cast<float>(i));
            put<float>(r + G::R_POS + 4, 400.0f + (i > 3 ? 130.0f : 0.0f));
            put<uint16_t>(r + G::R_COST, static_cast<uint16_t>(i));
            put<uint8_t>(r + G::R_MAXL, 1);
            put<uint8_t>(r + G::R_UNL, i == 1 ? 1 : 0);
            put<uint8_t>(r + G::R_LVL, i == 1 ? 1 : 0);
        }
    }
    bool ours(uintptr_t s) const {
        const uintptr_t r = get<uintptr_t>(World::entry(s, 0) + G::E_REC);
        return get<uint16_t>(s + G::NCOUNT) && r >= nodes && r < nodes + G::R_SIZE * kNodes;
    }
    void learn(uintptr_t s) {
        for (uint16_t i = 0; i < std::min<uint16_t>(get<uint16_t>(s + G::NCOUNT), G::NODE_CAP); ++i) {
            const uintptr_t r = get<uintptr_t>(World::entry(s, i) + G::E_REC);
            if (!r) continue;
            looks.insert(get<uint32_t>(r));
            catalog = catalog || get<uint8_t>(r + G::R_TYPE) == 2;
        }
    }
    void put_lists(uintptr_t s) {
        std::memset(reinterpret_cast<void*>(s + G::ENT), 0, G::NODE_CAP * G::ESZ);
        uint8_t starts = 0;
        for (uint32_t i = 0; i < kNodes; ++i) {
            const uintptr_t e = World::entry(s, i), r = nodes + i * G::R_SIZE;
            put<uint32_t>(e, id(i));
            put<float>(e + G::E_DIST, FLT_MAX);
            put<uint16_t>(e + G::E_REACH, 0xff00);
            put<uintptr_t>(e + G::E_REC, r);
            if (!get<uint8_t>(r + G::R_TYPE)) put<uintptr_t>(s + G::ROOTS + 8 * starts++, e);
        }
        put<uint16_t>(s + G::NCOUNT, kNodes);
        put<uint8_t>(s + G::RCOUNT, starts);
        uint16_t n = 0;
        for (auto [a, b] : links) {
            put<uint16_t>(s + G::LINKS + 4 * n, a);
            put<uint16_t>(s + G::LINKS + 4 * n + 2, b);
            ++n;
            for (auto [from, to] : {std::make_pair(a, b), std::make_pair(b, a)}) {
                const uintptr_t e = World::entry(s, from);
                const uint8_t c = get<uint8_t>(e + G::E_NBC);
                put<uint16_t>(e + G::E_NB + 2 * c, to);
                put<uint8_t>(e + G::E_NBC, static_cast<uint8_t>(c + 1));
            }
        }
        put<uint16_t>(s + G::LCOUNT, n);
        for (auto at_ : {G::HOVERED, G::ACTIVE, G::SELECTED}) put<uint64_t>(s + at_, G::NONE);
        put<uint16_t>(s + G::VCOUNT, 0);
    }
    void frame(uintptr_t s) {
        ++calls;
        if (tab) {
            if (installed != s || !ours(s)) {
                if (installed != s) learn(s);
                put_lists(s);
                installed = s;
            }
        } else if (installed) {
            if (installed == s && get<uintptr_t>(s + G::UIREC)) w.d_init(s, get<uintptr_t>(s + G::UIREC));
            installed = 0;
        } else if (!catalog) {
            learn(s);
        }
    }
    bool drew_only_its_tree(const Frame& f) const {
        if (f.nodes.size() != kNodes || f.links.size() != 6) return false;
        for (uint32_t i = 0; i < kNodes; ++i)
            if (f.nodes[i].id != id(i)) return false;
        for (size_t i = 0; i < 6; ++i)
            if (f.links[i] != std::make_pair(id(links[i].first), id(links[i].second))) return false;
        return true;
    }
};

// 264 nodes with skills (type 2: the nodes with an icon) on both sides of the page's 256
Tree tree_skills() {
    Tree t = tree_264();
    for (size_t i : {5u, 90u, 255u, 257u, 259u, 262u}) t.nodes[i].type = 2;
    return t;
}

bool knows_every_skill(const Addon& a, const Tree& t) {
    for (const Node& nd : t.nodes)
        if (nd.type == 2 && !a.looks.count(nd.id)) return false;
    return true;
}

void test_foreign_tree() {
    std::puts("== another DLL's tree in the page over a tree past the page's caps");
    if (g_vanilla_only) return;
    const PageLayout l = client_layout();
    const Tree t = tree_skills();
    for (bool under : {true, false}) {  // the addon loaded first (its hook under Kiln's), and loaded late (over it)
        for (bool open_at_first : {false, true}) {
            World k(t, &l), v(t, nullptr);  // v: the game and the addon, no Kiln
            Addon ak(k), av(v);
            const auto load = [&](World& w, Addon& a) {
                w.in.view_half = 1e9f;
                (under ? w.hook_under : w.hook_over) = [&a](uintptr_t s) { a.frame(s); };
                a.tab = open_at_first;
            };
            load(k, ak);
            load(v, av);
            Diff diff;
            auto same = [&](const char* tag) {
                const Frame fk = k.frame(), fv = v.frame();
                CHECK(ak.drew_only_its_tree(fk));
                compare(fv, fk, tag, diff.frames, false, &diff);
                return fk;
            };
            if (!open_at_first) {
                for (int i = 0; i < 3; ++i) CHECK(k.frame().nodes.size() == 264);
                v.frame();
                CHECK(k.pager->served() == 1 && ak.calls >= 3);  // the hook under Kiln's runs on a served page too
                if (under) CHECK(knows_every_skill(ak, t));      // every icon there is to borrow
                ak.tab = av.tab = true;
            }
            for (int round = 0; round < 2; ++round) {
                for (int i = 0; i < 4; ++i) same("the mod's tree");
                k.in.mouse = v.in.mouse = Addon::id(2);
                for (int i = 0; i < 3; ++i) same("hovering its node");
                CHECK(k.frame().active == Addon::id(2) && v.frame().active == Addon::id(2));
                k.in.mouse = v.in.mouse = 0;
                CHECK(k.pager->served() == 0 && !k.pager->faulted());
                ak.tab = av.tab = false;  // back to the SKILLS tab: the game's tree, with all of Kiln's nodes, at once
                const Frame back = k.frame();
                v.frame();
                CHECK(back.nodes.size() == 264 && drawn_where_projected(k, back) && k.pager->served() == 1);
                CHECK(!back.r13 && !back.active && !back.selected && !back.tip);
                CHECK(k.frame().nodes.size() == 264 && k.faults.empty());
                v.frame();
                ak.tab = av.tab = true;
            }
        }
    }
    for (bool under : {true, false}) {  // The game tree shrinks while the other tab is open in respec mode.
        World k(t, &l);
        Addon a(k);
        (under ? k.hook_under : k.hook_over) = [&](uintptr_t s) { a.frame(s); };
        k.in.respec = true;
        k.in.view_half = 1e9f;
        a.tab = true;
        k.in.mouse = Addon::id(2);
        k.in.click = true;
        k.frame();
        CHECK(k.frame().active == Addon::id(2));
        for (size_t i = 200; i < t.nodes.size(); ++i) k.remove_node(t.nodes[i].id);
        a.tab = false;
        k.in.mouse = 0;
        const auto back = k.frame();
        CHECK(!back.r13 && !back.selected && !back.active && !back.int3);
        CHECK(back.nodes.size() == 200 && drawn_where_projected(k, back) && !k.pager->served());
        k.page_new = true;
        for (size_t i = 200; i < t.nodes.size(); ++i) k.write_node(t.nodes[i]);
        CHECK(k.frame().nodes.size() == 264 && !k.pager->faulted());
    }
    {  // One 400-node page, including the first frame and reopening. Only the icon list needs all 256 slots.
        World k(make_tree(400, 6, 100, 274), &l);
        k.in.view_half = 1e9f;
        std::vector<uint16_t> seen;
        k.hook_under = [&](uintptr_t s) {
            CHECK(!get<uint16_t>(s + G::LCOUNT));
            seen.push_back(get<uint16_t>(s + G::NCOUNT));
        };
        for (int i = 0; i < 5; ++i) {
            k.page_new = i == 0 || i == 4;
            k.in.mouse = k.tree.nodes[390 + i].id;
            CHECK(k.frame().nodes.size() == 400);
        }
        CHECK(seen.size() == 5 && seen.front() == 256 && seen.back() == 256 &&
              seen[1] <= 5 && seen[2] <= 5 && seen[3] <= 5);
    }
    for (bool links : {false, true}) {  // A failed write midway through setup must not expose a partial list.
        World k(t, &l), v(t, nullptr);
        k.in.view_half = v.in.view_half = 1e9f;
        k.mem.bad_write = links ? k.page + G::LCOUNT : World::entry(k.page, 100);
        const Frame f = k.frame(), vanilla = v.frame();
        CHECK(k.pager->faulted() && !k.pager->served());
        CHECK(f.nodes == vanilla.nodes && f.links == vanilla.links && drawn_where_projected(k, f));
    }
    {  // A world ends during the ownership check after the other hook filled the block.
        World k(t, &l);
        Addon a(k);
        k.d_init(k.page, k.records);
        k.hook_under = [&](uintptr_t s) {
            a.put_lists(s);
            k.mem.clear_at = s + G::ENT + G::E_REC;
            k.mem.clear_on_read = k.pager.get();
        };
        k.d_update(k.page);
        CHECK(!get<uint16_t>(k.page + G::NCOUNT) && !get<uint16_t>(k.page + G::LCOUNT));
        k.hook_under = {};
        k.page_new = false;
        put<uintptr_t>(k.page + G::CANVAS, k.canvas);
        CHECK(k.frame().nodes.size() == 264 && !k.pager->faulted());
    }
    {  // The HUD's badge check (Init, Update, BestNode on its own block) reaches it too: the addon's first look
        World k(t, &l);
        Addon a(k);
        k.hook_under = [&](uintptr_t s) { a.frame(s); };
        const uint16_t badge = k.hud_badge();
        CHECK(a.calls == 1 && knows_every_skill(a, t));
        World plain(t, &l);
        CHECK(plain.hud_badge() == badge);  // and counts the same
    }
    {  // What runs under Kiln's hook gets a served block with no links: the game's own Update does nothing with it
        World k(t, &l), plain(t, &l);
        std::vector<uint16_t> links_seen;
        k.hook_under = [&](uintptr_t s) { links_seen.push_back(get<uint16_t>(s + G::LCOUNT)); };
        for (World* w : {&k, &plain}) w->in.view_half = 1e9f;
        Diff diff;
        for (int i = 0; i < 6; ++i) {
            k.in.mouse = plain.in.mouse = t.nodes[static_cast<size_t>(40 + 40 * i)].id;
            compare(plain.frame(), k.frame(), "with a hook under Kiln's", i, false, &diff);
        }
        CHECK(links_seen.size() == 6 && std::count(links_seen.begin(), links_seen.end(), 0) == 6);
        CHECK(!k.pager->faulted() && k.pager->served() == 1);
    }
}

void test_layout() {
    std::puts("== the layout's checks");
    const PageLayout l = client_layout();
    CHECK(l.ok());
    PageLayout bad = l;
    bad.node_cap = 2;
    CHECK(!bad.ok());
    bad = l;
    bad.entries = l.state_size;
    CHECK(!bad.ok());
    bad = l;
    bad.none_index = 100;
    CHECK(!bad.ok());
    bad = l;
    bad.entry_record = l.entry_size;
    CHECK(!bad.ok());
    bad = l;
    bad.rec_cost = l.rec_size;
    CHECK(!bad.ok());
    bad = l;
    bad.link_to = l.link_stride;
    CHECK(!bad.ok());
    CHECK(!PageLayout{}.ok());
    CHECK(kMaxPageNodes == KILN_SKILLS_CANVAS_MAX_NODES && kMaxPageNodes < 0xffff);
}

}  // namespace

int main(int argc, char** argv) {
    for (int i = 1; i < argc; ++i)
        if (std::strcmp(argv[i], "--vanilla") == 0) g_vanilla_only = true;
    test_layout();
    test_equivalence();
    test_274();
    test_changes();
    test_bridge_policy();
    test_foreign_tree();
    if (g_failed) {
        std::printf("FAIL test_page_overflow%s: %d of %d checks failed\n", g_vanilla_only ? " --vanilla" : "", g_failed,
                    g_checks);
        return 1;
    }
    std::printf("PASS test_page_overflow (%d checks)\n", g_checks);
    return 0;
}
