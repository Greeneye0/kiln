// SPDX-License-Identifier: MIT
// kiln.ui.gamehud's rules without the game (src/services/ui_gamehud_core.h) and the real hint-bar hooks
// (src/services/ui_native_gamehud.cpp) driven against an emulated ActionHints -> ActionHint -> d006f0 -> b46d60 path.
// Run by test-ui-gamehud.sh.
// The layouts below are test vectors in the shape sigdb gives (sigdb/symbols/client.d/ui-game-hud.json on 27410447).
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#include "../src/services/ui_native_gamehud.cpp"

namespace kiln::uivalues {
namespace {
Env g_fake_env;
std::vector<std::string> g_logs;
}  // namespace

Env& env() { return g_fake_env; }

void logf(int, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_logs.emplace_back(buf);
}

namespace text {
bool valid_utf8(std::string_view s) {
    for (size_t i = 0; i < s.size();) {
        const auto c = static_cast<unsigned char>(s[i]);
        if (c == 0) return false;
        if (c < 0x80) { ++i; continue; }
        size_t need = (c & 0xE0) == 0xC0 ? 2 : (c & 0xF0) == 0xE0 ? 3 : (c & 0xF8) == 0xF0 ? 4 : 0;
        if (!need || i + need > s.size()) return false;
        for (size_t k = 1; k < need; ++k)
            if ((static_cast<unsigned char>(s[i + k]) & 0xC0) != 0x80) return false;
        i += need;
    }
    return true;
}
}  // namespace text

// the map's edge markers (ui_map_canvas.cpp) are no part of this test
KilnResult map_edge_prepare() { return KILN_OK; }
void map_edge_hide(bool) {}
bool map_edge_hidden() { return false; }
}  // namespace kiln::uivalues

namespace gh = kiln::uivalues::gamehud;

static int g_failed = 0;
#define CHECK(c, what)                                                     \
    do {                                                                   \
        if (!(c)) {                                                        \
            std::fprintf(stderr, "FAIL %s:%d %s\n", __FILE__, __LINE__, what); \
            ++g_failed;                                                    \
        }                                                                  \
    } while (0)

static gh::RecordLayout record_layout() {
    gh::RecordLayout l;
    l.size = 0xc4, l.keys = 0, l.pads = 0x62, l.combo = 48, l.op = 12;
    l.kind_key = 1, l.kind_mouse = 2, l.kind_pad = 6, l.key_code = 2, l.mouse_code = 4, l.pad_code = 6;
    l.mouse_middle = 3, l.mouse_x1 = 4, l.mouse_x2 = 5;
    // up, down, left, right, menu, view, ls, rs, lb, rb, -, -, a, b, x, y, lt, rt
    const int64_t pad[18] = {3, 4, 1, 2, 15, 16, 13, 14, 9, 11, 0, 0, 5, 6, 8, 7, 10, 12};
    for (int i = 0; i < 18; ++i) l.pad[i] = pad[i];
    return l;
}

static gh::EntryLayout entry_layout() {
    gh::EntryLayout l;
    l.size = 0x50, l.flags = 0x1a, l.template_bits = 7, l.text = 0x20, l.text_flag = 0x38;
    return l;
}

static KilnUiGameHint hint(uint32_t key, uint32_t key_mods, uint32_t pad, uint32_t pad_mods, const char* label) {
    KilnUiGameHint h{};
    h.key = key, h.key_mods = key_mods, h.pad = pad, h.pad_mods = pad_mods;
    h.label_len = static_cast<uint32_t>(std::strlen(label));
    std::memcpy(h.label, label, h.label_len);
    return h;
}

