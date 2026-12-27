// SPDX-License-Identifier: MIT
// kiln.ui.gamehud's HUD parts without the game (src/services/ui_gamehud_parts_core.h): the part table and the lookup of a
// scope by its name hash, the edits and their validation, the snapshot box, the tracker, the position write, the scale maths
// and the balanced push and pop on a fake drawing context, and the engine's detours' bodies against fake scopes, nodes and
// layers. Ported from EMF's HUD editor tests (MIT, EMF contributors: tests/test_hud_elements.cpp, test_hud_snapshot.cpp,
// test_hud_scale.cpp, test_hud_hook.cpp). Run by test-ui-gamehud.sh.
// The layout below is a test vector in the shape sigdb gives (sigdb/symbols/client.d/ui-game-hud-parts.json on 27234833); the
// fakes are laid out with it, so a layout that moved would fail the tests the way it would fail in the game.
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

#include "ui_gamehud_parts_core.h"

namespace pt = kiln::uivalues::gamehud::parts;

static int g_failed = 0;
#define CHECK(c)                                                              \
    do {                                                                      \
        if (!(c)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d %s\n", __FILE__, __LINE__, #c); \
            ++g_failed;                                                       \
        }                                                                     \
    } while (0)
static bool near(float a, float b, float eps = 1e-3f) { return std::fabs(a - b) <= eps; }

// ---- the layout and the fake game ----

static pt::Layout layout() {
    pt::Layout l;
    l.scope_node = 0x08, l.scope_outline = 0x20;
    l.node_pos = 0x70, l.node_rect = 0x114, l.node_owner = 0x50, l.owner_ctx = 0x18;
    l.ctx_kind = 0x08, l.ctx_kind_draw = 4, l.ctx_draw_list = 0x6ce0, l.ctx_clip = 0x21d0;
    l.ctx_xforms = 0x21e0, l.ctx_xform_index = 0x4208, l.ctx_xform_count = 0x4210, l.xform_entry = 16;
    l.dl_xform_index = 0x3522c, l.dl_xform_flag = 0x352d2;
    return l;
}

template <class T>
static void put(uint8_t* mem, size_t off, T v) {
    std::memcpy(mem + off, &v, sizeof v);
}
template <class T>
static T get(const uint8_t* mem, size_t off) {
    T v;
    std::memcpy(&v, mem + off, sizeof v);
    return v;
}
static uintptr_t addr(const void* p) { return reinterpret_cast<uintptr_t>(p); }

// The memory the engine may touch: the fakes register their blocks, anything else faults (reads and writes return false).
struct Range {
    uintptr_t lo, hi;
};
static std::vector<Range> g_ranges;
static int g_writes = 0, g_reads = 0;
static bool g_write_fails = false;
static uintptr_t g_read_fails_at = 0;  // a read that starts here fails (0: none)
static void allow(const void* p, size_t n) { g_ranges.push_back({addr(p), addr(p) + n}); }
static bool inside(uintptr_t at, size_t n) {
    for (const Range& r : g_ranges)
        if (at >= r.lo && at + n <= r.hi && at + n >= at) return true;
    return false;
}
static bool fake_read(void* dst, uintptr_t src, size_t n) {
    ++g_reads;
    if (!inside(src, n) || (g_read_fails_at && src == g_read_fails_at)) return false;
    std::memcpy(dst, reinterpret_cast<const void*>(src), n);
    return true;
}
static bool fake_write(uintptr_t dst, const void* src, size_t n) {
    if (g_write_fails || !inside(dst, n)) return false;
    std::memcpy(reinterpret_cast<void*>(dst), src, n);
    ++g_writes;
    return true;
}
static pt::Mem mem() { return pt::Mem{&fake_read, &fake_write}; }

struct Node {
    alignas(16) uint8_t scope[0x28]{};
    alignas(16) uint8_t node[0x170]{};
    Node() {
        put<uint8_t*>(scope, 0x08, node);
        allow(scope, sizeof scope);
        allow(node, sizeof node);
    }
    void set_pos(float x, float y) {
        put<float>(node, 0x70, x);
        put<float>(node, 0x74, y);
    }
    float x() const { return get<float>(node, 0x70); }
    float y() const { return get<float>(node, 0x74); }
    void set_rect(float x, float y, float w, float h) {
        put<float>(node, 0x114, x);
        put<float>(node, 0x118, y);
        put<float>(node, 0x11c, w);
        put<float>(node, 0x120, h);
    }
    uintptr_t s() const { return addr(scope); }
    uintptr_t n() const { return addr(node); }
};

// A fake drawing context with a transform stack, shared by the nodes that point at it.
struct Layer {
    std::vector<uint8_t> owner = std::vector<uint8_t>(0x20), ctx = std::vector<uint8_t>(0x6ce8),
                         dl = std::vector<uint8_t>(0x352d8);
    float table[16 * 4] = {};
    uint16_t index[16] = {};
    int pushes = 0, pops = 0;
    bool push_ok = true, pop_ok = true;
    Layer() {
        put<uint8_t*>(owner.data(), 0x18, ctx.data());
        put<int>(ctx.data(), 0x08, 4);
        put<uint8_t*>(ctx.data(), 0x6ce0, dl.data());
        put<uint8_t*>(ctx.data(), 0x21e0, reinterpret_cast<uint8_t*>(table));
        put<uint8_t*>(ctx.data(), 0x4208, reinterpret_cast<uint8_t*>(index));
        set_count(0);
        set_clip(0, 0, 2084, 1080);
        allow(owner.data(), owner.size());
        allow(ctx.data(), ctx.size());
        allow(dl.data(), dl.size());
        allow(table, sizeof table);
        allow(index, sizeof index);
    }
    void attach(Node& n) { put<uint8_t*>(n.node, 0x50, owner.data()); }
    uintptr_t l() { return addr(ctx.data()); }
    void set_count(uint64_t c) { put<uint64_t>(ctx.data(), 0x4210, c); }
    uint64_t count() const { return get<uint64_t>(ctx.data(), 0x4210); }
    void set_clip(float x, float y, float w, float h) {
        put<float>(ctx.data(), 0x21d0, x);
        put<float>(ctx.data(), 0x21d4, y);
        put<float>(ctx.data(), 0x21d8, w);
        put<float>(ctx.data(), 0x21dc, h);
    }
};
static Layer* g_layer = nullptr;
static float g_last[3] = {};
static bool fake_push(uintptr_t, const float* xf) {
    Layer& l = *g_layer;
    if (!l.push_ok) return false;
    ++l.pushes;
    std::memcpy(g_last, xf, sizeof g_last);
    const uint64_t c = l.count();
    l.table[c * 4] = xf[0];
    l.table[c * 4 + 1] = xf[1];
    l.table[c * 4 + 2] = xf[2];
    l.index[c] = static_cast<uint16_t>(c);
    l.set_count(c + 1);
    return true;
}
static bool fake_pop(uintptr_t) {
    if (!g_layer->pop_ok) return false;
    ++g_layer->pops;
    g_layer->set_count(g_layer->count() - 1);
    return true;
}

// Ranges of fixtures that are gone stay registered: a later fixture at the same address is allowed anyway, and one that is not
// registered (a null or tiny address) still faults.
static void begin() {
    g_writes = 0;
    g_reads = 0;
    g_write_fails = false;
    g_read_fails_at = 0;
    g_layer = nullptr;
}

// The game's name view of a scope.
struct Name {
    kiln::uivalues::gamehud::TextView v;
    explicit Name(const char* s) : v{s, std::strlen(s), pt::fnv1a64(s)} { allow(&v, sizeof v); }
    uintptr_t a() const { return addr(&v); }
};

static pt::Engine eng;

static void engine_start(bool scale, Layer* layer = nullptr) {
    begin();
    g_layer = layer;
    CHECK(eng.configure(layout(), scale, mem(), &fake_push, &fake_pop));
    eng.reset_for_tests();
}

static pt::EditSnapshot active() {
    pt::EditSnapshot s;
    s.active = true;
    return s;
}
static void set_edit(pt::EditSnapshot& s, uint32_t part, float dx, float dy, float scale = 1.0f, bool hidden = false,
                     bool outline = false) {
    pt::Edit& e = s.edits[part];
    e.dx = dx, e.dy = dy, e.scale = scale, e.hidden = hidden, e.outline = outline, e.set = true;
}
static void open(Node& n, const char* scope, const pt::EditSnapshot* snap) {
    const Name name(scope);
    eng.after_open(n.s(), name.a(), snap);
}
static void close(Node& n, const pt::EditSnapshot* snap) {
    eng.before_close(n.s(), snap);
    eng.after_close(n.s(), false);
}

// ---- the parts ----

static void parts_tests() {
    struct Want {
        const char* id;
        const char* scope;
        uint64_t hash;
    };
    static const Want want[14] = {
        {"vitals", "playerStatusParent", 0x9f1a106062b445daull},
        {"buffs", "buffRow", 0xf6702000f3cbf708ull},
        {"hotbar", "doActionbar", 0x9a6bf8b3c5398fefull},
        {"compass", "compassSurvivalMeterParent", 0x83bfdc61be393b46ull},
        {"shroud", "meterParent", 0x472441c51dfafc7aull},
        {"quests", "journalInfo", 0x79a4e6796eec43c4ull},
        {"oxygen", "headDiveAndGliderParent", 0x08f0ee8bd9c41503ull},
        {"loot", "lootLogRoot", 0xf34e480c4ddd9f3bull},
        {"boss", "bossRoot", 0x02e4ad95c4fdaefcull},
        {"crosshair", "crosshairAligner", 0x44025f49f07e2d1full},
        {"chat", "chatParent", 0x87399c5422eeef43ull},
        {"notifications", "notificationParent", 0x0c18cac4b1d25126ull},
        {"multitool", "multiToolRoot", 0xb17f70bc4de3e8acull},
        {"stamina_ring", "floatingResourceWidgetRoot", 0xf85144829c77c063ull},
    };
    CHECK(pt::fnv1a64("") == 0xcbf29ce484222325ull);
    CHECK(pt::fnv1a64("doHudCompass()") == 0xb75c8a3e7955cdd4ull);
    CHECK(pt::fnv1a64("doBasicProgressBar()") == 0xb37b692b58e08ab5ull);
    static_assert(pt::fnv1a64("playerStatusParent") == 0x9f1a106062b445daull);
    static_assert(pt::fnv1a64("floatingResourceWidgetRoot") == 0xf85144829c77c063ull);
    CHECK(pt::fnv1a64("doPlayStateUi()") == 0xf5139eefe5b90316ull);
    CHECK(pt::kUiSpaceHash == 0xf5139eefe5b90316ull);
    CHECK(pt::kParts.size() == 14 && KILN_UI_GAMEHUD_PART_COUNT == 14);
    for (size_t i = 0; i < 14; ++i) {
        CHECK(std::string(pt::kParts[i].id) == want[i].id);
        CHECK(std::string(pt::kParts[i].scope) == want[i].scope);
        CHECK(pt::kParts[i].hash == want[i].hash);
        CHECK(pt::find_scope(pt::kParts[i].hash) == static_cast<int>(i));
    }
    // the ids of the header, in the table's order
    CHECK(KILN_UI_GAMEHUD_PART_VITALS == 0 && KILN_UI_GAMEHUD_PART_BUFFS == 1 && KILN_UI_GAMEHUD_PART_HOTBAR == 2 &&
          KILN_UI_GAMEHUD_PART_COMPASS == 3 && KILN_UI_GAMEHUD_PART_SHROUD == 4 && KILN_UI_GAMEHUD_PART_QUESTS == 5 &&
          KILN_UI_GAMEHUD_PART_OXYGEN == 6 && KILN_UI_GAMEHUD_PART_LOOT == 7 && KILN_UI_GAMEHUD_PART_BOSS == 8 &&
          KILN_UI_GAMEHUD_PART_CROSSHAIR == 9 && KILN_UI_GAMEHUD_PART_CHAT == 10 && KILN_UI_GAMEHUD_PART_NOTIFICATIONS == 11 &&
          KILN_UI_GAMEHUD_PART_MULTITOOL == 12 && KILN_UI_GAMEHUD_PART_STAMINA_RING == 13);
    CHECK(pt::find_scope(pt::kUiSpaceHash) == pt::kUiSpace);
    // the play HUD's home of the hotbar and of the oxygen meter inside it; the menu screens' scopes are nothing to Kiln
    CHECK(pt::kHomes.size() == 1 && std::string(pt::kHomes[0].scope) == "doActionbarHudLayer()" &&
          pt::kHomes[0].hash == 0x13f452c88fc6561eull);
    CHECK(pt::find_scope(0x13f452c88fc6561eull) == pt::home_scope(pt::kActionbarHome) && pt::home_scope(0) < pt::kUiSpace);
    for (size_t i = 0; i < 14; ++i)
        CHECK(pt::kParts[i].home == (i == KILN_UI_GAMEHUD_PART_HOTBAR || i == KILN_UI_GAMEHUD_PART_OXYGEN ? pt::kActionbarHome
                                                                                                          : pt::kNoHome));
    CHECK(pt::find_scope(pt::fnv1a64("backpackRoot")) == pt::kNoPart && pt::find_scope(pt::fnv1a64("actionbarContainer")) == pt::kNoPart);
    CHECK(pt::find_scope(pt::fnv1a64("vitalBars")) == pt::kNoPart);
    CHECK(pt::find_scope(0) == pt::kNoPart);
    CHECK(pt::find_scope(pt::kParts[0].hash ^ 0x100000000ull) == pt::kNoPart);  // same low bits, another hash
}

// ---- the edits ----

static KilnUiGameHudPartEdit edit(uint32_t id, float dx, float dy, float scale = 1.0f, uint32_t flags = 0) {
    KilnUiGameHudPartEdit e{};
    e.id = id, e.flags = flags, e.dx = dx, e.dy = dy, e.scale = scale;
    return e;
}

static void edit_tests() {
    pt::EditSnapshot s;
    KilnUiGameHudPartEdit ok[2] = {edit(0, 10, -5, 1.5f), edit(2, 0, 0, 1.0f, KILN_UI_GAMEHUD_PART_HIDDEN | KILN_UI_GAMEHUD_PART_OUTLINE)};
    CHECK(pt::validate_edits(ok, 2, true, &s) == KILN_OK);
    CHECK(s.active && s.edits[0].set && s.edits[0].dx == 10 && s.edits[0].dy == -5 && s.edits[0].scale == 1.5f);
    CHECK(!s.edits[0].hidden && !s.edits[0].outline && s.edits[0].edited());
    CHECK(s.edits[2].hidden && s.edits[2].outline && s.edits[2].edited());
    CHECK(!s.edits[1].set && !s.edits[1].edited());
    CHECK(pt::validate_edits(nullptr, 0, true, &s) == KILN_OK && !s.active);  // none: every part as the game has it
    CHECK(pt::validate_edits(ok, 2, false, &s) == KILN_OK && s.edits[0].scale == 1.0f);  // scale not ready: applied as 1
    KilnUiGameHudPartEdit outline = edit(3, 0, 0, 1.0f, KILN_UI_GAMEHUD_PART_OUTLINE);
    CHECK(pt::validate_edits(&outline, 1, true, &s) == KILN_OK && s.edits[3].set && !s.edits[3].edited());  // an outline alone

    CHECK(pt::validate_edits(nullptr, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(pt::validate_edits(ok, 1, true, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    KilnUiGameHudPartEdit bad[2];
    bad[0] = edit(14, 0, 0);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);  // unknown id
    bad[0] = edit(4, 0, 0);
    bad[1] = edit(4, 1, 1);
    CHECK(pt::validate_edits(bad, 2, true, &s) == KILN_ERR_INVALID_ARGUMENT);  // twice
    bad[0] = edit(1, NAN, 0);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);
    bad[0] = edit(1, 0, INFINITY);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);
    bad[0] = edit(1, 0, 0, NAN);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);
    bad[0] = edit(1, 4000.0f, -4000.0f);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_OK);  // the bounds are in
    bad[0] = edit(1, 4000.5f, 0);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);
    bad[0] = edit(1, 0, -4001.0f);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);
    bad[0] = edit(1, 0, 0, 0.5f);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_OK);
    bad[0] = edit(1, 0, 0, 2.0f);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_OK);
    bad[0] = edit(1, 0, 0, 0.49f);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);
    bad[0] = edit(1, 0, 0, 2.01f);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);
    bad[0] = edit(1, 0, 0, 0.0f);
    CHECK(pt::validate_edits(bad, 1, false, &s) == KILN_ERR_INVALID_ARGUMENT);  // out of range even where scale is off
    bad[0] = edit(1, 0, 0, 1.0f, 4);
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);  // unknown flag
    bad[0] = edit(1, 0, 0);
    bad[0].reserved = 1;
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT);
    KilnUiGameHudPartEdit many[15];
    for (uint32_t i = 0; i < 15; ++i) many[i] = edit(i % 14, 0, 0);
    CHECK(pt::validate_edits(many, 15, true, &s) == KILN_ERR_INVALID_ARGUMENT);  // more than the parts
    KilnUiGameHudPartEdit all[14];
    for (uint32_t i = 0; i < 14; ++i) all[i] = edit(i, 1, 1);
    CHECK(pt::validate_edits(all, 14, true, &s) == KILN_OK);
    // nothing was kept by a refusal: the output is what the last good call wrote
    CHECK(pt::validate_edits(bad, 1, true, &s) == KILN_ERR_INVALID_ARGUMENT && s.edits[13].set);
}

