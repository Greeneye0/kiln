// SPDX-License-Identifier: MIT
// kiln.ui.playerbars' bar edits without the game (src/services/ui_playerbar_edits_core.h): the edit list and its validation, the
// colour maths, the order stacking, the status list's offset, and the engine's detours' bodies against fake scopes, nodes, drawing
// layers and style blocks: the translation pushed around a bar's call and popped after it, the rectangle shifted, the colour
// copy, the panel's tint swap, the status list's push and pop, and what happens when a read fails, a stack does not match or a
// close is never seen. The method is EMF's HUD editor (MIT, EMF contributors: tests/test_hud_bars.cpp, test_hud_colours.cpp
// ported). Run by test-ui-playerbars.sh (ASan and UBSan, then TSan).
// The layout below is the HUD parts' test vector (sigdb/symbols/client.d/ui-game-hud-parts.json on client 27234833).
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

#include "ui_playerbar_edits_core.h"

namespace pe = kiln::ui::playerbars::edits;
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
    void set_rect(float x, float y, float w, float h) {
        put<float>(node, 0x114, x);
        put<float>(node, 0x118, y);
        put<float>(node, 0x11c, w);
        put<float>(node, 0x120, h);
    }
    uintptr_t s() const { return addr(scope); }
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
        allow(owner.data(), owner.size());
        allow(ctx.data(), ctx.size());
        allow(dl.data(), dl.size());
        allow(table, sizeof table);
        allow(index, sizeof index);
    }
    void attach(Node& n) { put<uint8_t*>(n.node, 0x50, owner.data()); }
    void set_count(uint64_t c) { put<uint64_t>(ctx.data(), 0x4210, c); }
    uint64_t count() const { return get<uint64_t>(ctx.data(), 0x4210); }
    // the entry on top: {scale, tx, ty}
    void top(float* out) const {
        const uint64_t c = count();
        for (int i = 0; i < 3; ++i) out[i] = table[(c - 1) * 4 + static_cast<uint64_t>(i)];
    }
    // a transform the game itself pushed (the HUD part's scale, say)
    void game_push(float s, float tx, float ty) {
        const uint64_t c = count();
        table[c * 4] = s, table[c * 4 + 1] = tx, table[c * 4 + 2] = ty;
        index[c] = static_cast<uint16_t>(c);
        set_count(c + 1);
    }
    uint16_t dl_index() const { return get<uint16_t>(dl.data(), 0x3522c); }
};
static Layer* g_layer = nullptr;
static bool fake_push(uintptr_t, const float* xf) {
    Layer& l = *g_layer;
    if (!l.push_ok) return false;
    ++l.pushes;
    l.game_push(xf[0], xf[1], xf[2]);
    return true;
}
static bool fake_pop(uintptr_t) {
    if (!g_layer->pop_ok) return false;
    ++g_layer->pops;
    g_layer->set_count(g_layer->count() - 1);
    return true;
}

static void begin() {
    g_writes = 0;
    g_reads = 0;
    g_write_fails = false;
    g_read_fails_at = 0;
    g_layer = nullptr;
}

struct Name {
    kiln::uivalues::gamehud::TextView v;
    explicit Name(const char* s) : v{s, std::strlen(s), pt::fnv1a64(s)} { allow(&v, sizeof v); }
    uintptr_t a() const { return addr(&v); }
};

// The game's colour block of a bar, in memory the engine may read.
struct Style {
    alignas(16) pe::StyleBlock b;
    explicit Style(uint32_t frame = 0xff202020u) {
        b = {{{frame, 1.0f}, {0xff303030u, 1.0f}, {0xffd0d0d0u, 1.5f}, {0xff909090u, 1.25f}, {0xff0000a0u, 1.0f}, {0xff00c000u, 2.0f}}};
        allow(&b, sizeof b);
    }
    uintptr_t a() const { return addr(&b); }
};

static pe::Engine eng;

static void engine_start(Layer* layer = nullptr, bool panel = true) {
    begin();
    g_layer = layer;
    CHECK(eng.configure(layout(), mem(), &fake_push, &fake_pop, true, panel));
    eng.reset_for_tests();
}

static pe::Snapshot snapshot(bool reorder = false) {
    pe::Snapshot s;
    s.active = true;
    if (reorder) s.order = {2, 1, 0}, s.reorder = true;
    return s;
}
static void set_bar(pe::Snapshot& s, uint32_t bar, float dx, float dy, bool hidden = false) {
    pe::BarEdit& e = s.bar[bar];
    e.place_set = true, e.dx = dx, e.dy = dy, e.hidden = hidden;
    s.any_hidden = s.any_hidden || hidden;
}
static void set_colour(pe::Snapshot& s, uint32_t bar, uint32_t flag, uint32_t rgba) {
    pe::BarEdit& e = s.bar[bar];
    for (size_t i = 0; i < pe::kPartCount; ++i)
        if (pe::kPartFlags[i] == flag) e.colours.flags |= flag, e.colours.rgba[i] = rgba;
}
static void open(Node& n, const char* scope, const pe::Snapshot* snap) {
    const Name name(scope);
    eng.after_open(n.s(), name.a(), snap);
}
static void close(Node& n, const pe::Snapshot* snap) {
    eng.before_close(n.s(), snap);
    eng.after_close(n.s(), false);
}

// One bar's draw, the way the game's widget does it: before, the game's rectangle written to `out`, after. Returns the rectangle
// Kiln reports; *call is what bar_before wrote down.
struct Rect {
    float v[4];
};
static Rect g_out{};
static bool draw(int bar, Style& st, const pe::Snapshot* snap, Rect game, Rect* seen, pe::BarCall* call = nullptr,
                 bool after = true) {
    allow(&g_out, sizeof g_out);
    const pe::BarCall c = eng.bar_before(bar, st.a(), snap);
    if (call) *call = c;
    g_out = game;
    if (!after) return false;
    float r[4]{};
    const bool ok = eng.bar_after(c, addr(&g_out), r, false);
    if (seen) std::memcpy(seen->v, r, sizeof r);
    return ok;
}

static const Rect kHealth{{24.4f, 33.4f, 320.f, 18.f}}, kMana{{24.4f, 57.4f, 260.f, 12.f}}, kStamina{{24.4f, 75.4f, 200.f, 12.f}};

// ---- the edit list ----

static KilnUiPlayerBarEdit edit(uint32_t bar, float dx = 0, float dy = 0, uint32_t flags = 0) {
    KilnUiPlayerBarEdit e{};
    e.bar = bar, e.flags = flags, e.dx = dx, e.dy = dy;
    if (dx != 0 || dy != 0 || (flags & KILN_UI_PLAYERBAR_EDIT_HIDDEN)) e.flags |= KILN_UI_PLAYERBAR_EDIT_PLACE_SET;
    return e;
}

// One call's set, merged alone (what the detours would read were it the only owner's).
static KilnResult check_validate(const KilnUiPlayerBarEdit* e, uint32_t n, const KilnUiPlayerBarsLayout* l, pe::Snapshot* out) {
    pe::OwnerSet o;
    if (!out) return pe::validate(e, n, l, nullptr);
    const KilnResult r = pe::validate(e, n, l, &o);
    if (r == KILN_OK) *out = pe::merge({o});
    return r;
}

