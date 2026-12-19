// SPDX-License-Identifier: MIT
// kiln.skills.canvas (kiln_skills_canvas.h, since 0.2.0-dev.32.14), the pure part: the UI state store's walk, the two
// blocks of the skill-tree page, the copy of its view and nodes, and the glide's writes. Plain C++ over a reader and a
// writer, so tests/test_canvas.cpp runs it on the host against a fake store. canvas.cpp is the game side.
//
// Credit: how the game keeps the page comes from GreeneyeDS' Find mod (find-enshrouded, src/skills.cpp, MIT): the UI
// system of any widget node holds a hash map of state blocks (buckets and a power-of-two mask; an entry {.., hash, next,
// .., record}; a record header with the block's hash and size, the block after it); the tree block holds its node
// entries (count, entries of a fixed size, each with its node's record: id, type, name, uiPosition) and its canvas
// block; the canvas block holds the zoom, the centre drawn, the zoom pivot, the view's size and middle, the view's
// widget and the glide's start time and from point. Every offset here is a sigdb constant of feature skills.canvas
// (client.d/skills-canvas.json), measured per build; nothing is compiled in.
#pragma once
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

#include "services/kiln_skills_canvas.h"

namespace kiln::skills::canvas {

// Every number the page needs (sigdb constants of skills.canvas; load fills it, ok() checks it).
struct Layout {
    // the UI system and its state store
    int64_t node_system = -1;  // widget node -> its UI system (pointer)
    int64_t buckets = -1, mask = -1;
    int64_t entry_hash = -1, entry_next = -1, entry_record = -1;
    int64_t record_hash = -1, record_size = -1, record_data = -1;
    // the two blocks
    uint64_t tree_hash = 0, canvas_hash = 0;
    int64_t tree_size = -1, canvas_size = -1;
    int64_t tree_canvas = -1, tree_entries = -1, tree_entry_size = -1, tree_count = -1, entry_node = -1;
    int64_t node_id = -1, node_type = -1, node_pos = -1;
    int64_t glide_start = -1, zoom = -1, widget = -1, centre = -1, target = -1, pivot = -1, from = -1, view_size = -1,
            middle = -1, scaled = -1;
    int64_t node_rect = -1;  // a widget node's rectangle (ui/node.rect)
    int64_t app_time = -1, time_now = -1;  // UiApp's frame context -> the UI clock -> now (ns)

    // The page stores the entries inline before its count. Independent of the player's mask and Kiln's ABI copy limit.
    uint32_t node_capacity() const {
        if (tree_entry_size <= 0 || tree_entries < 0 || tree_count <= tree_entries || tree_count > tree_size) return 0;
        return static_cast<uint32_t>((tree_count - tree_entries) / tree_entry_size);
    }