// ---- the snapshot box ----

struct Pair {
    uint64_t a = 0, b = 0;
    uint64_t pad[32] = {};
};
struct Counted {
    static inline int live = 0;
    uint64_t v = 0;
    Counted() { ++live; }
    Counted(const Counted& o) : v(o.v) { ++live; }
    Counted& operator=(const Counted&) = default;
    ~Counted() { --live; }
};

static void box_tests() {
    pt::EditSnapshot first;
    first.serial = 7;
    pt::SnapshotBox<pt::EditSnapshot> box(first);
    CHECK(box.current() && box.current()->serial == 7 && !box.current()->active);
    pt::EditSnapshot next;
    next.active = true;
    next.serial = 8;
    next.edits[2].scale = 1.5f;
    box.publish(next, 10);
    CHECK(box.current()->serial == 8 && box.current()->active && box.current()->edits[2].scale == 1.5f);

    pt::SnapshotBox<pt::EditSnapshot> grace;
    const pt::EditSnapshot* old = grace.current();
    pt::EditSnapshot n1;
    n1.serial = 1;
    grace.publish(n1, 1000);
    CHECK(grace.current()->serial == 1 && old->serial == 0 && grace.retired() == 1);  // the old one is still readable
    CHECK(grace.collect(2999) == 1);
    CHECK(grace.collect(3000) == 0 && grace.retired() == 0);

    pt::SnapshotBox<pt::EditSnapshot> three;
    pt::EditSnapshot s;
    s.serial = 1;
    three.publish(s, 0);
    s.serial = 2;
    three.publish(s, 1000);
    CHECK(three.retired() == 2);
    s.serial = 3;
    three.publish(s, 2500);  // the first retired at 0 is 2500 ms old: freed; the one from 1000 stays
    CHECK(three.retired() == 2);
    CHECK(three.collect(10000) == 0);

    pt::SnapshotBox<Pair> reader;
    std::atomic<bool> done{false}, torn{false};
    std::thread t([&] {
        while (!done.load(std::memory_order_acquire)) {
            const Pair* p = reader.current();
            if (p->a != p->b) torn.store(true);
        }
    });
    for (uint64_t i = 1; i <= 20000; ++i) {
        Pair p;
        p.a = p.b = i;
        reader.publish(p, 0);  // every retired snapshot is "published at 0", so none is freed before the grace
    }
    done.store(true, std::memory_order_release);
    t.join();
    CHECK(!torn.load());
    CHECK(reader.collect(pt::SnapshotBox<Pair>::kGraceMs) == 0);

    Counted::live = 0;
    {
        pt::SnapshotBox<Counted> c;
        Counted v;
        v.v = 1;
        c.publish(v, 0);
        c.publish(v, 0);
        c.publish(v, 0);
        CHECK(c.retired() == 3 && Counted::live >= 4);
    }
    CHECK(Counted::live == 0);
}