static void validation_tests() {
    CHECK(sizeof(KilnUiPlayerBarEdit) == 36 && sizeof(KilnUiPlayerBarsLayout) == 8);
    pe::Snapshot s;
    // clearing
    CHECK(check_validate(nullptr, 0, nullptr, &s) == KILN_OK && !s.active && !s.stacks());
    // one edit
    KilnUiPlayerBarEdit e[3] = {edit(KILN_UI_PLAYERBAR_HEALTH, 10, -20), edit(KILN_UI_PLAYERBAR_MANA, 0, 0, KILN_UI_PLAYERBAR_EDIT_HIDDEN),
                                edit(KILN_UI_PLAYERBAR_STAMINA, -4000, 4000)};
    CHECK(check_validate(e, 3, nullptr, &s) == KILN_OK && s.active);
    CHECK(s.bar[0].place_set && s.bar[0].dx == 10 && s.bar[0].dy == -20 && !s.bar[0].hidden);
    CHECK(s.bar[1].place_set && s.bar[1].hidden && s.any_hidden && s.stacks());
    CHECK(s.bar[2].dx == -4000 && s.bar[2].dy == 4000);
    CHECK(!s.reorder && s.order[0] == 0 && s.order[1] == 1 && s.order[2] == 2 && !s.panel_set && !s.status_up);
    // a layout alone
    KilnUiPlayerBarsLayout lay{{2, 0, 1}, KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET | KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET |
                                 KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET | KILN_UI_PLAYERBARS_LAYOUT_STATUS_UP, 0x11223344u};
    CHECK(check_validate(nullptr, 0, &lay, &s) == KILN_OK && s.active && s.reorder && s.order[0] == 2 && s.panel_set &&
          s.panel == 0x11223344u && s.status_up && s.stacks());
    // the identity order alone changes no position
    KilnUiPlayerBarsLayout id{{0, 1, 2}, KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET, 0};
    CHECK(check_validate(nullptr, 0, &id, &s) == KILN_OK && s.active && !s.reorder && !s.stacks());
    // a panel colour that is not flagged is not read
    KilnUiPlayerBarsLayout junk{{0, 0, 0}, 0, 0xdeadbeefu};
    CHECK(check_validate(nullptr, 0, &junk, &s) == KILN_OK && !s.panel_set && s.panel == 0);
    // colours are read only where flagged
    KilnUiPlayerBarEdit c = edit(0);
    c.flags = KILN_UI_PLAYERBAR_EDIT_FILL_SET | KILN_UI_PLAYERBAR_EDIT_HEAL_SET;
    c.fill = 0x11223344u, c.empty = 0xaaaaaaaau, c.heal = 0x55667788u;
    CHECK(check_validate(&c, 1, nullptr, &s) == KILN_OK);
    CHECK(s.bar[0].colours.flags == c.flags && s.bar[0].colours.rgba[0] == 0x11223344u && s.bar[0].colours.rgba[1] == 0 &&
          s.bar[0].colours.rgba[4] == 0x55667788u);

    // the refusals, each leaves the target alone
    s = pe::Snapshot{};
    s.serial = 77;
    auto refused = [&](const KilnUiPlayerBarEdit* ed, uint32_t n, const KilnUiPlayerBarsLayout* l) {
        return check_validate(ed, n, l, &s) == KILN_ERR_INVALID_ARGUMENT && s.serial == 77 && !s.active;
    };
    CHECK(refused(nullptr, 1, nullptr));
    CHECK(refused(e, 4, nullptr));
    KilnUiPlayerBarEdit focus = edit(KILN_UI_PLAYERBAR_FOCUS);
    CHECK(refused(&focus, 1, nullptr));
    KilnUiPlayerBarEdit bad_bar = edit(9);
    CHECK(refused(&bad_bar, 1, nullptr));
    KilnUiPlayerBarEdit twice[2] = {edit(1), edit(1)};
    CHECK(refused(twice, 2, nullptr));
    KilnUiPlayerBarEdit flag = edit(0, 0, 0, 0x80u);
    CHECK(refused(&flag, 1, nullptr));
    KilnUiPlayerBarEdit flag2 = edit(0, 0, 0, 0x80000000u);
    CHECK(refused(&flag2, 1, nullptr));
    for (float bad : {NAN, INFINITY, -INFINITY, 4000.5f, -4001.f, 1e30f}) {
        KilnUiPlayerBarEdit x = edit(0, bad, 0), y = edit(0, 0, bad);
        CHECK(refused(&x, 1, nullptr));
        CHECK(refused(&y, 1, nullptr));
    }
    KilnUiPlayerBarsLayout bad_flags{{0, 0, 0}, 0x10, 0};
    CHECK(refused(nullptr, 0, &bad_flags));
    for (auto o : {std::array<uint8_t, 3>{0, 0, 1}, {0, 1, 3}, {3, 1, 2}, {1, 1, 1}, {255, 0, 1}, {0, 1, 1}}) {
        KilnUiPlayerBarsLayout l{{o[0], o[1], o[2]}, KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET, 0};
        CHECK(refused(nullptr, 0, &l));
    }
    CHECK(refused(e, 3, &bad_flags));  // a bad layout refuses the whole call: the edits are not kept either
    CHECK(check_validate(e, 1, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    // what is said must be flagged: a move or hide without PLACE_SET, an order without ORDER_SET, STATUS_UP without STATUS_SET
    KilnUiPlayerBarEdit unflagged = edit(0);
    unflagged.dx = 5;
    CHECK(refused(&unflagged, 1, nullptr));
    unflagged = edit(0);
    unflagged.flags = KILN_UI_PLAYERBAR_EDIT_HIDDEN;
    CHECK(refused(&unflagged, 1, nullptr));
    unflagged = edit(0);
    unflagged.dx = NAN;
    CHECK(refused(&unflagged, 1, nullptr));
    KilnUiPlayerBarsLayout loose_order{{0, 1, 2}, 0, 0};
    CHECK(refused(nullptr, 0, &loose_order));
    KilnUiPlayerBarsLayout loose_up{{0, 0, 0}, KILN_UI_PLAYERBARS_LAYOUT_STATUS_UP, 0};
    CHECK(refused(nullptr, 0, &loose_up));
    // PLACE_SET with nothing else is a bar placed at the game's place (a word that wins over a mod's)
    KilnUiPlayerBarEdit home = edit(1);
    home.flags = KILN_UI_PLAYERBAR_EDIT_PLACE_SET;
    CHECK(check_validate(&home, 1, nullptr, &s) == KILN_OK && s.active && s.bar[1].place_set && !s.bar[1].hidden && s.bar[1].dx == 0);
    // a status list said to be off
    KilnUiPlayerBarsLayout down{{0, 0, 0}, KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET, 0};
    CHECK(check_validate(nullptr, 0, &down, &s) == KILN_OK && s.active && !s.status_up);
    for (auto o : {std::array<uint8_t, 3>{0, 1, 2}, {0, 2, 1}, {1, 0, 2}, {1, 2, 0}, {2, 0, 1}, {2, 1, 0}}) {
        KilnUiPlayerBarsLayout l{{o[0], o[1], o[2]}, KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET, 0};
        CHECK(check_validate(nullptr, 0, &l, &s) == KILN_OK);
    }
}

// ---- the colours ----

static void colour_tests() {
    CHECK(pe::abgr_of_rgba(0x11223344u) == 0x44332211u);
    // the game's alpha is kept when the colour's is 0, the colour's alpha otherwise; the intensity is always the game's
    const pe::UiColour game{0x80402010u, 1.75f};  // A 0x80, B 0x40, G 0x20, R 0x10
    pe::UiColour c = pe::with_colour(game, 0xaabbcc00u);
    CHECK(c.abgr == 0x80ccbbaau && c.intensity == 1.75f);
    c = pe::with_colour(game, 0xaabbccffu);
    CHECK(c.abgr == 0xffccbbaau && c.intensity == 1.75f);
    c = pe::with_colour(game, 0xaabbcc01u);
    CHECK(c.abgr == 0x01ccbbaau);
    // lightening
    CHECK(pe::lighten(0x00000000u, 0.4f) == 0x66666600u);
    CHECK(pe::lighten(0xff8000ffu, 0.4f) == 0xffb366ffu);  // 0x80 + round(127 * 0.4), 0x00 + round(255 * 0.4)
    CHECK(pe::lighten(0x102030ffu, 0.0f) == 0x102030ffu);
    CHECK(pe::lighten(0x102030ffu, -1.0f) == 0x102030ffu);
    CHECK(pe::lighten(0x102030c0u, 1.0f) == 0xffffffc0u);
    CHECK(pe::lighten(0x102030c0u, 5.0f) == 0xffffffc0u);
    CHECK(pe::lighten(0xffffffffu, 0.4f) == 0xffffffffu);
    CHECK(pe::lighten(0x10203040u, 0.5f) == 0x88909840u);  // 0x10 + round(239 * 0.5) = 0x88 (119.5 rounds up), 0x20 + 112, 0x30 + 104

    Style st;
    pe::BarColours bc;
    // nothing set: the block is the game's
    CHECK(std::memcmp(&(const pe::StyleBlock&)pe::recoloured(st.b, bc), &st.b, sizeof st.b) == 0);
    // a fill alone: the end follows it, lightened 40% toward white, the game's alpha and intensity for the end
    bc.flags = KILN_UI_PLAYERBAR_EDIT_FILL_SET;
    bc.rgba[0] = 0x2040a000u;
    pe::StyleBlock out = pe::recoloured(st.b, bc);
    CHECK(out[pe::kFill].abgr == (0xffu << 24 | 0xa0u << 16 | 0x40u << 8 | 0x20u));  // the game's alpha 0xff kept
    CHECK(out[pe::kFill].intensity == 1.5f);
    CHECK(out[pe::kFillEnd].abgr == (0xffu << 24 | 0xc6u << 16 | 0x8cu << 8 | 0x79u));  // 0x20 + 89, 0x40 + 76, 0xa0 + 38
    CHECK(out[pe::kFillEnd].intensity == 1.25f);
    CHECK(out[pe::kFrame].abgr == st.b[pe::kFrame].abgr && out[pe::kRange].abgr == st.b[pe::kRange].abgr &&
          out[pe::kDamage].abgr == st.b[pe::kDamage].abgr && out[pe::kHeal].abgr == st.b[pe::kHeal].abgr);
    // an end that is set stays as given
    bc.flags |= KILN_UI_PLAYERBAR_EDIT_FILL_END_SET;
    bc.rgba[2] = 0x01020380u;
    out = pe::recoloured(st.b, bc);
    CHECK(out[pe::kFillEnd].abgr == 0x80030201u && out[pe::kFillEnd].intensity == 1.25f);
    // all five, the frame never
    bc.flags = KILN_UI_PLAYERBAR_EDIT_FLAGS_ALL & ~KILN_UI_PLAYERBAR_EDIT_HIDDEN;
    for (size_t i = 0; i < pe::kPartCount; ++i) bc.rgba[i] = 0x10101000u * (static_cast<uint32_t>(i) + 1) | 0xf0u;
    out = pe::recoloured(st.b, bc);
    CHECK(out[pe::kFrame].abgr == st.b[pe::kFrame].abgr);
    CHECK(out[pe::kRange].abgr == 0xf0202020u && out[pe::kFill].abgr == 0xf0101010u && out[pe::kFillEnd].abgr == 0xf0303030u &&
          out[pe::kDamage].abgr == 0xf0404040u && out[pe::kHeal].abgr == 0xf0505050u);
    CHECK(out[pe::kHeal].intensity == 2.0f && out[pe::kDamage].intensity == 1.0f);
    // the style block is the game's six colours, 0x30 bytes
    CHECK(sizeof(pe::StyleBlock) == 0x30 && alignof(pe::BarCall) >= 16);
}

// ---- where the bars go ----

static std::array<pe::BarRect, 3> rects(bool a = true, bool b = true, bool c = true) {
    return {{{kHealth.v[0], kHealth.v[1], kHealth.v[2], kHealth.v[3], a}, {kMana.v[0], kMana.v[1], kMana.v[2], kMana.v[3], b},
             {kStamina.v[0], kStamina.v[1], kStamina.v[2], kStamina.v[3], c}}};
}

static void order_tests() {
    const std::array<bool, 3> none{};
    auto dy = pe::order_dy(rects(), {0, 1, 2}, none);
    CHECK(near(dy[0], 0) && near(dy[1], 0) && near(dy[2], 0));
    dy = pe::order_dy(rects(), {2, 1, 0}, none);  // stamina on top, then mana, then health
    CHECK(near(dy[2], -42.0f) && near(dy[1], -6.0f) && near(dy[0], 36.0f));
    dy = pe::order_dy(rects(), {1, 0, 2}, none);
    CHECK(near(dy[1], -24.0f) && near(dy[0], 18.0f) && near(dy[2], 0.0f));
    // a hidden bar leaves no hole: stamina closes up under health
    dy = pe::order_dy(rects(), {0, 1, 2}, {false, true, false});
    CHECK(near(dy[0], 0) && near(dy[1], 0) && near(dy[2], -18.0f));
    // hidden health: the stack starts at the top seen bar's top
    dy = pe::order_dy(rects(), {0, 1, 2}, {true, false, false});
    CHECK(near(dy[0], 0) && near(dy[1], -24.0f) && near(dy[2], -24.0f));
    // an absent bar (stamina while full) is left out of the stack and has no offset
    dy = pe::order_dy(rects(true, true, false), {2, 1, 0}, none);
    CHECK(near(dy[2], 0) && near(dy[1], -24.0f) && near(dy[0], 18.0f));  // mana first, then health, from the top of the two
    // the gap is measured between the first two seen bars of the game's order
    auto wide = rects();
    wide[1].y += 4, wide[2].y += 4;  // a 10-unit gap
    dy = pe::order_dy(wide, {1, 0, 2}, none);
    CHECK(near(dy[1], 33.4f - 61.4f) && near(dy[0], (33.4f + 12.f + 10.f) - 33.4f));
    // the default gap with fewer than two bars
    dy = pe::order_dy(rects(true, false, false), {0, 1, 2}, none);
    CHECK(near(dy[0], 0));
    auto one = rects(false, true, false);
    dy = pe::order_dy(one, {1, 0, 2}, none);
    CHECK(near(dy[1], 0));
    // an overlap (a negative gap) is not taken as a gap
    auto tight = rects();
    tight[1].y = tight[0].y + 10;  // inside health
    dy = pe::order_dy(tight, {1, 0, 2}, none);
    CHECK(near(dy[1], -10.0f) && near(dy[0], 18.0f) && near(dy[2], 0.0f));  // the default gap, 6
    // nothing seen, or an order that is not one
    dy = pe::order_dy(rects(false, false, false), {0, 1, 2}, none);
    CHECK(dy[0] == 0 && dy[1] == 0 && dy[2] == 0);
    dy = pe::order_dy(rects(), {0, 0, 2}, none);
    CHECK(dy[0] == 0 && dy[1] == 0 && dy[2] == 0);
    auto nan = rects();
    nan[0].y = NAN;
    dy = pe::order_dy(nan, {2, 1, 0}, none);
    CHECK(std::isfinite(dy[0]) && std::isfinite(dy[1]) && std::isfinite(dy[2]));
}

static void grow_tests() {
    const pt::Xform id{};
    // a 21.6-high list beside a 120-high food column: its bottom goes to the column's bottom (98.4 down)
    CHECK(near(pe::grow_up_dy(10, 21.6f, 120, id, 1080), 98.4f));
    // a taller list than the column moves up
    CHECK(near(pe::grow_up_dy(300, 200, 120, id, 1080), -80.0f));
    // the bottom stays on screen
    CHECK(near(pe::grow_up_dy(1000, 50, 400, id, 1080), 30.0f));  // desired 350, upper 1080 - 1000 - 50 = 30
    // the top wins over the bottom: a list taller than the screen
    CHECK(near(pe::grow_up_dy(10, 2000, 100, id, 1080), -10.0f));
    // the top stays on screen
    CHECK(near(pe::grow_up_dy(300, 100, 20, id, 1080), -80.0f));  // desired -80: the top stays at 220
    CHECK(near(pe::grow_up_dy(40, 100, 20, id, 1080), -40.0f));   // desired -80 would put the top at -40: held at 0
    // through a scaled top: screen = 2 * p + 100
    const pt::Xform two{2.0f, 100.0f, 50.0f};
    CHECK(near(pe::grow_up_dy(400, 100, 500, two, 1080), (1080.f - 50.f) / 2.f - 400.f - 100.f));  // bottom bound 15
    CHECK(near(pe::grow_up_dy(10, 100, 20, two, 1080), -35.0f));  // the top of the list is held at screen 0: -50 / 2 - 10
    // not usable
    CHECK(pe::grow_up_dy(NAN, 10, 10, id, 1080) == 0 && pe::grow_up_dy(10, NAN, 10, id, 1080) == 0 &&
          pe::grow_up_dy(10, -1, 10, id, 1080) == 0 && pe::grow_up_dy(10, 10, NAN, id, 1080) == 0 &&
          pe::grow_up_dy(10, 10, 10, id, 0) == 0 && pe::grow_up_dy(10, 10, 10, id, NAN) == 0 &&
          pe::grow_up_dy(10, 10, 10, pt::Xform{0, 0, 0}, 1080) == 0 && pe::grow_up_dy(10, 10, 10, pt::Xform{1, 0, NAN}, 1080) == 0);
    // a list that is not on the screen at all (a hidden part) stays where the game has it: the clamp would bring it back
    CHECK(pe::grow_up_dy(-19990, 30, 120, id, 1080) == 0);
    CHECK(pe::grow_up_dy(1100, 30, 120, id, 1080) == 0);
    CHECK(pe::grow_up_dy(-30, 30, 120, id, 1080) == 0);  // wholly above the edge
    CHECK(pe::grow_up_dy(-20, 30, 120, id, 1080) != 0);  // partly on screen: clamped
}

// ---- the engine: the bars ----

static void bar_tests() {
    // no edit, not inside vitalBars, an unknown bar: nothing is done
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 10, 20);
        pe::BarCall c;
        CHECK(!draw(0, st, &s, kHealth, nullptr, &c) && c.bar < 0 && !c.push.pushed);  // outside vitalBars
        open(vitals, "vitalBars", &s);
        CHECK(draw(3, st, &s, kHealth, nullptr, &c) == false && c.bar < 0);  // the focus bar is not one of the three
        CHECK(draw(-1, st, &s, kHealth, nullptr, &c) == false && c.bar < 0);
        pe::Snapshot idle;
        CHECK(!draw(0, st, &idle, kHealth, nullptr, &c) && c.bar < 0);  // an inactive snapshot
        CHECK(!draw(0, st, nullptr, kHealth, nullptr, &c) && c.bar < 0);
        CHECK(layer.pushes == 0 && g_writes == 0);
    }
    // a move: the translation is pushed around the call, popped after it, the rectangle shifted and written back
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 30, -12.5f);
        open(vitals, "vitalBars", &s);
        const pe::BarCall before = eng.bar_before(0, st.a(), &s);
        CHECK(before.bar == 0 && before.push.pushed && before.dx == 30 && before.dy == -12.5f && !before.recolour && !before.hidden);
        float top[3];
        layer.top(top);
        CHECK(layer.count() == 1 && near(top[0], 1) && near(top[1], 30) && near(top[2], -12.5f));
        g_out = kHealth;
        allow(&g_out, sizeof g_out);
        float r[4];
        CHECK(eng.bar_after(before, addr(&g_out), r, false));
        CHECK(layer.count() == 0 && layer.pushes == 1 && layer.pops == 1 && layer.dl_index() == 0);
        CHECK(near(r[0], 54.4f) && near(r[1], 20.9f) && near(r[2], 320) && near(r[3], 18));
        CHECK(near(g_out.v[0], 54.4f) && near(g_out.v[1], 20.9f) && near(g_out.v[2], 320));
        // the game's own rectangle is what the next frame stacks from
        CHECK(pe::Engine::vitals().cur[0].seen && near(pe::Engine::vitals().cur[0].x, 24.4f) && near(pe::Engine::vitals().cur[0].y, 33.4f));
        CHECK(eng.pushes() == 1 && eng.pops() == 1 && eng.mismatches() == 0 && eng.on() && eng.push_on());
    }
    // a bar with no edit (or a default one) is not translated, but its rectangle is still recorded
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 1, 0, 0);
        open(vitals, "vitalBars", &s);
        Rect seen{};
        pe::BarCall c;
        CHECK(draw(0, st, &s, kHealth, &seen, &c) && !c.push.pushed && seen.v[0] == kHealth.v[0] && seen.v[1] == kHealth.v[1]);
        CHECK(draw(1, st, &s, kMana, &seen, &c) && !c.push.pushed);
        CHECK(layer.pushes == 0 && g_writes == 0 && pe::Engine::vitals().cur[1].seen);
    }
    // under a transform the game pushed (a HUD part's scale): the translation is in layer units, carried through the scale
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        layer.game_push(1.5f, 20.0f, 30.0f);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 2, 10, 4);
        open(vitals, "vitalBars", &s);
        Rect seen{};
        pe::BarCall c;
        CHECK(draw(2, st, &s, kStamina, &seen, &c) && c.push.pushed);
        CHECK(layer.count() == 1 && layer.pushes == 1 && layer.pops == 1);
        float top[3];
        layer.top(top);
        CHECK(near(top[0], 1.5f) && near(top[1], 20.0f) && near(top[2], 30.0f));
        CHECK(c.push.depth == 1);
        // while it was pushed: scale 1.5, tx 20 + 1.5 * 10, ty 30 + 1.5 * 4
        layer.set_count(1);
        pe::BarCall c2 = eng.bar_before(2, st.a(), &s);
        layer.top(top);
        CHECK(near(top[0], 1.5f) && near(top[1], 35.0f) && near(top[2], 36.0f) && layer.count() == 2);
        float r[4];
        g_out = kStamina;
        CHECK(eng.bar_after(c2, addr(&g_out), r, false) && layer.count() == 1);
    }
    // hide: the shift up and left, and the bar is reported as hidden
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 1, 5, 6, true);
        open(vitals, "vitalBars", &s);
        pe::BarCall c;
        Rect seen{};
        CHECK(draw(1, st, &s, kMana, &seen, &c) && c.hidden && c.push.pushed);
        CHECK(near(c.dx, 5 - 20000.0f) && near(c.dy, 6 - 20000.0f) && near(seen.v[0], 24.4f + 5 - 20000.0f));
    }
    // push off: a hidden bar is not hidden (no translation) and says so
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        layer.pop_ok = true;
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 1, 0, 0, true);
        open(vitals, "vitalBars", &s);
        // a pop that does not find the stack where it was: someone else pushed during the bar
        pe::BarCall c = eng.bar_before(1, st.a(), &s);
        CHECK(c.push.pushed);
        layer.game_push(1, 0, 0);
        float r[4];
        g_out = kMana;
        allow(&g_out, sizeof g_out);
        CHECK(eng.bar_after(c, addr(&g_out), r, false));
        CHECK(layer.pops == 0 && layer.count() == 2);  // not popped: the stack is not ours to guess at
        CHECK(!eng.push_on() && eng.on() && eng.mismatches() == 1);
        CHECK(eng.take_notice() == 2 && eng.take_notice() == 5 && eng.take_notice() == 0);
        const int pushes = layer.pushes;
        c = eng.bar_before(1, st.a(), &s);
        CHECK(!c.push.pushed && !c.hidden && c.bar == 1 && layer.pushes == pushes);
    }
    // a push the game's function refuses: nothing is left on the stack, everything turns off
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        layer.push_ok = false;
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 5, 5);
        open(vitals, "vitalBars", &s);
        pe::BarCall c = eng.bar_before(0, st.a(), &s);
        CHECK(!c.push.pushed && layer.count() == 0 && !eng.on() && eng.fault_code() == 1 && eng.take_notice() == 1);
        float r[4];
        g_out = kHealth;
        CHECK(eng.bar_after(c, addr(&g_out), r, false) && r[0] == kHealth.v[0] && g_writes == 0);  // reported as the game drew it
    }
    // a failed read leaves no push behind: the layer, the stack's count and the style
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 5, 5);
        open(vitals, "vitalBars", &s);
        g_read_fails_at = addr(layer.ctx.data()) + 0x4210;  // the count
        pe::BarCall c = eng.bar_before(0, st.a(), &s);
        CHECK(!c.push.pushed && layer.pushes == 0 && !eng.on());
        eng.reset_for_tests();
    }
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_colour(s, 0, KILN_UI_PLAYERBAR_EDIT_FILL_SET, 0xff0000ffu);
        open(vitals, "vitalBars", &s);
        g_read_fails_at = st.a();  // the game's style block
        pe::BarCall c = eng.bar_before(0, st.a(), &s);
        CHECK(!c.recolour && c.bar < 0 && !eng.on() && layer.pushes == 0);
    }
    // a failed write of the rectangle: off, the translation was popped first
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 5, 5);
        open(vitals, "vitalBars", &s);
        pe::BarCall c = eng.bar_before(0, st.a(), &s);
        g_out = kHealth;
        allow(&g_out, sizeof g_out);
        g_write_fails = true;
        float r[4];
        CHECK(!eng.bar_after(c, addr(&g_out), r, false));
        CHECK(layer.count() == 0 && layer.pops == 1 && !eng.on());
        CHECK(g_out.v[0] == kHealth.v[0]);  // the game's rectangle stands
    }
    // unwinding: popped, nothing read or written
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 5, 5);
        open(vitals, "vitalBars", &s);
        pe::BarCall c = eng.bar_before(0, st.a(), &s);
        g_out = kHealth;
        allow(&g_out, sizeof g_out);
        float r[4];
        CHECK(!eng.bar_after(c, addr(&g_out), r, true) && layer.count() == 0 && layer.pops == 1 && eng.on());
        CHECK(g_out.v[0] == kHealth.v[0] && g_out.v[1] == kHealth.v[1]);  // the game's rectangle is not touched
    }
    // no layer for the node: a bar is drawn where the game has it
    {
        Node vitals;  // not attached to a layer
        engine_start(nullptr);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 5, 5);
        open(vitals, "vitalBars", &s);
        pe::BarCall c;
        Rect seen{};
        CHECK(draw(0, st, &s, kHealth, &seen, &c) && !c.push.pushed && seen.v[0] == kHealth.v[0] && eng.on());
    }
    // extreme top scale overflow: push_shift refuses non-finite transform without pushing or faulting
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        layer.game_push(1.0e36f, 0.0f, 0.0f);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 4000.0f, 0.0f);
        open(vitals, "vitalBars", &s);
        pe::BarCall c;
        Rect seen{};
        CHECK(draw(0, st, &s, kHealth, &seen, &c) && !c.push.pushed && layer.pushes == 0 && eng.on() && eng.push_on());
    }
    // a game rectangle that is not a number is not shifted or recorded
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 5, 5);
        open(vitals, "vitalBars", &s);
        Rect nan = kHealth;
        nan.v[1] = NAN;
        CHECK(!draw(0, st, &s, nan, nullptr) && layer.count() == 0 && !pe::Engine::vitals().cur[0].seen);
    }
}