static void record_tests() {
    const gh::RecordLayout l = record_layout();
    CHECK(gh::fits(l), "the 27054636 record layout fits");
    CHECK(gh::vk_to_hid('G') == 0x0a && gh::vk_to_hid('0') == 0x27 && gh::vk_to_hid(0x70) == 0x3a &&
              gh::vk_to_hid(0x60) == 0x62 && gh::vk_to_hid(0x100) == 0,
          "virtual keys to HID usages (G, 0, F1, Numpad0; the wheel has none)");

    uint8_t rec[0xc4];
    std::memset(rec, 0xAB, sizeof rec);  // the action's own fields keep this
    // Ctrl+G, Pad:LB+A
    CHECK(gh::write_record(rec, l, hint('G', gh::kCtrl, 0x20C, gh::kPadLB, "Deposit")), "Ctrl+G / Pad:LB+A written");
    uint16_t hid = 0;
    std::memcpy(&hid, rec + 2, 2);
    CHECK(rec[0] == 1 && hid == 0x0a, "the key: kind 1, G's usage");
    std::memcpy(&hid, rec + 12 + 2, 2);
    CHECK(rec[12] == 1 && hid == 0xe0, "its modifier after it: left Ctrl");
    CHECK(rec[24] == 0 && rec[48] == 0 && rec[0x5f] == 0, "the rest of the keyboard half is cleared (secondary too)");
    CHECK(rec[0x60] == 0xAB && rec[0x61] == 0xAB && rec[0xc2] == 0xAB && rec[0xc3] == 0xAB,
          "the action's own fields (modality, toggle, the tail) are left alone");
    CHECK(rec[0x62] == 6 && rec[0x62 + 6] == 5, "the controller's main button: kind 6, A");
    CHECK(rec[0x62 + 12] == 6 && rec[0x62 + 12 + 6] == 9, "the held button after it: LB");
    CHECK(rec[0x62 + 24] == 0 && rec[0x92] == 0 && rec[0xc1] == 0, "the rest of the gamepad half is cleared");

    std::memset(rec, 0xAB, sizeof rec);
    CHECK(gh::write_record(rec, l, hint(0x04, 0, 0, 0, "Ping")), "the middle mouse button, no controller");
    uint32_t button = 0;
    std::memcpy(&button, rec + 4, 4);
    CHECK(rec[0] == 2 && button == 3, "a mouse button: kind 2, the game's middle (3)");
    CHECK(rec[0x62] == 0 && rec[0x62 + 6] == 0, "no controller binding: the gamepad half is empty");

    std::memset(rec, 0xAB, sizeof rec);
    CHECK(gh::write_record(rec, l, hint(0, 0, 0x20F, gh::kPadLT | gh::kPadRB, "Pad only")), "Pad:LT+RB+Y alone");
    CHECK(rec[0] == 0 && rec[0x62 + 6] == 7 && rec[0x62 + 12 + 6] == 10 && rec[0x62 + 24 + 6] == 11,
          "Y, then the trigger before the shoulder (LT, RB); no keyboard half");

    CHECK(gh::write_record(rec, l, hint(0, 0, 0x20E, 128, "Search")) &&
              rec[0x62 + 6] == 8 && rec[0x62 + 12 + 6] == 13, "X after a left stick click");
    CHECK(gh::write_record(rec, l, hint(0, 0, 0x200, 256, "Zoom")) &&
              rec[0x62 + 6] == 3 && rec[0x62 + 12 + 6] == 14, "D-pad up after a right stick click");
    auto missing_stick = l;
    missing_stick.pad[6] = missing_stick.pad[7] = 0;
    CHECK(gh::write_record(rec, missing_stick, hint('F', gh::kShift, 0x20E, gh::kPadLS, "Search")) &&
              rec[0] == 1 && rec[0x62] == 0, "missing LS glyph: keep Shift+F and never show bare X");
    CHECK(gh::write_record(rec, missing_stick, hint(0, 0, 0x200, gh::kPadRS, "Zoom")) &&
              rec[0x62] == 0, "missing RS glyph: never show bare D-pad up");
    CHECK(!gh::key_ok(hint(0x01, 0, 0, 0, "x"), l), "the left mouse button: no key cap");
    CHECK(!gh::key_ok(hint(0x100, 0, 0, 0, "x"), l), "the wheel: no key cap");
    CHECK(!gh::key_ok(hint(0, 0, 0, 0, "x"), l) && !gh::pad_ok(hint(0, 0, 0, 0, "x"), l), "no key and no button");
    CHECK(!gh::key_ok(hint('G', gh::kPadLB, 0, 0, "x"), l), "a pad modifier on the keyboard half");
    CHECK(!gh::pad_ok(hint(0, 0, 0x20C, gh::kPadMods, "x"), l), "six held buttons (three fit)");
    CHECK(!gh::pad_ok(hint(0, 0, 0x20A, 0, "x"), l), "a pad code that is no button");
    CHECK(gh::key_ok(hint('G', gh::kCtrl | gh::kShift | gh::kAlt, 0, 0, "x"), l), "Ctrl+Shift+Alt+G: three modifiers fit");
    // a half the game cannot draw is left empty; the other half is still written
    std::memset(rec, 0xAB, sizeof rec);
    CHECK(gh::write_record(rec, l, hint(0x100, 0, 0x20C, 0, "Wheel or A")), "the wheel and Pad:A: written");
    CHECK(rec[0] == 0 && rec[2] == 0 && rec[0x62] == 6 && rec[0x62 + 6] == 5,
          "the wheel's keyboard half stays empty, the controller half holds A");
    // allow_nocap: a set half without a cap gets kNoCapKind; an unset half stays 0; a drawable half keeps its real op
    std::memset(rec, 0xAB, sizeof rec);
    CHECK(gh::write_record(rec, l, hint(0xAD, 0, 0, 0, "No cap"), true), "allow_nocap: 0xAD written");
    CHECK(rec[0] == gh::kNoCapKind && rec[2] == 0 && rec[0x62] == 0 && rec[0x60] == 0xAB && rec[0xc2] == 0xAB,
          "allow_nocap: 0xAD puts kNoCapKind on KB, leaves unset pad 0, preserves modality/tail");
    std::memset(rec, 0xAB, sizeof rec);
    CHECK(gh::write_record(rec, l, hint(0xAD, 0, 0x20C, 0, "Mixed"), true), "allow_nocap: 0xAD + Pad:A written");
    CHECK(rec[0] == gh::kNoCapKind && rec[0x62] == 6 && rec[0x62 + 6] == 5,
          "allow_nocap: mixed keeps kNoCapKind on KB and real Pad:A on controller");
    std::memset(rec, 0xAB, sizeof rec);
    CHECK(gh::write_record(rec, l, hint('G', 0, 0, 0, "KB only"), true), "allow_nocap: KB-only G written");
    CHECK(rec[0] == 1 && rec[0x62] == 0, "allow_nocap: unset pad half stays 0 (not kNoCapKind)");
    gh::RecordLayout bad = l;
    bad.pads = 0x70;  // the gamepad half would run past the record
    std::memset(rec, 0xAB, sizeof rec);
    CHECK(!gh::fits(bad) && !gh::write_record(rec, bad, hint('G', 0, 0, 0, "x")) && rec[0] == 0xAB,
          "a layout past the record is refused, nothing written");
}

static void bar_tests() {
    const gh::EntryLayout l = entry_layout();
    CHECK(gh::fits(l), "the 27054636 entry layout fits");
    uint8_t game[3 * 0x50] = {};
    for (int i = 0; i < 3; ++i) {
        game[i * 0x50] = static_cast<uint8_t>(10 + i);  // the action
        game[i * 0x50 + 0x1a] = i == 0 ? 0x04 : 0x07;    // the first only shown, the others shown and enabled
    }
    CHECK(gh::template_entry(game, 3, l) == 1, "the first shown, enabled entry is the one Kiln copies");
    uint8_t none[0x50] = {};
    CHECK(gh::template_entry(none, 1, l) == -1, "a bar with nothing to copy");

    const char* a = "Quick stack";
    const char* b = "Sort";
    const gh::TextView labels[2] = {{a, std::strlen(a), gh::fnv64(a, std::strlen(a))}, {b, 4, gh::fnv64(b, 4)}};
    static uint8_t out[KILN_UI_GAMEHUD_BAR_MAX * 0x50];
    uint32_t kiln = 0;
    CHECK(gh::combine(out, game, 3, 1, l, labels, 2, &kiln) == 5 && kiln == 2, "two of Kiln's and the game's three");
    gh::TextView t{};
    std::memcpy(&t, out + 0x20, sizeof t);
    CHECK(out[0] == 11 && out[0x1a] == 0x07 && out[0x38] == 1 && t.utf8 == a && t.len == std::strlen(a),
          "Kiln's first: a copy of the template with its label and the text flag");
    CHECK(out[0x50 + 0x38] == 1 && std::memcmp(out + 2 * 0x50, game, sizeof game) == 0,
          "then Kiln's second, then the game's entries as they came");
    CHECK(gh::fnv64("a", 1) == 0xaf63dc4c8601ec8cull, "the game's text hash (FNV-1a 64)");

    static uint8_t many[KILN_UI_GAMEHUD_BAR_MAX * 0x50] = {};
    for (int i = 0; i < 21; ++i) many[i * 0x50 + 0x1a] = 0x07;
    gh::TextView eight[8];
    for (auto& v : eight) v = labels[0];
    CHECK(gh::combine(out, many, 21, 0, l, eight, 8, &kiln) == KILN_UI_GAMEHUD_BAR_MAX && kiln == 3,
          "a full bar: the game's 21 all, Kiln's only 3 of 8");
    CHECK(gh::combine(out, many, KILN_UI_GAMEHUD_BAR_MAX, 0, l, eight, 8, &kiln) == 0 && kiln == 0,
          "no room at all: the game's bar as it is");

    gh::EntryLayout overlap = l;
    overlap.text_flag = 0x28;  // inside the text view
    CHECK(!gh::fits(overlap), "a text flag inside the text view is refused");
}