// ---- the layout, the tracker and the position ----

static void layout_tests() {
    pt::Layout l = layout();
    CHECK(pt::fits_move(l) && pt::fits_scale(l));
    pt::Layout m = l;
    m.scope_outline = m.scope_node + 4;  // inside the node pointer
    CHECK(!pt::fits_move(m));
    m = l;
    m.node_pos = m.node_rect + 8;
    CHECK(!pt::fits_move(m));
    m = l;
    m.node_pos = 0;
    CHECK(!pt::fits_move(m));
    m = l;
    m.node_rect = 0x200000;
    CHECK(!pt::fits_move(m));
    m = l;
    m.ctx_xform_count = m.ctx_xform_index + 4;
    CHECK(!pt::fits_scale(m));
    m = l;
    m.ctx_kind_draw = 0x100;
    CHECK(!pt::fits_scale(m));
    m = l;
    m.xform_entry = 8;  // too small for scale, tx and ty
    CHECK(!pt::fits_scale(m));
    m = l;
    m.xform_entry = 18;
    CHECK(!pt::fits_scale(m));
    m = l;
    m.dl_xform_flag = m.dl_xform_index + 1;
    CHECK(!pt::fits_scale(m));
    m = l;
    m.node_owner = m.node_rect + 4;
    CHECK(!pt::fits_scale(m));
    m = l;
    m.owner_ctx = 0;
    CHECK(!pt::fits_scale(m));
    CHECK(pt::fits_move(m));  // moving needs none of them
    pt::Engine e;
    m = l;
    m.node_pos = 0;
    CHECK(!e.configure(m, false, mem(), nullptr, nullptr));
    CHECK(!e.on());
    CHECK(!e.configure(l, false, pt::Mem{}, nullptr, nullptr));
    CHECK(e.configure(l, true, mem(), &fake_push, nullptr) && e.on() && !e.scale_configured());  // no pop: no scale
    CHECK(e.configure(l, true, mem(), &fake_push, &fake_pop) && e.scale_configured() && e.scale_on());
    CHECK(e.configure(l, false, mem(), &fake_push, &fake_pop) && !e.scale_configured() && !e.scale_on() && e.on());
}

static void tracker_tests() {
    pt::ScopeTracker t;
    pt::OpenScope a{1, 11, 0, {}}, b{2, 12, 5, {}};
    t.opened(a);
    t.opened(b);
    CHECK(t.depth() == 2);
    auto cb = t.closed(2, 12);
    CHECK(cb.found && cb.scope.part == 5);
    auto ca = t.closed(1, 11);
    CHECK(ca.found && ca.scope.part == 0 && t.depth() == 0);

    // inside: an open entry of a home (or part) at any depth
    t.opened({3, 13, pt::home_scope(0), {}});
    t.opened({4, 14, 2, {}});
    CHECK(t.inside(pt::home_scope(0)) && t.inside(2) && !t.inside(6) && !t.inside(pt::home_scope(1)));
    CHECK(t.closed(3, 13).found && t.depth() == 0 && !t.inside(pt::home_scope(0)));

    // an open that never closed is dropped, and reported, when an outer scope closes
    t.opened({1, 11, 0, {}});
    t.opened({2, 12, 1, {0x1000, 3, true}});
    auto c = t.closed(1, 11);
    CHECK(c.found && c.dropped_count == 1 && c.dropped[0].push.pushed && c.dropped[0].part == 1 && t.depth() == 0);

    // the same scope address with another node is not tracked; unmanaged closes do nothing
    t.opened({1, 11, 0, {}});
    CHECK(!t.closed(1, 99).found);
    CHECK(!t.closed(77, 11).found);
    CHECK(t.depth() == 1 && t.closed(1, 11).found);

    // full at 32
    t.clear();
    for (int i = 0; i < pt::ScopeTracker::kDepth; ++i) {
        CHECK(t.has_room());
        t.opened({static_cast<uintptr_t>(100 + i), static_cast<uintptr_t>(200 + i), i, {}});
    }
    CHECK(!t.has_room());
    t.opened({999, 999, 99, {}});  // ignored
    CHECK(t.depth() == pt::ScopeTracker::kDepth);
}

static void position_tests() {
    begin();
    Node n;
    pt::WroteGuard g;
    const pt::Mem m = mem();
    n.set_pos(20, 20);
    CHECK(pt::apply_position(m, n.n(), 0x70, 10, -5, false, g) == pt::Pos::Wrote);
    CHECK(n.x() == 30.0f && n.y() == 15.0f);
    CHECK(pt::apply_position(m, n.n(), 0x70, 10, -5, false, g) == pt::Pos::Unchanged);  // the game has not reset the inputs
    CHECK(n.x() == 30.0f && n.y() == 15.0f);
    n.set_pos(20, 20);  // the game resets the inputs
    CHECK(pt::apply_position(m, n.n(), 0x70, 10, -5, false, g) == pt::Pos::Wrote);
    CHECK(n.x() == 30.0f && n.y() == 15.0f);

    // hidden: 20000 up and left
    pt::WroteGuard h;
    n.set_pos(20, 20);
    CHECK(pt::apply_position(m, n.n(), 0x70, 0, 0, true, h) == pt::Pos::Wrote);
    CHECK(n.x() == -19980.0f && n.y() == -19980.0f);

    // a default edit writes nothing and clears the guard
    pt::WroteGuard d;
    n.set_pos(20, 20);
    CHECK(pt::apply_position(m, n.n(), 0x70, 5, 5, false, d) == pt::Pos::Wrote && d.valid);
    n.set_pos(20, 20);
    CHECK(pt::apply_position(m, n.n(), 0x70, 0, 0, false, d) == pt::Pos::Unchanged && !d.valid);
    CHECK(n.x() == 20.0f && n.y() == 20.0f);

    // another node is never skipped
    Node a, b;
    pt::WroteGuard k;
    a.set_pos(20, 20);
    b.set_pos(20, 20);
    CHECK(pt::apply_position(m, a.n(), 0x70, 10, 10, false, k) == pt::Pos::Wrote);
    CHECK(pt::apply_position(m, b.n(), 0x70, 10, 10, false, k) == pt::Pos::Wrote && b.x() == 30.0f);

    // memory that cannot be read or written is a fault, not a crash
    pt::WroteGuard f;
    CHECK(pt::apply_position(m, 0x10, 0x70, 1, 1, false, f) == pt::Pos::Fault);
    g_write_fails = true;
    n.set_pos(20, 20);
    CHECK(pt::apply_position(m, n.n(), 0x70, 1, 1, false, f) == pt::Pos::Fault && n.x() == 20.0f);
}

