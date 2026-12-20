// SPDX-License-Identifier: MIT
// kiln.skills.canvas (kiln_skills_canvas.h, since 0.2.0-dev.32.14), the pure part (canvas_logic.h) on the host, no game:
// the ABI layout the managed side mirrors, the state store's walk (a decoy of the same hash and another size, a chain,
// a freed block), the tree's canvas block, the copy of the view and the nodes, a node's place on the canvas, the glide's
// writes in Find's order, a failed read, and the demand window; review-gel-skilltree: a looping chain, a failed read while
// copying, a canvas block no longer in the store, the canvas block's size on the build, a glide's wait. The layout is
// the sigdb one of clients 27054636, 27063612 and 27093864.
#include <cstdio>
#include <cstring>
#include <map>
#include <vector>

#include "../canvas_logic.h"

static int g_checks = 0, g_failed = 0;
#define CHECK(c)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(c)) {                                                           \
            ++g_failed;                                                       \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);          \
        }                                                                     \
    } while (0)

using namespace kiln::skills::canvas;

// A flat fake address space from kBase; reads outside it fail; `poison` makes one address range fail.
struct Fake final : Mem {
    static constexpr uintptr_t kBase = 0x100000;
    std::vector<uint8_t> bytes = std::vector<uint8_t>(1 << 20);
    uintptr_t poison_lo = 0, poison_hi = 0;
    std::vector<std::pair<uintptr_t, size_t>> writes;
    bool inside(uintptr_t a, size_t n) const {
        if (a < kBase || a + n > kBase + bytes.size()) return false;
        return !(poison_hi && a < poison_hi && a + n > poison_lo);
    }
    bool read(void* dst, uintptr_t src, size_t n) override {
        if (!inside(src, n)) return false;
        std::memcpy(dst, bytes.data() + (src - kBase), n);
        return true;
    }
    bool write(uintptr_t dst, const void* src, size_t n) override {
        if (!inside(dst, n)) return false;
        std::memcpy(bytes.data() + (dst - kBase), src, n);
        writes.emplace_back(dst, n);
        return true;
    }
    template <class T>
    void put(uintptr_t a, T v) {
        std::memcpy(bytes.data() + (a - kBase), &v, sizeof v);
    }
    template <class T>
    T get(uintptr_t a) {
        T v;
        std::memcpy(&v, bytes.data() + (a - kBase), sizeof v);
        return v;
    }
};

static Layout layout() {
    Layout l;
    l.node_system = 0x48, l.buckets = 0x1d8, l.mask = 0x1f8;
    l.entry_hash = 0x08, l.entry_next = 0x10, l.entry_record = 0x20;
    l.record_hash = 0x38, l.record_size = 0x48, l.record_data = 0x60;
    l.tree_hash = 0x63a805ac6a134425ull, l.canvas_hash = 0x533fcbac610aea36ull;
    l.tree_size = 0x5e08, l.canvas_size = 0x248;
    l.tree_canvas = 0x40, l.tree_entries = 0x80, l.tree_entry_size = 0x50, l.tree_count = 0x5080, l.entry_node = 0x48;
    l.node_id = 0, l.node_type = 4, l.node_pos = 0x14;
    l.glide_start = 0x08, l.zoom = 0x10, l.widget = 0x18, l.centre = 0x20, l.target = 0x30, l.pivot = 0x188, l.from = 0x1a8;
    l.view_size = 0x1c0, l.middle = 0x1c8, l.scaled = 0x1d0, l.node_rect = 0x114, l.app_time = 0x10, l.time_now = 0x08;
    return l;
}