static void main_bar_tests() {
    gh::MainBar m;
    CHECK(m.drawn(0x1000, 6, 100), "the inventory's bar (6 entries)");
    CHECK(!m.drawn(0x2000, 2, 105), "an item card's bar in the same frame (2) is not the main one");
    CHECK(m.drawn(0x1000, 6, 120), "the inventory's bar again");
    CHECK(m.drawn(0x2000, 2, 120 + gh::kStaleMs + 1), "once the big bar is gone, the small one is the main bar");
    gh::MainBar tie;
    CHECK(tie.drawn(0x3000, 4, 10) && !tie.drawn(0x4000, 4, 11) && tie.drawn(0x3000, 4, 30),
          "a tie goes to the bar seen first");
}

namespace {

constexpr uintptr_t kSymBar = 0x10000;
constexpr uintptr_t kSymHint = 0x10100;
constexpr uintptr_t kSymCopied = 0x10200;
constexpr uintptr_t kSymDrawCall = 0x10300;
constexpr uintptr_t kSymBindingDraw = 0x10400;
constexpr int64_t kCopyOff = 0x100;
constexpr int64_t kChosenOff = 0xb0;
constexpr int64_t kHideGlyphOff = 0x29;

struct TestGame {
    std::map<std::string, uintptr_t> syms;
    std::map<std::string, int64_t> consts;
    std::set<std::string> features;
    std::map<uintptr_t, KilnMidFn> hooks;
    uint64_t now_ms = 1000;
    bool gamepad = false;
    uint8_t draw_call[5]{0xe8, 0xfb, 0, 0, 0};  // call kSymBindingDraw
    bool refuse_draw = false;
    uintptr_t expired_chosen = 0;

    // Game's own binding table (never written by Kiln) and labels per action id.
    static constexpr size_t kActions = 4;
    uint8_t table[kActions][0xc4]{};
    const char* labels[kActions] = {"Compare Equipment", "Delete", "Take All", "Sort"};