// ---- the scale ----

static void maths_tests() {
    const float area[4] = {0, 0, 2084, 1080};
    const float vitals[4] = {20, 20, 341.5f, 187.8f}, compass[4] = {786.1f, 20, 512, 68};
    const float hotbar[4] = {717.1f, 813.4f, 650, 266.6f}, quests[4] = {1489.2f, 0, 595, 123.1f};
    CHECK(pt::auto_anchor(vitals, area).ax == 0.0f && pt::auto_anchor(vitals, area).ay == 0.0f);
    CHECK(pt::auto_anchor(compass, area).ax == 0.5f && pt::auto_anchor(compass, area).ay == 0.0f);
    CHECK(pt::auto_anchor(hotbar, area).ax == 0.5f && pt::auto_anchor(hotbar, area).ay == 1.0f);
    CHECK(pt::auto_anchor(quests, area).ax == 1.0f && pt::auto_anchor(quests, area).ay == 0.0f);
    const float none[4] = {0, 0, 0, 0}, nan[4] = {NAN, 0, 2084, 1080};
    CHECK(pt::auto_anchor(vitals, none).ax == 0.5f && pt::auto_anchor(vitals, none).ay == 0.5f);
    CHECK(pt::auto_anchor(vitals, nan).ax == 0.5f && pt::auto_anchor(vitals, nan).ay == 0.5f);

    float ox = 0, oy = 0;
    pt::anchor_point(vitals, {0, 0}, &ox, &oy);
    CHECK(near(ox, 20.0f) && near(oy, 20.0f));
    pt::anchor_point(hotbar, {0.5f, 1.0f}, &ox, &oy);
    CHECK(near(ox, 1042.1f) && near(oy, 1080.0f));

    pt::Xform a = pt::scaled_about({1, 0, 0}, 1.5f, 20, 20);
    CHECK(near(a.scale, 1.5f) && near(a.tx, -10.0f) && near(a.ty, -10.0f));
    pt::Xform b = pt::scaled_about({1, 0, 0}, 0.75f, 1042.1f, 1080);
    CHECK(near(b.scale, 0.75f) && near(b.tx, 260.525f) && near(b.ty, 270.0f));
    pt::Xform t = pt::scaled_about({2, 5, 7}, 0.75f, 100, 40);  // composes with a parent's transform
    CHECK(near(t.scale, 1.5f) && near(t.tx, 55.0f) && near(t.ty, 27.0f));
    CHECK(near(t.scale * 120 + t.tx, 235.0f) && near(t.scale * 60 + t.ty, 117.0f));

    CHECK(!pt::usable_top({0, 0, 0}) && !pt::usable_top({1, NAN, 0}) && !pt::usable_top({1, 0, INFINITY}) &&
          pt::usable_top({1.2f, 3, 4}));
    CHECK(pt::check_pop(5, 4) == pt::PopCheck::Pop);
    CHECK(pt::check_pop(4, 4) == pt::PopCheck::Mismatch);
    CHECK(pt::check_pop(6, 4) == pt::PopCheck::Mismatch);
}

// The cases both halves read (managed/tests/Kiln.Ui.Tests/GameHudPartsTests.cs mirrors this rule in GameHudPartsPlan).
static void pivot_vector_tests() {
    std::string path = __FILE__;
    path = path.substr(0, path.find_last_of("/\\") + 1) + "ui_gamehud_pivot_vectors.txt";
    FILE* f = std::fopen(path.c_str(), "r");
    CHECK(f != nullptr);
    if (!f) return;
    int cases = 0;
    char line[512];
    while (std::fgets(line, sizeof line, f)) {
        if (line[0] == '#' || line[0] == '\n' || line[0] == '\r') continue;
        float area[4] = {0, 0, 0, 0}, rect[4] = {}, s = 0, ax = 0, ay = 0, want[4] = {};
        const int n = std::sscanf(line, "%f %f %f %f %f %f %f -> %f %f %f %f %f %f", &area[2], &area[3], &rect[0], &rect[1],
                                  &rect[2], &rect[3], &s, &ax, &ay, &want[0], &want[1], &want[2], &want[3]);
        CHECK(n == 13);
        if (n != 13) continue;
        ++cases;
        const pt::Anchor a = pt::auto_anchor(rect, area);
        float ox = 0, oy = 0;
        pt::anchor_point(rect, a, &ox, &oy);
        const pt::Xform t = pt::scaled_about({1, 0, 0}, s, ox, oy);
        const bool ok = a.ax == ax && a.ay == ay && near(t.scale * rect[0] + t.tx, want[0], 1e-2f) &&
                        near(t.scale * rect[1] + t.ty, want[1], 1e-2f) && near(t.scale * rect[2], want[2], 1e-2f) &&
                        near(t.scale * rect[3], want[3], 1e-2f);
        if (!ok) std::fprintf(stderr, "pivot case: %s", line);
        CHECK(ok);
    }
    std::fclose(f);
    CHECK(cases >= 9);
}

static void layer_tests() {
    begin();
    Layer f;
    g_layer = &f;
    Node n;
    f.attach(n);
    CHECK(eng.configure(layout(), true, mem(), &fake_push, &fake_pop));
    eng.reset_for_tests();
    CHECK(eng.layer_of(n.n()) == f.l());
    put<int>(f.ctx.data(), 0x08, 3);
    CHECK(eng.layer_of(n.n()) == 0);  // not a drawing context
    put<int>(f.ctx.data(), 0x08, 4);
    put<uint8_t*>(f.ctx.data(), 0x6ce0, nullptr);
    CHECK(eng.layer_of(n.n()) == 0);  // no draw list
    put<uint8_t*>(f.ctx.data(), 0x6ce0, f.dl.data());
    put<uint8_t*>(f.owner.data(), 0x18, nullptr);
    CHECK(eng.layer_of(n.n()) == 0);
    put<uint8_t*>(n.node, 0x50, nullptr);
    CHECK(eng.layer_of(n.n()) == 0);
    CHECK(eng.layer_of(0) == 0);
    CHECK(eng.on());  // nothing above is a fault: a missing pointer is an answer

    f.attach(n);
    put<uint8_t*>(f.owner.data(), 0x18, f.ctx.data());
    pt::Xform top;
    uint64_t depth = 99;
    CHECK(eng.read_top(f.l(), &top, &depth) && top.scale == 1.0f && top.tx == 0 && top.ty == 0 && depth == 0);
    f.set_count(2);
    f.index[0] = 0;
    f.index[1] = 1;
    f.table[4] = 1.25f;
    f.table[5] = 3;
    f.table[6] = 4;
    CHECK(eng.read_top(f.l(), &top, &depth) && top.scale == 1.25f && top.tx == 3.0f && top.ty == 4.0f && depth == 2);
    f.table[4] = 0;
    CHECK(!eng.read_top(f.l(), &top, &depth));  // the top has scale 0
    CHECK(eng.on());

    put<uint16_t>(f.dl.data(), 0x3522c, 5);
    put<uint8_t>(f.dl.data(), 0x352d2, 1);
    eng.clear_emptied_index(f.l());
    CHECK(get<uint16_t>(f.dl.data(), 0x3522c) == 0 && get<uint8_t>(f.dl.data(), 0x352d2) == 0);
}