    // The offsets are small and inside their blocks, the sizes plausible. Kiln's own bounds, not game values.
    bool ok() const {
        auto in = [](int64_t v, int64_t lo, int64_t hi) { return v >= lo && v <= hi; };
        const int64_t kSmall = 1 << 16, kField = 1 << 12;  // kiln-game-value: not a game value: Kiln's sanity bounds
        bool fields = in(node_system, 0, kField) && in(buckets, 0, kField) && in(mask, 0, kField) && in(entry_hash, 0, kField) &&
                      in(entry_next, 0, kField) && in(entry_record, 0, kField) && in(record_hash, 0, kField) &&
                      in(record_size, 0, kField) && in(record_data, 0, kField) && in(node_rect, 0, kField) &&
                      in(app_time, 0, kField) && in(time_now, 0, kField);
        bool tree = in(tree_size, 16, kSmall * 4) && in(tree_canvas, 0, tree_size - 8) && in(tree_entries, 0, tree_size - 1) &&
                    in(tree_entry_size, 16, kField) && in(tree_count, 0, tree_size - 2) && in(entry_node, 0, tree_entry_size - 8) &&
                    in(node_id, 0, kField) && in(node_type, 0, kField) && in(node_pos, 0, kField);
        bool canvas = in(canvas_size, 16, kSmall) && in(glide_start, 0, canvas_size - 8) && in(zoom, 0, canvas_size - 4) &&
                      in(widget, 0, canvas_size - 8) && in(centre, 0, canvas_size - 8) && in(target, 0, canvas_size - 8) &&
                      in(pivot, 0, canvas_size - 8) && in(from, 0, canvas_size - 8) && in(view_size, 0, canvas_size - 8) &&
                      in(middle, 0, canvas_size - 8) && in(scaled, 0, canvas_size - 8);
        return fields && tree && node_capacity() && canvas && tree_hash != 0 && canvas_hash != 0;
    }
};

// kiln#274: where a tree's nodes are shown. Game: the game's own SKILLS page (its inline capacity, 256 on the measured
// clients). Expanded: skills.page_overflow is on here, so the page shows up to KILN_SKILLS_CANVAS_MAX_NODES nodes.
// Server: a dedicated server has no page; the note says what its clients show.
enum class PageReach { Game, Expanded, Server };

// The note for a tree of `nodes` nodes, empty when every node shows. Advisory only: never used to read the page or
// admit nodes to a tree.
inline std::string page_warning(const Layout& l, uint32_t nodes, PageReach reach = PageReach::Game) {
    constexpr uint32_t known_client_capacity = 256;
    constexpr uint32_t most = KILN_SKILLS_CANVAS_MAX_NODES;
    const std::string has = "The skill tree has " + std::to_string(nodes) + " nodes. ";
    if (reach == PageReach::Expanded) {
        if (nodes <= most) return {};
        return has + "The SKILLS page with skills.page_overflow holds " + std::to_string(most) + ". At least " +
               std::to_string(nodes - most) + " will be missing, possibly including game nodes and their links. "
               "Keep the combined tree at or below " + std::to_string(most) + " nodes.";
    }
    if (reach == PageReach::Server) {
        if (nodes <= known_client_capacity) return {};
        std::string s = has + "Kiln clients with skills.page_overflow show up to " + std::to_string(most) +
                        " on the SKILLS page; clients without it show " + std::to_string(known_client_capacity) +
                        ", so at least " + std::to_string(nodes - known_client_capacity) +
                        " would be missing there, possibly including game nodes and their links.";
        if (nodes > most)
            s += " At least " + std::to_string(nodes - most) + " are missing on every client. Keep the combined tree at or below " +
                 std::to_string(most) + " nodes.";
        return s;
    }
    const bool measured = l.ok();
    const uint32_t room = measured ? l.node_capacity() : known_client_capacity;
    if (nodes <= room) return {};
    return has + "The SKILLS page " + (measured ? "on this client" : "on known clients") + " holds " + std::to_string(room) +
           " (skills.page_overflow is off here). At least " + std::to_string(nodes - room) +
           " will be missing, possibly including game nodes and their links. Keep the combined tree at or below " +
           std::to_string(room) + " nodes, or play on a game build where skills.page_overflow is qualified.";
}

// kiln#355: the note for a tree of `roots` Root nodes (the game's twelve and mods' own), empty when the page keeps them all.
// The game's TreePageInit copies the first 32 roots it reads into the page's root table and stops there (skills/page.root_cap: it
// never writes past the table, so a larger tree cannot crash the page). Every node still draws, and the nodes next to every root
// still open; only the respec walk (skills/TreePageRootWalk) misses a root left out, so the page may refuse to unlearn a node
// that hangs only on one. The server's own check is unaffected. With skills.page_overflow on, Kiln's copy keeps every root.
// Advisory only: never used to read the page or to admit nodes to a tree.
inline std::string page_root_note(uint32_t roots, PageReach reach = PageReach::Game) {
    // kiln-game-value: sigdb skills/page.root_cap (32 on every measured client); the note's threshold only, never a bound
    constexpr uint32_t known_root_capacity = 32;
    if (roots <= known_root_capacity || reach == PageReach::Expanded) return {};
    const uint32_t n = roots - known_root_capacity;
    const std::string has = "The skill tree has " + std::to_string(roots) + " roots (the game's and mods' Root nodes). ";
    const std::string why = ": the others still draw and open the nodes next to them, but its respec check misses " +
                            std::to_string(n) + (n == 1 ? " root" : " roots") +
                            ", so it may refuse to unlearn a node that hangs only on a root it misses. The server's own check is unaffected.";
    if (reach == PageReach::Server)
        return has + "On clients without skills.page_overflow the SKILLS page keeps " + std::to_string(known_root_capacity) + why +
               " Clients with it keep every root.";
    return has + "The SKILLS page keeps " + std::to_string(known_root_capacity) + " (skills.page_overflow is off here)" + why +
           " Play on a game build where skills.page_overflow is qualified to keep every root.";
}

// Game memory through the host: false = the read or write failed (faulted, null).
struct Mem {
    virtual bool read(void* dst, uintptr_t src, size_t n) = 0;
    virtual bool write(uintptr_t dst, const void* src, size_t n) = 0;
    template <class T>
    bool rd(uintptr_t at, T* out) {
        return at && read(out, at, sizeof(T));
    }
    template <class T>
    bool wr(uintptr_t at, const T& v) {
        return at && write(at, &v, sizeof(T));
    }
    virtual ~Mem() = default;
};

inline uintptr_t at(uintptr_t base, int64_t off) { return base + static_cast<uintptr_t>(off); }

// Kiln's bounds on the store's walk (not game values): a mask past kMaskMax is not walked; a chain longer than kChainMax
// or a walk of more than kWalkMax entries is a bad walk (a loop, or a layout that is not this build's), so a fault.
inline constexpr uint32_t kMaskMax = 1u << 22, kChainMax = 4096, kWalkMax = 1u << 20;
// bucket heads read at a time, on the stack: the walk allocates nothing inside the game's frame
inline constexpr uint32_t kHeadsChunk = 256;

// The UI system looks like one: a power-of-two-minus-one mask in bounds and a bucket array.
inline bool looks_like_system(Mem& m, uintptr_t sys, const Layout& l) {
    uint32_t mask = 0;
    uintptr_t buckets = 0;
    return sys && m.rd(at(sys, l.mask), &mask) && mask && !(mask & (mask + 1)) && mask <= kMaskMax &&
           m.rd(at(sys, l.buckets), &buckets) && buckets;
}

// The block's data still carries this hash and size in its record header (it was not freed and reused).
inline bool still_block(Mem& m, uintptr_t data, uint64_t hash, int64_t size, const Layout& l) {
    if (!data || data < static_cast<uintptr_t>(l.record_data)) return false;
    const uintptr_t rec = data - static_cast<uintptr_t>(l.record_data);
    uint64_t h = 0;
    uint32_t s = 0;
    return m.rd(at(rec, l.record_hash), &h) && h == hash && m.rd(at(rec, l.record_size), &s) && s == static_cast<uint64_t>(size);
}

// Walks the store: on(hash, size, data) for each entry of the tree's or the canvas's hash whose record header carries
// that hash (size = the header's). False with *fault: a read failed or the walk ran past Kiln's bounds; the visits made
// before then are not to be used.
template <class On>
inline bool walk_store(Mem& m, uintptr_t sys, const Layout& l, bool* fault, On&& on) {
    *fault = false;
    uint32_t mask = 0;
    uintptr_t buckets = 0;
    if (!m.rd(at(sys, l.mask), &mask) || !m.rd(at(sys, l.buckets), &buckets)) return *fault = true, false;
    if (!buckets || !mask || (mask & (mask + 1)) || mask > kMaskMax) return true;  // no store there: nothing in it
    uintptr_t heads[kHeadsChunk];
    uint32_t walked = 0;
    for (uint64_t b0 = 0; b0 <= mask; b0 += kHeadsChunk) {
        const uint32_t n = static_cast<uint32_t>(mask + 1ull - b0 < kHeadsChunk ? mask + 1ull - b0 : kHeadsChunk);
        if (!m.read(heads, buckets + b0 * sizeof(uintptr_t), n * sizeof(uintptr_t))) return *fault = true, false;
        for (uint32_t i = 0; i < n; ++i) {
            uint32_t chain = 0;
            for (uintptr_t e = heads[i]; e;) {
                if (++chain > kChainMax || ++walked > kWalkMax) return *fault = true, false;
                uint64_t h = 0;
                uintptr_t next = 0;
                if (!m.rd(at(e, l.entry_hash), &h) || !m.rd(at(e, l.entry_next), &next)) return *fault = true, false;
                if (h == l.tree_hash || h == l.canvas_hash) {
                    uintptr_t rec = 0;
                    uint64_t rh = 0;
                    uint32_t rs = 0;
                    if (!m.rd(at(e, l.entry_record), &rec)) return *fault = true, false;
                    // a record the store lists must read: a failed read here is a fault, not a stale block
                    if (rec && (!m.rd(at(rec, l.record_hash), &rh) || !m.rd(at(rec, l.record_size), &rs))) return *fault = true, false;
                    if (rec && rh == h) on(h, rs, at(rec, l.record_data));
                }
                e = next;
            }
        }
    }
    return true;
}

// The store's block with this hash (the tree's or the canvas's) and size, or 0 (the last match of the walk, as Find
// takes it). A bad walk ends with 0 and *fault set.
inline uintptr_t find_block(Mem& m, uintptr_t sys, uint64_t hash, int64_t size, const Layout& l, bool* fault) {
    uintptr_t best = 0;
    const bool ok = walk_store(m, sys, l, fault, [&](uint64_t h, uint32_t s, uintptr_t d) {
        if (h == hash && s == static_cast<uint64_t>(size)) best = d;
    });
    return ok ? best : 0;
}

// The store lists the block at `data` (this hash and size) now: it is the store's, not freed memory that still looks
// like it. The glide writes only into such a block.
inline bool listed(Mem& m, uintptr_t sys, uintptr_t data, uint64_t hash, int64_t size, const Layout& l, bool* fault) {
    bool found = false;
    const bool ok = walk_store(m, sys, l, fault, [&](uint64_t h, uint32_t s, uintptr_t d) {
        found = found || (d == data && h == hash && s == static_cast<uint64_t>(size));
    });
    return ok && found;
}

// One walk's view of the page's blocks: the tree (the last of the measured size, or 0), whether a canvas block of the
// measured size is listed, and else the size of one listed at another (0: none).
struct PageBlocks {
    uintptr_t tree = 0;
    bool canvas_measured = false;
    uint32_t canvas_other_size = 0;
};
inline PageBlocks page_blocks(Mem& m, uintptr_t sys, const Layout& l, bool* fault) {
    PageBlocks b;
    const bool ok = walk_store(m, sys, l, fault, [&](uint64_t h, uint32_t s, uintptr_t d) {
        if (h == l.tree_hash && s == static_cast<uint64_t>(l.tree_size)) b.tree = d;
        if (h == l.canvas_hash) {
            if (s == static_cast<uint64_t>(l.canvas_size)) b.canvas_measured = true;
            else b.canvas_other_size = s;
        }
    });
    if (!ok) return PageBlocks{};
    if (b.canvas_measured) b.canvas_other_size = 0;
    return b;
}

// The tree block's canvas block, when it still is one; else 0.
inline uintptr_t canvas_of(Mem& m, uintptr_t tree, const Layout& l) {
    uintptr_t c = 0;
    if (!m.rd(at(tree, l.tree_canvas), &c) || !c) return 0;
    return still_block(m, c, l.canvas_hash, l.canvas_size, l) ? c : 0;
}

// What one read of the page copies: the view (state's numbers) and the nodes.
struct Copy {
    KilnSkillsCanvasState view{};
    std::vector<KilnSkillsCanvasNode> nodes;
};

inline bool finite2(const float* v) { return std::isfinite(v[0]) && std::isfinite(v[1]); }

// Copies the canvas numbers and the tree's nodes. False: a read failed (*fault set) or a number is out of Kiln's bounds
// (*why says which).
inline bool read_page(Mem& m, uintptr_t tree, uintptr_t canvas, const Layout& l, Copy* out, const char** why, bool* fault,
                      bool have_nodes = false) {
    *fault = false;
    auto failed = [&](const char* w) { return *why = w, *fault = true, false; };
    float zoom = 0, centre[2] = {}, scaled[2] = {}, pivot[2] = {}, middle[2] = {}, size[2] = {}, rect[2] = {};
    uintptr_t widget = 0;
    if (!m.rd(at(canvas, l.zoom), &zoom) || !m.read(centre, at(canvas, l.centre), 8) || !m.read(scaled, at(canvas, l.scaled), 8) ||
        !m.read(pivot, at(canvas, l.pivot), 8) || !m.read(middle, at(canvas, l.middle), 8) ||
        !m.read(size, at(canvas, l.view_size), 8) || !m.rd(at(canvas, l.widget), &widget))
        return failed("the canvas block could not be read");
    // the view's widget rectangle: where the view starts on the game's canvas (no widget: at 0, 0)
    if (widget && !m.read(rect, at(widget, l.node_rect), 8)) return failed("the view's widget could not be read");
    // Kiln's bounds (not game values): a zoom of a usable view, UI units of a screen
    if (!(zoom > 0.0f && zoom < 100.0f) || !finite2(centre) || !finite2(scaled) || !finite2(pivot) || !finite2(middle) ||
        !finite2(size) || !finite2(rect) || !(size[0] >= 0 && size[1] >= 0 && size[0] < 1e6f && size[1] < 1e6f))
        return *why = "the canvas numbers are out of range", false;
    uint16_t count = 0;
    if (!have_nodes && !m.rd(at(tree, l.tree_count), &count)) return failed("the tree block could not be read");
    if (count > l.node_capacity()) return *why = "the tree block's node count is out of range", false;
    const uint32_t n = static_cast<uint32_t>(count) > KILN_SKILLS_CANVAS_MAX_NODES ? KILN_SKILLS_CANVAS_MAX_NODES : count;
    // When the overflow already supplied the nodes, skip the inline slots and their old record pointers.
    if (!have_nodes) out->nodes.clear();
    out->nodes.reserve(n);
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t e = at(tree, l.tree_entries + static_cast<int64_t>(i) * l.tree_entry_size);
        uintptr_t rec = 0;
        if (!m.rd(at(e, l.entry_node), &rec)) return failed("a node entry could not be read");
        if (!rec) continue;
        KilnSkillsCanvasNode node{};
        float pos[2] = {};
        if (!m.rd(at(rec, l.node_id), &node.id) || !m.rd(at(rec, l.node_type), &node.type) || !m.read(pos, at(rec, l.node_pos), 8))
            return failed("a node record could not be read");
        if (!finite2(pos)) continue;
        node.x = pos[0];
        node.y = pos[1];
        out->nodes.push_back(node);
    }
    KilnSkillsCanvasState& v = out->view;
    v.zoom = zoom;
    v.centre_x = centre[0], v.centre_y = centre[1];
    v.scaled_x = scaled[0], v.scaled_y = scaled[1];
    v.pivot_x = pivot[0], v.pivot_y = pivot[1];
    v.middle_x = middle[0], v.middle_y = middle[1];
    v.view_x = rect[0], v.view_y = rect[1];
    v.view_w = size[0], v.view_h = size[1];
    v.nodes = static_cast<uint32_t>(out->nodes.size());
    return true;
}

