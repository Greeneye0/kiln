// SPDX-License-Identifier: MIT
// gate: binder localUi (the game's own key-hint bar kiln.ui.gamehud hooks on this client, beside kiln.ui.values and its
// siblings: the client-owned kind localUi, schema/registry/localUi.json; its entries are Kiln.Ui's GameHints, it has no
// mod caller of its own (an internal service), and nothing of it reaches another player; DESIGN 8.1 G15)
// kiln.ui.gamehud v1 (abi/services/kiln_ui_gamehud.h, since 0.2.0-dev.32.13): Kiln.Ui's GameHints in the game's key-hint
// bar and the game compass's layout for GameCompass. The rules are in ui_gamehud_core.h; this gives them the game
// (sigdb/symbols/client.d/ui-game-hud.json). After Greeneye's MIT mods (GreeneyeDS / Greeneye0: Quick Deposit
// src/hints.cpp, The Worst Map Mod common/game_hints.h, Find src/find.cpp); docs/kiln/services/game-hud.md.
//
//   mid ui/ActionHints (entry)      the bar's draw(span, options). On the screen's main bar (the most game entries;
//                                   gamehud::MainBar) with a shown entry to copy, Kiln points rcx at a span of its own on
//                                   this thread: Kiln's entries first, then copies of the game's (gamehud::combine). The
//                                   game's span and entries are read, never written.
//   mid ui/ActionHint (entry)       one entry's draw(entry, params): which entry this thread draws (rcx).
//   mid ui/ActionHintCopied         inside it, after the action's binding record was copied onto its stack frame
//                                   (rbp + ui/hint.copy): for one of Kiln's entries, Kiln's binding goes into that copy
//                                   (gamehud::write_record) so ActionHint's non-empty check sees Kiln's half.
//   mid ui/ActionHintDrawCall       inside ActionHintDraw (called by ActionHint), right after it re-copies the binding
//                                   record from the game's table onto its own stack before calling doActionBindingInputHint
//                                   (rcx = copied record, rdx = copied params): for an active Kiln entry, writes Kiln's
//                                   binding into [rcx] so the drawn cap is Kiln's (never touching the game's table), and
//                                   sets [rdx + ui/hint.hide_glyph] = 1 when the active half has no cap so the label shows
//                                   alone. Optional: if a build lacks it, hints keep the prior behavior and log once.
//
// HUD parts (kinds KILN_UI_GAMEHUD_PARTS and _PART_SCALE; the rules are in ui_gamehud_parts_core.h; sigdb
// ui-game-hud-parts.json: features ui.game_hud_parts and ui.game_hud_scale; after EMF's HUD editor, MIT). kiln.hooks taps on
// the game's UI scope open and close, through the Gate's function table (gf::ui):
//   ui.uiScopeOpen  AFTER           the scope is filled in: one lookup of the game's name hash; a HUD part's scope and node are
//                                   tracked on this thread, a transform pushed for a scaled part (ui/UiPushTransform); a
//                                   part the game's menu screens draw too (the hotbar) only inside its play-HUD home
//                                   (parts::kHomes), so the inventory's and a chest's copies keep the game's layout
//   ui.uiScopeClose BEFORE          the part's laid-out rectangle is read, and its edit added to the node's position (the game
//                                   takes the position at the close)
//   ui.uiScopeClose AFTER           the transform pushed at the open is popped (ui/UiPopTransform; a stack that does not
//                                   match turns scale off for the session, moving and hiding go on)
//   ui.gameUiFrame  AFTER           one UI frame is complete (what a part's DRAWN means)
// The detours read one immutable snapshot of the edits: no lock, no allocation and no log line while the game draws. A game
// memory read or write that fails (the guarded copies of env()) turns the parts off; prepare logs it once.
//
// Fail safe: a kind whose feature did not resolve, a build without a verified record (ui.values' layout_supported), a
// layout that does not fit (the guards in load_hints) or a refused hook leaves that kind off (one kiln.log line, the row
// off). The mid hooks run under kiln.hooks' structured-exception guard; a read of the game's bar that fails draws the
// game's bar as it is.
#include <atomic>
#include <cstring>
#include <mutex>
#include <new>
#include <string>
#include <string_view>

#include "ui_gamehud_core.h"
#include "ui_gamehud_parts_core.h"
#include "ui_values_internal.h"
#include "game_functions/ui.g.h"

namespace kiln::uivalues {
namespace gh {

namespace parts = gamehud::parts;

constexpr const char* kHintsRow = "ui.game_hints";
constexpr const char* kCompassRow = "ui.game_compass";
constexpr const char* kPartsRow = "ui.game_hud_parts";
constexpr const char* kScaleRow = "ui.game_hud_scale";
constexpr const char* kPlayHideRow = "ui.game_hud_play_hide";
constexpr uint32_t kBoth = KILN_UI_GAMEHUD_HINTS | KILN_UI_GAMEHUD_COMPASS;
constexpr uint32_t kPartKinds = KILN_UI_GAMEHUD_PARTS | KILN_UI_GAMEHUD_PART_SCALE;
constexpr uint32_t kAllKinds = kBoth | kPartKinds | KILN_UI_GAMEHUD_PLAY_HIDE;
constexpr int64_t kMaxStride = 0x100;  // the largest bar stride Kiln copies (the bar's entries are 0x48 or 0x50)
// kiln-game-value: sigdb ui/hint.binding_size must end with the dword pinned by ui/ActionHintDrawCall
constexpr size_t kDrawRecordSize = 0xc4;

struct Layout {
    uintptr_t bar = 0, hint = 0, copied = 0, draw_call = 0;  // ui/ActionHints, ui/ActionHint, ui/ActionHintCopied, ui/ActionHintDrawCall
    int64_t copy = 0, chosen = 0, hide_glyph = 0;            // ui/hint.copy, ui/hint.chosen, ui/hint.hide_glyph
    int64_t draw_params_below = 0, draw_record_below = 0, draw_text = 0;  // ui/hint.draw_* (see handle_draw_call)
    int64_t secondary = 0;  // ui/hint.secondary: the template may request only the action's second binding
    bool draw_hooked = false;                                // ui/ActionHintDrawCall hook installed
    bool nocap_ready = false;                                // draw_hooked + ui/hint.chosen + ui/hint.hide_glyph
    gamehud::EntryLayout entry;
    gamehud::RecordLayout record;
    float compass_y = 0, compass_units = 0, compass_span = 0;
};
Layout g_l;
std::mutex g_mu;                  // prepare
std::atomic<uint32_t> g_ready{0};  // the kinds on now
uint32_t g_tried = 0;             // the kinds prepare looked at (g_mu)
std::atomic<uint64_t> g_bars{0};

struct GameHudGfSubs {
    gf::Subscription draw;
    gf::Subscription copied;
    gf::Subscription hint;
    gf::Subscription bar;