static void order_flow_tests() {
    Layer layer;
    Node vitals;
    layer.attach(vitals);
    engine_start(&layer);
    Style st;
    pe::Snapshot s = snapshot(true);  // stamina, mana, health from the top
    // frame 1: no rectangles yet from the frame before: the bars stay where the game has them
    open(vitals, "vitalBars", &s);
    pe::BarCall c;
    Rect seen{};
    CHECK(draw(0, st, &s, kHealth, &seen, &c) && !c.push.pushed && near(seen.v[1], 33.4f));
    CHECK(draw(1, st, &s, kMana, &seen, &c) && !c.push.pushed);
    CHECK(draw(2, st, &s, kStamina, &seen, &c) && !c.push.pushed);
    close(vitals, &s);
    eng.frame_end();
    // frame 2: stacked from last frame's rectangles
    open(vitals, "vitalBars", &s);
    CHECK(draw(0, st, &s, kHealth, &seen, &c) && c.push.pushed && near(c.dy, 36.0f) && near(seen.v[1], 33.4f + 36.0f));
    CHECK(draw(1, st, &s, kMana, &seen, &c) && near(c.dy, -6.0f) && near(seen.v[1], 51.4f));
    CHECK(draw(2, st, &s, kStamina, &seen, &c) && near(c.dy, -42.0f) && near(seen.v[1], 33.4f));
    close(vitals, &s);
    eng.frame_end();
    // frame 3: the same: the game's own rectangles are recorded, not the moved ones
    open(vitals, "vitalBars", &s);
    CHECK(draw(0, st, &s, kHealth, &seen, &c) && near(c.dy, 36.0f));
    CHECK(draw(1, st, &s, kMana, &seen, &c) && near(c.dy, -6.0f));
    CHECK(draw(2, st, &s, kStamina, &seen, &c) && near(c.dy, -42.0f));
    close(vitals, &s);
    eng.frame_end();
    // stamina leaves (full): the two left stack on their own, and stamina has no offset when it comes back for a frame
    open(vitals, "vitalBars", &s);
    CHECK(draw(0, st, &s, kHealth, &seen, &c));
    CHECK(draw(1, st, &s, kMana, &seen, &c));
    close(vitals, &s);
    eng.frame_end();
    open(vitals, "vitalBars", &s);
    CHECK(draw(0, st, &s, kHealth, &seen, &c) && near(c.dy, 18.0f));  // mana on top (order 2, 1, 0 without stamina), health below it
    CHECK(draw(1, st, &s, kMana, &seen, &c) && near(c.dy, -24.0f));
    CHECK(draw(2, st, &s, kStamina, &seen, &c) && !c.push.pushed);  // not seen last frame
    close(vitals, &s);
    CHECK(layer.count() == 0 && layer.pushes == layer.pops && eng.mismatches() == 0);
    // a hidden bar with the game's order: the others close up, the hidden one is shifted away
    pe::Snapshot h = snapshot();
    set_bar(h, 1, 0, 0, true);
    eng.frame_end();
    open(vitals, "vitalBars", &h);
    for (int i = 0; i < 3; ++i) draw(i, st, &h, i == 0 ? kHealth : i == 1 ? kMana : kStamina, &seen, &c);
    close(vitals, &h);
    eng.frame_end();
    open(vitals, "vitalBars", &h);
    CHECK(draw(0, st, &h, kHealth, &seen, &c) && !c.push.pushed);
    CHECK(draw(1, st, &h, kMana, &seen, &c) && c.hidden && near(c.dx, -20000.0f));
    CHECK(draw(2, st, &h, kStamina, &seen, &c) && near(c.dy, -18.0f));
    close(vitals, &h);
    // a multi-frame gap without vitalBars (pause menu, world change, cleared edits): stale rectangles are not reused
    open(vitals, "vitalBars", &s);
    CHECK(draw(0, st, &s, kHealth, &seen, &c));
    CHECK(draw(1, st, &s, kMana, &seen, &c));
    CHECK(draw(2, st, &s, kStamina, &seen, &c));
    close(vitals, &s);
    eng.frame_end();
    eng.frame_end();  // one full frame with no vitalBars open
    open(vitals, "vitalBars", &s);
    CHECK(draw(0, st, &s, kHealth, &seen, &c) && !c.push.pushed);
    CHECK(draw(1, st, &s, kMana, &seen, &c) && !c.push.pushed);
    CHECK(draw(2, st, &s, kStamina, &seen, &c) && !c.push.pushed);
    close(vitals, &s);
    // the identity order with no hidden bar: nothing moves, however the floats came out
    pe::Snapshot same = snapshot();
    set_colour(same, 0, KILN_UI_PLAYERBAR_EDIT_FILL_SET, 0x112233ffu);
    eng.frame_end();
    open(vitals, "vitalBars", &same);
    const int pushes = layer.pushes;
    for (int i = 0; i < 3; ++i) draw(i, st, &same, i == 0 ? kHealth : i == 1 ? kMana : kStamina, &seen, &c);
    CHECK(layer.pushes == pushes);
}