// The fake page: a UI system with 4 buckets; bucket 1 holds a decoy (the tree's hash, another size), then the tree;
// bucket 3 the canvas; three node records (the second entry has none).
struct Page {
    uintptr_t sys = Fake::kBase + 0x1000, heads = Fake::kBase + 0x2000;
    uintptr_t decoy_e = Fake::kBase + 0x3000, tree_e = Fake::kBase + 0x3100, canvas_e = Fake::kBase + 0x3200;
    uintptr_t decoy_r = Fake::kBase + 0x4000, tree_r = Fake::kBase + 0x10000, canvas_r = Fake::kBase + 0x30000;
    uintptr_t widget = Fake::kBase + 0x31000, nodes = Fake::kBase + 0x32000;
    uintptr_t tree() const { return tree_r + 0x60; }
    uintptr_t canvas() const { return canvas_r + 0x60; }
};

static Page build(Fake& f, const Layout& l) {
    Page p;
    f.put<uint32_t>(p.sys + l.mask, 3);
    f.put<uintptr_t>(p.sys + l.buckets, p.heads);
    f.put<uintptr_t>(p.heads + 8, p.decoy_e);
    f.put<uintptr_t>(p.heads + 24, p.canvas_e);
    auto entry = [&](uintptr_t e, uint64_t hash, uintptr_t next, uintptr_t rec) {
        f.put<uint64_t>(e + l.entry_hash, hash);
        f.put<uintptr_t>(e + l.entry_next, next);
        f.put<uintptr_t>(e + l.entry_record, rec);
    };
    auto header = [&](uintptr_t rec, uint64_t hash, uint32_t size) {
        f.put<uint64_t>(rec + l.record_hash, hash);
        f.put<uint32_t>(rec + l.record_size, size);
    };
    entry(p.decoy_e, l.tree_hash, p.tree_e, p.decoy_r);
    header(p.decoy_r, l.tree_hash, 0x5e00);  // the old build's size: not the tree
    entry(p.tree_e, l.tree_hash, 0, p.tree_r);
    header(p.tree_r, l.tree_hash, 0x5e08);
    entry(p.canvas_e, l.canvas_hash, 0, p.canvas_r);
    header(p.canvas_r, l.canvas_hash, 0x248);
    const uintptr_t t = p.tree(), c = p.canvas();
    f.put<uintptr_t>(t + l.tree_canvas, c);
    f.put<uint16_t>(t + l.tree_count, 3);
    for (int i = 0; i < 3; ++i) {
        const uintptr_t rec = p.nodes + 0x100 * i;
        if (i != 1) f.put<uintptr_t>(t + l.tree_entries + i * l.tree_entry_size + l.entry_node, rec);
        f.put<uint32_t>(rec + l.node_id, 0xa000 + i);
        f.put<uint32_t>(rec + l.node_type, i);
        f.put<float>(rec + l.node_pos, 100.0f * i);
        f.put<float>(rec + l.node_pos + 4, -50.0f * i);
    }
    f.put<float>(c + l.zoom, 0.5f);
    f.put<float>(c + l.centre, 10.0f);
    f.put<float>(c + l.centre + 4, 20.0f);
    f.put<float>(c + l.scaled, 5.0f);
    f.put<float>(c + l.scaled + 4, 10.0f);
    f.put<float>(c + l.pivot, 1.0f);
    f.put<float>(c + l.pivot + 4, 2.0f);
    f.put<float>(c + l.middle, 800.0f);
    f.put<float>(c + l.middle + 4, 450.0f);
    f.put<float>(c + l.view_size, 1600.0f);
    f.put<float>(c + l.view_size + 4, 900.0f);
    f.put<uintptr_t>(c + l.widget, p.widget);
    f.put<float>(p.widget + l.node_rect, 160.0f);
    f.put<float>(p.widget + l.node_rect + 4, 90.0f);
    return p;
}