static void scale_tests() {
    {  // one push, one pop, balanced
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        put<uint16_t>(f.dl.data(), 0x3522c, 3);
        put<uint8_t>(f.dl.data(), 0x352d2, 1);
        const pt::ScalePush p = eng.scale_open(n.n(), 1.5f);
        CHECK(p.pushed && p.depth == 0 && p.layer == f.l() && f.pushes == 1);
        CHECK(near(g_last[0], 1.5f) && near(g_last[1], -10.0f) && near(g_last[2], -10.0f) && f.count() == 1);
        eng.scale_close(p);
        CHECK(f.pops == 1 && f.count() == 0);
        CHECK(get<uint16_t>(f.dl.data(), 0x3522c) == 0 && get<uint8_t>(f.dl.data(), 0x352d2) == 0);
        CHECK(!eng.scale_turned_off() && eng.pushes() == 1 && eng.pops() == 1 && eng.mismatches() == 0);
    }
    {  // a child inside a scaled parent pushes on top of the parent's transform
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        const pt::ScalePush parent = eng.scale_open(n.n(), 2.0f);
        CHECK(parent.pushed);
        n.set_rect(100, 40, 40, 40);
        const pt::ScalePush child = eng.scale_open(n.n(), 0.5f);
        CHECK(child.pushed && child.depth == 1 && near(g_last[0], 1.0f));
        eng.scale_close(child);
        eng.scale_close(parent);
        CHECK(f.count() == 0 && eng.pops() == 2);
    }
    {  // a stack not exactly one above is never popped; scale turns off for the session
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        const pt::ScalePush p = eng.scale_open(n.n(), 1.5f);
        CHECK(p.pushed);
        f.set_count(f.count() + 1);  // someone else pushed
        eng.scale_close(p);
        CHECK(f.pops == 0 && eng.scale_turned_off() && eng.mismatches() == 1 && !eng.scale_on());
        CHECK(eng.on());  // moving and hiding go on
        CHECK(eng.take_notice() == 2 && eng.take_notice() == 0);
        f.set_count(0);
        CHECK(!eng.scale_open(n.n(), 1.5f).pushed);
    }
    {  // no push for scale 1, out of range, without a UI layer, or with an unusable rectangle or top
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        CHECK(!eng.scale_open(n.n(), 1.0f).pushed && !eng.scale_open(n.n(), 0.49f).pushed &&
              !eng.scale_open(n.n(), 2.01f).pushed && !eng.scale_open(n.n(), NAN).pushed);
        CHECK(f.pushes == 0);
        put<int>(f.ctx.data(), 0x08, 3);
        CHECK(!eng.scale_open(n.n(), 1.5f).pushed);
        put<int>(f.ctx.data(), 0x08, 4);
        n.set_rect(NAN, 0, 10, 10);
        CHECK(!eng.scale_open(n.n(), 1.5f).pushed);
        n.set_rect(20, 20, 341.5f, 187.8f);
        f.set_count(1);
        f.table[0] = 0;  // the top has scale 0
        CHECK(!eng.scale_open(n.n(), 1.5f).pushed);
        f.table[0] = 1;
        CHECK(f.pushes == 0 && eng.scale_open(n.n(), 1.5f).pushed);
        CHECK(eng.on());
    }
    {  // scale not configured: nothing pushed
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(false, &f);
        CHECK(!eng.scale_open(n.n(), 1.5f).pushed && f.pushes == 0);
    }
    {  // nothing pushed, nothing done; a lost push turns scale off
        Layer f;
        engine_start(true, &f);
        eng.scale_close(pt::ScalePush{});
        CHECK(f.pops == 0 && !eng.scale_turned_off());
        eng.scale_lost(pt::ScalePush{});
        CHECK(!eng.scale_turned_off());
        eng.scale_lost(pt::ScalePush{f.l(), 0, true});
        CHECK(eng.scale_turned_off() && eng.mismatches() == 1);
    }
    {  // the game's push or pop refusing is a fault, not a crash
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        f.push_ok = false;
        CHECK(!eng.scale_open(n.n(), 1.5f).pushed && !eng.on() && eng.take_notice() == 1);
        f.push_ok = true;
        engine_start(true, &f);
        const pt::ScalePush p = eng.scale_open(n.n(), 1.5f);
        CHECK(p.pushed);
        f.pop_ok = false;
        eng.scale_close(p);
        CHECK(!eng.on() && eng.fault_code() == 1);
    }
}

// ---- the detours' bodies ----