static void colour_flow_tests() {
    Layer layer;
    Node vitals;
    layer.attach(vitals);
    engine_start(&layer);
    Style st;
    const pe::StyleBlock game = st.b;
    pe::Snapshot s = snapshot();
    set_colour(s, 0, KILN_UI_PLAYERBAR_EDIT_FILL_SET, 0x2040a000u);
    set_colour(s, 1, KILN_UI_PLAYERBAR_EDIT_DAMAGE_SET, 0xff00ffffu);
    open(vitals, "vitalBars", &s);
    pe::BarCall c;
    CHECK(draw(0, st, &s, kHealth, nullptr, &c) && c.recolour && !c.push.pushed);
    CHECK(c.style[pe::kFill].abgr == (0xffu << 24 | 0xa0u << 16 | 0x40u << 8 | 0x20u) && c.style[pe::kFill].intensity == 1.5f);
    CHECK(c.style[pe::kFillEnd].abgr != game[pe::kFillEnd].abgr);
    CHECK(std::memcmp(&st.b, &game, sizeof game) == 0);  // the game's own block is never written
    CHECK(reinterpret_cast<uintptr_t>(c.style.data()) % 16 == 0 && addr(&c) % 16 == 0);
    CHECK(draw(1, st, &s, kMana, nullptr, &c) && c.recolour);
    CHECK(c.style[pe::kDamage].abgr == 0xffff00ffu && c.style[pe::kDamage].intensity == 1.0f && c.style[pe::kFill].abgr == game[pe::kFill].abgr);
    CHECK(draw(2, st, &s, kStamina, nullptr, &c) && !c.recolour);  // no colours: the game's block as it is
    CHECK(eng.recoloured_bars() == 2 && eng.take_notice() == 6);
    // colours go on while moving is off (a transform Kiln pushed could not be popped as pushed)
    set_bar(s, 0, 5, 5);
    pe::BarCall moved = eng.bar_before(0, st.a(), &s);
    CHECK(moved.push.pushed && moved.recolour);
    layer.game_push(1, 0, 0);  // someone else's entry on the stack
    float r[4];
    g_out = kHealth;
    allow(&g_out, sizeof g_out);
    CHECK(eng.bar_after(moved, addr(&g_out), r, false) && !eng.push_on() && eng.on());
    pe::BarCall after = eng.bar_before(0, st.a(), &s);
    CHECK(after.recolour && !after.push.pushed && after.dx == 0);
}