// The game's glide to (x, y), canvas units, as Find writes it: the from point = the centre drawn (read first), then the
// centre and the target = the point, then the glide's start = the UI clock's now. False: a read or a write failed.
inline bool write_glide(Mem& m, uintptr_t canvas, float x, float y, uint64_t now_ns, const Layout& l) {
    if (!std::isfinite(x) || !std::isfinite(y)) return false;
    float shown[2] = {};
    const float xy[2] = {x, y};
    return m.read(shown, at(canvas, l.centre), 8) && m.write(at(canvas, l.from), shown, 8) &&
           m.write(at(canvas, l.centre), xy, 8) && m.write(at(canvas, l.target), xy, 8) && m.wr(at(canvas, l.glide_start), now_ns);
}

// Where a node shows, UI units of the game's canvas: view origin + middle + pivot - zoom * centre + zoom * position.
inline void project(const KilnSkillsCanvasState& v, float x, float y, float* ux, float* uy) {
    *ux = v.view_x + v.middle_x + v.pivot_x - v.scaled_x + x * v.zoom;
    *uy = v.view_y + v.middle_y + v.pivot_y - v.scaled_y + y * v.zoom;
}

// The demand window: a read in the last KILN_SKILLS_CANVAS_DEMAND_MS keeps the link copying.
inline bool demanded(uint64_t last_read_ms, uint64_t now_ms) {
    return last_read_ms && now_ms >= last_read_ms && now_ms - last_read_ms <= KILN_SKILLS_CANVAS_DEMAND_MS;
}

// A glide asked at asked_ms and not written by now_ms is dropped (the page did not draw in time).
inline bool glide_expired(uint64_t asked_ms, uint64_t now_ms) {
    return now_ms > asked_ms && now_ms - asked_ms > KILN_SKILLS_CANVAS_GLIDE_WAIT_MS;
}

}  // namespace kiln::skills::canvas