static void engine_tests() {
    {  // a part is moved at close, outlined at open, its rectangle and the UI space are read; unmanaged scopes are untouched
        engine_start(false);
        CHECK(!eng.space_measured() && eng.space()[0] == 1920.0f && eng.space()[1] == 1080.0f);
        Node ui;
        ui.set_rect(0, 0, 2084.2f, 1080);
        open(ui, "doPlayStateUi()", nullptr);
        CHECK(eng.space_measured() && near(eng.space()[0], 2084.2f, 0.01f) && eng.space()[1] == 1080.0f);

        pt::EditSnapshot s = active();
        set_edit(s, 0, 208.42f, -54.0f, 1.0f, false, true);
        Node n;
        n.set_pos(20, 20);
        n.set_rect(20, 20, 341, 188);
        open(n, "playerStatusParent", &s);
        CHECK(get<uint8_t>(n.scope, 0x20) == 1);
        CHECK(eng.live(0).seen && !eng.live(0).drawn);
        close(n, &s);
        CHECK(near(n.x(), 228.42f) && near(n.y(), -34.0f));
        CHECK(eng.live(0).rect[2] == 341.0f && eng.live(0).rect[3] == 188.0f && eng.live(0).rect[0] == 20.0f);
        CHECK(pt::Engine::tracker().depth() == 0);

        // not active: untouched, nothing written
        pt::EditSnapshot off;
        Node m;
        m.set_pos(20, 20);
        open(m, "playerStatusParent", &off);
        CHECK(get<uint8_t>(m.scope, 0x20) == 0);
        close(m, &off);
        CHECK(m.x() == 20.0f);
        open(m, "playerStatusParent", nullptr);  // no snapshot at all
        close(m, nullptr);
        CHECK(m.x() == 20.0f);

        // active but not a part
        Node u;
        u.set_pos(20, 20);
        open(u, "vitalBars", &s);
        close(u, &s);
        CHECK(u.x() == 20.0f && get<uint8_t>(u.scope, 0x20) == 0 && pt::Engine::tracker().depth() == 0);
    }
    {  // the UI space follows the measured rect, the move is in UI units
        engine_start(false);
        Node ui;
        ui.set_rect(0, 0, 2084.2f, 1080);
        open(ui, "doPlayStateUi()", nullptr);
        ui.set_rect(0, 0, 2560, 1440);
        open(ui, "doPlayStateUi()", nullptr);
        CHECK(eng.space()[0] == 2560.0f && eng.space()[1] == 1440.0f);
        ui.set_rect(0, 0, NAN, 100);  // not a rectangle: the last one stays
        open(ui, "doPlayStateUi()", nullptr);
        CHECK(eng.space()[0] == 2560.0f);
        ui.set_rect(0, 0, 0, 100);
        open(ui, "doPlayStateUi()", nullptr);
        CHECK(eng.space()[0] == 2560.0f);
    }
    {  // the rectangle readers see is without Kiln's edit; the guard writes once per reset
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, 1, 100, 50);
        Node n;
        n.set_pos(30, 30);
        n.set_rect(30, 30, 200, 40);
        open(n, "buffRow", &s);
        close(n, &s);
        CHECK(n.x() == 130.0f && n.y() == 80.0f);
        CHECK(eng.live(1).rect[0] == 30.0f && eng.live(1).rect[1] == 30.0f);
        // the next frame: the game laid the node out where the edit put it, and reset the inputs
        n.set_rect(130, 80, 200, 40);
        n.set_pos(30, 30);
        open(n, "buffRow", &s);
        close(n, &s);
        CHECK(n.x() == 130.0f);
        CHECK(near(eng.live(1).rect[0], 30.0f) && near(eng.live(1).rect[1], 30.0f));  // 130 - 100, 80 - 50
        CHECK(eng.live(1).rect[2] == 200.0f);
        // not reset by the game: no second write
        open(n, "buffRow", &s);
        const int writes = g_writes;
        close(n, &s);
        CHECK(g_writes == writes && n.x() == 130.0f);
        // the edit goes: the layout still holds the old one for a frame, and the rectangle still comes out right
        pt::EditSnapshot none;
        n.set_pos(30, 30);
        open(n, "buffRow", &none);
        close(n, &none);
        CHECK(n.x() == 30.0f && near(eng.live(1).rect[0], 30.0f));
        n.set_rect(30, 30, 200, 40);
        open(n, "buffRow", &none);
        close(n, &none);
        CHECK(near(eng.live(1).rect[0], 30.0f));
        // hidden: the layout holds the shift, the reader's rectangle does not
        pt::EditSnapshot hid = active();
        set_edit(hid, 1, 0, 0, 1.0f, true);
        n.set_pos(30, 30);
        open(n, "buffRow", &hid);
        close(n, &hid);
        CHECK(n.x() == -19970.0f);
        n.set_rect(-19970, -19970, 200, 40);
        n.set_pos(30, 30);
        open(n, "buffRow", &hid);
        close(n, &hid);
        CHECK(near(eng.live(1).rect[0], 30.0f) && near(eng.live(1).rect[1], 30.0f));
    }
    {  // a part inside another reads its rectangle without the outer part's edit too (buffs inside vitals, shroud inside compass)
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 300, 200);                       // vitals moved
        set_edit(s, 3, 0, 0, 1.0f, true);               // compass hidden
        set_edit(s, 1, 10, 5);                          // buffs: edited itself, inside vitals
        Node outer, inner, outer2, inner2;
        auto frame = [&](float ox, float oy, float ix, float iy, float o2x, float o2y, float i2x, float i2y) {
            outer.set_pos(20, 20), inner.set_pos(20, 87.8f), outer2.set_pos(500, 20), inner2.set_pos(704, 56);
            outer.set_rect(ox, oy, 341, 188), inner.set_rect(ix, iy, 100, 40);
            outer2.set_rect(o2x, o2y, 512, 68), inner2.set_rect(i2x, i2y, 90, 30);
            open(outer, "playerStatusParent", &s);
            open(inner, "buffRow", &s);
            close(inner, &s);
            close(outer, &s);
            open(outer2, "compassSurvivalMeterParent", &s);
            open(inner2, "meterParent", &s);
            close(inner2, &s);
            close(outer2, &s);
        };
        frame(20, 20, 20, 87.8f, 500, 20, 704, 56);  // the first frame: nothing was written before
        CHECK(near(eng.live(1).rect[0], 20) && near(eng.live(1).rect[1], 87.8f));
        // the next frames: the layout holds last frame's offsets (vitals 300,200 and buffs' own 10,5; compass -20000)
        frame(320, 220, 330, 292.8f, 500 - 20000, 20 - 20000, 704 - 20000, 56 - 20000);
        CHECK(near(eng.live(0).rect[0], 20) && near(eng.live(0).rect[1], 20));
        CHECK(near(eng.live(1).rect[0], 20) && near(eng.live(1).rect[1], 87.8f));  // not 320.0, 287.8 (the outer's) nor 330, 292.8
        CHECK(near(eng.live(3).rect[0], 500) && near(eng.live(3).rect[1], 20));
        CHECK(near(eng.live(4).rect[0], 704) && near(eng.live(4).rect[1], 56));  // not -19296, -19944
        // only the outer is edited: the inner rectangle still has the outer's offset taken out
        pt::EditSnapshot only = active();
        set_edit(only, 0, 300, 200);
        s = only;
        frame(320, 220, 320, 287.8f, 500, 20, 704, 56);
        frame(320, 220, 320, 287.8f, 500, 20, 704, 56);
        CHECK(near(eng.live(1).rect[0], 20) && near(eng.live(1).rect[1], 87.8f));
        // an outer part that is not edited takes nothing out; an outer scale takes nothing out either
        engine_start(false);
        pt::EditSnapshot none = active();
        set_edit(none, 3, 0, 0, 1.0f, false);
        Node a, b;
        a.set_pos(1, 1), b.set_pos(1, 1);
        a.set_rect(0, 0, 100, 100), b.set_rect(704, 56, 90, 30);
        open(a, "compassSurvivalMeterParent", &none);
        open(b, "meterParent", &none);
        close(b, &none);
        close(a, &none);
        CHECK(near(eng.live(4).rect[0], 704) && near(eng.live(4).rect[1], 56));
    }
    {  // DRAWN: closed in the latest completed UI frame (the play HUD's hotbar: inside its home)
        engine_start(false);
        Node home, n;
        n.set_rect(1, 2, 3, 4);
        CHECK(!eng.live(2).seen && !eng.live(2).drawn);
        open(home, "doActionbarHudLayer()", nullptr);
        open(n, "doActionbar", nullptr);
        close(n, nullptr);
        close(home, nullptr);
        CHECK(eng.live(2).seen && !eng.live(2).drawn);  // the frame is not complete yet
        eng.frame_end();
        CHECK(eng.live(2).drawn && eng.frames() == 1);
        open(home, "doActionbarHudLayer()", nullptr);
        open(n, "doActionbar", nullptr);  // drawn again, mid-frame: still the last completed frame's too
        close(n, nullptr);
        close(home, nullptr);
        CHECK(eng.live(2).drawn);
        eng.frame_end();
        CHECK(eng.live(2).drawn);
        eng.frame_end();  // a frame without it
        CHECK(!eng.live(2).drawn && eng.live(2).seen);
        CHECK(!eng.live(14).seen && !eng.live(14).drawn);  // no play scope for the map edge
    }
    {  // a part with no snapshot entry is tracked and read, not written
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 5, 5);
        Node n;
        n.set_pos(20, 20);
        n.set_rect(20, 20, 10, 10);
        open(n, "chatParent", &s);  // chat has no edit
        close(n, &s);
        CHECK(n.x() == 20.0f && eng.live(10).rect[2] == 10.0f && g_writes == 0);
    }
    {  // a scaled part pushes at open and pops at close, once each
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 0, 0, 1.5f);
        open(n, "playerStatusParent", &s);
        CHECK(f.pushes == 1 && f.count() == 1);
        close(n, &s);
        CHECK(f.pops == 1 && f.count() == 0 && eng.mismatches() == 0);
    }
    {  // a hidden part, or scale 1, pushes nothing
        Layer f;
        Node n, b;
        f.attach(n);
        f.attach(b);
        n.set_rect(20, 20, 341.5f, 187.8f);
        b.set_rect(20, 20, 100, 50);
        engine_start(true, &f);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 0, 0, 1.5f, true);
        set_edit(s, 1, 3, 0, 1.0f);
        open(n, "playerStatusParent", &s);
        close(n, &s);
        open(b, "buffRow", &s);
        close(b, &s);
        CHECK(f.pushes == 0 && f.pops == 0);
    }
    {  // scale not configured: the edit's scale is no more than a number
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(false, &f);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 7, 0, 1.5f);
        n.set_pos(20, 20);
        open(n, "playerStatusParent", &s);
        close(n, &s);
        CHECK(f.pushes == 0 && n.x() == 27.0f);
    }
    {  // a pushed transform is popped even after the engine went off or the snapshot went away
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 0, 0, 1.5f);
        open(n, "playerStatusParent", &s);
        CHECK(f.pushes == 1);
        g_write_fails = true;
        pt::EditSnapshot s2 = active();
        set_edit(s2, 0, 9, 9, 1.5f);
        n.set_pos(20, 20);
        close(n, &s2);  // the position write fails: a fault, and the pop still happens
        CHECK(!eng.on() && f.pops == 1 && f.count() == 0);
        g_write_fails = false;
        // off: nothing new is tracked
        Node o;
        o.set_pos(20, 20);
        open(o, "playerStatusParent", &s);
        CHECK(pt::Engine::tracker().depth() == 0);
        close(o, &s);
        CHECK(o.x() == 20.0f && f.pushes == 1);
    }
    {  // an unmanaged close pops nothing
        Layer f;
        Node n, other;
        f.attach(n);
        f.attach(other);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 0, 0, 1.5f);
        open(n, "playerStatusParent", &s);
        open(other, "somethingElse", &s);
        close(other, &s);
        CHECK(f.pops == 0);
        close(n, &s);
        CHECK(f.pops == 1);
    }
    {  // an inner scaled scope that never closed turns scale off, and nothing extra is popped
        Layer f;
        Node vitals, buffs;
        f.attach(vitals);
        f.attach(buffs);
        vitals.set_rect(20, 20, 341.5f, 187.8f);
        buffs.set_rect(30, 150, 200, 40);
        engine_start(true, &f);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 0, 0, 1.5f);
        set_edit(s, 1, 0, 0, 1.5f);
        open(vitals, "playerStatusParent", &s);
        open(buffs, "buffRow", &s);
        CHECK(f.pushes == 2);
        close(vitals, &s);  // buffs never closes
        CHECK(eng.scale_turned_off() && f.pops == 0);  // the outer one finds the stack two high: not popped
        CHECK(pt::Engine::tracker().depth() == 0);
    }
    {  // a fault in a detour is caught, recorded and switches the work off
        engine_start(false);
        Node bad;
        put<uint8_t*>(bad.scope, 0x08, reinterpret_cast<uint8_t*>(0x10));
        open(bad, "doPlayStateUi()", nullptr);
        CHECK(!eng.on() && eng.fault_code() == 1 && eng.take_notice() == 1 && eng.take_notice() == 0);
        Node good;
        good.set_rect(0, 0, 2084.2f, 1080);
        open(good, "doPlayStateUi()", nullptr);  // off now: a second open does nothing
        CHECK(!eng.space_measured());
        // a name view that cannot be read
        engine_start(false);
        eng.after_open(good.s(), 0x20, nullptr);
        CHECK(!eng.on());
        // an open or close with a scope that cannot be read
        engine_start(false);
        eng.after_open(0x30, 0x20, nullptr);
        CHECK(!eng.on());
    }
    {  // edits through the engine: validated, published, replaced and cleared
        engine_start(true);
        const pt::EditSnapshot* first = eng.snapshot();
        CHECK(!first->active);
        KilnUiGameHudPartEdit e = edit(0, 4, 5, 1.5f);
        CHECK(eng.set_edits(&e, 1, 100) == KILN_OK);
        CHECK(eng.snapshot()->active && eng.snapshot()->edits[0].scale == 1.5f && eng.snapshot()->serial == 1);
        KilnUiGameHudPartEdit bad = edit(0, 9999, 0);
        CHECK(eng.set_edits(&bad, 1, 200) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(eng.snapshot()->serial == 1 && eng.snapshot()->edits[0].dx == 4);  // nothing kept by a refusal
        CHECK(eng.set_edits(nullptr, 0, 300) == KILN_OK && !eng.snapshot()->active);
        engine_start(false);
        CHECK(eng.set_edits(&e, 1, 400) == KILN_OK && eng.snapshot()->edits[0].scale == 1.0f);  // scale off: as 1
    }
    {  // the stack of this thread's pending pops survives a nested part
        Layer f;
        Node a, b;
        f.attach(a);
        f.attach(b);
        a.set_rect(20, 20, 341.5f, 187.8f);
        b.set_rect(30, 150, 200, 40);
        engine_start(true, &f);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 0, 0, 1.5f);
        set_edit(s, 1, 0, 0, 0.75f);
        open(a, "playerStatusParent", &s);
        open(b, "buffRow", &s);
        close(b, &s);
        close(a, &s);
        CHECK(f.pushes == 2 && f.pops == 2 && f.count() == 0 && !eng.scale_turned_off());
    }
}