// ---- the panel ----

static void panel_tests() {
    Layer layer;
    Node vitals;
    layer.attach(vitals);
    engine_start(&layer);
    Style health(0xff101010u), mana, stamina;
    pe::Snapshot s = snapshot();
    s.panel_set = true;
    s.panel = 0x336699ffu;
    open(vitals, "vitalBars", &s);
    CHECK(draw(0, health, &s, kHealth, nullptr));
    CHECK(draw(1, mana, &s, kMana, nullptr));
    close(vitals, &s);  // the panel's call is next
    uint64_t game = 0;
    std::memcpy(&game, &health.b[pe::kFrame], 8);
    uint64_t tint = game;
    CHECK(eng.panel_tint(&tint, 0, 1, 0));
    uint64_t want = 0;
    const pe::UiColour emf{0xff996633u, 1.0f};
    std::memcpy(&want, &emf, 8);
    CHECK(tint == want);  // the colour in the game's bytes (ABGR), the game's intensity
    CHECK(eng.panel_swaps() == 1 && eng.take_notice() == 4);
    // only the first call after the close: the swap is used up
    uint64_t again = game;
    CHECK(!eng.panel_tint(&again, 0, 1, 0) && again == game);
    // a call that does not look like the panel's is left alone and counted
    for (int k = 0; k < 4; ++k) {
        eng.reset_for_tests();
        pe::Engine::vitals() = pe::Engine::Vitals{};
        open(vitals, "vitalBars", &s);
        draw(0, health, &s, kHealth, nullptr);
        close(vitals, &s);
        uint64_t t = k == 0 ? game ^ 1 : game;
        const uint64_t unused = k == 1 ? 7 : 0, enable = k == 2 ? 0 : 1;
        const uint64_t rect = k == 3 ? 0x1000 : 0;
        CHECK(!eng.panel_tint(&t, unused, enable, rect) && t == (k == 0 ? game ^ 1 : game));
        CHECK(eng.panel_misses() == 1 && eng.panel_swaps() == 0 && eng.take_notice() == 3);
    }
    // the enable byte is the low byte of its slot only
    eng.reset_for_tests();
    open(vitals, "vitalBars", &s);
    draw(0, health, &s, kHealth, nullptr);
    close(vitals, &s);
    uint64_t t2 = game;
    CHECK(eng.panel_tint(&t2, 0, 0xabcdef01u, 0) && t2 == want);
    // not armed without a panel colour, without health's bar this frame, or after the next open or the frame's end
    eng.reset_for_tests();
    pe::Snapshot no_panel = snapshot();
    open(vitals, "vitalBars", &no_panel);
    draw(0, health, &no_panel, kHealth, nullptr);
    close(vitals, &no_panel);
    uint64_t t3 = game;
    CHECK(!eng.panel_tint(&t3, 0, 1, 0) && t3 == game && eng.panel_misses() == 0);
    eng.reset_for_tests();
    open(vitals, "vitalBars", &s);
    draw(1, mana, &s, kMana, nullptr);  // health did not draw
    close(vitals, &s);
    t3 = game;
    CHECK(!eng.panel_tint(&t3, 0, 1, 0) && eng.panel_misses() == 0);
    eng.reset_for_tests();
    open(vitals, "vitalBars", &s);
    draw(0, health, &s, kHealth, nullptr);
    close(vitals, &s);
    eng.frame_end();
    t3 = game;
    CHECK(!eng.panel_tint(&t3, 0, 1, 0) && eng.panel_misses() == 0);
    eng.reset_for_tests();
    open(vitals, "vitalBars", &s);
    draw(0, health, &s, kHealth, nullptr);
    close(vitals, &s);
    open(vitals, "vitalBars", &s);  // the next frame's open drops the old arm
    t3 = game;
    CHECK(!eng.panel_tint(&t3, 0, 1, 0) && eng.panel_misses() == 0);
    // a build without the panel feature never swaps (and does not need the frame colour read)
    engine_start(&layer, false);
    open(vitals, "vitalBars", &s);
    const int reads = g_reads;
    draw(0, health, &s, kHealth, nullptr);
    close(vitals, &s);
    t3 = game;
    CHECK(!eng.panel_tint(&t3, 0, 1, 0) && t3 == game && g_reads > reads);
    // the panel's alpha: 0 keeps the game's, any other replaces it
    engine_start(&layer);
    pe::Snapshot a0 = s;
    a0.panel = 0x336699u << 8;
    open(vitals, "vitalBars", &a0);
    draw(0, health, &a0, kHealth, nullptr);
    close(vitals, &a0);
    t3 = game;
    CHECK(eng.panel_tint(&t3, 0, 1, 0));
    pe::UiColour got;
    std::memcpy(&got, &t3, 8);
    CHECK(got.abgr == 0xff996633u);  // the game's alpha was 0xff here; a different game alpha is kept too:
    Style dim(0x40101010u);
    engine_start(&layer);
    open(vitals, "vitalBars", &a0);
    draw(0, dim, &a0, kHealth, nullptr);
    close(vitals, &a0);
    std::memcpy(&t3, &dim.b[pe::kFrame], 8);
    CHECK(eng.panel_tint(&t3, 0, 1, 0));
    std::memcpy(&got, &t3, 8);
    CHECK(got.abgr == 0x40996633u && got.intensity == 1.0f);
}