    struct Drawn {
        std::string label;
        bool has_cap = false;
        bool dimmed_unbound = false;
        uint8_t combo[48]{};
    };
    std::vector<Drawn> drawn;
};
TestGame* g_game = nullptr;

bool fake_client_side() { return true; }
bool fake_layout_supported() { return true; }
bool fake_feature_open(const char* name) { return g_game && g_game->features.count(name) != 0; }
bool fake_symbol(const char* name, uintptr_t* out) {
    if (!g_game) return false;
    auto it = g_game->syms.find(name);
    if (it == g_game->syms.end()) return false;
    *out = it->second;
    return true;
}
bool fake_constant(const char* name, int64_t* out) {
    if (!g_game) return false;
    auto it = g_game->consts.find(name);
    if (it == g_game->consts.end()) return false;
    *out = it->second;
    return true;
}
bool fake_read(void* dst, uintptr_t src, size_t n) {
    if (!src) return false;
    CHECK(src != g_game->expired_chosen, "a draw after an interrupted entry must not read its expired frame");
    if (src == kSymDrawCall && n == sizeof g_game->draw_call) {
        std::memcpy(dst, g_game->draw_call, n);
        return true;
    }
    std::memcpy(dst, reinterpret_cast<const void*>(src), n);
    return true;
}
bool fake_write(uintptr_t dst, const void* src, size_t n) {
    if (!dst) return false;
    std::memcpy(reinterpret_cast<void*>(dst), src, n);
    return true;
}
KilnResult fake_hook_mid(uintptr_t target, const char*, KilnMidFn fn) {
    if (!g_game || !target || !fn) return KILN_ERR_INVALID_ARGUMENT;
    if (target == kSymDrawCall && g_game->refuse_draw) return KILN_ERR_UNAVAILABLE;
    g_game->hooks[target] = fn;
    return KILN_OK;
}
uint64_t fake_tick_ms() { return g_game ? g_game->now_ms : 0; }

void setup_game(TestGame& g, bool include_draw_call) {
    g_game = &g;
    kiln::uivalues::g_logs.clear();
    // Reset service globals for an isolated test run.
    namespace service = kiln::uivalues::gh;
    service::g_l = service::Layout{};
    service::g_ready.store(0);
    service::g_tried = 0;
    service::g_bars.store(0);
    service::g_count = 0;
    service::g_count_hint.store(0);
    service::g_main = gh::MainBar{};
    if (service::t_frame) {
        delete service::t_frame;
        service::t_frame = nullptr;
    }

    auto& e = kiln::uivalues::env();
    e = kiln::uivalues::Env{};
    e.client_side = &fake_client_side;
    e.layout_supported = &fake_layout_supported;
    e.feature_open = &fake_feature_open;
    e.symbol = &fake_symbol;
    e.constant = &fake_constant;
    e.read = &fake_read;
    e.write = &fake_write;
    e.hook_mid = &fake_hook_mid;
    e.tick_ms = &fake_tick_ms;

    g.features = {"ui.game_hints"};
    g.syms = {{"ui/ActionHints", kSymBar}, {"ui/ActionHint", kSymHint}, {"ui/ActionHintCopied", kSymCopied}};
    if (include_draw_call) {
        g.syms["ui/ActionHintDrawCall"] = kSymDrawCall;
        g.syms["ui/ActionHintBindingDraw"] = kSymBindingDraw;
    }

    const gh::RecordLayout rl = record_layout();
    const gh::EntryLayout el = entry_layout();
    g.consts = {
        {"ui/hint.size", el.size}, {"ui/hint.flags", el.flags}, {"ui/hint.shown", 4},
        {"ui/hint.template_bits", el.template_bits}, {"ui/hint.text", el.text}, {"ui/hint.text_flag", el.text_flag},
        {"ui/hint.copy", kCopyOff}, {"ui/hint.binding_size", rl.size}, {"ui/hint.record_last", rl.size - 4},
        {"ui/hintkey.combo", rl.combo}, {"ui/hintkey.op", rl.op}, {"ui/hintkey.keys", rl.keys},
        {"ui/hintkey.pads", rl.pads}, {"ui/hintkey.kind_key", rl.kind_key}, {"ui/hintkey.kind_mouse", rl.kind_mouse},
        {"ui/hintkey.kind_pad", rl.kind_pad}, {"ui/hintkey.key_code", rl.key_code},
        {"ui/hintkey.mouse_code", rl.mouse_code}, {"ui/hintkey.pad_code", rl.pad_code},
        {"ui/hintmouse.middle", rl.mouse_middle}, {"ui/hintmouse.x1", rl.mouse_x1}, {"ui/hintmouse.x2", rl.mouse_x2},
        {"ui/hintpad.up", rl.pad[0]}, {"ui/hintpad.down", rl.pad[1]}, {"ui/hintpad.left", rl.pad[2]},
        {"ui/hintpad.right", rl.pad[3]}, {"ui/hintpad.menu", rl.pad[4]}, {"ui/hintpad.view", rl.pad[5]},
        {"ui/hintpad.ls", rl.pad[6]}, {"ui/hintpad.rs", rl.pad[7]}, {"ui/hintpad.lb", rl.pad[8]},
        {"ui/hintpad.rb", rl.pad[9]}, {"ui/hintpad.a", rl.pad[12]}, {"ui/hintpad.b", rl.pad[13]},
        {"ui/hintpad.x", rl.pad[14]}, {"ui/hintpad.y", rl.pad[15]}, {"ui/hintpad.lt", rl.pad[16]},
        {"ui/hintpad.rt", rl.pad[17]},
    };
    if (include_draw_call) {
        g.consts["ui/hint.chosen"] = kChosenOff;
        g.consts["ui/hint.hide_glyph"] = kHideGlyphOff;
        g.consts["ui/hint.draw_text"] = 0x58;
        g.consts["ui/hint.draw_params_below"] = 0x260;
        g.consts["ui/hint.draw_record_below"] = 0x1e0;
        g.consts["ui/hint.secondary"] = 0x41;
    }

    // Populate game's binding table:
    // action 0 ("Compare Equipment"): KB = 'C', Pad = Y
    // action 1 ("Delete"): KB = Del (0x2E), Pad = X
    // action 2 ("Take All"): KB = 'F', Pad = B
    // action 3 ("Sort"): KB = 'R', Pad = RS
    gh::write_record(g.table[0], rl, hint('C', 0, 0x20F, 0, "Compare Equipment"));
    gh::write_record(g.table[1], rl, hint(0x2E, 0, 0x20E, 0, "Delete"));
    gh::write_record(g.table[2], rl, hint('F', 0, 0x20D, 0, "Take All"));
    gh::write_record(g.table[3], rl, hint('R', 0, 0x207, 0, "Sort"));
}

// Emulates d49940 (select active combo from a 0xc4 binding record) + ec5e80 (byte[0] != 0).
void emulate_d49940(const uint8_t rec[0xc4], bool gamepad, uint8_t out_combo[48], bool force_secondary = false) {
    const size_t primary = gamepad ? 0x62 : 0x00;
    const size_t secondary = gamepad ? 0x92 : 0x30;
    std::memcpy(out_combo, rec + primary, 48);
    if (force_secondary || out_combo[0] == 0) std::memcpy(out_combo, rec + secondary, 48);
}

// Emulates b46d60 ("doActionBindingInputHint"): reads rec and params copied by d006f0.
void emulate_b46d60(TestGame& g, const uint8_t rec[0xc4], const uint8_t params[0x78]) {
    uint8_t combo[48]{};
    emulate_d49940(rec, g.gamepad, combo, params[0] == 3 || params[0] == 6);
    const bool has_glyph = combo[0] != 0;
    const bool show_unbound = params[0x2c] != 0;
    if (!has_glyph && !show_unbound) return;

    gh::TextView tv{};
    std::memcpy(&tv, params + 0x58, sizeof tv);
    TestGame::Drawn d;
    if (tv.utf8 && tv.len) d.label.assign(tv.utf8, static_cast<size_t>(tv.len));
    d.dimmed_unbound = !has_glyph && show_unbound;
    // b470fc..b47114 & b475ca..b475ff: drawControlOperationCombo runs only when params[+0x29] == 0 && has_glyph.
    d.has_cap = has_glyph && params[kHideGlyphOff] == 0;
    if (d.has_cap) {
        CHECK(combo[0] != gh::kNoCapKind, "emulated b46d60: kNoCapKind never reaches drawControlOperationCombo");
        std::memcpy(d.combo, combo, 48);
    }
    g.drawn.push_back(std::move(d));
}

// Emulates d006f0: fills default label if params[0x2f] != 0, re-copies binding record from game table,
// copies params to its own stack, fires ui/ActionHintDrawCall if hooked, then calls b46d60.
void emulate_d006f0(TestGame& g, uint8_t action, uint8_t params_in[0x78], uint8_t* draw_rsp = nullptr) {
    uint8_t params_mut[0x78];
    std::memcpy(params_mut, params_in, sizeof params_mut);
    if (params_mut[0x2f] != 0) {
        gh::TextView tv{};
        std::memcpy(&tv, params_mut + 0x58, sizeof tv);
        if (tv.len == 0 && action < TestGame::kActions) {
            const char* s = g.labels[action];
            tv = {s, std::strlen(s), gh::fnv64(s, std::strlen(s))};
            std::memcpy(params_mut + 0x58, &tv, sizeof tv);
            params_mut[0x2f] = 0;
        }
    }
    alignas(16) uint8_t other[0x190]{};
    if (!draw_rsp) draw_rsp = other;
    uint8_t* draw_rec = draw_rsp + 0xc0;
    std::memcpy(draw_rec, g.table[action], 0xc4);
    uint8_t* draw_params = draw_rsp + 0x40;
    std::memcpy(draw_params, params_mut, sizeof params_mut);

    if (auto it = g.hooks.find(kSymDrawCall); it != g.hooks.end()) {
        KilnRegisters r{};
        r.rcx = reinterpret_cast<uintptr_t>(draw_rec);
        r.rdx = reinterpret_cast<uintptr_t>(draw_params);
        it->second(&r, nullptr);
    }
    emulate_b46d60(g, draw_rec, draw_params);
}

// Emulates cffd30 ("doActionHint()"): fires ui/ActionHint, copies binding record onto frame at rbp+0x100,
// fires ui/ActionHintCopied, runs d49940 -> [rbp+0xb0] and ec5e80 (skips whole entry if 0), then calls d006f0.
void emulate_action_hint(TestGame& g, const uint8_t* entry) {
    if (auto it = g.hooks.find(kSymHint); it != g.hooks.end()) {
        KilnRegisters r{};
        r.rcx = reinterpret_cast<uintptr_t>(entry);
        it->second(&r, nullptr);
    }
    if ((entry[0x1a] & 4) == 0) return;

    const uint8_t action = entry[0];
    alignas(16) uint8_t draw_rsp[0x2a0 + 0x280]{};
    uint8_t* ah_frame = draw_rsp + 0x2a0;  // ActionHint rbp above ActionHintDraw rsp
    std::memcpy(ah_frame + kCopyOff, g.table[action], 0xc4);

    if (auto it = g.hooks.find(kSymCopied); it != g.hooks.end()) {
        KilnRegisters r{};
        r.rbp = reinterpret_cast<uintptr_t>(ah_frame);
        it->second(&r, nullptr);
    }

    uint8_t params[0x78]{};
    params[0x2f] = 1;  // useActionDefaultLabel
    if (entry[0x38] != 0) {
        std::memcpy(params + 0x58, entry + 0x20, sizeof(gh::TextView));
        params[0x2f] = 0;
    }

    // cfff1d..cfff50: d49940 -> [rbp + 0xb0], then ec5e80 (skip whole entry when byte[0] == 0).
    // cffd98/cffed6..cffefc: byte 1 of the vector at entry + 0x40 selects mode 3 or 6 (secondary only).
    if (entry[0x41]) params[0] = g.gamepad ? 3 : 6;
    emulate_d49940(ah_frame + kCopyOff, g.gamepad, ah_frame + kChosenOff, params[0] != 0);
    if (ah_frame[kChosenOff] == 0) return;

    emulate_d006f0(g, action, params, draw_rsp);
}

// Emulates d004e0 ("doActionSetHint()"): fires ui/ActionHints (which may replace span in rcx), then loops ActionHint.
void emulate_action_hints(TestGame& g, uint8_t* entries, uint64_t count, uintptr_t call_site) {
    struct Span {
        uint8_t* data;
        uint64_t count;
    };
    Span span{entries, count};
    uintptr_t span_ptr = reinterpret_cast<uintptr_t>(&span);
    uintptr_t fake_ret = call_site;
    if (auto it = g.hooks.find(kSymBar); it != g.hooks.end()) {
        KilnRegisters r{};
        r.rcx = span_ptr;
        r.rsp = reinterpret_cast<uintptr_t>(&fake_ret);
        it->second(&r, nullptr);
        span_ptr = r.rcx;
    }
    const auto* cur = reinterpret_cast<const Span*>(span_ptr);
    for (uint64_t i = 0; i < cur->count; ++i) emulate_action_hint(g, cur->data + i * 0x50);
}

uint16_t combo_hid(const uint8_t combo[48], size_t op_index) {
    uint16_t v = 0;
    std::memcpy(&v, combo + op_index * 12 + 2, sizeof v);
    return v;
}

uint32_t combo_mouse(const uint8_t combo[48], size_t op_index) {
    uint32_t v = 0;
    std::memcpy(&v, combo + op_index * 12 + 4, sizeof v);
    return v;
}

void emulated_d006f0_tests() {
    // 1. Full path: bottom line, item card, rebind, combos, mouse buttons, controller, mixed, no-cap, two mods, game entry untouched.
    {
        TestGame g;
        setup_game(g, /*include_draw_call=*/true);
        uint8_t table_before[TestGame::kActions][0xc4];
        std::memcpy(table_before, g.table, sizeof table_before);

        const KilnUiGameHudApi* api = kiln::uivalues::gamehud_table();
        KilnUiGameHudState st{};
        st.size = sizeof st;
        CHECK(api->prepare(KILN_UI_GAMEHUD_HINTS, &st) == KILN_OK && (st.ready & KILN_UI_GAMEHUD_HINTS) != 0,
              "emulated: prepare enables hints");

        // Report's exact three entries (two mods / three hints): Binding = H, Key = F9, Key = 0xAD (no cap).
        KilnUiGameHint hints[3] = {
            hint('H', 0, 0, 0, "Bound to H"),
            hint(0x78, 0, 0, 0, "Key F9"),
            hint(0xAD, 0, 0, 0, "No key cap"),
        };
        CHECK(api->set_hints(hints, 3) == KILN_OK, "emulated: set_hints accepts three entries including 0xAD");

        // Bottom line (action 0 = Compare Equipment ['C'], action 2 = Take All ['F'])
        uint8_t bottom[2 * 0x50]{};
        bottom[0 * 0x50 + 0] = 0;
        bottom[0 * 0x50 + 0x1a] = 0x07;
        bottom[1 * 0x50 + 0] = 2;
        bottom[1 * 0x50 + 0x1a] = 0x07;
        g.gamepad = false;
        g.drawn.clear();
        emulate_action_hints(g, bottom, 2, 0x5000);

        CHECK(g.drawn.size() == 5, "emulated bottom line: all 3 Kiln entries (incl. no-cap) + 2 game entries drawn");
        if (g.drawn.size() == 5) {
            CHECK(g.drawn[0].label == "Bound to H" && g.drawn[0].has_cap && g.drawn[0].combo[0] == 1 &&
                      combo_hid(g.drawn[0].combo, 0) == gh::vk_to_hid('H'),
                  "emulated bottom line: Bound to H draws [H], not [C]");
            CHECK(g.drawn[1].label == "Key F9" && g.drawn[1].has_cap && g.drawn[1].combo[0] == 1 &&
                      combo_hid(g.drawn[1].combo, 0) == gh::vk_to_hid(0x78),
                  "emulated bottom line: Key F9 draws [F9], not [C]");
            CHECK(g.drawn[2].label == "No key cap" && !g.drawn[2].has_cap && !g.drawn[2].dimmed_unbound,
                  "emulated bottom line: 0xAD draws label alone with no key cap and not (Unbound)");
            CHECK(g.drawn[3].label == "Compare Equipment" && g.drawn[3].has_cap && g.drawn[3].combo[0] == 1 &&
                      combo_hid(g.drawn[3].combo, 0) == gh::vk_to_hid('C'),
                  "emulated bottom line: copied game entry Compare Equipment still draws [C]");
            CHECK(g.drawn[4].label == "Take All" && g.drawn[4].has_cap && g.drawn[4].combo[0] == 1 &&
                      combo_hid(g.drawn[4].combo, 0) == gh::vk_to_hid('F'),
                  "emulated bottom line: second game entry Take All still draws [F]");
        }

        // Hovered item card (more entries than bottom line: action 1 = Delete [Del], action 0, action 2)
        uint8_t card[3 * 0x50]{};
        card[0 * 0x50 + 0] = 1;
        card[0 * 0x50 + 0x1a] = 0x07;
        card[1 * 0x50 + 0] = 0;
        card[1 * 0x50 + 0x1a] = 0x07;
        card[2 * 0x50 + 0] = 2;
        card[2 * 0x50 + 0x1a] = 0x07;
        g.drawn.clear();
        emulate_action_hints(g, card, 3, 0x6000);
        CHECK(g.drawn.size() == 6, "emulated item card: 3 Kiln entries + 3 game entries drawn");
        if (g.drawn.size() == 6) {
            CHECK(g.drawn[0].has_cap && combo_hid(g.drawn[0].combo, 0) == gh::vk_to_hid('H'),
                  "emulated item card: Bound to H draws [H], not [Del]");
            CHECK(g.drawn[1].has_cap && combo_hid(g.drawn[1].combo, 0) == gh::vk_to_hid(0x78),
                  "emulated item card: Key F9 draws [F9], not [Del]");
            CHECK(g.drawn[2].label == "No key cap" && !g.drawn[2].has_cap && !g.drawn[2].dimmed_unbound,
                  "emulated item card: 0xAD draws label alone without cap");
            CHECK(g.drawn[3].label == "Delete" && g.drawn[3].has_cap &&
                      combo_hid(g.drawn[3].combo, 0) == gh::vk_to_hid(0x2E),
                  "emulated item card: copied game entry Delete still draws [Del]");
        }

        // Rebound key (H -> J), Ctrl+Shift+G combo, Mouse X1 button, and mixed (KB no-cap 0xAD + Pad:A).
        KilnUiGameHint rich[4] = {
            hint('J', 0, 0x20C, gh::kPadLB, "Rebound J / LB+A"),
            hint('G', gh::kCtrl | gh::kShift, 0x20F, gh::kPadLT | gh::kPadRB, "Ctrl+Shift+G"),
            hint(0x05, 0, 0x20E, 0, "Mouse X1 / X"),
            hint(0xAD, 0, 0x20C, 0, "Mixed no-cap KB / Pad A"),
        };
        CHECK(api->set_hints(rich, 4) == KILN_OK, "emulated: set_hints updated with rebind, combo, mouse, mixed");

        // Keyboard pass
        g.gamepad = false;
        g.drawn.clear();
        emulate_action_hints(g, card, 3, 0x6000);
        CHECK(g.drawn.size() == 7, "emulated keyboard rich: 4 Kiln + 3 game entries");
        if (g.drawn.size() == 7) {
            CHECK(g.drawn[0].has_cap && combo_hid(g.drawn[0].combo, 0) == gh::vk_to_hid('J'),
                  "emulated rebind: draws new key [J]");
            CHECK(g.drawn[1].has_cap && g.drawn[1].combo[0] == 1 && combo_hid(g.drawn[1].combo, 0) == gh::vk_to_hid('G') &&
                      g.drawn[1].combo[12] == 1 && combo_hid(g.drawn[1].combo, 1) == gh::kHidCtrl &&
                      g.drawn[1].combo[24] == 1 && combo_hid(g.drawn[1].combo, 2) == gh::kHidShift,
                  "emulated combo: draws Ctrl+Shift+G");
            CHECK(g.drawn[2].has_cap && g.drawn[2].combo[0] == 2 && combo_mouse(g.drawn[2].combo, 0) == 4,
                  "emulated mouse: draws Mouse X1 (kind 2, button 4)");
            CHECK(g.drawn[3].label == "Mixed no-cap KB / Pad A" && !g.drawn[3].has_cap && !g.drawn[3].dimmed_unbound,
                  "emulated mixed on KB: draws label without key cap");
            CHECK(g.drawn[4].label == "Delete" && g.drawn[4].has_cap &&
                      combo_hid(g.drawn[4].combo, 0) == gh::vk_to_hid(0x2E),
                  "emulated keyboard rich: game Delete untouched");
        }

        // Controller pass
        g.gamepad = true;
        g.drawn.clear();
        emulate_action_hints(g, card, 3, 0x6000);
        CHECK(g.drawn.size() == 7, "emulated controller rich: 4 Kiln + 3 game entries");
        if (g.drawn.size() == 7) {
            CHECK(g.drawn[0].has_cap && g.drawn[0].combo[0] == 6 && g.drawn[0].combo[6] == 5 &&
                      g.drawn[0].combo[12] == 6 && g.drawn[0].combo[12 + 6] == 9,
                  "emulated controller: draws Pad:LB+A (A=5, LB=9)");
            CHECK(g.drawn[1].has_cap && g.drawn[1].combo[0] == 6 && g.drawn[1].combo[6] == 7 &&
                      g.drawn[1].combo[12 + 6] == 10 && g.drawn[1].combo[24 + 6] == 11,
                  "emulated controller: draws Pad:LT+RB+Y");
            CHECK(g.drawn[2].has_cap && g.drawn[2].combo[0] == 6 && g.drawn[2].combo[6] == 8,
                  "emulated controller: draws Pad:X (8)");
            CHECK(g.drawn[3].has_cap && g.drawn[3].combo[0] == 6 && g.drawn[3].combo[6] == 5,
                  "emulated mixed on controller: draws [A] glyph even though KB half has no cap");
            CHECK(g.drawn[4].label == "Delete" && g.drawn[4].has_cap && g.drawn[4].combo[0] == 6 &&
                      g.drawn[4].combo[6] == 8,
                  "emulated controller: game Delete still draws Pad:X (8)");
        }

        // Unrelated d006f0 call outside ActionHint must stay untouched.
        g.gamepad = false;
        g.drawn.clear();
        uint8_t solo_params[0x78]{};
        solo_params[0x2f] = 1;
        emulate_d006f0(g, 3, solo_params);
        CHECK(g.drawn.size() == 1 && g.drawn[0].label == "Sort" && g.drawn[0].has_cap &&
                  combo_hid(g.drawn[0].combo, 0) == gh::vk_to_hid('R'),
              "emulated unrelated d006f0 call outside ActionHint draws its own [R] Sort");

        // Game's binding table was never written.
        CHECK(std::memcmp(table_before, g.table, sizeof table_before) == 0,
              "emulated: game binding table was never written");
    }

    {
        TestGame g;
        setup_game(g, true);
        const auto* api = kiln::uivalues::gamehud_table();
        KilnUiGameHudState st{};
        st.size = sizeof st;
        CHECK(api->prepare(KILN_UI_GAMEHUD_HINTS, &st) == KILN_OK, "prepare for secondary-only template");
        KilnUiGameHint hints[] = {hint('H', 0, 0, 0, "Keyboard"), hint(0, 0, 0x20C, 0, "Pad"),
                                  hint(0xAD, 0, 0x20C, gh::kPadMods, "Label")};
        CHECK(api->set_hints(hints, 3) == KILN_OK, "set device-specific hints");
        uint8_t game[0x50]{};
        game[0x1a] = 7;
        game[0x41] = 1;
        std::memcpy(g.table[0] + 0x30, g.table[1], 48);  // secondary Del
        std::memcpy(g.table[0] + 0x92, g.table[1] + 0x62, 48);  // secondary X
        emulate_action_hints(g, game, 1, 0x5000);
        CHECK(g.drawn.size() == 3 && g.drawn[0].label == "Keyboard" && combo_hid(g.drawn[0].combo, 0) == gh::vk_to_hid('H') &&
                  g.drawn[1].label == "Label" && !g.drawn[1].has_cap && combo_hid(g.drawn[2].combo, 0) == gh::vk_to_hid(0x2E),
              "secondary template: H, label only, game Del, no pad-only entry");
        g.gamepad = true;
        g.drawn.clear();
        emulate_action_hints(g, game, 1, 0x5000);
        CHECK(g.drawn.size() == 3 && g.drawn[0].label == "Pad" && g.drawn[0].combo[6] == 5 &&
                  g.drawn[1].label == "Label" && !g.drawn[1].has_cap && g.drawn[2].combo[6] == 8 && game[0x41] == 1,
              "secondary template: A, label only, game X, no keyboard-only entry");
    }

    // The next ActionHint never ran (skip or unwind), or a different caller of ActionHintDraw ran first.
    {
        TestGame g;
        setup_game(g, true);
        const auto* api = kiln::uivalues::gamehud_table();
        KilnUiGameHudState st{};
        st.size = sizeof st;
        CHECK(api->prepare(KILN_UI_GAMEHUD_HINTS, &st) == KILN_OK, "prepare for interrupted entry");
        KilnUiGameHint h = hint('H', 0, 0, 0, "Sort");  // same text as the unrelated caller
        CHECK(api->set_hints(&h, 1) == KILN_OK, "set hint before interruption");
        uint8_t game[0x50]{};
        game[0x1a] = 7;
        emulate_action_hints(g, game, 1, 0x5000);
        auto* f = kiln::uivalues::gh::t_frame;
        if (!f || !f->kiln) { CHECK(false, "bar captured a Kiln entry"); return; }
        alignas(16) uint8_t stack[0x2a0 + 0x280]{};
        uint8_t* rbp = stack + 0x2a0;
        KilnRegisters r{};
        r.rcx = reinterpret_cast<uintptr_t>(f->bar);
        r.rbp = reinterpret_cast<uintptr_t>(rbp);
        auto begin = [&] {
            g.hooks.at(kSymHint)(&r, nullptr);
            g.hooks.at(kSymCopied)(&r, nullptr);
            emulate_d49940(rbp + kCopyOff, g.gamepad, rbp + kChosenOff);
            g.drawn.clear();
        };
        uint8_t own[0x78]{}, other[0x78]{};
        std::memcpy(own + 0x58, f->bar + 0x20, sizeof(gh::TextView));
        other[0x2f] = 1;
        g.gamepad = true;
        begin();
        CHECK(rbp[kChosenOff] == 0, "keyboard-only hint skipped on pad");
        g.gamepad = false;
        g.expired_chosen = reinterpret_cast<uintptr_t>(rbp + kChosenOff);
        emulate_d006f0(g, 3, other, stack);  // even the same stack addresses can be reused
        g.expired_chosen = 0;
        CHECK(g.drawn.size() == 1 && combo_hid(g.drawn[0].combo, 0) == gh::vk_to_hid('R'),
              "a skipped entry cannot overwrite another caller with identical text");
        begin();
        std::thread([&] { emulate_d006f0(g, 3, other); }).join();
        emulate_d006f0(g, 3, other);
        CHECK(api->set_hints(nullptr, 0) == KILN_OK, "unload between the two copies");
        emulate_d006f0(g, 0, own, stack);
        CHECK(g.drawn.size() == 3 && combo_hid(g.drawn[0].combo, 0) == gh::vk_to_hid('R') &&
                  combo_hid(g.drawn[1].combo, 0) == gh::vk_to_hid('R') &&
                  combo_hid(g.drawn[2].combo, 0) == gh::vk_to_hid('H'),
              "other thread and nested draw keep their caps, original draw finishes from its owned snapshot");
        begin();
        KilnRegisters redirected{};
        redirected.rcx = reinterpret_cast<uintptr_t>(g.table[3]);
        redirected.rdx = reinterpret_cast<uintptr_t>(stack + 0x40);
        g.hooks.at(kSymDrawCall)(&redirected, nullptr);
        CHECK(combo_hid(g.table[3], 0) == gh::vk_to_hid('R'), "a substituted record pointer is never written");
        emulate_action_hints(g, game, 1, 0x5000);
        CHECK(g.drawn.size() == 1 && g.drawn[0].label == "Compare Equipment" && !f->kiln,
              "following bar is game-only after unload");
    }

    // The optional site may be missing, patched by another loader, or refused after resolution.
    for (int failure = 0; failure < 6; ++failure) {
        TestGame g;
        setup_game(g, /*include_draw_call=*/failure != 0);
        if (failure == 1) g.draw_call[0] = 0xe9;
        if (failure == 2) g.draw_call[1] ^= 1;  // still a call, different target
        if (failure == 3) g.syms.erase("ui/ActionHintBindingDraw");
        if (failure == 4) g.refuse_draw = true;
        if (failure == 5) g.consts.erase("ui/hint.draw_text");
        const KilnUiGameHudApi* api = kiln::uivalues::gamehud_table();
        KilnUiGameHudState st{};
        st.size = sizeof st;
        CHECK(api->prepare(KILN_UI_GAMEHUD_HINTS, &st) == KILN_OK && (st.ready & KILN_UI_GAMEHUD_HINTS) != 0,
              "fallback build: prepare still enables ui.game_hints without ActionHintDrawCall");
        CHECK(!g.hooks.count(kSymDrawCall), "fallback: never install over an unknown call or jump");
        size_t warn_count = 0;
        for (const std::string& m : kiln::uivalues::g_logs)
            if (m.find("ActionHintDrawCall") != std::string::npos) ++warn_count;
        CHECK(warn_count == 1, "fallback build: missing ActionHintDrawCall is logged once");

        KilnUiGameHint hints[2] = {hint('H', 0, 0, 0, "Bound to H"), hint(0xAD, 0, 0, 0, "No key cap")};
        CHECK(api->set_hints(hints, 2) == KILN_OK, "fallback build: set_hints succeeds");
        uint8_t bottom[0x50]{};
        bottom[0] = 0;
        bottom[0x1a] = 0x07;
        g.drawn.clear();
        emulate_action_hints(g, bottom, 1, 0x7000);
        // Today's behavior: H shows template [C], 0xAD skipped at ActionHint's ec5e80, game [C] shown.
        CHECK(g.drawn.size() == 2 && g.drawn[0].label == "Bound to H" &&
                  combo_hid(g.drawn[0].combo, 0) == gh::vk_to_hid('C') &&
                  g.drawn[1].label == "Compare Equipment",
              "fallback build: behaves as today (source key cap, no-cap skipped, no crash)");
        // Second prepare does not log again.
        CHECK(api->prepare(KILN_UI_GAMEHUD_HINTS, &st) == KILN_OK, "fallback build: second prepare ok");
        size_t warn_count2 = 0;
        for (const std::string& m : kiln::uivalues::g_logs)
            if (m.find("ActionHintDrawCall") != std::string::npos) ++warn_count2;
        CHECK(warn_count2 == 1, "fallback build: reason still logged only once");
    }
}

}  // namespace