// ---- found in the review of kiln#278 ----

static void review_tests() {
    {  // a part whose close the taps never saw is dropped when the game's UI frame ends: it is not an outer part of the next
       // frame's parts (its move would be taken out of their rectangles for the rest of the session)
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 300, 200);  // vitals moved
        Node vitals, chat;
        vitals.set_pos(20, 20);
        vitals.set_rect(20, 20, 341, 188);
        open(vitals, "playerStatusParent", &s);
        close(vitals, &s);  // vitals' move is written: 300, 200
        open(vitals, "playerStatusParent", &s);  // and in this frame its close is never seen
        eng.frame_end();
        CHECK(pt::Engine::tracker().depth() == 0);
        chat.set_rect(10, 900, 400, 100);
        open(chat, "chatParent", &s);
        close(chat, &s);
        CHECK(near(eng.live(10).rect[0], 10) && near(eng.live(10).rect[1], 900));  // not -290, 700
        CHECK(eng.on() && !eng.scale_turned_off());
    }
    {  // a scaled part still open when the frame ends: its push can no longer be matched, so scale turns off; nothing popped
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 0, 0, 1.5f);
        open(n, "playerStatusParent", &s);
        CHECK(f.pushes == 1);
        eng.frame_end();
        CHECK(pt::Engine::tracker().depth() == 0 && eng.scale_turned_off() && f.pops == 0 && eng.on());
        CHECK(eng.take_notice() == 2);
    }
    {  // a close of a scope that is not a part, inside a part, reads nothing of the game's memory (most scopes the game closes
       // are such scopes)
        engine_start(false);
        Node vitals, inner;
        vitals.set_rect(20, 20, 341, 188);
        open(vitals, "playerStatusParent", nullptr);
        const int reads = g_reads;
        eng.before_close(inner.s(), nullptr);
        eng.after_close(inner.s(), false);
        CHECK(g_reads == reads);
        close(vitals, nullptr);
        CHECK(pt::Engine::tracker().depth() == 0 && eng.live(0).rect[2] == 341.0f);
    }
    {  // a scaled part whose layout node cannot be read at its close: the engine goes off and the transform is still popped
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        pt::EditSnapshot s = active();
        set_edit(s, 0, 0, 0, 1.5f);
        open(n, "playerStatusParent", &s);
        CHECK(f.pushes == 1);
        g_read_fails_at = n.s() + 0x08;
        close(n, &s);
        g_read_fails_at = 0;
        CHECK(!eng.on() && f.pops == 1 && f.count() == 0 && pt::Engine::tracker().depth() == 0);
    }
    {  // after scale turned itself off, a new edit's scale is applied as 1 and does not count as an edit (as where scale was
       // never ready: prepare no longer reports it)
        Layer f;
        Node n;
        f.attach(n);
        n.set_rect(20, 20, 341.5f, 187.8f);
        engine_start(true, &f);
        const pt::ScalePush p = eng.scale_open(n.n(), 1.5f);
        f.set_count(f.count() + 1);  // someone else pushed: a mismatch
        eng.scale_close(p);
        CHECK(!eng.scale_on() && eng.on());
        KilnUiGameHudPartEdit e = edit(0, 0, 0, 1.5f);
        CHECK(eng.set_edits(&e, 1, 500) == KILN_OK && eng.snapshot()->edits[0].scale == 1.0f &&
              !eng.snapshot()->edits[0].edited());
    }
}

// ---- the play HUD's parts and the menu screens' copies ----

// The game draws its hotbar, with the oxygen and glider meter inside it, through one function: the play HUD calls it inside
// doActionbarHudLayer(), the inventory's Backpack inside backpackRoot and a chest's screen inside actionbarContainer (client
// 27410447: 0xb498b0, 0xb58110, 0xb59da0; docs/kiln/services/game-hud.md "Menu screens"). The player's edit is the play
// HUD's. The menus' copies keep the game's place, so the game's own clicks on their slots land where they are drawn
// (V-Astra 12-20: a moved hotbar sat beside the inventory's slots, and its clicks went to the old place).
static void menu_screen_tests() {
    const uint32_t kHotbar = KILN_UI_GAMEHUD_PART_HOTBAR, kOxygen = KILN_UI_GAMEHUD_PART_OXYGEN;
    {  // a moved and outlined hotbar: the play HUD's moves; the inventory's and the chest's stay; parts reads the play HUD's
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, kHotbar, 300, -40, 1.0f, false, true);
        Node home, hud, backpack, inv, chest_root, chest;
        for (int frame = 0; frame < 2; ++frame) {
            hud.set_pos(717, 813), inv.set_pos(80, 700), chest.set_pos(90, 760);  // the game resets the inputs each frame
            // the rectangles of the last layout: the play HUD's holds Kiln's move from the second frame on
            hud.set_rect(frame ? 1017.0f : 717.0f, frame ? 773.0f : 813.0f, 650, 266);
            inv.set_rect(80, 700, 650, 266), chest.set_rect(90, 760, 650, 266);
            open(home, "doActionbarHudLayer()", &s);  // doPlayStateUi draws the play HUD first, then the screen
            open(hud, "doActionbar", &s);
            close(hud, &s);
            close(home, &s);
            open(backpack, "backpackRoot", &s);
            open(inv, "doActionbar", &s);
            close(inv, &s);
            close(backpack, &s);
            open(chest_root, "actionbarContainer", &s);
            open(chest, "doActionbar", &s);
            close(chest, &s);
            close(chest_root, &s);
            eng.frame_end();
            CHECK(hud.x() == 1017.0f && hud.y() == 773.0f);
            CHECK(inv.x() == 80.0f && inv.y() == 700.0f);
            CHECK(chest.x() == 90.0f && chest.y() == 760.0f);
            CHECK(get<uint8_t>(hud.scope, 0x20) == 1 && get<uint8_t>(inv.scope, 0x20) == 0 && get<uint8_t>(chest.scope, 0x20) == 0);
            const pt::PartLive v = eng.live(kHotbar);
            CHECK(v.seen && v.drawn && near(v.rect[0], 717) && near(v.rect[1], 813) && near(v.rect[2], 650));
        }
        CHECK(pt::Engine::tracker().depth() == 0 && eng.on());
    }
    {  // hidden: the inventory's hotbar is still there
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, kHotbar, 0, 0, 1.0f, true);
        Node home, hud, backpack, inv;
        hud.set_pos(717, 813), inv.set_pos(80, 700);
        open(home, "doActionbarHudLayer()", &s);
        open(hud, "doActionbar", &s);
        close(hud, &s);
        close(home, &s);
        open(backpack, "backpackRoot", &s);
        open(inv, "doActionbar", &s);
        close(inv, &s);
        close(backpack, &s);
        CHECK(hud.x() == 717.0f - 20000.0f && inv.x() == 80.0f && inv.y() == 700.0f);
    }
    {  // scaled: one transform for the play HUD's, none for the inventory's
        Layer f;
        Node home, hud, backpack, inv;
        f.attach(hud), f.attach(inv);
        hud.set_rect(717, 813, 650, 266), inv.set_rect(80, 700, 650, 266);
        engine_start(true, &f);
        pt::EditSnapshot s = active();
        set_edit(s, kHotbar, 0, 0, 1.4f);
        open(home, "doActionbarHudLayer()", &s);
        open(hud, "doActionbar", &s);
        CHECK(f.pushes == 1);
        close(hud, &s);
        close(home, &s);
        open(backpack, "backpackRoot", &s);
        open(inv, "doActionbar", &s);
        close(inv, &s);
        close(backpack, &s);
        eng.frame_end();
        CHECK(f.pushes == 1 && f.pops == 1 && f.count() == 0 && !eng.scale_turned_off() && eng.scale_on());
    }
    {  // the oxygen meter inside the inventory's hotbar stays too; inside the play HUD's it takes its own move
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, kOxygen, 25, 0);
        Node home, hud, hud_oxy, backpack, inv, inv_oxy;
        hud_oxy.set_pos(10, 10), inv_oxy.set_pos(10, 10);
        open(home, "doActionbarHudLayer()", &s);
        open(hud, "doActionbar", &s);
        open(hud_oxy, "headDiveAndGliderParent", &s);
        close(hud_oxy, &s);
        close(hud, &s);
        close(home, &s);
        open(backpack, "backpackRoot", &s);
        open(inv, "doActionbar", &s);
        open(inv_oxy, "headDiveAndGliderParent", &s);
        close(inv_oxy, &s);
        close(inv, &s);
        close(backpack, &s);
        CHECK(hud_oxy.x() == 35.0f && inv_oxy.x() == 10.0f);
    }
    {  // on the play HUD the meter is inside the hotbar, inside the home: its rectangle is without the hotbar's move and its
       // own, and the home is no outer part of it (Kiln.Ui's GameHudPartsPlan.ParentOf adds the hotbar's move back)
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, kHotbar, 300, -40);
        set_edit(s, kOxygen, 25, 0);
        Node home, hud, oxy;
        for (int frame = 0; frame < 2; ++frame) {
            hud.set_pos(717, 813), oxy.set_pos(10, 10);
            // the rectangles of the last layout: both moves are in the meter's from the second frame on
            hud.set_rect(frame ? 1017.0f : 717.0f, frame ? 773.0f : 813.0f, 650, 266);
            oxy.set_rect(frame ? 1305.0f : 980.0f, frame ? 720.0f : 760.0f, 120, 60);
            open(home, "doActionbarHudLayer()", &s);
            open(hud, "doActionbar", &s);
            open(oxy, "headDiveAndGliderParent", &s);
            close(oxy, &s);
            close(hud, &s);
            close(home, &s);
            eng.frame_end();
            const pt::PartLive o = eng.live(kOxygen), h = eng.live(kHotbar);
            CHECK(o.drawn && near(o.rect[0], 980) && near(o.rect[1], 760) && near(h.rect[0], 717) && near(h.rect[1], 813));
            CHECK(oxy.x() == 35.0f && hud.x() == 1017.0f);
        }
    }
    {  // only a menu screen draws the hotbar (the play HUD is not drawn under it): not SEEN, nothing written
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, kHotbar, 300, -40);
        Node backpack, inv;
        inv.set_pos(80, 700), inv.set_rect(80, 700, 650, 266);
        open(backpack, "backpackRoot", &s);
        open(inv, "doActionbar", &s);
        close(inv, &s);
        close(backpack, &s);
        eng.frame_end();
        CHECK(inv.x() == 80.0f && !eng.live(kHotbar).seen && !eng.live(kHotbar).drawn && g_writes == 0);
        // after the play HUD's home closed, a hotbar opened outside it is not the play HUD's either
        Node home, later;
        later.set_pos(5, 5);
        open(home, "doActionbarHudLayer()", &s);
        close(home, &s);
        open(later, "doActionbar", &s);
        close(later, &s);
        CHECK(later.x() == 5.0f && g_writes == 0 && pt::Engine::tracker().depth() == 0);
    }
    {  // the parts the menu screens never draw are edited wherever the game opens them (no home): vitals, alone
        engine_start(false);
        pt::EditSnapshot s = active();
        set_edit(s, KILN_UI_GAMEHUD_PART_VITALS, 10, 0);
        Node vitals;
        vitals.set_pos(20, 20);
        open(vitals, "playerStatusParent", &s);
        close(vitals, &s);
        CHECK(vitals.x() == 30.0f);
        // stamina ring is also play-HUD only (no home): editing it works directly without any wrapper scope
        set_edit(s, KILN_UI_GAMEHUD_PART_STAMINA_RING, 15, -25);
        Node ring;
        ring.set_pos(100, 200);
        ring.set_rect(100, 200, 64, 64);
        open(ring, "floatingResourceWidgetRoot", &s);
        close(ring, &s);
        eng.frame_end();
        CHECK(ring.x() == 115.0f && ring.y() == 175.0f);
        CHECK(eng.live(KILN_UI_GAMEHUD_PART_STAMINA_RING).seen && eng.live(KILN_UI_GAMEHUD_PART_STAMINA_RING).drawn);
    }
}