// ---- one feature without the other ----

static void alone_tests() {
    // the panel alone: the frame colour is recorded, the tint swapped, nothing moves, nothing is recoloured, no layer is touched
    {
        Layer layer;
        Node vitals, food;
        layer.attach(vitals);
        begin();
        g_layer = &layer;
        pt::Layout scope_only;
        scope_only.scope_node = 8;
        CHECK(eng.configure(scope_only, mem(), nullptr, nullptr, false, true));
        eng.reset_for_tests();
        Style health(0xff101010u);
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 30, 40);
        set_colour(s, 0, KILN_UI_PLAYERBAR_EDIT_FILL_SET, 0xff0000ffu);
        s.panel_set = true;
        s.panel = 0x00ff00ffu;
        s.status_up = true;
        food.set_rect(10, 20, 60, 120);
        open(food, "foodIconParent", &s);
        CHECK(pe::Engine::tracker().depth() == 0);
        open(vitals, "vitalBars", &s);
        pe::BarCall c;
        Rect seen{};
        CHECK(draw(0, health, &s, kHealth, &seen, &c) && !c.push.pushed && !c.recolour && seen.v[0] == kHealth.v[0]);
        close(vitals, &s);
        uint64_t tint = 0;
        std::memcpy(&tint, &health.b[pe::kFrame], 8);
        CHECK(eng.panel_tint(&tint, 0, 1, 0) && layer.pushes == 0 && g_writes == 0);
    }
    // the bars without the panel: no frame colour is read, a tint call is left alone
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer, false);
        Style health;
        pe::Snapshot s = snapshot();
        s.panel_set = true;
        s.panel = 0x00ff00ffu;
        set_bar(s, 0, 1, 1);
        open(vitals, "vitalBars", &s);
        pe::BarCall c;
        CHECK(draw(0, health, &s, kHealth, nullptr, &c) && c.push.pushed);
        close(vitals, &s);
        uint64_t tint = 0x1234;
        CHECK(!eng.panel_tint(&tint, 0, 1, 0) && tint == 0x1234 && eng.panel_swaps() == 0);
    }
}

// ---- the status list ----

static void status_tests() {
    // the food column 120 high, the list 21.6 high at y 80: it moves to the column's bottom (98.4 down)
    {
        Layer layer;
        Node space, food, list;
        layer.attach(list);
        layer.attach(food);
        engine_start(&layer);
        space.set_rect(0, 0, 2084.2f, 1080);
        food.set_rect(10, 20, 60, 120);
        list.set_rect(90, 20, 200, 21.6f);
        pe::Snapshot s = snapshot();
        s.status_up = true;
        open(space, "doPlayStateUi()", &s);
        open(food, "foodIconParent", &s);
        open(list, "buffDebuffParent", &s);
        CHECK(layer.count() == 1 && layer.pushes == 1);
        float top[3];
        layer.top(top);
        CHECK(near(top[0], 1) && near(top[1], 0) && near(top[2], 98.4f));
        // popped after its close
        eng.before_close(list.s(), &s);
        CHECK(layer.count() == 1);
        eng.after_close(list.s(), false);
        CHECK(layer.count() == 0 && layer.pops == 1 && eng.mismatches() == 0);
        close(food, &s);
        close(space, &s);
        eng.frame_end();
        CHECK(eng.mismatches() == 0 && eng.push_on() && near(eng.space_h(), 1080));
    }
    // the food column opens after the list in the frame: last frame's height is used
    {
        Layer layer;
        Node food, list;
        layer.attach(list);
        layer.attach(food);
        engine_start(&layer);
        food.set_rect(10, 20, 60, 120);
        list.set_rect(90, 20, 200, 21.6f);
        pe::Snapshot s = snapshot();
        s.status_up = true;
        open(list, "buffDebuffParent", &s);
        CHECK(layer.pushes == 0);  // the column was never seen
        close(list, &s);
        open(food, "foodIconParent", &s);
        eng.frame_end();
        open(list, "buffDebuffParent", &s);
        CHECK(layer.pushes == 1);
        close(list, &s);
        eng.frame_end();
        eng.frame_end();
        open(list, "buffDebuffParent", &s);  // the column was not drawn for two frames
        CHECK(layer.pushes == 1 && layer.count() == 0);
        close(list, &s);
    }
    // not asked for, the list already where it should be, a list that is hidden away, push off
    {
        Layer layer;
        Node food, list;
        layer.attach(list);
        layer.attach(food);
        engine_start(&layer);
        food.set_rect(10, 20, 60, 120);
        list.set_rect(90, 20, 200, 21.6f);
        pe::Snapshot s = snapshot();
        open(food, "foodIconParent", &s);
        open(list, "buffDebuffParent", &s);  // status_up not set
        close(list, &s);
        CHECK(layer.pushes == 0);
        s.status_up = true;
        list.set_rect(90, 120, 200, 120);  // as tall as the column: nothing to move
        open(list, "buffDebuffParent", &s);
        close(list, &s);
        CHECK(layer.pushes == 0);  // dy 0
        list.set_rect(90, -19980, 200, 21.6f);  // the buffs part hidden: off screen as the game has it
        open(list, "buffDebuffParent", &s);
        close(list, &s);
        CHECK(layer.pushes == 0);
    }
    // under the buffs part's scale: the offset is carried through the scale the part pushed (layer units)
    {
        Layer layer;
        Node food, list;
        layer.attach(list);
        layer.attach(food);
        layer.game_push(2.0f, 100.0f, 40.0f);
        engine_start(&layer);
        food.set_rect(10, 20, 60, 120);
        list.set_rect(90, 20, 200, 21.6f);
        pe::Snapshot s = snapshot();
        s.status_up = true;
        open(food, "foodIconParent", &s);
        open(list, "buffDebuffParent", &s);
        float top[3];
        layer.top(top);
        // the list's bottom, 20 + 21.6 + 98.4 = 140 layer units, is 380 on screen
        CHECK(layer.count() == 2 && near(top[0], 2.0f) && near(top[1], 100.0f) && near(top[2], 40.0f + 2.0f * 98.4f));
        close(list, &s);
        CHECK(layer.count() == 1 && layer.pops == 1);
    }
    // a close that is never seen: dropped at the frame's end, moving turns off, colours do not
    {
        Layer layer;
        Node food, list;
        layer.attach(list);
        layer.attach(food);
        engine_start(&layer);
        food.set_rect(10, 20, 60, 120);
        list.set_rect(90, 20, 200, 21.6f);
        pe::Snapshot s = snapshot();
        s.status_up = true;
        open(food, "foodIconParent", &s);
        open(list, "buffDebuffParent", &s);
        CHECK(layer.count() == 1);
        eng.frame_end();
        CHECK(!eng.push_on() && eng.on() && eng.mismatches() == 1 && eng.take_notice() == 2);
        CHECK(pe::Engine::tracker().depth() == 0);
        // the stack was not popped by Kiln: nothing more is pushed
        eng.after_close(list.s(), false);
        open(list, "buffDebuffParent", &s);
        CHECK(layer.pushes == 1);
    }
    // a close that unwinds
    {
        Layer layer;
        Node food, list;
        layer.attach(list);
        layer.attach(food);
        engine_start(&layer);
        food.set_rect(10, 20, 60, 120);
        list.set_rect(90, 20, 200, 21.6f);
        pe::Snapshot s = snapshot();
        s.status_up = true;
        open(food, "foodIconParent", &s);
        open(list, "buffDebuffParent", &s);
        eng.before_close(list.s(), &s);
        eng.after_close(list.s(), true);
        CHECK(layer.pops == 0 && !eng.push_on());
    }
    // a failed read of the list's rectangle: off, nothing pushed
    {
        Layer layer;
        Node food, list;
        layer.attach(list);
        layer.attach(food);
        engine_start(&layer);
        food.set_rect(10, 20, 60, 120);
        pe::Snapshot s = snapshot();
        s.status_up = true;
        open(food, "foodIconParent", &s);
        g_read_fails_at = addr(list.node) + 0x114;
        open(list, "buffDebuffParent", &s);
        CHECK(layer.pushes == 0 && !eng.on());
    }
}

// ---- the tracker's ends ----