    // Tear down outer bar entry first, then inner ActionHint and ActionHintDraw hooks.
    void reset() noexcept {
        bar.reset();
        hint.reset();
        copied.reset();
        draw.reset();
    }
};
GameHudGfSubs* g_gf_subs = new GameHudGfSubs;

// The HUD parts: the engine (the rules and what the detours write) and the taps that feed it.
parts::Engine g_parts;
// Deshrouded 1.1.0, Copyright (c) 2026 Greeneye0 (MIT). The message is a separate
// draw in SurvivalMeters. Leaving that call out keeps both timers intact.
using Message = void (*)(void*, void*);
void* g_next_message = nullptr;
KilnHandle g_message_hook = 0;
std::atomic<bool> g_hide_message{false};
std::atomic<uint32_t> g_message_flags{0};
bool g_message_drawn = false;  // UI thread

void message(void* state, void* animation) {
    g_message_flags.fetch_or(KILN_UI_GAMEHUD_PART_SEEN, std::memory_order_relaxed);
    if (g_parts.on() && g_hide_message.load(std::memory_order_relaxed)) return;
    reinterpret_cast<Message>(g_next_message)(state, animation);
    g_message_drawn = true;
}

void parts_frame_end() {
    g_parts.frame_end();
    const auto seen = g_message_flags.load(std::memory_order_relaxed) & KILN_UI_GAMEHUD_PART_SEEN;
    g_message_flags.store(seen | (g_message_drawn ? KILN_UI_GAMEHUD_PART_DRAWN : 0u), std::memory_order_relaxed);
    g_message_drawn = false;
}
struct PartsGfSubs {
    gf::Subscription open_after, close_before, close_after, frame_after;
    // The reverse of install_parts: the open first (nothing new is tracked), the close's BEFORE before its AFTER (every
    // BEFORE that ran is closed by its AFTER).
    void reset() noexcept {
        open_after.reset();
        frame_after.reset();
        close_before.reset();
        close_after.reset();
    }
};
PartsGfSubs* g_parts_subs = new PartsGfSubs;
std::atomic<bool> g_parts_scale{false};  // the engine was configured with scale

// Whole play-display opacity hold (KILN_UI_GAMEHUD_PLAY_HIDE): installed lazily on first hold.
parts::PlayHideEngine g_play_hide;
gf::Subscription* g_play_hide_sub = new gf::Subscription;

// The entries set now (set_hints), copied into the frame by the bar's hook.
std::mutex g_set_mu;
KilnUiGameHint g_set[KILN_UI_GAMEHUD_HINTS_MAX];
uint32_t g_count = 0;
std::atomic<uint32_t> g_count_hint{0};  // g_count without the lock (the hook's early out)
gamehud::MainBar g_main;               // g_set_mu

struct Span {
    uint8_t* data;
    uint64_t count;
};
// This thread's bar while the game draws it (the UI thread's, allocated at its first bar with Kiln's entries).
struct Frame {
    alignas(16) uint8_t game[KILN_UI_GAMEHUD_BAR_MAX * kMaxStride];
    alignas(16) uint8_t bar[KILN_UI_GAMEHUD_BAR_MAX * kMaxStride];
    Span span{};
    KilnUiGameHint hints[KILN_UI_GAMEHUD_HINTS_MAX];
    gamehud::TextView labels[KILN_UI_GAMEHUD_HINTS_MAX];
    uint32_t kiln = 0;       // Kiln's entries at the front of bar
    uintptr_t entry = 0;     // the entry ActionHint draws now
    uint32_t active_idx = 0; // index into hints[0..kiln)
    uintptr_t hint_rbp = 0;  // pending ActionHint frame, never dereferenced until the draw matches
};
thread_local Frame* t_frame = nullptr;

void refuse(uint32_t kinds, const char* why) {
    if (kinds & KILN_UI_GAMEHUD_HINTS) {
        logf(KILN_LOG_WARN, "ui.game_hints: not available: %s. Kiln.Ui's GameHints are not shown in the game's key-hint "
                            "bar", why);
        if (env().row_off) env().row_off(kHintsRow, why);
    }
    if (kinds & KILN_UI_GAMEHUD_COMPASS) {
        logf(KILN_LOG_WARN, "ui.game_compass: not available: %s. Kiln.Ui's GameCompass marks are not drawn", why);
        if (env().row_off) env().row_off(kCompassRow, why);
    }
    if (kinds & KILN_UI_GAMEHUD_PARTS) {
        logf(KILN_LOG_WARN, "ui.game_hud_parts: not available: %s. The game's HUD parts are not moved or hidden", why);
        if (env().row_off) env().row_off(kPartsRow, why);
    }
    if (kinds & KILN_UI_GAMEHUD_PART_SCALE) {
        logf(KILN_LOG_WARN, "ui.game_hud_scale: not available: %s. The game's HUD parts are not scaled", why);
        if (env().row_off) env().row_off(kScaleRow, why);
    }
    if (kinds & KILN_UI_GAMEHUD_PLAY_HIDE) {
        logf(KILN_LOG_WARN, "ui.game_hud_play_hide: not available: %s. The whole play display cannot be hidden", why);
        if (env().row_off) env().row_off(kPlayHideRow, why);
    }
}

bool constant(const char* name, int64_t* out) { return sig_constant(name, out); }

// Sigdb may have resolved the file before another loader patched the live call. Only the original
// doActionBindingInputHint call has the contract to receive these two stack copies.
bool original_draw_call(uintptr_t site) {
    uint8_t call[5]{};
    uintptr_t target = 0;
    if (!sig_symbol("ui/ActionHintBindingDraw", &target) || !game_read(site, &call) || call[0] != 0xe8) return false;
    int32_t rel = 0;
    std::memcpy(&rel, call + 1, sizeof rel);
    return site + sizeof call + static_cast<uintptr_t>(rel) == target;
}

bool load_hints(std::string* why, std::string* draw_why, std::string* nocap_why) {
    Layout& l = g_l;
    l.draw_call = 0;
    l.chosen = 0;
    l.hide_glyph = 0;
    l.draw_hooked = false;
    l.nocap_ready = false;
    if (!sig_symbol("ui/ActionHints", &l.bar) || !sig_symbol("ui/ActionHint", &l.hint) ||
        !sig_symbol("ui/ActionHintCopied", &l.copied))
        return *why = "the game's hint bar functions (ui/ActionHints, ui/ActionHint, ui/ActionHintCopied) did not resolve",
               false;
    int64_t shown = 0, record_last = 0;
    gamehud::EntryLayout& e = l.entry;
    gamehud::RecordLayout& r = l.record;
    const struct {
        const char* name;
        int64_t* to;
    } kConstants[] = {
        {"ui/hint.size", &e.size}, {"ui/hint.flags", &e.flags}, {"ui/hint.shown", &shown},
        {"ui/hint.template_bits", &e.template_bits}, {"ui/hint.text", &e.text}, {"ui/hint.text_flag", &e.text_flag},
        {"ui/hint.copy", &l.copy}, {"ui/hint.binding_size", &r.size}, {"ui/hint.record_last", &record_last},
        {"ui/hintkey.combo", &r.combo}, {"ui/hintkey.op", &r.op}, {"ui/hintkey.keys", &r.keys},
        {"ui/hintkey.pads", &r.pads}, {"ui/hintkey.kind_key", &r.kind_key}, {"ui/hintkey.kind_mouse", &r.kind_mouse},
        {"ui/hintkey.kind_pad", &r.kind_pad}, {"ui/hintkey.key_code", &r.key_code},
        {"ui/hintkey.mouse_code", &r.mouse_code}, {"ui/hintkey.pad_code", &r.pad_code},
        {"ui/hintmouse.middle", &r.mouse_middle}, {"ui/hintmouse.x1", &r.mouse_x1}, {"ui/hintmouse.x2", &r.mouse_x2},
        // KILN_UI_VK_PAD_UP + i (kiln_ui.h): up, down, left, right, start (menu), back (view), LS, RS, LB, RB, A, B, X,
        // Y, LT, RT; the codes 0x20A and 0x20B are not buttons
        {"ui/hintpad.up", &r.pad[0]}, {"ui/hintpad.down", &r.pad[1]}, {"ui/hintpad.left", &r.pad[2]},
        {"ui/hintpad.right", &r.pad[3]}, {"ui/hintpad.menu", &r.pad[4]}, {"ui/hintpad.view", &r.pad[5]},
        {"ui/hintpad.ls", &r.pad[6]}, {"ui/hintpad.rs", &r.pad[7]}, {"ui/hintpad.lb", &r.pad[8]},
        {"ui/hintpad.rb", &r.pad[9]}, {"ui/hintpad.a", &r.pad[12]}, {"ui/hintpad.b", &r.pad[13]},
        {"ui/hintpad.x", &r.pad[14]}, {"ui/hintpad.y", &r.pad[15]}, {"ui/hintpad.lt", &r.pad[16]},
        {"ui/hintpad.rt", &r.pad[17]},
    };
    for (const auto& c : kConstants)
        if (!constant(c.name, c.to)) return *why = std::string("sigdb constant ") + c.name + " did not resolve", false;
    // The guards: the copy's last dword closes the record (the captured imul size and the captured copy agree), the
    // fixed record layout fits inside it, a shown entry is one Kiln copies, and the entry's fields fit in its stride.
    if (record_last + 4 != r.size)
        return *why = "the binding record's copy (ui/hint.record_last) does not end at its size (ui/hint.binding_size)", false;
    if (!gamehud::fits(r)) return *why = "the binding record layout (ui/hintkey.*) does not fit the record", false;
    if (shown <= 0 || shown > 0xFF || (e.template_bits & shown) != shown)
        return *why = "an entry Kiln copies would not be a shown one (ui/hint.shown, ui/hint.template_bits)", false;
    if (!gamehud::fits(e) || e.size > kMaxStride)
        return *why = "the bar entry layout (ui/hint.*) does not fit its stride", false;
    if (l.copy == 0 || l.copy < -0x10000 || l.copy > 0x10000)
        return *why = "ActionHint's stack copy (ui/hint.copy) is out of range", false;
    // Optional draw-site hook (ActionHintDrawCall) and label-only no-cap offsets: missing ones degrade gracefully.
    if (!sig_symbol("ui/ActionHintDrawCall", &l.draw_call)) {
        l.draw_call = 0;
        *draw_why = "ui/ActionHintDrawCall did not resolve on this game build";
    } else if (!original_draw_call(l.draw_call)) {
        l.draw_call = 0;
        *draw_why = "ui/ActionHintDrawCall could not be verified as the original call to ui/ActionHintBindingDraw";
    } else if (r.size != static_cast<int64_t>(kDrawRecordSize)) {
        l.draw_call = 0;
        *draw_why = "ui/ActionHintDrawCall and ActionHint use different binding record sizes";
    } else if (!constant("ui/hint.draw_params_below", &l.draw_params_below) ||
               !constant("ui/hint.draw_record_below", &l.draw_record_below) ||
               !constant("ui/hint.draw_text", &l.draw_text) ||
               l.draw_params_below > 0x10000 || l.draw_record_below < r.size ||
               l.draw_params_below <= l.draw_record_below || l.draw_text <= 0 ||
               l.draw_text > l.draw_params_below - l.draw_record_below - static_cast<int64_t>(sizeof(gamehud::TextView))) {
        l.draw_call = 0;
        *draw_why = "ui/ActionHintDrawCall stack copies or label could not be located";
    } else if (!constant("ui/hint.secondary", &l.secondary) || l.secondary <= e.text_flag || l.secondary >= e.size) {
        l.draw_call = 0;
        *draw_why = "ui/ActionHintDrawCall cannot select the primary binding (ui/hint.secondary)";
    } else if (!constant("ui/hint.chosen", &l.chosen) || !constant("ui/hint.hide_glyph", &l.hide_glyph)) {
        *nocap_why = "ui/hint.chosen or ui/hint.hide_glyph did not resolve on this game build";
    } else if (l.chosen <= 0 || l.chosen > l.copy - r.combo || l.hide_glyph <= 0 || l.hide_glyph >= l.draw_text) {
        *nocap_why = "ui/hint.chosen or ui/hint.hide_glyph is out of range";
    } else {
        l.nocap_ready = true;
    }
    return true;
}

bool load_compass(std::string* why) {
    int64_t y = 0, quarter = 0, span = 0;
    if (!constant("ui/compass.y", &y) || !constant("ui/compass.quarter", &quarter) ||
        !constant("ui/compass.half_span_mrad", &span))
        return *why = "the game compass's layout (ui/compass.*) did not resolve", false;
    if (y <= 0 || y > 1080 || quarter <= 0 || quarter > 1920 || span <= 0 || span > 3142)
        return *why = "the game compass's layout (ui/compass.*) is out of range", false;
    constexpr double kQuarterTurn = 1.5707963267948966;  // radians in 90 degrees
    g_l.compass_y = static_cast<float>(y);
    g_l.compass_units = static_cast<float>(static_cast<double>(quarter) / kQuarterTurn);
    g_l.compass_span = static_cast<float>(static_cast<double>(span) / 1000.0);
    return true;
}

Frame* frame() {
    if (!t_frame) t_frame = new (std::nothrow) Frame;  // the UI thread's, kept for the process
    return t_frame;
}

// site is where the game's code called the bar: its return address tells one bar from another. The tap has it as its
// caller; [rsp] is only right while no other hook runs in front of Kiln's (a mod's hook on ui.actionHints calls the rest
// of the chain itself, so [rsp] is then an address of Kiln's own).
void handle_bar(uintptr_t& span_ptr, uintptr_t site) {
    if (t_frame) t_frame->kiln = 0, t_frame->entry = 0, t_frame->hint_rbp = 0;
    if (!(g_ready.load(std::memory_order_acquire) & KILN_UI_GAMEHUD_HINTS) || !g_count_hint.load(std::memory_order_relaxed))
        return;
    Span game{};
    if (!site || !game_read(span_ptr, &game) || !game.data || !game.count || game.count >= KILN_UI_GAMEHUD_BAR_MAX)
        return;
    const gamehud::EntryLayout& el = g_l.entry;
    Frame* f = frame();
    if (!f) return;
    const size_t bytes = static_cast<size_t>(game.count * static_cast<uint64_t>(el.size));
    if (!env().read || !env().read(f->game, reinterpret_cast<uintptr_t>(game.data), bytes)) return;
    const int tmpl = gamehud::template_entry(f->game, game.count, el);
    uint32_t n = 0;
    {
        std::lock_guard lk(g_set_mu);
        const uint64_t now = env().tick_ms ? env().tick_ms() : 0;
        const bool main = g_main.drawn(site, game.count, now);
        if (tmpl < 0) return;
        n = gamehud::select_hints(main, g_set, g_count, f->hints);
        if (!n) return;
    }
    for (uint32_t i = 0; i < n; ++i)
        f->labels[i] = {f->hints[i].label, f->hints[i].label_len, gamehud::fnv64(f->hints[i].label, f->hints[i].label_len)};
    uint32_t kiln = 0;
    const uint64_t count = gamehud::combine(f->bar, f->game, game.count, tmpl, el, f->labels, n, &kiln);
    if (!count || !kiln) return;
    // ActionHint otherwise requests only the secondary combo (mode 3 or 6) on some templates.
    // Kiln supplies one primary per device. Leave the original entries and fallback bars unchanged.
    if (g_l.draw_hooked)
        for (uint32_t i = 0; i < kiln; ++i) f->bar[i * el.size + g_l.secondary] = 0;
    f->kiln = kiln;
    f->span = Span{f->bar, count};
    span_ptr = reinterpret_cast<uintptr_t>(&f->span);
    g_bars.fetch_add(1, std::memory_order_relaxed);
}

void KILN_CALL on_bar(KilnRegisters* r, void*) {
    if (!r) return;
    uintptr_t span_ptr = r->rcx, site = 0;
    if (!game_read(r->rsp, &site)) site = 0;
    handle_bar(span_ptr, site);
    r->rcx = span_ptr;
}

void handle_hint(uintptr_t entry) {
    if (t_frame) t_frame->entry = entry, t_frame->hint_rbp = 0;
}

void KILN_CALL on_hint(KilnRegisters* r, void*) {
    if (!r) return;
    handle_hint(r->rcx);
}

void handle_copied(uintptr_t rbp) {
    Frame* f = t_frame;
    if (!f || !f->kiln || !f->entry) return;
    const auto stride = static_cast<uintptr_t>(g_l.entry.size);
    const auto base = reinterpret_cast<uintptr_t>(f->bar);
    if (f->entry < base || f->entry >= base + f->kiln * stride || (f->entry - base) % stride) return;
    const auto i = static_cast<uint32_t>((f->entry - base) / stride);
    f->entry = 0;
    const uintptr_t at = rbp + static_cast<uintptr_t>(g_l.copy);
    // kiln-game-value: not a game value: Kiln's own copy capacity; ui/hint.binding_size must fit it (gamehud::fits)
    uint8_t rec[0x1000];
    const auto n = static_cast<size_t>(g_l.record.size);
    if (!env().read || !env().read(rec, at, n) ||
        !gamehud::write_record(rec, g_l.record, f->hints[i], g_l.nocap_ready))
        return;
    if (env().write && env().write(at, rec, n) && g_l.draw_hooked) {
        f->active_idx = i;
        f->hint_rbp = rbp;
    }
}

void KILN_CALL on_copied(KilnRegisters* r, void*) {
    if (!r) return;
    handle_copied(r->rbp);
}

void handle_draw_call(uintptr_t rec_ptr, uintptr_t params_ptr) {
    Frame* f = t_frame;
    if (!f || !f->hint_rbp || !rec_ptr || !params_ptr) return;
    const uint32_t i = f->active_idx;
    const uintptr_t hint_rbp = f->hint_rbp;
    // Other callers can run before the next entry, even after ActionHint unwound. Require both stack
    // slots and our own label pointer (stack addresses and label contents alone can be reused). A nested
    // unrelated draw must not consume the pending entry or cause a read of a dead caller's frame.
    if (i >= f->kiln || rec_ptr != hint_rbp - static_cast<uintptr_t>(g_l.draw_record_below) ||
        params_ptr != hint_rbp - static_cast<uintptr_t>(g_l.draw_params_below)) return;
    gamehud::TextView label{};
    if (!game_read(params_ptr + static_cast<uintptr_t>(g_l.draw_text), &label) ||
        label.utf8 != f->labels[i].utf8 || label.len != f->labels[i].len || label.fnv != f->labels[i].fnv) return;
    f->hint_rbp = 0;
    bool want_hide = false;
    if (g_l.nocap_ready) {
        uint8_t chosen = 0;
        if (game_read(hint_rbp + static_cast<uintptr_t>(g_l.chosen), &chosen) && chosen == gamehud::kNoCapKind) {
            const uint8_t one = 1;
            if (env().write && env().write(params_ptr + static_cast<uintptr_t>(g_l.hide_glyph), &one, 1))
                want_hide = true;
        }
    }
    uint8_t rec[kDrawRecordSize];
    if (!game_read(rec_ptr, &rec) ||
        !gamehud::write_record(rec, g_l.record, f->hints[i], want_hide))
        return;
    if (env().write) env().write(rec_ptr, rec, sizeof rec);
}

void KILN_CALL on_draw_call(KilnRegisters* r, void*) {
    if (!r) return;
    handle_draw_call(r->rcx, r->rdx);
}

// ---- the HUD parts ----

// The sigdb numbers of the layout; false (*why) when one is missing or the numbers do not fit what they describe. `scale`
// also reads the ones scale needs.
bool load_parts(bool scale, parts::Layout* out, std::string* why) {
    parts::Layout l;
    struct Row {
        const char* name;
        int64_t* to;
        bool scale_only;
    };
    const Row rows[] = {
        {"ui/scope.node", &l.scope_node, false},     {"ui/scope.outline", &l.scope_outline, false},
        {"ui/node.pos", &l.node_pos, false},         {"ui/node.rect", &l.node_rect, false},
        {"ui/node.owner", &l.node_owner, true},      {"ui/owner.ctx", &l.owner_ctx, true},
        {"ui/ctx.kind", &l.ctx_kind, true},          {"ui/ctx.kind_draw", &l.ctx_kind_draw, true},
        {"ui/ctx.draw_list", &l.ctx_draw_list, true}, {"ui/ctx.clip", &l.ctx_clip, true},
        {"ui/ctx.xforms", &l.ctx_xforms, true},      {"ui/ctx.xform_index", &l.ctx_xform_index, true},
        {"ui/ctx.xform_count", &l.ctx_xform_count, true}, {"ui/xform.entry_size", &l.xform_entry, true},
        {"ui/dl.xform_index", &l.dl_xform_index, true}, {"ui/dl.xform_flag", &l.dl_xform_flag, true},
    };
    for (const Row& r : rows)
        if ((!r.scale_only || scale) && !constant(r.name, r.to))
            return *why = std::string("sigdb constant ") + r.name + " did not resolve", false;
    if (!parts::fits_move(l)) return *why = "the node and scope layout (ui/scope.*, ui/node.*) does not fit", false;
    if (scale && !parts::fits_scale(l)) return *why = "the drawing context's layout (ui/ctx.*, ui/xform.*, ui/dl.*) does not fit", false;
    *out = l;
    return true;
}

// The game's transform stack, called through the Gate (the calls bypass the taps: nothing else listens to them).
bool push_transform(uintptr_t layer, const float* xform) {
    const KilnGateFunctionsApi* api = gf_api();
    return api && gf::ui::uiPushTransform::call_unhooked(api, 0, reinterpret_cast<void*>(layer), xform).ok();
}
bool pop_transform(uintptr_t layer) {
    const KilnGateFunctionsApi* api = gf_api();
    return api && gf::ui::uiPopTransform::call_unhooked(api, 0, reinterpret_cast<void*>(layer)).ok();
}

bool game_read_bytes(void* dst, uintptr_t src, size_t n) { return env().read && env().read(dst, src, n); }
bool game_write_bytes(uintptr_t dst, const void* src, size_t n) { return env().write && env().write(dst, src, n); }

// The taps (g_mu held), each only after the one before it is in: the close's AFTER first and its BEFORE next, so that every
// BEFORE that ran is closed by its AFTER; the frame's end; the open last, so that every part it tracks has its close seen (a
// part opened while the close's BEFORE was not in yet would never be closed in the tracker). False (*why): refused.
bool install_parts(std::string* why) {
    const KilnGateFunctionsApi* api = gf_api();
    if (!api) return *why = "kiln.gate.functions is not available", false;
    g_parts_subs->close_after = gf::ui::uiScopeClose::after(
        api, 0, [](const gf::ui::uiScopeClose::AfterEvent& ev) { g_parts.after_close(reinterpret_cast<uintptr_t>(ev.scope), ev.unwinding()); },
        0, 0, "ui.gamehud/UiScopeClose");
    if (g_parts_subs->close_after.ok())
        g_parts_subs->close_before = gf::ui::uiScopeClose::before(
            api, 0,
            [](gf::ui::uiScopeClose::BeforeEvent& ev) {
                g_parts.before_close(reinterpret_cast<uintptr_t>(ev.scope), g_parts.snapshot());
            },
            0, 0, "ui.gamehud/UiScopeClose");
    if (g_parts_subs->close_before.ok())
        g_parts_subs->frame_after = gf::ui::gameUiFrame::after(
            api, 0, [](const gf::ui::gameUiFrame::AfterEvent&) { parts_frame_end(); }, 0, 0, "ui.gamehud/GameUiFrame");
    if (g_parts_subs->frame_after.ok())
        g_parts_subs->open_after = gf::ui::uiScopeOpen::after(
            api, 0,
            [](const gf::ui::uiScopeOpen::AfterEvent& ev) {
                if (ev.unwinding()) return;
                g_parts.after_open(reinterpret_cast<uintptr_t>(ev.scope), reinterpret_cast<uintptr_t>(ev.name), g_parts.snapshot());
            },
            0, 0, "ui.gamehud/UiScopeOpen");
    if (!g_parts_subs->close_after.ok() || !g_parts_subs->close_before.ok() || !g_parts_subs->frame_after.ok() ||
        !g_parts_subs->open_after.ok()) {
        g_parts_subs->reset();
        return *why = "kiln.hooks refused a tap on the game's UI scope open, close or frame", false;
    }
    return true;
}

// What the engine noticed since the last look, once each (the taps never log): prepare, parts and set_part_edits call it.
void parts_notices() {
    for (uint32_t n = g_parts.take_notice(); n; n = g_parts.take_notice()) {
        if (n == 1) {
            map_edge_hide(false); // the independent map tap must also stop when HUD edits are disabled
            logf(KILN_LOG_WARN, "ui.game_hud_parts: a read or write of the game's HUD memory failed; the HUD parts are not "
                                "moved, hidden or scaled any more this session (transforms already pushed are popped)");
            if (env().row_off) env().row_off(kPartsRow, "a read or write of the game's HUD memory failed");
            if (g_parts_scale.load(std::memory_order_relaxed) && env().row_off) env().row_off(kScaleRow, "the HUD parts' hooks are off");
        } else if (n == 2) {
            logf(KILN_LOG_WARN, "ui.game_hud_scale: a transform Kiln pushed for a HUD part could not be popped as pushed (the "
                                "game's transform stack did not match, or the part's scope did not close in the UI frame); "
                                "scaling the HUD parts is off this session (moving and hiding go on)");
            if (env().row_off) env().row_off(kScaleRow, "a transform Kiln pushed for a HUD part could not be popped as pushed");
        }
    }
}

// Both part kinds (g_mu held, the build's layout verified, called once: prepare asks for both together); the bits that came
// on. The taps serve both kinds (the push and pop are calls, not hooks), so they install once and scale is on wherever its
// feature resolved.
uint32_t prepare_parts(uint32_t want) {
    std::string why;
    if (!env().feature_open || !env().feature_open(kPartsRow)) {
        refuse(want, "its sigdb feature did not resolve on this game build, or the client gate holds it");
        return 0;
    }
    parts::Layout move_layout, scale_layout;
    if (!load_parts(false, &move_layout, &why)) {
        refuse(want, why.c_str());
        return 0;
    }
    std::string scale_why = "its sigdb feature did not resolve on this game build, or the client gate holds it";
    const bool scale = env().feature_open(kScaleRow) && load_parts(true, &scale_layout, &scale_why);
    if (!g_parts.configure(scale ? scale_layout : move_layout, scale, parts::Mem{&game_read_bytes, &game_write_bytes},
                           &push_transform, &pop_transform)) {
        refuse(want, "the HUD parts' layout did not fit");
        return 0;
    }
    if (!install_parts(&why)) {
        refuse(want, why.c_str());
        return 0;
    }
    // A missing message call leaves the original rows available.
    gf::ui::survivalMeters::call_shroudMessage::wrap(0, nullptr, reinterpret_cast<void*>(&message),
                                                    &g_next_message, &g_message_hook, gf_api());
    g_parts_scale.store(scale, std::memory_order_relaxed);
    if (!scale && (want & KILN_UI_GAMEHUD_PART_SCALE)) refuse(KILN_UI_GAMEHUD_PART_SCALE, scale_why.c_str());
    return KILN_UI_GAMEHUD_PARTS | (scale ? KILN_UI_GAMEHUD_PART_SCALE : 0u);
}

// ---- whole play-display hold (KILN_UI_GAMEHUD_PLAY_HIDE) ----

void KILN_CALL on_play_hide_mid(KilnRegisters* r, void*) {
    if (!r) return;
    float op = 0.0f;
    std::memcpy(&op, r->xmm0.bytes, sizeof op);
    if (g_play_hide.apply(&op)) std::memcpy(r->xmm0.bytes, &op, sizeof op);
}

void play_hide_notices() {
    if (g_play_hide.take_fault_notice()) {
        logf(KILN_LOG_WARN, "ui.game_hud_play_hide: a read of the game's UI screen state failed; hiding the whole play "
                            "display is off this session");
        if (env().row_off) env().row_off(kPlayHideRow, "a read of the game's UI screen state failed");
    }
}

uint32_t prepare_play_hide() {
    if (!env().feature_open || !env().feature_open(kPlayHideRow)) {
        refuse(KILN_UI_GAMEHUD_PLAY_HIDE, "its sigdb feature did not resolve on this game build, or the client gate holds it");
        return 0;
    }
    uintptr_t site = 0;
    parts::PlayHideLayout hl{};
    if (!sig_symbol("ui/PlayStateUiOpacity", &site) || !site || !sig_symbol("ui/UiApp", &hl.ui_app) ||
        !constant("ui/ui.data", &hl.ui_data) || !constant("ui/state.ui_state", &hl.state_ui_state) ||
        !constant("ui/state.play", &hl.state_play) || !constant("ui/play.hud_screen", &hl.play_hud_screen)) {
        refuse(KILN_UI_GAMEHUD_PLAY_HIDE,
               "PlayStateUi's opacity scope or current screen offsets (ui/PlayStateUiOpacity, ui/UiApp, ui/ui.data, "
               "ui/state.ui_state, ui/state.play, ui/play.hud_screen) did not resolve");
        return 0;
    }
    if (env().hud_value) {
        const int64_t ingame = env().hud_value("InGame");
        if (ingame < 0 || ingame > 255) {
            refuse(KILN_UI_GAMEHUD_PLAY_HIDE, "kiln.types did not name keen::HudScreenType::InGame");
            return 0;
        }
        hl.hud_ingame = static_cast<uint8_t>(ingame);
    } else {
        hl.hud_ingame = KILN_UI_HUD_INGAME;
    }
    hl.ui_state_play = KILN_UI_STATE_PLAY;
    if (!g_play_hide.configure(hl, parts::Mem{&game_read_bytes, &game_write_bytes})) {
        refuse(KILN_UI_GAMEHUD_PLAY_HIDE, "PlayStateUi screen layout offsets did not fit");
        return 0;
    }
    if (const KilnGateFunctionsApi* api = gf_api();
        gf_use_or_prod(api, api && gf::ui::playStateUiOpacity::tap_opacity::is_resolved(api))) {
        *g_play_hide_sub = gf::ui::playStateUiOpacity::tap_opacity::modify(
            api, 0,
            [](gf::ui::playStateUiOpacity::tap_opacity::ModifyEvent& ev) {
                float op = ev.opacity;
                if (g_play_hide.apply(&op)) ev.opacity = op;
            },
            0, 0, "ui.gamehud/PlayStateUiOpacity");
        if (!g_play_hide_sub->ok()) {
            g_play_hide_sub->reset();
            refuse(KILN_UI_GAMEHUD_PLAY_HIDE, "kiln.hooks refused the tap on PlayStateUi's outer opacity scope");
            return 0;
        }
    } else {
        if (!env().hook_mid || env().hook_mid(site, "ui.gamehud/PlayStateUiOpacity", &on_play_hide_mid) != KILN_OK) {
            refuse(KILN_UI_GAMEHUD_PLAY_HIDE, "kiln.hooks refused the mid hook on PlayStateUi's outer opacity scope");
            return 0;
        }
    }
    return KILN_UI_GAMEHUD_PLAY_HIDE;
}

// ---- the table ----

KilnResult KILN_CALL prepare(uint32_t kinds, KilnUiGameHudState* out) {
    if (!out || out->size < sizeof(KilnUiGameHudState)) return KILN_ERR_INVALID_ARGUMENT;
    if (!env().client_side || !env().client_side()) return KILN_ERR_UNAVAILABLE;
    try {
        std::lock_guard lk(g_mu);
        uint32_t want = kinds & kAllKinds & ~g_tried;
        // the two part kinds are one install (one engine, one set of taps): asking for either prepares both, once; a second
        // install would configure the engine again (a part fault would be forgotten) and subscribe the taps twice
        if (want & kPartKinds) want |= kPartKinds & ~g_tried;
        if (want) {
            g_tried |= want;
            uint32_t ok = 0;
            std::string why;
            if (!env().layout_supported || !env().layout_supported()) {
                refuse(want, "this client build has no verified build record");
            } else {
                for (uint32_t k : {KILN_UI_GAMEHUD_HINTS, KILN_UI_GAMEHUD_COMPASS}) {
                    if (!(want & k)) continue;
                    const char* row = k == KILN_UI_GAMEHUD_HINTS ? kHintsRow : kCompassRow;
                    if (!env().feature_open || !env().feature_open(row)) {
                        refuse(k, "its sigdb feature did not resolve on this game build, or the client gate holds it");
                        continue;
                    }
                    if (k == KILN_UI_GAMEHUD_COMPASS) {
                        if (load_compass(&why)) ok |= k;
                        else refuse(k, why.c_str());
                        continue;
                    }
                    std::string draw_why, nocap_why;
                    if (!load_hints(&why, &draw_why, &nocap_why)) {
                        refuse(k, why.c_str());
                        continue;
                    }
                    // the inner sites first: no bar may carry Kiln's entries before their bindings can be written
                    if (const KilnGateFunctionsApi* api = gf_api()) {
                        if (g_l.draw_call) {
                            if (gf::ui::actionHintDraw::tap_bindingDraw::is_resolved(api)) {
                                g_gf_subs->draw = gf::ui::actionHintDraw::tap_bindingDraw::observe(
                                    api, 0,
                                    [](const gf::ui::actionHintDraw::tap_bindingDraw::Event& ev) {
                                        handle_draw_call(reinterpret_cast<uintptr_t>(ev.record),
                                                         reinterpret_cast<uintptr_t>(ev.params));
                                    },
                                    0, 0, "ui.gamehud/ActionHintDrawCall");
                                if (g_gf_subs->draw.ok()) g_l.draw_hooked = true;
                                else draw_why = "kiln.hooks refused the tap inside ActionHintDraw (ui/ActionHintDrawCall)";
                            } else {
                                draw_why = "ui/ActionHintDrawCall tap did not resolve on this game build";
                            }
                        }
                        if (!g_l.draw_hooked) g_l.nocap_ready = false;
                        g_gf_subs->copied = gf::ui::actionHint::tap_copied::observe(
                            api, 0,
                            [](const gf::ui::actionHint::tap_copied::Event& ev) {
                                handle_copied(reinterpret_cast<uintptr_t>(ev.frameBase));
                            },
                            0, 0, "ui.gamehud/ActionHintCopied");
                        g_gf_subs->hint = gf::ui::actionHint::tap_entry::observe(
                            api, 0,
                            [](const gf::ui::actionHint::tap_entry::Event& ev) {
                                handle_hint(reinterpret_cast<uintptr_t>(ev.entry));
                            },
                            0, 0, "ui.gamehud/ActionHint");
                        if (!g_gf_subs->copied.ok() || !g_gf_subs->hint.ok()) {
                            g_gf_subs->reset();
                            g_l.draw_hooked = g_l.nocap_ready = false;
                            refuse(k, "kiln.hooks refused a hook inside the game's hint draw (ActionHint)");
                            continue;
                        }
                        g_gf_subs->bar = gf::ui::actionHints::tap_entry::modify(
                            api, 0,
                            [](gf::ui::actionHints::tap_entry::ModifyEvent& ev) {
                                uintptr_t span_ptr = reinterpret_cast<uintptr_t>(ev.span), site = ev.caller;
                                if (!site && !game_read(reinterpret_cast<uintptr_t>(ev.stackPtr), &site)) site = 0;
                                handle_bar(span_ptr, site);
                                ev.span = reinterpret_cast<void*>(span_ptr);
                            },
                            0, 0, "ui.gamehud/ActionHints");
                        if (!g_gf_subs->bar.ok()) {
                            g_gf_subs->reset();
                            g_l.draw_hooked = g_l.nocap_ready = false;
                            refuse(k, "kiln.hooks refused the hook on the game's hint bar (ActionHints)");
                            continue;
                        }
                    } else {
                        if (g_l.draw_call && env().hook_mid) {
                            if (env().hook_mid(g_l.draw_call, "ui.gamehud/ActionHintDrawCall", &on_draw_call) == KILN_OK)
                                g_l.draw_hooked = true;
                            else
                                draw_why = "kiln.hooks refused the hook inside ActionHintDraw (ui/ActionHintDrawCall)";
                        }
                        if (!g_l.draw_hooked) g_l.nocap_ready = false;
                        if (!env().hook_mid ||
                            env().hook_mid(g_l.copied, "ui.gamehud/ActionHintCopied", &on_copied) != KILN_OK ||
                            env().hook_mid(g_l.hint, "ui.gamehud/ActionHint", &on_hint) != KILN_OK) {
                            g_l.draw_hooked = g_l.nocap_ready = false;
                            refuse(k, "kiln.hooks refused a hook inside the game's hint draw (ActionHint)");
                            continue;
                        }
                        if (env().hook_mid(g_l.bar, "ui.gamehud/ActionHints", &on_bar) != KILN_OK) {
                            g_l.draw_hooked = g_l.nocap_ready = false;
                            refuse(k, "kiln.hooks refused the hook on the game's hint bar (ActionHints)");
                            continue;
                        }
                    }
                    if (!g_l.draw_hooked)
                        logf(KILN_LOG_WARN,
                             "ui.game_hints: %s; Kiln entries will fall back to the copied game entry's key cap and omit "
                             "keys without a cap",
                             draw_why.empty() ? "ui/ActionHintDrawCall is not available on this build" : draw_why.c_str());
                    else if (!g_l.nocap_ready)
                        logf(KILN_LOG_WARN,
                             "ui.game_hints: %s; Kiln entries whose key has no cap will be omitted while key caps still draw",
                             nocap_why.empty() ? "label-only no-cap offsets are not available on this build" : nocap_why.c_str());
                    ok |= k;
                }
            }
            if ((want & kPartKinds) && env().layout_supported && env().layout_supported())
                ok |= prepare_parts(want & kPartKinds);
            if ((want & KILN_UI_GAMEHUD_PLAY_HIDE) && env().layout_supported && env().layout_supported())
                ok |= prepare_play_hide();
            if (ok) {
                g_ready.fetch_or(ok, std::memory_order_acq_rel);
                if (ok & KILN_UI_GAMEHUD_HINTS)
                    logf(KILN_LOG_INFO, "ui.game_hints: kiln-core hooks the game's key-hint bar (Kiln's entries go into its "
                                        "draw's own copies; the game's bindings are never written)");
                if (ok & KILN_UI_GAMEHUD_COMPASS)
                    logf(KILN_LOG_INFO, "ui.game_compass: the game compass's layout is %g units from the top, %g units a "
                                        "radian, %g radians either side", g_l.compass_y, g_l.compass_units, g_l.compass_span);
                if (ok & KILN_UI_GAMEHUD_PARTS)
                    logf(KILN_LOG_INFO, "ui.game_hud_parts: kiln-core taps the game's UI scope open and close (a HUD part is "
                                        "moved or hidden by its node's position at its scope's close%s)",
                         (ok & KILN_UI_GAMEHUD_PART_SCALE) ? ", scaled by a transform on its layer" : "; scale is off");
                if (ok & KILN_UI_GAMEHUD_PLAY_HIDE)
                    logf(KILN_LOG_INFO, "ui.game_hud_play_hide: kiln-core taps PlayStateUi's outer opacity scope (whole play "
                                        "display hides on InGame only; menus, dialogs, pause, chat and death screen stay visible)");
            }
        }
        parts_notices();
        play_hide_notices();
        uint32_t ready = g_ready.load(std::memory_order_acquire);
        if ((ready & KILN_UI_GAMEHUD_PARTS) && !g_parts.on()) ready &= ~kPartKinds;  // faulted: off
        else if ((ready & KILN_UI_GAMEHUD_PART_SCALE) && !g_parts.scale_on()) ready &= ~KILN_UI_GAMEHUD_PART_SCALE;
        if ((ready & KILN_UI_GAMEHUD_PLAY_HIDE) && !g_play_hide.on()) ready &= ~KILN_UI_GAMEHUD_PLAY_HIDE;
        out->ready = ready;
        out->hints = g_count_hint.load(std::memory_order_relaxed);
        out->reserved = 0;
        out->bars = g_bars.load(std::memory_order_relaxed);
        const bool compass = (ready & KILN_UI_GAMEHUD_COMPASS) != 0;
        out->compass_y = compass ? g_l.compass_y : 0;
        out->compass_units_per_radian = compass ? g_l.compass_units : 0;
        out->compass_half_span = compass ? g_l.compass_span : 0;
        out->reserved2 = 0;
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL set_hints(const KilnUiGameHint* hints, uint32_t count) {
    if (count && !hints) return KILN_ERR_INVALID_ARGUMENT;
    if (count > KILN_UI_GAMEHUD_HINTS_MAX) return KILN_ERR_BUFFER_TOO_SMALL;
    if (!(g_ready.load(std::memory_order_acquire) & KILN_UI_GAMEHUD_HINTS)) return KILN_ERR_UNAVAILABLE;
    for (uint32_t i = 0; i < count; ++i) {
        const KilnUiGameHint& h = hints[i];
        if (h.reserved > KILN_UI_GAMEHUD_ITEM_CARD || !h.label_len || h.label_len > KILN_UI_GAMEHUD_LABEL ||
            !text::valid_utf8(std::string_view(h.label, h.label_len)) || (!h.key && !h.pad) || (!h.key && h.key_mods) ||
            (!h.pad && h.pad_mods))
            return KILN_ERR_INVALID_ARGUMENT;
    }
    std::lock_guard lk(g_set_mu);
    if (count) std::memcpy(g_set, hints, count * sizeof(KilnUiGameHint));
    g_count = count;
    g_count_hint.store(count, std::memory_order_relaxed);
    return KILN_OK;
}

KilnResult KILN_CALL parts_copy(KilnUiGameHudPart* out, uint32_t cap, uint32_t* count, float* space_w, float* space_h) {
    if (!count || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    parts_notices();
    if (!(g_ready.load(std::memory_order_acquire) & KILN_UI_GAMEHUD_PARTS) || !g_parts.on()) return KILN_ERR_UNAVAILABLE;
    const auto space = g_parts.space();
    if (space_w) *space_w = space[0];
    if (space_h) *space_h = space[1];
    const auto flags = g_message_flags.load() | (g_hide_message.load() ? KILN_UI_GAMEHUD_PART_EDITED : 0u);
    return parts::copy_rows(g_parts, out, cap, count, map_edge_hidden(), g_message_hook ? &flags : nullptr);
}

KilnResult KILN_CALL set_part_edits(const KilnUiGameHudPartEdit* edits, uint32_t count) {
    parts_notices();
    if (!(g_ready.load(std::memory_order_acquire) & KILN_UI_GAMEHUD_PARTS) || !g_parts.on()) return KILN_ERR_UNAVAILABLE;
    static std::mutex publish;
    std::lock_guard lk(publish);
    gamehud::HudEdits batch;
    if (!batch.split(edits, count)) return KILN_ERR_INVALID_ARGUMENT;
    if (batch.hide_message && !g_message_hook) return KILN_ERR_UNAVAILABLE;
    if (batch.hide_edge) {
        parts::EditSnapshot checked;
        if (parts::validate_edits(batch.scopes, batch.count, g_parts.scale_on(), &checked) != KILN_OK)
            return KILN_ERR_INVALID_ARGUMENT;
        if (map_edge_prepare() != KILN_OK) return KILN_ERR_UNAVAILABLE;
    }
    const KilnResult rc = g_parts.set_edits(batch.scopes, batch.count, env().tick_ms ? env().tick_ms() : 0);
    if (rc == KILN_OK) {
        map_edge_hide(batch.hide_edge && g_parts.on());
        g_hide_message.store(batch.hide_message && g_parts.on());
    }
    return rc;
}

KilnResult KILN_CALL set_play_hidden(uint8_t hide_game, uint8_t hide_kiln_overlay) {
    if (hide_game > 1 || hide_kiln_overlay > 1) return KILN_ERR_INVALID_ARGUMENT;
    play_hide_notices();
    if (!(g_ready.load(std::memory_order_acquire) & KILN_UI_GAMEHUD_PLAY_HIDE) || !g_play_hide.on())
        return KILN_ERR_UNAVAILABLE;
    g_play_hide.set_hidden(hide_game != 0, hide_kiln_overlay != 0);
    return KILN_OK;
}

KilnResult KILN_CALL play_hidden(uint8_t* out_game, uint8_t* out_kiln_overlay) {
    const bool ready = (g_ready.load(std::memory_order_acquire) & KILN_UI_GAMEHUD_PLAY_HIDE) != 0 && g_play_hide.on();
    if (out_game) *out_game = (ready && g_play_hide.hide_game()) ? 1u : 0u;
    if (out_kiln_overlay) *out_kiln_overlay = (ready && g_play_hide.hide_kiln_overlay()) ? 1u : 0u;
    return KILN_OK;
}

const KilnUiGameHudApi g_api = {{sizeof(KilnUiGameHudApi), KILN_UI_GAMEHUD_VERSION}, &prepare, &set_hints, &parts_copy,
                                &set_part_edits, &set_play_hidden, &play_hidden};

}  // namespace gh

const KilnUiGameHudApi* gamehud_table() { return &gh::g_api; }

}  // namespace kiln::uivalues