int main() {
    CHECK(sizeof(KilnSkillsCanvasNode) == 16 && sizeof(KilnSkillsCanvasState) == 224);
    CHECK(offsetof(KilnSkillsCanvasState, draws) == 64 && offsetof(KilnSkillsCanvasState, detail) == 96);
    const Layout l = layout();
    CHECK(l.ok());
    {  // kiln#274: the game's page holds 256; with skills.page_overflow on, up to 4096 show; a server notes both
        using R = PageReach;
        CHECK(l.node_capacity() == 256);
        CHECK(page_warning(l, 243 + 13).empty() && page_warning(l, 243 + 13, R::Game).empty());
        CHECK(!page_warning(l, 243 + 14).empty());
        const auto warning = page_warning(l, 243 + 21);
        CHECK(warning.find("264 nodes") != std::string::npos && warning.find("holds 256") != std::string::npos);
        CHECK(warning.find("At least 8 ") != std::string::npos && warning.find("game nodes") != std::string::npos);
        CHECK(warning.find("skills.page_overflow is off") != std::string::npos);
        CHECK(warning.find("at or below 256 nodes") != std::string::npos);  // the author's guidance stays
        CHECK(page_warning(l, 243 + 21, R::Expanded).empty());
        CHECK(page_warning(l, KILN_SKILLS_CANVAS_MAX_NODES, R::Expanded).empty());
        const auto over4k = page_warning(l, KILN_SKILLS_CANVAS_MAX_NODES + 5, R::Expanded);
        CHECK(over4k.find("4101 nodes") != std::string::npos && over4k.find("holds 4096") != std::string::npos &&
              over4k.find("At least 5 ") != std::string::npos && over4k.find("at or below 4096") != std::string::npos);
        Layout larger = l;
        larger.tree_count += 8 * l.tree_entry_size;
        CHECK(larger.ok() && page_warning(larger, 264).empty() && !page_warning(larger, 265).empty());
        Layout invalid = l;
        invalid.tree_count = invalid.tree_entries - 1;
        CHECK(!invalid.ok() && invalid.node_capacity() == 0);
        CHECK(page_warning(Layout{}, 256).empty());
        CHECK(page_warning(Layout{}, 264).find("known clients") != std::string::npos);
        // a dedicated server: silent up to the game's 256, then a note for clients without the feature
        CHECK(page_warning(Layout{}, 256, R::Server).empty());
        const auto server = page_warning(Layout{}, 264, R::Server);
        CHECK(server.find("up to 4096") != std::string::npos && server.find("without it show 256") != std::string::npos &&
              server.find("at least 8 ") != std::string::npos && server.find("every client") == std::string::npos);
        const auto server4k = page_warning(Layout{}, KILN_SKILLS_CANVAS_MAX_NODES + 1, R::Server);
        CHECK(server4k.find("At least 1 are missing on every client") != std::string::npos);
        // kiln#355: the page's 32 roots (the game's 12 and 20 mods'); past them a note, never a refusal
        CHECK(page_root_note(12).empty() && page_root_note(32).empty() && page_root_note(32, R::Server).empty());
        const auto roots = page_root_note(12 + 21);
        CHECK(roots.find("33 roots") != std::string::npos && roots.find("keeps 32") != std::string::npos &&
              roots.find("misses 1 root,") != std::string::npos && roots.find("skills.page_overflow is off") != std::string::npos &&
              roots.find("server's own check is unaffected") != std::string::npos);
        CHECK(page_root_note(12 + 40, R::Expanded).empty());  // with skills.page_overflow Kiln's copy keeps every root
        const auto server_roots = page_root_note(12 + 40, R::Server);
        CHECK(server_roots.find("52 roots") != std::string::npos && server_roots.find("without skills.page_overflow") != std::string::npos &&
              server_roots.find("misses 20 roots") != std::string::npos && server_roots.find("keep every root") != std::string::npos);
    }
    {  // a layout whose canvas field lies past its block, or without a hash, does not check out
        Layout bad = l;
        bad.scaled = bad.canvas_size;
        CHECK(!bad.ok());
        bad = l;
        bad.tree_hash = 0;
        CHECK(!bad.ok());
    }
    Fake f;
    const Page p = build(f, l);
    CHECK(looks_like_system(f, p.sys, l));
    CHECK(!looks_like_system(f, p.heads, l));  // no mask there
    bool fault = true;
    const uintptr_t tree = find_block(f, p.sys, l.tree_hash, l.tree_size, l, &fault);
    CHECK(!fault && tree == p.tree());  // the decoy of the same hash and another size is passed over
    CHECK(find_block(f, p.sys, l.canvas_hash, l.canvas_size, l, &fault) == p.canvas() && !fault);
    CHECK(find_block(f, p.sys, 0x1234, 16, l, &fault) == 0 && !fault);
    const uintptr_t canvas = canvas_of(f, tree, l);
    CHECK(canvas == p.canvas());

    Copy c;
    const char* why = nullptr;
    bool rf = true;
    CHECK(read_page(f, tree, canvas, l, &c, &why, &rf) && !rf);
    CHECK(c.nodes.size() == 2 && c.view.nodes == 2);  // the entry without a record is left out
    CHECK(c.nodes[0].id == 0xa000 && c.nodes[1].id == 0xa002 && c.nodes[1].type == 2);
    CHECK(c.nodes[1].x == 200.0f && c.nodes[1].y == -100.0f);
    CHECK(c.view.zoom == 0.5f && c.view.centre_x == 10.0f && c.view.scaled_y == 10.0f && c.view.pivot_y == 2.0f);
    CHECK(c.view.view_x == 160.0f && c.view.view_y == 90.0f && c.view.view_w == 1600.0f && c.view.middle_x == 800.0f);
    float ux = 0, uy = 0;
    project(c.view, 200.0f, -100.0f, &ux, &uy);
    // 160 + 800 + 1 - 5 + 200 * 0.5 and 90 + 450 + 2 - 10 - 100 * 0.5
    CHECK(ux == 1056.0f && uy == 482.0f);

    // the glide, as Find writes it: from = the centre drawn, then centre and target, then the start time
    f.writes.clear();
    CHECK(write_glide(f, canvas, 300.0f, -40.0f, 123456789ull, l));
    CHECK(f.get<float>(canvas + l.from) == 10.0f && f.get<float>(canvas + l.from + 4) == 20.0f);
    CHECK(f.get<float>(canvas + l.centre) == 300.0f && f.get<float>(canvas + l.target + 4) == -40.0f);
    CHECK(f.get<uint64_t>(canvas + l.glide_start) == 123456789ull);
    CHECK(f.writes.size() == 4 && f.writes[0].first == canvas + l.from && f.writes[3].first == canvas + l.glide_start);
    CHECK(!write_glide(f, canvas, NAN, 0, 1, l));

    // a freed block (its header reused) is not the tree any more
    f.put<uint64_t>(p.tree_r + l.record_hash, 0x99);
    CHECK(!still_block(f, tree, l.tree_hash, l.tree_size, l));
    CHECK(find_block(f, p.sys, l.tree_hash, l.tree_size, l, &fault) == 0 && !fault);
    f.put<uint64_t>(p.tree_r + l.record_hash, l.tree_hash);
    // a tree whose canvas was freed has none
    f.put<uint32_t>(p.canvas_r + l.record_size, 0x270);
    CHECK(canvas_of(f, tree, l) == 0);
    f.put<uint32_t>(p.canvas_r + l.record_size, 0x248);

    // a read that fails inside the walk is a fault, not "not found"
    f.poison_lo = p.tree_e, f.poison_hi = p.tree_e + 0x40;
    CHECK(find_block(f, p.sys, l.tree_hash, l.tree_size, l, &fault) == 0 && fault);
    f.poison_lo = f.poison_hi = 0;
    // a count past the block's room is refused
    f.put<uint16_t>(tree + l.tree_count, 0xffff);
    CHECK(!read_page(f, tree, canvas, l, &c, &why, &rf) && why != nullptr && !rf);
    f.put<uint16_t>(tree + l.tree_count, 3);
    // a zoom out of range is refused
    f.put<float>(canvas + l.zoom, 0.0f);
    CHECK(!read_page(f, tree, canvas, l, &c, &why, &rf));

    CHECK(demanded(1000, 1000 + KILN_SKILLS_CANVAS_DEMAND_MS) && !demanded(1000, 1001 + KILN_SKILLS_CANVAS_DEMAND_MS));
    CHECK(!demanded(0, 5) && !demanded(10, 5));

    // review-gel-skilltree: a bad walk is a fault, never a long stall: a chain that loops is cut at Kiln's bound
    f.put<uintptr_t>(p.tree_e + l.entry_next, p.decoy_e);  // tree -> decoy -> tree -> ...
    CHECK(find_block(f, p.sys, l.tree_hash, l.tree_size, l, &fault) == 0 && fault);
    f.put<uintptr_t>(p.tree_e + l.entry_next, 0);
    CHECK(find_block(f, p.sys, l.tree_hash, l.tree_size, l, &fault) == p.tree() && !fault);
    // a read that fails while copying is a fault; a number out of range is not
    f.put<float>(canvas + l.zoom, 0.5f);
    bool read_fault = true;
    CHECK(read_page(f, tree, canvas, l, &c, &why, &read_fault) && !read_fault);
    f.poison_lo = p.nodes + 0x200, f.poison_hi = p.nodes + 0x210;  // the third node's record
    // An expanded snapshot already has every node. Its proxy records must not be read again.
    c.nodes.resize(264);
    CHECK(read_page(f, tree, canvas, l, &c, &why, &read_fault, true) && !read_fault && c.view.nodes == 264);
    CHECK(!read_page(f, tree, canvas, l, &c, &why, &read_fault) && read_fault);
    f.poison_lo = f.poison_hi = 0;
    f.put<float>(canvas + l.zoom, 0.0f);
    CHECK(!read_page(f, tree, canvas, l, &c, &why, &read_fault) && !read_fault);
    f.put<float>(canvas + l.zoom, 0.5f);
    // the glide writes only into a canvas block the store lists now: one unlinked from the store (its header kept, as a
    // freed block's can be) is not written
    CHECK(listed(f, p.sys, canvas, l.canvas_hash, l.canvas_size, l, &fault) && !fault);
    f.put<uintptr_t>(p.heads + 24, 0);
    CHECK(!listed(f, p.sys, canvas, l.canvas_hash, l.canvas_size, l, &fault) && !fault);
    CHECK(canvas_of(f, tree, l) == canvas);  // the header alone still says canvas
    f.put<uintptr_t>(p.heads + 24, p.canvas_e);
    // the canvas block's size (Find's 0x248, a fixed sigdb value) is checked against the store on each build: the store
    // listing the canvas's hash only at another size is a refusal (with the size), not a miss
    PageBlocks pb = page_blocks(f, p.sys, l, &fault);
    CHECK(!fault && pb.tree == p.tree() && pb.canvas_measured && pb.canvas_other_size == 0);
    f.put<uint32_t>(p.canvas_r + l.record_size, 0x250);
    pb = page_blocks(f, p.sys, l, &fault);
    CHECK(!fault && pb.tree == p.tree() && !pb.canvas_measured && pb.canvas_other_size == 0x250);
    CHECK(canvas_of(f, tree, l) == 0);
    f.put<uint32_t>(p.canvas_r + l.record_size, 0x248);
    // a glide not applied within the wait is dropped
    CHECK(!glide_expired(1000, 1000 + KILN_SKILLS_CANVAS_GLIDE_WAIT_MS) && glide_expired(1000, 1001 + KILN_SKILLS_CANVAS_GLIDE_WAIT_MS));

    std::printf("skills canvas: %d checks, %d failed\n", g_checks, g_failed);
    return g_failed ? 1 : 0;
}