static void tracker_tests() {
    // a close of a scope that is not tracked reads nothing; the names of other scopes are looked up and let go
    {
        Layer layer;
        Node other, vitals;
        layer.attach(vitals);
        engine_start(&layer);
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 1, 1);
        open(other, "playerStatusParent", &s);
        CHECK(pe::Engine::tracker().depth() == 0);
        const int reads = g_reads;
        close(other, &s);
        CHECK(g_reads == reads);
        // an open of anything while the snapshot is inactive reads nothing
        pe::Snapshot idle;
        open(vitals, "vitalBars", &idle);
        CHECK(g_reads == reads && pe::Engine::tracker().depth() == 0);
    }
    // vitalBars never closes: dropped at the frame's end, the next frame's bars are not acted on until the next open
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 5, 5);
        open(vitals, "vitalBars", &s);
        CHECK(pe::Engine::vitals().open);
        eng.frame_end();
        CHECK(!pe::Engine::vitals().open && pe::Engine::tracker().depth() == 0 && eng.push_on());
        pe::BarCall c;
        CHECK(!draw(0, st, &s, kHealth, nullptr, &c) && c.bar < 0 && layer.pushes == 0);
        close(vitals, &s);  // a late close finds nothing
        CHECK(!pe::Engine::vitals().open);
    }
    // a bar whose after never ran leaves a push: found at the frame's end, moving turns off
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        Style st;
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 5, 5);
        open(vitals, "vitalBars", &s);
        pe::BarCall c = eng.bar_before(0, st.a(), &s);
        CHECK(c.push.pushed);
        close(vitals, &s);
        eng.frame_end();
        CHECK(!eng.push_on() && eng.mismatches() == 1 && eng.take_notice() == 2);
        // a pop that now comes (the late after) pops only if the stack still matches
        float r[4];
        g_out = kHealth;
        allow(&g_out, sizeof g_out);
        CHECK(eng.bar_after(c, addr(&g_out), r, false) && layer.count() == 0);
    }
    // the scope closes the tracker holds but did not see: an inner scope dropped with the outer one's close
    {
        Layer layer;
        Node food, list, vitals;
        layer.attach(list);
        layer.attach(food);
        layer.attach(vitals);
        engine_start(&layer);
        food.set_rect(10, 20, 60, 120);
        list.set_rect(90, 20, 200, 21.6f);
        pe::Snapshot s = snapshot();
        s.status_up = true;
        open(vitals, "vitalBars", &s);
        open(food, "foodIconParent", &s);
        open(list, "buffDebuffParent", &s);  // pushed, inside vitalBars (not so in the game)
        close(vitals, &s);                   // the list's close was never seen: it is dropped with it
        CHECK(!eng.push_on() && pe::Engine::tracker().depth() == 0);
    }
    // the tracker is full: the scope is not tracked and nothing is pushed for it
    {
        Layer layer;
        Node vitals;
        layer.attach(vitals);
        engine_start(&layer);
        pe::Snapshot s = snapshot();
        set_bar(s, 0, 5, 5);
        pt::OpenScope filler;
        filler.scope = 0x1000;
        for (int i = 0; i < pt::ScopeTracker::kDepth; ++i) pe::Engine::tracker().opened(filler);
        open(vitals, "vitalBars", &s);
        CHECK(!pe::Engine::vitals().open);
        Style st;
        pe::BarCall c;
        CHECK(!draw(0, st, &s, kHealth, nullptr, &c) && c.bar < 0);
        pe::Engine::tracker().clear();
    }
}

// ---- the owners and the merge ----

static bool g_dead[64];
static bool alive_of(KilnOwner o) { return o >= 64 || !g_dead[o]; }

static KilnUiPlayerBarEdit placed(uint32_t bar, float dx, float dy, uint32_t more = 0) {
    KilnUiPlayerBarEdit e{};
    e.bar = bar, e.dx = dx, e.dy = dy, e.flags = KILN_UI_PLAYERBAR_EDIT_PLACE_SET | more;
    return e;
}
static KilnUiPlayerBarEdit coloured(uint32_t bar, uint32_t flag, uint32_t rgba) {
    KilnUiPlayerBarEdit e{};
    e.bar = bar, e.flags = flag;
    if (flag == KILN_UI_PLAYERBAR_EDIT_FILL_SET) e.fill = rgba;
    if (flag == KILN_UI_PLAYERBAR_EDIT_HEAL_SET) e.heal = rgba;
    if (flag == KILN_UI_PLAYERBAR_EDIT_EMPTY_SET) e.empty = rgba;
    return e;
}

static KilnResult give(pe::OwnerSets& sets, KilnOwner owner, const KilnUiPlayerBarEdit* e, uint32_t n, const KilnUiPlayerBarsLayout* l = nullptr) {
    pe::OwnerSet set;
    const KilnResult r = pe::validate(e, n, l, &set);
    return r != KILN_OK ? r : sets.apply(owner, set, &alive_of);
}

static void merge_tests() {
    std::memset(g_dead, 0, sizeof g_dead);
    pe::OwnerSets sets;
    CHECK(!sets.merged().active);
    // two mods: the later wins, per field
    KilnUiPlayerBarEdit a[2] = {placed(0, 10, 0), coloured(1, KILN_UI_PLAYERBAR_EDIT_FILL_SET, 0x11111100u)};
    KilnUiPlayerBarEdit b[2] = {placed(0, 20, 0), coloured(2, KILN_UI_PLAYERBAR_EDIT_HEAL_SET, 0x22222200u)};
    CHECK(give(sets, 5, a, 2) == KILN_OK && give(sets, 6, b, 2) == KILN_OK && sets.count() == 2);
    pe::Snapshot m = sets.merged();
    CHECK(m.active && m.bar[0].dx == 20);                                    // mod 6 is later
    CHECK((m.bar[1].colours.flags & KILN_UI_PLAYERBAR_EDIT_FILL_SET) && m.bar[1].colours.rgba[0] == 0x11111100u);  // only mod 5 said it
    CHECK((m.bar[2].colours.flags & KILN_UI_PLAYERBAR_EDIT_HEAL_SET) && m.bar[2].colours.rgba[4] == 0x22222200u);
    CHECK(!m.bar[1].place_set && !m.bar[2].place_set);  // fields nobody said stay the game's
    // a call replaces that owner's set and makes it the most recent
    KilnUiPlayerBarEdit a2 = placed(0, 11, 0);
    CHECK(give(sets, 5, &a2, 1) == KILN_OK && sets.count() == 2);
    m = sets.merged();
    CHECK(m.bar[0].dx == 11 && !(m.bar[1].colours.flags & KILN_UI_PLAYERBAR_EDIT_FILL_SET) && (m.bar[2].colours.flags & KILN_UI_PLAYERBAR_EDIT_HEAL_SET));
    // owner 0 beats a later mod, on the fields it has; the others fall through to the mods
    KilnUiPlayerBarEdit k = placed(0, 99, 0);
    CHECK(give(sets, 0, &k, 1) == KILN_OK);
    KilnUiPlayerBarEdit later = placed(0, 30, 0);
    CHECK(give(sets, 7, &later, 1) == KILN_OK);
    m = sets.merged();
    CHECK(m.bar[0].dx == 99);
    CHECK(m.bar[2].colours.rgba[4] == 0x22222200u);  // owner 0 said nothing of stamina: mod 6's colour stands
    // clearing Kiln's own set brings back the latest mod's, and a mod's call after it does not matter to owner 0 either way
    CHECK(give(sets, 0, nullptr, 0) == KILN_OK && sets.merged().bar[0].dx == 30);
    // retire and clear restore the next
    CHECK(sets.drop(7) && sets.merged().bar[0].dx == 11);
    CHECK(!sets.drop(7));
    CHECK(give(sets, 5, nullptr, 0) == KILN_OK && sets.merged().bar[0].dx == 20 && sets.count() == 1);  // mod 6's set is what is left
    // per-field: order, panel and status are separate fields; a set with only a panel does not touch the order
    KilnUiPlayerBarsLayout ord{{2, 1, 0}, KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET, 0};
    KilnUiPlayerBarsLayout pan{{0, 0, 0}, KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET, 0x33333300u};
    KilnUiPlayerBarsLayout up{{0, 0, 0}, KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET | KILN_UI_PLAYERBARS_LAYOUT_STATUS_UP, 0};
    KilnUiPlayerBarsLayout off{{0, 0, 0}, KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET, 0};
    CHECK(give(sets, 8, nullptr, 0, &ord) == KILN_OK && give(sets, 9, nullptr, 0, &pan) == KILN_OK && give(sets, 10, nullptr, 0, &up) == KILN_OK);
    m = sets.merged();
    CHECK(m.reorder && m.order[0] == 2 && m.panel_set && m.panel == 0x33333300u && m.status_up);
    CHECK(give(sets, 0, nullptr, 0, &off) == KILN_OK);  // Kiln says "off" for the status list: owner 0 wins with an off
    m = sets.merged();
    CHECK(!m.status_up && m.reorder && m.panel_set);
    CHECK(give(sets, 0, nullptr, 0) == KILN_OK && sets.merged().status_up);
    // a hide is a placement: it is the winner's word, a mod's move does not undo owner 0's hide
    KilnUiPlayerBarEdit hide = placed(1, 0, 0, KILN_UI_PLAYERBAR_EDIT_HIDDEN);
    KilnUiPlayerBarEdit move = placed(1, 5, 5);
    CHECK(give(sets, 0, &hide, 1) == KILN_OK && give(sets, 11, &move, 1) == KILN_OK);
    m = sets.merged();
    CHECK(m.bar[1].hidden && m.bar[1].dx == 0 && m.any_hidden && m.stacks());
    CHECK(give(sets, 0, nullptr, 0) == KILN_OK && !sets.merged().bar[1].hidden && sets.merged().bar[1].dx == 5);
    // a refusal keeps the owner's previous set
    KilnUiPlayerBarEdit before = placed(2, 3, 3);
    CHECK(give(sets, 12, &before, 1) == KILN_OK);
    KilnUiPlayerBarEdit bad = placed(2, 99999, 0);
    CHECK(give(sets, 12, &bad, 1) == KILN_ERR_INVALID_ARGUMENT && sets.merged().bar[2].dx == 3);
    // a dead owner is refused and changes nothing; its set is dropped with retire
    g_dead[13] = true;
    CHECK(give(sets, 13, &before, 1) == KILN_ERR_REVOKED && sets.merged().bar[2].dx == 3);
    // a set with nothing in it is a clear
    KilnUiPlayerBarsLayout nothing{{0, 0, 0}, 0, 0};
    CHECK(give(sets, 12, nullptr, 0, &nothing) == KILN_OK && !sets.merged().bar[2].place_set);
    // the owner cap: 32 mod owners, owner 0 always has room
    sets.clear();
    std::memset(g_dead, 0, sizeof g_dead);
    for (KilnOwner o = 1; o <= pe::OwnerSets::kMaxOwners; ++o) CHECK(give(sets, o, &before, 1) == KILN_OK);
    CHECK(sets.count() == 32 && KILN_UI_PLAYERBARS_MAX_EDIT_OWNERS == 32);
    CHECK(give(sets, 33, &before, 1) == KILN_ERR_BUFFER_TOO_SMALL && sets.count() == 32);
    CHECK(give(sets, 0, &a2, 1) == KILN_OK && sets.count() == 33 && sets.merged().bar[0].dx == 11);  // owner 0 is never locked out by 32 mods
    CHECK(give(sets, 33, &before, 1) == KILN_ERR_BUFFER_TOO_SMALL && sets.count() == 33);
    CHECK(give(sets, 0, nullptr, 0) == KILN_OK && sets.count() == 32);
    CHECK(give(sets, 1, &a2, 1) == KILN_OK && sets.count() == 32);  // an owner that has a set may replace it at the cap
    CHECK(give(sets, 2, nullptr, 0) == KILN_OK && give(sets, 33, &before, 1) == KILN_OK && sets.count() == 32);

    // through the engine: the snapshot the detours read, and the owners' count
    engine_start(nullptr);
    std::memset(g_dead, 0, sizeof g_dead);
    KilnUiPlayerBarEdit p0 = placed(0, 7, 0), p1 = placed(0, 8, 0);
    CHECK(eng.set_edits(3, &p0, 1, nullptr, &alive_of, 1000) == KILN_OK && eng.snapshot()->bar[0].dx == 7 && eng.owner_sets() == 1);
    CHECK(eng.set_edits(0, &p1, 1, nullptr, &alive_of, 1001) == KILN_OK && eng.snapshot()->bar[0].dx == 8 && eng.owner_sets() == 2);
    CHECK(eng.set_edits(3, &p0, 1, nullptr, &alive_of, 1002) == KILN_OK && eng.snapshot()->bar[0].dx == 8);  // owner 0 still wins
    eng.retire_owner(0, 1003);
    CHECK(eng.snapshot()->bar[0].dx == 7 && eng.owner_sets() == 1);
    eng.retire_owner(3, 1004);
    CHECK(!eng.snapshot()->active && eng.owner_sets() == 0);
    g_dead[4] = true;
    CHECK(eng.set_edits(4, &p0, 1, nullptr, &alive_of, 1005) == KILN_ERR_REVOKED && !eng.snapshot()->active);
    eng.retire_owner(9, 1006);  // an owner with no set: nothing
    CHECK(eng.set_edits(3, &p0, 1, nullptr, &alive_of, 1007) == KILN_OK);
    eng.clear_all(1008);
    CHECK(!eng.snapshot()->active && eng.owner_sets() == 0);
}

