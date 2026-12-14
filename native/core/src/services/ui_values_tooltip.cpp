// SPDX-License-Identifier: MIT
// gate: binder localUi (the game's own UI memory kiln.ui.values and its siblings read and draw into on this client:
// the client-owned kind localUi, schema/registry/localUi.json (mods' providers recorded with their owner, nothing of
// it reaches another player); DESIGN 8.1 G15)
// kiln.ui.values: native lines inside the game's own item detail view (capability ui.tooltip.lines), the detail's power
// and armour scaled (ui.tooltip.values), and the tooltip probe of the guided client session (equipment wave P8b; the
// wave's TOOLTIPS.md and docs/re/game-ui.md "Native tooltip lines" and "Tooltip values"; client checks equip.c5..equip.c9
// unplayed).
//
//   mid ui/DetailAfterStats (H2)      between the stats block and the description: the lines placed AfterStats
//   mid ui/DetailContentEnd (H1)      the scrolled content list's end, before the game closes it: every line not yet
//                                     drawn (AfterStats lines too when H2 is missing or was not reached)
//   mid ui/DetailLinesAppend          the end of ItemDetail's mainContentArea: draws undrawn lines for compact hover
//                                     popups (compact != 0 && compact != 4 && mode == 0) that skipped H2 and H1
//   mid ui/DetailStatsBlockCall       opens the window in which ItemDetail's stats block draws its numbers; H2 closes it
//   raw ui/StatValueDraw (H4)         a number drawn inside that window goes to Kiln's item details window as drawn
//   mid ui/DetailStatsModel (H3), mid ui/DetailHeaderModel (H5): the probe's logs only
//
// Values (ui.tooltip.values) scale where the server's Items.SetPower and Items.SetArmor act, so every number the client
// derives from them follows and the game draws one number in its own style (scaling the drawn number instead drew the
// game's upgrade arrow, "base > scaled", and left the breakdown and the perk rows alone):
//   ItemDetail's entry                the record's damage (record + ui/view.damage, the power ViewFill stored) is
//                                     multiplied by the occurrence's scale; put back when ItemDetail returns
//   after ui/DetailPower              the client's power formula: its result is multiplied inside that occurrence (the
//                                     breakdown's perk shares, the upgrade preview, the level rows)
//   around ui/DetailArmorAdd          what the adds into one values array (a piece's base armour, then its perks; a perk
//                                     row's own) added is multiplied, rounded once over them as kiln.items rounds a piece
// Each only on the thread and inside the ItemDetail occurrence whose scale is not 1; the rounding is kiln.items'.
//
// Perks (ui.tooltip.perks, Kiln-internal: Kiln.Blocks' Items.SetPerk) are read by the detail view in two walks over the
// item type's ItemInfo.perkIds, never from the copy (docs/re/game-ui.md "Tooltip perk rows"):
//   mid ui/DetailPerkRows             the stats builder's slot pointer (r8 = r13 + perkIds, stored to its frame): the
//                                     enhancement rows (name, icon, value, description, the armour block's perk shares)
//   mid ui/DetailPerkShares           the damage-kind shares' first slot read (r13 = rdi + perkIds; r15 the record): the
//                                     main number, its compare and the breakdown
// In the occurrence whose perks providers replaced a slot, both point at the occurrence's own ids (the type's with those
// slots overlaid) instead: a register for that walk, no game memory written, nothing to put back. Only for the walk of
// that occurrence's record on its thread, and only when the record's available count (the walks' bound) is 5 or less.
//
// Each line is built as the game builds the detail's description (TextDraw in ui_values_internal.h: the same style,
// alignment and size mode {1, 0}, so the game's shaper wraps it at the panel's width) and drawn as a child of the
// scrolled content list, so the list's own layout places it after the vanilla lines and the scroll extent grows with
// it. Colours are the game's palette entries (the header's rarity colours). Everything the recipe needs comes from
// sigdb captures of the description, compact-line, small-text and palette code (sigdb/symbols/client.d/
// equip-tooltips.json in sigdb/symbols/client.d); a missing one leaves the row off and the lines go to Kiln's details window only.
//
// Failure: a draw that faults turns the native lines off for the session (one kiln.log line, the row reported off);
// the details window keeps working. All of this runs on the client's main thread inside ItemDetail; the per-occurrence
// state lives in that occurrence's DetailCopy (ui_values_lines.cpp), never across frames.
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "game_functions/ui.g.h"
#include "ui_values_internal.h"