int main() {
    KilnUiGameHint hints[3]{}, selected[3]{};
    hints[0].key = 1;
    hints[1].key = 2;
    hints[1].reserved = KILN_UI_GAMEHUD_ITEM_CARD;
    hints[2].key = 3;
    CHECK(gh::select_hints(false, hints, 3, selected) == 1 && selected[0].key == 2, "item card takes opted-in hints only");
    CHECK(gh::select_hints(true, hints, 3, selected) == 3 && selected[2].key == 3, "main bar keeps order");
    gh::HudEdits grouped;
    KilnUiGameHudPartEdit edge{KILN_UI_GAMEHUD_PART_MAP_EDGE, KILN_UI_GAMEHUD_PART_HIDDEN, 0, 0, 1, 0};
    CHECK(grouped.split(nullptr, 0) && !grouped.hide_edge, "idle never requests an edge hook");
    CHECK(!grouped.hide_message, "idle needs no Shroud message hook");
    KilnUiGameHudPartEdit both[]{edge, edge};
    both[1].id = KILN_UI_GAMEHUD_PART_SHROUD_MESSAGE;
    CHECK(grouped.split(both, 2) && grouped.hide_message && grouped.hide_edge && !grouped.count, "independent warnings and edge");
    both[0] = both[1];
    CHECK(!grouped.split(both, 2), "reject duplicate messages");
    both[0].scale = 2;
    CHECK(!grouped.split(both, 1), "message is hide only");
    CHECK(grouped.split(&edge, 1) && grouped.hide_edge && grouped.count == 0, "edge has no HUD scope");
    KilnUiGameHudPartEdit all[15]{};
    for (uint32_t i = 0; i < 15; ++i) {
        all[i] = edge;
        all[i].id = i;
    }
    CHECK(grouped.split(all, 15) && grouped.count == 14 && grouped.hide_edge &&
          grouped.scopes[13].id == KILN_UI_GAMEHUD_PART_STAMINA_RING, "all scopes and map edge are independent");
    all[0] = edge;
    CHECK(!grouped.split(all, 15), "refuse a second map edge");
    edge.dx = 1;
    CHECK(!grouped.split(&edge, 1), "edge is hide only");
    record_tests();
    bar_tests();
    main_bar_tests();
    emulated_d006f0_tests();
    if (g_failed) {
        std::fprintf(stderr, "ui_gamehud_test: %d failed\n", g_failed);
        return 1;
    }
    std::printf("ui_gamehud_test: passed\n");
    return 0;
}