// ---- other threads ----

static void thread_tests() {
    // set_edits from another thread while the UI thread's detours read the snapshot
    Layer layer;
    Node vitals;
    layer.attach(vitals);
    engine_start(&layer);
    std::atomic<bool> stop{false}, wrote{false};
    std::thread writer([&] {
        float v = 0;
        while (!stop.load()) {
            KilnUiPlayerBarEdit e = edit(0, v, -v);
            e.flags |= KILN_UI_PLAYERBAR_EDIT_FILL_SET;
            e.fill = 0x11223344u;
            KilnUiPlayerBarsLayout l{{2, 1, 0}, KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET | KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET, 0x01020304u};
            if (eng.set_edits(7, &e, 1, &l, nullptr, 1000) != KILN_OK) std::abort();
            wrote = true;
            v = v >= 100 ? 0 : v + 1;
        }
    });
    while (!wrote.load()) std::this_thread::yield();  // a busy machine may start the writer only after 2000 frames
    Style st;
    for (int frame = 0; frame < 2000; ++frame) {
        const pe::Snapshot* snap = eng.snapshot();
        open(vitals, "vitalBars", snap);
        for (int i = 0; i < 3; ++i) draw(i, st, snap, i == 0 ? kHealth : i == 1 ? kMana : kStamina, nullptr);
        close(vitals, snap);
        eng.frame_end();
    }
    stop = true;
    writer.join();
    CHECK(layer.count() == 0 && layer.pushes == layer.pops && eng.mismatches() == 0 && eng.on());
    // the retired snapshots are freed only after a grace period
    const pe::Snapshot* now = eng.snapshot();
    CHECK(now != nullptr && now->active);
    CHECK(eng.set_edits(7, nullptr, 0, nullptr, nullptr, 5000) == KILN_OK && !eng.snapshot()->active);
    // a refused edit set leaves the last one
    KilnUiPlayerBarEdit bad = edit(7);
    CHECK(eng.set_edits(7, &bad, 1, nullptr, nullptr, 6000) == KILN_ERR_INVALID_ARGUMENT && !eng.snapshot()->active);
}

static void configure_tests() {
    pe::Engine e;
    begin();
    CHECK(!e.on());
    CHECK(!e.configure(layout(), pt::Mem{}, &fake_push, &fake_pop, true, true));
    CHECK(!e.configure(layout(), mem(), nullptr, &fake_pop, true, true));
    CHECK(!e.configure(layout(), mem(), &fake_push, nullptr, true, true));
    CHECK(!e.configure(layout(), mem(), &fake_push, &fake_pop, false, false));  // neither asked for
    pt::Layout bad = layout();
    bad.ctx_xform_count = bad.ctx_xform_index;  // two fields on one place
    CHECK(!e.configure(bad, mem(), &fake_push, &fake_pop, true, true) && !e.on());
    pt::Layout no_scale = layout();
    no_scale.xform_entry = 0;
    CHECK(!e.configure(no_scale, mem(), &fake_push, &fake_pop, true, false));
    CHECK(e.configure(layout(), mem(), &fake_push, &fake_pop, true, false) && e.on() && !e.panel_on() && e.push_on() && e.bars_on());
    CHECK(e.configure(layout(), mem(), &fake_push, &fake_pop, true, true) && e.panel_on());
    // the panel alone needs only the scope's node, no transform functions
    pt::Layout scope_only;
    scope_only.scope_node = 8;
    CHECK(pe::fits_panel_layout(scope_only));
    CHECK(e.configure(scope_only, mem(), nullptr, nullptr, false, true) && e.on() && e.panel_on() && !e.bars_on() && !e.push_on());
    scope_only.scope_node = 0xFF8;
    CHECK(pe::fits_panel_layout(scope_only) && e.configure(scope_only, mem(), nullptr, nullptr, false, true) && e.on());
    scope_only.scope_node = 0xFF9;
    CHECK(!pe::fits_panel_layout(scope_only) && !e.configure(scope_only, mem(), nullptr, nullptr, false, true) && !e.on());
    scope_only.scope_node = 0;
    CHECK(!pe::fits_panel_layout(scope_only) && !e.configure(scope_only, mem(), nullptr, nullptr, false, true) && !e.on());
    // the scope names are the game's
    CHECK(pe::kVitalBarsHash == pt::fnv1a64("vitalBars") && pe::kStatusListHash == pt::fnv1a64("buffDebuffParent") &&
          pe::kFoodColumnHash == pt::fnv1a64("foodIconParent"));
}

int main() {
    validation_tests();
    colour_tests();
    order_tests();
    grow_tests();
    configure_tests();
    alone_tests();
    bar_tests();
    order_flow_tests();
    colour_flow_tests();
    panel_tests();
    status_tests();
    tracker_tests();
    merge_tests();
    thread_tests();
    if (g_failed) {
        std::fprintf(stderr, "ui_playerbar_edits_test: %d check(s) failed\n", g_failed);
        return 1;
    }
    std::printf("ui_playerbar_edits_test: passed\n");
    return 0;
}