namespace kiln::uivalues {

bool load_native_text_layout(NativeTextLayout* out) {
    int64_t text = 0, frame = 0;
    if (!sig_constant("ui/text.lastDword", &text) || !sig_constant("ui/frame.lastByte", &frame) ||
        text < 0 || text > kTextCopyBytes - 4 || frame < 0 || frame >= kFrameCopyBytes)
        return false;
    const NativeTextLayout l{static_cast<int32_t>(text + 4), static_cast<int32_t>(frame + 1)};
    if (!l.fits()) return false;
    *out = l;
    return true;
}

namespace tt {  // named: the host tests compile every ui_values file into one unit

constexpr const char* kLinesRow = "ui.tooltip.lines";
constexpr const char* kValuesRow = "ui.tooltip.values";
constexpr const char* kPerksRow = "ui.tooltip.perks";
// Q6 of the client session decides these: until then Positive is the game's Uncommon (green) rarity colour and Negative
// the detail text's own colour. The probe also draws the stats block's two buff tints to compare.
constexpr uint32_t kPositiveFrom = kColorUncommon;
constexpr uint32_t kNegativeFrom = kColorDefault;
constexpr float kScaleMax = 1000.0f;
constexpr uint32_t kCompactSuppressed = 4;  // ItemDetail exits before mainContentArea on 4 (27093864 0xc1d293..0xc1e831)

struct TtLayout {
    NativeTextLayout layout;
    uintptr_t h1 = 0, h2 = 0, append = 0, gate = 0, h3 = 0, h4 = 0, h5 = 0;
    uintptr_t line = 0, draw = 0, align = 0, size = 0, ui_app = 0, rect = 0;
    int64_t config = 0, style = 0, small_size = 0;
    int32_t node = 0, shown = 0, align_field = 0, wrap = 0, flags = 0, flags2 = 0, color = 0, bits = 0, size_field = 0;
    int64_t pal[kColors] = {};  // bundle offsets of the 8-byte palette entries (-1: none)
    int64_t content_scope = -1, scroll_scope = -1, header_model = -1, header_color = -1;
    int64_t detail_mode = -1, detail_compact = -1, detail_available = -1, detail_unlocked = -1;
    int64_t model_rows = -1, model_stride = 0, model_available = -1, model_unlocked = -1, model_base = -1;
    ViewLayout view;
};
TtLayout g_l;
// ui/view.damage (the record's power) once the values' hooks are in, -1 before. Not in g_l: the lines' loader rewrites
// g_l (another thread may add the first lines provider) while an occurrence on the UI thread reads this.
std::atomic<int64_t> g_view_damage{-1};
// ui/info.perkIds and ui/detail.available once the perks' hooks are in, -1 before (the walks' taps read them on the UI
// thread while another thread may install)
std::atomic<int64_t> g_perk_ids{-1}, g_perk_available{-1};

std::mutex g_mu;
int g_lines_state = 0;   // 0 not tried, 1 on, -1 off
int g_values_state = 0;  // the same for the values
int g_perks_state = 0;   // and the perks
std::atomic<bool> g_lines_on{false}, g_values_on{false}, g_probe_on{false}, g_perks_on{false};
std::atomic<uint64_t> g_drawn{0}, g_scaled{0}, g_perk_walks{0};
std::string g_lines_why, g_values_why, g_perks_why;

bool cst(const char* n, int64_t* out) { return sig_constant(n, out); }

// An offset inside the game's text object from two captures of the same code (field minus object).
bool field(const char* f, const char* base, int32_t width, int32_t* out, int32_t bytes) {
    int64_t a = 0, b = 0;
    if (!cst(f, &a) || !cst(base, &b)) return false;
    const int64_t d = a - b;
    if (d < 0 || d + width > bytes) return false;
    *out = static_cast<int32_t>(d);
    return true;
}

bool load_lines_layout(std::string* why) {
    TtLayout l;
    if (!load_native_text_layout(&l.layout)) return *why = "the native text/frame constructor extent is missing or too large", false;
    const int32_t bytes = l.layout.text_bytes;
    if (!load_view_layout(&l.view)) return *why = "the item view constants did not resolve", false;
    if (!sig_symbol("ui/DetailContentEnd", &l.h1) || !sig_symbol("ui/DetailLinesAppend", &l.append) ||
        !sig_symbol("ui/NativeTextLine", &l.line) || !sig_symbol("ui/NativeTextDraw", &l.draw) ||
        !sig_symbol("ui/UiNodeAlign", &l.align) || !sig_symbol("ui/UiNodeSize", &l.size) ||
        !sig_symbol("ui/UiApp", &l.ui_app))
        return *why = "a symbol of the detail view's text recipe did not resolve", false;
    if (!sig_symbol("ui/DetailAfterStats", &l.h2)) l.h2 = 0;  // optional: AfterStats lines then go last
    if (!sig_symbol("ui/UiNodeRect", &l.rect)) l.rect = 0;    // optional: the probe's rectangles
    int64_t small_flags = 0, small_field = 0;
    if (!cst("ui/ui.config", &l.config) || !cst("ui/tt.descStyle", &l.style) || !cst("ui/tt.smallSize", &l.small_size) ||
        !field("ui/tt.descNode", "ui/tt.descText", 8, &l.node, bytes) || !field("ui/tt.descShown", "ui/tt.descText", 1, &l.shown, bytes) ||
        !field("ui/tt.descAlign", "ui/tt.descText", 2, &l.align_field, bytes) ||
        !field("ui/tt.descWrap", "ui/tt.descText", 1, &l.wrap, bytes) ||
        !field("ui/tt.colorFlags", "ui/tt.colorText", 2, &l.flags, bytes) ||
        !field("ui/tt.colorFlags2", "ui/tt.colorText", 2, &l.flags2, bytes) ||
        !field("ui/tt.colorValue", "ui/tt.colorText", 8, &l.color, bytes) ||
        !field("ui/tt.colorBits", "ui/tt.colorText", 1, &l.bits, bytes) || !cst("ui/tt.smallFlags", &small_flags) ||
        !cst("ui/tt.smallField", &small_field))
        return *why = "a field of the detail view's text recipe did not resolve or lies outside the text object", false;
    // the small text's size field, from the small-text code's own pair (flags, size) applied to the colour's flags
    const int64_t sf = l.flags + (small_field - small_flags);
    if (sf < 0 || sf + 4 > bytes) return *why = "the small text's size field lies outside the text object", false;
    l.size_field = static_cast<int32_t>(sf);
    if (l.config < 0 || l.style < 0 || l.small_size < 0) return *why = "a UI bundle offset is negative", false;
    int64_t base = 0;
    if (!cst("ui/tt.palette", &base) || base < 0) return *why = "the rarity palette did not resolve", false;
    struct Entry {
        uint32_t color;
        const char* name;
    };
    for (auto& p : l.pal) p = -1;
    for (const Entry& e : {Entry{kColorCommon, "ui/tt.palCommon"}, Entry{kColorUncommon, "ui/tt.palUncommon"},
                           Entry{kColorRare, "ui/tt.palRare"}, Entry{kColorEpic, "ui/tt.palEpic"},
                           Entry{kColorLegendary, "ui/tt.palLegendary"}, Entry{kColorUnique, "ui/tt.palUnique"}}) {
        int64_t o = 0;
        if (!cst(e.name, &o) || o < 0 || o > 0x100) return *why = "a rarity palette entry did not resolve", false;
        l.pal[e.color] = base + o;
    }
    l.pal[kColorMuted] = base;  // the header's colour for an item without a rarity (the palette's first entry)
    l.pal[kColorPositive] = kPositiveFrom == kColorDefault ? -1 : l.pal[kPositiveFrom];
    l.pal[kColorNegative] = kNegativeFrom == kColorDefault ? -1 : l.pal[kNegativeFrom];
    int64_t o = 0;
    l.pal[kColorBuffPositive] = cst("ui/tt.buffPositive", &o) && o >= 0 ? o : -1;
    l.pal[kColorBuffNegative] = cst("ui/tt.buffNegative", &o) && o >= 0 ? o : -1;
    if (!cst("ui/detail.mode", &l.detail_mode) || l.detail_mode < 0 ||
        !cst("ui/detail.compact", &l.detail_compact) || l.detail_compact < 0)
        return *why = "the item detail view's mode or compact field did not resolve", false;
    // the probe's reads (optional)
    if (!cst("ui/detail.contentScope", &l.content_scope)) l.content_scope = -1;
    if (!cst("ui/detail.scrollScope", &l.scroll_scope)) l.scroll_scope = -1;
    g_l.view = l.view;
    const TtLayout keep = g_l;
    g_l = l;
    // keep what the values loader already set
    g_l.gate = keep.gate, g_l.h4 = keep.h4;
    if (!g_l.h2) g_l.h2 = keep.h2;
    return true;
}

void load_probe_layout() {
    if (!g_l.view.item) load_view_layout(&g_l.view);  // the DETAIL line's item fields, also with both features off
    if (!sig_symbol("ui/DetailStatsModel", &g_l.h3)) g_l.h3 = 0;
    if (!sig_symbol("ui/DetailHeaderModel", &g_l.h5)) g_l.h5 = 0;
    auto opt = [](const char* n, int64_t* out) {
        if (!cst(n, out)) *out = -1;
    };
    opt("ui/detail.headerModel", &g_l.header_model);
    opt("ui/headerModel.color", &g_l.header_color);
    opt("ui/detail.mode", &g_l.detail_mode);
    opt("ui/detail.compact", &g_l.detail_compact);
    opt("ui/detail.available", &g_l.detail_available);
    opt("ui/detail.unlocked", &g_l.detail_unlocked);
    opt("ui/statsModel.rows", &g_l.model_rows);
    opt("ui/statsModel.available", &g_l.model_available);
    opt("ui/statsModel.unlocked", &g_l.model_unlocked);
    opt("ui/statsModel.baseLevel", &g_l.model_base);
    if (!cst("ui/statsModel.rowStride", &g_l.model_stride)) g_l.model_stride = 0;
}

void lines_off(const char* why) {
    {
        std::lock_guard lk(g_mu);
        if (g_lines_state < 0) return;
        g_lines_state = -1;
        g_lines_why = why;
    }
    g_lines_on.store(false);
    logf(KILN_LOG_ERROR, "ui.tooltip: native tooltip lines are off for this session: %s. Their lines show in Kiln's "
                         "Item details window only", why);
    if (env().row_off) env().row_off(kLinesRow, why);
}

void values_off(const char* why) {
    {
        std::lock_guard lk(g_mu);
        if (g_values_state < 0) return;
        g_values_state = -1;
        g_values_why = why;
    }
    g_values_on.store(false);
    logf(KILN_LOG_ERROR, "ui.tooltip: tooltip values are off for this session: %s. The game's own numbers show", why);
    if (env().row_off) env().row_off(kValuesRow, why);
}

// ---- the probe (declared here, defined below) ----
void probe_fill(DetailCopy& c);
void probe_site(const char* site, bool has_info);
void probe_after_draw(const DetailCopy& c, uintptr_t rbp, bool compact_view = false);
float probe_scale();
void probe_value(float before, float after);

struct TooltipGfSubs {
    gf::Subscription content_end;
    gf::Subscription after_stats;
    gf::Subscription lines_append;
    gf::Subscription stats_open;
    gf::Subscription stats_close;
    gf::Subscription stat_before;
    gf::Subscription stat_after;
    gf::Subscription power_after;
    gf::Subscription armor_before;
    gf::Subscription armor_after;
    gf::Subscription perk_rows;
    gf::Subscription perk_shares;
    gf::Subscription probe_model;
    gf::Subscription probe_header;
};
TooltipGfSubs& tt_gf_subs() {
    static auto* s = new TooltipGfSubs();
    return *s;
}

// ---- drawing ----
uintptr_t bundle() {
    uintptr_t app = 0, cfg = 0;
    if (!game_read(g_l.ui_app, &app) || !app || !game_read(app + static_cast<uintptr_t>(g_l.config), &cfg)) return 0;
    return cfg;
}

// The native lines of an occurrence, gathered once: the probe's (provider lines join here in the API slice).
void prepare(DetailCopy& c) {
    if (c.native_ready) return;
    c.native_ready = true;
    collect_once(c);
    if (g_probe_on.load(std::memory_order_relaxed)) probe_fill(c);
}

bool detail_has_item(const DetailCopy& c) {
    KilnUiItemView v{};
    v.size = sizeof v;
    fill_view(c.raw, g_l.view, KUI_DETAIL_COPY, &v);
    return v.item != 0;
}

bool compact_inline_body(const DetailCopy& c) {
    if (c.content_end_seen || !c.record || g_l.detail_compact < 0 || g_l.detail_mode < 0) return false;
    uint32_t compact = 0;
    if (!game_read(c.record + static_cast<uintptr_t>(g_l.detail_compact), &compact) || compact == 0 ||
        compact == kCompactSuppressed)
        return false;
    uintptr_t mode_ptr = 0;
    if (!game_read(c.record + static_cast<uintptr_t>(g_l.detail_mode), &mode_ptr)) return false;
    if (mode_ptr) {
        uint32_t mode = 1;
        if (!game_read(mode_ptr, &mode) || mode != 0) return false;
    }
    return true;
}

void draw(DetailCopy& c, bool has_info_reg, bool at_after_stats, bool from_append = false) {
    if (!g_lines_on.load(std::memory_order_acquire) || !c.native_count) return;
    const uintptr_t cfg = bundle();
    if (!cfg) {
        lines_off("the UI bundle could not be read");
        return;
    }
    // ItemDetail zeroes r15 right before DetailLinesAppend; fall back to item presence in c.raw on that path.
    const bool has_info = from_append ? detail_has_item(c) : has_info_reg;
    const uint16_t align = has_info ? 0x101 : 0x102;
    for (uint32_t i = 0; i < c.native_count; ++i) {
        const NativeLine& l = c.native[i];
        if (c.drawn[i] || (at_after_stats && !(l.flags & kLineAfterStats))) continue;
        TextDraw d;
        d.layout = g_l.layout;
        d.line_fn = g_l.line, d.draw_fn = g_l.draw, d.align_fn = g_l.align, d.size_fn = g_l.size;
        d.style = cfg + static_cast<uintptr_t>(g_l.style);
        d.text = l.text.data(), d.text_len = l.text.size(), d.text_fnv = text::fnv64(l.text.data(), l.text.size());
        d.align = align;  // as the description: one way with the item's info, the other without
        d.node = g_l.node, d.shown = g_l.shown, d.align_field = g_l.align_field, d.wrap = g_l.wrap;
        d.flags = g_l.flags, d.flags2 = g_l.flags2, d.color = g_l.color, d.bits = g_l.bits, d.size_field = g_l.size_field;
        const uint32_t color = l.flags & kLineColorMask;
        const int64_t entry = color < kColors ? g_l.pal[color] : -1;
        if (entry >= 0 && game_read(cfg + static_cast<uintptr_t>(entry), &d.color_value)) d.colored = true;
        if ((l.flags & kLineSmall) && game_read(cfg + static_cast<uintptr_t>(g_l.small_size), &d.small_size) &&
            std::isfinite(d.small_size) && d.small_size > 0)
            d.small = true;
        uintptr_t node = 0;
        c.suppress_capture = true;
        const bool drawn = env().draw_text && env().draw_text(&d, &node);
        c.suppress_capture = false;
        if (!drawn) {
            lines_off("drawing a line into the game's item detail view faulted");
            return;
        }
        c.drawn[i] = true;
        c.nodes[i] = node;
        g_drawn.fetch_add(1, std::memory_order_relaxed);
    }
}

void on_after_stats_impl(bool has_info) {
    DetailCopy* c = current_detail();
    if (!c || !c->ok) return;
    if (g_probe_on.load(std::memory_order_relaxed)) probe_site("H2", has_info);
    prepare(*c);
    draw(*c, has_info, true);
}

void on_content_end_impl(bool has_info, uintptr_t rbp) {
    DetailCopy* c = current_detail();
    if (!c || !c->ok) return;
    c->content_end_seen = true;
    if (g_probe_on.load(std::memory_order_relaxed)) probe_site("H1", has_info);
    prepare(*c);
    draw(*c, has_info, false);
    if (g_probe_on.load(std::memory_order_relaxed)) probe_after_draw(*c, rbp);
}

void on_lines_append_impl(bool has_info, uintptr_t rbp) {
    DetailCopy* c = current_detail();
    if (!c || !c->ok || !compact_inline_body(*c)) return;
    if (g_probe_on.load(std::memory_order_relaxed)) probe_site("append", has_info);
    prepare(*c);
    draw(*c, has_info, true, true);
    draw(*c, has_info, false, true);
    if (g_probe_on.load(std::memory_order_relaxed)) probe_after_draw(*c, rbp, true);
}

void KILN_CALL on_after_stats(KilnRegisters* r, void*) { on_after_stats_impl(r && r->r15 != 0); }

void KILN_CALL on_content_end(KilnRegisters* r, void*) {
    on_content_end_impl(r && r->r15 != 0, r ? r->rbp : 0);
}

// Compact hover popups (e.g. Character/Chest itemViewerWindow, compact != 0) branch past H2 and H1 cleanly into
// DetailLinesAppend while mainContentArea is still open with auto-height size mode {1.0, 0.0}.
void KILN_CALL on_lines_append(KilnRegisters* r, void*) {
    on_lines_append_impl(r && r->r15 != 0, r ? r->rbp : 0);
}

// ---- values ----
thread_local DetailCopy* t_gate = nullptr;  // the occurrence whose stats block is drawing now (the details window's capture)
using StatFn = void (*)(const void*, float);
StatFn g_stat_next = nullptr;
int g_stats_hooks_state = 0;
using PowerFn = uint32_t (*)(float, float, uint32_t, const void*);
using ArmorFn = void (*)(int32_t*, const float*, uint32_t, const void*);
PowerFn g_power_next = nullptr;
ArmorFn g_armor_next = nullptr;

// The view an occurrence's tooltip providers get (false: no item) and its stamp.
bool occurrence_view(const DetailCopy& c, KilnUiItemView* out, ChainStamp* st) {
    KilnUiItemView v{};
    v.size = sizeof v;
    fill_view(c.raw, g_l.view, KUI_DETAIL_COPY, &v);
    if (v.item == 0) return false;
    ClientNow now{};
    if (env().client && env().client(&now)) {
        v.local_player = now.local_player;
        st->session = now.session;
        st->step = now.step;
    }
    KilnUiScreen screen{};
    if (env().screen && env().screen(&screen)) {
        v.screen = screen;
        st->frame = screen.frame + 1;  // the frame being built
    }
    v.session = st->session;
    v.frame = st->frame;
    *out = v;
    return true;
}

// The value providers over one occurrence, once: the product of their scales (each sees the product before it).
float run_values(const DetailCopy& c, float s) {
    if (!any(kListValues) || !env().call_scale) return s;
    KilnUiItemView v{};
    ChainStamp st;
    if (!occurrence_view(c, &v, &st)) return s;
    const auto list = providers(kListValues);
    if (any_wants_server_entity(*list)) prove_detail_server_entity(&v);  // kiln#249: for the providers that asked
    for (const auto& sp : *list) {
        Provider& p = *sp;
        if (!provider_live(p) || (p.item != 0 && p.item != v.item)) continue;
        CallState cs;
        cs.magic = kCallMagic;
        cs.provider = &p;
        KilnUiProviderContext ctx{};
        ctx.size = sizeof ctx;
        ctx.kind = kListValues;
        ctx.session = st.session;
        ctx.frame = st.frame;
        ctx.client_step = st.step;
        ctx.owner = p.owner;
        ctx.text = text_ops();
        ctx.reserved = &cs;
        KilnUiItemView view = v;
        if (!provider_wants_server_entity(p)) withhold_server_entity(&view);  // kiln#249: it did not ask
        float out = s;
        KilnResult rc = KILN_ERR_INTERNAL;
        bool called;
        {
            CallScope scope(&cs);
            called = env().call_scale(reinterpret_cast<KilnUiScaleFn>(p.fn), &ctx, &view, &out, p.user, &rc);
        }
        if (!env().owner_alive(p.owner)) continue;
        if (!called || rc == KILN_ERR_INTERNAL) {
            fault(p, called ? "returned an internal error" : "faulted");
            continue;
        }
        if (rc != KILN_OK) {
            refused(p, KUI_REJECTED);  // the scale before it stays
            continue;
        }
        if (!std::isfinite(out) || out < 0 || out > kScaleMax) {
            fault(p, "returned a scale outside 0..1000");
            continue;
        }
        s = out;
        succeeded(p);
    }
    return s;
}

float occurrence_scale(DetailCopy& c) {
    if (c.scaled) return c.scale;
    c.scaled = true;
    float s = run_values(c, 1.0f);
    if (g_probe_on.load(std::memory_order_relaxed)) s *= probe_scale();
    c.scale = std::isfinite(s) && s >= 0 && s <= kScaleMax ? s : 1.0f;
    return c.scale;
}

// The server's rounding (kiln.items' scale::apply, native/services/items/scale_logic.h): the nearest whole number,
// inside 0..2^30.
uint32_t scale_power(uint32_t v, float s) {
    const double r = std::floor(static_cast<double>(v) * s + 0.5);
    if (r <= 0) return 0;
    if (r >= 1073741824.0) return 1073741824u;
    return static_cast<uint32_t>(r);
}

// What a piece added to each value times s, added back to the values before it: kiln.items' apply_armor (the nearest
// whole number of the added part, inside int32).
void scale_run(int32_t* out, const int32_t* origin, const int64_t* added, float s) {
    for (uint32_t i = 0; i < kArmorValues; ++i) {
        double v = static_cast<double>(origin[i]) + std::floor(static_cast<double>(added[i]) * s + 0.5);
        if (v > 2147483647.0) v = 2147483647.0;
        if (v < -2147483648.0) v = -2147483648.0;
        out[i] = static_cast<int32_t>(v);
    }
}

// The occurrence whose numbers this thread computes now, when its scale is not 1: the innermost ItemDetail on this
// thread (another item's detail nested inside has its own). No detail on this thread (a job worker, the game's own
// damage and armour): none.
DetailCopy* scaling_detail() {
    if (!g_values_on.load(std::memory_order_relaxed)) return nullptr;
    DetailCopy* c = current_detail();
    return c && c->ok && c->scaled && c->scale != 1.0f ? c : nullptr;
}

void note_scaled(float before, float after) {
    g_scaled.fetch_add(1, std::memory_order_relaxed);
    if (g_probe_on.load(std::memory_order_relaxed)) probe_value(before, after);
}

// ItemDetail's entry: the occurrence's scale (the providers once), and the record's damage times it. The record is
// the copy ItemDetail's caller made for this call (docs/re/game-ui.md "Tooltip values"); values_exit puts it back at
// the address written here.
void values_enter(DetailCopy& c) {
    const float s = occurrence_scale(c);
    const int64_t off = g_view_damage.load(std::memory_order_acquire);
    if (s == 1.0f || off < 0 || !c.record) return;
    const uintptr_t at = c.record + static_cast<uintptr_t>(off);
    uint32_t was = 0;
    if (!game_read(at, &was) || was == 0) return;
    const uint32_t now = scale_power(was, s);
    if (now == was) return;
    if (!env().write || !env().write(at, &now, sizeof now)) {
        c.scale = 1.0f;  // the whole occurrence shows the game's numbers (the power and armour too), never half scaled
        static std::atomic<bool> said{false};
        if (!said.exchange(true))
            logf(KILN_LOG_WARN, "ui.tooltip: writing an item detail's damage failed; that view shows the game's numbers");
        return;
    }
    c.damage_at = at;
    c.damage_was = was;
    c.damage_now = now;
    note_scaled(static_cast<float>(was), static_cast<float>(now));
}

// ItemDetail returns (also when it unwinds): the record's damage back, unless the game wrote another value meanwhile.
void values_exit(DetailCopy& c) {
    const uintptr_t at = c.damage_at;
    if (!at) return;
    c.damage_at = 0;
    uint32_t cur = 0;
    if (game_read(at, &cur) && cur == c.damage_now && env().write) env().write(at, &c.damage_was, sizeof c.damage_was);
}

// The power formula's result inside a scaling occurrence: true = *r changed.
bool power_scaled(uint32_t* r) {
    DetailCopy* c = scaling_detail();
    if (!c) return false;
    const uint32_t now = scale_power(*r, c->scale);
    if (now == *r) return false;
    note_scaled(static_cast<float>(*r), static_cast<float>(now));
    *r = now;
    return true;
}

uint32_t hk_power(float damage_modifier, float speed_modifier, uint32_t level, const void* balancing) {
    uint32_t r = g_power_next(damage_modifier, speed_modifier, level, balancing);
    power_scaled(&r);
    return r;
}

// One armour add inside a scaling occurrence: the values before it (the add does not nest; another thread has its own).
struct ArmorCall {
    uintptr_t values = 0;
    bool armed = false;
    int32_t before[kArmorValues] = {};
};
thread_local ArmorCall t_armor{};

void armor_before_impl(void* values) {
    t_armor.armed = false;
    if (!values || !scaling_detail() || !env().read ||
        !env().read(t_armor.before, reinterpret_cast<uintptr_t>(values), sizeof t_armor.before))
        return;
    t_armor.values = reinterpret_cast<uintptr_t>(values);
    t_armor.armed = true;
}

// The run an add into `values` belongs to. The armour block adds a piece's base armour and then each perk into the same
// values, so an add that starts from what Kiln left there continues that run; any other add (a new array, or one the
// game zeroed for the next row) starts one, so a perk row's own number is that perk's part alone.
ArmorRun& armor_run(DetailCopy& c, uintptr_t values, const int32_t* before) {
    bool fresh = true;  // zeroed values: the game starts a piece or a row there
    for (uint32_t i = 0; i < kArmorValues && fresh; ++i) fresh = before[i] == 0;
    if (!fresh)
        for (ArmorRun& r : c.armor_runs)
            if (r.values == values && std::memcmp(r.last, before, sizeof r.last) == 0) return r;
    for (ArmorRun& r : c.armor_runs)
        if (r.values == values) r = ArmorRun{};  // that array's earlier run ended
    ArmorRun& r = c.armor_runs[c.armor_next++ % kArmorRuns];
    r = ArmorRun{};
    r.values = values;
    std::memcpy(r.origin, before, sizeof r.origin);
    return r;
}

void armor_after_impl(void* values, bool unwinding) {
    const bool armed = t_armor.armed && t_armor.values == reinterpret_cast<uintptr_t>(values);
    t_armor.armed = false;
    DetailCopy* c = armed && !unwinding ? scaling_detail() : nullptr;
    if (!c) return;
    int32_t now[kArmorValues] = {};
    if (!env().read || !env().read(now, t_armor.values, sizeof now)) return;
    ArmorRun& run = armor_run(*c, t_armor.values, t_armor.before);
    for (uint32_t i = 0; i < kArmorValues; ++i) run.added[i] += static_cast<int64_t>(now[i]) - t_armor.before[i];
    int32_t scaled[kArmorValues];
    scale_run(scaled, run.origin, run.added, c->scale);
    const bool changed = std::memcmp(scaled, now, sizeof now) != 0;
    if (changed && (!env().write || !env().write(t_armor.values, scaled, sizeof scaled))) {
        run = ArmorRun{};  // the game's values stay; a later add there starts afresh
        return;
    }
    std::memcpy(run.last, scaled, sizeof run.last);
    if (!changed) return;
    int64_t added = 0, after = 0;
    for (uint32_t i = 0; i < kArmorValues; ++i) {
        added += static_cast<int64_t>(now[i]) - t_armor.before[i];
        after += static_cast<int64_t>(scaled[i]) - t_armor.before[i];
    }
    note_scaled(static_cast<float>(added), static_cast<float>(after));
}

void hk_armor(int32_t* values, const float* shares, uint32_t level, const void* balancing) {
    armor_before_impl(values);
    g_armor_next(values, shares, level, balancing);
    armor_after_impl(values, false);
}

// ---- perks (ui.tooltip.perks) ----
constexpr uint32_t kPerkMask = (1u << KUI_PERK_SLOTS) - 1;

// The perks providers over one occurrence, once at ItemDetail's entry: the slots they replaced and the ids (each sees
// the slots so far). Nothing else happens here: the walks read them when the game builds the view.
void perks_enter(DetailCopy& c) {
    c.perks_mask = c.perks_shown = 0;
    if (!any(kListPerks) || !env().call_perks) return;
    KilnUiItemView v{};
    ChainStamp st;
    if (!occurrence_view(c, &v, &st)) return;
    const auto list = providers(kListPerks);
    if (any_wants_server_entity(*list)) prove_detail_server_entity(&v);  // kiln#249: for the providers that asked
    KilnUiPerkSlots acc{};
    acc.size = sizeof acc;
    for (const auto& sp : *list) {
        Provider& p = *sp;
        if (!provider_live(p) || (p.item != 0 && p.item != v.item)) continue;
        CallState cs;
        cs.magic = kCallMagic;
        cs.provider = &p;
        KilnUiProviderContext ctx{};
        ctx.size = sizeof ctx;
        ctx.kind = kListPerks;
        ctx.session = st.session;
        ctx.frame = st.frame;
        ctx.client_step = st.step;
        ctx.owner = p.owner;
        ctx.text = text_ops();
        ctx.reserved = &cs;
        KilnUiItemView view = v;
        if (!provider_wants_server_entity(p)) withhold_server_entity(&view);  // kiln#249: it did not ask
        KilnUiPerkSlots out = acc;
        KilnResult rc = KILN_ERR_INTERNAL;
        bool called;
        {
            CallScope scope(&cs);
            called = env().call_perks(reinterpret_cast<KilnUiPerksFn>(p.fn), &ctx, &view, &out, p.user, &rc);
        }
        if (!env().owner_alive(p.owner)) continue;
        if (!called || rc == KILN_ERR_INTERNAL) {
            fault(p, called ? "returned an internal error" : "faulted");
            continue;
        }
        if (rc != KILN_OK) {
            refused(p, KUI_REJECTED);  // the slots before it stay
            continue;
        }
        if (out.size != sizeof out || (out.mask & ~kPerkMask) || out.reserved != 0) {
            fault(p, "wrote invalid perk slots");
            continue;
        }
        acc = out;
        succeeded(p);
    }
    for (uint32_t i = 0; i < KUI_PERK_SLOTS; ++i) c.perk_set[i] = (acc.mask >> i) & 1 ? acc.perks[i] : 0;
    c.perks_mask = acc.mask;
}

// The ids a redirected walk reads: the type's (at `slots`, where the game's walk pointed) with the occurrence's replaced
// slots overlaid, then zeros (the game skips an id 0, as a type slot without a perk).
bool perk_walk_ids(DetailCopy& c, uintptr_t slots) {
    uint32_t type[KUI_PERK_SLOTS] = {};
    if (!env().read || !env().read(type, slots, sizeof type)) return false;
    for (uint32_t i = 0; i < kPerkWalk; ++i)
        c.perk_ids[i] = i >= KUI_PERK_SLOTS ? 0 : (c.perks_mask >> i) & 1 ? c.perk_set[i] : type[i];
    return true;
}

// The occurrence whose walk over the type's ids (`slots`, the walk's pointer; `info` the ItemInfo it came from) of
// `record` reads its own ids, with the walks' bound (the record's available count, 5 at most): null = leave it the game's.
DetailCopy* perk_walk(uintptr_t slots, uintptr_t info, uintptr_t record, uint32_t* available) {
    if (!g_perks_on.load(std::memory_order_acquire)) return nullptr;
    const int64_t ids = g_perk_ids.load(std::memory_order_acquire);
    const int64_t avail = g_perk_available.load(std::memory_order_acquire);
    if (ids <= 0 || avail < 0 || !info || slots != info + static_cast<uintptr_t>(ids)) return nullptr;
    DetailCopy* c = detail_of(record);
    uint8_t n = 0;
    if (!c || !c->ok || !c->perks_mask || !game_read(record + static_cast<uintptr_t>(avail), &n) || n > KUI_PERK_SLOTS ||
        !perk_walk_ids(*c, slots))
        return nullptr;
    *available = n;
    return c;
}

// The rows' walk (ui/DetailPerkRows): *slots is r8 = r13 (ItemInfo) + perkIds; the stats model's first qword (rdi) is
// the record. True = *slots points at the occurrence's ids (the store and every later slot read take it).
bool perk_rows(uintptr_t* slots, uintptr_t info, uintptr_t model) {
    uintptr_t record = 0;
    uint32_t n = 0;
    if (!g_perks_on.load(std::memory_order_acquire) || !game_read(model, &record)) return false;
    DetailCopy* c = perk_walk(*slots, info, record, &n);
    if (!c) return false;
    *slots = reinterpret_cast<uintptr_t>(c->perk_ids);
    c->perks_shown |= c->perks_mask & ((1u << n) - 1);  // the replaced slots the rows reach
    g_perk_walks.fetch_add(1, std::memory_order_relaxed);
    return true;
}

// The shares' walk (ui/DetailPerkShares): *slot is r13, at the first slot rdi (ItemInfo) + perkIds; r15 the record. The
// later slots follow from the first (r13 + 4 per slot; rdi holds the ItemInfo only on that pass).
bool perk_shares(uintptr_t* slot, uintptr_t info, uintptr_t record) {
    uint32_t n = 0;
    DetailCopy* c = perk_walk(*slot, info, record, &n);
    if (!c) return false;
    *slot = reinterpret_cast<uintptr_t>(c->perk_ids);
    g_perk_walks.fetch_add(1, std::memory_order_relaxed);
    return true;
}

void KILN_CALL on_perk_rows(KilnRegisters* r, void*) {
    if (r) perk_rows(&r->r8, r->r13, r->rdi);
}
void KILN_CALL on_perk_shares(KilnRegisters* r, void*) {
    if (r) perk_shares(&r->r13, r->rdi, r->r15);
}

void on_stats_open_impl(bool has_info) {
    DetailCopy* c = current_detail();
    if (g_probe_on.load(std::memory_order_relaxed)) probe_site("gate", has_info);
    t_gate = c && c->ok && item_detail_on() ? c : nullptr;
}

void KILN_CALL on_stats_open(KilnRegisters* r, void*) { on_stats_open_impl(r && r->r15 != 0); }

void KILN_CALL on_stats_close(KilnRegisters*, void*) { t_gate = nullptr; }

struct StatCall {
    DetailCopy* c = nullptr;
    bool capture = false;
};
struct StatCallStack {
    static constexpr size_t kMax = 16;
    StatCall items[kMax]{};
    size_t depth = 0;
    uint32_t overflow = 0;
};
thread_local StatCallStack t_stat_calls{};

// The number as the game draws it (the values already scaled it at its source): Kiln's item details window captures it.
void stat_before_impl(float* value) {
    DetailCopy* c = t_gate;
    const bool match = c && c == current_detail();
    const bool cap = match && item_detail_on();
    if (t_stat_calls.depth >= StatCallStack::kMax) {
        ++t_stat_calls.overflow;
        return;
    }
    t_stat_calls.items[t_stat_calls.depth++] = StatCall{c, cap};
    if (cap) item_detail_stat_begin(*c, *value);
}

void stat_after_impl() {
    if (t_stat_calls.overflow > 0) {
        --t_stat_calls.overflow;
        return;
    }
    if (t_stat_calls.depth == 0) return;
    const StatCall sc = t_stat_calls.items[--t_stat_calls.depth];
    if (sc.capture && sc.c) item_detail_stat_end(*sc.c);
}

void hk_stat_value(const void* label, float value) {
    DetailCopy* c = t_gate;
    if (c && c == current_detail() && item_detail_on()) item_detail_stat(*c, value, g_stat_next, label);
    else g_stat_next(label, value);
}

// ---- installs ----
using Allowed = bool (*)(const char*);

bool install_lines_natives(Allowed allowed) {
    std::lock_guard lk(g_mu);
    if (g_lines_state) return g_lines_state > 0;
    std::string why;
    if (!env().layout_supported || !env().layout_supported()) why = "private UI layout is not measured for this client image";
    else if (!allowed(kLinesRow)) why = "the capability is off or held";
    else if (!load_lines_layout(&why)) {
    } else if (!detail_hook_install()) why = "the item detail view could not be hooked";
    else if (const KilnGateFunctionsApi* api = gf_api()) {
        auto h1 = gf::ui::itemDetail::tap_contentEnd::observe(
            api, 0, [](const gf::ui::itemDetail::tap_contentEnd::Event& ev) {
                on_content_end_impl(ev.itemInfo != nullptr, reinterpret_cast<uintptr_t>(ev.frameBase));
            },
            0, 0, "ui.tooltip/DetailContentEnd");
        gf::Subscription h2, app;
        bool ok = static_cast<bool>(h1);
        if (ok && g_l.h2) {
            h2 = gf::ui::itemDetail::tap_afterStats::observe(
                api, 0, [](const gf::ui::itemDetail::tap_afterStats::Event& ev) {
                    on_after_stats_impl(ev.itemInfo != nullptr);
                },
                0, 0, "ui.tooltip/DetailAfterStats");
            ok = static_cast<bool>(h2);
        }
        if (ok && g_l.append) {
            app = gf::ui::itemDetail::tap_linesAppend::observe(
                api, 0, [](const gf::ui::itemDetail::tap_linesAppend::Event& ev) {
                    on_lines_append_impl(ev.itemInfo != nullptr, reinterpret_cast<uintptr_t>(ev.frameBase));
                },
                0, 0, "ui.tooltip/DetailLinesAppend");
            ok = static_cast<bool>(app);
        }
        if (!ok) {
            app.reset();
            h2.reset();
            h1.reset();
            why = "hooking the detail view's content end failed";
        } else {
            auto& subs = tt_gf_subs();
            subs.content_end = std::move(h1);
            subs.after_stats = std::move(h2);
            subs.lines_append = std::move(app);
        }
    } else {
        KilnResult rc =
            env().hook_mid ? env().hook_mid(g_l.h1, "ui.tooltip/DetailContentEnd", &on_content_end) : KILN_ERR_UNAVAILABLE;
        if (rc == KILN_OK && g_l.h2) rc = env().hook_mid(g_l.h2, "ui.tooltip/DetailAfterStats", &on_after_stats);
        if (rc == KILN_OK && g_l.append) rc = env().hook_mid(g_l.append, "ui.tooltip/DetailLinesAppend", &on_lines_append);
        if (rc != KILN_OK) why = "hooking the detail view's content end failed";
    }
    if (!why.empty()) {
        g_lines_state = -1;
        g_lines_why = why;
        logf(KILN_LOG_WARN, "ui.tooltip: no native tooltip lines: %s; lines show in Kiln's Item details window", why.c_str());
        return false;
    }
    g_lines_state = 1;
    g_lines_on.store(true, std::memory_order_release);
    logf(KILN_LOG_INFO, "ui.tooltip: native tooltip lines on (inside the item detail's scrolled content%s)",
         g_l.h2 ? ", AfterStats between the stats and the description" : "; no AfterStats place: such lines go last");
    return true;
}

// Shared hooks: capture must not install a second stat detour or pretend scaling is enabled.
bool install_stats_hooks() { // g_mu held
    if (g_stats_hooks_state) return g_stats_hooks_state > 0;
    g_stats_hooks_state = -1;
    uintptr_t gate = 0, h2 = 0, h4 = 0;
    if (!load_view_layout(&g_l.view) || !sig_symbol("ui/DetailStatsBlockCall", &gate) ||
        !sig_symbol("ui/DetailAfterStats", &h2) || !sig_symbol("ui/StatValueDraw", &h4) ||
        !detail_hook_install()) return false;
    if (const KilnGateFunctionsApi* api = gf_api()) {
        auto open_sub = gf::ui::itemDetail::tap_statsBlockCall::observe(
            api, 0, [](const gf::ui::itemDetail::tap_statsBlockCall::Event& ev) {
                on_stats_open_impl(ev.itemInfo != nullptr);
            },
            0, 0, "ui.tooltip/DetailStatsBlockCall");
        auto close_sub = open_sub ? gf::ui::itemDetail::tap_afterStats::observe(
                                        api, 0, [](const gf::ui::itemDetail::tap_afterStats::Event&) { t_gate = nullptr; },
                                        0, 0, "ui.tooltip/DetailStatsBlockEnd")
                                  : gf::Subscription{};
        // Subscribe after first, then before, for StatValueDraw.
        auto stat_after = close_sub ? gf::ui::statValueDraw::after(
                                          api, 0, [](const gf::ui::statValueDraw::AfterEvent&) { stat_after_impl(); },
                                          0, 0, "ui.tooltip/StatValueDraw")
                                    : gf::Subscription{};
        auto stat_before = stat_after ? gf::ui::statValueDraw::before(
                                            api, 0, [](gf::ui::statValueDraw::BeforeEvent& ev) {
                                                stat_before_impl(&ev.value);
                                            },
                                            0, 0, "ui.tooltip/StatValueDraw")
                                      : gf::Subscription{};
        if (!open_sub || !close_sub || !stat_after || !stat_before) {
            stat_before.reset();
            stat_after.reset();
            close_sub.reset();
            open_sub.reset();
            return false;
        }
        auto& subs = tt_gf_subs();
        subs.stats_open = std::move(open_sub);
        subs.stats_close = std::move(close_sub);
        subs.stat_after = std::move(stat_after);
        subs.stat_before = std::move(stat_before);
    } else {
        if (!env().hook_mid || !env().hook_raw) return false;
        KilnResult rc = env().hook_mid(gate, "ui.tooltip/DetailStatsBlockCall", &on_stats_open);
        if (rc == KILN_OK) rc = env().hook_mid(h2, "ui.tooltip/DetailStatsBlockEnd", &on_stats_close);
        if (rc == KILN_OK) rc = env().hook_raw(h4, "ui.tooltip/StatValueDraw", 0,
            reinterpret_cast<void*>(&hk_stat_value), reinterpret_cast<void**>(&g_stat_next));
        if (rc != KILN_OK || !g_stat_next) return false;
    }
    g_l.gate = gate; g_l.h4 = h4;
    if (!g_l.h2) g_l.h2 = h2;
    g_stats_hooks_state = 1;
    return true;
}

// The values' sites: the ItemDetail link (its entry and return), the power formula and the armour add. g_mu held.
bool install_values_hooks(std::string* why) {
    uintptr_t power = 0, armor = 0;
    int64_t damage = -1;
    if (!load_view_layout(&g_l.view)) return *why = "the item view constants did not resolve", false;
    if (!sig_symbol("ui/DetailPower", &power) || !sig_symbol("ui/DetailArmorAdd", &armor) || !cst("ui/view.damage", &damage) ||
        damage < 0 || damage > static_cast<int64_t>(kViewBytes) - 4)
        return *why = "the item power formula, the armour add or the item view's damage did not resolve", false;
    // the armour add's values are ArmorSetup's shares, one int32 each: a build whose shares are not the nine Kiln scales
    // refuses the values (power included) rather than scale part of a piece
    if (int64_t is_set = -1; !cst("ui/armor.isSet", &is_set) || is_set != 4 * static_cast<int64_t>(kArmorValues))
        return *why = "this build's item armour is not the nine values Kiln scales (sigdb ui/armor.isSet)", false;
    if (!detail_hook_install()) return *why = "the item detail view could not be hooked", false;
    g_view_damage.store(damage, std::memory_order_release);  // before the hooks: an occurrence's entry reads it
    if (const KilnGateFunctionsApi* api = gf_api()) {
        auto power_sub = gf::ui::detailPower::after(
            api, 0, [](gf::ui::detailPower::AfterEvent& ev) {
                if (ev.unwinding()) return;
                uint32_t r = ev.result();
                if (power_scaled(&r)) ev.set_result(r);
            },
            0, 0, "ui.tooltip/DetailPower");
        // after first, then before (an after without its before does nothing)
        auto armor_after = power_sub ? gf::ui::detailArmorAdd::after(
                                           api, 0, [](gf::ui::detailArmorAdd::AfterEvent& ev) {
                                               armor_after_impl(ev.values, ev.unwinding());
                                           },
                                           0, 0, "ui.tooltip/DetailArmorAdd")
                                     : gf::Subscription{};
        auto armor_before = armor_after ? gf::ui::detailArmorAdd::before(
                                              api, 0, [](gf::ui::detailArmorAdd::BeforeEvent& ev) {
                                                  armor_before_impl(ev.values);
                                              },
                                              0, 0, "ui.tooltip/DetailArmorAdd")
                                        : gf::Subscription{};
        if (!power_sub || !armor_after || !armor_before) {
            armor_before.reset();
            armor_after.reset();
            power_sub.reset();
            g_view_damage.store(-1, std::memory_order_release);
            return *why = "hooking the item power formula or the armour add failed", false;
        }
        auto& subs = tt_gf_subs();
        subs.power_after = std::move(power_sub);
        subs.armor_after = std::move(armor_after);
        subs.armor_before = std::move(armor_before);
    } else {
        KilnResult rc = env().hook_raw ? env().hook_raw(power, "ui.tooltip/DetailPower", 0, reinterpret_cast<void*>(&hk_power),
                                                        reinterpret_cast<void**>(&g_power_next))
                                       : KILN_ERR_UNAVAILABLE;
        if (rc == KILN_OK) rc = env().hook_raw(armor, "ui.tooltip/DetailArmorAdd", 0, reinterpret_cast<void*>(&hk_armor),
                                               reinterpret_cast<void**>(&g_armor_next));
        if (rc != KILN_OK || !g_power_next || !g_armor_next) {
            g_view_damage.store(-1, std::memory_order_release);
            return *why = "hooking the item power formula or the armour add failed", false;
        }
    }
    return true;
}

bool install_values_natives(Allowed allowed) {
    std::lock_guard lk(g_mu);
    if (g_values_state) return g_values_state > 0;
    std::string why;
    if (!env().layout_supported || !env().layout_supported()) why = "private UI layout is not measured for this client image";
    else if (!allowed(kValuesRow)) why = "the capability is off or held";
    else install_values_hooks(&why);
    if (!why.empty()) {
        g_values_state = -1; g_values_why = why;
        logf(KILN_LOG_WARN, "ui.tooltip: no tooltip values: %s; the game's own numbers show", why.c_str());
        return false;
    }
    g_values_state = 1;
    g_values_on.store(true, std::memory_order_release);
    logf(KILN_LOG_INFO, "ui.tooltip: tooltip values on (the item detail's power and armour, where the client computes them)");
    return true;
}

// The perks' sites: the ItemDetail link and the two walks. g_mu held.
bool install_perks_hooks(std::string* why) {
    uintptr_t rows = 0, shares = 0;
    int64_t ids = -1, available = -1;
    // the occurrence's view (the providers' item and entity): its own, also when no lines or values provider loaded it
    if (!load_view_layout(&g_l.view)) return *why = "the item view constants did not resolve", false;
    if (!sig_symbol("ui/DetailPerkRows", &rows) || !sig_symbol("ui/DetailPerkShares", &shares))
        return *why = "the item detail's perk walks did not resolve", false;
    if (!cst("ui/info.perkIds", &ids) || ids <= 0 || ids > 0x10000 || !cst("ui/detail.available", &available) ||
        available < 0 || available >= static_cast<int64_t>(kViewBytes))
        return *why = "the item's perk ids or the detail record's available count did not resolve", false;
    if (!detail_hook_install()) return *why = "the item detail view could not be hooked", false;
    g_perk_ids.store(ids, std::memory_order_release);  // before the hooks: a walk reads them
    g_perk_available.store(available, std::memory_order_release);
    const auto unresolve = [] {
        g_perk_ids.store(-1, std::memory_order_release);
        g_perk_available.store(-1, std::memory_order_release);
    };
    if (const KilnGateFunctionsApi* api = gf_api()) {
        // both or neither: the rows and the main number never disagree about a copy's perks
        auto rows_sub = gf::ui::detailPerkRows::tap_perkIds::modify(
            api, 0, [](gf::ui::detailPerkRows::tap_perkIds::ModifyEvent& ev) {
                uintptr_t s = reinterpret_cast<uintptr_t>(ev.slots);
                if (perk_rows(&s, reinterpret_cast<uintptr_t>(ev.itemInfo), reinterpret_cast<uintptr_t>(ev.model)))
                    ev.slots = reinterpret_cast<void*>(s);
            },
            0, 0, "ui.tooltip/DetailPerkRows");
        auto shares_sub = rows_sub ? gf::ui::detailPerkShares::tap_perkIds::modify(
                                         api, 0, [](gf::ui::detailPerkShares::tap_perkIds::ModifyEvent& ev) {
                                             uintptr_t s = reinterpret_cast<uintptr_t>(ev.slot);
                                             if (perk_shares(&s, reinterpret_cast<uintptr_t>(ev.itemInfo),
                                                             reinterpret_cast<uintptr_t>(ev.record)))
                                                 ev.slot = reinterpret_cast<void*>(s);
                                         },
                                         0, 0, "ui.tooltip/DetailPerkShares")
                                   : gf::Subscription{};
        if (!rows_sub || !shares_sub) {
            shares_sub.reset();
            rows_sub.reset();
            unresolve();
            return *why = "hooking the item detail's perk walks failed", false;
        }
        auto& subs = tt_gf_subs();
        subs.perk_rows = std::move(rows_sub);
        subs.perk_shares = std::move(shares_sub);
    } else {
        const KilnResult rows_rc =
            env().hook_mid ? env().hook_mid(rows, "ui.tooltip/DetailPerkRows", &on_perk_rows) : KILN_ERR_UNAVAILABLE;
        const KilnResult rc =
            rows_rc == KILN_OK ? env().hook_mid(shares, "ui.tooltip/DetailPerkShares", &on_perk_shares) : rows_rc;
        if (rc != KILN_OK) {
            unresolve();  // a link already in does nothing without them
            return *why = "hooking the item detail's perk walks failed", false;
        }
    }
    return true;
}

// The perks need the sigdb qualification on top of the row: the walks' registers and the bound were measured on these
// builds only (an unqualified build refuses, the rows stay the type's and Kiln.Blocks' lines say what differs).
bool install_perks_natives(Allowed allowed) {
    std::lock_guard lk(g_mu);
    if (g_perks_state) return g_perks_state > 0;
    std::string why, q;
    if (!env().layout_supported || !env().layout_supported()) why = "private UI layout is not measured for this client image";
    else if (!allowed(kPerksRow)) why = "the capability is off or held";
    else if (!env().qualified || !env().qualified(kPerksRow, &q))
        why = "the item detail's perk walks are not measured on this client build" + (q.empty() ? std::string() : ": " + q);
    else install_perks_hooks(&why);
    if (!why.empty()) {
        g_perks_state = -1;
        g_perks_why = why;
        logf(KILN_LOG_WARN, "ui.tooltip: no perk rows of a copy: %s; the game's rows show the item type's perks", why.c_str());
        return false;
    }
    g_perks_state = 1;
    g_perks_on.store(true, std::memory_order_release);
    logf(KILN_LOG_INFO, "ui.tooltip: perk rows on (the item detail's enhancement rows and perk shares read a copy's own perks)");
    return true;
}

bool feature_allowed(const char* name) { return env().feature_open && env().feature_open(name); }
bool row_allowed(const char* name) { return env().row_available && env().row_available(name); }

// kiln.ui.values' installer of the values list: the first tooltip_values provider installs the value sites.
bool install_values_list(uint32_t list) { return list == kListValues && install_values_natives(&row_allowed); }
struct ValuesInstaller {
    ValuesInstaller() { set_installer(kListValues, &install_values_list); }
} g_values_installer;
// The first tooltip_perks provider installs the perk walks' sites.
bool install_perks_list(uint32_t list) { return list == kListPerks && install_perks_natives(&row_allowed); }
struct PerksInstaller {
    PerksInstaller() { set_installer(kListPerks, &install_perks_list); }
} g_perks_installer;

// ============================================================================================ the tooltip probe
// The guided client session's build (TOOLTIPS.md §9): a fixed test block drawn through the native path above, in
// phases the player steps through with one key, and kiln.log lines that answer the session's questions. Switched on
// only by KILN_TOOLTIP_PROBE or kiln.json "tooltipProbe" (ui_values_service.cpp); never in a normal start.
enum Phase : uint32_t { kPhOff, kPhShort, kPhSixteen, kPhLongEnglish, kPhLongGerman, kPhColors, kPhAfterStats, kPhValues, kPhases };
const char* const kPhaseNames[kPhases] = {"off", "short", "16-lines", "long-english", "long-german", "colours",
                                          "after-stats", "values-x2"};

struct Probe {
    uint32_t vk = 0;
    bool was_down = false;
    uint32_t phase = kPhOff;
    uint64_t changes = 0;  // phase changes (a RECT line is written once per phase and item)
    // what was logged last (each line only when its content changes)
    std::string detail, site[6], drawn, model, header, rect_key;
    uint32_t stable = 0;  // H1 occurrences since the item or the phase changed
    uint32_t values_logged = 0;
    std::string values_key;
    float values_seen[8] = {};
};
Probe g_probe;

const char* const kSixteenLines[16] = {
    "Kiln probe line 1 of 16",  "Kiln probe line 2 of 16",  "Kiln probe line 3 of 16",  "Kiln probe line 4 of 16",
    "Kiln probe line 5 of 16",  "Kiln probe line 6 of 16",  "Kiln probe line 7 of 16",  "Kiln probe line 8 of 16",
    "Kiln probe line 9 of 16",  "Kiln probe line 10 of 16", "Kiln probe line 11 of 16", "Kiln probe line 12 of 16",
    "Kiln probe line 13 of 16", "Kiln probe line 14 of 16", "Kiln probe line 15 of 16", "Kiln probe line 16 of 16 (the last)"};
constexpr const char* kLongEnglish =
    "Kiln probe, long English line: this sentence is deliberately much longer than the item detail panel is wide, so the "
    "game has to wrap it onto several lines at the panel's border; no word may run past the edge, and the scrollbar has "
    "to reach its very last word.";
constexpr const char* kLongGerman =
    "Kiln-Probe, lange deutsche Zeile: Dieser Satz ist absichtlich viel länger als das Detailfenster breit ist, damit "
    "das Spiel ihn am Rand umbricht; Umlaute wie ä, ö, ü und das ß müssen lesbar bleiben, kein Wort darf über den Rand "
    "hinauslaufen, und der Bildlauf muss bis zum letzten Wort reichen.";

void push_line(DetailCopy& c, const char* s, uint32_t flags) {
    if (c.native_count >= kNativeLines) return;
    c.native[c.native_count++] = NativeLine{std::string_view(s), flags};
}

void probe_fill(DetailCopy& c) {
    switch (g_probe.phase) {
        case kPhShort: push_line(c, "Kiln probe: one short line", 0); break;
        case kPhSixteen:
            for (const char* s : kSixteenLines) push_line(c, s, 0);
            break;
        case kPhLongEnglish: push_line(c, kLongEnglish, 0); break;
        case kPhLongGerman: push_line(c, kLongGerman, 0); break;
        case kPhColors:
            push_line(c, "Default colour (the description's)", kColorDefault);
            push_line(c, "Positive: +12 % fire damage (the Uncommon colour)", kColorPositive);
            push_line(c, "Negative: -5 % attack speed (the default colour until Q6)", kColorNegative);
            push_line(c, "Common", kColorCommon);
            push_line(c, "Uncommon", kColorUncommon);
            push_line(c, "Rare", kColorRare);
            push_line(c, "Epic", kColorEpic);
            push_line(c, "Legendary", kColorLegendary);
            push_line(c, "Unique", kColorUnique);
            push_line(c, "Muted (the no-rarity colour)", kColorMuted);
            push_line(c, "Small text in the default colour", kColorDefault | kLineSmall);
            push_line(c, "Buff positive tint (raw 8 bytes)", kColorBuffPositive);
            push_line(c, "Buff negative tint (raw 8 bytes)", kColorBuffNegative);
            break;
        case kPhAfterStats:
            push_line(c, "Kiln probe: between the stats and the description (AfterStats)", kLineAfterStats);
            push_line(c, "Kiln probe: after the last vanilla line (End)", 0);
            break;
        case kPhValues: push_line(c, "Kiln probe: the damage and armour above show doubled", kColorPositive); break;
        default: break;
    }
}

float probe_scale() { return g_probe.phase == kPhValues ? 2.0f : 1.0f; }

uint32_t tid() { return env().thread_id ? env().thread_id() : 0; }

template <class T>
T rd(uintptr_t at, T fallback = T{}) {
    T v{};
    return at && game_read(at, &v) ? v : fallback;
}

void key_tick() {
    if (!g_probe.vk || !env().key_down) return;
    const bool down = env().key_down(g_probe.vk);
    if (down && !g_probe.was_down) {
        g_probe.phase = (g_probe.phase + 1) % kPhases;
        ++g_probe.changes;
        g_probe.stable = 0;
        g_probe.values_logged = 0;
        logf(KILN_LOG_INFO, "tooltip-probe: PHASE %s (%u of %u)", kPhaseNames[g_probe.phase], g_probe.phase, kPhases - 1);
    }
    g_probe.was_down = down;
}

std::string detail_key(const DetailCopy& c, bool* has) {
    KilnUiItemView v{};
    v.size = sizeof v;
    fill_view(c.raw, g_l.view, KUI_DETAIL_COPY, &v);
    const uintptr_t rec = c.record;
    const uint32_t compact = g_l.detail_compact >= 0 ? rd<uint32_t>(rec + g_l.detail_compact) : 0xffffffffu;
    uintptr_t mode_ptr = g_l.detail_mode >= 0 ? rd<uintptr_t>(rec + g_l.detail_mode) : 0;
    char mode[16] = "none";
    if (mode_ptr) std::snprintf(mode, sizeof mode, "%u", rd<uint32_t>(mode_ptr, 0xffffffffu));
    const uint32_t avail = g_l.detail_available >= 0 ? rd<uint8_t>(rec + g_l.detail_available) : 0;
    const uint32_t unl = g_l.detail_unlocked >= 0 ? rd<uint8_t>(rec + g_l.detail_unlocked) : 0;
    char s[200];
    std::snprintf(s, sizeof s, "mode=%s compact=%u item=%u pide=%u lvl=%u rar=%u perks=%u/%u", mode, compact, v.item,
                  v.client_entity, v.level, v.rarity, avail, unl);
    *has = v.item != 0;
    return s;
}

void probe_detail(DetailCopy& c) {
    key_tick();
    bool has = false;
    const std::string k = detail_key(c, &has);
    if (k != g_probe.detail) {
        g_probe.detail = k;
        g_probe.stable = 0;
        g_probe.values_logged = 0;
        logf(KILN_LOG_INFO, "tooltip-probe: DETAIL %s phase=%s", k.c_str(), kPhaseNames[g_probe.phase]);
    }
}

int site_index(const char* s) {
    return !std::strcmp(s, "H1")     ? 0
         : !std::strcmp(s, "H2")     ? 1
         : !std::strcmp(s, "H3")     ? 2
         : !std::strcmp(s, "H5")     ? 3
         : !std::strcmp(s, "append") ? 4
                                     : 5;
}

void probe_site(const char* site, bool has_info) {
    const std::string key = g_probe.detail + " " + kPhaseNames[g_probe.phase];
    std::string& last = g_probe.site[site_index(site)];
    if (last == key) return;
    last = key;
    logf(KILN_LOG_INFO, "tooltip-probe: SITE %s tid=%u r15=%s %s", site, tid(), has_info ? "info" : "0",
         g_probe.detail.c_str());
}

void on_probe_model_impl(bool has_info, uintptr_t m) {
    DetailCopy* c = current_detail();
    if (!c || !c->ok) return;
    probe_site("H3", has_info);
    if (g_probe.model == g_probe.detail || g_l.model_rows < 0 || g_l.model_stride <= 0) return;
    g_probe.model = g_probe.detail;
    char s[700];
    int n = std::snprintf(s, sizeof s, "tooltip-probe: MODEL available=%u unlocked=%u base=%u",
                          g_l.model_available >= 0 ? rd<uint8_t>(m + g_l.model_available) : 0,
                          g_l.model_unlocked >= 0 ? rd<uint8_t>(m + g_l.model_unlocked) : 0,
                          g_l.model_base >= 0 ? rd<uint32_t>(m + g_l.model_base) : 0);
    for (int i = 0; i < 5 && n > 0 && n < static_cast<int>(sizeof s) - 120; ++i) {
        const uintptr_t row = m + static_cast<uintptr_t>(g_l.model_rows + i * g_l.model_stride);
        uint32_t w[6] = {};
        for (int k = 0; k < 6; ++k) w[k] = rd<uint32_t>(row + 0x48 + 4 * k);
        float f = 0;
        std::memcpy(&f, &w[0], 4);
        n += std::snprintf(s + n, sizeof s - n, " | row%d lvl=%u +48=%08x(%g) %08x %08x %08x %08x %08x", i,
                           rd<uint32_t>(row + 8), w[0], f, w[1], w[2], w[3], w[4], w[5]);
    }
    logf(KILN_LOG_INFO, "%s", s);
}

void on_probe_header_impl(bool has_info, uintptr_t rbp) {
    DetailCopy* c = current_detail();
    if (!c || !c->ok) return;
    probe_site("H5", has_info);
    if (g_probe.header == g_probe.detail || g_l.header_model < 0 || g_l.header_color < 0) return;
    g_probe.header = g_probe.detail;
    const uint64_t color = rd<uint64_t>(rbp + static_cast<uintptr_t>(g_l.header_model + g_l.header_color));
    logf(KILN_LOG_INFO, "tooltip-probe: HEADER colour=%016llx %s", static_cast<unsigned long long>(color),
         g_probe.detail.c_str());
}

void KILN_CALL on_probe_model(KilnRegisters* r, void*) { on_probe_model_impl(r && r->r15 != 0, r ? r->rax : 0); }

void KILN_CALL on_probe_header(KilnRegisters* r, void*) { on_probe_header_impl(r && r->r15 != 0, r ? r->rbp : 0); }

void rect_text(char* out, size_t cap, uintptr_t node) {
    float q[4] = {NAN, NAN, NAN, NAN};
    if (!node || !g_l.rect || !env().node_rect || !env().node_rect(g_l.rect, node, q)) {
        std::snprintf(out, cap, "none");
        return;
    }
    std::snprintf(out, cap, "%.1f,%.1f %.1fx%.1f", q[0], q[1], q[2], q[3]);
}

uintptr_t scope_node(uintptr_t rbp, int64_t scope) {
    return scope < 0 ? 0 : rd<uintptr_t>(rbp + static_cast<uintptr_t>(scope) + 8);  // the UiNode at scope object +8
}

void probe_after_draw(const DetailCopy& c, uintptr_t rbp, bool compact_view) {
    uint32_t n = 0;
    for (uint32_t i = 0; i < c.native_count; ++i) n += c.drawn[i];
    char d[96];
    std::snprintf(d, sizeof d, "n=%u of %u phase=%s", n, c.native_count, kPhaseNames[g_probe.phase]);
    if (g_probe.drawn != d) {
        g_probe.drawn = d;
        logf(KILN_LOG_INFO, "tooltip-probe: DRAW %s lines_on=%d", d, g_lines_on.load() ? 1 : 0);
    }
    // the layout settles over a few frames: one RECT line per item and phase, 30 occurrences after it changed
    if (++g_probe.stable != 30) return;
    char a[64], b[64];
    rect_text(a, sizeof a, compact_view ? 0 : scope_node(rbp, g_l.content_scope));
    rect_text(b, sizeof b, compact_view ? 0 : scope_node(rbp, g_l.scroll_scope));
    std::string s = std::string("tooltip-probe: RECT list=") + a + " scroll=" + b;
    for (uint32_t i = 0; i < c.native_count; ++i) {
        char l[80];
        rect_text(l, sizeof l, c.nodes[i]);
        s += " line[" + std::to_string(i) + "]=" + l;
    }
    logf(KILN_LOG_INFO, "%s", s.c_str());
}

void probe_value(float before, float after) {
    if (g_probe.values_key != g_probe.detail) {
        g_probe.values_key = g_probe.detail;
        g_probe.values_logged = 0;
    }
    for (uint32_t i = 0; i < g_probe.values_logged; ++i)
        if (g_probe.values_seen[i] == before) return;  // each distinct number once per item
    if (g_probe.values_logged >= 8) return;
    g_probe.values_seen[g_probe.values_logged++] = before;
    logf(KILN_LOG_INFO, "tooltip-probe: VALUE %g -> %g (%s)", before, after, g_probe.detail.c_str());
}

}  // namespace tt

using tt::g_lines_on;
using tt::g_perks_on;
using tt::g_probe_on;
using tt::g_values_on;

bool tooltip_lines_on() { return g_lines_on.load(std::memory_order_acquire); }
bool tooltip_values_on() { return g_values_on.load(std::memory_order_acquire); }
bool tooltip_probe_on() { return g_probe_on.load(std::memory_order_acquire); }
bool tooltip_perks_on() { return g_perks_on.load(std::memory_order_acquire); }

KilnResult tooltip_perks_shown(uint32_t* mask) {
    *mask = 0;
    const DetailCopy* c = current_detail();
    if (!c || !c->ok) return KILN_ERR_UNAVAILABLE;
    *mask = c->perks_shown;
    return KILN_OK;
}

bool item_detail_stats_install() {
    std::lock_guard lk(tt::g_mu);
    return tt::install_stats_hooks();
}

bool tooltip_lines_request() { return tt::install_lines_natives(&tt::row_allowed); }

KilnResult tooltip_native_state(KilnUiTooltipNativeState* out) {
    const uint32_t size = out->size;
    *out = KilnUiTooltipNativeState{};
    out->size = size;
    out->lines_on = g_lines_on.load() ? 1 : 0;
    out->values_on = g_values_on.load() ? 1 : 0;
    out->probe = g_probe_on.load() ? 1 : 0;
    out->drawn_lines = tt::g_drawn.load();
    out->scaled_values = tt::g_scaled.load();
    std::lock_guard lk(tt::g_mu);
    out->after_stats = out->lines_on && tt::g_l.h2 ? 1 : 0;
    const std::string& why = !out->lines_on && !tt::g_lines_why.empty() ? tt::g_lines_why : tt::g_values_why;
    if (!out->lines_on || !out->values_on) std::snprintf(out->why, sizeof out->why, "%s", why.c_str());
    return KILN_OK;
}

void tooltip_detail_enter(DetailCopy& c) {
    if (g_probe_on.load(std::memory_order_relaxed)) tt::probe_detail(c);
    if (g_values_on.load(std::memory_order_acquire)) tt::values_enter(c);
    if (g_perks_on.load(std::memory_order_acquire)) tt::perks_enter(c);
}

void tooltip_detail_exit(DetailCopy& c) { tt::values_exit(c); }

uint32_t probe_key_of(const char* spec) {
    if (!spec || !*spec) return 0x72;  // F3
    std::string s(spec);
    for (char& ch : s)
        if (ch >= 'a' && ch <= 'z') ch = static_cast<char>(ch - 'a' + 'A');
    if (s.size() == 1 && s[0] >= 'A' && s[0] <= 'Z') return static_cast<uint32_t>(s[0]);
    if (s.size() >= 2 && s.size() <= 3 && s[0] == 'F') {
        int n = 0;
        for (size_t i = 1; i < s.size(); ++i) {
            if (s[i] < '0' || s[i] > '9') return 0;
            n = n * 10 + (s[i] - '0');
        }
        if (n >= 1 && n <= 24) return 0x70 + static_cast<uint32_t>(n - 1);  // VK_F1..VK_F24
    }
    return 0;
}

bool probe_start(KilnOwner, const char* spec) {
    if (!env().client_side || !env().client_side()) return false;
    if (!env().layout_supported || !env().layout_supported()) {
        logf(KILN_LOG_WARN, "tooltip-probe: the private UI layout is not measured for this client image; the probe stays off");
        return false;
    }
    const uint32_t vk = probe_key_of(spec);
    if (!vk) {
        logf(KILN_LOG_WARN, "tooltip-probe: the key '%s' is not F1..F24 or a letter; the probe stays off", spec ? spec : "");
        return false;
    }
    using namespace tt;
    g_probe = Probe{};
    g_probe.vk = vk;
    g_probe_on.store(true, std::memory_order_release);
    const bool lines = install_lines_natives(&feature_allowed);
    const bool values = install_values_natives(&feature_allowed);
    load_probe_layout();
    if (!detail_hook_install()) {
        g_probe_on.store(false);
        logf(KILN_LOG_WARN, "tooltip-probe: the item detail view could not be hooked; the probe stays off");
        return false;
    }
    if (const KilnGateFunctionsApi* api = gf_api()) {
        auto& subs = tt_gf_subs();
        if (g_l.h3) {
            subs.probe_model = gf::ui::itemDetail::tap_statsModel::observe(
                api, 0, [](const gf::ui::itemDetail::tap_statsModel::Event& ev) {
                    on_probe_model_impl(ev.itemInfo != nullptr, reinterpret_cast<uintptr_t>(ev.statsModel));
                },
                0, 0, "ui.tooltip/probe.DetailStatsModel");
        }
        if (g_l.h5) {
            subs.probe_header = gf::ui::itemDetail::tap_headerModel::observe(
                api, 0, [](const gf::ui::itemDetail::tap_headerModel::Event& ev) {
                    on_probe_header_impl(ev.itemInfo != nullptr, reinterpret_cast<uintptr_t>(ev.frameBase));
                },
                0, 0, "ui.tooltip/probe.DetailHeaderModel");
        }
    } else if (env().hook_mid) {
        if (g_l.h3) env().hook_mid(g_l.h3, "ui.tooltip/probe.DetailStatsModel", &on_probe_model);
        if (g_l.h5) env().hook_mid(g_l.h5, "ui.tooltip/probe.DetailHeaderModel", &on_probe_header);
    }
    logf(KILN_LOG_INFO, "tooltip-probe: on (key %s steps the phases: %s); native lines %s, values %s, AfterStats %s, "
                        "rectangles %s",
         spec && *spec ? spec : "F3",
         "off, short, 16-lines, long-english, long-german, colours, after-stats, values-x2",
         lines ? "on" : ("off: " + g_lines_why).c_str(), values ? "on" : ("off: " + g_values_why).c_str(),
         g_l.h2 ? "on" : "off", g_l.rect ? "on" : "off");
    return true;
}

void tooltip_reset_for_tests() {
    using namespace tt;
    auto& subs = tt_gf_subs();
    subs.probe_header.reset();
    subs.probe_model.reset();
    subs.stat_before.reset();
    subs.stat_after.reset();
    subs.armor_before.reset();
    subs.armor_after.reset();
    subs.power_after.reset();
    subs.perk_shares.reset();
    subs.perk_rows.reset();
    subs.stats_close.reset();
    subs.stats_open.reset();
    subs.lines_append.reset();
    subs.after_stats.reset();
    subs.content_end.reset();
    t_stat_calls.depth = 0;
    t_stat_calls.overflow = 0;
    t_gate = nullptr;
    t_armor = ArmorCall{};
    std::lock_guard lk(g_mu);
    g_l = TtLayout{};
    g_view_damage.store(-1, std::memory_order_relaxed);
    g_perk_ids.store(-1, std::memory_order_relaxed);
    g_perk_available.store(-1, std::memory_order_relaxed);
    g_lines_state = g_values_state = g_perks_state = 0;
    g_lines_on.store(false), g_values_on.store(false), g_probe_on.store(false), g_perks_on.store(false);
    g_drawn.store(0), g_scaled.store(0), g_perk_walks.store(0);
    g_lines_why.clear(), g_values_why.clear(), g_perks_why.clear();
    g_probe = Probe{};
    g_stat_next = nullptr;
    g_power_next = nullptr;
    g_armor_next = nullptr;
    g_stats_hooks_state = 0;
}

}  // namespace kiln::uivalues