static void play_hide_tests() {
    CHECK(KILN_UI_GAMEHUD_PLAY_HIDE == 16u);
    CHECK(sizeof(KilnUiGameHudApi) == 56);
    CHECK(offsetof(KilnUiGameHudApi, set_play_hidden) == 40);
    CHECK(offsetof(KilnUiGameHudApi, play_hidden) == 48);

    g_ranges.clear();
    g_reads = 0;
    g_read_fails_at = 0;

    alignas(16) uint8_t app_buf[0x120]{};
    alignas(16) uint8_t data_buf[0x20]{};
    alignas(16) uint8_t state_buf[0x40]{};
    alignas(16) uint8_t play_buf[0x3000]{};
    uintptr_t ui_app_slot = addr(app_buf);
    put<uintptr_t>(app_buf, 0x100, addr(data_buf));
    put<uintptr_t>(data_buf, 0x0, addr(state_buf));
    put<uint8_t>(state_buf, 0x08, 7);  // KILN_UI_STATE_PLAY
    put<uintptr_t>(state_buf, 0x18, addr(play_buf));
    put<uint8_t>(play_buf, 0x2e40, 1);  // InGame

    allow(&ui_app_slot, sizeof ui_app_slot);
    allow(app_buf, sizeof app_buf);
    allow(data_buf, sizeof data_buf);
    allow(state_buf, sizeof state_buf);
    allow(play_buf, sizeof play_buf);

    pt::PlayHideLayout hl{};
    hl.ui_app = addr(&ui_app_slot);
    hl.ui_data = 0x100;
    hl.state_ui_state = 0x08;
    hl.state_play = 0x18;
    hl.play_hud_screen = 0x2e40;
    hl.ui_state_play = 7;
    hl.hud_ingame = 1;

    pt::PlayHideEngine ph;
    CHECK(!ph.on());
    CHECK(ph.configure(hl, mem()));
    CHECK(ph.on());

    // Zero overhead when inactive: zero memory reads, opacity untouched
    float op = 1.0f;
    CHECK(!ph.apply(&op) && op == 1.0f && g_reads == 0);

    // Active in play + InGame -> zeros opacity
    ph.set_hidden(true, false);
    CHECK(ph.hide_game() && !ph.hide_kiln_overlay());
    op = 1.0f;
    CHECK(ph.apply(&op) && op == 0.0f && g_reads > 0);

    // Pause menu, dialog, inventory, chat -> ALWAYS visible (opacity untouched!)
    for (uint8_t screen : {uint8_t{0}, uint8_t{2}, uint8_t{5}, uint8_t{10}, uint8_t{14}, uint8_t{25}, uint8_t{26}, uint8_t{43}}) {
        put<uint8_t>(play_buf, 0x2e40, screen);
        op = 1.0f;
        CHECK(!ph.apply(&op) && op == 1.0f);
    }

    // Back to InGame -> hidden again
    put<uint8_t>(play_buf, 0x2e40, 1);
    op = 1.0f;
    CHECK(ph.apply(&op) && op == 0.0f);

    // Leaving play state (PreGame / MainMenu) -> untouched
    put<uint8_t>(state_buf, 0x08, 1);
    op = 1.0f;
    CHECK(!ph.apply(&op) && op == 1.0f);
    put<uint8_t>(state_buf, 0x08, 7);

    // Releasing hold restores zero-read fast path
    ph.set_hidden(false, false);
    g_reads = 0;
    op = 1.0f;
    CHECK(!ph.apply(&op) && op == 1.0f && g_reads == 0);

    // Guarded read failure faults cleanly and notifies once
    ph.set_hidden(true, true);
    CHECK(ph.hide_game() && ph.hide_kiln_overlay());
    g_read_fails_at = addr(play_buf) + 0x2e40;
    op = 1.0f;
    CHECK(!ph.apply(&op) && op == 1.0f);
    CHECK(!ph.on());
    CHECK(ph.take_fault_notice());
    CHECK(!ph.take_fault_notice());
    g_read_fails_at = 0;
}

static void part_readback_tests() {
    pt::Engine engine;
    for (uint32_t cap = 12; cap <= 16; ++cap) {
        KilnUiGameHudPart rows[17]{};
        uint32_t count = 99;
        CHECK(pt::copy_rows(engine, rows, cap, &count, true) == (cap < 13 ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK));
        CHECK(count == (cap < 15 ? cap : 15));
        for (uint32_t i = 0; i < count; ++i) CHECK(rows[i].id == i && rows[i].size == sizeof(rows[i]));
        CHECK(rows[count].size == 0);
        if (cap >= 14) CHECK(rows[13].id == KILN_UI_GAMEHUD_PART_STAMINA_RING && rows[13].flags == 0);
        if (cap >= 15) CHECK(rows[14].id == KILN_UI_GAMEHUD_PART_MAP_EDGE && rows[14].flags == KILN_UI_GAMEHUD_PART_EDITED);
        const uint32_t flags = KILN_UI_GAMEHUD_PART_SEEN | KILN_UI_GAMEHUD_PART_DRAWN;
        pt::copy_rows(engine, rows, cap, &count, false, &flags);
        CHECK(count == cap);
        if (cap == 16) CHECK(rows[15].id == KILN_UI_GAMEHUD_PART_SHROUD_MESSAGE && rows[15].flags == flags);
    }
}

int main() {
    part_readback_tests();
    parts_tests();
    edit_tests();
    box_tests();
    layout_tests();
    tracker_tests();
    position_tests();
    maths_tests();
    pivot_vector_tests();
    layer_tests();
    scale_tests();
    engine_tests();
    review_tests();
    menu_screen_tests();
    play_hide_tests();
    if (g_failed) {
        std::fprintf(stderr, "ui_gamehud_parts_test: %d failed\n", g_failed);
        return 1;
    }
    std::printf("ui_gamehud_parts_test: passed\n");
    return 0;
}
